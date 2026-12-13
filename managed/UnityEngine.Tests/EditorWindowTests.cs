using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using Xunit;

namespace UnityEngine.Tests
{
    public class ProbeWindow : EditorWindow
    {
        public static readonly List<string> Calls = new List<string>();

        void OnEnable() => Calls.Add("OnEnable");
        void OnFocus() => Calls.Add("OnFocus");
        void OnDestroy() => Calls.Add("OnDestroy");
    }

    [Collection("Frames")]
    public class EditorWindowTests
    {
        [Fact]
        public void WindowsOpenOncePerTypeAndCloseWithTheirLifecycle()
        {
            ProbeWindow.Calls.Clear();
            var window = EditorWindow.GetWindow<ProbeWindow>("Probe");
            Assert.Same(window, EditorWindow.GetWindow<ProbeWindow>());
            Assert.True(EditorWindow.HasOpenInstances<ProbeWindow>());
            Assert.Same(window, EditorWindow.focusedWindow);
            Assert.Equal("Probe", window.titleContent.text);
            window.position = new Rect(10, 20, 300, 200);
            Assert.Equal(new Rect(10, 20, 300, 200), window.position);
            window.Close();
            Assert.False(EditorWindow.HasOpenInstances<ProbeWindow>());
            Assert.Null(EditorWindow.focusedWindow);
            // One OnFocus at the show (window.afterShow); the Editor's second one at GetWindow's show
            // is a recorded residual of tests/projects/editorwindowgui (window/getWindow).
            Assert.Equal(new[] { "OnEnable", "OnFocus", "OnDestroy" }, ProbeWindow.Calls);
        }

        [Fact]
        public void TheToolbarSitsOnTheMainWindow()
        {
            var mainField = typeof(MainView).GetField("s_Main", BindingFlags.Static | BindingFlags.NonPublic);
            var prevMain = (MainView)mainField.GetValue(null);
            var prevToolbar = Toolbar.get;
            int prevWidth = Screen.width;
            int prevHeight = Screen.height;
            MainView openedMain = null;
            Toolbar openedToolbar = null;
            try
            {
                mainField.SetValue(null, null);
                MainView.Open();
                openedMain = (MainView)mainField.GetValue(null);
                openedToolbar = Toolbar.get;

                Assert.NotNull(openedToolbar);
                Assert.Same(openedMain, openedToolbar.parent);
                Assert.Equal(0f, openedToolbar.parent.screenPosition.x);
                Assert.Equal(Screen.width, openedToolbar.parent.screenPosition.width);

                // Control: reopening MainView after Screen size changes keeps MainView and Toolbar synced.
                int resizedWidth = prevWidth == 1280 ? 1440 : 1280;
                Screen.SetInitialSize(resizedWidth, prevHeight);
                MainView.Open();
                Assert.Same(openedMain, mainField.GetValue(null));
                Assert.Equal(resizedWidth, openedToolbar.parent.screenPosition.width);
                Assert.Equal(resizedWidth, openedToolbar.position.width);
            }
            finally
            {
                Screen.SetInitialSize(prevWidth, prevHeight);
                mainField.SetValue(null, prevMain);
                Toolbar.get = prevToolbar;
                if (openedToolbar != null && !ReferenceEquals(openedToolbar, prevToolbar))
                    Object.DestroyImmediate(openedToolbar, true);
                if (openedMain != null && !ReferenceEquals(openedMain, prevMain))
                    Object.DestroyImmediate(openedMain, true);
            }
        }
    }
}
