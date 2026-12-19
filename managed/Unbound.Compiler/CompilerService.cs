using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;

namespace Unbound.Compiler;

/// <summary>
/// An incremental, in-process C# compiler for a project's script assemblies.
///
/// Every assembly keeps its lightweight file stamps, content hashes, build key, output paths, and
/// <c>.ref.dll</c> path across builds; transient Roslyn syntax trees, compilations, generator
/// drivers, and metadata references are released once <see cref="Compile"/> finishes so idle heap
/// stays small. A request re-reads only files whose stamp changed and re-emits only assemblies
/// whose inputs changed. A dependent's inputs include the hash of its references' public surface
/// (their reference assemblies), so a method body edit recompiles one assembly. Outputs are
/// content-addressed on disk, so a new process reuses them without compiling.
/// </summary>
public sealed partial class CompilerService
{
    /// <summary>Bump when the outputs of the same inputs would differ.</summary>
    const string FormatVersion = "unbound-compiler-15";

    static readonly string CompilerIdentity =
        typeof(CSharpCompilation).Assembly.GetName().Version + "/" + FormatVersion;

    /// <summary>Caps simultaneous in-flight Roslyn compilations during cold builds so large
    /// multi-assembly projects saturate multi-core hosts without accumulating dozens of concurrent
    /// syntax/semantic graphs in RAM.</summary>
    static readonly int MaxConcurrentCompiles = Math.Clamp(Environment.ProcessorCount * 3 / 4, 2, 12);

    /// <summary>Bounded DAG worker threads (fast cache hits run without taking a Roslyn compile slot).</summary>
    static readonly int MaxDagWorkers = Math.Clamp(Environment.ProcessorCount, 2, 12);

    /// <summary>Source file count threshold above which per-assembly Roslyn <c>concurrentBuild</c> is enabled.</summary>
    const int ConcurrentBuildSourceThreshold = 24;

    /// <summary>Total source byte threshold above which per-assembly Roslyn <c>concurrentBuild</c>
    /// is enabled even when the assembly has few files (e.g. large generated tables or code files).</summary>
    const long ConcurrentBuildBytesThreshold = 128 * 1024;

    /// <summary>Source file threshold above which per-assembly source hashing/parsing fans out across the ThreadPool.</summary>
    const int ParallelSourceFileThreshold = 16;

    readonly ConcurrentDictionary<string, AssemblyState> _states = new();
    readonly ILPostProcessing _ilpp = new();
    readonly ConcurrentDictionary<string, FileReference> _fileReferences = new();
    readonly object _lock = new();

    /// <summary>Whether the most recent IL post-processing pass confirmed its collectible
    /// <see cref="System.Runtime.Loader.AssemblyLoadContext"/> was reclaimed before returning.</summary>
    public bool LastIlppUnloadCollected => _ilpp.LastUnloadCollected;

    sealed class AssemblyState
    {
        public CSharpParseOptions? ParseOptions;
        public Dictionary<string, SourceFile> Sources = new();
        public CSharpCompilation? Compilation;
        public string? Key;
        public AssemblyResult? Result;
        /// <summary>On-disk path to the emitted reference assembly (<c>.ref.dll</c>), so
        /// <see cref="Interface"/> can be released after a compile and reloaded lazily on demand.</summary>
        public string? RefDll;
        /// <summary>The reference assembly image, referenced by dependents.</summary>
        public MetadataReference? Interface;
        /// <summary>The source generators' driver, kept warm across compiles.</summary>
        public GeneratorDriver? Generators;
        public string? GeneratorsKey;
        /// <summary><see cref="Compilation"/> with the generated sources: what was emitted.</summary>
        public CSharpCompilation? Generated;
        /// <summary>True when <see cref="DefinesDerivedPropBagAttr"/> and
        /// <see cref="DefinesDerivedUxmlAttr"/> reflect the current <see cref="RefDll"/>.</summary>
        public bool DefinesDerivedScanned;
        /// <summary>Transitive flag: this assembly or one of its dependencies declares a custom
        /// attribute deriving from <c>Unity.Properties.GeneratePropertyBag*Attribute</c>.</summary>
        public bool DefinesDerivedPropBagAttr;
        /// <summary>Transitive flag: this assembly or one of its dependencies declares a custom
        /// attribute deriving from <c>UnityEngine.UIElements.Uxml*Attribute</c>.</summary>
        public bool DefinesDerivedUxmlAttr;

        public void ReleaseTransient(bool releaseInterface)
        {
            lock (this)
            {
                Compilation = null;
                Generated = null;
                Generators = null;
                GeneratorsKey = null;
                if (releaseInterface) Interface = null;
                foreach (var source in Sources.Values)
                {
                    source.Tree = null;
                    source.PendingBytes = null;
                }
            }
        }
    }

    sealed class SourceFile
    {
        public required (long, long) Stamp;
        public required string Hash;
        /// <summary>Single-pass vectorized scan hints computed from the file's raw bytes.</summary>
        public SourceScanHints Hints = SourceScanHints.All;
        /// <summary>True when <see cref="Hints"/> was scanned from the current file contents.</summary>
        public bool HintsScanned;
        /// <summary>Parsed only when the assembly is compiled: a cache hit needs the hash alone.</summary>
        public SyntaxTree? Tree;
        /// <summary>Transient file bytes retained from hashing through parsing and source-store
        /// persistence within a single compile, avoiding triple disk reads and SHA-256 passes.</summary>
        public byte[]? PendingBytes;
    }

    sealed class FileReference
    {
        public required (long, long) Stamp;
        public required bool WasRacy;
        public required string ContentHash;
        public required MetadataReference Reference;
    }

    /// <summary>Per-<see cref="Compile"/> batch caches shared across all assemblies in the DAG:
    /// precomputed reference identity blocks, deduplicated <see cref="MetadataReference"/> instances,
    /// and cached <see cref="System.Diagnostics.ConditionalAttribute"/> metadata scans.</summary>
    sealed class CompileBatch
    {
        public readonly FileHashCache HashCache;
        public readonly ConcurrentDictionary<(bool Optimize, bool AllowUnsafe, string ResponseKey), ParsedCommandLine> CliCache = new();
        public readonly string BclIdentitiesBlock;
        public readonly string NetStandardIdentitiesBlock;
        public readonly string EngineIdentitiesBlock;
        public readonly string RuntimeEngineIdentitiesBlock;
        public readonly string RequestOptionsBlock;
        public readonly string RequestAnalyzersBlock;
        public readonly bool RequestAnalyzersDefineIndependent;

        readonly ConcurrentDictionary<string, Lazy<MetadataReference>> _sharedRefs = new(StringComparer.Ordinal);
        readonly ConcurrentDictionary<string, Lazy<DefineSensitivityCache.PeMetadataHints>> _peMetadataHints = new(StringComparer.Ordinal);
        readonly Lazy<MetadataReference[]> _bclRefs;
        readonly Lazy<MetadataReference[]> _netStandardRefs;
        readonly Lazy<MetadataReference[]> _engineRefs;
        readonly Lazy<MetadataReference[]> _runtimeEngineRefs;
        readonly Lazy<ImmutableArray<string>> _bclConditionals;
        readonly Lazy<ImmutableArray<string>> _netStandardConditionals;
        readonly Lazy<ImmutableArray<string>> _engineConditionals;
        readonly Lazy<ImmutableArray<string>> _runtimeEngineConditionals;
        readonly Lazy<string> _sourcesStoreDir;
        public readonly bool HasPropertyBagGenerator;
        public readonly bool HasUxmlGenerator;
        public readonly string[] ExistingRequestAnalyzers;
        public readonly bool IsWarmCache;

        public CompileBatch(CompileRequest request, FileHashCache hashCache)
        {
            HashCache = hashCache;
            var sourcesDir = Path.Combine(request.CacheDir, "sources");
            _sourcesStoreDir = new Lazy<string>(() =>
            {
                Directory.CreateDirectory(sourcesDir);
                return sourcesDir;
            }, LazyThreadSafetyMode.ExecutionAndPublication);

            IsWarmCache = hashCache.HasPersistedEntries;
            PrewarmFileIdentities(request, hashCache);

            BclIdentitiesBlock = JoinIdentities(request.BclReferences, hashCache);
            NetStandardIdentitiesBlock = JoinIdentities(request.NetStandardReferences, hashCache);
            EngineIdentitiesBlock = JoinIdentities(request.EngineReferences, hashCache);
            RuntimeEngineIdentitiesBlock = JoinIdentities(request.RuntimeEngineReferences, hashCache);

            var optSb = new StringBuilder();
            foreach (var option in request.CompilerOptions)
                optSb.Append(option).Append('\n');
            RequestOptionsBlock = optSb.ToString();

            var analyzerSb = new StringBuilder();
            foreach (var analyzer in request.Analyzers)
                analyzerSb.Append("analyzer ").Append(hashCache.GetFileIdentity(analyzer)).Append('\n');
            RequestAnalyzersBlock = analyzerSb.ToString();

            RequestAnalyzersDefineIndependent = DefineSensitivityCache.AreRequestAnalyzersEligible(request.Analyzers);
            var existingAnalyzers = new List<string>(request.Analyzers.Count);
            HashSet<string>? seenAnalyzers = request.Analyzers.Count > 1 ? new HashSet<string>(StringComparer.Ordinal) : null;
            foreach (var analyzer in request.Analyzers)
            {
                if (seenAnalyzers != null && !seenAnalyzers.Add(analyzer)) continue;
                if (!File.Exists(analyzer)) continue;
                existingAnalyzers.Add(analyzer);
                var fileName = Path.GetFileName(analyzer);
                if (string.Equals(fileName, "Unity.Properties.SourceGenerator.dll", StringComparison.OrdinalIgnoreCase))
                    HasPropertyBagGenerator = true;
                else if (string.Equals(fileName, "Unity.UIToolkit.SourceGenerator.dll", StringComparison.OrdinalIgnoreCase))
                    HasUxmlGenerator = true;
            }
            ExistingRequestAnalyzers = existingAnalyzers.Count == 0 ? Array.Empty<string>() : existingAnalyzers.ToArray();

            _bclRefs = new Lazy<MetadataReference[]>(() => BuildRefs(request.BclReferences), LazyThreadSafetyMode.ExecutionAndPublication);
            _netStandardRefs = new Lazy<MetadataReference[]>(() => BuildRefs(request.NetStandardReferences), LazyThreadSafetyMode.ExecutionAndPublication);
            _engineRefs = new Lazy<MetadataReference[]>(() => BuildRefs(request.EngineReferences), LazyThreadSafetyMode.ExecutionAndPublication);
            _runtimeEngineRefs = new Lazy<MetadataReference[]>(() => BuildRefs(request.RuntimeEngineReferences), LazyThreadSafetyMode.ExecutionAndPublication);

            _bclConditionals = new Lazy<ImmutableArray<string>>(() => UnionConditionals(request.BclReferences), LazyThreadSafetyMode.ExecutionAndPublication);
            _netStandardConditionals = new Lazy<ImmutableArray<string>>(() => UnionConditionals(request.NetStandardReferences), LazyThreadSafetyMode.ExecutionAndPublication);
            _engineConditionals = new Lazy<ImmutableArray<string>>(() => UnionConditionals(request.EngineReferences), LazyThreadSafetyMode.ExecutionAndPublication);
            _runtimeEngineConditionals = new Lazy<ImmutableArray<string>>(() => UnionConditionals(request.RuntimeEngineReferences), LazyThreadSafetyMode.ExecutionAndPublication);
        }

