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
            var cacheFile = Path.Combine(request.CacheDir, "file-hashes-v2.bin");
            Assert.False(File.Exists(cacheFile));

            // Backdate source files past the 2-second racy-mtime margin so after cold compile and
            // backdating produced .ref.dlls, warm runs hit the persisted cache cleanly.
            var aged = DateTime.UtcNow.AddSeconds(-30);
            foreach (var asm in request.Assemblies)
                foreach (var src in asm.Sources)
                    File.SetLastWriteTimeUtc(src, aged);

            // Cold compile populates the persistent file-hash cache.
            var cold = new CompilerService().Compile(request);
            Assert.Equal(4, cold.Compiled);
            Assert.Equal(0, cold.Failed);
            Assert.True(File.Exists(cacheFile));

            // Freshly produced outputs (.dll/.ref.dll) are within the 2-second racy-mtime window,
            // so a same-tick, same-length edit on a freshly written source still triggers a recompile.
            var leafPath = request.Assemblies[^1].Sources[0];
            var now = DateTime.UtcNow;
            File.WriteAllText(leafPath, "public static class C3 { public static int Value() => C2.Value() + 10; }");
            File.SetLastWriteTimeUtc(leafPath, now);
            var racyFirst = new CompilerService().Compile(request);
            Assert.Equal(1, racyFirst.Compiled);
            Assert.Equal(0, racyFirst.Failed);

            // Same-length, identical-mtime overwrite while within the racy window must NOT serve a stale hash.
            File.WriteAllText(leafPath, "public static class C3 { public static int Value() => C2.Value() + 20; }");
            File.SetLastWriteTimeUtc(leafPath, now);
            var racySecond = new CompilerService().Compile(request);
            Assert.Equal(1, racySecond.Compiled);
            Assert.Equal(0, racySecond.Failed);

            // Once all inputs/outputs are aged past the 2-second racy window and re-recorded, a
            // subsequent fresh CompilerService hits the persisted cache without rewriting it.
            foreach (var file in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                if (!string.Equals(file, cacheFile, StringComparison.Ordinal))
                    File.SetLastWriteTimeUtc(file, aged);
            var settle = new CompilerService().Compile(request);
            Assert.Equal(0, settle.Compiled);
            Assert.Equal(4, settle.Cached);
            var settledCacheWriteUtc = File.GetLastWriteTimeUtc(cacheFile);

            var warm = new CompilerService().Compile(request);
            Assert.Equal(0, warm.Compiled);
            Assert.Equal(4, warm.Cached);
            Assert.Equal(0, warm.Failed);
            Assert.Equal(settledCacheWriteUtc, File.GetLastWriteTimeUtc(cacheFile));

            // Editing a source file invalidates its stamp and recompiles only affected assemblies.
            File.WriteAllText(leafPath, "public static class C3 { public static int Value() => C2.Value() + 77; }");
            var edited = new CompilerService().Compile(request);
            Assert.Equal(1, edited.Compiled);
            Assert.Equal(3, edited.Cached);
            Assert.Equal(0, edited.Failed);

            // Corrupting the cache file with an invalid 7-bit string length (FormatException) and
            // with trailing bytes must both recover cleanly without failing compilation.
            var badVarint = new byte[29];
            BitConverter.GetBytes(0x31434855u).CopyTo(badVarint, 0); // "UHC1"
            BitConverter.GetBytes(2).CopyTo(badVarint, 4);           // FormatVersion = 2
            BitConverter.GetBytes(DateTime.UtcNow.Ticks).CopyTo(badVarint, 8);
            BitConverter.GetBytes(1).CopyTo(badVarint, 16);          // count = 1
            badVarint[20] = 0xFF; badVarint[21] = 0xFF; badVarint[22] = 0xFF;
            badVarint[23] = 0xFF; badVarint[24] = 0xFF;              // invalid 7-bit Int32
            File.WriteAllBytes(cacheFile, badVarint);
            var recoveredVarint = new CompilerService().Compile(request);
            Assert.Equal(0, recoveredVarint.Compiled);
            Assert.Equal(4, recoveredVarint.Cached);
            Assert.Equal(0, recoveredVarint.Failed);

            // Append trailing garbage bytes to a valid cache file and verify clean recovery.
            using (var append = new FileStream(cacheFile, FileMode.Append, FileAccess.Write))
                append.Write(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF });
            var recoveredTrailing = new CompilerService().Compile(request);
            Assert.Equal(0, recoveredTrailing.Compiled);
            Assert.Equal(4, recoveredTrailing.Cached);
            Assert.Equal(0, recoveredTrailing.Failed);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void PluginMtimeRewriteWithIdenticalBytesKeepsCompileCacheHitAndRealChangeRecompiles()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var bclRefs = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);

            // Emit a real precompiled plugin DLL to act as an auto-referenced plugin.
            string CompilePlugin(string sourceCode, string outputPath)
            {
                var pluginReq = new CompileRequest
                {
                    CacheDir = Path.Combine(root, "plugin-build-cache"),
                    LanguageVersion = "latest",
                };
                pluginReq.BclReferences.AddRange(bclRefs);
                var pluginSrc = Path.Combine(root, "PluginSrc.cs");
                File.WriteAllText(pluginSrc, sourceCode);
                pluginReq.Assemblies.Add(new AssemblySpec { Name = "SamplePlugin", Sources = { pluginSrc } });
                var res = new CompilerService().Compile(pluginReq);
                Assert.Equal(0, res.Failed);
                File.Copy(res.Assemblies[0].Dll!, outputPath, overwrite: true);
                return outputPath;
            }

            var pluginDir = Path.Combine(root, "Plugins");
            Directory.CreateDirectory(pluginDir);
            var pluginDll = CompilePlugin(
                "public static class SamplePluginApi { public const int Version = 1; }",
                Path.Combine(pluginDir, "SamplePlugin.dll"));

            var libSrc = Path.Combine(root, "Lib.cs");
            var appSrc = Path.Combine(root, "App.cs");
            File.WriteAllText(libSrc, "public static class Lib { public static int V() => SamplePluginApi.Version; }");
            File.WriteAllText(appSrc, "#if FEATURE_X\npublic static class App { public static int V() => Lib.V() + 100; }\n#else\npublic static class App { public static int V() => Lib.V() + 1; }\n#endif\n");

            CompileRequest MakeRequest(params string[] defines)
            {
                var req = new CompileRequest
                {
                    CacheDir = Path.Combine(root, "cache"),
                    LanguageVersion = "latest",
                };
                req.BclReferences.AddRange(bclRefs);
                var libSpec = new AssemblySpec { Name = "Lib", Sources = { libSrc }, Plugins = { pluginDll } };
                var appSpec = new AssemblySpec { Name = "App", Sources = { appSrc }, References = { "Lib" }, Plugins = { pluginDll } };
                libSpec.Defines.AddRange(defines);
                appSpec.Defines.AddRange(defines);
                req.Assemblies.Add(libSpec);
                req.Assemblies.Add(appSpec);
                return req;
            }

            var cold = new CompilerService().Compile(MakeRequest());
            Assert.Equal(2, cold.Compiled);
            Assert.Equal(0, cold.Cached);
            Assert.Equal(0, cold.Failed);

            // Rewrite the plugin DLL with identical bytes and a fresh mtime (as an installer
            // script re-extracting bundled plugin DLLs during startup does): warm boot must hit
            // the cache for all dependent assemblies with zero recompiles.
            var identicalBytes = File.ReadAllBytes(pluginDll);
            File.WriteAllBytes(pluginDll, identicalBytes);
            File.SetLastWriteTimeUtc(pluginDll, DateTime.UtcNow.AddSeconds(5));
            var afterIdenticalRewrite = new CompilerService().Compile(MakeRequest());
            Assert.Equal(0, afterIdenticalRewrite.Compiled);
            Assert.Equal(2, afterIdenticalRewrite.Cached);
            Assert.Equal(0, afterIdenticalRewrite.Failed);

            // Negative control 1: modifying the plugin DLL's actual bytes (even with identical
            // mtime inside the racy window) must invalidate and recompile dependent assemblies.
            var fixedStamp = DateTime.UtcNow;
            CompilePlugin(
                "public static class SamplePluginApi { public const int Version = 2; }",
                pluginDll);
            File.SetLastWriteTimeUtc(pluginDll, fixedStamp);
            var afterPluginChange = new CompilerService().Compile(MakeRequest());
            Assert.Equal(2, afterPluginChange.Compiled);
            Assert.Equal(0, afterPluginChange.Cached);
            Assert.Equal(0, afterPluginChange.Failed);

            // Negative control 2: toggling an evaluated #if define must still recompile the
            // affected assembly while leaving the unaffected assembly cached.
            var afterDefineChange = new CompilerService().Compile(MakeRequest("FEATURE_X"));
            Assert.Equal(1, afterDefineChange.Compiled);
            Assert.Equal(1, afterDefineChange.Cached);
            Assert.Equal(0, afterDefineChange.Failed);
            Assert.Equal("compiled", afterDefineChange.Assemblies.Single(a => a.Name == "App").Status);
            Assert.Equal("cached", afterDefineChange.Assemblies.Single(a => a.Name == "Lib").Status);

            // Cold FileHashCache.HasPersistedEntries must remain false even after GetFileIdentity
            // populates in-memory hashes, and become true only after SaveIfDirty() + Load().
            var freshCacheDir = Path.Combine(root, "fresh-hash-cache");
            var coldCache = FileHashCache.Load(freshCacheDir);
            Assert.False(coldCache.HasPersistedEntries);
            var id = coldCache.GetFileIdentity(pluginDll);
            Assert.StartsWith(pluginDll + "=", id, StringComparison.Ordinal);
            Assert.False(coldCache.HasPersistedEntries);
            coldCache.SaveIfDirty();

            var warmCache = FileHashCache.Load(freshCacheDir);
            Assert.True(warmCache.HasPersistedEntries);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
