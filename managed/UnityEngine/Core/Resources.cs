using System;
using System.Collections.Generic;
using System.Text.Json;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>Assets of the project's `Resources` folders, by path relative to such a folder and
    /// without extension.</summary>
    public sealed partial class Resources
    {
        static readonly JsonSerializerOptions s_Json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        sealed class Entry
        {
            public string Guid { get; set; }
            public string Path { get; set; }
        }

        /// <summary>Optional offline finder installed by standalone/mobile hosts (e.g. Unbound.IosHost)
        /// so Resources.Load* resolves from a packed table without requiring a desktop native bridge.</summary>
        internal static Func<string, bool, List<(string Guid, string Path)>> PackedFinder;

        /// <summary>Assets whose Resources path is `path` (several when only extensions differ),
        /// or, with `folder`, every asset below it.</summary>
        static List<Entry> Find(string path, bool folder)
        {
            path = (path ?? "").Replace('\\', '/').Trim('/');
            var finder = PackedFinder;
            if (finder != null)
            {
                var found = finder(path, folder);
                if (found == null || found.Count == 0) return new List<Entry>();
                var list = new List<Entry>(found.Count);
                for (int i = 0; i < found.Count; i++)
                    list.Add(new Entry { Guid = found[i].Guid, Path = found[i].Path });
                return list;
            }
            var req = "{\"path\":\"" + JsonEncodedText.Encode(path) + "\",\"folder\":" + (folder ? "true" : "false") + "}";
            var text = Native.Call("resources-find", req);
            var result = new List<Entry>();
            if (!string.IsNullOrEmpty(text))
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in doc.RootElement.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.Object) continue;
                        result.Add(new Entry
                        {
                            Guid = el.TryGetProperty("guid", out var g) && g.ValueKind == JsonValueKind.String ? g.GetString() : null,
                            Path = el.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null,
                        });
                    }
                }
            }
            return result;
        }

        public static Object Load(string path) => Load(path, typeof(Object));

        public static T Load<T>(string path) where T : Object => (T)Load(path, typeof(T));

        public static Object Load(string path, Type systemTypeInstance) =>
            ResourcesAPI.ActiveAPI.Load(path, systemTypeInstance);

        internal static Object LoadInternal(string path, Type systemTypeInstance)
        {
            MainThreadCheck.Check("Load");
            if (systemTypeInstance == null) throw new ArgumentNullException(nameof(systemTypeInstance));
            foreach (var entry in Find(path, folder: false))
            {
                var obj = AssetDatabaseRuntime.LoadMain(entry.Guid, systemTypeInstance);
                if (obj != null) return obj;
                // An object of a missing script: said once and given as null (MissingScripts);
                // the search goes on.
                MissingScripts.Loaded(obj);
                // A sub-asset of the requested type (a sprite of a texture).
                foreach (var sub in AssetDatabaseRuntime.LoadAll(entry.Guid))
                    if (systemTypeInstance.IsInstanceOfType(sub) && !AssetDatabaseRuntime.IsTakePreview(sub) && MissingScripts.Loaded(sub) is { } found)
                        return found;
            }
            return null;
        }

        public static ResourceRequest LoadAsync(string path) => LoadAsync(path, typeof(Object));

        public static ResourceRequest LoadAsync<T>(string path) where T : Object => LoadAsync(path, typeof(T));

        public static ResourceRequest LoadAsync(string path, Type type) =>
            ResourcesAPI.ActiveAPI.LoadAsync(path, type);

        internal static ResourceRequest LoadAsyncInternal(string path, Type type)
        {
            var request = new ResourceRequest { m_Path = path, m_Type = type };
            var asset = LoadInternal(path, type);
            AsyncOperation.BindState(request, new ResourceRequestState { Asset = asset });
            AsyncOperations.CompleteAsAssetLoad(request);
            return request;
        }

        public static Object[] LoadAll(string path, Type systemTypeInstance) =>
            ResourcesAPI.ActiveAPI.LoadAll(path, systemTypeInstance);

        internal static Object[] LoadAllInternal(string path, Type systemTypeInstance)
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            if (systemTypeInstance == null) throw new ArgumentNullException(nameof(systemTypeInstance));
            var entries = Find(path, folder: true);
            ulong prefetchGen = 0;
            bool enteredPrefetch = false;
            if (Application.isPlaying
                && Native.IsReady
                && AssetDatabaseRuntime.PrefetchDepth == 0
                && entries.Count > 0)
            {
                List<string> unloaded = null;
                for (int i = 0; i < entries.Count; i++)
                {
                    var guid = entries[i].Guid;
                    if (!string.IsNullOrEmpty(guid) && !AssetDatabaseRuntime.IsFileLoaded(guid))
                        (unloaded ??= new List<string>(entries.Count)).Add(guid);
                }
                if (unloaded != null && unloaded.Count > 0)
                {
                    prefetchGen = Native.PrefetchAssets(unloaded);
                    AssetDatabaseRuntime.EnterPrefetchScope();
                    enteredPrefetch = true;
                }
            }
            try
            {
                var result = new List<Object>();
                foreach (var entry in entries)
                    foreach (var obj in AssetDatabaseRuntime.LoadAll(entry.Guid))
                        if (systemTypeInstance.IsInstanceOfType(obj) && !(obj is Component) && !AssetDatabaseRuntime.IsTakePreview(obj)) result.Add(obj);
                return result.ToArray();
            }
            finally
            {
                if (enteredPrefetch) AssetDatabaseRuntime.ExitPrefetchScope(prefetchGen);
            }
        }

        internal static string[] GetAllPathsInternal(string path)
        {
            var entries = Find(path, folder: true);
            if (entries.Count == 0) return Array.Empty<string>();
            var paths = new string[entries.Count];
            for (int i = 0; i < entries.Count; i++) paths[i] = entries[i].Path;
            return paths;
        }

        public static Object[] LoadAll(string path) => LoadAll(path, typeof(Object));

        public static T[] LoadAll<T>(string path) where T : Object => ConvertObjects<T>(LoadAll(path, typeof(T)));

        internal static T[] ConvertObjects<T>(Object[] rawObjects) where T : Object
        {
            if (rawObjects == null) return null;
            if (rawObjects is T[] typed) return typed;
            var result = new T[rawObjects.Length];
            for (int i = 0; i < rawObjects.Length; i++) result[i] = (T)rawObjects[i];
            return result;
        }

        public static Object GetBuiltinResource(Type type, string path) => BuiltinResources.Get(type, path);

        public static T GetBuiltinResource<T>(string path) where T : Object => (T)GetBuiltinResource(typeof(T), path);

        /// <summary>
        /// As the Editor (measured, tests/projects/droppedparams unload.*,
        /// tests/projects/materialalias, tests/projects/unloadassetkinds): GameObjects, components,
        /// asset bundles, MonoScripts and settings/manager singletons are refused with an error, as
        /// are objects that are not assets, and null is ignored. An unloaded ScriptableObject
        /// (alone or in a shared asset file) is destroyed and forgotten from its file without
        /// unloading siblings, keeping its stable instance ID so the next load reads a new object
        /// from disk. An unloaded non-ScriptableObject asset (Material alone or in a shared file,
        /// serialized or imported Texture2D, Cubemap, Texture2DArray, Texture3D, Sprite, Font,
        /// Shader, ComputeShader, AnimationClip, AudioClip) reverts to its saved/imported state,
        /// hides from FindObjectsOfTypeAll until reloaded, and on 6000.0.71f1 gives the next load a
        /// new wrapper of the same object with shared values while keeping the old wrapper non-null
        /// and aliased to the same underlying state. An unloaded custom render texture asset stops
        /// updating and frees its GPU data (tests/projects/customrt). Meshes and TextAssets still
        /// revert/free data unmeasured; Compat retains the previous unmeasured fallback behavior for
        /// non-6000.0 release families.
        /// </summary>
        public static void UnloadAsset(Object assetToUnload) =>
            ResourcesAPI.ActiveAPI.UnloadAsset(assetToUnload);

        internal static void UnloadAssetInternal(Object assetToUnload)
        {
            if (assetToUnload == null) return;
            const string notIndividual = "UnloadAsset may only be used on individual assets and can not be used on GameObject's / Components / AssetBundles or GameManagers";
            if (assetToUnload is AssetBundle)
            {
                Debug.LogError(notIndividual);
                return;
            }
            // A GameObject or component that is no asset is refused as any other object that is
            // no asset (tests/projects/apierrors `resources.unload_game_object`).
            if (!assetToUnload.IsPersistentAsset)
            {
                Debug.LogError("UnloadAsset can only be used on assets;");
                return;
            }
            if (assetToUnload is GameObject || assetToUnload is Component
                || (Compat.UnloadAssetKindsMeasured && IsDisallowedUnloadAsset(assetToUnload)))
            {
                Debug.LogError(notIndividual);
                return;
            }
            // A custom render texture asset stops updating (its unload event fires) and frees its
            // GPU data. Runtime ones were refused above, by the Editor's generic non-asset check.
            if (assetToUnload is CustomRenderTexture crt) { crt.UnloadAsset(); return; }
            if (!Unbound.Runtime.AssetDatabaseRuntime.Unload(assetToUnload))
                Unbound.Runtime.Stubs.Ignored("Resources.UnloadAsset(" + assetToUnload.GetType().Name + ")",
                    "does not unload this kind of asset yet (materials, ScriptableObjects, textures, sprites, fonts, shaders, compute shaders, animation clips, audio clips, meshes and text assets are)");
        }

        static bool IsDisallowedUnloadAsset(Object asset) =>
            EditorHooks.Current.IsEditorSettingsOrPersistentSystemAsset(asset)
            || asset is UnityEngine.Rendering.GraphicsSettings
            || asset is UnityEngine.QualitySettings;

        /// <summary>
        /// Unloads the loaded assets the engine does not see in use
        /// (<see cref="AssetDatabaseRuntime.UnloadUnused"/>: references from scene, DontDestroyOnLoad
        /// and run-time objects, the engine's scene settings (skybox, lightmaps, shader globals) and
        /// the statics it can read; not the stack, nor statics of generic classes or of classes with
        /// class initialization, which reading could run early), where it can load them back lazily
        /// at their next use,
        /// as the Scripting API 6000.0 says: imported text assets free their bytes. Materials,
        /// meshes, textures, audio clips and ScriptableObjects are kept, with what scripts changed,
        /// and nothing already unloaded is processed again. In Play mode of the measured release
        /// the operation joins the scene-operation queue and completes at a later preloading pass
        /// (measured: tests/projects/editorcallbacks --queue-budget, the frame after the request
        /// with nothing queued before it); otherwise it is complete when it returns, as before.
        /// EditorUtility.UnloadUnusedAssetsImmediate still only compacts the object registry
        /// (<see cref="UnloadUnusedAssetsInternal"/>).
        /// </summary>
        public static AsyncOperation UnloadUnusedAssets()
        {
            if (Compat.SceneAsyncPreparationMeasured && Application.IsPlayingRuntime)
                return UnityEngine.SceneManagement.SceneManagerInternal.QueueUnloadUnused();
            UnloadUnusedAssetsNow();
            return AsyncOperation.Completed();
        }

        /// <summary>The unused-asset unload itself.</summary>
        internal static void UnloadUnusedAssetsNow()
        {
            UnloadUnusedAssetsInternal();
            AssetDatabaseRuntime.UnloadUnused();
        }

        /// <summary>The forced unload after a Single load (Scripting API 6000.0,
        /// EditorSettings.forceAssetUnloadAndGCOnSceneLoad: it unloads unused assets and collects
        /// the managed heap): Unbound collects the heap, then unloads unused assets as an explicit
        /// UnloadUnusedAssets does (measured: tests/projects/sceneunload, the outgoing scene's and
        /// unreferenced Resources assets are gone the frame after the load).</summary>
        internal static void UnloadAfterSingleLoad()
        {
            long started = Unbound.Runtime.Trace.ScenesOn ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            GC.Collect();
            UnloadUnusedAssetsNow();
            if (Unbound.Runtime.Trace.ScenesOn)
                Unbound.Runtime.Trace.Scenes($"unused assets unloaded after a Single load in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F1} ms");
        }

        internal static void UnloadUnusedAssetsInternal()
        {
            Unbound.Runtime.FrameBuilder.ClearShadowSlotCache();
            ObjectRegistry.Compact();
        }

        public static Object[] FindObjectsOfTypeAll(Type type) =>
            ResourcesAPI.ActiveAPI.FindObjectsOfTypeAll(type);

        internal static Object[] FindObjectsOfTypeAllInternal(Type type) =>
            ObjectErrors.FindTypeIsValid(type) ? ObjectRegistry.TypedArray(type, Loaded(ObjectRegistry.All(type))) : null;

        public static T[] FindObjectsOfTypeAll<T>() where T : Object =>
            ConvertObjects<T>(FindObjectsOfTypeAll(typeof(T)));

        /// <summary>The objects without assets unloaded as unused or via Resources.UnloadAsset
        /// (they are not loaded objects until they are loaded again).</summary>
        static List<Object> Loaded(List<Object> all)
        {
            List<Object> kept = null;
            for (int i = 0; i < all.Count; i++)
            {
                bool unloaded = all[i] is TextAsset { Unloaded: true }
                    || (Compat.UnloadAssetKindsMeasured && all[i].IsAssetUnloaded);
                if (unloaded && kept == null)
                {
                    kept = new List<Object>(all.Count);
                    for (int j = 0; j < i; j++) kept.Add(all[j]);
                }
                else if (!unloaded) kept?.Add(all[i]);
            }
            return kept ?? all;
        }

        public static Object InstanceIDToObject(int instanceID) => AssetDatabaseRuntime.FindOrReloadById(instanceID);

        public static bool InstanceIDIsValid(int instanceId) =>
            ObjectRegistry.FindById(instanceId) != null || AssetDatabaseRuntime.HasPersistentId(instanceId);

        [Obsolete("Use AssetDatabase.LoadAssetAtPath instead (UnityUpgradable) -> * [UnityEditor] UnityEditor.AssetDatabase.LoadAssetAtPath(*)", true)]
        [Unbound.EditorFaithful("Unity returns null too (obsolete as an error)")]
        public static Object LoadAssetAtPath(string assetPath, Type type) => null;
    }

    /// <summary>Extensible entry point behind <see cref="Resources"/> and <see cref="Shader.Find"/>
    /// (matches Unity 6000.0.71f1): setting <see cref="overrideAPI"/> intercepts calls until reset
    /// to <c>null</c>, while base implementations forward to <see cref="ResourcesAPIInternal"/>.</summary>
    public partial class ResourcesAPI
    {
        static readonly ResourcesAPI s_DefaultAPI = new ResourcesAPI();

        internal static ResourcesAPI ActiveAPI => overrideAPI ?? s_DefaultAPI;

        public static ResourcesAPI overrideAPI { get; set; }

        internal static void ResetForDomainReload() => overrideAPI = null;

        protected internal ResourcesAPI() { }

        protected internal virtual Object[] FindObjectsOfTypeAll(Type systemTypeInstance) =>
            ResourcesAPIInternal.FindObjectsOfTypeAll(systemTypeInstance);

        protected internal virtual Shader FindShaderByName(string name) =>
            ResourcesAPIInternal.FindShaderByName(name);

        protected internal virtual Object Load(string path, Type systemTypeInstance) =>
            ResourcesAPIInternal.Load(path, systemTypeInstance);

        protected internal virtual Object[] LoadAll(string path, Type systemTypeInstance) =>
            ResourcesAPIInternal.LoadAll(path, systemTypeInstance);

        protected internal virtual ResourceRequest LoadAsync(string path, Type systemTypeInstance) =>
            ResourcesAPIInternal.LoadAsyncInternal(path, systemTypeInstance);

        protected internal virtual void UnloadAsset(Object assetToUnload) =>
            ResourcesAPIInternal.UnloadAsset(assetToUnload);
    }

    internal static partial class ResourcesAPIInternal
    {
        public static Object[] FindObjectsOfTypeAll(Type type) => Resources.FindObjectsOfTypeAllInternal(type);
        public static Shader FindShaderByName(string name) => Shader.FindInternal(name);
        public static Object Load(string path, Type systemTypeInstance) => Resources.LoadInternal(path, systemTypeInstance);
        public static Object[] LoadAll(string path, Type systemTypeInstance) => Resources.LoadAllInternal(path, systemTypeInstance);
        public static string[] GetAllPaths(string path) => Resources.GetAllPathsInternal(path);
        internal static ResourceRequest LoadAsyncInternal(string path, Type type) => Resources.LoadAsyncInternal(path, type);
        public static void UnloadAsset(Object assetToUnload) => Resources.UnloadAssetInternal(assetToUnload);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = Unbound.Runtime.Coroutines.YieldWrapperPacking)]
    public partial class ResourceRequest : AsyncOperation
    {
        internal string m_Path;
        internal Type m_Type;

        public ResourceRequest() { }

        protected ResourceRequest(IntPtr ptr) : base(ptr) { }

        internal new static partial class BindingsMarshaller
        {
            public static ResourceRequest ConvertToManaged(IntPtr ptr) => new ResourceRequest(ptr);
        }

        public Object asset => GetResult();

        protected virtual Object GetResult()
        {
            // The public result getter remains virtual, including on a zero-constructed request.
            if (Compat.UncreatedObjectWrappersMeasured && m_Path == null) throw new ArgumentNullException("path");
            if (TryGetState<ResourceRequestState>() is { } state) return state.Asset;
            return m_Path != null && m_Type != null ? Resources.Load(m_Path, m_Type) : null;
        }
    }
}

