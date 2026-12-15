using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>
    /// Internal IMGUI search field controls for toolbars and inspectors, matching
    /// Unity 6000.0.71f1 (<c>tests/projects/editorsearchfields</c>).
    /// </summary>
    public sealed partial class EditorGUI
    {
        const float ToolbarCancelButtonWidth = 14f;
        const float ToolbarModeArrowWidth = 20f;
        const float ClassicSearchCancelWidth = 15f;

        static readonly int s_SearchControlHint = "EditorSearchField".GetHashCode();

        internal static string TextFieldInternal(int id, Rect position, string text, GUIStyle style, GUIStyle cancelButtonStyle) =>
            DoTextField(s_RecycledEditor, id, IndentedRect(position), text, style, null, out _, false, false, false, cancelButtonStyle);

        internal static string ToolbarSearchField(Rect position, string text, bool showWithPopupArrow)
        {
            int controlId = GUIUtility.GetControlID(s_SearchControlHint, FocusType.Keyboard, position);
            return ToolbarSearchField(controlId, position, text, showWithPopupArrow);
        }

        internal static string ToolbarSearchField(int id, Rect position, string text, bool showWithPopupArrow)
        {
            GUIStyle fieldStyle = showWithPopupArrow ? EditorStyles.toolbarSearchFieldPopup : EditorStyles.toolbarSearchField;
            GUIStyle cancelStyle = text != "" ? EditorStyles.toolbarSearchFieldCancelButton : EditorStyles.toolbarSearchFieldCancelButtonEmpty;
            return ToolbarSearchField(id, position, text, fieldStyle, cancelStyle);
        }

        internal static string ToolbarSearchField(int id, Rect position, string text, GUIStyle searchFieldStyle, GUIStyle cancelButtonStyle)
        {
            RequireGUI();
            if (EditorGuiStream.IsRecording)
                return EditorGuiStream.RecordSearchField(text);
            Event evt = Event.current;

            Rect cancelRect = SliceRightEdge(position, ToolbarCancelButtonWidth);
            if (!string.IsNullOrEmpty(text))
                EditorGUIUtility.AddCursorRect(cancelRect, MouseCursor.Arrow);

            if (evt.type == EventType.MouseUp && cancelRect.Contains(evt.mousePosition))
            {
                s_RecycledEditor.text = string.Empty;
                text = string.Empty;
                GUI.changed = true;
            }

            text = DoTextField(s_RecycledEditor, id, position, text, searchFieldStyle, null, out _, false, false, false, cancelButtonStyle, true);
            GUI.Button(cancelRect, GUIContent.none, cancelButtonStyle);
            return text;
        }

        internal static string ToolbarSearchField(Rect position, string[] searchModes, ref int searchMode, string text)
        {
            int controlId = GUIUtility.GetControlID(s_SearchControlHint, FocusType.Keyboard, position);
            return ToolbarSearchField(controlId, position, searchModes, ref searchMode, text);
        }

        internal static string ToolbarSearchField(int id, Rect position, string[] searchModes, ref int searchMode, string text)
        {
            GUIStyle cancelStyle = text != "" ? EditorStyles.toolbarSearchFieldCancelButton : EditorStyles.toolbarSearchFieldCancelButtonEmpty;
            return ToolbarSearchField(
                id,
                position,
                searchModes,
                ref searchMode,
                text,
                EditorStyles.toolbarSearchFieldPopup,
                EditorStyles.toolbarSearchField,
                cancelStyle);
        }

        internal static string ToolbarSearchField(
            int id,
            Rect position,
            string[] searchModes,
            ref int searchMode,
            string text,
            GUIStyle searchFieldWithPopupStyle,
            GUIStyle searchFieldNoPopupStyle,
            GUIStyle cancelButtonStyle)
        {
            bool hasModeMenu = searchModes != null;
            if (hasModeMenu)
            {
                RequireGUI();
                searchMode = PopupCallbackInfo.GetSelectedValueForControl(id, searchMode);

                Event evt = Event.current;
                Rect modeButtonRect = new Rect(position.x, position.y, ToolbarModeArrowWidth, position.height);
                if (evt.type == EventType.MouseDown && modeButtonRect.Contains(evt.mousePosition))
                {
                    PopupCallbackInfo.instance = new PopupCallbackInfo(id);
                    Stubs.Ignored(
                        "EditorGUI.ToolbarSearchField's search mode menu",
                        "is not shown: Unbound shows no editor menus, so the search mode stays");

                    if (s_RecycledEditor.IsEditingControl(id))
                        evt.Use();
                }
            }

            GUIStyle activeStyle = hasModeMenu ? searchFieldWithPopupStyle : searchFieldNoPopupStyle;
            text = ToolbarSearchField(id, position, text, activeStyle, cancelButtonStyle);

            if (hasModeMenu && text == "" && !s_RecycledEditor.IsEditingControl(id) && Event.current.type == EventType.Repaint)
                DrawSearchModePlaceholder(position, searchModes[searchMode]);

            return text;
        }

        internal static string SearchField(Rect position, string text)
        {
            int controlId = GUIUtility.GetControlID(s_SearchControlHint, FocusType.Keyboard, position);
            RequireGUI();
            if (EditorGuiStream.IsRecording)
                return EditorGuiStream.RecordSearchField(text);

            Rect textRect = new Rect(position.x, position.y, position.width - ClassicSearchCancelWidth, position.height);
            text = DoTextField(s_RecycledEditor, controlId, textRect, text, EditorStyles.searchField, null, out _, false, false, false);

            Rect cancelRect = SliceRightEdge(position, ClassicSearchCancelWidth);
            GUIStyle cancelStyle = text != "" ? EditorStyles.searchFieldCancelButton : EditorStyles.searchFieldCancelButtonEmpty;
            if (GUI.Button(cancelRect, GUIContent.none, cancelStyle) && text != "")
            {
                s_RecycledEditor.text = string.Empty;
                text = string.Empty;
                GUIUtility.keyboardControl = 0;
            }

            return text;
        }

        static Rect SliceRightEdge(Rect rect, float width) =>
            new Rect(rect.xMax - width, rect.y, width, rect.height);

        static void DrawSearchModePlaceholder(Rect position, string modeLabel)
        {
            using (new DisabledScope(true))
            {
                GUIStyle popupStyle = EditorStyles.toolbarSearchFieldPopup;
                float height = popupStyle.fixedHeight > 0f ? popupStyle.fixedHeight : position.height;
                Rect contentRect = popupStyle.padding.Remove(new Rect(position.x, position.y, position.width, height));

                int previousFontSize = EditorStyles.label.fontSize;
                EditorStyles.label.fontSize = popupStyle.fontSize;
                try
                {
                    EditorStyles.label.Draw(contentRect, EditorGUIUtility.TempContent(modeLabel), false, false, false, false);
                }
                finally
                {
                    EditorStyles.label.fontSize = previousFontSize;
                }
            }
        }
    }

    public sealed partial class EditorGUILayout
    {
        internal static string ToolbarSearchField(string text, params GUILayoutOption[] options)
        {
            Rect rect = GUILayoutUtility.GetRect(
                0f,
                kLabelFloatMaxW * 1.5f,
                EditorGUI.kSingleLineHeight,
                EditorGUI.kSingleLineHeight,
                EditorStyles.toolbarSearchField,
                options);
            int unusedMode = 0;
            return EditorGUI.ToolbarSearchField(rect, null, ref unusedMode, text);
        }

        internal static string ToolbarSearchField(string text, string[] searchModes, ref int searchMode, params GUILayoutOption[] options)
        {
            Rect rect = GUILayoutUtility.GetRect(
                0f,
                kLabelFloatMaxW * 1.5f,
                EditorGUI.kSingleLineHeight,
                EditorGUI.kSingleLineHeight,
                EditorStyles.toolbarSearchField,
                options);
            return EditorGUI.ToolbarSearchField(rect, searchModes, ref searchMode, text);
        }
    }
}
