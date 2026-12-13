using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;
using PL = UnityEngine.PlayerLoop;

namespace UnityEngine.Tests
{
    /// <summary>
    /// 3D Rigidbody mass-distribution parallel axis theorem and interpolation/extrapolation timing
    /// across EarlyUpdate, FixedUpdate, and PreUpdate (verified against the Unity 6000.0.71f1 Editor).
    /// </summary>
    public class RigidbodyMassAndInterpolationTests : IDisposable
    {
        readonly List<GameObject> m_Made = new List<GameObject>();
        readonly SimulationMode m_SavedSimMode;
        readonly bool m_SavedAutoSync;
        readonly Vector3 m_SavedGravity;
        readonly double m_SavedTime;
        readonly double m_SavedFixedTime;
        readonly bool m_SavedFixedStarted;
        readonly bool m_SavedInFixed;
        readonly float m_SavedFixedDelta;

        public RigidbodyMassAndInterpolationTests()
        {
            m_SavedSimMode = Physics.simulationMode;
            m_SavedAutoSync = Physics.autoSyncTransforms;
            m_SavedGravity = Physics.gravity;
            m_SavedTime = Time.s_Time;
            m_SavedFixedTime = Time.s_FixedTime;
            m_SavedFixedStarted = Time.s_FixedStarted;
            m_SavedInFixed = Time.s_InFixedTimeStep;
            m_SavedFixedDelta = Time.fixedDeltaTime;

            PhysicsWorld.EnsureRegistered();
            Physics.simulationMode = SimulationMode.FixedUpdate;
            Physics.autoSyncTransforms = false;
            Physics.gravity = new Vector3(0f, -9.81f, 0f);
            Time.fixedDeltaTime = 0.02f;
        }

        public void Dispose()
        {
            foreach (var go in m_Made)
                if (go != null) Object.DestroyImmediate(go);
            m_Made.Clear();
            PhysicsWorld.Flush();

            Physics.simulationMode = m_SavedSimMode;
            Physics.autoSyncTransforms = m_SavedAutoSync;
            Physics.gravity = m_SavedGravity;
            Time.s_Time = m_SavedTime;
            Time.s_FixedTime = m_SavedFixedTime;
            Time.s_FixedStarted = m_SavedFixedStarted;
            Time.s_InFixedTimeStep = m_SavedInFixed;
            Time.fixedDeltaTime = m_SavedFixedDelta;
        }

        GameObject Make(string name)
        {
            var go = new GameObject(name);
            m_Made.Add(go);
            return go;
        }

        static void AssertVec3Near(Vector3 expected, Vector3 actual, float tol = 1e-3f)
        {
            Assert.InRange(actual.x, expected.x - tol, expected.x + tol);
            Assert.InRange(actual.y, expected.y - tol, expected.y + tol);
            Assert.InRange(actual.z, expected.z - tol, expected.z + tol);
        }

        static void AssertQuatNear(Quaternion expected, Quaternion actual, float tol = 1e-3f)
        {
            float dot = Mathf.Abs(Quaternion.Dot(expected, actual));
            Assert.True(dot >= 1f - tol, $"Expected quaternion near {expected}, got {actual} (|dot|={dot})");
        }

        /// <summary>Reconstructs the symmetric 3x3 inertia tensor R diag(d) Rᵀ in body space.</summary>
        static Matrix4x4 TensorMatrix(Vector3 d, Quaternion r)
        {
            var x = r * Vector3.right;
            var y = r * Vector3.up;
            var z = r * Vector3.forward;
            var m = Matrix4x4.zero;
            for (int row = 0; row < 3; row++)
                for (int col = 0; col < 3; col++)
                    m[row, col] = d.x * x[row] * x[col] + d.y * y[row] * y[col] + d.z * z[row] * z[col];
            return m;
        }

        static void AssertTensorNear(Vector3 expectedMoments, Quaternion expectedRot, Rigidbody rb, float tol = 2e-2f)
        {
            var exp = TensorMatrix(expectedMoments, expectedRot);
            var act = TensorMatrix(rb.inertiaTensor, rb.inertiaTensorRotation);
            for (int r = 0; r < 3; r++)
                for (int c = 0; c < 3; c++)
                    Assert.InRange(act[r, c], exp[r, c] - tol, exp[r, c] + tol);
        }

