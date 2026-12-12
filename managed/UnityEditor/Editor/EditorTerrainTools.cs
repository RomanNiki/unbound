using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEditor.EditorTools;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityEditor
{
    /// <summary>Annotation window terrain debug warning preference (matches Unity 6000.0.71f1,
    /// <c>tests/projects/terraindetailclamped</c>).</summary>
    internal partial class AnnotationWindow : EditorWindow
    {
        static SavedBool s_ShowTerrainDebugWarnings;

        static SavedBool ShowTerrainDebugWarningsPref =>
            s_ShowTerrainDebugWarnings ??= new SavedBool("Terrain.ShowDebugWarnings", true);

        [Unbound.Stub]
        public AnnotationWindow()
        {
            Stubs.NotImplemented("UnityEditor.AnnotationWindow.ctor");
        }

        public static bool ShowTerrainDebugWarnings
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            get
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.AnnotationWindow.ShowTerrainDebugWarnings");
                    return default;
                }
                return ShowTerrainDebugWarningsPref.value;
            }
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            set
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.AnnotationWindow.ShowTerrainDebugWarnings");
                    return;
                }
                ShowTerrainDebugWarningsPref.value = value;
            }
        }

        internal static void ClearDomainState() => s_ShowTerrainDebugWarnings = null;
    }

    /// <summary>Internal Terrain Editor helpers (matches Unity 6000.0.71f1,
    /// <c>tests/projects/terraintoolsstatic</c>).</summary>
    internal partial class TerrainEditorUtility
    {
        public TerrainEditorUtility()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainEditorUtility.ctor");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        internal static void RemoveTree(Terrain terrain, int index)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainEditorUtility.RemoveTree");
                return;
            }
            TerrainData terrainData = terrain.terrainData;
            if (terrainData == null)
                return;
            Undo.RegisterCompleteObjectUndo(terrainData, "Remove tree");
            terrainData.RemoveTreePrototype(index);
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        internal static void RemoveDetail(Terrain terrain, int index)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainEditorUtility.RemoveDetail");
                return;
            }
            TerrainData terrainData = terrain.terrainData;
            if (terrainData == null)
                return;
            Undo.RegisterCompleteObjectUndo(terrainData, "Remove detail object");
            terrainData.RemoveDetailPrototype(index);
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        internal static bool IsLODTreePrototype(GameObject prefab)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainEditorUtility.IsLODTreePrototype");
                return default;
            }
            return prefab != null && prefab.GetComponent<LODGroup>() != null;
        }
    }

    /// <summary>Internal Terrain Inspector tree prototype queries (matches Unity 6000.0.71f1,
    /// <c>tests/projects/terraintoolsstatic</c>). <c>GetTreePlacementSize</c> and
    /// <c>CheckTreeDistance</c> remain stubs.</summary>
    internal static partial class TerrainInspectorUtil
    {
        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static int GetPrototypeCount(TerrainData terrainData)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainInspectorUtil.GetPrototypeCount");
                return default;
            }
            if (terrainData == null) throw new ArgumentNullException(nameof(terrainData));
            return terrainData.treePrototypes.Length;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static bool PrototypeIsRenderable(TerrainData terrainData, int prototypeIndex)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainInspectorUtil.PrototypeIsRenderable");
                return default;
            }
            return terrainData != null && terrainData.TryGetTreePrototypeBounds(prototypeIndex, out _);
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static Vector3 GetPrototypeExtent(TerrainData terrainData, int prototypeIndex)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainInspectorUtil.GetPrototypeExtent");
                return default;
            }
            return terrainData != null && terrainData.TryGetTreePrototypeBounds(prototypeIndex, out var extent)
                ? extent
                : new Vector3(float.NaN, float.NaN, float.NaN);
        }

        internal static TerrainData.TreePrototypeBoundsSnapshot[] SnapshotPrototypeBounds(TreePrototype[] prototypes)
        {
            if (prototypes == null || prototypes.Length == 0)
                return Array.Empty<TerrainData.TreePrototypeBoundsSnapshot>();
            var snapshots = new TerrainData.TreePrototypeBoundsSnapshot[prototypes.Length];
            for (int i = 0; i < prototypes.Length; i++)
            {
                if (TryComputePrototypeBounds(prototypes[i]?.prefab, out var bounds))
                {
                    snapshots[i] = new TerrainData.TreePrototypeBoundsSnapshot
                    {
                        Renderable = true,
                        Extent = bounds.extents,
                    };
                }
                else
                {
                    snapshots[i] = new TerrainData.TreePrototypeBoundsSnapshot
                    {
                        Renderable = false,
                        Extent = new Vector3(float.NaN, float.NaN, float.NaN),
                    };
                }
            }
            return snapshots;
        }

        static bool TryComputePrototypeBounds(GameObject prefab, out Bounds combined)
        {
            combined = default;
            if (prefab == null) return false;

            var root = prefab.transform;
            bool hasBounds = false;

            var lodGroup = prefab.GetComponent<LODGroup>();
            if (lodGroup != null)
            {
                var lods = lodGroup.GetLODs();
                for (int i = 0; i < lods.Length; i++)
                {
                    var renderers = lods[i].renderers;
                    if (renderers == null) continue;
                    for (int r = 0; r < renderers.Length; r++)
                    {
                        if (renderers[r] is MeshRenderer mr && mr != null)
                            AccumulateMeshBounds(mr, root, ref hasBounds, ref combined);
                    }
                }
                return hasBounds;
            }

            var rootMr = prefab.GetComponent<MeshRenderer>();
            if (rootMr != null)
                AccumulateMeshBounds(rootMr, root, ref hasBounds, ref combined);
            return hasBounds;
        }

        static bool HasRenderableMaterial(MeshRenderer mr)
        {
            var mats = mr.sharedMaterials;
            if (mats == null || mats.Length == 0) return false;
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] == null) return false;
            }
            return true;
        }

        static Matrix4x4 RelativeToRootScaled(Transform target, Transform root)
        {
            Matrix4x4 rel = Matrix4x4.identity;
            Transform cur = target;
            while (cur != null && cur != root)
            {
                rel = Matrix4x4.TRS(cur.localPosition, cur.localRotation, cur.localScale) * rel;
                cur = cur.parent;
            }
            if (cur != root)
                rel = root.worldToLocalMatrix * target.localToWorldMatrix;
            return Matrix4x4.Scale(root.localScale) * rel;
        }

        static void AccumulateMeshBounds(MeshRenderer mr, Transform root, ref bool hasBounds, ref Bounds combined)
        {
            if (!HasRenderableMaterial(mr)) return;
            var mf = mr.GetComponent<MeshFilter>();
            var mesh = mf != null ? mf.sharedMesh : null;
            if (mesh == null) return;
            var local = mesh.bounds;
            var matrix = RelativeToRootScaled(mr.transform, root);
            var transformed = TransformBounds(matrix, local);
            if (!hasBounds)
            {
                combined = transformed;
                hasBounds = true;
            }
            else
            {
                combined.Encapsulate(transformed);
            }
        }

        static Bounds TransformBounds(Matrix4x4 matrix, Bounds local)
        {
            var center = matrix.MultiplyPoint3x4(local.center);
            var ext = local.extents;
            var axisX = new Vector3(Mathf.Abs(matrix.m00), Mathf.Abs(matrix.m10), Mathf.Abs(matrix.m20));
            var axisY = new Vector3(Mathf.Abs(matrix.m01), Mathf.Abs(matrix.m11), Mathf.Abs(matrix.m21));
            var axisZ = new Vector3(Mathf.Abs(matrix.m02), Mathf.Abs(matrix.m12), Mathf.Abs(matrix.m22));
            var extents = axisX * ext.x + axisY * ext.y + axisZ * ext.z;
            return new Bounds(center, extents * 2f);
        }
    }
    internal static class TerrainInspectorLookup
    {
        static readonly System.Reflection.FieldInfo s_ActiveInstanceField =
            typeof(Editor).Assembly.GetType("UnityEditor.TerrainInspector")?
                .GetField("s_activeTerrainInspectorInstance", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        static readonly System.Reflection.MethodInfo s_ShowBrushesMethod =
            typeof(Editor).Assembly.GetType("UnityEditor.TerrainInspector")?
                .GetMethod("ShowBrushes", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);

        internal static object ActiveInstance => s_ActiveInstanceField?.GetValue(null);

        internal static void ShowBrushes(object inspector, int spacing, bool showBrushes, bool showBrushEditor, bool showBrushSize, bool showBrushStrength, int textureResolutionPerTile)
        {
            s_ShowBrushesMethod?.Invoke(inspector, new object[] { spacing, showBrushes, showBrushEditor, showBrushSize, showBrushStrength, textureResolutionPerTile });
        }
    }
}

