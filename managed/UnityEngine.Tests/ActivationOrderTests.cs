using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Unbound.Runtime;
using Unbound.Tests;
using UnityEditor;
using UnityEngine.SceneManagement;
using Xunit;

namespace UnityEngine.Tests
{
    public class ActivationOrderRecorder : MonoBehaviour
    {
        internal static readonly List<string> s_Log = new List<string>();
        internal static bool s_RecordDestroy;
        internal static bool s_RecordPlayMode;
        public string Label;

        void Awake() => Note("A");
        void OnEnable() => Note("E");
        void OnDisable() => Note("D");
        void OnDestroy() { if (s_RecordDestroy) Note("X"); }

        void Note(string callback)
        {
            if (Label != null)
                s_Log.Add(s_RecordPlayMode
                    ? Label + ":" + callback + ":" + (Application.isPlaying ? "play" : "edit")
                    : Label + ":" + callback);
        }
    }

    [DefaultExecutionOrder(-10)]
    public class EarlyActivationOrderRecorder : ActivationOrderRecorder
    {
    }

    public class OtherActivationOrderRecorder : ActivationOrderRecorder
    {
    }

    [ExecuteAlways]
    public class EditActivationOrderRecorder : ActivationOrderRecorder
    {
    }

    [ExecuteAlways, DefaultExecutionOrder(-10)]
    public class EarlyEditActivationOrderRecorder : ActivationOrderRecorder
    {
    }

    /// <summary>The order of a hierarchy's callbacks when it is activated or deactivated (Unity 6000.0.71f1,
    /// tests/projects/activationcontrols).</summary>
    [Collection("Frames")]
    public class ActivationOrderTests : System.IDisposable
    {
        readonly System.IDisposable m_Release = TestRelease.Pin(TestRelease.Measured);

        public void Dispose() => m_Release.Dispose();

        static Dictionary<string, GameObject> Tree(bool active = true)
        {
            var nodes = new Dictionary<string, GameObject>();
            foreach (var name in new[] { "P", "C1", "G", "C2" }) nodes[name] = new GameObject(name);
            if (!active) nodes["P"].SetActive(false);
            nodes["C1"].transform.SetParent(nodes["P"].transform, false);
            nodes["G"].transform.SetParent(nodes["C1"].transform, false);
            nodes["C2"].transform.SetParent(nodes["P"].transform, false);
            return nodes;
        }

        static T Add<T>(Dictionary<string, GameObject> nodes, string node, string label) where T : ActivationOrderRecorder
        {
            var r = nodes[node].AddComponent<T>();
            r.Label = label;
            return r;
        }

        static string[] Logged(System.Action action)
        {
            ActivationOrderRecorder.s_Log.Clear();
            action();
            var log = ActivationOrderRecorder.s_Log.ToArray();
            ActivationOrderRecorder.s_Log.Clear();
            return log;
        }

        [Fact]
        public void DeactivationRunsInHierarchyPostOrderWhateverTheExecutionOrder()
        {
            var t = Tree();
            try
            {
                Add<ActivationOrderRecorder>(t, "C2", "C2");
                Add<ActivationOrderRecorder>(t, "G", "G");
                Add<ActivationOrderRecorder>(t, "P", "P.a");
                Add<EarlyActivationOrderRecorder>(t, "P", "P.early");
                Add<ActivationOrderRecorder>(t, "C1", "C1");
                Assert.Equal(new[] { "G:D", "C1:D", "C2:D", "P.a:D", "P.early:D" }, Logged(() => t["P"].SetActive(false)));
                // A subtree: its children before it.
                t["P"].SetActive(true);
                Assert.Equal(new[] { "G:D", "C1:D" }, Logged(() => t["C1"].SetActive(false)));
            }
            finally
            {
                Object.DestroyImmediate(t["P"]);
            }
        }

        [Fact]
        public void ActivationRunsInExecutionOrderThenOldestRuntimeObjectFirst()
        {
            var t = Tree();
            try
            {
                Add<ActivationOrderRecorder>(t, "C2", "C2");
                Add<OtherActivationOrderRecorder>(t, "C1", "C1.other");
                Add<ActivationOrderRecorder>(t, "P", "P");
                Add<ActivationOrderRecorder>(t, "G", "G");
                Add<EarlyActivationOrderRecorder>(t, "C2", "C2.early");
                t["P"].SetActive(false);
                // Neither the hierarchy nor the class: execution order, then descending instance id
                // (among runtime objects, creation order); re-enabling one does not move it.
                var c1 = t["C1"].GetComponent<OtherActivationOrderRecorder>();
                t["P"].SetActive(true);
                c1.enabled = false;
                c1.enabled = true;
                t["P"].SetActive(false);
                Assert.Equal(new[] { "C2.early:E", "C2:E", "C1.other:E", "P:E", "G:E" }, Logged(() => t["P"].SetActive(true)));
            }
            finally
            {
                Object.DestroyImmediate(t["P"]);
            }
        }

        [Fact]
        public void AFirstActivationWakesEachScriptInTheSameOrder()
        {
            var t = Tree(active: false);
            try
            {
                Add<ActivationOrderRecorder>(t, "C2", "C2");
                Add<ActivationOrderRecorder>(t, "C1", "C1");
                Add<ActivationOrderRecorder>(t, "P", "P");
                Add<ActivationOrderRecorder>(t, "G", "G");
                Assert.Equal(new[] { "C2:A", "C2:E", "C1:A", "C1:E", "P:A", "P:E", "G:A", "G:E" }, Logged(() => t["P"].SetActive(true)));
            }
            finally
            {
                Object.DestroyImmediate(t["P"]);
            }
        }

        [Fact]
        public void ReparentingUnderAnInactiveParentDeactivatesInPostOrder()
        {
            var t = Tree();
            var holder = new GameObject("H");
            holder.SetActive(false);
            try
            {
                Add<ActivationOrderRecorder>(t, "G", "G");
                Add<ActivationOrderRecorder>(t, "C1", "C1");
                Assert.Equal(new[] { "G:D", "C1:D" }, Logged(() => t["C1"].transform.SetParent(holder.transform, false)));
                Assert.Equal(new[] { "G:E", "C1:E" }, Logged(() => t["C1"].transform.SetParent(t["P"].transform, false)));
            }
            finally
            {
                Object.DestroyImmediate(t["P"]);
                Object.DestroyImmediate(holder);
            }
        }

        // A Play-mode scene with its prefab instance expanded: instance 100's root IP (written after
        // its child IC) and the scene's own GameObject Own.
        const string InstanceScene = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &10
GameObject:
  m_Component:
  - component: {fileID: 11}
  m_Name: Own
  m_IsActive: 1
--- !u!4 &11
Transform:
  m_GameObject: {fileID: 10}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!1 &40
GameObject:
  m_PrefabInstance: {fileID: 100}
  m_Component:
  - component: {fileID: 41}
  m_Name: IC
  m_IsActive: 1
--- !u!4 &41
Transform:
  m_PrefabInstance: {fileID: 100}
  m_GameObject: {fileID: 40}
  m_Children: []
  m_Father: {fileID: 31}
--- !u!1 &30
GameObject:
  m_PrefabInstance: {fileID: 100}
  m_Component:
  - component: {fileID: 31}
  m_Name: IP
  m_IsActive: 1
--- !u!4 &31
Transform:
  m_PrefabInstance: {fileID: 100}
  m_GameObject: {fileID: 30}
  m_Children:
  - {fileID: 41}
  m_Father: {fileID: 0}
--- !u!1001 &100
PrefabInstance:
  m_SourcePrefab: {fileID: 100100000, guid: 0123456789abcdef0123456789abcdef, type: 3}
";

