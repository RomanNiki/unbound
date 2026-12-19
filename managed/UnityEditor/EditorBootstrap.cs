using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Unbound.Editor;
using Unbound.Runtime;
using UnityEditor.Animations;
using UnityEditor.AssetImporters;
using UnityEditor.Audio;
using UnityEditor.PackageManager;
using UnityEditor.Presets;
using UnityEditor.SceneManagement;
using UnityEditor.TextCore.LowLevel;
using UnityEditor.UIElements;
using UnityEditor.VFX;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.U2D;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

// Matches Unity 6000.0.71f1 UnityEditor.CoreModule.dll so build pipelines (including
// Addressables' MapEditorTypeToRuntimeType) recognize UnityEditor types as editor-only and
// map SceneAsset, AnimatorController, AudioMixerController, etc. to runtime types in catalogs.
[assembly: UnityEngine.AssemblyIsEditorAssembly]

namespace UnityEditor
{
    /// <summary>
    /// Registers <c>UnityEditor.CoreModule</c> hooks, Editor <c>[ClassId]</c> types, Editor asset
    /// adapters, YAML document writers, and Editor importers into <c>UnityEngine.CoreModule</c>.
    /// </summary>
    internal static class EditorBootstrap
    {
        static bool s_Registered;

#pragma warning disable CA2255
        [ModuleInitializer]
#pragma warning restore CA2255
        internal static void EnsureRegistered()
        {
            if (s_Registered) return;
            s_Registered = true;

            // 1. Register Editor [ClassId] overrides (AnimatorController/StateMachine/State/Transition/
            //    BlendTree, AudioMixer*Controller, VisualEffectResource, Preset, DefaultAsset, etc.)
            //    plus MonoScript's ClassId (115).
            EngineTypes.RegisterAssembly(typeof(EditorBootstrap).Assembly);
            EngineTypes.RegisterClassIdOf(typeof(MonoScript), EngineTypes.MonoScriptId);

            // 2. Register Editor asset deserialization & cloning adapters.
            AssetAdapters.Read<VisualEffectResource>((a, b, r) => a.ReadSerialized(b, r));
            AssetAdapters.Clone<VisualEffectResource>(a => a.CloneObject());
            AssetAdapters.Read<AudioMixerEffectController>((a, b, r) => a.ReadSerialized(b, r));
            AssetAdapters.Read<AnimatorStateMachine>((a, b, r) => a.ReadSerialized(b, r));
            AssetAdapters.Read<AnimatorState>((a, b, r) => a.ReadSerialized(b, r));
            AssetAdapters.Read<AnimatorTransitionBase>((a, b, r) => a.ReadSerialized(b, r));
            AssetAdapters.Read<UnityEditor.Animations.BlendTree>((a, b, r) => a.ReadSerialized(b, r));
            AssetAdapters.Read<Preset>((a, b, r) => a.ReadSerialized(b, r));

            // 3. Register AudioMixer & AnimatorController Editor-to-Runtime model adapters
            //    (keeps UnityEditor.Audio / UnityEditor.Animations free of custom interfaces).
            AudioMixerEffectAdapters.Extract = obj => obj is AudioMixerEffectController c ? c.Data : (obj as RuntimeAudioMixerEffect)?.Data;
            AudioMixerEffectAdapters.IsEffectType = t => t == typeof(AudioMixerEffectController) || t == typeof(RuntimeAudioMixerEffect);
            AnimatorModelAdapters.ExtractStateMachine = obj => obj is AnimatorStateMachine sm ? sm.StateMachineData : (obj as RuntimeAnimatorStateMachine)?.Data;
            AnimatorModelAdapters.ExtractState = obj => obj is AnimatorState s ? s.StateData : (obj as RuntimeAnimatorState)?.Data;
            AnimatorModelAdapters.ExtractTransition = obj => obj is AnimatorTransitionBase t ? t.TransitionData
                : (obj as RuntimeAnimatorStateTransition)?.Data ?? (obj as RuntimeAnimatorTransition)?.Data;
            AnimatorModelAdapters.ExtractBlendTree = obj => obj is UnityEditor.Animations.BlendTree bt ? bt.BlendTreeData : (obj as RuntimeBlendTree)?.Data;
            AnimatorModelAdapters.SyncController = AnimatorStateMachine.SyncController;

            // 4. Register Editor YAML asset writers, native document source, and Editor-side asset importers.
            UnityYamlWriter.WriteObjectsDelegate = EditorYamlWriter.Write;
            UnityYamlWriter.WritesNewDelegate = EditorYamlWriter.WritesNew;
            unsafe { Native.RegisterDocumentSource(&ImportedPrefabDocuments.Write); }
            AssetDatabaseRuntime.Importers["scripted"] = ScriptedImports.Import;
            AssetDatabaseRuntime.Importers[Unbound.SpeedTree.SpeedTree8Imports.Kind] = Unbound.SpeedTree.SpeedTree8Imports.Import;
            ScriptedArtifactReader.RememberGeneratedShaderFile = GeneratedShaders.RememberFile;
            ScriptedArtifactReader.ReadSpeedTreeOutput = ScriptedArtifactObjectCodec.ReadSpeedTreeOutputShell;

            // 5. Register the full IEditorHooks implementation.
            EditorHooks.Register(EditorHooksImpl.Instance);

            // 6. The Editor has dispatched GUI events before any script's update runs: its master event
            //    exists (Editor plugins read Event.s_Current through reflection outside OnGUI).
            UnityEngine.Event.MakeMasterEventCurrent(0);
        }
    }

