using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Unbound.Runtime;
using UnityEngine;

namespace Unbound.Host;

/// <summary>What the native side tells the engine about the game it starts.</summary>
public sealed class GameConfig
{
    public string ProjectPath { get; set; } = "";
    public string ProjectRoot { get; set; } = "";
    public string ProjectData { get; set; } = "";
    public string UnityVersion { get; set; } = "";
    /// <summary>The release's build revision ("" when the host does not know it).</summary>
    public string UnityRevision { get; set; } = "";
    /// <summary>The graphics device the host chose (GraphicsDeviceType's name).</summary>
    public string GraphicsDevice { get; set; } = "";
    /// <summary>Its rendering threading mode (RenderingThreadingMode's name).</summary>
    public string RenderingThreadingMode { get; set; } = "";
    public List<string> Features { get; set; } = new();
    public string ProductName { get; set; } = "";
    public string CompanyName { get; set; } = "";
    /// <summary>ProjectSettings productGUID as written (hex, low nibble first).</summary>
    public string ProductGuid { get; set; } = "";
    public string Identifier { get; set; } = "";
    public string BundleVersion { get; set; } = "";
    public string PersistentDataPath { get; set; } = "";
    /// <summary>A PlayerPrefs file of the run's own (`unbound run --player-prefs`); null: the Editor's.</summary>
    public string PlayerPrefsPath { get; set; }
    public string FacadeDir { get; set; } = "";
    public string FirstScene { get; set; } = "";
    public bool EditMode { get; set; }
    /// <summary>Interactive <c>unbound edit</c> MCP session: keeps a collectible domain for
    /// in-process reloads, snapshots Edit scenes across Play mode, and renders the Edit view.</summary>
    public bool InteractiveEditMode { get; set; }
    /// Opt-in in-memory RAM cache of decoded scene documents across Edit/Play transitions (OFF by default).
    public bool PlayModeRamCache { get; set; }
    public List<string> CommandLine { get; set; } = new();
    public List<string> VirtualPlayers { get; set; } = new();
    public bool ReadOnly { get; set; }
    /// <summary><c>debug</c> or <c>release</c>: the Code Optimization scripts were compiled with.</summary>
    public string CodeOptimization { get; set; } = "release";
    public ScriptCompilerConfig ScriptCompiler { get; set; } = new();
    public List<BuildSceneConfig> BuildScenes { get; set; } = new();
    public List<AssemblyConfig> Assemblies { get; set; } = new();
    public List<string> Tags { get; set; } = new();
    public List<string> RenderingLayers { get; set; } = new();
    public List<string> Layers { get; set; } = new();
    public List<AxisConfig> InputAxes { get; set; } = new();
    /// <summary>TimeManager's fixed timestep, not rounded to float.</summary>
    public double FixedDeltaTime { get; set; } = 0.02;
    /// <summary>Whether TimeManager stored the step as ticks over a rate (kept as it is) rather
    /// than as a plain number (converted like the fixedDeltaTime setter).</summary>
    public bool FixedDeltaTimeTicks { get; set; }
    public float MaximumDeltaTime { get; set; } = 0.3333333f;
    public float MaximumParticleDeltaTime { get; set; } = 0.03f;
    public float TimeScale { get; set; } = 1f;
    public bool SimulateTouch { get; set; }
    /// <summary>The Game view's size (the window's) before the first frame; 0 without a window.</summary>
    public int ScreenWidth { get; set; }
    public int ScreenHeight { get; set; }
    /// <summary>Player Settings' active input handling: 0 Input Manager, 1 Input System package, 2 both.</summary>
    public int ActiveInputHandler { get; set; }
    /// <summary>Script execution orders from the scripts' .meta files: guid → order.</summary>
    public Dictionary<string, int> ExecutionOrders { get; set; } = new();
    /// <summary>The release's built-in resources: "extra"/"default" → file id → class and name.</summary>
    public Dictionary<string, Dictionary<string, BuiltinConfig>> Builtins { get; set; } = new();
    /// <summary>The release's removed built-in paths: path → its replacement and the message the lookup throws.</summary>
    public Dictionary<string, RemovedBuiltinPathConfig> BuiltinRemovedPaths { get; set; } = new();
    public List<SortingLayerConfig> SortingLayers { get; set; } = new();
    /// <summary>0 gamma, 1 linear.</summary>
    public int ColorSpace { get; set; }
    /// <summary>The selected quality level's vSyncCount.</summary>
    public int VSyncCount { get; set; } = 1;
    /// <summary>The scriptable render pipeline assets (GraphicsSettings, QualitySettings).</summary>
    public RenderPipelineConfig RenderPipeline { get; set; } = new();
    /// <summary>The project's scripting defines for the active target group.</summary>
    public List<string> ScriptingDefines { get; set; } = new();
    /// <summary>Every target group's scripting defines, by ProjectSettings' key.</summary>
    public Dictionary<string, List<string>> ScriptingDefinesByGroup { get; set; } = new();
    /// <summary>The reference assemblies of the engine modules whose built-in package the project
    /// leaves out: scenes lose their components of those modules' classes.</summary>
    public List<string> DisabledModules { get; set; } = new();
    /// <summary>The Unity install's Editor/Data directory.</summary>
    public string UnityDataPath { get; set; } = "";
    /// <summary>Where the release's Mono keeps the .NET Framework assemblies (System.Web, ...).</summary>
    public string FrameworkDir { get; set; } = "";
    /// <summary>The build target group the session plays as (Android, iOS, Standalone, ...).</summary>
    public string TargetGroup { get; set; } = "";
    /// <summary>The target's and its graphics tier's built-in shader defines.</summary>
    public List<string> ShaderDefines { get; set; } = new();
    /// <summary>Every graphics tier's settings of the platform groups with a rule of their own
    /// (group 0 stands for the others).</summary>
    public List<TierSettingsConfig> TierSettings { get; set; } = new();
    /// <summary>The project view the game runs in (see crates/unbound-runtime/src/view.rs).</summary>
    public string WorkingDirectory { get; set; } = "";
    public List<PackageConfig> Packages { get; set; } = new();
    /// <summary>Native libraries the Editor would load here (P/Invoke targets of game code).</summary>
    public List<string> NativePlugins { get; set; } = new();
    public List<string> PreloadedNativePlugins { get; set; } = new();
    /// <summary>EditorBuildSettings' scene list, disabled scenes included.</summary>
    public List<EditorSceneConfig> EditorScenes { get; set; } = new();
    /// <summary>EditorBuildSettings' config objects: name → asset reference.</summary>
    public Dictionary<string, AssetRefConfig> ConfigObjects { get; set; } = new();
    /// <summary>PlayerSettings' preloaded assets.</summary>
    public List<AssetRefConfig> PreloadedAssets { get; set; } = new();
    /// <summary>Serialized <c>UnityEditor.SessionState</c> inherited across a script-reload relaunch.</summary>
    public string? SessionState { get; set; }
}

