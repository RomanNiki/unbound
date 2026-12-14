using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unbound.Host;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public class EditorGuiPrefabStageTests : IDisposable
    {
        const uint MagicOpReq = 0x31514255;
        const uint MagicOpResp = 0x31524255;
        const uint MagicHierarchy = 0x32484255;
        const uint MagicStatus = 0x31534255;

        const int OpGameObjectCreate = 50;
        const int OpGameObjectModify = 53;
        const int OpPrefabOverridesGet = 73;
        const int OpPrefabOverrideApply = 74;
        const int OpPrefabOverrideRevert = 75;
        const int OpPrefabEditOpen = 76;
        const int OpPrefabEditSave = 77;
        const int OpPrefabEditClose = 78;
        const int OpStageNavigateTo = 79;
        const int OpPrefabStageSetOptions = 90;

        readonly IDisposable m_Release = TestRelease.Pin(TestRelease.Measured);
        readonly string m_Project = Path.Combine(Path.GetTempPath(), "unbound-gui-prefab-stage-" + Guid.NewGuid().ToString("N"));
        readonly string m_PreviousProject = ProjectInfo.ProjectPath;
        readonly bool m_PreviousPlaying = EditorSession.IsPlaying;
        readonly SceneData m_PreviousActiveScene = SceneRegistry.Active;
        readonly bool m_PreviousAutoSave = StageNavigationManager.instance.autoSave;
        readonly StageUtility.ContextRenderMode m_PreviousContextMode = StageNavigationManager.instance.contextRenderMode;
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
            var go = new GameObject(name, bare: true) { m_IsActive = true, m_IsPrefabAsset = true, IsPersistentAsset = true };
            var t = (Transform)ComponentFactory.Create(typeof(Transform), go, deserializing: true);
            t.IsPersistentAsset = true;
            t.localPosition = Vector3.zero;
            t.localRotation = Quaternion.identity;
            t.localScale = Vector3.one;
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
            try { StageNavigationManager.instance.GoToMainStage(StageNavigationManager.Analytics.ChangeType.GoToMainViaUnknown); } catch { }
            try { EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditClose); } catch { }
            StageNavigationManager.instance.autoSave = m_PreviousAutoSave;
            StageNavigationManager.instance.contextRenderMode = m_PreviousContextMode;
            foreach (var o in m_Made) if (o != null && !o.m_Destroyed) Object.DestroyImmediate(o, true);
            foreach (var f in m_Files) AssetDatabaseRuntime.Invalidate(f.Guid);
            SceneRegistry.Loaded.Remove(m_MainScene);
            SceneRegistry.Forget(m_MainScene);
            if (m_PreviousActiveScene != null) SceneRegistry.Active = m_PreviousActiveScene;
            EditorSession.IsPlaying = m_PreviousPlaying;
            ProjectInfo.ProjectPath = m_PreviousProject;
            try { if (Directory.Exists(m_Project)) Directory.Delete(m_Project, true); } catch { }
            m_Release.Dispose();
        }

        static byte[] BuildOpenReq(string assetPath, string openedFromInstanceId = null, byte mode = 0)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicOpReq);
                WriteStr(w, assetPath);
                if (openedFromInstanceId != null || mode != 0)
                {
                    if (openedFromInstanceId != null)
                    {
                        w.Write((byte)1);
                        WriteStr(w, openedFromInstanceId);
                    }
                    else
                    {
                        w.Write((byte)0);
                    }
                    w.Write(mode);
                }
            }
            return ms.ToArray();
        }

        static byte[] BuildSetOptionsReq(byte contextMode = 255, byte autoSave = 255)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicOpReq);
                w.Write(contextMode);
                w.Write(autoSave);
            }
            return ms.ToArray();
        }

        static byte[] BuildCloseReq(bool saveBeforeExit)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicOpReq);
                w.Write((byte)(saveBeforeExit ? 1 : 0));
            }
            return ms.ToArray();
        }

        static byte[] BuildNavigateToReq(uint index, bool saveBeforeExit = false)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicOpReq);
                w.Write(index);
                w.Write((byte)(saveBeforeExit ? 1 : 0));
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
            _ = r.ReadByte(); // headerFlags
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
            _ = r.ReadByte(); // visFlags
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

        static (string StagePath, bool ReadOnly, bool Dirty, bool InContext, bool AutoSave, byte ContextMode, List<string> Breadcrumbs) DecodePrefabStageStatus(byte[] bytes)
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
            byte ctxMode = ms.Position < ms.Length ? r.ReadByte() : (byte)1;
            var crumbs = new List<string>();
            if (ms.Position < ms.Length)
            {
                uint cnt = r.ReadUInt32();
                for (uint i = 0; i < cnt; i++)
                {
                    crumbs.Add(ReadStr(r));
                    _ = ReadStr(r); // assetPath
                    _ = r.ReadByte(); // flags
                }
            }
            return (path, (psFlags & 1) != 0, (psFlags & 2) != 0, (psFlags & 4) != 0, (psFlags & 8) != 0, ctxMode, crumbs);
        }

        [Fact]
        public void PrefabEditOpen_Save_And_Close_IsolatesHierarchyCanvasesLightsPickingAndRestoresMainScene()
        {
            var mainGo = new GameObject("MainWorldCube");
            var mainRenderer = mainGo.AddComponent<MeshRenderer>();
            var mainCol = mainGo.AddComponent<BoxCollider>();
            mainCol.size = Vector3.one * 2f;
            var mainCanvasGo = new GameObject("MainHudCanvas");
            var mainCanvas = mainCanvasGo.AddComponent<Canvas>();
            mainCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
            var mainLightGo = new GameObject("MainSunLight");
            var mainLight = mainLightGo.AddComponent<Light>();
            mainLight.type = LightType.Directional;
            mainLight.intensity = 2f;
            m_Made.Add(mainGo);
            m_Made.Add(mainCanvasGo);
            m_Made.Add(mainLightGo);
            m_MainScene.IsDirty = false;
            Selection.activeGameObject = mainGo;
            Assert.False(mainRenderer.forceRenderingOff);

            // Disable Auto Save first so we can verify dirty tracking + explicit Ctrl+S / Save.
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabStageSetOptions, BuildSetOptionsReq(autoSave: 0))).Ok);

            // 1. Open editable .prefab in isolated Prefab Stage via unified PrefabStageUtility.
            var openResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditOpen, BuildOpenReq(PrefabPath)));
            Assert.True(openResp.Ok, $"{openResp.ErrorCode}: {openResp.ErrorMessage}");

            var prefabStage = PrefabStageUtility.GetCurrentPrefabStage();
            Assert.NotNull(prefabStage);
            Assert.Equal(PrefabStage.Mode.InIsolation, prefabStage.mode);
            Assert.Equal(PrefabPath, prefabStage.assetPath);

            var status = DecodePrefabStageStatus(EditorGuiNativeBridge.ReadStatusBytesForTests());
            Assert.Equal(PrefabPath, status.StagePath);
            Assert.False(status.ReadOnly);
            Assert.False(status.Dirty);
            Assert.False(status.InContext);
            Assert.False(status.AutoSave);
            Assert.Equal(new[] { "MainStageScene", "StageHero" }, status.Breadcrumbs);

            var hier = DecodeHierarchySummary(EditorGuiNativeBridge.ReadHierarchyBytesForTests());
            Assert.Equal("StageHero", hier.SceneName);
            Assert.Single(hier.RootNames);
            Assert.Equal("StageHero", hier.RootNames[0]);

            // True sceneCullingMask isolation (NO forceRenderingOff hack!).
            Assert.False(mainRenderer.forceRenderingOff);
            var editCam = EditModeView.EnsureCamera();
            editCam.overrideSceneCullingMask = prefabStage.GetSceneCullingMask();
            Assert.False(StageUtility.IsGameObjectRenderedByCamera(mainGo, editCam));
            Assert.True(StageUtility.IsGameObjectRenderedByCamera(prefabStage.prefabContentsRoot, editCam));

            // Main-scene ScreenSpaceOverlay Canvas is culled out of Scene View in isolated Prefab Stage,
            // while a Canvas inside the Prefab Stage IS drawn.
            var drawnCanvases = CanvasSystem.DrawnCameraCanvases(editCam);
            Assert.DoesNotContain(mainCanvas, drawnCanvases);
            var prefabCanvasGo = new GameObject("StageCanvas");
            prefabCanvasGo.transform.SetParent(prefabStage.prefabContentsRoot.transform, false);
            var prefabCanvas = prefabCanvasGo.AddComponent<Canvas>();
            prefabCanvas.renderMode = RenderMode.ScreenSpaceOverlay;
            Assert.Contains(prefabCanvas, CanvasSystem.DrawnCameraCanvases(editCam));
            // Preview-scene prefab Canvas must NEVER leak into Game View overlays.
            Assert.DoesNotContain(prefabCanvas, CanvasSystem.OverlayCanvases());
            Object.DestroyImmediate(prefabCanvasGo);

            // Main-scene lights and fog are culled in isolated Prefab Stage; studio fallback supplies lighting.
            ulong prevLightMask = LightingGlobals.ActiveSceneCullingMask;
            bool prevIsoLight = LightingGlobals.UsePrefabIsolationEnvironment;
            bool prevFog = RenderSettings.fog;
            try
            {
                RenderSettings.fog = true;
                LightingGlobals.ActiveSceneCullingMask = prefabStage.GetSceneCullingMask();
                LightingGlobals.UsePrefabIsolationEnvironment = true;
                Assert.Null(LightingGlobals.MainLightOf());
                var globals = new List<(string Name, Vector4 Value)>();
                var keywords = new List<string>();
                LightingGlobals.Collect(globals, keywords);
                Assert.Contains(globals, g => g.Name == "_LightColor0" && g.Value.x > 0.5f);
                Assert.DoesNotContain(keywords, k => k.StartsWith("FOG_", StringComparison.Ordinal));
            }
            finally
            {
                RenderSettings.fog = prevFog;
                LightingGlobals.ActiveSceneCullingMask = prevLightMask;
                LightingGlobals.UsePrefabIsolationEnvironment = prevIsoLight;
            }

            // Picking inside Prefab Stage hits ONLY prefab objects (never Main Scene objects at the same origin!).
            var prefabCol = prefabStage.prefabContentsRoot.AddComponent<BoxCollider>();
            prefabCol.size = Vector3.one * 2f;
            var hits = new List<EditModeView.PickHit>();
            int hitCount = EditModeView.PickAll(new Ray(new Vector3(0f, 0f, -5f), Vector3.forward), hits);
            Assert.True(hitCount >= 1);
            Assert.All(hits, h => Assert.True(prefabStage.IsPartOfPrefabContents(h.GameObject)));
            Assert.DoesNotContain(hits, h => ReferenceEquals(h.GameObject, mainGo));

            // 2. Creating a child inside Prefab Stage attaches under StageHero and marks stage dirty (NOT main scene!).
            var createResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpGameObjectCreate, BuildCreateChildReq("Shield")));
            Assert.True(createResp.Ok);
            status = DecodePrefabStageStatus(EditorGuiNativeBridge.ReadStatusBytesForTests());
            Assert.True(status.Dirty);
            Assert.False(m_MainScene.IsDirty);

            // 3. Save writes back to the prefab asset, clears dirty flag, and keeps main scene clean.
            var saveResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditSave));
            Assert.True(saveResp.Ok);
            status = DecodePrefabStageStatus(EditorGuiNativeBridge.ReadStatusBytesForTests());
            Assert.False(status.Dirty);
            Assert.False(m_MainScene.IsDirty);

            // 4. Enabling Auto Save flushes new edits immediately without staying dirty.
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabStageSetOptions, BuildSetOptionsReq(autoSave: 1))).Ok);
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpGameObjectCreate, BuildCreateChildReq("AutoSavedCape"))).Ok);
            status = DecodePrefabStageStatus(EditorGuiNativeBridge.ReadStatusBytesForTests());
            Assert.True(status.AutoSave);
            Assert.False(status.Dirty);

            // 5. Close restores main scene hierarchy, clears PrefabStage, and restores previous selection.
            var closeResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditClose));
            Assert.True(closeResp.Ok);
            Assert.Null(PrefabStageUtility.GetCurrentPrefabStage());

            status = DecodePrefabStageStatus(EditorGuiNativeBridge.ReadStatusBytesForTests());
            Assert.Equal("", status.StagePath);
            Assert.False(mainRenderer.forceRenderingOff);
            Assert.Same(mainGo, Selection.activeGameObject);

            hier = DecodeHierarchySummary(EditorGuiNativeBridge.ReadHierarchyBytesForTests());
            Assert.Contains("MainWorldCube", hier.RootNames);
            Assert.DoesNotContain("StageHero", hier.RootNames);
        }

        [Fact]
        public void PrefabStage_InContext_HidesOpenedInstance_SwitchesContextModes_AndPreservesRootPoseOnSave()
        {
            var prefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            Assert.NotNull(prefabAsset);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefabAsset, new Scene(m_MainScene.Handle));
            instance.transform.position = new Vector3(10f, 2f, -5f);
            var neighbor = new GameObject("NeighborSceneProp");
            m_Made.Add(instance);
            m_Made.Add(neighbor);

            // Open InContext from the scene prefab instance.
            var openResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(
                OpPrefabEditOpen, BuildOpenReq(PrefabPath, instance.GetInstanceID().ToString(), mode: 2)));
            Assert.True(openResp.Ok, $"{openResp.ErrorCode}: {openResp.ErrorMessage}");

            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            Assert.NotNull(stage);
            Assert.Equal(PrefabStage.Mode.InContext, stage.mode);
            Assert.Same(instance, stage.openedFromInstanceRoot);
            Assert.Equal(new Vector3(10f, 2f, -5f), stage.prefabContentsRoot.transform.position);

            var status = DecodePrefabStageStatus(EditorGuiNativeBridge.ReadStatusBytesForTests());
            Assert.True(status.InContext);
            Assert.Equal(new[] { "MainStageScene", "StageHero" }, status.Breadcrumbs);

            // Combined culling mask hides the opened instance while keeping neighbor context & prefab contents visible.
            var editCam = EditModeView.EnsureCamera();
            editCam.overrideSceneCullingMask = stage.GetCombinedSceneCullingMaskForCamera();
            Assert.False(StageUtility.IsGameObjectRenderedByCamera(instance, editCam));
            Assert.True(StageUtility.IsGameObjectRenderedByCamera(neighbor, editCam));
            Assert.True(StageUtility.IsGameObjectRenderedByCamera(stage.prefabContentsRoot, editCam));

            // GreyedOut mode reports two-pass context + stage masks.
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabStageSetOptions, BuildSetOptionsReq(contextMode: 1))).Ok);
            Assert.True(EditModeView.IsPrefabStageInContextGreyedOut(out ulong ctxMask, out ulong stMask));
            Assert.NotEqual(0UL, ctxMask);
            Assert.Equal(stage.GetSceneCullingMask(), stMask);

            // Hidden context mode disables two-pass greyout and culls main-scene neighbor when stage mask is active.
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabStageSetOptions, BuildSetOptionsReq(contextMode: 2))).Ok);
            Assert.False(EditModeView.IsPrefabStageInContextGreyedOut(out _, out _));
            Assert.True(EditModeView.UsePrefabStageIsolationLighting);
            editCam.overrideSceneCullingMask = stage.GetSceneCullingMask();
            Assert.False(StageUtility.IsGameObjectRenderedByCamera(neighbor, editCam));
            Assert.True(StageUtility.IsGameObjectRenderedByCamera(stage.prefabContentsRoot, editCam));

            // Saving inside InContext mode preserves the prefab asset's original root localPosition (0,0,0),
            // NOT the scene instance's world position (10,2,-5)!
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpGameObjectCreate, BuildCreateChildReq("InContextChild"))).Ok);
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditSave)).Ok);
            var reloaded = PrefabUtility.LoadPrefabContents(PrefabPath);
            try
            {
                Assert.Equal(Vector3.zero, reloaded.transform.localPosition);
                Assert.NotNull(reloaded.transform.Find("InContextChild"));
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(reloaded);
            }

            // StageNavigateTo(0) exits cleanly back to MainStage and unhides the scene instance.
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpStageNavigateTo, BuildNavigateToReq(0))).Ok);
            Assert.Null(PrefabStageUtility.GetCurrentPrefabStage());
            Assert.Equal(0, StageUtility.HiddenForInContextEditingCount);
        }

        [Fact]
        public void PrefabOverrides_ReportsAssetVsInstanceDiff_AndSupportsRevertAndApplyAll()
        {
            var prefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            Assert.NotNull(prefabAsset);
            var instance = (GameObject)PrefabUtility.InstantiatePrefab(prefabAsset, new Scene(m_MainScene.Handle));
            m_Made.Add(instance);

            // Modify a child name and add a component override on the instance.
            var helmet = instance.transform.Find("Helmet")?.gameObject;
            Assert.NotNull(helmet);
            helmet.name = "GoldenHelmet";
            PrefabUtility.RecordPrefabInstancePropertyModifications(helmet);
            instance.AddComponent<BoxCollider>();

            static byte[] BuildGoIdReq(string id)
            {
                using var ms = new MemoryStream();
                using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    w.Write(MagicOpReq);
                    WriteStr(w, id);
                }
                return ms.ToArray();
            }

            static byte[] BuildOverrideActionReq(string id)
            {
                using var ms = new MemoryStream();
                using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
                {
                    w.Write(MagicOpReq);
                    WriteStr(w, id);
                    w.Write((byte)0); // targetId = None (All)
                    w.Write((byte)0); // propPath = None (All)
                }
                return ms.ToArray();
            }

            // Inspect overrides -> binary response succeeds and contains original assetValue ("Helmet") + "GoldenHelmet".
            var ovBytes = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabOverridesGet, BuildGoIdReq(instance.GetInstanceID().ToString()));
            Assert.True(DecodeOpResp(ovBytes).Ok);
            string ovUtf8 = Encoding.UTF8.GetString(ovBytes);
            Assert.Contains("assetValue", ovUtf8);
            Assert.Contains("Helmet", ovUtf8);
            Assert.Contains("GoldenHelmet", ovUtf8);
            Assert.Contains("BoxCollider", ovUtf8);

            // Revert All removes the added component and restores Helmet's name.
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabOverrideRevert, BuildOverrideActionReq(instance.GetInstanceID().ToString()))).Ok);
            Assert.Null(instance.GetComponent<BoxCollider>());
            Assert.Equal("Helmet", helmet.name);

            // Re-add BoxCollider and Apply All -> source prefab asset now has BoxCollider!
            instance.AddComponent<BoxCollider>();
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabOverrideApply, BuildOverrideActionReq(instance.GetInstanceID().ToString()))).Ok);
            var reloadedAsset = AssetDatabase.LoadAssetAtPath<GameObject>(PrefabPath);
            Assert.NotNull(reloadedAsset.GetComponent<BoxCollider>());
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

        [Fact]
        public void PrefabStage_IsolatedStudioLightSurvivesMainLightPositionLookup()
        {
            // Control outside isolated Prefab Stage: no directional light -> Vector4.zero.
            bool prevIso = LightingGlobals.UsePrefabIsolationEnvironment;
            ulong prevMask = LightingGlobals.ActiveSceneCullingMask;
            try
            {
                LightingGlobals.UsePrefabIsolationEnvironment = false;
                Assert.Equal(Vector4.zero, LightingGlobals.MainLightPosition(null));

                // Inside isolated Prefab Stage with no directional light: MainLightPosition(null)
                // returns the normalized studio key-light direction so RenderShadows never clobbers
                // _WorldSpaceLightPos0 back to zero.
                LightingGlobals.UsePrefabIsolationEnvironment = true;
                var studioPos = LightingGlobals.MainLightPosition(null);
                Assert.Equal(LightingGlobals.PrefabIsolationStudioLightPos, studioPos);
                Assert.True(new Vector3(studioPos.x, studioPos.y, studioPos.z).sqrMagnitude > 0.99f);
                var globals = new List<(string Name, Vector4 Value)>();
                var kws = new List<string>();
                LightingGlobals.ActiveSceneCullingMask = 1UL << 50; // empty isolated preview scene mask
                LightingGlobals.Collect(globals, kws);
                Assert.Contains(globals, g => g.Name == "_WorldSpaceLightPos0" && g.Value == studioPos);
                Assert.Contains(globals, g => g.Name == "unity_OcclusionMaskSelector" && g.Value == new Vector4(1f, 0f, 0f, 0f));
            }
            finally
            {
                LightingGlobals.UsePrefabIsolationEnvironment = prevIso;
                LightingGlobals.ActiveSceneCullingMask = prevMask;
            }
        }

        [Fact]
        public void PrefabStage_NestedInContextHidesParentStageNestedInstanceAndNavigatesBack()
        {
            // Register NestedParent.prefab alongside existing StageHero.prefab (used as nested child prefab).
            const string childPath = PrefabPath;
            const string parentPath = "Assets/NestedParent.prefab";
            string parentGuid = Guid.NewGuid().ToString("N");
            var parentFile = new LoadedFile { Path = parentPath, Guid = parentGuid };
            using (ObjectRegistry.AsAssets())
            {
                var pRoot = MakeAssetGo(parentFile, "NestedParent", null, 500);
                MakeAssetGo(parentFile, "ParentSibling", pRoot.transform, 600);
                parentFile.MainObject = pRoot;
                parentFile.Roots.Add(pRoot);
            }
            AssetDatabaseRuntime.AddLoaded(parentFile);
            m_Files.Add(parentFile);
            Assert.True(PrefabAssets.Save(parentFile));
            File.WriteAllText(Path.Combine(m_Project, parentPath + ".meta"), $"fileFormatVersion: 2\nguid: {parentGuid}\n");
            AssetDatabase.Refresh();

            var childAsset = AssetDatabase.LoadMainAssetAtPath(childPath) as GameObject;
            Assert.NotNull(childAsset);

            // Populate NestedParent.prefab with a nested StageHero prefab instance via PrefabContents.
            var parentContents = PrefabUtility.LoadPrefabContents(parentPath);
            var nestedChildInst = (GameObject)PrefabUtility.InstantiatePrefab(childAsset, parentContents.transform);
            nestedChildInst.name = "NestedChildInstance";
            PrefabUtility.SaveAsPrefabAsset(parentContents, parentPath, out bool parentSaved);
            PrefabUtility.UnloadPrefabContents(parentContents);
            Assert.True(parentSaved);

            var parentAsset = AssetDatabase.LoadMainAssetAtPath(parentPath) as GameObject;
            Assert.NotNull(parentAsset);
            var mainParentInst = (GameObject)PrefabUtility.InstantiatePrefab(parentAsset);
            m_Made.Add(mainParentInst);

            // 1. Open NestedParent InContext from MainStage.
            var parentStage = PrefabStageUtility.OpenPrefab(parentPath, mainParentInst, PrefabStage.Mode.InContext);
            Assert.NotNull(parentStage);
            Assert.Equal(2, StageNavigationManager.instance.stageHistory.Count);
            var parentNestedTr = parentStage.prefabContentsRoot.transform.Find("NestedChildInstance");
            var parentSiblingTr = parentStage.prefabContentsRoot.transform.Find("ParentSibling");
            Assert.NotNull(parentNestedTr);
            Assert.NotNull(parentSiblingTr);

            // 2. Open nested StageHero InContext from inside NestedParent -> 3-level breadcrumb stack.
            var nestedStage = PrefabStageUtility.OpenPrefab(childPath, parentNestedTr.gameObject, PrefabStage.Mode.InContext);
            Assert.NotNull(nestedStage);
            Assert.Equal(3, StageNavigationManager.instance.stageHistory.Count);

            ulong combinedMask = nestedStage.GetCombinedSceneCullingMaskForCamera();
            // Active nested prefab root IS visible, parent's non-opened sibling IS visible,
            // and the opened nested instance inside ParentPrefab MUST be hidden (no Z-fighting!).
            Assert.NotEqual(0UL, nestedStage.prefabContentsRoot.EffectiveSceneCullingMask & combinedMask);
            Assert.NotEqual(0UL, parentSiblingTr.gameObject.EffectiveSceneCullingMask & combinedMask);
            Assert.Equal(0UL, parentNestedTr.gameObject.EffectiveSceneCullingMask & combinedMask);
            Assert.Equal(0UL, mainParentInst.EffectiveSceneCullingMask & combinedMask);

            // 3. StageNavigateTo(1) returns to NestedParent and unhides parentNestedTr.
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpStageNavigateTo, BuildNavigateToReq(1))).Ok);
            Assert.Equal(2, StageNavigationManager.instance.stageHistory.Count);
            Assert.Same(parentStage, StageUtility.GetCurrentStage());
            ulong parentCombined = parentStage.GetCombinedSceneCullingMaskForCamera();
            Assert.NotEqual(0UL, parentNestedTr.gameObject.EffectiveSceneCullingMask & parentCombined);

            // Exit back to MainStage.
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpStageNavigateTo, BuildNavigateToReq(0))).Ok);
            Assert.IsType<MainStage>(StageUtility.GetCurrentStage());
            Assert.Equal(0, StageUtility.HiddenForInContextEditingCount);
        }

        [Fact]
        public void PrefabStage_AtomicSaveBeforeCloseAndFormattedOverridesDiff()
        {
            // 1. Atomic saveBeforeExit = true saves dirty PrefabStage edits before closing.
            StageNavigationManager.instance.autoSave = false;
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditOpen, BuildOpenReq(PrefabPath))).Ok);
            var createResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpGameObjectCreate, BuildCreateChildReq("AtomicSavedChild")));
            Assert.True(createResp.Ok);
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            Assert.NotNull(stage);
            Assert.True(stage.hasUnsavedChanges);

            var closeResp = DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditClose, BuildCloseReq(saveBeforeExit: true)));
            Assert.True(closeResp.Ok);
            Assert.IsType<MainStage>(StageUtility.GetCurrentStage());
            string savedText = File.ReadAllText(Path.Combine(m_Project, PrefabPath));
            Assert.Contains("AtomicSavedChild", savedText);

            // 2. Overrides diff formats boolean & ObjectReference overrides symmetrically (not raw "1"/"").
            var assetRoot = AssetDatabase.LoadMainAssetAtPath(PrefabPath) as GameObject;
            Assert.NotNull(assetRoot);
            var inst = (GameObject)PrefabUtility.InstantiatePrefab(assetRoot);
            m_Made.Add(inst);
            var mr = inst.GetComponentInChildren<MeshRenderer>() ?? inst.AddComponent<MeshRenderer>();
            // Use an override on a component that exists on the prefab asset (Transform.m_LocalScale.x + GameObject.m_IsActive).
            inst.SetActive(false);

            using var reqMs = new MemoryStream();
            using (var w = new BinaryWriter(reqMs, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicOpReq);
                WriteStr(w, inst.GetInstanceID().ToString());
            }
            byte[] ovBytes = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabOverridesGet, reqMs.ToArray());
            var ovResp = DecodeOpResp(ovBytes);
            Assert.True(ovResp.Ok);
            // Verify the binary payload contains formatted "true" and "false" for m_IsActive (not raw "0").
            string payloadStr = Encoding.UTF8.GetString(ovBytes);
            Assert.Contains("m_IsActive", payloadStr);
            Assert.Contains("true", payloadStr);
            Assert.Contains("false", payloadStr);
        }

        [Fact]
        public void SrpLightCulling_RespectsPreviewCameraEffectiveSceneCullingMask()
        {
            // Main-scene directional light vs Preview-scene directional light with ActiveSceneCullingMask left at GameViewObjects.
            var mainLightGo = new GameObject("MainSceneOnlyLight");
            m_Made.Add(mainLightGo);
            var mainLight = mainLightGo.AddComponent<Light>();
            mainLight.type = LightType.Directional;
            mainLight.intensity = 1.5f;

            var previewScene = EditorSceneManager.NewPreviewScene();
            try
            {
                var previewLightGo = new GameObject("PreviewSceneOnlyLight");
                SceneManager.MoveGameObjectToScene(previewLightGo, previewScene);
                var previewLight = previewLightGo.AddComponent<Light>();
                previewLight.type = LightType.Directional;
                previewLight.intensity = 2.0f;

                var camGo = new GameObject("PreviewCam");
                m_Made.Add(camGo);
                var cam = camGo.AddComponent<Camera>();
                cam.overrideSceneCullingMask = previewScene.Data.CullingMask;

                ulong prevGlobalMask = LightingGlobals.ActiveSceneCullingMask;
                try
                {
                    LightingGlobals.ActiveSceneCullingMask = SceneConstants.GameViewObjects;
                    Assert.True(cam.TryGetCullingParameters(out var cullParams));
                    var ctx = new UnityEngine.Rendering.ScriptableRenderContext();
                    var results = ctx.Cull(ref cullParams);
                    bool sawPreview = false, sawMain = false;
                    for (int i = 0; i < results.visibleLights.Length; i++)
                    {
                        var l = results.visibleLights[i].light;
                        if (ReferenceEquals(l, previewLight)) sawPreview = true;
                        if (ReferenceEquals(l, mainLight)) sawMain = true;
                    }
                    Assert.True(sawPreview, "Preview-scene light must be visible to SRP camera with preview sceneCullingMask");
                    Assert.False(sawMain, "Main-scene light must be culled out for SRP camera with preview sceneCullingMask");
                }
                finally
                {
                    LightingGlobals.ActiveSceneCullingMask = prevGlobalMask;
                }
            }
            finally
            {
                EditorSceneManager.ClosePreviewScene(previewScene);
            }
        }

        [Fact]
        public void PrefabStage_NestedBreadcrumbJumpSavesDirtyAncestorAndDragDefersAutoSave()
        {
            const int OpUndoBeginGroup = 22;
            const int OpUndoEndGroup = 23;

            // 1. Register NestedParent.prefab holding a nested StageHero instance.
            const string parentPath = "Assets/NestedDirtyParent.prefab";
            string parentGuid = Guid.NewGuid().ToString("N");
            var parentFile = new LoadedFile { Path = parentPath, Guid = parentGuid };
            using (ObjectRegistry.AsAssets())
            {
                var seedRoot = MakeAssetGo(parentFile, "NestedDirtyParent", null, 600);
                parentFile.MainObject = seedRoot;
                parentFile.Roots.Add(seedRoot);
            }
            AssetDatabaseRuntime.AddLoaded(parentFile);
            m_Files.Add(parentFile);
            Assert.True(PrefabAssets.Save(parentFile));
            File.WriteAllText(Path.Combine(m_Project, parentPath + ".meta"), $"fileFormatVersion: 2\nguid: {parentGuid}\n");
            AssetDatabase.Refresh();

            var childAsset = AssetDatabase.LoadMainAssetAtPath(PrefabPath) as GameObject;
            var parentProto = new GameObject("NestedDirtyParent");
            var nestedInst = (GameObject)PrefabUtility.InstantiatePrefab(childAsset, parentProto.transform);
            nestedInst.name = "NestedChildRef";
            PrefabUtility.SaveAsPrefabAsset(parentProto, parentPath, out bool ok);
            Object.DestroyImmediate(parentProto);
            Assert.True(ok);

            var parentAsset = AssetDatabase.LoadMainAssetAtPath(parentPath) as GameObject;
            var mainParentInst = (GameObject)PrefabUtility.InstantiatePrefab(parentAsset);
            m_Made.Add(mainParentInst);

            // Turn Auto Save OFF, open Parent InContext, dirty it, then push clean NestedChild InContext.
            StageNavigationManager.instance.autoSave = false;
            var parentStage = PrefabStageUtility.OpenPrefab(parentPath, mainParentInst, PrefabStage.Mode.InContext);
            Assert.NotNull(parentStage);
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpGameObjectCreate, BuildCreateChildReq("DirtyAncestorMarker"))).Ok);
            Assert.True(parentStage.hasUnsavedChanges);

            var nestedTr = parentStage.prefabContentsRoot.transform.Find("NestedChildRef");
            Assert.NotNull(nestedTr);
            var childStage = PrefabStageUtility.OpenPrefab(PrefabPath, nestedTr.gameObject, PrefabStage.Mode.InContext);
            Assert.NotNull(childStage);
            Assert.False(childStage.hasUnsavedChanges);

            // Jumping directly to MainStage (index 0) with saveBeforeExit=true MUST save the dirty ancestor Parent!
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpStageNavigateTo, BuildNavigateToReq(0, saveBeforeExit: true))).Ok);
            Assert.IsType<MainStage>(StageUtility.GetCurrentStage());
            string parentDisk = File.ReadAllText(Path.Combine(m_Project, parentPath));
            Assert.Contains("DirtyAncestorMarker", parentDisk);

            // 2. With Auto Save ON, edits inside an active Undo drag group defer saving until OpUndoEndGroup.
            StageNavigationManager.instance.autoSave = true;
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpPrefabEditOpen, BuildOpenReq(PrefabPath))).Ok);
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            Assert.NotNull(stage);

            using (var msBegin = new MemoryStream())
            {
                using (var w = new BinaryWriter(msBegin, Encoding.UTF8, leaveOpen: true))
                {
                    w.Write(MagicOpReq);
                    WriteStr(w, "Drag");
                }
                Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpUndoBeginGroup, msBegin.ToArray())).Ok);
            }
            Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpGameObjectCreate, BuildCreateChildReq("DeferredDragChild"))).Ok);
            // Still dirty during drag (Auto Save did NOT hit disk mid-drag).
            Assert.True(stage.hasUnsavedChanges);
            Assert.DoesNotContain("DeferredDragChild", File.ReadAllText(Path.Combine(m_Project, PrefabPath)));

            using (var msEnd = new MemoryStream())
            {
                using (var w = new BinaryWriter(msEnd, Encoding.UTF8, leaveOpen: true))
                {
                    w.Write(MagicOpReq);
                    w.Write((byte)1); // collapse = true
                }
                Assert.True(DecodeOpResp(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpUndoEndGroup, msEnd.ToArray())).Ok);
            }
            // Flushed once on drag release!
            Assert.False(stage.hasUnsavedChanges);
            Assert.Contains("DeferredDragChild", File.ReadAllText(Path.Combine(m_Project, PrefabPath)));
        }
    }
}
