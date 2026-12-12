using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Unbound.Runtime;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace Unbound.Tests
{
    /// <summary>Loads unload their contexts (see <see cref="UnityEngine.Tests.CollectibleContexts"/>).</summary>
    [Collection(UnityEngine.Tests.CollectibleContexts.Name)]
    public class PeImageTests
    {
        /// <summary>An IL-only PE32+ assembly built for one 64-bit CPU (PlatformTarget x64 or ARM64).</summary>
        static byte[] IlOnlyImage(Machine machine)
        {
            var metadata = new MetadataBuilder();
            metadata.AddModule(0, metadata.GetOrAddString("Targeted.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
            metadata.AddAssembly(metadata.GetOrAddString("Targeted" + machine), new Version(1, 0), default, default, default, default);
            metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
                MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
            var image = new BlobBuilder();
            new ManagedPEBuilder(new PEHeaderBuilder(machine: machine, imageCharacteristics: Characteristics.Dll),
                new MetadataRootBuilder(metadata), new BlobBuilder()).Serialize(image);
            return image.ToArray();
        }

        /// <summary>Whether the image loads in a collectible context, which is collected again.</summary>
        static bool Loads(byte[] image)
        {
            bool loaded = false;
            UnityEngine.Tests.CollectibleContexts.Use("PeImageTests",
                context => loaded = context.LoadFromStream(new MemoryStream(image)) != null);
            return loaded;
        }

        [Fact]
        public void AssembliesBuiltForAnother64BitCpuLoad()
        {
            var other = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? Machine.Amd64 : Machine.Arm64;
            var image = IlOnlyImage(other);
            Assert.Throws<FileLoadException>(() => Loads(image));
            Assert.True(Loads(PeImage.MakePortable(image)));
        }

        [Fact]
        public void AssembliesBuiltForThisCpuStayAsTheyAre()
        {
            var own = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? Machine.Arm64 : Machine.Amd64;
            var image = IlOnlyImage(own);
            Assert.Same(image, PeImage.MakePortable(image));
        }

        [Fact]
        public void ReferenceOnlyBclPluginsAreSkippedWhileCustomReferenceAssembliesStillReportErrors()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-refasm-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var prevHandler = Debug.unityLogger.logHandler;
            var errors = new List<string>();
            WeakReference unloaded = null;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                GameDomain.ImageFilter = null;
                Debug.unityLogger.logHandler = new ErrorCapture(prevHandler, errors);

                unloaded = RunReferenceAssemblyProbe(tempDir, errors);
            }
            finally
            {
                unloaded ??= GameDomain.UnloadCurrent();
                if (unloaded != null) UnityEngine.Tests.CollectibleContexts.WaitForCollection(unloaded);
                Debug.unityLogger.logHandler = prevHandler;
                GameDomain.ImageFilter = prevFilter;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference RunReferenceAssemblyProbe(string tempDir, List<string> errors)
        {
            var bclRef1 = Path.Combine(tempDir, "System.IO.Compression.dll");
            var bclRef2 = Path.Combine(tempDir, "System.IO.Compression.FileSystem.dll");
            var customRef = Path.Combine(tempDir, "Unbound.CustomRefOnlyProbe.dll");
            var callerPath = Path.Combine(tempDir, "Unbound.RefCallerProbe.dll");

            CompileToFile("System.IO.Compression",
                "[assembly: System.Runtime.CompilerServices.ReferenceAssembly]", bclRef1);
            CompileToFile("System.IO.Compression.FileSystem",
                "[assembly: System.Runtime.CompilerServices.ReferenceAssembly]", bclRef2);
            CompileToFile("Unbound.CustomRefOnlyProbe",
                "[assembly: System.Runtime.CompilerServices.ReferenceAssembly]", customRef);
            CompileToFile("Unbound.RefCallerProbe",
                "public static class RefCaller { public static string Level() => System.IO.Compression.CompressionLevel.Optimal.ToString(); }",
                callerPath);

            Assert.True(PeImage.IsReferenceAssembly(bclRef1));
            Assert.True(PeImage.IsReferenceAssembly(bclRef2));
            Assert.True(PeImage.IsReferenceAssembly(customRef));
            Assert.False(PeImage.IsReferenceAssembly(callerPath));

            var assemblies = new List<GameAssembly>
            {
                new GameAssembly { Name = "System.IO.Compression", Dll = bclRef1, PluginGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" },
                new GameAssembly { Name = "System.IO.Compression.FileSystem", Dll = bclRef2, PluginGuid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" },
                new GameAssembly { Name = "Unbound.CustomRefOnlyProbe", Dll = customRef, PluginGuid = "cccccccccccccccccccccccccccccccc" },
                new GameAssembly { Name = "Unbound.RefCallerProbe", Dll = callerPath },
            };

            GameDomain.Load(assemblies, facadeDir: null, collectible: true);

            // Runtime-provided BCL reference assemblies are skipped silently and resolve to the runtime's real BCL.
            Assert.DoesNotContain(errors, e => e.Contains("System.IO.Compression"));
            var caller = GameDomain.Find("Unbound.RefCallerProbe");
            Assert.NotNull(caller);
            var level = caller.GetType("RefCaller").GetMethod("Level").Invoke(null, null);
            Assert.Equal("Optimal", level);

            // Negative control: a custom non-BCL reference assembly still fails loudly.
            Assert.Contains(errors, e => e.Contains("could not load assembly Unbound.CustomRefOnlyProbe"));
            return GameDomain.UnloadCurrent();
        }

        static void CompileToFile(string assemblyName, string source, string outputPath)
        {
            var refs = new List<MetadataReference>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in AppDomain.CurrentDomain.GetAssemblies().Append(typeof(System.IO.Compression.CompressionLevel).Assembly))
                if (!a.IsDynamic && !string.IsNullOrEmpty(a.Location) && File.Exists(a.Location) && seen.Add(a.Location))
                    refs.Add(MetadataReference.CreateFromFile(a.Location));
            var comp = CSharpCompilation.Create(
                assemblyName,
                new[] { CSharpSyntaxTree.ParseText(source) },
                refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var emit = comp.Emit(outputPath);
            Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
        }

        sealed class ErrorCapture : ILogHandler
        {
            readonly ILogHandler m_Inner;
            readonly List<string> m_Errors;
            internal ErrorCapture(ILogHandler inner, List<string> errors) { m_Inner = inner; m_Errors = errors; }
            public void LogFormat(LogType logType, Object context, string format, params object[] args)
            {
                if (logType == LogType.Error)
                    m_Errors.Add(args == null || args.Length == 0 ? format : string.Format(format, args));
                m_Inner.LogFormat(logType, context, format, args);
            }
            public void LogException(Exception exception, Object context) => m_Inner.LogException(exception, context);
        }

        [Fact]
        public void ModuleNestedTypesAreHoistedAndExecutableWhileCleanAssembliesStayUntouched()
        {
            const string source = """
                public static class Entry
                {
                    public static int Compute() => HiddenHelper.Inner.Value + Colliding.Marker + CollidingToNest.Bonus;
                }

                internal static class HiddenHelper
                {
                    internal static class Inner
                    {
                        public static int Value => 37;
                    }
                }

                public static class Colliding
                {
                    public static int Marker => 5;
                }

                internal static class CollidingToNest
                {
                    public static int Bonus => 3;
                }
                """;

            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-modnested-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var dllPath = Path.Combine(tempDir, "ModuleNestedProbe.dll");
                CompileToFile("ModuleNestedProbe", source, dllPath);
                var cleanBytes = File.ReadAllBytes(dllPath);

                // Clean assembly control: untouched (reference-identical, zero rewrite).
                Assert.Same(cleanBytes, Unbound.Host.ModuleNestedTypes.Repair(cleanBytes));

                // Mutate with Mono.Cecil to replicate obfuscated plugins: nest HiddenHelper (with its
                // own nested child Inner) and a same-named Colliding type directly under <Module>.
                byte[] nestedInModuleBytes;
                using (var ad = Mono.Cecil.AssemblyDefinition.ReadAssembly(new MemoryStream(cleanBytes)))
                {
                    var mod = ad.MainModule;
                    var moduleType = mod.Types[0];

                    var hidden = mod.Types.Single(t => t.Name == "HiddenHelper");
                    mod.Types.Remove(hidden);
                    hidden.Attributes = (hidden.Attributes & ~Mono.Cecil.TypeAttributes.VisibilityMask)
                        | Mono.Cecil.TypeAttributes.NestedAssembly;
                    moduleType.NestedTypes.Add(hidden);

                    var collidingToNest = mod.Types.Single(t => t.Name == "CollidingToNest");
                    mod.Types.Remove(collidingToNest);
                    collidingToNest.Name = "Colliding";
                    collidingToNest.Attributes = (collidingToNest.Attributes & ~Mono.Cecil.TypeAttributes.VisibilityMask)
                        | Mono.Cecil.TypeAttributes.NestedAssembly;
                    moduleType.NestedTypes.Add(collidingToNest);

                    using var ms = new MemoryStream();
                    ad.Write(ms);
                    nestedInModuleBytes = ms.ToArray();
                }

                // Control without repair: CoreCLR rejects types nested under <Module>.
                Assert.Throws<BadImageFormatException>(() => Loads(nestedInModuleBytes));

                // With repair: CoreCLR loads and executes methods referencing the hoisted types and their children.
                var repaired = Unbound.Host.ModuleNestedTypes.Repair(nestedInModuleBytes);
                Assert.NotSame(nestedInModuleBytes, repaired);
                int computed = 0;
                UnityEngine.Tests.CollectibleContexts.Use("ModuleNestedTypes_repaired", context =>
                {
                    var loaded = context.LoadFromStream(new MemoryStream(repaired));
                    computed = (int)loaded.GetType("Entry").GetMethod("Compute").Invoke(null, null);
                });
                Assert.Equal(45, computed);

                // Repaired image is idempotent (second pass leaves it untouched).
                Assert.Same(repaired, Unbound.Host.ModuleNestedTypes.Repair(repaired));
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void ModuleNestedPublicTypePreservesPublicVisibilityOnHoist()
        {
            const string source = """
                public static class PublicNestedUnderModule
                {
                    public static int Ping() => 7;
                }
                """;
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-modnested-pub-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var dllPath = Path.Combine(tempDir, "ModuleNestedPub.dll");
                CompileToFile("ModuleNestedPub", source, dllPath);
                byte[] mutated;
                using (var ad = Mono.Cecil.AssemblyDefinition.ReadAssembly(dllPath))
                {
                    var mod = ad.MainModule;
                    var t = mod.Types.Single(x => x.Name == "PublicNestedUnderModule");
                    mod.Types.Remove(t);
                    t.Attributes = (t.Attributes & ~Mono.Cecil.TypeAttributes.VisibilityMask)
                        | Mono.Cecil.TypeAttributes.NestedPublic;
                    mod.Types[0].NestedTypes.Add(t);
                    using var ms = new MemoryStream();
                    ad.Write(ms);
                    mutated = ms.ToArray();
                }

                var repaired = Unbound.Host.ModuleNestedTypes.Repair(mutated);
                Assert.NotSame(mutated, repaired);
                int ping = 0;
                bool isPublic = false;
                UnityEngine.Tests.CollectibleContexts.Use("ModuleNestedPub_repaired", context =>
                {
                    var loaded = context.LoadFromStream(new MemoryStream(repaired));
                    var t = loaded.GetType("PublicNestedUnderModule");
                    Assert.NotNull(t);
                    isPublic = t.IsPublic && !t.IsNested;
                    ping = (int)t.GetMethod("Ping").Invoke(null, null);
                });
                Assert.True(isPublic);
                Assert.Equal(7, ping);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void AdaptedAssemblyManifestPersistsAcrossLoadsInvalidatesOnEditAndRecoversFromCorruption()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-adapted-manifest-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            var prevVersion = GameDomain.ImageFilterVersion;
            WeakReference unloaded = null;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                var dllA = Path.Combine(tempDir, "ManifestProbeA.dll");
                var dllB = Path.Combine(tempDir, "ManifestProbeB.dll");
                CompileToFile("ManifestProbeA", "public static class ProbeA { public static int Value() => 11; }", dllA);
                CompileToFile("ManifestProbeB", "public static class ProbeB { public static int Value() => 22; }", dllB);
                // Backdate both DLLs past the 2-second racy-mtime guard so a subsequent warm load
                // hits the persistent manifest directly.
                var aged = DateTime.UtcNow.AddSeconds(-30);
                File.SetLastWriteTimeUtc(dllA, aged);
                File.SetLastWriteTimeUtc(dllB, aged);

                int filterCalls = 0;
                GameDomain.ImageFilterVersion = "manifest-test-v1";
                GameDomain.ImageFilter = (image, pdb) =>
                {
                    System.Threading.Interlocked.Increment(ref filterCalls);
                    return (image, pdb);
                };

                unloaded = RunManifestLoadAndAssert(dllA, dllB, expectedA: 11, expectedB: 22);
                UnityEngine.Tests.CollectibleContexts.WaitForCollection(unloaded);
                unloaded = null;
                Assert.Equal(2, filterCalls);

                var manifestPath = Path.Combine(ProjectInfo.UnboundPath("AdaptedAssemblies"), "manifest-v2.bin");
                Assert.True(File.Exists(manifestPath));

                // Second cold-list load (different List instance, so in-memory s_LastLoadResolved
                // cannot be reused) must hit manifest-v2.bin with 0 filter invocations.
                unloaded = RunManifestLoadAndAssert(dllA, dllB, expectedA: 11, expectedB: 22);
                UnityEngine.Tests.CollectibleContexts.WaitForCollection(unloaded);
                unloaded = null;
                Assert.Equal(2, filterCalls);

                // Editing dllA invalidates its manifest entry and loads the new value.
                CompileToFile("ManifestProbeA", "public static class ProbeA { public static int Value() => 33; }", dllA);
                File.SetLastWriteTimeUtc(dllA, DateTime.UtcNow.AddSeconds(-15));
                unloaded = RunManifestLoadAndAssert(dllA, dllB, expectedA: 33, expectedB: 22);
                UnityEngine.Tests.CollectibleContexts.WaitForCollection(unloaded);
                unloaded = null;
                Assert.Equal(3, filterCalls);

                // Symlinked DLL target edits must invalidate the manifest stamp (not stat the link inode).
                var linkA = Path.Combine(tempDir, "ManifestProbeA.link.dll");
                bool createdLink = false;
                try
                {
                    File.CreateSymbolicLink(linkA, dllA);
                    createdLink = File.Exists(linkA);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
                if (createdLink)
                {
                    int beforeLink = filterCalls;
                    unloaded = RunManifestLoadAndAssert(linkA, dllB, expectedA: 33, expectedB: 22);
                    UnityEngine.Tests.CollectibleContexts.WaitForCollection(unloaded);
                    unloaded = null;
                    int afterFirstLink = filterCalls;
                    // Rebuilding the symlink target must invalidate linkA's manifest entry.
                    CompileToFile("ManifestProbeA", "public static class ProbeA { public static int Value() => 44; }", dllA);
                    File.SetLastWriteTimeUtc(dllA, DateTime.UtcNow.AddSeconds(-10));
                    unloaded = RunManifestLoadAndAssert(linkA, dllB, expectedA: 44, expectedB: 22);
                    UnityEngine.Tests.CollectibleContexts.WaitForCollection(unloaded);
                    unloaded = null;
                    Assert.True(filterCalls > afterFirstLink && afterFirstLink >= beforeLink);
                    // Restore dllA back to 33 for subsequent checks.
                    CompileToFile("ManifestProbeA", "public static class ProbeA { public static int Value() => 33; }", dllA);
                    File.SetLastWriteTimeUtc(dllA, DateTime.UtcNow.AddSeconds(-15));
                }

                // Changing ImageFilterVersion invalidates the manifest header.
                int beforeVersionBump = filterCalls;
                GameDomain.ImageFilterVersion = "manifest-test-v2";
                unloaded = RunManifestLoadAndAssert(dllA, dllB, expectedA: 33, expectedB: 22);
                UnityEngine.Tests.CollectibleContexts.WaitForCollection(unloaded);
                unloaded = null;
                Assert.Equal(beforeVersionBump + 2, filterCalls);

                // Corrupted manifest recovers cleanly without throwing.
                File.WriteAllBytes(manifestPath, new byte[] { (byte)'U', (byte)'A', (byte)'M', (byte)'1', 2, 0, 0 });
                unloaded = RunManifestLoadAndAssert(dllA, dllB, expectedA: 33, expectedB: 22);
                UnityEngine.Tests.CollectibleContexts.WaitForCollection(unloaded);
                unloaded = null;
                // Disk `inputs/<hash>` still catches unchanged images after manifest corruption!
                Assert.Equal(beforeVersionBump + 2, filterCalls);
            }
            finally
            {
                unloaded ??= GameDomain.UnloadCurrent();
                if (unloaded != null) UnityEngine.Tests.CollectibleContexts.WaitForCollection(unloaded);
                GameDomain.ImageFilter = prevFilter;
                GameDomain.ImageFilterVersion = prevVersion;
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference RunManifestLoadAndAssert(string dllA, string dllB, int expectedA, int expectedB)
        {
            var list = new List<GameAssembly>
            {
                new GameAssembly { Name = "ManifestProbeA", Dll = dllA },
                new GameAssembly { Name = "ManifestProbeB", Dll = dllB },
            };
            GameDomain.Load(list, facadeDir: null, collectible: true);
            var a = GameDomain.Find("ManifestProbeA");
            var b = GameDomain.Find("ManifestProbeB");
            Assert.NotNull(a);
            Assert.NotNull(b);
            Assert.Equal(expectedA, a.GetType("ProbeA").GetMethod("Value").Invoke(null, null));
            Assert.Equal(expectedB, b.GetType("ProbeB").GetMethod("Value").Invoke(null, null));
            return GameDomain.UnloadCurrent();
        }
    }
}