namespace Unbound.Runtime
{
    internal sealed class ResourceRequestState : AsyncOperationState
    {
        internal UnityEngine.Object Asset;
    }

    /// <summary>Operations that finish on the next frame, as Unity's asynchronous loads do at best.</summary>
    internal static class AsyncOperations
    {
        static readonly List<UnityEngine.AsyncOperation> s_Pending = new List<UnityEngine.AsyncOperation>();

        static AsyncOperations()
        {
            PlayerLoopDriver.Register(typeof(UnityEngine.PlayerLoop.EarlyUpdate.UpdatePreloading), Run);
        }

        /// <summary>A Resources or AssetBundle asynchronous load: it waits behind queued scene
        /// operations (<see cref="UnityEngine.SceneManagement.SceneManagerInternal.QueueAssetLoad"/>),
        /// reporting progress 0 there (unmeasured), else finishes on the next frame.</summary>
        internal static void CompleteAsAssetLoad(UnityEngine.AsyncOperation op)
        {
            if (!op.HasOperation) UnityEngine.AsyncOperation.Bind(op);
            if (!UnityEngine.SceneManagement.SceneManagerInternal.QueueAssetLoad(op)) CompleteNextFrame(op);
        }

        internal static void CompleteNextFrame(UnityEngine.AsyncOperation op)
        {
            if (!op.HasOperation) UnityEngine.AsyncOperation.Bind(op);
            op.ProgressInternal = 0.9f;
            s_Pending.Add(op);
        }

