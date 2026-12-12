using System;
using Unbound.Runtime;
using UnityEditor.ShortcutManagement;
using UnityEngine.Scripting.APIUpdating;

namespace UnityEditor
{
    internal partial class TerrainInspector : Editor
    {
        [Unbound.Stub] internal static int s_activeTerrainInspector;

        [Unbound.Stub]
        public TerrainInspector() =>
            Stubs.NotImplemented("UnityEditor.TerrainInspector.ctor");

        [Unbound.Stub]
        internal void SelectToolByType(Type toolType) =>
            Stubs.NotImplemented("UnityEditor.TerrainInspector.SelectToolByType");
    }
}

namespace UnityEditor.TerrainTools
{
    /// <summary>Shortcut context for terrain paint tools, matching Unity 6000.0.71f1
    /// (<c>tests/projects/terrainwizardslayers</c>).</summary>
    [MovedFrom("UnityEditor.Experimental.TerrainAPI")]
    public partial class TerrainToolShortcutContext : IShortcutContext
    {
        internal TerrainToolShortcutContext(TerrainInspector editor)
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainToolShortcutContext.ctor");
                return;
            }
            m_TerrainEditor = editor;
        }

        bool IShortcutContext.active
        {
            [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
            get
            {
                if (!Compat.TerrainWizardsAndLayersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainToolShortcutContext.active");
                    return default;
                }
                return !(TerrainInspector.s_activeTerrainInspector != 0 && TerrainInspector.s_activeTerrainInspector != m_TerrainEditor.GetInstanceID());
            }
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public void SelectPaintTool<T>() where T : TerrainPaintTool<T>
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainToolShortcutContext.SelectPaintTool");
                return;
            }
            m_TerrainEditor.SelectToolByType(typeof(T));
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public void SelectPaintToolWithOverlays<T>() where T : TerrainPaintToolWithOverlays<T>
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainToolShortcutContext.SelectPaintToolWithOverlays");
                return;
            }
            m_TerrainEditor.SelectToolByType(typeof(T));
        }

        internal TerrainInspector terrainEditor
        {
            [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
            get
            {
                if (!Compat.TerrainWizardsAndLayersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainToolShortcutContext.terrainEditor");
                    return default;
                }
                return m_TerrainEditor;
            }
        }

        readonly TerrainInspector m_TerrainEditor;
    }
}
