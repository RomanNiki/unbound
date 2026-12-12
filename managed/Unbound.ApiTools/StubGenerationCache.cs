using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Unbound.ApiTools;

/// <summary>
/// Content-hashed caching, inter-process locking, and stamp validation for build-time compatibility
/// stub generation.
/// </summary>
public static class StubGenerationCache
{
    public const string StampVersion = "unbound-stub-cache-v3";
    public const string StampFileName = ".stubgen.stamp";

    public sealed class EnsureOptions
    {
        public string ReleaseFamily { get; set; } = UnityInstallationLocator.DefaultFamily;
        public string UnityManagedEngineDir { get; set; } = "";
        public IReadOnlyList<string> PlatformModules { get; set; } = Array.Empty<string>();
        public string ImplSourceDir { get; set; } = "";
        public IReadOnlyList<string> ExtraSourceDirs { get; set; } = Array.Empty<string>();
        public string ImplProjectPath { get; set; } = "";
        public string OutputDir { get; set; } = "";
        public StubScope Scope { get; set; } = StubScope.All;
        public IReadOnlyList<string> ReferenceImplAssemblies { get; set; } = Array.Empty<string>();
        public string? ExtraGeneratorAssemblyPath { get; set; }
        /// <summary>Builds <see cref="ImplProjectPath"/> with <c>-p:UnboundNoStubs=true</c> and
        /// returns the resulting implementation assembly path.</summary>
        public Func<string>? BuildNoStubsAssembly { get; set; }
        public TimeSpan LockTimeout { get; set; } = TimeSpan.FromMinutes(10);
        public Action<string>? Log { get; set; }
    }

    public sealed class EnsureResult
    {
        public bool CacheHit { get; set; }
        public string InputKey { get; set; } = "";
        public int FileCount { get; set; }
        public int ChangedFiles { get; set; }
        public long ElapsedMilliseconds { get; set; }
        public StubReport? Report { get; set; }
    }

    /// <summary>Acquires an exclusive inter-process lock covering stub generation for
    /// <paramref name="outputDir"/>. The OS releases the lock automatically if the holder exits
    /// unexpectedly.</summary>
    public static IDisposable AcquireLock(string outputDir, TimeSpan timeout, Action<string>? log = null)
    {
        var fullOutput = Path.GetFullPath(outputDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(fullOutput) ?? fullOutput;
        Directory.CreateDirectory(parent);
        var name = SanitizeFileName(Path.GetFileName(fullOutput));
        var lockPath = Path.Combine(parent, $".stubgen-{name}.lock");
        var watch = Stopwatch.StartNew();
        bool loggedWait = false;
        int delayMs = 25;
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (IsLockContention(ex))
            {
                if (watch.Elapsed >= timeout)
                {
                    throw new TimeoutException(
                        $"Timed out after {timeout.TotalSeconds:0.#}s waiting for stub generation lock '{lockPath}'.", ex);
                }
                if (!loggedWait && watch.ElapsedMilliseconds >= 2000)
                {
                    loggedWait = true;
                    log?.Invoke($"Waiting for concurrent stub generation to finish ({lockPath})...");
                }
                Thread.Sleep(delayMs);
                if (delayMs < 100)
                    delayMs = Math.Min(100, delayMs * 2);
            }
        }
    }

    /// <summary>Computes a deterministic SHA-256 fingerprint covering all inputs that can affect
    /// <see cref="StubGenerator.Generate"/> output.</summary>
    public static string ComputeInputKey(
        string releaseFamily,
        string unityManagedEngineDir,
        IEnumerable<string>? platformModules,
        string implSourceDir,
        string? extraGeneratorAssemblyPath = null,
        StubScope scope = StubScope.All,
        IEnumerable<string>? extraSourceDirs = null)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        void FeedString(string tag, string value)
        {
            var tagBytes = Encoding.UTF8.GetBytes(tag);
            var valBytes = Encoding.UTF8.GetBytes(value);
            FeedInt(tagBytes.Length);
            hasher.AppendData(tagBytes);
            FeedInt(valBytes.Length);
            hasher.AppendData(valBytes);
        }

        void FeedInt(int value)
        {
            Span<byte> buf = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(buf, value);
            hasher.AppendData(buf);
        }

