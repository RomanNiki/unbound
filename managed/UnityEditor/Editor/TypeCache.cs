using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Unbound.Runtime;

namespace UnityEditor
{
    /// <summary>
    /// Types, methods and fields of the loaded assemblies (the game's and the engine's) by base
    /// type or attribute, found by reflection on first use of each query and kept.
    /// </summary>
    public static partial class TypeCache
    {
        static readonly Dictionary<(string, Type, string), Array> s_Cache = new Dictionary<(string, Type, string), Array>();
        /// <summary>The assembly list the cache was built from (a hot reload replaces it).</summary>
        static IReadOnlyList<Assembly> s_CachedFor;
        static int s_CachedGeneration = -1;
        static int s_CachedAssemblyCount;
        static Assembly[] s_DomainAssemblies;
        static Type[][] s_DomainAssemblyTypes;
        static HashSet<Assembly> s_GameAssemblies;
        static Dictionary<string, List<Assembly>> s_DirectReferencers;
        static List<Assembly> s_UnprunableAssemblies;
        static Dictionary<string, HashSet<Assembly>> s_TransitiveReferencers;

        static void ResetDomainStateUnlocked()
        {
            s_Cache.Clear();
            s_CachedFor = null;
            s_CachedGeneration = -1;
            s_CachedAssemblyCount = 0;
            s_DomainAssemblies = null;
            s_DomainAssemblyTypes = null;
            s_GameAssemblies = null;
            s_DirectReferencers = null;
            s_UnprunableAssemblies = null;
            s_TransitiveReferencers = null;
        }

        internal static void Clear()
        {
            lock (s_Cache)
                ResetDomainStateUnlocked();
        }

        internal static ulong GetCurrentAge() => 0;

        static void EnsureDomainSnapshotUnlocked()
        {
            var current = GameDomain.Assemblies();
            int gen = GameDomain.Generation;
            int count = current.Count;
            if (ReferenceEquals(s_CachedFor, current)
                && s_CachedGeneration == gen
                && s_CachedAssemblyCount == count
                && s_DomainAssemblies != null)
            {
                return;
            }
            ResetDomainStateUnlocked();
            s_CachedFor = current;
            s_CachedGeneration = gen;
            s_CachedAssemblyCount = count;

            var engineCore = typeof(UnityEngine.Object).Assembly;
            var engineEditor = typeof(TypeCache).Assembly;
            var seen = new HashSet<Assembly>();
            var list = new List<Assembly>(count + 2);
            var gameSet = new HashSet<Assembly>();
            for (int i = 0; i < count; i++)
            {
                var a = current[i];
                if (a != null && seen.Add(a))
                {
                    list.Add(a);
                    if (a != engineCore && a != engineEditor)
                        gameSet.Add(a);
                }
            }
            if (seen.Add(engineCore)) list.Add(engineCore);
            if (seen.Add(engineEditor)) list.Add(engineEditor);

            s_DomainAssemblies = list.ToArray();
            s_DomainAssemblyTypes = new Type[s_DomainAssemblies.Length][];
            s_GameAssemblies = gameSet;
            s_TransitiveReferencers = new Dictionary<string, HashSet<Assembly>>(StringComparer.OrdinalIgnoreCase);
        }

        static HashSet<Assembly> TransitiveReferencersUnlocked(Type key)
        {
            if (key == null || s_GameAssemblies == null || !s_GameAssemblies.Contains(key.Assembly))
                return null;
            var keyName = key.Assembly.GetName().Name;
            if (string.IsNullOrEmpty(keyName)) return null;
            if (s_TransitiveReferencers.TryGetValue(keyName, out var cached)) return cached;

            if (s_DirectReferencers == null)
            {
                var direct = new Dictionary<string, List<Assembly>>(StringComparer.OrdinalIgnoreCase);
                List<Assembly> unprunable = null;
                foreach (var a in s_DomainAssemblies)
                {
                    AssemblyName[] refs;
                    try { refs = a.GetReferencedAssemblies(); }
                    catch (Exception)
                    {
                        (unprunable ??= new List<Assembly>()).Add(a);
                        continue;
                    }
                    for (int r = 0; r < refs.Length; r++)
                    {
                        var refName = refs[r].Name;
                        if (string.IsNullOrEmpty(refName)) continue;
                        if (!direct.TryGetValue(refName, out var referencers))
                            direct[refName] = referencers = new List<Assembly>();
                        referencers.Add(a);
                    }
                }
                s_DirectReferencers = direct;
                s_UnprunableAssemblies = unprunable;
            }

            var reached = new HashSet<Assembly>();
            var queue = new Queue<string>();
            var visitedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (visitedNames.Add(keyName)) queue.Enqueue(keyName);
            foreach (var a in s_DomainAssemblies)
                if (a == key.Assembly || string.Equals(a.GetName().Name, keyName, StringComparison.OrdinalIgnoreCase))
                    reached.Add(a);
            if (s_UnprunableAssemblies != null)
            {
                for (int i = 0; i < s_UnprunableAssemblies.Count; i++)
                    reached.Add(s_UnprunableAssemblies[i]);
            }
            while (queue.Count > 0)
            {
                var name = queue.Dequeue();
                if (!s_DirectReferencers.TryGetValue(name, out var referencers)) continue;
                for (int i = 0; i < referencers.Count; i++)
                {
                    var refAsm = referencers[i];
                    if (reached.Add(refAsm))
                    {
                        var nextName = refAsm.GetName().Name;
                        if (!string.IsNullOrEmpty(nextName) && visitedNames.Add(nextName))
                            queue.Enqueue(nextName);
                    }
                }
            }
            s_TransitiveReferencers[keyName] = reached;
            return reached;
        }

