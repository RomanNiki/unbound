using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Unbound.Runtime;
using Unbound.Tests;
using UnityEditor;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace PluginScriptSerializationFixture
{
    // Namespace + name produces a negative 32-bit MD4 fileID (-1832956291).
    public sealed class PluginSettingsAlpha : ScriptableObject
    {
        public bool enableFeature;
        public int count = 7;
    }

    // Namespace + name produces a positive 32-bit MD4 fileID (1070890562).
    public sealed class PluginSettingsBeta : ScriptableObject
    {
        public string label = "beta";
    }

    public sealed class PluginComponentGamma : MonoBehaviour
    {
        public float speed = 3.5f;
    }

    public sealed class PluginScriptHolder : ScriptableObject
    {
        public MonoScript scriptRef;
        public MonoScript builtinRef;
    }
}

namespace UnityEngine.Tests
{
    using PluginScriptSerializationFixture;

    [Collection("Serial")]
    public class PluginScriptSerializationTests
    {
        const string PluginDllGuid = "1234567890abcdef1234567890abcdef";
        const string SourceScriptGuid = "fedcba0987654321fedcba0987654321";

        [Fact]
        public void YamlWriterEmitsPluginScriptMd4FileIdInsteadOf11500000()
        {
            long alphaId = GameDomain.PluginScriptFileId(typeof(PluginSettingsAlpha));
            long betaId = GameDomain.PluginScriptFileId(typeof(PluginSettingsBeta));
            long gammaId = GameDomain.PluginScriptFileId(typeof(PluginComponentGamma));
            Assert.True(alphaId < 0);
            Assert.True(betaId > 0);
            Assert.NotEqual(MonoScript.ScriptFileId, alphaId);
            Assert.NotEqual(MonoScript.ScriptFileId, betaId);
            Assert.NotEqual(MonoScript.ScriptFileId, gammaId);
            Assert.True(alphaId != betaId && betaId != gammaId);

            using var reg = GameDomain.RegisterPluginScriptsForTests(
                PluginDllGuid,
                typeof(PluginSettingsAlpha),
                typeof(PluginSettingsBeta),
                typeof(PluginComponentGamma));

            var dllPlaceholder = DefaultAsset.Create("", HideFlags.None);
            var alphaMs = MonoScript.ForPluginClass(typeof(PluginSettingsAlpha), PluginDllGuid, alphaId);
            var betaMs = MonoScript.ForPluginClass(typeof(PluginSettingsBeta), PluginDllGuid, betaId);
            var gammaMs = MonoScript.ForPluginClass(typeof(PluginComponentGamma), PluginDllGuid, gammaId);
            var sourceMs = new MonoScript(Array.Empty<byte>(), "SourceScript", SourceScriptGuid) { IsPersistentAsset = true };
            var builtinMs = new MonoScript(Array.Empty<byte>(), "BuiltinScript", BuiltinShaders.DefaultGuid) { m_FileId = 13966, IsPersistentAsset = true };
            var alphaObj = ScriptableObject.CreateInstance<PluginSettingsAlpha>();
            var betaObj = ScriptableObject.CreateInstance<PluginSettingsBeta>();
            var holder = ScriptableObject.CreateInstance<PluginScriptHolder>();
            var go = new GameObject("PluginGo");
            PluginSettingsAlpha reloaded = null;
            try
            {
                var dllFile = AssetDatabaseRuntime.Adopt(PluginDllGuid, "Assets/Plugins/Sample.dll", dllPlaceholder, DefaultAsset.FileId);
                dllFile.Objects[alphaId] = alphaMs;
                dllFile.Objects[betaId] = betaMs;
                dllFile.Objects[gammaId] = gammaMs;

                alphaObj.name = "AlphaSettings";
                alphaObj.enableFeature = true;
                alphaObj.count = 42;
                betaObj.name = "BetaSettings";
                betaObj.label = "preserved";
                holder.scriptRef = alphaMs;
                var comp = go.AddComponent<PluginComponentGamma>();
                comp.speed = 9.25f;

                // ScriptableObject YAML must emit the exact plugin MD4 fileID (never 11500000).
                string alphaYaml = UnityYamlWriter.Write(
                    new Object[] { alphaObj },
                    new Dictionary<Object, long>(ReferenceEqualityComparer.Instance) { [alphaObj] = 11400000 });
                Assert.Contains($"m_Script: {{fileID: {alphaId}, guid: {PluginDllGuid}, type: 3}}", alphaYaml);
                Assert.DoesNotContain($"fileID: 11500000, guid: {PluginDllGuid}", alphaYaml);

                string betaYaml = UnityYamlWriter.Write(
                    new Object[] { betaObj },
                    new Dictionary<Object, long>(ReferenceEqualityComparer.Instance) { [betaObj] = 11400000 });
                Assert.Contains($"m_Script: {{fileID: {betaId}, guid: {PluginDllGuid}, type: 3}}", betaYaml);

                // MonoBehaviour component YAML must emit its plugin MD4 fileID.
                var compWriter = new UnityYamlWriter.Writer(
                    new StringBuilder(),
                    new Dictionary<Object, long>(ReferenceEqualityComparer.Instance) { [go] = 100, [comp] = 200 });
                Assert.Equal($"{{fileID: {gammaId}, guid: {PluginDllGuid}, type: 3}}", compWriter.MonoScriptReference(typeof(PluginComponentGamma)));

                // Direct MonoScript references: plugin preserves m_FileId, .cs uses 11500000, builtin uses type 0.
                Assert.Equal($"{{fileID: {alphaId}, guid: {PluginDllGuid}, type: 3}}", compWriter.Reference(alphaMs));
                Assert.Equal($"{{fileID: 11500000, guid: {SourceScriptGuid}, type: 3}}", compWriter.Reference(sourceMs));
                Assert.Equal($"{{fileID: 13966, guid: {BuiltinShaders.DefaultGuid}, type: 0}}", compWriter.Reference(builtinMs));

                // Serialized MonoScript field on a ScriptableObject preserves plugin fileID.
                string holderYaml = UnityYamlWriter.Write(
                    new Object[] { holder },
                    new Dictionary<Object, long>(ReferenceEqualityComparer.Instance) { [holder] = 11400000 });
                Assert.Contains($"scriptRef: {{fileID: {alphaId}, guid: {PluginDllGuid}, type: 3}}", holderYaml);

                // Round-trip: reload the serialized plugin ScriptableObject YAML and verify it resolves cleanly.
                var loaded = ObjectGraphBuilder.Build(UnityYaml.Parse(alphaYaml), "Assets/Resources/AlphaSettings.asset", "alpha-asset-guid", ObjectGraphBuilder.Kind.Asset, null);
                reloaded = Assert.IsType<PluginSettingsAlpha>(loaded.MainObject);
                Assert.True(reloaded.enableFeature);
                Assert.Equal(42, reloaded.count);

                // Negative controls matching Unity 6000.0.71f1: fileID 11500000 or an unknown fileID on a plugin DLL resolves to null.
                Assert.Null(GameDomain.ResolveScript(PluginDllGuid, MonoScript.ScriptFileId));
                Assert.Null(GameDomain.ResolveScript(PluginDllGuid, 99999999));
                Assert.Same(typeof(PluginSettingsAlpha), GameDomain.ResolveScript(PluginDllGuid, alphaId));
                Assert.Same(typeof(PluginSettingsBeta), GameDomain.ResolveScript(PluginDllGuid, betaId));
            }
            finally
            {
                AssetDatabaseRuntime.Invalidate(PluginDllGuid);
                if (reloaded != null) Object.DestroyImmediate(reloaded);
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(holder);
                Object.DestroyImmediate(betaObj);
                Object.DestroyImmediate(alphaObj);
                Object.DestroyImmediate(builtinMs);
                Object.DestroyImmediate(sourceMs);
                Object.DestroyImmediate(gammaMs);
                Object.DestroyImmediate(betaMs);
                Object.DestroyImmediate(alphaMs);
                Object.DestroyImmediate(dllPlaceholder);
            }
        }

