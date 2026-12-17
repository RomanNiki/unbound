using System;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using Unbound.Compiler;
using Xunit;

namespace Unbound.ApiTools.Tests;

public class InternalTypeAmbiguityTests
{
    static CompileRequest CreateRequest(string root, string engineAsmName, string engineSource, string externalSource, string consumerSource)
    {
        File.WriteAllText(Path.Combine(root, "Engine.cs"), engineSource);
        File.WriteAllText(Path.Combine(root, "External.cs"), externalSource);
        File.WriteAllText(Path.Combine(root, "Consumer.cs"), consumerSource);

        var request = new CompileRequest
        {
            CacheDir = Path.Combine(root, "cache"),
            LanguageVersion = "latest",
        };
        request.BclReferences.AddRange(((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator));
        request.Assemblies.Add(new AssemblySpec { Name = engineAsmName, Sources = { Path.Combine(root, "Engine.cs") } });
        request.Assemblies.Add(new AssemblySpec { Name = "ExternalLib", Sources = { Path.Combine(root, "External.cs") } });
        request.Assemblies.Add(new AssemblySpec
        {
            Name = "ConsumerPkg",
            Sources = { Path.Combine(root, "Consumer.cs") },
            References = { engineAsmName, "ExternalLib" },
        });
        return request;
    }

    [Fact]
    public void InternalEngineTypeCollisionResolvesToUniquePublicType()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            const string engine = @"
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(""ConsumerPkg"")]
namespace UnityEditor
{
    internal class RecordInfo { }
    internal class Wrapper<T> { }
}";
            const string external = @"
namespace External.Model
{
    public class RecordInfo { public string Tag => ""external""; }
    public class Wrapper<T> { public T Value; }
}";
            const string consumer = @"
using UnityEditor;
using External.Model;
public static class UseRecords
{
    public static string Read(RecordInfo info) => info.Tag;
    public static int Unwrap(Wrapper<int> box) => box.Value;
}";
            var results = new CompilerService().Compile(CreateRequest(root, "UnityEditor", engine, external, consumer)).Assemblies;
            var pkg = results.Single(a => a.Name == "ConsumerPkg");
            Assert.True(pkg.Status == "compiled", string.Join("\n", pkg.Errors.Select(e => $"{e.Id}: {e.Message}")));

            var alc = new AssemblyLoadContext("internal-ambiguity", isCollectible: true);
            try
            {
                alc.LoadFromAssemblyPath(results.Single(a => a.Name == "UnityEditor").Dll!);
                var extAsm = alc.LoadFromAssemblyPath(results.Single(a => a.Name == "ExternalLib").Dll!);
                var pkgAsm = alc.LoadFromAssemblyPath(pkg.Dll!);
                var useType = pkgAsm.GetType("UseRecords")!;
                var record = Activator.CreateInstance(extAsm.GetType("External.Model.RecordInfo")!)!;
                Assert.Equal("external", useType.GetMethod("Read")!.Invoke(null, new[] { record }));
                var boxType = extAsm.GetType("External.Model.Wrapper`1")!.MakeGenericType(typeof(int));
                var box = Activator.CreateInstance(boxType)!;
                boxType.GetField("Value")!.SetValue(box, 42);
                Assert.Equal(42, useType.GetMethod("Unwrap")!.Invoke(null, new[] { box }));
            }
            finally { alc.Unload(); }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void PublicEngineTypeCollisionStillFailsWithCs0104()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            const string engine = @"
namespace UnityEditor
{
    public class SharedInfo { }
}";
            const string external = @"
namespace External.Model
{
    public class SharedInfo { }
}";
            const string consumer = @"
using UnityEditor;
using External.Model;
public static class UseShared
{
    public static void Take(SharedInfo info) { }
}";
            var results = new CompilerService().Compile(CreateRequest(root, "UnityEditor", engine, external, consumer)).Assemblies;
            var pkg = results.Single(a => a.Name == "ConsumerPkg");
            Assert.Equal("failed", pkg.Status);
            Assert.Contains(pkg.Errors, e => e.Id == "CS0104");
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void NonEngineInternalTypeCollisionStillFailsWithCs0104()
    {
        var root = TestAssemblies.TempDir();
        try
        {
            const string nonEngine = @"
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(""ConsumerPkg"")]
namespace Other.Space
{
    internal class HiddenInfo { }
}";
            const string external = @"
namespace External.Model
{
    public class HiddenInfo { }
}";
            const string consumer = @"
using Other.Space;
using External.Model;
public static class UseHidden
{
    public static void Take(HiddenInfo info) { }
}";
            var results = new CompilerService().Compile(CreateRequest(root, "OtherLib", nonEngine, external, consumer)).Assemblies;
            var pkg = results.Single(a => a.Name == "ConsumerPkg");
            Assert.Equal("failed", pkg.Status);
            Assert.Contains(pkg.Errors, e => e.Id == "CS0104");
        }
        finally { Directory.Delete(root, true); }
    }
}
