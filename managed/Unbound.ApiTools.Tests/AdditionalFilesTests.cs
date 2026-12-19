using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Unbound.Compiler;
using Xunit;

namespace Unbound.ApiTools.Tests;

/// <summary>A project's <c>*.&lt;Analyzer&gt;.additionalfile</c> assets reach the assembly's source
/// generators as additional files, and an edit of one compiles the assembly again.</summary>
public class AdditionalFilesTests
{
    const string GeneratorSource = @"
using System.Linq;
using Microsoft.CodeAnalysis;

[Generator]
public sealed class ReproGen : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var lines = context.AdditionalTextsProvider
            .Where(t => t.Path.EndsWith("".ReproGen.additionalfile""))
            .Select((t, ct) => t.GetText(ct)?.ToString() ?? """")
            .Collect();
        context.RegisterSourceOutput(lines, (spc, texts) =>
        {
            var all = string.Join(""|"", texts.SelectMany(t => t.Split('\n')).Select(l => l.Trim()).Where(l => l.Length > 0));
            spc.AddSource(""Keys.g.cs"", ""public static class Keys { public const string All = \"""" + all + ""\""; }"");
        });
    }
}";

    static List<string> BclRefs() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .ToList();

    static string BuildGenerator(string dir)
    {
        var references = BclRefs()
            .Append(typeof(Compilation).Assembly.Location)
            .Append(typeof(CSharpCompilation).Assembly.Location)
            .Distinct()
            .Select(p => MetadataReference.CreateFromFile(p));
        var compilation = CSharpCompilation.Create("ReproGen",
            new[] { CSharpSyntaxTree.ParseText(GeneratorSource) },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var path = Path.Combine(dir, "ReproGen.dll");
        var result = compilation.Emit(path);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return path;
    }

    static string Keys(string dll)
    {
        var alc = new AssemblyLoadContext("AdditionalFilesVerify", isCollectible: true);
        try
        {
            using var fs = File.OpenRead(dll);
            var type = alc.LoadFromStream(fs).GetType("Probe", throwOnError: true)!;
            return (string)type.GetMethod("Val")!.Invoke(null, null)!;
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void AdditionalFilesReachGeneratorsAndInvalidateCompiles()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var generator = BuildGenerator(root);
            var source = Path.Combine(root, "Probe.cs");
            File.WriteAllText(source, "public static class Probe { public static string Val() => Keys.All; }");
            var data = Path.Combine(root, "Assets", "Gen");
            Directory.CreateDirectory(data);
            var first = Path.Combine(data, "First.ReproGen.additionalfile");
            var second = Path.Combine(data, "Second.ReproGen.additionalfile");
            File.WriteAllText(first, "Alpha\nBeta\n");
            // A byte order mark is read as csc reads it: not part of the text.
            File.WriteAllBytes(second, new byte[] { 0xEF, 0xBB, 0xBF }.Concat("Gamma\n"u8.ToArray()).ToArray());

            CompileRequest Request() => new()
            {
                CacheDir = Path.Combine(root, "cache"),
                LanguageVersion = "latest",
                BclReferences = BclRefs(),
                ProjectPath = root,
                Assemblies =
                {
                    new AssemblySpec
                    {
                        Name = "Probe",
                        Sources = { source },
                        Analyzers = { generator },
                        AdditionalFiles = { first, second },
                        NoEngineReferences = true,
                    },
                },
            };

            var service = new CompilerService();
            var cold = service.Compile(Request()).Assemblies.Single();
            Assert.True(cold.Status == "compiled", string.Join("\n", cold.Errors));
            Assert.Equal("Alpha|Beta|Gamma", Keys(cold.Dll!));

            // Unchanged: a fresh service takes the cached assembly.
            var cached = new CompilerService().Compile(Request()).Assemblies.Single();
            Assert.Equal("cached", cached.Status);

            // An edit of an additional file compiles again, through the warm driver too.
            File.WriteAllText(first, "Delta\n");
            File.SetLastWriteTimeUtc(first, DateTime.UtcNow.AddSeconds(5));
            var edited = service.Compile(Request()).Assemblies.Single();
            Assert.True(edited.Status == "compiled", string.Join("\n", edited.Errors));
            Assert.Equal("Delta|Gamma", Keys(edited.Dll!));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
