using Unbound.Runtime;
using UnityEditor;
using UnityEngine;

namespace Unbound.Editor
{
    internal static partial class EditModeView
    {
        static uint s_PlayPrevMouseButtons;
        static Vector2 s_PlayLastMousePos;
        static bool s_PlayHasLastMousePos;
        static bool s_PlayInputActive;

        static void ResetPlayModeTrackingOnly()
        {
            s_PlayPrevMouseButtons = 0;
            s_PlayHasLastMousePos = false;
            s_PlayInputActive = false;
        }

        /// <summary>Resets Play-mode Scene View input tracking when pointer/focus leaves the Scene
        /// View (or Play Mode ends), finalizing any in-progress gizmo/camera drag cleanly so the
        /// next entry into Scene View produces no jump delta.</summary>
        internal static void ResetPlayModeInputState()
        {
            if (!s_PlayInputActive && !s_PlayHasLastMousePos && s_PlayPrevMouseButtons == 0)
                return;
            if (s_DragMode != ViewportDragMode.None)
                CancelInteraction();
            else
                s_HoverHandle = GizmoHandle.None;
            ResetPlayModeTrackingOnly();
        }

        static unsafe bool KeyHeldInFrame(FrameInput* input, KeyCode key)
        {
            if (input->Keys == null) return false;
            int k = (int)key;
            return (uint)k < 512u && (input->Keys[k >> 3] & (1 << (k & 7))) != 0;
        }

        static unsafe bool KeyEventInFrame(FrameInput* input, int keyCode, bool pressed)
        {
            if (input->KeyEvents == null || input->KeyEventCount <= 0) return false;
            int want = pressed ? 1 : 0;
            for (int i = 0; i < input->KeyEventCount; i++)
            {
                if (input->KeyEvents[i].Key == keyCode && (input->KeyEvents[i].Pressed != 0 ? 1 : 0) == want)
                    return true;
            }
            return false;
        }

        /// <summary>Processes Scene View camera navigation, picking, and transform gizmo interaction
        /// during Play Mode (including Paused Play Mode) directly from raw <see cref="FrameInput"/>
        /// without reading or polluting <see cref="UnityEngine.Input"/> / Input System. Zero heap
        /// allocations per frame.</summary>
        internal static unsafe void ProcessPlayModeInput(FrameInput* input)
        {
            if (input == null || !EditorSession.IsPlaying || !EditorSession.InteractiveEditMode)
                return;

            var prevScreen = Screen.PushTemporarySize(input->ScreenWidth, input->ScreenHeight);
            try
            {
                ProcessPlayModeInputCore(input);
            }
            finally
            {
                Screen.PopTemporarySize(prevScreen);
            }
        }

        static unsafe void ProcessPlayModeInputCore(FrameInput* input)
        {
            s_PlayInputActive = true;
            var cam = EnsureCamera();
            var camT = cam.transform;

            float dt = (float)(input->FixedStep > 0.0 ? input->FixedStep : input->RealDeltaTime);
            if (!float.IsFinite(dt) || dt < 0f) dt = 0f;
            else if (dt > 0.1f) dt = 0.1f;

            float screenH = input->ScreenHeight > 0 ? input->ScreenHeight : Screen.height;
            var mousePos = new Vector2(input->MouseX, screenH - input->MouseY);
            if (!IsFinite(mousePos)) mousePos = s_PlayHasLastMousePos ? s_PlayLastMousePos : Vector2.zero;
            Vector2 mouseDelta = s_PlayHasLastMousePos ? (mousePos - s_PlayLastMousePos) : Vector2.zero;
            s_PlayLastMousePos = mousePos;
            s_PlayHasLastMousePos = true;

            uint buttons = input->MouseButtons;
            uint prevButtons = s_PlayPrevMouseButtons;
            s_PlayPrevMouseButtons = buttons;

            bool lmb = (buttons & 1u) != 0;
            bool lmbDown = ((buttons & 1u) != 0 && (prevButtons & 1u) == 0) || KeyEventInFrame(input, (int)KeyCode.Mouse0, pressed: true);
            bool lmbUp = ((buttons & 1u) == 0 && (prevButtons & 1u) != 0) || KeyEventInFrame(input, (int)KeyCode.Mouse0, pressed: false);
            bool rmb = (buttons & 2u) != 0;
            bool rmbDown = ((buttons & 2u) != 0 && (prevButtons & 2u) == 0) || KeyEventInFrame(input, (int)KeyCode.Mouse1, pressed: true);
            bool rmbUp = ((buttons & 2u) == 0 && (prevButtons & 2u) != 0) || KeyEventInFrame(input, (int)KeyCode.Mouse1, pressed: false);
            bool mmb = (buttons & 4u) != 0;
            bool mmbDown = ((buttons & 4u) != 0 && (prevButtons & 4u) == 0) || KeyEventInFrame(input, (int)KeyCode.Mouse2, pressed: true);
            bool mmbUp = ((buttons & 4u) == 0 && (prevButtons & 4u) != 0) || KeyEventInFrame(input, (int)KeyCode.Mouse2, pressed: false);

            bool alt = KeyHeldInFrame(input, KeyCode.LeftAlt) || KeyHeldInFrame(input, KeyCode.RightAlt);
            bool shift = KeyHeldInFrame(input, KeyCode.LeftShift) || KeyHeldInFrame(input, KeyCode.RightShift);
            bool cmdOrCtrl = KeyHeldInFrame(input, KeyCode.LeftControl) || KeyHeldInFrame(input, KeyCode.RightControl)
                || KeyHeldInFrame(input, KeyCode.LeftCommand) || KeyHeldInFrame(input, KeyCode.RightCommand);

            // 1. RMB Fly-look (3D) or Pan (2D) takes priority over tool hotkeys and scene picking.
            if (rmbDown)
            {
                if (s_DragMode == ViewportDragMode.Gizmo) EndGizmoDrag();
                s_HoverHandle = GizmoHandle.None;
                if (s_Is2DMode)
                {
                    s_DragMode = ViewportDragMode.Pan;
                    s_PanMouseButton = 1;
                }
                else
                {
                    s_DragMode = ViewportDragMode.FlyLook;
                    ExtractYawPitch(camT.rotation, out s_Yaw, out s_Pitch);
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
                    float mx = (KeyHeldInFrame(input, KeyCode.D) ? 1f : 0f) - (KeyHeldInFrame(input, KeyCode.A) ? 1f : 0f);
                    float my = (KeyHeldInFrame(input, KeyCode.E) ? 1f : 0f) - (KeyHeldInFrame(input, KeyCode.Q) ? 1f : 0f);
                    float mz = (KeyHeldInFrame(input, KeyCode.W) ? 1f : 0f) - (KeyHeldInFrame(input, KeyCode.S) ? 1f : 0f);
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
                        out var newRot);
                    camT.rotation = newRot;
                    camT.position = newPos;
                    s_Pivot = newPos + (newRot * Vector3.forward) * s_PivotDistance;
                    return;
                }
            }

