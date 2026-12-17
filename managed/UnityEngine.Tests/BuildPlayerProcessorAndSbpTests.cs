using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Content;
using UnityEditor.Build.Player;
using UnityEditor.Modules;
using UnityEngine;
using Xunit;

namespace Unbound.Tests
{
    [Collection("Serial")]
    public class BuildPlayerProcessorAndSbpTests
    {
        static readonly List<string> s_Order = new();
        static readonly List<bool> s_PrepareIsBuildingObserved = new();
        static readonly List<UnityEditor.Build.Reporting.BuildResult> s_PrepareRecursiveResults = new();
        static bool s_AttemptRecursiveBuildInPrepare;

        sealed class LateProcessor : BuildPlayerProcessor
        {
            public override int callbackOrder => 10;

            public override void PrepareForBuild(BuildPlayerContext buildPlayerContext)
            {
                s_Order.Add("late:10");
                s_PrepareIsBuildingObserved.Add(BuildPipeline.isBuildingPlayer);
                Assert.Same(buildPlayerContext, BuildPlayerContext.ActiveInstance);
                if (s_AttemptRecursiveBuildInPrepare)
                {
                    s_PrepareRecursiveResults.Add(
                        BuildPipeline.BuildPlayer(buildPlayerContext.BuildPlayerOptions).summary.result);
                }
                buildPlayerContext.AddAdditionalPathToStreamingAssets("/tmp/late-src", "aa/late");
            }
        }

        sealed class EarlyProcessor : BuildPlayerProcessor
        {
            public override int callbackOrder => -2;

            public override void PrepareForBuild(BuildPlayerContext buildPlayerContext)
            {
                s_Order.Add("early:-2");
                s_PrepareIsBuildingObserved.Add(BuildPipeline.isBuildingPlayer);
                Assert.Same(buildPlayerContext, BuildPlayerContext.ActiveInstance);
                buildPlayerContext.AddAdditionalPathToStreamingAssets("/tmp/early-src", "aa");
            }
        }

        [Fact]
        public void BuildPlayerProcessor_DiscoversOrdersAndCollectsAdditionalStreamingAssets()
        {
            s_Order.Clear();
            s_PrepareIsBuildingObserved.Clear();
            s_PrepareRecursiveResults.Clear();
            s_AttemptRecursiveBuildInPrepare = false;
            var assemblies = new[] { typeof(BuildPlayerProcessorAndSbpTests).Assembly };

            var discovered = BuildCallbackPipeline.Discover(assemblies);
            Assert.True(discovered.PreprocessCount >= 2);

            var options = new BuildPlayerOptions
            {
                target = BuildTarget.StandaloneOSX,
                targetGroup = BuildTargetGroup.Standalone,
                locationPathName = "/tmp/Test.app",
            };
            Assert.Null(BuildPlayerContext.ActiveInstance);
            var invoked = BuildCallbackPipeline.RunBuildPlayerProcessors(assemblies, options, out var additional);
            Assert.Null(BuildPlayerContext.ActiveInstance);

            Assert.Contains(typeof(EarlyProcessor).FullName, invoked);
            Assert.Contains(typeof(LateProcessor).FullName, invoked);
            Assert.True(s_Order.IndexOf("early:-2") < s_Order.IndexOf("late:10"));
            Assert.All(s_PrepareIsBuildingObserved, v => Assert.False(v));

            Assert.Equal(2, additional.Count);
            Assert.Equal("/tmp/early-src", additional[0].SourcePath);
            Assert.Equal("aa", additional[0].TargetRelativePath);
            Assert.Equal("/tmp/late-src", additional[1].SourcePath);
            Assert.Equal("aa/late", additional[1].TargetRelativePath);
        }

        [Fact]
        public void BuildPlayerProcessor_SeesIsBuildingPlayerFalseDuringBuildPlayerAndBlocksRecursion()
        {
            var prevNative = BuildPipeline.s_NativeBuildPlayer;
            s_Order.Clear();
            s_PrepareIsBuildingObserved.Clear();
            s_PrepareRecursiveResults.Clear();
            s_AttemptRecursiveBuildInPrepare = true;

            bool isBuildingBeforePrepare = false;
            bool isBuildingAfterPrepare = false;
            try
            {
                var assemblies = new[] { typeof(BuildPlayerProcessorAndSbpTests).Assembly };
                BuildPipeline.s_NativeBuildPlayer = opts =>
                {
                    isBuildingBeforePrepare = BuildPipeline.isBuildingPlayer;
                    BuildCallbackPipeline.RunBuildPlayerProcessors(assemblies, opts, out _);
                    isBuildingAfterPrepare = BuildPipeline.isBuildingPlayer;
                    return UnityEditor.Build.Reporting.BuildReport.Create(
                        UnityEditor.Build.Reporting.BuildSummary.Create(
                            platform: opts.target,
                            platformGroup: opts.targetGroup,
                            outputPath: opts.locationPathName ?? string.Empty,
                            options: opts.options,
                            result: UnityEditor.Build.Reporting.BuildResult.Succeeded,
                            totalSize: 0,
                            totalTime: TimeSpan.FromMilliseconds(1),
                            startedAt: DateTime.UtcNow),
                        Array.Empty<UnityEditor.Build.Reporting.BuildFile>());
                };

                var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
                {
                    target = BuildTarget.Android,
                    targetGroup = BuildTargetGroup.Android,
                    locationPathName = "/tmp/TestPrepare.apk",
                    scenes = new[] { "Assets/Scenes/Main.unity" },
                });

                Assert.Equal(UnityEditor.Build.Reporting.BuildResult.Succeeded, report.summary.result);
                Assert.True(isBuildingBeforePrepare);
                Assert.True(isBuildingAfterPrepare);
                Assert.False(BuildPipeline.isBuildingPlayer);
                Assert.Equal(2, s_PrepareIsBuildingObserved.Count);
                Assert.All(s_PrepareIsBuildingObserved, v => Assert.False(v));
                Assert.Single(s_PrepareRecursiveResults);
                Assert.Equal(UnityEditor.Build.Reporting.BuildResult.Failed, s_PrepareRecursiveResults[0]);
            }
            finally
            {
                s_AttemptRecursiveBuildInPrepare = false;
                BuildPipeline.s_NativeBuildPlayer = prevNative;
            }
        }

