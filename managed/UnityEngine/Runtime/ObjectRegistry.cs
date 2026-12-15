using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>
    /// Every live engine object by instance id. Loaded assets get positive IDs; the measured scene
    /// loader uses that same allocation for file objects. Newly created objects get negative IDs.
    /// ID allocation does not decide whether an object is a persistent asset.
    /// </summary>
    internal static class ObjectRegistry
    {
        // Dense slot arrays for the two monotonic even-ID sequences (assets: 2, 4, ...; runtime: -2, -4, ...)
        // with a lazy overflow dictionary for odd or sparse reassigned IDs. Implements IDictionary so
        // test fixtures that save/restore `s_Objects` via reflection keep working unchanged.
        static readonly SlotMap s_Objects = new SlotMap();
        static int s_NextRuntimeId = -2;
        static int s_NextAssetId = 2;
        static long s_GameObjectCreationOrder;
        [ThreadStatic] static bool t_RegisterAsAsset;

        sealed class SlotMap : IDictionary
        {
            const int MaxDenseSlot = 4_000_000;
            const int MaxSparseGap = 4096;

            WeakReference<Object>[] m_Assets = Array.Empty<WeakReference<Object>>();
            WeakReference<Object>[] m_Runtime = Array.Empty<WeakReference<Object>>();
            int m_AssetLimit;
            int m_RuntimeLimit;
            Dictionary<int, WeakReference<Object>> m_Overflow;
            int m_HasOverflow;

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal WeakReference<Object> FindFast(int id)
            {
                if (id > 0 && (id & 1) == 0)
                {
                    int slot = (id >> 1) - 1;
                    var arr = Volatile.Read(ref m_Assets);
                    if ((uint)slot < (uint)arr.Length)
                    {
                        var wr = Volatile.Read(ref arr[slot]);
                        if (wr != null) return wr;
                    }
                }
                else if (id < 0 && id != int.MinValue && (id & 1) == 0)
                {
                    int slot = ((-id) >> 1) - 1;
                    var arr = Volatile.Read(ref m_Runtime);
                    if ((uint)slot < (uint)arr.Length)
                    {
                        var wr = Volatile.Read(ref arr[slot]);
                        if (wr != null) return wr;
                    }
                }
                if (Volatile.Read(ref m_HasOverflow) == 0) return null;
                lock (this)
                    return m_Overflow != null && m_Overflow.TryGetValue(id, out var found) ? found : null;
            }

            internal void Set(int id, WeakReference<Object> value)
            {
                // Keep any ID already stored in overflow in place so lock-free readers in FindFast
                // never observe a transient miss during an overflow-to-dense migration.
                if (m_Overflow != null && m_Overflow.ContainsKey(id))
                {
                    m_Overflow[id] = value;
                    return;
                }
                if (id > 0 && (id & 1) == 0)
                {
                    int slot = (id >> 1) - 1;
                    if (slot <= MaxDenseSlot && (slot < m_Assets.Length || slot <= m_AssetLimit + MaxSparseGap))
                    {
                        SetDense(ref m_Assets, ref m_AssetLimit, slot, value);
                        return;
                    }
                }
                else if (id < 0 && id != int.MinValue && (id & 1) == 0)
                {
                    int slot = ((-id) >> 1) - 1;
                    if (slot <= MaxDenseSlot && (slot < m_Runtime.Length || slot <= m_RuntimeLimit + MaxSparseGap))
                    {
                        SetDense(ref m_Runtime, ref m_RuntimeLimit, slot, value);
                        return;
                    }
                }
                m_Overflow ??= new Dictionary<int, WeakReference<Object>>();
                m_Overflow[id] = value;
                Volatile.Write(ref m_HasOverflow, 1);
            }

            static void SetDense(ref WeakReference<Object>[] array, ref int limit, int slot, WeakReference<Object> value)
            {
                var arr = array;
                if (slot >= arr.Length)
                {
                    int nextLen = arr.Length == 0 ? 64 : arr.Length;
                    while (nextLen <= slot)
                        nextLen = nextLen >= MaxDenseSlot / 2 ? MaxDenseSlot + 1 : nextLen * 2;
                    var grown = new WeakReference<Object>[nextLen];
                    if (arr.Length > 0) Array.Copy(arr, grown, arr.Length);
                    grown[slot] = value;
                    Volatile.Write(ref array, grown);
                }
                else
                {
                    Volatile.Write(ref arr[slot], value);
                }
                if (slot + 1 > limit) limit = slot + 1;
            }

            internal void RemoveId(int id)
            {
                if (id > 0 && (id & 1) == 0)
                {
                    int slot = (id >> 1) - 1;
                    if ((uint)slot < (uint)m_Assets.Length)
                    {
                        Volatile.Write(ref m_Assets[slot], null);
                        if (slot + 1 == m_AssetLimit) TrimLimit(m_Assets, ref m_AssetLimit);
                    }
                }
                else if (id < 0 && id != int.MinValue && (id & 1) == 0)
                {
                    int slot = ((-id) >> 1) - 1;
                    if ((uint)slot < (uint)m_Runtime.Length)
                    {
                        Volatile.Write(ref m_Runtime[slot], null);
                        if (slot + 1 == m_RuntimeLimit) TrimLimit(m_Runtime, ref m_RuntimeLimit);
                    }
                }
                RemoveOverflow(id);
            }

            void RemoveOverflow(int id)
            {
                if (m_Overflow != null && m_Overflow.Remove(id) && m_Overflow.Count == 0)
                    Volatile.Write(ref m_HasOverflow, 0);
            }

            static void TrimLimit(WeakReference<Object>[] arr, ref int limit)
            {
                int i = limit;
                while (i > 0 && arr[i - 1] == null) i--;
                limit = i;
            }

            internal void CollectMatching(Type type, List<Object> result)
            {
                CollectArray(m_Assets, m_AssetLimit, type, result);
                CollectArray(m_Runtime, m_RuntimeLimit, type, result);
                if (m_Overflow != null)
                {
                    foreach (var weak in m_Overflow.Values)
                        if (weak.TryGetTarget(out var obj) && !obj.m_Destroyed && type.IsInstanceOfType(obj))
                            result.Add(obj);
                }
            }

            static void CollectArray(WeakReference<Object>[] arr, int limit, Type type, List<Object> result)
            {
                int count = Math.Min(limit, arr.Length);
                for (int i = 0; i < count; i++)
                {
                    var weak = arr[i];
                    if (weak != null && weak.TryGetTarget(out var obj) && !obj.m_Destroyed && type.IsInstanceOfType(obj))
                        result.Add(obj);
                }
            }

            internal void CollectMatching<T>(List<T> result) where T : Object
            {
                CollectArray<T>(m_Assets, m_AssetLimit, result);
                CollectArray<T>(m_Runtime, m_RuntimeLimit, result);
                if (m_Overflow != null)
                {
                    foreach (var weak in m_Overflow.Values)
                        if (weak.TryGetTarget(out var obj) && !obj.m_Destroyed && obj is T typed)
                            result.Add(typed);
                }
            }

            static void CollectArray<T>(WeakReference<Object>[] arr, int limit, List<T> result) where T : Object
            {
                int count = Math.Min(limit, arr.Length);
                for (int i = 0; i < count; i++)
                {
                    var weak = arr[i];
                    if (weak != null && weak.TryGetTarget(out var obj) && !obj.m_Destroyed && obj is T typed)
                        result.Add(typed);
                }
            }

            internal void RemoveDomainObjects(System.Runtime.Loader.AssemblyLoadContext oldContext, List<Object> removed)
            {
                RemoveDomainArray(m_Assets, ref m_AssetLimit, oldContext, removed);
                RemoveDomainArray(m_Runtime, ref m_RuntimeLimit, oldContext, removed);
                if (m_Overflow != null && m_Overflow.Count > 0)
                {
                    List<int> overflowIds = null;
                    foreach (var pair in m_Overflow)
                    {
                        if (pair.Value.TryGetTarget(out var obj) && GameDomain.BelongsTo(obj.GetType(), oldContext))
                        {
                            (overflowIds ??= new List<int>()).Add(pair.Key);
                            removed.Add(obj);
                        }
                    }
                    if (overflowIds != null)
                    {
                        foreach (var id in overflowIds) m_Overflow.Remove(id);
                        if (m_Overflow.Count == 0) Volatile.Write(ref m_HasOverflow, 0);
                    }
                }
            }

            static void RemoveDomainArray(WeakReference<Object>[] arr, ref int limit, System.Runtime.Loader.AssemblyLoadContext oldContext, List<Object> removed)
            {
                int count = Math.Min(limit, arr.Length);
                for (int i = 0; i < count; i++)
                {
                    var weak = arr[i];
                    if (weak != null && weak.TryGetTarget(out var obj) && GameDomain.BelongsTo(obj.GetType(), oldContext))
                    {
                        Volatile.Write(ref arr[i], null);
                        removed.Add(obj);
                    }
                }
                TrimLimit(arr, ref limit);
            }

            internal void CompactDead()
            {
                CompactArray(m_Assets, ref m_AssetLimit);
                CompactArray(m_Runtime, ref m_RuntimeLimit);
                if (m_Overflow != null && m_Overflow.Count > 0)
                {
                    List<int> dead = null;
                    foreach (var pair in m_Overflow)
                        if (!pair.Value.TryGetTarget(out _)) (dead ??= new List<int>()).Add(pair.Key);
                    if (dead != null)
                    {
                        foreach (var id in dead) m_Overflow.Remove(id);
                        if (m_Overflow.Count == 0) Volatile.Write(ref m_HasOverflow, 0);
                    }
                }
            }

            static void CompactArray(WeakReference<Object>[] arr, ref int limit)
            {
                int count = Math.Min(limit, arr.Length);
                int newLimit = 0;
                for (int i = 0; i < count; i++)
                {
                    var weak = arr[i];
                    if (weak == null) continue;
                    if (!weak.TryGetTarget(out _))
                        Volatile.Write(ref arr[i], null);
                    else
                        newLimit = i + 1;
                }
                limit = newLimit;
            }

            // ------------------------------------------------------------------ IDictionary (test fixture save/restore)

            public void Clear()
            {
                lock (this)
                {
                    Volatile.Write(ref m_Assets, Array.Empty<WeakReference<Object>>());
                    Volatile.Write(ref m_Runtime, Array.Empty<WeakReference<Object>>());
                    m_AssetLimit = 0;
                    m_RuntimeLimit = 0;
                    m_Overflow?.Clear();
                    Volatile.Write(ref m_HasOverflow, 0);
                }
            }

            public object this[object key]
            {
                get => key is int id ? FindFast(id) : null;
                set
                {
                    lock (this) Set((int)key, (WeakReference<Object>)value);
                }
            }

            public void Add(object key, object value)
            {
                lock (this) Set((int)key, (WeakReference<Object>)value);
            }

            public void Remove(object key)
            {
                if (key is int id) lock (this) RemoveId(id);
            }

            public bool Contains(object key) => key is int id && FindFast(id) != null;

            List<DictionaryEntry> SnapshotEntries()
            {
                var list = new List<DictionaryEntry>();
                lock (this)
                {
                    int assetCount = Math.Min(m_AssetLimit, m_Assets.Length);
                    for (int i = 0; i < assetCount; i++)
                        if (m_Assets[i] != null) list.Add(new DictionaryEntry((i + 1) * 2, m_Assets[i]));
                    int runtimeCount = Math.Min(m_RuntimeLimit, m_Runtime.Length);
                    for (int i = 0; i < runtimeCount; i++)
                        if (m_Runtime[i] != null) list.Add(new DictionaryEntry(-((i + 1) * 2), m_Runtime[i]));
                    if (m_Overflow != null)
                        foreach (var pair in m_Overflow)
                            list.Add(new DictionaryEntry(pair.Key, pair.Value));
                }
                return list;
            }

            public int Count => SnapshotEntries().Count;

            public ICollection Keys
            {
                get
                {
                    var entries = SnapshotEntries();
                    var keys = new object[entries.Count];
                    for (int i = 0; i < entries.Count; i++) keys[i] = entries[i].Key;
                    return keys;
                }
            }

            public ICollection Values
            {
                get
                {
                    var entries = SnapshotEntries();
                    var vals = new object[entries.Count];
                    for (int i = 0; i < entries.Count; i++) vals[i] = entries[i].Value;
                    return vals;
                }
            }

            public bool IsFixedSize => false;
            public bool IsReadOnly => false;
            public bool IsSynchronized => false;
            public object SyncRoot => this;

            public void CopyTo(Array array, int index)
            {
                var entries = SnapshotEntries();
                for (int i = 0; i < entries.Count; i++) array.SetValue(entries[i], index + i);
            }

            public IDictionaryEnumerator GetEnumerator() => new EntryEnumerator(SnapshotEntries());
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

            sealed class EntryEnumerator : IDictionaryEnumerator
            {
                readonly List<DictionaryEntry> m_Entries;
                int m_Index = -1;
                internal EntryEnumerator(List<DictionaryEntry> entries) { m_Entries = entries; }
                public DictionaryEntry Entry => m_Entries[m_Index];
                public object Key => m_Entries[m_Index].Key;
                public object Value => m_Entries[m_Index].Value;
                public object Current => m_Entries[m_Index];
                public bool MoveNext() => ++m_Index < m_Entries.Count;
                public void Reset() => m_Index = -1;
            }
        }

        internal static int Register(Object obj)
        {
            int id;
            var weak = new WeakReference<Object>(obj);
            lock (s_Objects)
            {
                if (obj is GameObject go) go.m_CreationOrder = ++s_GameObjectCreationOrder;
                if (t_RegisterAsAsset)
                {
                    id = s_NextAssetId;
                    s_NextAssetId += 2;
                }
                else
                {
                    id = s_NextRuntimeId;
                    s_NextRuntimeId -= 2;
                }
                s_Objects.Set(id, weak);
            }
            return id;
        }

        internal static int ReserveAssetId()
        {
            lock (s_Objects)
            {
                int id = s_NextAssetId;
                s_NextAssetId += 2;
                return id;
            }
        }

        /// <summary>Constructing loaded file objects with positive IDs; asset persistence is separate.</summary>
        internal static AssetIdScope AsAssets() => new AssetIdScope(true);

        /// <summary>Constructing objects with negative (runtime) IDs inside an <see cref="AsAssets"/> scope.</summary>
        internal static AssetIdScope AsRuntime() => new AssetIdScope(false);

        internal readonly struct AssetIdScope : IDisposable
        {
            readonly bool active;
            readonly bool previous;
            internal AssetIdScope(bool value)
            {
                active = true;
                previous = t_RegisterAsAsset;
                t_RegisterAsAsset = value;
            }
            public void Dispose()
            {
                if (active) t_RegisterAsAsset = previous;
            }
        }

        static readonly Dictionary<(string Guid, long FileId, int Type), int> s_MissingByRef = new Dictionary<(string, long, int), int>();
        static readonly Dictionary<int, ObjectRef> s_MissingRefs = new Dictionary<int, ObjectRef>();

        /// <summary>An asset id no object will ever have, the same for every reference to one
        /// missing target (a LazyLoadReference to a deleted asset is set but broken), retaining
        /// the serialized <see cref="ObjectRef"/> so saving preserves external broken references
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/lazyinstance yamlSave.*).</summary>
        internal static int MissingId(ObjectRef reference)
        {
            var key = (reference.Guid ?? "", reference.FileId, reference.Type);
            lock (s_Objects)
            {
                if (s_MissingByRef.TryGetValue(key, out var id)) return id;
                id = s_NextAssetId;
                s_NextAssetId += 2;
                s_MissingByRef[key] = id;
                s_MissingRefs[id] = reference;
                return id;
            }
        }

        internal static bool TryGetMissingReference(int id, out ObjectRef reference)
        {
            lock (s_Objects) return s_MissingRefs.TryGetValue(id, out reference);
        }

        internal static void ReplaceWrapper(Object obj)
        {
            var weak = new WeakReference<Object>(obj);
            lock (s_Objects) s_Objects.Set(obj.m_InstanceID, weak);
        }

        internal static void ReassignId(Object obj, int id)
        {
            int oldId = obj.m_InstanceID;
            if (oldId == id) return;
            var weak = new WeakReference<Object>(obj);
            lock (s_Objects)
            {
                s_Objects.RemoveId(oldId);
                obj.m_InstanceID = id;
                s_Objects.Set(id, weak);
            }
            if (obj is Transform tr) tr.SyncInstanceIdToNative(id);
            AssetDatabaseRuntime.OnObjectIdReassigned(obj, oldId, id);
            ObjectDispatch.IdReassigned(obj, oldId, id);
        }

        internal static void Unregister(Object obj)
        {
            Gizmos.Untrack(obj);
            lock (s_Objects) s_Objects.RemoveId(obj.m_InstanceID);
        }

        internal static void UnregisterDomainObjects(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            var removed = new List<Object>();
            lock (s_Objects) s_Objects.RemoveDomainObjects(oldContext, removed);
            for (int i = 0; i < removed.Count; i++)
            {
                var obj = removed[i];
                EditorHooks.Current.ClearDirty(obj);
                Gizmos.Untrack(obj);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static Object FindById(int id)
        {
            var weak = s_Objects.FindFast(id);
            return weak != null && weak.TryGetTarget(out var obj) && !obj.m_Destroyed ? obj : null;
        }

        /// <summary>The objects as the array Unity's native side makes for a query by type: its
        /// elements are of that type (`(Camera[])FindObjectsOfType(typeof(Camera))` works), even
        /// when empty.</summary>
        internal static Object[] TypedArray(Type type, List<Object> objects)
        {
            if (!typeof(Object).IsAssignableFrom(type)) return objects.ToArray();
            var array = (Object[])Array.CreateInstance(type, objects.Count);
            objects.CopyTo(array);
            return array;
        }

        /// <summary>Every live object of a type, assets included (Resources.FindObjectsOfTypeAll).</summary>
        internal static List<Object> All(Type type)
        {
            var result = new List<Object>();
            lock (s_Objects) s_Objects.CollectMatching(type, result);
            result.Sort((a, b) => a.m_InstanceID.CompareTo(b.m_InstanceID));
            return result;
        }

        internal static List<T> All<T>() where T : Object
        {
            var result = new List<T>();
            lock (s_Objects) s_Objects.CollectMatching(result);
            result.Sort((a, b) => a.m_InstanceID.CompareTo(b.m_InstanceID));
            return result;
        }

        /// <summary>Objects of loaded scenes (and runtime objects that are not assets), without the
        /// ones marked DontSave (as Unity's FindObjectsByType documents).</summary>
        internal static List<Object> FindSceneObjects(Type type, bool includeInactive, bool sorted)
        {
            var result = new List<Object>();
            if (typeof(Component).IsAssignableFrom(type) || type.IsInterface)
            {
                foreach (var go in SceneRegistry.AllGameObjects(includeInactive))
                {
                    if ((go.HideFlagsNoThrow & HideFlags.DontSave) == HideFlags.DontSave) continue;
                    var comps = go.m_Components;
                    for (int i = 0; i < comps.Count; i++)
                    {
                        var c = comps[i];
                        if (!c.m_Destroyed && type.IsInstanceOfType(c))
                            result.Add(c);
                    }
                }
            }
            else if (type == typeof(GameObject) || type == typeof(Object))
            {
                bool includeComponents = type == typeof(Object);
                foreach (var go in SceneRegistry.AllGameObjects(includeInactive))
                {
                    if ((go.HideFlagsNoThrow & HideFlags.DontSave) == HideFlags.DontSave) continue;
                    result.Add(go);
                    if (includeComponents)
                    {
                        var comps = go.m_Components;
                        for (int i = 0; i < comps.Count; i++)
                            if (!comps[i].m_Destroyed) result.Add(comps[i]);
                    }
                }
            }
            else
            {
                // ScriptableObjects and other non-scene objects that are loaded.
                foreach (var obj in All(type))
                    if (!(obj is GameObject) && !(obj is Component) && !(Compat.UnloadAssetKindsMeasured && obj.IsAssetUnloaded))
                        result.Add(obj);
            }
            if (sorted) result.Sort((a, b) => a.m_InstanceID.CompareTo(b.m_InstanceID));
            return result;
        }

        /// <summary>Generic fast path for FindObjectsByType&lt;T&gt; / FindObjectsOfType&lt;T&gt;:
        /// avoids Type.IsInstanceOfType and the extra Array.CreateInstance + Cast&lt;T&gt; copy.</summary>
        internal static T[] FindSceneObjects<T>(bool includeInactive, bool sorted) where T : Object
        {
            var result = new List<T>();
            if (typeof(Component).IsAssignableFrom(typeof(T)) || typeof(T).IsInterface)
            {
                foreach (var go in SceneRegistry.AllGameObjects(includeInactive))
                {
                    if ((go.HideFlagsNoThrow & HideFlags.DontSave) == HideFlags.DontSave) continue;
                    var comps = go.m_Components;
                    for (int i = 0; i < comps.Count; i++)
                    {
                        var c = comps[i];
                        if (!c.m_Destroyed && c is T typed)
                            result.Add(typed);
                    }
                }
            }
            else if (typeof(T) == typeof(GameObject) || typeof(T) == typeof(Object))
            {
                bool includeComponents = typeof(T) == typeof(Object);
                foreach (var go in SceneRegistry.AllGameObjects(includeInactive))
                {
                    if ((go.HideFlagsNoThrow & HideFlags.DontSave) == HideFlags.DontSave) continue;
                    result.Add((T)(Object)go);
                    if (includeComponents)
                    {
                        var comps = go.m_Components;
                        for (int i = 0; i < comps.Count; i++)
                            if (!comps[i].m_Destroyed) result.Add((T)(Object)comps[i]);
                    }
                }
            }
            else
            {
                foreach (var obj in All<T>())
                    if (!(obj is GameObject) && !(obj is Component) && !(Compat.UnloadAssetKindsMeasured && obj.IsAssetUnloaded))
                        result.Add(obj);
            }
            if (result.Count == 0) return Array.Empty<T>();
            if (sorted) result.Sort((a, b) => a.m_InstanceID.CompareTo(b.m_InstanceID));
            return result.ToArray();
        }

        /// <summary>Returns the matching scene object with the lowest <see cref="Object.m_InstanceID"/>
        /// (matching <see cref="FindSceneObjects(Type, bool, bool)"/> with <c>sorted: true</c> and Unity
        /// 6000.0.71f1's <c>FindObjectOfType</c> / <c>FindFirstObjectByType</c>) without allocating.</summary>
        internal static Object FindFirstSceneObject(Type type, bool includeInactive)
        {
            if (typeof(Component).IsAssignableFrom(type) || type.IsInterface)
            {
                Object best = null;
                int bestId = int.MaxValue;
                foreach (var go in SceneRegistry.AllGameObjects(includeInactive))
                {
                    if ((go.HideFlagsNoThrow & HideFlags.DontSave) == HideFlags.DontSave) continue;
                    var comps = go.m_Components;
                    for (int i = 0; i < comps.Count; i++)
                    {
                        var c = comps[i];
                        if (!c.m_Destroyed && type.IsInstanceOfType(c) && (best == null || c.m_InstanceID < bestId))
                        {
                            best = c;
                            bestId = c.m_InstanceID;
                        }
                    }
                }
                return best;
            }
            if (type == typeof(GameObject) || type == typeof(Object))
            {
                bool includeComponents = type == typeof(Object);
                Object best = null;
                int bestId = int.MaxValue;
                foreach (var go in SceneRegistry.AllGameObjects(includeInactive))
                {
                    if ((go.HideFlagsNoThrow & HideFlags.DontSave) == HideFlags.DontSave) continue;
                    if (best == null || go.m_InstanceID < bestId)
                    {
                        best = go;
                        bestId = go.m_InstanceID;
                    }
                    if (includeComponents)
                    {
                        var comps = go.m_Components;
                        for (int i = 0; i < comps.Count; i++)
                        {
                            var c = comps[i];
                            if (!c.m_Destroyed && (best == null || c.m_InstanceID < bestId))
                            {
                                best = c;
                                bestId = c.m_InstanceID;
                            }
                        }
                    }
                }
                return best;
            }
            foreach (var obj in All(type))
                if (!(obj is GameObject) && !(obj is Component) && !(Compat.UnloadAssetKindsMeasured && obj.IsAssetUnloaded))
                    return obj;
            return null;
        }

        internal static T FindFirstSceneObject<T>(bool includeInactive) where T : Object
        {
            if (typeof(Component).IsAssignableFrom(typeof(T)) || typeof(T).IsInterface)
            {
                T best = null;
                int bestId = int.MaxValue;
                foreach (var go in SceneRegistry.AllGameObjects(includeInactive))
                {
                    if ((go.HideFlagsNoThrow & HideFlags.DontSave) == HideFlags.DontSave) continue;
                    var comps = go.m_Components;
                    for (int i = 0; i < comps.Count; i++)
                    {
                        var c = comps[i];
                        if (!c.m_Destroyed && c is T typed && (best == null || c.m_InstanceID < bestId))
                        {
                            best = typed;
                            bestId = c.m_InstanceID;
                        }
                    }
                }
                return best;
            }
            if (typeof(T) == typeof(GameObject) || typeof(T) == typeof(Object))
            {
                bool includeComponents = typeof(T) == typeof(Object);
                T best = null;
                int bestId = int.MaxValue;
                foreach (var go in SceneRegistry.AllGameObjects(includeInactive))
                {
                    if ((go.HideFlagsNoThrow & HideFlags.DontSave) == HideFlags.DontSave) continue;
                    if (best == null || go.m_InstanceID < bestId)
                    {
                        best = (T)(Object)go;
                        bestId = go.m_InstanceID;
                    }
                    if (includeComponents)
                    {
                        var comps = go.m_Components;
                        for (int i = 0; i < comps.Count; i++)
                        {
                            var c = comps[i];
                            if (!c.m_Destroyed && (best == null || c.m_InstanceID < bestId))
                            {
                                best = (T)(Object)c;
                                bestId = c.m_InstanceID;
                            }
                        }
                    }
                }
                return best;
            }
            foreach (var obj in All<T>())
                if (!(obj is GameObject) && !(obj is Component) && !(Compat.UnloadAssetKindsMeasured && obj.IsAssetUnloaded))
                    return obj;
            return null;
        }

        internal static Object FindAnySceneObject(Type type, bool includeInactive)
        {
            if (typeof(Component).IsAssignableFrom(type) || type.IsInterface)
            {
                foreach (var go in SceneRegistry.AllGameObjects(includeInactive))
                {
                    if ((go.HideFlagsNoThrow & HideFlags.DontSave) == HideFlags.DontSave) continue;
                    var comps = go.m_Components;
                    for (int i = 0; i < comps.Count; i++)
                    {
                        var c = comps[i];
                        if (!c.m_Destroyed && type.IsInstanceOfType(c))
                            return c;
                    }
                }
                return null;
            }
            if (type == typeof(GameObject) || type == typeof(Object))
            {
                foreach (var go in SceneRegistry.AllGameObjects(includeInactive))
                {
                    if ((go.HideFlagsNoThrow & HideFlags.DontSave) == HideFlags.DontSave) continue;
                    return go;
                }
                return null;
            }
            foreach (var obj in All(type))
                if (!(obj is GameObject) && !(obj is Component) && !(Compat.UnloadAssetKindsMeasured && obj.IsAssetUnloaded))
                    return obj;
            return null;
        }

        internal static T FindAnySceneObject<T>(bool includeInactive) where T : Object
        {
            if (typeof(Component).IsAssignableFrom(typeof(T)) || typeof(T).IsInterface)
            {
                foreach (var go in SceneRegistry.AllGameObjects(includeInactive))
                {
                    if ((go.HideFlagsNoThrow & HideFlags.DontSave) == HideFlags.DontSave) continue;
                    var comps = go.m_Components;
                    for (int i = 0; i < comps.Count; i++)
                    {
                        var c = comps[i];
                        if (!c.m_Destroyed && c is T typed)
                            return typed;
                    }
                }
                return null;
            }
            if (typeof(T) == typeof(GameObject) || typeof(T) == typeof(Object))
            {
                foreach (var go in SceneRegistry.AllGameObjects(includeInactive))
                {
                    if ((go.HideFlagsNoThrow & HideFlags.DontSave) == HideFlags.DontSave) continue;
                    return (T)(Object)go;
                }
                return null;
            }
            foreach (var obj in All<T>())
                if (!(obj is GameObject) && !(obj is Component) && !(Compat.UnloadAssetKindsMeasured && obj.IsAssetUnloaded))
                    return obj;
            return null;
        }

        /// <summary>Drops entries of collected objects; called on scene unloads.</summary>
        internal static void Compact()
        {
            lock (s_Objects) s_Objects.CompactDead();
        }
    }
}
