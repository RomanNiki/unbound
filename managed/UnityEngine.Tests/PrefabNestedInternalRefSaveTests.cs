using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unbound.Runtime;
using UnityEditor;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public class PrefabNestedInternalRefSaveTests : IDisposable
    {
        readonly List<SceneData> m_Scenes = new List<SceneData>();

        public void Dispose()
        {
            foreach (var scene in m_Scenes)
            {
                foreach (var root in scene.Roots.ToArray())
                    if (root != null) Object.DestroyImmediate(root);
                if (SceneRegistry.Get(scene.Handle) != null) SceneRegistry.Forget(scene);
            }
            m_Scenes.Clear();
        }

        static YNode Scalar(string text) => YNode.MakeScalar(text);
        static YNode Seq(params YNode[] items) => new YNode { Kind = YKind.Seq, Items = items };
        static YNode Ref(long fileId) => YNode.MakeMap(("fileID", Scalar(fileId.ToString())));
        static YNode ExternalRef(long fileId, string guid) => YNode.MakeMap(
            ("fileID", Scalar(fileId.ToString())),
            ("guid", Scalar(guid)),
            ("type", Scalar("3")));
        static YNode Vec3(float x, float y, float z) => YNode.MakeMap(
            ("x", Scalar(x.ToString())),
            ("y", Scalar(y.ToString())),
            ("z", Scalar(z.ToString())));
        static YNode Vec4(float x, float y, float z, float w) => YNode.MakeMap(
            ("x", Scalar(x.ToString())),
            ("y", Scalar(y.ToString())),
            ("z", Scalar(z.ToString())),
            ("w", Scalar(w.ToString())));

        static void AttachPrefabLinks(List<(string, YNode)> entries, long prefabInstanceId, long sourceFileId, string sourceGuid)
        {
            if (prefabInstanceId == 0) return;
            entries.Add(("m_PrefabInstance", Ref(prefabInstanceId)));
            entries.Add(("m_CorrespondingSourceObject", ExternalRef(sourceFileId, sourceGuid)));
        }

        static YDocument GameObjectDoc(long id, string name, long[] components, long prefabInstanceId = 0, long sourceFileId = 0, string sourceGuid = null)
        {
            var entries = new List<(string, YNode)>
            {
                ("m_Name", Scalar(name)),
                ("m_IsActive", Scalar("1")),
                ("m_Component", Seq(components.Select(c => YNode.MakeMap(("component", Ref(c)))).ToArray())),
            };
            AttachPrefabLinks(entries, prefabInstanceId, sourceFileId, sourceGuid);
            return new YDocument { ClassId = EngineTypes.GameObjectId, FileId = id, Body = YNode.MakeMap(entries.ToArray()) };
        }

        static YDocument TransformDoc(long id, long goId, long fatherId, long[] children, long prefabInstanceId = 0, long sourceFileId = 0, string sourceGuid = null)
        {
            var entries = new List<(string, YNode)>
            {
                ("m_GameObject", Ref(goId)),
                ("m_Father", Ref(fatherId)),
                ("m_Children", Seq(children.Select(Ref).ToArray())),
                ("m_LocalRotation", Vec4(0, 0, 0, 1)),
                ("m_LocalPosition", Vec3(0, 0, 0)),
                ("m_LocalScale", Vec3(1, 1, 1)),
            };
            AttachPrefabLinks(entries, prefabInstanceId, sourceFileId, sourceGuid);
            return new YDocument { ClassId = EngineTypes.TransformId, FileId = id, Body = YNode.MakeMap(entries.ToArray()) };
        }

        static YDocument SkinnedMeshRendererDoc(long id, long goId, long rootBoneId, long[] boneIds, long prefabInstanceId = 0, long sourceFileId = 0, string sourceGuid = null)
        {
            var entries = new List<(string, YNode)>
            {
                ("m_GameObject", Ref(goId)),
                ("m_Enabled", Scalar("1")),
                ("m_RootBone", Ref(rootBoneId)),
                ("m_Bones", Seq(boneIds.Select(Ref).ToArray())),
            };
            AttachPrefabLinks(entries, prefabInstanceId, sourceFileId, sourceGuid);
            return new YDocument { ClassId = 137, FileId = id, Body = YNode.MakeMap(entries.ToArray()) };
        }

        static YDocument PrefabInstanceDoc(long id, string sourceGuid) =>
            new YDocument
            {
                ClassId = EngineTypes.PrefabInstanceId,
                FileId = id,
                Body = YNode.MakeMap(
                    ("m_SourcePrefab", ExternalRef(100100000, sourceGuid)),
                    ("m_Modification", YNode.MakeMap(
                        ("m_TransformParent", Ref(0)),
                        ("m_Modifications", Seq()),
                        ("m_RemovedComponents", Seq()),
                        ("m_RemovedGameObjects", Seq()),
                        ("m_AddedGameObjects", Seq()),
                        ("m_AddedComponents", Seq())))),
            };

        /// <summary>Saving a scene containing a PrefabInstance with a nested skinned prefab must not
        /// emit spurious m_Bones / m_RootBone modifications pointing at the prefab asset, while a
        /// genuine bone reference override must serialize as a scene-local stripped stand-in fileID.</summary>
        [Fact]
        public void NestedSkinnedPrefabSceneSaveOmitsUnchangedBonesAndWritesLocalStrippedRefForOverride()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            const string leafGuid = "11111111111111111111111111111111";
            const string outerGuid = "22222222222222222222222222222222";
            var tempProject = Path.Combine(Path.GetTempPath(), "unbound-nested-skin-save-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(tempProject, "Assets"));
            var prevProject = ProjectInfo.ProjectPath;
            ProjectInfo.ProjectPath = tempProject;

            // Leaf.prefab (like an imported skinned model): LeafRoot -> {Hips, Arm}, SkinnedMeshRenderer(rootBone=Hips, bones=[Hips, Arm]).
            var leafDocs = new List<YDocument>
            {
                GameObjectDoc(100001, "LeafRoot", new long[] { 100002, 100007 }),
                TransformDoc(100002, 100001, 0, new long[] { 100004, 100006 }),
                GameObjectDoc(100003, "Hips", new long[] { 100004 }),
                TransformDoc(100004, 100003, 100002, Array.Empty<long>()),
                GameObjectDoc(100005, "Arm", new long[] { 100006 }),
                TransformDoc(100006, 100005, 100002, Array.Empty<long>()),
                SkinnedMeshRendererDoc(100007, 100001, 100004, new long[] { 100004, 100006 }),
            };
            var leafFile = ObjectGraphBuilder.Build(leafDocs, "Assets/Leaf.prefab", leafGuid, ObjectGraphBuilder.Kind.PrefabAsset, null);
            AssetDatabaseRuntime.AddLoaded(leafFile);

            // Outer.prefab: OuterRoot -> nested PrefabInstance of Leaf.prefab.
            var outerDocs = new List<YDocument>
            {
                GameObjectDoc(200001, "OuterRoot", new long[] { 200002 }),
                TransformDoc(200002, 200001, 0, new long[] { 200012 }),
                PrefabInstanceDoc(200010, leafGuid),
                GameObjectDoc(200011, "LeafRoot", new long[] { 200012, 200017 }, prefabInstanceId: 200010, sourceFileId: 100001, sourceGuid: leafGuid),
                TransformDoc(200012, 200011, 200002, new long[] { 200014, 200016 }, prefabInstanceId: 200010, sourceFileId: 100002, sourceGuid: leafGuid),
                GameObjectDoc(200013, "Hips", new long[] { 200014 }, prefabInstanceId: 200010, sourceFileId: 100003, sourceGuid: leafGuid),
                TransformDoc(200014, 200013, 200012, Array.Empty<long>(), prefabInstanceId: 200010, sourceFileId: 100004, sourceGuid: leafGuid),
                GameObjectDoc(200015, "Arm", new long[] { 200016 }, prefabInstanceId: 200010, sourceFileId: 100005, sourceGuid: leafGuid),
                TransformDoc(200016, 200015, 200012, Array.Empty<long>(), prefabInstanceId: 200010, sourceFileId: 100006, sourceGuid: leafGuid),
                SkinnedMeshRendererDoc(200017, 200011, 200014, new long[] { 200014, 200016 }, prefabInstanceId: 200010, sourceFileId: 100007, sourceGuid: leafGuid),
            };
            var outerFile = ObjectGraphBuilder.Build(outerDocs, "Assets/Outer.prefab", outerGuid, ObjectGraphBuilder.Kind.PrefabAsset, null);
            AssetDatabaseRuntime.AddLoaded(outerFile);

            var scene = SceneRegistry.Create("NestedSkinScene", "Assets/NestedSkinScene.unity", -1);
            m_Scenes.Add(scene);
            File.WriteAllText(Path.Combine(tempProject, scene.Path),
@"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1001 &500
PrefabInstance:
  m_ObjectHideFlags: 0
  serializedVersion: 2
  m_Modification:
    serializedVersion: 3
    m_TransformParent: {fileID: 0}
    m_Modifications: []
    m_RemovedComponents: []
    m_RemovedGameObjects: []
    m_AddedGameObjects: []
    m_AddedComponents: []
  m_SourcePrefab: {fileID: 100100000, guid: 22222222222222222222222222222222, type: 3}
");
            var sceneDocs = new List<YDocument>
            {
                PrefabInstanceDoc(500, outerGuid),
                GameObjectDoc(501, "OuterRoot", new long[] { 502 }, prefabInstanceId: 500, sourceFileId: 200001, sourceGuid: outerGuid),
                TransformDoc(502, 501, 0, new long[] { 504 }, prefabInstanceId: 500, sourceFileId: 200002, sourceGuid: outerGuid),
                GameObjectDoc(503, "LeafRoot", new long[] { 504, 509 }, prefabInstanceId: 500, sourceFileId: 200011, sourceGuid: outerGuid),
                TransformDoc(504, 503, 502, new long[] { 506, 508 }, prefabInstanceId: 500, sourceFileId: 200012, sourceGuid: outerGuid),
                GameObjectDoc(505, "Hips", new long[] { 506 }, prefabInstanceId: 500, sourceFileId: 200013, sourceGuid: outerGuid),
                TransformDoc(506, 505, 504, Array.Empty<long>(), prefabInstanceId: 500, sourceFileId: 200014, sourceGuid: outerGuid),
                GameObjectDoc(507, "Arm", new long[] { 508 }, prefabInstanceId: 500, sourceFileId: 200015, sourceGuid: outerGuid),
                TransformDoc(508, 507, 504, Array.Empty<long>(), prefabInstanceId: 500, sourceFileId: 200016, sourceGuid: outerGuid),
                SkinnedMeshRendererDoc(509, 503, 506, new long[] { 506, 508 }, prefabInstanceId: 500, sourceFileId: 200017, sourceGuid: outerGuid),
            };

            bool prevPlaying = EditorSession.IsPlaying;
            EditorSession.IsPlaying = false;
            try
            {
                var file = ObjectGraphBuilder.Build(sceneDocs, scene.Path, "33333333333333333333333333333333", ObjectGraphBuilder.Kind.Scene, scene);
                scene.IsLoaded = true;
                SceneRegistry.Loaded.Add(scene);
                var outerGo = Assert.IsType<GameObject>(file.Objects[501]);
                scene.Roots.Add(outerGo);
                foreach (var pair in file.Objects)
                    if (pair.Value != null) scene.FileIds[pair.Value] = pair.Key;

                var smr = Assert.IsType<SkinnedMeshRenderer>(file.Objects[509]);
                var sceneHips = Assert.IsType<Transform>(file.Objects[506]);
                var sceneArm = Assert.IsType<Transform>(file.Objects[508]);
                Assert.Same(sceneHips, smr.rootBone);
                Assert.Same(sceneHips, smr.bones[0]);
                Assert.Same(sceneArm, smr.bones[1]);

                // 1. Unchanged nested skinned prefab: SceneFiles.Write must emit ZERO m_Bones or m_RootBone overrides.
                var savedUnchanged = SceneFiles.Write(scene);
                Assert.NotNull(savedUnchanged);
                Assert.DoesNotContain("m_Bones", savedUnchanged);
                Assert.DoesNotContain("m_RootBone", savedUnchanged);

                // 2. Negative control: genuinely overriding m_RootBone to another transform inside the
                //    same PrefabInstance (Hips -> Arm) must emit m_RootBone with a scene-local stripped
                //    stand-in {fileID: <id>} (NOT an external prefab-asset guid reference), and keep m_Bones omitted.
                smr.rootBone = sceneArm;
                var savedOverridden = SceneFiles.Write(scene);
                Assert.NotNull(savedOverridden);
                Assert.DoesNotContain("m_Bones", savedOverridden);

                var docs = UnityYamlText.Parse(savedOverridden);
                var piDoc = docs.Single(d => d.ClassId == EngineTypes.PrefabInstanceId && d.FileId == 500);
                var mods = piDoc.Body.Get("m_Modification").Get("m_Modifications").Items;
                var rootBoneMod = Assert.Single(mods, m => m.Get("propertyPath")?.Text == "m_RootBone");
                var objRef = rootBoneMod.Get("objectReference");
                Assert.NotNull(objRef);
                // Must be a local scene fileID (no guid!), pointing to a stripped Transform stand-in for Arm (sourceFileId 200016).
                Assert.Null(objRef.Get("guid"));
                long strippedId = SceneFiles.ParseFileId(objRef);
                Assert.True(strippedId > 0);
                var strippedDoc = Assert.Single(docs, d => d.FileId == strippedId && d.Header.EndsWith(" stripped", StringComparison.Ordinal));
                Assert.Equal(EngineTypes.TransformId, strippedDoc.ClassId);
                Assert.Equal(500, SceneFiles.ParseFileId(strippedDoc.Body.Get("m_PrefabInstance")));
                Assert.Equal(200016, SceneFiles.ParseFileId(strippedDoc.Body.Get("m_CorrespondingSourceObject")));
            }
            finally
            {
                EditorSession.IsPlaying = prevPlaying;
                ProjectInfo.ProjectPath = prevProject;
                AssetDatabaseRuntime.Invalidate(outerGuid);
                AssetDatabaseRuntime.Invalidate(leafGuid);
                foreach (var o in outerFile.Objects.Values.ToArray())
                    if (o is GameObject go) Object.DestroyImmediate(go);
                foreach (var o in leafFile.Objects.Values.ToArray())
                    if (o is GameObject go) Object.DestroyImmediate(go);
                try { Directory.Delete(tempProject, true); } catch { }
            }
        }
    }
}
