using System;
using System.IO;
using Unbound.Compiler;
using Xunit;

namespace Unbound.ApiTools.Tests;

/// <summary>Verifies that <see cref="CompileRequest.PackageFingerprint"/> partitions the compiler
/// cache cleanly when switching package providers (<c>unity</c> &lt;-&gt; <c>unbound</c>).</summary>
public class PackageProviderCacheTests
{
    static CompileRequest MakeRequest(string cacheDir, string sourcePath, string fingerprint)
    {
        var request = new CompileRequest
        {
            CacheDir = cacheDir,
            LanguageVersion = "9.0",
            PackageFingerprint = fingerprint,
        };
        request.BclReferences.AddRange(
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator));
        var spec = new AssemblySpec { Name = "ProviderSwitchGame" };
        spec.Sources.Add(sourcePath);
        request.Assemblies.Add(spec);
        return request;
    }

    [Fact]
    public void TogglingPackageFingerprintInvalidatesCacheAndProducesDistinctDllPaths()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var src = Path.Combine(root, "Assets", "Game.cs");
            Directory.CreateDirectory(Path.GetDirectoryName(src)!);
            File.WriteAllText(src, "public class Game { public int Value() => 42; }\n");
            var cacheDir = Path.Combine(root, "ScriptAssemblies");

            var compiler = new CompilerService();
            var unity = compiler.Compile(MakeRequest(cacheDir, src, "unity-pkg-fingerprint-1"));
            Assert.Equal(0, unity.Failed);
            Assert.Equal("compiled", unity.Assemblies[0].Status);
            var unityDll = unity.Assemblies[0].Dll;
            Assert.False(string.IsNullOrEmpty(unityDll));

            // Switching to unbound provider fingerprint must NOT reuse the unity DLL.
            var unbound = compiler.Compile(MakeRequest(cacheDir, src, "unbound-pkg-fingerprint-2"));
            Assert.Equal(0, unbound.Failed);
            Assert.Equal("compiled", unbound.Assemblies[0].Status);
            var unboundDll = unbound.Assemblies[0].Dll;
            Assert.False(string.IsNullOrEmpty(unboundDll));
            Assert.NotEqual(unityDll, unboundDll);

            // Switching back to the original unity fingerprint reuses the cached unity DLL cleanly.
            var unityAgain = new CompilerService().Compile(MakeRequest(cacheDir, src, "unity-pkg-fingerprint-1"));
            Assert.Equal(0, unityAgain.Failed);
            Assert.Equal("cached", unityAgain.Assemblies[0].Status);
            Assert.Equal(unityDll, unityAgain.Assemblies[0].Dll);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
