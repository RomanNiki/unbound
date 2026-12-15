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
    public class BuildPlayerProcessorAndSbpTests
    {
        static readonly List<string> s_Order = new();

        sealed class LateProcessor : BuildPlayerProcessor
        {
            public override int callbackOrder => 10;

            public override void PrepareForBuild(BuildPlayerContext buildPlayerContext)
            {
                s_Order.Add("late:10");
                Assert.Same(buildPlayerContext, BuildPlayerContext.ActiveInstance);
                buildPlayerContext.AddAdditionalPathToStreamingAssets("/tmp/late-src", "aa/late");
            }
        }

        sealed class EarlyProcessor : BuildPlayerProcessor
        {
            public override int callbackOrder => -2;

            public override void PrepareForBuild(BuildPlayerContext buildPlayerContext)
            {
                s_Order.Add("early:-2");
                Assert.Same(buildPlayerContext, BuildPlayerContext.ActiveInstance);
                buildPlayerContext.AddAdditionalPathToStreamingAssets("/tmp/early-src", "aa");
            }
        }

        [Fact]
        public void BuildPlayerProcessor_DiscoversOrdersAndCollectsAdditionalStreamingAssets()
        {
            s_Order.Clear();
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

            Assert.Equal(2, additional.Count);
            Assert.Equal("/tmp/early-src", additional[0].SourcePath);
            Assert.Equal("aa", additional[0].TargetRelativePath);
            Assert.Equal("/tmp/late-src", additional[1].SourcePath);
            Assert.Equal("aa/late", additional[1].TargetRelativePath);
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
    }
}