        [Fact]
        public void APlayModeScenesPrefabInstanceIsCopiedWithRuntimeIdsInHierarchyOrder()
        {
            bool playing = EditorSession.IsPlaying;
            EditorSession.IsPlaying = true;
            LoadedFile file = null;
            try
            {
                file = ObjectGraphBuilder.Build(UnityYaml.Parse(InstanceScene), "instance.unity", null, ObjectGraphBuilder.Kind.Scene, null);
            }
            finally
            {
                EditorSession.IsPlaying = playing;
            }
            var own = (GameObject)file.Objects[10];
            var ip = (GameObject)file.Objects[30];
            var ic = (GameObject)file.Objects[40];
            try
            {
                Assert.True(own.GetInstanceID() > 0);
                Assert.True(file.Objects[11].GetInstanceID() > 0);
                // The copy's objects are made after the file's own in hierarchy order, the root
                // before its child (GameObjects, then components).
                Assert.True(ip.GetInstanceID() < 0);
                Assert.True(ip.GetInstanceID() > ic.GetInstanceID());
                Assert.True(file.Objects[31].GetInstanceID() < 0);
                Assert.True(file.Objects[31].GetInstanceID() > file.Objects[41].GetInstanceID());
                // The hierarchy and the component lists are as written.
                Assert.Same(ip.transform, ic.transform.parent);
                Assert.Same(file.Objects[41], ic.transform);
            }
            finally
            {
                foreach (var go in new[] { own, ip }) Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void AnUnmeasuredReleaseKeepsTheHierarchyOrder()
        {
            using var release = TestRelease.Pin(TestRelease.Unmeasured);
            var t = Tree();
            try
            {
                Add<ActivationOrderRecorder>(t, "C2", "C2");
                Add<ActivationOrderRecorder>(t, "G", "G");
                Add<ActivationOrderRecorder>(t, "P", "P");
                Add<ActivationOrderRecorder>(t, "C1", "C1");
                Assert.Equal(new[] { "P:D", "C1:D", "G:D", "C2:D" }, Logged(() => t["P"].SetActive(false)));
                Assert.Equal(new[] { "P:E", "C1:E", "G:E", "C2:E" }, Logged(() => t["P"].SetActive(true)));
            }
            finally
            {
                Object.DestroyImmediate(t["P"]);
            }
        }

        [Fact]
        public void APlayModeSceneLoadWakesInAscendingInstanceIdOrder()
        {
            // A scene's own objects are read in fileID order with ascending ids; runtime objects stand
            // in for them here, so the newest (lowest id) wakes first.
            Assert.Equal(new[] { "G.early:A", "G.early:E", "C1:A", "C1:E", "C2:A", "C2:E", "P:A", "P:E" },
                SceneWake<ActivationOrderRecorder>(playing: true));
        }

        [Fact]
        public void AnEditModeSceneOpenWakesInHierarchyOrder()
        {
            // Unmeasured: an Edit-mode open keeps its prefab instances linked; the hierarchy order.
            Assert.Equal(new[] { "G.early:A", "G.early:E", "P:A", "P:E", "C1:A", "C1:E", "C2:A", "C2:E" },
                SceneWake<EditActivationOrderRecorder>(playing: false));
        }

        static string[] SceneWake<T>(bool playing) where T : ActivationOrderRecorder
        {
            bool wasPlaying = EditorSession.IsPlaying;
            var t = Tree(active: false);
            try
            {
                Add<T>(t, "P", "P");
                Add<T>(t, "C2", "C2");
                Add<T>(t, "C1", "C1");
                Add<EarlyEditActivationOrderRecorder>(t, "G", "G.early");
                var root = t["P"];
                root.m_IsActive = true;
                EditorSession.IsPlaying = playing;
                return Logged(() => SceneLoader.ActivateRoots(new[] { root }));
            }
            finally
            {
                EditorSession.IsPlaying = wasPlaying;
                Object.DestroyImmediate(t["P"]);
            }
        }

        const string k_RecGuid = "11111111111111111111111111111101";
        const string k_EarlyGuid = "11111111111111111111111111111102";
        const string k_EditGuid = "11111111111111111111111111111103";

        static IDisposable RegisterScript(string guid, Type type)
        {
            var field = typeof(GameDomain).GetField("s_ScriptsByGuid", BindingFlags.Static | BindingFlags.NonPublic);
            var map = (Dictionary<string, Type>)field.GetValue(null);
            map[guid] = type;
            return new ActionDispose(() => map.Remove(guid));
        }

        static IDisposable RegisterRecorderScripts()
        {
            var field = typeof(GameDomain).GetField("s_ScriptsByGuid", BindingFlags.Static | BindingFlags.NonPublic);
            var map = (Dictionary<string, Type>)field.GetValue(null);
            map[k_RecGuid] = typeof(ActivationOrderRecorder);
            map[k_EarlyGuid] = typeof(EarlyActivationOrderRecorder);
            map[k_EditGuid] = typeof(EditActivationOrderRecorder);
            return new ActionDispose(() =>
            {
                map.Remove(k_RecGuid);
                map.Remove(k_EarlyGuid);
                map.Remove(k_EditGuid);
            });
        }

        sealed class ActionDispose : IDisposable
        {
            readonly Action m_Action;
            internal ActionDispose(Action action) => m_Action = action;
            public void Dispose() => m_Action();
        }

        // Unsorted own objects (5000 before 1000), two active PrefabInstances (K child of OwnHigh,
        // J root) with MeshRenderer + OffMeshLink on K, plus an inactive PrefabInstance (M).
        static List<YDocument> BuildReloadFixtureDocuments() => UnityYaml.Parse(@"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1001 &9001
PrefabInstance:
  m_SourcePrefab: {fileID: 100100000, guid: aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa, type: 3}
--- !u!1001 &9002
PrefabInstance:
  m_SourcePrefab: {fileID: 100100000, guid: bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb, type: 3}
--- !u!1001 &9003
PrefabInstance:
  m_SourcePrefab: {fileID: 100100000, guid: cccccccccccccccccccccccccccccccc, type: 3}
--- !u!1 &5000
GameObject:
  m_Component:
  - component: {fileID: 5001}
  - component: {fileID: 5002}
  m_Name: OwnHigh
  m_IsActive: 1
--- !u!4 &5001
Transform:
  m_GameObject: {fileID: 5000}
  m_Children:
  - {fileID: 3001}
  m_Father: {fileID: 0}
--- !u!114 &5002
MonoBehaviour:
  m_GameObject: {fileID: 5000}
  m_Enabled: 1
  m_Script: {fileID: 11500000, guid: " + k_RecGuid + @", type: 3}
  Label: OwnHigh
--- !u!1 &1000
GameObject:
  m_Component:
  - component: {fileID: 1001}
  - component: {fileID: 1002}
  - component: {fileID: 1003}
  m_Name: OwnLow
  m_IsActive: 1
--- !u!4 &1001
Transform:
  m_GameObject: {fileID: 1000}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!114 &1002
MonoBehaviour:
  m_GameObject: {fileID: 1000}
  m_Enabled: 1
  m_Script: {fileID: 11500000, guid: " + k_EditGuid + @", type: 3}
  Label: OwnLowEdit
--- !u!114 &1003
MonoBehaviour:
  m_GameObject: {fileID: 1000}
  m_Enabled: 1
  m_Script: {fileID: 11500000, guid: " + k_EarlyGuid + @", type: 3}
  Label: OwnEarly
--- !u!1 &3000
GameObject:
  m_PrefabInstance: {fileID: 9001}
  m_Component:
  - component: {fileID: 3001}
  - component: {fileID: 3002}
  - component: {fileID: 3003}
  - component: {fileID: 3004}
  m_Name: KP
  m_IsActive: 1
--- !u!4 &3001
Transform:
  m_PrefabInstance: {fileID: 9001}
  m_GameObject: {fileID: 3000}
  m_Children:
  - {fileID: 3101}
  m_Father: {fileID: 5001}
--- !u!114 &3002
MonoBehaviour:
  m_PrefabInstance: {fileID: 9001}
  m_GameObject: {fileID: 3000}
  m_Enabled: 1
  m_Script: {fileID: 11500000, guid: " + k_RecGuid + @", type: 3}
  Label: KP
--- !u!23 &3003
MeshRenderer:
  m_PrefabInstance: {fileID: 9001}
  m_GameObject: {fileID: 3000}
  m_Enabled: 1
--- !u!191 &3004
OffMeshLink:
  m_PrefabInstance: {fileID: 9001}
  m_GameObject: {fileID: 3000}
  m_Enabled: 1
--- !u!1 &3100
GameObject:
  m_PrefabInstance: {fileID: 9001}
  m_Component:
  - component: {fileID: 3101}
  - component: {fileID: 3102}
  m_Name: KC
  m_IsActive: 1
--- !u!4 &3101
Transform:
  m_PrefabInstance: {fileID: 9001}
  m_GameObject: {fileID: 3100}
  m_Children: []
  m_Father: {fileID: 3001}
--- !u!114 &3102
MonoBehaviour:
  m_PrefabInstance: {fileID: 9001}
  m_GameObject: {fileID: 3100}
  m_Enabled: 1
  m_Script: {fileID: 11500000, guid: " + k_RecGuid + @", type: 3}
  Label: KC
--- !u!1 &4000
GameObject:
  m_PrefabInstance: {fileID: 9002}
  m_Component:
  - component: {fileID: 4001}
  - component: {fileID: 4002}
  m_Name: JP
  m_IsActive: 1
--- !u!4 &4001
Transform:
  m_PrefabInstance: {fileID: 9002}
  m_GameObject: {fileID: 4000}
  m_Children:
  - {fileID: 4101}
  m_Father: {fileID: 0}
--- !u!114 &4002
MonoBehaviour:
  m_PrefabInstance: {fileID: 9002}
  m_GameObject: {fileID: 4000}
  m_Enabled: 1
  m_Script: {fileID: 11500000, guid: " + k_RecGuid + @", type: 3}
  Label: JP
--- !u!1 &4100
GameObject:
  m_PrefabInstance: {fileID: 9002}
  m_Component:
  - component: {fileID: 4101}
  - component: {fileID: 4102}
  m_Name: JC
  m_IsActive: 1
--- !u!4 &4101
Transform:
  m_PrefabInstance: {fileID: 9002}
  m_GameObject: {fileID: 4100}
  m_Children: []
  m_Father: {fileID: 4001}
--- !u!114 &4102
MonoBehaviour:
  m_PrefabInstance: {fileID: 9002}
  m_GameObject: {fileID: 4100}
  m_Enabled: 1
  m_Script: {fileID: 11500000, guid: " + k_RecGuid + @", type: 3}
  Label: JC
--- !u!1 &6000
GameObject:
  m_PrefabInstance: {fileID: 9003}
  m_Component:
  - component: {fileID: 6001}
  - component: {fileID: 6002}
  m_Name: MP
  m_IsActive: 0
--- !u!4 &6001
Transform:
  m_PrefabInstance: {fileID: 9003}
  m_GameObject: {fileID: 6000}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!114 &6002
MonoBehaviour:
  m_PrefabInstance: {fileID: 9003}
  m_GameObject: {fileID: 6000}
  m_Enabled: 1
  m_Script: {fileID: 11500000, guid: " + k_RecGuid + @", type: 3}
  Label: MP
");

        [Fact]
        public void ReloadedOpenSceneDestroysEditModeObjectsAndReloadsFreshInPlayModeOrder()
        {
            using var assets = AssetDatabase.ListForTests("[]");
            using var scripts = RegisterRecorderScripts();
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var wasOptions = EditorSettings.enterPlayModeOptions;
            var prevReload = SceneLoader.ReloadDocuments;
            GameObject helper = null;
            var loadedEvents = new List<(string Name, int Mode, bool IsLoaded)>();
            UnityEngine.Events.UnityAction<Scene, LoadSceneMode> onLoaded = (s, m) => loadedEvents.Add((s.name, (int)m, s.isLoaded));
            SceneManager.sceneLoaded += onLoaded;
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = false;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.None;
                var scene = scenes.Loaded("ReloadClean", "Assets/Scenes/ReloadClean.unity");
                var docs = BuildReloadFixtureDocuments();
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;

                ActivationOrderRecorder.s_RecordDestroy = true;
                ActivationOrderRecorder.s_RecordPlayMode = true;
                var editLog = Logged(() => SceneLoader.LoadPrepared(scene, docs));
                Assert.Equal(new[] { "OwnLowEdit:A:edit", "OwnLowEdit:E:edit" }, editLog);

                var oldOwnHigh = scene.Roots.Find(r => r.name == "OwnHigh");
                var oldKp = oldOwnHigh.transform.Find("KP").gameObject;
                Assert.NotNull(PrefabLinks.Of(oldKp));
                Assert.True(oldKp.GetInstanceID() > 0);

                // A DontSave helper root in the scene survives reload in Detached.
                helper = new GameObject("EditHelper") { hideFlags = HideFlags.DontSave };
                SceneRegistry.MoveToScene(helper, scene);

                SceneLoader.ReloadDocuments = s => ReferenceEquals(s, scene) ? BuildReloadFixtureDocuments() : null;
                var playLog = Logged(() =>
                {
                    EditorSession.Request(true);
                    EditorSession.ApplyRequest();
                });

                // Edit-mode [ExecuteAlways] stopped and destroyed in Edit mode, then fresh Play-mode
                // objects woke in execution order -> prefab copies reverse creation order -> own objects ascending fileID.
                Assert.Equal(new[]
                {
                    "OwnLowEdit:D:edit", "OwnLowEdit:X:edit",
                    "OwnEarly:A:play", "OwnEarly:E:play",
                    "JC:A:play", "JC:E:play", "JP:A:play", "JP:E:play",
                    "KC:A:play", "KC:E:play", "KP:A:play", "KP:E:play",
                    "OwnLowEdit:A:play", "OwnLowEdit:E:play",
                    "OwnHigh:A:play", "OwnHigh:E:play",
                }, playLog);

                // Old Edit-mode roots are destroyed; DontSave helper survived in Detached.
                Assert.True(oldOwnHigh == null);
                Assert.True(helper != null);
                Assert.Equal(SceneRegistry.Detached.Handle, helper.m_Scene);

                // Fresh Play-mode objects have final immutable ids and no prefab links.
                var newOwnHigh = scene.Roots.Find(r => r.name == "OwnHigh");
                var newOwnLow = scene.Roots.Find(r => r.name == "OwnLow");
                var newJp = scene.Roots.Find(r => r.name == "JP");
                var newMp = scene.Roots.Find(r => r.name == "MP");
                var newKp = newOwnHigh.transform.Find("KP").gameObject;
                Assert.NotNull(newOwnHigh);
                Assert.NotNull(newOwnLow);
                Assert.True(newOwnLow.GetInstanceID() > 0 && newOwnHigh.GetInstanceID() > 0);
                Assert.True(newOwnLow.GetInstanceID() < newOwnHigh.GetInstanceID());
                Assert.True(newKp.GetInstanceID() < 0 && newJp.GetInstanceID() < 0 && newMp.GetInstanceID() < 0);
                Assert.Null(PrefabLinks.Of(newKp));
                Assert.Null(PrefabLinks.Of(newJp));
                Assert.Null(PrefabLinks.Of(newMp));

                // Engine registries (RenderRegistry & ObjectRegistry for OffMeshLink) stay consistent with zero ID mutation.
                var mr = newKp.GetComponent<MeshRenderer>();
                Assert.Contains(mr, RenderRegistry.Renderers);
                mr.enabled = false;
                Assert.DoesNotContain(mr, RenderRegistry.Renderers);
                mr.enabled = true;
                int count = 0;
                foreach (var r in RenderRegistry.Renderers)
                    if (ReferenceEquals(r, mr)) count++;
                Assert.Equal(1, count);

#pragma warning disable CS0618
                var link = newKp.GetComponent<UnityEngine.AI.OffMeshLink>();
#pragma warning restore CS0618
                Assert.True(link.GetInstanceID() < 0);
                Assert.Same(link, ObjectRegistry.FindById(link.GetInstanceID()));

                Assert.Equal(new[] { ("ReloadClean", (int)SceneManagerInternal.PlayModeEntry, true) }, loadedEvents);
            }
            finally
            {
                ActivationOrderRecorder.s_RecordDestroy = false;
                ActivationOrderRecorder.s_RecordPlayMode = false;
                SceneLoader.ReloadDocuments = prevReload;
                SceneManager.sceneLoaded -= onLoaded;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                if (helper != null) Object.DestroyImmediate(helper);
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
                EditorSettings.enterPlayModeOptions = wasOptions;
            }
        }

        [Fact]
        public void ReloadedOpenSceneWithUnsavedEditModeAdditionRetainsObjectsInHierarchyOrder()
        {
            using var assets = AssetDatabase.ListForTests("[]");
            using var scripts = RegisterRecorderScripts();
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var prevReload = SceneLoader.ReloadDocuments;
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = false;
                var scene = scenes.Loaded("UnsavedAdd", "Assets/Scenes/UnsavedAdd.unity");
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                SceneLoader.LoadPrepared(scene, BuildReloadFixtureDocuments());

                // Unsaved runtime object added in Edit mode (as in TransitionProbe) must not be discarded by reload.
                var unsaved = new GameObject("UnsavedEditObject");
                var unsavedRec = unsaved.AddComponent<ActivationOrderRecorder>();
                unsavedRec.Label = "Unsaved";

                bool reloadCalled = false;
                SceneLoader.ReloadDocuments = s => { reloadCalled = true; return BuildReloadFixtureDocuments(); };
                var playLog = Logged(() =>
                {
                    EditorSession.Request(true);
                    EditorSession.ApplyRequest();
                });

                Assert.False(reloadCalled);
                Assert.True(unsaved != null);
                Assert.Contains("Unsaved:A", playLog);
                // Hierarchy order (unmeasured) when kept in-memory: OwnEarly (-10), then OwnHigh before KP/KC, JP/JC, Unsaved.
                Assert.Equal(new[]
                {
                    "OwnEarly:A", "OwnEarly:E",
                    "OwnHigh:A", "OwnHigh:E",
                    "KP:A", "KP:E", "KC:A", "KC:E",
                    "JP:A", "JP:E", "JC:A", "JC:E",
                    "Unsaved:A", "Unsaved:E",
                }, playLog);
                Assert.Null(PrefabLinks.Of(scene.Roots.Find(r => r.name == "JP")));
            }
            finally
            {
                SceneLoader.ReloadDocuments = prevReload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ReloadedOpenSceneWithDirtyOrDestroyedObjectSkipsReload(bool destroyObject)
        {
            using var assets = AssetDatabase.ListForTests("[]");
            using var scripts = RegisterRecorderScripts();
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var prevReload = SceneLoader.ReloadDocuments;
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = false;
                var scene = scenes.Loaded("DirtyEdit", "Assets/Scenes/DirtyEdit.unity");
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                SceneLoader.LoadPrepared(scene, BuildReloadFixtureDocuments());

                var ownHigh = scene.Roots.Find(r => r.name == "OwnHigh");
                var jp = scene.Roots.Find(r => r.name == "JP");
                if (destroyObject) Object.DestroyImmediate(ownHigh);
                else EditorUtility.SetDirty(ownHigh);
                bool reloadCalled = false;
                SceneLoader.ReloadDocuments = s => { reloadCalled = true; return BuildReloadFixtureDocuments(); };
                EditorSession.Request(true);
                EditorSession.ApplyRequest();

                Assert.False(reloadCalled);
                if (destroyObject)
                {
                    Assert.True(ownHigh == null);
                    Assert.Same(jp, scene.Roots.Find(r => r.name == "JP"));
                }
                else Assert.Same(ownHigh, scene.Roots.Find(r => r.name == "OwnHigh"));
            }
            finally
            {
                SceneLoader.ReloadDocuments = prevReload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void OpenSceneOnUnmeasuredReleaseKeepsEditInstancesHierarchyOrderAndNegativeIds(bool disableSceneReload)
        {
            using var unmeasured = TestRelease.Pin(TestRelease.Unmeasured);
            using var assets = AssetDatabase.ListForTests("[]");
            using var scripts = RegisterRecorderScripts();
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var wasOptions = EditorSettings.enterPlayModeOptions;
            var prevReload = SceneLoader.ReloadDocuments;
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = disableSceneReload;
                EditorSettings.enterPlayModeOptions = disableSceneReload ? EnterPlayModeOptions.DisableSceneReload : EnterPlayModeOptions.None;
                var scene = scenes.Loaded("UnmeasuredReload", "Assets/Scenes/UnmeasuredReload.unity");
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                SceneLoader.LoadPrepared(scene, BuildReloadFixtureDocuments());

                var editOwnLow = scene.Roots.Find(r => r.name == "OwnLow");
                bool reloadCalled = false;
                SceneLoader.ReloadDocuments = s => { reloadCalled = true; return BuildReloadFixtureDocuments(); };
                var playLog = Logged(() =>
                {
                    EditorSession.Request(true);
                    EditorSession.ApplyRequest();
                });

                // On an unmeasured release family, EnterPlayMode keeps Edit-mode objects (never
                // destroying them even when DisableSceneReload is set), waking in hierarchy order
                // (Listed) with negative ids.
                Assert.False(reloadCalled);
                Assert.Same(editOwnLow, scene.Roots.Find(r => r.name == "OwnLow"));
                Assert.Equal(new[]
                {
                    "OwnEarly:A", "OwnEarly:E",
                    "OwnHigh:A", "OwnHigh:E",
                    "KP:A", "KP:E", "KC:A", "KC:E",
                    "JP:A", "JP:E", "JC:A", "JC:E",
                }, playLog);
                Assert.True(editOwnLow.GetInstanceID() < 0);
            }
            finally
            {
                SceneLoader.ReloadDocuments = prevReload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
                EditorSettings.enterPlayModeOptions = wasOptions;
            }
        }

        [Fact]
        public void UnmarkedEditModeMutationsSkipDiskReloadAndPreserveState()
        {
            using var assets = AssetDatabase.ListForTests("[]");
            using var scripts = RegisterRecorderScripts();
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var prevReload = SceneLoader.ReloadDocuments;
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = false;
                var scene = scenes.Loaded("SilentEditScene", "Assets/Scenes/SilentEditScene.unity");
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                SceneLoader.LoadPrepared(scene, BuildReloadFixtureDocuments());

                var ownHigh = scene.Roots.Find(r => r.name == "OwnHigh");
                var recorder = ownHigh.GetComponent<ActivationOrderRecorder>();
                // Mutate transform, active state, and MonoBehaviour field WITHOUT SetDirty / MarkSceneDirty.
                ownHigh.transform.position = new Vector3(10f, 2f, -3f);
                ownHigh.SetActive(false);
                recorder.Label = "EditedInMemory";

                bool reloadCalled = false;
                SceneLoader.ReloadDocuments = s => { reloadCalled = true; return BuildReloadFixtureDocuments(); };
                EditorSession.Request(true);
                EditorSession.ApplyRequest();

                Assert.False(reloadCalled);
                Assert.Same(ownHigh, scene.Roots.Find(r => r.name == "OwnHigh"));
                Assert.Equal(new Vector3(10f, 2f, -3f), ownHigh.transform.position);
                Assert.False(ownHigh.activeSelf);
                Assert.Equal("EditedInMemory", recorder.Label);
            }
            finally
            {
                SceneLoader.ReloadDocuments = prevReload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
            }
        }

        [Fact]
        public void EnterPlayModeDoesNotReRunReloadsWhenNoEditSceneQualified()
        {
            using var assets = AssetDatabase.ListForTests("[]");
            using var scripts = RegisterRecorderScripts();
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var prevReload = SceneLoader.ReloadDocuments;
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = false;
                // Untitled scene with no file-backed objects -> PrepareOpenSceneReloads returns null.
                var untitled = scenes.Loaded("Untitled", "");
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;

                int reloadCalls = 0;
                SceneLoader.ReloadDocuments = s => { reloadCalls++; return BuildReloadFixtureDocuments(); };

                // Simulate a BeforeSceneLoad initializer that loads a file-backed additive scene:
                // PlayOpenScenes must NOT re-run PrepareOpenSceneReloads on it in Play mode.
                SceneData additive = null;
                void AddDuringInit(RuntimeInitializeLoadType stage)
                {
                    if (stage != RuntimeInitializeLoadType.BeforeSceneLoad) return;
                    additive = scenes.Loaded("Sub", "Assets/Scenes/Sub.unity");
                    SceneLoader.LoadPrepared(additive, BuildReloadFixtureDocuments());
                }
                RuntimeInitializers.BeforeRunForTests = AddDuringInit;
                try
                {
                    EditorSession.Request(true);
                    EditorSession.ApplyRequest();
                }
                finally
                {
                    RuntimeInitializers.BeforeRunForTests = null;
                }

                Assert.Equal(0, reloadCalls);
                Assert.NotNull(additive);
                Assert.True(additive.IsLoaded);
            }
            finally
            {
                SceneLoader.ReloadDocuments = prevReload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
            }
        }

        [Fact]
        public void EarlyInitializerSeesLoadedSceneAndUnloadingSkipsStaleReload()
        {
            using var assets = AssetDatabase.ListForTests("[]");
            using var scripts = RegisterRecorderScripts();
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var prevReload = SceneLoader.ReloadDocuments;
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = false;
                var scene = scenes.Loaded("EarlyReplaced", "Assets/Scenes/EarlyReplaced.unity");
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                SceneLoader.LoadPrepared(scene, BuildReloadFixtureDocuments());

                SceneLoader.ReloadDocuments = s => ReferenceEquals(s, scene) ? BuildReloadFixtureDocuments() : null;
                bool loadedDuringSubsystemReg = false;
                int loadedCountDuringSubsystemReg = -1;
                RuntimeInitializers.BeforeRunForTests = stage =>
                {
                    if (stage != RuntimeInitializeLoadType.SubsystemRegistration) return;
                    loadedDuringSubsystemReg = new Scene(scene.Handle).isLoaded;
                    loadedCountDuringSubsystemReg = SceneManager.loadedSceneCount;
                    // Simulate a Single load replacing the open scene before BeforeSceneLoad.
                    scene.IsLoaded = false;
                    scene.LoadingState = Scene.LoadingState.NotLoaded;
                    SceneRegistry.Loaded.Remove(scene);
                };
                try
                {
                    EditorSession.Request(true);
                    EditorSession.ApplyRequest();
                }
                finally
                {
                    RuntimeInitializers.BeforeRunForTests = null;
                }

                Assert.True(loadedDuringSubsystemReg);
                Assert.Equal(1, loadedCountDuringSubsystemReg);
                Assert.Empty(scene.Roots);
                Assert.Equal(Scene.LoadingState.NotLoaded, scene.LoadingState);
            }
            finally
            {
                SceneLoader.ReloadDocuments = prevReload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
            }
        }

