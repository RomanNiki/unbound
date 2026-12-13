using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public class EditorViewsTests
    {
        sealed class CapturingLogHandler : ILogHandler
        {
            public readonly List<(LogType Type, string Message)> Logs = new();
            public void LogFormat(LogType logType, Object context, string format, params object[] args) =>
                Logs.Add((logType, string.Format(format, args)));
            public void LogException(Exception exception, Object context) =>
                Logs.Add((LogType.Exception, exception.ToString()));
        }

        sealed class TrackingView : View
        {
            public int MinMaxChangedCalls;
            public bool InvokeOnFocus() => OnFocus();
            protected override void ChildrenMinMaxChanged() => MinMaxChangedCalls++;
        }

        [Fact]
        public void ViewCreationDefaultsHierarchySerializationAndErrorsMatchUnity()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            var prevHandler = Debug.unityLogger.logHandler;
            var capture = new CapturingLogHandler();
            Debug.unityLogger.logHandler = capture;
            var root = ScriptableObject.CreateInstance<TrackingView>();
            var childA = ScriptableObject.CreateInstance<View>();
            var childB = ScriptableObject.CreateInstance<View>();
            var grandChild = ScriptableObject.CreateInstance<View>();
            try
            {
                Assert.Equal(HideFlags.DontSave, root.hideFlags);
                Assert.Equal(new Rect(0f, 0f, 100f, 100f), root.position);
                Assert.Equal(Vector2.zero, root.minSize);
                Assert.Equal(Vector2.zero, root.maxSize);
                Assert.Empty(root.children);
                Assert.Equal(new View[] { root }, root.allChildren);
                Assert.True(root.InvokeOnFocus());

                root.AddChild(childA);
                root.AddChild(childB);
                childA.AddChild(grandChild);

                Assert.Same(root, childA.parent);
                Assert.Same(childA, grandChild.parent);
                Assert.Equal(0, root.IndexOfChild(childA));
                Assert.Equal(1, root.IndexOfChild(childB));
                Assert.Equal(-1, root.IndexOfChild(grandChild));
                Assert.Equal(new View[] { grandChild, childA, childB, root }, root.allChildren);

                int beforeCalls = root.MinMaxChangedCalls;
                childA.SetMinMaxSizes(new Vector2(40f, 20f), new Vector2(800f, 600f));
                childA.position = new Rect(12f, 34f, 200f, 150f);
                Assert.Equal(beforeCalls + 1, root.MinMaxChangedCalls);
                Assert.Equal(new Vector2(40f, 20f), childA.minSize);
                Assert.Equal(new Vector2(800f, 600f), childA.maxSize);

                // Serialization and cloning omit [NonSerialized] m_Parent and preserve [SerializeField] m_Position/min/max/children.
                var json = EditorJsonUtility.ToJson(childA);
                Assert.DoesNotContain("m_Parent", json, StringComparison.Ordinal);
                Assert.Contains("m_Position", json, StringComparison.Ordinal);
                Assert.Contains("m_MinSize", json, StringComparison.Ordinal);
                var clonedChild = Object.Instantiate(childA);
                try
                {
                    Assert.Null(clonedChild.parent);
                    Assert.Equal(new Rect(12f, 34f, 200f, 150f), clonedChild.position);
                    Assert.Equal(new Vector2(40f, 20f), clonedChild.minSize);
                    Assert.Equal(new Vector2(800f, 600f), clonedChild.maxSize);
                    Assert.Single(clonedChild.children);
                }
                finally
                {
                    // Clear clonedChild's m_Children before destroying so shared grandChild stays attached to childA.
                    typeof(View).GetField("m_Children", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(clonedChild, Array.Empty<View>());
                    Object.DestroyImmediate(clonedChild);
                }

                // EditorJsonUtility.FromJsonOverwrite updates [SerializeField] m_Position, preserves omitted fields, and leaves [NonSerialized] m_Parent intact.
                EditorJsonUtility.FromJsonOverwrite("{\"MonoBehaviour\":{\"m_Position\":{\"x\":5.0,\"y\":6.0,\"width\":70.0,\"height\":80.0},\"m_Parent\":{\"instanceID\":0}}}", childA);
                Assert.Equal(new Rect(5f, 6f, 70f, 80f), childA.position);
                Assert.Equal(new Vector2(40f, 20f), childA.minSize);
                Assert.Equal(new Vector2(800f, 600f), childA.maxSize);
                Assert.Same(root, childA.parent);

                // Removing a view that is not a direct child logs Unity's error.
                root.RemoveChild(grandChild);
                Assert.Contains(capture.Logs, e => e.Type == LogType.Error && e.Message.Contains("Unable to remove child - it's not IN the view", StringComparison.Ordinal));

                // Reparenting detaches from old parent and updates order.
                root.AddChild(grandChild, 0);
                Assert.Same(root, grandChild.parent);
                Assert.Empty(childA.children);
                Assert.Equal(new View[] { grandChild, childA, childB, root }, root.allChildren);

                // Invalid position is rejected.
                Assert.Throws<ArgumentException>(() => root.position = new Rect(float.NaN, 0f, 10f, 10f));
                Assert.Throws<ArgumentException>(() => root.position = new Rect(0f, 0f, float.PositiveInfinity, 10f));

                root.RemoveChild(childB);
                Assert.Null(childB.parent);
                Assert.Equal(new View[] { grandChild, childA, root }, root.allChildren);
            }
            finally
            {
                Debug.unityLogger.logHandler = prevHandler;
                Object.DestroyImmediate(childB);
                Object.DestroyImmediate(root); // cascades to remaining children
            }
            Assert.True(childA == null);
            Assert.True(grandChild == null);
        }

        [Fact]
        public void GUIViewMainViewAndToolbarDefaultsLayoutAndLifecycleMatchUnity()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            var prevHandler = Debug.unityLogger.logHandler;
            var capture = new CapturingLogHandler();
            Debug.unityLogger.logHandler = capture;
            Unbound.Runtime.Stubs.Forget("UnityEditor.GUIView.wantsMouseMove.native");
            Unbound.Runtime.Stubs.Forget("UnityEditor.GUIView.wantsMouseEnterLeaveWindow.native");
            Unbound.Runtime.Stubs.Forget("UnityEditor.GUIView.autoRepaintOnSceneChange.native");
            Unbound.Runtime.Stubs.Forget("UnityEditor.GUIView.SetPosition.native");
            Unbound.Runtime.Stubs.Forget("UnityEditor.GUIView.OnDestroy.close");
            Unbound.Runtime.Stubs.Forget("UnityEditor.MainView.Awake.wantsToQuit");
            Unbound.Runtime.Stubs.Forget("UnityEditor.MainView.OnDestroy.wantsToQuit");
            Unbound.Runtime.Stubs.Forget("UnityEditor.Toolbar.OnEnable.modifierKeys");
            Unbound.Runtime.Stubs.Forget("UnityEditor.Toolbar.OnDisable.modifierKeys");

            var mainField = typeof(MainView).GetField("s_Main", BindingFlags.Static | BindingFlags.NonPublic);
            var prevMain = (MainView)mainField.GetValue(null);
            var existingToolbar = Toolbar.get;
            MainView openedMain = null;
            Toolbar openedToolbar = null;
            GUIView guiView = null;
            MainView mainView = null;
            Toolbar toolbar = null;
            View dockView = null;
            View statusView = null;
            try
            {
                mainField.SetValue(null, null);
                MainView.Open();
                openedMain = (MainView)mainField.GetValue(null);
                openedToolbar = Toolbar.get;
                Assert.NotNull(openedToolbar);
                Assert.NotNull(openedToolbar.windowBackend);
                Assert.Equal(new Vector2(875f, 300f), openedToolbar.parent.minSize);
                Assert.Equal(new Vector2(10000f, 10000f), openedToolbar.parent.maxSize);
                Assert.True(openedToolbar.eventInterests.wantsLessLayoutEvents);
                // MainView.Open() uses internal helpers so startup emits no GUIView setter or MainView.Awake warnings.
                Assert.DoesNotContain(capture.Logs, e => e.Message.Contains("UnityEditor.GUIView.SetPosition.native", StringComparison.Ordinal));
                Assert.DoesNotContain(capture.Logs, e => e.Message.Contains("UnityEditor.MainView.Awake.wantsToQuit", StringComparison.Ordinal));

                guiView = ScriptableObject.CreateInstance<GUIView>();
                mainView = ScriptableObject.CreateInstance<MainView>();
                toolbar = ScriptableObject.CreateInstance<Toolbar>();
                dockView = ScriptableObject.CreateInstance<View>();
                statusView = ScriptableObject.CreateInstance<View>();
                Assert.Equal(HideFlags.DontSave, guiView.hideFlags);
                Assert.Equal(1, guiView.antiAliasing);
#pragma warning disable CS0618
                Assert.Equal(1, guiView.antiAlias);
                Assert.Throws<NotSupportedException>(() => guiView.antiAlias = 4);
#pragma warning restore CS0618
                Assert.True(guiView.resetPanelRenderingOnAssetChange);
                Assert.False(guiView.autoRepaintOnSceneChange);
                Assert.Equal(0, guiView.depthBufferBits);
                Assert.False(guiView.eventInterests.wantsLessLayoutEvents);
                Assert.Equal(new View[] { guiView }, guiView.allChildren);

                guiView.eventInterests = new EventInterests { wantsLessLayoutEvents = true };
                Assert.True(guiView.eventInterests.wantsLessLayoutEvents);
                guiView.wantsMouseMove = true;
                Assert.True(guiView.eventInterests.wantsMouseMove);
                guiView.wantsMouseEnterLeaveWindow = true;
                Assert.True(guiView.eventInterests.wantsMouseEnterLeaveWindow);
                guiView.autoRepaintOnSceneChange = true;
                Assert.True(guiView.autoRepaintOnSceneChange);
                guiView.resetPanelRenderingOnAssetChange = false;
                Assert.False(guiView.resetPanelRenderingOnAssetChange);
                var guiBackend = Assert.IsType<UnityEditor.UIElements.DefaultWindowBackend>(guiView.windowBackend);
                Assert.True(guiBackend.panel.IMGUIEventInterests.wantsLessLayoutEvents);
                Assert.True(guiBackend.panel.IMGUIEventInterests.wantsMouseMove);
                Assert.True(guiBackend.panel.IMGUIEventInterests.wantsMouseEnterLeaveWindow);
                Assert.False(guiBackend.panel.resetPanelRenderingOnAssetChange);
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.GUIView.wantsMouseMove.native", StringComparison.Ordinal));
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.GUIView.wantsMouseEnterLeaveWindow.native", StringComparison.Ordinal));
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.GUIView.autoRepaintOnSceneChange.native", StringComparison.Ordinal));

                // GUIView.SetPosition updates position, notifies windowBackend & positionChanged, and notes native repaint gap.
                GUIView movedView = null;
                Action<GUIView> onPosChanged = v => movedView = v;
                GUIView.positionChanged += onPosChanged;
                try
                {
                    guiView.position = new Rect(0f, 0f, 300f, 200f);
                }
                finally
                {
                    GUIView.positionChanged -= onPosChanged;
                }
                Assert.Equal(new Rect(0f, 0f, 300f, 200f), guiView.position);
                Assert.Same(guiView, movedView);
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.GUIView.SetPosition.native", StringComparison.Ordinal));
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.MainView.Awake.wantsToQuit", StringComparison.Ordinal));

                Assert.Equal(HideFlags.DontSave, mainView.hideFlags);
                Assert.True(mainView.useTopView);
                Assert.True(mainView.useBottomView);
                Assert.Equal(36f, mainView.topViewHeight);
                Assert.Equal(20f, mainView.bottomViewHeight);
                Assert.Equal(new Vector2(875f, 300f), mainView.minSize);
                Assert.Equal(new Vector2(10000f, 10000f), mainView.maxSize);
                Assert.Equal(new View[] { mainView }, mainView.allChildren);

                // Toolbar.OnEnable sets Toolbar.get, wantsLessLayoutEvents, and builds m_Root; OnFocus returns false.
                Assert.Equal(HideFlags.DontSave, toolbar.hideFlags);
                Assert.Equal(1, toolbar.antiAliasing);
                Assert.True(toolbar.resetPanelRenderingOnAssetChange);
                Assert.True(toolbar.eventInterests.wantsLessLayoutEvents);
                Assert.False(toolbar.eventInterests.wantsMouseMove);
                Assert.False(toolbar.eventInterests.wantsMouseEnterLeaveWindow);
                Assert.Equal(36f, toolbar.CalcHeight());
                Assert.Equal(new View[] { toolbar }, toolbar.allChildren);
                Assert.Same(toolbar, Toolbar.get);
                var onFocus = typeof(Toolbar).GetMethod("OnFocus", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.Equal(false, onFocus.Invoke(toolbar, null));

                var rootField = typeof(Toolbar).GetField("m_Root", BindingFlags.Instance | BindingFlags.NonPublic);
                var toolbarRoot = Assert.IsType<VisualElement>(rootField.GetValue(toolbar));
                Assert.NotNull(toolbar.windowBackend);
                Assert.Same(toolbar.windowBackend.visualTree, toolbarRoot.parent);
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.Toolbar.OnEnable.modifierKeys", StringComparison.Ordinal));
                typeof(Toolbar).GetMethod("OnDisable", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(toolbar, null);
                Assert.Null(toolbarRoot.parent);
                Assert.Null(toolbar.windowBackend);
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.Toolbar.OnDisable.modifierKeys", StringComparison.Ordinal));

                // MainView 1-child and 2-child SetPosition & ChildrenMinMaxChanged branches match Unity 6000.0 MainView.cs.
                var layoutMain = ScriptableObject.CreateInstance<MainView>();
                var layoutTop = ScriptableObject.CreateInstance<Toolbar>();
                var layoutBody = ScriptableObject.CreateInstance<View>();
                var layoutBottom = ScriptableObject.CreateInstance<View>();
                try
                {
                    layoutMain.AddChild(layoutBody);
                    layoutMain.position = new Rect(0f, 0f, 900f, 500f);
                    Assert.Equal(new Rect(0f, 0f, 900f, 500f), layoutBody.position);

                    // 2 children with useBottomView == true: children[0] fills above children[1]; ChildrenMinMaxChanged uses bottomViewHeight + child1.minSize.y.
                    layoutBottom.position = new Rect(0f, 0f, 100f, 25f);
                    layoutMain.AddChild(layoutBottom);
                    layoutBottom.SetMinMaxSizes(new Vector2(100f, 100f), new Vector2(1000f, 1000f));
                    Assert.Equal(new Vector2(875f, 300f), layoutMain.minSize);
                    layoutBottom.SetMinMaxSizes(new Vector2(100f, 400f), new Vector2(1000f, 1000f));
                    Assert.Equal(new Vector2(875f, 420f), layoutMain.minSize);
                    layoutMain.position = new Rect(0f, 0f, 900f, 500f);
                    Assert.Equal(new Rect(0f, 0f, 900f, 475f), layoutBody.position);
                    Assert.Equal(new Rect(0f, 475f, 900f, 25f), layoutBottom.position);

                    // 2 children with useBottomView == false && useTopView == true: Toolbar on top, body below.
                    layoutMain.RemoveChild(layoutBottom);
                    layoutMain.AddChild(layoutTop, 0);
                    layoutMain.useBottomView = false;
                    layoutMain.position = new Rect(0f, 0f, 900f, 500f);
                    Assert.Equal(new Rect(0f, 0f, 900f, 36f), layoutTop.position);
                    Assert.Equal(new Rect(0f, 36f, 900f, 464f), layoutBody.position);
                }
                finally
                {
                    Object.DestroyImmediate(layoutBottom);
                    Object.DestroyImmediate(layoutMain);
                }

                // MainView 3-child layout and ChildrenMinMaxChanged match Unity 6000.0 MainView.cs.
                statusView.position = new Rect(0f, 0f, 100f, 20f);
                mainView.AddChild(toolbar);
                mainView.AddChild(dockView);
                mainView.AddChild(statusView);
                dockView.SetMinMaxSizes(new Vector2(100f, 400f), new Vector2(1000f, 1000f));
                Assert.Equal(new Vector2(875f, 456f), mainView.minSize);

                mainView.position = new Rect(0f, 0f, 1280f, 720f);
                Assert.Equal(new Rect(0f, 0f, 1280f, 36f), toolbar.position);
                Assert.Equal(new Rect(0f, 0f, 1280f, 36f), toolbar.GetToolbarPosition());
                Assert.Equal(new Rect(0f, 36f, 1280f, 664f), dockView.position);
                Assert.Equal(new Rect(0f, 700f, 1280f, 20f), statusView.position);
            }
            finally
            {
                mainField.SetValue(null, prevMain);
                Toolbar.get = existingToolbar;
                if (openedToolbar != null && !ReferenceEquals(openedToolbar, existingToolbar))
                    Object.DestroyImmediate(openedToolbar, true);
                if (openedMain != null) Object.DestroyImmediate(openedMain, true);
                if (guiView != null) Object.DestroyImmediate(guiView);
                if (mainView != null) Object.DestroyImmediate(mainView); // cascades to toolbar, dockView, statusView
                Debug.unityLogger.logHandler = prevHandler;
            }
            Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.GUIView.OnDestroy.close", StringComparison.Ordinal));
            Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.MainView.OnDestroy.wantsToQuit", StringComparison.Ordinal));
        }

        [Fact]
        public void EventInterestsFiltersMouseAndLayoutEvents()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            var prevHandler = Debug.unityLogger.logHandler;
            var capture = new CapturingLogHandler();
            Debug.unityLogger.logHandler = capture;
            Unbound.Runtime.Stubs.Forget("UnityEngine.GUIUtility.textFieldInput");
            var prevTextFieldInput = GUIUtility.textFieldInput;
            GUIUtility.textFieldInput = false;
            try
            {
                var interests = new EventInterests();
                Assert.False(interests.WantsEvent(EventType.MouseMove));
                Assert.False(interests.WantsEvent(EventType.MouseEnterWindow));
                Assert.False(interests.WantsEvent(EventType.MouseLeaveWindow));
                Assert.True(interests.WantsEvent(EventType.Repaint));
                Assert.True(interests.WantsLayoutPass(EventType.MouseDown));

                interests.wantsLessLayoutEvents = true;
                Assert.True(interests.WantsLayoutPass(EventType.Repaint));
                Assert.True(interests.WantsLayoutPass(EventType.ExecuteCommand));
                Assert.False(interests.WantsLayoutPass(EventType.MouseDown));
                Assert.False(interests.WantsLayoutPass(EventType.MouseEnterWindow));

                interests.wantsMouseMove = true;
                interests.wantsMouseEnterLeaveWindow = true;
                Assert.True(interests.WantsEvent(EventType.MouseMove));
                Assert.True(interests.WantsEvent(EventType.MouseEnterWindow));
                Assert.True(interests.WantsLayoutPass(EventType.MouseDown));
                Assert.True(interests.WantsLayoutPass(EventType.MouseLeaveWindow));

                // KeyDown/KeyUp follows GUIUtility.textFieldInput without stub warnings.
                Assert.False(interests.WantsLayoutPass(EventType.KeyDown));
                GUIUtility.textFieldInput = true;
                Assert.True(interests.WantsLayoutPass(EventType.KeyDown));
                Assert.True(interests.WantsLayoutPass(EventType.KeyUp));
                Assert.DoesNotContain(capture.Logs, e => e.Message.Contains("UnityEngine.GUIUtility.textFieldInput", StringComparison.Ordinal));
            }
            finally
            {
                GUIUtility.textFieldInput = prevTextFieldInput;
                Debug.unityLogger.logHandler = prevHandler;
            }
        }

        [Fact]
        public void UnmeasuredReleasePreservesBaseDefaultsAndEmitsStubNotices()
        {
            using var pin = TestRelease.Pin(TestRelease.Unmeasured);
            Unbound.Runtime.Stubs.Forget("UnityEditor.View.allChildren");
            Unbound.Runtime.Stubs.Forget("UnityEditor.View.minSize");
            Unbound.Runtime.Stubs.Forget("UnityEditor.GUIView.OnEnable");
            Unbound.Runtime.Stubs.Forget("UnityEditor.GUIView.antiAliasing");
            Unbound.Runtime.Stubs.Forget("UnityEditor.MainView.useTopView");
            Unbound.Runtime.Stubs.Forget("UnityEditor.MainView.OnEnable");
            Unbound.Runtime.Stubs.Forget("UnityEditor.Toolbar.OnEnable");
            Unbound.Runtime.Stubs.Forget("UnityEditor.Toolbar.CalcHeight");
            Unbound.Runtime.Stubs.Forget("UnityEngine.EventInterests.WantsEvent");
            var prevHandler = Debug.unityLogger.logHandler;
            var capture = new CapturingLogHandler();
            Debug.unityLogger.logHandler = capture;
            var view = ScriptableObject.CreateInstance<View>();
            var guiView = ScriptableObject.CreateInstance<GUIView>();
            var mainView = ScriptableObject.CreateInstance<MainView>();
            var toolbar = ScriptableObject.CreateInstance<Toolbar>();
            try
            {
                Assert.Empty(view.allChildren);
                Assert.Equal(HideFlags.None, guiView.hideFlags);
                Assert.Equal(0, guiView.antiAliasing);
                Assert.False(guiView.resetPanelRenderingOnAssetChange);
                Assert.Equal(HideFlags.None, mainView.hideFlags);
                Assert.False(mainView.useTopView);
                Assert.Equal(0f, mainView.topViewHeight);
                Assert.Equal(Vector2.zero, mainView.minSize);
                Assert.Equal(0f, toolbar.CalcHeight());
                Assert.False(toolbar.eventInterests.wantsLessLayoutEvents);
                var interests = new EventInterests();
                Assert.False(interests.WantsEvent(EventType.Repaint));

                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.View.allChildren", StringComparison.Ordinal));
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.View.minSize", StringComparison.Ordinal));
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.GUIView.OnEnable", StringComparison.Ordinal));
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.GUIView.antiAliasing", StringComparison.Ordinal));
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.MainView.useTopView", StringComparison.Ordinal));
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.MainView.OnEnable", StringComparison.Ordinal));
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.Toolbar.OnEnable", StringComparison.Ordinal));
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.Toolbar.CalcHeight", StringComparison.Ordinal));
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEngine.EventInterests.WantsEvent", StringComparison.Ordinal));

                // MainView.Open() on an unmeasured release must not emit a spurious GUIView.windowBackend stub warning.
                Unbound.Runtime.Stubs.Forget("UnityEditor.GUIView.windowBackend");
                var mainField = typeof(MainView).GetField("s_Main", BindingFlags.Static | BindingFlags.NonPublic);
                var prevMain = (MainView)mainField.GetValue(null);
                var prevToolbar = Toolbar.get;
                mainField.SetValue(null, null);
                MainView unmeasuredMain = null;
                Toolbar unmeasuredToolbar = null;
                try
                {
                    MainView.Open();
                    unmeasuredMain = (MainView)mainField.GetValue(null);
                    unmeasuredToolbar = Toolbar.get;
                    Assert.DoesNotContain(capture.Logs, e => e.Message.Contains("UnityEditor.GUIView.windowBackend", StringComparison.Ordinal));
                }
                finally
                {
                    mainField.SetValue(null, prevMain);
                    Toolbar.get = prevToolbar;
                    if (unmeasuredToolbar != null) Object.DestroyImmediate(unmeasuredToolbar, true);
                    if (unmeasuredMain != null) Object.DestroyImmediate(unmeasuredMain, true);
                }

                Assert.Null(guiView.windowBackend);
                Assert.Contains(capture.Logs, e => e.Message.Contains("UnityEditor.GUIView.windowBackend", StringComparison.Ordinal));
            }
            finally
            {
                Debug.unityLogger.logHandler = prevHandler;
                Object.DestroyImmediate(toolbar);
                Object.DestroyImmediate(mainView);
                Object.DestroyImmediate(guiView);
                Object.DestroyImmediate(view);
            }
        }

        [Fact]
        public void GUIViewWindowBackendExposesVisualTreeAndImguiContainerForToolbarExtensions()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            var prevHandler = Debug.unityLogger.logHandler;
            var capture = new CapturingLogHandler();
            Debug.unityLogger.logHandler = capture;
            Unbound.Runtime.Stubs.Forget("UnityEditor.GUIView.windowBackend");

            var mainField = typeof(MainView).GetField("s_Main", BindingFlags.Static | BindingFlags.NonPublic);
            var prevMain = (MainView)mainField.GetValue(null);
            var existingToolbar = Toolbar.get;
            mainField.SetValue(null, null);
            MainView openedMain = null;
            Toolbar openedToolbar = null;
            HostView hostView = null;
            try
            {
                MainView.Open();
                openedMain = (MainView)mainField.GetValue(null);
                openedToolbar = Toolbar.get;

                // Mirror the reflection sequence toolbar extensions use to hook into the main toolbar's IMGUIContainer.
                var editorAsm = typeof(UnityEditor.Editor).Assembly;
                var toolbarType = editorAsm.GetType("UnityEditor.Toolbar");
                var guiViewType = editorAsm.GetType("UnityEditor.GUIView");
                var iWindowBackendType = editorAsm.GetType("UnityEditor.IWindowBackend");
                var windowBackendProp = guiViewType.GetProperty("windowBackend", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var visualTreeProp = iWindowBackendType.GetProperty("visualTree", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                var onGuiHandlerField = typeof(IMGUIContainer).GetField("m_OnGUIHandler", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                Assert.NotNull(toolbarType);
                Assert.NotNull(guiViewType);
                Assert.NotNull(iWindowBackendType);
                Assert.NotNull(windowBackendProp);
                Assert.NotNull(visualTreeProp);
                Assert.NotNull(onGuiHandlerField);

                var toolbars = Resources.FindObjectsOfTypeAll(toolbarType);
                Assert.NotEmpty(toolbars);
                // Select the toolbar opened under the pinned measured release (earlier unmeasured
                // tests in the same process may have left a Toolbar alive in ObjectRegistry).
                var currentToolbar = (ScriptableObject)Array.Find(toolbars, t => ReferenceEquals(t, openedToolbar));
                Assert.NotNull(currentToolbar);
                var backend = windowBackendProp.GetValue(currentToolbar);
                Assert.NotNull(backend);
                var tree = Assert.IsAssignableFrom<VisualElement>(visualTreeProp.GetValue(backend, null));
                Assert.True(tree.childCount >= 2);
                var container = Assert.IsType<IMGUIContainer>(tree[0]);

                int invoked = 0;
                Action customGui = () => invoked++;
                var handler = (Action)onGuiHandlerField.GetValue(container);
                handler -= customGui;
                handler += customGui;
                onGuiHandlerField.SetValue(container, handler);

                var updated = Assert.IsType<Action>(onGuiHandlerField.GetValue(container));
                updated();
                Assert.Equal(1, invoked);
                Assert.DoesNotContain(capture.Logs, e => e.Message.Contains("UnityEditor.GUIView.windowBackend", StringComparison.Ordinal));

                // HostView implements IEditorWindowModel and receives DefaultEditorWindowBackend.
                hostView = ScriptableObject.CreateInstance<HostView>();
                Assert.IsType<UnityEditor.UIElements.DefaultEditorWindowBackend>(hostView.windowBackend);
            }
            finally
            {
                if (hostView != null) Object.DestroyImmediate(hostView);
                mainField.SetValue(null, prevMain);
                Toolbar.get = existingToolbar;
                if (openedToolbar != null && !ReferenceEquals(openedToolbar, existingToolbar))
                    Object.DestroyImmediate(openedToolbar, true);
                if (openedMain != null) Object.DestroyImmediate(openedMain, true);
                Debug.unityLogger.logHandler = prevHandler;
            }
        }

        [Fact]
        public void MainViewOpen_DefersWindowBackendAndLeavesClickDetectorUninitializedUntilAccessed()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            var mainField = typeof(MainView).GetField("s_Main", BindingFlags.Static | BindingFlags.NonPublic);
            var editorDispatcherField = typeof(EventDispatcher).GetField("s_EditorEventDispatcher", BindingFlags.Static | BindingFlags.NonPublic);
            var clickTimeProp = typeof(ClickDetector).GetProperty("s_DoubleClickTime", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            var rootField = typeof(Toolbar).GetField("m_Root", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(mainField);
            Assert.NotNull(editorDispatcherField);
            Assert.NotNull(clickTimeProp);
            Assert.NotNull(rootField);

            var prevMain = (MainView)mainField.GetValue(null);
            var existingToolbar = Toolbar.get;
            var prevDispatcher = editorDispatcherField.GetValue(null);
            int prevClickTime = (int)clickTimeProp.GetValue(null);
            MainView openedMain = null;
            Toolbar openedToolbar = null;
            try
            {
                mainField.SetValue(null, null);
                EventDispatcher.ClearEditorDispatcher();
                clickTimeProp.SetValue(null, -1);

                MainView.Open();
                openedMain = (MainView)mainField.GetValue(null);
                openedToolbar = Toolbar.get;
                Assert.NotNull(openedMain);
                Assert.NotNull(openedToolbar);

                // Startup MainView.Open() must not construct EventDispatcher or ClickDetector eagerly.
                Assert.Null(editorDispatcherField.GetValue(null));
                Assert.Equal(-1, (int)clickTimeProp.GetValue(null));

                // Mutating GUIView properties before backend access keeps initialization deferred.
                openedToolbar.resetPanelRenderingOnAssetChange = false;
                Assert.Null(editorDispatcherField.GetValue(null));
                Assert.Equal(-1, (int)clickTimeProp.GetValue(null));

                var toolbarRoot = Assert.IsType<VisualElement>(rootField.GetValue(openedToolbar));
                Assert.Null(toolbarRoot.parent);

                // First read of windowBackend realizes DefaultWindowBackend, attaches m_Root, and syncs state.
                var backend = Assert.IsType<UnityEditor.UIElements.DefaultWindowBackend>(openedToolbar.windowBackend);
                Assert.NotNull(backend.panel);
                Assert.False(backend.panel.resetPanelRenderingOnAssetChange);
                Assert.Same(backend.visualTree, toolbarRoot.parent);
                Assert.NotNull(editorDispatcherField.GetValue(null));
                Assert.True((int)clickTimeProp.GetValue(null) > 0);
            }
            finally
            {
                mainField.SetValue(null, prevMain);
                Toolbar.get = existingToolbar;
                if (openedToolbar != null && !ReferenceEquals(openedToolbar, existingToolbar))
                    Object.DestroyImmediate(openedToolbar, true);
                if (openedMain != null) Object.DestroyImmediate(openedMain, true);
                editorDispatcherField.SetValue(null, prevDispatcher);
                clickTimeProp.SetValue(null, prevClickTime);
            }
        }

        [Fact]
        public void UIElementsRuntimeUtility_ClearDomainState_SkipsRuntimeDispatcherWhenUninitialized_AndResetsCaptureWhenInitialized()
        {
            var clickTimeProp = typeof(ClickDetector).GetProperty("s_DoubleClickTime", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.NotNull(clickTimeProp);

            bool prevInitialized = UIElementsRuntimeUtility.s_RuntimeDispatcherInitialized;
            int prevClickTime = (int)clickTimeProp.GetValue(null);
            try
            {
                // When no RuntimePanel has been created, ClearDomainState must not initialize
                // RuntimePanel.s_EventDispatcher or ClickDetector.s_DoubleClickTime.
                UIElementsRuntimeUtility.s_RuntimeDispatcherInitialized = false;
                clickTimeProp.SetValue(null, -1);
                UIElementsRuntimeUtility.ClearDomainState(null);
                Assert.False(UIElementsRuntimeUtility.s_RuntimeDispatcherInitialized);
                Assert.Equal(-1, (int)clickTimeProp.GetValue(null));

                // When a RuntimePanel exists and holds pointer capture, ClearDomainState clears it.
                var owner = ScriptableObject.CreateInstance<PanelSettings>();
                try
                {
                    var panel = UIElementsRuntimeUtility.FindOrCreateRuntimePanel(owner, RuntimePanel.Create);
                    Assert.True(UIElementsRuntimeUtility.s_RuntimeDispatcherInitialized);
                    var target = new VisualElement();
                    panel.visualTree.Add(target);
                    target.CapturePointer(PointerId.mousePointerId);
                    panel.ProcessPointerCapture(PointerId.mousePointerId);
                    Assert.Same(target, panel.GetCapturingElement(PointerId.mousePointerId));

                    UIElementsRuntimeUtility.ClearDomainState(null);
                    Assert.Null(RuntimePanel.s_EventDispatcher.m_UaPointerState.GetCapturingElement(PointerId.mousePointerId));
                }
                finally
                {
                    Object.DestroyImmediate(owner);
                }
            }
            finally
            {
                if (prevInitialized) UIElementsRuntimeUtility.s_RuntimeDispatcherInitialized = true;
                clickTimeProp.SetValue(null, prevClickTime);
            }
        }
    }
}
