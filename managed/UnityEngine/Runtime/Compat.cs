using System;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace Unbound.Runtime
{
    /// <summary>
    /// Behaviour that differs between Unity releases, chosen by the project's release (the managed
    /// side of the compatibility profile). Each answer names what was measured. Releases are grouped
    /// by family (MAJOR.MINOR, <see cref="Family"/>): an answer measured on 6000.0.71f1 serves every
    /// release of the 6000.0 family, and "other releases" below are the other families.
    /// </summary>
    internal static class Compat
    {
        /// <summary>Shader SubShader selection, case-insensitive tag lookup and override matching,
        /// negative maximumLOD/globalMaximumLOD handling, device-excluded SubShader fallback and
        /// Shader.isSupported, and declared active-SubShader FindPass/GetPassName/FindPassTagValue
        /// measured on Unity 6000.0.71f1 (tests/projects/shadersubselection). Other release families
        /// retain the prior unmeasured fallback paths.</summary>
        internal static bool ShaderSubShaderSelectionMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Unity 6000.0.71f1 <c>UnityEditor.PackageManager.Client.SearchAll(offlineMode: true)</c>
        /// (tests/projects/packagemanager): returns discoverable built-in and bundled registry packages
        /// from the installed Editor's PackageManager catalog (excluding Embedded and Local packages,
        /// with <c>isDirectDependency == false</c>, empty <c>PackageIdOrName</c>, <c>resolvedPath</c>
        /// set only for installed packages, and single-version <c>VersionsInfo</c>). Other release
        /// families retain the prior unmeasured fallback.</summary>
        internal static bool PackageManagerSearchAllMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Legacy Input appends SDL hat components to the analog axes (Linux
        /// 6000.0.71f1, tests/projects/gamepad). Other platforms and families are unmeasured.</summary>
        internal static bool LegacyJoystickHatAxes => OperatingSystem.IsLinux() && Family == ReleaseFamily.Unity6000_0;

        /// <summary>Unmapped SDL joysticks are reported to the Input System with the "Linux"
        /// interface, evdev usage hints, and the LJOY state format (Linux 6000.0.71f1,
        /// tests/projects/gamepad). Other platforms and families are unmeasured.</summary>
        internal static bool LinuxSdlJoystickMeasured => OperatingSystem.IsLinux() && Family == ReleaseFamily.Unity6000_0;

        /// <summary>Mapped SDL gamepads answer DualMotorRumbleCommand (RMBL) via SDL haptic
        /// left/right effects (Linux 6000.0.71f1, tests/projects/gamepad). Other platforms and
        /// families are unmeasured.</summary>
        internal static bool LinuxSdlGamepadRumbleMeasured => OperatingSystem.IsLinux() && Family == ReleaseFamily.Unity6000_0;

        /// <summary>Legacy Pen APIs on Linux and macOS 6000.0.71f1 (tests/projects/gamepad
        /// linux_pen.py and macos_pen.py): Unity delivers no legacy pen events on Linux or macOS,
        /// so penEventCount is 0, GetPenEvent throws ArgumentException("Invalid pen event index."),
        /// GetLastPenContactEvent returns default(PenData), ResetPenEvents/ClearLastPenContactEvent
        /// are no-ops, and all five enforce the main thread. Other platforms and families are
        /// unmeasured.</summary>
        internal static bool LegacyPenMeasured => (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && Family == ReleaseFamily.Unity6000_0;

        /// <summary>macOS 6000.0.71f1 pen parity (tests/projects/gamepad macos_pen.py):
        /// legacy pen APIs and capability getters (Input.stylusTouchSupported and
        /// Input.touchPressureSupported) enforce the main thread across activeInputHandler 0, 1,
        /// and 2 without throwing InvalidOperationException under activeInputHandler == 1;
        /// Input System discovers a native "OSX"/"Pen" device, answers RequestResetCommand ('RSET'),
        /// and delivers Cocoa tablet proximity/point 'PEN ' state events. Other platforms and
        /// release families keep their prior unmeasured behavior.</summary>
        internal static bool MacPenMeasured => OperatingSystem.IsMacOS() && Family == ReleaseFamily.Unity6000_0;

        /// <summary>macOS 6000.0.71f1 <c>Mouse.WarpCursorPosition</c> behaviour
        /// (tests/projects/inputplatform macos_warp.py): warps arrive asynchronously on the next
        /// frame with zero synthetic delta in both <c>Mouse.current.delta</c> and
        /// <c>Input.mousePositionDelta</c>, including outside-window targets and while
        /// <c>Cursor.lockState</c> is <c>Locked</c> or <c>Confined</c>. Other platforms and
        /// release families keep the prior unmeasured behaviour.</summary>
        internal static bool MacWarpCursorMeasured => OperatingSystem.IsMacOS() && Family == ReleaseFamily.Unity6000_0;

        /// <summary>Linux X11 6000.0.71f1 <c>Mouse.WarpCursorPosition</c>, outside-window pointer
        /// and locked/confined cursor behaviour (tests/projects/inputplatform linux_warp.py):
        /// warps apply asynchronously via X11 with floor pixel coordinates (including outside-window
        /// targets without warning), report displacement deltas when unlocked, treat
        /// <c>CursorLockMode.Confined</c> as unconfined in Editor Play mode, and keep
        /// <c>CursorLockMode.Locked</c> centered with 1.0x <c>Mouse.current.delta</c> and 0.25x
        /// legacy <c>Input.mousePositionDelta</c>. Other platforms, Wayland, and other release
        /// families keep their prior unmeasured behaviour.</summary>
        internal static bool LinuxWarpCursorMeasured => OperatingSystem.IsLinux() && Family == ReleaseFamily.Unity6000_0;

        /// <summary>macOS 6000.0.71f1 IME parity (tests/projects/macime):
        /// Carbon TIS input-source selection, NSTextInputClient composition/commit/cancel,
        /// Input System IME events/commands, and main-thread enforcement. Other platforms and
        /// release families keep the prior unmeasured behavior.</summary>
        internal static bool MacImeMeasured => OperatingSystem.IsMacOS() && Family == ReleaseFamily.Unity6000_0;

        /// <summary>Linux X11 6000.0.71f1 IME parity (tests/projects/linuxime):
        /// main-thread enforcement on Input and GUIUtility IME accessors, silent unavailable
        /// batchmode/headless and X11 composition/selection state without warnings, per-Repaint
        /// GUIUtility.textFieldInput reset, and IMGUI/UI Toolkit text-field integration. Wayland
        /// and other release families keep the prior unmeasured behavior.</summary>
        internal static bool LinuxImeMeasured => OperatingSystem.IsLinux() && Family == ReleaseFamily.Unity6000_0;

        /// <summary>Whether IME accessors enforce main-thread checks (macOS and Linux 6000.0).</summary>
        internal static bool ImeMainThreadChecked => MacImeMeasured || LinuxImeMeasured;

        /// <summary>macOS Metal 6000.0.71f1 SparseTexture 16 KiB tile shapes,
        /// SystemInfo.GetTiledRenderTargetStorageSize, and GraphicsBuffer.LockBufferForWrite
        /// live-mirror GetData and BeginWrite assertions (tests/projects/metalsparse,
        /// tests/projects/srpmembers Reference/unity-6000.0.71f1/metal.jsonl). Other release
        /// families keep the prior unmeasured Metal fallbacks.</summary>
        internal static bool MetalSparseAndLockMeasured => Family == ReleaseFamily.Unity6000_0;

        // Property-editor window default measured by the defaultstate 6000.0.71f1 controls.
        internal const float PropertyEditorMinimumWidth = 275f;

        // Opaque stream ABI recorded by editorapi on 6000.0.71f1: 96 bytes, eight-byte alignment.
        // Payload production/access and other releases remain unsupported or unmeasured.
        internal const int ObjectChangeStreamStorageWords = 12;

        // The engine classes the Gizmos menu lists, with their AnnotationUtility flags (1 icon, 2
        // gizmo), measured on 6000.0.71f1 in a project with the default modules
        // (tests/projects/gameinterop annotation.builtin).
        internal static bool AnnotationTableMeasured => Family == ReleaseFamily.Unity6000_0;

        // The files a script's bake of the environment alone writes beside its scene
        // (LightingData.asset, ReflectionProbe-0.exr and their .meta files), and the 6000.0
        // LightingSettings.sampling fixed-to-Fixed behaviour, measured on 6000.0.71f1
        // (tests/projects/bakeenvironment written/, tests/projects/graphicsrest lm.mut.samplingAfterAuto).
        internal static bool BakeFilesMeasured => Family == ReleaseFamily.Unity6000_0;

        // Edit-mode Lightmapping.AdditionalBakeDelegate stepping, Lightmapping.Cancel() /
        // bakeCancelled ordering, and Lightmapping.GetLightingDataAssetForScene measured on
        // 6000.0.71f1 (tests/projects/lightmappinghooks).
        internal static bool LightmappingHooksMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>LightProbes runtime semantics measured on Unity 6000.0.71f1
        /// (tests/projects/lightprobes async-perscene.jsonl, creation-ownership.jsonl):
        /// TetrahedralizeAsync call-time snapshotting and EarlyUpdate.ExecuteMainThreadJobs
        /// completion, active-scene LightmapSettings.lightProbes lookup with global render-probe
        /// interpolation, null GetSharedLightProbesForScene for unbaked scenes,
        /// GetInstantiatedLightProbesForScene cloning, shared-object staging refcounting, and
        /// runtime &lt; 0.05 m duplicate-probe deduplication. Other families retain prior
        /// unmeasured paths.</summary>
        internal static bool LightProbesRuntimeMeasured => Family == ReleaseFamily.Unity6000_0;

        // Persistent asset instance IDs remembered across Resources.UnloadAsset (reload and
        // non-loading metadata queries) and forgotten on Object.DestroyImmediate(asset, true),
        // measured on 6000.0.71f1 (tests/projects/assetloaded).
        internal static bool PersistentAssetInstanceIdsMeasured => Family == ReleaseFamily.Unity6000_0;

        // Baked lightmapping LOD Group ray/shadow/bounce/sky visibility rules, measured on
        // 6000.0.71f1 (tests/projects/bakedbuffers Shapes and Lod). Other families keep the
        // pre-LOD unmeasured warning and omit LOD Group ray filtering.
        internal static bool BakedGiLodMeasured => Family == ReleaseFamily.Unity6000_0;

        // The documents the Editor writes for new objects and new scenes (a scene save's starting
        // point), measured on 6000.0.71f1 (tests/projects/scenesave defaults.unity).
        internal static bool NewObjectDocumentsMeasured => Family == ReleaseFamily.Unity6000_0;

        // Edits of assets read from their files dirty them and SaveAssets writes them (an imported
        // asset's stay dirty, unwritten), measured on 6000.0.71f1 (tests/projects/scenesave
        // native-saves). Elsewhere only assets made this session are dirtied and written.
        internal static bool ReadAssetSavesMeasured => Family == ReleaseFamily.Unity6000_0;

        // AnimationUtility.GetCurveBindings order for clips without m_EditorCurves (non-Transform
        // float curves in insertion/file order, then Transform rotation, Euler, position, scale
        // vector curves by kind and path order), AnimationClip.hasGenericRootTransform requiring
        // a compiled clip (false after SetCurve alone until loaded, played, or compiled by
        // AnimationUtility), serialized m_HasGenericRootTransform (AnimationClipFiles.GenericRoot)
        // updated on compile / kept across SetCurve / cleared by ClearCurves, and curve edits
        // resetting stored start/stop ranges (m_HasRange), measured on 6000.0.71f1
        // (tests/projects/scenesave clip-assets, native-saves; tests/projects/animclipsaves).
        internal static bool ClipBindingsAndGenericRootMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>A Single sprite's first import: the Editor gives a sprite without an ID its ID
        /// and writes its .meta without NPOT scaling, and a sprite's NPOT scaling reads as none
        /// (tests/projects/spritemeta on Unity 6000.0.71f1). Other releases keep the .meta as it
        /// is and read the scaling it holds (unmeasured).</summary>
        internal static bool SpriteFirstImportMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>A .meta naming a ScriptedImporter that neither imports the file's extension nor
        /// is set as an override: the extension's own importer imports the file
        /// (tests/projects/importselfload on Unity 6000.0.71f1). Other releases use the .meta's
        /// importer (unmeasured).</summary>
        internal static bool ScriptedImporterSelectionMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Built-in UI Toolkit ScriptedImporter classes (StyleSheetImporter for .uss,
        /// ThemeStyleSheetImporter for .tss, UIElementsViewImporter for .uxml), their
        /// AssetDatabase importer queries, disableValidation suppression, and ScriptedImporter
        /// .meta section replacement on open/override/labels, measured on Unity 6000.0.71f1
        /// (tests/projects/importerpick, tests/projects/scenesave label-metas,
        /// tests/projects/uitkimporters). Other releases keep the unmeasured behaviour.</summary>
        internal static bool UiToolkitScriptedImportersMeasured => Family == ReleaseFamily.Unity6000_0;

        // The default texture platform binding and legacy alpha receiver are measured in
        // tests/projects/textureplatformnames on Unity 6000.0.71f1.
        internal const string TextureImporterLegacyBindingsFamily = "6000.0";
        internal static bool TextureImporterLegacyBindingsMeasured => Family == ReleaseFamily.Unity6000_0;

        // A rename of an asset, a texture's sampler settings and Texture2D.Reinitialize are edits
        // that dirty it, measured on 6000.0.71f1 (tests/projects/tmpatlas op.*). Elsewhere they
        // leave it clean, as before.
        internal static bool AssetEditsMeasured => Family == ReleaseFamily.Unity6000_0;

        // Texture2D.Reinitialize with a TextureFormat: an sRGB texture stays sRGB only in a Linear
        // project (linear in a Gamma one), a linear one stays linear, measured on 6000.0.71f1
        // (tests/projects/tmpatlas Gamma and Linear op.Reinit*.isDataSRGB). Elsewhere the texture
        // keeps its colour space.
        internal static bool ReinitializeFormatColorSpaceMeasured => Family == ReleaseFamily.Unity6000_0;

        // The Editor's quit callbacks, measured on 6000.0.71f1 (tests/projects/tmpatlas quit.*): leaving
        // Play mode raises Application.quitting between ExitingPlayMode and EnteredEditMode; the
        // Editor's exit raises EditorApplication.quitting in Edit mode, before the dirty assets are
        // saved, and no Application.quitting. Elsewhere Application.quitting is raised as Unbound's
        // session ends and EditorApplication.quitting is not.
        internal static bool QuitCallbacksMeasured => Family == ReleaseFamily.Unity6000_0;

        // Entering Play mode with Enter Play Mode Options that keep the domain or the scene,
        // measured on 6000.0.71f1 (tests/projects/scenereloadoff): the start scene is open in Edit
        // mode first (its [ExecuteAlways] scripts awake there); with the scene kept, its objects
        // play without a reload (OnDisable in Edit mode, OnEnable in Play mode, no second Awake, no
        // sceneLoaded); with the domain kept and the scene reloaded, the Edit-mode objects are
        // destroyed before the reload. Elsewhere the start scene loads in Play mode, as before.
        internal static bool EnterPlayModeEditStartMeasured => Family == ReleaseFamily.Unity6000_0;

        // Direct Play isolates the Edit domain's startup import from the Play domain by reloading
        // into a fresh domain when Enter Play Mode Options reload the domain (measured on
        // 6000.0.71f1, tests/projects/startupeditorupdates). Other families keep the single domain
        // as before (unmeasured).
        internal static bool StartupImportDomainReloadMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>The build facts InternalEditorUtility reports (GetUnityBuildBranch,
        /// GetUnityRevision, GetUnityVersionDate, GetUnityDisplayVersionVerbose, GetUnityProductName,
        /// GetUnityCopyright), measured on 6000.0.71f1 and answered by every release of its family
        /// (tests/projects/editorinternals version.*); null for a family without them. They are the
        /// measured build's own identity (its branch names that release, its date and copyright are
        /// its own), not values derived for each patch.</summary>
        internal static EditorBuildFacts EditorBuild => Family == ReleaseFamily.Unity6000_0 ? s_EditorBuild6000_0 : null;

        static readonly EditorBuildFacts s_EditorBuild6000_0 = new EditorBuildFacts(
            "6000.0/respin/6000.0.71f1-8308b6469260", 9468866, 1773651634, "8720.19091", "Unity 6.0",
            "(c) 2005-2026 Unity Technologies. All rights reserved.");

        /// <summary>A release's build facts; <see cref="VerboseBuild"/> follows the release in
        /// GetUnityDisplayVersionVerbose.</summary>
        internal sealed record EditorBuildFacts(string Branch, int Revision, int Date, string VerboseBuild, string ProductName, string Copyright);

        // Build identity and versions saved through PlayerSettings (scenesave, build-identity).
        internal static bool ProjectBuildIdentityMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>AssetPostprocessor callbacks, ordering (OnPreprocessAnimation after hierarchy
        /// callbacks and animated user properties), CameraDescription/LightDescription, animated
        /// user properties, Texture2DArray/Texture3D postprocessors, OnPreprocessAsset on
        /// native/folder/font/shader/package-manifest assets, and .meta persistence of preprocessor
        /// edits, measured on Unity 6000.0.71f1 (tests/projects/assetpostprocessors2). Other
        /// release families keep the prior unmeasured paths.</summary>
        internal const string AssetPostprocessorParityFamily = "6000.0";
        internal static bool AssetPostprocessorParityMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>SpeedTreeImporter property setters, OnPreprocessSpeedTree edit persistence and
        /// application, and corrupt SpeedTree 7 (.spm) DefaultAsset fallback, measured on Unity
        /// 6000.0.71f1 (tests/projects/speedtree7 profile synthetic). Other release families keep
        /// the prior unmeasured behaviour.</summary>
        internal static bool SpeedTreeImporterEditsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Yield wrapper marshalling and pointer ownership (Coroutine m_Ptr handle lifetime,
        /// cross-behaviour StopCoroutine(Coroutine), immediate continuation on finished/stopped/completed
        /// Coroutine yields, bare AsyncOperation one-frame yield, and WaitUntil/WaitWhile timeout
        /// validation and expiry), measured on 6000.0.71f1 (tests/projects/yieldmarshalling). Other
        /// release families retain the earlier coroutine and timeout fallbacks.</summary>
        internal static bool YieldWrapperMarshallingMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>EditorSettings ETC texture compressor serialized offsets (+1 for Fast/Normal,
        /// +3 for Best) and preset helpers measured on 6000.0.71f1 (tests/projects/editorsettings
        /// es.etc.*). Other release families are unmeasured.</summary>
        internal static bool EditorSettingsEtcOffsetsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Per-platform PlayerSettings defaults (default scripting backend, managed stripping
        /// level, architecture, static/dynamic batching, graphics jobs, default graphics APIs, and
        /// Android minimum target API level) measured on Unity 6000.0.71f1
        /// (tests/projects/playersettingsrest). Other families emit an unmeasured warning on fallback reads.</summary>
        internal static bool PlayerSettingsDefaultsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>EditorUserBuildSettings, EditorUserSettings, and BuildPipeline target/group name
        /// mappings and defaults measured on Unity 6000.0.71f1
        /// (tests/projects/editoruserbuildsettings). Other families keep reporting Stubs.NotImplemented.</summary>
        internal static bool EditorUserBuildSettingsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>UnityEditor.Json, BuildTargetConverter, PostprocessBuildPlayer boot-config/manifest
        /// helpers, EditorBuildSettings internal scene-list helpers, and EditorUtility path/state helpers
        /// measured on Unity 6000.0.71f1 (tests/projects/editorjsonbuild). Other families keep reporting
        /// Stubs.NotImplemented.</summary>
        internal static bool EditorJsonBuildHelpersMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>EditorGUIUtility helpers (TextContent, TempContent overloads, GetFlowLayoutedRects,
        /// GetIconPathFromAttribute, GetBasicTextureStyle, LookLikeControls/Inspector, DragZoneRect,
        /// RGBToHSV/HSVToRGB, GetCenteredWindowPosition, GetMainWindowPosition, skinIndex/Internal_SwitchSkin,
        /// GetHyperlinkColorForSkin, comparisonViewMode, leftMarginCoord, gesture EventTypes,
        /// BeginPropertyCallback, contextualPropertyMenu, GetObjectNameWithInfo) and EditorPrefs
        /// Sync/onValueWasUpdated measured on Unity 6000.0.71f1 (tests/projects/editorguiprefs).
        /// Other families keep reporting Stubs.NotImplemented.</summary>
        internal static bool EditorGuiPrefsHelpersMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Selection metadata/setters/events/modes (SetSelectionWithActiveObject,
        /// SetSelectionWithActiveInstanceID, SetFullSelection, SetFullSelectionByID, SetSelection,
        /// UpdateSelectionMetaData, dataModeHint, activeContextInstanceID, postProcessSelectionMetadata,
        /// selectedObjectWasDestroyed, nonSelectedObjectWasDestroyed, GetObjectsMode, assetGUIDsDeepSelection)
        /// and EditorApplication callback/query/obsolete-scene helpers measured on Unity 6000.0.71f1
        /// (tests/projects/editorappselection). Other families keep reporting Stubs.NotImplemented or
        /// retain their pre-measurement behavior.</summary>
        internal static bool EditorAppSelectionHelpersMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>VersionControlSettings.mode validation and persistence, EditorSettings unified
        /// enterPlayModeOptionsEnabled/enterPlayModeOptions and persistence after leaving Play mode,
        /// and PlayerSettings runInBackground/defaultScreenWidth/defaultScreenHeight/allowUnsafeCode/
        /// stripEngineCode persistence measured on Unity 6000.0.71f1
        /// (tests/projects/scenesave settings-persistence and settings-persistence-play).</summary>
        internal static bool SettingsPersistenceMeasured => Family == ReleaseFamily.Unity6000_0;

        // An importer's SerializedObject over its native type tree, measured on 6000.0.71f1
        // (tests/projects/importerserialized). Elsewhere it reflects over the managed importer.
        internal static bool ImporterTypeTreesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>SerializedProperty .Array container depth/visibility, ArraySize type name,
        /// arrayElementType across field/.Array/.Array.size, C# primitive type names, string UTF-8
        /// char array children, PPtr hidden file/path ID children, hidden array propagation, and
        /// built-in array fields measured on 6000.0.71f1 (tests/projects/serializedarray). Other
        /// release families keep the previous behaviour.</summary>
        internal static bool SerializedPropertyArrayMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Tracker module AudioClip (.mod/.xm/.s3m/.it) lifecycle and download diagnostics
        /// measured on 6000.0.71f1 (tests/projects/audiotracker): synchronous load with warning on
        /// loadInBackground, CompressedInMemory GetData/SetData rejection, compressed download
        /// GetData rejection, and rejecting realtime streaming downloads of tracker files.</summary>
        internal static bool TrackerAudioMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>UnityEngine.Microphone native recording length boundary (lengthSec == 3600
        /// logs an error and returns null instead of throwing) and clip-destruction/reset stop
        /// semantics measured on 6000.0.71f1 (tests/projects/audiomic).</summary>
        internal static bool MicrophoneMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>First-use validation by the shader's editor: of model materials with built-in
        /// shader editors (tests/projects/modelimport, BuiltinBlend) and of loaded material assets
        /// with any editor (tests/projects/urpwrites, materialvalidation). The same measurements
        /// cover Autodesk Interactive's validation rules.</summary>
        internal static bool DeferredMaterialValidationMeasured => Family == ReleaseFamily.Unity6000_0;

        // The memory AnimationUtility.GetAnimationClipStats reports for a compiled clip: its fixed
        // part and the bytes of a curve, a constant, a streamed key time and a streamed key,
        // measured on 6000.0.71f1 (tests/projects/animatorapi stats.*). Elsewhere the same sum is
        // answered and said to be unmeasured.
        internal static bool CompiledClipSizeMeasured => Family == ReleaseFamily.Unity6000_0;
        internal static readonly (int ClassId, int Flags)[] BuiltinAnnotations = { (20, 3), (41, 2), (58, 2), (59, 2), (60, 2), (61, 2), (64, 2), (65, 2), (66, 2), (68, 2), (70, 2), (82, 3), (95, 2), (108, 3), (111, 2), (119, 3), (123, 1), (135, 2), (136, 2), (137, 2), (143, 2), (144, 2), (145, 2), (146, 2), (153, 2), (167, 2), (182, 3), (183, 2), (192, 2), (193, 2), (195, 2), (198, 1), (205, 2), (208, 2), (215, 3), (220, 1), (223, 2), (224, 2), (231, 2), (232, 2), (233, 2), (234, 2), (235, 2), (251, 2), (253, 2), (254, 2), (255, 2), (256, 2), (257, 2), (259, 3), (330, 3), (19719996, 2), (156049354, 2), (893571522, 2), (2083052967, 3) };

        /// <summary>Editor name lookup uses the class table measured for the release's family
        /// (exactly its measured release's): another family's table must not supply its answers.</summary>
        internal static System.Collections.Generic.SortedDictionary<int, ClassCoverage.UnityClass> EditorClassTable(string release)
            => ClassCoverage.UnityTable(MeasuredRelease(FamilyOf(release)), exact: true)
                ?? throw new NotSupportedException("UnityType metadata has not been measured for Unity " + release + ": it is measured only for " + MeasuredFamilies + ".");

        /// <summary>Managed argument and cast messages measured by editortuples and editorapi on
        /// 6000.0.71f1. Other releases retain their previous unmeasured runtime messages.</summary>
        internal static bool EditorManagedResourceErrors => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Play/Pause/Step menu availability in Play mode, editorapi 6000.0.71f1.
        /// Other lifecycle phases and releases remain unsupported.</summary>
        internal static bool EditorPlayMenusMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Built-in Editor menu execution and override precedence (GameObject creation,
        /// Edit/Undo/Redo/Play/Pause/Step and key-window commands, Assets/Refresh, File/Save and
        /// Save Project), ObjectChangeEvents payload parity (MoveGameObjectToScene, complete/hierarchy
        /// undo registrations, asset create/destroy events, stream exceptions), PlayerConnection and
        /// EditorConnection callbacks/BlockUntilRecvMsg/connectionNative, and VersionControl.Provider
        /// offline/no-provider task parity measured on Unity 6000.0.71f1
        /// (tests/projects/editormenusevents). Other release families keep prior unmeasured fallbacks.</summary>
        internal const string EditorMenusEventsFamily = "6000.0";
        internal static bool EditorMenusEventsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Pause changes also notify in Edit mode (tests/projects/mppmclones,
        /// Unity 6000.0.71f1). Other families retain Play-mode-only notifications.</summary>
        internal static bool EditorPauseEventsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Multiplayer Play Mode virtual editors retain their Edit session across Play.
        /// The virtual-player workflow is measured on Unity 6000.0.71f1 with MPPM 1.5.0.</summary>
        internal static bool VirtualPlayerPlayModeMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Loaded dependent prefabs reload in place from disk when a held prefab is saved,
        /// preserving surviving object identities and clearing stale refusal (measured on 6000.0.71f1:
        /// tests/projects/prefabreload, tests/projects/scenesave). Other release families keep the
        /// previous in-place refresh with loud stale refusal.</summary>
        internal static bool DependentPrefabReloadMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Structural prefab saves measured on Unity 6000.0.71f1
        /// (tests/projects/prefabstructuralsaves): variants of instances holding nested prefab
        /// instances or removed GameObjects, missing-prefab validation and in-session fallback,
        /// SaveAsPrefabAsset overwriting existing prefabs with instances or other contents,
        /// SaveAsPrefabAssetAndConnect over existing prefabs and of instances or contents, and
        /// dependent prefab reload while LoadPrefabContents is open. Other release families retain
        /// the earlier refusals.</summary>
        internal static bool PrefabStructuralSavesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Service-owned preference retention measured by editorservices and analyticssession on 6000.0.71f1.
        /// Other releases keep their previous complete DeleteAll behavior, unmeasured.</summary>
        internal static bool ServicePreferencesPreserved => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Material scalar validation measured by assetadapters on 6000.0.71f1.
        /// Other releases retain the previous, unmeasured value storage.</summary>
        internal static bool PhysicsMaterialValuesMeasured => Family == ReleaseFamily.Unity6000_0;
        // Attribute URL observed by attributeinheritance on 6000.0.71f1.
        internal static string RayTracingShaderHelpURL => Family == ReleaseFamily.Unity6000_0
            ? "https://docs.unity3d.com//6000.0/Documentation/ScriptReference/Rendering.RayTracingShader.html"
            : throw new NotSupportedException("RayTracingShader help URL has not been measured for this Unity release.");
        /// <summary>Drag boundary events reach ancestor trickle callbacks in uitkruntime on
        /// 6000.0.71f1. Other releases use the documented target-only propagation, unmeasured here.</summary>
        internal static bool DragBoundaryEventsTrickle => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Pointer angle conversion and lazy reads measured by defaultstate on 6000.0.71f1.
        /// Other releases retain their previous independent angle values.</summary>
        internal static bool PointerAnglesMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>JSON string transfer measured by defaultstate on 6000.0.71f1.
        /// Other releases retain their previous embedded-null handling.</summary>
        internal static bool JsonStringTransferMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>JsonUtility's number text and how it reads numbers are measured for the
        /// 6000.0 family (tests/projects/builtinserial `json.numbers*`: <see cref="JsonNumbers"/>);
        /// other families keep the earlier handling, the shortest text that reads back and the
        /// nearest double.</summary>
        internal static bool JsonNumberTextMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>The USS importer checks values against the release's property syntaxes and the
        /// style pass checks var() substitutions against them (measured for the 6000.0 family:
        /// tests/projects/ussvalidation); other families get no importer check and keep the earlier
        /// colour check of var() values, unmeasured.</summary>
        internal static bool UssValuesValidated => Family == ReleaseFamily.Unity6000_0;
        /// <summary>UxmlSerializedData metadata helpers measured by tests/projects/uxmlserializeddata
        /// on 6000.0.71f1: UxmlObjectReferenceAttribute(string) rejects the literal "null" (the
        /// two-argument overload accepts it) and UxmlAttributeNames normalizes a null obsoleteNames
        /// array to an empty array. Other families retain their unmeasured constructor values.</summary>
        internal static bool UxmlSerializedDataMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>UI Toolkit layout pixel-grid rounding measured on 6000.0.71f1
        /// (tests/projects/uitkpercent pixelRound.*): single-precision scaling and 0.001f tie/grid
        /// epsilon. Other families retain standard double-precision Yoga pixel rounding.</summary>
        internal static bool UIToolkitPixelRoundingMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>UI Toolkit EnumField, MinMaxSlider, ContextualMenuManipulator, DropdownMenu and
        /// EditorWindow ContextualMenuManager behaviour measured on 6000.0.71f1
        /// (tests/projects/uitkruntimecontrols). Other families retain the earlier unmeasured fallbacks.</summary>
        internal static bool UitkRuntimeControlsMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Uncreated object wrappers measured by defaultstate on 6000.0.71f1.
        /// Other releases retain their previous unmeasured wrapper state.</summary>
        internal static bool UncreatedObjectWrappersMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Removed window settings measured by defaultstate on 6000.0.71f1.
        /// Other releases retain their previous unmeasured setting storage.</summary>
        internal static bool RemovedEditorSettingsMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Managed constructor defaults measured by defaultstate on 6000.0.71f1.
        /// Other releases retain their previous, unmeasured initialization.</summary>
        internal static bool DefaultConstructorStateMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Local file response status measured by defaultstate on 6000.0.71f1.
        /// Other releases retain their previous, unmeasured status reporting.</summary>
        internal static bool LocalFileRequestStatusMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Collider-owned material copies measured by defaultstate on 6000.0.71f1.
        /// Other releases retain the previous, unmeasured reuse across colliders.</summary>
        internal static bool PhysicsMaterialInstancesMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Removed query settings ignore writes in the defaultstate 6000.0.71f1 reference.
        /// Other releases retain their previous, unmeasured per-command storage.</summary>
        internal static bool RemovedPhysicsSettingsMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Invalid 3D callback payload access measured by defaultstate on 6000.0.71f1.
        /// Other releases retain the previous, unmeasured null fallback.</summary>
        internal static bool PhysicsCallbackPayloadsMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>A scene loaded from a scene asset keeps its local physics scenes valid and
        /// empty after its unload (Simulate does nothing, queries find nothing), where a created
        /// scene's become invalid: measured by localphysics on 6000.0.71f1 (loaded.*, stale.*).
        /// Other releases follow the documented lifetime ("the same as the Scene") for both.</summary>
        internal static bool LoadedScenePhysicsOutlivesUnload => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Joint-drive input ranges measured by defaultstate on 6000.0.71f1.
        /// Other releases retain their previous, unmeasured stored drive values.</summary>
        internal static bool PhysicsJointDrivesMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Core articulation trees measured on the 6000.0 family.</summary>
        internal static bool ArticulationPhysicsMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Removed reverb settings and warnings measured by defaultstate on 6000.0.71f1.
        /// Other releases retain the previous, unmeasured stub response.</summary>
        internal static bool RemovedAudioSettingsMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Particle module properties without an owner, measured by defaultstate on 6000.0.71f1.
        /// Other releases retain their previous unmeasured missing-owner behavior.</summary>
        internal static bool ParticleModuleHandlesMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Removed particle members reject access in the defaultstate 6000.0.71f1 reference.
        /// Other releases retain their previous unmeasured compatibility paths.</summary>
        internal static bool RemovedParticleMembersMeasured => Family == ReleaseFamily.Unity6000_0;
        // Shared result code of Unity exception constructors in the defaultstate 6000.0.71f1 reference.
        internal const int UnityExceptionResult = -2147467261;
        /// <summary>Refresh-rate fractions, invalid-rate ordering and rounded integer conversion,
        /// measured by defaultstate on 6000.0.71f1. Other releases keep their unmeasured previous rules.</summary>
        internal static bool RefreshRateFractionsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>The errors of scene loads the build list cannot serve, measured by apierrors
        /// on 6000.0.71f1: the build profile wording, and an empty name or a negative index with
        /// their own error. Other releases keep the earlier build settings texts (releases before
        /// Unity 6 have no build profiles; later ones are not measured).</summary>
        internal static bool SceneLoadErrorsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Component factory eligibility measured by defaultstate on 6000.0.71f1.
        /// Other releases retain their previous, unmeasured creation rules.</summary>
        internal static bool ComponentFactoryEligibilityMeasured => Family == ReleaseFamily.Unity6000_0;
        internal static bool NativeComponentIsAbstract(Type type) => ComponentFactoryEligibilityMeasured
            && (type == typeof(UnityEngine.Behaviour) || type == typeof(UnityEngine.Renderer)
                || type == typeof(UnityEngine.Collider2D) || type == typeof(UnityEngine.Joint2D)
                || type == typeof(UnityEngine.AnchoredJoint2D) || type == typeof(UnityEngine.Effector2D)
                || type == typeof(UnityEngine.PhysicsUpdateBehaviour2D)
                || type == typeof(UnityEngine.Collider) || type == typeof(UnityEngine.Joint)
                || type == typeof(UnityEngine.AudioBehaviour) || type == typeof(UnityEngine.GridLayout));

        /// <summary>The engine component types a GameObject holds only one of, refused on a second
        /// add with "such a component is already added" (Unity 6000.0.71f1,
        /// tests/projects/uniquecomponents); other releases keep the earlier rule (no such
        /// refusal, unmeasured).</summary>
        internal static bool NativeComponentIsUnique(Type type) => ComponentFactoryEligibilityMeasured
            && UniqueNativeComponents.Contains(type);

        /// <summary>The table's engine types, resolved once.</summary>
        static System.Collections.Generic.HashSet<Type> s_UniqueNativeComponentTypes;

        static System.Collections.Generic.HashSet<Type> UniqueNativeComponents
        {
            get
            {
                if (s_UniqueNativeComponentTypes != null) return s_UniqueNativeComponentTypes;
                var types = new System.Collections.Generic.HashSet<Type>();
                var engine = typeof(UnityEngine.Object).Assembly;
                foreach (var name in s_UniqueNativeComponentNames)
                    if (engine.GetType(name) is Type type) types.Add(type);
                return s_UniqueNativeComponentTypes = types;
            }
        }

        static readonly string[] s_UniqueNativeComponentNames =
        {
            "UnityEngine.AI.NavMeshAgent", "UnityEngine.AI.NavMeshObstacle", "UnityEngine.Animation",
            "UnityEngine.Animations.AimConstraint", "UnityEngine.Animations.LookAtConstraint",
            "UnityEngine.Animations.ParentConstraint", "UnityEngine.Animations.PositionConstraint",
            "UnityEngine.Animations.RotationConstraint", "UnityEngine.Animations.ScaleConstraint",
            "UnityEngine.Animator", "UnityEngine.ArticulationBody", "UnityEngine.AudioListener",
            "UnityEngine.AudioReverbZone", "UnityEngine.BillboardRenderer", "UnityEngine.Camera",
            "UnityEngine.Canvas", "UnityEngine.CanvasGroup", "UnityEngine.CanvasRenderer",
            "UnityEngine.CharacterController", "UnityEngine.Cloth", "UnityEngine.CompositeCollider2D",
            "UnityEngine.ConstantForce", "UnityEngine.FlareLayer", "UnityEngine.Grid", "UnityEngine.LODGroup",
            "UnityEngine.LensFlare", "UnityEngine.Light", "UnityEngine.LightProbeGroup",
            "UnityEngine.LightProbeProxyVolume", "UnityEngine.LineRenderer", "UnityEngine.MeshFilter",
            "UnityEngine.MeshRenderer", "UnityEngine.OcclusionArea", "UnityEngine.OcclusionPortal",
            "UnityEngine.ParticleSystem", "UnityEngine.ParticleSystemForceField",
            "UnityEngine.ParticleSystemRenderer", "UnityEngine.Playables.PlayableDirector",
            "UnityEngine.Projector", "UnityEngine.ReflectionProbe", "UnityEngine.Rendering.SortingGroup",
            "UnityEngine.Rigidbody", "UnityEngine.Rigidbody2D", "UnityEngine.SkinnedMeshRenderer",
            "UnityEngine.SpriteMask", "UnityEngine.SpriteRenderer", "UnityEngine.StreamingController",
            "UnityEngine.Terrain", "UnityEngine.TerrainCollider", "UnityEngine.TextMesh",
            "UnityEngine.Tilemaps.Tilemap", "UnityEngine.Tilemaps.TilemapCollider2D",
            "UnityEngine.Tilemaps.TilemapRenderer", "UnityEngine.TrailRenderer", "UnityEngine.Tree",
            "UnityEngine.U2D.SpriteShapeRenderer", "UnityEngine.UIElements.UIRenderer",
            "UnityEngine.VFX.VFXRenderer", "UnityEngine.VFX.VisualEffect", "UnityEngine.WheelCollider",
            "UnityEngine.WindZone"
        };

        /// <summary>Engine object types whose parameterless constructor the release hides:
        /// ObjectFactory.CreateInstance refuses them (Unity 6000.0.71f1, tests/projects/factoryinstances);
        /// other releases decide by Unbound's constructors (unmeasured).</summary>
        internal static bool FactoryRefusesEngineType(Type type) => ComponentFactoryEligibilityMeasured
            && type.FullName != null && s_FactoryHiddenConstructors.Contains(type.FullName);

        /// <summary>Engine types whose native class the release no longer has: ObjectFactory says
        /// they are not valid object types (Unity 6000.0.71f1, tests/projects/factoryinstances).</summary>
        internal static bool FactoryInvalidEngineType(Type type) => ComponentFactoryEligibilityMeasured
            && (type.FullName == "UnityEngine.MovieTexture" || type.FullName == "UnityEngine.ProceduralMaterial" || type.FullName == "UnityEngine.ProceduralTexture");

        static readonly System.Collections.Generic.HashSet<string> s_FactoryHiddenConstructors = new System.Collections.Generic.HashSet<string>(StringComparer.Ordinal)
        {
            "UnityEditor.Animations.AnimatorTransitionBase", "UnityEditor.BrokenPrefabAsset",
            "UnityEditor.Build.Reporting.BuildReport", "UnityEditor.DefaultAsset",
            "UnityEditor.EditorBuildSettings", "UnityEditor.EditorSettings", "UnityEditor.EditorUserBuildSettings",
            "UnityEditor.EditorUserSettings", "UnityEditor.LightingDataAsset", "UnityEditor.PlayerSettings",
            "UnityEditor.SceneAsset", "UnityEditor.VersionControlSettings",
            "UnityEditorInternal.AssemblyDefinitionAsset", "UnityEditorInternal.AssemblyDefinitionReferenceAsset",
            "UnityEditorInternal.PackageManifest", "UnityEngine.AssetBundle", "UnityEngine.AssetBundleManifest",
            "UnityEngine.Audio.AudioMixerGroup", "UnityEngine.Audio.AudioMixerSnapshot", "UnityEngine.AudioClip",
            "UnityEngine.Avatar", "UnityEngine.ComputeShader", "UnityEngine.LightProbes",
            "UnityEngine.LightmapSettings", "UnityEngine.Motion", "UnityEngine.QualitySettings",
            "UnityEngine.RenderSettings", "UnityEngine.RenderTexture", "UnityEngine.Rendering.GraphicsSettings",
            "UnityEngine.Rendering.RayTracingShader", "UnityEngine.Shader", "UnityEngine.Sprite",
            "UnityEngine.Texture", "UnityEngine.Video.VideoClip"
        };

        /// <summary>Runtime compressed channel formats and readback controls measured by
        /// tests/projects/texturecompression on 6000.0.71f1. Other releases keep their previous formats.</summary>
        internal static bool RuntimeTextureCompressionMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Texture2D resize storage and unreadable-input handling, measured by textureresizememory.</summary>
        internal static bool TextureResizeMemoryMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Texture2D constructor block alignment measured by texturecreationerrors.
        /// Other release families keep their previous unmeasured constructor behavior.</summary>
        internal static bool TextureBlockSizeDiagnosticsMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>The null Transform message of Pose.GetTransformedBy in coreapis on 6000.0.71f1.
        /// Other releases keep the previous runtime exception.</summary>
        internal static bool PoseNullTransformMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Runtime NavMesh one-cell region merging, measured by tests/projects/navmesh
        /// on 6000.0.71f1. Other releases retain the previous, unmeasured zero-cell threshold.</summary>
        internal static bool NavMeshRegionMergingMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Neighbour candidates cover the radius and predicted travel; nonfinite
        /// radius and velocity assignments are rejected. Measured by tests/projects/navmesh
        /// and avoidance on 6000.0.71f1. Other releases retain the previous, unmeasured
        /// point insertion and input handling.</summary>
        internal static bool NavMeshPredictionBoundsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Local heading, the movement threshold and up-axis alignment, measured by
        /// tests/projects/navlinks on 6000.0.71f1. Other releases retain the previous,
        /// unmeasured quaternion interpolation.</summary>
        internal static bool NavMeshOrientationMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>The current corridor reports its endpoint independently of hasPath; hasPath and
        /// steeringTarget report the corners found after each step, the corridor's length and the
        /// link state. Measured by tests/projects/navlinks and navmesh on 6000.0.71f1. Other
        /// releases retain the previous, unmeasured arrival-dependent reports.</summary>
        internal static bool NavMeshCorridorReportingMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Assigning a path or changing the destination while a request is pending, and
        /// searches that exceed the update's budget (Unity 6000.0.71f1, tests/projects/navlinks
        /// pending-assignment).</summary>
        internal static bool NavMeshPathAssignmentMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>A move that leaves the corridor's first polygons joins the polygon it reaches to
        /// the furthest corridor polygon it borders, measured by tests/projects/avoidance `corners`
        /// on 6000.0.71f1. Other releases retain Detour's merge alone, unmeasured.</summary>
        internal static bool NavMeshCorridorJoinMeasured => Family == ReleaseFamily.Unity6000_0;
        // Retain the surviving ground route when carving opens part of a running corridor.
        internal static bool NavMeshCarvingCorridorMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Stopping distance selects planned speed before braking, measured by
        /// tests/projects/navlinks on 6000.0.71f1. Other releases retain their previous,
        /// unmeasured immediate stop.</summary>
        internal static bool NavMeshStoppingDistanceMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>A runtime point link's start and end each attach to the one polygon nearest to
        /// them among all the agent type's NavMesh data (within the agent type's climb), measured by
        /// tests/projects/navpath `--profile layers` on 6000.0.71f1. Other releases keep attaching
        /// to every tile over them, unmeasured.</summary>
        internal static bool NavMeshLinkBindingMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Point link endpoints project to a detail triangle before straight-path reporting.
        /// Measured on Unity 6000.0.71f1 by the navlinks point projection controls.</summary>
        internal static bool NavMeshPointLinkProjectionMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Straight paths keep points that are not exactly equal (a path's end 1e-7 m from
        /// its start is a second corner), measured by tests/projects/navarrival `query.*` on
        /// 6000.0.71f1. Other releases retain Detour's colocation threshold, unmeasured.</summary>
        internal static bool NavMeshStraightPathExactMergeMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>A braking agent arrives on the step that leaves at most
        /// <see cref="NavMeshBrakingArrivalDistance"/> to the end, measured by tests/projects/navarrival
        /// `lane.*` on 6000.0.71f1 (0.0000992 arrives, 0.000131 keeps moving). Other releases
        /// retain the previous, unmeasured arrival within a millimetre before the step.</summary>
        internal static bool NavMeshBrakingArrivalMeasured => Family == ReleaseFamily.Unity6000_0;

        internal const float NavMeshBrakingArrivalDistance = 1e-4f;

        /// <summary>Braking prepares and reports the next velocity from the steering plan,
        /// measured by tests/projects/navbaked on 6000.0.71f1. Other releases retain
        /// their previous, unmeasured use of the avoidance sample while braking.</summary>
        internal static bool NavMeshBrakingPlanMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>An arrived agent retains its destination request and resumes it when moved
        /// away, measured by tests/projects/navlinks on 6000.0.71f1. Other releases retain the
        /// previous, unmeasured cancellation of the completed request.</summary>
        internal static bool NavMeshDestinationRetentionMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>A surface move without a destination renews the standing corridor's endpoint
        /// and stale version, measured by tests/projects/navlinks on 6000.0.71f1. Other releases
        /// retain the previous, unmeasured corridor and staleness until the next update.</summary>
        internal static bool NavMeshIdleMoveMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Queries that use the agent position synchronize coupled transforms first.
        /// This can refresh a standing corridor's staleness (navlinks, Unity 6000.0.71f1).</summary>
        internal static bool NavMeshAgentQuerySyncMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Area changes invalidate reported routes, including one followed during
        /// a new request (navlinks, Unity 6000.0.71f1).</summary>
        internal static bool NavMeshAreaStalenessMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Agent overlap resolution uses the full offset before projecting the corrected
        /// positions onto the NavMesh (navlinks, Unity 6000.0.71f1).</summary>
        internal static bool NavMeshAgentOverlap3DMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Only other agents contribute to separation steering. Obstacles still affect
        /// predicted and actual collisions (navpath, Unity 6000.0.71f1).</summary>
        internal static bool NavMeshObstacleSeparationMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Capsule and oriented-box obstacles use their center and horizontal extents for
        /// neighbour admission, clip their shaft or box outline against the agent's height for
        /// contact (with clamped hull-edge endpoints resolving contact along X from the wedge
        /// cross product), and add padded moving segments and endpoint/vertex circles to velocity
        /// sampling (navpath obstacle-separation and obstacle-shapes, Unity 6000.0.71f1);
        /// unmeasured releases keep a plain circle for capsules and a circle cover for boxes.</summary>
        internal static bool NavMeshObstacleShapesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Starting an off-mesh link traversal uses the straight-path corner where the
        /// agent entered the link as the traversal's start position (navpath link.wide, Unity
        /// 6000.0.71f1). Other release families keep the start point returned by
        /// MoveOverOffmeshConnection.</summary>
        internal static bool NavMeshLinkEntryCornerMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Straight-path funnel construction runs in the local frame of the current apex
        /// polygon's surface (world space on off-mesh connections and unmoved surfaces),
        /// transforming each newly emitted apex in the previous apex's frame before advancing the
        /// apex polygon (navpath place.links, Unity 6000.0.71f1). Other release families keep a
        /// world-space funnel.</summary>
        internal static bool NavMeshStraightPathApexFrameMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Straight-ray cost queries accumulate each polygon's ray fraction times its
        /// area cost and multiply by the full ray length once at the end (avoidance corners, Unity
        /// 6000.0.71f1). Other release families keep per-polygon segment distance sums.</summary>
        internal static bool NavMeshRaycastFractionalCostMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Movement constrained to a NavMesh wall uses a weighted sum of the edge's
        /// endpoints (navlinks wall movement, Unity 6000.0.71f1).</summary>
        internal static bool NavMeshWallProjectionMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Detail surface height uses dot-product barycentric weights with a small edge
        /// tolerance (navmesh surface height, Unity 6000.0.71f1).</summary>
        internal static bool NavMeshDotProductHeightMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Enabling an agent starts its reported velocity at zero, measured by
        /// tests/projects/navlinks on 6000.0.71f1. Other releases retain the previous,
        /// unmeasured velocity report until the next update.</summary>
        internal static bool NavMeshEnableVelocityMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Link activation updates query access immediately and invalidates an agent's
        /// corridor at its next update (Unity 6000.0.71f1, tests/projects/navlinks). Other releases
        /// retain the previous immediate mesh rebuild.</summary>
        internal static bool NavMeshLinkActivationMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Script code evaluates float32 expressions with double intermediates and rounds them
        /// where its IL stores a float32 (locals, arguments, fields, array elements, boxes, call
        /// arguments and returns), as the Editor's Mono does: measured by tests/projects/floatrounding
        /// on 6000.0.71f1 in both code optimization modes. Off unless <see cref="MonoFloats"/> opts in
        /// (user decision 2026-11-13: an artefact of the Editor's Mono runtime that IL2CPP builds do not
        /// share), and then only for the measured release; otherwise game code keeps CoreCLR's float32
        /// evaluation.</summary>
        internal static bool ScriptFloatsWide => MonoFloats && Family == ReleaseFamily.Unity6000_0;

        /// <summary>The opt-in to the Editor's Mono float evaluation of game code: the environment
        /// variable UNBOUND_MONO_FLOATS set to 1, true or on when the engine starts.</summary>
        internal static bool MonoFloats = OptedIn(Environment.GetEnvironmentVariable("UNBOUND_MONO_FLOATS"));

        internal static bool OptedIn(string value)
        {
            if (string.IsNullOrEmpty(value) || value == "0" || value.Equals("false", StringComparison.OrdinalIgnoreCase)
                || value.Equals("off", StringComparison.OrdinalIgnoreCase))
                return false;
            if (value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("on", StringComparison.OrdinalIgnoreCase))
                return true;
            Console.Error.WriteLine($"unbound: UNBOUND_MONO_FLOATS={value} is not 1, true, on, 0, false or off; the Mono float opt-in stays off");
            return false;
        }

        /// <summary>Quaternion API accumulation and axis-conversion intermediates, measured by
        /// tests/projects/quaternioneuler on 6000.0.71f1. Other releases retain their unmeasured
        /// single-precision arithmetic.</summary>
        internal static bool QuaternionApiPrecisionMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Font asset ligature imports stop the batch at a duplicate in
        /// tests/projects/fontlayout, Unity 6000.0.71f1. Other releases skip duplicates.</summary>
        internal static bool FontLigatureDuplicateBatchMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Ligature character information uses the last consumed source element in
        /// tests/projects/fontlayout, Unity 6000.0.71f1. Other releases retain the starting span.</summary>
        internal static bool FontLigatureSourceSpanMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Preferred text size applies mark tables independently of feature switches
        /// in tests/projects/fontlayout, Unity 6000.0.71f1. Other releases honor the switches.</summary>
        internal static bool FontPreferredMarksMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Null mark matrix anchors retain header coordinates in the measured queries.
        /// tests/projects/fontmarks, Unity 6000.0.71f1.</summary>
        internal static bool FontMarkNullAnchorMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>The measured font feature lookup-index queries return records only for -1.
        /// tests/projects/fontfeatures, Unity 6000.0.71f1.</summary>
        internal static bool FontFeatureLookupIndexQueriesMeasured => Family == ReleaseFamily.Unity6000_0;
        internal static bool FontPairQueriesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Panel atlas packing, texture ownership and dirty/reset transitions measured
        /// in tests/projects/uitkvector, Unity 6000.0.71f1. Other releases keep direct sampling,
        /// whose seams and texture lifetime remain unmeasured.</summary>
        internal static bool DynamicPanelAtlasMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Vector and rounded stencil shapes stay with an element's retained geometry
        /// until repaint. Measured in tests/projects/uitkvector on Unity 6000.0.71f1.
        /// Other releases retain per-paint mask generation, unmeasured.</summary>
        internal static bool RetainedStencilShapesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>UI Toolkit distance field TextCore settings lifecycle (retaining an element's
        /// allocated settings slot while attached to its panel, and reading unquantized face colour
        /// from shader info on single-colour SDF draws with settings). Measured in
        /// tests/projects/uitktextshadowclip on Unity 6000.0.71f1. Other releases keep per-draw
        /// settings selection and vertex face colour, unmeasured.</summary>
        internal static bool UitkTextCoreSettingsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Legacy generator pivot translation uses updated bounds, and primes the base
        /// space separately. Measured in tests/projects/textcolor on Unity 6000.0.71f1.
        /// Other releases retain generation-extents translation and batched glyph requests, unmeasured.</summary>
        internal static bool LegacyGeneratorBoundsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Legacy dynamic fonts: per-character OS fallback through the font names and the fallback families, and the built-in font without font data and Font.HasCharacter of dynamic fonts, measured in tests/projects/glyphraster.</summary>
        internal static bool LegacyGlyphRasterMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Reading an existing dynamic glyph keeps it for this frame's atlas rebuild.
        /// Measured in tests/projects/textcolor on Unity 6000.0.71f1.</summary>
        internal static bool LegacyFontReadKeepsGlyph => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Property scope labels, notifications and GUI state measured in Layout and
        /// Repaint by tests/projects/imguiskin on Unity 6000.0.71f1. Other families are unmeasured.</summary>
        internal static bool EditorPropertyScopeMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Numeric GUILayoutUtility.GetRect results in Layout and Used events,
        /// measured in tests/projects/imguiskin on Unity 6000.0.71f1.</summary>
        internal static bool NumericGUILayoutRectMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Consumed events use empty layout groups and do not advance arranged rects
        /// in Unity 6000.0.71f1 (tests/projects/imguiskin and editortogglegroup).</summary>
        internal static bool UsedGUILayoutMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Font assets of OS fonts take no pair adjustment, ligature or mark records
        /// (Unity 6000.0.71f1 Editor on Linux, tests/projects/imguiskin). Not measured on macOS
        /// or in other families, where such assets keep reading their face's records.</summary>
        internal static bool OsFontAssetsTakeNoFontFeatures => OperatingSystem.IsLinux() && Family == ReleaseFamily.Unity6000_0;

        /// <summary>Explicit GUI texture draws keep their tint alpha inside disabled groups,
        /// measured in tests/projects/editordrawrect on Unity 6000.0.71f1.</summary>
        internal static bool ExplicitGuiTextureAlphaMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>EditorGUILayout.GetControlRect sizing and default margins measured in
        /// tests/projects/imguiskin on Unity 6000.0.71f1.</summary>
        internal static bool EditorControlRectMeasured => Family == ReleaseFamily.Unity6000_0;
        internal const float EditorControlLabelGap = 5f;
        static UnityEngine.GUIStyle s_EditorControlRectStyle;
        internal static UnityEngine.GUIStyle EditorControlRectStyle => s_EditorControlRectStyle ??= new UnityEngine.GUIStyle
        {
            margin = new UnityEngine.RectOffset(3, 3, 2, 2),
            fixedHeight = EditorHooks.Current.SingleLineHeight,
            stretchWidth = true,
        };

        /// <summary>Inspector style defaults in the Game view, measured in
        /// tests/projects/editorstyles on Unity 6000.0.71f1.</summary>
        internal static bool InspectorGuiStylesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>IMGUI buttons and toggles submit on an unmodified key event with a key code
        /// in Unity 6000.0.71f1 (tests/projects/editortogglegroup).</summary>
        internal static bool GuiControlKeySubmitMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Event.type, Event.GetTypeForControl, GUIClip.enabled, and explicit mouse
        /// capture across GUI group clips in Unity 6000.0.71f1
        /// (tests/projects/editortogglegroup, tests/projects/eventtypefilter, and
        /// tests/projects/defaultstate CoreControl/Small/event/changed/mouseDown).</summary>
        internal static bool GuiMouseButtonClipMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Explicit group size options keep the opposite axis's outer child margins
        /// inside its measured size (Unity 6000.0.71f1, tests/projects/imguiskin).</summary>
        internal static bool OppositeLayoutSizeKeepsMarginsInside => Family == ReleaseFamily.Unity6000_0;

        // An unstyled horizontal group's height uses the tallest child. Child margins still
        // offset the children and the smallest margins are passed to the parent.
        // Measured by tests/projects/editortogglegroup.
        internal static bool UnstyledHorizontalHeightUsesChildMaximum => Family == ReleaseFamily.Unity6000_0;

        /// <summary>ReorderableList geometry defaults and height calculation measured in Play mode
        /// by tests/projects/reorderablelist, and its drawing (DoList, DoLayoutList) by
        /// tests/projects/editorwindowgui, on Unity 6000.0.71f1. Other families are unmeasured.</summary>
        internal static bool EditorReorderableListLayoutMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Querying the owning editor control's focus outside OnGUI throws on
        /// Unity 6000.0.71f1 (tests/projects/imguiskin). Other families are unmeasured.</summary>
        internal static bool EditorKeyFocusRequiresGUI => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Editor windows shown in Play mode (root element in an Editor panel, CreateGUI, focus)
        /// and object icons, measured by tests/projects/editorwindowgui on Unity 6000.0.71f1. Other
        /// families are unmeasured.</summary>
        internal static bool EditorWindowGuiMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Selection mutation and raw instance ID behavior measured on Unity
        /// 6000.0.71f1 by tests/projects/selectionmutators.</summary>
        internal const string SelectionMutationsFamily = "6000.0";
        internal static bool SelectionMutationsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Selection-based unique asset paths measured by tests/projects/selectedassetpath
        /// on Unity 6000.0.71f1.</summary>
        internal const string SelectedAssetPathFamily = "6000.0";
        internal static bool SelectedAssetPathMeasured => Family == ReleaseFamily.Unity6000_0;

        internal const string EditorHandlesFamily = "6000.0";
        internal static bool EditorHandleDrawingStateMeasured => Family == ReleaseFamily.Unity6000_0;
        internal static bool EditorHandleLineGeometryMeasured => Family == ReleaseFamily.Unity6000_0;
        internal static bool EditorHandlesMathMeasured => Family == ReleaseFamily.Unity6000_0;
        internal static bool EditorHandlesVisualMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Mesh blend-shape GPU buffers (<see cref="UnityEngine.Mesh.GetBlendShapeBuffer"/>,
        /// <see cref="UnityEngine.Mesh.GetBlendShapeBufferRange"/>) and
        /// <see cref="UnityEditor.PlayerSettings.legacyClampBlendShapeWeights"/> measured on Unity
        /// 6000.0.71f1 (tests/projects/blendshapebuffers).</summary>
        internal const string BlendShapeBuffersFamily = "6000.0";
        internal static bool BlendShapeBuffersMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><see cref="UnityEngine.TerrainCallbacks"/> events and dirty-region sync callbacks
        /// measured on Unity 6000.0.71f1 (tests/projects/terraincallbacks).</summary>
        internal static bool TerrainCallbacksMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Non-visual Editor GUI helpers (ShaderGUI, L10n, EditorGUIUtility icon/content/lock,
        /// SplitterState/SplitterGUILayout, EditorGUIExt.FromToRect, IMGUIContainer.cullingEnabled)
        /// measured by tests/projects/editorguihelpers on Unity 6000.0.71f1.</summary>
        internal const string EditorGuiHelpersFamily = "6000.0";
        internal static bool EditorGuiHelpersMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Editor tag creation measured by tests/projects/editoraddtag.</summary>
        internal const string AddTagFamily = "6000.0";
        internal static bool AddTagMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>EditorUtility dialog opt-out &amp; DisplayDialogComplex validation,
        /// InternalEditorUtility.IsMobilePlatform, InternalEditorUtility.RemoveTag,
        /// TagHandle / indexed GameObject tags &amp; SaveAssets compaction, and direct
        /// EditorPrefs / SessionState null keys measured on Unity 6000.0.71f1 by
        /// tests/projects/editordialogstags.</summary>
        internal const string EditorDialogsTagsFamily = "6000.0";
        internal static bool EditorDialogsTagsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>macOS batch-mode DisplayDialogComplex logs the cancellation assertion
        /// (measured on Unity 6000.0.71f1 macOS by tests/projects/editordialogstags edit-macos
        /// and tests/projects/editorui). Linux logs nothing.</summary>
        internal static bool EditorDialogsTagsMacHostMeasured =>
            EditorDialogsTagsMeasured && OperatingSystem.IsMacOS();

        /// <summary>AssetDatabase instanceID predicates, GetMainAssetInstanceID, GUID loaders,
        /// GetLabels(GUID), GetAssetPathFromTextMetaFilePath, LazyLoadReference identifier lookup,
        /// InstanceIDsToGUIDs, and custom dependencies measured on Unity 6000.0.71f1 by
        /// tests/projects/assetdbhelpers.</summary>
        internal const string AssetDbHelpersFamily = "6000.0";
        internal static bool AssetDbHelpersMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>MonoImporter (SetExecutionOrder, default references, icon) and ShaderImporter
        /// (GetShader, default/non-modifiable textures) measured on Unity 6000.0.71f1 by
        /// tests/projects/monoshaderimporters.</summary>
        internal const string MonoShaderImportersFamily = "6000.0";
        internal static bool MonoShaderImportersMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Play-mode edits to TagManager are discarded on returning to Edit mode.
        /// Measured with tag additions and layer edits on Unity 6000.0.71f1.</summary>
        internal static bool TagManagerPlayStateMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Plain TagManager names use the measured multiline layout.</summary>
        internal static bool TagManagerScalarLayoutMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Editor YAML reads extended escapes and writes supplementary characters as
        /// scalar escapes. Measured in tag settings and serialized scenes on Unity 6000.0.71f1.</summary>
        internal static bool EditorYamlExtendedEscapesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Generic filename icon selection measured by tests/projects/editorfileicons.</summary>
        internal const string FileIconFamily = "6000.0";
        internal static bool FileIconMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Cloth inter-collision filter, Physics.clothGravity, DynamicsManager cloth
        /// settings, and Cloth.randomAcceleration / per-particle acceleration measured by
        /// tests/projects/clothintercollision and tests/projects/clothrandomaccel on Unity
        /// 6000.0.71f1.</summary>
        internal static bool ClothInterCollisionMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Terrain auto-connect render-time rebuild, allowAutoConnect/groupingID dirty
        /// tracking, and disabled-tile link retention measured by tests/projects/terrainautoconnect
        /// on Unity 6000.0.71f1. Other release families keep the prior lazy getter rebuild.</summary>
        internal static bool TerrainAutoConnectMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Non-visual MaterialEditor, MaterialProperty, ShaderUtil custom editor,
        /// and EditorMaterialUtility behaviour measured by tests/projects/materialeditor
        /// on Unity 6000.0.71f1.</summary>
        internal const string EditorMaterialEditorFamily = "6000.0";
        internal static bool EditorMaterialEditorMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Focused inspector opening and lock state in batch Play mode, measured by
        /// tests/projects/propertyeditoropen on Unity 6000.0.71f1.</summary>
        internal static bool FocusedPropertyEditorMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Linux batch focus transitions and inspector window placement measured by
        /// tests/projects/propertyeditoropen.</summary>
        internal static bool FocusedPropertyEditorLinuxHostMeasured =>
            FocusedPropertyEditorMeasured && OperatingSystem.IsLinux();

        /// <summary>macOS batch inspector windows retain their starting position and notify focus
        /// listeners on close, measured by tests/projects/propertyeditoropen.</summary>
        internal static bool FocusedPropertyEditorMacHostMeasured =>
            FocusedPropertyEditorMeasured && OperatingSystem.IsMacOS();

        /// <summary>The animatable bindings of engine components (tests/projects/animbindings) and the
        /// float curves an Animator binds to them (tests/projects/enginediscrete), measured on Unity
        /// 6000.0.71f1. Other families are unmeasured.</summary>
        internal static bool AnimatableBindingsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Animation.SyncLayer main-thread enforcement and synced-speed persistence across
        /// zero-weight frames, plus AnimatorControllerPlayable parameter curve binding across outer
        /// mixers, multi-Animator graphs, and parameter write guards, measured on Unity 6000.0.71f1
        /// by tests/projects/animsynccurve. Other families retain their earlier behavior.</summary>
        internal static bool AnimSyncAndPlayableCurveMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>EditorGUI's inspector titlebar, the enabled state of objects, presets, help and
        /// mini thumbnails, measured by tests/projects/editortitlebar and
        /// tests/projects/editorhelpunsupported on Unity 6000.0.71f1. Other families keep their
        /// unmeasured answers (not implemented, said once).</summary>
        internal static bool EditorTitlebarMeasured => Family == ReleaseFamily.Unity6000_0;
        internal static bool EditorTitlebarMeasuredFor(string release) => FamilyOf(release) == ReleaseFamily.Unity6000_0;

        /// <summary>UnityEditor.Unsupported non-GUI helpers and RenderSettings.GetRenderSettings,
        /// measured by tests/projects/editorhelpunsupported and tests/projects/editorsnapmenu on
        /// Unity 6000.0.71f1. Other families keep their unmeasured answers (not implemented, said once).</summary>
        internal static bool EditorUnsupportedMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>EditorSnapSettings, GridSettings, GridSnapping, Saved* prefs, Handles.SnapToGrid,
        /// and Menu query/shortcut helpers measured by tests/projects/editorsnapmenu on Unity 6000.0.71f1.
        /// Other families keep their unmeasured answers (not implemented, said once).</summary>
        internal const string EditorSnapMenuFamily = "6000.0";
        internal static bool EditorSnapMenuMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>UnityEditor.EditorTools (ToolAttribute, EditorToolAttribute, EditorToolContextAttribute,
        /// EditorTool, EditorToolContext, ToolManager, EditorTools, internal manager/utility/cache) and
        /// LocalizationAttribute / L10n internal helpers measured by tests/projects/editortoolsmanager on
        /// Unity 6000.0.71f1. Other families keep their unmeasured answers (not implemented, said once).</summary>
        internal const string EditorToolsManagerFamily = "6000.0";
        internal static bool EditorToolsManagerMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>EditorGUI's texture previews (DrawPreviewTexture, DrawTextureAlpha,
        /// DrawTextureTransparent), measured by tests/projects/editorpreviewtexture on Unity
        /// 6000.0.71f1. Other families keep their unmeasured answer (not implemented, said once).</summary>
        internal static bool EditorPreviewsMeasured => Family == ReleaseFamily.Unity6000_0;

        // Existing hierarchy preparation for previews, measured by tests/projects/previewinit.
        internal const string PreviewInitializationFamily = "6000.0";
        internal static bool PreviewInitializationMeasured => Family == ReleaseFamily.Unity6000_0;

        // EditorGUI's text, number and delayed fields and sliders (tests/projects/editorvaluefields).
        internal static bool EditorValueFieldsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Popup content defaults and window lifecycle measured by tests/projects/popupcontent
        /// on Unity 6000.0.71f1. Other families retain their unmeasured answers.</summary>
        internal static bool EditorPopupWindowMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Completion after a batch context menu request, measured by
        /// tests/projects/displaycustommenu on Unity 6000.0.71f1.</summary>
        internal static bool EditorCustomMenuCompletionMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>The Editor's channel service (running state, own channels, channel ids), its
        /// interface language settings and Collab.instance, measured in Play mode by
        /// tests/projects/editorchannels on Unity 6000.0.71f1. Other families are unmeasured.</summary>
        internal static bool EditorChannelServiceMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Editor Analytics settings (<c>AnalyticsSettings</c>, <c>PerformanceReportingSettings</c>)
        /// and <c>EditorAnalyticsSessionInfo</c> measured on Unity 6000.0.71f1
        /// (tests/projects/analyticssettings, tests/projects/editorserviceslifecycle).
        /// The build-facing answers are measured for Linux, Android and iOS.</summary>
        internal static bool EditorAnalyticsSettingsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Unauthenticated UnityConnect state measured by tests/projects/xrservices
        /// (uc.*) on Unity 6000.0.71f1. Other families are unmeasured.</summary>
        internal static bool EditorUnityConnectMeasured => Family == ReleaseFamily.Unity6000_0;

        internal static bool EditorAnalyticsBuildTargetMeasured(int target) =>
            target is 24 or 13 or 9; // StandaloneLinux64, Android, iOS

        /// <summary>Offline unbound runtime Analytics (limits, toggles, URLs, registered events,
        /// obsolete user calls, lifecycle flags), PerformanceReporting, AnalyticsSessionInfo with
        /// legacy analytics enabled, tolerant fresh-session EndUserConsent parsing, Identifiers
        /// Edit/Play initialization, and CrashReportHandler metadata/capture/reload rules measured
        /// by tests/projects/editorservices and tests/projects/editorserviceslifecycle on Unity
        /// 6000.0.71f1. Other release families keep their prior unmeasured fallbacks or stubs.</summary>
        internal static bool OfflineLegacyAnalyticsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Dynamic Font texture requests and queries share a 500-pixel maximum on
        /// Unity 6000.0.71f1 (tests/projects/textcolor). Other families are unmeasured.</summary>
        internal static int LegacyFontAtlasPixelSize(int pixels)
        {
            const int MaximumMeasuredSize = 500;
            return Family == ReleaseFamily.Unity6000_0 ? Math.Min(pixels, MaximumMeasuredSize) : pixels;
        }
        /// <summary>Constructor, animation-job API contexts and component initialization defaults measured in tests/projects/threadapis.</summary>
        internal static bool MainThreadContextsMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Invoke deadlines and delayed-call points measured in tests/projects/invokesteps.</summary>
        internal static bool InvokeTimingMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Separate preparation and activation of scene operations, measured by
        /// tests/projects/editorcallbacks/SceneLoop on Unity 6000.0.71f1.</summary>
        internal static bool SceneAsyncPreparationMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Public root hide flag ownership and component propagation measured by
        /// tests/projects/hiddenflags on Unity 6000.0.71f1.</summary>
        internal static bool HideFlagsRootOwnershipMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Material reload wrapper identity and shared state, tests/projects/materialalias
        /// on Unity 6000.0.71f1. Other releases retain the unmeasured previous wrapper.</summary>
        internal static bool MaterialReloadWrappersMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Resources.UnloadAsset across serialized and imported textures (Texture2D, Cubemap,
        /// Texture2DArray, Texture3D), Sprite, Font, Shader, ComputeShader, AnimationClip, AudioClip,
        /// shared-file assets, reload wrapper aliasing, unloaded FindObjectsOfTypeAll visibility, and
        /// MonoScript / settings refusal, measured on Unity 6000.0.71f1
        /// (tests/projects/unloadassetkinds). Other release families retain the earlier unmeasured
        /// fallback behavior.</summary>
        internal static bool UnloadAssetKindsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>The names a script sets on a material for which its shader has no property:
        /// listed by GetPropertyNames, arrays and texture scales among them, and dropped by a copy
        /// and a save (tests/projects/materialnames on Unity 6000.0.71f1). Other releases retain the
        /// unmeasured previous model: unlisted, arrays no property, kept through copies and saves.</summary>
        internal static bool MaterialScriptNamesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Captured exception formatting, tests/projects/stackcapture on 6000.0.71f1.
        /// Other releases retain their unmeasured previous exception text.</summary>
        internal static bool CapturedStackTracesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Created clip stream memory follows the creation option and two truncated
        /// buffers, tests/projects/clipmemory on 6000.0.71f1. Other releases remain unmeasured.</summary>
        internal static bool CreatedClipStreamMemoryMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>First script-created clip memory measured by clipstartupmemory on 6000.0.71f1.
        /// Other releases retain their previous accounting.</summary>
        internal static bool CreatedClipStartupMemoryMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>First-use software ASTC workspace ownership (tests/projects/textureastcmemory).</summary>
        internal static bool AstcFallbackMemoryMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Created text and binary payload allocation accounting, Unity 6000.0.71f1
        /// (tests/projects/textassetmemory).</summary>
        internal static bool TextAssetMemoryMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Component-list allocation for created and cloned GameObjects, measured by gameobjectmemory.</summary>
        internal static bool GameObjectComponentMemoryMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Fixed native accounting for BoxCollider, MeshFilter and MonoBehaviour, measured by componentmemory.</summary>
        internal static bool FixedComponentMemoryMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Light command buffer memory measured in componentmemory on Unity 6000.0.71f1.</summary>
        internal static bool LightCommandBufferMemoryMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Camera command buffer reservations and pipeline restrictions measured
        /// by componentmemory on Unity 6000.0.71f1.</summary>
        internal static bool CameraCommandBuffersMeasured => Family == ReleaseFamily.Unity6000_0;
        internal static bool CameraSetupCurrentMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Runtime material property storage measured by materialmemory on Unity 6000.0.71f1.</summary>
        internal static bool MaterialScalarMemoryMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>AudioSource distance curve reservations and setter validation measured by
        /// componentmemory on Unity 6000.0.71f1.</summary>
        internal static bool AudioSourceCurveStorageMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>MeshRenderer material slot and indexed property block reservations,
        /// measured by componentmemory on Unity 6000.0.71f1.</summary>
        internal static bool MeshRendererMaterialMemoryMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Runtime Transform hierarchy reservation state, measured by componentmemory
        /// on Unity 6000.0.71f1. Other families retain independent per-transform capacities.</summary>
        internal static bool TransformHierarchyStorageMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Transform local pose normalization and matrix zero signs, measured by transformmatrix
        /// on Unity 6000.0.71f1. Other families retain the previous unmeasured rounding.</summary>
        internal static bool TransformLocalPoseMatrixMeasured
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Family == ReleaseFamily.Unity6000_0;
        }

        /// <summary>Script-created sprite geometry reservations measured by spritememory on 6000.0.71f1.</summary>
        internal static bool SpriteGeometryMemoryMeasured => Family == ReleaseFamily.Unity6000_0;


        /// <summary>CRT loading, callback delivery and render-cycle scheduling,
        /// tests/projects/crtload on 6000.0.71f1. Other releases retain unmeasured prior behavior.</summary>
        internal static bool CustomRenderTextureLifecycleMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Pending Starts without an earlier callback visit run at the PostLateUpdate
        /// scripting point, measured by editorcallbacks/SceneLoop on Unity 6000.0.71f1.</summary>
        internal static bool PendingStartsAfterLateUpdate => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Camera dependency repair measured by
        /// flarelayerdependency in Unity 6000.0.71f1.</summary>
        internal static bool FlareCameraRepairMeasured => Family == ReleaseFamily.Unity6000_0;
        internal static bool FlareCameraRepairMeasuredFor(string release) => FamilyOf(release) == ReleaseFamily.Unity6000_0;

        /// <summary>Deferred object lifetime at delayed scripting points, measured in
        /// tests/projects/destroyphases, plus activation destruction guards in hiddenflags,
        /// on Unity 6000.0.71f1.</summary>
        internal static bool DestroyPhasesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Scene objects read from files use positive instance IDs, independently of asset
        /// persistence, measured by instanceids and lazyinstance on 6000.0.71f1; loaded AssetBundle
        /// objects are persistent with positive IDs; YAML saves preserve loaded broken external
        /// LazyLoadReference targets and write {fileID: 0} for unmapped nonzero IDs; in Play mode a
        /// scene's prefab instances' objects are copies with negative IDs made after the file's own
        /// (activationcontrols). Other releases are unmeasured.</summary>
        internal static bool SceneFileInstanceIdsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>The order of activation callbacks: OnDisable in hierarchy post-order, scripts
        /// activated in execution order then by descending instance ID, a loaded scene's by ascending
        /// instance ID, plus batch GameObject main-thread checks and per-copy default-scene
        /// resolution, measured by activationcontrols and batchgoops on 6000.0.71f1. Other releases
        /// keep the hierarchy pre-order (execution order, then the hierarchy) and the prior batch
        /// fallbacks, unmeasured.</summary>
        internal static bool ActivationOrderMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Automatic rendering follows the public player loop and precedes end-of-frame
        /// completion. Opening a saved scene alone and entering Play in the same Editor update delays
        /// the first completion. Measured by destroyphases and eofstartup on 6000.0.71f1.
        /// Other releases retain their prior timing.</summary>
        internal static bool RenderingAfterPublicLoop => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Simulation mode checks, contact refresh across sub-steps and contact payload
        /// sampling/impulse accumulation, measured by physics2dadvanced and physics2ddynamics
        /// on Unity 6000.0.71f1.</summary>
        internal static bool Physics2DSimulationMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>A coincident first polygon path can yield no shapes and no error,
        /// measured by editortransformbounds on Unity 6000.0.71f1.</summary>
        internal static bool PolygonCoincidentPathsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Generated 2D collider frames, partitions, manual settings and outline point tests, measured by
        /// geometryframe2d on Unity 6000.0.71f1.</summary>
        internal static bool Physics2DGeneratedGeometryMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Cast polygon contact clipping and witness selection, measured by
        /// query2dparity on Unity 6000.0.71f1.</summary>
        internal static bool Physics2DCastContactsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Slide contact spacing, iteration accounting and argument validation,
        /// measured by physics2dadvanced on Unity 6000.0.71f1.</summary>
        internal static bool Physics2DSlideMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>deltaTime and unscaledDeltaTime before Play mode's first frame and in it are
        /// one constant, whatever the fixed timestep and the time scale (measured for the 6000.0
        /// family: tests/projects/capturestart); other families keep 0 before the first frame and
        /// the fixed timestep times the time scale in it.</summary>
        internal static bool PlayStartDeltaMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>The fixed scheduler uses the same whole-tick time domain as the frame clock,
        /// measured by physics2dadvanced automatic modes on Unity 6000.0.71f1.</summary>
        internal static bool FixedClockTicksMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>What a scene without lighting data stores and reflects: a zero ambient probe
        /// and a black cube, or the built-in lighting data when an earlier release saved its
        /// RenderSettings with a new scene's environment; measured in tests/projects/realtimegi
        /// (nodata*, legacy*) on Unity 6000.0.71f1. In other releases Unbound gives such a scene
        /// zero and black with a warning: releases before Unity 6 bake both by default (the
        /// Unity 6 upgrade guide), and later ones are not measured.</summary>
        internal static bool SceneWithoutLightingDataMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>The project's release's major version (2022, 6000, ...).</summary>
        internal static int Major
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Current.Major;
        }

        /// <summary>Old GUILayer documents are discarded on scene load in the measured release
        /// (tests/projects/classids). Other releases retain the unsupported-class diagnostic.</summary>
        internal static bool RemovesLegacyGuiLayer(string release) => FamilyOf(release) == ReleaseFamily.Unity6000_0;

        /// <summary>Asset resource ownership and clone diagnostics measured by assetinstantiate
        /// in 6000.0.71f1. Other releases require their own measurement.</summary>
        internal static bool AssetCloneResourcesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Linux Editor display answers measured by inputplatform on 6000.0.71f1.
        /// Screen's resolution choices describe the Editor, while DisplayInfo comes from the OS.</summary>
        internal static bool EditorDisplayMeasured => !UnityEngine.ProjectInfo.IsStandalonePlayer && OperatingSystem.IsLinux() && Family == ReleaseFamily.Unity6000_0;

        /// <summary>Linux keyboard-map notifications in the 6000.0 Editor (inputframes).</summary>
        internal static bool KeyboardConfigurationMeasured => OperatingSystem.IsLinux() && Family == ReleaseFamily.Unity6000_0;

        /// <summary>macOS Editor display answers measured by macdisplay on 6000.0.71f1: the
        /// usable area (the work area) as the current resolution and the display info's size, at
        /// the host's exact refresh ratio; the resolutions the display modes' sizes at that rate,
        /// the current mode's as the usable area, plus the desktop's size in points without a rate.
        /// Other releases keep the host's answers until measured.</summary>
        internal static bool MacEditorDisplayMeasured => !UnityEngine.ProjectInfo.IsStandalonePlayer && OperatingSystem.IsMacOS() && Family == ReleaseFamily.Unity6000_0;

        /// <summary>macOS SystemInfo machine identity, hardware, Metal GPU identity/memory and
        /// battery readings measured on the Unity 6000.0.71f1 macOS Editor
        /// (tests/projects/macsysinfo). Other release families keep the unmeasured fallback
        /// behaviour.</summary>
        internal static bool MacSystemInfoMeasured => OperatingSystem.IsMacOS() && Family == ReleaseFamily.Unity6000_0;

        // Standard sizes measured on a desktop larger than every size in the list. The smaller
        // captures establish that each dimension is filtered independently against the desktop.
        internal static readonly (int Width, int Height)[] EditorDisplaySizes =
        {
            (640, 480), (720, 480), (768, 480), (800, 480), (854, 480),
            (960, 540), (1024, 576), (800, 600), (1024, 600), (960, 640),
            (1024, 640), (1136, 640), (960, 720), (1152, 720), (1280, 720),
            (1024, 768), (1152, 768), (1280, 768), (1366, 768), (1280, 800),
            (1152, 864), (1280, 864), (1440, 900), (1600, 900), (1280, 960),
            (1440, 960), (1280, 1024), (1600, 1024), (1400, 1050), (1680, 1050),
            (1920, 1080), (2560, 1080), (2048, 1152), (1600, 1200), (1920, 1200),
            (1792, 1344), (1856, 1392), (1920, 1440), (2160, 1440), (2304, 1440),
            (2560, 1440), (3440, 1440), (2048, 1536), (2560, 1600), (2880, 1800),
            (3200, 1800), (2560, 1920), (2560, 2048), (3200, 2048), (3840, 2160),
            (4096, 2160), (5120, 2160), (3200, 2400), (3840, 2400), (3200, 2560),
            (4096, 2560), (5120, 2880), (4096, 3072), (5120, 3200), (5760, 3240),
            (5120, 4096), (6400, 4096), (7680, 4320), (6400, 4800), (7680, 4800),
            (8192, 5120),
        };

        /// <summary>Group input startup fades follow the mixer graph's processing age, including
        /// groups first used later (tests/projects/mixerduck, 6000.0.71f1).</summary>
        internal static bool MixerGraphStartupMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Static effect-slot Wet mixing measured on 6000.0.71f1 by the five
        /// audio effect probes. Other releases keep rejecting this unmeasured mechanism.</summary>
        internal static bool MixerStaticWetMeasured => Family == ReleaseFamily.Unity6000_0;


        /// <summary>The Editor starts with its saved mixer snapshot selection, measured on
        /// 6000.0.71f1 (tests/projects/mixersuspend). Other releases retain the start
        /// snapshot until their Editor selection behavior is measured.</summary>
        internal static bool MixerSnapshotSelectionMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Trailing attenuation submits gain directly; interior attenuation ramps per
        /// frame. Measured on 6000.0.71f1 (tests/projects/mixersuspend, mixerduck).
        /// Other releases retain their unmeasured gain ramp.</summary>
        internal static bool MixerParameterGainMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>AudioSettings.Reset invalidates generated clip data and reloads
        /// imported data once per shared resource. Measured on 6000.0.71f1
        /// (tests/projects/mixersuspend); clone ownership/loading uses AssetCloneResourcesMeasured.
        /// Other releases retain their existing clip data until measured.</summary>
        internal static bool AudioClipResetDataMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Closing offline capture for a reset processes the old output buffer,
        /// measured on 6000.0.71f1 by tests/projects/mixersuspend's reset delivery control.
        /// Other releases retain their unmeasured reset delivery.</summary>
        internal static bool AudioResetCaptureTailMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Script-created clip duration uses whole milliseconds, measured on
        /// 6000.0.71f1 (tests/projects/mixersuspend). Imported duration remains sample-based.
        /// Other releases retain sample-based duration until measured.</summary>
        internal static bool ScriptAudioClipDurationMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Decoded resampling uses a single-precision rate ratio and holds the final
        /// frame until non-looping playback ends,
        /// measured on 6000.0.71f1 (tests/projects/mixersuspend). Other releases retain
        /// a double rate ratio and zero padding until measured; looping still wraps.</summary>
        internal static bool DecodedAudioResamplingMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Destroy requests stop AudioSource voices before the deferred object
        /// destruction, including sources below a destroyed GameObject. Measured on
        /// 6000.0.71f1 (tests/projects/mixersuspend). Other releases retain end-of-frame cleanup.</summary>
        internal static bool AudioSourceDestroyRequestMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Streamed AudioClip buffer lifetime and completion semantics measured on
        /// 6000.0.71f1 (tests/projects/mixersuspend): mono/stereo Streaming assets shorter than
        /// 0.5 s skip stream buffers, non-PCM CompressedInMemory assets with 3+ channels use a
        /// stream buffer, the most recent voice owns the buffer and releases it on Stop or
        /// completion, timeSamples restores its explicit seek position after completion while time
        /// returns 0 without an active channel, and compressed non-DecompressOnLoad clips ignore
        /// negative pitch. Other releases keep prior loading, stop and pitch behavior.</summary>
        internal static bool StreamingClipBufferLifetimeMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Send/Receive routing, startup and Duck Volume detector state, measured on
        /// 6000.0.71f1 (tests/projects/mixerduck). Other releases fail until measured.</summary>
        internal static bool MixerSidechainMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Linear scaled-time Send and Duck Volume snapshot changes, measured by
        /// tests/projects/mixerduck. Unscaled-time transitions remain unmeasured.</summary>
        internal static bool MixerTimedSidechainMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Normalized snapshot progress accumulation, measured by the live public
        /// parameter trace in tests/projects/audiodistortion. Other releases retain elapsed-time division.</summary>
        internal static bool MixerSnapshotProgressMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Single-snapshot scalar curves and linear weighted-array transitions,
        /// measured by tests/projects/mixerduck on 6000.0.71f1.</summary>
        internal static bool MixerSnapshotCurvesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Default mixer Pitch Shifter DSP measured on 6000.0.71f1.
        /// Other releases fail until their kernels and state have been measured.</summary>
        internal static bool MixerPitchShifterMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Mixer Normalize's linked peak envelope, measured on 6000.0.71f1
        /// (tests/projects/audionormalize). Other releases fail until measured.</summary>
        internal static bool MixerNormalizeMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>The modulated Q14 delay line that mixer Chorus and Flange and AudioChorusFilter
        /// share, measured on 6000.0.71f1 (tests/projects/audiochorus,
        /// tests/projects/audioflange). Other releases fail until measured.</summary>
        internal static bool ModulatedDelayMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Compressor DSP parameter clamps, measured by tests/projects/audiopitch.</summary>
        internal static bool MixerCompressorParametersMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Speaker-wide effects, measured by tests/projects/audiopitch's surround profile.</summary>
        internal static bool AudioSurroundEffectsMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary>Every decoded input of a clip of three to eight channels, 2D or spatial,
        /// streamed or not, to every output layout, measured by audiopitch/VOICE_INPUT.md,
        /// SIX_LAYOUTS.md, SIX_SPATIAL.md and INPUT_CONTEXTS.md. Wider clips, streamed downloads
        /// and spatial voices in Prologic output are rejected on this release.</summary>
        internal static bool AudioMultichannelVoicesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Block-constant effect parameters applying the measured history rules,
        /// measured on 6000.0.71f1 by tests/projects/audiodistortion's live profile.</summary>
        internal static bool MixerEffectTransitionsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Shared effect-slot wet/dry gains over 64 frames, measured on 6000.0.71f1
        /// by tests/projects/audiodistortion's live profile. Other releases keep static slots.</summary>
        internal static bool MixerWetTransitionsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Component tails end one DSP buffer after the last voice's containing
        /// buffer, including partial device periods (tests/projects/audioreverb, 6000.0.71f1).
        /// Other releases retain their previous render-chunk frontier until measured.</summary>
        internal static bool AudioComponentTailMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Echo component delay converts to unsigned whole milliseconds before the shared
        /// mixer kernel's frame conversion (tests/projects/audiodistortion, 6000.0.71f1).
        /// Other releases retain their previous float setter and 10 ms DSP minimum until measured.</summary>
        internal static bool AudioComponentEchoDelayMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>AudioLowPassFilter's cutoff is a curve over the listener's distance: keys of
        /// (cutoff - 10) / 21990, a new filter's key 5000 / 22000, set curves scaled to end at
        /// one, older serialized versions in world units (tests/projects/audiolowpass, measured on
        /// 6000.0.71f1 for the 6000.0 family). Other releases keep a cutoff clamped on set
        /// (default 5000) and fail loudly for a custom cutoff curve until measured.</summary>
        internal static bool AudioLowPassCurveMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Listener component ordering and per-source bypass, measured on
        /// 6000.0.71f1 by tests/projects/audiodistortion. Other releases retain reverb-only
        /// listener support and their prior bypassEffects routing until measured.</summary>
        internal static bool AudioListenerChainMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Mono/stereo source mapping, gain ramps, distance curves, relative-velocity
        /// Doppler and interpolation lookahead measured by tests/projects/audiodistortion on
        /// 6000.0.71f1. Other releases retain the previous approximate matrix, sampled curves,
        /// inverse-source-velocity Doppler and max-distance clamp until measured.</summary>
        internal static bool AudioSpatialStereoMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Native audio DSP plugins (`UnityGetAudioEffectDefinitions`, spatializer,
        /// ambisonic decoder and plain AudioMixer DSP effects, `AudioSettings` spatializer
        /// selection, `AudioSource` spatializer/ambisonic float APIs, `MixerEffectDefinitions`,
        /// `GetFloatBuffer`, and multi-channel layouts) measured on 6000.0.71f1 by
        /// tests/projects/audiospatializer and tests/projects/audionativedsp. Other releases keep
        /// the loud stub behavior until measured.</summary>
        internal static bool AudioSpatializerPluginsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><see cref="UnityEngine.Audio.AudioRandomContainer"/> and
        /// <see cref="UnityEngine.Audio.AudioContainerElement"/> serialized asset loading and
        /// <see cref="AudioSource.resource"/> container playback, measured on 6000.0.71f1
        /// (tests/projects/audiorandomcontainer). Other releases report them unsupported until
        /// measured.</summary>
        internal static bool AudioRandomContainerMeasured => Family == ReleaseFamily.Unity6000_0;
        internal static bool AudioRandomContainerMeasuredFor(string release) => FamilyOf(release) == ReleaseFamily.Unity6000_0;

        /// <summary>Source/listener bypass activation, retained disabled units and source chain
        /// reconnection measured by tests/projects/audiodistortion live controls on
        /// 6000.0.71f1. Other releases keep the previous bypass and disabled-unit behavior.</summary>
        internal static bool AudioComponentActivationMeasured => Family == ReleaseFamily.Unity6000_0;

        // Per-voice zone send placement and completion (tests/projects/audioreverb).
        internal static bool AudioZoneVoiceSendMeasured => Family == ReleaseFamily.Unity6000_0;

        // First zone processing defaults (tests/projects/audioreverb).
        internal static bool AudioZoneStartupMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>The Distortion waveshaper of the mixer effect and AudioDistortionFilter, measured
        /// on 6000.0.71f1 (tests/projects/audiodistortion). Other releases fail until measured.</summary>
        internal static bool DistortionMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>AudioMixer.GetFloat after ClearFloat, before the next audio update, measured on
        /// 6000.0.71f1 (tests/projects/mixerparams): an override already submitted to audio
        /// still reads until that update. Every release reads the snapshot value for a clear of an
        /// unsubmitted override, as GetFloat documents; other releases read it for a submitted one
        /// too (the exception is unmeasured there; docs/COMPATIBILITY_GAPS.md).</summary>
        internal static bool MixerClearFloatSubmissionMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Where Input's errors point to its settings: 6000.0's Editor says (measured)
        /// "Edit -> Project Settings... -> Input Manager"; earlier releases "Edit -> Settings -> Input".</summary>
        internal static string InputSettingsMenu => Major >= 6000 ? "Edit -> Project Settings... -> Input Manager" : "Edit -> Settings -> Input";

        /// <summary>Start batches (a step's rate and burst births, frame-level rate-over-distance
        /// births, and Emit(count)): their initialization, birth ages and removal of births that die
        /// at their start, measured by tests/projects/particlerandom and particlemeshshape
        /// texture/clip/* on 6000.0.71f1. Other releases keep the per-particle emission path until
        /// measured.</summary>
        internal static bool ParticleRateBatchesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Particle rotational-speed storage lifecycle and GetParticles export: rotational
        /// speed storage starts unallocated until a rotation module is active or script supplies a
        /// nonzero angular velocity, stays allocated once enabled, and GetParticles leaves caller
        /// buffer angularVelocity untouched while unallocated (measured on Unity 6000.0.71f1,
        /// tests/projects/particlerandom). Other releases overwrite angularVelocity with zero.</summary>
        internal static bool ParticleRotationSpeedStorageMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Combined shape modifiers measured by tests/projects/particlerandom.
        /// Other releases retain their existing sampling until measured.</summary>
        internal static bool ParticleShapeModifiersMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Batch physics queries use the last synchronized transforms even with
        /// autoSyncTransforms enabled (physicsbatch, 6000.0.71f1). Other releases retain automatic
        /// preparation until measured.</summary>
        internal static bool PhysicsBatchRetainsSyncedTransforms => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Terrain tree material bindings retain their creation material, measured in
        /// tests/projects/physicsbatch on 6000.0.71f1. Other releases keep assignment propagation
        /// until their binding lifetime is measured.</summary>
        internal static bool TerrainTreeMaterialRetainsCreationBinding => Family == ReleaseFamily.Unity6000_0;

        /// <summary>The family Unbound's rendering parity was measured for (tests/projects/*
        /// Reference/unity-6000.0.71f1). The rendering answers below give its measured behaviour
        /// to every release of the 6000.0 family; the other families' answers are listed in
        /// docs/COMPATIBILITY_GAPS.md ("Rendering rules measured on one release").</summary>
        internal static bool RenderingMeasured
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Family == ReleaseFamily.Unity6000_0;
        }

        /// <summary>DrawMeshNow and CommandBuffer.DrawMesh keep the submitted winding, including
        /// negative determinants (samplerstates StencilFaces/RendererFaces). Other releases retain
        /// the renderer-style determinant correction until recorded.</summary>
        internal static bool ImmediateMeshKeepsWinding => RenderingMeasured;

        /// <summary>Device-specific texture transfers measured by textureformats on NVIDIA.
        /// Other releases retain the earlier framebuffer conversion.</summary>
        internal static bool DeviceTextureReadback => RenderingMeasured;

        /// <summary>A render pass subpass with several color outputs of which exactly one clears
        /// (its load action, first use in the pass) clears every output it binds to that color on
        /// the Editor's OpenGL Core device; two or more clear each to its own color and loading
        /// ones are kept (tests/projects/urp subpass_mrt, subpass_mrt_cleared, subpass_mrt_mixed).
        /// Other releases: each clearing output to its own color, the others kept.</summary>
        internal static bool SingleSubpassClearFillsOutputs => RenderingMeasured;

        /// <summary>Light-probe gizmo scale observed outside repaint callbacks in renderapi.</summary>
        internal static float GizmoProbeSize => RenderingMeasured ? 0.299999982f : 0.3f;

        /// <summary>Standalone mesh-instancing batch limits measured on 6000.0.71f1 GLCore.
        /// x/y: transform capacities without/with uniform scaling; z: property-buffer bytes.
        /// Other releases keep sequential IDs until measured.</summary>
        internal static UnityEngine.Vector4 MeshInstanceBatchLimits => RenderingMeasured
            ? new UnityEngine.Vector4(511, 1023, 65536, 0) : UnityEngine.Vector4.zero;

        /// <summary>Frames after a CPU synchronisation GraphicsFence ran until it reports passed
        /// (measured on the 6000.0.71f1 Editors: 2 on OpenGL Core in tests/projects/cmdbuffers
        /// fence.* and tests/projects/graphicsfences, 1 on macOS Metal in tests/projects/cmdbuffers
        /// metal.jsonl and tests/projects/graphicsfences, 0 on Linux Vulkan in
        /// tests/projects/graphicsfences vulkan.jsonl). Other releases report it once the GPU has
        /// passed it.</summary>
        internal static int GraphicsFenceFrames => RenderingMeasured ? GraphicsDeviceProfile.Current.GraphicsFenceFrames : 0;

        /// <summary>How direct non-mesh procedural draw APIs (<c>CommandBuffer.DrawProcedural</c>,
        /// <c>Graphics.DrawProcedural</c>, <c>Graphics.DrawProceduralNow</c>,
        /// <c>Graphics.RenderPrimitives</c>, and <c>Graphics.RenderPrimitivesIndexed</c>) treat
        /// <c>instanceCount == 0</c> on Unity 6000.0 (tests/projects/instancemultiplier): Metal
        /// draws <c>1 * multiplier</c>, OpenGL Core draws <c>1</c> unmultiplied, and Vulkan skips
        /// the draw. Non-6000.0 release families skip the draw.</summary>
        internal static ZeroProceduralInstanceMode ZeroProceduralInstances =>
            RenderingMeasured ? GraphicsDeviceProfile.Current.ZeroProceduralInstances : ZeroProceduralInstanceMode.Skip;

        /// <summary>CommandBuffer.DrawMeshInstancedProcedural and Graphics.DrawMeshInstancedProcedural
        /// throw ArgumentOutOfRangeException("count") when count &lt;= 0 on Unity 6000.0.71f1
        /// (tests/projects/instancemultiplier); other release families return without drawing.</summary>
        internal static bool DrawMeshInstancedProceduralRejectsNonPositiveCount => RenderingMeasured;

        /// <summary>The built-in pipeline's ambient projection of the sky leaves out the main
        /// light's colour (<c>_LightColor0</c> zero; the procedural sky's sun disk then adds
        /// nothing, while its scattering keeps the light's direction). Measured on 6000.0.71f1:
        /// procedural skies with no, simple, high-quality and zero-size disks give the same
        /// ambient probe. That the colour, not only the disk, is left out for every sky shader
        /// is a hypothesis: a sky tinted by <c>_LightColor0</c> is unmeasured
        /// (docs/COMPATIBILITY_GAPS.md). Other releases project the sky as drawn.</summary>
        internal static bool SkyAmbientWithoutLightColor => RenderingMeasured;

        /// <summary>The automatic Animator update split over two player-loop leaves (state machines,
        /// events and movement in DirectorUpdateAnimationBegin; pose writes and IK passes, layer by
        /// layer over all Animators, in DirectorUpdateAnimationEnd; the fixed-step leaves likewise),
        /// measured by tests/projects/animcallbacks on 6000.0.71f1
        /// (<see cref="AnimationPhases"/>). Other releases keep Unbound's earlier single pass in the
        /// Begin leaf (unmeasured there).</summary>
        internal static bool AnimationUpdateSplitMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>AnimationUtility.GetClosestEuler's angles, measured by tests/projects/animinternal
        /// <c>euler.*</c> on 6000.0.71f1. Other releases report it not implemented, as before.</summary>
        internal static bool ClosestEulerMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>The Recorder editor's GameObjectRecorder and what it reads through
        /// AnimationUtility (GetAnimatableBindings's Transform rotation as a quaternion, no active
        /// state of the root, a script's enabled state first and discrete fields; GetEditorCurveValueType's
        /// Int32 and Boolean types; GetFloatValue of Euler angles and discrete bindings), measured by
        /// tests/projects/animrecorder on 6000.0.71f1. Other releases report the recorder not
        /// implemented and keep AnimationUtility's earlier answers.</summary>
        internal static bool GameObjectRecorderMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>What the Timeline editor's preview and key edits call: UpdateTangentsFromMode
        /// (Surrounding), SyncEditorCurves, AnimationMode.InitializePropertyModificationForGameObject
        /// and ForObject, measured by tests/projects/animinternal <c>tangents.*</c>, <c>sync.*</c>,
        /// <c>init.*</c> on 6000.0.71f1. Other releases report them not implemented, as before.</summary>
        internal static bool TimelineEditorAnimationMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Humanoid hips scale writes through a TransformStreamHandle (humanoid bone.scaleHips).</summary>
        internal static bool HumanStreamHipsScale => Family == ReleaseFamily.Unity6000_0;

        // Exposed humanoid job bone handles protect position and rotation and allow scale
        // in masked TRS writes (6000.0.71f1, humanoid bone.masked*).
        internal static bool HumanStreamReadMasks => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Generic and humanoid playable root motion and AnimationStream root-motion properties
        /// (local-frame velocity/angularVelocity, sampled rootMotionPosition/rootMotionRotation,
        /// CopyAnimationStreamMotion, Euler root curves, NLERP override layers/outputs, additive
        /// layers skipping root motion, seek delta computation, AnimationOffsetPlayable,
        /// AnimationMotionXToDeltaPlayable, AnimationRemoveScalePlayable, and composed humanoid
        /// output graph shapes), measured on 6000.0.71f1
        /// (streamvelocity, playablerootmotion, playablemotion).</summary>
        internal static bool AnimationStreamVelocityWrites => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Pose frame in a manual humanoid animation job on a kinematic body (humanoid bone.kinematicRoot).</summary>
        internal static bool HumanStreamKinematicBodyRoot => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Scripted movement before the animation phase of a manual humanoid job (humanoid bone.scriptedRoot*).</summary>
        internal static bool HumanStreamScriptedRoot => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Humanoid job placement under a playable layer that masks Root (humanoid bone.layerNoRoot*).</summary>
        internal static bool HumanStreamLayerRootPlacement => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Default pose written by a manual humanoid job with no input (humanoid bone.noInput*).</summary>
        internal static bool HumanStreamDefaultJobPose => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Mirroring a humanoid clip also mirrors the default components of its IK goals.</summary>
        internal static bool HumanClipMirroredGoalDefaults => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Root motion for a mirrored clip in a direct manual humanoid output.</summary>
        internal static bool HumanPlayableMirroredMotion => Family == ReleaseFamily.Unity6000_0;

        /// <summary>A direct controller playable with one sampled generic base clip can move a humanoid.</summary>
        internal static bool HumanPlayableGenericControllerMotion => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Generic clips mixed with humanoid clips on a humanoid Animator (e.g. a cross-fade
        /// between humanoid and generic states) join the humanoid root motion and body blend with
        /// identity body/feet, zero gravity weight, and their generic root step (6000.0.71f1,
        /// tests/projects/humanoid genericCut.fade*).</summary>
        internal static bool HumanGenericCrossfadeMotion => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Humanoid body placement from an additive controller layer over an empty base state.</summary>
        internal static bool HumanAdditiveBodyOverEmptyBase => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Humanoid root motion composed by mixer trees (any input count and nesting, any
        /// input weight sum blended unnormalized, weights changed between evaluations or while
        /// culled), measured by animculling humanMixerMotion/humanMixerShape on
        /// 6000.0.71f1. Other releases keep the unsupported diagnostic.</summary>
        internal static bool HumanPlayableMixerMotionMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Humanoid root motion and bodies composed by AnimationLayerMixerPlayables over
        /// humanoid clips and mixers (override layers by weight through their masks' body parts,
        /// additive layers leaving the motion), measured by tests/projects/humanoid mixer.* on
        /// 6000.0.71f1. Other releases keep the unsupported diagnostic.</summary>
        internal static bool HumanPlayableLayerMixerMotionMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>After skipped updates, a visibility return replays the last event intervals of
        /// clips that a mixer or layer mixer combined (at any depth), but not of a clip that is the
        /// output's source or is reached only through passthrough playables (6000.0.71f1,
        /// animculling explicit/later and explicit/eventShape). Other releases fire no events on
        /// visibility return, as the culling documentation describes.</summary>
        internal static bool PlayableEventsReplayOnVisibility => Family == ReleaseFamily.Unity6000_0;

        /// <summary>A CullCompletely-culled Animator holds only the animation playables of its
        /// outputs' trees (and what is below them); plain and script playables above them keep the
        /// graph's clock. Measured by tests/projects/animculling clock/ on 6000.0.71f1.
        /// Other releases (unmeasured) hold each culled output's whole source tree, as Unbound did
        /// before, but with the measured hold itself: it wins over other outputs reaching a held
        /// playable and pauses held behaviours instead of preparing them with a zero step.
        /// The same measured release also re-blends a held clip/mixer tree whose weights changed
        /// while culled at the visibility return (animculling humanMixerShape/live,
        /// genericMixerSum/liveCulled); other releases replay the last blend and warn.</summary>
        internal static bool PlayableCullingHoldsAnimationPlayablesOnly => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Animator automatic Play-entry timing and startup controls measured by
        /// tests/projects/animstartup in 6000.0.71f1's Linux Editor, and the time of a state
        /// a Play or CrossFade request enters (held for the update it enters in: animstartup's Play
        /// offsets, humanoid playState and crossFade*). Other releases retain the existing behavior
        /// (the entered state advances) until measured.</summary>
        internal static bool AnimatorStartupMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Root-space skinned bounds, single-bone defaults and cached public world
        /// bounds measured by skinnedbounds in the Linux 6000.0.71f1 Editor.</summary>
        internal static bool SkinnedBoundsMeasured => Family == ReleaseFamily.Unity6000_0;

        // The Editor and renderer both preserve the extents of transformed bounds directly.
        internal const string BoundsTransformFamily = "6000.0";
        internal static bool BoundsTransformMeasured
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Family == ReleaseFamily.Unity6000_0;
        }

        /// <summary>Birth sub-emitter origins, emission intervals and ages measured by
        /// tests/projects/particlerandom (Simulate) and tests/projects/particlerender birthstart/*
        /// (the frame's update). Other releases retain their previous path.</summary>
        internal static bool ParticleBirthStepsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Sub-emitters of every type play from each update of their playing parent and
        /// stop at the end of a frame that leaves them empty, measured by
        /// tests/projects/particlerender birthstart/* and subemitters played/* on 6000.0.71f1.
        /// Other releases keep the previous rule (a child plays once it receives particles).</summary>
        internal static bool ParticleSubEmitterStartMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Prewarm simulates the longest start lifetime plus the sub-emitter chains'
        /// lifetimes in one call ending on a loop's end, keeps the clock where it ends and emits
        /// sub-emitter children within their lifetime of the end without aging them, measured by
        /// tests/projects/particlerender prewarm/* on 6000.0.71f1. Other releases keep the previous
        /// model (one longest lifetime from time 0, then time 0) until measured.</summary>
        internal static bool ParticlePrewarmMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Start lifetimes take a reciprocal estimate with two Newton corrections
        /// instead of a correctly rounded division, measured by tests/projects/particlerandom
        /// (birthclock/, model/clock/). Other releases keep the division until measured.</summary>
        internal static bool ParticleLifetimeReciprocalEstimate => Family == ReleaseFamily.Unity6000_0;

        /// <summary>BakeTexture of mesh particles whose bake has a 16-bit index buffer fills the
        /// indices texture with that buffer read as 32-bit words (two indices a texel), measured
        /// by tests/projects/particlerender meshindex/* and bake/mesh on 6000.0.71f1. Other
        /// releases write one index a texel, as for billboards, until measured.</summary>
        internal static bool ParticleMeshBakeTextureReadsIndexPairs => Family == ReleaseFamily.Unity6000_0;

        /// <summary>ParticleSystem GetTrails/SetTrails (Trails capacity validation, uninitialized
        /// SetTrails NullReferenceException, presized empty SetTrails clearing, disabled-trails
        /// preservation, double-precision trail clock and Play-time storage reservation) and
        /// ParticleSystemRenderer BakeMesh/BakeTrailsMesh/BakeTexture (obsolete useTransform
        /// option, non-uniform and negative scale transforms, mesh pivot/flip/tangent handling,
        /// and preserving pre-allocated texture tail bytes), measured on 6000.0.71f1
        /// (tests/projects/particletrailsbake). Other families keep the prior unmeasured paths.</summary>
        internal static bool ParticleTrailsAndBakeMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>6000.0's BakeTrailsMesh joins ribbon strips in its index count and rejects
        /// the resulting out-of-bounds indices. Regular ribbon rendering is unaffected.</summary>
        internal static bool ParticleRibbonBakeRejectsMultipleStrips => Major >= 6000;

        /// <summary>2D World particle collision collects up to maxCollisionShapes overlapping 2D
        /// shapes once per collision pass across the combined XY AABB of the pass's particles (or
        /// querying window at Medium/Low quality) and tests each particle against that shared
        /// shape set (measured on Unity 6000.0.71f1, tests/projects/particlerender
        /// collide/rules/2d/maxshapes and tests/projects/particlecollision2d). Other release
        /// families keep per-particle queries and report when a frame sees more than
        /// maxCollisionShapes shapes.</summary>
        internal static bool ParticleCollision2DSystemShapesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Medium and Low quality particle World collision voxel-cache scheduling and
        /// persistence measured on Unity 6000.0.71f1 (tests/projects/particlerender
        /// collide/cache/* and tests/projects/particlecollisioncache): only active playing/live
        /// non-paused systems participate in QualitySettings.particleRaycastBudget sharing, each
        /// system's per-frame ray budget rounds up to a multiple of four, Simulate passes a zero
        /// ray budget, newborn particles run collision passes in four-particle chunks (advancing
        /// the rolling ray offset across chunks), voxelSize clamps to at least 1e-4, cached
        /// voxel planes persist across voxelSize changes, and OnParticleCollision is still
        /// delivered to a deactivated collider's GameObject. Other release families retain the
        /// prior unmeasured voxel-cache paths.</summary>
        internal static bool ParticleCollisionVoxelCacheMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>6000.0.71f1 has no serialized PCM switch and ignores an injected m_EnablePCM
        /// (measured by physicsscenesettings). Older settings documents expose this legacy switch;
        /// their selectable SAT path is documented, but not yet measured by this fixture.</summary>
        internal static bool PhysicsPcmEnabled(bool projectValue) => Major >= 6000 || projectValue;

        /// <summary>The public physics material type was renamed in Unity 6.</summary>
        internal static string PhysicsMaterialPropertyTypeName => Major >= 6000 ? "PPtr<PhysicsMaterial>" : "PPtr<PhysicMaterial>";

        /// <summary>Contact point requests and compound collision-message routing, measured by
        /// contactmodify3d in 6000.0.71f1. Other releases retain unconditional point reporting and
        /// collider-plus-body delivery until
        /// measured (docs/COMPATIBILITY_GAPS.md).</summary>
        internal static bool SelectiveContactReportsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>ContinuousDynamic also sweeps Discrete dynamic targets, measured by
        /// physicsccdhinge geometry-controls in 6000.0.71f1. Other releases retain the previous
        /// exclusion until their pair eligibility is measured.</summary>
        internal static bool CcdDiscreteDynamicTargetsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Constrained velocity assignments and dynamic pose publication,
        /// measured by physicsccdhinge on 6000.0.71f1. Other releases remain unmeasured.</summary>
        internal static bool ConstrainedBodyStateMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Convex collider-local cooking and pose separation measured by physicsccdhinge
        /// on 6000.0.71f1. Other releases retain body-frame cooking until measured.</summary>
        internal static bool ConvexColliderFrameMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Collider updates, attachment transfers, static mesh actor replacement and
        /// idle-scene lifetime measured by physicsccdhinge in 6000.0.71f1.</summary>
        internal static bool ColliderLifetimeMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Hinge solver limit clamping and contact padding measured by physicsccdhinge in 6000.0.71f1.
        /// Other releases keep the previous unclamped limits and 0.01-radian default pad.</summary>
        internal static bool HingeLimitClampingMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>The project's release as numbers and stage letter (6000.0.71f1: 6000, 0, 71,
        /// 'f', 1); null when it cannot be read.</summary>
        internal static (int Major, int Minor, int Patch, char Stage, int Build)? Release => Current.Parsed;

        /// <summary>The measured release family of the project's release: every release of a
        /// family (MAJOR.MINOR; any patch, stage or build) gets the answers measured on the
        /// family's <see cref="MeasuredRelease"/>. Another family (6000.1, 6000.3) is another
        /// version and keeps the unmeasured behaviour until it is measured. The Rust side asks
        /// the same question (unbound_compat::MeasuredFamily).</summary>
        internal static ReleaseFamily Family
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => Current.Family;
        }

        /// <summary>The measured family of <paramref name="release"/> (for a release other than
        /// the project's).</summary>
        internal static ReleaseFamily FamilyOf(string release) => FamilyOf(Parse(release ?? ""));

        static ReleaseFamily FamilyOf((int Major, int Minor, int Patch, char Stage, int Build)? release)
            => release is { Major: 6000, Minor: 0 } ? ReleaseFamily.Unity6000_0 : ReleaseFamily.Unmeasured;

        /// <summary>The Editor release a family's answers were measured on; null for
        /// <see cref="ReleaseFamily.Unmeasured"/>.</summary>
        internal static string MeasuredRelease(ReleaseFamily family) => family switch
        {
            ReleaseFamily.Unity6000_0 => Measured6000_0,
            _ => null,
        };

        /// <summary>The release the 6000.0 family's answers were measured on.</summary>
        internal const string DefaultFamily = "6000.0";
        internal const string Measured6000_0 = "6000.0.71f1";

        /// <summary>Names the measured families in messages of the paths other families lack.</summary>
        internal const string MeasuredFamilies = "the Unity 6000.0 release family (measured on 6000.0.71f1)";

        // Parsed once per version string: hot paths (per draw, per particle) ask. The cache is
        // replaced whole, so another thread sees a consistent entry. Steady-state reads hit the
        // ReferenceEquals fast path with zero string comparison or allocation.
        static ParsedRelease Current
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get
            {
                var v = UnityEngine.ProjectInfo.UnityVersion;
                var cached = s_Release;
                if (ReferenceEquals(cached.RawVersion, v)) return cached;
                return UpdateCurrent(v);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static ParsedRelease UpdateCurrent(string v)
        {
            var normalized = v ?? "";
            var cached = s_Release;
            if (string.Equals(cached.Version, normalized, StringComparison.Ordinal))
            {
                var refreshed = new ParsedRelease(v, normalized, cached.Parsed, cached.Family, cached.Major);
                s_Release = refreshed;
                return refreshed;
            }
            var parsed = Parse(normalized);
            int dot = normalized.IndexOf('.');
            int major = int.TryParse(dot < 0 ? normalized.AsSpan() : normalized.AsSpan(0, dot), NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : 6000;
            var updated = new ParsedRelease(v, normalized, parsed, FamilyOf(parsed), major);
            s_Release = updated;
            return updated;
        }

        sealed class ParsedRelease
        {
            internal readonly string RawVersion;
            internal readonly string Version;
            internal readonly (int Major, int Minor, int Patch, char Stage, int Build)? Parsed;
            internal readonly ReleaseFamily Family;
            internal readonly int Major;
            internal ParsedRelease(string rawVersion, string version, (int, int, int, char, int)? parsed, ReleaseFamily family, int major)
            {
                RawVersion = rawVersion;
                Version = version;
                Parsed = parsed;
                Family = family;
                Major = major;
            }
        }

        static ParsedRelease s_Release = new ParsedRelease(null, "", null, ReleaseFamily.Unmeasured, 6000);

        static (int Major, int Minor, int Patch, char Stage, int Build)? Parse(string v)
        {
            var parts = v.Split('.');
            if (parts.Length != 3) return null;
            int stageAt = 0;
            while (stageAt < parts[2].Length && char.IsDigit(parts[2][stageAt])) stageAt++;
            if (stageAt == 0 || stageAt >= parts[2].Length - 1) return null;
            if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major)
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
                || !int.TryParse(parts[2].Substring(0, stageAt), NumberStyles.None, CultureInfo.InvariantCulture, out var patch)
                || !int.TryParse(parts[2].Substring(stageAt + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var build))
                return null;
            return (major, minor, patch, parts[2][stageAt], build);
        }

        /// <summary>Whether the shader keyword registry and keyword types below are measured for the
        /// project's release family: 6000.0, measured on 6000.0.71f1 (tests/projects/shaderkeywords
        /// Reference/unity-6000.0.71f1.jsonl). The Rust side gives keyword-space rules to the same
        /// family only (unbound_compat::ShaderKeywordRules). Other families are not measured: they
        /// keep the name-based behaviour (every name is a global keyword) with a warning, not an
        /// extrapolated table.</summary>
        internal static bool ShaderKeywordsMeasured => RenderingMeasured;

        /// <summary>The standalone ray tracing shader's main object, measured for distinct source
        /// names in cmdbuffers on 6000.0.71f1. This import has no disk cache.</summary>
        internal static long RayTracingShaderFileId => RenderingMeasured ? 4807578003741378534L
            : throw new NotSupportedException("Ray tracing shader asset identifiers are not measured for this Unity release.");

        /// <summary>The engine's built-in global shader keywords: the ones that exist before any is
        /// made (canonical global.builtin.types and global.all.contains, 6000.0.71f1 Linux Editor).
        /// Registered, not enabled: which keywords start enabled depends on quality, pipeline and
        /// context (none did in the measured batchmode capture) and is not a rule of this table.
        /// Null for a release whose registry is not measured.</summary>
        internal static string[] BuiltinGlobalKeywords => ShaderKeywordsMeasured ? s_BuiltinGlobalKeywords6000_0_71f1 : null;

        static readonly string[] s_BuiltinGlobalKeywords6000_0_71f1 =
        {
            "BILLBOARD_FACE_CAMERA_POS", "DIRECTIONAL", "DIRECTIONAL_COOKIE", "DIRLIGHTMAP_COMBINED", "DOTS_INSTANCING_ON",
            "DYNAMICLIGHTMAP_ON", "EDITOR_VISUALIZATION", "EFFECT_BILLBOARD", "EFFECT_BUMP", "EFFECT_EXTRA_TEX",
            "EFFECT_HUE_VARIATION", "EFFECT_SUBSURFACE", "ETC1_EXTERNAL_ALPHA", "FOG_EXP", "FOG_EXP2", "FOG_LINEAR",
            "GEOM_TYPE_BRANCH", "GEOM_TYPE_BRANCH_DETAIL", "GEOM_TYPE_FROND", "GEOM_TYPE_LEAF", "GEOM_TYPE_MESH",
            "INSTANCING_ON", "LIGHTMAP_ON", "LIGHTMAP_SHADOW_MIXING", "LIGHTPROBE_SH", "LOD_FADE_CROSSFADE", "POINT",
            "POINT_COOKIE", "PROCEDURAL_INSTANCING_ON", "SHADOWS_CUBE", "SHADOWS_DEPTH", "SHADOWS_SCREEN",
            "SHADOWS_SHADOWMASK", "SHADOWS_SINGLE_CASCADE", "SHADOWS_SOFT", "SHADOWS_SPLIT_SPHERES", "SOFTPARTICLES_ON",
            "SPOT", "STEREO_CUBEMAP_RENDER_ON", "STEREO_INSTANCING_ON", "STEREO_MULTIVIEW_ON",
            "UNITY_DEVICE_SUPPORTS_INLINE_RAY_TRACING", "UNITY_DEVICE_SUPPORTS_NATIVE_16BIT",
            "UNITY_DEVICE_SUPPORTS_WAVE_128", "UNITY_DEVICE_SUPPORTS_WAVE_16", "UNITY_DEVICE_SUPPORTS_WAVE_32",
            "UNITY_DEVICE_SUPPORTS_WAVE_64", "UNITY_DEVICE_SUPPORTS_WAVE_8", "UNITY_DEVICE_SUPPORTS_WAVE_ANY",
            "UNITY_HDR_ON", "UNITY_SINGLE_PASS_STEREO", "VERTEXLIGHT_ON", "_EMISSION", "_WINDQUALITY_BEST",
            "_WINDQUALITY_BETTER", "_WINDQUALITY_FAST", "_WINDQUALITY_FASTEST", "_WINDQUALITY_NONE", "_WINDQUALITY_PALM",
        };

        /// <summary>The shader property names the engine gives ids when it starts, before any
        /// project content, in the order of their ids (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/propertyids builtin.before_project: the same in a project of every
        /// built-in module). Null for a release whose order is not measured. Names the Editor gives
        /// ids later in a session (the shaders it loads itself) are not among them, and the ids'
        /// values (negative for some, one shared by each group of legacy aliases) are not modelled:
        /// only their order.</summary>
        internal static string[] EnginePropertyNames => RenderingMeasured ? s_EnginePropertyNames6000_0 ??= ReadEnginePropertyNames(DefaultFamily) : null;

        static string[] s_EnginePropertyNames6000_0;

        static string[] ReadEnginePropertyNames(string family)
        {
            using var stream = typeof(Compat).Assembly.GetManifestResourceStream("Unbound.property-ids-" + family + ".txt")
                ?? throw new InvalidOperationException($"Unbound: the engine's shader property names of {family} are not embedded");
            var names = new System.Collections.Generic.List<string>(512);
            using var reader = new System.IO.StreamReader(stream);
            for (string line; (line = reader.ReadLine()) != null;)
            {
                if (line.Length > 0)
                    names.Add(line);
            }
            if (names.Count == 0)
                throw new InvalidOperationException($"Unbound: the engine's shader property names of {family} are empty");
            return names.ToArray();
        }

        /// <summary>Canvas.renderOrder across all active sorting canvases (mode group -> sortingOrder
        /// ascending for Overlay, planeDistance then camera-space Z descending for ScreenSpaceCamera ->
        /// instance ID ascending, with inactive/disabled/non-overriding canvases returning the active
        /// sorting count), sortingLayerID setter ignoring Overlay, ScreenSpaceCamera with null camera,
        /// and non-overriding nested writes and validating known layer IDs, disabled nested Canvas
        /// breaking ParentCanvas() inheritance, and overriding canvases drawing under disabled parents
        /// measured on Unity 6000.0.71f1 (tests/projects/canvasrenderorder). Other release families keep
        /// the earlier overlay-only renderOrder and draw ordering.</summary>
        internal static bool CanvasRenderOrderMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Per-object light and reflection probe index lists on CullingResults
        /// (lightIndexCount, reflectionProbeIndexCount, lightAndReflectionProbeIndexCount,
        /// FillLightAndReflectionProbeIndices, SetReflectionProbeIndexMap, and unity_LightData.x
        /// per-object light index offsets) measured on Unity 6000.0.71f1
        /// (tests/projects/cullindexlists). Other release families keep reporting Stubs.Ignored.</summary>
        internal static bool CullingIndexListsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>The keywords of a shader's keyword space whose type is built-in (the four stereo
        /// keywords every space starts with; canonical *.space.keywords, 6000.0.71f1). Null for a
        /// release whose types are not measured: every keyword is then user-defined.</summary>
        internal static string[] ImplicitShaderKeywords => ShaderKeywordsMeasured ? s_ImplicitShaderKeywords6000_0_71f1 : null;

        /// <summary><c>UnityEditor.Utils</c> (<c>Program</c>, <c>ProcessOutputStreamReader</c>,
        /// <c>Paths</c> validation/temp/relative helpers), <c>EditorUtility</c> (dialog opt-out,
        /// <c>DisplayDialogComplex</c> validation and cancel-alt selection, <c>IsHiddenInInspector</c>,
        /// <c>Internal_CreateGameObjectWithHideFlags</c>, <c>NaturalCompareObjectNames</c>,
        /// <c>IsAutoRefreshEnabled</c>, <c>activePlayModeTint</c>, obsolete asset/prefab wrappers,
        /// internal <c>DisplayCustomMenu*</c> overloads), <c>SceneView.GetDefaultParentObjectIfSet</c>,
        /// and <c>GameObjectUtility</c> (<c>DisplayUpdateChildrenDialogIfNeeded</c>,
        /// <c>SetDefaultParentForNewObject</c>) measured on Unity 6000.0.71f1
        /// (<c>tests/projects/editorutilsprogram</c>). Other release families keep reporting
        /// <c>Stubs.NotImplemented</c> on the new members and retain prior unmeasured defaults.</summary>
        internal static bool EditorUtilsProgramMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><c>UnityEditor.AssetsMenuUtility</c>, <c>TransformUtils</c>, remaining
        /// <c>Tools</c>/<c>Selection.DoAllGOsHaveConstrainProportionsEnabled</c>, pure
        /// <c>Editor</c>/<c>EditorGUIUtility</c>/<c>InternalEditorUtility</c>/<c>EditorUtility</c>
        /// helpers measured on Unity 6000.0.71f1 (<c>tests/projects/editortoolsutils</c>).
        /// Other release families report <c>Stubs.NotImplemented</c> on the new members and retain
        /// prior unmeasured defaults.</summary>
        internal const string EditorToolsUtilsFamily = "6000.0";
        internal static bool EditorToolsUtilsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><c>EditorUtility.CollectDependencies</c>, <c>AssetDatabase.FindAssetGUIDs</c>,
        /// and <c>AssetDatabase.GetTextMetaDataPathFromAssetPath</c> behaviour measured on Unity
        /// 6000.0.71f1 (<c>tests/projects/collecthierarchydeps</c>). Other release families keep
        /// reporting <c>Stubs.NotImplemented</c> on those members and retain prior unmeasured
        /// <c>FindAssets</c> folder handling.</summary>
        internal const string CollectHierarchyDepsFamily = "6000.0";
        internal static bool CollectHierarchyDepsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><c>ColorPickerHDRConfig</c>, obsolete <c>ColorPickerHDRConfig</c> overloads of
        /// <c>EditorGUI.ColorField</c>, <c>EditorGUILayout.ColorField</c>, and
        /// <c>MaterialEditor.TexturePropertyWithHDRColor</c>, <c>AsyncGPUReadback.RequestIntoNativeArrayAsync</c>
        /// / <c>RequestIntoNativeSliceAsync</c>, <c>PlatformKeywordSet</c>, <c>ShaderSnippetData</c>,
        /// <c>ShaderCompilerData</c>, <c>GraphicsToolLifetimeAnalytic</c>, and
        /// <c>GraphicsToolUsageAnalytic</c> measured on Unity 6000.0.71f1
        /// (<c>tests/projects/hdrreadbacksrp</c>). Other release families keep reporting
        /// <c>Stubs.NotImplemented</c> on those members.</summary>
        internal const string HdrReadbackSrpFamily = "6000.0";
        internal static bool HdrReadbackSrpMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><c>GameObjectUtility</c> (duplicate and missing-script helpers),
        /// <c>UnityEditor.Callbacks</c> ordering attributes and <c>OrderedCallbackCollection</c>,
        /// <c>EditorGUIUtility</c> scopes and resource-cleanup helpers,
        /// <c>ApplicationTitleDescriptor</c> / <c>EditorApplication</c> main-window title helpers,
        /// <c>AssetPreview</c> / <c>AssetPreviewUpdater</c>, <c>BuildPipeline</c> /
        /// <c>PostprocessBuildPlayer</c> pure queries, and <c>EditorUtility.ParseMenuName</c>
        /// measured on Unity 6000.0.71f1 (<c>tests/projects/editorgocallbacks</c>).
        /// Other release families report <c>Stubs.NotImplemented</c> on the new members.</summary>
        internal const string EditorGoCallbacksFamily = "6000.0";
        internal static bool EditorGoCallbacksMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><c>TextEventManager</c>, <c>FastAction</c> family, <c>TextResourceManager</c>
        /// cache rebuild/re-keying, <c>FontEngineEditorUtilities.SetAtlasTextureIsReadable</c>,
        /// <c>TextCorePropertyDrawerUtilities</c>/<c>GlyphProxy</c>, and
        /// <c>AnimationMode</c> playback mode and lifecycle events measured on Unity 6000.0.71f1
        /// (<c>tests/projects/textcoreevents</c>, <c>tests/projects/textcorepropertydrawer</c>).
        /// Other release families keep reporting <c>Stubs.NotImplemented</c> on those members and
        /// retain prior unmeasured behaviour.</summary>
        internal static bool TextCoreAndAnimationEventsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Non-visual Editor GUI, Handles, HandleUtility, EditorStyles, and drawer helpers
        /// (<c>EditorGUIUtility.IsGizmosAllowedForObject</c>, <c>Handles.GetMainGameViewSize</c>,
        /// <c>PlayModeView.GetMainPlayModeViewTargetSize</c>, <c>Handles.SnapValue</c>,
        /// <c>HandleUtility.DistanceToDiamond</c>/<c>DistanceToDiamondInternal</c>,
        /// <c>EditorStyles</c> fonts/knob sizes/styles,
        /// <c>EditorGUILayout.DelayedTextField(SerializedProperty, ...)</c>,
        /// <c>EditorGUI.CycleButton</c>, <c>EditorGUILayout.CycleButton</c>, and
        /// <c>CanCacheInspectorGUI</c>) measured on Unity 6000.0.71f1
        /// (<c>tests/projects/editorguirest</c>). Other release families report
        /// <c>Stubs.NotImplemented</c> on the new members.</summary>
        internal const string EditorGuiRestFamily = "6000.0";
        internal static bool EditorGuiRestMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Static, abstract, and internal 2D and TerrainTools editor helpers
        /// (<c>UnityEditorInternal.SpriteMaskUtility.EnableDebugMode</c>,
        /// <c>TerrainUtility.ValidTerrainsExist</c>/<c>ClearConnectivity</c>/<c>CollectTerrains</c>,
        /// <c>ITerrainPaintToolWithOverlays</c>, <c>TerrainPaintTool&lt;T&gt;</c>,
        /// <c>TerrainPaintToolWithOverlaysBase</c>/<c>TerrainPaintToolWithOverlays&lt;T&gt;</c>,
        /// <c>BrushesOverlay</c>, <c>PaintDetailsToolUtility</c> (including
        /// <c>ClampedDetailPatchesGUI</c>/<c>DrawClampedDetailPatchGUI</c>),
        /// <c>TerrainData.GetClampedDetailPatches</c>, <c>AnnotationWindow.ShowTerrainDebugWarnings</c>,
        /// <c>TerrainInspectorUtility</c>,
        /// <c>TerrainEditorUtility</c>, <c>PaintTreesUtils</c>, <c>TerrainInspectorUtil</c>,
        /// <c>GraphicsSettings.GetDefaultMaterial</c>/<c>GetDefaultShader</c>,
        /// <c>ShaderUtil.HasTangentChannel</c>, and <c>EditorGUILayout.PowerSlider</c>) measured on
        /// Unity 6000.0.71f1 (<c>tests/projects/terraintoolsstatic</c>,
        /// <c>tests/projects/terraindetailclamped</c>). Other release families report
        /// <c>Stubs.NotImplemented</c> on the new members.</summary>
        internal const string EditorTerrainToolsStaticFamily = "6000.0";
        internal static bool EditorTerrainToolsStaticMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Non-visual <c>SceneView</c> (camera/lifecycle, filtering, outline color,
        /// <c>onValidateCameraMode</c>/<c>IsCameraDrawModeEnabled</c>, <c>FixNegativeSize</c>,
        /// <c>LookAt</c>/<c>LookAtDirect</c>/<c>Frame</c>/<c>MoveToView</c>/<c>AlignViewToObject</c>/
        /// <c>AddCursorRect</c>), <c>PlayModeView.RepaintAll</c>, <c>EditorWindow</c> helpers
        /// (<c>GetWindowDontShow</c>, <c>baseRootVisualElement</c>, <c>RepaintImmediately</c>,
        /// <c>OnResized</c>, <c>OnBackingScaleFactorChanged</c>, <c>DisableViewDataPersistence</c>,
        /// <c>ShowTooltip</c>, <c>ShowWithMode</c>, <c>ShowPopupWithMode</c>),
        /// <c>InspectorWindow</c>/<c>ActiveEditorTracker</c> lock and refresh helpers,
        /// <c>GUIStyle.SetMouseTooltip</c>, <c>GUIUtility.s_EditorScreenPointOffset</c>, and
        /// <c>EditorGUI</c>/<c>EditorGUILayout</c> <c>IconButton</c>/
        /// <c>DelayedFloatField(SerializedProperty, ...)</c> helpers, and
        /// <c>SceneViewGrid</c>/<c>DrawGridParameters</c>/<c>SceneView.sceneViewGrids</c>/
        /// <c>SceneView.ResetGridPivot</c> measured on Unity 6000.0.71f1
        /// (<c>tests/projects/sceneviewhelpers</c>, <c>tests/projects/sceneviewgrid</c>). Other
        /// release families report <c>Stubs.NotImplemented</c> on the new members.</summary>
        internal const string SceneViewHelpersFamily = "6000.0";
        internal static bool SceneViewHelpersMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary><c>UnityEditorInternal.InternalSpriteUtility</c>, <c>UnityEditor.PreviewHelpers</c>,
        /// <c>UnityEditor.SpriteUtilityWindow</c> apply/show callbacks, <c>UnityEditor.TextureUtil</c>
        /// mip/GPU/texel/storage/usage helpers, <c>UnityEditor.SavedRenderTargetState</c>,
        /// <c>EditorGUIUtility.GUITextureBlit2SRGBMaterial</c>/<c>SetRenderTextureNoViewport</c>,
        /// <c>ShaderUtil.rawViewportRect</c>/<c>rawScissorRect</c>, <c>UnityEditor.SpriteUtility</c>,
        /// <c>UnityEditor.SpriteInspector</c>, <c>UnityEditor.TileBaseEditor</c>, and
        /// <c>UnityEditor.TileEditor</c> measured on Unity 6000.0.71f1
        /// (<c>tests/projects/spriteeditorutils</c>, <c>tests/projects/tileeditor</c>). Other release
        /// families report <c>Stubs.NotImplemented</c> on the new members.</summary>
        internal const string EditorSpriteUtilsFamily = "6000.0";
        internal static bool EditorSpriteUtilsMeasured => Family == ReleaseFamily.Unity6000_0;
        /// <summary><c>VisualEffectUtility.GetExpression*</c> (all 12 typed queries),
        /// <c>VisualEffectResource.{SetValueSheet,ValidateAsset,SetAssetPath,DeleteAtPath,ShowGeneratedShaderFile}</c>,
        /// and <c>VFXManager.ResyncMaterials</c> measured on Unity 6000.0.71f1
        /// (<c>tests/projects/vfxresourcerest</c>). Other release families keep reporting
        /// <c>Stubs.NotImplemented</c> on those members.</summary>
        internal const string VfxResourceRestFamily = "6000.0";
        internal static bool VfxResourceRestMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Uncompressed 32-bit BGRA 2D DDS imports keep <c>TextureFormat.ARGB32</c> storage
        /// (<c>graphicsFormat</c> 88/87 and ARGB raw bytes), measured on Unity 6000.0.71f1
        /// (<c>tests/projects/ihvsources</c> <c>RGBA8.dds</c>). Uncompressed BGRA DDS cubemaps and
        /// other release families keep <c>RGBA32</c> storage.</summary>
        internal static bool IhvArgb32StorageMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><c>Editor</c> header/default-inspector/foldout/notification/post-icon helpers
        /// (<c>DoDrawDefaultInspector</c>, <c>DrawHeader</c>, <c>OnHeaderGUI</c>,
        /// <c>OnHeaderControlsGUI</c>, <c>ShowOpenButton</c>, <c>OnHeaderIconGUI</c>,
        /// <c>OnHeaderTitleGUI</c>, <c>DrawHeaderHelpAndSettingsGUI</c>, <c>DrawHeaderGUI</c>,
        /// <c>CheckForMainObjectNameMismatch</c>, <c>DrawNotification</c>,
        /// <c>DrawPostIconContent</c>, <c>DrawFoldoutInspector</c>), <c>EditorWindow</c> and
        /// <c>PopupWindow</c> dropdown overloads (<c>ShowAsDropDown</c>,
        /// <c>ShowAsDropDownFitToScreen</c>, <c>PopupWindow.Show</c>, <c>PopupWindow.Init</c>,
        /// <c>PopupWindow.OnGUI</c>), <c>GenericMenu</c> internal members (<c>MenuItem</c>,
        /// <c>menuItems</c>, <c>DropDown</c>, <c>DropDownScreenSpace</c>, <c>Popup</c>,
        /// <c>ObjectContextDropDown</c>), <c>EditorGUI</c> dropdown/delimiter/help helpers
        /// (<c>GUIContents</c>, <c>HelpIconButton</c>, <c>LargeSplitButtonWithDropdownList</c>,
        /// <c>ButtonWithDropdownList</c>, <c>DrawDelimiterLine</c>), and
        /// <c>GUI.scrollViewStates</c> measured on Unity 6000.0.71f1
        /// (<c>tests/projects/editorheaderdropdowns</c>). Other release families report
        /// <c>Stubs.NotImplemented</c> on the new members.</summary>
        internal const string EditorHeaderDropdownsFamily = "6000.0";
        internal static bool EditorHeaderDropdownsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><c>UnityEditor.AI.NavMeshEditorHelpers</c> and legacy
        /// <c>UnityEditor.AI.NavMeshBuilder</c> bake helpers measured on Unity 6000.0.71f1
        /// (<c>tests/projects/navmesheditor</c>). Other release families keep reporting
        /// <c>Stubs.NotImplemented</c> on those members.</summary>
        internal const string NavMeshEditorRestFamily = "6000.0";
        internal static bool NavMeshEditorRestMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><see cref="UnityEngine.TerrainData.heightmapTexture"/> and
        /// <see cref="UnityEngine.TerrainData.holesTexture"/> render textures and invalidation
        /// lifecycle measured on Unity 6000.0.71f1 (<c>tests/projects/terraintextures</c>). Other
        /// release families keep the unsupported warning and return null.</summary>
        internal const string TerrainTexturesFamily = "6000.0";
        internal static bool TerrainTexturesMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Instanced terrain heightmap rendering (<see cref="UnityEngine.Terrain.drawInstanced"/>
        /// drawing shared patch grids with <c>INSTANCING_ON</c>, <c>_TerrainHeightmapTexture</c>,
        /// <c>_TerrainNormalmapTexture</c>, <c>_TerrainHeightmapRecipSize</c>,
        /// <c>_TerrainHeightmapScale</c>, and per-patch <c>_TerrainPatchInstanceData</c>) measured
        /// on Unity 6000.0.71f1. Other release families retain the mesh-patch fallback.</summary>
        internal const string TerrainInstancedRenderingFamily = "6000.0";
        internal static bool TerrainInstancedRenderingMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Terrain paint context, brush utilities, detail brush helpers, and sprite
        /// metadata (<c>UnityEngine.TerrainTools.BrushTransform</c>, <c>PaintContext</c>,
        /// <c>TerrainPaintUtility</c>, <c>UnityEditor.TerrainTools.TerrainPaintUtilityEditor</c>,
        /// <c>PaintTreesDetailsContext</c>, <c>DetailBrushBounds</c>,
        /// <c>DetailBrushRepresentation</c>, <c>OnInspectorGUIContext</c>, <c>OnPaintContext</c>,
        /// <c>OnSceneGUIContext</c>, and <c>UnityEditor.SpriteMetaData</c>) measured on Unity 6000.0.71f1
        /// (<c>tests/projects/terrainpaintcontext</c>). Other release families report
        /// <c>Stubs.NotImplemented</c> on the new members.</summary>
        internal const string EditorTerrainPaintContextFamily = "6000.0";
        internal static bool EditorTerrainPaintContextMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><c>Handles</c> 3D manipulator controls (<c>Slider</c>, <c>Slider2D</c>,
        /// <c>FreeMoveHandle</c>, <c>Disc</c>, <c>FreeRotateHandle</c>, <c>ScaleSlider</c>,
        /// <c>ScaleValueHandle</c>, <c>RadiusHandle</c>, <c>Button</c>, <c>PositionHandle</c>,
        /// <c>DoPositionHandle</c>, <c>RotationHandle</c>, <c>DoRotationHandle</c>,
        /// <c>ScaleHandle</c>, <c>DoScaleHandle</c>, <c>TransformHandle</c>, internal
        /// <c>UnityEditorInternal</c> handle helpers, and <c>Handles</c>/<c>HandleUtility</c>
        /// color/hover/mesh/constraint helpers) measured on Unity 6000.0.71f1
        /// (<c>tests/projects/handlesmanipulators</c>). Other release families report
        /// <c>Stubs.NotImplemented</c> on the new members.</summary>
        internal const string EditorHandlesManipulatorsFamily = "6000.0";
        internal static bool EditorHandlesManipulatorsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><see cref="UnityEngine.RenderTexture.ConvertToEquirect"/>,
        /// <see cref="UnityEditor.UnwrapParam"/>, <see cref="UnityEditor.Unwrapping"/>, and
        /// <see cref="UnityEditor.MeshUtility.SetPerTriangleUV2"/> measured on Unity 6000.0.71f1
        /// (<c>tests/projects/graphicscore2</c>). Other release families keep reporting
        /// <c>Stubs.NotImplemented</c> on those members.</summary>
        internal const string GraphicsCoreRestFamily = "6000.0";
        internal static bool GraphicsCoreRestMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><c>ModelImporter</c> settings/properties/aliases/<c>sourceAvatar</c>/<c>ExtractTextures</c>
        /// and <c>AudioImporter</c> per-platform sample setting overrides
        /// (<c>ContainsSampleSettingsOverride</c>, <c>GetOverrideSampleSettings</c>,
        /// <c>SetOverrideSampleSettings</c>, <c>ClearSampleSettingOverride</c>, and internal
        /// helpers) measured on Unity 6000.0.71f1 (<c>tests/projects/modelaudioimporters</c>).
        /// Other release families report <c>Stubs.NotImplemented</c> on the new members.</summary>
        internal const string ModelAudioImportersFamily = "6000.0";
        internal static bool ModelAudioImportersMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><c>TextureImporter.spritesheet</c> and <c>textureFormat</c>,
        /// <c>AssetDatabase.GetAssetDependencyHash</c> and <c>GetAllLabels</c>,
        /// <c>EditorUtility.SaveBuildPanel</c> and <c>OpenWithDefaultApp</c>, and
        /// <c>AssetImporterEditor.DrawPreview</c> / <c>preview</c> measured on Unity 6000.0.71f1
        /// (<c>tests/projects/assetdbtexturerest</c>). Other release families report
        /// <c>Stubs.NotImplemented</c> on those members.</summary>
        internal const string AssetDbTextureRestFamily = "6000.0";
        internal static bool AssetDbTextureRestMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><c>ScriptableWizard</c>, <c>TerrainWizard</c>, <c>TerrainDetailMeshWizard</c>,
        /// <c>TerrainDetailTextureWizard</c>, <c>TerrainLayerInspector</c>,
        /// <c>TerrainLayerUtility.ShowTerrainLayerGUI</c>, <c>PreviewGUI</c>, and
        /// <c>TerrainToolShortcutContext</c> measured on Unity 6000.0.71f1
        /// (<c>tests/projects/terrainwizardslayers</c>). Other release families report
        /// <c>Stubs.NotImplemented</c> on the new members.</summary>
        internal const string TerrainWizardsAndLayersFamily = "6000.0";
        internal static bool TerrainWizardsAndLayersMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><c>ProfilerModule</c>, <c>ProfilerModuleViewController</c>,
        /// <c>ProfilerModuleTypeValidator</c>, <c>StandardDetailsViewController</c>,
        /// <c>ProfilerEditorUtility</c>, <c>MemoryProfiler</c>, and frame data views
        /// (<c>FrameDataView</c>, <c>RawFrameDataView</c>, <c>HierarchyFrameDataView</c>)
        /// measured on Unity 6000.0.71f1 (<c>tests/projects/profilerview</c>). Other release
        /// families report <c>Stubs.NotImplemented</c> on the new members.</summary>
        internal const string ProfilerViewFamily = "6000.0";
        internal static bool ProfilerViewMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><c>MonoInstallationFinder</c>, <c>NetStandardFinder</c>, <c>CommandLineFormatter</c>,
        /// <c>ManagedProgram</c>, <c>MonoLibraryHelpers.GetSystemReferenceDirectories</c>,
        /// <c>CompilationPipeline.GetSystemAssemblyDirectories</c>/<c>GetScriptAssemblies</c>/
        /// <c>ToAssemblies</c>, <c>CustomScriptAssembly</c>/<c>CustomScriptAssemblyData</c>/
        /// <c>DefineConstraintsHelper</c>/<c>UnityCodeGenHelpers</c>/<c>AssetPath</c>,
        /// <c>EditorCompilation.FindCustomScriptAssemblyFromScriptPath</c>,
        /// <c>EditorCompilationInterface.Get/SetCompileScriptsOutputDirectory</c>, and
        /// <c>EditorUtility.RequestScriptReload</c>/<c>InternalEditorUtility.IsScriptReloadRequested</c>
        /// measured on Unity 6000.0.71f1 (<c>tests/projects/scriptcompilation</c>,
        /// <c>tests/projects/scriptreload</c>). Other release families report
        /// <c>Stubs.NotImplemented</c> or <c>Stubs.Ignored</c> on the new members.</summary>
        internal const string ScriptCompilationFamily = "6000.0";
        internal static bool ScriptCompilationMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><c>AssetDatabase.ExportPackage</c>, <c>AssetDatabase.ExtractAsset</c>, and
        /// <c>EditorUtility.CompressTexture</c> measured on Unity 6000.0.71f1
        /// (<c>tests/projects/packageextractcompress</c>). Other release families report
        /// <c>Stubs.NotImplemented</c> on those members.</summary>
        internal const string PackageExtractCompressFamily = "6000.0";
        internal static bool PackageExtractCompressMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><see cref="UnityEditor.Embree.GpuBvh"/>,
        /// <see cref="UnityEditor.Embree.GpuBvhBuildOptions"/>, and
        /// <see cref="UnityEditor.Embree.GpuBvhPrimitiveDescriptor"/> measured on Unity
        /// 6000.0.71f1 (<c>tests/projects/embreegpubvh</c>). Other release families report
        /// <c>Stubs.NotImplemented</c> on those members.</summary>
        internal const string EmbreeGpuBvhFamily = "6000.0";
        internal static bool EmbreeGpuBvhMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><see cref="UnityEngine.WebCamTexture"/> default linear buffer
        /// <c>graphicsFormat</c>, <c>isReadable</c>, no-camera <c>deviceName</c>,
        /// <c>autoFocusPoint</c>/<c>internalAutoFocusPoint</c>, and non-running
        /// <c>GetPixel</c>/<c>GetPixels</c>/<c>GetPixels32</c> behaviour measured on Unity
        /// 6000.0.71f1 (<c>tests/projects/webcamdefaults</c>). Other release families keep the
        /// unmeasured defaults and report <c>Stubs.NotImplemented</c> on pixel readbacks and
        /// <c>internalAutoFocusPoint</c>.</summary>
        internal const string WebCamTextureDefaultsFamily = "6000.0";
        internal static bool WebCamTextureDefaultsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><see cref="UnityEngine.Video.VideoAudioOutputMode.APIOnly"/> and
        /// <see cref="UnityEngine.Experimental.Video.VideoPlayerExtensions.GetAudioSampleProvider"/>
        /// measured on Unity 6000.0.71f1 (<c>tests/projects/videoaudioapi</c>). Other release
        /// families keep reporting <c>Stubs.Ignored</c> / <c>Stubs.NotImplemented</c>.</summary>
        internal static bool VideoAudioApiOnlyMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><see cref="UnityEngine.QualitySettings.globalTextureMipmapLimit"/> on the
        /// Metal graphics device (8-texel minimum side floor, frozen unreadable uploads,
        /// <c>Texture2D</c> and <c>Texture2DArray</c>) measured on Unity 6000.0.71f1
        /// (<c>tests/projects/mipmaplimit</c>). Other release families keep the unmeasured Metal
        /// warning.</summary>
        internal static bool TextureMipmapLimitMetalMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><see cref="UnityEngine.TextureMipmapLimitGroups"/>,
        /// <see cref="UnityEngine.QualitySettings.GetTextureMipmapLimitSettings"/>/
        /// <see cref="UnityEngine.QualitySettings.SetTextureMipmapLimitSettings"/>, and per-texture
        /// <c>mipmapLimitGroup</c> / <see cref="UnityEngine.MipmapLimitDescriptor"/> measured on
        /// Unity 6000.0.71f1 on OpenGL Core and Metal (<c>tests/projects/mipmaplimitgroups</c>).
        /// Other release families keep reporting <c>Stubs.Ignored</c> /
        /// <c>Stubs.NotImplemented</c>.</summary>
        internal static bool MipmapLimitGroupsMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>Texture mipmap streaming calculation (<see cref="UnityEngine.Texture2D.calculatedMipmapLevel"/>,
        /// <see cref="UnityEngine.Texture2D.desiredMipmapLevel"/>, <see cref="UnityEngine.Texture2D.loadedMipmapLevel"/>),
        /// <see cref="UnityEngine.StreamingController"/>, streaming counters, and texture memory totals
        /// measured on Unity 6000.0.71f1 (<c>tests/projects/mipstreaming</c>). Other release families
        /// keep the previous unmeasured fallbacks and loud notices.</summary>
        internal static bool MipmapStreamingMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary>In-place <see cref="UnityEditor.TextureImporter"/> and
        /// <see cref="UnityEditor.ModelImporter"/> reimports (via <c>SaveAndReimport</c>,
        /// <c>AssetDatabase.Refresh</c>, and <c>AssetDatabase.ImportAsset</c>, preserving object
        /// identities and instance IDs while adding or destroying texture Sprite sub-assets) and
        /// <see cref="UnityEditor.ShaderUtil"/> compiler message queries/clearing, measured on
        /// Unity 6000.0.71f1 (<c>tests/projects/importerreimport</c>). Other release families keep
        /// the previous unmeasured behaviour.</summary>
        internal const string ImporterReimportFamily = "6000.0";
        internal static bool ImporterReimportMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><see cref="UnityEngine.FrameTimingManager"/> on the macOS Metal graphics device
        /// (hardware Metal GPU frame time, CPU timer frequency <c>999999999</c>, GPU timer frequency
        /// <c>1000000000</c>, <c>GetVSyncsPerSecond</c> returning the rounded refresh rate,
        /// <c>syncInterval == 1</c>, <c>cpuTimeFrameComplete == cpuTimePresentCalled</c>, and
        /// <c>widthScale</c>/<c>heightScale</c> following <see cref="UnityEngine.ScalableBufferManager"/>)
        /// measured on Unity 6000.0.71f1 (<c>tests/projects/macframetiming</c>,
        /// <c>tests/projects/asyncread</c>). Other platforms and release families keep the prior
        /// behaviour.</summary>
        internal static bool FrameTimingMetalMeasured => Family == ReleaseFamily.Unity6000_0;

        /// <summary><see cref="Unity.TLS.LowLevel.Binding"/> handshake step tracking, failure reset
        /// and re-entry, server-side peer hostname verification in mutual TLS, post-handshake
        /// read/write error-state persistence, and <c>unitytls_client_set_cookie_info</c> return
        /// codes measured on Unity 6000.0.71f1 (<c>tests/projects/unitytls</c>,
        /// <c>tests/projects/transporttls</c>). Other release families keep the earlier unmeasured
        /// binding behaviour.</summary>
        internal static bool UnityTlsMeasured => Family == ReleaseFamily.Unity6000_0;

        static readonly string[] s_ImplicitShaderKeywords6000_0_71f1 =
        {
            "STEREO_INSTANCING_ON", "UNITY_SINGLE_PASS_STEREO", "STEREO_MULTIVIEW_ON", "STEREO_CUBEMAP_RENDER_ON",
        };
    }

    /// <summary>A Unity release family (MAJOR.MINOR) with measured answers (see
    /// <see cref="Compat.Family"/>).</summary>
    internal enum ReleaseFamily
    {
        /// <summary>No measured answers: every gate keeps its unmeasured behaviour.</summary>
        Unmeasured,
        /// <summary>Unity 6000.0, measured on 6000.0.71f1.</summary>
        Unity6000_0,
    }
}