        [Fact]
        public void MonoScriptReferenceFallsBackToGameDomainWhenPluginDllNotAdopted()
        {
            long alphaId = GameDomain.PluginScriptFileId(typeof(PluginSettingsAlpha));
            AssetDatabaseRuntime.Invalidate(PluginDllGuid);
            using var reg = GameDomain.RegisterPluginScriptsForTests(PluginDllGuid, typeof(PluginSettingsAlpha));

            // With no loaded plugin DLL asset, MonoScript.FromType returns null, exercising the GameDomain.ScriptOf fallback.
            Assert.Null(EditorHooks.Current.GetMonoScriptFromType(typeof(PluginSettingsAlpha)));
            var alphaObj = ScriptableObject.CreateInstance<PluginSettingsAlpha>();
            try
            {
                var writer = new UnityYamlWriter.Writer(
                    new StringBuilder(),
                    new Dictionary<Object, long>(ReferenceEqualityComparer.Instance) { [alphaObj] = 11400000 });
                Assert.Equal($"{{fileID: {alphaId}, guid: {PluginDllGuid}, type: 3}}", writer.MonoScriptReference(typeof(PluginSettingsAlpha)));

                string yaml = UnityYamlWriter.Write(
                    new Object[] { alphaObj },
                    new Dictionary<Object, long>(ReferenceEqualityComparer.Instance) { [alphaObj] = 11400000 });
                Assert.Contains($"m_Script: {{fileID: {alphaId}, guid: {PluginDllGuid}, type: 3}}", yaml);
                Assert.DoesNotContain($"fileID: 11500000, guid: {PluginDllGuid}", yaml);
            }
            finally
            {
                Object.DestroyImmediate(alphaObj);
            }
        }