        static Type[] CachedTypes(int assemblyIndex, Assembly[] assemblies, Type[][] typesCache)
        {
            var cached = Volatile.Read(ref typesCache[assemblyIndex]);
            if (cached != null) return cached;
            var loaded = Types(assemblies[assemblyIndex]);
            return Interlocked.CompareExchange(ref typesCache[assemblyIndex], loaded, null) ?? loaded;
        }

        static Type[] Types(Assembly a)
        {
            try { return a.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return Array.FindAll(e.Types, t => t != null); }
        }

        static T[] Query<T>(string kind, Type key, string assemblyName, Func<Type[], List<T>> find)
        {
            lock (s_Cache)
            {
                EnsureDomainSnapshotUnlocked();
                if (s_Cache.TryGetValue((kind, key, assemblyName), out var cached)) return (T[])cached;

                var assemblies = s_DomainAssemblies;
                var typesCache = s_DomainAssemblyTypes;
                var allowed = TransitiveReferencersUnlocked(key);
                var targetIndices = new List<int>(allowed != null ? allowed.Count : assemblies.Length);
                for (int i = 0; i < assemblies.Length; i++)
                {
                    var a = assemblies[i];
                    if (assemblyName != null && !string.Equals(a.GetName().Name, assemblyName, StringComparison.Ordinal)) continue;
                    if (allowed != null && !allowed.Contains(a)) continue;
                    targetIndices.Add(i);
                }

                var list = new List<T>();
                if (targetIndices.Count > 16 && Environment.ProcessorCount > 1)
                {
                    var buckets = new List<T>[targetIndices.Count];
                    int workers = Math.Min(Environment.ProcessorCount, 12);
                    Parallel.For(0, targetIndices.Count, new ParallelOptions { MaxDegreeOfParallelism = workers }, slot =>
                    {
                        try { buckets[slot] = find(CachedTypes(targetIndices[slot], assemblies, typesCache)); }
                        catch (Exception) { }
                    });
                    for (int slot = 0; slot < buckets.Length; slot++)
                        if (buckets[slot] != null) list.AddRange(buckets[slot]);
                }
                else
                {
                    for (int slot = 0; slot < targetIndices.Count; slot++)
                    {
                        try
                        {
                            var found = find(CachedTypes(targetIndices[slot], assemblies, typesCache));
                            if (found != null) list.AddRange(found);
                        }
                        catch (Exception) { }
                    }
                }
                var result = list.ToArray();
                s_Cache[(kind, key, assemblyName)] = result;
                return result;
            }
        }

        const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

        static List<Type> Derived(Type[] types, Type parent)
        {
            List<Type> found = null;
            bool isGenericDef = parent.IsGenericTypeDefinition;
            for (int i = 0; i < types.Length; i++)
            {
                var t = types[i];
                if (t == parent) continue;
                if (isGenericDef ? DerivesFromGeneric(t, parent) : parent.IsAssignableFrom(t))
                    (found ??= new List<Type>()).Add(t);
            }
            return found;
        }

        static bool DerivesFromGeneric(Type t, Type definition)
        {
            for (var b = t.BaseType; b != null; b = b.BaseType)
                if (b.IsGenericType && b.GetGenericTypeDefinition() == definition) return true;
            foreach (var i in t.GetInterfaces())
                if (i.IsGenericType && i.GetGenericTypeDefinition() == definition) return true;
            return false;
        }

