using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Unbound.Runtime;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public class PrefabAddedComponentDuplicateTests : IDisposable
    {
        [DisallowMultipleComponent]
        public class DisallowedComp : MonoBehaviour
        {
            public string tagValue = "default";
        }

        [DisallowMultipleComponent]
        public abstract class DisallowedBaseComp : MonoBehaviour
        {
            public string tagValue = "default";
        }

        public class DisallowedDerivedA : DisallowedBaseComp { }
        public class DisallowedDerivedB : DisallowedBaseComp { }

        [DisallowMultipleComponent]
        public class StackedBaseComp : MonoBehaviour { }

        [DisallowMultipleComponent]
        public class StackedSubA : StackedBaseComp { }

        public class StackedSubB : StackedBaseComp { }

        public class AllowedComp : MonoBehaviour
        {
            public string tagValue = "default";
        }

        sealed class CapturingLogHandler : ILogHandler
        {
            readonly ILogHandler m_Inner;
            public readonly List<(LogType Type, string Message)> Logs = new List<(LogType, string)>();

            public CapturingLogHandler(ILogHandler inner) => m_Inner = inner;

            public void LogFormat(LogType logType, Object context, string format, params object[] args)
            {
                Logs.Add((logType, args != null && args.Length > 0 ? string.Format(format, args) : format));
                m_Inner.LogFormat(logType, context, format, args);
            }

            public void LogException(Exception exception, Object context)
            {
                Logs.Add((LogType.Exception, exception.Message));
                m_Inner.LogException(exception, context);
            }
        }

        const string DisallowedGuid = "11111111111111111111111111111111";
        const string DerivedAGuid = "22222222222222222222222222222222";
        const string DerivedBGuid = "33333333333333333333333333333333";
        const string AllowedGuid = "44444444444444444444444444444444";

        static readonly Dictionary<string, Type> s_ScriptsByGuid =
            (Dictionary<string, Type>)typeof(GameDomain)
                .GetField("s_ScriptsByGuid", BindingFlags.Static | BindingFlags.NonPublic)
                .GetValue(null);

        readonly Dictionary<string, Type> m_SavedScripts;
        readonly List<SceneData> m_Scenes = new List<SceneData>();
        readonly ILogHandler m_PrevLogHandler;
        readonly CapturingLogHandler m_LogCapture;
        readonly List<(LogType Type, string Message)> m_AppLogs = new List<(LogType, string)>();

        void OnApplicationLog(string message, string stack, LogType type) => m_AppLogs.Add((type, message));

        public PrefabAddedComponentDuplicateTests()
        {
            m_SavedScripts = new Dictionary<string, Type>(s_ScriptsByGuid, StringComparer.OrdinalIgnoreCase);
            s_ScriptsByGuid[DisallowedGuid] = typeof(DisallowedComp);
            s_ScriptsByGuid[DerivedAGuid] = typeof(DisallowedDerivedA);
            s_ScriptsByGuid[DerivedBGuid] = typeof(DisallowedDerivedB);
            s_ScriptsByGuid[AllowedGuid] = typeof(AllowedComp);
            m_PrevLogHandler = Debug.unityLogger.logHandler;
            m_LogCapture = new CapturingLogHandler(m_PrevLogHandler);
            Debug.unityLogger.logHandler = m_LogCapture;
            Application.logMessageReceived += OnApplicationLog;
        }

        public void Dispose()
        {
            Application.logMessageReceived -= OnApplicationLog;
            Debug.unityLogger.logHandler = m_PrevLogHandler;
            foreach (var scene in m_Scenes)
            {
                foreach (var root in scene.Roots.ToArray())
                    if (root != null) Object.DestroyImmediate(root);
                if (SceneRegistry.Get(scene.Handle) != null) SceneRegistry.Forget(scene);
            }
            s_ScriptsByGuid.Clear();
            foreach (var kv in m_SavedScripts) s_ScriptsByGuid[kv.Key] = kv.Value;
        }

        SceneData MakeScene(string name)
        {
            var scene = SceneRegistry.Create(name, $"Assets/{name}.unity", -1);
            m_Scenes.Add(scene);
            return scene;
        }

        static YNode AddedEntry(long cid, int insertIndex = -1) =>
            YNode.MakeMap(
                ("component", YNode.MakeMap(("fileID", YNode.MakeScalar(cid.ToString())))),
                ("insertIndex", YNode.MakeScalar(insertIndex.ToString())));

        static YNode RemovedScriptEntry(string scriptGuid) =>
            YNode.MakeMap(
                ("removed", YNode.MakeScalar("1")),
                ("classId", YNode.MakeScalar(EngineTypes.MonoBehaviourId.ToString())),
                ("typeName", YNode.MakeScalar("MonoBehaviour")),
                ("m_Script", YNode.MakeMap(
                    ("fileID", YNode.MakeScalar("11500000")),
                    ("guid", YNode.MakeScalar(scriptGuid)),
                    ("type", YNode.MakeScalar("3")))));

        static YDocument GameObjectDoc(long id, string name, long[] components, YNode[][] addedLayers = null, long prefabInstanceId = 0, long sourceFileId = 0)
        {
            var entries = new List<(string, YNode)>
            {
                ("m_Name", YNode.MakeScalar(name)),
                ("m_IsActive", YNode.MakeScalar("1")),
                ("m_Component", new YNode
                {
                    Kind = YKind.Seq,
                    Items = components.Select(cid => YNode.MakeMap(
                        ("component", YNode.MakeMap(("fileID", YNode.MakeScalar(cid.ToString())))))).ToArray(),
                }),
            };
            if (prefabInstanceId != 0 && sourceFileId != 0)
            {
                entries.Add(("m_PrefabInstance", YNode.MakeMap(("fileID", YNode.MakeScalar(prefabInstanceId.ToString())))));
                entries.Add(("m_CorrespondingSourceObject", YNode.MakeMap(
                    ("fileID", YNode.MakeScalar(sourceFileId.ToString())),
                    ("guid", YNode.MakeScalar("55555555555555555555555555555555")),
                    ("type", YNode.MakeScalar("3")))));
            }
            if (addedLayers != null)
            {
                entries.Add((PrefabLinks.AddedComponentLayers, new YNode
                {
                    Kind = YKind.Seq,
                    Items = addedLayers.Select(layer => new YNode
                    {
                        Kind = YKind.Seq,
                        Items = layer,
                    }).ToArray(),
                }));
            }
            return new YDocument { ClassId = EngineTypes.GameObjectId, FileId = id, TypeName = "GameObject", Body = YNode.MakeMap(entries.ToArray()) };
        }

        static YDocument TransformDoc(long id, long goId, long prefabInstanceId = 0, long sourceFileId = 0)
        {
            var entries = new List<(string, YNode)>
            {
                ("m_GameObject", YNode.MakeMap(("fileID", YNode.MakeScalar(goId.ToString())))),
                ("m_Children", new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() }),
                ("m_Father", YNode.MakeMap(("fileID", YNode.MakeScalar("0")))),
            };
            if (prefabInstanceId != 0 && sourceFileId != 0)
            {
                entries.Add(("m_PrefabInstance", YNode.MakeMap(("fileID", YNode.MakeScalar(prefabInstanceId.ToString())))));
                entries.Add(("m_CorrespondingSourceObject", YNode.MakeMap(
                    ("fileID", YNode.MakeScalar(sourceFileId.ToString())),
                    ("guid", YNode.MakeScalar("55555555555555555555555555555555")),
                    ("type", YNode.MakeScalar("3")))));
            }
            return new YDocument
            {
                ClassId = EngineTypes.TransformId,
                FileId = id,
                TypeName = "Transform",
                Body = YNode.MakeMap(entries.ToArray()),
            };
        }

        static YDocument ScriptDoc(long id, long goId, string scriptGuid, string tagValue, long prefabInstanceId = 0, long sourceFileId = 0)
        {
            var entries = new List<(string, YNode)>
            {
                ("m_GameObject", YNode.MakeMap(("fileID", YNode.MakeScalar(goId.ToString())))),
                ("m_Enabled", YNode.MakeScalar("1")),
                ("m_Script", YNode.MakeMap(
                    ("fileID", YNode.MakeScalar("11500000")),
                    ("guid", YNode.MakeScalar(scriptGuid)),
                    ("type", YNode.MakeScalar("3")))),
                ("tagValue", YNode.MakeScalar(tagValue)),
            };
            if (prefabInstanceId != 0 && sourceFileId != 0)
            {
                entries.Add(("m_PrefabInstance", YNode.MakeMap(("fileID", YNode.MakeScalar(prefabInstanceId.ToString())))));
                entries.Add(("m_CorrespondingSourceObject", YNode.MakeMap(
                    ("fileID", YNode.MakeScalar(sourceFileId.ToString())),
                    ("guid", YNode.MakeScalar("55555555555555555555555555555555")),
                    ("type", YNode.MakeScalar("3")))));
            }
            return new YDocument
            {
                ClassId = EngineTypes.MonoBehaviourId,
                FileId = id,
                TypeName = "MonoBehaviour",
                Body = YNode.MakeMap(entries.ToArray()),
            };
        }

        static YDocument PrefabInstanceDoc(long id) =>
            new YDocument
            {
                ClassId = EngineTypes.PrefabInstanceId,
                FileId = id,
                TypeName = "PrefabInstance",
                Body = YNode.MakeMap(
                    ("m_SourcePrefab", YNode.MakeMap(
                        ("fileID", YNode.MakeScalar("100100000")),
                        ("guid", YNode.MakeScalar("55555555555555555555555555555555")),
                        ("type", YNode.MakeScalar("3")))),
                    ("m_Modification", YNode.MakeMap(
                        ("m_Modifications", new YNode { Kind = YKind.Seq, Items = Array.Empty<YNode>() })))),
            };

        static YDocument CameraDoc(long id, long goId, float fov) =>
            new YDocument
            {
                ClassId = 20,
                FileId = id,
                TypeName = "Camera",
                Body = YNode.MakeMap(
                    ("m_GameObject", YNode.MakeMap(("fileID", YNode.MakeScalar(goId.ToString())))),
                    ("m_Enabled", YNode.MakeScalar("1")),
                    ("field of view", YNode.MakeScalar(fov.ToString(System.Globalization.CultureInfo.InvariantCulture)))),
            };

        [Fact]
        public void AddedComponentsReplaceConflictingPrefabComponentsSilentlyOnMeasuredRelease()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            var docs = new List<YDocument>
            {
                PrefabInstanceDoc(50),
                GameObjectDoc(100, "Inst", new long[] { 101, 102, 103, 104, 105, 202, 203, 204, 205 },
                    new[] { new[] { AddedEntry(202), AddedEntry(203), AddedEntry(204), AddedEntry(205) } },
                    prefabInstanceId: 50, sourceFileId: 100001),
                TransformDoc(101, 100, prefabInstanceId: 50, sourceFileId: 100002),
                ScriptDoc(102, 100, DisallowedGuid, "from_prefab", prefabInstanceId: 50, sourceFileId: 100003),
                ScriptDoc(103, 100, DerivedAGuid, "derived_a_prefab"),
                ScriptDoc(104, 100, AllowedGuid, "allowed_prefab"),
                CameraDoc(105, 100, 30f),
                ScriptDoc(202, 100, DisallowedGuid, "from_added"),
                ScriptDoc(203, 100, DerivedBGuid, "derived_b_added"),
                ScriptDoc(204, 100, AllowedGuid, "allowed_added"),
                CameraDoc(205, 100, 75f),
            };

            var scene = MakeScene("DupTest");
            bool prevPlaying = EditorSession.IsPlaying;
            EditorSession.IsPlaying = false;
            LoadedFile file;
            try
            {
                file = ObjectGraphBuilder.Build(docs, "Assets/DupTest.unity", "aaaa", ObjectGraphBuilder.Kind.Scene, scene);
            }
            finally
            {
                EditorSession.IsPlaying = prevPlaying;
            }
            var go = Assert.IsType<GameObject>(file.Objects[100]);

            Assert.Empty(m_LogCapture.Logs);
            Assert.Empty(m_AppLogs);

            var disallowed = go.GetComponents<DisallowedComp>();
            Assert.Single(disallowed);
            Assert.Equal("from_added", disallowed[0].tagValue);
            Assert.False(file.Objects.ContainsKey(102));

            var derived = go.GetComponents<DisallowedBaseComp>();
            Assert.Single(derived);
            Assert.IsType<DisallowedDerivedB>(derived[0]);
            Assert.Equal("derived_b_added", derived[0].tagValue);
            Assert.False(file.Objects.ContainsKey(103));

            var allowed = go.GetComponents<AllowedComp>();
            Assert.Equal(2, allowed.Length);
            Assert.Equal(new[] { "allowed_prefab", "allowed_added" }, allowed.Select(c => c.tagValue).ToArray());

            var cameras = go.GetComponents<Camera>();
            Assert.Single(cameras);
            Assert.Equal(75f, cameras[0].fieldOfView);
            Assert.False(file.Objects.ContainsKey(105));

            // Edit-mode save tracking records the conflict-dropped source component so SaveScene does not synthesize m_RemovedComponents.
            var instData = PrefabLinks.Of(go)?.Instance;
            Assert.NotNull(instData);
            Assert.NotNull(instData.ConflictDroppedSources);
            Assert.Contains((go, 100003L), instData.ConflictDroppedSources);
        }

        [Fact]
        public void MidListInsertIndexCountsTransformAndDropsBeforeInserting()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            // Base m_Component: [0:Transform, 1:DisallowedComp, 2:DerivedA, 3:Allowed, 4:Camera]
            // 1. Replacing index 1 (before insertIndex 3) -> [T, DerivedA, Allowed, DisallowedComp, Camera]
            // 2. Replacing index 4 (after insertIndex 2) -> [T, DisallowedComp, Camera, DerivedA, Allowed]
            // 3. Non-conflicting Allowed at insertIndex 2 -> [T, DisallowedComp, Allowed, DerivedA, Allowed, Camera]
            var docs = new List<YDocument>
            {
                GameObjectDoc(100, "MidBefore", new long[] { 101, 102, 103, 202, 104, 105 },
                    new[] { new[] { AddedEntry(202, insertIndex: 3) } }),
                TransformDoc(101, 100),
                ScriptDoc(102, 100, DisallowedGuid, "from_prefab"),
                ScriptDoc(103, 100, DerivedAGuid, "derived_a"),
                ScriptDoc(104, 100, AllowedGuid, "allowed"),
                CameraDoc(105, 100, 30f),
                ScriptDoc(202, 100, DisallowedGuid, "added_mid"),

                GameObjectDoc(300, "MidAfter", new long[] { 301, 302, 405, 303, 304, 305 },
                    new[] { new[] { AddedEntry(405, insertIndex: 2) } }),
                TransformDoc(301, 300),
                ScriptDoc(302, 300, DisallowedGuid, "from_prefab"),
                ScriptDoc(303, 300, DerivedAGuid, "derived_a"),
                ScriptDoc(304, 300, AllowedGuid, "allowed"),
                CameraDoc(305, 300, 30f),
                CameraDoc(405, 300, 88f),

                GameObjectDoc(500, "MidNonConflict", new long[] { 501, 502, 604, 503, 504, 505 },
                    new[] { new[] { AddedEntry(604, insertIndex: 2) } }),
                TransformDoc(501, 500),
                ScriptDoc(502, 500, DisallowedGuid, "from_prefab"),
                ScriptDoc(503, 500, DerivedAGuid, "derived_a"),
                ScriptDoc(504, 500, AllowedGuid, "allowed_prefab"),
                CameraDoc(505, 500, 30f),
                ScriptDoc(604, 500, AllowedGuid, "added_mid_allowed"),
            };

            var scene = MakeScene("MidIndexTest");
            var file = ObjectGraphBuilder.Build(docs, "Assets/MidIndexTest.unity", "eeee", ObjectGraphBuilder.Kind.Scene, scene);

            Assert.Empty(m_LogCapture.Logs);
            Assert.Empty(m_AppLogs);

            string[] OrderOf(long id) => Assert.IsType<GameObject>(file.Objects[id])
                .GetComponents<Component>().Where(c => !(c is Transform)).Select(c => c.GetType().Name).ToArray();

            Assert.Equal(new[] { nameof(DisallowedDerivedA), nameof(AllowedComp), nameof(DisallowedComp), nameof(Camera) }, OrderOf(100));
            Assert.Equal(new[] { nameof(DisallowedComp), nameof(Camera), nameof(DisallowedDerivedA), nameof(AllowedComp) }, OrderOf(300));
            Assert.Equal(new[] { nameof(DisallowedComp), nameof(AllowedComp), nameof(DisallowedDerivedA), nameof(AllowedComp), nameof(Camera) }, OrderOf(500));
        }

        [Fact]
        public void NestedVariantOuterRemovalDoesNotResurrectReplacedBaseOrDroppedSameLayerDuplicate()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            var docs = new List<YDocument>
            {
                // Root: variant added DisallowedComp over base 102, then outer scene removed variant's component (tombstone).
                GameObjectDoc(100, "OuterRemoveRoot", new long[] { 101, 102 },
                    new[] { new[] { RemovedScriptEntry(DisallowedGuid) } }),
                TransformDoc(101, 100),
                ScriptDoc(102, 100, DisallowedGuid, "from_base"),

                // Child: variant added [v1 (removed tombstone), v2 (still present)] over base 202; neither base nor v2 resurrects.
                GameObjectDoc(200, "OuterRemoveChild", new long[] { 201, 202, 203 },
                    new[] { new[] { RemovedScriptEntry(DisallowedGuid), AddedEntry(203) } }),
                TransformDoc(201, 200),
                ScriptDoc(202, 200, DisallowedGuid, "child_base"),
                ScriptDoc(203, 200, DisallowedGuid, "child_var_2"),

                // Nested outer-over-inner + same-layer double add.
                GameObjectDoc(300, "NestedOuterAdd", new long[] { 301, 302, 303, 304, 305 },
                    new[] { new[] { AddedEntry(303), AddedEntry(304) }, new[] { AddedEntry(305) } }),
                TransformDoc(301, 300),
                ScriptDoc(302, 300, DisallowedGuid, "base"),
                ScriptDoc(303, 300, DisallowedGuid, "variant_1"),
                ScriptDoc(304, 300, DisallowedGuid, "variant_2"),
                ScriptDoc(305, 300, DisallowedGuid, "scene_outer"),
            };

            var scene = MakeScene("VariantRemoveTest");
            var file = ObjectGraphBuilder.Build(docs, "Assets/VariantRemoveTest.unity", "bbbb", ObjectGraphBuilder.Kind.Scene, scene);

            Assert.Empty(m_LogCapture.Logs);
            Assert.Empty(m_AppLogs);

            var root = Assert.IsType<GameObject>(file.Objects[100]);
            Assert.Empty(root.GetComponents<DisallowedComp>());
            Assert.False(file.Objects.ContainsKey(102));

            var child = Assert.IsType<GameObject>(file.Objects[200]);
            Assert.Empty(child.GetComponents<DisallowedComp>());
            Assert.False(file.Objects.ContainsKey(202));
            Assert.False(file.Objects.ContainsKey(203));

            var outer = Assert.IsType<GameObject>(file.Objects[300]);
            var outerDis = outer.GetComponents<DisallowedComp>();
            Assert.Single(outerDis);
            Assert.Equal("scene_outer", outerDis[0].tagValue);
        }

        [Fact]
        public void StackedDisallowMultipleComponentRefusesSiblingSubclassInAddComponentAndConflicts()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            Assert.True(ComponentFactory.Conflicts(typeof(StackedSubB), typeof(StackedSubA)));
            Assert.True(ComponentFactory.Conflicts(typeof(StackedSubA), typeof(StackedSubB)));

            var go = new GameObject("Stacked");
            try
            {
                Assert.NotNull(go.AddComponent<StackedSubB>());
                m_AppLogs.Clear();
                Assert.Null(go.AddComponent<StackedSubA>());
                Assert.Single(go.GetComponents<StackedBaseComp>());
                // Verify Application.logMessageReceived observes the LogType.Log refusal diagnostic.
                Assert.Contains(m_AppLogs, l => l.Type == LogType.Log && l.Message.Contains("StackedSubA"));
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void EditModeSceneSaveOmitsConflictDroppedSourcesUntilRevertedAndExplicitlyRemoved()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            const string prefabGuid = "55555555555555555555555555555555";
            var tempProject = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unbound-dupcomp-test-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(tempProject, "Assets"));
            var prevProject = ProjectInfo.ProjectPath;
            ProjectInfo.ProjectPath = tempProject;

            var prefabDocs = new List<YDocument>
            {
                GameObjectDoc(100001, "Base", new long[] { 100002, 100003 }),
                TransformDoc(100002, 100001),
                ScriptDoc(100003, 100001, DisallowedGuid, "from_prefab"),
            };
            var prefabFile = ObjectGraphBuilder.Build(prefabDocs, "Assets/Base.prefab", prefabGuid, ObjectGraphBuilder.Kind.PrefabAsset, null);
            AssetDatabaseRuntime.AddLoaded(prefabFile);

            var scene = MakeScene("EditSaveDup");
            var sceneFile = System.IO.Path.Combine(tempProject, scene.Path);
            System.IO.File.WriteAllText(sceneFile,
@"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1001 &50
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
    m_AddedComponents:
    - targetCorrespondingSourceObject: {fileID: 100001, guid: 55555555555555555555555555555555, type: 3}
      insertIndex: -1
      addedObject: {fileID: 202}
  m_SourcePrefab: {fileID: 100100000, guid: 55555555555555555555555555555555, type: 3}
--- !u!1 &100 stripped
GameObject:
  m_CorrespondingSourceObject: {fileID: 100001, guid: 55555555555555555555555555555555, type: 3}
  m_PrefabInstance: {fileID: 50}
  m_PrefabAsset: {fileID: 0}
--- !u!114 &202
MonoBehaviour:
  m_ObjectHideFlags: 0
  m_CorrespondingSourceObject: {fileID: 0}
  m_PrefabInstance: {fileID: 0}
  m_PrefabAsset: {fileID: 0}
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_EditorHideFlags: 0
  m_Script: {fileID: 11500000, guid: 11111111111111111111111111111111, type: 3}
  m_Name: 
  m_EditorClassIdentifier: 
  tagValue: from_added
");
            var sceneDocs = new List<YDocument>
            {
                PrefabInstanceDoc(50),
                GameObjectDoc(100, "Inst", new long[] { 101, 102, 202 },
                    new[] { new[] { AddedEntry(202) } },
                    prefabInstanceId: 50, sourceFileId: 100001),
                TransformDoc(101, 100, prefabInstanceId: 50, sourceFileId: 100002),
                ScriptDoc(102, 100, DisallowedGuid, "from_prefab", prefabInstanceId: 50, sourceFileId: 100003),
                ScriptDoc(202, 100, DisallowedGuid, "from_added"),
            };

            bool prevPlaying = EditorSession.IsPlaying;
            EditorSession.IsPlaying = false;
            try
            {
                var file = ObjectGraphBuilder.Build(sceneDocs, scene.Path, "ffff", ObjectGraphBuilder.Kind.Scene, scene);
                scene.IsLoaded = true;
                SceneRegistry.Loaded.Add(scene);
                var go = Assert.IsType<GameObject>(file.Objects[100]);
                scene.Roots.Add(go);
                scene.FileIds[go] = 100;
                scene.StrippedIds[go] = 100;
                scene.FileIds[go.transform] = 101;
                var addedComp = go.GetComponent<DisallowedComp>();
                Assert.Equal("from_added", addedComp.tagValue);
                scene.FileIds[addedComp] = 202;

                // PrefabUtility.GetRemovedComponents reports the conflict-dropped source component...
                var removedBeforeSave = UnityEditor.PrefabUtility.GetRemovedComponents(go);
                Assert.Single(removedBeforeSave);
                Assert.Same(prefabFile.Objects[100003], removedBeforeSave[0].assetComponent);

                // ...while SceneFiles.Write keeps m_RemovedComponents empty (matching Unity 6000.0.71f1).
                var savedWithoutEdits = SceneFiles.Write(scene);
                Assert.NotNull(savedWithoutEdits);
                Assert.Contains("m_RemovedComponents: []", savedWithoutEdits);

                // Removing the conflicting added component directly (e.g. RevertAddedComponent / DestroyImmediate)
                // must record 100003 in m_RemovedComponents rather than resurrecting it on reload.
                Object.DestroyImmediate(addedComp);
                var savedAfterRemovingAdded = SceneFiles.Write(scene);
                Assert.NotNull(savedAfterRemovingAdded);
                Assert.DoesNotContain("m_RemovedComponents: []", savedAfterRemovingAdded);
                Assert.Contains("{fileID: 100003, guid: " + prefabGuid + ", type: 3}", savedAfterRemovingAdded);

                // After RevertPrefabInstance restores 100003 and the user explicitly destroys it,
                // SceneFiles.Write MUST record fileID 100003 in m_RemovedComponents.
                UnityEditor.PrefabUtility.RevertPrefabInstance(go, UnityEditor.InteractionMode.AutomatedAction);
                var restored = go.GetComponent<DisallowedComp>();
                Assert.NotNull(restored);
                Assert.Equal("from_prefab", restored.tagValue);
                Object.DestroyImmediate(restored);
                var savedAfterExplicitRemove = SceneFiles.Write(scene);
                Assert.NotNull(savedAfterExplicitRemove);
                Assert.DoesNotContain("m_RemovedComponents: []", savedAfterExplicitRemove);
                Assert.Contains("{fileID: 100003, guid: " + prefabGuid + ", type: 3}", savedAfterExplicitRemove);
            }
            finally
            {
                EditorSession.IsPlaying = prevPlaying;
                ProjectInfo.ProjectPath = prevProject;
                AssetDatabaseRuntime.Invalidate(prefabGuid);
                foreach (var o in prefabFile.Objects.Values.ToArray())
                    if (o is GameObject pgo) Object.DestroyImmediate(pgo);
                try { System.IO.Directory.Delete(tempProject, true); } catch { }
            }
        }

        [Fact]
        public void EditModeSceneSavePreservesMultipleInsertIndexZeroAddedComponentsOrder()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            const string prefabGuid = "55555555555555555555555555555555";
            var tempProject = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unbound-dupcomp-idx0-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(tempProject, "Assets"));
            var prevProject = ProjectInfo.ProjectPath;
            ProjectInfo.ProjectPath = tempProject;

            var prefabDocs = new List<YDocument>
            {
                GameObjectDoc(100001, "Base", new long[] { 100002, 100003 }),
                TransformDoc(100002, 100001),
                ScriptDoc(100003, 100001, AllowedGuid, "base_allowed"),
            };
            var prefabFile = ObjectGraphBuilder.Build(prefabDocs, "Assets/Base.prefab", prefabGuid, ObjectGraphBuilder.Kind.PrefabAsset, null);
            AssetDatabaseRuntime.AddLoaded(prefabFile);

            var scene = MakeScene("EditSaveIdx0");
            var sceneFile = System.IO.Path.Combine(tempProject, scene.Path);
            System.IO.File.WriteAllText(sceneFile,
@"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1001 &50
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
    m_AddedComponents:
    - targetCorrespondingSourceObject: {fileID: 100001, guid: 55555555555555555555555555555555, type: 3}
      insertIndex: 0
      addedObject: {fileID: 202}
    - targetCorrespondingSourceObject: {fileID: 100001, guid: 55555555555555555555555555555555, type: 3}
      insertIndex: 1
      addedObject: {fileID: 203}
  m_SourcePrefab: {fileID: 100100000, guid: 55555555555555555555555555555555, type: 3}
--- !u!1 &100 stripped
GameObject:
  m_CorrespondingSourceObject: {fileID: 100001, guid: 55555555555555555555555555555555, type: 3}
  m_PrefabInstance: {fileID: 50}
  m_PrefabAsset: {fileID: 0}
--- !u!114 &202
MonoBehaviour:
  m_ObjectHideFlags: 0
  m_CorrespondingSourceObject: {fileID: 0}
  m_PrefabInstance: {fileID: 0}
  m_PrefabAsset: {fileID: 0}
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_EditorHideFlags: 0
  m_Script: {fileID: 11500000, guid: 44444444444444444444444444444444, type: 3}
  m_Name: 
  m_EditorClassIdentifier: 
  tagValue: added_x
--- !u!114 &203
MonoBehaviour:
  m_ObjectHideFlags: 0
  m_CorrespondingSourceObject: {fileID: 0}
  m_PrefabInstance: {fileID: 0}
  m_PrefabAsset: {fileID: 0}
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_EditorHideFlags: 0
  m_Script: {fileID: 11500000, guid: 44444444444444444444444444444444, type: 3}
  m_Name: 
  m_EditorClassIdentifier: 
  tagValue: added_y
");
            var sceneDocs = new List<YDocument>
            {
                PrefabInstanceDoc(50),
                GameObjectDoc(100, "Inst", new long[] { 202, 203, 101, 102 },
                    new[] { new[] { AddedEntry(202, insertIndex: 0), AddedEntry(203, insertIndex: 1) } },
                    prefabInstanceId: 50, sourceFileId: 100001),
                TransformDoc(101, 100, prefabInstanceId: 50, sourceFileId: 100002),
                ScriptDoc(102, 100, AllowedGuid, "base_allowed", prefabInstanceId: 50, sourceFileId: 100003),
                ScriptDoc(202, 100, AllowedGuid, "added_x"),
                ScriptDoc(203, 100, AllowedGuid, "added_y"),
            };

            bool prevPlaying = EditorSession.IsPlaying;
            EditorSession.IsPlaying = false;
            try
            {
                var file = ObjectGraphBuilder.Build(sceneDocs, scene.Path, "eeee", ObjectGraphBuilder.Kind.Scene, scene);
                scene.IsLoaded = true;
                SceneRegistry.Loaded.Add(scene);
                var go = Assert.IsType<GameObject>(file.Objects[100]);
                scene.Roots.Add(go);
                scene.FileIds[go] = 100;
                scene.StrippedIds[go] = 100;
                scene.FileIds[go.transform] = 101;
                var allowed = go.GetComponents<AllowedComp>();
                Assert.Equal(new[] { "added_x", "added_y", "base_allowed" }, allowed.Select(c => c.tagValue).ToArray());
                scene.FileIds[allowed[0]] = 202;
                scene.FileIds[allowed[1]] = 203;
                scene.FileIds[allowed[2]] = 102;

                // Loader and SceneFiles.InOrder must agree on [T, added_x, added_y, base_allowed].
                var saved = SceneFiles.Write(scene);
                Assert.NotNull(saved);
                Assert.Contains("insertIndex: 0", saved);
                Assert.Contains("insertIndex: 1", saved);
            }
            finally
            {
                EditorSession.IsPlaying = prevPlaying;
                ProjectInfo.ProjectPath = prevProject;
                AssetDatabaseRuntime.Invalidate(prefabGuid);
                foreach (var o in prefabFile.Objects.Values.ToArray())
                    if (o is GameObject pgo) Object.DestroyImmediate(pgo);
                try { System.IO.Directory.Delete(tempProject, true); } catch { }
            }
        }

        [Fact]
        public void DirectSceneDuplicatesAndUnmeasuredReleaseKeepBothComponents()
        {
            using (TestRelease.Pin(TestRelease.Measured))
            {
                var directDocs = new List<YDocument>
                {
                    GameObjectDoc(100, "Direct", new long[] { 101, 102, 103 }),
                    TransformDoc(101, 100),
                    ScriptDoc(102, 100, DisallowedGuid, "first"),
                    ScriptDoc(103, 100, DisallowedGuid, "second"),
                };
                var scene = MakeScene("DirectTest");
                var file = ObjectGraphBuilder.Build(directDocs, "Assets/DirectTest.unity", "cccc", ObjectGraphBuilder.Kind.Scene, scene);
                var go = Assert.IsType<GameObject>(file.Objects[100]);
                Assert.Equal(2, go.GetComponents<DisallowedComp>().Length);
            }

            using (TestRelease.Pin(TestRelease.Unmeasured))
            {
                var addedDocs = new List<YDocument>
                {
                    GameObjectDoc(100, "Unmeasured", new long[] { 101, 102, 202 }, new[] { new[] { AddedEntry(202) } }),
                    TransformDoc(101, 100),
                    ScriptDoc(102, 100, DisallowedGuid, "from_prefab"),
                    ScriptDoc(202, 100, DisallowedGuid, "from_added"),
                };
                var scene = MakeScene("UnmeasuredTest");
                var file = ObjectGraphBuilder.Build(addedDocs, "Assets/UnmeasuredTest.unity", "dddd", ObjectGraphBuilder.Kind.Scene, scene);
                var go = Assert.IsType<GameObject>(file.Objects[100]);
                Assert.Equal(2, go.GetComponents<DisallowedComp>().Length);
            }
        }

        static YDocument AnimatorDoc(long id, long goId, bool applyRootMotion, int cullingMode, long prefabInstanceId = 0, long sourceFileId = 0)
        {
            var fields = new List<(string, YNode)>
            {
                ("m_GameObject", YNode.MakeMap(("fileID", YNode.MakeScalar(goId.ToString())))),
                ("m_Enabled", YNode.MakeScalar("1")),
                ("m_ApplyRootMotion", YNode.MakeScalar(applyRootMotion ? "1" : "0")),
                ("m_CullingMode", YNode.MakeScalar(cullingMode.ToString())),
            };
            if (prefabInstanceId != 0)
                fields.Add(("m_PrefabInstance", YNode.MakeMap(("fileID", YNode.MakeScalar(prefabInstanceId.ToString())))));
            if (sourceFileId != 0)
                fields.Add(("m_CorrespondingSourceObject", YNode.MakeMap(("fileID", YNode.MakeScalar(sourceFileId.ToString())), ("guid", YNode.MakeScalar("11111111111111111111111111111111")), ("type", YNode.MakeScalar("3")))));
            return new YDocument
            {
                ClassId = 95,
                FileId = id,
                TypeName = "Animator",
                Body = YNode.MakeMap(fields.ToArray()),
            };
        }

        [Fact]
        public void AddedAnimatorReplacesBaseModelAnimatorSilentlyOnMeasuredRelease()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            var docs = new List<YDocument>
            {
                PrefabInstanceDoc(50),
                GameObjectDoc(100, "ModelInst", new long[] { 101, 102, 202 },
                    new[] { new[] { AddedEntry(202) } },
                    prefabInstanceId: 50, sourceFileId: 100000),
                TransformDoc(101, 100, prefabInstanceId: 50, sourceFileId: 400000),
                AnimatorDoc(102, 100, applyRootMotion: true, cullingMode: 0, prefabInstanceId: 50, sourceFileId: 9500000),
                AnimatorDoc(202, 100, applyRootMotion: false, cullingMode: 1),
            };

            var scene = MakeScene("AnimatorDupTest");
            var file = ObjectGraphBuilder.Build(docs, "Assets/AnimatorDupTest.unity", "eeee", ObjectGraphBuilder.Kind.Scene, scene);
            var go = Assert.IsType<GameObject>(file.Objects[100]);

            Assert.Empty(m_LogCapture.Logs);
            Assert.Empty(m_AppLogs);

            var animators = go.GetComponents<Animator>();
            Assert.Single(animators);
            Assert.False(animators[0].applyRootMotion);
            Assert.Equal(AnimatorCullingMode.CullUpdateTransforms, animators[0].cullingMode);
            Assert.False(file.Objects.ContainsKey(102));
        }
    }
}