        void FeedLong(long value)
        {
            Span<byte> buf = stackalloc byte[8];
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(buf, value);
            hasher.AppendData(buf);
        }

        var buffer = new byte[65536];
        void FeedFileContent(string tag, string keyName, string filePath)
        {
            FeedString(tag, keyName);
            using var stream = File.OpenRead(filePath);
            FeedLong(stream.Length);
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                hasher.AppendData(buffer, 0, read);
        }

        void FeedUnityAssembly(string tag, string filePath)
        {
            var info = new FileInfo(filePath);
            FeedString(tag, Path.GetFileName(filePath));
            FeedLong(info.Length);
            FeedLong(info.LastWriteTimeUtc.Ticks);
            FeedString("mvid", ReadModuleVersionId(filePath).ToString("D"));
        }

        FeedString("stamp-version", StampVersion);
        FeedString("stub-format", StubGenerator.FormatVersion);
        FeedString("family", releaseFamily);
        FeedString("scope", scope.ToString());
        FeedString("framework-ref", StubBuilder.ResolveFrameworkRefDir(implementation: false));

        // Generator implementation (Deterministic=true): hashes StubGenerator, StubEmitter, StubDefaults, etc.
        var apiToolsDll = typeof(StubGenerator).Assembly.Location;
        if (!string.IsNullOrEmpty(apiToolsDll) && File.Exists(apiToolsDll))
            FeedFileContent("api-tools", Path.GetFileName(apiToolsDll), apiToolsDll);
        if (!string.IsNullOrEmpty(extraGeneratorAssemblyPath) && File.Exists(extraGeneratorAssemblyPath)
            && !string.Equals(Path.GetFullPath(extraGeneratorAssemblyPath), Path.GetFullPath(apiToolsDll), StringComparison.Ordinal))
        {
            FeedFileContent("generator-host", Path.GetFileName(extraGeneratorAssemblyPath), extraGeneratorAssemblyPath);
        }

        // Unity reference assemblies (same ordered list StubBuilder reads, plus netstandard.dll).
        var moduleFiles = UnityModules.Files(unityManagedEngineDir, platformModules)
            .OrderBy(f => Path.GetFileNameWithoutExtension(f) is "UnityEngine" or "UnityEditor" ? 1 : 0)
            .ThenBy(f => Path.GetFileName(f), StringComparer.Ordinal)
            .ToList();
        var netstandard = Path.GetFullPath(Path.Combine(unityManagedEngineDir, "../../NetStandard/ref/2.1.0/netstandard.dll"));
        if (File.Exists(netstandard))
            FeedUnityAssembly("unity-netstandard", netstandard);
        foreach (var module in moduleFiles)
            FeedUnityAssembly("unity-module", module);

        // Hand-written implementation inputs: Directory.Build.*, UnityEngine.csproj, hand-written *.cs
        // (API declaration surface only, ignoring method/accessor bodies and comments), and the
        // Unbound.ReaderFields source generator (which emits metadata into UnityEngine.CoreModule).
        if (!string.IsNullOrEmpty(implSourceDir) && Directory.Exists(implSourceDir))
        {
            var fullSource = Path.GetFullPath(implSourceDir);
            var managedRoot = Path.GetDirectoryName(fullSource);
            var projectFiles = new List<string>();
            if (managedRoot != null)
            {
                foreach (var buildFile in new[] { "Directory.Build.props", "Directory.Build.targets" })
                {
                    var path = Path.Combine(managedRoot, buildFile);
                    if (File.Exists(path))
                    {
                        FeedFileContent("managed-build", buildFile, path);
                        projectFiles.Add(path);
                    }
                }
                var readerFieldsDir = Path.Combine(managedRoot, "Unbound.ReaderFields");
                if (Directory.Exists(readerFieldsDir))
                {
                    foreach (var file in EnumerateSourceFiles(readerFieldsDir, new[] { ".cs", ".csproj" }))
                    {
                        var rel = Path.GetRelativePath(managedRoot, file).Replace(Path.DirectorySeparatorChar, '/');
                        FeedFileContent("reader-fields", rel, file);
                    }
                }
            }

            var implFiles = EnumerateSourceFiles(fullSource, new[] { ".cs", ".csproj" }).ToList();
            var csFiles = new List<(string Rel, string FullPath)>();
            foreach (var file in implFiles)
            {
                var rel = Path.GetRelativePath(fullSource, file).Replace(Path.DirectorySeparatorChar, '/');
                if (string.Equals(Path.GetExtension(file), ".csproj", StringComparison.OrdinalIgnoreCase))
                {
                    FeedFileContent("impl-project", rel, file);
                    projectFiles.Add(file);
                }
                else
                {
                    csFiles.Add((rel, file));
                }
            }

            if (csFiles.Count > 0)
            {
                var parseOptions = ApiSurfaceHasher.CreateParseOptions(projectFiles);
                var hashes = new byte[csFiles.Count][];
                if (csFiles.Count == 1)
                {
                    hashes[0] = ApiSurfaceHasher.HashFile(csFiles[0].FullPath, parseOptions);
                }
                else
                {
                    Parallel.For(0, csFiles.Count, i =>
                    {
                        hashes[i] = ApiSurfaceHasher.HashFile(csFiles[i].FullPath, parseOptions);
                    });
                }
                for (int i = 0; i < csFiles.Count; i++)
                {
                    FeedString("impl-api", csFiles[i].Rel);
                    FeedInt(hashes[i].Length);
                    hasher.AppendData(hashes[i]);
                }
            }
        }

