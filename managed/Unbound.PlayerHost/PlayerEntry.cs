using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Rendering;

namespace Unbound.PlayerHost;

internal sealed class DesktopBootConfig
{
    public string DataDir { get; set; } = "";
    public string ManagedDir { get; set; } = "";
    public string FacadeDir { get; set; } = "";
    public string AssembliesDir { get; set; } = "";
    public string PluginsDir { get; set; } = "";
    public string StreamingAssetsDir { get; set; } = "";
    public string PersistentDataPath { get; set; } = "";
    public string PlayerPrefsPath { get; set; } = "";
    public string GraphicsDevice { get; set; } = "Vulkan";
    public string RenderingThreadingMode { get; set; } = "Direct";
    public int ScreenWidth { get; set; } = 1280;
    public int ScreenHeight { get; set; } = 720;
    public bool BatchMode { get; set; }
    public List<string> CommandLine { get; set; } = new();

    public string TargetOs { get; set; } = "";
    public string ProductName { get; set; } = "UnboundPlayer";
    public string CompanyName { get; set; } = "DefaultCompany";
    public string ProductGuid { get; set; } = "";
    public string BundleId { get; set; } = "com.unbound.player";
    public string Version { get; set; } = "1.0.0";
    public string UnityVersion { get; set; } = Compat.Measured6000_0;
    public string UnityRevision { get; set; } = "";
    public bool IsDevelopmentBuild { get; set; }
    public int DefaultScreenWidth { get; set; } = 1024;
    public int DefaultScreenHeight { get; set; } = 768;
    public byte FullscreenMode { get; set; } = 1;
    public bool ResizableWindow { get; set; }
    public bool DefaultIsNativeResolution { get; set; } = true;
    public bool RunInBackground { get; set; } = true;
    public string FirstScene { get; set; } = "";
    public List<(string Path, string Guid)> BuildScenes { get; set; } = new();
    public List<string> Tags { get; set; } = new();
    public List<string> Layers { get; set; } = new();
    public List<string> RenderingLayers { get; set; } = new();
    public List<(string Name, int Id, bool Locked)> SortingLayers { get; set; } = new();
    public double FixedDeltaTime { get; set; } = 0.02;
    public bool FixedDeltaTimeTicks { get; set; }
    public float MaximumDeltaTime { get; set; } = 0.33333334f;
    public float MaximumParticleDeltaTime { get; set; } = 0.03f;
    public float TimeScale { get; set; } = 1f;
    public int ActiveInputHandler { get; set; }
    public List<Input.InputAxis> InputAxes { get; set; } = new();
    public int ColorSpace { get; set; }
    public int VSyncCount { get; set; } = 1;
    public int TransparencySortMode { get; set; }
    public float[] TransparencySortAxis { get; set; } = new[] { 0f, 0f, 1f };
    public bool[] TierUseHdr { get; set; } = new[] { true, true, true };
    public List<string> ShaderDefines { get; set; } = new();
    public List<string> ScriptingDefines { get; set; } = new();
    public List<string> Features { get; set; } = new();
    public List<string> DisabledModules { get; set; } = new();
    public List<(string Guid, long FileId)> PreloadedAssets { get; set; } = new();
    public Dictionary<string, Dictionary<long, (int Class, string Name, string Path)>> Builtins { get; set; } = new();
    public Dictionary<string, (string Replacement, string Message)> BuiltinRemovedPaths { get; set; } = new();
    public Dictionary<string, string> ShaderGuids { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> ShaderHeaders { get; set; } = new(StringComparer.Ordinal);
    public List<DesktopAssemblyEntry> Assemblies { get; set; } = new();
    public bool HasRuntimeInitializerManifest { get; set; }
    public List<(string AssemblyName, string TypeFullName, string MethodName)> RuntimeInitializers { get; set; } = new();
    public List<string> NativePlugins { get; set; } = new();
    public List<string> PreloadedNativePlugins { get; set; } = new();
    public string RenderPipelineJson { get; set; } = "";
}

internal sealed class DesktopAssemblyEntry
{
    public string Name { get; set; } = "";
    public string DllFileName { get; set; } = "";
    public string? PluginGuid { get; set; }
    public bool HasPrebakedIdentity { get; set; }
    public string IdentityName { get; set; } = "";
    public string IdentityVersion { get; set; } = "";
    public bool IsReferenceAssembly { get; set; }
    public List<(string FileName, string? ClassName, string Guid, string? Namespace, int ExecutionOrder)> Scripts { get; set; } = new();
    public bool HasPrebakedPluginScripts { get; set; }
    public List<(long FileId, string TypeFullName, bool IsScriptClass, bool IsPluginAsset, bool IsNested)> PluginScripts { get; set; } = new();
}

internal sealed class RenderPipelineDto
{
    public AssetRefDto? Default { get; set; }
    public bool LightsUseLinearIntensity { get; set; }
    public bool LightsUseColorTemperature { get; set; }
    public int TransparencySortMode { get; set; }
    public List<float> TransparencySortAxis { get; set; } = new() { 0f, 0f, 1f };
    public Dictionary<string, int> ShaderModes { get; set; } = new();
    public Dictionary<string, AssetRefDto?> ShaderRefs { get; set; } = new();
    public int DefaultRenderingPath { get; set; } = 1;
    public int LightProbeOutsideHullStrategy { get; set; } = 1;
    public List<QualityLevelDto> QualityLevels { get; set; } = new();
    public int CurrentQuality { get; set; }
    public Dictionary<string, AssetRefDto?> GlobalSettings { get; set; } = new();
    public List<string> TextureMipmapLimitGroupNames { get; set; } = new();
}

internal sealed class QualityLevelDto
{
    public string Name { get; set; } = "";
    public AssetRefDto? Pipeline { get; set; }
    public Dictionary<string, JsonElement> Settings { get; set; } = new();
}

internal sealed class AssetRefDto
{
    public string Guid { get; set; } = "";
    public long FileId { get; set; }
}

/// <summary>
/// Slim managed entry point for self-contained desktop standalone players (<c>unbound-player</c>).
/// Boots directly into gameplay from a binary <c>UBC1</c> boot configuration without loading
/// <c>UnityEditor</c>, Roslyn, or Mono.Cecil.
/// </summary>
public static unsafe class PlayerEntry
{
    const uint DesktopBootConfigVersion = 100;
    const long PostLoadCompactFragmentationThresholdBytes = 16L * 1024 * 1024;
    const long PostLoadCompactCommittedSlackThresholdBytes = 32L * 1024 * 1024;