    internal sealed class EditorHooksImpl : IEditorHooks
    {
        internal static readonly EditorHooksImpl Instance = new EditorHooksImpl();

        EditorHooksImpl() { }

        public Assembly EditorAssembly => typeof(EditorBootstrap).Assembly;
        public bool VirtualPlayerSynchronizesPlayMode => VirtualPlayerActivation.SynchronizesPlayMode;
        public void ActivateRequestedVirtualPlayers() => VirtualPlayerActivation.ActivateRequested();
        public void BeginPlayModeBuildSceneList(string[] initialScenes) => EditorBuildSettings.BeginPlayModeList(initialScenes);
        public void OpenPreparedSceneSetup(object setup, bool playModeEntry, SceneData firstPrepared) =>
            EditorSceneManager.OpenPreparedSceneSetup((EditorSceneManager.PreparedSceneSetup[])setup, playModeEntry: playModeEntry, firstPrepared: firstPrepared);
        public void SettleProjectImports() => ProjectImports.Settle();

        // --- Dirty tracking, hierarchy & Undo ---
        public void MarkObjectDirty(Object obj) => EditorUtility.MarkObjectDirty(obj);
        public void MarkObjectDirtyDirect(Object obj) => EditorUtility.MarkObjectDirtyDirect(obj);
        public void SetDirty(Object obj) => EditorUtility.SetDirty(obj);
        public void ClearDirty(Object obj) => EditorUtility.ClearDirty(obj);
        public bool IsDirty(Object obj) => EditorUtility.IsDirty(obj);
        public void ForgetDestroyed(int instanceId) => EditorUtility.ForgetDestroyed(instanceId);
        public void MarkHierarchyDirty(GameObject go) => EditorApplication.MarkHierarchyDirty(go);
        public void EnsureUniqueNameForSibling(GameObject go) => GameObjectUtility.EnsureUniqueNameForSibling(go);
        public void RegisterCreatedObjectUndo(Object obj, string name) => Undo.RegisterCreatedObjectUndo(obj, name);
        public void FlushUndoDirtiness() => Undo.FlushDirtiness();
        public void ClearEditorDomainCaches()
        {
            EditorInitialization.ClearDomainCaches();
            AssetPostprocessing.ClearDomainCaches();
        }
        public bool PlayModeRamCacheEnabled
        {
            get => Unbound.Editor.EditorSession.PlayModeRamCacheEnabled;
            set => Unbound.Editor.EditorSession.PlayModeRamCacheEnabled = value;
        }
        public void SeedPlayModeRamCache(string scenePathOrFile, List<YDocument> documents) =>
            Unbound.Editor.EditorSession.SeedPlayModeRamCache(scenePathOrFile, documents);

        // --- EditorApplication / state / logging / install ---
        public bool IsPaused
        {
            get => EditorApplication.isPaused;
            set => EditorApplication.isPaused = value;
        }
        public bool TakeStep() => EditorApplication.TakeStep();
        public bool IsPlayingOrWillChangePlaymode => EditorApplication.isPlayingOrWillChangePlaymode;
        public bool IsHumanControllingUs => InternalEditorUtility.isHumanControllingUs;
        public double EditorTimeSinceStartup => EditorApplication.timeSinceStartup;
        public string ApplicationContentsPath => EditorApplication.applicationContentsPath;
        public string UnityInstallDataPath => UnityInstallInfo.DataPath;
        public void RecordLogEntry(LogType type, string message, string stackTrace, Object context) =>
            LogEntries.Record(type, message, stackTrace, context);
        public void RunEditorCallbacksNow() => EditorApplication.RunEditorCallbacksNow();
        public void EnsureEditorApplicationRegistered() => EditorApplication.EnsureRegistered();
        public void RaisePlayModeStateChanged(int state) =>
            EditorApplication.Internal_PlayModeStateChanged((PlayModeStateChange)state);
        public void RaiseEditorQuitting() => EditorApplication.Internal_Quitting();
        public bool IsSelectionContains(Object obj) => Selection.Contains(obj);
        public bool IsCloudProjectBound => CloudProjectSettings.projectBound;
        public bool IsEditorAnalyticsBuildTargetMeasured(int buildTarget) =>
            Compat.EditorAnalyticsBuildTargetMeasured(buildTarget);

