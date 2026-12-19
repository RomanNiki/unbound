using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using Unbound.Compiler;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace Unbound.Host;

internal sealed class BuildCallbackScriptInfo
{
    public string ClassName { get; set; } = "";
    public string Guid { get; set; } = "";
    public string? Namespace { get; set; }
    public string FileName { get; set; } = "";
}

internal sealed class BuildCallbackAssemblyMeta
{
    public string? Asmdef { get; set; }
    public bool Editor { get; set; }
    public List<string> Sources { get; set; } = new();
    public List<string> Defines { get; set; } = new();
    public List<string> References { get; set; } = new();
    public string? RootNamespace { get; set; }
    public bool AllowUnsafe { get; set; }
    public string? ResponseFile { get; set; }
    public List<string>? ResponseFileDefines { get; set; }
}

internal sealed class BuildCallbacksSetup
{
    public CompileRequest Compilation { get; set; } = new();
    public string Release { get; set; } = "";
    public string FacadeDir { get; set; } = "";
    public string UnboundDir { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public string Platform { get; set; } = "";
    public string? IosSdk { get; set; }
    public List<string> NativePlugins { get; set; } = new();
    public List<string> PreloadedNativePlugins { get; set; } = new();
    public List<string> ExtraPlugins { get; set; } = new();
    public string FrameworkDir { get; set; } = "";
    public bool DeferInitializeOnLoad { get; set; }
    public Dictionary<string, List<BuildCallbackScriptInfo>> Scripts { get; set; } = new();
    public Dictionary<string, BuildCallbackAssemblyMeta> AssemblyMeta { get; set; } = new();
    public List<PackageConfig> Packages { get; set; } = new();
}

internal sealed class BuildCallbacksPrepareResponse
{
    public int Failed { get; set; }
    public List<string> Errors { get; set; } = new();
    public int InitializedCount { get; set; }
    public int PreprocessCount { get; set; }
    public int PostGenerateGradleCount { get; set; }
    public int PostprocessCount { get; set; }
    public List<string> ExcludedPlugins { get; set; } = new();
}

internal sealed class RunBuildCallbacksRequest
{
    public string Phase { get; set; } = "";
    public string Platform { get; set; } = "Android";
    public string? IosSdk { get; set; }
    public string OutputPath { get; set; } = "";
    public string? GradlePath { get; set; }
    public bool Release { get; set; } = true;
    public bool Aab { get; set; }
    public ulong TotalSize { get; set; }
    public double ElapsedMs { get; set; }
    public bool Succeeded { get; set; } = true;
}

internal sealed class AdditionalStreamingAssetEntry
{
    public string SourcePath { get; set; } = "";
    public string TargetRelativePath { get; set; } = "";
}

internal sealed class PreloadedAssetEntry
{
    public string Guid { get; set; } = "";
    public long FileId { get; set; }
}

internal sealed class RunBuildCallbacksResponse
{
    public List<string> Invoked { get; set; } = new();
    public List<AdditionalStreamingAssetEntry> AdditionalStreamingAssets { get; set; } = new();
    public List<string> ExcludedPlugins { get; set; } = new();
    public List<PreloadedAssetEntry> PreloadedAssets { get; set; } = new();
}

internal sealed class ImportScriptedAssetItem
{
    public string Guid { get; set; } = "";
    public string Path { get; set; } = "";
    public string File { get; set; } = "";
    public string ImporterGuid { get; set; } = "";
    public long ImporterFileId { get; set; } = 11500000;
}

internal sealed class ImportScriptedAssetsRequest
{
    public List<ImportScriptedAssetItem> Assets { get; set; } = new();
}

internal sealed class ImportedScriptedAssetResult
{
    public string Guid { get; set; } = "";
    public long MainFileId { get; set; }
    public string Yaml { get; set; } = "";
}

internal sealed class ImportScriptedAssetsResponse
{
    public List<ImportedScriptedAssetResult> Assets { get; set; } = new();
}

internal sealed class ScanPluginTypesRequest
{
    public List<string> DllPaths { get; set; } = new();
    public List<string> PreserveScanDllPaths { get; set; } = new();
    public Dictionary<string, List<string>> LinkXmlWildcards { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class ScannedPluginType
{
    public string Assembly { get; set; } = "";
    public string FullName { get; set; } = "";
}

internal sealed class ScanPluginTypesResponse
{
    public List<ScannedPluginType> Types { get; set; } = new();
    public List<ScannedPluginType> SerializableTypes { get; set; } = new();
    public List<string> BinaryFormatterRdTypes { get; set; } = new();
    public List<string> OdinSerializerRdTypes { get; set; } = new();
    public List<ScannedPluginType> DynamicDependencyTypes { get; set; } = new();
    public List<string> RootAssemblies { get; set; } = new();
    public List<string> InitializerAssemblies { get; set; } = new();
    public Dictionary<string, List<string>> AssemblyReferences { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, List<string>>> ExpandedLinkXmlTypes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

internal sealed class BakeScriptedAssetItem
{
    public string Guid { get; set; } = "";
    public string OutputPath { get; set; } = "";
    public string SicoOutputPath { get; set; } = "";
    public string HierarchyOutputPath { get; set; } = "";
}

internal sealed class BakeScriptedAssetsRequest
{
    public List<BakeScriptedAssetItem> Assets { get; set; } = new();
    public string FallbackOutputDir { get; set; } = "";
    public List<string> CustomPipelineGuids { get; set; } = new();
}

internal sealed class BakedSicoAssetResult
{
    public string Guid { get; set; } = "";
    public string SicoPath { get; set; } = "";
    public string HierarchyPath { get; set; } = "";
    public long MainFileId { get; set; }
    public List<string> ExternalGuids { get; set; } = new();
}

internal sealed class SynthesizedRpGlobalSettingsResult
{
    public string PipelineType { get; set; } = "";
    public string Guid { get; set; } = "";
    public long FileId { get; set; }
    public string OutputPath { get; set; } = "";
}

internal sealed class BakeScriptedAssetsResponse
{
    public List<string> BakedGuids { get; set; } = new();
    public List<BakedSicoAssetResult> BakedSicoAssets { get; set; } = new();
    public List<SynthesizedRpGlobalSettingsResult> SynthesizedRpGlobals { get; set; } = new();
}

internal sealed class RewriteMobileAssembliesRequest
{
    public string Directory { get; set; } = "";
    public List<string> SearchDirectories { get; set; } = new();
    public string FacadeDir { get; set; } = "";
    public string UnityRelease { get; set; } = "";
    public string Platform { get; set; } = "";
    public List<string> PluginDllNames { get; set; } = new();
}

internal sealed class MobilePluginScriptMetadata
{
    public long FileId { get; set; }
    public string TypeFullName { get; set; } = "";
    public bool IsScriptClass { get; set; }
    public bool IsPluginAsset { get; set; }
    public bool IsNested { get; set; }
}

internal sealed class MobileAssemblyBootMetadata
{
    public string IdentityName { get; set; } = "";
    public string IdentityVersion { get; set; } = "";
    public bool IsReferenceAssembly { get; set; }
    public List<MobilePluginScriptMetadata> PluginScripts { get; set; } = new();
}

internal sealed class MobileRuntimeInitMethodMetadata
{
    public string AssemblyFileName { get; set; } = "";
    public string TypeFullName { get; set; } = "";
    public string MethodName { get; set; } = "";
}

internal sealed class RewriteMobileAssembliesResponse
{
    public int Rewritten { get; set; }
    public List<string> PassesExecuted { get; set; } = new();
    public string? EngineMathDll { get; set; }
    public bool HasBootMetadata { get; set; }
    public Dictionary<string, MobileAssemblyBootMetadata> AssemblyMetadata { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<MobileRuntimeInitMethodMetadata> RuntimeInitMethods { get; set; } = new();
}

public static class BuildCallbacksHost
{
    static string s_WorkingDirectory = "";

    [UnmanagedCallersOnly]
    public static unsafe int InitializeNative(void* api)
    {
        if (api == null) return 1;
        Native.Initialize((NativeApi*)api);
        return 0;
    }

    internal static BuildCallbacksPrepareResponse Prepare(BuildCallbacksSetup setup)
    {
        UnityEditor.Build.Content.ContentBuildInterface.ClearInspectCache();
        Application.s_BatchMode = true;
        var compiled = setup.Compilation.Assemblies.Count > 0
            ? Entry.Compiler.Compile(setup.Compilation)
            : new CompileResponse();
        if (compiled.Failed > 0)
        {
            var errors = new List<string>();
            foreach (var asm in compiled.Assemblies)
            {
                if (asm.Status == "failed")
                {
                    foreach (var err in asm.Errors)
                        errors.Add($"[{asm.Name}] {err}");
                }
            }
            return new BuildCallbacksPrepareResponse { Failed = compiled.Failed, Errors = errors };
        }

        s_WorkingDirectory = !string.IsNullOrEmpty(setup.WorkingDirectory) && Directory.Exists(setup.WorkingDirectory)
            ? setup.WorkingDirectory
            : setup.Compilation.ProjectPath;
        ProjectInfo.ProjectPath = s_WorkingDirectory;
        ProjectInfo.ProjectRootPath = setup.Compilation.ProjectPath;
        ProjectInfo.AssetsPath = Path.Combine(s_WorkingDirectory, "Assets");
        if (!string.IsNullOrEmpty(setup.UnboundDir))
            ProjectInfo.UnboundDirectoryPath = setup.UnboundDir;
        ProjectInfo.UnityVersion = setup.Release;
        if (setup.Packages != null && setup.Packages.Count > 0)
        {
            UnityEditor.PackageManager.PackageInfo.Register(setup.Packages.Select(p =>
                UnityEditor.PackageManager.PackageInfo.Create(
                    p.Name,
                    p.Version,
                    (UnityEditor.PackageManager.PackageSource)p.Source,
                    p.ResolvedPath,
                    p.DisplayName,
                    p.Description,
                    p.Category,
                    p.Type,
                    p.Keywords.ToArray(),
                    p.IsDirectDependency)));
            AssetDatabase.RegisterOfflinePackages(setup.Packages.Select(p =>
                (p.Name, p.ResolvedPath, p.Source is 3 or 4)));
        }
        GameDomain.FrameworkDir = !string.IsNullOrEmpty(setup.FrameworkDir)
            ? setup.FrameworkDir
            : setup.Compilation.BclReferences.Select(Path.GetDirectoryName).FirstOrDefault();
        GameDomain.NativePlugins = setup.NativePlugins ?? new List<string>();
        GameDomain.PreloadedNativePlugins = setup.PreloadedNativePlugins ?? new List<string>();
        ApplyTargetBuildContext(setup.Platform, setup.IosSdk);

        var assemblies = new List<GameAssembly>();
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var result in compiled.Assemblies)
        {
            if (result.Dll == null) continue;
            var spec = setup.Compilation.Assemblies.First(a => a.Name == result.Name);
            var assembly = new GameAssembly
            {
                Name = result.Name,
                Dll = result.Dll,
                Pdb = result.Pdb,
                SourcePath = spec.Sources.FirstOrDefault(),
            };
            if (setup.AssemblyMeta != null && setup.AssemblyMeta.TryGetValue(result.Name, out var meta))
            {
                assembly.Asmdef = meta.Asmdef ?? "";
                assembly.Editor = meta.Editor;
                assembly.Sources = meta.Sources?.ToArray() ?? Array.Empty<string>();
                assembly.Defines = meta.Defines?.ToArray() ?? Array.Empty<string>();
                assembly.References = meta.References?.ToArray() ?? Array.Empty<string>();
                assembly.RootNamespace = meta.RootNamespace ?? "";
                assembly.AllowUnsafe = meta.AllowUnsafe;
                assembly.ResponseFile = meta.ResponseFile;
                assembly.ResponseFileDefines = meta.ResponseFileDefines?.ToArray();
            }
            if (setup.Scripts.TryGetValue(result.Name, out var scriptList) && scriptList.Count > 0)
            {
                foreach (var sc in scriptList)
                    assembly.Scripts.Add((sc.ClassName, sc.Guid, sc.Namespace, sc.FileName));
            }
            else
            {
                foreach (var srcFile in spec.Sources)
                {
                    string metaPath = srcFile + ".meta";
                    if (!File.Exists(metaPath)) continue;
                    string? guid = ReadMetaGuid(metaPath);
                    if (string.IsNullOrEmpty(guid)) continue;
                    string stem = Path.GetFileNameWithoutExtension(srcFile);
                    if (!string.IsNullOrEmpty(stem))
                        assembly.Scripts.Add((stem, guid, "", stem));
                }
            }
            assemblies.Add(assembly);
            added.Add(assembly.Name);
            foreach (var plugin in spec.Plugins)
            {
                string name = Path.GetFileNameWithoutExtension(plugin);
                if (added.Add(name))
                    assemblies.Add(new GameAssembly { Name = name, Dll = plugin, SourcePath = plugin, PluginGuid = GuidOf(plugin + ".meta") });
            }
        }
        if (setup.ExtraPlugins != null)
        {
            foreach (var plugin in setup.ExtraPlugins)
            {
                if (string.IsNullOrEmpty(plugin) || !File.Exists(plugin)) continue;
                string name = Path.GetFileNameWithoutExtension(plugin);
                if (added.Add(name))
                    assemblies.Add(new GameAssembly { Name = name, Dll = plugin, SourcePath = plugin, PluginGuid = GuidOf(plugin + ".meta") });
            }
        }
        if (!string.IsNullOrEmpty(setup.FacadeDir))
            Unbound.MonoTypeNames.FacadeDir = setup.FacadeDir;
        Game.InstallImageFilter(setup.FacadeDir ?? "");
        if (GameDomain.ImageFilter != null)
        {
            // Keep CoreCLR's runtime directory as the single BCL source for Cecil resolution so
            // Unity's NetStandard shim assemblies cannot form cross-directory type-forwarding cycles
            // (e.g., System.dll <-> System.Text.RegularExpressions.dll).
            var searchDirectories = new List<string>
            {
                Path.GetDirectoryName(typeof(UnityEngine.Object).Assembly.Location)!,
                setup.FacadeDir,
            };
            foreach (var a in assemblies)
            {
                var dir = Path.GetDirectoryName(a.Dll);
                if (!string.IsNullOrEmpty(dir)) searchDirectories.Add(dir);
            }
            searchDirectories.Add(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
            AccessChecks.SetSearchDirectories(
                searchDirectories.Where(d => !string.IsNullOrEmpty(d)).Distinct(),
                assemblies.GroupBy(a => a.Name).ToDictionary(g => g.Key, g => g.First().Dll));
        }

        GameDomain.Load(assemblies, setup.FacadeDir);
        AccessChecks.ReleaseResolved();
        ConfigureHeadlessAssetBridge();
        AssetImporters.EnsureRegistered();
        ScriptedImports.RegisterExtensions(rewriteStale: false);

        var loadedAssemblies = GameDomain.Assemblies();
        List<string> initialized = new();
        if (!setup.DeferInitializeOnLoad)
        {
            string prevCwd = Directory.GetCurrentDirectory();
            string workDir = !string.IsNullOrEmpty(s_WorkingDirectory) && Directory.Exists(s_WorkingDirectory)
                ? s_WorkingDirectory
                : ProjectInfo.ProjectPath;
            bool changedCwd = !string.IsNullOrEmpty(workDir) && Directory.Exists(workDir);
            if (changedCwd) Directory.SetCurrentDirectory(workDir);
            try
            {
                initialized = BuildCallbackPipeline.RunInitializeOnLoad(loadedAssemblies);
            }
            finally
            {
                if (changedCwd && Directory.Exists(prevCwd))
                    Directory.SetCurrentDirectory(prevCwd);
            }
        }

        var discovered = BuildCallbackPipeline.Discover(loadedAssemblies);
        return new BuildCallbacksPrepareResponse
        {
            Failed = 0,
            InitializedCount = initialized.Count,
            PreprocessCount = discovered.PreprocessCount,
            PostGenerateGradleCount = discovered.PostGenerateGradleCount,
            PostprocessCount = discovered.PostprocessCount,
            ExcludedPlugins = AssetImporter.CollectExcludedBuildPlugins(),
        };
    }

    internal static void ApplyTargetBuildContext(string? platform, string? iosSdk)
    {
        if (!string.IsNullOrEmpty(platform))
        {
            switch (platform.ToLowerInvariant())
            {
                case "ios":
                case "iphone":
                case "ios-sim":
                case "iossim":
                    EditorUserBuildSettingsInfo.ActiveBuildTarget = BuildTarget.iOS;
                    EditorUserBuildSettingsInfo.ActiveGroup = BuildTargetGroup.iOS;
                    break;
                case "android":
                    EditorUserBuildSettingsInfo.ActiveBuildTarget = BuildTarget.Android;
                    EditorUserBuildSettingsInfo.ActiveGroup = BuildTargetGroup.Android;
                    break;
                case "webgl":
                    EditorUserBuildSettingsInfo.ActiveBuildTarget = BuildTarget.WebGL;
                    EditorUserBuildSettingsInfo.ActiveGroup = BuildTargetGroup.WebGL;
                    break;
                case "macos":
                case "osx":
                case "standaloneosx":
                    EditorUserBuildSettingsInfo.ActiveBuildTarget = BuildTarget.StandaloneOSX;
                    EditorUserBuildSettingsInfo.ActiveGroup = BuildTargetGroup.Standalone;
                    break;
                case "linux":
                case "linux64":
                case "standalonelinux64":
                    EditorUserBuildSettingsInfo.ActiveBuildTarget = BuildTarget.StandaloneLinux64;
                    EditorUserBuildSettingsInfo.ActiveGroup = BuildTargetGroup.Standalone;
                    break;
                case "windows":
                case "win64":
                case "standalonewindows64":
                    EditorUserBuildSettingsInfo.ActiveBuildTarget = BuildTarget.StandaloneWindows64;
                    EditorUserBuildSettingsInfo.ActiveGroup = BuildTargetGroup.Standalone;
                    break;
                case "standalone":
                    EditorUserBuildSettingsInfo.ActiveBuildTarget = OperatingSystem.IsMacOS()
                        ? BuildTarget.StandaloneOSX
                        : OperatingSystem.IsWindows()
                            ? BuildTarget.StandaloneWindows64
                            : BuildTarget.StandaloneLinux64;
                    EditorUserBuildSettingsInfo.ActiveGroup = BuildTargetGroup.Standalone;
                    break;
            }
        }

        if (!string.IsNullOrWhiteSpace(iosSdk))
        {
            PlayerSettings.iOS.s_BuildSdkVersionOverride = iosSdk.Trim().ToLowerInvariant() switch
            {
                "simulatorsdk" or "iphonesimulator" or "simulator" or "ios-sim" => iOSSdkVersion.SimulatorSDK,
                "devicesdk" or "iphoneos" or "device" => iOSSdkVersion.DeviceSDK,
                _ => null,
            };
        }
        else
        {
            PlayerSettings.iOS.s_BuildSdkVersionOverride = null;
        }
    }

    static string? GuidOf(string path)
    {
        if (!File.Exists(path)) return null;
        foreach (var line in File.ReadLines(path))
            if (line.StartsWith("guid: ", StringComparison.Ordinal)) return line.Substring(6).Trim();
        return null;
    }

    internal static RunBuildCallbacksResponse Run(RunBuildCallbacksRequest request)
    {
        UnityEditor.Build.Content.ContentBuildInterface.ClearInspectCache();
        var options = request.Release ? BuildOptions.None : BuildOptions.Development;
        var result = request.Phase == "postprocess"
            ? (request.Succeeded ? BuildResult.Succeeded : BuildResult.Failed)
            : BuildResult.Unknown;
        var elapsed = TimeSpan.FromMilliseconds(Math.Max(0, request.ElapsedMs));
        var startedAt = DateTime.UtcNow - elapsed;

        var (platform, platformGroup, fileRole) = request.Platform.ToLowerInvariant() switch
        {
            "ios" or "iphone" or "ios-sim" or "iossim" => (BuildTarget.iOS, BuildTargetGroup.iOS, "XcodeProject"),
            "macos" or "osx" or "standaloneosx" => (BuildTarget.StandaloneOSX, BuildTargetGroup.Standalone, "StandalonePlayer"),
            "linux" or "linux64" or "standalonelinux64" => (BuildTarget.StandaloneLinux64, BuildTargetGroup.Standalone, "StandalonePlayer"),
            "windows" or "win64" or "standalonewindows64" => (BuildTarget.StandaloneWindows64, BuildTargetGroup.Standalone, "StandalonePlayer"),
            "standalone" => (
                OperatingSystem.IsMacOS()
                    ? BuildTarget.StandaloneOSX
                    : OperatingSystem.IsWindows()
                        ? BuildTarget.StandaloneWindows64
                        : BuildTarget.StandaloneLinux64,
                BuildTargetGroup.Standalone,
                "StandalonePlayer"
            ),
            "webgl" => (BuildTarget.WebGL, BuildTargetGroup.WebGL, "WebGLPlayer"),
            _ => (
                BuildTarget.Android,
                BuildTargetGroup.Android,
                request.Aab ? "AndroidAppBundle" : "AndroidApk"
            ),
        };
        ApplyTargetBuildContext(request.Platform, request.IosSdk);

        var summary = BuildSummary.Create(
            platform: platform,
            platformGroup: platformGroup,
            outputPath: request.OutputPath,
            options: options,
            result: result,
            totalSize: request.TotalSize,
            totalTime: elapsed,
            startedAt: startedAt);

        BuildFile[] files = Array.Empty<BuildFile>();
        if (request.Phase == "postprocess" && !string.IsNullOrEmpty(request.OutputPath))
        {
            files = new[] { new BuildFile(1, request.OutputPath, fileRole, request.TotalSize) };
        }

        var report = BuildReport.Create(summary, files);
        var loaded = GameDomain.Assemblies();

        string prevCwd = Directory.GetCurrentDirectory();
        string workDir = !string.IsNullOrEmpty(s_WorkingDirectory) && Directory.Exists(s_WorkingDirectory)
            ? s_WorkingDirectory
            : ProjectInfo.ProjectPath;
        bool changedCwd = !string.IsNullOrEmpty(workDir) && Directory.Exists(workDir);
        if (changedCwd) Directory.SetCurrentDirectory(workDir);
        try
        {
            var additionalStreamingAssets = new List<AdditionalStreamingAssetEntry>();
            var excludedPlugins = new List<string>();
            List<string> invoked;
            if (request.Phase == "preprocess")
            {
                var buildOpts = new BuildPlayerOptions
                {
                    target = platform,
                    targetGroup = platformGroup,
                    locationPathName = request.OutputPath ?? string.Empty,
                    options = options,
                    scenes = EditorBuildSettings.scenes
                        .Where(s => s != null && s.enabled && !string.IsNullOrEmpty(s.path))
                        .Select(s => s.path)
                        .ToArray(),
                };
                var procInvoked = BuildCallbackPipeline.RunBuildPlayerProcessors(
                    loaded,
                    buildOpts,
                    out var streamingPairs);
                foreach (var (src, rel) in streamingPairs)
                {
                    additionalStreamingAssets.Add(new AdditionalStreamingAssetEntry
                    {
                        SourcePath = src,
                        TargetRelativePath = rel,
                    });
                }
                var preInvoked = BuildCallbackPipeline.RunPreprocessBuild(loaded, report);
                invoked = new List<string>(procInvoked.Count + preInvoked.Count);
                invoked.AddRange(procInvoked);
                invoked.AddRange(preInvoked);
                excludedPlugins = AssetImporter.CollectExcludedBuildPlugins();
            }
            else
            {
                invoked = request.Phase switch
                {
                    "post_generate_gradle" => BuildCallbackPipeline.RunPostGenerateGradleAndroidProject(loaded, request.GradlePath ?? string.Empty),
                    "postprocess" => BuildCallbackPipeline.RunPostprocessBuild(loaded, report),
                    _ => throw new ArgumentException($"unknown build callback phase `{request.Phase}`"),
                };
            }

            var preloadedAssets = new List<PreloadedAssetEntry>();
            if (string.Equals(request.Phase, "preprocess", StringComparison.OrdinalIgnoreCase))
            {
                var preloaded = UnityEditor.PlayerSettings.GetPreloadedAssets();
                if (preloaded != null)
                {
                    foreach (var obj in preloaded)
                    {
                        if (obj == null) continue;
                        if (AssetDatabaseRuntime.TryGetLocation(obj, out var g, out var fid)
                            && !string.IsNullOrEmpty(g) && g.Length == 32 && fid != 0)
                        {
                            preloadedAssets.Add(new PreloadedAssetEntry
                            {
                                Guid = g.ToLowerInvariant(),
                                FileId = fid,
                            });
                        }
                    }
                }
            }

            return new RunBuildCallbacksResponse
            {
                Invoked = invoked,
                AdditionalStreamingAssets = additionalStreamingAssets,
                ExcludedPlugins = excludedPlugins,
                PreloadedAssets = preloadedAssets,
            };
        }
        finally
        {
            if (changedCwd && Directory.Exists(prevCwd))
                Directory.SetCurrentDirectory(prevCwd);
        }
    }

    internal static BakeScriptedAssetsResponse BakeScriptedAssets(BakeScriptedAssetsRequest request)
    {
        var baked = new List<string>();
        var bakedSico = new List<BakedSicoAssetResult>();
        if (request?.Assets == null || request.Assets.Count == 0)
            return new BakeScriptedAssetsResponse { BakedGuids = baked, BakedSicoAssets = bakedSico };

        string prevCwd = Directory.GetCurrentDirectory();
        string workDir = !string.IsNullOrEmpty(s_WorkingDirectory) && Directory.Exists(s_WorkingDirectory)
            ? s_WorkingDirectory
            : ProjectInfo.ProjectPath;
        bool changedCwd = !string.IsNullOrEmpty(workDir) && Directory.Exists(workDir);
        if (changedCwd) Directory.SetCurrentDirectory(workDir);
        try
        {
            var orderedItems = request.Assets
                .OrderBy(a =>
                {
                    string p = AssetDatabase.GUIDToAssetPath(a.Guid) ?? "";
                    return p.EndsWith(".shadersubgraph", StringComparison.OrdinalIgnoreCase) ? 0
                        : p.EndsWith(".shadergraph", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
                })
                .ToList();
            foreach (var item in orderedItems)
            {
                if (string.IsNullOrEmpty(item.Guid) || string.IsNullOrEmpty(item.OutputPath)) continue;
                try
                {
                    var file = AssetDatabaseRuntime.LoadFile(item.Guid);
                    if (file == null || file.Objects.Count == 0) continue;

                    bool needsSico = !string.IsNullOrEmpty(item.SicoOutputPath)
                        && file.Objects.Values.Any(o =>
                            o is UnityEngine.GameObject
                            || o is UnityEngine.Sprite
                            || o is UnityEngine.Texture2D
                            || o is UnityEngine.Mesh
                            || o is UnityEngine.SpeedTreeWindAsset);

                    if (needsSico)
                    {
                        if (ScriptedArtifactObjectCodec.TrySerialize(
                            file, file.Path, item.Guid, out var payload, out var externalGuids, out var skipReason))
                        {
                            var compressed = ScriptedArtifactReader.CompressPayload(payload);
                            string? sicoParent = Path.GetDirectoryName(item.SicoOutputPath);
                            if (!string.IsNullOrEmpty(sicoParent)) Directory.CreateDirectory(sicoParent);
                            File.WriteAllBytes(item.SicoOutputPath, compressed);

                            long mainFileId = 0;
                            if (file.MainObject != null)
                            {
                                foreach (var kv in file.Objects)
                                {
                                    if (ReferenceEquals(kv.Value, file.MainObject))
                                    {
                                        mainFileId = kv.Key;
                                        break;
                                    }
                                }
                            }

                            string writtenHierarchy = "";
                            if (file.MainObject is UnityEngine.GameObject root && !string.IsNullOrEmpty(item.HierarchyOutputPath))
                            {
                                try
                                {
                                    string hierarchyYaml = ImportedPrefabDocuments.Write(file, root);
                                    string? hParent = Path.GetDirectoryName(item.HierarchyOutputPath);
                                    if (!string.IsNullOrEmpty(hParent)) Directory.CreateDirectory(hParent);
                                    File.WriteAllText(item.HierarchyOutputPath, hierarchyYaml, System.Text.Encoding.UTF8);
                                    writtenHierarchy = item.HierarchyOutputPath;
                                }
                                catch (Exception he)
                                {
                                    UnityEngine.Debug.LogWarning($"Unbound: writing hierarchy YAML for ScriptedImporter asset {item.Guid} ({file.Path}) failed: {he.Message}");
                                }
                            }

                            bakedSico.Add(new BakedSicoAssetResult
                            {
                                Guid = item.Guid.ToLowerInvariant(),
                                SicoPath = item.SicoOutputPath,
                                HierarchyPath = writtenHierarchy,
                                MainFileId = mainFileId,
                                ExternalGuids = externalGuids?.ToList() ?? new List<string>(),
                            });
                            continue;
                        }
                        UnityEngine.Debug.LogWarning($"Unbound: SICO serialization for ScriptedImporter asset {item.Guid} ({file.Path}) skipped ({skipReason}); falling back to YAML.");
                    }

                    if (!EditorYamlWriter.TryWriteScriptedObjects(file.Objects, file.MainObject, null, out _, out string yaml))
                        continue;

                    string? parent = Path.GetDirectoryName(item.OutputPath);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    File.WriteAllText(item.OutputPath, yaml, System.Text.Encoding.UTF8);
                    baked.Add(item.Guid.ToLowerInvariant());
                }
                catch (Exception e)
                {
                    UnityEngine.Debug.LogWarning($"Unbound: baking ScriptedImporter asset {item.Guid} failed: {e.Message}");
                }
            }
        }
        finally
        {
            if (changedCwd && Directory.Exists(prevCwd))
                Directory.SetCurrentDirectory(prevCwd);
        }
        return new BakeScriptedAssetsResponse { BakedGuids = baked, BakedSicoAssets = bakedSico };
    }

    /// <summary>Populates missing <see cref="UnityEngine.Rendering.IRenderPipelineGraphicsSettings"/>
    /// containers (including <see cref="UnityEngine.Rendering.IRenderPipelineResources"/> such as
    /// SSAO shaders and BlueNoise textures) on each project <see cref="UnityEngine.Rendering.RenderPipelineGlobalSettings"/>
    /// asset and writes the populated Unity YAML into the standalone player staging area. Also
    /// synthesizes default global settings for any configured <see cref="UnityEngine.Rendering.RenderPipelineAsset"/>
    /// whose pipeline type has no registered global settings asset in <c>GraphicsSettings.asset</c>.</summary>
    internal static BakeScriptedAssetsResponse BakeRenderPipelineGlobalSettings(BakeScriptedAssetsRequest request)
    {
        var baked = new List<string>();
        var synthesized = new List<SynthesizedRpGlobalSettingsResult>();
        bool hasAssets = request?.Assets != null && request.Assets.Count > 0;
        bool hasFallbackDir = !string.IsNullOrEmpty(request?.FallbackOutputDir);
        if (!hasAssets && !hasFallbackDir)
            return new BakeScriptedAssetsResponse { BakedGuids = baked, SynthesizedRpGlobals = synthesized };

        string prevCwd = Directory.GetCurrentDirectory();
        string workDir = !string.IsNullOrEmpty(s_WorkingDirectory) && Directory.Exists(s_WorkingDirectory)
            ? s_WorkingDirectory
            : ProjectInfo.ProjectPath;
        bool changedCwd = !string.IsNullOrEmpty(workDir) && Directory.Exists(workDir);
        if (changedCwd) Directory.SetCurrentDirectory(workDir);
        try
        {
            var coveredPipelineTypes = new HashSet<string>(StringComparer.Ordinal);
            if (hasAssets)
            {
                foreach (var item in request!.Assets)
                {
                    if (string.IsNullOrEmpty(item.Guid) || string.IsNullOrEmpty(item.OutputPath)) continue;
                    try
                    {
                        var file = AssetDatabaseRuntime.LoadFile(item.Guid);
                        if (file == null || file.MainObject is not UnityEngine.Rendering.RenderPipelineGlobalSettings settings)
                            continue;

                        UnityEditor.Rendering.EditorGraphicsSettings.PopulateRenderPipelineGraphicsSettings(settings);
                        if (!EditorYamlWriter.TryWriteScriptedObjects(file.Objects, file.MainObject, null, out _, out string yaml))
                            continue;

                        string? parent = Path.GetDirectoryName(item.OutputPath);
                        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                        File.WriteAllText(item.OutputPath, yaml, System.Text.Encoding.UTF8);
                        baked.Add(item.Guid.ToLowerInvariant());

                        var supported = settings.GetType()
                            .GetCustomAttribute<UnityEngine.Rendering.SupportedOnRenderPipelineAttribute>();
                        if (supported?.renderPipelineTypes != null)
                        {
                            foreach (var rpAssetType in supported.renderPipelineTypes)
                            {
                                var rpType = UnityEditor.Rendering.RenderPipelineEditorUtility
                                    .GetPipelineTypeFromPipelineAssetType(rpAssetType);
                                if (!string.IsNullOrEmpty(rpType?.FullName))
                                    coveredPipelineTypes.Add(rpType.FullName);
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        UnityEngine.Debug.LogWarning($"Unbound: baking RenderPipelineGlobalSettings {item.Guid} failed: {e.Message}");
                    }
                }
            }

            if (hasFallbackDir)
            {
                var configuredList = new List<UnityEngine.Rendering.RenderPipelineAsset>();
                var currentConfigured = UnityEngine.Rendering.GraphicsSettings.allConfiguredRenderPipelines;
                if (currentConfigured.Length == 0)
                {
                    UnityEngine.Rendering.GraphicsSettings.LoadProjectRenderPipelinesFromSettings();
                    currentConfigured = UnityEngine.Rendering.GraphicsSettings.allConfiguredRenderPipelines;
                }
                foreach (var p in currentConfigured)
                    if (p != null && !configuredList.Contains(p)) configuredList.Add(p);
                if (request?.CustomPipelineGuids != null)
                {
                    foreach (var rpGuid in request.CustomPipelineGuids)
                    {
                        if (string.IsNullOrWhiteSpace(rpGuid)) continue;
                        var loaded = AssetDatabaseRuntime.LoadMain(rpGuid.Trim().ToLowerInvariant(), typeof(UnityEngine.Rendering.RenderPipelineAsset))
                            as UnityEngine.Rendering.RenderPipelineAsset;
                        if (loaded != null && !configuredList.Contains(loaded))
                            configuredList.Add(loaded);
                    }
                }
                foreach (var pipelineAsset in configuredList)
                {
                    if (pipelineAsset == null) continue;
                    try
                    {
                        var rpAssetType = pipelineAsset.GetType();
                        var pipelineType = UnityEditor.Rendering.RenderPipelineEditorUtility
                            .GetPipelineTypeFromPipelineAssetType(rpAssetType);
                        if (pipelineType == null || string.IsNullOrEmpty(pipelineType.FullName))
                            continue;
                        if (!coveredPipelineTypes.Add(pipelineType.FullName))
                            continue;

                        var settings = UnityEngine.Rendering.GraphicsSettings.GetSettingsForRenderPipeline(pipelineType);
                        if (settings == null)
                        {
                            foreach (var candidate in UnityEditor.TypeCache.GetTypesDerivedFrom<UnityEngine.Rendering.RenderPipelineGlobalSettings>())
                            {
                                if (candidate.IsAbstract || candidate.IsGenericType) continue;
                                if (!UnityEngine.Rendering.SupportedOnRenderPipelineAttribute
                                    .IsTypeSupportedOnRenderPipeline(candidate, rpAssetType))
                                    continue;
                                settings = UnityEngine.ScriptableObject.CreateInstance(candidate)
                                    as UnityEngine.Rendering.RenderPipelineGlobalSettings;
                                if (settings != null) break;
                            }
                        }
                        if (settings == null) continue;

                        UnityEditor.Rendering.EditorGraphicsSettings.PopulateRenderPipelineGraphicsSettings(settings);
                        const long defaultFileId = 11400000L;
                        var singleObj = new Dictionary<long, UnityEngine.Object> { [defaultFileId] = settings };
                        if (!EditorYamlWriter.TryWriteScriptedObjects(singleObj, settings, null, out long mainFileId, out string yaml))
                            continue;

                        var hash = System.Security.Cryptography.SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes("unbound:rp-global-settings:" + pipelineType.FullName));
                        string synthGuid = Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
                        Directory.CreateDirectory(request!.FallbackOutputDir);
                        string outPath = Path.Combine(request.FallbackOutputDir, $"{synthGuid}.asset");
                        File.WriteAllText(outPath, yaml, System.Text.Encoding.UTF8);
                        synthesized.Add(new SynthesizedRpGlobalSettingsResult
                        {
                            PipelineType = pipelineType.FullName,
                            Guid = synthGuid,
                            FileId = mainFileId != 0 ? mainFileId : defaultFileId,
                            OutputPath = outPath,
                        });
                    }
                    catch (Exception e)
                    {
                        UnityEngine.Debug.LogWarning($"Unbound: synthesizing fallback RenderPipelineGlobalSettings for {pipelineAsset.GetType().Name} failed: {e.Message}");
                    }
                }
            }
        }
        finally
        {
            if (changedCwd && Directory.Exists(prevCwd))
                Directory.SetCurrentDirectory(prevCwd);
        }
        return new BakeScriptedAssetsResponse { BakedGuids = baked, SynthesizedRpGlobals = synthesized };
    }

    /// <summary>Applies all 11 desktop/mobile Cecil IL compatibility passes (<see cref="ModuleNestedTypes.Repair"/>,
    /// <see cref="GenericConstraints.Relax"/>,
    /// <see cref="AccessChecks.Relax"/>, <see cref="NativeCallbacks.KeepAlive"/>,
    /// <see cref="FrameworkShims.RedirectForPlayer"/>, <see cref="NumberFormatShims.TryRedirectForPlayer"/>,
    /// <see cref="WideFloats.TryWiden"/>, <see cref="LifetimeChecks.TryInstrument"/>,
    /// <see cref="MissingImplementations.Repair"/>, <see cref="GenericInterfaceDelegates.Repair"/>, and
    /// <see cref="GenericRecursionCycleBreaker.Repair"/>) to staged Android and iOS game/plugin assemblies
    /// at build time so standalone mobile builds match desktop IL semantics without shipping Cecil
    /// on device.</summary>
    internal static RewriteMobileAssembliesResponse RewriteMobileAssemblies(RewriteMobileAssembliesRequest request)
    {
        var response = new RewriteMobileAssembliesResponse();
        if (request == null || string.IsNullOrEmpty(request.Directory) || !Directory.Exists(request.Directory))
            return response;

        string prevUnityVersion = ProjectInfo.UnityVersion;
        int rewritten = 0;
        try
        {
            if (!string.IsNullOrEmpty(request.UnityRelease))
                ProjectInfo.UnityVersion = request.UnityRelease;

            string facadeDir = request.FacadeDir ?? "";
            if (!string.IsNullOrEmpty(facadeDir))
                LifetimeChecks.Load(facadeDir);
            else
                LifetimeChecks.Load("");

            bool widenFloats = Unbound.Runtime.Compat.ScriptFloatsWide;
            response.PassesExecuted.AddRange(new[]
            {
                "ModuleNestedTypes",
                "GenericConstraints",
                "AccessChecks",
                "NativeCallbacks",
                "FrameworkShims",
                "NumberFormatShims",
                "WideFloats",
                "LifetimeChecks",
                "MissingImplementations",
                "GenericInterfaceDelegates",
                "GenericRecursionCycleBreaker",
            });

            var pluginSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (request.PluginDllNames != null)
            {
                foreach (var p in request.PluginDllNames)
                    if (!string.IsNullOrEmpty(p)) pluginSet.Add(p);
            }

            var dirs = new List<string> { request.Directory };
            if (!string.IsNullOrEmpty(facadeDir) && Directory.Exists(facadeDir))
                dirs.Add(facadeDir);
            // Resolve Unbound's own UnityEngine.CoreModule before Unity's reference Managed/Engine
            // directory so module facade type forwarders (e.g. UnityEngine.TextAnchor) resolve to
            // Unbound's definitions rather than Unity's split reference CoreModule.
            string? engineDir = Path.GetDirectoryName(typeof(UnityEngine.Object).Assembly.Location);
            if (!string.IsNullOrEmpty(engineDir) && Directory.Exists(engineDir))
                dirs.Add(engineDir);
            if (request.SearchDirectories != null)
            {
                foreach (var d in request.SearchDirectories)
                    if (!string.IsNullOrEmpty(d) && Directory.Exists(d)) dirs.Add(d);
            }
            string runtimeDir = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
            if (!string.IsNullOrEmpty(runtimeDir) && Directory.Exists(runtimeDir))
                dirs.Add(runtimeDir);

            string engineMathFileName = WideFloats.EngineMathAssembly + ".dll";
            bool needsEngineMath = false;

            AccessChecks.SetSearchDirectories(dirs.Distinct(), new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));
            foreach (string dllPath in Directory.EnumerateFiles(request.Directory, "*.dll", SearchOption.TopDirectoryOnly)
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string fileName = Path.GetFileName(dllPath);
                if (string.Equals(fileName, engineMathFileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    byte[] original = File.ReadAllBytes(dllPath);
                    byte[] updated = ModuleNestedTypes.Repair(original);
                    updated = GenericConstraints.Relax(updated);
                    updated = AccessChecks.Relax(updated);
                    updated = NativeCallbacks.KeepAlive(updated);
                    updated = FrameworkShims.RedirectForPlayer(updated);
                    updated = NumberFormatShims.TryRedirectForPlayer(updated);
                    if (widenFloats)
                        updated = WideFloats.TryWiden(updated);
                    updated = LifetimeChecks.TryInstrument(updated);
                    if (pluginSet.Contains(fileName))
                        updated = MissingImplementations.Repair(updated);
                    updated = GenericInterfaceDelegates.Repair(updated);
                    updated = GenericRecursionCycleBreaker.Repair(updated);

                    if (!ReferenceEquals(updated, original))
                    {
                        File.WriteAllBytes(dllPath, updated);
                        rewritten++;
                    }
                    if (widenFloats && !needsEngineMath && ReferencesAssembly(updated, WideFloats.EngineMathAssembly))
                        needsEngineMath = true;
                }
                catch (Exception e)
                {
                    string platformLabel = string.IsNullOrEmpty(request.Platform) ? "Mobile" : request.Platform;
                    UnityEngine.Debug.LogWarning($"Unbound: {platformLabel} IL compat rewrite skipped for {fileName}: {e.Message}");
                }
            }

            if (needsEngineMath)
            {
                string engineMathPath = Path.Combine(request.Directory, engineMathFileName);
                File.WriteAllBytes(engineMathPath, WideFloats.EngineMathImage());
                response.EngineMathDll = engineMathFileName;
            }

            ScanMobileBootMetadata(request.Directory, pluginSet, response);
        }
        finally
        {
            AccessChecks.ReleaseResolved();
            ProjectInfo.UnityVersion = prevUnityVersion;
        }

        response.Rewritten = rewritten;
        return response;
    }

    static void ScanMobileBootMetadata(
        string directory,
        HashSet<string> pluginSet,
        RewriteMobileAssembliesResponse response)
    {
        var unityObjectTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "UnityEngine.Object",
            "UnityEngine.Component",
            "UnityEngine.Behaviour",
            "UnityEngine.MonoBehaviour",
            "UnityEngine.ScriptableObject",
            "UnityEngine.StateMachineBehaviour",
        };
        var pluginAssetTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "UnityEngine.MonoBehaviour",
            "UnityEngine.ScriptableObject",
            "UnityEngine.StateMachineBehaviour",
        };
        var runtimeInitAttrTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "UnityEngine.RuntimeInitializeOnLoadMethodAttribute",
        };

        // Seed all engine-defined UnityEngine.Object / MonoBehaviour / ScriptableObject /
        // RuntimeInitializeOnLoadMethodAttribute subclasses directly from our UnityEngine assembly
        // so cross-assembly inheritance (e.g. RenderPipelineAsset, TileBase, VolumeComponent) is
        // resolved completely without hardcoding class names.
        foreach (var t in GameDomain.SafeTypes(typeof(UnityEngine.Object).Assembly))
        {
            if (t == null || string.IsNullOrEmpty(t.FullName)) continue;
            if (typeof(UnityEngine.Object).IsAssignableFrom(t))
                unityObjectTypes.Add(t.FullName);
            if (typeof(UnityEngine.MonoBehaviour).IsAssignableFrom(t)
                || typeof(UnityEngine.ScriptableObject).IsAssignableFrom(t))
                pluginAssetTypes.Add(t.FullName);
            if (typeof(UnityEngine.RuntimeInitializeOnLoadMethodAttribute).IsAssignableFrom(t))
                runtimeInitAttrTypes.Add(t.FullName);
        }

        var dllFiles = Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var parsedTypes = new List<(
            string FileName,
            string ClrFullName,
            string Namespace,
            string SimpleName,
            string? BaseClrFullName,
            bool IsAbstract,
            bool IsInterface,
            bool IsNested,
            bool IsGenericDef,
            bool FromPlugin)>();

        foreach (string dllPath in dllFiles)
        {
            string fileName = Path.GetFileName(dllPath);
            bool fromPlugin = pluginSet.Contains(fileName);
            try
            {
                using var fs = File.OpenRead(dllPath);
                using var pe = new PEReader(fs);
                if (!pe.HasMetadata) continue;
                var reader = pe.GetMetadataReader();
                var meta = new MobileAssemblyBootMetadata();
                if (reader.IsAssembly)
                {
                    var asmDef = reader.GetAssemblyDefinition();
                    meta.IdentityName = reader.GetString(asmDef.Name);
                    meta.IdentityVersion = asmDef.Version?.ToString() ?? "";
                    foreach (var attrHandle in asmDef.GetCustomAttributes())
                    {
                        GetCustomAttributeNameAndNamespace(reader, attrHandle, out string? ans, out string? aname);
                        if (ans == "System.Runtime.CompilerServices" && aname == "ReferenceAssemblyAttribute")
                        {
                            meta.IsReferenceAssembly = true;
                            break;
                        }
                    }
                }
                else
                {
                    meta.IdentityName = Path.GetFileNameWithoutExtension(fileName);
                }

                var dllTypes = new List<(string FileName, string ClrFullName, string Namespace, string SimpleName, string? BaseClrFullName, bool IsAbstract, bool IsInterface, bool IsNested, bool IsGenericDef, bool FromPlugin)>();
                foreach (var handle in reader.TypeDefinitions)
                {
                    var td = reader.GetTypeDefinition(handle);
                    string simpleName = reader.GetString(td.Name);
                    if (simpleName == "<Module>") continue;
                    string clrFullName = GetClrFullTypeName(reader, handle);
                    if (string.IsNullOrEmpty(clrFullName)) continue;
                    string? baseClr = td.BaseType.IsNil ? null : ResolveClrBaseTypeName(reader, td.BaseType);
                    bool isAbstract = (td.Attributes & TypeAttributes.Abstract) != 0;
                    bool isInterface = (td.Attributes & TypeAttributes.Interface) != 0;
                    bool isNested = !td.GetDeclaringType().IsNil;
                    bool isGenericDef = HasAnyGenericParameters(reader, handle);
                    string ns = reader.GetString(td.Namespace);
                    dllTypes.Add((fileName, clrFullName, ns, simpleName, baseClr, isAbstract, isInterface, isNested, isGenericDef, fromPlugin));
                }
                // Commit assembly metadata & parsed types only after the entire DLL scanned cleanly
                // so any partial read error leaves the assembly absent and triggers runtime fallback.
                parsedTypes.AddRange(dllTypes);
                response.AssemblyMetadata[fileName] = meta;
            }
            catch
            {
                // Skip non-CLI or unreadable DLLs; runtime falls back dynamically if needed.
            }
        }

        // Fixed-point inheritance closure across all staged assemblies.
        bool changed = true;
        while (changed)
        {
            changed = false;
            for (int i = 0; i < parsedTypes.Count; i++)
            {
                var item = parsedTypes[i];
                if (string.IsNullOrEmpty(item.BaseClrFullName)) continue;
                if (unityObjectTypes.Contains(item.BaseClrFullName) && unityObjectTypes.Add(item.ClrFullName))
                    changed = true;
                if (pluginAssetTypes.Contains(item.BaseClrFullName) && pluginAssetTypes.Add(item.ClrFullName))
                    changed = true;
                if (runtimeInitAttrTypes.Contains(item.BaseClrFullName) && runtimeInitAttrTypes.Add(item.ClrFullName))
                    changed = true;
            }
        }

        // Populate pre-baked plugin script entries.
        for (int i = 0; i < parsedTypes.Count; i++)
        {
            var item = parsedTypes[i];
            if (!item.FromPlugin) continue;
            bool isAsset = pluginAssetTypes.Contains(item.ClrFullName);
            bool isScript = !item.IsAbstract && !item.IsInterface && !item.IsGenericDef
                && unityObjectTypes.Contains(item.ClrFullName);
            if (!isAsset && !isScript) continue;
            if (!response.AssemblyMetadata.TryGetValue(item.FileName, out var meta)) continue;
            long fileId = GameDomain.PluginScriptFileId(item.IsNested ? "" : item.Namespace, item.SimpleName);
            meta.PluginScripts.Add(new MobilePluginScriptMetadata
            {
                FileId = fileId,
                TypeFullName = item.ClrFullName,
                IsScriptClass = isScript,
                IsPluginAsset = isAsset,
                IsNested = item.IsNested,
            });
        }

        // Pass 2: collect all static parameterless non-generic methods carrying
        // [RuntimeInitializeOnLoadMethod] (or any subclass of it).
        bool pass2Clean = true;
        foreach (string dllPath in dllFiles)
        {
            string fileName = Path.GetFileName(dllPath);
            if (response.AssemblyMetadata.TryGetValue(fileName, out var asmMeta) && asmMeta.IsReferenceAssembly)
                continue;
            try
            {
                using var fs = File.OpenRead(dllPath);
                using var pe = new PEReader(fs);
                if (!pe.HasMetadata) continue;
                var reader = pe.GetMetadataReader();
                foreach (var th in reader.TypeDefinitions)
                {
                    var td = reader.GetTypeDefinition(th);
                    if ((td.Attributes & TypeAttributes.Interface) != 0) continue;
                    string rawName = reader.GetString(td.Name);
                    if (rawName == "<Module>") continue;
                    string? baseClr = td.BaseType.IsNil ? null : ResolveClrBaseTypeName(reader, td.BaseType);
                    if (baseClr is "System.Enum" or "System.MulticastDelegate" or "System.Delegate")
                        continue;
                    if (HasAnyGenericParameters(reader, th)) continue;

                    string? cachedTypeFullName = null;
                    foreach (var mh in td.GetMethods())
                    {
                        var md = reader.GetMethodDefinition(mh);
                        var attrs = md.Attributes;
                        if ((attrs & MethodAttributes.Static) == 0) continue;
                        if ((attrs & (MethodAttributes.Abstract | MethodAttributes.SpecialName)) != 0) continue;
                        if (md.GetGenericParameters().Count > 0) continue;
                        var customAttrs = md.GetCustomAttributes();
                        if (customAttrs.Count == 0) continue;

                        bool hasRuntimeInit = false;
                        foreach (var cah in customAttrs)
                        {
                            string? attrFull = GetCustomAttributeClrFullName(reader, cah);
                            if (attrFull != null && runtimeInitAttrTypes.Contains(attrFull))
                            {
                                hasRuntimeInit = true;
                                break;
                            }
                        }
                        if (!hasRuntimeInit) continue;
                        if (!IsParameterlessMethodSignature(reader, md.Signature)) continue;

                        cachedTypeFullName ??= GetClrFullTypeName(reader, th);
                        response.RuntimeInitMethods.Add(new MobileRuntimeInitMethodMetadata
                        {
                            AssemblyFileName = fileName,
                            TypeFullName = cachedTypeFullName,
                            MethodName = reader.GetString(md.Name),
                        });
                    }
                }
            }
            catch
            {
                // Any unreadable non-reference DLL invalidates the pre-baked runtime-init manifest
                // so the runtime falls back cleanly to a full dynamic scan.
                pass2Clean = false;
            }
        }

        if (!pass2Clean)
            response.RuntimeInitMethods.Clear();
        response.HasBootMetadata = pass2Clean;
    }

    static bool HasAnyGenericParameters(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var current = handle;
        while (!current.IsNil)
        {
            var td = reader.GetTypeDefinition(current);
            if (td.GetGenericParameters().Count > 0)
                return true;
            current = td.GetDeclaringType();
        }
        return false;
    }

    static bool IsParameterlessMethodSignature(MetadataReader reader, BlobHandle sigHandle)
    {
        try
        {
            var blob = reader.GetBlobReader(sigHandle);
            if (blob.RemainingBytes < 2) return false;
            byte header = blob.ReadByte();
            // Generic method signature (0x10) prefixes a compressed generic parameter count.
            if ((header & 0x10) != 0)
                _ = blob.ReadCompressedInteger();
            int paramCount = blob.ReadCompressedInteger();
            return paramCount == 0;
        }
        catch
        {
            return false;
        }
    }

    static string GetClrFullTypeName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var td = reader.GetTypeDefinition(handle);
        string name = reader.GetString(td.Name);
        var declaring = td.GetDeclaringType();
        if (!declaring.IsNil)
            return $"{GetClrFullTypeName(reader, declaring)}+{name}";
        string ns = reader.GetString(td.Namespace);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    static string GetClrFullTypeRefName(MetadataReader reader, TypeReferenceHandle handle)
    {
        var tr = reader.GetTypeReference(handle);
        string name = reader.GetString(tr.Name);
        if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
            return $"{GetClrFullTypeRefName(reader, (TypeReferenceHandle)tr.ResolutionScope)}+{name}";
        string ns = reader.GetString(tr.Namespace);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    static string? ResolveClrBaseTypeName(MetadataReader reader, EntityHandle baseType)
    {
        if (baseType.Kind == HandleKind.TypeReference)
            return GetClrFullTypeRefName(reader, (TypeReferenceHandle)baseType);
        if (baseType.Kind == HandleKind.TypeDefinition)
            return GetClrFullTypeName(reader, (TypeDefinitionHandle)baseType);
        if (baseType.Kind == HandleKind.TypeSpecification)
        {
            try
            {
                var ts = reader.GetTypeSpecification((TypeSpecificationHandle)baseType);
                var blob = reader.GetBlobReader(ts.Signature);
                if (blob.RemainingBytes < 3) return null;
                if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                    return null;
                byte kind = blob.ReadByte();
                if (kind != 0x12 && kind != 0x11)
                    return null;
                var genericDef = blob.ReadTypeHandle();
                if (genericDef.Kind == HandleKind.TypeReference || genericDef.Kind == HandleKind.TypeDefinition)
                    return ResolveClrBaseTypeName(reader, genericDef);
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    static string? GetCustomAttributeClrFullName(MetadataReader reader, CustomAttributeHandle handle)
    {
        var ctor = reader.GetCustomAttribute(handle).Constructor;
        if (ctor.Kind == HandleKind.MemberReference)
        {
            var parent = reader.GetMemberReference((MemberReferenceHandle)ctor).Parent;
            return ResolveClrBaseTypeName(reader, parent);
        }
        else if (ctor.Kind == HandleKind.MethodDefinition)
        {
            var decl = reader.GetMethodDefinition((MethodDefinitionHandle)ctor).GetDeclaringType();
            if (!decl.IsNil)
                return GetClrFullTypeName(reader, decl);
        }
        return null;
    }

    static bool ReferencesAssembly(byte[] image, string targetAssemblyName)
    {
        try
        {
            using var pe = new PEReader(new MemoryStream(image, writable: false));
            if (!pe.HasMetadata) return false;
            var reader = pe.GetMetadataReader();
            foreach (var handle in reader.AssemblyReferences)
            {
                var ar = reader.GetAssemblyReference(handle);
                if (string.Equals(reader.GetString(ar.Name), targetAssemblyName, StringComparison.Ordinal))
                    return true;
            }
        }
        catch
        {
            // Ignore malformed PE images.
        }
        return false;
    }

    internal static ImportScriptedAssetsResponse ImportScriptedAssets(ImportScriptedAssetsRequest request)
    {
        var response = new ImportScriptedAssetsResponse();
        if (request?.Assets == null || request.Assets.Count == 0)
            return response;

        string prevCwd = Environment.CurrentDirectory;
        string workDir = !string.IsNullOrEmpty(s_WorkingDirectory) && Directory.Exists(s_WorkingDirectory)
            ? s_WorkingDirectory
            : ProjectInfo.ProjectPath;
        bool changedCwd = !string.IsNullOrEmpty(workDir) && Directory.Exists(workDir);
        if (changedCwd) Environment.CurrentDirectory = workDir;
        try
        {
            var orderedItems = request.Assets
                .OrderBy(a => a.Path.EndsWith(".shadersubgraph", StringComparison.OrdinalIgnoreCase) ? 0
                    : a.Path.EndsWith(".shadergraph", StringComparison.OrdinalIgnoreCase) ? 2 : 1)
                .ToList();
            foreach (var item in orderedItems)
            {
                if (string.IsNullOrEmpty(item.Guid) || string.IsNullOrEmpty(item.File) || !File.Exists(item.File))
                    continue;
                try
                {
                    if (item.Path.EndsWith(".shadergraph", StringComparison.OrdinalIgnoreCase)
                        || item.Path.EndsWith(".shadersubgraph", StringComparison.OrdinalIgnoreCase))
                    {
                        // Shader Graph assets (including legacy metas with DefaultImporter) emit
                        // compiled `.shader` sources into `generated-shaders/` when loaded through
                        // the Editor AssetDatabase; they remain `kind = "shader"` in iOS packing.
                        AssetDatabaseRuntime.LoadFile(item.Guid);
                        continue;
                    }
                    string assetPath = !string.IsNullOrEmpty(item.Path) && File.Exists(item.Path)
                        ? item.Path
                        : item.File;
                    var info = new AssetDatabaseRuntime.AssetInfo
                    {
                        Guid = item.Guid,
                        Path = assetPath,
                        File = item.File,
                        Kind = "scripted",
                        Importer = item.ImporterGuid,
                        ImporterFileId = item.ImporterFileId != 0 ? item.ImporterFileId : 11500000,
                    };
                    var loaded = ScriptedImports.Import(info);
                    if (loaded == null || loaded.Objects.Count == 0)
                        continue;

                    if (EditorYamlWriter.TryWriteScriptedObjects(loaded.Objects, loaded.MainObject, null, out long mainFileId, out string yaml))
                    {
                        response.Assets.Add(new ImportedScriptedAssetResult
                        {
                            Guid = item.Guid,
                            MainFileId = mainFileId,
                            Yaml = yaml,
                        });
                    }
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound iOS: ScriptedImporter for '{item.Path}' ({item.Guid}) skipped: {e.Message}");
                }
            }
        }
        finally
        {
            if (changedCwd) Environment.CurrentDirectory = prevCwd;
        }
        return response;
    }

    /// <summary>
    /// Inspects precompiled managed plugin DLLs via <see cref="MetadataReader"/> (without loading
    /// them) to discover concrete <see cref="MonoBehaviour"/> / <see cref="ScriptableObject"/> /
    /// <see cref="Component"/> subclasses so NativeAOT preserves their constructors and lifecycle
    /// methods for runtime <c>AddComponent&lt;T&gt;()</c> and <c>CreateInstance&lt;T&gt;()</c>.
    /// </summary>
    internal static ScanPluginTypesResponse ScanPluginTypes(ScanPluginTypesRequest request)
    {
        var response = new ScanPluginTypesResponse();
        var entries = new List<(string Assembly, string FullName, string SimpleName, bool Concrete, bool FromPluginDll, string? BaseFull, string? BaseSimple)>();
        var knownBases = new HashSet<string>(StringComparer.Ordinal)
        {
            "UnityEngine.MonoBehaviour",
            "UnityEngine.ScriptableObject",
            "UnityEngine.StateMachineBehaviour",
            "UnityEngine.Component",
            "UnityEngine.EventSystems.UIBehaviour",
            "UnityEngine.UI.Graphic",
            "UnityEngine.UI.MaskableGraphic",
            "UnityEngine.UI.Selectable",
            "TMPro.TMP_Text",
            "MonoBehaviour",
            "ScriptableObject",
            "StateMachineBehaviour",
            "UIBehaviour",
        };

        var pluginPathSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in request.DllPaths)
        {
            if (!string.IsNullOrWhiteSpace(p))
                pluginPathSet.Add(Path.GetFullPath(p));
        }

        // Scan the union of precompiled plugin DLLs and all staged player DLLs for Unity Object
        // inheritance hierarchies (including generic TypeSpecification bases such as
        // `SingletonMonoBehaviour<T>`) so NativeAOT preserves inherited Unity lifecycle methods
        // (`Awake`, `Start`, `Update`, `OnDestroy`, `OnBeforeSerialize`, etc.) and serialized
        // fields declared on abstract or generic base classes in non-root assemblies.
        var hierarchyScanPaths = new List<string>();
        var seenScanPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dllPath in request.DllPaths)
        {
            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
                continue;
            string full = Path.GetFullPath(dllPath);
            if (seenScanPaths.Add(full))
                hierarchyScanPaths.Add(dllPath);
        }
        foreach (string dllPath in request.PreserveScanDllPaths)
        {
            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
                continue;
            string full = Path.GetFullPath(dllPath);
            if (seenScanPaths.Add(full))
                hierarchyScanPaths.Add(dllPath);
        }

        var definedTypesByAsm = new Dictionary<string, (string CanonicalAsm, HashSet<string> Types)>(StringComparer.OrdinalIgnoreCase);
        var allSerializableTypes = new HashSet<(string Assembly, string FullName)>();
        var enumTypes = new HashSet<(string Assembly, string FullName)>();
        var structTypes = new HashSet<(string Assembly, string FullName)>();
        var bfCandidateDlls = new List<string>();
        bool hasSirenixSerialization = false;

        foreach (string dllPath in hierarchyScanPaths)
        {
            bool fromPluginDll = pluginPathSet.Contains(Path.GetFullPath(dllPath));
            try
            {
                using var fs = File.OpenRead(dllPath);
                using var pe = new PEReader(fs);
                if (!pe.HasMetadata) continue;
                var reader = pe.GetMetadataReader();
                string asmName = reader.IsAssembly
                    ? reader.GetString(reader.GetAssemblyDefinition().Name)
                    : Path.GetFileNameWithoutExtension(dllPath);

                if (!definedTypesByAsm.TryGetValue(asmName, out var asmTypes))
                {
                    asmTypes = (asmName, new HashSet<string>(StringComparer.Ordinal));
                    definedTypesByAsm[asmName] = asmTypes;
                }
                if (asmName.Equals("Sirenix.Serialization", StringComparison.OrdinalIgnoreCase))
                    hasSirenixSerialization = true;

                foreach (var handle in reader.TypeDefinitions)
                {
                    var td = reader.GetTypeDefinition(handle);
                    string rawName = reader.GetString(td.Name);
                    if (rawName == "<Module>" || rawName.Contains('<'))
                        continue;
                    string fullName = GetFullTypeName(reader, handle);
                    if (string.IsNullOrEmpty(fullName) || fullName.Contains('<'))
                        continue;
                    asmTypes.Types.Add(fullName);
#pragma warning disable SYSLIB0050 // Detecting [Serializable] metadata for Unity/BinaryFormatter parity.
                    if (!IsSystemOrUnityEngineAssembly(asmName)
                        && (td.Attributes & TypeAttributes.Interface) == 0
                        && (td.Attributes & TypeAttributes.Serializable) != 0
                        && !fullName.Contains('`'))
                    {
                        allSerializableTypes.Add((asmName, fullName));
                    }
#pragma warning restore SYSLIB0050
                    if (td.BaseType.IsNil) continue;
                    string simpleName = rawName;
                    bool isAbstract = (td.Attributes & TypeAttributes.Abstract) != 0
                        || (td.Attributes & TypeAttributes.Interface) != 0;
                    if (ResolveBaseTypeName(reader, td.BaseType, out string? baseFull, out string? baseSimple)
                        && !string.IsNullOrEmpty(baseFull))
                    {
                        if (baseFull == "System.Enum")
                            enumTypes.Add((asmName, fullName));
                        else if (baseFull == "System.ValueType")
                            structTypes.Add((asmName, fullName));
                        entries.Add((asmName, fullName, simpleName, !isAbstract, fromPluginDll, baseFull, baseSimple));
                    }
                }
            }
            catch
            {
                // Skip native or non-CLI DLLs cleanly.
            }
        }

        var matched = new HashSet<(string Assembly, string FullName)>();
        var unityEntries = new List<(string Assembly, string FullName, string SimpleName, bool Concrete, bool FromPluginDll, string? BaseFull, string? BaseSimple)>();
        var unityEntrySeen = new HashSet<(string Assembly, string FullName)>();
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var e in entries)
            {
                bool inherits = (e.BaseFull != null && knownBases.Contains(e.BaseFull))
                    || (e.BaseSimple != null && knownBases.Contains(e.BaseSimple));
                if (!inherits) continue;
                if (knownBases.Add(e.FullName)) changed = true;
                if (unityEntrySeen.Add((e.Assembly, e.FullName)))
                    unityEntries.Add(e);
                if (e.FromPluginDll && e.Concrete && matched.Add((e.Assembly, e.FullName)))
                {
                    response.Types.Add(new ScannedPluginType
                    {
                        Assembly = e.Assembly,
                        FullName = e.FullName,
                    });
                }
            }
        }

        // Preserve any Unity Object base class (including abstract and open generic definitions
        // such as `SingletonMonoBehaviour`1` or `SerializedMonoBehaviour`) that is inherited by at
        // least one Unity subclass across the staged player/plugin assemblies, because preserving
        // only the derived concrete type in ILC XML does not retain un-overridden lifecycle
        // methods (`Awake`, `OnDestroy`, `OnEnable`, etc.) declared on the base class.
        var inheritedBaseFullNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in unityEntries)
        {
            if (!string.IsNullOrEmpty(e.BaseFull)) inheritedBaseFullNames.Add(e.BaseFull);
        }
        foreach (var e in unityEntries)
        {
            if (inheritedBaseFullNames.Contains(e.FullName)
                && matched.Add((e.Assembly, e.FullName)))
            {
                response.Types.Add(new ScannedPluginType
                {
                    Assembly = e.Assembly,
                    FullName = e.FullName,
                });
            }
        }

        // Also scan player/plugin assemblies for Unity linker preservation attributes
        // (`[Preserve]`, `[RuntimeInitializeOnLoadMethod]`, `[assembly: AlwaysLinkAssembly]`,
        // `[assembly: Preserve]`), `[System.Runtime.InteropServices.Guid]`-indexed reflection types,
        // and static ECMA-335 assembly references (for `Assembly.GetReferencedAssemblies()` on
        // NativeAOT).
        var preservePaths = request.PreserveScanDllPaths.Count > 0
            ? request.PreserveScanDllPaths
            : request.DllPaths;
        var rootAsmSet = new HashSet<string>(StringComparer.Ordinal);
        var initAsmSet = new HashSet<string>(StringComparer.Ordinal);
        var serializableMatched = new HashSet<(string, string)>();
        var serializableBaseCandidatesByFullName = new Dictionary<string, List<(string Assembly, string FullName, string? BaseFull)>>(StringComparer.Ordinal);
        var pendingSerializableBases = new Queue<string>();
        var preservedAbstractBases = new HashSet<string>(StringComparer.Ordinal);
        var abstractBaseNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (!e.Concrete && !string.IsNullOrEmpty(e.FullName)
                && !e.FullName.Contains('`')
                && !e.FullName.StartsWith("System.", StringComparison.Ordinal)
                && !e.FullName.StartsWith("UnityEngine.", StringComparison.Ordinal)
                && !e.FullName.StartsWith("UnityEditor.", StringComparison.Ordinal))
            {
                abstractBaseNames.Add(e.FullName);
            }
        }
        var typeBaseByKey = new Dictionary<(string Assembly, string FullName), string>(entries.Count);
        foreach (var e in entries)
        {
            if (!string.IsNullOrEmpty(e.BaseFull))
                typeBaseByKey[(e.Assembly, e.FullName)] = e.BaseFull;
        }
        var playerNonSystemDlls = new List<string>();
        foreach (string dllPath in preservePaths)
        {
            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
                continue;
            try
            {
                using var fs = File.OpenRead(dllPath);
                using var pe = new PEReader(fs);
                if (!pe.HasMetadata) continue;
                var reader = pe.GetMetadataReader();
                string asmName = reader.IsAssembly
                    ? reader.GetString(reader.GetAssemblyDefinition().Name)
                    : Path.GetFileNameWithoutExtension(dllPath);

                if (reader.IsAssembly && !response.AssemblyReferences.ContainsKey(asmName))
                {
                    var refs = new List<string>();
                    var seenRefs = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var refHandle in reader.AssemblyReferences)
                    {
                        string refFull = reader.GetAssemblyReference(refHandle).GetAssemblyName().FullName;
                        if (!string.IsNullOrEmpty(refFull) && seenRefs.Add(refFull))
                            refs.Add(refFull);
                    }
                    response.AssemblyReferences[asmName] = refs;
                }

                bool asmAlwaysLink = false;
                bool asmPreserve = false;
                if (reader.IsAssembly)
                {
                    foreach (var attrHandle in reader.GetAssemblyDefinition().GetCustomAttributes())
                    {
                        string? attrName = GetCustomAttributeSimpleName(reader, attrHandle);
                        if (attrName == "AlwaysLinkAssemblyAttribute")
                            asmAlwaysLink = true;
                        else if (attrName == "PreserveAttribute")
                            asmPreserve = true;
                    }
                }

                int preservedInAsm = 0;
                bool fromPluginDll = pluginPathSet.Contains(Path.GetFullPath(dllPath));
                bool scanSerializableInAsm = !IsSystemOrUnityEngineAssembly(asmName);
                foreach (var handle in reader.TypeDefinitions)
                {
                    var td = reader.GetTypeDefinition(handle);
                    string rawName = reader.GetString(td.Name);
                    if (rawName == "<Module>" || rawName.Contains('<'))
                        continue;
                    string fullName = GetFullTypeName(reader, handle);
                    if (string.IsNullOrEmpty(fullName) || fullName.Contains('<'))
                        continue;

                    bool isInterface = (td.Attributes & TypeAttributes.Interface) != 0;
                    bool isConcreteType = (td.Attributes & (TypeAttributes.Abstract | TypeAttributes.Interface)) == 0;
                    bool preserveType = HasUnityPreserveAttribute(reader, td.GetCustomAttributes(), out bool hasInit);
                    bool hasExplicitPreserve = preserveType;
                    if (!preserveType && isConcreteType && HasInteropGuidAttribute(reader, td.GetCustomAttributes()))
                        preserveType = true;
                    if (!preserveType || !hasInit)
                    {
                        foreach (var m in td.GetMethods())
                        {
                            if (HasUnityPreserveAttribute(reader, reader.GetMethodDefinition(m).GetCustomAttributes(), out bool mInit))
                                preserveType = true;
                            if (mInit) hasInit = true;
                            if (preserveType && hasInit) break;
                        }
                    }
                    if (!preserveType)
                    {
                        foreach (var f in td.GetFields())
                        {
                            if (HasUnityPreserveAttribute(reader, reader.GetFieldDefinition(f).GetCustomAttributes(), out _))
                            {
                                preserveType = true;
                                break;
                            }
                        }
                    }
                    if (!preserveType)
                    {
                        foreach (var p in td.GetProperties())
                        {
                            if (HasUnityPreserveAttribute(reader, reader.GetPropertyDefinition(p).GetCustomAttributes(), out _))
                            {
                                preserveType = true;
                                break;
                            }
                        }
                    }
                    if (!preserveType)
                    {
                        foreach (var ev in td.GetEvents())
                        {
                            if (HasUnityPreserveAttribute(reader, reader.GetEventDefinition(ev).GetCustomAttributes(), out _))
                            {
                                preserveType = true;
                                break;
                            }
                        }
                    }

                    if (hasInit && initAsmSet.Add(asmName))
                        response.InitializerAssemblies.Add(asmName);

                    typeBaseByKey.TryGetValue((asmName, fullName), out string? directBase);

                    if (hasExplicitPreserve && isConcreteType
                        && directBase != null
                        && abstractBaseNames.Contains(directBase))
                    {
                        preservedAbstractBases.Add(directBase);
                    }

                    if (preserveType)
                    {
                        preservedInAsm++;
                        if (matched.Add((asmName, fullName)))
                        {
                            response.Types.Add(new ScannedPluginType
                            {
                                Assembly = asmName,
                                FullName = fullName,
                            });
                        }
                    }
#pragma warning disable SYSLIB0050 // Detecting [Serializable] metadata for Unity/BinaryFormatter parity.
                    if (scanSerializableInAsm
                        && !isInterface
                        && !IsExcludedSerializableBase(directBase))
                    {
                        // Unity's serializer walks every ancestor class of a [Serializable] type
                        // (including non-[Serializable], abstract, and generic base classes such as
                        // `ObiNativeList<T>` or `SerializableDictionary<K,V>` in helper asmdefs or
                        // plugin DLLs), so index all candidate base classes and preserve only the
                        // ancestor chains actually inherited by compiled player [Serializable] types.
                        if (!serializableBaseCandidatesByFullName.TryGetValue(fullName, out var baseCandidates))
                        {
                            baseCandidates = new List<(string Assembly, string FullName, string? BaseFull)>();
                            serializableBaseCandidatesByFullName[fullName] = baseCandidates;
                        }
                        baseCandidates.Add((asmName, fullName, directBase));

                        if (!fromPluginDll
                            && (td.Attributes & TypeAttributes.Serializable) != 0
                            && !string.IsNullOrEmpty(directBase))
                        {
                            pendingSerializableBases.Enqueue(directBase);
                        }
                    }
#pragma warning restore SYSLIB0050
                }

                if ((asmPreserve || (asmAlwaysLink && preservedInAsm == 0)) && rootAsmSet.Add(asmName))
                    response.RootAssemblies.Add(asmName);

                if (!fromPluginDll && !IsSystemOrUnityEngineAssembly(asmName))
                {
                    playerNonSystemDlls.Add(dllPath);
                    if (ReferencesBinaryFormatter(reader))
                        bfCandidateDlls.Add(dllPath);
                }

                // Scan IL user string literals (`#US` heap) for assembly-qualified type names
                // (`"Namespace.Type, TargetAssembly"`) that match an actual TypeDefinition in a
                // staged player/plugin assembly (e.g. SDK module discovery via `Type.GetType(...)`),
                // so NativeAOT retains reflection metadata for static-only or dynamically probed types.
                int usHeapSize = reader.GetHeapSize(HeapIndex.UserString);
                if (usHeapSize > 1)
                {
                    for (var usHandle = MetadataTokens.UserStringHandle(1);
                         !usHandle.IsNil;
                         usHandle = reader.GetNextHandle(usHandle))
                    {
                        string literal = reader.GetUserString(usHandle);
                        if (TryMatchAssemblyQualifiedTypeLiteral(literal, definedTypesByAsm, out string targetAsm, out string targetType)
                            && matched.Add((targetAsm, targetType)))
                        {
                            response.Types.Add(new ScannedPluginType
                            {
                                Assembly = targetAsm,
                                FullName = targetType,
                            });
                        }
                    }
                }
            }
            catch
            {
                // Skip native or non-CLI DLLs cleanly.
            }
        }

        // Preserve ancestor base classes (including non-[Serializable], abstract, and generic
        // bases in helper asmdefs or precompiled plugin DLLs) inherited by compiled player
        // [Serializable] types so inherited serialized fields retain metadata under NativeAOT,
        // without rooting unrelated third-party SDK plugin types.
        var visitedSerializableBases = new HashSet<string>(StringComparer.Ordinal);
        while (pendingSerializableBases.Count > 0)
        {
            string baseName = pendingSerializableBases.Dequeue();
            if (!visitedSerializableBases.Add(baseName))
                continue;
            if (serializableBaseCandidatesByFullName.TryGetValue(baseName, out var baseCandidates))
            {
                foreach (var baseInfo in baseCandidates)
                {
                    if (!matched.Contains((baseInfo.Assembly, baseInfo.FullName))
                        && serializableMatched.Add((baseInfo.Assembly, baseInfo.FullName)))
                    {
                        response.SerializableTypes.Add(new ScannedPluginType
                        {
                            Assembly = baseInfo.Assembly,
                            FullName = baseInfo.FullName,
                        });
                    }
                    if (!string.IsNullOrEmpty(baseInfo.BaseFull)
                        && !IsExcludedSerializableBase(baseInfo.BaseFull))
                    {
                        pendingSerializableBases.Enqueue(baseInfo.BaseFull);
                    }
                }
            }
        }

        // Preserve fields of Unity Job structs (`IJob`, `IJobParallelFor`, `IJobFor`,
        // `IJobParallelForTransform`, and any `[JobProducerType]` interface), `[NativeContainer]`
        // structs (e.g. `NativeQueue<T>.ParallelWriter`), structs with Job/NativeContainer field
        // attributes (`[NativeSetThreadIndex]`, `[DeallocateOnJobCompletion]`, etc.), and all
        // transitively embedded plain value-type structs across staged assemblies (including
        // `Unity.Collections`, `Unity.Mathematics`, and `Unity.Jobs`). Under NativeAOT, both
        // `JobLayout.Scan` (thread-index patching, min/max range restriction, deferred buffers,
        // deallocation on completion) and `UnsafeUtility.ComputeSizeOfNoDynamicCode` require
        // complete instance-field reflection metadata on these structs.
        CollectJobAndNativeContainerStructs(
            preservePaths,
            definedTypesByAsm,
            structTypes,
            matched,
            serializableMatched,
            response.SerializableTypes);

        // When any compiled player assembly references BinaryFormatter, extract closed
        // `System.Collections.Generic.List<T>` roots where `T` is a `[Serializable]`
        // non-UnityEngine.Object type (TypeSpecs from assemblies referencing BinaryFormatter,
        // plus [Serializable] field signatures across all compiled player assemblies so
        // asmdef-split model assemblies are covered too).
        if (bfCandidateDlls.Count > 0)
        {
            var unityObjKeySet = new HashSet<(string, string)>();
            foreach (var ue in unityEntries)
                unityObjKeySet.Add((ue.Assembly, ue.FullName));
            var bfRdSet = new HashSet<string>(StringComparer.Ordinal);
            var bfCandidateSet = new HashSet<string>(bfCandidateDlls, StringComparer.Ordinal);
            foreach (string playerDllPath in playerNonSystemDlls)
            {
                try
                {
                    using var fs = File.OpenRead(playerDllPath);
                    using var pe = new PEReader(fs);
                    if (!pe.HasMetadata) continue;
                    var reader = pe.GetMetadataReader();
                    string asmName = reader.IsAssembly
                        ? reader.GetString(reader.GetAssemblyDefinition().Name)
                        : Path.GetFileNameWithoutExtension(playerDllPath);
                    bool scanTypeSpecs = bfCandidateSet.Contains(playerDllPath);
                    CollectBinaryFormatterListRdTypes(reader, asmName, scanTypeSpecs, allSerializableTypes, unityObjKeySet, bfRdSet, response.BinaryFormatterRdTypes);
                }
                catch
                {
                    // Skip unreadable DLLs cleanly.
                }
            }
        }

        // When `Sirenix.Serialization` (Odin Serializer) is staged in the project, scan compiled
        // player assemblies for closed generic collections and Odin-serialized enum/struct types so
        // NativeAOT generates metadata & code for `DictionaryFormatter<K,V>`, `EnumSerializer<E>`,
        // `ListFormatter<T>`, etc. that Odin instantiates via `MakeGenericType` at runtime.
        if (hasSirenixSerialization
            && definedTypesByAsm.TryGetValue("Sirenix.Serialization", out var sirenixAsmInfo))
        {
            var odinBaseSet = new HashSet<string>(StringComparer.Ordinal)
            {
                "Sirenix.OdinInspector.SerializedMonoBehaviour",
                "Sirenix.OdinInspector.SerializedScriptableObject",
                "Sirenix.OdinInspector.SerializedBehaviour",
                "Sirenix.OdinInspector.SerializedComponent",
            };
            bool odinChanged = true;
            while (odinChanged)
            {
                odinChanged = false;
                foreach (var e in entries)
                {
                    if (e.BaseFull != null && odinBaseSet.Contains(e.BaseFull) && odinBaseSet.Add(e.FullName))
                        odinChanged = true;
                }
            }

            // First pass: collect field & generic-base templates for user-defined generic types
            // across all staged non-System/non-Unity assemblies so closed instantiations (e.g.
            // `SerializableDictionary<MyEnum, MyRef>` with field `List<TKey> keysList`) expand
            // their parameterized collection fields for Odin NativeAOT rooting.
            var genericTemplates = new Dictionary<(string Assembly, string FullName), List<OdinTypeExpr>>();
            foreach (string dllPath in preservePaths)
            {
                if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
                    continue;
                try
                {
                    using var fs = File.OpenRead(dllPath);
                    using var pe = new PEReader(fs);
                    if (!pe.HasMetadata) continue;
                    var reader = pe.GetMetadataReader();
                    string asmName = reader.IsAssembly
                        ? reader.GetString(reader.GetAssemblyDefinition().Name)
                        : Path.GetFileNameWithoutExtension(dllPath);
                    if (IsSystemOrUnityEngineAssembly(asmName)
                        || asmName.StartsWith("Sirenix.", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    CollectOdinGenericTypeTemplates(
                        reader,
                        asmName,
                        definedTypesByAsm,
                        enumTypes,
                        structTypes,
                        genericTemplates);
                }
                catch
                {
                    // Skip unreadable DLLs cleanly.
                }
            }

            var odinRdSet = new HashSet<string>(StringComparer.Ordinal);
            var expandedGenericInsts = new HashSet<string>(StringComparer.Ordinal);
            foreach (string playerDllPath in playerNonSystemDlls)
            {
                try
                {
                    using var fs = File.OpenRead(playerDllPath);
                    using var pe = new PEReader(fs);
                    if (!pe.HasMetadata) continue;
                    var reader = pe.GetMetadataReader();
                    string asmName = reader.IsAssembly
                        ? reader.GetString(reader.GetAssemblyDefinition().Name)
                        : Path.GetFileNameWithoutExtension(playerDllPath);
                    if (asmName.StartsWith("Sirenix.", StringComparison.OrdinalIgnoreCase))
                        continue;
                    CollectOdinSerializerRdTypes(
                        reader,
                        asmName,
                        sirenixAsmInfo.Types,
                        definedTypesByAsm,
                        enumTypes,
                        structTypes,
                        odinBaseSet,
                        genericTemplates,
                        expandedGenericInsts,
                        odinRdSet,
                        response.OdinSerializerRdTypes);
                }
                catch
                {
                    // Skip unreadable DLLs cleanly.
                }
            }
        }

        // Expand Unity link.xml wildcard type patterns (`Namespace.*`, `Prefix*`) against the
        // assembly's defined types because .NET NativeAOT `TrimmerRootDescriptor` only treats bare
        // `*` as a wildcard and ignores partial glob patterns (e.g. `Facebook.Unity.IOS.*`).
        if (request.LinkXmlWildcards is { Count: > 0 })
        {
            foreach (var kv in request.LinkXmlWildcards)
            {
                if (!definedTypesByAsm.TryGetValue(kv.Key, out var asmInfo) || kv.Value is not { Count: > 0 })
                    continue;
                var patMap = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (string rawPat in kv.Value)
                {
                    if (string.IsNullOrEmpty(rawPat) || rawPat == "*")
                        continue;
                    string normPat = rawPat.Replace('/', '+');
                    var hits = new List<string>();
                    foreach (string ty in asmInfo.Types)
                    {
                        if (string.IsNullOrEmpty(ty) || ty.Contains('<'))
                            continue;
                        string normTy = ty.Replace('/', '+');
                        if (MatchesSimpleWildcard(normTy, normPat))
                            hits.Add(normTy);
                    }
                    hits.Sort(StringComparer.Ordinal);
                    patMap[rawPat] = hits;
                }
                if (patMap.Count > 0)
                    response.ExpandedLinkXmlTypes[kv.Key] = patMap;
            }
        }

        // Preserve sibling concrete subclasses of non-system, non-Unity, non-generic abstract base
        // classes where at least one concrete subclass is explicitly marked `[Preserve]` (e.g.
        // reflection-discovered AOT registration or serializer converter hierarchies).
        if (preservedAbstractBases.Count > 0)
        {
            foreach (var e in entries)
            {
                if (e.Concrete && !string.IsNullOrEmpty(e.BaseFull)
                    && preservedAbstractBases.Contains(e.BaseFull)
                    && matched.Add((e.Assembly, e.FullName)))
                {
                    response.Types.Add(new ScannedPluginType
                    {
                        Assembly = e.Assembly,
                        FullName = e.FullName,
                    });
                }
            }
        }

        // Preserve closed-generic ECS systems (e.g. `RemoveOneFrame<T>`), closed generic filters
        // (`EcsFilter<T1, ...>`, `EcsFilter<...>.Exclude<...>`), and `IEcsAutoReset<T>` component
        // structs whenever a reflection-injected ECS framework (`Leopotam.Ecs`) is staged in
        // either compiled player assemblies or precompiled plugin DLLs. Under NativeAOT
        // `TrimMode=full`, `<TrimmerRootAssembly>` alone strips non-public field accessors and
        // reflection constructors on closed generic instantiations over value types; emitting
        // `[DynamicDependency(DynamicallyAccessedMemberTypes.All, ...)]` keeps both
        // `GetFields`/`SetValue` and `Activator.CreateInstance` intact.
        CollectEcsDynamicDependencies(
            preservePaths,
            definedTypesByAsm,
            enumTypes,
            structTypes,
            matched,
            response.Types,
            response.DynamicDependencyTypes);

        // Preserve non-generic runtime model classes within the same compiled player assembly
        // when exposed via instance fields, public instance properties, or same-assembly base
        // classes of a rooted Unity `MonoBehaviour`/`ScriptableObject`, `[Preserve]`, or
        // `[Serializable]` type (e.g. a spline component exposing a runtime polyline data class).
        // Skips `Assembly-CSharp*` (already full-rooted as `<TrimmerRootAssembly>`), `Unity.*`
        // packages, and precompiled plugin DLLs so trim size stays tightly bounded.
        CollectSameAssemblyReachableFieldAndPropertyTypes(
            playerNonSystemDlls,
            definedTypesByAsm,
            enumTypes,
            structTypes,
            unityEntries,
            matched,
            serializableMatched,
            response.Types);

        return response;
    }

    static bool TryFormatClosedClrType(
        OdinTypeExpr? expr,
        out string definingAsm,
        out string clrTypeName)
    {
        definingAsm = "";
        clrTypeName = "";
        if (expr == null)
            return false;
        if (expr.Concrete != null)
        {
            if (string.IsNullOrEmpty(expr.Concrete.Assembly) || string.IsNullOrEmpty(expr.Concrete.FullName))
                return false;
            definingAsm = expr.Concrete.Assembly;
            clrTypeName = expr.Concrete.FullName.Replace('/', '+');
            return true;
        }
        if (expr.ArrayElement != null)
        {
            if (!TryFormatClosedClrType(expr.ArrayElement, out definingAsm, out string elemName))
                return false;
            clrTypeName = elemName + "[]";
            return true;
        }
        if (expr.GenericDef?.Concrete != null && expr.GenericArgs is { Length: > 0 })
        {
            string defAsm = expr.GenericDef.Concrete.Assembly;
            string defName = expr.GenericDef.Concrete.FullName.Replace('/', '+');
            if (string.IsNullOrEmpty(defAsm) || string.IsNullOrEmpty(defName))
                return false;
            var formattedArgs = new string[expr.GenericArgs.Length];
            for (int i = 0; i < expr.GenericArgs.Length; i++)
            {
                if (!TryFormatClosedClrType(expr.GenericArgs[i], out string argAsm, out string argName))
                    return false;
                formattedArgs[i] = $"{argName}, {argAsm}";
            }
            definingAsm = defAsm;
            clrTypeName = $"{defName}[[{string.Join("],[", formattedArgs)}]]";
            return true;
        }
        return false;
    }

    static OdinTypeExpr? SubstituteGenericParams(OdinTypeExpr? expr, OdinTypeExpr?[] typeArgs)
    {
        if (expr == null)
            return null;
        if (expr.GenericParamIndex >= 0)
            return expr.GenericParamIndex < typeArgs.Length ? typeArgs[expr.GenericParamIndex] : null;
        if (expr.Concrete != null)
            return expr;
        if (expr.ArrayElement != null)
        {
            var elem = SubstituteGenericParams(expr.ArrayElement, typeArgs);
            return elem == null ? null : new OdinTypeExpr { ArrayElement = elem };
        }
        if (expr.GenericDef != null && expr.GenericArgs is { Length: > 0 })
        {
            var args = new OdinTypeExpr?[expr.GenericArgs.Length];
            for (int i = 0; i < args.Length; i++)
            {
                args[i] = SubstituteGenericParams(expr.GenericArgs[i], typeArgs);
                if (args[i] == null)
                    return null;
            }
            return new OdinTypeExpr { GenericDef = expr.GenericDef, GenericArgs = args };
        }
        return null;
    }

    static void CollectEcsDynamicDependencies(
        List<string> candidateDllPaths,
        Dictionary<string, (string CanonicalAsm, HashSet<string> Types)> definedTypesByAsm,
        HashSet<(string Assembly, string FullName)> enumTypes,
        HashSet<(string Assembly, string FullName)> structTypes,
        HashSet<(string Assembly, string FullName)> matched,
        List<ScannedPluginType> preservedTypes,
        List<ScannedPluginType> dynamicDeps)
    {
        string? ecsCanonicalAsm = null;
        HashSet<string>? ecsDefinedTypes = null;
        foreach (var kv in definedTypesByAsm)
        {
            if (kv.Value.Types.Contains("Leopotam.Ecs.IEcsSystem")
                && kv.Value.Types.Contains("Leopotam.Ecs.EcsFilter"))
            {
                ecsCanonicalAsm = kv.Value.CanonicalAsm;
                ecsDefinedTypes = kv.Value.Types;
                break;
            }
        }
        if (ecsCanonicalAsm == null || ecsDefinedTypes == null)
            return;

        // Deduplicate non-system/non-Unity candidate DLLs (including precompiled plugin DLLs such
        // as `Leopotam.Ecs.dll` or plugin base system libraries).
        var scanDlls = new List<string>(candidateDllPaths.Count);
        var seenDlls = new HashSet<string>(StringComparer.Ordinal);
        foreach (string dllPath in candidateDllPaths)
        {
            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
                continue;
            string fullPath = Path.GetFullPath(dllPath);
            if (!seenDlls.Add(fullPath))
                continue;
            string stem = Path.GetFileNameWithoutExtension(fullPath);
            if (IsSystemOrUnityEngineAssembly(stem))
                continue;
            scanDlls.Add(fullPath);
        }

        // First pass: discover all interfaces/classes implementing `Leopotam.Ecs.IEcsSystem`,
        // all `IEcsAutoReset<T>` component structs, and `EcsFilter` field templates across all
        // staged non-system assemblies.
        var typeEntries = new List<(string Asm, string FullName, bool IsInterface, bool IsGeneric, string? BaseFull, List<string> Interfaces, List<OdinTypeExpr> FilterFieldExprs)>();
        var ecsInterfaces = new HashSet<string>(StringComparer.Ordinal) { "Leopotam.Ecs.IEcsSystem" };

        static string? ResolveEntityFullName(MetadataReader r, EntityHandle handle)
        {
            if (handle.IsNil) return null;
            if (handle.Kind == HandleKind.TypeDefinition)
                return GetFullTypeName(r, (TypeDefinitionHandle)handle);
            if (handle.Kind == HandleKind.TypeReference)
                return GetFullTypeRefName(r, (TypeReferenceHandle)handle);
            return null;
        }

        foreach (string dllPath in scanDlls)
        {
            try
            {
                using var fs = File.OpenRead(dllPath);
                using var pe = new PEReader(fs);
                if (!pe.HasMetadata) continue;
                var reader = pe.GetMetadataReader();
                string asmName = reader.IsAssembly
                    ? reader.GetString(reader.GetAssemblyDefinition().Name)
                    : Path.GetFileNameWithoutExtension(dllPath);
                var provider = new OdinSignatureTypeProvider(asmName, definedTypesByAsm, enumTypes, structTypes);

                foreach (var tdHandle in reader.TypeDefinitions)
                {
                    var td = reader.GetTypeDefinition(tdHandle);
                    string fullName = GetFullTypeName(reader, tdHandle);
                    if (string.IsNullOrEmpty(fullName) || fullName.Contains('<'))
                        continue;

                    bool isInterface = (td.Attributes & TypeAttributes.Interface) != 0;
                    bool isGeneric = td.GetGenericParameters().Count > 0;
                    string? baseFull = ResolveEntityFullName(reader, td.BaseType);
                    if (baseFull == null && !td.BaseType.IsNil && td.BaseType.Kind == HandleKind.TypeSpecification)
                    {
                        try
                        {
                            var baseExpr = reader.GetTypeSpecification((TypeSpecificationHandle)td.BaseType)
                                .DecodeSignature(provider, null);
                            baseFull = baseExpr?.GenericDef?.Concrete?.FullName;
                        }
                        catch { }
                    }
                    var ifaces = new List<string>();
                    bool isAutoReset = false;
                    foreach (var implHandle in td.GetInterfaceImplementations())
                    {
                        var impl = reader.GetInterfaceImplementation(implHandle);
                        if (impl.Interface.Kind == HandleKind.TypeSpecification)
                        {
                            try
                            {
                                var specExpr = reader.GetTypeSpecification((TypeSpecificationHandle)impl.Interface)
                                    .DecodeSignature(provider, null);
                                string? defFull = specExpr?.GenericDef?.Concrete?.FullName;
                                if (!string.IsNullOrEmpty(defFull))
                                {
                                    ifaces.Add(defFull);
                                    if (defFull == "Leopotam.Ecs.IEcsAutoReset`1")
                                        isAutoReset = true;
                                }
                            }
                            catch { }
                        }
                        else
                        {
                            string? ifaceFull = ResolveEntityFullName(reader, impl.Interface);
                            if (!string.IsNullOrEmpty(ifaceFull))
                                ifaces.Add(ifaceFull);
                        }
                    }

                    if (isAutoReset && !isGeneric && matched.Add((asmName, fullName)))
                    {
                        preservedTypes.Add(new ScannedPluginType { Assembly = asmName, FullName = fullName });
                    }

                    var filterFields = new List<OdinTypeExpr>();
                    if (!isInterface)
                    {
                        foreach (var fHandle in td.GetFields())
                        {
                            try
                            {
                                var fd = reader.GetFieldDefinition(fHandle);
                                if ((fd.Attributes & FieldAttributes.Static) != 0)
                                    continue;
                                var fExpr = fd.DecodeSignature(provider, null);
                                string? fDef = fExpr?.GenericDef?.Concrete?.FullName;
                                if (!string.IsNullOrEmpty(fDef) && fDef.StartsWith("Leopotam.Ecs.EcsFilter", StringComparison.Ordinal))
                                    filterFields.Add(fExpr!);
                            }
                            catch { }
                        }
                    }

                    typeEntries.Add((asmName, fullName, isInterface, isGeneric, baseFull, ifaces, filterFields));
                }
            }
            catch
            {
                // Skip unreadable DLLs cleanly.
            }
        }

        bool ifaceChanged = true;
        while (ifaceChanged)
        {
            ifaceChanged = false;
            foreach (var e in typeEntries)
            {
                if (!e.IsInterface) continue;
                foreach (string iface in e.Interfaces)
                {
                    if (ecsInterfaces.Contains(iface) && ecsInterfaces.Add(e.FullName))
                    {
                        ifaceChanged = true;
                        break;
                    }
                }
            }
        }

        var ecsSystemFullNames = new HashSet<string>(StringComparer.Ordinal);
        var ecsSystemKeys = new HashSet<(string Asm, string FullName)>();
        var genericSystemFilterTemplates = new Dictionary<(string Asm, string FullName), List<OdinTypeExpr>>();

        bool sysChanged = true;
        while (sysChanged)
        {
            sysChanged = false;
            foreach (var e in typeEntries)
            {
                if (e.IsInterface) continue;
                bool implements = false;
                if (!string.IsNullOrEmpty(e.BaseFull) && ecsSystemFullNames.Contains(e.BaseFull))
                    implements = true;
                else
                {
                    foreach (string iface in e.Interfaces)
                    {
                        if (ecsInterfaces.Contains(iface))
                        {
                            implements = true;
                            break;
                        }
                    }
                }
                if (implements && ecsSystemKeys.Add((e.Asm, e.FullName)))
                {
                    ecsSystemFullNames.Add(e.FullName);
                    sysChanged = true;
                    if (e.IsGeneric && e.FilterFieldExprs.Count > 0)
                        genericSystemFilterTemplates[(e.Asm, e.FullName)] = e.FilterFieldExprs;
                    if (!e.IsGeneric && matched.Add((e.Asm, e.FullName)))
                        preservedTypes.Add(new ScannedPluginType { Assembly = e.Asm, FullName = e.FullName });
                }
            }
        }

        var emittedDyn = new HashSet<(string Asm, string TypeName)>();
        void EmitDynamic(string asm, string clrTypeName)
        {
            if (!string.IsNullOrEmpty(asm) && !string.IsNullOrEmpty(clrTypeName) && emittedDyn.Add((asm, clrTypeName)))
            {
                dynamicDeps.Add(new ScannedPluginType { Assembly = asm, FullName = clrTypeName });
            }
        }

        // Emit closed EcsFilter<...> fields directly declared on concrete non-generic IEcsSystem
        // types (a field whose only accessed methods live on non-generic `EcsFilter`, such as
        // `IsEmpty()` or `GetEntitiesCount()`, never produces a `TypeSpecification` row).
        foreach (var e in typeEntries)
        {
            if (e.IsGeneric || e.FilterFieldExprs.Count == 0 || !ecsSystemKeys.Contains((e.Asm, e.FullName)))
                continue;
            foreach (var fExpr in e.FilterFieldExprs)
            {
                if (TryFormatClosedClrType(fExpr, out string fAsm, out string fClr))
                    EmitDynamic(fAsm, fClr);
            }
        }

        // Second pass: scan closed generic `TypeSpecification`s (all `EcsFilter<...>`,
        // `EcsFilter<...>.Exclude<...>`, `RemoveOneFrame<T>`, and closed generic `IEcsSystem`s)
        // and `MethodSpecification`s (`EcsSystems.OneFrame<T>()`).
        foreach (string dllPath in scanDlls)
        {
            try
            {
                using var fs = File.OpenRead(dllPath);
                using var pe = new PEReader(fs);
                if (!pe.HasMetadata) continue;
                var reader = pe.GetMetadataReader();
                string asmName = reader.IsAssembly
                    ? reader.GetString(reader.GetAssemblyDefinition().Name)
                    : Path.GetFileNameWithoutExtension(dllPath);
                var provider = new OdinSignatureTypeProvider(asmName, definedTypesByAsm, enumTypes, structTypes);

                for (int row = 1, count = reader.GetTableRowCount(TableIndex.TypeSpec); row <= count; row++)
                {
                    try
                    {
                        var ts = reader.GetTypeSpecification(MetadataTokens.TypeSpecificationHandle(row));
                        var expr = ts.DecodeSignature(provider, null);
                        if (expr?.GenericDef?.Concrete is not { } gdef || expr.GenericArgs is not { Length: > 0 })
                            continue;
                        if (!TryFormatClosedClrType(expr, out string defAsm, out string closedClr))
                            continue;

                        bool isEcsFilterOrOneFrame = defAsm.Equals(ecsCanonicalAsm, StringComparison.OrdinalIgnoreCase)
                            && (gdef.FullName.StartsWith("Leopotam.Ecs.EcsFilter", StringComparison.Ordinal)
                                || gdef.FullName == "Leopotam.Ecs.RemoveOneFrame`1");
                        if (isEcsFilterOrOneFrame)
                        {
                            EmitDynamic(defAsm, closedClr);
                        }
                        else if (ecsSystemKeys.Contains((defAsm, gdef.FullName)))
                        {
                            EmitDynamic(defAsm, closedClr);
                            if (genericSystemFilterTemplates.TryGetValue((defAsm, gdef.FullName), out var filterTemplates))
                            {
                                foreach (var tmpl in filterTemplates)
                                {
                                    var closedFilter = SubstituteGenericParams(tmpl, expr.GenericArgs);
                                    if (TryFormatClosedClrType(closedFilter, out string fAsm, out string fClr))
                                        EmitDynamic(fAsm, fClr);
                                }
                            }
                        }
                    }
                    catch { }
                }

                for (int row = 1, count = reader.GetTableRowCount(TableIndex.MethodSpec); row <= count; row++)
                {
                    try
                    {
                        var ms = reader.GetMethodSpecification(MetadataTokens.MethodSpecificationHandle(row));
                        string? methodName = null;
                        string? parentType = null;
                        if (ms.Method.Kind == HandleKind.MemberReference)
                        {
                            var mr = reader.GetMemberReference((MemberReferenceHandle)ms.Method);
                            methodName = reader.GetString(mr.Name);
                            parentType = ResolveEntityFullName(reader, mr.Parent);
                        }
                        else if (ms.Method.Kind == HandleKind.MethodDefinition)
                        {
                            var md = reader.GetMethodDefinition((MethodDefinitionHandle)ms.Method);
                            methodName = reader.GetString(md.Name);
                            parentType = GetFullTypeName(reader, md.GetDeclaringType());
                        }
                        if (methodName != "OneFrame" || parentType != "Leopotam.Ecs.EcsSystems")
                            continue;

                        var typeArgs = ms.DecodeSignature(provider, null);
                        if (typeArgs.Length == 1 && TryFormatClosedClrType(typeArgs[0], out string argAsm, out string argClr))
                        {
                            string argSpec = $"{argClr}, {argAsm}";
                            if (ecsDefinedTypes.Contains("Leopotam.Ecs.RemoveOneFrame`1"))
                                EmitDynamic(ecsCanonicalAsm, $"Leopotam.Ecs.RemoveOneFrame`1[[{argSpec}]]");
                            if (ecsDefinedTypes.Contains("Leopotam.Ecs.EcsFilter`1"))
                                EmitDynamic(ecsCanonicalAsm, $"Leopotam.Ecs.EcsFilter`1[[{argSpec}]]");
                        }
                    }
                    catch { }
                }
            }
            catch
            {
                // Skip unreadable DLLs cleanly.
            }
        }
    }

    static void CollectSameAssemblyReachableFieldAndPropertyTypes(
        List<string> playerNonSystemDlls,
        Dictionary<string, (string CanonicalAsm, HashSet<string> Types)> definedTypesByAsm,
        HashSet<(string Assembly, string FullName)> enumTypes,
        HashSet<(string Assembly, string FullName)> structTypes,
        List<(string Assembly, string FullName, string SimpleName, bool Concrete, bool FromPluginDll, string? BaseFull, string? BaseSimple)> unityEntries,
        HashSet<(string Assembly, string FullName)> matched,
        HashSet<(string Assembly, string FullName)> serializableMatched,
        List<ScannedPluginType> preservedTypes)
    {
        var unityByAsm = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var ue in unityEntries)
        {
            if (!unityByAsm.TryGetValue(ue.Assembly, out var set))
            {
                set = new HashSet<string>(StringComparer.Ordinal);
                unityByAsm[ue.Assembly] = set;
            }
            set.Add(ue.FullName);
        }

        static void CollectExprConcreteTypes(OdinTypeExpr? expr, List<OdinDecodedType> results, int depth = 0)
        {
            if (expr == null || depth > 8) return;
            if (expr.Concrete != null)
            {
                results.Add(expr.Concrete);
                return;
            }
            if (expr.ArrayElement != null)
            {
                CollectExprConcreteTypes(expr.ArrayElement, results, depth + 1);
                return;
            }
            if (expr.GenericArgs != null)
            {
                foreach (var arg in expr.GenericArgs)
                    CollectExprConcreteTypes(arg, results, depth + 1);
            }
        }

        foreach (string dllPath in playerNonSystemDlls)
        {
            try
            {
                using var fs = File.OpenRead(dllPath);
                using var pe = new PEReader(fs);
                if (!pe.HasMetadata) continue;
                var reader = pe.GetMetadataReader();
                string asmName = reader.IsAssembly
                    ? reader.GetString(reader.GetAssemblyDefinition().Name)
                    : Path.GetFileNameWithoutExtension(dllPath);
                if (IsSystemOrUnityEngineAssembly(asmName)
                    || asmName.StartsWith("Unity.", StringComparison.OrdinalIgnoreCase)
                    || asmName.Equals("Assembly-CSharp", StringComparison.OrdinalIgnoreCase)
                    || asmName.Equals("Assembly-CSharp-firstpass", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var eligibleDefs = new Dictionary<string, TypeDefinitionHandle>(StringComparer.Ordinal);
                var queue = new Queue<string>();
                var visited = new HashSet<string>(StringComparer.Ordinal);
                unityByAsm.TryGetValue(asmName, out var asmUnityTypes);

                foreach (var tdHandle in reader.TypeDefinitions)
                {
                    var td = reader.GetTypeDefinition(tdHandle);
                    string fullName = GetFullTypeName(reader, tdHandle);
                    if (string.IsNullOrEmpty(fullName) || fullName.Contains('<'))
                        continue;
                    bool isInterface = (td.Attributes & TypeAttributes.Interface) != 0;
                    bool isGeneric = td.GetGenericParameters().Count > 0;
                    string? baseFull = td.BaseType.IsNil ? null
                        : td.BaseType.Kind == HandleKind.TypeDefinition ? GetFullTypeName(reader, (TypeDefinitionHandle)td.BaseType)
                        : td.BaseType.Kind == HandleKind.TypeReference ? GetFullTypeRefName(reader, (TypeReferenceHandle)td.BaseType)
                        : null;
                    bool isDelegate = baseFull is "System.MulticastDelegate" or "System.Delegate";
                    bool isEnum = enumTypes.Contains((asmName, fullName));
                    if (!isInterface && !isGeneric && !isDelegate && !isEnum)
                        eligibleDefs[fullName] = tdHandle;

                    bool isSeed = (asmUnityTypes != null && asmUnityTypes.Contains(fullName))
                        || matched.Contains((asmName, fullName))
                        || serializableMatched.Contains((asmName, fullName));
                    if (isSeed && eligibleDefs.ContainsKey(fullName) && visited.Add(fullName))
                        queue.Enqueue(fullName);
                }

                if (queue.Count == 0)
                    continue;

                var provider = new OdinSignatureTypeProvider(asmName, definedTypesByAsm, enumTypes, structTypes);
                var found = new List<OdinDecodedType>();

                while (queue.Count > 0)
                {
                    string curName = queue.Dequeue();
                    if (!eligibleDefs.TryGetValue(curName, out var tdHandle))
                        continue;
                    var td = reader.GetTypeDefinition(tdHandle);
                    found.Clear();

                    if (!td.BaseType.IsNil && td.BaseType.Kind == HandleKind.TypeDefinition)
                    {
                        string baseName = GetFullTypeName(reader, (TypeDefinitionHandle)td.BaseType);
                        if (eligibleDefs.ContainsKey(baseName) && visited.Add(baseName))
                        {
                            queue.Enqueue(baseName);
                            if (matched.Add((asmName, baseName)))
                            {
                                preservedTypes.Add(new ScannedPluginType
                                {
                                    Assembly = asmName,
                                    FullName = baseName,
                                });
                            }
                        }
                    }

                    foreach (var fHandle in td.GetFields())
                    {
                        try
                        {
                            var fd = reader.GetFieldDefinition(fHandle);
                            if ((fd.Attributes & FieldAttributes.Static) != 0)
                                continue;
                            CollectExprConcreteTypes(fd.DecodeSignature(provider, null), found);
                        }
                        catch { }
                    }

                    foreach (var pHandle in td.GetProperties())
                    {
                        try
                        {
                            var pd = reader.GetPropertyDefinition(pHandle);
                            var getterHandle = pd.GetAccessors().Getter;
                            if (getterHandle.IsNil) continue;
                            var getter = reader.GetMethodDefinition(getterHandle);
                            if ((getter.Attributes & MethodAttributes.Static) != 0)
                                continue;
                            if ((getter.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public)
                                continue;
                            var sig = getter.DecodeSignature(provider, null);
                            CollectExprConcreteTypes(sig.ReturnType, found);
                        }
                        catch { }
                    }

                    foreach (var target in found)
                    {
                        if (!target.Assembly.Equals(asmName, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!eligibleDefs.ContainsKey(target.FullName))
                            continue;
                        if (visited.Add(target.FullName))
                        {
                            queue.Enqueue(target.FullName);
                            if (matched.Add((asmName, target.FullName)))
                            {
                                preservedTypes.Add(new ScannedPluginType
                                {
                                    Assembly = asmName,
                                    FullName = target.FullName,
                                });
                            }
                        }
                    }
                }
            }
            catch
            {
                // Skip unreadable DLLs cleanly.
            }
        }
    }

    static bool TryMatchAssemblyQualifiedTypeLiteral(
        string literal,
        Dictionary<string, (string CanonicalAsm, HashSet<string> Types)> definedTypesByAsm,
        out string targetAsm,
        out string targetType)
    {
        targetAsm = "";
        targetType = "";
        if (string.IsNullOrEmpty(literal) || literal.Length < 5 || literal.Length > 256)
            return false;
        int comma = literal.IndexOf(',');
        if (comma <= 0 || comma >= literal.Length - 1)
            return false;
        if (literal.IndexOf('\n') >= 0 || literal.IndexOf('\r') >= 0)
            return false;

        string typePart = literal.AsSpan(0, comma).Trim().ToString();
        if (typePart.Length == 0 || typePart.IndexOf(' ') >= 0)
            return false;

        ReadOnlySpan<char> asmSpan = literal.AsSpan(comma + 1).Trim();
        int nextComma = asmSpan.IndexOf(',');
        if (nextComma >= 0)
            asmSpan = asmSpan.Slice(0, nextComma).Trim();
        if (asmSpan.Length == 0 || asmSpan.IndexOf(' ') >= 0)
            return false;

        string asmPart = asmSpan.ToString();
        string normalizedType = typePart.IndexOf('+') >= 0 ? typePart.Replace('+', '/') : typePart;
        if (definedTypesByAsm.TryGetValue(asmPart, out var entry) && entry.Types.Contains(normalizedType))
        {
            targetAsm = entry.CanonicalAsm;
            targetType = normalizedType;
            return true;
        }
        return false;
    }

    static bool ReferencesBinaryFormatter(MetadataReader reader)
    {
        foreach (var trHandle in reader.TypeReferences)
        {
            var tr = reader.GetTypeReference(trHandle);
            if (reader.GetString(tr.Name) == "BinaryFormatter"
                && reader.GetString(tr.Namespace) == "System.Runtime.Serialization.Formatters.Binary")
            {
                return true;
            }
        }
        return false;
    }

    static void CollectBinaryFormatterListRdTypes(
        MetadataReader reader,
        string currentAsmName,
        bool scanTypeSpecs,
        HashSet<(string Assembly, string FullName)> allSerializableTypes,
        HashSet<(string Assembly, string FullName)> unityObjectTypes,
        HashSet<string> emitted,
        List<string> output)
    {
        void TryRecord(string elemAsm, string elemFull)
        {
            if (allSerializableTypes.Contains((elemAsm, elemFull))
                && !unityObjectTypes.Contains((elemAsm, elemFull)))
            {
                // rd.xml uses CLR nested-type syntax (`Outer+Inner`), whereas GetFullTypeName
                // uses ILLinker syntax (`Outer/Inner`).
                string clrElemFull = elemFull.Replace('/', '+');
                string rdName = $"System.Collections.Generic.List`1[[{clrElemFull}, {elemAsm}]]";
                if (emitted.Add(rdName))
                    output.Add(rdName);
            }
        }

        var provider = new BinaryFormatterListTypeProvider(currentAsmName, TryRecord);
        if (scanTypeSpecs)
        {
            int typeSpecCount = reader.GetTableRowCount(TableIndex.TypeSpec);
            for (int row = 1; row <= typeSpecCount; row++)
            {
                var tsHandle = MetadataTokens.TypeSpecificationHandle(row);
                try
                {
                    reader.GetTypeSpecification(tsHandle).DecodeSignature(provider, null);
                }
                catch
                {
                    // Ignore unsupported or malformed TypeSpecifications.
                }
            }
        }

        // Field signatures on [Serializable] types live in the Field blob heap and do not always
        // produce a TypeSpec row unless referenced by IL instructions (e.g. castclass/newobj).
#pragma warning disable SYSLIB0050 // Detecting [Serializable] metadata for Unity/BinaryFormatter parity.
        foreach (var tdHandle in reader.TypeDefinitions)
        {
            var td = reader.GetTypeDefinition(tdHandle);
            if ((td.Attributes & TypeAttributes.Serializable) == 0)
                continue;
            foreach (var fieldHandle in td.GetFields())
            {
                try
                {
                    reader.GetFieldDefinition(fieldHandle).DecodeSignature(provider, null);
                }
                catch
                {
                    // Ignore unsupported or malformed field signatures.
                }
            }
        }
#pragma warning restore SYSLIB0050
    }

    sealed class BfDecodedType
    {
        public string? Assembly;
        public string? FullName;
    }

    sealed class BinaryFormatterListTypeProvider : ISignatureTypeProvider<BfDecodedType?, object?>
    {
        readonly string _currentAsm;
        readonly Action<string, string> _onListElement;

        public BinaryFormatterListTypeProvider(string currentAsm, Action<string, string> onListElement)
        {
            _currentAsm = currentAsm;
            _onListElement = onListElement;
        }

        public BfDecodedType? GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            string full = GetFullTypeName(reader, handle);
            return string.IsNullOrEmpty(full) ? null : new BfDecodedType { Assembly = _currentAsm, FullName = full };
        }

        public BfDecodedType? GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            var tr = reader.GetTypeReference(handle);
            string name = reader.GetString(tr.Name);
            string ns = reader.GetString(tr.Namespace);
            string full;
            string? asm = null;
            if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
            {
                var parent = GetTypeFromReference(reader, (TypeReferenceHandle)tr.ResolutionScope, 0);
                if (parent == null || string.IsNullOrEmpty(parent.FullName)) return null;
                full = parent.FullName + "/" + name;
                asm = parent.Assembly;
            }
            else
            {
                full = string.IsNullOrEmpty(ns) ? name : ns + "." + name;
                if (tr.ResolutionScope.Kind == HandleKind.AssemblyReference)
                    asm = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)tr.ResolutionScope).Name);
                else if (tr.ResolutionScope.Kind == HandleKind.ModuleDefinition)
                    asm = _currentAsm;
            }
            return new BfDecodedType { Assembly = asm, FullName = full };
        }

        public BfDecodedType? GetGenericInstantiation(BfDecodedType? genericType, System.Collections.Immutable.ImmutableArray<BfDecodedType?> typeArguments)
        {
            if (genericType?.FullName == "System.Collections.Generic.List`1"
                && typeArguments.Length == 1
                && typeArguments[0] is { Assembly: string elemAsm, FullName: string elemFull }
                && !string.IsNullOrEmpty(elemAsm)
                && !string.IsNullOrEmpty(elemFull))
            {
                _onListElement(elemAsm, elemFull);
            }
            return null;
        }

        public BfDecodedType? GetPrimitiveType(PrimitiveTypeCode typeCode) => null;
        public BfDecodedType? GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) => null;
        public BfDecodedType? GetSZArrayType(BfDecodedType? elementType) => null;
        public BfDecodedType? GetArrayType(BfDecodedType? elementType, ArrayShape shape) => null;
        public BfDecodedType? GetByReferenceType(BfDecodedType? elementType) => null;
        public BfDecodedType? GetPointerType(BfDecodedType? elementType) => null;
        public BfDecodedType? GetPinnedType(BfDecodedType? elementType) => null;
        public BfDecodedType? GetModifiedType(BfDecodedType? modifier, BfDecodedType? unmodifiedType, bool isRequired) => unmodifiedType;
        public BfDecodedType? GetFunctionPointerType(MethodSignature<BfDecodedType?> signature) => null;
        public BfDecodedType? GetGenericMethodParameter(object? genericContext, int index) => null;
        public BfDecodedType? GetGenericTypeParameter(object? genericContext, int index) => null;
    }