        static List<Type> WithAttribute(Type[] types, Type attribute)
        {
            List<Type> found = null;
            for (int i = 0; i < types.Length; i++)
            {
                var t = types[i];
                if (t.IsDefined(attribute, false))
                    (found ??= new List<Type>()).Add(t);
            }
            return found;
        }

        static List<MethodInfo> MethodsWith(Type[] types, Type attribute)
        {
            List<MethodInfo> found = null;
            for (int i = 0; i < types.Length; i++)
            {
                var t = types[i];
                if (t.IsEnum) continue;
                var methods = t.GetMethods(Members);
                for (int j = 0; j < methods.Length; j++)
                {
                    var m = methods[j];
                    if (m.IsDefined(attribute, false))
                        (found ??= new List<MethodInfo>()).Add(m);
                }
            }
            return found;
        }

        static List<FieldInfo> FieldsWith(Type[] types, Type attribute)
        {
            List<FieldInfo> found = null;
            for (int i = 0; i < types.Length; i++)
            {
                var fields = types[i].GetFields(Members);
                for (int j = 0; j < fields.Length; j++)
                {
                    var f = fields[j];
                    if (f.IsDefined(attribute, false))
                        (found ??= new List<FieldInfo>()).Add(f);
                }
            }
            return found;
        }

        public static TypeCollection GetTypesWithAttribute<T>() where T : Attribute => GetTypesWithAttribute(typeof(T));
        public static MethodCollection GetMethodsWithAttribute<T>() where T : Attribute => GetMethodsWithAttribute(typeof(T));
        public static FieldInfoCollection GetFieldsWithAttribute<T>() where T : Attribute => GetFieldsWithAttribute(typeof(T));
        public static TypeCollection GetTypesDerivedFrom<T>() => GetTypesDerivedFrom(typeof(T));
        public static TypeCollection GetTypesDerivedFrom(Type parentType) => GetTypesDerivedFrom(parentType, null);
        public static TypeCollection GetTypesWithAttribute(Type attrType) => GetTypesWithAttribute(attrType, null);
        public static MethodCollection GetMethodsWithAttribute(Type attrType) => GetMethodsWithAttribute(attrType, null);
        public static FieldInfoCollection GetFieldsWithAttribute(Type attrType) => GetFieldsWithAttribute(attrType, null);
        public static TypeCollection GetTypesWithAttribute<T>(string assemblyName) where T : Attribute => GetTypesWithAttribute(typeof(T), assemblyName);
        public static MethodCollection GetMethodsWithAttribute<T>(string assemblyName) where T : Attribute => GetMethodsWithAttribute(typeof(T), assemblyName);
        public static FieldInfoCollection GetFieldsWithAttribute<T>(string assemblyName) where T : Attribute => GetFieldsWithAttribute(typeof(T), assemblyName);
        public static TypeCollection GetTypesDerivedFrom<T>(string assemblyName) => GetTypesDerivedFrom(typeof(T), assemblyName);

        public static TypeCollection GetTypesDerivedFrom(Type parentType, string assemblyName) =>
            new TypeCollection(parentType == null ? null : Query("derived", parentType, assemblyName, types => Derived(types, parentType)));

        public static TypeCollection GetTypesWithAttribute(Type attrType, string assemblyName) =>
            new TypeCollection(attrType == null ? null : Query("types", attrType, assemblyName, types => WithAttribute(types, attrType)));

        public static MethodCollection GetMethodsWithAttribute(Type attrType, string assemblyName) =>
            new MethodCollection(attrType == null ? null : Query("methods", attrType, assemblyName, types => MethodsWith(types, attrType)));

        public static FieldInfoCollection GetFieldsWithAttribute(Type attrType, string assemblyName) =>
            new FieldInfoCollection(attrType == null ? null : Query("fields", attrType, assemblyName, types => FieldsWith(types, attrType)));

        public partial struct TypeCollection : IList<Type>, ICollection<Type>, IEnumerable<Type>, IEnumerable, IList, ICollection
        {
            readonly Type[] m_Items;

            internal TypeCollection(Type[] types) => m_Items = types ?? Array.Empty<Type>();

            Type[] Items => m_Items ?? Array.Empty<Type>();