        [Fact]
        public void RebakingLoadedSceneBesideAnotherStillFiresLightProbesRetetrahedralization()
        {
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            var prevProbes = LightmapSettings.lightProbes;
            int retetCount = 0;
            void OnRetet() => retetCount++;
            LightProbes.needsRetetrahedralization += OnRetet;
            try
            {
                static LightProbes EmptyProbes() => LightProbes.FromJson(
                    System.Text.Json.JsonDocument.Parse("{\"positions\":[],\"coefficients\":[],\"hullRays\":[],\"tetrahedra\":[]}").RootElement);
                var a = scenes.Loaded("SceneA", "Assets/Scenes/SceneA.unity");
                var b = scenes.Loaded("SceneB", "Assets/Scenes/SceneB.unity");
                LightProbes.SceneLoaded(a.Handle.Value, EmptyProbes());
                LightProbes.SceneLoaded(b.Handle.Value, EmptyProbes());
                Assert.Equal(1, retetCount);

                // Rebaking already-loaded scene A beside B (as Lightmapping.Bake does) must still
                // fire needsRetetrahedralization so the combined probe set updates.
                LightProbes.SceneLoaded(a.Handle.Value, EmptyProbes());
                Assert.Equal(2, retetCount);
            }
            finally
            {
                LightProbes.needsRetetrahedralization -= OnRetet;
                LightmapSettings.SetLightProbes(prevProbes);
            }
        }

        [Fact]
        public void MultiSceneReloadResetsLightmapsOnceAndAllOrNothingSkipsPartialReload()
        {
            const string SceneWithLightmapSettings = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!157 &3
LightmapSettings:
  m_ObjectHideFlags: 0
  serializedVersion: 12
  m_LightingDataAsset: {fileID: 0}
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  m_Name: Root
  m_IsActive: 1
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
";
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var prevReload = SceneLoader.ReloadDocuments;
            var prevLightmaps = LightmapSettings.lightmaps;
            var prevProbes = LightmapSettings.lightProbes;
            int retetCount = 0;
            void OnRetet() => retetCount++;
            using (AssetDatabase.ListForTests("[]"))
            using (var scenes = new Unbound.Tests.LightProbesTests.Scenes())
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = false;
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;

                // 1) Two unmodified scenes: scene 0 resets LightmapSettings/LightProbes once for the batch.
                var a = scenes.Loaded("MultiA", "Assets/Scenes/MultiA.unity");
                var b = scenes.Loaded("MultiB", "Assets/Scenes/MultiB.unity");
                SceneLoader.LoadPrepared(a, UnityYaml.Parse(SceneWithLightmapSettings));
                SceneLoader.LoadPrepared(b, UnityYaml.Parse(SceneWithLightmapSettings));
                var oldA = a.Roots[0];
                var oldB = b.Roots[0];

                // Simulate Edit-mode baked lightmaps and probes already loaded for the two scenes.
                LightmapSettings.lightmaps = new[] { new LightmapData { lightmapColor = new Texture2D(2, 2, TextureFormat.RGBA32, false) } };
                static LightProbes EmptyProbes() => LightProbes.FromJson(
                    System.Text.Json.JsonDocument.Parse("{\"positions\":[],\"coefficients\":[],\"hullRays\":[],\"tetrahedra\":[]}").RootElement);
                LightProbes.SceneLoaded(a.Handle.Value, EmptyProbes());
                LightProbes.SceneLoaded(b.Handle.Value, EmptyProbes());
                LightProbes.needsRetetrahedralization += OnRetet;

                SceneLoader.ReloadDocuments = s => UnityYaml.Parse(SceneWithLightmapSettings);
                EditorSession.Request(true);
                EditorSession.ApplyRequest();

                Assert.True(oldA == null && oldB == null);
                Assert.Single(a.Roots);
                Assert.Single(b.Roots);
                // Scene 0's firstOverride=true reset LightmapSettings and LightProbes cleanly.
                Assert.Empty(LightmapSettings.lightmaps);
                Assert.Null(LightmapSettings.lightProbes);
                Assert.Equal(0, retetCount);
            }
            finally
            {
                LightProbes.needsRetetrahedralization -= OnRetet;
                SceneLoader.ReloadDocuments = prevReload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                LightmapSettings.Reset();
                LightmapSettings.lightmaps = prevLightmaps;
                LightmapSettings.SetLightProbes(prevProbes);
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
            }

            // 2) One unmodified + one edited scene: all-or-nothing skips reload for both so lightmaps are untouched.
            using var assets2 = AssetDatabase.ListForTests("[]");
            using var scenes2 = new Unbound.Tests.LightProbesTests.Scenes();
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = false;
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;

                var a = scenes2.Loaded("PartialA", "Assets/Scenes/PartialA.unity");
                var b = scenes2.Loaded("PartialB", "Assets/Scenes/PartialB.unity");
                SceneLoader.LoadPrepared(a, UnityYaml.Parse(SceneWithLightmapSettings));
                SceneLoader.LoadPrepared(b, UnityYaml.Parse(SceneWithLightmapSettings));
                var oldA = a.Roots[0];
                var oldB = b.Roots[0];
                oldB.name = "EditedB";

                LightmapSettings.lightmaps = new[] { new LightmapData { lightmapColor = new Texture2D(2, 2, TextureFormat.RGBA32, false) } };
                bool reloadCalled = false;
                SceneLoader.ReloadDocuments = s => { reloadCalled = true; return UnityYaml.Parse(SceneWithLightmapSettings); };
                EditorSession.Request(true);
                EditorSession.ApplyRequest();