    sealed class OdinDecodedType
    {
        public required string RdSpec;
        public required string Assembly;
        public required string FullName;
        public bool IsEnum;
        public bool IsUserStruct;
        public bool IsPrimitive;
    }

    static bool MatchesSimpleWildcard(string text, string pattern)
    {
        int ti = 0, pi = 0, starPi = -1, starTi = 0;
        while (ti < text.Length)
        {
            if (pi < pattern.Length && pattern[pi] == text[ti])
            {
                pi++;
                ti++;
            }
            else if (pi < pattern.Length && pattern[pi] == '*')
            {
                starPi = pi++;
                starTi = ti;
            }
            else if (starPi >= 0)
            {
                pi = starPi + 1;
                ti = ++starTi;
            }
            else
            {
                return false;
            }
        }
        while (pi < pattern.Length && pattern[pi] == '*')
            pi++;
        return pi == pattern.Length;
    }

    sealed class OdinTypeExpr
    {
        public OdinDecodedType? Concrete;
        public int GenericParamIndex = -1;
        public OdinTypeExpr? GenericDef;
        public OdinTypeExpr?[]? GenericArgs;
        public OdinTypeExpr? ArrayElement;

        public bool ReferencesGenericParam()
        {
            if (GenericParamIndex >= 0) return true;
            if (ArrayElement != null) return ArrayElement.ReferencesGenericParam();
            if (GenericArgs != null)
            {
                for (int i = 0; i < GenericArgs.Length; i++)
                {
                    if (GenericArgs[i] != null && GenericArgs[i]!.ReferencesGenericParam())
                        return true;
                }
            }
            return GenericDef != null && GenericDef.ReferencesGenericParam();
        }
    }

