using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("EditorState")]
    public sealed class AssetDatabaseSearchIndexTests
    {
        const string SampleListingJson =
            "[" +
            "{\"guid\":\"00000000000000001000000000000000\",\"path\":\"Assets\",\"kind\":\"folder\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000001\",\"path\":\"Assets/Foo\",\"kind\":\"folder\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000002\",\"path\":\"Assets/Foo_Bar\",\"kind\":\"folder\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000003\",\"path\":\"Assets/Foo-Bar\",\"kind\":\"folder\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000004\",\"path\":\"Assets/Foo.Bar\",\"kind\":\"folder\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000005\",\"path\":\"Assets/Foo2\",\"kind\":\"folder\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000006\",\"path\":\"Assets/Foo/Sub\",\"kind\":\"folder\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000010\",\"path\":\"Assets/Foo_Bar/Trap1.mat\",\"kind\":\"yaml\",\"labels\":[\"hero\"]}," +
            "{\"guid\":\"00000000000000000000000000000011\",\"path\":\"Assets/Foo-Bar/Trap2.mat\",\"kind\":\"yaml\",\"labels\":[\"hero\"]}," +
            "{\"guid\":\"00000000000000000000000000000012\",\"path\":\"Assets/Foo.Bar/Trap3.mat\",\"kind\":\"yaml\",\"labels\":[\"hero\"]}," +
            "{\"guid\":\"00000000000000000000000000000013\",\"path\":\"Assets/Foo2/Trap4.mat\",\"kind\":\"yaml\",\"labels\":[\"hero\"]}," +
            "{\"guid\":\"00000000000000000000000000000020\",\"path\":\"Assets/FOO/Sub/First.mat\",\"kind\":\"yaml\",\"labels\":[\"Hero\",\"Ui\"]}," +
            "{\"guid\":\"00000000000000000000000000000021\",\"path\":\"Assets/foo/Second.prefab\",\"kind\":\"prefab\",\"labels\":[\"ui\"]}," +
            "{\"guid\":\"00000000000000000000000000000022\",\"path\":\"Assets/Foo/Third.png\",\"kind\":\"texture\",\"labels\":[]}," +
            "{\"guid\":\"00000000000000000000000000000023\",\"path\":\"Assets/Foo/Sub/Fourth.mat\",\"kind\":\"yaml\",\"labels\":[\"hero\"]}" +
            "]";

        [Fact]
        public void FolderPrefixBinarySearchExcludesLookalikeSiblingFoldersAndPreservesOrder()
        {
            using var _ = AssetDatabase.ListForTests(SampleListingJson);

            var inFoo = AssetDatabase.FindAssets("", new[] { "Assets/Foo" });
            Assert.Equal(
                new[]
                {
                    "00000000000000000000000000000006",
                    "00000000000000000000000000000020",
                    "00000000000000000000000000000021",
                    "00000000000000000000000000000022",
                    "00000000000000000000000000000023",
                },
                inFoo);

            // Overlapping folders must deduplicate and preserve original listing order.
            var overlapping = AssetDatabase.FindAssets("t:Material", new[] { "Assets/Foo/Sub", "Assets/Foo" });
            Assert.Equal(
                new[]
                {
                    "00000000000000000000000000000020",
                    "00000000000000000000000000000023",
                },
                overlapping);
        }

        [Fact]
        public void TypeBucketsCombineWithNameLabelAndGlobFilters()
        {
            using var _ = AssetDatabase.ListForTests(SampleListingJson);

            Assert.Equal(
                new[] { "00000000000000000000000000000021" },
                AssetDatabase.FindAssets("t:Prefab"));
            Assert.Equal(
                new[] { "00000000000000000000000000000022" },
                AssetDatabase.FindAssets("t:Texture2D"));
            Assert.Equal(
                new[]
                {
                    "00000000000000000000000000000020",
                    "00000000000000000000000000000023",
                },
                AssetDatabase.FindAssets("t:Material l:hero glob:**/Foo/Sub/*.mat"));
            Assert.Equal(
                new[] { "00000000000000000000000000000020" },
                AssetDatabase.FindAssets("first t:Material l:ui"));
        }

        [Fact]
        public void MultiTypeFiltersAndVfxEntriesPreserveExactSemantics()
        {
            const string vfxListing =
                "[" +
                "{\"guid\":\"00000000000000002000000000000000\",\"path\":\"Assets\",\"kind\":\"folder\",\"labels\":[]}," +
                "{\"guid\":\"00000000000000002000000000000001\",\"path\":\"Assets/A.mat\",\"kind\":\"yaml\",\"labels\":[]}," +
                "{\"guid\":\"00000000000000002000000000000002\",\"path\":\"Assets/B.prefab\",\"kind\":\"prefab\",\"labels\":[]}," +
                "{\"guid\":\"00000000000000002000000000000003\",\"path\":\"Assets/C.shader\",\"kind\":\"shader\",\"labels\":[]}," +
                "{\"guid\":\"00000000000000002000000000000004\",\"path\":\"Assets/D.vfx\",\"kind\":\"vfx\",\"labels\":[]}," +
                "{\"guid\":\"00000000000000002000000000000005\",\"path\":\"Assets/E.png\",\"kind\":\"texture\",\"labels\":[]}" +
                "]";

            using var _ = AssetDatabase.ListForTests(vfxListing);

            // Multiple t: clauses OR together and preserve listing order.
            Assert.Equal(
                new[]
                {
                    "00000000000000002000000000000001",
                    "00000000000000002000000000000002",
                },
                AssetDatabase.FindAssets("t:Material t:Prefab"));

            // With a VFX entry present (HasVfx == true), Material and Shader queries still return
            // their own assets cleanly without missing entries.
            Assert.Contains("00000000000000002000000000000001", AssetDatabase.FindAssets("t:Material"));
            Assert.Contains("00000000000000002000000000000003", AssetDatabase.FindAssets("t:Shader"));
        }

        [Fact]
        public void SearchIndexInvalidatesAcrossCreateMoveRenameDeleteAndLabelChanges()
        {
            string root = Path.Combine(Path.GetTempPath(), "unbound-search-idx-" + Guid.NewGuid().ToString("N"));
            string assetsDir = Path.Combine(root, "Assets");
            Directory.CreateDirectory(assetsDir);
            string prevProject = ProjectInfo.ProjectPath;
            try
            {
                ProjectInfo.ProjectPath = root;
                AssetDatabase.Invalidate();

                // Create a Material asset and a ScriptableObject (.asset with built-in GUISkin script ref)
                // to exercise both kind/extension buckets and AssetExtEntries + ScriptTypeOfAsset.
                string cfgDir = Path.Combine(assetsDir, "Cfg");
                Directory.CreateDirectory(cfgDir);
                File.WriteAllText(cfgDir + ".meta", "fileFormatVersion: 2\nguid: 00000000000000004000000000000010\nfolderAsset: yes\nDefaultImporter:\n");
                var mat = new Material(Shader.Find("Standard") ?? Shader.Create("Standard", 2000));
                AssetDatabase.CreateAsset(mat, "Assets/Cfg/Panel.mat");
                string matGuid = AssetDatabase.AssetPathToGUID("Assets/Cfg/Panel.mat");
                Assert.False(string.IsNullOrEmpty(matGuid));

                string skinPath = Path.Combine(assetsDir, "Cfg", "CustomSkin.asset");
                const string skinGuid = "00000000000000004000000000000001";
                File.WriteAllText(skinPath,
                    "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!114 &11400000\nMonoBehaviour:\n  m_Script: {fileID: 12001, guid: 0000000000000000e000000000000000, type: 0}\n");
                File.WriteAllText(skinPath + ".meta", $"fileFormatVersion: 2\nguid: {skinGuid}\nNativeFormatImporter:\n");
                AssetDatabase.Refresh();

                Assert.Equal(new[] { matGuid }, AssetDatabase.FindAssets("t:Material", new[] { "Assets/Cfg" }));
                Assert.Equal(new[] { skinGuid }, AssetDatabase.FindAssets("t:GUISkin", new[] { "Assets/Cfg" }));
                Assert.Equal(new[] { skinGuid }, AssetDatabase.FindAssets("t:ScriptableObject", new[] { "Assets/Cfg" }));

                // Label mutation must be visible immediately.
                AssetDatabase.SetLabels(mat, new[] { "Important" });
                Assert.Equal(new[] { matGuid }, AssetDatabase.FindAssets("l:Important"));

                // Rename updates name and path index immediately.
                Assert.Equal("", AssetDatabase.RenameAsset("Assets/Cfg/Panel.mat", "RenamedPanel"));
                Assert.DoesNotContain(
                    AssetDatabase.FindAssets("Panel t:Material", new[] { "Assets/Cfg" }),
                    g => AssetDatabase.GUIDToAssetPath(g).EndsWith("/Panel.mat", StringComparison.OrdinalIgnoreCase));
                Assert.Equal(new[] { matGuid }, AssetDatabase.FindAssets("RenamedPanel", new[] { "Assets/Cfg" }));

                // Move updates folder prefix index immediately.
                string movedDir = Path.Combine(assetsDir, "Moved");
                Directory.CreateDirectory(movedDir);
                File.WriteAllText(movedDir + ".meta", "fileFormatVersion: 2\nguid: 00000000000000004000000000000011\nfolderAsset: yes\nDefaultImporter:\n");
                AssetDatabase.Refresh();
                Assert.Equal("", AssetDatabase.MoveAsset("Assets/Cfg/RenamedPanel.mat", "Assets/Moved/RenamedPanel.mat"));
                Assert.Empty(AssetDatabase.FindAssets("t:Material", new[] { "Assets/Cfg" }));
                Assert.Equal(new[] { matGuid }, AssetDatabase.FindAssets("t:Material", new[] { "Assets/Moved" }));

                // Delete removes entry from SearchIndex immediately.
                Assert.True(AssetDatabase.DeleteAsset("Assets/Moved/RenamedPanel.mat"));
                Assert.Empty(AssetDatabase.FindAssets("t:Material"));
            }
            finally
            {
                AssetDatabase.Invalidate();
                ProjectInfo.ProjectPath = prevProject;
                try { Directory.Delete(root, recursive: true); } catch { }
            }
        }

        [Fact]
        public void MainTypeCacheInvalidatesOnDependencyInvalidationSaveAndRefresh()
        {
            const string gTex = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            const string listing =
                "[{\"guid\":\"00000000000000003000000000000000\",\"path\":\"Assets\",\"kind\":\"folder\",\"labels\":[]}," +
                "{\"guid\":\"" + gTex + "\",\"path\":\"Assets/Env.png\",\"kind\":\"texture\",\"importer\":\"TextureImporter\",\"labels\":[]}]";

            string currentResponse = "{\"status\":\"texture\",\"shape\":\"2d\"}";
            int calls = 0;

            using var _ = AssetDatabase.ListForTests(listing);
            AssetDatabase.PeekMainTypeForTests = g =>
            {
                if (string.Equals(g, gTex, StringComparison.OrdinalIgnoreCase))
                {
                    calls++;
                    return currentResponse;
                }
                return null;
            };
            try
            {
                // First query populates the cache; repeated query hits cache without re-peeking.
                Assert.Equal(typeof(Texture2D), AssetDatabase.GetMainAssetTypeAtPath("Assets/Env.png"));
                Assert.Equal(1, calls);
                Assert.Equal(typeof(Texture2D), AssetDatabase.GetMainAssetTypeAtPath("Assets/Env.png"));
                Assert.Equal(1, calls);

                // Simulating TextureImporter.SaveAndReimport / ImporterMeta.Reimport invalidation flips type to Cubemap.
                currentResponse = "{\"status\":\"texture\",\"shape\":\"cube\"}";
                AssetDatabase.InvalidateDependencyHash(gTex, "Assets/Env.png");
                Assert.Equal(typeof(Cubemap), AssetDatabase.GetMainAssetTypeAtPath("Assets/Env.png"));
                Assert.Equal(2, calls);

                // SaveAssetIfDirty invalidates the cached main type even when s_DependencyHashes is empty.
                currentResponse = "{\"status\":\"texture\",\"shape\":\"2darray\"}";
                AssetDatabase.SaveAssetIfDirty(new GUID(gTex));
                Assert.Equal(typeof(Texture2DArray), AssetDatabase.GetMainAssetTypeAtPath("Assets/Env.png"));
                Assert.Equal(3, calls);

                // ClearMainTypeAndScriptCaches (invoked by AssetDatabase.Refresh) clears cached main types.
                currentResponse = "{\"status\":\"texture\",\"shape\":\"3d\"}";
                AssetDatabase.ClearMainTypeAndScriptCaches();
                Assert.Equal(typeof(Texture3D), AssetDatabase.GetMainAssetTypeAtPath("Assets/Env.png"));
                Assert.Equal(4, calls);
            }
            finally
            {
                AssetDatabase.PeekMainTypeForTests = null;
                AssetDatabase.Invalidate();
            }
        }

        [Fact]
        public void CleanNativeUnloadedMainTypeResolvesWithoutImporterLookupAndRespectsOverrides()
        {
            const string listing =
                "[{\"guid\":\"00000000000000005000000000000000\",\"path\":\"Assets\",\"kind\":\"folder\",\"labels\":[]}," +
                "{\"guid\":\"00000000000000005000000000000001\",\"path\":\"Assets/Plugins/Lib.dll\",\"kind\":\"plugin\",\"effectiveKind\":\"plugin\",\"importer\":\"PluginImporter\",\"metaImporter\":\"PluginImporter\",\"labels\":[]}," +
                "{\"guid\":\"00000000000000005000000000000002\",\"path\":\"Assets/csc.rsp\",\"kind\":\"unknown\",\"effectiveKind\":\"unknown\",\"importer\":\"DefaultImporter\",\"metaImporter\":\"DefaultImporter\",\"labels\":[]}," +
                "{\"guid\":\"00000000000000005000000000000003\",\"path\":\"Assets/Code.cs\",\"kind\":\"script\",\"effectiveKind\":\"script\",\"importer\":\"MonoImporter\",\"metaImporter\":\"MonoImporter\",\"labels\":[]}," +
                "{\"guid\":\"00000000000000005000000000000007\",\"path\":\"Packages/com.example/MinimalMeta.cs\",\"kind\":\"script\",\"effectiveKind\":\"script\",\"importer\":\"MonoImporter\",\"labels\":[]}," +
                "{\"guid\":\"00000000000000005000000000000004\",\"path\":\"Assets/Note.txt\",\"kind\":\"text\",\"effectiveKind\":\"text\",\"importer\":\"TextScriptImporter\",\"metaImporter\":\"TextScriptImporter\",\"labels\":[]}," +
                "{\"guid\":\"00000000000000005000000000000005\",\"path\":\"Assets/Overridden.dll\",\"kind\":\"plugin\",\"effectiveKind\":\"plugin\",\"importer\":\"PluginImporter\",\"metaImporter\":\"PluginImporter\",\"importerOverride\":true,\"labels\":[]}," +
                "{\"guid\":\"00000000000000005000000000000006\",\"path\":\"Assets/MismatchedMeta.txt\",\"kind\":\"text\",\"effectiveKind\":\"text\",\"importer\":\"TextScriptImporter\",\"metaImporter\":\"DefaultImporter\",\"labels\":[]}]";

            using var _ = AssetDatabase.ListForTests(listing);
            try
            {
                // Clean native entries (including minimal .meta files omitting the importer section)
                // resolve directly without needing Native.IsReady or .meta reads.
                Assert.Equal(typeof(DefaultAsset), AssetDatabase.GetMainAssetTypeAtPath("Assets/Plugins/Lib.dll"));
                Assert.Equal(typeof(DefaultAsset), AssetDatabase.GetMainAssetTypeAtPath("Assets/csc.rsp"));
                Assert.Equal(typeof(MonoScript), AssetDatabase.GetMainAssetTypeAtPath("Assets/Code.cs"));
                Assert.Equal(typeof(MonoScript), AssetDatabase.GetMainAssetTypeAtPath("Packages/com.example/MinimalMeta.cs"));
                Assert.Equal(typeof(TextAsset), AssetDatabase.GetMainAssetTypeAtPath("Assets/Note.txt"));

                // Controls: importerOverride or mismatched metaImporter bypasses the cleanNative fast path
                // (returning null offline because no native runtime/disk meta exists to load them).
                Assert.Null(AssetDatabase.GetMainAssetTypeAtPath("Assets/Overridden.dll"));
                Assert.Null(AssetDatabase.GetMainAssetTypeAtPath("Assets/MismatchedMeta.txt"));
            }
            finally
            {
                AssetDatabase.Invalidate();
            }
        }
    }
}
