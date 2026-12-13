using System;
using System.Collections.Generic;
using System.IO;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEditor.SceneTemplate;
using UnityEngine;
using UnityEngine.SceneManagement;
using Xunit;

namespace UnityEngine.Tests
{
    public abstract class AbstractSceneTemplateTestPipeline : ISceneTemplatePipeline
    {
        public bool IsValidTemplateForInstantiation(SceneTemplateAsset sceneTemplateAsset) => true;
        public void BeforeTemplateInstantiation(SceneTemplateAsset sceneTemplateAsset, bool isAdditive, string sceneName) { }
        public void AfterTemplateInstantiation(SceneTemplateAsset sceneTemplateAsset, Scene scene, bool isAdditive, string sceneName) { }
    }

    [Collection("Frames")]
    public class ScenePrefabRestTests
    {
        [Fact]
        public void SceneTemplateAsset_DefaultsAndCloneableCheck()
        {
            var tpl = ScriptableObject.CreateInstance<SceneTemplateAsset>();
            Assert.False(tpl.isValid);
            Assert.NotNull(tpl.dependencies);
            Assert.Empty(tpl.dependencies);
            Assert.False(tpl.hasCloneableDependencies);
            Assert.Null(tpl.GetTemplateScenePath());
            Assert.False(SceneTemplateAsset.IsValidPipeline(null));
            Assert.Null(tpl.CreatePipeline());

            tpl.templateName = "My Template";
            tpl.description = "Desc";
            tpl.addToDefaults = true;
            tpl.dependencies = new[]
            {
                new DependencyInfo { instantiationMode = TemplateInstantiationMode.Reference },
                new DependencyInfo { instantiationMode = TemplateInstantiationMode.Clone },
            };
            Assert.True(tpl.hasCloneableDependencies);

            tpl.dependencies[1].instantiationMode = TemplateInstantiationMode.Reference;
            Assert.False(tpl.hasCloneableDependencies);

            // Abstract ISceneTemplatePipeline: IsValidPipeline is true, CreatePipeline throws MissingMethodException (matching Unity 6000.0).
            var absScript = MonoScript.ForPluginClass(typeof(AbstractSceneTemplateTestPipeline), "abs-test-pipe-guid", 11500000);
            Assert.True(SceneTemplateAsset.IsValidPipeline(absScript));
            tpl.templatePipeline = absScript;
            Assert.Throws<MissingMethodException>(() => tpl.CreatePipeline());
        }

        [ExecuteAlways]
        sealed class ProbeAwakeStageObserver : MonoBehaviour
        {
            public static bool SawValidScene;
            public static PrefabStage SawByGo;
            public static bool SawContentsRootThrew;
            void Awake()
            {
                var cur = PrefabStageUtility.GetCurrentPrefabStage();
                SawValidScene = cur != null && cur.scene.IsValid();
                SawByGo = PrefabStageUtility.GetPrefabStage(gameObject);
                try { _ = cur.prefabContentsRoot; }
                catch (InvalidOperationException) { SawContentsRootThrew = true; }
            }
        }

        [Fact]
        public void PrefabStageOnOpenAssignsSceneBeforeExecuteAlwaysAwake()
        {
            var prevProject = ProjectInfo.ProjectPath;
            var project = Path.Combine(Path.GetTempPath(), "unbound-stage-awake-" + Guid.NewGuid().ToString("N"));
            var guid = "stage-awake-observer-guid";
            GameObject assetRoot = null;
            ProbeAwakeStageObserver.SawValidScene = false;
            ProbeAwakeStageObserver.SawByGo = null;
            ProbeAwakeStageObserver.SawContentsRootThrew = false;
            try
            {
                Directory.CreateDirectory(Path.Combine(project, "Assets"));
                ProjectInfo.ProjectPath = project;
                const string pfPath = "Assets/AwakeObserver.prefab";
                var file = new LoadedFile { Path = pfPath, Guid = guid };
                using (ObjectRegistry.AsAssets())
                {
                    assetRoot = new GameObject("AwakeRoot") { m_IsPrefabAsset = true, IsPersistentAsset = true };
                    assetRoot.AddComponent<ProbeAwakeStageObserver>();
                    file.MainObject = assetRoot;
                    file.Roots.Add(assetRoot);
                    file.Objects[100] = assetRoot;
                }
                AssetDatabaseRuntime.AddLoaded(file);
                using var listing = AssetDatabase.ListForTests(
                    "[{\"guid\":\"stage-awake-observer-guid\",\"path\":\"Assets/AwakeObserver.prefab\",\"kind\":\"prefab\",\"importer\":\"PrefabImporter\",\"bundle\":\"\",\"variant\":\"\",\"labels\":[]}]");

                var opened = PrefabStageUtility.OpenPrefab(pfPath);
                Assert.NotNull(opened);
                Assert.True(ProbeAwakeStageObserver.SawValidScene);
                Assert.Same(opened, ProbeAwakeStageObserver.SawByGo);
                Assert.True(ProbeAwakeStageObserver.SawContentsRootThrew);
                Assert.NotNull(opened.prefabContentsRoot);

                StageUtility.GoToMainStage();
                Assert.Throws<InvalidOperationException>(() => _ = opened.prefabContentsRoot);
            }
            finally
            {
                StageUtility.GoToMainStage();
                if (assetRoot != null) Object.DestroyImmediate(assetRoot, true);
                AssetDatabaseRuntime.Invalidate(guid);
                ProjectInfo.ProjectPath = prevProject;
                try { Directory.Delete(project, true); } catch (IOException) { }
            }
        }