        static void PrewarmFileIdentities(CompileRequest request, FileHashCache hashCache)
        {
            var unique = new HashSet<string>(StringComparer.Ordinal);
            foreach (var p in request.BclReferences) if (!string.IsNullOrEmpty(p)) unique.Add(p);
            foreach (var p in request.NetStandardReferences) if (!string.IsNullOrEmpty(p)) unique.Add(p);
            foreach (var p in request.EngineReferences) if (!string.IsNullOrEmpty(p)) unique.Add(p);
            foreach (var p in request.RuntimeEngineReferences) if (!string.IsNullOrEmpty(p)) unique.Add(p);
            foreach (var p in request.Analyzers) if (!string.IsNullOrEmpty(p)) unique.Add(p);
            foreach (var asm in request.Assemblies)
            {
                foreach (var p in asm.Plugins) if (!string.IsNullOrEmpty(p)) unique.Add(p);
                foreach (var a in asm.AliasedReferences) if (!string.IsNullOrEmpty(a.Path)) unique.Add(a.Path);
                foreach (var p in asm.Analyzers) if (!string.IsNullOrEmpty(p)) unique.Add(p);
            }
            if (unique.Count == 0) return;
            if (unique.Count >= ParallelSourceFileThreshold)
                Parallel.ForEach(unique, p => hashCache.GetFileIdentity(p));
            else
                foreach (var p in unique) hashCache.GetFileIdentity(p);
        }

        static string JoinIdentities(List<string> paths, FileHashCache hashCache)
        {
            if (paths.Count == 0) return "";
            var sb = new StringBuilder(paths.Count * 96);
            foreach (var path in paths)
                sb.Append(hashCache.GetFileIdentity(path)).Append('\n');
            return sb.ToString();
        }

        MetadataReference[] BuildRefs(List<string> paths)
        {
            if (paths.Count == 0) return Array.Empty<MetadataReference>();
            var arr = new MetadataReference[paths.Count];
            for (int i = 0; i < paths.Count; i++)
                arr[i] = GetFileRef(paths[i]);
            return arr;
        }

        ImmutableArray<string> UnionConditionals(List<string> paths)
        {
            if (paths.Count == 0) return ImmutableArray<string>.Empty;
            var set = new HashSet<string>(StringComparer.Ordinal);
            foreach (var path in paths)
            {
                foreach (var sym in GetFileConditionalSymbols(path))
                    set.Add(sym);
            }
            if (set.Count == 0) return ImmutableArray<string>.Empty;
            var arr = set.ToArray();
            Array.Sort(arr, StringComparer.Ordinal);
            return ImmutableArray.Create(arr);
        }

        public MetadataReference GetFileRef(string path) =>
            _sharedRefs.GetOrAdd(path, static p => new Lazy<MetadataReference>(
                () => MetadataReference.CreateFromFile(p),
                LazyThreadSafetyMode.ExecutionAndPublication)).Value;

        public MetadataReference[] GetBclRefs(bool netStandard) =>
            netStandard ? _netStandardRefs.Value : _bclRefs.Value;

        public MetadataReference[] GetEngineRefs(AssemblySpec spec) =>
            spec.NoEngineReferences ? Array.Empty<MetadataReference>()
            : spec.EditorOnly ? _engineRefs.Value
            : _runtimeEngineRefs.Value;

        public DefineSensitivityCache.PeMetadataHints GetPeMetadataHints(string path) =>
            _peMetadataHints.GetOrAdd(path, static p => new Lazy<DefineSensitivityCache.PeMetadataHints>(
                () => DefineSensitivityCache.ScanMetadataHintsFromFile(p),
                LazyThreadSafetyMode.ExecutionAndPublication)).Value;

        public void RecordPeMetadataHints(string path, DefineSensitivityCache.PeMetadataHints hints) =>
            _peMetadataHints[path] = new Lazy<DefineSensitivityCache.PeMetadataHints>(hints);

        public ImmutableArray<string> GetFileConditionalSymbols(string path) =>
            GetPeMetadataHints(path).ConditionalSymbols;

        public (bool DerivedPropBag, bool DerivedUxml) GetPluginDerivedGeneratorAttrs(AssemblySpec spec)
        {
            bool derivedPropBag = false;
            bool derivedUxml = false;
            foreach (var plugin in spec.Plugins)
            {
                var hints = GetPeMetadataHints(plugin);
                derivedPropBag |= hints.DefinesDerivedPropertyBagAttribute;
                derivedUxml |= hints.DefinesDerivedUxmlAttribute;
                if (derivedPropBag && derivedUxml) return (true, true);
            }
            foreach (var aliased in spec.AliasedReferences)
            {
                var hints = GetPeMetadataHints(aliased.Path);
                derivedPropBag |= hints.DefinesDerivedPropertyBagAttribute;
                derivedUxml |= hints.DefinesDerivedUxmlAttribute;
                if (derivedPropBag && derivedUxml) return (true, true);
            }
            return (derivedPropBag, derivedUxml);
        }

        public void CollectReferenceConditionalSymbols(
            AssemblySpec spec,
            AssemblyResult[] dependencies,
            Func<string, string?> getDepRefDll,
            HashSet<string> sink)
        {
            foreach (var sym in (spec.NetStandard ? _netStandardConditionals.Value : _bclConditionals.Value))
                sink.Add(sym);
            if (!spec.NoEngineReferences)
            {
                foreach (var sym in (spec.EditorOnly ? _engineConditionals.Value : _runtimeEngineConditionals.Value))
                    sink.Add(sym);
            }
            foreach (var plugin in spec.Plugins)
                foreach (var sym in GetFileConditionalSymbols(plugin))
                    sink.Add(sym);
            foreach (var aliased in spec.AliasedReferences)
                foreach (var sym in GetFileConditionalSymbols(aliased.Path))
                    sink.Add(sym);
            foreach (var dep in dependencies)
            {
                var refDll = getDepRefDll(dep.Name);
                if (!string.IsNullOrEmpty(refDll))
                {
                    foreach (var sym in GetFileConditionalSymbols(refDll))
                        sink.Add(sym);
                }
            }
        }

        public string EnsureSourcesStoreDir() => _sourcesStoreDir.Value;
    }

