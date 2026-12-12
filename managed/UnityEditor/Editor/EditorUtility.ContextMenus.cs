using System;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor
{
    public partial class EditorUtility
    {
        public static void DisplayCustomMenu(Rect position, GUIContent[] options, int selected,
            SelectMenuItemFunction callback, object userData) =>
            DisplayCustomMenu(position, options, null, selected, callback, userData);

        public static void DisplayCustomMenu(Rect position, GUIContent[] options, int selected,
            SelectMenuItemFunction callback, object userData, bool showHotkey) =>
            DisplayCustomMenu(position, options, null, selected, callback, userData, showHotkey);

        /// <summary>Prepares the options and updates the mouse state as in the batch-mode Editor.
        /// Selection requires a menu window (tests/projects/displaycustommenu).</summary>
        public static void DisplayCustomMenu(Rect position, GUIContent[] options, Func<int, bool> checkEnabled,
            int selected, SelectMenuItemFunction callback, object userData, bool showHotkey = false)
        {
            if (options == null) throw MonoExceptions.NullReference();
            // Unity reads every option before evaluating the enable predicate.
            foreach (var option in options)
                if (option == null) throw MonoExceptions.NullReference();

            if (checkEnabled != null)
                for (int i = 0; i < options.Length; i++) checkEnabled(i);

            FinishCustomMenuRequest("UnityEditor.EditorUtility.DisplayCustomMenu");
        }

        public static void DisplayCustomMenuWithSeparators(Rect position, string[] options, bool[] enabled,
            bool[] separator, int[] selected, SelectMenuItemFunction callback, object userData)
        {
            const string member = "UnityEditor.EditorUtility.DisplayCustomMenuWithSeparators";
            int count = options?.Length ?? 0;
            if ((enabled?.Length ?? 0) < count || (separator?.Length ?? 0) < count)
            {
                Stubs.Ignored(member + " (option masks)", "requires option masks covering every label");
                return;
            }
            FinishCustomMenuRequest(member);
        }

        internal static void DisplayCustomMenu(Rect position, string[] options, int[] selected,
            SelectMenuItemFunction callback, object userData) =>
            DisplayCustomMenu(position, options, selected, callback, userData, false);

        internal static void DisplayCustomMenu(Rect position, string[] options, int[] selected,
            SelectMenuItemFunction callback, object userData, bool showHotkey)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.DisplayCustomMenu");
                return;
            }
            bool[] separator = new bool[options.Length];
            DisplayCustomMenuWithSeparators(position, options, separator, selected, callback, userData, showHotkey);
        }

        internal static void DisplayCustomMenuWithSeparators(Rect position, string[] options, bool[] separator,
            int[] selected, SelectMenuItemFunction callback, object userData) =>
            DisplayCustomMenuWithSeparators(position, options, separator, selected, callback, userData, false);

        internal static void DisplayCustomMenuWithSeparators(Rect position, string[] options, bool[] separator,
            int[] selected, SelectMenuItemFunction callback, object userData, bool showHotkey)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.DisplayCustomMenuWithSeparators");
                return;
            }
            bool[] enabled = new bool[options.Length];
            Array.Fill(enabled, true);
            DisplayCustomMenuWithSeparators(position, options, enabled, separator, selected, callback, userData, showHotkey, false, false);
        }

        internal static void DisplayCustomMenu(Rect position, string[] options, bool[] enabled,
            int[] selected, SelectMenuItemFunction callback, object userData) =>
            DisplayCustomMenu(position, options, enabled, selected, callback, userData, false);

        internal static void DisplayCustomMenu(Rect position, string[] options, bool[] enabled,
            int[] selected, SelectMenuItemFunction callback, object userData, bool showHotkey)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.DisplayCustomMenu");
                return;
            }
            bool[] separator = new bool[options.Length];
            DisplayCustomMenuWithSeparators(position, options, enabled, separator, selected, callback, userData, showHotkey);
        }

        internal static void DisplayCustomMenuWithSeparators(Rect position, string[] options, bool[] enabled,
            bool[] separator, int[] selected, SelectMenuItemFunction callback, object userData, bool showHotkey)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.DisplayCustomMenuWithSeparators");
                return;
            }
            DisplayCustomMenuWithSeparators(position, options, enabled, separator, selected, callback, userData, showHotkey, false, false);
        }

        internal static void DisplayCustomMenuWithSeparators(Rect position, string[] options, bool[] enabled,
            bool[] separator, int[] selected, SelectMenuItemFunction callback, object userData,
            bool showHotkey, bool allowDisplayNames, bool shouldDiscardMenuOnSecondClick = false)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.DisplayCustomMenuWithSeparators");
                return;
            }
            DisplayCustomMenuWithSeparatorsWithScreenSpacePosition(position, options, enabled, separator, selected,
                callback, userData, showHotkey, allowDisplayNames, shouldDiscardMenuOnSecondClick);
        }

        internal static void DisplayCustomMenuWithSeparatorsWithScreenSpacePosition(Rect position, string[] options,
            bool[] enabled, bool[] separator, int[] selected, SelectMenuItemFunction callback, object userData,
            bool showHotkey, bool allowDisplayNames, bool shouldDiscardMenuOnSecondClick)
        {
            if (!Compat.EditorUtilsProgramMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorUtility.DisplayCustomMenuWithSeparatorsWithScreenSpacePosition");
                return;
            }
            const string member = "UnityEditor.EditorUtility.DisplayCustomMenuWithSeparatorsWithScreenSpacePosition";
            int count = options?.Length ?? 0;
            if ((enabled?.Length ?? 0) < count || (separator?.Length ?? 0) < count)
            {
                Stubs.Ignored(member + " (option masks)", "requires option masks covering every label");
                return;
            }
            FinishCustomMenuRequest(member);
        }

        static void FinishCustomMenuRequest(string member)
        {
            if (!Compat.EditorCustomMenuCompletionMeasured)
            {
                Stubs.Ignored(member + " (release family)", "cannot show an Editor context menu. Completion is unmeasured for this release family");
                return;
            }
            ResetMouseDown();
            Stubs.Ignored(member, "cannot show an Editor context menu");
        }

        internal static void ClearMouseDownState()
        {
            Tools.s_ButtonDown = -1;
            GUIUtility.hotControl = 0;
        }

        internal static void ResetMouseDown()
        {
            ClearMouseDownState();
            Stubs.Ignored("UnityEditor.EditorUtility.ResetMouseDown", "cannot reset Editor shortcuts or deliver mouse-reset notifications");
        }
    }
}