        [Fact]
        public void ModuleManager_ReportsEnabledBuildButtonForSupportedTargets()
        {
            foreach (var target in new[]
            {
                BuildTarget.Android,
                BuildTarget.iOS,
                BuildTarget.StandaloneOSX,
                BuildTarget.StandaloneLinux64,
                BuildTarget.StandaloneWindows64,
            })
            {
                string targetStr = ModuleManager.GetTargetStringFrom(target);
                Assert.False(string.IsNullOrEmpty(targetStr));
                var ext = ModuleManager.GetBuildWindowExtension(targetStr);
                Assert.NotNull(ext);
                Assert.True(ext.EnabledBuildButton());
            }
        }

        [Fact]
        public void BuildReferenceMap_And_BuildUsageTagSet_RoundTripAndFilter()
        {
            var idA = ObjectIdentifier.Of("11111111111111111111111111111111", 11400000, FileType.SerializedAssetType);
            var idB = ObjectIdentifier.Of("22222222222222222222222222222222", 21300000, FileType.MetaAssetType);

            using var refMap = new BuildReferenceMap();
            refMap.AddMapping("CAB-a", 10, idA);
            refMap.AddMapping("CAB-a", 20, idA, overwrite: false);
            refMap.AddMapping("CAB-b", 30, idB);

            Assert.Equal(("CAB-a", 10L), refMap.Entries[idA]);
            refMap.AddMapping("CAB-a", 99, idA, overwrite: true);
            Assert.Equal(("CAB-a", 99L), refMap.Entries[idA]);

            var hashBefore = refMap.GetHash128();
            Assert.True(hashBefore.isValid);
            var bin = refMap.SerializeToBinary();
            using var refMapCopy = new BuildReferenceMap();
            refMapCopy.DeserializeFromBinary(bin);
            Assert.Equal(hashBefore, refMapCopy.GetHash128());
            Assert.Equal(("CAB-b", 30L), refMapCopy.Entries[idB]);

            refMapCopy.FilterToSubset(new[] { idA });
            Assert.Single(refMapCopy.Entries);
            Assert.True(refMapCopy.Entries.ContainsKey(idA));

            using var tagsA = new BuildUsageTagSet();
            tagsA.AddObject(idA);
            using var tagsB = new BuildUsageTagSet();
            tagsB.AddObject(idB);
            tagsA.UnionWith(tagsB);
            Assert.Equal(2, tagsA.GetObjectIdentifiers().Length);

            var tagsHash = tagsA.GetHash128();
            using var tagsCopy = new BuildUsageTagSet();
            tagsCopy.DeserializeFromBinary(tagsA.SerializeToBinary());
            Assert.Equal(tagsHash, tagsCopy.GetHash128());
            Assert.Equal(tagsA, tagsCopy);

            tagsCopy.FilterToSubset(new[] { idB });
            Assert.Single(tagsCopy.GetObjectIdentifiers());
            Assert.Equal(idB, tagsCopy.GetObjectIdentifiers()[0]);
        }