        static void RunPlayerLoopPoint(Type point)
        {
            foreach (var action in PlayerLoopDriver.Registered(point))
                action();
        }

        static void RunFixedStepAt(double fixedTime, Action beforePhysics = null)
        {
            Time.s_FixedTime = fixedTime;
            Time.s_InFixedTimeStep = true;
            try
            {
                beforePhysics?.Invoke();
                RunPlayerLoopPoint(typeof(PL.FixedUpdate.PhysicsFixedUpdate));
            }
            finally
            {
                Time.s_InFixedTimeStep = false;
            }
        }

        static void RunFrame(double frameTime, double[] fixedTimes, Action<int> onFixed = null)
        {
            Time.s_Time = frameTime;
            RunPlayerLoopPoint(typeof(PL.EarlyUpdate.PhysicsResetInterpolatedTransformPosition));
            if (fixedTimes != null && fixedTimes.Length > 0)
            {
                Time.s_FixedStarted = true;
                for (int i = 0; i < fixedTimes.Length; i++)
                {
                    int stepIndex = i;
                    RunFixedStepAt(fixedTimes[i], onFixed != null ? () => onFixed(stepIndex) : null);
                }
            }
            RunPlayerLoopPoint(typeof(PL.PreUpdate.PhysicsUpdate));
        }

        // ------------------------------------------------------------------ Part A: Parallel Axis Theorem

        [Fact]
        public void ExplicitCenterOfMassAppliesParallelAxisShiftRescalesWithMassAndResetsCleanly()
        {
            var go = Make("box_lowered_com");
            var bc = go.AddComponent<BoxCollider>();
            bc.size = new Vector3(2f, 1f, 4f);
            bc.center = new Vector3(0f, 0.5f, 0f);
            var rb = go.AddComponent<Rigidbody>();
            rb.mass = 100f;

            // Automatic COM and tensor about geometric center (0, 0.5, 0).
            AssertVec3Near(new Vector3(0f, 0.5f, 0f), rb.centerOfMass);
            AssertVec3Near(new Vector3(141.6667f, 166.6667f, 41.66667f), rb.inertiaTensor, 1e-2f);

            // Lower COM by 1 m to (0, -0.5, 0): Steiner adds m * d^2 = 100 to Ix and Iz, 0 to Iy.
            rb.centerOfMass = new Vector3(0f, -0.5f, 0f);
            Assert.False(rb.automaticCenterOfMass);
            Assert.True(rb.automaticInertiaTensor);
            AssertVec3Near(new Vector3(0f, -0.5f, 0f), rb.centerOfMass);
            AssertVec3Near(new Vector3(241.6667f, 166.6667f, 141.6667f), rb.inertiaTensor, 1e-2f);
            AssertQuatNear(Quaternion.identity, rb.inertiaTensorRotation);

            // Changing mass afterwards scales both shape inertia and Steiner shift proportionally.
            rb.mass = 200f;
            AssertVec3Near(new Vector3(483.3333f, 333.3333f, 283.3333f), rb.inertiaTensor, 2e-2f);

            // ResetCenterOfMass restores geometric COM and unshifted tensor.
            rb.ResetCenterOfMass();
            Assert.True(rb.automaticCenterOfMass);
            AssertVec3Near(new Vector3(0f, 0.5f, 0f), rb.centerOfMass);
            AssertVec3Near(new Vector3(283.3333f, 333.3333f, 83.33334f), rb.inertiaTensor, 2e-2f);
        }

        [Fact]
        public void OffAxisExplicitCenterOfMassRotatesPrincipalAxes()
        {
            var go = Make("box_offaxis");
            var bc = go.AddComponent<BoxCollider>();
            bc.size = new Vector3(1f, 1f, 2f);
            var rb = go.AddComponent<Rigidbody>();
            rb.mass = 10f;
            rb.centerOfMass = new Vector3(1f, 2f, 0f);

            AssertVec3Near(new Vector3(1f, 2f, 0f), rb.centerOfMass);
            AssertTensorNear(
                new Vector3(54.16667f, 4.166668f, 51.66667f),
                new Quaternion(0f, 0f, -0.2297529f, 0.973249f),
                rb,
                tol: 2e-2f);
        }

