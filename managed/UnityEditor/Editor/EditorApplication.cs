using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unbound.Runtime;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    public partial class ApplicationTitleDescriptor
    {
        public string title;
        string m_ProjectName;
        string m_UnityProductName;
        string m_UnityVersion;
        string m_ActiveSceneName;
        string m_TargetName;
        bool m_CodeCoverageEnabled;

        [Obsolete("Do not create your own instance of ApplicationTitleDescriptor. Use the one provided by EditorApplication.updateMainWindowTitle instead.")]
        public ApplicationTitleDescriptor(string projectName, string unityVersion, string activeSceneName, string targetName, bool codeCoverageEnabled)
            : this(projectName, "Unity", unityVersion, activeSceneName, targetName, codeCoverageEnabled)
        {
        }

        internal ApplicationTitleDescriptor(string projectName, string unityProductName, string unityVersion, string activeSceneName, string targetName, bool codeCoverageEnabled)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.ApplicationTitleDescriptor.ctor");
                return;
            }
            title = "";
            this.projectName = projectName;
            this.unityProductName = unityProductName;
            this.unityVersion = unityVersion;
            this.activeSceneName = activeSceneName;
            this.targetName = targetName;
            this.codeCoverageEnabled = codeCoverageEnabled;
        }

        public string projectName
        {
            get
            {
                if (!Compat.EditorGoCallbacksMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ApplicationTitleDescriptor.projectName");
                    return default;
                }
                return m_ProjectName;
            }
            private set => m_ProjectName = value;
        }

        public string unityProductName
        {
            get
            {
                if (!Compat.EditorGoCallbacksMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ApplicationTitleDescriptor.unityProductName");
                    return default;
                }
                return m_UnityProductName;
            }
            private set => m_UnityProductName = value;
        }

        public string unityVersion
        {
            get
            {
                if (!Compat.EditorGoCallbacksMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ApplicationTitleDescriptor.unityVersion");
                    return default;
                }
                return m_UnityVersion;
            }
            private set => m_UnityVersion = value;
        }

        public string activeSceneName
        {
            get
            {
                if (!Compat.EditorGoCallbacksMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ApplicationTitleDescriptor.activeSceneName");
                    return default;
                }
                return m_ActiveSceneName;
            }
            private set => m_ActiveSceneName = value;
        }

        public string targetName
        {
            get
            {
                if (!Compat.EditorGoCallbacksMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ApplicationTitleDescriptor.targetName");
                    return default;
                }
                return m_TargetName;
            }
            private set => m_TargetName = value;
        }

        public bool codeCoverageEnabled
        {
            get
            {
                if (!Compat.EditorGoCallbacksMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.ApplicationTitleDescriptor.codeCoverageEnabled");
                    return default;
                }
                return m_CodeCoverageEnabled;
            }
            private set => m_CodeCoverageEnabled = value;
        }
    }

    /// <summary>The Editor application as Play mode code sees it: always playing; tick, update and
    /// delayCall run in the frame, as the Editor runs them.</summary>
    public sealed partial class EditorApplication
    {
        public delegate void CallbackFunction();
        public delegate void ProjectWindowItemCallback(string guid, Rect selectionRect);
        public delegate void ProjectWindowItemInstanceCallback(int instanceID, Rect selectionRect);
        public delegate void HierarchyWindowItemCallback(int instanceID, Rect selectionRect);
        public delegate void SerializedPropertyCallbackFunction(GenericMenu menu, SerializedProperty property);

        internal static UnityAction projectWasLoaded;
        internal static UnityAction editorApplicationQuit;

        public static CallbackFunction update;
        public static CallbackFunction delayCall;
        public static CallbackFunction searchChanged;
        public static CallbackFunction modifierKeysChanged;
        public static ProjectWindowItemCallback projectWindowItemOnGUI;
        public static ProjectWindowItemInstanceCallback projectWindowItemInstanceOnGUI;
        public static HierarchyWindowItemCallback hierarchyWindowItemOnGUI;
        internal static CallbackFunction refreshHierarchy;
        internal static CallbackFunction dirtyHierarchySorting;
        [Obsolete("Use EditorApplication.hierarchyChanged")]
        public static CallbackFunction hierarchyWindowChanged;
        [Obsolete("Use EditorApplication.projectChanged")]
        public static CallbackFunction projectWindowChanged;
        internal static CallbackFunction assetLabelsChanged;
        internal static CallbackFunction assetBundleNameChanged;
        internal static CallbackFunction fileMenuSaved;
        [Obsolete("Use EditorApplication.playModeStateChanged and/or EditorApplication.pauseStateChanged")]
        public static CallbackFunction playmodeStateChanged;
        internal static CallbackFunction globalEventHandler;
        internal static CallbackFunction shortcutHelperBarEventHandler;
        internal static Func<bool> doPressedKeysTriggerAnyShortcut;
        internal static CallbackFunction windowsReordered;
        public static SerializedPropertyCallbackFunction contextualPropertyMenu;

        public static event Action<PlayModeStateChange> playModeStateChanged;
        public static event Action<PauseState> pauseStateChanged;
        public static event Action quitting;
        public static event Func<bool> wantsToQuit;
        public static event Action hierarchyChanged;
        public static event Action projectChanged;
        public static event Action<bool> focusChanged;

        static bool s_Paused;

        static EditorApplication()
        {
            PlayerLoopDriver.Register(typeof(UnityEngine.PlayerLoop.PostLateUpdate.PlayerSendFrameComplete), RunFrameEditorCallbacks);
        }

        internal static void EnsureRegistered() { }

        /// <summary>The Editor's own per-update work (selection notifications, undo flushes),
        /// before the callbacks editor code registers.</summary>
        internal static Action InternalUpdate;

        /// <summary>The Editor's update, run from an Edit mode frame.</summary>
        internal static void RunEditorCallbacksNow() => RunEditorCallbacks();

        /// <summary>The Editor's update in a frame's loop. The first Play mode frame runs it after
        /// EnteredPlayMode instead, at the frame's end (Unity 6000.0.71f1, tests/projects/toolapis
        /// playRequest.seen).</summary>
        static void RunFrameEditorCallbacks()
        {
            if (PlayerLoopDriver.IsPlayModeEntryFrame) return;
            RunEditorCallbacks();
        }

        /// <summary>The Editor's internal per-update event: each of its updates raises it before
        /// update and delayCall (matches the Unity 6000.0.71f1 Editor, tests/projects/editorhooks).
        /// A field-like event, so threads may add to it (CallDelayed from a worker thread). A
        /// handler that throws is logged and the others still run, as for update (Unbound's
        /// choice: the Editor's own call stops at the first throw).</summary>
        internal static event CallbackFunction tick;

        static readonly List<(CallbackFunction Wrapper, CallbackFunction Action)> s_Delayed = new List<(CallbackFunction, CallbackFunction)>();

        /// <summary>Runs <paramref name="action"/> on the main thread from the first Editor update
        /// at least <paramref name="delaySeconds"/> after the call (0: the next update's tick);
        /// the returned action cancels it. Callable from any thread.</summary>
        internal static Action CallDelayed(CallbackFunction action, double delaySeconds = 0d)
        {
            var start = DateTime.UtcNow;
            CallbackFunction delayed = null;
            delayed = () =>
            {
                if ((DateTime.UtcNow - start).TotalSeconds < delaySeconds) return;
                tick -= delayed;
                lock (s_Delayed) s_Delayed.RemoveAll(e => ReferenceEquals(e.Wrapper, delayed));
                action();
            };
            lock (s_Delayed) s_Delayed.Add((delayed, action));
            tick += delayed;
            if (delaySeconds == 0d) SignalTick();
            return () =>
            {
                tick -= delayed;
                lock (s_Delayed) s_Delayed.RemoveAll(e => ReferenceEquals(e.Wrapper, delayed));
            };
        }

        internal static void RemoveDomainDelayedCallbacks(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            List<CallbackFunction> toRemove = null;
            lock (s_Delayed)
            {
                for (int i = s_Delayed.Count - 1; i >= 0; i--)
                {
                    if (!GameDomain.BelongsTo(s_Delayed[i].Action, oldContext)) continue;
                    (toRemove ??= new List<CallbackFunction>()).Add(s_Delayed[i].Wrapper);
                    s_Delayed.RemoveAt(i);
                }
            }
            if (toRemove != null)
                foreach (var wrapper in toRemove) tick -= wrapper;
        }

        /// <summary>Wakes an idle Editor for its next tick; Unbound's frames never idle.</summary>
        [Unbound.EditorFaithful("Unbound runs its Editor updates every frame, so nothing waits for a signal")]
        internal static void SignalTick() { }

        static void RunTickCallbacks()
        {
            var ticks = tick;
            if (ticks == null) return;
            foreach (var call in Delegate.EnumerateInvocationList(ticks))
            {
                try { call(); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }

        static void RunUpdateCallbacks()
        {
            var updates = update;
            if (updates == null) return;
            bool tracePerf = Trace.PerfOn;
            foreach (var call in Delegate.EnumerateInvocationList(updates))
            {
                long start = tracePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                try { call(); }
                catch (Exception e) { Debug.LogException(e); }
                if (tracePerf) Trace.Perf("EditorApplication.update " + call.Method.DeclaringType?.FullName + "." + call.Method.Name, start);
            }
        }

        static void RunDelayCallbacks()
        {
            var calls = delayCall;
            delayCall = null;
            if (calls == null) return;
            bool tracePerf = Trace.PerfOn;
            foreach (var call in Delegate.EnumerateInvocationList(calls))
            {
                long start = tracePerf ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                try { call(); }
                catch (Exception e) { Debug.LogException(e); }
                if (tracePerf) Trace.Perf("EditorApplication.delayCall " + call.Method.DeclaringType?.FullName + "." + call.Method.Name, start);
            }
        }

        internal static void Internal_CallUpdateFunctions()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.Internal_CallUpdateFunctions");
                return;
            }
            RunUpdateCallbacks();
        }

        internal static void Internal_InvokeTickEvents()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.Internal_InvokeTickEvents");
                return;
            }
            RunTickCallbacks();
        }

        internal static void Internal_CallDelayFunctions()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.Internal_CallDelayFunctions");
                return;
            }
            RunDelayCallbacks();
        }

        internal static void Internal_SwitchSkin()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.Internal_SwitchSkin");
                return;
            }
            EditorGUIUtility.Internal_SwitchSkin();
        }

        static void Internal_ProjectWasLoaded() => projectWasLoaded?.Invoke();

        static bool s_HierarchyDirty;

        internal static void MarkHierarchyDirty(GameObject go)
        {
            if (go != null && !go.m_IsPrefabAsset && !SceneRegistry.IsDetached(go.m_Scene))
                s_HierarchyDirty = true;
        }

        internal static bool ConsumeHierarchyDirty()
        {
            if (!s_HierarchyDirty) return false;
            s_HierarchyDirty = false;
            return true;
        }

        internal static void Internal_CallHierarchyHasChanged()
        {
#pragma warning disable 618
            hierarchyWindowChanged?.Invoke();
#pragma warning restore 618
            hierarchyChanged?.Invoke();
        }

        static void Internal_CallProjectHasChanged()
        {
#pragma warning disable 618
            projectWindowChanged?.Invoke();
#pragma warning restore 618
            projectChanged?.Invoke();
        }

        internal static void Internal_CallSearchHasChanged()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.Internal_CallSearchHasChanged");
                return;
            }
            searchChanged?.Invoke();
        }

        internal static void Internal_CallAssetLabelsHaveChanged()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.Internal_CallAssetLabelsHaveChanged");
                return;
            }
            assetLabelsChanged?.Invoke();
        }

        internal static void Internal_CallAssetBundleNameChanged()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.Internal_CallAssetBundleNameChanged");
                return;
            }
            assetBundleNameChanged?.Invoke();
        }

        internal static void Internal_FileMenuSaved()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.Internal_FileMenuSaved");
                return;
            }
            fileMenuSaved?.Invoke();
        }

        static void Internal_CallWindowsReordered() => windowsReordered?.Invoke();

        static bool DoPressedKeysTriggerAnyShortcutHandler() => doPressedKeysTriggerAnyShortcut != null && doPressedKeysTriggerAnyShortcut();

        internal static void TogglePlaying()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.TogglePlaying");
                return;
            }
            isPlaying = !isPlaying;
            UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
        }

        static void RunEditorCallbacks()
        {
            // Each Editor update starts a frame: prefab instances take the changes made by script
            // before it (scenesave modification-timing *.frame).
            if (!isPlaying) Unbound.Runtime.PrefabRecordTiming.FrameBoundary();
            Undo.FlushDirtiness();
            ObjectChangeEvents.Publish();
            try { InternalUpdate?.Invoke(); }
            catch (Exception e) { Debug.LogException(e); }
            // The channel service's messages reach their handlers each update (channelmessages).
            UnityEditor.MPE.ChannelService.EditorUpdate();
            RunTickCallbacks();
            RunUpdateCallbacks();
            EditorWindow.TickOpenPanels();
            // delayCall runs after update: one registered by an update handler runs in the same
            // update (matches the Unity 6000.0.71f1 Editor, tests/projects/editorhooks frame1).
            RunDelayCallbacks();
        }

        internal static void RunDelayCallbacksNow() => RunDelayCallbacks();

        public static bool isPlaying
        {
            get => EditorSession.IsPlaying;
            set => EditorSession.Request(value);
        }

        public static bool isPlayingOrWillChangePlaymode => EditorSession.IsPlaying != EditorSession.WillChange;
        /// <summary>Play mode's pause: while paused, frames run only the Editor's updates (and a
        /// Step one game frame). In a window Ctrl+Shift+P toggles it, as in the Editor.</summary>
        public static bool isPaused
        {
            get => s_Paused;
            set
            {
                if (s_Paused == value) return;
                s_Paused = value;
                bool playing = EditorSession.IsPlaying;
                if (value && playing) Native.Log((int)LogType.Log, "[Unbound] Play mode paused: frames stop until EditorApplication.isPaused is false again (Ctrl+Shift+P in the window)");
                if (playing || Compat.EditorPauseEventsMeasured)
                {
                    if (Compat.EditorAppSelectionHelpersMeasured)
                    {
#pragma warning disable 618
                        playmodeStateChanged?.Invoke();
#pragma warning restore 618
                    }
                    pauseStateChanged?.Invoke(value ? PauseState.Paused : PauseState.Unpaused);
                }
            }
        }

        static bool s_StepRequested;

        internal static void ClearPlayModePause()
        {
            s_StepRequested = false;
            isPaused = false;
        }

        /// <summary>Takes a Step request: the paused game runs one frame.</summary>
        internal static bool TakeStep()
        {
            bool step = s_StepRequested;
            s_StepRequested = false;
            return step;
        }
        public static bool isCompiling => UnityEditor.Compilation.CompilationPipeline.IsCompiling;
        public static bool isUpdating => AssetDatabase.IsUpdating;
        [Unbound.EditorFaithful("no Unity Remote device is connected")]
        public static bool isRemoteConnected => false;
        [Unbound.EditorFaithful("the project is a regular one, not a temporary project")]
        public static bool isTemporaryProject => false;
        public static bool isFocused => Application.isFocused;
        public static bool isCreateFolder => false;
        public static double timeSinceStartup => Time.EditorRealtime();
        public static string applicationContentsPath => UnityInstallInfo.DataPath;
        /// <summary>The Editor's executable: <c>Editor/Unity</c>, on macOS the <c>Unity.app</c> bundle.</summary>
        public static string applicationPath => OperatingSystem.IsMacOS()
            ? System.IO.Path.GetDirectoryName(UnityInstallInfo.DataPath.TrimEnd('/'))
            : string.IsNullOrEmpty(UnityInstallInfo.DataPath)
                ? System.IO.Path.Combine("..", "Unity")
                : System.IO.Path.Combine(System.IO.Path.GetDirectoryName(UnityInstallInfo.DataPath.TrimEnd('/', '\\')) ?? "", "Unity");

        internal static string kLastOpenedScene
        {
            get
            {
                if (!Compat.EditorAppSelectionHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorApplication.kLastOpenedScene");
                    return default;
                }
                return "LastOpenedScene";
            }
        }

        [Obsolete("ScriptingRuntimeVersion has been deprecated in 2019.3 due to the removal of legacy mono")]
        public static ScriptingRuntimeVersion scriptingRuntimeVersion
        {
            get
            {
                if (!Compat.EditorAppSelectionHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorApplication.scriptingRuntimeVersion");
                    return default;
                }
                return ScriptingRuntimeVersion.Latest;
            }
        }

        internal static bool isBuildingAnyResources
        {
            get
            {
                if (!Compat.EditorAppSelectionHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorApplication.isBuildingAnyResources");
                    return default;
                }
                return false;
            }
        }

        internal static bool isPackageManagerDisabled
        {
            get
            {
                if (!Compat.EditorAppSelectionHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorApplication.isPackageManagerDisabled");
                    return default;
                }
                return false;
            }
        }

        internal static Object tagManager
        {
            get
            {
                if (!Compat.EditorAppSelectionHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorApplication.tagManager");
                    return default;
                }
                return SettingsAssets.Singleton("TagManager");
            }
        }

        internal static Object renderSettings
        {
            get
            {
                if (!Compat.EditorAppSelectionHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorApplication.renderSettings");
                    return default;
                }
                return RenderSettings.GetRenderSettings();
            }
        }

        internal static GUID buildSessionGUID
        {
            get
            {
                if (!Compat.EditorAppSelectionHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorApplication.buildSessionGUID");
                    return default;
                }
                return default;
            }
        }

        internal static bool IsInitialized()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.IsInitialized");
                return default;
            }
            return true;
        }

        internal static string GetDefaultProjectName()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.GetDefaultProjectName");
                return default;
            }
            if (isTemporaryProject) return PlayerSettings.productName;
            string root = !string.IsNullOrEmpty(ProjectInfo.ProjectRootPath)
                ? ProjectInfo.ProjectRootPath
                : !string.IsNullOrEmpty(ProjectInfo.ProjectPath)
                    ? ProjectInfo.ProjectPath
                    : Path.GetDirectoryName(Application.dataPath);
            return Path.GetFileName(root?.TrimEnd('/', '\\'));
        }

        internal static void RequestRepaintAllViews()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.RequestRepaintAllViews");
                return;
            }
            foreach (GUIView view in Resources.FindObjectsOfTypeAll(typeof(GUIView)))
                view.Repaint();
        }

        [Obsolete("Use EditorSceneManager to see which scenes are currently loaded")]
        [Unbound.EditorFaithful("Unity's obsolete setter does nothing too")]
        public static string currentScene { get => UnityEngine.SceneManagement.SceneManager.GetActiveScene().path; set { } }

        [Obsolete("Use Scene.isDirty instead. Use EditorSceneManager.GetScene API to get each open scene")]
        public static bool isSceneDirty
        {
            get
            {
                if (!Compat.EditorAppSelectionHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorApplication.isSceneDirty");
                    return default;
                }
                return EditorSceneManager.GetActiveScene().isDirty;
            }
        }

        [Obsolete("Use EditorSceneManager.LoadSceneInPlayMode instead.")]
        public static void LoadLevelInPlayMode(string path)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.LoadLevelInPlayMode");
                return;
            }
            EditorSceneManager.LoadSceneInPlayMode(path, new LoadSceneParameters { loadSceneMode = LoadSceneMode.Single });
        }

        [Obsolete("Use EditorSceneManager.LoadSceneInPlayMode instead.")]
        public static void LoadLevelAdditiveInPlayMode(string path)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.LoadLevelAdditiveInPlayMode");
                return;
            }
            EditorSceneManager.LoadSceneInPlayMode(path, new LoadSceneParameters { loadSceneMode = LoadSceneMode.Additive });
        }

        [Obsolete("Use EditorSceneManager.LoadSceneAsyncInPlayMode instead.")]
        public static AsyncOperation LoadLevelAsyncInPlayMode(string path)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.LoadLevelAsyncInPlayMode");
                return default;
            }
            return EditorSceneManager.LoadSceneAsyncInPlayMode(path, new LoadSceneParameters { loadSceneMode = LoadSceneMode.Single });
        }

        [Obsolete("Use EditorSceneManager.LoadSceneAsyncInPlayMode instead.")]
        public static AsyncOperation LoadLevelAdditiveAsyncInPlayMode(string path)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.LoadLevelAdditiveAsyncInPlayMode");
                return default;
            }
            return EditorSceneManager.LoadSceneAsyncInPlayMode(path, new LoadSceneParameters { loadSceneMode = LoadSceneMode.Additive });
        }

        [Obsolete("Use AssetDatabase.SaveAssets instead (UnityUpgradable) -> AssetDatabase.SaveAssets()", true)]
        public static void SaveAssets()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.SaveAssets");
            }
        }

        [Obsolete("Use EditorSceneManager.NewScene (NewSceneSetup.DefaultGameObjects)")]
        public static void NewScene()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.NewScene");
                return;
            }
            EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects);
        }

        [Obsolete("Use EditorSceneManager.NewScene (NewSceneSetup.EmptyScene)")]
        public static void NewEmptyScene()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.NewEmptyScene");
                return;
            }
            EditorSceneManager.NewScene(NewSceneSetup.EmptyScene);
        }

        [Obsolete("Use EditorSceneManager.OpenScene")]
        public static bool OpenScene(string path)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.OpenScene");
                return default;
            }
            if (!isPlaying)
                return EditorSceneManager.OpenScene(path).IsValid();
            throw new InvalidOperationException("EditorApplication.OpenScene() cannot be called when in the Unity Editor is in play mode.");
        }

        [Obsolete("Use EditorSceneManager.OpenScene")]
        public static void OpenSceneAdditive(string path)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.OpenSceneAdditive");
                return;
            }
            if (Application.isPlaying)
            {
                Debug.LogWarning("Exiting playmode.\n" +
                    "OpenSceneAdditive was called at a point where there was no active scene.\n" +
                    "This usually means it was called in a PostprocessScene function during scene loading or it was called during playmode.\n" +
                    "This is no longer allowed. Use SceneManager.LoadScene to load scenes at runtime or in playmode.");
            }
            var srcScene = EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
            var dstScene = EditorSceneManager.GetActiveScene();
            SceneManager.MergeScenes(srcScene, dstScene);
        }

        [Obsolete("Use EditorSceneManager.SaveScene")]
        public static bool SaveScene()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.SaveScene");
                return default;
            }
            return EditorSceneManager.SaveScene(EditorSceneManager.GetActiveScene(), "", false);
        }

        [Obsolete("Use EditorSceneManager.SaveScene")]
        public static bool SaveScene(string path)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.SaveScene");
                return default;
            }
            return EditorSceneManager.SaveScene(EditorSceneManager.GetActiveScene(), path, false);
        }

        [Obsolete("Use EditorSceneManager.SaveScene")]
        public static bool SaveScene(string path, bool saveAsCopy)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.SaveScene");
                return default;
            }
            return EditorSceneManager.SaveScene(EditorSceneManager.GetActiveScene(), path, saveAsCopy);
        }

        [Obsolete("Use EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo")]
        public static bool SaveCurrentSceneIfUserWantsTo()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.SaveCurrentSceneIfUserWantsTo");
                return default;
            }
            return EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo();
        }

        [Obsolete("This function is internal and no longer supported")]
        internal static bool SaveCurrentSceneIfUserWantsToForce()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.SaveCurrentSceneIfUserWantsToForce");
                return default;
            }
            return false;
        }

        [Obsolete("Use EditorSceneManager.MarkSceneDirty or EditorSceneManager.MarkAllScenesDirty")]
        public static void MarkSceneDirty()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.MarkSceneDirty");
                return;
            }
            EditorSceneManager.MarkSceneDirty(EditorSceneManager.GetActiveScene());
        }

        public static void ExitPlaymode() => EditorSession.Request(false);
        public static void EnterPlaymode() => EditorSession.Request(true);
        /// <summary>Runs one game frame of a paused Play mode (and pauses it if it was not).</summary>
        public static void Step()
        {
            if (!EditorSession.IsPlaying) return;
            isPaused = true;
            s_StepRequested = true;
        }
        public static void Beep() => Stubs.Ignored("EditorApplication.Beep", "plays no system sound");
        /// <summary>Requests an Edit mode script update even without a scene modification.</summary>
        public static void QueuePlayerLoopUpdate() => EditorSession.QueuePlayerLoopUpdate();

        internal static void SetSceneRepaintDirty()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.SetSceneRepaintDirty");
                return;
            }
            EditorSession.QueuePlayerLoopUpdate();
        }

        [Unbound.EditorFaithful("no Hierarchy window is open (as the batch-mode Editor)")]
        public static void RepaintHierarchyWindow()
        {
            if (Compat.EditorAppSelectionHelpersMeasured) refreshHierarchy?.Invoke();
        }

        [Unbound.EditorFaithful("no Project window is open (as the batch-mode Editor)")]
        public static void RepaintProjectWindow() { }
        [Unbound.EditorFaithful("no Animation window is open (as the batch-mode Editor)")]
        public static void RepaintAnimationWindow() { }

        [Unbound.EditorFaithful("no Hierarchy window is open (as the batch-mode Editor)")]
        public static void DirtyHierarchyWindowSorting()
        {
            if (Compat.EditorAppSelectionHelpersMeasured) dirtyHierarchySorting?.Invoke();
        }

        internal static bool ValidateMenuItem(string menuItemPath)
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.ValidateMenuItem");
                return default;
            }
            return Menu.GetEnabled(menuItemPath);
        }

        /// <summary>Runs a registered built-in, script, or dynamic menu command after validation.</summary>
        public static bool ExecuteMenuItem(string menuItemPath)
        {
            MainThreadCheck.Check("ExecuteMenuItemInternal");
            if (Compat.EditorMenusEventsMeasured && menuItemPath == null)
                throw Unbound.Runtime.MonoExceptions.NullReference();
            try
            {
                if (Menu.TryExecute(menuItemPath, out bool result)) return result;
            }
            catch (System.Reflection.TargetInvocationException error)
            {
                Debug.LogException(error.InnerException ?? error);
                return true;
            }
            catch (Exception error)
            {
                Debug.LogException(error);
                return true;
            }
            Stubs.Ignored("EditorApplication.ExecuteMenuItem", "runs registered built-in, script and dynamic commands; other built-in commands are not available");
            return false;
        }

        static int s_ReloadLocks;
        static bool s_ReloadPending, s_ReloadPendingOptimized;
        static bool s_ScriptReloadRequested;

        const string k_AssetEditingReloadError =
            "Reloading assemblies requested but can't be done because asset database editing is started. " +
            "StartAssetEditing/StopAssetEditing is recommended to only be used inside method scope. " +
            "AssetDatabase.StopAssetEditing() call(s) is missing.";

        /// <summary>The session is an Edit-mode one (<c>unbound test</c>): the Test Framework holds the
        /// reload lock for its whole run and expects a reload to resume it, which a restarted session
        /// cannot.</summary>
        internal static bool s_EditModeSession;

        /// <summary>The reload a locked session deferred (<paramref name="optimized"/>: an edit it
        /// could not patch because the code was compiled with optimizations): beforeAssemblyReload,
        /// then the session restarts (Unbound's reload of the scripts). Unbound's choices
        /// (unmeasured in the Editor): an Edit-mode session goes on with the loaded scripts, so a
        /// test run ends with its results; a session that is quitting does not restart. Tests
        /// replace it.</summary>
        internal static Action<bool> s_DeferredReload = optimized =>
        {
            if (s_EditModeSession)
            {
                Debug.LogWarning("Unbound: the scripts asked for a reload during an Edit-mode session (unbound test), which does not reload them; the run goes on with the loaded scripts");
                return;
            }
            if (PlayerLoopDriver.QuitRequested) return;
            AssemblyReloadEvents.RaiseBefore();
            Native.Call("script-reload", optimized ? "{\"optimized\":true}" : "{}");
        };

        /// <summary>Queues a domain reload without script recompilation, processed between frames
        /// once <see cref="CanReloadAssemblies"/> is true (Unity 6000.0.71f1,
        /// tests/projects/scriptreload).</summary>
        internal static void RequestScriptReload()
        {
            if (!Compat.ScriptCompilationMeasured)
            {
                Stubs.Ignored("EditorUtility.RequestScriptReload", "does not reload the scripts (they reload when their sources change)");
                return;
            }
            MainThreadCheck.Check("RequestScriptReload");
            s_ScriptReloadRequested = true;
            if (Native.IsReady) Native.Call("request-script-reload", "{}");
        }

        internal static bool IsScriptReloadRequested()
        {
            if (!Compat.ScriptCompilationMeasured) return false;
            MainThreadCheck.Check("IsScriptReloadRequested");
            return s_ScriptReloadRequested;
        }

        internal static void ClearScriptReloadRequest() => s_ScriptReloadRequested = false;

        /// <summary>Consumes a pending <see cref="RequestScriptReload"/> between frames: waits
        /// while reload locks are held, cancels with Unity's error if AssetDatabase editing is
        /// active, otherwise raises <see cref="AssemblyReloadEvents.beforeAssemblyReload"/> and
        /// asks the host to restart the session (tests/projects/scriptreload).</summary>
        internal static string ProcessScriptReload()
        {
            if (!s_ScriptReloadRequested) return "none";
            if (s_ReloadLocks > 0) return "locked";
            s_ScriptReloadRequested = false;
            if (AssetDatabase.Editing)
            {
                Debug.LogError(k_AssetEditingReloadError);
                return "blocked-by-editing";
            }
            if (s_EditModeSession)
            {
                Debug.LogWarning("Unbound: the scripts asked for a reload during an Edit-mode session (unbound test), which does not reload them; the run goes on with the loaded scripts");
                return "edit-mode-ignored";
            }
            if (PlayerLoopDriver.QuitRequested) return "quitting";
            AssemblyReloadEvents.RaiseBefore();
            return "restart-required";
        }

        /// <summary>No assembly reloads until as many unlocks: a compilation still compiles and
        /// raises its events, its reload waits for the last unlock (the Test Framework holds the lock
        /// during an Edit-mode run).</summary>
        public static void LockReloadAssemblies() => s_ReloadLocks++;

        internal static bool IsReloadLocked => s_ReloadLocks > 0;

        public static void UnlockReloadAssemblies()
        {
            if (s_ReloadLocks > 0) s_ReloadLocks--;
            if (s_ReloadLocks != 0) return;
            if (s_ReloadPending)
            {
                bool optimized = s_ReloadPendingOptimized;
                s_ReloadPending = s_ReloadPendingOptimized = false;
                s_ScriptReloadRequested = false;
                s_DeferredReload(optimized);
                return;
            }
            // A standalone RequestScriptReload deferred by LockReloadAssemblies does not fire
            // beforeAssemblyReload synchronously inside UnlockReloadAssemblies; it runs on the
            // next tick between frames (tests/projects/scriptreload round3).
            if (s_ScriptReloadRequested && Native.IsReady)
                Native.Call("request-script-reload", "{}");
        }

        internal static bool CanReloadAssemblies()
        {
            if (!Compat.EditorAppSelectionHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.CanReloadAssemblies");
                return default;
            }
            return s_ReloadLocks == 0;
        }

        /// <summary>While the reload is locked, remembers a reload asked for, for the last unlock,
        /// and answers true; else false (the caller reloads now).</summary>
        internal static bool TryDeferReload(bool optimized)
        {
            if (s_ReloadLocks == 0) return false;
            s_ReloadPending = true;
            s_ReloadPendingOptimized |= optimized;
            return true;
        }
        public static void OpenProject(string projectPath, params string[] args) =>
            Stubs.Ignored("EditorApplication.OpenProject", "does not open another project");
        /// <summary>The Editor exits with the code (the Test Framework's run result).</summary>
        public static void Exit(int returnValue) => PlayerLoopDriver.RequestQuit(returnValue, editorExit: true);
        [Unbound.EditorFaithful("the project is not a temporary one, so there is nothing to keep")]
        public static void SetTemporaryProjectKeepPath(string path) { }
        [Unbound.EditorFaithful("Unbound's Editor has no main window title (as the batch-mode Editor)")]
        public static void UpdateMainWindowTitle() { }

        static Action<ApplicationTitleDescriptor> s_UpdateMainWindowTitle;

        public static event Action<ApplicationTitleDescriptor> updateMainWindowTitle
        {
            add
            {
                if (!Compat.EditorGoCallbacksMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorApplication.updateMainWindowTitle");
                    return;
                }
                s_UpdateMainWindowTitle += value;
            }
            remove
            {
                if (!Compat.EditorGoCallbacksMeasured) return;
                s_UpdateMainWindowTitle -= value;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        internal static string GetDefaultMainWindowTitle(ApplicationTitleDescriptor desc)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.GetDefaultMainWindowTitle");
                return default;
            }
            string title = Application.platform == RuntimePlatform.OSXEditor
                ? $"{desc.activeSceneName} - {desc.projectName}"
                : $"{desc.projectName} - {desc.activeSceneName}";
            if (!string.IsNullOrEmpty(desc.targetName))
                title += $" - {desc.targetName}";
            title += $" - {desc.unityProductName} ({desc.unityVersion})";
            if (desc.codeCoverageEnabled)
                title += " " + L10n.Tr("[CODE COVERAGE]");
            return title;
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        internal static ApplicationTitleDescriptor GetApplicationTitleDescriptor()
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.GetApplicationTitleDescriptor");
                return default;
            }
            string scenePath = SceneManager.GetActiveScene().path;
            string activeSceneName = string.IsNullOrEmpty(scenePath)
                ? L10n.Tr("Untitled")
                : Path.GetFileNameWithoutExtension(scenePath);
            string unityVersion = Unsupported.IsSourceBuild() || Unsupported.IsDeveloperMode()
                ? UnityEditorInternal.InternalEditorUtility.GetUnityDisplayVersion()
                : Application.unityVersion;
            string projectName = EditorPrefs.GetBool("UseProjectPathInTitle", false)
                ? (!string.IsNullOrEmpty(Application.dataPath)
                    ? Path.GetFullPath(Path.Combine(Application.dataPath, ".."))
                    : !string.IsNullOrEmpty(ProjectInfo.ProjectRootPath)
                        ? ProjectInfo.ProjectRootPath
                        : GetDefaultProjectName())
                : GetDefaultProjectName();
            string unityProductName = UnityEditorInternal.InternalEditorUtility.GetUnityProductName();
            string targetName = BuildPipeline.GetBuildTargetGroupDisplayName(
                BuildPipeline.GetBuildTargetGroup(EditorUserBuildSettings.activeBuildTarget));
            var desc = new ApplicationTitleDescriptor(
                projectName ?? "",
                unityProductName ?? "",
                unityVersion ?? "",
                activeSceneName,
                targetName ?? "",
                false);
            desc.title = GetDefaultMainWindowTitle(desc);
            return desc;
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        internal static string BuildMainWindowTitle()
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorApplication.BuildMainWindowTitle");
                return default;
            }
            var desc = GetApplicationTitleDescriptor();
            s_UpdateMainWindowTitle?.Invoke(desc);
            return desc.title;
        }

        /// <summary>The Editor's exit, in Edit mode, before the dirty assets are saved
        /// (<see cref="Unbound.Runtime.Compat.QuitCallbacksMeasured"/>): TextMeshPro, for one, clears
        /// its dynamic font assets' data here. Invoked once as Unity's own C# does (a handler that
        /// throws stops the ones after it); the exception is logged and the exit goes on.</summary>
        internal static void Internal_Quitting()
        {
            try
            {
                quitting?.Invoke();
                if (Compat.EditorAppSelectionHelpersMeasured) editorApplicationQuit?.Invoke();
            }
            catch (Exception e) { Debug.LogException(e); }
        }

        /// <summary>Each handler runs on its own: one that throws is logged and the others still run.</summary>
        internal static void Internal_PlayModeStateChanged(PlayModeStateChange state)
        {
            if (Compat.EditorAppSelectionHelpersMeasured)
            {
#pragma warning disable 618
                var legacy = playmodeStateChanged;
#pragma warning restore 618
                if (legacy != null)
                {
                    foreach (CallbackFunction handler in legacy.GetInvocationList())
                    {
                        try { handler(); }
                        catch (TypeInitializationException e) { Debug.LogException(e.InnerException ?? e); }
                        catch (Exception e) { Debug.LogException(e); }
                    }
                }
            }
            var handlers = playModeStateChanged;
            if (handlers == null) return;
            foreach (Action<PlayModeStateChange> handler in handlers.GetInvocationList())
            {
                try { handler(state); }
                catch (TypeInitializationException e) { Debug.LogException(e.InnerException ?? e); }
                catch (Exception e) { Debug.LogException(e); }
            }
        }
    }



    /// <summary>Facts about the Unity installation the project belongs to.</summary>
    internal static class UnityInstallInfo
    {
        internal static string DataPath = "";
    }

    /// <summary>Player settings of the project, as Play mode code reads them.</summary>
    public sealed partial class PlayerSettings : Object
    {
        /// <summary>The project's names: in effect at once, saved into ProjectSettings.asset as the
        /// Editor saves settings (SettingsAssets.Edit).</summary>
        public static string companyName
        {
            get => ProjectInfo.CompanyName;
            set
            {
                ProjectInfo.CompanyName = value;
                SettingsAssets.Edit("ProjectSettings", body => body.Set("companyName", YText.Scalar(UnityYamlWriter.Scalar(value ?? ""))));
                RefreshApplicationIdentifier();
            }
        }

        public static string productName
        {
            get => ProjectInfo.ProductName;
            set
            {
                ProjectInfo.ProductName = value;
                SettingsAssets.Edit("ProjectSettings", body => body.Set("productName", YText.Scalar(UnityYamlWriter.Scalar(value ?? ""))));
                RefreshApplicationIdentifier();
            }
        }

        /// <summary>The project's GUID (ProjectSettings productGUID, hex in Unity's order: the low
        /// nibble of each byte first) (measured: tests/projects/editorload player.product_guid).</summary>
        public static Guid productGUID => s_ProductGuid;
        internal static Guid s_ProductGuid;

        internal static Guid ParseProductGuid(string hex)
        {
            if (hex == null || hex.Length != 32) return Guid.Empty;
            Span<byte> bytes = stackalloc byte[16];
            for (int i = 0; i < 16; i++)
            {
                if (!Uri.IsHexDigit(hex[2 * i]) || !Uri.IsHexDigit(hex[2 * i + 1])) return Guid.Empty;
                bytes[i] = (byte)(Uri.FromHex(hex[2 * i + 1]) << 4 | Uri.FromHex(hex[2 * i]));
            }
            return new Guid(bytes);
        }
        public static string bundleVersion
        {
            get => ProjectInfo.BundleVersion;
            set
            {
                if (Compat.ProjectBuildIdentityMeasured)
                {
                    ProjectInfo.BundleVersion = value ?? "";
                    Save("bundleVersion", value);
                }
                else ProjectInfo.BundleVersion = value;
            }
        }
        public static bool runInBackground
        {
            get => Application.runInBackground;
            set
            {
                if (!Compat.SettingsPersistenceMeasured)
                    Stubs.Ignored("UnityEditor.PlayerSettings.runInBackground", "keeps the value for the session on unmeasured Unity release families");
                else if (SettingsAssets.ReadBody("ProjectSettings") == null)
                    Stubs.Ignored("UnityEditor.PlayerSettings.runInBackground", "the project has no readable ProjectSettings.asset");
                Application.runInBackground = value;
            }
        }
        public static ColorSpace colorSpace
        {
            get => QualitySettings.activeColorSpace;
            set
            {
                if (value != QualitySettings.activeColorSpace)
                    Stubs.Ignored("PlayerSettings.colorSpace", "cannot change while playing (the project's color space stays)");
            }
        }
        static int s_DefaultScreenWidth = 1024;
        static int s_DefaultScreenHeight = 768;
        static bool s_AllowUnsafeCode;
        static bool s_StripEngineCode;
        static bool s_UseDeterministicCompilation = true;

        internal static void ResetFallbackSettings()
        {
            s_DefaultScreenWidth = 1024;
            s_DefaultScreenHeight = 768;
            s_AllowUnsafeCode = false;
            s_StripEngineCode = false;
            s_UseDeterministicCompilation = true;
            s_Preloaded = null;
            s_PreloadedRefs.Clear();
            s_SetDefines.Clear();
            s_ActiveInputHandler = 0;
            Android.ResetBuildOnlyCache();
            iOS.ResetBuildOnlyCache();
            Application.ResetRunInBackground();
        }

        /// <summary>Re-syncs cached PlayerSettings state from an updated or reverted ProjectSettings.asset body.</summary>
        internal static void SyncFromProjectSettings(YNode body)
        {
            if (body == null) return;
            s_Preloaded = null;
            s_PreloadedRefs.Clear();
            foreach (var entry in body.Get("preloadedAssets")?.Seq() ?? Array.Empty<YNode>())
            {
                long fileId = entry.Long("fileID");
                var guid = entry.Str("guid", null);
                if (fileId != 0 && !string.IsNullOrEmpty(guid)) s_PreloadedRefs.Add((guid, fileId));
            }
            s_SetDefines.Clear();
            var defines = body.Get("scriptingDefineSymbols");
            if (defines != null && defines.Kind == YKind.Map)
                for (int i = 0; i < defines.Keys.Length; i++)
                    s_SetDefines[defines.Keys[i]] = defines.Values[i].AsString() ?? "";
            s_ActiveInputHandler = body.Int("activeInputHandler", 0);
            Android.s_BundleVersionCode = body.Int("AndroidBundleVersionCode", 1);
            var buildNum = body.Get("buildNumber")?.Get("iPhone");
            iOS.s_BuildNumber = buildNum != null ? buildNum.AsString() : "1";
            iOS.s_BuildNumberSet = buildNum != null;
            Android.ResetBuildOnlyCache();
            iOS.ResetBuildOnlyCache();
        }

        public static int defaultScreenWidth
        {
            get => Compat.SettingsPersistenceMeasured && SettingsAssets.ReadBody("ProjectSettings") != null
                ? StoredInt("defaultScreenWidth", 1024) : s_DefaultScreenWidth;
            set
            {
                s_DefaultScreenWidth = value;
                if (!Compat.SettingsPersistenceMeasured)
                {
                    Stubs.Ignored("UnityEditor.PlayerSettings.defaultScreenWidth", "keeps the value for the session on unmeasured Unity release families");
                    return;
                }
                if (SettingsAssets.ReadBody("ProjectSettings") == null)
                    Stubs.Ignored("UnityEditor.PlayerSettings.defaultScreenWidth", "the project has no readable ProjectSettings.asset");
                else
                    Store("defaultScreenWidth", value);
            }
        }
        public static int defaultScreenHeight
        {
            get => Compat.SettingsPersistenceMeasured && SettingsAssets.ReadBody("ProjectSettings") != null
                ? StoredInt("defaultScreenHeight", 768) : s_DefaultScreenHeight;
            set
            {
                s_DefaultScreenHeight = value;
                if (!Compat.SettingsPersistenceMeasured)
                {
                    Stubs.Ignored("UnityEditor.PlayerSettings.defaultScreenHeight", "keeps the value for the session on unmeasured Unity release families");
                    return;
                }
                if (SettingsAssets.ReadBody("ProjectSettings") == null)
                    Stubs.Ignored("UnityEditor.PlayerSettings.defaultScreenHeight", "the project has no readable ProjectSettings.asset");
                else
                    Store("defaultScreenHeight", value);
            }
        }
        public static bool allowUnsafeCode
        {
            get => Compat.SettingsPersistenceMeasured && SettingsAssets.ReadBody("ProjectSettings") != null
                ? StoredInt("allowUnsafeCode", 0) != 0 : s_AllowUnsafeCode;
            set
            {
                s_AllowUnsafeCode = value;
                if (!Compat.SettingsPersistenceMeasured)
                {
                    Stubs.Ignored("UnityEditor.PlayerSettings.allowUnsafeCode", "keeps the value for the session on unmeasured Unity release families");
                    return;
                }
                if (SettingsAssets.ReadBody("ProjectSettings") == null)
                    Stubs.Ignored("UnityEditor.PlayerSettings.allowUnsafeCode", "the project has no readable ProjectSettings.asset");
                else
                    Store("allowUnsafeCode", value ? 1 : 0);
            }
        }
        public static bool stripEngineCode
        {
            get => Compat.SettingsPersistenceMeasured && SettingsAssets.ReadBody("ProjectSettings") != null
                ? StoredInt("stripEngineCode", 1) != 0 : s_StripEngineCode;
            set
            {
                s_StripEngineCode = value;
                if (!Compat.SettingsPersistenceMeasured)
                {
                    Stubs.Ignored("UnityEditor.PlayerSettings.stripEngineCode", "keeps the value for the session on unmeasured Unity release families");
                    return;
                }
                if (SettingsAssets.ReadBody("ProjectSettings") == null)
                    Stubs.Ignored("UnityEditor.PlayerSettings.stripEngineCode", "the project has no readable ProjectSettings.asset");
                else
                    Store("stripEngineCode", value ? 1 : 0);
            }
        }
        internal static bool UseDeterministicCompilation
        {
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            get
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.PlayerSettings.UseDeterministicCompilation");
                    return default;
                }
                return Compat.SettingsPersistenceMeasured && SettingsAssets.ReadBody("ProjectSettings") != null
                    ? StoredInt("useDeterministicCompilation", 1) != 0 : s_UseDeterministicCompilation;
            }
            [Unbound.ImplementedIn(Compat.ScriptCompilationFamily)]
            set
            {
                if (!Compat.ScriptCompilationMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.PlayerSettings.UseDeterministicCompilation");
                    return;
                }
                s_UseDeterministicCompilation = value;
                if (!Compat.SettingsPersistenceMeasured)
                {
                    Stubs.Ignored("UnityEditor.PlayerSettings.UseDeterministicCompilation", "keeps the value for the session on unmeasured Unity release families");
                    return;
                }
                if (SettingsAssets.ReadBody("ProjectSettings") == null)
                    Stubs.Ignored("UnityEditor.PlayerSettings.UseDeterministicCompilation", "the project has no readable ProjectSettings.asset");
                else
                    Store("useDeterministicCompilation", value ? 1 : 0);
            }
        }

        internal static readonly List<(string Guid, long FileId)> s_PreloadedRefs = PreloadedAssets.Refs;
        internal static Object[] s_Preloaded
        {
            get => PreloadedAssets.Loaded;
            set => PreloadedAssets.Loaded = value;
        }
        internal static void ClearPreloadedCache() => PreloadedAssets.ClearCache();

        /// <summary>The assets PlayerSettings preloads (loaded on first use). A new list is saved into
        /// ProjectSettings.asset as the Editor saves settings: by SaveAssets and at the Editor's exit
        /// in Edit mode, as references (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/scenesave settings-writes).</summary>
        public static Object[] GetPreloadedAssets()
        {
            if (s_Preloaded == null)
            {
                var list = new List<Object>();
                foreach (var (guid, fileId) in s_PreloadedRefs)
                    list.Add(AssetDatabaseRuntime.Load(guid, fileId, typeof(Object)));
                s_Preloaded = list.ToArray();
            }
            return (Object[])s_Preloaded.Clone();
        }

        public static void SetPreloadedAssets(Object[] assets)
        {
            var preloaded = (Object[])(assets ?? Array.Empty<Object>()).Clone();
            s_Preloaded = preloaded;
            SettingsAssets.Edit("ProjectSettings", body =>
            {
                var writer = new UnityYamlWriter.Writer(new System.Text.StringBuilder(), new Dictionary<Object, long>());
                var list = YText.Seq();
                foreach (var asset in preloaded) list.Items.Add(SceneFiles.FlowValue(writer.ReferenceText(asset)));
                list.Flow = list.Items.Count == 0;
                body.Set("preloadedAssets", list);
            });
        }

        // Defines set in this session, by named target.
        internal static readonly Dictionary<string, string> s_SetDefines = new Dictionary<string, string>();
        static readonly char[] s_DefineSeparators = { ';', ',', ' ' };

        /// <summary>Splits a scripting-define string on ';', ',', and ' ', dropping empty entries and
        /// preserving first-seen order without duplicates (matches Unity 6000.0.71f1).</summary>
        internal static string[] ConvertScriptingDefineStringToArray(string defineString)
        {
            if (string.IsNullOrEmpty(defineString)) return Array.Empty<string>();
            var parts = defineString.Split(s_DefineSeparators, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return Array.Empty<string>();
            var unique = new HashSet<string>(parts.Length, StringComparer.Ordinal);
            var ordered = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
                if (unique.Add(parts[i])) ordered.Add(parts[i]);
            return ordered.Count == 0 ? Array.Empty<string>() : ordered.ToArray();
        }

        /// <summary>Joins a scripting-define array into a normalized ';'-separated string (matches
        /// Unity 6000.0.71f1: throws <see cref="ArgumentNullException"/> on null, splits elements on
        /// ';', ',', and ' ', drops empty entries, and removes duplicates in order).</summary>
        internal static string ConvertScriptingDefineArrayToString(string[] defines)
        {
            if (defines == null) throw new ArgumentNullException(nameof(defines));
            if (defines.Length == 0) return "";
            var unique = new HashSet<string>(defines.Length, StringComparer.Ordinal);
            var ordered = new List<string>(defines.Length);
            for (int i = 0; i < defines.Length; i++)
            {
                var entry = defines[i];
                if (string.IsNullOrEmpty(entry)) continue;
                var parts = entry.Split(s_DefineSeparators, StringSplitOptions.RemoveEmptyEntries);
                for (int j = 0; j < parts.Length; j++)
                    if (unique.Add(parts[j])) ordered.Add(parts[j]);
            }
            return ordered.Count == 0 ? "" : string.Join(";", ordered);
        }

        /// <summary>A target's scripting defines: as set in this session, else the project's (with the
        /// ones scripts set in an earlier session of this run). Never returns null.</summary>
        public static string GetScriptingDefineSymbols(UnityEditor.Build.NamedBuildTarget buildTarget)
        {
            string name = buildTarget.TargetName ?? "";
            if (s_SetDefines.TryGetValue(name, out var set)) return set ?? "";
            return ProjectInfo.DefinesByGroup.TryGetValue(name, out var defines) && defines != null
                ? string.Join(";", defines)
                : "";
        }

        public static void GetScriptingDefineSymbols(UnityEditor.Build.NamedBuildTarget buildTarget, out string[] defines) =>
            defines = ConvertScriptingDefineStringToArray(GetScriptingDefineSymbols(buildTarget));

        [global::System.@ObsoleteAttribute("Use GetScriptingDefineSymbols(NamedBuildTarget buildTarget) instead")] public static string GetScriptingDefineSymbolsForGroup(BuildTargetGroup targetGroup) =>
            GetScriptingDefineSymbols(UnityEditor.Build.NamedBuildTarget.FromBuildTargetGroup(targetGroup));

        [global::System.@ObsoleteAttribute("Use GetScriptingDefineSymbols(NamedBuildTarget buildTarget, out string[] defines) instead")] public static void GetScriptingDefineSymbolsForGroup(BuildTargetGroup targetGroup, out string[] defines) =>
            defines = ConvertScriptingDefineStringToArray(GetScriptingDefineSymbolsForGroup(targetGroup));

        /// <summary>A target's scripting defines (saved into ProjectSettings.asset in Edit mode as
        /// the Editor saves settings; a restarted session keeps them). New defines for the active target compile the scripts with them and
        /// reload them between frames; another target's, or the same defines again, compile nothing
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/compileevents).</summary>
        public static void SetScriptingDefineSymbols(UnityEditor.Build.NamedBuildTarget buildTarget, string defines)
        {
            string name = buildTarget.TargetName ?? "";
            string before = GetScriptingDefineSymbols(buildTarget);
            string normalized = string.IsNullOrEmpty(defines) ? "" : string.Join(";", ConvertScriptingDefineStringToArray(defines));
            s_SetDefines[name] = normalized;
            // Saved into ProjectSettings.asset as the Editor saves settings (SettingsAssets.Edit).
            SettingsAssets.Edit("ProjectSettings", body =>
            {
                var map = body.Get("scriptingDefineSymbols");
                if (map == null || map.Kind != YKind.Map) return;
                map.Flow = false;
                map.Raw = null;
                SettingsAssets.SetInOrdinalOrder(map, name, YText.Scalar(UnityYamlWriter.Scalar(normalized)));
            });
            Native.Call("scripting-defines", System.Text.Json.JsonSerializer.Serialize(new { group = name, defines = normalized }));
            bool active = name == UnityEditor.Build.NamedBuildTarget.FromBuildTargetGroup(EditorUserBuildSettingsInfo.ActiveGroup).TargetName;
            if (active && !SameDefines(before, normalized)) Native.Call("request-script-compilation", "{}");
        }

        public static void SetScriptingDefineSymbols(UnityEditor.Build.NamedBuildTarget buildTarget, string[] defines)
        {
            if (defines == null) throw new ArgumentNullException(nameof(defines));
            SetScriptingDefineSymbols(buildTarget, ConvertScriptingDefineArrayToString(defines));
        }

        /// <summary>Whether two define lists hold the same defines in the same order.</summary>
        static bool SameDefines(string a, string b) =>
            ConvertScriptingDefineStringToArray(a).SequenceEqual(ConvertScriptingDefineStringToArray(b), StringComparer.Ordinal);

        [global::System.@ObsoleteAttribute("Use SetScriptingDefineSymbols(NamedBuildTarget buildTarget, string defines) instead")] public static void SetScriptingDefineSymbolsForGroup(BuildTargetGroup targetGroup, string defines) =>
            SetScriptingDefineSymbols(UnityEditor.Build.NamedBuildTarget.FromBuildTargetGroup(targetGroup), defines);

        [global::System.@ObsoleteAttribute("Use SetScriptingDefineSymbols(NamedBuildTarget buildTarget, string[] defines) instead")] public static void SetScriptingDefineSymbolsForGroup(BuildTargetGroup targetGroup, string[] defines) =>
            SetScriptingDefineSymbols(UnityEditor.Build.NamedBuildTarget.FromBuildTargetGroup(targetGroup), defines);

        internal static string GetScriptingDefineSymbols_Internal(PlayerSettings instance, string buildTargetName) =>
            GetScriptingDefineSymbols(new UnityEditor.Build.NamedBuildTarget(buildTargetName ?? ""));

        internal static void SetScriptingDefineSymbols_Internal(PlayerSettings instance, string buildTargetName, string defines) =>
            SetScriptingDefineSymbols(new UnityEditor.Build.NamedBuildTarget(buildTargetName ?? ""), defines);

        public partial class Android
        {
            internal static int s_BundleVersionCode = 1;

            public static int bundleVersionCode
            {
                get => Compat.ProjectBuildIdentityMeasured
                    ? StoredInt("AndroidBundleVersionCode", s_BundleVersionCode)
                    : s_BundleVersionCode;
                set
                {
                    s_BundleVersionCode = value;
                    if (Compat.ProjectBuildIdentityMeasured) Store("AndroidBundleVersionCode", value);
                }
            }
        }
    }

    /// <summary>EditorUtility as Play mode code uses it.</summary>
    public partial class EditorUtility
    {
        public static bool IsPersistent(Object target) => target != null && target.IsPersistentAsset;
        [Unbound.EditorFaithful("no window shows a progress bar (as the batch-mode Editor)")]
        public static void DisplayProgressBar(string title, string info, float progress) { }
        [Unbound.EditorFaithful("no window shows a progress bar (as the batch-mode Editor): nobody cancels it")]
        public static bool DisplayCancelableProgressBar(string title, string info, float progress) => false;
        [Unbound.EditorFaithful("no window shows a progress bar (as the batch-mode Editor)")]
        public static void ClearProgressBar() { }
        public static Object InstanceIDToObject(int instanceID) => AssetDatabaseRuntime.FindOrReloadById(instanceID);
        public static void UnloadUnusedAssetsImmediate() => Resources.UnloadUnusedAssetsInternal();
        public static void UnloadUnusedAssetsImmediate(bool includeMonoReferencesAsRoots) => Resources.UnloadUnusedAssetsInternal();
        public static void CopySerialized(Object source, Object dest)
        {
            if (source != null && dest != null) new SerializedCopier(o => o).CopyScriptObject(source, dest);
        }
        [Unbound.EditorFaithful("no Project window is open (as the batch-mode Editor)")]
        public static void FocusProjectWindow() { }
        public static void RevealInFinder(string path) => Stubs.Ignored("EditorUtility.RevealInFinder", "opens no file manager");
    }
}

