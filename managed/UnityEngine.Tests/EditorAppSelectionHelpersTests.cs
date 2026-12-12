#define UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Events;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection(CollectibleContexts.Name)]
    public class EditorAppSelectionHelpersTests
    {
        const BindingFlags k_AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        static int StubHits(string member) =>
            Stubs.HitReport().FirstOrDefault(h => h.Key == member).Value;

        static void FlushSelectionUpdate()
        {
            typeof(Selection).GetMethod("NotifyIfChanged", k_AnyStatic).Invoke(null, null);
        }

        [Fact]
        public void SelectionMetadataSettersUndoAndDestroyedContextMatchUnity6000()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            var a = new GameObject("SelA");
            var b = new GameObject("SelB");
            var c = new GameObject("SelC");
            var ctx = new GameObject("SelCtx");
            var comp = a.AddComponent<BoxCollider>();
            int postMetaHits = 0;
            int selChangedHits = 0;
            Action onPostMeta = () => postMetaHits++;
            Action onSelChanged = () => selChangedHits++;
            Selection.postProcessSelectionMetadata += onPostMeta;
            Selection.selectionChanged += onSelChanged;
            try
            {
                Selection.objects = Array.Empty<Object>();
                FlushSelectionUpdate();
                postMetaHits = 0;
                selChangedHits = 0;

                // SetSelectionWithActiveObject: active in list, not in list, null, null array
                Selection.SetSelectionWithActiveObject(new Object[] { a, b }, b);
                Assert.Equal(new[] { a.GetInstanceID(), b.GetInstanceID() }, Selection.instanceIDs);
                Assert.Same(b, Selection.activeObject);
                Assert.Equal(0, Selection.activeContextInstanceID);
                Assert.Equal(DataMode.Disabled, Selection.dataModeHint);

                Selection.SetSelectionWithActiveObject(new Object[] { a, b }, c);
                Assert.Same(a, Selection.activeObject);

                Selection.SetSelectionWithActiveObject(new Object[] { a, b }, comp);
                Assert.Same(a, Selection.activeObject);

                Selection.SetSelectionWithActiveObject(null, a);
                Assert.Empty(Selection.instanceIDs);
                Assert.Equal(0, Selection.activeInstanceID);

                // SetSelectionWithActiveInstanceID: null throws, active in list / not in list
                Assert.Throws<ArgumentNullException>(() => Selection.SetSelectionWithActiveInstanceID(null, a.GetInstanceID()));
                Selection.SetSelectionWithActiveInstanceID(new[] { a.GetInstanceID(), b.GetInstanceID() }, b.GetInstanceID());
                Assert.Same(b, Selection.activeObject);
                Selection.SetSelectionWithActiveInstanceID(new[] { a.GetInstanceID(), b.GetInstanceID() }, c.GetInstanceID());
                Assert.Same(a, Selection.activeObject);
                Selection.SetSelectionWithActiveInstanceID(Array.Empty<int>(), a.GetInstanceID());
                Assert.Empty(Selection.instanceIDs);
                Assert.Equal(0, Selection.activeInstanceID);

                // SetFullSelection / SetFullSelectionByID + deferred postProcessSelectionMetadata
                Assert.Throws<ArgumentNullException>(() => Selection.SetFullSelectionByID(null, a.GetInstanceID(), ctx.GetInstanceID(), DataMode.Authoring));
                Selection.SetFullSelection(new Object[] { a, b }, b, ctx, DataMode.Runtime);
                Assert.Equal(ctx.GetInstanceID(), Selection.activeContextInstanceID);
                Assert.Same(ctx, Selection.activeContext);
                Assert.Equal(DataMode.Runtime, Selection.dataModeHint);
                Assert.Equal(0, postMetaHits);
                FlushSelectionUpdate();
                Assert.Equal(1, postMetaHits);
                Assert.Equal(1, selChangedHits);

                // UpdateSelectionMetaData fires selectionChanged deferred, not postProcessSelectionMetadata
                postMetaHits = 0;
                selChangedHits = 0;
                Selection.UpdateSelectionMetaData(c, DataMode.Authoring);
                Assert.Equal(c.GetInstanceID(), Selection.activeContextInstanceID);
                Assert.Equal(DataMode.Authoring, Selection.dataModeHint);
                Assert.Equal(new[] { a.GetInstanceID(), b.GetInstanceID() }, Selection.instanceIDs);
                FlushSelectionUpdate();
                Assert.Equal(0, postMetaHits);
                Assert.Equal(1, selChangedHits);

                // Single-object SetSelection preserves component id and null -> [0]
                Selection.SetSelection(comp, ctx, DataMode.Mixed);
                Assert.Equal(new[] { comp.GetInstanceID() }, Selection.instanceIDs);
                Assert.Same(comp, Selection.activeObject);
                Assert.Equal(DataMode.Mixed, Selection.dataModeHint);

                Selection.SetSelection((Object)null, ctx, DataMode.Runtime);
                Assert.Equal(new[] { 0 }, Selection.instanceIDs);
                Assert.Equal(0, Selection.activeInstanceID);
                Assert.Equal(ctx.GetInstanceID(), Selection.activeContextInstanceID);
                Assert.Equal(DataMode.Runtime, Selection.dataModeHint);

                // activeInstanceID = sameId shrinks & resets when ctx != 0 OR dm != Disabled, preserves when neither
                Selection.SetFullSelection(new Object[] { a, b }, a, null, DataMode.Runtime);
                Selection.activeInstanceID = a.GetInstanceID();
                Assert.Equal(new[] { a.GetInstanceID() }, Selection.instanceIDs);
                Assert.Equal(DataMode.Disabled, Selection.dataModeHint);

                Selection.SetFullSelection(new Object[] { a, b }, a, ctx, DataMode.Disabled);
                Selection.activeInstanceID = a.GetInstanceID();
                Assert.Equal(new[] { a.GetInstanceID() }, Selection.instanceIDs);
                Assert.Equal(0, Selection.activeContextInstanceID);

                Selection.SetFullSelection(new Object[] { a, b }, a, null, DataMode.Disabled);
                Selection.activeInstanceID = a.GetInstanceID();
                Assert.Equal(new[] { a.GetInstanceID(), b.GetInstanceID() }, Selection.instanceIDs);

                // Undo / Redo restores context + dataModeHint and fires postProcessSelectionMetadata synchronously
                Undo.ClearAll();
                Selection.SetFullSelection(new Object[] { a }, a, ctx, DataMode.Authoring);
                Undo.IncrementCurrentGroup();
                Selection.SetFullSelection(new Object[] { b }, b, c, DataMode.Runtime);
                Undo.IncrementCurrentGroup();
                FlushSelectionUpdate();
                postMetaHits = 0;
                Undo.PerformUndo();
                Assert.Equal(new[] { a.GetInstanceID() }, Selection.instanceIDs);
                Assert.Equal(ctx.GetInstanceID(), Selection.activeContextInstanceID);
                Assert.Equal(DataMode.Authoring, Selection.dataModeHint);
                Assert.Equal(1, postMetaHits);
                Undo.PerformRedo();
                Assert.Equal(new[] { b.GetInstanceID() }, Selection.instanceIDs);
                Assert.Equal(c.GetInstanceID(), Selection.activeContextInstanceID);
                Assert.Equal(DataMode.Runtime, Selection.dataModeHint);
                Assert.Equal(2, postMetaHits);

                // Same-frame SetFullSelection -> Undo.PerformUndo() -> update must not double-fire postProcessSelectionMetadata
                Undo.ClearAll();
                Selection.SetFullSelection(new Object[] { a }, a, ctx, DataMode.Authoring);
                Undo.IncrementCurrentGroup();
                Selection.SetFullSelection(new Object[] { b }, b, c, DataMode.Runtime);
                Undo.IncrementCurrentGroup();
                postMetaHits = 0;
                Undo.PerformUndo();
                Assert.Equal(1, postMetaHits);
                FlushSelectionUpdate();
                Assert.Equal(1, postMetaHits);

                // Throwing postProcessSelectionMetadata handler must not skip selectionChanged on that update
                Action throwingPostMeta = () => throw new InvalidOperationException("postMeta boom");
                Selection.postProcessSelectionMetadata += throwingPostMeta;
                try
                {
                    selChangedHits = 0;
                    using var logs = new RecordedLogs();
                    Selection.SetFullSelection(new Object[] { a, c }, c, null, DataMode.Mixed);
                    FlushSelectionUpdate();
                    Assert.Equal(1, selChangedHits);
                    Assert.Contains(logs.Logged, m => m.Contains("postMeta boom"));
                }
                finally
                {
                    Selection.postProcessSelectionMetadata -= throwingPostMeta;
                }

                // Destroying context preserves activeContextInstanceID while activeContext returns null
                int ctxId = ctx.GetInstanceID();
                Selection.SetFullSelection(new Object[] { a, b }, a, ctx, DataMode.Runtime);
                Object.DestroyImmediate(ctx);
                Assert.Equal(ctxId, Selection.activeContextInstanceID);
                Assert.Null(Selection.activeContext);
                Assert.Equal(DataMode.Runtime, Selection.dataModeHint);
                Selection.activeInstanceID = a.GetInstanceID();
                Assert.Equal(new[] { a.GetInstanceID() }, Selection.instanceIDs);
                Assert.Equal(0, Selection.activeContextInstanceID);
                Assert.Equal(DataMode.Disabled, Selection.dataModeHint);
            }
            finally
            {
                Selection.postProcessSelectionMetadata -= onPostMeta;
                Selection.selectionChanged -= onSelChanged;
                Selection.objects = Array.Empty<Object>();
                FlushSelectionUpdate();
                Undo.ClearAll();
                if (a != null) Object.DestroyImmediate(a);
                if (b != null) Object.DestroyImmediate(b);
                if (c != null) Object.DestroyImmediate(c);
                if (ctx != null) Object.DestroyImmediate(ctx);
            }
        }

        [Fact]
        public void SelectionDestroyedEventsFireForSelectedAndNonSelectedObjects()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            var a = new GameObject("DestA");
            var b = new GameObject("DestB");
            var ctx = new GameObject("DestCtx");
            int aId = a.GetInstanceID();
            int bId = b.GetInstanceID();
            int ctxId = ctx.GetInstanceID();
            var selDestroyed = new List<int>();
            var nonSelDestroyed = new List<int>();
            Action<int> onSel = id => selDestroyed.Add(id);
            Action<int> onNonSel = id => nonSelDestroyed.Add(id);
            Selection.selectedObjectWasDestroyed += onSel;
            Selection.nonSelectedObjectWasDestroyed += onNonSel;
            try
            {
                Selection.SetActiveObjectWithContext(a, ctx);
                Object.DestroyImmediate(b);
                Assert.DoesNotContain(bId, selDestroyed);
                Assert.Contains(bId, nonSelDestroyed);

                selDestroyed.Clear();
                nonSelDestroyed.Clear();
                Object.DestroyImmediate(ctx);
                Assert.DoesNotContain(ctxId, selDestroyed);
                Assert.Contains(ctxId, nonSelDestroyed);

                selDestroyed.Clear();
                nonSelDestroyed.Clear();
                Object.DestroyImmediate(a);
                Assert.Contains(aId, selDestroyed);
                Assert.DoesNotContain(aId, nonSelDestroyed);
            }
            finally
            {
                Selection.selectedObjectWasDestroyed -= onSel;
                Selection.nonSelectedObjectWasDestroyed -= onNonSel;
                Selection.objects = Array.Empty<Object>();
                if (a != null) Object.DestroyImmediate(a);
                if (b != null) Object.DestroyImmediate(b);
                if (ctx != null) Object.DestroyImmediate(ctx);
            }
        }

        [Fact]
        public void SelectionGetObjectsModeFiltersEditableAssetsAndPrefabs()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            var normal = new GameObject("Normal");
            var locked = new GameObject("Locked") { hideFlags = HideFlags.NotEditable };
            var prefabAsset = new GameObject("FakePrefabAsset") { IsPersistentAsset = true, m_IsPrefabAsset = true };
            var persistentSo = ScriptableObject.CreateInstance<ScriptableObject>();
            persistentSo.IsPersistentAsset = true;
            try
            {
                Selection.objects = new Object[] { normal, locked, prefabAsset, persistentSo };
                Assert.Equal(4, Selection.GetObjectsMode(SelectionMode.Unfiltered).Length);
                var editable = Selection.GetObjectsMode(SelectionMode.Editable);
                Assert.Contains(normal, editable);
                Assert.DoesNotContain(locked, editable);
                var noPrefab = Selection.GetObjectsMode(SelectionMode.ExcludePrefab);
                Assert.DoesNotContain(prefabAsset, noPrefab);
                Assert.Contains(normal, noPrefab);
                var assetsOnly = Selection.GetObjectsMode(SelectionMode.Assets);
                Assert.DoesNotContain(normal, assetsOnly);
                Assert.Contains(prefabAsset, assetsOnly);
                Assert.Contains(persistentSo, assetsOnly);
                var filteredAssets = Selection.GetFiltered<ScriptableObject>(SelectionMode.Assets);
                Assert.Single(filteredAssets);
                Assert.Same(persistentSo, filteredAssets[0]);
            }
            finally
            {
                Selection.objects = Array.Empty<Object>();
                Object.DestroyImmediate(normal);
                Object.DestroyImmediate(locked);
                Object.DestroyImmediate(prefabAsset, true);
                Object.DestroyImmediate(persistentSo, true);
            }
        }

        [Fact]
        public void SelectionHelpersReportStubsOnUnmeasuredFamily()
        {
            using var release = TestRelease.Pin(TestRelease.Unmeasured);
            var a = new GameObject("UnmA");
            try
            {
                Selection.objects = Array.Empty<Object>();
                Action<int> intCb = _ => { };
                Action actCb = () => { };
                var checks = new (string Key, Action Call)[]
                {
                    ("UnityEditor.Selection.dataModeHint", () => _ = Selection.dataModeHint),
                    ("UnityEditor.Selection.activeContextInstanceID", () => _ = Selection.activeContextInstanceID),
                    ("UnityEditor.Selection.assetGUIDsDeepSelection", () => _ = Selection.assetGUIDsDeepSelection),
                    ("UnityEditor.Selection.SetSelectionWithActiveObject", () => Selection.SetSelectionWithActiveObject(new Object[] { a }, a)),
                    ("UnityEditor.Selection.SetSelectionWithActiveInstanceID", () => Selection.SetSelectionWithActiveInstanceID(new[] { a.GetInstanceID() }, a.GetInstanceID())),
                    ("UnityEditor.Selection.SetFullSelection", () => Selection.SetFullSelection(new Object[] { a }, a, null, DataMode.Runtime)),
                    ("UnityEditor.Selection.SetFullSelectionByID", () => Selection.SetFullSelectionByID(new[] { a.GetInstanceID() }, a.GetInstanceID(), 0, DataMode.Runtime)),
                    ("UnityEditor.Selection.SetSelection", () => Selection.SetSelection(new Object[] { a }, a)),
                    ("UnityEditor.Selection.SetSelection", () => Selection.SetSelection(a)),
                    ("UnityEditor.Selection.UpdateSelectionMetaData", () => Selection.UpdateSelectionMetaData(a, DataMode.Authoring)),
                    ("UnityEditor.Selection.GetObjectsMode", () => _ = Selection.GetObjectsMode(SelectionMode.Unfiltered)),
                    ("UnityEditor.Selection.selectedObjectWasDestroyed", () => Selection.selectedObjectWasDestroyed += intCb),
                    ("UnityEditor.Selection.nonSelectedObjectWasDestroyed", () => Selection.nonSelectedObjectWasDestroyed += intCb),
                    ("UnityEditor.Selection.postProcessSelectionMetadata", () => Selection.postProcessSelectionMetadata += actCb),
                };
                foreach (var (key, call) in checks)
                {
                    Stubs.Forget(key);
                    int before = StubHits(key);
                    call();
                    Assert.True(StubHits(key) > before, $"Expected Stubs.NotImplemented for {key}");
                }
                Assert.Empty(Selection.instanceIDs);
            }
            finally
            {
                Selection.objects = Array.Empty<Object>();
                Object.DestroyImmediate(a);
            }
        }

        [Fact]
        public void EditorApplicationCallbacksLegacyOrderAndHelpersMatchUnity6000()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            var order = new List<string>();
