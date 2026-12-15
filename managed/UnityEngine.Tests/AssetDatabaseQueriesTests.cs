using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unbound.Runtime;
using Unity.Collections;
using UnityEditor;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>
    /// AssetDatabase's path, folder, AssetBundle name, worker and auto-refresh answers over a listing
    /// (matches the Unity 6000.0.71f1 Editor, tests/projects/assetqueries).
    /// </summary>
    // The listing is global: with the other tests that replace it (AssetDependenciesTests).
    [Collection("EditorState")]
    public sealed class AssetDatabaseQueriesTests : IDisposable
    {
        readonly ILogHandler m_Handler = Debug.unityLogger.logHandler;
        readonly Capture m_Logs = new Capture();
        readonly IDisposable m_Listing;

        public AssetDatabaseQueriesTests()
        {
            Debug.unityLogger.logHandler = m_Logs;
            AssetDatabase.ForgetBundleNames();
            m_Listing = AssetDatabase.ListForTests("""
                [
                  {"guid":"00000000000000001000000000000000","path":"Assets","kind":"folder","importer":"DefaultImporter","labels":[]},
                  {"guid":"10000000000000000000000000000001","path":"Assets/Data","kind":"folder","importer":"DefaultImporter","labels":[]},
                  {"guid":"10000000000000000000000000000002","path":"Assets/Data/A.txt","kind":"text","importer":"TextScriptImporter","labels":[],"bundle":"bundle-a","variant":""},
                  {"guid":"10000000000000000000000000000003","path":"Assets/Data/B.txt","kind":"text","importer":"TextScriptImporter","labels":[],"bundle":"bundle-b","variant":"hd"},
                  {"guid":"10000000000000000000000000000004","path":"Assets/Data/Plain.txt","kind":"text","importer":"TextScriptImporter","labels":[],"bundle":"","variant":""},
                  {"guid":"10000000000000000000000000000005","path":"Assets/Bundled","kind":"folder","importer":"DefaultImporter","labels":[],"bundle":"folder-bundle","variant":"sd"},
                  {"guid":"10000000000000000000000000000006","path":"Assets/Bundled/Sub","kind":"folder","importer":"DefaultImporter","labels":[],"bundle":"","variant":""},
                  {"guid":"10000000000000000000000000000007","path":"Assets/Bundled/Sub/D.txt","kind":"text","importer":"TextScriptImporter","labels":[],"bundle":"","variant":""},
                  {"guid":"10000000000000000000000000000008","path":"Assets/Bundled/C.txt","kind":"text","importer":"TextScriptImporter","labels":[],"bundle":"","variant":""},
                  {"guid":"10000000000000000000000000000009","path":"Assets/Data/Other/A.txt","kind":"text","importer":"TextScriptImporter","labels":["Alpha","Beta"],"bundle":"bundle-a","variant":""},
                  {"guid":"1000000000000000000000000000000a","path":"Assets/Data/Native.mat","kind":"yaml","importer":"NativeFormatImporter","labels":["MatLabel"],"bundle":"","variant":""},
                  {"guid":"1000000000000000000000000000000b","path":"Assets/Data/Prefab.prefab","kind":"prefab","importer":"PrefabImporter","labels":[],"bundle":"","variant":""}
                ]
                """);
        }

        public void Dispose()
        {
            if (Compat.AssetDbHelpersMeasured)
                AssetDatabase.UnregisterCustomDependencyPrefixFilter("");
            Debug.unityLogger.logHandler = m_Handler;
            AssetDatabase.ForgetBundleNames();
            m_Listing.Dispose();
        }

        sealed class Capture : ILogHandler
        {
            internal readonly List<string> Lines = new List<string>();
            public void LogException(Exception exception, Object context) => Lines.Add("Exception: " + exception.Message);
            public void LogFormat(LogType type, Object context, string format, params object[] args) =>
                Lines.Add(type + ": " + string.Format(System.Globalization.CultureInfo.InvariantCulture, format, args));
        }

        [Fact]
        public void AMetaPathIsThePathWithMetaAddedATrailingSlashLeftOut()
        {
            Assert.Equal("Assets/Data.meta", AssetDatabase.GetTextMetaFilePathFromAssetPath("Assets/Data/"));
            Assert.Equal("Assets\\Data\\A.txt.meta", AssetDatabase.GetTextMetaFilePathFromAssetPath("Assets\\Data\\A.txt"));
            Assert.Equal("Assets/Nothing.meta", AssetDatabase.GetTextMetaFilePathFromAssetPath("Assets/Nothing"));
            Assert.Equal(".meta", AssetDatabase.GetTextMetaFilePathFromAssetPath(null));
            Assert.Equal(".meta", AssetDatabase.GetTextMetaFilePathFromAssetPath(""));
        }

        [Fact]
        public void AnAssetPathExistsAsTheDatabaseNamesIt()
        {
            Assert.True(AssetDatabase.AssetPathExists("Assets"));
            Assert.True(AssetDatabase.AssetPathExists("Assets/Data/A.txt"));
            Assert.True(AssetDatabase.AssetPathExists("assets/data/a.txt"));
            Assert.True(AssetDatabase.AssetPathExists("Assets\\Data\\A.txt"));
            Assert.False(AssetDatabase.AssetPathExists("Assets/Data/"));
            Assert.False(AssetDatabase.AssetPathExists("Assets/Data/A.txt/"));
            Assert.False(AssetDatabase.AssetPathExists("Assets/./Data/A.txt"));
            Assert.False(AssetDatabase.AssetPathExists(" Assets/Data/A.txt"));
            Assert.False(AssetDatabase.AssetPathExists("Assets/Data/Missing.txt"));
            Assert.False(AssetDatabase.AssetPathExists(null));
            Assert.Empty(m_Logs.Lines);
            var absolute = System.IO.Path.GetFullPath("Assets/Data/A.txt");
            Assert.False(AssetDatabase.AssetPathExists(absolute));
            Assert.Equal(new[] { "Warning: Invalid AssetDatabase path: " + absolute + ". Use path relative to the project folder." }, m_Logs.Lines);
        }

        [Fact]
        public void AFolderInfoIsOfThePathsRootNotOfTheAsset()
        {
            Assert.True(AssetDatabase.TryGetAssetFolderInfo("Assets", out bool root, out bool immutable));
            Assert.True(root);
            Assert.False(immutable);
            // A missing file under Assets, in other spellings too.
            foreach (var path in new[] { "Assets/Data/Missing.txt", "assets/data/a.txt", "Assets/Data/", "Assets\\Data\\A.txt", "Assets/./Data/A.txt" })
            {
                Assert.True(AssetDatabase.TryGetAssetFolderInfo(path, out root, out immutable));
                Assert.False(root);
            }
            foreach (var path in new[] { " Assets/Data/A.txt", "Packages", "Library", "", null, "Other/A.txt", "AssetsMore/A.txt" })
                Assert.False(AssetDatabase.TryGetAssetFolderInfo(path, out root, out immutable));
        }

        [Fact]
        public void AssetBundleNamesListWithTheirVariantsAndFoldersNameTheirAssets()
        {
            Assert.Equal(new[] { "bundle-a", "bundle-b.hd", "folder-bundle.sd" }, AssetDatabase.GetAllAssetBundleNames());
            Assert.Empty(AssetDatabase.GetUnusedAssetBundleNames());
            Assert.Equal(new[] { "Assets/Data/A.txt", "Assets/Data/Other/A.txt" }, AssetDatabase.GetAssetPathsFromAssetBundle("bundle-a"));
            Assert.Empty(AssetDatabase.GetAssetPathsFromAssetBundle("BUNDLE-A"));
            Assert.Empty(AssetDatabase.GetAssetPathsFromAssetBundle("bundle-b"));
            Assert.Equal(new[] { "Assets/Data/B.txt" }, AssetDatabase.GetAssetPathsFromAssetBundle("bundle-b.hd"));
            // A folder's name is its assets', its subfolders' too; the folders are not listed.
            Assert.Equal(new[] { "Assets/Bundled/C.txt", "Assets/Bundled/Sub/D.txt" }, AssetDatabase.GetAssetPathsFromAssetBundle("folder-bundle.sd"));
            Assert.Equal(new[] { "Assets/Data/A.txt", "Assets/Data/Other/A.txt" }, AssetDatabase.GetAssetPathsFromAssetBundleAndAssetName("bundle-a", "a"));
            Assert.Empty(AssetDatabase.GetAssetPathsFromAssetBundleAndAssetName("bundle-a", "A.txt"));
            Assert.Equal("folder-bundle", AssetDatabase.GetImplicitAssetBundleName("Assets/Bundled/Sub/D.txt"));
            Assert.Equal("sd", AssetDatabase.GetImplicitAssetBundleVariantName("Assets/Bundled/Sub"));
            Assert.Equal("", AssetDatabase.GetImplicitAssetBundleName("Assets/Data/Plain.txt"));
            var missing = Assert.Throws<ArgumentException>(() => AssetDatabase.GetImplicitAssetBundleName("Assets/Bundled/Missing.txt"));
            Assert.Equal("The specified asset Assets/Bundled/Missing.txt cannot be found.", missing.Message);
        }

        [Fact]
        public void ANameStaysInTheDatabaseUntilRemovedAndRemovingLeavesTheAssets()
        {
            // A name given to an asset, then taken away: unused until removed.
            AssetDatabase.BundleNameSet("Assets/Data/Plain.txt", "temp-bundle", "", written: false);
            Assert.Equal(new[] { "Assets/Data/Plain.txt" }, AssetDatabase.GetAssetPathsFromAssetBundle("temp-bundle"));
            AssetDatabase.BundleNameSet("Assets/Data/Plain.txt", "", "", written: false);
            Assert.Contains("temp-bundle", AssetDatabase.GetAllAssetBundleNames());
            Assert.Equal(new[] { "temp-bundle" }, AssetDatabase.GetUnusedAssetBundleNames());
            AssetDatabase.RemoveUnusedAssetBundleNames();
            Assert.DoesNotContain("temp-bundle", AssetDatabase.GetAllAssetBundleNames());

            // One in use stays unless forced, said with the first asset that has it.
            Assert.False(AssetDatabase.RemoveAssetBundleName("bundle-a", false));
            Assert.Equal(new[] { "Warning: AssetBundle name \"bundle-a\" is still in use by \"Assets/Data/A.txt\"." }, m_Logs.Lines);
            Assert.True(AssetDatabase.RemoveAssetBundleName("bundle-a", true));
            Assert.Equal(new[] { "bundle-b.hd", "folder-bundle.sd" }, AssetDatabase.GetAllAssetBundleNames());
            // The assets keep it.
            Assert.Equal("bundle-a", AssetDatabase.GetImplicitAssetBundleName("Assets/Data/A.txt"));
            m_Logs.Lines.Clear();
            Assert.True(AssetDatabase.RemoveAssetBundleName("missing", true));
            Assert.Equal(new[] { "Warning: AssetBundle name \"missing\" is not in the asset database." }, m_Logs.Lines);
            Assert.True(AssetDatabase.RemoveAssetBundleName("bundle-b.hd", true));
            Assert.Equal(new[] { "folder-bundle.sd" }, AssetDatabase.GetAllAssetBundleNames());
        }

        /// <summary>A name an asset brings when the listing is taken again (an import of a .meta that
        /// names one), not a name removed whose asset did not change.</summary>
        [Fact]
        public void ANameAListedAssetBringsJoinsTheDatabase()
        {
            Assert.True(AssetDatabase.RemoveAssetBundleName("bundle-b.hd", true));
            AssetDatabase.List("""
                [
                  {"guid":"10000000000000000000000000000003","path":"Assets/Data/B.txt","kind":"text","importer":"TextScriptImporter","labels":[],"bundle":"bundle-b","variant":"hd"},
                  {"guid":"10000000000000000000000000000004","path":"Assets/Data/Plain.txt","kind":"text","importer":"TextScriptImporter","labels":[],"bundle":"new-bundle","variant":""}
                ]
                """);
            Assert.Equal(new[] { "bundle-a", "folder-bundle.sd", "new-bundle" }, AssetDatabase.GetAllAssetBundleNames());
        }

        [Fact]
        public void TheDesiredWorkerCountIsTheSessionsOwnFromTheUserSetting()
        {
            // A quarter of 12 processors is 3 (the Editor's on the measured machine); the user
            // settings file's values come first.
            Assert.Equal(3, EditorUserSettings.DefaultDesiredImportWorkerCount(12, 0.25f));
            // The preference's share (rounding down, at least one: not measured beyond 12 at 25%).
            Assert.Equal(6, EditorUserSettings.DefaultDesiredImportWorkerCount(12, 0.5f));
            Assert.Equal(1, EditorUserSettings.DefaultDesiredImportWorkerCount(2, 0.25f));
            const string file = "%YAML 1.1\n--- !u!162 &1\nEditorUserSettings:\n  m_ObjectHideFlags: 0\n  m_DesiredImportWorkerCount: 8\n  m_StandbyImportWorkerCount: 2\n";
            Assert.Equal(8, EditorUserSettings.WorkerSetting(file, "m_DesiredImportWorkerCount"));
            Assert.Null(EditorUserSettings.WorkerSetting(file, "m_IdleImportWorkerShutdownDelay"));
            Assert.Null(EditorUserSettings.WorkerSetting(null, "m_DesiredImportWorkerCount"));
            int user = EditorUserSettings.desiredImportWorkerCount;
            Assert.Equal(2, EditorUserSettings.standbyImportWorkerCount);
            try
            {
                AssetDatabase.DesiredWorkerCount = 3;
                EditorUserSettings.desiredImportWorkerCount = 2;
                Assert.Equal(3, AssetDatabase.DesiredWorkerCount);
                AssetDatabase.DesiredWorkerCount = -1;
                Assert.Equal(-1, AssetDatabase.DesiredWorkerCount);
                Assert.Equal(2, EditorUserSettings.desiredImportWorkerCount);
            }
            finally
            {
                EditorUserSettings.desiredImportWorkerCount = user;
                AssetDatabase.DesiredWorkerCount = user;
            }
        }

        [Fact]
        public void AnAllowWithoutItsDisallowIsAssertedWhileTheCountIsBelowZero()
        {
            AssetDatabase.DisallowAutoRefresh();
            Assert.True(AssetDatabase.AutoRefreshDisallowed);
            AssetDatabase.AllowAutoRefresh();
            Assert.Empty(m_Logs.Lines);
            AssetDatabase.AllowAutoRefresh();
            AssetDatabase.DisallowAutoRefresh();
            AssetDatabase.AllowAutoRefresh();
            Assert.Equal(new[] { "Assert: Assertion failed on expression: 'm_DisallowAutoRefresh >= 0'", "Assert: Assertion failed on expression: 'm_DisallowAutoRefresh >= 0'" }, m_Logs.Lines);
            // Balanced again for the tests after.
            AssetDatabase.DisallowAutoRefresh();
            Assert.False(AssetDatabase.AutoRefreshDisallowed);
        }

        [Fact]
        public void AssetPathFromTextMetaFilePathStripsOnlyTrailingMetaSuffix()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            Assert.Equal("Assets/Data/A.txt", AssetDatabase.GetAssetPathFromTextMetaFilePath("Assets/Data/A.txt.meta"));
            Assert.Equal("Assets/Data/A.txt", AssetDatabase.GetAssetPathFromTextMetaFilePath("Assets/Data/A.txt.META"));
            Assert.Equal("Assets/Data/A.txt", AssetDatabase.GetAssetPathFromTextMetaFilePath("Assets/Data/A.txt.Meta"));
            Assert.Equal("Assets/Data/A.txt.meta/", AssetDatabase.GetAssetPathFromTextMetaFilePath("Assets/Data/A.txt.meta/"));
            Assert.Equal("Assets\\Data\\A.txt", AssetDatabase.GetAssetPathFromTextMetaFilePath("Assets\\Data\\A.txt.meta"));
            Assert.Equal("Assets/Data/A.txt", AssetDatabase.GetAssetPathFromTextMetaFilePath("Assets/Data/A.txt"));
            Assert.Equal("Assets/Data/A.txt.meta.txt", AssetDatabase.GetAssetPathFromTextMetaFilePath("Assets/Data/A.txt.meta.txt"));
            Assert.Equal("Assets/Data/A.txt.meta", AssetDatabase.GetAssetPathFromTextMetaFilePath("Assets/Data/A.txt.meta.meta"));
            Assert.Equal("", AssetDatabase.GetAssetPathFromTextMetaFilePath(".meta"));
            Assert.Equal("", AssetDatabase.GetAssetPathFromTextMetaFilePath(""));
            Assert.Equal("", AssetDatabase.GetAssetPathFromTextMetaFilePath(null));
            Assert.Equal("00000000000000001000000000000000", AssetDatabase.assetFolderGUID);
            Assert.Empty(m_Logs.Lines);
        }

        [Fact]
        public void CustomDependenciesRegisterUpdateRemoveAndPrefixFilter()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            AssetDatabase.UnregisterCustomDependencyPrefixFilter("");
            var h1 = Hash128.Compute("v1");
            var h2 = Hash128.Compute("v2");

            AssetDatabase.RegisterCustomDependency("Alpha/One", h1);
            AssetDatabase.RegisterCustomDependency("Alpha/Two", h1);
            AssetDatabase.RegisterCustomDependency("Alpha/One", h2); // update, not duplicate
            AssetDatabase.RegisterCustomDependency("alpha/lower", h1);
            AssetDatabase.RegisterCustomDependency("Beta/One", h1);
            AssetDatabase.RegisterCustomDependency(null, h1); // normalizes to ""

            // Invalid hash removes existing entry and does not insert missing key.
            AssetDatabase.RegisterCustomDependency("Alpha/Two", default);
            AssetDatabase.RegisterCustomDependency("NeverAdded", default);

            // Prefix matching is ordinal (case-sensitive).
            Assert.Equal(1u, AssetDatabase.UnregisterCustomDependencyPrefixFilter("Alpha/"));
            Assert.Equal(0u, AssetDatabase.UnregisterCustomDependencyPrefixFilter("Alpha/"));
            Assert.Equal(1u, AssetDatabase.UnregisterCustomDependencyPrefixFilter("alpha/"));
            Assert.Equal(0u, AssetDatabase.UnregisterCustomDependencyPrefixFilter("Missing/"));

            // Null prefix normalizes to "" and clears remaining entries (Beta/One and "").
            Assert.Equal(2u, AssetDatabase.UnregisterCustomDependencyPrefixFilter(null));
            Assert.Equal(0u, AssetDatabase.UnregisterCustomDependencyPrefixFilter(""));
            Assert.Empty(m_Logs.Lines);
        }

        [Fact]
        public void LabelsAndGuidLoadingHandleValidNullWrongTypeAndMissingGuids()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            const string guidA = "10000000000000000000000000000009";
            const string guidMat = "1000000000000000000000000000000a";
            var shader = ShaderUtil.CreateShaderAsset("Shader \"Test/AssetDbHelpers\" { SubShader { Pass {} } }", false);
            var text = new TextAsset("hello") { name = "A", IsPersistentAsset = true };
            var subMat = new Material(shader) { name = "SubMat", IsPersistentAsset = true };
            var mainMat = new Material(shader) { name = "Native", IsPersistentAsset = true };
            var fileA = new LoadedFile { Guid = guidA, Path = "Assets/Data/Other/A.txt", MainObject = text };
            fileA.Objects[AssetImporters.TextAssetFileId] = text;
            var fileMat = new LoadedFile { Guid = guidMat, Path = "Assets/Data/Native.mat", MainObject = mainMat };
            fileMat.Objects[2100000] = mainMat;
            fileMat.Objects[2100001] = subMat;

            AssetDatabaseRuntime.AddLoaded(fileA);
            AssetDatabaseRuntime.AddLoaded(fileMat);
            try
            {
                var gA = new GUID(guidA);
                var gMat = new GUID(guidMat);
                var gUnknown = new GUID("deadbeefdeadbeefdeadbeefdeadbeef");

                // GetLabels(GUID) returns cloned array; unknown/empty returns empty.
                var labels = AssetDatabase.GetLabels(gA);
                Assert.Equal(new[] { "Alpha", "Beta" }, labels);
                labels[0] = "Mutated";
                Assert.Equal(new[] { "Alpha", "Beta" }, AssetDatabase.GetLabels(gA));
                Assert.Empty(AssetDatabase.GetLabels(default(GUID)));
                Assert.Empty(AssetDatabase.GetLabels(gUnknown));

                // AssetImporter resolves to its asset path and labels (as used by AssetImporter.GetAtPath + GetLabels/SetLabels).
                var importer = AssetImporter.FromMeta("Assets/Data/Other/A.txt", guidA, "TextScriptImporter",
                    new YNode { Kind = YKind.Map, Keys = Array.Empty<string>(), Values = Array.Empty<YNode>() }, cloneSettings: false);
                try
                {
                    Assert.Equal("Assets/Data/Other/A.txt", AssetDatabase.GetAssetPath(importer));
                    Assert.Equal("Assets/Data/Other/A.txt", AssetDatabase.GetAssetPath(importer.GetInstanceID()));
                    Assert.Equal(new[] { "Alpha", "Beta" }, AssetDatabase.GetLabels(importer));
                }
                finally
                {
                    Object.DestroyImmediate(importer, true);
                }
                // Control: destroyed importer returns empty path and empty labels.
                Assert.Equal("", AssetDatabase.GetAssetPath(importer));
                Assert.Empty(AssetDatabase.GetLabels(importer));

                // Control: live importer with a GUID that is no longer in the database (deleted asset) returns empty path.
                var deletedImporter = AssetImporter.FromMeta("Assets/Data/Other/A.txt", "deadbeefdeadbeefdeadbeefdeadbeef", "TextScriptImporter",
                    new YNode { Kind = YKind.Map, Keys = Array.Empty<string>(), Values = Array.Empty<YNode>() }, cloneSettings: false);
                try
                {
                    Assert.Equal("", AssetDatabase.GetAssetPath(deletedImporter));
                    Assert.Empty(AssetDatabase.GetLabels(deletedImporter));
                }
                finally
                {
                    Object.DestroyImmediate(deletedImporter, true);
                }

                // GUIDToAssetPath_Internal matches GUIDToAssetPath.
                Assert.Equal("Assets/Data/Other/A.txt", AssetDatabase.GUIDToAssetPath_Internal(gA));
                Assert.Equal("", AssetDatabase.GUIDToAssetPath_Internal(default));

                // LoadAssetByGUID & LoadMainAssetAtGUID
                Assert.Same(text, AssetDatabase.LoadAssetByGUID<TextAsset>(gA));
                Assert.Same(text, AssetDatabase.LoadAssetByGUID(gA, typeof(Object)));
                Assert.Null(AssetDatabase.LoadAssetByGUID(gA, null));
                Assert.Null(AssetDatabase.LoadAssetByGUID<Material>(gA));
                Assert.Null(AssetDatabase.LoadAssetByGUID(default, typeof(Object)));
                Assert.Null(AssetDatabase.LoadAssetByGUID(gUnknown, typeof(Object)));
                Assert.Same(mainMat, AssetDatabase.LoadMainAssetAtGUID(gMat));
                Assert.Null(AssetDatabase.LoadMainAssetAtGUID(default));
                Assert.Null(AssetDatabase.LoadMainAssetAtGUID(gUnknown));
                Assert.Empty(m_Logs.Lines);
            }
            finally
            {
                AssetDatabaseRuntime.Invalidate(guidA);
                AssetDatabaseRuntime.Invalidate(guidMat);
                AssetDatabaseRuntime.ForgetPersistentIds(guidA);
                AssetDatabaseRuntime.ForgetPersistentIds(guidMat);
                Object.DestroyImmediate(text, true);
                Object.DestroyImmediate(mainMat, true);
                Object.DestroyImmediate(subMat, true);
                Object.DestroyImmediate(shader, true);
            }
        }

        [Fact]
        public void InstanceIdAssetFlagsLazyRefAndBulkGuidLookupCoverLoadedUnloadedAndInvalidIds()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            const string guidNative = "1000000000000000000000000000000a";
            const string guidPrefab = "1000000000000000000000000000000b";
            const string guidText = "10000000000000000000000000000002";
            const string guidFolder = "10000000000000000000000000000001";
            const string guidAssets = "00000000000000001000000000000000";

            var shader = ShaderUtil.CreateShaderAsset("Shader \"Test/AssetDbHelpers\" { SubShader { Pass {} } }", false);
            var mainMat = new Material(shader) { name = "Native", IsPersistentAsset = true };
            var subMat = new Material(shader) { name = "Sub", IsPersistentAsset = true };
            var hiddenMat = new Material(shader) { name = "Hidden", IsPersistentAsset = true, hideFlags = HideFlags.HideInHierarchy };
            var nativeFile = new LoadedFile { Guid = guidNative, Path = "Assets/Data/Native.mat", MainObject = mainMat };
            nativeFile.Objects[2100000] = mainMat;
            nativeFile.Objects[2100001] = subMat;
            nativeFile.Objects[2100002] = hiddenMat;

            var prefabRoot = new GameObject("Prefab");
            var prefabChild = new GameObject("Child");
            prefabChild.transform.SetParent(prefabRoot.transform, false);
            prefabRoot.IsPersistentAsset = true;
            prefabRoot.m_IsPrefabAsset = true;
            prefabRoot.transform.IsPersistentAsset = true;
            prefabChild.IsPersistentAsset = true;
            prefabChild.m_IsPrefabAsset = true;
            prefabChild.transform.IsPersistentAsset = true;
            var prefabFile = new LoadedFile { Guid = guidPrefab, Path = "Assets/Data/Prefab.prefab", MainObject = prefabRoot };
            prefabFile.Objects[100001] = prefabRoot;
            prefabFile.Objects[400001] = prefabRoot.transform;
            prefabFile.Objects[100002] = prefabChild;
            prefabFile.Objects[400002] = prefabChild.transform;

            string tempTxt = Path.Combine(Path.GetTempPath(), "unbound-assetdbhelpers-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(tempTxt, "hello");
            var textAsset = new TextAsset(tempTxt, "A", 5) { IsPersistentAsset = true };
            var textFile = new LoadedFile { Guid = guidText, Path = "Assets/Data/A.txt", MainObject = textAsset };
            textFile.Objects[AssetImporters.TextAssetFileId] = textAsset;

            var folderObj = DefaultAsset.Create("Data", HideFlags.NotEditable);
            folderObj.IsPersistentAsset = true;
            var folderFile = new LoadedFile { Guid = guidFolder, Path = "Assets/Data", MainObject = folderObj };
            folderFile.Objects[DefaultAsset.FileId] = folderObj;

            var assetsObj = DefaultAsset.Create("Assets", HideFlags.NotEditable);
            assetsObj.IsPersistentAsset = true;
            var assetsFile = new LoadedFile { Guid = guidAssets, Path = "Assets", MainObject = assetsObj };
            assetsFile.Objects[DefaultAsset.FileId] = assetsObj;

            var runtimeMat = new Material(shader) { name = "Runtime" };
            var destroyedMat = new Material(shader) { name = "Destroyed" };
            int destroyedId = destroyedMat.GetInstanceID();
            Object.DestroyImmediate(destroyedMat);

            var prevExists = AssetDatabaseRuntime.AssetExistsOverride;
            AssetDatabaseRuntime.AssetExistsOverride = g =>
                string.Equals(g, guidText, StringComparison.OrdinalIgnoreCase)
                || string.Equals(g, guidNative, StringComparison.OrdinalIgnoreCase);

            AssetDatabaseRuntime.AddLoaded(nativeFile);
            AssetDatabaseRuntime.AddLoaded(prefabFile);
            AssetDatabaseRuntime.AddLoaded(textFile);
            AssetDatabaseRuntime.AddLoaded(folderFile);
            AssetDatabaseRuntime.AddLoaded(assetsFile);
            try
            {
                // Loaded native main, visible sub, hidden sub.
                Assert.True(AssetDatabase.IsMainAsset(mainMat.GetInstanceID()));
                Assert.False(AssetDatabase.IsSubAsset(mainMat.GetInstanceID()));
                Assert.True(AssetDatabase.IsNativeAsset(mainMat.GetInstanceID()));
                Assert.False(AssetDatabase.IsForeignAsset(mainMat.GetInstanceID()));

                Assert.False(AssetDatabase.IsMainAsset(subMat.GetInstanceID()));
                Assert.True(AssetDatabase.IsSubAsset(subMat.GetInstanceID()));
                Assert.True(AssetDatabase.IsNativeAsset(subMat.GetInstanceID()));
                Assert.False(AssetDatabase.IsForeignAsset(subMat.GetInstanceID()));

                Assert.False(AssetDatabase.IsMainAsset(hiddenMat.GetInstanceID()));
                Assert.False(AssetDatabase.IsSubAsset(hiddenMat.GetInstanceID()));
                Assert.True(AssetDatabase.IsNativeAsset(hiddenMat.GetInstanceID()));

                // Prefab root is main foreign; prefab transform & child GO are NOT sub-assets.
                Assert.True(AssetDatabase.IsMainAsset(prefabRoot.GetInstanceID()));
                Assert.False(AssetDatabase.IsSubAsset(prefabRoot.GetInstanceID()));
                Assert.True(AssetDatabase.IsForeignAsset(prefabRoot.GetInstanceID()));

                Assert.False(AssetDatabase.IsMainAsset(prefabRoot.transform.GetInstanceID()));
                Assert.False(AssetDatabase.IsSubAsset(prefabRoot.transform));
                Assert.False(AssetDatabase.IsSubAsset(prefabRoot.transform.GetInstanceID()));
                Assert.True(AssetDatabase.IsForeignAsset(prefabRoot.transform.GetInstanceID()));

                Assert.False(AssetDatabase.IsSubAsset(prefabChild));
                Assert.False(AssetDatabase.IsSubAsset(prefabChild.GetInstanceID()));

                // Folders & Assets root are main, neither native nor foreign.
                Assert.True(AssetDatabase.IsMainAsset(folderObj.GetInstanceID()));
                Assert.False(AssetDatabase.IsNativeAsset(folderObj.GetInstanceID()));
                Assert.False(AssetDatabase.IsForeignAsset(folderObj.GetInstanceID()));
                Assert.True(AssetDatabase.IsMainAsset(assetsObj.GetInstanceID()));
                Assert.False(AssetDatabase.IsNativeAsset(assetsObj.GetInstanceID()));
                Assert.False(AssetDatabase.IsForeignAsset(assetsObj.GetInstanceID()));

                // Runtime, destroyed, zero, invalid IDs all return false without throwing or logging.
                foreach (int bad in new[] { runtimeMat.GetInstanceID(), destroyedId, 0, -999999, 999999999 })
                {
                    Assert.False(AssetDatabase.IsMainAsset(bad));
                    Assert.False(AssetDatabase.IsSubAsset(bad));
                    Assert.False(AssetDatabase.IsNativeAsset(bad));
                    Assert.False(AssetDatabase.IsForeignAsset(bad));
                }

                // GetMainAssetInstanceID on loaded assets & odd spellings.
                Assert.Equal(mainMat.GetInstanceID(), AssetDatabase.GetMainAssetInstanceID("Assets/Data/Native.mat"));
                Assert.Equal(mainMat.GetInstanceID(), AssetDatabase.GetMainAssetInstanceID("assets\\data\\native.mat"));
                Assert.Equal(0, AssetDatabase.GetMainAssetInstanceID("Assets/Data/Native.mat/"));
                Assert.Equal(0, AssetDatabase.GetMainAssetInstanceID("Assets/Data/"));
                Assert.Equal(0, AssetDatabase.GetMainAssetInstanceID("Assets/Data/Missing.mat"));
                Assert.Equal(0, AssetDatabase.GetMainAssetInstanceID(""));
                Assert.Equal(0, AssetDatabase.GetMainAssetInstanceID(null));

                // Unloaded TextAsset via Resources.UnloadAsset keeps persistent ID & flags without reloading,
                // across both (int) and (Object) overloads.
                int textId = textAsset.GetInstanceID();
                Resources.UnloadAsset(textAsset);
                Assert.False(AssetDatabase.IsMainAssetAtPathLoaded("Assets/Data/A.txt"));
                Assert.True(AssetDatabase.IsMainAsset(textId));
                Assert.False(AssetDatabase.IsSubAsset(textId));
                Assert.False(AssetDatabase.IsNativeAsset(textId));
                Assert.True(AssetDatabase.IsForeignAsset(textId));
                Assert.True(AssetDatabase.IsMainAsset(textAsset));
                Assert.False(AssetDatabase.IsSubAsset(textAsset));
                Assert.False(AssetDatabase.IsMainAssetAtPathLoaded("Assets/Data/A.txt"));

                // LazyLoadReference<T> resolves loaded, sub-asset, and unloaded without loading.
                var lazyText = new LazyLoadReference<TextAsset> { instanceID = textId };
                Assert.True(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(lazyText, out var outGuid, out var outLocal));
                Assert.Equal(guidText, outGuid);
                Assert.Equal(AssetImporters.TextAssetFileId, outLocal);
                Assert.False(AssetDatabase.IsMainAssetAtPathLoaded("Assets/Data/A.txt"));

                var lazySub = new LazyLoadReference<Material>(subMat);
                Assert.True(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(lazySub, out outGuid, out outLocal));
                Assert.Equal(guidNative, outGuid);
                Assert.Equal(2100001L, outLocal);

                // Failed LazyLoadReference returns 32-zero GUID string and 0 localId.
                Assert.False(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(default(LazyLoadReference<Object>), out outGuid, out outLocal));
                Assert.Equal("00000000000000000000000000000000", outGuid);
                Assert.Equal(0L, outLocal);
                Assert.False(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(new LazyLoadReference<Material> { instanceID = runtimeMat.GetInstanceID() }, out outGuid, out outLocal));
                Assert.Equal("00000000000000000000000000000000", outGuid);
                Assert.Equal(0L, outLocal);

                // InstanceIDsToGUIDs maps valid, sub, unloaded, zero, runtime, invalid; throws on mismatch.
                using (var ids = new NativeArray<int>(new[] { mainMat.GetInstanceID(), subMat.GetInstanceID(), textId, 0, runtimeMat.GetInstanceID(), -999999 }, Allocator.Temp))
                using (var guids = new NativeArray<GUID>(ids.Length, Allocator.Temp))
                {
                    AssetDatabase.InstanceIDsToGUIDs(ids, guids);
                    Assert.Equal(new GUID(guidNative), guids[0]);
                    Assert.Equal(new GUID(guidNative), guids[1]);
                    Assert.Equal(new GUID(guidText), guids[2]);
                    Assert.Equal(default(GUID), guids[3]);
                    Assert.Equal(default(GUID), guids[4]);
                    Assert.Equal(default(GUID), guids[5]);
                }

                using (var emptyIds = new NativeArray<int>(0, Allocator.Temp))
                using (var emptyGuids = new NativeArray<GUID>(0, Allocator.Temp))
                {
                    AssetDatabase.InstanceIDsToGUIDs(emptyIds, emptyGuids);
                }

                using (var ids2 = new NativeArray<int>(2, Allocator.Temp))
                using (var guids1 = new NativeArray<GUID>(1, Allocator.Temp))
                {
                    var ex = Assert.Throws<ArgumentException>(() => AssetDatabase.InstanceIDsToGUIDs(ids2, guids1));
                    Assert.Equal("instanceIDs and guidsOut size mismatch!", ex.Message);
                }

                // Uninitialized NativeArrays throw ArgumentException("NativeArray is uninitialized", paramName)
                // before the length check (matching Unity 6000.0).
                {
                    var exBoth = Assert.Throws<ArgumentException>(() => AssetDatabase.InstanceIDsToGUIDs(default, default));
                    Assert.Equal("instanceIDs", exBoth.ParamName);
                    Assert.StartsWith("NativeArray is uninitialized", exBoth.Message);

                    using var created0 = new NativeArray<int>(0, Allocator.Temp);
                    var exOut = Assert.Throws<ArgumentException>(() => AssetDatabase.InstanceIDsToGUIDs(created0, default));
                    Assert.Equal("guidsOut", exOut.ParamName);
                    Assert.StartsWith("NativeArray is uninitialized", exOut.Message);

                    using var created1 = new NativeArray<GUID>(1, Allocator.Temp);
                    var exIn = Assert.Throws<ArgumentException>(() => AssetDatabase.InstanceIDsToGUIDs(default, created1));
                    Assert.Equal("instanceIDs", exIn.ParamName);
                    Assert.StartsWith("NativeArray is uninitialized", exIn.Message);
                }

                Assert.Empty(m_Logs.Lines);
            }
            finally
            {
                AssetDatabaseRuntime.AssetExistsOverride = prevExists;
                foreach (var g in new[] { guidNative, guidPrefab, guidText, guidFolder, guidAssets })
                {
                    AssetDatabaseRuntime.Invalidate(g);
                    AssetDatabaseRuntime.ForgetPersistentIds(g);
                }
                Object.DestroyImmediate(mainMat, true);
                Object.DestroyImmediate(subMat, true);
                Object.DestroyImmediate(hiddenMat, true);
                Object.DestroyImmediate(prefabChild, true);
                Object.DestroyImmediate(prefabRoot, true);
                Object.DestroyImmediate(textAsset, true);
                Object.DestroyImmediate(folderObj, true);
                Object.DestroyImmediate(assetsObj, true);
                Object.DestroyImmediate(runtimeMat, true);
                Object.DestroyImmediate(shader, true);
                if (File.Exists(tempTxt)) File.Delete(tempTxt);
            }
        }

        static int StubHits(string member) =>
            Stubs.HitReport().FirstOrDefault(h => h.Key == member).Value;

        [Fact]
        public void AssetDbHelpersReportNotImplementedOnUnmeasuredRelease()
        {
            using (TestRelease.Pin(TestRelease.Unmeasured))
            {
                int fromMeta = StubHits("UnityEditor.AssetDatabase.GetAssetPathFromTextMetaFilePath");
                int folderGuid = StubHits("UnityEditor.AssetDatabase.assetFolderGUID");
                int mainId = StubHits("UnityEditor.AssetDatabase.GetMainAssetInstanceID");
                int isMain = StubHits("UnityEditor.AssetDatabase.IsMainAsset");
                int isSub = StubHits("UnityEditor.AssetDatabase.IsSubAsset");
                int isNative = StubHits("UnityEditor.AssetDatabase.IsNativeAsset");
                int isForeign = StubHits("UnityEditor.AssetDatabase.IsForeignAsset");
                int loadByGuid = StubHits("UnityEditor.AssetDatabase.LoadAssetByGUID");
                int loadMainGuid = StubHits("UnityEditor.AssetDatabase.LoadMainAssetAtGUID");
                int guidToPath = StubHits("UnityEditor.AssetDatabase.GUIDToAssetPath_Internal");
                int getLabels = StubHits("UnityEditor.AssetDatabase.GetLabels");
                int tryLazy = StubHits("UnityEditor.AssetDatabase.TryGetGUIDAndLocalFileIdentifier");
                int idsToGuids = StubHits("UnityEditor.AssetDatabase.InstanceIDsToGUIDs");
                int regDep = StubHits("UnityEditor.AssetDatabase.RegisterCustomDependency");
                int unregDep = StubHits("UnityEditor.AssetDatabase.UnregisterCustomDependencyPrefixFilter");

                Assert.Null(AssetDatabase.GetAssetPathFromTextMetaFilePath("Assets/Data/A.txt.meta"));
                Assert.Equal(fromMeta + 1, StubHits("UnityEditor.AssetDatabase.GetAssetPathFromTextMetaFilePath"));

                Assert.Null(AssetDatabase.assetFolderGUID);
                Assert.Equal(folderGuid + 1, StubHits("UnityEditor.AssetDatabase.assetFolderGUID"));

                Assert.Equal(0, AssetDatabase.GetMainAssetInstanceID("Assets/Data/A.txt"));
                Assert.Equal(mainId + 1, StubHits("UnityEditor.AssetDatabase.GetMainAssetInstanceID"));

                Assert.False(AssetDatabase.IsMainAsset(1));
                Assert.Equal(isMain + 1, StubHits("UnityEditor.AssetDatabase.IsMainAsset"));
                Assert.False(AssetDatabase.IsSubAsset(1));
                Assert.Equal(isSub + 1, StubHits("UnityEditor.AssetDatabase.IsSubAsset"));
                Assert.False(AssetDatabase.IsNativeAsset(1));
                Assert.Equal(isNative + 1, StubHits("UnityEditor.AssetDatabase.IsNativeAsset"));
                Assert.False(AssetDatabase.IsForeignAsset(1));
                Assert.Equal(isForeign + 1, StubHits("UnityEditor.AssetDatabase.IsForeignAsset"));

                Assert.Null(AssetDatabase.LoadAssetByGUID(default, typeof(Object)));
                Assert.Null(AssetDatabase.LoadAssetByGUID<TextAsset>(default));
                Assert.Equal(loadByGuid + 2, StubHits("UnityEditor.AssetDatabase.LoadAssetByGUID"));

                Assert.Null(AssetDatabase.LoadMainAssetAtGUID(default));
                Assert.Equal(loadMainGuid + 1, StubHits("UnityEditor.AssetDatabase.LoadMainAssetAtGUID"));

                Assert.Null(AssetDatabase.GUIDToAssetPath_Internal(default));
                Assert.Equal(guidToPath + 1, StubHits("UnityEditor.AssetDatabase.GUIDToAssetPath_Internal"));

                Assert.Empty(AssetDatabase.GetLabels(default(GUID)));
                Assert.Equal(getLabels + 1, StubHits("UnityEditor.AssetDatabase.GetLabels"));

                Assert.False(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(default(LazyLoadReference<Object>), out var g, out var l));
                Assert.Null(g);
                Assert.Equal(0L, l);
                Assert.Equal(tryLazy + 1, StubHits("UnityEditor.AssetDatabase.TryGetGUIDAndLocalFileIdentifier"));

                using (var ids = new NativeArray<int>(1, Allocator.Temp))
                using (var guids = new NativeArray<GUID>(1, Allocator.Temp))
                    AssetDatabase.InstanceIDsToGUIDs(ids, guids);
                Assert.Equal(idsToGuids + 1, StubHits("UnityEditor.AssetDatabase.InstanceIDsToGUIDs"));

                AssetDatabase.RegisterCustomDependency("k", Hash128.Compute("v"));
                Assert.Equal(regDep + 1, StubHits("UnityEditor.AssetDatabase.RegisterCustomDependency"));

                Assert.Equal(0u, AssetDatabase.UnregisterCustomDependencyPrefixFilter("k"));
                Assert.Equal(unregDep + 1, StubHits("UnityEditor.AssetDatabase.UnregisterCustomDependencyPrefixFilter"));
            }
        }

        [Fact]
        public void UnloadedMainFileIdCoversAllAssetKindsAndReservesStableIdsWithoutLoading()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            // Verify every supported asset kind emitted by native asset-info resolves to its importer's fileID,
            // while unreserved kinds (prefab/model/vfx/speedtree) and non-TextureImporter textures return 0.
            Assert.Equal(2100000L, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "yaml", Path = "Assets/Data/Native.mat", MainFileId = 2100000L }));
            Assert.Equal(AssetImporters.TextAssetFileId, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "text", Path = "Assets/Data/A.txt" }));
            Assert.Equal(AssetImporters.ShaderFileId, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "shader", Path = "Assets/Data/S.shader" }));
            Assert.Equal(AssetImporters.MonoScriptFileId, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "script", Path = "Assets/Data/S.cs" }));
            Assert.Equal(DefaultAsset.FileId, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "folder", Path = "Assets/Data" }));
            Assert.Equal(DefaultAsset.FileId, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "scene", Path = "Assets/Data/S.unity" }));
            Assert.Equal(DefaultAsset.FileId, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "unknown", Path = "Assets/Data/Blob.xyz" }));
            Assert.Equal(DefaultAsset.FileId, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "plugin", Path = "Assets/Data/Lib.dll" }));
            Assert.Equal(AudioClipImporter.AudioClipFileId, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "audio", Path = "Assets/Data/Clip.wav" }));
            Assert.Equal(FontImporter.FontFileId, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "font", Path = "Assets/Data/Font.ttf" }));
            Assert.Equal(AssetImporters.VideoClipFileId, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "video", Path = "Assets/Data/Vid.mp4" }));
            Assert.Equal(Unbound.UIElements.UxmlImporter.VisualTreeAssetFileId, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "uxml", Path = "Assets/Data/View.uxml" }));
            Assert.Equal(Unbound.UIElements.UiImporters.StyleSheetFileId, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "uss", Path = "Assets/Data/Style.uss" }));
            Assert.Equal(Unbound.UIElements.UiImporters.ThemeStyleSheetFileId, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "tss", Path = "Assets/Data/Theme.tss" }));
            Assert.Equal(Unbound.Runtime.ComputeShaderImporter.FileId, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "compute", Path = "Assets/Data/C.compute" }));
            Assert.Equal(Compat.RayTracingShaderFileId, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "raytrace", Path = "Assets/Data/R.raytrace" }));
            // Non-TextureImporter texture (e.g. IHV .dds/.ktx cubemap or unavailable importer) returns 0 rather than guessing Texture2DFileId.
            Assert.Equal(0L, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "texture", Path = "Assets/Data/Sky.dds" }));
            Assert.Equal(0L, AssetDatabaseRuntime.UnloadedMainFileId(new AssetDatabaseRuntime.AssetInfo { Kind = "prefab", Path = "Assets/Data/Prefab.prefab" }));

            // End-to-end unloaded reservation via GetMainAssetInstanceID: reserves without loading,
            // answers IsMainAsset/IsNativeAsset/LazyLoadReference, and reuses the exact same ID on load.
            const string guidNative = "1000000000000000000000000000000a";
            const string guidPrefab = "1000000000000000000000000000000b";
            var prevInfo = AssetDatabaseRuntime.InfoOverride;
            var prevExists = AssetDatabaseRuntime.AssetExistsOverride;
            var shader = ShaderUtil.CreateShaderAsset("Shader \"Test/Reserve\" { SubShader { Pass {} } }", false);
            var loadedMat = new Material(shader) { name = "Native", IsPersistentAsset = true };
            AssetDatabaseRuntime.InfoOverride = g =>
            {
                if (string.Equals(g, guidNative, StringComparison.OrdinalIgnoreCase))
                    return new AssetDatabaseRuntime.AssetInfo { Guid = guidNative, Path = "Assets/Data/Native.mat", Kind = "yaml", MainFileId = 2100000L };
                if (string.Equals(g, guidPrefab, StringComparison.OrdinalIgnoreCase))
                    return new AssetDatabaseRuntime.AssetInfo { Guid = guidPrefab, Path = "Assets/Data/Prefab.prefab", Kind = "prefab" };
                return null;
            };
            AssetDatabaseRuntime.AssetExistsOverride = g =>
                string.Equals(g, guidNative, StringComparison.OrdinalIgnoreCase);

            try
            {
                Assert.False(AssetDatabase.IsMainAssetAtPathLoaded("Assets/Data/Native.mat"));
                int reservedId = AssetDatabase.GetMainAssetInstanceID("Assets/Data/Native.mat");
                Assert.NotEqual(0, reservedId);
                Assert.Equal(reservedId, AssetDatabase.GetMainAssetInstanceID("Assets/Data/Native.mat"));
                Assert.False(AssetDatabase.IsMainAssetAtPathLoaded("Assets/Data/Native.mat"));
                Assert.True(AssetDatabase.IsMainAsset(reservedId));
                Assert.False(AssetDatabase.IsSubAsset(reservedId));
                Assert.True(AssetDatabase.IsNativeAsset(reservedId));
                Assert.False(AssetDatabase.IsForeignAsset(reservedId));
                Assert.True(AssetDatabase.TryGetGUIDAndLocalFileIdentifier(new LazyLoadReference<Material> { instanceID = reservedId }, out var outGuid, out var outLocal));
                Assert.Equal(guidNative, outGuid);
                Assert.Equal(2100000L, outLocal);

                // Subsequent load reuses the exact reserved instance ID.
                var file = new LoadedFile { Guid = guidNative, Path = "Assets/Data/Native.mat", MainObject = loadedMat };
                file.Objects[2100000L] = loadedMat;
                AssetDatabaseRuntime.AddLoaded(file);
                Assert.Equal(reservedId, loadedMat.GetInstanceID());
                Assert.True(AssetDatabase.IsMainAssetAtPathLoaded("Assets/Data/Native.mat"));

                // Unreserved kind ("prefab") logs a loud Stubs.Ignored notice on fallback.
                int ignoredBefore = StubHits("UnityEditor.AssetDatabase.GetMainAssetInstanceID(prefab)");
                try { _ = AssetDatabase.GetMainAssetInstanceID("Assets/Data/Prefab.prefab"); }
                catch (Exception) { } // native not running for LoadDocuments in unit test
                Assert.Equal(ignoredBefore + 1, StubHits("UnityEditor.AssetDatabase.GetMainAssetInstanceID(prefab)"));
            }
            finally
            {
                AssetDatabaseRuntime.InfoOverride = prevInfo;
                AssetDatabaseRuntime.AssetExistsOverride = prevExists;
                AssetDatabaseRuntime.Invalidate(guidNative);
                AssetDatabaseRuntime.ForgetPersistentIds(guidNative);
                AssetDatabaseRuntime.Invalidate(guidPrefab);
                AssetDatabaseRuntime.ForgetPersistentIds(guidPrefab);
                Object.DestroyImmediate(loadedMat, true);
                Object.DestroyImmediate(shader, true);
            }
        }

        [Fact]
        public void RenamingAnUnloadedTextAssetUpdatesNameAndSourcePathWithoutReloading()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-rename-unloaded-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
            const string guid = "c0de1234000000000000000000000001";
            string fileA = Path.Combine(tempDir, "Assets", "A.txt");
            string fileB = Path.Combine(tempDir, "Assets", "B.txt");
            File.WriteAllText(fileA, "body-content");
            File.WriteAllText(fileB, "body-content");
            File.WriteAllText(fileB + ".meta", $"fileFormatVersion: 2\nguid: {guid}\nTextScriptImporter:\n  externalObjects: {{}}\n  userData: \n  assetBundleName: \n  assetBundleVariant: \n");

            var prevRoot = ProjectInfo.ProjectPath;
            var textAsset = new TextAsset(fileA, "A", 12) { IsPersistentAsset = true };
            var loaded = new LoadedFile { Guid = guid, Path = "Assets/A.txt", MainObject = textAsset };
            loaded.Objects[AssetImporters.TextAssetFileId] = textAsset;
            AssetDatabaseRuntime.AddLoaded(loaded);
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                Resources.UnloadAsset(textAsset);
                Assert.True(textAsset.Unloaded);
                Assert.False(AssetDatabaseRuntime.IsMainLoaded(guid));

                // Relocate source file (as MoveAsset does) and rename main object.
                loaded.Path = "Assets/B.txt";
                textAsset.RelocateSourceFile(fileB);
                File.Delete(fileA);
                AssetDatabase.RenameMainObject("Assets/B.txt", "Assets/A.txt");

                // Name updated and asset stayed unloaded; subsequent access reads relocated file.
                Assert.Equal("B", textAsset.name);
                Assert.True(textAsset.Unloaded);
                Assert.False(AssetDatabaseRuntime.IsMainLoaded(guid));
                Assert.Equal("body-content", textAsset.text);
                Assert.False(textAsset.Unloaded);
            }
            finally
            {
                ProjectInfo.ProjectPath = prevRoot;
                AssetDatabaseRuntime.Invalidate(guid);
                AssetDatabaseRuntime.ForgetPersistentIds(guid);
                Object.DestroyImmediate(textAsset, true);
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }
    }
}
