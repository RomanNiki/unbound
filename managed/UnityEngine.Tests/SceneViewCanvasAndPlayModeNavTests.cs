using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public sealed class SceneViewCanvasAndPlayModeNavTests
    {
        static void CleanupOpenScenes()
        {
            foreach (var scene in SceneRegistry.Loaded.ToArray())
            {
                if (scene == null || SceneRegistry.IsDontDestroyOnLoad(scene)) continue;
                foreach (var root in scene.Roots.ToArray())
                    if (root != null && !root.m_Destroyed) Object.DestroyImmediate(root);
            }
            Selection.objects = Array.Empty<Object>();
        }

        static Mesh MakeUnitQuadMesh()
        {
            var mesh = new Mesh();
            mesh.vertices = new[]
            {
                new Vector3(-50f, -50f, 0f),
                new Vector3(50f, -50f, 0f),
                new Vector3(50f, 50f, 0f),
                new Vector3(-50f, 50f, 0f),
            };
            mesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            mesh.RecalculateBounds();
            return mesh;
        }

        static GameObject CreateUiQuad(string name, Transform parent, Vector2 size, Vector2 anchoredPos, Mesh quadMesh, Material mat)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer));
            var rt = (RectTransform)go.transform;
            rt.SetParent(parent, worldPositionStays: false);
            rt.anchorMin = new Vector2(0.5f, 0.5f);
            rt.anchorMax = new Vector2(0.5f, 0.5f);
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.sizeDelta = size;
            rt.anchoredPosition = anchoredPos;
            var cr = go.GetComponent<CanvasRenderer>();
            cr.SetMesh(quadMesh);
            cr.materialCount = 1;
            cr.SetMaterial(mat, 0);
            cr.SetColor(Color.white);
            return go;
        }

        [Fact]
        public void DrawnCameraCanvasesIncludesAllRenderModesForSceneViewWithoutAffectingGameCameras()
        {
            CleanupOpenScenes();
            var camAGo = new GameObject("GameCamA");
            var camBGo = new GameObject("GameCamB");
            var sceneCamGo = new GameObject("SceneCam");
            var overlayGo = new GameObject("OverlayCanvas", typeof(RectTransform));
            var camCanvasAGo = new GameObject("CamCanvasA", typeof(RectTransform));
            var camCanvasBGo = new GameObject("CamCanvasB", typeof(RectTransform));
            var camCanvasNullGo = new GameObject("CamCanvasNull", typeof(RectTransform));
            var worldGo = new GameObject("WorldCanvas", typeof(RectTransform));
            var disabledGo = new GameObject("DisabledCanvas", typeof(RectTransform));
            try
            {
                var camA = camAGo.AddComponent<Camera>();
                camA.cameraType = CameraType.Game;
                var camB = camBGo.AddComponent<Camera>();
                camB.cameraType = CameraType.Game;
                var sceneCam = sceneCamGo.AddComponent<Camera>();
                sceneCam.cameraType = CameraType.SceneView;

                var overlay = overlayGo.AddComponent<Canvas>();
                overlay.renderMode = RenderMode.ScreenSpaceOverlay;

                var camCanvasA = camCanvasAGo.AddComponent<Canvas>();
                camCanvasA.renderMode = RenderMode.ScreenSpaceCamera;
                camCanvasA.worldCamera = camA;

                var camCanvasB = camCanvasBGo.AddComponent<Canvas>();
                camCanvasB.renderMode = RenderMode.ScreenSpaceCamera;
                camCanvasB.worldCamera = camB;

                var camCanvasNull = camCanvasNullGo.AddComponent<Canvas>();
                camCanvasNull.renderMode = RenderMode.ScreenSpaceCamera;
                camCanvasNull.worldCamera = null;

                var world = worldGo.AddComponent<Canvas>();
                world.renderMode = RenderMode.WorldSpace;

                var disabled = disabledGo.AddComponent<Canvas>();
                disabled.renderMode = RenderMode.ScreenSpaceOverlay;
                disabled.enabled = false;

                // SceneView camera includes Overlay, all ScreenSpaceCamera canvases, and WorldSpace,
                // while excluding disabled canvases.
                var sceneDrawn = new List<Canvas>(CanvasSystem.DrawnCameraCanvases(sceneCam));
                Assert.Contains(overlay, sceneDrawn);
                Assert.Contains(camCanvasA, sceneDrawn);
                Assert.Contains(camCanvasB, sceneDrawn);
                Assert.Contains(camCanvasNull, sceneDrawn);
                Assert.Contains(world, sceneDrawn);
                Assert.DoesNotContain(disabled, sceneDrawn);

                // Control: a Game camera must NOT include ScreenSpaceOverlay, null-camera ScreenSpaceCamera,
                // or another camera's ScreenSpaceCamera canvas — preserving Game & headless parity.
                var gameADrawn = new List<Canvas>(CanvasSystem.DrawnCameraCanvases(camA));
                Assert.DoesNotContain(overlay, gameADrawn);
                Assert.Contains(camCanvasA, gameADrawn);
                Assert.DoesNotContain(camCanvasB, gameADrawn);
                Assert.DoesNotContain(camCanvasNull, gameADrawn);
                Assert.Contains(world, gameADrawn);
            }
            finally
            {
                CleanupOpenScenes();
            }
        }

        [Fact]
        public void SceneViewFramesPicksAndResizesUiCanvasObjects()
        {
            CleanupOpenScenes();
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            bool prev2D = EditModeView.Is2DMode;
            Tool prevTool = Tools.current;
            Mesh quadMesh = null;
            Shader uiShader = null;
            Material mat = null;
            try
            {
                EditorSession.IsPlaying = false;
                EditorSession.InteractiveEditMode = true;
                Screen.Update(1280, 720);

                quadMesh = MakeUnitQuadMesh();
                uiShader = ShaderUtil.CreateShaderAsset("Shader \"Tests/SceneViewUi\" { SubShader { Tags { \"Queue\"=\"Transparent\" } Pass { } } }");
                mat = new Material(uiShader);
                var overlayGo = new GameObject("OverlayCanvas", typeof(RectTransform));
                var camGo = new GameObject("UiCamera");
                var camCanvasGo = new GameObject("CameraCanvas", typeof(RectTransform));
                // 1. ScreenSpaceOverlay canvas positioned on XY plane at z = 0 matching Screen size.
                var overlay = overlayGo.AddComponent<Canvas>();
                overlay.renderMode = RenderMode.ScreenSpaceOverlay;
                overlay.scaleFactor = 1f;
                var bg = CreateUiQuad("BackgroundImage", overlayGo.transform, new Vector2(1280f, 720f), Vector2.zero, quadMesh, mat);
                var logo = CreateUiQuad("Logo", overlayGo.transform, new Vector2(200f, 200f), Vector2.zero, quadMesh, mat);
                var hidden = CreateUiQuad("HiddenLogo", overlayGo.transform, new Vector2(200f, 200f), Vector2.zero, quadMesh, mat);
                hidden.GetComponent<CanvasRenderer>().cull = true;

                // 2. ScreenSpaceCamera canvas positioned at cam.forward * planeDistance.
                camGo.transform.position = new Vector3(0f, 0f, -10f);
                camGo.transform.rotation = Quaternion.identity;
                var uiCam = camGo.AddComponent<Camera>();
                uiCam.orthographic = true;
                uiCam.orthographicSize = 5f;
                var camCanvas = camCanvasGo.AddComponent<Canvas>();
                camCanvas.renderMode = RenderMode.ScreenSpaceCamera;
                camCanvas.worldCamera = uiCam;
                camCanvas.planeDistance = 10f;
                camCanvas.scaleFactor = 1f;
                var camPanel = CreateUiQuad("CamPanel", camCanvasGo.transform, new Vector2(200f, 100f), Vector2.zero, quadMesh, mat);

                CanvasSystem.DriveRootRects();
                CanvasSystem.UpdateDepths();

                var overlayRt = (RectTransform)overlayGo.transform;
                Assert.Equal(640f, overlayRt.position.x, 2);
                Assert.Equal(360f, overlayRt.position.y, 2);
                Assert.Equal(0f, overlayRt.position.z, 2);
                Assert.Equal(1280f, overlayRt.rect.width, 2);
                Assert.Equal(720f, overlayRt.rect.height, 2);

                // Bounds and framing (F key) work on ScreenSpaceOverlay and expand farClipPlane past PivotDistance.
                Assert.True(EditModeView.TryComputeBounds(overlayGo, out var overlayBounds));
                Assert.Equal(640f, overlayBounds.center.x, 1);
                Assert.Equal(360f, overlayBounds.center.y, 1);
                Assert.Equal(1280f, overlayBounds.size.x, 1);
                Assert.Equal(720f, overlayBounds.size.y, 1);

                var editCam = EditModeView.EnsureCamera();
                EditModeView.Is2DMode = false;
                EditModeView.Focus(overlayGo, null, null, Vector3.zero);
                Assert.True(editCam.farClipPlane > EditModeView.PivotDistance,
                    $"farClipPlane ({editCam.farClipPlane}) must exceed PivotDistance ({EditModeView.PivotDistance}) for large ScreenSpaceOverlay canvases");

                // Raycast / PickAndSelect hits frontmost coplanar UI element (Logo over BackgroundImage)
                // and ignores culled CanvasRenderer (HiddenLogo).
                var centerSp = editCam.WorldToScreenPoint(new Vector3(640f, 360f, 0f));
                var centerPx = new Vector2(centerSp.x, centerSp.y);
                var firstPick = EditModeView.PickAndSelect(editCam, centerPx, toggleMultiSelect: false);
                Assert.Same(logo, firstPick);
                var secondPick = EditModeView.PickAndSelect(editCam, centerPx, toggleMultiSelect: false);
                Assert.Same(bg, secondPick);

                // RectTool resize scales world delta by lossyScale on a ScreenSpaceCamera canvas.
                var camCanvasRt = (RectTransform)camCanvasGo.transform;
                Assert.Equal(0f, camCanvasRt.position.z, 2);
                Assert.True(camCanvasRt.lossyScale.x < 0.05f, "ScreenSpaceCamera canvas should have small world-to-canvas scale");
                var camPanelRt = (RectTransform)camPanel.transform;
                float startWidth = camPanelRt.sizeDelta.x;
                Selection.activeGameObject = camPanel;
                Tools.current = Tool.Rect;
                EditModeView.Focus(camPanel, null, 5f, Vector3.zero);
                var corners = new Vector3[4];
                camPanelRt.GetWorldCorners(corners);
                Vector3 rightEdgeMid = (corners[2] + corners[3]) * 0.5f;
                Vector3 rightEdgeSp = editCam.WorldToScreenPoint(rightEdgeMid);
                Vector3 movedRightSp = editCam.WorldToScreenPoint(rightEdgeMid + Vector3.right * 0.5f);
                Assert.True(EditModeView.BeginGizmoDrag(editCam, new Vector2(rightEdgeSp.x, rightEdgeSp.y), EditModeView.GizmoHandle.RectEdgeR));
                EditModeView.UpdateGizmoDrag(editCam, new Vector2(movedRightSp.x, movedRightSp.y));
                EditModeView.EndGizmoDrag();
                float expectedDeltaLocal = 0.5f / camPanelRt.lossyScale.x;
                Assert.InRange(camPanelRt.sizeDelta.x, startWidth + expectedDeltaLocal * 0.8f, startWidth + expectedDeltaLocal * 1.2f);
            }
            finally
            {
                EditModeView.CancelInteraction();
                EditModeView.Is2DMode = prev2D;
                Tools.current = prevTool;
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
                if (quadMesh != null) Object.DestroyImmediate(quadMesh);
                if (mat != null) Object.DestroyImmediate(mat);
                if (uiShader != null) Object.DestroyImmediate(uiShader);
                CleanupOpenScenes();
            }
        }

        [Fact]
        public void GameViewClearsStaleSceneViewScreenFlagAndNeverDrawsSceneGrid()
        {
            bool prevLastScene = FrameBuilder.LastScreenWasSceneView;
            bool prevGizmos = Gizmos.GameViewEnabled;
            var gameCamGo = new GameObject("MainCamera");
            try
            {
                var gameCam = gameCamGo.AddComponent<Camera>();
                gameCam.cameraType = CameraType.Game;
                Gizmos.GameViewEnabled = true;

                // Game camera is never treated as the Scene View editor camera (never draws Scene grid).
                Assert.False(EditModeView.IsRenderingEditorCamera(gameCam));

                // Transitioning from Scene View -> Game View clears the flag once; consecutive Game
                // View frames return false so CameraClearFlags.Depth / Nothing stacks stay intact.
                FrameBuilder.LastScreenWasSceneView = true;
                Assert.True(FrameBuilder.ClearScreenIfLastWasSceneView());
                Assert.False(FrameBuilder.LastScreenWasSceneView);
                Assert.False(FrameBuilder.ClearScreenIfLastWasSceneView());
            }
            finally
            {
                FrameBuilder.LastScreenWasSceneView = prevLastScene;
                Gizmos.GameViewEnabled = prevGizmos;
                Object.DestroyImmediate(gameCamGo);
            }
        }

        [Fact]
        public unsafe void PlayModeAndPausedPlayModeRouteSceneViewInputWithoutLeakingToGameInput()
        {
            CleanupOpenScenes();
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            bool prevPaused = EditorHooks.Current.IsPaused;
            bool prev2D = EditModeView.Is2DMode;
            bool prevNativeShortcuts = EditModeView.NativeOverlayOwnsShortcuts;
            Tool prevTool = Tools.current;
            var prevLoop = UnityEngine.LowLevel.PlayerLoop.GetCurrentPlayerLoop();
            var bootedField = typeof(PlayerLoopDriver).GetField("s_Booted",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            bool prevBooted = (bool)bootedField.GetValue(null);

            var targetGo = GameObject.CreatePrimitive(PrimitiveType.Cube);
            targetGo.name = "PlayCube";
            targetGo.transform.position = Vector3.zero;
            try
            {
                EditorSession.IsPlaying = true;
                EditorSession.InteractiveEditMode = true;
                EditorHooks.Current.IsPaused = false;
                EditModeView.Is2DMode = false;
                EditModeView.NativeOverlayOwnsShortcuts = false;
                Tools.current = Tool.Move;
                EditModeView.CancelInteraction();

                UnityEngine.LowLevel.PlayerLoop.SetPlayerLoop(new UnityEngine.LowLevel.PlayerLoopSystem
                {
                    subSystemList = new[]
                    {
                        new UnityEngine.LowLevel.PlayerLoopSystem
                        {
                            type = typeof(UnityEngine.PlayerLoop.EarlyUpdate),
                            subSystemList = new[]
                            {
                                new UnityEngine.LowLevel.PlayerLoopSystem
                                {
                                    type = typeof(UnityEngine.PlayerLoop.EarlyUpdate.UpdateInputManager)
                                }
                            }
                        }
                    }
                });
                bootedField.SetValue(null, true);

                var cam = EditModeView.EnsureCamera();
                Screen.Update(1280, 720);
                cam.transform.position = new Vector3(0f, 0f, -10f);
                cam.transform.rotation = Quaternion.identity;
                EditModeView.Pivot = Vector3.zero;
                EditModeView.PivotDistance = 10f;
                EditModeView.SyncFromCameraTransform();

                byte* keys = stackalloc byte[64];
                for (int i = 0; i < 64; i++) keys[i] = 0;

                // Seed a baseline Game frame with pointer at (100, 100) and no buttons/keys pressed.
                var gameBaseline = new FrameInput
                {
                    RealDeltaTime = 1.0 / 60.0,
                    FixedStep = 1.0 / 60.0,
                    ScreenWidth = 1280,
                    ScreenHeight = 720,
                    MouseX = 100f,
                    MouseY = 100f,
                    Focused = 1,
                    Keys = keys,
                    PointerKnown = 1,
                    EditorFlags = 0,
                };
                PlayerLoopDriver.Tick(&gameBaseline);
                Vector3 camPosBeforeGameInput = cam.transform.position;

                // Control 1: Game View frame (EditorFlags == 0) with LMB + W + scroll routes to Game
                // Input and does NOT move the Scene View camera.
                keys[(int)KeyCode.W >> 3] |= (byte)(1 << ((int)KeyCode.W & 7));
                var gameInputFrame = new FrameInput
                {
                    RealDeltaTime = 1.0 / 60.0,
                    FixedStep = 1.0 / 60.0,
                    ScreenWidth = 1280,
                    ScreenHeight = 720,
                    MouseX = 250f,
                    MouseY = 200f,
                    ScrollY = 2f,
                    MouseButtons = 1u,
                    Focused = 1,
                    Keys = keys,
                    PointerKnown = 1,
                    EditorFlags = 0,
                };
                PlayerLoopDriver.Tick(&gameInputFrame);
                Assert.True(Input.GetMouseButton(0));
                Assert.True(Input.GetKey(KeyCode.W));
                Assert.Equal(2f, Input.mouseScrollDelta.y, 3);
                Assert.Equal(camPosBeforeGameInput, cam.transform.position);
                Vector3 gameMouseAfterGameFrame = Input.mousePosition;

                // 2. Scene View owns Play Mode input (EditorFlagSceneViewInput):
                // RMB + W fly-cam moves Scene View camera, while Game Input receives ZERO leaked
                // buttons, keys, scroll, or pointer jump!
                var sceneFlyStart = new FrameInput
                {
                    RealDeltaTime = 1.0 / 60.0,
                    FixedStep = 1.0 / 60.0,
                    ScreenWidth = 1280,
                    ScreenHeight = 720,
                    MouseX = 640f,
                    MouseY = 360f,
                    ScrollY = 0f,
                    MouseButtons = 2u, // RMB
                    Focused = 1,
                    Keys = keys, // W held
                    PointerKnown = 1,
                    EditorFlags = FrameInput.EditorFlagSceneViewInput,
                };
                PlayerLoopDriver.Tick(&sceneFlyStart);
                var sceneFlyMove = sceneFlyStart;
                sceneFlyMove.MouseX = 700f;
                sceneFlyMove.MouseY = 340f;
                PlayerLoopDriver.Tick(&sceneFlyMove);

                Assert.True(Vector3.Distance(cam.transform.position, camPosBeforeGameInput) > 0.05f,
                    "RMB + W in Scene View during Play Mode must fly the Scene View camera");
                Assert.False(Input.GetMouseButton(0));
                Assert.False(Input.GetMouseButton(1));
                Assert.False(Input.GetKey(KeyCode.W));
                Assert.Equal(0f, Input.mouseScrollDelta.y, 3);
                Assert.Equal(gameMouseAfterGameFrame, Input.mousePosition);

                // Release RMB and test scroll zoom + click-pick during Play Mode.
                keys[(int)KeyCode.W >> 3] = 0;
                cam.transform.position = new Vector3(0f, 0f, -10f);
                cam.transform.rotation = Quaternion.identity;
                EditModeView.Pivot = Vector3.zero;
                EditModeView.PivotDistance = 10f;
                EditModeView.SyncFromCameraTransform();

                var releaseRmb = new FrameInput
                {
                    RealDeltaTime = 1.0 / 60.0,
                    FixedStep = 1.0 / 60.0,
                    ScreenWidth = 1280,
                    ScreenHeight = 720,
                    MouseX = 640f,
                    MouseY = 360f,
                    ScrollY = 2f,
                    MouseButtons = 0u,
                    Focused = 1,
                    Keys = keys,
                    PointerKnown = 1,
                    EditorFlags = FrameInput.EditorFlagSceneViewInput,
                };
                PlayerLoopDriver.Tick(&releaseRmb);
                Assert.True(EditModeView.PivotDistance < 10f, "Scroll wheel in Scene View during Play Mode must zoom");
                Assert.Equal(0f, Input.mouseScrollDelta.y, 3);

                // Click-pick the cube at viewport center during Play Mode without leaking LMB to Game.
                Selection.activeGameObject = null;
                var pickDown = new FrameInput
                {
                    RealDeltaTime = 1.0 / 60.0,
                    FixedStep = 1.0 / 60.0,
                    ScreenWidth = 1280,
                    ScreenHeight = 720,
                    MouseX = 640f,
                    MouseY = 360f,
                    MouseButtons = 1u,
                    Focused = 1,
                    Keys = keys,
                    PointerKnown = 1,
                    EditorFlags = FrameInput.EditorFlagSceneViewInput,
                };
                var pickUp = pickDown;
                pickUp.MouseButtons = 0u;
                PlayerLoopDriver.Tick(&pickDown);
                Assert.False(Input.GetMouseButton(0));
                PlayerLoopDriver.Tick(&pickUp);
                Assert.Same(targetGo, Selection.activeGameObject);

                // 3. Paused Play Mode: Alt+LMB orbit still moves the Scene View camera!
                var displayFrameField = typeof(Screen).GetField("s_DisplayFrame",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                int dfBeforePlayTick = (int)displayFrameField.GetValue(null);
                PlayerLoopDriver.Tick(&pickUp);
                int dfAfterPlayTick = (int)displayFrameField.GetValue(null);
                Assert.Equal(dfBeforePlayTick + 1, dfAfterPlayTick);

                EditorHooks.Current.TakeStep();
                EditorHooks.Current.IsPaused = true;
                int dfBeforePausedTick = (int)displayFrameField.GetValue(null);
                Vector3 posBeforePauseOrbit = cam.transform.position;
                keys[(int)KeyCode.LeftAlt >> 3] |= (byte)(1 << ((int)KeyCode.LeftAlt & 7));
                var pauseOrbitDown = new FrameInput
                {
                    RealDeltaTime = 1.0 / 60.0,
                    FixedStep = 1.0 / 60.0,
                    ScreenWidth = 1280,
                    ScreenHeight = 720,
                    MouseX = 640f,
                    MouseY = 360f,
                    MouseButtons = 1u,
                    Focused = 1,
                    Keys = keys,
                    PointerKnown = 1,
                    EditorFlags = FrameInput.EditorFlagSceneViewInput,
                };
                var pauseOrbitMove = pauseOrbitDown;
                pauseOrbitMove.MouseX = 760f;
                pauseOrbitMove.MouseY = 320f;
                PlayerLoopDriver.Tick(&pauseOrbitDown);
                PlayerLoopDriver.Tick(&pauseOrbitMove);
                Assert.True(Vector3.Distance(cam.transform.position, posBeforePauseOrbit) > 0.25f,
                    "Alt+LMB orbit in Scene View must work while Play Mode is paused");
                Assert.Equal(dfBeforePausedTick, (int)displayFrameField.GetValue(null));

                // Control: headless/non-interactive paused Play Mode does not mutate Screen size.
                EditorSession.InteractiveEditMode = false;
                var headlessPaused = pauseOrbitMove;
                headlessPaused.ScreenWidth = 800;
                headlessPaused.ScreenHeight = 600;
                PlayerLoopDriver.Tick(&headlessPaused);
                Assert.Equal(1280, Screen.width);
                Assert.Equal(720, Screen.height);
                Assert.Equal(dfBeforePausedTick, (int)displayFrameField.GetValue(null));
            }
            finally
            {
                EditModeView.CancelInteraction();
                bootedField.SetValue(null, prevBooted);
                UnityEngine.LowLevel.PlayerLoop.SetPlayerLoop(prevLoop);
                EditorHooks.Current.IsPaused = prevPaused;
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
                EditModeView.Is2DMode = prev2D;
                EditModeView.NativeOverlayOwnsShortcuts = prevNativeShortcuts;
                Tools.current = prevTool;
                CleanupOpenScenes();
            }
        }

        [Fact]
        public void PickAllIsStrictlyTransitiveWithOffsetRectTransformsAndInterleavedMesh()
        {
            CleanupOpenScenes();
            var quadMesh = MakeUnitQuadMesh();
            Shader uiShader = null;
            Material mat = null;
            Mesh thinMesh = null;
            try
            {
                uiShader = ShaderUtil.CreateShaderAsset("Shader \"Tests/PickTransitiveUi\" { SubShader { Tags { \"Queue\"=\"Transparent\" } Pass { } } }");
                mat = new Material(uiShader);
                var canvasGo = new GameObject("WorldCanvas", typeof(RectTransform));
                var canvas = canvasGo.AddComponent<Canvas>();
                canvas.renderMode = RenderMode.WorldSpace;
                var canvasRt = (RectTransform)canvasGo.transform;
                canvasRt.position = Vector3.zero;
                canvasRt.localScale = Vector3.one;
                canvasRt.sizeDelta = new Vector2(100f, 100f);

                // Create 20 slightly-offset RectTransforms at 0.0008 world-unit spacing (which
                // previously formed comparison cycles in PickHit.CompareTo and triggered IntroSort),
                // plus an interleaved thin Mesh at z = 0.0004 straddling the first two UI panels.
                for (int i = 0; i < 20; i++)
                {
                    var ui = CreateUiQuad($"Panel_{i}", canvasGo.transform, new Vector2(10f, 10f), Vector2.zero, quadMesh, mat);
                    ui.transform.localPosition = new Vector3(0f, 0f, i * 0.0008f);
                }

                var meshGo = new GameObject("InterleavedMesh");
                meshGo.transform.position = new Vector3(0f, 0f, 0.0004f);
                thinMesh = new Mesh();
                thinMesh.vertices = new[]
                {
                    new Vector3(-5f, -5f, 0f),
                    new Vector3(5f, -5f, 0f),
                    new Vector3(5f, 5f, 0f),
                    new Vector3(-5f, 5f, 0f),
                };
                thinMesh.triangles = new[] { 0, 1, 2, 0, 2, 3 };
                thinMesh.RecalculateBounds();
                meshGo.AddComponent<MeshFilter>().sharedMesh = thinMesh;
                meshGo.AddComponent<MeshRenderer>().sharedMaterial = mat;

                var hits = new List<EditModeView.PickHit>(32);
                int count = EditModeView.PickAll(new Ray(new Vector3(0f, 0f, -10f), Vector3.forward), hits);
                Assert.Equal(21, count);

                // Verify PickHit.CompareTo is strictly antisymmetric and transitive on all triples.
                for (int a = 0; a < hits.Count; a++)
                {
                    for (int b = 0; b < hits.Count; b++)
                    {
                        int ab = hits[a].CompareTo(hits[b]);
                        int ba = hits[b].CompareTo(hits[a]);
                        Assert.Equal(-Math.Sign(ab), Math.Sign(ba));
                    }
                }
                for (int a = 0; a < Math.Min(8, hits.Count); a++)
                    for (int b = 0; b < Math.Min(8, hits.Count); b++)
                        for (int c = 0; c < Math.Min(8, hits.Count); c++)
                            if (hits[a].CompareTo(hits[b]) < 0 && hits[b].CompareTo(hits[c]) < 0)
                                Assert.True(hits[a].CompareTo(hits[c]) < 0);

                // Panel_0 (z = 0.0) stays in front of InterleavedMesh (z = 0.0004), which stays in
                // front of Panel_1 (z = 0.0008): the post-sort coplanar span pass never jumps over
                // an interleaved Mesh hit.
                Assert.Equal("Panel_0", hits[0].GameObject.name);
                Assert.Equal("InterleavedMesh", hits[1].GameObject.name);
                // Panel_2 (z = 0.0016, within 1e-3f of Panel_1 at z = 0.0008) sorts ahead of Panel_1
                // because both are contiguous near-coplanar RectTransform hits with higher draw order.
                Assert.Equal("Panel_2", hits[2].GameObject.name);
                Assert.Equal("Panel_1", hits[3].GameObject.name);
            }
            finally
            {
                if (quadMesh != null) Object.DestroyImmediate(quadMesh);
                if (thinMesh != null) Object.DestroyImmediate(thinMesh);
                if (mat != null) Object.DestroyImmediate(mat);
                if (uiShader != null) Object.DestroyImmediate(uiShader);
                CleanupOpenScenes();
            }
        }
    }
}
