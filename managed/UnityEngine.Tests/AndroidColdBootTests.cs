using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text;
using Unbound;
using Unbound.Runtime;
using UnityEngine;
using Xunit;

internal sealed class ColdBootAmbiguousScript { }

namespace UnityEngine.Tests
{
    internal sealed class ColdBootAmbiguousScript : MonoBehaviour { }
    internal sealed class CustomRuntimeInitAttribute : RuntimeInitializeOnLoadMethodAttribute
    {
        public CustomRuntimeInitAttribute(RuntimeInitializeLoadType loadType) : base(loadType) { }
    }

    internal static class ColdBootInitProbe
    {
        public static readonly List<string> Calls = new();

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        static void OnSubsystem() => Calls.Add("SubsystemRegistration");

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
        static void OnAfterAssemblies() => Calls.Add("AfterAssembliesLoaded");

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSplashScreen)]
        static void OnBeforeSplash() => Calls.Add("BeforeSplashScreen");

        [CustomRuntimeInit(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void OnBeforeSceneCustomSubclass() => Calls.Add("BeforeSceneLoad:Subclass");

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void OnAfterScene() => Calls.Add("AfterSceneLoad");

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSplashScreen)]
        static void IgnoredParameterized(int x) => Calls.Add($"Bad:{x}");

        static void NotAttributed() => Calls.Add("NotAttributed");
    }

    internal sealed class ColdBootLazyMonoBehaviour : MonoBehaviour { }

    internal sealed class ColdBootLazyOuter
    {
        internal sealed class ColdBootLazyMonoBehaviour : MonoBehaviour { }
    }

    [Collection("Serial")]
    public class AndroidColdBootTests
    {
        static List<Assembly> GetDomainAssembliesList() =>
            (List<Assembly>)typeof(GameDomain)
                .GetField("s_Assemblies", BindingFlags.Static | BindingFlags.NonPublic)!
                .GetValue(null)!;

        [Fact]
        public void RuntimeInitializers_PrebakedManifest_ExecutesExactLoadTypesAndFallsBackOnAssemblyChange()
        {
            var assemblies = GetDomainAssembliesList();
            var savedAssemblies = new List<Assembly>(assemblies);
            var probeAsm = typeof(ColdBootInitProbe).Assembly;
            try
            {
                assemblies.Clear();
                assemblies.Add(probeAsm);
                RuntimeInitializers.ClearDomainCaches();
                ColdBootInitProbe.Calls.Clear();

                string asmName = probeAsm.GetName().Name!;
                string typeName = typeof(ColdBootInitProbe).FullName!;
                RuntimeInitializers.SeedFromPrebakedManifest(new[]
                {
                    (asmName, typeName, "OnSubsystem"),
                    (asmName, typeName, "OnAfterAssemblies"),
                    (asmName, typeName, "OnBeforeSplash"),
                    (asmName, typeName, "OnBeforeSceneCustomSubclass"),
                    (asmName, typeName, "OnAfterScene"),
                    // Controls: parameterized, unattributed, and nonexistent entries must be skipped safely.
                    (asmName, typeName, "IgnoredParameterized"),
                    (asmName, typeName, "NotAttributed"),
                    (asmName, typeName, "DoesNotExist"),
                    ("NonExistentAssembly", "Foo.Bar", "Baz"),
                });

                RuntimeInitializers.Run(RuntimeInitializeLoadType.SubsystemRegistration);
                RuntimeInitializers.Run(RuntimeInitializeLoadType.AfterAssembliesLoaded);
                RuntimeInitializers.Run(RuntimeInitializeLoadType.BeforeSplashScreen);
                RuntimeInitializers.Run(RuntimeInitializeLoadType.BeforeSceneLoad);
                RuntimeInitializers.Run(RuntimeInitializeLoadType.AfterSceneLoad);

                Assert.Equal(
                    new[]
                    {
                        "SubsystemRegistration",
                        "AfterAssembliesLoaded",
                        "BeforeSplashScreen",
                        "BeforeSceneLoad:Subclass",
                        "AfterSceneLoad",
                    },
                    ColdBootInitProbe.Calls);

                // Control: when a new assembly is added at runtime (changing GameDomain.Assemblies().Count),
                // RuntimeInitializers invalidates the seeded cache and falls back to full dynamic scanning.
                ColdBootInitProbe.Calls.Clear();
                assemblies.Add(typeof(object).Assembly);
                RuntimeInitializers.Run(RuntimeInitializeLoadType.BeforeSceneLoad);
                Assert.Contains("BeforeSceneLoad:Subclass", ColdBootInitProbe.Calls);
            }
            finally
            {
                assemblies.Clear();
                assemblies.AddRange(savedAssemblies);
                RuntimeInitializers.ClearDomainCaches();
                ColdBootInitProbe.Calls.Clear();
            }
        }

        [Fact]
        public void GameDomain_LazySourceAndPrebakedPluginScripts_ResolveWithoutEagerGetTypes()
        {
            var probeAsm = typeof(ColdBootLazyMonoBehaviour).Assembly;
            var registerLazy = typeof(GameDomain).GetMethod(
                "RegisterLazyScripts",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            const string srcGuid = "11112222333344445555666677778888";
            const string pluginGuid = "9999aaaabbbbccccddddeeeeffff0000";

            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            var scriptsByGuid = (Dictionary<string, Type>)typeof(GameDomain).GetField("s_ScriptsByGuid", flags)!.GetValue(null)!;
            var guidByScript = (Dictionary<Type, string>)typeof(GameDomain).GetField("s_GuidByScript", flags)!.GetValue(null)!;
            var pluginScripts = (Dictionary<(string, long), Type>)typeof(GameDomain).GetField("s_PluginScripts", flags)!.GetValue(null)!;
            var pendingSrcByGuid = typeof(GameDomain).GetField("s_PendingSourceScriptsByGuid", flags)!.GetValue(null)!;
            var pendingSrcAsms = typeof(GameDomain).GetField("s_PendingSourceAssemblies", flags)!.GetValue(null)!;
            var pendingPlugByGuid = typeof(GameDomain).GetField("s_PendingPluginByGuid", flags)!.GetValue(null)!;
            var pendingPlugByAsm = typeof(GameDomain).GetField("s_PendingPluginByAssembly", flags)!.GetValue(null)!;
            var prebakedPlugTypes = typeof(GameDomain).GetField("s_PrebakedPluginTypes", flags)!.GetValue(null)!;

            var savedSrc = new Dictionary<string, Type>(scriptsByGuid, StringComparer.OrdinalIgnoreCase);
            var savedGuid = new Dictionary<Type, string>(guidByScript);
            var savedPlug = new Dictionary<(string, long), Type>(pluginScripts);

            try
            {
                // 1. Lazy source script resolution (O(1) Assembly.GetType path).
                var srcInfo = new GameAssembly { Name = probeAsm.GetName().Name };
                srcInfo.Scripts.Add((
                    nameof(ColdBootLazyMonoBehaviour),
                    srcGuid,
                    typeof(ColdBootLazyMonoBehaviour).Namespace,
                    nameof(ColdBootLazyMonoBehaviour)));
                registerLazy.Invoke(null, new object[] { probeAsm, srcInfo });

                Assert.False(scriptsByGuid.ContainsKey(srcGuid));
                var resolvedSrc = GameDomain.ResolveScript(srcGuid, 11500000);
                Assert.Equal(typeof(ColdBootLazyMonoBehaviour), resolvedSrc);
                Assert.Equal(srcGuid, GameDomain.GuidOfScript(typeof(ColdBootLazyMonoBehaviour)));

                // 2. Lazy pre-baked plugin script resolution with non-nested precedence over nested.
                long topFileId = GameDomain.PluginScriptFileId(typeof(ColdBootLazyMonoBehaviour));
                long nestedFileId = GameDomain.PluginScriptFileId(typeof(ColdBootLazyOuter.ColdBootLazyMonoBehaviour));
                var pluginInfo = new GameAssembly
                {
                    Name = probeAsm.GetName().Name,
                    PluginGuid = pluginGuid,
                    HasPrebakedPluginScripts = true,
                    PrebakedPluginScripts = new List<(long, string, bool, bool, bool)>
                    {
                        (topFileId, typeof(ColdBootLazyMonoBehaviour).FullName!, true, true, false),
                        // Nested colliding on topFileId must NOT overwrite the top-level class.
                        (topFileId, typeof(ColdBootLazyOuter.ColdBootLazyMonoBehaviour).FullName!, true, true, true),
                        (nestedFileId, typeof(ColdBootLazyOuter.ColdBootLazyMonoBehaviour).FullName!, true, true, true),
                    },
                };
                registerLazy.Invoke(null, new object[] { probeAsm, pluginInfo });

                Assert.False(pluginScripts.ContainsKey((pluginGuid, topFileId)));
                Assert.Equal(typeof(ColdBootLazyMonoBehaviour), GameDomain.ResolveScript(pluginGuid, topFileId));
                Assert.Equal(typeof(ColdBootLazyOuter.ColdBootLazyMonoBehaviour), GameDomain.ResolveScript(pluginGuid, nestedFileId));
            }
            finally
            {
                scriptsByGuid.Clear();
                foreach (var kv in savedSrc) scriptsByGuid[kv.Key] = kv.Value;
                guidByScript.Clear();
                foreach (var kv in savedGuid) guidByScript[kv.Key] = kv.Value;
                pluginScripts.Clear();
                foreach (var kv in savedPlug) pluginScripts[kv.Key] = kv.Value;
                pendingSrcByGuid.GetType().GetMethod("Clear")!.Invoke(pendingSrcByGuid, null);
                pendingSrcAsms.GetType().GetMethod("Clear")!.Invoke(pendingSrcAsms, null);
                pendingPlugByGuid.GetType().GetMethod("Clear")!.Invoke(pendingPlugByGuid, null);
                pendingPlugByAsm.GetType().GetMethod("Clear")!.Invoke(pendingPlugByAsm, null);
                prebakedPlugTypes.GetType().GetMethod("Clear")!.Invoke(prebakedPlugTypes, null);
            }
        }

        [Fact]
        public void Md4_StackallocAndLongInputs_MatchRfc1320Vectors()
        {
            static string Hex(byte[] b) => Convert.ToHexString(b).ToLowerInvariant();
            Assert.Equal("31d6cfe0d16ae931b73c59d7e0c089c0", Hex(Md4.Hash(Array.Empty<byte>())));
            Assert.Equal("bde52cb31de33e46245e05fbdbd6fb24", Hex(Md4.Hash(Encoding.ASCII.GetBytes("a"))));
            Assert.Equal("a448017aaf21d8525fc10ae87aa6729d", Hex(Md4.Hash(Encoding.ASCII.GetBytes("abc"))));
            Assert.Equal("d9130a8164549fe818874806e1c7014b", Hex(Md4.Hash(Encoding.ASCII.GetBytes("message digest"))));

            // >512 byte input exercises the rented fallback path deterministically.
            var longInput = new byte[700];
            for (int i = 0; i < longInput.Length; i++) longInput[i] = (byte)(i & 0xff);
            var h1 = Md4.Hash(longInput);
            var h2 = Md4.Hash(longInput);
            Assert.Equal(h1, h2);
            Assert.Equal(16, h1.Length);
        }

        static byte[] BuildSyntheticFacadeDll(string facadeAssemblyName, Type forwardedType)
        {
            var md = new MetadataBuilder();
            md.AddModule(
                0,
                md.GetOrAddString(facadeAssemblyName + ".dll"),
                md.GetOrAddGuid(Guid.NewGuid()),
                default,
                default);
            md.AddAssembly(
                md.GetOrAddString(facadeAssemblyName),
                new Version(0, 0, 0, 0),
                default,
                default,
                0,
                AssemblyHashAlgorithm.Sha1);

            var targetAsmName = forwardedType.Assembly.GetName();
            var targetAsmRef = md.AddAssemblyReference(
                md.GetOrAddString(targetAsmName.Name!),
                targetAsmName.Version ?? new Version(0, 0, 0, 0),
                default,
                default,
                0,
                default);

            md.AddExportedType(
                TypeAttributes.Public | (TypeAttributes)0x00200000, // TypeForwarder
                md.GetOrAddString(forwardedType.Namespace ?? ""),
                md.GetOrAddString(forwardedType.Name),
                targetAsmRef,
                0);

            var peBuilder = new ManagedPEBuilder(
                PEHeaderBuilder.CreateLibraryHeader(),
                new MetadataRootBuilder(md),
                new BlobBuilder());
            var peBlob = new BlobBuilder();
            peBuilder.Serialize(peBlob);
            return peBlob.ToArray();
        }

        [Fact]
        public void FacadeLoadContext_ApkLoader_LoadsDeclaredFacadeAndDoesNotDuplicateBclFromDisk()
        {
            const string facadeName = "UnityEngine.TestApkFacadeModule";
            byte[] facadeBytes = BuildSyntheticFacadeDll(facadeName, typeof(Rigidbody));

            // Create a directory with a copy of System.Runtime.dll to simulate the dangerous
            // fallback case where facadeDir erroneously points at managed/.
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-facade-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string bclSource = typeof(Uri).Assembly.Location;
                string bclName = typeof(Uri).Assembly.GetName().Name!;
                File.Copy(bclSource, Path.Combine(tempDir, bclName + ".dll"));

                int apkReads = 0;
                var ctx = new GameDomain.FacadeLoadContext(
                    tempDir,
                    new[] { facadeName },
                    name =>
                    {
                        apkReads++;
                        return string.Equals(name, facadeName, StringComparison.OrdinalIgnoreCase)
                            ? facadeBytes
                            : null;
                    });

                Assert.True(ctx.Handles(facadeName));
                Assert.False(ctx.Handles(bclName));

                // Loading the declared facade reads from the APK byte loader into FacadeLoadContext.
                var loadedFacade = ctx.LoadFromAssemblyName(new AssemblyName(facadeName));
                Assert.Equal(facadeName, loadedFacade.GetName().Name);
                Assert.Same(ctx, AssemblyLoadContext.GetLoadContext(loadedFacade));
                Assert.Equal(1, apkReads);

                // Resolving a BCL assembly present in tempDir MUST delegate to AssemblyLoadContext.Default
                // rather than loading a duplicate copy into FacadeLoadContext.
                var resolvedBcl = ctx.LoadFromAssemblyName(new AssemblyName(bclName));
                Assert.Same(typeof(Uri).Assembly, resolvedBcl);
                Assert.Same(AssemblyLoadContext.Default, AssemblyLoadContext.GetLoadContext(resolvedBcl));
            }
            finally
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void MonoTypeNames_ApkFacadeLoader_MapsForwardedEngineTypeWithoutDiskFacades()
        {
            const string facadeName = "UnityEngine.TestApkPhysicsModule";
            byte[] facadeBytes = BuildSyntheticFacadeDll(facadeName, typeof(Rigidbody));

            var prevDir = MonoTypeNames.FacadeDir;
            try
            {
                MonoTypeNames.FacadeDir = null;
                MonoTypeNames.Reset();
                MonoTypeNames.ConfigureAndroidFacadeLoader(
                    new[] { facadeName },
                    name => string.Equals(name, facadeName, StringComparison.OrdinalIgnoreCase)
                        ? facadeBytes
                        : null);

                string aqn = MonoTypeNames.get_AssemblyQualifiedName(typeof(Rigidbody));
                Assert.Contains(facadeName, aqn);
            }
            finally
            {
                MonoTypeNames.FacadeDir = prevDir;
                MonoTypeNames.Reset();
            }
        }

        [Fact]
        public void GameDomain_LazySourceScript_NullNamespacePrefersNamespacedMonoBehaviourOverGlobalNonScript()
        {
            var probeAsm = typeof(ColdBootAmbiguousScript).Assembly;
            var registerLazy = typeof(GameDomain).GetMethod(
                "RegisterLazyScripts",
                BindingFlags.Static | BindingFlags.NonPublic)!;
            const string guid = "aaaa1111bbbb2222cccc3333dddd4444";

            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            var scriptsByGuid = (Dictionary<string, Type>)typeof(GameDomain).GetField("s_ScriptsByGuid", flags)!.GetValue(null)!;
            var guidByScript = (Dictionary<Type, string>)typeof(GameDomain).GetField("s_GuidByScript", flags)!.GetValue(null)!;
            var pendingSrcByGuid = typeof(GameDomain).GetField("s_PendingSourceScriptsByGuid", flags)!.GetValue(null)!;
            var pendingSrcAsms = typeof(GameDomain).GetField("s_PendingSourceAssemblies", flags)!.GetValue(null)!;

            var savedSrc = new Dictionary<string, Type>(scriptsByGuid, StringComparer.OrdinalIgnoreCase);
            var savedGuid = new Dictionary<Type, string>(guidByScript);

            try
            {
                var srcInfo = new GameAssembly { Name = probeAsm.GetName().Name };
                // Namespace == null ("unknown"): must NOT resolve to global non-MonoBehaviour
                // ::ColdBootAmbiguousScript when UnityEngine.Tests.ColdBootAmbiguousScript exists.
                srcInfo.Scripts.Add((nameof(ColdBootAmbiguousScript), guid, null, nameof(ColdBootAmbiguousScript)));
                registerLazy.Invoke(null, new object[] { probeAsm, srcInfo });

                var resolved = GameDomain.ResolveScript(guid, 11500000);
                Assert.Equal(typeof(ColdBootAmbiguousScript), resolved);
            }
            finally
            {
                scriptsByGuid.Clear();
                foreach (var kv in savedSrc) scriptsByGuid[kv.Key] = kv.Value;
                guidByScript.Clear();
                foreach (var kv in savedGuid) guidByScript[kv.Key] = kv.Value;
                pendingSrcByGuid.GetType().GetMethod("Clear")!.Invoke(pendingSrcByGuid, null);
                pendingSrcAsms.GetType().GetMethod("Clear")!.Invoke(pendingSrcAsms, null);
            }
        }
    }
}
