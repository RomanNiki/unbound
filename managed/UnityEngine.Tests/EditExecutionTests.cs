using System;
using System.Collections.Generic;
using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    public abstract class EditCounterBase : MonoBehaviour
    {
        public readonly List<string> Calls = new List<string>();
        protected void Awake() => Calls.Add("Awake");
        protected void OnEnable() => Calls.Add("OnEnable");
        protected void Update() => Calls.Add("Update");
        protected void OnDisable() => Calls.Add("OnDisable");
    }
    [ExecuteInEditMode] public abstract class InheritedEditBase<T> : EditCounterBase { }
    public class InheritedEditCounter : InheritedEditBase<InheritedEditCounter> { }
    [ExecuteAlways] public abstract class InheritedAlwaysBase : EditCounterBase { }
    public class InheritedAlwaysCounter : InheritedAlwaysBase { }
    public class PlainEditCounter : EditCounterBase { }

    [ExecuteAlways]
    public class AlwaysLateUpdateCounter : MonoBehaviour
    {
        public readonly List<string> Calls = new List<string>();
        void Awake() => Calls.Add("Awake");
        void OnEnable() => Calls.Add("OnEnable");
        void Update() => Calls.Add("Update");
        void LateUpdate() => Calls.Add("LateUpdate");
    }

    [Collection("Frames")]
    public class EditExecutionTests
    {
        [Theory]
        [InlineData(typeof(InheritedEditCounter))]
        [InlineData(typeof(InheritedAlwaysCounter))]
        public void InheritedAttributesDispatchEditMessagesAndQueuedUpdates(Type type)
        {
            bool playing = EditorSession.IsPlaying;
            EditorSession.IsPlaying = false;
            GameObject go = null;
            try
            {
                go = new GameObject("edit execution");
                var counter = (EditCounterBase)go.AddComponent(type);
                Assert.Equal(new[] { "Awake", "OnEnable" }, counter.Calls);
                EditorSession.RunQueuedEditModeUpdate();
                counter.Calls.Clear();
                UnityEditor.EditorApplication.QueuePlayerLoopUpdate();
                UnityEditor.EditorApplication.QueuePlayerLoopUpdate();
                EditorSession.RunQueuedEditModeUpdate();
                Assert.Equal(new[] { "Update" }, counter.Calls);
                EditorSession.RunQueuedEditModeUpdate();
                Assert.Single(counter.Calls);
                counter.enabled = false;
                Assert.Equal("OnDisable", counter.Calls[1]);
            }
            finally
            {
                if (go != null) Object.DestroyImmediate(go);
                EditorSession.IsPlaying = playing;
            }
        }

        [Fact]
        public void PlainScriptsStayAsleepUntilActivePlayActivation()
        {
            bool playing = EditorSession.IsPlaying;
            EditorSession.IsPlaying = false;
            var go = new GameObject("plain execution");
            try
            {
                var counter = go.AddComponent<PlainEditCounter>();
                UnityEditor.EditorApplication.QueuePlayerLoopUpdate();
                EditorSession.RunQueuedEditModeUpdate();
                Assert.Empty(counter.Calls);
                EditorSession.IsPlaying = true;
                Lifecycle.Activate(new List<Component> { counter });
                Lifecycle.RunUpdate();
                Assert.Equal(new[] { "Awake", "OnEnable", "Update" }, counter.Calls);
                Lifecycle.Activate(new List<Component> { counter });
                Assert.Equal(3, counter.Calls.Count);
            }
            finally
            {
                Object.DestroyImmediate(go);
                EditorSession.IsPlaying = playing;
            }
        }

        [Fact]
        public void RegistrationRefreshKeepsDormantStartupScriptsAsleep()
        {
            bool playing = EditorSession.IsPlaying;
            EditorSession.IsPlaying = false;
            var go = new GameObject("dormant startup");
            try
            {
                var counter = go.AddComponent<PlainEditCounter>();
                EditorSession.IsPlaying = true;
                Object.DontDestroyOnLoad(go);
                Lifecycle.RefreshRegistrations();
                Lifecycle.RunPendingStarts();
                Lifecycle.RunUpdate();
                Assert.Empty(counter.Calls);
                Assert.False(counter.didAwake);
                Assert.False(counter.didStart);

                // A real enable transition still awakens and registers the script.
                counter.enabled = false;
                counter.enabled = true;
                Lifecycle.RefreshRegistrations();
                Lifecycle.RunUpdate();
                Assert.Equal(new[] { "Awake", "OnEnable", "Update" }, counter.Calls);
                Assert.True(counter.didAwake);
                Assert.True(counter.didStart);
            }
            finally
            {
                Object.DestroyImmediate(go);
                EditorSession.IsPlaying = playing;
            }
        }

        [Fact]
        public void EditModeDirtyAndSceneViewRepaintQueueUpdateAndLateUpdateOnce()
        {
            bool playing = EditorSession.IsPlaying;
            bool interactive = EditorSession.InteractiveEditMode;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = false;
            GameObject alwaysGo = null;
            GameObject plainGo = null;
            try
            {
                // Drain any pending Edit-mode update queued by prior tests.
                EditorSession.RunQueuedEditModeUpdate();

                alwaysGo = new GameObject("always late update");
                var always = alwaysGo.AddComponent<AlwaysLateUpdateCounter>();
                plainGo = new GameObject("plain control");
                var plain = plainGo.AddComponent<PlainEditCounter>();
                Assert.Equal(new[] { "Awake", "OnEnable" }, always.Calls);
                Assert.Empty(plain.Calls);
                always.Calls.Clear();

                // Control: without a scene change or repaint, no Update/LateUpdate runs.
                EditorSession.RunQueuedEditModeUpdate();
                Assert.Empty(always.Calls);

                // Marking a scene dirty queues a single Edit-mode Update + LateUpdate pass.
                Assert.True(UnityEditor.SceneManagement.EditorSceneManager.MarkSceneDirty(alwaysGo.scene));
                EditorSession.RunQueuedEditModeUpdate();
                Assert.Equal(new[] { "Update", "LateUpdate" }, always.Calls);
                Assert.Empty(plain.Calls);

                // Control: subsequent idle frame does not re-run.
                EditorSession.RunQueuedEditModeUpdate();
                Assert.Equal(2, always.Calls.Count);

                // SceneView.RepaintAll also queues an Edit-mode Update + LateUpdate pass.
                always.Calls.Clear();
                UnityEditor.SceneView.RepaintAll();
                EditorSession.RunQueuedEditModeUpdate();
                Assert.Equal(new[] { "Update", "LateUpdate" }, always.Calls);
                Assert.Empty(plain.Calls);
            }
            finally
            {
                if (alwaysGo != null) Object.DestroyImmediate(alwaysGo);
                if (plainGo != null) Object.DestroyImmediate(plainGo);
                EditorSession.RunQueuedEditModeUpdate();
                EditorSession.InteractiveEditMode = interactive;
                EditorSession.IsPlaying = playing;
            }
        }

        [Fact]
        public void EditModeSceneOpenQueuesInitialUpdateAndLateUpdate()
        {
            bool playing = EditorSession.IsPlaying;
            bool interactive = EditorSession.InteractiveEditMode;
            string prevProjectPath = ProjectInfo.ProjectPath;
            var prevReader = SceneLoader.DocumentReader;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = false;
            string tempProject = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unbound-edit-open-" + Guid.NewGuid().ToString("N"));
            string relScene = "Assets/Scenes/TestEditOpen.unity";
            GameObject go = null;
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(tempProject, "Assets", "Scenes"));
                System.IO.File.WriteAllText(System.IO.Path.Combine(tempProject, relScene), "%YAML 1.1\n");
                ProjectInfo.ProjectPath = tempProject;
                SceneLoader.DocumentReader = _ => new List<Unbound.Runtime.YDocument>();

                // Drain any prior queued update before opening the scene.
                EditorSession.RunQueuedEditModeUpdate();

                go = new GameObject("always across open");
                Object.DontDestroyOnLoad(go);
                var always = go.AddComponent<AlwaysLateUpdateCounter>();
                always.Calls.Clear();

                // Opening a scene in Edit mode queues an Edit-mode update pass so
                // [ExecuteAlways]/[ExecuteInEditMode] components run LateUpdate before rendering.
                UnityEditor.SceneManagement.EditorSceneManager.OpenScene(
                    relScene,
                    UnityEditor.SceneManagement.OpenSceneMode.Single);
                EditorSession.RunQueuedEditModeUpdate();
                Assert.Equal(new[] { "Update", "LateUpdate" }, always.Calls);

                // Control: next idle frame does not re-run without another scene change.
                EditorSession.RunQueuedEditModeUpdate();
                Assert.Equal(2, always.Calls.Count);
            }
            finally
            {
                if (go != null) Object.DestroyImmediate(go);
                SceneRegistry.ResetToUntitled();
                EditorSession.RunQueuedEditModeUpdate();
                SceneLoader.DocumentReader = prevReader;
                ProjectInfo.ProjectPath = prevProjectPath;
                EditorSession.InteractiveEditMode = interactive;
                EditorSession.IsPlaying = playing;
                try { System.IO.Directory.Delete(tempProject, true); } catch { }
            }
        }

        [Fact]
        public void InteractiveEditModeAlwaysRefreshControlsPerFrameUpdates()
        {
            bool playing = EditorSession.IsPlaying;
            bool interactive = EditorSession.InteractiveEditMode;
            bool prevEffects = Unbound.Editor.EditModeView.EffectsEnabled;
            bool prevAlwaysRefresh = Unbound.Editor.EditModeView.ShowAnimatedMaterials;
            EditorSession.IsPlaying = false;
            EditorSession.InteractiveEditMode = true;
            Unbound.Editor.EditModeView.EffectsEnabled = true;
            GameObject go = null;
            try
            {
                EditorSession.RunQueuedEditModeUpdate();
                go = new GameObject("interactive always");
                var always = go.AddComponent<AlwaysLateUpdateCounter>();
                always.Calls.Clear();

                // With Always Refresh enabled, interactive Edit-mode frames tick Update + LateUpdate.
                Unbound.Editor.EditModeView.ShowAnimatedMaterials = true;
                PlayerLoopDriver.RunEditModeScriptUpdate();
                Assert.Equal(new[] { "Update", "LateUpdate" }, always.Calls);

                // Control: disabling Always Refresh stops per-frame updates on idle Edit-mode frames.
                always.Calls.Clear();
                Unbound.Editor.EditModeView.ShowAnimatedMaterials = false;
                PlayerLoopDriver.RunEditModeScriptUpdate();
                Assert.Empty(always.Calls);

                // Explicit QueuePlayerLoopUpdate still runs once when Always Refresh is disabled.
                UnityEditor.EditorApplication.QueuePlayerLoopUpdate();
                PlayerLoopDriver.RunEditModeScriptUpdate();
                Assert.Equal(new[] { "Update", "LateUpdate" }, always.Calls);
            }
            finally
            {
                if (go != null) Object.DestroyImmediate(go);
                Unbound.Editor.EditModeView.ShowAnimatedMaterials = prevAlwaysRefresh;
                Unbound.Editor.EditModeView.EffectsEnabled = prevEffects;
                EditorSession.RunQueuedEditModeUpdate();
                EditorSession.InteractiveEditMode = interactive;
                EditorSession.IsPlaying = playing;
            }
        }
    }
}
