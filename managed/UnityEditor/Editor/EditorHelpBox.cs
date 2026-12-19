using System;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>EditorGUI.HelpBox and EditorGUILayout.HelpBox (Scripting API 6000.0; measured in
    /// tests/projects/imguiskin `helpBox/*` and tests/projects/editorstyles `helpBox/*`, Unity
    /// 6000.0.71f1).</summary>
    public sealed partial class EditorGUI
    {
        public static void HelpBox(Rect position, string message, MessageType type)
        {
            if (EditorGuiStream.IsRecording)
            {
                RequireGUI();
                EditorGuiStream.RecordHelpBox(message, type, position);
                return;
            }
            if (Unbound.Runtime.EditorGuiStream.IsMeasuringLayoutPass)
            {
                RequireGUI();
                return;
            }
            if (Unmeasured("UnityEditor.EditorGUI.HelpBox")) return;
            RequireGUI();
            HelpBox(position, EditorGUIUtility.TempHelpContent(message, EditorGUIUtility.GetHelpIcon(type)));
        }

        public static void HelpBox(Rect position, GUIContent content)
        {
            if (EditorGuiStream.IsRecording)
            {
                RequireGUI();
                EditorGuiStream.RecordHelpBox(content?.text ?? "", MessageType.Info, position);
                return;
            }
            if (Unmeasured("UnityEditor.EditorGUI.HelpBox")) return;
            RequireGUI();
            GUI.Label(position, content, EditorStyles.helpBox);
        }
    }

    public sealed partial class EditorGUILayout
    {
        public static void HelpBox(string message, MessageType type) => HelpBox(message, type, true);

        static GUIStyle ResolveHelpBoxStyleForStream()
        {
            try { return EditorStyles.helpBox; }
            catch (InvalidOperationException) { return GUIStyle.none; }
        }

        static Rect ReserveHelpBoxLayoutRect(GUIContent content, bool wide)
        {
            var style = ResolveHelpBoxStyleForStream();
            if (!style.wordWrap)
                return GetControlRect(true, MathF.Max(EditorGUIUtility.singleLineHeight, 38f));

            Rect r = BeginHorizontal();
            int savedIndent = EditorGUI.indentLevel;
            try
            {
                ReservePrefixLabelRect(wide ? GUIContent.none : EditorGUIUtility.blankContent, style);
                _ = GUILayoutUtility.GetRect(content, style);
            }
            finally
            {
                EditorGUI.indentLevel = savedIndent;
                EndHorizontal();
            }
            return r;
        }

        public static void HelpBox(string message, MessageType type, bool wide)
        {
            if (EditorGuiStream.IsRecording)
            {
                EditorGUI.RequireGUI();
                if (Compat.InspectorGuiStylesMeasured)
                {
                    Rect r;
                    using (EditorGuiStream.Suppress())
                    {
                        var content = EditorGUIUtility.TempHelpContent(message, EditorGUIUtility.TryGetHelpIcon(type));
                        r = ReserveHelpBoxLayoutRect(content, wide);
                    }
                    Unbound.Runtime.EditorGuiStream.PendingLayoutRect = r;
                }
                EditorGuiStream.RecordHelpBox(message, type);
                return;
            }
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.HelpBox")) return;
            EditorGUI.RequireGUI();
            if (Unbound.Runtime.EditorGuiStream.IsMeasuringLayoutPass)
            {
                var content = EditorGUIUtility.TempHelpContent(message, EditorGUIUtility.TryGetHelpIcon(type));
                ReserveHelpBoxLayoutRect(content, wide);
                return;
            }
            HelpBox(EditorGUIUtility.TempHelpContent(message, EditorGUIUtility.GetHelpIcon(type)), wide);
        }

        public static void HelpBox(GUIContent content, bool wide = true)
        {
            if (EditorGuiStream.IsRecording)
            {
                EditorGUI.RequireGUI();
                if (Compat.InspectorGuiStylesMeasured)
                {
                    Rect r;
                    using (EditorGuiStream.Suppress())
                        r = ReserveHelpBoxLayoutRect(content, wide);
                    Unbound.Runtime.EditorGuiStream.PendingLayoutRect = r;
                }
                EditorGuiStream.RecordHelpBox(content?.text ?? "", MessageType.Info);
                return;
            }
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUILayout.HelpBox")) return;
            EditorGUI.RequireGUI();
            if (Unbound.Runtime.EditorGuiStream.IsMeasuringLayoutPass)
            {
                ReserveHelpBoxLayoutRect(content, wide);
                return;
            }
            LabelField(wide ? GUIContent.none : EditorGUIUtility.blankContent, content, EditorStyles.helpBox);
        }
    }

    public sealed partial class EditorGUIUtility
    {
        static readonly GUIContent s_TempHelpContent = new GUIContent();
        static readonly Texture2D[] s_LightHelpIcons = new Texture2D[3];
        static readonly Texture2D[] s_DarkHelpIcons = new Texture2D[3];

        internal static GUIContent blankContent { get; } = new GUIContent(" ");

        internal static Texture2D infoIcon => EditorGUI.Unmeasured("UnityEditor.EditorGUIUtility.infoIcon") ? null : LoadHelpIcon(0, "console.infoicon");
        internal static Texture2D warningIcon => EditorGUI.Unmeasured("UnityEditor.EditorGUIUtility.warningIcon") ? null : LoadHelpIcon(1, "console.warnicon");
        internal static Texture2D errorIcon => EditorGUI.Unmeasured("UnityEditor.EditorGUIUtility.errorIcon") ? null : LoadHelpIcon(2, "console.erroricon");

        internal static Texture2D GetHelpIcon(MessageType type)
        {
            if (EditorGUI.Unmeasured("UnityEditor.EditorGUIUtility.GetHelpIcon")) return null;
            return type switch
            {
                MessageType.Info => infoIcon,
                MessageType.Warning => warningIcon,
                MessageType.Error => errorIcon,
                _ => null,
            };
        }

        internal static Texture2D TryGetHelpIcon(MessageType type)
        {
            try { return GetHelpIcon(type); }
            catch (InvalidOperationException) { return null; }
        }

        internal static GUIContent TempHelpContent(string message, Texture image)
        {
            s_TempHelpContent.text = message;
            s_TempHelpContent.image = image;
            s_TempHelpContent.tooltip = null;
            return s_TempHelpContent;
        }

        static Texture2D LoadHelpIcon(int slot, string name)
        {
            bool dark = isProSkin;
            var cache = dark ? s_DarkHelpIcons : s_LightHelpIcons;
            if (cache[slot] != null) return cache[slot];
            string path = $"icons/{(dark ? "d_" : "")}{name}.png";
            var texture = Unbound.UIElements.UiResources.EditorLoad(path) as Texture2D
                ?? throw new InvalidOperationException($"Unbound: Editor help icon '{path}' is unavailable.");
            cache[slot] = texture;
            return texture;
        }
    }
}
