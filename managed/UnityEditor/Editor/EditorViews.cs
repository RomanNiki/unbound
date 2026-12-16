using System;
using System.Collections.Generic;
using Unbound.Runtime;
using Unbound.UIElements;
using UnityEngine;
using UnityEngine.UIElements;

namespace UnityEditor
{
    /// <summary>
    /// The Editor's view tree, as far as editor code reads it: each view's position in its parent,
    /// child hierarchy, size constraints, and where it is on the screen (Unity 6000.0).
    /// Unbound's Editor has one main window, the game window, with the
    /// toolbar along its top (<see cref="Toolbar.get"/>, which inspector plugins use to find the
    /// main window).
    /// </summary>
    internal partial class View : ScriptableObject
    {
        [SerializeField] View[] m_Children = Array.Empty<View>();
        [NonSerialized] View m_Parent;
        [SerializeField] Rect m_Position = new Rect(0f, 0f, 100f, 100f);
        [SerializeField] internal Vector2 m_MinSize;
        [SerializeField] internal Vector2 m_MaxSize;

        internal override void PrepareCreationCallbacks()
        {
            base.PrepareCreationCallbacks();
            if (Compat.DefaultConstructorStateMeasured)
                hideFlags = HideFlags.DontSave;
        }

        public virtual Vector2 minSize
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.View.minSize");
                    return default;
                }
                return m_MinSize;
            }
        }

        public virtual Vector2 maxSize
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.View.maxSize");
                    return default;
                }
                return m_MaxSize;
            }
        }

        [Unbound.ImplementedIn("6000.0")]
        internal void SetMinMaxSizes(Vector2 min, Vector2 max)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.View.SetMinMaxSizes");
                return;
            }
            if (m_MinSize == min && m_MaxSize == max)
                return;
            m_MinSize = min;
            m_MaxSize = max;
            if (m_Parent)
                m_Parent.ChildrenMinMaxChanged();
        }

        [Unbound.EditorFaithful("Unity's base View.ChildrenMinMaxChanged is a virtual no-op overridden by container views")]
        protected virtual void ChildrenMinMaxChanged() { }

        public View parent => m_Parent;

        public View[] children
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.View.children");
                    return Array.Empty<View>();
                }
                return m_Children;
            }
        }

        /// <summary>All descendants in bottom-first order, ending with this view.</summary>
        public View[] allChildren
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.View.allChildren");
                    return Array.Empty<View>();
                }
                if (m_Children.Length == 0)
                    return new[] { this };
                var list = new List<View>();
                CollectAllChildren(list);
                return list.ToArray();
            }
        }

        void CollectAllChildren(List<View> list)
        {
            foreach (var child in m_Children)
                child.CollectAllChildren(list);
            list.Add(this);
        }

        [Unbound.ImplementedIn("6000.0")]
        public int IndexOfChild(View child)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.View.IndexOfChild");
                return default;
            }
            for (int i = 0; i < m_Children.Length; i++)
            {
                if (m_Children[i] == child)
                    return i;
            }
            return -1;
        }

        [Unbound.ImplementedIn("6000.0")]
        public void AddChild(View child) => AddChild(child, m_Children.Length);

        [Unbound.ImplementedIn("6000.0")]
        public virtual void AddChild(View child, int idx)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.View.AddChild");
                return;
            }
            AttachChildInternal(child, idx);
            ChildrenMinMaxChanged();
        }

        internal void AttachChildInternal(View child, int idx)
        {
            Array.Resize(ref m_Children, m_Children.Length + 1);
            if (idx != m_Children.Length - 1)
                Array.Copy(m_Children, idx, m_Children, idx + 1, m_Children.Length - idx - 1);
            m_Children[idx] = child;
            if (child.m_Parent)
                child.m_Parent.RemoveChild(child);
            child.m_Parent = this;
        }

        [Unbound.ImplementedIn("6000.0")]
        public virtual void RemoveChild(View child)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.View.RemoveChild");
                return;
            }
            int idx = Array.IndexOf(m_Children, child);
            if (idx == -1)
                Debug.LogError("Unable to remove child - it's not IN the view");
            else
                RemoveChild(idx);
        }

        [Unbound.ImplementedIn("6000.0")]
        public virtual void RemoveChild(int idx)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.View.RemoveChild");
                return;
            }
            var child = m_Children[idx];
            child.m_Parent = null;
            Array.Copy(m_Children, idx + 1, m_Children, idx, m_Children.Length - idx - 1);
            Array.Resize(ref m_Children, m_Children.Length - 1);
            ChildrenMinMaxChanged();
        }

        [Unbound.ImplementedIn("6000.0")]
        protected virtual void OnDestroy()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.View.OnDestroy");
                return;
            }
            foreach (var child in m_Children)
                DestroyImmediate(child, true);
        }

        public Rect position
        {
            get => m_Position;
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    m_Position = value;
                    return;
                }
                SetPosition(value);
            }
        }

        internal void SetPositionInternal(Rect newPos) => m_Position = newPos;

        [Unbound.ImplementedIn("6000.0")]
        protected virtual void SetPosition(Rect newPos)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.View.SetPosition");
                return;
            }
            if (!IsValidViewRect(newPos))
                throw new ArgumentException($"Invalid position: {newPos}");
            m_Position = newPos;
        }

        /// <summary>The position within the top view.</summary>
        public Rect windowPosition
        {
            get
            {
                if (m_Parent == null) return m_Position;
                var p = m_Parent.windowPosition;
                return new Rect(p.x + m_Position.x, p.y + m_Position.y, m_Position.width, m_Position.height);
            }
        }

        /// <summary>The position on the screen: the top view is the game window at the origin.</summary>
        public Rect screenPosition => windowPosition;

        [Unbound.ImplementedIn("6000.0")]
        [Unbound.EditorFaithful("Unity 6000.0 View.OnFocus returns true")]
        protected virtual bool OnFocus()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.View.OnFocus");
                return default;
            }
            return true;
        }

        [Unbound.ImplementedIn("6000.0")]
        internal static bool IsValidViewPosition(Vector2 p)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.View.IsValidViewPosition");
                return default;
            }
            return IsValidViewVector(p);
        }

        [Unbound.ImplementedIn("6000.0")]
        internal static bool IsValidViewSize(Vector2 s)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.View.IsValidViewSize");
                return default;
            }
            return IsValidViewVector(s);
        }

        [Unbound.ImplementedIn("6000.0")]
        internal static bool IsValidViewRect(Rect r)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.View.IsValidViewRect");
                return default;
            }
            return IsValidViewVector(r.position) && IsValidViewVector(r.size);
        }

        static bool IsValidViewVector(Vector2 v) =>
            !float.IsNaN(v.x) && !float.IsNaN(v.y) && !float.IsInfinity(v.x) && !float.IsInfinity(v.y);
    }

    internal partial class GUIView : View, IWindowModel
    {
        protected EventInterests m_EventInterests;
        int m_DepthBufferBits;
        int m_AntiAliasing;
        bool m_ResetPanelRenderingOnAssetChange;
        bool m_AutoRepaintOnSceneChange;
        protected IWindowBackend m_WindowBackend;
        bool m_DeferWindowBackend;

        internal static event Action<GUIView> positionChanged;

        public GUIView()
        {
            if (Compat.DefaultConstructorStateMeasured)
            {
                m_AntiAliasing = 1;
                m_ResetPanelRenderingOnAssetChange = true;
            }
        }

        internal void SetEventInterestsInternal(EventInterests value) => m_EventInterests = value;

        internal void DeferWindowBackend() => m_DeferWindowBackend = true;

        protected virtual void OnDeferredWindowBackendCreated() { }

        Vector2 IWindowModel.size => position.size;
        Action IWindowModel.onGUIHandler => OldOnGUI;

        protected VisualElement visualTree
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.visualTree");
                    return default;
                }
                return windowBackend?.visualTree as VisualElement;
            }
        }

        internal IWindowBackend ExistingWindowBackend => m_WindowBackend;

        internal IWindowBackend windowBackend
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.windowBackend");
                    return default;
                }
                if (m_WindowBackend == null && m_DeferWindowBackend)
                {
                    m_DeferWindowBackend = false;
                    windowBackend = EditorWindowBackendManager.GetBackend(this);
                    OnDeferredWindowBackendCreated();
                }
                return m_WindowBackend;
            }
            [Unbound.ImplementedIn("6000.0")]
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.windowBackend");
                    return;
                }
                m_DeferWindowBackend = false;
                if (m_WindowBackend != null)
                    m_WindowBackend.OnDestroy(this);
                m_WindowBackend = value;
                m_WindowBackend?.OnCreate(this);
                m_WindowBackend?.SizeChanged();
            }
        }

        IWindowBackend IWindowModel.windowBackend
        {
            get => windowBackend;
            set => windowBackend = value;
        }

        public EventInterests eventInterests
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.eventInterests");
                    return default;
                }
                return m_EventInterests;
            }
            [Unbound.ImplementedIn("6000.0")]
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.eventInterests");
                    return;
                }
                m_EventInterests = value;
                m_WindowBackend?.EventInterestsChanged();
            }
        }

        public bool wantsMouseMove
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.wantsMouseMove");
                    return default;
                }
                return m_EventInterests.wantsMouseMove;
            }
            [Unbound.ImplementedIn("6000.0")]
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.wantsMouseMove");
                    return;
                }
                m_EventInterests.wantsMouseMove = value;
                m_WindowBackend?.EventInterestsChanged();
                Stubs.Ignored("UnityEditor.GUIView.wantsMouseMove.native", "GUIView has no native view; Internal_SetWantsMouseMove is not called");
            }
        }

        public bool wantsMouseEnterLeaveWindow
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.wantsMouseEnterLeaveWindow");
                    return default;
                }
                return m_EventInterests.wantsMouseEnterLeaveWindow;
            }
            [Unbound.ImplementedIn("6000.0")]
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.wantsMouseEnterLeaveWindow");
                    return;
                }
                m_EventInterests.wantsMouseEnterLeaveWindow = value;
                m_WindowBackend?.EventInterestsChanged();
                Stubs.Ignored("UnityEditor.GUIView.wantsMouseEnterLeaveWindow.native", "GUIView has no native view; Internal_SetWantsMouseEnterLeaveWindow is not called");
            }
        }

        public bool autoRepaintOnSceneChange
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.autoRepaintOnSceneChange");
                    return default;
                }
                return m_AutoRepaintOnSceneChange;
            }
            [Unbound.ImplementedIn("6000.0")]
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.autoRepaintOnSceneChange");
                    return;
                }
                m_AutoRepaintOnSceneChange = value;
                Stubs.Ignored("UnityEditor.GUIView.autoRepaintOnSceneChange.native", "GUIView has no native view; Internal_SetAutoRepaint is not called");
            }
        }

        public int depthBufferBits
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.depthBufferBits");
                    return default;
                }
                return m_DepthBufferBits;
            }
            [Unbound.ImplementedIn("6000.0")]
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.depthBufferBits");
                    return;
                }
                m_DepthBufferBits = value;
            }
        }

        public int antiAliasing
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.antiAliasing");
                    return default;
                }
                return m_AntiAliasing;
            }
            [Unbound.ImplementedIn("6000.0")]
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.antiAliasing");
                    return;
                }
                m_AntiAliasing = value;
            }
        }

        [Obsolete("AA is not supported on GUIViews", false)]
        public int antiAlias
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.antiAlias");
                    return default;
                }
                return 1;
            }
            [Unbound.ImplementedIn("6000.0")]
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.antiAlias");
                    return;
                }
                throw new NotSupportedException("AA is not supported on GUIViews");
            }
        }

        public bool resetPanelRenderingOnAssetChange
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.resetPanelRenderingOnAssetChange");
                    return default;
                }
                return m_ResetPanelRenderingOnAssetChange;
            }
            [Unbound.ImplementedIn("6000.0")]
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.GUIView.resetPanelRenderingOnAssetChange");
                    return;
                }
                if (m_ResetPanelRenderingOnAssetChange != value)
                {
                    m_ResetPanelRenderingOnAssetChange = value;
                    m_WindowBackend?.ResetPanelRenderingOnAssetChangeChanged();
                }
            }
        }

        [Unbound.ImplementedIn("6000.0")]
        protected virtual void OnEnable()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.GUIView.OnEnable");
                return;
            }
            windowBackend = EditorWindowBackendManager.GetBackend(this);
        }

        [Unbound.ImplementedIn("6000.0")]
        protected virtual void OnDisable()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.GUIView.OnDisable");
                return;
            }
            windowBackend = null;
        }

        [Unbound.ImplementedIn("6000.0")]
        internal void ValidateWindowBackendForCurrentView()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.GUIView.ValidateWindowBackendForCurrentView");
                return;
            }
            if (!EditorWindowBackendManager.IsBackendCompatible(windowBackend, this))
                windowBackend = EditorWindowBackendManager.GetBackend(this);
        }

        [Unbound.ImplementedIn("6000.0")]
        [Unbound.EditorFaithful("Unity 6000.0 GUIView.OldOnGUI is a virtual no-op overridden by subclasses")]
        protected virtual void OldOnGUI() { }

        [Unbound.ImplementedIn("6000.0")]
        [Unbound.EditorFaithful("Unity 6000.0 GUIView.OnGUI is a virtual no-op overridden by subclasses")]
        protected virtual void OnGUI() { }

        [Unbound.ImplementedIn("6000.0")]
        protected virtual void OnBackingScaleFactorChanged()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.GUIView.OnBackingScaleFactorChanged");
                return;
            }
            m_WindowBackend?.OnBackingScaleFactorChanged();
        }

        [Unbound.ImplementedIn("6000.0")]
        protected override void SetPosition(Rect newPos)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.GUIView.SetPosition");
                return;
            }
            var oldWin = windowPosition;
            base.SetPosition(newPos);
            if (windowPosition != oldWin)
            {
                m_WindowBackend?.SizeChanged();
                positionChanged?.Invoke(this);
                Stubs.Ignored("UnityEditor.GUIView.SetPosition.native", "GUIView.SetPosition does not call native Internal_SetPosition or Repaint");
            }
        }

        [Unbound.ImplementedIn("6000.0")]
        protected override void OnDestroy()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.GUIView.OnDestroy");
                return;
            }
            Stubs.Ignored("UnityEditor.GUIView.OnDestroy.close", "GUIView.OnDestroy does not close a native GUIView host");
            base.OnDestroy();
        }
    }

    internal static partial class EditorWindowBackendManager
    {
        static readonly List<IEditorWindowBackendSystem> s_RegisteredSystems = new List<IEditorWindowBackendSystem>();
        static GetDefaultWindowBackendFunction s_DefaultWindowBackend = CreateDefaultWindowBackend;

        static IWindowBackend CreateDefaultWindowBackend(IWindowModel model)
        {
            if (model is IEditorWindowModel)
                return new UnityEditor.UIElements.DefaultEditorWindowBackend();
            return new UnityEditor.UIElements.DefaultWindowBackend();
        }

        internal static GetDefaultWindowBackendFunction defaultWindowBackend
        {
            get => s_DefaultWindowBackend;
            set => s_DefaultWindowBackend = value;
        }

        internal static void RegisterWindowSystem(IEditorWindowBackendSystem system) => s_RegisteredSystems.Add(system);

        internal static void UnregisterWindowSystem(IEditorWindowBackendSystem system) => s_RegisteredSystems.Remove(system);

        internal static bool IsBackendCompatible(IWindowBackend backend, IWindowModel model)
        {
            if (backend == null)
                return false;
            bool isCompatible = false;
            for (int i = s_RegisteredSystems.Count - 1; i >= 0; i--)
            {
                if (s_RegisteredSystems[i].ValidateBackendCompatibility(backend, model, ref isCompatible))
                    return isCompatible;
            }
            return true;
        }

        internal static IWindowBackend GetBackend(IWindowModel model)
        {
            for (int i = s_RegisteredSystems.Count - 1; i >= 0; i--)
            {
                var backend = s_RegisteredSystems[i].GetBackendForWindow(model);
                if (backend != null)
                    return backend;
            }
            return defaultWindowBackend?.Invoke(model);
        }
    }

    internal delegate IWindowBackend GetDefaultWindowBackendFunction(IWindowModel model);

    internal partial interface IWindowBackend
    {
        void OnCreate(IWindowModel model);
        void OnDestroy(IWindowModel model);
        bool GetTooltip(Vector2 windowMouseCoordinates, out string tooltip, out Rect screenRectPosition);
        void SizeChanged();
        void OnBackingScaleFactorChanged();
        void EventInterestsChanged();
        void ResetPanelRenderingOnAssetChangeChanged();
        object visualTree { get; }
    }

    internal partial interface IEditorWindowBackend : IWindowBackend { }

    internal partial interface IEditorWindowBackendSystem
    {
        IWindowBackend GetBackendForWindow(IWindowModel model);
        bool ValidateBackendCompatibility(IWindowBackend backend, IWindowModel model, ref bool isCompatible);
    }

    internal partial interface IWindowModel
    {
        Vector2 size { get; }
        EventInterests eventInterests { get; }
        Action onGUIHandler { get; }
        IWindowBackend windowBackend { get; set; }
        bool resetPanelRenderingOnAssetChange { get; }
    }

    internal partial interface IEditorWindowModel : IWindowModel { }

    internal partial class HostView : GUIView, IEditorWindowModel, IWindowModel
    {
        static readonly Vector2 k_DockedMinSize = new Vector2(100f, 50f);
        static readonly Vector2 k_DockedMaxSize = new Vector2(8096f, 8096f);

        [SerializeField] EditorWindow m_ActualView;

        public HostView()
        {
            if (!Compat.DefaultConstructorStateMeasured)
                Stubs.NotImplemented("UnityEditor.HostView.ctor");
        }

        public override Vector2 minSize
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.HostView.minSize");
                    return default;
                }
                return (actualView?.docked ?? false) ? k_DockedMinSize : base.minSize;
            }
        }

        public override Vector2 maxSize
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.HostView.maxSize");
                    return default;
                }
                return (actualView?.docked ?? false) ? k_DockedMaxSize : base.maxSize;
            }
        }

        internal EditorWindow actualView
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.HostView.actualView");
                    return default;
                }
                return m_ActualView;
            }
            [global::Unbound.Stub]
            set => Stubs.NotImplemented("UnityEditor.HostView.actualView");
        }

        internal void SetActualViewForLayout(EditorWindow view) => m_ActualView = view;

        public IEditorWindowBackend editorWindowBackend
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.HostView.editorWindowBackend");
                    return default;
                }
                return windowBackend as IEditorWindowBackend;
            }
            [Unbound.ImplementedIn("6000.0")]
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.HostView.editorWindowBackend");
                    return;
                }
                windowBackend = value;
            }
        }

        [Unbound.ImplementedIn("6000.0")]
        protected override void OnEnable()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.HostView.OnEnable");
                return;
            }
            base.OnEnable();
        }

        [Unbound.ImplementedIn("6000.0")]
        protected override void OnDisable()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.HostView.OnDisable");
                return;
            }
            base.OnDisable();
        }
    }

    internal partial class MainView : View
    {
        internal const float kToolbarHeight = Toolbar.k_ToolbarHeight;
        internal const float kStatusbarHeight = 20f;
        static readonly Vector2 kMinSize = new Vector2(875f, 300f);
        static readonly Vector2 kMaxSize = new Vector2(10000f, 10000f);

        static MainView s_Main;

        [SerializeField] bool m_UseTopView;
        [SerializeField] float m_TopViewHeight;
        [SerializeField] bool m_UseBottomView;
        [SerializeField] float m_BottomViewHeight;

        public bool useTopView
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.MainView.useTopView");
                    return default;
                }
                return m_UseTopView;
            }
            [Unbound.ImplementedIn("6000.0")]
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.MainView.useTopView");
                    return;
                }
                m_UseTopView = value;
            }
        }

        public float topViewHeight
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.MainView.topViewHeight");
                    return default;
                }
                return m_TopViewHeight;
            }
            [Unbound.ImplementedIn("6000.0")]
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.MainView.topViewHeight");
                    return;
                }
                m_TopViewHeight = value;
            }
        }

        public bool useBottomView
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.MainView.useBottomView");
                    return default;
                }
                return m_UseBottomView;
            }
            [Unbound.ImplementedIn("6000.0")]
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.MainView.useBottomView");
                    return;
                }
                m_UseBottomView = value;
            }
        }

        public float bottomViewHeight
        {
            [Unbound.ImplementedIn("6000.0")]
            get
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.MainView.bottomViewHeight");
                    return default;
                }
                return m_BottomViewHeight;
            }
            [Unbound.ImplementedIn("6000.0")]
            set
            {
                if (!Compat.DefaultConstructorStateMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.MainView.bottomViewHeight");
                    return;
                }
                m_BottomViewHeight = value;
            }
        }

        public MainView()
        {
            if (!Compat.DefaultConstructorStateMeasured)
                return;
            m_TopViewHeight = kToolbarHeight;
            m_BottomViewHeight = kStatusbarHeight;
            m_UseTopView = m_UseBottomView = true;
        }

        [Unbound.ImplementedIn("6000.0")]
        void OnEnable()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MainView.OnEnable");
                return;
            }
            SetMinMaxSizes(kMinSize, kMaxSize);
        }

        [Unbound.ImplementedIn("6000.0")]
        protected override void SetPosition(Rect newPos)
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MainView.SetPosition");
                return;
            }
            base.SetPosition(newPos);
            newPos = position;
            if (children.Length == 0)
                return;
            if (children.Length > 2)
            {
                Toolbar t = children[0] as Toolbar;
                topViewHeight = t != null ? t.CalcHeight() : topViewHeight;
                children[0].position = new Rect(0f, 0f, newPos.width, topViewHeight);
                children[1].position = new Rect(0f, topViewHeight, newPos.width, newPos.height - topViewHeight - children[2].position.height);
                children[2].position = new Rect(0f, newPos.height - children[2].position.height, newPos.width, children[2].position.height);
            }
            else
            {
                if (useBottomView && children.Length >= 2)
                {
                    children[0].position = new Rect(0f, 0f, newPos.width, newPos.height - children[1].position.height);
                    children[1].position = new Rect(0f, newPos.height - children[1].position.height, newPos.width, children[1].position.height);
                }
                else if (useTopView && children.Length >= 2)
                {
                    Toolbar t = children[0] as Toolbar;
                    topViewHeight = t != null ? t.CalcHeight() : topViewHeight;
                    children[0].position = new Rect(0f, 0f, newPos.width, topViewHeight);
                    children[1].position = new Rect(0f, children[0].position.height, newPos.width, newPos.height - children[0].position.height);
                }
                else if (children.Length >= 1)
                {
                    children[0].position = new Rect(0f, 0f, newPos.width, newPos.height);
                }
            }
        }

        [Unbound.ImplementedIn("6000.0")]
        void Awake()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MainView.Awake");
                return;
            }
            Stubs.Ignored("UnityEditor.MainView.Awake.wantsToQuit", "MainView does not register EditorApplication.wantsToQuit");
        }

        [Unbound.ImplementedIn("6000.0")]
        protected override void OnDestroy()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MainView.OnDestroy");
                return;
            }
            Stubs.Ignored("UnityEditor.MainView.OnDestroy.wantsToQuit", "MainView does not register or unregister EditorApplication.wantsToQuit");
            base.OnDestroy();
        }

        [Unbound.ImplementedIn("6000.0")]
        protected override void ChildrenMinMaxChanged()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.MainView.ChildrenMinMaxChanged");
                return;
            }
            if (children.Length == 3 && children[0] is Toolbar t)
            {
                var min = new Vector2(minSize.x, Mathf.Max(minSize.y, t.CalcHeight() + bottomViewHeight + children[1].minSize.y));
                SetMinMaxSizes(min, maxSize);
            }
            else if (children.Length == 2)
            {
                var min = new Vector2(minSize.x, Mathf.Max(minSize.y, bottomViewHeight + children[1].minSize.y));
                SetMinMaxSizes(min, maxSize);
            }
            base.ChildrenMinMaxChanged();
        }

        /// <summary>Creates the main window and its toolbar, the size of the game window.</summary>
        internal static void Open()
        {
            if (s_Main != null)
            {
                s_Main.SetPositionInternal(new Rect(0f, 0f, Screen.width, Screen.height));
                if (Toolbar.get != null && ReferenceEquals(Toolbar.get.parent, s_Main))
                    Toolbar.get.SetPositionInternal(new Rect(0f, 0f, Screen.width, kToolbarHeight));
                return;
            }
            using (ObjectRegistry.AsAssets())
            {
                s_Main = (MainView)CreateInstanceWithoutCallbacks(typeof(MainView));
                var toolbar = (Toolbar)CreateInstanceWithoutCallbacks(typeof(Toolbar));
                s_Main.name = "MainView";
                toolbar.name = "Toolbar";
                s_Main.hideFlags = toolbar.hideFlags = HideFlags.HideAndDontSave;
                s_Main.IsPersistentAsset = toolbar.IsPersistentAsset = true;
                if (Compat.DefaultConstructorStateMeasured)
                {
                    s_Main.SetMinMaxSizes(kMinSize, kMaxSize);
                    var interests = toolbar.eventInterests;
                    interests.wantsLessLayoutEvents = true;
                    toolbar.SetEventInterestsInternal(interests);
                }
                s_Main.SetPositionInternal(new Rect(0f, 0f, Screen.width, Screen.height));
                toolbar.SetPositionInternal(new Rect(0f, 0f, Screen.width, kToolbarHeight));
                s_Main.AttachChildInternal(toolbar, 0);
                Toolbar.get = toolbar;
                if (Compat.DefaultConstructorStateMeasured)
                    toolbar.DeferWindowBackend();
            }
            Toolbar.get.CreateContents();
        }
    }

    /// <summary>
    /// The main toolbar. Its contents are the elements the Editor builds from its toolbar document
    /// (`UXML/Toolbars/MainToolbar.uxml` of the Editor's resources) under a root container
    /// (`m_Root`), attached to the toolbar's <see cref="GUIView.windowBackend"/> visual tree after
    /// the root <see cref="IMGUIContainer"/> so toolbar extensions reflecting over either
    /// <c>m_Root</c> or <c>windowBackend.visualTree</c> find the expected structure. Matches the
    /// Unity 6000.0.71f1 Editor (tests/projects/editorapi toolbar.root.*).
    /// </summary>
    internal partial class Toolbar : GUIView
    {
        public const float k_ToolbarHeight = 36f;
        internal const string MainToolbarDocument = "UXML/Toolbars/MainToolbar.uxml";
        const string k_MainToolbarUSSClassName = "unity-editor-main-toolbar";
        const string k_RootName = "rootVisualContainer";

        public static Toolbar get;

        VisualElement m_Root;

        [Unbound.ImplementedIn("6000.0")]
        protected override void OnEnable()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Toolbar.OnEnable");
                return;
            }
            base.OnEnable();
            get = this;
            m_EventInterests.wantsLessLayoutEvents = true;
            CreateContents();
            Stubs.Ignored("UnityEditor.Toolbar.OnEnable.modifierKeys", "Toolbar.OnEnable does not subscribe to EditorApplication.modifierKeysChanged");
        }

        [Unbound.ImplementedIn("6000.0")]
        protected override void OnDisable()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Toolbar.OnDisable");
                return;
            }
            m_Root?.RemoveFromHierarchy();
            base.OnDisable();
            Stubs.Ignored("UnityEditor.Toolbar.OnDisable.modifierKeys", "Toolbar.OnDisable does not unsubscribe from EditorApplication.modifierKeysChanged");
        }

        [Unbound.ImplementedIn("6000.0")]
        [Unbound.EditorFaithful("Unity 6000.0 Toolbar.OnFocus returns false")]
        protected override bool OnFocus()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Toolbar.OnFocus");
                return default;
            }
            return false;
        }

        [Unbound.ImplementedIn("6000.0")]
        public float CalcHeight()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Toolbar.CalcHeight");
                return default;
            }
            return k_ToolbarHeight;
        }

        [Unbound.ImplementedIn("6000.0")]
        public Rect GetToolbarPosition()
        {
            if (!Compat.DefaultConstructorStateMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Toolbar.GetToolbarPosition");
                return default;
            }
            return position;
        }

        /// <summary>(Re)creates the toolbar's contents from the Editor's toolbar document.</summary>
        internal void CreateContents()
        {
            var document = UiResources.EditorLoad(MainToolbarDocument) as VisualTreeAsset;
            // Without the native side (managed tests) no resource of the Editor is readable.
            if (document == null && Native.IsReady)
                Debug.LogError($"Unbound: the main toolbar's document '{MainToolbarDocument}' is not available (it comes from the Unity Editor's resources).");
            CreateContents(document);
        }

        protected override void OnDeferredWindowBackendCreated()
        {
            if (m_Root != null && m_Root.parent == null && m_WindowBackend?.visualTree is VisualElement visualElement)
                visualElement.Add(m_Root);
        }

        /// <summary>The root container, holding a clone of <paramref name="document"/> (none without one)
        /// with the toolbar's style sheets.</summary>
        internal void CreateContents(VisualTreeAsset document)
        {
            m_Root?.RemoveFromHierarchy();
            m_Root = CreateRoot();
            if (Compat.DefaultConstructorStateMeasured && m_WindowBackend?.visualTree is VisualElement visualElement)
                visualElement.Add(m_Root);
            var contents = new VisualElement();
            contents.style.flexGrow = 1f;
            if (document != null) document.CloneTree(contents);
            AddStyleSheet(contents, "StyleSheets/Toolbars/MainToolbarCommon.uss");
            AddStyleSheet(contents, "StyleSheets/Toolbars/MainToolbar" + (EditorGUIUtility.isProSkin ? "Dark" : "Light") + ".uss");
            m_Root.Add(contents);
        }

        static VisualElement CreateRoot()
        {
            var root = new VisualElement
            {
                name = VisualElementUtils.GetUniqueName(k_RootName),
                pickingMode = PickingMode.Ignore,
                viewDataKey = k_RootName,
            };
            root.pseudoStates |= PseudoStates.Root;
            root.AddToClassList(k_MainToolbarUSSClassName);
            root.StretchToParentSize();
            root.style.overflow = Overflow.Hidden;
            return root;
        }

        static void AddStyleSheet(VisualElement target, string path)
        {
            if (UiResources.EditorLoad(path) is StyleSheet sheet) target.styleSheets.Add(sheet);
        }
    }
}

