using UnityEngine;

namespace UnityEditor.IMGUI.Controls
{
    /// <summary>
    /// IMGUI search input control with optional Find-command focus and cancel button,
    /// matching Unity 6000.0.71f1 (<c>tests/projects/editorsearchfields</c>).
    /// </summary>
    public partial class SearchField
    {
        const float MinStandardWidth = 36f;
        const float MaxStandardWidth = 10000000f;
        const float MinToolbarWidth = 29f;
        const float MaxToolbarWidth = 200f;

        int _controlId;
        bool _pendingFocus;
        bool _focusOnFindCommand = true;

        public delegate void SearchFieldCallback();
        public event SearchFieldCallback downOrUpArrowKeyPressed;

        public SearchField()
        {
            _controlId = GUIUtility.GetPermanentControlID();
        }

        public int searchFieldControlID
        {
            get => _controlId;
            set => _controlId = value;
        }

        public bool autoSetFocusOnFindCommand
        {
            get => _focusOnFindCommand;
            set => _focusOnFindCommand = value;
        }

        public void SetFocus()
        {
            _pendingFocus = true;
        }

        public bool HasFocus() => GUIUtility.keyboardControl == _controlId;

        public string OnGUI(Rect rect, string text, GUIStyle style, GUIStyle cancelButtonStyle, GUIStyle emptyCancelButtonStyle)
        {
            EditorGUI.RequireGUI();
            Event evt = Event.current;

            HandleFindCommand(evt);
            HandleFocusAndArrowKeys(evt);

            Rect cancelRect = ComputeCancelButtonRect(rect, cancelButtonStyle.fixedWidth);
            if (evt.type == EventType.MouseUp && cancelRect.Contains(evt.mousePosition))
            {
                text = string.Empty;
                GUIUtility.keyboardControl = 0;
                GUI.changed = true;
            }

            text = EditorGUI.TextFieldInternal(_controlId, rect, text, style, cancelButtonStyle);

            GUIStyle activeCancelStyle = string.IsNullOrEmpty(text) ? emptyCancelButtonStyle : cancelButtonStyle;
            GUI.Button(cancelRect, GUIContent.none, activeCancelStyle);
            return text;
        }

        // Skin-styled and layout overloads require the measured release family's EditorStyles.
        public string OnGUI(Rect rect, string text)
        {
            if (EditorGUI.Unmeasured("UnityEditor.IMGUI.Controls.SearchField.OnGUI"))
                return text;
            return OnGUI(rect, text, EditorStyles.searchField, EditorStyles.searchFieldCancelButton, EditorStyles.searchFieldCancelButtonEmpty);
        }

        public string OnGUI(string text, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.IMGUI.Controls.SearchField.OnGUI"))
                return text;
            Rect rect = GUILayoutUtility.GetRect(
                MinStandardWidth,
                MaxStandardWidth,
                EditorGUI.kSingleLineHeight,
                EditorGUI.kSingleLineHeight,
                EditorStyles.searchField,
                options);
            return OnGUI(rect, text);
        }

        public string OnToolbarGUI(Rect rect, string text)
        {
            if (EditorGUI.Unmeasured("UnityEditor.IMGUI.Controls.SearchField.OnToolbarGUI"))
                return text;
            return OnGUI(rect, text, EditorStyles.toolbarSearchField, EditorStyles.toolbarSearchFieldCancelButton, EditorStyles.toolbarSearchFieldCancelButtonEmpty);
        }

        public string OnToolbarGUI(string text, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.IMGUI.Controls.SearchField.OnToolbarGUI"))
                return text;
            Rect rect = GUILayoutUtility.GetRect(
                MinToolbarWidth,
                MaxToolbarWidth,
                EditorGUI.kSingleLineHeight,
                EditorGUI.kSingleLineHeight,
                EditorStyles.toolbarSearchField,
                options);
            return OnToolbarGUI(rect, text);
        }

        static Rect ComputeCancelButtonRect(Rect fieldRect, float cancelWidth) =>
            new Rect(fieldRect.xMax - cancelWidth, fieldRect.y, cancelWidth, fieldRect.height);

        void HandleFindCommand(Event evt)
        {
            if (!_focusOnFindCommand)
                return;

            if (evt.type != EventType.ValidateCommand && evt.type != EventType.ExecuteCommand)
                return;

            if (evt.commandName != EventCommandNames.Find)
                return;

            if (evt.type == EventType.ExecuteCommand)
                SetFocus();
            evt.Use();
        }

        void HandleFocusAndArrowKeys(Event evt)
        {
            if (_pendingFocus && evt.type == EventType.Repaint)
            {
                GUIUtility.keyboardControl = _controlId;
                EditorGUIUtility.editingTextField = true;
                _pendingFocus = false;
            }

            if (evt.type == EventType.KeyDown
                && (evt.keyCode == KeyCode.UpArrow || evt.keyCode == KeyCode.DownArrow)
                && GUIUtility.keyboardControl == _controlId
                && GUIUtility.hotControl == 0
                && downOrUpArrowKeyPressed != null)
            {
                downOrUpArrowKeyPressed();
                evt.Use();
            }
        }
    }
}