        if (extraSourceDirs != null)
        {
            foreach (var extraDir in extraSourceDirs.Where(d => !string.IsNullOrWhiteSpace(d) && Directory.Exists(d))
                         .Select(Path.GetFullPath)
                         .Distinct(StringComparer.Ordinal)
                         .OrderBy(d => d, StringComparer.Ordinal))
            {
                var extraFiles = EnumerateSourceFiles(extraDir, new[] { ".cs", ".csproj" }).ToList();
                var extraProjectFiles = new List<string>();
                var extraCs = new List<(string Rel, string FullPath)>();
                var dirTag = Path.GetFileName(extraDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                foreach (var file in extraFiles)
                {
                    var rel = dirTag + "/" + Path.GetRelativePath(extraDir, file).Replace(Path.DirectorySeparatorChar, '/');
                    if (string.Equals(Path.GetExtension(file), ".csproj", StringComparison.OrdinalIgnoreCase))
                    {
                        FeedFileContent("extra-project", rel, file);
                        extraProjectFiles.Add(file);
                    }
                    else
                    {
                        extraCs.Add((rel, file));
                    }
                }
                if (extraCs.Count > 0)
                {
                    var parseOptions = ApiSurfaceHasher.CreateParseOptions(extraProjectFiles);
                    var hashes = new byte[extraCs.Count][];
                    if (extraCs.Count == 1)
                        hashes[0] = ApiSurfaceHasher.HashFile(extraCs[0].FullPath, parseOptions);
                    else
                        Parallel.For(0, extraCs.Count, i => { hashes[i] = ApiSurfaceHasher.HashFile(extraCs[i].FullPath, parseOptions); });
                    for (int i = 0; i < extraCs.Count; i++)
                    {
                        FeedString("extra-api", extraCs[i].Rel);
                        FeedInt(hashes[i].Length);
                        hasher.AppendData(hashes[i]);
                    }
                }
            }
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    /// <summary>Whether <paramref name="outputDir"/> has a valid stamp for <paramref name="expectedKey"/>
    /// and its <c>*.g.cs</c> files match the stamp's manifest exactly (no missing, extra, or edited files).</summary>
    public static bool IsUpToDate(string outputDir, string expectedKey, out int fileCount)
    {
        fileCount = 0;
        if (!Directory.Exists(outputDir))
            return false;
        var stampPath = Path.Combine(outputDir, StampFileName);
        if (!File.Exists(stampPath))
            return false;

        string? version = null;
        string? key = null;
        var expected = new Dictionary<string, (long Length, long MtimeTicks)>(StringComparer.Ordinal);
        try
        {
            foreach (var line in File.ReadLines(stampPath))
            {
                if (line.Length == 0)
                    continue;
                if (line.StartsWith("version=", StringComparison.Ordinal))
                    version = line["version=".Length..];
                else if (line.StartsWith("key=", StringComparison.Ordinal))
                    key = line["key=".Length..];
                else if (line.StartsWith("file=", StringComparison.Ordinal))
                {
                    var parts = line["file=".Length..].Split('\t');
                    if (parts.Length != 3
                        || !long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var length)
                        || !long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks))
                    {
                        return false;
                    }
                    expected[parts[0]] = (length, ticks);
                }
            }
        }
        catch (IOException)
        {
            return false;
        }

        if (version != StampVersion || !string.Equals(key, expectedKey, StringComparison.Ordinal) || expected.Count == 0)
            return false;

        var actualFiles = Directory.GetFiles(outputDir, "*.g.cs", SearchOption.TopDirectoryOnly);
        if (actualFiles.Length != expected.Count)
            return false;

        foreach (var file in actualFiles)
        {
            var name = Path.GetFileName(file);
            if (!expected.TryGetValue(name, out var recorded))
                return false;
            var info = new FileInfo(file);
            if (info.Length != recorded.Length || info.LastWriteTimeUtc.Ticks != recorded.MtimeTicks)
                return false;
        }

        fileCount = actualFiles.Length;
        return true;
    }