        static void Run()
        {
            if (s_Pending.Count == 0) return;
            var batch = s_Pending.ToArray();
            s_Pending.Clear();
            foreach (var op in batch) op.Complete();
        }
    }

    /// <summary>
    /// Unity's built-in resources by the path each object of the install's resource files is
    /// registered under: Resources.GetBuiltinResource looks in `unity default resources`,
    /// AssetDatabase.GetBuiltinExtraResource in `unity_builtin_extra` (the release profile's
    /// tables, filled by the host). As the Unity 6000.0.71f1 Editor (tests/projects/builtinresources):
    /// a path matches case-sensitively, and only together with the object's own class (the
    /// requested type's engine class: a base class such as Object finds nothing, a script class
    /// finds its MonoBehaviour object when that object is an instance of it); a path that is not
    /// registered with that class logs an assertion and an error and answers null; a null or empty
    /// path throws; a path the release removed (the profile's `removed`: "Arial.ttf", replaced by
    /// "LegacyRuntime.ttf") is looked up as its replacement and then throws. Every call answers the
    /// same object.
    /// </summary>
    internal static class BuiltinResources
    {
        /// <summary>(path, class id) → file id in `unity default resources`.</summary>
        internal static readonly Dictionary<(string, int), long> DefaultPaths = new Dictionary<(string, int), long>();
        /// <summary>(path, class id) → file id in `unity_builtin_extra`.</summary>
        internal static readonly Dictionary<(string, int), long> ExtraPaths = new Dictionary<(string, int), long>();