                Assert.False(reloadCalled);
                Assert.Same(oldA, a.Roots[0]);
                Assert.Same(oldB, b.Roots[0]);
                Assert.Single(LightmapSettings.lightmaps);
            }
            finally
            {
                SceneLoader.ReloadDocuments = prevReload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                LightmapSettings.Reset();
                LightmapSettings.lightmaps = prevLightmaps;
                LightmapSettings.SetLightProbes(prevProbes);
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
            }
        }

        interface IEditSnapshotPayload { int Value { get; } }
        [Serializable] sealed class PayloadA : IEditSnapshotPayload { public int Value { get; set; } = 1; }
        [Serializable] sealed class PayloadB : IEditSnapshotPayload { public int Value { get; set; } = 1; }

        sealed class SerializeRefHolder : MonoBehaviour
        {
            [SerializeReference] public IEditSnapshotPayload Payload = new PayloadA { Value = 1 };
        }

        [ExecuteAlways]
        sealed class ExecuteAlwaysInitializer : MonoBehaviour
        {
            public int InitializedOnOpen;
            [NonSerialized] public int RuntimeTick;
            void OnEnable() => InitializedOnOpen = 42;
        }

        [Theory]
        [InlineData("MeshRenderer")]
        [InlineData("Light")]
        [InlineData("Camera")]
        [InlineData("RectTransform")]
        [InlineData("Rigidbody")]
        [InlineData("SerializeReference")]
        public void UnmarkedEditModeMutationsOnEngineComponentsAndSerializeReferenceSkipReload(string kind)
        {
            const string HolderGuid = "cccccccccccccccccccccccccccccccc";
            string sceneYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  - component: {fileID: 103}
  - component: {fileID: 104}
  - component: {fileID: 105}
  - component: {fileID: 106}
  m_Name: RichObj
  m_IsActive: 1
--- !u!224 &101
RectTransform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
  m_SizeDelta: {x: 100, y: 100}
--- !u!23 &102
MeshRenderer:
  m_GameObject: {fileID: 100}
  m_Enabled: 1
--- !u!108 &103
Light:
  m_GameObject: {fileID: 100}
  m_Intensity: 1
--- !u!20 &104
Camera:
  m_GameObject: {fileID: 100}
  field of view: 60
--- !u!54 &105
Rigidbody:
  m_GameObject: {fileID: 100}
  m_IsKinematic: 0
--- !u!114 &106
MonoBehaviour:
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_Script: {fileID: 11500000, guid: " + HolderGuid + @", type: 3}
";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scripts = RegisterScript(HolderGuid, typeof(SerializeRefHolder));
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var prevReload = SceneLoader.ReloadDocuments;
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = false;
                var scene = scenes.Loaded("RichEdit", "Assets/Scenes/RichEdit.unity");
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                SceneLoader.LoadPrepared(scene, UnityYaml.Parse(sceneYaml));

                var go = scene.Roots[0];
                switch (kind)
                {
                    case "MeshRenderer": go.GetComponent<MeshRenderer>().enabled = false; break;
                    case "Light": go.GetComponent<Light>().intensity = 7.5f; break;
                    case "Camera": go.GetComponent<Camera>().fieldOfView = 95f; break;
                    case "RectTransform": go.GetComponent<RectTransform>().sizeDelta = new Vector2(250f, 125f); break;
                    case "Rigidbody": go.GetComponent<Rigidbody>().isKinematic = true; break;
                    case "SerializeReference": go.GetComponent<SerializeRefHolder>().Payload = new PayloadB { Value = 1 }; break;
                }

                bool reloadCalled = false;
                SceneLoader.ReloadDocuments = s => { reloadCalled = true; return UnityYaml.Parse(sceneYaml); };
                EditorSession.Request(true);
                EditorSession.ApplyRequest();

                Assert.False(reloadCalled);
                Assert.Same(go, scene.Roots[0]);
                switch (kind)
                {
                    case "MeshRenderer": Assert.False(go.GetComponent<MeshRenderer>().enabled); break;
                    case "Light": Assert.Equal(7.5f, go.GetComponent<Light>().intensity); break;
                    case "Camera": Assert.Equal(95f, go.GetComponent<Camera>().fieldOfView); break;
                    case "RectTransform": Assert.Equal(new Vector2(250f, 125f), go.GetComponent<RectTransform>().sizeDelta); break;
                    case "Rigidbody": Assert.True(go.GetComponent<Rigidbody>().isKinematic); break;
                    case "SerializeReference": Assert.IsType<PayloadB>(go.GetComponent<SerializeRefHolder>().Payload); break;
                }
            }
            finally
            {
                SceneLoader.ReloadDocuments = prevReload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
            }
        }

        [Fact]
        public void ReadOnlyQueriesAndExecuteAlwaysOnEnableInitStillReloadCleanly()
        {
            const string InitGuid = "dddddddddddddddddddddddddddddddd";
            string sceneYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  m_Name: InitObj
  m_IsActive: 1
--- !u!224 &101
RectTransform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
  m_LocalPosition: {x: 3, y: 4, z: 5}
  m_SizeDelta: {x: 100, y: 100}
--- !u!114 &102
MonoBehaviour:
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_Script: {fileID: 11500000, guid: " + InitGuid + @", type: 3}
";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scripts = RegisterScript(InitGuid, typeof(ExecuteAlwaysInitializer));
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var prevReload = SceneLoader.ReloadDocuments;
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = false;
                var scene = scenes.Loaded("InitScene", "Assets/Scenes/InitScene.unity");
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                SceneLoader.LoadPrepared(scene, UnityYaml.Parse(sceneYaml));

                var oldGo = scene.Roots[0];
                var init = oldGo.GetComponent<ExecuteAlwaysInitializer>();
                Assert.Equal(42, init.InitializedOnOpen);

                // Read-only getters that populate lazy internal caches and [NonSerialized] runtime
                // counters must NOT look like scene edits.
                _ = oldGo.transform.position;
                _ = oldGo.GetComponent<RectTransform>().rect;
                _ = init.destroyCancellationToken;
                init.RuntimeTick = 77;

                bool reloadCalled = false;
                SceneLoader.ReloadDocuments = s => { reloadCalled = true; return UnityYaml.Parse(sceneYaml); };
                EditorSession.Request(true);
                EditorSession.ApplyRequest();

                Assert.True(reloadCalled);
                Assert.True(oldGo == null);
                Assert.Single(scene.Roots);
                Assert.Equal(42, scene.Roots[0].GetComponent<ExecuteAlwaysInitializer>().InitializedOnOpen);
            }
            finally
            {
                SceneLoader.ReloadDocuments = prevReload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
            }
        }

        [Fact]
        public void SaveSceneAfterDestroyImmediatePrunesFileIdsAndAllowsCleanReload()
        {
            const string SceneYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  m_Name: Keep
  m_IsActive: 1
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!1 &200
GameObject:
  m_Component:
  - component: {fileID: 201}
  m_Name: RemoveMe
  m_IsActive: 1
--- !u!4 &201
Transform:
  m_GameObject: {fileID: 200}
  m_Children: []
  m_Father: {fileID: 0}
";
            string tempProject = Path.Combine(Path.GetTempPath(), "unbound-q844-save-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(tempProject, "Assets", "Scenes"));
            string sceneRel = "Assets/Scenes/SaveReload.unity";
            string sceneFull = Path.Combine(tempProject, sceneRel);
            File.WriteAllText(sceneFull, SceneYaml);
            string prevProject = ProjectInfo.ProjectPath;
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var prevReload = SceneLoader.ReloadDocuments;
            try
            {
                ProjectInfo.ProjectPath = tempProject;
                EditorSettings.enterPlayModeOptionsEnabled = false;
                var scene = scenes.Loaded("SaveReload", sceneRel);
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                SceneLoader.LoadPrepared(scene, UnityYaml.Parse(SceneYaml));

                var keep = scene.Roots.Find(r => r.name == "Keep");
                var removeMe = scene.Roots.Find(r => r.name == "RemoveMe");
                EditorUtility.SetDirty(keep);
                Object.DestroyImmediate(removeMe);
                Assert.True(scene.IsDirty);
                Assert.True(EditorUtility.IsDirty(keep));
                Assert.True(scene.FileIds.ContainsKey(removeMe));

                Assert.True(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(new Scene(scene.Handle)));
                Assert.False(scene.IsDirty);
                Assert.False(scene.FileIds.ContainsKey(removeMe));

                bool reloadCalled = false;
                SceneLoader.ReloadDocuments = s =>
                {
                    reloadCalled = true;
                    return UnityYaml.Parse(File.ReadAllText(sceneFull));
                };
                EditorSession.Request(true);
                EditorSession.ApplyRequest();

                Assert.True(reloadCalled);
                Assert.True(keep == null);
                Assert.Single(scene.Roots);
                Assert.Equal("Keep", scene.Roots[0].name);
            }
            finally
            {
                SceneLoader.ReloadDocuments = prevReload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
                ProjectInfo.ProjectPath = prevProject;
                try { Directory.Delete(tempProject, true); } catch { }
            }
        }

        [Fact]
        public void MultiScenePhysics2DQueriesAndCanvasDepthStillReloadCleanly()
        {
            const string SceneAYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  - component: {fileID: 103}
  - component: {fileID: 104}
  - component: {fileID: 105}
  - component: {fileID: 106}
  - component: {fileID: 107}
  m_Name: SceneAObj
  m_IsActive: 1
--- !u!224 &101
RectTransform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!65 &102
BoxCollider:
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_Size: {x: 1, y: 1, z: 1}
--- !u!54 &103
Rigidbody:
  m_GameObject: {fileID: 100}
  m_Mass: 1
--- !u!61 &104
BoxCollider2D:
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_Size: {x: 2, y: 2}
--- !u!50 &105
Rigidbody2D:
  m_GameObject: {fileID: 100}
  m_Mass: 1
--- !u!223 &106
Canvas:
  m_GameObject: {fileID: 100}
  m_Enabled: 1
--- !u!222 &107
CanvasRenderer:
  m_GameObject: {fileID: 100}
--- !u!1 &200
GameObject:
  m_Component:
  - component: {fileID: 201}
  - component: {fileID: 202}
  - component: {fileID: 203}
  m_Name: CamRend
  m_IsActive: 1
--- !u!4 &201
Transform:
  m_GameObject: {fileID: 200}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!23 &202
MeshRenderer:
  m_GameObject: {fileID: 200}
  m_Enabled: 1
--- !u!20 &203
Camera:
  m_GameObject: {fileID: 200}
  m_Enabled: 1
";
            const string SceneBYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &300
GameObject:
  m_Component:
  - component: {fileID: 301}
  - component: {fileID: 302}
  - component: {fileID: 303}
  m_Name: SceneBObj
  m_IsActive: 1
--- !u!4 &301
Transform:
  m_GameObject: {fileID: 300}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!65 &302
BoxCollider:
  m_GameObject: {fileID: 300}
  m_Enabled: 1
  m_Size: {x: 1, y: 1, z: 1}
--- !u!61 &303
BoxCollider2D:
  m_GameObject: {fileID: 300}
  m_Enabled: 1
  m_Size: {x: 1, y: 1}
";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var prevReload = SceneLoader.ReloadDocuments;
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = false;
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;

                var sceneA = scenes.Loaded("PhysA", "Assets/Scenes/PhysA.unity");
                SceneLoader.LoadPrepared(sceneA, UnityYaml.Parse(SceneAYaml));
                var oldA = sceneA.Roots[0];
                var camRend = sceneA.Roots[1];

                // Additive load mutates shared PhysicsWorld.Space and Physics2DWorld.Space lists.
                var sceneB = scenes.Loaded("PhysB", "Assets/Scenes/PhysB.unity");
                SceneLoader.LoadPrepared(sceneB, UnityYaml.Parse(SceneBYaml));
                var oldB = sceneB.Roots[0];

                // Read-only 2D physics queries flush Box2D world, populating Body/Fixtures/ShapeMatrix.
                _ = oldA.GetComponent<BoxCollider2D>().bounds;
                _ = oldA.GetComponent<Rigidbody2D>().Body;
                // Canvas depth update and runtime render counters must not look like scene edits.
                Canvas.ForceUpdateCanvases();
                camRend.GetComponent<MeshRenderer>().m_RenderedFrame = 42;
                camRend.GetComponent<Camera>().m_EmittedUI = 3;

                int reloads = 0;
                SceneLoader.ReloadDocuments = s =>
                {
                    reloads++;
                    return UnityYaml.Parse(s == sceneA ? SceneAYaml : SceneBYaml);
                };
                EditorSession.Request(true);
                EditorSession.ApplyRequest();

                Assert.Equal(2, reloads);
                Assert.True(oldA == null);
                Assert.True(oldB == null);
                Assert.Equal(2, sceneA.Roots.Count);
                Assert.Single(sceneB.Roots);
            }
            finally
            {
                SceneLoader.ReloadDocuments = prevReload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
            }
        }

        [Theory]
        [InlineData("BoxCollider2D")]
        [InlineData("Rigidbody2D")]
        [InlineData("Canvas")]
        public void UnmarkedEditModeMutationsOn2DPhysicsAndCanvasSkipReload(string kind)
        {
            const string SceneYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  - component: {fileID: 103}
  - component: {fileID: 104}
  m_Name: PhysCanvasObj
  m_IsActive: 1
--- !u!224 &101
RectTransform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!61 &102
BoxCollider2D:
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_Size: {x: 1, y: 1}
--- !u!50 &103
Rigidbody2D:
  m_GameObject: {fileID: 100}
  m_GravityScale: 1
--- !u!223 &104
Canvas:
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_SortingOrder: 0
";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var prevReload = SceneLoader.ReloadDocuments;
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = false;
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                var scene = scenes.Loaded("Edit2D", "Assets/Scenes/Edit2D.unity");
                SceneLoader.LoadPrepared(scene, UnityYaml.Parse(SceneYaml));
                var go = scene.Roots[0];
                switch (kind)
                {
                    case "BoxCollider2D": go.GetComponent<BoxCollider2D>().size = new Vector2(5f, 6f); break;
                    case "Rigidbody2D": go.GetComponent<Rigidbody2D>().gravityScale = 3.5f; break;
                    case "Canvas": go.GetComponent<Canvas>().sortingOrder = 7; break;
                }
                bool reloadCalled = false;
                SceneLoader.ReloadDocuments = s => { reloadCalled = true; return UnityYaml.Parse(SceneYaml); };
                EditorSession.Request(true);
                EditorSession.ApplyRequest();

                Assert.False(reloadCalled);
                Assert.Same(go, scene.Roots[0]);
                switch (kind)
                {
                    case "BoxCollider2D": Assert.Equal(new Vector2(5f, 6f), go.GetComponent<BoxCollider2D>().size); break;
                    case "Rigidbody2D": Assert.Equal(3.5f, go.GetComponent<Rigidbody2D>().gravityScale); break;
                    case "Canvas": Assert.Equal(7, go.GetComponent<Canvas>().sortingOrder); break;
                }
            }
            finally
            {
                SceneLoader.ReloadDocuments = prevReload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
            }
        }

        [Fact]
        public void RenderSettingsMutationSkipsReloadWhileSunReadReloadsCleanly()
        {
            const string SceneYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!104 &2
RenderSettings:
  m_Fog: 0
  m_Sun: {fileID: 102}
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  m_Name: SunObj
  m_IsActive: 1
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!108 &102
Light:
  m_GameObject: {fileID: 100}
  m_Type: 1
  m_Intensity: 1
";
            bool prevFog = RenderSettings.fog;
            var prevSun = RenderSettings.sun;
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var prevReload = SceneLoader.ReloadDocuments;

            // 1) Read-only RenderSettings.sun resolution must not block clean reload.
            using (var assets = AssetDatabase.ListForTests("[]"))
            using (var scenes = new Unbound.Tests.LightProbesTests.Scenes())
            {
                try
                {
                    EditorSettings.enterPlayModeOptionsEnabled = false;
                    EditorSession.StartedInEditMode = true;
                    EditorSession.IsPlaying = false;
                    var scene = scenes.Loaded("SunRead", "Assets/Scenes/SunRead.unity");
                    SceneRegistry.Active = scene;
                    SceneLoader.LoadPrepared(scene, UnityYaml.Parse(SceneYaml));
                    var oldGo = scene.Roots[0];
                    Assert.Same(oldGo.GetComponent<Light>(), RenderSettings.sun);

                    bool reloadCalled = false;
                    SceneLoader.ReloadDocuments = s => { reloadCalled = true; return UnityYaml.Parse(SceneYaml); };
                    EditorSession.Request(true);
                    EditorSession.ApplyRequest();

                    Assert.True(reloadCalled);
                    Assert.True(oldGo == null);
                }
                finally
                {
                    SceneLoader.ReloadDocuments = prevReload;
                    if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                    RenderSettings.fog = prevFog;
                    RenderSettings.sun = prevSun;
                    EditorSession.IsPlaying = wasPlaying;
                    EditorSession.StartedInEditMode = wasStartedInEdit;
                    EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
                }
            }

            // 2) Unmarked Edit-mode RenderSettings.fog edit skips reload and preserves the edit.
            using (var assets = AssetDatabase.ListForTests("[]"))
            using (var scenes = new Unbound.Tests.LightProbesTests.Scenes())
            {
                try
                {
                    EditorSettings.enterPlayModeOptionsEnabled = false;
                    EditorSession.StartedInEditMode = true;
                    EditorSession.IsPlaying = false;
                    var scene = scenes.Loaded("FogEdit", "Assets/Scenes/FogEdit.unity");
                    SceneRegistry.Active = scene;
                    SceneLoader.LoadPrepared(scene, UnityYaml.Parse(SceneYaml));
                    var oldGo = scene.Roots[0];
                    RenderSettings.fog = true;

                    bool reloadCalled = false;
                    SceneLoader.ReloadDocuments = s => { reloadCalled = true; return UnityYaml.Parse(SceneYaml); };
                    EditorSession.Request(true);
                    EditorSession.ApplyRequest();

                    Assert.False(reloadCalled);
                    Assert.Same(oldGo, scene.Roots[0]);
                    Assert.True(RenderSettings.fog);
                }
                finally
                {
                    SceneLoader.ReloadDocuments = prevReload;
                    if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                    RenderSettings.fog = prevFog;
                    RenderSettings.sun = prevSun;
                    EditorSession.IsPlaying = wasPlaying;
                    EditorSession.StartedInEditMode = wasStartedInEdit;
                    EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
                }
            }

            // 3) Multi-scene: editing RenderSettings on SceneA then switching active scene to SceneB still skips reload.
            using (var assets = AssetDatabase.ListForTests("[]"))
            using (var scenes = new Unbound.Tests.LightProbesTests.Scenes())
            {
                try
                {
                    EditorSettings.enterPlayModeOptionsEnabled = false;
                    EditorSession.StartedInEditMode = true;
                    EditorSession.IsPlaying = false;
                    var sceneA = scenes.Loaded("FogA", "Assets/Scenes/FogA.unity");
                    SceneRegistry.Active = sceneA;
                    SceneLoader.LoadPrepared(sceneA, UnityYaml.Parse(SceneYaml));
                    var sceneB = scenes.Loaded("FogB", "Assets/Scenes/FogB.unity");
                    SceneLoader.LoadPrepared(sceneB, UnityYaml.Parse(SceneYaml));
                    var oldA = sceneA.Roots[0];
                    RenderSettings.fog = true;
                    Assert.True(SceneManager.SetActiveScene(new Scene(sceneB.Handle)));

                    bool reloadCalled = false;
                    SceneLoader.ReloadDocuments = s => { reloadCalled = true; return UnityYaml.Parse(SceneYaml); };
                    EditorSession.Request(true);
                    EditorSession.ApplyRequest();

                    Assert.False(reloadCalled);
                    Assert.Same(oldA, sceneA.Roots[0]);
                }
                finally
                {
                    SceneLoader.ReloadDocuments = prevReload;
                    if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                    RenderSettings.fog = prevFog;
                    RenderSettings.sun = prevSun;
                    EditorSession.IsPlaying = wasPlaying;
                    EditorSession.StartedInEditMode = wasStartedInEdit;
                    EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
                }
            }
        }

        [Fact]
        public void EmptyFileBackedSceneAlongsideGameplaySceneReloadsCleanly()
        {
            const string EmptyLightingYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!104 &2
RenderSettings:
  m_Fog: 0
--- !u!157 &3
LightmapSettings:
  m_LightingDataAsset: {fileID: 0}
";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scripts = RegisterRecorderScripts();
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var prevReload = SceneLoader.ReloadDocuments;
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = false;
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;

                var lighting = scenes.Loaded("LightingOnly", "Assets/Scenes/LightingOnly.unity");
                SceneLoader.LoadPrepared(lighting, UnityYaml.Parse(EmptyLightingYaml));
                Assert.Empty(lighting.FileIds);
                Assert.Empty(lighting.Roots);

                var gameplay = scenes.Loaded("Gameplay", "Assets/Scenes/Gameplay.unity");
                SceneLoader.LoadPrepared(gameplay, BuildReloadFixtureDocuments());
                var oldKp = gameplay.Roots.Find(r => r.name == "OwnHigh").transform.Find("KP").gameObject;
                Assert.True(oldKp.GetInstanceID() > 0);

                int reloads = 0;
                SceneLoader.ReloadDocuments = s =>
                {
                    reloads++;
                    return s == lighting ? UnityYaml.Parse(EmptyLightingYaml) : BuildReloadFixtureDocuments();
                };
                EditorSession.Request(true);
                EditorSession.ApplyRequest();

                Assert.Equal(2, reloads);
                Assert.Empty(lighting.Roots);
                Assert.True(oldKp == null);
                var newKp = gameplay.Roots.Find(r => r.name == "OwnHigh").transform.Find("KP").gameObject;
                Assert.NotNull(newKp);
                Assert.True(newKp.GetInstanceID() < 0);
            }
            finally
            {
                SceneLoader.ReloadDocuments = prevReload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
            }
        }

        [Fact]
        public void PrefabInstancesSortByFileIdIndependentOfSourceGuid()
        {
            const string TwoPrefabsScene = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1001 &100
PrefabInstance:
  m_SourcePrefab: {fileID: 100100000, guid: ffffffffffffffffffffffffffffffff, type: 3}
--- !u!1001 &200
PrefabInstance:
  m_SourcePrefab: {fileID: 100100000, guid: 00000000000000000000000000000001, type: 3}
--- !u!1 &1001
GameObject:
  m_Component:
  - component: {fileID: 1002}
  m_Name: LowFileIdHighGuid
  m_IsActive: 1
  m_PrefabInstance: {fileID: 100}
--- !u!4 &1002
Transform:
  m_GameObject: {fileID: 1001}
  m_Children: []
  m_Father: {fileID: 0}
  m_PrefabInstance: {fileID: 100}
--- !u!1 &2001
GameObject:
  m_Component:
  - component: {fileID: 2002}
  m_Name: HighFileIdLowGuid
  m_IsActive: 1
  m_PrefabInstance: {fileID: 200}
--- !u!4 &2002
Transform:
  m_GameObject: {fileID: 2001}
  m_Children: []
  m_Father: {fileID: 0}
  m_PrefabInstance: {fileID: 200}
";
            bool playing = EditorSession.IsPlaying;
            EditorSession.IsPlaying = true;
            LoadedFile file = null;
            try
            {
                file = ObjectGraphBuilder.Build(UnityYaml.Parse(TwoPrefabsScene), "twoprefabs.unity", null, ObjectGraphBuilder.Kind.Scene, null);
            }
            finally
            {
                EditorSession.IsPlaying = playing;
            }
            var lowInst = (GameObject)file.Objects[1001];
            var highInst = (GameObject)file.Objects[2001];
            try
            {
                // Instance 100 created first (less-negative runtime id), then instance 200 (more-negative).
                Assert.True(lowInst.GetInstanceID() < 0 && highInst.GetInstanceID() < 0);
                Assert.True(highInst.GetInstanceID() < lowInst.GetInstanceID());
            }
            finally
            {
                Object.DestroyImmediate(lowInst);
                Object.DestroyImmediate(highInst);
            }
        }

        [Fact]
        public void KeptOpenSceneWithDisableSceneReloadKeepsEditModeInstancesWithoutReloading()
        {
            using var assets = AssetDatabase.ListForTests("[]");
            using var scripts = RegisterRecorderScripts();
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            bool wasPlaying = EditorSession.IsPlaying;
            bool wasStartedInEdit = EditorSession.StartedInEditMode;
            bool wasOptEnabled = EditorSettings.enterPlayModeOptionsEnabled;
            var wasOptions = EditorSettings.enterPlayModeOptions;
            var prevReload = SceneLoader.ReloadDocuments;
            try
            {
                EditorSettings.enterPlayModeOptionsEnabled = true;
                EditorSettings.enterPlayModeOptions = EnterPlayModeOptions.DisableSceneReload;
                var scene = scenes.Loaded("KeptFileScene", "Assets/Scenes/KeptFileScene.unity");
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                SceneLoader.LoadPrepared(scene, BuildReloadFixtureDocuments());

                var editOwnHigh = scene.Roots.Find(r => r.name == "OwnHigh");
                bool reloadCalled = false;
                SceneLoader.ReloadDocuments = s => { reloadCalled = true; return BuildReloadFixtureDocuments(); };
                ActivationOrderRecorder.s_RecordDestroy = true;
                ActivationOrderRecorder.s_RecordPlayMode = true;
                var playLog = Logged(() =>
                {
                    EditorSession.Request(true);
                    EditorSession.ApplyRequest();
                });

                Assert.False(reloadCalled);
                Assert.Same(editOwnHigh, scene.Roots.Find(r => r.name == "OwnHigh"));
                Assert.Equal(new[]
                {
                    "OwnLowEdit:D:edit",
                    "OwnEarly:A:play", "OwnEarly:E:play",
                    "OwnHigh:A:play", "OwnHigh:E:play",
                    "KP:A:play", "KP:E:play", "KC:A:play", "KC:E:play",
                    "OwnLowEdit:E:play",
                    "JP:A:play", "JP:E:play", "JC:A:play", "JC:E:play",
                }, playLog);
            }
            finally
            {
                ActivationOrderRecorder.s_RecordDestroy = false;
                ActivationOrderRecorder.s_RecordPlayMode = false;
                SceneLoader.ReloadDocuments = prevReload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                EditorSession.IsPlaying = wasPlaying;
                EditorSession.StartedInEditMode = wasStartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = wasOptEnabled;
                EditorSettings.enterPlayModeOptions = wasOptions;
            }
        }

        [Fact]
        public void UnsortedSceneYamlAssignsOwnObjectIdsInFileIdOrder()
        {
            const string UnsortedScene = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &103003
GameObject:
  m_Component:
  - component: {fileID: 103004}
  m_Name: HigherFileId
  m_IsActive: 1
--- !u!4 &103004
Transform:
  m_GameObject: {fileID: 103003}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!1 &100003
GameObject:
  m_Component:
  - component: {fileID: 100004}
  m_Name: LowerFileId
  m_IsActive: 1
--- !u!4 &100004
Transform:
  m_GameObject: {fileID: 100003}
  m_Children: []
  m_Father: {fileID: 0}
";
            bool playing = EditorSession.IsPlaying;
            EditorSession.IsPlaying = true;
            LoadedFile file = null;
            try
            {
                file = ObjectGraphBuilder.Build(UnityYaml.Parse(UnsortedScene), "unsorted.unity", null, ObjectGraphBuilder.Kind.Scene, null);
            }
            finally
            {
                EditorSession.IsPlaying = playing;
            }
            var higher = (GameObject)file.Objects[103003];
            var lower = (GameObject)file.Objects[100003];
            try
            {
                Assert.True(lower.GetInstanceID() > 0 && higher.GetInstanceID() > 0);
                Assert.True(lower.GetInstanceID() < higher.GetInstanceID());
                Assert.True(file.Objects[100004].GetInstanceID() < file.Objects[103004].GetInstanceID());
            }
            finally
            {
                Object.DestroyImmediate(higher);
                Object.DestroyImmediate(lower);
            }
        }

        // ---- the state a clean reload restores: components Unbound reads but does not write ----

        static string[] ReadStateNames(Type type) => Array.ConvertAll(EditorSession.ReadStateFields(type), f => f.Name);

        [Fact]
        public void ReadStateOfAComponentUnboundDoesNotWriteIsWhatItsReaderAssigns()
        {
            // CanvasRenderer's reader reads m_CullTransparentMesh only; its mesh, materials, color,
            // clipping and depth are set while the canvas draws.
            Assert.Equal(new[] { "m_CullTransparentMesh" }, ReadStateNames(typeof(CanvasRenderer)));
            var controller = ReadStateNames(typeof(CharacterController));
            foreach (var name in new[] { "m_Height", "m_Radius", "m_SlopeLimit", "m_StepOffset", "m_SkinWidth", "m_MinMoveDistance", "m_Center" })
                Assert.Contains(name, controller);
            foreach (var name in new[] { "m_Controller", "m_Velocity", "m_CollisionFlags", "m_SimpleVelocity" })
                Assert.DoesNotContain(name, controller);
            var text = ReadStateNames(typeof(TextMesh));
            foreach (var name in new[] { "m_Text", "m_Font", "m_Color", "m_FontSize", "m_Anchor" })
                Assert.Contains(name, text);
            Assert.DoesNotContain("m_Dirty", text);
            // The modules a particle system reader fills in place are its state; playback is not.
            var particles = ReadStateNames(typeof(ParticleSystem));
            Assert.Contains("m_Main", particles);
            Assert.Contains("m_Emission", particles);
            foreach (var name in new[] { "m_Particles", "m_Time", "m_IsPlaying", "m_Count", "m_BurstCycles" })
                Assert.DoesNotContain(name, particles);
            // What every read resets is no read state (a tilemap's start-up flag and version
            // counters, a director's runtime playback clock, a joint's derived anchor flag); a
            // constant the file selects is (custom vertex streams, composite paths).
            var tilemap = ReadStateNames(typeof(UnityEngine.Tilemaps.Tilemap));
            foreach (var name in new[] { "m_Cells", "m_Color", "m_Origin", "m_AnimationFrameRate" })
                Assert.Contains(name, tilemap);
            foreach (var name in new[] { "m_StartedUp", "m_RenderVersion", "m_ShapeVersion", "m_PreviewCells" })
                Assert.DoesNotContain(name, tilemap);
            // All six animation constraints store serialized state in m_Constraint (Unbound.Runtime.ConstraintData).
            foreach (var constraintType in new[]
            {
                typeof(UnityEngine.Animations.AimConstraint),
                typeof(UnityEngine.Animations.LookAtConstraint),
                typeof(UnityEngine.Animations.ParentConstraint),
                typeof(UnityEngine.Animations.PositionConstraint),
                typeof(UnityEngine.Animations.RotationConstraint),
                typeof(UnityEngine.Animations.ScaleConstraint),
            })
                Assert.Contains("m_Constraint", ReadStateNames(constraintType));
            Assert.DoesNotContain("m_TargetDefaulted", ReadStateNames(typeof(UnityEngine.Video.VideoPlayer)));
            var director = ReadStateNames(typeof(UnityEngine.Playables.PlayableDirector));
            Assert.Contains("m_InitialTime", director);
            Assert.DoesNotContain("m_Time", director);
            var joint = ReadStateNames(typeof(FixedJoint));
            Assert.Contains("m_AutoConfigureConnectedAnchor", joint);
            Assert.DoesNotContain("m_ConnectedAnchorConfigured", joint);
            Assert.Contains("m_CustomVertexStreams", ReadStateNames(typeof(ParticleSystemRenderer)));
            Assert.Contains("m_HavePaths", ReadStateNames(typeof(CompositeCollider2D)));
            // A reference resolved by a ternary (null or the resolved object) is read state.
            Assert.Contains("m_Material", ReadStateNames(typeof(BoxCollider2D)));
            Assert.Contains("m_Font", text);
            // Every engine component class Unbound reads but does not write has its state found.
            foreach (var type in typeof(Object).Assembly.GetTypes())
                if (typeof(Component).IsAssignableFrom(type) && !typeof(MonoBehaviour).IsAssignableFrom(type) && !SceneFiles.Writable(type))
                    _ = EditorSession.ReadStateFields(type);
        }

        const string UnwrittenComponentsYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  - component: {fileID: 103}
  - component: {fileID: 104}
  m_Name: UnwrittenObj
  m_IsActive: 1