    static readonly JsonSerializerOptions s_Json = new() { PropertyNameCaseInsensitive = true };
    static readonly Dictionary<string, string> s_ShaderNameByGuid = new(StringComparer.OrdinalIgnoreCase);
    static readonly Dictionary<string, string> s_ShaderHeaders = new(StringComparer.Ordinal);
    static readonly Dictionary<string, Shader> s_ProjectShaders = new(StringComparer.Ordinal);
    static bool s_PendingPostFirstFrameCleanup;
    static bool s_PendingPostSceneLoadCleanup;
    static bool s_SceneHookInstalled;

    [UnmanagedCallersOnly]
    public static int Start(void* api, byte* bootConfig, int bootConfigLength)
    {
        try
        {
            s_PendingPostFirstFrameCleanup = false;
            s_PendingPostSceneLoadCleanup = false;
            if (!s_SceneHookInstalled)
            {
                UnityEngine.SceneManagement.SceneManager.sceneLoaded += OnSceneLoaded;
                s_SceneHookInstalled = true;
            }
            Native.Initialize((NativeApi*)api);
            Trace.Install();
            SystemLocale.InstallCulture();

            AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            {
                Native.Log((int)LogType.Exception, $"Unbound.PlayerHost: UnhandledException (terminating={args.IsTerminating}): {args.ExceptionObject}");
            };
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, args) =>
            {
                Native.Log((int)LogType.Exception, $"Unbound.PlayerHost: UnobservedTaskException: {args.Exception}");
                args.SetObserved();
            };

            if (bootConfig == null || bootConfigLength < 8)
                throw new InvalidDataException("missing UBC1 binary boot config buffer");

            var cfg = ParseBootConfigBinary(new ReadOnlySpan<byte>(bootConfig, bootConfigLength));
            Configure(cfg);

            var gameAssemblies = new List<GameAssembly>(cfg.Assemblies.Count);
            Dictionary<string, int>? executionOrders = null;
            foreach (var a in cfg.Assemblies)
            {
                string dllPath = Path.Combine(cfg.AssembliesDir, a.DllFileName);
                if (string.IsNullOrEmpty(a.DllFileName) || !File.Exists(dllPath))
                    continue;
                string? pdbPath = cfg.IsDevelopmentBuild
                    ? Path.ChangeExtension(dllPath, ".pdb")
                    : null;
                if (pdbPath != null && !File.Exists(pdbPath))
                    pdbPath = null;
                var ga = new GameAssembly
                {
                    Name = a.Name,
                    Dll = dllPath,
                    Pdb = pdbPath,
                    PluginGuid = a.PluginGuid,
                    Editor = false,
                    HasPrebakedIdentity = a.HasPrebakedIdentity,
                    IdentityName = a.IdentityName,
                    IdentityVersion = a.IdentityVersion,
                    PrebakedIsReferenceAssembly = a.IsReferenceAssembly,
                    HasPrebakedPluginScripts = a.HasPrebakedPluginScripts,
                    PrebakedPluginScripts = a.HasPrebakedPluginScripts ? a.PluginScripts : null,
                };
                foreach (var sc in a.Scripts)
                {
                    ga.Scripts.Add((sc.ClassName ?? sc.FileName, sc.Guid, sc.Namespace, sc.FileName));
                    if (sc.ExecutionOrder != 0 && !string.IsNullOrEmpty(sc.Guid))
                    {
                        executionOrders ??= new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        executionOrders[sc.Guid] = sc.ExecutionOrder;
                    }
                }
                gameAssemblies.Add(ga);
            }

            GameDomain.SetExecutionOrders(executionOrders);
            string? facadeDir = !string.IsNullOrEmpty(cfg.FacadeDir) && Directory.Exists(cfg.FacadeDir)
                ? cfg.FacadeDir
                : null;
            Unbound.MonoTypeNames.FacadeDir = facadeDir;
            GameDomain.Load(gameAssemblies, facadeDir, collectible: false);

            if (cfg.HasRuntimeInitializerManifest)
                RuntimeInitializers.SeedFromPrebakedManifest(cfg.RuntimeInitializers);

            // If RenderPipeline JSON was not baked, fall back to packed ProjectSettings/*.asset.udoc.
            if (string.IsNullOrEmpty(cfg.RenderPipelineJson))
                GraphicsSettings.LoadProjectRenderPipelinesFromSettings();

            PlayerLoopDriver.HandleTerminationSignals();
            EditorSession.IsPlaying = false;
            PlayerLoopDriver.Boot(cfg.FirstScene);

            if (!PlayerLoopDriver.QuitRequested)
            {
                GfxStream.TrimOversizedBuffer();
                CompactManagedHeap();
                s_PendingPostFirstFrameCleanup = true;
            }
            return 0;
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"Unbound standalone player failed to start: {e}");
            return 1;
        }
    }

    [UnmanagedCallersOnly]
    public static int Frame(void* input)
    {
        try
        {
            PlayerLoopDriver.Tick((FrameInput*)input);
            if (s_PendingPostFirstFrameCleanup || s_PendingPostSceneLoadCleanup)
            {
                s_PendingPostFirstFrameCleanup = false;
                s_PendingPostSceneLoadCleanup = false;
                if (!PlayerLoopDriver.QuitRequested)
                {
                    bool trimmed = GfxStream.TrimOversizedBuffer();
                    var gcInfo = GC.GetGCMemoryInfo();
                    long liveBytes = GC.GetTotalMemory(false);
                    if (ShouldCompactAfterLoad(trimmed, gcInfo.FragmentedBytes, gcInfo.TotalCommittedBytes, liveBytes))
                        CompactManagedHeap();
                }
            }
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"Unbound standalone frame failed: {e}");
        }
        if (PlayerLoopDriver.QuitRequested)
            return 1 | (PlayerLoopDriver.ExitCode << 8);
        return 0;
    }

    [UnmanagedCallersOnly]
    public static void Shutdown()
    {
        try
        {
            PlayerLoopDriver.Quit();
            Transform.SyncJobs();
            TransformWorldNative.DrainLeakedHeaders();
        }
        catch (Exception e)
        {
            Native.Log((int)LogType.Exception, $"Unbound standalone shutdown failed: {e}");
        }
    }

    static void OnSceneLoaded(
        UnityEngine.SceneManagement.Scene scene,
        UnityEngine.SceneManagement.LoadSceneMode mode)
    {
        s_PendingPostSceneLoadCleanup = true;
    }

    internal static bool ShouldCompactAfterLoad(
        bool gfxStreamTrimmed,
        long fragmentedBytes,
        long totalCommittedBytes,
        long liveBytes)
    {
        if (gfxStreamTrimmed)
            return true;
        if (fragmentedBytes >= PostLoadCompactFragmentationThresholdBytes)
            return true;
        long committedSlack = totalCommittedBytes - liveBytes;
        return committedSlack >= PostLoadCompactCommittedSlackThresholdBytes;
    }

    static void CompactManagedHeap()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    static void Configure(DesktopBootConfig c)
    {
        ProjectInfo.IsDesktopPlayer = true;
        ProjectInfo.ReadOnly = true;
        Debug.s_IsDebugBuildOverride = c.IsDevelopmentBuild;

        ProjectInfo.ProjectPath = c.DataDir;
        ProjectInfo.ProjectRootPath = c.DataDir;
        ProjectInfo.UnboundDirectoryPath = !string.IsNullOrEmpty(c.PersistentDataPath)
            ? c.PersistentDataPath
            : c.DataDir;
        ProjectInfo.AssetsPath = c.DataDir;
        ProjectInfo.StreamingAssetsPathOverride = !string.IsNullOrEmpty(c.StreamingAssetsDir)
            ? c.StreamingAssetsDir
            : Path.Combine(c.DataDir, "StreamingAssets");
        ProjectInfo.PersistentDataPath = c.PersistentDataPath;
        ProjectInfo.PlayerPrefsPath = string.IsNullOrEmpty(c.PlayerPrefsPath) ? null : c.PlayerPrefsPath;

        if (!string.IsNullOrEmpty(c.PersistentDataPath))
            Directory.CreateDirectory(c.PersistentDataPath);

        Unbound.EditorProcess.s_CommandLine = c.CommandLine.Count > 0 ? c.CommandLine.ToArray() : null;
        Application.s_BatchMode = c.BatchMode;
        Application.Internal_SyncRunInBackground(c.RunInBackground);

        ProjectInfo.UnityVersion = string.IsNullOrEmpty(c.UnityVersion) ? Compat.Measured6000_0 : c.UnityVersion;
        ProjectInfo.UnityRevision = c.UnityRevision;
        GraphicsDeviceProfile.Select(
            string.IsNullOrEmpty(c.GraphicsDevice) ? "Vulkan" : c.GraphicsDevice,
            string.IsNullOrEmpty(c.RenderingThreadingMode) ? "Direct" : c.RenderingThreadingMode);

        ProjectInfo.Features.Clear();
        foreach (var feature in c.Features)
            if (!string.IsNullOrEmpty(feature))
                ProjectInfo.Features.Add(feature);

        ProjectInfo.ProductName = c.ProductName;
        ProjectInfo.CompanyName = c.CompanyName;
        ProjectInfo.Identifier = c.BundleId;
        ProjectInfo.BundleVersion = c.Version;
        ProjectInfo.Defines = c.ScriptingDefines.ToArray();
        DisabledModules.Configure(c.DisabledModules);

        // Resolve native desktop plugins from `<Data>/Plugins/`.
        var nativePlugins = new List<string>(c.NativePlugins.Count);
        foreach (var rel in c.NativePlugins)
        {
            string full = Path.IsPathRooted(rel) ? rel : Path.Combine(c.PluginsDir, rel);
            if (File.Exists(full)) nativePlugins.Add(full);
        }
        var preloadedPlugins = new List<string>(c.PreloadedNativePlugins.Count);
        foreach (var rel in c.PreloadedNativePlugins)
        {
            string full = Path.IsPathRooted(rel) ? rel : Path.Combine(c.PluginsDir, rel);
            if (File.Exists(full)) preloadedPlugins.Add(full);
        }
        GameDomain.NativePlugins = nativePlugins;
        GameDomain.PreloadedNativePlugins = preloadedPlugins;

        ProjectInfo.BuildScenes.Clear();
        foreach (var s in c.BuildScenes)
            ProjectInfo.BuildScenes.Add((s.Path, s.Guid));

        PreloadedAssets.ClearCache();
        PreloadedAssets.Refs.Clear();
        foreach (var (guid, fileId) in c.PreloadedAssets)
        {
            if (!string.IsNullOrEmpty(guid) && fileId != 0)
                PreloadedAssets.Refs.Add((guid, fileId));
        }

        if (c.Tags.Count > 0) TagManager.SetProjectTags(c.Tags);
        if (c.Layers.Count > 0) TagManager.SetProjectLayers(c.Layers);
        if (c.RenderingLayers.Count > 0) RenderingLayerMask.s_Names = c.RenderingLayers.ToArray();
        if (c.SortingLayers.Count > 0)
        {
            SortingLayer.s_Layers.Clear();
            foreach (var (name, id, locked) in c.SortingLayers)
                SortingLayer.AddProjectLayer(name, id, locked);
        }

        if (c.FixedDeltaTimeTicks) Time.SetFixedClock(c.FixedDeltaTime);
        else Time.SetFixedDeltaTime(c.FixedDeltaTime > 0 ? (float)c.FixedDeltaTime : 0.02f);
        Time.s_MaximumDeltaTime = c.MaximumDeltaTime > 0f ? c.MaximumDeltaTime : 0.33333334f;
        Time.s_MaximumParticleDeltaTime = c.MaximumParticleDeltaTime > 0f ? c.MaximumParticleDeltaTime : 0.03f;
        Time.s_TimeScale = c.TimeScale >= 0f ? c.TimeScale : 1f;

        Screen.SetInitialSize(Math.Max(c.ScreenWidth, 1), Math.Max(c.ScreenHeight, 1));
        Input.s_InputManagerDisabled = c.ActiveInputHandler == 1;
        NativeInput.Enabled = c.ActiveInputHandler != 0;
        if (c.InputAxes.Count > 0)
            Input.ConfigureAxes(c.InputAxes);

        SeedBuiltinResources(c.Builtins);
        BuiltinResources.RemovedPaths.Clear();
        foreach (var (path, removed) in c.BuiltinRemovedPaths)
        {
            if (!string.IsNullOrEmpty(removed.Replacement))
                BuiltinResources.RemovedPaths[path] = removed;
        }
        RegisterPackedShaderImporter(c.ShaderGuids, c.ShaderHeaders);

        QualitySettings.s_ColorSpace = c.ColorSpace == 1 ? ColorSpace.Linear : ColorSpace.Gamma;
        GfxStream.SetColorSpace(QualitySettings.s_ColorSpace);
        QualitySettings.vSyncCount = c.VSyncCount;
        PlayerLoopDriver.SyncPacingToNative();
        GraphicsSettings.transparencySortMode = (TransparencySortMode)c.TransparencySortMode;
        if (c.TransparencySortAxis.Length == 3)
            GraphicsSettings.transparencySortAxis = new Vector3(c.TransparencySortAxis[0], c.TransparencySortAxis[1], c.TransparencySortAxis[2]);
        if (c.TierUseHdr.Length == 3)
            GraphicsSettings.SetActivePlatformTierHDR(c.TierUseHdr[0], c.TierUseHdr[1], c.TierUseHdr[2]);
        if (c.ShaderDefines.Count > 0)
            GraphicsSettings.SetPlatformShaderDefines(c.ShaderDefines);

        if (!string.IsNullOrEmpty(c.RenderPipelineJson))
        {
            var rp = JsonSerializer.Deserialize<RenderPipelineDto>(c.RenderPipelineJson, s_Json);
            if (rp != null) ApplyRenderPipeline(rp);
        }
    }

    static void ApplyRenderPipeline(RenderPipelineDto rp)
    {
        static (string, long)? Ref(AssetRefDto? r) => r == null || string.IsNullOrEmpty(r.Guid) ? null : (r.Guid, r.FileId);
        var project = new GraphicsSettings.ProjectRenderPipeline { Default = Ref(rp.Default) };
        foreach (var level in rp.QualityLevels)
            project.QualityLevels.Add(Ref(level.Pipeline));
        foreach (var (type, reference) in rp.GlobalSettings)
            if (Ref(reference) is { } r)
                project.GlobalSettings[type] = r;
        GraphicsSettings.Project = project;
        GraphicsSettings.lightsUseLinearIntensity = rp.LightsUseLinearIntensity;
        GraphicsSettings.lightsUseColorTemperature = rp.LightsUseColorTemperature;
        GraphicsSettings.transparencySortMode = (TransparencySortMode)rp.TransparencySortMode;
        GraphicsSettings.lightProbeOutsideHullStrategy = (LightProbeOutsideHullStrategy)rp.LightProbeOutsideHullStrategy;
        var shaderRefs = new Dictionary<string, (string, long)>();
        foreach (var (setting, reference) in rp.ShaderRefs)
            if (Ref(reference) is { } r)
                shaderRefs[setting] = r;
        GraphicsSettings.LoadShaderModes(rp.ShaderModes, shaderRefs);
        Camera.s_DefaultRenderingPath = (RenderingPath)rp.DefaultRenderingPath;
        if (rp.TransparencySortAxis.Count == 3)
            GraphicsSettings.transparencySortAxis = new Vector3(rp.TransparencySortAxis[0], rp.TransparencySortAxis[1], rp.TransparencySortAxis[2]);
        if (rp.QualityLevels.Count > 0)
        {
            QualitySettings.Internal_SetNames(rp.QualityLevels.ConvertAll(l => l.Name).ToArray());
            QualitySettings.s_LevelSettings = rp.QualityLevels.ConvertAll(l => l.Settings);
            QualitySettings.Internal_SetTextureMipmapLimitGroupNames(rp.TextureMipmapLimitGroupNames);
            QualitySettings.Internal_SetInitialQualityLevel(rp.CurrentQuality);
        }
    }

    static void SeedBuiltinResources(Dictionary<string, Dictionary<long, (int Class, string Name, string Path)>> builtins)
    {
        if (builtins == null || builtins.Count == 0) return;
        foreach (var (kind, table) in builtins)
        {
            var names = kind == "extra" ? BuiltinShaders.ExtraNames : BuiltinShaders.DefaultNames;
            var classes = kind == "extra" ? BuiltinObjects.ExtraClasses : BuiltinObjects.DefaultClasses;
            var paths = kind == "extra" ? BuiltinResources.ExtraPaths : BuiltinResources.DefaultPaths;
            foreach (var (fileId, entry) in table)
            {
                names[fileId] = entry.Name;
                classes[fileId] = entry.Class;
                if (!string.IsNullOrEmpty(entry.Path))
                    paths[(entry.Path, entry.Class)] = fileId;
            }
        }
    }

    static void ApplyShaderHeaderState(Shader shader, string name)
    {
        if (shader == null || string.IsNullOrEmpty(name)) return;
        if (s_ShaderHeaders.TryGetValue(name, out var header) && !string.IsNullOrEmpty(header))
        {
            int q = ShaderLab.Queue(header);
            if (q > 0) shader.m_RenderQueue = q;
            shader.m_PassState = ShaderLab.ParsePassState(header);
            BuiltinShaders.ApplySource(shader, header);
        }
    }

    static void RegisterPackedShaderImporter(
        Dictionary<string, string> shaderGuids,
        Dictionary<string, string> shaderHeaders)
    {
        s_ShaderNameByGuid.Clear();
        s_ShaderHeaders.Clear();
        s_ProjectShaders.Clear();
        foreach (var kv in shaderGuids)
            s_ShaderNameByGuid[kv.Key] = kv.Value;
        foreach (var kv in shaderHeaders)
            s_ShaderHeaders[kv.Key] = kv.Value;
        BuiltinShaders.PackedSourceLookup = name =>
            !string.IsNullOrEmpty(name) && s_ShaderHeaders.TryGetValue(name, out var hdr) ? hdr : null;
        AssetImporters.EnsureRegistered();
        AssetDatabaseRuntime.Importers["shader"] = ImportPackedShader;
        AssetDatabaseRuntime.Importers["compute"] = ImportPackedComputeShader;
    }

    static LoadedFile ImportPackedComputeShader(AssetDatabaseRuntime.AssetInfo info)
    {
        string path = !string.IsNullOrEmpty(info.Path) ? info.Path : info.Guid;
        string name = Path.GetFileNameWithoutExtension(path);
        string stub = !string.IsNullOrEmpty(path) && s_ShaderHeaders.TryGetValue(path, out var h)
            ? h
            : "";
        var shader = UnityEngine.ComputeShader.FromFile(path, name, stub);
        var file = new LoadedFile { MainObject = shader };
        file.Objects[ComputeShaderImporter.FileId] = shader;
        return file;
    }

    static LoadedFile ImportPackedShader(AssetDatabaseRuntime.AssetInfo info)
    {
        string shaderName = !string.IsNullOrEmpty(info.Path) ? info.Path : info.Guid;
        if (!string.IsNullOrEmpty(info.Guid)
            && s_ShaderNameByGuid.TryGetValue(info.Guid, out var mapped)
            && !string.IsNullOrEmpty(mapped))
        {
            shaderName = mapped;
        }
        if (!s_ProjectShaders.TryGetValue(shaderName, out var shader) || shader == null)
        {
            using (ObjectRegistry.AsAssets())
                shader = Shader.Create(shaderName, BuiltinShaders.DefaultQueue(shaderName));
            ApplyShaderHeaderState(shader, shaderName);
            shader.IsPersistentAsset = true;
            s_ProjectShaders[shaderName] = shader;
        }
        var file = new LoadedFile { MainObject = shader };
        file.Objects[4800000] = shader;
        file.Objects[-6465566751694194690] = shader;
        return file;
    }

    ref struct BootBinReader
    {
        ReadOnlySpan<byte> _data;
        int _pos;

        public BootBinReader(ReadOnlySpan<byte> data)
        {
            _data = data;
            _pos = 0;
        }

        void Need(int n)
        {
            if (n < 0 || _pos + n > _data.Length)
                throw new InvalidDataException($"Truncated UBC1 boot config at offset {_pos} (need {n}, len {_data.Length})");
        }

        public byte ReadU8() { Need(1); return _data[_pos++]; }
        public bool ReadBool() => ReadU8() != 0;
        public int ReadI32() { Need(4); int v = BitConverter.ToInt32(_data.Slice(_pos, 4)); _pos += 4; return v; }
        public uint ReadU32() { Need(4); uint v = BitConverter.ToUInt32(_data.Slice(_pos, 4)); _pos += 4; return v; }
        public long ReadI64() { Need(8); long v = BitConverter.ToInt64(_data.Slice(_pos, 8)); _pos += 8; return v; }
        public float ReadF32() { Need(4); float v = BitConverter.ToSingle(_data.Slice(_pos, 4)); _pos += 4; return v; }
        public double ReadF64() { Need(8); double v = BitConverter.ToDouble(_data.Slice(_pos, 8)); _pos += 8; return v; }
        public int ReadLen()
        {
            uint len = ReadU32();
            if (len > int.MaxValue) throw new InvalidDataException($"Invalid UBC1 length {len}");
            return (int)len;
        }
        public string ReadStr()
        {
            int len = ReadLen();
            if (len == 0) return "";
            Need(len);
            string s = Encoding.UTF8.GetString(_data.Slice(_pos, len));
            _pos += len;
            return s;
        }
        public string? ReadOptStr() => ReadBool() ? ReadStr() : null;
        public List<string> ReadStrList()
        {
            int n = ReadLen();
            var list = new List<string>(n);
            for (int i = 0; i < n; i++) list.Add(ReadStr());
            return list;
        }
    }

    internal static DesktopBootConfig ParseBootConfigBinary(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8 || data[0] != (byte)'U' || data[1] != (byte)'B' || data[2] != (byte)'C' || data[3] != (byte)'1')
            throw new InvalidDataException("Invalid desktop UBC1 boot config magic");
        var r = new BootBinReader(data.Slice(4));
        uint version = r.ReadU32();
        if (version != DesktopBootConfigVersion)
            throw new InvalidDataException($"Unsupported desktop UBC1 boot config version {version} (expected {DesktopBootConfigVersion})");

        var cfg = new DesktopBootConfig
        {
            DataDir = r.ReadStr(),
            ManagedDir = r.ReadStr(),
            FacadeDir = r.ReadStr(),
            AssembliesDir = r.ReadStr(),
            PluginsDir = r.ReadStr(),
            StreamingAssetsDir = r.ReadStr(),
            PersistentDataPath = r.ReadStr(),
            PlayerPrefsPath = r.ReadStr(),
            GraphicsDevice = r.ReadStr(),
            RenderingThreadingMode = r.ReadStr(),
            ScreenWidth = r.ReadI32(),
            ScreenHeight = r.ReadI32(),
            BatchMode = r.ReadBool(),
            CommandLine = r.ReadStrList(),

            TargetOs = r.ReadStr(),
            ProductName = r.ReadStr(),
            CompanyName = r.ReadStr(),
            ProductGuid = r.ReadStr(),
            BundleId = r.ReadStr(),
            Version = r.ReadStr(),
            UnityVersion = r.ReadStr(),
            UnityRevision = r.ReadStr(),
            IsDevelopmentBuild = r.ReadBool(),
            DefaultScreenWidth = r.ReadI32(),
            DefaultScreenHeight = r.ReadI32(),
            FullscreenMode = r.ReadU8(),
            ResizableWindow = r.ReadBool(),
            DefaultIsNativeResolution = r.ReadBool(),
            RunInBackground = r.ReadBool(),
            FirstScene = r.ReadStr(),
        };

        int sceneCount = r.ReadLen();
        cfg.BuildScenes.Capacity = sceneCount;
        for (int i = 0; i < sceneCount; i++)
            cfg.BuildScenes.Add((r.ReadStr(), r.ReadStr()));

        cfg.Tags = r.ReadStrList();
        cfg.Layers = r.ReadStrList();
        cfg.RenderingLayers = r.ReadStrList();

        int slCount = r.ReadLen();
        cfg.SortingLayers.Capacity = slCount;
        for (int i = 0; i < slCount; i++)
            cfg.SortingLayers.Add((r.ReadStr(), r.ReadI32(), r.ReadBool()));

        cfg.FixedDeltaTime = r.ReadF64();
        cfg.FixedDeltaTimeTicks = r.ReadBool();
        cfg.MaximumDeltaTime = r.ReadF32();
        cfg.MaximumParticleDeltaTime = r.ReadF32();
        cfg.TimeScale = r.ReadF32();
        cfg.ActiveInputHandler = r.ReadI32();

        int axisCount = r.ReadLen();
        cfg.InputAxes.Capacity = axisCount;
        for (int i = 0; i < axisCount; i++)
        {
            cfg.InputAxes.Add(new Input.InputAxis
            {
                Name = r.ReadStr(),
                Negative = r.ReadStr(),
                Positive = r.ReadStr(),
                AltNegative = r.ReadStr(),
                AltPositive = r.ReadStr(),
                Gravity = r.ReadF32(),
                Dead = r.ReadF32(),
                Sensitivity = r.ReadF32(),
                Snap = r.ReadBool(),
                Invert = r.ReadBool(),
                Type = r.ReadI32(),
                Axis = r.ReadI32(),
                JoyNum = r.ReadI32(),
            });
        }

        cfg.ColorSpace = r.ReadI32();
        cfg.VSyncCount = r.ReadI32();
        cfg.TransparencySortMode = r.ReadI32();
        cfg.TransparencySortAxis = new[] { r.ReadF32(), r.ReadF32(), r.ReadF32() };
        cfg.TierUseHdr = new[] { r.ReadBool(), r.ReadBool(), r.ReadBool() };
        cfg.ShaderDefines = r.ReadStrList();
        cfg.ScriptingDefines = r.ReadStrList();
        cfg.Features = r.ReadStrList();
        cfg.DisabledModules = r.ReadStrList();

        int preloadCount = r.ReadLen();
        cfg.PreloadedAssets.Capacity = preloadCount;
        for (int i = 0; i < preloadCount; i++)
            cfg.PreloadedAssets.Add((r.ReadStr(), r.ReadI64()));

        int builtinTableCount = r.ReadLen();
        for (int t = 0; t < builtinTableCount; t++)
        {
            string kind = r.ReadStr();
            int entryCount = r.ReadLen();
            var table = new Dictionary<long, (int, string, string)>(entryCount);
            for (int e = 0; e < entryCount; e++)
            {
                long fid = r.ReadI64();
                table[fid] = (r.ReadI32(), r.ReadStr(), r.ReadStr());
            }
            cfg.Builtins[kind] = table;
        }

        int removedCount = r.ReadLen();
        for (int i = 0; i < removedCount; i++)
        {
            string path = r.ReadStr();
            cfg.BuiltinRemovedPaths[path] = (r.ReadStr(), r.ReadStr());
        }

        int sgCount = r.ReadLen();
        for (int i = 0; i < sgCount; i++)
        {
            string guid = r.ReadStr();
            string name = r.ReadStr();
            if (!string.IsNullOrEmpty(guid) && !string.IsNullOrEmpty(name))
                cfg.ShaderGuids[guid] = name;
        }

        int shCount = r.ReadLen();
        for (int i = 0; i < shCount; i++)
        {
            string name = r.ReadStr();
            string hdr = r.ReadStr();
            if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(hdr))
                cfg.ShaderHeaders[name] = hdr;
        }

        int asmCount = r.ReadLen();
        cfg.Assemblies.Capacity = asmCount;
        for (int i = 0; i < asmCount; i++)
        {
            var entry = new DesktopAssemblyEntry
            {
                Name = r.ReadStr(),
                DllFileName = r.ReadStr(),
                PluginGuid = r.ReadOptStr(),
                HasPrebakedIdentity = r.ReadBool(),
                IdentityName = r.ReadStr(),
                IdentityVersion = r.ReadStr(),
                IsReferenceAssembly = r.ReadBool(),
            };
            int scCount = r.ReadLen();
            entry.Scripts.Capacity = scCount;
            for (int s = 0; s < scCount; s++)
            {
                entry.Scripts.Add((r.ReadStr(), r.ReadOptStr(), r.ReadStr(), r.ReadOptStr(), r.ReadI32()));
            }
            entry.HasPrebakedPluginScripts = r.ReadBool();
            int psCount = r.ReadLen();
            entry.PluginScripts.Capacity = psCount;
            for (int p = 0; p < psCount; p++)
            {
                long fid = r.ReadI64();
                string fullName = r.ReadStr();
                byte flags = r.ReadU8();
                entry.PluginScripts.Add((fid, fullName, (flags & 1) != 0, (flags & 2) != 0, (flags & 4) != 0));
            }
            cfg.Assemblies.Add(entry);
        }

        cfg.HasRuntimeInitializerManifest = r.ReadBool();
        int riCount = r.ReadLen();
        cfg.RuntimeInitializers.Capacity = riCount;
        for (int i = 0; i < riCount; i++)
            cfg.RuntimeInitializers.Add((r.ReadStr(), r.ReadStr(), r.ReadStr()));

        cfg.NativePlugins = r.ReadStrList();
        cfg.PreloadedNativePlugins = r.ReadStrList();
        cfg.RenderPipelineJson = r.ReadStr();
        return cfg;
    }
}
