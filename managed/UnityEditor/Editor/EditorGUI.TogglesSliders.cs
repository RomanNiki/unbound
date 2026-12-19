using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>
    /// IMGUI toggles, property sliders, and drop-shadow labels matching Unity 6000.0.71f1
    /// (<c>tests/projects/editortogglefields</c>).
    /// </summary>
    public sealed partial class EditorGUI
    {
        const float DefaultDropShadowOpacity = 0.6f;
        const float OuterDropShadowScale = 0.42f;
        static readonly int s_ToggleControlHint = "s_ToggleHash".GetHashCode();

        // Skin-styled overloads require the measured release family's EditorStyles.
        public static bool Toggle(Rect position, bool value)
        {
            if (EditorGuiStream.IsRecording) return EditorGuiStream.RecordToggle((GUIContent)null, value, position);
            if (Unbound.Runtime.EditorGuiStream.IsMeasuringLayoutPass) { RequireGUI(); return value; }
            if (Unmeasured("UnityEditor.EditorGUI.Toggle")) return value;
            int controlId = GUIUtility.GetControlID(s_ToggleControlHint, FocusType.Keyboard, position);
            return EditorGUIInternal.DoToggleForward(IndentedRect(position), controlId, value, GUIContent.none, EditorStyles.toggle);
        }

        public static bool Toggle(Rect position, string label, bool value) =>
            Toggle(position, EditorGUIUtility.TempContent(label), value);

        public static bool Toggle(Rect position, bool value, GUIStyle style)
        {
            if (EditorGuiStream.IsRecording) return EditorGuiStream.RecordToggle((GUIContent)null, value, position);
            if (Unbound.Runtime.EditorGuiStream.IsMeasuringLayoutPass) { RequireGUI(); return value; }
            int controlId = GUIUtility.GetControlID(s_ToggleControlHint, FocusType.Keyboard, position);
            return EditorGUIInternal.DoToggleForward(position, controlId, value, GUIContent.none, style);
        }

        public static bool Toggle(Rect position, string label, bool value, GUIStyle style) =>
            Toggle(position, EditorGUIUtility.TempContent(label), value, style);

        public static bool Toggle(Rect position, GUIContent label, bool value)
        {
            if (EditorGuiStream.IsRecording) return EditorGuiStream.RecordToggle(label, value, position);
            if (Unbound.Runtime.EditorGuiStream.IsMeasuringLayoutPass) { RequireGUI(); return value; }
            if (Unmeasured("UnityEditor.EditorGUI.Toggle")) return value;
            int controlId = GUIUtility.GetControlID(s_ToggleControlHint, FocusType.Keyboard, position);
            return EditorGUIInternal.DoToggleForward(PrefixLabel(position, controlId, label), controlId, value, GUIContent.none, EditorStyles.toggle, false);
        }

        public static bool Toggle(Rect position, GUIContent label, bool value, GUIStyle style)
        {
            if (EditorGuiStream.IsRecording) return EditorGuiStream.RecordToggle(label, value, position);
            if (Unbound.Runtime.EditorGuiStream.IsMeasuringLayoutPass) { RequireGUI(); return value; }
            int controlId = GUIUtility.GetControlID(s_ToggleControlHint, FocusType.Keyboard, position);
            return EditorGUIInternal.DoToggleForward(PrefixLabel(position, controlId, label), controlId, value, GUIContent.none, style);
        }

        internal static float Slider(Rect position, GUIContent label, float value, float leftValue, float rightValue, GUIStyle textfieldStyle) =>
            PowerSlider(position, label, value, leftValue, rightValue, textfieldStyle, 1.0f);

        internal static float Slider(Rect position, GUIContent label, float value, float sliderMin, float sliderMax, float textFieldMin, float textFieldMax) =>
            Slider(
                position,
                label,
                value,
                sliderMin,
                sliderMax,
                textFieldMin,
                textFieldMax,
                EditorStyles.numberField,
                GUI.skin.horizontalSlider,
                GUI.skin.horizontalSliderThumb,
                null,
                GUI.skin.horizontalSliderThumbExtent);

        internal static float Slider(
            Rect position,
            GUIContent label,
            float value,
            float sliderMin,
            float sliderMax,
            float textFieldMin,
            float textFieldMax,
            GUIStyle textfieldStyle,
            GUIStyle sliderStyle,
            GUIStyle thumbStyle,
            Texture2D sliderBackground,
            GUIStyle thumbStyleExtent)
        {
            int controlId = GUIUtility.GetControlID(s_SliderHash, FocusType.Keyboard, position);
            Rect fieldRect = PrefixLabel(position, controlId, label);
            Rect dragZone = LabelHasContent(label) ? DragZoneRect(position) : default;
            return DoSlider(
                fieldRect,
                dragZone,
                controlId,
                value,
                sliderMin,
                sliderMax,
                kFloatFieldFormatString,
                textFieldMin,
                textFieldMax,
                1f,
                1f,
                textfieldStyle,
                sliderStyle,
                thumbStyle,
                sliderBackground,
                thumbStyleExtent);
        }

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorMaterialEditorFamily)]
        internal static float PowerSlider(Rect position, string label, float sliderValue, float leftValue, float rightValue, float power)
        {
            if (!Unbound.Runtime.Compat.EditorMaterialEditorMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUI.PowerSlider");
                return default;
            }
            return PowerSlider(position, EditorGUIUtility.TempContent(label), sliderValue, leftValue, rightValue, EditorStyles.numberField, power);
        }

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorMaterialEditorFamily)]
        internal static float PowerSlider(Rect position, GUIContent label, float sliderValue, float leftValue, float rightValue, float power)
        {
            if (!Unbound.Runtime.Compat.EditorMaterialEditorMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUI.PowerSlider");
                return default;
            }
            return PowerSlider(position, label, sliderValue, leftValue, rightValue, EditorStyles.numberField, power);
        }

        internal static float PowerSlider(Rect position, GUIContent label, float sliderValue, float leftValue, float rightValue, GUIStyle textfieldStyle, float power)
        {
            if (EditorGuiStream.IsRecording) return EditorGuiStream.RecordSlider(label, sliderValue, leftValue, rightValue, position);
            int controlId = GUIUtility.GetControlID(s_SliderHash, FocusType.Keyboard, position);
            Rect fieldRect = PrefixLabel(position, controlId, label);
            Rect dragZone = LabelHasContent(label) ? DragZoneRect(position) : default;
            return DoSlider(fieldRect, dragZone, controlId, sliderValue, leftValue, rightValue, kFloatFieldFormatString, textfieldStyle, power);
        }

        public static void Slider(Rect position, SerializedProperty property, float leftValue, float rightValue) =>
            Slider(position, property, leftValue, rightValue, property.displayName);

        public static void Slider(Rect position, SerializedProperty property, float leftValue, float rightValue, string label) =>
            Slider(position, property, leftValue, rightValue, EditorGUIUtility.TempContent(label));

        public static void Slider(Rect position, SerializedProperty property, float leftValue, float rightValue, GUIContent label)
        {
            label = BeginProperty(position, label, property);
            BeginChangeCheck();
            float updated = Slider(position, label, property.floatValue, leftValue, rightValue);
            if (EndChangeCheck())
                property.floatValue = updated;
            EndProperty();
        }

        internal static void Slider(
            Rect position,
            SerializedProperty property,
            float sliderLeftValue,
            float sliderRightValue,
            float textLeftValue,
            float textRightValue,
            GUIContent label)
        {
            label = BeginProperty(position, label, property);
            BeginChangeCheck();
            float updated = Slider(position, label, property.floatValue, sliderLeftValue, sliderRightValue, textLeftValue, textRightValue);
            if (EndChangeCheck())
                property.floatValue = updated;
            EndProperty();
        }

        internal static int IntSlider(
            Rect position,
            int value,
            int leftValue,
            int rightValue,
            float power = -1,
            float logbase = 1,
            GUIStyle textfieldStyle = null,
            GUIStyle sliderStyle = null,
            GUIStyle thumbStyle = null,
            Texture2D sliderBackground = null,
            GUIStyle thumbStyleExtent = null)
        {
            if (EditorGuiStream.IsRecording) return EditorGuiStream.RecordIntSlider((GUIContent)null, value, leftValue, rightValue, position);
            int controlId = GUIUtility.GetControlID(s_SliderHash, FocusType.Keyboard, position);
            return Mathf.RoundToInt(DoSlider(
                IndentedRect(position),
                DragZoneRect(position),
                controlId,
                value,
                leftValue,
                rightValue,
                kIntFieldFormatString,
                power,
                logbase,
                textfieldStyle ?? EditorStyles.numberField,
                sliderStyle ?? GUI.skin.horizontalSlider,
                thumbStyle ?? GUI.skin.horizontalSliderThumb,
                sliderBackground,
                thumbStyleExtent ?? GUI.skin.horizontalSliderThumbExtent));
        }

        public static void IntSlider(Rect position, SerializedProperty property, int leftValue, int rightValue) =>
            IntSlider(position, property, leftValue, rightValue, property.displayName);

        public static void IntSlider(Rect position, SerializedProperty property, int leftValue, int rightValue, string label) =>
            IntSlider(position, property, leftValue, rightValue, EditorGUIUtility.TempContent(label));

        public static void IntSlider(Rect position, SerializedProperty property, int leftValue, int rightValue, GUIContent label)
        {
            label = BeginProperty(position, label, property);
            BeginChangeCheck();
            int updated = IntSlider(position, label, property.intValue, leftValue, rightValue);
            if (EndChangeCheck())
                property.intValue = updated;
            EndProperty();
        }

        // Validate active OnGUI event before resolving the named style to avoid style-lookup warnings outside OnGUI.
        public static void DropShadowLabel(Rect position, string text)
        {
            RequireGUI();
            DoDropShadowLabel(position, EditorGUIUtility.TempContent(text), "PreOverlayLabel", DefaultDropShadowOpacity);
        }

        public static void DropShadowLabel(Rect position, GUIContent content)
        {
            RequireGUI();
            DoDropShadowLabel(position, content, "PreOverlayLabel", DefaultDropShadowOpacity);
        }

        public static void DropShadowLabel(Rect position, string text, GUIStyle style) =>
            DoDropShadowLabel(position, EditorGUIUtility.TempContent(text), style, DefaultDropShadowOpacity);

        public static void DropShadowLabel(Rect position, GUIContent content, GUIStyle style) =>
            DoDropShadowLabel(position, content, style, DefaultDropShadowOpacity);

        internal static void DoDropShadowLabel(Rect position, GUIContent content, GUIStyle style, float shadowOpa)
        {
            RequireGUI();
            if (Event.current.type != EventType.Repaint)
                return;

            DrawLabelShadow(position, content, style, shadowOpa);
            style.Draw(position, content, false, false, false, false);
        }

        internal static void DrawLabelShadow(Rect position, GUIContent content, GUIStyle style, float shadowOpa)
        {
            Color savedColor = GUI.color;
            Color savedContentColor = GUI.contentColor;
            Color savedBackgroundColor = GUI.backgroundColor;
            try
            {
                // Draw style background pass without foreground text.
                GUI.contentColor = Color.clear;
                style.Draw(position, content, false, false, false, false);

                // Draw two-ring soft drop shadow shifted down by 1 px.
                Rect shadowBase = new Rect(position.x, position.y + 1f, position.width, position.height);
                GUI.backgroundColor = Color.clear;
                GUI.contentColor = savedContentColor;

                float innerAlpha = savedColor.a * shadowOpa;
                DrawShadowRing(shadowBase, content, style, 1f, innerAlpha);
                DrawShadowRing(shadowBase, content, style, 2f, innerAlpha * shadowOpa * OuterDropShadowScale);
            }
            finally
            {
                GUI.color = savedColor;
                GUI.contentColor = savedContentColor;
                GUI.backgroundColor = savedBackgroundColor;
            }
        }

        static void DrawShadowRing(Rect origin, GUIContent content, GUIStyle style, float distance, float alpha)
        {
            GUI.color = new Color(0f, 0f, 0f, alpha);
            style.Draw(new Rect(origin.x, origin.y - distance, origin.width, origin.height), content, false, false, false, false);
            style.Draw(new Rect(origin.x, origin.y + distance, origin.width, origin.height), content, false, false, false, false);
            style.Draw(new Rect(origin.x - distance, origin.y, origin.width, origin.height), content, false, false, false, false);
            style.Draw(new Rect(origin.x + distance, origin.y, origin.width, origin.height), content, false, false, false, false);
        }
    }

    internal sealed partial class EditorGUIInternal
    {
        static GUIStyle s_MixedToggleStyle;

        internal static GUIStyle mixedToggleStyle
        {
            get => s_MixedToggleStyle ??= EditorStyles.toggleMixed;
            set => s_MixedToggleStyle = value;
        }

        internal static bool DoToggleForward(Rect position, int id, bool value, GUIContent content, GUIStyle style, bool expandWidth = true)
        {
            EditorGUI.RequireGUI();
            Event evt = Event.current;

            if (EditorGUI.showMixedValue)
            {
                if (EditorGUI.Unmeasured("UnityEditor.EditorGUI.Toggle"))
                    return value;
                style = mixedToggleStyle;
            }

            // Mask non-primary mouse presses so context/secondary clicks pass through unhandled.
            EventType originalEventType = evt.type;
            bool suppressPress = originalEventType == EventType.MouseDown && evt.button != 0;
            if (suppressPress)
                evt.type = EventType.Ignore;

            bool effectiveValue = EditorGUI.showMixedValue ? false : value;
            Rect drawRect = position;
            if (!expandWidth)
            {
                Vector2 contentSize = style.CalcSize(content);
                drawRect = new Rect(position.x, position.y, contentSize.x, position.height);
            }

            bool result = DoToggle(drawRect, id, effectiveValue, content, style);

            if (suppressPress)
                evt.type = originalEventType;
            else if (evt.type != originalEventType)
                EditorGUIUtility.keyboardControl = id;

            return result;
        }
    }

    public sealed partial class EditorGUILayout
    {
        const float ToggleWidthPixels = 14f;

        public static bool Toggle(bool value, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.Toggle")) return value;
            return EditorGUI.Toggle(GetToggleRect(false, options), value);
        }

        public static bool Toggle(string label, bool value, params GUILayoutOption[] options) =>
            Toggle(EditorGUIUtility.TempContent(label), value, options);

        public static bool Toggle(GUIContent label, bool value, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.Toggle")) return value;
            return EditorGUI.Toggle(GetToggleRect(true, options), label, value);
        }

        // Layout rect sizing relies on the measured release family's EditorStyles.numberField.
        public static bool Toggle(bool value, GUIStyle style, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.Toggle")) return value;
            return EditorGUI.Toggle(GetToggleRect(false, options), value, style);
        }

        public static bool Toggle(string label, bool value, GUIStyle style, params GUILayoutOption[] options) =>
            Toggle(EditorGUIUtility.TempContent(label), value, style, options);

        public static bool Toggle(GUIContent label, bool value, GUIStyle style, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.Toggle")) return value;
            return EditorGUI.Toggle(GetToggleRect(true, options), label, value, style);
        }

        internal static Rect GetToggleRect(bool hasLabel, params GUILayoutOption[] options)
        {
            float widthDelta = ToggleWidthPixels - EditorGUIUtility.fieldWidth;
            float minWidth = (hasLabel ? kLabelFloatMinW : EditorGUIUtility.fieldWidth) + widthDelta;
            float maxWidth = kLabelFloatMaxW + widthDelta;
            return GUILayoutUtility.GetRect(minWidth, maxWidth, EditorGUI.kSingleLineHeight, EditorGUI.kSingleLineHeight, EditorStyles.numberField, options);
        }

        internal static Rect GetSliderRect(bool hasLabel, GUIStyle sliderStyle, params GUILayoutOption[] options) =>
            GUILayoutUtility.GetRect(
                hasLabel ? kLabelFloatMinW : EditorGUIUtility.fieldWidth,
                kLabelFloatMaxW + EditorGUI.kSpacing + EditorGUI.kSliderMaxW,
                EditorGUI.kSingleLineHeight,
                EditorGUI.kSingleLineHeight,
                sliderStyle,
                options);

        static void ResolveHorizontalSliderStyles(
            GUIStyle sliderStyle,
            out GUIStyle textFieldStyle,
            out GUIStyle thumbStyle,
            out GUIStyle thumbExtentStyle)
        {
            string prefix = sliderStyle.name;
            GUISkin skin = GUI.skin;
            thumbStyle = skin.FindStyle(prefix + "Thumb") ?? skin.horizontalSliderThumb;
            thumbExtentStyle = skin.FindStyle(prefix + "ThumbExtent") ?? skin.horizontalSliderThumbExtent;
            textFieldStyle = skin.FindStyle(prefix + "TextField") ?? EditorStyles.numberField;
        }

        internal static float Slider(
            GUIContent label,
            float value,
            float sliderLeftValue,
            float sliderRightValue,
            float textLeftValue,
            float textRightValue,
            params GUILayoutOption[] options) =>
            Slider(
                label,
                value,
                sliderLeftValue,
                sliderRightValue,
                textLeftValue,
                textRightValue,
                EditorStyles.numberField,
                GUI.skin.horizontalSlider,
                GUI.skin.horizontalSliderThumb,
                null,
                GUI.skin.horizontalSliderThumbExtent,
                options);

        internal static float Slider(
            GUIContent label,
            float value,
            float sliderLeftValue,
            float sliderRightValue,
            float textLeftValue,
            float textRightValue,
            GUIStyle sliderStyle,
            params GUILayoutOption[] options)
        {
            ResolveHorizontalSliderStyles(sliderStyle, out GUIStyle textFieldStyle, out GUIStyle thumbStyle, out GUIStyle thumbExtentStyle);
            return Slider(
                label,
                value,
                sliderLeftValue,
                sliderRightValue,
                textLeftValue,
                textRightValue,
                textFieldStyle,
                sliderStyle,
                thumbStyle,
                null,
                thumbExtentStyle,
                options);
        }

        internal static float Slider(
            GUIContent label,
            float value,
            float sliderLeftValue,
            float sliderRightValue,
            float textLeftValue,
            float textRightValue,
            GUIStyle sliderTextField,
            GUIStyle sliderStyle,
            GUIStyle sliderThumbStyle,
            Texture2D sliderBackground,
            GUIStyle sliderThumbStyleExtent,
            params GUILayoutOption[] options)
        {
            Rect rect = GetSliderRect(true, sliderStyle, options);
            return EditorGUI.Slider(
                rect,
                label,
                value,
                sliderLeftValue,
                sliderRightValue,
                textLeftValue,
                textRightValue,
                sliderTextField,
                sliderStyle,
                sliderThumbStyle,
                sliderBackground,
                sliderThumbStyleExtent);
        }

        public static void Slider(SerializedProperty property, float leftValue, float rightValue, params GUILayoutOption[] options) =>
            EditorGUI.Slider(GetSliderRect(false, options), property, leftValue, rightValue);

        public static void Slider(SerializedProperty property, float leftValue, float rightValue, string label, params GUILayoutOption[] options) =>
            Slider(property, leftValue, rightValue, EditorGUIUtility.TempContent(label), options);

        public static void Slider(SerializedProperty property, float leftValue, float rightValue, GUIContent label, params GUILayoutOption[] options) =>
            EditorGUI.Slider(GetSliderRect(true, options), property, leftValue, rightValue, label);

        internal static void Slider(
            SerializedProperty property,
            float sliderLeftValue,
            float sliderRightValue,
            float textLeftValue,
            float textRightValue,
            GUIContent label,
            params GUILayoutOption[] options) =>
            EditorGUI.Slider(GetSliderRect(true, options), property, sliderLeftValue, sliderRightValue, textLeftValue, textRightValue, label);

        internal static int IntSlider(int value, int leftValue, int rightValue, float power, GUIStyle sliderStyle, params GUILayoutOption[] options)
        {
            ResolveHorizontalSliderStyles(sliderStyle, out GUIStyle textFieldStyle, out GUIStyle thumbStyle, out GUIStyle thumbExtentStyle);
            return IntSlider(value, leftValue, rightValue, power, textFieldStyle, sliderStyle, thumbStyle, null, thumbExtentStyle, options);
        }

        internal static int IntSlider(
            int value,
            int leftValue,
            int rightValue,
            float power,
            GUIStyle textfieldStyle,
            GUIStyle sliderStyle,
            GUIStyle thumbStyle,
            Texture2D sliderBackground,
            GUIStyle thumbStyleExtent,
            params GUILayoutOption[] options)
        {
            Rect rect = GetSliderRect(false, sliderStyle, options);
            return EditorGUI.IntSlider(rect, value, leftValue, rightValue, power, logbase: 1, textfieldStyle, sliderStyle, thumbStyle, sliderBackground, thumbStyleExtent);
        }

        public static void IntSlider(SerializedProperty property, int leftValue, int rightValue, params GUILayoutOption[] options) =>
            EditorGUI.IntSlider(GetSliderRect(false, options), property, leftValue, rightValue, property.displayName);

        public static void IntSlider(SerializedProperty property, int leftValue, int rightValue, string label, params GUILayoutOption[] options) =>
            IntSlider(property, leftValue, rightValue, EditorGUIUtility.TempContent(label), options);

        public static void IntSlider(SerializedProperty property, int leftValue, int rightValue, GUIContent label, params GUILayoutOption[] options) =>
            EditorGUI.IntSlider(GetSliderRect(true, options), property, leftValue, rightValue, label);
    }
}
