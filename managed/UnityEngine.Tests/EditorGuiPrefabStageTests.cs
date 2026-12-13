using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unbound.Host;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine.SceneManagement;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public class EditorGuiPrefabStageTests : IDisposable
    {
        const uint MagicOpReq = 0x31514255;
        const uint MagicOpResp = 0x31524255;
        const uint MagicHierarchy = 0x31484255;
        const uint MagicStatus = 0x31534255;

        const int OpGameObjectCreate = 50;
        const int OpGameObjectModify = 53;
        const int OpPrefabEditOpen = 76;
        const int OpPrefabEditSave = 77;
        const int OpPrefabEditClose = 78;

        readonly IDisposable m_Release = TestRelease.Pin(TestRelease.Measured);
        readonly string m_Project = Path.Combine(Path.GetTempPath(), "unbound-gui-prefab-stage-" + Guid.NewGuid().ToString("N"));
        readonly string m_PreviousProject = ProjectInfo.ProjectPath;
        readonly bool m_PreviousPlaying = EditorSession.IsPlaying;
        readonly List<Object> m_Made = new List<Object>();
        readonly List<LoadedFile> m_Files = new List<LoadedFile>();
        readonly SceneData m_MainScene;

        const string PrefabPath = "Assets/StageHero.prefab";
        const string ModelPath = "Assets/StageProp.fbx";

        public EditorGuiPrefabStageTests()
        {
            Directory.CreateDirectory(Path.Combine(m_Project, "Assets"));
            ProjectInfo.ProjectPath = m_Project;
            EditorSession.IsPlaying = false;
            m_MainScene = SceneRegistry.Create("MainStageScene", "Assets/MainStageScene.unity", 0);
            m_MainScene.IsLoaded = true;
            SceneRegistry.Loaded.Add(m_MainScene);
            SceneRegistry.Active = m_MainScene;

            // Register editable .prefab asset with .meta so AssetDatabase indexes it.
            string prefabGuid = Guid.NewGuid().ToString("N");
            var prefabFile = new LoadedFile { Path = PrefabPath, Guid = prefabGuid };
            using (ObjectRegistry.AsAssets())
            {
                var root = MakeAssetGo(prefabFile, "StageHero", null, 100);
                MakeAssetGo(prefabFile, "Helmet", root.transform, 200);
                prefabFile.MainObject = root;
                prefabFile.Roots.Add(root);
            }
            AssetDatabaseRuntime.AddLoaded(prefabFile);
            m_Files.Add(prefabFile);
            Assert.True(PrefabAssets.Save(prefabFile));
            File.WriteAllText(Path.Combine(m_Project, PrefabPath + ".meta"), $"fileFormatVersion: 2\nguid: {prefabGuid}\n");

            // Register synthetic read-only Model (.fbx) asset with .meta.
            string modelGuid = Guid.NewGuid().ToString("N");
            File.WriteAllText(Path.Combine(m_Project, ModelPath), "synthetic-model");
            File.WriteAllText(Path.Combine(m_Project, ModelPath + ".meta"), $"fileFormatVersion: 2\nguid: {modelGuid}\nModelImporter:\n");
            var modelFile = new LoadedFile { Path = ModelPath, Guid = modelGuid };
            using (ObjectRegistry.AsAssets())
            {
                var modelRoot = MakeAssetGo(modelFile, "StagePropModel", null, 300);
                MakeAssetGo(modelFile, "MeshPart", modelRoot.transform, 400);
                modelFile.MainObject = modelRoot;
                modelFile.Roots.Add(modelRoot);
            }
            AssetDatabaseRuntime.AddLoaded(modelFile);
            m_Files.Add(modelFile);
            AssetDatabase.Refresh();
        }

        GameObject MakeAssetGo(LoadedFile file, string name, Transform parent, long id)
        {
            var go = new GameObject(name, bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
            var t = (Transform)ComponentFactory.Create(typeof(Transform), go, deserializing: true);
            t.IsPersistentAsset = true;
            go.m_Transform = t;
            go.m_Components.Add(t);
            if (parent != null)
            {
                t.m_Parent = parent;
                parent.m_Children.Add(t);
            }
            file.Objects[id] = go;
            file.Objects[id + 1] = t;
            m_Made.Add(go);
            return go;
        }

        public void Dispose()
        {
            try { EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditClose); } catch { }
            foreach (var o in m_Made) if (o != null && !o.m_Destroyed) Object.DestroyImmediate(o, true);
            foreach (var f in m_Files) AssetDatabaseRuntime.Invalidate(f.Guid);
            SceneRegistry.Loaded.Remove(m_MainScene);
            SceneRegistry.Forget(m_MainScene);
            EditorSession.IsPlaying = m_PreviousPlaying;
            ProjectInfo.ProjectPath = m_PreviousProject;
            try { if (Directory.Exists(m_Project)) Directory.Delete(m_Project, true); } catch { }
            m_Release.Dispose();
        }

        static byte[] BuildOpenReq(string assetPath)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicOpReq);
                var bytes = Encoding.UTF8.GetBytes(assetPath);
                w.Write((uint)bytes.Length);
                w.Write(bytes);
            }
            return ms.ToArray();
        }

        static byte[] BuildCreateChildReq(string name)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicOpReq);
                WriteStr(w, name);
                w.Write((byte)0); // primitive = None
                w.Write((byte)0); // parentId = None (should auto-parent under Prefab Stage root)
                w.Write((byte)0); // scene = None
                w.Write((byte)0); // position = None
                w.Write((byte)0); // localEuler = None
                w.Write((uint)0); // components = []
                w.Write((byte)0); // lightType = None
                w.Write((byte)1); // select = true
                w.Write((byte)0); // undoName = None
            }
            return ms.ToArray();
        }

        static void WriteStr(BinaryWriter w, string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            w.Write((uint)bytes.Length);
            w.Write(bytes);
        }

        static string ReadStr(BinaryReader r)
        {
            int len = (int)r.ReadUInt32();
            return len == 0 ? "" : Encoding.UTF8.GetString(r.ReadBytes(len));
        }

        static (bool Ok, string ErrorCode, string ErrorMessage) DecodeOpResp(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            Assert.Equal(MagicOpResp, r.ReadUInt32());
            byte status = r.ReadByte();
            if (status == 0) return (true, "", "");
            return (false, ReadStr(r), ReadStr(r));
        }

        static (string SceneName, List<string> RootNames) DecodeHierarchySummary(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            Assert.Equal(MagicHierarchy, r.ReadUInt32());
            _ = r.ReadUInt64(); // session generation
            uint strCount = r.ReadUInt32();
            for (uint i = 0; i < strCount; i++) _ = ReadStr(r);
            uint sceneCount = r.ReadUInt32();
            Assert.True(sceneCount >= 1);
            string firstScene = "";
            var roots = new List<string>();
            for (uint s = 0; s < sceneCount; s++)
            {
                string sName = ReadStr(r);
                _ = ReadStr(r); // path
                _ = r.ReadByte(); // flags
                uint rootCount = r.ReadUInt32();
                if (s == 0) firstScene = sName;
                for (uint i = 0; i < rootCount; i++)
                    ReadGameObjectSummary(r, roots, topLevel: true);
            }
            return (firstScene, roots);
        }

        static void ReadGameObjectSummary(BinaryReader r, List<string> topNames, bool topLevel)
        {
            _ = r.ReadInt32(); // instanceId
            string name = ReadStr(r);
            if (topLevel) topNames.Add(name);
            _ = r.ReadUInt32(); // tagIdx
            _ = r.ReadInt32(); // layer
            _ = r.ReadByte(); // flags
            _ = r.ReadUInt32(); // prefabPathIdx
            uint compCount = r.ReadUInt32();
            for (uint c = 0; c < compCount; c++)
            {
                _ = r.ReadInt32();
                _ = r.ReadUInt32();
                _ = r.ReadByte();
            }
            uint childCount = r.ReadUInt32();
            for (uint i = 0; i < childCount; i++)
                ReadGameObjectSummary(r, topNames, topLevel: false);
        }

        static void SkipBinVal(BinaryReader r)
        {
            byte tag = r.ReadByte();
            switch (tag)
            {
                case 0: break;
                case 1: _ = r.ReadByte(); break;
                case 2: _ = r.ReadInt64(); break;
                case 3: _ = r.ReadDouble(); break;
                case 4: _ = ReadStr(r); break;
                case 5:
                    uint len = r.ReadUInt32();
                    for (uint i = 0; i < len; i++) SkipBinVal(r);
                    break;
                case 6:
                    uint cnt = r.ReadUInt32();
                    for (uint i = 0; i < cnt; i++) { _ = ReadStr(r); SkipBinVal(r); }
                    break;
                default: throw new InvalidDataException($"Unknown BinVal tag {tag}");
            }
        }

        static (string StagePath, bool ReadOnly, bool Dirty) DecodePrefabStageStatus(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            Assert.Equal(MagicStatus, r.ReadUInt32());
            _ = ReadStr(r); // phase
            _ = r.ReadByte(); // flags
            _ = r.ReadUInt64(); // generation
            SkipBinVal(r); // scenes
            SkipBinVal(r); // undo
            SkipBinVal(r); // camera
            uint selCount = r.ReadUInt32();
            for (uint i = 0; i < selCount; i++) _ = ReadStr(r);
            _ = ReadStr(r); // active
            _ = ReadStr(r); // tool
            _ = ReadStr(r); // pivot
            string path = ReadStr(r);
            byte psFlags = r.ReadByte();
            return (path, (psFlags & 1) != 0, (psFlags & 2) != 0);
        }

        [Fact]
        public void PrefabEditOpen_Save_And_Close_IsolatesHierarchyAndRestoresMainScene()
        {
            var mainGo = new GameObject("MainWorldCube");
            var mainRenderer = mainGo.AddComponent<MeshRenderer>();
            m_Made.Add(mainGo);
            Selection.activeGameObject = mainGo;
            Assert.False(mainRenderer.forceRenderingOff);

            // 1. Open editable .prefab in isolated Prefab Stage.
            var openResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditOpen, BuildOpenReq(PrefabPath)));
            Assert.True(openResp.Ok, $"{openResp.ErrorCode}: {openResp.ErrorMessage}");

            var status = DecodePrefabStageStatus(EditorGuiNativeBridge.ReadStatusBytesForTests());
            Assert.Equal(PrefabPath, status.StagePath);
            Assert.False(status.ReadOnly);
            Assert.False(status.Dirty);

            var hier = DecodeHierarchySummary(EditorGuiNativeBridge.ReadHierarchyBytesForTests());
            Assert.Equal("StageHero", hier.SceneName);
            Assert.Single(hier.RootNames);
            Assert.Equal("StageHero", hier.RootNames[0]);
            Assert.True(mainRenderer.forceRenderingOff);

            // 2. Creating a child inside Prefab Stage attaches under StageHero and marks stage dirty.
            var createResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpGameObjectCreate, BuildCreateChildReq("Shield")));
            Assert.True(createResp.Ok);
            status = DecodePrefabStageStatus(EditorGuiNativeBridge.ReadStatusBytesForTests());
            Assert.True(status.Dirty);

            // 3. Save writes back to the prefab asset and clears dirty flag.
            var saveResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditSave));
            Assert.True(saveResp.Ok);
            status = DecodePrefabStageStatus(EditorGuiNativeBridge.ReadStatusBytesForTests());
            Assert.False(status.Dirty);

            // 4. Close restores main scene hierarchy, main-scene renderers, and previous selection.
            var closeResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditClose));
            Assert.True(closeResp.Ok);

            status = DecodePrefabStageStatus(EditorGuiNativeBridge.ReadStatusBytesForTests());
            Assert.Equal("", status.StagePath);
            Assert.False(mainRenderer.forceRenderingOff);
            Assert.Same(mainGo, Selection.activeGameObject);

            hier = DecodeHierarchySummary(EditorGuiNativeBridge.ReadHierarchyBytesForTests());
            Assert.Contains("MainWorldCube", hier.RootNames);
            Assert.DoesNotContain("StageHero", hier.RootNames);
        }

        [Fact]
        public void PrefabEditOpen_ModelAsset_OpensReadOnlyPreviewAndRejectsSave()
        {
            var mainGo = new GameObject("SceneAnchor");
            m_Made.Add(mainGo);
            Selection.activeGameObject = mainGo;

            var openResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditOpen, BuildOpenReq(ModelPath)));
            Assert.True(openResp.Ok, $"{openResp.ErrorCode}: {openResp.ErrorMessage}");

            var status = DecodePrefabStageStatus(EditorGuiNativeBridge.ReadStatusBytesForTests());
            Assert.Equal(ModelPath, status.StagePath);
            Assert.True(status.ReadOnly);
            Assert.False(status.Dirty);

            var hier = DecodeHierarchySummary(EditorGuiNativeBridge.ReadHierarchyBytesForTests());
            Assert.Single(hier.RootNames);
            Assert.Equal("StagePropModel", hier.RootNames[0]);

            // Save & child creation are rejected cleanly on read-only Model assets.
            var saveResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditSave));
            Assert.False(saveResp.Ok);
            Assert.Equal("read_only", saveResp.ErrorCode);

            var createResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpGameObjectCreate, BuildCreateChildReq("IllegalChild")));
            Assert.False(createResp.Ok);
            Assert.Equal("read_only", createResp.ErrorCode);

            // Close cleanly restores main scene & selection.
            var closeResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditClose));
            Assert.True(closeResp.Ok);
            Assert.Same(mainGo, Selection.activeGameObject);
            status = DecodePrefabStageStatus(EditorGuiNativeBridge.ReadStatusBytesForTests());
            Assert.Equal("", status.StagePath);
        }

        static byte[] BuildModifyParentReq(string goId, byte parentMode, string parentId = null)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicOpReq);
                WriteStr(w, goId);
                w.Write((byte)0); // newName = None
                w.Write((byte)0); // active = None
                w.Write((byte)0); // tag = None
                w.Write((byte)0); // layer = None
                w.Write((byte)0); // isStatic = None
                w.Write(parentMode);
                if (parentMode == 2) WriteStr(w, parentId ?? "");
                w.Write((byte)0); // worldStays = None
                w.Write((byte)0); // siblingIdx = None
                w.Write((byte)0); // undoName = None
            }
            return ms.ToArray();
        }

        [Fact]
        public void PrefabStage_RejectsRootOrBoundaryReparentingAndReadOnlyModify()
        {
            var mainGo = new GameObject("MainTarget");
            m_Made.Add(mainGo);
            Selection.activeGameObject = mainGo;

            // Open editable prefab stage.
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditOpen, BuildOpenReq(PrefabPath))).Ok);
            var stageRoot = Selection.activeGameObject;
            Assert.NotNull(stageRoot);
            Assert.Equal("StageHero", stageRoot.name);
            Assert.True(stageRoot.transform.childCount >= 1);
            var stageChild = stageRoot.transform.GetChild(0).gameObject;

            // Unparenting a stage child to scene root is rejected.
            var unparentResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                OpGameObjectModify, BuildModifyParentReq(stageChild.GetInstanceID().ToString(), parentMode: 1)));
            Assert.False(unparentResp.Ok);
            Assert.Equal("invalid_operation", unparentResp.ErrorCode);

            // Reparenting the stage root under a main-scene object is rejected.
            var reparentRootResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                OpGameObjectModify, BuildModifyParentReq(stageRoot.GetInstanceID().ToString(), parentMode: 2, mainGo.GetInstanceID().ToString())));
            Assert.False(reparentRootResp.Ok);
            Assert.Equal("invalid_operation", reparentRootResp.ErrorCode);

            // Reparenting a stage child across the stage boundary into the main scene is rejected.
            var crossSceneResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                OpGameObjectModify, BuildModifyParentReq(stageChild.GetInstanceID().ToString(), parentMode: 2, mainGo.GetInstanceID().ToString())));
            Assert.False(crossSceneResp.Ok);
            Assert.Equal("invalid_operation", crossSceneResp.ErrorCode);

            // Switching directly from editable prefab -> read-only Model prefab preserves original main-scene return context.
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditOpen, BuildOpenReq(ModelPath))).Ok);
            var modelRoot = Selection.activeGameObject;
            Assert.NotNull(modelRoot);
            var roModifyResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                OpGameObjectModify, BuildModifyParentReq(modelRoot.GetInstanceID().ToString(), parentMode: 0)));
            Assert.False(roModifyResp.Ok);
            Assert.Equal("read_only", roModifyResp.ErrorCode);

            // Closing returns to the original mainGo selection even after switching stages.
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditClose)).Ok);
            Assert.Same(mainGo, Selection.activeGameObject);

            // A redundant close when no stage is open is a safe no-op and does not clobber a new selection.
            var secondMain = new GameObject("SecondMain");
            m_Made.Add(secondMain);
            Selection.activeGameObject = secondMain;
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditClose)).Ok);
            Assert.Same(secondMain, Selection.activeGameObject);
        }
    }
}
