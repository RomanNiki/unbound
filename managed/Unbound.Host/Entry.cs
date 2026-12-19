using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Unbound.ApiTools;
using Unbound.Compiler;

namespace Unbound.Host;

/// <summary>
/// The native entry points the Rust host calls. Control calls go through <see cref="Call"/>:
/// a method name and a JSON request in, a JSON response out. Per-frame calls get dedicated
/// function pointers of their own.
/// </summary>
public static unsafe class Entry
{
    internal static readonly CompilerService Compiler = new();

    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Wires <see cref="UnityEditor.Build.Player.PlayerBuildInterface.s_CompilePlayerScripts"/>
    /// to compile player assemblies via the native build-request RPC and <see cref="Compiler"/>.</summary>
    internal static void InstallPlayerScriptCompiler()
    {
        UnityEditor.Build.Player.PlayerBuildInterface.s_CompilePlayerScripts = (settings, editorScripts) =>
        {
            if (!Unbound.Runtime.Native.IsReady) return null;
            var payload = JsonSerializer.Serialize(new
            {
                target = (int)settings.target,
                group = (int)settings.group,
                options = (int)settings.options,
                extraDefines = settings.extraScriptingDefines ?? Array.Empty<string>(),
                editorScripts,
            }, Json);
            string raw;
            try
            {
                raw = Unbound.Runtime.Native.Call("build-player-compile-request", payload);
            }
            catch (Exception ex)
            {
                UnityEngine.Debug.LogWarning($"Unbound: build-player-compile-request unavailable ({ex.Message}); falling back to domain assemblies.");
                return null;
            }
            var compileReq = JsonSerializer.Deserialize<CompileRequest>(raw, Json);
            if (compileReq == null || compileReq.Assemblies.Count == 0) return Array.Empty<string>();
            var editorOnly = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!editorScripts)
            {
                foreach (var spec in compileReq.Assemblies)
                    if (spec.EditorOnly && !string.IsNullOrEmpty(spec.Name))
                        editorOnly.Add(spec.Name);
            }
            var result = Compiler.Compile(compileReq);
            if (result.Failed > 0)
            {
                foreach (var asm in result.Assemblies)
                    foreach (var err in asm.Errors)
                        UnityEngine.Debug.LogError($"{err.File}({err.Line},{err.Column}): error {err.Id}: {err.Message}");
                return Array.Empty<string>();
            }
            var dlls = new List<string>(result.Assemblies.Count);
            foreach (var asm in result.Assemblies)
            {
                if (!editorScripts && editorOnly.Contains(asm.Name)) continue;
                if (!string.IsNullOrEmpty(asm.Dll) && System.IO.File.Exists(asm.Dll))
                    dlls.Add(asm.Dll);
            }
            return dlls;
        };
    }

    /// <summary>Returns 0 and a response, or 1 and an error message; the caller frees the response
    /// with <see cref="Free"/>.</summary>
    [UnmanagedCallersOnly]
    public static int Call(byte* method, int methodLength, byte* request, int requestLength, byte** response, int* responseLength)
    {
        string text;
        int status;
        try
        {
            var name = Encoding.UTF8.GetString(method, methodLength);
            var body = new ReadOnlySpan<byte>(request, requestLength);
            text = Dispatch(name, body);
            status = 0;
        }
        catch (Exception e)
        {
            text = e.ToString();
            status = 1;
        }
        var bytes = Encoding.UTF8.GetBytes(text);
        var buffer = (byte*)NativeMemory.Alloc((nuint)Math.Max(bytes.Length, 1));
        bytes.CopyTo(new Span<byte>(buffer, bytes.Length));
        *response = buffer;
        *responseLength = bytes.Length;
        return status;
    }

    [UnmanagedCallersOnly]
    public static void Free(byte* buffer) => NativeMemory.Free(buffer);

    static string Dispatch(string method, ReadOnlySpan<byte> body)
    {
        switch (method)
        {
            case "ping":
                return JsonSerializer.Serialize(new { runtime = Environment.Version.ToString() }, Json);
            case "compile":
                var request = JsonSerializer.Deserialize<CompileRequest>(body, Json)
                    ?? throw new ArgumentException("empty compile request");
                return JsonSerializer.Serialize(Compiler.Compile(request), Json);
            case "hot-reload":
                var reload = JsonSerializer.Deserialize<HotReloadRequest>(body, Json)
                    ?? throw new ArgumentException("empty hot-reload request");
                return JsonSerializer.Serialize(HotReload.Run(Compiler, reload), Json);
            case "process-script-reload":
                return JsonSerializer.Serialize(new { status = UnityEditor.EditorApplication.ProcessScriptReload() }, Json);
            case "export-session-state":
                return JsonSerializer.Serialize(new { snapshot = UnityEditor.SessionState.ExportSnapshot() }, Json);
            case "facades":
                var facades = JsonSerializer.Deserialize<FacadesRequest>(body, Json)
                    ?? throw new ArgumentException("empty facades request");
                return JsonSerializer.Serialize(FacadeGenerator.Generate(facades.UnityManagedEngineDir, facades.OutputDir, facades.PlatformModules), Json);
            case "api-gaps":
                var gaps = JsonSerializer.Deserialize<ApiGapsRequest>(body, Json)
                    ?? throw new ArgumentException("empty api-gaps request");
                return JsonSerializer.Serialize(ApiGaps.Analyze(gaps.GameAssemblies, gaps.ImplAssembly,
                    gaps.UnityManagedEngineDir, gaps.PlatformModules, gaps.ReleaseFamily, gaps.AdditionalImplAssemblies), Json);
            case "api-check":
                var check = JsonSerializer.Deserialize<ApiCheckRequest>(body, Json)
                    ?? throw new ArgumentException("empty api-check request");
                return JsonSerializer.Serialize(ApiChecker.Check(check.UnityManagedEngineDir, check.ImplAssembly,
                    check.PlatformModules, check.ImplSourceDir, check.Release,
                    check.AdditionalImplAssemblies, check.AdditionalImplSourceDirs), Json);
            case "api-defaults":
                var defaults = JsonSerializer.Deserialize<ApiCheckRequest>(body, Json)
                    ?? throw new ArgumentException("empty api-defaults request");
                return JsonSerializer.Serialize(DefaultState.Inspect(defaults.UnityManagedEngineDir, defaults.ImplAssembly,
                    defaults.PlatformModules, defaults.AdditionalImplAssemblies), Json);
            case "gen-stubs":
            {
                var stubs = JsonSerializer.Deserialize<StubsRequest>(body, Json)
                    ?? throw new ArgumentException("empty gen-stubs request");
                var scope = StubGenerator.ParseScope(stubs.Scope);
                using var _ = StubGenerationCache.AcquireLock(stubs.OutputDir, TimeSpan.FromMinutes(10));
                StubGenerationCache.InvalidateStamp(stubs.OutputDir);
                string? keyBefore = !string.IsNullOrEmpty(stubs.ImplSourceDir)
                    ? StubGenerationCache.ComputeInputKey(stubs.ReleaseFamily, stubs.UnityManagedEngineDir, stubs.PlatformModules,
                        stubs.ImplSourceDir, scope: scope, extraSourceDirs: stubs.ExtraSourceDirs)
                    : null;
                var report = StubGenerator.Generate(stubs.UnityManagedEngineDir, stubs.ImplAssembly, stubs.OutputDir,
                    stubs.ImplSourceDir, stubs.PlatformModules, releaseFamily: stubs.ReleaseFamily,
                    scope: scope, referenceImplAssemblies: stubs.ReferenceImplAssemblies);
                if (report.Errors.Count == 0
                    && keyBefore != null
                    && !string.IsNullOrEmpty(stubs.ImplSourceDir)
                    && System.IO.File.Exists(stubs.ImplAssembly)
                    && StubGenerationCache.SourcesUnchangedSince(stubs.ImplSourceDir, System.IO.File.GetLastWriteTimeUtc(stubs.ImplAssembly)))
                {
                    var keyAfter = StubGenerationCache.ComputeInputKey(stubs.ReleaseFamily, stubs.UnityManagedEngineDir, stubs.PlatformModules,
                        stubs.ImplSourceDir, scope: scope, extraSourceDirs: stubs.ExtraSourceDirs);
                    if (string.Equals(keyBefore, keyAfter, StringComparison.Ordinal))
                        StubGenerationCache.WriteStamp(stubs.OutputDir, keyAfter);
                }
                return JsonSerializer.Serialize(report, Json);
            }
            case "message-coverage":
                var scripts = JsonSerializer.Deserialize<MessageCoverageRequest>(body, Json)
                    ?? throw new ArgumentException("empty message-coverage request");
                var messages = Compiler.FindUnsupportedMessages(scripts.Compilation,
                    Unbound.Runtime.ScriptMessages.NotSent.Select(m => (m.Host.FullName!, m.Name)));
                return JsonSerializer.Serialize(new { messages.Messages, messages.FailedAssemblies, UnimportedSpeedTrees = Array.Empty<string>() }, Json);
            case "prepare-field-coverage":
                var setup = JsonSerializer.Deserialize<FieldCoverageSetup>(body, Json)
                    ?? throw new ArgumentException("empty prepare-field-coverage request");
                FieldCoverageHost.Prepare(setup);
                return "{}";
            case "prepare-build-callbacks":
                var cbSetup = JsonSerializer.Deserialize<BuildCallbacksSetup>(body, Json)
                    ?? throw new ArgumentException("empty prepare-build-callbacks request");
                return JsonSerializer.Serialize(BuildCallbacksHost.Prepare(cbSetup), Json);
            case "run-build-callbacks":
                var cbRun = JsonSerializer.Deserialize<RunBuildCallbacksRequest>(body, Json)
                    ?? throw new ArgumentException("empty run-build-callbacks request");
                return JsonSerializer.Serialize(BuildCallbacksHost.Run(cbRun), Json);
            case "install-editor-build-shims":
                var shimsReq = JsonSerializer.Deserialize<InstallEditorShimsRequest>(body, Json)
                    ?? throw new ArgumentException("empty install-editor-build-shims request");
                BuildPipelineHost.InstallEditorBuildShims(shimsReq);
                return "{}";
            case "configure-build-session":
                var cfgBuild = JsonSerializer.Deserialize<ConfigureBuildSessionRequest>(body, Json)
                    ?? throw new ArgumentException("empty configure-build-session request");
                return JsonSerializer.Serialize(BuildPipelineHost.ConfigureSession(cfgBuild), Json);
            case "execute-method":
                var execMethod = JsonSerializer.Deserialize<ExecuteMethodRequest>(body, Json)
                    ?? throw new ArgumentException("empty execute-method request");
                return JsonSerializer.Serialize(BuildPipelineHost.ExecuteMethod(execMethod), Json);
            case "run-build-player-handler":
                var runHandler = JsonSerializer.Deserialize<RunBuildPlayerHandlerRequest>(body, Json)
                    ?? throw new ArgumentException("empty run-build-player-handler request");
                return JsonSerializer.Serialize(BuildPipelineHost.RunBuildPlayerHandler(runHandler), Json);
            case "bake-scripted-assets":
                var bakeReq = JsonSerializer.Deserialize<BakeScriptedAssetsRequest>(body, Json)
                    ?? throw new ArgumentException("empty bake-scripted-assets request");
                return JsonSerializer.Serialize(BuildCallbacksHost.BakeScriptedAssets(bakeReq), Json);
            case "bake-rp-global-settings":
                var bakeRpReq = JsonSerializer.Deserialize<BakeScriptedAssetsRequest>(body, Json)
                    ?? throw new ArgumentException("empty bake-rp-global-settings request");
                return JsonSerializer.Serialize(BuildCallbacksHost.BakeRenderPipelineGlobalSettings(bakeRpReq), Json);
            case "rewrite-mobile-assemblies":
            case "rewrite-android-assemblies":
                var rewriteReq = JsonSerializer.Deserialize<RewriteMobileAssembliesRequest>(body, Json)
                    ?? throw new ArgumentException("empty rewrite-mobile-assemblies request");
                return JsonSerializer.Serialize(BuildCallbacksHost.RewriteMobileAssemblies(rewriteReq), Json);
            case "import-scripted-assets":
                var siReq = JsonSerializer.Deserialize<ImportScriptedAssetsRequest>(body, Json)
                    ?? throw new ArgumentException("empty import-scripted-assets request");
                return JsonSerializer.Serialize(BuildCallbacksHost.ImportScriptedAssets(siReq), Json);
            case "scan-plugin-types":
                var spReq = JsonSerializer.Deserialize<ScanPluginTypesRequest>(body, Json)
                    ?? throw new ArgumentException("empty scan-plugin-types request");
                return JsonSerializer.Serialize(BuildCallbacksHost.ScanPluginTypes(spReq), Json);
            case "realtime-gi-contributors":
                using (var lighting = JsonDocument.Parse(body.ToArray()))
                    return JsonSerializer.Serialize(UnityEngine.BakedLighting.RealtimeContributors(lighting.RootElement), Json);
            case "field-coverage":
                var fields = JsonSerializer.Deserialize<List<Unbound.Runtime.FieldCoverage.Input>>(body, Json)
                    ?? throw new ArgumentException("empty field-coverage request");
                return JsonSerializer.Serialize(Unbound.Runtime.FieldCoverage.Report(fields), Json);
            case "mcp-exec":
                return Unbound.Mcp.EditMcpBridge.Execute(body);
            case "mcp-status":
                return Unbound.Mcp.EditMcpBridge.StatusJson();
            case "mcp-compile-reload":
            {
                var req = JsonSerializer.Deserialize<EditCompileReloadRequest>(body, Json)
                    ?? throw new ArgumentException("empty mcp-compile-reload request");
                return JsonSerializer.Serialize(HotReload.CompileAndReloadInProcess(Compiler, req), Json);
            }
            case "class-coverage":
                var coverage = JsonSerializer.Deserialize<ClassCoverageRequest>(body, Json)
                    ?? throw new ArgumentException("empty class-coverage request");
                return JsonSerializer.Serialize(Unbound.Runtime.ClassCoverage.Report(coverage.Release, coverage.Classes), Json);
            default:
                throw new ArgumentException($"unknown method `{method}`");
        }
    }
}

/// <summary>The classes `unbound doctor` found in a project's files, for the project's release.</summary>
internal sealed class ClassCoverageRequest
{
    public string? Release { get; set; }
    public List<Unbound.Runtime.ClassCoverage.Found> Classes { get; set; } = new();
}

/// <summary><c>message-coverage</c>: the project's scripts and its asset files (no folders).</summary>
internal sealed class MessageCoverageRequest
{
    public CompileRequest Compilation { get; set; } = new();
    public List<string> AssetFiles { get; set; } = new();
}
