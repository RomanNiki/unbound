using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Unity.CompilationPipeline.Common.Diagnostics;
using Unity.CompilationPipeline.Common.ILPostProcessing;

namespace Unbound.Compiler;

/// <summary>
/// The Editor's IL post-processing (Unity.ILPP.Runner): after the script assemblies compile, the
/// <c>ILPostProcessor</c>s of the IL post-processor assemblies (<c>Unity.*.CodeGen</c>,
/// <c>Unity.*.Compiler</c>: Burst, Collections, Netcode, Entities) run, sorted by type name, over
/// every other assembly not on the Editor's skip list; what they produce is what the game loads.
/// The processors load into a collectible context of their own, with their dependencies (their
/// own Mono.Cecil) resolved from the assemblies they reference, as the runner resolves them. The
/// context is unloaded once a request is processed: the runner is a process of its own, so the
/// game's domain never has the processors or the Editor's assemblies they read
/// (<c>AppDomain.GetAssemblies()</c> would list them, and their types do not load there).
/// Outputs are cached by the hashes of the input, the processor assemblies and the references.
/// </summary>
public sealed class ILPostProcessing
{
    /// <summary>Bump when processing the same inputs would give different outputs.</summary>
    const string FormatVersion = "unbound-ilpp-1";

    readonly ConcurrentDictionary<string, (long, long, string)> _fileHashes = new();

    /// <summary>Whether the most recent ILPP run confirmed the collectible
    /// <see cref="ProcessorContext"/> was reclaimed before returning.</summary>
    public bool LastUnloadCollected { get; private set; } = true;

    /// <summary>The name rule of the Editor's build program: <c>Unity.*.CodeGen</c> or <c>Unity.*.Compiler</c>.</summary>
    public static bool IsPostProcessorAssembly(string name) =>
        name.StartsWith("Unity.", StringComparison.Ordinal) &&
        (name.EndsWith(".CodeGen", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".Compiler", StringComparison.OrdinalIgnoreCase));