--- !u!224 &101
RectTransform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
  m_SizeDelta: {x: 100, y: 100}
--- !u!222 &102
CanvasRenderer:
  m_GameObject: {fileID: 100}
  m_CullTransparentMesh: 1
--- !u!102 &103
TextMesh:
  serializedVersion: 3
  m_GameObject: {fileID: 100}
  m_Text: Hello
  m_CharacterSize: 1
--- !u!143 &104
CharacterController:
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_Height: 2
  m_Radius: 0.5
";

        const string DefaultRenderSettingsYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!104 &2
RenderSettings:
  m_Fog: 0
  m_FogColor: {r: 0.5, g: 0.5, b: 0.5, a: 1}
  m_FogMode: 3
  m_FogDensity: 0.01
  m_LinearFogStart: 0
  m_LinearFogEnd: 300
  m_AmbientSkyColor: {r: 0.212, g: 0.227, b: 0.259, a: 1}
  m_AmbientEquatorColor: {r: 0.114, g: 0.125, b: 0.133, a: 1}
  m_AmbientGroundColor: {r: 0.047, g: 0.043, b: 0.035, a: 1}
  m_AmbientIntensity: 1
  m_AmbientMode: 0
  m_SubtractiveShadowColor: {r: 0.42, g: 0.478, b: 0.627, a: 1}
  m_HaloStrength: 0.5
  m_FlareStrength: 1
  m_FlareFadeSpeed: 3
  m_DefaultReflectionMode: 0
  m_DefaultReflectionResolution: 128
  m_ReflectionBounces: 1
  m_ReflectionIntensity: 1
