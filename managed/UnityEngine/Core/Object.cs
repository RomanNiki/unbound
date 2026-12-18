using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unbound.Runtime;
using UnityEngine.SceneManagement;

namespace UnityEngine
{
    /// <summary>
    /// Base of every object the engine owns. A destroyed object still exists as a managed object but
    /// compares equal to null, as in Unity ("fake null").
    /// </summary>
    public partial class Object
    {
        const byte FlagAssetUnloaded = 1 << 0;
        const byte FlagPendingDestroy = 1 << 1;
        const byte FlagEngineDestroyRequestNotified = 1 << 2;
        const byte FlagDestroyAtScriptingPoint = 1 << 3;
        const byte FlagPersistentAsset = 1 << 4;
        const byte FlagInNativeFile = 1 << 5;
        const byte FlagHasSharedIdentity = 1 << 6;
        const byte FlagMissingScriptPlaceholder = 1 << 7;

        internal int m_InstanceID;
        string m_LocalName = "";
        HideFlags m_HideFlags;
        byte m_ObjectFlags;

        static ConditionalWeakTable<Object, SharedIdentity> s_SharedIdentities;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool GetFlag(byte mask) => (m_ObjectFlags & mask) != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void SetFlag(byte mask, bool value)
        {
            if (value) m_ObjectFlags |= mask;
            else m_ObjectFlags &= (byte)~mask;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        SharedIdentity GetSharedIdentity() =>
            (m_ObjectFlags & FlagHasSharedIdentity) != 0 ? LookupSharedIdentity() : null;

        [MethodImpl(MethodImplOptions.NoInlining)]
        SharedIdentity LookupSharedIdentity() =>
            s_SharedIdentities != null && s_SharedIdentities.TryGetValue(this, out var shared) ? shared : null;

        internal string m_Name
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetSharedIdentity()?.Name ?? m_LocalName;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                var shared = GetSharedIdentity();
                if (shared == null) m_LocalName = value;
                else shared.Name = value;
            }
        }

        // Old and current asset wrappers name the same engine object. Weak membership avoids
        // retaining old wrappers; the current one stays reachable while any wrapper is held.
        sealed class SharedIdentity
        {
            internal string Name;
            internal HideFlags Flags;
            internal bool AssetUnloaded;
            internal Object Current;
            internal readonly ConditionalWeakTable<Object, AliasMarker> Wrappers = new ConditionalWeakTable<Object, AliasMarker>();
        }
        sealed class AliasMarker { }
        static readonly AliasMarker s_AliasMarker = new AliasMarker();

        /// <summary>True while a persistent asset has been unloaded via Resources.UnloadAsset and
        /// has not been loaded again: hidden from Resources.FindObjectsOfTypeAll and
        /// AssetDatabase.IsMainAssetAtPathLoaded until reloaded (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/unloadassetkinds).</summary>
        internal bool IsAssetUnloaded
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                var shared = GetSharedIdentity();
                return shared != null ? shared.AssetUnloaded : GetFlag(FlagAssetUnloaded);
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set
            {
                var shared = GetSharedIdentity();
                if (shared == null) SetFlag(FlagAssetUnloaded, value);
                else shared.AssetUnloaded = value;
            }
        }

        internal Object CreateReloadWrapper()
        {
            var table = s_SharedIdentities ??= new ConditionalWeakTable<Object, SharedIdentity>();
            var shared = GetSharedIdentity();
            if (shared == null)
            {
                shared = new SharedIdentity { Name = m_LocalName, Flags = m_HideFlags, AssetUnloaded = GetFlag(FlagAssetUnloaded) };
                SetFlag(FlagHasSharedIdentity, true);
                table.AddOrUpdate(this, shared);
                shared.Wrappers.Add(this, s_AliasMarker);
            }
            var wrapper = (Object)MemberwiseClone();
            table.AddOrUpdate(wrapper, shared);
            shared.Wrappers.Add(wrapper, s_AliasMarker);
            shared.Current = wrapper;
            ObjectRegistry.ReplaceWrapper(wrapper);
            return wrapper;
        }
        /// <summary>Unity's pointer to the native object: zero once it is destroyed (or was never
        /// created). Plugins read it by reflection for fast null checks, so it keeps Unity's name.</summary>
        IntPtr m_CachedPtr = (IntPtr)1;
