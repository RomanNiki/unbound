#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Unbound.Editor;
using Unbound.Host;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public class EditorGuiE013Tests : IDisposable
    {
        const uint MagicOpReq = 0x31514255;       // "UBQ1"
        const uint MagicOpResp = 0x31524255;      // "UBR1"
        const uint MagicCameraPatch = 0x31434255; // "UBC1"

        const int OpEditorCameraSet = 32;
        const int OpSceneDragPreview = 34;
        const int OpSceneDragCommit = 35;
        const int OpSceneMarqueeSelect = 36;

        readonly IDisposable m_Release = TestRelease.Pin(TestRelease.Measured);
        readonly string m_Project = Path.Combine(Path.GetTempPath(), "unbound-e013-" + Guid.NewGuid().ToString("N"));
        readonly string m_PrevProject = ProjectInfo.ProjectPath;
        readonly bool m_PrevPlaying = EditorSession.IsPlaying;
        readonly int m_PrevShading = EditModeView.ShadingMode;
        readonly bool m_PrevLighting = EditModeView.SceneLighting;
        readonly bool m_PrevAudio = EditModeView.SceneAudio;
        readonly bool m_PrevFx = EditModeView.EffectsEnabled;
        readonly bool m_PrevSkybox = EditModeView.ShowSkybox;
        readonly bool m_PrevFog = EditModeView.ShowFog;
        readonly bool m_PrevFlares = EditModeView.ShowFlares;
        readonly bool m_PrevParticles = EditModeView.ShowParticles;
        readonly bool m_PrevAnimMats = EditModeView.ShowAnimatedMaterials;
        readonly bool m_PrevPost = EditModeView.ShowPostProcessing;
        readonly bool m_PrevOutline = EditModeView.ShowSelectionOutline;
        readonly float m_PrevFlySpeed = EditModeView.FlySpeed;
        readonly bool m_PrevLock = EditModeView.LockToSelected;
        readonly byte m_PrevGridPlane = EditModeView.GridPlane;
        readonly bool m_PrevSnap = EditModeView.SnapEnabled;
        readonly bool m_Prev2D = EditModeView.Is2DMode;
        readonly Tool m_PrevTool = Tools.current;
        readonly List<Object> m_CreatedObjects = new();
        readonly List<string> m_CreatedAssetPaths = new();
        readonly List<LoadedFile> m_LoadedFiles = new();

        public EditorGuiE013Tests()
        {
            Directory.CreateDirectory(Path.Combine(m_Project, "Assets"));
            ProjectInfo.ProjectPath = m_Project;
            EditorSession.IsPlaying = false;
            AssetDatabase.Refresh();
            EditModeView.CancelInteraction();
            EditorGuiNativeBridge.ClearSceneDragPreviewState();
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
            Undo.ClearAll();
            Selection.objects = Array.Empty<Object>();
            SceneVisibilityManager.instance.ShowAll();
            SceneVisibilityManager.instance.EnableAllPicking();
        }

        public void Dispose()
        {
            EditModeView.CancelInteraction();
            EditModeView.DisposeBackingSceneView();
            EditorGuiNativeBridge.ClearSceneDragPreviewState();
            Selection.objects = Array.Empty<Object>();
            Undo.ClearAll();
            SceneVisibilityManager.instance.ShowAll();
            SceneVisibilityManager.instance.EnableAllPicking();

            EditModeView.ShadingMode = m_PrevShading;
            EditModeView.SceneLighting = m_PrevLighting;
            EditModeView.SceneAudio = m_PrevAudio;
            EditModeView.EffectsEnabled = m_PrevFx;
            EditModeView.ShowSkybox = m_PrevSkybox;
            EditModeView.ShowFog = m_PrevFog;
            EditModeView.ShowFlares = m_PrevFlares;
            EditModeView.ShowParticles = m_PrevParticles;
            EditModeView.ShowAnimatedMaterials = m_PrevAnimMats;
            EditModeView.ShowPostProcessing = m_PrevPost;
            EditModeView.ShowSelectionOutline = m_PrevOutline;
            EditModeView.FlySpeed = m_PrevFlySpeed;
            EditModeView.LockToSelected = m_PrevLock;
            EditModeView.GridPlane = m_PrevGridPlane;
            EditModeView.SnapEnabled = m_PrevSnap;
            EditModeView.Is2DMode = m_Prev2D;
            Tools.current = m_PrevTool;
            LightingGlobals.UseSceneHeadlight = false;
            LightingGlobals.SuppressFog = false;

            for (int i = 0; i < m_CreatedAssetPaths.Count; i++)
            {
                string p = m_CreatedAssetPaths[i];
                string g = AssetDatabase.AssetPathToGUID(p);
                var existing = AssetDatabase.LoadMainAssetAtPath(p);
                if (existing != null && !existing.m_Destroyed)
                {
                    EditorUtility.ClearDirty(existing);
                    Object.DestroyImmediate(existing, allowDestroyingAssets: true);
                }
                try { AssetDatabase.DeleteAsset(p); } catch { }
                if (!string.IsNullOrEmpty(g))
                {
                    AssetDatabase.RemoveCreatedForDomainReload(g);
                    AssetDatabaseRuntime.Invalidate(g);
                }
            }
            for (int i = m_CreatedObjects.Count - 1; i >= 0; i--)
            {
                var obj = m_CreatedObjects[i];
                if (obj != null && !obj.m_Destroyed)
                {
                    EditorUtility.ClearDirty(obj);
                    Object.DestroyImmediate(obj, allowDestroyingAssets: true);
                }
            }
            for (int i = 0; i < m_LoadedFiles.Count; i++)
                AssetDatabaseRuntime.Invalidate(m_LoadedFiles[i].Guid);
            ProjectInfo.ProjectPath = m_PrevProject;
            EditorSession.IsPlaying = m_PrevPlaying;
            try { Directory.Delete(m_Project, recursive: true); } catch { }
            m_Release.Dispose();
        }

        static byte[] BuildReq(Action<BinaryWriter> write)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(MagicOpReq);
                write(w);
            }
            return ms.ToArray();
        }

        static void WriteUtf8(BinaryWriter w, string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            w.Write((uint)bytes.Length);
            w.Write(bytes);
        }

        static void AssertOpOk(byte[] respBytes)
        {
            using var ms = new MemoryStream(respBytes);
            using var r = new BinaryReader(ms, Encoding.UTF8);
            Assert.Equal(MagicOpResp, r.ReadUInt32());
            byte status = r.ReadByte();
            Assert.Equal(0, status);
        }

        GameObject CreateCube(string name, Vector3 pos, Vector3? scale = null)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.position = pos;
            if (scale.HasValue) go.transform.localScale = scale.Value;
            m_CreatedObjects.Add(go);
            return go;
        }

        static Camera ConfigureViewCamera(Vector3 pos, Vector3 lookAt)
        {
            var cam = EditModeView.EnsureCamera();
            cam.orthographic = false;
            cam.fieldOfView = 60f;
            cam.nearClipPlane = 0.1f;
            cam.farClipPlane = 500f;
            cam.pixelRect = new Rect(0f, 0f, 1000f, 600f);
            cam.transform.position = pos;
            cam.transform.LookAt(lookAt);
            EditModeView.SyncFromCameraTransform();
            return cam;
        }

        [Fact]
        public void TypedEditorCameraPatch_BinaryRoundTrip_AppliesAllSceneViewControlsAndFx()
        {
            var cam = EditModeView.EnsureCamera();
            var sv = EditModeView.SyncBackingSceneView(cam);
            Assert.NotNull(sv);

            // Set bits: position(0), euler(1), fov(2), showSelectionOutline(6), showSkybox(11),
            // showFog(12), showFlares(13), showParticles(14), showAnimatedMaterials(15),
            // showPostProcessing(16), effectsEnabled(17), sceneLighting(18), sceneAudio(19),
            // shadingMode(21), flySpeed(26), gridPlane(42).
            ulong mask = (1UL << 0) | (1UL << 1) | (1UL << 2) | (1UL << 6)
                | (1UL << 11) | (1UL << 12) | (1UL << 13) | (1UL << 14) | (1UL << 15)
                | (1UL << 16) | (1UL << 17) | (1UL << 18) | (1UL << 19)
                | (1UL << 21) | (1UL << 26) | (1UL << 42);

            byte[] req = BuildReq(w =>
            {
                w.Write(MagicCameraPatch);
                w.Write(mask);
                // 0: position
                w.Write(1.5f); w.Write(4.0f); w.Write(-8.5f);
                // 1: euler
                w.Write(15.0f); w.Write(30.0f); w.Write(0.0f);
                // 2: fov
                w.Write(72.0f);
                // 6: showSelectionOutline
                w.Write((byte)0);
                // 11..17: FX flags
                w.Write((byte)0); // skybox
                w.Write((byte)0); // fog
                w.Write((byte)0); // flares
                w.Write((byte)0); // particles
                w.Write((byte)0); // animated materials
                w.Write((byte)0); // post processing
                w.Write((byte)1); // effectsEnabled
                // 18: sceneLighting = false
                w.Write((byte)0);
                // 19: sceneAudio = true
                w.Write((byte)1);
                // 21: shadingMode = 2 (ShadedWireframe)
                w.Write(2);
                // 26: flySpeed = 14.5
                w.Write(14.5f);
                // 42: gridPlane = 1 (X / YZ)
                w.Write((byte)1);
            });

            byte[] resp = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpEditorCameraSet, req);
            AssertOpOk(resp);

            Assert.Equal(1.5f, cam.transform.position.x, 3);
            Assert.Equal(4.0f, cam.transform.position.y, 3);
            Assert.Equal(-8.5f, cam.transform.position.z, 3);
            Assert.Equal(72.0f, cam.fieldOfView, 2);
            Assert.False(EditModeView.ShowSelectionOutline);
            Assert.False(EditModeView.ShowSkybox);
            Assert.False(EditModeView.ShowFog);
            Assert.False(EditModeView.ShowFlares);
            Assert.False(EditModeView.ShowParticles);
            Assert.False(EditModeView.ShowAnimatedMaterials);
            Assert.False(EditModeView.ShowPostProcessing);
            Assert.False(EditModeView.SceneLighting);
            Assert.True(EditModeView.SceneAudio);
            Assert.Equal(2, EditModeView.ShadingMode);
            Assert.Equal(14.5f, EditModeView.FlySpeed, 3);
            Assert.Equal(1, EditModeView.GridPlane);

            Assert.Equal(DrawCameraMode.TexturedWire, sv!.cameraMode.drawMode);
            Assert.False(sv.sceneLighting);
            Assert.False(sv.sceneViewState.fogEnabled);
            Assert.False(sv.sceneViewState.skyboxEnabled);
            Assert.False(sv.sceneViewState.flaresEnabled);
            Assert.False(sv.sceneViewState.particleSystemsEnabled);
            Assert.False(sv.sceneViewState.imageEffectsEnabled);
        }

        [Fact]
        public void SceneLightingHeadlightAndFogSuppression_OverrideLightingGlobalsAndForwardLights()
        {
            var prevFog = RenderSettings.fog;
            var prevFogMode = RenderSettings.fogMode;
            var prevSun = RenderSettings.sun;
            var prevIso = LightingGlobals.UsePrefabIsolationEnvironment;
            var prevMask = LightingGlobals.ActiveSceneCullingMask;
            var lightGo = new GameObject("RedSun");
            m_CreatedObjects.Add(lightGo);
            var dirLight = lightGo.AddComponent<Light>();
            dirLight.type = LightType.Directional;
            dirLight.color = Color.red;
            dirLight.intensity = 2.0f;
            lightGo.transform.rotation = Quaternion.Euler(50f, -30f, 0f);

            var ptGo = new GameObject("ExtraPoint");
            m_CreatedObjects.Add(ptGo);
            var ptLight = ptGo.AddComponent<Light>();
            ptLight.type = LightType.Point;
            ptLight.intensity = 3.0f;

            try
            {
                RenderSettings.sun = dirLight;
                RenderSettings.fog = true;
                RenderSettings.fogMode = FogMode.Linear;

                var cam = ConfigureViewCamera(new Vector3(0f, 3f, -10f), Vector3.zero);
                cam.overrideSceneCullingMask = 0UL;
                var vecs = new List<(string Name, Vector4 Value)>();
                var kws = new List<string>();

                // Control: SceneLighting ON, Fog ON -> uses RedSun and emits FOG_LINEAR.
                LightingGlobals.UsePrefabIsolationEnvironment = false;
                LightingGlobals.ActiveSceneCullingMask = cam.EffectiveSceneCullingMask;
                LightingGlobals.UseSceneHeadlight = false;
                LightingGlobals.SuppressFog = false;
                LightingGlobals.Collect(vecs, kws);
                var sceneColor = vecs.Find(p => p.Name == "_LightColor0").Value;
                Assert.True(sceneColor.x > sceneColor.y + 0.5f, "Expected red directional scene light when SceneLighting is ON");
                Assert.Contains("FOG_LINEAR", kws);
                ForwardLights.BeginCamera(cam);
                Assert.True(ForwardLights.Any);

                // SceneLighting OFF + Fog OFF -> headlight points along -cam.forward, neutral white light, no fog, no extra lights.
                vecs.Clear();
                kws.Clear();
                LightingGlobals.UseSceneHeadlight = true;
                LightingGlobals.SceneHeadlightDirection = -cam.transform.forward;
                LightingGlobals.SuppressFog = true;
                LightingGlobals.Collect(vecs, kws);

                var headDir = vecs.Find(p => p.Name == "_WorldSpaceLightPos0").Value;
                var expectedDir = -cam.transform.forward.normalized;
                Assert.Equal(expectedDir.x, headDir.x, 3);
                Assert.Equal(expectedDir.y, headDir.y, 3);
                Assert.Equal(expectedDir.z, headDir.z, 3);

                var headCol = vecs.Find(p => p.Name == "_LightColor0").Value;
                Assert.Equal(headCol.x, headCol.y, 3);
                Assert.Equal(headCol.y, headCol.z, 3);
                Assert.True(headCol.x > 0.5f);
                Assert.DoesNotContain("FOG_LINEAR", kws);

                ForwardLights.BeginCamera(cam);
                Assert.False(ForwardLights.Any);
                Assert.Null(ForwardLights.Main);
            }
            finally
            {
                RenderSettings.sun = prevSun;
                RenderSettings.fog = prevFog;
                RenderSettings.fogMode = prevFogMode;
                LightingGlobals.UsePrefabIsolationEnvironment = prevIso;
                LightingGlobals.ActiveSceneCullingMask = prevMask;
            }
        }

        [Fact]
        public void BoxMarqueeMultiSelect_ReplaceAddToggle_AndRespectsSceneVisibility()
        {
            var cam = ConfigureViewCamera(new Vector3(0f, 0f, -12f), Vector3.zero);
            var left = CreateCube("LeftCube", new Vector3(-4f, 0f, 0f));
            var center = CreateCube("CenterCube", new Vector3(0f, 0f, 0f));
            var right = CreateCube("RightCube", new Vector3(4f, 0f, 0f));

            float uLeft = cam.WorldToViewportPoint(left.transform.position).x;
            float uCenter = cam.WorldToViewportPoint(center.transform.position).x;
            float uRight = cam.WorldToViewportPoint(right.transform.position).x;
            float midLC = (uLeft + uCenter) * 0.5f;
            float midCR = (uCenter + uRight) * 0.5f;

            // Hide RightCube via SceneVisibilityManager -> marquee must skip it.
            SceneVisibilityManager.instance.Hide(right, includeDescendants: false);

            // Mode 0 (Replace) across entire viewport -> selects LeftCube and CenterCube only.
            byte[] reqAll = BuildReq(w =>
            {
                w.Write(0.0f); w.Write(0.0f); w.Write(1.0f); w.Write(1.0f); w.Write((byte)0);
            });
            AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneMarqueeSelect, reqAll));
            Assert.Contains(left, Selection.objects);
            Assert.Contains(center, Selection.objects);
            Assert.DoesNotContain(right, Selection.objects);

            // Unhide RightCube; narrow marquee on left region -> Replace selects only LeftCube.
            SceneVisibilityManager.instance.Show(right, includeDescendants: false);
            byte[] reqLeft = BuildReq(w =>
            {
                w.Write(0.0f); w.Write(0.0f); w.Write(midLC); w.Write(1.0f); w.Write((byte)0);
            });
            AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneMarqueeSelect, reqLeft));
            Assert.Single(Selection.objects);
            Assert.Same(left, Selection.activeGameObject);

            // Mode 1 (Add / Shift) on right region -> adds RightCube while keeping LeftCube.
            byte[] reqRightAdd = BuildReq(w =>
            {
                w.Write(midCR); w.Write(0.0f); w.Write(1.0f); w.Write(1.0f); w.Write((byte)1);
            });
            AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneMarqueeSelect, reqRightAdd));
            Assert.Equal(2, Selection.objects.Length);
            Assert.Contains(left, Selection.objects);
            Assert.Contains(right, Selection.objects);

            // Mode 2 (Toggle / Ctrl) over Left + Center -> removes LeftCube, adds CenterCube, keeps RightCube.
            byte[] reqToggle = BuildReq(w =>
            {
                w.Write(0.0f); w.Write(0.0f); w.Write(midCR); w.Write(1.0f); w.Write((byte)2);
            });
            AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneMarqueeSelect, reqToggle));
            string selNames = string.Join(", ", Array.ConvertAll(Selection.objects, o => o != null ? o.name : "<null>"));
            Assert.True(Selection.objects.Length == 2,
                $"Expected 2 selected objects [CenterCube, RightCube] (uLeft={uLeft:F3}, uCenter={uCenter:F3}, uRight={uRight:F3}, midCR={midCR:F3}), got [{selNames}]");
            Assert.DoesNotContain(left, Selection.objects);
            Assert.Contains(center, Selection.objects);
            Assert.Contains(right, Selection.objects);
        }

        [Fact]
        public void VertexSnap_SnapsClosestSourceVertexToTargetVertexWithSingleUndo()
        {
            var cam = ConfigureViewCamera(new Vector3(1.5f, 2f, -10f), new Vector3(1.5f, 0f, 0f));
            var source = CreateCube("SnapSource", new Vector3(0f, 0f, 0f));
            var target = CreateCube("SnapTarget", new Vector3(3f, 0f, 0f));
            Selection.activeGameObject = source;
            Tools.current = Tool.Move;

            // Source +X/+Y/-Z corner is (0.5, 0.5, -0.5); Target -X/+Y/-Z corner is (2.5, 0.5, -0.5).
            Vector3 srcSp = cam.WorldToScreenPoint(new Vector3(0.5f, 0.5f, -0.5f));
            Vector3 dstSp = cam.WorldToScreenPoint(new Vector3(2.5f, 0.5f, -0.5f));

            bool snapped = EditModeView.TrySnapSelectionVertexToTarget(
                cam,
                new Vector2(srcSp.x, srcSp.y),
                new Vector2(dstSp.x, dstSp.y),
                out Vector3 delta);

            Assert.True(snapped);
            Assert.Equal(2.0f, delta.x, 3);
            Assert.Equal(0.0f, delta.y, 3);
            Assert.Equal(0.0f, delta.z, 3);
            Assert.Equal(2.0f, source.transform.position.x, 3);
            Assert.Equal(0.0f, source.transform.position.y, 3);

            // Single Undo restores exact starting position.
            Undo.PerformUndo();
            Assert.Equal(0.0f, source.transform.position.x, 3);
            Assert.Equal(0.0f, source.transform.position.y, 3);
            Assert.Equal(0.0f, source.transform.position.z, 3);
        }

        [Fact]
        public void SurfaceSnap_SnapsSelectionOntoTargetSurfaceIgnoringSelfWithSingleUndo()
        {
            var cam = ConfigureViewCamera(new Vector3(0f, 8f, -8f), Vector3.zero);
            var floor = CreateCube("Floor", new Vector3(0f, -0.5f, 0f), new Vector3(20f, 1f, 20f));
            var mover = CreateCube("Mover", new Vector3(0f, 4f, 0f));
            Selection.activeGameObject = mover;
            Tools.current = Tool.Move;

            Vector3 floorTopScreen = cam.WorldToScreenPoint(new Vector3(1.25f, 0f, 0.5f));
            bool ok = EditModeView.TrySurfaceSnapSelection(cam, new Vector2(floorTopScreen.x, floorTopScreen.y), out Vector3 hit);

            Assert.True(ok);
            Assert.Equal(0.0f, hit.y, 2);
            Assert.Equal(hit.x, mover.transform.position.x, 3);
            Assert.Equal(hit.y, mover.transform.position.y, 3);
            Assert.Equal(hit.z, mover.transform.position.z, 3);

            Undo.PerformUndo();
            Assert.Equal(4.0f, mover.transform.position.y, 3);
            Assert.NotNull(floor);
        }

        [Fact]
        public void FlySpeedScrollScaling_AndContinuousShiftFLockToSelected()
        {
            float faster = EditModeView.ScaleFlySpeedByScroll(6f, 2f);
            float slower = EditModeView.ScaleFlySpeedByScroll(6f, -2f);
            Assert.True(faster > 6f);
            Assert.True(slower < 6f);
            Assert.Equal(100f, EditModeView.ScaleFlySpeedByScroll(95f, 10f), 3);
            Assert.Equal(0.25f, EditModeView.ScaleFlySpeedByScroll(0.3f, -10f), 3);

            EditModeView.ComputeFlyStep(Vector3.zero, 0f, 0f, Vector2.zero, Vector3.forward, false, 1f, 10f,
                out var slowPos, out _, out _, out _, baseFlySpeed: 4f);
            EditModeView.ComputeFlyStep(Vector3.zero, 0f, 0f, Vector2.zero, Vector3.forward, false, 1f, 10f,
                out var fastPos, out _, out _, out _, baseFlySpeed: 20f);
            Assert.True(fastPos.z > slowPos.z * 4f);

            // Continuous Shift+F tracking follows moving target preserving camera offset.
            var cam = ConfigureViewCamera(new Vector3(0f, 5f, -10f), Vector3.zero);
            var runner = CreateCube("Runner", new Vector3(1f, 0f, 2f));
            Selection.activeGameObject = runner;
            EditModeView.LockToSelected = true;

            Vector3 initialOffset = cam.transform.position - runner.transform.position;
            runner.transform.position = new Vector3(6f, 2f, 5f);
            EditModeView.UpdateLockToSelected();
            Vector3 afterStep1 = cam.transform.position - runner.transform.position;
            Assert.Equal(initialOffset.x, afterStep1.x, 3);
            Assert.Equal(initialOffset.y, afterStep1.y, 3);
            Assert.Equal(initialOffset.z, afterStep1.z, 3);

            runner.transform.position = new Vector3(10f, -1f, 9f);
            EditModeView.UpdateLockToSelected();
            Vector3 afterStep2 = cam.transform.position - runner.transform.position;
            Assert.Equal(initialOffset.x, afterStep2.x, 3);
            Assert.Equal(initialOffset.y, afterStep2.y, 3);
            Assert.Equal(initialOffset.z, afterStep2.z, 3);
        }

        [Fact]
        public void SceneDragPreviewAndCommit_PrefabAndMaterial_RespectRaycastAndSingleUndo()
        {
            var cam = ConfigureViewCamera(new Vector3(0f, 6f, -8f), Vector3.zero);
            var floor = CreateCube("DropFloor", new Vector3(0f, -0.5f, 0f), new Vector3(20f, 1f, 20f));
            var floorRenderer = floor.GetComponent<MeshRenderer>()!;
            var originalMat = floorRenderer.sharedMaterial;

            // Create a real .prefab and .mat asset inside the temp project.
            string prefabPath = "Assets/DropSphere.prefab";
            string prefabGuid = Guid.NewGuid().ToString("N");
            var prefabFile = new LoadedFile { Path = prefabPath, Guid = prefabGuid };
            using (ObjectRegistry.AsAssets())
            {
                var pRoot = new GameObject("DropSphere", bare: true) { m_IsActive = true, m_IsPrefabAsset = true, IsPersistentAsset = true };
                var t = (Transform)ComponentFactory.Create(typeof(Transform), pRoot, deserializing: true);
                t.IsPersistentAsset = true;
                t.localPosition = Vector3.zero;
                t.localRotation = Quaternion.identity;
                t.localScale = Vector3.one;
                pRoot.m_Transform = t;
                pRoot.m_Components.Add(t);
                prefabFile.Objects[100] = pRoot;
                prefabFile.Objects[101] = t;
                prefabFile.MainObject = pRoot;
                prefabFile.Roots.Add(pRoot);
                m_CreatedObjects.Add(pRoot);
            }
            AssetDatabaseRuntime.AddLoaded(prefabFile);
            m_LoadedFiles.Add(prefabFile);
            m_CreatedAssetPaths.Add(prefabPath);
            Assert.True(PrefabAssets.Save(prefabFile));
            File.WriteAllText(Path.Combine(m_Project, prefabPath + ".meta"), $"fileFormatVersion: 2\nguid: {prefabGuid}\n");

            var dropShader = ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/E013DropMat\" { Properties { _Color (\"Color\", Color) = (0,1,1,1) } SubShader { Pass {} } }",
                false);
            m_CreatedObjects.Add(dropShader);
            var dropMat = new Material(dropShader);
            dropMat.name = "DropHighlightMat";
            dropMat.color = Color.cyan;
            string matPath = "Assets/DropHighlightMat.mat";
            AssetDatabase.CreateAsset(dropMat, matPath);
            m_CreatedAssetPaths.Add(matPath);
            m_CreatedObjects.Add(dropMat);
            AssetDatabase.Refresh();
            var prefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
            Assert.NotNull(prefabAsset);

            int initialRootCount = SceneRegistry.Active!.Roots.Count;

            // 1. Prefab drag preview places hidden ghost; cancel removes it with zero leftover roots.
            byte[] previewPrefabReq = BuildReq(w =>
            {
                WriteUtf8(w, prefabPath);
                w.Write(0.5f); w.Write(0.5f); w.Write((byte)0);
            });
            AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneDragPreview, previewPrefabReq));

            byte[] cancelReq = BuildReq(w =>
            {
                WriteUtf8(w, "");
                w.Write(0f); w.Write(0f); w.Write((byte)1);
            });
            AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneDragPreview, cancelReq));
            Assert.Equal(initialRootCount, SceneRegistry.Active!.Roots.Count);

            // 2. Prefab drag commit raycasts onto floor (y ≈ 0) in 1 Undo step.
            AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneDragPreview, previewPrefabReq));
            byte[] commitPrefabReq = BuildReq(w =>
            {
                WriteUtf8(w, prefabPath);
                w.Write(0.5f); w.Write(0.5f);
            });
            AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneDragCommit, commitPrefabReq));
            Assert.Equal(initialRootCount + 1, SceneRegistry.Active!.Roots.Count);
            var spawned = Selection.activeGameObject;
            Assert.NotNull(spawned);
            Assert.Equal(0.0f, spawned!.transform.position.y, 2);

            Undo.PerformUndo();
            Assert.True(spawned.m_Destroyed);

            // 3. Material drag preview temporarily swaps sharedMaterial, cancel restores original.
            byte[] previewMatReq = BuildReq(w =>
            {
                WriteUtf8(w, matPath);
                w.Write(0.5f); w.Write(0.5f); w.Write((byte)0);
            });
            AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneDragPreview, previewMatReq));
            Assert.NotNull(floorRenderer.sharedMaterial);
            Assert.Equal("DropHighlightMat", floorRenderer.sharedMaterial!.name);

            AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneDragPreview, cancelReq));
            Assert.Same(originalMat, floorRenderer.sharedMaterial);

            // 4. Material drag commit assigns material with 1 Undo step.
            AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneDragPreview, previewMatReq));
            byte[] commitMatReq = BuildReq(w =>
            {
                WriteUtf8(w, matPath);
                w.Write(0.5f); w.Write(0.5f);
            });
            AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneDragCommit, commitMatReq));
            Assert.NotNull(floorRenderer.sharedMaterial);
            Assert.Equal("DropHighlightMat", floorRenderer.sharedMaterial!.name);

            Undo.PerformUndo();
            Assert.Same(originalMat, floorRenderer.sharedMaterial);
            Assert.NotNull(cam);
        }

        [Fact]
        public void SceneHeadlight_OverridesGlobalsClearsSceneLightsAndProvidesNeutralProbe()
        {
            var sunGo = new GameObject("E013TestSun");
            m_CreatedObjects.Add(sunGo);
            var sun = sunGo.AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.color = new Color(1f, 0.1f, 0.05f, 1f);
            sun.intensity = 2.5f;
            sun.shadows = LightShadows.Soft;
            sunGo.transform.rotation = Quaternion.Euler(45f, 30f, 0f);

            var ptGo = new GameObject("E013TestPoint");
            m_CreatedObjects.Add(ptGo);
            var pt = ptGo.AddComponent<Light>();
            pt.type = LightType.Point;
            pt.intensity = 3f;
            pt.range = 20f;

            var cam = ConfigureViewCamera(new Vector3(0f, 3f, -6f), Vector3.zero);
            bool prevHeadlight = LightingGlobals.UseSceneHeadlight;
            var prevDir = LightingGlobals.SceneHeadlightDirection;
            try
            {
                // Control: with Scene Lighting ON (headlight false), ForwardLights sees the scene lights
                // and LightingGlobals collects the red sun light color.
                LightingGlobals.UseSceneHeadlight = false;
                ForwardLights.BeginCamera(cam);
                Assert.NotNull(ForwardLights.Main);
                Assert.NotEmpty(ForwardLights.Lights);

                var globalsOn = new List<(string Name, Vector4 Value)>();
                var kwsOn = new List<string>();
                LightingGlobals.Collect(globalsOn, kwsOn);
                var lightColorOn = globalsOn.Find(p => p.Name == "_LightColor0").Value;

                // Headlight ON (SceneLighting = false): ForwardLights suppresses scene lights,
                // LightingGlobals emits the neutral camera-attached headlight + neutral SH probe.
                LightingGlobals.UseSceneHeadlight = true;
                LightingGlobals.SceneHeadlightDirection = -cam.transform.forward;
                ForwardLights.BeginCamera(cam);
                Assert.Null(ForwardLights.Main);
                Assert.Empty(ForwardLights.Lights);

                var globalsOff = new List<(string Name, Vector4 Value)>();
                var kwsOff = new List<string>();
                LightingGlobals.Collect(globalsOff, kwsOff);
                var lightPosOff = globalsOff.Find(p => p.Name == "_WorldSpaceLightPos0").Value;
                var lightColorOff = globalsOff.Find(p => p.Name == "_LightColor0").Value;

                Vector3 expectedDir = (-cam.transform.forward).normalized;
                Assert.Equal(expectedDir.x, lightPosOff.x, 3);
                Assert.Equal(expectedDir.y, lightPosOff.y, 3);
                Assert.Equal(expectedDir.z, lightPosOff.z, 3);
                Assert.Equal(0f, lightPosOff.w, 3);
                // Neutral white-grey headlight differs sharply from the bright red scene sun.
                Assert.Equal(lightColorOff.x, lightColorOff.y, 3);
                Assert.Equal(lightColorOff.y, lightColorOff.z, 3);
                Assert.True(lightColorOff.x > 0.2f);
                Assert.True(Mathf.Abs(lightColorOn.x - lightColorOff.x) > 0.1f || Mathf.Abs(lightColorOn.z - lightColorOff.z) > 0.1f);

                // SceneHeadlightAmbientProbe must carry non-zero neutral ambient energy.
                LightingGlobals.SceneHeadlightAmbientProbe.ShaderConstants(
                    out var shAr, out var shAg, out var shAb, out _, out _, out _, out _);
                Assert.True(shAr.w > 0.01f && Mathf.Abs(shAr.w - shAg.w) < 1e-4f && Mathf.Abs(shAg.w - shAb.w) < 1e-4f);
            }
            finally
            {
                LightingGlobals.UseSceneHeadlight = prevHeadlight;
                LightingGlobals.SceneHeadlightDirection = prevDir;
                ForwardLights.BeginCamera(cam);
            }
        }

        [Fact]
        public void SceneViewportOverride_ControlsMarqueeAndDragCommitAspectProjection()
        {
            var cam = ConfigureViewCamera(new Vector3(0f, 0f, -10f), Vector3.zero);
            // Match the live Scene View camera's full-viewport rect so aspect tracks Screen temporary size.
            cam.rect = new Rect(0f, 0f, 1f, 1f);
            cam.ResetAspect();
            // At distance 10, fov 60 deg (halfH = 5.7735): x = +9.0 projects to u ~ 0.695 in a wide
            // 4:1 (1600x400) viewport, and to u ~ 2.06 (well outside) in a narrow 1:2 (200x400) viewport.
            var sideObj = CreateCube("SideAspectTarget", new Vector3(9.0f, 0f, 0f), Vector3.one * 0.6f);

            int prevW = EditModeView.SceneViewportWidth;
            int prevH = EditModeView.SceneViewportHeight;
            try
            {
                // Wide Scene viewport: marquee over [0.60..0.85, 0.35..0.65] MUST capture SideAspectTarget.
                EditModeView.SceneViewportWidth = 1600;
                EditModeView.SceneViewportHeight = 400;
                Selection.objects = Array.Empty<Object>();
                byte[] wideMarquee = BuildReq(w =>
                {
                    w.Write(0.60f); w.Write(0.35f); w.Write(0.85f); w.Write(0.65f); w.Write((byte)0);
                });
                AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneMarqueeSelect, wideMarquee));
                Assert.Contains(sideObj, Selection.gameObjects);

                // Narrow Scene viewport: the exact same normalized UV marquee MUST NOT capture SideAspectTarget.
                EditModeView.SceneViewportWidth = 200;
                EditModeView.SceneViewportHeight = 400;
                Selection.objects = Array.Empty<Object>();
                AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneMarqueeSelect, wideMarquee));
                Assert.DoesNotContain(sideObj, Selection.gameObjects);
            }
            finally
            {
                EditModeView.SceneViewportWidth = prevW;
                EditModeView.SceneViewportHeight = prevH;
            }
        }

        [Fact]
        public void SceneDragCommit_UsesCommitUvClearsOnErrorAndPreservesMultiMaterialSecondarySlots()
        {
            var cam = ConfigureViewCamera(new Vector3(0f, 8f, -10f), Vector3.zero);
            var floor = CreateCube("CommitUvFloor", new Vector3(0f, -0.5f, 0f), new Vector3(30f, 1f, 30f));
            var renderer = floor.GetComponent<MeshRenderer>()!;

            var shader = ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/E013SlotMat\" { Properties { _Color (\"Color\", Color) = (1,1,1,1) } SubShader { Pass {} } }",
                false);
            m_CreatedObjects.Add(shader);
            var matSlot0 = new Material(shader) { name = "Slot0Orig" };
            var matSlot1 = new Material(shader) { name = "Slot1Orig" };
            var matDrop = new Material(shader) { name = "SlotDropMat" };
            m_CreatedObjects.Add(matSlot0);
            m_CreatedObjects.Add(matSlot1);
            m_CreatedObjects.Add(matDrop);
            renderer.sharedMaterials = new[] { matSlot0, matSlot1 };

            string matPath = "Assets/SlotDropMat.mat";
            AssetDatabase.CreateAsset(matDrop, matPath);
            m_CreatedAssetPaths.Add(matPath);

            string prefabPath = "Assets/UvCommitCube.prefab";
            string prefabGuid = Guid.NewGuid().ToString("N");
            var prefabFile = new LoadedFile { Path = prefabPath, Guid = prefabGuid };
            using (ObjectRegistry.AsAssets())
            {
                var pRoot = new GameObject("UvCommitCube", bare: true) { m_IsActive = true, m_IsPrefabAsset = true, IsPersistentAsset = true };
                var t = (Transform)ComponentFactory.Create(typeof(Transform), pRoot, deserializing: true);
                t.IsPersistentAsset = true;
                t.localPosition = Vector3.zero;
                t.localRotation = Quaternion.identity;
                t.localScale = Vector3.one;
                pRoot.m_Transform = t;
                pRoot.m_Components.Add(t);
                prefabFile.Objects[100] = pRoot;
                prefabFile.Objects[101] = t;
                prefabFile.MainObject = pRoot;
                prefabFile.Roots.Add(pRoot);
                m_CreatedObjects.Add(pRoot);
            }
            AssetDatabaseRuntime.AddLoaded(prefabFile);
            m_LoadedFiles.Add(prefabFile);
            m_CreatedAssetPaths.Add(prefabPath);
            Assert.True(PrefabAssets.Save(prefabFile));
            File.WriteAllText(Path.Combine(m_Project, prefabPath + ".meta"), $"fileFormatVersion: 2\nguid: {prefabGuid}\n");
            AssetDatabase.Refresh();

            // 1. Preview at left UV (u=0.25), then commit at right UV (u=0.75): committed object must land on +X (honoring commit UV, not cached preview UV).
            byte[] previewLeft = BuildReq(w => { WriteUtf8(w, prefabPath); w.Write(0.25f); w.Write(0.5f); w.Write((byte)0); });
            byte[] commitRight = BuildReq(w => { WriteUtf8(w, prefabPath); w.Write(0.75f); w.Write(0.5f); });
            AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneDragPreview, previewLeft));
            AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneDragCommit, commitRight));
            var placed = Selection.activeGameObject;
            Assert.NotNull(placed);
            Assert.True(placed!.transform.position.x > 0.5f, $"Expected commit UV u=0.75 to place on +X, got {placed.transform.position}");
            Undo.PerformUndo();

            // 2. Preview on multi-material renderer modifies only slot 0, preserving slot 1, matching commit.
            byte[] previewMat = BuildReq(w => { WriteUtf8(w, matPath); w.Write(0.5f); w.Write(0.5f); w.Write((byte)0); });
            AssertOpOk(EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneDragPreview, previewMat));
            Assert.Equal("SlotDropMat", renderer.sharedMaterials[0].name);
            Assert.Same(matSlot1, renderer.sharedMaterials[1]);

            // 3. Invalid commit path still clears preview material so nothing leaks on error.
            byte[] badCommit = BuildReq(w => { WriteUtf8(w, "../escape.mat"); w.Write(0.5f); w.Write(0.5f); });
            byte[] badResp = EditorGuiNativeBridge.ExecuteGuiOpBytesForTests(OpSceneDragCommit, badCommit);
            Assert.NotEqual(0, badResp[4]); // status != 0 (error)
            Assert.Same(matSlot0, renderer.sharedMaterials[0]);
            Assert.Same(matSlot1, renderer.sharedMaterials[1]);
            Assert.NotNull(cam);
        }

        [Fact]
        public void SceneAudio_SyncsBackingSceneViewAndTogglesEditModePreviewSources()
        {
            var cam = ConfigureViewCamera(new Vector3(0f, 2f, -5f), Vector3.zero);
            var sv = EditModeView.SyncBackingSceneView(cam);
            Assert.NotNull(sv);

            var audioGo = new GameObject("E013SceneAudioSource");
            m_CreatedObjects.Add(audioGo);
            var src = audioGo.AddComponent<AudioSource>();
            var clip = AudioClip.Create("E013Tone", 1024, 1, 44100, false);
            m_CreatedObjects.Add(clip);
            src.clip = clip;
            src.playOnAwake = true;
            src.loop = true;
            src.Stop();

            EditModeView.SceneAudio = false;
            Assert.False(sv!.audioPlay);
            Assert.False(src.isPlaying);

            EditModeView.SceneAudio = true;
            Assert.True(sv.audioPlay);
            Assert.True(src.isPlaying);

            EditModeView.SceneAudio = false;
            Assert.False(sv.audioPlay);
            Assert.False(src.isPlaying);
        }
    }
}
