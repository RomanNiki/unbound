using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Loader;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>Descriptor of a native serialized field returned by <see cref="IEditorHooks.GetNativeFields"/>.</summary>
    internal readonly struct NativeFieldDesc
    {
        internal readonly string Name;
        internal readonly Type Type;
        internal readonly Shape Shape;
        internal readonly Type ElementType;
        internal readonly bool ReadOnly;
        internal readonly Func<Object, object> Get;
        internal readonly Action<Object, object> Set;

        internal NativeFieldDesc(string name, Type type, Shape shape, Type elementType, bool readOnly, Func<Object, object> get, Action<Object, object> set)
        {
            Name = name;
            Type = type;
            Shape = shape;
            ElementType = elementType;
            ReadOnly = readOnly;
            Get = get;
            Set = set;
        }
    }

    /// <summary>
    /// Unidirectional hook interface decoupling <c>UnityEngine.CoreModule</c> from
    /// <c>UnityEditor.CoreModule</c>. Standalone / mobile builds run against
    /// <see cref="StandaloneEditorHooks.Instance"/> (zero-overhead no-op defaults); desktop/Editor
    /// hosts register the full Editor implementation via <see cref="EditorHooks.Register"/>.
    /// </summary>
    internal interface IEditorHooks
    {
        // --- Assembly & lifecycle identity ---
        Assembly EditorAssembly { get; }
        bool VirtualPlayerSynchronizesPlayMode { get; }
        void ActivateRequestedVirtualPlayers();
        void BeginPlayModeBuildSceneList(string[] initialScenes);
        void OpenPreparedSceneSetup(object setup, bool playModeEntry, SceneData firstPrepared);
        void SettleProjectImports();

        // --- Dirty tracking, hierarchy & Undo ---
        void MarkObjectDirty(Object obj);
        void MarkObjectDirtyDirect(Object obj);
        void SetDirty(Object obj);
        void ClearDirty(Object obj);
        bool IsDirty(Object obj);
        void ForgetDestroyed(int instanceId);
        void MarkHierarchyDirty(GameObject go);
        void EnsureUniqueNameForSibling(GameObject go);
        void RegisterCreatedObjectUndo(Object obj, string name);
        void FlushUndoDirtiness();
        void ClearEditorDomainCaches();
        bool PlayModeRamCacheEnabled { get; set; }
        void SeedPlayModeRamCache(string scenePathOrFile, List<YDocument> documents);

        // --- EditorApplication / state / logging / install ---
        bool IsPaused { get; set; }
        bool TakeStep();
        bool IsPlayingOrWillChangePlaymode { get; }
        bool IsHumanControllingUs { get; }
        double EditorTimeSinceStartup { get; }
        string ApplicationContentsPath { get; }
        string UnityInstallDataPath { get; }
        void RecordLogEntry(LogType type, string message, string stackTrace, Object context);
        void RunEditorCallbacksNow();
        void EnsureEditorApplicationRegistered();
        void RaisePlayModeStateChanged(int state);
        void RaiseEditorQuitting();
        bool IsSelectionContains(Object obj);
        bool IsCloudProjectBound { get; }
        bool IsEditorAnalyticsBuildTargetMeasured(int buildTarget);

        // --- EditorSession / PlayMode / EditMode lifecycle ---
        bool RunsBehaviour(MonoBehaviour mb);
        bool PlaysStartSceneAsOpened { get; }
        bool IsEnteringPlayMode { get; }
        void NoteSingleSceneOpened();
        object CaptureEditModeSnapshot(SceneData scene);
        void CaptureScenePrefabBaselines(SceneData scene);
        void BeginEditModeFrame();
        void QueuePlayerLoopUpdate();
        void RunQueuedEditModeUpdate();
        void ApplySessionRequest();
        void PlayOpenScenes(bool reloaded);
        bool TakeDirectPlayReload(out object directReload, out SceneData directFirstScene);
        void BeginLeavingPlayMode();
        void EndLeavingPlayMode();
        void DestroyPlayModeObjects(bool destroyDetached);
        void OnBeforeEditModeBoot();
        void OnBeforePlayModeBoot(SceneData initialScene);
        void MarkActiveEditorTrackersDirtyForPlayMode();
        void OnAfterFirstFrame();
        void OnQuitSaveAssets(Action saveAction);
        void SaveDirtyAssetsOnQuit();
        void SaveSettingsAssetsOnQuit();

        // --- EditModeView ---
        int EditModeViewShadingMode { get; }
        bool EditModeViewSceneLighting { get; }
        bool EditModeViewShowFog { get; }
        bool EditModeViewShowFlares { get; }
        bool EditModeViewShowParticles { get; }
        bool EditModeViewShowAnimatedMaterials { get; }
        bool EditModeViewShowPostProcessing { get; }
        int EditModeViewGameViewDisplay { get; }
        int EditModeViewGameViewportWidth { get; }
        int EditModeViewGameViewportHeight { get; }
        bool EditModeViewRenderSceneInPlayMode { get; }
        bool EditModeViewNativeOverlayOwnsShortcuts { get; }
        bool IsRenderingEditorCamera(Camera camera);
        ulong ModifySceneCullingMask(ulong sceneCullingMask, GameObject go);
        bool IsHiddenInSceneView(GameObject go);
        bool IsPrefabStageInContextGreyedOut(out ulong contextMask, out ulong stageMask);
        bool UsePrefabStageIsolationLighting { get; }
        void DrawEditModeOverlay(Camera camera);
        void RenderEditModeSceneViewOnly();
        void RenderEditModeFrame();
        unsafe bool IsPlayToggleShortcut(FrameInput* input);
        void TogglePlayModeShortcut();
        unsafe void ProcessEditModeInput(FrameInput* input);
        unsafe void ProcessPlayModeSceneInput(FrameInput* input);
        void ResetPlayModeSceneInput();

        // --- AssetDatabase / Importers / Postprocessing ---
        bool IsScriptedImporting { get; }
        bool IsAnyAssetImporting { get; }
        bool CreatedThisSession(Object obj);
        bool IsNativeAsset(Object obj);
        string AssetPathToGUID(string path);
        string GUIDToAssetPath(string guid);
        string GetAssetPath(Object obj);
        bool TryGetGUIDAndLocalFileIdentifier(Object obj, out string guid, out long fileId);
        bool AssetDatabaseHasListing { get; }
        bool AssetDatabaseLists(string guid);
        string ImporterOf(string path);
        Object LoadAssetAtPath(string path, Type type);
        bool DeleteAsset(string path);
        bool IsValidFolder(string path);
        string CreateFolder(string parent, string name);
        string WriteBakedFile(string path, byte[] bytes, long? mainFileId = null);
        bool IsAssetEditable(string path);
        void SaveDirtyAsset(Object asset, bool unchangedStays = false, bool muted = false);
        void ConfigureLightmapTextureImporter(string path, int kind, int compression);
        void ConfigureReflectionProbeCubemapImporter(string path);
        bool TryGetTextureStreamingMipMaps(string path, out bool streamingMipmaps, out int streamingMipmapsPriority);
        long? GetTextureImporterMainFileId(string path);
        void EnsureAssetPreprocessed(string path, string kind, string guid);
        void ForgetAssetPreprocessed(string path);
        void EndAssetPostprocessSession(string path);
        void PostprocessAudio(string path, AudioClip clip);
        void PostprocessCubemap(string path, Cubemap cube);
        void PostprocessTexture2DArray(string path, Texture2DArray array);
        void PostprocessTexture3D(string path, Texture3D volume);
        void PostprocessTexture(string path, Texture2D texture, Sprite[] sprites);
        bool HasHierarchyPostprocessors(bool isModel);
        void RunHierarchyPostprocessors(LoadedFile file, bool isModel);
        bool ImportsScriptedAsset(string importer, long importerFileId, string path, bool importerOverride);
        bool IsRecordingScriptedArtifacts { get; }
        void RecordObservedScriptedAsset(string guid);
        void InvalidateCachesForReimport(string guid, bool invalidateArtifactCache);
        LoadedFile ImportVisualEffect(AssetDatabaseRuntime.AssetInfo info, Action<LoadedFile> publish);
        Object CreateDefaultAsset(string name, HideFlags flags);
        Object CreateSceneAsset(string name, HideFlags flags);
        Object CreatePackageManifest(string file, string name, long size);
        Object CreateMonoScript(string file, string name, long size, string guid, long fileId);
        Object CreateMonoScriptFromBytes(byte[] bytes, string name, string guid, long fileId);
        Object CreateMonoScriptForPluginClass(Type type, string guid, long fileId);
        bool IsMonoScript(Object obj);
        bool MonoScriptHoldsDomainType(Object obj, AssemblyLoadContext ctx);
        Type GetMonoScriptClass(Object obj);
        Object GetMonoScriptFromType(Type type);
        bool TryGetMonoScriptRef(Object obj, out string guid, out long fileId);
        bool IsDefaultAsset(Object obj);
        bool IsPackageManifest(Object obj);
        bool IsEditorSettingsOrPersistentSystemAsset(Object obj);
        void RunAssetLoadCallbacks(IEnumerable<Object> objects, Action action);
        void SyncPrefabContents(GameObject freshRoot, GameObject oldRoot, Dictionary<Object, Object> map);
        bool IsPartOfPrefabInstance(Object obj);

        // --- Scenes / Settings / BuildTarget / Lightmapping ---
        string NormalizeSceneProjectRelative(string path);
        string GetPhysicalPath(string path);
        YText FlowValue(string flow);
        int EditorBuildSettingsListedCount { get; }
        string EditorBuildSettingsListedPath(int index);
        int EditorBuildSettingsEnabledIndexOf(string scenePath);
        void NotifyEditorSceneClosed(Scene scene);
        void DirtyEditorScene(Scene scene);
        void ProcessLoadedPlayModeScene(Scene scene);
        bool ForceAssetUnloadAndGCOnSceneLoad { get; }
        bool ShadowmaskStitching { get; }
        bool IsPlayModeAtlasPackingActive { get; }
        int ActiveBuildTarget { get; }
        int ActiveBuildTargetGroup { get; }
        bool IsStaticBatchingEnabled(int buildTarget);
        bool LegacyClampBlendShapeWeightsFast { get; }
        int[] GetProjectSettingsGraphicsApis(string target);
        int GetProjectSettingsInt(string key, int fallback);
        YText ReadSettingsAssetBody(string name);
        YText ReadSettingsAssetAtPath(string path);
        void EditSettingsAsset(string name, Action<YText> edit);
        UnityEngine.VFX.VisualEffectAsset FindProjectVisualEffectAsset(string path);
        Object GetSettingsAssetSingleton(string name);
        void RecordPlayTagManagerEdit();
        void RaiseTagManagerRenderingLayersChanged();
        bool HasPackage(string packageName);
        Object GetLightingDataAsset(ObjectRef reference);
        LightingSettings GetDefaultLightingSettings();
        void RaiseBakeStarted();
        void RaiseBakeCompleted();
        void RaiseBakeCancelled();
        void RaiseLightingDataUpdated();
        bool HasCustomAdditionalBakeDelegate { get; }
        void RunAdditionalBake(ref float progress, ref bool done);
        string[] UnsupportedAssetPostprocessorMessages { get; }
        Type AssetPostprocessorType { get; }

        // --- Material validation & model import ---
        void ApplyModelMaterialImport(Material mat, YNode import, IReferenceResolver resolver);
        IDisposable DeferModelMaterialImport(string path);
        void UsePipelineDefaultModelMaterial(LoadedFile file);
        bool MaterialUsesBuiltinEditor(Shader shader);
        void ValidateMaterial(Material mat, bool editorsOfTheEditor = true);
        void ValidateLoadedMaterials(LoadedFile file);
        void ValidateSingleMaterial(Object saved);
        void ValidateDrawnMaterialsBeforePlay(SceneData initialScene);

        // --- IMGUI / UIElements / Animation / Terrain / Text / Json ---
        bool IsProSkin { get; }
        float SingleLineHeight { get; }
        Vector2 EditorIconSize { get; }
        GUISkin GetEditorSkin(int mode);
        void ResetCurrentViewWidth();
        void CompletePendingPrefixLabel(int id);
        bool TryDrawInspectorToggle(string styleName, Rect position, bool isHover, bool isActive, bool on, bool focus, float enabledAlpha);
        Texture2D LoadEditorIcon(string name);
        UnityEngine.TextCore.Text.TextSettings DefaultEditorTextSettings { get; }
        string NicifyVariableName(string name);
        Type UxmlAttributeConverterGenericDefinition { get; }
        object InvokeUxmlAttributeConverterFromString(object converterInstance, string value, CreationContext cc);
        bool IsEditorUxmlExcludedAttribute(Type elementType, string attrName, out string altName);
        IEnumerable<NativeFieldDesc> GetNativeFields(Object obj);
        void ClipAwake(AnimationClip clip);
        bool? OffersEngineFloat(Type componentType, string attribute);
        RuntimeAnimatorController CreateAnimatorControllerClone(RuntimeAnimatorController source);
        void OnAnimatorControllerEdited(Object controller);
        TerrainData.TreePrototypeBoundsSnapshot[] SnapshotTerrainPrototypeBounds(TreePrototype[] prototypes);
        void SetAtlasTextureIsReadable(Texture2D texture, bool isReadable);
        void ReadSpriteAtlasEditorSettings(UnityEngine.U2D.SpriteAtlas atlas, YNode data, bool fromImporter);
        void ImportSpriteAtlasEditorSettings(UnityEngine.U2D.SpriteAtlas atlas, string guid);
        bool ClampSpriteAtlasVariantScale(UnityEngine.U2D.SpriteAtlas atlas);
        bool GetSpriteAtlasIncludeInBuild(UnityEngine.U2D.SpriteAtlas atlas);
        float GetSpriteAtlasVariantScale(UnityEngine.U2D.SpriteAtlas atlas);
        bool IsGeneratedTextureKey(string key);
        void ReleaseGeneratedTexture(string key);

        // --- EditorGuiStream recording ---
        void RecordGuiLabel(GUIContent label, GUIContent content, GUIStyle style);
        void RecordGuiPositionedLabel(Rect position, GUIContent content, GUIStyle style);
        void RecordGuiBox(Rect position, GUIContent content, GUIStyle style);
        bool RecordGuiButton(GUIContent content);
        bool RecordGuiPositionedButton(Rect position, GUIContent content);
        bool RecordGuiToggle(GUIContent content, bool value);
        bool RecordGuiPositionedToggle(Rect position, GUIContent content, bool value);
        int RecordGuiToolbar(int selected, GUIContent[] contents);
        string RecordGuiText(GUIContent label, string text, bool multiline);
        float RecordGuiSlider(GUIContent label, float value, float start, float end);
        void RecordGuiDrawTexture(Rect position, Texture image, Rect uvRect, Color tint, byte channelMask, float mipLevel);
        void RecordGuiRectFill(Rect position, Color fill, Color outline, float thickness, string text);
        void RecordGuiLines(float[] xyPoints, Color color, float thickness, bool isStrip);
        void RecordGuiBeginClip(Rect rect);
        void RecordGuiEndClip();
        void RecordGuiBeginScrollView();
        void RecordGuiEndScrollView();
        void RecordGuiSpace(float pixels);
        void RecordGuiBeginVertical(GUIStyle style);
        void RecordGuiEndVertical();
        void RecordGuiBeginHorizontal(GUIStyle style);
        void RecordGuiEndHorizontal();
        Object LoadEditorFontAsset(string pathName);
    }

    /// <summary>Global registry for <see cref="IEditorHooks"/> plus hot-path zero-virtual-call flags.</summary>
    internal static class EditorHooks
    {
        static IEditorHooks s_Current = StandaloneEditorHooks.Instance;

        internal static IEditorHooks Current => s_Current;
        internal static bool IsEditorLoaded => !ReferenceEquals(s_Current, StandaloneEditorHooks.Instance);

        /// <summary>True for <c>UnityEngine.CoreModule</c> or (when loaded) <c>UnityEditor.CoreModule</c>.</summary>
        internal static bool IsEngineOrEditorAssembly(Assembly asm) =>
            asm != null && (asm == typeof(Object).Assembly || asm == s_Current.EditorAssembly);

        /// <summary>Looks up a type by full name in <c>UnityEngine.CoreModule</c>, then <c>UnityEditor.CoreModule</c> if loaded.</summary>
        internal static Type FindEngineOrEditorType(string fullName) =>
            typeof(Object).Assembly.GetType(fullName, throwOnError: false)
            ?? s_Current.EditorAssembly?.GetType(fullName, throwOnError: false);

        /// <summary>Depth counter incremented while suppressing setter dirty notifications (hot-path zero-alloc check).</summary>
        [ThreadStatic] internal static int SuppressSetterDirtyDepth;

        internal static IDisposable BeginSuppressSetterDirty() => new SuppressScope();

        sealed class SuppressScope : IDisposable
        {
            bool m_Disposed;
            internal SuppressScope() => SuppressSetterDirtyDepth++;
            public void Dispose()
            {
                if (m_Disposed) return;
                m_Disposed = true;
                SuppressSetterDirtyDepth--;
            }
        }

        internal static void Register(IEditorHooks hooks)
        {
            s_Current = hooks ?? StandaloneEditorHooks.Instance;
        }

        internal static void ResetToStandalone()
        {
            s_Current = StandaloneEditorHooks.Instance;
            EditorGuiStream.IsRecording = false;
            EditorGuiStream.IsLayoutStreamActive = false;
        }
    }

    /// <summary>Safe no-op implementation used on mobile/standalone players when <c>UnityEditor</c> is not loaded.</summary>
    internal sealed class StandaloneEditorHooks : IEditorHooks
    {
        internal static readonly StandaloneEditorHooks Instance = new StandaloneEditorHooks();

        StandaloneEditorHooks() { }

        public Assembly EditorAssembly => null;
        public bool VirtualPlayerSynchronizesPlayMode => false;
        public void ActivateRequestedVirtualPlayers() { }
        public void BeginPlayModeBuildSceneList(string[] initialScenes) { }
        public void OpenPreparedSceneSetup(object setup, bool playModeEntry, SceneData firstPrepared) { }
        public void SettleProjectImports() { }

        public void MarkObjectDirty(Object obj) { }
        public void MarkObjectDirtyDirect(Object obj) { }
        public void SetDirty(Object obj) { }
        public void ClearDirty(Object obj) { }
        public bool IsDirty(Object obj) => false;
        public void ForgetDestroyed(int instanceId) { }
        public void MarkHierarchyDirty(GameObject go) { }
        public void EnsureUniqueNameForSibling(GameObject go) { }
        public void RegisterCreatedObjectUndo(Object obj, string name) { }
        public void FlushUndoDirtiness() { }
        public void ClearEditorDomainCaches() { }
        public bool PlayModeRamCacheEnabled { get; set; }
        public void SeedPlayModeRamCache(string scenePathOrFile, List<YDocument> documents) { }

        public bool IsPaused { get; set; }
        public bool TakeStep() => false;
        public bool IsPlayingOrWillChangePlaymode => EditorSession.IsPlaying;
        public bool IsHumanControllingUs => false;
        public double EditorTimeSinceStartup => Time.realtimeSinceStartupAsDouble;
        public string ApplicationContentsPath => "";
        public string UnityInstallDataPath => "";
        public void RecordLogEntry(LogType type, string message, string stackTrace, Object context) { }
        public void RunEditorCallbacksNow() { }
        public void EnsureEditorApplicationRegistered() { }
        public void RaisePlayModeStateChanged(int state) { }
        public void RaiseEditorQuitting() { }
        public bool IsSelectionContains(Object obj) => false;
        public bool IsCloudProjectBound => false;
        public bool IsEditorAnalyticsBuildTargetMeasured(int buildTarget) => false;

        public bool RunsBehaviour(MonoBehaviour mb) => true;
        public bool PlaysStartSceneAsOpened => false;
        public bool IsEnteringPlayMode => false;
        public void NoteSingleSceneOpened() { }
        public object CaptureEditModeSnapshot(SceneData scene) => null;
        public void CaptureScenePrefabBaselines(SceneData scene) { }
        public void BeginEditModeFrame() { }
        public void QueuePlayerLoopUpdate() { }
        public void RunQueuedEditModeUpdate() { }
        public void ApplySessionRequest() { }
        public void PlayOpenScenes(bool reloaded) { }
        public bool TakeDirectPlayReload(out object directReload, out SceneData directFirstScene)
        {
            directReload = null;
            directFirstScene = null;
            return false;
        }
        public void BeginLeavingPlayMode() { }
        public void EndLeavingPlayMode() { }
        public void DestroyPlayModeObjects(bool destroyDetached) { }
        public void OnBeforeEditModeBoot() { }
        public void OnBeforePlayModeBoot(SceneData initialScene) { }
        public void MarkActiveEditorTrackersDirtyForPlayMode() { }
        public void OnAfterFirstFrame() { }
        public void OnQuitSaveAssets(Action saveAction) => saveAction?.Invoke();
        public void SaveDirtyAssetsOnQuit() { }
        public void SaveSettingsAssetsOnQuit() { }

        public int EditModeViewShadingMode => 0;
        public bool EditModeViewSceneLighting => true;
        public bool EditModeViewShowFog => true;
        public bool EditModeViewShowFlares => true;
        public bool EditModeViewShowParticles => true;
        public bool EditModeViewShowAnimatedMaterials => true;
        public bool EditModeViewShowPostProcessing => true;
        public int EditModeViewGameViewDisplay => 0;
        public int EditModeViewGameViewportWidth => 0;
        public int EditModeViewGameViewportHeight => 0;
        public bool EditModeViewRenderSceneInPlayMode => false;
        public bool EditModeViewNativeOverlayOwnsShortcuts => false;
        public bool IsRenderingEditorCamera(Camera camera) => false;
        public ulong ModifySceneCullingMask(ulong sceneCullingMask, GameObject go) => sceneCullingMask;
        public bool IsHiddenInSceneView(GameObject go) => false;
        public bool IsPrefabStageInContextGreyedOut(out ulong contextMask, out ulong stageMask) { contextMask = 0UL; stageMask = 0UL; return false; }
        public bool UsePrefabStageIsolationLighting => false;
        public void DrawEditModeOverlay(Camera camera) { }
        public void RenderEditModeSceneViewOnly() { }
        public void RenderEditModeFrame() { }
        public unsafe bool IsPlayToggleShortcut(FrameInput* input) => false;
        public void TogglePlayModeShortcut() { }
        public unsafe void ProcessEditModeInput(FrameInput* input) { }
        public unsafe void ProcessPlayModeSceneInput(FrameInput* input) { }
        public void ResetPlayModeSceneInput() { }

        public bool IsScriptedImporting => false;
        public bool IsAnyAssetImporting => false;
        public bool CreatedThisSession(Object obj) => false;
        public bool IsNativeAsset(Object obj) => false;
        public string AssetPathToGUID(string path) => "";
        public string GUIDToAssetPath(string guid) => "";
        public string GetAssetPath(Object obj) => "";
        public bool TryGetGUIDAndLocalFileIdentifier(Object obj, out string guid, out long fileId)
        {
            guid = "";
            fileId = 0;
            return false;
        }
        public bool AssetDatabaseHasListing => false;
        public bool AssetDatabaseLists(string guid) => false;
        public string ImporterOf(string path) => "";
        public Object LoadAssetAtPath(string path, Type type) => null;
        public bool DeleteAsset(string path) => false;
        public bool IsValidFolder(string path) => false;
        public string CreateFolder(string parent, string name) => "";
        public string WriteBakedFile(string path, byte[] bytes, long? mainFileId = null) => "";
        public bool IsAssetEditable(string path) => false;
        public void SaveDirtyAsset(Object asset, bool unchangedStays = false, bool muted = false) { }
        public void ConfigureLightmapTextureImporter(string path, int kind, int compression) { }
        public void ConfigureReflectionProbeCubemapImporter(string path) { }
        public bool TryGetTextureStreamingMipMaps(string path, out bool streamingMipmaps, out int streamingMipmapsPriority)
        {
            streamingMipmaps = false;
            streamingMipmapsPriority = 0;
            return false;
        }
        public long? GetTextureImporterMainFileId(string path) => null;
        public void EnsureAssetPreprocessed(string path, string kind, string guid) { }
        public void ForgetAssetPreprocessed(string path) { }
        public void EndAssetPostprocessSession(string path) { }
        public void PostprocessAudio(string path, AudioClip clip) { }
        public void PostprocessCubemap(string path, Cubemap cube) { }
        public void PostprocessTexture2DArray(string path, Texture2DArray array) { }
        public void PostprocessTexture3D(string path, Texture3D volume) { }
        public void PostprocessTexture(string path, Texture2D texture, Sprite[] sprites) { }
        public bool HasHierarchyPostprocessors(bool isModel) => false;
        public void RunHierarchyPostprocessors(LoadedFile file, bool isModel) { }
        public bool ImportsScriptedAsset(string importer, long importerFileId, string path, bool importerOverride) => false;
        public bool IsRecordingScriptedArtifacts => false;
        public void RecordObservedScriptedAsset(string guid) { }
        public void InvalidateCachesForReimport(string guid, bool invalidateArtifactCache) { }
        public LoadedFile ImportVisualEffect(AssetDatabaseRuntime.AssetInfo info, Action<LoadedFile> publish) => null;
        public Object CreateDefaultAsset(string name, HideFlags flags) => null;
        public Object CreateSceneAsset(string name, HideFlags flags) => null;
        public Object CreatePackageManifest(string file, string name, long size) => new TextAsset(file, name, size);
        public Object CreateMonoScript(string file, string name, long size, string guid, long fileId) => new TextAsset(file, name, size);
        public Object CreateMonoScriptFromBytes(byte[] bytes, string name, string guid, long fileId) => new TextAsset(bytes, name);
        public Object CreateMonoScriptForPluginClass(Type type, string guid, long fileId) => null;
        public bool IsMonoScript(Object obj) => false;
        public bool MonoScriptHoldsDomainType(Object obj, AssemblyLoadContext ctx) => false;
        public Type GetMonoScriptClass(Object obj) => null;
        public Object GetMonoScriptFromType(Type type) => null;
        public bool TryGetMonoScriptRef(Object obj, out string guid, out long fileId) { guid = null; fileId = 0; return false; }
        public bool IsDefaultAsset(Object obj) => false;
        public bool IsPackageManifest(Object obj) => false;
        public bool IsEditorSettingsOrPersistentSystemAsset(Object obj) => false;
        public void RunAssetLoadCallbacks(IEnumerable<Object> objects, Action action) => action?.Invoke();
        public void SyncPrefabContents(GameObject freshRoot, GameObject oldRoot, Dictionary<Object, Object> map) { }
        public bool IsPartOfPrefabInstance(Object obj) => false;

        public string NormalizeSceneProjectRelative(string path) => path ?? "";
        public string GetPhysicalPath(string path) => path ?? "";
        public YText FlowValue(string flow) => YText.Scalar(flow ?? "");
        public int EditorBuildSettingsListedCount => ProjectInfo.BuildScenes.Count;
        public string EditorBuildSettingsListedPath(int index) =>
            index >= 0 && index < ProjectInfo.BuildScenes.Count ? ProjectInfo.BuildScenes[index].Path : "";
        public int EditorBuildSettingsEnabledIndexOf(string scenePath) => -1;
        public void NotifyEditorSceneClosed(Scene scene) { }
        public void DirtyEditorScene(Scene scene) { }
        public void ProcessLoadedPlayModeScene(Scene scene) { }
        public bool ForceAssetUnloadAndGCOnSceneLoad => false;
        public bool ShadowmaskStitching => false;
        public bool IsPlayModeAtlasPackingActive => false;
        public int ActiveBuildTarget => 0;
        public int ActiveBuildTargetGroup => 0;
        public bool IsStaticBatchingEnabled(int buildTarget) => true;
        public bool LegacyClampBlendShapeWeightsFast => false;
        public int[] GetProjectSettingsGraphicsApis(string target) => null;
        public int GetProjectSettingsInt(string key, int fallback) => fallback;
        public YText ReadSettingsAssetBody(string name) => null;
        public YText ReadSettingsAssetAtPath(string path) => null;
        public void EditSettingsAsset(string name, Action<YText> edit) { }
        public UnityEngine.VFX.VisualEffectAsset FindProjectVisualEffectAsset(string path) => null;
        public Object GetSettingsAssetSingleton(string name) => null;
        public void RecordPlayTagManagerEdit() { }
        public void RaiseTagManagerRenderingLayersChanged() { }
        public bool HasPackage(string packageName) => false;
        public Object GetLightingDataAsset(ObjectRef reference) => null;
        public LightingSettings GetDefaultLightingSettings() => null;
        public void RaiseBakeStarted() { }
        public void RaiseBakeCompleted() { }
        public void RaiseBakeCancelled() { }
        public void RaiseLightingDataUpdated() { }
        public bool HasCustomAdditionalBakeDelegate => false;
        public void RunAdditionalBake(ref float progress, ref bool done) { done = true; }
        public string[] UnsupportedAssetPostprocessorMessages => Array.Empty<string>();
        public Type AssetPostprocessorType => null;

        public void ApplyModelMaterialImport(Material mat, YNode import, IReferenceResolver resolver) =>
            ModelMaterialImportRuntime.Apply(mat, import, resolver);
        public IDisposable DeferModelMaterialImport(string path) => null;
        public void UsePipelineDefaultModelMaterial(LoadedFile file) =>
            ModelMaterialImportRuntime.UsePipelineDefault(file);
        public bool MaterialUsesBuiltinEditor(Shader shader) => false;
        public void ValidateMaterial(Material mat, bool editorsOfTheEditor = true) { }
        public void ValidateLoadedMaterials(LoadedFile file) { }
        public void ValidateSingleMaterial(Object saved) { }
        public void ValidateDrawnMaterialsBeforePlay(SceneData initialScene) { }

        public bool IsProSkin => false;
        public float SingleLineHeight => 18f;
        public Vector2 EditorIconSize => Vector2.zero;
        public GUISkin GetEditorSkin(int mode) => BuiltinGuiSkin.Skin;
        public void ResetCurrentViewWidth() { }
        public void CompletePendingPrefixLabel(int id) { }
        public bool TryDrawInspectorToggle(string styleName, Rect position, bool isHover, bool isActive, bool on, bool focus, float enabledAlpha) => false;
        public Texture2D LoadEditorIcon(string name) => null;
        public UnityEngine.TextCore.Text.TextSettings DefaultEditorTextSettings => null;
        public string NicifyVariableName(string name) => name ?? "";
        public Type UxmlAttributeConverterGenericDefinition => null;
        public object InvokeUxmlAttributeConverterFromString(object converterInstance, string value, CreationContext cc) => null;
        public bool IsEditorUxmlExcludedAttribute(Type elementType, string attrName, out string altName)
        {
            altName = null;
            return false;
        }
        public IEnumerable<NativeFieldDesc> GetNativeFields(Object obj) => Array.Empty<NativeFieldDesc>();
        public void ClipAwake(AnimationClip clip) { }
        public bool? OffersEngineFloat(Type componentType, string attribute) => null;
        public RuntimeAnimatorController CreateAnimatorControllerClone(RuntimeAnimatorController source) => null;
        public void OnAnimatorControllerEdited(Object controller) { }
        public TerrainData.TreePrototypeBoundsSnapshot[] SnapshotTerrainPrototypeBounds(TreePrototype[] prototypes) => Array.Empty<TerrainData.TreePrototypeBoundsSnapshot>();
        public void SetAtlasTextureIsReadable(Texture2D texture, bool isReadable) { }
        public void ReadSpriteAtlasEditorSettings(UnityEngine.U2D.SpriteAtlas atlas, YNode data, bool fromImporter) { }
        public void ImportSpriteAtlasEditorSettings(UnityEngine.U2D.SpriteAtlas atlas, string guid) { }
        public bool ClampSpriteAtlasVariantScale(UnityEngine.U2D.SpriteAtlas atlas) => false;
        public bool GetSpriteAtlasIncludeInBuild(UnityEngine.U2D.SpriteAtlas atlas) => true;
        public float GetSpriteAtlasVariantScale(UnityEngine.U2D.SpriteAtlas atlas) => 1f;
        public bool IsGeneratedTextureKey(string key) => false;
        public void ReleaseGeneratedTexture(string key) { }

        public void RecordGuiLabel(GUIContent label, GUIContent content, GUIStyle style) { }
        public void RecordGuiPositionedLabel(Rect position, GUIContent content, GUIStyle style) { }
        public void RecordGuiBox(Rect position, GUIContent content, GUIStyle style) { }
        public bool RecordGuiButton(GUIContent content) => false;
        public bool RecordGuiPositionedButton(Rect position, GUIContent content) => false;
        public bool RecordGuiToggle(GUIContent content, bool value) => value;
        public bool RecordGuiPositionedToggle(Rect position, GUIContent content, bool value) => value;
        public int RecordGuiToolbar(int selected, GUIContent[] contents) => selected;
        public string RecordGuiText(GUIContent label, string text, bool multiline) => text;
        public float RecordGuiSlider(GUIContent label, float value, float start, float end) => value;
        public void RecordGuiDrawTexture(Rect position, Texture image, Rect uvRect, Color tint, byte channelMask, float mipLevel) { }
        public void RecordGuiRectFill(Rect position, Color fill, Color outline, float thickness, string text) { }
        public void RecordGuiLines(float[] xyPoints, Color color, float thickness, bool isStrip) { }
        public void RecordGuiBeginClip(Rect rect) { }
        public void RecordGuiEndClip() { }
        public void RecordGuiBeginScrollView() { }
        public void RecordGuiEndScrollView() { }
        public void RecordGuiSpace(float pixels) { }
        public void RecordGuiBeginVertical(GUIStyle style) { }
        public void RecordGuiEndVertical() { }
        public void RecordGuiBeginHorizontal(GUIStyle style) { }
        public void RecordGuiEndHorizontal() { }
        public Object LoadEditorFontAsset(string pathName) => null;
    }

    /// <summary>
    /// Thin runtime session facade kept in <c>UnityEngine.CoreModule</c> so hot paths and mobile
    /// hosts read <see cref="IsPlaying"/> / <see cref="InteractiveEditMode"/> with zero virtual
    /// calls while Editor-specific session operations delegate to <see cref="EditorHooks.Current"/>.
    /// </summary>
    internal static class EditorSession
    {
        internal static bool IsPlaying = true;
        internal static bool InteractiveEditMode;
        internal static bool StartedInEditMode;

        internal static readonly bool PlayPerfEnabled =
            string.Equals(Environment.GetEnvironmentVariable("UNBOUND_PLAY_MODE_PROFILE"), "1", StringComparison.Ordinal);

        internal static long PlayPerfNow() => PlayPerfEnabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;

        internal static double PlayPerfMs(long startTicks) =>
            PlayPerfEnabled && startTicks != 0
                ? (System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency
                : 0.0;

        internal static void PlayPerfLog(string message)
        {
            if (PlayPerfEnabled)
                Console.Error.WriteLine($"[PlayPerf] {message}");
        }

        internal static bool PlayModeRamCacheEnabled
        {
            get => EditorHooks.Current.PlayModeRamCacheEnabled;
            set => EditorHooks.Current.PlayModeRamCacheEnabled = value;
        }
        internal static void SeedPlayModeRamCache(string scenePathOrFile, List<YDocument> documents) =>
            EditorHooks.Current.SeedPlayModeRamCache(scenePathOrFile, documents);

        internal static bool IsEnteringPlayMode => EditorHooks.Current.IsEnteringPlayMode;
        internal static bool PlaysStartSceneAsOpened => EditorHooks.Current.PlaysStartSceneAsOpened;
        internal static bool Runs(MonoBehaviour mb) => !EditorHooks.IsEditorLoaded || EditorHooks.Current.RunsBehaviour(mb);
        internal static void NoteSingleSceneOpened() => EditorHooks.Current.NoteSingleSceneOpened();
        internal static object CaptureEditModeSnapshot(SceneData scene) => EditorHooks.Current.CaptureEditModeSnapshot(scene);
        internal static void BeginEditModeFrame() => EditorHooks.Current.BeginEditModeFrame();
        internal static void QueuePlayerLoopUpdate() => EditorHooks.Current.QueuePlayerLoopUpdate();
        internal static void RunQueuedEditModeUpdate() => EditorHooks.Current.RunQueuedEditModeUpdate();
        internal static void ApplyRequest() => EditorHooks.Current.ApplySessionRequest();
        internal static void PlayOpenScenes(bool reloaded) => EditorHooks.Current.PlayOpenScenes(reloaded);
        internal static bool TakeDirectPlayReload(out object directReload, out SceneData directFirstScene) =>
            EditorHooks.Current.TakeDirectPlayReload(out directReload, out directFirstScene);
        internal static void BeginLeavingPlayMode() => EditorHooks.Current.BeginLeavingPlayMode();
        internal static void EndLeavingPlayMode() => EditorHooks.Current.EndLeavingPlayMode();
        internal static void DestroyPlayModeObjects(bool destroyDetached) => EditorHooks.Current.DestroyPlayModeObjects(destroyDetached);
    }

    /// <summary>
    /// Thin runtime facade for Scene View / Edit Mode rendering hooks so <c>FrameBuilder</c> and
    /// <c>PlayerLoopDriver</c> work seamlessly with or without <c>UnityEditor.CoreModule</c>.
    /// </summary>
    internal static class EditModeView
    {
        internal static int ShadingMode => EditorHooks.Current.EditModeViewShadingMode;
        internal static bool SceneLighting => EditorHooks.Current.EditModeViewSceneLighting;
        internal static bool ShowFog => EditorHooks.Current.EditModeViewShowFog;
        internal static bool ShowFlares => EditorHooks.Current.EditModeViewShowFlares;
        internal static bool ShowParticles => EditorHooks.Current.EditModeViewShowParticles;
        internal static bool ShowAnimatedMaterials => EditorHooks.Current.EditModeViewShowAnimatedMaterials;
        internal static bool ShowPostProcessing => EditorHooks.Current.EditModeViewShowPostProcessing;
        internal static int GameViewDisplay => EditorHooks.Current.EditModeViewGameViewDisplay;
        internal static int GameViewportWidth => EditorHooks.Current.EditModeViewGameViewportWidth;
        internal static int GameViewportHeight => EditorHooks.Current.EditModeViewGameViewportHeight;
        internal static bool RenderSceneInPlayMode => EditorHooks.Current.EditModeViewRenderSceneInPlayMode;
        internal static bool NativeOverlayOwnsShortcuts => EditorHooks.Current.EditModeViewNativeOverlayOwnsShortcuts;
        internal static bool IsRenderingEditorCamera(Camera camera) =>
            EditorHooks.IsEditorLoaded && EditorHooks.Current.IsRenderingEditorCamera(camera);
        internal static void DrawOverlay(Camera camera) => EditorHooks.Current.DrawEditModeOverlay(camera);
        internal static void RenderSceneViewOnly() => EditorHooks.Current.RenderEditModeSceneViewOnly();
        internal static void RenderFrame() => EditorHooks.Current.RenderEditModeFrame();
        internal static unsafe bool IsPlayToggleShortcut(FrameInput* input) => EditorHooks.Current.IsPlayToggleShortcut(input);
        internal static void TogglePlayModeShortcut() => EditorHooks.Current.TogglePlayModeShortcut();
        internal static unsafe void ProcessInput(FrameInput* input) => EditorHooks.Current.ProcessEditModeInput(input);
        internal static unsafe void ProcessPlayModeInput(FrameInput* input) => EditorHooks.Current.ProcessPlayModeSceneInput(input);
        internal static void ResetPlayModeInputState() => EditorHooks.Current.ResetPlayModeSceneInput();
    }

    /// <summary>
    /// Thin runtime facade for Editor IMGUI stream recording. Hot-path checks read plain static
    /// booleans (<see cref="IsRecording"/>, <see cref="IsLayoutStreamActive"/>) with zero overhead
    /// in normal gameplay and standalone builds.
    /// </summary>
    internal static class EditorGuiStream
    {
        [ThreadStatic] internal static bool IsRecording;
        [ThreadStatic] internal static bool IsLayoutStreamActive;
        [ThreadStatic] internal static bool HasCompletedLayoutPass;
        [ThreadStatic] internal static bool IsMeasuringLayoutPass;
        [ThreadStatic] internal static int ActiveScopeId;
        [ThreadStatic] internal static float CurrentViewWidth;
        [ThreadStatic] internal static float LayoutCursorY;
        [ThreadStatic] internal static Rect? PendingLayoutRect;

        internal static void ResetMaterialTexturePool(int scopeId) =>
            UnityEngine.Graphics.ResetGuiMaterialRtPool(scopeId);

        internal static void RecordLabel(GUIContent label, GUIContent content, GUIStyle style) =>
            EditorHooks.Current.RecordGuiLabel(label, content, style);
        internal static void RecordPositionedLabel(Rect position, GUIContent content, GUIStyle style) =>
            EditorHooks.Current.RecordGuiPositionedLabel(position, content, style);
        internal static void RecordBox(Rect position, GUIContent content, GUIStyle style) =>
            EditorHooks.Current.RecordGuiBox(position, content, style);
        internal static bool RecordButton(GUIContent content) => EditorHooks.Current.RecordGuiButton(content);
        internal static bool RecordPositionedButton(Rect position, GUIContent content) =>
            EditorHooks.Current.RecordGuiPositionedButton(position, content);
        internal static bool RecordToggle(GUIContent content, bool value) => EditorHooks.Current.RecordGuiToggle(content, value);
        internal static bool RecordPositionedToggle(Rect position, GUIContent content, bool value) =>
            EditorHooks.Current.RecordGuiPositionedToggle(position, content, value);
        internal static int RecordToolbar(int selected, GUIContent[] contents) =>
            EditorHooks.Current.RecordGuiToolbar(selected, contents);
        internal static string RecordText(GUIContent label, string text, bool multiline) =>
            EditorHooks.Current.RecordGuiText(label, text, multiline);
        internal static float RecordSlider(GUIContent label, float value, float start, float end) =>
            EditorHooks.Current.RecordGuiSlider(label, value, start, end);
        internal static void RecordDrawTexture(Rect position, Texture image, Rect uvRect, Color tint, byte channelMask, float mipLevel) =>
            EditorHooks.Current.RecordGuiDrawTexture(position, image, uvRect, tint, channelMask, mipLevel);
        internal static void RecordRectFill(Rect position, Color fill, Color outline, float thickness, string text) =>
            EditorHooks.Current.RecordGuiRectFill(position, fill, outline, thickness, text);
        internal static void RecordLines(float[] xyPoints, Color color, float thickness, bool isStrip) =>
            EditorHooks.Current.RecordGuiLines(xyPoints, color, thickness, isStrip);
        internal static void RecordBeginClip(Rect rect) => EditorHooks.Current.RecordGuiBeginClip(rect);
        internal static void RecordEndClip() => EditorHooks.Current.RecordGuiEndClip();
        internal static void RecordBeginScrollView() => EditorHooks.Current.RecordGuiBeginScrollView();
        internal static void RecordEndScrollView() => EditorHooks.Current.RecordGuiEndScrollView();
        internal static void RecordSpace(float pixels) => EditorHooks.Current.RecordGuiSpace(pixels);
        internal static void RecordBeginVertical(GUIStyle style = null) => EditorHooks.Current.RecordGuiBeginVertical(style);
        internal static void RecordEndVertical() => EditorHooks.Current.RecordGuiEndVertical();
        internal static void RecordBeginHorizontal(GUIStyle style = null) => EditorHooks.Current.RecordGuiBeginHorizontal(style);
        internal static void RecordEndHorizontal() => EditorHooks.Current.RecordGuiEndHorizontal();
    }
}