        // --- EditorSession / PlayMode / EditMode lifecycle ---
        public bool RunsBehaviour(MonoBehaviour mb) => Unbound.Editor.EditorSession.Runs(mb);
        public bool PlaysStartSceneAsOpened => Unbound.Editor.EditorSession.PlaysStartSceneAsOpened;
        public bool IsEnteringPlayMode => Unbound.Editor.EditorSession.IsEnteringPlayMode;
        public void NoteSingleSceneOpened() => Unbound.Editor.EditorSession.NoteSingleSceneOpened();
        public object CaptureEditModeSnapshot(SceneData scene) => Unbound.Editor.EditorSession.CaptureEditModeSnapshot(scene);
        public void CaptureScenePrefabBaselines(SceneData scene) => SceneFiles.CapturePrefabBaselines(scene);
        public void BeginEditModeFrame() => Unbound.Editor.EditorSession.BeginEditModeFrame();
        public void QueuePlayerLoopUpdate() => Unbound.Editor.EditorSession.QueuePlayerLoopUpdate();
        public void RunQueuedEditModeUpdate() => Unbound.Editor.EditorSession.RunQueuedEditModeUpdate();
        public void ApplySessionRequest() => Unbound.Editor.EditorSession.ApplyRequest();
        public void PlayOpenScenes(bool reloaded) => Unbound.Editor.EditorSession.PlayOpenScenes(reloaded);
        public bool TakeDirectPlayReload(out object directReload, out SceneData directFirstScene)
        {
            bool ok = Unbound.Editor.EditorSession.TakeDirectPlayReload(out var setup, out directFirstScene);
            directReload = setup;
            return ok;
        }
        public void BeginLeavingPlayMode() => Unbound.Editor.EditorSession.BeginLeavingPlayMode();
        public void EndLeavingPlayMode() => Unbound.Editor.EditorSession.EndLeavingPlayMode();
        public void DestroyPlayModeObjects(bool destroyDetached) => Unbound.Editor.EditorSession.DestroyPlayModeObjects(destroyDetached);
        public void OnBeforeEditModeBoot() => EditorInitialization.LoadEditorDomain();
        public void OnBeforePlayModeBoot(SceneData initialScene) => EditorInitialization.BeforePlayMode(initialScene);
        public void MarkActiveEditorTrackersDirtyForPlayMode() => ActiveEditorTracker.MarkAllDirtyForPlayMode();
        public void OnAfterFirstFrame() => EditorInitialization.AfterFirstFrame();
        public void OnQuitSaveAssets(Action saveAction)
        {
            using (SessionImports.Write()) saveAction?.Invoke();
        }
        public void SaveDirtyAssetsOnQuit()
        {
            using (VisualEffectImports.NoReimport())
                AssetFiles.SaveDirty(willSave: true, callWhenNone: false, exit: true);
        }
        public void SaveSettingsAssetsOnQuit() => SettingsAssets.SaveOnQuit();

        // --- EditModeView ---
        public int EditModeViewShadingMode => Unbound.Editor.EditModeView.ShadingMode;
        public bool EditModeViewSceneLighting => Unbound.Editor.EditModeView.SceneLighting;
        public bool EditModeViewShowFog => Unbound.Editor.EditModeView.EffectiveShowFog;
        public bool EditModeViewShowFlares => Unbound.Editor.EditModeView.EffectiveShowFlares;
        public bool EditModeViewShowParticles => Unbound.Editor.EditModeView.EffectiveShowParticles;
        public bool EditModeViewShowAnimatedMaterials => Unbound.Editor.EditModeView.EffectiveShowAnimatedMaterials;
        public bool EditModeViewShowPostProcessing => Unbound.Editor.EditModeView.EffectiveShowPostProcessing;
        public int EditModeViewGameViewDisplay => Unbound.Editor.EditModeView.GameViewDisplay;
        public int EditModeViewGameViewportWidth => Unbound.Editor.EditModeView.GameViewportWidth;
        public int EditModeViewGameViewportHeight => Unbound.Editor.EditModeView.GameViewportHeight;
        public bool EditModeViewRenderSceneInPlayMode => Unbound.Editor.EditModeView.RenderSceneInPlayMode;
        public bool EditModeViewNativeOverlayOwnsShortcuts => Unbound.Editor.EditModeView.NativeOverlayOwnsShortcuts;
        public bool IsRenderingEditorCamera(Camera camera) => Unbound.Editor.EditModeView.IsRenderingEditorCamera(camera);
        public ulong ModifySceneCullingMask(ulong sceneCullingMask, GameObject go) =>
            go != null ? GameObjectUtility.ModifyMaskIfGameObjectIsHiddenForPrefabModeInContext(sceneCullingMask, go) : sceneCullingMask;
        public bool IsHiddenInSceneView(GameObject go) => SceneVisibilityManager.IsHiddenAndVisibilityEnabled(go);
        public bool IsPrefabStageInContextGreyedOut(out ulong contextMask, out ulong stageMask) =>
            Unbound.Editor.EditModeView.IsPrefabStageInContextGreyedOut(out contextMask, out stageMask);
        public bool UsePrefabStageIsolationLighting => Unbound.Editor.EditModeView.UsePrefabStageIsolationLighting;
        public void DrawEditModeOverlay(Camera camera) => Unbound.Editor.EditModeView.DrawOverlay(camera);
        public void RenderEditModeSceneViewOnly() => Unbound.Editor.EditModeView.RenderSceneViewOnly();
        public void RenderEditModeFrame() => Unbound.Editor.EditModeView.RenderFrame();
        public unsafe bool IsPlayToggleShortcut(FrameInput* input) => Unbound.Editor.EditModeView.IsPlayToggleShortcut(input);
        public void TogglePlayModeShortcut() => Unbound.Editor.EditModeView.TogglePlayModeShortcut();
        public unsafe void ProcessEditModeInput(FrameInput* input) => Unbound.Editor.EditModeView.ProcessInput(input);
        public unsafe void ProcessPlayModeSceneInput(FrameInput* input) => Unbound.Editor.EditModeView.ProcessPlayModeInput(input);
        public void ResetPlayModeSceneInput() => Unbound.Editor.EditModeView.ResetPlayModeInputState();

