using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unbound.Editor
{
    internal static partial class EditModeView
    {
        enum ViewportDragMode
        {
            None = 0,
            FlyLook = 1,
            Orbit = 2,
            Pan = 3,
            Gizmo = 4,
            PendingClick = 5,
            Marquee = 6,
            VertexSnap = 7,
            AltZoom = 8,
        }

        const float LookSensitivityDegPerPx = 0.25f;
        const float OrbitSensitivityDegPerPx = 0.30f;
        const float BaseFlySpeed = 6f;
        const float BoostFlyMultiplier = 3f;
        const float ClickTolerancePxSq = 25f; // 5 px drag threshold
        const float DefaultPivotDistance = 11.18034f;

        static ViewportDragMode s_DragMode = ViewportDragMode.None;
        static int s_PanMouseButton = -1;
        static Vector2 s_LastMousePos;
        static bool s_HasLastMousePos;
        static Vector2 s_ClickDownPos;
        static bool s_ClickToggleMulti;
        static Vector2 s_MarqueeCurrentPos;
        static bool s_MarqueeActive;
        static Vector4 s_MarqueeViewportRect;

        internal static bool MarqueeActive => s_MarqueeActive;
        internal static Vector4 MarqueeViewportRect => s_MarqueeViewportRect;

        internal static void CancelInteraction()
        {
            if (s_DragMode == ViewportDragMode.Gizmo || s_DragMode == ViewportDragMode.VertexSnap)
                EndGizmoDrag();
            else
                CancelGizmoDrag();
            ClearVertexSnapState();
            s_DragMode = ViewportDragMode.None;
            s_PanMouseButton = -1;
            s_HasLastMousePos = false;
            s_MarqueeActive = false;
            s_HoverHandle = GizmoHandle.None;
            StopSceneAudioPreview();
            ResetPlayModeTrackingOnly();
        }

        static bool IsFinite(Vector2 v) => float.IsFinite(v.x) && float.IsFinite(v.y);
        static bool IsFinite(Vector3 v) => float.IsFinite(v.x) && float.IsFinite(v.y) && float.IsFinite(v.z);

        // ── Pure Camera Math Helpers (unit-tested) ───────────────────────────────────────────

        internal static void ComputeFlyStep(
            Vector3 position,
            float yaw,
            float pitch,
            Vector2 mouseDelta,
            Vector3 moveAxes,
            bool boost,
            float dt,
            float pivotDistance,
            out Vector3 newPos,
            out float newYaw,
            out float newPitch,
            out Quaternion newRot,
            float baseFlySpeed = BaseFlySpeed)
        {
            if (!IsFinite(mouseDelta)) mouseDelta = Vector2.zero;
            if (!IsFinite(moveAxes)) moveAxes = Vector3.zero;
            if (!float.IsFinite(dt) || dt < 0f) dt = 0f;
            if (!float.IsFinite(pivotDistance) || pivotDistance < 0f) pivotDistance = DefaultPivotDistance;
            if (!float.IsFinite(yaw)) yaw = 0f;
            if (!float.IsFinite(pitch)) pitch = 0f;
            if (!float.IsFinite(baseFlySpeed) || baseFlySpeed <= 0f) baseFlySpeed = BaseFlySpeed;

            newYaw = yaw + mouseDelta.x * LookSensitivityDegPerPx;
            newPitch = Mathf.Clamp(pitch - mouseDelta.y * LookSensitivityDegPerPx, -89f, 89f);
            newRot = Quaternion.Euler(newPitch, newYaw, 0f);

            if (moveAxes.sqrMagnitude > 1e-6f && dt > 0f)
            {
                Vector3 fwd = newRot * Vector3.forward;
                Vector3 right = newRot * Vector3.right;
                Vector3 move = right * moveAxes.x + Vector3.up * moveAxes.y + fwd * moveAxes.z;
                if (move.sqrMagnitude > 1f) move.Normalize();
                float speed = Mathf.Clamp(baseFlySpeed, 0.25f, 100f);
                if (Mathf.Abs(baseFlySpeed - BaseFlySpeed) < 1e-4f)
                    speed = Mathf.Clamp(Mathf.Max(BaseFlySpeed, pivotDistance * 0.5f), BaseFlySpeed, 30f);
                if (boost) speed *= BoostFlyMultiplier;
                newPos = position + move * (speed * dt);
            }
            else
            {
                newPos = position;
            }
        }

        internal static float ScaleFlySpeedByScroll(float currentSpeed, float scrollY)
        {
            if (!float.IsFinite(currentSpeed) || currentSpeed <= 0f) currentSpeed = BaseFlySpeed;
            if (!float.IsFinite(scrollY) || Mathf.Abs(scrollY) < 1e-6f) return Mathf.Clamp(currentSpeed, 0.25f, 100f);
            return Mathf.Clamp(currentSpeed * Mathf.Pow(1.15f, scrollY), 0.25f, 100f);
        }

        internal static void ComputeOrbitStep(
            Vector3 pivot,
            float distance,
            float yaw,
            float pitch,
            Vector2 mouseDelta,
            out Vector3 newPos,
            out float newYaw,
            out float newPitch,
            out Quaternion newRot)
        {
            if (!IsFinite(mouseDelta)) mouseDelta = Vector2.zero;
            if (!float.IsFinite(distance)) distance = DefaultPivotDistance;
            if (!float.IsFinite(yaw)) yaw = 0f;
            if (!float.IsFinite(pitch)) pitch = 0f;

            newYaw = yaw + mouseDelta.x * OrbitSensitivityDegPerPx;
            newPitch = Mathf.Clamp(pitch - mouseDelta.y * OrbitSensitivityDegPerPx, -89f, 89f);
            newRot = Quaternion.Euler(newPitch, newYaw, 0f);
            float dist = Mathf.Clamp(distance, 0.25f, 50000f);
            newPos = pivot - (newRot * Vector3.forward) * dist;
        }

        internal static Vector3 ComputePanDelta(Camera cam, Vector2 mouseDelta, float pivotDistance, float viewportHeight)
        {
            if (cam == null || cam.m_Destroyed || !IsFinite(mouseDelta) || mouseDelta.sqrMagnitude < 1e-10f)
                return Vector3.zero;
            if (!float.IsFinite(pivotDistance)) pivotDistance = DefaultPivotDistance;
            if (!float.IsFinite(viewportHeight)) viewportHeight = 1f;

            float worldHeight = cam.orthographic
                ? 2f * Mathf.Max(0.05f, cam.orthographicSize)
                : 2f * Mathf.Max(0.25f, pivotDistance) * Mathf.Tan(Mathf.Clamp(cam.fieldOfView, 5f, 170f) * 0.5f * Mathf.Deg2Rad);
            float worldPerPixel = worldHeight / Mathf.Max(1f, viewportHeight);
            var t = cam.transform;
            return (-t.right * mouseDelta.x - t.up * mouseDelta.y) * worldPerPixel;
        }

        internal static void ComputeDollyZoom(
            Camera cam,
            Vector3 pivot,
            float pivotDistance,
            float scrollY,
            out Vector3 newPos,
            out float newDistance,
            out float newOrthoSize)
        {
            float safeDist = float.IsFinite(pivotDistance) ? pivotDistance : DefaultPivotDistance;
            newDistance = Mathf.Clamp(safeDist, 0.25f, 50000f);
            newOrthoSize = cam.orthographicSize;
            newPos = cam.transform.position;
            if (!float.IsFinite(scrollY) || Mathf.Abs(scrollY) < 1e-6f) return;

            if (cam.orthographic)
            {
                newOrthoSize = Mathf.Clamp(cam.orthographicSize * Mathf.Pow(0.90f, scrollY), 0.05f, 50000f);
            }
            else
            {
                float factor = Mathf.Pow(0.85f, scrollY);
                newDistance = Mathf.Clamp(newDistance * factor, 0.25f, 50000f);
                newPos = pivot - cam.transform.forward * newDistance;
            }
        }

        // ── Per-Frame Interactive Edit Input Processing (Edit mode only, zero allocs) ────────

        internal static unsafe void ProcessInput(FrameInput* input)
        {
            if (input == null || EditorSession.IsPlaying || !EditorSession.InteractiveEditMode)
                return;

            var cam = EnsureCamera();
            UpdateLockToSelected();
            var camT = cam.transform;
            float dt = (float)(input->FixedStep > 0.0 ? input->FixedStep : input->RealDeltaTime);
            if (!float.IsFinite(dt) || dt < 0f) dt = 0f;
            else if (dt > 0.1f) dt = 0.1f;

            var rawMouse = Input.MousePositionRaw;
            var mousePos = new Vector2(rawMouse.x, rawMouse.y);
            if (!IsFinite(mousePos)) mousePos = s_HasLastMousePos ? s_LastMousePos : Vector2.zero;
            Vector2 mouseDelta = s_HasLastMousePos ? (mousePos - s_LastMousePos) : Vector2.zero;
            s_LastMousePos = mousePos;
            s_HasLastMousePos = true;

            bool lmb = Input.MouseButtonHeldRaw(0);
            bool lmbDown = Input.MouseButtonDownRaw(0);
            bool lmbUp = Input.MouseButtonUpRaw(0);
            bool rmb = Input.MouseButtonHeldRaw(1);
            bool rmbDown = Input.MouseButtonDownRaw(1);
            bool rmbUp = Input.MouseButtonUpRaw(1);
            bool mmb = Input.MouseButtonHeldRaw(2);
            bool mmbDown = Input.MouseButtonDownRaw(2);
            bool mmbUp = Input.MouseButtonUpRaw(2);

            bool alt = Input.KeyHeld(KeyCode.LeftAlt) || Input.KeyHeld(KeyCode.RightAlt);
            bool shift = Input.KeyHeld(KeyCode.LeftShift) || Input.KeyHeld(KeyCode.RightShift);
            bool cmdOrCtrl = Input.KeyHeld(KeyCode.LeftControl) || Input.KeyHeld(KeyCode.RightControl)
                || Input.KeyHeld(KeyCode.LeftCommand) || Input.KeyHeld(KeyCode.RightCommand);

            // 1. RMB Fly-look (3D), Alt+RMB smooth zoom (3D), or Pan (2D) takes priority over tool hotkeys and scene picking.
            if (rmbDown)
            {
                if (s_DragMode == ViewportDragMode.Gizmo || s_DragMode == ViewportDragMode.VertexSnap)
                    EndGizmoDrag();
                ClearVertexSnapState();
                s_MarqueeActive = false;
                s_HoverHandle = GizmoHandle.None;
                if (s_Is2DMode)
                {
                    s_DragMode = ViewportDragMode.Pan;
                    s_PanMouseButton = 1;
                }
                else if (alt)
                {
                    s_DragMode = ViewportDragMode.AltZoom;
                    s_PivotDistance = Mathf.Clamp(Vector3.Distance(camT.position, s_Pivot), 0.25f, 50000f);
                }
                else
                {
                    s_DragMode = ViewportDragMode.FlyLook;
                    ExtractYawPitch(camT.rotation, out s_Yaw, out s_Pitch);
                }
            }

            if (s_DragMode == ViewportDragMode.AltZoom)
            {
                if (!rmb || rmbUp)
                {
                    s_DragMode = ViewportDragMode.None;
                }
                else if (!rmbDown && mouseDelta.sqrMagnitude > 0f)
                {
                    float zoomSteps = (mouseDelta.x - mouseDelta.y) * 0.025f;
                    ComputeDollyZoom(cam, s_Pivot, s_PivotDistance, zoomSteps, out var zoomPos, out var zoomDist, out var zoomOrtho);
                    if (cam.orthographic) cam.orthographicSize = zoomOrtho;
                    else
                    {
                        s_PivotDistance = zoomDist;
                        camT.position = zoomPos;
                    }
                    return;
                }
                else
                {
                    return;
                }
            }

            if (s_DragMode == ViewportDragMode.FlyLook)
            {
                if (!rmb || rmbUp)
                {
                    s_DragMode = ViewportDragMode.None;
                }
                else
                {
                    // RMB + Scroll adjusts fly speed smoothly (matches Unity 6000.0).
                    float flyScrollY = Input.MouseScrollDeltaRaw.y;
                    if (float.IsFinite(flyScrollY) && Mathf.Abs(flyScrollY) > 1e-6f)
                        s_FlySpeed = ScaleFlySpeedByScroll(s_FlySpeed, flyScrollY);

                    float mx = (Input.KeyHeld(KeyCode.D) ? 1f : 0f) - (Input.KeyHeld(KeyCode.A) ? 1f : 0f);
                    float my = (Input.KeyHeld(KeyCode.E) ? 1f : 0f) - (Input.KeyHeld(KeyCode.Q) ? 1f : 0f);
                    float mz = (Input.KeyHeld(KeyCode.W) ? 1f : 0f) - (Input.KeyHeld(KeyCode.S) ? 1f : 0f);
                    ComputeFlyStep(
                        camT.position,
                        s_Yaw,
                        s_Pitch,
                        rmbDown ? Vector2.zero : mouseDelta,
                        new Vector3(mx, my, mz),
                        shift,
                        dt,
                        s_PivotDistance,
                        out var newPos,
                        out s_Yaw,
                        out s_Pitch,
                        out var newRot,
                        s_FlySpeed);
                    camT.rotation = newRot;
                    camT.position = newPos;
                    s_Pivot = newPos + (newRot * Vector3.forward) * s_PivotDistance;
                    return;
                }
            }

            // 2. Scroll wheel dolly / orthographic zoom (when not dragging a gizmo).
            float scrollY = Input.MouseScrollDeltaRaw.y;
            if (float.IsFinite(scrollY) && Mathf.Abs(scrollY) > 1e-6f && s_DragMode != ViewportDragMode.Gizmo)
            {
                ComputeDollyZoom(cam, s_Pivot, s_PivotDistance, scrollY, out var zoomPos, out var zoomDist, out var zoomOrtho);
                if (cam.orthographic) cam.orthographicSize = zoomOrtho;
                else
                {
                    s_PivotDistance = zoomDist;
                    camT.position = zoomPos;
                }
            }

            // 3. Edit-mode keyboard shortcuts (only when RMB is NOT held, no gizmo drag is active,
            // and the native Rust overlay does not already own shortcut dispatch).
            if (s_DragMode != ViewportDragMode.Gizmo && !NativeOverlayOwnsShortcuts)
            {
                if (cmdOrCtrl && !alt)
                {
                    if (Input.KeyDownRaw(KeyCode.Z))
                    {
                        if (shift) Undo.PerformRedo();
                        else Undo.PerformUndo();
                    }
                    else if (Input.KeyDownRaw(KeyCode.Y))
                    {
                        Undo.PerformRedo();
                    }
                    else if (!shift && Input.KeyDownRaw(KeyCode.S))
                    {
                        SaveOpenScenesShortcut();
                    }
                    else if (!shift && Input.KeyDownRaw(KeyCode.D))
                    {
                        DuplicateSelectionShortcut();
                    }
                    else if (!shift && Input.KeyDownRaw(KeyCode.P))
                    {
                        TogglePlayModeShortcut();
                        return;
                    }
                    else if (!shift && Input.KeyDownRaw(KeyCode.Backspace))
                    {
                        DeleteSelectionShortcut();
                    }
                }
                else if (!cmdOrCtrl && !alt)
                {
                    if (Input.KeyDownRaw(KeyCode.Q)) Tools.current = Tool.View;
                    else if (Input.KeyDownRaw(KeyCode.W)) Tools.current = Tool.Move;
                    else if (Input.KeyDownRaw(KeyCode.E)) Tools.current = Tool.Rotate;
                    else if (Input.KeyDownRaw(KeyCode.R)) Tools.current = Tool.Scale;
                    else if (Input.KeyDownRaw(KeyCode.X))
                        Tools.pivotRotation = Tools.pivotRotation == PivotRotation.Local ? PivotRotation.Global : PivotRotation.Local;
                    else if (Input.KeyDownRaw(KeyCode.F) && Selection.activeGameObject != null)
                        Focus(Selection.activeGameObject, null, null, null);
                    else if (!shift && (Input.KeyDownRaw(KeyCode.Delete) || Input.KeyDownRaw(KeyCode.Backspace)))
                        DeleteSelectionShortcut();
                }
            }

            // 4. MMB Pan start.
            if (mmbDown)
            {
                if (s_DragMode == ViewportDragMode.Gizmo || s_DragMode == ViewportDragMode.VertexSnap) EndGizmoDrag();
                ClearVertexSnapState();
                s_MarqueeActive = false;
                s_DragMode = ViewportDragMode.Pan;
                s_PanMouseButton = 2;
                s_HoverHandle = GizmoHandle.None;
            }

            bool vertexSnapHeld = Input.KeyHeld(KeyCode.V) && !alt && !cmdOrCtrl
                && (Tools.current == Tool.Move || Tools.current == Tool.Transform);

            // 5. LMB start: Alt+LMB Orbit, Hand-tool Pan, V Vertex Snap, Gizmo Drag, or Pending Scene Pick / Marquee.
            if (lmbDown && s_DragMode == ViewportDragMode.None)
            {
                if (alt)
                {
                    ClearVertexSnapState();
                    s_HoverHandle = GizmoHandle.None;
                    if (s_Is2DMode)
                    {
                        s_DragMode = ViewportDragMode.Pan;
                        s_PanMouseButton = 0;
                    }
                    else
                    {
                        s_DragMode = ViewportDragMode.Orbit;
                        ExtractYawPitch(camT.rotation, out s_Yaw, out s_Pitch);
                        s_PivotDistance = Mathf.Clamp(Vector3.Distance(camT.position, s_Pivot), 0.25f, 50000f);
                    }
                }
                else if (Tools.current == Tool.View)
                {
                    ClearVertexSnapState();
                    s_DragMode = ViewportDragMode.Pan;
                    s_PanMouseButton = 0;
                    s_HoverHandle = GizmoHandle.None;
                }
                else if (vertexSnapHeld && BeginVertexSnapDrag(cam, mousePos))
                {
                    s_DragMode = ViewportDragMode.VertexSnap;
                    s_HoverHandle = GizmoHandle.Center;
                }
                else
                {
                    var gizmoHit = HitTestGizmo(cam, mousePos, shift);
                    if (gizmoHit != GizmoHandle.None && BeginGizmoDrag(cam, mousePos, gizmoHit))
                    {
                        s_DragMode = ViewportDragMode.Gizmo;
                        s_HoverHandle = gizmoHit;
                    }
                    else
                    {
                        s_DragMode = ViewportDragMode.PendingClick;
                        s_ClickDownPos = mousePos;
                        s_ClickToggleMulti = shift || cmdOrCtrl;
                    }
                }
            }

            // 6. Active drag continuation / completion.
            switch (s_DragMode)
            {
                case ViewportDragMode.Orbit:
                    if (!lmb || lmbUp)
                    {
                        s_DragMode = ViewportDragMode.None;
                    }
                    else if (!lmbDown && mouseDelta.sqrMagnitude > 0f)
                    {
                        ComputeOrbitStep(s_Pivot, s_PivotDistance, s_Yaw, s_Pitch, mouseDelta,
                            out var orbitPos, out s_Yaw, out s_Pitch, out var orbitRot);
                        camT.rotation = orbitRot;
                        camT.position = orbitPos;
                    }
                    break;

                case ViewportDragMode.Pan:
                {
                    bool held = s_PanMouseButton == 2 ? (mmb && !mmbUp)
                        : s_PanMouseButton == 1 ? (rmb && !rmbUp)
                        : (lmb && !lmbUp);
                    bool justPressed = s_PanMouseButton == 2 ? mmbDown
                        : s_PanMouseButton == 1 ? rmbDown
                        : lmbDown;
                    if (!held)
                    {
                        s_DragMode = ViewportDragMode.None;
                        s_PanMouseButton = -1;
                    }
                    else if (!justPressed && mouseDelta.sqrMagnitude > 0f)
                    {
                        float vh = Mathf.Max(1f, cam.pixelRect.height > 0f ? cam.pixelRect.height : Screen.height);
                        Vector3 panDelta = ComputePanDelta(cam, mouseDelta, s_PivotDistance, vh);
                        camT.position += panDelta;
                        s_Pivot += panDelta;
                    }
                    break;
                }

                case ViewportDragMode.Gizmo:
                    if (lmb && !lmbUp)
                    {
                        UpdateGizmoDrag(cam, mousePos);
                    }
                    else
                    {
                        EndGizmoDrag();
                        s_DragMode = ViewportDragMode.None;
                    }
                    break;

                case ViewportDragMode.VertexSnap:
                    if (lmb && !lmbUp)
                    {
                        UpdateVertexSnapDrag(cam, mousePos);
                    }
                    else
                    {
                        EndGizmoDrag();
                        ClearVertexSnapState();
                        s_DragMode = ViewportDragMode.None;
                    }
                    break;

                case ViewportDragMode.PendingClick:
                    if (!lmb || lmbUp)
                    {
                        if ((mousePos - s_ClickDownPos).sqrMagnitude <= ClickTolerancePxSq)
                            PickAndSelect(cam, mousePos, s_ClickToggleMulti);
                        s_DragMode = ViewportDragMode.None;
                    }
                    else if ((mousePos - s_ClickDownPos).sqrMagnitude > ClickTolerancePxSq)
                    {
                        s_DragMode = ViewportDragMode.Marquee;
                        s_MarqueeCurrentPos = mousePos;
                        s_MarqueeActive = true;
                        UpdateMarqueeViewportRect(cam, s_ClickDownPos, s_MarqueeCurrentPos);
                    }
                    break;

                case ViewportDragMode.Marquee:
                    s_MarqueeCurrentPos = mousePos;
                    UpdateMarqueeViewportRect(cam, s_ClickDownPos, s_MarqueeCurrentPos);
                    if (!lmb || lmbUp)
                    {
                        int mode = shift ? 1 : (cmdOrCtrl ? 2 : 0);
                        SelectObjectsInMarqueeScreen(cam, s_ClickDownPos, s_MarqueeCurrentPos, mode);
                        s_MarqueeActive = false;
                        s_DragMode = ViewportDragMode.None;
                    }
                    break;

                case ViewportDragMode.None:
                    if (vertexSnapHeld)
                    {
                        UpdateVertexSnapHover(cam, mousePos);
                        s_HoverHandle = GizmoHandle.None;
                    }
                    else
                    {
                        ClearVertexSnapState();
                        // Live hover highlight for transform gizmo handles.
                        s_HoverHandle = HitTestGizmo(cam, mousePos, shift);
                    }
                    break;
            }
        }

        static void UpdateMarqueeViewportRect(Camera cam, Vector2 p0, Vector2 p1)
        {
            float w = Mathf.Max(1f, cam.pixelWidth > 0 ? cam.pixelWidth : Screen.width);
            float h = Mathf.Max(1f, cam.pixelHeight > 0 ? cam.pixelHeight : Screen.height);
            float u0 = Mathf.Clamp01(p0.x / w);
            float v0 = Mathf.Clamp01(p0.y / h);
            float u1 = Mathf.Clamp01(p1.x / w);
            float v1 = Mathf.Clamp01(p1.y / h);
            s_MarqueeViewportRect = new Vector4(
                Mathf.Min(u0, u1),
                Mathf.Min(v0, v1),
                Mathf.Max(u0, u1),
                Mathf.Max(v0, v1));
        }

        // ── Edit-Mode Productivity Shortcuts (Cmd/Ctrl+S, Cmd/Ctrl+D, Delete/Backspace, Cmd/Ctrl+P) ─

        static readonly List<GameObject> s_ShortcutSelectionScratch = new List<GameObject>(16);
        static readonly List<Object> s_ShortcutClonesScratch = new List<Object>(16);

        /// <summary>Returns true when Cmd/Ctrl+P (without Shift or Alt, so Ctrl+Shift+P pause stays
        /// independent) was pressed on this frame's raw <see cref="FrameInput"/>.</summary>
        internal static unsafe bool IsPlayToggleShortcut(FrameInput* input)
        {
            if (input == null || input->Keys == null || input->KeyEvents == null) return false;
            bool Held(KeyCode key)
            {
                int k = (int)key;
                return (input->Keys[k >> 3] & (1 << (k & 7))) != 0;
            }

            bool cmdOrCtrl = Held(KeyCode.LeftControl) || Held(KeyCode.RightControl)
                || Held(KeyCode.LeftCommand) || Held(KeyCode.RightCommand);
            if (!cmdOrCtrl) return false;
            if (Held(KeyCode.LeftShift) || Held(KeyCode.RightShift)
                || Held(KeyCode.LeftAlt) || Held(KeyCode.RightAlt))
                return false;

            const int keyP = (int)KeyCode.P;
            for (int i = 0; i < input->KeyEventCount; i++)
            {
                if (input->KeyEvents[i].Key == keyP && input->KeyEvents[i].Pressed != 0)
                    return true;
            }
            return false;
        }

        /// <summary>Cmd/Ctrl+S: saves all loaded open scenes with paths and dirty assets.</summary>
        internal static bool SaveOpenScenesShortcut()
        {
            if (EditorSession.IsPlaying) return false;
            bool hasUntitledDirty = false;
            var titledScenes = new List<UnityEngine.SceneManagement.Scene>();
            var loaded = SceneRegistry.Loaded;
            for (int i = 0; i < loaded.Count; i++)
            {
                var s = loaded[i];
                if (s == null || !s.IsLoaded || SceneRegistry.IsDontDestroyOnLoad(s)) continue;
                if (string.IsNullOrEmpty(s.Path))
                {
                    if (s.IsDirty) hasUntitledDirty = true;
                }
                else
                {
                    titledScenes.Add(new UnityEngine.SceneManagement.Scene(s.Handle));
                }
            }

            bool ok = true;
            if (titledScenes.Count > 0)
            {
                ok = EditorSceneManager.SaveScenes(titledScenes.ToArray());
                if (!ok && !string.IsNullOrEmpty(SceneFiles.LastWriteError))
                    Debug.LogError($"Save Open Scenes failed: {SceneFiles.LastWriteError}");
            }
            AssetDatabase.SaveAssets();
            if (hasUntitledDirty)
                Debug.LogWarning("Cannot save untitled scene with Cmd/Ctrl+S; save it with a path first.");
            return ok && !hasUntitledDirty;
        }

        static void CollectTopLevelSelectedGameObjects(List<GameObject> output)
        {
            output.Clear();
            var ids = Selection.CurrentIdsSpan;
            for (int i = 0; i < ids.Length; i++)
            {
                if (ObjectRegistry.FindById(ids[i]) is GameObject go && !go.m_Destroyed)
                    output.Add(go);
            }
            if (output.Count == 0 && Selection.activeGameObject is GameObject active && !active.m_Destroyed)
                output.Add(active);

            if (output.Count <= 1) return;
            // Remove any GameObject whose ancestor is also selected so duplicate/delete runs once per subtree.
            for (int i = output.Count - 1; i >= 0; i--)
            {
                var candidate = output[i].transform;
                for (int j = 0; j < output.Count; j++)
                {
                    if (i == j) continue;
                    if (candidate.IsChildOf(output[j].transform))
                    {
                        output.RemoveAt(i);
                        break;
                    }
                }
            }
        }

        /// <summary>Cmd/Ctrl+D: duplicates selected top-level GameObject(s) in a single grouped Undo step
        /// and selects the duplicates.</summary>
        internal static int DuplicateSelectionShortcut()
        {
            if (EditorSession.IsPlaying) return 0;
            CollectTopLevelSelectedGameObjects(s_ShortcutSelectionScratch);
            if (s_ShortcutSelectionScratch.Count == 0) return 0;

            s_ShortcutClonesScratch.Clear();
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("Duplicate");

            for (int i = 0; i < s_ShortcutSelectionScratch.Count; i++)
            {
                var src = s_ShortcutSelectionScratch[i];
                if (src == null || src.m_Destroyed) continue;
                var parent = src.transform.parent;
                var clone = Object.Instantiate(src, parent);
                clone.name = src.name;
                if (parent == null && SceneRegistry.Get(src.m_Scene) is SceneData srcScene && clone.m_Scene != srcScene.Handle)
                    SceneRegistry.MoveToScene(clone, srcScene);
                Undo.RegisterCreatedObjectUndo(clone, "Duplicate");
                if (SceneRegistry.Get(clone.m_Scene) is SceneData dstScene && !dstScene.IsPreview)
                    EditorSceneManager.Dirty(dstScene);
                s_ShortcutClonesScratch.Add(clone);
            }

            Undo.CollapseUndoOperations(group);
            if (s_ShortcutClonesScratch.Count > 0)
            {
                Selection.objects = s_ShortcutClonesScratch.ToArray();
                UpdatePivotFromSelection();
            }
            return s_ShortcutClonesScratch.Count;
        }

        /// <summary>Delete / Backspace: deletes selected top-level GameObject(s) in a single grouped Undo step.</summary>
        internal static int DeleteSelectionShortcut()
        {
            if (EditorSession.IsPlaying) return 0;
            CollectTopLevelSelectedGameObjects(s_ShortcutSelectionScratch);
            if (s_ShortcutSelectionScratch.Count == 0) return 0;

            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("Delete Selection");

            int deleted = 0;
            for (int i = 0; i < s_ShortcutSelectionScratch.Count; i++)
            {
                var go = s_ShortcutSelectionScratch[i];
                if (go == null || go.m_Destroyed) continue;
                var scene = SceneRegistry.Get(go.m_Scene);
                Undo.DestroyObjectImmediate(go);
                if (scene != null && !scene.IsPreview)
                    EditorSceneManager.Dirty(scene);
                deleted++;
            }

            Undo.CollapseUndoOperations(group);
            Selection.objects = Array.Empty<Object>();
            return deleted;
        }

        /// <summary>Cmd/Ctrl+P: cleanly toggles between Edit mode and Play mode.</summary>
        internal static bool TogglePlayModeShortcut()
        {
            if (EditorSession.IsPlaying)
            {
                EditorApplication.ExitPlaymode();
                EditorSession.ApplyRequest();
                return true;
            }

            CancelInteraction();
            try
            {
                EditorApplication.EnterPlaymode();
                EditorSession.ApplyRequest();
                return EditorSession.IsPlaying;
            }
            catch (InvalidOperationException ex)
            {
                Debug.LogError($"Could not enter Play mode via Cmd/Ctrl+P: {ex.Message}");
                return false;
            }
        }
    }
}
