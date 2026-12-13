using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Unbound.Compiler;
using Unity.CompilationPipeline.Common.ILPostProcessing;
using Xunit;

namespace Unbound.ApiTools.Tests;

public class CompilerOptimizationTests
{
    static List<string> BclRefs() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .ToList();

    static int InvokeStaticInt(string dllPath, string typeName, string methodName, params string[] dependencyDlls)
    {
        var alc = new AssemblyLoadContext("CompilerOptVerify", isCollectible: true);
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
    public void SourceScanHintsAndAstVerificationHandleEscapesAliasesCommentsAndUtf16()
    {
        // Plain C# file with no tilde or generator keywords produces None hints.
        var plainBytes = Encoding.UTF8.GetBytes("public class Plain { public int X => 1; }\n");
        Assert.Equal(SourceScanHints.None, FinalizerGuard.ScanSourceBytes(plainBytes));

        // String literal containing \u00A0 triggers the conservative byte hint, then AST
        // verification proves no generator attribute is present.
        var stringEscapeCode = "public class HttpUtil { public const string Nbsp = \"\\u00A0\"; }\n";
        var stringEscapeBytes = Encoding.UTF8.GetBytes(stringEscapeCode);
        var escapeHints = FinalizerGuard.ScanSourceBytes(stringEscapeBytes);
        Assert.NotEqual(SourceScanHints.None, escapeHints & SourceScanHints.MayUsePropertyBagGenerator);
        Assert.NotEqual(SourceScanHints.None, escapeHints & SourceScanHints.MayUseUxmlGenerator);
        var escapeTree = CSharpSyntaxTree.ParseText(stringEscapeCode);
        var (hasPropEsc, hasUxmlEsc) = FinalizerGuard.ScanParsedTreesForGeneratorAttributes(
            new[] { escapeTree }, checkPropertyBag: true, checkUxml: true);
        Assert.False(hasPropEsc);
        Assert.False(hasUxmlEsc);

        // Unicode-escaped attribute identifier [U\u0078mlElement] IS detected by AST verification
        // because Roslyn decodes \u0078 into Token.ValueText == "UxmlElement".
        var escapedAttrCode = "[U\\u0078mlElement] public partial class MyElem {}\n";
        var escapedAttrTree = CSharpSyntaxTree.ParseText(escapedAttrCode);
        var (hasPropReal, hasUxmlReal) = FinalizerGuard.ScanParsedTreesForGeneratorAttributes(
            new[] { escapedAttrTree }, checkPropertyBag: true, checkUxml: true);
        Assert.False(hasPropReal);
        Assert.True(hasUxmlReal);

        // Using alias referencing GeneratePropertyBagAttribute IS detected by AST verification.
        var aliasCode = "using GPB = Unity.Properties.GeneratePropertyBagAttribute;\n[GPB] public class Bagged {}\n";
        var aliasTree = CSharpSyntaxTree.ParseText(aliasCode);
        var (hasPropAlias, hasUxmlAlias) = FinalizerGuard.ScanParsedTreesForGeneratorAttributes(
            new[] { aliasTree }, checkPropertyBag: true, checkUxml: true);
        Assert.True(hasPropAlias);
        Assert.False(hasUxmlAlias);

        // Same-assembly custom attribute subclass deriving from UxmlElementAttribute is detected via BaseTypeSyntax.
        var derivedCode = "public class MyAttr : UnityEngine.UIElements.UxmlElementAttribute {}\n[MyAttr] public partial class MyEl {}\n";
        var derivedTree = CSharpSyntaxTree.ParseText(derivedCode);
        var (hasPropDerived, hasUxmlDerived) = FinalizerGuard.ScanParsedTreesForGeneratorAttributes(
            new[] { derivedTree }, checkPropertyBag: true, checkUxml: true);
        Assert.False(hasPropDerived);
        Assert.True(hasUxmlDerived);

        // UTF-16 and UTF-32 BE BOMs conservatively enable all hints (including finalizer guard).
        var utf16 = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("public class F { ~F() {} }")).ToArray();
        Assert.Equal(SourceScanHints.All, FinalizerGuard.ScanSourceBytes(utf16));
        var utf32Be = new byte[] { 0x00, 0x00, 0xFE, 0xFF, 0x00, 0x00, 0x00, (byte)'/' };
        Assert.Equal(SourceScanHints.All, FinalizerGuard.ScanSourceBytes(utf32Be));
    }