namespace UnityEditor.Build
{
    public readonly partial struct NamedBuildTarget : IEquatable<NamedBuildTarget>, IComparable<NamedBuildTarget>
    {
        public string TargetName { get; }

        internal NamedBuildTarget(string name) { TargetName = name; }

        public static readonly NamedBuildTarget Unknown = new NamedBuildTarget("");
        public static readonly NamedBuildTarget Standalone = new NamedBuildTarget("Standalone");
        public static readonly NamedBuildTarget Server = new NamedBuildTarget("Server");
        public static readonly NamedBuildTarget iOS = new NamedBuildTarget("iPhone");
        public static readonly NamedBuildTarget Android = new NamedBuildTarget("Android");
        public static readonly NamedBuildTarget WebGL = new NamedBuildTarget("WebGL");
        public static readonly NamedBuildTarget WindowsStoreApps = new NamedBuildTarget("Windows Store Apps");
        public static readonly NamedBuildTarget PS4 = new NamedBuildTarget("PS4");
        public static readonly NamedBuildTarget PS5 = new NamedBuildTarget("PS5");
        public static readonly NamedBuildTarget XboxOne = new NamedBuildTarget("XboxOne");
        public static readonly NamedBuildTarget tvOS = new NamedBuildTarget("tvOS");
        public static readonly NamedBuildTarget VisionOS = new NamedBuildTarget("VisionOS");
        public static readonly NamedBuildTarget NintendoSwitch = new NamedBuildTarget("Nintendo Switch");
        public static readonly NamedBuildTarget NintendoSwitch2 = new NamedBuildTarget("Nintendo Switch 2");
        [global::System.@ObsoleteAttribute("Stadia has been removed in 2023.1")]
        public static readonly NamedBuildTarget Stadia = new NamedBuildTarget("Stadia");
        public static readonly NamedBuildTarget LinuxHeadlessSimulation = new NamedBuildTarget("LinuxHeadlessSimulation");
        [global::System.@ObsoleteAttribute("CloudRendering is deprecated, please use LinuxHeadlessSimulation (UnityUpgradable) -> LinuxHeadlessSimulation", false)]
        public static readonly NamedBuildTarget CloudRendering = LinuxHeadlessSimulation;
        public static readonly NamedBuildTarget EmbeddedLinux = new NamedBuildTarget("EmbeddedLinux");
        public static readonly NamedBuildTarget QNX = new NamedBuildTarget("QNX");

        /// <summary>The release's named target of each platform group; other groups have none.</summary>
        public static NamedBuildTarget FromBuildTargetGroup(BuildTargetGroup buildTargetGroup) => buildTargetGroup switch
        {
            BuildTargetGroup.Unknown => Unknown,
            BuildTargetGroup.Standalone => Standalone,
            BuildTargetGroup.iOS => iOS,
            BuildTargetGroup.Android => Android,
            BuildTargetGroup.WebGL => WebGL,
            BuildTargetGroup.WSA => WindowsStoreApps,
            BuildTargetGroup.PS4 => PS4,
            BuildTargetGroup.XboxOne => XboxOne,
            BuildTargetGroup.tvOS => tvOS,
            BuildTargetGroup.VisionOS => VisionOS,
            BuildTargetGroup.Switch => NintendoSwitch,
            BuildTargetGroup.Switch2 => NintendoSwitch2,
            BuildTargetGroup.LinuxHeadlessSimulation => LinuxHeadlessSimulation,
            BuildTargetGroup.EmbeddedLinux => EmbeddedLinux,
            BuildTargetGroup.QNX => QNX,
            BuildTargetGroup.GameCoreXboxSeries => new NamedBuildTarget("GameCoreScarlett"),
            BuildTargetGroup.GameCoreXboxOne => new NamedBuildTarget("GameCoreXboxOne"),
            BuildTargetGroup.PS5 => PS5,
            BuildTargetGroup.Kepler => new NamedBuildTarget("Kepler"),
            _ => throw new ArgumentException($"There is no a valid NamedBuildTarget for BuildTargetGroup '{buildTargetGroup}'"),
        };

        /// <summary>The platform group a named target builds for: Server's is Standalone, every
        /// other target's the group <see cref="FromBuildTargetGroup"/> names it by.</summary>
        public BuildTargetGroup ToBuildTargetGroup()
        {
            if (TargetName == Server.TargetName) return BuildTargetGroup.Standalone;
            switch (TargetName)
            {
                case "": return BuildTargetGroup.Unknown;
                case "iPhone": return BuildTargetGroup.iOS;
                case "Windows Store Apps": return BuildTargetGroup.WSA;
                case "Nintendo Switch": return BuildTargetGroup.Switch;
                case "Nintendo Switch 2": return BuildTargetGroup.Switch2;
                case "GameCoreScarlett": return BuildTargetGroup.GameCoreXboxSeries;
            }
            return Enum.TryParse<BuildTargetGroup>(TargetName, out var g) ? g : BuildTargetGroup.Unknown;
        }

        public bool Equals(NamedBuildTarget other) => TargetName == other.TargetName;
        public override bool Equals(object obj) => obj is NamedBuildTarget other && Equals(other);
        public override int GetHashCode() => TargetName.GetHashCode();
        public int CompareTo(NamedBuildTarget other) => TargetName.CompareTo(other.TargetName);
        public static bool operator ==(NamedBuildTarget lhs, NamedBuildTarget rhs) => lhs.Equals(rhs);
        public static bool operator !=(NamedBuildTarget lhs, NamedBuildTarget rhs) => !lhs.Equals(rhs);
    }
}