        // --- AssetDatabase / Importers / Postprocessing ---
        public bool IsScriptedImporting => ScriptedImports.Importing;
        public bool IsAnyAssetImporting => AssetImporter.AnyImporting;
        public bool CreatedThisSession(Object obj) => AssetDatabase.CreatedThisSession(obj);
        public bool IsNativeAsset(Object obj) => AssetDatabase.IsNativeAsset(obj);
        public string AssetPathToGUID(string path) => AssetDatabase.AssetPathToGUID(path);
        public string GUIDToAssetPath(string guid) => AssetDatabase.GUIDToAssetPath(guid);
        public string GetAssetPath(Object obj) => AssetDatabase.GetAssetPath(obj);
        public bool TryGetGUIDAndLocalFileIdentifier(Object obj, out string guid, out long fileId) =>
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(obj, out guid, out fileId);
        public bool AssetDatabaseHasListing => AssetDatabase.HasListing;
        public bool AssetDatabaseLists(string guid) => AssetDatabase.Lists(guid);
        public string ImporterOf(string path) => AssetDatabase.ImporterOf(path);
        public Object LoadAssetAtPath(string path, Type type) => AssetDatabase.LoadAssetAtPath(path, type);
        public bool DeleteAsset(string path) => AssetDatabase.DeleteAsset(path);
        public bool IsValidFolder(string path) => AssetDatabase.IsValidFolder(path);
        public string CreateFolder(string parent, string name) => AssetDatabase.CreateFolder(parent, name);
        public string WriteBakedFile(string path, byte[] bytes, long? mainFileId = null) =>
            AssetDatabase.WriteBakedFile(path, bytes, mainFileId);
        public bool IsAssetEditable(string path) => AssetDatabase.Editable(path);
        public void SaveDirtyAsset(Object asset, bool unchangedStays = false, bool muted = false)
        {
            if (muted)
            {
                using (SessionImports.Muted()) AssetFiles.SaveDirty(asset, unchangedStays: unchangedStays);
            }
            else
            {
                AssetFiles.SaveDirty(asset, unchangedStays: unchangedStays);
            }
        }
        public void ConfigureLightmapTextureImporter(string path, int kind, int compression)
        {
            if (AssetImporter.GetAtPath(path) is not TextureImporter importer) return;
            var lc = (LightmapCompression)compression;
            if (kind == 0)
            {
                importer.textureType = TextureImporterType.Default;
                importer.streamingMipmaps = false;
                importer.anisoLevel = 3;
                importer.wrapMode = TextureWrapMode.Clamp;
                importer.alphaSource = TextureImporterAlphaSource.FromInput;
                var platform = importer.GetDefaultPlatformTextureSettings();
                platform.format = TextureImporterFormat.Alpha8;
                platform.textureCompression = Lightmapping.TextureCompressionOf(lc);
                importer.SetPlatformTextureSettings(platform);
                importer.SaveAndReimport();
                return;
            }
            var type = kind switch
            {
                1 => TextureImporterType.Lightmap,
                2 => TextureImporterType.DirectionalLightmap,
                3 => TextureImporterType.Shadowmask,
                _ => TextureImporterType.Lightmap,
            };
            importer.textureType = type;
            importer.streamingMipmaps = true;
            importer.anisoLevel = 3;
            importer.textureCompression = Lightmapping.TextureCompressionOf(lc);
            if (type != TextureImporterType.Lightmap)
            {
                importer.sRGBTexture = false;
                importer.alphaSource = type == TextureImporterType.DirectionalLightmap
                    ? TextureImporterAlphaSource.FromInput : TextureImporterAlphaSource.None;
            }
            importer.SaveAndReimport();
        }
        public void ConfigureReflectionProbeCubemapImporter(string path)
        {
            if (AssetImporter.GetAtPath(path) is not TextureImporter importer) return;
            var import = new TextureImporterSettings();
            importer.ReadTextureSettings(import);
            import.textureShape = TextureImporterShape.TextureCube;
            import.generateCubemap = TextureImporterGenerateCubemap.AutoCubemap;
            import.cubemapConvolution = TextureImporterCubemapConvolution.Specular;
            import.seamlessCubemap = true;
            import.wrapMode = TextureWrapMode.Clamp;
            import.filterMode = FilterMode.Trilinear;
            import.aniso = 0;
            importer.SetTextureSettings(import);
            importer.compressionQuality = 100;
            importer.SaveAndReimport();
        }
        public bool TryGetTextureStreamingMipMaps(string path, out bool streamingMipmaps, out int streamingMipmapsPriority)
        {
            if (AssetImporter.GetAtPath(path) is TextureImporter importer)
            {
                streamingMipmaps = importer.streamingMipmaps;
                streamingMipmapsPriority = importer.streamingMipmapsPriority;
                return true;
            }
            streamingMipmaps = false;
            streamingMipmapsPriority = 0;
            return false;
        }
        public long? GetTextureImporterMainFileId(string path)
        {
            if (AssetImporter.GetAtPath(path) is TextureImporter ti && ti.GetType() == typeof(TextureImporter))
            {
                return ti.textureShape switch
                {
                    TextureImporterShape.TextureCube => Unbound.Runtime.AssetImporters.CubemapFileId,
                    TextureImporterShape.Texture3D => Unbound.Runtime.AssetImporters.Texture3DFileId,
                    TextureImporterShape.Texture2DArray => Unbound.Runtime.AssetImporters.Texture2DArrayFileId,
                    _ => Unbound.Runtime.AssetImporters.Texture2DFileId,
                };
            }
            return null;
        }
        public void EnsureAssetPreprocessed(string path, string kind, string guid) =>
            AssetPostprocessing.EnsurePreprocessed(path, kind, guid);
        public void ForgetAssetPreprocessed(string path) => AssetPostprocessing.ForgetPreprocessed(path);
        public void EndAssetPostprocessSession(string path) => AssetPostprocessing.EndSession(path);
        public void PostprocessAudio(string path, AudioClip clip) => AssetPostprocessing.PostprocessAudio(path, clip);
        public void PostprocessCubemap(string path, Cubemap cube) => AssetPostprocessing.PostprocessCubemap(path, cube);
        public void PostprocessTexture2DArray(string path, Texture2DArray array) => AssetPostprocessing.PostprocessTexture2DArray(path, array);
        public void PostprocessTexture3D(string path, Texture3D volume) => AssetPostprocessing.PostprocessTexture3D(path, volume);
        public void PostprocessTexture(string path, Texture2D texture, Sprite[] sprites) => AssetPostprocessing.PostprocessTexture(path, texture, sprites);
        public bool HasHierarchyPostprocessors(bool isModel) => isModel ? HierarchyPostprocessing.Models : HierarchyPostprocessing.Prefabs;
        public void RunHierarchyPostprocessors(LoadedFile file, bool isModel) => HierarchyPostprocessing.Run(file, isModel);
        public bool ImportsScriptedAsset(string importer, long importerFileId, string path, bool importerOverride) =>
            ScriptedImports.ImportsAsset(importer, importerFileId, path, importerOverride);
        public bool IsRecordingScriptedArtifacts => ScriptedImporterArtifactCache.IsRecording;
        public void RecordObservedScriptedAsset(string guid) => ScriptedImporterArtifactCache.RecordObservedAsset(guid);
        public void InvalidateCachesForReimport(string guid, bool invalidateArtifactCache)
        {
            Unbound.Editor.EditorSession.InvalidatePlayModeRamCache();
            Preset.ResetDefaultsCache();
            MonoScript.ResetMetaIconCache(guid);
            TextureImporter.InvalidateSourceCache(guid);
            if (invalidateArtifactCache && !string.IsNullOrEmpty(guid))
            {
                ScriptedImporterArtifactCache.InvalidateForReimport(guid);
                VisualEffectCompiledCache.InvalidateForReimport(guid);
            }
        }
        public LoadedFile ImportVisualEffect(AssetDatabaseRuntime.AssetInfo info, Action<LoadedFile> publish) =>
            VisualEffectImports.Import(info, publish);
        public Object CreateDefaultAsset(string name, HideFlags flags) => DefaultAsset.Create(name, flags);
        public Object CreateSceneAsset(string name, HideFlags flags)
        {
            using (ObjectRegistry.AsAssets())
                return new SceneAsset { name = name, IsPersistentAsset = true, hideFlags = flags };
        }
        public Object CreatePackageManifest(string file, string name, long size) => new PackageManifest(file, name, size);
        public Object CreateMonoScript(string file, string name, long size, string guid, long fileId)
        {
            using (ObjectRegistry.AsAssets())
                return new MonoScript(file, name, size, guid) { IsPersistentAsset = true, m_FileId = fileId };
        }
        public Object CreateMonoScriptFromBytes(byte[] bytes, string name, string guid, long fileId) =>
            new MonoScript(bytes, name, guid) { m_FileId = fileId };
        public Object CreateMonoScriptForPluginClass(Type type, string guid, long fileId) =>
            MonoScript.ForPluginClass(type, guid, fileId);
        public bool IsMonoScript(Object obj) => obj is MonoScript;
        public bool MonoScriptHoldsDomainType(Object obj, AssemblyLoadContext ctx) =>
            obj is MonoScript ms && ms.HoldsDomainType(ctx);
        public Type GetMonoScriptClass(Object obj) => obj is MonoScript ms ? ms.GetClass() : null;
        public Object GetMonoScriptFromType(Type type) => MonoScript.FromType(type);
        public bool TryGetMonoScriptRef(Object obj, out string guid, out long fileId)
        {
            if (obj is MonoScript ms && !string.IsNullOrEmpty(ms.m_Guid))
            {
                guid = ms.m_Guid;
                fileId = ms.SerializedFileId;
                return true;
            }
            guid = null;
            fileId = 0;
            return false;
        }
        public bool IsDefaultAsset(Object obj) => obj is DefaultAsset;
        public bool IsPackageManifest(Object obj) => obj is PackageManifest;
        public bool IsEditorSettingsOrPersistentSystemAsset(Object obj) =>
            obj is MonoScript
            || SettingsAssets.IsSettings(obj)
            || obj is EditorBuildSettings
            || obj is EditorSettings
            || obj is VersionControlSettings
            || obj is PlayerSettings;
        public void RunAssetLoadCallbacks(IEnumerable<Object> objects, Action action) =>
            EditorUtility.LoadCallbacks(objects as ICollection<Object> ?? new List<Object>(objects), action);
        public void SyncPrefabContents(GameObject freshRoot, GameObject oldRoot, Dictionary<Object, Object> map) =>
            PrefabContents.Sync(freshRoot, oldRoot, map, new ValueReferences());
        public bool IsPartOfPrefabInstance(Object obj) => PrefabUtility.IsPartOfPrefabInstance(obj);