    [Fact]
    public void FinalizerGuardChunkedScanHandlesLargeFilesBeyondBufferBoundary()
    {
        var parseOptions = CSharpParseOptions.Default;
        var padding = "// " + new string('x', 5000) + "\n";

        var noTildeText = SourceText.From(padding + "public class LargeNoFinalizer { public int X => 1; }\n", Encoding.UTF8);
        var noTildeTree = FinalizerGuard.Parse(noTildeText, parseOptions, "LargeNoFinalizer.cs", mayContainTilde: null);
        Assert.DoesNotContain("catch(global::System.Exception)", noTildeTree.ToString());

        var withTildeText = SourceText.From(padding + "public class LargeWithFinalizer { ~LargeWithFinalizer() { throw new System.Exception(); } }\n", Encoding.UTF8);
        var withTildeTree = FinalizerGuard.Parse(withTildeText, parseOptions, "LargeWithFinalizer.cs", mayContainTilde: null);
        Assert.Contains("try{", withTildeTree.ToString());
        Assert.Contains("catch(global::System.Exception){}", withTildeTree.ToString());
    }

    [Fact]
    public void StagedDiagnosticsPreserveParseBeforeDeclarationBeforeMethodBodyOrder()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var cacheDir = Path.Combine(root, "cache");
            var parseErrFile = Path.Combine(root, "ParseErr.cs");
            var declErrFile = Path.Combine(root, "DeclErr.cs");
            var bodyErrFile = Path.Combine(root, "BodyErr.cs");

            // File with both a parse error and a declaration/body error: only parse error is reported.
            File.WriteAllText(parseErrFile, "public class Broken { public UnknownType X; public void M() { int a = \"str\"; }");
            // File with both a declaration error (missing base/field type) and a method-body error:
            // declaration error stops before method-body diagnostics.
            File.WriteAllText(declErrFile, "public class DeclBroken { public MissingType Field; public void M() { int a = \"str\"; } }");
            // File with only a method-body error: method-body diagnostic is reported.
            File.WriteAllText(bodyErrFile, "public class BodyBroken { public void M() { int a = \"str\"; } }");

            var req = new CompileRequest
            {
                CacheDir = cacheDir,
                LanguageVersion = "latest",
                BclReferences = BclRefs(),
                Assemblies =
                {
                    new AssemblySpec { Name = "ParseFail", Sources = { parseErrFile }, NoEngineReferences = true },
                    new AssemblySpec { Name = "DeclFail", Sources = { declErrFile }, NoEngineReferences = true },
                    new AssemblySpec { Name = "BodyFail", Sources = { bodyErrFile }, NoEngineReferences = true },
                },
            };

            var response = new CompilerService().Compile(req);
            Assert.Equal(3, response.Failed);

            // ParseFail reports CS1513 (syntax), not CS0246 (declaration) or CS0029 (method body).
            Assert.Contains(response.Assemblies[0].Errors, e => e.Id == "CS1513");
            Assert.DoesNotContain(response.Assemblies[0].Errors, e => e.Id == "CS0029");

            // DeclFail reports CS0246 (declaration), not CS0029 (method body).
            Assert.Contains(response.Assemblies[1].Errors, e => e.Id == "CS0246");
            Assert.DoesNotContain(response.Assemblies[1].Errors, e => e.Id == "CS0029");

            // BodyFail reports CS0029 (method body).
            Assert.Contains(response.Assemblies[2].Errors, e => e.Id == "CS0029");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void MetadataReferenceCacheInvalidatesWhenPluginDllChangesOnDisk()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var cacheDir = Path.Combine(root, "cache");
            var pluginPath = Path.Combine(root, "DynamicPlugin.dll");
            var pluginSrcV1 = Path.Combine(root, "PluginV1.cs");
            var pluginSrcV2 = Path.Combine(root, "PluginV2.cs");
            var consumerSrc = Path.Combine(root, "Consumer.cs");

            File.WriteAllText(pluginSrcV1, "public static class DynPlugin { public static int GetV1() => 11; }");
            File.WriteAllText(pluginSrcV2, "public static class DynPlugin { public static int GetV2() => 42; }");

