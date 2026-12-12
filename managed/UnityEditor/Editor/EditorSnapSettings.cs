using System;
using Unbound.Runtime;
using UnityEditor.EditorTools;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>
    /// Lazy-loading <see cref="EditorPrefs"/>-backed boolean value (matches Unity 6000.0.71f1,
    /// <c>tests/projects/editorsnapmenu</c> <c>saved.bool.*</c>).
    /// </summary>
    internal partial class SavedBool
    {
        bool m_Value;
        readonly string m_Name;
        bool m_Loaded;

        static bool Measured(string member)
        {
            if (Compat.EditorSnapMenuMeasured) return true;
            Stubs.NotImplemented("UnityEditor.SavedBool." + member);
            return false;
        }

        public SavedBool(string name, bool value)
        {
            if (!Measured("ctor")) return;
            m_Name = name;
            m_Loaded = false;
            m_Value = value;
        }

        void Load()
        {
            if (m_Loaded) return;
            m_Loaded = true;
            m_Value = EditorPrefs.GetBool(m_Name, m_Value);
        }

        public bool value
        {
            get
            {
                if (!Measured(nameof(value))) return default;
                Load();
                return m_Value;
            }
            set
            {
                if (!Measured(nameof(value))) return;
                Load();
                if (m_Value == value) return;
                m_Value = value;
                EditorPrefs.SetBool(m_Name, value);
            }
        }

        public static implicit operator bool(SavedBool s) => s.value;
    }

    /// <summary>
    /// Lazy-loading <see cref="EditorPrefs"/>-backed float value (matches Unity 6000.0.71f1,
    /// <c>tests/projects/editorsnapmenu</c> <c>saved.float.*</c>).
    /// </summary>
    internal partial class SavedFloat
    {
        float m_Value;
        readonly string m_Name;
        bool m_Loaded;

        static bool Measured(string member)
        {
            if (Compat.EditorSnapMenuMeasured) return true;
            Stubs.NotImplemented("UnityEditor.SavedFloat." + member);
            return false;
        }

        public SavedFloat(string name, float value)
        {
            if (!Measured("ctor")) return;
            m_Name = name;
            m_Loaded = false;
            m_Value = value;
        }

        void Load()
        {
            if (m_Loaded) return;
            m_Loaded = true;
            m_Value = EditorPrefs.GetFloat(m_Name, m_Value);
        }

        public float value
        {
            get
            {
                if (!Measured(nameof(value))) return default;
                Load();
                return m_Value;
            }
            set
            {
                if (!Measured(nameof(value))) return;
                Load();
                if (m_Value == value) return;
                m_Value = value;
                EditorPrefs.SetFloat(m_Name, value);
            }
        }

        public static implicit operator float(SavedFloat s) => s.value;
    }

    /// <summary>
    /// Lazy-loading <see cref="EditorPrefs"/>-backed integer value (matches Unity 6000.0.71f1,
    /// <c>tests/projects/editorsnapmenu</c> <c>saved.int.*</c>).
    /// </summary>
    internal partial class SavedInt
    {
        int m_Value;
        readonly string m_Name;
        bool m_Loaded;

        static bool Measured(string member)
        {
            if (Compat.EditorSnapMenuMeasured) return true;
            Stubs.NotImplemented("UnityEditor.SavedInt." + member);
            return false;
        }

        public SavedInt(string name, int value)
        {
            if (!Measured("ctor")) return;
            m_Name = name;
            m_Loaded = false;
            m_Value = value;
        }

        void Load()
        {
            if (m_Loaded) return;
            m_Loaded = true;
            m_Value = EditorPrefs.GetInt(m_Name, m_Value);
        }

        public int value
        {
            get
            {
                if (!Measured(nameof(value))) return default;
                Load();
                return m_Value;
            }
            set
            {
                if (!Measured(nameof(value))) return;
                Load();
                if (m_Value == value) return;
                m_Value = value;
                EditorPrefs.SetInt(m_Name, value);
            }
        }

        public static implicit operator int(SavedInt s) => s.value;
    }

    [Serializable]
    internal partial class SnapSettings
    {
        public const bool defaultGridSnapEnabled = true;
        public const float defaultRotation = 15f;
        public const float defaultScale = 1f;

        [SerializeField]
        bool m_SnapToGrid = defaultGridSnapEnabled;

        [SerializeField]
        float m_Rotation = defaultRotation;

        [SerializeField]
        float m_Scale = defaultScale;

        static bool Measured(string member)
        {
            if (Compat.EditorSnapMenuMeasured) return true;
            Stubs.NotImplemented("UnityEditor.SnapSettings." + member);
            return false;
        }

        public SnapSettings()
        {
            Measured("ctor");
        }

        public bool snapToGrid
        {
            get => Measured(nameof(snapToGrid)) && m_SnapToGrid;
            set { if (Measured(nameof(snapToGrid))) m_SnapToGrid = value; }
        }

        public float rotation
        {
            get => Measured(nameof(rotation)) ? m_Rotation : default;
            set { if (Measured(nameof(rotation))) m_Rotation = value; }
        }

        public float scale
        {
            get => Measured(nameof(scale)) ? m_Scale : default;
            set { if (Measured(nameof(scale))) m_Scale = value; }
        }
    }

    /// <summary>
    /// Scene-view grid and incremental snap settings (matches Unity 6000.0.71f1,
    /// <c>tests/projects/editorsnapmenu</c> <c>ess.*</c>).
    /// </summary>
    public static partial class EditorSnapSettings
    {
        static bool s_SnapEnabled;
        static SnapSettings s_SnapSettings;
        static SnapSettings Settings => s_SnapSettings ??= new SnapSettings();

        static bool Measured(string member)
        {
            if (Compat.EditorSnapMenuMeasured) return true;
            Stubs.NotImplemented("UnityEditor.EditorSnapSettings." + member);
            return false;
        }

        internal static Action<float> rotateChanged;
        internal static Action<float> scaleChanged;

        static Action s_GridSnapEnabledChanged;
        static Action s_SnapEnabledChanged;

        public static event Action gridSnapEnabledChanged
        {
            add
            {
                if (!Measured(nameof(gridSnapEnabledChanged))) return;
                s_GridSnapEnabledChanged += value;
            }
            remove => s_GridSnapEnabledChanged -= value;
        }

        public static event Action snapEnabledChanged
        {
            add
            {
                if (!Measured(nameof(snapEnabledChanged))) return;
                s_SnapEnabledChanged += value;
            }
            remove => s_SnapEnabledChanged -= value;
        }

        internal static bool activeToolGridSnapEnabled
        {
            get
            {
                if (!Measured(nameof(activeToolGridSnapEnabled))) return default;
                if (Compat.EditorToolsManagerMeasured)
                {
                    var active = EditorToolManager.activeTool;
                    return active != null && active.gridSnapEnabled;
                }
                if (ToolManager.activeToolType == null) return false;
                if (Tools.pivotRotation != PivotRotation.Global) return false;
                var current = Tools.current;
                return current == Tool.Move || current == Tool.Transform;
            }
        }

        public static bool gridSnapEnabled
        {
            [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
            get => Measured(nameof(gridSnapEnabled)) && Settings.snapToGrid;
            [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
            set
            {
                if (!Measured(nameof(gridSnapEnabled))) return;
                Settings.snapToGrid = value;
                s_GridSnapEnabledChanged?.Invoke();
            }
        }

        public static bool snapEnabled
        {
            [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
            get
            {
                if (!Measured(nameof(snapEnabled))) return default;
                return EditorGUI.actionKey ? !s_SnapEnabled : s_SnapEnabled;
            }
            [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
            set
            {
                if (!Measured(nameof(snapEnabled))) return;
                if (snapEnabled != value)
                {
                    s_SnapEnabled = value;
                    s_SnapEnabledChanged?.Invoke();
                }
            }
        }

        public static bool gridSnapActive
        {
            [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
            get => Measured(nameof(gridSnapActive)) && activeToolGridSnapEnabled && gridSnapEnabled && snapEnabled;
        }

        internal static bool vertexSnapActive
        {
            get => Measured(nameof(vertexSnapActive)) && Tools.vertexDragging;
        }

        internal static bool hotkeyActive
        {
            get => Measured(nameof(hotkeyActive)) && EditorGUI.actionKey;
        }

        public static bool incrementalSnapActive
        {
            [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
            get => Measured(nameof(incrementalSnapActive)) && !gridSnapActive && snapEnabled;
        }

        public static Vector3 gridSize
        {
            [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
            get => Measured(nameof(gridSize)) ? GridSettings.size : default;
            [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
            set
            {
                if (!Measured(nameof(gridSize))) return;
                if (GridSettings.size != value)
                    GridSettings.size = value;
            }
        }

        public static Vector3 move
        {
            [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
            get => Measured(nameof(move)) ? gridSize : default;
            [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
            set
            {
                if (!Measured(nameof(move))) return;
                gridSize = value;
            }
        }

        public static float rotate
        {
            [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
            get => Measured(nameof(rotate)) ? Settings.rotation : default;
            [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
            set
            {
                if (!Measured(nameof(rotate))) return;
                if (Settings.rotation != value)
                {
                    Settings.rotation = value;
                    rotateChanged?.Invoke(value);
                }
            }
        }

        public static float scale
        {
            [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
            get => Measured(nameof(scale)) ? Settings.scale : default;
            [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
            set
            {
                if (!Measured(nameof(scale))) return;
                if (Settings.scale != value)
                {
                    Settings.scale = value;
                    scaleChanged?.Invoke(value);
                }
            }
        }

        [Unbound.ImplementedIn(Compat.EditorSnapMenuFamily)]
        public static void ResetSnapSettings()
        {
            if (!Measured(nameof(ResetSnapSettings))) return;
            s_SnapSettings = new SnapSettings();
        }
    }

    /// <summary>
    /// Persistent Scene-view grid spacing and power-of-two multiplier (matches Unity 6000.0.71f1,
    /// <c>tests/projects/editorsnapmenu</c> <c>grid.*</c>).
    /// </summary>
    internal static partial class GridSettings
    {
        const float k_GridSizeMin = 0f;
        const float k_GridSizeMax = 1024f;
        const int k_DefaultMultiplier = 0;

        public const float defaultGridSize = 1f;

        static SavedFloat s_GridSizeX;
        static SavedFloat s_GridSizeY;
        static SavedFloat s_GridSizeZ;
        static SavedInt s_GridMultiplier;

        static bool Measured(string member)
        {
            if (Compat.EditorSnapMenuMeasured) return true;
            Stubs.NotImplemented("UnityEditor.GridSettings." + member);
            return false;
        }

        static void EnsurePrefs()
        {
            s_GridSizeX ??= new SavedFloat("GridSizeX", defaultGridSize);
            s_GridSizeY ??= new SavedFloat("GridSizeY", defaultGridSize);
            s_GridSizeZ ??= new SavedFloat("GridSizeZ", defaultGridSize);
            s_GridMultiplier ??= new SavedInt("GridMultiplier", k_DefaultMultiplier);
        }

        static Vector3 rawSize
        {
            get
            {
                EnsurePrefs();
                return new Vector3(s_GridSizeX, s_GridSizeY, s_GridSizeZ);
            }
        }

        static Action<Vector3> s_SizeChanged;

        internal static event Action<Vector3> sizeChanged
        {
            add
            {
                if (!Measured(nameof(sizeChanged))) return;
                s_SizeChanged += value;
            }
            remove => s_SizeChanged -= value;
        }

        internal static bool linked =>
            Measured(nameof(linked)) && Mathf.Approximately(size.x, size.y) && Mathf.Approximately(size.x, size.z);

        public static Vector3 size
        {
            get
            {
                if (!Measured(nameof(size))) return default;
                EnsurePrefs();
                return ApplyMultiplier(rawSize, s_GridMultiplier);
            }
            set
            {
                if (!Measured(nameof(size))) return;
                if (size == value) return;
                ResetSizeMultiplier();
                EnsurePrefs();
                s_GridSizeX.value = Mathf.Min(k_GridSizeMax, Mathf.Max(k_GridSizeMin, value.x));
                s_GridSizeY.value = Mathf.Min(k_GridSizeMax, Mathf.Max(k_GridSizeMin, value.y));
                s_GridSizeZ.value = Mathf.Min(k_GridSizeMax, Mathf.Max(k_GridSizeMin, value.z));
                s_SizeChanged?.Invoke(size);
            }
        }

        internal static int sizeMultiplier
        {
            get
            {
                if (!Measured(nameof(sizeMultiplier))) return default;
                EnsurePrefs();
                return s_GridMultiplier.value;
            }
            set
            {
                if (!Measured(nameof(sizeMultiplier))) return;
                EnsurePrefs();
                s_GridMultiplier.value = value;
                s_SizeChanged?.Invoke(size);
            }
        }

        internal static void ResetSizeMultiplier()
        {
            if (!Measured(nameof(ResetSizeMultiplier))) return;
            EnsurePrefs();
            s_GridMultiplier.value = k_DefaultMultiplier;
        }

        static Vector3 ApplyMultiplier(Vector3 value, int mul)
        {
            if (mul > 0)
            {
                for (int i = 0; i < mul; i++) value *= 2f;
            }
            else if (mul < 0)
            {
                for (int i = 0; i > mul; i--) value /= 2f;
            }
            return value;
        }

        public static void ResetGridSettings()
        {
            if (!Measured(nameof(ResetGridSettings))) return;
            size = new Vector3(defaultGridSize, defaultGridSize, defaultGridSize);
        }

        /// <summary>Resets cached <see cref="SavedFloat"/>/<see cref="SavedInt"/> wrappers for test isolation.</summary>
        internal static void ResetPrefCachesForTests()
        {
            s_GridSizeX = null;
            s_GridSizeY = null;
            s_GridSizeZ = null;
            s_GridMultiplier = null;
        }
    }

    /// <summary>
    /// Grid snapping delegate hooks and selection snap helper (matches Unity 6000.0.71f1,
    /// <c>tests/projects/editorsnapmenu</c> <c>gridsnap.*</c>).
    /// </summary>
    internal static partial class GridSnapping
    {
        public static Func<Vector3, Vector3> snapPosition;
        public static Func<bool> activeFunc;

        static bool Measured(string member)
        {
            if (Compat.EditorSnapMenuMeasured) return true;
            Stubs.NotImplemented("UnityEditor.GridSnapping." + member);
            return false;
        }

        public static bool active => Measured(nameof(active)) && activeFunc != null && activeFunc();

        public static Vector3 Snap(Vector3 position)
        {
            if (!Measured(nameof(Snap))) return default;
            return snapPosition != null ? snapPosition(position) : position;
        }

        public static void SnapSelectionToGrid(SnapAxis axis = SnapAxis.All)
        {
            if (!Measured(nameof(SnapSelectionToGrid))) return;
            var selections = Selection.transforms;
            if (selections != null && selections.Length > 0)
            {
                Undo.RecordObjects(selections, L10n.Tr("Snap to Grid"));
                Handles.SnapToGrid(selections, axis);
            }
        }
    }
}