        [Fact]
        public void ScriptedArtifactObjectCodecPreservesPluginScriptFileIdAndBuiltinTypeZero()
        {
            Assert.Equal(4, ScriptedArtifactObjectCodec.PayloadVersion);

            long alphaId = GameDomain.PluginScriptFileId(typeof(PluginSettingsAlpha));
            long holderId = GameDomain.PluginScriptFileId(typeof(PluginScriptHolder));
            long gammaId = GameDomain.PluginScriptFileId(typeof(PluginComponentGamma));
            using var reg = GameDomain.RegisterPluginScriptsForTests(
                PluginDllGuid,
                typeof(PluginSettingsAlpha),
                typeof(PluginScriptHolder),
                typeof(PluginComponentGamma));

            var dllPlaceholder = DefaultAsset.Create("", HideFlags.None);
            var alphaMs = MonoScript.ForPluginClass(typeof(PluginSettingsAlpha), PluginDllGuid, alphaId);
            var holderMs = MonoScript.ForPluginClass(typeof(PluginScriptHolder), PluginDllGuid, holderId);
            var gammaMs = MonoScript.ForPluginClass(typeof(PluginComponentGamma), PluginDllGuid, gammaId);
            var builtinMs = new MonoScript(Array.Empty<byte>(), "BuiltinScript", BuiltinShaders.DefaultGuid)
            {
                m_FileId = 13966,
                IsPersistentAsset = true,
            };
            var alphaObj = ScriptableObject.CreateInstance<PluginSettingsAlpha>();
            var holderObj = ScriptableObject.CreateInstance<PluginScriptHolder>();
            var go = new GameObject("CachedGo");
            LoadedFile deserialized = null;
            try
            {
                var dllFile = AssetDatabaseRuntime.Adopt(PluginDllGuid, "Assets/Plugins/Sample.dll", dllPlaceholder, DefaultAsset.FileId);
                dllFile.Objects[alphaId] = alphaMs;
                dllFile.Objects[holderId] = holderMs;
                dllFile.Objects[gammaId] = gammaMs;

                alphaObj.name = "CachedAlpha";
                alphaObj.enableFeature = true;
                alphaObj.count = 73;
                holderObj.name = "CachedHolder";
                holderObj.scriptRef = alphaMs;
                holderObj.builtinRef = builtinMs;
                var comp = go.AddComponent<PluginComponentGamma>();
                comp.speed = 6.5f;

                const string artifactGuid = "99999999999999999999999999999999";
                var sourceFile = new LoadedFile
                {
                    Guid = artifactGuid,
                    Path = "Assets/Generated/Cached.custom",
                    MainObject = alphaObj,
                };
                sourceFile.Objects[11400000] = alphaObj;
                sourceFile.Objects[11400001] = holderObj;
                sourceFile.Objects[100000] = go;
                sourceFile.Objects[400000] = go.transform;
                sourceFile.Objects[11400002] = comp;

                bool ok = ScriptedArtifactObjectCodec.TrySerialize(
                    sourceFile,
                    "Assets/Generated/Cached.custom",
                    artifactGuid,
                    out byte[] payload,
                    out HashSet<string> externalGuids,
                    out string skipReason);
                Assert.True(ok, skipReason);
                Assert.NotNull(payload);
                Assert.Contains(PluginDllGuid, externalGuids);
                Assert.DoesNotContain(BuiltinShaders.DefaultGuid, externalGuids);

                string payloadText = Encoding.UTF8.GetString(payload);
                Assert.Contains($"m_Script: {{fileID: {gammaId}, guid: {PluginDllGuid}, type: 3}}", payloadText);
                Assert.Contains($"scriptRef: {{fileID: {alphaId}, guid: {PluginDllGuid}, type: 3}}", payloadText);
                Assert.Contains($"builtinRef: {{fileID: 13966, guid: {BuiltinShaders.DefaultGuid}, type: 0}}", payloadText);
                Assert.DoesNotContain($"fileID: 11500000, guid: {PluginDllGuid}", payloadText);

                bool restored = ScriptedArtifactObjectCodec.TryDeserialize(
                    payload,
                    "Assets/Generated/Cached.custom",
                    artifactGuid,
                    out deserialized,
                    out string err);
                Assert.True(restored, err);
                var restoredAlpha = Assert.IsType<PluginSettingsAlpha>(deserialized.MainObject);
                Assert.True(restoredAlpha.enableFeature);
                Assert.Equal(73, restoredAlpha.count);
                var restoredHolder = Assert.IsType<PluginScriptHolder>(deserialized.Objects[11400001]);
                Assert.Same(alphaMs, restoredHolder.scriptRef);
                var restoredGo = Assert.IsType<GameObject>(deserialized.Objects[100000]);
                var restoredComp = restoredGo.GetComponent<PluginComponentGamma>();
                Assert.NotNull(restoredComp);
                Assert.Equal(6.5f, restoredComp.speed);
            }
            finally
            {
                if (deserialized != null)
                {
                    foreach (var obj in deserialized.Objects.Values)
                        if (obj != null && !(obj is Transform)) Object.DestroyImmediate(obj);
                }
                AssetDatabaseRuntime.Invalidate(PluginDllGuid);
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(holderObj);
                Object.DestroyImmediate(alphaObj);
                Object.DestroyImmediate(builtinMs);
                Object.DestroyImmediate(gammaMs);
                Object.DestroyImmediate(holderMs);
                Object.DestroyImmediate(alphaMs);
                Object.DestroyImmediate(dllPlaceholder);
            }
        }

