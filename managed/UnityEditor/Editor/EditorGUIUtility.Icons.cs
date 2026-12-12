using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>The Editor's mouse cursors (the release's declaration).</summary>
    public enum MouseCursor
    {
        Arrow = 0,
        Text = 1,
        ResizeVertical = 2,
        ResizeHorizontal = 3,
        Link = 4,
        SlideArrow = 5,
        ResizeUpRight = 6,
        ResizeUpLeft = 7,
        MoveArrow = 8,
        RotateArrow = 9,
        ScaleArrow = 10,
        ArrowPlus = 11,
        ArrowMinus = 12,
        Pan = 13,
        Orbit = 14,
        Zoom = 15,
        FPS = 16,
        CustomCursor = 17,
        SplitResizeUpDown = 18,
        SplitResizeLeftRight = 19,
        NotAllowed = 20,
    }

    public sealed partial class EditorGUIUtility
    {
        /// <summary>Transient custom icons for built-in concrete engine ScriptableObject /
        /// MonoBehaviour subclasses (such as GUISkin), which in Unity have built-in MonoScripts
        /// that Unbound does not materialize as AssetDatabase assets.</summary>
        static readonly Dictionary<System.Type, Texture2D> s_BuiltinScriptIcons = new Dictionary<System.Type, Texture2D>();

        internal static void ClearDomainState()
        {
            s_BuiltinScriptIcons.Clear();
            MonoScript.ClearAllIconCaches();
        }

        static bool IsBuiltinScriptType(System.Type type) =>
            type != null
            && type != typeof(ScriptableObject)
            && type != typeof(MonoBehaviour)
            && !type.IsAbstract
            && !type.ContainsGenericParameters
            && EditorHooks.IsEngineOrEditorAssembly(type.Assembly)
            && (typeof(ScriptableObject).IsAssignableFrom(type) || typeof(MonoBehaviour).IsAssignableFrom(type));

        /// <summary>
        /// Custom icon associated with a <see cref="GameObject"/> or <see cref="MonoScript"/>
        /// (measured on Unity 6000.0.71f1: tests/projects/objecticons, tests/projects/editorwindowgui):
        /// GameObject icons are stored per-instance in <see cref="GameObject.m_Icon"/>; MonoScript
        /// icons are stored on the MonoScript (shared by all MonoBehaviour and ScriptableObject
        /// instances of that script, initialized from <see cref="MonoImporter"/> <c>.meta</c> and
        /// reset on reimport); built-in concrete engine ScriptableObject/MonoBehaviour types share
        /// a per-type icon; other Components, assets, bare ScriptableObject, and secondary classes
        /// without a MonoScript are silently ignored on set and return null on get. A null object
        /// throws ArgumentNullException and a destroyed object throws MissingReferenceException.
        /// </summary>
        public static void SetIconForObject(Object obj, Texture2D icon)
        {
            if (!Compat.EditorWindowGuiMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.SetIconForObject");
                return;
            }
            if (!obj) throw ObjectErrors.Argument(obj, "obj");
            Texture2D liveIcon = icon ? icon : null;
            if (obj is GameObject go)
            {
                go.m_Icon = liveIcon;
                return;
            }
            if (obj is MonoScript directScript)
            {
                directScript.SetCustomIcon(liveIcon);
                return;
            }
            if (obj is MonoBehaviour || obj is ScriptableObject)
            {
                var type = obj.GetType();
                var script = MonoScript.FromType(type);
                if (script != null)
                {
                    script.SetCustomIcon(liveIcon);
                    return;
                }
                if (IsBuiltinScriptType(type))
                {
                    if (liveIcon == null) s_BuiltinScriptIcons.Remove(type);
                    else s_BuiltinScriptIcons[type] = liveIcon;
                }
            }
        }

        /// <summary>The custom icon associated with <paramref name="obj"/> (via
        /// <see cref="SetIconForObject"/>, <see cref="GameObject.m_Icon"/>, or the script's
        /// <see cref="MonoImporter"/> icon; a destroyed icon reads as null), else null.</summary>
        public static Texture2D GetIconForObject(Object obj)
        {
            if (!Compat.EditorWindowGuiMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.GetIconForObject");
                return null;
            }
            if (!obj) throw ObjectErrors.Argument(obj, "obj");
            if (obj is GameObject go)
                return go.m_Icon ? go.m_Icon : null;
            if (obj is MonoScript directScript)
                return directScript.GetCustomIcon();
            if (obj is MonoBehaviour || obj is ScriptableObject)
                return GetCustomIconForScriptType(obj.GetType());
            return null;
        }

        internal static Texture2D GetCustomIconForScriptType(System.Type type)
        {
            if (!Compat.EditorWindowGuiMeasured || type == null) return null;
            if (!typeof(MonoBehaviour).IsAssignableFrom(type) && !typeof(ScriptableObject).IsAssignableFrom(type))
                return null;
            var script = MonoScript.FromType(type);
            if (script != null) return script.GetCustomIcon();
            if (IsBuiltinScriptType(type) && s_BuiltinScriptIcons.TryGetValue(type, out var icon))
            {
                if (icon) return icon;
                s_BuiltinScriptIcons.Remove(type);
            }
            return null;
        }

        public static void AddCursorRect(Rect position, MouseCursor mouse) => AddCursorRect(position, mouse, 0);

        /// <summary>Unity's C#: a cursor rect is added in a repaint (outside OnGUI there is no current
        /// event, and the call throws NullReferenceException; measured: tests/projects/editorwindowgui
        /// cursor.*), clipped to the topmost clip. Unbound draws no editor view, so the rect
        /// changes no cursor.</summary>
        public static void AddCursorRect(Rect position, MouseCursor mouse, int controlID)
        {
            if (Event.current.type != EventType.Repaint) return;
            Rect r = GUIClip.Unclip(position);
            Rect clip = GUIClip.topmostRect;
            Rect clipped = Rect.MinMaxRect(Mathf.Max(r.x, clip.x), Mathf.Max(r.y, clip.y), Mathf.Min(r.xMax, clip.xMax), Mathf.Min(r.yMax, clip.yMax));
            if (clipped.width <= 0 || clipped.height <= 0) return;
            Stubs.Ignored("EditorGUIUtility.AddCursorRect", "changes no cursor (Unbound draws no editor view)");
        }
    }
}