        /// <summary>Paths the release no longer registers → the path looked up instead and the
        /// message the lookup then throws (the release profile's `removed`: `Arial.ttf` in 6000.0).</summary>
        internal static readonly Dictionary<string, (string Replacement, string Message)> RemovedPaths =
            new Dictionary<string, (string, string)>();

        internal static UnityEngine.Object Get(Type type, string path) => Lookup(type, path, extra: false);

        internal static UnityEngine.Object GetExtra(Type type, string path) => Lookup(type, path, extra: true);

        static UnityEngine.Object Lookup(Type type, string path, bool extra)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("Invalid path");
            if (!RemovedPaths.TryGetValue(path, out var removed)) return Find(type, path, extra);
            // The replacement is searched (with its messages) before the call throws.
            Find(type, removed.Replacement, extra);
            throw new ArgumentException(removed.Message);
        }

        static UnityEngine.Object Find(Type type, string path, bool extra)
        {
            var paths = extra ? ExtraPaths : DefaultPaths;
            int classId = type == null ? -1 : EngineTypes.EngineClassIdOf(type);
            if (!paths.TryGetValue((path, classId), out var fileId))
            {
                UnityEngine.Debug.LogAssertion($"Failed to find {path}");
                UnityEngine.Debug.LogError($"The resource {path} could not be loaded from the resource file!");
                return null;
            }
            var found = BuiltinShaders.Resolve(extra ? BuiltinShaders.ExtraGuid : BuiltinShaders.DefaultGuid, fileId);
            if (found == null)
            {
                UnityEngine.Debug.LogError($"The resource {path} could not be loaded from the resource file!");
                return null;
            }
            // A script class's MonoBehaviour object answers only a type it is an instance of.
            return type.IsInstanceOfType(found) ? found : null;
        }
    }
}
