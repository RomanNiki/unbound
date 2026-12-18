using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unbound.Runtime;
using UnityEngine.SceneManagement;

namespace UnityEngine
{
    public sealed partial class GameObject : Object
    {
        const byte GoFlagHasRenderWorldComponent = 1 << 0;
        const byte GoFlagHasTagIndex = 1 << 1;
        const byte GoFlagIsActive = 1 << 2;
        const byte GoFlagAwaitingSceneAwake = 1 << 3;
        const byte GoFlagIsPrefabAsset = 1 << 4;
        const byte GoFlagHasRareData = 1 << 5;
        const byte GoFlagInActivationTransition = 1 << 6;
        const byte GoFlagDeferredPrefab = 1 << 7;

        sealed class RareData
        {
            internal Texture2D Icon;
            internal uint NavMeshLayer;
            internal int MissingScriptCount;
            internal string DeferredPrefabGuid;
        }

        static ConditionalWeakTable<GameObject, RareData> s_RareData;
        static Dictionary<GameObject, int> s_ActivationDepth;

        internal readonly List<Component> m_Components = new List<Component>(4);
        // The Unity component-list allocation grows independently of the managed list's capacity.
        // Zero means this object's construction path was not measured (gameobjectmemory).
        internal int m_ProfilerComponentCapacity;
        internal int ProfilerComponentSlots => m_ProfilerComponentCapacity != 0 ? m_ProfilerComponentCapacity : m_Components.Count;
        internal Transform m_Transform;
        /// <summary>Creation order for the existing application callback traversal, independent
        /// of the public instance ID and retained when the source scene is unloaded.</summary>
        internal long m_CreationOrder;
        internal int m_Layer;
        internal string m_Tag = "Untagged";
        internal uint m_TagIndex;
        /// <summary>The serialized StaticEditorFlags (m_StaticEditorFlags): ContributeGI (1)
        /// places a renderer in the realtime GI precompute.</summary>
        internal uint m_StaticEditorFlags;
        internal SceneHandle m_Scene;
        byte m_GoFlags = GoFlagHasTagIndex | GoFlagIsActive;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        bool GetGoFlag(byte mask) => (m_GoFlags & mask) != 0;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        void SetGoFlag(byte mask, bool value)
        {
            if (value) m_GoFlags |= mask;
            else m_GoFlags &= (byte)~mask;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        RareData GetRareData() =>
            (m_GoFlags & GoFlagHasRareData) != 0 ? LookupRareData() : null;

        [MethodImpl(MethodImplOptions.NoInlining)]
        RareData LookupRareData() =>
            s_RareData != null && s_RareData.TryGetValue(this, out var data) ? data : null;

        [MethodImpl(MethodImplOptions.NoInlining)]
        RareData GetOrCreateRareData()
        {
            var table = s_RareData ??= new ConditionalWeakTable<GameObject, RareData>();
            if ((m_GoFlags & GoFlagHasRareData) != 0 && table.TryGetValue(this, out var existing))
                return existing;
            var created = new RareData();
            table.AddOrUpdate(this, created);
            m_GoFlags |= GoFlagHasRareData;
            return created;
        }

        internal bool m_HasRenderWorldComponent
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetGoFlag(GoFlagHasRenderWorldComponent);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetGoFlag(GoFlagHasRenderWorldComponent, value);
        }

        internal bool m_HasTagIndex
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetGoFlag(GoFlagHasTagIndex);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetGoFlag(GoFlagHasTagIndex, value);
        }

