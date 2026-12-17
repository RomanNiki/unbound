using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace Unbound.Host;

internal sealed class InstallEditorShimsRequest
{
    public string Release { get; set; } = "";
    public string FacadeDir { get; set; } = "";
    public string UnityDataPath { get; set; } = "";
    public List<string> SearchDirectories { get; set; } = new();
}

internal sealed class ConfigureBuildSessionRequest
{
    public string WorkingDirectory { get; set; } = "";
    public string ProjectPath { get; set; } = "";
    public string ProductName { get; set; } = "";
    public string CompanyName { get; set; } = "";
    public string Identifier { get; set; } = "";
    public string BundleVersion { get; set; } = "";
    public string TargetGroup { get; set; } = "";
    public List<string> ScriptingDefines { get; set; } = new();
    public Dictionary<string, List<string>> ScriptingDefinesByGroup { get; set; } = new();
    public List<EditorSceneConfig> EditorScenes { get; set; } = new();
    public Dictionary<string, AssetRefConfig> ConfigObjects { get; set; } = new();
    public Dictionary<string, Dictionary<string, BuiltinConfig>> Builtins { get; set; } = new();
    public int ActiveBuildTarget { get; set; }
    public bool Development { get; set; }
    public string? LocationPathName { get; set; }
    public List<string> CommandLineArgs { get; set; } = new();
    public bool RunInitializeOnLoad { get; set; } = true;
}

internal sealed class ConfigureBuildSessionResponse
{
    public bool HasBuildPlayerHandler { get; set; }
    public bool HasGetBuildPlayerOptionsHandler { get; set; }
}

internal sealed class ExecuteMethodRequest
{
    public string MethodName { get; set; } = "";
    public string WorkingDirectory { get; set; } = "";
    public int TimeoutMs { get; set; } = 300_000;
}

internal sealed class RunBuildPlayerHandlerRequest
{
    public int Target { get; set; }
    public int TargetGroup { get; set; }
    public int Subtarget { get; set; }
    public string LocationPathName { get; set; } = "";
    public string AssetBundleManifestPath { get; set; } = "";
    public List<string> Scenes { get; set; } = new();
    public int Options { get; set; }
    public List<string> ExtraScriptingDefines { get; set; } = new();
    public string WorkingDirectory { get; set; } = "";
    public int TimeoutMs { get; set; } = 300_000;
}

internal sealed class BuildPipelineExecutionResponse
{
    public bool Handled { get; set; }
    public bool QuitRequested { get; set; }
    public int ExitCode { get; set; }
    public int BuildInvokedCount { get; set; }
    public bool LastBuildSucceeded { get; set; }
    public string? LastOutputPath { get; set; }
    public string? LastErrorSummary { get; set; }
}

internal sealed class NativeBuildPlayerRequest
{
    public string[] Scenes { get; set; } = Array.Empty<string>();
    public string LocationPathName { get; set; } = "";
    public string AssetBundleManifestPath { get; set; } = "";
    public int TargetGroup { get; set; }
    public int Target { get; set; }
    public int Subtarget { get; set; }
    public int Options { get; set; }
    public string[] ExtraScriptingDefines { get; set; } = Array.Empty<string>();
}

internal sealed class NativeBuildPlayerResponse
{
    public bool Succeeded { get; set; }
    public bool Cancelled { get; set; }
    public string OutputPath { get; set; } = "";
    public ulong TotalSize { get; set; }
    public double ElapsedMs { get; set; }
    public int TotalErrors { get; set; }
    public int TotalWarnings { get; set; }
    public string? ErrorSummary { get; set; }
    public string FileRole { get; set; } = "Player";
}