    static OdinDecodedType? CloseOdinGenericType(OdinDecodedType genericType, OdinDecodedType?[] typeArguments)
    {
        for (int i = 0; i < typeArguments.Length; i++)
        {
            if (typeArguments[i] == null) return null;
        }
        var sb = new System.Text.StringBuilder();
        sb.Append(genericType.FullName.Replace('/', '+'));
        sb.Append('[');
        for (int i = 0; i < typeArguments.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('[').Append(typeArguments[i]!.RdSpec).Append(']');
        }
        sb.Append("], ").Append(genericType.Assembly);
        return new OdinDecodedType
        {
            RdSpec = sb.ToString(),
            Assembly = genericType.Assembly,
            FullName = genericType.FullName,
        };
    }

    static OdinDecodedType? MakeOdinArrayType(OdinDecodedType? elementType)
    {
        if (elementType == null) return null;
        int comma = elementType.RdSpec.LastIndexOf(", ", StringComparison.Ordinal);
        if (comma < 0) return null;
        string typePart = elementType.RdSpec.Substring(0, comma);
        string asmPart = elementType.RdSpec.Substring(comma + 2);
        return new OdinDecodedType
        {
            RdSpec = $"{typePart}[], {asmPart}",
            Assembly = elementType.Assembly,
            FullName = elementType.FullName + "[]",
        };
    }

