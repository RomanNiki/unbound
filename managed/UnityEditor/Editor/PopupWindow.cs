using System;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityEditor
{
    public abstract partial class PopupWindowContent
    {
        const float DefaultWindowExtent = 200f;

        protected PopupWindowContent() { }

        public EditorWindow editorWindow { get; internal set; }

        [Unbound.EditorFaithful("empty base hook, tested by tests/projects/popupcontent")]
        public virtual void OnGUI(Rect rect) { }

        [Unbound.EditorFaithful("base content has no retained tree, tested by tests/projects/popupcontent")]
        public virtual VisualElement CreateGUI() => null;

        public virtual Vector2 GetWindowSize() => Compat.EditorPopupWindowMeasured
            ? new Vector2(DefaultWindowExtent, DefaultWindowExtent)
            : Vector2.zero;

        [Unbound.EditorFaithful("empty base hook, tested by tests/projects/popupcontent")]
        public virtual void OnOpen() { }

        [Unbound.EditorFaithful("empty base hook, tested by tests/projects/popupcontent")]
        public virtual void OnClose() { }
    }

    internal enum PopupLocation
    {
        Below = 0,
        BelowAlignLeft = 0,
        Above = 1,
        AboveAlignLeft = 1,
        Left = 2,
        Right = 3,
        Overlay = 4,
        BelowAlignRight = 5,
        AboveAlignRight = 6,
    }

    public partial class PopupWindow : EditorWindow
    {
        const double SameActivatorReopenDelay = 0.2;
        static readonly Vector2 k_DefaultWindowSize = new Vector2(10f, 10f);
        static double s_LastClosedTime = double.NegativeInfinity;
        static Rect s_LastActivatorRect;
        PopupWindowContent m_Content;
        VisualElement m_UserContent;
        Vector2 m_LastWantedSize;
        Rect m_ActivatorRect;
        PopupLocation[] m_LocationPriorityOrder;

        internal PopupWindow() { }

        public static void Show(Rect activatorRect, PopupWindowContent windowContent)
        {
            if (!Compat.EditorPopupWindowMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PopupWindow.Show");
                return;
            }
            Show(activatorRect, windowContent, null);
        }

        [Unbound.ImplementedIn(Compat.EditorHeaderDropdownsFamily)]
        internal static void Show(Rect activatorRect, PopupWindowContent windowContent, PopupLocation[] locationPriorityOrder)
        {
            if (!Compat.EditorHeaderDropdownsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PopupWindow.Show");
                return;
            }
            Show(activatorRect, windowContent, locationPriorityOrder, ShowMode.PopupMenu);
        }

        [Unbound.ImplementedIn(Compat.EditorHeaderDropdownsFamily)]
        internal static void Show(Rect activatorRect, PopupWindowContent windowContent, PopupLocation[] locationPriorityOrder, ShowMode showMode)
        {
            if (!Compat.EditorHeaderDropdownsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PopupWindow.Show");
                return;
            }
            ShowCore(activatorRect, windowContent, locationPriorityOrder, showMode);
        }

        static void ShowCore(Rect activatorRect, PopupWindowContent windowContent, PopupLocation[] locationPriorityOrder, ShowMode showMode)
        {
            if (windowContent != null)
            {
                var contentType = windowContent.GetType();
                foreach (var popup in Resources.FindObjectsOfTypeAll<PopupWindow>())
                {
                    if (popup == null || popup.m_Content?.GetType() != contentType) continue;
                    popup.Close();
                    return;
                }
            }

            if (!ShouldShowWindow(activatorRect)) return;
            if (windowContent == null) throw new NullReferenceException("Object reference not set to an instance of an object");

            var window = CreateInstance<PopupWindow>();
            try
            {
                window.Init(activatorRect, windowContent, locationPriorityOrder, showMode, true);
            }
            catch
            {
                if (window != null) window.Close();
                throw;
            }

            if (Event.current != null) GUIUtility.ExitGUI();
        }

        internal static bool ShouldShowWindow(Rect activatorRect)
        {
            if (activatorRect == s_LastActivatorRect && EditorApplication.timeSinceStartup - s_LastClosedTime < SameActivatorReopenDelay)
                return false;
            s_LastActivatorRect = activatorRect;
            return true;
        }

        [Unbound.ImplementedIn(Compat.EditorHeaderDropdownsFamily)]
        internal void Init(Rect activatorRect, PopupWindowContent windowContent, PopupLocation[] locationPriorityOrder, ShowMode showMode, bool giveFocus)
        {
            if (!Compat.EditorHeaderDropdownsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PopupWindow.Init");
                return;
            }
            hideFlags = HideFlags.DontSave;
            wantsMouseMove = true;
            m_Content = windowContent;
            m_UserContent = null;
            m_Content.editorWindow = this;
            m_Content.OnOpen();
            if (this == null) return;

            m_ActivatorRect = GUIUtility.GUIToScreenRect(activatorRect);
            m_LastWantedSize = Vector2.zero;
            m_LocationPriorityOrder = locationPriorityOrder;

            ShowAsDropDown(m_ActivatorRect, k_DefaultWindowSize, locationPriorityOrder, showMode, giveFocus);
            if (this == null) return;

            m_UserContent = m_Content.CreateGUI();
            if (this == null) return;
            if (m_UserContent != null)
            {
                var popupRoot = new VisualElement();
                popupRoot.Add(m_UserContent);
                return;
            }

            FitWindowToContent();
        }

        [Unbound.ImplementedIn(Compat.EditorHeaderDropdownsFamily)]
        internal void OnGUI()
        {
            if (!Compat.EditorHeaderDropdownsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PopupWindow.OnGUI");
                return;
            }
            if (m_Content == null || m_UserContent != null)
                return;

            FitWindowToContent();
            Rect windowRect = new Rect(0, 0, position.width, position.height);
            m_Content.OnGUI(windowRect);
            GUI.Label(windowRect, GUIContent.none, "grey_border");
            FitWindowToContent();
        }

        void FitWindowToContent()
        {
            if (m_Content == null) return;
            Vector2 wantedSize = m_Content.GetWindowSize();
            if (this != null && m_LastWantedSize != wantedSize)
            {
                m_LastWantedSize = wantedSize;
                Rect screenRect = ShowAsDropDownFitToScreen(m_ActivatorRect, wantedSize, m_LocationPriorityOrder);
                position = screenRect;
                minSize = maxSize = new Vector2(screenRect.width, screenRect.height);
            }
        }

        protected virtual void OnEnable() => AssemblyReloadEvents.beforeAssemblyReload += Close;

        protected virtual void OnDisable()
        {
            AssemblyReloadEvents.beforeAssemblyReload -= Close;
            s_LastClosedTime = EditorApplication.timeSinceStartup;
            CloseContent();
        }

        private protected void CloseContent()
        {
            var content = m_Content;
            m_Content = null;
            m_UserContent = null;
            content?.OnClose();
        }
    }
}