/// <summary>
/// Hosts Unity-parity <c>--execute-method</c>, <see cref="BuildPlayerWindow"/> custom build
/// handlers, and the native callback bridge for <see cref="BuildPipeline.BuildPlayer(BuildPlayerOptions)"/>.
/// </summary>
public static unsafe class BuildPipelineHost
{
    static delegate* unmanaged<void*, byte*, int, byte**, int*, int> s_NativeBuildInvoke;
    static delegate* unmanaged<byte*, void> s_NativeBuildFree;
    static void* s_NativeBuildContext;
    static string s_SessionWorkingDirectory = "";

    /// <summary>Registers (or clears when <paramref name="invokeFn"/> is null) the native Rust
    /// builder callback invoked when C# calls <see cref="BuildPipeline.BuildPlayer(BuildPlayerOptions)"/>.</summary>
    [UnmanagedCallersOnly]
    public static int SetBuildPlayerCallback(void* invokeFn, void* freeFn, void* context)
    {
        s_NativeBuildInvoke = (delegate* unmanaged<void*, byte*, int, byte**, int*, int>)invokeFn;
        s_NativeBuildFree = (delegate* unmanaged<byte*, void>)freeFn;
        s_NativeBuildContext = context;
        BuildPipeline.s_NativeBuildPlayer = invokeFn != null ? InvokeNativeBuildPlayer : null;
        return 0;
    }

    /// <summary>Installs the Editor image rewrite pipeline (<see cref="FrameworkShims"/>,
    /// <see cref="AccessChecks"/>, <see cref="NativeCallbacks"/>, <see cref="ModuleNestedTypes"/>,
    /// <see cref="NumberFormatShims"/>) before <c>prepare-build-callbacks</c> loads Editor
    /// assemblies so <c>Environment.GetCommandLineArgs()</c>, <c>Type.GetType("..., UnityEditor.dll")</c>,
    /// and internal access checks match Unity's Editor runtime.</summary>
    internal static void InstallEditorBuildShims(InstallEditorShimsRequest req)
    {
        if (!string.IsNullOrEmpty(req.Release))
            ProjectInfo.UnityVersion = req.Release;
        if (!string.IsNullOrEmpty(req.UnityDataPath))
            UnityEditor.UnityInstallInfo.DataPath = req.UnityDataPath;
        if (!string.IsNullOrEmpty(req.FacadeDir))
            Unbound.MonoTypeNames.FacadeDir = req.FacadeDir;

        var dirs = new List<string>();
        string? engineDir = Path.GetDirectoryName(typeof(UnityEngine.Object).Assembly.Location);
        if (!string.IsNullOrEmpty(engineDir) && Directory.Exists(engineDir))
            dirs.Add(engineDir);
        if (!string.IsNullOrEmpty(req.FacadeDir) && Directory.Exists(req.FacadeDir))
            dirs.Add(req.FacadeDir);
        if (req.SearchDirectories != null)
        {
            foreach (var d in req.SearchDirectories)
            {
                if (!string.IsNullOrEmpty(d) && Directory.Exists(d))
                    dirs.Add(d);
            }
        }
        dirs.Add(RuntimeEnvironment.GetRuntimeDirectory());

        AccessChecks.SetSearchDirectories(
            dirs.Distinct(StringComparer.Ordinal),
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase));