    static void CollectOdinGenericTypeTemplates(
        MetadataReader reader,
        string currentAsmName,
        Dictionary<string, (string CanonicalAsm, HashSet<string> Types)> definedTypesByAsm,
        HashSet<(string Assembly, string FullName)> enumTypes,
        HashSet<(string Assembly, string FullName)> structTypes,
        Dictionary<(string Assembly, string FullName), List<OdinTypeExpr>> genericTemplates)
    {
        var provider = new OdinSignatureTypeProvider(currentAsmName, definedTypesByAsm, enumTypes, structTypes);
        foreach (var tdHandle in reader.TypeDefinitions)
        {
            var td = reader.GetTypeDefinition(tdHandle);
            if ((td.Attributes & TypeAttributes.Interface) != 0)
                continue;
            string fullName = GetFullTypeName(reader, tdHandle);
            if (string.IsNullOrEmpty(fullName) || fullName.Contains('<') || !fullName.Contains('`'))
                continue;

            List<OdinTypeExpr>? templates = null;
            if (!td.BaseType.IsNil && td.BaseType.Kind == HandleKind.TypeSpecification)
            {
                try
                {
                    var baseExpr = reader.GetTypeSpecification((TypeSpecificationHandle)td.BaseType)
                        .DecodeSignature(provider, null);
                    if (baseExpr != null && baseExpr.ReferencesGenericParam())
                    {
                        templates ??= new List<OdinTypeExpr>();
                        templates.Add(baseExpr);
                    }
                }
                catch
                {
                    // Ignore unsupported or malformed generic base signatures.
                }
            }

            foreach (var fieldHandle in td.GetFields())
            {
                try
                {
                    var fd = reader.GetFieldDefinition(fieldHandle);
                    if ((fd.Attributes & FieldAttributes.Static) != 0)
                        continue;
                    var fieldExpr = fd.DecodeSignature(provider, null);
                    if (fieldExpr != null && fieldExpr.ReferencesGenericParam())
                    {
                        templates ??= new List<OdinTypeExpr>();
                        templates.Add(fieldExpr);
                    }
                }
                catch
                {
                    // Ignore unsupported or malformed field signatures.
                }
            }

            if (templates != null)
            {
                var key = (currentAsmName, fullName);
                if (!genericTemplates.TryGetValue(key, out var existing))
                    genericTemplates[key] = templates;
                else
                    existing.AddRange(templates);
            }
        }
    }