        // --- Scenes / Settings / BuildTarget / Lightmapping ---
        public string NormalizeSceneProjectRelative(string path) => SceneFiles.ProjectRelative(path);
        public string GetPhysicalPath(string path) => FileUtil.GetPhysicalPath(path);
        public YText FlowValue(string flow) => SceneFiles.FlowValue(flow);
        public int EditorBuildSettingsListedCount => EditorBuildSettings.ListedCount;
        public string EditorBuildSettingsListedPath(int index) => EditorBuildSettings.ListedPath(index);
        public int EditorBuildSettingsEnabledIndexOf(string scenePath) => EditorBuildSettings.EnabledIndexOf(scenePath);
        public void NotifyEditorSceneClosed(Scene scene) => EditorSceneManager.Internal_SceneClosed(scene);
        public void DirtyEditorScene(Scene scene) => EditorSceneManager.Dirty(scene.Data);
        public void ProcessLoadedPlayModeScene(Scene scene) => EditorInitialization.ProcessScene(scene);
        public bool ForceAssetUnloadAndGCOnSceneLoad => EditorSettings.forceAssetUnloadAndGCOnSceneLoad;
        public bool ShadowmaskStitching => EditorSettings.shadowmaskStitching;
        public bool IsPlayModeAtlasPackingActive => EditorSettings.IsPlayModeAtlasPackingActive;
        public int ActiveBuildTarget => (int)EditorUserBuildSettings.activeBuildTarget;
        public int ActiveBuildTargetGroup => (int)EditorUserBuildSettingsInfo.ActiveGroup;
        public bool IsStaticBatchingEnabled(int buildTarget) =>
            PlayerSettings.IsStaticBatchingEnabledSilent((BuildTarget)buildTarget);
        public bool LegacyClampBlendShapeWeightsFast => PlayerSettings.LegacyClampBlendShapeWeightsFast;
        public int[] GetProjectSettingsGraphicsApis(string target) => ProjectSettingsText.GraphicsApis(target);
        public int GetProjectSettingsInt(string key, int fallback) => ProjectSettingsText.Int(key, fallback);
        public YText ReadSettingsAssetBody(string name) => SettingsAssets.ReadBody(name);
        public YText ReadSettingsAssetAtPath(string path) => SettingsAssets.AtPath(path)?.Body;
        public void EditSettingsAsset(string name, Action<YText> edit) => SettingsAssets.Edit(name, edit);
        public UnityEngine.VFX.VisualEffectAsset FindProjectVisualEffectAsset(string path)
        {
            foreach (var guid in AssetDatabase.FindAssets("t:VisualEffectAsset"))
            {
                string found = AssetDatabase.GUIDToAssetPath(guid);
                if (string.Equals(found, path, StringComparison.OrdinalIgnoreCase))
                    return AssetDatabase.LoadAssetAtPath<UnityEngine.VFX.VisualEffectAsset>(found);
            }
            return null;
        }
        public Object GetSettingsAssetSingleton(string name) => SettingsAssets.Singleton(name);
        public void RecordPlayTagManagerEdit() => SettingsAssets.RecordPlayTagManagerEdit();
        public void RaiseTagManagerRenderingLayersChanged() => TagManager.onRenderingLayersChanged?.Invoke();
        public bool HasPackage(string packageName) => PackageManager.PackageInfo.FindForPackageName(packageName) != null;
        public Object GetLightingDataAsset(ObjectRef reference) => LightingDataAsset.Of(reference);
        public LightingSettings GetDefaultLightingSettings() => Lightmapping.lightingSettingsDefaults;
        public void RaiseBakeStarted() => Lightmapping.RaiseBakeStarted();
        public void RaiseBakeCompleted() => Lightmapping.RaiseBakeCompleted();
        public void RaiseBakeCancelled() => Lightmapping.RaiseBakeCancelled();
        public void RaiseLightingDataUpdated() => Lightmapping.RaiseLightingDataUpdated();
        public bool HasCustomAdditionalBakeDelegate => !Lightmapping.IsDefaultAdditionalBakeDelegate;
        public void RunAdditionalBake(ref float progress, ref bool done) => Lightmapping.AdditionalBake(ref progress, ref done);
        public string[] UnsupportedAssetPostprocessorMessages => AssetPostprocessing.Unsupported;
        public Type AssetPostprocessorType => typeof(AssetPostprocessor);