        Game.InstallImageFilter(req.FacadeDir ?? "");
    }

    internal static ConfigureBuildSessionResponse ConfigureSession(ConfigureBuildSessionRequest req)
    {
        s_SessionWorkingDirectory = !string.IsNullOrEmpty(req.WorkingDirectory) && Directory.Exists(req.WorkingDirectory)
            ? req.WorkingDirectory
            : req.ProjectPath;
        if (!string.IsNullOrEmpty(s_SessionWorkingDirectory))
        {
            ProjectInfo.ProjectPath = s_SessionWorkingDirectory;
            ProjectInfo.AssetsPath = Path.Combine(s_SessionWorkingDirectory, "Assets");
        }
        if (!string.IsNullOrEmpty(req.ProjectPath))
            ProjectInfo.ProjectRootPath = req.ProjectPath;

        if (req.CommandLineArgs != null && req.CommandLineArgs.Count > 0)
        {
            Unbound.EditorProcess.s_CommandLine = req.CommandLineArgs.ToArray();
            if (req.CommandLineArgs.Any(a => string.Equals(a, "-batchmode", StringComparison.OrdinalIgnoreCase)))
                Application.s_BatchMode = true;
        }
        Entry.InstallPlayerScriptCompiler();

        if (!string.IsNullOrEmpty(req.ProductName))
            ProjectInfo.ProductName = req.ProductName;
        if (!string.IsNullOrEmpty(req.CompanyName))
            ProjectInfo.CompanyName = req.CompanyName;
        if (!string.IsNullOrEmpty(req.Identifier))
            ProjectInfo.Identifier = req.Identifier;
        if (!string.IsNullOrEmpty(req.BundleVersion))
            ProjectInfo.BundleVersion = req.BundleVersion;
        if (req.ScriptingDefines != null && req.ScriptingDefines.Count > 0)
            ProjectInfo.Defines = req.ScriptingDefines.ToArray();
        if (req.ScriptingDefinesByGroup != null && req.ScriptingDefinesByGroup.Count > 0)
            ProjectInfo.DefinesByGroup = req.ScriptingDefinesByGroup.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal);

        if (req.ActiveBuildTarget != 0)
        {
            var target = (BuildTarget)req.ActiveBuildTarget;
            EditorUserBuildSettingsInfo.ActiveBuildTarget = target;
            EditorUserBuildSettingsInfo.ActiveGroup = BuildPipeline.GetBuildTargetGroup(target);
            EditorUserBuildSettings.selectedBuildTargetGroup = EditorUserBuildSettingsInfo.ActiveGroup;
            if (!string.IsNullOrEmpty(req.LocationPathName))
                EditorUserBuildSettings.SetBuildLocation(target, req.LocationPathName);
        }
        else if (!string.IsNullOrEmpty(req.TargetGroup))
        {
            EditorUserBuildSettingsInfo.SetTargetGroup(req.TargetGroup);
        }
        PlayerSettings.RefreshApplicationIdentifier();

        EditorUserBuildSettingsInfo.AllowHeadlessTargetSwitch = true;
        EditorUserBuildSettings.development = req.Development;
        if ((req.EditorScenes != null && req.EditorScenes.Count > 0)
            || (req.ConfigObjects != null && req.ConfigObjects.Count > 0))
        {
            EditorBuildSettings.Configure(
                (req.EditorScenes ?? new List<EditorSceneConfig>()).Select(s =>
                    new EditorBuildSettingsScene(s.Path, s.Enabled) { guid = new GUID(s.Guid) }),
                (req.ConfigObjects ?? new Dictionary<string, AssetRefConfig>()).ToDictionary(
                    p => p.Key,
                    p => (p.Value.Guid, p.Value.FileId)));
        }
        else
        {
            EditorBuildSettings.Reset();
        }
        Game.ApplyBuiltinResources(req.Builtins);

        EnsureTempDirectory(s_SessionWorkingDirectory);
        EnsureTempDirectory(ProjectInfo.ProjectPath);

        if (req.RunInitializeOnLoad)
        {
            RunInWorkingDirectory(s_SessionWorkingDirectory, () =>
            {
                int prevMainThread = PlayerLoopDriver.SetMainThreadToCurrent();
                var prevSync = SynchronizationContext.Current;
                SynchronizationContext.SetSynchronizationContext(MainThreadContext.Instance);
                try
                {
                    EditorInitialization.RunHeadlessInitializeOnLoad();
                    // Drain [InitializeOnLoad] delayCall entries before snapshotting baseline
                    // EditorApplication.update listeners so package background listeners registered
                    // via delayCall are already present before any build action starts.
                    for (int pass = 0; pass < 32 && EditorApplication.delayCall != null && !PlayerLoopDriver.QuitRequested; pass++)
                    {
                        EditorApplication.RunDelayCallbacksNow();
                        MainThreadContext.Instance.RunPending();
                    }
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(prevSync);
                    PlayerLoopDriver.RestoreMainThreadId(prevMainThread);
                }
            });
        }

        return new ConfigureBuildSessionResponse
        {
            HasBuildPlayerHandler = BuildPlayerWindow.HasBuildPlayerHandler,
            HasGetBuildPlayerOptionsHandler = BuildPlayerWindow.HasGetBuildPlayerOptionsHandler,
        };
    }

    internal static BuildPipelineExecutionResponse ExecuteMethod(ExecuteMethodRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.MethodName))
            throw new ArgumentException("execute-method name must not be empty");

        var method = ResolveStaticMethod(req.MethodName);
        var parameters = method.GetParameters();
        var invokeArgs = parameters.Length == 0
            ? Array.Empty<object?>()
            : parameters.Select(p => p.HasDefaultValue ? p.DefaultValue : null).ToArray();

        string workDir = ResolveWorkDir(req.WorkingDirectory);
        int timeoutMs = ResolveTimeoutMs(req.TimeoutMs);

        return RunPipelineAction(workDir, timeoutMs, method.DeclaringType?.Assembly, () =>
        {
            try
            {
                method.Invoke(null, invokeArgs);
            }
            catch (TargetInvocationException tie) when (tie.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            }
        });
    }

    internal static BuildPipelineExecutionResponse RunBuildPlayerHandler(RunBuildPlayerHandlerRequest req)
    {
        if (!BuildPlayerWindow.HasBuildPlayerHandler && !BuildPlayerWindow.HasGetBuildPlayerOptionsHandler)
            return new BuildPipelineExecutionResponse { Handled = false };

        var target = req.Target != 0 ? (BuildTarget)req.Target : EditorUserBuildSettings.activeBuildTarget;
        var targetGroup = req.TargetGroup != 0
            ? (BuildTargetGroup)req.TargetGroup
            : BuildPipeline.GetBuildTargetGroup(target);
        var opts = new BuildPlayerOptions
        {
            target = target,
            targetGroup = targetGroup,
            subtarget = req.Subtarget,
            locationPathName = req.LocationPathName ?? string.Empty,
            assetBundleManifestPath = req.AssetBundleManifestPath ?? string.Empty,
            scenes = req.Scenes?.ToArray() ?? Array.Empty<string>(),
            options = (BuildOptions)req.Options,
            extraScriptingDefines = req.ExtraScriptingDefines?.ToArray() ?? Array.Empty<string>(),
        };

        string workDir = ResolveWorkDir(req.WorkingDirectory);
        int timeoutMs = ResolveTimeoutMs(req.TimeoutMs);

        var resp = RunPipelineAction(workDir, timeoutMs, BuildPlayerWindow.RegisteredHandlerAssembly, () =>
        {
            BuildPlayerWindow.InvokeBuildPlayerHandler(opts);
        });
        resp.Handled = true;
        return resp;
    }

    static BuildPipelineExecutionResponse RunPipelineAction(string workDir, int timeoutMs, Assembly? entryAssembly, Action action)
    {
        PlayerLoopDriver.ResetQuitState();
        BuildPipeline.ResetBuildInvocationTracking();
        EnsureTempDirectory(workDir);

        RunInWorkingDirectory(workDir, () =>
        {
            int prevMainThread = PlayerLoopDriver.SetMainThreadToCurrent();
            var prevSync = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(MainThreadContext.Instance);
            try
            {
                Unbound.Editor.EditorSession.AsEditMode(() =>
                {
                    var beforeUpdate = SnapshotUpdateDelegates();
                    var beforeDelay = SnapshotDelayDelegates();
                    action();
                    PumpEditorPipeline(beforeUpdate, beforeDelay, entryAssembly, timeoutMs);
                });
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevSync);
                PlayerLoopDriver.RestoreMainThreadId(prevMainThread);
            }
        });

        var lastReport = BuildPipeline.s_LastBuildReport;
        return new BuildPipelineExecutionResponse
        {
            Handled = true,
            QuitRequested = PlayerLoopDriver.QuitRequested,
            ExitCode = PlayerLoopDriver.QuitRequested ? PlayerLoopDriver.ExitCode : 0,
            BuildInvokedCount = BuildPipeline.s_BuildInvocationCount,
            LastBuildSucceeded = lastReport != null && lastReport.summary.result == BuildResult.Succeeded,
            LastOutputPath = lastReport?.summary.outputPath,
            LastErrorSummary = lastReport?.SummarizeErrors(),
        };
    }

    static void PumpEditorPipeline(HashSet<Delegate> beforeUpdate, HashSet<Delegate> beforeDelay, Assembly? entryAssembly, int timeoutMs)
    {
        // Track delegates added directly by the invoked method/handler plus follow-up delayCall
        // chains and swapped update stages belonging to the pipeline's own assembly(ies). Permanent
        // EditorApplication.update listeners from unrelated packages (including ones attached
        // lazily during AssetDatabase.Refresh() or postprocess callbacks) are never captured, so
        // the pump exits cleanly as soon as the build pipeline itself finishes and unsubscribes.
        var driverDelegates = new HashSet<Delegate>();
        var driverAssemblies = new HashSet<Assembly>();
        if (entryAssembly != null)
            driverAssemblies.Add(entryAssembly);

        CaptureNewDelegates(beforeUpdate, driverDelegates, driverAssemblies, restrictToAssemblies: false);
        CollectDelayAssemblies(beforeDelay, driverAssemblies);

        var sw = Stopwatch.StartNew();
        long buildMsBaseline = BuildPipeline.s_BuildPlayerElapsedMs;

        // If the invoked method only scheduled an EditorApplication.delayCall (no immediate
        // EditorApplication.update subscription), run one tick to execute that delayCall and
        // capture any pipeline update driver it subscribes.
        if (driverDelegates.Count == 0 && HasNewDelayDelegates(beforeDelay, driverAssemblies, restrictToAssemblies: false) && !PlayerLoopDriver.QuitRequested)
        {
            var preDelayTick = SnapshotUpdateDelegates();
            EditorApplication.RunEditorCallbacksNow();
            MainThreadContext.Instance.RunPending();
            CaptureNewDelegates(preDelayTick, driverDelegates, driverAssemblies, restrictToAssemblies: true);
        }

        while (!PlayerLoopDriver.QuitRequested)
        {
            MainThreadContext.Instance.RunPending();
            CaptureNewDelegates(beforeUpdate, driverDelegates, driverAssemblies, restrictToAssemblies: true);
            if (!HasAnySubscribed(driverDelegates)
                && !HasNewDelayDelegates(beforeDelay, driverAssemblies, restrictToAssemblies: true))
            {
                break;
            }

            long nonBuildElapsedMs = sw.ElapsedMilliseconds - Math.Max(0, BuildPipeline.s_BuildPlayerElapsedMs - buildMsBaseline);
            if (nonBuildElapsedMs > timeoutMs)
                throw new TimeoutException(
                    $"Custom build pipeline timed out after {timeoutMs} ms while waiting for EditorApplication.update callbacks to finish.");

            EditorApplication.RunEditorCallbacksNow();
            MainThreadContext.Instance.RunPending();
            CaptureNewDelegates(beforeUpdate, driverDelegates, driverAssemblies, restrictToAssemblies: true);

            if (!PlayerLoopDriver.QuitRequested
                && (HasAnySubscribed(driverDelegates)
                    || HasNewDelayDelegates(beforeDelay, driverAssemblies, restrictToAssemblies: true)))
            {
                Thread.Sleep(5);
            }
        }
    }

    static HashSet<Delegate> SnapshotUpdateDelegates()
    {
        var set = new HashSet<Delegate>();
        var current = EditorApplication.update;
        if (current != null)
        {
            foreach (var d in Delegate.EnumerateInvocationList(current))
                set.Add(d);
        }
        return set;
    }

    static HashSet<Delegate> SnapshotDelayDelegates()
    {
        var set = new HashSet<Delegate>();
        var current = EditorApplication.delayCall;
        if (current != null)
        {
            foreach (var d in Delegate.EnumerateInvocationList(current))
                set.Add(d);
        }
        return set;
    }

    static void CollectDelayAssemblies(HashSet<Delegate> baseline, HashSet<Assembly> driverAssemblies)
    {
        var current = EditorApplication.delayCall;
        if (current == null) return;
        foreach (var d in Delegate.EnumerateInvocationList(current))
        {
            if (!baseline.Contains(d) && d.Method.DeclaringType?.Assembly is { } asm)
                driverAssemblies.Add(asm);
        }
    }

    static bool HasNewDelayDelegates(HashSet<Delegate> baseline, HashSet<Assembly> driverAssemblies, bool restrictToAssemblies)
    {
        var current = EditorApplication.delayCall;
        if (current == null) return false;
        foreach (var d in Delegate.EnumerateInvocationList(current))
        {
            if (baseline.Contains(d)) continue;
            if (!restrictToAssemblies
                || (d.Method.DeclaringType?.Assembly is { } asm && driverAssemblies.Contains(asm)))
            {
                return true;
            }
        }
        return false;
    }

    static void CaptureNewDelegates(HashSet<Delegate> baseline, HashSet<Delegate> target, HashSet<Assembly> driverAssemblies, bool restrictToAssemblies)
    {
        var current = EditorApplication.update;
        if (current == null) return;
        foreach (var d in Delegate.EnumerateInvocationList(current))
        {
            if (baseline.Contains(d)) continue;
            var asm = d.Method.DeclaringType?.Assembly;
            if (!restrictToAssemblies)
            {
                target.Add(d);
                if (asm != null) driverAssemblies.Add(asm);
            }
            else if (asm != null && driverAssemblies.Contains(asm))
            {
                target.Add(d);
            }
        }
    }

    static bool HasAnySubscribed(HashSet<Delegate> tracked)
    {
        if (tracked.Count == 0) return false;
        var current = EditorApplication.update;
        if (current == null) return false;
        foreach (var d in Delegate.EnumerateInvocationList(current))
        {
            if (tracked.Contains(d))
                return true;
        }
        return false;
    }

    /// <summary>Resolves a Unity <c>-executeMethod</c> spec (<c>Namespace.Type.Method</c> or
    /// <c>Type.Method</c>, including nested types) across loaded game/editor assemblies.</summary>
    internal static MethodInfo ResolveStaticMethod(string spec)
    {
        string trimmed = spec.Trim();
        int lastDot = trimmed.LastIndexOf('.');
        if (lastDot <= 0 || lastDot >= trimmed.Length - 1)
            throw new ArgumentException(
                $"Invalid --execute-method `{spec}`: expected `Type.Method` or `Namespace.Type.Method`.");

        string typeSpec = trimmed.Substring(0, lastDot);
        string methodName = trimmed.Substring(lastDot + 1);

        var assemblies = CollectSearchAssemblies();
        Type? resolvedType = FindType(assemblies, typeSpec);
        if (resolvedType == null)
            throw new InvalidOperationException(
                $"Could not find type `{typeSpec}` for --execute-method `{spec}` across {assemblies.Count} loaded assembly(s).");

        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly;
        MethodInfo? fallbackNonStatic = null;
        MethodInfo? fallbackWithRequiredParams = null;

        for (Type? cur = resolvedType; cur != null; cur = cur.BaseType)
        {
            foreach (var candidate in cur.GetMethods(flags))
            {
                if (!string.Equals(candidate.Name, methodName, StringComparison.Ordinal))
                    continue;
                if (candidate.IsGenericMethodDefinition)
                    continue;
                var ps = candidate.GetParameters();
                if (ps.Length == 0 || ps.All(p => p.IsOptional))
                    return candidate;
                fallbackWithRequiredParams ??= candidate;
            }
            if (fallbackNonStatic == null)
            {
                foreach (var inst in cur.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    if (string.Equals(inst.Name, methodName, StringComparison.Ordinal))
                    {
                        fallbackNonStatic = inst;
                        break;
                    }
                }
            }
        }

        if (fallbackWithRequiredParams != null)
            throw new InvalidOperationException(
                $"Method `{spec}` requires parameters and cannot be invoked by --execute-method (expected a parameterless static method).");
        if (fallbackNonStatic != null)
            throw new InvalidOperationException(
                $"Method `{spec}` is an instance method; --execute-method requires a static method.");
        throw new InvalidOperationException(
            $"Could not find static method `{methodName}` on type `{resolvedType.FullName}` for --execute-method `{spec}`.");
    }

    static List<Assembly> CollectSearchAssemblies()
    {
        var result = new List<Assembly>();
        var seen = new HashSet<Assembly>();
        foreach (var asm in GameDomain.Assemblies())
            if (seen.Add(asm)) result.Add(asm);
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            if (seen.Add(asm)) result.Add(asm);
        return result;
    }

    static Type? FindType(List<Assembly> assemblies, string typeSpec)
    {
        // Try exact FullName first, then iteratively convert trailing '.' to '+' to support
        // nested types written in dot syntax (`Namespace.Outer.Inner.Method`).
        string candidate = typeSpec;
        while (true)
        {
            foreach (var asm in assemblies)
            {
                var found = asm.GetType(candidate, throwOnError: false, ignoreCase: false);
                if (found != null) return found;
            }
            int dot = candidate.LastIndexOf('.');
            if (dot <= 0) break;
            candidate = candidate.Substring(0, dot) + "+" + candidate.Substring(dot + 1);
        }
        return null;
    }

    static BuildReport InvokeNativeBuildPlayer(BuildPlayerOptions options)
    {
        var startedAt = DateTime.UtcNow;
        var invokeFn = s_NativeBuildInvoke;
        var freeFn = s_NativeBuildFree;
        var nativeCtx = s_NativeBuildContext;
        if (invokeFn == null || freeFn == null || nativeCtx == null)
        {
            var errSummary = BuildSummary.Create(
                platform: options.target,
                platformGroup: options.targetGroup,
                outputPath: options.locationPathName ?? string.Empty,
                options: options.options,
                result: BuildResult.Failed,
                totalSize: 0,
                totalTime: TimeSpan.Zero,
                startedAt: startedAt,
                totalErrors: 1);
            return BuildReport.Create(errSummary, Array.Empty<BuildFile>(), "Native build callback is not registered.");
        }

        var req = new NativeBuildPlayerRequest
        {
            Scenes = options.scenes ?? Array.Empty<string>(),
            LocationPathName = options.locationPathName ?? string.Empty,
            AssetBundleManifestPath = options.assetBundleManifestPath ?? string.Empty,
            TargetGroup = (int)options.targetGroup,
            Target = (int)options.target,
            Subtarget = options.subtarget,
            Options = (int)options.options,
            ExtraScriptingDefines = options.extraScriptingDefines ?? Array.Empty<string>(),
        };

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(req, Entry.Json);
        byte* respPtr = null;
        int respLen = 0;
        int status;
        fixed (byte* reqPtr = payload)
        {
            status = invokeFn(nativeCtx, reqPtr, payload.Length, &respPtr, &respLen);
        }

        string responseText = "";
        try
        {
            if (respPtr != null && respLen > 0)
                responseText = Encoding.UTF8.GetString(respPtr, respLen);
        }
        finally
        {
            if (respPtr != null)
                freeFn(respPtr);
        }

        if (status != 0)
        {
            string err = string.IsNullOrEmpty(responseText)
                ? $"Native player build failed with status {status}."
                : responseText;
            Debug.LogError(err);
            var elapsedFail = DateTime.UtcNow - startedAt;
            var failSummary = BuildSummary.Create(
                platform: options.target,
                platformGroup: options.targetGroup,
                outputPath: options.locationPathName ?? string.Empty,
                options: options.options,
                result: BuildResult.Failed,
                totalSize: 0,
                totalTime: elapsedFail < TimeSpan.Zero ? TimeSpan.Zero : elapsedFail,
                startedAt: startedAt,
                totalErrors: 1);
            return BuildReport.Create(failSummary, Array.Empty<BuildFile>(), err);
        }

        var nativeResp = JsonSerializer.Deserialize<NativeBuildPlayerResponse>(responseText, Entry.Json)
            ?? new NativeBuildPlayerResponse { Succeeded = false, ErrorSummary = "Empty native build response." };

        var result = nativeResp.Cancelled
            ? BuildResult.Cancelled
            : (nativeResp.Succeeded ? BuildResult.Succeeded : BuildResult.Failed);
        var elapsed = nativeResp.ElapsedMs > 0
            ? TimeSpan.FromMilliseconds(nativeResp.ElapsedMs)
            : (DateTime.UtcNow - startedAt);
        string outputPath = !string.IsNullOrEmpty(nativeResp.OutputPath)
            ? nativeResp.OutputPath
            : (options.locationPathName ?? string.Empty);

        var summary = BuildSummary.Create(
            platform: options.target,
            platformGroup: options.targetGroup,
            outputPath: outputPath,
            options: options.options,
            result: result,
            totalSize: nativeResp.TotalSize,
            totalTime: elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed,
            startedAt: startedAt,
            totalErrors: nativeResp.TotalErrors,
            totalWarnings: nativeResp.TotalWarnings);

        BuildFile[] files = !string.IsNullOrEmpty(outputPath) && result == BuildResult.Succeeded
            ? new[] { new BuildFile(1, outputPath, nativeResp.FileRole ?? "Player", nativeResp.TotalSize) }
            : Array.Empty<BuildFile>();

        return BuildReport.Create(summary, files, nativeResp.ErrorSummary);
    }

    static string ResolveWorkDir(string requested)
    {
        if (!string.IsNullOrEmpty(requested) && Directory.Exists(requested))
            return requested;
        if (!string.IsNullOrEmpty(s_SessionWorkingDirectory) && Directory.Exists(s_SessionWorkingDirectory))
            return s_SessionWorkingDirectory;
        return ProjectInfo.ProjectPath;
    }

    static int ResolveTimeoutMs(int requestedMs)
    {
        var env = Environment.GetEnvironmentVariable("UNBOUND_EXECUTE_METHOD_TIMEOUT_SECS");
        if (!string.IsNullOrEmpty(env) && int.TryParse(env, out int secs) && secs > 0)
            return secs * 1000;
        return requestedMs > 0 ? requestedMs : 300_000;
    }

    static void EnsureTempDirectory(string dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        try
        {
            string tempDir = Path.Combine(dir, "Temp");
            if (!Directory.Exists(tempDir))
                Directory.CreateDirectory(tempDir);
        }
        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
        {
            // Ignore read-only directories.
        }
    }

    static void RunInWorkingDirectory(string workDir, Action action)
    {
        string prevCwd = Directory.GetCurrentDirectory();
        bool changed = !string.IsNullOrEmpty(workDir) && Directory.Exists(workDir);
        if (changed) Directory.SetCurrentDirectory(workDir);
        try
        {
            action();
        }
        finally
        {
            if (changed && Directory.Exists(prevCwd))
                Directory.SetCurrentDirectory(prevCwd);
        }
    }
}