    /// <summary>Atomically writes <see cref="StampFileName"/> for the current <c>*.g.cs</c> files in
    /// <paramref name="outputDir"/>.</summary>
    public static int WriteStamp(string outputDir, string inputKey)
    {
        Directory.CreateDirectory(outputDir);
        var files = Directory.GetFiles(outputDir, "*.g.cs", SearchOption.TopDirectoryOnly)
            .OrderBy(f => Path.GetFileName(f), StringComparer.Ordinal)
            .ToArray();
        if (files.Length == 0)
            throw new InvalidOperationException($"Stub generation produced no *.g.cs files in '{outputDir}'.");

        var sb = new StringBuilder();
        sb.Append("version=").Append(StampVersion).Append('\n');
        sb.Append("key=").Append(inputKey).Append('\n');
        foreach (var file in files)
        {
            var info = new FileInfo(file);
            sb.Append("file=")
              .Append(Path.GetFileName(file)).Append('\t')
              .Append(info.Length.ToString(CultureInfo.InvariantCulture)).Append('\t')
              .Append(info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
        var stampPath = Path.Combine(outputDir, StampFileName);
        var tempPath = Path.Combine(outputDir, $".{StampFileName}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(tempPath, sb.ToString());
            File.Move(tempPath, stampPath, overwrite: true);
        }
        finally
        {
            TryDelete(tempPath);
        }
        return files.Length;
    }

    /// <summary>Removes any existing stamp so an interrupted or failing regeneration cannot leave a
    /// stale valid stamp behind.</summary>
    public static void InvalidateStamp(string outputDir)
    {
        TryDelete(Path.Combine(outputDir, StampFileName));
    }

    /// <summary>Ensures stubs in <see cref="EnsureOptions.OutputDir"/> are up to date for all inputs,
    /// serialized by an inter-process lock and keyed by <see cref="ComputeInputKey"/>.</summary>
    public static EnsureResult EnsureGenerated(EnsureOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.OutputDir))
            throw new ArgumentException("OutputDir is required.", nameof(options));
        if (string.IsNullOrWhiteSpace(options.UnityManagedEngineDir))
            throw new ArgumentException("UnityManagedEngineDir is required.", nameof(options));
        if (options.BuildNoStubsAssembly == null)
            throw new ArgumentException("BuildNoStubsAssembly callback is required.", nameof(options));

        var watch = Stopwatch.StartNew();
        using var _ = AcquireLock(options.OutputDir, options.LockTimeout, options.Log);

        var key = ComputeInputKey(
            options.ReleaseFamily,
            options.UnityManagedEngineDir,
            options.PlatformModules,
            options.ImplSourceDir,
            options.ExtraGeneratorAssemblyPath,
            options.Scope,
            options.ExtraSourceDirs);

        if (IsUpToDate(options.OutputDir, key, out var existingCount))
        {
            return new EnsureResult
            {
                CacheHit = true,
                InputKey = key,
                FileCount = existingCount,
                ChangedFiles = 0,
                ElapsedMilliseconds = watch.ElapsedMilliseconds,
            };
        }

        InvalidateStamp(options.OutputDir);

        var implDll = options.BuildNoStubsAssembly();
        if (string.IsNullOrWhiteSpace(implDll) || !File.Exists(implDll))
            throw new FileNotFoundException($"No-stubs implementation assembly not found at '{implDll}'.", implDll);

        var report = StubGenerator.Generate(
            options.UnityManagedEngineDir,
            implDll,
            options.OutputDir,
            options.ImplSourceDir,
            options.PlatformModules,
            releaseFamily: options.ReleaseFamily,
            scope: options.Scope,
            referenceImplAssemblies: options.ReferenceImplAssemblies);

        if (report.Errors.Count > 0)
        {
            var details = string.Join("\n  - ", report.Errors);
            throw new InvalidOperationException($"Compatibility stub generation failed:\n  - {details}");
        }

        var fileCount = WriteStamp(options.OutputDir, key);
        return new EnsureResult
        {
            CacheHit = false,
            InputKey = key,
            FileCount = fileCount,
            ChangedFiles = report.ChangedFiles,
            ElapsedMilliseconds = watch.ElapsedMilliseconds,
            Report = report,
        };
    }

