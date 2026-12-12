using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public sealed class EditViewportTests
    {
        static JsonDocument Exec(string tool, object arguments = null)
        {
            var payload = JsonSerializer.Serialize(new { tool, arguments = arguments ?? new { } });
            var raw = EditMcpBridge.Execute(Encoding.UTF8.GetBytes(payload));
            return JsonDocument.Parse(raw);
        }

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

        [Fact]
        public void RaycastTriangleAndExactReadableMeshPickingHandleHollowAndDegenerateGeometry()
        {
            // Degenerate zero-area triangle and NaN rays must safely return false.
            var ray = new Ray(new Vector3(0f, 0f, -5f), Vector3.forward);
            Assert.False(EditModeView.RaycastTriangle(ray, Vector3.zero, Vector3.zero, Vector3.right, out _));
            Assert.False(EditModeView.RaycastTriangle(new Ray(new Vector3(float.NaN, 0f, -5f), Vector3.forward),
                new Vector3(-1f, -1f, 0f), new Vector3(1f, -1f, 0f), new Vector3(0f, 1f, 0f), out _));

            // L-shaped readable mesh: bottom-left triangle occupies x in [-1, 0], y in [-1, 1];
            // top-right quadrant (0.7, 0.7, 0) is inside the AABB but outside every triangle!
            var mesh = new Mesh();
            mesh.vertices = new[]
            {
                new Vector3(-1f, -1f, 0f),
                new Vector3(0f, -1f, 0f),
                new Vector3(-1f, 1f, 0f),
                new Vector3(1f, -1f, 0f),
                new Vector3(1f, -0.5f, 0f),
                new Vector3(0f, -0.5f, 0f),
            };
            mesh.triangles = new[] { 0, 1, 2, 1, 3, 4, 1, 4, 5 };
            mesh.RecalculateBounds();

            try
            {
                // Hit on solid triangle.
                Assert.True(EditModeView.TryRaycastMeshLocal(new Ray(new Vector3(-0.7f, -0.5f, -3f), Vector3.forward), mesh, out float hitT));
                Assert.Equal(3f, hitT, 3);

                // Miss in empty corner of the AABB.
                Assert.True(mesh.bounds.IntersectRay(new Ray(new Vector3(0.7f, 0.7f, -3f), Vector3.forward)));
                Assert.False(EditModeView.TryRaycastMeshLocal(new Ray(new Vector3(0.7f, 0.7f, -3f), Vector3.forward), mesh, out _));
            }
            finally
            {
                Object.DestroyImmediate(mesh);
            }
        }

        [Fact]
        public void PickAndSelectCyclesOverlappingHitsTogglesMultiSelectAndClearsOnEmpty()
        {
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = true;
            try
            {
                using var sceneNew = Exec("scene_new", new { setup = "EmptyScene", mode = "Single" });
                var cam = EditModeView.EnsureCamera();
                cam.orthographic = false;
                cam.fieldOfView = 60f;
                cam.transform.position = new Vector3(0f, 0f, -10f);
                cam.transform.rotation = Quaternion.identity;
                EditModeView.SyncFromCameraTransform();
                float cx = cam.pixelRect.width * 0.5f;
                float cy = cam.pixelRect.height * 0.5f;

                var front = GameObject.CreatePrimitive(PrimitiveType.Cube);
                front.name = "FrontCube";
                front.transform.position = new Vector3(0f, 0f, 0f);

                var back = GameObject.CreatePrimitive(PrimitiveType.Cube);
                back.name = "BackCube";
                back.transform.position = new Vector3(0f, 0f, 4f);

                var sideColliderOnly = new GameObject("TriggerVolume");
                sideColliderOnly.AddComponent<BoxCollider>();
                sideColliderOnly.transform.position = new Vector3(3.5f, 0f, 0f);

                // PickAll returns front before back.
                var centerHits = new List<EditModeView.PickHit>();
                var centerRay = cam.ScreenPointToRay(new Vector3(cx, cy, 0f));
                int count = EditModeView.PickAll(centerRay, centerHits);
                Assert.True(count == 2,
                    $"Expected 2 hits for ray {centerRay.origin}->{centerRay.direction}, got {count}: " +
                    string.Join(", ", centerHits.ConvertAll(h => $"{h.GameObject?.name}@{h.Distance:F2}(exact={h.ExactMeshHit})")));
                Assert.Same(front, centerHits[0].GameObject);
                Assert.Same(back, centerHits[1].GameObject);
                Assert.True(centerHits[0].ExactMeshHit);

                // First click selects front; second click at same pixel cycles to back; third wraps to front.
                var first = EditModeView.PickAndSelect(cam, new Vector2(cx, cy), toggleMultiSelect: false);
                Assert.Same(front, first);
                Assert.Same(front, Selection.activeGameObject);

                var second = EditModeView.PickAndSelect(cam, new Vector2(cx, cy), toggleMultiSelect: false);
                Assert.Same(back, second);
                Assert.Same(back, Selection.activeGameObject);

                var third = EditModeView.PickAndSelect(cam, new Vector2(cx, cy), toggleMultiSelect: false);
                Assert.Same(front, third);

                // Collider-only object can be picked and Shift-added to multi-selection.
                Vector3 triggerScreen = cam.WorldToScreenPoint(sideColliderOnly.transform.position);
                EditModeView.PickAndSelect(cam, new Vector2(triggerScreen.x, triggerScreen.y), toggleMultiSelect: true);
                Assert.Equal(2, Selection.gameObjects.Length);
                Assert.Contains(front, Selection.gameObjects);
                Assert.Contains(sideColliderOnly, Selection.gameObjects);

                // Toggle same object again removes it from multi-selection.
                EditModeView.PickAndSelect(cam, new Vector2(triggerScreen.x, triggerScreen.y), toggleMultiSelect: true);
                Assert.Single(Selection.gameObjects);
                Assert.Same(front, Selection.activeGameObject);

                // Clicking empty sky clears selection.
                var empty = EditModeView.PickAndSelect(cam, new Vector2(5f, cam.pixelRect.height - 5f), toggleMultiSelect: false);
                Assert.Null(empty);
                Assert.Empty(Selection.gameObjects);
            }
            finally
            {
                CleanupOpenScenes();
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
                Undo.ClearAll();
            }
        }

        [Fact]
        public void CameraFlyOrbitPanAndDollyMathBehaveDeterministically()
        {
            // Fly step with forward + up + boost, pitch clamped to [-89, 89].
            EditModeView.ComputeFlyStep(
                position: Vector3.zero,
                yaw: 0f,
                pitch: 0f,
                mouseDelta: new Vector2(40f, -1000f), // extreme down drag clamps pitch to +89
                moveAxes: new Vector3(0f, 0f, 1f),
                boost: true,
                dt: 0.5f,
                pivotDistance: 10f,
                out var flyPos,
                out float flyYaw,
                out float flyPitch,
                out var flyRot);
            Assert.Equal(10f, flyYaw, 3);
            Assert.Equal(89f, flyPitch, 3);
            Assert.True((flyPos - Vector3.zero).magnitude > 8f); // boosted movement
            Assert.True(Vector3.Dot(flyPos.normalized, flyRot * Vector3.forward) > 0.99f);

            // Orbit preserves distance from pivot.
            var pivot = new Vector3(2f, 1f, -3f);
            EditModeView.ComputeOrbitStep(
                pivot: pivot,
                distance: 10f,
                yaw: 0f,
                pitch: 20f,
                mouseDelta: new Vector2(100f, 50f),
                out var orbitPos,
                out float orbitYaw,
                out float orbitPitch,
                out var orbitRot);
            Assert.Equal(10f, Vector3.Distance(orbitPos, pivot), 3);
            Assert.Equal(30f, orbitYaw, 3);
            Assert.Equal(5f, orbitPitch, 3);
            Vector3 toPivot = (pivot - orbitPos).normalized;
            Assert.True(Vector3.Dot(orbitRot * Vector3.forward, toPivot) > 0.999f);

            // Pan scales proportionally with pivot distance (perspective) and ortho size (orthographic).
            var cam = EditModeView.EnsureCamera();
            cam.orthographic = false;
            cam.fieldOfView = 60f;
            cam.transform.position = new Vector3(0f, 0f, -10f);
            cam.transform.rotation = Quaternion.identity;

            var panNear = EditModeView.ComputePanDelta(cam, new Vector2(100f, 0f), pivotDistance: 5f, viewportHeight: 500f);
            var panFar = EditModeView.ComputePanDelta(cam, new Vector2(100f, 0f), pivotDistance: 10f, viewportHeight: 500f);
            Assert.True(panNear.x < 0f); // dragging right pans camera left
            Assert.Equal(panNear.x * 2f, panFar.x, 3);

            // Perspective dolly zoom moves closer on positive scroll.
            EditModeView.ComputeDollyZoom(cam, Vector3.zero, 10f, scrollY: 2f, out var zoomPos, out float zoomDist, out _);
            Assert.True(zoomDist < 10f);
            Assert.Equal(zoomDist, Vector3.Distance(zoomPos, Vector3.zero), 3);

            // Orthographic scroll changes orthographicSize.
            cam.orthographic = true;
            cam.orthographicSize = 5f;
            EditModeView.ComputeDollyZoom(cam, Vector3.zero, 10f, scrollY: 1f, out _, out _, out float newOrtho);
            Assert.Equal(4.5f, newOrtho, 3);
            cam.orthographic = false;
        }

        [Fact]
        public void GizmoAxisPlaneRotateScaleMathAndGroupedUndoWork()
        {
            // Axis projection math: ray from (0, 0, -10) aimed at (3, 0, 0) projects to t = 3 on +X axis.
            var aimRay = new Ray(new Vector3(0f, 0f, -10f), new Vector3(3f, 0f, 10f).normalized);
            Assert.True(EditModeView.ComputeAxisRayParam(aimRay, Vector3.zero, Vector3.right, out float paramX));
            Assert.Equal(3f, paramX, 3);

            // Parallel ray safely rejected.
            Assert.False(EditModeView.ComputeAxisRayParam(new Ray(Vector3.zero, Vector3.right), Vector3.zero, Vector3.right, out _));

            // Plane intersection math on XZ plane (normal +Y).
            var downRay = new Ray(new Vector3(2f, 5f, -3f), new Vector3(0f, -1f, 0f));
            Assert.True(EditModeView.IntersectRayPlane(downRay, Vector3.zero, Vector3.up, out var planeHit));
            Assert.Equal(2f, planeHit.x, 3);
            Assert.Equal(0f, planeHit.y, 3);
            Assert.Equal(-3f, planeHit.z, 3);

            // Rotation angle math around +Z from +X to +Y is +90 degrees.
            var rotRay = new Ray(new Vector3(0f, 2f, -5f), Vector3.forward);
            Assert.True(EditModeView.ComputeRotateDeltaAngle(rotRay, Vector3.zero, Vector3.forward, Vector3.right, out float angle));
            Assert.Equal(90f, angle, 2);

            // Scale math handles positive, negative, and zero start scale.
            Assert.Equal(3f, EditModeView.ComputeScaleComponent(2f, 0.5f), 3);
            Assert.Equal(-3f, EditModeView.ComputeScaleComponent(-2f, 0.5f), 3);
            Assert.Equal(0.5f, EditModeView.ComputeScaleComponent(0f, 0.5f), 3);

            // Full gizmo drag lifecycle produces ONE grouped Undo operation and marks scene dirty.
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            Tool prevTool = Tools.current;
            PivotRotation prevPivotRot = Tools.pivotRotation;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = true;
            try
            {
                using var sceneNew = Exec("scene_new", new { setup = "EmptyScene", mode = "Single" });
                var cam = EditModeView.EnsureCamera();
                cam.orthographic = false;
                cam.fieldOfView = 60f;
                cam.transform.position = new Vector3(0f, 0f, -10f);
                cam.transform.rotation = Quaternion.identity;
                EditModeView.SyncFromCameraTransform();

                var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                cube.transform.position = Vector3.zero;
                Selection.activeGameObject = cube;
                Tools.current = Tool.Move;
                Tools.pivotRotation = PivotRotation.Global;
                Undo.ClearAll();
                SceneRegistry.Active.IsDirty = false;

                // Click & release without moving does not dirty scene or add undo.
                Vector3 tipSp = cam.WorldToScreenPoint(new Vector3(0.5f, 0f, 0f));
                Assert.True(EditModeView.BeginGizmoDrag(cam, new Vector2(tipSp.x, tipSp.y), EditModeView.GizmoHandle.AxisX));
                EditModeView.EndGizmoDrag();
                Assert.False(Undo.HasUndo());
                Assert.False(SceneRegistry.Active.IsDirty);

                // Multi-step drag along +X, then end -> single Undo group reverts whole drag.
                Assert.True(EditModeView.BeginGizmoDrag(cam, new Vector2(tipSp.x, tipSp.y), EditModeView.GizmoHandle.AxisX));
                Vector3 midSp = cam.WorldToScreenPoint(new Vector3(1.5f, 0f, 0f));
                Vector3 endSp = cam.WorldToScreenPoint(new Vector3(2.5f, 0f, 0f));
                EditModeView.UpdateGizmoDrag(cam, new Vector2(midSp.x, midSp.y));
                EditModeView.UpdateGizmoDrag(cam, new Vector2(endSp.x, endSp.y));
                EditModeView.EndGizmoDrag();

                Assert.Equal(2f, cube.transform.position.x, 2);
                Assert.Equal(0f, cube.transform.position.y, 2);
                Assert.True(SceneRegistry.Active.IsDirty);
                Assert.True(Undo.HasUndo());

                // One single Undo reverts the entire multi-step drag back to (0, 0, 0).
                Undo.PerformUndo();
                Assert.Equal(0f, cube.transform.position.x, 3);
                Assert.False(Undo.HasUndo());

                // Redo restores the dragged position in one step.
                Undo.PerformRedo();
                Assert.Equal(2f, cube.transform.position.x, 2);
            }
            finally
            {
                EditModeView.CancelInteraction();
                CleanupOpenScenes();
                Tools.current = prevTool;
                Tools.pivotRotation = prevPivotRot;
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
                Undo.ClearAll();
            }
        }

        [Fact]
        public void SceneGuidesCanBeChangedIndependentlyOfTheTransformTool()
        {
            var saved = (EditModeView.ShowSelectionWire, EditModeView.ShowColliders, EditModeView.ShowMarkers);
            try
            {
                using var set = Exec("editor_camera_set", new { showSelectionWire = false, showColliders = true, showMarkers = true });
                Assert.True(set.RootElement.GetProperty("ok").GetBoolean());
                using var hideLights = Exec("editor_camera_set", new { showMarkers = false });
                using var get = Exec("editor_camera_get");
                var camera = get.RootElement.GetProperty("result");
                Assert.False(camera.GetProperty("showMarkers").GetBoolean());
                Assert.False(camera.GetProperty("showSelectionWire").GetBoolean());
                Assert.True(camera.GetProperty("showColliders").GetBoolean());
            }
            finally
            {
                (EditModeView.ShowSelectionWire, EditModeView.ShowColliders, EditModeView.ShowMarkers) = saved;
            }
        }

        [Fact]
        public void McpSelectionAndToolApisSyncWithUnityEditorToolsAndStatus()
        {
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            Tool prevTool = Tools.current;
            PivotRotation prevPivotRot = Tools.pivotRotation;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = true;
            try
            {
                using var sceneNew = Exec("scene_new", new { setup = "EmptyScene", mode = "Single" });
                using var g1 = Exec("gameobject_create", new { name = "Alpha", primitive = "Cube" });
                using var g2 = Exec("gameobject_create", new { name = "Beta", primitive = "Sphere" });
                string id1 = g1.RootElement.GetProperty("result").GetProperty("id").GetString();
                string id2 = g2.RootElement.GetProperty("result").GetProperty("id").GetString();

                using var setSel = Exec("editor_selection_set", new { ids = new[] { id1, id2 }, activeId = id1 });
                Assert.True(setSel.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal(id1, setSel.RootElement.GetProperty("result").GetProperty("activeId").GetString());
                Assert.Equal(2, setSel.RootElement.GetProperty("result").GetProperty("count").GetInt32());

                using var getSel = Exec("editor_selection_get");
                Assert.Equal(2, getSel.RootElement.GetProperty("result").GetProperty("selectedIds").GetArrayLength());

                using var setTool = Exec("editor_tool_set", new { tool = "rotate", pivotSpace = "global" });
                Assert.True(setTool.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal(Tool.Rotate, Tools.current);
                Assert.Equal(PivotRotation.Global, Tools.pivotRotation);

                // Status node includes selectedIds, activeSelectionId, editorTool, pivotSpace.
                var status = EditMcpBridge.BuildStatusNode();
                Assert.Equal(id1, status["activeSelectionId"]?.GetValue<string>());
                Assert.Equal(2, status["selectedIds"]?.AsArray().Count);
                Assert.Equal("rotate", status["editorTool"]?.GetValue<string>());
                Assert.Equal("global", status["pivotSpace"]?.GetValue<string>());

                using var clearSel = Exec("editor_selection_set", new { clear = true });
                Assert.Equal(0, clearSel.RootElement.GetProperty("result").GetProperty("count").GetInt32());
                Assert.Empty(Selection.gameObjects);
            }
            finally
            {
                CleanupOpenScenes();
                Tools.current = prevTool;
                Tools.pivotRotation = prevPivotRot;
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
                Undo.ClearAll();
            }
        }

        [Fact]
        public unsafe void ViewportControlsHonorPlayModeIsolationDeadZoneMultiSelectAndRotateScaleUndo()
        {
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            Tool prevTool = Tools.current;
            PivotRotation prevPivotRot = Tools.pivotRotation;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = true;
            try
            {
                using var sceneNew = Exec("scene_new", new { setup = "EmptyScene", mode = "Single" });
                var cam = EditModeView.EnsureCamera();
                cam.orthographic = false;
                cam.fieldOfView = 60f;
                cam.transform.position = new Vector3(0f, 0f, -10f);
                cam.transform.rotation = Quaternion.identity;
                EditModeView.SyncFromCameraTransform();

                // 1. Play-mode isolation: ProcessInput must be a no-op when EditorSession.IsPlaying == true.
                var camPosBefore = cam.transform.position;
                var camRotBefore = cam.transform.rotation;
                EditorSession.IsPlaying = true;
                var dummyInput = default(FrameInput);
                dummyInput.FixedStep = 0.016;
                EditModeView.ProcessInput(&dummyInput);
                Assert.Equal(camPosBefore, cam.transform.position);
                Assert.Equal(camRotBefore, cam.transform.rotation);
                EditorSession.IsPlaying = false;

                // 2. Move gizmo center dead-zone: clicking exact origin of selected cube does NOT hit AxisX,
                // allowing overlap cycling with Tool.Move active.
                var front = GameObject.CreatePrimitive(PrimitiveType.Cube);
                front.name = "FrontOverlap";
                front.transform.position = new Vector3(0f, 0f, 0f);
                var back = GameObject.CreatePrimitive(PrimitiveType.Cube);
                back.name = "BackOverlap";
                back.transform.position = new Vector3(0f, 0f, 3f);

                Tools.current = Tool.Move;
                Tools.pivotRotation = PivotRotation.Global;
                Vector3 centerSp = cam.WorldToScreenPoint(Vector3.zero);
                var centerPx = new Vector2(centerSp.x, centerSp.y);
                Assert.Same(front, EditModeView.PickAndSelect(cam, centerPx, false));
                Assert.Equal(EditModeView.GizmoHandle.None, EditModeView.HitTestGizmo(cam, centerPx));
                Assert.Same(back, EditModeView.PickAndSelect(cam, centerPx, false));

                // 3. Rotate gizmo drag + single grouped Undo.
                Selection.activeGameObject = front;
                Tools.current = Tool.Rotate;
                Undo.ClearAll();
                float radius = EditModeView.ComputeGizmoWorldSize(cam, Vector3.zero);
                Vector3 ringStartSp = cam.WorldToScreenPoint(new Vector3(radius, 0f, 0f));
                Vector3 ringEndSp = cam.WorldToScreenPoint(new Vector3(0f, radius, 0f));
                Assert.True(EditModeView.BeginGizmoDrag(cam, new Vector2(ringStartSp.x, ringStartSp.y), EditModeView.GizmoHandle.AxisZ));
                EditModeView.UpdateGizmoDrag(cam, new Vector2(ringEndSp.x, ringEndSp.y));
                EditModeView.EndGizmoDrag();
                Assert.True(Quaternion.Angle(Quaternion.identity, front.transform.rotation) > 45f);
                Undo.PerformUndo();
                Assert.True(Quaternion.Angle(Quaternion.identity, front.transform.rotation) < 0.5f);

                // Shift exposes the view-plane handle without stealing normal selection clicks.
                Tools.current = Tool.Move;
                var centerHit = EditModeView.HitTestGizmo(cam, centerPx, shift: true);
                Assert.Equal(EditModeView.GizmoHandle.Center, centerHit);
                Assert.True(EditModeView.BeginGizmoDrag(cam, centerPx, centerHit));
                EditModeView.UpdateGizmoDrag(cam, centerPx + new Vector2(30f, 20f));
                EditModeView.EndGizmoDrag();
                Assert.True(front.transform.position.x > 0f && front.transform.position.y > 0f);
                Assert.Equal(0f, front.transform.position.z, 4);
                Undo.PerformUndo();
                Assert.True(front.transform.position.magnitude < 0.001f);

                // A diagonal ring hit on the combined tool must rotate, never translate.
                Tools.current = Tool.Transform;
                Vector3 sp = cam.WorldToScreenPoint(new Vector3(-1f, 1f, 0f).normalized * (radius * 0.72f));
                var ringPx = new Vector2(sp.x, sp.y);
                var ring = EditModeView.HitTestGizmo(cam, ringPx);
                Assert.Equal(EditModeView.GizmoHandle.RingZ, ring);
                Assert.True(EditModeView.BeginGizmoDrag(cam, ringPx, ring));
                EditModeView.UpdateGizmoDrag(cam, new Vector2(sp.x, 2f * centerPx.y - sp.y));
                EditModeView.EndGizmoDrag();
                Assert.True(Quaternion.Angle(Quaternion.identity, front.transform.rotation) > 45f);
                Assert.True(front.transform.position.magnitude < 0.001f);
                Undo.PerformUndo();
                Assert.True(Quaternion.Angle(Quaternion.identity, front.transform.rotation) < 0.5f);

                // 4. Scale gizmo drag on zero-scaled child under zero-scaled parent:
                // Center handle scales away from (0,0,0) and EndGizmoDrag injects no NaN into position/rotation.
                var zeroParent = new GameObject("ZeroParent");
                zeroParent.transform.localScale = Vector3.zero;
                var zeroChild = new GameObject("ZeroChild");
                zeroChild.transform.SetParent(zeroParent.transform, worldPositionStays: false);
                zeroChild.transform.localPosition = new Vector3(1f, 2f, 3f);
                zeroChild.transform.localScale = Vector3.zero;
                Selection.activeGameObject = zeroChild;
                Tools.current = Tool.Scale;
                Undo.ClearAll();
                Assert.True(EditModeView.BeginGizmoDrag(cam, new Vector2(100f, 100f), EditModeView.GizmoHandle.Center));
                EditModeView.UpdateGizmoDrag(cam, new Vector2(150f, 100f));
                EditModeView.EndGizmoDrag();
                Assert.Equal(0.5f, zeroChild.transform.localScale.x, 3);
                Assert.Equal(0.5f, zeroChild.transform.localScale.y, 3);
                Assert.Equal(0.5f, zeroChild.transform.localScale.z, 3);
                Assert.Equal(1f, zeroChild.transform.localPosition.x, 3);
                Assert.True(float.IsFinite(zeroChild.transform.localPosition.x));
                Undo.PerformUndo();
                Assert.Equal(Vector3.zero, zeroChild.transform.localScale);

                // 5. Multi-select parent + child deduplication: moving both must NOT double-translate child.
                var parent = new GameObject("MoveParent");
                parent.transform.position = Vector3.zero;
                var child = new GameObject("MoveChild");
                child.transform.SetParent(parent.transform, worldPositionStays: false);
                child.transform.localPosition = new Vector3(0f, 1f, 0f);
                Selection.objects = new UnityEngine.Object[] { parent, child };
                Tools.current = Tool.Move;
                Undo.ClearAll();
                Vector3 tipSp = cam.WorldToScreenPoint(new Vector3(0.5f, 0f, 0f));
                Vector3 destSp = cam.WorldToScreenPoint(new Vector3(2.5f, 0f, 0f));
                Assert.True(EditModeView.BeginGizmoDrag(cam, new Vector2(tipSp.x, tipSp.y), EditModeView.GizmoHandle.AxisX));
                EditModeView.UpdateGizmoDrag(cam, new Vector2(destSp.x, destSp.y));
                EditModeView.EndGizmoDrag();
                Assert.Equal(2f, parent.transform.position.x, 2);
                Assert.Equal(2f, child.transform.position.x, 2);
                Assert.Equal(0f, child.transform.localPosition.x, 3);

                // 6. NaN/Inf resilience in camera math helpers.
                EditModeView.ComputeFlyStep(Vector3.zero, 0f, 0f, new Vector2(float.NaN, float.PositiveInfinity),
                    new Vector3(float.NaN, 0f, 0f), false, float.NaN, float.NaN,
                    out var nanFlyPos, out var nanYaw, out var nanPitch, out _);
                Assert.True(float.IsFinite(nanFlyPos.x) && float.IsFinite(nanYaw) && float.IsFinite(nanPitch));
                EditModeView.ComputeDollyZoom(cam, Vector3.zero, 10f, float.NaN, out var nanZoomPos, out var nanDist, out var nanOrtho);
                Assert.True(float.IsFinite(nanZoomPos.z) && float.IsFinite(nanDist) && float.IsFinite(nanOrtho));
            }
            finally
            {
                EditModeView.CancelInteraction();
                CleanupOpenScenes();
                Tools.current = prevTool;
                Tools.pivotRotation = prevPivotRot;
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
                Undo.ClearAll();
            }
        }

        [Fact]
        public unsafe void ProductivityShortcutsDuplicateDeleteAndPlayToggleBehaveCleanly()
        {
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = true;
            try
            {
                using var _ = Exec("scene_new", new { setup = "EmptyScene", mode = "Single" });
                var scene = SceneRegistry.Active;

                // 1. Cmd/Ctrl+D duplicates top-level selection without double-duplicating selected children, with grouped Undo.
                var parent = new GameObject("RootProp");
                parent.transform.position = new Vector3(1f, 2f, 3f);
                var child = new GameObject("ChildProp");
                child.transform.SetParent(parent.transform, worldPositionStays: false);
                var sibling = new GameObject("SiblingProp");
                scene.IsDirty = false;
                Selection.objects = new Object[] { parent, child, sibling };
                Undo.ClearAll();

                int dupCount = EditModeView.DuplicateSelectionShortcut();
                Assert.Equal(2, dupCount);
                Assert.Equal(4, scene.Roots.Count); // parent, sibling, parent clone, sibling clone
                Assert.True(scene.IsDirty);
                Assert.Equal(2, Selection.gameObjects.Length);
                Assert.DoesNotContain(parent, Selection.gameObjects);
                Assert.DoesNotContain(sibling, Selection.gameObjects);

                // Single Undo removes both duplicates.
                Undo.PerformUndo();
                Assert.Equal(2, scene.Roots.Count);

                // 2. Delete / Backspace deletes top-level selection with single grouped Undo record.
                Selection.objects = new Object[] { parent, child, sibling };
                Undo.ClearAll();
                scene.IsDirty = false;
                int delCount = EditModeView.DeleteSelectionShortcut();
                Assert.Equal(2, delCount);
                Assert.Empty(scene.Roots);
                Assert.Empty(Selection.gameObjects);
                Assert.True(scene.IsDirty);
                Assert.True(Undo.HasUndo());
                Assert.Equal("Delete Selection", Undo.GetCurrentGroupName());

                // 3. Play-mode isolation: Edit-mode shortcuts are no-ops during Play mode.
                var playGuardObj = new GameObject("PlayGuard");
                Selection.activeGameObject = playGuardObj;
                EditorSession.IsPlaying = true;
                Assert.Equal(0, EditModeView.DuplicateSelectionShortcut());
                Assert.Equal(0, EditModeView.DeleteSelectionShortcut());
                Assert.False(EditModeView.SaveOpenScenesShortcut());
                EditorSession.IsPlaying = false;
                Assert.False(playGuardObj.m_Destroyed);

                // 4. Cmd/Ctrl+P detection accepts Cmd+P and Ctrl+P, rejects Ctrl+Shift+P (pause), Alt+Ctrl+P, and bare P.
                byte* keys = stackalloc byte[64];
                var keyEv = new KeyEvent { Key = (int)KeyCode.P, Pressed = 1 };
                var frame = new FrameInput { Keys = keys, KeyEvents = &keyEv, KeyEventCount = 1 };

                void ClearKeys() { for (int i = 0; i < 64; i++) keys[i] = 0; }
                void SetKey(KeyCode k) { int v = (int)k; keys[v >> 3] |= (byte)(1 << (v & 7)); }

                // Bare P -> false.
                ClearKeys();
                Assert.False(EditModeView.IsPlayToggleShortcut(&frame));

                // LeftCommand + P -> true.
                ClearKeys();
                SetKey(KeyCode.LeftCommand);
                Assert.True(EditModeView.IsPlayToggleShortcut(&frame));

                // LeftControl + P -> true.
                ClearKeys();
                SetKey(KeyCode.LeftControl);
                Assert.True(EditModeView.IsPlayToggleShortcut(&frame));

                // Ctrl + Shift + P -> false (must not hijack pause shortcut).
                ClearKeys();
                SetKey(KeyCode.LeftControl);
                SetKey(KeyCode.LeftShift);
                Assert.False(EditModeView.IsPlayToggleShortcut(&frame));

                // Ctrl + Alt + P -> false.
                ClearKeys();
                SetKey(KeyCode.LeftControl);
                SetKey(KeyCode.LeftAlt);
                Assert.False(EditModeView.IsPlayToggleShortcut(&frame));

                // Key release (Pressed = 0) -> false.
                ClearKeys();
                SetKey(KeyCode.LeftCommand);
                keyEv.Pressed = 0;
                Assert.False(EditModeView.IsPlayToggleShortcut(&frame));
            }
            finally
            {
                EditModeView.CancelInteraction();
                CleanupOpenScenes();
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
                Undo.ClearAll();
            }
        }

        [Fact]
        public void EditModeStaticBatchingGuard2DToggleAndRectPivotCenter()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            bool prev2D = EditModeView.Is2DMode;
            Tool prevTool = Tools.current;
            PivotMode prevPivotMode = Tools.pivotMode;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = true;
            try
            {
                using var sceneNew = Exec("scene_new", new { setup = "EmptyScene", mode = "Single" });

                // 1. StaticBatchingUtility.CombineSceneStaticIfNeeded must NEVER overwrite Edit-mode meshes.
                var a = GameObject.CreatePrimitive(PrimitiveType.Cube);
                var b = GameObject.CreatePrimitive(PrimitiveType.Cube);
                a.isStatic = true;
                b.isStatic = true;
                var origMeshA = a.GetComponent<MeshFilter>().sharedMesh;
                var origMeshB = b.GetComponent<MeshFilter>().sharedMesh;
                StaticBatchingUtility.ResetDomainState();
                StaticBatchingUtility.CombineSceneStaticIfNeeded();
                Assert.Same(origMeshA, a.GetComponent<MeshFilter>().sharedMesh);
                Assert.Same(origMeshB, b.GetComponent<MeshFilter>().sharedMesh);

                // 2. 2D toggle saves and restores 3D camera transform + projection cleanly.
                var cam = EditModeView.EnsureCamera();
                EditModeView.Is2DMode = false;
                cam.orthographic = false;
                var pos3D = new Vector3(3f, 6f, -12f);
                var rot3D = Quaternion.Euler(25f, 15f, 0f);
                cam.transform.position = pos3D;
                cam.transform.rotation = rot3D;
                EditModeView.SyncFromCameraTransform();

                EditModeView.Is2DMode = true;
                Assert.True(cam.orthographic);
                Assert.Equal(CameraType.SceneView, cam.cameraType);
                Assert.Equal(CameraClearFlags.SolidColor, cam.clearFlags);
                Assert.True(Quaternion.Angle(Quaternion.identity, cam.transform.rotation) < 0.01f);

                EditModeView.Is2DMode = false;
                Assert.False(cam.orthographic);
                Assert.True(Vector3.Distance(pos3D, cam.transform.position) < 0.01f);
                Assert.True(Quaternion.Angle(rot3D, cam.transform.rotation) < 0.05f);

                // 3. PivotMode.Center vs PivotMode.Pivot origin and Tool.Rect frame support.
                a.transform.position = new Vector3(0f, 0f, 0f);
                b.transform.position = new Vector3(4f, 0f, 0f);
                Selection.objects = new Object[] { a, b };
                Selection.activeGameObject = a;
                Tools.current = Tool.Rect;
                Tools.pivotMode = PivotMode.Pivot;
                Assert.True(EditModeView.TryGetGizmoFrame(out _, out var tool, out var pivotOrigin, out _));
                Assert.Equal(Tool.Rect, tool);
                Assert.True(Vector3.Distance(Vector3.zero, pivotOrigin) < 0.01f);

                Tools.pivotMode = PivotMode.Center;
                Assert.True(EditModeView.TryGetGizmoFrame(out _, out _, out var centerOrigin, out _));
                Assert.True(Vector3.Distance(new Vector3(2f, 0f, 0f), centerOrigin) < 0.01f);
            }
            finally
            {
                EditModeView.Is2DMode = prev2D;
                Tools.current = prevTool;
                Tools.pivotMode = prevPivotMode;
                EditModeView.CancelInteraction();
                CleanupOpenScenes();
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
                Undo.ClearAll();
            }
        }

        [Fact]
        public unsafe void ProcessInputWorksWhenLegacyInputManagerIsDisabled()
        {
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            bool prevDisabled = Input.s_InputManagerDisabled;
            bool prevOverlayShortcuts = EditModeView.NativeOverlayOwnsShortcuts;
            Tool prevTool = Tools.current;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = true;
            EditModeView.NativeOverlayOwnsShortcuts = false;
            Input.s_InputManagerDisabled = true;
            try
            {
                // Control: public legacy Input still refuses when Input System package alone is active.
                Assert.Throws<InvalidOperationException>(() => _ = Input.mousePosition);
                Assert.Throws<InvalidOperationException>(() => _ = Input.GetMouseButton(0));
                Assert.Throws<InvalidOperationException>(() => _ = Input.GetKey(KeyCode.W));

                using var sceneNew = Exec("scene_new", new { setup = "EmptyScene", mode = "Single" });
                var cam = EditModeView.EnsureCamera();
                cam.orthographic = false;
                cam.fieldOfView = 60f;
                cam.transform.position = new Vector3(0f, 0f, -10f);
                cam.transform.rotation = Quaternion.identity;
                EditModeView.SyncFromCameraTransform();
                EditModeView.CancelInteraction();

                byte* keys = stackalloc byte[64];
                for (int i = 0; i < 64; i++) keys[i] = 0;
                KeyEvent keyEvent = default;

                // Frame 1: seed pointer position + scroll wheel dolly zoom without throwing.
                var frame = new FrameInput
                {
                    FixedStep = 0.016,
                    ScreenWidth = 1280,
                    ScreenHeight = 720,
                    MouseX = 640f,
                    MouseY = 360f,
                    ScrollY = 2f,
                    Keys = keys,
                    KeyEvents = &keyEvent,
                    KeyEventCount = 0,
                };
                Screen.BeginFrame(&frame);
                Input.BeginFrame(&frame);
                float zBefore = cam.transform.position.z;
                EditModeView.ProcessInput(&frame);
                Assert.True(cam.transform.position.z > zBefore);

                // Frame 2: press R hotkey to switch to Scale tool without throwing.
                Tools.current = Tool.Move;
                int keyR = (int)KeyCode.R;
                keys[keyR >> 3] = (byte)(1 << (keyR & 7));
                keyEvent = new KeyEvent { Key = keyR, Pressed = 1 };
                frame.ScrollY = 0f;
                frame.MouseX = 660f;
                frame.MouseY = 350f;
                frame.KeyEventCount = 1;
                Input.BeginFrame(&frame);
                EditModeView.ProcessInput(&frame);
                Assert.Equal(Tool.Scale, Tools.current);

                // Frame 3: RMB fly-look processes mouse delta cleanly without throwing.
                keys[keyR >> 3] = 0;
                frame.KeyEventCount = 0;
                frame.MouseButtons = 1u << 1; // RMB down
                Input.BeginFrame(&frame);
                EditModeView.ProcessInput(&frame);
                frame.MouseX = 700f;
                frame.MouseY = 330f;
                Input.BeginFrame(&frame);
                var rotBefore = cam.transform.rotation;
                EditModeView.ProcessInput(&frame);
                Assert.True(Quaternion.Angle(rotBefore, cam.transform.rotation) > 1f);

                // Frame 4: gizmo drag reads Ctrl snap without throwing.
                frame.MouseButtons = 0;
                Input.BeginFrame(&frame);
                EditModeView.ProcessInput(&frame);
                var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
                Selection.activeGameObject = cube;
                Tools.current = Tool.Move;
                Vector3 originSp = cam.WorldToScreenPoint(cube.transform.position);
                Assert.True(EditModeView.BeginGizmoDrag(cam, new Vector2(originSp.x, originSp.y), EditModeView.GizmoHandle.AxisX));
                EditModeView.UpdateGizmoDrag(cam, new Vector2(originSp.x + 25f, originSp.y));
                EditModeView.EndGizmoDrag();
            }
            finally
            {
                Input.s_InputManagerDisabled = prevDisabled;
                EditModeView.NativeOverlayOwnsShortcuts = prevOverlayShortcuts;
                Tools.current = prevTool;
                EditModeView.CancelInteraction();
                CleanupOpenScenes();
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
                Undo.ClearAll();
            }
        }
    }
}