        [Fact]
        public void CompoundColliderWithExplicitCenterOfMassMatchesUnityTensor()
        {
            var go = Make("compound");
            go.AddComponent<BoxCollider>();
            var sc = go.AddComponent<SphereCollider>();
            sc.center = new Vector3(1f, 0.5f, 0f);
            sc.radius = 0.6f;
            var rb = go.AddComponent<Rigidbody>();
            rb.mass = 5f;

            AssertVec3Near(new Vector3(0.4750047f, 0.2375023f, 0f), rb.centerOfMass, 2e-3f);

            rb.centerOfMass = new Vector3(0f, -1f, 0.5f);
            AssertVec3Near(new Vector3(0f, -1f, 0.5f), rb.centerOfMass);
            AssertTensorNear(
                new Vector3(11.61837f, 1.534433f, 12.3733f),
                new Quaternion(-0.2004495f, -0.1529189f, -0.180901f, 0.950637f),
                rb,
                tol: 5e-2f);
        }

        [Fact]
        public void ScaledTransformWithOffsetColliderAppliesParallelAxisInBodyFrame()
        {
            var go = Make("scaled");
            go.transform.position = new Vector3(10f, 0f, 0f);
            go.transform.localScale = new Vector3(2f, 1f, 3f);
            var bc = go.AddComponent<BoxCollider>();
            bc.size = new Vector3(1f, 2f, 1f);
            bc.center = new Vector3(0.5f, 0.25f, 0f);
            var rb = go.AddComponent<Rigidbody>();
            rb.mass = 12f;

            AssertVec3Near(new Vector3(1f, 0.25f, 0f), rb.centerOfMass);
            AssertVec3Near(new Vector3(11f, 0.25f, 0f), rb.worldCenterOfMass);
            AssertVec3Near(new Vector3(13f, 13f, 8f), rb.inertiaTensor, 1e-2f);

            rb.centerOfMass = new Vector3(0f, -1f, 0f);
            AssertVec3Near(new Vector3(0f, -1f, 0f), rb.centerOfMass);
            AssertVec3Near(new Vector3(10f, -1f, 0f), rb.worldCenterOfMass);
            AssertTensorNear(
                new Vector3(43.75f, 13f, 38.75f),
                new Quaternion(0f, 0f, -0.331007f, 0.9436283f),
                rb,
                tol: 2e-2f);
        }

        [Fact]
        public void NoCollidersOrTriggerOnlyKeepsUnitTensorWithoutParallelAxisShift()
        {
            var go = Make("nocol");
            var rb = go.AddComponent<Rigidbody>();
            rb.mass = 50f;
            rb.centerOfMass = new Vector3(1f, -2f, 3f);

            AssertVec3Near(new Vector3(1f, -2f, 3f), rb.centerOfMass);
            AssertVec3Near(Vector3.one, rb.inertiaTensor);
            AssertQuatNear(Quaternion.identity, rb.inertiaTensorRotation);

            var trigger = go.AddComponent<BoxCollider>();
            trigger.isTrigger = true;
            AssertVec3Near(new Vector3(1f, -2f, 3f), rb.centerOfMass);
            AssertVec3Near(Vector3.one, rb.inertiaTensor);
            AssertQuatNear(Quaternion.identity, rb.inertiaTensorRotation);
        }

        [Fact]
        public void ExplicitInertiaTensorIsNotShiftedUntilResetInertiaTensor()
        {
            var go = Make("explicit_it");
            var bc = go.AddComponent<BoxCollider>();
            bc.size = new Vector3(2f, 1f, 4f);
            var rb = go.AddComponent<Rigidbody>();
            rb.mass = 100f;
            var explicitRot = Quaternion.Euler(15f, 25f, 35f);
            rb.inertiaTensor = new Vector3(2f, 3f, 4f);
            rb.inertiaTensorRotation = explicitRot;
            rb.centerOfMass = new Vector3(0f, -1f, 0f);

            Assert.False(rb.automaticCenterOfMass);
            Assert.False(rb.automaticInertiaTensor);
            AssertTensorNear(new Vector3(2f, 3f, 4f), explicitRot, rb, tol: 1e-2f);

            // Resetting inertia tensor keeps explicit COM and applies parallel axis shift.
            rb.ResetInertiaTensor();
            Assert.False(rb.automaticCenterOfMass);
            Assert.True(rb.automaticInertiaTensor);
            AssertVec3Near(new Vector3(0f, -1f, 0f), rb.centerOfMass);
            AssertVec3Near(new Vector3(241.6667f, 166.6667f, 141.6667f), rb.inertiaTensor, 1e-2f);
        }