#pragma warning disable CS0169, CS0649
        /// <summary>The Editor's message for a "fake null" object (read by plugins by reflection).</summary>
        internal string m_UnityRuntimeErrorString;
#pragma warning restore CS0169, CS0649

        /// <summary>The engine side of the object is gone: destroyed, or never created.</summary>
        internal bool m_Destroyed
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => m_CachedPtr == IntPtr.Zero;
            set
            {
                var pointer = value ? IntPtr.Zero : (IntPtr)1;
                var shared = GetSharedIdentity();
                if (shared == null) m_CachedPtr = pointer;
                else foreach (var member in shared.Wrappers) member.Key.m_CachedPtr = pointer;
            }
        }
        /// <summary>Destroy() was called; teardown awaits a player-loop delivery point.</summary>
        internal bool m_PendingDestroy
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetFlag(FlagPendingDestroy);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetFlag(FlagPendingDestroy, value);
        }
        bool m_EngineDestroyRequestNotified
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetFlag(FlagEngineDestroyRequestNotified);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetFlag(FlagEngineDestroyRequestNotified, value);
        }
        internal bool m_DestroyAtScriptingPoint
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetFlag(FlagDestroyAtScriptingPoint);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetFlag(FlagDestroyAtScriptingPoint, value);
        }
        /// <summary>Placeholder asset created for a MonoBehaviour/ScriptableObject whose script is
        /// missing: compares equal to null, while YAML serialization preserves its asset reference.</summary>
        internal bool m_MissingScriptPlaceholder
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetFlag(FlagMissingScriptPlaceholder);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetFlag(FlagMissingScriptPlaceholder, value);
        }

        public Object()
        {
            m_InstanceID = ObjectRegistry.Register(this);
            ObjectDispatch.Created(this);
            // Neither UnityEngine.Object nor a non-engine subclass deriving directly from it
            // creates an engine object when constructed with `new`: both are uncreated wrappers
            // whose name and hideFlags throw NullReferenceException (matches the Unity 6000.0.71f1
            // Editor, tests/projects/defaultstate and tests/projects/objectnew).
            if (Compat.UncreatedObjectWrappersMeasured && !(this is Component) && !(this is GameObject) && !(this is ScriptableObject))
            {
                var type = GetType();
                if ((type == typeof(Object) || (!EditorHooks.IsEngineOrEditorAssembly(type.Assembly) && IsUncreatedDirectObjectType(type)))
                    && !ObjectConstruction.TakeBacking(this))
                    MarkUncreated();
            }
        }

        /// <summary>True for <see cref="Object"/> itself and any non-engine class whose nearest
        /// engine ancestor is <see cref="Object"/> (not <see cref="Component"/>,
        /// <see cref="ScriptableObject"/>, or another concrete engine object class).</summary>
        internal static bool IsUncreatedDirectObjectType(Type type)
        {
            for (var t = type; t != null; t = t.BaseType)
            {
                if (t == typeof(Object)) return true;
                if (EditorHooks.IsEngineOrEditorAssembly(t.Assembly)) return false;
            }
            return false;
        }

        /// <summary>Unity's native class display name: <c>Namespace.Name</c> for top-level types
        /// and bare <c>Name</c> for nested types (tests/projects/objectnew <c>newNestedSO</c>).</summary>
        internal static string UnityTypeName(Type type)
        {
            if (type.IsNested) return type.Name;
            return string.IsNullOrEmpty(type.Namespace) ? type.Name : type.Namespace + "." + type.Name;
        }

        public string name
        {
            get
            {
                ThrowIfUncreated();
                MainThreadCheck.Check("GetName");
                ThrowIfDestroyed();
                return GetName();
            }
            set
            {
                ThrowIfUncreated();
                MainThreadCheck.Check("SetName");
                ThrowIfDestroyed();
                bool changed = !string.Equals(GetName(), value ?? "", StringComparison.Ordinal);
                bool renamed = Compat.AssetEditsMeasured && IsNativeAsset && changed;
                SetName(value ?? "");
                if (changed)
                {
                    if (this is GameObject go)
                    {
                        SceneRegistry.BumpHierarchyRevisionFor(go);
                        EditorHooks.Current.MarkHierarchyDirty(go);
                    }
                    else if (this is Component c)
                    {
                        SceneRegistry.BumpHierarchyRevisionFor(c.m_GameObject);
                        EditorHooks.Current.MarkHierarchyDirty(c.m_GameObject);
                    }
                }
                // A renamed asset is dirty (matches the Unity 6000.0.71f1 Editor, tests/projects/tmpatlas
                // op.Rename, op.RenamedMaterial; a rename to the same name is unmeasured: left clean).
                if (renamed) MarkAssetEdited();
            }
        }

        internal virtual string GetName() => m_Name;
        internal virtual void SetName(string value) => m_Name = value;

        public HideFlags hideFlags
        {
            get
            {
                ThrowIfUncreated();
                MainThreadCheck.Check("get_hideFlags");
                ThrowIfDestroyed();
                return GetSharedIdentity()?.Flags ?? m_HideFlags;
            }
            set
            {
                ThrowIfUncreated();
                MainThreadCheck.Check("set_hideFlags");
                ThrowIfDestroyed();
                var shared = GetSharedIdentity();
                var previous = shared?.Flags ?? m_HideFlags;
                if (shared == null) m_HideFlags = value;
                else shared.Flags = value;
                OnHideFlagsChanged(previous);
            }
        }

        internal virtual void OnHideFlagsChanged(HideFlags previous) { }

        /// <summary>The flags for the engine's own reads, also of a destroyed object.</summary>
        internal HideFlags HideFlagsNoThrow
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetSharedIdentity()?.Flags ?? m_HideFlags;
        }

        /// <summary>Sets the flags without what setting <see cref="hideFlags"/> does besides (a
        /// GameObject passing them to its components): for copies that take each object's own.</summary>
        internal void CopyHideFlags(Object from) => SetHideFlagsQuietly(from.HideFlagsNoThrow);

        /// <summary>Sets the flags without what setting <see cref="hideFlags"/> does besides (a
        /// loaded object takes its file's).</summary>
        internal void SetHideFlagsQuietly(HideFlags flags)
        {
            var shared = GetSharedIdentity();
            if (shared == null) m_HideFlags = flags;
            else shared.Flags = flags;
        }

        public int GetInstanceID()
        {
            MainThreadCheck.EnsureRunningOnMainThread();
            return m_InstanceID;
        }

        public override int GetHashCode() => m_InstanceID;

        public override bool Equals(object other)
        {
            var otherAsObject = other as Object;
            // A non-Object is never equal, unless both are null-like.
            if (otherAsObject == null && other != null && !(other is Object))
                return false;
            return CompareBaseObjects(this, otherAsObject);
        }

        public override string ToString()
        {
            MainThreadCheck.Check("ToString");
            if (m_Destroyed) return "null";
            return $"{GetName()} ({(Compat.UncreatedObjectWrappersMeasured ? UnityTypeName(GetType()) : GetType().FullName)})";
        }

        /// <summary>True for a live object: neither a null reference nor destroyed.</summary>
        public static implicit operator bool([global::System.Diagnostics.CodeAnalysis.@NotNullWhenAttribute(true)] [global::System.Diagnostics.CodeAnalysis.@MaybeNullWhenAttribute(false)] Object exists) => !CompareBaseObjects(exists, null);

        public static bool operator ==(Object x, Object y) => CompareBaseObjects(x, y);

        public static bool operator !=(Object x, Object y) => !CompareBaseObjects(x, y);

        static bool CompareBaseObjects(Object lhs, Object rhs)
        {
            bool lhsNull = (object)lhs == null;
            bool rhsNull = (object)rhs == null;
            if (rhsNull && lhsNull) return true;
            if (rhsNull) return !IsNativeObjectAlive(lhs);
            if (lhsNull) return !IsNativeObjectAlive(rhs);
            return lhs.m_InstanceID == rhs.m_InstanceID;
        }

        static bool IsNativeObjectAlive(Object o)
        {
            if (!o.m_Destroyed) return true;
            // Unity asks the engine by instance id for a destroyed object that is not a script
            // (GetInstanceID, so only on the main thread).
            if (!(o is MonoBehaviour || o is ScriptableObject)) MainThreadCheck.EnsureRunningOnMainThread();
            return false;
        }

        /// <summary>The Editor names the type with its namespace (6000.0.71f1,
        /// tests/projects/destroyphases immediateAwake: 'UnityEngine.ParticleSystem'; appfacts and
        /// instantiateasync: 'UnityEngine.GameObject').</summary>
        internal void ThrowIfDestroyed()
        {
            if (m_Destroyed) throw ObjectErrors.Receiver(this);
        }

        /// <summary>What Unity's bindings throw for an object argument they require: an
        /// ArgumentNullException for none, and for a destroyed object the message of
        /// <see cref="ThrowIfDestroyed"/> with the parameter's name after it (6000.0.71f1,
        /// tests/projects/vfx <c>camera/api/*destroyed</c>).</summary>
        internal static void ThrowIfNullArgument(Object argument, string parameterName)
        {
            if (ReferenceEquals(argument, null) || argument.m_Destroyed) throw ObjectErrors.Argument(argument, parameterName);
        }

        // ------------------------------------------------------------------ Instantiate

        public static Object Instantiate(Object original)
        {
            CheckNullArgument(original, InstantiateNull);
            MainThreadCheck.Check("Internal_CloneSingle");
            return CloneChecked(original, null, false, null, null);
        }

        public static Object Instantiate(Object original, Transform parent) =>
            Instantiate(original, parent, false);

        public static Object Instantiate(Object original, Transform parent, bool instantiateInWorldSpace)
        {
            CheckNullArgument(original, InstantiateNull);
            MainThreadCheck.Check(parent == null ? "Internal_CloneSingle" : "Internal_CloneSingleWithParent");
            return CloneChecked(original, parent, instantiateInWorldSpace, null, null);
        }

        public static Object Instantiate(Object original, Vector3 position, Quaternion rotation)
        {
            CheckNullArgument(original, InstantiateNull);
            MainThreadCheck.Check("Internal_InstantiateSingle");
            if (original is ScriptableObject)
                throw new ArgumentException("Cannot instantiate a ScriptableObject with a position and rotation");
            return CloneChecked(original, null, false, position, rotation);
        }

        public static Object Instantiate(Object original, Vector3 position, Quaternion rotation, Transform parent)
        {
            CheckNullArgument(original, InstantiateNull);
            MainThreadCheck.Check(parent == null ? "Internal_InstantiateSingle" : "Internal_InstantiateSingleWithParent");
            return CloneChecked(original, parent, true, position, rotation);
        }

        public static Object Instantiate(Object original, Scene scene)
        {
            CheckNullArgument(original, InstantiateNull);
            MainThreadCheck.Check("Internal_CloneSingleWithScene");
            var clone = CloneChecked(original, null, false, null, null);
            if (clone is GameObject go)
                SceneManager.MoveGameObjectToScene(go, scene);
            else if (clone is Component c)
                SceneManager.MoveGameObjectToScene(c.gameObject, scene);
            return clone;
        }

        public static T Instantiate<T>(T original) where T : Object => (T)Instantiate((Object)original);

        public static T Instantiate<T>(T original, Vector3 position, Quaternion rotation) where T : Object =>
            (T)Instantiate((Object)original, position, rotation);

        public static T Instantiate<T>(T original, Vector3 position, Quaternion rotation, Transform parent) where T : Object =>
            (T)Instantiate((Object)original, position, rotation, parent);

        public static T Instantiate<T>(T original, Transform parent) where T : Object =>
            (T)Instantiate((Object)original, parent, false);

        public static T Instantiate<T>(T original, Transform parent, bool worldPositionStays) where T : Object =>
            (T)Instantiate((Object)original, parent, worldPositionStays);

        // ------------------------------------------------------------------ Destroy

        public static void Destroy(Object obj, [UnityEngine.Internal.DefaultValue("0.0F")] float t)
        {
            MainThreadCheck.Check("Destroy");
            if ((object)obj == null || obj.m_Destroyed) return;
            if (Compat.DestroyPhasesMeasured && obj.IsPersistentAsset)
            {
                Debug.LogError("Destroying assets is not permitted to avoid data loss.\n" +
                    "If you really want to remove an asset use DestroyImmediate (theObject, true);", obj);
                return;
            }
            Destruction.Destroy(obj, t);
        }

        public static void Destroy(Object obj) => Destroy(obj, 0f);

        public static void DestroyImmediate(Object obj, [UnityEngine.Internal.DefaultValue("false")] bool allowDestroyingAssets)
        {
            MainThreadCheck.Check("DestroyImmediate");
            if ((object)obj == null || obj.m_Destroyed) return;
            if (!Compat.DestroyPhasesMeasured && Unbound.Runtime.PhysicsWorld.IsStepping && obj is GameObject)
            {
                Debug.LogError("Destroying GameObjects immediately is not permitted during physics trigger/contact, animation event callbacks, rendering callbacks or OnValidate. You must use Destroy instead.");
                return;
            }
            if (obj.IsPersistentAsset && !allowDestroyingAssets)
            {
                Debug.LogError("Destroying assets is not permitted to avoid data loss.\n" +
                               "If you really want to remove an asset use DestroyImmediate (theObject, true);");
                return;
            }
            Destruction.DestroyImmediate(obj);
        }

        public static void DestroyImmediate(Object obj) => DestroyImmediate(obj, false);

        [Obsolete("use Object.Destroy instead.")]
        public static void DestroyObject(Object obj, [UnityEngine.Internal.DefaultValue("0.0F")] float t) => Destroy(obj, t);

        [Obsolete("use Object.Destroy instead.")]
        public static void DestroyObject(Object obj) => Destroy(obj, 0f);

        /// <summary>No object or a dead one throws, as Unity's binding of the parameter does
        /// (tests/projects/objecterrors measures the destroyed object).</summary>
        public static void DontDestroyOnLoad(Object target)
        {
            ThrowIfNullArgument(target, "target");
            GameObject go = target as GameObject ?? (target as Component)?.gameObject;
            if (go == null)
                return;
            if (go.transform.parent != null)
            {
                Debug.LogWarning("DontDestroyOnLoad only works for root GameObjects or components on root GameObjects.");
                return;
            }
            SceneManager.MoveToDontDestroyOnLoad(go);
        }

        /// <summary>Loaded from an asset file (not a scene or runtime object).</summary>
        internal bool IsPersistentAsset
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetFlag(FlagPersistentAsset);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetFlag(FlagPersistentAsset, value);
        }

        /// <summary>Read from a native asset file (.asset, .mat: text or binary serialized objects;
        /// not a prefab), not imported from a source file.</summary>
        internal bool m_InNativeFile
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetFlag(FlagInNativeFile);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetFlag(FlagInNativeFile, value);
        }

        /// <summary>An asset of a native asset file, read or made this session: what a rename or a
        /// texture's sampler setting dirties (measured on such files: tests/projects/tmpatlas; an
        /// imported asset's, which engine code also sets as it imports, is unmeasured: left clean).</summary>
        internal bool IsNativeAsset => IsPersistentAsset && (m_InNativeFile || EditorHooks.Current.CreatedThisSession(this));

        /// <summary>An edit of the object, when it is an asset, is an Editor change that
        /// AssetDatabase.SaveAssets and the Editor's exit save (tests/projects/scenesave: assets
        /// read from their files and made this session; an imported asset stays dirty, unwritten).</summary>
        internal void MarkAssetEdited()
        {
            if (IsPersistentAsset && (Compat.ReadAssetSavesMeasured || EditorHooks.Current.CreatedThisSession(this)))
                EditorHooks.Current.SetDirty(this);
        }

        internal static bool IsPersistent(Object obj) => obj != null && obj.IsPersistentAsset;

        /// <summary>A live object (or an unloaded persistent asset whose ID is remembered) has the id.</summary>
        internal static bool DoesObjectWithInstanceIDExist(int instanceID) =>
            ObjectRegistry.FindById(instanceID) != null || AssetDatabaseRuntime.HasPersistentId(instanceID);

        internal static Object FindObjectFromInstanceID(int instanceID) => ObjectRegistry.FindById(instanceID);

        /// <summary>Returns the live object for the id, or reloads an unloaded persistent asset.</summary>
        internal static Object ForceLoadFromInstanceID(int instanceID) => AssetDatabaseRuntime.FindOrReloadById(instanceID);

        // ------------------------------------------------------------------ Find

        [global::System.@ObsoleteAttribute("Object.FindObjectsOfType has been deprecated. Use Object.FindObjectsByType instead which lets you decide whether you need the results sorted or not.  FindObjectsOfType sorts the results by InstanceID, but if you do not need this using FindObjectSortMode.None is considerably faster.", false)] public static Object[] FindObjectsOfType(Type type) => FindObjectsOfType(type, false);

        [global::System.@ObsoleteAttribute("Object.FindObjectsOfType has been deprecated. Use Object.FindObjectsByType instead which lets you decide whether you need the results sorted or not.  FindObjectsOfType sorts the results by InstanceID but if you do not need this using FindObjectSortMode.None is considerably faster.", false)] public static Object[] FindObjectsOfType(Type type, bool includeInactive)
        {
            MainThreadCheck.Check("FindObjectsByType");
            if (!ObjectErrors.FindTypeIsValid(type)) return null;
            return ObjectRegistry.TypedArray(type, ObjectRegistry.FindSceneObjects(type, includeInactive, sorted: true));
        }

        public static Object[] FindObjectsByType(Type type, FindObjectsSortMode sortMode) =>
            FindObjectsByType(type, FindObjectsInactive.Exclude, sortMode);

        /// <summary>A type that is not an engine object class is logged and finds no array
        /// (tests/projects/objecterrors).</summary>
        public static Object[] FindObjectsByType(Type type, FindObjectsInactive findObjectsInactive, FindObjectsSortMode sortMode)
        {
            MainThreadCheck.Check("FindObjectsByType");
            if (!ObjectErrors.FindTypeIsValid(type)) return null;
            return ObjectRegistry.TypedArray(type, ObjectRegistry.FindSceneObjects(type, findObjectsInactive == FindObjectsInactive.Include,
                sorted: sortMode == FindObjectsSortMode.InstanceID));
        }

        [global::System.@ObsoleteAttribute("Object.FindObjectsOfType has been deprecated. Use Object.FindObjectsByType instead which lets you decide whether you need the results sorted or not.  FindObjectsOfType sorts the results by InstanceID but if you do not need this using FindObjectSortMode.None is considerably faster.", false)] public static T[] FindObjectsOfType<T>() where T : Object => FindObjectsOfType<T>(false);

        [global::System.@ObsoleteAttribute("Object.FindObjectsOfType has been deprecated. Use Object.FindObjectsByType instead which lets you decide whether you need the results sorted or not.  FindObjectsOfType sorts the results by InstanceID but if you do not need this using FindObjectSortMode.None is considerably faster.", false)] public static T[] FindObjectsOfType<T>(bool includeInactive) where T : Object
        {
            MainThreadCheck.Check("FindObjectsByType");
            return ObjectRegistry.FindSceneObjects<T>(includeInactive, sorted: true);
        }

        public static T[] FindObjectsByType<T>(FindObjectsSortMode sortMode) where T : Object =>
            FindObjectsByType<T>(FindObjectsInactive.Exclude, sortMode);

        public static T[] FindObjectsByType<T>(FindObjectsInactive findObjectsInactive, FindObjectsSortMode sortMode) where T : Object
        {
            MainThreadCheck.Check("FindObjectsByType");
            return ObjectRegistry.FindSceneObjects<T>(findObjectsInactive == FindObjectsInactive.Include,
                sorted: sortMode == FindObjectsSortMode.InstanceID);
        }

        [global::System.@ObsoleteAttribute("Object.FindObjectOfType has been deprecated. Use Object.FindFirstObjectByType instead or if finding any instance is acceptable the faster Object.FindAnyObjectByType", false)] public static Object FindObjectOfType(Type type) => FindObjectOfType(type, false);

        [global::System.@ObsoleteAttribute("Object.FindObjectOfType has been deprecated. Use Object.FindFirstObjectByType instead or if finding any instance is acceptable the faster Object.FindAnyObjectByType", false)] public static Object FindObjectOfType(Type type, bool includeInactive)
        {
            MainThreadCheck.Check("FindObjectsByType");
            // Unity's single-object finders read the length of the finder's array: no array is
            // the Mono runtime's null reference (tests/projects/objecterrors).
            if (!ObjectErrors.FindTypeIsValid(type)) throw new NullReferenceException(ObjectErrors.RuntimeNullReference);
            return ObjectRegistry.FindFirstSceneObject(type, includeInactive);
        }

        [global::System.@ObsoleteAttribute("Object.FindObjectOfType has been deprecated. Use Object.FindFirstObjectByType instead or if finding any instance is acceptable the faster Object.FindAnyObjectByType", false)] public static T FindObjectOfType<T>() where T : Object => FindObjectOfType<T>(false);

        [global::System.@ObsoleteAttribute("Object.FindObjectOfType has been deprecated. Use Object.FindFirstObjectByType instead or if finding any instance is acceptable the faster Object.FindAnyObjectByType", false)] public static T FindObjectOfType<T>(bool includeInactive) where T : Object
        {
            MainThreadCheck.Check("FindObjectsByType");
            return ObjectRegistry.FindFirstSceneObject<T>(includeInactive);
        }

        public static T FindFirstObjectByType<T>() where T : Object => FindObjectOfType<T>(false);

        public static T FindAnyObjectByType<T>() where T : Object => FindAnyObjectByType<T>(FindObjectsInactive.Exclude);

        public static T FindFirstObjectByType<T>(FindObjectsInactive findObjectsInactive) where T : Object =>
            FindObjectOfType<T>(findObjectsInactive == FindObjectsInactive.Include);

        public static T FindAnyObjectByType<T>(FindObjectsInactive findObjectsInactive) where T : Object
        {
            MainThreadCheck.Check("FindObjectsByType");
            return ObjectRegistry.FindAnySceneObject<T>(findObjectsInactive == FindObjectsInactive.Include);
        }

        public static Object FindFirstObjectByType(Type type) => FindObjectOfType(type, false);

        public static Object FindAnyObjectByType(Type type) => FindAnyObjectByType(type, FindObjectsInactive.Exclude);

        public static Object FindFirstObjectByType(Type type, FindObjectsInactive findObjectsInactive) =>
            FindObjectOfType(type, findObjectsInactive == FindObjectsInactive.Include);

        public static Object FindAnyObjectByType(Type type, FindObjectsInactive findObjectsInactive)
        {
            MainThreadCheck.Check("FindObjectsByType");
            if (!ObjectErrors.FindTypeIsValid(type)) throw new NullReferenceException(ObjectErrors.RuntimeNullReference);
            return ObjectRegistry.FindAnySceneObject(type, findObjectsInactive == FindObjectsInactive.Include);
        }

        [Obsolete("Please use Resources.FindObjectsOfTypeAll instead")]
        public static Object[] FindObjectsOfTypeAll(Type type) => Resources.FindObjectsOfTypeAll(type);

        [global::System.@ObsoleteAttribute("use Resources.FindObjectsOfTypeAll instead.")]
        public static Object[] FindObjectsOfTypeIncludingAssets(Type type) => Resources.FindObjectsOfTypeAll(type);

        /// <summary>Unity's check of a null reference (an object reference, not Unity's null): a
        /// destroyed or placeholder object passes it and fails the engine's own argument check
        /// in <see cref="CloneChecked"/> instead (tests/projects/objecterrors).</summary>
        const string InstantiateNull = "The Object you want to instantiate is null.";

        static void CheckNullArgument(object arg, string message)
        {
            if (arg == null) throw new ArgumentException(message);
        }

        /// <summary>The engine's clone of <paramref name="original"/>, after its check of the
        /// object argument (Unity's parameter "data"), which follows the managed checks of each
        /// overload as in the release's reference assemblies.</summary>
        static Object CloneChecked(Object original, Transform parent, bool instantiateInWorldSpace, Vector3? position, Quaternion? rotation)
        {
            ThrowIfNullArgument(original, "data");
            return Instantiation.Clone(original, parent, instantiateInWorldSpace, position, rotation);
        }

        /// <summary>A constructor off the main thread: Unity throws before the engine object exists,
        /// so the managed one is left destroyed and unregistered.</summary>
        internal void CheckMainThreadCreation(string binding)
        {
            if (MainThreadCheck.Allowed) return;
            m_Destroyed = true;
            ObjectRegistry.Unregister(this);
            MainThreadCheck.Throw(binding);
        }

        internal void NotifyEngineDestroyRequested()
        {
            if (m_EngineDestroyRequestNotified) return;
            m_EngineDestroyRequestNotified = true;
            OnEngineDestroyRequested();
        }

        /// <summary>Deferred destruction was requested; the object remains valid until delivery.</summary>
        internal virtual void OnEngineDestroyRequested() { }

        // Called when the engine object is gone; subclasses release what they hold.
        internal virtual void OnEngineDestroy() { }

        /// <summary>Returns a callback that releases native GPU/audio handles owned by this asset
        /// without capturing a reference to the managed <see cref="Object"/> itself, for GC-verified
        /// unloading in <c>Resources.UnloadUnusedAssets</c>.</summary>
        internal virtual Action CreateDetachedNativeReleaser() => null;

        internal static event Action<int, bool> EngineObjectUnloadedOrDestroyed;

        internal void NotifyEngineObjectUnloadedOrDestroyed(bool destroyed) =>
            EngineObjectUnloadedOrDestroyed?.Invoke(m_InstanceID, destroyed);

        /// <summary>Marks the engine side destroyed and forgets the instance id.</summary>
        internal void MarkDestroyed()
        {
            if (m_Destroyed) return;
            m_Destroyed = true;
            if (this is MonoBehaviour) PhysicsWorld.NotifyContactTopologyChanged();
            else if (this is WheelCollider) PhysicsWorld.NotifyWheelTopologyChanged();
            if (this is Transform tr)
            {
                tr.ClearPendingDirty();
                tr.ReleaseNativeSlotOnDestroy();
            }
            EditorHooks.Current.ForgetDestroyed(m_InstanceID);
            if (this is GameObject destroyedGo) SceneRegistry.BumpHierarchyRevisionFor(destroyedGo);
            else if (this is Component destroyedComp) SceneRegistry.BumpHierarchyRevisionFor(destroyedComp.m_GameObject);
            if (this is Texture) Texture.s_DestroyedEpoch++;
            else if (this is Material) Material.s_AnyVersion++;
            else if (this is Mesh mesh && mesh.m_UsedByMeshFilter) Mesh.s_AnyVersion++;
            var unloading = IsPersistentAsset && AssetDatabaseRuntime.IsUnloading(this);
            if (IsPersistentAsset) AssetDatabaseRuntime.OnAssetDestroyed(this);
            ObjectDispatch.Destroyed(this);
            OnEngineDestroy();
            ObjectRegistry.Unregister(this);
            NotifyEngineObjectUnloadedOrDestroyed(destroyed: !unloading);
        }
    }




    [global::System.Serializable] public partial class MissingReferenceException : SystemException
    {
        public MissingReferenceException() : this("A Unity Runtime error occurred!", null) { }
        public MissingReferenceException(string message) : this(message, null) { }
        public MissingReferenceException(string message, Exception innerException) : base(message, innerException)
        {
            if (Compat.DefaultConstructorStateMeasured) HResult = Compat.UnityExceptionResult;
        }
    }

    [global::System.Serializable] public partial class MissingComponentException : SystemException
    {
        public MissingComponentException() : this("A Unity Runtime error occurred!", null) { }
        public MissingComponentException(string message) : this(message, null) { }
        public MissingComponentException(string message, Exception innerException) : base(message, innerException)
        {
            if (Compat.DefaultConstructorStateMeasured) HResult = Compat.UnityExceptionResult;
        }
    }

    [global::System.Serializable] public partial class UnassignedReferenceException : SystemException
    {
        public UnassignedReferenceException() : this("A Unity Runtime error occurred!", null) { }
        public UnassignedReferenceException(string message) : this(message, null) { }
        public UnassignedReferenceException(string message, Exception innerException) : base(message, innerException)
        {
            if (Compat.DefaultConstructorStateMeasured) HResult = Compat.UnityExceptionResult;
        }
    }

    [global::System.Serializable] public partial class UnityException : SystemException
    {
        public UnityException() : this("A Unity Runtime error occurred!", null) { }
        public UnityException(string message) : this(message, null) { }
        public UnityException(string message, Exception innerException) : base(message, innerException)
        {
            if (Compat.DefaultConstructorStateMeasured) HResult = Compat.UnityExceptionResult;
        }
    }
}

namespace UnityEngine.Internal
{
    [global::System.@AttributeUsageAttribute(global::System.AttributeTargets.Parameter | global::System.AttributeTargets.GenericParameter)]
    [global::System.Serializable] public partial class DefaultValueAttribute : Attribute
    {
        readonly object DefaultValue;
        public DefaultValueAttribute(string value) { DefaultValue = value; }
        public object Value => DefaultValue;
        public override bool Equals(object obj) => obj is DefaultValueAttribute a && Equals(a.DefaultValue, DefaultValue);
        public override int GetHashCode() => DefaultValue?.GetHashCode() ?? 0;
    }

    [Serializable]
    public partial class ExcludeFromDocsAttribute : Attribute
    {
    }
}