        [Fact]
        public void AssetFilesSerializeYamlPreservesPluginScriptFileIdWhenSavingDirtyAsset()
        {
            long alphaId = GameDomain.PluginScriptFileId(typeof(PluginSettingsAlpha));
            using var reg = GameDomain.RegisterPluginScriptsForTests(PluginDllGuid, typeof(PluginSettingsAlpha));

            var dllPlaceholder = DefaultAsset.Create("", HideFlags.None);
            var alphaMs = MonoScript.ForPluginClass(typeof(PluginSettingsAlpha), PluginDllGuid, alphaId);
            string dir = Path.Combine(Path.GetTempPath(), "unbound-plugin-save-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string assetFile = Path.Combine(dir, "AlphaSettings.asset");
            PluginSettingsAlpha instance = null;
            PluginSettingsAlpha reloadedInstance = null;
            try
            {
                var dllFile = AssetDatabaseRuntime.Adopt(PluginDllGuid, "Assets/Plugins/Sample.dll", dllPlaceholder, DefaultAsset.FileId);
                dllFile.Objects[alphaId] = alphaMs;

                string initialYaml =
                    "%YAML 1.1\n" +
                    "%TAG !u! tag:unity3d.com,2011:\n" +
                    "--- !u!114 &11400000\n" +
                    "MonoBehaviour:\n" +
                    "  m_ObjectHideFlags: 0\n" +
                    "  m_CorrespondingSourceObject: {fileID: 0}\n" +
                    "  m_PrefabInstance: {fileID: 0}\n" +
                    "  m_PrefabAsset: {fileID: 0}\n" +
                    "  m_GameObject: {fileID: 0}\n" +
                    "  m_Enabled: 1\n" +
                    "  m_EditorHideFlags: 0\n" +
                    $"  m_Script: {{fileID: {alphaId}, guid: {PluginDllGuid}, type: 3}}\n" +
                    "  m_Name: AlphaSettings\n" +
                    "  m_EditorClassIdentifier: \n" +
                    "  enableFeature: 1\n" +
                    "  count: 7\n";
                File.WriteAllText(assetFile, initialYaml);

                var loaded = ObjectGraphBuilder.Build(UnityYaml.Parse(initialYaml), "Assets/Resources/AlphaSettings.asset", "saved-alpha-guid", ObjectGraphBuilder.Kind.Asset, null);
                instance = Assert.IsType<PluginSettingsAlpha>(loaded.MainObject);
                Assert.True(instance.enableFeature);
                instance.count = 99;

                string savedYaml = AssetFiles.SerializeYaml(assetFile, "Assets/Resources/AlphaSettings.asset", loaded, new List<Object> { instance });
                Assert.NotNull(savedYaml);
                Assert.Contains($"m_Script: {{fileID: {alphaId}, guid: {PluginDllGuid}, type: 3}}", savedYaml);
                Assert.DoesNotContain($"fileID: 11500000, guid: {PluginDllGuid}", savedYaml);
                Assert.Contains("enableFeature: 1", savedYaml);
                Assert.Contains("count: 99", savedYaml);

                // Reloading the saved text must resolve cleanly to PluginSettingsAlpha.
                var reloaded = ObjectGraphBuilder.Build(UnityYaml.Parse(savedYaml), "Assets/Resources/AlphaSettings.asset", "saved-alpha-guid-2", ObjectGraphBuilder.Kind.Asset, null);
                reloadedInstance = Assert.IsType<PluginSettingsAlpha>(reloaded.MainObject);
                Assert.True(reloadedInstance.enableFeature);
                Assert.Equal(99, reloadedInstance.count);
            }
            finally
            {
                AssetDatabaseRuntime.Invalidate(PluginDllGuid);
                if (reloadedInstance != null) Object.DestroyImmediate(reloadedInstance);
                if (instance != null) Object.DestroyImmediate(instance);
                Object.DestroyImmediate(alphaMs);
                Object.DestroyImmediate(dllPlaceholder);
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
        }

        [Fact]
        public void FindAssetsResolvesPluginScriptableObjectByMd4FileIdAndRejects11500000()
        {
            long alphaId = GameDomain.PluginScriptFileId(typeof(PluginSettingsAlpha));
            long betaId = GameDomain.PluginScriptFileId(typeof(PluginSettingsBeta));
            using var reg = GameDomain.RegisterPluginScriptsForTests(
                PluginDllGuid,
                typeof(PluginSettingsAlpha),
                typeof(PluginSettingsBeta));

            string projectRoot = Path.Combine(Path.GetTempPath(), "unbound-plugin-find-test-" + Guid.NewGuid().ToString("N"));
            string assetsDir = Path.Combine(projectRoot, "Assets", "Resources");
            Directory.CreateDirectory(assetsDir);

            const string alphaAssetGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            const string betaAssetGuid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            const string brokenAssetGuid = "cccccccccccccccccccccccccccccccc";
            const string edgeAssetGuid = "dddddddddddddddddddddddddddddddd";
            const string badIdAssetGuid = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
            const string binaryAssetGuid = "ffffffffffffffffffffffffffffffff";

            string alphaPath = Path.Combine(assetsDir, "Alpha.asset");
            File.WriteAllText(
                alphaPath,
                "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n" +
                $"  m_Script: {{fileID: {alphaId}, guid: \"{PluginDllGuid}\", type: 3}} # quoted flow\n" +
                "  m_Name: Alpha\n");
            File.WriteAllText(
                Path.Combine(assetsDir, "Beta.asset"),
                "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n" +
                "  m_Script: # block comment\n" +
                $"    fileID: {betaId} # positive md4\n" +
                $"    guid: '{PluginDllGuid}' # dll guid\n" +
                "  m_Name: Beta\n");
            File.WriteAllText(
                Path.Combine(assetsDir, "Broken.asset"),
                "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n" +
                $"  m_Script: {{fileID: 11500000, guid: {PluginDllGuid}, type: 3}}\n" +
                "  m_Name: Broken\n");
            // Multi-document YAML with preceding Material, stripped MonoBehaviour, and nested m_Script.
            File.WriteAllText(
                Path.Combine(assetsDir, "Edge.asset"),
                "%YAML 1.1\n" +
                "--- !u!21 &2100000\nMaterial:\n  m_Name: SubMat\n" +
                "--- !u!114 &99 stripped\nMonoBehaviour:\n" +
                $"  m_Script: {{fileID: 11500000, guid: {PluginDllGuid}, type: 3}}\n" +
                "--- !u!114 &11400000\nMonoBehaviour:\n" +
                "  nested:\n" +
                $"    m_Script: {{fileID: {betaId}, guid: {PluginDllGuid}, type: 3}}\n" +
                $"  m_Script: {{fileID: {alphaId},\n    guid: {PluginDllGuid}, type: 3}}\n" +
                "  m_Name: Edge\n");
            // Malformed block fileID must fail rather than default to 11500000.
            File.WriteAllText(
                Path.Combine(assetsDir, "BadId.asset"),
                "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n" +
                "  m_Script:\n" +
                "    fileID: not_a_number\n" +
                $"    guid: {PluginDllGuid}\n" +
                "  m_Name: BadId\n");
            File.WriteAllBytes(Path.Combine(assetsDir, "Binary.asset"), new byte[] { 0x42, 0x49, 0x4E, 0x00, 0x01, 0x02 });

            string prevRoot = ProjectInfo.ProjectPath;
            ProjectInfo.ProjectPath = projectRoot;
            string listing = "[" +
                "{\"guid\":\"00000000000000000000000000000001\",\"path\":\"Assets\",\"kind\":\"folder\"}," +
                "{\"guid\":\"00000000000000000000000000000002\",\"path\":\"Assets/Resources\",\"kind\":\"folder\"}," +
                "{\"guid\":\"" + alphaAssetGuid + "\",\"path\":\"Assets/Resources/Alpha.asset\",\"kind\":\"yaml\"}," +
                "{\"guid\":\"" + betaAssetGuid + "\",\"path\":\"Assets/Resources/Beta.asset\",\"kind\":\"yaml\"}," +
                "{\"guid\":\"" + brokenAssetGuid + "\",\"path\":\"Assets/Resources/Broken.asset\",\"kind\":\"yaml\"}," +
                "{\"guid\":\"" + edgeAssetGuid + "\",\"path\":\"Assets/Resources/Edge.asset\",\"kind\":\"yaml\"}," +
                "{\"guid\":\"" + badIdAssetGuid + "\",\"path\":\"Assets/Resources/BadId.asset\",\"kind\":\"yaml\"}," +
                "{\"guid\":\"" + binaryAssetGuid + "\",\"path\":\"Assets/Resources/Binary.asset\",\"kind\":\"yaml\"}" +
                "]";
            try
            {
                AssetDatabase.Invalidate();
                using var scope = AssetDatabase.ListForTests(listing);
                Assert.Equal(
                    new[] { alphaAssetGuid, edgeAssetGuid },
                    AssetDatabase.FindAssets("t:PluginSettingsAlpha", new[] { "Assets" }).OrderBy(g => g, StringComparer.Ordinal).ToArray());
                Assert.Equal(new[] { betaAssetGuid }, AssetDatabase.FindAssets("t:PluginSettingsBeta", new[] { "Assets" }));
                var allSo = AssetDatabase.FindAssets("t:ScriptableObject", new[] { "Assets" }).OrderBy(g => g, StringComparer.Ordinal).ToArray();
                Assert.Equal(new[] { alphaAssetGuid, betaAssetGuid, edgeAssetGuid }, allSo);

                // Editing Alpha.asset's m_Script and calling Invalidate must evict s_ScriptOfAsset.
                File.WriteAllText(
                    alphaPath,
                    "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n" +
                    $"  m_Script: {{fileID: {betaId}, guid: {PluginDllGuid}, type: 3}}\n" +
                    "  m_Name: Alpha\n");
                AssetDatabase.Invalidate();
                using var scopeAfterEdit = AssetDatabase.ListForTests(listing);
                Assert.Equal(new[] { edgeAssetGuid }, AssetDatabase.FindAssets("t:PluginSettingsAlpha", new[] { "Assets" }));
                Assert.Equal(
                    new[] { alphaAssetGuid, betaAssetGuid },
                    AssetDatabase.FindAssets("t:PluginSettingsBeta", new[] { "Assets" }).OrderBy(g => g, StringComparer.Ordinal).ToArray());
            }
            finally
            {
                ProjectInfo.ProjectPath = prevRoot;
                AssetDatabase.Invalidate();
                if (Directory.Exists(projectRoot)) Directory.Delete(projectRoot, true);
            }
        }
    }
}