        [Fact]
        public void SetDensityRecomputesShiftedInertiaWithExplicitCenterOfMass()
        {
            var go = Make("density");
            var bc = go.AddComponent<BoxCollider>();
            bc.size = new Vector3(2f, 1f, 3f);
            var rb = go.AddComponent<Rigidbody>();
            rb.centerOfMass = new Vector3(0f, -1f, 0f);
            rb.SetDensity(2.5f);

            // Volume = 6, mass = 15, box inertia = 15/12*(10,13,5) = (12.5, 16.25, 6.25),
            // Steiner shift for d = (0, -1, 0) adds (15, 0, 15) -> (27.5, 16.25, 21.25).
            Assert.Equal(15f, rb.mass, 3);
            AssertVec3Near(new Vector3(0f, -1f, 0f), rb.centerOfMass);
            AssertVec3Near(new Vector3(27.5f, 16.25f, 21.25f), rb.inertiaTensor, 1e-2f);
        }

        // ------------------------------------------------------------------ Part B: Interpolation & Extrapolation

        Rigidbody MakeMovingBody(string name, Vector3 pos, RigidbodyInterpolation interp, bool kinematic = false)
        {
            var go = Make(name);
            go.transform.position = pos;
            go.AddComponent<BoxCollider>();
            var rb = go.AddComponent<Rigidbody>();
            rb.useGravity = false;
            rb.linearDamping = 0f;
            rb.angularDamping = 0f;
            rb.isKinematic = kinematic;
            rb.interpolation = interp;
            if (!kinematic)
            {
                rb.linearVelocity = new Vector3(10f, 0f, 0f);
                rb.angularVelocity = new Vector3(0f, 2f, 0f);
            }
            return rb;
        }

        [Fact]
        public void FixedUpdateExposesCurrentPhysicsPoseWithZeroLagAt50Hz()
        {
            Time.s_Time = 0.0;
            Time.s_FixedTime = 0.0;
            Time.s_FixedStarted = false;

            var none = MakeMovingBody("none", new Vector3(0f, 0f, 0f), RigidbodyInterpolation.None);
            var interp = MakeMovingBody("interp", new Vector3(0f, 5f, 0f), RigidbodyInterpolation.Interpolate);
            var extrap = MakeMovingBody("extrap", new Vector3(0f, 10f, 0f), RigidbodyInterpolation.Extrapolate);

            // Frame 1 (t=0, ft=0): Fixed #1 sees initial pose (0), Update #1 sees alpha=0.
            RunFrame(0.0, new[] { 0.0 }, _ =>
            {
                AssertVec3Near(new Vector3(0f, 0f, 0f), none.transform.position);
                AssertVec3Near(new Vector3(0f, 5f, 0f), interp.transform.position);
                AssertVec3Near(new Vector3(0f, 10f, 0f), extrap.transform.position);
            });
            AssertVec3Near(new Vector3(0.2f, 0f, 0f), none.transform.position);
            AssertVec3Near(new Vector3(0f, 5f, 0f), interp.transform.position);
            AssertVec3Near(new Vector3(0.2f, 5f, 0f), interp.position);
            AssertVec3Near(new Vector3(0.2f, 10f, 0f), extrap.transform.position);

            // Frame 2 (t=0.02, ft=0.02): EarlyUpdate resets interp transform from 0 -> 0.2 before Fixed #2.
            RunFrame(0.02, new[] { 0.02 }, _ =>
            {
                AssertVec3Near(none.position, none.transform.position);
                AssertVec3Near(new Vector3(0.2f, 5f, 0f), interp.transform.position);
                AssertVec3Near(interp.position, interp.transform.position);
                AssertQuatNear(interp.rotation, interp.transform.rotation);
                AssertVec3Near(extrap.position, extrap.transform.position);
                AssertQuatNear(extrap.rotation, extrap.transform.rotation);
            });
            AssertVec3Near(new Vector3(0.2f, 5f, 0f), interp.transform.position);
            AssertVec3Near(new Vector3(0.4f, 5f, 0f), interp.position);

            // Frame 3 (t=0.04, ft=0.04): Fixed #3 sees 0.4 on interp.transform.position.
            RunFrame(0.04, new[] { 0.04 }, _ =>
            {
                AssertVec3Near(new Vector3(0.4f, 5f, 0f), interp.transform.position);
                AssertVec3Near(interp.position, interp.transform.position);
                AssertQuatNear(interp.rotation, interp.transform.rotation);
            });
            AssertVec3Near(new Vector3(0.4f, 5f, 0f), interp.transform.position);
            AssertVec3Near(new Vector3(0.6f, 5f, 0f), interp.position);
        }

