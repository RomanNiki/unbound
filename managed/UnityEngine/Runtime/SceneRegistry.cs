using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    internal readonly struct SceneHandle : IEquatable<SceneHandle>
    {
        internal readonly int Value;
        internal SceneHandle(int value) { Value = value; }
        public bool Equals(SceneHandle other) => Value == other.Value;
        public override bool Equals(object obj) => obj is SceneHandle h && h.Value == Value;
        public override int GetHashCode() => Value;
        public static bool operator ==(SceneHandle a, SceneHandle b) => a.Value == b.Value;
        public static bool operator !=(SceneHandle a, SceneHandle b) => a.Value != b.Value;
    }

    internal sealed class SceneData
    {
        internal SceneHandle Handle;
        internal string Name = "";
        internal string Path = "";
        /// <summary>What the scene's documents load by when not its path (an AssetBundle's scene).</summary>
        internal string LoadKey;
        internal int BuildIndex = -1;
        internal bool IsLoaded;
        internal bool IsDirty;
        internal int DirtyID;
        internal Scene.LoadingState LoadingState;
        internal readonly List<GameObject> Roots = new List<GameObject>();
        /// <summary>The Editor's errors for the scene's instances of missing prefabs, which it logs
        /// whenever it loads the scene (null: none).</summary>
        internal List<string> MissingPrefabErrors;
        /// <summary>The file ids of the objects the scene file made (GlobalObjectId names scene
        /// objects by them).</summary>
        internal readonly Dictionary<Object, long> FileIds = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
        /// <summary>The file ids of the stripped documents standing for prefab instances'
        /// GameObjects in the scene's file (a component added to one names it).</summary>
        internal readonly Dictionary<Object, long> StrippedIds = new Dictionary<Object, long>(ReferenceEqualityComparer.Instance);
        /// <summary>The loaded scene file whose objects were built into this scene, retained so
        /// live lighting data reloads can remap file IDs to live scene objects.</summary>
        internal LoadedFile File;
        /// <summary>Snapshot of the scene's serialized Edit-mode hierarchy and component
        /// state when opened or last saved, so <see cref="EditorSession"/> detects unmarked
        /// in-memory Edit-mode mutations before reloading from disk.</summary>
        internal object EditModeSnapshot;
        /// <summary>The scene's Lighting Settings (its LightmapSettings' m_LightingSettings, or
        /// what UnityEditor.Lightmapping assigned since); null: none.</summary>
        internal LightingSettings LightingSettings;
        /// <summary>The scene's LightmapSettings m_LightmapEditorSettings.m_ReflectionCompression.</summary>
        internal UnityEngine.Rendering.ReflectionCubemapCompression ReflectionCubemapCompression = UnityEngine.Rendering.ReflectionCubemapCompression.Auto;
        /// <summary>The Lighting Data asset its LightmapSettings name (null when none).</summary>
        internal ObjectRef LightingDataRef;
        /// <summary>The Editor bakes it when it opens it (Lightmapping.bakeOnSceneLoad): its
        /// Lighting Data asset is then a new one Unbound does not name.</summary>
        internal bool BakedOnOpen;
        /// <summary>A script's bake in Edit mode wrote the scene's lighting data, which
        /// <see cref="LightingDataRef"/> then names.</summary>
        internal bool LightingDataWritten;
        /// <summary>The Editor opened the scene (the first scene, the one Play mode starts with,
        /// EditorSceneManager.OpenScene), as opposed to loading it at runtime (SceneManager):
        /// the Editor bakes an opened scene that asks for it (Lightmapping.bakeOnSceneLoad).</summary>
        internal bool OpenedInEditor;
        /// <summary>A preview scene of the Editor's (a prefab's contents loaded for editing, or one
        /// EditorSceneManager.NewPreviewScene made): not listed by SceneManager.</summary>
        internal bool IsPreview;
        /// <summary>The scene's culling mask (DefaultSceneCullingMask for normal scenes; an allocated
        /// bit in 0..59 for preview scenes when allocated).</summary>
        internal ulong CullingMask = SceneConstants.DefaultSceneCullingMask;
        /// <summary>A scene EditorSceneManager.CreateSceneAsset builds to write a new scene file:
        /// its render settings name no skybox material (tests/projects/projectwindowutil
        /// create.scene).</summary>
        internal bool IsNewSceneAsset;
        /// <summary>On-disk scene file signature when prefab baselines were captured (so external
        /// file edits invalidate the unchanged-instance fast path).</summary>
        internal string BaselineFilePath;
        internal long BaselineFileLength;
        internal long BaselineFileWriteTicks;
    }

    /// <summary>The loaded scenes and their root GameObjects, in hierarchy order.</summary>
    internal static class SceneRegistry
    {
        static readonly Dictionary<int, SceneData> s_Scenes = new Dictionary<int, SceneData>();
        /// <summary>Loaded scenes in load order (what SceneManager.GetSceneAt indexes).</summary>
        internal static readonly List<SceneData> Loaded = new List<SceneData>();
        static int s_NextHandle = 2;
        static SceneData s_Active;
        static ulong s_UsedPreviewMasks;
        static long s_HierarchyRevision = 1;
        const int PreviewCullingMaskBitCount = 60;

        /// <summary>Monotonic structural revision incremented whenever scene hierarchy membership,
        /// parenting, sibling order, active state, GameObject name, or components change.</summary>
        internal static long HierarchyRevision => System.Threading.Volatile.Read(ref s_HierarchyRevision);

        internal static void BumpHierarchyRevision() => System.Threading.Interlocked.Increment(ref s_HierarchyRevision);

        internal static void BumpHierarchyRevisionFor(GameObject go)
        {
            if (go != null && !go.m_IsPrefabAsset && !IsDetached(go.m_Scene))
                System.Threading.Interlocked.Increment(ref s_HierarchyRevision);
        }

        static ulong AllocatePreviewCullingMask()
        {
            for (int bit = 0; bit < PreviewCullingMaskBitCount; bit++)
            {
                ulong mask = 1UL << bit;
                if ((s_UsedPreviewMasks & mask) == 0)
                {
                    s_UsedPreviewMasks |= mask;
                    return mask;
                }
            }
            Debug.LogError("Maximum number of simultaneous preview scenes with allocated culling masks reached.");
            return 0UL;
        }

        /// <summary>The active scene: its RenderSettings are the ones in effect.</summary>
        internal static SceneData Active
        {
            get => s_Active;
            set
            {
                if (s_Active == value) return;
                s_Active = value;
                BumpHierarchyRevision();
                RenderSettings.ActiveSceneChanged(value);
            }
        }
        static SceneData s_DontDestroyOnLoad;

        internal static SceneData Create(string name, string path, int buildIndex)
        {
            var scene = new SceneData
            {
                Handle = new SceneHandle(s_NextHandle),
                Name = name,
                Path = path,
                BuildIndex = buildIndex,
            };
            s_NextHandle += 2;
            s_Scenes[scene.Handle.Value] = scene;
            return scene;
        }

        /// <summary>A preview scene of the Editor's: loaded, in no list of loaded scenes.</summary>
        internal static SceneData CreatePreview(string name, string path, bool allocateSceneCullingMask = true)
        {
            var scene = Create(name, path, -1);
            scene.IsPreview = true;
            scene.IsLoaded = true;
            scene.LoadingState = Scene.LoadingState.Loaded;
            scene.CullingMask = allocateSceneCullingMask ? AllocatePreviewCullingMask() : 0UL;
            return scene;
        }

        /// <summary>How many preview scenes are open.</summary>
        internal static int PreviewCount
        {
            get
            {
                int count = 0;
                foreach (var scene in s_Scenes.Values)
                    if (scene.IsPreview) count++;
                return count;
            }
        }

        /// <summary>Loaded preview scenes currently open (including LoadPrefabContents scenes).</summary>
        internal static List<SceneData> PreviewScenes()
        {
            var list = new List<SceneData>();
            foreach (var scene in s_Scenes.Values)
                if (scene.IsPreview && scene.IsLoaded) list.Add(scene);
            return list;
        }

        /// <summary>The scene file and file id an object was loaded from.</summary>
        internal static bool TryGetFileId(Object obj, out string scenePath, out long fileId)
        {
            int count = Loaded.Count;
            if (count == 1)
            {
                var single = Loaded[0];
                if (single.FileIds.TryGetValue(obj, out fileId))
                {
                    scenePath = single.Path;
                    return true;
                }
                scenePath = null;
                fileId = 0;
                return false;
            }
            if (count > 1)
            {
                GameObject owner = obj as GameObject ?? (obj as Component)?.m_GameObject;
                if (owner != null && s_Scenes.TryGetValue(owner.m_Scene.Value, out var ownScene)
                    && !ownScene.IsPreview
                    && ownScene.FileIds.TryGetValue(obj, out fileId)
                    && Loaded.Contains(ownScene))
                {
                    scenePath = ownScene.Path;
                    return true;
                }
                for (int i = 0; i < count; i++)
                {
                    var scene = Loaded[i];
                    if (scene.FileIds.TryGetValue(obj, out fileId))
                    {
                        scenePath = scene.Path;
                        return true;
                    }
                }
            }
            scenePath = null;
            fileId = 0;
            return false;
        }

        internal static Object FindByFileId(string scenePath, long fileId)
        {
            foreach (var scene in Loaded)
            {
                if (!string.Equals(scene.Path, scenePath, StringComparison.Ordinal)) continue;
                foreach (var pair in scene.FileIds)
                    if (pair.Value == fileId && pair.Key != null) return pair.Key;
            }
            return null;
        }

        internal static SceneData Get(SceneHandle handle) =>
            s_Scenes.TryGetValue(handle.Value, out var scene) ? scene : null;

        /// <summary>Detaches any component from an unloading collectible game domain held by live
        /// scene, DontDestroyOnLoad, or detached GameObjects so the old domain can unload cleanly.
        /// Pass 1 uses <see cref="Object.DestroyImmediate(Object)"/> so teardown callbacks can release
        /// unmanaged resources; pass 2 silently detaches any component recreated during teardown
        /// (for example lazy singleton helpers recreated from <c>OnDestroy</c>) without re-invoking
        /// domain callbacks.</summary>
        internal static void EvictDomainComponents(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            var toDestroy = new List<Component>();
            var touchedGos = new List<GameObject>();
            CollectAllDomainComponents(oldContext, toDestroy);
            // Pass 1: destroy in dependency-safe order so [RequireComponent] pairs don't log
            // "Can't remove ... because ... depends on it"; any remaining components (e.g.
            // required by a surviving host component or recreated during OnDestroy) fall through
            // to Pass 2 silent detachment.
            bool progress = true;
            while (progress)
            {
                progress = false;
                for (int i = 0; i < toDestroy.Count; i++)
                {
                    var c = toDestroy[i];
                    if (c is null || c.m_Destroyed) continue;
                    if (Destruction.RequiredBy(c) != null) continue;
                    var go = c.m_GameObject;
                    if (go is not null) touchedGos.Add(go);
                    Object.DestroyImmediate(c);
                    progress = true;
                }
            }
            for (int i = 0; i < touchedGos.Count; i++)
                DestroyEmptyHelperGameObject(touchedGos[i]);

            toDestroy.Clear();
            CollectAllDomainComponents(oldContext, toDestroy);
            for (int i = 0; i < toDestroy.Count; i++)
            {
                var c = toDestroy[i];
                if (c is null) continue;
                var go = c.m_GameObject;
                if (go is not null) go.m_Components.Remove(c);
                c.m_Destroyed = true;
                if (c is MonoBehaviour) PhysicsWorld.NotifyContactTopologyChanged();
                else if (c is WheelCollider) PhysicsWorld.NotifyWheelTopologyChanged();
                ObjectDispatch.Destroyed(c);
                c.OnEngineDestroy();
                ObjectRegistry.Unregister(c);
                EditorHooks.Current.ForgetDestroyed(c.m_InstanceID);
                DestroyEmptyHelperGameObject(go);
            }

            EvictDomainSceneIdMaps(oldContext);
        }

        static void DestroyEmptyHelperGameObject(GameObject go)
        {
            // If a detached or HideAndDontSave helper GameObject now holds only its Transform, drop it too.
            if (go is not null && !go.m_Destroyed
                && ((s_Detached != null && go.m_Scene == s_Detached.Handle)
                    || (go.HideFlagsNoThrow & HideFlags.HideAndDontSave) == HideFlags.HideAndDontSave)
                && go.m_Components.Count == 1 && go.m_Components[0] is Transform && go.m_Transform.m_Children.Count == 0)
                Object.DestroyImmediate(go);
        }

        static void EvictDomainSceneIdMaps(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            var scenes = new List<SceneData>(s_Scenes.Values);
            if (s_DontDestroyOnLoad != null && !scenes.Contains(s_DontDestroyOnLoad)) scenes.Add(s_DontDestroyOnLoad);
            if (s_Detached != null && !scenes.Contains(s_Detached)) scenes.Add(s_Detached);
            List<Object> stale = null;
            List<long> staleIds = null;
            foreach (var scene in scenes)
            {
                if (scene == null) continue;
                EvictDomainKeys(scene.FileIds, oldContext, ref stale);
                EvictDomainKeys(scene.StrippedIds, oldContext, ref stale);
                EvictDomainLoadedFile(scene.File, oldContext, ref staleIds, ref stale);
            }
        }

        static void EvictDomainLoadedFile(LoadedFile file, System.Runtime.Loader.AssemblyLoadContext oldContext,
            ref List<long> staleIds, ref List<Object> stale)
        {
            if (file == null) return;
            if (file.MainObject is not null && GameDomain.BelongsTo(file.MainObject.GetType(), oldContext))
                file.MainObject = null;
            if (file.Objects.Count > 0)
            {
                staleIds?.Clear();
                foreach (var pair in file.Objects)
                    if (pair.Value is null || GameDomain.BelongsTo(pair.Value.GetType(), oldContext))
                        (staleIds ??= new List<long>()).Add(pair.Key);
                if (staleIds != null)
                    for (int i = 0; i < staleIds.Count; i++)
                        file.Objects.Remove(staleIds[i]);
            }
            if (file.UnloadedObjects != null && file.UnloadedObjects.Count > 0)
            {
                staleIds?.Clear();
                foreach (var pair in file.UnloadedObjects)
                    if (pair.Value == null || GameDomain.BelongsTo(pair.Value, oldContext))
                        (staleIds ??= new List<long>()).Add(pair.Key);
                if (staleIds != null)
                    for (int i = 0; i < staleIds.Count; i++)
                        file.UnloadedObjects.Remove(staleIds[i]);
            }
            if (file.SourceObjects != null && file.SourceObjects.Count > 0)
            {
                stale?.Clear();
                foreach (var obj in file.SourceObjects)
                    if (obj is null || GameDomain.BelongsTo(obj.GetType(), oldContext))
                        (stale ??= new List<Object>()).Add(obj);
                if (stale != null)
                    for (int i = 0; i < stale.Count; i++)
                        file.SourceObjects.Remove(stale[i]);
            }
        }

        static void EvictDomainKeys(Dictionary<Object, long> map, System.Runtime.Loader.AssemblyLoadContext oldContext, ref List<Object> stale)
        {
            if (map == null || map.Count == 0) return;
            stale?.Clear();
            foreach (var key in map.Keys)
                if (key is null || GameDomain.BelongsTo(key.GetType(), oldContext))
                    (stale ??= new List<Object>()).Add(key);
            if (stale == null || stale.Count == 0) return;
            for (int i = 0; i < stale.Count; i++)
                map.Remove(stale[i]);
        }

        static void CollectAllDomainComponents(System.Runtime.Loader.AssemblyLoadContext oldContext, List<Component> into)
        {
            var scenes = new List<SceneData>(s_Scenes.Values);
            if (s_DontDestroyOnLoad != null && !scenes.Contains(s_DontDestroyOnLoad)) scenes.Add(s_DontDestroyOnLoad);
            if (s_Detached != null && !scenes.Contains(s_Detached)) scenes.Add(s_Detached);
            foreach (var scene in scenes)
            {
                if (scene == null) continue;
                var roots = new List<GameObject>(scene.Roots);
                foreach (var root in roots)
                {
                    if (root is null || root.m_Destroyed) continue;
                    CollectDomainComponents(root.m_Transform, oldContext, into);
                }
            }
        }

        static void CollectDomainComponents(Transform tr, System.Runtime.Loader.AssemblyLoadContext oldContext, List<Component> into)
        {
            if (tr is null) return;
            var go = tr.m_GameObject;
            if (go is not null && !go.m_Destroyed)
            {
                for (int i = 0; i < go.m_Components.Count; i++)
                {
                    var c = go.m_Components[i];
                    if (c is not null && !c.m_Destroyed && GameDomain.BelongsTo(c.GetType(), oldContext))
                        into.Add(c);
                }
            }
            for (int i = 0; i < tr.m_Children.Count; i++)
                CollectDomainComponents(tr.m_Children[i], oldContext, into);
        }

        internal static void Forget(SceneData scene)
        {
            s_Scenes.Remove(scene.Handle.Value);
            Loaded.Remove(scene);
            scene.File = null;
            if (scene.IsPreview && scene.CullingMask != 0)
                s_UsedPreviewMasks &= ~scene.CullingMask;
            LightProbes.SceneForgotten(scene.Handle.Value);
            // Also for scenes closed without an unload (leaving Play mode).
            SceneNavMesh.SceneUnloaded(scene.Handle.Value);
            BumpHierarchyRevision();
        }

        internal static bool IsDontDestroyOnLoad(SceneData scene) => scene != null && scene == s_DontDestroyOnLoad;

        static SceneData s_Detached;

        /// <summary>Objects in no scene: roots with HideFlags.DontSave a Single load kept (their
        /// scene is invalid, measured: tests/projects/messages). The game sees no scene; the
        /// engine still finds and updates them.</summary>
        internal static SceneData Detached
        {
            get
            {
                if (s_Detached == null)
                {
                    s_Detached = new SceneData { Handle = new SceneHandle(s_NextHandle), IsLoaded = true, LoadingState = Scene.LoadingState.Loaded };
                    s_NextHandle += 2;
                }
                return s_Detached;
            }
        }

        /// <summary>A scene by handle, the detached one included.</summary>
        static SceneData Holder(SceneHandle handle) =>
            Get(handle) ?? (s_Detached != null && handle == s_Detached.Handle ? s_Detached : null);

        /// <summary>The scene of objects that survive scene loads; created on first use.</summary>
        internal static SceneData ExistingDontDestroyOnLoad => s_DontDestroyOnLoad;

        internal static SceneData DontDestroyOnLoad
        {
            get
            {
                if (s_DontDestroyOnLoad == null)
                {
                    s_DontDestroyOnLoad = Create("DontDestroyOnLoad", "", -1);
                    s_DontDestroyOnLoad.IsLoaded = true;
                    s_DontDestroyOnLoad.LoadingState = Scene.LoadingState.Loaded;
                }
                return s_DontDestroyOnLoad;
            }
        }

        /// <summary>Back to Edit mode: no scene is loaded but a new untitled one.</summary>
        internal static void ResetToUntitled()
        {
            ClearPlayModeScenes();
            EnsureActive();
        }

        internal static void ClearPlayModeScenes()
        {
            UnityEngine.SceneManagement.SceneManagerInternal.ResetPending();
            foreach (var scene in Loaded.ToArray()) Forget(scene);
            if (s_DontDestroyOnLoad != null) s_DontDestroyOnLoad.Roots.Clear();
            // Internal unsaved holders survive stopping Play (tests/projects/hiddenroots).
            // Keep them registered until final shutdown rather than orphaning live objects.
            Active = null;
        }

        /// <summary>Before any scene is loaded, objects go to an untitled scene, like the Editor's.</summary>
        internal static SceneData EnsureActive()
        {
            if (Active == null)
            {
                Active = Create("", "", -1);
                Active.IsLoaded = true;
                Active.LoadingState = Scene.LoadingState.Loaded;
                Loaded.Add(Active);
                if (!Application.IsPlayingRuntime && Compat.SceneFileInstanceIdsMeasured)
                    RenderSettings.RefreshBaseline(Active);
                if (Compat.NewObjectDocumentsMeasured)
                    Active.LightingDataRef = SceneConstants.BuiltinLightingDataDefault;
            }
            return Active;
        }

        /// <summary>A SceneManager Single load closing the scenes it replaces: its incoming scene,
        /// created but not loaded yet, and the load it is nested in (an Editor load a callback
        /// started), if any. The public scene queries read the rest (SceneManagerInternal.Listed):
        /// the scenes loaded when it began, the scene it is closing and the scenes it has closed.
        /// The loaded list itself (what loading, lighting and Find use) is not changed by it.</summary>
        internal sealed class SingleLoadTeardown
        {
            internal SceneData Incoming;
            internal SingleLoadTeardown Outer;
            /// <summary>The scenes loaded when the teardown began, in load order.</summary>
            internal SceneData[] Outgoing;
            /// <summary>The scene whose objects are being destroyed or whose sceneUnloaded runs.</summary>
            internal SceneData Closing;
            /// <summary>The scenes it closed, in that order: released from the registry, but still
            /// valid (not loaded) for the public scene queries until it ends.</summary>
            internal readonly List<SceneData> Closed = new List<SceneData>();
        }

        static SingleLoadTeardown s_Teardown;

        /// <summary>The innermost Single load teardown in effect, or null.</summary>
        internal static SingleLoadTeardown Teardown => s_Teardown;

        /// <summary>
        /// Where objects made without a scene of their own go while a SceneManager Single load
        /// closes the scenes it replaces: the incoming scene, although GetActiveScene still answers
        /// the outgoing one. Roots made in an outgoing object's OnDestroy and in sceneUnloaded go
        /// there before they wake up, are found there during those callbacks and live with it
        /// (measured, Unity 6000.0.71f1: tests/projects/lightprobes Reference
        /// creation-ownership.jsonl). Null at every other time.
        /// </summary>
        internal static SceneData CreationTarget => s_Teardown?.Incoming;

        /// <summary>Starts a Single load's teardown; pass the result to <see cref="EndSingleLoadTeardown"/>
        /// in a finally block.</summary>
        internal static SingleLoadTeardown BeginSingleLoadTeardown(SceneData incoming)
        {
            var outer = s_Teardown;
            s_Teardown = new SingleLoadTeardown
            {
                Incoming = incoming,
                Outer = outer,
                Outgoing = Loaded.FindAll(s => s != incoming).ToArray(),
            };
            return outer;
        }

        /// <summary>Ends the innermost teardown (also when it threw): the scenes it closed are
        /// invalid for the public queries too from now on, before the incoming scene is activated.</summary>
        internal static void EndSingleLoadTeardown(SingleLoadTeardown outer) => s_Teardown = outer;

        /// <summary>The incoming scene of a Single load that is closing its outgoing scenes: not
        /// loaded yet, but its objects can be found and its roots listed.</summary>
        internal static bool IsTeardownIncoming(SceneData scene)
        {
            for (var t = s_Teardown; t != null; t = t.Outer)
                if (t.Incoming == scene) return true;
            return false;
        }

        /// <summary>The scene a Single load is closing: no longer loaded for the public queries
        /// while its objects are destroyed (measured, Unity 6000.0.71f1: tests/projects/lightprobes
        /// Reference creation-ownership.jsonl, the outgoing scene in its objects' OnDisable and
        /// OnDestroy). Its internal state, and with it loading, Find and SetActiveScene, is unchanged.</summary>
        internal static bool IsTeardownClosing(SceneData scene)
        {
            for (var t = s_Teardown; t != null; t = t.Outer)
                if (t.Closing == scene) return true;
            return false;
        }

        /// <summary>
        /// A scene a SceneManager Single load has closed, after its sceneUnloaded: it is forgotten
        /// as before (<see cref="Forget"/>: the registry, loaded list and light probe lookup let it
        /// go, so engine code and explicit-scene creation treat it as gone), but the public scene
        /// queries still answer it as a valid, not loaded, listed scene until the load's teardown
        /// ends (<see cref="PublicScene"/>): a scene a handler made and the same load closes later
        /// still sees it (measured, Unity 6000.0.71f1: tests/projects/lightprobes Reference
        /// creation-ownership.jsonl, sceneUnloaded of Made).
        /// </summary>
        internal static void CloseForSingleLoad(SceneData scene)
        {
            Forget(scene);
            s_Teardown?.Closed.Add(scene);
        }

        /// <summary>The scene the public Scene queries (IsValid, name, path, buildIndex, rootCount,
        /// GetRootGameObjects) answer for a handle: a registered scene, else one a Single load in
        /// progress has closed. Engine code uses <see cref="Get"/>, which does not see the latter.</summary>
        internal static SceneData PublicScene(SceneHandle handle)
        {
            var scene = Get(handle);
            if (scene != null) return scene;
            for (var t = s_Teardown; t != null; t = t.Outer)
                foreach (var closed in t.Closed)
                    if (closed.Handle == handle) return closed;
            return null;
        }

        /// <summary>The scene an object made without a parent or scene of its own goes to: the
        /// incoming scene during a Single load's teardown, else the active scene (an untitled
        /// one before any scene is loaded).</summary>
        internal static SceneData DefaultCreationScene() => CreationTarget ?? EnsureActive();

        internal static bool IsDetached(SceneHandle handle) => s_Detached != null && handle == s_Detached.Handle;

        internal static void AddRoot(GameObject go)
        {
            // An object's own scene stays authoritative; only one without a scene gets the default.
            var scene = Holder(go.m_Scene) ?? DefaultCreationScene();
            go.m_Scene = scene.Handle;
            if (!scene.Roots.Contains(go))
            {
                scene.Roots.Add(go);
                BumpHierarchyRevisionFor(go);
                EditorHooks.Current.MarkHierarchyDirty(go);
            }
        }

        internal static void RemoveRoot(GameObject go)
        {
            var scene = Holder(go.m_Scene);
            if (scene?.Roots.Remove(go) == true)
            {
                BumpHierarchyRevisionFor(go);
                EditorHooks.Current.MarkHierarchyDirty(go);
            }
        }

        internal static void MoveToScene(GameObject go, SceneData scene)
        {
            RemoveRoot(go);
            SetSceneRecursive(go.m_Transform, scene.Handle);
            scene.Roots.Add(go);
            BumpHierarchyRevisionFor(go);
            EditorHooks.Current.MarkHierarchyDirty(go);
        }

        // Measured root ownership combination, tests/projects/hiddenflags on 6000.0.71f1.
        const HideFlags DetachedRootFlags = HideFlags.HideInHierarchy
            | HideFlags.DontSaveInEditor | HideFlags.DontSaveInBuild;

        internal static bool IsDetachedRootFlags(HideFlags flags) => (flags & DetachedRootFlags) == DetachedRootFlags;

        internal static void UpdateRootHideFlags(GameObject go, HideFlags previous, HideFlags current)
        {
            if (go.m_Destroyed || go.m_IsPrefabAsset || go.IsPersistentAsset) return;
            if (IsDetachedRootFlags(current))
            {
                if (Get(go.m_Scene) == null) return;
                MoveToScene(go, Detached);
                Lifecycle.OnSceneOwnershipDetached(go);
            }
            else if (IsDetachedRootFlags(previous)
                && s_Detached != null && go.m_Scene == s_Detached.Handle)
            {
                MoveToScene(go, DefaultCreationScene());
            }
        }

        internal static void SetSceneRecursive(Transform t, SceneHandle handle)
        {
            if (t == null) return;
            PhysicsWorld.MarkSceneMembershipDirty();
            t.m_GameObject.m_Scene = handle;
            RenderWorldNative.RefreshGameObjectSceneCullingMask(t.m_GameObject);
            foreach (var child in t.m_Children) SetSceneRecursive(child, handle);
        }

        /// <summary>Every GameObject of the loaded scenes, depth first in hierarchy order.</summary>
        internal static IEnumerable<GameObject> AllGameObjects(bool includeInactive)
        {
            var scenes = new List<SceneData>(Loaded);
            // The incoming scene of a Single load closing its outgoing scenes is not listed yet,
            // but the objects made there meanwhile are found (measured: CreationTarget).
            for (var t = s_Teardown; t != null; t = t.Outer)
                if (!scenes.Contains(t.Incoming)) scenes.Add(t.Incoming);
            if (s_DontDestroyOnLoad != null) scenes.Add(s_DontDestroyOnLoad);
            if (s_Detached != null) scenes.Add(s_Detached);
            var stack = new Stack<Transform>();
            foreach (var scene in scenes)
            {
                var roots = scene.Roots.ToArray();
                foreach (var root in roots)
                {
                    if (root.m_Destroyed || root.m_Transform == null) continue;
                    stack.Push(root.m_Transform);
                    while (stack.Count > 0)
                    {
                        var t = stack.Pop();
                        var go = t.m_GameObject;
                        if (go.m_Destroyed) continue;
                        if (!includeInactive && (!go.m_IsActive || go.m_AwaitingSceneAwake)) continue;
                        yield return go;
                        for (int i = t.m_Children.Count - 1; i >= 0; i--)
                            stack.Push(t.m_Children[i]);
                    }
                }
            }
        }

        /// <summary>GameObject.Find: a name, or a path of names; a leading '/' anchors it at a root.
        /// Only active objects are found.</summary>
        internal static GameObject FindByPath(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (name.Contains("/"))
            {
                bool rooted = name.StartsWith("/");
                var parts = name.Trim('/').Split('/');
                foreach (var go in AllGameObjects(includeInactive: false))
                {
                    if (rooted && go.m_Transform.m_Parent != null) continue;
                    if (go.m_Name != parts[0]) continue;
                    var found = go.m_Transform.Find(string.Join("/", parts, 1, parts.Length - 1));
                    if (found != null && found.m_GameObject.activeInHierarchy) return found.m_GameObject;
                }
                return null;
            }
            foreach (var go in AllGameObjects(includeInactive: false))
                if (go.m_Name == name) return go;
            return null;
        }
    }
}