";

        static void ResetRenderSettingsToDefaults()
        {
            RenderSettings.Read(UnityYaml.Parse(DefaultRenderSettingsYaml)[0].Body, null);
            RenderSettings.s_EnvironmentProbe = null;
            RenderSettings.s_BakedProbe = null;
            RenderSettings.s_BakedReflection = null;
        }

        /// <summary>Edit mode, a scene's Play-mode entry and the RenderSettings in effect, restored
        /// after a test.</summary>
        sealed class PlayEntry : IDisposable
        {
            readonly bool m_Playing = EditorSession.IsPlaying, m_StartedInEdit = EditorSession.StartedInEditMode,
                m_Options = EditorSettings.enterPlayModeOptionsEnabled;
            readonly Func<SceneData, List<YDocument>> m_Reload = SceneLoader.ReloadDocuments;
            readonly string m_Project = ProjectInfo.ProjectPath;
            internal readonly string Project = Path.Combine(Path.GetTempPath(), "unbound-q844-" + Guid.NewGuid().ToString("N"));
            internal bool Reloaded;

            internal PlayEntry()
            {
                Directory.CreateDirectory(Path.Combine(Project, "Assets", "Scenes"));
                ProjectInfo.ProjectPath = Project;
                EditorSettings.enterPlayModeOptionsEnabled = false;
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                ResetRenderSettingsToDefaults();
            }

            internal string File(string relative) => Path.Combine(Project, relative);

            /// <summary>Enters Play mode; a clean reload reads the scene from <paramref name="yaml"/>.</summary>
            internal void Enter(Func<string> yaml) => Enter(_ => yaml());

            internal void Enter(Func<string, string> yamlByPath)
            {
                SceneLoader.ReloadDocuments = s => { Reloaded = true; return UnityYaml.Parse(yamlByPath(s.Path)); };
                EditorSession.Request(true);
                EditorSession.ApplyRequest();
            }

            public void Dispose()
            {
                SceneLoader.ReloadDocuments = m_Reload;
                if (EditorSession.IsPlaying) EditorSession.DestroyPlayModeObjects();
                AnimationSystem.EndPlayModeEntry();
                ResetRenderSettingsToDefaults();
                EditorSession.IsPlaying = m_Playing;
                EditorSession.StartedInEditMode = m_StartedInEdit;
                EditorSettings.enterPlayModeOptionsEnabled = m_Options;
                ProjectInfo.ProjectPath = m_Project;
                try { Directory.Delete(Project, true); } catch (IOException) { }
            }
        }

        [Fact]
        public void RuntimeStateOfComponentsUnboundDoesNotWriteStillReloadsCleanly()
        {
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            var scene = scenes.Loaded("Unwritten", "Assets/Scenes/Unwritten.unity");
            SceneLoader.LoadPrepared(scene, UnityYaml.Parse(UnwrittenComponentsYaml));
            var oldGo = scene.Roots[0];
            // What a drawing canvas sets on its renderers (not in the file, not restored by a reload).
            var canvasRenderer = oldGo.GetComponent<CanvasRenderer>();
            canvasRenderer.SetColor(new Color(1f, 0f, 0f, 0.5f));
            canvasRenderer.absoluteDepth.ToString();
            play.Enter(() => UnwrittenComponentsYaml);
            Assert.True(play.Reloaded);
            Assert.True(oldGo == null);
        }

        const string TilemapYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &200
GameObject:
  m_Component:
  - component: {fileID: 201}
  - component: {fileID: 202}
  m_Name: Map
  m_IsActive: 1
--- !u!4 &201
Transform:
  m_GameObject: {fileID: 200}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!1839735485 &202
Tilemap:
  m_GameObject: {fileID: 200}
  m_Enabled: 1
  m_Tiles: []
  m_AnimationFrameRate: 1
  m_Color: {r: 1, g: 1, b: 1, a: 1}