    static IEnumerable<string> EnumerateSourceFiles(string rootDir, string[] extensions)
    {
        var results = new List<string>();
        void Walk(string dir)
        {
            foreach (var sub in Directory.GetDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (name is "Generated" or "obj" or "bin" || name.StartsWith('.'))
                    continue;
                Walk(sub);
            }
            foreach (var file in Directory.GetFiles(dir))
            {
                var ext = Path.GetExtension(file);
                if (extensions.Any(e => string.Equals(ext, e, StringComparison.OrdinalIgnoreCase)))
                    results.Add(file);
            }
        }
        Walk(rootDir);
        results.Sort(StringComparer.Ordinal);
        return results;
    }

    static Guid ReadModuleVersionId(string path)
    {
        using var stream = File.OpenRead(path);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        return reader.GetGuid(reader.GetModuleDefinition().Mvid);
    }

    /// <summary>Whether every hand-written input file under <paramref name="implSourceDir"/> (and
    /// sibling build/source-generator inputs) was last modified strictly before
    /// <paramref name="utcThreshold"/>, confirming a separately compiled no-stubs assembly is not
    /// older than the current sources.</summary>
    public static bool SourcesUnchangedSince(string implSourceDir, DateTime utcThreshold)
    {
        if (string.IsNullOrEmpty(implSourceDir) || !Directory.Exists(implSourceDir))
            return false;
        var fullSource = Path.GetFullPath(implSourceDir);
        var managedRoot = Path.GetDirectoryName(fullSource);
        if (managedRoot != null)
        {
            foreach (var buildFile in new[] { "Directory.Build.props", "Directory.Build.targets" })
            {
                var path = Path.Combine(managedRoot, buildFile);
                if (File.Exists(path) && File.GetLastWriteTimeUtc(path) >= utcThreshold)
                    return false;
            }
            var readerFieldsDir = Path.Combine(managedRoot, "Unbound.ReaderFields");
            if (Directory.Exists(readerFieldsDir))
            {
                foreach (var file in EnumerateSourceFiles(readerFieldsDir, new[] { ".cs", ".csproj" }))
                {
                    if (File.GetLastWriteTimeUtc(file) >= utcThreshold)
                        return false;
                }
            }
        }
        foreach (var file in EnumerateSourceFiles(fullSource, new[] { ".cs", ".csproj" }))
        {
            if (File.GetLastWriteTimeUtc(file) >= utcThreshold)
                return false;
        }
        return true;
    }

    static bool IsLockContention(IOException ex)
    {
        // Structural IOException subclasses (DirectoryNotFoundException, PathTooLongException, etc.)
        // are permanent errors, not lock contention.
        if (ex.GetType() != typeof(IOException))
            return false;
        // Windows ERROR_SHARING_VIOLATION (32) / ERROR_LOCK_VIOLATION (33)
        int win32 = ex.HResult & 0xFFFF;
        if ((ex.HResult & unchecked((int)0xFFFF0000)) == unchecked((int)0x80070000) && win32 is 32 or 33)
            return true;
        // Unix EAGAIN/EWOULDBLOCK (Linux: 11, macOS: 35) or CLR sharing violation HResults.
        return ex.HResult is 11 or 35 or unchecked((int)0x80070020) or unchecked((int)0x80070021);
    }

    static string SanitizeFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
            sb.Append(char.IsLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_');
        return sb.Length > 0 ? sb.ToString() : "stubs";
    }

    static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
        }
    }
}
