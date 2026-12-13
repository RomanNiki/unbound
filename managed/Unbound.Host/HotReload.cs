using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using Unbound.Compiler;
using Unbound.Runtime;
using EditorSession = Unbound.Editor.EditorSession;
using UnityEngine;

namespace Unbound.Host;

public sealed class EditCompileReloadRequest
{
    public CompileRequest Compile { get; set; } = new();
    public List<AssemblyConfig> Assemblies { get; set; } = new();
    public Dictionary<string, int> ExecutionOrders { get; set; } = new();
    public bool Reload { get; set; } = true;
    public bool Force { get; set; }
}

public sealed class EditCompileDiagnostic
{
    public string File { get; set; } = "";
    public int Line { get; set; }
    public int Column { get; set; }
    public string Severity { get; set; } = "error";
    public string Code { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class EditCompileReloadResponse
{
    public string Status { get; set; } = "";
    public bool Reloaded { get; set; }
    public int ErrorCount { get; set; }
    public int WarningCount { get; set; }
    public List<EditCompileDiagnostic> Diagnostics { get; set; } = new();
    public List<string> CompiledAssemblies { get; set; } = new();
    public long DurationMs { get; set; }
    public long SessionGeneration { get; set; }
    public string? Message { get; set; }
}

public sealed class HotReloadRequest
{
    public CompileRequest Compile { get; set; } = new();
    /// <summary>Scripts asked for the compilation (RequestScriptCompilation, new scripting defines of
    /// the active target): it is reported even when nothing changed, and a successful one reloads
    /// the scripts.</summary>
    public bool Reload { get; set; }
}

public sealed class HotReloadResponse
{
    /// <summary><c>applied</c> (patched in place), <c>unchanged</c>, <c>compile-errors</c> (the game
    /// keeps its code), <c>restart-required</c> (with the reason) or <c>reload-deferred</c> (the
    /// restart waits for EditorApplication.UnlockReloadAssemblies).</summary>
    public string Status { get; set; } = "";
    public string? Reason { get; set; }
    /// <summary>The restart is needed because the edited code was compiled with optimizations.</summary>
    public bool Optimized { get; set; }
    public List<string> Applied { get; set; } = new();
    public List<string> Changes { get; set; } = new();
    public CompileResponse? Compile { get; set; }
    public long Milliseconds { get; set; }
}

/// <summary>
/// Applies code edits to the running game: recompiles in the warm compiler, then patches each
/// changed assembly with Edit and Continue deltas (MetadataUpdater). When the runtime cannot apply
/// an edit, the caller restarts the game's session with the new outputs.
/// </summary>
internal static class HotReload
{
    static readonly EditAndContinue s_Enc = new();
    /// <summary>The output each game assembly was loaded from, by name.</summary>
    internal static readonly Dictionary<string, string> Loaded = new();

    /// <summary>Per assembly in a session: the loaded image (the deltas' baseline) and the
    /// metadata of the deltas applied to it, in order.</summary>
    static readonly Dictionary<string, (byte[] Image, List<byte[]> Deltas)> s_Applied = new();

    static string s_FacadeDir = "";
    static string s_FrameworkDir = "";

    internal static void RememberStartupSearchDirs(string facadeDir, string frameworkDir)
    {
        s_FacadeDir = facadeDir ?? "";
        s_FrameworkDir = frameworkDir ?? "";
    }

    internal static void ResetSessions()
    {
        s_Enc.Reset();
        s_Applied.Clear();
    }

    /// <summary>Compiles project scripts and, when requested in Edit mode, performs an in-process
    /// collectible domain reload while preserving all open scenes (including unsaved edits and
    /// dirty flags) so the Rust MCP transport never drops.</summary>
    internal static EditCompileReloadResponse CompileAndReloadInProcess(CompilerService compiler, EditCompileReloadRequest request)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var compiled = compiler.Compile(request.Compile);
        RaiseCompilationEvents(compiled, request.Force || request.Reload, request.Compile);

        var response = new EditCompileReloadResponse();
        var compiledByName = new Dictionary<string, AssemblyResult>(StringComparer.Ordinal);
        bool anyRebuilt = false;
        foreach (var asm in compiled.Assemblies)
        {
            compiledByName[asm.Name] = asm;
            if (asm.Status == "compiled" || asm.Status == "cached")
                response.CompiledAssemblies.Add(asm.Name);
            if (!string.IsNullOrEmpty(asm.Dll)
                && (!Loaded.TryGetValue(asm.Name, out var oldDll) || !string.Equals(oldDll, asm.Dll, StringComparison.Ordinal)))
                anyRebuilt = true;
            foreach (var err in asm.Errors)
            {
                response.ErrorCount++;
                response.Diagnostics.Add(new EditCompileDiagnostic
                {
                    File = err.File ?? "",
                    Line = err.Line,
                    Column = err.Column,
                    Severity = "error",
                    Code = err.Id ?? "",
                    Message = err.Message ?? "",
                });
            }
            foreach (var warn in asm.WarningList)
            {
                response.WarningCount++;
                response.Diagnostics.Add(new EditCompileDiagnostic
                {
                    File = warn.File ?? "",
                    Line = warn.Line,
                    Column = warn.Column,
                    Severity = "warning",
                    Code = warn.Id ?? "",
                    Message = warn.Message ?? "",
                });
            }
        }

        if (compiled.Failed > 0 || response.ErrorCount > 0)
        {
            UnityEditor.EditorApplication.ClearScriptReloadRequest();
            response.Status = "compile-errors";
            response.DurationMs = watch.ElapsedMilliseconds;
            response.SessionGeneration = EditorSession.SessionGeneration;
            return response;
        }

        int compiledScriptAssemblyCount = request.Assemblies.Count(a => a.PluginGuid == null);
        bool shouldReload = request.Reload && (anyRebuilt || request.Force || compiledScriptAssemblyCount != Loaded.Count);
        if (shouldReload && EditorSession.IsPlaying)
        {
            response.Status = "compiled-reload-deferred-playmode";
            response.Message = "Compilation succeeded; stop Play mode to reload the script domain.";
            response.DurationMs = watch.ElapsedMilliseconds;
            response.SessionGeneration = EditorSession.SessionGeneration;
            return response;
        }

        if (shouldReload && GameDomain.CanReloadCollectible)
        {
            var updated = new List<GameAssembly>(request.Assemblies.Count);
            foreach (var a in request.Assemblies)
            {
                string dll = a.Dll;
                string pdb = a.Pdb;
                if (compiledByName.TryGetValue(a.Name, out var res) && !string.IsNullOrEmpty(res.Dll))
                {
                    dll = res.Dll;
                    pdb = Path.ChangeExtension(dll, ".pdb") ?? "";
                }
                var ga = new GameAssembly
                {
                    Name = a.Name,
                    Dll = dll,
                    Pdb = pdb,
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
                updated.Add(ga);
            }

            var searchDirs = new List<string> { Path.GetDirectoryName(typeof(UnityEngine.Object).Assembly.Location)!, s_FacadeDir };
            foreach (var a in updated)
                if (!string.IsNullOrEmpty(a.Dll)) searchDirs.Add(Path.GetDirectoryName(a.Dll)!);
            if (!string.IsNullOrEmpty(s_FrameworkDir)) searchDirs.Add(s_FrameworkDir);
            searchDirs.Add(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory());
            AccessChecks.SetSearchDirectories(
                searchDirs.Where(d => !string.IsNullOrEmpty(d)).Distinct(),
                updated.GroupBy(a => a.Name).ToDictionary(g => g.Key, g => g.First().Dll));

            var snapshot = EditorSession.CaptureOpenScenesSnapshot("DomainReloadSnapshots");
            Unbound.Mcp.EditMcpBridge.CloseAllPrefabEditSessions(save: false);
            try
            {
                UnityEditor.AssemblyReloadEvents.RaiseBefore();
                foreach (var scene in SceneRegistry.Loaded.ToArray())
                {
                    if (scene == null || SceneRegistry.IsDontDestroyOnLoad(scene)) continue;
                    SceneNavMesh.SceneUnloaded(scene.Handle.Value);
                    RealtimeGI.SceneUnloaded(scene.Handle.Value);
                    foreach (var root in scene.Roots.ToArray())
                        if (root != null) UnityEngine.Object.DestroyImmediate(root);
                }
                SceneRegistry.ClearPlayModeScenes();

                if (request.ExecutionOrders != null && request.ExecutionOrders.Count > 0)
                    GameDomain.SetExecutionOrders(request.ExecutionOrders);
                UnityEditor.EditStartupDomainReload.ReloadInProcess(collectible: true, updated);

                Loaded.Clear();
                ResetSessions();
                foreach (var a in updated)
                    if (a.PluginGuid == null && !string.IsNullOrEmpty(a.Dll)) Loaded[a.Name] = a.Dll;

                UnityEditor.EditorInitialization.LoadEditorDomain();
            }
            finally
            {
                EditorSession.RestoreOpenScenesSnapshot(snapshot, playModeEntry: false, deleteTempFiles: true);
                AccessChecks.ReleaseResolved();
                compiler.ReleaseMemory();
            }
            EditorSession.BumpSessionGeneration();
            UnityEditor.EditorApplication.ClearScriptReloadRequest();
            response.Reloaded = true;
            response.Status = "reloaded";
        }
        else
        {
            compiler.ReleaseMemory();
            response.Status = anyRebuilt ? "compiled" : "unchanged";
        }

        response.DurationMs = watch.ElapsedMilliseconds;
        response.SessionGeneration = EditorSession.SessionGeneration;
        return response;
    }

    internal static HotReloadResponse Run(CompilerService compiler, HotReloadRequest request)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var response = new HotReloadResponse();
        var compiled = compiler.Compile(request.Compile);
        response.Compile = compiled;
        RaiseCompilationEvents(compiled, request.Reload, request.Compile);
        if (compiled.Failed > 0)
        {
            // A failed compilation cancels any pending standalone EditorUtility.RequestScriptReload.
            UnityEditor.EditorApplication.ClearScriptReloadRequest();
            response.Status = "compile-errors";
            response.Milliseconds = watch.ElapsedMilliseconds;
            return response;
        }
        // The Editor reloads the scripts after a compilation scripts asked for, also when nothing
        // compiled (tests/projects/compileevents).
        if (request.Reload) return Restart(response, "the scripts asked for a compilation", watch);
        if (!MetadataUpdater.IsSupported)
            return Restart(response, "the runtime was started without modifiable assemblies", watch);
        var results = compiled.Assemblies.ToDictionary(a => a.Name);
        var deltas = new List<(System.Reflection.Assembly Assembly, AssemblyDelta Delta)>();
        try
        {
            foreach (var spec in request.Compile.Assemblies)
            {
                if (!results.TryGetValue(spec.Name, out var result) || result.Dll == null) continue;
                if (!Loaded.TryGetValue(spec.Name, out var loadedDll))
                    return Restart(response, $"{spec.Name} is a new assembly", watch);
                if (string.Equals(result.Dll, loadedDll, StringComparison.Ordinal) && !s_Enc.HasSession(spec.Name))
                    continue;
                // The runtime patches only code compiled without optimizations.
                if (spec.Optimize)
                    return Restart(response, $"{spec.Name} is compiled with optimizations", watch, optimized: true);
                // An IL post-processor's output is not what the compiler emitted: deltas from the
                // compiler would not fit it.
                if (result.PostProcessed)
                    return Restart(response, $"{spec.Name} is IL post-processed", watch);
                var assembly = GameDomain.Find(spec.Name);
                if (assembly == null) return Restart(response, $"{spec.Name} is not loaded", watch);
                var (current, references) = compiler.CurrentCompilation(spec, request.Compile);
                if (current == null) return Restart(response, $"no compilation of {spec.Name}", watch);
                if (!s_Enc.HasSession(spec.Name))
                {
                    var loadedCompilation = compiler.RebuildCompilation(spec, request.Compile, loadedDll, references);
                    if (loadedCompilation == null)
                        return Restart(response, $"the sources {spec.Name} was loaded from are not stored", watch);
                    // The baseline is the image the runtime loaded: Unbound may have adapted the
                    // compiler's output (see GameDomain.ImageFilter), and a delta's rows follow the
                    // loaded image's. Its debug information is the compiler's PDB: Edit and Continue
                    // finds locals and lambdas in it by syntax offsets, which adapting does not change.
                    var pdb = Path.ChangeExtension(loadedDll, ".pdb");
                    var loadedImage = GameDomain.LoadedFile(assembly);
                    var image = File.ReadAllBytes(string.IsNullOrEmpty(loadedImage) ? loadedDll : loadedImage);
                    s_Enc.Begin(spec.Name, loadedCompilation, image, File.ReadAllBytes(pdb));
                    s_Applied[spec.Name] = (image, new List<byte[]>());
                }
                var delta = s_Enc.Emit(spec.Name, current);
                if (delta != null)
                {
                    // Edited float arithmetic would need the conversions the loaded code got (see
                    // WideFloats); they do not fit a delta's bodies.
                    var (image, applied) = s_Applied[spec.Name];
                    if (Unbound.Runtime.Compat.ScriptFloatsWide
                        && WideFloats.DeltaNeedsWidening(image, applied.Append(delta.Metadata).ToList(), delta.IL, () => File.Exists(result.Dll) ? File.ReadAllBytes(result.Dll) : null))
                        return Restart(response, $"{spec.Name}: the edit changes float arithmetic, which Unbound converts when the assembly loads", watch);
                    // Edited calls of listed engine members need checked calls the loaded image has.
                    if (LifetimeChecks.RedirectDelta(image, applied.Append(delta.Metadata).ToList(), delta.IL) == null)
                        return Restart(response, $"{spec.Name}: the edit calls an engine member whose dead-object check Unbound adds when the assembly loads", watch);
                    deltas.Add((assembly, delta));
                    response.Changes.AddRange(delta.Changed.Select(c => $"{spec.Name}: {c}"));
                }
            }
        }
        catch (RudeEditException e)
        {
            return Restart(response, e.Message, watch);
        }
        finally
        {
            // Edit-and-Continue sessions keep their own baseline compilation; release any transient
            // compiler state rebuilt for CurrentCompilation so it does not stay rooted.
            compiler.ReleaseMemory();
        }
        if (deltas.Count == 0)
        {
            response.Status = "unchanged";
            response.Milliseconds = watch.ElapsedMilliseconds;
            return response;
        }
        try
        {
            foreach (var (assembly, delta) in deltas)
            {
                // Edited code formats numbers as the loaded code does (see NumberFormatShims).
                var (image, applied) = s_Applied[delta.Name];
                var il = NumberFormatShims.RedirectDelta(image, applied.Append(delta.Metadata).ToList(), delta.IL);
                // Edited calls of listed members check their receiver as the loaded code's do
                // (each has a checked call in the image: tested above).
                il = LifetimeChecks.RedirectDelta(image, applied.Append(delta.Metadata).ToList(), il)!;
                MetadataUpdater.ApplyUpdate(assembly, delta.Metadata, il, delta.Pdb);
                // Stack texts place the edited methods' frames with the edit's .pdb.
                Unbound.Runtime.PortablePdb.ApplyDelta(assembly, delta.Pdb);
                applied.Add(delta.Metadata);
                response.Applied.Add(delta.Name);
            }
        }
        catch (Exception e)
        {
            return Restart(response, "the runtime refused the edit: " + e.Message, watch);
        }
        GameDomain.AfterCodeUpdate();
        response.Status = "applied";
        response.Milliseconds = watch.ElapsedMilliseconds;
        return response;
    }

    /// <summary>A recompilation whose inputs changed is reported to scripts as the Editor reports one
    /// (UnityEditor.Compilation.CompilationPipeline.RaiseCompilation): the compiled and failed
    /// assemblies, and those whose changed inputs matched an earlier output of the compile cache
    /// (an edit undone), with their errors, then warnings; every other assembly of the request
    /// (unchanged, or skipped after a failed reference) as not required. A compilation scripts
    /// asked for (<paramref name="requested"/>) is reported when nothing compiled too.</summary>
    internal static void RaiseCompilationEvents(CompileResponse compiled, bool requested = false, CompileRequest? request = null)
    {
        static bool Compiled(AssemblyResult a) => a.Status == "compiled" || a.Status == "failed" || a.Status == "cached";
        if (!requested && !compiled.Assemblies.Any(Compiled)) return;
        static UnityEditor.Compilation.CompilerMessage Message(DiagnosticInfo d, bool error) =>
            UnityEditor.Compilation.CompilationPipeline.Message(error, d.Id, d.Message, d.File, d.Line, d.Column);
        var defines = request?.Assemblies.ToDictionary(s => s.Name, s => s.Defines.ToArray());
        var assemblies = compiled.Assemblies.Select(a => new UnityEditor.Compilation.CompilationPipeline.CompiledAssembly(a.Name, Compiled(a),
            Compiled(a) ? a.Errors.Select(d => Message(d, true)).Concat(a.WarningList.Select(d => Message(d, false))).ToArray() : null,
            defines != null && defines.TryGetValue(a.Name, out var compiledDefines) ? compiledDefines : null)).ToList();
        UnityEditor.Compilation.CompilationPipeline.RaiseCompilation(assemblies);
    }

    /// <summary>The edit restarts the session, Unbound's reload of the scripts: scripts get
    /// beforeAssemblyReload now; the new session's editor domain load ends with afterAssemblyReload
    /// (EditorInitialization).</summary>
    static HotReloadResponse Restart(HotReloadResponse response, string reason, System.Diagnostics.Stopwatch watch, bool optimized = false)
    {
        // This reload (immediate or deferred until UnlockReloadAssemblies) subsumes any pending
        // standalone EditorUtility.RequestScriptReload (tests/projects/scriptreload round5).
        UnityEditor.EditorApplication.ClearScriptReloadRequest();
        // Locked reloads (EditorApplication.LockReloadAssemblies) wait for the last unlock.
        if (UnityEditor.EditorApplication.TryDeferReload(optimized))
        {
            response.Status = "reload-deferred";
            response.Reason = reason;
            response.Milliseconds = watch.ElapsedMilliseconds;
            return response;
        }
        UnityEditor.AssemblyReloadEvents.RaiseBefore();
        response.Status = "restart-required";
        response.Reason = reason;
        response.Optimized = optimized;
        response.Milliseconds = watch.ElapsedMilliseconds;
        return response;
    }
}
