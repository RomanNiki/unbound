using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using Unbound.Compiler;
using Xunit;

namespace Unbound.ApiTools.Tests;

public class TargetSwitchCacheTests
{
    static List<string> BclRefs() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .ToList();

    static int InvokeStaticInt(string dllPath, string typeName, string methodName, params string[] dependencyDlls)
    {
        var alc = new AssemblyLoadContext("TargetSwitchVerify", isCollectible: true);
        try
        {
            foreach (var dep in dependencyDlls)
            {
                using var dfs = File.OpenRead(dep);
                alc.LoadFromStream(dfs);
            }
            using var fs = File.OpenRead(dllPath);
            var asm = alc.LoadFromStream(fs);
            var type = asm.GetType(typeName, throwOnError: true)!;
            var method = type.GetMethod(methodName)!;
            return (int)method.Invoke(null, null)!;
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void TargetSwitchReusesTargetInsensitiveAssembliesAndRecompilesSensitiveOnes()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var cacheDir = Path.Combine(root, "cache");
            var baseSrc = Path.Combine(root, "Base.cs");
            var midSrc = Path.Combine(root, "Middle.cs");
            var leafSrc = Path.Combine(root, "Leaf.cs");

            // Base has a method-body #if UNITY_ANDROID (public surface stays identical across targets).
            File.WriteAllText(baseSrc, """
                public static class BaseApi
                {
                    public static int PlatformCode()
                    {
                #if UNITY_ANDROID
                        return 200;
                #else
                        return 100;
                #endif
                    }
                }
                """);
            // Middle and Leaf have no target-specific #if directives at all.
            File.WriteAllText(midSrc, "public static class MidApi { public static int Value() => BaseApi.PlatformCode() + 10; }");
            File.WriteAllText(leafSrc, "public static class LeafApi { public static int Value() => MidApi.Value() + 1; }");

            CompileRequest MakeReq(params string[] defines) => new()
            {
                CacheDir = cacheDir,
                LanguageVersion = "latest",
                BclReferences = BclRefs(),
                Assemblies =
                {
                    new AssemblySpec { Name = "Base", Sources = { baseSrc }, Defines = defines.ToList() },
                    new AssemblySpec { Name = "Middle", Sources = { midSrc }, References = { "Base" }, Defines = defines.ToList() },
                    new AssemblySpec { Name = "Leaf", Sources = { leafSrc }, References = { "Middle" }, Defines = defines.ToList() },
                },
            };

            var standalone = new CompilerService().Compile(MakeReq("UNITY_EDITOR", "UNITY_STANDALONE", "UNITY_64"));
            Assert.Equal(3, standalone.Compiled);
            Assert.Equal(0, standalone.Failed);
            Assert.Equal(111, InvokeStaticInt(
                standalone.Assemblies[2].Dll!, "LeafApi", "Value",
                standalone.Assemblies[0].Dll!, standalone.Assemblies[1].Dll!));

            // Switch to Android in a fresh CompilerService: only Base recompiles; Middle & Leaf
            // hit the define-sensitivity cache because Base's public InterfaceHash did not change.
            var android = new CompilerService().Compile(MakeReq("UNITY_EDITOR", "UNITY_ANDROID", "PLATFORM_ANDROID"));
            Assert.Equal(0, android.Failed);
            Assert.Equal(1, android.Compiled);
            Assert.Equal(2, android.Cached);
            Assert.Equal("compiled", android.Assemblies[0].Status);
            Assert.Equal("cached", android.Assemblies[1].Status);
            Assert.Equal("cached", android.Assemblies[2].Status);
            Assert.Equal(211, InvokeStaticInt(
                android.Assemblies[2].Dll!, "LeafApi", "Value",
                android.Assemblies[0].Dll!, android.Assemblies[1].Dll!));

            // Switch back to Standalone: all 3 are cached (0 compiled).
            var back = new CompilerService().Compile(MakeReq("UNITY_EDITOR", "UNITY_STANDALONE", "UNITY_64"));
            Assert.Equal(0, back.Failed);
            Assert.Equal(0, back.Compiled);
            Assert.Equal(3, back.Cached);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TargetSwitchRecompilesDownstreamWhenPublicApiChangesUnderDefine()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var cacheDir = Path.Combine(root, "cache");
            var baseSrc = Path.Combine(root, "Base.cs");
            var leafSrc = Path.Combine(root, "Leaf.cs");

            File.WriteAllText(baseSrc, """
                public static class BaseApi
                {
                    public static int Value() => 1;
                #if UNITY_ANDROID
                    public static int AndroidExtra() => 2;
                #endif
                }
                """);
            File.WriteAllText(leafSrc, "public static class LeafApi { public static int Value() => BaseApi.Value(); }");

            CompileRequest MakeReq(params string[] defines) => new()
            {
                CacheDir = cacheDir,
                LanguageVersion = "latest",
                BclReferences = BclRefs(),
                Assemblies =
                {
                    new AssemblySpec { Name = "Base", Sources = { baseSrc }, Defines = defines.ToList() },
                    new AssemblySpec { Name = "Leaf", Sources = { leafSrc }, References = { "Base" }, Defines = defines.ToList() },
                },
            };

            var r1 = new CompilerService().Compile(MakeReq("UNITY_STANDALONE"));
            Assert.Equal(2, r1.Compiled);
            Assert.Equal(0, r1.Failed);

            // Base's public surface changes on Android, so Leaf's baseKey changes and Leaf recompiles too.
            var r2 = new CompilerService().Compile(MakeReq("UNITY_ANDROID"));
            Assert.Equal(2, r2.Compiled);
            Assert.Equal(0, r2.Failed);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void NestedPreprocessorDirectivesAndElifInvalidationAreSound()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var cacheDir = Path.Combine(root, "cache");
            var src = Path.Combine(root, "Nested.cs");
            File.WriteAllText(src, """
                public static class Nested
                {
                    public static int Value()
                    {
                #if OUTER
                    #if INNER
                        return 3;
                    #else
                        return 2;
                    #endif
                #elif ALT
                        return 4;
                #else
                        return 1;
                #endif
                    }
                }
                """);

            CompileRequest MakeReq(params string[] defines) => new()
            {
                CacheDir = cacheDir,
                LanguageVersion = "latest",
                BclReferences = BclRefs(),
                Assemblies = { new AssemblySpec { Name = "Nested", Sources = { src }, Defines = defines.ToList() } },
            };

            // 1. Neither OUTER nor ALT defined: returns 1.
            var r1 = new CompilerService().Compile(MakeReq("UNRELATED_A"));
            Assert.Equal(1, r1.Compiled);
            Assert.Equal(1, InvokeStaticInt(r1.Assemblies[0].Dll!, "Nested", "Value"));

            // 2. INNER flips while OUTER is still false: disabled branch cannot affect output -> cache hit!
            var r2 = new CompilerService().Compile(MakeReq("UNRELATED_B", "INNER"));
            Assert.Equal(0, r2.Compiled);
            Assert.Equal(1, r2.Cached);
            Assert.Equal(1, InvokeStaticInt(r2.Assemblies[0].Dll!, "Nested", "Value"));

            // 3. ALT flips to true (#elif): MUST miss and return 4.
            var r3 = new CompilerService().Compile(MakeReq("ALT"));
            Assert.Equal(1, r3.Compiled);
            Assert.Equal(4, InvokeStaticInt(r3.Assemblies[0].Dll!, "Nested", "Value"));

            // 4. OUTER flips to true with INNER false: MUST miss and return 2.
            var r4 = new CompilerService().Compile(MakeReq("OUTER"));
            Assert.Equal(1, r4.Compiled);
            Assert.Equal(2, InvokeStaticInt(r4.Assemblies[0].Dll!, "Nested", "Value"));

            // 5. INNER now flips to true while OUTER is true: MUST miss and return 3.
            var r5 = new CompilerService().Compile(MakeReq("OUTER", "INNER"));
            Assert.Equal(1, r5.Compiled);
            Assert.Equal(3, InvokeStaticInt(r5.Assemblies[0].Dll!, "Nested", "Value"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ConditionalAttributeAcrossAndWithinAssembliesTriggersCacheMissOnDefineChange()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var cacheDir = Path.Combine(root, "cache");
            var utilSrc = Path.Combine(root, "Util.cs");
            var callerSrc = Path.Combine(root, "Caller.cs");

            // Util declares [Conditional("UNITY_ANDROID")] via a const expression.
            File.WriteAllText(utilSrc, """
                using System.Diagnostics;
                public static class Util
                {
                    private const string AndroidSymbol = "UNITY_ANDROID";
                    public static int Counter;
                    [Conditional(AndroidSymbol)]
                    public static void BumpAndroid() { Counter += 7; }
                }
                """);
            // Caller has ZERO #if directives, calls both cross-assembly and own [Conditional] methods.
            File.WriteAllText(callerSrc, """
                using System.Diagnostics;
                public static class Caller
                {
                    private const string OwnSymbol = "OWN_FLAG";
                    private static int s_Local;
                    [Conditional(OwnSymbol)]
                    private static void BumpLocal() { s_Local += 3; }

                    public static int Run()
                    {
                        Util.Counter = 0;
                        s_Local = 0;
                        Util.BumpAndroid();
                        BumpLocal();
                        return Util.Counter + s_Local;
                    }
                }
                """);

            CompileRequest MakeReq(params string[] defines) => new()
            {
                CacheDir = cacheDir,
                LanguageVersion = "latest",
                BclReferences = BclRefs(),
                Assemblies =
                {
                    new AssemblySpec { Name = "Util", Sources = { utilSrc }, Defines = defines.ToList() },
                    new AssemblySpec { Name = "Caller", Sources = { callerSrc }, References = { "Util" }, Defines = defines.ToList() },
                },
            };

            // Standalone: neither UNITY_ANDROID nor OWN_FLAG defined -> Run() returns 0.
            var r1 = new CompilerService().Compile(MakeReq("UNITY_STANDALONE"));
            Assert.Equal(2, r1.Compiled);
            Assert.Equal(0, InvokeStaticInt(r1.Assemblies[1].Dll!, "Caller", "Run", r1.Assemblies[0].Dll!));

            // Unrelated define change -> BOTH Util and Caller hit cache!
            var r2 = new CompilerService().Compile(MakeReq("UNITY_STANDALONE_LINUX", "FOO_BAR"));
            Assert.Equal(0, r2.Compiled);
            Assert.Equal(2, r2.Cached);
            Assert.Equal(0, InvokeStaticInt(r2.Assemblies[1].Dll!, "Caller", "Run", r2.Assemblies[0].Dll!));

            // Switch to Android: Caller MUST miss because Util has [Conditional("UNITY_ANDROID")] -> Run() returns 7!
            var r3 = new CompilerService().Compile(MakeReq("UNITY_ANDROID"));
            Assert.Equal(0, r3.Failed);
            Assert.Equal("compiled", r3.Assemblies[1].Status);
            Assert.Equal(7, InvokeStaticInt(r3.Assemblies[1].Dll!, "Caller", "Run", r3.Assemblies[0].Dll!));

            // Enable OWN_FLAG too: Caller MUST miss because of own [Conditional(OwnSymbol)] -> Run() returns 10!
            var r4 = new CompilerService().Compile(MakeReq("UNITY_ANDROID", "OWN_FLAG"));
            Assert.Equal(0, r4.Failed);
            Assert.Equal("compiled", r4.Assemblies[1].Status);
            Assert.Equal(10, InvokeStaticInt(r4.Assemblies[1].Dll!, "Caller", "Run", r4.Assemblies[0].Dll!));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CorruptDefineIndexAndMissingCachedArtifactsRecoverCleanly()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var cacheDir = Path.Combine(root, "cache");
            var src = Path.Combine(root, "Plain.cs");
            File.WriteAllText(src, "public static class Plain { public static int V() => 42; }");

            CompileRequest MakeReq(params string[] defines) => new()
            {
                CacheDir = cacheDir,
                LanguageVersion = "latest",
                BclReferences = BclRefs(),
                Assemblies = { new AssemblySpec { Name = "Plain", Sources = { src }, Defines = defines.ToList() } },
            };

            var r1 = new CompilerService().Compile(MakeReq("UNITY_STANDALONE"));
            Assert.Equal(1, r1.Compiled);
            var asmDir = Path.Combine(cacheDir, "Plain");
            var indexFile = Directory.GetFiles(asmDir, "*.define-index.json").Single();

            // Corrupt the define-index file: switching target must recover cleanly by compiling.
            File.WriteAllText(indexFile, "{not-valid-json");
            var r2 = new CompilerService().Compile(MakeReq("UNITY_ANDROID"));
            Assert.Equal(0, r2.Failed);
            Assert.Equal(1, r2.Compiled);

            // Delete the recorded .ref.dll of r2 and switch to a third define set: must detect the
            // missing .ref.dll and rebuild cleanly instead of returning a broken cache entry.
            var r2RefDll = Path.ChangeExtension(r2.Assemblies[0].Dll!, null) + ".ref.dll";
            File.Delete(r2RefDll);
            var r3 = new CompilerService().Compile(MakeReq("UNITY_IOS"));
            Assert.Equal(0, r3.Failed);
            Assert.Equal(1, r3.Compiled);
            Assert.Equal(42, InvokeStaticInt(r3.Assemblies[0].Dll!, "Plain", "V"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CustomAnalyzersOptOutOfDefineSensitivityCache()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var cacheDir = Path.Combine(root, "cache");
            var src = Path.Combine(root, "Plain.cs");
            var fakeAnalyzer = Path.Combine(root, "Custom.Generator.dll");
            File.WriteAllText(src, "public static class Plain { public static int V() => 7; }");
            // Create a valid empty DLL so analyzer loading does not fail with IOException;
            // we only need a non-allowlisted filename (not in s_KnownDefineIndependentAnalyzers).
            var emptyAsmReq = new CompileRequest
            {
                CacheDir = Path.Combine(root, "bootstrap"),
                LanguageVersion = "latest",
                BclReferences = BclRefs(),
                Assemblies = { new AssemblySpec { Name = "Custom.Generator", Sources = { src } } },
            };
            var built = new CompilerService().Compile(emptyAsmReq);
            Assert.Equal(0, built.Failed);
            File.Copy(built.Assemblies[0].Dll!, fakeAnalyzer);

            // 1. Non-allowlisted spec.Analyzers must opt out of define-sensitivity index.
            CompileRequest MakeSpecReq(params string[] defines) => new()
            {
                CacheDir = cacheDir,
                LanguageVersion = "latest",
                BclReferences = BclRefs(),
                Assemblies =
                {
                    new AssemblySpec
                    {
                        Name = "WithSpecAnalyzer",
                        Sources = { src },
                        Defines = defines.ToList(),
                        Analyzers = { fakeAnalyzer },
                    },
                },
            };
            var s1 = new CompilerService().Compile(MakeSpecReq("UNITY_STANDALONE"));
            Assert.Equal(1, s1.Compiled);
            Assert.Equal(0, s1.Failed);
            var s2 = new CompilerService().Compile(MakeSpecReq("UNITY_ANDROID"));
            Assert.Equal(1, s2.Compiled);
            Assert.Equal(0, s2.Cached);
            Assert.Empty(Directory.GetFiles(Path.Combine(cacheDir, "WithSpecAnalyzer"), "*.define-index.json"));

            // 2. Non-allowlisted request.Analyzers must also opt out of define-sensitivity index.
            CompileRequest MakeReqAnalyzer(params string[] defines) => new()
            {
                CacheDir = cacheDir,
                LanguageVersion = "latest",
                BclReferences = BclRefs(),
                Analyzers = { fakeAnalyzer },
                Assemblies =
                {
                    new AssemblySpec
                    {
                        Name = "WithReqAnalyzer",
                        Sources = { src },
                        Defines = defines.ToList(),
                    },
                },
            };
            var q1 = new CompilerService().Compile(MakeReqAnalyzer("UNITY_STANDALONE"));
            Assert.Equal(1, q1.Compiled);
            Assert.Equal(0, q1.Failed);
            var q2 = new CompilerService().Compile(MakeReqAnalyzer("UNITY_ANDROID"));
            Assert.Equal(1, q2.Compiled);
            Assert.Equal(0, q2.Cached);
            Assert.Empty(Directory.GetFiles(Path.Combine(cacheDir, "WithReqAnalyzer"), "*.define-index.json"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DagSchedulerHandlesDuplicateReferencesAndCyclicFallbackWithoutDeadlock()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var cacheDir = Path.Combine(root, "cache");
            var aSrc = Path.Combine(root, "A.cs");
            var bSrc = Path.Combine(root, "B.cs");
            var cSrc = Path.Combine(root, "C.cs");
            File.WriteAllText(aSrc, "public static class A { public static int V() => 1; }");
            File.WriteAllText(bSrc, "public static class B { public static int V() => A.V() + 2; }");
            File.WriteAllText(cSrc, "public static class C { public static int V() => 3; }");

            // Duplicate references and self-reference must compile cleanly.
            var dupReq = new CompileRequest
            {
                CacheDir = cacheDir,
                LanguageVersion = "latest",
                BclReferences = BclRefs(),
                Assemblies =
                {
                    new AssemblySpec { Name = "A", Sources = { aSrc }, References = { "A" } },
                    new AssemblySpec { Name = "B", Sources = { bSrc }, References = { "A", "A", "A" } },
                },
            };
            var dupRes = new CompilerService().Compile(dupReq);
            Assert.Equal(0, dupRes.Failed);
            Assert.Equal(2, dupRes.Compiled);
            Assert.Equal(3, InvokeStaticInt(dupRes.Assemblies[1].Dll!, "B", "V", dupRes.Assemblies[0].Dll!));

            // Malformed cyclic graph (C <-> D) must terminate cleanly via fallback without hanging.
            var dSrc = Path.Combine(root, "D.cs");
            File.WriteAllText(dSrc, "public static class D { public static int V() => 4; }");
            var cycleReq = new CompileRequest
            {
                CacheDir = cacheDir,
                LanguageVersion = "latest",
                BclReferences = BclRefs(),
                Assemblies =
                {
                    new AssemblySpec { Name = "C", Sources = { cSrc }, References = { "D" } },
                    new AssemblySpec { Name = "D", Sources = { dSrc }, References = { "C" } },
                },
            };
            var cycleRes = new CompilerService().Compile(cycleReq);
            Assert.Equal(2, cycleRes.Assemblies.Count);
            Assert.All(cycleRes.Assemblies, a => Assert.NotNull(a.Status));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