    static void CollectOdinSerializerRdTypes(
        MetadataReader reader,
        string currentAsmName,
        HashSet<string> sirenixDefinedTypes,
        Dictionary<string, (string CanonicalAsm, HashSet<string> Types)> definedTypesByAsm,
        HashSet<(string Assembly, string FullName)> enumTypes,
        HashSet<(string Assembly, string FullName)> structTypes,
        HashSet<string> odinUnityBaseTypes,
        Dictionary<(string Assembly, string FullName), List<OdinTypeExpr>> genericTemplates,
        HashSet<string> expandedGenericInsts,
        HashSet<string> emitted,
        List<string> output)
    {
        const int MaxGenericTemplateDepth = 8;

        void EmitIfDefined(string formatterDefName, string closedRdName)
        {
            if (sirenixDefinedTypes.Contains(formatterDefName) && emitted.Add(closedRdName))
                output.Add(closedRdName);
        }

        static bool IsWellKnownOdinValueType(OdinDecodedType t)
        {
            if (t.Assembly.Equals("UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase))
            {
                return t.FullName is "UnityEngine.Color"
                    or "UnityEngine.Color32"
                    or "UnityEngine.Vector2"
                    or "UnityEngine.Vector3"
                    or "UnityEngine.Vector4"
                    or "UnityEngine.Vector2Int"
                    or "UnityEngine.Vector3Int"
                    or "UnityEngine.Quaternion"
                    or "UnityEngine.Rect"
                    or "UnityEngine.RectInt"
                    or "UnityEngine.Bounds"
                    or "UnityEngine.BoundsInt"
                    or "UnityEngine.Matrix4x4"
                    or "UnityEngine.LayerMask"
                    or "UnityEngine.Ray"
                    or "UnityEngine.Ray2D"
                    or "UnityEngine.Plane"
                    or "UnityEngine.Pose"
                    or "UnityEngine.Keyframe"
                    or "UnityEngine.GradientColorKey"
                    or "UnityEngine.GradientAlphaKey"
                    or "UnityEngine.RangeInt"
                    or "UnityEngine.Hash128"
                    or "UnityEngine.BoneWeight"
                    or "UnityEngine.BoneWeight1"
                    or "UnityEngine.Touch"
                    or "UnityEngine.RaycastHit"
                    or "UnityEngine.RaycastHit2D";
            }
            if (t.Assembly.Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase))
            {
                return t.FullName is "System.Guid"
                    or "System.DateTime"
                    or "System.TimeSpan"
                    or "System.Decimal";
            }
            return false;
        }

        // Preserve Odin PrimitiveArrayFormatter<T> for all CLR primitive types whenever Sirenix
        // defines it so Odin-serialized int[]/float[]/byte[] arrays never fail under NativeAOT.
        if (sirenixDefinedTypes.Contains("Sirenix.Serialization.PrimitiveArrayFormatter`1"))
        {
            foreach (string prim in new[]
            {
                "System.Boolean", "System.Byte", "System.SByte",
                "System.Int16", "System.UInt16", "System.Int32", "System.UInt32",
                "System.Int64", "System.UInt64", "System.Single", "System.Double",
                "System.Char", "System.Decimal",
            })
            {
                EmitIfDefined("Sirenix.Serialization.PrimitiveArrayFormatter`1",
                    $"Sirenix.Serialization.PrimitiveArrayFormatter`1[[{prim}, System.Private.CoreLib]]");
            }
        }
        // Preserve canonical reference-type instantiations for Odin ArrayFormatter<T> and
        // ListFormatter<T> so reference-type arrays/lists share __Canon under NativeAOT.
        EmitIfDefined("Sirenix.Serialization.ArrayFormatter`1",
            "Sirenix.Serialization.ArrayFormatter`1[[System.Object, System.Private.CoreLib]]");
        EmitIfDefined("Sirenix.Serialization.ListFormatter`1",
            "Sirenix.Serialization.ListFormatter`1[[System.Object, System.Private.CoreLib]]");

        var reachableTypes = new Queue<string>();
        var visitedTypes = new HashSet<string>(StringComparer.Ordinal);
        void EnqueueType(OdinDecodedType? t)
        {
            if (t == null || string.IsNullOrEmpty(t.FullName) || IsSystemOrUnityEngineAssembly(t.Assembly))
                return;
            if (t.Assembly.Equals(currentAsmName, StringComparison.OrdinalIgnoreCase) && visitedTypes.Add(t.FullName))
                reachableTypes.Enqueue(t.FullName);
        }

        void EmitValueTypeHelpers(OdinDecodedType t)
        {
            EnqueueType(t);
            if (t.IsEnum)
            {
                EmitIfDefined("Sirenix.Serialization.EnumSerializer`1",
                    $"Sirenix.Serialization.EnumSerializer`1[[{t.RdSpec}]]");
            }
            else if (t.IsUserStruct || IsWellKnownOdinValueType(t))
            {
                EmitIfDefined("Sirenix.Serialization.ComplexTypeSerializer`1",
                    $"Sirenix.Serialization.ComplexTypeSerializer`1[[{t.RdSpec}]]");
                EmitIfDefined("Sirenix.Serialization.ReflectionFormatter`1",
                    $"Sirenix.Serialization.ReflectionFormatter`1[[{t.RdSpec}]]");
            }
        }

        void EmitEnumComparerHelpers(OdinDecodedType t)
        {
            if (!t.IsEnum)
                return;
            string comparerType = $"System.Collections.Generic.EnumEqualityComparer`1[[{t.RdSpec}]]";
            if (emitted.Add(comparerType))
                output.Add(comparerType);
            EmitIfDefined("Sirenix.Serialization.SerializableFormatter`1",
                $"Sirenix.Serialization.SerializableFormatter`1[[{comparerType}, System.Private.CoreLib]]");
        }

        OdinDecodedType? EvaluateExpr(OdinTypeExpr? expr, OdinDecodedType?[]? typeArgs, int depth)
        {
            if (expr == null)
                return null;
            if (expr.Concrete != null)
                return expr.Concrete;
            if (expr.GenericParamIndex >= 0)
            {
                return typeArgs != null && expr.GenericParamIndex < typeArgs.Length
                    ? typeArgs[expr.GenericParamIndex]
                    : null;
            }
            if (expr.ArrayElement != null)
            {
                var elem = EvaluateExpr(expr.ArrayElement, typeArgs, depth);
                if (elem != null
                    && !elem.IsPrimitive
                    && (elem.IsEnum
                        || elem.IsUserStruct
                        || IsWellKnownOdinValueType(elem)
                        || !IsSystemOrUnityEngineAssembly(elem.Assembly)))
                {
                    EmitIfDefined("Sirenix.Serialization.ArrayFormatter`1",
                        $"Sirenix.Serialization.ArrayFormatter`1[[{elem.RdSpec}]]");
                    EmitValueTypeHelpers(elem);
                }
                return MakeOdinArrayType(elem);
            }
            if (expr.GenericDef != null && expr.GenericArgs != null)
            {
                var gDef = EvaluateExpr(expr.GenericDef, typeArgs, depth);
                var evaluatedArgs = new OdinDecodedType?[expr.GenericArgs.Length];
                for (int i = 0; i < expr.GenericArgs.Length; i++)
                    evaluatedArgs[i] = EvaluateExpr(expr.GenericArgs[i], typeArgs, depth);
                if (gDef == null || string.IsNullOrEmpty(gDef.FullName))
                    return null;
                OnGeneric(gDef, evaluatedArgs, depth);
                return CloseOdinGenericType(gDef, evaluatedArgs);
            }
            return null;
        }

        void OnGeneric(OdinDecodedType genericDef, OdinDecodedType?[] args, int depth)
        {
            switch (genericDef.FullName)
            {
                case "System.Collections.Generic.Dictionary`2" when args.Length == 2 && args[0] != null && args[1] != null:
                {
                    var k = args[0]!;
                    var v = args[1]!;
                    EmitIfDefined("Sirenix.Serialization.DictionaryFormatter`2",
                        $"Sirenix.Serialization.DictionaryFormatter`2[[{k.RdSpec}],[{v.RdSpec}]]");
                    EmitIfDefined("Sirenix.Serialization.KeyValuePairFormatter`2",
                        $"Sirenix.Serialization.KeyValuePairFormatter`2[[{k.RdSpec}],[{v.RdSpec}]]");
                    EmitValueTypeHelpers(k);
                    EmitEnumComparerHelpers(k);
                    EmitValueTypeHelpers(v);
                    break;
                }
                case "System.Collections.Generic.List`1" when args.Length == 1 && args[0] != null:
                {
                    var elem = args[0]!;
                    if (elem.IsEnum
                        || elem.IsUserStruct
                        || IsWellKnownOdinValueType(elem)
                        || !IsSystemOrUnityEngineAssembly(elem.Assembly))
                    {
                        EmitIfDefined("Sirenix.Serialization.ListFormatter`1",
                            $"Sirenix.Serialization.ListFormatter`1[[{elem.RdSpec}]]");
                        EmitValueTypeHelpers(elem);
                    }
                    break;
                }
                case "System.Collections.Generic.HashSet`1" when args.Length == 1 && args[0] != null:
                {
                    var elem = args[0]!;
                    EmitIfDefined("Sirenix.Serialization.HashSetFormatter`1",
                        $"Sirenix.Serialization.HashSetFormatter`1[[{elem.RdSpec}]]");
                    EmitValueTypeHelpers(elem);
                    EmitEnumComparerHelpers(elem);
                    break;
                }
                case "System.Collections.Generic.Queue`1" when args.Length == 1 && args[0] != null:
                {
                    var elem = args[0]!;
                    string qSpec = $"System.Collections.Generic.Queue`1[[{elem.RdSpec}]], System.Collections";
                    EmitIfDefined("Sirenix.Serialization.QueueFormatter`2",
                        $"Sirenix.Serialization.QueueFormatter`2[[{qSpec}],[{elem.RdSpec}]]");
                    EmitValueTypeHelpers(elem);
                    break;
                }
                case "System.Collections.Generic.Stack`1" when args.Length == 1 && args[0] != null:
                {
                    var elem = args[0]!;
                    string sSpec = $"System.Collections.Generic.Stack`1[[{elem.RdSpec}]], System.Collections";
                    EmitIfDefined("Sirenix.Serialization.StackFormatter`2",
                        $"Sirenix.Serialization.StackFormatter`2[[{sSpec}],[{elem.RdSpec}]]");
                    EmitValueTypeHelpers(elem);
                    break;
                }
                case "System.Collections.Generic.KeyValuePair`2" when args.Length == 2 && args[0] != null && args[1] != null:
                {
                    var k = args[0]!;
                    var v = args[1]!;
                    if (k.IsEnum || k.IsUserStruct || v.IsEnum || v.IsUserStruct)
                    {
                        EmitIfDefined("Sirenix.Serialization.KeyValuePairFormatter`2",
                            $"Sirenix.Serialization.KeyValuePairFormatter`2[[{k.RdSpec}],[{v.RdSpec}]]");
                        EmitValueTypeHelpers(k);
                        EmitValueTypeHelpers(v);
                    }
                    break;
                }
                case "System.Nullable`1" when args.Length == 1 && args[0] != null:
                {
                    var elem = args[0]!;
                    if (elem.IsEnum || elem.IsUserStruct)
                    {
                        EmitIfDefined("Sirenix.Serialization.NullableFormatter`1",
                            $"Sirenix.Serialization.NullableFormatter`1[[{elem.RdSpec}]]");
                        EmitValueTypeHelpers(elem);
                    }
                    break;
                }
                default:
                {
                    if (depth >= MaxGenericTemplateDepth || IsSystemOrUnityEngineAssembly(genericDef.Assembly))
                        break;
                    if (!genericTemplates.TryGetValue((genericDef.Assembly, genericDef.FullName), out var templates))
                        break;
                    bool hasAnyArg = false;
                    var keySb = new System.Text.StringBuilder(genericDef.RdSpec);
                    keySb.Append('<');
                    for (int i = 0; i < args.Length; i++)
                    {
                        if (i > 0) keySb.Append(',');
                        if (args[i] != null)
                        {
                            hasAnyArg = true;
                            keySb.Append(args[i]!.RdSpec);
                        }
                        else
                        {
                            keySb.Append('_');
                        }
                    }
                    keySb.Append('>');
                    if (!hasAnyArg || !expandedGenericInsts.Add(keySb.ToString()))
                        break;
                    foreach (var tmpl in templates)
                    {
                        var evaluated = EvaluateExpr(tmpl, args, depth + 1);
                        if (evaluated != null)
                            EmitValueTypeHelpers(evaluated);
                    }
                    break;
                }
            }
        }

        var provider = new OdinSignatureTypeProvider(
            currentAsmName,
            definedTypesByAsm,
            enumTypes,
            structTypes);

        int typeSpecCount = reader.GetTableRowCount(TableIndex.TypeSpec);
        for (int row = 1; row <= typeSpecCount; row++)
        {
            var tsHandle = MetadataTokens.TypeSpecificationHandle(row);
            try
            {
                var expr = reader.GetTypeSpecification(tsHandle).DecodeSignature(provider, null);
                EvaluateExpr(expr, null, 0);
            }
            catch
            {
                // Ignore unsupported or malformed TypeSpecifications.
            }
        }

        var fieldsByType = new Dictionary<string, List<OdinDecodedType>>(StringComparer.Ordinal);
        foreach (var tdHandle in reader.TypeDefinitions)
        {
            var td = reader.GetTypeDefinition(tdHandle);
            string fullName = GetFullTypeName(reader, tdHandle);
            if (string.IsNullOrEmpty(fullName) || fullName.Contains('<'))
                continue;
#pragma warning disable SYSLIB0050 // Detecting [Serializable] metadata for Odin serializer parity.
            bool isSerializable = (td.Attributes & TypeAttributes.Serializable) != 0;
#pragma warning restore SYSLIB0050
            bool isEnum = enumTypes.Contains((currentAsmName, fullName));
            bool isInterface = (td.Attributes & TypeAttributes.Interface) != 0;
            bool isSeed = odinUnityBaseTypes.Contains(fullName)
                || (isSerializable && !isEnum && !isInterface);
            if (isSeed && visitedTypes.Add(fullName))
                reachableTypes.Enqueue(fullName);
            List<OdinDecodedType>? typeFields = null;
            foreach (var fieldHandle in td.GetFields())
            {
                try
                {
                    var fd = reader.GetFieldDefinition(fieldHandle);
                    if ((fd.Attributes & FieldAttributes.Static) != 0)
                        continue;
                    var expr = fd.DecodeSignature(provider, null);
                    var decoded = EvaluateExpr(expr, null, 0);
                    if (decoded != null)
                    {
                        typeFields ??= new List<OdinDecodedType>();
                        typeFields.Add(decoded);
                    }
                }
                catch
                {
                    // Ignore unsupported or malformed field signatures.
                }
            }
            if (typeFields != null)
                fieldsByType[fullName] = typeFields;
        }

        // Transitively emit value-type formatters for nested user structs/enums referenced by
        // Odin Unity types, [Serializable] types, and generic collection arguments.
        while (reachableTypes.Count > 0)
        {
            string typeName = reachableTypes.Dequeue();
            if (!fieldsByType.TryGetValue(typeName, out var fieldTypes))
                continue;
            foreach (var fieldType in fieldTypes)
                EmitValueTypeHelpers(fieldType);
        }
    }

    sealed class OdinSignatureTypeProvider : ISignatureTypeProvider<OdinTypeExpr?, object?>
    {
        const int MaxRecursionDepth = 32;
        readonly string _currentAsm;
        readonly Dictionary<string, (string CanonicalAsm, HashSet<string> Types)> _definedTypesByAsm;
        readonly HashSet<(string Assembly, string FullName)> _enumTypes;
        readonly HashSet<(string Assembly, string FullName)> _structTypes;
        int _depth;

        public OdinSignatureTypeProvider(
            string currentAsm,
            Dictionary<string, (string CanonicalAsm, HashSet<string> Types)> definedTypesByAsm,
            HashSet<(string Assembly, string FullName)> enumTypes,
            HashSet<(string Assembly, string FullName)> structTypes)
        {
            _currentAsm = currentAsm;
            _definedTypesByAsm = definedTypesByAsm;
            _enumTypes = enumTypes;
            _structTypes = structTypes;
        }

        OdinTypeExpr? MakeType(string? rawAsm, string fullName)
        {
            if (string.IsNullOrEmpty(rawAsm) || string.IsNullOrEmpty(fullName) || fullName.Contains('<'))
                return null;

            string? resolvedAsm = ResolveNativeAotAssemblyName(rawAsm, fullName);
            if (resolvedAsm == null)
                return null;

            string clrName = fullName.Replace('/', '+');
            bool isEnum = _enumTypes.Contains((resolvedAsm, fullName));
            bool isUserStruct = !IsSystemOrUnityEngineAssembly(resolvedAsm)
                && _structTypes.Contains((resolvedAsm, fullName));
            return new OdinTypeExpr
            {
                Concrete = new OdinDecodedType
                {
                    RdSpec = $"{clrName}, {resolvedAsm}",
                    Assembly = resolvedAsm,
                    FullName = fullName,
                    IsEnum = isEnum,
                    IsUserStruct = isUserStruct,
                },
            };
        }

        string? ResolveNativeAotAssemblyName(string rawAsm, string fullName)
        {
            if (_definedTypesByAsm.TryGetValue(rawAsm, out var asmEntry))
            {
                if (asmEntry.Types.Contains(fullName))
                    return asmEntry.CanonicalAsm;
                // Unity facade modules forward to UnityEngine.CoreModule in NativeAOT.
                if (rawAsm.Equals("UnityEngine", StringComparison.OrdinalIgnoreCase)
                    || (rawAsm.StartsWith("UnityEngine.", StringComparison.OrdinalIgnoreCase)
                        && rawAsm.EndsWith("Module", StringComparison.OrdinalIgnoreCase)))
                {
                    return "UnityEngine.CoreModule";
                }
                return null;
            }
            if (rawAsm.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
                || rawAsm.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
                || rawAsm.Equals("System.Runtime", StringComparison.OrdinalIgnoreCase)
                || rawAsm.Equals("System.Private.CoreLib", StringComparison.OrdinalIgnoreCase))
            {
                if (fullName is "System.Collections.Generic.HashSet`1"
                    or "System.Collections.Generic.Queue`1"
                    or "System.Collections.Generic.Stack`1")
                {
                    return "System.Collections";
                }
                // Only accept well-known corelib types to avoid emitting unresolvable BCL names.
                if (fullName is "System.Boolean" or "System.Byte" or "System.SByte"
                    or "System.Int16" or "System.UInt16" or "System.Int32" or "System.UInt32"
                    or "System.Int64" or "System.UInt64" or "System.Single" or "System.Double"
                    or "System.Decimal" or "System.Char" or "System.String" or "System.Object"
                    or "System.Guid" or "System.DateTime" or "System.TimeSpan" or "System.Type"
                    or "System.Collections.Generic.Dictionary`2"
                    or "System.Collections.Generic.List`1"
                    or "System.Collections.Generic.KeyValuePair`2"
                    or "System.Nullable`1")
                {
                    return "System.Private.CoreLib";
                }
                return null;
            }
            if ((rawAsm.Equals("System.Collections", StringComparison.OrdinalIgnoreCase)
                    || rawAsm.Equals("System.Core", StringComparison.OrdinalIgnoreCase)
                    || rawAsm.Equals("System", StringComparison.OrdinalIgnoreCase))
                && fullName is "System.Collections.Generic.HashSet`1"
                    or "System.Collections.Generic.Queue`1"
                    or "System.Collections.Generic.Stack`1")
            {
                return "System.Collections";
            }
            if (rawAsm.Equals("UnityEngine", StringComparison.OrdinalIgnoreCase)
                || (rawAsm.StartsWith("UnityEngine.", StringComparison.OrdinalIgnoreCase)
                    && rawAsm.EndsWith("Module", StringComparison.OrdinalIgnoreCase)))
            {
                return "UnityEngine.CoreModule";
            }
            return null;
        }

        public OdinTypeExpr? GetPrimitiveType(PrimitiveTypeCode typeCode)
        {
            string? full = typeCode switch
            {
                PrimitiveTypeCode.Boolean => "System.Boolean",
                PrimitiveTypeCode.Char => "System.Char",
                PrimitiveTypeCode.SByte => "System.SByte",
                PrimitiveTypeCode.Byte => "System.Byte",
                PrimitiveTypeCode.Int16 => "System.Int16",
                PrimitiveTypeCode.UInt16 => "System.UInt16",
                PrimitiveTypeCode.Int32 => "System.Int32",
                PrimitiveTypeCode.UInt32 => "System.UInt32",
                PrimitiveTypeCode.Int64 => "System.Int64",
                PrimitiveTypeCode.UInt64 => "System.UInt64",
                PrimitiveTypeCode.Single => "System.Single",
                PrimitiveTypeCode.Double => "System.Double",
                PrimitiveTypeCode.String => "System.String",
                PrimitiveTypeCode.Object => "System.Object",
                _ => null,
            };
            if (full == null) return null;
            bool isClrPrimitive = typeCode is not (PrimitiveTypeCode.String or PrimitiveTypeCode.Object);
            return new OdinTypeExpr
            {
                Concrete = new OdinDecodedType
                {
                    RdSpec = $"{full}, System.Private.CoreLib",
                    Assembly = "System.Private.CoreLib",
                    FullName = full,
                    IsPrimitive = isClrPrimitive,
                },
            };
        }

        public OdinTypeExpr? GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            string full = GetFullTypeName(reader, handle);
            return MakeType(_currentAsm, full);
        }

        public OdinTypeExpr? GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            if (_depth >= MaxRecursionDepth)
                return null;
            _depth++;
            try
            {
                var tr = reader.GetTypeReference(handle);
                string name = reader.GetString(tr.Name);
                string ns = reader.GetString(tr.Namespace);
                string full;
                string? asm = null;
                if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
                {
                    var parent = GetTypeFromReference(reader, (TypeReferenceHandle)tr.ResolutionScope, 0);
                    if (parent?.Concrete == null || string.IsNullOrEmpty(parent.Concrete.FullName)) return null;
                    full = parent.Concrete.FullName + "/" + name;
                    asm = parent.Concrete.Assembly;
                }
                else
                {
                    full = string.IsNullOrEmpty(ns) ? name : ns + "." + name;
                    if (tr.ResolutionScope.Kind == HandleKind.AssemblyReference)
                        asm = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)tr.ResolutionScope).Name);
                    else if (tr.ResolutionScope.Kind == HandleKind.ModuleDefinition)
                        asm = _currentAsm;
                }
                return MakeType(asm, full);
            }
            finally
            {
                _depth--;
            }
        }

        public OdinTypeExpr? GetGenericInstantiation(OdinTypeExpr? genericType, System.Collections.Immutable.ImmutableArray<OdinTypeExpr?> typeArguments)
        {
            if (genericType == null)
                return null;
            var args = new OdinTypeExpr?[typeArguments.Length];
            for (int i = 0; i < typeArguments.Length; i++)
                args[i] = typeArguments[i];
            return new OdinTypeExpr
            {
                GenericDef = genericType,
                GenericArgs = args,
            };
        }

        public OdinTypeExpr? GetSZArrayType(OdinTypeExpr? elementType)
        {
            if (elementType == null) return null;
            return new OdinTypeExpr { ArrayElement = elementType };
        }

        public OdinTypeExpr? GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
        {
            if (_depth >= MaxRecursionDepth)
                return null;
            _depth++;
            try
            {
                return reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
            }
            finally
            {
                _depth--;
            }
        }
        public OdinTypeExpr? GetArrayType(OdinTypeExpr? elementType, ArrayShape shape) => null;
        public OdinTypeExpr? GetByReferenceType(OdinTypeExpr? elementType) => null;
        public OdinTypeExpr? GetPointerType(OdinTypeExpr? elementType) => null;
        public OdinTypeExpr? GetPinnedType(OdinTypeExpr? elementType) => null;
        public OdinTypeExpr? GetModifiedType(OdinTypeExpr? modifier, OdinTypeExpr? unmodifiedType, bool isRequired) => unmodifiedType;
        public OdinTypeExpr? GetFunctionPointerType(MethodSignature<OdinTypeExpr?> signature) => null;
        public OdinTypeExpr? GetGenericMethodParameter(object? genericContext, int index) => null;
        public OdinTypeExpr? GetGenericTypeParameter(object? genericContext, int index) =>
            index >= 0 ? new OdinTypeExpr { GenericParamIndex = index } : null;
    }

    static bool IsSystemOrUnityCoreAssembly(string asmName)
    {
        return asmName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
            || asmName.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
            || asmName.Equals("System", StringComparison.OrdinalIgnoreCase)
            || asmName.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
            || asmName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
            || asmName.StartsWith("Mono.", StringComparison.OrdinalIgnoreCase)
            || asmName.Equals("UnityEngine", StringComparison.OrdinalIgnoreCase)
            || asmName.StartsWith("UnityEngine.", StringComparison.OrdinalIgnoreCase);
    }

    static bool IsJobOrNativeContainerFieldAttribute(string? attrName)
    {
        return attrName is "NativeSetThreadIndexAttribute"
            or "DeallocateOnJobCompletionAttribute"
            or "NativeSetClassTypeToNullOnScheduleAttribute"
            or "NativeDisableUnsafePtrRestrictionAttribute"
            or "NativeDisableParallelForRestrictionAttribute"
            or "NativeDisableContainerSafetyRestrictionAttribute"
            or "ReadOnlyAttribute"
            or "WriteOnlyAttribute";
    }

    static void CollectJobAndNativeContainerStructs(
        IEnumerable<string> dllPaths,
        Dictionary<string, (string CanonicalAsm, HashSet<string> Types)> definedTypesByAsm,
        HashSet<(string Assembly, string FullName)> structTypes,
        HashSet<(string Assembly, string FullName)> matched,
        HashSet<(string Assembly, string FullName)> serializableMatched,
        List<ScannedPluginType> output)
    {
        var jobInterfaces = new HashSet<string>(StringComparer.Ordinal)
        {
            "Unity.Jobs.IJob",
            "Unity.Jobs.IJobFor",
            "Unity.Jobs.IJobParallelFor",
            "UnityEngine.Jobs.IJobParallelForTransform",
        };
        var interfaceParents = new List<(string InterfaceFull, List<string> ParentInterfaces)>();
        var candidateDlls = new List<string>();

        // Pass 1: discover all custom [JobProducerType] interfaces (e.g. IJobParallelForDefer,
        // IJobParallelForBatch, IJobChunk) and interface inheritance edges across staged assemblies.
        foreach (string dllPath in dllPaths)
        {
            if (string.IsNullOrWhiteSpace(dllPath) || !File.Exists(dllPath))
                continue;
            try
            {
                using var fs = File.OpenRead(dllPath);
                using var pe = new PEReader(fs);
                if (!pe.HasMetadata) continue;
                var reader = pe.GetMetadataReader();
                string asmName = reader.IsAssembly
                    ? reader.GetString(reader.GetAssemblyDefinition().Name)
                    : Path.GetFileNameWithoutExtension(dllPath);
                if (IsSystemOrUnityCoreAssembly(asmName))
                    continue;
                candidateDlls.Add(dllPath);

                foreach (var handle in reader.TypeDefinitions)
                {
                    var td = reader.GetTypeDefinition(handle);
                    if ((td.Attributes & TypeAttributes.Interface) == 0)
                        continue;
                    string fullName = GetFullTypeName(reader, handle);
                    if (string.IsNullOrEmpty(fullName) || fullName.Contains('<'))
                        continue;
                    foreach (var attrHandle in td.GetCustomAttributes())
                    {
                        GetCustomAttributeNameAndNamespace(reader, attrHandle, out _, out string? attrName);
                        if (attrName == "JobProducerTypeAttribute")
                        {
                            jobInterfaces.Add(fullName);
                            break;
                        }
                    }
                    List<string>? parents = null;
                    foreach (var implHandle in td.GetInterfaceImplementations())
                    {
                        var impl = reader.GetInterfaceImplementation(implHandle);
                        if (ResolveBaseTypeName(reader, impl.Interface, out string? parentFull, out _)
                            && !string.IsNullOrEmpty(parentFull))
                        {
                            parents ??= new List<string>();
                            parents.Add(parentFull);
                        }
                    }
                    if (parents != null)
                        interfaceParents.Add((fullName, parents));
                }
            }
            catch
            {
                // Skip unreadable or non-CLI DLLs cleanly.
            }
        }

        // Transitive closure of interfaces extending a job interface.
        bool ifaceChanged = true;
        while (ifaceChanged)
        {
            ifaceChanged = false;
            foreach (var (ifaceFull, parents) in interfaceParents)
            {
                if (jobInterfaces.Contains(ifaceFull))
                    continue;
                foreach (string parent in parents)
                {
                    if (jobInterfaces.Contains(parent))
                    {
                        jobInterfaces.Add(ifaceFull);
                        ifaceChanged = true;
                        break;
                    }
                }
            }
        }

        // Pass 2: collect struct field dependency graph and seed Job / NativeContainer structs.
        var structFieldRefs = new Dictionary<(string Assembly, string FullName), List<(string Assembly, string FullName)>>();
        var pending = new Queue<(string Assembly, string FullName)>();
        var visited = new HashSet<(string Assembly, string FullName)>();

        foreach (string dllPath in candidateDlls)
        {
            try
            {
                using var fs = File.OpenRead(dllPath);
                using var pe = new PEReader(fs);
                if (!pe.HasMetadata) continue;
                var reader = pe.GetMetadataReader();
                string asmName = reader.IsAssembly
                    ? reader.GetString(reader.GetAssemblyDefinition().Name)
                    : Path.GetFileNameWithoutExtension(dllPath);
                string canonicalAsm = definedTypesByAsm.TryGetValue(asmName, out var asmInfo)
                    ? asmInfo.CanonicalAsm
                    : asmName;
                var fieldRefs = new List<(string Assembly, string FullName)>();
                var fieldProvider = new StructFieldRefProvider(canonicalAsm, definedTypesByAsm, fieldRefs);

                foreach (var handle in reader.TypeDefinitions)
                {
                    var td = reader.GetTypeDefinition(handle);
                    if ((td.Attributes & TypeAttributes.Interface) != 0)
                        continue;
                    string fullName = GetFullTypeName(reader, handle);
                    if (string.IsNullOrEmpty(fullName) || fullName.Contains('<'))
                        continue;
                    var key = (canonicalAsm, fullName);
                    if (!structTypes.Contains(key))
                        continue;

                    bool isSeed = false;
                    foreach (var attrHandle in td.GetCustomAttributes())
                    {
                        GetCustomAttributeNameAndNamespace(reader, attrHandle, out _, out string? attrName);
                        if (attrName == "NativeContainerAttribute")
                        {
                            isSeed = true;
                            break;
                        }
                    }
                    if (!isSeed)
                    {
                        foreach (var implHandle in td.GetInterfaceImplementations())
                        {
                            var impl = reader.GetInterfaceImplementation(implHandle);
                            if (ResolveBaseTypeName(reader, impl.Interface, out string? ifaceFull, out _)
                                && !string.IsNullOrEmpty(ifaceFull)
                                && jobInterfaces.Contains(ifaceFull))
                            {
                                isSeed = true;
                                break;
                            }
                        }
                    }

                    List<(string Assembly, string FullName)>? refs = null;
                    foreach (var fieldHandle in td.GetFields())
                    {
                        try
                        {
                            var fd = reader.GetFieldDefinition(fieldHandle);
                            if ((fd.Attributes & FieldAttributes.Static) != 0)
                                continue;
                            if (!isSeed)
                            {
                                foreach (var attrHandle in fd.GetCustomAttributes())
                                {
                                    GetCustomAttributeNameAndNamespace(reader, attrHandle, out _, out string? attrName);
                                    if (IsJobOrNativeContainerFieldAttribute(attrName))
                                    {
                                        isSeed = true;
                                        break;
                                    }
                                }
                            }
                            fieldRefs.Clear();
                            fd.DecodeSignature(fieldProvider, null);
                            for (int i = 0; i < fieldRefs.Count; i++)
                            {
                                var fieldRef = fieldRefs[i];
                                if (structTypes.Contains(fieldRef))
                                {
                                    refs ??= new List<(string Assembly, string FullName)>();
                                    refs.Add(fieldRef);
                                }
                            }
                        }
                        catch
                        {
                            // Ignore malformed field signatures.
                        }
                    }

                    if (refs != null)
                        structFieldRefs[key] = refs;
                    if (isSeed && visited.Add(key))
                        pending.Enqueue(key);
                }
            }
            catch
            {
                // Skip unreadable or non-CLI DLLs cleanly.
            }
        }

        // Pass 3: BFS from all Job / NativeContainer seeds through embedded struct fields.
        while (pending.Count > 0)
        {
            var cur = pending.Dequeue();
            if (!matched.Contains(cur) && serializableMatched.Add(cur))
            {
                output.Add(new ScannedPluginType
                {
                    Assembly = cur.Assembly,
                    FullName = cur.FullName,
                });
            }
            if (structFieldRefs.TryGetValue(cur, out var refs))
            {
                foreach (var next in refs)
                {
                    if (!IsSystemOrUnityCoreAssembly(next.Assembly) && visited.Add(next))
                        pending.Enqueue(next);
                }
            }
        }
    }

    sealed class StructFieldRefProvider : ISignatureTypeProvider<(string Assembly, string FullName)?, object?>
    {
        const int MaxRecursionDepth = 32;
        readonly string _currentAsm;
        readonly Dictionary<string, (string CanonicalAsm, HashSet<string> Types)> _definedTypesByAsm;
        readonly List<(string Assembly, string FullName)> _collected;
        int _depth;

        public StructFieldRefProvider(
            string currentAsm,
            Dictionary<string, (string CanonicalAsm, HashSet<string> Types)> definedTypesByAsm,
            List<(string Assembly, string FullName)> collected)
        {
            _currentAsm = currentAsm;
            _definedTypesByAsm = definedTypesByAsm;
            _collected = collected;
        }

        (string Assembly, string FullName)? Resolve(string? rawAsm, string fullName)
        {
            if (string.IsNullOrEmpty(rawAsm) || string.IsNullOrEmpty(fullName) || fullName.Contains('<'))
                return null;
            if (_definedTypesByAsm.TryGetValue(rawAsm, out var asmEntry) && asmEntry.Types.Contains(fullName))
            {
                var resolved = (asmEntry.CanonicalAsm, fullName);
                _collected.Add(resolved);
                return resolved;
            }
            return null;
        }

        public (string Assembly, string FullName)? GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind)
        {
            return Resolve(_currentAsm, GetFullTypeName(reader, handle));
        }

        public (string Assembly, string FullName)? GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind)
        {
            if (_depth >= MaxRecursionDepth)
                return null;
            _depth++;
            try
            {
                var tr = reader.GetTypeReference(handle);
                string name = reader.GetString(tr.Name);
                string ns = reader.GetString(tr.Namespace);
                string full;
                string? asm = null;
                if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
                {
                    // Avoid emitting enclosing class/struct as a standalone ref while resolving nested type.
                    int savedCount = _collected.Count;
                    var parent = GetTypeFromReference(reader, (TypeReferenceHandle)tr.ResolutionScope, 0);
                    if (_collected.Count > savedCount)
                        _collected.RemoveRange(savedCount, _collected.Count - savedCount);
                    if (!parent.HasValue) return null;
                    full = parent.Value.FullName + "/" + name;
                    asm = parent.Value.Assembly;
                }
                else
                {
                    full = string.IsNullOrEmpty(ns) ? name : ns + "." + name;
                    if (tr.ResolutionScope.Kind == HandleKind.AssemblyReference)
                        asm = reader.GetString(reader.GetAssemblyReference((AssemblyReferenceHandle)tr.ResolutionScope).Name);
                    else if (tr.ResolutionScope.Kind == HandleKind.ModuleDefinition)
                        asm = _currentAsm;
                }
                return Resolve(asm, full);
            }
            finally
            {
                _depth--;
            }
        }

        public (string Assembly, string FullName)? GetGenericInstantiation(
            (string Assembly, string FullName)? genericType,
            System.Collections.Immutable.ImmutableArray<(string Assembly, string FullName)?> typeArguments)
        {
            // Both the open generic struct definition (e.g. `UnsafeQueue`1/ParallelWriter`) and
            // any struct type arguments have already been recorded in `_collected`.
            return genericType;
        }

        public (string Assembly, string FullName)? GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind)
        {
            if (_depth >= MaxRecursionDepth)
                return null;
            _depth++;
            try
            {
                return reader.GetTypeSpecification(handle).DecodeSignature(this, genericContext);
            }
            finally
            {
                _depth--;
            }
        }

        public (string Assembly, string FullName)? GetPointerType((string Assembly, string FullName)? elementType)
        {
            // Pointer element type was decoded before GetPointerType is invoked; pop if it was pushed.
            if (elementType.HasValue && _collected.Count > 0 && _collected[_collected.Count - 1] == elementType.Value)
                _collected.RemoveAt(_collected.Count - 1);
            return null;
        }

        public (string Assembly, string FullName)? GetPrimitiveType(PrimitiveTypeCode typeCode) => null;
        public (string Assembly, string FullName)? GetSZArrayType((string Assembly, string FullName)? elementType) => null;
        public (string Assembly, string FullName)? GetArrayType((string Assembly, string FullName)? elementType, ArrayShape shape) => null;
        public (string Assembly, string FullName)? GetByReferenceType((string Assembly, string FullName)? elementType) => null;
        public (string Assembly, string FullName)? GetPinnedType((string Assembly, string FullName)? elementType) => null;
        public (string Assembly, string FullName)? GetModifiedType((string Assembly, string FullName)? modifier, (string Assembly, string FullName)? unmodifiedType, bool isRequired) => unmodifiedType;
        public (string Assembly, string FullName)? GetFunctionPointerType(MethodSignature<(string Assembly, string FullName)?> signature) => null;
        public (string Assembly, string FullName)? GetGenericMethodParameter(object? genericContext, int index) => null;
        public (string Assembly, string FullName)? GetGenericTypeParameter(object? genericContext, int index) => null;
    }

    static bool IsSystemOrUnityEngineAssembly(string asmName)
    {
        return asmName.Equals("mscorlib", StringComparison.OrdinalIgnoreCase)
            || asmName.Equals("netstandard", StringComparison.OrdinalIgnoreCase)
            || asmName.Equals("System", StringComparison.OrdinalIgnoreCase)
            || asmName.StartsWith("System.", StringComparison.OrdinalIgnoreCase)
            || asmName.StartsWith("Microsoft.", StringComparison.OrdinalIgnoreCase)
            || asmName.StartsWith("Mono.", StringComparison.OrdinalIgnoreCase)
            || asmName.Equals("UnityEngine", StringComparison.OrdinalIgnoreCase)
            || asmName.StartsWith("UnityEngine.", StringComparison.OrdinalIgnoreCase)
            || asmName.StartsWith("Unity.", StringComparison.OrdinalIgnoreCase);
    }

    static bool IsExcludedSerializableBase(string? baseFull)
    {
        return baseFull == "System.MulticastDelegate"
            || baseFull == "System.Delegate"
            || baseFull == "System.Enum"
            || baseFull == "System.Attribute"
            || baseFull == "System.Exception";
    }

    static bool HasInteropGuidAttribute(MetadataReader reader, CustomAttributeHandleCollection attrs)
    {
        foreach (var h in attrs)
        {
            GetCustomAttributeNameAndNamespace(reader, h, out string? ns, out string? name);
            if (name == "GuidAttribute" && ns == "System.Runtime.InteropServices")
                return true;
        }
        return false;
    }

    static bool HasUnityPreserveAttribute(MetadataReader reader, CustomAttributeHandleCollection attrs, out bool hasRuntimeInit)
    {
        hasRuntimeInit = false;
        bool preserved = false;
        foreach (var h in attrs)
        {
            GetCustomAttributeNameAndNamespace(reader, h, out string? ns, out string? name);
            if (name == "PreserveAttribute"
                || name == "InjectAttribute"
                || name == "InjectLocalAttribute"
                || name == "InjectOptionalAttribute"
                || (ns == "UnityWeld.Binding" && (name == "BindingAttribute" || name == "AdapterAttribute" || name == "WeldContainerAttribute")))
            {
                preserved = true;
            }
            else if (name == "RuntimeInitializeOnLoadMethodAttribute")
            {
                preserved = true;
                hasRuntimeInit = true;
            }
        }
        return preserved;
    }

    static string? GetCustomAttributeSimpleName(MetadataReader reader, CustomAttributeHandle handle)
    {
        GetCustomAttributeNameAndNamespace(reader, handle, out _, out string? name);
        return name;
    }

    static void GetCustomAttributeNameAndNamespace(
        MetadataReader reader,
        CustomAttributeHandle handle,
        out string? ns,
        out string? name)
    {
        ns = null;
        name = null;
        var ctor = reader.GetCustomAttribute(handle).Constructor;
        if (ctor.Kind == HandleKind.MemberReference)
        {
            var parent = reader.GetMemberReference((MemberReferenceHandle)ctor).Parent;
            if (parent.Kind == HandleKind.TypeReference)
            {
                var tr = reader.GetTypeReference((TypeReferenceHandle)parent);
                ns = reader.GetString(tr.Namespace);
                name = reader.GetString(tr.Name);
            }
            else if (parent.Kind == HandleKind.TypeDefinition)
            {
                var td = reader.GetTypeDefinition((TypeDefinitionHandle)parent);
                ns = reader.GetString(td.Namespace);
                name = reader.GetString(td.Name);
            }
        }
        else if (ctor.Kind == HandleKind.MethodDefinition)
        {
            var decl = reader.GetMethodDefinition((MethodDefinitionHandle)ctor).GetDeclaringType();
            if (!decl.IsNil)
            {
                var td = reader.GetTypeDefinition(decl);
                ns = reader.GetString(td.Namespace);
                name = reader.GetString(td.Name);
            }
        }
    }

    static bool ResolveBaseTypeName(MetadataReader reader, EntityHandle baseType, out string? baseFull, out string? baseSimple)
    {
        baseFull = null;
        baseSimple = null;
        if (baseType.Kind == HandleKind.TypeReference)
        {
            var trHandle = (TypeReferenceHandle)baseType;
            baseSimple = reader.GetString(reader.GetTypeReference(trHandle).Name);
            baseFull = GetFullTypeRefName(reader, trHandle);
            return !string.IsNullOrEmpty(baseFull);
        }
        if (baseType.Kind == HandleKind.TypeDefinition)
        {
            var tdHandle = (TypeDefinitionHandle)baseType;
            baseFull = GetFullTypeName(reader, tdHandle);
            baseSimple = reader.GetString(reader.GetTypeDefinition(tdHandle).Name);
            return !string.IsNullOrEmpty(baseFull);
        }
        if (baseType.Kind == HandleKind.TypeSpecification)
        {
            try
            {
                var ts = reader.GetTypeSpecification((TypeSpecificationHandle)baseType);
                var blob = reader.GetBlobReader(ts.Signature);
                if (blob.RemainingBytes < 3) return false;
                if (blob.ReadSignatureTypeCode() != SignatureTypeCode.GenericTypeInstance)
                    return false;
                byte kind = blob.ReadByte(); // ELEMENT_TYPE_CLASS (0x12) or ELEMENT_TYPE_VALUETYPE (0x11)
                if (kind != 0x12 && kind != 0x11)
                    return false;
                var genericDef = blob.ReadTypeHandle();
                if (genericDef.Kind == HandleKind.TypeReference || genericDef.Kind == HandleKind.TypeDefinition)
                    return ResolveBaseTypeName(reader, genericDef, out baseFull, out baseSimple);
            }
            catch
            {
                return false;
            }
        }
        return false;
    }

    static string GetFullTypeRefName(MetadataReader reader, TypeReferenceHandle handle)
    {
        var tr = reader.GetTypeReference(handle);
        string name = reader.GetString(tr.Name);
        if (tr.ResolutionScope.Kind == HandleKind.TypeReference)
            return $"{GetFullTypeRefName(reader, (TypeReferenceHandle)tr.ResolutionScope)}/{name}";
        string ns = reader.GetString(tr.Namespace);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    static string GetFullTypeName(MetadataReader reader, TypeDefinitionHandle handle)
    {
        var td = reader.GetTypeDefinition(handle);
        string name = reader.GetString(td.Name);
        var declaring = td.GetDeclaringType();
        if (!declaring.IsNil)
            return $"{GetFullTypeName(reader, declaring)}/{name}";
        string ns = reader.GetString(td.Namespace);
        return string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
    }

    static string? ReadMetaGuid(string metaPath)
    {
        try
        {
            foreach (string line in File.ReadLines(metaPath))
            {
                string t = line.Trim();
                if (t.StartsWith("guid:", StringComparison.Ordinal))
                {
                    string g = t.Substring(5).Trim();
                    if (g.Length == 32) return g.ToLowerInvariant();
                }
            }
        }
        catch { }
        return null;
    }

    static void ConfigureHeadlessAssetBridge()
    {
        if (Native.IsReady) return;

        Resources.PackedFinder = (query, folder) =>
        {
            var found = new List<(string Guid, string Path)>();
            string q = (query ?? "").Replace('\\', '/').Trim('/');
            string prefix = string.IsNullOrEmpty(q) ? "" : q + "/";
            foreach (var assetPath in AssetDatabase.GetAllAssetPaths())
            {
                string norm = assetPath.Replace('\\', '/');
                int resIdx = norm.LastIndexOf("/Resources/", StringComparison.OrdinalIgnoreCase);
                if (resIdx < 0) continue;
                string tail = norm.Substring(resIdx + "/Resources/".Length);
                string ext = Path.GetExtension(tail);
                string resPath = string.IsNullOrEmpty(ext) ? tail : tail.Substring(0, tail.Length - ext.Length);
                bool match = !folder
                    ? string.Equals(resPath, q, StringComparison.OrdinalIgnoreCase)
                    : (string.IsNullOrEmpty(q)
                        || string.Equals(resPath, q, StringComparison.OrdinalIgnoreCase)
                        || resPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
                if (match)
                {
                    string guid = AssetDatabase.AssetPathToGUID(assetPath);
                    if (!string.IsNullOrEmpty(guid))
                        found.Add((guid, assetPath));
                }
            }
            return found;
        };

        AssetDatabaseRuntime.InfoOverride = guid =>
        {
            string relPath = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(relPath))
                throw new InvalidOperationException($"headless asset '{guid}' not found");
            string fullPath = AssetDatabase.FileOf(relPath);
            string ext = Path.GetExtension(fullPath).ToLowerInvariant();
            string? importerGuid = null;
            long importerFileId = 0;
            bool isDir = Directory.Exists(fullPath);
            string kind = isDir ? "folder" : ext switch
            {
                ".prefab" => "prefab",
                ".cs" => "script",
                ".asset" or ".mat" or ".anim" or ".controller" or ".overridecontroller" or ".guiskin"
                    or ".fontsettings" or ".shadervariants" or ".physicmaterial" or ".physicsmaterial"
                    or ".physicsmaterial2d" or ".rendertexture" or ".mixer" or ".mask" or ".cubemap"
                    or ".flare" or ".lighting" or ".terrainlayer" or ".playable" or ".signal"
                    or ".spriteatlas" or ".spriteatlasv2" or ".brush" or ".giparams" => "yaml",
                ".txt" or ".json" or ".bytes" or ".xml" or ".csv" or ".yaml" or ".yml" or ".hlsl" or ".cginc" or ".template" => "text",
                ".shader" => "shader",
                ".png" or ".jpg" or ".jpeg" or ".tga" or ".psd" or ".exr" => "texture",
                ".wav" or ".mp3" or ".ogg" => "audio",
                ".ttf" or ".otf" => "font",
                _ => "other",
            };
            if (!isDir && (kind == "other" || ScriptedImports.ForExtension(relPath) != null))
            {
                var metaScript = ReadMetaScriptedImporter(fullPath + ".meta");
                if (metaScript != null)
                {
                    kind = "scripted";
                    importerGuid = metaScript.Value.Guid;
                    importerFileId = metaScript.Value.FileId;
                }
                else if (ScriptedImports.ForExtension(relPath) != null)
                {
                    kind = "scripted";
                }
            }
            return new AssetDatabaseRuntime.AssetInfo
            {
                Guid = guid,
                Path = relPath,
                File = fullPath,
                Kind = kind,
                Importer = importerGuid,
                ImporterFileId = importerFileId != 0 ? importerFileId : 11500000,
            };
        };

        Native.DocumentLoaderOverride = key =>
        {
            if (string.IsNullOrEmpty(key)) return null;
            if (key.StartsWith("meta:", StringComparison.Ordinal))
            {
                string metaGuid = key.Substring(5);
                string metaRel = AssetDatabase.GUIDToAssetPath(metaGuid);
                if (string.IsNullOrEmpty(metaRel)) return new List<YDocument>();
                string metaFull = AssetDatabase.FileOf(metaRel) + ".meta";
                return ParseMetaImporterDocumentOffline(metaFull, metaRel);
            }
            string clean = key.StartsWith("raw:", StringComparison.Ordinal) ? key.Substring(4) : key;
            string relPath = clean.Contains('/') ? clean : AssetDatabase.GUIDToAssetPath(clean);
            if (string.IsNullOrEmpty(relPath)) return null;
            string fullPath = AssetDatabase.FileOf(relPath);
            if (!File.Exists(fullPath)) return null;
            return ParseUnityYamlDocumentsOffline(fullPath);
        };

        AssetDatabaseRuntime.Importers["text"] = info =>
        {
            string name = Path.GetFileNameWithoutExtension(info.Path);
            long size = File.Exists(info.File) ? new FileInfo(info.File).Length : 0;
            var asset = File.Exists(info.File)
                ? new TextAsset(info.File, name, size)
                : new TextAsset("") { name = name };
            asset.IsPersistentAsset = true;
            var lf = new LoadedFile { MainObject = asset };
            lf.Objects[4900000] = asset;
            return lf;
        };
        AssetDatabaseRuntime.Importers["script"] = info =>
        {
            string name = Path.GetFileNameWithoutExtension(info.Path);
            var script = new MonoScript { name = name };
            script.IsPersistentAsset = true;
            var lf = new LoadedFile { MainObject = script };
            lf.Objects[11500000] = script;
            return lf;
        };
    }

    static (string Guid, long FileId)? ReadMetaScriptedImporter(string metaPath)
    {
        if (!File.Exists(metaPath)) return null;
        try
        {
            var top = UnityYamlText.ParseTopLevel(File.ReadAllText(metaPath)).ToNode();
            if (top?.Kind != YKind.Map) return null;
            var si = top["ScriptedImporter"];
            if (si?.Kind != YKind.Map) return null;
            var script = si["script"];
            if (script?.Kind == YKind.Map)
            {
                string? g = script["guid"]?.Scalar;
                if (!string.IsNullOrEmpty(g))
                {
                    long.TryParse(script["fileID"]?.Scalar, out long fid);
                    return (g.ToLowerInvariant(), fid);
                }
            }
        }
        catch { }
        return null;
    }

    static List<YDocument> ParseMetaImporterDocumentOffline(string metaPath, string assetRelPath)
    {
        var docs = new List<YDocument>();
        if (!File.Exists(metaPath)) return docs;
        try
        {
            var top = UnityYamlText.ParseTopLevel(File.ReadAllText(metaPath)).ToNode();
            if (top != null && top.Kind == YKind.Map && top.Keys != null)
            {
                for (int i = 0; i < top.Keys.Length; i++)
                {
                    string k = top.Keys[i];
                    if (k == "fileFormatVersion" || k == "guid" || k == "folderAsset" || k == "timeCreated" || k == "licenseType" || k == "labels")
                        continue;
                    if (top.Values[i] != null && top.Values[i].Kind == YKind.Map)
                    {
                        docs.Add(new YDocument
                        {
                            ClassId = 0,
                            FileId = 0,
                            TypeName = k,
                            Body = top.Values[i],
                        });
                        return docs;
                    }
                }
            }
        }
        catch { }
        string fallback = AssetDatabase.ImporterOf(assetRelPath) ?? "DefaultImporter";
        docs.Add(new YDocument
        {
            ClassId = 0,
            FileId = 0,
            TypeName = fallback,
            Body = new YNode { Kind = YKind.Map, Keys = Array.Empty<string>(), Values = Array.Empty<YNode>() },
        });
        return docs;
    }

    static List<YDocument> ParseUnityYamlDocumentsOffline(string filePath)
    {
        var docs = new List<YDocument>();
        string text;
        try { text = File.ReadAllText(filePath); }
        catch { return docs; }

        int pos = 0;
        int len = text.Length;
        while (pos < len)
        {
            int hdr = text.IndexOf("--- !u!", pos, StringComparison.Ordinal);
            if (hdr < 0) break;
            int lineEnd = text.IndexOf('\n', hdr);
            if (lineEnd < 0) lineEnd = len;
            string headerLine = text.Substring(hdr + 7, lineEnd - (hdr + 7)).Trim();
            int nextHdr = text.IndexOf("\n--- !u!", lineEnd, StringComparison.Ordinal);
            int bodyEnd = nextHdr < 0 ? len : nextHdr + 1;
            string bodyText = text.Substring(lineEnd, bodyEnd - lineEnd).TrimStart('\r', '\n');
            pos = bodyEnd;

            int amp = headerLine.IndexOf('&');
            if (amp < 0) continue;
            if (!int.TryParse(headerLine.Substring(0, amp).Trim(), out int classId)) continue;
            string fidStr = headerLine.Substring(amp + 1).Trim();
            bool stripped = fidStr.EndsWith("stripped", StringComparison.Ordinal);
            if (stripped) fidStr = fidStr.Substring(0, fidStr.Length - "stripped".Length).Trim();
            if (!long.TryParse(fidStr, out long fileId)) continue;

            try
            {
                var parsed = UnityYamlText.ParseTopLevel(bodyText);
                var node = parsed.ToNode();
                if (node != null && node.Kind == YKind.Map && node.Keys != null && node.Keys.Length > 0)
                {
                    docs.Add(new YDocument
                    {
                        ClassId = classId,
                        FileId = fileId,
                        Stripped = stripped,
                        TypeName = node.Keys[0],
                        Body = node.Values[0],
                    });
                }
            }
            catch
            {
                // Skip non-YAML or binary documents gracefully.
            }
        }
        return docs;
    }
}