        [Fact]
        public void Alternating100HzFramesInterpolateExtrapolateAndResetBeforeNextFixedUpdate()
        {
            Time.s_Time = 0.0;
            Time.s_FixedTime = 0.0;
            Time.s_FixedStarted = true;

            var interp = MakeMovingBody("interp", new Vector3(0f, 5f, 0f), RigidbodyInterpolation.Interpolate);
            var extrap = MakeMovingBody("extrap", new Vector3(0f, 10f, 0f), RigidbodyInterpolation.Extrapolate);
            extrap.transform.rotation = Quaternion.Euler(30f, 45f, 60f);
            extrap.angularVelocity = new Vector3(1f, 2f, 3f);

            // 0-FixedUpdate frame before first simulation step: interpolation/extrapolation disabled.
            RunFrame(0.01, Array.Empty<double>());
            AssertVec3Near(new Vector3(0f, 5f, 0f), interp.transform.position);
            AssertVec3Near(new Vector3(0f, 10f, 0f), extrap.transform.position);

            // Frame with Fixed #1 at ft=0.02, t=0.03 (alpha = 0.5, ahead = 0.01).
            RunFrame(0.03, new[] { 0.02 }, _ =>
            {
                AssertVec3Near(new Vector3(0f, 5f, 0f), interp.transform.position);
                AssertVec3Near(new Vector3(0f, 10f, 0f), extrap.transform.position);
            });
            AssertVec3Near(new Vector3(0.1f, 5f, 0f), interp.transform.position);
            AssertVec3Near(new Vector3(0.2f, 5f, 0f), interp.position);
            AssertVec3Near(new Vector3(0.3f, 10f, 0f), extrap.transform.position);
            AssertVec3Near(new Vector3(0.2f, 10f, 0f), extrap.position);

            // Verify Extrapolate rotation order: deltaQ * currentRot.
            var w = extrap.angularVelocity;
            var expectedExtrapRot = Quaternion.AngleAxis(w.magnitude * 0.01f * Mathf.Rad2Deg, w.normalized) * extrap.rotation;
            AssertQuatNear(expectedExtrapRot, extrap.transform.rotation, 1e-4f);

            // 0-FixedUpdate frame at t=0.04 (ft=0.02, alpha=1.0, ahead=0.02).
            RunFrame(0.039999, Array.Empty<double>());
            AssertVec3Near(new Vector3(0.2f, 5f, 0f), interp.transform.position, 2e-3f);
            AssertVec3Near(new Vector3(0.4f, 10f, 0f), extrap.transform.position, 2e-3f);

            // Next frame HAS Fixed #2 at ft=0.04 (t=0.04): EarlyUpdate resets extrap from 0.4 back to 0.2!
            RunFrame(0.04, new[] { 0.04 }, _ =>
            {
                AssertVec3Near(new Vector3(0.2f, 5f, 0f), interp.transform.position);
                AssertVec3Near(new Vector3(0.2f, 10f, 0f), extrap.transform.position);
                AssertQuatNear(extrap.rotation, extrap.transform.rotation, 1e-4f);
            });
        }