        // --- Material validation & model import ---
        public void ApplyModelMaterialImport(Material mat, YNode import, IReferenceResolver resolver) =>
            ModelMaterialImport.Apply(mat, import, resolver);
        public IDisposable DeferModelMaterialImport(string path) => ModelMaterialImport.Defer(path);
        public void UsePipelineDefaultModelMaterial(LoadedFile file) => ModelMaterialImport.UsePipelineDefault(file);
        public bool MaterialUsesBuiltinEditor(Shader shader) => MaterialValidation.UsesBuiltinEditor(shader);
        public void ValidateMaterial(Material mat, bool editorsOfTheEditor = true) =>
            MaterialValidation.Validate(mat, editorsOfTheEditor: editorsOfTheEditor);
        public void ValidateLoadedMaterials(LoadedFile file) => MaterialValidation.ValidateLoaded(file);
        public void ValidateSingleMaterial(Object saved)
        {
            if (saved is Material mat) MaterialValidation.ValidateSingle(mat);
        }
        public void ValidateDrawnMaterialsBeforePlay(SceneData initialScene) =>
            MaterialValidation.ValidateDrawnBeforePlay(initialScene);

        // --- IMGUI / UIElements / Animation / Terrain / Text / Json ---
        public bool IsProSkin => EditorGUIUtility.isProSkin;
        public float SingleLineHeight => EditorGUIUtility.singleLineHeight;
        public Vector2 EditorIconSize => EditorGUIUtility.GetIconSize();
        public GUISkin GetEditorSkin(int mode) => mode switch
        {
            1 => EditorGuiSkins.Light,
            2 => EditorGuiSkins.Dark,
            _ => EditorGuiSkins.Current,
        };
        public void ResetCurrentViewWidth() => EditorGUIUtility.s_CurrentViewWidth = 0f;
        public void CompletePendingPrefixLabel(int id) => EditorGUIControls.CompletePendingPrefixLabel(id);
        public bool TryDrawInspectorToggle(string styleName, Rect position, bool isHover, bool isActive, bool on, bool focus, float enabledAlpha)
        {
            bool mixedCheckbox = styleName == InspectorTogglePaint.MixedStyleName;
            if (!mixedCheckbox && styleName != "toggle" && styleName != "Toggle") return false;
            InspectorTogglePaint.Draw(position, isHover, isActive, on, focus, mixedCheckbox, enabledAlpha);
            return true;
        }
        public Texture2D LoadEditorIcon(string name) => EditorIcons.LoadNamed(name);
        public UnityEngine.TextCore.Text.TextSettings DefaultEditorTextSettings => EditorTextSettings.defaultTextSettings;
        public string NicifyVariableName(string name) => ObjectNames.NicifyVariableName(name);
        public Type UxmlAttributeConverterGenericDefinition => typeof(UxmlAttributeConverter<>);
        public object InvokeUxmlAttributeConverterFromString(object converterInstance, string value, CreationContext cc) =>
            ((IUxmlAttributeConverter)converterInstance).FromString(value, cc);