        [Fact]
        public void SceneHierarchyHooks_CanSetNewParentAndCanMoveTransformToScene()
        {
            var prevSubScenes = SceneHierarchyHooks.provideSubScenes;
            Scene subScene = default;
            var root = new GameObject("HooksRoot");
            var child = new GameObject("HooksChild");
            child.transform.SetParent(root.transform);
            var other = new GameObject("HooksOther");
            try
            {
                SceneHierarchyHooks.provideSubScenes = null;
                Assert.Throws<ArgumentNullException>(() => SceneHierarchyHooks.CanSetNewParent(null, null));
                Assert.True(SceneHierarchyHooks.CanSetNewParent(root.transform, null));
                Assert.False(SceneHierarchyHooks.CanSetNewParent(root.transform, root.transform));
                Assert.False(SceneHierarchyHooks.CanSetNewParent(root.transform, child.transform));
                Assert.True(SceneHierarchyHooks.CanSetNewParent(child.transform, root.transform));
                Assert.True(SceneHierarchyHooks.CanSetNewParent(root.transform, other.transform));

                var active = SceneManager.GetActiveScene();
                Assert.Throws<ArgumentNullException>(() => SceneHierarchyHooks.CanMoveTransformToScene(null, active));
                Assert.Throws<ArgumentException>(() => SceneHierarchyHooks.CanMoveTransformToScene(root.transform, default));
                Assert.True(SceneHierarchyHooks.CanMoveTransformToScene(root.transform, active));

                subScene = SceneManagerInternal.NewEmpty(additive: true);
                var subObj = new GameObject("SubObj");
                SceneManager.MoveGameObjectToScene(subObj, subScene);
                SceneHierarchyHooks.provideSubScenes = () => new[]
                {
                    new SceneHierarchyHooks.SubSceneInfo { transform = child.transform, scene = subScene },
                    // Invalid trailing entry for the same scene must not overwrite the valid one.
                    new SceneHierarchyHooks.SubSceneInfo { transform = null, scene = subScene },
                };

                Assert.False(SceneHierarchyHooks.CanMoveTransformToScene(child.transform, subScene));
                Assert.False(SceneHierarchyHooks.CanMoveTransformToScene(root.transform, subScene));
                Assert.True(SceneHierarchyHooks.CanMoveTransformToScene(other.transform, subScene));

                Assert.False(SceneHierarchyHooks.CanSetNewParent(root.transform, subObj.transform));
                Assert.False(SceneHierarchyHooks.CanSetNewParent(child.transform, subObj.transform));
                Assert.True(SceneHierarchyHooks.CanSetNewParent(other.transform, subObj.transform));

                var log = new List<string>();
                Action<GenericMenu, GameObject> goH = (m, g) => log.Add("go:" + g.name);
                Action<GenericMenu, Scene> scH = (m, s) => log.Add("sc:" + s.IsValid());
                Action<GenericMenu, SceneHierarchyHooks.SubSceneInfo> subH = (m, info) => log.Add("sub:" + info.isValid);
                Action<GenericMenu> crH = m => log.Add("create");
                SceneHierarchyHooks.addItemsToGameObjectContextMenu += goH;
                SceneHierarchyHooks.addItemsToSceneHeaderContextMenu += scH;
                SceneHierarchyHooks.addItemsToSubSceneHeaderContextMenu += subH;
                SceneHierarchyHooks.addItemsToCreateMenu += crH;
                try
                {
                    var menu = new GenericMenu();
                    SceneHierarchyHooks.AddCustomGameObjectContextMenuItems(menu, root);
                    SceneHierarchyHooks.AddCustomSceneHeaderContextMenuItems(menu, active);
                    SceneHierarchyHooks.AddCustomSubSceneHeaderContextMenuItems(menu, new SceneHierarchyHooks.SubSceneInfo { transform = root.transform });
                    SceneHierarchyHooks.AddCustomItemsToCreateMenu(menu);
                    Assert.Equal(new[] { "go:HooksRoot", "sc:True", "sub:True", "create" }, log);
                }
                finally
                {
                    SceneHierarchyHooks.addItemsToGameObjectContextMenu -= goH;
                    SceneHierarchyHooks.addItemsToSceneHeaderContextMenu -= scH;
                    SceneHierarchyHooks.addItemsToSubSceneHeaderContextMenu -= subH;
                    SceneHierarchyHooks.addItemsToCreateMenu -= crH;
                }

                SceneHierarchyHooks.ReloadAllSceneHierarchies();
            }
            finally
            {
                SceneHierarchyHooks.provideSubScenes = prevSubScenes;
                if (subScene.IsValid()) EditorSceneManager.CloseScene(subScene, true);
                Object.DestroyImmediate(root);
                Object.DestroyImmediate(other);
            }
        }

