using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection(CollectibleContexts.Name)]
    public sealed class ColdDomainOptimizationTests
    {
        [Fact]
        public void TypeCacheTransitivePruningDomainScanSeedingAndCollectibleReloadWorkTogether()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-o083-domain-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevFilter = GameDomain.ImageFilter;
            try
            {
                GameDomain.ImageFilter = null;
                var suffix = Guid.NewGuid().ToString("N").Substring(0, 8);
                var baseName = "O083Base_" + suffix;
                var midName = "O083Mid_" + suffix;
                var leafName = "O083Leaf_" + suffix;
                var unrelatedName = "O083Unrelated_" + suffix;

                var baseDll = CompileAssembly(tempDir, baseName, @"
using System;
namespace O083Probe
{
    public class ProbeBase { }
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Field)]
    public class ProbeBaseAttribute : Attribute { }
}
", Array.Empty<string>());

                var midDll = CompileAssembly(tempDir, midName, @"
namespace O083Probe
{
    public class ProbeMid : ProbeBase { }
    public class ProbeDerivedAttribute : ProbeBaseAttribute { }
}
", new[] { baseDll });

                var leafDll = CompileAssembly(tempDir, leafName, @"
using UnityEditor;
using UnityEditor.AssetImporters;
namespace O083Probe
{
    [ProbeDerived]
    public class ProbeLeaf : ProbeMid
    {
        [ProbeDerived] public int MarkedField;
        [ProbeDerived] public static void MarkedMethod() { }
    }

    [InitializeOnLoad]
    public static class ProbeInit
    {
        [InitializeOnLoadMethod]
        static void OnLoad() { }
    }

    public abstract class AbstractAllAssetsPostprocessor : AssetPostprocessor
    {
        static void OnPostprocessAllAssets(string[] a, string[] b, string[] c, string[] d, bool reload) { }
    }

    public sealed class ConcretePostprocessor : AssetPostprocessor
    {
        static void OnPostprocessAllAssets(string[] a, string[] b, string[] c, string[] d) { }
    }

    [ScriptedImporter(1, ""o083probe"")]
    public sealed class ProbeImporter : ScriptedImporter
    {
        public override void OnImportAsset(AssetImportContext ctx) { }
    }
}
", new[] { baseDll, midDll });

                var unrelatedDll = CompileAssembly(tempDir, unrelatedName, @"
using UnityEditor;
namespace O083Probe
{
    public sealed class UnrelatedPostprocessor : AssetPostprocessor { }
}
", Array.Empty<string>());

                var assemblies = new List<GameAssembly>
                {
                    new GameAssembly { Name = baseName, Dll = baseDll, Editor = true, Sources = new[] { "Assets/Editor/Base.cs" } },
                    new GameAssembly { Name = midName, Dll = midDll, Editor = true, Sources = new[] { "Assets/Editor/Mid.cs" } },
                    new GameAssembly { Name = leafName, Dll = leafDll, Editor = true, Sources = new[] { "Assets/Editor/Leaf.cs" } },
                    new GameAssembly { Name = unrelatedName, Dll = unrelatedDll, Editor = true, Sources = new[] { "Assets/Editor/Unrelated.cs" } },
                };

                GameDomain.Load(assemblies, facadeDir: null, collectible: true);
                VerifyQueriesAndScanInDomain(baseName, leafName, unrelatedName);

                // Reload collectible domain and verify zero leaked strong roots in TypeCache,
                // AssetPostprocessing, EditorInitialization, or ScriptedImports.
                bool collected = EditStartupDomainReload.Reload();
                Assert.True(collected);
            }
            finally
            {
                GameDomain.ImageFilter = prevFilter;
                GameDomain.Load(new List<GameAssembly>(), facadeDir: null, collectible: false);
                TypeCache.Clear();
                EditorInitialization.ClearDomainCaches();
                AssetPostprocessing.ClearDomainCaches();
                ScriptedImports.ClearDomainCache();
                try { Directory.Delete(tempDir, true); } catch (Exception) { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void VerifyQueriesAndScanInDomain(string baseName, string leafName, string unrelatedName)
        {
            var baseAsm = GameDomain.Assemblies().Single(a => a.GetName().Name == baseName);
            var leafAsm = GameDomain.Assemblies().Single(a => a.GetName().Name == leafName);
            var unrelatedAsm = GameDomain.Assemblies().Single(a => a.GetName().Name == unrelatedName);

            var probeBase = baseAsm.GetType("O083Probe.ProbeBase");
            var probeBaseAttr = baseAsm.GetType("O083Probe.ProbeBaseAttribute");
            var probeMid = GameDomain.Assemblies().Select(a => a.GetType("O083Probe.ProbeMid")).Single(t => t != null);
            var probeLeaf = leafAsm.GetType("O083Probe.ProbeLeaf");
            var unrelatedPost = unrelatedAsm.GetType("O083Probe.UnrelatedPostprocessor");

            // Transitive reference pruning must still find types/methods/fields across A -> B -> C.
            var derived = TypeCache.GetTypesDerivedFrom(probeBase);
            Assert.Contains(probeMid, derived);
            Assert.Contains(probeLeaf, derived);

            var attrTypes = TypeCache.GetTypesWithAttribute(probeBaseAttr);
            Assert.Contains(probeLeaf, attrTypes);

            var attrMethods = TypeCache.GetMethodsWithAttribute(probeBaseAttr);
            Assert.Contains(attrMethods, m => m.DeclaringType == probeLeaf && m.Name == "MarkedMethod");

            var attrFields = TypeCache.GetFieldsWithAttribute(probeBaseAttr);
            Assert.Contains(attrFields, f => f.DeclaringType == probeLeaf && f.Name == "MarkedField");

            // Engine base types must never be pruned across game assemblies.
            var allPostprocessors = TypeCache.GetTypesDerivedFrom<AssetPostprocessor>();
            Assert.Contains(unrelatedPost, allPostprocessors);

            // Unified DomainCallbackScan must seed AssetPostprocessing and collect ScriptedImporters.
            EditorInitialization.ClearDomainCaches();
            AssetPostprocessing.ClearDomainCaches();
            var scan = EditorInitialization.DomainCallbackScan.Collect();
            Assert.Contains(scan.ScriptedImporterTypes, t => t.FullName == "O083Probe.ProbeImporter");
            Assert.Contains(scan.InitializeOnLoadMethods, m => m.DeclaringType?.FullName == "O083Probe.ProbeInit");
            Assert.True(scan.InitializeOnLoadByAssembly.TryGetValue(leafAsm, out var initTypes)
                && initTypes.Any(t => t.FullName == "O083Probe.ProbeInit"));

            var cachedPosts = AssetPostprocessing.CachedPostprocessorTypes();
            Assert.Contains(cachedPosts, t => t.FullName == "O083Probe.ConcretePostprocessor");
            Assert.Contains(cachedPosts, t => t.FullName == "O083Probe.UnrelatedPostprocessor");
            Assert.DoesNotContain(cachedPosts, t => t.FullName == "O083Probe.AbstractAllAssetsPostprocessor");
            // Abstract postprocessor's 5-arg OnPostprocessAllAssets must still register for HasProjectOpenedCallbacks.
            Assert.True(AssetPostprocessing.HasProjectOpenedCallbacks(new ProjectImports.Changes()));
        }

        [Fact]
        public void RunIsolatedEditStartupImportForStartUnloadsCollectibleDomainWithAndWithoutCallbacks()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-o083-iso-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var prevProject = ProjectInfo.ProjectPath;
            var prevUnbound = ProjectInfo.UnboundDirectoryPath;
            var prevFilter = GameDomain.ImageFilter;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, ProjectInfo.UnboundFolder);
                Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
                GameDomain.ImageFilter = null;

                // 1) Without OnPostprocessAllAssets callbacks (early reload branch).
                var noCbName = "O083IsoNoCb_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var noCbDll = CompileAssembly(tempDir, noCbName, "namespace O083Iso { public class Plain { } }", Array.Empty<string>());
                GameDomain.Load(new List<GameAssembly>
                {
                    new GameAssembly { Name = noCbName, Dll = noCbDll, Editor = true, Sources = new[] { "Assets/Editor/Plain.cs" } },
                }, facadeDir: null, collectible: true);
                var weakNoCb = TrackCurrentDomainContext();
                Assert.False(EditorInitialization.RunIsolatedEditStartupImportForStart(new ProjectImports.Changes()));
                Assert.True(WaitForWeakUnload(weakNoCb), "Collectible ALC leaked on RunIsolatedEditStartupImportForStart early-reload path");

                // 2) With OnPostprocessAllAssets callback (AsEditMode + finally reload branch).
                var withCbName = "O083IsoWithCb_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                var withCbDll = CompileAssembly(tempDir, withCbName, @"
using UnityEditor;
namespace O083Iso
{
    public sealed class IsoPostprocessor : AssetPostprocessor
    {
        static void OnPostprocessAllAssets(string[] a, string[] b, string[] c, string[] d, bool reload) { }
    }
}
", Array.Empty<string>());
                GameDomain.Load(new List<GameAssembly>
                {
                    new GameAssembly { Name = withCbName, Dll = withCbDll, Editor = true, Sources = new[] { "Assets/Editor/IsoPost.cs" } },
                }, facadeDir: null, collectible: true);
                var weakWithCb = TrackCurrentDomainContext();
                Assert.False(EditorInitialization.RunIsolatedEditStartupImportForStart(new ProjectImports.Changes()));
                Assert.True(WaitForWeakUnload(weakWithCb), "Collectible ALC leaked on RunIsolatedEditStartupImportForStart callback path");
            }
            finally
            {
                ProjectInfo.ProjectPath = prevProject;
                ProjectInfo.UnboundDirectoryPath = prevUnbound;
                GameDomain.ImageFilter = prevFilter;
                GameDomain.Load(new List<GameAssembly>(), facadeDir: null, collectible: false);
                TypeCache.Clear();
                EditorInitialization.ClearDomainCaches();
                AssetPostprocessing.ClearDomainCaches();
                ScriptedImports.ClearDomainCache();
                ProjectImports.ResetForTests();
                try { Directory.Delete(tempDir, true); } catch (Exception) { }
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static WeakReference TrackCurrentDomainContext()
        {
            var asm = GameDomain.Assemblies()[0];
            return new WeakReference(System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(asm));
        }

        static bool WaitForWeakUnload(WeakReference weak)
        {
            for (int i = 0; i < 12 && weak.IsAlive; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
            return !weak.IsAlive;
        }

        [Fact]
        public void PluginPathExtensionCheckIsCaseInsensitiveAndMatchesExpectedExtensions()
        {
            Assert.True(PluginImporter.IsPluginPath("Assets/Plugins/Foo.DLL"));
            Assert.True(PluginImporter.IsPluginPath("Assets/Plugins/Android/libfoo.so"));
            Assert.True(PluginImporter.IsPluginPath("Assets/Plugins/iOS/Bar.xcframework"));
            Assert.False(PluginImporter.IsPluginPath("Assets/Scripts/Foo.cs"));
            Assert.False(PluginImporter.IsPluginPath("Assets/Textures/NoExt"));
            Assert.False(PluginImporter.IsPluginPath(""));
            Assert.False(PluginImporter.IsPluginPath(null));
        }

        static string CompileAssembly(string dir, string name, string source, string[] extraReferences)
        {
            var refs = new List<MetadataReference>
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(Enumerable).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(UnityEngine.Object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(UnityEditor.AssetPostprocessor).Assembly.Location),
            };
            var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
            foreach (var nameDll in new[] { "System.Runtime.dll", "netstandard.dll" })
            {
                var p = Path.Combine(runtimeDir, nameDll);
                if (File.Exists(p)) refs.Add(MetadataReference.CreateFromFile(p));
            }
            foreach (var r in extraReferences) refs.Add(MetadataReference.CreateFromFile(r));

            var compilation = CSharpCompilation.Create(
                name,
                new[] { CSharpSyntaxTree.ParseText(source) },
                refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var outPath = Path.Combine(dir, name + ".dll");
            var emit = compilation.Emit(outPath);
            Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
            return outPath;
        }
    }
}
