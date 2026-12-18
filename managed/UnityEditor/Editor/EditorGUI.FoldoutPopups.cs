using System;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>
    /// IMGUI foldout, integer popup, min-max slider, and selectable label controls
    /// matching Unity 6000.0.71f1 (<c>tests/projects/editorfoldoutfields</c>).
    /// </summary>
    public sealed partial class EditorGUI
    {
        internal const double HoverExpandDelaySeconds = 0.7;
        static readonly int s_MinMaxSliderHint = "EditorMinMaxSlider".GetHashCode();
        static readonly int s_SelectableLabelHint = "s_SelectableLabel".GetHashCode();
        internal static int s_HoverExpandControlId;
        internal static double s_HoverExpandDeadline;

        // Skin-styled overloads require the measured release family's EditorStyles.
        public static bool Foldout(Rect position, bool foldout, string content) =>
            Unmeasured("UnityEditor.EditorGUI.Foldout") ? foldout : Foldout(position, foldout, content, EditorStyles.foldout);

        public static bool Foldout(Rect position, bool foldout, string content, GUIStyle style) =>
            Foldout(position, foldout, EditorGUIUtility.TempContent(content), style);

        public static bool Foldout(Rect position, bool foldout, string content, bool toggleOnLabelClick) =>
            Unmeasured("UnityEditor.EditorGUI.Foldout")
                ? foldout
                : Foldout(position, foldout, EditorGUIUtility.TempContent(content), toggleOnLabelClick, EditorStyles.foldout);

        public static bool Foldout(Rect position, bool foldout, string content, bool toggleOnLabelClick, GUIStyle style) =>
            Foldout(position, foldout, EditorGUIUtility.TempContent(content), toggleOnLabelClick, style);

        public static bool Foldout(Rect position, bool foldout, GUIContent content) =>
            Unmeasured("UnityEditor.EditorGUI.Foldout") ? foldout : Foldout(position, foldout, content, EditorStyles.foldout);

        public static bool Foldout(Rect position, bool foldout, GUIContent content, GUIStyle style) =>
            Foldout(position, foldout, content, false, style);

        public static bool Foldout(Rect position, bool foldout, GUIContent content, bool toggleOnLabelClick) =>
            Unmeasured("UnityEditor.EditorGUI.Foldout") ? foldout : Foldout(position, foldout, content, toggleOnLabelClick, EditorStyles.foldout);

        public static bool Foldout(Rect position, bool foldout, GUIContent content, bool toggleOnLabelClick, GUIStyle style) =>
            FoldoutInternal(position, foldout, content, toggleOnLabelClick, style);

        internal static bool FoldoutInternal(Rect position, bool foldout, GUIContent content, bool toggleOnLabelClick, GUIStyle style)
        {
            if (EditorGuiStream.IsRecording)
            {
                RequireGUI();
                return EditorGuiStream.RecordFoldout(content, foldout, isHeaderGroup: false, position);
            }
            Rect originalRect = position;
            Rect contentRect = style.margin.Remove(position);
            if (EditorGUIUtility.hierarchyMode)
                contentRect.xMin -= EditorStyles.foldout.padding.left - EditorStyles.label.padding.left;

            int controlId = GUIUtility.GetControlID(s_FoldoutHash, FocusType.Keyboard, contentRect);
            RequireGUI();

            Event evt = Event.current;
            EventType effectiveType = ResolveFoldoutEventType(evt);
            Rect hitRect = ComputeFoldoutHitRect(contentRect, style, toggleOnLabelClick);

            switch (effectiveType)
            {
                case EventType.MouseDown:
                    if (evt.button == 0 && hitRect.Contains(evt.mousePosition))
                    {
                        GUIUtility.keyboardControl = controlId;
                        GUIUtility.hotControl = controlId;
                        evt.Use();
                    }
                    break;

                case EventType.MouseUp:
                    if (GUIUtility.hotControl == controlId)
                    {
                        GUIUtility.hotControl = 0;
                        evt.Use();
                        if (hitRect.Contains(evt.mousePosition))
                        {
                            GUI.changed = true;
                            return !foldout;
                        }
                    }
                    break;

                case EventType.MouseDrag:
                    if (GUIUtility.hotControl == controlId)
                        evt.Use();
                    break;

                case EventType.Repaint:
                    DrawFoldout(originalRect, contentRect, controlId, foldout, content, style);
                    break;

                case EventType.KeyDown:
                    if (GUIUtility.keyboardControl == controlId)
                    {
                        bool shouldClose = evt.keyCode == KeyCode.LeftArrow && foldout;
                        bool shouldOpen = evt.keyCode == KeyCode.RightArrow && !foldout;
                        if (shouldClose || shouldOpen)
                        {
                            foldout = !foldout;
                            GUI.changed = true;
                            evt.Use();
                        }
                    }
                    break;

                case EventType.DragUpdated:
                    if (UpdateFoldoutDragHover(controlId, contentRect, evt))
                        foldout = true;
                    break;

                case EventType.DragExited:
                    if (s_HoverExpandControlId == controlId)
                    {
                        s_HoverExpandControlId = 0;
                        evt.Use();
                    }
                    break;
            }

            return foldout;
        }

        static EventType ResolveFoldoutEventType(Event evt)
        {
            // Disabled foldouts remain interactive so collapsed sections can still be inspected.
            if (!GUI.enabled && GUIClip.enabled
                && (evt.rawType == EventType.MouseDown || evt.rawType == EventType.MouseDrag || evt.rawType == EventType.MouseUp))
            {
                return evt.rawType;
            }
            return evt.type;
        }

        static Rect ComputeFoldoutHitRect(Rect contentRect, GUIStyle style, bool toggleOnLabelClick)
        {
            if (toggleOnLabelClick)
                return contentRect;
            return new Rect(contentRect.x + indent, contentRect.y, style.padding.left, contentRect.height);
        }

        static void DrawFoldout(Rect originalRect, Rect contentRect, int controlId, bool foldout, GUIContent content, GUIStyle style)
        {
            GUIStyle.none.Draw(contentRect, GUIContent.none, controlId, s_HoverExpandControlId == controlId);
            Rect labelRect = new Rect(contentRect.x + indent, contentRect.y, EditorGUIUtility.labelWidth - indent, contentRect.height);

            if (showMixedValue && !foldout)
            {
                style.Draw(labelRect, content, controlId, false, false);
                BeginHandleMixedValueContentColor();
                Rect mixedRect = originalRect;
                mixedRect.xMin += EditorGUIUtility.labelWidth;
                EditorStyles.label.Draw(mixedRect, s_MixedValueContent, controlId, false);
                EndHandleMixedValueContentColor();
            }
            else
            {
                style.Draw(labelRect, content, controlId, foldout, false);
            }
        }

        static bool UpdateFoldoutDragHover(int controlId, Rect bounds, Event evt)
        {
            bool inside = bounds.Contains(evt.mousePosition);
            if (s_HoverExpandControlId == controlId)
            {
                if (!inside)
                {
                    s_HoverExpandControlId = 0;
                    return false;
                }

                if (Time.realtimeSinceStartup > s_HoverExpandDeadline)
                {
                    evt.Use();
                    return true;
                }
            }
            else if (inside)
            {
                s_HoverExpandControlId = controlId;
                s_HoverExpandDeadline = Time.realtimeSinceStartup + HoverExpandDelaySeconds;
                evt.Use();
            }
            return false;
        }

        public static int IntPopup(Rect position, int selectedValue, string[] displayedOptions, int[] optionValues) =>
            Unmeasured("UnityEditor.EditorGUI.IntPopup") ? selectedValue : IntPopup(position, selectedValue, displayedOptions, optionValues, EditorStyles.popup);

        public static int IntPopup(Rect position, int selectedValue, string[] displayedOptions, int[] optionValues, GUIStyle style) =>
            IntPopup(position, GUIContent.none, selectedValue, Contents(displayedOptions), optionValues, style);

        public static int IntPopup(Rect position, int selectedValue, GUIContent[] displayedOptions, int[] optionValues) =>
            Unmeasured("UnityEditor.EditorGUI.IntPopup") ? selectedValue : IntPopup(position, selectedValue, displayedOptions, optionValues, EditorStyles.popup);

        public static int IntPopup(Rect position, int selectedValue, GUIContent[] displayedOptions, int[] optionValues, GUIStyle style) =>
            IntPopup(position, GUIContent.none, selectedValue, displayedOptions, optionValues, style);

        public static int IntPopup(Rect position, GUIContent label, int selectedValue, GUIContent[] displayedOptions, int[] optionValues) =>
            Unmeasured("UnityEditor.EditorGUI.IntPopup") ? selectedValue : IntPopup(position, label, selectedValue, displayedOptions, optionValues, EditorStyles.popup);

        public static int IntPopup(Rect position, GUIContent label, int selectedValue, GUIContent[] displayedOptions, int[] optionValues, GUIStyle style) =>
            IntPopupInternal(position, label, selectedValue, displayedOptions, optionValues, style);

        public static int IntPopup(Rect position, string label, int selectedValue, string[] displayedOptions, int[] optionValues) =>
            Unmeasured("UnityEditor.EditorGUI.IntPopup") ? selectedValue : IntPopup(position, label, selectedValue, displayedOptions, optionValues, EditorStyles.popup);

        public static int IntPopup(Rect position, string label, int selectedValue, string[] displayedOptions, int[] optionValues, GUIStyle style) =>
            IntPopup(position, EditorGUIUtility.TempContent(label), selectedValue, Contents(displayedOptions), optionValues, style);

        static int IntPopupInternal(Rect position, GUIContent label, int selectedValue, GUIContent[] displayedOptions, int[] optionValues, GUIStyle style)
        {
            int selectedIndex;
            if (showMixedValue)
            {
                selectedIndex = -1;
            }
            else if (optionValues != null)
            {
                int match = Array.IndexOf(optionValues, selectedValue);
                selectedIndex = match >= 0 ? match : optionValues.Length;
            }
            else
            {
                selectedIndex = selectedValue;
            }

            int nextIndex = Popup(position, label, selectedIndex, displayedOptions, style);
            if (optionValues == null)
                return nextIndex;

            return (uint)nextIndex < (uint)optionValues.Length ? optionValues[nextIndex] : selectedValue;
        }

        public static void MinMaxSlider(Rect position, string label, ref float minValue, ref float maxValue, float minLimit, float maxLimit) =>
            MinMaxSlider(position, EditorGUIUtility.TempContent(label), ref minValue, ref maxValue, minLimit, maxLimit);

        public static void MinMaxSlider(Rect position, GUIContent label, ref float minValue, ref float maxValue, float minLimit, float maxLimit)
        {
            if (EditorGuiStream.IsRecording)
            {
                RequireGUI();
                EditorGuiStream.RecordMinMaxSlider(label, ref minValue, ref maxValue, minLimit, maxLimit, position);
                return;
            }
            if (Unmeasured("UnityEditor.EditorGUI.MinMaxSlider")) return;
            int controlId = GUIUtility.GetControlID(s_MinMaxSliderHint, FocusType.Passive);
            RenderMinMaxSlider(PrefixLabel(position, controlId, label), controlId, ref minValue, ref maxValue, minLimit, maxLimit);
        }

        public static void MinMaxSlider(Rect position, ref float minValue, ref float maxValue, float minLimit, float maxLimit)
        {
            if (EditorGuiStream.IsRecording)
            {
                RequireGUI();
                EditorGuiStream.RecordMinMaxSlider(null, ref minValue, ref maxValue, minLimit, maxLimit, position);
                return;
            }
            if (Unmeasured("UnityEditor.EditorGUI.MinMaxSlider")) return;
            int controlId = GUIUtility.GetControlID(s_MinMaxSliderHint, FocusType.Passive);
            RenderMinMaxSlider(IndentedRect(position), controlId, ref minValue, ref maxValue, minLimit, maxLimit);
        }

        [Obsolete("Switch the order of the first two parameters.")]
        public static void MinMaxSlider(GUIContent label, Rect position, ref float minValue, ref float maxValue, float minLimit, float maxLimit) =>
            MinMaxSlider(position, label, ref minValue, ref maxValue, minLimit, maxLimit);

        static void RenderMinMaxSlider(Rect trackRect, int controlId, ref float minValue, ref float maxValue, float minLimit, float maxLimit)
        {
            float span = maxValue - minValue;
            BeginChangeCheck();
            // Accessing GUI.skin outside OnGUI throws ArgumentException before slider processing.
            EditorGUIExt.DoMinMaxSlider(
                trackRect,
                controlId,
                ref minValue,
                ref span,
                minLimit,
                maxLimit,
                minLimit,
                maxLimit,
                GUI.skin.horizontalSlider,
                EditorStyles.minMaxHorizontalSliderThumb,
                true);
            if (EndChangeCheck())
                maxValue = minValue + span;
        }

        public static void SelectableLabel(Rect position, string text)
        {
            if (Unmeasured("UnityEditor.EditorGUI.SelectableLabel")) return;
            SelectableLabel(position, text, EditorStyles.label);
        }

        public static void SelectableLabel(Rect position, string text, GUIStyle style) =>
            SelectableLabelInternal(position, text, style);

        static bool ShouldForwardSelectableLabelEvent(int controlId, Event evt)
        {
            if (GUIUtility.keyboardControl != controlId)
                return true;

            if (evt.GetTypeForControl(controlId) == EventType.KeyDown)
            {
                switch (evt.keyCode)
                {
                    case KeyCode.LeftArrow:
                    case KeyCode.RightArrow:
                    case KeyCode.UpArrow:
                    case KeyCode.DownArrow:
                    case KeyCode.Home:
                    case KeyCode.End:
                    case KeyCode.PageUp:
                    case KeyCode.PageDown:
                        break;
                    case KeyCode.Space:
                        GUIUtility.hotControl = 0;
                        GUIUtility.keyboardControl = 0;
                        break;
                    default:
                        return false;
                }
            }

            if (evt.type == EventType.ExecuteCommand && (evt.commandName == "Paste" || evt.commandName == "Cut"))
                return false;

            return true;
        }

        internal static void SelectableLabelInternal(Rect position, string text, GUIStyle style)
        {
            if (EditorGuiStream.IsRecording)
            {
                RequireGUI();
                EditorGuiStream.RecordLabel("", text ?? "");
                return;
            }
            int controlId = GUIUtility.GetControlID(s_SelectableLabelHint, FocusType.Keyboard, position);
            RequireGUI();

            bool forwardEvent = ShouldForwardSelectableLabelEvent(controlId, Event.current);
            GUISettings settings = GUI.skin.settings;
            Color savedCursorColor = settings.cursorColor;
            settings.cursorColor = Color.clear;
            try
            {
                RecycledTextEditor.s_AllowContextCutOrPaste = false;
                if (forwardEvent)
                    DoTextField(s_RecycledEditor, controlId, IndentedRect(position), text, style, string.Empty, out _, false, true, false);
            }
            finally
            {
                settings.cursorColor = savedCursorColor;
            }
        }
    }

    public sealed partial class EditorGUILayout
    {
        public static bool Foldout(bool foldout, string content) =>
            EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.Foldout") ? foldout : Foldout(foldout, content, EditorStyles.foldout);

        public static bool Foldout(bool foldout, string content, GUIStyle style) =>
            Foldout(foldout, EditorGUIUtility.TempContent(content), false, style);

        public static bool Foldout(bool foldout, GUIContent content) =>
            EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.Foldout") ? foldout : Foldout(foldout, content, EditorStyles.foldout);

        public static bool Foldout(bool foldout, GUIContent content, GUIStyle style) =>
            Foldout(foldout, content, false, style);

        public static bool Foldout(bool foldout, string content, bool toggleOnLabelClick) =>
            EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.Foldout") ? foldout : Foldout(foldout, content, toggleOnLabelClick, EditorStyles.foldout);

        public static bool Foldout(bool foldout, string content, bool toggleOnLabelClick, GUIStyle style) =>
            FoldoutInternal(foldout, EditorGUIUtility.TempContent(content), toggleOnLabelClick, style);

        public static bool Foldout(bool foldout, GUIContent content, bool toggleOnLabelClick) =>
            EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.Foldout") ? foldout : Foldout(foldout, content, toggleOnLabelClick, EditorStyles.foldout);

        public static bool Foldout(bool foldout, GUIContent content, bool toggleOnLabelClick, GUIStyle style) =>
            FoldoutInternal(foldout, content, toggleOnLabelClick, style);

        internal static bool FoldoutInternal(bool foldout, GUIContent content, bool toggleOnLabelClick, GUIStyle style)
        {
            Rect rect = GUILayoutUtility.GetRect(
                EditorGUIUtility.fieldWidth,
                EditorGUIUtility.fieldWidth,
                EditorGUI.kSingleLineHeight,
                EditorGUI.kSingleLineHeight,
                style);
            return EditorGUI.Foldout(rect, foldout, content, toggleOnLabelClick, style);
        }

        public static int IntPopup(int selectedValue, string[] displayedOptions, int[] optionValues, params GUILayoutOption[] options) =>
            EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.IntPopup") ? selectedValue : IntPopup(selectedValue, displayedOptions, optionValues, EditorStyles.popup, options);

        public static int IntPopup(int selectedValue, string[] displayedOptions, int[] optionValues, GUIStyle style, params GUILayoutOption[] options) =>
            EditorGUI.IntPopup(GetControlRect(false, EditorGUI.kSingleLineHeight, style, options), selectedValue, displayedOptions, optionValues, style);

        public static int IntPopup(int selectedValue, GUIContent[] displayedOptions, int[] optionValues, params GUILayoutOption[] options) =>
            EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.IntPopup") ? selectedValue : IntPopup(selectedValue, displayedOptions, optionValues, EditorStyles.popup, options);

        public static int IntPopup(int selectedValue, GUIContent[] displayedOptions, int[] optionValues, GUIStyle style, params GUILayoutOption[] options) =>
            EditorGUI.IntPopup(GetControlRect(false, EditorGUI.kSingleLineHeight, style, options), GUIContent.none, selectedValue, displayedOptions, optionValues, style);

        public static int IntPopup(string label, int selectedValue, string[] displayedOptions, int[] optionValues, params GUILayoutOption[] options) =>
            EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.IntPopup") ? selectedValue : IntPopup(label, selectedValue, displayedOptions, optionValues, EditorStyles.popup, options);

        public static int IntPopup(string label, int selectedValue, string[] displayedOptions, int[] optionValues, GUIStyle style, params GUILayoutOption[] options) =>
            EditorGUI.IntPopup(GetControlRect(true, EditorGUI.kSingleLineHeight, style, options), label, selectedValue, displayedOptions, optionValues, style);

        public static int IntPopup(GUIContent label, int selectedValue, GUIContent[] displayedOptions, int[] optionValues, params GUILayoutOption[] options) =>
            EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.IntPopup") ? selectedValue : IntPopup(label, selectedValue, displayedOptions, optionValues, EditorStyles.popup, options);

        public static int IntPopup(GUIContent label, int selectedValue, GUIContent[] displayedOptions, int[] optionValues, GUIStyle style, params GUILayoutOption[] options) =>
            EditorGUI.IntPopup(GetControlRect(true, EditorGUI.kSingleLineHeight, style, options), label, selectedValue, displayedOptions, optionValues, style);

        public static void MinMaxSlider(ref float minValue, ref float maxValue, float minLimit, float maxLimit, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.MinMaxSlider")) return;
            EditorGUI.MinMaxSlider(GetSliderRect(false, options), ref minValue, ref maxValue, minLimit, maxLimit);
        }

        public static void MinMaxSlider(string label, ref float minValue, ref float maxValue, float minLimit, float maxLimit, params GUILayoutOption[] options) =>
            MinMaxSlider(EditorGUIUtility.TempContent(label), ref minValue, ref maxValue, minLimit, maxLimit, options);

        public static void MinMaxSlider(GUIContent label, ref float minValue, ref float maxValue, float minLimit, float maxLimit, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.MinMaxSlider")) return;
            EditorGUI.MinMaxSlider(GetSliderRect(true, options), label, ref minValue, ref maxValue, minLimit, maxLimit);
        }

        public static void SelectableLabel(string text, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.SelectableLabel")) return;
            SelectableLabel(text, EditorStyles.label, options);
        }

        public static void SelectableLabel(string text, GUIStyle style, params GUILayoutOption[] options) =>
            EditorGUI.SelectableLabel(GetControlRect(false, EditorGUI.kSingleLineHeight * 2f, style, options), text, style);
    }
}