public sealed class EditorSceneConfig
{
    public string Path { get; set; } = "";
    public string Guid { get; set; } = "";
    public bool Enabled { get; set; }
}

/// <summary>A platform group's and graphics tier's settings (crates/unbound-runtime/src/config.rs
/// tier_settings).</summary>
public sealed class TierSettingsConfig
{
    public int Group { get; set; }
    public int Tier { get; set; }
    public int StandardShaderQuality { get; set; }
    public int HdrMode { get; set; }
    public bool ReflectionProbeBoxProjection { get; set; }
    public bool ReflectionProbeBlending { get; set; }
    public bool Hdr { get; set; }
    public bool DetailNormalMap { get; set; }
    public bool CascadedShadowMaps { get; set; }
    public bool Prefer32BitShadowMaps { get; set; }
    public bool EnableLPPV { get; set; }
    public bool SemitransparentShadows { get; set; }
    public int RenderingPath { get; set; }
    public int RealtimeGICPUUsage { get; set; }

    internal UnityEditor.Rendering.TierSettings ToTierSettings() => new UnityEditor.Rendering.TierSettings
    {
        standardShaderQuality = (UnityEditor.Rendering.ShaderQuality)StandardShaderQuality,
        hdrMode = (UnityEngine.Rendering.CameraHDRMode)HdrMode,
        reflectionProbeBoxProjection = ReflectionProbeBoxProjection,
        reflectionProbeBlending = ReflectionProbeBlending,
        hdr = Hdr,
        detailNormalMap = DetailNormalMap,
        cascadedShadowMaps = CascadedShadowMaps,
        prefer32BitShadowMaps = Prefer32BitShadowMaps,
        enableLPPV = EnableLPPV,
        semitransparentShadows = SemitransparentShadows,
        renderingPath = (UnityEngine.RenderingPath)RenderingPath,
        realtimeGICPUUsage = (UnityEngine.Rendering.RealtimeGICPUUsage)RealtimeGICPUUsage,
    };
}

public sealed class RenderPipelineConfig
{
    public AssetRefConfig? Default { get; set; }
    public bool LightsUseLinearIntensity { get; set; }
    public bool LightsUseColorTemperature { get; set; }
    /// <summary>GraphicsSettings' m_TransparencySortMode and m_TransparencySortAxis.</summary>
    public int TransparencySortMode { get; set; }
    public List<float> TransparencySortAxis { get; set; } = new() { 0f, 0f, 1f };

    /// <summary>GraphicsSettings' built-in shader modes by setting (m_Deferred's m_Mode, ...).</summary>
    public Dictionary<string, int> ShaderModes { get; set; } = new();
    /// <summary>GraphicsSettings' built-in shaders by setting (m_Deferred's m_Shader, ...).</summary>
    public Dictionary<string, AssetRefConfig?> ShaderRefs { get; set; } = new();

