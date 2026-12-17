using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine.Events;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public sealed class EditorPlayModeApiTests
    {
        [Theory]
        [InlineData(TestRelease.Measured, true)]
        [InlineData(TestRelease.Unmeasured, false)]
        public void EditModeNotifiesForPauseChangesOnlyInTheMeasuredFamily(string release, bool notified)
        {
            using var pin = TestRelease.Pin(release);
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasPaused = EditorApplication.isPaused;
            var events = new List<(PauseState State, bool Paused, bool Playing)>();
            void Record(PauseState state) => events.Add((state, EditorApplication.isPaused, EditorApplication.isPlaying));
            try
            {
                EditorSession.IsPlaying = false;
                EditorApplication.isPaused = false;
                EditorApplication.pauseStateChanged += Record;

                EditorApplication.isPaused = true;
                Assert.True(EditorApplication.isPaused);
                EditorApplication.isPaused = true;
                EditorApplication.isPaused = false;
                Assert.False(EditorApplication.isPaused);

                if (notified)
                    Assert.Equal(new[] { (PauseState.Paused, true, false), (PauseState.Unpaused, false, false) }, events);
                else
                    Assert.Empty(events);
            }
            finally
            {
                EditorApplication.pauseStateChanged -= Record;
                EditorApplication.isPaused = wasPaused;
                EditorSession.IsPlaying = wasPlaying;
            }
        }

        [Fact]
        public void TypeNamesUseTheWholeMeasuredTableAndRejectAnotherFamily()
        {
            string release = ProjectInfo.UnityVersion;
            try
            {
                ProjectInfo.UnityVersion = "6000.0.71f1";
                foreach (var entry in ClassCoverage.UnityTable(ProjectInfo.UnityVersion, exact: true))
                {
                    var type = UnityEditor.UnityType.FindTypeByName(entry.Value.Name);
                    Assert.Equal(entry.Key, type.persistentTypeID);
                    Assert.Equal(entry.Value.Name, type.name);
                    Assert.Same(type, UnityEditor.UnityType.FindTypeByName(entry.Value.Name));
                }
                Assert.Null(UnityEditor.UnityType.FindTypeByName("gameobject"));
                Assert.Equal("key", Assert.Throws<ArgumentNullException>(() => UnityEditor.UnityType.FindTypeByName(null)).ParamName);
                int gameObject = UnityEditor.UnityType.FindTypeByName("GameObject").persistentTypeID;
                // Another patch of the family answers from the same measured table.
                ProjectInfo.UnityVersion = "6000.0.67f1";
                Assert.Equal(gameObject, UnityEditor.UnityType.FindTypeByName("GameObject").persistentTypeID);
                // Another family has no measured table.
                ProjectInfo.UnityVersion = "6000.1.0f1";
                Assert.Null(ClassCoverage.UnityTable(ProjectInfo.UnityVersion));
                Assert.Throws<NotSupportedException>(() => UnityEditor.UnityType.FindTypeByName("GameObject"));
            }
            finally { ProjectInfo.UnityVersion = release; }
        }

        static int s_MenuCalls;
        const string MenuPath = "Tools/Unbound managed menu control";
        [MenuItem(MenuPath + " _g")]
        static void MenuControl() { s_MenuCalls++; }

        [Fact]
        public void MenuDiscoveryAndTypeCacheFollowChangesToTheCurrentAssemblyList()
        {
            using var engine = MainThreadCheck.Engine();
            var assemblies = (List<Assembly>)typeof(GameDomain).GetField("s_Assemblies", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
            var generation = typeof(GameDomain).GetField("s_Generation", BindingFlags.Static | BindingFlags.NonPublic);
            var original = assemblies.ToArray();
            int oldGeneration = (int)generation.GetValue(null);
            try
            {
                assemblies.Clear();
                generation.SetValue(null, oldGeneration + 1);
                Assert.False(Menu.GetChecked(MenuPath));
                Assert.DoesNotContain(TypeCache.GetMethodsWithAttribute<MenuItem>(), method => method.DeclaringType == typeof(EditorPlayModeApiTests));
                assemblies.Add(typeof(EditorPlayModeApiTests).Assembly);
                Menu.SetChecked(MenuPath, true);
                Assert.True(Menu.GetChecked(MenuPath));
                int before = s_MenuCalls;
                Assert.True(EditorApplication.ExecuteMenuItem(MenuPath));
                Assert.Equal(before + 1, s_MenuCalls);
                // Replace the assembly without changing the count or list identity.
                assemblies[0] = typeof(string).Assembly;
                generation.SetValue(null, oldGeneration + 2);
                Assert.False(Menu.GetChecked(MenuPath));
                Assert.DoesNotContain(TypeCache.GetMethodsWithAttribute<MenuItem>(), method => method.DeclaringType == typeof(EditorPlayModeApiTests));
            }
            finally
            {
                assemblies.Clear(); assemblies.AddRange(original);
                generation.SetValue(null, oldGeneration);
            }
        }

        [Fact]
        public void NullRemovalValidatesBeforeVisitingAnEmptyEventAcrossArities()
        {
            Assert.Throws<NullReferenceException>(() => new UnityEvent().RemoveListener(null));
            Assert.Throws<NullReferenceException>(() => new UnityEvent<string, int>().RemoveListener(null));
        }

        [Fact]
        public void IdleEditorSubscriptionsKeepMultiplicityAndSupportRemoval()
        {
            Action callback = () => { };
            var field = typeof(Lightmapping).GetField("bakeCompleted", BindingFlags.Static | BindingFlags.NonPublic);
            var before = (Delegate)field.GetValue(null);
            int original = before?.GetInvocationList().Length ?? 0;
            Lightmapping.bakeCompleted += callback;
            Lightmapping.bakeCompleted += callback;
            try
            {
                Assert.Equal(original + 2, ((Delegate)field.GetValue(null)).GetInvocationList().Length);
                Lightmapping.bakeCompleted -= callback;
                Assert.Equal(original + 1, ((Delegate)field.GetValue(null)).GetInvocationList().Length);
            }
            finally
            {
                Lightmapping.bakeCompleted -= callback;
                Assert.Equal(original, ((Delegate)field.GetValue(null))?.GetInvocationList().Length ?? 0);
            }
        }

        internal sealed class DiagnosticCapture : ILogHandler
        {
            readonly ILogHandler m_Next;
            internal readonly List<string> Warnings = new List<string>();
            internal readonly List<Exception> Exceptions = new List<Exception>();
            internal DiagnosticCapture(ILogHandler next) { m_Next = next; }
            public void LogFormat(LogType type, Object context, string format, params object[] args)
            {
                if (type == LogType.Warning) Warnings.Add(string.Format(format, args));
                m_Next.LogFormat(type, context, format, args);
            }
            public void LogException(Exception error, Object context) { Exceptions.Add(error); m_Next.LogException(error, context); }
        }

        /// <summary>Undoable operations publish their changes to changesPublished handlers in the
        /// frame's Editor update, in order, and undo publishes the undone ones in reverse order
        /// (Unity 6000.0.71f1, tests/projects/gameinterop objectchange.*); without a handler nothing
        /// is kept, and a plain change publishes nothing.</summary>
        [Fact]
        public void UndoPublishesItsChangesToSubscribers()
        {
            using var engine = MainThreadCheck.Engine();
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var undo = (IList)typeof(Undo).GetField("s_Undo", flags).GetValue(null);
            var redo = (IList)typeof(Undo).GetField("s_Redo", flags).GetValue(null);
            var savedUndo = undo.Cast<object>().ToArray();
            var savedRedo = redo.Cast<object>().ToArray();
            var current = typeof(Undo).GetField("s_Current", flags);
            int savedCurrent = (int)current.GetValue(null);
            var published = new List<string>();
            string Name(int id) => id == 0 ? "0" : EditorUtility.InstanceIDToObject(id) is Object o && o != null ? o.name : "missing";
            ObjectChangeEvents.ObjectChangeEventsHandler listener = (ref ObjectChangeEventStream stream) =>
            {
                var parts = new List<string>();
                for (int i = 0; i < stream.length; i++)
                {
                    var kind = stream.GetEventType(i);
                    switch (kind)
                    {
                        case ObjectChangeKind.ChangeGameObjectOrComponentProperties: stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out var p); parts.Add(kind + " " + Name(p.instanceId)); break;
                        case ObjectChangeKind.CreateGameObjectHierarchy: stream.GetCreateGameObjectHierarchyEvent(i, out var c); parts.Add(kind + " " + Name(c.instanceId)); break;
                        case ObjectChangeKind.DestroyGameObjectHierarchy: stream.GetDestroyGameObjectHierarchyEvent(i, out var d); parts.Add(kind + " " + Name(d.instanceId) + " parent=" + Name(d.parentInstanceId)); break;
                        case ObjectChangeKind.ChangeGameObjectStructure: stream.GetChangeGameObjectStructureEvent(i, out var s); parts.Add(kind + " " + Name(s.instanceId)); break;
                        case ObjectChangeKind.ChangeGameObjectParent: stream.GetChangeGameObjectParentEvent(i, out var r); parts.Add(kind + " " + Name(r.instanceId) + " " + Name(r.previousParentInstanceId) + ">" + Name(r.newParentInstanceId)); break;
                        case ObjectChangeKind.ChangeAssetObjectProperties: stream.GetChangeAssetObjectPropertiesEvent(i, out var a); parts.Add(kind + " " + Name(a.instanceId)); break;
                        default: parts.Add(kind.ToString()); break;
                    }
                }
                var copy = stream;
                Assert.Throws<InvalidOperationException>(() => copy.GetChangeSceneEvent(0, out _));
                published.Add(string.Join("; ", parts));
            };
            GameObject target = null, child = null, doomed = null;
            ChangeData data = null;
            try
            {
                Undo.ClearAll();
                target = new GameObject("Target");
                child = new GameObject("Child");
                doomed = new GameObject("Doomed");
                int doomedId = doomed.GetInstanceID();
                data = ScriptableObject.CreateInstance<ChangeData>();
                data.name = "Data";
                // Without a handler nothing is kept for later.
                Undo.RecordObject(target.transform, "unsubscribed");
                ObjectChangeEvents.Publish();
                ObjectChangeEvents.changesPublished += listener;
                ObjectChangeEvents.Publish();
                Assert.Empty(published);

                target.transform.position = Vector3.one;
                ObjectChangeEvents.Publish();
                Assert.Empty(published);

                Undo.RecordObject(target.transform, "move");
                target.transform.position = new Vector3(1, 2, 3);
                Undo.AddComponent<BoxCollider>(target);
                ObjectChangeEvents.Publish();
                Assert.Equal(new[] { "ChangeGameObjectOrComponentProperties Target; ChangeGameObjectStructure Target" }, published);
                published.Clear();

                Undo.SetTransformParent(child.transform, target.transform, "parent");
                Undo.DestroyObjectImmediate(doomed);
                Undo.RecordObject(data, "data");
                data.number = 5;
                // A recording whose object did not change publishes nothing (not measured).
                Undo.RecordObject(child.transform, "unchanged");
                ObjectChangeEvents.Publish();
                Assert.Equal(new[] { "ChangeGameObjectParent Child 0>Target; DestroyGameObjectHierarchy missing parent=0; ChangeAssetObjectProperties Data" }, published);
                published.Clear();

                Undo.PerformUndo();
                ObjectChangeEvents.Publish();
                // The whole group, the unsubscribed recording too, in reverse order.
                Assert.Equal("ChangeAssetObjectProperties Data; CreateGameObjectHierarchy Doomed; ChangeGameObjectParent Child Target>0; ChangeGameObjectStructure Target; "
                    + "ChangeGameObjectOrComponentProperties Target; ChangeGameObjectOrComponentProperties Target", Assert.Single(published));
                Assert.Equal(0, data.number);
                Assert.Equal(Vector3.zero, target.transform.position);
                var restoredDoomed = Unbound.Runtime.ObjectRegistry.FindById(doomedId) as GameObject;
                Assert.NotNull(restoredDoomed);
                doomed = restoredDoomed;

                // A stream outlives the call only as a clone; a disposed one is empty.
                var builder = new ObjectChangeEventStream.Builder(Unity.Collections.Allocator.Temp);
                var made = new CreateGameObjectHierarchyEventArgs(target.GetInstanceID(), target.scene);
                builder.PushCreateGameObjectHierarchyEvent(ref made);
                var stream = builder.ToStream(Unity.Collections.Allocator.Temp);
                builder.Dispose();
                Assert.Equal(1, stream.length);
                stream.GetCreateGameObjectHierarchyEvent(0, out var back);
                Assert.Equal(target.GetInstanceID(), back.instanceId);
                var copy = stream.Clone(Unity.Collections.Allocator.Temp);
                stream.Dispose();
                Assert.False(stream.isCreated);
                Assert.Equal(0, stream.length);
                Assert.Equal(1, copy.length);
                copy.Dispose();
            }
            finally
            {
                ObjectChangeEvents.changesPublished -= listener;
                ObjectChangeEvents.Publish();
                foreach (var o in new Object[] { target, child, doomed, data }) if (o != null) Object.DestroyImmediate(o);
                Undo.ClearAll();
                foreach (var entry in savedUndo) undo.Add(entry);
                foreach (var entry in savedRedo) redo.Add(entry);
                current.SetValue(null, savedCurrent);
            }
        }

        [Fact]
        public void VirtualPlayerMissingSceneRefusesPlayBeforeExitingEditMode()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var wasOptions = EditorSettings.enterPlayModeOptions;
            var originalLogger = Debug.unityLogger.logHandler;
            var capture = new DiagnosticCapture(originalLogger);
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            int exitingCount = 0;
            Action<PlayModeStateChange> onChange = state => { if (state == PlayModeStateChange.ExitingEditMode) exitingCount++; };
            GameObject root = null;
            try
            {
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                EditorSettings.enterPlayModeOptionsEnabled = true;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
                VirtualPlayerActivation.Configure(new[] { "2" });
                scenes.Loaded("MissingProbe", "Assets/Scenes/DoesNotExistForVirtualPlayer.unity");
                root = new GameObject("LiveEditRoot");
                Debug.unityLogger.logHandler = capture;
                EditorApplication.playModeStateChanged += onChange;

                EditorSession.Request(true);
                EditorSession.ApplyRequest();

                Assert.Equal(0, exitingCount);
                Assert.False(EditorSession.IsPlaying);
                Assert.True(root != null);
                Assert.Contains(capture.Warnings, w => w.Contains("DoesNotExistForVirtualPlayer.unity"));
            }
            finally
            {
                EditorApplication.playModeStateChanged -= onChange;
                Debug.unityLogger.logHandler = originalLogger;
                EditorSession.ClearVirtualPlayerEditScenes();
                VirtualPlayerActivation.Configure(null);
                if (root != null) Object.DestroyImmediate(root);
                EditorSettings.enterPlayModeOptionsEnabled = wasEnabled;
                EditorSettings.enterPlayModeOptions = wasOptions;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSession.IsPlaying = wasPlaying;
            }
        }

        [Fact]
        public void VirtualPlayerDirtyDirectStartupWithReloadRefusesWithoutDiscardingEdits()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var wasOptions = EditorSettings.enterPlayModeOptions;
            var originalLogger = Debug.unityLogger.logHandler;
            var capture = new DiagnosticCapture(originalLogger);
            var playModeEntryField = typeof(AnimationSystem).GetField("s_PlayModeEntry", BindingFlags.Static | BindingFlags.NonPublic);
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            GameObject unsaved = null;
            try
            {
                AssetDatabase.List("[]");
                EditorSession.IsPlaying = false;
                EditorSettings.enterPlayModeOptionsEnabled = true;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
                VirtualPlayerActivation.Configure(new[] { "2" });
                var scene = scenes.Loaded("DirtyDirect", "Assets/Scenes/DirtyDirect.unity");
                unsaved = new GameObject("UnsavedDirectEdit");
                scene.IsDirty = true;
                Debug.unityLogger.logHandler = capture;
                AnimationSystem.BeginPlayMode();

                int exitingCount = 0;
                bool willChangeDuringAfterReload = false;
                Action<PlayModeStateChange> onPlayChange = state => { if (state == PlayModeStateChange.ExitingEditMode) exitingCount++; };
                AssemblyReloadEvents.AssemblyReloadCallback onAfterReload = () =>
                {
                    if (EditorApplication.isPlayingOrWillChangePlaymode) willChangeDuringAfterReload = true;
                };
                EditorApplication.playModeStateChanged += onPlayChange;
                AssemblyReloadEvents.afterAssemblyReload += onAfterReload;
                var assemblies = (List<System.Reflection.Assembly>)typeof(GameDomain)
                    .GetField("s_Assemblies", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                    .GetValue(null);
                var ownAssembly = typeof(KeptSceneEnterPlayMode).Assembly;
                bool addedAssembly = !assemblies.Contains(ownAssembly);
                if (addedAssembly) assemblies.Add(ownAssembly);
                KeptSceneCounter.Calls.Clear();
                KeptSceneEnterPlayMode.Active = true;
                try
                {
                    EditorInitialization.BeforePlayMode(scene);

                    Assert.Equal(0, exitingCount);
                    Assert.Empty(KeptSceneCounter.Calls);
                    Assert.False(EditorSession.IsPlaying);
                    Assert.False(EditorSession.IsEnteringPlayMode);
                    Assert.False(EditorInitialization.PlayModeDomainLoading);
                    Assert.False((bool)playModeEntryField.GetValue(null));
                    Assert.Contains(capture.Warnings, w => w.Contains("Save the open Edit-mode scenes"));
                    Assert.True(unsaved != null);

                    // Also verify the default reload path (EnterPlayModeOptions.None) refuses before ExitingEditMode
                    // and [InitializeOnEnterPlayMode], and clears IsEnteringPlayMode / PlayModeDomainLoading / s_PlayModeEntry before afterAssemblyReload.
                    capture.Warnings.Clear();
                    KeptSceneCounter.Calls.Clear();
                    EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.None;
                    AnimationSystem.BeginPlayMode();
                    EditorInitialization.BeforePlayMode(scene);

                    Assert.Equal(0, exitingCount);
                    Assert.Empty(KeptSceneCounter.Calls);
                    Assert.False(willChangeDuringAfterReload);
                    Assert.False(EditorSession.IsPlaying);
                    Assert.False(EditorSession.IsEnteringPlayMode);
                    Assert.False(EditorInitialization.PlayModeDomainLoading);
                    Assert.False((bool)playModeEntryField.GetValue(null));
                    Assert.Contains(capture.Warnings, w => w.Contains("Save the open Edit-mode scenes"));
                    Assert.True(unsaved != null);
                }
                finally
                {
                    KeptSceneEnterPlayMode.Active = false;
                    KeptSceneCounter.Calls.Clear();
                    if (addedAssembly) assemblies.Remove(ownAssembly);
                    ScriptedImports.ClearDomainCache();
                    EditorApplication.playModeStateChanged -= onPlayChange;
                    AssemblyReloadEvents.afterAssemblyReload -= onAfterReload;
                }
            }
            finally
            {
                Debug.unityLogger.logHandler = originalLogger;
                EditorSession.ClearVirtualPlayerEditScenes();
                VirtualPlayerActivation.Configure(null);
                AssetDatabase.Invalidate();
                AnimationSystem.EndPlayModeEntry();
                if (unsaved != null) Object.DestroyImmediate(unsaved);
                EditorSettings.enterPlayModeOptionsEnabled = wasEnabled;
                EditorSettings.enterPlayModeOptions = wasOptions;
                EditorSession.IsPlaying = wasPlaying;
            }
        }

        [Fact]
        public void VirtualPlayerPostExitingEditModeFailureLogsWarningAndKeepsLiveScene()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var wasOptions = EditorSettings.enterPlayModeOptions;
            var originalLogger = Debug.unityLogger.logHandler;
            var capture = new DiagnosticCapture(originalLogger);
            var originalReader = SceneLoader.DocumentReader;
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            var tempProject = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unbound-q790d-fallback-" + Guid.NewGuid().ToString("N"));
            string prevProjectPath = ProjectInfo.ProjectPath;
            GameObject editRoot = null;
            Action<PlayModeStateChange> onChange = null;
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(tempProject, "Assets", "Scenes"));
                string rel = "Assets/Scenes/Fallback.unity";
                System.IO.File.WriteAllText(System.IO.Path.Combine(tempProject, rel), "%YAML 1.1\n");
                ProjectInfo.ProjectPath = tempProject;
                AssetDatabase.List("[]");
                SceneLoader.DocumentReader = _ => new List<YDocument>();

                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                EditorSettings.enterPlayModeOptionsEnabled = true;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
                VirtualPlayerActivation.Configure(new[] { "2" });
                var scene = scenes.Loaded("Fallback", rel);
                editRoot = new GameObject("KeptEditRoot");
                onChange = state =>
                {
                    if (state == PlayModeStateChange.ExitingEditMode) scene.IsDirty = true;
                };
                Debug.unityLogger.logHandler = capture;
                EditorApplication.playModeStateChanged += onChange;

                EditorSession.Request(true);
                EditorSession.ApplyRequest();

                Assert.True(EditorSession.IsPlaying);
                Assert.True(editRoot != null);
                Assert.Contains(capture.Warnings, w => w.Contains("Save the open Edit-mode scenes"));
            }
            finally
            {
                if (onChange != null) EditorApplication.playModeStateChanged -= onChange;
                Debug.unityLogger.logHandler = originalLogger;
                SceneLoader.DocumentReader = originalReader;
                EditorSession.ClearVirtualPlayerEditScenes();
                VirtualPlayerActivation.Configure(null);
                AssetDatabase.Invalidate();
                if (editRoot != null) Object.DestroyImmediate(editRoot);
                ProjectInfo.ProjectPath = prevProjectPath;
                EditorSettings.enterPlayModeOptionsEnabled = wasEnabled;
                EditorSettings.enterPlayModeOptions = wasOptions;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSession.IsPlaying = wasPlaying;
                try { System.IO.Directory.Delete(tempProject, true); } catch { }
            }
        }

        [Fact]
        public void PlayOpenScenesReloadedReportsPlayModeEntryThenAdditive()
        {
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            var modes = new List<string>();
            UnityEngine.Events.UnityAction<UnityEngine.SceneManagement.Scene, UnityEngine.SceneManagement.LoadSceneMode> onLoaded =
                (scene, mode) => modes.Add(scene.name + ":" + (int)mode);
            try
            {
                scenes.Loaded("First", "Assets/Scenes/First.unity");
                scenes.Loaded("Second", "Assets/Scenes/Second.unity");
                UnityEngine.SceneManagement.SceneManager.sceneLoaded += onLoaded;

                EditorSession.PlayOpenScenes(reloaded: true);

                Assert.Equal(new[] { "First:4", "Second:1" }, modes);
            }
            finally
            {
                UnityEngine.SceneManagement.SceneManager.sceneLoaded -= onLoaded;
            }
        }

        [Fact]
        public void VirtualPlayerExitPlayModePreparesBeforeTeardownAndExitingPlayMode()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            var originalLogger = Debug.unityLogger.logHandler;
            var capture = new DiagnosticCapture(originalLogger);
            var originalReader = SceneLoader.DocumentReader;
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            int exitingPlayCount = 0;
            Action<PlayModeStateChange> onChange = state => { if (state == PlayModeStateChange.ExitingPlayMode) exitingPlayCount++; };
            var tempProject = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unbound-q790d-" + Guid.NewGuid().ToString("N"));
            string prevProjectPath = ProjectInfo.ProjectPath;
            GameObject playRoot = null;
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(tempProject, "Assets", "Scenes"));
                string rel = "Assets/Scenes/Vanishing.unity";
                string abs = System.IO.Path.Combine(tempProject, rel);
                System.IO.File.WriteAllText(abs, "%YAML 1.1\n");
                ProjectInfo.ProjectPath = tempProject;

                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                VirtualPlayerActivation.Configure(new[] { "2" });
                scenes.Loaded("Vanishing", rel);
                EditorSession.RememberInitialVirtualPlayerEditScenes();

                // Simulate Play mode running, then the saved scene file fails to read on Stop.
                EditorSession.IsPlaying = true;
                playRoot = new GameObject("PlayModeRoot");
                SceneLoader.DocumentReader = _ => throw new System.IO.IOException("simulated vanished scene");
                Debug.unityLogger.logHandler = capture;
                EditorApplication.playModeStateChanged += onChange;

                EditorSession.Request(false);
                EditorSession.ApplyRequest();

                Assert.Equal(0, exitingPlayCount);
                Assert.True(EditorSession.IsPlaying);
                Assert.True(playRoot != null);
                Assert.Contains(capture.Warnings, w => w.Contains("simulated vanished scene"));
            }
            finally
            {
                EditorApplication.playModeStateChanged -= onChange;
                Debug.unityLogger.logHandler = originalLogger;
                SceneLoader.DocumentReader = originalReader;
                EditorSession.ClearVirtualPlayerEditScenes();
                VirtualPlayerActivation.Configure(null);
                if (playRoot != null) Object.DestroyImmediate(playRoot);
                ProjectInfo.ProjectPath = prevProjectPath;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSession.IsPlaying = wasPlaying;
                try { System.IO.Directory.Delete(tempProject, true); } catch { }
            }
        }

        [Fact]
        public void VirtualPlayerEnterPlayModeStagesDocumentsBeforeExitingEditMode()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var wasOptions = EditorSettings.enterPlayModeOptions;
            var originalReader = SceneLoader.DocumentReader;
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            var tempProject = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unbound-q790d-stage-" + Guid.NewGuid().ToString("N"));
            string prevProjectPath = ProjectInfo.ProjectPath;
            int readCalls = 0;
            bool deletedDuringCallback = false;
            var loadedModes = new List<string>();
            var unloadedNames = new List<string>();
            UnityEngine.Events.UnityAction<UnityEngine.SceneManagement.Scene, UnityEngine.SceneManagement.LoadSceneMode> onLoaded =
                (scene, mode) => loadedModes.Add(scene.name + ":" + (int)mode);
            UnityEngine.Events.UnityAction<UnityEngine.SceneManagement.Scene> onUnloaded =
                scene => unloadedNames.Add(scene.name);
            Action<PlayModeStateChange> onChange = state =>
            {
                if (state != PlayModeStateChange.ExitingEditMode) return;
                // Delete the file on disk and make any further disk read fail; staged documents must be reused.
                deletedDuringCallback = true;
                System.IO.File.Delete(System.IO.Path.Combine(tempProject, "Assets/Scenes/Staged.unity"));
                SceneLoader.DocumentReader = _ => throw new System.IO.IOException("unexpected re-read after preflight");
            };
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(tempProject, "Assets", "Scenes"));
                string rel = "Assets/Scenes/Staged.unity";
                string rel2 = "Assets/Scenes/StagedTwo.unity";
                System.IO.File.WriteAllText(System.IO.Path.Combine(tempProject, rel), "%YAML 1.1\n");
                System.IO.File.WriteAllText(System.IO.Path.Combine(tempProject, rel2), "%YAML 1.1\n");
                ProjectInfo.ProjectPath = tempProject;
                AssetDatabase.List("[]");

                SceneLoader.DocumentReader = path =>
                {
                    readCalls++;
                    return new List<YDocument>();
                };
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                EditorSettings.enterPlayModeOptionsEnabled = true;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
                VirtualPlayerActivation.Configure(new[] { "2" });
                scenes.Loaded("Staged", rel);
                scenes.Loaded("StagedTwo", rel2);
                UnityEngine.SceneManagement.SceneManager.sceneLoaded += onLoaded;
                UnityEngine.SceneManagement.SceneManager.sceneUnloaded += onUnloaded;
                EditorApplication.playModeStateChanged += onChange;

                EditorSession.Request(true);
                EditorSession.ApplyRequest();

                Assert.True(deletedDuringCallback);
                Assert.Equal(2, readCalls);
                Assert.True(EditorSession.IsPlaying);
                Assert.Equal(new[] { "Staged:4", "StagedTwo:1" }, loadedModes);
                Assert.Empty(unloadedNames);
            }
            finally
            {
                EditorApplication.playModeStateChanged -= onChange;
                UnityEngine.SceneManagement.SceneManager.sceneLoaded -= onLoaded;
                UnityEngine.SceneManagement.SceneManager.sceneUnloaded -= onUnloaded;
                SceneLoader.DocumentReader = originalReader;
                EditorSession.ClearVirtualPlayerEditScenes();
                VirtualPlayerActivation.Configure(null);
                AssetDatabase.Invalidate();
                ProjectInfo.ProjectPath = prevProjectPath;
                EditorSettings.enterPlayModeOptionsEnabled = wasEnabled;
                EditorSettings.enterPlayModeOptions = wasOptions;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSession.IsPlaying = wasPlaying;
                try { System.IO.Directory.Delete(tempProject, true); } catch { }
            }
        }

        [Fact]
        public void VirtualPlayerReloadPreservesPreSceneLoadObjectsAndHandlesUntitledAndDirectAdditive()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var wasOptions = EditorSettings.enterPlayModeOptions;
            var originalReader = SceneLoader.DocumentReader;
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            var tempProject = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unbound-q790d-r5-" + Guid.NewGuid().ToString("N"));
            string prevProjectPath = ProjectInfo.ProjectPath;
            var loadedModes = new List<string>();
            var unloadedNames = new List<string>();
            int activeChanges = 0;
            UnityEngine.Events.UnityAction<UnityEngine.SceneManagement.Scene, UnityEngine.SceneManagement.LoadSceneMode> onLoaded =
                (scene, mode) => loadedModes.Add(scene.name + ":" + (int)mode);
            UnityEngine.Events.UnityAction<UnityEngine.SceneManagement.Scene> onUnloaded =
                scene => unloadedNames.Add(scene.name);
            UnityEngine.Events.UnityAction<UnityEngine.SceneManagement.Scene, UnityEngine.SceneManagement.Scene> onActive =
                (_, _) => activeChanges++;
            GameObject runtimeBoot = null;
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(tempProject, "Assets", "Scenes"));
                string relA = "Assets/Scenes/MainA.unity";
                string relB = "Assets/Scenes/AddB.unity";
                System.IO.File.WriteAllText(System.IO.Path.Combine(tempProject, relA), "%YAML 1.1\n");
                System.IO.File.WriteAllText(System.IO.Path.Combine(tempProject, relB), "%YAML 1.1\n");
                ProjectInfo.ProjectPath = tempProject;
                AssetDatabase.List("[{\"guid\":\"11111111111111111111111111111111\",\"path\":\"" + relA + "\",\"kind\":\"scene\"},"
                    + "{\"guid\":\"22222222222222222222222222222222\",\"path\":\"" + relB + "\",\"kind\":\"scene\"}]");
                SceneLoader.DocumentReader = _ => new List<YDocument>();

                UnityEngine.SceneManagement.SceneManager.sceneLoaded += onLoaded;
                UnityEngine.SceneManagement.SceneManager.sceneUnloaded += onUnloaded;
                UnityEngine.SceneManagement.SceneManager.activeSceneChanged += onActive;

                // 1. Clean empty untitled scene in VP EnterPlayMode fires activeSceneChanged + sceneLoaded("", 4) with zero sceneUnloaded.
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                EditorSettings.enterPlayModeOptionsEnabled = true;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableDomainReload;
                VirtualPlayerActivation.Configure(new[] { "2" });
                scenes.Loaded("", "");

                EditorSession.Request(true);
                EditorSession.ApplyRequest();

                Assert.True(EditorSession.IsPlaying);
                Assert.Equal(new[] { ":4" }, loadedModes);
                Assert.Equal(1, activeChanges);
                Assert.Empty(unloadedNames);

                // 2. Direct Play EndEditModeStart with an additive scene opened during ExitingEditMode prepares both scenes,
                // preserves early runtime objects created before OpenPreparedSceneSetup, and fires zero sceneUnloaded.
                loadedModes.Clear();
                unloadedNames.Clear();
                activeChanges = 0;
                EditorSession.IsPlaying = false;
                SceneRegistry.ClearPlayModeScenes();
                var startScene = UnityEngine.SceneManagement.SceneManagerInternal.PreparePlayModeScene(relA);
                var additiveScene = scenes.Loaded("AddB", relB);
                var editRoot = new GameObject("AdditiveEditRoot");
                SceneRegistry.MoveToScene(editRoot, additiveScene);
                EditorSession.RememberInitialVirtualPlayerEditScenes();
                EditorSession.EndEditModeStart(startScene);

                Assert.True(editRoot == null);
                Assert.True(EditorSession.TakeDirectPlayReload(out var directReload, out var directFirst));
                Assert.Same(startScene, directFirst);
                EditorSession.IsPlaying = true;
                runtimeBoot = new GameObject("RuntimeBoot");
                Assert.Equal(startScene.Handle, runtimeBoot.m_Scene);

                UnityEditor.SceneManagement.EditorSceneManager.OpenPreparedSceneSetup(directReload, playModeEntry: true, firstPrepared: directFirst);

                Assert.True(runtimeBoot != null);
                Assert.Equal(new[] { "MainA:4", "AddB:1" }, loadedModes);
                Assert.Empty(unloadedNames);

                // 2b. FixDirectPlayBuildList (with IsPlaying = true, matching BeforePlayMode) includes all prepared startup
                // scenes and populates buildIndex on both the main and additive scenes.
                EditorSession.IsPlaying = false;
                SceneRegistry.ClearPlayModeScenes();
                var startForBuild = UnityEngine.SceneManagement.SceneManagerInternal.PreparePlayModeScene(relA);
                scenes.Loaded("AddB", relB);
                EditorSession.RememberInitialVirtualPlayerEditScenes();
                EditorSession.EndEditModeStart(startForBuild);
                EditorSession.IsPlaying = true;
                EditorSession.FixDirectPlayBuildList();
                Assert.True(EditorSession.TakeDirectPlayReload(out var buildReload, out var buildFirst));
                UnityEditor.SceneManagement.EditorSceneManager.OpenPreparedSceneSetup(buildReload, playModeEntry: true, firstPrepared: buildFirst);
                Assert.True(UnityEngine.SceneManagement.SceneManager.sceneCountInBuildSettings >= 2);
                Assert.True(UnityEngine.SceneManagement.SceneUtility.GetBuildIndexByScenePath(relB) >= 0);
                Assert.True(UnityEngine.SceneManagement.SceneManager.GetSceneByPath(relA).buildIndex >= 0);
                Assert.True(UnityEngine.SceneManagement.SceneManager.GetSceneByPath(relB).buildIndex >= 0);

                // 2c. EnterPlayModeOptions.None + VP with post-ExitingEditMode dirtying + diverging additive scene
                // (s_EditModeStartRoots == null) falls back to staged preparedInitial, resets s_VirtualPlayerEditScenes
                // to [relA], clears IsDirty & s_VirtualPlayerRestoreProblem, and restores only relA on Stop.
                EditorSession.IsPlaying = false;
                EditorSettings.enterPlayModeOptionsEnabled = false;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.None;
                SceneRegistry.ClearPlayModeScenes();
                var stubStart = UnityEngine.SceneManagement.SceneManagerInternal.PreparePlayModeScene(relA);
                int readCalls = 0;
                SceneLoader.DocumentReader = _ => { readCalls++; return new List<YDocument>(); };
                Assert.True(EditorSession.CanStartDirectPlayFromEditMode(out _, out var initialStaged));
                Assert.Equal(1, readCalls);
                // Second preflight reuses unchanged documents without re-reading disk.
                Assert.True(EditorSession.CanStartDirectPlayFromEditMode(out _, out var reusedStaged, previousPrepared: initialStaged));
                Assert.Equal(1, readCalls);
                // Deleting the scene file between preflight #1 and preflight #2 refuses Play entry (allowMissingReuse: false).
                string fullA = System.IO.Path.Combine(tempProject, relA);
                string savedAText = System.IO.File.ReadAllText(fullA);
                System.IO.File.Delete(fullA);
                try
                {
                    Assert.False(EditorSession.CanStartDirectPlayFromEditMode(out var deletedProblem, out _, previousPrepared: reusedStaged));
                    Assert.Contains(relA, deletedProblem);
                }
                finally
                {
                    System.IO.File.WriteAllText(fullA, savedAText);
                }
                // Re-prepare after restoring file, then dirty stubStart and add a dirty additive scene relB so
                // s_VirtualPlayerEditScenes diverges ([relA, relB]) from initialStaged ([relA]).
                Assert.True(EditorSession.CanStartDirectPlayFromEditMode(out _, out initialStaged));
                stubStart.IsDirty = true;
                var extraDirty = scenes.Loaded("AddB", relB);
                extraDirty.IsDirty = true;
                EditorSession.RememberInitialVirtualPlayerEditScenes();
                EditorSession.EndEditModeStart(stubStart, initialStaged);
                Assert.False(EditorSession.PlaysStartSceneAsOpened);
                Assert.False(stubStart.IsDirty);
                Assert.True(EditorSession.TakeDirectPlayReload(out var fallbackReload, out var fallbackFirst));
                Assert.Same(stubStart, fallbackFirst);
                Assert.Single(fallbackReload);
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = true;
                UnityEditor.SceneManagement.EditorSceneManager.OpenPreparedSceneSetup(fallbackReload, playModeEntry: true, firstPrepared: fallbackFirst);
                Assert.False(UnityEngine.SceneManagement.SceneManager.GetActiveScene().isDirty);
                EditorSession.Request(false);
                EditorSession.ApplyRequest();
                Assert.False(EditorSession.IsPlaying);
                Assert.Equal(1, UnityEngine.SceneManagement.SceneManager.sceneCount);
                Assert.Equal(relA, UnityEngine.SceneManagement.SceneManager.GetSceneAt(0).path);
                SceneLoader.DocumentReader = _ => new List<YDocument>();

                // 2e. OpenPreparedSceneSetup(playModeEntry: true) on a firstPrepared untitled scene detaches
                // HideFlags.DontSaveInEditor roots to SceneRegistry.Detached while keeping normal roots.
                EditorSession.IsPlaying = true;
                SceneRegistry.ClearPlayModeScenes();
                var untitledPrepared = UnityEngine.SceneManagement.SceneManagerInternal.PrepareUntitledPlayModeScene();
                var keptRoot = new GameObject("DontSaveUntitledRoot") { hideFlags = HideFlags.DontSaveInEditor };
                var normalRoot = new GameObject("NormalUntitledRoot");
                try
                {
                    Assert.Equal(untitledPrepared.Handle, keptRoot.m_Scene);
                    Assert.Equal(untitledPrepared.Handle, normalRoot.m_Scene);
                    var untitledSetup = new[]
                    {
                        new UnityEditor.SceneManagement.EditorSceneManager.PreparedSceneSetup(
                            new UnityEditor.SceneManagement.SceneSetup { path = "", isLoaded = true, isActive = true },
                            null, false),
                    };
                    UnityEditor.SceneManagement.EditorSceneManager.OpenPreparedSceneSetup(
                        untitledSetup, playModeEntry: true, firstPrepared: untitledPrepared);
                    Assert.Equal(SceneRegistry.Detached.Handle, keptRoot.m_Scene);
                    Assert.Equal(untitledPrepared.Handle, normalRoot.m_Scene);
                }
                finally
                {
                    if (keptRoot != null) Object.DestroyImmediate(keptRoot);
                    if (normalRoot != null) Object.DestroyImmediate(normalRoot);
                }

                // 2d. EndEditModeStart does not reuse a forgotten startScene (e.g. replaced by OpenScene(Single) during ExitingEditMode).
                EditorSession.IsPlaying = false;
                SceneRegistry.ClearPlayModeScenes();
                var replacedStart = UnityEngine.SceneManagement.SceneManagerInternal.PreparePlayModeScene(relA);
                var reopenedA = UnityEditor.SceneManagement.EditorSceneManager.OpenScene(relA, UnityEditor.SceneManagement.OpenSceneMode.Single);
                UnityEditor.SceneManagement.EditorSceneManager.OpenScene(relB, UnityEditor.SceneManagement.OpenSceneMode.Additive);
                Assert.Null(SceneRegistry.Get(replacedStart.Handle));
                EditorSession.RememberInitialVirtualPlayerEditScenes();
                EditorSession.EndEditModeStart(replacedStart);
                Assert.True(EditorSession.TakeDirectPlayReload(out var replacedReload, out var replacedFirst));
                Assert.NotSame(replacedStart, replacedFirst);
                Assert.Same(replacedFirst, SceneRegistry.Get(replacedFirst.Handle));
                Assert.Equal(2, replacedReload.Length);

                // 3. Edit-mode OpenScene(Additive) on an already-loaded scene (relative or absolute path) returns the same
                // handle without duplicating it and still fires sceneOpening/sceneOpened (measured in Unity 6000.0.71f1 Editor).
                EditorSession.IsPlaying = false;
                var openedEvents = new List<string>();
                UnityEditor.SceneManagement.EditorSceneManager.SceneOpenedCallback onOpened = (s, m) => openedEvents.Add(s.name + ":" + s.handle + ":" + m);
                UnityEditor.SceneManagement.EditorSceneManager.sceneOpened += onOpened;
                try
                {
                    var s1 = UnityEditor.SceneManagement.EditorSceneManager.OpenScene(relA, UnityEditor.SceneManagement.OpenSceneMode.Single);
                    var s2 = UnityEditor.SceneManagement.EditorSceneManager.OpenScene(relB, UnityEditor.SceneManagement.OpenSceneMode.Additive);
                    Assert.Equal(2, UnityEngine.SceneManagement.SceneManager.sceneCount);

                    var s3 = UnityEditor.SceneManagement.EditorSceneManager.OpenScene(relB, UnityEditor.SceneManagement.OpenSceneMode.Additive);
                    var s4 = UnityEditor.SceneManagement.EditorSceneManager.OpenScene(System.IO.Path.Combine(tempProject, relB), UnityEditor.SceneManagement.OpenSceneMode.Additive);
                    Assert.Equal(2, UnityEngine.SceneManagement.SceneManager.sceneCount);
                    Assert.Equal(s2.handle, s3.handle);
                    Assert.Equal(s2.handle, s4.handle);
                    Assert.True(s3.isLoaded);
                    Assert.Equal(4, openedEvents.Count);
                    Assert.Equal($"AddB:{s2.handle}:Additive", openedEvents[2]);
                    Assert.Equal($"AddB:{s2.handle}:Additive", openedEvents[3]);
                }
                finally
                {
                    UnityEditor.SceneManagement.EditorSceneManager.sceneOpened -= onOpened;
                }
            }
            finally
            {
                UnityEngine.SceneManagement.SceneManager.sceneLoaded -= onLoaded;
                UnityEngine.SceneManagement.SceneManager.sceneUnloaded -= onUnloaded;
                UnityEngine.SceneManagement.SceneManager.activeSceneChanged -= onActive;
                SceneLoader.DocumentReader = originalReader;
                EditorSession.ClearVirtualPlayerEditScenes();
                VirtualPlayerActivation.Configure(null);
                AssetDatabase.Invalidate();
                if (runtimeBoot != null) Object.DestroyImmediate(runtimeBoot);
                ProjectInfo.ProjectPath = prevProjectPath;
                EditorSettings.enterPlayModeOptionsEnabled = wasEnabled;
                EditorSettings.enterPlayModeOptions = wasOptions;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSession.IsPlaying = wasPlaying;
                try { System.IO.Directory.Delete(tempProject, true); } catch { }
            }
        }

        sealed class WarningCapture : ILogHandler
        {
            internal readonly List<string> Warnings = new List<string>();
            public void LogException(Exception exception, Object context) { }
            public void LogFormat(LogType type, Object context, string format, params object[] args)
            {
                if (type == LogType.Warning) Warnings.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, format, args));
            }
        }

        [Fact]
        public void EndEditModeStart_NullStartScene_WithMultipleLoadedScenes_DoesNotWarnOrStageReloadOrTearDownRoots()
        {
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            string prevProjectPath = ProjectInfo.ProjectPath;
            var prevLog = Debug.unityLogger.logHandler;
            var originalReader = SceneLoader.DocumentReader;
            string tempProject = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unbound-null-start-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(tempProject, "Assets", "Scenes"));
            string relA = "Assets/Scenes/ExistingA.unity";
            string relB = "Assets/Scenes/ExistingB.unity";
            string relMissing = "Assets/Scenes/MissingOnDisk.unity";
            System.IO.File.WriteAllText(System.IO.Path.Combine(tempProject, relA), "%YAML 1.1\n");
            System.IO.File.WriteAllText(System.IO.Path.Combine(tempProject, relB), "%YAML 1.1\n");
            var logs = new WarningCapture();
            GameObject missingCaseRoot = null;
            GameObject existingRootA = null;
            GameObject existingRootB = null;
            try
            {
                ProjectInfo.ProjectPath = tempProject;
                VirtualPlayerActivation.Configure(null);
                EditorSession.ClearVirtualPlayerEditScenes();
                EditorSession.StartedInEditMode = false;
                SceneLoader.DocumentReader = _ => new List<YDocument>();
                Debug.unityLogger.logHandler = logs;

                // Case 1: 2+ loaded scenes where one scene file does not exist on disk (as in BuildIndexModesTests).
                EditorSession.IsPlaying = false;
                SceneRegistry.ClearPlayModeScenes();
                var untitled = UnityEngine.SceneManagement.SceneManagerInternal.PrepareUntitledPlayModeScene();
                var missingScene = UnityEngine.SceneManagement.SceneManagerInternal.PreparePlayModeScene(relMissing);
                missingCaseRoot = new GameObject("KeptInMissingCase");
                SceneRegistry.MoveToScene(missingCaseRoot, missingScene);
                Assert.True(SceneRegistry.Loaded.Count >= 2);
                EditorSession.EndEditModeStart(null);
                Assert.Empty(logs.Warnings);
                Assert.False(EditorSession.TakeDirectPlayReload(out _, out _));
                Assert.False(missingCaseRoot.m_Destroyed);
                Assert.Contains(missingCaseRoot, missingScene.Roots);

                // Case 2: 2+ loaded scenes whose files exist on disk — must neither stage a reload nor tear down roots.
                EditorSession.IsPlaying = false;
                SceneRegistry.ClearPlayModeScenes();
                var sceneA = UnityEngine.SceneManagement.SceneManagerInternal.PreparePlayModeScene(relA);
                var sceneB = UnityEngine.SceneManagement.SceneManagerInternal.PreparePlayModeScene(relB);
                existingRootA = new GameObject("KeptRootA");
                SceneRegistry.MoveToScene(existingRootA, sceneA);
                existingRootB = new GameObject("KeptRootB");
                SceneRegistry.MoveToScene(existingRootB, sceneB);
                Assert.True(SceneRegistry.Loaded.Count >= 2);
                EditorSession.EndEditModeStart(null);
                Assert.Empty(logs.Warnings);
                Assert.False(EditorSession.TakeDirectPlayReload(out _, out _));
                Assert.False(existingRootA.m_Destroyed);
                Assert.False(existingRootB.m_Destroyed);
                Assert.Contains(existingRootA, sceneA.Roots);
                Assert.Contains(existingRootB, sceneB.Roots);
            }
            finally
            {
                Debug.unityLogger.logHandler = prevLog;
                SceneLoader.DocumentReader = originalReader;
                if (missingCaseRoot != null) Object.DestroyImmediate(missingCaseRoot);
                if (existingRootA != null) Object.DestroyImmediate(existingRootA);
                if (existingRootB != null) Object.DestroyImmediate(existingRootB);
                SceneRegistry.ClearPlayModeScenes();
                EditorSession.ClearVirtualPlayerEditScenes();
                ProjectInfo.ProjectPath = prevProjectPath;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSession.IsPlaying = wasPlaying;
                try { System.IO.Directory.Delete(tempProject, true); } catch { }
            }
        }
    }
    public sealed class ChangeData : ScriptableObject
    {
        public int number;
    }
}