            // Build v1 plugin DLL using Roslyn directly.
            static void EmitPlugin(string srcPath, string outDll)
            {
                var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(srcPath));
                var refs = BclRefs().Select(p => MetadataReference.CreateFromFile(p));
                var comp = CSharpCompilation.Create("DynamicPlugin", new[] { tree }, refs,
                    new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
                var emit = comp.Emit(outDll);
                Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
            }

            EmitPlugin(pluginSrcV1, pluginPath);
            File.WriteAllText(consumerSrc, "public static class Consumer { public static int Run() => DynPlugin.GetV1(); }");

            var compiler = new CompilerService();
            var req = new CompileRequest
            {
                CacheDir = cacheDir,
                LanguageVersion = "latest",
                BclReferences = BclRefs(),
                Assemblies =
                {
                    new AssemblySpec
                    {
                        Name = "ConsumerAsm",
                        Sources = { consumerSrc },
                        Plugins = { pluginPath },
                        NoEngineReferences = true,
                    },
                },
            };

            var r1 = compiler.Compile(req);
            Assert.Equal(0, r1.Failed);
            Assert.Equal(1, r1.Compiled);
            Assert.Equal(11, InvokeStaticInt(r1.Assemblies[0].Dll!, "Consumer", "Run", pluginPath));

            // Prime _fileReferences cache through CurrentCompilation on the same CompilerService.
            var (cur1, refs1) = compiler.CurrentCompilation(req.Assemblies[0], req);
            Assert.NotNull(cur1);
            Assert.True(compiler.GetRetentionStats().FileReferences > 0, "CurrentCompilation must populate _fileReferences.");

            // Immediately overwrite the plugin DLL on disk preserving both identical byte length
            // and identical mtime within the 2-second racy window, then call CurrentCompilation
            // BEFORE Compile (so _fileReferences is NOT cleared and FileRef's AddOrUpdate update
            // callback is exercised directly!).
            var originalLength = new FileInfo(pluginPath).Length;
            var originalWriteUtc = File.GetLastWriteTimeUtc(pluginPath);
            EmitPlugin(pluginSrcV2, pluginPath);
            Assert.Equal(originalLength, new FileInfo(pluginPath).Length);
            File.SetLastWriteTimeUtc(pluginPath, originalWriteUtc);
            File.WriteAllText(consumerSrc, "public static class Consumer { public static int Run() => DynPlugin.GetV2(); }");

            var (_, refs2) = compiler.CurrentCompilation(req.Assemblies[0], req);
            var pluginRef1 = refs1.OfType<PortableExecutableReference>().Single(r => r.FilePath == pluginPath);
            var pluginRef2 = refs2.OfType<PortableExecutableReference>().Single(r => r.FilePath == pluginPath);
            Assert.NotSame(pluginRef1, pluginRef2);

            // Compile against the updated DLL and verify the new V2 method compiles and executes.
            var r2 = compiler.Compile(req);
            Assert.Equal(0, r2.Failed);
            Assert.Equal(1, r2.Compiled);
            Assert.Equal(42, InvokeStaticInt(r2.Assemblies[0].Dll!, "Consumer", "Run", pluginPath));