namespace UnityEditor.TerrainTools
{
    [Flags]
    public enum BrushGUIEditFlags
    {
        None = 0,
        Select = 1,
        Inspect = 2,
        Size = 4,
        Opacity = 8,
        SelectAndInspect = 3,
        All = 15,
    }

    [Flags]
    public enum RepaintFlags
    {
        UI = 1,
        Scene = 2,
    }

    public enum TerrainCategory
    {
        Sculpt = 0,
        Materials = 1,
        Foliage = 2,
        NeighborTerrains = 3,
        CustomBrushes = 4,
    }

    public partial interface IOnInspectorGUI
    {
        void ShowBrushesGUI(int spacing = 5, BrushGUIEditFlags flags = BrushGUIEditFlags.All, int textureResolutionPerTile = 0);
        void Repaint(RepaintFlags flags = RepaintFlags.UI);
    }

    public partial interface IOnPaint
    {
        [Obsolete("IOnPaint.RepaintAllInspectors has been deprecated. Use IOnPaint.Repaint instead")]
        void RepaintAllInspectors();
        void Repaint(RepaintFlags flags = RepaintFlags.UI);
        Texture brushTexture { get; }
        Vector2 uv { get; }
        float brushStrength { get; }
        float brushSize { get; }
        bool hitValidTerrain { get; }
        RaycastHit raycastHit { get; }
    }

    public partial interface IOnSceneGUI
    {
        void Repaint(RepaintFlags flags = RepaintFlags.UI);
        SceneView sceneView { get; }
        Texture brushTexture { get; }
        float brushStrength { get; }
        float brushSize { get; }
        bool hitValidTerrain { get; }
        RaycastHit raycastHit { get; }
        int controlId { get; }
    }

    internal partial interface ITerrainPaintTool
    {
        string GetName();
        string GetDescription();
        void OnEnable();
        void OnDisable();
        void OnEnterToolMode();
        void OnExitToolMode();
        void OnSceneGUI(Terrain terrain, IOnSceneGUI editContext);
        void OnRenderBrushPreview(Terrain terrain, IOnSceneGUI editContext);
        void OnInspectorGUI(Terrain terrain, IOnInspectorGUI editContext);
        bool OnPaint(Terrain terrain, IOnPaint editContext);
    }

