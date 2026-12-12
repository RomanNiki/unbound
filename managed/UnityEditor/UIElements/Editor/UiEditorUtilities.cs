using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine.UIElements;

namespace UnityEditor.UIElements
{
    /// <summary>Per-window UI Toolkit anti-aliasing configuration (matches the Unity 6000.0.71f1
    /// Editor, tests/projects/uitknav uitk.aa.*).</summary>
    public static partial class UIElementsEntryPoint
    {
        public static void SetAntiAliasing(this EditorWindow window, int aa) => window.antiAliasing = aa;

        public static int GetAntiAliasing(this EditorWindow window) => window.antiAliasing;
    }

    /// <summary>Per-window panel rendering reset flag on asset change (matches the Unity 6000.0.71f1
    /// Editor, tests/projects/uitknav uitk.amu.*).</summary>
    public static partial class AssetMonitoringUtilities
    {
        public static bool GetResetPanelRenderingOnAssetChange(EditorWindow window) =>
            window.resetPanelRenderingOnAssetChange;

        public static void SetResetPanelRenderingOnAssetChange(EditorWindow window, bool reset) =>
            window.resetPanelRenderingOnAssetChange = reset;
    }
}

namespace Unity.UI.Builder
{
    /// <summary>UI Builder hierarchy lookup helpers (matches the Unity 6000.0.71f1 Editor,
    /// tests/projects/uitknav uitk.vee.*).</summary>
    internal static partial class VisualElementExtensions
    {
        public static VisualElement GetFirstAncestorWithClass(this VisualElement element, string className)
        {
            if (element == null || string.IsNullOrEmpty(className)) return null;
            for (var cur = element; cur != null; cur = cur.parent)
                if (cur.ClassListContains(className)) return cur;
            return null;
        }
    }
}