    /// <summary>Hash of a file's content, cached by its stamp (persisted across processes when
    /// <paramref name="hashCache"/> is supplied).</summary>
    string FileHash(string path, FileHashCache? hashCache)
    {
        if (hashCache != null)
            return hashCache.GetHash(path);
        var (_, ticks, length, _) = FileHashCache.StatTarget(path);
        if (_fileHashes.TryGetValue(path, out var known) && known.Item1 == ticks && known.Item2 == length) return known.Item3;
        var hash = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));
        _fileHashes[path] = (ticks, length, hash);
        return hash;
    }

    /// <summary>Clears cached file hashes once compilation finishes.</summary>
    internal void ReleaseMemory() => _fileHashes.Clear();

    /// <summary>
    /// Post-processes the compiled assemblies of a request in place of their results: the result of
    /// an assembly a processor changed names the processed image (<c>&lt;key&gt;.pp.dll</c>).
    /// </summary>
    public void Run(CompileRequest request, Dictionary<string, AssemblyResult> results, Func<AssemblySpec, CompileRequest, List<string>> references) =>
        Run(request, results, references, null);

    internal void Run(CompileRequest request, Dictionary<string, AssemblyResult> results, Func<AssemblySpec, CompileRequest, List<string>> references, FileHashCache? hashCache)
    {
        var processorSpecs = request.Assemblies.Where(a => IsPostProcessorAssembly(a.Name)).ToList();
        if (processorSpecs.Count == 0) return;
        if (processorSpecs.Any(a => !results.TryGetValue(a.Name, out var r) || r.Dll == null))
        {
            // A processor that does not compile leaves the others' outputs as they are, as the
            // Editor cannot post-process either: the failure is reported with the compile.
            return;
        }
        var specs = request.Assemblies.ToDictionary(a => a.Name);
        // The script assemblies under their own names (the cache names outputs by key): processors
        // find references by file name (Burst looks for Unity.Burst.dll), and so does the runner.
        var named = NamedView(request.CacheDir, results);
        // The processors and everything they depend on: the runner's "hint paths".
        var processorPaths = processorSpecs.Select(a => Named(UnprocessedDll(results[a.Name]), named)).ToList();
        var hints = new List<string>();
        var visited = new HashSet<string>();
        void AddDependencies(AssemblySpec spec)
        {
            foreach (var reference in spec.References)
            {
                if (!visited.Add(reference) || !specs.TryGetValue(reference, out var dependency)) continue;
                if (results.TryGetValue(reference, out var r) && r.Dll != null) hints.Add(Named(UnprocessedDll(r), named));
                AddDependencies(dependency);
            }
            foreach (var plugin in spec.Plugins) hints.Add(plugin);
        }
        foreach (var spec in processorSpecs) AddDependencies(spec);
        // Unity's own assemblies too, as the runner's hint paths have them: processors take the
        // types of attributes they add from them (typeof(InitializeOnLoadMethodAttribute)). They
        // load for their metadata; processors run no engine code.
        hints.AddRange(request.EngineReferences);
        hints = hints.Distinct().ToList();

        var configurationKey = Hash(string.Join("\n", processorPaths.Concat(hints).Select(p => Path.GetFileName(p) + "=" + FileHash(p, hashCache))));
        var work = request.Assemblies
            .Where(a => !IsPostProcessorAssembly(a.Name) && !a.SkipCodeGen && results.TryGetValue(a.Name, out var r) && r.Dll != null)
            .ToList();
        // Record each assembly's unprocessed path before parallel workers overwrite result.Dll so
        // concurrent PostProcessingReferences lookups never observe a reordered Dll/UnprocessedDll pair.
        foreach (var spec in work)
        {
            var result = results[spec.Name];
            result.UnprocessedDll = UnprocessedDll(result);
        }
        // Check the on-disk ILPP cache before loading processor assemblies into a collectible
        // AssemblyLoadContext (which otherwise allocates, reflects, and triggers GC on unload).
        // Memoize per-path existence and hashes once per Run so 290 assemblies x ~150 shared
        // references do not repeat tens of thousands of symlink-resolving stat/hash lookups.
        var refHashMemo = new ConcurrentDictionary<string, string?>(StringComparer.Ordinal);
        string? MemoizedRefHash(string path) => refHashMemo.GetOrAdd(path, p =>
        {
            if (!File.Exists(p)) return null;
            return Path.GetFileName(p) + "=" + FileHash(p, hashCache);
        });
        // Precompute shared reference hash blocks once per Run so 290 assemblies x ~250 BCL/engine
        // references do not repeat tens of thousands of dictionary lookups and string appends.
        string BuildSharedRefHashBlock(List<string> paths)
        {
            if (paths.Count == 0) return "";
            var sb = new StringBuilder(paths.Count * 80);
            for (int i = 0; i < paths.Count; i++)
            {
                var namedRef = Named(paths[i], named);
                if (MemoizedRefHash(namedRef) is { } entry)
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(entry);
                }
            }
            return sb.ToString();
        }
        var bclBlock = new Lazy<string>(() => BuildSharedRefHashBlock(request.BclReferences), LazyThreadSafetyMode.ExecutionAndPublication);
        var netStdBlock = new Lazy<string>(() => BuildSharedRefHashBlock(request.NetStandardReferences), LazyThreadSafetyMode.ExecutionAndPublication);
        var engineBlock = new Lazy<string>(() => BuildSharedRefHashBlock(request.EngineReferences), LazyThreadSafetyMode.ExecutionAndPublication);
        var runtimeEngineBlock = new Lazy<string>(() => BuildSharedRefHashBlock(request.RuntimeEngineReferences), LazyThreadSafetyMode.ExecutionAndPublication);

        var pending = new ConcurrentBag<(AssemblySpec Spec, string[] Refs, string OutputDll, string OutputPdb, string UnchangedMarker)>();
        System.Threading.Tasks.Parallel.ForEach(work, spec =>
        {
            var result = results[spec.Name];
            var dll = result.UnprocessedDll!;
            var rawRefs = references(spec, request);
            var bclList = spec.NetStandard ? request.NetStandardReferences : request.BclReferences;
            var engList = spec.NoEngineReferences ? null : (spec.EditorOnly ? request.EngineReferences : request.RuntimeEngineReferences);
            int sharedPrefixCount = bclList.Count + (engList?.Count ?? 0);

            var refs = new string[rawRefs.Count];
            for (int i = 0; i < rawRefs.Count; i++)
                refs[i] = Named(rawRefs[i], named);

            var keyBuilder = new StringBuilder(512 + Math.Max(0, rawRefs.Count - sharedPrefixCount) * 80);
            keyBuilder.Append(FormatVersion).Append('\n')
                .Append(configurationKey).Append('\n')
                .Append(FileHash(dll, hashCache)).Append('\n');
            for (int i = 0; i < spec.Defines.Count; i++)
            {
                if (i > 0) keyBuilder.Append(';');
                keyBuilder.Append(spec.Defines[i]);
            }
            keyBuilder.Append('\n');
            bool firstRef = true;
            void AppendBlock(string block)
            {
                if (block.Length == 0) return;
                if (!firstRef) keyBuilder.Append('\n');
                firstRef = false;
                keyBuilder.Append(block);
            }
            // Fast path when rawRefs begins with the standard BCL + engine prefix (exact same key order).
            bool hasStandardPrefix = rawRefs.Count >= sharedPrefixCount;
            if (hasStandardPrefix)
            {
                for (int i = 0; i < bclList.Count; i++)
                {
                    if (!ReferenceEquals(rawRefs[i], bclList[i]))
                    {
                        hasStandardPrefix = false;
                        break;
                    }
                }
                if (hasStandardPrefix && engList != null)
                {
                    int offset = bclList.Count;
                    for (int i = 0; i < engList.Count; i++)
                    {
                        if (!ReferenceEquals(rawRefs[offset + i], engList[i]))
                        {
                            hasStandardPrefix = false;
                            break;
                        }
                    }
                }
            }
            if (hasStandardPrefix)
            {
                AppendBlock(spec.NetStandard ? netStdBlock.Value : bclBlock.Value);
                if (engList != null)
                    AppendBlock(spec.EditorOnly ? engineBlock.Value : runtimeEngineBlock.Value);
                for (int i = sharedPrefixCount; i < refs.Length; i++)
                {
                    if (MemoizedRefHash(refs[i]) is { } entry)
                    {
                        if (!firstRef) keyBuilder.Append('\n');
                        firstRef = false;
                        keyBuilder.Append(entry);
                    }
                }
            }
            else
            {
                for (int i = 0; i < refs.Length; i++)
                {
                    if (MemoizedRefHash(refs[i]) is { } entry)
                    {
                        if (!firstRef) keyBuilder.Append('\n');
                        firstRef = false;
                        keyBuilder.Append(entry);
                    }
                }
            }
            var key = Hash(keyBuilder.ToString());
            var outputDll = Path.Combine(Path.GetDirectoryName(dll)!, Path.GetFileNameWithoutExtension(dll) + "." + key.Substring(0, 16) + ".pp.dll");
            var outputPdb = Path.ChangeExtension(outputDll, ".pdb");
            var unchangedMarker = Path.ChangeExtension(outputDll, ".unchanged");
            if (File.Exists(unchangedMarker)) return;
            if (File.Exists(outputDll))
            {
                Use(result, outputDll, File.Exists(outputPdb) ? outputPdb : null);
                return;
            }
            pending.Add((spec, refs, outputDll, outputPdb, unchangedMarker));
        });
        if (pending.IsEmpty) return;

        var orderedPending = pending.ToList();
        orderedPending.Sort((a, b) => string.CompareOrdinal(a.Spec.Name, b.Spec.Name));

        // Load, run, and initiate unload on a dedicated short-lived thread so neither caller stack
        // frames nor long-lived ThreadPool workers retain collectible ALC references during GC.
        var (contextWeak, failureMessage) = RunOnDedicatedThread(orderedPending, results, processorPaths, hints);
        if (contextWeak != null)
            LastUnloadCollected = WaitForUnload(contextWeak);
        if (failureMessage != null)
            throw new InvalidOperationException(failureMessage);
    }

    /// <summary>Loads, runs, and initiates unload of the collectible IL post-processor context on a
    /// dedicated short-lived thread that exits before <see cref="WaitForUnload"/> runs. Running
    /// collectible ALC processors via <c>Parallel.ForEach</c> on ThreadPool workers leaves worker
    /// stacks/contextual reflection holding the unloading context alive into subsequent collectible
    /// domain loads, which corrupts CoreCLR type metadata on macOS arm64.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    static (WeakReference? ContextWeak, string? FailureMessage) RunOnDedicatedThread(
        List<(AssemblySpec Spec, string[] Refs, string OutputDll, string OutputPdb, string UnchangedMarker)> pending,
        Dictionary<string, AssemblyResult> results, List<string> processorPaths, List<string> hints)
    {
        WeakReference? contextWeak = null;
        string? failureMessage = null;
        var worker = new Thread(() =>
        {
            ProcessorContext? context = null;
            try
            {
                context = new ProcessorContext(hints);
                contextWeak = new WeakReference(context, trackResurrection: true);
                var processors = LoadProcessors(context, processorPaths);
                if (processors.Count == 0) return;
                foreach (var item in pending)
                {
                    var result = results[item.Spec.Name];
                    try
                    {
                        Process(item.Spec, result, context, processors, item.Refs, item.OutputDll, item.OutputPdb, item.UnchangedMarker);
                    }
                    catch (Exception e)
                    {
                        result.Status = "failed";
                        result.Dll = result.Pdb = null;
                        result.Errors.Add(new DiagnosticInfo { Id = "UNBOUND0003", Message = $"IL post-processing failed: {e}" });
                    }
                }
            }
            catch (Exception e)
            {
                // Keep only plain text so no Exception, InnerException, or StackTrace object can
                // retain a strong reference into the collectible ProcessorContext across unload.
                failureMessage = e is InvalidOperationException ? e.Message : $"{e.GetType().FullName}: {e.Message}";
            }
            finally
            {
                context?.BeginUnload();
            }
        }, maxStackSize: 4 * 1024 * 1024)
        {
            IsBackground = true,
            Name = "Unbound ILPP",
        };
        worker.Start();
        worker.Join();
        return (contextWeak, failureMessage);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool WaitForUnload(WeakReference weak)
    {
        for (var i = 0; i < 10 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        return !weak.IsAlive;
    }

    /// <summary>The compiler's output a result had before post-processing.</summary>
    static string UnprocessedDll(AssemblyResult result) => result.UnprocessedDll ?? result.Dll!;

    static List<(string Name, Type Type)> LoadProcessors(ProcessorContext context, List<string> processorPaths)
    {
        var processors = new List<(string Name, Type Type)>();
        using (context.EnterContextualReflection())
        {
            foreach (var path in processorPaths)
            {
                var assembly = context.LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));
                Type[] types;
                try
                {
                    types = assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException e)
                {
                    // Do not attach ReflectionTypeLoadException as InnerException: its Types array
                    // roots every RuntimeType loaded into the collectible ProcessorContext.
                    throw new InvalidOperationException($"loading the IL post-processors of {Path.GetFileName(path)}: " +
                        string.Join("; ", e.LoaderExceptions.Where(l => l != null).Select(l => l!.Message).Distinct()));
                }
                foreach (var type in types)
                    if (typeof(ILPostProcessor).IsAssignableFrom(type) && !type.IsAbstract)
                        processors.Add((type.FullName ?? type.Name, type));
            }
        }
        processors.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
        return processors;
    }

    sealed class CompiledAssembly : ICompiledAssembly
    {
        readonly string _dllPath;
        readonly string _pdbPath;
        InMemoryAssembly? _inMemory;

        public CompiledAssembly(string dllPath, string pdbPath)
        {
            _dllPath = dllPath;
            _pdbPath = pdbPath;
        }

        public InMemoryAssembly InMemoryAssembly
        {
            get => _inMemory ??= new InMemoryAssembly(
                File.ReadAllBytes(_dllPath),
                File.Exists(_pdbPath) ? File.ReadAllBytes(_pdbPath) : null);
            set => _inMemory = value;
        }

        public string Name { get; init; } = "";
        public string[] References { get; init; } = Array.Empty<string>();
        public string[] Defines { get; init; } = Array.Empty<string>();
    }

    static void Process(AssemblySpec spec, AssemblyResult result, ProcessorContext context,
        List<(string Name, Type Type)> processors, string[] references,
        string outputDll, string outputPdb, string unchangedMarker)
    {
        var dll = UnprocessedDll(result);
        var pdb = Path.ChangeExtension(dll, ".pdb");
        var compiled = new CompiledAssembly(dll, pdb)
        {
            Name = spec.Name,
            References = references,
            Defines = spec.Defines.ToArray(),
        };
        bool changed = false;
        var errors = new List<string>();
        using (context.EnterContextualReflection())
        {
            foreach (var (name, type) in processors)
            {
                var processor = (ILPostProcessor?)Activator.CreateInstance(type) ?? throw new InvalidOperationException($"Can't create instance of {type}");
                if (!processor.WillProcess(compiled)) continue;
                var processed = processor.Process(compiled);
                if (processed == null) continue;
                if (processed.Diagnostics != null)
                {
                    foreach (var message in processed.Diagnostics)
                    {
                        var text = $"{message.File}({message.Line},{message.Column}): {(message.DiagnosticType == DiagnosticType.Error ? "error" : "warning")} {message.MessageData}";
                        if (message.DiagnosticType == DiagnosticType.Error) errors.Add($"{name}: {text}");
                        else result.Warnings++;
                    }
                    if (errors.Count > 0) break;
                }
                if (processed.InMemoryAssembly != null)
                {
                    if (processed.InMemoryAssembly.PeData == null) throw new InvalidOperationException($"{name}: ILPostProcessor produced an assembly without PE data");
                    compiled.InMemoryAssembly = processed.InMemoryAssembly;
                    changed = true;
                }
            }
        }
        if (errors.Count > 0)
        {
            result.Status = "failed";
            result.Dll = result.Pdb = null;
            foreach (var error in errors.Take(100)) result.Errors.Add(new DiagnosticInfo { Id = "ILPP", Message = error });
            return;
        }
        if (!changed)
        {
            File.WriteAllText(unchangedMarker, "");
            return;
        }
        WriteAtomically(outputDll, compiled.InMemoryAssembly.PeData);
        if (compiled.InMemoryAssembly.PdbData != null) WriteAtomically(outputPdb, compiled.InMemoryAssembly.PdbData);
        Use(result, outputDll, compiled.InMemoryAssembly.PdbData != null ? outputPdb : null);
    }

    static void Use(AssemblyResult result, string dll, string? pdb)
    {
        result.Dll = dll;
        result.Pdb = pdb;
        result.PostProcessed = true;
    }

    static void WriteAtomically(string path, byte[] bytes)
    {
        var temp = path + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
    }

    static void CopyAtomically(string from, string to)
    {
        var temp = to + "." + Environment.ProcessId + ".tmp";
        File.Copy(from, temp, overwrite: true);
        File.Move(temp, to, overwrite: true);
    }

    static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>Links named after the assemblies, to the compiler's outputs.</summary>
    static Dictionary<string, string> NamedView(string cacheDir, Dictionary<string, AssemblyResult> results)
    {
        var map = results.Values.Where(r => r.Dll != null).ToDictionary(r => UnprocessedDll(r), r => r.Name);
        var key = Hash(string.Join("\n", map.OrderBy(p => p.Value, StringComparer.Ordinal).Select(p => p.Value + "=" + p.Key))).Substring(0, 24);
        var dir = Path.Combine(cacheDir, "named", key);
        var view = new Dictionary<string, string>(StringComparer.Ordinal);
        Directory.CreateDirectory(dir);
        foreach (var (path, name) in map)
        {
            var link = Path.Combine(dir, name + ".dll");
            EnsureNamedLink(path, link);
            view[path] = link;
        }
        return view;
    }

    internal static void EnsureNamedLink(string path, string link, Action<string, string>? createSymlink = null)
    {
        createSymlink ??= static (dst, src) => File.CreateSymbolicLink(dst, src);
        if (!File.Exists(link))
        {
            RemoveUnusableLink(link);
            try
            {
                createSymlink(link, path);
            }
            catch (IOException) when (File.Exists(link))
            {
            }
            catch (Exception e) when ((e is IOException || e is UnauthorizedAccessException) && OperatingSystem.IsWindows())
            {
                // Windows without the symbolic-link privilege (no Developer Mode, not
                // elevated): a copy under the assembly's name.
                RemoveUnusableLink(link);
                CopyAtomically(path, link);
            }
            // Some environments (e.g. stubbed symlink APIs or non-NTFS volumes) report success
            // without creating any file; verify on disk and fall back to an atomic copy.
            if (!File.Exists(link))
            {
                RemoveUnusableLink(link);
                CopyAtomically(path, link);
            }
        }
        else if (OperatingSystem.IsWindows() && new FileInfo(link).LinkTarget == null
                 && File.GetLastWriteTimeUtc(path) > File.GetLastWriteTimeUtc(link))
        {
            CopyAtomically(path, link);
        }
    }

    static void RemoveUnusableLink(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.LinkTarget != null) info.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static string Named(string path, Dictionary<string, string> named) => named.TryGetValue(path, out var link) ? link : path;

    /// <summary>The processors' load context: the post-processing API from this compiler, the
    /// runtime's own assemblies, everything else by name from the processors' dependencies.</summary>
    sealed class ProcessorContext : AssemblyLoadContext
    {
        static int s_Id;
        readonly Dictionary<string, string> _hints = new(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Assembly?> _loaded = new(StringComparer.OrdinalIgnoreCase);
        readonly object _loadLock = new();
        volatile bool _unloading;
        static readonly HashSet<string> s_System = new(
            Directory.GetFiles(RuntimeEnvironment.GetRuntimeDirectory(), "*.dll").Select(f => Path.GetFileNameWithoutExtension(f)),
            StringComparer.OrdinalIgnoreCase);

        public ProcessorContext(IEnumerable<string> hints) : base($"ILPP context {++s_Id}", isCollectible: true)
        {
            foreach (var hint in hints)
            {
                var name = Path.GetFileNameWithoutExtension(hint);
                if (s_System.Contains(name) || !File.Exists(hint)) continue;
                _hints.TryAdd(name, hint);
            }
        }

        public void BeginUnload()
        {
            lock (_loadLock) _unloading = true;
            Unload();
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (_unloading || assemblyName.Name == null) return null;
            if (assemblyName.Name == "Unity.CompilationPipeline.Common") return typeof(ILPostProcessor).Assembly;
            if (s_System.Contains(assemblyName.Name)) return Default.LoadFromAssemblyName(assemblyName);
            lock (_loadLock)
            {
                if (_unloading) return null;
                if (_loaded.TryGetValue(assemblyName.Name, out var cached))
                    return cached;
                if (_hints.TryGetValue(assemblyName.Name, out var path))
                {
                    try
                    {
                        var asm = LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));
                        _loaded[assemblyName.Name] = asm;
                        return asm;
                    }
                    catch (BadImageFormatException)
                    {
                        _loaded[assemblyName.Name] = null;
                        return null;
                    }
                }
                return null;
            }
        }
    }
}
