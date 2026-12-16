using System;
using System.Collections.Generic;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>Records the 3D physics messages its GameObject gets, in order.</summary>
    public class ContactRecorder3D : MonoBehaviour
    {
        public readonly List<string> log = new List<string>();
        public readonly List<Collision> collisions = new List<Collision>();

        void OnCollisionEnter(Collision c) { log.Add("CollisionEnter:" + c.collider.name); collisions.Add(c); }
        void OnCollisionExit(Collision c) { log.Add("CollisionExit:" + c.collider.name); }
        void OnTriggerEnter(Collider other) { log.Add("TriggerEnter:" + other.name); }
        void OnTriggerExit(Collider other) { log.Add("TriggerExit:" + other.name); }
    }

    public class TriggerStepRecorder3D : MonoBehaviour
    {
        public readonly List<string> log = new List<string>();
        public bool disableOnEnter;
        void OnTriggerEnter(Collider other)
        {
            log.Add("Enter");
            if (disableOnEnter) GetComponent<Collider>().enabled = false;
        }
        void OnTriggerStay(Collider other) { log.Add("Stay"); }
        void OnTriggerExit(Collider other) { log.Add("Exit"); }
    }

    public class ContactPhaseRecorder3D : MonoBehaviour
    {
        public readonly List<string> log = new List<string>();
        void OnCollisionEnter(Collision other) { log.Add("CE"); }
        void OnCollisionExit(Collision other) { log.Add("CX"); }
        void OnTriggerEnter(Collider other) { log.Add("TE"); }
        void OnTriggerStay(Collider other) { log.Add("TS"); }
        void OnTriggerExit(Collider other) { log.Add("TX"); }
    }

    /// <summary>
    /// 3D physics: Box3D behind Unity's components. The world is global, so every test of the class
    /// runs alone (xunit runs a class's tests one after another) and destroys what it made.
    /// </summary>
    public class PhysicsTests : IDisposable
    {
        const float Dt = 0.02f;
        readonly List<GameObject> m_Made = new List<GameObject>();

        readonly bool m_ReuseCollisionCallbacks;

        public PhysicsTests()
        {
            // These tests retain Collision objects after their callbacks.
            m_ReuseCollisionCallbacks = Physics.reuseCollisionCallbacks;
            Physics.reuseCollisionCallbacks = false;
            Physics.gravity = new Vector3(0f, -9.81f, 0f);
            Physics.queriesHitTriggers = true;
            Physics.autoSyncTransforms = true;
            for (int i = 0; i < 32; i++)
            for (int j = 0; j < 32; j++)
                Physics.IgnoreLayerCollision(i, j, false);
            Physics.simulationMode = SimulationMode.Script;
        }

        public void Dispose()
        {
            foreach (var go in m_Made)
                if (go != null) Object.DestroyImmediate(go);
            Physics.Simulate(Dt);
            Physics.reuseCollisionCallbacks = m_ReuseCollisionCallbacks;
        }

        GameObject Make(string name, Vector3 position)
        {
            var go = new GameObject(name);
            go.transform.position = position;
            m_Made.Add(go);
            return go;
        }

        static void Run(int steps)
        {
            for (int i = 0; i < steps; i++) Physics.Simulate(Dt);
        }

        [Fact]
        public void UnmeasuredFamilyRetainsAuthoredArticulationOwner()
        {
            using var release = TestRelease.Pin(TestRelease.Unmeasured);
            var owner = Make("unmeasured articulation", Vector3.zero);
            var articulation = owner.AddComponent<ArticulationBody>();
            var child = Make("unmeasured collider", Vector3.right);
            child.transform.SetParent(owner.transform);
            var collider = child.AddComponent<BoxCollider>();

            // Active enabled collider and disabled collider agree on unmeasured releases.
            Assert.Same(articulation, collider.attachedArticulationBody);
            collider.enabled = false;
            Assert.Same(articulation, collider.attachedArticulationBody);
            collider.enabled = true;

            // A closer Rigidbody owns the collider; attachedArticulationBody must not also be non-null.
            var mid = Make("unmeasured closer rb", Vector3.zero);
            mid.transform.SetParent(owner.transform);
            var rb = mid.AddComponent<Rigidbody>();
            child.transform.SetParent(mid.transform);
            Physics.SyncTransforms();
            Assert.Same(rb, collider.attachedRigidbody);
            Assert.Null(collider.attachedArticulationBody);
            collider.enabled = false;
            Assert.Same(rb, collider.attachedRigidbody);
            Assert.Null(collider.attachedArticulationBody);

            // Reparenting from Rigidbody to ArticulationBody without SyncTransforms must not report both non-null.
            child.transform.SetParent(mid.transform);
            collider.enabled = true;
            Physics.SyncTransforms();
            Assert.Same(rb, collider.attachedRigidbody);
            child.transform.SetParent(owner.transform);
            Assert.Same(rb, collider.attachedRigidbody);
            Assert.Null(collider.attachedArticulationBody);
            Physics.SyncTransforms();
            Assert.Null(collider.attachedRigidbody);
            Assert.Same(articulation, collider.attachedArticulationBody);

            // An outer Rigidbody with a closer ArticulationBody also never reports both non-null.
            var outerRbObj = Make("unmeasured outer rb", Vector3.zero);
            var outerRb = outerRbObj.AddComponent<Rigidbody>();
            owner.transform.SetParent(outerRbObj.transform);
            child.transform.SetParent(owner.transform);
            collider.enabled = true;
            Physics.SyncTransforms();
            Assert.Same(outerRb, collider.attachedRigidbody);
            Assert.Null(collider.attachedArticulationBody);

            child.transform.SetParent(null);
            Physics.SyncTransforms();
            Assert.Null(collider.attachedArticulationBody);
        }

        [Fact]
        public void ArticulationParentAnchorUpdatesOnActivationReparentAndParentReenable()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var rootA = Make("anchor-root-a", Vector3.zero);
            rootA.AddComponent<ArticulationBody>().immovable = true;
            var rootB = Make("anchor-root-b", Vector3.right * 10f);
            rootB.AddComponent<ArticulationBody>().immovable = true;

            // Unedited inactive -> activate matches immediately before Step.
            var unedited = Make("anchor-unedited", Vector3.right * 2f);
            unedited.SetActive(false);
            unedited.transform.SetParent(rootA.transform, false);
            var uneditedBody = unedited.AddComponent<ArticulationBody>();
            unedited.transform.localPosition = Vector3.right * 4f;
            unedited.SetActive(true);
            Assert.Equal(4f, uneditedBody.parentAnchorPosition.x, 4);

            // Edited inactive -> activate matches immediately before Step.
            var edited = Make("anchor-edited", Vector3.right * 2f);
            edited.SetActive(false);
            edited.transform.SetParent(rootA.transform, false);
            var editedBody = edited.AddComponent<ArticulationBody>();
            editedBody.anchorPosition = Vector3.right;
            Assert.Equal(0f, editedBody.parentAnchorPosition.x, 4);
            edited.transform.localPosition = Vector3.right * 4f;
            edited.SetActive(true);
            Assert.Equal(5f, editedBody.parentAnchorPosition.x, 4);

            // Disable -> move -> re-enable child matches immediately before Step.
            uneditedBody.enabled = false;
            unedited.transform.localPosition = Vector3.right * 6f;
            uneditedBody.enabled = true;
            Assert.Equal(6f, uneditedBody.parentAnchorPosition.x, 4);

            // Reparent active child to rootB (world X=6 relative to rootB X=10 -> local -4).
            unedited.transform.SetParent(rootB.transform, true);
            Assert.Equal(-4f, uneditedBody.parentAnchorPosition.x, 4);

            // Same-articulation-parent reparent under an empty holder keeps parentAnchorPosition unchanged.
            var holder = Make("anchor-holder", Vector3.zero);
            holder.transform.SetParent(rootB.transform, false);
            unedited.transform.localPosition = Vector3.right * 2f;
            unedited.transform.SetParent(holder.transform, true);
            Assert.Equal(-4f, uneditedBody.parentAnchorPosition.x, 4);

            // Disable parent -> move child -> re-enable parent matches immediately before Step.
            var rootBBody = rootB.GetComponent<ArticulationBody>();
            rootBBody.enabled = false;
            unedited.transform.localPosition = Vector3.right * 8f;
            rootBBody.enabled = true;
            Assert.Equal(8f, uneditedBody.parentAnchorPosition.x, 4);

            // Disable intermediate parent matches leaf to grandparent immediately before Step.
            var top = Make("anchor-top", Vector3.zero);
            top.AddComponent<ArticulationBody>().immovable = true;
            var mid = Make("anchor-mid", Vector3.right * 3f);
            mid.transform.SetParent(top.transform, false);
            var midBody = mid.AddComponent<ArticulationBody>();
            var leaf = Make("anchor-leaf", Vector3.right * 3f);
            leaf.transform.SetParent(mid.transform, false);
            var leafBody = leaf.AddComponent<ArticulationBody>();
            midBody.enabled = false;
            Assert.Equal(6f, leafBody.parentAnchorPosition.x, 4);

            // Cross-scene migration of a multi-link subtree under a registered articulation root in a local
            // physics scene must not rematch the lower link to the grandparent while its parent migrates.
            var localScene = UnityEngine.SceneManagement.SceneManager.CreateScene(
                "art-migrate-local", new UnityEngine.SceneManagement.CreateSceneParameters(UnityEngine.SceneManagement.LocalPhysicsMode.Physics3D));
            try
            {
                var localRoot = new GameObject("local-root");
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(localRoot, localScene);
                localRoot.transform.position = Vector3.right * 10f;
                localRoot.AddComponent<ArticulationBody>().immovable = true;

                var migParent = Make("mig-parent", Vector3.right * 2f);
                migParent.AddComponent<ArticulationBody>();
                var migLeaf = Make("mig-leaf", Vector3.right * 5f);
                migLeaf.transform.SetParent(migParent.transform, true);
                var migLeafBody = migLeaf.AddComponent<ArticulationBody>();
                var expectedLeafAnchor = migLeafBody.parentAnchorPosition;

                migParent.transform.SetParent(localRoot.transform, true);
                Physics.SyncTransforms();

                Assert.Equal(expectedLeafAnchor.x, migLeafBody.parentAnchorPosition.x, 4);
                Assert.Equal(expectedLeafAnchor.y, migLeafBody.parentAnchorPosition.y, 4);
                Assert.Equal(expectedLeafAnchor.z, migLeafBody.parentAnchorPosition.z, 4);
            }
            finally
            {
                UnityEngine.SceneManagement.SceneManager.UnloadSceneAsync(localScene);
            }
        }

        GameObject Ground(string name = "ground", float y = 0f)
        {
            var go = Make(name, new Vector3(0f, y, 0f));
            go.AddComponent<BoxCollider>().size = new Vector3(20f, 1f, 20f);
            return go;
        }

        GameObject Ball(string name, Vector3 position, float radius = 0.5f)
        {
            var go = Make(name, position);
            go.AddComponent<SphereCollider>().radius = radius;
            go.AddComponent<Rigidbody>();
            return go;
        }

        [Fact]
        public void ABallFallsAndRestsOnTheGround()
        {
            Ground();
            var ball = Ball("ball", new Vector3(0f, 3f, 0f));
            var recorder = ball.AddComponent<ContactRecorder3D>();
            Run(150);
            // The ground's top is at 0.5; the ball's center rests a radius above it.
            Assert.InRange(ball.transform.position.y, 0.95f, 1.05f);
            Assert.True(ball.GetComponent<Rigidbody>().linearVelocity.magnitude < 0.05f);
            Assert.Equal("CollisionEnter:ground", recorder.log[0]);
            var contact = recorder.collisions[0].GetContact(0);
            // Seen from the ball, the normal points from the ground towards it.
            Assert.True(contact.normal.y > 0.9f, $"normal {contact.normal}");
            Assert.True(recorder.collisions[0].relativeVelocity.y > 1f, $"relative velocity {recorder.collisions[0].relativeVelocity}");
            Assert.Same(ball.GetComponent<SphereCollider>(), contact.thisCollider);
        }

        [Fact]
        public void TriggersReportEnterAndExitWithoutStoppingBodies()
        {
            var zone = Make("zone", new Vector3(0f, 2f, 0f));
            var box = zone.AddComponent<BoxCollider>();
            box.isTrigger = true;
            var ball = Ball("ball", new Vector3(0f, 5f, 0f), 0.25f);
            var recorder = ball.AddComponent<ContactRecorder3D>();
            Run(80);
            Assert.Contains("TriggerEnter:zone", recorder.log);
            Assert.Contains("TriggerExit:zone", recorder.log);
            Assert.True(ball.transform.position.y < 0f);
        }

        [Fact]
        public void StaticTriggersIgnoreStaticColliders()
        {
            var zone = Make("zone", Vector3.zero);
            zone.AddComponent<BoxCollider>().isTrigger = true;
            var wall = Make("wall", Vector3.zero);
            wall.AddComponent<BoxCollider>();
            var recorder = zone.AddComponent<ContactRecorder3D>();
            Run(3);
            Assert.Empty(recorder.log);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SleepingTriggersStayOnEnterAndEveryOverlappingSimulation(bool otherKinematic)
        {
            var zone = Make("zone", Vector3.zero);
            zone.AddComponent<BoxCollider>().isTrigger = true;
            zone.AddComponent<Rigidbody>().isKinematic = true;
            var other = Make("other", new Vector3(0.8f, 0f, 0f));
            other.AddComponent<BoxCollider>();
            if (otherKinematic) other.AddComponent<Rigidbody>().isKinematic = true;
            var a = zone.AddComponent<TriggerStepRecorder3D>();
            var b = other.AddComponent<TriggerStepRecorder3D>();
            Physics.SyncTransforms();
            Physics.Simulate(Dt);
            Assert.Equal(new[] { "Enter", "Stay" }, a.log);
            Assert.Equal(a.log, b.log);
            a.log.Clear(); b.log.Clear();
            Run(7);
            Assert.Equal(new[] { "Stay", "Stay", "Stay", "Stay", "Stay", "Stay", "Stay" }, a.log);
            Assert.Equal(a.log, b.log);
            a.log.Clear(); b.log.Clear();
            zone.transform.position = new Vector3(-3f, 0f, 0f);
            Physics.SyncTransforms();
            Physics.Simulate(Dt);
            Assert.Equal(new[] { "Exit" }, a.log);
            Assert.Equal(a.log, b.log);
            a.log.Clear(); b.log.Clear();
            zone.transform.position = Vector3.zero;
            Physics.SyncTransforms();
            Physics.Simulate(Dt);
            Assert.Equal(new[] { "Enter", "Stay" }, a.log);
            Assert.Equal(a.log, b.log);
        }

        [Fact]
        public void DisablingATriggerDuringEnterRetainsThatSimulationsStay()
        {
            var zone = Make("zone", Vector3.zero);
            zone.AddComponent<BoxCollider>().isTrigger = true;
            zone.AddComponent<Rigidbody>().isKinematic = true;
            var other = Make("other", new Vector3(0.8f, 0f, 0f));
            other.AddComponent<BoxCollider>();
            var a = zone.AddComponent<TriggerStepRecorder3D>();
            var b = other.AddComponent<TriggerStepRecorder3D>();
            a.disableOnEnter = true;
            Physics.SyncTransforms();
            Physics.Simulate(Dt);
            Assert.Equal(new[] { "Enter", "Stay" }, a.log);
            Assert.Equal(a.log, b.log);
            a.log.Clear(); b.log.Clear();
            Run(3);
            Assert.Empty(a.log);
            Assert.Empty(b.log);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public void KinematicSettersApplyEverySleepWakeTransitionImmediately(int lifetime)
        {
            var go = Make("body", Vector3.zero);
            if (lifetime == 1) go.SetActive(false);
            go.AddComponent<BoxCollider>();
            var rb = go.AddComponent<Rigidbody>();
            rb.useGravity = false;
            if (lifetime == 1) go.SetActive(true);
            if (lifetime == 2)
            {
                var clone = Object.Instantiate(go); m_Made.Add(clone);
                go.SetActive(false); rb = clone.GetComponent<Rigidbody>();
            }
            Physics.SyncTransforms();
            rb.linearVelocity = new Vector3(1f, 2f, 3f);
            rb.angularVelocity = new Vector3(0.4f, 0.5f, 0.6f);
            rb.isKinematic = true;
            Assert.Equal(Vector3.zero, rb.linearVelocity);
            Assert.Equal(Vector3.zero, rb.angularVelocity);
            Assert.True(rb.IsSleeping());
            rb.isKinematic = false;
            Assert.Equal(Vector3.zero, rb.linearVelocity);
            Assert.Equal(Vector3.zero, rb.angularVelocity);
            Assert.False(rb.IsSleeping());
            rb.linearVelocity = new Vector3(3f, 2f, 1f);
            rb.angularVelocity = new Vector3(0.6f, 0.5f, 0.4f);
            rb.isKinematic = true;
            rb.isKinematic = false;
            Assert.Equal(Vector3.zero, rb.linearVelocity);
            Assert.Equal(Vector3.zero, rb.angularVelocity);
            Assert.False(rb.IsSleeping());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ActivatedKinematicBodiesSettleWithoutDisplacement(bool clone)
        {
            var position = new Vector3(3f, 4f, 5f);
            var go = Make("kinematic", position);
            if (!clone) go.SetActive(false);
            go.AddComponent<BoxCollider>().isTrigger = true;
            var rb = go.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            if (clone)
            {
                var copy = Object.Instantiate(go); m_Made.Add(copy);
                go.SetActive(false); rb = copy.GetComponent<Rigidbody>();
            }
            else go.SetActive(true);
            Physics.SyncTransforms();
            Assert.False(rb.IsSleeping());
            for (int step = 0; step < 3; step++)
            {
                Physics.Simulate(Dt);
                Assert.Equal(position, rb.position);
                Assert.Equal(Vector3.zero, rb.linearVelocity);
                Assert.Equal(Vector3.zero, rb.angularVelocity);
                Assert.Equal(step == 2, rb.IsSleeping());
            }
        }

        // Native KinematicSleep.cs records both immediate state and twenty settling steps.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void KinematicMoveWakesImmediatelyAndMergesPositionAndRotation(bool rotationFirst)
        {
            var go = Make("kinematic", Vector3.zero);
            go.AddComponent<BoxCollider>();
            var rb = go.AddComponent<Rigidbody>(); rb.isKinematic = true;
            Run(20);
            Assert.True(rb.IsSleeping());
            var target = new Vector3(2f, 0f, 0f);
            var turn = new Quaternion(0f, 1f, 0f, 0f);
            if (rotationFirst) { rb.MoveRotation(turn); rb.MovePosition(target); }
            else { rb.MovePosition(target); rb.MoveRotation(turn); }
            Assert.False(rb.IsSleeping());
            Assert.Equal(Vector3.zero, rb.position);
            Assert.Equal(Quaternion.identity, rb.rotation);
            Physics.SyncTransforms();
            Assert.Equal(Vector3.zero, rb.position);
            for (int step = 0; step < 20; step++)
            {
                Physics.Simulate(Dt);
                Assert.Equal(target, rb.position);
                Assert.Equal(turn, rb.rotation);
                Assert.Equal(step >= 2, rb.IsSleeping());
            }
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public void KinematicTeleportsWakeAndReplaceOnlyTheirTargetComponents(int setter)
        {
            var go = Make("kinematic", Vector3.zero);
            go.AddComponent<BoxCollider>();
            var rb = go.AddComponent<Rigidbody>(); rb.isKinematic = true;
            Run(20);
            var target = new Vector3(2f, 0f, 0f);
            var teleport = new Vector3(4f, 0f, 0f);
            var turn = new Quaternion(0f, 1f, 0f, 0f);
            rb.Move(target, turn);
            if (setter == 0) { go.transform.position = teleport; Physics.SyncTransforms(); }
            else if (setter == 1) rb.position = teleport;
            else rb.rotation = turn;
            Assert.False(rb.IsSleeping());
            for (int step = 0; step < 20; step++)
            {
                Physics.Simulate(Dt);
                Assert.Equal(setter == 2 ? target : teleport, rb.position);
                Assert.Equal(setter == 0 ? Quaternion.identity : turn, rb.rotation);
                Assert.Equal(step >= 2, rb.IsSleeping());
            }
        }

        [Fact]
        public void KinematicSameTransformAndRepeatedSyncDoNotWakeButBodyAssignmentDoes()
        {
            var go = Make("kinematic", Vector3.zero);
            go.AddComponent<BoxCollider>();
            var rb = go.AddComponent<Rigidbody>(); rb.isKinematic = true;
            Run(20);
            go.transform.position = go.transform.position;
            Physics.SyncTransforms(); Physics.SyncTransforms();
            Assert.True(rb.IsSleeping());
            rb.position = rb.position;
            Assert.False(rb.IsSleeping());
            for (int step = 0; step < 20; step++)
            {
                Physics.Simulate(Dt);
                Assert.Equal(Vector3.zero, rb.position);
                Assert.Equal(Vector3.zero, rb.linearVelocity);
                Assert.Equal(step >= 2, rb.IsSleeping());
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void DynamicMoveTeleportsAndWakesBeforeSimulation(bool sleeping)
        {
            var go = Make("dynamic", Vector3.zero);
            go.AddComponent<BoxCollider>();
            var rb = go.AddComponent<Rigidbody>(); rb.useGravity = false;
            Run(20);
            if (sleeping) rb.Sleep(); else rb.WakeUp();
            var target = new Vector3(2f, 0f, 0f);
            rb.MovePosition(target);
            Assert.False(rb.IsSleeping());
            Assert.Equal(target, rb.position);
            Physics.Simulate(Dt);
            Assert.Equal(target, rb.position);
        }

        [Fact]
        public void DynamicMoveThenSleepKeepsTheTransformUnpublished()
        {
            var go = Make("dynamic", Vector3.zero);
            go.AddComponent<BoxCollider>();
            var rb = go.AddComponent<Rigidbody>(); rb.useGravity = false;
            Run(20);
            var target = new Vector3(2f, 0f, 0f);
            rb.MovePosition(target); rb.Sleep();
            for (int step = 0; step < 20; step++)
            {
                Physics.Simulate(Dt);
                Assert.True(rb.IsSleeping());
                Assert.Equal(target, rb.position);
                Assert.Equal(Vector3.zero, go.transform.position);
            }
        }

        [Fact]
        public void TriggerConversionsKeepBothMessageKindsAndTriggerPairsReenter()
        {
            var a = Make("a", Vector3.zero); var b = Make("b", new Vector3(0.8f, 0f, 0f));
            var ac = a.AddComponent<BoxCollider>(); var bc = b.AddComponent<BoxCollider>();
            foreach (var go in new[] { a, b })
            {
                var rb = go.AddComponent<Rigidbody>();
                rb.useGravity = false; rb.constraints = RigidbodyConstraints.FreezeAll; rb.sleepThreshold = 0f;
            }
            var ar = a.AddComponent<ContactPhaseRecorder3D>(); var br = b.AddComponent<ContactPhaseRecorder3D>();
            void Step(params string[] expected)
            {
                ar.log.Clear(); br.log.Clear(); Physics.SyncTransforms(); Physics.Simulate(Dt);
                Assert.Equal(expected, ar.log); Assert.Equal(expected, br.log);
            }
            Step("CE");
            ac.isTrigger = true; Step("TE", "TS", "CX");
            bc.isTrigger = true; Step("TS");
            ac.isTrigger = false; Step("TS");
            ac.isTrigger = true; bc.isTrigger = false; Step("TS");
            bc.isTrigger = true; Step("TS");
            b.transform.position = new Vector3(3f, 0f, 0f); Step("TX");
            b.transform.position = new Vector3(0.8f, 0f, 0f); Step("TE", "TS");
            ac.isTrigger = false; bc.isTrigger = false; Step("TX", "CE");
            Physics.IgnoreCollision(ac, bc, true); Step("CX");
            Physics.IgnoreCollision(ac, bc, false); Step("CE");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void IgnoredTriggerPairsSurviveColliderAndGameObjectDeactivation(bool wholeObject)
        {
            var a = Make("a", Vector3.zero); var b = Make("b", new Vector3(0.8f, 0f, 0f));
            var ac = a.AddComponent<BoxCollider>(); var bc = b.AddComponent<BoxCollider>();
            ac.isTrigger = true;
            foreach (var go in new[] { a, b })
            {
                var rb = go.AddComponent<Rigidbody>();
                rb.useGravity = false; rb.constraints = RigidbodyConstraints.FreezeAll;
            }
            var ar = a.AddComponent<TriggerStepRecorder3D>(); var br = b.AddComponent<TriggerStepRecorder3D>();
            Physics.SyncTransforms(); Physics.IgnoreCollision(ac, bc, true);
            Physics.Simulate(Dt);
            Assert.Empty(ar.log); Assert.Empty(br.log);
            if (wholeObject) a.SetActive(false); else ac.enabled = false;
            Assert.True(Physics.GetIgnoreCollision(ac, bc));
            if (wholeObject) a.SetActive(true); else ac.enabled = true;
            Assert.True(Physics.GetIgnoreCollision(ac, bc));
            Physics.Simulate(Dt);
            Assert.Empty(ar.log); Assert.Empty(br.log);
            Physics.IgnoreCollision(ac, bc, false); Physics.Simulate(Dt);
            Assert.Equal(new[] { "Enter", "Stay" }, ar.log);
            Assert.Equal(ar.log, br.log);
        }

        // InactiveCommandSequences.cs has two independent, identical Native captures.
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void InactivePoseSettersStaySeparateFromTransformAndAreDiscardedOnActivation(bool kinematic, bool previouslyActive)
        {
            var start = new Vector3(3f, 4f, 5f);
            var initial = new Quaternion(1f, 0f, 0f, 0f);
            var go = Make("inactive", start); go.SetActive(false);
            go.transform.rotation = initial;
            go.AddComponent<BoxCollider>();
            var rb = go.AddComponent<Rigidbody>(); rb.useGravity = false; rb.isKinematic = kinematic;
            if (previouslyActive)
            {
                go.SetActive(true); Physics.SyncTransforms(); Run(20); go.SetActive(false);
            }
            var target = new Vector3(7f, 8f, 9f);
            var turn = new Quaternion(0f, 0f, 1f, 0f);
            rb.position = target; rb.rotation = turn;
            rb.MovePosition(Vector3.zero); rb.MoveRotation(Quaternion.identity); rb.Move(Vector3.one, Quaternion.identity);
            rb.PublishTransform(); rb.WakeUp(); rb.Sleep(); Physics.SyncTransforms();
            Assert.True(rb.IsSleeping());
            Assert.Equal(target, rb.position); Assert.Equal(turn, rb.rotation);
            Assert.Equal(start, go.transform.position); Assert.Equal(initial, go.transform.rotation);
            go.transform.position = Vector3.one;
            Physics.SyncTransforms();
            Assert.Equal(target, rb.position);
            go.SetActive(true);
            Assert.Equal(Vector3.one, rb.position); Assert.Equal(initial, rb.rotation);
            Assert.False(rb.IsSleeping());
            Run(20);
            Assert.Equal(Vector3.one, rb.position); Assert.Equal(initial, rb.rotation);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void InactiveTransformEditsRetainThePoseAtAttachment(bool kinematic)
        {
            var go = Make("inactive", Vector3.zero); go.SetActive(false);
            var rb = go.AddComponent<Rigidbody>(); rb.useGravity = false; rb.isKinematic = kinematic;
            go.transform.SetPositionAndRotation(new Vector3(3f, 4f, 5f), new Quaternion(1f, 0f, 0f, 0f));
            Physics.SyncTransforms();
            Assert.Equal(Vector3.zero, rb.position); Assert.Equal(Quaternion.identity, rb.rotation);
            go.SetActive(true);
            Assert.Equal(go.transform.position, rb.position); Assert.Equal(go.transform.rotation, rb.rotation);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void InactiveDynamicVelocitySurvivesButCloneMotionStartsAtZero(bool sleeping)
        {
            var go = Make("source", new Vector3(3f, 4f, 5f));
            go.AddComponent<BoxCollider>();
            var rb = go.AddComponent<Rigidbody>(); rb.useGravity = false; rb.linearDamping = 0f;
            rb.linearVelocity = Vector3.right; Run(1);
            if (sleeping) rb.Sleep();
            go.SetActive(false);
            var expected = sleeping ? Vector3.zero : Vector3.right;
            Assert.Equal(expected, rb.linearVelocity);
            var clone = Object.Instantiate(go); m_Made.Add(clone);
            Assert.Equal(Vector3.zero, clone.GetComponent<Rigidbody>().linearVelocity);
            rb.linearVelocity = new Vector3(1f, 2f, 3f); rb.angularVelocity = Vector3.up;
            rb.Sleep(); rb.WakeUp();
            Assert.True(rb.IsSleeping());
            Assert.Equal(new Vector3(1f, 2f, 3f), rb.linearVelocity); Assert.Equal(Vector3.up, rb.angularVelocity);
            go.SetActive(true);
            Assert.Equal(new Vector3(1f, 2f, 3f), rb.linearVelocity); Assert.Equal(Vector3.up, rb.angularVelocity);
        }

        [Fact]
        public void InactiveKinematicVelocityWritesAreIgnored()
        {
            var go = Make("inactive", Vector3.zero); go.SetActive(false);
            var rb = go.AddComponent<Rigidbody>(); rb.isKinematic = true;
            rb.linearVelocity = Vector3.one; rb.angularVelocity = Vector3.up;
            Assert.Equal(Vector3.zero, rb.linearVelocity); Assert.Equal(Vector3.zero, rb.angularVelocity);
            go.SetActive(true);
            Assert.Equal(Vector3.zero, rb.linearVelocity); Assert.Equal(Vector3.zero, rb.angularVelocity);
        }

        [Fact]
        public void SerializedRigidbodyCanPrecedeItsTransformDocument()
        {
            const string yaml = """
                %YAML 1.1
                %TAG !u! tag:unity3d.com,2011:
                --- !u!1 &1
                GameObject:
                  m_Name: imported-inactive
                  m_IsActive: 0
                  m_Component:
                  - component: {fileID: 2}
                  - component: {fileID: 3}
                --- !u!54 &3
                Rigidbody:
                  m_GameObject: {fileID: 1}
                  m_UseGravity: 0
                --- !u!4 &2
                Transform:
                  m_GameObject: {fileID: 1}
                  m_LocalPosition: {x: 3, y: 4, z: 5}
                  m_LocalRotation: {x: 1, y: 0, z: 0, w: 0}
                  m_LocalScale: {x: 1, y: 1, z: 1}
                """;
            var file = Unbound.Runtime.ObjectGraphBuilder.Build(Unbound.Tests.UnityYaml.Parse(yaml),
                "inactive.unity", null, Unbound.Runtime.ObjectGraphBuilder.Kind.Scene, null);
            var go = (GameObject)file.Objects[1]; m_Made.Add(go);
            var rb = Assert.IsType<Rigidbody>(file.Objects[3]);
            Assert.Same(rb, go.GetComponent<Rigidbody>());
            Assert.Equal(go.transform.position, rb.position);
            Assert.Equal(go.transform.rotation, rb.rotation);
            go.SetActive(true);
            Assert.Equal(go.transform.position, rb.position);
        }

        [Theory]
        [InlineData(false, false, false, false)]
        [InlineData(false, false, false, true)]
        [InlineData(false, false, true, false)]
        [InlineData(false, false, true, true)]
        [InlineData(false, true, false, false)]
        [InlineData(false, true, false, true)]
        [InlineData(false, true, true, false)]
        [InlineData(false, true, true, true)]
        [InlineData(true, false, false, false)]
        [InlineData(true, false, false, true)]
        [InlineData(true, false, true, false)]
        [InlineData(true, false, true, true)]
        [InlineData(true, true, false, false)]
        [InlineData(true, true, false, true)]
        [InlineData(true, true, true, false)]
        [InlineData(true, true, true, true)]
        public void SerializedInactiveBodySnapshotsCompletedHierarchyBeforeCallerEdits(
            bool transformFirst, bool prefab, bool parented, bool editBeforeRead)
        {
            // inactive3dloading: four independent Native captures agree on all 4656 records.
            const string owner = """
                --- !u!1 &1
                GameObject:
                  m_Name: imported-inactive
                  m_IsActive: 0
                  m_Component:
                  - component: {fileID: 2}
                  - component: {fileID: 3}
                """;
            const string rigidbody = """
                --- !u!54 &3
                Rigidbody:
                  m_GameObject: {fileID: 1}
                  m_UseGravity: 1
                  m_Mass: 2
                  m_AngularDrag: 0.05
                """;
            string transform = """
                --- !u!4 &2
                Transform:
                  m_GameObject: {fileID: 1}
                  m_LocalPosition: {x: 3, y: 4, z: 5}
                  m_LocalRotation: {x: 1, y: 0, z: 0, w: 0}
                  m_LocalScale: {x: 1, y: 1, z: 1}
                  m_Father: {fileID: PARENT}
                """.Replace("PARENT", parented ? "5" : "0");
            const string parent = """
                --- !u!1 &4
                GameObject:
                  m_Name: imported-parent
                  m_IsActive: 1
                  m_Component:
                  - component: {fileID: 5}
                --- !u!4 &5
                Transform:
                  m_GameObject: {fileID: 4}
                  m_LocalPosition: {x: 10, y: 20, z: 30}
                  m_LocalRotation: {x: 0, y: 1, z: 0, w: 0}
                  m_LocalScale: {x: 1, y: 1, z: 1}
                  m_Children:
                  - {fileID: 2}
                """;
            string yaml = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n" + owner + "\n" +
                (transformFirst ? transform + "\n" + rigidbody : rigidbody + "\n" + transform) +
                (parented ? "\n" + parent : "");
            var kind = prefab ? Unbound.Runtime.ObjectGraphBuilder.Kind.PrefabAsset : Unbound.Runtime.ObjectGraphBuilder.Kind.Scene;
            var file = Unbound.Runtime.ObjectGraphBuilder.Build(Unbound.Tests.UnityYaml.Parse(yaml),
                prefab ? "inactive.prefab" : "inactive.unity", null, kind, null);
            var go = (GameObject)file.Objects[1];
            m_Made.Add(parented ? (GameObject)file.Objects[4] : go);
            var rb = (Rigidbody)file.Objects[3];
            var initialPosition = parented ? new Vector3(7, 24, 25) : new Vector3(3, 4, 5);
            var initialRotation = parented ? new Quaternion(0, 0, -1, 0) : new Quaternion(1, 0, 0, 0);
            Assert.Equal(initialPosition, go.transform.position);
            Assert.Equal(initialRotation, go.transform.rotation);
            if (editBeforeRead)
            {
                go.transform.SetPositionAndRotation(new Vector3(31, 32, 33), new Quaternion(0, 0, 1, 0));
                Physics.SyncTransforms();
            }
            Assert.Equal(initialPosition, rb.position); Assert.Equal(initialRotation, rb.rotation);
            Assert.Equal(Vector3.zero, rb.linearVelocity); Assert.Equal(Vector3.zero, rb.angularVelocity);
            Assert.True(rb.IsSleeping()); Assert.False(rb.isKinematic); Assert.True(rb.useGravity);
            Assert.Equal(2f, rb.mass);
            rb.position = new Vector3(41, 42, 43); rb.rotation = new Quaternion(0, 1, 0, 0);
            Physics.SyncTransforms();
            Assert.Equal(new Vector3(41, 42, 43), rb.position);
            Assert.Equal(new Quaternion(0, 1, 0, 0), rb.rotation);
            go.SetActive(true);
            if (prefab) Assert.Equal(new Vector3(41, 42, 43), rb.position);
            else Assert.Equal(go.transform.position, rb.position);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void DeactivationRetainsDynamicMotionButDiscardsKinematicTargetVelocity(bool kinematic)
        {
            // LoadingProbe deactivated/motion: Native agrees in both YAML orders and repeats.
            var go = Make("moving", new Vector3(31, 32, 33));
            var rb = go.AddComponent<Rigidbody>(); rb.useGravity = false; rb.isKinematic = kinematic;
            rb.MovePosition(new Vector3(51, 52, 53)); rb.MoveRotation(new Quaternion(1, 0, 0, 0));
            rb.PublishTransform(); Run(1);
            if (kinematic) Assert.NotEqual(Vector3.zero, rb.linearVelocity);
            var position = rb.position; var rotation = rb.rotation;
            rb.linearVelocity = new Vector3(1, 2, 3); rb.angularVelocity = Vector3.up;
            go.SetActive(false);
            go.transform.SetPositionAndRotation(new Vector3(31, 32, 33), new Quaternion(0, 0, 1, 0));
            Physics.SyncTransforms();
            Assert.Equal(position, rb.position); Assert.Equal(rotation, rb.rotation);
            Assert.Equal(kinematic ? Vector3.zero : new Vector3(1, 2, 3), rb.linearVelocity);
            Assert.Equal(kinematic ? Vector3.zero : Vector3.up, rb.angularVelocity);
            Assert.True(rb.IsSleeping());
        }

        [Theory]
        [InlineData(false, 0)]
        [InlineData(false, 1)]
        [InlineData(false, 2)]
        [InlineData(false, 3)]
        [InlineData(true, 0)]
        [InlineData(true, 1)]
        [InlineData(true, 2)]
        [InlineData(true, 3)]
        public void ClonedBodiesCaptureTheirCompletedPlacementAndStartWithoutMotion(bool active, int placement)
        {
            // InactiveClonePlacement.cs: two agreeing Native recordings, 160 records.
            var parent = Make("source-parent", new Vector3(10, 20, 30));
            parent.transform.rotation = new Quaternion(0, 1, 0, 0);
            var target = Make("target-parent", new Vector3(-7, 8, 9));
            target.transform.rotation = new Quaternion(0, 0, 1, 0);
            var source = Make("source", Vector3.zero); source.SetActive(false);
            source.transform.SetParent(parent.transform, false);
            source.transform.localPosition = new Vector3(3, 4, 5);
            source.transform.localRotation = new Quaternion(1, 0, 0, 0);
            var body = source.AddComponent<Rigidbody>(); body.useGravity = false;
            if (active) source.SetActive(true);
            body.linearVelocity = Vector3.right; body.angularVelocity = Vector3.up;

            GameObject clone;
            Vector3 expectedPosition;
            Quaternion expectedRotation;
            if (placement == 0)
            {
                clone = Object.Instantiate(source);
                expectedPosition = new Vector3(3, 4, 5); expectedRotation = new Quaternion(1, 0, 0, 0);
            }
            else if (placement == 1)
            {
                clone = Object.Instantiate(source, new Vector3(21, 22, 23), new Quaternion(0, 0, 1, 0));
                expectedPosition = new Vector3(21, 22, 23); expectedRotation = new Quaternion(0, 0, 1, 0);
            }
            else
            {
                clone = Object.Instantiate(source, target.transform, placement == 2);
                expectedPosition = placement == 2 ? new Vector3(7, 24, 25) : new Vector3(-10, 4, 14);
                expectedRotation = placement == 2 ? new Quaternion(0, 0, -1, 0) : new Quaternion(0, 1, 0, 0);
            }
            m_Made.Add(clone);
            var clonedBody = clone.GetComponent<Rigidbody>();
            Assert.Equal(expectedPosition, clone.transform.position);
            Assert.Equal(expectedRotation, clone.transform.rotation);
            Assert.Equal(expectedPosition, clonedBody.position);
            Assert.Equal(expectedRotation, clonedBody.rotation);
            Assert.Equal(Vector3.zero, clonedBody.linearVelocity);
            Assert.Equal(Vector3.zero, clonedBody.angularVelocity);
            clone.SetActive(true); Physics.Simulate(Dt);
            Assert.Equal(expectedPosition, clonedBody.position);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(1)]
        [InlineData(2)]
        public void UnparentedClonesUseLocalPoseWithEitherNullParentFlag(int overload)
        {
            // TransformClonePlacement.cs verifies this without a physics component as well.
            var parent = Make("parent", new Vector3(10, 20, 30));
            parent.transform.rotation = new Quaternion(0, 1, 0, 0);
            var source = Make("source", Vector3.zero);
            source.transform.SetParent(parent.transform, false);
            source.transform.localPosition = new Vector3(3, 4, 5);
            source.transform.localRotation = new Quaternion(1, 0, 0, 0);
            var clone = overload == 0 ? Object.Instantiate(source) : Object.Instantiate(source, (Transform)null, overload == 2);
            m_Made.Add(clone);
            Assert.Null(clone.transform.parent);
            Assert.Equal(new Vector3(3, 4, 5), clone.transform.position);
            Assert.Equal(new Quaternion(1, 0, 0, 0), clone.transform.rotation);
        }

        [Fact]
        public void RaycastsHitTheNearestColliderOnTheirLayers()
        {
            var near = Make("near", new Vector3(0f, 0f, 5f));
            near.AddComponent<BoxCollider>();
            near.layer = 8;
            var far = Make("far", new Vector3(0f, 0f, 10f));
            far.AddComponent<BoxCollider>();

            Assert.True(Physics.Raycast(Vector3.zero, Vector3.forward, out var hit, 100f));
            Assert.Equal("near", hit.collider.name);
            Assert.Equal(4.5f, hit.distance, 3);
            Assert.Equal(new Vector3(0f, 0f, 4.5f), hit.point);
            Assert.True(hit.normal.z < -0.99f);
            Assert.Same(near.transform, hit.transform);

            Assert.True(Physics.Raycast(Vector3.zero, Vector3.forward, out hit, 100f, ~(1 << 8)));
            Assert.Equal("far", hit.collider.name);
            Assert.False(Physics.Raycast(Vector3.zero, Vector3.forward, 4f));
            Assert.Equal(2, Physics.RaycastAll(Vector3.zero, Vector3.forward, 100f).Length);
            var buffer = new RaycastHit[1];
            Assert.Equal(1, Physics.RaycastNonAlloc(new Ray(Vector3.zero, Vector3.forward), buffer, 100f));
        }

        [Fact]
        public void QueriesHitTriggersAsAsked()
        {
            var zone = Make("zone", new Vector3(0f, 0f, 3f));
            zone.AddComponent<BoxCollider>().isTrigger = true;
            Assert.True(Physics.Raycast(Vector3.zero, Vector3.forward, 10f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Collide));
            Assert.False(Physics.Raycast(Vector3.zero, Vector3.forward, 10f, Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore));
            Physics.queriesHitTriggers = false;
            Assert.False(Physics.Raycast(Vector3.zero, Vector3.forward, 10f));
        }

        // The query-only Native control in particletrigger measures the creation pose until
        // explicit synchronization, including when isTrigger rebuilds the sphere's shape.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ShapePropertyChangesDoNotSynchronizePendingTransformMoves(bool changeTrigger)
        {
            Physics.autoSyncTransforms = false;
            var go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            m_Made.Add(go);
            var collider = go.GetComponent<SphereCollider>();
            var moved = new Vector3(0f, 0f, 2.5f);
            go.transform.position = moved;
            if (changeTrigger) collider.isTrigger = true;

            Assert.Equal(Vector3.zero, collider.bounds.center);
            Assert.Contains(collider, Physics.OverlapSphere(Vector3.zero, 0.1f));
            Assert.DoesNotContain(collider, Physics.OverlapSphere(moved, 0.1f));

            Physics.SyncTransforms();
            Assert.Equal(moved, collider.bounds.center);
            Assert.DoesNotContain(collider, Physics.OverlapSphere(Vector3.zero, 0.1f));
            Assert.Contains(collider, Physics.OverlapSphere(moved, 0.1f));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ShapeRebuildsSeparateContactPropertiesFromGeometryTransforms(bool attached)
        {
            Physics.autoSyncTransforms = false;
            var parent = Make("parent", Vector3.zero);
            if (attached) parent.AddComponent<Rigidbody>().isKinematic = true;
            var child = Make("child", Vector3.zero);
            child.transform.SetParent(parent.transform, false);
            child.transform.localPosition = Vector3.right;
            var sphere = child.AddComponent<SphereCollider>();
            Physics.SyncTransforms();
            parent.transform.position = new Vector3(0f, 0f, 2.5f);
            child.transform.localPosition = Vector3.right * 2f;
            child.transform.localScale = Vector3.one * 2f;
            sphere.isTrigger = true;
            Assert.Equal(Vector3.right, sphere.bounds.center);
            Assert.Equal(Vector3.one, sphere.bounds.size);

            sphere.radius = 0.75f;
            sphere.center = Vector3.right * 0.25f;
            Assert.Equal(new Vector3(2.5f, 0f, attached ? 0f : 2.5f), sphere.bounds.center);
            Assert.Equal(Vector3.one * 3f, sphere.bounds.size);
            Physics.SyncTransforms();
            Assert.Equal(new Vector3(2.5f, 0f, 2.5f), sphere.bounds.center);
            Assert.Equal(Vector3.one * 3f, sphere.bounds.size);
        }

        [Fact]
        public void ShapeQueriesFindOverlapsAndCasts()
        {
            var box = Make("box", new Vector3(3f, 0f, 0f));
            box.AddComponent<BoxCollider>();
            var sphere = Make("sphere", new Vector3(-3f, 0f, 0f));
            sphere.AddComponent<SphereCollider>();

            var found = Physics.OverlapSphere(new Vector3(2.2f, 0f, 0f), 0.5f);
            Assert.Single(found);
            Assert.Equal("box", found[0].name);
            Assert.Empty(Physics.OverlapSphere(Vector3.zero, 1f));
            Assert.True(Physics.CheckBox(new Vector3(-3f, 0f, 0f), Vector3.one * 0.1f));

            Assert.True(Physics.SphereCast(Vector3.zero, 0.5f, Vector3.right, out var hit, 10f));
            Assert.Equal("box", hit.collider.name);
            // Box3D's casts stop within its linear slop (5 mm) of the surface.
            Assert.InRange(hit.distance, 1.99f, 2.01f);
            Assert.True(Physics.BoxCast(Vector3.zero, Vector3.one * 0.25f, Vector3.left, out hit, Quaternion.identity, 10f));
            Assert.Equal("sphere", hit.collider.name);
            Assert.InRange(hit.distance, 2.24f, 2.26f);
            Assert.True(Physics.CapsuleCast(new Vector3(0f, -0.5f, 0f), new Vector3(0f, 0.5f, 0f), 0.25f, Vector3.right, 10f));
        }

        [Fact]
        public void IgnoredPairsPassThroughEachOther()
        {
            var ground = Ground();
            var ball = Ball("ball", new Vector3(0f, 2f, 0f));
            Physics.IgnoreCollision(ball.GetComponent<Collider>(), ground.GetComponent<Collider>());
            Assert.True(Physics.GetIgnoreCollision(ground.GetComponent<Collider>(), ball.GetComponent<Collider>()));
            Run(60);
            Assert.True(ball.transform.position.y < -1f);
        }

        [Fact]
        public void LayersThatIgnoreEachOtherDoNotCollide()
        {
            var ground = Ground();
            ground.layer = 9;
            var ball = Ball("ball", new Vector3(0f, 2f, 0f));
            ball.layer = 10;
            Physics.IgnoreLayerCollision(9, 10);
            Run(60);
            Assert.True(ball.transform.position.y < -1f);
        }

        // Collider.layerOverridePriority (6000.0 Scripting API): when two colliders disagree, the
        // one with include/exclude layers decides, or of two such the higher priority; equal
        // priorities create no contact. Cases from the layeroverrides3d Editor capture.

        /// <summary>A ball on layer 10 above ground on layer 9; true if it is still above the ground.</summary>
        bool Lands(Action<Collider, Rigidbody, Collider> setup, bool matrixCollides = true)
        {
            var ground = Ground();
            ground.layer = 9;
            var ball = Ball("ball", new Vector3(0f, 2f, 0f));
            ball.layer = 10;
            Physics.IgnoreLayerCollision(9, 10, !matrixCollides);
            setup(ball.GetComponent<Collider>(), ball.GetComponent<Rigidbody>(), ground.GetComponent<Collider>());
            Run(60);
            bool landed = ball.transform.position.y > 0f;
            Object.DestroyImmediate(ball);
            Object.DestroyImmediate(ground);
            Physics.IgnoreLayerCollision(9, 10, false);
            return landed;
        }

        [Fact]
        public void AnIncludeOverrideWinsOverAColliderWithout()
        {
            Assert.True(Lands((ball, rb, ground) => ball.includeLayers = 1 << 9, matrixCollides: false));
            Assert.True(Lands((ball, rb, ground) => rb.includeLayers = 1 << 9, matrixCollides: false));
            Assert.False(Lands((ball, rb, ground) => ground.excludeLayers = 1 << 10));
        }

        [Fact]
        public void DisagreeingOverridesFollowTheHigherPriorityAndATieCreatesNoContact()
        {
            Assert.False(Lands((ball, rb, ground) => { ball.includeLayers = 1 << 9; ground.excludeLayers = 1 << 10; }));
            Assert.True(Lands((ball, rb, ground) => { ball.includeLayers = 1 << 9; ground.excludeLayers = 1 << 10; ball.layerOverridePriority = 1; }));
            Assert.False(Lands((ball, rb, ground) => { ball.includeLayers = 1 << 9; ground.excludeLayers = 1 << 10; ground.layerOverridePriority = 1; }));
            Assert.True(Lands((ball, rb, ground) => { ball.includeLayers = 1 << 9; ground.excludeLayers = 1 << 10; ball.layerOverridePriority = 0; ground.layerOverridePriority = -1; }));
        }

        [Fact]
        public void IncludeOrExcludeLayersThatChangeNothingStillCountAsAnOverride()
        {
            // The ball includes an unrelated layer: an override that agrees with the matrix,
            // against the ground's exclude, at equal priority.
            Assert.False(Lands((ball, rb, ground) => { ball.includeLayers = 1 << 20; ground.excludeLayers = 1 << 10; }));
            Assert.True(Lands((ball, rb, ground) => { rb.excludeLayers = 1 << 20; ball.layerOverridePriority = 1; ground.excludeLayers = 1 << 10; }));
        }

        // Unbound's choice, unmeasured: detectCollisions off keeps the body out of every contact,
        // even against a winning override on the other side.
        [Fact]
        public void ABodyThatDoesNotDetectCollisionsContactsNothingWhateverTheOverrides()
        {
            Assert.False(Lands((ball, rb, ground) => { rb.detectCollisions = false; ground.includeLayers = 1 << 10; ground.layerOverridePriority = 5; }));
        }

        [Fact]
        public void ChangingThePriorityRefiltersALiveContact()
        {
            var ground = Ground();
            ground.layer = 9;
            var ball = Ball("ball", new Vector3(0f, 1f, 0f));
            ball.layer = 10;
            var collider = ball.GetComponent<Collider>();
            collider.includeLayers = 1 << 9;
            collider.layerOverridePriority = 1;
            ground.GetComponent<Collider>().excludeLayers = 1 << 10;
            Run(30);
            Assert.True(ball.transform.position.y > 0f);
            collider.layerOverridePriority = 0;
            Run(60);
            Assert.True(ball.transform.position.y < -1f);
        }

        // Unbound's choice, unmeasured: a terrain collider's tree capsules take its layer filter,
        // also when it changes at runtime.
        [Fact]
        public void TerrainTreeShapesFollowTheirTerrainColliderFilter()
        {
            var prefab = Make("tree", new Vector3(0f, -1000f, 0f));
            var capsule = prefab.AddComponent<CapsuleCollider>();
            capsule.height = 4f;
            capsule.center = new Vector3(0f, 2f, 0f);
            prefab.SetActive(false);
            var data = new TerrainData { heightmapResolution = 33 };
            data.size = new Vector3(20f, 10f, 20f);
            data.treePrototypes = new[] { new TreePrototype { prefab = prefab } };
            data.SetTreeInstances(new[] { new TreeInstance { position = new Vector3(0.5f, 0f, 0.5f), widthScale = 1f, heightScale = 1f } }, false);
            var terrain = Make("terrain", new Vector3(-10f, 0f, -10f));
            terrain.layer = 9;
            var collider = terrain.AddComponent<TerrainCollider>();
            collider.terrainData = data;
            var ball = Ball("ball", new Vector3(0f, 6f, 0f), 0.25f);
            ball.layer = 10;
            Run(60);
            Assert.True(ball.transform.position.y > 3f);
            collider.excludeLayers = 1 << 10;
            Run(60);
            Assert.True(ball.transform.position.y < -1f);
        }

        [Fact]
        public void ControllerMovesCountATieAsAHit()
        {
            // Measured in the Editor: Move stops at a wall whose override disagrees at equal priority.
            var go = Make("controller", new Vector3(0f, 0f, 0f));
            go.layer = 9;
            var controller = go.AddComponent<CharacterController>();
            controller.includeLayers = 1 << 10;
            var wall = Make("wall", new Vector3(2f, 0f, 0f));
            wall.layer = 10;
            wall.AddComponent<BoxCollider>().size = new Vector3(1f, 4f, 1f);
            wall.GetComponent<Collider>().excludeLayers = 1 << 9;
            controller.Move(new Vector3(3f, 0f, 0f));
            Assert.True(go.transform.position.x < 2f);
            wall.GetComponent<Collider>().layerOverridePriority = 1;
            go.transform.position = Vector3.zero;
            Physics.SyncTransforms();
            controller.Move(new Vector3(3f, 0f, 0f));
            Assert.True(go.transform.position.x > 2f);
        }

        [Fact]
        public void ImpulsesChangeVelocityByTheirMass()
        {
            var ball = Ball("ball", Vector3.zero);
            var rb = ball.GetComponent<Rigidbody>();
            rb.useGravity = false;
            rb.mass = 2f;
            rb.AddForce(new Vector3(4f, 0f, 0f), ForceMode.Impulse);
            rb.AddForce(new Vector3(1f, 0f, 0f), ForceMode.VelocityChange);
            // As in Unity (PhysX), forces act at the next step: the velocity has not changed yet.
            Assert.Equal(0f, rb.linearVelocity.x, 3);
            Run(1);
            Assert.Equal(3f, rb.linearVelocity.x, 3);
            Run(49);
            Assert.InRange(ball.transform.position.x, 2.9f, 3.1f);
        }

        [Fact]
        public void KinematicBodiesFollowMovePosition()
        {
            var go = Make("platform", Vector3.zero);
            go.AddComponent<BoxCollider>();
            var rb = go.AddComponent<Rigidbody>();
            rb.isKinematic = true;
            rb.MovePosition(new Vector3(1f, 0f, 0f));
            Run(1);
            Assert.Equal(1f, go.transform.position.x, 3);
            // Gravity does not move kinematic bodies.
            Run(10);
            Assert.Equal(0f, go.transform.position.y, 3);
        }

        [Fact]
        public void ChildCollidersAttachToTheParentRigidbody()
        {
            var parent = Make("parent", new Vector3(0f, 5f, 0f));
            var rb = parent.AddComponent<Rigidbody>();
            var child = Make("child", Vector3.zero);
            child.transform.SetParent(parent.transform, false);
            child.transform.localPosition = new Vector3(1f, 0f, 0f);
            var box = child.AddComponent<BoxCollider>();
            Run(1);
            Assert.Same(rb, box.attachedRigidbody);
            // The child's box moves the center of mass off the parent's origin.
            Assert.Equal(1f, rb.centerOfMass.x, 3);
            Assert.True(parent.transform.position.y < 5f);
        }

        [Fact]
        public void FrozenAxesDoNotMove()
        {
            var ball = Ball("ball", new Vector3(0f, 5f, 0f));
            var rb = ball.GetComponent<Rigidbody>();
            rb.constraints = RigidbodyConstraints.FreezePositionY;
            rb.linearVelocity = new Vector3(1f, 0f, 0f);
            Run(10);
            Assert.Equal(5f, ball.transform.position.y, 3);
            Assert.True(ball.transform.position.x > 0.1f);
        }

        [Fact]
        public void BouncyMaterialsBounce()
        {
            var ground = Ground();
            var ball = Ball("ball", new Vector3(0f, 3f, 0f));
            var bouncy = new PhysicsMaterial("bouncy") { bounciness = 1f, bounceCombine = PhysicsMaterialCombine.Maximum };
            ball.GetComponent<Collider>().sharedMaterial = bouncy;
            float highest = 0f;
            bool falling = true;
            for (int i = 0; i < 150; i++)
            {
                Run(1);
                float y = ball.transform.position.y;
                float vy = ball.GetComponent<Rigidbody>().linearVelocity.y;
                if (falling && vy > 0f) falling = false;
                if (!falling) highest = Mathf.Max(highest, y);
            }
            Assert.True(highest > 2f, $"bounced to {highest}");
        }

        [Fact]
        public void BoundsAndClosestPointFollowTheShape()
        {
            var go = Make("box", new Vector3(1f, 2f, 3f));
            go.transform.localScale = new Vector3(2f, 1f, 1f);
            var box = go.AddComponent<BoxCollider>();
            Assert.Equal(new Vector3(1f, 2f, 3f), box.bounds.center);
            Assert.Equal(2f, box.bounds.size.x, 3);
            var p = box.ClosestPoint(new Vector3(10f, 2f, 3f));
            Assert.Equal(2f, p.x, 3);
            Assert.True(box.Raycast(new Ray(new Vector3(10f, 2f, 3f), Vector3.left), out var hit, 100f));
            Assert.Equal(8f, hit.distance, 3);
        }
        sealed class ArticulationCollisionProbe : MonoBehaviour
        {
            public int Enters;
            void OnCollisionEnter(Collision c) => Enters++;
        }

        [Fact]
        public void ArticulationCompoundChildColliderDeliversCollisionToParentArticulationBody()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var ground = Ground();
            var root = Make("art-root", new Vector3(0f, 1.5f, 0f));
            var ab = root.AddComponent<ArticulationBody>();
            var probe = root.AddComponent<ArticulationCollisionProbe>();
            var child = Make("art-child", Vector3.zero);
            child.transform.SetParent(root.transform, false);
            child.AddComponent<BoxCollider>();

            Run(60);
            Assert.Same(ab, child.GetComponent<BoxCollider>().attachedArticulationBody);
            Assert.True(probe.Enters > 0, $"expected OnCollisionEnter on ArticulationBody parent, got {probe.Enters}");
        }

        [Fact]
        public void ChildKinematicRigidbodyFollowsMovingDynamicParentWithoutDetaching()
        {
            Physics.autoSyncTransforms = false;
            Physics.gravity = Vector3.zero;

            var parent = Make("vehicle-root", Vector3.zero);
            var parentRb = parent.AddComponent<Rigidbody>();
            parentRb.useGravity = false;
            parentRb.linearDamping = 0f;
            parentRb.linearVelocity = new Vector3(0f, 0f, 10f);

            var childKin = Make("rider-kinematic", Vector3.zero);
            childKin.transform.SetParent(parent.transform, false);
            var expectedLocal = new Vector3(0f, 2f, -1f);
            childKin.transform.localPosition = expectedLocal;
            var childKinRb = childKin.AddComponent<Rigidbody>();
            childKinRb.isKinematic = true;

            // Control: dynamic child Rigidbody stays at its simulated world pose (localPosition drifts).
            var childDyn = Make("loose-dynamic", Vector3.zero);
            childDyn.transform.SetParent(parent.transform, false);
            childDyn.transform.localPosition = new Vector3(1f, 2f, -1f);
            var childDynRb = childDyn.AddComponent<Rigidbody>();
            childDynRb.useGravity = false;

            for (int step = 0; step < 5; step++)
            {
                Physics.Simulate(Dt);
                Assert.True((childKin.transform.localPosition - expectedLocal).sqrMagnitude < 1e-6f,
                    $"step {step}: child kinematic localPosition drifted to {childKin.transform.localPosition}");
                Assert.True((childKinRb.position - childKin.transform.position).sqrMagnitude < 1e-6f,
                    $"step {step}: child kinematic rb.position {childKinRb.position} != transform.position {childKin.transform.position}");
            }
            Assert.True(parent.transform.position.z > 0.9f, $"expected parent to move, got {parent.transform.position}");
            Assert.True(childDyn.transform.localPosition.z < -1.5f,
                $"expected dynamic child control localPosition.z to drift behind parent, got {childDyn.transform.localPosition}");

            // Script-driven parent transform edits + Simulate also preserve child kinematic local offset.
            for (int step = 0; step < 3; step++)
            {
                parent.transform.position += new Vector3(0f, 0f, 0.5f);
                Physics.Simulate(Dt);
                Assert.True((childKin.transform.localPosition - expectedLocal).sqrMagnitude < 1e-6f,
                    $"edit step {step}: child kinematic localPosition drifted to {childKin.transform.localPosition}");
                Assert.True((childKinRb.position - childKin.transform.position).sqrMagnitude < 1e-6f,
                    $"edit step {step}: child kinematic rb.position {childKinRb.position} != transform.position {childKin.transform.position}");
            }

            // Control: explicit MovePosition on the kinematic child still moves it to the requested world pose.
            var movedTarget = new Vector3(5f, 3f, 2f);
            childKinRb.MovePosition(movedTarget);
            Physics.Simulate(Dt);
            Assert.True((childKin.transform.position - movedTarget).sqrMagnitude < 1e-5f,
                $"expected MovePosition target {movedTarget}, got {childKin.transform.position}");
        }
    }
}