#pragma warning disable 618
            EditorApplication.CallbackFunction hierLeg = () => order.Add("h:legacy");
            Action hierMod = () => order.Add("h:modern");
            EditorApplication.CallbackFunction projLeg = () => order.Add("p:legacy");
            Action projMod = () => order.Add("p:modern");
            EditorApplication.CallbackFunction pmLeg = () => order.Add("pm:legacy");
            Action<PauseState> pauseMod = s => order.Add("pause:" + s);
            Action<PlayModeStateChange> pmMod = s => order.Add("pm:" + s);
            Action quitMod = () => order.Add("quit:modern");
            UnityAction quitInt = () => order.Add("quit:internal");
            EditorApplication.CallbackFunction refHier = () => order.Add("refreshHierarchy");
            EditorApplication.CallbackFunction dirtySort = () => order.Add("dirtySort");
            EditorApplication.CallbackFunction searchCb = () => order.Add("search");
            EditorApplication.CallbackFunction labelsCb = () => order.Add("labels");
            EditorApplication.CallbackFunction bundleCb = () => order.Add("bundle");
            EditorApplication.CallbackFunction savedCb = () => order.Add("saved");
            EditorApplication.CallbackFunction winCb = () => order.Add("windowsReordered");
            UnityAction projLoaded = () => order.Add("projectWasLoaded");

            EditorApplication.hierarchyWindowChanged += hierLeg;
            EditorApplication.hierarchyChanged += hierMod;
            EditorApplication.projectWindowChanged += projLeg;
            EditorApplication.projectChanged += projMod;
            EditorApplication.playmodeStateChanged += pmLeg;
            EditorApplication.pauseStateChanged += pauseMod;
            EditorApplication.playModeStateChanged += pmMod;
            EditorApplication.quitting += quitMod;
            EditorApplication.editorApplicationQuit += quitInt;
            EditorApplication.refreshHierarchy += refHier;
            EditorApplication.dirtyHierarchySorting += dirtySort;
            EditorApplication.searchChanged += searchCb;
            EditorApplication.assetLabelsChanged += labelsCb;
            EditorApplication.assetBundleNameChanged += bundleCb;
            EditorApplication.fileMenuSaved += savedCb;
            EditorApplication.windowsReordered += winCb;
            EditorApplication.projectWasLoaded += projLoaded;
            var origPaused = EditorApplication.isPaused;
            var origShortcut = EditorApplication.doPressedKeysTriggerAnyShortcut;
            try
            {
                var ea = typeof(EditorApplication);
                ea.GetMethod("Internal_CallHierarchyHasChanged", k_AnyStatic).Invoke(null, null);
                ea.GetMethod("Internal_CallProjectHasChanged", k_AnyStatic).Invoke(null, null);
                EditorApplication.isPaused = !origPaused;
                EditorApplication.isPaused = origPaused;
                EditorApplication.Internal_PlayModeStateChanged(PlayModeStateChange.EnteredPlayMode);
                EditorApplication.Internal_Quitting();
                EditorApplication.RepaintHierarchyWindow();
                EditorApplication.DirtyHierarchyWindowSorting();
                EditorApplication.Internal_CallSearchHasChanged();
                EditorApplication.Internal_CallAssetLabelsHaveChanged();
                EditorApplication.Internal_CallAssetBundleNameChanged();
                EditorApplication.Internal_FileMenuSaved();
                ea.GetMethod("Internal_CallWindowsReordered", k_AnyStatic).Invoke(null, null);
                ea.GetMethod("Internal_ProjectWasLoaded", k_AnyStatic).Invoke(null, null);

                Assert.Equal(new[]
                {
                    "h:legacy", "h:modern",
                    "p:legacy", "p:modern",
                    "pm:legacy", origPaused ? "pause:Unpaused" : "pause:Paused",
                    "pm:legacy", origPaused ? "pause:Paused" : "pause:Unpaused",
                    "pm:legacy", "pm:EnteredPlayMode",
                    "quit:modern", "quit:internal",
                    "refreshHierarchy", "dirtySort",
                    "search", "labels", "bundle", "saved",
                    "windowsReordered", "projectWasLoaded",
                }, order);

                // doPressedKeysTriggerAnyShortcut
                var shortcutCall = ea.GetMethod("DoPressedKeysTriggerAnyShortcutHandler", k_AnyStatic);
                EditorApplication.doPressedKeysTriggerAnyShortcut = null;
                Assert.False((bool)shortcutCall.Invoke(null, null));
                EditorApplication.doPressedKeysTriggerAnyShortcut = () => true;
                Assert.True((bool)shortcutCall.Invoke(null, null));

                // Internal_CallDelayFunctions drains once and defers re-entrant additions
                var delayOrder = new List<string>();
                EditorApplication.delayCall += () =>
                {
                    delayOrder.Add("first");
                    EditorApplication.delayCall += () => delayOrder.Add("second");
                };
                EditorApplication.Internal_CallDelayFunctions();
                Assert.Equal(new[] { "first" }, delayOrder);
                EditorApplication.Internal_CallDelayFunctions();
                Assert.Equal(new[] { "first", "second" }, delayOrder);

                // Internal_CallUpdateFunctions + Internal_InvokeTickEvents
                int upd = 0, tck = 0;
                EditorApplication.CallbackFunction uCb = () => upd++;
                EditorApplication.CallbackFunction tCb = () => tck++;
                EditorApplication.update += uCb;
                EditorApplication.tick += tCb;
                try
                {
                    EditorApplication.Internal_CallUpdateFunctions();
                    EditorApplication.Internal_InvokeTickEvents();
                    Assert.Equal(1, upd);
                    Assert.Equal(1, tck);
                }
                finally
                {
                    EditorApplication.update -= uCb;
                    EditorApplication.tick -= tCb;
                }
            }
            finally
            {
                EditorApplication.hierarchyWindowChanged -= hierLeg;
                EditorApplication.hierarchyChanged -= hierMod;
                EditorApplication.projectWindowChanged -= projLeg;
                EditorApplication.projectChanged -= projMod;
                EditorApplication.playmodeStateChanged -= pmLeg;
                EditorApplication.pauseStateChanged -= pauseMod;
                EditorApplication.playModeStateChanged -= pmMod;
                EditorApplication.quitting -= quitMod;
                EditorApplication.editorApplicationQuit -= quitInt;
                EditorApplication.refreshHierarchy -= refHier;
                EditorApplication.dirtyHierarchySorting -= dirtySort;
                EditorApplication.searchChanged -= searchCb;
                EditorApplication.assetLabelsChanged -= labelsCb;
                EditorApplication.assetBundleNameChanged -= bundleCb;
                EditorApplication.fileMenuSaved -= savedCb;
                EditorApplication.windowsReordered -= winCb;
                EditorApplication.projectWasLoaded -= projLoaded;
                EditorApplication.isPaused = origPaused;
                EditorApplication.doPressedKeysTriggerAnyShortcut = origShortcut;
            }
