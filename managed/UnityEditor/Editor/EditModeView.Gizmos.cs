using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Unbound.Editor
{
    internal static partial class EditModeView
    {
        internal enum GizmoHandle
        {
            None = 0,
            AxisX = 1,
            AxisY = 2,
            AxisZ = 3,
            PlaneXY = 4,
            PlaneXZ = 5,
            PlaneYZ = 6,
            Center = 7,
            ViewRing = 8,
            RectBody = 9,
            RectCornerBL = 10,
            RectCornerBR = 11,
            RectCornerTR = 12,
            RectCornerTL = 13,
            RectEdgeL = 14,
            RectEdgeR = 15,
            RectEdgeB = 16,
            RectEdgeT = 17,
            RingX, RingY, RingZ,
            ColliderFacePosX,
            ColliderFaceNegX,
            ColliderFacePosY,
            ColliderFaceNegY,
            ColliderFacePosZ,
            ColliderFaceNegZ,
        }

        struct DragTargetState
        {
            internal Transform Transform;
            internal RectTransform RectTransform;
            internal Vector3 StartPos;
            internal Quaternion StartRot;
            internal Vector3 StartScale;
            internal Vector3 StartLocalPos;
            internal Quaternion StartLocalRot;
            internal Vector3 StartLocalScale;
            internal Vector2 StartSizeDelta;
            internal Vector2 StartAnchoredPos;
            internal Vector3 FinalPos;
            internal Quaternion FinalRot;
            internal Vector3 FinalScale;
            internal Vector2 FinalSizeDelta;
            internal Vector2 FinalAnchoredPos;
        }

        const float CombinedRingRadius = 0.72f;
        const float GizmoScreenHeightFraction = 0.16f;
        const float GizmoPickThresholdPx = 14f;
        const float AxisDeadZoneFraction = 0.14f;
        const float MinAxisScreenLengthPxSq = 64f; // 8 px minimum projected length
        const float PlaneHandleMin = 0.22f;
        const float PlaneHandleMax = 0.48f;
        const int RingSegments = 48;

        static readonly Color s_GizmoRed = new Color(1.0f, 0.10f, 0.095f, 1.0f);
        static readonly Color s_GizmoGreen = new Color(0.17f, 0.78f, 0.16f, 1.0f);
        static readonly Color s_GizmoBlue = new Color(0.075f, 0.34f, 1.0f, 1.0f);
        static readonly Color s_GizmoYellow = new Color(1.0f, 0.92f, 0.15f, 1.0f);
        static readonly Color s_GizmoCenter = new Color(0.86f, 0.86f, 0.90f, 1.0f);
        static readonly Color s_GizmoViewRing = new Color(0.90f, 0.92f, 0.96f, 0.85f);
        static readonly Color s_GizmoRect = new Color(0.32f, 0.78f, 1.0f, 0.95f);
        static readonly Color s_GizmoPlaneXY = new Color(0.075f, 0.34f, 1.0f, 0.24f);
        static readonly Color s_GizmoPlaneXZ = new Color(0.17f, 0.78f, 0.16f, 0.24f);
        static readonly Color s_GizmoPlaneYZ = new Color(1.0f, 0.10f, 0.095f, 0.24f);
        static readonly Color s_GizmoPlaneHighlight = new Color(1.0f, 0.92f, 0.15f, 0.58f);

        static readonly Quaternion s_RotToX = Quaternion.Euler(0f, 0f, -90f);
        static readonly Quaternion s_RotToY = Quaternion.identity;
        static readonly Quaternion s_RotToZ = Quaternion.Euler(90f, 0f, 0f);
        // Plane meshes live in XY by default (normal +Z).
        static readonly Quaternion s_PlaneXYRot = Quaternion.identity;
        static readonly Quaternion s_PlaneXZRot = Quaternion.Euler(90f, 0f, 0f);
        static readonly Quaternion s_PlaneYZRot = Quaternion.Euler(0f, -90f, 0f);
        // Torus mesh lies in XY plane (normal +Z).
        static readonly Quaternion s_RingXRot = Quaternion.Euler(0f, 90f, 0f);
        static readonly Quaternion s_RingYRot = Quaternion.Euler(90f, 0f, 0f);
        static readonly Quaternion s_RingZRot = Quaternion.identity;

        static readonly float[] s_RingCos = BuildRingTable(cos: true);
        static readonly float[] s_RingSin = BuildRingTable(cos: false);

        static Mesh s_ShaftMesh;
        static Mesh s_ConeMesh;
        static Mesh s_CubeTipMesh;
        static Mesh s_CenterCubeMesh;
        static Mesh s_PlaneQuadMesh;
        static Mesh s_PlaneBorderMesh;
        static Mesh s_HalfRingMesh;

        static GizmoHandle s_HoverHandle = GizmoHandle.None;
        static GizmoHandle s_ActiveHandle = GizmoHandle.None;
        static Tool s_DragTool = Tool.None;
        static Vector3 s_DragOrigin;
        static Quaternion s_DragBasis = Quaternion.identity;
        static Vector3 s_DragAxis;
        static Vector3 s_DragPlaneNormal;
        static float s_DragStartParam;
        static Vector3 s_DragStartPlaneHit;
        static Vector3 s_DragStartRingDir;
        static bool s_DragUsePlaneAngle;
        static Vector2 s_DragStartMousePos;
        static float s_DragStartGizmoSize = 1f;
        static bool s_DragModified;

        static readonly List<DragTargetState> s_DragTargets = new List<DragTargetState>(8);
        static readonly HashSet<int> s_DragIgnoreIds = new HashSet<int>(16);
        static readonly Vector3[] s_RectCornersScratch = new Vector3[4];
        static bool s_VertexSnapHasSource;
        static Vector3 s_VertexSnapSourceWorld;
        static Vector3 s_VertexSnapStartSourceWorld;
        static bool s_VertexSnapHasTarget;
        static Vector3 s_VertexSnapTargetWorld;
        static string s_ActiveDragUndoName;
        static Vector3 s_DragRectU;
        static Vector3 s_DragRectV;
        static float s_DragRectHalfW;
        static float s_DragRectHalfH;

        static Collider s_EditingCollider;
        static Vector3 s_ColStartCenter;
        static Vector3 s_ColStartSize;
        static float s_ColStartRadius;
        static float s_ColStartHeight;
        static Vector3 s_ColFinalCenter;
        static Vector3 s_ColFinalSize;
        static float s_ColFinalRadius;
        static float s_ColFinalHeight;

        internal static Collider EditingCollider
        {
            get
            {
                if (s_EditingCollider == null || s_EditingCollider.m_Destroyed)
                {
                    s_EditingCollider = null;
                    return null;
                }
                var go = s_EditingCollider.m_GameObject;
                if (go == null || go.m_Destroyed || !IsObjectInActiveStage(go) || !Selection.Contains(go))
                {
                    s_EditingCollider = null;
                    return null;
                }
                return s_EditingCollider;
            }
            set => s_EditingCollider = (value != null && !value.m_Destroyed) ? value : null;
        }

        internal static bool IsColliderHandle(GizmoHandle h) =>
            h is GizmoHandle.ColliderFacePosX or GizmoHandle.ColliderFaceNegX
              or GizmoHandle.ColliderFacePosY or GizmoHandle.ColliderFaceNegY
              or GizmoHandle.ColliderFacePosZ or GizmoHandle.ColliderFaceNegZ;

        internal static GizmoHandle HoverHandle => s_HoverHandle;
        internal static GizmoHandle ActiveHandle => s_ActiveHandle;
        internal static bool IsDraggingGizmo => s_ActiveHandle != GizmoHandle.None;

        static float[] BuildRingTable(bool cos)
        {
            var table = new float[RingSegments + 1];
            for (int i = 0; i <= RingSegments; i++)
            {
                float a = (i % RingSegments) * (Mathf.PI * 2f / RingSegments);
                table[i] = cos ? Mathf.Cos(a) : Mathf.Sin(a);
            }
            return table;
        }

        internal static bool TryGetGizmoFrame(out GameObject active, out Tool tool, out Vector3 origin, out Quaternion basis)
        {
            active = Selection.activeGameObject;
            tool = Tools.current;
            origin = Vector3.zero;
            basis = Quaternion.identity;
            if (!s_ShowGizmos || active == null || active.m_Destroyed) return false;
            if (!IsObjectInActiveStage(active)) return false;
            var curStage = UnityEditor.SceneManagement.StageNavigationManager.instance.currentStage;
            if (curStage is UnityEditor.SceneManagement.ModelAssetPreviewStage) return false;
            if (curStage is UnityEditor.SceneManagement.PrefabStage ps
                && ps.mode == UnityEditor.SceneManagement.PrefabStage.Mode.InContext
                && ReferenceEquals(active, ps.prefabContentsRoot))
                return false;
            if (tool != Tool.Move && tool != Tool.Rotate && tool != Tool.Scale && tool != Tool.Rect && tool != Tool.Transform)
                return false;

            if (Tools.pivotMode == PivotMode.Center)
            {
                var ids = Selection.CurrentIdsSpan;
                Bounds combined = default;
                bool hasAny = false;
                for (int i = 0; i < ids.Length; i++)
                {
                    if (ObjectRegistry.FindById(ids[i]) is GameObject go && !go.m_Destroyed)
                    {
                        Vector3 p = TryComputeBounds(go, out var b) ? b.center : go.transform.position;
                        if (!hasAny) { combined = new Bounds(p, Vector3.zero); hasAny = true; }
                        else combined.Encapsulate(p);
                    }
                }
                origin = hasAny ? combined.center : (TryComputeBounds(active, out var ab) ? ab.center : active.transform.position);
            }
            else
            {
                origin = active.transform.position;
            }

            // Scale and Rect tools operate along local axes.
            bool useLocal = tool == Tool.Scale || tool == Tool.Rect || Tools.pivotRotation == PivotRotation.Local;
            basis = useLocal ? active.transform.rotation : Quaternion.identity;
            return true;
        }

        static bool TryComputeRectCorners(GameObject active, Vector3 origin, Quaternion basis, out Vector3 bl, out Vector3 br, out Vector3 tr, out Vector3 tl, out Vector3 uAxis, out Vector3 vAxis, out Vector3 normal)
        {
            if (active.transform is RectTransform rt)
            {
                rt.GetWorldCorners(s_RectCornersScratch);
                bl = s_RectCornersScratch[0];
                tl = s_RectCornersScratch[1];
                tr = s_RectCornersScratch[2];
                br = s_RectCornersScratch[3];
                Vector3 u = br - bl;
                Vector3 v = tl - bl;
                if (u.sqrMagnitude > 1e-6f && v.sqrMagnitude > 1e-6f)
                {
                    uAxis = u.normalized;
                    vAxis = v.normalized;
                    normal = Vector3.Cross(uAxis, vAxis).normalized;
                    return true;
                }
            }

            uAxis = basis * Vector3.right;
            vAxis = basis * Vector3.up;
            normal = basis * Vector3.forward;
            float hw = 0.6f, hh = 0.6f;
            Vector3 center = origin;
            if (TryComputeBounds(active, out var b))
            {
                center = b.center;
                Vector3 ext = b.extents;
                hw = Mathf.Max(0.25f, Mathf.Abs(Vector3.Dot(ext, uAxis)) + Mathf.Abs(ext.x) * 0.5f);
                hh = Mathf.Max(0.25f, Mathf.Abs(Vector3.Dot(ext, vAxis)) + Mathf.Abs(ext.y) * 0.5f);
            }
            bl = center - uAxis * hw - vAxis * hh;
            br = center + uAxis * hw - vAxis * hh;
            tr = center + uAxis * hw + vAxis * hh;
            tl = center - uAxis * hw + vAxis * hh;
            return true;
        }

        internal static float ComputeGizmoWorldSize(Camera cam, Vector3 origin)
        {
            if (cam == null || cam.m_Destroyed) return 1f;
            if (cam.orthographic)
                return Mathf.Max(0.02f, cam.orthographicSize * 0.30f);

            float depth = Vector3.Dot(origin - cam.transform.position, cam.transform.forward);
            if (depth <= cam.nearClipPlane * 0.5f) return 0f;
            float halfFovRad = Mathf.Deg2Rad * Mathf.Clamp(cam.fieldOfView, 5f, 170f) * 0.5f;
            float worldHeight = 2f * depth * Mathf.Tan(halfFovRad);
            return Mathf.Max(0.02f, worldHeight * GizmoScreenHeightFraction);
        }

        static void DrawTransformGizmoOverlay(Camera camera)
        {
            if (EditingCollider != null)
                DrawColliderEditHandles(camera, EditingCollider);

            if (s_VertexSnapHasSource)
            {
                EnsureTransformGizmoMeshes();
                GfxStream.Clear((byte)(GfxStream.ClearDepth | GfxStream.ClearStencil), Color.black);
                float vSize = ComputeGizmoWorldSize(camera, s_VertexSnapSourceWorld);
                if (vSize > 0f)
                {
                    var markerScale = new Vector3(vSize * 0.72f, vSize * 0.72f, vSize * 0.72f);
                    Gizmos.DrawEditorSolidMesh(s_CenterCubeMesh,
                        Matrix4x4.TRS(s_VertexSnapSourceWorld, camera.transform.rotation, markerScale),
                        s_GizmoYellow, lit: false);
                }
                if (s_VertexSnapHasTarget)
                {
                    float tSize = ComputeGizmoWorldSize(camera, s_VertexSnapTargetWorld);
                    if (tSize > 0f)
                    {
                        var tScale = new Vector3(tSize * 0.72f, tSize * 0.72f, tSize * 0.72f);
                        Gizmos.DrawEditorSolidMesh(s_CenterCubeMesh,
                            Matrix4x4.TRS(s_VertexSnapTargetWorld, camera.transform.rotation, tScale),
                            s_GizmoRect, lit: false);
                    }
                    Gizmos.DrawEditorLine(s_VertexSnapSourceWorld, s_VertexSnapTargetWorld, s_GizmoYellow);
                }
                if (s_ActiveHandle == GizmoHandle.Center && s_ActiveDragUndoName == "Vertex Snap")
                    return;
            }

            if (!TryGetGizmoFrame(out var active, out var tool, out var origin, out var basis))
                return;

            float size = ComputeGizmoWorldSize(camera, origin);
            if (size <= 0f) return;

            EnsureTransformGizmoMeshes();

            // Clear depth so the 3D transform gizmo always renders cleanly on top of scene geometry
            // while still self-occluding its own arrows/rings accurately.
            GfxStream.Clear((byte)(GfxStream.ClearDepth | GfxStream.ClearStencil), Color.black);

            var scaleVec = new Vector3(size, size, size);
            GizmoHandle highlighted = s_ActiveHandle != GizmoHandle.None ? s_ActiveHandle : s_HoverHandle;

            if (tool == Tool.Move || tool == Tool.Transform)
            {
                DrawAxisArrow(origin, basis, s_RotToX, scaleVec, highlighted == GizmoHandle.AxisX ? s_GizmoYellow : s_GizmoRed);
                DrawAxisArrow(origin, basis, s_RotToY, scaleVec, highlighted == GizmoHandle.AxisY ? s_GizmoYellow : s_GizmoGreen);
                if (!s_Is2DMode)
                    DrawAxisArrow(origin, basis, s_RotToZ, scaleVec, highlighted == GizmoHandle.AxisZ ? s_GizmoYellow : s_GizmoBlue);

                Gizmos.DrawEditorSolidMesh(s_CenterCubeMesh, Matrix4x4.TRS(origin, camera.transform.rotation, scaleVec * 0.72f),
                    highlighted == GizmoHandle.Center ? s_GizmoYellow : s_GizmoCenter, lit: false);
                DrawPlaneHandle(origin, basis, s_PlaneXYRot, scaleVec,
                    highlighted == GizmoHandle.PlaneXY ? s_GizmoPlaneHighlight : s_GizmoPlaneXY,
                    highlighted == GizmoHandle.PlaneXY ? s_GizmoYellow : s_GizmoBlue);
                if (!s_Is2DMode)
                {
                    DrawPlaneHandle(origin, basis, s_PlaneXZRot, scaleVec,
                        highlighted == GizmoHandle.PlaneXZ ? s_GizmoPlaneHighlight : s_GizmoPlaneXZ,
                        highlighted == GizmoHandle.PlaneXZ ? s_GizmoYellow : s_GizmoGreen);
                    DrawPlaneHandle(origin, basis, s_PlaneYZRot, scaleVec,
                        highlighted == GizmoHandle.PlaneYZ ? s_GizmoPlaneHighlight : s_GizmoPlaneYZ,
                        highlighted == GizmoHandle.PlaneYZ ? s_GizmoYellow : s_GizmoRed);
                }
            }
            if (tool == Tool.Rotate || tool == Tool.Transform)
            {
                var ringScale = tool == Tool.Transform ? scaleVec * CombinedRingRadius : scaleVec;
                var ring = tool == Tool.Transform ? RingAxis(highlighted) : highlighted;
                var eye = camera.orthographic ? -camera.transform.forward : (camera.transform.position - origin).normalized;
                if (!s_Is2DMode)
                {
                    DrawRing(origin, basis * s_RingXRot, eye, ringScale, ring == GizmoHandle.AxisX ? s_GizmoYellow : s_GizmoRed);
                    DrawRing(origin, basis * s_RingYRot, eye, ringScale, ring == GizmoHandle.AxisY ? s_GizmoYellow : s_GizmoGreen);
                }
                DrawRing(origin, basis * s_RingZRot, eye, ringScale, ring == GizmoHandle.AxisZ ? s_GizmoYellow : s_GizmoBlue);
                if (tool == Tool.Rotate)
                    DrawRing(origin, camera.transform.rotation, Vector3.zero, scaleVec * 1.18f,
                        highlighted == GizmoHandle.ViewRing ? s_GizmoYellow : s_GizmoViewRing);
            }
            else if (tool == Tool.Scale)
            {
                DrawScaleAxis(origin, basis, s_RotToX, scaleVec, highlighted == GizmoHandle.AxisX ? s_GizmoYellow : s_GizmoRed);
                DrawScaleAxis(origin, basis, s_RotToY, scaleVec, highlighted == GizmoHandle.AxisY ? s_GizmoYellow : s_GizmoGreen);
                if (!s_Is2DMode)
                    DrawScaleAxis(origin, basis, s_RotToZ, scaleVec, highlighted == GizmoHandle.AxisZ ? s_GizmoYellow : s_GizmoBlue);

                Gizmos.DrawEditorSolidMesh(s_CenterCubeMesh, Matrix4x4.TRS(origin, basis, scaleVec),
                    highlighted == GizmoHandle.Center ? s_GizmoYellow : s_GizmoCenter, lit: true);
            }
            else if (tool == Tool.Rect)
            {
                TryComputeRectCorners(active, origin, basis, out var bl, out var br, out var tr, out var tl, out _, out _, out _);
                Color bodyCol = highlighted == GizmoHandle.RectBody ? s_GizmoYellow : s_GizmoRect;
                Gizmos.DrawEditorLine(bl, br, highlighted == GizmoHandle.RectEdgeB ? s_GizmoYellow : bodyCol);
                Gizmos.DrawEditorLine(br, tr, highlighted == GizmoHandle.RectEdgeR ? s_GizmoYellow : bodyCol);
                Gizmos.DrawEditorLine(tr, tl, highlighted == GizmoHandle.RectEdgeT ? s_GizmoYellow : bodyCol);
                Gizmos.DrawEditorLine(tl, bl, highlighted == GizmoHandle.RectEdgeL ? s_GizmoYellow : bodyCol);

                Vector3 handleScale = new Vector3(size * 0.62f, size * 0.62f, size * 0.62f);
                Gizmos.DrawEditorSolidMesh(s_CenterCubeMesh, Matrix4x4.TRS(bl, basis, handleScale),
                    highlighted == GizmoHandle.RectCornerBL ? s_GizmoYellow : s_GizmoRect, lit: false);
                Gizmos.DrawEditorSolidMesh(s_CenterCubeMesh, Matrix4x4.TRS(br, basis, handleScale),
                    highlighted == GizmoHandle.RectCornerBR ? s_GizmoYellow : s_GizmoRect, lit: false);
                Gizmos.DrawEditorSolidMesh(s_CenterCubeMesh, Matrix4x4.TRS(tr, basis, handleScale),
                    highlighted == GizmoHandle.RectCornerTR ? s_GizmoYellow : s_GizmoRect, lit: false);
                Gizmos.DrawEditorSolidMesh(s_CenterCubeMesh, Matrix4x4.TRS(tl, basis, handleScale),
                    highlighted == GizmoHandle.RectCornerTL ? s_GizmoYellow : s_GizmoRect, lit: false);
                var edgeScale = handleScale * 0.72f;
                Gizmos.DrawEditorSolidMesh(s_CenterCubeMesh, Matrix4x4.TRS((bl + br) * 0.5f, basis, edgeScale),
                    highlighted == GizmoHandle.RectEdgeB ? s_GizmoYellow : s_GizmoRect, lit: false);
                Gizmos.DrawEditorSolidMesh(s_CenterCubeMesh, Matrix4x4.TRS((br + tr) * 0.5f, basis, edgeScale),
                    highlighted == GizmoHandle.RectEdgeR ? s_GizmoYellow : s_GizmoRect, lit: false);
                Gizmos.DrawEditorSolidMesh(s_CenterCubeMesh, Matrix4x4.TRS((tr + tl) * 0.5f, basis, edgeScale),
                    highlighted == GizmoHandle.RectEdgeT ? s_GizmoYellow : s_GizmoRect, lit: false);
                Gizmos.DrawEditorSolidMesh(s_CenterCubeMesh, Matrix4x4.TRS((tl + bl) * 0.5f, basis, edgeScale),
                    highlighted == GizmoHandle.RectEdgeL ? s_GizmoYellow : s_GizmoRect, lit: false);
                Vector3 rectCenter = (bl + br + tr + tl) * 0.25f;
                Gizmos.DrawEditorSolidMesh(s_CenterCubeMesh, Matrix4x4.TRS(rectCenter, basis, handleScale * 0.75f),
                    highlighted == GizmoHandle.RectBody ? s_GizmoYellow : s_GizmoCenter, lit: false);
            }
        }

        // The cached semicircle occupies +Y in its local plane. Aim it towards the
        // camera and fade its opposite half, keeping face-on handles continuous.
        static void DrawRing(Vector3 origin, Quaternion basis, Vector3 eye, Vector3 scale, Color color)
        {
            var local = Quaternion.Inverse(basis) * eye;
            float tilt = Mathf.Sqrt(local.x * local.x + local.y * local.y);
            if (tilt > 0.001f)
                basis *= Quaternion.AngleAxis(Mathf.Atan2(-local.x, local.y) * Mathf.Rad2Deg, Vector3.forward);
            var back = color;
            back.a *= 1f - Mathf.Clamp01(tilt * 3f) * 0.68f;
            Gizmos.DrawEditorSolidMesh(s_HalfRingMesh, Matrix4x4.TRS(origin, basis, scale), color, lit: false);
            Gizmos.DrawEditorSolidMesh(s_HalfRingMesh, Matrix4x4.TRS(origin, basis * new Quaternion(0f, 0f, 1f, 0f), scale), back, lit: false);
        }

        static void DrawAxisArrow(Vector3 origin, Quaternion basis, Quaternion axisRot, Vector3 scaleVec, Color color)
        {
            var m = Matrix4x4.TRS(origin, basis * axisRot, scaleVec);
            Gizmos.DrawEditorSolidMesh(s_ShaftMesh, m, color, lit: false);
            Gizmos.DrawEditorSolidMesh(s_ConeMesh, m, color, lit: false);
        }

        static void DrawScaleAxis(Vector3 origin, Quaternion basis, Quaternion axisRot, Vector3 scaleVec, Color color)
        {
            var m = Matrix4x4.TRS(origin, basis * axisRot, scaleVec);
            Gizmos.DrawEditorSolidMesh(s_ShaftMesh, m, color, lit: false);
            Gizmos.DrawEditorSolidMesh(s_CubeTipMesh, m, color, lit: false);
        }

        static void DrawPlaneHandle(Vector3 origin, Quaternion basis, Quaternion planeRot, Vector3 scaleVec, Color fill, Color border)
        {
            var m = Matrix4x4.TRS(origin, basis * planeRot, scaleVec);
            Gizmos.DrawEditorSolidMesh(s_PlaneQuadMesh, m, fill, lit: false);
            Gizmos.DrawEditorWireMesh(s_PlaneBorderMesh, m, border);
        }

        // ── Pure Gizmo Math Helpers (unit-tested) ────────────────────────────────────────────

        internal static float DistancePointToSegment2D(Vector2 p, Vector2 a, Vector2 b)
        {
            Vector2 ab = b - a;
            float lenSq = ab.sqrMagnitude;
            if (lenSq < 1e-8f) return (p - a).magnitude;
            float t = Mathf.Clamp01(Vector2.Dot(p - a, ab) / lenSq);
            Vector2 closest = a + ab * t;
            return (p - closest).magnitude;
        }

        /// <summary>Computes the parameter <paramref name="param"/> along the 3D line
        /// <c>axisOrigin + param * axisDir</c> closest to <paramref name="ray"/>.</summary>
        internal static bool ComputeAxisRayParam(Ray ray, Vector3 axisOrigin, Vector3 axisDir, out float param)
        {
            param = 0f;
            float dirSq = axisDir.sqrMagnitude;
            if (dirSq < 1e-8f) return false;
            Vector3 v = axisDir / Mathf.Sqrt(dirSq);
            Vector3 u = ray.direction.normalized;
            Vector3 w0 = ray.origin - axisOrigin;

            float b = Vector3.Dot(u, v);
            float denom = 1f - b * b;
            if (denom < 1e-4f) return false;

            float d = Vector3.Dot(u, w0);
            float e = Vector3.Dot(v, w0);
            float t = (e - b * d) / denom;
            if (!float.IsFinite(t)) return false;

            param = t;
            return true;
        }

        internal static bool IntersectRayPlane(Ray ray, Vector3 planeOrigin, Vector3 planeNormal, out Vector3 hitPoint)
        {
            hitPoint = Vector3.zero;
            float denom = Vector3.Dot(ray.direction, planeNormal);
            if (Mathf.Abs(denom) < 1e-5f) return false;
            float t = Vector3.Dot(planeOrigin - ray.origin, planeNormal) / denom;
            if (!float.IsFinite(t) || t < 0f) return false;
            hitPoint = ray.origin + ray.direction * t;
            return true;
        }

        internal static bool ComputeRotateDeltaAngle(Ray ray, Vector3 origin, Vector3 axis, Vector3 startDir, out float angleDeg)
        {
            angleDeg = 0f;
            if (!IntersectRayPlane(ray, origin, axis, out var hit)) return false;
            Vector3 cur = hit - origin;
            if (cur.sqrMagnitude < 1e-6f) return false;
            cur.Normalize();
            angleDeg = Vector3.SignedAngle(startDir, cur, axis);
            return float.IsFinite(angleDeg);
        }

        internal static float ComputeScaleComponent(float startScale, float deltaNormalized)
        {
            if (Mathf.Abs(startScale) > 1e-4f)
                return startScale * (1f + deltaNormalized);
            return startScale + deltaNormalized;
        }

        // ── Gizmo Hit Testing ────────────────────────────────────────────────────────────────

        static GizmoHandle RingAxis(GizmoHandle handle) => handle switch
        {
            GizmoHandle.RingX => GizmoHandle.AxisX,
            GizmoHandle.RingY => GizmoHandle.AxisY,
            GizmoHandle.RingZ => GizmoHandle.AxisZ,
            _ => GizmoHandle.None,
        };

        internal static GizmoHandle HitTestGizmo(Camera cam, Vector2 mousePos, bool shift = false)
        {
            if (cam == null || cam.m_Destroyed || !IsFinite(mousePos)) return GizmoHandle.None;
            if (EditingCollider is Collider editCol)
            {
                var colHit = HitTestColliderHandles(cam, editCol, mousePos);
                if (colHit != GizmoHandle.None) return colHit;
            }
            if (!TryGetGizmoFrame(out var active, out var tool, out var origin, out var basis))
                return GizmoHandle.None;

            float size = ComputeGizmoWorldSize(cam, origin);
            if (size <= 0f) return GizmoHandle.None;

            Vector3 axisX = basis * Vector3.right;
            Vector3 axisY = basis * Vector3.up;
            Vector3 axisZ = basis * Vector3.forward;

            if (tool == Tool.Move || tool == Tool.Transform)
            {
                if (shift)
                {
                    Vector3 center = cam.WorldToScreenPoint(origin);
                    if (center.z > 0f && (mousePos - new Vector2(center.x, center.y)).magnitude <= GizmoPickThresholdPx)
                        return GizmoHandle.Center;
                }
                var ray = cam.ScreenPointToRay(new Vector3(mousePos.x, mousePos.y, 0f));
                GizmoHandle planeHit = HitTestMovePlanes(ray, origin, axisX, axisY, axisZ, size);
                if (planeHit != GizmoHandle.None) return planeHit;
                GizmoHandle axisHit = HitTestAxesScreen(cam, mousePos, origin, axisX, axisY, axisZ, size * 1.05f);
                if (axisHit != GizmoHandle.None) return axisHit;
                if (tool == Tool.Transform)
                    return HitTestRotateRingsScreen(cam, mousePos, origin, axisX, axisY, axisZ, size * CombinedRingRadius, includeViewRing: false) switch
                    {
                        GizmoHandle.AxisX => GizmoHandle.RingX,
                        GizmoHandle.AxisY => GizmoHandle.RingY,
                        GizmoHandle.AxisZ => GizmoHandle.RingZ,
                        _ => GizmoHandle.None,
                    };
                return GizmoHandle.None;
            }

            if (tool == Tool.Rotate)
                return HitTestRotateRingsScreen(cam, mousePos, origin, axisX, axisY, axisZ, size, includeViewRing: true);

            if (tool == Tool.Scale)
            {
                Vector3 centerSp = cam.WorldToScreenPoint(origin);
                if (centerSp.z > 0f && (mousePos - new Vector2(centerSp.x, centerSp.y)).magnitude <= GizmoPickThresholdPx)
                    return GizmoHandle.Center;
                return HitTestAxesScreen(cam, mousePos, origin, axisX, axisY, axisZ, size);
            }

            if (tool == Tool.Rect)
                return HitTestRectHandles(cam, active, mousePos, origin, basis);

            return GizmoHandle.None;
        }

        static GizmoHandle HitTestRectHandles(Camera cam, GameObject active, Vector2 mousePos, Vector3 origin, Quaternion basis)
        {
            TryComputeRectCorners(active, origin, basis, out var bl, out var br, out var tr, out var tl, out var uAxis, out var vAxis, out var normal);
            var view = cam.worldToCameraMatrix;
            var vp = cam.projectionMatrix * view;
            var rect = cam.pixelRect;

            if (TryProjectToScreen(view, vp, rect, bl, out var sbl) && (mousePos - sbl).magnitude <= GizmoPickThresholdPx) return GizmoHandle.RectCornerBL;
            if (TryProjectToScreen(view, vp, rect, br, out var sbr) && (mousePos - sbr).magnitude <= GizmoPickThresholdPx) return GizmoHandle.RectCornerBR;
            if (TryProjectToScreen(view, vp, rect, tr, out var str) && (mousePos - str).magnitude <= GizmoPickThresholdPx) return GizmoHandle.RectCornerTR;
            if (TryProjectToScreen(view, vp, rect, tl, out var stl) && (mousePos - stl).magnitude <= GizmoPickThresholdPx) return GizmoHandle.RectCornerTL;

            if (TryProjectToScreen(view, vp, rect, bl, out sbl) && TryProjectToScreen(view, vp, rect, br, out sbr)
                && DistancePointToSegment2D(mousePos, sbl, sbr) <= GizmoPickThresholdPx * 0.85f) return GizmoHandle.RectEdgeB;
            if (TryProjectToScreen(view, vp, rect, br, out sbr) && TryProjectToScreen(view, vp, rect, tr, out str)
                && DistancePointToSegment2D(mousePos, sbr, str) <= GizmoPickThresholdPx * 0.85f) return GizmoHandle.RectEdgeR;
            if (TryProjectToScreen(view, vp, rect, tr, out str) && TryProjectToScreen(view, vp, rect, tl, out stl)
                && DistancePointToSegment2D(mousePos, str, stl) <= GizmoPickThresholdPx * 0.85f) return GizmoHandle.RectEdgeT;
            if (TryProjectToScreen(view, vp, rect, tl, out stl) && TryProjectToScreen(view, vp, rect, bl, out sbl)
                && DistancePointToSegment2D(mousePos, stl, sbl) <= GizmoPickThresholdPx * 0.85f) return GizmoHandle.RectEdgeL;

            var ray = cam.ScreenPointToRay(new Vector3(mousePos.x, mousePos.y, 0f));
            if (IntersectRayPlane(ray, bl, normal, out var hit))
            {
                Vector3 rel = hit - bl;
                float uLen = (br - bl).magnitude;
                float vLen = (tl - bl).magnitude;
                float u = Vector3.Dot(rel, uAxis);
                float v = Vector3.Dot(rel, vAxis);
                if (u >= 0f && u <= uLen && v >= 0f && v <= vLen)
                    return GizmoHandle.RectBody;
            }
            return GizmoHandle.None;
        }

        static GizmoHandle HitTestMovePlanes(Ray ray, Vector3 origin, Vector3 ax, Vector3 ay, Vector3 az, float size)
        {
            float bestT = float.PositiveInfinity;
            GizmoHandle best = GizmoHandle.None;
            float minB = PlaneHandleMin * size;
            float maxB = PlaneHandleMax * size;

            void Test(Vector3 normal, Vector3 uAxis, Vector3 vAxis, GizmoHandle handle)
            {
                if (!IntersectRayPlane(ray, origin, normal, out var hit)) return;
                Vector3 rel = hit - origin;
                float u = Vector3.Dot(rel, uAxis);
                float v = Vector3.Dot(rel, vAxis);
                if (u >= minB && u <= maxB && v >= minB && v <= maxB)
                {
                    float dist = (hit - ray.origin).sqrMagnitude;
                    if (dist < bestT) { bestT = dist; best = handle; }
                }
            }

            Test(az, ax, ay, GizmoHandle.PlaneXY);
            if (!s_Is2DMode)
            {
                Test(ay, ax, az, GizmoHandle.PlaneXZ);
                Test(ax, ay, az, GizmoHandle.PlaneYZ);
            }
            return best;
        }

        static GizmoHandle HitTestAxesScreen(Camera cam, Vector2 mousePos, Vector3 origin, Vector3 ax, Vector3 ay, Vector3 az, float length)
        {
            var view = cam.worldToCameraMatrix;
            var vp = cam.projectionMatrix * view;
            var rect = cam.pixelRect;

            float bestDist = GizmoPickThresholdPx;
            GizmoHandle best = GizmoHandle.None;
            float startOffset = length * AxisDeadZoneFraction;

            void Test(Vector3 axis, GizmoHandle handle)
            {
                if (!TryProjectToScreen(view, vp, rect, origin + axis * startOffset, out var pStart)) return;
                if (!TryProjectToScreen(view, vp, rect, origin + axis * length, out var pEnd)) return;
                if ((pEnd - pStart).sqrMagnitude < MinAxisScreenLengthPxSq) return;
                float d = DistancePointToSegment2D(mousePos, pStart, pEnd);
                if (d < bestDist)
                {
                    bestDist = d;
                    best = handle;
                }
            }

            Test(ax, GizmoHandle.AxisX);
            Test(ay, GizmoHandle.AxisY);
            if (!s_Is2DMode) Test(az, GizmoHandle.AxisZ);
            return best;
        }

        static GizmoHandle HitTestRotateRingsScreen(Camera cam, Vector2 mousePos, Vector3 origin, Vector3 ax, Vector3 ay, Vector3 az, float radius, bool includeViewRing)
        {
            var view = cam.worldToCameraMatrix;
            var vp = cam.projectionMatrix * view;
            var rect = cam.pixelRect;

            float bestDist = GizmoPickThresholdPx;
            GizmoHandle best = GizmoHandle.None;

            void TestRing(Vector3 uAxis, Vector3 vAxis, float r, GizmoHandle handle)
            {
                Vector3 prevW = origin + uAxis * r;
                bool prevValid = TryProjectToScreen(view, vp, rect, prevW, out var prevSp);
                for (int i = 1; i <= RingSegments; i++)
                {
                    Vector3 curW = origin + (uAxis * s_RingCos[i] + vAxis * s_RingSin[i]) * r;
                    bool curValid = TryProjectToScreen(view, vp, rect, curW, out var curSp);
                    if (prevValid && curValid)
                    {
                        float d = DistancePointToSegment2D(mousePos, prevSp, curSp);
                        if (d < bestDist)
                        {
                            bestDist = d;
                            best = handle;
                        }
                    }
                    prevSp = curSp;
                    prevValid = curValid;
                }
            }

            if (!s_Is2DMode)
            {
                TestRing(ay, az, radius, GizmoHandle.AxisX);
                TestRing(ax, az, radius, GizmoHandle.AxisY);
            }
            TestRing(ax, ay, radius, GizmoHandle.AxisZ);
            if (includeViewRing)
                TestRing(cam.transform.right, cam.transform.up, radius * 1.18f, GizmoHandle.ViewRing);
            return best;
        }

        static bool TryProjectToScreen(in Matrix4x4 view, in Matrix4x4 vp, in Rect pixelRect, Vector3 worldPos, out Vector2 screenPos)
        {
            float depth = -(view.m20 * worldPos.x + view.m21 * worldPos.y + view.m22 * worldPos.z + view.m23);
            if (depth <= 0f)
            {
                screenPos = default;
                return false;
            }
            float cw = vp.m30 * worldPos.x + vp.m31 * worldPos.y + vp.m32 * worldPos.z + vp.m33;
            if (Mathf.Approximately(cw, 0f))
            {
                screenPos = new Vector2(pixelRect.x + 0.5f * pixelRect.width, pixelRect.y + 0.5f * pixelRect.height);
                return true;
            }
            float cx = vp.m00 * worldPos.x + vp.m01 * worldPos.y + vp.m02 * worldPos.z + vp.m03;
            float cy = vp.m10 * worldPos.x + vp.m11 * worldPos.y + vp.m12 * worldPos.z + vp.m13;
            float vx = (cx / cw) * 0.5f + 0.5f;
            float vy = (cy / cw) * 0.5f + 0.5f;
            screenPos = new Vector2(pixelRect.x + vx * pixelRect.width, pixelRect.y + vy * pixelRect.height);
            return IsFinite(screenPos);
        }

        // ── Gizmo Drag Lifecycle & Grouped Undo ──────────────────────────────────────────────

        internal static bool BeginGizmoDrag(Camera cam, Vector2 mousePos, GizmoHandle handle)
        {
            if (handle == GizmoHandle.None || cam == null || cam.m_Destroyed || !IsFinite(mousePos)) return false;
            if (IsColliderHandle(handle))
                return BeginColliderHandleDrag(cam, mousePos, handle);
            if (!TryGetGizmoFrame(out var active, out var tool, out var origin, out var basis))
                return false;

            float size = ComputeGizmoWorldSize(cam, origin);
            if (size <= 0f) return false;

            CollectDragTargets(active);
            if (s_DragTargets.Count == 0) return false;

            var ray = cam.ScreenPointToRay(new Vector3(mousePos.x, mousePos.y, 0f));
            Vector3 ax = basis * Vector3.right;
            Vector3 ay = basis * Vector3.up;
            Vector3 az = basis * Vector3.forward;

            s_ActiveHandle = handle;
            if (tool == Tool.Transform && RingAxis(handle) != GizmoHandle.None)
            {
                tool = Tool.Rotate;
                handle = RingAxis(handle);
            }
            s_DragTool = tool;
            s_DragOrigin = origin;
            s_DragBasis = basis;
            s_DragStartMousePos = mousePos;
            s_DragStartGizmoSize = size;
            s_DragModified = false;
            s_DragUsePlaneAngle = false;

            if (tool == Tool.Move || tool == Tool.Transform)
            {
                if (handle is GizmoHandle.AxisX or GizmoHandle.AxisY or GizmoHandle.AxisZ)
                {
                    s_DragAxis = handle == GizmoHandle.AxisX ? ax : handle == GizmoHandle.AxisY ? ay : az;
                    if (!ComputeAxisRayParam(ray, origin, s_DragAxis, out s_DragStartParam))
                    {
                        CancelGizmoDrag();
                        return false;
                    }
                }
                else
                {
                    s_DragPlaneNormal = handle == GizmoHandle.Center ? cam.transform.forward : handle == GizmoHandle.PlaneXY ? az : handle == GizmoHandle.PlaneXZ ? ay : ax;
                    if (!IntersectRayPlane(ray, origin, s_DragPlaneNormal, out s_DragStartPlaneHit))
                    {
                        CancelGizmoDrag();
                        return false;
                    }
                }
            }
            else if (tool == Tool.Rotate)
            {
                s_DragAxis = handle == GizmoHandle.ViewRing
                    ? cam.transform.forward
                    : handle == GizmoHandle.AxisX ? ax : handle == GizmoHandle.AxisY ? ay : az;
                if (Mathf.Abs(Vector3.Dot(ray.direction, s_DragAxis)) >= 0.08f
                    && IntersectRayPlane(ray, origin, s_DragAxis, out var hit)
                    && (hit - origin).sqrMagnitude > 1e-6f)
                {
                    s_DragStartRingDir = (hit - origin).normalized;
                    s_DragUsePlaneAngle = true;
                }
            }
            else if (tool == Tool.Scale)
            {
                if (handle is GizmoHandle.AxisX or GizmoHandle.AxisY or GizmoHandle.AxisZ)
                {
                    s_DragAxis = handle == GizmoHandle.AxisX ? ax : handle == GizmoHandle.AxisY ? ay : az;
                    if (!ComputeAxisRayParam(ray, origin, s_DragAxis, out s_DragStartParam))
                    {
                        CancelGizmoDrag();
                        return false;
                    }
                }
            }
            else if (tool == Tool.Rect)
            {
                TryComputeRectCorners(active, origin, basis, out var bl, out var br, out _, out var tl, out s_DragRectU, out s_DragRectV, out s_DragPlaneNormal);
                s_DragRectHalfW = Mathf.Max(0.1f, (br - bl).magnitude * 0.5f);
                s_DragRectHalfH = Mathf.Max(0.1f, (tl - bl).magnitude * 0.5f);
                if (!IntersectRayPlane(ray, origin, s_DragPlaneNormal, out s_DragStartPlaneHit))
                {
                    CancelGizmoDrag();
                    return false;
                }
            }

            return true;
        }

        static void CollectDragTargets(GameObject active)
        {
            s_DragTargets.Clear();
            var ids = Selection.CurrentIdsSpan;
            for (int i = 0; i < ids.Length; i++)
            {
                if (ObjectRegistry.FindById(ids[i]) is GameObject go && !go.m_Destroyed)
                {
                    // Skip if an ancestor is also selected so parent+child don't double-translate.
                    if (HasSelectedAncestor(go.transform)) continue;
                    var t = go.transform;
                    var rt = t as RectTransform;
                    s_DragTargets.Add(new DragTargetState
                    {
                        Transform = t,
                        RectTransform = rt,
                        StartPos = t.position,
                        StartRot = t.rotation,
                        StartScale = t.localScale,
                        StartLocalPos = t.localPosition,
                        StartLocalRot = t.localRotation,
                        StartLocalScale = t.localScale,
                        StartSizeDelta = rt != null ? rt.sizeDelta : Vector2.zero,
                        StartAnchoredPos = rt != null ? rt.anchoredPosition : Vector2.zero,
                        FinalPos = t.position,
                        FinalRot = t.rotation,
                        FinalScale = t.localScale,
                        FinalSizeDelta = rt != null ? rt.sizeDelta : Vector2.zero,
                        FinalAnchoredPos = rt != null ? rt.anchoredPosition : Vector2.zero,
                    });
                }
            }
            if (s_DragTargets.Count == 0 && active != null && !active.m_Destroyed)
            {
                var t = active.transform;
                var rt = t as RectTransform;
                s_DragTargets.Add(new DragTargetState
                {
                    Transform = t,
                    RectTransform = rt,
                    StartPos = t.position,
                    StartRot = t.rotation,
                    StartScale = t.localScale,
                    StartLocalPos = t.localPosition,
                    StartLocalRot = t.localRotation,
                    StartLocalScale = t.localScale,
                    StartSizeDelta = rt != null ? rt.sizeDelta : Vector2.zero,
                    StartAnchoredPos = rt != null ? rt.anchoredPosition : Vector2.zero,
                    FinalPos = t.position,
                    FinalRot = t.rotation,
                    FinalScale = t.localScale,
                    FinalSizeDelta = rt != null ? rt.sizeDelta : Vector2.zero,
                    FinalAnchoredPos = rt != null ? rt.anchoredPosition : Vector2.zero,
                });
            }
        }

        static bool HasSelectedAncestor(Transform t)
        {
            for (var p = t.parent; p != null; p = p.parent)
            {
                if (p.gameObject != null && Selection.Contains(p.gameObject))
                    return true;
            }
            return false;
        }

        internal static void UpdateGizmoDrag(Camera cam, Vector2 mousePos)
        {
            if (s_ActiveHandle == GizmoHandle.None || cam == null || cam.m_Destroyed || !IsFinite(mousePos)) return;
            if (IsColliderHandle(s_ActiveHandle))
            {
                UpdateColliderHandleDrag(cam, mousePos);
                return;
            }
            if (s_DragTargets.Count == 0) { CancelGizmoDrag(); return; }

            var ray = cam.ScreenPointToRay(new Vector3(mousePos.x, mousePos.y, 0f));
            bool ctrlHeld = Input.KeyHeld(KeyCode.LeftControl) || Input.KeyHeld(KeyCode.RightControl)
                || Input.KeyHeld(KeyCode.LeftCommand) || Input.KeyHeld(KeyCode.RightCommand);
            bool shiftHeld = Input.KeyHeld(KeyCode.LeftShift) || Input.KeyHeld(KeyCode.RightShift);
            bool snap = s_SnapEnabled || (ctrlHeld && !shiftHeld);

            if (s_DragTool == Tool.Move || s_DragTool == Tool.Transform)
            {
                Vector3 delta = Vector3.zero;
                if (s_ActiveHandle == GizmoHandle.Center && ctrlHeld && shiftHeld)
                {
                    // Ctrl+Shift Surface Snap: raycast active-stage surfaces ignoring dragged subtrees.
                    PopulateDragIgnoreSubtrees();
                    if (TryComputeSurfaceSnapPoint(cam, mousePos, s_DragIgnoreIds, out var surfaceHit, out _, out _))
                    {
                        delta = surfaceHit - s_DragOrigin;
                        s_ActiveDragUndoName = "Surface Snap";
                    }
                    else if (IntersectRayPlane(ray, s_DragOrigin, s_DragPlaneNormal, out var fallbackHit))
                    {
                        delta = fallbackHit - s_DragStartPlaneHit;
                    }
                    else
                    {
                        return;
                    }
                }
                else if (s_ActiveHandle is GizmoHandle.AxisX or GizmoHandle.AxisY or GizmoHandle.AxisZ)
                {
                    if (!ComputeAxisRayParam(ray, s_DragOrigin, s_DragAxis, out float curParam)) return;
                    float dist = curParam - s_DragStartParam;
                    if (snap && s_MoveSnapStep > 1e-4f)
                        dist = Mathf.Round(dist / s_MoveSnapStep) * s_MoveSnapStep;
                    delta = s_DragAxis * dist;
                }
                else
                {
                    if (!IntersectRayPlane(ray, s_DragOrigin, s_DragPlaneNormal, out var curHit)) return;
                    delta = curHit - s_DragStartPlaneHit;
                    if (snap && s_MoveSnapStep > 1e-4f)
                    {
                        delta.x = Mathf.Round(delta.x / s_MoveSnapStep) * s_MoveSnapStep;
                        delta.y = Mathf.Round(delta.y / s_MoveSnapStep) * s_MoveSnapStep;
                        delta.z = Mathf.Round(delta.z / s_MoveSnapStep) * s_MoveSnapStep;
                    }
                }
                if (!IsFinite(delta)) return;
                if (delta.sqrMagnitude > 1e-10f) s_DragModified = true;
                for (int i = 0; i < s_DragTargets.Count; i++)
                {
                    var st = s_DragTargets[i];
                    if (st.Transform == null || st.Transform.m_Destroyed) continue;
                    st.FinalPos = st.StartPos + delta;
                    st.Transform.position = st.FinalPos;
                    s_DragTargets[i] = st;
                }
            }
            else if (s_DragTool == Tool.Rotate)
            {
                float angleDeg;
                if (s_DragUsePlaneAngle)
                {
                    if (!ComputeRotateDeltaAngle(ray, s_DragOrigin, s_DragAxis, s_DragStartRingDir, out angleDeg))
                        return;
                }
                else
                {
                    angleDeg = (mousePos.x - s_DragStartMousePos.x) * 0.5f;
                }

                if (!float.IsFinite(angleDeg)) return;
                if (snap && s_RotateSnapStep > 1e-3f)
                    angleDeg = Mathf.Round(angleDeg / s_RotateSnapStep) * s_RotateSnapStep;
                if (Mathf.Abs(angleDeg) > 1e-4f) s_DragModified = true;
                Quaternion deltaRot = Quaternion.AngleAxis(angleDeg, s_DragAxis);
                for (int i = 0; i < s_DragTargets.Count; i++)
                {
                    var st = s_DragTargets[i];
                    if (st.Transform == null || st.Transform.m_Destroyed) continue;
                    st.FinalRot = deltaRot * st.StartRot;
                    st.Transform.rotation = st.FinalRot;
                    if (s_DragTargets.Count > 1 || Tools.pivotMode == PivotMode.Center)
                    {
                        st.FinalPos = s_DragOrigin + deltaRot * (st.StartPos - s_DragOrigin);
                        st.Transform.position = st.FinalPos;
                    }
                    s_DragTargets[i] = st;
                }
            }
            else if (s_DragTool == Tool.Scale)
            {
                if (s_ActiveHandle == GizmoHandle.Center)
                {
                    float normDelta = (mousePos.x - s_DragStartMousePos.x) * 0.01f;
                    if (!float.IsFinite(normDelta)) return;
                    if (snap && s_ScaleSnapStep > 1e-4f)
                        normDelta = Mathf.Round(normDelta / s_ScaleSnapStep) * s_ScaleSnapStep;
                    if (Mathf.Abs(normDelta) > 1e-4f) s_DragModified = true;
                    for (int i = 0; i < s_DragTargets.Count; i++)
                    {
                        var st = s_DragTargets[i];
                        if (st.Transform == null || st.Transform.m_Destroyed) continue;
                        Vector3 s = st.StartScale;
                        s.x = ComputeScaleComponent(s.x, normDelta);
                        s.y = ComputeScaleComponent(s.y, normDelta);
                        s.z = ComputeScaleComponent(s.z, normDelta);
                        if (!IsFinite(s)) continue;
                        st.FinalScale = s;
                        st.Transform.localScale = st.FinalScale;
                        s_DragTargets[i] = st;
                    }
                }
                else
                {
                    if (!ComputeAxisRayParam(ray, s_DragOrigin, s_DragAxis, out float curParam)) return;
                    float normDelta = (curParam - s_DragStartParam) / Mathf.Max(0.05f, s_DragStartGizmoSize);
                    if (!float.IsFinite(normDelta)) return;
                    if (snap && s_ScaleSnapStep > 1e-4f)
                        normDelta = Mathf.Round(normDelta / s_ScaleSnapStep) * s_ScaleSnapStep;
                    if (Mathf.Abs(normDelta) > 1e-4f) s_DragModified = true;
                    for (int i = 0; i < s_DragTargets.Count; i++)
                    {
                        var st = s_DragTargets[i];
                        if (st.Transform == null || st.Transform.m_Destroyed) continue;
                        Vector3 s = st.StartScale;
                        if (s_ActiveHandle == GizmoHandle.AxisX) s.x = ComputeScaleComponent(s.x, normDelta);
                        else if (s_ActiveHandle == GizmoHandle.AxisY) s.y = ComputeScaleComponent(s.y, normDelta);
                        else if (s_ActiveHandle == GizmoHandle.AxisZ) s.z = ComputeScaleComponent(s.z, normDelta);
                        if (!IsFinite(s)) continue;
                        st.FinalScale = s;
                        st.Transform.localScale = st.FinalScale;
                        s_DragTargets[i] = st;
                    }
                }
            }
            else if (s_DragTool == Tool.Rect)
            {
                if (!IntersectRayPlane(ray, s_DragOrigin, s_DragPlaneNormal, out var curHit)) return;
                Vector3 delta = curHit - s_DragStartPlaneHit;
                if (!IsFinite(delta)) return;
                float du = Vector3.Dot(delta, s_DragRectU);
                float dv = Vector3.Dot(delta, s_DragRectV);
                if (snap && s_MoveSnapStep > 1e-4f)
                {
                    du = Mathf.Round(du / s_MoveSnapStep) * s_MoveSnapStep;
                    dv = Mathf.Round(dv / s_MoveSnapStep) * s_MoveSnapStep;
                }
                if (Mathf.Abs(du) > 1e-5f || Mathf.Abs(dv) > 1e-5f) s_DragModified = true;

                if (s_ActiveHandle == GizmoHandle.RectBody)
                {
                    Vector3 moveDelta = s_DragRectU * du + s_DragRectV * dv;
                    for (int i = 0; i < s_DragTargets.Count; i++)
                    {
                        var st = s_DragTargets[i];
                        if (st.Transform == null || st.Transform.m_Destroyed) continue;
                        st.FinalPos = st.StartPos + moveDelta;
                        st.Transform.position = st.FinalPos;
                        if (st.RectTransform != null) st.FinalAnchoredPos = st.RectTransform.anchoredPosition;
                        s_DragTargets[i] = st;
                    }
                }
                else
                {
                    float sxSign = s_ActiveHandle is GizmoHandle.RectCornerBR or GizmoHandle.RectCornerTR or GizmoHandle.RectEdgeR ? 1f
                        : s_ActiveHandle is GizmoHandle.RectCornerBL or GizmoHandle.RectCornerTL or GizmoHandle.RectEdgeL ? -1f : 0f;
                    float sySign = s_ActiveHandle is GizmoHandle.RectCornerTL or GizmoHandle.RectCornerTR or GizmoHandle.RectEdgeT ? 1f
                        : s_ActiveHandle is GizmoHandle.RectCornerBL or GizmoHandle.RectCornerBR or GizmoHandle.RectEdgeB ? -1f : 0f;

                    float scaleDu = sxSign * du / Mathf.Max(0.1f, s_DragRectHalfW * 2f);
                    float scaleDv = sySign * dv / Mathf.Max(0.1f, s_DragRectHalfH * 2f);
                    Vector3 posShift = s_DragRectU * (sxSign != 0f ? du * 0.5f : 0f)
                        + s_DragRectV * (sySign != 0f ? dv * 0.5f : 0f);

                    for (int i = 0; i < s_DragTargets.Count; i++)
                    {
                        var st = s_DragTargets[i];
                        if (st.Transform == null || st.Transform.m_Destroyed) continue;
                        if (st.RectTransform != null)
                        {
                            Vector3 ls = st.RectTransform.lossyScale;
                            float localDu = du / Mathf.Max(1e-4f, Mathf.Abs(ls.x));
                            float localDv = dv / Mathf.Max(1e-4f, Mathf.Abs(ls.y));
                            Vector2 sd = st.StartSizeDelta;
                            if (sxSign != 0f) sd.x = Mathf.Max(1f, sd.x + sxSign * localDu);
                            if (sySign != 0f) sd.y = Mathf.Max(1f, sd.y + sySign * localDv);
                            st.FinalSizeDelta = sd;
                            st.RectTransform.sizeDelta = sd;
                            st.FinalPos = st.StartPos + posShift;
                            st.Transform.position = st.FinalPos;
                            st.FinalAnchoredPos = st.RectTransform.anchoredPosition;
                        }
                        else
                        {
                            Vector3 sc = st.StartScale;
                            if (sxSign != 0f) sc.x = ComputeScaleComponent(sc.x, scaleDu);
                            if (sySign != 0f) sc.y = ComputeScaleComponent(sc.y, scaleDv);
                            st.FinalScale = sc;
                            st.Transform.localScale = sc;
                            st.FinalPos = st.StartPos + posShift;
                            st.Transform.position = st.FinalPos;
                        }
                        s_DragTargets[i] = st;
                    }
                }
            }
        }

        internal static void EndGizmoDrag()
        {
            if (s_ActiveHandle == GizmoHandle.None) return;
            if (IsColliderHandle(s_ActiveHandle))
            {
                EndColliderHandleDrag();
                return;
            }

            if (s_DragModified && s_DragTargets.Count > 0)
            {
                string undoName = !string.IsNullOrEmpty(s_ActiveDragUndoName)
                    ? s_ActiveDragUndoName
                    : s_DragTool switch
                    {
                        Tool.Move => "Move",
                        Tool.Rotate => "Rotate",
                        Tool.Scale => "Scale",
                        Tool.Rect => "Rect Tool",
                        _ => "Transform",
                    };

                bool multiTarget = s_DragTargets.Count > 1;
                // Temporarily restore start local state so a single grouped Undo record captures the
                // exact pre-drag state without injecting world->local drift on zero/skewed parents.
                for (int i = 0; i < s_DragTargets.Count; i++)
                {
                    var st = s_DragTargets[i];
                    if (st.Transform == null || st.Transform.m_Destroyed) continue;
                    if (s_DragTool == Tool.Move || s_DragTool == Tool.Transform)
                    {
                        st.Transform.localPosition = st.StartLocalPos;
                    }
                    else if (s_DragTool == Tool.Rotate)
                    {
                        st.Transform.localRotation = st.StartLocalRot;
                        if (multiTarget || Tools.pivotMode == PivotMode.Center) st.Transform.localPosition = st.StartLocalPos;
                    }
                    else if (s_DragTool == Tool.Scale)
                    {
                        st.Transform.localScale = st.StartLocalScale;
                    }
                    else if (s_DragTool == Tool.Rect)
                    {
                        st.Transform.localPosition = st.StartLocalPos;
                        st.Transform.localScale = st.StartLocalScale;
                        if (st.RectTransform != null)
                        {
                            st.RectTransform.sizeDelta = st.StartSizeDelta;
                            st.RectTransform.anchoredPosition = st.StartAnchoredPos;
                        }
                    }
                }

                Undo.IncrementCurrentGroup();
                int group = Undo.GetCurrentGroup();
                for (int i = 0; i < s_DragTargets.Count; i++)
                {
                    var st = s_DragTargets[i];
                    if (st.Transform == null || st.Transform.m_Destroyed) continue;
                    Undo.RecordObject(st.Transform, undoName);
                }

                for (int i = 0; i < s_DragTargets.Count; i++)
                {
                    var st = s_DragTargets[i];
                    if (st.Transform == null || st.Transform.m_Destroyed) continue;
                    if (s_DragTool == Tool.Move || s_DragTool == Tool.Transform)
                    {
                        st.Transform.position = st.FinalPos;
                    }
                    else if (s_DragTool == Tool.Rotate)
                    {
                        st.Transform.rotation = st.FinalRot;
                        if (multiTarget || Tools.pivotMode == PivotMode.Center) st.Transform.position = st.FinalPos;
                    }
                    else if (s_DragTool == Tool.Scale)
                    {
                        st.Transform.localScale = st.FinalScale;
                    }
                    else if (s_DragTool == Tool.Rect)
                    {
                        if (st.RectTransform != null)
                        {
                            st.RectTransform.sizeDelta = st.FinalSizeDelta;
                            st.Transform.position = st.FinalPos;
                        }
                        else
                        {
                            st.Transform.localScale = st.FinalScale;
                            st.Transform.position = st.FinalPos;
                        }
                    }
                    if (!EditorSession.IsPlaying)
                    {
                        PrefabUtility.RecordPrefabInstancePropertyModifications(st.Transform);
                        EditorUtility.SetDirty(st.Transform);
                    }
                    var go = st.Transform.m_GameObject;
                    if (go != null && !go.m_Destroyed && !EditorSession.IsPlaying)
                    {
                        var sceneData = SceneRegistry.Get(go.m_Scene);
                        if (sceneData != null && !sceneData.IsPreview)
                        {
                            EditorSceneManager.MarkSceneDirty(go.scene);
                        }
                        else if (sceneData != null && sceneData.IsPreview
                            && UnityEditor.SceneManagement.StageNavigationManager.instance.currentStage is UnityEditor.SceneManagement.PrefabStage ps
                            && ps.isValid && ps.scene.m_Handle == go.m_Scene.Value)
                        {
                            ps.MarkStageDirty(triggerAutoSave: true);
                        }
                    }
                }

                Undo.SetCurrentGroupName(undoName);
                Undo.CollapseUndoOperations(group);
                UpdatePivotFromSelection();
            }

            s_ActiveHandle = GizmoHandle.None;
            s_DragTool = Tool.None;
            s_DragModified = false;
            s_ActiveDragUndoName = null;
            s_DragTargets.Clear();
        }

        internal static void CancelGizmoDrag()
        {
            s_ActiveHandle = GizmoHandle.None;
            s_HoverHandle = GizmoHandle.None;
            s_DragTool = Tool.None;
            s_DragModified = false;
            s_ActiveDragUndoName = null;
            s_DragTargets.Clear();
        }

        static void PopulateDragIgnoreSubtrees()
        {
            s_DragIgnoreIds.Clear();
            for (int i = 0; i < s_DragTargets.Count; i++)
            {
                var t = s_DragTargets[i].Transform;
                if (t != null && !t.m_Destroyed)
                    AddSubtreeIds(t, s_DragIgnoreIds);
            }
        }

        static void AddSubtreeIds(Transform t, HashSet<int> set)
        {
            if (t == null || t.m_Destroyed) return;
            var go = t.m_GameObject;
            if (go != null && !go.m_Destroyed) set.Add(go.GetInstanceID());
            var children = t.m_Children;
            for (int i = 0; i < children.Count; i++)
                AddSubtreeIds(children[i], set);
        }

        // ── V Vertex Snap & Ctrl+Shift Surface Snap ──────────────────────────────────────────

        internal static void ClearVertexSnapState()
        {
            s_VertexSnapHasSource = false;
            s_VertexSnapHasTarget = false;
        }

        internal static bool TryFindClosestMeshVertex(
            Camera cam,
            GameObject go,
            Vector2 screenPos,
            ref float bestDistSq,
            ref Vector3 bestWorldVertex)
        {
            if (cam == null || cam.m_Destroyed || go == null || go.m_Destroyed || !go.ActiveInHierarchyNoThrow)
                return false;
            Mesh mesh = null;
            var mf = go.GetComponent<MeshFilter>();
            if (mf != null && !mf.m_Destroyed && mf.sharedMesh != null)
            {
                var mr = go.GetComponent<MeshRenderer>();
                if (mr == null || (mr.enabled && !mr.forceRenderingOff))
                    mesh = mf.sharedMesh;
            }
            if (mesh == null)
            {
                var smr = go.GetComponent<SkinnedMeshRenderer>();
                if (smr != null && !smr.m_Destroyed && smr.enabled && !smr.forceRenderingOff)
                    mesh = smr.sharedMesh;
            }
            if (mesh == null || mesh.m_Destroyed) return false;
            var verts = mesh.m_Vertices;
            if (verts == null || verts.Length == 0) return false;

            var l2w = go.transform.localToWorldMatrix;
            var view = cam.worldToCameraMatrix;
            var vp = cam.projectionMatrix * view;
            var rect = cam.pixelRect;
            if (rect.width <= 0f || rect.height <= 0f)
                rect = new Rect(0f, 0f, Mathf.Max(1f, Screen.width), Mathf.Max(1f, Screen.height));

            bool found = false;
            // Cap vertex scan stride on huge meshes (>32k verts) so hover stays interactive.
            int step = verts.Length > 32768 ? (verts.Length / 16384) : 1;
            for (int i = 0; i < verts.Length; i += step)
            {
                Vector3 wp = l2w.MultiplyPoint3x4(verts[i]);
                if (!TryProjectToScreen(view, vp, rect, wp, out var sp)) continue;
                float dSq = (sp - screenPos).sqrMagnitude;
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestWorldVertex = wp;
                    found = true;
                }
            }
            return found;
        }

        static bool TryFindClosestVertexInSubtree(
            Transform t,
            Camera cam,
            Vector2 screenPos,
            HashSet<int> ignoreIds,
            ref float bestDistSq,
            ref Vector3 bestWorldVertex)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed || !go.m_IsActive) return false;
            if ((go.hideFlags & HideFlags.HideAndDontSave) == HideFlags.HideAndDontSave) return false;
            bool found = false;
            if (ignoreIds == null || !ignoreIds.Contains(go.GetInstanceID()))
            {
                var vis = SceneVisibilityManager.instance;
                if (!vis.IsHidden(go))
                    found |= TryFindClosestMeshVertex(cam, go, screenPos, ref bestDistSq, ref bestWorldVertex);
            }
            var children = t.m_Children;
            for (int i = 0; i < children.Count; i++)
                found |= TryFindClosestVertexInSubtree(children[i], cam, screenPos, ignoreIds, ref bestDistSq, ref bestWorldVertex);
            return found;
        }

        internal static bool TryFindClosestSelectedVertex(Camera cam, Vector2 screenPos, out Vector3 worldVertex)
        {
            worldVertex = Vector3.zero;
            float bestDistSq = float.PositiveInfinity;
            bool found = false;
            var ids = Selection.CurrentIdsSpan;
            for (int i = 0; i < ids.Length; i++)
            {
                if (ObjectRegistry.FindById(ids[i]) is GameObject go && !go.m_Destroyed && IsObjectInActiveStage(go))
                    found |= TryFindClosestVertexInSubtree(go.m_Transform, cam, screenPos, ignoreIds: null, ref bestDistSq, ref worldVertex);
            }
            if (!found && Selection.activeGameObject is GameObject active && !active.m_Destroyed && IsObjectInActiveStage(active))
                found = TryFindClosestVertexInSubtree(active.m_Transform, cam, screenPos, ignoreIds: null, ref bestDistSq, ref worldVertex);
            return found;
        }

        internal static bool TryFindClosestTargetVertex(Camera cam, Vector2 screenPos, HashSet<int> ignoreIds, out Vector3 worldVertex)
        {
            worldVertex = Vector3.zero;
            float bestDistSq = float.PositiveInfinity;
            bool found = false;
            var stage = UnityEditor.SceneManagement.StageNavigationManager.instance.currentStage;
            if (stage is UnityEditor.SceneManagement.PreviewSceneStage pss)
            {
                if (pss.isValid && pss.scene.Data is SceneData previewScene && previewScene.IsLoaded)
                {
                    var roots = previewScene.Roots;
                    for (int i = 0; i < roots.Count; i++)
                    {
                        var r = roots[i];
                        if (r != null && !r.m_Destroyed)
                            found |= TryFindClosestVertexInSubtree(r.m_Transform, cam, screenPos, ignoreIds, ref bestDistSq, ref worldVertex);
                    }
                }
            }
            else
            {
                var scenes = SceneRegistry.Loaded;
                for (int si = 0; si < scenes.Count; si++)
                {
                    var scene = scenes[si];
                    if (scene == null || !scene.IsLoaded || SceneRegistry.IsDontDestroyOnLoad(scene)) continue;
                    var roots = scene.Roots;
                    for (int ri = 0; ri < roots.Count; ri++)
                    {
                        var r = roots[ri];
                        if (r != null && !r.m_Destroyed)
                            found |= TryFindClosestVertexInSubtree(r.m_Transform, cam, screenPos, ignoreIds, ref bestDistSq, ref worldVertex);
                    }
                }
            }
            return found;
        }

        internal static void UpdateVertexSnapHover(Camera cam, Vector2 mousePos)
        {
            s_VertexSnapHasTarget = false;
            s_VertexSnapHasSource = TryFindClosestSelectedVertex(cam, mousePos, out s_VertexSnapSourceWorld);
        }

        internal static bool BeginVertexSnapDrag(Camera cam, Vector2 mousePos)
        {
            if (cam == null || cam.m_Destroyed) return false;
            var active = Selection.activeGameObject;
            if (active == null || active.m_Destroyed || !IsObjectInActiveStage(active)) return false;
            if (!TryFindClosestSelectedVertex(cam, mousePos, out var srcVert)) return false;
            CollectDragTargets(active);
            if (s_DragTargets.Count == 0) return false;
            PopulateDragIgnoreSubtrees();
            s_ActiveHandle = GizmoHandle.Center;
            s_DragTool = Tool.Move;
            s_ActiveDragUndoName = "Vertex Snap";
            s_DragModified = false;
            s_VertexSnapHasSource = true;
            s_VertexSnapSourceWorld = srcVert;
            s_VertexSnapStartSourceWorld = srcVert;
            s_VertexSnapHasTarget = false;
            return true;
        }

        internal static void UpdateVertexSnapDrag(Camera cam, Vector2 mousePos)
        {
            if (s_DragTargets.Count == 0 || cam == null || cam.m_Destroyed) return;
            if (!TryFindClosestTargetVertex(cam, mousePos, s_DragIgnoreIds, out var targetVert))
            {
                s_VertexSnapHasTarget = false;
                return;
            }
            Vector3 delta = targetVert - s_VertexSnapStartSourceWorld;
            if (!IsFinite(delta)) return;
            s_VertexSnapHasTarget = true;
            s_VertexSnapTargetWorld = targetVert;
            s_VertexSnapSourceWorld = targetVert;
            if (delta.sqrMagnitude > 1e-10f) s_DragModified = true;
            for (int i = 0; i < s_DragTargets.Count; i++)
            {
                var st = s_DragTargets[i];
                if (st.Transform == null || st.Transform.m_Destroyed) continue;
                st.FinalPos = st.StartPos + delta;
                st.Transform.position = st.FinalPos;
                s_DragTargets[i] = st;
            }
        }

        /// <summary>Atomic helper (used by tools and tests) that snaps the nearest selected mesh vertex
        /// at <paramref name="sourceScreenPos"/> onto the nearest target mesh vertex at
        /// <paramref name="targetScreenPos"/> in a single grouped Undo step.</summary>
        internal static bool TrySnapSelectionVertexToTarget(
            Camera cam,
            Vector2 sourceScreenPos,
            Vector2 targetScreenPos,
            out Vector3 snappedDelta)
        {
            snappedDelta = Vector3.zero;
            if (!BeginVertexSnapDrag(cam, sourceScreenPos)) return false;
            Vector3 startSrc = s_VertexSnapStartSourceWorld;
            UpdateVertexSnapDrag(cam, targetScreenPos);
            bool ok = s_VertexSnapHasTarget;
            if (ok) snappedDelta = s_VertexSnapTargetWorld - startSrc;
            EndGizmoDrag();
            ClearVertexSnapState();
            return ok;
        }

        /// <summary>Atomic helper (used by tools and tests) that snaps the active selection onto the
        /// scene surface hit at <paramref name="screenPos"/> in a single grouped Undo step.</summary>
        internal static bool TrySurfaceSnapSelection(Camera cam, Vector2 screenPos, out Vector3 hitPoint)
        {
            hitPoint = Vector3.zero;
            var active = Selection.activeGameObject;
            if (cam == null || cam.m_Destroyed || active == null || active.m_Destroyed || !IsObjectInActiveStage(active))
                return false;
            CollectDragTargets(active);
            if (s_DragTargets.Count == 0) return false;
            PopulateDragIgnoreSubtrees();
            if (!TryComputeSurfaceSnapPoint(cam, screenPos, s_DragIgnoreIds, out hitPoint, out _, out _))
            {
                s_DragTargets.Clear();
                return false;
            }
            Vector3 origin = active.transform.position;
            Vector3 delta = hitPoint - origin;
            s_ActiveHandle = GizmoHandle.Center;
            s_DragTool = Tool.Move;
            s_ActiveDragUndoName = "Surface Snap";
            s_DragModified = delta.sqrMagnitude > 1e-10f;
            for (int i = 0; i < s_DragTargets.Count; i++)
            {
                var st = s_DragTargets[i];
                if (st.Transform == null || st.Transform.m_Destroyed) continue;
                st.FinalPos = st.StartPos + delta;
                st.Transform.position = st.FinalPos;
                s_DragTargets[i] = st;
            }
            EndGizmoDrag();
            return true;
        }

        // ── Procedural Cached Gizmo Meshes (built once, zero per-frame allocations) ─────────

        static void EnsureTransformGizmoMeshes()
        {
            if (s_ShaftMesh == null || s_ShaftMesh.m_Destroyed)
                s_ShaftMesh = BuildCylinderY(radius: 0.013f, y0: 0f, y1: 0.86f, segments: 12);
            if (s_ConeMesh == null || s_ConeMesh.m_Destroyed)
                s_ConeMesh = BuildConeY(radius: 0.068f, y0: 0.84f, y1: 1.05f, segments: 14);
            if (s_CubeTipMesh == null || s_CubeTipMesh.m_Destroyed)
                s_CubeTipMesh = BuildBox(new Vector3(0f, 0.90f, 0f), new Vector3(0.14f, 0.14f, 0.14f));
            if (s_CenterCubeMesh == null || s_CenterCubeMesh.m_Destroyed)
                s_CenterCubeMesh = BuildBox(Vector3.zero, Vector3.one * 0.14f);
            if (s_PlaneQuadMesh == null || s_PlaneQuadMesh.m_Destroyed)
                s_PlaneQuadMesh = BuildDoubleSidedQuadXY(PlaneHandleMin, PlaneHandleMax);
            if (s_PlaneBorderMesh == null || s_PlaneBorderMesh.m_Destroyed)
                s_PlaneBorderMesh = BuildQuadBorderXY(PlaneHandleMin, PlaneHandleMax);
            if (s_HalfRingMesh == null || s_HalfRingMesh.m_Destroyed)
                s_HalfRingMesh = BuildHalfRingXY(majorRadius: 1.0f, minorRadius: 0.0105f, majorSegs: RingSegments, minorSegs: 6);
        }

        static Mesh BuildCylinderY(float radius, float y0, float y1, int segments)
        {
            var verts = new Vector3[segments * 2];
            var norms = new Vector3[segments * 2];
            var tris = new int[segments * 6];
            for (int i = 0; i < segments; i++)
            {
                float a = i * (Mathf.PI * 2f / segments);
                float c = Mathf.Cos(a), s = Mathf.Sin(a);
                var n = new Vector3(c, 0f, s);
                verts[i * 2] = new Vector3(c * radius, y0, s * radius);
                verts[i * 2 + 1] = new Vector3(c * radius, y1, s * radius);
                norms[i * 2] = n;
                norms[i * 2 + 1] = n;

                int next = (i + 1) % segments;
                int ti = i * 6;
                tris[ti] = i * 2;
                tris[ti + 1] = i * 2 + 1;
                tris[ti + 2] = next * 2 + 1;
                tris[ti + 3] = i * 2;
                tris[ti + 4] = next * 2 + 1;
                tris[ti + 5] = next * 2;
            }
            var mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave, vertices = verts, normals = norms, triangles = tris };
            mesh.UpdateBounds();
            return mesh;
        }

        static Mesh BuildConeY(float radius, float y0, float y1, int segments)
        {
            // Side vertices + base cap.
            var verts = new List<Vector3>(segments * 3 + 2);
            var norms = new List<Vector3>(segments * 3 + 2);
            var tris = new List<int>(segments * 6);

            float slopeY = radius / Mathf.Max(1e-4f, y1 - y0);
            for (int i = 0; i < segments; i++)
            {
                float a0 = i * (Mathf.PI * 2f / segments);
                float a1 = (i + 1) * (Mathf.PI * 2f / segments);
                float am = (a0 + a1) * 0.5f;
                var n0 = new Vector3(Mathf.Cos(a0), slopeY, Mathf.Sin(a0)).normalized;
                var n1 = new Vector3(Mathf.Cos(a1), slopeY, Mathf.Sin(a1)).normalized;
                var nm = new Vector3(Mathf.Cos(am), slopeY, Mathf.Sin(am)).normalized;

                int idx = verts.Count;
                verts.Add(new Vector3(0f, y1, 0f)); norms.Add(nm);
                verts.Add(new Vector3(Mathf.Cos(a1) * radius, y0, Mathf.Sin(a1) * radius)); norms.Add(n1);
                verts.Add(new Vector3(Mathf.Cos(a0) * radius, y0, Mathf.Sin(a0) * radius)); norms.Add(n0);
                tris.Add(idx); tris.Add(idx + 1); tris.Add(idx + 2);
            }

            int baseCenter = verts.Count;
            verts.Add(new Vector3(0f, y0, 0f));
            norms.Add(Vector3.down);
            for (int i = 0; i < segments; i++)
            {
                float a = i * (Mathf.PI * 2f / segments);
                verts.Add(new Vector3(Mathf.Cos(a) * radius, y0, Mathf.Sin(a) * radius));
                norms.Add(Vector3.down);
            }
            for (int i = 0; i < segments; i++)
            {
                int next = (i + 1) % segments;
                tris.Add(baseCenter);
                tris.Add(baseCenter + 1 + i);
                tris.Add(baseCenter + 1 + next);
            }

            var mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave, vertices = verts.ToArray(), normals = norms.ToArray(), triangles = tris.ToArray() };
            mesh.UpdateBounds();
            return mesh;
        }

        static Mesh BuildBox(Vector3 center, Vector3 size)
        {
            Vector3 h = size * 0.5f;
            var verts = new Vector3[24];
            var norms = new Vector3[24];
            var tris = new int[36];
            int vi = 0, ti = 0;

            void Face(Vector3 n, Vector3 u, Vector3 v)
            {
                int b = vi;
                verts[vi] = center + n - u - v; norms[vi++] = n.normalized;
                verts[vi] = center + n + u - v; norms[vi++] = n.normalized;
                verts[vi] = center + n + u + v; norms[vi++] = n.normalized;
                verts[vi] = center + n - u + v; norms[vi++] = n.normalized;
                tris[ti++] = b; tris[ti++] = b + 2; tris[ti++] = b + 1;
                tris[ti++] = b; tris[ti++] = b + 3; tris[ti++] = b + 2;
            }

            Face(new Vector3(h.x, 0, 0), new Vector3(0, 0, h.z), new Vector3(0, h.y, 0));
            Face(new Vector3(-h.x, 0, 0), new Vector3(0, 0, -h.z), new Vector3(0, h.y, 0));
            Face(new Vector3(0, h.y, 0), new Vector3(h.x, 0, 0), new Vector3(0, 0, h.z));
            Face(new Vector3(0, -h.y, 0), new Vector3(h.x, 0, 0), new Vector3(0, 0, -h.z));
            Face(new Vector3(0, 0, h.z), new Vector3(-h.x, 0, 0), new Vector3(0, h.y, 0));
            Face(new Vector3(0, 0, -h.z), new Vector3(h.x, 0, 0), new Vector3(0, h.y, 0));

            var mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave, vertices = verts, normals = norms, triangles = tris };
            mesh.UpdateBounds();
            return mesh;
        }

        static Mesh BuildDoubleSidedQuadXY(float min, float max)
        {
            var verts = new[]
            {
                new Vector3(min, min, 0f), new Vector3(max, min, 0f), new Vector3(max, max, 0f), new Vector3(min, max, 0f),
                new Vector3(min, min, 0f), new Vector3(max, min, 0f), new Vector3(max, max, 0f), new Vector3(min, max, 0f),
            };
            var norms = new[]
            {
                Vector3.forward, Vector3.forward, Vector3.forward, Vector3.forward,
                Vector3.back, Vector3.back, Vector3.back, Vector3.back,
            };
            var tris = new[]
            {
                0, 1, 2, 0, 2, 3,
                4, 6, 5, 4, 7, 6,
            };
            var mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave, vertices = verts, normals = norms, triangles = tris };
            mesh.UpdateBounds();
            return mesh;
        }

        static Mesh BuildQuadBorderXY(float min, float max)
        {
            var p0 = new Vector3(min, min, 0f);
            var p1 = new Vector3(max, min, 0f);
            var p2 = new Vector3(max, max, 0f);
            var p3 = new Vector3(min, max, 0f);
            return BuildLineMesh(new List<Vector3> { p0, p1, p1, p2, p2, p3, p3, p0 });
        }

        static Mesh BuildHalfRingXY(float majorRadius, float minorRadius, int majorSegs, int minorSegs)
        {
            var verts = new Vector3[(majorSegs + 1) * minorSegs];
            var norms = new Vector3[(majorSegs + 1) * minorSegs];
            var tris = new int[majorSegs * minorSegs * 6];

            for (int i = 0; i <= majorSegs; i++)
            {
                float u = i * (Mathf.PI / majorSegs);
                float cu = Mathf.Cos(u), su = Mathf.Sin(u);
                for (int j = 0; j < minorSegs; j++)
                {
                    float v = j * (Mathf.PI * 2f / minorSegs);
                    float cv = Mathf.Cos(v), sv = Mathf.Sin(v);
                    int idx = i * minorSegs + j;
                    float r = majorRadius + minorRadius * cv;
                    verts[idx] = new Vector3(r * cu, r * su, minorRadius * sv);
                    norms[idx] = new Vector3(cv * cu, cv * su, sv);
                }
            }

            int ti = 0;
            for (int i = 0; i < majorSegs; i++)
            {
                int inext = i + 1;
                for (int j = 0; j < minorSegs; j++)
                {
                    int jnext = (j + 1) % minorSegs;
                    int a = i * minorSegs + j;
                    int b = inext * minorSegs + j;
                    int c = inext * minorSegs + jnext;
                    int d = i * minorSegs + jnext;
                    tris[ti++] = a; tris[ti++] = b; tris[ti++] = c;
                    tris[ti++] = a; tris[ti++] = c; tris[ti++] = d;
                }
            }

            var mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave, vertices = verts, normals = norms, triangles = tris };
            mesh.UpdateBounds();
            return mesh;
        }

        // ── Edit Collider Interactive Face Handles (Box / Sphere / Capsule) ──────────────────

        static readonly GizmoHandle[] s_ColliderFaceHandles =
        {
            GizmoHandle.ColliderFacePosX, GizmoHandle.ColliderFaceNegX,
            GizmoHandle.ColliderFacePosY, GizmoHandle.ColliderFaceNegY,
            GizmoHandle.ColliderFacePosZ, GizmoHandle.ColliderFaceNegZ,
        };
        static readonly Vector3[] s_ColliderLocalNormals =
        {
            Vector3.right, Vector3.left,
            Vector3.up, Vector3.down,
            Vector3.forward, Vector3.back,
        };
        static readonly Vector3[] s_ColliderHandleWorldPositions = new Vector3[6];

        static bool TryComputeColliderFaceHandles(Collider col, out Vector3 worldCenter)
        {
            worldCenter = Vector3.zero;
            if (col == null || col.m_Destroyed) return false;
            var t = col.transform;
            if (t == null || t.m_Destroyed) return false;

            if (col is BoxCollider box)
            {
                Vector3 c = box.center;
                Vector3 h = box.size * 0.5f;
                worldCenter = t.TransformPoint(c);
                s_ColliderHandleWorldPositions[0] = t.TransformPoint(c + new Vector3(h.x, 0f, 0f));
                s_ColliderHandleWorldPositions[1] = t.TransformPoint(c + new Vector3(-h.x, 0f, 0f));
                s_ColliderHandleWorldPositions[2] = t.TransformPoint(c + new Vector3(0f, h.y, 0f));
                s_ColliderHandleWorldPositions[3] = t.TransformPoint(c + new Vector3(0f, -h.y, 0f));
                s_ColliderHandleWorldPositions[4] = t.TransformPoint(c + new Vector3(0f, 0f, h.z));
                s_ColliderHandleWorldPositions[5] = t.TransformPoint(c + new Vector3(0f, 0f, -h.z));
                return true;
            }
            if (col is SphereCollider sph)
            {
                worldCenter = t.TransformPoint(sph.center);
                Vector3 ls = t.lossyScale;
                float maxS = Mathf.Max(Mathf.Abs(ls.x), Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z)));
                float r = Mathf.Max(1e-4f, sph.radius * maxS);
                Quaternion rot = t.rotation;
                for (int i = 0; i < 6; i++)
                    s_ColliderHandleWorldPositions[i] = worldCenter + (rot * s_ColliderLocalNormals[i]) * r;
                return true;
            }
            if (col is CapsuleCollider cap)
            {
                worldCenter = t.TransformPoint(cap.center);
                Vector3 ls = t.lossyScale;
                int dir = Mathf.Clamp(cap.direction, 0, 2);
                float hScale = dir == 0 ? Mathf.Abs(ls.x) : dir == 1 ? Mathf.Abs(ls.y) : Mathf.Abs(ls.z);
                float rScale = dir == 0 ? Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z))
                    : dir == 1 ? Mathf.Max(Mathf.Abs(ls.x), Mathf.Abs(ls.z))
                    : Mathf.Max(Mathf.Abs(ls.x), Mathf.Abs(ls.y));
                float r = Mathf.Max(1e-4f, cap.radius * rScale);
                float halfH = Mathf.Max(r, cap.height * 0.5f * hScale);
                Quaternion rot = t.rotation;
                float hx = dir == 0 ? halfH : r;
                float hy = dir == 1 ? halfH : r;
                float hz = dir == 2 ? halfH : r;
                s_ColliderHandleWorldPositions[0] = worldCenter + (rot * Vector3.right) * hx;
                s_ColliderHandleWorldPositions[1] = worldCenter + (rot * Vector3.left) * hx;
                s_ColliderHandleWorldPositions[2] = worldCenter + (rot * Vector3.up) * hy;
                s_ColliderHandleWorldPositions[3] = worldCenter + (rot * Vector3.down) * hy;
                s_ColliderHandleWorldPositions[4] = worldCenter + (rot * Vector3.forward) * hz;
                s_ColliderHandleWorldPositions[5] = worldCenter + (rot * Vector3.back) * hz;
                return true;
            }
            return false;
        }

        static void DrawColliderEditHandles(Camera camera, Collider col)
        {
            if (!TryComputeColliderFaceHandles(col, out _)) return;
            EnsureTransformGizmoMeshes();
            var t = col.transform;
            var brightGreen = new Color(0.45f, 0.96f, 0.45f, 1.0f);

            // Always draw wireframe for the edited collider even when global ShowColliders is off.
            if (col is BoxCollider box)
            {
                var m = t.localToWorldMatrix * Matrix4x4.TRS(box.center, Quaternion.identity, box.size);
                Gizmos.DrawEditorWireMesh(Gizmos.EdgeCube, m, brightGreen);
            }
            else if (col is SphereCollider sph)
            {
                Vector3 center = t.TransformPoint(sph.center);
                Vector3 ls = t.lossyScale;
                float maxS = Mathf.Max(Mathf.Abs(ls.x), Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z)));
                DrawWireSphere(center, t.rotation, Mathf.Max(1e-4f, sph.radius * maxS), brightGreen);
            }
            else if (col is CapsuleCollider cap)
            {
                DrawWireCapsule(t, cap, brightGreen);
            }

            GizmoHandle highlighted = s_ActiveHandle != GizmoHandle.None ? s_ActiveHandle : s_HoverHandle;
            Quaternion camRot = camera.transform.rotation;
            for (int i = 0; i < 6; i++)
            {
                Vector3 pos = s_ColliderHandleWorldPositions[i];
                float size = ComputeGizmoWorldSize(camera, pos) * 0.42f;
                if (size <= 0f) continue;
                var h = s_ColliderFaceHandles[i];
                Color c = highlighted == h ? s_GizmoYellow : brightGreen;
                Gizmos.DrawEditorSolidMesh(s_CenterCubeMesh, Matrix4x4.TRS(pos, camRot, new Vector3(size, size, size)), c, lit: false);
            }
        }

        static GizmoHandle HitTestColliderHandles(Camera cam, Collider col, Vector2 mousePos)
        {
            if (!TryComputeColliderFaceHandles(col, out _)) return GizmoHandle.None;
            var view = cam.worldToCameraMatrix;
            var vp = cam.projectionMatrix * view;
            var rect = cam.pixelRect;

            float bestDist = GizmoPickThresholdPx;
            GizmoHandle best = GizmoHandle.None;
            for (int i = 0; i < 6; i++)
            {
                if (!TryProjectToScreen(view, vp, rect, s_ColliderHandleWorldPositions[i], out var sp))
                    continue;
                float d = (mousePos - sp).magnitude;
                if (d < bestDist)
                {
                    bestDist = d;
                    best = s_ColliderFaceHandles[i];
                }
            }
            return best;
        }

        static int ColliderHandleIndex(GizmoHandle handle) => handle switch
        {
            GizmoHandle.ColliderFacePosX => 0,
            GizmoHandle.ColliderFaceNegX => 1,
            GizmoHandle.ColliderFacePosY => 2,
            GizmoHandle.ColliderFaceNegY => 3,
            GizmoHandle.ColliderFacePosZ => 4,
            GizmoHandle.ColliderFaceNegZ => 5,
            _ => -1,
        };

        static bool BeginColliderHandleDrag(Camera cam, Vector2 mousePos, GizmoHandle handle)
        {
            var col = EditingCollider;
            int idx = ColliderHandleIndex(handle);
            if (col == null || idx < 0 || !TryComputeColliderFaceHandles(col, out _)) return false;

            Vector3 handleWorld = s_ColliderHandleWorldPositions[idx];
            Vector3 ls = col.transform.lossyScale;
            Vector3 localNormal = s_ColliderLocalNormals[idx];
            Vector3 signedNormal = new Vector3(
                ls.x < 0f ? -localNormal.x : localNormal.x,
                ls.y < 0f ? -localNormal.y : localNormal.y,
                ls.z < 0f ? -localNormal.z : localNormal.z);
            Vector3 axisWorld = (col.transform.rotation * signedNormal).normalized;
            var ray = cam.ScreenPointToRay(new Vector3(mousePos.x, mousePos.y, 0f));
            if (!ComputeAxisRayParam(ray, handleWorld, axisWorld, out s_DragStartParam))
                return false;

            s_ActiveHandle = handle;
            s_DragOrigin = handleWorld;
            s_DragAxis = axisWorld;
            s_DragModified = false;

            if (col is BoxCollider box)
            {
                s_ColStartCenter = s_ColFinalCenter = box.center;
                s_ColStartSize = s_ColFinalSize = box.size;
            }
            else if (col is SphereCollider sph)
            {
                s_ColStartCenter = s_ColFinalCenter = sph.center;
                s_ColStartRadius = s_ColFinalRadius = sph.radius;
            }
            else if (col is CapsuleCollider cap)
            {
                s_ColStartCenter = s_ColFinalCenter = cap.center;
                s_ColStartRadius = s_ColFinalRadius = cap.radius;
                s_ColStartHeight = s_ColFinalHeight = cap.height;
            }
            return true;
        }

        static void UpdateColliderHandleDrag(Camera cam, Vector2 mousePos)
        {
            var col = EditingCollider;
            int idx = ColliderHandleIndex(s_ActiveHandle);
            if (col == null || idx < 0) { CancelGizmoDrag(); return; }

            var ray = cam.ScreenPointToRay(new Vector3(mousePos.x, mousePos.y, 0f));
            if (!ComputeAxisRayParam(ray, s_DragOrigin, s_DragAxis, out float curParam)) return;
            float worldDelta = curParam - s_DragStartParam;
            if (!float.IsFinite(worldDelta)) return;

            bool altSym = Input.KeyHeld(KeyCode.LeftAlt) || Input.KeyHeld(KeyCode.RightAlt);
            int axisIdx = idx / 2; // 0=X, 1=Y, 2=Z
            float sign = (idx % 2 == 0) ? 1f : -1f;
            Vector3 ls = col.transform.lossyScale;

            if (col is BoxCollider box)
            {
                float axisScale = Mathf.Max(1e-4f, axisIdx == 0 ? Mathf.Abs(ls.x) : axisIdx == 1 ? Mathf.Abs(ls.y) : Mathf.Abs(ls.z));
                float localDelta = worldDelta / axisScale;
                Vector3 size = s_ColStartSize;
                Vector3 center = s_ColStartCenter;
                float curDim = axisIdx == 0 ? size.x : axisIdx == 1 ? size.y : size.z;
                if (!float.IsFinite(curDim)) curDim = 0.001f;
                float newDim = Mathf.Max(0.001f, curDim + (altSym ? localDelta * 2f : localDelta));
                if (!float.IsFinite(newDim)) return;
                float applied = newDim - curDim;
                float centerShift = altSym ? 0f : sign * applied * 0.5f;
                if (!float.IsFinite(centerShift)) return;
                if (axisIdx == 0) { size.x = newDim; center.x += centerShift; }
                else if (axisIdx == 1) { size.y = newDim; center.y += centerShift; }
                else { size.z = newDim; center.z += centerShift; }
                s_ColFinalSize = size;
                s_ColFinalCenter = center;
                box.size = size;
                box.center = center;
                if (Mathf.Abs(applied) > 1e-5f) s_DragModified = true;
            }
            else if (col is SphereCollider sph)
            {
                float maxS = Mathf.Max(1e-4f, Mathf.Max(Mathf.Abs(ls.x), Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z))));
                float baseR = float.IsFinite(s_ColStartRadius) ? s_ColStartRadius : 0.001f;
                float newR = Mathf.Max(0.001f, baseR + worldDelta / maxS);
                if (!float.IsFinite(newR)) return;
                s_ColFinalRadius = newR;
                sph.radius = newR;
                if (Mathf.Abs(newR - baseR) > 1e-5f) s_DragModified = true;
            }
            else if (col is CapsuleCollider cap)
            {
                int dir = Mathf.Clamp(cap.direction, 0, 2);
                if (axisIdx == dir)
                {
                    float hScale = Mathf.Max(1e-4f, dir == 0 ? Mathf.Abs(ls.x) : dir == 1 ? Mathf.Abs(ls.y) : Mathf.Abs(ls.z));
                    float localDelta = worldDelta / hScale;
                    float baseR = float.IsFinite(cap.radius) ? cap.radius : 0.001f;
                    float baseH = float.IsFinite(s_ColStartHeight) ? s_ColStartHeight : baseR * 2f;
                    float newH = Mathf.Max(baseR * 2f, baseH + (altSym ? localDelta * 2f : localDelta));
                    if (!float.IsFinite(newH)) return;
                    float applied = newH - baseH;
                    Vector3 center = s_ColStartCenter;
                    if (!altSym)
                    {
                        if (dir == 0) center.x += sign * applied * 0.5f;
                        else if (dir == 1) center.y += sign * applied * 0.5f;
                        else center.z += sign * applied * 0.5f;
                    }
                    s_ColFinalHeight = newH;
                    s_ColFinalCenter = center;
                    cap.height = newH;
                    cap.center = center;
                    if (Mathf.Abs(applied) > 1e-5f) s_DragModified = true;
                }
                else
                {
                    float rScale = Mathf.Max(1e-4f, dir == 0 ? Mathf.Max(Mathf.Abs(ls.y), Mathf.Abs(ls.z))
                        : dir == 1 ? Mathf.Max(Mathf.Abs(ls.x), Mathf.Abs(ls.z))
                        : Mathf.Max(Mathf.Abs(ls.x), Mathf.Abs(ls.y)));
                    float baseR = float.IsFinite(s_ColStartRadius) ? s_ColStartRadius : 0.001f;
                    float newR = Mathf.Max(0.001f, baseR + worldDelta / rScale);
                    if (!float.IsFinite(newR)) return;
                    s_ColFinalRadius = newR;
                    cap.radius = newR;
                    if (Mathf.Abs(newR - baseR) > 1e-5f) s_DragModified = true;
                }
            }
        }

        static void EndColliderHandleDrag()
        {
            var col = EditingCollider;
            if (col != null && s_DragModified)
            {
                // Restore start state before Undo.RecordObject so a single Undo reverts cleanly.
                if (col is BoxCollider box) { box.center = s_ColStartCenter; box.size = s_ColStartSize; }
                else if (col is SphereCollider sph) { sph.center = s_ColStartCenter; sph.radius = s_ColStartRadius; }
                else if (col is CapsuleCollider cap) { cap.center = s_ColStartCenter; cap.radius = s_ColStartRadius; cap.height = s_ColStartHeight; }

                Undo.IncrementCurrentGroup();
                int group = Undo.GetCurrentGroup();
                Undo.RecordObject(col, "Edit Collider");

                if (col is BoxCollider box2) { box2.center = s_ColFinalCenter; box2.size = s_ColFinalSize; }
                else if (col is SphereCollider sph2) { sph2.center = s_ColFinalCenter; sph2.radius = s_ColFinalRadius; }
                else if (col is CapsuleCollider cap2) { cap2.center = s_ColFinalCenter; cap2.radius = s_ColFinalRadius; cap2.height = s_ColFinalHeight; }

                if (!EditorSession.IsPlaying)
                {
                    PrefabUtility.RecordPrefabInstancePropertyModifications(col);
                    EditorUtility.SetDirty(col);
                    var go = col.m_GameObject;
                    if (go != null && !go.m_Destroyed)
                    {
                        var sceneData = SceneRegistry.Get(go.m_Scene);
                        if (sceneData != null && !sceneData.IsPreview)
                            EditorSceneManager.MarkSceneDirty(go.scene);
                        else if (sceneData != null && sceneData.IsPreview
                            && UnityEditor.SceneManagement.StageNavigationManager.instance.currentStage is UnityEditor.SceneManagement.PrefabStage ps
                            && ps.isValid && ps.scene.m_Handle == go.m_Scene.Value)
                            ps.MarkStageDirty(triggerAutoSave: true);
                    }
                }
                Undo.SetCurrentGroupName("Edit Collider");
                Undo.CollapseUndoOperations(group);
            }
            s_ActiveHandle = GizmoHandle.None;
            s_DragModified = false;
        }
    }
}