            public int Count => Compat.DefaultConstructorStateMeasured ? m_Items.Length : Items.Length;
            [Unbound.EditorFaithful("Unity's answer too")] public bool IsReadOnly => true;
            [Unbound.EditorFaithful("Unity's answer too")] public bool IsFixedSize => true;
            [Unbound.EditorFaithful("Unity's answer too")] public bool IsSynchronized => true;
            object ICollection.SyncRoot => null;

            public Type this[int index]
            {
                get => Items[index];
                set => throw new NotSupportedException();
            }

            object IList.this[int index]
            {
                get => Items[index];
                set => throw new NotSupportedException();
            }

            public bool Contains(Type item) => Array.IndexOf(Items, item) >= 0;
            public bool Contains(object item) => item is Type t && Contains(t);
            public Enumerator GetEnumerator() => new Enumerator(ref this);
            public void CopyTo(Type[] array, int arrayIndex) => Items.CopyTo(array, arrayIndex);
            public void CopyTo(Array array, int arrayIndex) => Items.CopyTo(array, arrayIndex);
            public int IndexOf(Type item) => Array.IndexOf(Items, item);
            public int IndexOf(object item) => item is Type t ? IndexOf(t) : -1;

            IEnumerator<Type> IEnumerable<Type>.GetEnumerator() => GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            void ICollection<Type>.Add(Type item) => throw new NotSupportedException();
            void ICollection<Type>.Clear() => throw new NotSupportedException();
            bool ICollection<Type>.Remove(Type item) => throw new NotSupportedException();
            void IList<Type>.Insert(int index, Type item) => throw new NotSupportedException();
            void IList<Type>.RemoveAt(int index) => throw new NotSupportedException();
            int IList.Add(object value) => throw new NotSupportedException();
            void IList.Clear() => throw new NotSupportedException();
            void IList.Insert(int index, object value) => throw new NotSupportedException();
            void IList.Remove(object value) => throw new NotSupportedException();
            void IList.RemoveAt(int index) => throw new NotSupportedException();

            public partial struct Enumerator : IEnumerator<Type>, IEnumerator, IDisposable
            {
                readonly Type[] m_Items;
                int m_Index;

                internal Enumerator(ref TypeCollection collection)
                {
                    m_Items = collection.Items;
                    m_Index = -1;
                }

                [Unbound.EditorFaithful("Unity's enumerator holds nothing to release either")] public void Dispose() { }
                public bool MoveNext() => ++m_Index < m_Items.Length;
                void IEnumerator.Reset() => m_Index = -1;
                object IEnumerator.Current => Current;
                public Type Current => m_Items[m_Index];
            }
        }

        public partial struct MethodCollection : IList<MethodInfo>, ICollection<MethodInfo>, IEnumerable<MethodInfo>, IEnumerable, IList, ICollection
        {
            readonly MethodInfo[] m_Items;

            internal MethodCollection(MethodInfo[] methods) => m_Items = methods ?? Array.Empty<MethodInfo>();

            MethodInfo[] Items => m_Items ?? Array.Empty<MethodInfo>();

            public int Count => Compat.DefaultConstructorStateMeasured ? m_Items.Length : Items.Length;
            [Unbound.EditorFaithful("Unity's answer too")] public bool IsReadOnly => true;
            [Unbound.EditorFaithful("Unity's answer too")] public bool IsFixedSize => true;
            [Unbound.EditorFaithful("Unity's answer too")] public bool IsSynchronized => true;
            object ICollection.SyncRoot => null;

            public MethodInfo this[int index]
            {
                get => Items[index];
                set => throw new NotSupportedException();
            }

            object IList.this[int index]
            {
                get => Items[index];
                set => throw new NotSupportedException();
            }

            public bool Contains(MethodInfo item) => Array.IndexOf(Items, item) >= 0;
            public bool Contains(object item) => item is MethodInfo t && Contains(t);
            public Enumerator GetEnumerator() => new Enumerator(ref this);
            public void CopyTo(MethodInfo[] array, int arrayIndex) => Items.CopyTo(array, arrayIndex);
            public void CopyTo(Array array, int arrayIndex) => Items.CopyTo(array, arrayIndex);
            public int IndexOf(MethodInfo item) => Array.IndexOf(Items, item);
            public int IndexOf(object item) => item is MethodInfo t ? IndexOf(t) : -1;

