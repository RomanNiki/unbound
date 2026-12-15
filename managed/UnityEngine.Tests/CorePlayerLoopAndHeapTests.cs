using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Unbound.Runtime;
using Unity.Collections;
using Unity.Jobs;
using UnityEngine.LowLevel;
using PL = UnityEngine.PlayerLoop;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public sealed class CorePlayerLoopAndHeapTests : IDisposable
    {
        static readonly FieldInfo MainThreadField = typeof(PlayerLoopDriver).GetField("s_MainThreadId", BindingFlags.Static | BindingFlags.NonPublic);
        readonly object m_PreviousMainThread = MainThreadField.GetValue(null);
        readonly bool m_PreviousPlaying = EditorSession.IsPlaying;
        readonly List<Object> m_Owned = new List<Object>();

        public CorePlayerLoopAndHeapTests()
        {
            MainThreadField.SetValue(null, Environment.CurrentManagedThreadId);
            EditorSession.IsPlaying = true;
        }

        public void Dispose()
        {
            for (int i = m_Owned.Count - 1; i >= 0; i--)
            {
                var obj = m_Owned[i];
                if (obj != null && !obj.m_Destroyed) Object.DestroyImmediate(obj);
            }
            EditorSession.IsPlaying = m_PreviousPlaying;
            MainThreadField.SetValue(null, m_PreviousMainThread);
        }

        T Own<T>(T obj) where T : Object
        {
            m_Owned.Add(obj);
            return obj;
        }

        static Exception RunOnWorkerThread(Action action)
        {
            Exception caught = null;
            var t = new Thread(() =>
            {
                try { action(); }
                catch (Exception e) { caught = e; }
            });
            t.Start();
            Assert.True(t.Join(TimeSpan.FromSeconds(15)));
            return caught;
        }

        // ------------------------------------------------------------------ MainThreadCheck & JobSystem

        struct ApiCheckJob : IJob
        {
            public NativeArray<int> Result;

            public void Execute()
            {
                try
                {
                    _ = Time.frameCount;
                    Result[0] = 1;
                }
                catch (UnityException)
                {
                    Result[0] = 2;
                }
            }
        }

        [Fact]
        public void MainThreadCheckFastPathStillRejectsWorkerThreadsJobsAndConstructors()
        {
            var go = Own(new GameObject("mtc-target"));
            var tr = go.transform;

            // Warm the TLS cache on the main thread.
            Assert.Same(tr, go.transform);
            Assert.Same(tr, tr.GetComponent<Transform>());

            // Background thread must still throw with the exact binding name.
            var workerEx = Assert.IsType<UnityException>(RunOnWorkerThread(() => _ = tr.GetComponent<Transform>()));
            Assert.Contains("GetComponentFastPath can only be called from the main thread.", workerEx.Message);
            Assert.IsType<InvalidOperationException>(RunOnWorkerThread(() => _ = go.GetInstanceID()));

            // Engine scope on worker thread allows calls, and reverts on Dispose.
            Assert.Null(RunOnWorkerThread(() =>
            {
                using (MainThreadCheck.Engine())
                {
                    _ = go.name;
                    _ = go.GetInstanceID();
                }
            }));
            Assert.IsType<UnityException>(RunOnWorkerThread(() => _ = go.name));

            // IJob.Run on main thread must still reject main-thread API calls.
            var result = new NativeArray<int>(1, Allocator.TempJob);
            try
            {
                new ApiCheckJob { Result = result }.Run();
                Assert.Equal(2, result[0]);
            }
            finally { result.Dispose(); }

            // AnimationJob scope rejects on measured release and reverts on Dispose.
            using (Unbound.Runtime.Jobs.JobSystem.AnimationJob())
            {
                if (Compat.MainThreadContextsMeasured)
                    Assert.Throws<UnityException>(() => _ = go.name);
            }
            Assert.Equal("mtc-target", go.name);

            // Construct scope rejects even inside an Engine scope on the measured release.
            using (MainThreadCheck.Engine())
            using (MainThreadCheck.Construct(typeof(OrderedBehaviour), "mtc-target"))
            {
                if (Compat.MainThreadContextsMeasured)
                    Assert.Throws<UnityException>(() => _ = go.name);
            }
            Assert.Equal("mtc-target", go.name);

            // Reflection mutation of s_MainThreadId is observed immediately (including 0 and -1).
            MainThreadField.SetValue(null, 0);
            Assert.Throws<UnityException>(() => _ = go.name);
            Assert.Throws<InvalidOperationException>(() => _ = go.GetInstanceID());
            MainThreadField.SetValue(null, -1);
            Assert.Equal("mtc-target", go.name);
            MainThreadField.SetValue(null, Environment.CurrentManagedThreadId);
            Assert.Equal("mtc-target", go.name);
        }

        // ------------------------------------------------------------------ Lifecycle & ScriptExecutionOrder

        [DefaultExecutionOrder(-100)]
        sealed class EarlyBehaviour : MonoBehaviour
        {
            public List<string> Log;
            void Update() => Log.Add("early:" + name);
            void LateUpdate() => Log.Add("late-early:" + name);
        }

        sealed class OrderedBehaviour : MonoBehaviour
        {
            public List<string> Log;
            public Action OnUpdate;
            void Update()
            {
                Log.Add("mid:" + name);
                OnUpdate?.Invoke();
            }
            void LateUpdate() => Log.Add("late-mid:" + name);
        }

        [DefaultExecutionOrder(100)]
        sealed class LateOrderBehaviour : MonoBehaviour
        {
            public List<string> Log;
            void Update() => Log.Add("last:" + name);
        }

        [Fact]
        public void ReentrantAddDisableAndDestroyDuringUpdatePreservesOrderAndNoDoubleVisit()
        {
            var log = new List<string>();
            var goA = Own(new GameObject("A"));
            var goB = Own(new GameObject("B"));
            var goC = Own(new GameObject("C"));

            var a = goA.AddComponent<OrderedBehaviour>();
            var b = goB.AddComponent<OrderedBehaviour>();
            var c = goC.AddComponent<LateOrderBehaviour>();
            a.Log = log;
            b.Log = log;
            c.Log = log;

            GameObject addedGo = null;
            a.OnUpdate = () =>
            {
                // Re-entrant add with a lower execution order (-100) must NOT shift the active
                // iteration or cause A to run twice; it joins on the next pass before A.
                if (addedGo == null)
                {
                    addedGo = Own(new GameObject("AddedEarly"));
                    var early = addedGo.AddComponent<EarlyBehaviour>();
                    early.Log = log;
                    // Disable B mid-pass: B must be skipped in this pass.
                    b.enabled = false;
                }
            };

            Lifecycle.RunPendingStarts();
            Lifecycle.RunUpdate();
            Assert.Equal(new[] { "mid:A", "last:C" }, log);

            // Second pass: AddedEarly (-100) runs before A (0) before C (100); B stays disabled.
            log.Clear();
            Lifecycle.RunPendingStarts();
            Lifecycle.RunUpdate();
            Assert.Equal(new[] { "early:AddedEarly", "mid:A", "last:C" }, log);

            // Re-enable B and destroy C during A's Update: B runs after A, C is skipped immediately.
            b.enabled = true;
            a.OnUpdate = () => Object.DestroyImmediate(goC);
            log.Clear();
            Lifecycle.RunPendingStarts();
            Lifecycle.RunUpdate();
            Assert.Equal(new[] { "early:AddedEarly", "mid:A", "mid:B" }, log);
        }

        // ------------------------------------------------------------------ Coroutines & Invokes

        sealed class CoroutineHost : MonoBehaviour
        {
            public List<string> Log = new List<string>();
            void InvokeTarget() => Log.Add("invoked");
        }

        static IEnumerator NestedLeaf(List<string> log, string tag)
        {
            log.Add(tag + ":leaf0");
            yield return null;
            log.Add(tag + ":leaf1");
        }

        static IEnumerator NestedOuter(List<string> log, string tag)
        {
            log.Add(tag + ":outer0");
            yield return NestedLeaf(log, tag);
            log.Add(tag + ":outer1");
            yield return null;
            log.Add(tag + ":outer2");
        }

        static IEnumerator SimpleLoop(List<string> log, string tag)
        {
            int i = 0;
            while (true)
            {
                log.Add(tag + ":" + i++);
                yield return null;
            }
        }

        [Fact]
        public void CoroutinesIntrusiveListPreservesOrderNestingAndCancellation()
        {
            var go = Own(new GameObject("coro-host"));
            var host = go.AddComponent<CoroutineHost>();
            int baseFrame = Time.s_FrameCount;

            var c1 = host.StartCoroutine(SimpleLoop(host.Log, "A"));
            var nestedEnum = NestedOuter(host.Log, "N");
            var c2 = host.StartCoroutine(nestedEnum);
            var c3 = host.StartCoroutine(SimpleLoop(host.Log, "B"));

            Assert.Equal(new[] { "A:0", "N:outer0", "N:leaf0", "B:0" }, host.Log);

            // Next frame: resumes in wait order (A, N, B); N finishes leaf and continues outer1 immediately.
            host.Log.Clear();
            Time.s_FrameCount = baseFrame + 1;
            Coroutines.Run(Coroutines.Phase.Update);
            Assert.Equal(new[] { "A:1", "N:leaf1", "N:outer1", "B:1" }, host.Log);

            // Stop c1 by handle and N by IEnumerator; only B continues.
            host.StopCoroutine(c1);
            host.StopCoroutine(nestedEnum);
            host.Log.Clear();
            Time.s_FrameCount = baseFrame + 2;
            Coroutines.Run(Coroutines.Phase.Update);
            Assert.Equal(new[] { "B:2" }, host.Log);

            host.StopAllCoroutines();
            host.Log.Clear();
            Time.s_FrameCount = baseFrame + 3;
            Coroutines.Run(Coroutines.Phase.Update);
            Assert.Empty(host.Log);
        }

        [Fact]
        public void InvokesSkipRebuildWhenIdleAndDeliverOnDeadline()
        {
            var go = Own(new GameObject("invoke-host"));
            var host = go.AddComponent<CoroutineHost>();
            double savedTime = Time.s_Time;
            double savedFixed = Time.s_FixedTime;
            try
            {
                Time.s_Time = 10.0;
                Time.s_FixedTime = 10.0;
                host.Invoke("InvokeTarget", 2.0f);
                Assert.True(host.IsInvoking("InvokeTarget"));

                // Before deadline: should not fire.
                Time.s_Time = 11.0;
                Invokes.Run();
                Assert.Empty(host.Log);
                Assert.True(host.IsInvoking("InvokeTarget"));

                // At deadline: fires once.
                Time.s_Time = 12.1;
                Invokes.Run();
                Assert.Equal(new[] { "invoked" }, host.Log);
                Assert.False(host.IsInvoking("InvokeTarget"));

                // Cancelled invoke never fires.
                host.Log.Clear();
                host.Invoke("InvokeTarget", 1.0f);
                host.CancelInvoke("InvokeTarget");
                Assert.False(host.IsInvoking("InvokeTarget"));
                Time.s_Time = 20.0;
                Invokes.Run();
                Assert.Empty(host.Log);
            }
            finally
            {
                Time.s_Time = savedTime;
                Time.s_FixedTime = savedFixed;
                Invokes.Cancel(host, null);
            }
        }

        // ------------------------------------------------------------------ Compact Object/GO/MB & ObjectRegistry

        [Fact]
        public void PackedFlagsLazyRareFieldsAndDenseObjectRegistryPreserveState()
        {
            var go = Own(new GameObject("packed-go"));
            var icon = Own(new Texture2D(2, 2));

            // Default cold values are zero/null without allocating RareData.
            Assert.Null(go.m_Icon);
            Assert.Equal(0u, go.m_NavMeshLayer);
            Assert.Equal(0, go.m_MissingScriptCount);
            Assert.Equal(0, go.m_ActivationTransitionDepth);
            Assert.True(go.m_IsActive);
            Assert.False(go.m_IsPrefabAsset);
            Assert.False(go.IsPersistentAsset);

            // Mutate cold fields and flags independently.
            go.m_Icon = icon;
            go.m_NavMeshLayer = 7u;
            go.m_MissingScriptCount = 3;
            go.m_ActivationTransitionDepth = 2;
            go.IsPersistentAsset = true;
            go.m_InNativeFile = true;
            go.m_AwaitingSceneAwake = true;

            Assert.Same(icon, go.m_Icon);
            Assert.Equal(7u, go.m_NavMeshLayer);
            Assert.Equal(3, go.m_MissingScriptCount);
            Assert.Equal(2, go.m_ActivationTransitionDepth);
            Assert.True(go.IsPersistentAsset);
            Assert.True(go.m_InNativeFile);
            Assert.True(go.m_AwaitingSceneAwake);
            Assert.True(go.m_IsActive);
            Assert.False(go.m_PendingDestroy);

            go.m_ActivationTransitionDepth = 0;
            go.IsPersistentAsset = false;
            Assert.Equal(0, go.m_ActivationTransitionDepth);
            Assert.False(go.IsPersistentAsset);
            Assert.True(go.m_InNativeFile);

            // MonoBehaviour packed flags and lazy CancellationTokenSource.
            var mb = go.AddComponent<CoroutineHost>();
            Assert.True(mb.useGUILayout);
            mb.useGUILayout = false;
            Assert.False(mb.useGUILayout);
            var token = mb.destroyCancellationToken;
            Assert.False(token.IsCancellationRequested);

            // ObjectRegistry dense lookup + overflow ReassignId + FindFirstObjectByType<T>.
            int origId = go.GetInstanceID();
            Assert.Same(go, ObjectRegistry.FindById(origId));
            const int sparseOddId = 900_000_001;
            ObjectRegistry.ReassignId(go, sparseOddId);
            Assert.Null(ObjectRegistry.FindById(origId));
            Assert.Same(go, ObjectRegistry.FindById(sparseOddId));
            Assert.Same(mb, Object.FindFirstObjectByType<CoroutineHost>(FindObjectsInactive.Include));

            Object.DestroyImmediate(go);
            Assert.True(token.IsCancellationRequested);
            Assert.Null(ObjectRegistry.FindById(sparseOddId));
        }

        sealed class FindOrderMarker : MonoBehaviour { }

        [Fact]
        public void FindObjectOfTypeAndFindFirstObjectByTypeReturnLowestInstanceIdMatchingSortedFindObjects()
        {
            var firstGo = Own(new GameObject("first"));
            var first = firstGo.AddComponent<FindOrderMarker>();

            // Control: deferred Destroy(firstGo) + creating a replacement in the same frame.
            // Runtime objects get decreasing negative InstanceIDs, so the newer replacement has the
            // lowest InstanceID and must be returned by FindObjectOfType / FindFirstObjectByType
            // (matching Unity's FindObjectsByType(..., FindObjectsSortMode.InstanceID)[0]).
            Object.Destroy(firstGo);
            var secondGo = Own(new GameObject("second"));
            var second = secondGo.AddComponent<FindOrderMarker>();

            Assert.True(second.GetInstanceID() < first.GetInstanceID());
            var sorted = Object.FindObjectsByType<FindOrderMarker>(FindObjectsSortMode.InstanceID);
            Assert.Equal(2, sorted.Length);
            Assert.Same(second, sorted[0]);
            Assert.Same(first, sorted[1]);

            Assert.Same(second, Object.FindObjectOfType<FindOrderMarker>());
            Assert.Same(second, Object.FindObjectOfType(typeof(FindOrderMarker)));
            Assert.Same(second, Object.FindFirstObjectByType<FindOrderMarker>());
            Assert.Same(second, Object.FindFirstObjectByType(typeof(FindOrderMarker)));

            // Inactive filtering control: lowest InstanceID inactive is skipped unless Include is passed.
            var thirdGo = Own(new GameObject("third-inactive"));
            var third = thirdGo.AddComponent<FindOrderMarker>();
            thirdGo.SetActive(false);
            Assert.True(third.GetInstanceID() < second.GetInstanceID());
            Assert.Same(second, Object.FindFirstObjectByType<FindOrderMarker>(FindObjectsInactive.Exclude));
            Assert.Same(third, Object.FindFirstObjectByType<FindOrderMarker>(FindObjectsInactive.Include));
            Assert.Same(third, Object.FindFirstObjectByType(typeof(FindOrderMarker), FindObjectsInactive.Include));

            // typeof(Object) matches FindObjectsByType(typeof(Object), ..., InstanceID)[0] across GOs and components.
            var allSorted = Object.FindObjectsByType(typeof(Object), FindObjectsInactive.Include, FindObjectsSortMode.InstanceID);
            Assert.NotEmpty(allSorted);
            Assert.Same(allSorted[0], Object.FindFirstObjectByType(typeof(Object), FindObjectsInactive.Include));
            Assert.Same(allSorted[0], Object.FindFirstObjectByType<Object>(FindObjectsInactive.Include));

            // FindAnyObjectByType returns a live match and preserves invalid-type checks.
            Assert.NotNull(Object.FindAnyObjectByType<FindOrderMarker>());
            Assert.NotNull(Object.FindAnyObjectByType(typeof(FindOrderMarker)));
            Assert.Throws<NullReferenceException>(() => Object.FindAnyObjectByType(null));
        }

        sealed class ReplacementProbe : MonoBehaviour { }

        [Fact]
        public void FindObjectOfTypeAndFindFirstObjectByTypeReturnLowestInstanceId()
        {
            // Runtime-created objects receive decreasing negative InstanceIDs; destroying an old
            // instance (deferred) and instantiating a replacement in the same frame must return
            // the replacement, matching Unity 6000.0.71f1's ascending InstanceID sort.
            var firstGo = Own(new GameObject("first"));
            var first = firstGo.AddComponent<ReplacementProbe>();
            Object.Destroy(firstGo);

            var secondGo = Own(new GameObject("second"));
            var second = secondGo.AddComponent<ReplacementProbe>();
            Assert.True(second.GetInstanceID() < first.GetInstanceID());

            var sorted = Object.FindObjectsByType<ReplacementProbe>(FindObjectsSortMode.InstanceID);
            Assert.Equal(2, sorted.Length);
            Assert.Same(second, sorted[0]);

            Assert.Same(second, Object.FindObjectOfType<ReplacementProbe>());
            Assert.Same(second, Object.FindFirstObjectByType<ReplacementProbe>());
            Assert.Same(second, Object.FindObjectOfType(typeof(ReplacementProbe)));
            Assert.Same(second, Object.FindFirstObjectByType(typeof(ReplacementProbe)));
            Assert.NotNull(Object.FindAnyObjectByType<ReplacementProbe>());
            Assert.NotNull(Object.FindAnyObjectByType(typeof(ReplacementProbe)));

            // Control: when the newer instance is inactive, Exclude returns the active older one
            // while Include returns the newer inactive instance with the lower InstanceID.
            secondGo.SetActive(false);
            Assert.Same(first, Object.FindFirstObjectByType<ReplacementProbe>(FindObjectsInactive.Exclude));
            Assert.Same(second, Object.FindFirstObjectByType<ReplacementProbe>(FindObjectsInactive.Include));
            Assert.Same(first, Object.FindFirstObjectByType(typeof(ReplacementProbe), FindObjectsInactive.Exclude));
            Assert.Same(second, Object.FindFirstObjectByType(typeof(ReplacementProbe), FindObjectsInactive.Include));

            // Control: typeof(GameObject) and typeof(Object) also match sorted[0].
            secondGo.SetActive(true);
            var sortedGos = Object.FindObjectsByType<GameObject>(FindObjectsSortMode.InstanceID);
            Assert.Same(sortedGos[0], Object.FindFirstObjectByType<GameObject>());
            Assert.Same(sortedGos[0], Object.FindFirstObjectByType(typeof(GameObject)));
            var sortedObjs = Object.FindObjectsByType<Object>(FindObjectsSortMode.InstanceID);
            Assert.Same(sortedObjs[0], Object.FindFirstObjectByType<Object>());
            Assert.Same(sortedObjs[0], Object.FindFirstObjectByType(typeof(Object)));
        }

        // ------------------------------------------------------------------ Generic GetComponent* zero-alloc

        interface IMarker { }

        sealed class MarkerA : MonoBehaviour, IMarker { }
        sealed class MarkerB : MonoBehaviour, IMarker { }

        [Fact]
        public void GenericComponentQueriesHandleInterfacesInactiveSubtreesAndZeroAllocListOverloads()
        {
            var root = Own(new GameObject("root"));
            var childActive = Own(new GameObject("active-child"));
            var childInactive = Own(new GameObject("inactive-child"));
            childActive.transform.SetParent(root.transform, false);
            childInactive.transform.SetParent(root.transform, false);
            childInactive.SetActive(false);

            var rootBox = root.AddComponent<BoxCollider>();
            var a = childActive.AddComponent<MarkerA>();
            var b = childInactive.AddComponent<MarkerB>();

            Assert.Same(a, root.GetComponentInChildren<IMarker>(includeInactive: false));
            Assert.Same(a, root.GetComponentInChildren<IMarker>(includeInactive: true));
            Assert.Null(root.GetComponentInChildren<MarkerB>(includeInactive: false));
            Assert.Same(b, root.GetComponentInChildren<MarkerB>(includeInactive: true));
            Assert.Same(childActive.transform, childActive.GetComponentInParent<Transform>(includeInactive: false));
            Assert.Same(rootBox, childActive.GetComponentInParent<BoxCollider>(includeInactive: false));

            var results = new List<IMarker>(8);
            root.GetComponentsInChildren(includeInactive: false, results);
            Assert.Equal(new IMarker[] { a }, results);

            root.GetComponentsInChildren(includeInactive: true, results);
            Assert.Equal(new IMarker[] { a, b }, results);

            // Warmup then verify zero managed allocations on List<T> overloads.
            root.GetComponentsInChildren(true, results);
            childActive.GetComponentsInParent(true, results);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
            {
                root.GetComponentsInChildren(true, results);
                childActive.GetComponentsInParent(true, results);
                _ = childActive.GetComponent<MarkerA>();
                _ = childActive.transform.GetComponent<MarkerA>();
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(0L, allocated);
        }

        // ------------------------------------------------------------------ PlayerLoopDriver cached plan

        struct CustomNode { }

        [Fact]
        public void PlayerLoopPlanUpdatesWhenLoopIsReplaced()
        {
            var saved = UnityEngine.LowLevel.PlayerLoop.GetCurrentPlayerLoop();
            try
            {
                Assert.True(PlayerLoopDriver.HasDestroyDeliveryPoints);

                int calls = 0;
                var custom = new PlayerLoopSystem
                {
                    subSystemList = new[]
                    {
                        new PlayerLoopSystem
                        {
                            type = typeof(CustomNode),
                            updateDelegate = () => calls++,
                        }
                    }
                };
                UnityEngine.LowLevel.PlayerLoop.SetPlayerLoop(custom);
                Assert.False(PlayerLoopDriver.HasDestroyDeliveryPoints);

                // Restore and confirm delivery points cache invalidates back to true.
                UnityEngine.LowLevel.PlayerLoop.SetPlayerLoop(saved);
                Assert.True(PlayerLoopDriver.HasDestroyDeliveryPoints);
                Assert.Equal(0, calls);
            }
            finally
            {
                UnityEngine.LowLevel.PlayerLoop.SetPlayerLoop(saved);
            }
        }

        [Fact]
        public void DisposingDefaultEngineScopeDoesNotBypassSubsequentJobOrConstructorChecks()
        {
            var go = Own(new GameObject("default-scope"));
            // Disposing a default (unentered) EngineScope must be a no-op and never drive
            // t_EngineDepth or t_SlowPathDepth negative.
            default(MainThreadCheck.EngineScope).Dispose();
            default(MainThreadCheck.EngineScope).Dispose();

            var result = new NativeArray<int>(1, Allocator.TempJob);
            try
            {
                new ApiCheckJob { Result = result }.Run();
                Assert.Equal(2, result[0]);
            }
            finally { result.Dispose(); }

            if (Compat.MainThreadContextsMeasured)
            {
                using (MainThreadCheck.Construct(typeof(OrderedBehaviour), "default-scope"))
                    Assert.Throws<UnityException>(() => _ = go.name);
            }
            Assert.Equal("default-scope", go.name);
        }

        [Fact]
        public void LifecycleToggleDuringAndBetweenUpdatesAndResetDuringUpdateNeverDuplicateOrThrow()
        {
            var log = new List<string>();
            var goA = Own(new GameObject("ToggleA"));
            var goB = Own(new GameObject("ToggleB"));
            var a = goA.AddComponent<OrderedBehaviour>();
            var b = goB.AddComponent<OrderedBehaviour>();
            a.Log = log;
            b.Log = log;
            Lifecycle.RunPendingStarts();

            // 1. Disable + re-enable B during A.Update(), plus Add -> Remove -> Add of C during A.Update().
            OrderedBehaviour c = null;
            a.OnUpdate = () =>
            {
                b.enabled = false;
                b.enabled = true;
                var goC = Own(new GameObject("ToggleC"));
                c = goC.AddComponent<OrderedBehaviour>();
                c.Log = log;
                c.enabled = false;
                c.enabled = true;
                a.OnUpdate = null;
            };
            Lifecycle.RunUpdate();
            Lifecycle.RunPendingStarts();

            // Next pass: each of A, B, C must run strictly once.
            log.Clear();
            Lifecycle.RunUpdate();
            Assert.Equal(new[] { "mid:ToggleA", "mid:ToggleB", "mid:ToggleC" }, log);

            // 2. Disable + re-enable B outside Run() (m_RunningDepth == 0): must still run strictly once.
            b.enabled = false;
            b.enabled = true;
            log.Clear();
            Lifecycle.RunUpdate();
            Assert.Equal(new[] { "mid:ToggleA", "mid:ToggleC", "mid:ToggleB" }, log);

            // 3. Lifecycle.Reset() called during Update must not throw ArgumentOutOfRangeException.
            a.OnUpdate = () => Lifecycle.Reset();
            log.Clear();
            Lifecycle.RunUpdate();
            Assert.Equal(new[] { "mid:ToggleA" }, log);
            // Re-register cleanly so Dispose finds consistent state.
            Lifecycle.RefreshRegistrations();
        }

        struct MidPhaseTriggerNode { }
        struct MidPhaseTargetNode { }
        struct FixedMidTriggerNode { }
        struct FixedMidTargetNode { }

        [Fact]
        public void PlayerLoopMidPhaseRegistrationAndReflectionCurrentRestoreTakeEffectImmediately()
        {
            var saved = UnityEngine.LowLevel.PlayerLoop.GetCurrentPlayerLoop();
            var engineField = typeof(PlayerLoopDriver).GetField("s_Engine", BindingFlags.Static | BindingFlags.NonPublic);
            var currentField = typeof(PlayerLoopDriver).GetField("s_Current", BindingFlags.Static | BindingFlags.NonPublic);
            var bootedField = typeof(PlayerLoopDriver).GetField("s_Booted", BindingFlags.Static | BindingFlags.NonPublic);
            var engineDict = (System.Collections.IDictionary)engineField.GetValue(null);
            bool savedBooted = (bool)bootedField.GetValue(null);
            double savedTime = Time.s_Time;
            double savedFixed = Time.s_FixedTime;
            bool savedFixedStarted = Time.s_FixedStarted;
            try
            {
                // 1. Direct reflection restore of s_Current must immediately update HasDestroyDeliveryPoints.
                Assert.True(PlayerLoopDriver.HasDestroyDeliveryPoints);
                var minimal = new PlayerLoopSystem
                {
                    subSystemList = new[]
                    {
                        new PlayerLoopSystem { type = typeof(CustomNode) }
                    }
                };
                UnityEngine.LowLevel.PlayerLoop.SetPlayerLoop(minimal);
                Assert.False(PlayerLoopDriver.HasDestroyDeliveryPoints);
                currentField.SetValue(null, (PlayerLoopSystem?)saved);
                Assert.True(PlayerLoopDriver.HasDestroyDeliveryPoints);

                // 2. Mid-phase Register of a brand-new key during Tick (both regular phase and multi-step FixedUpdate).
                int regularTargetHits = 0;
                int fixedTargetHits = 0;
                bool registeredRegular = false;
                bool registeredFixed = false;

                var customLoop = new PlayerLoopSystem
                {
                    subSystemList = new[]
                    {
                        new PlayerLoopSystem
                        {
                            type = typeof(PL.Update),
                            subSystemList = new[]
                            {
                                new PlayerLoopSystem
                                {
                                    type = typeof(MidPhaseTriggerNode),
                                    updateDelegate = () =>
                                    {
                                        if (!registeredRegular)
                                        {
                                            registeredRegular = true;
                                            PlayerLoopDriver.Register(typeof(MidPhaseTargetNode), () => regularTargetHits++);
                                        }
                                    }
                                },
                                new PlayerLoopSystem { type = typeof(MidPhaseTargetNode) }
                            }
                        },
                        new PlayerLoopSystem
                        {
                            type = typeof(PL.FixedUpdate),
                            subSystemList = new[]
                            {
                                new PlayerLoopSystem
                                {
                                    type = typeof(FixedMidTriggerNode),
                                    updateDelegate = () =>
                                    {
                                        if (!registeredFixed)
                                        {
                                            registeredFixed = true;
                                            PlayerLoopDriver.Register(typeof(FixedMidTargetNode), () => fixedTargetHits++);
                                        }
                                    }
                                },
                                new PlayerLoopSystem { type = typeof(FixedMidTargetNode) }
                            }
                        }
                    }
                };

                UnityEngine.LowLevel.PlayerLoop.SetPlayerLoop(customLoop);
                bootedField.SetValue(null, true);
                // Configure 2 fixed steps on the Tick call.
                Time.s_FixedStarted = true;
                Time.s_FixedTime = 0.0;
                Time.s_Time = Time.FixedClockDuration * 2.0 + 1e-4;

                unsafe
                {
                    var input = new FrameInput { RealDeltaTime = 0.016f, FixedStep = (float)Time.FixedClockDuration, Focused = 1 };
                    PlayerLoopDriver.Tick(&input);
                }

                Assert.Equal(1, regularTargetHits);
                Assert.Equal(2, fixedTargetHits);
            }
            finally
            {
                engineDict.Remove(typeof(MidPhaseTargetNode));
                engineDict.Remove(typeof(FixedMidTargetNode));
                bootedField.SetValue(null, savedBooted);
                Time.s_Time = savedTime;
                Time.s_FixedTime = savedFixed;
                Time.s_FixedStarted = savedFixedStarted;
                UnityEngine.LowLevel.PlayerLoop.SetPlayerLoop(saved);
            }
        }

        [Fact]
        public void InvokesDetectsSameCountReflectionRestoreOfEntries()
        {
            var goA = Own(new GameObject("inv-a"));
            var goB = Own(new GameObject("inv-b"));
            var hostA = goA.AddComponent<CoroutineHost>();
            var hostB = goB.AddComponent<CoroutineHost>();
            var entriesField = typeof(Invokes).GetField("s_Entries", BindingFlags.Static | BindingFlags.NonPublic);
            var entries = (System.Collections.IList)entriesField.GetValue(null);
            var backup = new object[entries.Count];
            entries.CopyTo(backup, 0);
            double savedTime = Time.s_Time;
            double savedFixed = Time.s_FixedTime;
            try
            {
                entries.Clear();
                Time.s_Time = 100.0;
                Time.s_FixedTime = 100.0;
                hostA.Invoke("InvokeTarget", 5.0f);
                var savedA = new object[entries.Count];
                entries.CopyTo(savedA, 0);

                // Replace s_Entries with a same-count entry for hostB and sync s_Due via Run().
                entries.Clear();
                hostB.Invoke("InvokeTarget", 5.0f);
                Invokes.Run();

                // Restore hostA's single entry via reflection (same count == 1).
                entries.Clear();
                foreach (var item in savedA) entries.Add(item);

                Time.s_Time = 106.0;
                Invokes.Run();
                Assert.Equal(new[] { "invoked" }, hostA.Log);
                Assert.Empty(hostB.Log);
            }
            finally
            {
                entries.Clear();
                foreach (var item in backup) entries.Add(item);
                Time.s_Time = savedTime;
                Time.s_FixedTime = savedFixed;
            }
        }

        [Fact]
        public void ObjectRegistryHandlesSpecialAndSparseOverflowIdsAcrossReplaceWrapper()
        {
            var texMin = Own(new Texture2D(2, 2));
            var texZero = Own(new Texture2D(2, 2));
            var texSparse = Own(new Texture2D(2, 2));

            ObjectRegistry.ReassignId(texMin, int.MinValue);
            ObjectRegistry.ReassignId(texZero, 0);
            const int sparseEven = 10_000_000; // > MaxDenseSlot
            ObjectRegistry.ReassignId(texSparse, sparseEven);

            Assert.Same(texMin, ObjectRegistry.FindById(int.MinValue));
            Assert.Same(texZero, ObjectRegistry.FindById(0));
            Assert.Same(texSparse, ObjectRegistry.FindById(sparseEven));

            var reloaded = texSparse.CreateReloadWrapper();
            Assert.Same(reloaded, ObjectRegistry.FindById(sparseEven));
            reloaded.name = "reloaded-sparse";
            Assert.Equal("reloaded-sparse", texSparse.name);

            Object.DestroyImmediate(texMin);
            Object.DestroyImmediate(texZero);
            Object.DestroyImmediate(reloaded);
            Assert.Null(ObjectRegistry.FindById(int.MinValue));
            Assert.Null(ObjectRegistry.FindById(0));
            Assert.Null(ObjectRegistry.FindById(sparseEven));
        }
    }
}