namespace UnityEditor.UIElements
{
    /// <summary>
    /// Default <see cref="UnityEditor.IWindowBackend"/> for <see cref="UnityEditor.GUIView"/>
    /// windows (matches Unity 6000.0): owns an editor <see cref="Panel"/> whose root
    /// <see cref="VisualElement"/> holds the view's <see cref="IMGUIContainer"/> at index 0.
    /// </summary>
    internal partial class DefaultWindowBackend : IWindowBackend
    {
        protected Panel m_Panel;
        protected IWindowModel m_Model;
        protected IMGUIContainer imguiContainer;

        public DefaultWindowBackend() { }

        public object visualTree => m_Panel?.visualTree;

        internal Panel panel => m_Panel;

        internal IMGUIContainer RootImguiContainer => imguiContainer;

        public virtual void OnCreate(IWindowModel model)
        {
            m_Model = model;
            m_Panel = Panel.CreateEditorPanel(model as ScriptableObject);
            if (m_Model != null)
            {
                m_Panel.visualTree.SetSize(m_Model.size);
                m_Panel.IMGUIEventInterests = m_Model.eventInterests;
                m_Panel.resetPanelRenderingOnAssetChange = m_Model.resetPanelRenderingOnAssetChange;
            }
            imguiContainer = new IMGUIContainer(m_Model?.onGUIHandler)
            {
                useOwnerObjectGUIState = true,
            };
            imguiContainer.StretchToParentSize();
            imguiContainer.viewDataKey = "Dockarea";
            imguiContainer.name = VisualElementUtils.GetUniqueName("Dockarea");
            imguiContainer.tabIndex = -1;
            imguiContainer.focusOnlyIfHasFocusableControls = false;
            m_Panel.visualTree.Insert(0, imguiContainer);
            m_Panel.rootIMGUIContainer = imguiContainer;
        }