            IEnumerator<MethodInfo> IEnumerable<MethodInfo>.GetEnumerator() => GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            void ICollection<MethodInfo>.Add(MethodInfo item) => throw new NotSupportedException();
            void ICollection<MethodInfo>.Clear() => throw new NotSupportedException();
            bool ICollection<MethodInfo>.Remove(MethodInfo item) => throw new NotSupportedException();
            void IList<MethodInfo>.Insert(int index, MethodInfo item) => throw new NotSupportedException();
            void IList<MethodInfo>.RemoveAt(int index) => throw new NotSupportedException();
            int IList.Add(object value) => throw new NotSupportedException();
            void IList.Clear() => throw new NotSupportedException();
            void IList.Insert(int index, object value) => throw new NotSupportedException();
            void IList.Remove(object value) => throw new NotSupportedException();
            void IList.RemoveAt(int index) => throw new NotSupportedException();

            public partial struct Enumerator : IEnumerator<MethodInfo>, IEnumerator, IDisposable
            {
                readonly MethodInfo[] m_Items;
                int m_Index;

                internal Enumerator(ref MethodCollection collection)
                {
                    m_Items = collection.Items;
                    m_Index = -1;
                }

                [Unbound.EditorFaithful("Unity's enumerator holds nothing to release either")] public void Dispose() { }
                public bool MoveNext() => ++m_Index < m_Items.Length;
                void IEnumerator.Reset() => m_Index = -1;
                object IEnumerator.Current => Current;
                public MethodInfo Current => m_Items[m_Index];
            }
        }

        public partial struct FieldInfoCollection : IList<FieldInfo>, ICollection<FieldInfo>, IEnumerable<FieldInfo>, IEnumerable, IList, ICollection
        {
            readonly FieldInfo[] m_Items;

            internal FieldInfoCollection(FieldInfo[] fields) => m_Items = fields ?? Array.Empty<FieldInfo>();

            FieldInfo[] Items => m_Items ?? Array.Empty<FieldInfo>();

            public int Count => Compat.DefaultConstructorStateMeasured ? m_Items.Length : Items.Length;
            [Unbound.EditorFaithful("Unity's answer too")] public bool IsReadOnly => true;
            [Unbound.EditorFaithful("Unity's answer too")] public bool IsFixedSize => true;
            [Unbound.EditorFaithful("Unity's answer too")] public bool IsSynchronized => true;
            object ICollection.SyncRoot => null;

            public FieldInfo this[int index]
            {
                get => Items[index];
                set => throw new NotSupportedException();
            }

            object IList.this[int index]
            {
                get => Items[index];
                set => throw new NotSupportedException();
            }

            public bool Contains(FieldInfo item) => Array.IndexOf(Items, item) >= 0;
            public bool Contains(object item) => item is FieldInfo t && Contains(t);
            public Enumerator GetEnumerator() => new Enumerator(ref this);
            public void CopyTo(FieldInfo[] array, int arrayIndex) => Items.CopyTo(array, arrayIndex);
            public void CopyTo(Array array, int arrayIndex) => Items.CopyTo(array, arrayIndex);
            public int IndexOf(FieldInfo item) => Array.IndexOf(Items, item);
            public int IndexOf(object item) => item is FieldInfo t ? IndexOf(t) : -1;

            IEnumerator<FieldInfo> IEnumerable<FieldInfo>.GetEnumerator() => GetEnumerator();
            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
            void ICollection<FieldInfo>.Add(FieldInfo item) => throw new NotSupportedException();
            void ICollection<FieldInfo>.Clear() => throw new NotSupportedException();
            bool ICollection<FieldInfo>.Remove(FieldInfo item) => throw new NotSupportedException();
            void IList<FieldInfo>.Insert(int index, FieldInfo item) => throw new NotSupportedException();
            void IList<FieldInfo>.RemoveAt(int index) => throw new NotSupportedException();
            int IList.Add(object value) => throw new NotSupportedException();
            void IList.Clear() => throw new NotSupportedException();
            void IList.Insert(int index, object value) => throw new NotSupportedException();
            void IList.Remove(object value) => throw new NotSupportedException();
            void IList.RemoveAt(int index) => throw new NotSupportedException();

            public partial struct Enumerator : IEnumerator<FieldInfo>, IEnumerator, IDisposable
            {
                readonly FieldInfo[] m_Items;
                int m_Index;

                internal Enumerator(ref FieldInfoCollection collection)
                {
                    m_Items = collection.Items;
                    m_Index = -1;
                }

                [Unbound.EditorFaithful("Unity's enumerator holds nothing to release either")] public void Dispose() { }
                public bool MoveNext() => ++m_Index < m_Items.Length;
                void IEnumerator.Reset() => m_Index = -1;
                object IEnumerator.Current => Current;
                public FieldInfo Current => m_Items[m_Index];
            }
        }
    }
}
