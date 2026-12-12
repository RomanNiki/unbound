using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEditorInternal;
using UnityEngine;

namespace UnityEditor
{
    internal partial class SceneViewMotion
    {
        bool m_ViewportsUnderMouse;

        static bool Measured(string member)
        {
            if (Compat.EditorHandlesManipulatorsMeasured) return true;
            Stubs.NotImplemented("UnityEditor.SceneViewMotion." + member);
            return false;
        }

        public SceneViewMotion()
        {
            Measured("ctor");
        }

        public bool viewportsUnderMouse
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
            get => Measured(nameof(viewportsUnderMouse)) && m_ViewportsUnderMouse;
            [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
            set { if (Measured(nameof(viewportsUnderMouse))) m_ViewportsUnderMouse = value; }
        }
    }

    /// <summary>
    /// Unity 6000.0.71f1 <see cref="Handles"/> 3D manipulator controls (<c>Slider</c>,
    /// <c>Slider2D</c>, <c>FreeMoveHandle</c>, <c>Disc</c>, <c>FreeRotateHandle</c>,
    /// <c>ScaleSlider</c>, <c>ScaleValueHandle</c>, <c>RadiusHandle</c>, <c>Button</c>,
    /// <c>PositionHandle</c>, <c>RotationHandle</c>, <c>ScaleHandle</c>, <c>TransformHandle</c>),
    /// their internal <c>UnityEditorInternal</c> helpers, and <see cref="Handles"/> /
    /// <see cref="HandleUtility"/> color, hover, mesh, and constraint helpers. Measured against
    /// Unity 6000.0.71f1 (<c>tests/projects/handlesmanipulators</c>).
    /// </summary>
    public sealed partial class Handles
    {
        internal static PrefColor constrainProportionsScaleHandleColor = new PrefColor("Scene/Constrain Proportions Scale Handle", 190f / 255f, 190f / 255f, 190f / 255f, 1f);
        internal static Color staticColor = new Color(0.5f, 0.5f, 0.5f, 0.0f);
        internal static float staticBlend = 0.6f;
        internal static float backfaceAlphaMultiplier = 0.2f;
        internal static Color s_ColliderHandleColor = new Color(145f, 244f, 139f, 210f) / 255f;
        internal static Color s_ColliderHandleColorDisabled = new Color(84f, 200f, 77f, 140f) / 255f;
        internal static Color s_BoundingBoxHandleColor = new Color(255f, 255f, 255f, 150f) / 255f;

        internal static int s_SliderHash = "SliderHash".GetHashCode();
        internal static int s_Slider2DHash = "Slider2DHash".GetHashCode();
        internal static int s_FreeRotateHandleHash = "FreeRotateHandleHash".GetHashCode();
        internal static int s_RadiusHandleHash = "RadiusHandleHash".GetHashCode();
        internal static int s_xAxisScaleHandleHash = "xAxisScaleHandleHash".GetHashCode();
        internal static int s_yAxisScaleHandleHash = "yAxisScaleHandleHash".GetHashCode();
        internal static int s_zAxisScaleHandleHash = "zAxisScaleHandleHash".GetHashCode();
        internal static int s_ScaleSliderHash = "ScaleSliderHash".GetHashCode();
        internal static int s_ScaleValueHandleHash = "ScaleValueHandleHash".GetHashCode();
        internal static int s_DiscHash = "DiscHash".GetHashCode();
        internal static int s_xRotateHandleHash = "xRotateHandleHash".GetHashCode();
        internal static int s_yRotateHandleHash = "yRotateHandleHash".GetHashCode();
        internal static int s_zRotateHandleHash = "zRotateHandleHash".GetHashCode();
        internal static int s_cameraAxisRotateHandleHash = "cameraAxisRotateHandleHash".GetHashCode();
        internal static int s_xyzRotateHandleHash = "xyzRotateHandleHash".GetHashCode();
        internal static int s_xScaleHandleHash = "xScaleHandleHash".GetHashCode();
        internal static int s_yScaleHandleHash = "yScaleHandleHash".GetHashCode();
        internal static int s_zScaleHandleHash = "zScaleHandleHash".GetHashCode();
        internal static int s_xyzScaleHandleHash = "xyzScaleHandleHash".GetHashCode();

        internal static Color s_HoverIntensity = new Color(1f, 1f, 1f, 1.33f);
        internal static float s_HoverExtraThickness = 1f;
        internal static float s_HoverExtraScale = 1.05f;
        internal const float kCameraViewThreshold = 0.6f;
        internal static Color s_DisabledHandleColor = new Color(0.5f, 0.5f, 0.5f, 0.5f);

        static readonly float kCameraViewLerpStart1 = Mathf.Cos(Mathf.Deg2Rad * 25.0f);
        static readonly float kCameraViewLerpEnd1 = Mathf.Cos(Mathf.Deg2Rad * 15.0f);
        static readonly float kCameraViewLerpStart2 = Mathf.Cos(Mathf.Deg2Rad * 170.0f);
        static readonly float kCameraViewLerpEnd2 = Mathf.Cos(Mathf.Deg2Rad * 175.0f);

        static readonly Vector3[] s_AxisVector = { Vector3.right, Vector3.up, Vector3.forward };
        static readonly Vector3[] s_RadiusNormals =
        {
            Vector3.right, Vector3.up, Vector3.forward,
            -Vector3.right, -Vector3.up, -Vector3.forward,
        };
        static readonly Vector3[] s_RadiusDirs = new Vector3[6];

        static readonly Color k_RotationPieColor = new Color(246f / 255f, 242f / 255f, 50f / 255f, 0.89f);

        static float s_HandleLength;
        static bool s_ProportionalScale;

        static bool ManipMeasured(string member)
        {
            if (Compat.EditorHandlesManipulatorsMeasured) return true;
            Stubs.NotImplemented("UnityEditor.Handles." + member);
            return false;
        }

        // ------------------------------------------------------------ Properties & Helpers

        internal static Color realHandleColor
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
            get => ManipMeasured(nameof(realHandleColor)) ? RealHandleColor : default;
        }

        internal static float handleLength
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
            get => ManipMeasured(nameof(handleLength)) ? s_HandleLength : default;
            [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
            set { if (ManipMeasured(nameof(handleLength))) s_HandleLength = value; }
        }

        internal static bool proportionalScale
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
            get => ManipMeasured(nameof(proportionalScale)) && s_ProportionalScale;
            [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
            set { if (ManipMeasured(nameof(proportionalScale))) s_ProportionalScale = value; }
        }