            var (cur2, _) = compiler.CurrentCompilation(req.Assemblies[0], req);
            Assert.NotNull(cur2);
            Assert.Empty(cur2!.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ParallelDagHandlesDiamondDependenciesErrorPropagationWarmCacheAndMissingSource()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var cacheDir = Path.Combine(root, "cache");
            string WriteSrc(string name, string code)
            {
                var p = Path.Combine(root, name + ".cs");
                File.WriteAllText(p, code);
                return p;
            }

            var rootSrc = WriteSrc("Root", "public static class Root { public static int Base() => 10; }");
            var leftSrc = WriteSrc("Left", "public static class Left { public static int Val() => Root.Base() + 3; }");
            var rightSrc = WriteSrc("Right", "public static class Right { public static int Val() => Root.Base() + 7; }");
            var joinSrc = WriteSrc("Join", "public static class Join { public static int Val() => Left.Val() + Right.Val(); }");
            var leafSrc = WriteSrc("Leaf", "public static class Leaf { public static int Val() => Join.Val() * 2; }");
            var badRootSrc = WriteSrc("BadRoot", "public static class BadRoot { public static int Val() => UndefinedSymbol; }");
            var badChildSrc = WriteSrc("BadChild", "public static class BadChild { public static int Val() => BadRoot.Val(); }");

            CompileRequest MakeReq(bool includeMissing = false)
            {
                var req = new CompileRequest
                {
                    CacheDir = cacheDir,
                    LanguageVersion = "latest",
                    BclReferences = BclRefs(),
                    Assemblies =
                    {
                        // Deliberately pass in reverse/scrambled order so DAG scheduling must sort dependencies.
                        new AssemblySpec { Name = "Leaf", Sources = { leafSrc }, References = { "Join" }, NoEngineReferences = true },
                        new AssemblySpec { Name = "Join", Sources = { joinSrc }, References = { "Left", "Right" }, NoEngineReferences = true },
                        new AssemblySpec { Name = "BadChild", Sources = { badChildSrc }, References = { "BadRoot" }, NoEngineReferences = true },
                        new AssemblySpec { Name = "Right", Sources = { rightSrc }, References = { "Root" }, NoEngineReferences = true },
                        new AssemblySpec { Name = "Left", Sources = { leftSrc }, References = { "Root" }, NoEngineReferences = true },
                        new AssemblySpec { Name = "Root", Sources = { rootSrc }, NoEngineReferences = true },
                        new AssemblySpec { Name = "BadRoot", Sources = { badRootSrc }, NoEngineReferences = true },
                    },
                };
                if (includeMissing)
                {
                    req.Assemblies.Add(new AssemblySpec
                    {
                        Name = "MissingFileAsm",
                        Sources = { Path.Combine(root, "DoesNotExist.cs") },
                        NoEngineReferences = true,
                    });
                }
                return req;
            }

            // Cold run: 5 valid diamond assemblies compile, BadRoot fails, BadChild is skipped with UNBOUND0001.
            var service = new CompilerService();
            var cold = service.Compile(MakeReq());
            Assert.Equal(5, cold.Compiled);
            Assert.Equal(1, cold.Failed);

            var byName = cold.Assemblies.ToDictionary(a => a.Name);
            Assert.Equal("compiled", byName["Leaf"].Status);
            Assert.Equal("failed", byName["BadRoot"].Status);
            Assert.Equal("skipped", byName["BadChild"].Status);
            Assert.Contains(byName["BadChild"].Errors, e => e.Id == "UNBOUND0001" && e.Message.Contains("BadRoot"));

            Assert.Equal(60, InvokeStaticInt(
                byName["Leaf"].Dll!, "Leaf", "Val",
                byName["Root"].Dll!, byName["Left"].Dll!, byName["Right"].Dll!, byName["Join"].Dll!));

            // Transient Roslyn state must be released cleanly after Compile returns.
            var stats = service.GetRetentionStats();
            Assert.Equal(0, stats.Compilations);
            Assert.Equal(0, stats.SyntaxTrees);
            Assert.Equal(0, stats.Interfaces);
            Assert.Equal(0, stats.FileReferences);

            // Warm run in a fresh CompilerService (exercises parallel pre-stat + ReadWarnings [] fast path)
            // plus a missing-source assembly to verify pre-warm isolates per-assembly errors cleanly.
            var warm = new CompilerService().Compile(MakeReq(includeMissing: true));
            var warmByName = warm.Assemblies.ToDictionary(a => a.Name);
            Assert.Equal(5, warm.Cached);
            Assert.Equal(0, warm.Compiled);
            Assert.Equal(2, warm.Failed); // BadRoot + MissingFileAsm
            Assert.Equal("cached", warmByName["Leaf"].Status);
            Assert.Equal("skipped", warmByName["BadChild"].Status);
            Assert.Equal("failed", warmByName["MissingFileAsm"].Status);
            Assert.Contains(warmByName["MissingFileAsm"].Errors, e => e.Id == "UNBOUND0002");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LazyIlPostProcessingAndSharedPrefixCacheKeysPreserveExactOutputs()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var cacheDir = Path.Combine(root, "cache");
            var willReadMarker = Path.Combine(root, "ilpp_processed.txt");

            // Post-processor that ONLY processes "TargetMatch" (without touching InMemoryAssembly
            // in WillProcess for other assemblies) and appends a distinct byte marker to its PE
            // via round-tripping the same valid PE bytes so we verify PostProcessed & caching.
            var procSrc = Path.Combine(root, "Unity.LazyTest.CodeGen.cs");
            File.WriteAllText(procSrc, $$"""
                using System.IO;
                using Unity.CompilationPipeline.Common.ILPostProcessing;

                public sealed class SelectivePostProcessor : ILPostProcessor
                {
                    public override ILPostProcessor GetInstance() => this;
                    public override bool WillProcess(ICompiledAssembly compiledAssembly) =>
                        compiledAssembly.Name == "TargetMatch";
                    public override ILPostProcessResult Process(ICompiledAssembly compiledAssembly)
                    {
                        var pe = compiledAssembly.InMemoryAssembly.PeData;
                        var pdb = compiledAssembly.InMemoryAssembly.PdbData;
                        File.AppendAllText(@"{{willReadMarker.Replace("\"", "\"\"")}}", $"{compiledAssembly.Name}:{pe.Length}\n");
                        return new ILPostProcessResult(new InMemoryAssembly(pe, pdb));
                    }
                }
                """);

            var matchSrc = Path.Combine(root, "TargetMatch.cs");
            var skipSrc = Path.Combine(root, "TargetUntouched.cs");
            File.WriteAllText(matchSrc, "public static class MatchType { public static int V() => 7; }");
            File.WriteAllText(skipSrc, "public static class UntouchedType { public static int V() => 9; }");

            CompileRequest MakeReq() => new()
            {
                CacheDir = cacheDir,
                LanguageVersion = "latest",
                BclReferences = BclRefs(),
                EngineReferences = { typeof(ILPostProcessor).Assembly.Location },
                RuntimeEngineReferences = { typeof(ILPostProcessor).Assembly.Location },
                Assemblies =
                {
                    new AssemblySpec { Name = "Unity.LazyTest.CodeGen", Sources = { procSrc } },
                    new AssemblySpec { Name = "TargetMatch", Sources = { matchSrc } },
                    new AssemblySpec { Name = "TargetUntouched", Sources = { skipSrc } },
                },
            };

            var s1 = new CompilerService();
            var r1 = s1.Compile(MakeReq());
            Assert.Equal(3, r1.Compiled);
            Assert.Equal(0, r1.Failed);
            Assert.True(s1.LastIlppUnloadCollected);

            var r1Map = r1.Assemblies.ToDictionary(a => a.Name);
            Assert.True(r1Map["TargetMatch"].PostProcessed);
            Assert.EndsWith(".pp.dll", r1Map["TargetMatch"].Dll!);
            Assert.False(r1Map["TargetUntouched"].PostProcessed);
            Assert.Equal(7, InvokeStaticInt(r1Map["TargetMatch"].Dll!, "MatchType", "V"));
            Assert.Equal(9, InvokeStaticInt(r1Map["TargetUntouched"].Dll!, "UntouchedType", "V"));
            Assert.Single(File.ReadAllLines(willReadMarker));

            // Second compile in a fresh CompilerService must hit both Roslyn and ILPP caches
            // without re-invoking SelectivePostProcessor.Process.
            var s2 = new CompilerService();
            var r2 = s2.Compile(MakeReq());
            Assert.Equal(0, r2.Compiled);
            Assert.Equal(3, r2.Cached);
            Assert.Equal(0, r2.Failed);
            var r2Map = r2.Assemblies.ToDictionary(a => a.Name);
            Assert.True(r2Map["TargetMatch"].PostProcessed);
            Assert.Equal(r1Map["TargetMatch"].Dll, r2Map["TargetMatch"].Dll);
            Assert.Single(File.ReadAllLines(willReadMarker));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DerivedUxmlAttributeInReferencedPluginIsDetectedByMetadataScan()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var pluginDll = Path.Combine(root, "CustomAttrPlugin.dll");
            var code = """
                using System;
                namespace UnityEngine.UIElements
                {
                    public class UxmlElementAttribute : Attribute {}
                }
                namespace CustomLib
                {
                    public class MyCustomUxmlAttr : UnityEngine.UIElements.UxmlElementAttribute {}
                }
                """;
            var tree = CSharpSyntaxTree.ParseText(code);
            var refs = BclRefs().Select(p => MetadataReference.CreateFromFile(p));
            var comp = CSharpCompilation.Create("CustomAttrPlugin", new[] { tree }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var emit = comp.Emit(pluginDll);
            Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));

            var hints = DefineSensitivityCache.ScanMetadataHintsFromFile(pluginDll);
            Assert.True(hints.DefinesDerivedUxmlAttribute);
            Assert.False(hints.DefinesDerivedPropertyBagAttribute);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
