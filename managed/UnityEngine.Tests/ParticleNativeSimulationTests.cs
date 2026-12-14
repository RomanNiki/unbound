using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Unbound.Runtime;
using Xunit;
using Xunit.Abstractions;

namespace UnityEngine.Tests
{
    public unsafe class ParticleNativeSimulationTests
    {
        readonly ITestOutputHelper m_Output;

        public ParticleNativeSimulationTests(ITestOutputHelper output) => m_Output = output;

        [Fact]
        public void NativeParticleAbiLayoutMatchesRust()
        {
            Assert.True(ParticleNative.HasNative, "libunbound_world native particle API should be loaded");
            Assert.Equal(176, Unsafe.SizeOf<ParticleSystem.Particle>());
            Assert.Equal(0, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_Position"));
            Assert.Equal(12, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_Velocity"));
            Assert.Equal(24, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_AnimatedVelocity"));
            Assert.Equal(36, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_InheritedVelocity"));
            Assert.Equal(48, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_NoiseImpulse"));
            Assert.Equal(60, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_NoiseSum"));
            Assert.Equal(72, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_AxisOfRotation"));
            Assert.Equal(84, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_Rotation"));
            Assert.Equal(96, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_AngularVelocity"));
            Assert.Equal(108, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_StartSize"));
            Assert.Equal(120, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_StartColor"));
            Assert.Equal(124, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_RandomSeed"));
            Assert.Equal(128, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_ParentRandomSeed"));
            Assert.Equal(132, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_Lifetime"));
            Assert.Equal(136, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_StartLifetime"));
            Assert.Equal(140, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_AgePercent"));
            Assert.Equal(144, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_InvStartLifetime"));
            Assert.Equal(148, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_MeshIndex"));
            Assert.Equal(152, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_EmitAccumulator0"));
            Assert.Equal(156, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_EmitAccumulator1"));
            Assert.Equal(160, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_Flags"));
            Assert.Equal(164, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_TrailId"));
            Assert.Equal(168, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_CustomRun"));
            Assert.Equal(172, (int)Marshal.OffsetOf<ParticleSystem.Particle>("m_CustomAge"));

            // NativeParticleKeyframe layout
            Assert.Equal(28, Unsafe.SizeOf<NativeParticleKeyframe>());
            Assert.Equal(0, (int)Marshal.OffsetOf<NativeParticleKeyframe>("Time"));
            Assert.Equal(4, (int)Marshal.OffsetOf<NativeParticleKeyframe>("Value"));
            Assert.Equal(8, (int)Marshal.OffsetOf<NativeParticleKeyframe>("InTangent"));
            Assert.Equal(12, (int)Marshal.OffsetOf<NativeParticleKeyframe>("OutTangent"));
            Assert.Equal(16, (int)Marshal.OffsetOf<NativeParticleKeyframe>("InWeight"));
            Assert.Equal(20, (int)Marshal.OffsetOf<NativeParticleKeyframe>("OutWeight"));
            Assert.Equal(24, (int)Marshal.OffsetOf<NativeParticleKeyframe>("WeightedMode"));

            // NativeParticleCurve layout
            Assert.Equal(32, Unsafe.SizeOf<NativeParticleCurve>());
            Assert.Equal(0, (int)Marshal.OffsetOf<NativeParticleCurve>("Scalar"));
            Assert.Equal(4, (int)Marshal.OffsetOf<NativeParticleCurve>("MinScalar"));
            Assert.Equal(8, (int)Marshal.OffsetOf<NativeParticleCurve>("MaxOffset"));
            Assert.Equal(12, (int)Marshal.OffsetOf<NativeParticleCurve>("MaxCount"));
            Assert.Equal(16, (int)Marshal.OffsetOf<NativeParticleCurve>("MinOffset"));
            Assert.Equal(20, (int)Marshal.OffsetOf<NativeParticleCurve>("MinCount"));
            Assert.Equal(24, (int)Marshal.OffsetOf<NativeParticleCurve>("Mode"));
            Assert.Equal(25, (int)Marshal.OffsetOf<NativeParticleCurve>("MaxPreWrap"));
            Assert.Equal(26, (int)Marshal.OffsetOf<NativeParticleCurve>("MaxPostWrap"));
            Assert.Equal(27, (int)Marshal.OffsetOf<NativeParticleCurve>("MinPreWrap"));
            Assert.Equal(28, (int)Marshal.OffsetOf<NativeParticleCurve>("MinPostWrap"));

            // NativeParticleStepConfig layout
            Assert.Equal(188, Unsafe.SizeOf<NativeParticleStepConfig>());
            Assert.Equal(0, (int)Marshal.OffsetOf<NativeParticleStepConfig>("Flags"));
            Assert.Equal(4, (int)Marshal.OffsetOf<NativeParticleStepConfig>("Dt"));
            Assert.Equal(8, (int)Marshal.OffsetOf<NativeParticleStepConfig>("Nt"));
            Assert.Equal(12, (int)Marshal.OffsetOf<NativeParticleStepConfig>("MaxParticles"));
            Assert.Equal(16, (int)Marshal.OffsetOf<NativeParticleStepConfig>("CurveBase"));
            Assert.Equal(20, (int)Marshal.OffsetOf<NativeParticleStepConfig>("SimSpace"));
            Assert.Equal(21, (int)Marshal.OffsetOf<NativeParticleStepConfig>("ForceSpace"));
            Assert.Equal(22, (int)Marshal.OffsetOf<NativeParticleStepConfig>("VelocitySpace"));
            Assert.Equal(23, (int)Marshal.OffsetOf<NativeParticleStepConfig>("RingMode"));
            Assert.Equal(24, (int)Marshal.OffsetOf<NativeParticleStepConfig>("RingLoopStart"));
            Assert.Equal(28, (int)Marshal.OffsetOf<NativeParticleStepConfig>("RingLoopEnd"));
            Assert.Equal(32, (int)Marshal.OffsetOf<NativeParticleStepConfig>("Gravity"));
            Assert.Equal(44, (int)Marshal.OffsetOf<NativeParticleStepConfig>("Center"));
            Assert.Equal(56, (int)Marshal.OffsetOf<NativeParticleStepConfig>("EmitterVelocity"));
            Assert.Equal(68, (int)Marshal.OffsetOf<NativeParticleStepConfig>("WorldToSim"));
            Assert.Equal(84, (int)Marshal.OffsetOf<NativeParticleStepConfig>("EmitterRotation"));
            Assert.Equal(100, (int)Marshal.OffsetOf<NativeParticleStepConfig>("LimitToModule"));
            Assert.Equal(116, (int)Marshal.OffsetOf<NativeParticleStepConfig>("LimitFromModule"));
            Assert.Equal(132, (int)Marshal.OffsetOf<NativeParticleStepConfig>("LimitDampen"));
            Assert.Equal(136, (int)Marshal.OffsetOf<NativeParticleStepConfig>("NoiseOffset"));
            Assert.Equal(148, (int)Marshal.OffsetOf<NativeParticleStepConfig>("NoiseScroll"));
            Assert.Equal(152, (int)Marshal.OffsetOf<NativeParticleStepConfig>("NoiseFrequency"));
            Assert.Equal(156, (int)Marshal.OffsetOf<NativeParticleStepConfig>("NoiseQuality"));
            Assert.Equal(160, (int)Marshal.OffsetOf<NativeParticleStepConfig>("NoiseOctaveCount"));
            Assert.Equal(164, (int)Marshal.OffsetOf<NativeParticleStepConfig>("NoiseOctaveScale"));
            Assert.Equal(168, (int)Marshal.OffsetOf<NativeParticleStepConfig>("NoiseOctaveMultiplier"));
            Assert.Equal(172, (int)Marshal.OffsetOf<NativeParticleStepConfig>("SizeBySpeedRange"));
            Assert.Equal(180, (int)Marshal.OffsetOf<NativeParticleStepConfig>("RotBySpeedRange"));
        }

        static ParticleSystem CreateRichSystem(
            string name,
            ParticleSystemNoiseQuality quality,
            int octaves,
            bool remap,
            bool separateAxes,
            bool forceRandomized,
            ParticleSystemSimulationSpace simSpace,
            ParticleSystemRingBufferMode ringMode,
            int maxParticles = 512)
        {
            var go = new GameObject(name);
            go.transform.position = new Vector3(3f, -2f, 5f);
            go.transform.rotation = Quaternion.Euler(15f, 35f, -10f);
            go.transform.localScale = new Vector3(1.2f, 0.9f, 1.5f);
            var ps = go.AddComponent<ParticleSystem>();
            ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            ps.useAutoRandomSeed = false;
            ps.randomSeed = 0x13579BDFu;

            var main = ps.main;
            main.duration = 2f;
            main.loop = true;
            main.maxParticles = maxParticles;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.25f, 1.5f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(1f, 4f);
            main.startSize3D = true;
            main.startSizeX = new ParticleSystem.MinMaxCurve(0.5f, 1.2f);
            main.startSizeY = new ParticleSystem.MinMaxCurve(0.4f, 1.0f);
            main.startSizeZ = new ParticleSystem.MinMaxCurve(0.6f, 1.4f);
            main.startRotation3D = true;
            main.flipRotation = 0.35f;
            main.gravityModifier = new ParticleSystem.MinMaxCurve(0.5f, AnimationCurve.EaseInOut(0f, 0.2f, 1f, 1.4f));
            main.simulationSpace = simSpace;
            main.ringBufferMode = ringMode;
            main.ringBufferLoopRange = new Vector2(0.1f, 0.8f);

            var emission = ps.emission;
            emission.rateOverTime = 240f;

            var force = ps.forceOverLifetime;
            force.enabled = true;
            force.randomized = forceRandomized;
            force.space = ParticleSystemSimulationSpace.World;
            force.x = new ParticleSystem.MinMaxCurve(-1.5f, 1.5f);
            force.y = new ParticleSystem.MinMaxCurve(0.2f, 2.5f);
            force.z = new ParticleSystem.MinMaxCurve(-0.8f, 0.8f);

            var vel = ps.velocityOverLifetime;
            vel.enabled = true;
            vel.space = ParticleSystemSimulationSpace.Local;
            vel.x = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, -0.5f, 1f, 0.8f));
            vel.y = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0.3f, 1f, -0.2f));
            vel.z = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0.1f, 1f, 0.4f));
            vel.orbitalX = 0.25f;
            vel.orbitalY = -0.4f;
            vel.orbitalZ = 0.15f;
            vel.orbitalOffsetX = 0.2f;
            vel.orbitalOffsetY = -0.1f;
            vel.orbitalOffsetZ = 0.3f;
            vel.radial = 0.5f;
            vel.speedModifier = new ParticleSystem.MinMaxCurve(0.75f, 1.25f);

            var noise = ps.noise;
            noise.enabled = true;
            noise.quality = quality;
            noise.frequency = 0.85f;
            noise.octaveCount = octaves;
            noise.octaveMultiplier = 0.5f;
            noise.octaveScale = 2.0f;
            noise.damping = true;
            noise.separateAxes = separateAxes;
            noise.strengthX = new ParticleSystem.MinMaxCurve(1.2f, AnimationCurve.Linear(0f, 0.5f, 1f, 1.5f));
            noise.strengthY = new ParticleSystem.MinMaxCurve(0.7f, 1.4f);
            noise.strengthZ = 0.9f;
            noise.scrollSpeed = 0.6f;
            noise.remapEnabled = remap;
            if (remap)
            {
                noise.remapX = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.EaseInOut(0f, -1f, 1f, 1f));
                noise.remapY = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, -0.5f, 1f, 0.75f));
                noise.remapZ = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, -0.8f, 1f, 0.8f));
            }
            noise.positionAmount = 1.0f;
            noise.rotationAmount = 0.7f;
            noise.sizeAmount = 0.3f;
            ps.m_NoiseSumEnabled = true;

            var limit = ps.limitVelocityOverLifetime;
            limit.enabled = true;
            limit.separateAxes = separateAxes;
            limit.space = ParticleSystemSimulationSpace.World;
            limit.limit = 4.5f;
            limit.limitX = 3.5f;
            limit.limitY = 4.0f;
            limit.limitZ = 3.0f;
            limit.dampen = 0.4f;
            limit.drag = new ParticleSystem.MinMaxCurve(0.15f, 0.35f);
            limit.multiplyDragByParticleSize = true;
            limit.multiplyDragByParticleVelocity = true;

            var size = ps.sizeOverLifetime;
            size.enabled = true;
            size.separateAxes = separateAxes;
            size.x = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0.5f, 1f, 1.5f));
            size.y = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 1.2f, 1f, 0.6f));
            size.z = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0.8f, 1f, 1.1f));

            var sizeBySpeed = ps.sizeBySpeed;
            sizeBySpeed.enabled = true;
            sizeBySpeed.range = new Vector2(0.5f, 6f);
            sizeBySpeed.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0.8f, 1f, 1.3f));

            var rot = ps.rotationOverLifetime;
            rot.enabled = true;
            rot.separateAxes = separateAxes;
            rot.x = 0.4f;
            rot.y = -0.6f;
            rot.z = new ParticleSystem.MinMaxCurve(0.5f, 1.2f);

            var rotBySpeed = ps.rotationBySpeed;
            rotBySpeed.enabled = true;
            rotBySpeed.separateAxes = separateAxes;
            rotBySpeed.range = new Vector2(0f, 5f);
            rotBySpeed.x = 0.2f;
            rotBySpeed.y = 0.3f;
            rotBySpeed.z = 0.5f;

            return ps;
        }

        static void AssertVec3Near(Vector3 expected, Vector3 actual, float tol, string label)
        {
            Assert.True(MathF.Abs(expected.x - actual.x) <= tol, $"{label}.x: expected {expected.x}, got {actual.x}");
            Assert.True(MathF.Abs(expected.y - actual.y) <= tol, $"{label}.y: expected {expected.y}, got {actual.y}");
            Assert.True(MathF.Abs(expected.z - actual.z) <= tol, $"{label}.z: expected {expected.z}, got {actual.z}");
        }

        [Theory]
        [InlineData(ParticleSystemNoiseQuality.Low, 1, false, false, false, ParticleSystemSimulationSpace.Local, ParticleSystemRingBufferMode.Disabled)]
        [InlineData(ParticleSystemNoiseQuality.Medium, 2, true, true, true, ParticleSystemSimulationSpace.World, ParticleSystemRingBufferMode.Disabled)]
        [InlineData(ParticleSystemNoiseQuality.High, 3, false, true, true, ParticleSystemSimulationSpace.Local, ParticleSystemRingBufferMode.PauseUntilReplaced)]
        [InlineData(ParticleSystemNoiseQuality.High, 2, true, false, false, ParticleSystemSimulationSpace.World, ParticleSystemRingBufferMode.LoopUntilReplaced)]
        public void NativeMatchesManagedSimulationAcrossAllModules(
            ParticleSystemNoiseQuality quality,
            int octaves,
            bool remap,
            bool separateAxes,
            bool forceRandomized,
            ParticleSystemSimulationSpace simSpace,
            ParticleSystemRingBufferMode ringMode)
        {
            Assert.True(ParticleNative.HasNative);
            var psNative = CreateRichSystem("ps_native", quality, octaves, remap, separateAxes, forceRandomized, simSpace, ringMode);
            var psManaged = CreateRichSystem("ps_managed", quality, octaves, remap, separateAxes, forceRandomized, simSpace, ringMode);
            try
            {
                // First verify single-step precision is tight (<= 1e-6) before multi-step noise chaos amplifies 1-ULP libm rounding.
                ParticleNative.ForceManagedFallback = false;
                psNative.Emit(128);
                psNative.Simulate(0.025f, withChildren: false, restart: false, fixedTimeStep: false);

                ParticleNative.ForceManagedFallback = true;
                psManaged.Emit(128);
                psManaged.Simulate(0.025f, withChildren: false, restart: false, fixedTimeStep: false);

                Assert.Equal(psManaged.particleCount, psNative.particleCount);
                for (int i = 0; i < psNative.particleCount; i++)
                {
                    ref var e1 = ref psManaged.m_Particles[i];
                    ref var a1 = ref psNative.m_Particles[i];
                    Assert.Equal(e1.m_RandomSeed, a1.m_RandomSeed);
                    AssertVec3Near(e1.m_Position, a1.m_Position, 2e-6f, $"step1[{i}].pos");
                    AssertVec3Near(e1.m_Velocity, a1.m_Velocity, 2e-6f, $"step1[{i}].vel");
                    AssertVec3Near(e1.m_AnimatedVelocity, a1.m_AnimatedVelocity, 5e-6f, $"step1[{i}].animVel");
                    AssertVec3Near(e1.m_NoiseImpulse, a1.m_NoiseImpulse, 5e-6f, $"step1[{i}].noiseImpulse");
                    AssertVec3Near(e1.m_Rotation, a1.m_Rotation, 2e-6f, $"step1[{i}].rot");
                    AssertVec3Near(e1.m_AngularVelocity, a1.m_AngularVelocity, 2e-6f, $"step1[{i}].angVel");
                }

                // Now run 22 continuous substeps with rate emission, aging, deaths, and turbulent curl noise.
                ParticleNative.ForceManagedFallback = false;
                psNative.Simulate(0.6f, withChildren: false, restart: true, fixedTimeStep: false);
                psNative.Simulate(0.025f, withChildren: false, restart: false, fixedTimeStep: false);
                psNative.Simulate(0.025f, withChildren: false, restart: false, fixedTimeStep: false);

                ParticleNative.ForceManagedFallback = true;
                psManaged.Simulate(0.6f, withChildren: false, restart: true, fixedTimeStep: false);
                psManaged.Simulate(0.025f, withChildren: false, restart: false, fixedTimeStep: false);
                psManaged.Simulate(0.025f, withChildren: false, restart: false, fixedTimeStep: false);

                Assert.Equal(psManaged.particleCount, psNative.particleCount);
                Assert.True(psNative.particleCount > 20, $"expected live particles, got {psNative.particleCount}");

                int n = psNative.particleCount;
                for (int i = 0; i < n; i++)
                {
                    ref var e = ref psManaged.m_Particles[i];
                    ref var a = ref psNative.m_Particles[i];
                    Assert.Equal(e.m_RandomSeed, a.m_RandomSeed);
                    AssertVec3Near(e.m_Position, a.m_Position, 1e-4f, $"[{i}].pos");
                    AssertVec3Near(e.m_Velocity, a.m_Velocity, 1e-4f, $"[{i}].vel");
                    AssertVec3Near(e.m_AnimatedVelocity, a.m_AnimatedVelocity, 5e-4f, $"[{i}].animVel");
                    AssertVec3Near(e.m_NoiseImpulse, a.m_NoiseImpulse, 5e-4f, $"[{i}].noiseImpulse");
                    AssertVec3Near(e.m_NoiseSum, a.m_NoiseSum, 2e-4f, $"[{i}].noiseSum");
                    AssertVec3Near(e.m_Rotation, a.m_Rotation, 1e-4f, $"[{i}].rot");
                    AssertVec3Near(e.m_AngularVelocity, a.m_AngularVelocity, 1e-4f, $"[{i}].angVel");
                    Assert.True(MathF.Abs(e.m_Lifetime - a.m_Lifetime) <= 1e-5f, $"[{i}].life: {e.m_Lifetime} vs {a.m_Lifetime}");
                }
            }
            finally
            {
                ParticleNative.ForceManagedFallback = false;
                Object.DestroyImmediate(psNative.gameObject);
                Object.DestroyImmediate(psManaged.gameObject);
            }
        }

        [Fact]
        public void NativeParallelStepIsDeterministicAndMatchesManagedAtLargeScale()
        {
            Assert.True(ParticleNative.HasNative);
            // 1,500 live particles triggers the multi-threaded Rayon chunked path in unbound-world.
            var psA = CreateRichSystem("ps_par_a", ParticleSystemNoiseQuality.High, 3, false, true, true, ParticleSystemSimulationSpace.Local, ParticleSystemRingBufferMode.Disabled, maxParticles: 2048);
            var psB = CreateRichSystem("ps_par_b", ParticleSystemNoiseQuality.High, 3, false, true, true, ParticleSystemSimulationSpace.Local, ParticleSystemRingBufferMode.Disabled, maxParticles: 2048);
            var psManaged = CreateRichSystem("ps_par_m", ParticleSystemNoiseQuality.High, 3, false, true, true, ParticleSystemSimulationSpace.Local, ParticleSystemRingBufferMode.Disabled, maxParticles: 2048);
            try
            {
                ParticleNative.ForceManagedFallback = false;
                psA.Emit(1500);
                psB.Emit(1500);
                psA.Simulate(0.02f, false, false, false);
                psA.Simulate(0.02f, false, false, false);
                psB.Simulate(0.02f, false, false, false);
                psB.Simulate(0.02f, false, false, false);

                ParticleNative.ForceManagedFallback = true;
                psManaged.Emit(1500);
                psManaged.Simulate(0.02f, false, false, false);
                psManaged.Simulate(0.02f, false, false, false);

                Assert.Equal(psManaged.particleCount, psA.particleCount);
                Assert.Equal(psA.particleCount, psB.particleCount);
                Assert.True(psA.particleCount >= 1000);

                for (int i = 0; i < psA.particleCount; i++)
                {
                    // Parallel runs must be strictly bit-identical to each other.
                    Assert.Equal(psA.m_Particles[i].m_Position, psB.m_Particles[i].m_Position);
                    Assert.Equal(psA.m_Particles[i].m_Velocity, psB.m_Particles[i].m_Velocity);
                    Assert.Equal(psA.m_Particles[i].m_Rotation, psB.m_Particles[i].m_Rotation);
                    Assert.Equal(psA.m_Particles[i].m_NoiseImpulse, psB.m_Particles[i].m_NoiseImpulse);
                    // And match managed reference within float precision.
                    AssertVec3Near(psManaged.m_Particles[i].m_Position, psA.m_Particles[i].m_Position, 1e-4f, $"[{i}].pos");
                    AssertVec3Near(psManaged.m_Particles[i].m_Velocity, psA.m_Particles[i].m_Velocity, 1e-4f, $"[{i}].vel");
                }
            }
            finally
            {
                ParticleNative.ForceManagedFallback = false;
                Object.DestroyImmediate(psA.gameObject);
                Object.DestroyImmediate(psB.gameObject);
                Object.DestroyImmediate(psManaged.gameObject);
            }
        }

        [Fact]
        public void SteadyStateSimulateAndUpdateAllAllocateZeroBytes()
        {
            Assert.True(ParticleNative.HasNative);
            var ps = CreateRichSystem("ps_alloc", ParticleSystemNoiseQuality.High, 2, true, true, true, ParticleSystemSimulationSpace.Local, ParticleSystemRingBufferMode.Disabled, maxParticles: 1024);
            try
            {
                ParticleNative.ForceManagedFallback = false;
                ps.Emit(512);
                // Warm up scratch buffers & caches.
                for (int i = 0; i < 5; i++)
                    ps.Simulate(0.016f, withChildren: true, restart: false, fixedTimeStep: false);

                long beforeSim = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 40; i++)
                    ps.Simulate(0.016f, withChildren: true, restart: false, fixedTimeStep: false);
                long simBytes = GC.GetAllocatedBytesForCurrentThread() - beforeSim;
                Assert.Equal(0L, simBytes);

                // Also verify ParticleSystemManager.UpdateAll / EndUpdateAll steady-state allocations.
                float prevDt = Time.s_DeltaTime;
                float prevUnscaled = Time.s_UnscaledDeltaTime;
                int prevFrame = Time.s_FrameCount;
                try
                {
                    ps.Play(false);
                    ps.Emit(512);
                    Time.s_DeltaTime = 0.016f;
                    Time.s_UnscaledDeltaTime = 0.016f;
                    for (int i = 0; i < 5; i++)
                    {
                        Time.s_FrameCount++;
                        ParticleSystemManager.UpdateAll();
                        ParticleSystemManager.EndUpdateAll();
                    }
                    long beforeUpdate = GC.GetAllocatedBytesForCurrentThread();
                    for (int i = 0; i < 40; i++)
                    {
                        Time.s_FrameCount++;
                        ParticleSystemManager.UpdateAll();
                        ParticleSystemManager.EndUpdateAll();
                    }
                    long updateBytes = GC.GetAllocatedBytesForCurrentThread() - beforeUpdate;
                    Assert.Equal(0L, updateBytes);
                }
                finally
                {
                    Time.s_DeltaTime = prevDt;
                    Time.s_UnscaledDeltaTime = prevUnscaled;
                    Time.s_FrameCount = prevFrame;
                }
            }
            finally
            {
                ParticleNative.ForceManagedFallback = false;
                Object.DestroyImmediate(ps.gameObject);
            }
        }

        [Fact]
        public void NativeMatchesManagedUnderUnmeasuredReleaseProfile()
        {
            using (TestRelease.Pin(TestRelease.Unmeasured))
            {
                Assert.True(ParticleNative.HasNative);
                var psNative = CreateRichSystem("ps_unm_n", ParticleSystemNoiseQuality.High, 2, false, false, false, ParticleSystemSimulationSpace.Local, ParticleSystemRingBufferMode.Disabled);
                var psManaged = CreateRichSystem("ps_unm_m", ParticleSystemNoiseQuality.High, 2, false, false, false, ParticleSystemSimulationSpace.Local, ParticleSystemRingBufferMode.Disabled);
                try
                {
                    ParticleNative.ForceManagedFallback = false;
                    psNative.Emit(256);
                    psNative.Simulate(0.02f, false, false, false);

                    ParticleNative.ForceManagedFallback = true;
                    psManaged.Emit(256);
                    psManaged.Simulate(0.02f, false, false, false);

                    Assert.Equal(psManaged.particleCount, psNative.particleCount);
                    for (int i = 0; i < psNative.particleCount; i++)
                    {
                        AssertVec3Near(psManaged.m_Particles[i].m_Position, psNative.m_Particles[i].m_Position, 1e-4f, $"[{i}].pos");
                        AssertVec3Near(psManaged.m_Particles[i].m_Velocity, psNative.m_Particles[i].m_Velocity, 1e-4f, $"[{i}].vel");
                    }
                }
                finally
                {
                    ParticleNative.ForceManagedFallback = false;
                    Object.DestroyImmediate(psNative.gameObject);
                    Object.DestroyImmediate(psManaged.gameObject);
                }
            }
        }

        [Fact]
        public void NativeMatchesManagedForCustomSpaceInheritVelocityAndDeathSubEmitters()
        {
            Assert.True(ParticleNative.HasNative);
            var customSpace = new GameObject("custom_space");
            customSpace.transform.position = new Vector3(1f, 2f, -3f);
            customSpace.transform.rotation = Quaternion.Euler(20f, -45f, 30f);

            var childNativeGo = new GameObject("death_child_n");
            var childNative = childNativeGo.AddComponent<ParticleSystem>();
            childNative.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            childNative.useAutoRandomSeed = false;
            childNative.randomSeed = 777u;
            childNative.emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 1) });

            var childManagedGo = new GameObject("death_child_m");
            var childManaged = childManagedGo.AddComponent<ParticleSystem>();
            childManaged.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            childManaged.useAutoRandomSeed = false;
            childManaged.randomSeed = 777u;
            childManaged.emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 1) });

            var psNative = CreateRichSystem("ps_custom_n", ParticleSystemNoiseQuality.Medium, 2, false, true, false, ParticleSystemSimulationSpace.Custom, ParticleSystemRingBufferMode.Disabled);
            var psManaged = CreateRichSystem("ps_custom_m", ParticleSystemNoiseQuality.Medium, 2, false, true, false, ParticleSystemSimulationSpace.Custom, ParticleSystemRingBufferMode.Disabled);
            try
            {
                var mn = psNative.main;
                mn.customSimulationSpace = customSpace.transform;
                mn.startLifetime = 0.05f;
                mn.emitterVelocityMode = ParticleSystemEmitterVelocityMode.Custom;
                mn.emitterVelocity = new Vector3(2f, -1f, 3f);

                var mm = psManaged.main;
                mm.customSimulationSpace = customSpace.transform;
                mm.startLifetime = 0.05f;
                mm.emitterVelocityMode = ParticleSystemEmitterVelocityMode.Custom;
                mm.emitterVelocity = new Vector3(2f, -1f, 3f);

                var ivn = psNative.inheritVelocity;
                ivn.enabled = true;
                ivn.mode = ParticleSystemInheritVelocityMode.Initial;
                ivn.curve = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 1f, 1f, 0.2f));
                var ivm = psManaged.inheritVelocity;
                ivm.enabled = true;
                ivm.mode = ParticleSystemInheritVelocityMode.Initial;
                ivm.curve = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 1f, 1f, 0.2f));

                var subN = psNative.subEmitters;
                subN.enabled = true;
                subN.AddSubEmitter(childNative, ParticleSystemSubEmitterType.Death, ParticleSystemSubEmitterProperties.InheritNothing);
                var subM = psManaged.subEmitters;
                subM.enabled = true;
                subM.AddSubEmitter(childManaged, ParticleSystemSubEmitterType.Death, ParticleSystemSubEmitterProperties.InheritNothing);

                ParticleNative.ForceManagedFallback = false;
                psNative.Emit(40);
                psNative.Simulate(0.03f, withChildren: false, restart: false, fixedTimeStep: false);
                psNative.Simulate(0.03f, withChildren: false, restart: false, fixedTimeStep: false);

                ParticleNative.ForceManagedFallback = true;
                psManaged.Emit(40);
                psManaged.Simulate(0.03f, withChildren: false, restart: false, fixedTimeStep: false);
                psManaged.Simulate(0.03f, withChildren: false, restart: false, fixedTimeStep: false);

                Assert.Equal(psManaged.particleCount, psNative.particleCount);
                Assert.Equal(childManaged.particleCount, childNative.particleCount);
                Assert.True(childNative.particleCount > 0, "expected Death sub-emitter children");
                for (int i = 0; i < childNative.particleCount; i++)
                    AssertVec3Near(childManaged.m_Particles[i].m_Position, childNative.m_Particles[i].m_Position, 1e-4f, $"deathChild[{i}].pos");
            }
            finally
            {
                ParticleNative.ForceManagedFallback = false;
                Object.DestroyImmediate(psNative.gameObject);
                Object.DestroyImmediate(psManaged.gameObject);
                Object.DestroyImmediate(childNativeGo);
                Object.DestroyImmediate(childManagedGo);
                Object.DestroyImmediate(customSpace);
            }
        }

        [Fact]
        public void NativeMatchesManagedForInheritCurrentFlagKilledOrphanTrailAndPackedCurves()
        {
            Assert.True(ParticleNative.HasNative);

            // 1. InheritVelocityMode.Current + weighted Bezier + stepped (+/-Inf) + Loop/PingPong wrap modes.
            var weightedBezier = new AnimationCurve(
                new Keyframe(0.1f, 0.2f, 0f, 3.5f, 0.2f, 0.7f) { weightedMode = WeightedMode.Out },
                new Keyframe(0.6f, 1.4f, -2.0f, 0f, 0.6f, 0.25f) { weightedMode = WeightedMode.In })
            { preWrapMode = WrapMode.Loop, postWrapMode = WrapMode.PingPong };
            var steppedPos = new AnimationCurve(
                new Keyframe(0f, 0.5f, 0f, float.PositiveInfinity),
                new Keyframe(0.5f, 2.0f, 0f, float.NegativeInfinity),
                new Keyframe(1f, -1.0f, 0f, 0f));

            var psN = CreateRichSystem("ps_edge_n", ParticleSystemNoiseQuality.Medium, 2, false, false, false, ParticleSystemSimulationSpace.World, ParticleSystemRingBufferMode.Disabled);
            var psM = CreateRichSystem("ps_edge_m", ParticleSystemNoiseQuality.Medium, 2, false, false, false, ParticleSystemSimulationSpace.World, ParticleSystemRingBufferMode.Disabled);
            try
            {
                foreach (var ps in new[] { psN, psM })
                {
                    var m = ps.main;
                    m.emitterVelocityMode = ParticleSystemEmitterVelocityMode.Custom;
                    m.emitterVelocity = new Vector3(4f, -2f, 1.5f);
                    var iv = ps.inheritVelocity;
                    iv.enabled = true;
                    iv.mode = ParticleSystemInheritVelocityMode.Current;
                    iv.curve = new ParticleSystem.MinMaxCurve(1f, weightedBezier);
                    var f = ps.forceOverLifetime;
                    f.enabled = true;
                    f.randomized = false;
                    f.x = new ParticleSystem.MinMaxCurve(1f, weightedBezier);
                    f.y = new ParticleSystem.MinMaxCurve(1f, steppedPos);
                    f.z = new ParticleSystem.MinMaxCurve(1f, weightedBezier);
                }

                ParticleNative.ForceManagedFallback = false;
                psN.Emit(64);
                psN.Simulate(0.025f, false, false, false);
                psN.Simulate(0.025f, false, false, false);

                ParticleNative.ForceManagedFallback = true;
                psM.Emit(64);
                psM.Simulate(0.025f, false, false, false);
                psM.Simulate(0.025f, false, false, false);

                Assert.Equal(psM.particleCount, psN.particleCount);
                for (int i = 0; i < psN.particleCount; i++)
                {
                    AssertVec3Near(psM.m_Particles[i].m_Position, psN.m_Particles[i].m_Position, 5e-5f, $"edge[{i}].pos");
                    AssertVec3Near(psM.m_Particles[i].m_Velocity, psN.m_Particles[i].m_Velocity, 5e-5f, $"edge[{i}].vel");
                    AssertVec3Near(psM.m_Particles[i].m_AnimatedVelocity, psN.m_Particles[i].m_AnimatedVelocity, 1e-4f, $"edge[{i}].animVel");
                }
            }
            finally
            {
                ParticleNative.ForceManagedFallback = false;
                Object.DestroyImmediate(psN.gameObject);
                Object.DestroyImmediate(psM.gameObject);
            }

            // 2. FlagKilled (with and without Death sub-emitter) and FlagOrphanTrail carriers.
            var childNGo = new GameObject("killed_child_n");
            var childMGo = new GameObject("killed_child_m");
            var childN = childNGo.AddComponent<ParticleSystem>();
            var childM = childMGo.AddComponent<ParticleSystem>();
            childN.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            childM.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
            childN.useAutoRandomSeed = false; childN.randomSeed = 900u;
            childM.useAutoRandomSeed = false; childM.randomSeed = 900u;
            childN.emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 1) });
            childM.emission.SetBursts(new[] { new ParticleSystem.Burst(0f, 1) });

            var kpN = CreateRichSystem("ps_kill_n", ParticleSystemNoiseQuality.Low, 1, false, false, false, ParticleSystemSimulationSpace.Local, ParticleSystemRingBufferMode.Disabled);
            var kpM = CreateRichSystem("ps_kill_m", ParticleSystemNoiseQuality.Low, 1, false, false, false, ParticleSystemSimulationSpace.Local, ParticleSystemRingBufferMode.Disabled);
            try
            {
                foreach (var ps in new[] { kpN, kpM })
                {
                    var em = ps.emission; em.enabled = false;
                    var tr = ps.trails;
                    tr.enabled = true;
                    tr.mode = ParticleSystemTrailMode.PerParticle;
                    tr.dieWithParticles = false;
                    tr.lifetime = 0.5f;
                    tr.minVertexDistance = 0.01f;
                }
                var subN = kpN.subEmitters;
                subN.enabled = true;
                subN.AddSubEmitter(childN, ParticleSystemSubEmitterType.Death, ParticleSystemSubEmitterProperties.InheritNothing);
                var subM = kpM.subEmitters;
                subM.enabled = true;
                subM.AddSubEmitter(childM, ParticleSystemSubEmitterType.Death, ParticleSystemSubEmitterProperties.InheritNothing);

                ParticleNative.ForceManagedFallback = false;
                kpN.Emit(8);
                kpN.Simulate(0.02f, false, false, false);
                kpN.m_Particles[0].m_Flags |= ParticleSystem.Particle.FlagKilled;
                kpN.m_Particles[1].m_Lifetime = 0.005f;
                kpN.m_Particles[1].m_Flags &= ~ParticleSystem.Particle.FlagAgeInitialized;
                kpN.Simulate(0.02f, false, false, false); // kills slot 0 & ages out slot 1 -> creates orphan trail carriers
                kpN.Simulate(0.6f, false, false, false);  // expires orphan trail carriers

                ParticleNative.ForceManagedFallback = true;
                kpM.Emit(8);
                kpM.Simulate(0.02f, false, false, false);
                kpM.m_Particles[0].m_Flags |= ParticleSystem.Particle.FlagKilled;
                kpM.m_Particles[1].m_Lifetime = 0.005f;
                kpM.m_Particles[1].m_Flags &= ~ParticleSystem.Particle.FlagAgeInitialized;
                kpM.Simulate(0.02f, false, false, false);
                kpM.Simulate(0.6f, false, false, false);

                Assert.Equal(kpM.particleCount, kpN.particleCount);
                Assert.Equal(childM.particleCount, childN.particleCount);
                Assert.True(childN.particleCount > 0);
                for (int i = 0; i < childN.particleCount; i++)
                    AssertVec3Near(childM.m_Particles[i].m_Position, childN.m_Particles[i].m_Position, 1e-4f, $"killChild[{i}].pos");
            }
            finally
            {
                ParticleNative.ForceManagedFallback = false;
                Object.DestroyImmediate(kpN.gameObject);
                Object.DestroyImmediate(kpM.gameObject);
                Object.DestroyImmediate(childNGo);
                Object.DestroyImmediate(childMGo);
            }
        }

        [Fact]
        public void NoiseEnabledDoesNotPrematurelyInitializePlaybackRandomWhenNoParticleMoves()
        {
            Assert.True(ParticleNative.HasNative);
            var goN = new GameObject("ps_noinit_n");
            var goM = new GameObject("ps_noinit_m");
            goN.SetActive(false);
            goM.SetActive(false);
            var psN = goN.AddComponent<ParticleSystem>();
            var psM = goM.AddComponent<ParticleSystem>();
            try
            {
                foreach (var ps in new[] { psN, psM })
                {
                    var main = ps.main;
                    main.playOnAwake = false;
                    main.ringBufferMode = ParticleSystemRingBufferMode.PauseUntilReplaced;
                    ps.gameObject.SetActive(true);
                    var em = ps.emission;
                    em.enabled = false;
                    var noise = ps.noise;
                    noise.enabled = true;
                    noise.quality = ParticleSystemNoiseQuality.High;
                    var p = new ParticleSystem.Particle
                    {
                        position = Vector3.zero,
                        velocity = Vector3.one,
                        startLifetime = 1f,
                        remainingLifetime = 0.001f,
                        startSize = 1f,
                        randomSeed = 123u,
                    };
                    ps.SetParticles(new[] { p }, 1);
                    ps.m_Particles[0].m_Flags |= ParticleSystem.Particle.FlagKilled;
                }

                // Neither system has initialized playback random yet; the sole particle is FlagKilled
                // so Move()/NoiseVelocity() must not run and must not flip m_InitialRandomReady.
                Assert.False(psN.m_InitialRandomReady);
                Assert.False(psM.m_InitialRandomReady);

                ParticleNative.ForceManagedFallback = false;
                psN.Step(0.02f, 0f);
                ParticleNative.ForceManagedFallback = true;
                psM.Step(0.02f, 0f);

                Assert.Equal(psM.m_InitialRandomReady, psN.m_InitialRandomReady);
                Assert.False(psN.m_InitialRandomReady);
                Assert.Equal(0, psN.particleCount);
            }
            finally
            {
                ParticleNative.ForceManagedFallback = false;
                Object.DestroyImmediate(goN);
                Object.DestroyImmediate(goM);
            }
        }

        [Fact]
        public void ScaleBenchmark_25SystemsBy1000Particles_NoiseVelocitySize()
        {
            Assert.True(ParticleNative.HasNative);
            const int systemCount = 25;
            const int particlesPerSystem = 1000;
            const int frames = 10;

            var systems = new ParticleSystem[systemCount];
            try
            {
                for (int s = 0; s < systemCount; s++)
                {
                    var go = new GameObject($"bench_ps_{s}");
                    var ps = go.AddComponent<ParticleSystem>();
                    ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                    ps.useAutoRandomSeed = false;
                    ps.randomSeed = (uint)(1000 + s);
                    var main = ps.main;
                    main.maxParticles = particlesPerSystem;
                    main.startLifetime = 10f;
                    main.startSpeed = 2f;
                    var emission = ps.emission;
                    emission.enabled = false;
                    var vel = ps.velocityOverLifetime;
                    vel.enabled = true;
                    vel.x = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0.2f, 1f, 0.8f));
                    vel.y = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 0.5f, 1f, 0.5f));
                    vel.z = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, -0.3f, 1f, -0.3f));
                    var size = ps.sizeOverLifetime;
                    size.enabled = true;
                    size.size = new ParticleSystem.MinMaxCurve(1f, AnimationCurve.Linear(0f, 1f, 1f, 0.2f));
                    var noise = ps.noise;
                    noise.enabled = true;
                    noise.quality = ParticleSystemNoiseQuality.High;
                    noise.frequency = 0.7f;
                    noise.octaveCount = 3;
                    noise.strength = 1.5f;
                    noise.scrollSpeed = 0.5f;
                    ps.Emit(particlesPerSystem);
                    systems[s] = ps;
                }

                // Warmup both paths.
                ParticleNative.ForceManagedFallback = true;
                systems[0].Simulate(0.016f, false, false, false);
                ParticleNative.ForceManagedFallback = false;
                systems[0].Simulate(0.016f, false, false, false);

                ParticleNative.ForceManagedFallback = true;
                var swManaged = Stopwatch.StartNew();
                for (int f = 0; f < frames; f++)
                    for (int s = 0; s < systemCount; s++)
                        systems[s].Simulate(0.016f, false, false, false);
                swManaged.Stop();

                ParticleNative.ForceManagedFallback = false;
                var swNative = Stopwatch.StartNew();
                for (int f = 0; f < frames; f++)
                    for (int s = 0; s < systemCount; s++)
                        systems[s].Simulate(0.016f, false, false, false);
                swNative.Stop();

                double managedMsPerFrame = swManaged.Elapsed.TotalMilliseconds / frames;
                double nativeMsPerFrame = swNative.Elapsed.TotalMilliseconds / frames;
                double speedup = managedMsPerFrame / Math.Max(nativeMsPerFrame, 0.001);
                m_Output.WriteLine($"25x1000 particles (3D 3-oct Noise+Vel+Size): managed={managedMsPerFrame:F2} ms/f, native={nativeMsPerFrame:F2} ms/f, speedup={speedup:F1}x");
                // Verify all systems remained active with finite positions rather than asserting
                // wall-clock timing that can flake under heavy CI CPU contention.
                for (int s = 0; s < systemCount; s++)
                {
                    Assert.Equal(particlesPerSystem, systems[s].particleCount);
                    Assert.True(float.IsFinite(systems[s].m_Particles[0].m_Position.x));
                }
            }
            finally
            {
                ParticleNative.ForceManagedFallback = false;
                for (int s = 0; s < systemCount; s++)
                    if (systems[s] != null) Object.DestroyImmediate(systems[s].gameObject);
            }
        }

        [Fact]
        public void UpdateAllParallelBatchMatchesManagedIncludingBirthSubEmittersAndRingPause()
        {
            Assert.True(ParticleNative.HasStepBatch, "libunbound_world ParticleApi v3 batch simulation should be loaded");

            static (ParticleSystem.Particle[][] parentParticles, ParticleSystem.Particle[] birthChildParticles) RunScenario(bool forceManaged)
            {
                var objects = new System.Collections.Generic.List<GameObject>();
                var parents = new ParticleSystem[6];
                ParticleSystem birthChild = null;
                try
                {
                    ParticleNative.ForceManagedFallback = forceManaged;

                    var childGo = new GameObject("BirthChild");
                    objects.Add(childGo);
                    birthChild = childGo.AddComponent<ParticleSystem>();
                    birthChild.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                    birthChild.useAutoRandomSeed = false;
                    birthChild.randomSeed = 7777u;
                    var childMain = birthChild.main;
                    childMain.playOnAwake = false;
                    childMain.maxParticles = 4096;
                    childMain.startLifetime = 2f;
                    childMain.startSpeed = 1.5f;
                    var childEm = birthChild.emission;
                    childEm.enabled = true;
                    childEm.rateOverTime = 20f;

                    for (int s = 0; s < parents.Length; s++)
                    {
                        var go = new GameObject($"BatchParent_{s}");
                        objects.Add(go);
                        var ps = go.AddComponent<ParticleSystem>();
                        ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                        ps.useAutoRandomSeed = false;
                        ps.randomSeed = (uint)(1001 + s * 37);
                        var main = ps.main;
                        main.playOnAwake = false;
                        main.loop = true;
                        main.maxParticles = 256;
                        main.startLifetime = s == 2 ? 0.03f : 1.5f;
                        main.startSpeed = 2f;
                        main.gravityModifier = 0.5f;
                        main.cullingMode = ParticleSystemCullingMode.AlwaysSimulate;
                        if (s == 2) main.ringBufferMode = ParticleSystemRingBufferMode.PauseUntilReplaced;
                        var em = ps.emission;
                        em.enabled = false;
                        var force = ps.forceOverLifetime;
                        force.enabled = true;
                        force.randomized = true;
                        force.x = new ParticleSystem.MinMaxCurve(-1f, 2f);
                        var noise = ps.noise;
                        noise.enabled = true;
                        noise.quality = ParticleSystemNoiseQuality.Medium;
                        noise.strength = 1.2f;
                        noise.frequency = 0.6f;
                        if (s == 0)
                        {
                            var sub = ps.subEmitters;
                            sub.enabled = true;
                            sub.AddSubEmitter(birthChild, ParticleSystemSubEmitterType.Birth, ParticleSystemSubEmitterProperties.InheritNothing);
                        }
                        ps.Play(false);
                        ps.Emit(48);
                        parents[s] = ps;
                    }

                    float prevDt = Time.s_DeltaTime;
                    float prevUnscaled = Time.s_UnscaledDeltaTime;
                    try
                    {
                        Time.s_DeltaTime = 0.016f;
                        Time.s_UnscaledDeltaTime = 0.016f;
                        for (int frame = 0; frame < 6; frame++)
                        {
                            Time.s_FrameCount++;
                            ParticleSystemManager.UpdateAll();
                            ParticleSystemManager.EndUpdateAll();
                        }
                    }
                    finally
                    {
                        Time.s_DeltaTime = prevDt;
                        Time.s_UnscaledDeltaTime = prevUnscaled;
                    }

                    var outParents = new ParticleSystem.Particle[parents.Length][];
                    for (int s = 0; s < parents.Length; s++)
                    {
                        var buf = new ParticleSystem.Particle[parents[s].particleCount];
                        parents[s].GetParticles(buf);
                        outParents[s] = buf;
                    }
                    var outChild = new ParticleSystem.Particle[birthChild.particleCount];
                    birthChild.GetParticles(outChild);
                    return (outParents, outChild);
                }
                finally
                {
                    ParticleNative.ForceManagedFallback = false;
                    foreach (var go in objects)
                        if (go != null) Object.DestroyImmediate(go);
                }
            }

            var (managedParents, managedChild) = RunScenario(forceManaged: true);
            var (nativeParents, nativeChild) = RunScenario(forceManaged: false);

            Assert.True(nativeChild.Length > 0, "Birth sub-emitter should have emitted particles");
            Assert.Equal(managedChild.Length, nativeChild.Length);
            for (int i = 0; i < managedChild.Length; i++)
            {
                Assert.Equal(managedChild[i].position.x, nativeChild[i].position.x, 4);
                Assert.Equal(managedChild[i].position.y, nativeChild[i].position.y, 4);
                Assert.Equal(managedChild[i].position.z, nativeChild[i].position.z, 4);
                Assert.Equal(managedChild[i].remainingLifetime, nativeChild[i].remainingLifetime, 4);
            }

            for (int s = 0; s < managedParents.Length; s++)
            {
                Assert.Equal(managedParents[s].Length, nativeParents[s].Length);
                for (int i = 0; i < managedParents[s].Length; i++)
                {
                    Assert.Equal(managedParents[s][i].position.x, nativeParents[s][i].position.x, 4);
                    Assert.Equal(managedParents[s][i].position.y, nativeParents[s][i].position.y, 4);
                    Assert.Equal(managedParents[s][i].position.z, nativeParents[s][i].position.z, 4);
                    Assert.Equal(managedParents[s][i].velocity.x, nativeParents[s][i].velocity.x, 4);
                    Assert.Equal(managedParents[s][i].velocity.y, nativeParents[s][i].velocity.y, 4);
                    Assert.Equal(managedParents[s][i].velocity.z, nativeParents[s][i].velocity.z, 4);
                    Assert.Equal(managedParents[s][i].remainingLifetime, nativeParents[s][i].remainingLifetime, 4);
                }
            }
        }

        [Fact]
        public void TryPrepareBatchStepRejectsNanAndInfiniteDeltaTime()
        {
            var go = new GameObject("NanInfBatchStepGuard");
            float prevDt = Time.s_DeltaTime;
            float prevUnscaled = Time.s_UnscaledDeltaTime;
            try
            {
                var ps = go.AddComponent<ParticleSystem>();
                ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                var main = ps.main;
                main.playOnAwake = false;
                main.startLifetime = 2f;
                main.startSpeed = 1f;
                main.cullingMode = ParticleSystemCullingMode.AlwaysSimulate;
                ps.Play(false);
                ps.Emit(8);
                Vector3 initialPos = ps.m_Particles[0].m_Position;

                // NaN deltaTime must be rejected without stepping.
                Time.s_DeltaTime = float.NaN;
                Time.s_UnscaledDeltaTime = float.NaN;
                Assert.False(ps.TryPrepareBatchStep(out _, out _, out _, out _));

                // +Infinity deltaTime must be rejected without stepping.
                Time.s_DeltaTime = float.PositiveInfinity;
                Time.s_UnscaledDeltaTime = float.PositiveInfinity;
                Assert.False(ps.TryPrepareBatchStep(out _, out _, out _, out _));

                // NaN simulationSpeed must be rejected without stepping.
                Time.s_DeltaTime = 0.016f;
                Time.s_UnscaledDeltaTime = 0.016f;
                main.simulationSpeed = float.NaN;
                Assert.False(ps.TryPrepareBatchStep(out _, out _, out _, out _));
                Assert.Equal(initialPos, ps.m_Particles[0].m_Position);

                // Positive control: finite positive dt + simulationSpeed succeeds.
                main.simulationSpeed = 1f;
                Assert.True(ps.TryPrepareBatchStep(out float usedDt, out _, out _, out _));
                Assert.Equal(0.016f, usedDt, 5);
                ps.ClearBatchStepState();
            }
            finally
            {
                Time.s_DeltaTime = prevDt;
                Time.s_UnscaledDeltaTime = prevUnscaled;
                Object.DestroyImmediate(go);
            }
        }

        static int s_MockBatchCalls;
        static int s_MockQuadJobs;
        static int s_MockMeshJobs;
        static int s_MockTrailJobs;
        static ulong s_MockFirstMeshHandle;

        [UnmanagedCallersOnly]
        static uint MockBuildAndUploadParticleMeshesBatch(void* reqPtr)
        {
            if (reqPtr == null) return 0;
            ref var req = ref Unsafe.AsRef<NativeParticleMeshBatchRequest>(reqPtr);
            s_MockBatchCalls++;
            int count = (int)req.JobCount;
            for (int i = 0; i < count; i++)
            {
                ref readonly var job = ref req.Jobs[i];
                if (i == 0) s_MockFirstMeshHandle = job.MeshHandle;
                if (job.Kind == NativeParticleMeshBatchJob.KindQuads)
                    s_MockQuadJobs++;
                else if (job.Kind == NativeParticleMeshBatchJob.KindMeshes && job.SourceMeshCount > 0)
                    s_MockMeshJobs++;
                else if (job.Kind == NativeParticleMeshBatchJob.KindTrails && job.TrailInputCount > 0)
                    s_MockTrailJobs++;

                req.OutResults[i] = new NativeParticleMeshResult
                {
                    VertexCount = job.NeededVerts,
                    IndexCount = job.NeededIndices,
                    Center = new Vector3(1f, 2f, 3f),
                };
                req.OutStatus[i] = 1;
            }
            return 1;
        }

        [Fact]
        public void PrepareBatchNativeHandlesQuadsMeshesTrailsZeroActiveAndMultiCameraCacheHits()
        {
            var objects = new System.Collections.Generic.List<GameObject>();
            var prevOverride = Native.s_TestParticleMeshBatchOverride;
            long prevEpoch = FrameBuilder.s_CameraRenderEpoch;
            Mesh triMesh = null;
            try
            {
                s_MockBatchCalls = 0;
                s_MockQuadJobs = 0;
                s_MockMeshJobs = 0;
                s_MockTrailJobs = 0;
                s_MockFirstMeshHandle = 0;

                var mat = Material.Error;
                triMesh = new Mesh
                {
                    vertices = new[] { Vector3.zero, Vector3.right, Vector3.up },
                    triangles = new[] { 0, 1, 2 },
                };

                var camAGo = new GameObject("CamA");
                objects.Add(camAGo);
                var camA = camAGo.AddComponent<Camera>();
                camAGo.transform.position = new Vector3(0f, 0f, -10f);

                var camBGo = new GameObject("CamB");
                objects.Add(camBGo);
                var camB = camBGo.AddComponent<Camera>();
                camBGo.transform.position = new Vector3(5f, 2f, -12f);

                // 1. Quad particle system
                var quadGo = new GameObject("BatchQuad");
                objects.Add(quadGo);
                var quadPs = quadGo.AddComponent<ParticleSystem>();
                var quadR = quadGo.GetComponent<ParticleSystemRenderer>();
                quadR.sharedMaterial = mat;
                quadPs.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                quadPs.Play(false);
                quadPs.Emit(12);

                // 2. Mesh mode particle system
                var meshGo = new GameObject("BatchMesh");
                objects.Add(meshGo);
                var meshPs = meshGo.AddComponent<ParticleSystem>();
                var meshR = meshGo.GetComponent<ParticleSystemRenderer>();
                meshR.renderMode = ParticleSystemRenderMode.Mesh;
                meshR.mesh = triMesh;
                meshR.sharedMaterial = mat;
                meshPs.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                meshPs.Play(false);
                meshPs.Emit(6);

                // 3. Trail particle system
                var trailGo = new GameObject("BatchTrail");
                objects.Add(trailGo);
                var trailPs = trailGo.AddComponent<ParticleSystem>();
                var trailR = trailGo.GetComponent<ParticleSystemRenderer>();
                trailR.sharedMaterial = mat;
                trailR.trailMaterial = mat;
                var tr = trailPs.trails;
                tr.enabled = true;
                tr.ratio = 1f;
                tr.minVertexDistance = 0.01f;
                var trMain = trailPs.main;
                trMain.startSpeed = 4f;
                trMain.startLifetime = 2f;
                trailPs.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                trailPs.Play(false);
                trailPs.Emit(4);
                trailPs.Simulate(0.1f, false, false, false);
                trailPs.Simulate(0.1f, false, false, false);

                // 4. Zero-active particle system (should not dispatch a native job)
                var emptyGo = new GameObject("BatchEmpty");
                objects.Add(emptyGo);
                var emptyPs = emptyGo.AddComponent<ParticleSystem>();
                var emptyR = emptyGo.GetComponent<ParticleSystemRenderer>();
                emptyR.sharedMaterial = mat;
                emptyPs.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);

                var visList = new System.Collections.Generic.List<uint>();
                foreach (var r in new Renderer[] { quadR, meshR, trailR, emptyR })
                {
                    int slot = -1;
                    int cap = RenderRegistry.Renderers.SlotCapacity;
                    for (int s = 0; s < cap; s++)
                    {
                        if (ReferenceEquals(RenderRegistry.Renderers.SlotAt(s), r))
                        {
                            slot = s;
                            break;
                        }
                    }
                    Assert.True(slot >= 0, "renderer must be registered in RenderRegistry");
                    visList.Add((uint)slot);
                }
                var visBuf = visList.ToArray();

                var ctxA = new FrameBuilder.CameraContext
                {
                    Camera = camA,
                    Position = camAGo.transform.position,
                    Forward = Vector3.forward,
                    View = camA.worldToCameraMatrix,
                    Projection = camA.projectionMatrix,
                    Orthographic = false,
                };
                var ctxB = new FrameBuilder.CameraContext
                {
                    Camera = camB,
                    Position = camBGo.transform.position,
                    Forward = Vector3.forward,
                    View = camB.worldToCameraMatrix,
                    Projection = camB.projectionMatrix,
                    Orthographic = false,
                };

                Native.s_TestParticleMeshBatchOverride = &MockBuildAndUploadParticleMeshesBatch;

                // Epoch 1, Camera A: dispatches quad (2: quadPs + trailPs main), mesh (1), trail (1).
                FrameBuilder.s_CameraRenderEpoch = 1001;
                ParticleSystemRenderer.PrepareBatchNative(ctxA, visBuf, visBuf.Length);
                Assert.Equal(1, s_MockBatchCalls);
                Assert.Equal(2, s_MockQuadJobs);
                Assert.Equal(1, s_MockMeshJobs);
                Assert.Equal(1, s_MockTrailJobs);
                ulong handleCamA = s_MockFirstMeshHandle;
                Assert.NotEqual(0UL, handleCamA);

                // Same epoch + same Camera A must hit cache with 0 additional dispatches.
                ParticleSystemRenderer.PrepareBatchNative(ctxA, visBuf, visBuf.Length);
                Assert.Equal(1, s_MockBatchCalls);

                // Different camera (Camera B) on next epoch must miss cache and use distinct per-camera mesh handle.
                FrameBuilder.s_CameraRenderEpoch = 1002;
                ParticleSystemRenderer.PrepareBatchNative(ctxB, visBuf, visBuf.Length);
                Assert.Equal(2, s_MockBatchCalls);
                Assert.NotEqual(handleCamA, s_MockFirstMeshHandle);
            }
            finally
            {
                FrameBuilder.s_CameraRenderEpoch = prevEpoch;
                Native.s_TestParticleMeshBatchOverride = prevOverride;
                if (triMesh != null) Object.DestroyImmediate(triMesh);
                foreach (var go in objects)
                    if (go != null) Object.DestroyImmediate(go);
            }
        }
    }
}
