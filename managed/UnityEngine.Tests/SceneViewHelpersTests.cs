#pragma warning disable CS0618
using System;
using System.Collections.Generic;
using Unbound.Editor;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine.UIElements;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>Unit tests for non-visual SceneView, EditorWindow, PlayModeView, InspectorWindow,
    /// GUIStyle, GUIUtility, and EditorGUILayout helpers (measured on Unity 6000.0.71f1 by
    /// <c>tests/projects/sceneviewhelpers</c>).</summary>
    [Collection("EditorState")]
    public sealed class SceneViewHelpersTests : IDisposable
    {
        sealed class TestFloatData : ScriptableObject
        {
            public float amount = 3.25f;
        }

        sealed class TestBackingScaleWindow : EditorWindow
        {
            internal int ScaleCalls;

            protected override void OnBackingScaleFactorChanged()
            {
                ScaleCalls++;
                base.OnBackingScaleFactorChanged();
            }

            internal void InvokeScaleChanged() => OnBackingScaleFactorChanged();
        }

        sealed class TestModeWindow : EditorWindow { }

        sealed class LogCapture : ILogHandler
        {
            internal readonly List<string> Messages = new List<string>();
            public void LogFormat(LogType logType, Object context, string format, params object[] args) =>
                Messages.Add(string.Format(format, args));
            public void LogException(Exception exception, Object context) =>
                Messages.Add(exception.Message);
        }

        readonly ILogHandler m_PrevLog = Debug.unityLogger.logHandler;
        readonly LogCapture m_Logs = new LogCapture();
        readonly List<Object> m_Created = new List<Object>();
        readonly Object[] m_PrevSelection = Selection.objects;
        readonly PivotMode m_PrevPivotMode = Tools.pivotMode;

        public SceneViewHelpersTests()
        {
            Debug.unityLogger.logHandler = m_Logs;
        }

        public void Dispose()
        {
            Debug.unityLogger.logHandler = m_PrevLog;
            Selection.objects = m_PrevSelection;
            Tools.pivotMode = m_PrevPivotMode;
            GUIUtility.ResetEditorScreenPointOffset();
            GUI.tooltip = "";
            GUIUtility.hotControl = 0;
            for (int i = m_Created.Count - 1; i >= 0; i--)
            {
                var obj = m_Created[i];
                if (obj != null)
                    Object.DestroyImmediate(obj, true);
            }
            m_Created.Clear();
        }

        T Track<T>(T obj) where T : Object
        {
            m_Created.Add(obj);
            return obj;
        }

        void AssertNoNotImplementedLogs() =>
            Assert.DoesNotContain(m_Logs.Messages, m => m.Contains("not implemented", StringComparison.OrdinalIgnoreCase));

        static void RunInGui(Event ev, Action body)
        {
            var prev = Event.current;
            Event.current = ev;
            GUIUtility.BeginGUI(1, 777123, 1);
            try { body(); }
            finally
            {
                GUIUtility.EndGUI(1);
                Event.current = prev;
            }
        }

        [Fact]
        public void SceneViewCameraAndLifecycle_CreateRegisterAndDestroy()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            Assert.Null(SceneView.GetLastActiveSceneViewCamera());
            Assert.Empty(SceneView.GetAllSceneCameras());

            int createChanges = 0;
            Action<SceneView, SceneView> onCreateChanged = (_, _) => createChanges++;
            SceneView.lastActiveSceneViewChanged += onCreateChanged;
            SceneView sv1;
            try
            {
                EditorApplication.ConsumeHierarchyDirty();
                sv1 = Track(ScriptableObject.CreateInstance<SceneView>());
                Assert.False(EditorApplication.ConsumeHierarchyDirty());
                Assert.Equal(0, createChanges);
                var cam1 = sv1.camera;
                Assert.NotNull(cam1);
                Assert.Equal("SceneCamera", cam1.name);
                Assert.Equal(HideFlags.HideAndDontSave, cam1.hideFlags);
                Assert.Equal(HideFlags.HideAndDontSave, cam1.gameObject.hideFlags);
                Assert.False(cam1.gameObject.scene.IsValid());
                Assert.Equal(CameraType.SceneView, cam1.cameraType);
                Assert.False(cam1.enabled);
                Assert.Equal(60f, cam1.fieldOfView);
                Assert.Equal(0.3f, cam1.nearClipPlane, 3);
                Assert.Equal(1000f, cam1.farClipPlane, 3);
                Assert.Equal(-1, cam1.cullingMask);

                Assert.True(SceneView.sceneViews.Contains(sv1));
                // GetAllSceneCameras() and ClearDomainState() must NOT eagerly set lastActiveSceneView
                Assert.Contains(cam1, SceneView.GetAllSceneCameras());
                SceneView.ClearDomainState();
                Assert.Equal(0, createChanges);
                Assert.Same(sv1, SceneView.lastActiveSceneView);
                Assert.Equal(1, createChanges);
                Assert.Same(cam1, SceneView.GetLastActiveSceneViewCamera());
            }
            finally
            {
                SceneView.lastActiveSceneViewChanged -= onCreateChanged;
            }

            var sv2 = Track(ScriptableObject.CreateInstance<SceneView>());
            Assert.Same(sv1, SceneView.lastActiveSceneView);

            int lastActiveChanges = 0;
            SceneView lastOld = null, lastNew = null;
            Action<SceneView, SceneView> onChanged = (o, n) => { lastActiveChanges++; lastOld = o; lastNew = n; };
            SceneView.lastActiveSceneViewChanged += onChanged;
            try
            {
                // Showing/focusing sv2 invokes SceneView.OnFocus() -> updates lastActiveSceneView and fires event
                sv2.Show();
                Assert.Same(sv2, SceneView.lastActiveSceneView);
                Assert.Same(sv2.camera, SceneView.GetLastActiveSceneViewCamera());
                Assert.Same(sv1, lastOld);
                Assert.Same(sv2, lastNew);
                Assert.Equal(1, lastActiveChanges);

                sv1.Show();
                Assert.Same(sv1, SceneView.lastActiveSceneView);
                Assert.Equal(2, lastActiveChanges);

                var cam1 = sv1.camera;
                Object.DestroyImmediate(sv1, true);
                Assert.True(cam1 == null);
                Assert.Same(sv2, SceneView.lastActiveSceneView);
                Assert.Equal(3, lastActiveChanges);

                // Direct OnDestroy() does not destroy camera or remove from sceneViews; OnDisable() does
                var cam2 = sv2.camera;
                Assert.NotNull(cam2);
                sv2.OnDestroy();
                Assert.True(cam2 != null);
                Assert.True(SceneView.sceneViews.Contains(sv2));

                sv2.OnDisable();
                Assert.True(cam2 == null);
                Assert.Null(SceneView.lastActiveSceneView);
                Assert.Equal(4, lastActiveChanges);

                Object.DestroyImmediate(sv2, true);
                Assert.Null(SceneView.GetLastActiveSceneViewCamera());
                Assert.Empty(SceneView.GetAllSceneCameras());
            }
            finally
            {
                SceneView.lastActiveSceneViewChanged -= onChanged;
            }
            AssertNoNotImplementedLogs();
        }

        [Fact]
        public void SceneViewFilteringOutlineColorAndValidateCameraMode()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            Assert.Equal(new Color(1f, 0.4f, 0f, 0f), SceneView.selectedOutlineColor);

            var sv = Track(ScriptableObject.CreateInstance<SceneView>());
            Assert.False(sv.isUsingSceneFiltering);
            sv.SetSceneViewFiltering(true);
            Assert.True(sv.isUsingSceneFiltering);
            sv.SetSceneViewFiltering(false);
            Assert.False(sv.isUsingSceneFiltering);

            var shaded = SceneView.GetBuiltinCameraMode(DrawCameraMode.Textured);
            var wire = SceneView.GetBuiltinCameraMode(DrawCameraMode.Wireframe);
            var texturedWire = SceneView.GetBuiltinCameraMode(DrawCameraMode.TexturedWire);
            var deferredDiffuse = SceneView.GetBuiltinCameraMode(DrawCameraMode.DeferredDiffuse);
            Assert.True(sv.IsCameraDrawModeEnabled(shaded));
            Assert.True(sv.IsCameraDrawModeEnabled(wire));
            Assert.True(sv.IsCameraDrawModeEnabled(texturedWire));
            Assert.False(sv.IsCameraDrawModeEnabled(deferredDiffuse));

            int callsFirst = 0, callsSecond = 0;
            Func<SceneView.CameraMode, bool> blockWire = m => { callsFirst++; return m.drawMode != DrawCameraMode.Wireframe; };
            Func<SceneView.CameraMode, bool> allowAll = m => { callsSecond++; return true; };
            sv.onValidateCameraMode += blockWire;
            sv.onValidateCameraMode += allowAll;

            Assert.True(sv.IsCameraDrawModeEnabled(shaded));
            Assert.False(sv.IsCameraDrawModeEnabled(wire));
            Assert.Equal(2, callsFirst);
            Assert.Equal(1, callsSecond); // short-circuited on Wireframe

            sv.onValidateCameraMode -= blockWire;
            Assert.True(sv.IsCameraDrawModeEnabled(wire));
            sv.onValidateCameraMode -= allowAll;

            Stubs.Forget("UnityEditor.SceneView.IsCameraDrawModeEnabled (unmeasured DrawCameraMode)");
            var unmeasuredMode = SceneView.GetBuiltinCameraMode(DrawCameraMode.Overdraw);
            Assert.True(sv.IsCameraDrawModeEnabled(unmeasuredMode));
            Assert.Contains(m_Logs.Messages, m => m.Contains("UnityEditor.SceneView.IsCameraDrawModeEnabled (unmeasured DrawCameraMode)", StringComparison.Ordinal));

            sv.OnDisable();
            Assert.Throws<MissingReferenceException>(() => sv.IsCameraDrawModeEnabled(shaded));
            AssertNoNotImplementedLogs();
        }

        [Fact]
        public void SceneViewFixNegativeSizeLookAtAndFrame()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            var sv = Track(ScriptableObject.CreateInstance<SceneView>());

            // Positive size unchanged
            var rot = Quaternion.Euler(15f, 45f, 0f);
            sv.pivot = new Vector3(1f, 2f, 3f);
            sv.rotation = rot;
            sv.size = 10f;
            sv.FixNegativeSize();
            Assert.Equal(new Vector3(1f, 2f, 3f), sv.pivot);
            Assert.Equal(10f, sv.size);

            // Negative size in perspective (60 deg)
            sv.orthographic = false;
            sv.size = -12f;
            sv.FixNegativeSize();
            Assert.Equal(12f, sv.size);
            Assert.Equal(33.7846f, sv.pivot.x, 3);
            Assert.Equal(-10.4233f, sv.pivot.y, 3);
            Assert.Equal(35.7846f, sv.pivot.z, 3);

            // Negative size with 90 deg FOV in BOTH perspective and orthographic (FixNegativeSize always uses perspectiveFov)
            sv.cameraSettings.fieldOfView = 90f;
            sv.orthographic = false;
            sv.pivot = new Vector3(1f, 2f, 3f);
            sv.size = -12f;
            sv.FixNegativeSize();
            Assert.Equal(12f, sv.size);
            Assert.Equal(24.1822f, sv.pivot.x, 3);
            Assert.Equal(-6.7846f, sv.pivot.y, 3);
            Assert.Equal(26.1822f, sv.pivot.z, 3);

            sv.orthographic = true;
            sv.pivot = new Vector3(1f, 2f, 3f);
            sv.size = -12f;
            sv.FixNegativeSize();
            Assert.Equal(12f, sv.size);
            Assert.Equal(24.1822f, sv.pivot.x, 3);
            Assert.Equal(-6.7846f, sv.pivot.y, 3);
            Assert.Equal(26.1822f, sv.pivot.z, 3);

            // cameraDistance controls: persp 60, persp 90, ortho (camera.orthographic false vs true)
            sv.cameraSettings.fieldOfView = 60f;
            sv.orthographic = false;
            sv.camera.orthographic = false;
            sv.size = 10f;
            Assert.Equal(20f, sv.cameraDistance, 3);
            sv.cameraSettings.fieldOfView = 90f;
            Assert.Equal(14.1421f, sv.cameraDistance, 3);
            sv.cameraSettings.fieldOfView = 60f;
            sv.orthographic = true;
            sv.camera.orthographic = false;
            Assert.Equal(SceneView.k_MaxSceneViewSize, sv.cameraDistance);
            sv.camera.orthographic = true;
            Assert.Equal(20f, sv.cameraDistance, 3);
            sv.camera.orthographic = false;
            sv.orthographic = false;

            // LookAt instant vs animated + negative size handling
            var rotB = Quaternion.Euler(35f, -60f, 0f);
            sv.LookAt(new Vector3(10f, 20f, 30f), rotB, 18f, false, true);
            Assert.Equal(new Vector3(10f, 20f, 30f), sv.pivot);
            Assert.Equal(18f, sv.size);
            Assert.False(sv.orthographic);

            sv.size = -12f;
            sv.LookAt(new Vector3(4f, 5f, 6f));
            Assert.Equal(12f, sv.size);

            sv.LookAt(Vector3.zero, Quaternion.identity, -15f, false, true);
            Assert.Equal(15f, sv.size);

            sv.LookAt(new Vector3(50f, 60f, 70f), rot, 40f, true, false);
            Assert.Equal(Vector3.zero, sv.pivot);
            Assert.Equal(new Vector3(50f, 60f, 70f), sv.m_Position.target);
            Assert.Equal(40f, sv.targetSize);
            Assert.True(sv.m_Ortho.target);

            // LookAtDirect + negative newSize
            sv.LookAtDirect(new Vector3(8f, -2f, 4f), rot, -22f);
            Assert.Equal(new Vector3(8f, -2f, 4f), sv.pivot);
            Assert.Equal(22f, sv.size);

            // Frame uses m_Ortho.value (false), not m_Ortho.target (true)
            sv.LookAt(Vector3.zero, Quaternion.identity, 10f, false, true);
            sv.LookAt(Vector3.zero, Quaternion.identity, 10f, true, false);
            Assert.True(sv.Frame(new Bounds(new Vector3(5f, 6f, 7f), new Vector3(4f, 6f, 8f)), true));
            Assert.False(sv.orthographic);
            Assert.Equal(new Vector3(5f, 6f, 7f), sv.pivot);
            Assert.Equal(Mathf.Sqrt(29f), sv.size, 4);

            Assert.True(sv.Frame(new Bounds(new Vector3(1f, 2f, 3f), Vector3.zero), true));
            Assert.Equal(10f, sv.size);

            var beforePivot = sv.pivot;
            var beforeSize = sv.size;
            Assert.False(sv.Frame(new Bounds(Vector3.zero, new Vector3(float.PositiveInfinity, 1f, 1f)), true));
            Assert.Equal(beforePivot, sv.pivot);
            Assert.Equal(beforeSize, sv.size);
            // Destroyed camera throws MissingReferenceException on cameraDistance and CalcCameraDist
            var svDestroyedCam = Track(ScriptableObject.CreateInstance<SceneView>());
            svDestroyedCam.orthographic = false;
            svDestroyedCam.OnDisable();
            Assert.Throws<MissingReferenceException>(() => { var d = svDestroyedCam.cameraDistance; });
            Assert.Throws<MissingReferenceException>(() => svDestroyedCam.CalcCameraDist());
            AssertNoNotImplementedLogs();
        }

        [Fact]
        public void SceneViewMoveToViewAlignViewAndAddCursorRect()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            var sv = Track(ScriptableObject.CreateInstance<SceneView>());
            sv.LookAt(new Vector3(3f, 4f, 5f), Quaternion.identity, 10f, false, true);

            var go1 = Track(new GameObject("Single"));
            go1.transform.position = new Vector3(10f, 20f, 30f);
            sv.MoveToView(go1.transform);
            Assert.Equal(new Vector3(3f, 4f, 5f), go1.transform.position);
            Assert.Throws<NullReferenceException>(() => sv.MoveToView(null));

            var goA = Track(new GameObject("SelA"));
            var goB = Track(new GameObject("SelB"));
            Tools.pivotMode = PivotMode.Center;
            goA.transform.position = new Vector3(2f, 0f, 0f);
            goB.transform.position = new Vector3(10f, 0f, 0f);
            Selection.objects = new Object[] { goB, goA };
            Assert.Equal(new Vector3(6f, 0f, 0f), Tools.handlePosition);
            sv.MoveToView();
            Assert.Equal(new Vector3(-1f, 4f, 5f), goA.transform.position);
            Assert.Equal(new Vector3(7f, 4f, 5f), goB.transform.position);

            Tools.pivotMode = PivotMode.Pivot;
            goA.transform.position = new Vector3(2f, 0f, 0f);
            goB.transform.position = new Vector3(10f, 0f, 0f);
            Selection.objects = new Object[] { goB, goA };
            Assert.Equal(new Vector3(10f, 0f, 0f), Tools.handlePosition);
            sv.MoveToView();
            Assert.Equal(new Vector3(-5f, 4f, 5f), goA.transform.position);
            Assert.Equal(new Vector3(3f, 4f, 5f), goB.transform.position);

            // MoveToView() fixes negative size and logs Stubs.Ignored on Renderer/RectTransform/Tool.Rect bounds in PivotMode.Center
            sv.LookAt(new Vector3(1f, 2f, 3f), Quaternion.identity, 10f, false, true);
            sv.size = -12f;
            go1.transform.position = Vector3.zero;
            Selection.objects = new Object[] { go1 };
            sv.MoveToView();
            Assert.Equal(12f, sv.size);
            Assert.Equal(new Vector3(1f, 2f, 51f), go1.transform.position);

            Stubs.Forget("UnityEditor.Tools.handlePosition(PivotMode.Center)");
            var goMesh = Track(new GameObject("WithRenderer"));
            goMesh.AddComponent<MeshRenderer>();
            Tools.pivotMode = PivotMode.Center;
            Selection.objects = new Object[] { goMesh };
            sv.MoveToView();
            Assert.Contains(m_Logs.Messages, m => m.Contains("UnityEditor.Tools.handlePosition(PivotMode.Center)", StringComparison.Ordinal));

            m_Logs.Messages.Clear();
            Stubs.Forget("UnityEditor.Tools.handlePosition(PivotMode.Center)");
            var goRect = Track(new GameObject("WithRectTransform", typeof(RectTransform)));
            Selection.objects = new Object[] { goRect };
            var rectPos = Tools.handlePosition;
            Assert.Equal(Vector3.zero, rectPos);
            Assert.Contains(m_Logs.Messages, m => m.Contains("RectTransform", StringComparison.Ordinal));

            m_Logs.Messages.Clear();
            Stubs.Forget("UnityEditor.Tools.handlePosition(PivotMode.Center)");
            var goParent = Track(new GameObject("ParentWithChild"));
            var goChild = Track(new GameObject("Child"));
            goChild.transform.SetParent(goParent.transform, false);
            goChild.transform.localPosition = new Vector3(4f, 0f, 0f);
            Selection.objects = new Object[] { goParent };
            var parentPos = Tools.handlePosition;
            Assert.Equal(Vector3.zero, parentPos);
            Assert.Contains(m_Logs.Messages, m => m.Contains("UnityEditor.Tools.handlePosition(PivotMode.Center)", StringComparison.Ordinal));

            m_Logs.Messages.Clear();
            Stubs.Forget("UnityEditor.Tools.handlePosition(PivotMode.Center)");
            var goCol = Track(new GameObject("WithCollider"));
            goCol.AddComponent<BoxCollider>();
            Selection.objects = new Object[] { goCol };
            var colPos = Tools.handlePosition;
            Assert.Equal(Vector3.zero, colPos);
            Assert.Contains(m_Logs.Messages, m => m.Contains("UnityEditor.Tools.handlePosition(PivotMode.Center)", StringComparison.Ordinal));

            // AlignViewToObject resets size to 10 (even before throwing on null) and uses CalcCameraDist() (0 in 3D ortho)
            var target = Track(new GameObject("Align"));
            target.transform.position = new Vector3(2f, 3f, 4f);
            target.transform.rotation = Quaternion.Euler(10f, 20f, 30f);
            sv.LookAt(Vector3.zero, Quaternion.identity, 25f, false, true);
            Assert.Throws<NullReferenceException>(() => sv.AlignViewToObject(null));
            Assert.Equal(10f, sv.size);
            sv.LookAt(Vector3.zero, Quaternion.identity, 25f, false, true);
            sv.AlignViewToObject(target.transform);
            Assert.Equal(10f, sv.size);
            Assert.Equal(2f, sv.cameraTargetPosition.x, 3);
            Assert.Equal(3f, sv.cameraTargetPosition.y, 3);
            Assert.Equal(4f, sv.cameraTargetPosition.z, 3);

            target.transform.rotation = Quaternion.identity;
            sv.in2DMode = false;
            sv.LookAt(Vector3.zero, Quaternion.identity, 10f, true, true);
            sv.AlignViewToObject(target.transform);
            Assert.Equal(new Vector3(2f, 3f, 4f), sv.m_Position.target);

            // AddCursorRect: throws outside OnGUI; logs Stubs.Ignored on Repaint and MouseMove; silent on MouseDown
            Assert.Throws<NullReferenceException>(() => SceneView.AddCursorRect(new Rect(0, 0, 10, 10), MouseCursor.Link));
            m_Logs.Messages.Clear();
            Stubs.Forget("UnityEditor.SceneView.AddCursorRect");
            RunInGui(new Event { type = EventType.MouseDown }, () => SceneView.AddCursorRect(new Rect(0, 0, 10, 10), MouseCursor.Link));
            Assert.DoesNotContain(m_Logs.Messages, m => m.Contains("UnityEditor.SceneView.AddCursorRect", StringComparison.Ordinal));
            RunInGui(new Event { type = EventType.Repaint }, () => SceneView.AddCursorRect(new Rect(0, 0, 10, 10), MouseCursor.Link));
            Assert.Contains(m_Logs.Messages, m => m.Contains("UnityEditor.SceneView.AddCursorRect", StringComparison.Ordinal));
            m_Logs.Messages.Clear();
            Stubs.Forget("UnityEditor.SceneView.AddCursorRect");
            RunInGui(new Event { type = EventType.MouseMove }, () => SceneView.AddCursorRect(new Rect(0, 0, 10, 10), MouseCursor.Link));
            Assert.Contains(m_Logs.Messages, m => m.Contains("UnityEditor.SceneView.AddCursorRect", StringComparison.Ordinal));
            AssertNoNotImplementedLogs();
        }

        [Fact]
        public void EditorWindowPlayModeViewAndInspectorHelpers()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            PlayModeView.RepaintAll();

            // FocusWindowIfItsOpen does NOT focus an unshown window, and DOES focus a shown window
            var shownPrior = Track(ScriptableObject.CreateInstance<TestModeWindow>());
            shownPrior.Show();
            Assert.Same(shownPrior, EditorWindow.focusedWindow);

            var w1 = EditorWindow.GetWindowDontShow<TestBackingScaleWindow>();
            Track(w1);
            Assert.NotNull(w1);
            Assert.True(EditorWindow.HasOpenInstances<TestBackingScaleWindow>());
            Assert.Equal(typeof(TestBackingScaleWindow).ToString(), w1.titleContent.text);
            Assert.Same(w1, EditorWindow.GetWindowDontShow<TestBackingScaleWindow>());
            EditorWindow.FocusWindowIfItsOpen<TestBackingScaleWindow>();
            Assert.Same(shownPrior, EditorWindow.focusedWindow);
            Assert.Same(w1, EditorWindow.GetWindow<TestBackingScaleWindow>(false, null, false));
            w1.Show();
            shownPrior.Focus();
            Assert.Same(shownPrior, EditorWindow.focusedWindow);
            EditorWindow.FocusWindowIfItsOpen<TestBackingScaleWindow>();
            Assert.Same(w1, EditorWindow.focusedWindow);
            shownPrior.Close();
            Assert.Throws<NullReferenceException>(() => EditorWindow.FocusWindowIfItsOpen(null));
            Assert.Same(w1.rootVisualElement, w1.baseRootVisualElement);

            w1.RepaintImmediately();
            w1.OnResized();
            w1.InvokeScaleChanged();
            Assert.Equal(1, w1.ScaleCalls);
            w1.DisableViewDataPersistence();
            Assert.Equal("rootVisualContainer", w1.rootVisualElement.viewDataKey);
            w1.ShowTooltip();
            w1.Close();
            Assert.False(EditorWindow.HasOpenInstances<TestBackingScaleWindow>());

            var wm = Track(ScriptableObject.CreateInstance<TestModeWindow>());
            wm.ShowWithMode(ShowMode.PopupMenu);
            Assert.True(EditorWindow.HasOpenInstances<TestModeWindow>());
            Assert.Same(wm, EditorWindow.focusedWindow);
            wm.Close();

            var wmUtil = Track(ScriptableObject.CreateInstance<TestModeWindow>());
            wmUtil.ShowUtility();
            Assert.Same(wmUtil, EditorWindow.focusedWindow);
            wmUtil.Close();

            var wmPop = Track(ScriptableObject.CreateInstance<TestModeWindow>());
            wmPop.ShowPopup();
            Assert.Same(wmPop, EditorWindow.focusedWindow);
            wmPop.Close();

            var wm2 = Track(ScriptableObject.CreateInstance<TestModeWindow>());
            wm2.ShowPopupWithMode(ShowMode.PopupMenu, false);
            Assert.True(EditorWindow.HasOpenInstances<TestModeWindow>());
            Assert.NotSame(wm2, EditorWindow.focusedWindow);
            wm2.Close();

            var wm3 = Track(ScriptableObject.CreateInstance<TestModeWindow>());
            wm3.ShowPopupWithMode(ShowMode.PopupMenu, true);
            Assert.Same(wm3, EditorWindow.focusedWindow);
            wm3.Close();

            var wmTip = Track(ScriptableObject.CreateInstance<TestModeWindow>());
            wmTip.ShowTooltip();
            Assert.NotSame(wmTip, EditorWindow.focusedWindow);
            wmTip.Close();

            Stubs.Forget("UnityEditor.EditorWindow.ShowWithMode (unmeasured ShowMode)");
            var wmUnmeasured = Track(ScriptableObject.CreateInstance<TestModeWindow>());
            wmUnmeasured.ShowWithMode(ShowMode.NoShadow);
            Assert.Contains(m_Logs.Messages, m => m.Contains("UnityEditor.EditorWindow.ShowWithMode (unmeasured ShowMode)", StringComparison.Ordinal));
            wmUnmeasured.Close();

            // InspectorWindow.isLocked & RefreshInspectors
            Selection.objects = Array.Empty<Object>();
            var emptyInsp = Track(ScriptableObject.CreateInstance<InspectorWindow>());
            emptyInsp.isLocked = true;
            Assert.False(emptyInsp.isLocked);
            Object.DestroyImmediate(emptyInsp, true);

            var selGo = Track(new GameObject("LockA"));
            var otherGo = Track(new GameObject("LockB"));
            Selection.activeGameObject = selGo;
            var insp = Track(ScriptableObject.CreateInstance<InspectorWindow>());
            Assert.False(insp.isLocked);
            insp.isLocked = true;
            Assert.True(insp.isLocked);
            Selection.activeGameObject = otherGo;
            var locked = new List<Object>();
            ActiveEditorTracker.sharedTracker.GetObjectsLockedByThisTracker(locked);
            Assert.Single(locked);
            Assert.Same(selGo, locked[0]);
            insp.isLocked = false;
            Assert.False(insp.isLocked);
            ActiveEditorTracker.sharedTracker.ClearDirty();
            Assert.False(ActiveEditorTracker.sharedTracker.isDirty);
            InspectorWindow.RefreshInspectors();
            Assert.True(ActiveEditorTracker.sharedTracker.isDirty);

            // Standalone ActiveEditorTracker lock/unlock with empty vs non-empty selection + isDirty + destroyed target
            var standalone = new ActiveEditorTracker();
            try
            {
                Selection.activeGameObject = null;
                standalone.isLocked = true;
                Assert.False(standalone.isLocked);
                Selection.activeGameObject = selGo;
                standalone.ClearDirty();
                standalone.isLocked = true;
                Assert.True(standalone.isLocked);
                Assert.False(standalone.isDirty);
                Selection.activeGameObject = otherGo;
                var stLocked = new List<Object>();
                standalone.GetObjectsLockedByThisTracker(stLocked);
                Assert.Single(stLocked);
                Assert.Same(selGo, stLocked[0]);
                standalone.ClearDirty();
                standalone.isLocked = false;
                Assert.False(standalone.isLocked);
                Assert.False(standalone.isDirty);

                var ephemeral = Track(new GameObject("EphemeralLocked"));
                Selection.activeGameObject = ephemeral;
                standalone.isLocked = true;
                Object.DestroyImmediate(ephemeral, true);
                standalone.GetObjectsLockedByThisTracker(stLocked);
                Assert.Single(stLocked);
                Assert.True(standalone.isLocked);
            }
            finally
            {
                standalone.Destroy();
            }
            AssertNoNotImplementedLogs();
        }

        [Fact]
        public void GuiStyleTooltipScreenOffsetAndLayoutControls()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);

            // GUIStyle.SetMouseTooltip
            GUI.tooltip = "";
            GUIStyle.SetMouseTooltip("tip1", new Rect(0, 0, 10, 10));
            Assert.Equal("tip1", GUI.tooltip);
            GUIStyle.SetMouseTooltip("", new Rect(0, 0, 10, 10));
            Assert.Equal("tip1", GUI.tooltip);
            GUIStyle.SetMouseTooltip(null, new Rect(0, 0, 10, 10));
            Assert.Equal("tip1", GUI.tooltip);

            // GUIUtility.s_EditorScreenPointOffset
            Assert.Equal(Vector2.zero, GUIUtility.s_EditorScreenPointOffset);
            RunInGui(new Event { type = EventType.MouseDown }, () =>
            {
                var before = GUIUtility.GUIToScreenPoint(new Vector2(10f, 20f));
                GUIUtility.s_EditorScreenPointOffset = new Vector2(15f, 25f);
                Assert.Equal(new Vector2(15f, 25f), GUIUtility.s_EditorScreenPointOffset);
                var after = GUIUtility.GUIToScreenPoint(new Vector2(10f, 20f));
                Assert.Equal(new Vector2(15f, 25f), after - before);
                Assert.Equal(new Vector2(10f, 20f), GUIUtility.ScreenToGUIPoint(after));
            });
            GUIUtility.ResetEditorScreenPointOffset();
            Assert.Equal(Vector2.zero, GUIUtility.s_EditorScreenPointOffset);

            // EditorGUI.IconButton: outside OnGUI throws ArgumentException; left/right MouseDown, MouseDrag, MouseUp
            var rect = new Rect(10f, 10f, 80f, 20f);
            var style = new GUIStyle { fixedWidth = 80f, fixedHeight = 20f };
            int id = 4242;
            Assert.Throws<ArgumentException>(() => EditorGUI.IconButton(id, rect, new GUIContent("G"), style));

            var downHitEv = new Event { type = EventType.MouseDown, button = 0, mousePosition = rect.center };
            RunInGui(downHitEv, () =>
            {
                Assert.True(EditorGUI.IconButton(id, rect, new GUIContent("G"), style));
                Assert.Equal(id, GUIUtility.hotControl);
                Assert.Equal(EventType.Used, downHitEv.type);
            });
            var upHitEv = new Event { type = EventType.MouseUp, button = 0, mousePosition = rect.center };
            RunInGui(upHitEv, () =>
            {
                Assert.True(EditorGUI.IconButton(id, rect, new GUIContent("G"), style));
                Assert.Equal(0, GUIUtility.hotControl);
            });
            var upNoDownEv = new Event { type = EventType.MouseUp, button = 0, mousePosition = rect.center };
            RunInGui(upNoDownEv, () =>
            {
                Assert.False(EditorGUI.IconButton(id, rect, new GUIContent("G"), style));
            });

            // Non-left mouse button MouseDown also activates IconButton (matches Unity InternalEditorGUI.cs)
            var rightDownEv = new Event { type = EventType.MouseDown, button = 1, mousePosition = rect.center };
            RunInGui(rightDownEv, () =>
            {
                Assert.True(EditorGUI.IconButton(id, rect, new GUIContent("G"), style));
                Assert.Equal(id, GUIUtility.hotControl);
                Assert.Equal(EventType.Used, rightDownEv.type);
            });
            GUIUtility.hotControl = 0;

            // MouseDrag inside rect claims hotControl, consumes event, and returns true; outside returns false
            var dragHitEv = new Event { type = EventType.MouseDrag, button = 0, mousePosition = rect.center };
            RunInGui(dragHitEv, () =>
            {
                Assert.True(EditorGUI.IconButton(id, rect, new GUIContent("G"), style));
                Assert.Equal(id, GUIUtility.hotControl);
                Assert.Equal(EventType.Used, dragHitEv.type);
            });
            GUIUtility.hotControl = 0;
            var dragMissEv = new Event { type = EventType.MouseDrag, button = 0, mousePosition = new Vector2(1f, 1f) };
            RunInGui(dragMissEv, () =>
            {
                Assert.False(EditorGUI.IconButton(id, rect, new GUIContent("G"), style));
                Assert.Equal(0, GUIUtility.hotControl);
                Assert.Equal(EventType.MouseDrag, dragMissEv.type);
            });

            // EditorGUILayout.PowerSlider, DelayedFloatField(SerializedProperty), and IconButton inside OnGUI
            var data = Track(ScriptableObject.CreateInstance<TestFloatData>());
            var so = new SerializedObject(data);
            var prop = so.FindProperty("amount");
            Assert.Throws<NullReferenceException>(() => EditorGUILayout.DelayedFloatField(prop));
            Assert.Throws<ArgumentException>(() => EditorGUILayout.PowerSlider("P", 1f, 0f, 10f, 2f));

            RunInGui(new Event { type = EventType.Layout }, () =>
            {
                EditorGUILayout.PowerSlider("Pow", 2.5f, 0f, 10f, 2f);
                EditorGUILayout.PowerSlider(new GUIContent("PowC"), 4.25f, 0f, 10f, 3f);
                EditorGUILayout.DelayedFloatField(prop);
                EditorGUILayout.DelayedFloatField(prop, new GUIContent("Amt"));
            });
            RunInGui(new Event { type = EventType.MouseDown, button = 0, mousePosition = new Vector2(500f, 500f) }, () =>
            {
                Assert.Equal(2.5f, EditorGUILayout.PowerSlider("Pow", 2.5f, 0f, 10f, 2f));
                Assert.Equal(4.25f, EditorGUILayout.PowerSlider(new GUIContent("PowC"), 4.25f, 0f, 10f, 3f));
                EditorGUILayout.DelayedFloatField(prop);
                Assert.True(EditorGUILayout.s_LastRect.height > 0f);
                EditorGUILayout.DelayedFloatField(prop, new GUIContent("Amt"));
                Assert.True(EditorGUILayout.s_LastRect.height > 0f);
                Assert.Equal(3.25f, prop.floatValue);
            });
            // Click-through test for EditorGUILayout.IconButton
            GUIUtility.hotControl = 0;
            Rect layoutIconRect = Rect.zero;
            RunInGui(new Event { type = EventType.Layout }, () =>
            {
                EditorGUILayout.IconButton(9991, new GUIContent("L"), style, GUILayout.Width(80f), GUILayout.Height(20f));
            });
            RunInGui(new Event { type = EventType.Repaint }, () =>
            {
                EditorGUILayout.IconButton(9991, new GUIContent("L"), style, GUILayout.Width(80f), GUILayout.Height(20f));
                layoutIconRect = EditorGUILayout.s_LastRect;
            });
            Assert.True(layoutIconRect.width > 0f && layoutIconRect.height > 0f);
            RunInGui(new Event { type = EventType.MouseDown, button = 0, mousePosition = layoutIconRect.center }, () =>
            {
                Assert.True(EditorGUILayout.IconButton(9991, new GUIContent("L"), style, GUILayout.Width(80f), GUILayout.Height(20f)));
                Assert.Equal(9991, GUIUtility.hotControl);
            });
            RunInGui(new Event { type = EventType.MouseUp, button = 0, mousePosition = layoutIconRect.center }, () =>
            {
                Assert.True(EditorGUILayout.IconButton(9991, new GUIContent("L"), style, GUILayout.Width(80f), GUILayout.Height(20f)));
                Assert.Equal(0, GUIUtility.hotControl);
            });
            AssertNoNotImplementedLogs();
        }

        [Fact]
        public void UnmeasuredReleaseFamily_LogsStubsNotImplementedForAllNewMembers()
        {
            using var _ = TestRelease.Pin(TestRelease.Unmeasured);
            var keys = new[]
            {
                "UnityEditor.SceneView.camera",
                "UnityEditor.SceneView.selectedOutlineColor",
                "UnityEditor.SceneView.isUsingSceneFiltering",
                "UnityEditor.SceneView.SetSceneViewFiltering",
                "UnityEditor.SceneView.onValidateCameraMode",
                "UnityEditor.SceneView.IsCameraDrawModeEnabled",
                "UnityEditor.SceneView.CalcCameraDist",
                "UnityEditor.SceneView.FixNegativeSize",
                "UnityEditor.SceneView.LookAt",
                "UnityEditor.SceneView.LookAtDirect",
                "UnityEditor.SceneView.Frame",
                "UnityEditor.SceneView.MoveToView",
                "UnityEditor.SceneView.AlignViewToObject",
                "UnityEditor.SceneView.AddCursorRect",
                "UnityEditor.SceneView.OnDisable",
                "UnityEditor.SceneView.OnDestroy",
                "UnityEditor.SceneView.OnLostFocus",
                "UnityEditor.SceneView.GetLastActiveSceneViewCamera",
                "UnityEditor.PlayModeView.RepaintAll",
                "UnityEditor.EditorWindow.baseRootVisualElement",
                "UnityEditor.EditorWindow.GetWindowDontShow",
                "UnityEditor.EditorWindow.ShowWithMode",
                "UnityEditor.EditorWindow.ShowPopupWithMode",
                "UnityEditor.EditorWindow.ShowTooltip",
                "UnityEditor.EditorWindow.DisableViewDataPersistence",
                "UnityEditor.EditorWindow.OnResized",
                "UnityEditor.EditorWindow.OnBackingScaleFactorChanged",
                "UnityEditor.EditorWindow.RepaintImmediately",
                "UnityEditor.InspectorWindow.isLocked",
                "UnityEditor.InspectorWindow.RefreshInspectors",
                "UnityEditor.ActiveEditorTracker.isLocked",
                "UnityEditor.ActiveEditorTracker.GetObjectsLockedByThisTracker",
                "UnityEngine.GUIStyle.SetMouseTooltip",
                "UnityEngine.GUIUtility.s_EditorScreenPointOffset",
                "UnityEditor.EditorGUILayout.PowerSlider",
                "UnityEditor.EditorGUI.IconButton",
                "UnityEditor.EditorGUILayout.IconButton",
                "UnityEditor.EditorGUILayout.DelayedFloatField",
            };
            foreach (var k in keys) Stubs.Forget(k);
            m_Logs.Messages.Clear();

            var sv = Track(ScriptableObject.CreateInstance<SceneView>());
            Assert.Null(sv.camera);
            Assert.Equal(default, SceneView.selectedOutlineColor);
            Assert.False(sv.isUsingSceneFiltering);
            sv.SetSceneViewFiltering(true);
            Func<SceneView.CameraMode, bool> fn = _ => true;
            sv.onValidateCameraMode += fn;
            sv.onValidateCameraMode -= fn;
            Assert.False(sv.IsCameraDrawModeEnabled(default));
            Assert.Equal(0f, sv.CalcCameraDist());
            sv.FixNegativeSize();
            sv.LookAt(Vector3.zero);
            sv.LookAtDirect(Vector3.zero, Quaternion.identity);
            Assert.False(sv.Frame(new Bounds()));
            sv.MoveToView();
            sv.AlignViewToObject(null);
            SceneView.AddCursorRect(Rect.zero, MouseCursor.Arrow);
            sv.OnDisable();
            sv.OnDestroy();
            sv.OnLostFocus();
            Assert.Null(SceneView.GetLastActiveSceneViewCamera());

            PlayModeView.RepaintAll();

            var w = Track(ScriptableObject.CreateInstance<TestBackingScaleWindow>());
            Assert.Null(w.baseRootVisualElement);
            Assert.Null(EditorWindow.GetWindowDontShow<TestBackingScaleWindow>());
            w.ShowWithMode(ShowMode.PopupMenu);
            w.ShowPopupWithMode(ShowMode.PopupMenu, false);
            w.ShowTooltip();
            w.DisableViewDataPersistence();
            w.OnResized();
            w.InvokeScaleChanged();
            w.RepaintImmediately();

            var insp = Track(ScriptableObject.CreateInstance<InspectorWindow>());
            Assert.False(insp.isLocked);
            InspectorWindow.RefreshInspectors();
            var tracker = new ActiveEditorTracker();
            Assert.False(tracker.isLocked);
            tracker.GetObjectsLockedByThisTracker(new List<Object>());

            GUIStyle.SetMouseTooltip("x", Rect.zero);
            Assert.Equal(Vector2.zero, GUIUtility.s_EditorScreenPointOffset);
            Assert.Equal(0f, EditorGUILayout.PowerSlider("P", 1f, 0f, 10f, 2f));
            Assert.False(EditorGUI.IconButton(1, Rect.zero, GUIContent.none, GUIStyle.none));
            Assert.False(EditorGUILayout.IconButton(1, GUIContent.none, GUIStyle.none));
            EditorGUILayout.DelayedFloatField((SerializedProperty)null);

            foreach (var k in keys)
                Assert.Contains(m_Logs.Messages, m => m.Contains(k, StringComparison.Ordinal));

            // Unmeasured family preserves legacy Tools.handlePosition(PivotMode.Center) fallback with Stubs.Ignored
            Stubs.Forget("UnityEditor.Tools.handlePosition(PivotMode.Center)");
            var uA = Track(new GameObject("UnmA"));
            var uB = Track(new GameObject("UnmB"));
            uA.transform.position = new Vector3(2f, 0f, 0f);
            uB.transform.position = new Vector3(10f, 0f, 0f);
            Tools.pivotMode = PivotMode.Center;
            Selection.objects = new Object[] { uB, uA };
            Assert.Equal(new Vector3(10f, 0f, 0f), Tools.handlePosition);
            Assert.Contains(m_Logs.Messages, m => m.Contains("UnityEditor.Tools.handlePosition(PivotMode.Center)", StringComparison.Ordinal));
        }

        static bool HasPostProcessingEnabledForSceneCamera(Camera camera)
        {
            if (camera == null || camera.cameraType != CameraType.SceneView) return true;
            for (int i = 0; i < SceneView.sceneViews.Count; i++)
            {
                if (SceneView.sceneViews[i] is SceneView sv
                    && sv.camera == camera
                    && sv.sceneViewState.imageEffectsEnabled
                    && sv.cameraMode.drawMode != DrawCameraMode.Wireframe)
                    return true;
            }
            return false;
        }

        static bool HasFogEnabledForSceneCamera(Camera camera)
        {
            if (camera == null || camera.cameraType != CameraType.SceneView) return true;
            for (int i = 0; i < SceneView.sceneViews.Count; i++)
            {
                if (SceneView.sceneViews[i] is SceneView sv
                    && sv.camera == camera
                    && sv.sceneViewState.fogEnabled)
                    return true;
            }
            return false;
        }

        [Fact]
        public void EditModeViewBackingSceneView_EnablesPostProcessingAndFogAndRespectsWireframeAndFxControls()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            int prevShading = EditModeView.ShadingMode;
            bool prevSkybox = EditModeView.ShowSkybox;
            bool prevPost = EditModeView.ShowPostProcessing;
            bool prevLighting = EditModeView.SceneLighting;
            bool prev2D = EditModeView.Is2DMode;
            var prevBehaviorMode = EditorSettings.defaultBehaviorMode;
            var prevTool = Tools.current;
            EditModeView.DisposeBackingSceneView();
            try
            {
                var cam = EditModeView.EnsureCamera();
                Assert.Equal(CameraType.SceneView, cam.cameraType);

                // Negative control before sync: no backing SceneView registered yet, so URP's
                // SceneView post-process/fog scan sees no matching SceneView.
                Assert.False(HasPostProcessingEnabledForSceneCamera(cam));
                Assert.False(HasFogEnabledForSceneCamera(cam));

                // In 2D default projects, lazily creating the backing SceneView must NOT mutate
                // Tools.current (e.g. from Tool.Move to Tool.Rect).
                EditorSettings.defaultBehaviorMode = EditorBehaviorMode.Mode2D;
                Tools.current = Tool.Move;

                // Syncing registers a backing SceneView bound to EditModeView's camera with
                // default FX enabled (post-processing, fog, skybox) and Textured draw mode.
                EditModeView.ShadingMode = 0;
                EditModeView.ShowPostProcessing = true;
                EditModeView.ShowSkybox = true;
                EditModeView.SceneLighting = true;
                var sv = EditModeView.SyncBackingSceneView(cam);
                Assert.NotNull(sv);
                Assert.Equal(Tool.Move, Tools.current);
                Assert.Same(cam, sv.camera);
                Assert.True(SceneView.sceneViews.Contains(sv));
                Assert.True(HasPostProcessingEnabledForSceneCamera(cam));
                Assert.True(HasFogEnabledForSceneCamera(cam));
                Assert.True(sv.sceneViewState.skyboxEnabled);
                Assert.Equal(DrawCameraMode.Textured, sv.cameraMode.drawMode);
                Assert.True(sv.sceneLighting);

                // Domain reload cleanup (EditStartupDomainReload.ClearDomainState) disposes the
                // backing SceneView so instance event subscribers cannot pin an unloaded ALC,
                // while keeping EditModeView's camera alive for clean recreation on next sync.
                int lightingCallbacks = 0;
                sv.sceneLightingChanged += _ => lightingCallbacks++;
                EditStartupDomainReload.ClearDomainState(null);
                Assert.Null(EditModeView.BackingSceneView);
                Assert.False(SceneView.sceneViews.Contains(sv));
                Assert.False(cam.m_Destroyed);
                sv = EditModeView.SyncBackingSceneView(cam);
                Assert.NotNull(sv);
                Assert.Same(cam, sv.camera);
                Assert.True(HasPostProcessingEnabledForSceneCamera(cam));
                sv.sceneLighting = false;
                Assert.Equal(0, lightingCallbacks);
                sv.sceneLighting = true;

                // Wireframe shading mode must disable post-processing (matches CoreUtils.ArePostProcessesEnabled).
                EditModeView.ShadingMode = 1;
                Assert.Equal(DrawCameraMode.Wireframe, sv.cameraMode.drawMode);
                Assert.False(HasPostProcessingEnabledForSceneCamera(cam));

                // Shaded Wireframe re-enables post-processing.
                EditModeView.ShadingMode = 2;
                Assert.Equal(DrawCameraMode.TexturedWire, sv.cameraMode.drawMode);
                Assert.True(HasPostProcessingEnabledForSceneCamera(cam));

                // Disabling ShowPostProcessing disables imageEffectsEnabled without disabling fog.
                EditModeView.ShowPostProcessing = false;
                Assert.False(HasPostProcessingEnabledForSceneCamera(cam));
                Assert.True(HasFogEnabledForSceneCamera(cam));
                EditModeView.ShowPostProcessing = true;
                Assert.True(HasPostProcessingEnabledForSceneCamera(cam));

                // Editor script toggling sceneViewState.fxEnabled = false must survive subsequent frame syncs.
                sv.sceneViewState.fxEnabled = false;
                Assert.False(HasPostProcessingEnabledForSceneCamera(cam));
                Assert.False(HasFogEnabledForSceneCamera(cam));
                EditModeView.SyncBackingSceneView(cam);
                Assert.False(sv.sceneViewState.fxEnabled);
                Assert.False(HasPostProcessingEnabledForSceneCamera(cam));
                sv.sceneViewState.fxEnabled = true;

                // SceneLighting and currentDrawingSceneView push/pop round-trip.
                EditModeView.SceneLighting = false;
                Assert.False(sv.sceneLighting);
                var prevDrawing = SceneView.SetCurrentDrawingSceneView(sv);
                Assert.Same(sv, SceneView.currentDrawingSceneView);
                SceneView.SetCurrentDrawingSceneView(prevDrawing);
                Assert.Same(prevDrawing, SceneView.currentDrawingSceneView);

                // Disposing the backing SceneView unregisters it without destroying EditModeView's camera.
                EditModeView.DisposeBackingSceneView();
                Assert.False(SceneView.sceneViews.Contains(sv));
                Assert.False(cam.m_Destroyed);
                Assert.False(HasPostProcessingEnabledForSceneCamera(cam));

                // Unmeasured release control: returns null without logging NotImplemented.
                using (TestRelease.Pin(TestRelease.Unmeasured))
                {
                    Assert.Null(EditModeView.SyncBackingSceneView(cam));
                }
                AssertNoNotImplementedLogs();
            }
            finally
            {
                EditModeView.DisposeBackingSceneView();
                EditModeView.ShadingMode = prevShading;
                EditModeView.ShowSkybox = prevSkybox;
                EditModeView.ShowPostProcessing = prevPost;
                EditModeView.SceneLighting = prevLighting;
                EditModeView.Is2DMode = prev2D;
                EditorSettings.defaultBehaviorMode = prevBehaviorMode;
                Tools.current = prevTool;
            }
        }
    }
}
