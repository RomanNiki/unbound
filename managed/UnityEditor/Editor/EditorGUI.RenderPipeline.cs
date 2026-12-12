using UnityEditor.Rendering;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>
    /// IMGUI rendering layer mask fields matching Unity 6000.0.71f1
    /// (<c>tests/projects/editorrenderinglayers</c>).
    /// </summary>
    public sealed partial class EditorGUI
    {
        static readonly int s_RenderingLayerMaskHint = "RenderingLayerMaskField".GetHashCode();

        // Skin-styled overloads require the measured release family's EditorStyles.
        public static void RenderingLayerMaskField(Rect position, string label, SerializedProperty property)
        {
            if (Unmeasured("UnityEditor.EditorGUI.RenderingLayerMaskField")) return;
            DrawRenderingLayerMaskControl(position, new GUIContent(label), property.uintValue, property, EditorStyles.layerMaskField);
        }

        public static void RenderingLayerMaskField(Rect position, GUIContent label, SerializedProperty property)
        {
            if (Unmeasured("UnityEditor.EditorGUI.RenderingLayerMaskField")) return;
            DrawRenderingLayerMaskControl(position, label, property.uintValue, property, EditorStyles.layerMaskField);
        }

        public static RenderingLayerMask RenderingLayerMaskField(Rect position, string label, RenderingLayerMask layers) =>
            Unmeasured("UnityEditor.EditorGUI.RenderingLayerMaskField") ? layers : RenderingLayerMaskField(position, label, layers, EditorStyles.layerMaskField);

        public static RenderingLayerMask RenderingLayerMaskField(Rect position, string label, RenderingLayerMask layers, GUIStyle style) =>
            RenderingLayerMaskField(position, new GUIContent(label), layers, style);

        public static RenderingLayerMask RenderingLayerMaskField(Rect position, GUIContent label, RenderingLayerMask layers) =>
            Unmeasured("UnityEditor.EditorGUI.RenderingLayerMaskField") ? layers : RenderingLayerMaskField(position, label, layers, EditorStyles.layerMaskField);

        public static RenderingLayerMask RenderingLayerMaskField(Rect position, GUIContent label, RenderingLayerMask layers, GUIStyle style) =>
            DrawRenderingLayerMaskControl(position, label, layers, null, style);

        static uint DrawRenderingLayerMaskControl(Rect position, GUIContent label, uint currentMask, SerializedProperty property, GUIStyle style)
        {
            var (layerNames, layerValues) = RenderPipelineEditorUtility.GetRenderingLayerNamesAndValuesForMask(currentMask);
            int maxLayers = RenderPipelineEditorUtility.GetActiveMaxRenderingLayers();
            bool hasOutOfRangeBits = RenderPipelineEditorUtility.DoesMaskContainRenderingLayersOutsideOfMaxBitCount(currentMask, maxLayers);
            bool isMixed = showMixedValue || (property != null && property.hasMultipleDifferentValues);

            BeginChangeCheck();
            int controlId = GUIUtility.GetControlID(s_RenderingLayerMaskHint, FocusType.Keyboard, position);
            Rect fieldRect = label != null ? PrefixLabel(position, controlId, label) : position;

            int editedSigned;
            using (new MixedValueScope(isMixed))
            {
                editedSigned = MaskFieldGUI.DoMaskField(
                    fieldRect,
                    controlId,
                    unchecked((int)currentMask),
                    layerNames,
                    layerValues,
                    style,
                    autoSelectEverything: !hasOutOfRangeBits);
            }

            uint updatedMask = unchecked((uint)editedSigned);
            if (EndChangeCheck())
            {
                if (updatedMask != uint.MaxValue && BitOperationUtils.AreAllBitsSetForValues(updatedMask, layerValues, maxLayers))
                    updatedMask = uint.MaxValue;

                if (property != null)
                    CommitMaskBits(property, updatedMask);
            }

            if (RenderPipelineEditorUtility.DoesMaskContainRenderingLayersOutsideOfMaxBitCount(updatedMask, maxLayers))
                EditorGUILayout.HelpBox(RenderPipelineEditorUtility.GetOutsideOfMaxBitCountWarningMessage(maxLayers), MessageType.Warning);

            return updatedMask;
        }

        static void CommitMaskBits(SerializedProperty property, uint maskBits)
        {
            SerializedProperty bitsProperty = property.FindPropertyRelative("m_Bits");
            Debug.Assert(
                bitsProperty != null,
                $"Property for RenderingLayerMask doesn't contain m_Bits. You should use new {nameof(RenderingLayerMask)} type with this drawer.");
            bitsProperty.uintValue = maskBits;
            property.serializedObject.ApplyModifiedProperties();
            property.serializedObject.SetIsDifferentCacheDirty();
        }
    }

    // Matches Unity 6000.0.71f1 layout forwarding behavior (tests/projects/editorrenderinglayers):
    // convenience overloads forward without layout options, and string+style forwards using default style.
    public sealed partial class EditorGUILayout
    {
        static bool IsRenderingLayerMaskUnmeasured() =>
            EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.RenderingLayerMaskField");

        public static uint RenderingLayerMaskField(string label, uint layers, params GUILayoutOption[] options) =>
            IsRenderingLayerMaskUnmeasured() ? layers : RenderingLayerMaskField(label, layers, EditorStyles.layerMaskField);

        public static uint RenderingLayerMaskField(string label, uint layers, GUIStyle style, params GUILayoutOption[] options) =>
            IsRenderingLayerMaskUnmeasured() ? layers : RenderingLayerMaskField(new GUIContent(label), layers, style);

        public static uint RenderingLayerMaskField(GUIContent label, uint layers, params GUILayoutOption[] options) =>
            IsRenderingLayerMaskUnmeasured() ? layers : RenderingLayerMaskField(label, layers, EditorStyles.layerMaskField);

        public static RenderingLayerMask RenderingLayerMaskField(string label, RenderingLayerMask layers, params GUILayoutOption[] options) =>
            IsRenderingLayerMaskUnmeasured() ? layers : RenderingLayerMaskField(label, layers, EditorStyles.layerMaskField);

        public static RenderingLayerMask RenderingLayerMaskField(string label, RenderingLayerMask layers, GUIStyle style, params GUILayoutOption[] options) =>
            IsRenderingLayerMaskUnmeasured() ? layers : RenderingLayerMaskField(new GUIContent(label), layers, EditorStyles.layerMaskField);

        public static RenderingLayerMask RenderingLayerMaskField(GUIContent label, RenderingLayerMask layers, params GUILayoutOption[] options) =>
            IsRenderingLayerMaskUnmeasured() ? layers : RenderingLayerMaskField(label, layers, EditorStyles.layerMaskField);

        public static uint RenderingLayerMaskField(GUIContent label, uint layers, GUIStyle style, params GUILayoutOption[] options)
        {
            if (IsRenderingLayerMaskUnmeasured()) return layers;
            Rect rect = GetControlRect(true, EditorGUI.kSingleLineHeight, options);
            return EditorGUI.RenderingLayerMaskField(rect, label, layers, style);
        }

        public static RenderingLayerMask RenderingLayerMaskField(GUIContent label, RenderingLayerMask layers, GUIStyle style, params GUILayoutOption[] options)
        {
            if (IsRenderingLayerMaskUnmeasured()) return layers;
            Rect rect = GetControlRect(true, EditorGUI.kSingleLineHeight, options);
            return EditorGUI.RenderingLayerMaskField(rect, label, layers);
        }

        public static void RenderingLayerMaskField(GUIContent label, SerializedProperty property, params GUILayoutOption[] options)
        {
            if (IsRenderingLayerMaskUnmeasured()) return;
            Rect rect = GetControlRect(true, EditorGUI.kSingleLineHeight, options);
            EditorGUI.RenderingLayerMaskField(rect, label, property);
        }
    }
}