    /// <summary>GraphicsSettings' m_DefaultRenderingPath: what cameras that use the player settings
    /// render with.</summary>
    public int DefaultRenderingPath { get; set; } = 1;
    /// <summary>GraphicsSettings' m_LightProbeOutsideHullStrategy (1 = kLightProbeUseAmbientProbe).</summary>
    public int LightProbeOutsideHullStrategy { get; set; } = 1;
    public List<QualityLevelConfig> QualityLevels { get; set; } = new();
    public List<AllQualityLevelConfig> AllQualityLevels { get; set; } = new();
    public int CurrentQuality { get; set; }
    public Dictionary<string, AssetRefConfig?> GlobalSettings { get; set; } = new();
    public List<string> TextureMipmapLimitGroupNames { get; set; } = new();
}

public sealed class QualityLevelConfig
{
    public string Name { get; set; } = "";
    public AssetRefConfig? Pipeline { get; set; }
    public Dictionary<string, JsonElement> Settings { get; set; } = new();
}

public sealed class AllQualityLevelConfig
{
    public string Name { get; set; } = "";
    public AssetRefConfig? Pipeline { get; set; }
    public List<string> ExcludedTargetPlatforms { get; set; } = new();
}

public sealed class AssetRefConfig
{
    public string Guid { get; set; } = "";
    public long FileId { get; set; }
}