        [Fact]
        public void MultipleFixedUpdatesInOneFrameExposeEachStepPoseAndInterpolateLastStep()
        {
            Time.s_Time = 0.0;
            Time.s_FixedTime = 0.0;
            Time.s_FixedStarted = false;

            var interp = MakeMovingBody("interp", new Vector3(0f, 5f, 0f), RigidbodyInterpolation.Interpolate);
            var extrap = MakeMovingBody("extrap", new Vector3(0f, 10f, 0f), RigidbodyInterpolation.Extrapolate);

            // Frame 1: t=0.05 runs 3 fixed steps at 0.00, 0.02, 0.04 -> Update sees alpha = 0.5 of step 3 (0.4 -> 0.6).
            var seenInterpX = new List<float>();
            var seenExtrapX = new List<float>();
            RunFrame(0.05, new[] { 0.0, 0.02, 0.04 }, _ =>
            {
                seenInterpX.Add(interp.transform.position.x);
                seenExtrapX.Add(extrap.transform.position.x);
            });

            Assert.Equal(3, seenInterpX.Count);
            Assert.InRange(seenInterpX[0], -1e-3f, 1e-3f);
            Assert.InRange(seenInterpX[1], 0.2f - 1e-3f, 0.2f + 1e-3f);
            Assert.InRange(seenInterpX[2], 0.4f - 1e-3f, 0.4f + 1e-3f);
            Assert.InRange(seenExtrapX[0], -1e-3f, 1e-3f);
            Assert.InRange(seenExtrapX[1], 0.2f - 1e-3f, 0.2f + 1e-3f);
            Assert.InRange(seenExtrapX[2], 0.4f - 1e-3f, 0.4f + 1e-3f);

            // PreUpdate at t=0.05, ft=0.04 -> alpha=0.5 between 0.4 and 0.6 => 0.5; extrap => 0.7.
            AssertVec3Near(new Vector3(0.5f, 5f, 0f), interp.transform.position);
            AssertVec3Near(new Vector3(0.7f, 10f, 0f), extrap.transform.position);

            // Frame 2: t=0.07 runs fixed step at 0.06 -> EarlyUpdate resets both from 0.5/0.7 back to 0.6!
            RunFrame(0.07, new[] { 0.06 }, _ =>
            {
                AssertVec3Near(new Vector3(0.6f, 5f, 0f), interp.transform.position);
                AssertVec3Near(new Vector3(0.6f, 10f, 0f), extrap.transform.position);
            });
        }

