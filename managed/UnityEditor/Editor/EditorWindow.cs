using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityEditor
{
    internal enum ShowMode
    {
        NormalWindow = 0,
        PopupMenu = 1,
        Utility = 2,
        NoShadow = 3,
        MainWindow = 4,
        AuxWindow = 5,
        Tooltip = 6,
        ModalUtility = 7,
    }

    /// <summary>
    /// Editor windows without an Editor: windows opened by editor code (setup wizards, EULA prompts)
    /// exist as objects with their lifecycle (OnEnable, OnFocus, OnDestroy on Close) and state, but
    /// Unbound has no editor UI, so they are never drawn. Opening one is reported once per type.
    /// </summary>
    [global::UnityEngine.@ExcludeFromObjectFactoryAttribute] public partial class EditorWindow : ScriptableObject
    {
        static readonly List<EditorWindow> s_Open = new List<EditorWindow>();
        internal static IReadOnlyList<EditorWindow> OpenWindows => s_Open;
        static readonly HashSet<Type> s_Reported = new HashSet<Type>();
        static EditorWindow s_Focused;

        internal static void ClearDomainState(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            s_Reported.Clear();
            if (oldContext == null) return;
            s_Open.RemoveAll(w => w != null && GameDomain.BelongsTo(w.GetType(), oldContext));
            if (s_Focused != null && GameDomain.BelongsTo(s_Focused.GetType(), oldContext)) s_Focused = null;
        }

        Rect m_Position = new Rect(100, 100, 400, 300);
        Vector2 m_MinSize = new Vector2(100, 100);
        Vector2 m_MaxSize = new Vector2(4000, 4000);
        internal GUIContent m_TitleContent = new GUIContent();
        bool m_Shown;
        bool m_CreateGuiInvoked;
        bool m_EditorDefaultStyleAttached;
        bool m_ShownAsFocusedInspector;
        bool m_EnableViewDataPersistence = true;
        VisualElement m_UIRootElement;
        Panel m_Panel;
        [SerializeField] [HideInInspector] internal DataModeController m_SerializedDataModeController;
        [HideInInspector] int m_AntiAliasing = 1;
        [HideInInspector] bool m_ResetPanelRenderingOnAssetChange = true;
        [HideInInspector] [SerializeField] UnityEditor.Overlays.OverlayCanvas m_OverlayCanvas;
        [NonSerialized] internal HostView m_Parent;

        public UnityEditor.Overlays.OverlayCanvas overlayCanvas
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorWindow.overlayCanvas");
                    return default;
                }
                return m_OverlayCanvas;
            }
        }

        public IDataModeController dataModeController
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorWindow.dataModeController");
                    return default;
                }
                return GetDataModeController_Internal();
            }
        }

        [Unbound.ImplementedIn("6000.0")]
        internal DataModeController GetDataModeController_Internal()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorWindow.GetDataModeController_Internal");
                return default;
            }
            return m_SerializedDataModeController ??= new DataModeController();
        }

        internal int antiAliasing
        {
            get => m_AntiAliasing;
            set => m_AntiAliasing = value;
        }

        internal bool resetPanelRenderingOnAssetChange
        {
            get => m_ResetPanelRenderingOnAssetChange;
            set => m_ResetPanelRenderingOnAssetChange = value;
        }

        // Creation-time values recorded by defaultstate on 6000.0.71f1.
        const float DefaultWindowWidth = 320f, DefaultWindowHeight = 550f, DefaultMinimumSize = 50f;
        const int DefaultDepthBufferBits = 24;
        // Batch content origin on both measured hosts (propertyeditoropen open.firstWindowPosition).
        static readonly Vector2 s_FocusedInspectorOrigin = new Vector2(0f, 26f);

        public EditorWindow()
        {
            if (!Compat.DefaultConstructorStateMeasured) return;
            m_Position = new Rect(0f, 0f, DefaultWindowWidth, DefaultWindowHeight);
            m_MinSize = new Vector2(DefaultMinimumSize, DefaultMinimumSize);
            depthBufferBits = DefaultDepthBufferBits;
            var typeName = GetType().ToString();
            m_TitleContent.text = typeName;
            saveChangesMessage = typeName + " has unsaved changes.";
            m_OverlayCanvas = new UnityEditor.Overlays.OverlayCanvas();
        }

        internal override void PrepareCreationCallbacks()
        {
            base.PrepareCreationCallbacks();
            if (Compat.DefaultConstructorStateMeasured) hideFlags = HideFlags.DontSave;
        }

        public static event Action windowFocusChanged;

        public static EditorWindow focusedWindow => s_Focused;

        [Unbound.EditorFaithful("no window is under a mouse: windows are never shown (as in the batch-mode Editor)")]
        public static EditorWindow mouseOverWindow => null;

        public Rect position
        {
            get => m_Position;
            set
            {
                if (m_ShownAsFocusedInspector && Compat.FocusedPropertyEditorMacHostMeasured)
                    value.position = m_Position.position;
                m_Position = value;
            }
        }

        public Vector2 minSize
        {
            get => m_MinSize;
            set => m_MinSize = value;
        }

        public Vector2 maxSize
        {
            get => m_MaxSize;
            set => m_MaxSize = value;
        }

        public GUIContent titleContent
        {
            get => m_TitleContent;
            set => m_TitleContent = value ?? new GUIContent();
        }

        [Obsolete("Use titleContent instead (it supports setting a title icon as well).")]
        public string title
        {
            get => m_TitleContent.text;
            set => m_TitleContent = new GUIContent(value);
        }

        [Unbound.ImplementedIn("6000.0")]
        internal GUIContent GetLocalizedTitleContent()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorWindow.GetLocalizedTitleContent");
                return default;
            }
            return GetLocalizedTitleContentFromType(GetType());
        }

        [Unbound.ImplementedIn("6000.0")]
        internal static GUIContent GetLocalizedTitleContentFromType(Type t)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorWindow.GetLocalizedTitleContentFromType");
                return default;
            }
            var attr = GetEditorWindowTitleAttribute(t);
            if (attr != null)
            {
                string iconName = "";
                if (!string.IsNullOrEmpty(attr.icon))
                    iconName = attr.icon;
                else if (attr.useTypeNameAsIconName)
                    iconName = t.ToString();

                var titleText = L10n.Tr(attr.title);
                if (!string.IsNullOrEmpty(iconName))
                {
                    var icon = EditorGUIUtility.LoadIcon(iconName);
                    if (icon != null)
                        return new GUIContent(titleText, icon);
                }

                return new GUIContent(titleText);
            }

            return new GUIContent(t.Name);
        }

        static EditorWindowTitleAttribute GetEditorWindowTitleAttribute(Type t)
        {
            foreach (object attr in t.GetCustomAttributes(true))
            {
                if (attr is Attribute realAttr && (Type)realAttr.TypeId == typeof(EditorWindowTitleAttribute))
                    return (EditorWindowTitleAttribute)attr;
            }
            return null;
        }

        public bool wantsMouseMove { get; set; }
        public bool wantsMouseEnterLeaveWindow { get; set; }
        public bool wantsLessLayoutEvents { get; set; }
        public bool autoRepaintOnSceneChange { get; set; }
        public bool maximized { get; set; }
        public bool hasFocus => s_Focused == this;
        [Unbound.EditorFaithful("windows are never shown, so none is docked")]
        public bool docked => false;
        public int depthBufferBits { get; set; }
        int m_AntiAlias;
        [global::System.@ObsoleteAttribute("AA is not supported on EditorWindows", false)] public int antiAlias
        {
            get => Compat.RemovedEditorSettingsMeasured ? 1 : m_AntiAlias;
            set { if (!Compat.RemovedEditorSettingsMeasured) m_AntiAlias = value; }
        }
        /// <summary>The window's root element, made at the first read (Unity's C#: a unique
        /// <c>rootVisualContainer</c> name, picking ignored, overflow hidden, the root pseudo-state).
        /// It joins an Editor panel when the window is shown and leaves it when the window closes,
        /// keeping its children (measured: tests/projects/editorwindowgui window.*). The default
        /// editor style sheets Unity adds are not added yet.</summary>
        public VisualElement rootVisualElement => m_UIRootElement ??= CreateRoot();

        internal VisualElement baseRootVisualElement
        {
            [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
            get
            {
                if (!Compat.SceneViewHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorWindow.baseRootVisualElement");
                    return default;
                }
                return m_UIRootElement ??= CreateRoot();
            }
        }

        static VisualElement CreateRoot()
        {
            const string rootName = VisualElement.k_RootVisualContainerName;
            var root = new VisualElement
            {
                name = VisualElementUtils.GetUniqueName(rootName),
                pickingMode = PickingMode.Ignore,
                viewDataKey = rootName,
            };
            root.pseudoStates |= PseudoStates.Root;
            root.style.overflow = Overflow.Hidden;
            root.styleSheetList = new List<StyleSheet>();
            return root;
        }

        public bool hasUnsavedChanges { get; protected set; }
        public string saveChangesMessage { get; protected set; }

        /// <summary>The open window of a type, or a new one.</summary>
        public static EditorWindow GetWindow(Type windowType, bool utility, string title, bool focus) =>
            GetOrCreate(windowType, title, focus, null);

        public static EditorWindow GetWindow(Type windowType, bool utility, string title) => GetWindow(windowType, utility, title, true);
        public static EditorWindow GetWindow(Type windowType, bool utility) => GetWindow(windowType, utility, null, true);
        public static EditorWindow GetWindow(Type windowType) => GetWindow(windowType, false, null, true);

        public static EditorWindow GetWindowWithRect(Type windowType, Rect rect, bool utility, string title) =>
            GetOrCreate(windowType, title, true, rect);

        public static EditorWindow GetWindowWithRect(Type windowType, Rect rect, bool utility) => GetWindowWithRect(windowType, rect, utility, null);
        public static EditorWindow GetWindowWithRect(Type windowType, Rect rect) => GetWindowWithRect(windowType, rect, false, null);

        public static T GetWindow<T>() where T : EditorWindow => GetWindow<T>(false, null, true);
        public static T GetWindow<T>(bool utility) where T : EditorWindow => GetWindow<T>(utility, null, true);
        public static T GetWindow<T>(bool utility, string title) where T : EditorWindow => GetWindow<T>(utility, title, true);
        public static T GetWindow<T>(string title) where T : EditorWindow => GetWindow<T>(false, title, true);
        public static T GetWindow<T>(string title, bool focus) where T : EditorWindow => GetWindow<T>(false, title, focus);
        public static T GetWindow<T>(bool utility, string title, bool focus) where T : EditorWindow => (T)GetOrCreate(typeof(T), title, focus, null);
        public static T GetWindow<T>(params Type[] desiredDockNextTo) where T : EditorWindow => GetWindow<T>(null, true, desiredDockNextTo);
        public static T GetWindow<T>(string title, params Type[] desiredDockNextTo) where T : EditorWindow => GetWindow<T>(title, true, desiredDockNextTo);
        public static T GetWindow<T>(string title, bool focus, params Type[] desiredDockNextTo) where T : EditorWindow => (T)GetOrCreate(typeof(T), title, focus, null);

        public static T CreateWindow<T>(params Type[] desiredDockNextTo) where T : EditorWindow => CreateWindow<T>(null, desiredDockNextTo);

        public static T CreateWindow<T>(string title, params Type[] desiredDockNextTo) where T : EditorWindow
        {
            var window = (T)Create(typeof(T), title);
            // Unity's C# shows the new window, which focuses it.
            window.Show();
            if (!Compat.EditorWindowGuiMeasured) window.Focus();
            return window;
        }

        public static T GetWindowWithRect<T>(Rect rect) where T : EditorWindow => GetWindowWithRect<T>(rect, false, null, true);
        public static T GetWindowWithRect<T>(Rect rect, bool utility) where T : EditorWindow => GetWindowWithRect<T>(rect, utility, null, true);
        public static T GetWindowWithRect<T>(Rect rect, bool utility, string title) where T : EditorWindow => GetWindowWithRect<T>(rect, utility, title, true);
        public static T GetWindowWithRect<T>(Rect rect, bool utility, string title, bool focus) where T : EditorWindow => (T)GetOrCreate(typeof(T), title, focus, rect);

        public static bool HasOpenInstances<T>() where T : EditorWindow
        {
            if (Compat.SceneViewHelpersMeasured)
            {
                var found = Resources.FindObjectsOfTypeAll(typeof(T));
                if (found != null && found.Length > 0) return true;
            }
            s_Open.RemoveAll(w => w == null);
            foreach (var w in s_Open)
                if (w is T) return true;
            return false;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal static T GetWindowDontShow<T>() where T : EditorWindow
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorWindow.GetWindowDontShow");
                return default;
            }
            var found = Resources.FindObjectsOfTypeAll(typeof(T));
            if (found != null)
            {
                for (int i = 0; i < found.Length; i++)
                {
                    if (found[i] is T existing && existing != null)
                        return existing;
                }
            }
            return CreateInstance<T>();
        }

        public static void FocusWindowIfItsOpen(Type t)
        {
            if (Compat.SceneViewHelpersMeasured)
            {
                var found = Resources.FindObjectsOfTypeAll(t);
                var win = found.Length > 0 ? found[0] as EditorWindow : null;
                if (win != null)
                    win.Focus();
                return;
            }
            s_Open.RemoveAll(w => w == null);
            foreach (var w in s_Open)
                if (t.IsInstanceOfType(w))
                {
                    w.Focus();
                    return;
                }
        }

        public static void FocusWindowIfItsOpen<T>() where T : EditorWindow => FocusWindowIfItsOpen(typeof(T));

        static EditorWindow GetOrCreate(Type type, string title, bool focus, Rect? rect)
        {
            if (type == null || !typeof(EditorWindow).IsAssignableFrom(type))
                throw new ArgumentException($"{type} is not an EditorWindow type");
            s_Open.RemoveAll(w => w == null);
            EditorWindow window = null;
            if (Compat.SceneViewHelpersMeasured)
            {
                var found = Resources.FindObjectsOfTypeAll(type);
                if (found != null)
                {
                    for (int i = 0; i < found.Length; i++)
                    {
                        if (found[i] is EditorWindow w && w != null)
                        {
                            window = w;
                            break;
                        }
                    }
                }
            }
            if (window == null)
            {
                foreach (var w in s_Open)
                    if (w.GetType() == type)
                    {
                        window = w;
                        break;
                    }
            }
            bool created = window == null;
            // Unity's C# for GetWindowWithRect: an open window keeps its rect, size limits and
            // title, and is only focused (measured: tests/projects/editorwindowgui window/withRect*).
            bool keepOpen = rect.HasValue && !created && Compat.EditorWindowGuiMeasured;
            if (created) window = Create(type, title);
            else if (title != null && !keepOpen) window.titleContent = new GUIContent(title);
            if (rect.HasValue && !keepOpen)
            {
                window.position = rect.Value;
                window.minSize = window.maxSize = rect.Value.size;
            }
            if (!Compat.EditorWindowGuiMeasured)
            {
                window.Show();
                if (focus) window.Focus();
                return window;
            }
            // Unity's C#: a new window is shown (which focuses it); an open one, when focus is
            // asked, is shown (by GetWindow) and focused.
            if (created) window.Show();
            else if (focus)
            {
                if (!rect.HasValue) window.Show();
                window.Focus();
            }
            return window;
        }

        static EditorWindow Create(Type type, string title)
        {
            var window = (EditorWindow)CreateInstance(type);
            if (title != null || !Compat.DefaultConstructorStateMeasured)
            {
                window.titleContent = new GUIContent(title ?? type.Name);
            }
            else
            {
                var localized = GetLocalizedTitleContentFromType(type);
                bool defaultText = window.titleContent.text == type.ToString();
                bool fillImage = window.titleContent.image == null && localized.image != null;
                if (defaultText || fillImage)
                {
                    window.titleContent = new GUIContent(
                        defaultText ? localized.text : window.titleContent.text,
                        fillImage ? localized.image : window.titleContent.image,
                        window.titleContent.tooltip);
                }
            }
            return window;
        }

        /// <summary>Shows the window the first time: its root joins an Editor panel, CreateGUI runs,
        /// and the normal show path takes focus (measured: tests/projects/editorwindowgui window.afterShow,
        /// OnEnable then CreateGUI then OnFocus).</summary>
        void Open(bool focus = true)
        {
            if (!s_Open.Contains(this)) s_Open.Add(this);
            if (m_Shown) return;
            m_Shown = true;
            var type = GetType();
            if (s_Reported.Add(type))
                Native.Log((int)LogType.Log, $"[Unbound] editor window {type.FullName} (\"{m_TitleContent.text}\") opened; Unbound has no editor UI, so it is not shown");
            // Other families keep the earlier unmeasured answer: nothing happens at the show.
            if (!Compat.EditorWindowGuiMeasured) return;
            m_Panel = new Panel(this, ContextType.Editor, EventDispatcher.CreateDefault());
            if (Compat.UitkRuntimeControlsMeasured)
                m_Panel.contextualMenuManager = new UnityEditor.UIElements.EditorContextualMenuManager();
            m_Panel.visualTree.Add(rootVisualElement);
            m_CreateGuiInvoked = true;
            Message(this, "CreateGUI");
            if (focus) Focus();
        }

        static StyleSheet s_DefaultEditorDarkSheet;
        static StyleSheet s_DefaultEditorLightSheet;
        static bool s_DefaultEditorDarkLoaded;
        static bool s_DefaultEditorLightLoaded;
        static StyleSheet s_FallbackEditorDarkSheet;
        static StyleSheet s_FallbackEditorLightSheet;
        static readonly List<EditorWindow> s_TickScratch = new List<EditorWindow>();

        internal static StyleSheet LoadDefaultEditorStyleSheet(bool dark)
        {
            if (dark)
            {
                if (!s_DefaultEditorDarkLoaded && Native.IsReady)
                {
                    s_DefaultEditorDarkLoaded = true;
                    s_DefaultEditorDarkSheet =
                        (Unbound.UIElements.UiResources.EditorLoad("StyleSheets/Generated/DefaultCommonDark_inter.uss.asset")
                            ?? Unbound.UIElements.UiResources.EditorLoad("StyleSheets/Generated/DefaultCommonDark.uss.asset")) as StyleSheet;
                    if (s_DefaultEditorDarkSheet != null)
                        s_DefaultEditorDarkSheet.isDefaultStyleSheet = true;
                }
                return s_DefaultEditorDarkSheet ?? BuildFallbackEditorStyleSheet(dark: true);
            }
            if (!s_DefaultEditorLightLoaded && Native.IsReady)
            {
                s_DefaultEditorLightLoaded = true;
                s_DefaultEditorLightSheet =
                    (Unbound.UIElements.UiResources.EditorLoad("StyleSheets/Generated/DefaultCommonLight_inter.uss.asset")
                        ?? Unbound.UIElements.UiResources.EditorLoad("StyleSheets/Generated/DefaultCommonLight.uss.asset")) as StyleSheet;
                if (s_DefaultEditorLightSheet != null)
                    s_DefaultEditorLightSheet.isDefaultStyleSheet = true;
            }
            return s_DefaultEditorLightSheet ?? BuildFallbackEditorStyleSheet(dark: false);
        }

        static StyleSheet BuildFallbackEditorStyleSheet(bool dark)
        {
            ref var slot = ref (dark ? ref s_FallbackEditorDarkSheet : ref s_FallbackEditorLightSheet);
            if (slot != null) return slot;
            string bg = dark ? "#383838" : "#C8C8C8";
            string bgAlt = dark ? "#2E2E2E" : "#DCDCDC";
            string bgBtn = dark ? "#585858" : "#E4E4E4";
            string border = dark ? "#242424" : "#999999";
            string text = dark ? "#D2D2D2" : "#1E1E1E";
            string uss =
                $"VisualElement {{ color: {text}; font-size: 12px; }}\n" +
                $"Label {{ padding-left: 2px; padding-right: 2px; padding-top: 1px; padding-bottom: 1px; }}\n" +
                $"Button {{ height: 22px; min-height: 20px; padding-left: 8px; padding-right: 8px; margin: 2px; background-color: {bgBtn}; border-width: 1px; border-color: {border}; border-radius: 3px; -unity-text-align: middle-center; }}\n" +
                $".unity-base-field {{ flex-direction: row; min-height: 20px; margin-top: 1px; margin-bottom: 1px; margin-left: 3px; margin-right: 3px; align-items: center; }}\n" +
                $".unity-base-field__label {{ min-width: 110px; padding-right: 4px; -unity-text-align: middle-left; }}\n" +
                $".unity-base-field__input {{ flex-grow: 1; flex-shrink: 1; min-height: 18px; background-color: {bgAlt}; border-width: 1px; border-color: {border}; border-radius: 3px; }}\n" +
                $".unity-toolbar {{ flex-direction: row; height: 24px; min-height: 24px; background-color: {bgAlt}; border-bottom-width: 1px; border-bottom-color: {border}; align-items: center; padding-left: 4px; padding-right: 4px; }}\n" +
                $".unity-toolbar-button {{ height: 20px; padding-left: 8px; padding-right: 8px; background-color: transparent; border-right-width: 1px; border-right-color: {border}; -unity-text-align: middle-center; }}\n" +
                $".unity-toolbar-toggle {{ height: 20px; padding-left: 6px; padding-right: 6px; }}\n" +
                $".unity-toolbar-menu {{ height: 20px; padding-left: 6px; padding-right: 6px; }}\n" +
                $".unity-toolbar-search-field {{ height: 18px; min-width: 120px; flex-grow: 1; max-width: 240px; }}\n" +
                $".unity-foldout {{ flex-direction: column; margin-top: 2px; margin-bottom: 2px; }}\n" +
                $".unity-foldout__toggle {{ min-height: 20px; }}\n" +
                $".unity-foldout__content {{ margin-left: 14px; }}\n" +
                $".unity-scroll-view {{ flex-grow: 1; flex-shrink: 1; overflow: hidden; }}\n" +
                $".unity-scroll-view__content-and-vertical-scroll-container {{ flex-grow: 1; flex-shrink: 1; flex-direction: row; overflow: hidden; }}\n" +
                $".unity-scroll-view__content-viewport {{ flex-grow: 1; flex-shrink: 1; overflow: hidden; }}\n" +
                $".unity-scroll-view__content-container {{ flex-direction: column; flex-shrink: 0; }}\n" +
                $".unity-two-pane-split-view {{ flex-grow: 1; flex-shrink: 1; }}\n" +
                $".unity-two-pane-split-view__content-container {{ flex-grow: 1; flex-shrink: 1; }}\n" +
                $".unity-two-pane-split-view--horizontal {{ flex-direction: row; }}\n" +
                $".unity-two-pane-split-view--vertical {{ flex-direction: column; }}\n" +
                $".unity-two-pane-split-view__dragline-anchor {{ position: absolute; background-color: {border}; }}\n" +
                $".unity-two-pane-split-view__dragline-anchor--horizontal {{ top: 0px; bottom: 0px; width: 2px; }}\n" +
                $".unity-two-pane-split-view__dragline-anchor--vertical {{ left: 0px; right: 0px; height: 2px; }}\n" +
                $".unity-help-box {{ flex-direction: row; padding: 6px; margin: 3px; background-color: {bgAlt}; border-width: 1px; border-color: {border}; border-radius: 3px; }}\n" +
                $".unity-box {{ background-color: {bg}; border-width: 1px; border-color: {border}; padding: 4px; }}\n";
            StyleSheet sheet;
            using (ObjectRegistry.AsAssets())
            {
                sheet = ScriptableObject.CreateInstance<StyleSheet>();
                sheet.name = dark ? "UnboundDefaultEditorDark" : "UnboundDefaultEditorLight";
                sheet.IsPersistentAsset = true;
            }
            new Unbound.UIElements.UssImporter(sheet.name) { validate = false }.Import(sheet, uss);
            sheet.isDefaultStyleSheet = true;
            slot = sheet;
            return sheet;
        }

        internal static void EnsureDefaultEditorStyleSheet(Panel panel)
        {
            if (panel == null) return;
            var sheet = LoadDefaultEditorStyleSheet(EditorGUIUtility.isProSkin);
            if (sheet != null && !panel.visualTree.styleSheets.Contains(sheet))
                panel.visualTree.styleSheets.Add(sheet);
        }

        /// <summary>Ensures this window's Editor UI Toolkit panel is created, themed with Unity's
        /// default Editor USS stylesheet, sized to the native host viewport, initialized via
        /// <c>CreateGUI</c> once, and updated for layout, bindings, timers, and animations.</summary>
        internal Panel EnsureEditorPanelReady(float width, float height, float pixelsPerPoint = 1f, bool tickPanel = true)
        {
            if (m_Panel == null || m_Panel.disposed)
            {
                m_Panel = new Panel(this, ContextType.Editor, EventDispatcher.CreateDefault());
                m_Panel.contextualMenuManager = new UnityEditor.UIElements.EditorContextualMenuManager();
                m_EditorDefaultStyleAttached = false;
            }
            if (!m_EditorDefaultStyleAttached)
            {
                EnsureDefaultEditorStyleSheet(m_Panel);
                m_EditorDefaultStyleAttached = true;
            }
            var root = rootVisualElement;
            if (root.parent != m_Panel.visualTree)
                m_Panel.visualTree.Add(root);

            float ppp = float.IsFinite(pixelsPerPoint) ? Mathf.Clamp(pixelsPerPoint, 1f, 4f) : 1f;
            m_Panel.pixelsPerPoint = ppp;
            m_Panel.visualTree.style.width = width;
            m_Panel.visualTree.style.height = height;
            root.style.width = width;
            root.style.height = height;
            root.style.flexGrow = 1f;

            if (!m_CreateGuiInvoked)
            {
                m_CreateGuiInvoked = true;
                Message(this, "CreateGUI");
            }

            if (tickPanel) TickPanel(m_Panel);
            return m_Panel;
        }

        internal static void TickPanel(Panel panel)
        {
            if (panel == null || panel.disposed) return;
            panel.uaScheduler.UpdateScheduledEvents();
            panel.UaProcessPendingBindingRequests();
            panel.UaUpdateDataBindingForRepaint();
            panel.ApplyStyles();
            panel.ValidateLayout();
            panel.UpdateAnimations();
        }

        /// <summary>Ticks open EditorWindow Update() callbacks and UI Toolkit schedulers/bindings/animations.
        /// Zero overhead when no EditorWindow is open.</summary>
        internal static void TickOpenPanels()
        {
            int count = s_Open.Count;
            if (count == 0) return;
            s_TickScratch.Clear();
            for (int i = 0; i < count; i++)
                s_TickScratch.Add(s_Open[i]);
            try
            {
                for (int i = 0; i < s_TickScratch.Count; i++)
                {
                    var w = s_TickScratch[i];
                    if (w == null || w.m_Destroyed) continue;
                    Message(w, "Update");
                    if (w.m_Destroyed) continue;
                    var p = w.m_Panel;
                    if (p != null && !p.disposed)
                    {
                        try
                        {
                            p.uaScheduler.UpdateScheduledEvents();
                            p.UaProcessPendingBindingRequests();
                            p.UaUpdateDataBindingForRepaint();
                            p.UpdateAnimations();
                        }
                        catch (Exception e)
                        {
                            Debug.LogException(e, w);
                        }
                    }
                }
            }
            finally
            {
                s_TickScratch.Clear();
            }
        }

        // Opening attaches a panel and publishes the batch focus notifications for that host.
        internal void ShowFocusedInspector()
        {
            if (m_Shown) return;
            m_ShownAsFocusedInspector = true;
            m_Position.position = s_FocusedInspectorOrigin;
            bool hadFocus = s_Focused != null;
            Open(focus: false);
            if (hadFocus && Compat.FocusedPropertyEditorMacHostMeasured)
                Stubs.Ignored("UnityEditor.EditorUtility.OpenPropertyEditor with existing keyboard focus", "focus notifications with a prior focused window are unmeasured on macOS");
            windowFocusChanged?.Invoke();
            if (hadFocus && Compat.FocusedPropertyEditorLinuxHostMeasured)
                windowFocusChanged?.Invoke();
        }

        public void Show() => Open();
        public void Show(bool immediateDisplay) => Open();
        public void ShowUtility()
        {
            if (Compat.SceneViewHelpersMeasured) ShowWithMode(ShowMode.Utility);
            else Open();
        }
        public void ShowPopup()
        {
            if (Compat.SceneViewHelpersMeasured) ShowPopupWithMode(ShowMode.PopupMenu, true);
            else Open();
        }
        public void ShowTab() => Open();
        /// <summary>Unity's C#: shown, then focused.</summary>
        public void ShowAuxWindow()
        {
            Open();
            Focus();
        }
        public void ShowModalUtility() => Open();

        /// <summary>Unity blocks until a modal window closes; with nothing shown it returns at once.</summary>
        public void ShowModal() => Open();

        public void ShowAsDropDown(Rect buttonRect, Vector2 windowSize)
        {
            if (Compat.EditorHeaderDropdownsMeasured)
            {
                ShowAsDropDown(buttonRect, windowSize, null);
                return;
            }
            m_Position = new Rect(buttonRect.x, buttonRect.yMax, windowSize.x, windowSize.y);
            Open();
        }

        [Unbound.ImplementedIn(Compat.EditorHeaderDropdownsFamily)]
        internal void ShowAsDropDown(Rect buttonRect, Vector2 windowSize, PopupLocation[] locationPriorityOrder)
        {
            if (!Compat.EditorHeaderDropdownsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorWindow.ShowAsDropDown");
                return;
            }
            ShowAsDropDown(buttonRect, windowSize, locationPriorityOrder, ShowMode.PopupMenu);
        }

        [Unbound.ImplementedIn(Compat.EditorHeaderDropdownsFamily)]
        internal void ShowAsDropDown(Rect buttonRect, Vector2 windowSize, PopupLocation[] locationPriorityOrder, ShowMode mode)
        {
            if (!Compat.EditorHeaderDropdownsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorWindow.ShowAsDropDown");
                return;
            }
            ShowAsDropDown(buttonRect, windowSize, locationPriorityOrder, mode, true);
        }

        [Unbound.ImplementedIn(Compat.EditorHeaderDropdownsFamily)]
        internal void ShowAsDropDown(Rect buttonRect, Vector2 windowSize, PopupLocation[] locationPriorityOrder, ShowMode mode, bool giveFocus)
        {
            if (!Compat.EditorHeaderDropdownsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorWindow.ShowAsDropDown");
                return;
            }
            position = ShowAsDropDownFitToScreen(buttonRect, windowSize, locationPriorityOrder);
            if (mode == ShowMode.PopupMenu)
                ShowPopupWithMode(mode, giveFocus);
            else
                ShowWithMode(mode);
            position = ShowAsDropDownFitToScreen(buttonRect, windowSize, locationPriorityOrder);
            minSize = new Vector2(position.width, position.height);
            maxSize = new Vector2(position.width, position.height);
            if (giveFocus && focusedWindow != this)
                Focus();
            else
                Repaint();
        }

        [Unbound.ImplementedIn(Compat.EditorHeaderDropdownsFamily)]
        internal Rect ShowAsDropDownFitToScreen(Rect buttonRect, Vector2 windowSize, PopupLocation[] locationPriorityOrder)
        {
            if (!Compat.EditorHeaderDropdownsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorWindow.ShowAsDropDownFitToScreen");
                return default;
            }
            if (m_Shown && locationPriorityOrder != null)
            {
                for (int i = 0; i < locationPriorityOrder.Length; i++)
                {
                    if (locationPriorityOrder[i] != PopupLocation.Below)
                    {
                        Stubs.Ignored("UnityEditor.EditorWindow.ShowAsDropDownFitToScreen",
                            "screen-bounds placement for non-Below PopupLocation is unsupported without a desktop display; placing below buttonRect");
                        break;
                    }
                }
            }
            return new Rect(buttonRect.x, buttonRect.yMax, windowSize.x, windowSize.y);
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void ShowWithMode(ShowMode mode)
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorWindow.ShowWithMode");
                return;
            }
            if (mode != ShowMode.NormalWindow && mode != ShowMode.PopupMenu && mode != ShowMode.Utility && mode != ShowMode.AuxWindow)
                Stubs.Ignored("UnityEditor.EditorWindow.ShowWithMode (unmeasured ShowMode)", $"ShowMode.{mode} is unmeasured; opening with default focus");
            Open(focus: true);
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void ShowPopupWithMode(ShowMode mode, bool giveFocus)
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorWindow.ShowPopupWithMode");
                return;
            }
            if (mode != ShowMode.PopupMenu && mode != ShowMode.Tooltip)
                Stubs.Ignored("UnityEditor.EditorWindow.ShowPopupWithMode (unmeasured ShowMode)", $"ShowMode.{mode} is unmeasured; opening with giveFocus={giveFocus}");
            Open(focus: giveFocus);
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void ShowTooltip()
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorWindow.ShowTooltip");
                return;
            }
            ShowPopupWithMode(ShowMode.Tooltip, false);
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void DisableViewDataPersistence()
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorWindow.DisableViewDataPersistence");
                return;
            }
            m_EnableViewDataPersistence = false;
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal virtual void OnResized()
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorWindow.OnResized");
                return;
            }
        }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        protected virtual void OnBackingScaleFactorChanged()
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorWindow.OnBackingScaleFactorChanged");
                return;
            }
        }

        /// <summary>Focuses the window if it is shown; a focused window gets no OnFocus again (measured:
        /// tests/projects/editorwindowgui window.laterFrame, tests/projects/sceneviewhelpers editorWindow.focusIfOpen.*).</summary>
        public void Focus()
        {
            if (!m_Shown) return;
            if (m_ShownAsFocusedInspector && Compat.FocusedPropertyEditorMacHostMeasured)
                Stubs.Ignored("UnityEditor.EditorWindow.Focus on a focused inspector", "explicit inspector focus and its close effects are unsupported on macOS");
            if (s_Focused == this) return;
            var previous = s_Focused;
            s_Focused = this;
            if (previous != null) Message(previous, "OnLostFocus");
            Message(this, "OnFocus");
            windowFocusChanged?.Invoke();
        }

        static void Message(EditorWindow window, string name)
        {
            var method = ScriptMessages.Find(window.GetType(), name, Type.EmptyTypes);
            if (method == null) return;
            try { method.Invoke(window, null); }
            catch (System.Reflection.TargetInvocationException e) { Debug.LogException(e.InnerException ?? e, window); }
        }

        public void Close()
        {
            s_Open.Remove(this);
            m_UIRootElement?.RemoveFromHierarchy();
            m_Panel?.Dispose();
            m_Panel = null;
            m_EditorDefaultStyleAttached = false;
            bool wasFocused = s_Focused == this;
            bool wasFocusedInspector = m_ShownAsFocusedInspector;
            m_ShownAsFocusedInspector = false;
            bool notifyInspectorClose = wasFocusedInspector && Compat.FocusedPropertyEditorMacHostMeasured;
            if (notifyInspectorClose && !wasFocused && s_Focused != null)
                Stubs.Ignored("UnityEditor.EditorWindow.Close on a focused inspector with existing keyboard focus", "focus notifications with a prior focused window are unmeasured on macOS");
            if (wasFocused || (wasFocusedInspector && Compat.FocusedPropertyEditorLinuxHostMeasured))
                s_Focused = null;
            if (wasFocused || notifyInspectorClose)
                windowFocusChanged?.Invoke();
            DestroyImmediate(this, true);
        }

        [Unbound.EditorFaithful("windows are never drawn, as in the batch-mode Editor (reported when one opens)")]
        public void Repaint() { }

        [Unbound.ImplementedIn(Compat.SceneViewHelpersFamily)]
        internal void RepaintImmediately()
        {
            if (!Compat.SceneViewHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorWindow.RepaintImmediately");
                return;
            }
        }

        public bool SendEvent(Event e)
        {
            Stubs.Ignored("EditorWindow.SendEvent", "delivers no event (editor windows are never drawn)");
            return false;
        }

        [Unbound.EditorFaithful("windows are never drawn, as in the batch-mode Editor (reported when one opens)")]
        public void ShowNotification(GUIContent notification) { }

        [Unbound.EditorFaithful("windows are never drawn, as in the batch-mode Editor (reported when one opens)")]
        public void ShowNotification(GUIContent notification, double fadeoutWait) { }

        [Unbound.EditorFaithful("windows are never drawn, as in the batch-mode Editor (reported when one opens)")]
        public void RemoveNotification() { }

        [Unbound.EditorFaithful("windows are never drawn, as in the batch-mode Editor (reported when one opens)")]
        public void BeginWindows() { }

        [Unbound.EditorFaithful("windows are never drawn, as in the batch-mode Editor (reported when one opens)")]
        public void EndWindows() { }

        public virtual void SaveChanges() => hasUnsavedChanges = false;

        public virtual void DiscardChanges() => hasUnsavedChanges = false;

        [Unbound.EditorFaithful("Unity's base implementation")]
        public virtual IEnumerable<Type> GetExtraPaneTypes() => Array.Empty<Type>();
    }
}