        internal bool m_IsActive
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetGoFlag(GoFlagIsActive);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetGoFlag(GoFlagIsActive, value);
        }

        // Scene-authored objects are loaded but inactive during BeforeSceneLoad.
        internal bool m_AwaitingSceneAwake
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetGoFlag(GoFlagAwaitingSceneAwake);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetGoFlag(GoFlagAwaitingSceneAwake, value);
        }

        /// <summary>A GameObject of an asset (a prefab's contents): never awake, never in a scene.</summary>
        internal bool m_IsPrefabAsset
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetGoFlag(GoFlagIsPrefabAsset);
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            set => SetGoFlag(GoFlagIsPrefabAsset, value);
        }

        internal uint m_NavMeshLayer
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetRareData()?.NavMeshLayer ?? 0u;
            set
            {
                if (value == 0u && (m_GoFlags & GoFlagHasRareData) == 0) return;
                GetOrCreateRareData().NavMeshLayer = value;
            }
        }

        internal Texture2D m_Icon
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetRareData()?.Icon;
            set
            {
                if (ReferenceEquals(value, null) && (m_GoFlags & GoFlagHasRareData) == 0) return;
                GetOrCreateRareData().Icon = value;
            }
        }

        internal int m_MissingScriptCount
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => GetRareData()?.MissingScriptCount ?? 0;
            set
            {
                if (value == 0 && (m_GoFlags & GoFlagHasRareData) == 0) return;
                GetOrCreateRareData().MissingScriptCount = value;
            }
        }

        internal int m_ActivationTransitionDepth
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => (m_GoFlags & GoFlagInActivationTransition) != 0 ? LookupActivationDepth() : 0;
            set => SetActivationDepth(value);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        int LookupActivationDepth() =>
            s_ActivationDepth != null && s_ActivationDepth.TryGetValue(this, out int depth) ? depth : 0;

        [MethodImpl(MethodImplOptions.NoInlining)]
        void SetActivationDepth(int value)
        {
            if (value == 0)
            {
                m_GoFlags &= unchecked((byte)~GoFlagInActivationTransition);
                s_ActivationDepth?.Remove(this);
                return;
            }
            var map = s_ActivationDepth ??= new Dictionary<GameObject, int>(ReferenceEqualityComparer.Instance);
            map[this] = value;
            m_GoFlags |= GoFlagInActivationTransition;
        }

        internal void AssignSerializedTag(string tag)
        {
            m_Tag = tag ?? "Untagged";
            if (TagManager.TryGetTagIndex(m_Tag, out uint index))
            {
                m_TagIndex = index;
                m_HasTagIndex = true;
            }
            else
            {
                m_TagIndex = TagManager.UndefinedTagIndex;
                m_HasTagIndex = false;
            }
        }

        internal uint ResolveTagIndex()
        {
            if (m_HasTagIndex) return m_TagIndex;
            if (TagManager.TryGetTagIndex(m_Tag, out uint index))
            {
                m_TagIndex = index;
                m_HasTagIndex = true;
                return index;
            }
            return TagManager.UndefinedTagIndex;
        }

        public GameObject(string name)
        {
            m_Name = name ?? "";
            Internal_Create(this, null);
        }

        public GameObject() : this("New Game Object")
        {
        }

        public GameObject(string name, params Type[] components)
        {
            m_Name = name ?? "";
            Internal_Create(this, components);
        }

        /// <summary>Used by loaders that add the transform themselves.</summary>
        internal GameObject(string name, bool bare)
        {
            m_Name = name ?? "";
        }

        /// <summary>A hidden object the engine keeps for its own work (a capture camera): it is in
        /// no scene, so no scene lists it among its roots and it takes no sibling index there.</summary>
        internal static GameObject CreateDetached(string name)
        {
            var go = new GameObject(name, bare: true);
            Internal_Create(go, null, SceneRegistry.Detached);
            go.hideFlags = HideFlags.HideAndDontSave;
            return go;
        }

        /// <summary>Creates a GameObject with <paramref name="flags"/> set and no Transform or
        /// scene membership yet, matching <c>EditorUtility.Internal_CreateGameObjectWithHideFlags</c>
        /// in Unity 6000.0.71f1 (<c>tests/projects/editorutilsprogram</c>). Scene ownership is
        /// assigned when a <see cref="Transform"/> is attached.</summary>
        internal static GameObject CreateBareWithHideFlags(string name, HideFlags flags)
        {
            var go = new GameObject(name, bare: true);
            go.CheckMainThreadCreation("Internal_CreateGameObjectWithHideFlags");
            go.hideFlags = flags;
            if (EditorHooks.Current.IsScriptedImporting)
            {
                go.m_IsPrefabAsset = true;
                return go;
            }
            if (Compat.GameObjectComponentMemoryMeasured)
                go.m_ProfilerComponentCapacity = 1;
            return go;
        }

        static void Internal_Create(GameObject go, Type[] components, SceneData scene = null)
        {
            go.CheckMainThreadCreation("Internal_CreateGameObject");
            // A GameObject a project's importer makes is part of the asset it imports, as a loaded
            // prefab's are: in no scene, never awake (Unbound's model of the Editor's import, where
            // they never appear in a scene: tests/projects/svgsprites draws only its own copies).
            if (scene == null && EditorHooks.Current.IsScriptedImporting)
            {
                go.m_IsPrefabAsset = true;
                go.AddTransform(typeof(Transform));
                if (components != null)
                    foreach (var type in components)
                        go.AddComponent(type);
                return;
            }
            // During a Single load's teardown this is the incoming scene, not the active one, and
            // it is set before any component wakes up.
            go.m_Scene = (scene ?? SceneRegistry.DefaultCreationScene()).Handle;
            if (scene == null && Compat.GameObjectComponentMemoryMeasured)
                go.m_ProfilerComponentCapacity = 1;
            go.AddTransform(typeof(Transform));
            // Its Transform's added-component message is refused inside OnValidate (Unity
            // 6000.0.71f1, tests/projects/gameinterop hier.validate_add).
            if (ScriptMessages.Validating)
                Log.Engine(LogType.Warning, $"SendMessage cannot be called during Awake, CheckConsistency, or OnValidate ({go.m_Name}: OnDidAddComponent)", go);
            SceneRegistry.AddRoot(go);
            if (components != null)
                foreach (var type in components)
                    go.AddComponent(type);
        }

        internal Transform AddTransform(Type type)
        {
            var t = (Transform)ComponentFactory.Create(type, this);
            m_Transform = t;
            m_Components.Insert(0, t);
            t.SyncRenderWorldLink();
            return t;
        }

        internal override void OnHideFlagsChanged(HideFlags previous)
        {
            if (!Compat.HideFlagsRootOwnershipMeasured) return;
            EnsurePrefabHydrated();
            var flags = hideFlags;
            // The Transform can send callbacks before later components receive their flags.
            for (int i = 0; i < m_Components.Count; i++)
            {
                var component = m_Components[i];
                if (!component.m_Destroyed) component.hideFlags = flags;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void EnsurePrefabHydrated()
        {
            if ((m_GoFlags & GoFlagDeferredPrefab) != 0)
                HydrateDeferredPrefab();
        }

        internal void MarkDeferredPrefab(string guid)
        {
            if (string.IsNullOrEmpty(guid)) return;
            GetOrCreateRareData().DeferredPrefabGuid = guid;
            m_GoFlags |= GoFlagDeferredPrefab;
        }

        internal void ClearDeferredPrefabMarker()
        {
            if ((m_GoFlags & GoFlagDeferredPrefab) == 0) return;
            m_GoFlags &= unchecked((byte)~GoFlagDeferredPrefab);
            var rare = GetRareData();
            if (rare != null) rare.DeferredPrefabGuid = null;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void HydrateDeferredPrefab()
        {
            m_GoFlags &= unchecked((byte)~GoFlagDeferredPrefab);
            var rare = GetRareData();
            string guid = rare?.DeferredPrefabGuid;
            if (rare != null) rare.DeferredPrefabGuid = null;
            if (!string.IsNullOrEmpty(guid))
                AssetDatabaseRuntime.HydrateDeferredPrefab(guid, this);
        }

        internal override void SetName(string value)
        {
            EnsurePrefabHydrated();
            base.SetName(value);
        }

        public Transform transform
        {
            get
            {
                MainThreadCheck.Check("get_transform");
                ThrowIfDestroyed();
                EnsurePrefabHydrated();
                return m_Transform;
            }
        }

        public GameObject gameObject => this;

        public int layer
        {
            get
            {
                MainThreadCheck.Check("get_layer");
                EnsurePrefabHydrated();
                return m_Layer;
            }
            set
            {
                MainThreadCheck.Check("set_layer");
                EnsurePrefabHydrated();
                if (value < 0 || value > 31)
                {
                    Debug.LogError("A game object can only be in one layer. The layer needs to be in the range [0...31]");
                    return;
                }
                if (m_Layer == value) return;
                m_Layer = value;
                PhysicsWorld.NotifyLayerChanged();
                EditorHooks.Current.MarkObjectDirty(this);
                // A renderer's layer is its own data (GPU-driven rendering and native RenderWorld filter by it).
                for (int i = 0; i < m_Components.Count; i++)
                {
                    if (m_Components[i] is Renderer renderer) renderer.Dirty();
                    else if (m_Components[i] is Terrain terrain && terrain.Renderer is { } terrainRenderer) terrainRenderer.Dirty();
                }
            }
        }

        public string tag
        {
            get
            {
                MainThreadCheck.Check("get_tag");
                EnsurePrefabHydrated();
                if (Compat.EditorDialogsTagsMeasured)
                {
                    string name = TagManager.TagToString(ResolveTagIndex());
                    return name.Length > 0 ? name : "Undefined";
                }
                return m_Tag;
            }
            set
            {
                MainThreadCheck.Check("set_tag");
                EnsurePrefabHydrated();
                // An undefined or empty tag is logged and leaves the tag as it was
                // (tests/projects/objecterrors).
                var error = ObjectErrors.TagError(value);
                if (error != null)
                {
                    Log.Engine(LogType.Error, error, this);
                    return;
                }
                m_Tag = value;
                if (TagManager.TryGetTagIndex(value, out uint index))
                {
                    m_TagIndex = index;
                    m_HasTagIndex = true;
                }
                EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        /// <summary>Throws on a destroyed GameObject (measured in the Editor after the destruction
        /// is delivered: tests/projects/destroycontract), like <see cref="activeInHierarchy"/> and
        /// GetComponent. Pending request reads are measured. OnDestroy-time reads retain the
        /// previous flag timing; their accessibility is not measured.</summary>
        public bool activeSelf
        {
            get
            {
                MainThreadCheck.Check("get_activeSelf");
                ThrowIfDestroyed();
                EnsurePrefabHydrated();
                return m_IsActive;
            }
        }

        public bool activeInHierarchy
        {
            get
            {
                MainThreadCheck.Check("get_activeInHierarchy");
                ThrowIfDestroyed();
                return ActiveInHierarchyNoThrow;
            }
        }

        /// <summary>The engine's own check: false for a destroyed GameObject instead of throwing.</summary>
        internal bool ActiveInHierarchyNoThrow
        {
            get
            {
                if (m_Destroyed || m_IsPrefabAsset) return false;
                for (var t = m_Transform; t != null; t = t.m_Parent)
                    if (!t.m_GameObject.m_IsActive || t.m_GameObject.m_AwaitingSceneAwake) return false;
                return true;
            }
        }

        [global::System.@ObsoleteAttribute("GameObject.active is obsolete. Use GameObject.SetActive(), GameObject.activeSelf or GameObject.activeInHierarchy.")]
        public bool active
        {
            get => activeInHierarchy;
            set => SetActive(value);
        }

        public bool isStatic
        {
            get
            {
                EnsurePrefabHydrated();
                return m_StaticEditorFlags != 0;
            }
            set
            {
                EnsurePrefabHydrated();
                m_StaticEditorFlags = value ? int.MaxValue : 0u;
                EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        public Scene scene
        {
            get
            {
                MainThreadCheck.Check("get_scene");
                return new Scene(m_Scene);
            }
        }

        /// <summary>The scene culling mask of this object: its preview scene's allocated mask when
        /// in a preview scene (Unity 6000.0.71f1, tests/projects/sceneprefabrest), otherwise the
        /// Editor's default scene culling mask (tests/projects/defaultcontrols go.*; other releases
        /// unmeasured, every bit).</summary>
        public ulong sceneCullingMask
        {
            get
            {
                if (!Compat.DefaultConstructorStateMeasured) return ulong.MaxValue;
                var data = SceneRegistry.Get(m_Scene);
                if (data != null && data.IsPreview) return data.CullingMask;
                return SceneConstants.DefaultSceneCullingMask;
            }
        }

        /// <summary>Stage &amp; Prefab-Mode-In-Context 64-bit scene culling mask (excluding per-object
        /// Scene Visibility hiding, used for lighting and stage-level queries).</summary>
        internal ulong EffectiveStageSceneCullingMask
        {
            get
            {
                var data = SceneRegistry.Get(m_Scene);
                ulong mask = (data != null && data.IsPreview && data.CullingMask != 0UL)
                    ? data.CullingMask
                    : SceneConstants.DefaultSceneCullingMask;
                return EditorHooks.IsEditorLoaded ? EditorHooks.Current.ModifySceneCullingMask(mask, this) : mask;
            }
        }

        /// <summary>Effective 64-bit scene culling mask used by native/managed rendering and
        /// Scene View isolation (incorporating Prefab Mode In-Context instance hiding and
        /// <c>SceneVisibilityManager</c> Scene-View-only hiding without affecting Game View).</summary>
        internal ulong EffectiveSceneCullingMask
        {
            get
            {
                ulong mask = EffectiveStageSceneCullingMask;
                if (EditorHooks.IsEditorLoaded && EditorHooks.Current.IsHiddenInSceneView(this))
                    mask &= SceneConstants.GameViewObjects;
                return mask;
            }
        }

        public void SetActive(bool value)
        {
            MainThreadCheck.Check("SetActive");
            ThrowIfDestroyed();
            EnsurePrefabHydrated();
            if (m_IsActive == value) return;
            bool wasActive = ActiveInHierarchyNoThrow;
            m_IsActive = value;
            SceneRegistry.BumpHierarchyRevisionFor(this);
            EditorHooks.Current.MarkObjectDirty(this);
            if (Compat.DestroyPhasesMeasured && m_ActivationTransitionDepth != 0)
            {
                Debug.LogError("GameObject is already being activated or deactivated.", this);
                return;
            }
            bool isActive = ActiveInHierarchyNoThrow;
            if (wasActive != isActive)
                Lifecycle.OnHierarchyActiveChanged(this, isActive);
        }

        [Obsolete("gameObject.SetActiveRecursively() is obsolete. Use GameObject.SetActive(), which is now inherited by children.")]
        public void SetActiveRecursively(bool state) => SetActive(state);

        /// <summary>An undefined or empty tag is logged and compares false
        /// (tests/projects/objecterrors, tests/projects/editordialogstags).</summary>
        public bool CompareTag(string tag)
        {
            MainThreadCheck.Check("CompareTag_Internal");
            ThrowIfDestroyed();
            EnsurePrefabHydrated();
            if (Compat.EditorDialogsTagsMeasured)
            {
                var err = ObjectErrors.TagError(tag);
                if (err != null)
                {
                    Log.Engine(LogType.Error, err, this);
                    return false;
                }
                return TagManager.TryGetTagIndex(tag, out uint index) && ResolveTagIndex() == index;
            }
            if (m_Tag == tag && !string.IsNullOrEmpty(tag)) return true;
            var error = ObjectErrors.TagError(tag);
            if (error != null) Log.Engine(LogType.Error, error, this);
            return false;
        }

        public bool CompareTag(TagHandle tag)
        {
            MainThreadCheck.Check("CompareTagHandle_Internal");
            EnsurePrefabHydrated();
            if (Compat.EditorDialogsTagsMeasured)
            {
                ThrowIfDestroyed();
                return ResolveTagIndex() == tag.TagIndex;
            }
            return m_Tag == TagManager.TagToString(tag.TagIndex);
        }

        // ------------------------------------------------------------------ components

        /// <summary>A component added to a prefab asset's GameObject makes the GameObject dirty, so
        /// SaveAssets writes it (matches the Unity 6000.0.71f1 Editor, tests/projects/scenesave
        /// prefab-dirty-saves structure.*); not one an import's postprocessor adds (the import's
        /// result is not the asset's source: unmeasured), nor one added to an imported model's
        /// GameObject or to a GameObject of an .asset file (unmeasured).</summary>
        public Component AddComponent(Type componentType)
        {
            MainThreadCheck.Check("Internal_AddComponentWithType");
            ThrowIfDestroyed();
            EnsurePrefabHydrated();
            var component = ComponentFactory.Add(this, componentType);
            if (component != null && IsPersistentAsset && !EditorHooks.Current.IsScriptedImporting && InPrefabFile()) EditorHooks.Current.SetDirty(this);
            return component;
        }

        public T AddComponent<T>() where T : Component => (T)AddComponent(typeof(T));

        /// <summary>Whether this asset GameObject is one of a .prefab file's.</summary>
        bool InPrefabFile() =>
            Unbound.Runtime.AssetDatabaseRuntime.TryGetLocation(this, out var guid, out _)
            && Unbound.Runtime.AssetDatabaseRuntime.PathOf(guid)?.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) == true;

        [global::System.@ObsoleteAttribute("GameObject.AddComponent with string argument has been deprecated. Use GameObject.AddComponent<T>() instead. (UnityUpgradable).", true)] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)]
        public Component AddComponent(string className) => throw new NotSupportedException("AddComponent(string) is not supported.");

        /// <summary>Throws on a destroyed GameObject (measured for the generic overload in the
        /// Editor after the destruction is delivered: tests/projects/destroycontract). Type and
        /// string overloads use the same guard by implementation choice and are unmeasured.
        /// A live GameObject without the component gives null.</summary>
        public Component GetComponent(Type type)
        {
            MainThreadCheck.Check("GetComponent");
            ThrowIfDestroyed();
            ObjectErrors.CheckComponentQuery(type);
            return FindComponent(type);
        }

        public T GetComponent<T>()
        {
            MainThreadCheck.Check("GetComponentFastPath");
            ThrowIfDestroyed();
            ObjectErrors.CheckComponentQuery<T>();
            return FindComponent<T>();
        }

        /// <summary>The engine's own lookup: the first live component of the type, without the
        /// destroyed-object check of GetComponent.</summary>
        internal Component FindComponent(Type type)
        {
            if (type == null) return null;
            EnsurePrefabHydrated();
            var comps = m_Components;
            for (int i = 0; i < comps.Count; i++)
            {
                var c = comps[i];
                if (!c.m_Destroyed && type.IsInstanceOfType(c))
                    return c;
            }
            return null;
        }

        internal T FindComponent<T>()
        {
            EnsurePrefabHydrated();
            var comps = m_Components;
            for (int i = 0; i < comps.Count; i++)
            {
                var c = comps[i];
                if (!c.m_Destroyed && c is T t)
                    return t;
            }
            return default;
        }

        /// <summary>The first component whose class is named so, by its name or its full name
        /// with the namespace (as data binding libraries store them).</summary>
        public Component GetComponent(string type)
        {
            ThrowIfDestroyed();
            EnsurePrefabHydrated();
            var comps = m_Components;
            for (int i = 0; i < comps.Count; i++)
            {
                var c = comps[i];
                if (c.m_Destroyed) continue;
                var t = c.GetType();
                if (t.Name == type || t.FullName == type)
                    return c;
            }
            return null;
        }

        // TryGetComponent on a destroyed GameObject is not measured: it keeps answering false.
        public bool TryGetComponent(Type type, out Component component)
        {
            ObjectErrors.CheckComponentQuery(type);
            component = FindComponent(type);
            return component != null;
        }

        public bool TryGetComponent<T>(out T component)
        {
            ObjectErrors.CheckComponentQuery<T>();
            component = FindComponent<T>();
            return component != null && !(component is Object o && o.m_Destroyed);
        }

        public Component GetComponentInChildren(Type type) => GetComponentInChildren(type, false);

        public Component GetComponentInChildren(Type type, bool includeInactive)
        {
            ObjectErrors.CheckComponentQuery(type);
            EnsurePrefabHydrated();
            return ComponentQueries.InChildren(this, type, includeInactive);
        }

        public T GetComponentInChildren<T>() => GetComponentInChildren<T>(false);

        public T GetComponentInChildren<T>(bool includeInactive)
        {
            ObjectErrors.CheckComponentQuery<T>();
            EnsurePrefabHydrated();
            return ComponentQueries.InChildren<T>(this, includeInactive);
        }

        public Component GetComponentInParent(Type type) => GetComponentInParent(type, false);

        public Component GetComponentInParent(Type type, bool includeInactive)
        {
            ObjectErrors.CheckComponentQuery(type);
            EnsurePrefabHydrated();
            return ComponentQueries.InParent(this, type, includeInactive);
        }

        public T GetComponentInParent<T>() => GetComponentInParent<T>(false);

        public T GetComponentInParent<T>(bool includeInactive)
        {
            ObjectErrors.CheckComponentQuery<T>();
            EnsurePrefabHydrated();
            return ComponentQueries.InParent<T>(this, includeInactive);
        }

        public Component[] GetComponents(Type type)
        {
            MainThreadCheck.Check("GetComponentsInternal");
            ObjectErrors.CheckComponentQuery(type);
            EnsurePrefabHydrated();
            using var lease = UnityEngine.Pool.ListPool<Component>.Get(out var list);
            ComponentQueries.OnSelf(this, type, list);
            return list.Count == 0 ? Array.Empty<Component>() : list.ToArray();
        }

        public T[] GetComponents<T>()
        {
            MainThreadCheck.Check("GetComponentsInternal");
            ObjectErrors.CheckComponentQuery<T>();
            EnsurePrefabHydrated();
            using var lease = UnityEngine.Pool.ListPool<T>.Get(out var list);
            ComponentQueries.OnSelf(this, list);
            return list.Count == 0 ? Array.Empty<T>() : list.ToArray();
        }

        public void GetComponents(Type type, List<Component> results)
        {
            MainThreadCheck.Check("GetComponentsInternal");
            ObjectErrors.CheckComponentQuery(type);
            EnsurePrefabHydrated();
            if (results == null) return;
            results.Clear();
            ComponentQueries.OnSelf(this, type, results);
        }

        /// <summary>No list is no answer, without an error (tests/projects/objecterrors).</summary>
        public void GetComponents<T>(List<T> results)
        {
            MainThreadCheck.Check("GetComponentsInternal");
            ObjectErrors.CheckComponentQuery<T>();
            EnsurePrefabHydrated();
            if (results == null) return;
            results.Clear();
            ComponentQueries.OnSelf(this, results);
        }

        public Component[] GetComponentsInChildren(Type type) => GetComponentsInChildren(type, false);

        public Component[] GetComponentsInChildren(Type type, [UnityEngine.Internal.DefaultValue("false")] bool includeInactive)
        {
            ObjectErrors.CheckComponentQuery(type);
            EnsurePrefabHydrated();
            using var lease = UnityEngine.Pool.ListPool<Component>.Get(out var list);
            ComponentQueries.AllInChildren(this, type, includeInactive, list);
            return list.Count == 0 ? Array.Empty<Component>() : list.ToArray();
        }

        public T[] GetComponentsInChildren<T>() => GetComponentsInChildren<T>(false);

        public T[] GetComponentsInChildren<T>(bool includeInactive)
        {
            ObjectErrors.CheckComponentQuery<T>();
            EnsurePrefabHydrated();
            using var lease = UnityEngine.Pool.ListPool<T>.Get(out var list);
            ComponentQueries.AllInChildren(this, includeInactive, list);
            return list.Count == 0 ? Array.Empty<T>() : list.ToArray();
        }

        public void GetComponentsInChildren<T>(List<T> results) => GetComponentsInChildren(false, results);

        public void GetComponentsInChildren<T>(bool includeInactive, List<T> results)
        {
            ObjectErrors.CheckComponentQuery<T>();
            EnsurePrefabHydrated();
            if (results == null) return;
            results.Clear();
            ComponentQueries.AllInChildren(this, includeInactive, results);
        }

        public Component[] GetComponentsInParent(Type type) => GetComponentsInParent(type, false);

        public Component[] GetComponentsInParent(Type type, [UnityEngine.Internal.DefaultValue("false")] bool includeInactive)
        {
            ObjectErrors.CheckComponentQuery(type);
            EnsurePrefabHydrated();
            using var lease = UnityEngine.Pool.ListPool<Component>.Get(out var list);
            ComponentQueries.AllInParent(this, type, includeInactive, list);
            return list.Count == 0 ? Array.Empty<Component>() : list.ToArray();
        }

        public T[] GetComponentsInParent<T>() => GetComponentsInParent<T>(false);

        public T[] GetComponentsInParent<T>(bool includeInactive)
        {
            ObjectErrors.CheckComponentQuery<T>();
            EnsurePrefabHydrated();
            using var lease = UnityEngine.Pool.ListPool<T>.Get(out var list);
            ComponentQueries.AllInParent(this, includeInactive, list);
            return list.Count == 0 ? Array.Empty<T>() : list.ToArray();
        }

        public void GetComponentsInParent<T>(bool includeInactive, List<T> results)
        {
            ObjectErrors.CheckComponentQuery<T>();
            EnsurePrefabHydrated();
            if (results == null) return;
            results.Clear();
            ComponentQueries.AllInParent(this, includeInactive, results);
        }

        internal void AddComponentToList(Component component)
        {
            m_Components.Add(component);
            if (component is MonoBehaviour) PhysicsWorld.NotifyContactTopologyChanged();
            else if (component is WheelCollider) PhysicsWorld.NotifyWheelTopologyChanged();
            SceneRegistry.BumpHierarchyRevisionFor(this);
            if (m_ProfilerComponentCapacity != 0 && m_Components.Count > m_ProfilerComponentCapacity)
                m_ProfilerComponentCapacity = Math.Max(m_Components.Count, m_ProfilerComponentCapacity * 2);
        }

        public int GetComponentCount()
        {
            EnsurePrefabHydrated();
            return m_Components.Count;
        }

        public Component GetComponentAtIndex(int index)
        {
            EnsurePrefabHydrated();
            if (index < 0 || index >= m_Components.Count)
                throw new ArgumentOutOfRangeException(nameof(index), "Valid range is 0 to GetComponentCount() - 1.");
            return m_Components[index];
        }

        public T GetComponentAtIndex<T>(int index) where T : Component => (T)GetComponentAtIndex(index);

        public int GetComponentIndex(Component component)
        {
            EnsurePrefabHydrated();
            return Unbound.Runtime.IdentityLists.IndexOf(m_Components, component);
        }

        // ------------------------------------------------------------------ messages

        public void SendMessageUpwards(string methodName, [UnityEngine.Internal.DefaultValue("null")] object value, [UnityEngine.Internal.DefaultValue("SendMessageOptions.RequireReceiver")] SendMessageOptions options)
        {
            EnsurePrefabHydrated();
            for (var t = m_Transform; t != null; t = t.m_Parent)
                Messaging.Send(t.m_GameObject, methodName, value, SendMessageOptions.DontRequireReceiver, out _);
        }

        public void SendMessageUpwards(string methodName, object value) => SendMessageUpwards(methodName, value, SendMessageOptions.RequireReceiver);
        public void SendMessageUpwards(string methodName) => SendMessageUpwards(methodName, null, SendMessageOptions.RequireReceiver);
        public void SendMessageUpwards(string methodName, SendMessageOptions options) => SendMessageUpwards(methodName, null, options);

        public void SendMessage(string methodName, [UnityEngine.Internal.DefaultValue("null")] object value, [UnityEngine.Internal.DefaultValue("SendMessageOptions.RequireReceiver")] SendMessageOptions options)
        {
            EnsurePrefabHydrated();
            Messaging.Send(this, methodName, value, options, out _);
        }

        public void SendMessage(string methodName, object value) => SendMessage(methodName, value, SendMessageOptions.RequireReceiver);
        public void SendMessage(string methodName) => SendMessage(methodName, null, SendMessageOptions.RequireReceiver);
        public void SendMessage(string methodName, SendMessageOptions options) => SendMessage(methodName, null, options);

        public void BroadcastMessage(string methodName, [UnityEngine.Internal.DefaultValue("null")] object parameter, [UnityEngine.Internal.DefaultValue("SendMessageOptions.RequireReceiver")] SendMessageOptions options)
        {
            EnsurePrefabHydrated();
            Messaging.Broadcast(this, methodName, parameter, options);
        }

        public void BroadcastMessage(string methodName, object parameter) => BroadcastMessage(methodName, parameter, SendMessageOptions.RequireReceiver);
        public void BroadcastMessage(string methodName) => BroadcastMessage(methodName, null, SendMessageOptions.RequireReceiver);
        public void BroadcastMessage(string methodName, SendMessageOptions options) => BroadcastMessage(methodName, null, options);

        // ------------------------------------------------------------------ statics

        public static GameObject Find(string name)
        {
            MainThreadCheck.Check("Find");
            return SceneRegistry.FindByPath(name);
        }

        public static GameObject FindWithTag(string tag) => FindGameObjectWithTag(tag);

        public static GameObject FindGameObjectWithTag(string tag)
        {
            MainThreadCheck.Check("FindGameObjectWithTag");
            ObjectErrors.CheckTagLookup(tag);
            if (Compat.EditorDialogsTagsMeasured)
            {
                if (!TagManager.TryGetTagIndex(tag, out uint index)) return null;
                foreach (var go in SceneRegistry.AllGameObjects(includeInactive: false))
                    if (go.ResolveTagIndex() == index) return go;
                return null;
            }
            foreach (var go in SceneRegistry.AllGameObjects(includeInactive: false))
                if (go.m_Tag == tag) return go;
            return null;
        }

        public static GameObject[] FindGameObjectsWithTag(string tag)
        {
            MainThreadCheck.Check("FindGameObjectsWithTag");
            ObjectErrors.CheckTagLookup(tag);
            var list = new List<GameObject>();
            if (Compat.EditorDialogsTagsMeasured)
            {
                if (!TagManager.TryGetTagIndex(tag, out uint index)) return list.ToArray();
                foreach (var go in SceneRegistry.AllGameObjects(includeInactive: false))
                    if (go.ResolveTagIndex() == index) list.Add(go);
                return list.ToArray();
            }
            foreach (var go in SceneRegistry.AllGameObjects(includeInactive: false))
                if (go.m_Tag == tag) list.Add(go);
            return list.ToArray();
        }

        public static GameObject CreatePrimitive(PrimitiveType type) => Primitives.Create(type);

        internal override void OnEngineDestroyRequested()
        {
            foreach (var component in m_Components) component.NotifyEngineDestroyRequested();
            if (m_Transform != null)
                foreach (var child in m_Transform.m_Children) child.m_GameObject.NotifyEngineDestroyRequested();
        }

        internal override void OnEngineDestroy()
        {
            SceneRegistry.RemoveRoot(this);
        }
    }



    public partial struct TagHandle
    {
        private uint _tagIndex;
        internal uint TagIndex => _tagIndex;

        /// <summary>Looks up a defined tag handle by name (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/editordialogstags rest taghandle.*).</summary>
        public static TagHandle GetExistingTag(string tagName)
        {
            if (Compat.EditorDialogsTagsMeasured)
            {
                MainThreadCheck.Check("ExtractTagThrowing");
                if (string.IsNullOrEmpty(tagName))
                    throw new ArgumentException(ObjectErrors.TagNullOrEmpty);
                if (!TagManager.TryGetTagIndex(tagName, out uint index))
                    throw new UnityException(ObjectErrors.TagNotDefined(tagName));
                return new TagHandle { _tagIndex = index };
            }
            if (!TagManager.TryGetTagIndex(tagName, out uint legacyIndex))
                throw new ArgumentException($"Tag \"{tagName}\" is not defined.");
            return new TagHandle { _tagIndex = legacyIndex };
        }

        public override string ToString()
        {
            if (Compat.EditorDialogsTagsMeasured)
                MainThreadCheck.Check("TagToString");
            return TagManager.TagToString(_tagIndex);
        }
    }
}