    internal partial interface ITerrainPaintToolWithOverlays : ITerrainPaintTool
    {
        [Obsolete("Use OnToolSettingsGUI without the overlays boolean")]
        void OnToolSettingsGUI(Terrain terrain, IOnInspectorGUI editContext, bool overlays);
        void OnToolSettingsGUI(Terrain terrain, IOnInspectorGUI editorContext);
        [Obsolete("Use OnInspectorGUI without the overlays boolean")]
        void OnInspectorGUI(Terrain terrain, IOnInspectorGUI editContext, bool overlays);
        string OnIcon { get; }
        string OffIcon { get; }
        int IconIndex
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            get
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.ITerrainPaintToolWithOverlays.IconIndex");
                    return default;
                }
                return 0;
            }
        }

        TerrainCategory Category
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            get
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.ITerrainPaintToolWithOverlays.Category");
                    return default;
                }
                return TerrainCategory.CustomBrushes;
            }
        }

        bool HasBrushMask
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            get
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.ITerrainPaintToolWithOverlays.HasBrushMask");
                    return default;
                }
                return false;
            }
        }

        bool HasBrushAttributes
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            get
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.ITerrainPaintToolWithOverlays.HasBrushAttributes");
                    return default;
                }
                return false;
            }
        }

        bool HasToolSettings
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            get
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.ITerrainPaintToolWithOverlays.HasToolSettings");
                    return default;
                }
                return false;
            }
        }
    }

    /// <summary>Legacy terrain paint tool base class (matches Unity 6000.0.71f1,
    /// <c>tests/projects/terraintoolsstatic</c>).</summary>
    public abstract partial class TerrainPaintTool<T> : ScriptableSingleton<T>, ITerrainPaintTool where T : TerrainPaintTool<T>
    {
        protected TerrainPaintTool()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintTool<T>.ctor");
        }

        public abstract string GetName();
        public abstract string GetDescription();

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnEnable()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintTool<T>.OnEnable");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnDisable()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintTool<T>.OnDisable");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnEnterToolMode()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintTool<T>.OnEnterToolMode");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnExitToolMode()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintTool<T>.OnExitToolMode");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnSceneGUI(Terrain terrain, IOnSceneGUI editContext)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintTool<T>.OnSceneGUI");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnRenderBrushPreview(Terrain terrain, IOnSceneGUI editContext)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintTool<T>.OnRenderBrushPreview");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnInspectorGUI(Terrain terrain, IOnInspectorGUI editContext)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintTool<T>.OnInspectorGUI");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation returns false")]
        public virtual bool OnPaint(Terrain terrain, IOnPaint editContext)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintTool<T>.OnPaint");
                return default;
            }
            return false;
        }
    }

    /// <summary>Overlay-enabled terrain paint tool base class (matches Unity 6000.0.71f1,
    /// <c>tests/projects/terraintoolsstatic</c>).</summary>
    public abstract partial class TerrainPaintToolWithOverlaysBase : EditorTool, ITerrainPaintToolWithOverlays
    {
        Terrain m_Terrain;

        protected TerrainPaintToolWithOverlaysBase()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.ctor");
        }

        public virtual string OnIcon
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            get
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnIcon");
                    return default;
                }
                return "TerrainOverlays/CustomBrushes_On.png";
            }
        }

        public virtual string OffIcon
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            get
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OffIcon");
                    return default;
                }
                return "TerrainOverlays/CustomBrushes.png";
            }
        }

        public virtual int IconIndex
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            get
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.IconIndex");
                    return default;
                }
                return 0;
            }
        }

        public virtual TerrainCategory Category
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            get
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.Category");
                    return default;
                }
                return TerrainCategory.CustomBrushes;
            }
        }

        public virtual bool HasToolSettings
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            get
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.HasToolSettings");
                    return default;
                }
                return false;
            }
        }

        public virtual bool HasBrushMask
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            get
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.HasBrushMask");
                    return default;
                }
                return false;
            }
        }

        public virtual bool HasBrushAttributes
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            get
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.HasBrushAttributes");
                    return default;
                }
                return false;
            }
        }

        public Terrain Terrain
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            get
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.Terrain");
                    return default;
                }
                return m_Terrain;
            }
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            set
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.Terrain");
                    return;
                }
                m_Terrain = value;
            }
        }

        public abstract string GetName();
        public abstract string GetDescription();

        [Obsolete("Use OnToolSettingsGUI without the overlays boolean")]
        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnToolSettingsGUI(Terrain terrain, IOnInspectorGUI editContext, bool overlays)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnToolSettingsGUI");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnToolSettingsGUI(Terrain terrain, IOnInspectorGUI editContext)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnToolSettingsGUI");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnEnable()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnEnable");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnDisable()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnDisable");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnEnterToolMode()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnEnterToolMode");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnExitToolMode()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnExitToolMode");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnInspectorGUI(Terrain terrain, IOnInspectorGUI editContext)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnInspectorGUI");
        }

        [Obsolete("Use OnInspectorGUI without the overlays boolean")]
        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnInspectorGUI(Terrain terrain, IOnInspectorGUI editContext, bool overlays)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnInspectorGUI");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnSceneGUI(Terrain terrain, IOnSceneGUI editContext)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnSceneGUI");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation is empty")]
        public virtual void OnRenderBrushPreview(Terrain terrain, IOnSceneGUI editContext)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnRenderBrushPreview");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        [Unbound.EditorFaithful("Unity's base implementation returns false")]
        public virtual bool OnPaint(Terrain terrain, IOnPaint editContext)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnPaint");
                return default;
            }
            return false;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public override void OnActivated()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnActivated");
                return;
            }
            OnEnterToolMode();
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public override void OnWillBeDeactivated()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnWillBeDeactivated");
                return;
            }
            if (Compat.EditorTerrainPaintContextMeasured)
                UnityEngine.TerrainTools.PaintContext.ApplyDelayedActions();
            OnExitToolMode();
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public override void OnToolGUI(EditorWindow window)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnToolGUI");
                return;
            }
            Terrain = null;
            var sceneView = (SceneView)window;
            Debug.Assert(sceneView != null, $"TerrainTool::OnToolGUI - SceneView window is null. This is being called from a different type of window: {window.GetType()}");

            var editor = TerrainInspectorLookup.ActiveInstance;
            if (editor == null)
                return;
            if (target == null)
                return;

            Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlaysBase.OnToolGUI");
        }
    }

    public abstract partial class TerrainPaintToolWithOverlays<T> : TerrainPaintToolWithOverlaysBase where T : TerrainPaintToolWithOverlays<T>
    {
        protected TerrainPaintToolWithOverlays()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintToolWithOverlays<T>.ctor");
        }
    }

    /// <summary>Terrain brush overlay state queries (matches Unity 6000.0.71f1,
    /// <c>tests/projects/terraintoolsstatic</c>).</summary>
    public static partial class BrushesOverlay
    {
        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static bool IsSelectedObjectTerrain()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.BrushesOverlay.IsSelectedObjectTerrain");
                return default;
            }
            return Selection.activeGameObject && Selection.activeGameObject.GetComponent<Terrain>();
        }

        public static EditorTool ActiveTerrainTool
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
            get
            {
                if (!Compat.EditorTerrainToolsStaticMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.BrushesOverlay.ActiveTerrainTool");
                    return default;
                }
                return EditorToolManager.GetActiveTool() as TerrainPaintToolWithOverlaysBase;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        internal static bool IsToolValid(ref TerrainPaintToolWithOverlaysBase tool)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.BrushesOverlay.IsToolValid");
                return default;
            }
            if (!tool)
                return false;
            if (!tool.Terrain)
            {
                if (Selection.activeGameObject == null || Selection.activeGameObject.GetComponent<Terrain>() == null)
                    return false;
                tool.Terrain = Selection.activeGameObject.GetComponent<Terrain>();
            }
            if (!tool.Terrain)
            {
                Debug.LogError("Tool does NOT have associated terrain");
                return false;
            }
            return true;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        internal static void OnGUI(BrushGUIEditFlags flags = BrushGUIEditFlags.All)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.BrushesOverlay.OnGUI");
                return;
            }
            var tool = EditorToolManager.GetActiveTool() as TerrainPaintToolWithOverlaysBase;
            if (!IsToolValid(ref tool)) return;
            if (TerrainInspectorLookup.ActiveInstance == null) return;
            Stubs.NotImplemented("UnityEditor.TerrainTools.BrushesOverlay.OnGUI");
        }
    }

    /// <summary>Terrain detail prototype helpers (matches Unity 6000.0.71f1,
    /// <c>tests/projects/terraintoolsstatic</c> and <c>tests/projects/terraindetailclamped</c>).</summary>
    public static partial class PaintDetailsToolUtility
    {
        const int k_InvalidDetail = -1;
        const float k_IconSize = 24f;
        static int s_LastTerrainDataDirtyCount = -1;
        static float s_LastTerrainDetailDensity;
        static Vector2Int[] s_CachedClampedPatches;
        internal static bool s_ShowTooManyDetailText;
        static readonly Dictionary<Vector2Int, Vector2> s_CachedPatchHeightMinMax = new Dictionary<Vector2Int, Vector2>();
        static GUIContent s_TooManyDetails;

        static GUIContent TooManyDetails => s_TooManyDetails ??= EditorGUIUtility.TrTextContent(
            "This area contains too many detail objects.\nDecrease the detail object density or remove some by pressing Ctrl while you paint.",
            EditorGUIUtility.GetHelpIcon(MessageType.Warning));

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static int FindDetailPrototype(Terrain terrain, Terrain sourceTerrain, int sourceDetail)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.PaintDetailsToolUtility.FindDetailPrototype");
                return default;
            }
            if (sourceDetail == k_InvalidDetail ||
                sourceDetail >= sourceTerrain.terrainData.detailPrototypes.Length)
            {
                return k_InvalidDetail;
            }
            if (terrain == sourceTerrain)
                return sourceDetail;

            var sourceDetailPrototype = sourceTerrain.terrainData.detailPrototypes[sourceDetail];
            var targetPrototypes = terrain.terrainData.detailPrototypes;
            for (int i = 0; i < targetPrototypes.Length; ++i)
            {
                if (sourceDetailPrototype.Equals(targetPrototypes[i]))
                    return i;
            }
            return k_InvalidDetail;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static int CopyDetailPrototype(Terrain terrain, Terrain sourceTerrain, int sourceDetail)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.PaintDetailsToolUtility.CopyDetailPrototype");
                return default;
            }
            var sourceDetailPrototype = sourceTerrain.terrainData.detailPrototypes[sourceDetail];
            var existing = terrain.terrainData.detailPrototypes;
            var newDetailPrototypesArray = new DetailPrototype[existing.Length + 1];
            Array.Copy(existing, newDetailPrototypesArray, existing.Length);
            newDetailPrototypesArray[newDetailPrototypesArray.Length - 1] = new DetailPrototype(sourceDetailPrototype);
            terrain.terrainData.detailPrototypes = newDetailPrototypesArray;
            return newDetailPrototypesArray.Length - 1;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static int GetMaxDetailInstancesPerPatch(TerrainData terrainData)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.PaintDetailsToolUtility.GetMaxDetailInstancesPerPatch");
                return default;
            }
            if (terrainData.detailScatterMode == DetailScatterMode.InstanceCountMode)
                return terrainData.detailResolutionPerPatch * terrainData.detailResolutionPerPatch * terrainData.maxDetailScatterPerRes;

            float detailCoveragePerUnitSquared = 0f;
            var prototypes = terrainData.detailPrototypes;
            for (int i = 0; i < prototypes.Length; i++)
                detailCoveragePerUnitSquared += terrainData.ComputeDetailCoverage(i);

            float patchSizeX = terrainData.size.x / terrainData.detailPatchCount;
            float patchSizeZ = terrainData.size.z / terrainData.detailPatchCount;
            return Mathf.RoundToInt(detailCoveragePerUnitSquared * patchSizeX * patchSizeZ);
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static GUIContent[] LoadDetailIcons(DetailPrototype[] prototypes)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.PaintDetailsToolUtility.LoadDetailIcons");
                return Array.Empty<GUIContent>();
            }
            var guiContents = new GUIContent[prototypes.Length];
            for (int i = 0; i < guiContents.Length; i++)
            {
                guiContents[i] = new GUIContent();
                if (prototypes[i].usePrototypeMesh)
                {
                    Texture tex = AssetPreview.GetAssetPreview(prototypes[i].prototype);
                    guiContents[i].image = tex != null ? tex : null;
                    guiContents[i].text = guiContents[i].tooltip = prototypes[i].prototype != null ? prototypes[i].prototype.name : "Missing";
                }
                else
                {
                    Texture tex = prototypes[i].prototypeTexture;
                    guiContents[i].image = tex != null ? tex : null;
                    guiContents[i].text = guiContents[i].tooltip = tex != null ? tex.name : "Missing";
                }
            }
            return guiContents;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static int ClampedDetailPatchesGUI(Terrain terrain, out Vector2 detailMinMaxHeight, out List<Vector4> clampedDetailPatchIconScreenPositions)
        {
            detailMinMaxHeight = Vector2.zero;
            clampedDetailPatchIconScreenPositions = null;
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.PaintDetailsToolUtility.ClampedDetailPatchesGUI");
                return default;
            }
            if (!AnnotationWindow.ShowTerrainDebugWarnings || !SceneView.currentDrawingSceneView.drawGizmos || terrain == null || terrain.terrainData == null)
                return -1;

            var terrainData = terrain.terrainData;
            var detailPrototypes = terrainData.detailPrototypes;
            if (detailPrototypes.Length == 0)
                return -1;

            if (s_LastTerrainDataDirtyCount != EditorUtility.GetDirtyCount(terrainData)
                || s_LastTerrainDetailDensity != terrain.detailObjectDensity)
            {
                s_LastTerrainDataDirtyCount = EditorUtility.GetDirtyCount(terrainData);
                s_LastTerrainDetailDensity = terrain.detailObjectDensity;
                s_CachedClampedPatches = null;
                s_ShowTooManyDetailText = false;
            }

            if (s_CachedClampedPatches == null)
                s_CachedClampedPatches = terrainData.GetClampedDetailPatches(terrain.detailObjectDensity);

            float maxHeight = 0.0f;
            float minHeight = 0.0f;
            foreach (var prototype in detailPrototypes)
            {
                float meshTop = 1.0f;
                float meshBottom = 0.0f;
                if (prototype.renderMode != DetailRenderMode.GrassBillboard
                    && prototype.prototype != null
                    && prototype.prototype.TryGetComponent<MeshFilter>(out var meshFilter)
                    && meshFilter.sharedMesh != null)
                {
                    meshTop = meshFilter.sharedMesh.bounds.max.y;
                    meshBottom = Mathf.Min(meshFilter.sharedMesh.bounds.min.y, 0f);
                }
                maxHeight = Mathf.Max(maxHeight, meshTop * prototype.maxHeight);
                minHeight = Mathf.Min(minHeight, meshBottom * prototype.maxHeight);
            }
            detailMinMaxHeight = new Vector2(minHeight, maxHeight);

            _ = SceneView.currentDrawingSceneView.cameraViewport;
            clampedDetailPatchIconScreenPositions = CalculateClampedDetailPatchIconScreenPositions(detailMinMaxHeight, terrain.GetPosition(), terrainData);

            if (GUIUtility.hotControl == 0)
            {
                for (int i = clampedDetailPatchIconScreenPositions.Count - 1; i >= 0; --i)
                {
                    var p = clampedDetailPatchIconScreenPositions[i];
                    var rect = new Rect(p.x - k_IconSize / 2f, p.y - k_IconSize / 2f, k_IconSize, k_IconSize);
                    if (rect.Contains(Event.current.mousePosition))
                    {
                        int patchIndex = (int)p.w;
                        if (Event.current.type == EventType.MouseUp)
                            s_ShowTooManyDetailText = !s_ShowTooManyDetailText;
                        if (Event.current.type == EventType.MouseDown || Event.current.type == EventType.MouseUp)
                            Event.current.Use();
                        HandleUtility.Repaint();
                        return patchIndex;
                    }
                }
            }

            return -1;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static void DrawClampedDetailPatchGUI(int mouseOnPatchIndex, List<Vector4> clampedDetailPatchIconScreenPositions, Vector2 detailMinMaxHeight, Terrain terrain, IOnSceneGUI editContext)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.PaintDetailsToolUtility.DrawClampedDetailPatchGUI");
                return;
            }
            if (mouseOnPatchIndex == -1)
                s_ShowTooManyDetailText = false;
            if (clampedDetailPatchIconScreenPositions == null || Event.current.type != EventType.Repaint)
                return;

            var terrainData = terrain.terrainData;
            float patchUVSize = 1.0f / terrainData.detailPatchCount;
            int heightmapRes = terrainData.heightmapResolution;

            HandleUtility.ApplyWireMaterial(CompareFunction.LessEqual);
            GL.PushMatrix();
            GL.MultMatrix(Matrix4x4.TRS(terrain.GetPosition(), Quaternion.identity, terrainData.size));
            GL.Begin(GL.LINES);

            float centerOffset = (detailMinMaxHeight.y + detailMinMaxHeight.x) / terrainData.size.y * 0.5f;
            float halfSizeOffset = (detailMinMaxHeight.y - detailMinMaxHeight.x) / terrainData.size.y * 0.5f + 0.001f;

            if (GUIUtility.hotControl != 0 && editContext.hitValidTerrain)
            {
                for (int i = 0; i < s_CachedClampedPatches.Length; ++i)
                {
                    if (s_CachedClampedPatches[i].x * patchUVSize <= editContext.raycastHit.textureCoord.x
                        && s_CachedClampedPatches[i].y * patchUVSize <= editContext.raycastHit.textureCoord.y
                        && (s_CachedClampedPatches[i].x + 1) * patchUVSize > editContext.raycastHit.textureCoord.x
                        && (s_CachedClampedPatches[i].y + 1) * patchUVSize > editContext.raycastHit.textureCoord.y)
                    {
                        mouseOnPatchIndex = i;
                        break;
                    }
                }
            }

            for (int i = 0; i < s_CachedClampedPatches.Length; ++i)
            {
                var patch = s_CachedClampedPatches[i];
                var heightMinMax = CalculatePatchHeightMinMaxCached(patch, patchUVSize, heightmapRes, terrainData);
                var center = new Vector3((patch.x + 0.5f) * patchUVSize, (heightMinMax.y + heightMinMax.x) * 0.5f, (patch.y + 0.5f) * patchUVSize);
                var halfSize = new Vector3(patchUVSize, heightMinMax.y - heightMinMax.x, patchUVSize) * 0.5f;
                center.y += centerOffset;
                halfSize.y += halfSizeOffset;

                GL.Color(i == mouseOnPatchIndex ? new Color(1f, 0.2f, 0.2f, 1f) : new Color(0.75f, 0f, 0f, 0.33f));
                GL.Vertex(center + new Vector3(-halfSize.x, -halfSize.y, -halfSize.z));
                GL.Vertex(center + new Vector3(halfSize.x, -halfSize.y, -halfSize.z));
                GL.Vertex(center + new Vector3(halfSize.x, -halfSize.y, -halfSize.z));
                GL.Vertex(center + new Vector3(halfSize.x, -halfSize.y, halfSize.z));
                GL.Vertex(center + new Vector3(halfSize.x, -halfSize.y, halfSize.z));
                GL.Vertex(center + new Vector3(-halfSize.x, -halfSize.y, halfSize.z));
                GL.Vertex(center + new Vector3(-halfSize.x, -halfSize.y, halfSize.z));
                GL.Vertex(center + new Vector3(-halfSize.x, -halfSize.y, -halfSize.z));

                GL.Vertex(center + new Vector3(-halfSize.x, halfSize.y, -halfSize.z));
                GL.Vertex(center + new Vector3(halfSize.x, halfSize.y, -halfSize.z));
                GL.Vertex(center + new Vector3(halfSize.x, halfSize.y, -halfSize.z));
                GL.Vertex(center + new Vector3(halfSize.x, halfSize.y, halfSize.z));
                GL.Vertex(center + new Vector3(halfSize.x, halfSize.y, halfSize.z));
                GL.Vertex(center + new Vector3(-halfSize.x, halfSize.y, halfSize.z));
                GL.Vertex(center + new Vector3(-halfSize.x, halfSize.y, halfSize.z));
                GL.Vertex(center + new Vector3(-halfSize.x, halfSize.y, -halfSize.z));

                GL.Vertex(center + new Vector3(-halfSize.x, -halfSize.y, -halfSize.z));
                GL.Vertex(center + new Vector3(-halfSize.x, halfSize.y, -halfSize.z));
                GL.Vertex(center + new Vector3(halfSize.x, -halfSize.y, -halfSize.z));
                GL.Vertex(center + new Vector3(halfSize.x, halfSize.y, -halfSize.z));
                GL.Vertex(center + new Vector3(halfSize.x, -halfSize.y, halfSize.z));
                GL.Vertex(center + new Vector3(halfSize.x, halfSize.y, halfSize.z));
                GL.Vertex(center + new Vector3(-halfSize.x, -halfSize.y, halfSize.z));
                GL.Vertex(center + new Vector3(-halfSize.x, halfSize.y, halfSize.z));
            }

            GL.End();
            GL.PopMatrix();

            Handles.BeginGUI();

            var tooMany = TooManyDetails;
            var showTooManyDetailTextPos = Vector4.zero;
            for (int i = 0; i < clampedDetailPatchIconScreenPositions.Count; ++i)
            {
                var p = clampedDetailPatchIconScreenPositions[i];
                var rect = new Rect(p.x - k_IconSize / 2f, p.y - k_IconSize / 2f, k_IconSize, k_IconSize);
                GUI.DrawTexture(rect, tooMany.image, ScaleMode.StretchToFill, true, 1.0f, Color.white * ((int)p.w == mouseOnPatchIndex ? 1f : 0.75f), 0f, 0f);
                if ((int)p.w == mouseOnPatchIndex && s_ShowTooManyDetailText)
                    showTooManyDetailTextPos = p;
            }

            if (mouseOnPatchIndex >= 0 && s_ShowTooManyDetailText)
            {
                var sceneViewRect = SceneView.lastActiveSceneView.cameraViewport;
                sceneViewRect.y = 0f;

                var textSize = EditorStyles.tooltip.CalcSize(tooMany);
                var textRect = new Rect(showTooManyDetailTextPos.x + k_IconSize / 2f + 4f, showTooManyDetailTextPos.y - k_IconSize / 2f, textSize.x, textSize.y);
                if (textRect.xMax > sceneViewRect.xMax)
                {
                    float newX = showTooManyDetailTextPos.x - k_IconSize / 2f - 4f - textSize.x;
                    if (newX >= 0f)
                        textRect.x = newX;
                }
                if (textRect.yMax > sceneViewRect.yMax)
                {
                    float newY = showTooManyDetailTextPos.y + k_IconSize / 2f - textSize.y;
                    if (newY >= 0f)
                        textRect.y = newY;
                }

                EditorStyles.tooltip.Draw(textRect, tooMany, false, false, false, false);
            }

            Handles.EndGUI();
        }

        static List<Vector4> CalculateClampedDetailPatchIconScreenPositions(Vector2 detailMinMaxHeight, Vector3 terrainPosition, TerrainData terrainData)
        {
            float patchUVSize = 1.0f / terrainData.detailPatchCount;
            int heightmapRes = terrainData.heightmapResolution;
            var sceneViewRect = SceneView.lastActiveSceneView.cameraViewport;
            sceneViewRect.y = 0f;

            var projectedPointsWithDepth = new List<Vector4>(s_CachedClampedPatches.Length);
            for (int i = 0; i < s_CachedClampedPatches.Length; ++i)
            {
                var patch = s_CachedClampedPatches[i];
                var heightMinMax = CalculatePatchHeightMinMaxCached(patch, patchUVSize, heightmapRes, terrainData);

                var p = new Vector3(
                    (patch.x + 0.5f) * patchUVSize * terrainData.size.x,
                    heightMinMax.y * terrainData.size.y + detailMinMaxHeight.y,
                    (patch.y + 0.5f) * patchUVSize * terrainData.size.z);
                var sp = HandleUtility.WorldToGUIPointWithDepth(p + terrainPosition);
                if (sp.z > 0.0f
                    && sp.x >= sceneViewRect.xMin - k_IconSize / 2f
                    && sp.y >= sceneViewRect.yMin - k_IconSize / 2f
                    && sp.x <= sceneViewRect.xMax + k_IconSize / 2f
                    && sp.y <= sceneViewRect.yMax + k_IconSize / 2f)
                {
                    projectedPointsWithDepth.Add(new Vector4(sp.x, sp.y, sp.z, i));
                }
            }

            projectedPointsWithDepth.Sort((lhs, rhs) => rhs.z.CompareTo(lhs.z));
            return projectedPointsWithDepth;
        }

        static Vector2 CalculatePatchHeightMinMaxCached(Vector2Int patch, float patchUVSize, int heightmapRes, TerrainData terrainData)
        {
            if (s_CachedPatchHeightMinMax.TryGetValue(patch, out var heightMinMax))
                return heightMinMax;

            int patchHmXMin = Mathf.FloorToInt(patch.x * patchUVSize * heightmapRes);
            int patchHmYMin = Mathf.FloorToInt(patch.y * patchUVSize * heightmapRes);
            int patchHmXMax = Mathf.CeilToInt((patch.x + 1) * patchUVSize * heightmapRes);
            int patchHmYMax = Mathf.CeilToInt((patch.y + 1) * patchUVSize * heightmapRes);
            var heights = terrainData.GetHeights(
                patchHmXMin,
                patchHmYMin,
                Mathf.Min(patchHmXMax + 1, heightmapRes) - patchHmXMin,
                Mathf.Min(patchHmYMax + 1, heightmapRes) - patchHmYMin);

            float heightMin = heights[0, 0];
            float heightMax = heights[0, 0];
            foreach (var height in heights)
            {
                heightMin = Mathf.Min(heightMin, height);
                heightMax = Mathf.Max(heightMax, height);
            }

            heightMinMax = new Vector2(heightMin, heightMax);
            s_CachedPatchHeightMinMax.Add(patch, heightMinMax);
            return heightMinMax;
        }

        internal static void ClearDomainState()
        {
            s_CachedClampedPatches = null;
            s_ShowTooManyDetailText = false;
            s_LastTerrainDataDirtyCount = -1;
            s_LastTerrainDetailDensity = 0.0f;
            s_CachedPatchHeightMinMax.Clear();
            s_TooManyDetails = null;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static void ResetDetailsUtilityData()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.PaintDetailsToolUtility.ResetDetailsUtilityData");
                return;
            }
            s_CachedClampedPatches = null;
            s_ShowTooManyDetailText = false;
            s_LastTerrainDataDirtyCount = -1;
            s_LastTerrainDetailDensity = 0.0f;
            s_CachedPatchHeightMinMax.Clear();
        }
    }

    /// <summary>Terrain inspector GUI helpers (matches Unity 6000.0.71f1,
    /// <c>tests/projects/terraintoolsstatic</c>).</summary>
    public static partial class TerrainInspectorUtility
    {
        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static void TerrainShaderValidationGUI(Material material)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainInspectorUtility.TerrainShaderValidationGUI");
                return;
            }
            if (material == null)
                return;

            bool.TryParse(material.GetTag("TerrainCompatible", false), out bool isShaderValid);
            RenderPipelineAsset renderPipeline = GraphicsSettings.currentRenderPipeline;

            string shaderPath = "";
            var terrainDefaultMaterial = GraphicsSettings.GetDefaultMaterial(DefaultMaterialType.Terrain);
            if (terrainDefaultMaterial != null && terrainDefaultMaterial.shader != null)
                shaderPath = terrainDefaultMaterial.shader.name;

            string pipelineShaderTag = material.GetTag("RenderPipeline", false);
            switch (renderPipeline?.GetType().Name)
            {
                case "HDRenderPipelineAsset":
                    isShaderValid = pipelineShaderTag.Equals("HDRenderPipeline") && isShaderValid;
                    break;
                case "UniversalRenderPipelineAsset":
                    isShaderValid = pipelineShaderTag.Equals("UniversalPipeline") && isShaderValid;
                    break;
                case null:
                    shaderPath = "a shader from Nature/Terrain";
                    isShaderValid = pipelineShaderTag.Equals("") && isShaderValid;
                    break;
                default:
                    return;
            }

            if (!isShaderValid)
            {
                EditorGUILayout.HelpBox(
                    $"The provided Material's shader might be unsuitable for use with Terrain in the active render pipeline. We recommend you use {shaderPath} instead.\n\n" +
                    "If this isn't the case, add the \"TerrainCompatible\" = \"True\" tag in your shader's property block to suppress this warning.",
                    MessageType.Warning, false);
            }
            else if (material.shader != null && ShaderUtil.HasTangentChannel(material.shader))
            {
                EditorGUILayout.HelpBox(
                    $"The selected Material's shader uses tangent geometry, which Terrain doesn't support. We recommend you use {shaderPath} instead.",
                    MessageType.Warning, false);
            }
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        internal static float ScaledSliderWithRounding(GUIContent content, float valueInPercent, float minVal, float maxVal, float scale, float precision)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainInspectorUtility.ScaledSliderWithRounding");
                return default;
            }
            EditorGUI.BeginChangeCheck();
            minVal *= scale;
            maxVal *= scale;
            float v = Mathf.Round(valueInPercent * scale / precision) * precision;
            v = Mathf.Clamp(v, minVal, maxVal);
            v = EditorGUILayout.Slider(content, v, minVal, maxVal);
            if (EditorGUI.EndChangeCheck())
                return v / scale;
            return valueInPercent;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        internal static float PowerSlider(GUIContent content, float value, float minVal, float maxVal, float power, GUILayoutOption[] options = null)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainInspectorUtility.PowerSlider");
                return default;
            }
            return EditorGUILayout.PowerSlider(content, Mathf.Clamp(value, minVal, maxVal), minVal, maxVal, power, options);
        }
    }

    /// <summary>Internal Terrain tree painting helpers (matches Unity 6000.0.71f1,
    /// <c>tests/projects/terraintoolsstatic</c>).</summary>
    internal partial class PaintTreesUtils
    {
        const int k_InvalidTree = -1;

        public PaintTreesUtils()
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.PaintTreesUtils.ctor");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static bool ValidateTreePrototype(Terrain terrain, int treePrototype)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.PaintTreesUtils.ValidateTreePrototype");
                return default;
            }
            int prototypeCount = TerrainInspectorUtil.GetPrototypeCount(terrain.terrainData);
            if (treePrototype == k_InvalidTree || treePrototype >= prototypeCount)
                return false;
            if (!TerrainInspectorUtil.PrototypeIsRenderable(terrain.terrainData, treePrototype))
                return false;
            return true;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static int FindTreePrototype(Terrain terrain, Terrain sourceTerrain, int sourceTree)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.PaintTreesUtils.FindTreePrototype");
                return default;
            }
            if (sourceTree == k_InvalidTree ||
                sourceTree >= sourceTerrain.terrainData.treePrototypes.Length)
            {
                return k_InvalidTree;
            }
            if (terrain == sourceTerrain)
                return sourceTree;

            var sourceTreePrototype = sourceTerrain.terrainData.treePrototypes[sourceTree];
            var targetPrototypes = terrain.terrainData.treePrototypes;
            for (int i = 0; i < targetPrototypes.Length; ++i)
            {
                if (sourceTreePrototype.Equals(targetPrototypes[i]))
                    return i;
            }
            return k_InvalidTree;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static int CopyTreePrototype(Terrain terrain, Terrain sourceTerrain, int sourceTree)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.PaintTreesUtils.CopyTreePrototype");
                return default;
            }
            var sourceTreePrototype = sourceTerrain.terrainData.treePrototypes[sourceTree];
            var existing = terrain.terrainData.treePrototypes;
            var newTreePrototypesArray = new TreePrototype[existing.Length + 1];
            Array.Copy(existing, newTreePrototypesArray, existing.Length);
            newTreePrototypesArray[newTreePrototypesArray.Length - 1] = new TreePrototype(sourceTreePrototype);
            terrain.terrainData.treePrototypes = newTreePrototypesArray;
            return newTreePrototypesArray.Length - 1;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainToolsStaticFamily)]
        public static void PlaceTree(Terrain terrain, int treePrototype, Vector3 position, Color color, float height, float width, float rotation)
        {
            if (!Compat.EditorTerrainToolsStaticMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.PaintTreesUtils.PlaceTree");
                return;
            }
            var instance = new TreeInstance
            {
                position = position,
                color = color,
                lightmapColor = Color.white,
                prototypeIndex = treePrototype,
                heightScale = height,
                widthScale = width,
                rotation = rotation,
            };
            terrain.AddTreeInstance(instance);
        }
    }
}
