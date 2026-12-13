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
    // Namespace + name chosen to produce a positive 32-bit MD4 fileID.
    public sealed class PluginSettingsAlpha : ScriptableObject
    {
        public bool enableFeature;
        public int count = 7;
    }

    // Namespace + name chosen to produce a negative 32-bit MD4 fileID.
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
                var reloaded = Assert.IsType<PluginSettingsAlpha>(loaded.MainObject);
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
        public void AssetFilesSerializeYamlPreservesPluginScriptFileIdWhenSavingDirtyAsset()
        {
            long alphaId = GameDomain.PluginScriptFileId(typeof(PluginSettingsAlpha));
            using var reg = GameDomain.RegisterPluginScriptsForTests(PluginDllGuid, typeof(PluginSettingsAlpha));

            var dllPlaceholder = DefaultAsset.Create("", HideFlags.None);
            var alphaMs = MonoScript.ForPluginClass(typeof(PluginSettingsAlpha), PluginDllGuid, alphaId);
            string dir = Path.Combine(Path.GetTempPath(), "unbound-plugin-save-test-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            string assetFile = Path.Combine(dir, "AlphaSettings.asset");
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
                var instance = Assert.IsType<PluginSettingsAlpha>(loaded.MainObject);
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
                var reloadedInstance = Assert.IsType<PluginSettingsAlpha>(reloaded.MainObject);
                Assert.True(reloadedInstance.enableFeature);
                Assert.Equal(99, reloadedInstance.count);
            }
            finally
            {
                AssetDatabaseRuntime.Invalidate(PluginDllGuid);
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
            File.WriteAllText(
                Path.Combine(assetsDir, "Alpha.asset"),
                "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n" +
                $"  m_Script: {{fileID: {alphaId}, guid: {PluginDllGuid}, type: 3}}\n" +
                "  m_Name: Alpha\n");
            File.WriteAllText(
                Path.Combine(assetsDir, "Beta.asset"),
                "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n" +
                "  m_Script:\n" +
                $"    fileID: {betaId}\n" +
                $"    guid: {PluginDllGuid}\n" +
                "  m_Name: Beta\n");
            File.WriteAllText(
                Path.Combine(assetsDir, "Broken.asset"),
                "%YAML 1.1\n--- !u!114 &11400000\nMonoBehaviour:\n" +
                $"  m_Script: {{fileID: 11500000, guid: {PluginDllGuid}, type: 3}}\n" +
                "  m_Name: Broken\n");

            string prevRoot = ProjectInfo.ProjectPath;
            ProjectInfo.ProjectPath = projectRoot;
            string listing = "[" +
                "{\"guid\":\"00000000000000000000000000000001\",\"path\":\"Assets\",\"kind\":\"folder\"}," +
                "{\"guid\":\"00000000000000000000000000000002\",\"path\":\"Assets/Resources\",\"kind\":\"folder\"}," +
                "{\"guid\":\"" + alphaAssetGuid + "\",\"path\":\"Assets/Resources/Alpha.asset\",\"kind\":\"yaml\"}," +
                "{\"guid\":\"" + betaAssetGuid + "\",\"path\":\"Assets/Resources/Beta.asset\",\"kind\":\"yaml\"}," +
                "{\"guid\":\"" + brokenAssetGuid + "\",\"path\":\"Assets/Resources/Broken.asset\",\"kind\":\"yaml\"}" +
                "]";
            try
            {
                AssetDatabase.Invalidate();
                using var scope = AssetDatabase.ListForTests(listing);
                Assert.Equal(new[] { alphaAssetGuid }, AssetDatabase.FindAssets("t:PluginSettingsAlpha", new[] { "Assets" }));
                Assert.Equal(new[] { betaAssetGuid }, AssetDatabase.FindAssets("t:PluginSettingsBeta", new[] { "Assets" }));
                var allSo = AssetDatabase.FindAssets("t:ScriptableObject", new[] { "Assets" }).OrderBy(g => g, StringComparer.Ordinal).ToArray();
                Assert.Equal(new[] { alphaAssetGuid, betaAssetGuid }, allSo);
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