            // 2. Scroll wheel dolly / orthographic zoom (when not dragging a gizmo).
            float scrollY = input->ScrollY;
            if (float.IsFinite(scrollY) && Mathf.Abs(scrollY) > 1e-6f && s_DragMode != ViewportDragMode.Gizmo)
            {
                ComputeDollyZoom(cam, s_Pivot, s_PivotDistance, scrollY, out var zoomPos, out var zoomDist, out var zoomOrtho);
                if (cam.orthographic) cam.orthographicSize = zoomOrtho;
                else
                {
                    s_PivotDistance = zoomDist;
                    camT.position = zoomPos;
                }
                UpdateDynamicClipPlanes(cam);
            }

            // 3. Non-destructive Scene View keyboard shortcuts (only when not dragging a gizmo and
            // native Rust overlay does not already own shortcut dispatch).
            if (s_DragMode != ViewportDragMode.Gizmo && !NativeOverlayOwnsShortcuts && !cmdOrCtrl && !alt)
            {
                if (KeyEventInFrame(input, (int)KeyCode.Q, pressed: true)) Tools.current = Tool.View;
                else if (KeyEventInFrame(input, (int)KeyCode.W, pressed: true)) Tools.current = Tool.Move;
                else if (KeyEventInFrame(input, (int)KeyCode.E, pressed: true)) Tools.current = Tool.Rotate;
                else if (KeyEventInFrame(input, (int)KeyCode.R, pressed: true)) Tools.current = Tool.Scale;
                else if (KeyEventInFrame(input, (int)KeyCode.T, pressed: true)) Tools.current = Tool.Rect;
                else if (KeyEventInFrame(input, (int)KeyCode.X, pressed: true))
                    Tools.pivotRotation = Tools.pivotRotation == PivotRotation.Local ? PivotRotation.Global : PivotRotation.Local;
                else if (KeyEventInFrame(input, (int)KeyCode.F, pressed: true) && Selection.activeGameObject != null)
                    Focus(Selection.activeGameObject, null, null, null);
            }

            // 4. MMB Pan start.
            if (mmbDown)
            {
                if (s_DragMode == ViewportDragMode.Gizmo) EndGizmoDrag();
                s_DragMode = ViewportDragMode.Pan;
                s_PanMouseButton = 2;
                s_HoverHandle = GizmoHandle.None;
            }

            // 5. LMB start: Alt+LMB Orbit, Hand-tool Pan, Gizmo Drag, or Pending Scene Pick.
            if (lmbDown && s_DragMode == ViewportDragMode.None)
            {
                if (alt)
                {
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
                    s_DragMode = ViewportDragMode.Pan;
                    s_PanMouseButton = 0;
                    s_HoverHandle = GizmoHandle.None;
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
                        float vh = Mathf.Max(1f, cam.pixelRect.height > 0f ? cam.pixelRect.height : screenH);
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

                case ViewportDragMode.PendingClick:
                    if (!lmb || lmbUp)
                    {
                        if ((mousePos - s_ClickDownPos).sqrMagnitude <= ClickTolerancePxSq)
                            PickAndSelect(cam, mousePos, s_ClickToggleMulti);
                        s_DragMode = ViewportDragMode.None;
                    }
                    break;

                case ViewportDragMode.None:
                    s_HoverHandle = HitTestGizmo(cam, mousePos, shift);
                    break;
            }
        }
    }
}