#pragma warning restore 618
        }

        [Fact]
        public void EditorApplicationQueriesReloadLocksAndObsoleteSceneWrappersMatchUnity6000()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
#pragma warning disable 618
            Assert.Equal(ScriptingRuntimeVersion.Latest, EditorApplication.scriptingRuntimeVersion);
            Assert.True(EditorApplication.IsInitialized());
            Assert.Equal("LastOpenedScene", EditorApplication.kLastOpenedScene);
            Assert.False(EditorApplication.isBuildingAnyResources);
            Assert.False(EditorApplication.isPackageManagerDisabled);
            Assert.True(EditorApplication.buildSessionGUID.Empty());
            Assert.Same(RenderSettings.GetRenderSettings(), EditorApplication.renderSettings);
            Assert.False(EditorApplication.SaveCurrentSceneIfUserWantsToForce());
            EditorApplication.SetSceneRepaintDirty();
            EditorApplication.RequestRepaintAllViews();

            // GetDefaultProjectName prefers ProjectRootPath over ProjectPath (ProjectView)
            var prevRoot = ProjectInfo.ProjectRootPath;
            var prevPath = ProjectInfo.ProjectPath;
            try
            {
                ProjectInfo.ProjectRootPath = "/tmp/MyRealGame/";
                ProjectInfo.ProjectPath = "/tmp/MyRealGame/Library/Unbound/ProjectView";
                Assert.Equal("MyRealGame", EditorApplication.GetDefaultProjectName());
            }
            finally
            {
                ProjectInfo.ProjectRootPath = prevRoot;
                ProjectInfo.ProjectPath = prevPath;
            }

            // CanReloadAssemblies with nested locks and extra unlock
            Assert.True(EditorApplication.CanReloadAssemblies());
            EditorApplication.LockReloadAssemblies();
            Assert.False(EditorApplication.CanReloadAssemblies());
            EditorApplication.LockReloadAssemblies();
            EditorApplication.UnlockReloadAssemblies();
            Assert.False(EditorApplication.CanReloadAssemblies());
            EditorApplication.UnlockReloadAssemblies();
            Assert.True(EditorApplication.CanReloadAssemblies());
            EditorApplication.UnlockReloadAssemblies();
            Assert.True(EditorApplication.CanReloadAssemblies());

            // ValidateMenuItem
            Menu.AddMenuItem("Tests/S11Enabled", "", false, 0, () => { }, () => true);
            Menu.AddMenuItem("Tests/S11Disabled", "", false, 0, () => { }, () => false);
            try
            {
                Assert.True(EditorApplication.ValidateMenuItem("Tests/S11Enabled"));
                Assert.False(EditorApplication.ValidateMenuItem("Tests/S11Disabled"));
                Assert.False(EditorApplication.ValidateMenuItem("Tests/S11Missing"));
                Assert.False(EditorApplication.ValidateMenuItem(""));
                Assert.False(EditorApplication.ValidateMenuItem(null));
            }
            finally
            {
                Menu.RemoveMenuItem("Tests/S11Enabled");
                Menu.RemoveMenuItem("Tests/S11Disabled");
            }

            // Obsolete scene wrappers in Play mode vs Edit mode
            bool prevPlaying = EditorSession.IsPlaying;
            try
            {
                EditorSession.IsPlaying = true;
                Assert.Throws<InvalidOperationException>(() => EditorApplication.OpenScene("Assets/Missing.unity"));
                using (var logs = new RecordedLogs())
                {
                    Assert.Throws<InvalidOperationException>(() => EditorApplication.OpenSceneAdditive("Assets/Missing.unity"));
                    Assert.Contains(logs.Logged, m => m.Contains("Warning:") && m.Contains("Exiting playmode."));
                }
                Assert.Throws<InvalidOperationException>(() => EditorApplication.MarkSceneDirty());
                Assert.Throws<InvalidOperationException>(() => EditorApplication.SaveScene());
                Assert.Throws<InvalidOperationException>(() => EditorApplication.SaveScene("Assets/Out.unity"));
                Assert.Throws<InvalidOperationException>(() => EditorApplication.SaveScene("Assets/Out.unity", true));
                Assert.Throws<InvalidOperationException>(() => EditorApplication.SaveCurrentSceneIfUserWantsTo());
                Assert.Throws<InvalidOperationException>(() => EditorSceneManager.SaveCurrentModifiedScenesIfUserWantsTo());
                Assert.Throws<InvalidOperationException>(() => EditorSceneManager.SaveModifiedScenesIfUserWantsTo(Array.Empty<UnityEngine.SceneManagement.Scene>()));
                Assert.Throws<ArgumentNullException>(() => EditorSceneManager.SaveModifiedScenesIfUserWantsTo(null));

                EditorSession.IsPlaying = false;
                Assert.Throws<ArgumentNullException>(() => EditorSceneManager.SaveModifiedScenesIfUserWantsTo(null));
                EditorApplication.NewEmptyScene();
                Assert.False(EditorApplication.isSceneDirty);
                Assert.True(EditorApplication.SaveCurrentSceneIfUserWantsTo());
                EditorApplication.MarkSceneDirty();
                Assert.True(EditorApplication.isSceneDirty);
                EditorApplication.NewScene();
                Assert.False(EditorApplication.isSceneDirty);
                // Clean up default scene objects (Main Camera, Directional Light) so later tests see an empty scene.
                EditorApplication.NewEmptyScene();

                // TogglePlaying requests Play mode transition from Edit mode
                bool prevStartedEdit = EditorSession.StartedInEditMode;
                try
                {
                    EditorSession.StartedInEditMode = true;
                    EditorSession.IsPlaying = false;
                    EditorApplication.TogglePlaying();
                    Assert.True(EditorApplication.isPlayingOrWillChangePlaymode);
                    EditorSession.Request(false); // clear pending request
                }
                finally
                {
                    EditorSession.StartedInEditMode = prevStartedEdit;
                }
            }
            finally
            {
                EditorSession.IsPlaying = prevPlaying;
            }
