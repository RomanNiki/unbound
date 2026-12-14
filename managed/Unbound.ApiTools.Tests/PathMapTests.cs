using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Unbound.Compiler;
using Xunit;

namespace Unbound.ApiTools.Tests;

/// <summary>Compiler <see cref="CompileRequest.PathMap"/> rewrites emitted PDB document paths and
/// <c>[CallerFilePath]</c> values from the project root into the runtime <c>ProjectView</c>
/// directory so <see cref="StackTrace"/> file paths share a prefix with
/// <c>Application.dataPath</c>, without matching sibling directory names.</summary>
public class PathMapTests
{
    const string ProbeSource = @"
using System.Diagnostics;
using System.Runtime.CompilerServices;

public static class PathMapProbe
{
    public static string StackFile() => new StackTrace(true).GetFrame(0)?.GetFileName() ?? """";
    public static string CallerFile() => Helper();
    static string Helper([CallerFilePath] string path = """") => path;
}
";

    const string SiblingSource = @"
using System.Diagnostics;
using System.Runtime.CompilerServices;

public static class SiblingProbe
{
    public static string StackFile() => new StackTrace(true).GetFrame(0)?.GetFileName() ?? """";
    public static string CallerFile() => Helper();
    static string Helper([CallerFilePath] string path = """") => path;
}
";

    static CompileRequest MakeRequest(string cacheDir, string[] sources, params PathMapEntry[] pathMap)
    {
        var request = new CompileRequest { CacheDir = cacheDir, LanguageVersion = "9.0" };
        request.BclReferences.AddRange(((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator));
        var spec = new AssemblySpec { Name = "PathMapGame" };
        spec.Sources.AddRange(sources);
        request.Assemblies.Add(spec);
        request.PathMap.AddRange(pathMap);
        return request;
    }

    static (string StackFile, string CallerFile) InvokeProbe(AssemblyResult built, string typeName)
    {
        var alc = new AssemblyLoadContext(name: null, isCollectible: true);
        try
        {
            using var pe = File.OpenRead(built.Dll!);
            var pdbPath = Path.ChangeExtension(built.Dll!, ".pdb");
            using var pdb = File.OpenRead(pdbPath);
            var asm = alc.LoadFromStream(pe, pdb);
            var type = asm.GetType(typeName)!;
            var stack = (string)type.GetMethod("StackFile")!.Invoke(null, null)!;
            var caller = (string)type.GetMethod("CallerFile")!.Invoke(null, null)!;
            return (stack, caller);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void PathMapRewritesPdbAndCallerFilePathWithoutMatchingSiblingDirectories()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            var assetsDir = Path.Combine(root, "Assets");
            var probeFile = Path.Combine(assetsDir, "Scripts", "Probe.cs");
            var siblingDir = Path.Combine(root, "AssetsExtra");
            var siblingFile = Path.Combine(siblingDir, "Sibling.cs");
            var viewAssetsDir = Path.Combine(root, "Library", "Unbound", "ProjectView", "Assets");
            Directory.CreateDirectory(Path.GetDirectoryName(probeFile)!);
            Directory.CreateDirectory(siblingDir);
            File.WriteAllText(probeFile, ProbeSource);
            File.WriteAllText(siblingFile, SiblingSource);

            var cacheDir = Path.Combine(root, "cache");
            var service = new CompilerService();

            // Control: without PathMap, PDB and [CallerFilePath] point at the real project root.
            var unmapped = Assert.Single(service.Compile(MakeRequest(cacheDir, new[] { probeFile, siblingFile })).Assemblies);
            Assert.Equal("compiled", unmapped.Status);
            var (unmappedStack, unmappedCaller) = InvokeProbe(unmapped, "PathMapProbe");
            Assert.Equal(probeFile, unmappedStack);
            Assert.Equal(probeFile, unmappedCaller);

            // With PathMap, files under Assets/ map into ProjectView/Assets/ so relative path from
            // Application.dataPath stays inside Assets/ with no "../" traversal.
            var mappedReq = MakeRequest(
                cacheDir,
                new[] { probeFile, siblingFile },
                new PathMapEntry { From = assetsDir, To = viewAssetsDir });
            var mapped = Assert.Single(service.Compile(mappedReq).Assemblies);
            Assert.Equal("compiled", mapped.Status);
            var expectedMapped = Path.Combine(viewAssetsDir, "Scripts", "Probe.cs");
            var (mappedStack, mappedCaller) = InvokeProbe(mapped, "PathMapProbe");
            Assert.Equal(expectedMapped, mappedStack);
            Assert.Equal(expectedMapped, mappedCaller);
            var rel = Path.GetRelativePath(viewAssetsDir, mappedStack).Replace('\\', '/');
            Assert.Equal("Scripts/Probe.cs", rel);

            // Boundary control: sibling directory AssetsExtra/ must NOT be rewritten by Assets/.
            var (siblingStack, siblingCaller) = InvokeProbe(mapped, "SiblingProbe");
            Assert.Equal(siblingFile, siblingStack);
            Assert.Equal(siblingFile, siblingCaller);

            // Cache hit with identical PathMap.
            var cached = Assert.Single(new CompilerService().Compile(mappedReq).Assemblies);
            Assert.Equal("cached", cached.Status);

            // Cache miss when PathMap changes.
            var altViewAssetsDir = Path.Combine(root, "OtherView", "Assets");
            var remapped = Assert.Single(service.Compile(MakeRequest(
                cacheDir,
                new[] { probeFile, siblingFile },
                new PathMapEntry { From = assetsDir, To = altViewAssetsDir })).Assemblies);
            Assert.Equal("compiled", remapped.Status);
            var (remappedStack, _) = InvokeProbe(remapped, "PathMapProbe");
            Assert.Equal(Path.Combine(altViewAssetsDir, "Scripts", "Probe.cs"), remappedStack);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