        [Fact]
        public void StageNavigationManager_And_OpenPrefabLifecycle()
        {
            var prevProject = ProjectInfo.ProjectPath;
            var project = Path.Combine(Path.GetTempPath(), "unbound-stage-test-" + Guid.NewGuid().ToString("N"));
            var guid = Guid.NewGuid().ToString("N");
            GameObject assetRoot = null;
            GameObject plain = null;
            try
            {
                Directory.CreateDirectory(Path.Combine(project, "Assets"));
                ProjectInfo.ProjectPath = project;
                const string pfPath = "Assets/StageUnit.prefab";
                var file = new LoadedFile { Path = pfPath, Guid = guid };
                using (ObjectRegistry.AsAssets())
                {
                    assetRoot = new GameObject("StageUnitRoot", bare: true) { m_IsPrefabAsset = true, IsPersistentAsset = true };
                    var t = (Transform)ComponentFactory.Create(typeof(Transform), assetRoot, deserializing: true);
                    t.IsPersistentAsset = true;
                    assetRoot.m_Transform = t;
                    assetRoot.m_Components.Add(t);
                    file.Objects[100] = assetRoot;
                    file.Objects[101] = t;
                }
                file.MainObject = assetRoot;
                file.Roots.Add(assetRoot);
                AssetDatabaseRuntime.AddLoaded(file);

                var snm = StageNavigationManager.instance;
                Assert.NotNull(snm);
                Assert.IsType<MainStage>(snm.currentStage);
                Assert.True(snm.mainStage.opened);
                Assert.Same(snm.mainStage, snm.currentStage);
                Assert.Same(snm.mainStage, StageUtility.GetCurrentStage());
                Assert.Null(PrefabStageUtility.GetCurrentPrefabStage());
                var invalidEx = Assert.Throws<Exception>(() => default(StageHandle).FindComponentsOfType<Transform>());
                Assert.Equal("Stage is not valid.", invalidEx.Message);

                // DontDestroyOnLoad object is included in MainStage StageHandle & Stage FindComponentsOfType.
                var ddolGo = new GameObject("DdolStageFind");
                ddolGo.AddComponent<BoxCollider>();
                Object.DontDestroyOnLoad(ddolGo);
                try
                {
                    Assert.Contains(ddolGo.GetComponent<BoxCollider>(), StageUtility.GetMainStageHandle().FindComponentsOfType<BoxCollider>());
                    Assert.Contains(ddolGo.GetComponent<BoxCollider>(), snm.mainStage.FindComponentsOfType<BoxCollider>());
                }
                finally
                {
                    Object.DestroyImmediate(ddolGo);
                }

                Assert.Throws<ArgumentNullException>(() => PrefabStageUtility.OpenPrefab(null));
                Assert.Throws<ArgumentNullException>(() => PrefabStageUtility.OpenPrefab(""));
                Assert.Throws<ArgumentException>(() => PrefabStageUtility.OpenPrefab("Assets/NotAPrefab.txt"));

                plain = new GameObject("NotPrefabInst");
                Assert.Throws<ArgumentException>(() => PrefabStageUtility.OpenPrefab(pfPath, plain));

                int openedEvents = 0, closingEvents = 0;
                var orderLog = new List<string>();
                Action<PrefabStage> onOpened = _ => openedEvents++;
                Action<PrefabStage> onClosing = _ =>
                {
                    closingEvents++;
                    orderLog.Add("closing");
                };
                bool sawPrefabStageSceneInChanged = false;
                Action<Stage, Stage> onStageChanged = (prev, next) =>
                {
                    if (prev is PrefabStage prevPs)
                        sawPrefabStageSceneInChanged = PrefabStageUtility.IsPrefabStageScene(prevPs.scene);
                    orderLog.Add($"changed:prevAlive={prev != null}:next={next?.GetType().Name}");
                };
                PrefabStage.prefabStageOpened += onOpened;
                PrefabStage.prefabStageClosing += onClosing;
                snm.stageChanged += onStageChanged;
                try
                {
                    var stage = PrefabStageUtility.OpenPrefab(pfPath);
                    Assert.NotNull(stage);
                    Assert.Equal(1, openedEvents);
                    Assert.Equal(pfPath, stage.assetPath);
                    Assert.Equal(PrefabStage.Mode.InIsolation, stage.mode);
                    Assert.Equal("", stage.scene.path);
                    Assert.Equal("StageUnit", stage.scene.name);
                    Assert.Equal(stage.GetSceneCullingMask(), stage.GetCombinedSceneCullingMaskForCamera());
                    if (Unbound.Runtime.Compat.DefaultConstructorStateMeasured)
                        Assert.Equal(stage.GetSceneCullingMask(), stage.prefabContentsRoot.sceneCullingMask);
                    else
                        Assert.Equal(ulong.MaxValue, stage.prefabContentsRoot.sceneCullingMask);
                    Assert.NotEqual(0UL, stage.prefabContentsRoot.sceneCullingMask & stage.GetCombinedSceneCullingMaskForCamera());
                    Assert.True(StageNavigationManager.Internal_CurrentNonMainStageSupportsSaving());
                    Assert.False(stage.hasUnsavedChanges);
                    {
                        var logs = new List<string>();
                        var prevLog = Debug.unityLogger.logHandler;
                        Debug.unityLogger.logHandler = new SimpleCaptureLogHandler(logs);
                        try
                        {
                            StageNavigationManager.Internal_SaveCurrentStage();
                        }
                        finally
                        {
                            Debug.unityLogger.logHandler = prevLog;
                        }
                        Assert.DoesNotContain(logs, m => m.Contains("NotImplemented", StringComparison.Ordinal));
                    }

                    // Dirtying the stage's scene via MarkSceneDirty or SetDirty advances scene.dirtyID,
                    // flips hasUnsavedChanges to true, and causes Internal_SaveCurrentStage to save
                    // via PrefabStage.Save(), raising prefabSaving/prefabSaved and clearing dirty state.
                    {
                        bool prevPlaying = Unbound.Runtime.EditorSession.IsPlaying;
                        int savingCount = 0, savedCount = 0;
                        Action<GameObject> onSaving = _ => savingCount++;
                        Action<GameObject> onSaved = _ => savedCount++;
                        PrefabStage.prefabSaving += onSaving;
                        PrefabStage.prefabSaved += onSaved;
                        var logs = new List<string>();
                        var prevLog = Debug.unityLogger.logHandler;
                        Debug.unityLogger.logHandler = new SimpleCaptureLogHandler(logs);
                        try
                        {
                            Unbound.Runtime.EditorSession.IsPlaying = false;
                            int dirtyBefore = stage.scene.dirtyID;
                            Assert.True(EditorSceneManager.MarkSceneDirty(stage.scene));
                            Assert.NotEqual(dirtyBefore, stage.scene.dirtyID);
                            Assert.True(stage.hasUnsavedChanges);
                            int dirtyAfterMark = stage.scene.dirtyID;
                            EditorUtility.SetDirty(stage.prefabContentsRoot);
                            Assert.NotEqual(dirtyAfterMark, stage.scene.dirtyID);
                            Assert.True(stage.hasUnsavedChanges);

                            StageNavigationManager.Internal_SaveCurrentStage();
                        }
                        finally
                        {
                            PrefabStage.prefabSaving -= onSaving;
                            PrefabStage.prefabSaved -= onSaved;
                            Unbound.Runtime.EditorSession.IsPlaying = prevPlaying;
                            Debug.unityLogger.logHandler = prevLog;
                        }
                        Assert.Equal(1, savingCount);
                        Assert.Equal(1, savedCount);
                        Assert.False(stage.hasUnsavedChanges);
                        Assert.DoesNotContain(logs, m => m.Contains("NotImplemented", StringComparison.Ordinal));
                    }
                    Assert.NotNull(stage.prefabContentsRoot);
                    Assert.True(stage.scene.IsValid());
                    Assert.Same(stage, PrefabStageUtility.GetCurrentPrefabStage());
                    Assert.Same(stage, PrefabStageUtility.GetPrefabStage(stage.prefabContentsRoot));
                    Assert.Same(stage, snm.currentStage);
                    Assert.Same(stage, StageUtility.GetCurrentStage());
                    Assert.Equal(stage.stageHandle, StageUtility.GetCurrentStageHandle());
                    Assert.Equal(stage.stageHandle, StageUtility.GetStageHandle(stage.scene));
                    Assert.True(stage.IsPartOfPrefabContents(stage.prefabContentsRoot));
                    Assert.False(stage.IsPartOfPrefabContents(plain));
                    Assert.True(PrefabStageUtility.IsAssetPathOpenInAnyPrefabStage(pfPath));
                    Assert.False(PrefabStageUtility.IsAssetPathOpenInAnyPrefabStage(pfPath.ToUpperInvariant()));
                    Assert.True(PrefabStageUtility.IsGameObjectThePrefabRootInAnyPrefabStage(stage.prefabContentsRoot));
                    Assert.False(PrefabStageUtility.IsGameObjectThePrefabRootInAnyPrefabStage(plain));

                    // StageHandle.FindComponentsOfType agrees with Stage.FindComponentsOfType on preview scenes
                    Assert.Equal(stage.FindComponentsOfType<Transform>().Length, stage.stageHandle.FindComponentsOfType<Transform>().Length);
                    Assert.NotNull(stage.stageHandle.FindComponentOfType<Transform>());

                    // PlaceGameObjectInCurrentStage preserves world position (worldPositionStays: true)
                    stage.prefabContentsRoot.transform.position = new Vector3(10f, 0f, 0f);
                    var placed = new GameObject("PlacedWorld");
                    placed.transform.position = new Vector3(3f, 4f, 5f);
                    StageUtility.PlaceGameObjectInCurrentStage(placed);
                    Assert.Same(stage.prefabContentsRoot.transform, placed.transform.parent);
                    Assert.Equal(new Vector3(3f, 4f, 5f), placed.transform.position);
                    Assert.Equal(new Vector3(-7f, 4f, 5f), placed.transform.localPosition);

                    // Extra root placed in stage.scene is destroyed on close via EditorSceneManager.ClosePreviewScene
                    var extraRoot = new GameObject("ExtraPreviewRoot");
                    SceneManager.MoveGameObjectToScene(extraRoot, stage.scene);

                    // Re-opening same path/mode reuses the stage
                    var clamped = PrefabStageUtility.OpenPrefab(pfPath, null, PrefabStage.Mode.InContext);
                    Assert.Same(stage, clamped);
                    Assert.Equal(PrefabStage.Mode.InIsolation, clamped.mode);

                    // MainStage.OnCloseStage logs Unity error message rather than silent no-op.
                    {
                        var logs = new List<string>();
                        var prevLog = Debug.unityLogger.logHandler;
                        Debug.unityLogger.logHandler = new SimpleCaptureLogHandler(logs);
                        var tmpMain = MainStage.CreateMainStage();
                        try
                        {
                            typeof(MainStage).GetMethod("OnCloseStage", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(tmpMain, null);
                        }
                        finally
                        {
                            Object.DestroyImmediate(tmpMain);
                            Debug.unityLogger.logHandler = prevLog;
                        }
                        Assert.Contains(logs, m => m.Contains("MainStage should not be destroyed", StringComparison.Ordinal));
                    }

                    orderLog.Clear();
                    sawPrefabStageSceneInChanged = false;
                    var openedScene = stage.scene;
                    Assert.True(PrefabStageUtility.IsPrefabStageScene(openedScene));
                    StageUtility.GoToMainStage();
                    Assert.True(sawPrefabStageSceneInChanged);
                    Assert.False(PrefabStageUtility.IsPrefabStageScene(openedScene));
                    Assert.Equal(1, closingEvents);
                    Assert.Equal(new[] { "changed:prevAlive=True:next=MainStage", "closing" }, orderLog);
                    Assert.True(extraRoot == null);
                    Assert.IsType<MainStage>(snm.currentStage);
                    Assert.Null(PrefabStageUtility.GetCurrentPrefabStage());
                    Assert.Same(snm.mainStage, StageUtility.GetCurrentStage());

                    // Moving prefabContentsRoot out of stage.scene invalidates stage.isValid, skips prefabStageClosing, and destroys moved root on close.
                    var stage2 = PrefabStageUtility.OpenPrefab(pfPath);
                    var movedRoot = stage2.prefabContentsRoot;
                    SceneManager.MoveGameObjectToScene(movedRoot, SceneManager.GetActiveScene());
                    Assert.False(stage2.isValid);
                    // Invalid PrefabStage.PlaceGameObjectInStage must be a no-op (not parent under detached m_ContentsRoot).
                    var orphanGo = new GameObject("OrphanGo");
                    StageUtility.PlaceGameObjectInCurrentStage(orphanGo);
                    Assert.Null(orphanGo.transform.parent);
                    Object.DestroyImmediate(orphanGo);
                    int closingBefore = closingEvents;
                    StageUtility.GoToMainStage();
                    Assert.Equal(closingBefore, closingEvents);
                    Assert.True(movedRoot == null);
                    Assert.Null(stage2.assetPath);

                    // Throwing prefabStageClosing subscriber must still close preview scene and release preview mask bit.
                    {
                        int previewBefore = EditorSceneManager.previewSceneCount;
                        var stageThrow = PrefabStageUtility.OpenPrefab(pfPath);
                        var throwScene = stageThrow.scene;
                        Assert.Equal(previewBefore + 1, EditorSceneManager.previewSceneCount);
                        Action<PrefabStage> throwingListener = _ => throw new InvalidOperationException("intentional closing failure");
                        PrefabStage.prefabStageClosing += throwingListener;
                        try
                        {
                            StageUtility.GoToMainStage();
                        }
                        finally
                        {
                            PrefabStage.prefabStageClosing -= throwingListener;
                        }
                        Assert.False(throwScene.IsValid());
                        Assert.Equal(previewBefore, EditorSceneManager.previewSceneCount);
                    }

                    // InContext PrefabStage hides openedFromInstanceRoot and its children for in-context editing
                    // and restores them on close.
                    {
                        using var unitListing = AssetDatabase.ListForTests(
                            "[{\"guid\":\"" + guid + "\",\"path\":\"" + pfPath + "\",\"kind\":\"prefab\",\"importer\":\"PrefabImporter\",\"bundle\":\"\",\"variant\":\"\",\"labels\":[]}]");
                        var pfInst = (GameObject)PrefabUtility.InstantiatePrefab(assetRoot);
                        var pfChild = new GameObject("InstChild");
                        pfChild.transform.SetParent(pfInst.transform);
                        ulong baseMask = SceneCullingMasks.MainStageSceneViewObjects;
                        ulong expectedHidden = baseMask & ~SceneCullingMasks.MainStageExcludingPrefabInstanceObjectsOpenInPrefabMode;
                        try
                        {
                            Assert.Equal(baseMask, GameObjectUtility.ModifyMaskIfGameObjectIsHiddenForPrefabModeInContext(baseMask, pfInst));
                            var ctxStage = PrefabStageUtility.OpenPrefab(pfPath, pfInst);
                            Assert.NotNull(ctxStage);
                            Assert.Equal(PrefabStage.Mode.InContext, ctxStage.mode);
                            Assert.Equal(expectedHidden, GameObjectUtility.ModifyMaskIfGameObjectIsHiddenForPrefabModeInContext(baseMask, pfInst));
                            Assert.Equal(expectedHidden, GameObjectUtility.ModifyMaskIfGameObjectIsHiddenForPrefabModeInContext(baseMask, pfChild));
                            Assert.Equal(baseMask, GameObjectUtility.ModifyMaskIfGameObjectIsHiddenForPrefabModeInContext(baseMask, plain));
                            StageUtility.GoToMainStage();
                            Assert.Equal(baseMask, GameObjectUtility.ModifyMaskIfGameObjectIsHiddenForPrefabModeInContext(baseMask, pfInst));
                            Assert.Equal(baseMask, GameObjectUtility.ModifyMaskIfGameObjectIsHiddenForPrefabModeInContext(baseMask, pfChild));
                            Assert.Equal(0, StageUtility.HiddenForInContextEditingCount);

                            // Switching from an isolation PrefabStage to an in-context PrefabStage destroys the isolation stage;
                            // GetContextStage() must check Unity Object liveness and return the new stage rather than the destroyed one.
                            var stIso = PrefabStageUtility.OpenPrefab(pfPath);
                            Assert.NotNull(stIso);
                            var stCtx = PrefabStageUtility.OpenPrefab(pfPath, pfInst);
                            Assert.NotNull(stCtx);
                            Assert.True(stIso == null);
                            Assert.Same(stCtx, stCtx.GetContextStage());
                            Assert.Equal(1, StageUtility.HiddenForInContextEditingCount);

                            // Destroying pfInst before closing the in-context stage (as OpenScene(..., Single) does before
                            // sceneOpened triggers GoToMainStage) must still evict pfInst from the hidden set.
                            Object.DestroyImmediate(pfInst);
                            StageUtility.GoToMainStage();
                            Assert.Equal(0, StageUtility.HiddenForInContextEditingCount);
                        }
                        finally
                        {
                            if (pfInst != null) Object.DestroyImmediate(pfInst);
                        }
                    }

                    // MainStage.PlaceGameObjectInStage moves a root GO from a preview scene into the active scene,
                    // and leaves a persistent Prefab asset untouched (StageUtility.GetStageHandle(asset) == Main).
                    var prevScene = EditorSceneManager.NewPreviewScene();
                    var prevGo = new GameObject("PreviewRoot");
                    SceneManager.MoveGameObjectToScene(prevGo, prevScene);
                    StageUtility.PlaceGameObjectInCurrentStage(prevGo);
                    Assert.Equal(SceneManager.GetActiveScene(), prevGo.scene);
                    Object.DestroyImmediate(prevGo);
                    EditorSceneManager.ClosePreviewScene(prevScene);

                    StageUtility.PlaceGameObjectInCurrentStage(assetRoot);
                    Assert.False(assetRoot.scene.IsValid());

                    // StageHandle.Contains throws on invalid handle and matches Unity MainStage/preview behavior.
                    Assert.Throws<Exception>(() => default(StageHandle).Contains(plain));
                    Assert.Throws<Exception>(() => default(StageHandle).Contains(assetRoot));
                    Assert.True(StageUtility.GetMainStageHandle().Contains(assetRoot));
                    Assert.True(StageUtility.GetMainStageHandle().Contains(plain));
                    Assert.Equal(StageUtility.GetMainStageHandle(), StageUtility.GetStageHandle(default(Scene)));
                    Assert.Equal(StageUtility.GetMainStageHandle(), StageUtility.GetStageHandle(assetRoot));
                    Assert.Null(snm.mainStage.GetErrorMessage());

                    // PrefabStage tracks allPrefabStages in OnEnable/OnDisable (matching Stage.allStages), and
                    // IsPrefabStageScene checks allPrefabStages so it stays true during stageChanged on exit.
                    var standalonePrefabStage = ScriptableObject.CreateInstance<PrefabStage>();
                    try
                    {
                        Assert.Contains(standalonePrefabStage, Stage.allStages);
                        Assert.Contains(standalonePrefabStage, PrefabStage.allPrefabStages);
                    }
                    finally
                    {
                        Object.DestroyImmediate(standalonePrefabStage);
                    }
                    Assert.DoesNotContain(standalonePrefabStage, Stage.allStages);
                    Assert.DoesNotContain(standalonePrefabStage, PrefabStage.allPrefabStages);

                    // Stage.DiscardChanges: no-op unless SupportsSaving && hasUnsavedChanges; Internal_SaveCurrentStage skips unmodified stage.
                    var unsavedStage = ScriptableObject.CreateInstance<TestPreviewStage>();
                    try
                    {
                        unsavedStage.DiscardChanges(); // !SupportsSaving && !hasUnsavedChanges -> no throw
                        unsavedStage.SupportSave = true;
                        unsavedStage.DiscardChanges(); // SupportsSaving && !hasUnsavedChanges -> no throw
                        StageUtility.GoToStage(unsavedStage, true);
                        StageNavigationManager.Internal_SaveCurrentStage(); // SupportsSaving && !hasUnsavedChanges -> skips Save()
                        unsavedStage.Unsaved = true;
                        Assert.Throws<NotImplementedException>(() => unsavedStage.DiscardChanges());
                        Assert.Throws<NotImplementedException>(() => StageNavigationManager.Internal_SaveCurrentStage());
                    }
                    finally
                    {
                        StageUtility.GoToMainStage();
                        if (unsavedStage != null) Object.DestroyImmediate(unsavedStage);
                    }

                    // Destroying a secondary StageNavigationManager must not clobber s_CreatedInstance.
                    var tmpMgr = ScriptableObject.CreateInstance<StageNavigationManager>();
                    Object.DestroyImmediate(tmpMgr);
                    Assert.Same(snm, StageNavigationManager.instance);
                    var createdField = typeof(StageNavigationManager).GetField("s_CreatedInstance", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                    Assert.Same(snm, createdField.GetValue(null));
                    Action<Stage, Stage> dummyChanged = (_, _) => { };
                    snm.stageChanged += dummyChanged;
                    StageNavigationManager.RemoveDomainDelegates(System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(ScenePrefabRestTests).Assembly));
                    var stageChangedField = typeof(StageNavigationManager).GetField("stageChanged", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    Assert.Null(stageChangedField.GetValue(snm));

                    // Nested prefab instance inside outer prefab (including variant-marked nested child & added unrelated override).
                    var innerFile = new LoadedFile { Path = "Assets/InnerNested.prefab", Guid = "inner-nested-guid" };
                    var unrelatedFile = new LoadedFile { Path = "Assets/UnrelatedNested.prefab", Guid = "unrelated-nested-guid" };
                    GameObject innerPrefabRoot;
                    GameObject unrelatedPrefabRoot;
                    GameObject outerAssetRoot;
                    GameObject innerAssetChild;
                    using (ObjectRegistry.AsAssets())
                    {
                        innerPrefabRoot = new GameObject("InnerPrefabRoot") { IsPersistentAsset = true };
                        innerFile.MainObject = innerPrefabRoot;
                        innerFile.Roots.Add(innerPrefabRoot);
                        innerFile.Objects[100] = innerPrefabRoot;

                        unrelatedPrefabRoot = new GameObject("UnrelatedPrefabRoot") { IsPersistentAsset = true };
                        unrelatedFile.MainObject = unrelatedPrefabRoot;
                        unrelatedFile.Roots.Add(unrelatedPrefabRoot);
                        unrelatedFile.Objects[100] = unrelatedPrefabRoot;

                        outerAssetRoot = new GameObject("OuterRoot") { IsPersistentAsset = true };
                        innerAssetChild = new GameObject("InnerChild") { IsPersistentAsset = true };
                        innerAssetChild.transform.SetParent(outerAssetRoot.transform);
                        PrefabLinks.Set(innerAssetChild, new PrefabLink { SourceGuid = "inner-nested-guid", SourceFileId = 100, Instance = new PrefabInstanceData { SourceGuid = "inner-nested-guid", InAsset = true } });
                    }
                    AssetDatabaseRuntime.AddLoaded(innerFile);
                    AssetDatabaseRuntime.AddLoaded(unrelatedFile);

                    var outerFile = new LoadedFile { Path = "Assets/OuterNested.prefab", Guid = "outer-nested-guid" };
                    outerFile.MainObject = outerAssetRoot;
                    outerFile.Roots.Add(outerAssetRoot);
                    outerFile.Objects[100] = outerAssetRoot;
                    outerFile.Objects[101] = innerAssetChild;
                    AssetDatabaseRuntime.AddLoaded(outerFile);

                    var outerInst = new GameObject("OuterInst");
                    var innerInst = new GameObject("InnerInst");
                    innerInst.transform.SetParent(outerInst.transform);
                    var unrelatedChild = new GameObject("UnrelatedOverride");
                    unrelatedChild.transform.SetParent(outerInst.transform);
                    var outerInstData = new PrefabInstanceData { SourceGuid = "outer-nested-guid" };
                    var unrelatedInstData = new PrefabInstanceData { SourceGuid = "unrelated-nested-guid" };
                    PrefabLinks.Set(outerInst, new PrefabLink { SourceGuid = "outer-nested-guid", SourceFileId = 100, Instance = outerInstData });
                    PrefabLinks.Set(innerInst, new PrefabLink { SourceGuid = "outer-nested-guid", SourceFileId = 101, Instance = outerInstData });
                    PrefabLinks.Set(unrelatedChild, new PrefabLink { SourceGuid = "unrelated-nested-guid", SourceFileId = 100, Instance = unrelatedInstData });
                    using var nestedListing = AssetDatabase.ListForTests(
                        "[{\"guid\":\"inner-nested-guid\",\"path\":\"Assets/InnerNested.prefab\",\"kind\":\"prefab\",\"importer\":\"PrefabImporter\",\"bundle\":\"\",\"variant\":\"\",\"labels\":[]}," +
                        "{\"guid\":\"unrelated-nested-guid\",\"path\":\"Assets/UnrelatedNested.prefab\",\"kind\":\"prefab\",\"importer\":\"PrefabImporter\",\"bundle\":\"\",\"variant\":\"\",\"labels\":[]}," +
                        "{\"guid\":\"outer-nested-guid\",\"path\":\"Assets/OuterNested.prefab\",\"kind\":\"prefab\",\"importer\":\"PrefabImporter\",\"bundle\":\"\",\"variant\":\"\",\"labels\":[]}]");
                    try
                    {
                        var nestedStage = PrefabStage.CreatePrefabStage("Assets/OuterNested.prefab", innerInst, PrefabStage.Mode.InContext, snm.mainStage);
                        Assert.Same(outerInst, nestedStage.openedFromInstanceRoot);
                        Object.DestroyImmediate(nestedStage);
                        // Added unrelated prefab override under outerInst has no source in OuterNested.prefab -> ArgumentException.
                        Assert.Throws<ArgumentException>(() => PrefabStage.CreatePrefabStage("Assets/OuterNested.prefab", unrelatedChild, PrefabStage.Mode.InContext, snm.mainStage));
                    }
                    finally
                    {
                        Object.DestroyImmediate(outerInst);
                        Object.DestroyImmediate(outerAssetRoot, true);
                        Object.DestroyImmediate(innerPrefabRoot, true);
                        Object.DestroyImmediate(unrelatedPrefabRoot, true);
                        AssetDatabaseRuntime.Invalidate("outer-nested-guid");
                        AssetDatabaseRuntime.Invalidate("inner-nested-guid");
                        AssetDatabaseRuntime.Invalidate("unrelated-nested-guid");
                    }
                }
                finally
                {
                    PrefabStage.prefabStageOpened -= onOpened;
                    PrefabStage.prefabStageClosing -= onClosing;
                    snm.stageChanged -= onStageChanged;
                    StageUtility.GoToMainStage();
                }
            }
            finally
            {
                if (plain != null) Object.DestroyImmediate(plain);
                if (assetRoot != null) Object.DestroyImmediate(assetRoot, true);
                AssetDatabaseRuntime.Invalidate(guid);
                ProjectInfo.ProjectPath = prevProject;
                try { Directory.Delete(project, true); } catch (IOException) { }
            }
        }

        sealed class SimpleCaptureLogHandler : ILogHandler
        {
            readonly List<string> m_Logs;
            public SimpleCaptureLogHandler(List<string> logs) => m_Logs = logs;
            public void LogFormat(LogType logType, Object context, string format, params object[] args) =>
                m_Logs.Add(args != null && args.Length > 0 ? string.Format(format, args) : format);
            public void LogException(Exception exception, Object context) => m_Logs.Add(exception?.ToString() ?? "");
        }

        sealed class TestDirectStage : Stage
        {
            internal override int sceneCount => 0;
            internal override Scene GetSceneAt(int index) => default;
            internal override void PlaceGameObjectInStage(GameObject rootGameObject) { }
            protected internal override bool OnOpenStage() => true;
            protected override void OnCloseStage() { }
        }

        sealed class TestPreviewStage : PreviewSceneStage
        {
            public bool FailOpen;
            public bool ThrowOpen;
            public bool SupportSave;
            public bool Unsaved;
            public int CloseCount;

            protected internal override bool OnOpenStage()
            {
                base.OnOpenStage();
                if (ThrowOpen) throw new InvalidOperationException("boom-open");
                return !FailOpen;
            }

            protected override void OnCloseStage()
            {
                CloseCount++;
                base.OnCloseStage();
            }

            internal override bool SupportsSaving() => SupportSave;
            internal override bool hasUnsavedChanges => Unsaved;
        }

        [Fact]
        public void StageNavigationManager_HandlesPreviewCullingMaskAndFailedOpenRecovery()
        {
            var snm = StageNavigationManager.instance;
            var good = ScriptableObject.CreateInstance<TestPreviewStage>();
            var failing = ScriptableObject.CreateInstance<TestPreviewStage>();
            failing.FailOpen = true;
            var throwing = ScriptableObject.CreateInstance<TestPreviewStage>();
            throwing.ThrowOpen = true;

            try
            {
                // Direct Stage subclass uses DefaultSceneCullingMask; unopened PreviewSceneStage culling mask is 0.
                var directStage = ScriptableObject.CreateInstance<TestDirectStage>();
                try
                {
                    Assert.Equal(SceneCullingMasks.DefaultSceneCullingMask, directStage.GetCombinedSceneCullingMaskForCamera());
                }
                finally
                {
                    Object.DestroyImmediate(directStage);
                }
                Assert.Equal(0UL, good.GetSceneCullingMask());
                Assert.True(good.Save());
                good.SupportSave = true;
                Assert.True(good.Save());
                good.Unsaved = true;
                Assert.Throws<NotImplementedException>(() => good.Save());
                good.Unsaved = false;

                StageUtility.GoToStage(good, true);
                Assert.Same(good, snm.currentStage);
                Assert.True(good.scene.IsValid());
                Assert.Equal(EditorSceneManager.GetSceneCullingMask(good.scene), good.GetSceneCullingMask());

                // Switching to a failing stage rolls back to MainStage and closes BOTH good and failing (via Stage.OnDestroy)
                int rolledBackToMain = 0;
                Action<Stage, Stage> onChanged = (_, next) => { if (next is MainStage) rolledBackToMain++; };
                snm.stageChanged += onChanged;
                try
                {
                    StageUtility.GoToStage(failing, true);
                    Assert.Same(snm.mainStage, snm.currentStage);
                    Assert.Equal(1, rolledBackToMain);
                    Assert.Equal(1, good.CloseCount);
                    Assert.Equal(1, failing.CloseCount);
                    Assert.Single(snm.stageHistory);

                    // Throwing OnOpenStage also rolls back cleanly without corrupting history
                    StageUtility.GoToStage(throwing, true);
                    Assert.Same(snm.mainStage, snm.currentStage);
                    Assert.Equal(2, rolledBackToMain);
                    Assert.Equal(1, throwing.CloseCount);
                    Assert.Single(snm.stageHistory);

                    // Throwing stageChanged listener also rolls back to MainStage
                    var good2 = ScriptableObject.CreateInstance<TestPreviewStage>();
                    Action<Stage, Stage> boomChanged = (_, next) =>
                    {
                        if (ReferenceEquals(next, good2)) throw new InvalidOperationException("boom-changed");
                    };
                    snm.stageChanged += boomChanged;
                    try
                    {
                        StageUtility.GoToStage(good2, true);
                        Assert.Same(snm.mainStage, snm.currentStage);
                        Assert.Equal(1, good2.CloseCount);
                        Assert.Single(snm.stageHistory);
                    }
                    finally
                    {
                        snm.stageChanged -= boomChanged;
                        if (good2 != null) Object.DestroyImmediate(good2);
                    }
                }
                finally
                {
                    snm.stageChanged -= onChanged;
                }
            }
            finally
            {
                StageUtility.GoToMainStage();
                if (good != null) Object.DestroyImmediate(good);
                if (failing != null) Object.DestroyImmediate(failing);
                if (throwing != null) Object.DestroyImmediate(throwing);
            }
        }
    }
}