";

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ATilemapStartedUpAfterItsLoadStillReloadsCleanlyUnlessEdited(bool edit)
        {
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            var scene = scenes.Loaded("Tiles", "Assets/Scenes/Tiles.unity");
            SceneLoader.LoadPrepared(scene, UnityYaml.Parse(TilemapYaml));
            var oldGo = scene.Roots[0];
            var tilemap = oldGo.GetComponent<UnityEngine.Tilemaps.Tilemap>();
            // Its first frame starts the loaded tilemap up; drawing and animation step its versions.
            Assert.False(tilemap.m_StartedUp);
            tilemap.StartUpTiles();
            tilemap.m_RenderVersion++;
            tilemap.m_ShapeVersion++;
            if (edit) tilemap.color = Color.red;
            play.Enter(() => TilemapYaml);
            Assert.Equal(!edit, play.Reloaded);
            Assert.Equal(!edit, oldGo == null);
            if (edit) Assert.Equal(Color.red, tilemap.color);
        }

        [Theory]
        [InlineData("CanvasRenderer")]
        [InlineData("TextMesh")]
        [InlineData("CharacterController")]
        public void ReadStateEditsOfComponentsUnboundDoesNotWriteSkipReload(string kind)
        {
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            var scene = scenes.Loaded("UnwrittenEdit", "Assets/Scenes/UnwrittenEdit.unity");
            SceneLoader.LoadPrepared(scene, UnityYaml.Parse(UnwrittenComponentsYaml));
            var go = scene.Roots[0];
            switch (kind)
            {
                case "CanvasRenderer": go.GetComponent<CanvasRenderer>().cullTransparentMesh = false; break;
                case "TextMesh": go.GetComponent<TextMesh>().text = "Edited"; break;
                case "CharacterController": go.GetComponent<CharacterController>().radius = 3f; break;
            }
            play.Enter(() => UnwrittenComponentsYaml);
            Assert.False(play.Reloaded);
            Assert.Same(go, scene.Roots[0]);
            switch (kind)
            {
                case "CanvasRenderer": Assert.False(go.GetComponent<CanvasRenderer>().cullTransparentMesh); break;
                case "TextMesh": Assert.Equal("Edited", go.GetComponent<TextMesh>().text); break;
                case "CharacterController": Assert.Equal(3f, go.GetComponent<CharacterController>().radius); break;
            }
        }

        sealed class WarningCapture : ILogHandler, IDisposable
        {
            readonly ILogHandler m_Inner = Debug.unityLogger.logHandler;
            internal readonly List<string> Warnings = new List<string>();
            internal WarningCapture() => Debug.unityLogger.logHandler = this;
            public void LogFormat(LogType type, Object context, string format, params object[] args)
            {
                if (type == LogType.Warning)
                    Warnings.Add(args == null || args.Length == 0 ? format : string.Format(System.Globalization.CultureInfo.InvariantCulture, format, args));
                m_Inner.LogFormat(type, context, format, args);
            }
            public void LogException(Exception exception, Object context) => m_Inner.LogException(exception, context);
            public void Dispose() => Debug.unityLogger.logHandler = m_Inner;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SaveSceneKeepsEditsOfComponentsItKeepsAsReadOutOfTheCleanReload(bool edit)
        {
            const string Relative = "Assets/Scenes/KeptAsRead.unity";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            File.WriteAllText(play.File(Relative), UnwrittenComponentsYaml);
            var scene = scenes.Loaded("KeptAsRead", Relative);
            SceneLoader.LoadPrepared(scene, UnityYaml.Parse(UnwrittenComponentsYaml));
            var go = scene.Roots[0];
            if (edit) go.GetComponent<TextMesh>().text = "Edited";
            using (var log = new WarningCapture())
            {
                Assert.True(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(new Scene(scene.Handle)));
                // The save keeps the file's TextMesh (edit or not): Unbound does not write its fields.
                Assert.Contains(log.Warnings, w => w.Contains("TextMesh") && w.Contains("as they were read"));
            }
            Assert.Contains("m_Text: Hello", File.ReadAllText(play.File(Relative)));
            play.Enter(() => File.ReadAllText(play.File(Relative)));
            // Unedited, the save leaves memory as the file has it: a clean reload. Edited, the file
            // misses the edit a reload would lose: the scene is kept.
            Assert.Equal(!edit, play.Reloaded);
            if (edit)
            {
                Assert.Same(go, scene.Roots[0]);
                Assert.Equal("Edited", go.GetComponent<TextMesh>().text);
            }
        }

        [Fact]
        public void SaveSceneAfterDeletingUnwrittenComponentsReloadsCleanly()
        {
            const string Relative = "Assets/Scenes/DeletedUnwritten.unity";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            File.WriteAllText(play.File(Relative), UnwrittenComponentsYaml);
            var scene = scenes.Loaded("DeletedUnwritten", Relative);
            SceneLoader.LoadPrepared(scene, UnityYaml.Parse(UnwrittenComponentsYaml));
            var go = scene.Roots[0];
            Object.DestroyImmediate(go.GetComponent<CanvasRenderer>());
            Object.DestroyImmediate(go.GetComponent<TextMesh>());
            Object.DestroyImmediate(go.GetComponent<CharacterController>());
            Assert.True(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(new Scene(scene.Handle)));
            play.Enter(() => File.ReadAllText(play.File(Relative)));
            Assert.True(play.Reloaded);
            Assert.True(go == null);
        }

        // ---- RenderSettings a clean reload would put in effect ----

        const string NoRenderSettingsYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  m_Name: Plain
  m_IsActive: 1
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
";

        [Theory]
        [InlineData("loaded", "none")]
        [InlineData("loaded", "before-save")]
        [InlineData("loaded", "after-save")]
        [InlineData("untitled", "none")]
        [InlineData("untitled", "before-save")]
        [InlineData("untitled", "after-save")]
        public void SceneSavedWithoutItsOwnRenderSettingsKeepsRenderSettingsEditsInPlayMode(string origin, string edit)
        {
            const string Relative = "Assets/Scenes/NoSettings.unity";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            RenderSettings.fog = false;
            SceneData scene = null;
            bool madeByNewScene = false;
            try
            {
                if (origin == "loaded")
                {
                    File.WriteAllText(play.File(Relative), NoRenderSettingsYaml);
                    scene = scenes.Loaded("NoSettings", Relative);
                    SceneRegistry.Active = scene;
                    SceneLoader.LoadPrepared(scene, UnityYaml.Parse(NoRenderSettingsYaml));
                    if (edit == "before-save") RenderSettings.fog = true;
                    Assert.True(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(new Scene(scene.Handle)));
                }
                else
                {
                    var created = UnityEditor.SceneManagement.EditorSceneManager.NewScene(
                        UnityEditor.SceneManagement.NewSceneSetup.EmptyScene,
                        UnityEditor.SceneManagement.NewSceneMode.Single);
                    scene = created.Data;
                    madeByNewScene = true;
                    new GameObject("Plain");
                    if (edit == "before-save") RenderSettings.fog = true;
                    Assert.True(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(created, Relative));
                }
                // The save wrote the release's default RenderSettings document (fog off).
                var saved = File.ReadAllText(play.File(Relative));
                Assert.Contains("RenderSettings:", saved);
                Assert.Contains("m_Fog: 0", saved);
                Assert.NotNull(scene.EditModeSnapshot);
                var oldGo = scene.Roots[0];
                if (edit == "after-save") RenderSettings.fog = true;
                play.Enter(() => File.ReadAllText(play.File(Relative)));
                // Unedited since the scene was opened/created, the settings in effect match the
                // default document: a clean reload. Edited before or after the save, the file's
                // default RenderSettings (fog off) would replace the edit: the scene is kept.
                bool edited = edit != "none";
                Assert.True(play.Reloaded);
                Assert.Equal(!edited, oldGo == null);
                if (edited) Assert.True(RenderSettings.fog);
            }
            finally
            {
                if (madeByNewScene && scene != null)
                {
                    foreach (var root in scene.Roots.ToArray())
                        if (root != null) Object.DestroyImmediate(root);
                    SceneRegistry.Forget(scene);
                }
            }
        }

        [Fact]
        public void SceneWithoutRenderSettingsReloadsCleanlyAndLeavesThoseInEffect()
        {
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            var scene = scenes.Loaded("NoSettingsKept", "Assets/Scenes/NoSettingsKept.unity");
            SceneRegistry.Active = scene;
            SceneLoader.LoadPrepared(scene, UnityYaml.Parse(NoRenderSettingsYaml));
            var oldGo = scene.Roots[0];
            RenderSettings.fog = true;
            play.Enter(() => NoRenderSettingsYaml);
            // The reload reads no RenderSettings: those in effect stay.
            Assert.True(play.Reloaded);
            Assert.True(oldGo == null);
            Assert.True(RenderSettings.fog);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SavedRenderSettingsEditReloadsCleanlyUnlessUnwrittenProbeChanged(bool editProbe)
        {
            const string Relative = "Assets/Scenes/FogSaved.unity";
            const string SceneYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!104 &2
RenderSettings:
  m_Fog: 0
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  m_Name: SunObj
  m_IsActive: 1
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!108 &102
Light:
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_Type: 1
";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            File.WriteAllText(play.File(Relative), SceneYaml);
            var scene = scenes.Loaded("FogSaved", Relative);
            SceneRegistry.Active = scene;
            SceneLoader.LoadPrepared(scene, UnityYaml.Parse(SceneYaml));
            var oldGo = scene.Roots[0];
            var light = oldGo.GetComponent<Light>();
            Assert.False(RenderSettings.fog);
            RenderSettings.fog = true;
            RenderSettings.sun = light;
            if (editProbe)
            {
                var customProbe = new UnityEngine.Rendering.SphericalHarmonicsL2();
                customProbe.AddAmbientLight(Color.red);
                RenderSettings.ambientProbe = customProbe;
            }
            Assert.True(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(new Scene(scene.Handle)));
            var savedText = File.ReadAllText(play.File(Relative));
            Assert.Contains("m_Fog: 1", savedText);
            Assert.Contains("m_Sun: {fileID: 102}", savedText);
            play.Enter(() => File.ReadAllText(play.File(Relative)));
            // SaveScene writes m_Fog and m_Sun (so fog+sun edits reload cleanly), not custom
            // ambientProbe overrides (so an ambientProbe edit still skips reload to preserve it).
            Assert.Equal(!editProbe, play.Reloaded);
            Assert.Equal(!editProbe, oldGo == null);
            Assert.True(RenderSettings.fog);
            Assert.NotNull(RenderSettings.sun);
            Assert.Equal("SunObj", RenderSettings.sun.gameObject.name);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void VisualEffectExposedOverrideEditSkipsCleanReload(bool editRate)
        {
            const string Relative = "Assets/Scenes/VfxEdit.unity";
            const string SceneYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  m_Name: VfxObj
  m_IsActive: 1
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!2083052967 &102
VisualEffect:
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_PropertySheet:
    m_Float:
      m_Array:
      - m_Value: 1
        m_Name: Rate
        m_Overridden: 1
";
            var resource = new UnityEditor.VFX.VisualEffectResource();
            resource.SetRuntimeData(
                new UnityEditor.VFX.VFXExpressionSheet
                {
                    expressions = new[] { new UnityEditor.VFX.VFXExpressionDesc { op = UnityEngine.VFX.VFXExpressionOperation.Value, data = new[] { -1, -1, -1, (int)UnityEngine.VFX.VFXValueType.Float } } },
                    values = new UnityEditor.VFX.VFXExpressionValueContainerDesc[] { new UnityEditor.VFX.VFXExpressionValueContainerDesc<float> { expressionIndex = 0, value = 1f } },
                    exposed = new[] { new UnityEditor.VFX.VFXExposedMapping { mapping = new UnityEditor.VFX.VFXMapping("Rate", 0), space = UnityEngine.VFX.VFXSpace.None } },
                },
                Array.Empty<UnityEditor.VFX.VFXEditorSystemDesc>(),
                Array.Empty<UnityEditor.VFX.VFXEventDesc>(),
                null, null, null, null,
                UnityEngine.Rendering.ShadowCastingMode.Off, MotionVectorGenerationMode.Camera,
                UnityEngine.VFX.VFXInstancingDisabledReason.None);
            var data = resource.m_Data;
            data.Seal();
            var vfxAsset = UnityEngine.VFX.VisualEffectAsset.Create();
            vfxAsset.m_Data = data;
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            File.WriteAllText(play.File(Relative), SceneYaml);
            var scene = scenes.Loaded("VfxEdit", Relative);
            SceneRegistry.Active = scene;
            SceneLoader.LoadPrepared(scene, UnityYaml.Parse(SceneYaml));
            var oldGo = scene.Roots[0];
            var vfx = oldGo.GetComponent<UnityEngine.VFX.VisualEffect>();
            vfx.visualEffectAsset = vfxAsset;
            Assert.True(vfx.HasFloat("Rate"));
            Assert.Equal(1f, vfx.GetFloat("Rate"));
            // Re-capture snapshot once the asset is attached so the edit below is the sole delta.
            scene.EditModeSnapshot = EditorSession.CaptureEditModeSnapshot(scene);
            if (editRate) vfx.SetFloat("Rate", 42f);
            play.Enter(() => SceneYaml);
            Assert.Equal(!editRate, play.Reloaded);
            Assert.Equal(!editRate, oldGo == null);
            if (editRate) Assert.Equal(42f, vfx.GetFloat("Rate"));
            Object.DestroyImmediate(vfxAsset);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AnimationConstraintEditSkipsCleanReload(bool editWeight)
        {
            const string Relative = "Assets/Scenes/ConstraintEdit.unity";
            const string SceneYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  m_Name: AimObj
  m_IsActive: 1
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!895512359 &102
AimConstraint:
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_Weight: 1
  m_Active: 1
  m_IsLocked: 1
";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            File.WriteAllText(play.File(Relative), SceneYaml);
            var scene = scenes.Loaded("ConstraintEdit", Relative);
            SceneRegistry.Active = scene;
            SceneLoader.LoadPrepared(scene, UnityYaml.Parse(SceneYaml));
            var oldGo = scene.Roots[0];
            var aim = oldGo.GetComponent<UnityEngine.Animations.AimConstraint>();
            if (editWeight) aim.weight = 0.25f;
            play.Enter(() => SceneYaml);
            Assert.Equal(!editWeight, play.Reloaded);
            Assert.Equal(!editWeight, oldGo == null);
            if (editWeight) Assert.Equal(0.25f, aim.weight);
        }

        [Theory]
        [InlineData("delete-one-clean")]
        [InlineData("delete-one-edit-survivor")]
        [InlineData("reorder")]
        [InlineData("toggle-collider-enabled")]
        public void SaveSceneWithUnwrittenComponentMutationsHandlesPerFileIdKeptDigests(string mode)
        {
            const string Relative = "Assets/Scenes/UnwrittenOps.unity";
            const string SceneYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  m_Name: First
  m_IsActive: 1
--- !u!224 &101
RectTransform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!167 &102
AudioReverbZone:
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_MinDistance: 10
--- !u!1 &200
GameObject:
  m_Component:
  - component: {fileID: 201}
  - component: {fileID: 202}
  - component: {fileID: 203}
  m_Name: Second
  m_IsActive: 1
--- !u!224 &201
RectTransform:
  m_GameObject: {fileID: 200}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!167 &202
AudioReverbZone:
  m_GameObject: {fileID: 200}
  m_Enabled: 1
  m_MinDistance: 10
--- !u!143 &203
CharacterController:
  m_GameObject: {fileID: 200}
  m_Enabled: 1
  m_Height: 2
  m_Radius: 0.5
";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            RenderSettings.fog = false;
            File.WriteAllText(play.File(Relative), SceneYaml);
            var scene = scenes.Loaded("UnwrittenOps", Relative);
            SceneRegistry.Active = scene;
            SceneLoader.LoadPrepared(scene, UnityYaml.Parse(SceneYaml));
            var first = scene.Roots[0];
            var second = scene.Roots[1];
            var survivingZone = second.GetComponent<AudioReverbZone>();
            var cc = second.GetComponent<CharacterController>();
            switch (mode)
            {
                case "delete-one-clean":
                    Object.DestroyImmediate(first.GetComponent<AudioReverbZone>());
                    break;
                case "delete-one-edit-survivor":
                    Object.DestroyImmediate(first.GetComponent<AudioReverbZone>());
                    survivingZone.minDistance = 25f;
                    break;
                case "reorder":
                    second.transform.SetAsFirstSibling();
                    break;
                case "toggle-collider-enabled":
                    cc.enabled = false;
                    break;
            }
            Assert.True(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(new Scene(scene.Handle)));
            Assert.NotNull(scene.EditModeSnapshot);
            play.Enter(() => File.ReadAllText(play.File(Relative)));
            bool shouldReload = mode != "delete-one-edit-survivor";
            Assert.Equal(shouldReload, second == null);
            if (mode == "delete-one-edit-survivor")
                Assert.Equal(25f, survivingZone.minDistance, 3);
            else if (mode == "toggle-collider-enabled")
            {
                var reloadedSecond = GameObject.Find("Second");
                Assert.NotNull(reloadedSecond);
                Assert.False(reloadedSecond.GetComponent<CharacterController>().enabled);
            }
        }

        [Fact]
        public void RenderSettingsUnownedInheritedAdditiveAndResetToUntitled()
        {
            const string PathA = "Assets/Scenes/OwnedA.unity";
            const string PathB = "Assets/Scenes/UnownedB.unity";
            const string PathC = "Assets/Scenes/ResetUntitled.unity";
            const string OwnedAYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!104 &2
RenderSettings:
  m_Fog: 0
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  m_Name: OwnedRoot
  m_IsActive: 1
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
";
            // 1. Inherited non-default fog=true before NewScene(Single) + SaveScene (writes m_Fog: 0)
            //    must NOT be silently overwritten by reload.
            using (var assets = AssetDatabase.ListForTests("[]"))
            using (var scenes = new Unbound.Tests.LightProbesTests.Scenes())
            using (var play = new PlayEntry())
            {
                RenderSettings.fog = true;
                var created = UnityEditor.SceneManagement.EditorSceneManager.NewScene(
                    UnityEditor.SceneManagement.NewSceneSetup.EmptyScene,
                    UnityEditor.SceneManagement.NewSceneMode.Single);
                try
                {
                    new GameObject("InheritedFogRoot");
                    Assert.True(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(created, PathB));
                    Assert.Contains("m_Fog: 0", File.ReadAllText(play.File(PathB)));
                    var oldGo = created.Data.Roots[0];
                    play.Enter(() => File.ReadAllText(play.File(PathB)));
                    Assert.False(oldGo == null);
                    Assert.True(RenderSettings.fog);
                }
                finally
                {
                    RenderSettings.fog = false;
                    foreach (var root in created.Data.Roots.ToArray())
                        if (root != null) Object.DestroyImmediate(root);
                    SceneRegistry.Forget(created.Data);
                }
            }

            // 2. Active owned Scene A + additive unowned Scene B saved: editing fog and saving A
            //    must still cleanly reload both A and B (non-active B's RenderSettings do not take effect).
            using (var assets = AssetDatabase.ListForTests("[]"))
            using (var scenes = new Unbound.Tests.LightProbesTests.Scenes())
            using (var play = new PlayEntry())
            {
                RenderSettings.fog = false;
                File.WriteAllText(play.File(PathA), OwnedAYaml);
                File.WriteAllText(play.File(PathB), NoRenderSettingsYaml);
                var sceneA = scenes.Loaded("OwnedA", PathA);
                SceneRegistry.Active = sceneA;
                SceneLoader.LoadPrepared(sceneA, UnityYaml.Parse(OwnedAYaml));
                var sceneB = scenes.Loaded("UnownedB", PathB);
                SceneLoader.LoadPrepared(sceneB, UnityYaml.Parse(NoRenderSettingsYaml));
                Assert.True(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(new Scene(sceneB.Handle)));
                RenderSettings.fog = true;
                Assert.True(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(new Scene(sceneA.Handle)));
                var oldA = sceneA.Roots[0];
                var oldB = sceneB.Roots[0];
                play.Enter(path => File.ReadAllText(play.File(path)));
                Assert.True(oldA == null);
                Assert.True(oldB == null);
                Assert.True(RenderSettings.fog);
                RenderSettings.fog = false;
            }

            // 3. ResetToUntitled() records the unowned baseline so saving the new untitled scene
            //    with default RenderSettings reloads cleanly.
            using (var assets = AssetDatabase.ListForTests("[]"))
            using (var scenes = new Unbound.Tests.LightProbesTests.Scenes())
            using (var play = new PlayEntry())
            {
                RenderSettings.fog = false;
                SceneRegistry.ResetToUntitled();
                var untitled = SceneRegistry.Active;
                try
                {
                    new GameObject("AfterResetRoot");
                    Assert.True(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(new Scene(untitled.Handle), PathC));
                    var oldGo = untitled.Roots[0];
                    play.Enter(() => File.ReadAllText(play.File(PathC)));
                    Assert.True(oldGo == null);
                }
                finally
                {
                    foreach (var root in untitled.Roots.ToArray())
                        if (root != null) Object.DestroyImmediate(root);
                    SceneRegistry.Forget(untitled);
                }
            }
        }

        [Fact]
        public void CompositeCollider2DSynchronousPathCountAndTilemapPreviewDoNotBlockCleanReload()
        {
            const string Relative = "Assets/Scenes/SyncCompositeTilemap.unity";
            const string SceneYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  - component: {fileID: 102}
  - component: {fileID: 103}
  - component: {fileID: 104}
  m_Name: CompObj
  m_IsActive: 1
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!50 &102
Rigidbody2D:
  m_GameObject: {fileID: 100}
  m_BodyType: 2
--- !u!66 &103
CompositeCollider2D:
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_GenerationType: 0
--- !u!61 &104
BoxCollider2D:
  m_GameObject: {fileID: 100}
  m_Enabled: 1
  m_CompositeOperation: 1
--- !u!1 &200
GameObject:
  m_Component:
  - component: {fileID: 201}
  - component: {fileID: 202}
  - component: {fileID: 203}
  m_Name: MapObj
  m_IsActive: 1
--- !u!4 &201
Transform:
  m_GameObject: {fileID: 200}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!156049354 &202
Grid:
  m_GameObject: {fileID: 200}
  m_Enabled: 1
--- !u!1839735485 &203
Tilemap:
  m_GameObject: {fileID: 200}
  m_Enabled: 1
  m_Tiles: []
";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            File.WriteAllText(play.File(Relative), SceneYaml);
            var scene = scenes.Loaded("SyncCompositeTilemap", Relative);
            SceneRegistry.Active = scene;
            SceneLoader.LoadPrepared(scene, UnityYaml.Parse(SceneYaml));
            var compGo = scene.Roots[0];
            var mapGo = scene.Roots[1];
            var comp = compGo.GetComponent<CompositeCollider2D>();
            var map = mapGo.GetComponent<UnityEngine.Tilemaps.Tilemap>();
            // Reading pathCount in Synchronous mode generates cached paths without authoring a scene edit.
            Assert.True(comp.pathCount >= 0);
            // Setting an Editor preview tile mutates m_PreviewCells only (transient Editor brush preview).
            var tile = ScriptableObject.CreateInstance<UnityEngine.Tilemaps.Tile>();
            try
            {
                map.SetEditorPreviewTile(Vector3Int.zero, tile);
                play.Enter(() => SceneYaml);
                Assert.True(play.Reloaded);
                Assert.True(compGo == null);
                Assert.True(mapGo == null);
            }
            finally
            {
                Object.DestroyImmediate(tile);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void NegativeFileIdKeptComponentDetectsEditsAndSavesCleanly(bool editCull)
        {
            const string Relative = "Assets/Scenes/NegIdKept.unity";
            const string SceneYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!1 &-100
GameObject:
  m_Component:
  - component: {fileID: -101}
  - component: {fileID: -102}
  m_Name: NegRoot
  m_IsActive: 1
--- !u!224 &-101
RectTransform:
  m_GameObject: {fileID: -100}
  m_Children: []
  m_Father: {fileID: 0}
--- !u!222 &-102
CanvasRenderer:
  m_GameObject: {fileID: -100}
  m_CullTransparentMesh: 0
";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            RenderSettings.fog = false;
            File.WriteAllText(play.File(Relative), SceneYaml);
            var scene = scenes.Loaded("NegIdKept", Relative);
            SceneRegistry.Active = scene;
            SceneLoader.LoadPrepared(scene, UnityYaml.Parse(SceneYaml));
            Assert.NotNull(scene.EditModeSnapshot);
            Assert.False(((Unbound.Editor.EditorSession.EditModeSnapshot)scene.EditModeSnapshot).HasUnfiledKept);
            var oldGo = scene.Roots[0];
            var cr = oldGo.GetComponent<CanvasRenderer>();
            if (editCull) cr.cullTransparentMesh = true;
            else
            {
                // Saving an unedited scene with a negative-fileID kept component keeps its snapshot valid.
                Assert.True(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(new Scene(scene.Handle)));
                Assert.NotNull(scene.EditModeSnapshot);
            }
            play.Enter(() => File.ReadAllText(play.File(Relative)));
            Assert.Equal(!editCull, oldGo == null);
            if (editCull) Assert.True(cr.cullTransparentMesh);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void DefaultGameObjectsNewSceneWithAudioListenerSavesAndReloadsCleanly(bool disableListener)
        {
            const string Relative = "Assets/Scenes/FreshDefault.unity";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            RenderSettings.fog = false;
            var created = UnityEditor.SceneManagement.EditorSceneManager.NewScene(
                UnityEditor.SceneManagement.NewSceneSetup.DefaultGameObjects,
                UnityEditor.SceneManagement.NewSceneMode.Single);
            try
            {
                Assert.True(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(created, Relative));
                Assert.NotNull(created.Data.EditModeSnapshot);
                var camGo = GameObject.Find("Main Camera");
                Assert.NotNull(camGo);
                var listener = camGo.GetComponent<AudioListener>();
                Assert.NotNull(listener);
                if (disableListener) listener.enabled = false;
                play.Enter(() => File.ReadAllText(play.File(Relative)));
                Assert.Equal(!disableListener, camGo == null);
                if (disableListener) Assert.False(listener.enabled);
            }
            finally
            {
                foreach (var root in created.Data.Roots.ToArray())
                    if (root != null) Object.DestroyImmediate(root);
                SceneRegistry.Forget(created.Data);
            }
        }

        [Fact]
        public void EditModeSnapshotMatchesFailsClosedWhenUnfiledKeptPresent()
        {
            const string Relative = "Assets/Scenes/UnfiledKept.unity";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            var scene = scenes.Loaded("UnfiledKept", Relative);
            SceneRegistry.Active = scene;
            var go = new GameObject("UnfiledRoot");
            try
            {
                go.AddComponent<AudioReverbZone>();
                var snapA = EditorSession.CaptureEditModeSnapshot(scene);
                var snapB = EditorSession.CaptureEditModeSnapshot(scene);
                Assert.True(snapA.HasUnfiledKept);
                Assert.True(snapB.HasUnfiledKept);
                Assert.False(snapA.Matches(snapB));
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Theory]
        [InlineData("none")]
        [InlineData("environmentProbe")]
        [InlineData("ambientSkybox")]
        public void OwnedSceneRenderSettingsIsModifiedTracksEnvironmentProbeAndAmbientSkybox(string kind)
        {
            const string Relative = "Assets/Scenes/OwnedExtra.unity";
            const string SceneYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!104 &2
RenderSettings:
  m_Fog: 0
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  m_Name: OwnedExtraRoot
  m_IsActive: 1
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            Material tempMat = null;
            try
            {
                File.WriteAllText(play.File(Relative), SceneYaml);
                var scene = scenes.Loaded("OwnedExtra", Relative);
                SceneRegistry.Active = scene;
                SceneLoader.LoadPrepared(scene, UnityYaml.Parse(SceneYaml));
                Assert.False(RenderSettings.IsModified(scene));
                var oldGo = scene.Roots[0];
                if (kind == "environmentProbe")
                {
                    var sh = new UnityEngine.Rendering.SphericalHarmonicsL2();
                    sh[0, 0] = 0.75f;
                    RenderSettings.SetEnvironmentProbe(sh);
                }
                else if (kind == "ambientSkybox")
                {
                    tempMat = new Material();
                    RenderSettings.skybox = tempMat;
                    RenderSettings.ambientIntensity = 1f;
                    RenderSettings.skybox = null;
                }
                Assert.Equal(kind != "none", RenderSettings.IsModified(scene));
                play.Enter(() => SceneYaml);
                Assert.Equal(kind == "none", oldGo == null);
            }
            finally
            {
                if (tempMat != null) Object.DestroyImmediate(tempMat);
            }
        }

        [Theory]
        [InlineData("none")]
        [InlineData("indirectSpecular")]
        [InlineData("environmentProbe")]
        [InlineData("bakedProbe")]
        [InlineData("serializedProbe")]
        [InlineData("bakedReflection")]
        [InlineData("serializedReflection")]
        [InlineData("ambientSkybox")]
        public void UnownedNewScenePreservesInheritedRenderSettingsState(string kind)
        {
            const string PathPreV10 = "Assets/Scenes/PreV10.unity";
            const string PathNew = "Assets/Scenes/NewAfterPreV10.unity";
            const string PreV10Yaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!104 &2
RenderSettings:
  m_Fog: 0
  m_IndirectSpecularColor: {r: 0.5, g: 0.4, b: 0.3, a: 1}
--- !u!1 &100
GameObject:
  m_Component:
  - component: {fileID: 101}
  m_Name: PreV10Root
  m_IsActive: 1
--- !u!4 &101
Transform:
  m_GameObject: {fileID: 100}
  m_Children: []
  m_Father: {fileID: 0}
";
            using var assets = AssetDatabase.ListForTests("[]");
            using var scenes = new Unbound.Tests.LightProbesTests.Scenes();
            using var play = new PlayEntry();
            Material tempMat = null;
            Cubemap tempCube = null;
            Scene created = default;
            try
            {
                if (kind == "indirectSpecular")
                {
                    File.WriteAllText(play.File(PathPreV10), PreV10Yaml);
                    var preV10 = scenes.Loaded("PreV10", PathPreV10);
                    SceneRegistry.Active = preV10;
                    SceneLoader.LoadPrepared(preV10, UnityYaml.Parse(PreV10Yaml));
                }
                else if (kind != "none")
                {
                    var sh = new UnityEngine.Rendering.SphericalHarmonicsL2();
                    sh[0, 0] = 0.5f;
                    switch (kind)
                    {
                        case "environmentProbe":
                            RenderSettings.SetEnvironmentProbe(sh);
                            break;
                        case "bakedProbe":
                            RenderSettings.s_BakedProbe = sh;
                            break;
                        case "serializedProbe":
                            RenderSettings.s_SerializedProbe = sh;
                            break;
                        case "bakedReflection":
                            tempCube = new Cubemap(4, TextureFormat.RGBA32, false);
                            RenderSettings.s_BakedReflection = tempCube;
                            break;
                        case "serializedReflection":
                            tempCube = new Cubemap(4, TextureFormat.RGBA32, false);
                            RenderSettings.s_SerializedReflection = tempCube;
                            break;
                        case "ambientSkybox":
                            tempMat = new Material();
                            RenderSettings.skybox = tempMat;
                            RenderSettings.ambientIntensity = 1f;
                            RenderSettings.skybox = null;
                            break;
                    }
                }
                created = UnityEditor.SceneManagement.EditorSceneManager.NewScene(
                    UnityEditor.SceneManagement.NewSceneSetup.EmptyScene,
                    UnityEditor.SceneManagement.NewSceneMode.Single);
                new GameObject("AfterInherited");
                Assert.True(UnityEditor.SceneManagement.EditorSceneManager.SaveScene(created, PathNew));
                var oldGo = created.Data.Roots[0];
                play.Enter(() => File.ReadAllText(play.File(PathNew)));
                // Clean default RenderSettings reloads; inherited non-default state keeps the scene.
                Assert.Equal(kind == "none", oldGo == null);
            }
            finally
            {
                if (created.Data != null)
                {
                    foreach (var root in created.Data.Roots.ToArray())
                        if (root != null) Object.DestroyImmediate(root);
                    SceneRegistry.Forget(created.Data);
                }
                if (tempMat != null) Object.DestroyImmediate(tempMat);
                if (tempCube != null) Object.DestroyImmediate(tempCube);
            }
        }
    }
}
