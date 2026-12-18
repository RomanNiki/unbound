using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    /// <summary>The built-in GUI skins EditorGUIUtility.GetBuiltinSkin names.</summary>
    public enum EditorSkin
    {
        Game = 0,
        Inspector = 1,
        Scene = 2,
    }

    /// <summary>
    /// Editor GUI sizing. The private fields keep Unity's names: inspector plugins (Odin) read and
    /// write them by reflection.
    /// </summary>
    public sealed partial class EditorGUIUtility : GUIUtility
    {
        static float s_LabelWidth;
        internal static float ExplicitLabelWidth => s_LabelWidth;
        static float s_FieldWidth;
        internal static int s_FontIsBold = -1;
        static Stack<float> s_ContextWidthStack = new Stack<float>(10);

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorMaterialEditorFamily)]
        internal static void SetBoldDefaultFont(bool isBold)
        {
            if (!Unbound.Runtime.Compat.EditorMaterialEditorMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIUtility.SetBoldDefaultFont");
                return;
            }
            int wantsBold = isBold ? 1 : 0;
            if (wantsBold != s_FontIsBold)
            {
                if (isBold)
                    Unbound.Runtime.Stubs.Ignored("EditorGUIUtility.SetBoldDefaultFont",
                        "tracks bold state for GetBoldDefaultFont without switching GUIStyle's default font");
                s_FontIsBold = wantsBold;
            }
        }

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorMaterialEditorFamily)]
        internal static bool GetBoldDefaultFont()
        {
            if (!Unbound.Runtime.Compat.EditorMaterialEditorMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIUtility.GetBoldDefaultFont");
                return default;
            }
            return s_FontIsBold == 1;
        }

        internal static Object GetBuiltinExtraResource(System.Type type, string path) => Unbound.Runtime.BuiltinResources.GetExtra(type, path);

        public static bool hierarchyMode { get; set; }

        static int? s_SkinIndex;

        internal static void ResetSkinIndexForTests() => s_SkinIndex = null;

        /// <summary>The dark (Pro) skin is the Editor's: initialized from the user's choice in
        /// preferences (<c>UserSkin</c>, dark when never chosen) and updated via <see cref="skinIndex"/>.</summary>
        public static bool isProSkin => Compat.EditorGuiPrefsHelpersMeasured
            ? skinIndex == 1
            : EditorPrefs.GetInt("UserSkin", 1) == 1;

        internal static int skinIndex
        {
            get
            {
                if (!Compat.EditorGuiPrefsHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUIUtility.skinIndex");
                    return default;
                }
                return s_SkinIndex ??= EditorPrefs.GetInt("UserSkin", 1);
            }
            set
            {
                if (!Compat.EditorGuiPrefsHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUIUtility.skinIndex");
                    return;
                }
                s_SkinIndex = value;
                EditorPrefs.SetIntSilent("UserSkin", value);
            }
        }

        internal static void Internal_SwitchSkin()
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.Internal_SwitchSkin");
                return;
            }
            skinIndex = 1 - skinIndex;
        }

        internal static string GetHyperlinkColorForSkin()
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.GetHyperlinkColorForSkin");
                return default;
            }
            return skinIndex == 1 ? "#40a0ff" : "#0000FF";
        }

        /// <summary>A built-in skin: the game's, the Editor's light one (Inspector) or its dark
        /// one (Scene) (matches the Unity 6000.0.71f1 Editor with the dark theme,
        /// tests/projects/editorskin skin/*/name; not measured with the light theme).</summary>
        public static GUISkin GetBuiltinSkin(EditorSkin skin) => GUIUtility.GetBuiltinSkin((int)skin);

        public new static float pixelsPerPoint => GUIUtility.pixelsPerPoint;

        /// <summary>Whether gizmos may be drawn for <paramref name="obj"/> against the current
        /// camera (measured: tests/projects/editorguirest <c>gizmosAllowed.*</c>).</summary>
        [Unbound.ImplementedIn(Compat.EditorGuiRestFamily)]
        internal static bool IsGizmosAllowedForObject(Object obj)
        {
            if (!Compat.EditorGuiRestMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.IsGizmosAllowedForObject");
                return default;
            }
            if (obj == null) return true;
            if (obj is ScriptableObject) return false;
            if (obj is Component component)
            {
                var go = component.gameObject;
                if (go == null || !go.activeInHierarchy) return false;
                if (SceneVisibilityManager.IsHiddenAndVisibilityEnabled(go)) return false;
                var cam = Camera.current;
                if (cam != null)
                {
                    ulong camMask;
                    if (cam.overrideSceneCullingMask != 0UL)
                        camMask = cam.overrideSceneCullingMask;
                    else if (cam.scene.IsValid())
                        camMask = SceneManagement.EditorSceneManager.GetSceneCullingMask(cam.scene);
                    else
                        camMask = cam.gameObject != null ? cam.gameObject.sceneCullingMask : SceneManagement.SceneCullingMasks.DefaultSceneCullingMask;
                    if ((go.sceneCullingMask & camMask) == 0UL) return false;
                }
                else
                {
                    Stubs.Ignored("UnityEditor.EditorGUIUtility.IsGizmosAllowedForObject (null Camera.current)",
                        "skipping camera scene culling mask check because Camera.current is null");
                }
                return true;
            }
            return true;
        }

        public static Rect PointsToPixels(Rect rect)
        {
            float ppp = pixelsPerPoint;
            rect.x *= ppp;
            rect.y *= ppp;
            rect.width *= ppp;
            rect.height *= ppp;
            return rect;
        }

        public static Vector2 PointsToPixels(Vector2 position)
        {
            float ppp = pixelsPerPoint;
            position.x *= ppp;
            position.y *= ppp;
            return position;
        }

        public static Rect PixelsToPoints(Rect rect)
        {
            float inv = 1f / pixelsPerPoint;
            rect.x *= inv;
            rect.y *= inv;
            rect.width *= inv;
            rect.height *= inv;
            return rect;
        }

        public static Vector2 PixelsToPoints(Vector2 position)
        {
            float inv = 1f / pixelsPerPoint;
            position.x *= inv;
            position.y *= inv;
            return position;
        }

        static readonly Dictionary<string, GUIContent> s_TrContents = new Dictionary<string, GUIContent>();
        static readonly Dictionary<string, GUIContent> s_TextGUIContents = new Dictionary<string, GUIContent>();
        static readonly Dictionary<string, GUIContent> s_IconGUIContents = new Dictionary<string, GUIContent>();

        static Texture2D InnerLoadIcon(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (!Unbound.Runtime.Native.IsReady) return EditorIcons.LoadNamed(name);
            var tex = Load("icons/processed/" + name + ".asset") as Texture2D;
            if (!tex) tex = Load("icons/" + name + ".png") as Texture2D;
            if (!tex) tex = Load(name) as Texture2D;
            if (!tex) tex = Unbound.UIElements.UiResources.EditorLoadByName(name) as Texture2D;
            return tex;
        }

        static Texture2D LoadIconForSkinCore(string name, int skinIndex)
        {
            if (string.IsNullOrEmpty(name)) return null;
            if (pixelsPerPoint > 1f)
                Unbound.Runtime.Stubs.Ignored("UnityEditor.EditorGUIUtility.LoadIcon.HiDPI", "Unbound does not select @2x icons when pixelsPerPoint > 1 yet");
            if (skinIndex == 0) return InnerLoadIcon(name);
            int slash = name.LastIndexOf('/');
            string darkName = slash < 0 ? "d_" + name : name.Substring(0, slash + 1) + "d_" + name.Substring(slash + 1);
            var tex = InnerLoadIcon(darkName);
            if (!tex) tex = InnerLoadIcon(name);
            return tex;
        }

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorGuiHelpersFamily)]
        internal static Texture2D LoadIcon(string name)
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIUtility.LoadIcon");
                return default;
            }
            return LoadIconForSkinCore(name, isProSkin ? 1 : 0);
        }

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorGuiHelpersFamily)]
        internal static Texture2D LoadIconRequired(string name)
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIUtility.LoadIconRequired");
                return default;
            }
            var tex = LoadIcon(name);
            if (!tex)
                Debug.LogErrorFormat(
                    "Unable to load the icon: '{0}'.\nNote that either full project path should be used (with extension) " +
                    "or just the icon name if the icon is located in the following location: 'Assets/Editor Default Resources/Icons/' (without extension, since png is assumed)",
                    name);
            return tex;
        }

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorGuiHelpersFamily)]
        internal static GUIContent TextContentWithIcon(string textAndTooltip, string icon)
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIUtility.TextContentWithIcon");
                return default;
            }
            textAndTooltip ??= "";
            icon ??= "";
            string key = $"{textAndTooltip}|{icon}|{pixelsPerPoint}";
            if (!s_TextGUIContents.TryGetValue(key, out var gc))
            {
                string[] strings = GetNameAndTooltipString(textAndTooltip);
                gc = new GUIContent(strings[1]) { image = LoadIconRequired(icon) };
                if (strings[2] != null)
                    gc.tooltip = strings[2];
                s_TextGUIContents[key] = gc;
            }
            return gc;
        }

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorGuiHelpersFamily)]
        internal static string[] GetNameAndTooltipString(string nameAndTooltip)
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIUtility.GetNameAndTooltipString");
                return System.Array.Empty<string>();
            }
            var retval = new string[3];
            string[] s1 = nameAndTooltip.Split('|');
            switch (s1.Length)
            {
                case 0:
                    retval[0] = "";
                    retval[1] = "";
                    break;
                case 1:
                    retval[0] = s1[0].Trim();
                    retval[1] = retval[0];
                    break;
                case 2:
                    retval[0] = s1[0].Trim();
                    retval[1] = retval[0];
                    retval[2] = s1[1].Trim();
                    break;
                default:
                    Debug.LogError("Error in Tooltips: Too many strings in line beginning with '" + s1[0] + "'");
                    break;
            }
            return retval;
        }

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorGuiHelpersFamily)]
        internal static Texture2D FindTexture(System.Type type)
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIUtility.FindTexture");
                return default;
            }
            if (type == null) throw new System.ArgumentNullException(nameof(type));
            return EditorIcons.OwnClassIcon(type);
        }

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorGuiHelpersFamily)]
        internal static Texture2D LightenTexture(Texture2D texture)
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIUtility.LightenTexture");
                return default;
            }
            if (!texture) return texture;
            var outTexture = new Texture2D(texture.width, texture.height);
            var outColorArray = outTexture.GetPixels();
            var colorArray = texture.GetPixels();
            for (int i = 0; i < colorArray.Length; i++)
                outColorArray[i] = LightenColor(colorArray[i]);
            outTexture.hideFlags = HideFlags.HideAndDontSave;
            outTexture.SetPixels(outColorArray);
            outTexture.Apply();
            return outTexture;
        }

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorGuiHelpersFamily)]
        internal static Color LightenColor(Color color)
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIUtility.LightenColor");
                return default;
            }
            Color.RGBToHSV(color, out float h, out _, out _);
            var outColor = Color.HSVToRGB((h + 0.5f) % 1f, 0f, 0.8f);
            outColor.a = color.a;
            return outColor;
        }

        public static GUIContent TrTextContent(string key, string text, string tooltip, Texture icon)
        {
            if (!s_TrContents.TryGetValue(key, out var content))
            {
                content = new GUIContent(L10n.Tr(text));
                if (tooltip != null) content.tooltip = L10n.Tr(tooltip);
                if (icon != null) content.image = icon;
                s_TrContents[key] = content;
            }
            return content;
        }

        public static GUIContent TrTextContent(string text, string tooltip = null, Texture icon = null) =>
            TrTextContent($"{text ?? ""}|{tooltip ?? ""}", text, tooltip, icon);

        public static GUIContent TrTextContent(string text, string tooltip, string iconName)
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
                return TrTextContent(text, tooltip, (Texture)null);
            string key = iconName == null
                ? $"{text ?? ""}|{tooltip ?? ""}"
                : $"{text ?? ""}|{tooltip ?? ""}|{iconName}|{pixelsPerPoint}";
            return TrTextContent(key, text, tooltip, LoadIconRequired(iconName));
        }

        public static GUIContent TrTextContent(string text, Texture icon) => TrTextContent(text, null, icon);

        public static GUIContent TrTextContentWithIcon(string text, Texture icon) => TrTextContent(text, null, icon);

        public static GUIContent TrTextContentWithIcon(string text, string iconName) =>
            Unbound.Runtime.Compat.EditorGuiHelpersMeasured ? TrTextContent(text, null, iconName) : TrTextContent(text, null, (Texture)null);

        public static GUIContent TrTextContentWithIcon(string text, string tooltip, string iconName) =>
            Unbound.Runtime.Compat.EditorGuiHelpersMeasured ? TrTextContent(text, tooltip, iconName) : TrTextContent(text, tooltip, (Texture)null);

        public static GUIContent TrTextContentWithIcon(string text, string tooltip, Texture icon) => TrTextContent(text, tooltip, icon);

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorGuiHelpersFamily)]
        public static GUIContent TrTextContentWithIcon(string text, string tooltip, MessageType messageType)
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIUtility.TrTextContentWithIcon");
                return default;
            }
            return TrTextContent(text, tooltip, GetHelpIcon(messageType));
        }

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorGuiHelpersFamily)]
        public static GUIContent TrTextContentWithIcon(string text, MessageType messageType)
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIUtility.TrTextContentWithIcon");
                return default;
            }
            return TrTextContentWithIcon(text, null, messageType);
        }

        /// <summary>A temporary content: its text, no tooltip (null, measured).</summary>
        public static GUIContent TrTempContent(string t) =>
            Unbound.Runtime.Compat.EditorGuiHelpersMeasured
                ? TempContent(L10n.Tr(t))
                : new GUIContent(L10n.Tr(t)) { tooltip = null };

        public static GUIContent[] TrTempContent(string[] texts)
        {
            var result = new GUIContent[texts.Length];
            for (int i = 0; i < texts.Length; i++) result[i] = new GUIContent(L10n.Tr(texts[i]));
            return result;
        }

        public static GUIContent[] TrTempContent(string[] texts, string[] tooltips)
        {
            var result = new GUIContent[texts.Length];
            for (int i = 0; i < texts.Length; i++) result[i] = new GUIContent(L10n.Tr(texts[i]), L10n.Tr(tooltips[i]));
            return result;
        }

        public static GUIContent TrIconContent(string iconName, string tooltip = null) =>
            Unbound.Runtime.Compat.EditorGuiHelpersMeasured
                ? TrIconContent(iconName, tooltip, false)
                : new GUIContent(null, null, tooltip);

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorGuiHelpersFamily)]
        internal static GUIContent TrIconContent(string iconName, string tooltip, bool lightenTexture)
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIUtility.TrIconContent");
                return default;
            }
            string key = tooltip == null ? $"{iconName}|{pixelsPerPoint}" : $"{iconName}|{tooltip}|{pixelsPerPoint}";
            if (s_IconGUIContents.TryGetValue(key, out var gc))
                return gc;
            gc = new GUIContent();
            if (tooltip != null)
                gc.tooltip = L10n.Tr(tooltip);
            gc.image = LoadIconRequired(iconName);
            if (lightenTexture && gc.image is Texture2D tex2D)
                gc.image = LightenTexture(tex2D);
            s_IconGUIContents[key] = gc;
            return gc;
        }

        public static GUIContent TrIconContent(Texture icon, string tooltip = null)
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
                return new GUIContent(null, icon, tooltip);
            if (tooltip != null && s_IconGUIContents.TryGetValue(tooltip, out var gc))
                return gc;
            gc = new GUIContent { image = icon };
            if (tooltip != null)
            {
                gc.tooltip = L10n.Tr(tooltip);
                s_IconGUIContents[tooltip] = gc;
            }
            return gc;
        }

        [Unbound.ImplementedIn(Unbound.Runtime.Compat.EditorGuiHelpersFamily)]
        internal static GUIContent TrIconContent<T>(string tooltip = null) where T : Object
        {
            if (!Unbound.Runtime.Compat.EditorGuiHelpersMeasured)
            {
                Unbound.Runtime.Stubs.NotImplemented("UnityEditor.EditorGUIUtility.TrIconContent");
                return default;
            }
            return TrIconContent(FindTexture(typeof(T)), tooltip);
        }

        /// <summary>A project asset by path (packages load their icons so), else one under
        /// "Assets/Editor Default Resources", else a resource of the Editor itself by its path
        /// there (the documented order of the last two; fonts, skins, style sheets, UXML and
        /// textures in uncompressed formats load, tests/projects/editorskin font/*). A resource
        /// the Editor finds by its bare name (its icons) is not looked up: null.</summary>
        public static Object Load(string path)
        {
            if (path == null) throw new System.NullReferenceException("Object reference not set to an instance of an object");
            if (path.Length == 0) throw new System.ArgumentException("The input asset path cannot be empty.", nameof(path));
            return AssetDatabase.LoadAssetAtPath(path, typeof(Object))
                ?? AssetDatabase.LoadAssetAtPath("Assets/Editor Default Resources/" + path, typeof(Object))
                ?? Unbound.UIElements.UiResources.EditorLoad(path);
        }

        /// <summary>Loads an editor resource via <see cref="Load(string)"/> and logs an error when missing.</summary>
        public static Object LoadRequired(string path)
        {
            var obj = Load(path);
            if (obj == null) Debug.LogError("Unable to find required resource at " + path);
            return obj;
        }

        /// <summary>Highlights an object in the Hierarchy and Project windows that show it. The
        /// Editor answers with no exception and no log (tests/projects/editorlayout
        /// util/pingObject); Unbound has no such window to highlight in.</summary>
        public static void PingObject(Object obj)
        {
            if (obj != null) PingObject(obj.GetInstanceID());
        }

        [Unbound.EditorFaithful("highlights the object in the Hierarchy and Project windows, which Unbound does not have; no exception and no log, as in the Editor (tests/projects/editorlayout util/pingObject)")]
        public static void PingObject(int targetInstanceID) { }

        /// <summary>Unity's: the top clip's width, else the view's; outside a GUI pass there is no
        /// clip and no view, so it throws (the windowed Editor: tests/projects/editorui
        /// EditorGUI.GetPropertyHeight.area).</summary>
        internal static float CalcContextWidth()
        {
            float width = GUIClip.Depth > 0 ? GUIClip.GetTopRect().width : 0f;
            if (width < 1f || width >= 40000f)
            {
                if (s_CurrentViewWidth > 0f) return s_CurrentViewWidth;
                GUIUtility.CheckOnGUI();
                return Screen.width;
            }
            return width;
        }

        internal static void LockContextWidth() => s_ContextWidthStack.Push(CalcContextWidth());

        internal static void UnlockContextWidth()
        {
            if (s_ContextWidthStack.Count > 0) s_ContextWidthStack.Pop();
        }

        /// <summary>The width of the current GUI area: the innermost group's, else the screen's.</summary>
        internal static float contextWidth
        {
            get
            {
                if (s_ContextWidthStack.Count > 0 && s_ContextWidthStack.Peek() > 0f) return s_ContextWidthStack.Peek();
                return CalcContextWidth();
            }
        }

        public static float labelWidth
        {
            get
            {
                if (s_LabelWidth > 0f) return s_LabelWidth;
                return hierarchyMode ? Mathf.Max(Mathf.Ceil(contextWidth * 0.45f) - 40f, 120f) : 150f;
            }
            set => s_LabelWidth = value;
        }

        public static float fieldWidth
        {
            get => s_FieldWidth > 0f ? s_FieldWidth : 50f;
            set => s_FieldWidth = value;
        }

        [Obsolete("This field is no longer used by any builtin controls. If passing this field to GetControlID, explicitly use the FocusType enum instead.", false)]
        public static FocusType native = FocusType.Keyboard;

        internal enum ComparisonViewMode
        {
            None = 0,
            Original = 1,
            Modified = 2,
        }

        static readonly GUIContent s_Image = new GUIContent();
        static readonly GUIContent s_TextImage = new GUIContent();
        static GUIStyle s_BasicTextureStyle;
        static ComparisonViewMode s_ComparisonViewMode = ComparisonViewMode.None;
        static float s_LeftMarginCoord;
        static Action<GenericMenu, SerializedProperty> s_ContextualPropertyMenu;

        internal static event Action<GenericMenu, SerializedProperty> contextualPropertyMenu
        {
            add
            {
                if (!Compat.EditorGuiPrefsHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUIUtility.contextualPropertyMenu");
                    return;
                }
                s_ContextualPropertyMenu += value;
            }
            remove
            {
                if (!Compat.EditorGuiPrefsHelpersMeasured) return;
                s_ContextualPropertyMenu -= value;
            }
        }

        internal static void BeginPropertyCallback(Rect totalRect, SerializedProperty property)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.BeginPropertyCallback");
                return;
            }
            NotifyBeginProperty(totalRect, property);
        }

        internal static void ContextualPropertyMenuCallback(GenericMenu gm, SerializedProperty prop)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.ContextualPropertyMenuCallback");
                return;
            }
            if (s_ContextualPropertyMenu != null)
            {
                if (gm.GetItemCount() > 0)
                    gm.AddSeparator("");
                s_ContextualPropertyMenu(gm, prop);
            }
        }

        internal static string FormatObjectNameWithInfo(Object obj)
        {
            if (!obj) return string.Empty;
            var objType = obj.GetType();
            return (obj is Component || obj is ScriptableObject)
                ? $"{obj.name} ({ObjectNames.NicifyVariableName(objType.Name)})"
                : obj.name;
        }

        internal static string GetObjectNameWithInfo(Object obj)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.GetObjectNameWithInfo");
                return default;
            }
            return FormatObjectNameWithInfo(obj);
        }

        public static Rect GetMainWindowPosition()
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.GetMainWindowPosition");
                return default;
            }
            return new Rect(0f, 0f, 1000f, 600f);
        }

        internal static Rect GetCenteredWindowPosition(Rect parentWindowPosition, Vector2 size)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.GetCenteredWindowPosition");
                return default;
            }
            var pos = new Rect
            {
                x = 0f,
                y = 0f,
                width = Mathf.Min(size.x, parentWindowPosition.width * 0.90f),
                height = Mathf.Min(size.y, parentWindowPosition.height * 0.90f),
            };
            pos.x = parentWindowPosition.x + (parentWindowPosition.width - pos.width) * 0.5f;
            pos.y = parentWindowPosition.y + (parentWindowPosition.height - pos.height) * 0.5f;
            return pos;
        }

        public static List<Rect> GetFlowLayoutedRects(Rect rect, GUIStyle style, float horizontalSpacing, float verticalSpacing, List<string> items)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.GetFlowLayoutedRects");
                return new List<Rect>();
            }
            var result = new List<Rect>(items.Count);
            var curPos = rect.position;
            foreach (string item in items)
            {
                var gc = TempContent(item);
                var itemSize = style.CalcSize(gc);
                var itemRect = new Rect(curPos, itemSize);
                if (curPos.x + itemSize.x + horizontalSpacing >= rect.xMax)
                {
                    curPos.x = rect.x;
                    curPos.y += itemSize.y + verticalSpacing;
                    itemRect.position = curPos;
                }
                result.Add(itemRect);
                curPos.x += itemSize.x + horizontalSpacing;
            }
            return result;
        }

        internal static GUIContent TextContent(string textAndTooltip)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.TextContent");
                return default;
            }
            textAndTooltip ??= "";
            if (!s_TextGUIContents.TryGetValue(textAndTooltip, out var gc))
            {
                string[] strings = GetNameAndTooltipString(textAndTooltip);
                gc = new GUIContent(strings[1]);
                if (strings[2] != null)
                    gc.tooltip = strings[2];
                s_TextGUIContents[textAndTooltip] = gc;
            }
            return gc;
        }

        internal static string GetIconPathFromAttribute(Type type)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.GetIconPathFromAttribute");
                return default;
            }
            if (Attribute.IsDefined(type, typeof(IconAttribute)))
            {
                var attributes = type.GetCustomAttributes(typeof(IconAttribute), true);
                for (int i = 0; i < attributes.Length; i++)
                    if (attributes[i] is IconAttribute iconAttr)
                        return iconAttr.path;
            }
            return null;
        }

        internal static GUIContent TempContent(string text, string tip)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.TempContent");
                return default;
            }
            s_Text.image = null;
            s_Text.text = text;
            s_Text.tooltip = tip;
            return s_Text;
        }

        internal static GUIContent TempContent(Texture i)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.TempContent");
                return default;
            }
            s_Image.image = i;
            s_Image.text = null;
            s_Image.tooltip = null;
            return s_Image;
        }

        internal static GUIContent TempContent(string t, Texture i)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.TempContent");
                return default;
            }
            s_TextImage.image = i;
            s_TextImage.text = t;
            s_TextImage.tooltip = null;
            return s_TextImage;
        }

        internal static GUIContent[] TempContent(string[] texts)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.TempContent");
                return Array.Empty<GUIContent>();
            }
            var retval = new GUIContent[texts.Length];
            for (int i = 0; i < texts.Length; i++)
                retval[i] = new GUIContent(texts[i]);
            return retval;
        }

        internal static GUIContent[] TempContent(string[] texts, string[] tooltips)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.TempContent");
                return Array.Empty<GUIContent>();
            }
            var retval = new GUIContent[texts.Length];
            for (int i = 0; i < texts.Length; i++)
                retval[i] = new GUIContent(texts[i], tooltips[i]);
            return retval;
        }

        internal static GUIStyle GetBasicTextureStyle(Texture2D tex)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.GetBasicTextureStyle");
                return default;
            }
            s_BasicTextureStyle ??= new GUIStyle();
            s_BasicTextureStyle.normal.background = tex;
            return s_BasicTextureStyle;
        }

        const string k_LookLikeControlsObsoleteMessage =
            "LookLikeControls and LookLikeInspector modes are deprecated.Use EditorGUIUtility.labelWidth and EditorGUIUtility.fieldWidth to control label and field widths.";

        [Obsolete(k_LookLikeControlsObsoleteMessage, false)]
        public static void LookLikeControls(float _labelWidth, float _fieldWidth)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.LookLikeControls");
                return;
            }
            fieldWidth = _fieldWidth;
            labelWidth = _labelWidth;
        }

        [Obsolete(k_LookLikeControlsObsoleteMessage, false)]
        public static void LookLikeControls(float _labelWidth)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.LookLikeControls");
                return;
            }
            LookLikeControls(_labelWidth, 0f);
        }

        [Obsolete(k_LookLikeControlsObsoleteMessage, false)]
        public static void LookLikeControls()
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.LookLikeControls");
                return;
            }
            LookLikeControls(0f, 0f);
        }

        [Obsolete("LookLikeControls and LookLikeInspector modes are deprecated.", false)]
        public static void LookLikeInspector()
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.LookLikeInspector");
                return;
            }
            fieldWidth = 0f;
            labelWidth = 0f;
        }

        internal static Rect ComputeDragZoneRect(Rect position, bool hasLabel = true) =>
            new Rect(position.x, position.y, hasLabel ? labelWidth : 0f, position.height);

        internal static Rect DragZoneRect(Rect position, bool hasLabel = true)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.DragZoneRect");
                return default;
            }
            return ComputeDragZoneRect(position, hasLabel);
        }

        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        [Obsolete("EditorGUIUtility.RGBToHSV is obsolete. Use Color.RGBToHSV instead (UnityUpgradable) -> [UnityEngine] UnityEngine.Color.RGBToHSV(*)", true)]
        public static void RGBToHSV(Color rgbColor, out float H, out float S, out float V)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                H = default;
                S = default;
                V = default;
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.RGBToHSV");
                return;
            }
            Color.RGBToHSV(rgbColor, out H, out S, out V);
        }

        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        [Obsolete("EditorGUIUtility.HSVToRGB is obsolete. Use Color.HSVToRGB instead (UnityUpgradable) -> [UnityEngine] UnityEngine.Color.HSVToRGB(*)", true)]
        public static Color HSVToRGB(float H, float S, float V)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.HSVToRGB");
                return default;
            }
            return Color.HSVToRGB(H, S, V);
        }

        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        [Obsolete("EditorGUIUtility.HSVToRGB is obsolete. Use Color.HSVToRGB instead (UnityUpgradable) -> [UnityEngine] UnityEngine.Color.HSVToRGB(*)", true)]
        public static Color HSVToRGB(float H, float S, float V, bool hdr)
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.HSVToRGB");
                return default;
            }
            return Color.HSVToRGB(H, S, V, hdr);
        }

        internal static ComparisonViewMode comparisonViewMode
        {
            get
            {
                if (!Compat.EditorGuiPrefsHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUIUtility.comparisonViewMode");
                    return default;
                }
                return s_ComparisonViewMode;
            }
            set
            {
                if (!Compat.EditorGuiPrefsHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUIUtility.comparisonViewMode");
                    return;
                }
                s_ComparisonViewMode = value;
            }
        }

        internal static float leftMarginCoord
        {
            get
            {
                if (!Compat.EditorGuiPrefsHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUIUtility.leftMarginCoord");
                    return default;
                }
                return s_LeftMarginCoord;
            }
            set
            {
                if (!Compat.EditorGuiPrefsHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUIUtility.leftMarginCoord");
                    return;
                }
                s_LeftMarginCoord = value;
            }
        }

        internal static EventType magnifyGestureEventType
        {
            get
            {
                if (!Compat.EditorGuiPrefsHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUIUtility.magnifyGestureEventType");
                    return default;
                }
                return (EventType)1000;
            }
        }

        internal static EventType swipeGestureEventType
        {
            get
            {
                if (!Compat.EditorGuiPrefsHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUIUtility.swipeGestureEventType");
                    return default;
                }
                return (EventType)1001;
            }
        }

        internal static EventType rotateGestureEventType
        {
            get
            {
                if (!Compat.EditorGuiPrefsHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUIUtility.rotateGestureEventType");
                    return default;
                }
                return (EventType)1002;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static void SetVisibleLayers(int layers)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.SetVisibleLayers");
                return;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static void SetLockedLayers(int layers)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.SetLockedLayers");
                return;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static void SetCurrentViewCursor(Texture2D texture, Vector2 hotspot, MouseCursor type)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.SetCurrentViewCursor");
                return;
            }
            if (GUIUtility.guiDepth <= 0 || GUIUtility.s_SkinMode != 1)
                Debug.LogError("EditorGUIUtility.SetCurrentViewCursor called outside an editor OnGUI");
            else
                Stubs.Ignored("UnityEditor.EditorGUIUtility.SetCurrentViewCursor", "Setting view cursor inside an editor OnGUI is not supported in headless/batch Unbound.");
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static void ClearCurrentViewCursor()
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.ClearCurrentViewCursor");
                return;
            }
            if (GUIUtility.guiDepth <= 0 || GUIUtility.s_SkinMode != 1)
                Debug.LogError("EditorGUIUtility.ClearCurrentViewCursor called outside an editor OnGUI");
            else
                Stubs.Ignored("UnityEditor.EditorGUIUtility.ClearCurrentViewCursor", "Clearing view cursor inside an editor OnGUI is not supported in headless/batch Unbound.");
        }

        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        internal static Texture2D LoadIconForSkin(string name, int in_SkinIndex)
        {
            if (!Compat.EditorToolsUtilsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.LoadIconForSkin");
                return default;
            }
            return LoadIconForSkinCore(name, in_SkinIndex);
        }

        [Obsolete("RenderGameViewCameras is no longer supported.Consider rendering cameras manually.", true)]
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static void RenderGameViewCameras(RenderTexture target, int targetDisplay, Rect screenRect, Vector2 mousePosition, bool gizmos)
        {
            if (!Compat.EditorToolsUtilsMeasured)
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.RenderGameViewCameras");
        }

        [Obsolete("RenderGameViewCameras is no longer supported.Consider rendering cameras manually.", true)]
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static void RenderGameViewCameras(Rect cameraRect, bool gizmos, bool gui)
        {
            if (!Compat.EditorToolsUtilsMeasured)
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.RenderGameViewCameras");
        }

        [Obsolete("RenderGameViewCameras is no longer supported.Consider rendering cameras manually.", true)]
        [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
        [Unbound.ImplementedIn(Compat.EditorToolsUtilsFamily)]
        public static void RenderGameViewCameras(Rect cameraRect, Rect statsRect, bool gizmos, bool gui)
        {
            if (!Compat.EditorToolsUtilsMeasured)
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.RenderGameViewCameras");
        }

        static readonly List<Object> s_DomainReloadCleanupResources = new List<Object>();

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        internal static void RegisterResourceForCleanupOnDomainReload(Object obj)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.RegisterResourceForCleanupOnDomainReload");
                return;
            }
            if (obj == null) return;
            if (!s_DomainReloadCleanupResources.Contains(obj))
                s_DomainReloadCleanupResources.Add(obj);
        }

        internal static void CleanupDomainReloadResources()
        {
            if (s_DomainReloadCleanupResources.Count == 0) return;
            var items = s_DomainReloadCleanupResources.ToArray();
            s_DomainReloadCleanupResources.Clear();
            for (int i = 0; i < items.Length; i++)
            {
                var obj = items[i];
                if (obj != null)
                {
                    try { Object.DestroyImmediate(obj); }
                    catch (Exception e) { Debug.LogException(e); }
                }
            }
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        internal static Texture2D LoadGeneratedIconOrNormalIcon(string name)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorGUIUtility.LoadGeneratedIconOrNormalIcon");
                return default;
            }
            if (string.IsNullOrEmpty(name)) return null;
            if (pixelsPerPoint > 1f)
                Stubs.Ignored("UnityEditor.EditorGUIUtility.LoadGeneratedIconOrNormalIcon.HiDPI",
                    "Unbound does not select @2x icons when pixelsPerPoint > 1 yet");
            return InnerLoadIcon(name);
        }

        public partial class PropertyCallbackScope : IDisposable
        {
            readonly Action<Rect, SerializedProperty> m_Callback;

            public PropertyCallbackScope(Action<Rect, SerializedProperty> callback)
            {
                if (!Compat.EditorGoCallbacksMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUIUtility.PropertyCallbackScope.ctor");
                    return;
                }
                m_Callback = callback;
                if (m_Callback != null)
                    beginProperty += m_Callback;
            }

            public void Dispose()
            {
                if (!Compat.EditorGoCallbacksMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUIUtility.PropertyCallbackScope.Dispose");
                    return;
                }
                if (m_Callback != null)
                    beginProperty -= m_Callback;
            }
        }

        public partial class IconSizeScope : GUI.Scope
        {
            readonly Vector2 m_OriginalIconSize;
            readonly bool m_Active;

            public IconSizeScope(Vector2 iconSizeWithinScope)
            {
                if (!Compat.EditorGoCallbacksMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUIUtility.IconSizeScope.ctor");
                    return;
                }
                m_OriginalIconSize = GetIconSize();
                SetIconSize(iconSizeWithinScope);
                m_Active = true;
            }

            protected override void CloseScope()
            {
                if (!Compat.EditorGoCallbacksMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorGUIUtility.IconSizeScope.CloseScope");
                    return;
                }
                if (m_Active)
                    SetIconSize(m_OriginalIconSize);
            }
        }
    }
}