public sealed class PackageConfig
{
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public int Source { get; set; }
    public string ResolvedPath { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "";
    public string Type { get; set; } = "";
    public List<string> Keywords { get; set; } = new();
    public bool IsDirectDependency { get; set; }
}

public sealed class BuiltinConfig
{
    public int Class { get; set; }
    public string Name { get; set; } = "";
    /// <summary>The path the object is registered under (Resources.GetBuiltinResource,
    /// AssetDatabase.GetBuiltinExtraResource).</summary>
    public string Path { get; set; } = "";
}

public sealed class RemovedBuiltinPathConfig
{
    public string Replacement { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class SortingLayerConfig
{
    public string Name { get; set; } = "";
    public int Id { get; set; }
    public bool Locked { get; set; }
}

public sealed class BuildSceneConfig
{
    public string Path { get; set; } = "";
    public string Guid { get; set; } = "";
}

/// <summary>The release's compiler settings CompilationPipeline reports.</summary>
public sealed class ScriptCompilerConfig
{
    public string LanguageVersion { get; set; } = "";
    public List<string> Arguments { get; set; } = new();
    public List<string> Analyzers { get; set; } = new();
    public bool NetStandard { get; set; }
}

public sealed class AssemblyConfig
{
    public string Name { get; set; } = "";
    public string Dll { get; set; } = "";
    public string? Pdb { get; set; }
    public string? PluginGuid { get; set; }
    public List<ScriptConfig> Scripts { get; set; } = new();
    public string? SourcePath { get; set; }
    public bool Editor { get; set; }
    public List<string> Sources { get; set; } = new();
    public List<string> Defines { get; set; } = new();
    public List<string> References { get; set; } = new();
    public List<string> CompiledReferences { get; set; } = new();
    public string? Asmdef { get; set; }
    public string? RootNamespace { get; set; }
    public bool AllowUnsafe { get; set; }
    public string? ResponseFile { get; set; }
    public List<string>? ResponseFileDefines { get; set; }
}

public sealed class ScriptConfig
{
    public string FileName { get; set; } = "";
    /// <summary>The class the file stands for: named like it, else the first type it declares.</summary>
    public string? ClassName { get; set; }
    public string Guid { get; set; } = "";
    /// <summary>The namespace of the class the file declares (null when it declares none).</summary>
    public string? Namespace { get; set; }
}

public sealed class AxisConfig
{
    public int JoyNum { get; set; }
    public string Name { get; set; } = "";
    public string Negative { get; set; } = "";
    public string Positive { get; set; } = "";
    public string AltNegative { get; set; } = "";
    public string AltPositive { get; set; } = "";
    public float Gravity { get; set; }
    public float Dead { get; set; }
    public float Sensitivity { get; set; }
    public bool Snap { get; set; }
    public bool Invert { get; set; }
    public int Type { get; set; }
    public int Axis { get; set; }
}

/// <summary>The entry points of a running game: start once, then one call per frame.</summary>
public static unsafe class Game
{
    const long PostFirstFrameCompactFragmentationThresholdBytes = 32L * 1024 * 1024;
    const int PostFirstFrameCompactDemotedImporterThreshold = 32;

    static bool s_PendingPostFirstFrameCleanup;
    internal static bool PendingPostFirstFrameCleanupForTests => s_PendingPostFirstFrameCleanup;

    /// <summary>Connects the native API, loads the game's code and its first scene.
    /// Returns 0, or 1 with an error written to the log.</summary>
    [UnmanagedCallersOnly]
    public static int Start(void* api, byte* config, int configLength)
    {
        try
        {
            s_PendingPostFirstFrameCleanup = false;
            Native.Initialize((NativeApi*)api);
            Trace.Install();
            SystemLocale.InstallCulture();
            var json = Encoding.UTF8.GetString(config, configLength);
            var settings = JsonSerializer.Deserialize<GameConfig>(json, Entry.Json)
                ?? throw new ArgumentException("empty game configuration");
            Configure(settings);
            // Release any startup compiler source/parse caches before loading and adapting game
            // assemblies; per-assembly keys and results stay intact for incremental hot reload.
            Entry.Compiler.ReleaseStartupCaches();
            var assemblies = new List<GameAssembly>();
            foreach (var a in settings.Assemblies)
            {
                var ga = new GameAssembly
                {
                    Name = a.Name,
                    Dll = a.Dll,
                    Pdb = a.Pdb,
                    PluginGuid = a.PluginGuid,
                    SourcePath = a.SourcePath,
                    Editor = a.Editor,
                    Sources = a.Sources.ToArray(),
                    Defines = a.Defines.ToArray(),
                    References = a.References.ToArray(),
                    CompiledReferences = a.CompiledReferences.ToArray(),
                    Asmdef = a.Asmdef ?? "",
                    RootNamespace = a.RootNamespace ?? "",
                    AllowUnsafe = a.AllowUnsafe,
                    ResponseFile = a.ResponseFile,
                    ResponseFileDefines = a.ResponseFileDefines?.ToArray(),
                };
                foreach (var s in a.Scripts) ga.Scripts.Add((s.ClassName ?? s.FileName, s.Guid, s.Namespace, s.FileName));
                assemblies.Add(ga);
            }
            var searchDirectories = new List<string> { Path.GetDirectoryName(typeof(UnityEngine.Object).Assembly.Location)!, settings.FacadeDir };
            foreach (var a in assemblies) searchDirectories.Add(Path.GetDirectoryName(a.Dll)!);
            searchDirectories.Add(settings.FrameworkDir);
            searchDirectories.Add(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
            AccessChecks.SetSearchDirectories(searchDirectories.Distinct(), assemblies.GroupBy(a => a.Name).ToDictionary(g => g.Key, g => g.First().Dll));
            bool collectibleStart = settings.InteractiveEditMode
                || (!settings.EditMode
                    && Unbound.Runtime.Compat.StartupImportDomainReloadMeasured
                    && (UnityEditor.EditorSettings.ActiveEnterPlayModeOptions & UnityEditor.EnterPlayModeOptions.DisableDomainReload) == 0
                    && !UnityEditor.EditorInitialization.ContinuesScriptReload());
            EditorSession.InteractiveEditMode = settings.InteractiveEditMode;
            EditorSession.PlayModeRamCacheEnabled = settings.PlayModeRamCache;
            GameDomain.SetExecutionOrders(settings.ExecutionOrders);
            GameDomain.Load(assemblies, settings.FacadeDir, collectible: collectibleStart);
            // Release per-thread Mono.Cecil assembly resolvers immediately after initial domain
            // adaptation so their resolved facade graphs do not overlap with initial scene uploads.
            AccessChecks.ReleaseResolved();
            HotReload.Loaded.Clear();
            HotReload.ResetSessions();
            HotReload.RememberStartupSearchDirs(settings.FacadeDir, settings.FrameworkDir);
            foreach (var a in settings.Assemblies)
                if (a.PluginGuid == null) HotReload.Loaded[a.Name] = a.Dll;
            PlayerLoopDriver.HandleTerminationSignals();
            UnityEditor.EditorApplication.s_EditModeSession = settings.EditMode;
            if (settings.EditMode) PlayerLoopDriver.BootEditMode(settings.FirstScene);
            else PlayerLoopDriver.Boot(settings.FirstScene);
            // The game's assemblies are adapted and loaded: the rewriters' resolved references
            // (whole framework facades, ~15 MB) are not needed until another one loads.
            AccessChecks.ReleaseResolved();
            if (!PlayerLoopDriver.QuitRequested)
                FinishStartupMemoryCleanup(settings.EditMode || !EditorSession.IsPlaying);
            return 0;
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"Unbound failed to start the game: {e}");
            return 1;
        }
    }

    /// <summary>Releases transient startup caches and runs one compacting Gen2+LOH collection
    /// after initial scene boot (before steady-state gameplay begins), and arms a one-time
    /// post-first-frame check for Play mode to reclaim first-frame upload spikes.</summary>
    internal static void FinishStartupMemoryCleanup(bool editMode)
    {
        Entry.Compiler.ReleaseStartupCaches();
        GfxStream.TrimOversizedBuffer();
        if (!editMode)
        {
            UnityEditor.AssetImporter.DemoteCleanCached();
            CompactManagedHeap();
            s_PendingPostFirstFrameCleanup = true;
        }
        else if (GC.GetGCMemoryInfo().FragmentedBytes >= PostFirstFrameCompactFragmentationThresholdBytes)
        {
            CompactManagedHeap();
        }
    }

    /// <summary>One-time cleanup immediately after Frame 1 completes (when initial GPU uploads
    /// release non-readable CPU copies and oversized command-stream spikes): trims the command
    /// buffer, demotes any newly touched clean importers, and compacts only if meaningful
    /// fragmentation or buffer growth occurred.</summary>
    internal static bool RunPostFirstFrameCleanupIfNeeded()
    {
        s_PendingPostFirstFrameCleanup = false;
        bool trimmedStream = GfxStream.TrimOversizedBuffer();
        int demoted = UnityEditor.AssetImporter.DemoteCleanCached();
        if (trimmedStream
            || demoted >= PostFirstFrameCompactDemotedImporterThreshold
            || GC.GetGCMemoryInfo().FragmentedBytes >= PostFirstFrameCompactFragmentationThresholdBytes)
        {
            CompactManagedHeap();
            return true;
        }
        return false;
    }

    internal static void OnFrameCompletedForPostFirstFrameCleanup(bool quitRequested, bool isPlaying, bool isPaused)
    {
        if (!s_PendingPostFirstFrameCleanup) return;
        if (quitRequested || !isPlaying)
        {
            s_PendingPostFirstFrameCleanup = false;
            return;
        }
        if (isPaused) return;
        RunPostFirstFrameCleanupIfNeeded();
    }

    static void CompactManagedHeap()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    /// <summary>Populates managed built-in resource name, class, and path tables from host config.</summary>
    internal static void ApplyBuiltinResources(Dictionary<string, Dictionary<string, BuiltinConfig>>? builtins)
    {
        if (builtins == null || builtins.Count == 0) return;
        foreach (var (kind, table) in builtins)
        {
            if (table == null) continue;
            var names = kind == "extra" ? BuiltinShaders.ExtraNames : BuiltinShaders.DefaultNames;
            var classes = kind == "extra" ? BuiltinObjects.ExtraClasses : BuiltinObjects.DefaultClasses;
            var paths = kind == "extra" ? BuiltinResources.ExtraPaths : BuiltinResources.DefaultPaths;
            foreach (var (id, entry) in table)
            {
                if (!long.TryParse(id, out var fileId)) continue;
                names[fileId] = entry.Name;
                classes[fileId] = entry.Class;
                if (!string.IsNullOrEmpty(entry.Path)) paths[(entry.Path, entry.Class)] = fileId;
            }
        }
    }

    /// <summary>Installs the shared Editor/runtime assembly adaptation filter and cache identity
    /// so <c>unbound run</c>, <c>unbound edit</c>, and <c>unbound build</c>/<c>--execute-method</c>
    /// share identical IL compatibility semantics and <c>AdaptedAssemblies</c> cache entries.</summary>
    internal static void InstallImageFilter(string facadeDir)
    {
        GameDomain.ImageFilter = (image, pdb) =>
        {
            AccessChecks.Symbols = pdb;
            try
            {
                var filtered = NumberFormatShims.TryRedirect(FrameworkShims.Redirect(NativeCallbacks.KeepAlive(AccessChecks.Relax(GenericConstraints.Relax(ModuleNestedTypes.Repair(image))))));
                if (Unbound.Runtime.Compat.ScriptFloatsWide) filtered = WideFloats.TryWiden(filtered);
                filtered = LifetimeChecks.TryInstrument(filtered);
                // A precompiled plugin's classes that miss implementations fail at their first use.
                if (GameDomain.AdaptingPlugin) filtered = MissingImplementations.Repair(filtered);
                return (filtered, AccessChecks.Symbols);
            }
            finally
            {
                AccessChecks.Symbols = null;
            }
        };
        // The filters' code and the engine they redirect to: a rebuild of either adapts again.
        LifetimeChecks.Load(facadeDir);
        GameDomain.ImageFilterVersion = typeof(Game).Assembly.ManifestModule.ModuleVersionId + "|"
            + typeof(UnityEngine.Object).Assembly.ManifestModule.ModuleVersionId + "|"
            + typeof(UnityEditor.Editor).Assembly.ManifestModule.ModuleVersionId
            + (Unbound.Runtime.Compat.ScriptFloatsWide ? "|wide-floats" : "")
            + "|lifetime-" + LifetimeChecks.Identity;
        // Converted game assemblies call the converted math in this generated assembly.
        GameDomain.GeneratedAssemblies.Clear();
        if (Unbound.Runtime.Compat.ScriptFloatsWide) GameDomain.GeneratedAssemblies[WideFloats.EngineMathAssembly] = WideFloats.EngineMathImage;
    }

    static string ResolveHostPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return path ?? "";
        try { return ConsoleLogPath.Resolve(path); }
        catch (Exception) { return path; }
    }

    static void Configure(GameConfig c)
    {
        string projectPath = ResolveHostPath(c.ProjectPath);
        string projectRoot = ResolveHostPath(c.ProjectRoot);
        string projectData = ResolveHostPath(c.ProjectData);
        string workingDirectory = string.IsNullOrEmpty(c.WorkingDirectory) ? projectPath : ResolveHostPath(c.WorkingDirectory);
        ProjectInfo.ProjectPath = projectPath;
        ProjectInfo.ProjectRootPath = projectRoot;
        ProjectInfo.UnboundDirectoryPath = projectData;
        ProjectInfo.ReadOnly = c.ReadOnly;
        Unbound.EditorProcess.s_CommandLine = c.CommandLine.Count > 0 ? c.CommandLine.ToArray() : null;
        Application.s_BatchMode = c.CommandLine.Any(a => string.Equals(a, "-batchmode", StringComparison.OrdinalIgnoreCase));
        Entry.InstallPlayerScriptCompiler();
        UnityEditor.VirtualPlayerActivation.Configure(
            c.VirtualPlayers.Count > 0 ? c.VirtualPlayers.ToArray() : null,
            c.EditMode && c.CommandLine.Contains("--virtual-project-clone"));
        UnityEditor.Compilation.CompilationPipeline.s_Compiler = (c.ScriptCompiler.LanguageVersion, c.ScriptCompiler.Arguments.ToArray(), c.ScriptCompiler.Analyzers.ToArray(), c.ScriptCompiler.NetStandard);
        UnityEditor.Compilation.CompilationPipeline.s_CodeOptimization = c.CodeOptimization == "debug"
            ? UnityEditor.Compilation.CodeOptimization.Debug
            : UnityEditor.Compilation.CodeOptimization.Release;
        // The Editor runs in the project's directory: game and plugin code open "Assets/..." and
        // "Packages/<name>/..." relatively; the project view resolves both.
        System.IO.Directory.SetCurrentDirectory(workingDirectory);
        UnityEditor.PackageManager.PackageInfo.Register(c.Packages.Select(p => UnityEditor.PackageManager.PackageInfo.Create(
            p.Name, p.Version, (UnityEditor.PackageManager.PackageSource)p.Source, p.ResolvedPath, p.DisplayName,
            p.Description, p.Category, p.Type, p.Keywords.ToArray(), p.IsDirectDependency)));
        ProjectInfo.AssetsPath = System.IO.Path.Combine(projectPath, "Assets");
        if (string.IsNullOrEmpty(c.UnityVersion))
            throw new InvalidOperationException("the host named no Unity release for the project");
        ProjectInfo.UnityVersion = c.UnityVersion;
        ProjectInfo.UnityRevision = c.UnityRevision;
        Unbound.Runtime.GraphicsDeviceProfile.Select(c.GraphicsDevice, c.RenderingThreadingMode);
        ProjectInfo.Features.Clear();
        foreach (var feature in c.Features) ProjectInfo.Features.Add(feature);
        ProjectInfo.ProductName = c.ProductName;
        ProjectInfo.CompanyName = c.CompanyName;
        UnityEditor.PlayerSettings.s_ProductGuid = UnityEditor.PlayerSettings.ParseProductGuid(c.ProductGuid);
        ProjectInfo.Identifier = c.Identifier;
        ProjectInfo.BundleVersion = c.BundleVersion;
        ProjectInfo.PersistentDataPath = c.PersistentDataPath;
        ProjectInfo.PlayerPrefsPath = c.PlayerPrefsPath;
        ProjectInfo.Defines = c.ScriptingDefines.ToArray();
        ProjectInfo.DefinesByGroup = c.ScriptingDefinesByGroup.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal);
        UnityEditor.UnityInstallInfo.DataPath = c.UnityDataPath;
        DisabledModules.Configure(c.DisabledModules);
        GameDomain.FrameworkDir = c.FrameworkDir;
        Unbound.MonoTypeNames.FacadeDir = c.FacadeDir;
        GameDomain.NativePlugins = c.NativePlugins;
        GameDomain.PreloadedNativePlugins = c.PreloadedNativePlugins;
        UnityEditor.PlayerSettings.s_PreloadedRefs.Clear();
        UnityEditor.PlayerSettings.s_PreloadedRefs.AddRange(c.PreloadedAssets.Select(p => (p.Guid, p.FileId)));
        UnityEditor.EditorBuildSettings.Configure(
            c.EditorScenes.Select(s => new UnityEditor.EditorBuildSettingsScene(s.Path, s.Enabled) { guid = new UnityEditor.GUID(s.Guid) }),
            c.ConfigObjects.ToDictionary(p => p.Key, p => (p.Value.Guid, p.Value.FileId)));
        UnityEditor.EditorUserBuildSettingsInfo.SetTargetGroup(c.TargetGroup);
        UnityEditor.PlayerSettings.RefreshApplicationIdentifier();
        UnityEditor.PlayerSettings.SyncStackTraceTypesToApplication();
        InstallImageFilter(c.FacadeDir);
        System.IO.Directory.CreateDirectory(c.PersistentDataPath);
        ProjectInfo.BuildScenes.Clear();
        foreach (var s in c.BuildScenes) ProjectInfo.BuildScenes.Add((s.Path, s.Guid));
        TagManager.SetProjectTags(c.Tags);
        TagManager.SetProjectLayers(c.Layers);
        if (c.FixedDeltaTimeTicks) Time.SetFixedClock(c.FixedDeltaTime);
        else Time.SetFixedDeltaTime((float)c.FixedDeltaTime);
        Time.s_MaximumDeltaTime = c.MaximumDeltaTime;
        Time.s_MaximumParticleDeltaTime = c.MaximumParticleDeltaTime;
        Time.s_TimeScale = c.TimeScale;
        Input.SimulateTouchWithMouse = c.SimulateTouch;
        Screen.SetInitialSize(c.ScreenWidth, c.ScreenHeight);
        Input.s_InputManagerDisabled = c.ActiveInputHandler == 1;
        NativeInput.Enabled = c.ActiveInputHandler != 0;
        UnityEditor.PlayerSettings.s_ActiveInputHandler = c.ActiveInputHandler;
        var axes = new List<Input.InputAxis>();
        foreach (var a in c.InputAxes)
        {
            axes.Add(new Input.InputAxis
            {
                Name = a.Name, Negative = a.Negative, Positive = a.Positive, AltNegative = a.AltNegative, AltPositive = a.AltPositive,
                Gravity = a.Gravity, Dead = a.Dead, Sensitivity = a.Sensitivity, Snap = a.Snap, Invert = a.Invert, Type = a.Type, Axis = a.Axis,
                JoyNum = a.JoyNum,
            });
        }
        Input.ConfigureAxes(axes);
        ApplyBuiltinResources(c.Builtins);
        BuiltinResources.RemovedPaths.Clear();
        foreach (var (path, removed) in c.BuiltinRemovedPaths)
        {
            if (removed.Replacement.Length > 0) BuiltinResources.RemovedPaths[path] = (removed.Replacement, removed.Message);
        }
        if (c.SortingLayers.Count > 0)
        {
            SortingLayer.s_Layers.Clear();
            foreach (var l in c.SortingLayers) SortingLayer.AddProjectLayer(l.Name, l.Id, l.Locked);
        }
        QualitySettings.s_ColorSpace = c.ColorSpace == 1 ? ColorSpace.Linear : ColorSpace.Gamma;
        GfxStream.SetColorSpace(QualitySettings.s_ColorSpace);
        QualitySettings.vSyncCount = c.VSyncCount;
        PlayerLoopDriver.SyncPacingToNative();
        if (c.ShaderDefines.Count > 0) UnityEngine.Rendering.GraphicsSettings.SetPlatformShaderDefines(c.ShaderDefines);
        UnityEditor.Rendering.EditorGraphicsSettings.SetTierTable(c.TierSettings.Select(t => (t.Group, t.Tier, t.ToTierSettings())));
        if (c.TierSettings.Count > 0)
        {
            UnityEngine.Rendering.GraphicsSettings.SetActivePlatformTierHDR(
                UnityEditor.Rendering.EditorGraphicsSettings.GetTierSettings(UnityEditor.BuildTargetGroup.Standalone, UnityEngine.Rendering.GraphicsTier.Tier1).hdr,
                UnityEditor.Rendering.EditorGraphicsSettings.GetTierSettings(UnityEditor.BuildTargetGroup.Standalone, UnityEngine.Rendering.GraphicsTier.Tier2).hdr,
                UnityEditor.Rendering.EditorGraphicsSettings.GetTierSettings(UnityEditor.BuildTargetGroup.Standalone, UnityEngine.Rendering.GraphicsTier.Tier3).hdr);
        }
        if (c.RenderingLayers.Count > 0) RenderingLayerMask.s_Names = c.RenderingLayers.ToArray();
        var rp = c.RenderPipeline;
        static (string, long)? Ref(AssetRefConfig? r) => r == null || string.IsNullOrEmpty(r.Guid) ? null : (r.Guid, r.FileId);
        var project = new UnityEngine.Rendering.GraphicsSettings.ProjectRenderPipeline { Default = Ref(rp.Default) };
        foreach (var level in rp.QualityLevels) project.QualityLevels.Add(Ref(level.Pipeline));
        foreach (var (type, reference) in rp.GlobalSettings)
            if (Ref(reference) is { } r) project.GlobalSettings[type] = r;
        UnityEngine.Rendering.GraphicsSettings.Project = project;
        UnityEngine.Rendering.GraphicsSettings.lightsUseLinearIntensity = rp.LightsUseLinearIntensity;
        UnityEngine.Rendering.GraphicsSettings.lightsUseColorTemperature = rp.LightsUseColorTemperature;
        UnityEngine.Rendering.GraphicsSettings.transparencySortMode = (UnityEngine.TransparencySortMode)rp.TransparencySortMode;
        UnityEngine.Rendering.GraphicsSettings.lightProbeOutsideHullStrategy = (UnityEngine.Rendering.LightProbeOutsideHullStrategy)rp.LightProbeOutsideHullStrategy;
        var shaderRefs = new Dictionary<string, (string, long)>();
        foreach (var (setting, reference) in rp.ShaderRefs)
            if (Ref(reference) is { } r) shaderRefs[setting] = r;
        UnityEngine.Rendering.GraphicsSettings.LoadShaderModes(rp.ShaderModes, shaderRefs);
        UnityEngine.Camera.s_DefaultRenderingPath = (UnityEngine.RenderingPath)rp.DefaultRenderingPath;
        if (rp.TransparencySortAxis.Count == 3)
            UnityEngine.Rendering.GraphicsSettings.transparencySortAxis = new UnityEngine.Vector3(rp.TransparencySortAxis[0], rp.TransparencySortAxis[1], rp.TransparencySortAxis[2]);
        if (rp.QualityLevels.Count > 0)
        {
            QualitySettings.Internal_SetNames(rp.QualityLevels.ConvertAll(l => l.Name).ToArray());
            QualitySettings.s_LevelSettings = rp.QualityLevels.ConvertAll(l => l.Settings);
            QualitySettings.Internal_SetTextureMipmapLimitGroupNames(rp.TextureMipmapLimitGroupNames);
            QualitySettings.Internal_SetInitialQualityLevel(rp.CurrentQuality);
        }
        if (rp.AllQualityLevels.Count > 0)
        {
            QualitySettings.Internal_SetAllLevels(rp.AllQualityLevels.ConvertAll(l =>
                (l.Name, Ref(l.Pipeline), l.ExcludedTargetPlatforms.ToArray())));
        }
        // Clear the handoff variable from the managed environment so spawned child processes never
        // inherit it, then restore SessionState (after UnityVersion sets Compat.Family, before
        // GameDomain loads and [InitializeOnLoad] runs).
        Environment.SetEnvironmentVariable("UNBOUND_SESSION_STATE_FILE", null);
        if (!string.IsNullOrEmpty(c.SessionState))
            UnityEditor.SessionState.RestoreSnapshot(c.SessionState);
        // Propagate any persisted m_AsyncShaderCompilation value from ProjectSettings/EditorSettings.asset
        // into the native renderer before the first frame renders.
        UnityEditor.EditorSettings.SyncNativeAsyncShaderCompilation();
    }

