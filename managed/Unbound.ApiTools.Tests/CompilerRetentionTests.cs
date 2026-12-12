using System;
using System.IO;
using System.Linq;
using Unbound.Compiler;
using Xunit;

namespace Unbound.ApiTools.Tests;

public class CompilerRetentionTests
{
    static CompileRequest MakeDependencyChainRequest(string root, int assemblyCount)
    {
        var request = new CompileRequest
        {
            CacheDir = Path.Combine(root, "cache"),
            LanguageVersion = "latest",
        };
        request.BclReferences.AddRange(
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator));

        for (int i = 0; i < assemblyCount; i++)
        {
            var src = Path.Combine(root, $"Asm{i}.cs");
            string body = i == 0
                ? "public static class C0 { public static int Value() => 1; }"
                : $"public static class C{i} {{ public static int Value() => C{i - 1}.Value() + 1; }}";
            File.WriteAllText(src, body);
            var spec = new AssemblySpec { Name = $"Asm{i}", Sources = { src } };
            if (i > 0) spec.References.Add($"Asm{i - 1}");
            request.Assemblies.Add(spec);
        }
        return request;
    }

    [Fact]
    public void CompileReleasesTransientRoslynObjectsAndSupportsIncrementalAndCurrentCompilation()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var request = MakeDependencyChainRequest(root, 8);
            var service = new CompilerService();

            // Cold compile: all 8 assemblies compile across dependency chain.
            var cold = service.Compile(request);
            Assert.Equal(8, cold.Compiled);
            Assert.Equal(0, cold.Failed);

            // All heavy Roslyn objects (CSharpCompilation, Generated, Generators, SyntaxTrees,
            // MetadataImageReference, FileReferences) must be released immediately after Compile().
            var statsAfterCold = service.GetRetentionStats();
            Assert.Equal(0, statsAfterCold.Compilations);
            Assert.Equal(0, statsAfterCold.SyntaxTrees);
            Assert.Equal(0, statsAfterCold.Interfaces);
            Assert.Equal(0, statsAfterCold.FileReferences);
            Assert.Equal(8, statsAfterCold.CachedSources);

            // ReleaseStartupCaches drops SourceFile stamp/path caches too while keeping Keys/Results.
            service.ReleaseStartupCaches();
            var statsAfterRelease = service.GetRetentionStats();
            Assert.Equal(0, statsAfterRelease.Compilations);
            Assert.Equal(0, statsAfterRelease.SyntaxTrees);
            Assert.Equal(0, statsAfterRelease.Interfaces);
            Assert.Equal(0, statsAfterRelease.FileReferences);
            Assert.Equal(0, statsAfterRelease.CachedSources);

            // Incremental recompile after ReleaseStartupCaches still reports all assemblies unchanged
            // (preserving CompilationPipeline event semantics) and retains no Roslyn objects.
            var unchanged = service.Compile(request);
            Assert.Equal(0, unchanged.Compiled);
            Assert.Equal(0, unchanged.Cached);
            Assert.Equal(0, unchanged.Failed);
            Assert.All(unchanged.Assemblies, a => Assert.Equal("unchanged", a.Status));
            Assert.Equal(0, service.GetRetentionStats().Interfaces);
            Assert.Equal(0, service.GetRetentionStats().FileReferences);

            // Editing a leaf assembly's body recompiles only that leaf (lazily loading its
            // dependency's .ref.dll from disk) and releases transient state again.
            var leafPath = request.Assemblies[^1].Sources[0];
            File.WriteAllText(leafPath, "public static class C7 { public static int Value() => C6.Value() + 42; }");
            var edited = service.Compile(request);
            Assert.Equal(1, edited.Compiled);
            Assert.Equal(0, edited.Failed);
            Assert.Equal("compiled", edited.Assemblies[^1].Status);
            for (int i = 0; i < edited.Assemblies.Count - 1; i++)
                Assert.Equal("unchanged", edited.Assemblies[i].Status);
            Assert.Equal(0, service.GetRetentionStats().Compilations);
            Assert.Equal(0, service.GetRetentionStats().Interfaces);

            // CurrentCompilation still works cleanly even immediately after ReleaseStartupCaches().
            service.ReleaseStartupCaches();
            var (compilation, refs) = service.CurrentCompilation(request.Assemblies[^1], request);
            Assert.NotNull(compilation);
            Assert.NotEmpty(refs);
            Assert.Empty(compilation!.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));

            // Explicit ReleaseMemory() clears the compilation built by CurrentCompilation().
            service.ReleaseMemory();
            Assert.Equal(0, service.GetRetentionStats().Compilations);
            Assert.Equal(0, service.GetRetentionStats().Interfaces);
            Assert.Equal(0, service.GetRetentionStats().FileReferences);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void WarmDiskCacheHitLoadsNoMetadataReferences()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var request = MakeDependencyChainRequest(root, 4);
            var coldService = new CompilerService();
            Assert.Equal(4, coldService.Compile(request).Compiled);

            // Fresh CompilerService simulating a warm engine start with all outputs cached on disk.
            var warmService = new CompilerService();
            var warm = warmService.Compile(request);
            Assert.Equal(0, warm.Compiled);
            Assert.Equal(4, warm.Cached);
            Assert.Equal(0, warm.Failed);

            var stats = warmService.GetRetentionStats();
            Assert.Equal(0, stats.Compilations);
            Assert.Equal(0, stats.SyntaxTrees);
            Assert.Equal(0, stats.Interfaces);
            Assert.Equal(0, stats.FileReferences);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MidChainApiEditAndPurgedRefDllRecoverCleanlyAfterReleaseStartupCaches()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var request = MakeDependencyChainRequest(root, 4);
            var service = new CompilerService();
            var initial = service.Compile(request);
            Assert.Equal(4, initial.Compiled);
            Assert.Equal(0, initial.Failed);

            service.ReleaseStartupCaches();

            // Edit Asm1's public surface: Asm0 stays unchanged, Asm1 recompiles (loading Asm0's
            // .ref.dll lazily), and Asm2+Asm3 recompile against Asm1's updated public surface.
            File.WriteAllText(request.Assemblies[1].Sources[0],
                "public static class C1 { public static int Value() => C0.Value() + 1; public static int Extra() => 99; }");
            var apiChange = service.Compile(request);
            Assert.Equal(0, apiChange.Failed);
            Assert.Equal("unchanged", apiChange.Assemblies[0].Status);
            Assert.Equal("compiled", apiChange.Assemblies[1].Status);
            Assert.Equal("compiled", apiChange.Assemblies[2].Status);
            Assert.Equal(0, service.GetRetentionStats().Compilations);
            Assert.Equal(0, service.GetRetentionStats().Interfaces);

            // Control: if Asm0's .ref.dll is manually deleted on disk, the unchanged fast path
            // detects the missing .ref.dll and rebuilds Asm0 cleanly instead of failing later.
            var asm0RefDll = Path.ChangeExtension(apiChange.Assemblies[0].Dll!, null) + ".ref.dll";
            Assert.True(File.Exists(asm0RefDll));
            File.Delete(asm0RefDll);
            var recovered = service.Compile(request);
            Assert.Equal(0, recovered.Failed);
            Assert.Equal("compiled", recovered.Assemblies[0].Status);
            Assert.True(File.Exists(asm0RefDll));
            Assert.Equal(0, service.GetRetentionStats().Compilations);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PersistentFileHashCacheReusesWarmHashesAndInvalidatesOnEditOrCorruption()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var request = MakeDependencyChainRequest(root, 4);
            var cacheFile = Path.Combine(request.CacheDir, "file-hashes-v1.bin");
            Assert.False(File.Exists(cacheFile));

            // Cold compile populates the persistent file-hash cache.
            var cold = new CompilerService().Compile(request);
            Assert.Equal(4, cold.Compiled);
            Assert.Equal(0, cold.Failed);
            Assert.True(File.Exists(cacheFile));
            var firstCacheWriteUtc = File.GetLastWriteTimeUtc(cacheFile);

            // A fresh CompilerService (simulating a new process warm boot) hits all 4 cached
            // assemblies without rewriting the hash cache when nothing changed.
            var warm = new CompilerService().Compile(request);
            Assert.Equal(0, warm.Compiled);
            Assert.Equal(4, warm.Cached);
            Assert.Equal(0, warm.Failed);
            Assert.Equal(firstCacheWriteUtc, File.GetLastWriteTimeUtc(cacheFile));

            // Editing a source file invalidates its stamp and recompiles only affected assemblies.
            var leafPath = request.Assemblies[^1].Sources[0];
            File.WriteAllText(leafPath, "public static class C3 { public static int Value() => C2.Value() + 77; }");
            var edited = new CompilerService().Compile(request);
            Assert.Equal(1, edited.Compiled);
            Assert.Equal(3, edited.Cached);
            Assert.Equal(0, edited.Failed);

            // Corrupting the cache file recovers cleanly without failing compilation.
            File.WriteAllBytes(cacheFile, new byte[] { 0x55, 0x48, 0x43, 0x31, 0x01, 0x00, 0x00, 0x00, 0xFF });
            var recovered = new CompilerService().Compile(request);
            Assert.Equal(0, recovered.Compiled);
            Assert.Equal(4, recovered.Cached);
            Assert.Equal(0, recovered.Failed);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