        [Fact]
        public void ScriptMutationsMovePositionAndSleepRespectInterpolationLifecycle()
        {
            Time.s_Time = 0.0;
            Time.s_FixedTime = 0.0;
            Time.s_FixedStarted = false;

            var fixedTf = MakeMovingBody("fixedTf", new Vector3(0f, 0f, 0f), RigidbodyInterpolation.Interpolate);
            var updateTf = MakeMovingBody("updateTf", new Vector3(0f, 5f, 0f), RigidbodyInterpolation.Interpolate);
            var moveDyn = MakeMovingBody("moveDyn", new Vector3(0f, 10f, 0f), RigidbodyInterpolation.Interpolate);
            var moveKin = MakeMovingBody("moveKin", new Vector3(0f, 15f, 0f), RigidbodyInterpolation.Interpolate, kinematic: true);
            var setPosUpdate = MakeMovingBody("setPosUpdate", new Vector3(0f, 20f, 0f), RigidbodyInterpolation.Interpolate);
            var sleeper = MakeMovingBody("sleeper", new Vector3(0f, 25f, 0f), RigidbodyInterpolation.Interpolate);

            // Frame 1 (t=0, ft=0): step 1 advances dynamic bodies 0 -> 0.2.
            RunFrame(0.0, new[] { 0.0 });
            AssertVec3Near(new Vector3(0f, 5f, 0f), updateTf.transform.position);

            // Simulate Update #1 mutations before a 0-FixedUpdate frame (t=0.01).
            updateTf.transform.position = new Vector3(80f, 5f, 0f);
            setPosUpdate.position = new Vector3(90f, 20f, 0f);

            // Frame 2 (t=0.01, 0 FixedUpdates):
            // - updateTf synced to 80 and stays at 80 (not overwritten by old interpolation).
            // - setPosUpdate has disabled interpolation so transform stays at 0 while rb.position == 90.
            RunFrame(0.01, Array.Empty<double>());
            AssertVec3Near(new Vector3(80f, 5f, 0f), updateTf.transform.position);
            AssertVec3Near(new Vector3(80f, 5f, 0f), updateTf.position);
            AssertVec3Near(new Vector3(0f, 20f, 0f), setPosUpdate.transform.position);
            AssertVec3Near(new Vector3(90f, 20f, 0f), setPosUpdate.position);

            // Frame 3 (t=0.02, ft=0.02):
            // - EarlyUpdate resets setPosUpdate.transform to rb.position (90) and sleeper to 0.2.
            // - Script in FixedUpdate mutates fixedTf, moveDyn, moveKin, sleeper.
            RunFrame(0.02, new[] { 0.02 }, _ =>
            {
                AssertVec3Near(new Vector3(80f, 5f, 0f), updateTf.transform.position);
                AssertVec3Near(new Vector3(90f, 20f, 0f), setPosUpdate.transform.position);
                AssertVec3Near(new Vector3(0.2f, 25f, 0f), sleeper.transform.position);

                fixedTf.transform.position = new Vector3(50f, 0f, 0f);
                moveDyn.MovePosition(new Vector3(60f, 10f, 0f));
                moveKin.MovePosition(new Vector3(1f, 15f, 0f));
                sleeper.Sleep();
            });

            // Frame 4 (t=0.03, 0 FixedUpdates, alpha=0.5): all active bodies smoothly interpolate halfway.
            RunFrame(0.03, Array.Empty<double>());
            AssertVec3Near(new Vector3(50.1f, 0f, 0f), fixedTf.transform.position);
            AssertVec3Near(new Vector3(80.1f, 5f, 0f), updateTf.transform.position);
            AssertVec3Near(new Vector3(60.1f, 10f, 0f), moveDyn.transform.position);
            AssertVec3Near(new Vector3(0.5f, 15f, 0f), moveKin.transform.position);
            AssertVec3Near(new Vector3(90.1f, 20f, 0f), setPosUpdate.transform.position);
            // Sleeping body keeps its pose without snapping back.
            Assert.True(sleeper.IsSleeping());
            AssertVec3Near(new Vector3(0.2f, 25f, 0f), sleeper.transform.position);
        }

        [Fact]
        public void InterpolatedParentAndChildUpdateInDepthOrder()
        {
            Time.s_Time = 0.0;
            Time.s_FixedTime = 0.0;
            Time.s_FixedStarted = false;

            // Create and register child BEFORE parent so s_Rigidbodies order is [child, parent].
            var childGo = Make("child");
            childGo.transform.position = new Vector3(0f, 5f, 0f);
            childGo.AddComponent<BoxCollider>();
            var childRb = childGo.AddComponent<Rigidbody>();
            childRb.useGravity = false;
            childRb.linearDamping = 0f;
            childRb.interpolation = RigidbodyInterpolation.Interpolate;
            childRb.linearVelocity = new Vector3(0f, 10f, 0f);

            var parentGo = Make("parent");
            parentGo.transform.position = Vector3.zero;
            parentGo.AddComponent<BoxCollider>();
            var parentRb = parentGo.AddComponent<Rigidbody>();
            parentRb.useGravity = false;
            parentRb.linearDamping = 0f;
            parentRb.interpolation = RigidbodyInterpolation.Interpolate;
            parentRb.linearVelocity = new Vector3(10f, 0f, 0f);

            childGo.transform.SetParent(parentGo.transform, worldPositionStays: true);

            // Step at ft=0, then evaluate alpha=0.5 at t=0.01.
            RunFrame(0.01, new[] { 0.0 });
            AssertVec3Near(new Vector3(0.1f, 0f, 0f), parentRb.transform.position);
            AssertVec3Near(new Vector3(0f, 5.1f, 0f), childRb.transform.position);

            // Next frame with FixedUpdate at ft=0.02: EarlyUpdate resets parent then child to exact physics poses.
            RunFrame(0.02, new[] { 0.02 }, _ =>
            {
                AssertVec3Near(new Vector3(0.2f, 0f, 0f), parentRb.transform.position);
                AssertVec3Near(new Vector3(0f, 5.2f, 0f), childRb.transform.position);
            });
        }
    }
}
