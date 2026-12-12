using System;
using System.Runtime.CompilerServices;
using UnityEngine;

#pragma warning disable 618

namespace UnityEditor
{
    /// <summary>
    /// Obsolete enum mask fields matching Unity 6000.0.71f1
    /// (<c>tests/projects/editorenummasks</c>).
    /// </summary>
    public sealed partial class EditorGUI
    {
        static readonly ConditionalWeakTable<Type, string[]> s_NicifiedEnumNameCache = new();
        static readonly ConditionalWeakTable<Type, string[]>.CreateValueCallback s_BuildNicifiedEnumNames = BuildNicifiedEnumNames;

        [Obsolete("EnumMaskField has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskField(Rect position, Enum enumValue)
        {
            if (Unmeasured("UnityEditor.EditorGUI.EnumMaskField")) return enumValue;
            return EnumMaskField(position, enumValue, EditorStyles.popup);
        }

        [Obsolete("EnumMaskField has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskField(Rect position, Enum enumValue, GUIStyle style) =>
            DrawDeprecatedEnumMask(position, null, enumValue, style, out _, out _);

        [Obsolete("EnumMaskField has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskField(Rect position, string label, Enum enumValue)
        {
            if (Unmeasured("UnityEditor.EditorGUI.EnumMaskField")) return enumValue;
            return EnumMaskField(position, label, enumValue, EditorStyles.popup);
        }

        [Obsolete("EnumMaskField has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskField(Rect position, string label, Enum enumValue, GUIStyle style) =>
            DrawDeprecatedEnumMask(position, EditorGUIUtility.TempContent(label), enumValue, style, out _, out _);

        [Obsolete("EnumMaskField has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskField(Rect position, GUIContent label, Enum enumValue)
        {
            if (Unmeasured("UnityEditor.EditorGUI.EnumMaskField")) return enumValue;
            return EnumMaskField(position, label, enumValue, EditorStyles.popup);
        }

        [Obsolete("EnumMaskField has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskField(Rect position, GUIContent label, Enum enumValue, GUIStyle style) =>
            DrawDeprecatedEnumMask(position, label, enumValue, style, out _, out _);

        [Obsolete("EnumMaskPopup has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskPopup(Rect position, string label, Enum selected)
        {
            if (Unmeasured("UnityEditor.EditorGUI.EnumMaskPopup")) return selected;
            return EnumMaskPopup(position, label, selected, EditorStyles.popup);
        }

        [Obsolete("EnumMaskPopup has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskPopup(Rect position, string label, Enum selected, GUIStyle style) =>
            EnumMaskPopup(position, EditorGUIUtility.TempContent(label), selected, out _, out _, style);

        [Obsolete("EnumMaskPopup has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskPopup(Rect position, GUIContent label, Enum selected)
        {
            if (Unmeasured("UnityEditor.EditorGUI.EnumMaskPopup")) return selected;
            return EnumMaskPopup(position, label, selected, EditorStyles.popup);
        }

        [Obsolete("EnumMaskPopup has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskPopup(Rect position, GUIContent label, Enum selected, GUIStyle style) =>
            EnumMaskPopup(position, label, selected, out _, out _, style);

        [Obsolete("EnumMaskPopup has been deprecated. Use EnumFlagsField instead.")]
        internal static Enum EnumMaskPopup(Rect position, GUIContent label, Enum selected, out int changedFlags, out bool changedToValue, GUIStyle style) =>
            DrawDeprecatedEnumMask(position, label, selected, style, out changedFlags, out changedToValue);

        static Enum DrawDeprecatedEnumMask(
            Rect position,
            GUIContent label,
            Enum enumValue,
            GUIStyle style,
            out int changedFlags,
            out bool changedToValue)
        {
            Type enumType = enumValue.GetType();
            if (!enumType.IsEnum)
                throw new ArgumentException("Parameter enumValue must be of type System.Enum", nameof(enumValue));

            int controlId = GUIUtility.GetControlID(s_MaskField, FocusType.Keyboard, position);
            Rect fieldRect = label != null ? PrefixLabel(position, controlId, label) : IndentedRect(position);
            string[] displayNames = GetCachedNicifiedEnumNames(enumType);
            int maskBits = MaskFieldGUIDeprecated.DoMaskField(
                fieldRect,
                controlId,
                Convert.ToInt32(enumValue),
                displayNames,
                style,
                out changedFlags,
                out changedToValue);
            return EnumDataUtility.IntToEnumFlags(enumType, maskBits);
        }

        static string[] GetCachedNicifiedEnumNames(Type enumType) =>
            s_NicifiedEnumNameCache.GetValue(enumType, s_BuildNicifiedEnumNames);

        static string[] BuildNicifiedEnumNames(Type enumType)
        {
            string[] rawNames = Enum.GetNames(enumType);
            var nicified = new string[rawNames.Length];
            for (int i = 0; i < rawNames.Length; i++)
                nicified[i] = ObjectNames.NicifyVariableName(rawNames[i]);
            return nicified;
        }
    }

    // Skin-styled and layout overloads require the measured release family's EditorStyles.
    public sealed partial class EditorGUILayout
    {
        [Obsolete("EnumMaskField has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskField(Enum enumValue, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.EnumMaskField")) return enumValue;
            return EnumMaskField(enumValue, EditorStyles.popup, options);
        }

        [Obsolete("EnumMaskField has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskField(Enum enumValue, GUIStyle style, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.EnumMaskField")) return enumValue;
            Rect rect = GetControlRect(false, EditorGUI.kSingleLineHeight, style, options);
            return EditorGUI.EnumMaskField(rect, enumValue, style);
        }

        [Obsolete("EnumMaskField has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskField(string label, Enum enumValue, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.EnumMaskField")) return enumValue;
            return EnumMaskField(label, enumValue, EditorStyles.popup, options);
        }

        [Obsolete("EnumMaskField has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskField(string label, Enum enumValue, GUIStyle style, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.EnumMaskField")) return enumValue;
            Rect rect = GetControlRect(true, EditorGUI.kSingleLineHeight, style, options);
            return EditorGUI.EnumMaskField(rect, label, enumValue, style);
        }

        [Obsolete("EnumMaskField has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskField(GUIContent label, Enum enumValue, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.EnumMaskField")) return enumValue;
            return EnumMaskField(label, enumValue, EditorStyles.popup, options);
        }

        [Obsolete("EnumMaskField has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskField(GUIContent label, Enum enumValue, GUIStyle style, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.EnumMaskField")) return enumValue;
            Rect rect = GetControlRect(true, EditorGUI.kSingleLineHeight, style, options);
            return EditorGUI.EnumMaskField(rect, label, enumValue, style);
        }

        [Obsolete("EnumMaskPopup has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskPopup(string label, Enum selected, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.EnumMaskPopup")) return selected;
            return EnumMaskPopup(label, selected, EditorStyles.popup, options);
        }

        [Obsolete("EnumMaskPopup has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskPopup(string label, Enum selected, GUIStyle style, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.EnumMaskPopup")) return selected;
            Rect rect = GetControlRect(true, EditorGUI.kSingleLineHeight, style, options);
            return EditorGUI.EnumMaskPopup(rect, EditorGUIUtility.TempContent(label), selected, out _, out _, style);
        }

        [Obsolete("EnumMaskPopup has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskPopup(GUIContent label, Enum selected, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.EnumMaskPopup")) return selected;
            return EnumMaskPopup(label, selected, EditorStyles.popup, options);
        }

        [Obsolete("EnumMaskPopup has been deprecated. Use EnumFlagsField instead.")]
        public static Enum EnumMaskPopup(GUIContent label, Enum selected, GUIStyle style, params GUILayoutOption[] options)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.EnumMaskPopup")) return selected;
            Rect rect = GetControlRect(true, EditorGUI.kSingleLineHeight, style, options);
            return EditorGUI.EnumMaskPopup(rect, label, selected, out _, out _, style);
        }
    }

    /// <summary>
    /// Deprecated mask-field helper matching Unity 6000.0.71f1
    /// (<c>tests/projects/editorenummasks</c>).
    /// </summary>
    [Obsolete("MaskFieldGUIDeprecated is deprecated. Use MaskFieldGUI instead.")]
    internal static partial class MaskFieldGUIDeprecated
    {
        const string MaskChangedCommand = "MaskMenuChanged";

        enum MenuSelectionKind
        {
            None,
            ClearAll,
            SelectAll,
            ToggleBit,
        }

        sealed class PendingMaskCommand
        {
            public readonly int ControlId;
            public MenuSelectionKind Kind = MenuSelectionKind.None;
            public int BitMask;

            public PendingMaskCommand(int controlId) => ControlId = controlId;
        }

        static PendingMaskCommand s_Pending;

        internal static int DoMaskField(Rect position, int controlID, int mask, string[] flagNames, GUIStyle style) =>
            RenderMaskField(position, controlID, mask, flagNames, null, style, out _, out _);

        internal static int DoMaskField(Rect position, int controlID, int mask, string[] flagNames, int[] flagValues, GUIStyle style) =>
            RenderMaskField(position, controlID, mask, flagNames, flagValues, style, out _, out _);

        internal static int DoMaskField(Rect position, int controlID, int mask, string[] flagNames, GUIStyle style, out int changedFlags, out bool changedToValue) =>
            RenderMaskField(position, controlID, mask, flagNames, null, style, out changedFlags, out changedToValue);

        internal static int DoMaskField(Rect position, int controlID, int mask, string[] flagNames, int[] flagValues, GUIStyle style, out int changedFlags, out bool changedToValue) =>
            RenderMaskField(position, controlID, mask, flagNames, flagValues, style, out changedFlags, out changedToValue);

        static int ApplyPendingCommand(int controlId, int mask, Event evt, out int changedFlags, out bool changedToValue)
        {
            changedFlags = 0;
            changedToValue = false;

            if (evt.type != EventType.ExecuteCommand || evt.commandName != MaskChangedCommand)
                return mask;

            if (s_Pending == null)
            {
                Debug.LogError("Mask menu has no instance");
                return mask;
            }

            if (s_Pending.ControlId != controlId)
                return mask;

            switch (s_Pending.Kind)
            {
                case MenuSelectionKind.ClearAll:
                    mask = 0;
                    changedFlags = ~0;
                    changedToValue = false;
                    GUI.changed = true;
                    break;
                case MenuSelectionKind.SelectAll:
                    mask = ~0;
                    changedFlags = ~0;
                    changedToValue = true;
                    GUI.changed = true;
                    break;
                case MenuSelectionKind.ToggleBit:
                    mask ^= s_Pending.BitMask;
                    changedFlags = s_Pending.BitMask;
                    changedToValue = (mask & s_Pending.BitMask) != 0;
                    GUI.changed = true;
                    break;
            }

            s_Pending = null;
            evt.Use();
            return mask;
        }

        static int RenderMaskField(
            Rect position,
            int controlId,
            int mask,
            string[] flagNames,
            int[] flagValues,
            GUIStyle style,
            out int changedFlags,
            out bool changedToValue)
        {
            EditorGUI.RequireGUI();
            Event evt = Event.current;

            mask = ApplyPendingCommand(controlId, mask, evt, out changedFlags, out changedToValue);

            int matchedCount = 0;
            int firstMatchedIndex = -1;
            for (int i = 0; i < flagNames.Length; i++)
            {
                int bit = flagValues != null ? flagValues[i] : (1 << i);
                if ((mask & bit) != 0)
                {
                    if (matchedCount == 0)
                        firstMatchedIndex = i;
                    matchedCount++;
                }
            }

            GUIContent summaryContent;
            if (EditorGUI.showMixedValue)
            {
                summaryContent = EditorGUI.mixedValueContent;
            }
            else if (matchedCount == 0)
            {
                summaryContent = EditorGUIUtility.TempContent("Nothing");
            }
            else if (matchedCount == 1)
            {
                summaryContent = EditorGUIUtility.TempContent(flagNames[firstMatchedIndex]);
            }
            else if (matchedCount >= flagNames.Length)
            {
                summaryContent = EditorGUIUtility.TempContent("Everything");
                // Normalize full selection to all bits set so individual toggling matches "Everything".
                mask = ~0;
            }
            else
            {
                summaryContent = EditorGUIUtility.TempContent("Mixed...");
            }

            if (evt.type == EventType.Repaint)
            {
                style.Draw(position, summaryContent, controlId, false);
            }
            else if ((evt.type == EventType.MouseDown && position.Contains(evt.mousePosition))
                || EditorGUI.MainActionKeyForControl(evt, controlId))
            {
                s_Pending = new PendingMaskCommand(controlId);
                evt.Use();
                Unbound.Runtime.Stubs.Ignored(
                    "EditorGUI.EnumMaskField's menu",
                    "is not shown: Unbound shows no editor menus, so the mask stays");
                EditorGUIUtility.keyboardControl = controlId;
            }

            return mask;
        }
    }
}

#pragma warning restore 618