    static long s_LastReportedHierarchyRevision;

    /// <summary>Runs one frame. Returns bit 0 set (with exit code in bits 8..31) when the game
    /// asked to quit; otherwise bits 1..3 carry live Play/Pause/EnteringPlay flags, bit 4 carries
    /// an edge-triggered structural hierarchy change flag, and bit 5 indicates whether any custom
    /// <see cref="UnityEditor.EditorWindow"/> is currently open.</summary>
    [UnmanagedCallersOnly]
    public static int Frame(void* input)
    {
        try
        {
            PlayerLoopDriver.Tick((FrameInput*)input);
            OnFrameCompletedForPostFirstFrameCleanup(
                PlayerLoopDriver.QuitRequested,
                EditorSession.IsPlaying,
                UnityEditor.EditorApplication.isPaused);
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"Unbound frame failed: {e}");
        }
        // Bit 0: quit; the exit code above it.
        if (PlayerLoopDriver.QuitRequested)
            return 1 | (PlayerLoopDriver.ExitCode << 8);
        // Bits 1..3: zero-alloc Play/Pause/EnteringPlay state for EditSession.
        // Bit 4: structural hierarchy revision changed since previous frame.
        // Bit 5: at least one custom EditorWindow is currently open.
        int flags = 0;
        if (EditorSession.IsPlaying) flags |= 1 << 1;
        if (UnityEditor.EditorApplication.isPaused) flags |= 1 << 2;
        if (EditorSession.IsEnteringPlayMode) flags |= 1 << 3;
        long hierRev = SceneRegistry.HierarchyRevision;
        if (hierRev != s_LastReportedHierarchyRevision)
        {
            s_LastReportedHierarchyRevision = hierRev;
            flags |= 1 << 4;
        }
        if (UnityEditor.EditorWindow.OpenWindows.Count > 0)
            flags |= 1 << 5;
        return flags;
    }

    /// <summary>The window is closing: OnApplicationQuit and the quitting events.</summary>
    [UnmanagedCallersOnly]
    public static void Shutdown()
    {
        try
        {
            PlayerLoopDriver.Quit();
            UnityEngine.Transform.SyncJobs();
            TransformWorldNative.DrainLeakedHeaders();
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"Unbound shutdown failed: {e}");
        }
        // Last, so the quit callbacks' uses are counted too.
        try
        {
            Stubs.ReportAtExit(UnityEditor.EditorInitialization.ContinuesScriptReload());
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"Unbound stub report failed: {e}");
        }
    }
}