        [Fact]
        public void ContentBuildInterface_GetTypeForObjectsAndGetTypesForObject_PreserveInvariants()
        {
            var missingA = ObjectIdentifier.Of("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 11400000, FileType.SerializedAssetType);
            var missingB = ObjectIdentifier.Of("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", 2800000, FileType.MetaAssetType);

            // GetTypeForObjects must return a 1:1 array matching objectIDs length (never shorter/longer).
            var types = ContentBuildInterface.GetTypeForObjects(new[] { missingA, missingB });
            Assert.Equal(2, types.Length);
            Assert.All(types, t => Assert.NotNull(t));

            // GetTypesForObject must never return an empty array (SBP indexes types[0] unconditionally).
            var singleTypes = ContentBuildInterface.GetTypesForObject(missingA);
            Assert.NotNull(singleTypes);
            Assert.NotEmpty(singleTypes);
            Assert.NotNull(singleTypes[0]);
        }

        [Fact]
        public void ContentBuildInterface_CalculatePlayerDependenciesForScene_ExtractsGuids()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-sbp-scene-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            string scenePath = Path.Combine(tempDir, "Demo.unity");
            File.WriteAllText(
                scenePath,
                "%YAML 1.1\n" +
                "--- !u!114 &12345\n" +
                "MonoBehaviour:\n" +
                "  m_Script: {fileID: 11500000, guid: 0123456789abcdef0123456789abcdef, type: 3}\n" +
                "  m_Ref: {fileID: 2800000, guid: fedcba9876543210fedcba9876543210, type: 3}\n");

            try
            {
                var info = ContentBuildInterface.CalculatePlayerDependenciesForScene(
                    scenePath,
                    new BuildSettings { target = BuildTarget.Android, group = BuildTargetGroup.Android },
                    new BuildUsageTagSet());
                Assert.Equal(scenePath, info.scene);
                Assert.True(info.referencedObjects.Count >= 2);
                Assert.Contains(info.referencedObjects, id => id.guid.ToString() == "0123456789abcdef0123456789abcdef");
                Assert.Contains(info.referencedObjects, id => id.guid.ToString() == "fedcba9876543210fedcba9876543210");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
        }

        [Fact]
        public void ContentBuildInterface_MissingReferencesModeAndCacheRecovery_Work()
        {
            const string rootGuid = "11111111111111111111111111111111";
            const string validGuid = "22222222222222222222222222222222";
            const string missingGuid = "33333333333333333333333333333333";
            const string flakyGuid = "44444444444444444444444444444444";

            int flakyCalls = 0;
            var prevOverride = Unbound.Runtime.Native.CallOverride;
            ContentBuildInterface.ClearInspectCache();
            try
            {
                Unbound.Runtime.Native.CallOverride = (method, payload) =>
                {
                    if (method != "content-build-inspect-asset") return "{}";
                    if (payload.Contains(rootGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        return $"{{\"guid\":\"{rootGuid}\",\"fileType\":2," +
                               "\"objects\":[{\"localId\":11400000,\"classId\":114,\"isMain\":true,\"isRepresentation\":true}]," +
                               $"\"references\":[{{\"sourceLocalId\":11400000,\"targetGuid\":\"{validGuid}\",\"targetLocalId\":2800000,\"refType\":3}}," +
                               $"{{\"sourceLocalId\":11400000,\"targetGuid\":\"{missingGuid}\",\"targetLocalId\":2800000,\"refType\":3}}]}}";
                    }
                    if (payload.Contains(validGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        return $"{{\"guid\":\"{validGuid}\",\"fileType\":3," +
                               "\"objects\":[{\"localId\":2800000,\"classId\":28,\"isMain\":true,\"isRepresentation\":true}],\"references\":[]}";
                    }
                    if (payload.Contains(missingGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        return $"{{\"guid\":\"{missingGuid}\",\"fileType\":0,\"objects\":[],\"references\":[]}}";
                    }
                    if (payload.Contains(flakyGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        flakyCalls++;
                        if (flakyCalls == 1) throw new InvalidOperationException("transient inspect failure");
                        return $"{{\"guid\":\"{flakyGuid}\",\"fileType\":3," +
                               "\"objects\":[{\"localId\":2800000,\"classId\":28,\"isMain\":true,\"isRepresentation\":true}],\"references\":[]}";
                    }
                    return "{}";
                };

                var rootId = ObjectIdentifier.Of(rootGuid, 11400000, FileType.SerializedAssetType);
                var missingDeps = ContentBuildInterface.GetPlayerDependenciesForObjects(
                    new[] { rootId },
                    BuildTarget.Android,
                    null,
                    DependencyType.MissingReferences);
                Assert.Single(missingDeps);
                Assert.Equal(missingGuid, missingDeps[0].guid.ToString());

                var validDeps = ContentBuildInterface.GetPlayerDependenciesForObjects(
                    new[] { rootId },
                    BuildTarget.Android,
                    null,
                    DependencyType.ValidReferences);
                Assert.Single(validDeps);
                Assert.Equal(validGuid, validDeps[0].guid.ToString());

                // Failed inspect must not be cached permanently: second call recovers.
                var flakyId = ObjectIdentifier.Of(flakyGuid, 2800000, FileType.MetaAssetType);
                _ = ContentBuildInterface.GetTypeForObject(flakyId);
                var recovered = ContentBuildInterface.GetTypeForObject(flakyId);
                Assert.Equal(typeof(Texture2D), recovered);
                Assert.Equal(2, flakyCalls);

                // .brush and .preset must classify as SerializedAssetType matching Rust inspect_asset.
                Assert.True(ObjectIdentifier.IsSerializedFile("Assets/My.brush"));
                Assert.True(ObjectIdentifier.IsSerializedFile("Assets/My.preset"));
                Assert.False(ObjectIdentifier.IsSerializedFile("Assets/My.png"));
            }
            finally
            {
                Unbound.Runtime.Native.CallOverride = prevOverride;
                ContentBuildInterface.ClearInspectCache();
            }
        }

        [Fact]
        public void SbpDataTypes_DefaultState_MatchesUnity6000()
        {
            var abi = new AssetBundleInfo();
            Assert.Null(abi.bundleName);
            Assert.Null(abi.bundleAssets);

            var ali = new AssetLoadInfo();
            Assert.Null(ali.address);
            Assert.Null(ali.includedObjects);
            Assert.Null(ali.referencedObjects);

            var sbi = new SceneBundleInfo();
            Assert.Null(sbi.bundleName);
            Assert.Null(sbi.bundleScenes);

            var sli = new SceneLoadInfo();
            Assert.Null(sli.address);
            Assert.Null(sli.internalName);

            var pi = new PreloadInfo();
            Assert.Null(pi.preloadObjects);

            var wc = new WriteCommand();
            Assert.Null(wc.fileName);
            Assert.Null(wc.internalName);
            Assert.Null(wc.serializeObjects);

            var wr = default(WriteResult);
            Assert.Throws<ArgumentNullException>(() => wr.serializedObjects);
            Assert.Throws<ArgumentNullException>(() => wr.resourceFiles);
            Assert.Throws<ArgumentNullException>(() => wr.includedTypes);
            Assert.Throws<ArgumentNullException>(() => wr.includedSerializeReferenceFQN);
            Assert.Throws<ArgumentNullException>(() => wr.externalFileReferences);

            var sdi = default(SceneDependencyInfo);
            Assert.Throws<ArgumentNullException>(() => sdi.referencedObjects);
            Assert.Throws<ArgumentNullException>(() => sdi.includedTypes);

            var gdi = default(GameManagerDependencyInfo);
            Assert.Throws<ArgumentNullException>(() => gdi.managerObjects);
            Assert.Throws<ArgumentNullException>(() => gdi.referencedObjects);
            Assert.Throws<ArgumentNullException>(() => gdi.includedTypes);

            var scr = default(ScriptCompilationResult);
            Assert.Throws<ArgumentNullException>(() => scr.assemblies);
            Assert.Null(scr.typeDB);
        }

        [Fact]
        public void ContentBuildInterface_OrdersPrefabRootMainFirstAndFiltersBundleContainerToRepresentations()
        {
            const string prefabGuid = "6268b6cbe07e0c04989ed591f881df90";
            const long negativeMonoId = -5031255090199761596L;
            const long childCameraGoId = 904892045780563412L;
            const long rootPrefabGoId = 5015444901131381898L;

            var prevOverride = Unbound.Runtime.Native.CallOverride;
            string capturedWriteReq = null;
            try
            {
                ContentBuildInterface.ClearInspectCache();
                Unbound.Runtime.Native.CallOverride = (method, req) =>
                {
                    if (method == "content-build-inspect-asset")
                    {
                        return "{"
                            + $"\"guid\":\"{prefabGuid}\","
                            + "\"fileType\":2,"
                            + "\"objects\":["
                            + $"{{\"localId\":{childCameraGoId},\"classId\":1,\"isMain\":false,\"isRepresentation\":false}},"
                            + $"{{\"localId\":{negativeMonoId},\"classId\":114,\"isMain\":false,\"isRepresentation\":false}},"
                            + $"{{\"localId\":{rootPrefabGoId},\"classId\":1,\"isMain\":true,\"isRepresentation\":true}}"
                            + "],"
                            + "\"references\":[]"
                            + "}";
                    }
                    if (method == "content-build-write-serialized")
                    {
                        capturedWriteReq = req;
                        return "{\"serializedObjects\":[],\"resourceFiles\":[]}";
                    }
                    return "{}";
                };

                var guid = new GUID(prefabGuid);
                var allIds = ContentBuildInterface.GetPlayerObjectIdentifiersInAsset(guid, BuildTarget.Android);
                Assert.Equal(3, allIds.Length);
                // Main root GameObject must come first even when child GameObjects and MonoBehaviours have smaller/negative localIds.
                Assert.Equal(rootPrefabGoId, allIds[0].localIdentifierInFile);
                Assert.Equal(negativeMonoId, allIds[1].localIdentifierInFile);
                Assert.Equal(childCameraGoId, allIds[2].localIdentifierInFile);

                var reps = ContentBuildInterface.GetPlayerAssetRepresentations(guid, BuildTarget.Android);
                Assert.Single(reps);
                Assert.Equal(rootPrefabGoId, reps[0].localIdentifierInFile);

                var writeCmd = new WriteCommand
                {
                    fileName = "CAB-test",
                    internalName = "CAB-test",
                    serializeObjects = new List<SerializationInfo>
                    {
                        new SerializationInfo { serializationObject = allIds[1], serializationIndex = 10 },
                        new SerializationInfo { serializationObject = allIds[2], serializationIndex = 20 },
                        new SerializationInfo { serializationObject = allIds[0], serializationIndex = 30 },
                    },
                };
                var bundleInfo = new AssetBundleInfo
                {
                    bundleName = "prefab.bundle",
                    bundleAssets = new List<AssetLoadInfo>
                    {
                        new AssetLoadInfo
                        {
                            asset = guid,
                            address = prefabGuid,
                            includedObjects = new List<ObjectIdentifier>(allIds),
                            referencedObjects = new List<ObjectIdentifier>(),
                        },
                    },
                };
                using var refMap = new BuildReferenceMap();
                refMap.AddMapping("CAB-test", 10, allIds[1]);
                refMap.AddMapping("CAB-test", 20, allIds[2]);
                refMap.AddMapping("CAB-test", 30, allIds[0]);
                using var usageSet = new BuildUsageTagSet();

                ContentBuildInterface.WriteSerializedFile(
                    Path.GetTempPath(),
                    new WriteParameters
                    {
                        writeCommand = writeCmd,
                        settings = new BuildSettings { target = BuildTarget.Android, group = BuildTargetGroup.Android },
                        globalUsage = default,
                        usageSet = usageSet,
                        referenceMap = refMap,
                        bundleInfo = bundleInfo,
                    });

                Assert.NotNull(capturedWriteReq);
                using var doc = System.Text.Json.JsonDocument.Parse(capturedWriteReq);
                var assetEntry = doc.RootElement.GetProperty("bundleInfo").GetProperty("assets")[0];
                var inc = assetEntry.GetProperty("includedIndices");
                var pre = assetEntry.GetProperty("preloadIndices");
                // m_Container must only register the root GameObject representation (index 30), while m_PreloadTable keeps all 3 objects.
                Assert.Equal(1, inc.GetArrayLength());
                Assert.Equal(30L, inc[0].GetInt64());
                Assert.Equal(3, pre.GetArrayLength());
            }
            finally
            {
                ContentBuildInterface.ClearInspectCache();
                Unbound.Runtime.Native.CallOverride = prevOverride;
            }
        }

        static readonly List<bool> s_PreprocessIsBuildingObserved = new();
        static readonly List<bool> s_GradleIsBuildingObserved = new();
        static readonly List<bool> s_PostprocessIsBuildingObserved = new();

        sealed class BuildingFlagObserver :
            IPreprocessBuildWithReport,
            UnityEditor.Android.IPostGenerateGradleAndroidProject,
            IPostprocessBuildWithReport
        {
            public int callbackOrder => 0;

            public void OnPreprocessBuild(UnityEditor.Build.Reporting.BuildReport report) =>
                s_PreprocessIsBuildingObserved.Add(BuildPipeline.isBuildingPlayer);

            public void OnPostGenerateGradleAndroidProject(string path) =>
                s_GradleIsBuildingObserved.Add(BuildPipeline.isBuildingPlayer);

            public void OnPostprocessBuild(UnityEditor.Build.Reporting.BuildReport report) =>
                s_PostprocessIsBuildingObserved.Add(BuildPipeline.isBuildingPlayer);
        }

        [Fact]
        public void BuildCallbacks_SetIsBuildingPlayerTrueAndRestoreFalseOutsideBuildPlayer()
        {
            s_PreprocessIsBuildingObserved.Clear();
            s_GradleIsBuildingObserved.Clear();
            s_PostprocessIsBuildingObserved.Clear();
            s_PrepareIsBuildingObserved.Clear();
            s_PrepareRecursiveResults.Clear();
            s_AttemptRecursiveBuildInPrepare = true;

            var prevNative = BuildPipeline.s_NativeBuildPlayer;
            try
            {
                BuildPipeline.s_NativeBuildPlayer = opts => UnityEditor.Build.Reporting.BuildReport.Create(
                    UnityEditor.Build.Reporting.BuildSummary.Create(
                        platform: opts.target,
                        platformGroup: opts.targetGroup,
                        outputPath: opts.locationPathName ?? "",
                        options: opts.options,
                        result: UnityEditor.Build.Reporting.BuildResult.Succeeded,
                        totalSize: 0,
                        totalTime: TimeSpan.Zero,
                        startedAt: DateTime.UtcNow));

                Assert.False(BuildPipeline.isBuildingPlayer);
                var assemblies = new[] { typeof(BuildPlayerProcessorAndSbpTests).Assembly };
                var opts = new BuildPlayerOptions { target = BuildTarget.Android, targetGroup = BuildTargetGroup.Android };
                var report = UnityEditor.Build.Reporting.BuildReport.Create(
                    UnityEditor.Build.Reporting.BuildSummary.Create(
                        platform: BuildTarget.Android,
                        platformGroup: BuildTargetGroup.Android,
                        outputPath: "/tmp/out.apk",
                        options: BuildOptions.None,
                        result: UnityEditor.Build.Reporting.BuildResult.Succeeded,
                        totalSize: 0,
                        totalTime: TimeSpan.Zero,
                        startedAt: DateTime.UtcNow));

                // Direct RunBuildPlayerProcessors call (outside BuildPipeline.BuildPlayer) still clears isBuildingPlayer
                // and still blocks recursive BuildPipeline.BuildPlayer.
                BuildCallbackPipeline.RunBuildPlayerProcessors(assemblies, opts, out _);
                Assert.All(s_PrepareIsBuildingObserved, v => Assert.False(v));
                Assert.NotEmpty(s_PrepareRecursiveResults);
                Assert.All(s_PrepareRecursiveResults, r => Assert.Equal(UnityEditor.Build.Reporting.BuildResult.Failed, r));
                Assert.False(BuildPipeline.isBuildingPlayer);

                BuildCallbackPipeline.RunPreprocessBuild(assemblies, report);
                Assert.False(BuildPipeline.isBuildingPlayer);
                Assert.Single(s_PreprocessIsBuildingObserved);
                Assert.True(s_PreprocessIsBuildingObserved[0]);

                BuildCallbackPipeline.RunPostGenerateGradleAndroidProject(assemblies, "/tmp/gradle");
                Assert.False(BuildPipeline.isBuildingPlayer);
                Assert.Single(s_GradleIsBuildingObserved);
                Assert.True(s_GradleIsBuildingObserved[0]);

                BuildCallbackPipeline.RunPostprocessBuild(assemblies, report);
                Assert.False(BuildPipeline.isBuildingPlayer);
                Assert.Single(s_PostprocessIsBuildingObserved);
                Assert.True(s_PostprocessIsBuildingObserved[0]);
            }
            finally
            {
                s_AttemptRecursiveBuildInPrepare = false;
                BuildPipeline.s_NativeBuildPlayer = prevNative;
            }
        }

        [Fact]
        public void ContentBuildInterface_MultiRepresentationSerializedFileAndFallbackControls()
        {
            var prevOverride = Unbound.Runtime.Native.CallOverride;
            ContentBuildInterface.ClearInspectCache();
            try
            {
                const string atlasGuid = "b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b0";
                const string serializedGuid = "c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c0";
                const string uninspectedGuid = "d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d0";
                const string serializedPath = "Assets/Prefabs/Window.prefab";

                string capturedWriteReq = null;
                Unbound.Runtime.Native.CallOverride = (method, req) =>
                {
                    if (method == "content-build-inspect-asset")
                    {
                        if (req.Contains(atlasGuid, StringComparison.Ordinal))
                        {
                            return "{"
                                + $"\"guid\":\"{atlasGuid}\","
                                + "\"fileType\":3,"
                                + "\"objects\":["
                                + "{\"localId\":-500,\"classId\":213,\"isMain\":false,\"isRepresentation\":true},"
                                + "{\"localId\":21300002,\"classId\":213,\"isMain\":false,\"isRepresentation\":true},"
                                + "{\"localId\":2800000,\"classId\":28,\"isMain\":true,\"isRepresentation\":true},"
                                + "{\"localId\":11400000,\"classId\":114,\"isMain\":false,\"isRepresentation\":false}"
                                + "],"
                                + "\"references\":[]"
                                + "}";
                        }
                        if (req.Contains(serializedGuid, StringComparison.Ordinal) || req.Contains(serializedPath, StringComparison.Ordinal))
                        {
                            return "{"
                                + $"\"guid\":\"{serializedGuid}\","
                                + "\"fileType\":2,"
                                + "\"objects\":["
                                + "{\"localId\":100,\"classId\":1,\"isMain\":false,\"isRepresentation\":false},"
                                + "{\"localId\":900,\"classId\":1,\"isMain\":true,\"isRepresentation\":true}"
                                + "],"
                                + "\"references\":[]"
                                + "}";
                        }
                        return "{\"guid\":\"\",\"fileType\":0,\"objects\":[],\"references\":[]}";
                    }
                    if (method == "content-build-write-serialized")
                    {
                        capturedWriteReq = req;
                        return "{\"serializedObjects\":[],\"resourceFiles\":[]}";
                    }
                    return "{}";
                };

                // Control 1: Multi-representation asset (Texture2D main + Sprite sub-assets with smaller/negative localIds).
                var gAtlas = new GUID(atlasGuid);
                var atlasAll = ContentBuildInterface.GetPlayerObjectIdentifiersInAsset(gAtlas, BuildTarget.Android);
                var atlasReps = ContentBuildInterface.GetPlayerAssetRepresentations(gAtlas, BuildTarget.Android);
                Assert.Equal(3, atlasReps.Length);
                Assert.Equal(2800000L, atlasReps[0].localIdentifierInFile);
                Assert.Equal(-500L, atlasReps[1].localIdentifierInFile);
                Assert.Equal(21300002L, atlasReps[2].localIdentifierInFile);

                // Control 2: Serialized file identifiers with non-empty filePath still filter to main representation.
                var serAll = ContentBuildInterface.GetPlayerObjectIdentifiersInSerializedFile(serializedPath, BuildTarget.Android);
                Assert.Equal(2, serAll.Length);
                Assert.Equal(900L, serAll[0].localIdentifierInFile);
                Assert.Equal(serializedPath, serAll[0].filePath);

                // Control 3: Uninspected asset falls back to allIncludedIndices.
                var gFallback = new GUID(uninspectedGuid);
                var fbObj1 = ObjectIdentifier.Of(uninspectedGuid, 111, FileType.SerializedAssetType);
                var fbObj2 = ObjectIdentifier.Of(uninspectedGuid, 222, FileType.SerializedAssetType);

                var writeCmd = new WriteCommand
                {
                    fileName = "CAB-controls",
                    internalName = "CAB-controls",
                    serializeObjects = new List<SerializationInfo>
                    {
                        new SerializationInfo { serializationObject = atlasAll[0], serializationIndex = 101 }, // main Texture2D
                        new SerializationInfo { serializationObject = atlasAll[1], serializationIndex = 102 }, // Sprite -500
                        new SerializationInfo { serializationObject = atlasAll[2], serializationIndex = 103 }, // non-rep MonoBehaviour
                        new SerializationInfo { serializationObject = atlasAll[3], serializationIndex = 104 }, // Sprite 21300002
                        new SerializationInfo { serializationObject = serAll[0], serializationIndex = 201 },   // main GO (with filePath)
                        new SerializationInfo { serializationObject = serAll[1], serializationIndex = 202 },   // child GO (with filePath)
                        new SerializationInfo { serializationObject = fbObj1, serializationIndex = 301 },
                        new SerializationInfo { serializationObject = fbObj2, serializationIndex = 302 },
                    },
                };
                var bundleInfo = new AssetBundleInfo
                {
                    bundleName = "controls.bundle",
                    bundleAssets = new List<AssetLoadInfo>
                    {
                        new AssetLoadInfo
                        {
                            asset = gAtlas,
                            address = atlasGuid,
                            includedObjects = new List<ObjectIdentifier>(atlasAll),
                            referencedObjects = new List<ObjectIdentifier>(),
                        },
                        new AssetLoadInfo
                        {
                            asset = new GUID(serializedGuid),
                            address = serializedGuid,
                            includedObjects = new List<ObjectIdentifier>(serAll),
                            referencedObjects = new List<ObjectIdentifier>(),
                        },
                        new AssetLoadInfo
                        {
                            asset = gFallback,
                            address = uninspectedGuid,
                            includedObjects = new List<ObjectIdentifier> { fbObj1, fbObj2 },
                            referencedObjects = new List<ObjectIdentifier>(),
                        },
                    },
                };

                using var refMap = new BuildReferenceMap();
                foreach (var s in writeCmd.serializeObjects)
                    refMap.AddMapping("CAB-controls", s.serializationIndex, s.serializationObject);
                using var usageSet = new BuildUsageTagSet();

                ContentBuildInterface.WriteSerializedFile(
                    Path.GetTempPath(),
                    new WriteParameters
                    {
                        writeCommand = writeCmd,
                        settings = new BuildSettings { target = BuildTarget.Android, group = BuildTargetGroup.Android },
                        globalUsage = default,
                        usageSet = usageSet,
                        referenceMap = refMap,
                        bundleInfo = bundleInfo,
                    });

                Assert.NotNull(capturedWriteReq);
                using var doc = System.Text.Json.JsonDocument.Parse(capturedWriteReq);
                var assets = doc.RootElement.GetProperty("bundleInfo").GetProperty("assets");

                // Asset 0 (multi-rep atlas): main (101) + 2 sprites (102, 104), excluding non-rep (103).
                var atlasInc = assets[0].GetProperty("includedIndices");
                Assert.Equal(3, atlasInc.GetArrayLength());
                Assert.Equal(101L, atlasInc[0].GetInt64());
                Assert.Equal(102L, atlasInc[1].GetInt64());
                Assert.Equal(104L, atlasInc[2].GetInt64());
                Assert.Equal(4, assets[0].GetProperty("preloadIndices").GetArrayLength());

                // Asset 1 (serialized file with non-empty filePath): only main (201), preload keeps both (201, 202).
                var serInc = assets[1].GetProperty("includedIndices");
                Assert.Equal(1, serInc.GetArrayLength());
                Assert.Equal(201L, serInc[0].GetInt64());
                Assert.Equal(2, assets[1].GetProperty("preloadIndices").GetArrayLength());

                // Asset 2 (uninspected fallback): keeps both included objects (301, 302).
                var fbInc = assets[2].GetProperty("includedIndices");
                Assert.Equal(2, fbInc.GetArrayLength());
                Assert.Equal(301L, fbInc[0].GetInt64());
                Assert.Equal(302L, fbInc[1].GetInt64());
            }
            finally
            {
                ContentBuildInterface.ClearInspectCache();
                Unbound.Runtime.Native.CallOverride = prevOverride;
            }
        }

        [Fact]
        public void BuildCallbacksHost_Prepare_InstallsImageFilterForDeterministicCatalogMagic()
        {
            var prevFilter = Unbound.Runtime.GameDomain.ImageFilter;
            var prevVersion = Unbound.Runtime.GameDomain.ImageFilterVersion;
            var prevGenerated = new Dictionary<string, Func<byte[]>>(Unbound.Runtime.GameDomain.GeneratedAssemblies, StringComparer.Ordinal);
            var prevFacade = Unbound.MonoTypeNames.FacadeDir;
            var prevProjectPath = ProjectInfo.ProjectPath;
            var prevProjectRoot = ProjectInfo.ProjectRootPath;
            var prevAssetsPath = ProjectInfo.AssetsPath;
            var prevUnboundDir = ProjectInfo.UnboundDirectoryPath;
            var prevUnityVersion = ProjectInfo.UnityVersion;
            var prevBatchMode = Application.s_BatchMode;
            var prevPackedFinder = Resources.PackedFinder;
            var prevInfoOverride = Unbound.Runtime.AssetDatabaseRuntime.InfoOverride;
            var prevDocLoader = Unbound.Runtime.Native.DocumentLoaderOverride;
            var prevTarget = EditorUserBuildSettingsInfo.ActiveBuildTarget;
            var prevGroup = EditorUserBuildSettingsInfo.ActiveGroup;
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-cb-filter-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
            try
            {
                // Compile a small plugin assembly that evaluates string.GetHashCode() the way
                // Addressables 2.x ContentCatalogData computes its binary header magic.
                const string src = @"
public static class BuildCallbackCatalogMagicProbe
{
    public static int Magic() => ""ContentCatalogData"".GetHashCode();
}";
                var dllPath = Path.Combine(tempDir, "BuildCallbackCatalogMagicProbe.dll");
                var image = UnityEngine.Tests.WideFloatsTests.Emit(
                    UnityEngine.Tests.WideFloatsTests.Compilation(src, Microsoft.CodeAnalysis.OptimizationLevel.Release, "BuildCallbackCatalogMagicProbe")).Image;
                File.WriteAllBytes(dllPath, image);

                // Simulate a fresh `unbound build` process where Game.InstallImageFilter has not run yet.
                Unbound.Runtime.GameDomain.ImageFilter = null;
                Unbound.Runtime.GameDomain.ImageFilterVersion = "";

                var setup = new Unbound.Host.BuildCallbacksSetup
                {
                    Compilation = new Unbound.Compiler.CompileRequest { ProjectPath = tempDir },
                    Release = "6000.0.71f1",
                    FacadeDir = Path.Combine(tempDir, "facades"),
                    UnboundDir = Path.Combine(tempDir, "Library", "Unbound"),
                    WorkingDirectory = tempDir,
                    Platform = "Android",
                    DeferInitializeOnLoad = true,
                    ExtraPlugins = new List<string> { dllPath },
                };

                var resp = Unbound.Host.BuildCallbacksHost.Prepare(setup);
                Assert.Equal(0, resp.Failed);
                Assert.NotNull(Unbound.Runtime.GameDomain.ImageFilter);

                var loaded = Assert.Single(Unbound.Runtime.GameDomain.Assemblies(),
                    a => a.GetName().Name == "BuildCallbackCatalogMagicProbe");
                var probe = loaded.GetType("BuildCallbackCatalogMagicProbe");
                Assert.NotNull(probe);
                int magic = (int)probe!.GetMethod("Magic")!.Invoke(null, null)!;
                Assert.Equal(0x0de38942, magic);
                Assert.Equal(Unbound.MonoString.GetHashCode("ContentCatalogData"), magic);
            }
            finally
            {
                Unbound.Runtime.GameDomain.Load(Array.Empty<Unbound.Runtime.GameAssembly>(), null, collectible: false);
                Unbound.Runtime.GameDomain.ImageFilter = prevFilter;
                Unbound.Runtime.GameDomain.ImageFilterVersion = prevVersion;
                Unbound.Runtime.GameDomain.GeneratedAssemblies.Clear();
                foreach (var kv in prevGenerated)
                    Unbound.Runtime.GameDomain.GeneratedAssemblies[kv.Key] = kv.Value;
                Unbound.MonoTypeNames.FacadeDir = prevFacade;
                ProjectInfo.ProjectPath = prevProjectPath;
                ProjectInfo.ProjectRootPath = prevProjectRoot;
                ProjectInfo.AssetsPath = prevAssetsPath;
                ProjectInfo.UnboundDirectoryPath = prevUnboundDir;
                ProjectInfo.UnityVersion = prevUnityVersion;
                Application.s_BatchMode = prevBatchMode;
                Resources.PackedFinder = prevPackedFinder;
                Unbound.Runtime.AssetDatabaseRuntime.InfoOverride = prevInfoOverride;
                Unbound.Runtime.Native.DocumentLoaderOverride = prevDocLoader;
                EditorUserBuildSettingsInfo.ActiveBuildTarget = prevTarget;
                EditorUserBuildSettingsInfo.ActiveGroup = prevGroup;
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void ContentBuildInterface_GetTypeForObject_ResolvesGameObjectAndCoreClassIds()
        {
            var prevOverride = Unbound.Runtime.Native.CallOverride;
            const string prefabGuid = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            const string sceneGuid = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
            try
            {
                ContentBuildInterface.ClearInspectCache();
                Unbound.Runtime.Native.CallOverride = (method, req) =>
                {
                    if (method != "content-build-inspect-asset") return null;
                    if (req.Contains(prefabGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        return "{\"guid\":\"" + prefabGuid + "\",\"fileType\":2,\"objects\":[" +
                               "{\"localId\":100,\"classId\":1,\"isMain\":true,\"isRepresentation\":true}," +
                               "{\"localId\":200,\"classId\":4,\"isMain\":false,\"isRepresentation\":false}," +
                               "{\"localId\":300,\"classId\":224,\"isMain\":false,\"isRepresentation\":false}," +
                               "{\"localId\":400,\"classId\":142,\"isMain\":false,\"isRepresentation\":false}" +
                               "],\"references\":[]}";
                    }
                    if (req.Contains(sceneGuid, StringComparison.OrdinalIgnoreCase))
                    {
                        return "{\"guid\":\"" + sceneGuid + "\",\"fileType\":2,\"objects\":[" +
                               "{\"localId\":103200000,\"classId\":1032,\"isMain\":true,\"isRepresentation\":true}" +
                               "],\"references\":[]}";
                    }
                    return null;
                };

                var goId = new ObjectIdentifier { m_GUID = new GUID(prefabGuid), m_LocalIdentifierInFile = 100, m_FileType = FileType.MetaAssetType };
                var trId = new ObjectIdentifier { m_GUID = new GUID(prefabGuid), m_LocalIdentifierInFile = 200, m_FileType = FileType.MetaAssetType };
                var rtId = new ObjectIdentifier { m_GUID = new GUID(prefabGuid), m_LocalIdentifierInFile = 300, m_FileType = FileType.MetaAssetType };
                var abId = new ObjectIdentifier { m_GUID = new GUID(prefabGuid), m_LocalIdentifierInFile = 400, m_FileType = FileType.MetaAssetType };
                var scId = new ObjectIdentifier { m_GUID = new GUID(sceneGuid), m_LocalIdentifierInFile = 103200000, m_FileType = FileType.MetaAssetType };

                Assert.Equal(typeof(GameObject), ContentBuildInterface.GetTypeForObject(goId));
                Assert.Equal(typeof(Transform), ContentBuildInterface.GetTypeForObject(trId));
                Assert.Equal(typeof(RectTransform), ContentBuildInterface.GetTypeForObject(rtId));
                Assert.Equal(typeof(AssetBundle), ContentBuildInterface.GetTypeForObject(abId));
                Assert.Equal(typeof(SceneAsset), ContentBuildInterface.GetTypeForObject(scId));

                var batch = ContentBuildInterface.GetTypeForObjects(new[] { goId, trId, scId });
                Assert.Equal(new[] { typeof(GameObject), typeof(Transform), typeof(SceneAsset) }, batch);
            }
            finally
            {
                ContentBuildInterface.ClearInspectCache();
                Unbound.Runtime.Native.CallOverride = prevOverride;
            }
        }

        [Fact]
        public void ContentBuildInterface_InspectsAndSerializesScriptedImporterMeshAsset()
        {
            var prevOverride = Unbound.Runtime.Native.CallOverride;
            const string meshGuid = "cccccccccccccccccccccccccccccccc";
            const string plainGuid = "dddddddddddddddddddddddddddddddd";
            const long meshFileId = -8670151273213183110L;
            string capturedWriteReq = null;
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-sbp-scripted-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            var mesh = new Mesh { name = "ProceduralPlane" };
            mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.forward };
            mesh.triangles = new[] { 0, 1, 2 };
            mesh.RecalculateBounds();

            var loadedFile = new Unbound.Runtime.LoadedFile
            {
                Guid = meshGuid,
                Path = "Assets/Surface.custommesh",
                MainObject = mesh,
            };
            loadedFile.Objects[meshFileId] = mesh;

            try
            {
                ContentBuildInterface.ClearInspectCache();
                Unbound.Runtime.AssetDatabaseRuntime.AddLoaded(loadedFile);
                Unbound.Runtime.Native.CallOverride = (method, req) =>
                {
                    if (method == "content-build-inspect-asset")
                    {
                        if (req.Contains(meshGuid, StringComparison.OrdinalIgnoreCase))
                        {
                            return "{\"guid\":\"" + meshGuid + "\",\"fileType\":3,\"isScripted\":true,\"objects\":[" +
                                   "{\"localId\":102900000,\"classId\":1029,\"isMain\":true,\"isRepresentation\":true}" +
                                   "],\"references\":[]}";
                        }
                        if (req.Contains(plainGuid, StringComparison.OrdinalIgnoreCase))
                        {
                            return "{\"guid\":\"" + plainGuid + "\",\"fileType\":3,\"objects\":[" +
                                   "{\"localId\":102900000,\"classId\":1029,\"isMain\":true,\"isRepresentation\":true}" +
                                   "],\"references\":[]}";
                        }
                    }
                    if (method == "content-build-write-serialized")
                    {
                        capturedWriteReq = req;
                        return "{\"resourceFiles\":[{\"fileName\":\"CAB-test\",\"fileAlias\":\"CAB-test\",\"serializedFile\":true}],\"serializedObjects\":[],\"externalFileReferences\":[]}";
                    }
                    return null;
                };

                var ids = ContentBuildInterface.GetPlayerObjectIdentifiersInAsset(new GUID(meshGuid), BuildTarget.iOS);
                Assert.Single(ids);
                Assert.Equal(meshFileId, ids[0].localIdentifierInFile);
                Assert.Equal(typeof(Mesh), ContentBuildInterface.GetTypeForObject(ids[0]));

                // Control: non-scripted DefaultAsset keeps DefaultAsset type.
                var plainIds = ContentBuildInterface.GetPlayerObjectIdentifiersInAsset(new GUID(plainGuid), BuildTarget.iOS);
                Assert.Single(plainIds);
                Assert.Equal(typeof(DefaultAsset), ContentBuildInterface.GetTypeForObject(plainIds[0]));

                var cmd = new WriteCommand
                {
                    fileName = "CAB-test",
                    internalName = "archive:/CAB-test/CAB-test",
                    serializeObjects = new List<SerializationInfo>
                    {
                        new SerializationInfo
                        {
                            serializationObject = ids[0],
                            serializationIndex = 10,
                        },
                    },
                };
                ContentBuildInterface.WriteSerializedFile(
                    tempDir,
                    new WriteParameters
                    {
                        writeCommand = cmd,
                        settings = new BuildSettings { target = BuildTarget.iOS, group = BuildTargetGroup.iOS },
                        referenceMap = new BuildReferenceMap(),
                    });

                Assert.NotNull(capturedWriteReq);
                using var doc = System.Text.Json.JsonDocument.Parse(capturedWriteReq);
                Assert.True(doc.RootElement.TryGetProperty("scriptedAssets", out var sa));
                Assert.True(sa.TryGetProperty(meshGuid, out var yamlEl));
                string yaml = yamlEl.GetString() ?? "";
                Assert.Contains("--- !u!43 &" + meshFileId, yaml);
                Assert.Contains("ProceduralPlane", yaml);
                Assert.Contains("_typelessdata:", yaml);

                // Intra-asset sub-asset reference + unreadable-mesh filtering:
                // main ScriptableObject references readable sibling Mesh, while unreadable Mesh is filtered out.
                const string multiGuid = "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee";
                const long mainSoId = 11400001L;
                const long subMeshId = 43000002L;
                const long unreadableMeshId = 43000003L;
                var readableSub = new Mesh { name = "ReadableSub" };
                readableSub.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
                readableSub.triangles = new[] { 0, 1, 2 };
                readableSub.RecalculateBounds();
                var unreadableSub = new Mesh { name = "UnreadableSub" };
                unreadableSub.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
                unreadableSub.triangles = new[] { 0, 1, 2 };
                unreadableSub.UploadMeshData(markNoLongerReadable: true);
                var holderSo = ScriptableObject.CreateInstance<ScriptedMeshHolderAsset>();
                holderSo.name = "Holder";
                holderSo.MeshRef = readableSub;

                var multiLoaded = new Unbound.Runtime.LoadedFile
                {
                    Guid = multiGuid,
                    Path = "Assets/Multi.custommesh",
                    MainObject = holderSo,
                };
                multiLoaded.Objects[mainSoId] = holderSo;
                multiLoaded.Objects[subMeshId] = readableSub;
                multiLoaded.Objects[unreadableMeshId] = unreadableSub;

                try
                {
                    Unbound.Runtime.AssetDatabaseRuntime.AddLoaded(multiLoaded);
                    var prevOverride2 = Unbound.Runtime.Native.CallOverride;
                    Unbound.Runtime.Native.CallOverride = (method, req) =>
                    {
                        if (method == "content-build-inspect-asset" && req.Contains(multiGuid, StringComparison.OrdinalIgnoreCase))
                        {
                            return "{\"guid\":\"" + multiGuid + "\",\"fileType\":3,\"isScripted\":true,\"objects\":[" +
                                   "{\"localId\":102900000,\"classId\":1029,\"isMain\":true,\"isRepresentation\":true}" +
                                   "],\"references\":[]}";
                        }
                        return prevOverride2(method, req);
                    };

                    var multiIds = ContentBuildInterface.GetPlayerObjectIdentifiersInAsset(new GUID(multiGuid), BuildTarget.iOS);
                    Assert.Equal(2, multiIds.Length);
                    Assert.Contains(multiIds, id => id.localIdentifierInFile == mainSoId);
                    Assert.Contains(multiIds, id => id.localIdentifierInFile == subMeshId);
                    Assert.DoesNotContain(multiIds, id => id.localIdentifierInFile == unreadableMeshId);

                    var mainObjId = Array.Find(multiIds, id => id.localIdentifierInFile == mainSoId);
                    var deps = ContentBuildInterface.GetPlayerDependenciesForObject(mainObjId, BuildTarget.iOS, null);
                    Assert.Contains(deps, d => d.guid.ToString().Equals(multiGuid, StringComparison.OrdinalIgnoreCase)
                        && d.localIdentifierInFile == subMeshId);
                }
                finally
                {
                    Unbound.Runtime.AssetDatabaseRuntime.Invalidate(multiGuid);
                    UnityEngine.Object.DestroyImmediate(holderSo);
                    UnityEngine.Object.DestroyImmediate(readableSub);
                    UnityEngine.Object.DestroyImmediate(unreadableSub);
                }
            }
            finally
            {
                ContentBuildInterface.ClearInspectCache();
                Unbound.Runtime.AssetDatabaseRuntime.Invalidate(meshGuid);
                Unbound.Runtime.Native.CallOverride = prevOverride;
                UnityEngine.Object.DestroyImmediate(mesh);
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    sealed class ScriptedMeshHolderAsset : ScriptableObject
    {
        public Mesh MeshRef;
    }
}