#pragma warning restore 618
        }

        [Fact]
        public void EditorApplicationHelpersReportStubsOnUnmeasuredFamily()
        {
            using var release = TestRelease.Pin(TestRelease.Unmeasured);
#pragma warning disable 618
            var saveAssets = typeof(EditorApplication).GetMethod("SaveAssets", k_AnyStatic);
            var checks = new (string Key, Action Call)[]
            {
                ("UnityEditor.EditorApplication.kLastOpenedScene", () => _ = EditorApplication.kLastOpenedScene),
                ("UnityEditor.EditorApplication.scriptingRuntimeVersion", () => _ = EditorApplication.scriptingRuntimeVersion),
                ("UnityEditor.EditorApplication.isBuildingAnyResources", () => _ = EditorApplication.isBuildingAnyResources),
                ("UnityEditor.EditorApplication.isPackageManagerDisabled", () => _ = EditorApplication.isPackageManagerDisabled),
                ("UnityEditor.EditorApplication.tagManager", () => _ = EditorApplication.tagManager),
                ("UnityEditor.EditorApplication.renderSettings", () => _ = EditorApplication.renderSettings),
                ("UnityEditor.EditorApplication.buildSessionGUID", () => _ = EditorApplication.buildSessionGUID),
                ("UnityEditor.EditorApplication.IsInitialized", () => _ = EditorApplication.IsInitialized()),
                ("UnityEditor.EditorApplication.CanReloadAssemblies", () => _ = EditorApplication.CanReloadAssemblies()),
                ("UnityEditor.EditorApplication.ValidateMenuItem", () => _ = EditorApplication.ValidateMenuItem("A/B")),
                ("UnityEditor.EditorApplication.SetSceneRepaintDirty", () => EditorApplication.SetSceneRepaintDirty()),
                ("UnityEditor.EditorApplication.GetDefaultProjectName", () => _ = EditorApplication.GetDefaultProjectName()),
                ("UnityEditor.EditorApplication.RequestRepaintAllViews", () => EditorApplication.RequestRepaintAllViews()),
                ("UnityEditor.EditorApplication.Internal_CallUpdateFunctions", () => EditorApplication.Internal_CallUpdateFunctions()),
                ("UnityEditor.EditorApplication.Internal_InvokeTickEvents", () => EditorApplication.Internal_InvokeTickEvents()),
                ("UnityEditor.EditorApplication.Internal_CallDelayFunctions", () => EditorApplication.Internal_CallDelayFunctions()),
                ("UnityEditor.EditorApplication.Internal_SwitchSkin", () => EditorApplication.Internal_SwitchSkin()),
                ("UnityEditor.EditorApplication.Internal_CallSearchHasChanged", () => EditorApplication.Internal_CallSearchHasChanged()),
                ("UnityEditor.EditorApplication.Internal_CallAssetLabelsHaveChanged", () => EditorApplication.Internal_CallAssetLabelsHaveChanged()),
                ("UnityEditor.EditorApplication.Internal_CallAssetBundleNameChanged", () => EditorApplication.Internal_CallAssetBundleNameChanged()),
                ("UnityEditor.EditorApplication.Internal_FileMenuSaved", () => EditorApplication.Internal_FileMenuSaved()),
                ("UnityEditor.EditorApplication.TogglePlaying", () => EditorApplication.TogglePlaying()),
                ("UnityEditor.EditorApplication.isSceneDirty", () => _ = EditorApplication.isSceneDirty),
                ("UnityEditor.EditorApplication.SaveAssets", () => saveAssets.Invoke(null, null)),
                ("UnityEditor.EditorApplication.SaveCurrentSceneIfUserWantsToForce", () => _ = EditorApplication.SaveCurrentSceneIfUserWantsToForce()),
                ("UnityEditor.EditorApplication.SaveCurrentSceneIfUserWantsTo", () => _ = EditorApplication.SaveCurrentSceneIfUserWantsTo()),
                ("UnityEditor.EditorApplication.MarkSceneDirty", () => EditorApplication.MarkSceneDirty()),
                ("UnityEditor.EditorApplication.OpenScene", () => _ = EditorApplication.OpenScene("Assets/A.unity")),
                ("UnityEditor.EditorApplication.OpenSceneAdditive", () => EditorApplication.OpenSceneAdditive("Assets/A.unity")),
                ("UnityEditor.EditorApplication.SaveScene", () => _ = EditorApplication.SaveScene()),
                ("UnityEditor.EditorApplication.SaveScene", () => _ = EditorApplication.SaveScene("Assets/A.unity")),
                ("UnityEditor.EditorApplication.SaveScene", () => _ = EditorApplication.SaveScene("Assets/A.unity", true)),
                ("UnityEditor.EditorApplication.NewScene", () => EditorApplication.NewScene()),
                ("UnityEditor.EditorApplication.NewEmptyScene", () => EditorApplication.NewEmptyScene()),
                ("UnityEditor.EditorApplication.LoadLevelInPlayMode", () => EditorApplication.LoadLevelInPlayMode("Assets/A.unity")),
                ("UnityEditor.EditorApplication.LoadLevelAdditiveInPlayMode", () => EditorApplication.LoadLevelAdditiveInPlayMode("Assets/A.unity")),
                ("UnityEditor.EditorApplication.LoadLevelAsyncInPlayMode", () => _ = EditorApplication.LoadLevelAsyncInPlayMode("Assets/A.unity")),
                ("UnityEditor.EditorApplication.LoadLevelAdditiveAsyncInPlayMode", () => _ = EditorApplication.LoadLevelAdditiveAsyncInPlayMode("Assets/A.unity")),
            };
#pragma warning restore 618
            foreach (var (key, call) in checks)
            {
                Stubs.Forget(key);
                int before = StubHits(key);
                call();
                Assert.True(StubHits(key) > before, $"Expected Stubs.NotImplemented for {key}");
            }
        }

        [Fact]
        public void DomainReloadStripsNewSelectionAndEditorApplicationDelegates()
        {
            using var _ = TestRelease.Pin(TestRelease.Measured);
            var tempDir = Path.Combine(Path.GetTempPath(), "unbound-s11-reload-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var dllPath = Path.Combine(tempDir, "S11Sub.dll");
            var src = @"
using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Events;
public static class S11Subscriber
{
    public static void OnInt(int id) { }
    public static void OnAction() { }
    public static void OnCallback() { }
    public static bool OnShortcut() => true;
    public static void OnCtxProp(GenericMenu m, SerializedProperty p) { }
    public static void OnProjItem(int id, Rect r) { }
}
";
            var refs = new List<MetadataReference>
            {
                MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(GameObject).Assembly.Location),
                MetadataReference.CreateFromFile(typeof(UnityEditor.Editor).Assembly.Location),
            };
            var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location);
            foreach (var name in new[] { "System.Runtime.dll", "netstandard.dll" })
            {
                var p = Path.Combine(runtimeDir, name);
                if (File.Exists(p)) refs.Add(MetadataReference.CreateFromFile(p));
            }
            var comp = CSharpCompilation.Create("S11Sub",
                new[] { CSharpSyntaxTree.ParseText(src) }, refs,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var emit = comp.Emit(dllPath);
            Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));

            Action<int> hostSelDest = _ => { };
            Action hostPostMeta = () => { };
            UnityAction hostQuit = () => { };
            EditorApplication.CallbackFunction hostGlobal = () => { };
            try
            {
                CollectibleContexts.Use("S11Test", alc =>
                {
                    try
                    {
                        var asm = alc.LoadFromAssemblyPath(dllPath);
                var sub = asm.GetType("S11Subscriber");
                var dInt = (Action<int>)Delegate.CreateDelegate(typeof(Action<int>), sub.GetMethod("OnInt"));
                var dAct = (Action)Delegate.CreateDelegate(typeof(Action), sub.GetMethod("OnAction"));
                var dUnity = (UnityAction)Delegate.CreateDelegate(typeof(UnityAction), sub.GetMethod("OnAction"));
                var dCb = (EditorApplication.CallbackFunction)Delegate.CreateDelegate(typeof(EditorApplication.CallbackFunction), sub.GetMethod("OnCallback"));
                var dShort = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), sub.GetMethod("OnShortcut"));
                var dCtx = (EditorApplication.SerializedPropertyCallbackFunction)Delegate.CreateDelegate(typeof(EditorApplication.SerializedPropertyCallbackFunction), sub.GetMethod("OnCtxProp"));
                var dProj = (EditorApplication.ProjectWindowItemInstanceCallback)Delegate.CreateDelegate(typeof(EditorApplication.ProjectWindowItemInstanceCallback), sub.GetMethod("OnProjItem"));

                Selection.selectedObjectWasDestroyed += hostSelDest;
                Selection.selectedObjectWasDestroyed += dInt;
                Selection.nonSelectedObjectWasDestroyed += dInt;
                Selection.postProcessSelectionMetadata += hostPostMeta;
                Selection.postProcessSelectionMetadata += dAct;
                EditorApplication.editorApplicationQuit += hostQuit;
                EditorApplication.editorApplicationQuit += dUnity;
                EditorApplication.projectWasLoaded += dUnity;
                EditorApplication.globalEventHandler += hostGlobal;
                EditorApplication.globalEventHandler += dCb;
                EditorApplication.doPressedKeysTriggerAnyShortcut += dShort;
                EditorApplication.contextualPropertyMenu += dCtx;
                EditorApplication.projectWindowItemInstanceOnGUI += dProj;

                EditStartupDomainReload.StripAllDomainDelegates(alc);

                Assert.Equal(new Delegate[] { hostQuit }, EditorApplication.editorApplicationQuit.GetInvocationList());
                Assert.Null(EditorApplication.projectWasLoaded);
                Assert.Equal(new Delegate[] { hostGlobal }, EditorApplication.globalEventHandler.GetInvocationList());
                Assert.Null(EditorApplication.doPressedKeysTriggerAnyShortcut);
                Assert.Null(EditorApplication.contextualPropertyMenu);
                Assert.Null(EditorApplication.projectWindowItemInstanceOnGUI);

                var selDestField = (Delegate)typeof(Selection).GetField("s_SelectedObjectWasDestroyed", k_AnyStatic).GetValue(null);
                var nonSelDestField = (Delegate)typeof(Selection).GetField("s_NonSelectedObjectWasDestroyed", k_AnyStatic).GetValue(null);
                var postMetaField = (Delegate)typeof(Selection).GetField("s_PostProcessSelectionMetadata", k_AnyStatic).GetValue(null);
                var selDestList = selDestField.GetInvocationList();
                Assert.Contains(hostSelDest, selDestList);
                Assert.DoesNotContain(dInt, selDestList);
                Assert.All(selDestList, d => Assert.NotSame(alc, System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(d.Method.DeclaringType.Assembly)));
                Assert.Null(nonSelDestField);
                        Assert.Equal(new Delegate[] { hostPostMeta }, postMetaField.GetInvocationList());
                    }
                    finally
                    {
                        EditStartupDomainReload.StripAllDomainDelegates(alc);
                        Selection.selectedObjectWasDestroyed -= hostSelDest;
                        Selection.postProcessSelectionMetadata -= hostPostMeta;
                        EditorApplication.editorApplicationQuit -= hostQuit;
                        EditorApplication.globalEventHandler -= hostGlobal;
                    }
                });
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
}
