using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Unity.Collections;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.Networking.PlayerConnection;
using UnityEditor.VersionControl;
using UnityEngine.Networking.PlayerConnection;
using UnityEngine.SceneManagement;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("EditorState")]
    public sealed class EditorMenusEventsTests : IDisposable
    {
        readonly string m_Root = Path.Combine(Path.GetTempPath(), "unbound-eme-" + Guid.NewGuid().ToString("N"));
        readonly string m_ProjectPath = ProjectInfo.ProjectPath;
        readonly bool m_Playing = EditorSession.IsPlaying;
        readonly bool m_Paused = EditorApplication.isPaused;
        readonly ILogHandler m_LogHandler = Debug.unityLogger.logHandler;

        public EditorMenusEventsTests()
        {
            Directory.CreateDirectory(Path.Combine(m_Root, "Assets", "Data"));
            File.WriteAllText(Path.Combine(m_Root, "Assets", "Data", "Sample.txt"), "hello\n");
            File.WriteAllText(Path.Combine(m_Root, "Assets", "Data", "Sample.txt.meta"), "fileFormatVersion: 2\nguid: 1234567890abcdef1234567890abcdef\n");
            ProjectInfo.ProjectPath = m_Root;
            SettingsAssets.Reset();
            EditorSession.IsPlaying = true;
            EditorApplication.isPaused = false;
            Undo.ClearAll();
            Selection.objects = Array.Empty<Object>();
        }

        public void Dispose()
        {
            Debug.unityLogger.logHandler = m_LogHandler;
            Provider.preSubmitCallback = null;
            PlayerConnection.connectionNative = null;
            EditorConnection.connectionNative = null;
            EditorApplication.isPaused = m_Paused;
            EditorSession.IsPlaying = m_Playing;
            Undo.ClearAll();
            Selection.objects = Array.Empty<Object>();
            ProjectInfo.ProjectPath = m_ProjectPath;
            SettingsAssets.Reset();
            try { Directory.Delete(m_Root, true); } catch (IOException) { }
        }

        sealed class LogCapture : ILogHandler
        {
            public readonly List<string> Lines = new List<string>();
            public void LogException(Exception exception, Object context) => Lines.Add("Exception:" + exception.Message);
            public void LogFormat(LogType type, Object context, string format, params object[] args) =>
                Lines.Add(type + ":" + string.Format(System.Globalization.CultureInfo.InvariantCulture, format, args));
        }

        sealed class MockNativeConnection : IPlayerEditorConnectionNative
        {
            public bool Connected;
            public int InitCalls;
            public int DisconnectCalls;
            public int PollCalls;
            public readonly List<Guid> Registered = new List<Guid>();
            public readonly List<Guid> Unregistered = new List<Guid>();
            public readonly List<(Guid id, int playerId, int len, bool isTry)> Sends = new List<(Guid, int, int, bool)>();
            public Action OnPoll;

            public void Initialize() => InitCalls++;
            public void DisconnectAll() { DisconnectCalls++; Connected = false; }
            public void SendMessage(Guid messageId, byte[] data, int playerId) => Sends.Add((messageId, playerId, data?.Length ?? 0, false));
            public bool TrySendMessage(Guid messageId, byte[] data, int playerId) { Sends.Add((messageId, playerId, data?.Length ?? 0, true)); return Connected; }
            public void Poll() { PollCalls++; OnPoll?.Invoke(); }
            public void RegisterInternal(Guid messageId) => Registered.Add(messageId);
            public void UnregisterInternal(Guid messageId) => Unregistered.Add(messageId);
            public bool IsConnected() => Connected;
        }

        [Fact]
        public void BuiltinGameObjectMenusCreateConfiguredObjectsAndRespectSelection()
        {
            using var engine = MainThreadCheck.Engine();
            using var _ = TestRelease.Pin("6000.0.71f1");

            var created = new List<GameObject>();
            try
            {
                Assert.True(Menu.MenuItemExists("GameObject/Create Empty"));
                Assert.True(Menu.GetEnabled("GameObject/Create Empty"));
                Assert.True(EditorApplication.ExecuteMenuItem("GameObject/Create Empty"));
                var empty1 = Selection.activeGameObject;
                Assert.NotNull(empty1);
                created.Add(empty1);
                Assert.Equal("GameObject", empty1.name);
                Assert.Equal("Create GameObject", Undo.GetCurrentGroupName());

                // Sibling uniqueness.
                Assert.True(EditorApplication.ExecuteMenuItem("GameObject/Create Empty"));
                var empty2 = Selection.activeGameObject;
                Assert.NotNull(empty2);
                created.Add(empty2);
                Assert.Equal("GameObject (1)", empty2.name);

                // Create Empty Child inherits parent and layer.
                empty1.layer = 5;
                Selection.activeGameObject = empty1;
                Assert.True(EditorApplication.ExecuteMenuItem("GameObject/Create Empty Child"));
                var child = Selection.activeGameObject;
                Assert.NotNull(child);
                Assert.Same(empty1.transform, child.transform.parent);
                Assert.Equal(5, child.layer);

                // Create Empty Parent: empty selection & mismatched parents refused; matching siblings reparented.
                Selection.objects = Array.Empty<Object>();
                Assert.False(Menu.GetEnabled("GameObject/Create Empty Parent"));
                Assert.False(EditorApplication.ExecuteMenuItem("GameObject/Create Empty Parent"));

                Selection.objects = new Object[] { empty1, child };
                Assert.False(Menu.GetEnabled("GameObject/Create Empty Parent"));

                Selection.objects = new Object[] { empty1, empty2 };
                Assert.True(Menu.GetEnabled("GameObject/Create Empty Parent"));
                Assert.True(EditorApplication.ExecuteMenuItem("GameObject/Create Empty Parent"));
                var newParent = Selection.activeGameObject;
                Assert.NotNull(newParent);
                created.Add(newParent);
                Assert.Same(newParent.transform, empty1.transform.parent);
                Assert.Same(newParent.transform, empty2.transform.parent);

                // Primitives, Camera, Lights.
                Assert.True(EditorApplication.ExecuteMenuItem("GameObject/3D Object/Cube"));
                var cube = Selection.activeGameObject;
                Assert.NotNull(cube);
                created.Add(cube);
                Assert.NotNull(cube.GetComponent<MeshFilter>());
                Assert.NotNull(cube.GetComponent<MeshRenderer>());
                Assert.NotNull(cube.GetComponent<BoxCollider>());

                Assert.True(EditorApplication.ExecuteMenuItem("GameObject/Camera"));
                var cam = Selection.activeGameObject;
                Assert.NotNull(cam);
                created.Add(cam);
                Assert.NotNull(cam.GetComponent<Camera>());
                Assert.NotNull(cam.GetComponent<AudioListener>());

                Assert.True(EditorApplication.ExecuteMenuItem("GameObject/Light/Directional Light"));
                var dlight = Selection.activeGameObject;
                Assert.NotNull(dlight);
                created.Add(dlight);
                Assert.Equal(LightType.Directional, dlight.GetComponent<Light>().type);

                Assert.True(EditorApplication.ExecuteMenuItem("GameObject/Light/Area Light"));
                var alight = Selection.activeGameObject;
                Assert.NotNull(alight);
                created.Add(alight);
                Assert.Equal(LightType.Rectangle, alight.GetComponent<Light>().type);
            }
            finally
            {
                foreach (var go in created)
                    if (go != null) Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void BuiltinEditFileAndOverridePrecedenceWorkAndFallbackUnmeasured()
        {
            using var engine = MainThreadCheck.Engine();
            using var _ = TestRelease.Pin("6000.0.71f1");

            Assert.Throws<NullReferenceException>(() => EditorApplication.ExecuteMenuItem(null));
            Assert.False(EditorApplication.ExecuteMenuItem(""));
            Assert.False(EditorApplication.ExecuteMenuItem("Unknown/Menu/Path"));

            // Edit/Undo & Edit/Redo follow stack state.
            Undo.ClearAll();
            Assert.False(Menu.GetEnabled("Edit/Undo"));
            Assert.False(Menu.GetEnabled("Edit/Redo"));
            var go = new GameObject("UndoTarget");
            try
            {
                Undo.IncrementCurrentGroup();
                Undo.RecordObject(go, "Rename");
                go.name = "Renamed";
                Undo.FlushUndoRecordObjects();
                Assert.True(Menu.GetEnabled("Edit/Undo"));
                Assert.True(EditorApplication.ExecuteMenuItem("Edit/Undo"));
                Assert.Equal("UndoTarget", go.name);
                Assert.True(Menu.GetEnabled("Edit/Redo"));
                Assert.True(EditorApplication.ExecuteMenuItem("Edit/Redo"));
                Assert.Equal("Renamed", go.name);

                // Edit/Pause & Edit/Step toggle pauseState and fire pauseStateChanged.
                var pauseEvents = new List<PauseState>();
                void OnPause(PauseState s) => pauseEvents.Add(s);
                EditorApplication.pauseStateChanged += OnPause;
                try
                {
                    Assert.True(EditorApplication.ExecuteMenuItem("Edit/Pause"));
                    Assert.True(EditorApplication.isPaused);
                    Assert.True(EditorApplication.ExecuteMenuItem("Edit/Step"));
                    Assert.True(EditorApplication.ExecuteMenuItem("Edit/Pause"));
                    Assert.False(EditorApplication.isPaused);
                    Assert.Equal(new[] { PauseState.Paused, PauseState.Unpaused }, pauseEvents);
                }
                finally
                {
                    EditorApplication.TakeStep();
                    EditorApplication.pauseStateChanged -= OnPause;
                }

                // File/Save invokes fileMenuSaved.
                int saved = 0;
                void OnSaved() => saved++;
                EditorApplication.fileMenuSaved += OnSaved;
                try
                {
                    Assert.True(EditorApplication.ExecuteMenuItem("File/Save"));
                    Assert.Equal(1, saved);
                    Assert.True(EditorApplication.ExecuteMenuItem("File/Save Project"));
                }
                finally { EditorApplication.fileMenuSaved -= OnSaved; }

                // Dynamic AddMenuItem does not overwrite an existing built-in execute action.
                int overrideCalls = 0;
                Menu.AddMenuItem("GameObject/3D Object/Quad", "", false, 0, () => overrideCalls++, null);
                Assert.True(EditorApplication.ExecuteMenuItem("GameObject/3D Object/Quad"));
                Assert.Equal(0, overrideCalls);
                var quad = Selection.activeGameObject;
                Assert.NotNull(quad);
                Assert.Equal("Quad", quad.name);
                Object.DestroyImmediate(quad);
            }
            finally
            {
                if (go != null) Object.DestroyImmediate(go);
            }

            // Unmeasured release family falls back cleanly.
            using (TestRelease.Pin(TestRelease.Unmeasured))
            {
                Assert.False(Menu.MenuItemExists("GameObject/Create Empty"));
                Assert.False(EditorApplication.ExecuteMenuItem("GameObject/Create Empty"));
                Assert.False(EditorApplication.ExecuteMenuItem(null));
            }
        }

        [Fact]
        public void ObjectChangeEventsEmitTypedPayloadsAndSkipWorkWhenUnsubscribed()
        {
            using var engine = MainThreadCheck.Engine();
            using var _ = TestRelease.Pin("6000.0.71f1");

            // Control: when nobody subscribes, recording does not queue pending events.
            var unsubGo = new GameObject("Unsub");
            try
            {
                Undo.RegisterCreatedObjectUndo(unsubGo, "Create");
                var kindsAfterSub = new List<ObjectChangeKind>();
                void EmptyCheck(ref ObjectChangeEventStream s)
                {
                    for (int i = 0; i < s.length; i++) kindsAfterSub.Add(s.GetEventType(i));
                }
                ObjectChangeEvents.changesPublished += EmptyCheck;
                try
                {
                    ObjectChangeEvents.Publish();
                    Assert.Empty(kindsAfterSub);
                }
                finally { ObjectChangeEvents.changesPublished -= EmptyCheck; }
            }
            finally { Object.DestroyImmediate(unsubGo); }

            // Subscribed: RegisterCompleteObjectUndo, RegisterFullObjectHierarchyUndo, MoveGameObjectToScene, Asset create/destroy.
            var kinds = new List<ObjectChangeKind>();
            ChangeGameObjectParentEventArgs lastParentArgs = default;
            void Capture(ref ObjectChangeEventStream s)
            {
                for (int i = 0; i < s.length; i++)
                {
                    var k = s.GetEventType(i);
                    kinds.Add(k);
                    if (k == ObjectChangeKind.ChangeGameObjectParent)
                        s.GetChangeGameObjectParentEvent(i, out lastParentArgs);
                }
            }

            var go = new GameObject("Root");
            var child = new GameObject("Child");
            child.transform.SetParent(go.transform);
            var so = ScriptableObject.CreateInstance<EditorConnectionMenuTests.Receiver>();
            var extraScene = SceneManager.CreateScene("MoveTarget_" + Guid.NewGuid().ToString("N"));
            ObjectChangeEvents.changesPublished += Capture;
            try
            {
                // Complete undo publishes even without modifying a field.
                Undo.RegisterCompleteObjectUndo(go, "Complete");
                ObjectChangeEvents.Publish();
                Assert.Contains(ObjectChangeKind.ChangeGameObjectOrComponentProperties, kinds);
                kinds.Clear();

                // Full hierarchy undo publishes ChangeGameObjectStructureHierarchy on Do, Undo, and Redo,
                // and suppresses reentrant calls while Undo.isProcessing is true.
                Undo.IncrementCurrentGroup();
                Undo.RegisterFullObjectHierarchyUndo(go, "FullHier");
                bool reentrantSawProcessing = false;
                Undo.RegisterOperation("CheckProcessing",
                    undo: () =>
                    {
                        reentrantSawProcessing = Undo.isProcessing;
                        Undo.RegisterFullObjectHierarchyUndo(go, "ReentrantDuringUndo");
                    },
                    redo: () => { });
                go.name = "RootRenamed";
                ObjectChangeEvents.Publish();
                Assert.Equal(new[] { ObjectChangeKind.ChangeGameObjectStructureHierarchy }, kinds);
                kinds.Clear();

                Undo.PerformUndo();
                ObjectChangeEvents.Publish();
                Assert.True(reentrantSawProcessing);
                Assert.Equal("Root", go.name);
                Assert.Equal(new[] { ObjectChangeKind.ChangeGameObjectStructureHierarchy }, kinds);
                kinds.Clear();

                Undo.PerformRedo();
                ObjectChangeEvents.Publish();
                Assert.Equal("RootRenamed", go.name);
                Assert.Equal(new[] { ObjectChangeKind.ChangeGameObjectStructureHierarchy }, kinds);
                kinds.Clear();

                // MoveGameObjectToScene publishes ChangeGameObjectParent with previousScene != newScene.
                var oldScene = go.scene;
                Undo.MoveGameObjectToScene(go, extraScene, "MoveScene");
                ObjectChangeEvents.Publish();
                Assert.Contains(ObjectChangeKind.ChangeGameObjectParent, kinds);
                Assert.Equal(oldScene, lastParentArgs.previousScene);
                Assert.Equal(extraScene, lastParentArgs.newScene);
                kinds.Clear();

                // Non-GO ScriptableObject Undo create/destroy publishes CreateAssetObject / DestroyAssetObject.
                Undo.RegisterCreatedObjectUndo(so, "CreateSO");
                ObjectChangeEvents.Publish();
                Assert.Contains(ObjectChangeKind.CreateAssetObject, kinds);
                kinds.Clear();

                Undo.DestroyObjectImmediate(so);
                ObjectChangeEvents.Publish();
                Assert.Contains(ObjectChangeKind.DestroyAssetObject, kinds);
            }
            finally
            {
                ObjectChangeEvents.changesPublished -= Capture;
                if (go != null) Object.DestroyImmediate(go);
                if (so != null) Object.DestroyImmediate(so);
                SceneManager.UnloadSceneAsync(extraScene);
            }
        }

        [Fact]
        public void ObjectChangeEventStreamExceptionsMatchMeasuredAndUnmeasuredContracts()
        {
            using var pin = TestRelease.Pin("6000.0.71f1");
            var builder = new ObjectChangeEventStream.Builder(Allocator.Persistent);
            var createArgs = new CreateGameObjectHierarchyEventArgs(10, default);
            builder.PushCreateGameObjectHierarchyEvent(ref createArgs);
            var stream = builder.ToStream(Allocator.Persistent);
            try
            {
                var oob = Assert.Throws<IndexOutOfRangeException>(() => { stream.GetEventType(5); });
                Assert.Equal("Index 5 is out of range of '1' Length.", oob.Message);

                var wrong = Assert.Throws<InvalidOperationException>(() => stream.GetDestroyGameObjectHierarchyEvent(0, out var _));
                Assert.Equal("Asked for event kind DestroyGameObjectHierarchy, but found CreateGameObjectHierarchy instead.", wrong.Message);

                using (TestRelease.Pin(TestRelease.Unmeasured))
                {
                    Assert.Throws<ArgumentOutOfRangeException>(() => { stream.GetEventType(5); });
                }
            }
            finally
            {
                stream.Dispose();
                builder.Dispose();
            }
        }

        [Fact]
        public void ConnectionNativeDelegationAndBlockUntilRecvMsgWork()
        {
            using var engine = MainThreadCheck.Engine();
            using var _ = TestRelease.Pin("6000.0.71f1");

            var mock = new MockNativeConnection { Connected = true };
            var msgId = Guid.NewGuid();
            var pc = PlayerConnection.instance;
            var ec = EditorConnection.instance;
            var pcMsgCb = typeof(PlayerConnection).GetMethod("MessageCallbackInternal", BindingFlags.Static | BindingFlags.NonPublic);
            var ecConnCb = typeof(EditorConnection).GetMethod("ConnectedCallbackInternal", BindingFlags.Static | BindingFlags.NonPublic);
            var ecDiscCb = typeof(EditorConnection).GetMethod("DisconnectedCallback", BindingFlags.Static | BindingFlags.NonPublic);
            UnityEngine.Events.UnityAction<MessageEventArgs> noop = _ => { };
            try
            {
                PlayerConnection.connectionNative = mock;
                Assert.True(pc.isConnected);
                pc.Register(msgId, noop);
                Assert.Contains(msgId, mock.Registered);
                pc.Send(msgId, new byte[] { 1, 2, 3 });
                Assert.True(pc.TrySend(msgId, new byte[] { 4 }));
                Assert.Equal(2, mock.Sends.Count);

                // BlockUntilRecvMsg returns true when Poll delivers a matching message.
                mock.OnPoll = () =>
                {
                    unsafe
                    {
                        byte[] payload = { 7, 8 };
                        fixed (byte* p = payload)
                            pcMsgCb.Invoke(null, new object[] { (IntPtr)p, (ulong)payload.Length, 1UL, msgId.ToString() });
                    }
                };
                Assert.True(pc.BlockUntilRecvMsg(msgId, 500));

                // Timeout returns false when no matching message arrives.
                mock.OnPoll = null;
                Assert.False(pc.BlockUntilRecvMsg(msgId, 1));
                Assert.Throws<ArgumentException>(() => pc.BlockUntilRecvMsg(Guid.Empty, 1));

                pc.Unregister(msgId, noop);
                pc.DisconnectAll();
                Assert.Equal(1, mock.DisconnectCalls);
                Assert.False(pc.isConnected);

                // Unmeasured fallback for BlockUntilRecvMsg.
                using (TestRelease.Pin(TestRelease.Unmeasured))
                {
                    Assert.False(pc.BlockUntilRecvMsg(msgId, 1));
                }

                // PlayerConnection.RegisterConnection replays already-connected players.
                var pcConnCb = typeof(PlayerConnection).GetMethod("ConnectedCallbackInternal", BindingFlags.Static | BindingFlags.NonPublic);
                var pcDiscCb = typeof(PlayerConnection).GetMethod("DisconnectedCallback", BindingFlags.Static | BindingFlags.NonPublic);
                var replayed = new List<int>();
                UnityEngine.Events.UnityAction<int> onPcConn = id => replayed.Add(id);
                try
                {
                    pcConnCb.Invoke(null, new object[] { 91 });
                    pc.RegisterConnection(onPcConn);
                    Assert.Equal(new[] { 91 }, replayed);
                }
                finally
                {
                    pc.UnregisterConnection(onPcConn);
                    pcDiscCb.Invoke(null, new object[] { 91 });
                }

                // EditorConnection native delegation and internal callbacks.
                var ecMock = new MockNativeConnection { Connected = true };
                EditorConnection.connectionNative = ecMock;
                ec.Initialize();
                Assert.Equal(1, ecMock.InitCalls);
                var receiver = ScriptableObject.CreateInstance<EditorConnectionMenuTests.Receiver>();
                try
                {
                    ec.RegisterConnection(receiver.State);
                    ec.RegisterDisconnection(receiver.State);
                    ecConnCb.Invoke(null, new object[] { 77, "peer" });
                    Assert.Equal(77, receiver.Sum);
                    Assert.Single(ec.ConnectedPlayers);
                    ecDiscCb.Invoke(null, new object[] { 77 });
                    Assert.Equal(154, receiver.Sum);
                    Assert.Empty(ec.ConnectedPlayers);
                    ec.UnregisterConnection(receiver.State);
                    ec.UnregisterDisconnection(receiver.State);
                }
                finally { Object.DestroyImmediate(receiver); }
            }
            finally
            {
                PlayerConnection.connectionNative = null;
                EditorConnection.connectionNative = null;
            }
        }

        [Fact]
        public void VersionControlOfflineTasksPreSubmitAndChangeSetsMatchMeasuredAndUnmeasured()
        {
            using var _ = TestRelease.Pin("6000.0.71f1");
            var logs = new LogCapture();
            Debug.unityLogger.logHandler = logs;

            Assert.False(Provider.hasChangelistSupport);
            Assert.Empty(Provider.GetActiveConfigFields());
            Assert.Empty(Provider.GetAssetListFromSelection());

            var asset = new Asset("Assets/Data/Sample.txt");
            var list = new AssetList { asset };

            // Lock throws UnityException when provider has no locking.
            var lockEx = Assert.Throws<UnityException>(() => Provider.Lock(list, true));
            Assert.Equal("Current VCS plugin does not support locking.", lockEx.Message);

            // Offline UpdateSettings succeeds cleanly.
            var upd = Provider.UpdateSettings();
            Assert.True(upd.success);
            Assert.Equal(1, upd.resultCode);
            Assert.Equal(-1, upd.secondsSpent);
            Assert.Equal(-1, upd.progressPct);
            Assert.Equal("", upd.progressMessage);
            upd.userIdentifier = 99;
            Assert.Equal(99, upd.userIdentifier);
            Assert.Empty(upd.changeSets);
            upd.SetCompletionAction(CompletionAction.UpdatePendingWindow);
            upd.Dispose();

            // Internal_WarningTask and Internal_ErrorTask.
            logs.Lines.Clear();
            var wt = Provider.Internal_WarningTask("w-msg");
            Assert.True(wt.success);
            Assert.Equal(1, wt.resultCode);
            Assert.Contains("Warning:Version Control: w-msg", logs.Lines);

            logs.Lines.Clear();
            var et = Provider.Internal_ErrorTask("e-msg");
            Assert.False(et.success);
            Assert.Equal(2, et.resultCode);
            Assert.Contains("Error:Version Control: e-msg", logs.Lines);

            // preSubmitCallback controls: block, throw, and pass-through.
            Provider.preSubmitCallback = (AssetList l, ref string id, ref string desc) => false;
            var blocked = Provider.Submit(new ChangeSet("d", "1"), list, "d", false);
            Assert.True(blocked.success);
            Assert.Equal(1, blocked.resultCode);
            Assert.Equal(Message.Severity.Warning, Assert.Single(blocked.messages).severity);

            Provider.preSubmitCallback = (AssetList l, ref string id, ref string desc) => throw new InvalidOperationException("boom");
            var threw = Provider.Submit(new ChangeSet("d", "1"), list, "d", false);
            Assert.False(threw.success);
            Assert.Equal(2, threw.resultCode);
            Assert.Contains("boom", Assert.Single(threw.messages).message);

            Provider.preSubmitCallback = (AssetList l, ref string id, ref string desc) => true;
            var offlineSub = Provider.Submit(new ChangeSet("d", "1"), list, "d", false);
            Assert.False(offlineSub.success);
            Assert.Contains("Cannot submit changesets in offline mode", Assert.Single(offlineSub.messages).message);

            // ChangeSet constructors.
            var cs1 = new ChangeSet("desc");
            Assert.Equal("desc", cs1.description);
            Assert.Equal("-1", cs1.id);
            var cs2 = new ChangeSet("desc", "42");
            var cs3 = new ChangeSet(cs2);
            Assert.Equal("desc", cs3.description);
            Assert.Equal("42", cs3.id);
            cs3.Dispose();

            // Unmeasured release falls back to stubs.
            using (TestRelease.Pin(TestRelease.Unmeasured))
            {
                Assert.Null(Provider.UpdateSettings());
                Assert.Null(Provider.Lock(list, true));
                var csUnmeasured = new ChangeSet("ignored", "42");
                Assert.Equal("", csUnmeasured.description);
                Assert.Equal("-1", csUnmeasured.id);
            }

            // Active external VCS provider throws NotSupportedException before running preSubmitCallback.
            Directory.CreateDirectory(Path.Combine(m_Root, "ProjectSettings"));
            File.WriteAllText(Path.Combine(m_Root, "ProjectSettings", "VersionControlSettings.asset"),
                "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!890905787 &1\nVersionControlSettings:\n  m_ObjectHideFlags: 0\n  m_Mode: Perforce\n");
            SettingsAssets.Reset();
            int preSubmitHits = 0;
            Provider.preSubmitCallback = (AssetList l, ref string id, ref string desc) => { preSubmitHits++; return false; };
            try
            {
                Assert.Throws<NotSupportedException>(() => Provider.Submit(new ChangeSet("d", "1"), list, "d", false));
                Assert.Equal(0, preSubmitHits);
            }
            finally { Provider.preSubmitCallback = null; }
        }
    }
}