        static readonly (Type DeclaringType, string Attribute, string Property)[] s_EditorUxmlAttributeNames =
        {
            (typeof(ToolbarMenu), "variant", null),
            (typeof(ToolbarSpacer), "flex", null),
            (typeof(SearchFieldBase<,>), "value", null),
            (typeof(TagField), "value", "overrideValue"),
        };

        public bool IsEditorUxmlExcludedAttribute(Type elementType, string attrName, out string altName)
        {
            foreach (var (declaringType, name, property) in s_EditorUxmlAttributeNames)
            {
                if (name != attrName) continue;
                for (var t = elementType; t != null; t = t.BaseType)
                {
                    if (t == declaringType || (t.IsGenericType && t.GetGenericTypeDefinition() == declaringType))
                    {
                        altName = property;
                        return true;
                    }
                }
            }
            altName = null;
            return false;
        }

        public IEnumerable<NativeFieldDesc> GetNativeFields(Object obj)
        {
            foreach (var f in SerializedTree.NativeFields(obj))
                yield return new NativeFieldDesc(f.Name, f.Type, f.Shape, f.ElementType, f.ReadOnly, f.Get, f.Set);
        }

        public void ClipAwake(AnimationClip clip) => AnimationUtility.ClipAwake(clip);
        public bool? OffersEngineFloat(Type componentType, string attribute) =>
            AnimationUtility.OffersEngineFloat(componentType, attribute);
        public RuntimeAnimatorController CreateAnimatorControllerClone(RuntimeAnimatorController source) =>
            new UnityEditor.Animations.AnimatorController
            {
                m_Parameters = new List<UnityEngine.AnimatorControllerParameter>(source.m_Parameters),
                m_Layers = new List<ControllerLayerData>(source.m_Layers),
                m_PlayerForm = source.m_PlayerForm,
            };
        public void OnAnimatorControllerEdited(Object controller) => ControllerObjects.Dirty(controller);
        public TerrainData.TreePrototypeBoundsSnapshot[] SnapshotTerrainPrototypeBounds(TreePrototype[] prototypes) =>
            TerrainInspectorUtil.SnapshotPrototypeBounds(prototypes);
        public void SetAtlasTextureIsReadable(Texture2D texture, bool isReadable) =>
            FontEngineEditorUtilities.SetAtlasTextureIsReadable(texture, isReadable);
        public void ReadSpriteAtlasEditorSettings(SpriteAtlas atlas, YNode data, bool fromImporter) =>
            SpriteAtlasEditorData.ReadSerializedSettings(atlas, data, fromImporter);
        public void ImportSpriteAtlasEditorSettings(SpriteAtlas atlas, string guid) =>
            SpriteAtlasEditorData.ImportSettings(atlas, guid);
        public bool ClampSpriteAtlasVariantScale(SpriteAtlas atlas) =>
            SpriteAtlasEditorData.ClampVariantScale(atlas);
        public bool GetSpriteAtlasIncludeInBuild(SpriteAtlas atlas) =>
            SpriteAtlasEditorData.IncludeInBuildOf(atlas);
        public float GetSpriteAtlasVariantScale(SpriteAtlas atlas) =>
            SpriteAtlasEditorData.VariantScaleOf(atlas);
        public bool IsGeneratedTextureKey(string key) =>
            key != null && key.StartsWith(TextureGenerator.KeyPrefix, StringComparison.Ordinal);
        public void ReleaseGeneratedTexture(string key) => TextureGenerator.Release(key);

