using System;
using Unbound.Runtime;
using UnityEditor.AnimatedValues;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>Grid render parameters returned by <see cref="SceneViewGrid.PrepareGridRender"/>
    /// (matches the Unity 6000.0.71f1 Editor, tests/projects/sceneviewgrid).</summary>
    internal partial struct DrawGridParameters
    {
        public int gridID;
        public Vector3 pivot;
        public Color color;
        public Vector2 size;
    }

    /// <summary>Per-SceneView grid state, visibility/fading, pivot snapping, and render preparation
    /// (matches the Unity 6000.0.71f1 Editor, tests/projects/sceneviewgrid).</summary>
    [Serializable]
    internal partial class SceneViewGrid
    {
        public const float defaultGridOpacity = 0.5f;
        public const GridRenderAxis defaultRenderAxis = GridRenderAxis.Y;
        public const bool defaultShowGrid = true;

        static bool Measured(string member)
        {
            if (Compat.SceneViewHelpersMeasured) return true;
            Stubs.NotImplemented("UnityEditor.SceneViewGrid." + member);
            return false;
        }

        Action<bool> m_GridVisibilityChanged = delegate { };
        Action<GridRenderAxis> m_GridRenderAxisChanged = delegate { };

        internal event Action<bool> gridVisibilityChanged
        {
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            add
            {
                if (!Measured(nameof(gridVisibilityChanged))) return;
                m_GridVisibilityChanged += value;
            }
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            remove
            {
                if (!Compat.SceneViewHelpersMeasured) return;
                m_GridVisibilityChanged -= value;
            }
        }

        internal event Action<GridRenderAxis> gridRenderAxisChanged
        {
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            add
            {
                if (!Measured(nameof(gridRenderAxisChanged))) return;
                m_GridRenderAxisChanged += value;
            }
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            remove
            {
                if (!Compat.SceneViewHelpersMeasured) return;
                m_GridRenderAxisChanged -= value;
            }
        }

        internal enum GridRenderAxis
        {
            X,
            Y,
            Z,
            All
        }

        [Serializable]
        internal partial class Grid
        {
            static bool MeasuredGrid(string member)
            {
                if (Compat.SceneViewHelpersMeasured) return true;
                Stubs.NotImplemented("UnityEditor.SceneViewGrid.Grid." + member);
                return false;
            }

            [SerializeField]
            AnimBool m_Fade = new AnimBool();

            [SerializeField]
            Color m_Color;

            [SerializeField]
            Vector3 m_Pivot;

            [SerializeField]
            Vector2 m_Size;

            public Grid()
            {
                if (!Compat.SceneViewHelpersMeasured)
                    Stubs.NotImplemented("UnityEditor.SceneViewGrid.Grid.ctor");
            }

            internal AnimBool fade
            {
                [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
                get => MeasuredGrid(nameof(fade)) ? m_Fade : default;
                [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
                set
                {
                    if (!MeasuredGrid(nameof(fade))) return;
                    m_Fade = value;
                }
            }

            internal Color color
            {
                [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
                get => MeasuredGrid(nameof(color)) ? m_Color : default;
                [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
                set
                {
                    if (!MeasuredGrid(nameof(color))) return;
                    m_Color = value;
                }
            }

            internal Vector3 pivot
            {
                [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
                get => MeasuredGrid(nameof(pivot)) ? m_Pivot : default;
                [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
                set
                {
                    if (!MeasuredGrid(nameof(pivot))) return;
                    m_Pivot = value;
                }
            }

            internal Vector2 size
            {
                [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
                get => MeasuredGrid(nameof(size)) ? m_Size : default;
                [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
                set
                {
                    if (!MeasuredGrid(nameof(size))) return;
                    m_Size = value;
                }
            }

            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            internal DrawGridParameters PrepareGridRender(int gridID, float opacity)
            {
                if (!MeasuredGrid(nameof(PrepareGridRender))) return default;
                DrawGridParameters parameters = default;
                parameters.gridID = gridID;
                parameters.pivot = pivot;
                parameters.color = color;
                parameters.color.a = fade.faded * opacity;
                parameters.size = size;
                return parameters;
            }
        }

        internal static PrefColor kViewGridColor = new PrefColor("Scene/Grid", 0.5f, 0.5f, 0.5f, 0.4f);
        static float k_AngleThresholdForOrthographicGrid = 0.15f;

        [SerializeField]
        Grid xGrid = new Grid();

        [SerializeField]
        Grid yGrid = new Grid();

        [SerializeField]
        Grid zGrid = new Grid();

        [SerializeField]
        bool m_ShowGrid = defaultShowGrid;

        [SerializeField]
        GridRenderAxis m_GridAxis = defaultRenderAxis;

        [SerializeField]
        float m_gridOpacity = defaultGridOpacity;

        public SceneViewGrid()
        {
            if (!Compat.SceneViewHelpersMeasured)
                Stubs.NotImplemented("UnityEditor.SceneViewGrid.ctor");
        }

        internal bool showGrid
        {
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            get => Measured(nameof(showGrid)) ? m_ShowGrid : default;
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            set
            {
                if (!Measured(nameof(showGrid))) return;
                if (value == m_ShowGrid)
                    return;
                m_ShowGrid = value;
                m_GridVisibilityChanged?.Invoke(m_ShowGrid);
            }
        }

        internal float gridOpacity
        {
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            get => Measured(nameof(gridOpacity)) ? m_gridOpacity : default;
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            set
            {
                if (!Measured(nameof(gridOpacity))) return;
                m_gridOpacity = Mathf.Clamp01(value);
            }
        }

        internal GridRenderAxis gridAxis
        {
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            get => Measured(nameof(gridAxis)) ? m_GridAxis : default;
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            set
            {
                if (!Measured(nameof(gridAxis))) return;
                if (m_GridAxis == value) return;
                m_GridAxis = value;
                m_GridRenderAxisChanged?.Invoke(value);
            }
        }

        internal Grid activeGrid
        {
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            get
            {
                if (!Measured(nameof(activeGrid))) return default;
                if (gridAxis == GridRenderAxis.X)
                    return xGrid;
                if (gridAxis == GridRenderAxis.Y)
                    return yGrid;
                if (gridAxis == GridRenderAxis.Z)
                    return zGrid;
                return yGrid;
            }
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void UpdateGridColor()
        {
            if (!Measured(nameof(UpdateGridColor))) return;
            xGrid.color = yGrid.color = zGrid.color = kViewGridColor;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void OnEnable(SceneView view)
        {
            if (!Measured(nameof(OnEnable))) return;
            UpdateGridColor();

            GridSettings.sizeChanged += GridSizeChanged;

            xGrid.fade.valueChanged.AddListener(view.Repaint);
            yGrid.fade.valueChanged.AddListener(view.Repaint);
            zGrid.fade.valueChanged.AddListener(view.Repaint);
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void OnDisable(SceneView view)
        {
            if (!Measured(nameof(OnDisable))) return;
            GridSettings.sizeChanged -= GridSizeChanged;

            xGrid.fade.valueChanged.RemoveListener(view.Repaint);
            yGrid.fade.valueChanged.RemoveListener(view.Repaint);
            zGrid.fade.valueChanged.RemoveListener(view.Repaint);
        }

        void GridSizeChanged(Vector3 size)
        {
            SetPivot(GridRenderAxis.X, Snapping.Snap(GetPivot(GridRenderAxis.X), GridSettings.size));
            SetPivot(GridRenderAxis.Y, Snapping.Snap(GetPivot(GridRenderAxis.Y), GridSettings.size));
            SetPivot(GridRenderAxis.Z, Snapping.Snap(GetPivot(GridRenderAxis.Z), GridSettings.size));
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void SetAllGridsPivot(Vector3 pivot)
        {
            if (!Measured(nameof(SetAllGridsPivot))) return;
            xGrid.pivot = pivot;
            yGrid.pivot = pivot;
            zGrid.pivot = pivot;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void SetPivot(GridRenderAxis axis, Vector3 pivot)
        {
            if (!Measured(nameof(SetPivot))) return;
            if (axis == GridRenderAxis.X)
                xGrid.pivot = pivot;
            else if (axis == GridRenderAxis.Y)
                yGrid.pivot = pivot;
            else if (axis == GridRenderAxis.Z)
                zGrid.pivot = pivot;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal Vector3 GetPivot(GridRenderAxis axis)
        {
            if (!Measured(nameof(GetPivot))) return default;
            if (axis == GridRenderAxis.X)
                return xGrid.pivot;
            if (axis == GridRenderAxis.Y)
                return yGrid.pivot;
            if (axis == GridRenderAxis.Z)
                return zGrid.pivot;
            return Vector3.zero;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void ResetPivot(GridRenderAxis axis)
        {
            if (!Measured(nameof(ResetPivot))) return;
            if (axis == GridRenderAxis.X)
                xGrid.pivot = Vector3.zero;
            else if (axis == GridRenderAxis.Y)
                yGrid.pivot = Vector3.zero;
            else if (axis == GridRenderAxis.Z)
                zGrid.pivot = Vector3.zero;
            else if (axis == GridRenderAxis.All)
                xGrid.pivot = yGrid.pivot = zGrid.pivot = Vector3.zero;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void UpdateGridsVisibility(Quaternion rotation, bool orthoMode)
        {
            if (!Measured(nameof(UpdateGridsVisibility))) return;
            bool showX = false, showY = false, showZ = false;

            if (showGrid)
            {
                if (orthoMode)
                {
                    Vector3 fwd = rotation * Vector3.forward;

                    if (fwd == Vector3.up || fwd == Vector3.down)
                        showY = true;
                    else if (fwd == Vector3.left || fwd == Vector3.right)
                        showX = true;
                    else if (fwd == Vector3.forward || fwd == Vector3.back)
                        showZ = true;
                }

                if (!showX && !showY && !showZ)
                {
                    showX = (gridAxis == GridRenderAxis.X || gridAxis == GridRenderAxis.All);
                    showY = (gridAxis == GridRenderAxis.Y || gridAxis == GridRenderAxis.All);
                    showZ = (gridAxis == GridRenderAxis.Z || gridAxis == GridRenderAxis.All);
                }
            }

            xGrid.fade.target = showX;
            yGrid.fade.target = showY;
            zGrid.fade.target = showZ;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void SkipFading()
        {
            if (!Measured(nameof(SkipFading))) return;
            xGrid.fade.SkipFading();
            yGrid.fade.SkipFading();
            zGrid.fade.SkipFading();
        }

        void ApplySnapConstraintsInPerspectiveMode()
        {
            switch (gridAxis)
            {
                case GridRenderAxis.X:
                    ApplySnapConstraintsOnXAxis();
                    break;
                case GridRenderAxis.Y:
                    ApplySnapConstraintsOnYAxis();
                    break;
                case GridRenderAxis.Z:
                    ApplySnapConstraintsOnZAxis();
                    break;
            }
        }

        void ApplySnapConstraintsInOrthogonalMode()
        {
            if (xGrid.fade.target)
                ApplySnapConstraintsOnXAxis();
            if (yGrid.fade.target)
                ApplySnapConstraintsOnYAxis();
            if (zGrid.fade.target)
                ApplySnapConstraintsOnZAxis();
        }

        void ApplySnapConstraintsOnXAxis()
        {
            Vector3 grid = GridSettings.size;
            xGrid.size = new Vector2(grid.y, grid.z);
        }

        void ApplySnapConstraintsOnYAxis()
        {
            Vector3 grid = GridSettings.size;
            yGrid.size = new Vector2(grid.z, grid.x);
        }

        void ApplySnapConstraintsOnZAxis()
        {
            Vector3 grid = GridSettings.size;
            zGrid.size = new Vector2(grid.x, grid.y);
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal DrawGridParameters PrepareGridRender(Camera camera, Vector3 pivot, Quaternion rotation,
            float size, bool orthoMode)
        {
            if (!Measured(nameof(PrepareGridRender))) return default;
            UpdateGridsVisibility(rotation, orthoMode);

            if (orthoMode)
            {
                ApplySnapConstraintsInOrthogonalMode();
                return PrepareGridRenderOrthogonalMode(camera, pivot, rotation, size);
            }

            ApplySnapConstraintsInPerspectiveMode();
            return PrepareGridRenderPerspectiveMode(camera, pivot, rotation, size);
        }

        DrawGridParameters PrepareGridRenderPerspectiveMode(Camera camera, Vector3 pivot, Quaternion rotation,
            float size)
        {
            DrawGridParameters parameters = default;

            switch (gridAxis)
            {
                case GridRenderAxis.X:
                    parameters = xGrid.PrepareGridRender(0, gridOpacity);
                    break;
                case GridRenderAxis.Y:
                    parameters = yGrid.PrepareGridRender(1, gridOpacity);
                    break;
                case GridRenderAxis.Z:
                    parameters = zGrid.PrepareGridRender(2, gridOpacity);
                    break;
            }

            return parameters;
        }

        DrawGridParameters PrepareGridRenderOrthogonalMode(Camera camera, Vector3 pivot, Quaternion rotation,
            float size)
        {
            Vector3 direction = camera.transform.TransformDirection(new Vector3(0f, 0f, 1f));

            DrawGridParameters parameters = default;

            if (xGrid.fade.target && Mathf.Abs(direction.x) >= k_AngleThresholdForOrthographicGrid)
                parameters = xGrid.PrepareGridRender(0, gridOpacity);
            else if (yGrid.fade.target && Mathf.Abs(direction.y) >= k_AngleThresholdForOrthographicGrid)
                parameters = yGrid.PrepareGridRender(1, gridOpacity);
            else if (zGrid.fade.target && Mathf.Abs(direction.z) >= k_AngleThresholdForOrthographicGrid)
                parameters = zGrid.PrepareGridRender(2, gridOpacity);

            return parameters;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void Reset()
        {
            if (!Measured(nameof(Reset))) return;
            gridOpacity = defaultGridOpacity;
            showGrid = defaultShowGrid;
            gridAxis = defaultRenderAxis;
        }

        internal static void ResetDomainState()
        {
            kViewGridColor = new PrefColor("Scene/Grid", 0.5f, 0.5f, 0.5f, 0.4f);
        }
    }
}