        public virtual void SizeChanged()
        {
            if (m_Panel == null || m_Model == null) return;
            OnBackingScaleFactorChanged();
            float scale = m_Panel.scale > 0f ? m_Panel.scale : 1f;
            m_Panel.visualTree.SetSize(m_Model.size / scale);
        }

        void IWindowBackend.EventInterestsChanged()
        {
            if (m_Panel != null && m_Model != null)
                m_Panel.IMGUIEventInterests = m_Model.eventInterests;
        }

        void IWindowBackend.ResetPanelRenderingOnAssetChangeChanged()
        {
            if (m_Panel != null && m_Model != null)
                m_Panel.resetPanelRenderingOnAssetChange = m_Model.resetPanelRenderingOnAssetChange;
        }

        public virtual void OnDestroy(IWindowModel model)
        {
            if (imguiContainer != null)
            {
                if (imguiContainer.HasMouseCapture())
                    imguiContainer.ReleaseMouse();
                imguiContainer.RemoveFromHierarchy();
                if (m_Panel != null && ReferenceEquals(m_Panel.rootIMGUIContainer, imguiContainer))
                    m_Panel.rootIMGUIContainer = null;
                imguiContainer = null;
            }
            m_Model = null;
            m_Panel?.Dispose();
            m_Panel = null;
        }