        // --- EditorGuiStream recording ---
        public void RecordGuiLabel(GUIContent label, GUIContent content, GUIStyle style) =>
            Unbound.Editor.EditorGuiStream.RecordLabel(label, content, style);
        public void RecordGuiPositionedLabel(Rect position, GUIContent content, GUIStyle style) =>
            Unbound.Editor.EditorGuiStream.RecordPositionedLabel(position, content, style);
        public void RecordGuiBox(Rect position, GUIContent content, GUIStyle style) =>
            Unbound.Editor.EditorGuiStream.RecordBox(position, content, style);
        public bool RecordGuiButton(GUIContent content) => Unbound.Editor.EditorGuiStream.RecordButton(content);
        public bool RecordGuiPositionedButton(Rect position, GUIContent content) =>
            Unbound.Editor.EditorGuiStream.RecordPositionedButton(position, content);
        public bool RecordGuiToggle(GUIContent content, bool value) => Unbound.Editor.EditorGuiStream.RecordToggle(content, value);
        public bool RecordGuiPositionedToggle(Rect position, GUIContent content, bool value) =>
            Unbound.Editor.EditorGuiStream.RecordPositionedToggle(position, content, value);
        public int RecordGuiToolbar(int selected, GUIContent[] contents) =>
            Unbound.Editor.EditorGuiStream.RecordToolbar(selected, contents);
        public string RecordGuiText(GUIContent label, string text, bool multiline) =>
            Unbound.Editor.EditorGuiStream.RecordText(label, text, multiline);
        public float RecordGuiSlider(GUIContent label, float value, float start, float end) =>
            Unbound.Editor.EditorGuiStream.RecordSlider(label, value, start, end);
        public void RecordGuiDrawTexture(Rect position, Texture image, Rect uvRect, Color tint, byte channelMask, float mipLevel) =>
            Unbound.Editor.EditorGuiStream.RecordDrawTexture(position, image, uvRect, tint, channelMask, mipLevel);
        public void RecordGuiRectFill(Rect position, Color fill, Color outline, float thickness, string text) =>
            Unbound.Editor.EditorGuiStream.RecordRectFill(position, fill, outline, thickness, text);
        public void RecordGuiLines(float[] xyPoints, Color color, float thickness, bool isStrip) =>
            Unbound.Editor.EditorGuiStream.RecordLines(xyPoints, color, thickness, isStrip);
        public void RecordGuiBeginClip(Rect rect) => Unbound.Editor.EditorGuiStream.RecordBeginClip(rect);
        public void RecordGuiEndClip() => Unbound.Editor.EditorGuiStream.RecordEndClip();
        public void RecordGuiBeginScrollView() => Unbound.Editor.EditorGuiStream.RecordBeginScrollView();
        public void RecordGuiEndScrollView() => Unbound.Editor.EditorGuiStream.RecordEndScrollView();
        public void RecordGuiSpace(float pixels) => Unbound.Editor.EditorGuiStream.RecordSpace(pixels);
        public void RecordGuiBeginVertical(GUIStyle style) => Unbound.Editor.EditorGuiStream.RecordBeginVertical(style);
        public void RecordGuiEndVertical() => Unbound.Editor.EditorGuiStream.RecordEndVertical();
        public void RecordGuiBeginHorizontal(GUIStyle style) => Unbound.Editor.EditorGuiStream.RecordBeginHorizontal(style);
        public void RecordGuiEndHorizontal() => Unbound.Editor.EditorGuiStream.RecordEndHorizontal();
        public Object LoadEditorFontAsset(string pathName) => UnityEditor.EditorTextSettings.TryLoadEditorSdfFontAsset(pathName);
    }
}
