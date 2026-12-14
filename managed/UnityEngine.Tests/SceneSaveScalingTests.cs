using System;
using System.Collections.Generic;
using System.IO;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine.SceneManagement;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>
    /// Regression and scaling tests for <see cref="SceneFiles"/>:
    /// unchanged prefab-instance baseline fingerprinting (zero source prefab load),
    /// invalidation on field/structural/external mutations, internal prefab reference parity
    /// (no spurious LODGroup/Renderer modifications), fast FlowValue parsing, and O(M + C log C)
    /// modification batch ordering.
    /// </summary>
    [Collection("Frames")]
    public class SceneSaveScalingTests : IDisposable
    {
        readonly IDisposable m_Release = TestRelease.Pin(TestRelease.Measured);
        readonly string m_Project = Path.Combine(Path.GetTempPath(), "unbound-scenesave-scaling-" + Guid.NewGuid().ToString("N"));
        readonly string m_PreviousProject = ProjectInfo.ProjectPath;
        readonly List<Object> m_Made = new List<Object>();
        readonly List<SceneData> m_Scenes = new List<SceneData>();

        public SceneSaveScalingTests()
        {
            Directory.CreateDirectory(Path.Combine(m_Project, "Assets"));
            ProjectInfo.ProjectPath = m_Project;
        }

        public void Dispose()
        {
            foreach (var s in m_Scenes)
                s.Roots.Clear();
            for (int i = m_Made.Count - 1; i >= 0; i--)
                if (m_Made[i] != null && !m_Made[i].m_Destroyed) Object.DestroyImmediate(m_Made[i], true);
            ProjectInfo.ProjectPath = m_PreviousProject;
            try { if (Directory.Exists(m_Project)) Directory.Delete(m_Project, recursive: true); } catch (IOException) { }
            m_Release.Dispose();
        }

        T Track<T>(T o) where T : Object
        {
            m_Made.Add(o);
            return o;
        }

        T Attach<T>(GameObject go, bool isAsset = false) where T : Component
        {
            var c = (T)ComponentFactory.Create(typeof(T), go, deserializing: true);
            if (isAsset) c.IsPersistentAsset = true;
            if (c is Transform tr) go.m_Transform = tr;
            go.m_Components.Add(c);
            return Track(c);
        }

        (GameObject Root, Transform Transform, MeshFilter Filter, MeshRenderer Renderer, LODGroup Lod, BoxCollider Collider)
            MakePrefabAssetHierarchy(string guid, out LoadedFile file, out GameObject childGo, out MeshRenderer childRenderer)
        {
            file = new LoadedFile { Path = "Assets/TestPrefab_" + guid + ".prefab", Guid = guid };
            GameObject root;
            Transform rootTr;
            MeshFilter mf;
            MeshRenderer mr;
            LODGroup lod;
            BoxCollider box;
            using (ObjectRegistry.AsAssets())
            {
                root = Track(new GameObject("Root", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true });
                rootTr = Attach<Transform>(root, isAsset: true);
                mf = Attach<MeshFilter>(root, isAsset: true);
                mr = Attach<MeshRenderer>(root, isAsset: true);
                lod = Attach<LODGroup>(root, isAsset: true);
                box = Attach<BoxCollider>(root, isAsset: true);

                childGo = Track(new GameObject("Child", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true });
                var childTr = Attach<Transform>(childGo, isAsset: true);
                childTr.SetParentRaw(rootTr);
                childRenderer = Attach<MeshRenderer>(childGo, isAsset: true);
                mr.probeAnchor = childTr;
                lod.SetLODs(new[]
                {
                    new LOD(0.5f, new Renderer[] { mr, childRenderer }),
                    new LOD(0.1f, new Renderer[] { childRenderer }),
                });

                file.Objects[100] = root;
                file.Objects[101] = rootTr;
                file.Objects[102] = mf;
                file.Objects[103] = mr;
                file.Objects[104] = lod;
                file.Objects[105] = box;
                file.Objects[200] = childGo;
                file.Objects[201] = childTr;
                file.Objects[202] = childRenderer;
                file.MainObject = root;
                file.Roots.Add(root);
            }
            return (root, rootTr, mf, mr, lod, box);
        }

        SceneData MakeSceneWithPrefabInstance(
            string sceneRelPath,
            string prefabGuid,
            long piFileId,
            out PrefabInstanceData piData,
            out GameObject instRoot,
            out MeshRenderer instMr,
            out LODGroup instLod,
            out BoxCollider instBox,
            out MeshRenderer instChildMr,
            string existingModYaml = "")
        {
            piData = new PrefabInstanceData
            {
                FileId = piFileId,
                SourceGuid = prefabGuid,
            };

            instRoot = Track(new GameObject("Root", bare: true));
            var instTr = Attach<Transform>(instRoot);
            var instMf = Attach<MeshFilter>(instRoot);
            instMr = Attach<MeshRenderer>(instRoot);
            instLod = Attach<LODGroup>(instRoot);
            instBox = Attach<BoxCollider>(instRoot);

            var instChild = Track(new GameObject("Child", bare: true));
            var instChildTr = Attach<Transform>(instChild);
            instChildTr.SetParentRaw(instTr);
            instChildMr = Attach<MeshRenderer>(instChild);

            instMr.probeAnchor = instChildTr;
            instLod.SetLODs(new[]
            {
                new LOD(0.5f, new Renderer[] { instMr, instChildMr }),
                new LOD(0.1f, new Renderer[] { instChildMr }),
            });

            PrefabLinks.Set(instRoot, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = 100, Instance = piData });
            PrefabLinks.Set(instTr, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = 101, Instance = piData });
            PrefabLinks.Set(instMf, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = 102, Instance = piData });
            PrefabLinks.Set(instMr, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = 103, Instance = piData });
            PrefabLinks.Set(instLod, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = 104, Instance = piData });
            PrefabLinks.Set(instBox, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = 105, Instance = piData });
            PrefabLinks.Set(instChild, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = 200, Instance = piData });
            PrefabLinks.Set(instChildTr, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = 201, Instance = piData });
            PrefabLinks.Set(instChildMr, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = 202, Instance = piData });

            var modsBlock = string.IsNullOrEmpty(existingModYaml) ? " []\n" : "\n" + existingModYaml;
            var initialSceneYaml =
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" +
                $"--- !u!1001 &{piFileId}\n" +
                "PrefabInstance:\n" +
                "  m_ObjectHideFlags: 0\n" +
                "  serializedVersion: 2\n" +
                "  m_Modification:\n" +
                "    serializedVersion: 3\n" +
                "    m_TransformParent: {fileID: 0}\n" +
                $"    m_Modifications:{modsBlock}" +
                "    m_RemovedComponents: []\n" +
                "    m_RemovedGameObjects: []\n" +
                "    m_AddedGameObjects: []\n" +
                "    m_AddedComponents: []\n" +
                $"  m_SourcePrefab: {{fileID: 100100000, guid: {prefabGuid}, type: 3}}\n" +
                "--- !u!1660057539 &9223372036854775807\n" +
                "SceneRoots:\n" +
                "  m_ObjectHideFlags: 0\n" +
                "  m_Roots:\n" +
                $"  - {{fileID: {piFileId}}}\n";
            File.WriteAllText(Path.Combine(m_Project, sceneRelPath), initialSceneYaml);

            var scene = new SceneData
            {
                Name = Path.GetFileNameWithoutExtension(sceneRelPath),
                Path = sceneRelPath,
                IsLoaded = true,
            };
            scene.Roots.Add(instRoot);
            m_Scenes.Add(scene);
            return scene;
        }

        [Fact]
        public void UnchangedPrefabInstance_KeepsSourceDocumentVerbatimWithoutLoadingSourcePrefab()
        {
            string unloadedGuid = Guid.NewGuid().ToString("N");
            Assert.False(AssetDatabaseRuntime.IsLoaded(unloadedGuid));

            const string sentinelMod =
                "    - target: {fileID: 100, guid: SENTINEL, type: 3}\n" +
                "      propertyPath: m_Name\n" +
                "      value: Root\n" +
                "      objectReference: {fileID: 0}\n";
            var scene = MakeSceneWithPrefabInstance(
                "Assets/Unchanged.unity",
                unloadedGuid,
                5000,
                out var piData,
                out _,
                out _,
                out _,
                out _,
                out _,
                sentinelMod.Replace("SENTINEL", unloadedGuid));

            SceneFiles.CapturePrefabBaselines(scene);
            Assert.True(piData.HasBaselineFingerprint);

            // Add an unrelated root GameObject and write the scene.
            var extra = Track(new GameObject("AddedRoot"));
            scene.Roots.Add(extra);

            string saved = SceneFiles.Write(scene);
            Assert.NotNull(saved);
            // Fast path must never trigger AssetDatabaseRuntime.Load for untouched unloaded prefabs.
            Assert.False(AssetDatabaseRuntime.IsLoaded(unloadedGuid));
            Assert.Contains("m_Name: AddedRoot", saved);
            // The untouched PrefabInstance document must stay verbatim.
            Assert.Contains("propertyPath: m_Name\n      value: Root", saved);
        }

        [Fact]
        public void InternalPrefabReferences_ProduceZeroSpuriousModifications_AndDetectRealOverride()
        {
            string prefabGuid = Guid.NewGuid().ToString("N");
            MakePrefabAssetHierarchy(prefabGuid, out var prefabFile, out _, out _);
            AssetDatabaseRuntime.AddLoaded(prefabFile);
            Assert.True(AssetDatabaseRuntime.IsLoaded(prefabGuid));

            var scene = MakeSceneWithPrefabInstance(
                "Assets/InternalRefs.unity",
                prefabGuid,
                6000,
                out _,
                out _,
                out var instMr,
                out var instLod,
                out _,
                out var instChildMr);

            // Even on the full diff path (source prefab already loaded), identical internal
            // LODGroup renderer and MeshRenderer probeAnchor references must produce 0 modifications.
            string savedClean = SceneFiles.Write(scene);
            Assert.NotNull(savedClean);
            var cleanDocs = UnityYamlText.Parse(savedClean);
            var cleanPi = cleanDocs.Find(d => d.FileId == 6000);
            Assert.NotNull(cleanPi);
            var cleanMods = cleanPi.Body.Get("m_Modification").Get("m_Modifications");
            Assert.Empty(cleanMods.Items);

            // Control: mutating an LODGroup renderer reference must emit the exact override with type: 3.
            instLod.SetLODs(new[]
            {
                new LOD(0.5f, new Renderer[] { instChildMr, instChildMr }),
                new LOD(0.1f, new Renderer[] { instChildMr }),
            });
            string savedEdited = SceneFiles.Write(scene);
            Assert.NotNull(savedEdited);
            var editedDocs = UnityYamlText.Parse(savedEdited);
            var editedPi = editedDocs.Find(d => d.FileId == 6000);
            var editedMods = editedPi.Body.Get("m_Modification").Get("m_Modifications");
            Assert.Single(editedMods.Items);
            Assert.Equal("m_LODs.Array.data[0].renderers.Array.data[0].renderer", editedMods.Items[0].Get("propertyPath").Text);
            Assert.Equal($"{{fileID: 202, guid: {prefabGuid}, type: 3}}", editedMods.Items[0].Get("objectReference").Raw);
        }

        [Fact]
        public void MutatingAnyEngineFieldInvalidatesBaselineAndPersistsOverride()
        {
            string prefabGuid = Guid.NewGuid().ToString("N");
            MakePrefabAssetHierarchy(prefabGuid, out var prefabFile, out _, out _);

            var scene = MakeSceneWithPrefabInstance(
                "Assets/Mutated.unity",
                prefabGuid,
                7000,
                out var piData,
                out var instRoot,
                out var instMr,
                out _,
                out var instBox,
                out _);

            // Capture baseline before registering source prefab.
            SceneFiles.CapturePrefabBaselines(scene);
            Assert.True(piData.HasBaselineFingerprint);

            // Register source prefab now (simulating on-demand load once baseline diverges).
            AssetDatabaseRuntime.AddLoaded(prefabFile);

            // Mutate fields across Transform (fast path), MeshRenderer (fast path), and BoxCollider (generic WriteSerialized path).
            instRoot.transform.m_LocalPosition = new Vector3(1.5f, 2.5f, 3.5f);
            instMr.m_SortingOrder = 42;
            instBox.isTrigger = true;

            string saved = SceneFiles.Write(scene);
            Assert.NotNull(saved);
            var piDoc = UnityYamlText.Parse(saved).Find(d => d.FileId == 7000);
            var mods = piDoc.Body.Get("m_Modification").Get("m_Modifications");
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in mods.Items) paths.Add(item.Get("propertyPath").Text);

            Assert.Contains("m_LocalPosition.x", paths);
            Assert.Contains("m_LocalPosition.y", paths);
            Assert.Contains("m_LocalPosition.z", paths);
            Assert.Contains("m_SortingOrder", paths);
            Assert.Contains("m_IsTrigger", paths);
        }

        [Fact]
        public void LargeModificationBatchPreservesTargetOrderingAndUpdatesInPlace()
        {
            string prefabGuid = Guid.NewGuid().ToString("N");
            var prefabFile = new LoadedFile { Path = "Assets/BigBatch_" + prefabGuid + ".prefab", Guid = prefabGuid };
            var piData = new PrefabInstanceData { FileId = 8000, SourceGuid = prefabGuid };

            GameObject srcRoot;
            GameObject instRoot;
            var srcGos = new List<GameObject>();
            var instGos = new List<GameObject>();
            const int childCount = 400;

            using (ObjectRegistry.AsAssets())
            {
                srcRoot = Track(new GameObject("BigRoot", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true });
                var srcRootTr = Attach<Transform>(srcRoot, isAsset: true);
                prefabFile.Objects[10] = srcRoot;
                prefabFile.Objects[11] = srcRootTr;
                for (int i = 0; i < childCount; i++)
                {
                    // Reverse file IDs to exercise target-order sorting during insertion.
                    long trId = 10000 - i * 10;
                    long goId = trId - 1;
                    var go = Track(new GameObject("N" + i, bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true });
                    var tr = Attach<Transform>(go, isAsset: true);
                    tr.SetParentRaw(srcRootTr);
                    prefabFile.Objects[goId] = go;
                    prefabFile.Objects[trId] = tr;
                    srcGos.Add(go);
                }
                prefabFile.MainObject = srcRoot;
                prefabFile.Roots.Add(srcRoot);
            }
            AssetDatabaseRuntime.AddLoaded(prefabFile);

            instRoot = Track(new GameObject("BigRoot", bare: true));
            var instRootTr = Attach<Transform>(instRoot);
            PrefabLinks.Set(instRoot, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = 10, Instance = piData });
            PrefabLinks.Set(instRootTr, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = 11, Instance = piData });
            for (int i = 0; i < childCount; i++)
            {
                long trId = 10000 - i * 10;
                long goId = trId - 1;
                var go = Track(new GameObject("N" + i, bare: true));
                var tr = Attach<Transform>(go);
                tr.SetParentRaw(instRootTr);
                tr.m_LocalPosition = new Vector3(i + 1f, i + 2f, i + 3f);
                PrefabLinks.Set(go, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = goId, Instance = piData });
                PrefabLinks.Set(tr, new PrefabLink { SourceGuid = prefabGuid, SourceFileId = trId, Instance = piData });
                instGos.Add(go);
            }

            // Pre-seed one existing modification to verify in-place update alongside 1,200 insertions.
            long preTarget = 10000 - 200 * 10;
            piData.Stored.Add((new ObjectRef(preTarget, prefabGuid, 3), "m_LocalPosition.x", "999", default));
            var scenePath = "Assets/BigBatch.unity";
            File.WriteAllText(Path.Combine(m_Project, scenePath),
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" +
                "--- !u!1001 &8000\n" +
                "PrefabInstance:\n" +
                "  m_ObjectHideFlags: 0\n" +
                "  serializedVersion: 2\n" +
                "  m_Modification:\n" +
                "    serializedVersion: 3\n" +
                "    m_TransformParent: {fileID: 0}\n" +
                "    m_Modifications:\n" +
                $"    - target: {{fileID: {preTarget}, guid: {prefabGuid}, type: 3}}\n" +
                "      propertyPath: m_LocalPosition.x\n" +
                "      value: 999\n" +
                "      objectReference: {fileID: 0}\n" +
                "    m_RemovedComponents: []\n" +
                "    m_RemovedGameObjects: []\n" +
                "    m_AddedGameObjects: []\n" +
                "    m_AddedComponents: []\n" +
                $"  m_SourcePrefab: {{fileID: 100100000, guid: {prefabGuid}, type: 3}}\n");

            var scene = new SceneData
            {
                Name = "BigBatch",
                Path = scenePath,
                IsLoaded = true,
            };
            scene.Roots.Add(instRoot);
            m_Scenes.Add(scene);

            string saved = SceneFiles.Write(scene);
            Assert.NotNull(saved);
            var piDoc = UnityYamlText.Parse(saved).Find(d => d.FileId == 8000);
            var mods = piDoc.Body.Get("m_Modification").Get("m_Modifications").Items;
            Assert.Equal(childCount * 3, mods.Count);

            long prevTarget = long.MinValue;
            bool sawUpdatedPreTarget = false;
            foreach (var m in mods)
            {
                long t = SceneFiles.ParseFileId(m.Get("target"));
                Assert.True(t >= prevTarget, $"Modifications out of target order: {t} < {prevTarget}");
                prevTarget = t;
                if (t == preTarget && m.Get("propertyPath").Text == "m_LocalPosition.x")
                {
                    Assert.Equal("201", m.Get("value").Text);
                    sawUpdatedPreTarget = true;
                }
            }
            Assert.True(sawUpdatedPreTarget);
        }

        [Fact]
        public void FlowValueFastParserMatchesUnityYamlTextParse()
        {
            foreach (var raw in new[]
            {
                "{fileID: 0}",
                "{fileID: 100100000, guid: 0123456789abcdef0123456789abcdef, type: 3}",
                "{x: 1.5, y: -2.25, z: 0}",
                "{}",
                "{fileID: 1, name: 'quoted, value'}",
            })
            {
                var fast = SceneFiles.FlowValue(raw);
                var slow = UnityYamlText.Parse("--- !u!1 &1\nX:\n  v: " + raw + "\n")[0].Body.Get("v");
                Assert.Equal(slow.Kind, fast.Kind);
                Assert.Equal(slow.Flow, fast.Flow);
                Assert.Equal(slow.Raw, fast.Raw);
                Assert.Equal(slow.Keys, fast.Keys);
                for (int i = 0; i < slow.Values.Count; i++)
                    Assert.Equal(slow.Values[i].Raw, fast.Values[i].Raw);
            }
        }
    }
}