        internal static Mesh cubeMesh
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
            get
            {
                if (!ManipMeasured(nameof(cubeMesh))) return default;
                EnsureCapMeshes();
                return s_CubeMesh;
            }
        }

        internal static Mesh coneMesh
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
            get
            {
                if (!ManipMeasured(nameof(coneMesh))) return default;
                EnsureCapMeshes();
                return s_ConeMesh;
            }
        }

        internal static Mesh cylinderMesh
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
            get
            {
                if (!ManipMeasured(nameof(cylinderMesh))) return default;
                EnsureCapMeshes();
                return s_CylinderMesh;
            }
        }

        internal static Mesh sphereMesh
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
            get
            {
                if (!ManipMeasured(nameof(sphereMesh))) return default;
                EnsureCapMeshes();
                return s_SphereMesh;
            }
        }

        internal static Mesh quadMesh
        {
            [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
            get
            {
                if (!ManipMeasured(nameof(quadMesh))) return default;
                EnsureCapMeshes();
                return s_QuadMesh;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static Color GetColorByAxis(int axis)
        {
            if (!ManipMeasured(nameof(GetColorByAxis))) return default;
            return axis switch
            {
                0 => xAxisColor,
                1 => yAxisColor,
                2 => zAxisColor,
                _ => throw new IndexOutOfRangeException("Index was outside the bounds of the array."),
            };
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static Color ToActiveColorSpace(Color color)
        {
            if (!ManipMeasured(nameof(ToActiveColorSpace))) return default;
            return QualitySettings.activeColorSpace == ColorSpace.Linear ? color.linear : color;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static bool IsHovering(int controlID, Event evt)
        {
            if (!ManipMeasured(nameof(IsHovering))) return default;
            var sv = SceneView.lastActiveSceneView;
            if (sv == null || sv.sceneViewMotion == null)
                return false;
            if (!sv.sceneViewMotion.viewportsUnderMouse)
                return false;
            return controlID == HandleUtility.nearestControl && GUIUtility.hotControl == 0 && !Tools.viewToolActive;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static void SetupHandleColor(int controlID, Event evt, out Color prevColor, out float thickness)
        {
            if (!ManipMeasured(nameof(SetupHandleColor)))
            {
                prevColor = default;
                thickness = default;
                return;
            }
            prevColor = color;
            thickness = lineThickness;
            if (controlID == GUIUtility.hotControl)
            {
                color = selectedColor;
            }
            else if (IsHovering(controlID, evt))
            {
                var col = color * s_HoverIntensity;
                col.r = Mathf.Clamp01(col.r);
                col.g = Mathf.Clamp01(col.g);
                col.b = Mathf.Clamp01(col.b);
                col.a = Mathf.Clamp01(col.a);
                color = col;
                thickness += s_HoverExtraThickness;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static Color GetFadedAxisColor(Color col, float fade, int id)
        {
            if (!ManipMeasured(nameof(GetFadedAxisColor))) return default;
            if (id != 0 && id == GUIUtility.hotControl || id == HandleUtility.nearestControl)
                fade = 0f;
            return Color.Lerp(col, Color.clear, fade);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static float GetCameraViewLerpForWorldAxis(Vector3 viewVector, Vector3 axis)
        {
            if (!ManipMeasured(nameof(GetCameraViewLerpForWorldAxis))) return default;
            float dot = Vector3.Dot(viewVector, axis);
            float l1 = Mathf.InverseLerp(kCameraViewLerpStart1, kCameraViewLerpEnd1, dot);
            float l2 = Mathf.InverseLerp(kCameraViewLerpStart2, kCameraViewLerpEnd2, dot);
            return Mathf.Max(l1, l2);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static Vector3 GetCameraViewFrom(Vector3 position, Matrix4x4 matrix)
        {
            if (!ManipMeasured(nameof(GetCameraViewFrom))) return default;
            var cam = Camera.current;
            return cam.orthographic
                ? matrix.MultiplyVector(cam.transform.forward).normalized
                : matrix.MultiplyVector(position - cam.transform.position).normalized;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static void DrawTwoShadedWireDisc(Vector3 position, Vector3 axis, float radius)
        {
            if (!ManipMeasured(nameof(DrawTwoShadedWireDisc))) return;
            Color origCol = color;
            try
            {
                Color col = origCol;
                col.a *= backfaceAlphaMultiplier;
                color = col;
                DrawWireDisc(position, axis, radius);
            }
            finally { color = origCol; }
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static void DrawTwoShadedWireDisc(Vector3 position, Vector3 axis, Vector3 from, float degrees, float radius)
        {
            if (!ManipMeasured(nameof(DrawTwoShadedWireDisc))) return;
            DrawWireArc(position, axis, from, degrees, radius);
            Color origCol = color;
            try
            {
                Color col = origCol;
                col.a *= backfaceAlphaMultiplier;
                color = col;
                DrawWireArc(position, axis, from, degrees - 360f, radius);
            }
            finally { color = origCol; }
        }

        static void SwapDrawOrder(ref Vector3 v, int[] indices, int a, int b)
        {
            float f = v[a];
            v[a] = v[b];
            v[b] = f;
            int t = indices[a];
            indices[a] = indices[b];
            indices[b] = t;
        }

        static void CalcDrawOrder(Vector3 viewDir, int[] ordering)
        {
            ordering[0] = 0;
            ordering[1] = 1;
            ordering[2] = 2;
            if (viewDir.y > viewDir.x) SwapDrawOrder(ref viewDir, ordering, 1, 0);
            if (viewDir.z > viewDir.y) SwapDrawOrder(ref viewDir, ordering, 2, 1);
            if (viewDir.y > viewDir.x) SwapDrawOrder(ref viewDir, ordering, 1, 0);
        }

        internal static void NotifyVertexSnappingMouseMove(int id)
        {
            Event evt = Event.current;
            if (Tools.vertexDragging && evt != null && evt.GetTypeForControl(id) == EventType.MouseMove)
                Stubs.Ignored("UnityEditor.VertexSnapping.HandleMouseMove", "vertex-snapping MouseMove handle offset update is not yet implemented");
        }

        // ------------------------------------------------------------ Button

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static bool Button(int controlID, Vector3 position, Quaternion direction, float size, float pickSize, CapFunction capFunction)
        {
            if (!ManipMeasured(nameof(Button))) return default;
            return UnityEditorInternal.Button.Do(controlID, position, direction, size, pickSize, capFunction);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static bool Button(int controlID, Vector3 position, Quaternion direction, float size, float pickSize, CapFunction capFunction, bool checkMouseProximity)
        {
            if (!ManipMeasured(nameof(Button))) return default;
            return UnityEditorInternal.Button.Do(controlID, position, direction, size, pickSize, capFunction, checkMouseProximity);
        }

        // ------------------------------------------------------------ Slider (1D)

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Slider(Vector3 position, Vector3 direction)
        {
            if (!ManipMeasured(nameof(Slider))) return default;
            return Slider(position, direction, HandleUtility.GetHandleSize(position), ArrowHandleCap, -1f);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Slider(Vector3 position, Vector3 direction, float size, CapFunction capFunction, float snap)
        {
            if (!ManipMeasured(nameof(Slider))) return default;
            int id = GUIUtility.GetControlID(s_SliderHash, FocusType.Passive);
            return Slider(id, position, direction, size, capFunction, snap);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Slider(int controlID, Vector3 position, Vector3 direction, float size, CapFunction capFunction, float snap)
        {
            if (!ManipMeasured(nameof(Slider))) return default;
            return Slider1D.Do(controlID, position, direction, size, capFunction, snap);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Slider(int controlID, Vector3 position, Vector3 offset, Vector3 direction, float size, CapFunction capFunction, float snap)
        {
            if (!ManipMeasured(nameof(Slider))) return default;
            return Slider1D.Do(controlID, position, offset, direction, direction, size, capFunction, snap);
        }

        // ------------------------------------------------------------ Slider2D

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Slider2D(int id, Vector3 handlePos, Vector3 offset, Vector3 handleDir, Vector3 slideDir1, Vector3 slideDir2, float handleSize, CapFunction capFunction, Vector2 snap)
        {
            if (!ManipMeasured(nameof(Slider2D))) return default;
            return Slider2D(id, handlePos, offset, handleDir, slideDir1, slideDir2, handleSize, capFunction, snap, false);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Slider2D(int id, Vector3 handlePos, Vector3 offset, Vector3 handleDir, Vector3 slideDir1, Vector3 slideDir2, float handleSize, CapFunction capFunction, Vector2 snap, bool drawHelper)
        {
            if (!ManipMeasured(nameof(Slider2D))) return default;
            return UnityEditorInternal.Slider2D.Do(id, handlePos, offset, handleDir, slideDir1, slideDir2, handleSize, capFunction, snap, drawHelper);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Slider2D(Vector3 handlePos, Vector3 handleDir, Vector3 slideDir1, Vector3 slideDir2, float handleSize, CapFunction capFunction, Vector2 snap)
        {
            if (!ManipMeasured(nameof(Slider2D))) return default;
            return Slider2D(handlePos, handleDir, slideDir1, slideDir2, handleSize, capFunction, snap, false);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Slider2D(Vector3 handlePos, Vector3 handleDir, Vector3 slideDir1, Vector3 slideDir2, float handleSize, CapFunction capFunction, Vector2 snap, bool drawHelper)
        {
            if (!ManipMeasured(nameof(Slider2D))) return default;
            int id = GUIUtility.GetControlID(s_Slider2DHash, FocusType.Passive);
            return UnityEditorInternal.Slider2D.Do(id, handlePos, Vector3.zero, handleDir, slideDir1, slideDir2, handleSize, capFunction, snap, drawHelper);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Slider2D(int id, Vector3 handlePos, Vector3 handleDir, Vector3 slideDir1, Vector3 slideDir2, float handleSize, CapFunction capFunction, Vector2 snap)
        {
            if (!ManipMeasured(nameof(Slider2D))) return default;
            return Slider2D(id, handlePos, Vector3.zero, handleDir, slideDir1, slideDir2, handleSize, capFunction, snap, false);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Slider2D(int id, Vector3 handlePos, Vector3 handleDir, Vector3 slideDir1, Vector3 slideDir2, float handleSize, CapFunction capFunction, Vector2 snap, bool drawHelper)
        {
            if (!ManipMeasured(nameof(Slider2D))) return default;
            return UnityEditorInternal.Slider2D.Do(id, handlePos, Vector3.zero, handleDir, slideDir1, slideDir2, handleSize, capFunction, snap, drawHelper);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Slider2D(Vector3 handlePos, Vector3 handleDir, Vector3 slideDir1, Vector3 slideDir2, float handleSize, CapFunction capFunction, float snap)
        {
            if (!ManipMeasured(nameof(Slider2D))) return default;
            return Slider2D(handlePos, handleDir, slideDir1, slideDir2, handleSize, capFunction, new Vector2(snap, snap), false);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Slider2D(Vector3 handlePos, Vector3 handleDir, Vector3 slideDir1, Vector3 slideDir2, float handleSize, CapFunction capFunction, float snap, bool drawHelper)
        {
            if (!ManipMeasured(nameof(Slider2D))) return default;
            return Slider2D(handlePos, handleDir, slideDir1, slideDir2, handleSize, capFunction, new Vector2(snap, snap), drawHelper);
        }

        // ------------------------------------------------------------ FreeMoveHandle

        [Obsolete("Rotation parameter is obsolete. (UnityUpgradable) -> !1")]
        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 FreeMoveHandle(Vector3 position, Quaternion rotation, float size, Vector3 snap, CapFunction capFunction)
        {
            if (!ManipMeasured(nameof(FreeMoveHandle))) return default;
            return FreeMoveHandle(position, size, snap, capFunction);
        }

        [Obsolete("Rotation parameter is obsolete. (UnityUpgradable) -> !2")]
        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 FreeMoveHandle(int controlID, Vector3 position, Quaternion rotation, float size, Vector3 snap, CapFunction capFunction)
        {
            if (!ManipMeasured(nameof(FreeMoveHandle))) return default;
            return FreeMoveHandle(controlID, position, size, snap, capFunction);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 FreeMoveHandle(Vector3 position, float size, Vector3 snap, CapFunction capFunction)
        {
            if (!ManipMeasured(nameof(FreeMoveHandle))) return default;
            int id = GUIUtility.GetControlID(s_FreeMoveHandleHash, FocusType.Passive);
            return FreeMove.Do(id, position, size, snap, capFunction);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 FreeMoveHandle(int controlID, Vector3 position, float size, Vector3 snap, CapFunction capFunction)
        {
            if (!ManipMeasured(nameof(FreeMoveHandle))) return default;
            return FreeMove.Do(controlID, position, size, snap, capFunction);
        }

        // ------------------------------------------------------------ Disc & FreeRotateHandle

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Quaternion Disc(int id, Quaternion rotation, Vector3 position, Vector3 axis, float size, bool cutoffPlane, float snap)
        {
            if (!ManipMeasured(nameof(Disc))) return default;
            return UnityEditorInternal.Disc.Do(id, rotation, position, axis, size, cutoffPlane, snap);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Quaternion Disc(Quaternion rotation, Vector3 position, Vector3 axis, float size, bool cutoffPlane, float snap)
        {
            if (!ManipMeasured(nameof(Disc))) return default;
            int id = GUIUtility.GetControlID(s_DiscHash, FocusType.Passive);
            return UnityEditorInternal.Disc.Do(id, rotation, position, axis, size, cutoffPlane, snap);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Quaternion FreeRotateHandle(int id, Quaternion rotation, Vector3 position, float size)
        {
            if (!ManipMeasured(nameof(FreeRotateHandle))) return default;
            return FreeRotate.Do(id, rotation, position, size);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Quaternion FreeRotateHandle(Quaternion rotation, Vector3 position, float size)
        {
            if (!ManipMeasured(nameof(FreeRotateHandle))) return default;
            int id = GUIUtility.GetControlID(s_FreeRotateHandleHash, FocusType.Passive);
            return FreeRotate.Do(id, rotation, position, size);
        }

        // ------------------------------------------------------------ ScaleSlider & ScaleValueHandle

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static float ScaleSlider(int id, float scale, Vector3 position, Vector3 direction, Quaternion rotation, float size, float snap)
        {
            if (!ManipMeasured(nameof(ScaleSlider))) return default;
            return SliderScale.DoAxis(id, scale, position, direction, rotation, size, snap);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static float ScaleSlider(float scale, Vector3 position, Vector3 direction, Quaternion rotation, float size, float snap)
        {
            if (!ManipMeasured(nameof(ScaleSlider))) return default;
            int id = GUIUtility.GetControlID(s_ScaleSliderHash, FocusType.Passive);
            return SliderScale.DoAxis(id, scale, position, direction, rotation, size, snap);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static float ScaleValueHandle(float value, Vector3 position, Quaternion rotation, float size, CapFunction capFunction, float snap)
        {
            if (!ManipMeasured(nameof(ScaleValueHandle))) return default;
            int id = GUIUtility.GetControlID(s_ScaleValueHandleHash, FocusType.Passive);
            return SliderScale.DoCenter(id, value, position, rotation, size, capFunction, snap);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static float ScaleValueHandle(int controlID, float value, Vector3 position, Quaternion rotation, float size, CapFunction capFunction, float snap)
        {
            if (!ManipMeasured(nameof(ScaleValueHandle))) return default;
            return SliderScale.DoCenter(controlID, value, position, rotation, size, capFunction, snap);
        }

        // ------------------------------------------------------------ RadiusHandle

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static float RadiusHandle(Quaternion rotation, Vector3 position, float radius)
        {
            if (!ManipMeasured(nameof(RadiusHandle))) return default;
            return DoRadiusHandle(rotation, position, radius, false);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static float RadiusHandle(Quaternion rotation, Vector3 position, float radius, bool handlesOnly)
        {
            if (!ManipMeasured(nameof(RadiusHandle))) return default;
            return DoRadiusHandle(rotation, position, radius, handlesOnly);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static float DoRadiusHandle(Quaternion rotation, Vector3 position, float radius, bool handlesOnly)
        {
            if (!ManipMeasured(nameof(DoRadiusHandle))) return default;
            EditorGUI.RequireGUI();
            Vector3 planeNormal;
            float frontAngle = 90f;
            for (int i = 0; i < 6; i++)
                s_RadiusDirs[i] = rotation * s_RadiusNormals[i];

            if (Camera.current.orthographic)
            {
                planeNormal = Camera.current.transform.forward;
                if (!handlesOnly)
                {
                    DrawWireDisc(position, planeNormal, radius);
                    for (int i = 0; i < 3; i++)
                    {
                        Vector3 from = Vector3.Cross(s_RadiusDirs[i], planeNormal).normalized;
                        DrawTwoShadedWireDisc(position, s_RadiusDirs[i], from, 180f, radius);
                    }
                }
            }
            else
            {
                Matrix4x4 invMatrix = Matrix4x4.Inverse(matrix);
                planeNormal = position - invMatrix.MultiplyPoint(Camera.current.transform.position);
                float sqrDist = planeNormal.sqrMagnitude;
                float sqrRadius = radius * radius;
                float sqrOffset = sqrRadius * sqrRadius / sqrDist;
                float insideAmount = sqrOffset / sqrRadius;

                if (insideAmount < 1f)
                {
                    float drawnRadius = Mathf.Sqrt(sqrRadius - sqrOffset);
                    frontAngle = Mathf.Atan2(drawnRadius, Mathf.Sqrt(sqrOffset)) * Mathf.Rad2Deg;
                    if (!handlesOnly)
                        DrawWireDisc(position - sqrRadius * planeNormal / sqrDist, planeNormal, drawnRadius);
                }
                else
                {
                    frontAngle = -1000f;
                }

                if (!handlesOnly)
                {
                    for (int i = 0; i < 3; i++)
                    {
                        if (insideAmount < 1f)
                        {
                            float q = Vector3.Angle(planeNormal, s_RadiusDirs[i]);
                            q = 90f - Mathf.Min(q, 180f - q);
                            float f = Mathf.Tan(q * Mathf.Deg2Rad);
                            float g = Mathf.Sqrt(sqrOffset + f * f * sqrOffset) / radius;
                            if (g < 1f)
                            {
                                float e = Mathf.Asin(g) * Mathf.Rad2Deg;
                                Vector3 from = Vector3.Cross(s_RadiusDirs[i], planeNormal).normalized;
                                from = Quaternion.AngleAxis(e, s_RadiusDirs[i]) * from;
                                DrawTwoShadedWireDisc(position, s_RadiusDirs[i], from, (90f - e) * 2f, radius);
                            }
                            else
                            {
                                DrawTwoShadedWireDisc(position, s_RadiusDirs[i], radius);
                            }
                        }
                        else
                        {
                            DrawTwoShadedWireDisc(position, s_RadiusDirs[i], radius);
                        }
                    }
                }
            }

            Color origCol = color;
            try
            {
                for (int i = 0; i < 6; i++)
                {
                    int id = GUIUtility.GetControlID(s_RadiusHandleHash, FocusType.Passive);
                    float angle = Vector3.Angle(s_RadiusDirs[i], -planeNormal);
                    if ((angle > 5f && angle < 175f) || GUIUtility.hotControl == id)
                    {
                        Color col = origCol;
                        col.a = angle > frontAngle + 5f
                            ? Mathf.Clamp01(backfaceAlphaMultiplier * origCol.a * 2f)
                            : Mathf.Clamp01(origCol.a * 2f);
                        color = ToActiveColorSpace(col);

                        Vector3 pos = position + radius * s_RadiusDirs[i];
                        bool prevChanged = GUI.changed;
                        GUI.changed = false;
                        pos = Slider1D.Do(id, pos, s_RadiusDirs[i], HandleUtility.GetHandleSize(pos) * 0.03f, DotHandleCap, 0f);
                        if (GUI.changed)
                            radius = Vector3.Distance(pos, position);
                        GUI.changed |= prevChanged;
                    }
                }
            }
            finally { color = origCol; }
            return radius;
        }

        // ------------------------------------------------------------ Composite Handles (Position, Rotation, Scale, Transform)

        readonly struct PosIds
        {
            public readonly int x, y, z, xy, yz, xz, xyz;
            public PosIds(int x, int y, int z, int xy, int xz, int yz, int xyz)
            {
                this.x = x; this.y = y; this.z = z;
                this.xy = xy; this.yz = yz; this.xz = xz; this.xyz = xyz;
            }
            public static PosIds Default => new PosIds(
                GUIUtility.GetControlID(s_xAxisMoveHandleHash, FocusType.Passive),
                GUIUtility.GetControlID(s_yAxisMoveHandleHash, FocusType.Passive),
                GUIUtility.GetControlID(s_zAxisMoveHandleHash, FocusType.Passive),
                GUIUtility.GetControlID(s_xyAxisMoveHandleHash, FocusType.Passive),
                GUIUtility.GetControlID(s_xzAxisMoveHandleHash, FocusType.Passive),
                GUIUtility.GetControlID(s_yzAxisMoveHandleHash, FocusType.Passive),
                GUIUtility.GetControlID(s_FreeMoveHandleHash, FocusType.Passive));
            public int this[int index] => index switch
            {
                0 => x, 1 => y, 2 => z, 3 => xy, 4 => yz, 5 => xz, 6 => xyz, _ => -1
            };
            public bool Has(int id) => x == id || y == id || z == id || xy == id || yz == id || xz == id || xyz == id;
        }

        [Flags]
        enum PosMask
        {
            None = 0,
            X = 1 << 0, Y = 1 << 1, Z = 1 << 2,
            XY = 1 << 3, YZ = 1 << 4, XZ = 1 << 5,
            XYZ = 1 << 6,
            All = ~None,
        }

        enum HandleOrientation { Signed, Camera }

        readonly struct PosParam
        {
            public static readonly PosParam DefaultHandle = new PosParam(
                PosMask.X | PosMask.Y | PosMask.Z | PosMask.XY | PosMask.XZ | PosMask.YZ,
                Vector3.zero, Vector3.one, Vector3.zero, Vector3.one * 0.25f,
                HandleOrientation.Signed, HandleOrientation.Camera);
            public static readonly PosParam DefaultFreeMoveHandle = new PosParam(
                PosMask.X | PosMask.Y | PosMask.Z | PosMask.XYZ,
                Vector3.zero, Vector3.one, Vector3.zero, Vector3.one * 0.25f,
                HandleOrientation.Signed, HandleOrientation.Signed);

            public readonly Vector3 axisOffset, axisSize, planeOffset, planeSize;
            public readonly PosMask handles;
            public readonly HandleOrientation axesOrientation, planeOrientation;

            public PosParam(PosMask handles, Vector3 axisOffset, Vector3 axisSize, Vector3 planeOffset, Vector3 planeSize, HandleOrientation axesOrientation, HandleOrientation planeOrientation)
            {
                this.handles = handles;
                this.axisOffset = axisOffset;
                this.axisSize = axisSize;
                this.planeOffset = planeOffset;
                this.planeSize = planeSize;
                this.axesOrientation = axesOrientation;
                this.planeOrientation = planeOrientation;
            }

            public bool ShouldShow(int axis) => (handles & (PosMask)(1 << axis)) != 0;
            public bool ShouldShow(PosMask handle) => (handles & handle) != 0;
            public PosParam Without(PosMask remove) => new PosParam(handles & ~remove, axisOffset, axisSize, planeOffset, planeSize, axesOrientation, planeOrientation);
        }

        readonly struct RotIds : IEquatable<RotIds>
        {
            public readonly int x, y, z, cameraAxis, xyz;
            public RotIds(int x, int y, int z, int cameraAxis, int xyz)
            {
                this.x = x; this.y = y; this.z = z; this.cameraAxis = cameraAxis; this.xyz = xyz;
            }
            public static RotIds Default => new RotIds(
                GUIUtility.GetControlID(s_xRotateHandleHash, FocusType.Passive),
                GUIUtility.GetControlID(s_yRotateHandleHash, FocusType.Passive),
                GUIUtility.GetControlID(s_zRotateHandleHash, FocusType.Passive),
                GUIUtility.GetControlID(s_cameraAxisRotateHandleHash, FocusType.Passive),
                GUIUtility.GetControlID(s_xyzRotateHandleHash, FocusType.Passive));
            public int this[int index] => index switch
            {
                0 => x, 1 => y, 2 => z, 3 => cameraAxis, 4 => xyz, _ => -1
            };
            public bool Has(int id) => x == id || y == id || z == id || cameraAxis == id || xyz == id;
            public bool Equals(RotIds other) => x == other.x && y == other.y && z == other.z && cameraAxis == other.cameraAxis && xyz == other.xyz;
            public override bool Equals(object obj) => obj is RotIds o && Equals(o);
            public override int GetHashCode() => x ^ y ^ z ^ cameraAxis ^ xyz;
        }

        [Flags]
        enum RotMask
        {
            None = 0,
            X = 1 << 0, Y = 1 << 1, Z = 1 << 2,
            CameraAxis = 1 << 3, XYZ = 1 << 4,
            All = ~None,
        }

        readonly struct RotParam
        {
            public static readonly RotParam Default = new RotParam(RotMask.All, Vector3.one, 1f, 1.1f, true, true);
            public readonly Vector3 axisSize;
            public readonly float xyzSize, cameraAxisSize;
            public readonly RotMask handles;
            public readonly bool enableRayDrag, displayXYZCircle;

            public RotParam(RotMask handles, Vector3 axisSize, float xyzSize, float cameraAxisSize, bool enableRayDrag, bool displayXYZCircle)
            {
                this.handles = handles;
                this.axisSize = axisSize;
                this.xyzSize = xyzSize;
                this.cameraAxisSize = cameraAxisSize;
                this.enableRayDrag = enableRayDrag;
                this.displayXYZCircle = displayXYZCircle;
            }

            public bool ShouldShow(int axis) => (handles & (RotMask)(1 << axis)) != 0;
            public bool ShouldShow(RotMask handle) => (handles & handle) != 0;
            public RotParam Without(RotMask remove) => new RotParam(handles & ~remove, axisSize, xyzSize, cameraAxisSize, enableRayDrag, displayXYZCircle);
        }

        readonly struct ScaleIds
        {
            public readonly int x, y, z, xyz;
            public ScaleIds(int x, int y, int z, int xyz)
            {
                this.x = x; this.y = y; this.z = z; this.xyz = xyz;
            }
            public static ScaleIds Default => new ScaleIds(
                GUIUtility.GetControlID(s_xScaleHandleHash, FocusType.Passive),
                GUIUtility.GetControlID(s_yScaleHandleHash, FocusType.Passive),
                GUIUtility.GetControlID(s_zScaleHandleHash, FocusType.Passive),
                GUIUtility.GetControlID(s_xyzScaleHandleHash, FocusType.Passive));
            public int this[int index] => index switch
            {
                0 => x, 1 => y, 2 => z, 3 => xyz, _ => -1
            };
            public bool Has(int id) => x == id || y == id || z == id || xyz == id;
        }

        [Flags]
        enum ScaleMask
        {
            None = 0,
            X = 1 << 0, Y = 1 << 1, Z = 1 << 2,
            XYZ = 1 << 3,
            All = ~None,
        }

        readonly struct ScaleParam
        {
            public static readonly ScaleParam Default = new ScaleParam(ScaleMask.All, Vector3.zero, Vector3.one, Vector3.one, 1f, HandleOrientation.Signed);
            public readonly Vector3 axisOffset, axisSize, axisLineScale;
            public readonly float xyzSize;
            public readonly ScaleMask handles;
            public readonly HandleOrientation orientation;

            public ScaleParam(ScaleMask handles, Vector3 axisOffset, Vector3 axisSize, Vector3 axisLineScale, float xyzSize, HandleOrientation orientation)
            {
                this.handles = handles;
                this.axisOffset = axisOffset;
                this.axisSize = axisSize;
                this.axisLineScale = axisLineScale;
                this.xyzSize = xyzSize;
                this.orientation = orientation;
            }

            public bool ShouldShow(int axis) => (handles & (ScaleMask)(1 << axis)) != 0;
            public bool ShouldShow(ScaleMask handle) => (handles & handle) != 0;
            public ScaleParam Without(ScaleMask remove) => new ScaleParam(handles & ~remove, axisOffset, axisSize, axisLineScale, xyzSize, orientation);
        }

        static readonly int s_TransformTranslationXHash = "TransformTranslationXHash".GetHashCode();
        static readonly int s_TransformTranslationYHash = "TransformTranslationYHash".GetHashCode();
        static readonly int s_TransformTranslationZHash = "TransformTranslationZHash".GetHashCode();
        static readonly int s_TransformTranslationXYHash = "TransformTranslationXYHash".GetHashCode();
        static readonly int s_TransformTranslationXZHash = "TransformTranslationXZHash".GetHashCode();
        static readonly int s_TransformTranslationYZHash = "TransformTranslationYZHash".GetHashCode();
        static readonly int s_TransformTranslationXYZHash = "TransformTranslationXYZHash".GetHashCode();
        static readonly int s_TransformRotationXHash = "TransformRotationXHash".GetHashCode();
        static readonly int s_TransformRotationYHash = "TransformRotationYHash".GetHashCode();
        static readonly int s_TransformRotationZHash = "TransformRotationZHash".GetHashCode();
        static readonly int s_TransformRotationCameraAxisHash = "TransformRotationCameraAxisHash".GetHashCode();
        static readonly int s_TransformRotationXYZHash = "TransformRotationXYZHash".GetHashCode();
        static readonly int s_TransformScaleXHash = "TransformScaleXHash".GetHashCode();
        static readonly int s_TransformScaleYHash = "TransformScaleYHash".GetHashCode();
        static readonly int s_TransformScaleZHash = "TransformScaleZHash".GetHashCode();
        static readonly int s_TransformScaleXYZHash = "TransformScaleXYZHash".GetHashCode();

        readonly struct TransformIds
        {
            public readonly PosIds position;
            public readonly RotIds rotation;
            public readonly ScaleIds scale;

            public TransformIds(PosIds position, RotIds rotation, ScaleIds scale)
            {
                this.position = position; this.rotation = rotation; this.scale = scale;
            }

            public static TransformIds Default => new TransformIds(
                new PosIds(
                    GUIUtility.GetControlID(s_TransformTranslationXHash, FocusType.Passive),
                    GUIUtility.GetControlID(s_TransformTranslationYHash, FocusType.Passive),
                    GUIUtility.GetControlID(s_TransformTranslationZHash, FocusType.Passive),
                    GUIUtility.GetControlID(s_TransformTranslationXYHash, FocusType.Passive),
                    GUIUtility.GetControlID(s_TransformTranslationXZHash, FocusType.Passive),
                    GUIUtility.GetControlID(s_TransformTranslationYZHash, FocusType.Passive),
                    GUIUtility.GetControlID(s_TransformTranslationXYZHash, FocusType.Passive)),
                new RotIds(
                    GUIUtility.GetControlID(s_TransformRotationXHash, FocusType.Passive),
                    GUIUtility.GetControlID(s_TransformRotationYHash, FocusType.Passive),
                    GUIUtility.GetControlID(s_TransformRotationZHash, FocusType.Passive),
                    GUIUtility.GetControlID(s_TransformRotationCameraAxisHash, FocusType.Passive),
                    GUIUtility.GetControlID(s_TransformRotationXYZHash, FocusType.Passive)),
                new ScaleIds(
                    GUIUtility.GetControlID(s_TransformScaleXHash, FocusType.Passive),
                    GUIUtility.GetControlID(s_TransformScaleYHash, FocusType.Passive),
                    GUIUtility.GetControlID(s_TransformScaleZHash, FocusType.Passive),
                    GUIUtility.GetControlID(s_TransformScaleXYZHash, FocusType.Passive)));

            public bool Has(int id) => position.Has(id) || rotation.Has(id) || scale.Has(id);
        }

        readonly struct TransformParam
        {
            public readonly PosParam position, cameraAlignedPosition, localPosition, vertexSnappingPosition;
            public readonly RotParam rotation, cameraAlignedRotation, localRotation, vertexSnappingRotation;
            public readonly ScaleParam scale, cameraAlignedScale, localScale, vertexSnappingScale;

            public TransformParam(
                PosParam position, RotParam rotation, ScaleParam scale,
                PosParam cameraAlignedPosition, RotParam cameraAlignedRotation, ScaleParam cameraAlignedScale,
                PosParam localPosition, RotParam localRotation, ScaleParam localScale,
                PosParam vertexSnappingPosition, RotParam vertexSnappingRotation, ScaleParam vertexSnappingScale)
            {
                this.position = position; this.rotation = rotation; this.scale = scale;
                this.cameraAlignedPosition = cameraAlignedPosition; this.cameraAlignedRotation = cameraAlignedRotation; this.cameraAlignedScale = cameraAlignedScale;
                this.localPosition = localPosition; this.localRotation = localRotation; this.localScale = localScale;
                this.vertexSnappingPosition = vertexSnappingPosition; this.vertexSnappingRotation = vertexSnappingRotation; this.vertexSnappingScale = vertexSnappingScale;
            }

            public static readonly TransformParam Default = new TransformParam(
                new PosParam(PosMask.X | PosMask.Y | PosMask.Z | PosMask.XY | PosMask.XZ | PosMask.YZ, Vector3.one * 0.15f, Vector3.one, Vector3.zero, Vector3.one * 0.375f, HandleOrientation.Signed, HandleOrientation.Camera),
                new RotParam(RotMask.X | RotMask.Y | RotMask.Z | RotMask.CameraAxis | RotMask.XYZ, Vector3.one * 1.4f, 1.4f, 1.5f, false, true),
                new ScaleParam(ScaleMask.XYZ, Vector3.zero, Vector3.one, Vector3.one, 1f, HandleOrientation.Signed),
                new PosParam(PosMask.X | PosMask.Y | PosMask.XY, Vector3.one * 0.15f, Vector3.one, Vector3.zero, Vector3.one * 0.375f, HandleOrientation.Signed, HandleOrientation.Signed),
                new RotParam(RotMask.Z | RotMask.XYZ, Vector3.one * 1.4f, 1.4f, 1.5f, false, false),
                new ScaleParam(ScaleMask.XYZ, Vector3.zero, Vector3.one, Vector3.one, 1f, HandleOrientation.Signed),
                new PosParam(PosMask.X | PosMask.Y | PosMask.Z | PosMask.XY | PosMask.XZ | PosMask.YZ, Vector3.one * 0.15f, Vector3.one, Vector3.zero, Vector3.one * 0.375f, HandleOrientation.Signed, HandleOrientation.Camera),
                new RotParam(RotMask.X | RotMask.Y | RotMask.Z | RotMask.CameraAxis | RotMask.XYZ, Vector3.one * 1.4f, 1.4f, 1.5f, false, true),
                new ScaleParam(ScaleMask.XYZ | ScaleMask.X | ScaleMask.Y | ScaleMask.Z, Vector3.one * 1.5f, Vector3.one, Vector3.one * 0.25f, 1f, HandleOrientation.Signed),
                new PosParam(PosMask.X | PosMask.Y | PosMask.Z | PosMask.XYZ, Vector3.one * 0.15f, Vector3.one, Vector3.zero, Vector3.one * 0.375f, HandleOrientation.Signed, HandleOrientation.Signed),
                new RotParam(RotMask.None, Vector3.one * 1.4f, 1.4f, 1.5f, false, true),
                new ScaleParam(ScaleMask.None, Vector3.one * 1.5f, Vector3.one, Vector3.one * 0.25f, 1f, HandleOrientation.Signed));

            public TransformParam Without(PosMask remove) => new TransformParam(
                position.Without(remove), rotation, scale,
                cameraAlignedPosition.Without(remove), cameraAlignedRotation, cameraAlignedScale,
                localPosition.Without(remove), localRotation, localScale,
                vertexSnappingPosition.Without(remove), vertexSnappingRotation, vertexSnappingScale);

            public TransformParam Without(RotMask remove) => new TransformParam(
                position, rotation.Without(remove), scale,
                cameraAlignedPosition, cameraAlignedRotation.Without(remove), cameraAlignedScale,
                localPosition, localRotation.Without(remove), localScale,
                vertexSnappingPosition, vertexSnappingRotation.Without(remove), vertexSnappingScale);

            public TransformParam Without(ScaleMask remove) => new TransformParam(
                position, rotation, scale.Without(remove),
                cameraAlignedPosition, cameraAlignedRotation, cameraAlignedScale.Without(remove),
                localPosition, localRotation, localScale.Without(remove),
                vertexSnappingPosition, vertexSnappingRotation, vertexSnappingScale.Without(remove));
        }

        static readonly Vector3[] s_PlanarVerts = new Vector3[4];
        const float kFreeMoveHandleSizeFactor = 0.15f;
        static bool s_FreeMoveMode;
        static Vector3 s_PlanarHandlesOctant = Vector3.one;
        static Vector3 s_DoPositionHandle_AxisHandlesOctant = Vector3.one;
        static Vector3 s_DoPositionHandle_ArrowCapConeOffset = Vector3.zero;
        static bool CurrentlyDragging => GUIUtility.hotControl != 0;

        static readonly float[] s_DoPositionHandle_CameraViewLerp = new float[6];
        static readonly string[] s_DoPositionHandle_AxisNames = { "xAxis", "yAxis", "zAxis" };
        static readonly int[] s_DoPositionHandle_NextIndex = { 1, 2, 0 };
        static readonly int[] s_DoPositionHandle_PrevIndex = { 2, 0, 1 };
        static readonly int[] s_DoPositionHandle_PrevPlaneIndex = { 5, 3, 4 };
        static readonly int[] s_DoPositionHandle_AxisDrawOrder = { 0, 1, 2 };

        static Vector3 s_DoScaleHandle_AxisHandlesOctant = Vector3.one;
        static readonly int[] s_DoScaleHandle_AxisDrawOrder = { 0, 1, 2 };
        static float s_ScaleCurrentMultiplier = 1f;
        static Vector3 s_ScaleInitialScale = Vector3.one;

        static bool s_TransformHotInCameraAlignedMode;
        static readonly Dictionary<RotIds, Quaternion> s_TransformHandle_InitialRotation = new Dictionary<RotIds, Quaternion>();

        static void DoPositionHandle_ArrowCap(int controlId, Vector3 position, Quaternion rotation, float size, EventType eventType)
        {
            ArrowHandleCap(controlId, position, rotation, size, eventType, s_DoPositionHandle_ArrowCapConeOffset);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 DoPositionHandle(Vector3 position, Quaternion rotation)
        {
            if (!ManipMeasured(nameof(DoPositionHandle))) return default;
            var ids = PosIds.Default;
            EditorGUI.RequireGUI();
            Event evt = Event.current;
            switch (evt.type)
            {
                case EventType.KeyDown:
                    if (evt.keyCode == Tools.vertexDraggingShortcutEvent.keyCode
                        && evt.modifiers == Tools.vertexDraggingShortcutEvent.modifiers
                        && !CurrentlyDragging)
                        s_FreeMoveMode = true;
                    break;
                case EventType.KeyUp:
                    position = DoPositionHandleCore(ids, position, rotation, PosParam.DefaultHandle);
                    if (evt.keyCode == Tools.vertexDraggingShortcutEvent.keyCode
                        && evt.modifiers == Tools.vertexDraggingShortcutEvent.modifiers
                        && !evt.shift && !CurrentlyDragging)
                        s_FreeMoveMode = false;
                    return position;
                case EventType.Layout:
                    if (Tools.vertexDragging && !s_FreeMoveMode)
                        s_FreeMoveMode = true;
                    if (!CurrentlyDragging && !Tools.vertexDragging)
                        s_FreeMoveMode = evt.shift;
                    break;
            }
            var param = s_FreeMoveMode ? PosParam.DefaultFreeMoveHandle : PosParam.DefaultHandle;
            return DoPositionHandleCore(ids, position, rotation, param);
        }

        static Vector3 DoPositionHandleCore(PosIds ids, Vector3 position, Quaternion rotation, PosParam param)
        {
            Color temp = color;
            try
            {
                bool isDisabled = !GUI.enabled;

                Vector3 handlePosition = matrix.MultiplyPoint3x4(position);
                Matrix4x4 drawToWorld = matrix * Matrix4x4.TRS(position, rotation, Vector3.one);
                Matrix4x4 invDrawToWorld = drawToWorld.inverse;
                Vector3 viewVectorDrawSpace = GetCameraViewFrom(handlePosition, invDrawToWorld);

                float size = HandleUtility.GetHandleSize(position);

                for (int i = 0; i < 3; ++i)
                    s_DoPositionHandle_CameraViewLerp[i] = ids[i] == GUIUtility.hotControl ? 0f : GetCameraViewLerpForWorldAxis(viewVectorDrawSpace, s_AxisVector[i]);
                for (int i = 0; i < 3; ++i)
                    s_DoPositionHandle_CameraViewLerp[3 + i] = Mathf.Max(s_DoPositionHandle_CameraViewLerp[i], s_DoPositionHandle_CameraViewLerp[(i + 1) % 3]);

                bool isHot = ids.Has(GUIUtility.hotControl);
                Vector3 axisOffset = isHot ? Vector3.zero : param.axisOffset;
                Vector3 planeOffset = isHot ? Vector3.zero : param.planeOffset;

                Vector3 planeSize = isHot ? param.planeSize + param.planeOffset : param.planeSize;
                for (int i = 0; i < 3; ++i)
                {
                    if (!param.ShouldShow(3 + i) || isHot && ids[3 + i] != GUIUtility.hotControl)
                        continue;

                    float cameraLerp = isHot ? 0f : s_DoPositionHandle_CameraViewLerp[3 + i];
                    if (cameraLerp <= kCameraViewThreshold)
                    {
                        Vector3 offset = planeOffset * size;
                        offset[s_DoPositionHandle_PrevIndex[i]] = 0f;
                        float planarSize = Mathf.Max(planeSize[i], planeSize[s_DoPositionHandle_NextIndex[i]]);
                        position = DoPlanarHandle(ids[3 + i], i, position, offset, rotation, size * planarSize, cameraLerp, viewVectorDrawSpace, param.planeOrientation);
                    }
                }

                CalcDrawOrder(viewVectorDrawSpace, s_DoPositionHandle_AxisDrawOrder);
                for (int ii = 0; ii < 3; ++ii)
                {
                    int i = s_DoPositionHandle_AxisDrawOrder[ii];
                    if (!param.ShouldShow(i))
                        continue;

                    if (!CurrentlyDragging)
                    {
                        s_DoPositionHandle_AxisHandlesOctant[i] = param.axesOrientation == HandleOrientation.Camera
                            ? (viewVectorDrawSpace[i] > 0.01f ? -1f : 1f)
                            : 1f;
                    }

                    bool isThisAxisHot = isHot && ids[i] == GUIUtility.hotControl;
                    Color axisColor = GetColorByAxis(i);
                    color = isDisabled ? Color.Lerp(axisColor, staticColor, staticBlend) : axisColor;
                    GUI.SetNextControlName(s_DoPositionHandle_AxisNames[i]);

                    float cameraLerp = isThisAxisHot ? 0f : s_DoPositionHandle_CameraViewLerp[i];
                    if (cameraLerp <= kCameraViewThreshold)
                    {
                        color = GetFadedAxisColor(color, cameraLerp, ids[i]);
                        Vector3 axisVector = s_AxisVector[i];
                        Vector3 dir = rotation * axisVector;
                        Vector3 offset = dir * (axisOffset[i] * size);

                        dir *= s_DoPositionHandle_AxisHandlesOctant[i];
                        offset *= s_DoPositionHandle_AxisHandlesOctant[i];

                        if (isHot && !isThisAxisHot)
                            color = s_DisabledHandleColor;
                        if (isHot && (ids[s_DoPositionHandle_PrevPlaneIndex[i]] == GUIUtility.hotControl || ids[i + 3] == GUIUtility.hotControl))
                            color = selectedColor;

                        color = ToActiveColorSpace(color);

                        s_DoPositionHandle_ArrowCapConeOffset = isHot
                            ? rotation * Vector3.Scale(Vector3.Scale(axisVector, param.axisOffset), s_DoPositionHandle_AxisHandlesOctant)
                            : Vector3.zero;

                        position = Slider(ids[i], position, offset, dir, size * param.axisSize[i], DoPositionHandle_ArrowCap, GridSnapping.active ? 0f : EditorSnapSettings.move[i]);
                    }
                }

                NotifyVertexSnappingMouseMove(ids.xyz);
                if (param.ShouldShow(PosMask.XYZ) && (ids.xyz == GUIUtility.hotControl || !isHot))
                {
                    color = ToActiveColorSpace(centerColor);
                    GUI.SetNextControlName("FreeMoveAxis");
                    position = FreeMoveHandle(ids.xyz, position, size * kFreeMoveHandleSizeFactor, GridSnapping.active ? Vector3.zero : EditorSnapSettings.move, RectangleHandleCap);
                }

                if (GridSnapping.active)
                    position = GridSnapping.Snap(position);

                return position;
            }
            finally { color = temp; }
        }

        static Vector3 DoPlanarHandle(
            int id,
            int planePrimaryAxis,
            Vector3 position,
            Vector3 offset,
            Quaternion rotation,
            float handleSize,
            float cameraLerp,
            Vector3 viewVectorDrawSpace,
            HandleOrientation orientation)
        {
            int axis1Index = planePrimaryAxis;
            int axis2Index = (axis1Index + 1) % 3;
            int axisNormalIndex = (axis1Index + 2) % 3;

            Color prevColor = color;
            try
            {
                bool isDisabled = !GUI.enabled;
                color = isDisabled ? staticColor : GetColorByAxis(axisNormalIndex);
                color = GetFadedAxisColor(color, cameraLerp, id);

                float faceOpacity;
                if (GUIUtility.hotControl == id)
                {
                    color = selectedColor;
                    faceOpacity = 0.8f;
                }
                else if (IsHovering(id, Event.current))
                {
                    faceOpacity = 0.4f;
                }
                else
                {
                    faceOpacity = 0.1f;
                }
                color = ToActiveColorSpace(color);

                if (!CurrentlyDragging)
                {
                    if (orientation == HandleOrientation.Camera)
                    {
                        s_PlanarHandlesOctant[axis1Index] = viewVectorDrawSpace[axis1Index] > 0.01f ? -1f : 1f;
                        s_PlanarHandlesOctant[axis2Index] = viewVectorDrawSpace[axis2Index] > 0.01f ? -1f : 1f;
                    }
                    else
                    {
                        s_PlanarHandlesOctant[axis1Index] = 1f;
                        s_PlanarHandlesOctant[axis2Index] = 1f;
                    }
                }

                Vector3 handleOffset = s_PlanarHandlesOctant;
                handleOffset[axisNormalIndex] = 0f;
                Vector3 positionOffset = rotation * Vector3.Scale(offset, handleOffset);
                handleOffset = rotation * (handleOffset * (handleSize * 0.5f));

                Vector3 axis1 = rotation * s_AxisVector[axis1Index];
                Vector3 axis2 = rotation * s_AxisVector[axis2Index];
                Vector3 axisNormal = rotation * s_AxisVector[axisNormalIndex];

                s_PlanarVerts[0] = position + positionOffset + handleOffset + (axis1 + axis2) * (handleSize * 0.5f);
                s_PlanarVerts[1] = position + positionOffset + handleOffset + (-axis1 + axis2) * (handleSize * 0.5f);
                s_PlanarVerts[2] = position + positionOffset + handleOffset + (-axis1 - axis2) * (handleSize * 0.5f);
                s_PlanarVerts[3] = position + positionOffset + handleOffset + (axis1 - axis2) * (handleSize * 0.5f);
                Color faceColor = new Color(color.r, color.g, color.b, color.a * faceOpacity);
                DrawSolidRectangleWithOutline(s_PlanarVerts, faceColor, Color.clear);

                position = Slider2D(id,
                    position,
                    handleOffset + positionOffset,
                    axisNormal,
                    axis1, axis2,
                    handleSize * 0.5f,
                    RectangleHandleCap,
                    GridSnapping.active ? Vector2.zero : new Vector2(EditorSnapSettings.move[axis1Index], EditorSnapSettings.move[axis2Index]),
                    false);
                return position;
            }
            finally { color = prevColor; }
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Quaternion RotationHandle(Quaternion rotation, Vector3 position)
        {
            if (!ManipMeasured(nameof(RotationHandle))) return default;
            return DoRotationHandle(rotation, position);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Quaternion DoRotationHandle(Quaternion rotation, Vector3 position)
        {
            if (!ManipMeasured(nameof(DoRotationHandle))) return default;
            var ids = RotIds.Default;
            return DoRotationHandleCore(ids, rotation, position, RotParam.Default);
        }

        static Quaternion DoRotationHandleCore(RotIds ids, Quaternion rotation, Vector3 position, RotParam param)
        {
            EditorGUI.RequireGUI();
            Event evt = Event.current;
            Vector3 camForward = inverseMatrix.MultiplyVector(Camera.current != null ? Camera.current.transform.forward : Vector3.forward);

            float size = HandleUtility.GetHandleSize(position);
            Color temp = color;
            try
            {
                bool isDisabled = !GUI.enabled;
                bool isHot = ids.Has(GUIUtility.hotControl);

                NotifyVertexSnappingMouseMove(ids.xyz);

                // Free rotation first so it has lowest pick priority
                if (!isDisabled
                    && param.ShouldShow(RotMask.XYZ)
                    && (ids.xyz == GUIUtility.hotControl || !isHot))
                {
                    color = new Color(0f, 0f, 0f, 0.3f);
                    rotation = FreeRotate.Do(ids.xyz, rotation, position, size * param.xyzSize, param.displayXYZCircle);
                }

                for (int i = 0; i < 3; ++i)
                {
                    if (!param.ShouldShow(i))
                        continue;

                    Color axisColor = GetColorByAxis(i);
                    color = isDisabled ? Color.Lerp(axisColor, staticColor, staticBlend) : axisColor;
                    color = ToActiveColorSpace(color);
                    float radius = size * param.axisSize[i];
                    rotation = UnityEditorInternal.Disc.Do(ids[i], rotation, position, rotation * s_AxisVector[i], radius, true, EditorSnapSettings.rotate, param.enableRayDrag, true, k_RotationPieColor);
                }

                if (isHot && evt.type == EventType.Repaint)
                {
                    color = ToActiveColorSpace(s_DisabledHandleColor);
                    DrawWireDisc(position, camForward, size * param.axisSize[0], lineThickness);
                }

                if (!isDisabled
                    && param.ShouldShow(RotMask.CameraAxis)
                    && (ids.cameraAxis == GUIUtility.hotControl || !isHot))
                {
                    color = ToActiveColorSpace(centerColor);
                    rotation = UnityEditorInternal.Disc.Do(ids.cameraAxis, rotation, position, camForward, size * param.cameraAxisSize, false, 0f, param.enableRayDrag, true, k_RotationPieColor);
                }

                return rotation;
            }
            finally { color = temp; }
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 ScaleHandle(Vector3 scale, Vector3 position, Quaternion rotation)
        {
            if (!ManipMeasured(nameof(ScaleHandle))) return default;
            return ScaleHandle(scale, position, rotation, HandleUtility.GetHandleSize(position));
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 ScaleHandle(Vector3 scale, Vector3 position, Quaternion rotation, float size)
        {
            if (!ManipMeasured(nameof(ScaleHandle))) return default;
            return DoScaleHandle(scale, position, rotation, size);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static Vector3 ScaleHandle(Vector3 scale, Vector3 position, Quaternion rotation, float size, bool isProportionalScale)
        {
            if (!ManipMeasured(nameof(ScaleHandle))) return default;
            return DoScaleHandle(scale, position, rotation, size, isProportionalScale);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 DoScaleHandle(Vector3 scale, Vector3 position, Quaternion rotation, float size)
        {
            if (!ManipMeasured(nameof(DoScaleHandle))) return default;
            return DoScaleHandle(scale, position, rotation, size, false);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static Vector3 DoScaleHandle(Vector3 scale, Vector3 position, Quaternion rotation, float size, bool isProportionalScale)
        {
            if (!ManipMeasured(nameof(DoScaleHandle))) return default;
            var ids = ScaleIds.Default;
            return DoScaleHandleCore(ids, scale, position, rotation, size, ScaleParam.Default, isProportionalScale);
        }

        static Vector3 DoScaleHandleCore(ScaleIds ids, Vector3 scale, Vector3 position, Quaternion rotation, float handleSize, ScaleParam param, bool isProportionalScale = false)
        {
            EditorGUI.RequireGUI();
            Vector3 handlePosition = matrix.MultiplyPoint3x4(position);
            Matrix4x4 drawToWorld = matrix * Matrix4x4.TRS(position, rotation, Vector3.one);
            Matrix4x4 invDrawToWorld = drawToWorld.inverse;
            Vector3 viewVectorDrawSpace = GetCameraViewFrom(handlePosition, invDrawToWorld);

            bool isDisabled = !GUI.enabled;
            bool isHot = ids.Has(GUIUtility.hotControl);

            Vector3 axisOffset = param.axisOffset;
            Vector3 axisLineScale = param.axisLineScale;
            if (isHot)
            {
                axisLineScale += axisOffset;
                axisOffset = Vector3.zero;
            }

            bool isCenterHot = ids.xyz == GUIUtility.hotControl;
            NotifyVertexSnappingMouseMove(ids.xyz);

            switch (Event.current.type)
            {
                case EventType.MouseDown:
                    s_ScaleInitialScale = scale == Vector3.zero ? Vector3.one : scale;
                    s_ScaleCurrentMultiplier = 1.0f;
                    break;
                case EventType.MouseDrag:
                    if (isProportionalScale)
                        proportionalScale = true;
                    break;
                case EventType.MouseUp:
                    proportionalScale = false;
                    break;
            }

            CalcDrawOrder(viewVectorDrawSpace, s_DoScaleHandle_AxisDrawOrder);
            for (int ii = 0; ii < 3; ++ii)
            {
                int i = s_DoScaleHandle_AxisDrawOrder[ii];
                int axisIndex = i;
                if (!param.ShouldShow(i))
                    continue;

                if (!CurrentlyDragging)
                {
                    s_DoScaleHandle_AxisHandlesOctant[i] = param.orientation == HandleOrientation.Camera
                        ? (viewVectorDrawSpace[i] > 0.01f ? -1f : 1f)
                        : 1f;
                }

                int id = ids[i];
                bool isThisAxisHot = isHot && id == GUIUtility.hotControl;

                Vector3 axisDir = s_AxisVector[i];
                Color axisColor = isProportionalScale ? (Color)constrainProportionsScaleHandleColor : GetColorByAxis(i);
                float offset = axisOffset[i];
                float cameraLerp = id == GUIUtility.hotControl ? 0f : GetCameraViewLerpForWorldAxis(viewVectorDrawSpace, axisDir);
                cameraLerp = isHot ? 0f : cameraLerp;
                color = isDisabled ? Color.Lerp(axisColor, staticColor, staticBlend) : axisColor;

                axisDir *= s_DoScaleHandle_AxisHandlesOctant[i];

                if (cameraLerp <= kCameraViewThreshold)
                {
                    color = GetFadedAxisColor(color, cameraLerp, id);
                    if (isHot && !isThisAxisHot)
                        color = isProportionalScale ? selectedColor : s_DisabledHandleColor;
                    if (isCenterHot)
                        color = selectedColor;
                    color = ToActiveColorSpace(color);

                    if (isProportionalScale)
                        axisIndex = 0;

                    scale = SliderScale.DoAxis(
                        id,
                        scale,
                        axisIndex,
                        position,
                        rotation * axisDir,
                        rotation,
                        handleSize * param.axisSize[axisIndex],
                        EditorSnapSettings.scale,
                        offset,
                        axisLineScale[axisIndex],
                        s_ScaleInitialScale,
                        isProportionalScale);
                }
            }

            if (param.ShouldShow(ScaleMask.XYZ) && (ids.xyz == GUIUtility.hotControl || !isHot))
            {
                color = isProportionalScale ? (Color)constrainProportionsScaleHandleColor : ToActiveColorSpace(centerColor);
                if (isDisabled)
                    color = Color.Lerp(color, staticColor, staticBlend);
                proportionalScale = false;
                EditorGUI.BeginChangeCheck();
                s_ScaleCurrentMultiplier = ScaleValueHandle(ids.xyz, s_ScaleCurrentMultiplier, position, rotation, handleSize * param.xyzSize, CubeHandleCap, EditorSnapSettings.scale);
                if (EditorGUI.EndChangeCheck())
                    scale = s_ScaleInitialScale * s_ScaleCurrentMultiplier;
            }

            return scale;
        }

        static void TransformHandleCore(TransformIds ids, ref Vector3 position, ref Quaternion rotation, ref Vector3 scale, TransformParam param)
        {
            EditorGUI.RequireGUI();
            Quaternion workingRotation = rotation;
            PosParam pParam = param.position;
            RotParam rParam = param.rotation;
            ScaleParam sParam = param.scale;

            bool isHot = ids.Has(GUIUtility.hotControl);
            bool cameraAligned = (isHot && s_TransformHotInCameraAlignedMode) || (!isHot && Event.current.shift);
            if (Tools.vertexDragging)
            {
                pParam = param.vertexSnappingPosition;
                rParam = param.vertexSnappingRotation;
                sParam = param.vertexSnappingScale;
            }
            else if (cameraAligned)
            {
                workingRotation = Camera.current.transform.rotation;
                pParam = param.cameraAlignedPosition;
                rParam = param.cameraAlignedRotation;
                sParam = param.cameraAlignedScale;
            }
            else if (Tools.pivotRotation == PivotRotation.Local)
            {
                pParam = param.localPosition;
                rParam = param.localRotation;
                sParam = param.localScale;
            }

            if (isHot)
            {
                if (ids.position.Has(GUIUtility.hotControl))
                {
                    position = DoPositionHandleCore(ids.position, position, workingRotation, pParam);
                }
                else if (ids.rotation.Has(GUIUtility.hotControl))
                {
                    Quaternion endRotation = DoRotationHandleCore(ids.rotation, workingRotation, position, rParam);
                    if (cameraAligned)
                    {
                        if (!s_TransformHandle_InitialRotation.ContainsKey(ids.rotation))
                            s_TransformHandle_InitialRotation[ids.rotation] = rotation;

                        Quaternion initialRotation = ids.rotation.xyz != GUIUtility.hotControl
                            ? s_TransformHandle_InitialRotation[ids.rotation]
                            : rotation;
                        Quaternion delta = endRotation * Quaternion.Inverse(workingRotation);
                        delta.ToAngleAxis(out float angle, out Vector3 axis);
                        rotation = Quaternion.AngleAxis(angle, axis) * initialRotation;
                    }
                    else
                    {
                        rotation = endRotation;
                    }
                }
                else if (ids.scale.Has(GUIUtility.hotControl))
                {
                    scale = DoScaleHandleCore(ids.scale, scale, position, workingRotation, HandleUtility.GetHandleSize(position), sParam);
                }
            }
            else
            {
                s_TransformHandle_InitialRotation.Remove(ids.rotation);
                DoRotationHandleCore(ids.rotation, workingRotation, position, rParam);
                DoPositionHandleCore(ids.position, position, workingRotation, pParam);
                DoScaleHandleCore(ids.scale, scale, position, workingRotation, HandleUtility.GetHandleSize(position), sParam);
            }

            bool nowIsHot = ids.Has(GUIUtility.hotControl);
            if (nowIsHot && !isHot && cameraAligned)
                s_TransformHotInCameraAlignedMode = true;
            else if (s_TransformHotInCameraAlignedMode && (!isHot || !nowIsHot))
                s_TransformHotInCameraAlignedMode = false;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static void TransformHandle(ref Vector3 position, ref Quaternion rotation, ref Vector3 scale)
        {
            if (!ManipMeasured(nameof(TransformHandle))) return;
            TransformHandleCore(TransformIds.Default, ref position, ref rotation, ref scale, TransformParam.Default);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static void TransformHandle(ref Vector3 position, Quaternion rotation, ref Vector3 scale)
        {
            if (!ManipMeasured(nameof(TransformHandle))) return;
            TransformHandleCore(TransformIds.Default, ref position, ref rotation, ref scale,
                TransformParam.Default.Without(RotMask.All));
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static void TransformHandle(Vector3 position, ref Quaternion rotation, ref Vector3 scale)
        {
            if (!ManipMeasured(nameof(TransformHandle))) return;
            TransformHandleCore(TransformIds.Default, ref position, ref rotation, ref scale,
                TransformParam.Default.Without(PosMask.All));
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static void TransformHandle(ref Vector3 position, ref Quaternion rotation, ref float uniformScale)
        {
            if (!ManipMeasured(nameof(TransformHandle))) return;
            Vector3 s = Vector3.one * uniformScale;
            TransformHandleCore(TransformIds.Default, ref position, ref rotation, ref s,
                TransformParam.Default.Without(ScaleMask.X | ScaleMask.Y | ScaleMask.Z));
            uniformScale = s.x;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static void TransformHandle(ref Vector3 position, Quaternion rotation, ref float uniformScale)
        {
            if (!ManipMeasured(nameof(TransformHandle))) return;
            Vector3 s = Vector3.one * uniformScale;
            TransformHandleCore(TransformIds.Default, ref position, ref rotation, ref s,
                TransformParam.Default.Without(RotMask.All).Without(ScaleMask.X | ScaleMask.Y | ScaleMask.Z));
            uniformScale = s.x;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static void TransformHandle(Vector3 position, ref Quaternion rotation, ref float uniformScale)
        {
            if (!ManipMeasured(nameof(TransformHandle))) return;
            Vector3 s = Vector3.one * uniformScale;
            TransformHandleCore(TransformIds.Default, ref position, ref rotation, ref s,
                TransformParam.Default.Without(PosMask.All).Without(ScaleMask.X | ScaleMask.Y | ScaleMask.Z));
            uniformScale = s.x;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static void TransformHandle(ref Vector3 position, ref Quaternion rotation)
        {
            if (!ManipMeasured(nameof(TransformHandle))) return;
            Vector3 s = Vector3.one;
            TransformHandleCore(TransformIds.Default, ref position, ref rotation, ref s,
                TransformParam.Default.Without(ScaleMask.All));
        }
    }

    public sealed partial class HandleUtility
    {
        const float k_MinRayConstraintDot = 0.05f;

        static bool ManipMeasured(string member)
        {
            if (Compat.EditorHandlesManipulatorsMeasured) return true;
            Stubs.NotImplemented("UnityEditor.HandleUtility." + member);
            return false;
        }

        internal static SnapAxis SnapAxisFromVector(Vector3 v)
        {
            const float epsilon = 0.000001f;
            SnapAxis mask = SnapAxis.None;
            if (Mathf.Abs(v.x) > epsilon) mask |= SnapAxis.X;
            if (Mathf.Abs(v.y) > epsilon) mask |= SnapAxis.Y;
            if (Mathf.Abs(v.z) > epsilon) mask |= SnapAxis.Z;
            return mask;
        }

        /// <summary>Computes the scalar parameter along <paramref name="constraintDir"/> from
        /// <paramref name="constraintOrigin"/> where the world ray through
        /// <paramref name="guiPosition"/> intersects the camera-facing constraint plane.</summary>
        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static bool CalcParamOnConstraint(Camera camera, Vector2 guiPosition, Vector3 constraintOrigin, Vector3 constraintDir, out float parameterization)
        {
            if (!ManipMeasured(nameof(CalcParamOnConstraint)))
            {
                parameterization = default;
                return default;
            }
            Vector3 constraintToCameraTangent = Vector3.Cross(constraintDir, camera.transform.position - constraintOrigin);
            Vector3 constraintPlaneNormal = Vector3.Cross(constraintDir, constraintToCameraTangent);
            Plane plane = new Plane(constraintPlaneNormal, constraintOrigin);
            Ray ray = GUIPointToWorldRay(guiPosition);

            if (Vector3.Dot(ray.direction, plane.normal) > k_MinRayConstraintDot && plane.Raycast(ray, out float distance))
            {
                Vector3 pointOnPlane = ray.GetPoint(distance);
                parameterization = PointOnLineParameter(pointOnPlane, constraintOrigin, constraintDir);
                return !float.IsInfinity(parameterization);
            }

            parameterization = 0f;
            return false;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static bool CalcPositionOnConstraint(Camera camera, Vector2 guiPosition, Vector3 constraintOrigin, Vector3 constraintDir, out Vector3 position)
        {
            if (!ManipMeasured(nameof(CalcPositionOnConstraint)))
            {
                position = default;
                return default;
            }
            if (CalcParamOnConstraint(camera, guiPosition, constraintOrigin, constraintDir, out float t))
            {
                position = constraintOrigin + constraintDir * t;
                return true;
            }
            position = Vector3.zero;
            return false;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static float DistanceToRectangleInternalWorldSpace(Vector3 position, Quaternion rotation, Vector2 size)
        {
            if (!ManipMeasured(nameof(DistanceToRectangleInternalWorldSpace))) return default;
            Quaternion invRotation = Quaternion.Inverse(rotation);
            Ray ray = GUIPointToWorldRay(Event.current.mousePosition);
            ray.origin = invRotation * (ray.origin - position);
            ray.direction = invRotation * ray.direction;

            Plane plane = new Plane(Vector3.forward, Vector3.zero);
            if (plane.Raycast(ray, out float enter))
            {
                Vector3 hitPoint = ray.GetPoint(enter);
                Vector3 d = new Vector3(
                    Mathf.Max(Mathf.Abs(hitPoint.x) - size.x, 0.0f) * Mathf.Sign(hitPoint.x),
                    Mathf.Max(Mathf.Abs(hitPoint.y) - size.y, 0.0f) * Mathf.Sign(hitPoint.y),
                    0.0f);
                Vector3 nearestPoint = hitPoint - d;
                hitPoint = rotation * hitPoint + position;
                nearestPoint = rotation * nearestPoint + position;
                return Vector2.Distance(WorldToGUIPoint(hitPoint), WorldToGUIPoint(nearestPoint));
            }
            return float.PositiveInfinity;
        }
    }
}

namespace UnityEditorInternal
{
    using UnityEditor;

    internal partial class Button
    {
        static bool Measured(string member)
        {
            if (Compat.EditorHandlesManipulatorsMeasured) return true;
            Stubs.NotImplemented("UnityEditorInternal.Button." + member);
            return false;
        }

        public Button()
        {
            Measured("ctor");
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static bool Do(int id, Vector3 position, Quaternion direction, float size, float pickSize, Handles.CapFunction capFunction, bool useLayoutAndMouseMove)
        {
            if (!Measured(nameof(Do))) return default;
            EditorGUI.RequireGUI();
            if (!useLayoutAndMouseMove)
            {
                Event evt = Event.current;
                if (evt.type == EventType.Layout || evt.type == EventType.MouseMove)
                {
                    evt.GetTypeForControl(id);
                    return false;
                }
            }
            return Do(id, position, direction, size, pickSize, capFunction);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static bool Do(int id, Vector3 position, Quaternion direction, float size, float pickSize, Handles.CapFunction capFunction)
        {
            if (!Measured(nameof(Do))) return default;
            EditorGUI.RequireGUI();
            Event evt = Event.current;
            switch (evt.GetTypeForControl(id))
            {
                case EventType.Layout:
                    if (GUI.enabled)
                        capFunction(id, position, direction, pickSize, EventType.Layout);
                    break;
                case EventType.MouseMove:
                    if (HandleUtility.nearestControl == id)
                        HandleUtility.Repaint();
                    break;
                case EventType.MouseDown:
                    if (HandleUtility.nearestControl == id && (evt.button == 0 || evt.button == 2) && !evt.alt)
                    {
                        GUIUtility.hotControl = id;
                        evt.Use();
                    }
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl == id && (evt.button == 0 || evt.button == 2))
                    {
                        GUIUtility.hotControl = 0;
                        evt.Use();
                        if (HandleUtility.nearestControl == id)
                            return true;
                    }
                    break;
                case EventType.Repaint:
                    Color origColor = Handles.color;
                    if (HandleUtility.nearestControl == id && GUI.enabled && GUIUtility.hotControl == 0 && !evt.alt)
                        Handles.color = Handles.preselectionColor;
                    try { capFunction(id, position, direction, size, EventType.Repaint); }
                    finally { Handles.color = origColor; }
                    break;
            }
            return false;
        }
    }

    internal partial class Slider1D
    {
        static Vector3 s_ConstraintOrigin, s_ConstraintDirection, s_HandleOffset;
        static float s_StartHandleSize;
        static Matrix4x4 s_StartInverseHandleMatrix;
        static Vector2 s_StartMousePosition;
        static Vector3 s_StartPosition;

        static bool Measured(string member)
        {
            if (Compat.EditorHandlesManipulatorsMeasured) return true;
            Stubs.NotImplemented("UnityEditorInternal.Slider1D." + member);
            return false;
        }

        public Slider1D()
        {
            Measured("ctor");
        }

        static Quaternion ToQuaternion(Vector3 direction) =>
            direction == Vector3.zero ? Quaternion.identity : Quaternion.LookRotation(direction);

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static Vector3 Do(int id, Vector3 position, Vector3 direction, float size, Handles.CapFunction capFunction, float snap)
        {
            if (!Measured(nameof(Do))) return default;
            return Do(id, position, Vector3.zero, direction, direction, size, capFunction, snap);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static Vector3 Do(int id, Vector3 position, Vector3 offset, Vector3 handleDirection, Vector3 slideDirection, float size, Handles.CapFunction capFunction, float snap)
        {
            if (!Measured(nameof(Do))) return default;
            EditorGUI.RequireGUI();
            Event evt = Event.current;
            switch (evt.GetTypeForControl(id))
            {
                case EventType.Layout:
                case EventType.MouseMove:
                    if (capFunction != null)
                        capFunction(id, position + offset, ToQuaternion(handleDirection), size, EventType.Layout);
                    else
                        HandleUtility.AddControl(id, HandleUtility.DistanceToCircle(position + offset, size * 0.2f));
                    break;
                case EventType.MouseDown:
                    if (HandleUtility.nearestControl == id && evt.button == 0 && GUIUtility.hotControl == 0 && !evt.alt)
                    {
                        GUIUtility.hotControl = id;
                        s_StartMousePosition = evt.mousePosition;
                        s_ConstraintOrigin = Handles.matrix.MultiplyPoint3x4(position);
                        s_StartPosition = position;
                        s_ConstraintDirection = Handles.matrix.MultiplyVector(slideDirection);
                        s_HandleOffset = HandleUtility.CalcPositionOnConstraint(Camera.current, evt.mousePosition, s_ConstraintOrigin, s_ConstraintDirection, out Vector3 point)
                            ? s_ConstraintOrigin - point
                            : Vector3.zero;
                        evt.Use();
                        s_StartHandleSize = HandleUtility.GetHandleSize(point);
                        s_StartInverseHandleMatrix = Handles.inverseMatrix;
                    }
                    break;
                case EventType.MouseDrag:
                    capFunction?.Invoke(id, position + offset, ToQuaternion(handleDirection), size, EventType.Layout);
                    if (GUIUtility.hotControl == id)
                    {
                        if (HandleUtility.CalcPositionOnConstraint(Camera.current, evt.mousePosition, s_ConstraintOrigin, s_ConstraintDirection, out Vector3 worldPosition))
                        {
                            Vector3 handleOffset = s_StartHandleSize != 0f
                                ? s_HandleOffset * (HandleUtility.GetHandleSize(worldPosition) / s_StartHandleSize)
                                : s_HandleOffset;
                            worldPosition += handleOffset;

                            if (EditorSnapSettings.incrementalSnapActive)
                            {
                                Vector3 dir = worldPosition - s_ConstraintOrigin;
                                float dist = Handles.SnapValue(dir.magnitude, snap) * Mathf.Sign(Vector3.Dot(s_ConstraintDirection, dir));
                                worldPosition = s_ConstraintOrigin + s_ConstraintDirection.normalized * dist;
                            }
                            else if (EditorSnapSettings.gridSnapActive)
                            {
                                worldPosition = Snapping.Snap(worldPosition, GridSettings.size, HandleUtility.SnapAxisFromVector(s_ConstraintDirection));
                            }

                            position = s_StartInverseHandleMatrix.MultiplyPoint(worldPosition);
                            s_StartPosition = position;
                            s_StartMousePosition = evt.mousePosition;
                        }
                        else
                        {
                            float dist = HandleUtility.CalcLineTranslation(s_StartMousePosition, evt.mousePosition, s_StartPosition, slideDirection);
                            dist = Handles.SnapValue(dist, snap);
                            Vector3 worldPos = Handles.matrix.MultiplyPoint(s_StartPosition) + s_ConstraintDirection * dist;
                            if (EditorSnapSettings.gridSnapActive)
                                worldPos = Snapping.Snap(worldPos, GridSettings.size, HandleUtility.SnapAxisFromVector(s_ConstraintDirection));
                            position = Handles.inverseMatrix.MultiplyPoint(worldPos);
                        }

                        GUI.changed = true;
                        evt.Use();
                    }
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl == id && (evt.button == 0 || evt.button == 2))
                    {
                        GUIUtility.hotControl = 0;
                        evt.Use();
                    }
                    break;
                case EventType.Repaint:
                    Handles.SetupHandleColor(id, evt, out Color prevColor, out _);
                    try { capFunction(id, position + offset, ToQuaternion(handleDirection), size, EventType.Repaint); }
                    finally { Handles.color = prevColor; }
                    break;
            }
            return position;
        }
    }

    internal partial class Slider2D
    {
        static Vector2 s_CurrentMousePosition;
        static Vector3 s_StartPosition;
        static Vector2 s_StartPlaneOffset;
        static readonly Vector3[] s_HelperVerts = new Vector3[4];

        static bool Measured(string member)
        {
            if (Compat.EditorHandlesManipulatorsMeasured) return true;
            Stubs.NotImplemented("UnityEditorInternal.Slider2D." + member);
            return false;
        }

        public Slider2D()
        {
            Measured("ctor");
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Do(int id, Vector3 handlePos, Vector3 handleDir, Vector3 slideDir1, Vector3 slideDir2, float handleSize, Handles.CapFunction capFunction, float snap, bool drawHelper)
        {
            if (!Measured(nameof(Do))) return default;
            return Do(id, handlePos, Vector3.zero, handleDir, slideDir1, slideDir2, handleSize, capFunction, new Vector2(snap, snap), drawHelper);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Do(int id, Vector3 handlePos, Vector3 offset, Vector3 handleDir, Vector3 slideDir1, Vector3 slideDir2, float handleSize, Handles.CapFunction capFunction, float snap, bool drawHelper)
        {
            if (!Measured(nameof(Do))) return default;
            return Do(id, handlePos, offset, handleDir, slideDir1, slideDir2, handleSize, capFunction, new Vector2(snap, snap), drawHelper);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Do(int id, Vector3 handlePos, Vector3 offset, Vector3 handleDir, Vector3 slideDir1, Vector3 slideDir2, float handleSize, Handles.CapFunction capFunction, Vector2 snap, bool drawHelper)
        {
            if (!Measured(nameof(Do))) return default;
            bool orgGuiChanged = GUI.changed;
            GUI.changed = false;
            try
            {
                Vector2 delta = CalcDeltaAlongDirections(id, handlePos, offset, handleDir, slideDir1, slideDir2, handleSize, capFunction, snap, drawHelper);
                if (GUI.changed)
                {
                    handlePos = s_StartPosition + slideDir1 * delta.x + slideDir2 * delta.y;

                    if (EditorSnapSettings.gridSnapActive)
                    {
                        Vector3 normal = Vector3.Cross(slideDir1, slideDir2);
                        if (Snapping.IsCardinalDirection(normal))
                        {
                            Vector3 worldSpace = Handles.matrix.MultiplyPoint(handlePos);
                            SnapAxis axis = SnapAxis.All & ~HandleUtility.SnapAxisFromVector(normal);
                            worldSpace = Snapping.Snap(worldSpace, GridSettings.size, axis);
                            handlePos = Handles.inverseMatrix.MultiplyPoint(worldSpace);
                        }
                    }
                }
                return handlePos;
            }
            finally { GUI.changed |= orgGuiChanged; }
        }

        static Vector2 CalcDeltaAlongDirections(
            int id,
            Vector3 handlePos,
            Vector3 offset,
            Vector3 handleDir,
            Vector3 slideDir1,
            Vector3 slideDir2,
            float handleSize,
            Handles.CapFunction capFunction,
            Vector2 snap,
            bool drawHelper)
        {
            Vector3 position = handlePos + offset;
            Quaternion rotation = Quaternion.LookRotation(handleDir, slideDir1);
            Vector2 deltaDistance = Vector2.zero;

            EditorGUI.RequireGUI();
            Event evt = Event.current;
            switch (evt.GetTypeForControl(id))
            {
                case EventType.Layout:
                case EventType.MouseMove:
                    if (capFunction != null)
                        capFunction(id, position, rotation, handleSize, EventType.Layout);
                    else
                        HandleUtility.AddControl(id, HandleUtility.DistanceToCircle(position, handleSize * 0.5f));
                    break;
                case EventType.MouseDown:
                    if (HandleUtility.nearestControl == id && evt.button == 0 && GUIUtility.hotControl == 0 && !evt.alt)
                    {
                        s_CurrentMousePosition = evt.mousePosition;
                        bool success = true;
                        Vector3 localMousePoint = Handles.inverseMatrix.MultiplyPoint(GetMousePosition(handleDir, handlePos, ref success));
                        if (success)
                        {
                            GUIUtility.hotControl = id;
                            s_StartPosition = handlePos;
                            Vector3 clickOffset = localMousePoint - handlePos;
                            s_StartPlaneOffset.x = Vector3.Dot(clickOffset, slideDir1);
                            s_StartPlaneOffset.y = Vector3.Dot(clickOffset, slideDir2);
                            evt.Use();
                            EditorGUIUtility.SetWantsMouseJumping(1);
                        }
                    }
                    break;
                case EventType.MouseDrag:
                    capFunction?.Invoke(id, position, rotation, handleSize, EventType.Layout);
                    if (GUIUtility.hotControl == id)
                    {
                        Vector2 mouseDelta = evt.mousePosition - s_CurrentMousePosition;
                        s_CurrentMousePosition += mouseDelta;
                        bool success = true;
                        Vector3 localMousePoint = Handles.inverseMatrix.MultiplyPoint(GetMousePosition(handleDir, handlePos, ref success));
                        if (success)
                        {
                            deltaDistance.x = HandleUtility.PointOnLineParameter(localMousePoint, s_StartPosition, slideDir1);
                            deltaDistance.y = HandleUtility.PointOnLineParameter(localMousePoint, s_StartPosition, slideDir2);
                            deltaDistance -= s_StartPlaneOffset;
                            deltaDistance.x = Handles.SnapValue(deltaDistance.x, snap.x);
                            deltaDistance.y = Handles.SnapValue(deltaDistance.y, snap.y);
                            GUI.changed = true;
                        }
                        evt.Use();
                    }
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl == id && (evt.button == 0 || evt.button == 2))
                    {
                        GUIUtility.hotControl = 0;
                        evt.Use();
                        EditorGUIUtility.SetWantsMouseJumping(0);
                    }
                    break;
                case EventType.Repaint:
                    if (capFunction == null)
                        break;
                    Handles.SetupHandleColor(id, evt, out Color prevColor, out _);
                    try
                    {
                        capFunction(id, position, rotation, handleSize, EventType.Repaint);
                        Handles.color = prevColor;

                        if (drawHelper && GUIUtility.hotControl == id)
                        {
                            float helperSize = handleSize * 10.0f;
                            s_HelperVerts[0] = position + (slideDir1 * helperSize + slideDir2 * helperSize);
                            s_HelperVerts[1] = s_HelperVerts[0] - slideDir1 * (helperSize * 2.0f);
                            s_HelperVerts[2] = s_HelperVerts[1] - slideDir2 * (helperSize * 2.0f);
                            s_HelperVerts[3] = s_HelperVerts[2] + slideDir1 * (helperSize * 2.0f);
                            Handles.color = Color.white;
                            const float outline = 0.6f;
                            Handles.DrawSolidRectangleWithOutline(s_HelperVerts, new Color(1f, 1f, 1f, 0.05f), new Color(outline, outline, outline, 0.4f));
                        }
                    }
                    finally { Handles.color = prevColor; }
                    break;
            }
            return deltaDistance;
        }

        static Vector3 GetMousePosition(Vector3 handleDirection, Vector3 handlePosition, ref bool success)
        {
            if (Camera.current != null)
            {
                Plane plane = new Plane(Handles.matrix.MultiplyVector(handleDirection), Handles.matrix.MultiplyPoint(handlePosition));
                Ray mouseRay = HandleUtility.GUIPointToWorldRay(s_CurrentMousePosition);
                success = plane.Raycast(mouseRay, out float dist);
                return mouseRay.GetPoint(dist);
            }
            success = true;
            return s_CurrentMousePosition;
        }
    }

    internal partial class FreeMove
    {
        static Vector2 s_StartMousePosition, s_CurrentMousePosition, s_CurrentMousePositionScreen;
        static Vector3 s_StartPosition;

        static bool Measured(string member)
        {
            if (Compat.EditorHandlesManipulatorsMeasured) return true;
            Stubs.NotImplemented("UnityEditorInternal.FreeMove." + member);
            return false;
        }

        public FreeMove()
        {
            Measured("ctor");
        }

        [Obsolete("Rotation parameter is obsolete.")]
        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Do(int id, Vector3 position, Quaternion rotation, float size, Vector3 snap, Handles.CapFunction handleFunction)
        {
            if (!Measured(nameof(Do))) return default;
            return Do(id, position, size, snap, handleFunction);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Vector3 Do(int id, Vector3 position, float size, Vector3 snap, Handles.CapFunction handleFunction)
        {
            if (!Measured(nameof(Do))) return default;
            EditorGUI.RequireGUI();
            Vector3 worldPos = Handles.matrix.MultiplyPoint(position);
            Matrix4x4 origMatrix = Handles.matrix;

            Handles.NotifyVertexSnappingMouseMove(id);

            Event evt = Event.current;
            switch (evt.GetTypeForControl(id))
            {
                case EventType.MouseMove:
                case EventType.Layout:
                    Handles.matrix = Matrix4x4.identity;
                    try { handleFunction(id, worldPos, Camera.current.transform.rotation, size, EventType.Layout); }
                    finally { Handles.matrix = origMatrix; }
                    break;
                case EventType.MouseDown:
                    if (HandleUtility.nearestControl == id && evt.button == 0)
                    {
                        GUIUtility.hotControl = id;
                        s_CurrentMousePosition = s_CurrentMousePositionScreen = s_StartMousePosition = evt.mousePosition;
                        s_StartPosition = position;
                        HandleUtility.ignoreRaySnapObjects = null;
                        evt.Use();
                        EditorGUIUtility.SetWantsMouseJumping(1);
                    }
                    break;
                case EventType.MouseDrag:
                    if (GUIUtility.hotControl == id)
                    {
                        bool rayDrag = EditorGUI.actionKey && evt.shift;
                        if (rayDrag)
                        {
                            Stubs.Ignored("UnityEditorInternal.FreeMove.Do.RayDrag", "ray-snap surface placement (HandleUtility.PlaceObject) is not yet implemented");
                            rayDrag = false;
                        }

                        if (!rayDrag)
                        {
                            Vector2 mouseDelta = evt.mousePosition - s_CurrentMousePositionScreen;
                            s_CurrentMousePositionScreen += mouseDelta;
                            s_CurrentMousePosition += new Vector2(mouseDelta.x, -mouseDelta.y) * EditorGUIUtility.pixelsPerPoint;
                            Vector3 screenPos = Camera.current.WorldToScreenPoint(Handles.matrix.MultiplyPoint(s_StartPosition));
                            screenPos += (Vector3)(s_CurrentMousePosition - s_StartMousePosition);
                            position = Handles.inverseMatrix.MultiplyPoint(Camera.current.ScreenToWorldPoint(screenPos));

                            if (Tools.vertexDragging)
                            {
                                if (HandleUtility.ignoreRaySnapObjects == null)
                                    Stubs.Ignored("UnityEditorInternal.FreeMove.Do.VertexDragging", "vertex-dragging ignore list (Handles.SetupIgnoreRaySnapObjects) is not yet implemented");
                                if (HandleUtility.FindNearestVertex(evt.mousePosition, null, out Vector3 near))
                                    position = Handles.inverseMatrix.MultiplyPoint(near);
                            }
                            else if (EditorSnapSettings.incrementalSnapActive && !evt.shift)
                            {
                                Vector3 delta = position - s_StartPosition;
                                delta = Handles.SnapValue(delta, snap);
                                position = s_StartPosition + delta;
                            }
                        }

                        GUI.changed = true;
                        evt.Use();
                    }
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl == id && (evt.button == 0 || evt.button == 2))
                    {
                        GUIUtility.hotControl = 0;
                        HandleUtility.ignoreRaySnapObjects = null;
                        evt.Use();
                        EditorGUIUtility.SetWantsMouseJumping(0);
                    }
                    break;
                case EventType.Repaint:
                    Handles.SetupHandleColor(id, evt, out Color prevColor, out _);
                    Handles.matrix = Matrix4x4.identity;
                    try { handleFunction(id, worldPos, Camera.current.transform.rotation, size, EventType.Repaint); }
                    finally
                    {
                        Handles.matrix = origMatrix;
                        Handles.color = prevColor;
                    }
                    break;
            }
            return position;
        }
    }

    internal partial class Disc
    {
        const int k_MaxSnapMarkers = 360 / 5;
        const float k_RotationUnitSnapMajorMarkerStep = 45f;
        const float k_RotationUnitSnapMarkerSize = 0.1f;
        const float k_RotationUnitSnapMajorMarkerSize = 0.2f;
        const float k_GrabZoneScale = 0.3f;

        static Vector2 s_StartMousePosition, s_CurrentMousePosition;
        static Vector3 s_StartPosition, s_StartAxis;
        static Quaternion s_StartRotation;
        static float s_RotationDist;

        static bool Measured(string member)
        {
            if (Compat.EditorHandlesManipulatorsMeasured) return true;
            Stubs.NotImplemented("UnityEditorInternal.Disc." + member);
            return false;
        }

        public Disc()
        {
            Measured("ctor");
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Quaternion Do(int id, Quaternion rotation, Vector3 position, Vector3 axis, float size, bool cutoffPlane, float snap)
        {
            if (!Measured(nameof(Do))) return default;
            return Do(id, rotation, position, axis, size, cutoffPlane, snap, true, true, Handles.secondaryColor);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Quaternion Do(int id, Quaternion rotation, Vector3 position, Vector3 axis, float size, bool cutoffPlane, float snap, bool enableRayDrag, bool showHotArc, Color fillColor)
        {
            if (!Measured(nameof(Do))) return default;
            EditorGUI.RequireGUI();
            Vector3 cam = Handles.inverseMatrix.MultiplyVector(Camera.current != null ? Camera.current.transform.forward : Vector3.forward);
            if (Mathf.Abs(Vector3.Dot(cam, axis)) > 0.999f)
                cutoffPlane = false;

            Event evt = Event.current;
            switch (evt.GetTypeForControl(id))
            {
                case EventType.Layout:
                case EventType.MouseMove:
                {
                    float d;
                    if (cutoffPlane)
                    {
                        Vector3 from = Vector3.Cross(axis, cam).normalized;
                        d = HandleUtility.DistanceToArc(position, axis, from, 180f, size) * k_GrabZoneScale;
                    }
                    else
                    {
                        d = HandleUtility.DistanceToDisc(position, axis, size) * k_GrabZoneScale;
                    }
                    HandleUtility.AddControl(id, d);
                    break;
                }
                case EventType.MouseDown:
                    if (HandleUtility.nearestControl == id && evt.button == 0 && !evt.alt)
                    {
                        GUIUtility.hotControl = id;
                        Tools.LockHandlePosition();
                        if (cutoffPlane)
                        {
                            Vector3 from = Vector3.Cross(axis, cam).normalized;
                            s_StartPosition = HandleUtility.ClosestPointToArc(position, axis, from, 180f, size);
                        }
                        else
                        {
                            s_StartPosition = HandleUtility.ClosestPointToDisc(position, axis, size);
                        }
                        s_RotationDist = 0f;
                        s_StartRotation = rotation;
                        s_StartAxis = axis;
                        s_CurrentMousePosition = s_StartMousePosition = evt.mousePosition;
                        evt.Use();
                        EditorGUIUtility.SetWantsMouseJumping(1);
                    }
                    break;
                case EventType.MouseDrag:
                    if (GUIUtility.hotControl == id)
                    {
                        bool rayDrag = EditorGUI.actionKey && evt.shift && enableRayDrag;
                        if (rayDrag)
                        {
                            Stubs.Ignored("UnityEditorInternal.Disc.Do", "ray-snap look-at rotation (HandleUtility.RaySnap) is not yet implemented");
                        }
                        else
                        {
                            Vector3 direction = Vector3.Cross(axis, position - s_StartPosition).normalized;
                            s_CurrentMousePosition += evt.delta;
                            s_RotationDist = HandleUtility.CalcLineTranslation(s_StartMousePosition, s_CurrentMousePosition, s_StartPosition, direction) / size * 30f;
                            if (EditorSnapSettings.snapEnabled)
                                s_RotationDist = Snapping.Snap(s_RotationDist, snap);
                            rotation = Quaternion.AngleAxis(s_RotationDist * -1f, s_StartAxis) * s_StartRotation;
                        }

                        GUI.changed = true;
                        evt.Use();
                    }
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl == id && (evt.button == 0 || evt.button == 2))
                    {
                        Tools.UnlockHandlePosition();
                        GUIUtility.hotControl = 0;
                        evt.Use();
                        EditorGUIUtility.SetWantsMouseJumping(0);
                    }
                    break;
                case EventType.KeyDown:
                    if (evt.keyCode == KeyCode.Escape && GUIUtility.hotControl == id)
                    {
                        Tools.UnlockHandlePosition();
                        EditorGUIUtility.SetWantsMouseJumping(0);
                    }
                    break;
                case EventType.Repaint:
                    Handles.SetupHandleColor(id, evt, out Color prevColor, out float thickness);
                    try
                    {
                        if (GUIUtility.hotControl == id)
                        {
                            Color t = Handles.color;
                            Vector3 from = (s_StartPosition - position).normalized;
                            Handles.color = fillColor;
                            Handles.DrawLine(position, position + from * size);
                            float d = -Mathf.Sign(s_RotationDist) * Mathf.Repeat(Mathf.Abs(s_RotationDist), 360f);
                            Vector3 to = Quaternion.AngleAxis(d, axis) * from;
                            Handles.DrawLine(position, position + to * size);

                            Handles.color = fillColor * new Color(1f, 1f, 1f, 0.2f);
                            for (int i = 0, revolutions = (int)Mathf.Abs(s_RotationDist * 0.002777777778f); i < revolutions; ++i)
                                Handles.DrawSolidDisc(position, axis, size);
                            Handles.DrawSolidArc(position, axis, from, d, size);

                            if (EditorSnapSettings.snapEnabled && snap > 0f)
                            {
                                DrawRotationUnitSnapMarkers(position, axis, size, k_RotationUnitSnapMarkerSize, snap, from);
                                DrawRotationUnitSnapMarkers(position, axis, size, k_RotationUnitSnapMajorMarkerSize, k_RotationUnitSnapMajorMarkerStep, from);
                            }
                            Handles.color = t;
                        }

                        if ((showHotArc && GUIUtility.hotControl == id) || (GUIUtility.hotControl != id && !cutoffPlane))
                        {
                            Handles.DrawWireDisc(position, axis, size, thickness);
                        }
                        else if (GUIUtility.hotControl != id && cutoffPlane)
                        {
                            Vector3 from = Vector3.Cross(axis, cam).normalized;
                            Handles.DrawWireArc(position, axis, from, 180f, size, thickness);
                        }
                    }
                    finally { Handles.color = prevColor; }
                    break;
            }
            return rotation;
        }

        static void DrawRotationUnitSnapMarkers(Vector3 position, Vector3 axis, float handleSize, float markerSize, float snap, Vector3 from)
        {
            int iterationCount = Mathf.FloorToInt(360f / snap);
            bool performFading = iterationCount > k_MaxSnapMarkers;
            int limitedIterationCount = Mathf.Min(iterationCount, k_MaxSnapMarkers);
            int count = Mathf.RoundToInt(limitedIterationCount * 0.5f);

            for (int i = -count; i < count; ++i)
            {
                Quaternion rot = Quaternion.AngleAxis(i * snap, axis);
                Vector3 u = rot * from;
                Vector3 startPoint = position + (1f - markerSize) * handleSize * u;
                Vector3 endPoint = position + handleSize * u;
                Handles.color = Handles.selectedColor;
                if (performFading)
                {
                    float alpha = 1f - Mathf.SmoothStep(0f, 1f, Mathf.Abs(i / ((float)limitedIterationCount - 1f) - 0.5f) * 2f);
                    Handles.color = new Color(Handles.color.r, Handles.color.g, Handles.color.b, alpha);
                }
                Handles.DrawLine(startPoint, endPoint);
            }
        }
    }

    internal partial class FreeRotate
    {
        static readonly Color s_DimmingColor = new Color(0f, 0f, 0f, 0.078f);

        static bool Measured(string member)
        {
            if (Compat.EditorHandlesManipulatorsMeasured) return true;
            Stubs.NotImplemented("UnityEditorInternal.FreeRotate." + member);
            return false;
        }

        public FreeRotate()
        {
            Measured("ctor");
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static Quaternion Do(int id, Quaternion rotation, Vector3 position, float size)
        {
            if (!Measured(nameof(Do))) return default;
            return Do(id, rotation, position, size, true);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static Quaternion Do(int id, Quaternion rotation, Vector3 position, float size, bool drawCircle)
        {
            if (!Measured(nameof(Do))) return default;
            EditorGUI.RequireGUI();
            Vector3 worldPos = Handles.matrix.MultiplyPoint(position);
            Matrix4x4 origMatrix = Handles.matrix;

            Event evt = Event.current;
            switch (evt.GetTypeForControl(id))
            {
                case EventType.Layout:
                case EventType.MouseMove:
                    Handles.matrix = Matrix4x4.identity;
                    try { HandleUtility.AddControl(id, HandleUtility.DistanceToCircle(worldPos, size) + HandleUtility.kPickDistance); }
                    finally { Handles.matrix = origMatrix; }
                    break;
                case EventType.MouseDown:
                    if (HandleUtility.nearestControl == id && evt.button == 0 && !evt.alt)
                    {
                        GUIUtility.hotControl = id;
                        Tools.LockHandlePosition();
                        HandleUtility.ignoreRaySnapObjects = null;
                        evt.Use();
                        EditorGUIUtility.SetWantsMouseJumping(1);
                    }
                    break;
                case EventType.MouseDrag:
                    if (GUIUtility.hotControl == id)
                    {
                        bool rayDrag = EditorGUI.actionKey && evt.shift;
                        if (rayDrag)
                        {
                            Stubs.Ignored("UnityEditorInternal.FreeRotate.Do", "ray-snap look-at rotation (HandleUtility.RaySnap) is not yet implemented");
                        }
                        else
                        {
                            Vector3 rotDir = Camera.current.transform.TransformDirection(new Vector3(-evt.delta.y, -evt.delta.x, 0f));
                            rotation = Quaternion.AngleAxis(evt.delta.magnitude, rotDir.normalized) * rotation;
                        }
                        GUI.changed = true;
                        evt.Use();
                    }
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl == id && (evt.button == 0 || evt.button == 2))
                    {
                        Tools.UnlockHandlePosition();
                        GUIUtility.hotControl = 0;
                        evt.Use();
                        EditorGUIUtility.SetWantsMouseJumping(0);
                    }
                    break;
                case EventType.KeyDown:
                    if (evt.keyCode == KeyCode.Escape && GUIUtility.hotControl == id)
                    {
                        Tools.UnlockHandlePosition();
                        EditorGUIUtility.SetWantsMouseJumping(0);
                    }
                    break;
                case EventType.Repaint:
                    Handles.SetupHandleColor(id, evt, out Color prevColor, out float thickness);
                    bool isHot = id == GUIUtility.hotControl;
                    bool isHover = Handles.IsHovering(id, evt);
                    Handles.matrix = Matrix4x4.identity;
                    try
                    {
                        if (drawCircle)
                            Handles.DrawWireDisc(worldPos, Camera.current.transform.forward, size, thickness);
                        if (isHover || isHot)
                        {
                            Handles.color = s_DimmingColor;
                            Handles.DrawSolidDisc(worldPos, Camera.current.transform.forward, size);
                        }
                    }
                    finally
                    {
                        Handles.matrix = origMatrix;
                        Handles.color = prevColor;
                    }
                    break;
            }
            return rotation;
        }
    }

    internal partial class SliderScale
    {
        static float s_StartScale, s_ScaleDrawLength = 1.0f;
        static Vector2 s_StartMousePosition, s_CurrentMousePosition;
        static Vector3 s_Direction;

        static bool Measured(string member)
        {
            if (Compat.EditorHandlesManipulatorsMeasured) return true;
            Stubs.NotImplemented("UnityEditorInternal.SliderScale." + member);
            return false;
        }

        public SliderScale()
        {
            Measured("ctor");
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static float DoAxis(int id, float scale, Vector3 position, Vector3 direction, Quaternion rotation, float size, float snap)
        {
            if (!Measured(nameof(DoAxis))) return default;
            return DoAxis(id, scale, position, direction, rotation, size, snap, 0f, 1f);
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static Vector3 DoAxis(int id, Vector3 scale, int scaleItemIndex, Vector3 position, Vector3 direction, Quaternion rotation, float size, float snap, float handleOffset, float lineScale, Vector3 initialScale, bool constrainProportionsScaling)
        {
            if (!Measured(nameof(DoAxis))) return default;
            if (constrainProportionsScaling)
            {
                float value = DoAxis(id, scale.x, position, direction, rotation, size, EditorSnapSettings.scale, handleOffset, lineScale);
                return initialScale * DoCenter(id, value, position, rotation, size, Handles.CubeHandleCap, snap);
            }
            scale[scaleItemIndex] = DoAxis(id, scale[scaleItemIndex], position, direction, rotation, size, snap, handleOffset, lineScale);
            return scale;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        internal static float DoAxis(int id, float scale, Vector3 position, Vector3 direction, Quaternion rotation, float size, float snap, float handleOffset, float lineScale)
        {
            if (!Measured(nameof(DoAxis))) return default;
            EditorGUI.RequireGUI();
            if (GUIUtility.hotControl == id)
                Handles.handleLength = size * scale / s_StartScale;

            Vector3 positionOffset = direction * (size * handleOffset);
            float s = GUIUtility.hotControl == id || Handles.proportionalScale
                ? Handles.handleLength
                : size;
            Vector3 startPosition = position + positionOffset;
            Vector3 cubePosition = position + direction * (s * s_ScaleDrawLength * lineScale) + positionOffset;

            Event evt = Event.current;
            switch (evt.GetTypeForControl(id))
            {
                case EventType.MouseMove:
                case EventType.Layout:
                    HandleUtility.AddControl(id, HandleUtility.DistanceToLine(startPosition, cubePosition));
                    HandleUtility.AddControl(id, HandleUtility.DistanceToCube(cubePosition, rotation, size * 0.1f));
                    break;
                case EventType.MouseDown:
                    if (HandleUtility.nearestControl == id && evt.button == 0 && !evt.alt)
                    {
                        GUIUtility.hotControl = id;
                        s_CurrentMousePosition = s_StartMousePosition = evt.mousePosition;
                        s_StartScale = scale;
                        evt.Use();
                        EditorGUIUtility.SetWantsMouseJumping(1);
                    }
                    break;
                case EventType.MouseDrag:
                    if (GUIUtility.hotControl == id)
                    {
                        s_CurrentMousePosition += evt.delta;
                        float dist = 1f + HandleUtility.CalcLineTranslation(s_StartMousePosition, s_CurrentMousePosition, position, direction) / size;
                        dist = Handles.SnapValue(dist, snap);
                        scale = s_StartScale * dist;
                        GUI.changed = true;
                        evt.Use();
                    }
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl == id)
                    {
                        GUIUtility.hotControl = 0;
                        evt.Use();
                        EditorGUIUtility.SetWantsMouseJumping(0);
                    }
                    break;
                case EventType.Repaint:
                    Handles.SetupHandleColor(id, evt, out Color prevColor, out float thickness);
                    try
                    {
                        float capSize = size * 0.1f;
                        if (Handles.IsHovering(id, evt))
                            capSize *= Handles.s_HoverExtraScale;

                        Camera camera = Camera.current;
                        Vector3 viewDir = camera != null ? camera.transform.forward : -direction;
                        bool facingAway = Vector3.Dot(viewDir, direction) < 0.0f;
                        Vector3 lineEndPos = position + direction * (s * s_ScaleDrawLength * lineScale - capSize * 0.5f) + positionOffset;
                        if (facingAway)
                        {
                            Handles.DrawLine(startPosition, lineEndPos, thickness);
                            Handles.CubeHandleCap(id, cubePosition, rotation, capSize, EventType.Repaint);
                        }
                        else
                        {
                            Handles.CubeHandleCap(id, cubePosition, rotation, capSize, EventType.Repaint);
                            Handles.DrawLine(startPosition, lineEndPos, thickness);
                        }
                    }
                    finally { Handles.color = prevColor; }
                    break;
            }
            return scale;
        }

        [Unbound.ImplementedIn(Compat.EditorHandlesManipulatorsFamily)]
        public static float DoCenter(int id, float value, Vector3 position, Quaternion rotation, float size, Handles.CapFunction capFunction, float snap)
        {
            if (!Measured(nameof(DoCenter))) return default;
            EditorGUI.RequireGUI();
            Event evt = Event.current;
            switch (evt.GetTypeForControl(id))
            {
                case EventType.MouseMove:
                case EventType.Layout:
                    capFunction(id, position, rotation, size * 0.15f, EventType.Layout);
                    break;
                case EventType.MouseDown:
                    if (HandleUtility.nearestControl == id && evt.button == 0 && !evt.alt)
                    {
                        GUIUtility.hotControl = id;
                        Tools.LockHandlePosition();
                        s_StartScale = value;
                        s_CurrentMousePosition = s_StartMousePosition = evt.mousePosition;

                        Camera camera = SceneView.lastActiveSceneView.camera;
                        s_Direction = camera == null ? Vector3.one : (camera.transform.right + camera.transform.up).normalized;
                        evt.Use();
                        EditorGUIUtility.SetWantsMouseJumping(1);
                    }
                    break;
                case EventType.MouseDrag:
                    if (GUIUtility.hotControl == id)
                    {
                        s_CurrentMousePosition += evt.delta;
                        float dist = HandleUtility.CalcLineTranslation(s_StartMousePosition, s_CurrentMousePosition, position, s_Direction) / size;
                        value = (Handles.SnapValue(dist, snap) + 1.0f) * s_StartScale;
                        s_ScaleDrawLength = value;
                        GUI.changed = true;
                        evt.Use();
                    }
                    break;
                case EventType.KeyDown:
                    if (GUIUtility.hotControl == id && evt.keyCode == KeyCode.Escape)
                    {
                        Tools.UnlockHandlePosition();
                        s_ScaleDrawLength = 1.0f;
                    }
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl == id)
                    {
                        GUIUtility.hotControl = 0;
                        Tools.UnlockHandlePosition();
                        s_ScaleDrawLength = 1.0f;
                        evt.Use();
                        EditorGUIUtility.SetWantsMouseJumping(0);
                    }
                    break;
                case EventType.Repaint:
                    Handles.SetupHandleColor(id, evt, out Color prevColor, out _);
                    try
                    {
                        float capSize = size * 0.15f;
                        if (Handles.IsHovering(id, evt))
                            capSize *= Handles.s_HoverExtraScale;
                        capFunction(id, position, rotation, capSize, EventType.Repaint);
                    }
                    finally { Handles.color = prevColor; }
                    break;
            }
            return value;
        }
    }
}