        public bool GetTooltip(Vector2 windowMouseCoordinates, out string tooltip, out Rect screenRectPosition)
        {
            tooltip = string.Empty;
            screenRectPosition = Rect.zero;
            if (m_Panel == null) return false;
            var element = m_Panel.Pick(windowMouseCoordinates);
            if (element != null)
            {
                using var evt = TooltipEvent.GetPooled();
                evt.elementTarget = element;
                evt.tooltip = null;
                evt.rect = Rect.zero;
                element.SendEvent(evt);
                if (!string.IsNullOrEmpty(evt.tooltip))
                {
                    tooltip = evt.tooltip;
                    screenRectPosition = evt.rect;
                    return true;
                }
            }
            return false;
        }

        [Unbound.EditorFaithful("EditorPanel native backing scale factor defaults to 1 in Unbound")]
        public virtual void OnBackingScaleFactorChanged() { }
    }

    internal partial class DefaultEditorWindowBackend : DefaultWindowBackend, IEditorWindowBackend, IWindowBackend
    {
        public DefaultEditorWindowBackend() { }

        protected IEditorWindowModel editorWindowModel => m_Model as IEditorWindowModel;

        public override void OnCreate(IWindowModel model) => base.OnCreate(model);

        public override void OnDestroy(IWindowModel model) => base.OnDestroy(model);
    }
}
