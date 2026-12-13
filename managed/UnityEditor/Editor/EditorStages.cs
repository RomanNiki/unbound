using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityEditor.SceneManagement
{
    /// <summary>An editing stage (the main scenes, prefab mode).</summary>
    public abstract partial class Stage : ScriptableObject
    {
        internal static readonly List<Stage> s_AllStages = new List<Stage>();
        internal static ReadOnlyCollection<Stage> allStages => s_AllStages.AsReadOnly();

        internal bool opened { get; set; }

        internal virtual bool isValid => true;

        internal virtual bool isAssetMissing => false;

        internal abstract int sceneCount { get; }

        internal abstract Scene GetSceneAt(int index);

        [Unbound.EditorFaithful("a stage of no asset (the main stage) has no asset path; Prefab mode's has its prefab's")]
        public virtual string assetPath => "";

        public virtual StageHandle stageHandle => StageHandle.Main;

        /// <summary>A stage is the Editor's own object: hidden and never saved (a new MainStage reads
        /// hideFlags HideAndDontSave in the 6000.0.71f1 Editor, tests/projects/defaultstate; which
        /// callback sets it is not measured).</summary>
        protected virtual void OnEnable()
        {
            if (Unbound.Runtime.Compat.DefaultConstructorStateMeasured) hideFlags = HideFlags.HideAndDontSave;
            if (!s_AllStages.Contains(this)) s_AllStages.Add(this);
        }

        protected virtual void OnDisable()
        {
            s_AllStages.Remove(this);
        }

        private void OnDestroy()
        {
            s_AllStages.Remove(this);
            if (opened)
            {
                OnCloseStage();
                opened = false;
            }
        }

        protected internal abstract bool OnOpenStage();

        protected abstract void OnCloseStage();

        [Unbound.EditorFaithful("Unity's Stage base OnReturnToStage is a virtual no-op hook")]
        protected internal virtual void OnReturnToStage() { }

        internal virtual Stage GetContextStage() => this;

        internal virtual bool AskUserToSaveModifiedStageBeforeSwitchingStage() => true;

        internal virtual bool SupportsSaving() => false;

        internal virtual bool hasUnsavedChanges => false;

        internal virtual bool Save()
        {
            if (!SupportsSaving() || !hasUnsavedChanges)
                return true;
            throw new NotImplementedException("Save is not implemented for stage: " + GetType().Name);
        }

        internal virtual void DiscardChanges()
        {
            if (!SupportsSaving() || !hasUnsavedChanges)
                return;
            throw new NotImplementedException("DiscardChanges is not implemented for stage: " + GetType().Name);
        }

        internal virtual string GetErrorMessage() => null;

        internal virtual void Tick() { }

        /// <summary>Puts a root GameObject in one of the stage's scenes.</summary>
        internal abstract void PlaceGameObjectInStage(GameObject rootGameObject);

        internal virtual ulong GetSceneCullingMask() => SceneCullingMasks.DefaultSceneCullingMask;

        public virtual ulong GetCombinedSceneCullingMaskForCamera() => GetSceneCullingMask();

        /// <summary>The first component of the type in the stage's scenes (inactive objects included).</summary>
        public T FindComponentOfType<T>() where T : Component => stageHandle.FindComponentOfType<T>();

        /// <summary>The components of the type in the stage's scenes, inactive objects included.</summary>
        public T[] FindComponentsOfType<T>() where T : Component => stageHandle.FindComponentsOfType<T>();
    }

    /// <summary>The scene culling mask bits of the release (its declarations).</summary>
    public static partial class SceneCullingMasks
    {
        public const ulong DefaultSceneCullingMask = 16140901064495857664UL;
        public const ulong GameViewObjects = 9223372036854775808UL;
        public const ulong MainStageSceneViewObjects = 6917529027641081856UL;
        internal const ulong MainStageExcludingPrefabInstanceObjectsOpenInPrefabMode = 4611686018427387904UL;
        internal const ulong MainStagePrefabInstanceObjectsOpenInPrefabMode = 2305843009213693952UL;
        internal const ulong PrefabStagePrefabInstanceObjectsOpenInPrefabMode = 1152921504606846976UL;
    }

    /// <summary>The main stage: the scenes open in the Editor, whose cameras cull with the main
    /// stage's Scene view mask (measured: tests/projects/scenesave cull.combined).</summary>
    public sealed partial class MainStage : Stage
    {
        static MainStage s_Instance;

        internal static MainStage CreateMainStage()
        {
            var stage = CreateInstance<MainStage>();
            stage.hideFlags = HideFlags.HideAndDontSave;
            stage.name = "MainStage";
            return stage;
        }

        internal static MainStage Instance => s_Instance != null ? s_Instance : s_Instance = CreateMainStage();

        internal override int sceneCount => SceneManager.sceneCount;

        internal override Scene GetSceneAt(int index) => SceneManager.GetSceneAt(index);

        internal override ulong GetSceneCullingMask() => SceneCullingMasks.MainStageSceneViewObjects;

        [Unbound.EditorFaithful("MainStage is always open in Unity's MainStage.OnOpenStage (returns true)")]
        protected internal override bool OnOpenStage() => true;

        protected override void OnCloseStage()
        {
            Debug.LogError("The MainStage should not be destroyed. This is not supported.");
        }

        /// <summary>A root not in the main stage goes to the active scene; one that already belongs
        /// to the main stage (including persistent prefab assets) stays, as does a GameObject with a
        /// parent or none (measured: tests/projects/scenesave stage.place*, sceneprefabrest
        /// stage.handle.defaultScene).</summary>
        internal override void PlaceGameObjectInStage(GameObject rootGameObject)
        {
            if (rootGameObject == null) return;
            if (rootGameObject.transform.parent != null)
                throw new ArgumentException("GameObject must be a root GameObject.", nameof(rootGameObject));
            if (StageUtility.GetStageHandle(rootGameObject) != StageUtility.GetMainStageHandle())
                SceneManager.MoveGameObjectToScene(rootGameObject, SceneManager.GetActiveScene());
        }
    }

    /// <summary>A stage backed by a single preview scene (such as Prefab mode).</summary>
    public abstract partial class PreviewSceneStage : Stage
    {
        public Scene scene { get; protected set; }

        public override StageHandle stageHandle => StageHandle.GetStageHandle(scene);

        internal override int sceneCount => 1;

        internal override Scene GetSceneAt(int index) =>
            index == 0 ? scene : throw new IndexOutOfRangeException("PreviewSceneStage only has 1 scene.");

        internal override ulong GetSceneCullingMask() => EditorSceneManager.GetSceneCullingMask(scene);

        protected internal override bool OnOpenStage()
        {
            if (!scene.IsValid())
                scene = EditorSceneManager.NewPreviewScene();
            return scene.IsValid();
        }

        protected override void OnCloseStage()
        {
            if (scene.IsValid())
            {
                EditorSceneManager.ClosePreviewScene(scene);
                scene = default;
            }
        }

        internal override void PlaceGameObjectInStage(GameObject rootGameObject)
        {
            if (rootGameObject != null && rootGameObject.transform.parent == null && scene.IsValid() && rootGameObject.scene != scene)
                SceneManager.MoveGameObjectToScene(rootGameObject, scene);
        }
    }

    /// <summary>Prefab mode stage for editing a prefab asset in isolation or in context.</summary>
    [global::System.Serializable]
    public sealed partial class PrefabStage : PreviewSceneStage
    {
        public static event Action<PrefabStage> prefabStageDirtied;
        internal static event Action<PrefabStage> prefabStageSavedAsNewPrefab;
        internal static event Action<PrefabStage> prefabStageReloaded;

        internal static List<PrefabStage> m_AllPrefabStages = new List<PrefabStage>();
        internal static ReadOnlyCollection<PrefabStage> allPrefabStages => m_AllPrefabStages.AsReadOnly();

        GameObject m_ContentsRoot;
        GameObject m_OpenedFromInstanceObject;
        GameObject m_OpenedFromInstanceRoot;
        Stage m_ContextStage;
        Mode m_Mode;
        int m_InitialSceneDirtyID;
        bool m_HasContextPoseOverride;
        Vector3 m_OriginalRootLocalPosition;
        Quaternion m_OriginalRootLocalRotation;
        Vector3 m_OriginalRootLocalScale;
        // A PrefabStage made with CreateInstance has no asset path: null (6000.0.71f1 Editor,
        // tests/projects/defaultstate); unmeasured releases keep "".
        string m_AssetPath = Unbound.Runtime.Compat.DefaultConstructorStateMeasured ? null : "";

        public enum Mode
        {
            InIsolation = 0,
            InContext = 1,
        }

        public GameObject prefabContentsRoot
        {
            get
            {
                if (m_ContentsRoot == null)
                    throw new InvalidOperationException("Requesting 'prefabContentsRoot' from Awake and OnEnable is not supported");
                return m_ContentsRoot;
            }
        }

        public GameObject openedFromInstanceObject => m_OpenedFromInstanceObject;

        public GameObject openedFromInstanceRoot => m_OpenedFromInstanceRoot;

        public Mode mode => m_Mode;

        public override string assetPath => m_AssetPath;

        [Obsolete("prefabAssetPath has been deprecated. Use assetPath instead.")]
        public string prefabAssetPath => m_AssetPath;

        internal override bool isValid => m_ContentsRoot != null && scene.IsValid() && m_ContentsRoot.scene == scene;

        internal override bool isAssetMissing => string.IsNullOrEmpty(m_AssetPath) || AssetDatabase.LoadMainAssetAtPath(m_AssetPath) == null;

        internal override bool SupportsSaving() => true;

        internal override bool hasUnsavedChanges => scene.IsValid() && scene.dirtyID != m_InitialSceneDirtyID;

        internal bool HasContextPoseOverride => m_HasContextPoseOverride;

        internal void MarkStageDirty(bool triggerAutoSave = false)
        {
            if (!isValid) return;
            EditorSceneManager.MarkSceneDirty(scene);
            prefabStageDirtied?.Invoke(this);
            if (triggerAutoSave && StageNavigationManager.instance.autoSave && hasUnsavedChanges)
                Save();
        }

        internal override bool Save()
        {
            if (!isValid || string.IsNullOrEmpty(m_AssetPath)) return false;
            prefabSaving?.Invoke(m_ContentsRoot);
            bool saved;
            if (m_HasContextPoseOverride && m_ContentsRoot != null && !m_ContentsRoot.m_Destroyed)
            {
                var tr = m_ContentsRoot.transform;
                Vector3 ctxPos = tr.localPosition;
                Quaternion ctxRot = tr.localRotation;
                Vector3 ctxScale = tr.localScale;
                tr.localPosition = m_OriginalRootLocalPosition;
                tr.localRotation = m_OriginalRootLocalRotation;
                tr.localScale = m_OriginalRootLocalScale;
                try
                {
                    PrefabUtility.SaveAsPrefabAsset(m_ContentsRoot, m_AssetPath, out saved);
                }
                finally
                {
                    tr.localPosition = ctxPos;
                    tr.localRotation = ctxRot;
                    tr.localScale = ctxScale;
                }
            }
            else
            {
                PrefabUtility.SaveAsPrefabAsset(m_ContentsRoot, m_AssetPath, out saved);
            }
            if (saved)
            {
                m_InitialSceneDirtyID = scene.dirtyID;
                var sd = scene.Data;
                if (sd != null) sd.IsDirty = false;
                prefabSaved?.Invoke(m_ContentsRoot);
            }
            return saved;
        }

        internal override void DiscardChanges()
        {
            if (!scene.IsValid()) return;
            m_InitialSceneDirtyID = scene.dirtyID;
            var sd = scene.Data;
            if (sd != null) sd.IsDirty = false;
        }

        public override ulong GetCombinedSceneCullingMaskForCamera()
        {
            if (m_Mode == Mode.InIsolation)
                return GetSceneCullingMask();

            if (m_Mode == Mode.InContext)
            {
                var stageHistory = StageNavigationManager.instance.stageHistory;
                if (stageHistory.Count > 0 && ReferenceEquals(this, stageHistory[stageHistory.Count - 1]))
                {
                    ulong mask = GetSceneCullingMask();
                    for (int i = stageHistory.Count - 2; i >= 0; i--)
                    {
                        var stage = stageHistory[i];
                        if (stage != null)
                        {
                            mask |= stage.GetSceneCullingMask();
                            if (stage is PrefabStage prefabStage && prefabStage.mode != Mode.InContext)
                                break;
                        }
                    }
                    mask &= ~(SceneCullingMasks.MainStagePrefabInstanceObjectsOpenInPrefabMode
                        | SceneCullingMasks.PrefabStagePrefabInstanceObjectsOpenInPrefabMode);
                    return mask;
                }
                Debug.LogError("We should only call GetOverrideSceneCullingMask() for the current stage");
                return 0;
            }

            Debug.LogError("Unhandled PrefabStage.Mode");
            return 0;
        }

        internal override Stage GetContextStage() => m_ContextStage != null ? m_ContextStage : this;

        internal static PrefabStage CreatePrefabStage(string prefabAssetPath, GameObject openedFromInstanceObject, Mode prefabStageMode, Stage contextStage)
        {
            var matchedRoot = FindMatchingInstanceRoot(openedFromInstanceObject, prefabAssetPath);
            var stage = CreateInstance<PrefabStage>();
            stage.m_AssetPath = prefabAssetPath;
            stage.m_OpenedFromInstanceObject = openedFromInstanceObject;
            stage.m_OpenedFromInstanceRoot = matchedRoot;
            stage.m_Mode = prefabStageMode;
            stage.m_ContextStage = prefabStageMode == Mode.InContext ? contextStage : null;
            return stage;
        }

        static GameObject FindSourceAtPath(GameObject obj, string prefabAssetPath)
        {
            var source = PrefabUtility.GetCorrespondingObjectFromSource(obj);
            for (int depth = 0; depth < 64 && source != null; depth++)
            {
                if (string.Equals(AssetDatabase.GetAssetPath(source), prefabAssetPath, StringComparison.OrdinalIgnoreCase))
                    return source;
                source = PrefabUtility.GetCorrespondingObjectFromSource(source);
            }
            return null;
        }

        static GameObject FindMatchingInstanceRoot(GameObject instanceObj, string prefabAssetPath)
        {
            if (instanceObj == null) return null;
            if (FindSourceAtPath(instanceObj, prefabAssetPath) == null)
                throw new ArgumentException($"'prefabInstanceObject' is not related to the Prefab at path: '{prefabAssetPath}'", nameof(instanceObj));
            var tr = instanceObj.transform;
            while (tr != null)
            {
                var src = FindSourceAtPath(tr.gameObject, prefabAssetPath);
                if (src != null && src.transform.parent == null)
                    return tr.gameObject;
                tr = tr.parent;
            }
            throw new ArgumentException($"'prefabInstanceObject' is not related to the Prefab at path: '{prefabAssetPath}'", nameof(instanceObj));
        }

        protected override void OnEnable()
        {
            base.OnEnable();
            if (!m_AllPrefabStages.Contains(this))
                m_AllPrefabStages.Add(this);
        }

        protected override void OnDisable()
        {
            m_AllPrefabStages.Remove(this);
            base.OnDisable();
        }

        [Unbound.EditorFaithful("re-entering an open PrefabStage returns to its loaded preview scene")]
        protected internal override void OnReturnToStage() { }

        [Unbound.EditorFaithful("headless/batch Unbound does not show interactive save-modified-stage prompts")]
        internal override bool AskUserToSaveModifiedStageBeforeSwitchingStage() => true;

        internal override void PlaceGameObjectInStage(GameObject rootGameObject)
        {
            if (isValid && rootGameObject != null && rootGameObject.transform.parent == null && rootGameObject != m_ContentsRoot)
                rootGameObject.transform.SetParent(m_ContentsRoot.transform, true);
        }

        protected internal override bool OnOpenStage()
        {
            var relPath = SceneFiles.ProjectRelative(m_AssetPath);
            var file = PrefabAssets.FileAt(relPath);
            if (file == null) return false;
            m_ContentsRoot = PrefabContents.Load(file, relPath, s => scene = s, scenePath: "");
            if (m_ContentsRoot == null) return false;
            if (!scene.IsValid()) scene = m_ContentsRoot.scene;
            if (!isValid) return false;
            if (m_Mode == Mode.InContext && m_OpenedFromInstanceRoot != null && !m_OpenedFromInstanceRoot.m_Destroyed)
            {
                StageUtility.SetPrefabInstanceHiddenForInContextEditing(m_OpenedFromInstanceRoot, true);
                var tr = m_ContentsRoot.transform;
                var instTr = m_OpenedFromInstanceRoot.transform;
                m_OriginalRootLocalPosition = tr.localPosition;
                m_OriginalRootLocalRotation = tr.localRotation;
                m_OriginalRootLocalScale = tr.localScale;
                m_HasContextPoseOverride = true;
                tr.position = instTr.position;
                tr.rotation = instTr.rotation;
                tr.localScale = instTr.lossyScale;
            }
            m_InitialSceneDirtyID = scene.dirtyID;
            var sd = scene.Data;
            if (sd != null) sd.IsDirty = false;
            prefabStageOpened?.Invoke(this);
            return true;
        }

        protected override void OnCloseStage()
        {
            try
            {
                if (isValid)
                    prefabStageClosing?.Invoke(this);
            }
            finally
            {
                if (m_Mode == Mode.InContext && !ReferenceEquals(m_OpenedFromInstanceRoot, null))
                    StageUtility.SetPrefabInstanceHiddenForInContextEditing(m_OpenedFromInstanceRoot, false);
                if (m_ContentsRoot != null && (!scene.IsValid() || m_ContentsRoot.scene != scene))
                    DestroyImmediate(m_ContentsRoot);
                m_ContentsRoot = null;
                m_OpenedFromInstanceObject = null;
                m_OpenedFromInstanceRoot = null;
                m_ContextStage = null;
                m_AssetPath = null;
                m_HasContextPoseOverride = false;
                if (scene.IsValid())
                {
                    EditorSceneManager.ClosePreviewScene(scene);
                    scene = default;
                }
            }
        }

        internal static void RemoveDomainDelegates(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            prefabStageOpened = StageNavigationManager.StripDelegate(prefabStageOpened, oldContext);
            prefabStageClosing = StageNavigationManager.StripDelegate(prefabStageClosing, oldContext);
            prefabSaving = StageNavigationManager.StripDelegate(prefabSaving, oldContext);
            prefabSaved = StageNavigationManager.StripDelegate(prefabSaved, oldContext);
            prefabStageDirtied = StageNavigationManager.StripDelegate(prefabStageDirtied, oldContext);
            prefabStageSavedAsNewPrefab = StageNavigationManager.StripDelegate(prefabStageSavedAsNewPrefab, oldContext);
            prefabStageReloaded = StageNavigationManager.StripDelegate(prefabStageReloaded, oldContext);
        }

        /// <summary>Whether the GameObject is the prefab's contents root or below it.</summary>
        public bool IsPartOfPrefabContents(GameObject gameObject) =>
            gameObject != null && m_ContentsRoot != null && gameObject.transform.IsChildOf(m_ContentsRoot.transform);
    }

    [Serializable]
    internal partial class StageNavigationHistory
    {
        [SerializeField]
        List<Stage> m_History = new List<Stage>();
        [SerializeField]
        int m_CurrentIndex = -1;

        internal StageNavigationHistory() { }

        internal void Init()
        {
            SetMainStage(MainStage.Instance);
        }

        public Stage currentStage
        {
            get
            {
                if (m_CurrentIndex < 0 || m_CurrentIndex >= m_History.Count)
                    throw new InvalidOperationException("StageNavigationHistory has not been initialized yet.");
                if (m_History[m_CurrentIndex] == null)
                    throw new InvalidOperationException("StageNavigationHistory is missing a stage at index: " + m_CurrentIndex);
                return m_History[m_CurrentIndex];
            }
        }

        public List<Stage> GetHistory() => m_History;

        public List<Stage> ClearHistory()
        {
            var removed = new List<Stage>();
            if (m_History.Count > 1)
            {
                removed = m_History.GetRange(1, m_History.Count - 1);
                m_History.RemoveRange(1, m_History.Count - 1);
                m_CurrentIndex = 0;
            }
            return removed;
        }

        public void AddStage(Stage stage)
        {
            m_History.Add(stage);
            m_CurrentIndex = m_History.Count - 1;
        }

        public List<Stage> ClearForwardHistoryAfterCurrentStage()
        {
            if (m_CurrentIndex >= 0 && m_CurrentIndex + 1 < m_History.Count)
            {
                int start = m_CurrentIndex + 1;
                int count = m_History.Count - start;
                var removed = m_History.GetRange(start, count);
                m_History.RemoveRange(start, count);
                return removed;
            }
            return new List<Stage>();
        }

        public List<Stage> ClearForwardHistoryAndAddItem(Stage stage)
        {
            if (stage == currentStage) return new List<Stage>();
            var removed = ClearForwardHistoryAfterCurrentStage();
            AddStage(stage);
            return removed;
        }

        public bool TrySetToIndexOfItem(Stage stage)
        {
            for (int i = 0; i < m_History.Count; i++)
            {
                if (m_History[i] == stage)
                {
                    m_CurrentIndex = i;
                    return true;
                }
            }
            return false;
        }

        public int GetStageCount() => m_History.Count;
        public bool CanGoForward() => m_History.Count > 1 && m_CurrentIndex < m_History.Count - 1;
        public bool CanGoBackward() => m_History.Count > 1 && m_CurrentIndex > 0;
        public Stage GetPrevious() => CanGoBackward() ? m_History[m_CurrentIndex - 1] : null;
        public Stage GetNext() => CanGoForward() ? m_History[m_CurrentIndex + 1] : null;

        internal MainStage GetMainStage()
        {
            if (m_History.Count == 0 || m_History[0] == null)
                SetMainStage(MainStage.Instance);
            return (MainStage)m_History[0];
        }

        void SetMainStage(MainStage mainStage)
        {
            if (mainStage == null) throw new ArgumentNullException(nameof(mainStage));
            mainStage.opened = true;
            if (m_History.Count == 0)
            {
                m_History.Add(mainStage);
                m_CurrentIndex = 0;
            }
            else
            {
                m_History[0] = mainStage;
                if (m_CurrentIndex < 0) m_CurrentIndex = 0;
            }
        }
    }

    internal partial class StageNavigationManager : ScriptableSingleton<StageNavigationManager>
    {
        static StageNavigationManager s_CreatedInstance;

        StageNavigationHistory m_NavigationHistory;
        bool m_AutoSave = true;
        bool m_ShowOverrides;
        StageUtility.ContextRenderMode m_ContextRenderMode = StageUtility.ContextRenderMode.GreyedOut;
        readonly Analytics m_Analytics = new Analytics();

        public event Action<Stage, Stage> stageChanging;
        public event Action<Stage, Stage> stageChanged;
        public event Action<Stage> beforeSwitchingAwayFromStage;
        public event Action<Stage> afterSuccessfullySwitchedToStage;

        public StageNavigationManager() { }

        internal static void ClearDomainState(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            RemoveDomainDelegates(oldContext);
            PrefabStage.RemoveDomainDelegates(oldContext);
            var mgr = s_CreatedInstance;
            if (mgr != null && mgr.m_NavigationHistory != null && mgr.stageHistory.Count > 1)
            {
                var removed = mgr.m_NavigationHistory.ClearHistory();
                mgr.m_NavigationHistory.TrySetToIndexOfItem(mgr.mainStage);
                DeleteStagesInReverseOrder(removed, mgr.mainStage);
            }
            for (int i = Stage.s_AllStages.Count - 1; i >= 0; i--)
            {
                var st = Stage.s_AllStages[i];
                if (st == null || GameDomain.BelongsTo(st.GetType(), oldContext))
                    Stage.s_AllStages.RemoveAt(i);
            }
            StageUtility.ClearDomainState();
        }

        internal static void RemoveDomainDelegates(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            var mgr = s_CreatedInstance;
            if (mgr == null || oldContext == null) return;
            mgr.stageChanging = StripDelegate(mgr.stageChanging, oldContext);
            mgr.stageChanged = StripDelegate(mgr.stageChanged, oldContext);
            mgr.beforeSwitchingAwayFromStage = StripDelegate(mgr.beforeSwitchingAwayFromStage, oldContext);
            mgr.afterSuccessfullySwitchedToStage = StripDelegate(mgr.afterSuccessfullySwitchedToStage, oldContext);
        }

        internal static T StripDelegate<T>(T current, System.Runtime.Loader.AssemblyLoadContext oldContext) where T : Delegate
        {
            if (current == null) return null;
            Delegate kept = null;
            foreach (var item in current.GetInvocationList())
            {
                if (GameDomain.BelongsTo(item, oldContext)) continue;
                kept = Delegate.Combine(kept, item);
            }
            return (T)kept;
        }

        StageNavigationHistory History
        {
            get
            {
                if (m_NavigationHistory == null)
                {
                    m_NavigationHistory = new StageNavigationHistory();
                    m_NavigationHistory.Init();
                }
                return m_NavigationHistory;
            }
        }

        void OnEnable()
        {
            s_CreatedInstance ??= this;
            _ = History;
            EditorSceneManager.sceneOpened += OnSceneOpened;
            EditorSceneManager.newSceneCreated += OnNewSceneCreated;
        }

        void OnDisable()
        {
            if (ReferenceEquals(s_CreatedInstance, this)) s_CreatedInstance = null;
            EditorSceneManager.sceneOpened -= OnSceneOpened;
            EditorSceneManager.newSceneCreated -= OnNewSceneCreated;
        }

        void OnSceneOpened(Scene scene, OpenSceneMode mode)
        {
            if (currentStage is not MainStage)
                GoToMainStage(Analytics.ChangeType.GoToMainViaSceneOpened);
        }

        void OnNewSceneCreated(Scene scene, NewSceneSetup setup, NewSceneMode mode)
        {
            if (currentStage is not MainStage)
                GoToMainStage(Analytics.ChangeType.GoToMainViaNewSceneCreated);
        }

        internal Stage currentStage => History.currentStage;
        internal MainStage mainStage => History.GetMainStage();
        internal List<Stage> stageHistory => History.GetHistory();
        internal bool autoSave { get => m_AutoSave; set => m_AutoSave = value; }
        internal bool showOverrides { get => m_ShowOverrides; set => m_ShowOverrides = value; }
        internal StageUtility.ContextRenderMode contextRenderMode { get => m_ContextRenderMode; set => m_ContextRenderMode = value; }
        internal Analytics analytics => m_Analytics;

        internal Stage GetStage(Scene scene)
        {
            var handle = StageHandle.GetStageHandle(scene);
            foreach (var stage in stageHistory)
            {
                if (stage != null && stage.stageHandle == handle)
                    return stage;
            }
            return null;
        }

        internal void ValidateAndTickStages(bool showDialogIfInvalid)
        {
            foreach (var stage in stageHistory)
            {
                if (stage == null)
                {
                    GoToMainStage(Analytics.ChangeType.Unknown);
                    return;
                }
            }
            if (!currentStage.isValid)
            {
                GoToMainStage(Analytics.ChangeType.Unknown);
                return;
            }
            foreach (var stage in stageHistory) stage.Tick();
        }

        internal void NavigateBack(Analytics.ChangeType stageChangeAnalytics)
        {
            if (History.CanGoBackward())
                SwitchToStage(History.GetPrevious(), false, stageChangeAnalytics);
        }

        internal void GoToMainStage(Analytics.ChangeType stageChangeAnalytics)
        {
            if (currentStage is MainStage) return;
            SwitchToStage(History.GetMainStage(), false, stageChangeAnalytics);
        }

        internal bool SwitchToStage(Stage stage, bool setAsFirstItemAfterMainStage, Analytics.ChangeType changeTypeAnalytics)
        {
            if (stage == null)
            {
                Debug.LogError("Cannot switch to new stage. Input stage is null");
                return false;
            }

            var previousStage = currentStage;
            if (!previousStage.AskUserToSaveModifiedStageBeforeSwitchingStage())
            {
                if (!stageHistory.Contains(stage)) DestroyImmediate(stage);
                return false;
            }

            beforeSwitchingAwayFromStage?.Invoke(previousStage);
            stageChanging?.Invoke(previousStage, stage);

            List<Stage> deleteStages;
            if (setAsFirstItemAfterMainStage)
            {
                deleteStages = History.ClearHistory();
                History.AddStage(stage);
            }
            else
            {
                deleteStages = History.TrySetToIndexOfItem(stage)
                    ? History.ClearForwardHistoryAfterCurrentStage()
                    : History.ClearForwardHistoryAndAddItem(stage);
            }

            m_Analytics.ChangingStageStarted(previousStage);

            bool success = false;
            try
            {
                if (!stage.opened)
                {
                    stage.opened = true;
                    success = stage.OnOpenStage();
                }
                else
                {
                    stage.OnReturnToStage();
                    success = stage.isValid;
                }
                if (success)
                    stageChanged?.Invoke(previousStage, stage);
            }
            catch (Exception ex)
            {
                Debug.LogException(ex);
                success = false;
            }

            if (success)
            {
                DeleteStagesInReverseOrder(deleteStages, stage);

                try { afterSuccessfullySwitchedToStage?.Invoke(stage); }
                catch (Exception ex) { Debug.LogException(ex); }

                m_Analytics.ChangingStageEnded(stage, changeTypeAnalytics);
                return true;
            }

            RecoverFromStageChangeError(previousStage, stage, deleteStages);
            return false;
        }

        static void DeleteStagesInReverseOrder(List<Stage> stages, Stage exclude)
        {
            if (stages == null) return;
            for (int i = stages.Count - 1; i >= 0; i--)
            {
                var old = stages[i];
                if (old != null && old != exclude)
                    DestroyImmediate(old);
            }
        }

        void RecoverFromStageChangeError(Stage previousStage, Stage failedStage, List<Stage> deleteStages)
        {
            var main = mainStage;
            var remaining = History.ClearHistory();
            History.TrySetToIndexOfItem(main);

            try { stageChanged?.Invoke(previousStage, main); }
            catch (Exception ex) { Debug.LogException(ex); }

            var combined = new List<Stage>(remaining.Count + (deleteStages?.Count ?? 0));
            combined.AddRange(remaining);
            if (deleteStages != null)
                combined.AddRange(deleteStages);
            DeleteStagesInReverseOrder(combined, main);
            if (failedStage != null && failedStage != main)
                DestroyImmediate(failedStage);
        }

        public void PlaceGameObjectInCurrentStage(GameObject gameObject)
        {
            if (gameObject == null || gameObject.transform.parent != null) return;
            currentStage.PlaceGameObjectInStage(gameObject);
        }

        internal static void Internal_PlaceGameObjectInCurrentStage(GameObject go) => instance.PlaceGameObjectInCurrentStage(go);

        internal static bool Internal_HasCurrentNonMainStage() => instance.currentStage is not MainStage;

        internal static bool Internal_CurrentNonMainStageSupportsSaving() => Internal_HasCurrentNonMainStage() && instance.currentStage.SupportsSaving();

        internal static void Internal_SaveCurrentStage()
        {
            var stage = instance.currentStage;
            if (stage != null && stage.SupportsSaving() && stage.hasUnsavedChanges)
                stage.Save();
        }

        [Serializable]
        internal partial class Analytics
        {
            public enum ChangeType
            {
                Unknown = 0,
                EnterViaInstanceHierarchyRightArrow = 1,
                EnterViaInstanceHierarchyContextMenu = 2,
                EnterViaInstanceInspectorOpenButton = 3,
                EnterViaAssetInspectorOpenButton = 4,
                EnterViaAssetOpened = 5,
                EnterViaUnknown = 6,
                GoToMainViaSceneOpened = 7,
                GoToMainViaNewSceneCreated = 8,
                GoToMainViaPlayModeBlocking = 9,
                GoToMainViaQuitApplication = 10,
                GoToMainViaAvatarSetup = 11,
                GoToMainViaUnknown = 12,
                NavigateBackViaHierarchyHeaderLeftArrow = 13,
                NavigateBackViaUnknown = 14,
                NavigateViaBreadcrumb = 15,
            }

            public enum StageType
            {
                MainStage = 0,
                PrefabStage = 1,
                Unknown = 2,
            }

            public Analytics() { }
            [Unbound.EditorFaithful("Unity Editor stage telemetry is not emitted by Unbound")]
            public void ChangingStageStarted(Stage previousStage) { }
            [Unbound.EditorFaithful("Unity Editor stage telemetry is not emitted by Unbound")]
            public void ChangingStageEnded(Stage newStage, ChangeType changeTypeAnalytics) { }
        }
    }

    public static partial class PrefabStageUtility
    {
        public static PrefabStage GetCurrentPrefabStage() => StageNavigationManager.instance.currentStage as PrefabStage;

        public static PrefabStage GetPrefabStage(GameObject gameObject)
        {
            if (gameObject == null) return null;
            return StageNavigationManager.instance.GetStage(gameObject.scene) as PrefabStage;
        }

        public static PrefabStage OpenPrefab(string prefabAssetPath) =>
            OpenPrefab(prefabAssetPath, null, PrefabStage.Mode.InIsolation);

        public static PrefabStage OpenPrefab(string prefabAssetPath, GameObject openedFromInstance)
        {
            var mode = openedFromInstance != null ? PrefabStage.Mode.InContext : PrefabStage.Mode.InIsolation;
            return OpenPrefab(prefabAssetPath, openedFromInstance, mode, StageNavigationManager.Analytics.ChangeType.EnterViaUnknown);
        }

        internal static PrefabStage OpenPrefab(string prefabAssetPath, GameObject openedFromInstance, StageNavigationManager.Analytics.ChangeType changeTypeAnalytics)
        {
            var mode = openedFromInstance != null ? PrefabStage.Mode.InContext : PrefabStage.Mode.InIsolation;
            return OpenPrefab(prefabAssetPath, openedFromInstance, mode, changeTypeAnalytics);
        }

        public static PrefabStage OpenPrefab(string prefabAssetPath, GameObject openedFromInstance, PrefabStage.Mode prefabStageMode) =>
            OpenPrefab(prefabAssetPath, openedFromInstance, prefabStageMode, StageNavigationManager.Analytics.ChangeType.EnterViaUnknown);

        internal static PrefabStage OpenPrefab(string prefabAssetPath, GameObject openedFromInstance, PrefabStage.Mode prefabStageMode, StageNavigationManager.Analytics.ChangeType changeTypeAnalytics)
        {
            if (string.IsNullOrEmpty(prefabAssetPath))
                throw new ArgumentNullException(nameof(prefabAssetPath));

            if (openedFromInstance != null && !PrefabUtility.IsPartOfPrefabInstance(openedFromInstance))
                throw new ArgumentException("GameObject must be part of a Prefab instance, or null.", nameof(openedFromInstance));

            if (!prefabAssetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Incorrect file extension: " + prefabAssetPath + ". Must be '.prefab'", nameof(prefabAssetPath));

            var relPath = SceneFiles.ProjectRelative(prefabAssetPath);
            if (PrefabAssets.FileAt(relPath) == null && AssetDatabase.LoadMainAssetAtPath(prefabAssetPath) == null)
                throw new ArgumentException("Prefab not found at path " + prefabAssetPath, nameof(prefabAssetPath));

            return OpenPrefabMode(prefabAssetPath, openedFromInstance, prefabStageMode, changeTypeAnalytics);
        }

        static PrefabStage GetExistingPrefabStage(string prefabAssetPath, PrefabStage.Mode prefabStageMode)
        {
            var stageHistory = StageNavigationManager.instance.stageHistory;
            for (int i = 1; i < stageHistory.Count; i++)
            {
                if (stageHistory[i] is PrefabStage prefabStage
                    && prefabStage.assetPath == prefabAssetPath
                    && prefabStage.mode == prefabStageMode)
                    return prefabStage;
            }
            return null;
        }

        internal static PrefabStage OpenPrefabMode(string prefabAssetPath, GameObject openedFromInstance, PrefabStage.Mode prefabStageMode, StageNavigationManager.Analytics.ChangeType changeTypeAnalytics)
        {
            var prevPrefabStage = GetCurrentPrefabStage();
            bool setAsFirstItemAfterMainStage = prevPrefabStage == null || !prevPrefabStage.IsPartOfPrefabContents(openedFromInstance);

            if (openedFromInstance == null && prefabStageMode != PrefabStage.Mode.InIsolation)
                prefabStageMode = PrefabStage.Mode.InIsolation;

            Stage contextStage = null;
            if (prefabStageMode == PrefabStage.Mode.InContext)
            {
                var stageHistory = StageNavigationManager.instance.stageHistory;
                contextStage = stageHistory[stageHistory.Count - 1].GetContextStage();
            }

            var prefabStage = GetExistingPrefabStage(prefabAssetPath, prefabStageMode)
                ?? PrefabStage.CreatePrefabStage(prefabAssetPath, openedFromInstance, prefabStageMode, contextStage);

            if (StageNavigationManager.instance.SwitchToStage(prefabStage, setAsFirstItemAfterMainStage, changeTypeAnalytics))
            {
                if (Selection.activeGameObject == null || !prefabStage.IsPartOfPrefabContents(Selection.activeGameObject))
                    Selection.activeGameObject = prefabStage.prefabContentsRoot;
                return prefabStage;
            }
            return null;
        }

        internal static bool IsAssetPathOpenInAnyPrefabStage(string path)
        {
            foreach (var stage in StageNavigationManager.instance.stageHistory)
                if (stage is PrefabStage ps && ps.isValid && ps.assetPath == path)
                    return true;
            return false;
        }

        internal static bool IsGameObjectThePrefabRootInAnyPrefabStage(GameObject gameObject)
        {
            if (gameObject == null) return false;
            var ps = GetCurrentPrefabStage();
            return ps != null && ps.isValid && ps.prefabContentsRoot == gameObject;
        }

        internal static bool IsPrefabStageScene(Scene scene)
        {
            if (!scene.IsValid()) return false;
            foreach (var ps in PrefabStage.allPrefabStages)
                if (ps != null && ps.scene == scene)
                    return true;
            return false;
        }
    }

    /// <summary>Read-only preview stage for inspecting Model assets (e.g. .fbx/.obj/.glb) inside
    /// <see cref="StageNavigationManager"/> using the same scene culling mask isolation as
    /// <see cref="PrefabStage"/>.</summary>
    internal sealed class ModelAssetPreviewStage : PreviewSceneStage
    {
        string m_AssetPath = "";
        GameObject m_ContentsRoot;

        public override string assetPath => m_AssetPath;
        internal GameObject ContentsRoot => m_ContentsRoot;
        internal override bool isValid => m_ContentsRoot != null && !m_ContentsRoot.m_Destroyed && scene.IsValid() && m_ContentsRoot.scene == scene;
        internal override bool SupportsSaving() => false;

        internal static ModelAssetPreviewStage Create(string assetPath)
        {
            var stage = CreateInstance<ModelAssetPreviewStage>();
            stage.m_AssetPath = assetPath ?? "";
            return stage;
        }

        protected internal override bool OnOpenStage()
        {
            var mainAsset = AssetDatabase.LoadMainAssetAtPath(m_AssetPath) as GameObject;
            if (mainAsset == null) return false;
            var preview = SceneRegistry.CreatePreview(System.IO.Path.GetFileNameWithoutExtension(m_AssetPath), m_AssetPath);
            scene = new Scene(preview.Handle);
            var clone = Instantiation.Prepare(mainAsset, mainAsset, preview.Handle, "");
            Instantiation.Place(clone, null, preview.Handle, false, false, null, null);
            m_ContentsRoot = clone.RootGo;
            if (m_ContentsRoot != null)
                RenderWorldNative.RefreshSubtreeSceneCullingMask(m_ContentsRoot);
            return isValid;
        }

        protected override void OnCloseStage()
        {
            if (m_ContentsRoot != null && !m_ContentsRoot.m_Destroyed)
                DestroyImmediate(m_ContentsRoot);
            m_ContentsRoot = null;
            m_AssetPath = "";
            base.OnCloseStage();
        }
    }
}