    public CompileResponse Compile(CompileRequest request)
    {
        lock (_lock)
        {
            var watch = Stopwatch.StartNew();
            var hashCache = FileHashCache.Load(request.CacheDir);
            var batch = new CompileBatch(request, hashCache);
            using var compileSlots = new SemaphoreSlim(MaxConcurrentCompiles, MaxConcurrentCompiles);
            int count = request.Assemblies.Count;
            var resultsByIndex = new AssemblyResult[count];
            try
            {
                if (count > 0)
                {
                    RunDagCompiled(request, batch, compileSlots, resultsByIndex);
                }
                var results = new Dictionary<string, AssemblyResult>(count, StringComparer.Ordinal);
                for (int i = 0; i < count; i++)
                    results[request.Assemblies[i].Name] = resultsByIndex[i];
                _ilpp.Run(request, results, PostProcessingReferences, hashCache);
            }
            finally
            {
                hashCache.SaveIfDirty();
                // Always release Roslyn compilations, syntax trees, generator drivers, and metadata
                // references (even on failure) so transient compiler state never leaks across calls;
                // lightweight keys, results, source stamps/hashes, and .ref.dll paths stay in _states.
                ReleaseTransientStateLocked();
            }
            var response = new CompileResponse();
            for (int i = 0; i < count; i++)
            {
                var result = resultsByIndex[i];
                response.Assemblies.Add(result);
                switch (result.Status)
                {
                    case "compiled": response.Compiled++; break;
                    case "cached": response.Cached++; break;
                    case "failed": response.Failed++; break;
                }
            }
            if (response.Compiled >= 4)
            {
                // Multi-assembly cold build: reclaim Roslyn syntax/semantic/emit garbage before the
                // host proceeds to assembly adaptation and scene load so Peak HWM does not stack.
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
            response.Milliseconds = watch.ElapsedMilliseconds;
            return response;
        }
    }

    /// <summary>Executes the assembly compilation DAG using a bounded worker pool ordered by
    /// critical-path priority (longest downstream chain + dependent weight + source file count),
    /// ensuring root/core assemblies unblock downstream waves immediately.</summary>
    void RunDagCompiled(
        CompileRequest request,
        CompileBatch batch,
        SemaphoreSlim compileSlots,
        AssemblyResult[] resultsByIndex)
    {
        int count = request.Assemblies.Count;
        var nameToIndex = new Dictionary<string, int>(count, StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
            nameToIndex[request.Assemblies[i].Name] = i;

        var inRequestDeps = new int[count][];
        var dependents = new List<int>[count];
        for (int i = 0; i < count; i++) dependents[i] = new List<int>();
        var remainingDeps = new int[count];

        for (int i = 0; i < count; i++)
        {
            var spec = request.Assemblies[i];
            if (spec.References.Count == 0)
            {
                inRequestDeps[i] = Array.Empty<int>();
                continue;
            }
            var deps = new List<int>(spec.References.Count);
            HashSet<int>? seen = null;
            foreach (var r in spec.References)
            {
                if (!nameToIndex.TryGetValue(r, out int depIdx) || depIdx == i)
                    continue;
                if (deps.Count > 0)
                {
                    seen ??= new HashSet<int>(deps);
                    if (!seen.Add(depIdx)) continue;
                }
                deps.Add(depIdx);
                dependents[depIdx].Add(i);
            }
            inRequestDeps[i] = deps.Count == 0 ? Array.Empty<int>() : deps.ToArray();
            remainingDeps[i] = inRequestDeps[i].Length;
        }

        // Compute critical-path height and immediate+transitive downstream weight for priority scheduling.
        var height = new int[count];
        var weight = new int[count];
        var visitState = new byte[count]; // 0 = unvisited, 1 = visiting, 2 = done
        void ComputeMetrics(int u)
        {
            if (visitState[u] != 0) return;
            visitState[u] = 1;
            int maxChildHeight = 0;
            int childWeight = 0;
            foreach (var v in dependents[u])
            {
                if (visitState[v] == 0) ComputeMetrics(v);
                if (visitState[v] == 2)
                {
                    if (height[v] + 1 > maxChildHeight) maxChildHeight = height[v] + 1;
                    childWeight = Math.Min(999, childWeight + 1 + weight[v]);
                }
            }
            height[u] = maxChildHeight;
            weight[u] = childWeight;
            visitState[u] = 2;
        }
        for (int i = 0; i < count; i++) ComputeMetrics(i);

        var priorities = new long[count];
        for (int i = 0; i < count; i++)
        {
            priorities[i] = ((long)height[i] * 1_000_000L)
                + ((long)Math.Min(weight[i], 999) * 1_000L)
                + Math.Min(request.Assemblies[i].Sources.Count, 999);
        }

        // On warm runs where persisted file hashes already exist, pre-stat all source files across
        // all assemblies in one parallel wave so deep dependency chains do not serialize stat calls
        // on cache hits (file-hash cache hits retain no byte buffers in memory).
        (List<(string Path, SourceFile File)> Sources, long TotalBytes)[]? prewarmed = null;
        if (batch.IsWarmCache && count >= 4)
        {
            prewarmed = new (List<(string Path, SourceFile File)>, long)[count];
            Parallel.For(0, count, i =>
            {
                try
                {
                    var spec = request.Assemblies[i];
                    var state = _states.GetOrAdd(spec.Name, _ => new AssemblyState());
                    var cmd = CommandLine(spec, request, batch.CliCache, concurrentBuild: spec.Sources.Count >= ConcurrentBuildSourceThreshold);
                    if (cmd.Errors.Count > 0) return;
                    if (state.ParseOptions == null || !state.ParseOptions.Equals(cmd.Parse))
                    {
                        state.ParseOptions = cmd.Parse;
                        state.Sources.Clear();
                        state.Compilation = null;
                        state.Generated = null;
                        state.Generators = null;
                    }
                    var sources = UpdateSources(state, spec.Sources, cmd.Parse, batch.HashCache, out long totalBytes);
                    // Drop any raw file bytes read on dirty/racy warm misses immediately so pre-stat
                    // never accumulates source buffers across all assemblies in RAM simultaneously.
                    ClearPendingBytes(sources);
                    prewarmed[i] = (sources, totalBytes);
                }
                catch
                {
                    // Fall back to CompileOne's normal per-assembly error handling.
                    prewarmed[i] = default;
                }
            });
        }

        var queueLock = new object();
        var ready = new PriorityQueue<int, long>(count);
        for (int i = 0; i < count; i++)
        {
            if (remainingDeps[i] == 0)
                ready.Enqueue(i, -priorities[i]);
        }

        int completed = 0;
        int inFlight = 0;
        bool faulted = false;
        int workerCount = Math.Min(count, MaxDagWorkers);
        var workers = new Task[workerCount];
        try
        {
            for (int w = 0; w < workerCount; w++)
            {
                workers[w] = Task.Run(() =>
                {
                    while (true)
                    {
                        int idx;
                        lock (queueLock)
                        {
                            while (ready.Count == 0)
                            {
                                if (faulted || completed == count || inFlight == 0)
                                    return;
                                Monitor.Wait(queueLock);
                            }
                            if (faulted)
                                return;
                            idx = ready.Dequeue();
                            inFlight++;
                        }

                        AssemblyResult res;
                        try
                        {
                            var depIndices = inRequestDeps[idx];
                            var depResults = depIndices.Length == 0
                                ? Array.Empty<AssemblyResult>()
                                : new AssemblyResult[depIndices.Length];
                            for (int d = 0; d < depIndices.Length; d++)
                                depResults[d] = resultsByIndex[depIndices[d]];

                            var pw = prewarmed != null ? prewarmed[idx] : default;
                            res = CompileOne(request.Assemblies[idx], request, depResults, compileSlots, batch, pw.Sources, pw.TotalBytes);
                        }
                        catch
                        {
                            lock (queueLock)
                            {
                                faulted = true;
                                inFlight--;
                                Monitor.PulseAll(queueLock);
                            }
                            throw;
                        }

                        lock (queueLock)
                        {
                            resultsByIndex[idx] = res;
                            inFlight--;
                            completed++;
                            foreach (var dep in dependents[idx])
                            {
                                if (--remainingDeps[dep] == 0)
                                    ready.Enqueue(dep, -priorities[dep]);
                            }
                            Monitor.PulseAll(queueLock);
                        }
                    }
                });
            }
            Task.WaitAll(workers);
        }
        finally
        {
            if (prewarmed != null)
            {
                for (int i = 0; i < count; i++)
                {
                    if (prewarmed[i].Sources != null)
                        ClearPendingBytes(prewarmed[i].Sources);
                }
            }
        }

        // Defensive fallback for malformed cyclic graphs so every assembly still gets a result.
        for (int i = 0; i < count; i++)
        {
            if (resultsByIndex[i] == null)
            {
                var deps = inRequestDeps[i]
                    .Where(d => resultsByIndex[d] != null)
                    .Select(d => resultsByIndex[d])
                    .ToArray();
                resultsByIndex[i] = CompileOne(request.Assemblies[i], request, deps, compileSlots, batch);
            }
        }
    }

    /// <summary>Releases transient Roslyn compilations, syntax trees, generator drivers, and
    /// metadata references while preserving per-assembly keys, results, source stamps/hashes, and
    /// reference-assembly paths for incremental recompiles and Edit and Continue.</summary>
    public void ReleaseMemory()
    {
        lock (_lock)
        {
            ReleaseTransientStateLocked();
        }
    }

    /// <summary>Releases transient state and clears source/parse caches (used when transitioning
    /// into Play mode without active hot-reload state); per-assembly keys, results, and
    /// <c>.ref.dll</c> paths remain so a subsequent compile still detects unchanged outputs.</summary>
    public void ReleaseStartupCaches()
    {
        lock (_lock)
        {
            foreach (var state in _states.Values)
            {
                lock (state)
                {
                    state.Compilation = null;
                    state.Generated = null;
                    state.Generators = null;
                    state.GeneratorsKey = null;
                    state.Interface = null;
                    state.ParseOptions = null;
                    state.Sources.Clear();
                }
            }
            _fileReferences.Clear();
            _ilpp.ReleaseMemory();
        }
    }

    /// <summary>Diagnostic counts of retained transient Roslyn objects (used by unit tests).</summary>
    public (int Compilations, int SyntaxTrees, int Interfaces, int FileReferences, int CachedSources) GetRetentionStats()
    {
        lock (_lock)
        {
            int compilations = 0, trees = 0, interfaces = 0, sources = 0;
            foreach (var state in _states.Values)
            {
                lock (state)
                {
                    if (state.Compilation != null || state.Generated != null || state.Generators != null) compilations++;
                    if (state.Interface != null) interfaces++;
                    sources += state.Sources.Count;
                    foreach (var s in state.Sources.Values)
                        if (s.Tree != null) trees++;
                }
            }
            return (compilations, trees, interfaces, _fileReferences.Count, sources);
        }
    }

    void ReleaseTransientStateLocked()
    {
        foreach (var state in _states.Values)
            state.ReleaseTransient(releaseInterface: true);
        _fileReferences.Clear();
        _ilpp.ReleaseMemory();
    }

    AssemblyResult CompileOne(
        AssemblySpec spec,
        CompileRequest request,
        AssemblyResult[] dependencies,
        SemaphoreSlim compileSlots,
        CompileBatch batch,
        List<(string Path, SourceFile File)>? prewarmedSources = null,
        long prewarmedTotalBytes = 0)
    {
        var watch = Stopwatch.StartNew();
        var hashCache = batch.HashCache;
        var state = _states.GetOrAdd(spec.Name, _ => new AssemblyState());
        var result = new AssemblyResult { Name = spec.Name };
        List<(string Path, SourceFile File)>? sources = prewarmedSources;
        try
        {
            var failed = dependencies.FirstOrDefault(d => d.Status is "failed" or "skipped");
            if (failed != null)
            {
                if (sources != null) ClearPendingBytes(sources);
                result.Status = "skipped";
                result.Errors.Add(new DiagnosticInfo { Id = "UNBOUND0001", Message = $"reference {failed.Name} did not compile" });
                return result;
            }

            var initialCmd = CommandLine(spec, request, batch.CliCache, concurrentBuild: spec.Sources.Count >= ConcurrentBuildSourceThreshold);
            if (initialCmd.Errors.Count > 0)
            {
                if (sources != null) ClearPendingBytes(sources);
                result.Errors.AddRange(initialCmd.Errors.Select(d => ToInfo(d, request.DisabledModules)));
                return Done(result, "failed", watch);
            }
            var parseOptions = initialCmd.Parse;
            if (state.ParseOptions == null || !state.ParseOptions.Equals(parseOptions))
            {
                state.ParseOptions = parseOptions;
                state.Sources.Clear();
                state.Compilation = null;
                state.Generated = null;
                state.Generators = null;
                sources = null;
            }
            long totalSourceBytes;
            if (sources != null)
            {
                totalSourceBytes = prewarmedTotalBytes;
            }
            else
            {
                sources = UpdateSources(state, spec.Sources, parseOptions, hashCache, out totalSourceBytes);
            }
            bool concurrentBuild = spec.Sources.Count >= ConcurrentBuildSourceThreshold || totalSourceBytes >= ConcurrentBuildBytesThreshold;
            var commandLine = concurrentBuild == (spec.Sources.Count >= ConcurrentBuildSourceThreshold)
                ? initialCmd
                : CommandLine(spec, request, batch.CliCache, concurrentBuild: concurrentBuild);

            var (baseKey, key) = Keys(spec, request, sources, dependencies, commandLine.RuleSet, batch);
            if (state.Key == key && state.Result != null && File.Exists(state.Result.Dll)
                && (state.Interface != null || (!string.IsNullOrEmpty(state.RefDll) && File.Exists(state.RefDll))))
            {
                ClearPendingBytes(sources);
                return Done(state.Result, "unchanged", watch);
            }

            var dir = Path.Combine(request.CacheDir, spec.Name);
            var dll = Path.Combine(dir, key + ".dll");
            var pdb = Path.Combine(dir, key + ".pdb");
            var refDll = Path.Combine(dir, key + ".ref.dll");
            // The compile's warnings: a cached output reports them as its compile did.
            var warnings = Path.Combine(dir, key + ".warnings.json");
            result.Dll = dll;
            result.Pdb = pdb;
            if (File.Exists(dll) && File.Exists(pdb) && File.Exists(refDll) && ReadWarnings(warnings) is { } stored)
            {
                ClearPendingBytes(sources);
                result.WarningList = stored;
                result.Warnings = stored.Count;
                result.InterfaceHash = hashCache.GetHash(refDll);
                state.RefDll = refDll;
                state.Interface = null;
                state.Key = key;
                state.Result = result;
                state.DefinesDerivedScanned = false;
                state.DefinesDerivedPropBagAttr = false;
                state.DefinesDerivedUxmlAttr = false;
                // The warm compilation is stale now; it is rebuilt on the next real compile.
                state.Compilation = null;
                state.Generated = null;
                return Done(result, "cached", watch);
            }

            // Two-level target-switch define-sensitivity cache lookup: when all non-define inputs
            // match and none of the assembly's sensitive #if/#elif or [Conditional] defines changed
            // truth value, reuse the previously emitted artifacts directly without invoking Roslyn.
            bool canUseDefineIndex = batch.RequestAnalyzersDefineIndependent && spec.Analyzers.Count == 0;
            HashSet<string>? activeDefines = null;
            string? defineIndexPath = null;
            if (canUseDefineIndex)
            {
                defineIndexPath = DefineSensitivityCache.IndexPath(dir, baseKey);
                activeDefines = new HashSet<string>(parseOptions.PreprocessorSymbolNames, StringComparer.Ordinal);
                if (DefineSensitivityCache.TryLookup(defineIndexPath, activeDefines) is { } hitKey)
                {
                    var hitDll = Path.Combine(dir, hitKey + ".dll");
                    var hitPdb = Path.Combine(dir, hitKey + ".pdb");
                    var hitRefDll = Path.Combine(dir, hitKey + ".ref.dll");
                    var hitWarnings = Path.Combine(dir, hitKey + ".warnings.json");
                    if (File.Exists(hitDll) && File.Exists(hitPdb) && File.Exists(hitRefDll)
                        && ReadWarnings(hitWarnings) is { } hitStored)
                    {
                        ClearPendingBytes(sources);
                        result.Dll = hitDll;
                        result.Pdb = hitPdb;
                        result.WarningList = hitStored;
                        result.Warnings = hitStored.Count;
                        result.InterfaceHash = hashCache.GetHash(hitRefDll);
                        state.RefDll = hitRefDll;
                        state.Interface = null;
                        state.Key = key;
                        state.Result = result;
                        state.DefinesDerivedScanned = false;
                        state.DefinesDerivedPropBagAttr = false;
                        state.DefinesDerivedUxmlAttr = false;
                        state.Compilation = null;
                        state.Generated = null;
                        return Done(result, "cached", watch);
                    }
                }
            }

            compileSlots.Wait();
            try
            {
                var bclRefs = batch.GetBclRefs(spec.NetStandard);
                var engineRefs = batch.GetEngineRefs(spec);
                var references = new List<MetadataReference>(
                    bclRefs.Length + engineRefs.Length + spec.Plugins.Count + spec.AliasedReferences.Count + dependencies.Length);
                references.AddRange(bclRefs);
                references.AddRange(engineRefs);
                foreach (var path in spec.Plugins)
                    references.Add(batch.GetFileRef(path));
                foreach (var aliased in spec.AliasedReferences)
                    references.Add(batch.GetFileRef(aliased.Path).WithAliases(new[] { aliased.Alias }));
                foreach (var dependency in dependencies)
                    references.Add(GetInterfaceReference(dependency.Name));

                var compilation = UpdateCompilation(state, spec, request, sources, references, commandLine.Compilation);

                // Sound two-stage pre-screening of built-in Unity source generators:
                // 1) Vectorized raw-byte hints narrow candidate trees;
                // 2) Declaration-header AST verification eliminates false positives from string
                //    literals (e.g. "\u00A0") and comments while remaining exact for unicode-escaped
                //    identifiers and `using` aliases;
                // 3) Metadata inspection of referenced plugins and script dependencies preserves
                //    any custom attribute subclasses.
                bool allowPropBag = false;
                bool allowUxml = false;
                if (spec.Analyzers.Count == 0 && (batch.HasPropertyBagGenerator || batch.HasUxmlGenerator))
                {
                    bool depDerivedPropBag = false;
                    bool depDerivedUxml = false;
                    foreach (var dependency in dependencies)
                    {
                        bool depScanned = false;
                        if (_states.TryGetValue(dependency.Name, out var depSt) && depSt.DefinesDerivedScanned)
                        {
                            depScanned = true;
                            depDerivedPropBag |= depSt.DefinesDerivedPropBagAttr;
                            depDerivedUxml |= depSt.DefinesDerivedUxmlAttr;
                        }
                        if (!depScanned && (!depDerivedPropBag || !depDerivedUxml))
                        {
                            var depRefDll = GetRefDllPath(dependency.Name);
                            if (!string.IsNullOrEmpty(depRefDll))
                            {
                                var depHints = batch.GetPeMetadataHints(depRefDll);
                                depDerivedPropBag |= depHints.DefinesDerivedPropertyBagAttribute;
                                depDerivedUxml |= depHints.DefinesDerivedUxmlAttribute;
                            }
                        }
                        if (depDerivedPropBag && depDerivedUxml) break;
                    }
                    var (pluginPropBag, pluginUxml) = batch.GetPluginDerivedGeneratorAttrs(spec);
                    allowPropBag = depDerivedPropBag || pluginPropBag;
                    allowUxml = depDerivedUxml || pluginUxml;

                    if ((!allowPropBag && batch.HasPropertyBagGenerator) || (!allowUxml && batch.HasUxmlGenerator))
                    {
                        List<SyntaxTree>? candidateTrees = null;
                        bool anyPropHint = false, anyUxmlHint = false;
                        for (int i = 0; i < sources.Count; i++)
                        {
                            var h = sources[i].File.Hints;
                            bool pHit = !allowPropBag && batch.HasPropertyBagGenerator && (h & SourceScanHints.MayUsePropertyBagGenerator) != 0;
                            bool uHit = !allowUxml && batch.HasUxmlGenerator && (h & SourceScanHints.MayUseUxmlGenerator) != 0;
                            if (pHit || uHit)
                            {
                                anyPropHint |= pHit;
                                anyUxmlHint |= uHit;
                                candidateTrees ??= new List<SyntaxTree>();
                                if (sources[i].File.Tree != null)
                                    candidateTrees.Add(sources[i].File.Tree!);
                            }
                        }
                        if (candidateTrees != null)
                        {
                            var (hasProp, hasUxml) = FinalizerGuard.ScanParsedTreesForGeneratorAttributes(
                                candidateTrees, anyPropHint, anyUxmlHint);
                            allowPropBag |= hasProp;
                            allowUxml |= hasUxml;
                        }
                    }
                }
                else
                {
                    allowPropBag = true;
                    allowUxml = true;
                }

                var generatorDiagnostics = new List<Diagnostic>();
                compilation = WithGenerators(state, spec, request, compilation, generatorDiagnostics, allowPropBag, allowUxml, batch.ExistingRequestAnalyzers);
                if (request.PinPinvokeCallbacks)
                    compilation = PInvokeCallbackPinner.Apply(compilation, parseOptions);
                using var peStream = new MemoryStream(32 * 1024);
                using var pdbStream = new MemoryStream(16 * 1024);
                using var refStream = new MemoryStream(8 * 1024);
                EmitResult? Emit(CSharpCompilation c, out IReadOnlyList<Diagnostic>? early)
                {
                    var preParse = c.GetParseDiagnostics();
                    if (preParse.Any(d => d.Severity == DiagnosticSeverity.Error))
                    {
                        early = preParse;
                        return null;
                    }
                    peStream.SetLength(0);
                    pdbStream.SetLength(0);
                    refStream.SetLength(0);
                    var r = c.Emit(
                        peStream,
                        pdbStream,
                        metadataPEStream: refStream,
                        options: new EmitOptions(
                            debugInformationFormat: DebugInformationFormat.PortablePdb,
                            // The name the PDB is stored under next to the DLL, where the runtime looks
                            // for the file and line information of stack traces.
                            pdbFilePath: key + ".pdb",
                            includePrivateMembers: false));
                    if (!r.Success)
                    {
                        early = FailedEarlyStage(c);
                        if (early != null) return null;
                    }
                    early = null;
                    return r;
                }
                var emittedCompilation = compilation;
                var emit = Emit(emittedCompilation, out var failedStage);
                if ((emit == null || !emit.Success) && spec.UpdatesMovedTypes
                    && MovedTypes.Update(emittedCompilation, failedStage ?? emit!.Diagnostics) is { } updated)
                {
                    emittedCompilation = updated;
                    emit = Emit(emittedCompilation, out failedStage);
                }
                if (emit == null || !emit.Success)
                {
                    var candidate = emittedCompilation;
                    var candidateDiags = failedStage ?? emit!.Diagnostics;
                    // Declaration-stage failures stop before method bodies are bound, so allow up
                    // to 3 passes to disambiguate declarations first and method bodies second.
                    for (int pass = 0; pass < 3; pass++)
                    {
                        var disambiguated = InternalTypeAmbiguity.Resolve(candidate, candidateDiags);
                        if (disambiguated == null) break;
                        var retryEmit = Emit(disambiguated, out var retryFailedStage);
                        if (retryEmit != null && retryEmit.Success)
                        {
                            emittedCompilation = disambiguated;
                            emit = retryEmit;
                            failedStage = retryFailedStage;
                            break;
                        }
                        candidate = disambiguated;
                        candidateDiags = retryFailedStage ?? retryEmit!.Diagnostics;
                    }
                }
                foreach (var option in commandLine.Ignored)
                {
                    result.Warnings++;
                    result.WarningList.Add(new DiagnosticInfo { Id = "UNBOUND0003", Message = $"Unbound does not apply the response file option {option}" });
                }
                foreach (var diagnostic in generatorDiagnostics.Concat(failedStage ?? emit!.Diagnostics))
                {
                    if (diagnostic.Severity == DiagnosticSeverity.Error || GeneratorFailed(diagnostic))
                    {
                        if (result.Errors.Count < 100)
                            result.Errors.Add(ToInfo(diagnostic, request.DisabledModules));
                    }
                    else if (diagnostic.Severity == DiagnosticSeverity.Warning)
                    {
                        result.Warnings++;
                        result.WarningList.Add(ToInfo(diagnostic, request.DisabledModules));
                    }
                }
                if (emit == null || !emit.Success || generatorDiagnostics.Any(GeneratorFailed))
                {
                    state.Key = null;
                    state.Result = null;
                    result.Dll = result.Pdb = null;
                    return Done(result, "failed", watch);
                }
                Directory.CreateDirectory(dir);
                StoreSources(batch.EnsureSourcesStoreDir(), sources);
                File.WriteAllText(Path.Combine(dir, key + ".sources"), SourceManifest(sources));
                WriteAtomically(pdb, pdbStream);
                WriteAtomically(refDll, refStream);
                WriteAtomically(warnings, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(result.WarningList));
                WriteAtomically(dll, peStream);
                var refImage = refStream.ToArray();
                var refHints = DefineSensitivityCache.ScanMetadataHintsFromStream(refStream);
                batch.RecordPeMetadataHints(refDll, refHints);
                bool anyDepPropBag = false, anyDepUxml = false;
                foreach (var dep in dependencies)
                {
                    if (_states.TryGetValue(dep.Name, out var depSt) && depSt.DefinesDerivedScanned)
                    {
                        anyDepPropBag |= depSt.DefinesDerivedPropBagAttr;
                        anyDepUxml |= depSt.DefinesDerivedUxmlAttr;
                    }
                    else if (!anyDepPropBag || !anyDepUxml)
                    {
                        var depRefDll = GetRefDllPath(dep.Name);
                        if (!string.IsNullOrEmpty(depRefDll))
                        {
                            var depHints = batch.GetPeMetadataHints(depRefDll);
                            anyDepPropBag |= depHints.DefinesDerivedPropertyBagAttribute;
                            anyDepUxml |= depHints.DefinesDerivedUxmlAttribute;
                        }
                    }
                }
                state.DefinesDerivedPropBagAttr = anyDepPropBag || refHints.DefinesDerivedPropertyBagAttribute;
                state.DefinesDerivedUxmlAttr = anyDepUxml || refHints.DefinesDerivedUxmlAttribute;
                state.DefinesDerivedScanned = true;
                state.RefDll = refDll;
                state.Interface = MetadataReference.CreateFromImage(refImage);
                result.InterfaceHash = Hash(refImage);
                var (refResolved, refTicks, refLength, refExists) = FileHashCache.StatTarget(refDll);
                if (refExists) hashCache.RecordHash(refResolved, refTicks, refLength, result.InterfaceHash);
                state.Key = key;
                state.Result = result;

                if (canUseDefineIndex && defineIndexPath != null && activeDefines != null)
                {
                    var sensitive = new HashSet<string>(StringComparer.Ordinal);
                    DefineSensitivityCache.CollectPreprocessorSymbols(emittedCompilation, sensitive);
                    foreach (var sym in DefineSensitivityCache.ScanConditionalSymbolsFromStream(peStream))
                        sensitive.Add(sym);
                    batch.CollectReferenceConditionalSymbols(spec, dependencies, GetRefDllPath, sensitive);
                    var sensitiveArray = sensitive.Count == 0 ? Array.Empty<string>() : sensitive.ToArray();
                    if (sensitiveArray.Length > 1)
                        Array.Sort(sensitiveArray, StringComparer.Ordinal);
                    DefineSensitivityCache.Record(defineIndexPath, key, sensitiveArray, activeDefines);
                }
                return Done(result, "compiled", watch);
            }
            finally
            {
                // Drop heavy Roslyn syntax/semantic/generator graphs and transient source buffers
                // immediately once this assembly finishes emitting; dependents only need state.Interface.
                if (sources != null) ClearPendingBytes(sources);
                state.ReleaseTransient(releaseInterface: false);
                compileSlots.Release();
            }
        }
        catch (Exception e)
        {
            if (sources != null) ClearPendingBytes(sources);
            state.Key = null;
            state.Result = null;
            result.Errors.Add(new DiagnosticInfo { Id = "UNBOUND0002", Message = e.ToString() });
            return Done(result, "failed", watch);
        }
    }

    static void ClearPendingBytes(List<(string Path, SourceFile File)> sources)
    {
        for (int i = 0; i < sources.Count; i++)
            sources[i].File.PendingBytes = null;
    }

    string? GetRefDllPath(string assemblyName) =>
        _states.TryGetValue(assemblyName, out var depState) ? depState.RefDll : null;

    /// <summary>The engine assemblies <paramref name="spec"/> compiles against: none
    /// (<c>noEngineReferences</c>), every module for an Editor-only assembly, else the modules the
    /// build target and the project's packages have.</summary>
    static IEnumerable<string> EngineReferences(AssemblySpec spec, CompileRequest request) =>
        spec.NoEngineReferences ? Enumerable.Empty<string>()
        : spec.EditorOnly ? request.EngineReferences
        : request.RuntimeEngineReferences;

    /// <summary>What an assembly's post-processing sees as its references, as the Editor's runner
    /// gets them: the class library, the engine, plugins and the compiled script assemblies.</summary>
    List<string> PostProcessingReferences(AssemblySpec spec, CompileRequest request)
    {
        var list = new List<string>(spec.NetStandard ? request.NetStandardReferences : request.BclReferences);
        list.AddRange(EngineReferences(spec, request));
        list.AddRange(spec.Plugins);
        foreach (var reference in spec.References)
            if (_states.TryGetValue(reference, out var state) && state.Result?.Dll != null)
                list.Add(state.Result.UnprocessedDll ?? state.Result.Dll);
        return list;
    }

    static AssemblyResult Done(AssemblyResult result, string status, Stopwatch watch)
    {
        result.Status = status;
        result.Milliseconds = watch.ElapsedMilliseconds;
        return result;
    }

    /// <summary>Brings the assembly's syntax trees up to date with the files on disk.</summary>
    List<(string Path, SourceFile File)> UpdateSources(
        AssemblyState state,
        List<string> paths,
        CSharpParseOptions options,
        FileHashCache? hashCache,
        out long totalSourceBytes)
    {
        var updated = new (string Path, SourceFile File)[paths.Count];
        long totalBytes = 0;
        void ProcessOne(int i)
        {
            var path = paths[i];
            var (resolved, ticks, length, _) = FileHashCache.StatTarget(path);
            Interlocked.Add(ref totalBytes, length);
            var stamp = (ticks, length);
            state.Sources.TryGetValue(path, out var previous);
            if (previous != null && previous.Stamp == stamp)
            {
                updated[i] = (path, previous);
                return;
            }
            byte[]? pendingBytes = null;
            string hash;
            if (hashCache != null)
            {
                hash = hashCache.GetHashForPlainFile(resolved, ticks, length, out pendingBytes);
            }
            else
            {
                pendingBytes = File.ReadAllBytes(resolved);
                hash = Hash(pendingBytes);
            }
            var tree = previous != null && previous.Hash == hash ? previous.Tree : null;
            SourceScanHints hints;
            bool hintsScanned;
            if (pendingBytes != null)
            {
                hints = FinalizerGuard.ScanSourceBytes(pendingBytes);
                hintsScanned = true;
            }
            else if (previous != null && previous.Hash == hash && previous.HintsScanned)
            {
                hints = previous.Hints;
                hintsScanned = true;
            }
            else
            {
                hints = SourceScanHints.All;
                hintsScanned = false;
            }
            updated[i] = (path, new SourceFile
            {
                Stamp = stamp,
                Hash = hash,
                Hints = hints,
                HintsScanned = hintsScanned,
                Tree = tree,
                PendingBytes = tree == null ? pendingBytes : null,
            });
        }
        if (paths.Count >= ParallelSourceFileThreshold)
            Parallel.For(0, paths.Count, ProcessOne);
        else
            for (int i = 0; i < paths.Count; i++) ProcessOne(i);
        totalSourceBytes = totalBytes;
        lock (state)
        {
            state.Sources = updated.ToDictionary(u => u.Path, u => u.File);
        }
        return updated.ToList();
    }

    /// <summary>Reuses the previous compilation when only some trees changed; Roslyn then keeps
    /// the declarations of the unchanged ones.</summary>
    static CSharpCompilation UpdateCompilation(
        AssemblyState state,
        AssemblySpec spec,
        CompileRequest request,
        List<(string Path, SourceFile File)> sources,
        List<MetadataReference> references,
        CSharpCompilationOptions? precomputedOptions = null)
    {
        void ParseOne((string Path, SourceFile File) source)
        {
            if (source.File.Tree != null) return;
            var bytes = source.File.PendingBytes;
            if (bytes == null)
            {
                bytes = File.ReadAllBytes(source.Path);
                if (Hash(bytes) == source.File.Hash)
                    source.File.PendingBytes = bytes;
            }
            if (!source.File.HintsScanned)
            {
                source.File.Hints = FinalizerGuard.ScanSourceBytes(bytes);
                source.File.HintsScanned = true;
            }
            var text = SourceText.From(bytes, bytes.Length, Encoding.UTF8, SourceHashAlgorithm.Sha256, throwIfBinaryDetected: false, canBeEmbedded: true);
            source.File.Tree = FinalizerGuard.Parse(text, state.ParseOptions!, source.Path,
                mayContainTilde: (source.File.Hints & SourceScanHints.MayContainTilde) != 0);
        }
        if (sources.Count >= ParallelSourceFileThreshold)
            Parallel.ForEach(sources, ParseOne);
        else
            for (int i = 0; i < sources.Count; i++) ParseOne(sources[i]);
        var trees = new List<SyntaxTree>(sources.Count);
        for (int i = 0; i < sources.Count; i++) trees.Add(sources[i].File.Tree!);
        var options = precomputedOptions ?? CommandLine(spec, request).Compilation;
        var previous = state.Compilation;
        CSharpCompilation compilation;
        if (previous != null && previous.Options.Equals(options))
        {
            compilation = previous;
            var wanted = trees.ToHashSet();
            var current = previous.SyntaxTrees.ToHashSet();
            var removed = current.Where(t => !wanted.Contains(t)).ToList();
            var added = trees.Where(t => !current.Contains(t)).ToList();
            // A replaced file is a removed and an added tree with the same path.
            var addedByPath = added.ToDictionary(t => t.FilePath);
            foreach (var old in removed.ToList())
            {
                if (addedByPath.TryGetValue(old.FilePath, out var replacement))
                {
                    compilation = compilation.ReplaceSyntaxTree(old, replacement);
                    removed.Remove(old);
                    added.Remove(replacement);
                }
            }
            if (removed.Count > 0)
                compilation = compilation.RemoveSyntaxTrees(removed);
            if (added.Count > 0)
                compilation = compilation.AddSyntaxTrees(added);
            if (!previous.References.SequenceEqual(references))
                compilation = compilation.WithReferences(references);
        }
        else
        {
            compilation = CSharpCompilation.Create(spec.Name, trees, references, options);
        }
        state.Compilation = compilation;
        return compilation;
    }

    /// <summary>An assembly's options, read from its compiler command line as the Editor builds it:
    /// the release's language version, the assembly's unsafe and optimization flags, the release's
    /// arguments, then the response file's (a later option wins: Unity 6000.0.71f1,
    /// tests/projects/gameinterop rsp.*).</summary>
    sealed record Options(CSharpParseOptions Parse, CSharpCompilationOptions Compilation, List<Diagnostic> Errors, List<string> Ignored, string? RuleSet);

    sealed record ParsedCommandLine(
        LanguageVersion Language,
        ImmutableArray<string> PreprocessorSymbols,
        CSharpCompilationOptions CompilationConcurrent,
        CSharpCompilationOptions CompilationSingleThread,
        List<Diagnostic> Errors,
        List<string> Ignored,
        string? RuleSet);

    static string EnsureDirectoryPrefix(string path)
    {
        char last = path[^1];
        return (last == Path.DirectorySeparatorChar || last == Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;
    }

    /// <summary>Options that change what the compiler does but that Unbound does not apply.</summary>
    static readonly string[] s_IgnoredOptions = { "analyzer", "a", "additionalfile", "resource", "res", "linkresource", "linkres",
        "link", "l", "addmodule", "keyfile", "keycontainer", "delaysign", "publicsign", "win32res", "win32icon", "win32manifest", "doc", "generatedfilesout",
        "features", "analyzerconfig", "globalconfig", "platform", "target", "t", "recurse", "lib", "main", "m", "out", "refout", "refonly",
        "pathmap", "embed", "modulename", "nostdlib", "noconfig", "appconfig", "subsystemversion", "baseaddress", "filealign", "highentropyva",
        "sourcelink", "instrument", "errorlog", "reportanalyzer", "skipanalyzers" };

    static Options CommandLine(
        AssemblySpec spec,
        CompileRequest request,
        ConcurrentDictionary<(bool Optimize, bool AllowUnsafe, string ResponseKey), ParsedCommandLine>? cliCache = null,
        bool concurrentBuild = true)
    {
        ParsedCommandLine ParseShared()
        {
            var args = new List<string> { "-target:library", "-langversion:" + request.LanguageVersion, spec.Optimize ? "-optimize+" : "-optimize-" };
            if (spec.AllowUnsafe) args.Add("-unsafe");
            args.AddRange(request.CompilerOptions);
            // The compiler reads each of the response file's lines as a command line of its own.
            foreach (var argument in spec.ResponseArguments)
                args.AddRange(CommandLineParser.SplitCommandLineIntoArguments(argument, removeHashComments: false));
            var parsed = CSharpCommandLineParser.Default.Parse(args, string.IsNullOrEmpty(request.ProjectPath) ? Directory.GetCurrentDirectory() : request.ProjectPath, sdkDirectory: null);
            // Without source files or an output the parser warns; those are not the options' fault.
            var errors = parsed.Errors.Where(d => d.Severity == DiagnosticSeverity.Error && d.Id is not ("CS2008" or "CS1562")).ToList();
            var language = parsed.ParseOptions.LanguageVersion;
            // The release's compiler is older than Unbound's: "latest", "preview" and the like mean its
            // newest version, and a version past it is refused as that compiler refuses it.
            if (request.LanguageVersionMax != null && LanguageVersionFacts.TryParse(request.LanguageVersionMax, out var max) && language > max)
            {
                var asked = args.LastOrDefault(a => a.Length > 1 && (a[0] == '-' || a[0] == '/') && a.Substring(1).StartsWith("langversion:", StringComparison.OrdinalIgnoreCase));
                var value = asked?.Substring(asked.IndexOf(':') + 1) ?? "";
                if (LanguageVersionFacts.TryParse(value, out var named) && named.MapSpecifiedToEffectiveVersion() == named && named > max)
                    errors.Add(Diagnostic.Create(new DiagnosticDescriptor("CS1617", "Invalid option",
                        $"Invalid option '{value}' for /langversion: the release's compiler knows C# up to {request.LanguageVersionMax}", "Compiler", DiagnosticSeverity.Error, true), Location.None));
                language = max;
            }
            var ignored = spec.ResponseArguments.Where(a =>
            {
                if (a.Length < 2 || (a[0] != '-' && a[0] != '/')) return false;
                var name = a.Substring(1).Split(':', 2)[0].TrimEnd('+', '-');
                return s_IgnoredOptions.Contains(name, StringComparer.OrdinalIgnoreCase);
            }).ToList();
            var c = parsed.CompilationOptions;
            SourceReferenceResolver? sourceResolver = null;
            if (request.PathMap.Count > 0)
            {
                var map = ImmutableArray.CreateBuilder<KeyValuePair<string, string>>(request.PathMap.Count);
                foreach (var entry in request.PathMap)
                {
                    if (!string.IsNullOrEmpty(entry.From) && !string.IsNullOrEmpty(entry.To))
                        map.Add(new KeyValuePair<string, string>(
                            EnsureDirectoryPrefix(entry.From),
                            EnsureDirectoryPrefix(entry.To)));
                }
                if (map.Count > 0)
                    sourceResolver = new SourceFileResolver(ImmutableArray<string>.Empty, baseDirectory: null, pathMap: map.ToImmutable());
            }
            // Binding redirect notes that the Editor does not show either.
            var diagnostics = c.SpecificDiagnosticOptions.SetItem("CS1701", ReportDiagnostic.Suppress).SetItem("CS1702", ReportDiagnostic.Suppress);
            var compilationConcurrent = new CSharpCompilationOptions(
                    OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: c.OptimizationLevel,
                    checkOverflow: c.CheckOverflow,
                    allowUnsafe: c.AllowUnsafe,
                    deterministic: true,
                    concurrentBuild: true,
                    nullableContextOptions: c.NullableContextOptions,
                    generalDiagnosticOption: c.GeneralDiagnosticOption,
                    warningLevel: c.WarningLevel,
                    specificDiagnosticOptions: diagnostics,
                    sourceReferenceResolver: sourceResolver,
                    assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default);
            var compilationSingleThread = compilationConcurrent.WithConcurrentBuild(false);
            return new ParsedCommandLine(language, parsed.ParseOptions.PreprocessorSymbolNames.ToImmutableArray(), compilationConcurrent, compilationSingleThread, errors, ignored, parsed.RuleSetPath);
        }

        ParsedCommandLine shared;
        if (cliCache != null)
        {
            string responseKey = spec.ResponseArguments.Count == 0 ? "" : string.Join("\0", spec.ResponseArguments);
            shared = cliCache.GetOrAdd((spec.Optimize, spec.AllowUnsafe, responseKey), _ => ParseShared());
        }
        else
        {
            shared = ParseShared();
        }
        var parse = new CSharpParseOptions(shared.Language, DocumentationMode.None, SourceCodeKind.Regular,
            shared.PreprocessorSymbols.Length == 0 ? spec.Defines : spec.Defines.Concat(shared.PreprocessorSymbols));
        return new Options(parse, concurrentBuild ? shared.CompilationConcurrent : shared.CompilationSingleThread, shared.Errors, shared.Ignored, shared.RuleSet);
    }

    MetadataReference GetInterfaceReference(string assemblyName)
    {
        if (!_states.TryGetValue(assemblyName, out var depState))
            throw new InvalidOperationException($"missing compiler state for dependency {assemblyName}");
        return TryGetInterfaceReference(depState)
            ?? throw new InvalidOperationException($"reference assembly image for {assemblyName} is missing");
    }

    static MetadataReference? TryGetInterfaceReference(AssemblyState depState)
    {
        lock (depState)
        {
            if (depState.Interface != null) return depState.Interface;
            if (string.IsNullOrEmpty(depState.RefDll) || !File.Exists(depState.RefDll)) return null;
            depState.Interface = MetadataReference.CreateFromImage(File.ReadAllBytes(depState.RefDll));
            return depState.Interface;
        }
    }

    (string Identity, MetadataReference Reference) FileRef(string path)
    {
        var (resolved, ticks, length, _) = FileHashCache.StatTarget(path);
        var stamp = (ticks, length);
        // Guard against same-tick, same-length DLL replacements both when the file is currently
        // within the 2-second racy filesystem mtime window AND when the cached entry was recorded
        // while racy (even if a later lookup occurs after 2 seconds).
        bool racyNow = (DateTime.UtcNow.Ticks - ticks) < TimeSpan.TicksPerSecond * 2;
        string? contentHash = racyNow ? Hash(File.ReadAllBytes(resolved)) : null;
        var cached = _fileReferences.AddOrUpdate(
            path,
            p => new FileReference
            {
                Stamp = stamp,
                WasRacy = racyNow,
                ContentHash = contentHash ?? "",
                Reference = MetadataReference.CreateFromFile(p),
            },
            (p, existing) =>
            {
                if (existing.Stamp == stamp && !existing.WasRacy && !racyNow)
                    return existing;
                if (existing.Stamp == stamp)
                {
                    contentHash ??= Hash(File.ReadAllBytes(resolved));
                    if (existing.ContentHash.Length > 0 && existing.ContentHash == contentHash)
                    {
                        return existing.WasRacy == racyNow
                            ? existing
                            : new FileReference
                            {
                                Stamp = stamp,
                                WasRacy = racyNow,
                                ContentHash = contentHash,
                                Reference = existing.Reference,
                            };
                    }
                }
                return new FileReference
                {
                    Stamp = stamp,
                    WasRacy = racyNow,
                    ContentHash = contentHash ?? "",
                    Reference = MetadataReference.CreateFromFile(p),
                };
            });
        return ($"{path}:{stamp.Item1}:{stamp.Item2}", cached.Reference);
    }

    static (string BaseKey, string FullKey) Keys(
        AssemblySpec spec,
        CompileRequest request,
        List<(string Path, SourceFile File)> sources,
        AssemblyResult[] dependencies,
        string? ruleSet,
        CompileBatch batch)
    {
        var hashCache = batch.HashCache;
        var builder = new StringBuilder(1024);
        // A rule set file's contents decide diagnostics: an edit of it compiles again (not of a
        // rule set it includes).
        if (ruleSet != null) builder.Append("ruleset ").Append(File.Exists(ruleSet) ? hashCache.GetHash(ruleSet) : "missing").Append('\n');
        builder.Append(CompilerIdentity).Append('\n');
        builder.Append(spec.Name).Append('\n');
        builder.Append(request.LanguageVersion).Append('\n');
        builder.Append(spec.AllowUnsafe).Append('\n');
        builder.Append(spec.Optimize ? "optimize" : "debug").Append('\n');
        builder.Append(batch.RequestOptionsBlock);
        foreach (var argument in spec.ResponseArguments) builder.Append("rsp ").Append(argument).Append('\n');
        builder.Append(request.LanguageVersionMax).Append('\n');
        if (request.PinPinvokeCallbacks) builder.Append("pin-pinvoke-callbacks=5\n");
        foreach (var (path, file) in sources) builder.Append(path).Append('=').Append(file.Hash).Append('\n');
        builder.Append(spec.NetStandard ? batch.NetStandardIdentitiesBlock : batch.BclIdentitiesBlock);
        if (!spec.NoEngineReferences)
            builder.Append(spec.EditorOnly ? batch.EngineIdentitiesBlock : batch.RuntimeEngineIdentitiesBlock);
        foreach (var path in spec.Plugins)
            builder.Append(hashCache.GetFileIdentity(path)).Append('\n');
        foreach (var aliased in spec.AliasedReferences)
            builder.Append(hashCache.GetFileIdentity(aliased.Path)).Append(":alias=").Append(aliased.Alias).Append('\n');
        foreach (var dependency in dependencies)
            builder.Append(dependency.Name).Append(':').Append(dependency.InterfaceHash).Append('\n');
        builder.Append(batch.RequestAnalyzersBlock);
        if (spec.Analyzers.Count > 0)
        {
            HashSet<string>? seen = request.Analyzers.Count > 0 ? new HashSet<string>(request.Analyzers, StringComparer.Ordinal) : null;
            foreach (var analyzer in spec.Analyzers)
            {
                if (seen == null || seen.Add(analyzer))
                    builder.Append("analyzer ").Append(hashCache.GetFileIdentity(analyzer)).Append('\n');
            }
        }
        foreach (var file in spec.AdditionalFiles)
            builder.Append("additionalfile ").Append(hashCache.GetFileIdentity(file)).Append('\n');
        builder.Append(request.ProjectPath).Append('\n');
        if (!string.IsNullOrEmpty(request.PackageFingerprint))
            builder.Append("packages ").Append(request.PackageFingerprint).Append('\n');
        foreach (var entry in request.PathMap)
            builder.Append("pathmap ").Append(entry.From).Append('=').Append(entry.To).Append('\n');
        var baseKey = Hash(Encoding.UTF8.GetBytes(builder.ToString())).Substring(0, 32);

        var fullBuilder = new StringBuilder(64 + spec.Defines.Count * 24);
        fullBuilder.Append(baseKey).Append('\n');
        foreach (var define in spec.Defines) fullBuilder.Append(define).Append(';');
        fullBuilder.Append('\n');
        var fullKey = Hash(Encoding.UTF8.GetBytes(fullBuilder.ToString())).Substring(0, 32);
        return (baseKey, fullKey);
    }

    static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>Every compiled source, by content hash: Edit and Continue rebuilds the compilation
    /// of an assembly the game loaded from the sources it was compiled from.</summary>
    static void StoreSources(string storeDir, List<(string Path, SourceFile File)> sources)
    {
        void StoreOne((string Path, SourceFile File) source)
        {
            var target = Path.Combine(storeDir, source.File.Hash);
            if (File.Exists(target)) return;
            try
            {
                byte[] bytes;
                if (source.File.PendingBytes != null)
                {
                    bytes = source.File.PendingBytes;
                }
                else
                {
                    bytes = File.ReadAllBytes(source.Path);
                    if (Hash(bytes) != source.File.Hash) return; // changed since it was read
                }
                var temp = target + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId + ".tmp";
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, target, overwrite: true);
            }
            catch (IOException)
            {
            }
        }
        if (sources.Count >= ParallelSourceFileThreshold)
            Parallel.ForEach(sources, StoreOne);
        else
            for (int i = 0; i < sources.Count; i++) StoreOne(sources[i]);
    }

    static string SourceManifest(List<(string Path, SourceFile File)> sources)
    {
        var builder = new StringBuilder();
        foreach (var (path, file) in sources) builder.Append(file.Hash).Append(' ').Append(path).Append('\n');
        return builder.ToString();
    }

    /// <summary>The compilation of an assembly as it was when its output `dll` was emitted:
    /// rebuilt from the stored sources of that output and the current references.</summary>
    public CSharpCompilation? RebuildCompilation(AssemblySpec spec, CompileRequest request, string dll, List<MetadataReference> references)
    {
        var manifest = Path.ChangeExtension(dll, null) + ".sources";
        if (!File.Exists(manifest)) return null;
        var store = Path.Combine(request.CacheDir, "sources");
        var commandLine = CommandLine(spec, request);
        var parseOptions = commandLine.Parse;
        var lines = File.ReadAllLines(manifest).Where(l => l.Length > 65).ToArray();
        var trees = new SyntaxTree[lines.Length];
        bool missing = false;
        Parallel.For(0, lines.Length, i =>
        {
            var hash = lines[i].Substring(0, 64);
            var path = lines[i].Substring(65);
            var stored = Path.Combine(store, hash);
            if (!File.Exists(stored)) { missing = true; return; }
            var bytes = File.ReadAllBytes(stored);
            var text = SourceText.From(bytes, bytes.Length, Encoding.UTF8, SourceHashAlgorithm.Sha256, throwIfBinaryDetected: false, canBeEmbedded: true);
            trees[i] = FinalizerGuard.Parse(text, parseOptions, path);
        });
        if (missing) return null;
        var compilation = CSharpCompilation.Create(spec.Name, trees, references, commandLine.Compilation);
        return WithGenerators(null, spec, request, compilation, new List<Diagnostic>());
    }

    /// <summary>A generator that could not load or threw: what it should have added is missing, so
    /// the assembly would not be the Editor's.</summary>
    static bool GeneratorFailed(Diagnostic diagnostic) => diagnostic.Id is "CS8032" or "CS8784" or "CS8785";

    static IEnumerable<string> AnalyzerPaths(AssemblySpec spec, CompileRequest request) =>
        request.Analyzers.Concat(spec.Analyzers).Distinct();

    /// <summary>The compilation with the source generators' output, as the Editor compiles it.
    /// <paramref name="state"/> keeps the driver warm; without one a fresh driver runs.</summary>
    static CSharpCompilation WithGenerators(AssemblyState? state, AssemblySpec spec, CompileRequest request,
        CSharpCompilation compilation, List<Diagnostic> diagnostics,
        bool allowPropBag = true, bool allowUxml = true, string[]? existingRequestAnalyzers = null)
    {
        var paths = new List<string>();
        bool canFilterBuiltins = spec.Analyzers.Count == 0 && (!allowPropBag || !allowUxml);
        IEnumerable<string> candidatePaths;
        if (existingRequestAnalyzers != null && spec.Analyzers.Count == 0)
            candidatePaths = existingRequestAnalyzers;
        else if (existingRequestAnalyzers != null)
            candidatePaths = existingRequestAnalyzers.Concat(spec.Analyzers.Where(File.Exists)).Distinct();
        else
            candidatePaths = AnalyzerPaths(spec, request).Where(File.Exists);

        foreach (var path in candidatePaths)
        {
            if (canFilterBuiltins)
            {
                var fileName = Path.GetFileName(path);
                if (!allowPropBag && string.Equals(fileName, "Unity.Properties.SourceGenerator.dll", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!allowUxml && string.Equals(fileName, "Unity.UIToolkit.SourceGenerator.dll", StringComparison.OrdinalIgnoreCase))
                    continue;
            }
            paths.Add(path);
        }
        if (paths.Count == 0) return compilation;
        var options = (CSharpParseOptions?)compilation.SyntaxTrees.FirstOrDefault()?.Options
            ?? CommandLine(spec, request).Parse;
        var key = string.Join("\n", paths) + "\n" + request.ProjectPath + SourceGenerators.AdditionalFilesKey(spec.AdditionalFiles);
        GeneratorDriver driver;
        if (state != null && state.Generators != null && state.GeneratorsKey == key)
            driver = state.Generators;
        else
            driver = SourceGenerators.Driver(paths, spec.Name, request.ProjectPath, spec.AdditionalFiles, options);
        var result = SourceGenerators.Run(ref driver, compilation, diagnostics);
        if (state != null)
        {
            state.Generators = driver;
            state.GeneratorsKey = key;
            state.Generated = result;
        }
        return result;
    }

    /// <summary>The current compilation of an assembly and the references it compiles against,
    /// after a <see cref="Compile"/>; built from its trees when the output came from the cache.</summary>
    public (CSharpCompilation? Compilation, List<MetadataReference> References) CurrentCompilation(AssemblySpec spec, CompileRequest request)
    {
        lock (_lock)
        {
            if (!_states.TryGetValue(spec.Name, out var state) || state.Result == null) return (null, new List<MetadataReference>());
            var references = new List<MetadataReference>();
            foreach (var path in (spec.NetStandard ? request.NetStandardReferences : request.BclReferences)) references.Add(FileRef(path).Reference);
            foreach (var path in EngineReferences(spec, request)) references.Add(FileRef(path).Reference);
            foreach (var path in spec.Plugins) references.Add(FileRef(path).Reference);
            foreach (var aliased in spec.AliasedReferences)
                references.Add(FileRef(aliased.Path).Reference.WithAliases(new[] { aliased.Alias }));
            foreach (var dependency in spec.References)
                if (_states.TryGetValue(dependency, out var d) && TryGetInterfaceReference(d) is { } depRef) references.Add(depRef);
            if (state.Compilation != null && state.Generated != null) return (state.Generated, references);
            if (state.ParseOptions == null)
                state.ParseOptions = CommandLine(spec, request).Parse;
            var ordered = state.Sources.Count > 0 || spec.Sources.Count == 0
                ? spec.Sources.Where(state.Sources.ContainsKey).Select(p => (p, state.Sources[p])).ToList()
                : UpdateSources(state, spec.Sources, state.ParseOptions, null, out _);
            try
            {
                var compilation = state.Compilation ?? UpdateCompilation(state, spec, request, ordered, references);
                return (WithGenerators(state, spec, request, compilation, new List<Diagnostic>()), references);
            }
            finally
            {
                ClearPendingBytes(ordered);
            }
        }
    }

    /// <summary>A cached output's warnings, or null when they cannot be read (a cache miss).</summary>
    static List<DiagnosticInfo>? ReadWarnings(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == 2 && bytes[0] == (byte)'[' && bytes[1] == (byte)']')
                return new List<DiagnosticInfo>();
            return System.Text.Json.JsonSerializer.Deserialize<List<DiagnosticInfo>>(bytes);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException || e is IOException || e is UnauthorizedAccessException) { return null; }
    }

    static void WriteAtomically(string path, MemoryStream stream)
    {
        var temp = path + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId + ".tmp";
        using (var file = File.Create(temp))
        {
            if (stream.TryGetBuffer(out var segment))
            {
                file.Write(segment.Array!, segment.Offset, segment.Count);
            }
            else
            {
                stream.Position = 0;
                stream.CopyTo(file);
            }
        }
        File.Move(temp, path, overwrite: true);
    }

    static void WriteAtomically(string path, byte[] bytes)
    {
        var temp = path + "." + Environment.ProcessId + "." + Environment.CurrentManagedThreadId + ".tmp";
        File.WriteAllBytes(temp, bytes);
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>As the command-line compiler the Editor runs: errors in parsing end the compile with
    /// that stage's diagnostics, then errors in declarations with those; method bodies are compiled
    /// (and their errors reported) only after both are free of errors. Null when they are.</summary>
    static IReadOnlyList<Diagnostic>? FailedEarlyStage(CSharpCompilation compilation)
    {
        var parse = compilation.GetParseDiagnostics();
        if (parse.Any(d => d.Severity == DiagnosticSeverity.Error)) return parse;
        var declaration = compilation.GetDeclarationDiagnostics();
        if (declaration.Any(d => d.Severity == DiagnosticSeverity.Error)) return parse.AddRange(declaration);
        return null;
    }

    const string AddReferenceHint = " Consider adding a reference to that assembly.";

    /// <summary>A diagnostic as the Editor reports it: a name forwarded to the module of a built-in
    /// package the project leaves out (CS1069) asks for that package rather than a reference.</summary>
    static DiagnosticInfo ToInfo(Diagnostic diagnostic, IReadOnlyList<DisabledModule> disabled)
    {
        var info = new DiagnosticInfo { Id = diagnostic.Id, Message = diagnostic.GetMessage() };
        if (diagnostic.Id == "CS1069" && info.Message.EndsWith(AddReferenceHint, StringComparison.Ordinal))
        {
            var module = disabled.FirstOrDefault(m => info.Message.Contains($"forwarded to assembly '{m.Assembly},", StringComparison.Ordinal));
            if (module != null)
                info.Message = info.Message[..^AddReferenceHint.Length] +
                    $" Enable the built in package '{module.DisplayName}' in the Package Manager window to fix this error.";
        }
        if (diagnostic.Location.IsInSource)
        {
            var span = diagnostic.Location.GetLineSpan();
            info.File = span.Path;
            info.Line = span.StartLinePosition.Line + 1;
            info.Column = span.StartLinePosition.Character + 1;
        }
        return info;
    }
}
