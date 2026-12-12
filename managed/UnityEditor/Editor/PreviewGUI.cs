using Unbound.Runtime;
using UnityEditor;
using UnityEngine;

/// <summary>Internal inspector preview scroll/drag helper, matching Unity 6000.0.71f1
/// (<c>tests/projects/terrainwizardslayers</c>).</summary>
internal partial class PreviewGUI
{
    static readonly int sliderHash = "Slider".GetHashCode();
    static Rect s_ViewRect, s_Position;
    static Vector2 s_ScrollPos;

    public PreviewGUI()
    {
        if (!Compat.TerrainWizardsAndLayersMeasured)
            Stubs.NotImplemented("PreviewGUI.ctor");
    }

    internal static void ClearDomainState()
    {
        s_ViewRect = default;
        s_Position = default;
        s_ScrollPos = default;
        Styles.preButton = null;
    }

    [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
    internal static void BeginScrollView(Rect position, Vector2 scrollPosition, Rect viewRect, GUIStyle horizontalScrollbar, GUIStyle verticalScrollbar)
    {
        if (!Compat.TerrainWizardsAndLayersMeasured)
        {
            Stubs.NotImplemented("PreviewGUI.BeginScrollView");
            return;
        }
        s_ScrollPos = scrollPosition;
        s_ViewRect = viewRect;
        s_Position = position;
        GUIClip.Push(position, new Vector2(Mathf.Round(-scrollPosition.x - viewRect.x - (viewRect.width - position.width) * .5f), Mathf.Round(-scrollPosition.y - viewRect.y - (viewRect.height - position.height) * .5f)), Vector2.zero, false);
    }

    internal partial class Styles
    {
        public static GUIStyle preButton;

        public Styles()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
                Stubs.NotImplemented("PreviewGUI.Styles.ctor");
        }

        [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
        public static void Init()
        {
            if (!Compat.TerrainWizardsAndLayersMeasured)
            {
                Stubs.NotImplemented("PreviewGUI.Styles.Init");
                return;
            }
            preButton = "toolbarbutton";
        }
    }

    [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
    public static int CycleButton(int selected, GUIContent[] options)
    {
        if (!Compat.TerrainWizardsAndLayersMeasured)
        {
            Stubs.NotImplemented("PreviewGUI.CycleButton");
            return default;
        }
        Styles.Init();
        return EditorGUILayout.CycleButton(selected, options, Styles.preButton);
    }

    [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
    public static Vector2 EndScrollView()
    {
        if (!Compat.TerrainWizardsAndLayersMeasured)
        {
            Stubs.NotImplemented("PreviewGUI.EndScrollView");
            return default;
        }
        GUIClip.Pop();

        Rect clipRect = s_Position, position = s_Position, viewRect = s_ViewRect;

        Vector2 scrollPosition = s_ScrollPos;
        switch (Event.current.type)
        {
            case EventType.Layout:
                GUIUtility.GetControlID(sliderHash, FocusType.Passive);
                GUIUtility.GetControlID(sliderHash, FocusType.Passive);
                break;
            case EventType.Used:
                break;
            default:
                bool needsVerticalScrollbar = ((int)viewRect.width > (int)clipRect.width);
                bool needsHorizontalScrollbar = ((int)viewRect.height > (int)clipRect.height);
                int id = GUIUtility.GetControlID(sliderHash, FocusType.Passive);

                if (needsHorizontalScrollbar)
                {
                    GUIStyle horizontalScrollbar = "PreHorizontalScrollbar";
                    GUIStyle horizontalScrollbarThumb = "PreHorizontalScrollbarThumb";
                    float offset = (viewRect.width - clipRect.width) * .5f;
                    scrollPosition.x = GUI.Slider(new Rect(position.x, position.yMax - horizontalScrollbar.fixedHeight, clipRect.width - (needsVerticalScrollbar ? horizontalScrollbar.fixedHeight : 0), horizontalScrollbar.fixedHeight),
                        scrollPosition.x, clipRect.width + offset, -offset, viewRect.width,
                        horizontalScrollbar, horizontalScrollbarThumb, true, id);
                }
                else
                {
                    scrollPosition.x = 0;
                }

                id = GUIUtility.GetControlID(sliderHash, FocusType.Passive);

                if (needsVerticalScrollbar)
                {
                    GUIStyle verticalScrollbar = "PreVerticalScrollbar";
                    GUIStyle verticalScrollbarThumb = "PreVerticalScrollbarThumb";
                    float offset = (viewRect.height - clipRect.height) * .5f;
                    scrollPosition.y = GUI.Slider(new Rect(clipRect.xMax - verticalScrollbar.fixedWidth, clipRect.y, verticalScrollbar.fixedWidth, clipRect.height),
                        scrollPosition.y, clipRect.height + offset, -offset, viewRect.height,
                        verticalScrollbar, verticalScrollbarThumb, false, id);
                }
                else
                {
                    scrollPosition.y = 0;
                }
                break;
        }

        return scrollPosition;
    }

    [Unbound.ImplementedIn(Compat.TerrainWizardsAndLayersFamily)]
    public static Vector2 Drag2D(Vector2 scrollPosition, Rect position)
    {
        if (!Compat.TerrainWizardsAndLayersMeasured)
        {
            Stubs.NotImplemented("PreviewGUI.Drag2D");
            return default;
        }
        int id = GUIUtility.GetControlID(sliderHash, FocusType.Passive);
        Event evt = Event.current;
        switch (evt.GetTypeForControl(id))
        {
            case EventType.MouseDown:
                if (position.Contains(evt.mousePosition) && position.width > 50)
                {
                    GUIUtility.hotControl = id;
                    evt.Use();
                    EditorGUIUtility.SetWantsMouseJumping(1);
                }
                break;
            case EventType.MouseDrag:
                if (GUIUtility.hotControl == id)
                {
                    scrollPosition -= evt.delta * (evt.shift ? 3 : 1) / Mathf.Min(position.width, position.height) * 140.0f;
                    evt.Use();
                    GUI.changed = true;
                }
                break;
            case EventType.MouseUp:
                if (GUIUtility.hotControl == id)
                    GUIUtility.hotControl = 0;
                EditorGUIUtility.SetWantsMouseJumping(0);
                break;
        }
        return scrollPosition;
    }
}
