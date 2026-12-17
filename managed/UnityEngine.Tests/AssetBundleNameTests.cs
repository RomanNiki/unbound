using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>How a bundle's asset names are looked up (tests/projects/bundlenames): the stored
    /// names compared exactly after backslashes read as '/' and, when the bundle's m_PathFlags say
    /// its names are lower case, the query lower-cased; file names only for a query without '/'.</summary>
    public class AssetBundleNameTests
    {
        static AssetBundle Bundle(int flags, params string[] names)
        {
            var bundle = new AssetBundle { m_PathFlags = flags };
            foreach (var name in names) bundle.m_Container.Add((name, 0, 0, 0));
            return bundle;
        }

        [Fact]
        public void CaseKeepingNamesMatchOnlyAsStored()
        {
            var bundle = Bundle(0, "Assets/Mixed/RoomsData.asset");
            Assert.True(bundle.Contains("Assets/Mixed/RoomsData.asset"));
            Assert.True(bundle.Contains("Assets\\Mixed\\RoomsData.asset"));
            Assert.False(bundle.Contains("assets/mixed/roomsdata.asset"));
            Assert.False(bundle.Contains("RoomsData"));
            Assert.False(bundle.Contains("RoomsData.asset"));
        }

        [Fact]
        public void LowerCaseNamesTakeAnyCaseAndFileNames()
        {
            var bundle = Bundle(7, "assets/bundled/data.asset");
            Assert.True(bundle.Contains("ASSETS/Bundled/Data.asset"));
            Assert.True(bundle.Contains("Data"));
            Assert.True(bundle.Contains("DATA.ASSET"));
            // A partial path is no file name.
            Assert.False(bundle.Contains("bundled/data.asset"));
            Assert.False(bundle.Contains("/data.asset"));
        }

        [Fact]
        public void FileNameLookupsFollowTheirFlags()
        {
            Assert.False(Bundle(6, "assets/a/data.asset").Contains("data"));
            Assert.True(Bundle(6, "assets/a/data.asset").Contains("data.asset"));
            Assert.True(Bundle(5, "assets/a/data.asset").Contains("data"));
            Assert.False(Bundle(5, "assets/a/data.asset").Contains("data.asset"));
            // Unbound's choice, not measured: without lower case, file names compare as stored too.
            var mixed = Bundle(3, "Assets/A/RoomsData.asset");
            Assert.True(mixed.Contains("RoomsData"));
            Assert.False(mixed.Contains("roomsdata"));
        }

        [Fact]
        public void AnExactNameWinsOverFileNames()
        {
            // Unbound's choice, not measured: "data" is both a stored name and another entry's file
            // name; the stored name is looked up first, so only that entry is found.
            var bundle = Bundle(7, "data", "assets/a/data.asset");
            Assert.Single(bundle.Lookup("data"));
            Assert.Empty(bundle.Lookup("x"));
        }

        [Fact]
        public void ABundleWithoutTheFieldTakesEveryLookup()
        {
            // Unbound's choice for older bundles without m_PathFlags, not measured.
            var bundle = new AssetBundle();
            bundle.m_Container.Add(("assets/a/data.asset", 0, 0, 0));
            Assert.True(bundle.Contains("Data"));
            Assert.True(bundle.Contains("Assets/A/Data.asset"));
        }

        [Fact]
        public void OnlyAsciiLettersAreLowerCased()
        {
            // As measured for a stored "assets/bundled/Ünïcode.txt".
            Assert.True(Bundle(7, "assets/a/Über.asset").Contains("ASSETS/A/Über.asset"));
            Assert.False(Bundle(7, "assets/a/über.asset").Contains("assets/a/Über.asset"));
        }

        [Fact]
        public void StreamedSceneBundlePopulatesScenesFromSceneHashesAndLegacyBuildPlayerFiles()
        {
            using var doc = System.Text.Json.JsonDocument.Parse("""
                {
                  "m_Name": "scenes.bundle",
                  "m_IsStreamedSceneAssetBundle": true,
                  "m_SceneHashes": [
                    { "first": "b81dd5395b3815e4cad884247cd0adc1", "second": "CAB-227398a6627faa06d4ff47ef321aef97" }
                  ]
                }
                """);
            var body = Unbound.Runtime.YNode.FromJson(doc.RootElement);

            var sbpBundle = new AssetBundle { m_NativeId = 42 };
            sbpBundle.m_Files.Add("CAB-227398a6627faa06d4ff47ef321aef97.sharedAssets");
            sbpBundle.m_Files.Add("CAB-227398a6627faa06d4ff47ef321aef97");
            sbpBundle.ReadContentsDocument(body);
            sbpBundle.PopulateStreamedScenes();

            Assert.True(sbpBundle.isStreamedSceneAssetBundle);
            Assert.Equal(new[] { "b81dd5395b3815e4cad884247cd0adc1" }, sbpBundle.GetAllScenePaths());
            Assert.Single(sbpBundle.m_Scenes);
            Assert.Equal("bundle:42/CAB-227398a6627faa06d4ff47ef321aef97", sbpBundle.m_Scenes[0].Key);

            // Legacy BuildPipeline bundle without m_SceneHashes continues to map BuildPlayer-<Scene>.
            var legacyBundle = new AssetBundle { m_NativeId = 7, m_IsStreamedScene = true };
            legacyBundle.m_Files.Add("BuildPlayer-Level1.sharedAssets");
            legacyBundle.m_Files.Add("BuildPlayer-Level1");
            legacyBundle.m_Container.Add(("assets/scenes/level1.unity", 0, 0, 0));
            legacyBundle.PopulateStreamedScenes();

            Assert.Equal(new[] { "assets/scenes/level1.unity" }, legacyBundle.GetAllScenePaths());
            Assert.Equal("bundle:7/BuildPlayer-Level1", legacyBundle.m_Scenes[0].Key);
        }

        [Fact]
        public void BundleFilesLoadRequestsSelectiveClosureWithInvariantNegativeIdsAndSingleFallback()
        {
            var prevLoader = Unbound.Runtime.Native.DocumentLoaderOverride;
            var prevCulture = System.Globalization.CultureInfo.CurrentCulture;
            var bundle = new AssetBundle { m_NativeId = 9001 };
            const string file = "CAB-closure-test";
            const string guid = "bundle:" + file;
            var requestedKeys = new System.Collections.Generic.List<string>();

            static Unbound.Runtime.YDocument MakeMaterialDoc(long fileId, string name)
            {
                using var doc = System.Text.Json.JsonDocument.Parse(
                    $"{{\"m_Name\":\"{name}\"}}");
                return new Unbound.Runtime.YDocument
                {
                    ClassId = 21,
                    FileId = fileId,
                    TypeName = "Material",
                    Body = Unbound.Runtime.YNode.FromJson(doc.RootElement),
                };
            }

            try
            {
                // Locale with Unicode minus U+2212 verifies negative path_id formatting stays ASCII '-'.
                var unicodeMinus = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
                unicodeMinus.NumberFormat.NegativeSign = "\u2212";
                System.Globalization.CultureInfo.CurrentCulture = unicodeMinus;

                Unbound.Runtime.BundleFiles.Register(bundle, file);
                Unbound.Runtime.Native.DocumentLoaderOverride = key =>
                {
                    requestedKeys.Add(key);
                    if (key == "bundle:closure:9001/CAB-closure-test#-101")
                        return new System.Collections.Generic.List<Unbound.Runtime.YDocument> { MakeMaterialDoc(-101, "MatA") };
                    if (key == "bundle:closure:9001/CAB-closure-test#202")
                        return new System.Collections.Generic.List<Unbound.Runtime.YDocument> { MakeMaterialDoc(202, "MatB") };
                    throw new System.InvalidOperationException($"unexpected full decode key: {key}");
                };

                var matA = Unbound.Runtime.BundleFiles.Load(guid, -101);
                Assert.NotNull(matA);
                Assert.Equal("MatA", matA.name);
                // Second lookup of the same ID hits the loaded cache with zero native calls.
                Assert.Same(matA, Unbound.Runtime.BundleFiles.Load(guid, -101));

                var matB = Unbound.Runtime.BundleFiles.Load(guid, 202);
                Assert.NotNull(matB);
                Assert.Equal("MatB", matB.name);

                Assert.Equal(
                    new[] { "bundle:closure:9001/CAB-closure-test#-101", "bundle:closure:9001/CAB-closure-test#202" },
                    requestedKeys);
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = prevCulture;
                Unbound.Runtime.Native.DocumentLoaderOverride = prevLoader;
                Unbound.Runtime.BundleFiles.Unregister(file, true);
            }

            // Fallback control: when closure is unsupported, LoadSubset falls back to full once and
            // the subsequent Load hits the loaded cache without repeating the failing closure call.
            const string fallbackFile = "CAB-closure-fallback";
            const string fallbackGuid = "bundle:" + fallbackFile;
            var fallbackKeys = new System.Collections.Generic.List<string>();
            var fallbackBundle = new AssetBundle { m_NativeId = 9002 };
            try
            {
                Unbound.Runtime.BundleFiles.Register(fallbackBundle, fallbackFile);
                Unbound.Runtime.Native.DocumentLoaderOverride = key =>
                {
                    fallbackKeys.Add(key);
                    if (key.StartsWith("bundle:closure:", System.StringComparison.Ordinal))
                        throw new System.InvalidOperationException("closure unsupported");
                    if (key == "bundle:9002/CAB-closure-fallback")
                        return new System.Collections.Generic.List<Unbound.Runtime.YDocument> { MakeMaterialDoc(303, "MatFallback") };
                    throw new System.InvalidOperationException($"unexpected key: {key}");
                };

                Unbound.Runtime.BundleFiles.LoadSubset(fallbackGuid, new System.Collections.Generic.List<long> { 303 });
                var loaded = Unbound.Runtime.BundleFiles.Load(fallbackGuid, 303);
                Assert.NotNull(loaded);
                Assert.Equal("MatFallback", loaded.name);
                Assert.Equal(
                    new[] { "bundle:closure:9002/CAB-closure-fallback#303", "bundle:9002/CAB-closure-fallback" },
                    fallbackKeys);
            }
            finally
            {
                Unbound.Runtime.Native.DocumentLoaderOverride = prevLoader;
                Unbound.Runtime.BundleFiles.Unregister(fallbackFile, true);
            }
        }
    }
}
