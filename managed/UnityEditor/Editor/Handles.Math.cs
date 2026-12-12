using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityEditor
{
    /// <summary>
    /// Handles colours, line thickness, inverse matrix, camera/GUI helpers, Bezier and disc
    /// geometry, and the cap functions' picking/repaint dispatch, matching the Unity 6000.0.71f1
    /// Editor (tests/projects/handlesmath, tests/projects/handlesvisual). On unmeasured releases or
    /// without a native renderer, a cap's Repaint pass reports itself ignored.
    /// </summary>
    public sealed partial class Handles
    {
        // Normalization epsilons for 3D vectors in disc and Bezier segment geometry,
        // measured by tests/projects/handlesmath (discPoints, bezierDistance):
        // SetDiscSectionPoints uses 1e-5f for `from` and 1e-6f for `normal`;
        // DistancePointBezier's segment helper uses 1e-5f (distinct from ProjectSegment's 1e-6f).
        internal const float kVectorEpsilon = 1e-5f;
        const float kNormalEpsilon = 1e-6f;
        const int kBezierDistanceSamples = 40;

        static bool MathMeasured(string member)
        {
            if (Compat.EditorHandlesMathMeasured) return true;
            Stubs.NotImplemented(member);
            return false;
        }

        internal static PrefColor s_XAxisColor = new PrefColor("Scene/X Axis", 219f / 255, 62f / 255, 29f / 255, .93f);
        internal static PrefColor s_YAxisColor = new PrefColor("Scene/Y Axis", 154f / 255, 243f / 255, 72f / 255, .93f);
        internal static PrefColor s_ZAxisColor = new PrefColor("Scene/Z Axis", 58f / 255, 122f / 255, 248f / 255, .93f);
        internal static PrefColor s_CenterColor = new PrefColor("Scene/Center Axis", .8f, .8f, .8f, .93f);
        internal static PrefColor s_SelectedColor = new PrefColor("Scene/Selected Axis", 246f / 255, 242f / 255, 50f / 255, .89f);
        internal static PrefColor s_PreselectionColor = new PrefColor("Scene/Preselection Highlight", 201f / 255, 200f / 255, 144f / 255, 0.89f);
        internal static PrefColor s_SecondaryColor = new PrefColor("Scene/Guide Line", .5f, .5f, .5f, .2f);
        internal static PrefColor s_UIColliderHandleColor = new PrefColor("Scene/UI Collider Handle", 145f / 255, 244f / 255, 139f / 255, 210f / 255);
        static readonly PrefColor s_ElementColor = new PrefColor("Scene/Element Default", 0f, 224f / 255f, 1f, 1f);
        static readonly PrefColor s_ElementPreselectionColor = new PrefColor("Scene/Element Preselection", 1f, 207f / 255f, 112f / 255f, 1f);
        static readonly PrefColor s_ElementSelectionColor = new PrefColor("Scene/Element Selection", 1f, 182f / 255f, 40f / 255f, 1f);

        static Color PrefColorOf(string member, PrefColor color) => MathMeasured("UnityEditor.Handles." + member) ? (Color)color : default;

        public static Color xAxisColor { [Unbound.ImplementedIn(Compat.EditorHandlesFamily)] get => PrefColorOf(nameof(xAxisColor), s_XAxisColor); }
        public static Color yAxisColor { [Unbound.ImplementedIn(Compat.EditorHandlesFamily)] get => PrefColorOf(nameof(yAxisColor), s_YAxisColor); }
        public static Color zAxisColor { [Unbound.ImplementedIn(Compat.EditorHandlesFamily)] get => PrefColorOf(nameof(zAxisColor), s_ZAxisColor); }
        public static Color centerColor { [Unbound.ImplementedIn(Compat.EditorHandlesFamily)] get => PrefColorOf(nameof(centerColor), s_CenterColor); }
        public static Color selectedColor { [Unbound.ImplementedIn(Compat.EditorHandlesFamily)] get => PrefColorOf(nameof(selectedColor), s_SelectedColor); }
        public static Color preselectionColor { [Unbound.ImplementedIn(Compat.EditorHandlesFamily)] get => PrefColorOf(nameof(preselectionColor), s_PreselectionColor); }
        public static Color secondaryColor { [Unbound.ImplementedIn(Compat.EditorHandlesFamily)] get => PrefColorOf(nameof(secondaryColor), s_SecondaryColor); }
        public static Color elementColor { [Unbound.ImplementedIn(Compat.EditorHandlesFamily)] get => PrefColorOf(nameof(elementColor), s_ElementColor); }
        public static Color elementPreselectionColor { [Unbound.ImplementedIn(Compat.EditorHandlesFamily)] get => PrefColorOf(nameof(elementPreselectionColor), s_ElementPreselectionColor); }
        public static Color elementSelectionColor { [Unbound.ImplementedIn(Compat.EditorHandlesFamily)] get => PrefColorOf(nameof(elementSelectionColor), s_ElementSelectionColor); }
        public static Color UIColliderHandleColor { [Unbound.ImplementedIn(Compat.EditorHandlesFamily)] get => PrefColorOf(nameof(UIColliderHandleColor), s_UIColliderHandleColor); }

        /// <summary>The main game view's size, delegating to
        /// <see cref="PlayModeView.GetMainPlayModeViewTargetSize"/> (measured:
        /// tests/projects/editorguirest <c>gameViewSize.*</c>).</summary>
        [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
        public static Vector2 GetMainGameViewSize()
        {
            if (!Compat.EditorGuiRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Handles.GetMainGameViewSize");
                return default;
            }
            return PlayModeView.GetMainPlayModeViewTargetSize();
        }

        /// <summary>Snaps <paramref name="value"/> to multiples of <paramref name="snap"/> when
        /// <see cref="EditorSnapSettings.incrementalSnapActive"/> is true (measured:
        /// tests/projects/editorguirest <c>snapValue.*</c>).</summary>
        [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
        public static float SnapValue(float value, float snap)
        {
            if (!Compat.EditorGuiRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Handles.SnapValue");
                return default;
            }
            return EditorSnapSettings.incrementalSnapActive ? Snapping.Snap(value, snap) : value;
        }

        [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
        public static Vector2 SnapValue(Vector2 value, Vector2 snap)
        {
            if (!Compat.EditorGuiRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Handles.SnapValue");
                return default;
            }
            return EditorSnapSettings.incrementalSnapActive ? Snapping.Snap(value, snap) : value;
        }

        [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
        public static Vector3 SnapValue(Vector3 value, Vector3 snap)
        {
            if (!Compat.EditorGuiRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Handles.SnapValue");
                return default;
            }
            return EditorSnapSettings.incrementalSnapActive ? Snapping.Snap(value, snap) : value;
        }

        static bool s_LineThicknessLoaded;
        static float s_LineThicknessValue;

        /// <summary>The Scene view's handle line thickness preference ("SceneView.handleLineThickness",
        /// 2 by default, cached on first read like Unity's SavedFloat).</summary>
        public static float lineThickness
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
            get
            {
                if (!MathMeasured("UnityEditor.Handles.lineThickness")) return default;
                if (!s_LineThicknessLoaded)
                {
                    s_LineThicknessValue = EditorPrefs.GetFloat("SceneView.handleLineThickness", 2.0f);
                    s_LineThicknessLoaded = true;
                }
                return s_LineThicknessValue;
            }
        }

        public static Matrix4x4 inverseMatrix
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
            get
            {
                if (!MathMeasured("UnityEditor.Handles.inverseMatrix")) return default;
                MainThreadCheck.Check("get_inverseMatrix");
                if (s_InverseMatrixDirty)
                {
                    s_InverseMatrix = InvertAffine3D(s_Matrix);
                    s_InverseMatrixDirty = false;
                }
                return s_InverseMatrix;
            }
        }

        // Affine 3D inverse with SVD pseudoinverse fallback for singular upper-3x3 matrices,
        // matching Unity 6000.0.71f1 Handles.inverseMatrix (tests/projects/handlesmath matrix/*).
        const float kMatrixScaleEpsilon = 1e-30f;
        const float kMatrixDetEpsilon = 1e-6f;
        const float kSvdSingularEpsilon = 1e-6f;

        static Matrix4x4 InvertAffine3D(Matrix4x4 m)
        {
            Vector3 c0 = new Vector3(m.m00, m.m10, m.m20);
            Vector3 c1 = new Vector3(m.m01, m.m11, m.m21);
            Vector3 c2 = new Vector3(m.m02, m.m12, m.m22);
            Vector3 t = new Vector3(m.m03, m.m13, m.m23);

            float avgSqr = (c0.sqrMagnitude + c1.sqrMagnitude + c2.sqrMagnitude) * (1f / 3f);
            Vector3 ic0, ic1, ic2;
            if (avgSqr < kMatrixScaleEpsilon)
            {
                ic0 = ic1 = ic2 = Vector3.zero;
            }
            else
            {
                float invScale = 1f / Mathf.Sqrt(avgSqr);
                Vector3 n0 = c0 * invScale;
                Vector3 n1 = c1 * invScale;
                Vector3 n2 = c2 * invScale;
                Vector3 cross12 = Vector3.Cross(n1, n2);
                float det = Vector3.Dot(n0, cross12);
                if (Mathf.Abs(det) > kMatrixDetEpsilon)
                {
                    float invDet = 1f / det;
                    Vector3 cross20 = Vector3.Cross(n2, n0);
                    Vector3 cross01 = Vector3.Cross(n0, n1);
                    ic0 = new Vector3(cross12.x, cross20.x, cross01.x) * invDet;
                    ic1 = new Vector3(cross12.y, cross20.y, cross01.y) * invDet;
                    ic2 = new Vector3(cross12.z, cross20.z, cross01.z) * invDet;
                }
                else
                {
                    PseudoInvert3x3(n0, n1, n2, out ic0, out ic1, out ic2);
                }
                ic0 *= invScale;
                ic1 *= invScale;
                ic2 *= invScale;
            }

            Vector3 invT = -(ic0 * t.x + ic1 * t.y + ic2 * t.z);
            return new Matrix4x4(
                new Vector4(ic0.x, ic0.y, ic0.z, 0f),
                new Vector4(ic1.x, ic1.y, ic1.z, 0f),
                new Vector4(ic2.x, ic2.y, ic2.z, 0f),
                new Vector4(invT.x, invT.y, invT.z, 1f));
        }

        // Moore-Penrose pseudoinverse of a 3x3 matrix via Jacobi eigendecomposition of A^T A.
        static void PseudoInvert3x3(Vector3 c0, Vector3 c1, Vector3 c2, out Vector3 ic0, out Vector3 ic1, out Vector3 ic2)
        {
            // Symmetric Gram matrix G = A^T A.
            double g00 = Vector3.Dot(c0, c0), g01 = Vector3.Dot(c0, c1), g02 = Vector3.Dot(c0, c2);
            double g11 = Vector3.Dot(c1, c1), g12 = Vector3.Dot(c1, c2), g22 = Vector3.Dot(c2, c2);

            // V starts as identity and accumulates Jacobi rotations so V^T G V = diag(e0, e1, e2).
            double v00 = 1, v01 = 0, v02 = 0;
            double v10 = 0, v11 = 1, v12 = 0;
            double v20 = 0, v21 = 0, v22 = 1;

            for (int sweep = 0; sweep < 10; sweep++)
            {
                JacobiRotate(ref g00, ref g11, ref g01, ref g02, ref g12,
                    ref v00, ref v10, ref v20, ref v01, ref v11, ref v21);
                JacobiRotate(ref g00, ref g22, ref g02, ref g01, ref g12,
                    ref v00, ref v10, ref v20, ref v02, ref v12, ref v22);
                JacobiRotate(ref g11, ref g22, ref g12, ref g01, ref g02,
                    ref v01, ref v11, ref v21, ref v02, ref v12, ref v22);
            }

            // A^+ = sum_{k: e_k > eps^2} (1 / e_k) * v_k * (A v_k)^T.
            double eps2 = (double)kSvdSingularEpsilon * kSvdSingularEpsilon;
            Span<double> r = stackalloc double[9];
            AccumulatePseudoInverseTerm(c0, c1, c2, v00, v10, v20, g00, eps2, r);
            AccumulatePseudoInverseTerm(c0, c1, c2, v01, v11, v21, g11, eps2, r);
            AccumulatePseudoInverseTerm(c0, c1, c2, v02, v12, v22, g22, eps2, r);
            ic0 = new Vector3((float)r[0], (float)r[3], (float)r[6]);
            ic1 = new Vector3((float)r[1], (float)r[4], (float)r[7]);
            ic2 = new Vector3((float)r[2], (float)r[5], (float)r[8]);
        }

        static void JacobiRotate(
            ref double app, ref double aqq, ref double apq, ref double apr, ref double aqr,
            ref double v0p, ref double v1p, ref double v2p,
            ref double v0q, ref double v1q, ref double v2q)
        {
            if (Math.Abs(apq) <= 1e-15) return;
            double tau = (aqq - app) / (2.0 * apq);
            double t = tau >= 0.0 ? 1.0 / (tau + Math.Sqrt(1.0 + tau * tau)) : -1.0 / (-tau + Math.Sqrt(1.0 + tau * tau));
            double c = 1.0 / Math.Sqrt(1.0 + t * t);
            double s = t * c;

            double nApp = app - t * apq;
            double nAqq = aqq + t * apq;
            double nApr = c * apr - s * aqr;
            double nAqr = s * apr + c * aqr;
            app = nApp; aqq = nAqq; apq = 0.0; apr = nApr; aqr = nAqr;

            double n0p = c * v0p - s * v0q, n0q = s * v0p + c * v0q;
            double n1p = c * v1p - s * v1q, n1q = s * v1p + c * v1q;
            double n2p = c * v2p - s * v2q, n2q = s * v2p + c * v2q;
            v0p = n0p; v0q = n0q; v1p = n1p; v1q = n1q; v2p = n2p; v2q = n2q;
        }

        static void AccumulatePseudoInverseTerm(
            Vector3 c0, Vector3 c1, Vector3 c2,
            double vx, double vy, double vz, double eigenval, double eps2, Span<double> r)
        {
            if (eigenval <= eps2) return;
            double invE = 1.0 / eigenval;
            double ux = c0.x * vx + c1.x * vy + c2.x * vz;
            double uy = c0.y * vx + c1.y * vy + c2.y * vz;
            double uz = c0.z * vx + c1.z * vy + c2.z * vz;
            r[0] += invE * vx * ux; r[1] += invE * vx * uy; r[2] += invE * vx * uz;
            r[3] += invE * vy * ux; r[4] += invE * vy * uy; r[5] += invE * vy * uz;
            r[6] += invE * vz * ux; r[7] += invE * vz * uy; r[8] += invE * vz * uz;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static void Internal_SetCurrentCamera(Camera cam)
        {
            if (!MathMeasured("UnityEditor.Handles.Internal_SetCurrentCamera")) return;
            MainThreadCheck.Check("Internal_SetCurrentCamera");
            Camera.Internal_SetCurrent(cam);
        }

        static void Internal_SetupCamera(Camera cam)
        {
            if (cam == null) throw new ArgumentNullException(nameof(cam));
            MainThreadCheck.Check("Internal_SetupCamera");
            Camera.Internal_SetCurrent(cam);
            if (Compat.EditorHandlesVisualMeasured && Native.IsReady)
            {
                GL.Viewport(cam.pixelRect);
                GL.LoadProjectionMatrix(cam.projectionMatrix);
                GL.modelview = cam.worldToCameraMatrix;
            }
        }

        /// <summary>Sets Camera.current for the handles that follow. On Repaint a null camera throws
        /// ArgumentNullException; on measured 6000.0 with a native renderer, configures GL viewport
        /// and camera matrices for handle rendering.</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static void SetCamera(Camera camera)
        {
            if (!MathMeasured("UnityEditor.Handles.SetCamera")) return;
            if (Event.current == null)
                return;
            if (Event.current.type == EventType.Repaint)
                Internal_SetupCamera(camera);
            else
                Internal_SetCurrentCamera(camera);
        }

        /// <summary>Sets a camera's pixel rect from a GUI rect when it has no target texture, then
        /// sets Camera.current as <see cref="SetCamera(Camera)"/>.</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static void SetCamera(Rect position, Camera camera)
        {
            if (!MathMeasured("UnityEditor.Handles.SetCamera")) return;
            if (camera.targetTexture == null)
            {
                Rect screenRect = GUIClip.Unclip(position);
                screenRect = EditorGUIUtility.PointsToPixels(screenRect);
                camera.pixelRect = new Rect(screenRect.xMin, Screen.height - screenRect.yMax, screenRect.width, screenRect.height);
            }
            Event evt = Event.current;
            if (evt.type == EventType.Repaint)
                Internal_SetupCamera(camera);
            else
                Internal_SetCurrentCamera(camera);
        }

        /// <summary>Begins 2D GUI among handles: validates Event.current when Camera.current is set.
        /// 2D GUI GL clip reapply is not yet measured and reports ignored on Repaint.</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static void BeginGUI()
        {
            if (!MathMeasured("UnityEditor.Handles.BeginGUI")) return;
            if (Camera.current && Event.current.type == EventType.Repaint && Compat.EditorHandlesVisualMeasured && Native.IsReady)
                Stubs.Ignored("Handles.BeginGUI", "2D GUI GL clip reapply is not measured yet");
        }

        [Obsolete("Please use BeginGUI() with GUILayout.BeginArea(position) / GUILayout.EndArea()")]
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static void BeginGUI(Rect position)
        {
            if (!MathMeasured("UnityEditor.Handles.BeginGUI")) return;
            GUILayout.BeginArea(position);
        }

        /// <summary>Ends 2D GUI among handles: validates Camera.current and Event.current on Repaint.</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static void EndGUI()
        {
            if (!MathMeasured("UnityEditor.Handles.EndGUI")) return;
            Camera cam = Camera.current;
            if (cam && Event.current.type == EventType.Repaint)
                Internal_SetupCamera(cam);
        }

        static bool Picking(EventType eventType) => eventType == EventType.Layout || eventType == EventType.MouseMove;

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static void CubeHandleCap(int controlID, Vector3 position, Quaternion rotation, float size, EventType eventType)
        {
            if (!Compat.EditorHandlesMathMeasured)
            {
                Stubs.Ignored("Handles.CubeHandleCap", "is not drawn (no scene view)");
                return;
            }
            if (Picking(eventType)) HandleUtility.AddControl(controlID, HandleUtility.DistanceToCube(position, rotation, size));
            else if (eventType == EventType.Repaint) DrawMeshCap(nameof(CubeHandleCap), 0, position, rotation, size);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static void SphereHandleCap(int controlID, Vector3 position, Quaternion rotation, float size, EventType eventType)
        {
            if (!MathMeasured("UnityEditor.Handles.SphereHandleCap")) return;
            if (Picking(eventType)) HandleUtility.AddControl(controlID, HandleUtility.DistanceToCircle(position, size));
            else if (eventType == EventType.Repaint) DrawMeshCap(nameof(SphereHandleCap), 1, position, rotation, size);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static void ConeHandleCap(int controlID, Vector3 position, Quaternion rotation, float size, EventType eventType)
        {
            if (!MathMeasured("UnityEditor.Handles.ConeHandleCap")) return;
            if (Picking(eventType)) HandleUtility.AddControl(controlID, HandleUtility.DistanceToCone(position, rotation, size));
            else if (eventType == EventType.Repaint) DrawMeshCap(nameof(ConeHandleCap), 2, position, rotation, size);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static void CylinderHandleCap(int controlID, Vector3 position, Quaternion rotation, float size, EventType eventType)
        {
            if (!MathMeasured("UnityEditor.Handles.CylinderHandleCap")) return;
            if (Picking(eventType)) HandleUtility.AddControl(controlID, HandleUtility.DistanceToCircle(position, size));
            else if (eventType == EventType.Repaint) DrawMeshCap(nameof(CylinderHandleCap), 3, position, rotation, size);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static void RectangleHandleCap(int controlID, Vector3 position, Quaternion rotation, float size, EventType eventType) =>
            RectangleHandleCap(controlID, position, rotation, new Vector2(size, size), eventType);

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static void RectangleHandleCap(int controlID, Vector3 position, Quaternion rotation, Vector2 size, EventType eventType)
        {
            if (!MathMeasured("UnityEditor.Handles.RectangleHandleCap")) return;
            if (Picking(eventType)) HandleUtility.AddControl(controlID, HandleUtility.DistanceToRectangleInternal(position, rotation, size));
            else if (eventType == EventType.Repaint) DrawRectangleCap(position, rotation, size);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static void DotHandleCap(int controlID, Vector3 position, Quaternion rotation, float size, EventType eventType)
        {
            if (!MathMeasured("UnityEditor.Handles.DotHandleCap")) return;
            if (Picking(eventType)) HandleUtility.AddControl(controlID, HandleUtility.DistanceToRectangle(position, rotation, size));
            else if (eventType == EventType.Repaint) DrawDotCap(position, rotation, size);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static void CircleHandleCap(int controlID, Vector3 position, Quaternion rotation, float size, EventType eventType)
        {
            if (!MathMeasured("UnityEditor.Handles.CircleHandleCap")) return;
            if (Picking(eventType)) HandleUtility.AddControl(controlID, HandleUtility.DistanceToRectangle(position, rotation, size));
            else if (eventType == EventType.Repaint) DrawCircleCap(position, rotation, size);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static void ArrowHandleCap(int controlID, Vector3 position, Quaternion rotation, float size, EventType eventType) =>
            ArrowHandleCap(controlID, position, rotation, size, eventType, Vector3.zero);

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static void ArrowHandleCap(int controlID, Vector3 position, Quaternion rotation, float size, EventType eventType, Vector3 coneOffset)
        {
            if (!MathMeasured("UnityEditor.Handles.ArrowHandleCap")) return;
            if (Picking(eventType))
            {
                Vector3 direction = rotation * Vector3.forward;
                HandleUtility.AddControl(controlID, HandleUtility.DistanceToLine(position, position + (direction + coneOffset) * (size * .9f)));
                HandleUtility.AddControl(controlID, HandleUtility.DistanceToCone(position + (direction + coneOffset) * size, rotation, size * .2f));
            }
            else if (eventType == EventType.Repaint) DrawArrowCap(controlID, position, rotation, size, coneOffset);
        }

        /// <summary>Fills <paramref name="dest"/> with points along a disc arc around
        /// <paramref name="center"/>, starting at normalized <paramref name="from"/> scaled by
        /// <paramref name="radius"/> and rotating in equal steps around <paramref name="normal"/>.</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static void SetDiscSectionPoints(Vector3[] dest, Vector3 center, Vector3 normal, Vector3 from, float angle, float radius)
        {
            if (!MathMeasured("UnityEditor.Handles.SetDiscSectionPoints")) return;
            MainThreadCheck.Check("SetDiscSectionPoints");
            if (dest == null || dest.Length == 0) return;

            float fromLen = from.magnitude;
            Vector3 fromNorm = fromLen > kVectorEpsilon ? from / fromLen : Vector3.zero;
            Vector3 tangent = fromNorm * radius;

            Quaternion step = Quaternion.identity;
            float normalLen = normal.magnitude;
            if (normalLen > kNormalEpsilon && dest.Length > 1)
            {
                float halfRad = ((angle / (dest.Length - 1)) / 360f) * 2f * Mathf.PI * 0.5f;
                float s = Mathf.Sin(halfRad) / normalLen;
                step = new Quaternion(normal.x * s, normal.y * s, normal.z * s, Mathf.Cos(halfRad));
            }

            for (int i = 0; i < dest.Length; i++)
            {
                dest[i] = center + tangent;
                tangent = step * tangent;
            }
        }

        /// <summary>Evaluates <paramref name="division"/> points along a cubic Bezier curve, ending
        /// at <paramref name="endPosition"/> (for division == 1, returns [endPosition]).</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static Vector3[] MakeBezierPoints(Vector3 startPosition, Vector3 endPosition, Vector3 startTangent, Vector3 endTangent, int division)
        {
            if (!MathMeasured("UnityEditor.Handles.MakeBezierPoints")) return Array.Empty<Vector3>();
            if (division < 1)
                throw new ArgumentOutOfRangeException("division", "Must be greater than zero");
            MainThreadCheck.Check("Internal_MakeBezierPoints");
            var points = new Vector3[division];
            FillBezierPoints(points, startPosition, endPosition, startTangent, endTangent);
            return points;
        }

        internal static void FillBezierPoints(Span<Vector3> dest, Vector3 startPosition, Vector3 endPosition, Vector3 startTangent, Vector3 endTangent)
        {
            int last = dest.Length - 1;
            for (int i = 0; i < last; i++)
                dest[i] = HandleUtility.BezierPoint(startPosition, endPosition, startTangent, endTangent, i / (float)last);
            dest[last] = endPosition;
        }

        internal static float DistancePointBezierInternal(Vector3 point, Vector3 startPosition, Vector3 endPosition, Vector3 startTangent, Vector3 endTangent)
        {
            Span<Vector3> samples = stackalloc Vector3[kBezierDistanceSamples];
            FillBezierPoints(samples, startPosition, endPosition, startTangent, endTangent);
            float minDist = float.PositiveInfinity;
            for (int i = 0; i < kBezierDistanceSamples - 1; i++)
            {
                float d = DistancePointSegmentBezier(point, samples[i], samples[i + 1]);
                if (d < minDist) minDist = d;
            }
            return minDist;
        }

        static float DistancePointSegmentBezier(Vector3 point, Vector3 start, Vector3 end)
        {
            Vector3 seg = end - start;
            float len = seg.magnitude;
            Vector3 dir = len > kVectorEpsilon ? seg / len : seg;
            float t = Mathf.Clamp(Vector3.Dot(point - start, dir), 0f, len);
            Vector3 closest = start + dir * t;
            return (closest - point).magnitude;
        }

        /// <summary>Snaps each transform's world position to <see cref="EditorSnapSettings.move"/>
        /// along <paramref name="axis"/> (matches Unity 6000.0.71f1, tests/projects/editorsnapmenu).</summary>
        [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
        public static void SnapToGrid(Transform[] transforms, SnapAxis axis = SnapAxis.All)
        {
            if (!Compat.EditorSnapMenuMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Handles.SnapToGrid");
                return;
            }
            if (transforms == null || transforms.Length == 0) return;
            var snap = EditorSnapSettings.move;
            for (int i = 0; i < transforms.Length; i++)
            {
                var t = transforms[i];
                if (t != null)
                    t.position = Snapping.Snap(t.position, snap, axis);
            }
        }

        /// <summary>Snaps each position in <paramref name="positions"/> in place to
        /// <see cref="EditorSnapSettings.move"/> along <paramref name="axis"/> (matches Unity
        /// 6000.0.71f1, tests/projects/editorsnapmenu).</summary>
        [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
        public static void SnapToGrid(Vector3[] positions, SnapAxis axis = SnapAxis.All)
        {
            if (!Compat.EditorSnapMenuMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Handles.SnapToGrid");
                return;
            }
            if (positions == null || positions.Length == 0) return;
            var snap = EditorSnapSettings.move;
            for (int i = 0; i < positions.Length; i++)
                positions[i] = Snapping.Snap(positions[i], snap, axis);
        }
    }

    /// <summary>
    /// HandleUtility math, projection through Camera.current, distance/closest-point helpers,
    /// selection ID encoding, drag/zoom deltas, and control picking, matching the Unity 6000.0.71f1
    /// Editor (tests/projects/handlesmath).
    /// </summary>
    public sealed partial class HandleUtility
    {
        static bool MathMeasured(string member)
        {
            if (Compat.EditorHandlesMathMeasured) return true;
            Stubs.NotImplemented("UnityEditor.HandleUtility." + member);
            return false;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static float DistancePointBezier(Vector3 point, Vector3 startPosition, Vector3 endPosition, Vector3 startTangent, Vector3 endTangent)
        {
            if (!MathMeasured(nameof(DistancePointBezier))) return default;
            MainThreadCheck.Check("DistancePointBezier");
            return Handles.DistancePointBezierInternal(point, startPosition, endPosition, startTangent, endTangent);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static float CalcLineTranslation(Vector2 src, Vector2 dest, Vector3 srcPosition, Vector3 constraintDir)
        {
            if (!MathMeasured(nameof(CalcLineTranslation))) return default;
            srcPosition = Handles.matrix.MultiplyPoint(srcPosition);
            constraintDir = Handles.matrix.MultiplyVector(constraintDir);

            float invert = 1.0F;
            Vector3 cameraForward = Camera.current == null ? Vector3.forward : Camera.current.transform.forward;
            if (Vector3.Dot(constraintDir, cameraForward) < 0.0F)
                invert = -1.0F;

            Camera cam = Camera.current;
            // Without a camera the points are OnGUI's, whose y goes top to bottom.
            Vector2 p1 = cam == null
                ? Vector2.Scale(srcPosition, new Vector2(1f, -1f))
                : EditorGUIUtility.PixelsToPoints(cam.WorldToScreenPoint(srcPosition));
            Vector2 p2 = cam == null
                ? Vector2.Scale(srcPosition + constraintDir * invert, new Vector2(1f, -1f))
                : EditorGUIUtility.PixelsToPoints(cam.WorldToScreenPoint(srcPosition + constraintDir * invert));
            Vector2 p3 = dest;
            Vector2 p4 = src;

            if (p1 == p2)
                return 0;

            p3.y = -p3.y;
            p4.y = -p4.y;
            float t0 = GetParametrization(p4, p1, p2);
            float t1 = GetParametrization(p3, p1, p2);
            return (t1 - t0) * invert;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static float GetParametrization(Vector2 x0, Vector2 x1, Vector2 x2) =>
            MathMeasured(nameof(GetParametrization))
                ? -(Vector2.Dot(x1 - x0, x2 - x1) / (x2 - x1).sqrMagnitude)
                : default;

        /// <summary>The drag acceleration of the current event's modifiers.</summary>
        public static float acceleration
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
            get => MathMeasured(nameof(acceleration)) ? NumericFieldDraggerUtility.Acceleration(Event.current.shift, Event.current.alt) : default;
        }

        /// <summary>The current event's mouse delta for dragging a float value.</summary>
        public static float niceMouseDelta
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
            get => MathMeasured(nameof(niceMouseDelta))
                ? NumericFieldDraggerUtility.NiceDelta(Event.current.delta, NumericFieldDraggerUtility.Acceleration(Event.current.shift, Event.current.alt))
                : default;
        }

        static bool s_UseYSignZoom;

        /// <summary>The current event's mouse delta for zooming: its length, signed by the axis it
        /// moved along most (kept while both axes move about as much).</summary>
        public static float niceMouseDeltaZoom
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
            get
            {
                if (!MathMeasured(nameof(niceMouseDeltaZoom))) return default;
                Vector2 d = -Event.current.delta;
                if (Mathf.Abs(Mathf.Abs(d.x) - Mathf.Abs(d.y)) / Mathf.Max(Mathf.Abs(d.x), Mathf.Abs(d.y)) > .1f)
                    s_UseYSignZoom = !(Mathf.Abs(d.x) > Mathf.Abs(d.y));
                float accel = NumericFieldDraggerUtility.Acceleration(Event.current.shift, Event.current.alt);
                if (s_UseYSignZoom)
                    return Mathf.Sign(d.y) * d.magnitude * accel;
                return Mathf.Sign(d.x) * d.magnitude * accel;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static float DistanceToLine(Vector3 p1, Vector3 p2)
        {
            if (!MathMeasured(nameof(DistanceToLine))) return default;
            p1 = GuiPoint(Camera.current, p1);
            p2 = GuiPoint(Camera.current, p2);
            Vector2 point = Event.current.mousePosition;
            return DistanceToLineInternalCore(point, p1, p2);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static float DistanceToLineInternal(Vector3 point, Vector3 p1, Vector3 p2) =>
            MathMeasured(nameof(DistanceToLineInternal)) ? DistanceToLineInternalCore(point, p1, p2) : default;

        static float DistanceToLineInternalCore(Vector3 point, Vector3 p1, Vector3 p2)
        {
            float retval = Vector3.Distance(point, ProjectSegment(point, p1, p2));
            if (retval < 0)
                retval = 0.0f;
            return retval;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static float DistanceToCircle(Vector3 position, float radius)
        {
            if (!MathMeasured(nameof(DistanceToCircle))) return default;
            Vector2 screenCenter = GuiPoint(Camera.current, position);
            Camera cam = Camera.current;
            if (cam)
            {
                Vector2 screenEdge = GuiPoint(cam, position + cam.transform.right * radius);
                radius = (screenCenter - screenEdge).magnitude;
            }
            float dist = (screenCenter - Event.current.mousePosition).magnitude;
            if (dist < radius)
                return 0;
            return dist - radius;
        }

        static readonly Vector3[] s_DistanceToConePoints = new Vector3[7];

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static float DistanceToCone(Vector3 position, Quaternion rotation, float size)
        {
            if (!MathMeasured(nameof(DistanceToCone))) return default;
            // Cone mesh runs along Z: base at Z=-0.5 with radius 0.4, apex at Z=0.7, six-sided base.
            var baseZ = -0.5f * size;
            var apexZ = 0.7f * size;
            var baseR = 0.4f * size;
            var baseR60x = baseR * 0.5f;
            var baseR60y = baseR * 0.866f;
            var mat = Matrix4x4.TRS(position, rotation, Vector3.one);
            s_DistanceToConePoints[0] = mat.MultiplyPoint(new Vector3(0, 0, apexZ));
            s_DistanceToConePoints[1] = mat.MultiplyPoint(new Vector3(+baseR, 0, baseZ));
            s_DistanceToConePoints[2] = mat.MultiplyPoint(new Vector3(-baseR, 0, baseZ));
            s_DistanceToConePoints[3] = mat.MultiplyPoint(new Vector3(+baseR60x, +baseR60y, baseZ));
            s_DistanceToConePoints[4] = mat.MultiplyPoint(new Vector3(-baseR60x, +baseR60y, baseZ));
            s_DistanceToConePoints[5] = mat.MultiplyPoint(new Vector3(+baseR60x, -baseR60y, baseZ));
            s_DistanceToConePoints[6] = mat.MultiplyPoint(new Vector3(-baseR60x, -baseR60y, baseZ));
            return DistanceToPointCloudConvexHull(s_DistanceToConePoints);
        }

        static readonly Vector3[] s_DistanceToCubePoints = new Vector3[8];

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static float DistanceToCube(Vector3 position, Quaternion rotation, float size)
        {
            if (!MathMeasured(nameof(DistanceToCube))) return default;
            var s = size * 0.5f;
            var mat = Matrix4x4.TRS(position, rotation, Vector3.one);
            s_DistanceToCubePoints[0] = mat.MultiplyPoint(new Vector3(+s, +s, +s));
            s_DistanceToCubePoints[1] = mat.MultiplyPoint(new Vector3(-s, +s, +s));
            s_DistanceToCubePoints[2] = mat.MultiplyPoint(new Vector3(+s, -s, +s));
            s_DistanceToCubePoints[3] = mat.MultiplyPoint(new Vector3(-s, -s, +s));
            s_DistanceToCubePoints[4] = mat.MultiplyPoint(new Vector3(+s, +s, -s));
            s_DistanceToCubePoints[5] = mat.MultiplyPoint(new Vector3(-s, +s, -s));
            s_DistanceToCubePoints[6] = mat.MultiplyPoint(new Vector3(+s, -s, -s));
            s_DistanceToCubePoints[7] = mat.MultiplyPoint(new Vector3(-s, -s, -s));
            return DistanceToPointCloudConvexHull(s_DistanceToCubePoints);
        }

        static readonly Vector3[] s_Points = new Vector3[5];

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static float DistanceToRectangle(Vector3 position, Quaternion rotation, float size) =>
            MathMeasured(nameof(DistanceToRectangle)) ? DistanceToRectangleCore(position, rotation, new Vector2(size, size)) : default;

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static float DistanceToRectangleInternal(Vector3 position, Quaternion rotation, Vector2 size) =>
            MathMeasured(nameof(DistanceToRectangleInternal)) ? DistanceToRectangleCore(position, rotation, size) : default;

        static float DistanceToRectangleCore(Vector3 position, Quaternion rotation, Vector2 size)
        {
            Vector3 sideways = rotation * new Vector3(size.x, 0, 0);
            Vector3 up = rotation * new Vector3(0, size.y, 0);
            var cam = Camera.current;
            s_Points[0] = GuiPoint(cam, position + sideways + up);
            s_Points[1] = GuiPoint(cam, position + sideways - up);
            s_Points[2] = GuiPoint(cam, position - sideways - up);
            s_Points[3] = GuiPoint(cam, position - sideways + up);
            s_Points[4] = s_Points[0];
            return DistanceToQuad(Event.current.mousePosition);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
        internal static float DistanceToDiamond(Vector3 position, Quaternion rotation, float size)
        {
            if (!Compat.EditorGuiRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.HandleUtility.DistanceToDiamond");
                return default;
            }
            return DistanceToDiamondCore(position, rotation, size, Event.current.mousePosition);
        }

        [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
        internal static float DistanceToDiamondInternal(Vector3 position, Quaternion rotation, float size, Vector2 mousePosition)
        {
            if (!Compat.EditorGuiRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.HandleUtility.DistanceToDiamondInternal");
                return default;
            }
            return DistanceToDiamondCore(position, rotation, size, mousePosition);
        }

        static float DistanceToDiamondCore(Vector3 position, Quaternion rotation, float size, Vector2 mousePosition)
        {
            Vector3 sideways = rotation * new Vector3(size, 0, 0);
            Vector3 up = rotation * new Vector3(0, size, 0);
            var cam = Camera.current;
            s_Points[0] = GuiPoint(cam, position + sideways);
            s_Points[1] = GuiPoint(cam, position - up);
            s_Points[2] = GuiPoint(cam, position - sideways);
            s_Points[3] = GuiPoint(cam, position + up);
            s_Points[4] = s_Points[0];
            return DistanceToQuad(mousePosition);
        }

        static float DistanceToQuad(Vector2 pos)
        {
            bool oddNodes = false;
            int j = 4;
            for (int i = 0; i < 5; i++)
            {
                if ((s_Points[i].y > pos.y) != (s_Points[j].y > pos.y))
                {
                    if (pos.x < (s_Points[j].x - s_Points[i].x) * (pos.y - s_Points[i].y) / (s_Points[j].y - s_Points[i].y) + s_Points[i].x)
                        oddNodes = !oddNodes;
                }
                j = i;
            }
            if (oddNodes) return 0;
            float closestDist = -1f;
            j = 1;
            for (int i = 0; i < 4; i++)
            {
                var dist = DistancePointToLineSegmentInternal(pos, s_Points[i], s_Points[j++]);
                if (dist < closestDist || closestDist < 0)
                    closestDist = dist;
            }
            return closestDist;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static float DistancePointToLine(Vector2 p, Vector2 a, Vector2 b) =>
            MathMeasured(nameof(DistancePointToLine)) ? Mathf.Abs((b.x - a.x) * (a.y - p.y) - (a.x - p.x) * (b.y - a.y)) / (b - a).magnitude : default;

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static float DistancePointToLineSegment(Vector2 p, Vector2 a, Vector2 b) =>
            MathMeasured(nameof(DistancePointToLineSegment)) ? DistancePointToLineSegmentInternal(p, a, b) : default;

        static float DistancePointToLineSegmentInternal(Vector2 p, Vector2 a, Vector2 b)
        {
            float l2 = (b - a).sqrMagnitude;
            if (l2 == 0.0)
                return (p - a).magnitude;
            float t = Vector2.Dot(p - a, b - a) / l2;
            if (t < 0.0)
                return (p - a).magnitude;
            if (t > 1.0)
                return (p - b).magnitude;
            Vector2 projection = a + t * (b - a);
            return (p - projection).magnitude;
        }

        static Vector3 DiscTangent(Vector3 normal)
        {
            Vector3 tangent = Vector3.Cross(normal, Vector3.up);
            if (tangent.sqrMagnitude < .001f)
                tangent = Vector3.Cross(normal, Vector3.right);
            return tangent;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static float DistanceToDisc(Vector3 center, Vector3 normal, float radius) =>
            MathMeasured(nameof(DistanceToDisc)) ? DistanceToArcInternal(center, normal, DiscTangent(normal), 360, radius) : default;

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static Vector3 ClosestPointToDisc(Vector3 center, Vector3 normal, float radius) =>
            MathMeasured(nameof(ClosestPointToDisc)) ? ClosestPointToArcInternal(center, normal, DiscTangent(normal), 360, radius) : default;

        static readonly Vector3[] m_ArcPointsBuffer = new Vector3[60];

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static float DistanceToArc(Vector3 center, Vector3 normal, Vector3 from, float angle, float radius) =>
            MathMeasured(nameof(DistanceToArc)) ? DistanceToArcInternal(center, normal, from, angle, radius) : default;

        static float DistanceToArcInternal(Vector3 center, Vector3 normal, Vector3 from, float angle, float radius)
        {
            Handles.SetDiscSectionPoints(m_ArcPointsBuffer, center, normal, from, angle, radius);
            return DistanceToPolyLineCore(m_ArcPointsBuffer, false, out _);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static Vector3 ClosestPointToArc(Vector3 center, Vector3 normal, Vector3 from, float angle, float radius) =>
            MathMeasured(nameof(ClosestPointToArc)) ? ClosestPointToArcInternal(center, normal, from, angle, radius) : default;

        static Vector3 ClosestPointToArcInternal(Vector3 center, Vector3 normal, Vector3 from, float angle, float radius)
        {
            Handles.SetDiscSectionPoints(m_ArcPointsBuffer, center, normal, from, angle, radius);
            return ClosestPointToPolyLineInternal(m_ArcPointsBuffer);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static float DistanceToPolyLine(params Vector3[] points) =>
            MathMeasured(nameof(DistanceToPolyLine)) ? DistanceToPolyLineCore(points, false, out _) : default;

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static float DistanceToPolyLine(Vector3[] points, bool loop, out int index)
        {
            if (!MathMeasured(nameof(DistanceToPolyLine)))
            {
                index = default;
                return default;
            }
            return DistanceToPolyLineCore(points, loop, out index);
        }

        static float DistanceToPolyLineCore(Vector3[] points, bool loop, out int index)
        {
            Matrix4x4 handleMatrix = Handles.matrix;
            var cam = new ProjectionCache(Camera.current);
            Vector2 mouse = Event.current.mousePosition;

            Vector2 p1 = cam.WorldToGUIPoint(handleMatrix.MultiplyPoint3x4(points[0]));
            Vector2 p2 = cam.WorldToGUIPoint(handleMatrix.MultiplyPoint3x4(points[1]));
            float dist = DistanceToLineInternalCore(mouse, p1, p2);
            index = 0;

            for (int i = 2, c = points.Length; i < (loop ? c + 1 : c); i++)
            {
                p1 = p2;
                p2 = cam.WorldToGUIPoint(handleMatrix.MultiplyPoint3x4(points[i % c]));
                float d = DistanceToLineInternalCore(mouse, p1, p2);
                if (d < dist)
                {
                    index = i - 1;
                    dist = d;
                }
            }
            return dist;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static Vector3 ClosestPointToPolyLine(params Vector3[] vertices) =>
            MathMeasured(nameof(ClosestPointToPolyLine)) ? ClosestPointToPolyLineInternal(vertices) : default;

        static float SegmentDistance(Camera camera, Vector2 mouse, Vector3 a, Vector3 b) =>
            DistanceToLineInternalCore(mouse, GuiPoint(camera, a), GuiPoint(camera, b));

        static Vector3 ClosestPointToPolyLineInternal(Vector3[] vertices)
        {
            Vector3 v0 = vertices[0];
            Vector3 v1 = vertices[1];
            var camera = Camera.current;
            Vector2 mouse = Event.current.mousePosition;
            float dist = SegmentDistance(camera, mouse, v0, v1);
            int nearest = 0;
            for (int i = 2; i < vertices.Length; i++)
            {
                float d = SegmentDistance(camera, mouse, vertices[i - 1], vertices[i]);
                if (d < dist)
                {
                    dist = d;
                    nearest = i - 1;
                }
            }

            Vector3 lineStart = vertices[nearest];
            Vector3 lineEnd = vertices[nearest + 1];
            Vector2 start = GuiPoint(camera, lineStart);
            Vector2 relativePoint = mouse - start;
            Vector2 lineDirection = GuiPoint(camera, lineEnd) - start;
            float length = lineDirection.magnitude;
            float dot = Vector3.Dot(lineDirection, relativePoint);
            if (length > .000001f)
                dot /= length * length;
            dot = Mathf.Clamp01(dot);
            return Vector3.Lerp(lineStart, lineEnd, dot);
        }

        static float CalcPointSide(Vector2 l0, Vector2 l1, Vector2 point) =>
            (l1.y - l0.y) * (point.x - l0.x) - (l1.x - l0.x) * (point.y - l0.y);

        static float DistancePointToConvexHull(Vector2 p, List<Vector2> hull)
        {
            var distance = float.PositiveInfinity;
            if (hull == null || hull.Count == 0)
                return distance;

            var inside = hull.Count > 1;
            var sideSign = 0;
            for (var i = 0; i < hull.Count; ++i)
            {
                var j = i == 0 ? hull.Count - 1 : i - 1;
                var pt1 = hull[i];
                var pt2 = hull[j];
                var thisSide = CalcPointSide(pt1, pt2, p);
                var thisSideSign = thisSide >= 0 ? 1 : -1;
                if (sideSign == 0)
                    sideSign = thisSideSign;
                else if (thisSideSign != sideSign)
                    inside = false;
                distance = Mathf.Min(distance, DistancePointToLineSegmentInternal(p, pt1, pt2));
            }
            if (inside)
                distance = 0;
            return distance;
        }

        static void RemoveInsidePoints(int countLimit, Vector2 pt, List<Vector2> hull)
        {
            while (hull.Count >= countLimit && CalcPointSide(hull[hull.Count - 2], hull[hull.Count - 1], pt) <= 0)
                hull.RemoveAt(hull.Count - 1);
        }

        sealed class Point2DComparer : IComparer<Vector3>
        {
            public static readonly Point2DComparer Instance = new Point2DComparer();

            public int Compare(Vector3 a, Vector3 b)
            {
                var ca = a.x.CompareTo(b.x);
                return ca != 0 ? ca : a.y.CompareTo(b.y);
            }
        }

        // The .z of the points is ignored: the hull is 2D on .xy (Andrew's monotone chain).
        static void CalcConvexHull2D(Vector3[] points, List<Vector2> outHull)
        {
            outHull.Clear();
            if (points == null || points.Length == 0)
                return;
            var needCapacity = points.Length + 1;
            if (outHull.Capacity < needCapacity)
                outHull.Capacity = needCapacity;
            if (points.Length == 1)
            {
                outHull.Add(points[0]);
                return;
            }

            Array.Sort(points, Point2DComparer.Instance);

            for (int i = 0; i < points.Length; ++i)
            {
                Vector2 pt = points[i];
                RemoveInsidePoints(2, pt, outHull);
                outHull.Add(pt);
            }

            for (int i = points.Length - 2, j = outHull.Count + 1; i >= 0; --i)
            {
                Vector2 pt = points[i];
                RemoveInsidePoints(j, pt, outHull);
                outHull.Add(pt);
            }

            // The last point is the first one again.
            outHull.RemoveAt(outHull.Count - 1);
        }

        static readonly List<Vector2> s_PointCloudConvexHull = new List<Vector2>();

        // The points are changed: projected into GUI space, then sorted.
        static float DistanceToPointCloudConvexHull(Vector3[] points)
        {
            if (points == null || points.Length == 0 || Camera.current == null)
                return float.PositiveInfinity;

            var mousePos = Event.current.mousePosition;
            s_PointCloudConvexHull.Clear();
            var handleMatrix = Handles.matrix;
            var cam = new ProjectionCache(Camera.current);
            for (var i = 0; i < points.Length; ++i)
                points[i] = cam.WorldToGUIPoint(handleMatrix.MultiplyPoint3x4(points[i]));
            CalcConvexHull2D(points, s_PointCloudConvexHull);
            return DistancePointToConvexHull(mousePos, s_PointCloudConvexHull);
        }

        internal const float kPickDistance = 5.0f;
        internal static float s_CustomPickDistance = kPickDistance;
        static int s_PreviousNearestControl;
        static int s_NearestControl;
        static float s_NearestDistance;
        static Camera s_PreviousCamera;

        /// <summary>Records a handle's distance from the mouse: the nearest one so far becomes the
        /// nearest control.</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static void AddControl(int controlId, float distance)
        {
            if (!MathMeasured(nameof(AddControl))) return;
            AddControlInternal(controlId, distance);
        }

        static void AddControlInternal(int controlId, float distance)
        {
            if (distance < s_CustomPickDistance && distance > kPickDistance)
                distance = kPickDistance;

            if (distance <= s_NearestDistance)
            {
                s_NearestDistance = distance;
                s_NearestControl = controlId;
            }
        }

        /// <summary>A control picked when no handle is nearer than the pick distance.</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static void AddDefaultControl(int controlId)
        {
            if (!MathMeasured(nameof(AddDefaultControl))) return;
            AddControlInternal(controlId, kPickDistance);
        }

        public static int nearestControl
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
            get => MathMeasured(nameof(nearestControl)) ? (s_NearestDistance <= kPickDistance ? s_NearestControl : 0) : default;
            [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
            set { if (MathMeasured(nameof(nearestControl))) s_NearestControl = value; }
        }

        /// <summary>A view's handles begin: Layout resets the nearest control, Handles state returns
        /// to defaults, and Camera.current is cleared until <see cref="EndHandles"/>.</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static void BeginHandles()
        {
            if (!MathMeasured(nameof(BeginHandles))) return;
            if (Event.current.type == EventType.Layout)
            {
                s_NearestControl = 0;
                s_NearestDistance = kPickDistance;
            }
            Handles.lighting = true;
            Handles.color = Color.white;
            Handles.zTest = CompareFunction.Always;
            s_CustomPickDistance = kPickDistance;

            if (Camera.current != null)
                s_PreviousCamera = Camera.current;
            Handles.Internal_SetCurrentCamera(null);
            EditorGUI.s_DelayedTextEditor.BeginGUI();
        }

        /// <summary>A view's handles end: Camera.current is restored.</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        internal static void EndHandles()
        {
            if (!MathMeasured(nameof(EndHandles))) return;
            if (s_PreviousNearestControl != s_NearestControl && s_NearestControl != 0 && Event.current.type != EventType.Layout)
            {
                s_PreviousNearestControl = s_NearestControl;
                Repaint();
            }
            if (s_PreviousCamera != null)
            {
                Handles.Internal_SetCurrentCamera(s_PreviousCamera);
                s_PreviousCamera = null;
            }
            EditorGUI.s_DelayedTextEditor.EndGUI(Event.current.type);
        }

        const float k_KHandleSize = 80.0f;

        /// <summary>The world size of a handle at a point: 80 points on screen through
        /// Camera.current, 20 without one.</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static float GetHandleSize(Vector3 position)
        {
            if (!Compat.EditorHandlesMathMeasured) return 20f;
            Camera cam = Camera.current;
            position = Handles.matrix.MultiplyPoint(position);
            if (cam)
            {
                Transform tr = cam.transform;
                Vector3 camPos = tr.position;
                float distance = Vector3.Dot(position - camPos, tr.TransformDirection(new Vector3(0, 0, 1)));
                Vector3 screenPos = cam.WorldToScreenPoint(camPos + tr.TransformDirection(new Vector3(0, 0, distance)));
                Vector3 screenPos2 = cam.WorldToScreenPoint(camPos + tr.TransformDirection(new Vector3(1, 0, distance)));
                float screenDist = (screenPos - screenPos2).magnitude;
                return (k_KHandleSize / Mathf.Max(screenDist, 0.0001f)) * EditorGUIUtility.pixelsPerPoint;
            }
            return 20.0f;
        }

        static float renderingViewHeight => Camera.current == null ? Screen.height : Camera.current.pixelHeight;

        /// <summary>A world point in GUI points through Camera.current; without one, the point
        /// itself (through Handles.matrix).</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static Vector2 WorldToGUIPoint(Vector3 world) =>
            Compat.EditorHandlesMathMeasured ? GuiPoint(Camera.current, world) : Vector2.zero;

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static Vector3 WorldToGUIPointWithDepth(Vector3 world) =>
            MathMeasured(nameof(WorldToGUIPointWithDepth)) ? WorldToGUIPointInternal(Camera.current, world) : default;

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static Vector3 WorldToGUIPointWithDepth(Camera camera, Vector3 world) =>
            MathMeasured(nameof(WorldToGUIPointWithDepth)) ? WorldToGUIPointInternal(camera, world) : default;

        static Vector2 GuiPoint(Camera camera, Vector3 world) => WorldToGUIPointInternal(camera, world);

        static Vector3 WorldToGUIPointInternal(Camera camera, Vector3 world)
        {
            world = Handles.matrix.MultiplyPoint(world);
            if (camera)
            {
                Vector3 pos = camera.WorldToScreenPoint(world);
                pos.y = camera.pixelHeight - pos.y;
                Vector2 points = EditorGUIUtility.PixelsToPoints(pos);
                return new Vector3(points.x, points.y, pos.z);
            }
            return world;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static Vector2 GUIPointToScreenPixelCoordinate(Vector2 guiPoint) =>
            MathMeasured(nameof(GUIPointToScreenPixelCoordinate)) ? GUIPointToScreenPixels(guiPoint) : default;

        static Vector2 GUIPointToScreenPixels(Vector2 guiPoint)
        {
            var unclippedPosition = GUIClip.Unclip(guiPoint);
            var screenPixelPos = EditorGUIUtility.PointsToPixels(unclippedPosition);
            screenPixelPos.y = renderingViewHeight - screenPixelPos.y;
            return screenPixelPos;
        }

        /// <summary>The world ray through a GUI point from Camera.current. Without a camera logs
        /// Unity's error and returns a ray along +Z from the origin.</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static Ray GUIPointToWorldRay(Vector2 position)
        {
            if (!MathMeasured(nameof(GUIPointToWorldRay))) return default;
            Camera camera = Camera.current;
            if (!camera)
            {
                Debug.LogError("Unable to convert GUI point to world ray if a camera has not been set up!");
                return new Ray(Vector3.zero, Vector3.forward);
            }

            float startZ = camera.nearClipPlane;
            Vector2 screenPixelPos = GUIPointToScreenPixels(position);
            Rect viewport = camera.pixelRect;

            Matrix4x4 camToWorld = camera.cameraToWorldMatrix;
            Matrix4x4 clipToCam = camera.projectionMatrix.inverse;

            Vector3 rayPointClipSpace = new Vector3(
                (screenPixelPos.x - viewport.x) * 2.0f / viewport.width - 1.0f,
                (screenPixelPos.y - viewport.y) * 2.0f / viewport.height - 1.0f,
                0.95f);
            Vector3 rayPointCameraSpace = clipToCam.MultiplyPoint(rayPointClipSpace);

            Vector3 rayOriginWorldSpace;
            Vector3 rayDirectionWorldSpace;
            if (camera.orthographic)
            {
                rayDirectionWorldSpace = camToWorld.MultiplyVector(new Vector3(0.0f, 0.0f, -1.0f));
                rayDirectionWorldSpace.Normalize();
                Vector3 rayOriginCameraSpace = rayPointCameraSpace;
                rayOriginCameraSpace.z = -startZ;
                rayOriginWorldSpace = camToWorld.MultiplyPoint(rayOriginCameraSpace);
            }
            else
            {
                Vector3 rayDirectionCameraSpace = rayPointCameraSpace;
                rayDirectionCameraSpace.Normalize();
                rayDirectionWorldSpace = camToWorld.MultiplyVector(rayDirectionCameraSpace);
                Vector3 cameraPositionWorldSpace = camToWorld.MultiplyPoint(Vector3.zero);
                Vector3 originOffsetWorldSpace = rayDirectionWorldSpace * -startZ / rayDirectionCameraSpace.z;
                rayOriginWorldSpace = cameraPositionWorldSpace + originOffsetWorldSpace;
            }
            return new Ray(rayOriginWorldSpace, rayDirectionWorldSpace);
        }

        /// <summary>The rect a GUI content of a style takes at a world point, placed by the
        /// style's alignment and grown by its padding.</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static Rect WorldPointToSizedRect(Vector3 position, GUIContent content, GUIStyle style)
        {
            if (!MathMeasured(nameof(WorldPointToSizedRect))) return default;
            Vector2 screenpos = GuiPoint(Camera.current, position);
            Vector2 size = style.CalcSize(content);
            Rect rect = new Rect(screenpos.x, screenpos.y, size.x, size.y);
            switch (style.alignment)
            {
                case TextAnchor.UpperCenter:
                    rect.x -= rect.width * 0.5f;
                    break;
                case TextAnchor.UpperRight:
                    rect.x -= rect.width;
                    break;
                case TextAnchor.MiddleLeft:
                    rect.y -= rect.height * 0.5f;
                    break;
                case TextAnchor.MiddleCenter:
                    rect.x -= rect.width * 0.5f;
                    rect.y -= rect.height * 0.5f;
                    break;
                case TextAnchor.MiddleRight:
                    rect.x -= rect.width;
                    rect.y -= rect.height * 0.5f;
                    break;
                case TextAnchor.LowerLeft:
                    rect.y -= rect.height;
                    break;
                case TextAnchor.LowerCenter:
                    rect.x -= rect.width * 0.5f;
                    rect.y -= rect.height;
                    break;
                case TextAnchor.LowerRight:
                    rect.x -= rect.width;
                    rect.y -= rect.height;
                    break;
            }
            return style.padding.Add(rect);
        }

        /// <summary>A picking index as four RGBA channels in 0..1.</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static Vector4 EncodeSelectionId(int pickingIndex)
        {
            if (!MathMeasured(nameof(EncodeSelectionId))) return default;
            uint index = (uint)pickingIndex;
            return new Vector4(
                (byte)(index & 0xFF),
                (byte)((index >> 8) & 0xFF),
                (byte)((index >> 16) & 0xFF),
                (byte)((index >> 24) & 0xFF)) / 255.0f;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesFamily)]
        public static int DecodeSelectionId(Vector4 selectionId)
        {
            if (!MathMeasured(nameof(DecodeSelectionId))) return default;
            return (int)(selectionId.x * 255) +
                   ((int)(selectionId.y * 255) << 8) +
                   ((int)(selectionId.z * 255) << 16) +
                   ((int)(selectionId.w * 255) << 24);
        }

        /// <summary>A cubic Bezier curve's point at a parameter.</summary>
        internal static Vector3 BezierPoint(Vector3 start, Vector3 end, Vector3 startTangent, Vector3 endTangent, float t)
        {
            float u = 1f - t;
            return u * u * u * start + 3f * u * u * t * startTangent + 3f * u * t * t * endTangent + t * t * t * end;
        }

        /// <summary>Camera world-to-clip matrix and viewport, with screen height from GUIClip.visibleRect.</summary>
        readonly struct ProjectionCache
        {
            readonly Matrix4x4 m_WorldToClip;
            readonly Rect m_Viewport;
            readonly float m_ScreenHeight;

            public ProjectionCache(Camera camera)
            {
                m_WorldToClip = camera.projectionMatrix * camera.worldToCameraMatrix;
                m_Viewport = camera.pixelRect;
                m_ScreenHeight = GUIClip.visibleRect.height * EditorGUIUtility.pixelsPerPoint;
            }

            Vector2 WorldToScreenPoint(Vector3 worldPoint)
            {
                Vector3 clip = m_WorldToClip.MultiplyPoint(worldPoint);
                return new Vector2(
                    m_Viewport.x + (1.0f + clip.x) * m_Viewport.width * 0.5f,
                    m_Viewport.y + (1.0f + clip.y) * m_Viewport.height * 0.5f);
            }

            public Vector2 WorldToGUIPoint(Vector3 worldPoint)
            {
                Vector2 screenPoint = WorldToScreenPoint(worldPoint);
                screenPoint.y = m_ScreenHeight - screenPoint.y;
                return GUIClip.Clip(EditorGUIUtility.PixelsToPoints(screenPoint));
            }
        }
    }
}
