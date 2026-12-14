using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public sealed class PlayModeFastEntryTests
    {
        static JsonDocument Exec(string tool, object arguments = null)
        {
            var payload = JsonSerializer.Serialize(new { tool, arguments = arguments ?? new { } });
            var raw = EditMcpBridge.Execute(Encoding.UTF8.GetBytes(payload));
            return JsonDocument.Parse(raw);
        }

        static void CleanupOpenScenes()
        {
            foreach (var scene in SceneRegistry.Loaded.ToArray())
            {
                if (scene == null || SceneRegistry.IsDontDestroyOnLoad(scene)) continue;
                foreach (var root in scene.Roots.ToArray())
                    if (root != null && !root.m_Destroyed) Object.DestroyImmediate(root);
            }
            Selection.objects = Array.Empty<Object>();
        }

        sealed class ThrowingHashCodeBehaviour : MonoBehaviour
        {
            public override int GetHashCode()
            {
                if (m_Destroyed)
                    throw new MissingReferenceException("Destroyed object GetHashCode called");
                return base.GetHashCode();
            }
        }

        [Fact]
        public void ObjectDispatcherDestructionUsesReferenceEqualityWhenGetHashCodeThrows()
        {
            using var dispatcher = new ObjectDispatcher();
            dispatcher.EnableTransformTracking<ThrowingHashCodeBehaviour>(ObjectDispatcher.TransformTrackingType.GlobalTRS);

            var go = new GameObject("ThrowingHashProbe");
            var comp = go.AddComponent<ThrowingHashCodeBehaviour>();
            try
            {
                // Seed the transform tracking dictionary with the live component.
                _ = dispatcher.GetTransformChangesAndClear(typeof(ThrowingHashCodeBehaviour), ObjectDispatcher.TransformTrackingType.GlobalTRS);

                // Destroying the GameObject invokes ObjectDispatch.Destroyed -> TransformQueue.Forget(comp).
                // Must not throw MissingReferenceException from comp.GetHashCode().
                var ex = Record.Exception(() => Object.DestroyImmediate(go));
                Assert.Null(ex);
                Assert.True(comp.m_Destroyed);
            }
            finally
            {
                if (!go.m_Destroyed) Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void StaticBatchingDestroysAutomaticSceneCombinedMeshesAcrossRepeatedPlayCycles()
        {
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            string prevProjectPath = ProjectInfo.ProjectPath;
            string prevProjectRoot = ProjectInfo.ProjectRootPath;
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-static-batch-cycles-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.ProjectRootPath = tempDir;
                EditorSession.InteractiveEditMode = true;
                EditorSession.IsPlaying = false;
                StaticBatchingUtility.ResetDomainState();
                Assert.True(PlayerSettings.IsStaticBatchingEnabledSilent(EditorUserBuildSettings.activeBuildTarget));

                Mesh MakeUnitTriangle(string name)
                {
                    var m = new Mesh { name = name };
                    m.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
                    m.triangles = new[] { 0, 1, 2 };
                    m.RecalculateBounds();
                    return m;
                }

                // Cycle 1 and Cycle 2: create two BatchingStatic renderers in Play mode, run
                // automatic static batching, then exit Play mode and verify combined meshes are
                // destroyed while original source meshes stay intact.
                for (int cycle = 0; cycle < 2; cycle++)
                {
                    EditorSession.IsPlaying = true;
                    var m1 = MakeUnitTriangle($"SrcMeshA_{cycle}");
                    var m2 = MakeUnitTriangle($"SrcMeshB_{cycle}");
                    var go1 = new GameObject($"StaticA_{cycle}") { m_StaticEditorFlags = 4u };
                    var go2 = new GameObject($"StaticB_{cycle}") { m_StaticEditorFlags = 4u };
                    var mf1 = go1.AddComponent<MeshFilter>();
                    var mr1 = go1.AddComponent<MeshRenderer>();
                    var mf2 = go2.AddComponent<MeshFilter>();
                    var mr2 = go2.AddComponent<MeshRenderer>();
                    mf1.sharedMesh = m1;
                    mf2.sharedMesh = m2;
                    go1.SetActive(true);
                    go2.SetActive(true);

                    StaticBatchingUtility.CombineSceneStaticIfNeeded();
                    Assert.True(mr1.m_StaticBatched);
                    Assert.True(mr2.m_StaticBatched);
                    Assert.NotNull(mf1.sharedMesh);
                    Assert.Equal("Combined Mesh (root: scene)", mf1.sharedMesh.name);
                    Assert.Same(mf1.sharedMesh, mf2.sharedMesh);
                    var combinedRef = mr1.m_StaticBatchCombinedMesh;

                    // Teardown as ExitPlayMode does.
                    Object.DestroyImmediate(go1);
                    Object.DestroyImmediate(go2);
                    StaticBatchingUtility.ResetDomainState();
                    EditorSession.IsPlaying = false;

                    Assert.NotNull(combinedRef);
                    Assert.True(combinedRef.m_Destroyed, $"Cycle {cycle}: combined mesh must be destroyed on ExitPlayMode");
                    Assert.False(m1.m_Destroyed, $"Cycle {cycle}: source mesh A must survive ResetDomainState");
                    Assert.False(m2.m_Destroyed, $"Cycle {cycle}: source mesh B must survive ResetDomainState");
                    Object.DestroyImmediate(m1);
                    Object.DestroyImmediate(m2);
                }

                // Public StaticBatchingUtility.Combine(gos, null) must NOT be destroyed by ResetDomainState().
                var pm1 = MakeUnitTriangle("PublicSrcA");
                var pm2 = MakeUnitTriangle("PublicSrcB");
                var pgo1 = new GameObject("PublicCombineA");
                var pgo2 = new GameObject("PublicCombineB");
                try
                {
                    var pmf1 = pgo1.AddComponent<MeshFilter>();
                    var pmr1 = pgo1.AddComponent<MeshRenderer>();
                    var pmf2 = pgo2.AddComponent<MeshFilter>();
                    var pmr2 = pgo2.AddComponent<MeshRenderer>();
                    pmf1.sharedMesh = pm1;
                    pmf2.sharedMesh = pm2;
                    StaticBatchingUtility.Combine(new[] { pgo1, pgo2 }, staticBatchRoot: null);
                    var pubCombined = pmr1.m_StaticBatchCombinedMesh;
                    Assert.NotNull(pubCombined);
                    StaticBatchingUtility.ResetDomainState();
                    Assert.False(pubCombined.m_Destroyed, "Public Combine(gos, null) mesh must not be destroyed by ResetDomainState");
                    Object.DestroyImmediate(pubCombined);
                }
                finally
                {
                    if (!pgo1.m_Destroyed) Object.DestroyImmediate(pgo1);
                    if (!pgo2.m_Destroyed) Object.DestroyImmediate(pgo2);
                    if (!pm1.m_Destroyed) Object.DestroyImmediate(pm1);
                    if (!pm2.m_Destroyed) Object.DestroyImmediate(pm2);
                }
            }
            finally
            {
                StaticBatchingUtility.ResetDomainState();
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.InteractiveEditMode = prevInteractive;
                ProjectInfo.ProjectPath = prevProjectPath;
                ProjectInfo.ProjectRootPath = prevProjectRoot;
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void PlayModeRamCacheDefaultsOffAndToggleControlsAllocationAndInvalidation()
        {
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevStartedInEdit = EditorSession.StartedInEditMode;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            bool prevRamCache = EditorSession.PlayModeRamCacheEnabled;
            string prevProjectPath = ProjectInfo.ProjectPath;
            string prevProjectRoot = ProjectInfo.ProjectRootPath;
            string prevUnboundDir = ProjectInfo.UnboundDirectoryPath;
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-play-ram-cache-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
            string sceneFile = Path.Combine(tempDir, "Assets", "RamCacheTest.unity");
            const string MinimalSceneYaml =
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" +
                "--- !u!1 &100\nGameObject:\n  m_ObjectHideFlags: 0\n  m_Name: CacheProbeGo\n  m_IsActive: 1\n  m_Component:\n  - component: {fileID: 101}\n" +
                "--- !u!4 &101\nTransform:\n  m_ObjectHideFlags: 0\n  m_GameObject: {fileID: 100}\n  m_LocalPosition: {x: 1, y: 2, z: 3}\n  m_LocalRotation: {x: 0, y: 0, z: 0, w: 1}\n  m_LocalScale: {x: 1, y: 1, z: 1}\n  m_Children: []\n  m_Father: {fileID: 0}\n";
            File.WriteAllText(sceneFile, MinimalSceneYaml);
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.ProjectRootPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, "Library", "Unbound");
                EditorSession.StartedInEditMode = true;
                EditorSession.InteractiveEditMode = true;
                EditorSession.IsPlaying = false;

                // Default must be OFF and hold zero cached entries.
                EditorSession.PlayModeRamCacheEnabled = false;
                Assert.False(EditorSession.PlayModeRamCacheEnabled);
                Assert.Equal(0, EditorSession.PlayModeRamCacheCount);

                // Verify MCP settings surface reports playModeRamCache=false by default.
                using (var getOff = Exec("project_settings_get", new { section = "editor" }))
                {
                    Assert.True(getOff.RootElement.GetProperty("ok").GetBoolean());
                    Assert.False(getOff.RootElement.GetProperty("result").GetProperty("editor").GetProperty("playModeRamCache").GetBoolean());
                }

                // Load clean file-backed scene and run 2 Edit -> Play -> Exit Play cycles with RAM cache OFF.
                var initialDocs = EditStartupDomainReload.ParseYamlDocuments(MinimalSceneYaml);
                CleanupOpenScenes();
                SceneRegistry.ClearPlayModeScenes();
                var scene = SceneRegistry.Create("RamCacheTest", "Assets/RamCacheTest.unity", 0);
                scene.OpenedInEditor = true;
                scene.IsLoaded = true;
                scene.LoadingState = Scene.LoadingState.Loaded;
                SceneRegistry.Loaded.Add(scene);
                SceneRegistry.Active = scene;
                var built = SceneLoader.BuildPrepared(scene, initialDocs, firstOverride: true);
                SceneLoader.ActivateRoots(built.Roots);
                scene.IsDirty = false;
                scene.DirtyID = 0;

                for (int cycle = 0; cycle < 2; cycle++)
                {
                    using var enter = Exec("play_enter", new { disableDomainReload = true, disableSceneReload = false });
                    Assert.True(enter.RootElement.GetProperty("ok").GetBoolean());
                    Assert.True(EditorSession.IsPlaying);
                    Assert.Equal(0, EditorSession.PlayModeRamCacheCount);

                    // Mutate scene during Play mode; Exit Play must restore clean Edit state.
                    var probeInPlay = GameObject.Find("CacheProbeGo");
                    Assert.NotNull(probeInPlay);
                    probeInPlay.transform.position = new Vector3(99f, 99f, 99f);

                    using var stop = Exec("play_stop");
                    Assert.True(stop.RootElement.GetProperty("ok").GetBoolean());
                    Assert.False(EditorSession.IsPlaying);
                    Assert.Equal(0, EditorSession.PlayModeRamCacheCount);

                    var restored = GameObject.Find("CacheProbeGo");
                    Assert.NotNull(restored);
                    Assert.Equal(new Vector3(1f, 2f, 3f), restored.transform.position);
                    Assert.False(SceneRegistry.Active.IsDirty);
                }

                // Toggle ON via MCP project_settings_set.
                using (var setOn = Exec("project_settings_set", new { section = "editor", values = new { playModeRamCache = true } }))
                {
                    Assert.True(setOn.RootElement.GetProperty("ok").GetBoolean());
                    Assert.True(setOn.RootElement.GetProperty("result").GetProperty("editor").GetProperty("playModeRamCache").GetBoolean());
                }
                Assert.True(EditorSession.PlayModeRamCacheEnabled);

                using (var enterOn = Exec("play_enter", new { disableDomainReload = true, disableSceneReload = false }))
                    Assert.True(enterOn.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal(1, EditorSession.PlayModeRamCacheCount);

                using (var stopOn = Exec("play_stop"))
                    Assert.True(stopOn.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal(1, EditorSession.PlayModeRamCacheCount);
                Assert.False(SceneRegistry.Active.IsDirty);

                // AssetDatabase.Invalidate() must evict cached scene documents.
                AssetDatabase.Invalidate();
                Assert.Equal(0, EditorSession.PlayModeRamCacheCount);

                // Re-populate cache, edit the scene file on disk, and verify stale cache is not served.
                using (var enterOn2 = Exec("play_enter", new { disableDomainReload = true, disableSceneReload = false }))
                    Assert.True(enterOn2.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal(1, EditorSession.PlayModeRamCacheCount);
                using (var stopOn2 = Exec("play_stop"))
                    Assert.True(stopOn2.RootElement.GetProperty("ok").GetBoolean());

                string updatedSceneYaml = MinimalSceneYaml.Replace("m_LocalPosition: {x: 1, y: 2, z: 3}", "m_LocalPosition: {x: 7, y: 8, z: 9}");
                File.WriteAllText(sceneFile, updatedSceneYaml);
                File.SetLastWriteTimeUtc(sceneFile, DateTime.UtcNow.AddSeconds(5));
                using (var enterAfterEdit = Exec("play_enter", new { disableDomainReload = true, disableSceneReload = false }))
                    Assert.True(enterAfterEdit.RootElement.GetProperty("ok").GetBoolean());
                var editedProbe = GameObject.Find("CacheProbeGo");
                Assert.NotNull(editedProbe);
                Assert.Equal(new Vector3(7f, 8f, 9f), editedProbe.transform.position);
                using (var stopAfterEdit = Exec("play_stop"))
                    Assert.True(stopAfterEdit.RootElement.GetProperty("ok").GetBoolean());

                // EditorSceneManager.SaveScene must invalidate cached scene documents.
                Assert.Equal(1, EditorSession.PlayModeRamCacheCount);
                Assert.True(EditorSceneManager.SaveScene(SceneManager.GetActiveScene()));
                Assert.Equal(0, EditorSession.PlayModeRamCacheCount);

                // Bounded LRU cap: seeding > 8 distinct scene files must never exceed 8 entries.
                var dummyDocs = EditStartupDomainReload.ParseYamlDocuments(MinimalSceneYaml);
                for (int i = 0; i < 12; i++)
                {
                    string extra = Path.Combine(tempDir, "Assets", $"LruScene_{i}.unity");
                    File.WriteAllText(extra, MinimalSceneYaml);
                    EditorSession.SeedPlayModeRamCache(extra, dummyDocs);
                }
                Assert.Equal(8, EditorSession.PlayModeRamCacheCount);

                // Toggle OFF via MCP and verify immediate release.
                using (var setOff = Exec("project_settings_set", new { section = "editor", values = new { playModeRamCache = false } }))
                {
                    Assert.True(setOff.RootElement.GetProperty("ok").GetBoolean());
                    Assert.False(setOff.RootElement.GetProperty("result").GetProperty("editor").GetProperty("playModeRamCache").GetBoolean());
                }
                Assert.Equal(0, EditorSession.PlayModeRamCacheCount);
            }
            finally
            {
                if (EditorSession.IsPlaying)
                {
                    try { using var _ = Exec("play_stop"); } catch { }
                }
                CleanupOpenScenes();
                EditorSession.PlayModeRamCacheEnabled = prevRamCache;
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.StartedInEditMode = prevStartedInEdit;
                EditorSession.InteractiveEditMode = prevInteractive;
                ProjectInfo.ProjectPath = prevProjectPath;
                ProjectInfo.ProjectRootPath = prevProjectRoot;
                ProjectInfo.UnboundDirectoryPath = prevUnboundDir;
                Undo.ClearAll();
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void UnsavedEditModeMutationsSurvivePlayAndExitPlay()
        {
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevStartedInEdit = EditorSession.StartedInEditMode;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            bool prevRamCache = EditorSession.PlayModeRamCacheEnabled;
            string prevProjectPath = ProjectInfo.ProjectPath;
            string prevProjectRoot = ProjectInfo.ProjectRootPath;
            string prevUnboundDir = ProjectInfo.UnboundDirectoryPath;
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-dirty-play-cycle-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.ProjectRootPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, "Library", "Unbound");
                EditorSession.StartedInEditMode = true;
                EditorSession.InteractiveEditMode = true;
                EditorSession.PlayModeRamCacheEnabled = false;
                EditorSession.IsPlaying = false;

                using var sceneNew = Exec("scene_new", new { setup = "EmptyScene", mode = "Single" });
                Assert.True(sceneNew.RootElement.GetProperty("ok").GetBoolean());

                using var created = Exec("gameobject_create", new { name = "UnsavedEditCube", position = new[] { 4f, 5f, 6f } });
                Assert.True(created.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(SceneRegistry.Active.IsDirty);

                using (var enter = Exec("play_enter", new { disableDomainReload = true, disableSceneReload = false }))
                    Assert.True(enter.RootElement.GetProperty("ok").GetBoolean());

                var inPlay = GameObject.Find("UnsavedEditCube");
                Assert.NotNull(inPlay);
                Assert.Equal(new Vector3(4f, 5f, 6f), inPlay.transform.position);
                inPlay.transform.position = new Vector3(-10f, -20f, -30f);

                using (var stop = Exec("play_stop"))
                    Assert.True(stop.RootElement.GetProperty("ok").GetBoolean());

                var afterStop = GameObject.Find("UnsavedEditCube");
                Assert.NotNull(afterStop);
                Assert.Equal(new Vector3(4f, 5f, 6f), afterStop.transform.position);
                Assert.True(SceneRegistry.Active.IsDirty);
                // Dirty temp snapshot must never enter the persistent RAM cache.
                Assert.Equal(0, EditorSession.PlayModeRamCacheCount);
            }
            finally
            {
                if (EditorSession.IsPlaying)
                {
                    try { using var _ = Exec("play_stop"); } catch { }
                }
                CleanupOpenScenes();
                EditorSession.PlayModeRamCacheEnabled = prevRamCache;
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.StartedInEditMode = prevStartedInEdit;
                EditorSession.InteractiveEditMode = prevInteractive;
                ProjectInfo.ProjectPath = prevProjectPath;
                ProjectInfo.ProjectRootPath = prevProjectRoot;
                ProjectInfo.UnboundDirectoryPath = prevUnboundDir;
                Undo.ClearAll();
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        sealed class DerivedRuntimeInitAttribute : RuntimeInitializeOnLoadMethodAttribute
        {
            public DerivedRuntimeInitAttribute(RuntimeInitializeLoadType loadType) : base(loadType) { }
        }

        static class DerivedInitProbe
        {
            internal static int Calls;

            [DerivedRuntimeInit(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
            static void OnAfterAssembliesLoaded() => Calls++;

            [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
            static void GenericIgnored<T>() => Calls += 100;

            [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterAssembliesLoaded)]
            static void ParameterizedIgnored(int x) => Calls += 1000 + x;
        }

        [Fact]
        public void RuntimeInitializersCacheRunsAcrossRepeatedCallsAndInvalidatesOnClear()
        {
            int runs = 0;
            var prevHook = RuntimeInitializers.BeforeRunForTests;
            RuntimeInitializers.BeforeRunForTests = _ => runs++;
            try
            {
                RuntimeInitializers.ClearDomainCaches();
                RuntimeInitializers.Run(RuntimeInitializeLoadType.BeforeSceneLoad);
                RuntimeInitializers.Run(RuntimeInitializeLoadType.AfterSceneLoad);
                RuntimeInitializers.Run(RuntimeInitializeLoadType.BeforeSceneLoad);
                Assert.Equal(3, runs);

                RuntimeInitializers.ClearDomainCaches();
                RuntimeInitializers.Run(RuntimeInitializeLoadType.SubsystemRegistration);
                Assert.Equal(4, runs);

                // Derived RuntimeInitializeOnLoadMethodAttribute subclasses must be discovered.
                var method = typeof(DerivedInitProbe).GetMethod("OnAfterAssembliesLoaded",
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
                Assert.NotNull(method);
                bool matched = false;
                foreach (var data in method.CustomAttributes)
                {
                    if (typeof(RuntimeInitializeOnLoadMethodAttribute).IsAssignableFrom(data.AttributeType))
                        matched = true;
                }
                Assert.True(matched);
            }
            finally
            {
                RuntimeInitializers.BeforeRunForTests = prevHook;
                RuntimeInitializers.ClearDomainCaches();
            }
        }

        [Fact]
        public void LoadEditorDomainWithAlreadyLeftEditModeDoesNotDoubleFireTransitionEvents()
        {
            bool prevPlaying = EditorSession.IsPlaying;
            bool prevStartedInEdit = EditorSession.StartedInEditMode;
            bool prevInteractive = EditorSession.InteractiveEditMode;
            bool prevRamCache = EditorSession.PlayModeRamCacheEnabled;
            string prevProjectPath = ProjectInfo.ProjectPath;
            string prevProjectRoot = ProjectInfo.ProjectRootPath;
            string prevUnboundDir = ProjectInfo.UnboundDirectoryPath;
            string tempDir = Path.Combine(Path.GetTempPath(), "unbound-play-domain-events-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(tempDir, "Assets"));
            int exitingEditCount = 0;
            int beforeReloadCount = 0;
            int afterReloadCount = 0;
            void OnPlayModeState(PlayModeStateChange state)
            {
                if (state == PlayModeStateChange.ExitingEditMode) exitingEditCount++;
            }
            void OnBeforeReload() => beforeReloadCount++;
            void OnAfterReload() => afterReloadCount++;
            EditorApplication.playModeStateChanged += OnPlayModeState;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeReload;
            AssemblyReloadEvents.afterAssemblyReload += OnAfterReload;
            try
            {
                ProjectInfo.ProjectPath = tempDir;
                ProjectInfo.ProjectRootPath = tempDir;
                ProjectInfo.UnboundDirectoryPath = Path.Combine(tempDir, "Library", "Unbound");
                EditorSession.StartedInEditMode = true;
                EditorSession.InteractiveEditMode = true;
                EditorSession.PlayModeRamCacheEnabled = false;
                EditorSession.IsPlaying = false;

                // Simulate EnterInteractivePlayMode's alreadyLeftEditMode=true handoff:
                // LeaveEditModeForPlay + AssemblyReloadEvents.RaiseBefore already fired once, so
                // LoadEditorDomain(..., alreadyLeftEditMode: true) must NOT fire either a second
                // time, while still raising afterAssemblyReload once.
                EditorInitialization.LoadEditorDomain(
                    enteringPlayMode: true, startScene: null, alreadyLeftEditMode: true);
                Assert.Equal(0, exitingEditCount);
                Assert.Equal(0, beforeReloadCount);
                Assert.Equal(1, afterReloadCount);

                // Full interactive play_enter fires ExitingEditMode exactly once.
                using var sceneNew = Exec("scene_new", new { setup = "EmptyScene", mode = "Single" });
                Assert.True(sceneNew.RootElement.GetProperty("ok").GetBoolean());

                using var enter = Exec("play_enter", new { disableDomainReload = false, disableSceneReload = false });
                Assert.True(enter.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(EditorSession.IsPlaying);
                Assert.Equal(1, exitingEditCount);

                using var stop = Exec("play_stop");
                Assert.True(stop.RootElement.GetProperty("ok").GetBoolean());
                Assert.False(EditorSession.IsPlaying);
            }
            finally
            {
                EditorApplication.playModeStateChanged -= OnPlayModeState;
                AssemblyReloadEvents.beforeAssemblyReload -= OnBeforeReload;
                AssemblyReloadEvents.afterAssemblyReload -= OnAfterReload;
                if (EditorSession.IsPlaying)
                {
                    try { using var _ = Exec("play_stop"); } catch { }
                }
                CleanupOpenScenes();
                EditorSession.PlayModeRamCacheEnabled = prevRamCache;
                EditorSession.IsPlaying = prevPlaying;
                EditorSession.StartedInEditMode = prevStartedInEdit;
                EditorSession.InteractiveEditMode = prevInteractive;
                ProjectInfo.ProjectPath = prevProjectPath;
                ProjectInfo.ProjectRootPath = prevProjectRoot;
                ProjectInfo.UnboundDirectoryPath = prevUnboundDir;
                Undo.ClearAll();
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
