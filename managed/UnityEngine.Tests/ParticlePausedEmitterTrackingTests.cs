using System;
using Unbound.Runtime;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    /// <summary>
    /// Frame updates must not overwrite a paused particle system's tracked emitter position
    /// (whether visible or culled). Matches Unity 6000.0.71f1: scripts that pause a World-space
    /// system, temporarily reposition it to call <see cref="ParticleSystem.Simulate"/>, and then
    /// restore its transform must not see interpolated teleport emission on the next Simulate step.
    /// </summary>
    public sealed class ParticlePausedEmitterTrackingTests
    {
        [Theory]
        [InlineData(ParticleSystemCullingMode.AlwaysSimulate, true, false)]
        [InlineData(ParticleSystemCullingMode.Pause, false, false)]
        [InlineData(ParticleSystemCullingMode.Pause, true, true)]
        [InlineData(ParticleSystemCullingMode.PauseAndCatchup, true, true)]
        public void FrameUpdateDoesNotOverwritePausedEmitterPosition(
            ParticleSystemCullingMode cullingMode, bool rendererEnabled, bool expectCulledOffscreen)
        {
            float savedDelta = Time.s_DeltaTime;
            float savedUnscaled = Time.s_UnscaledDeltaTime;
            var go = new GameObject("paused-world-ps");
            try
            {
                var ps = go.AddComponent<ParticleSystem>();
                var pr = go.GetComponent<ParticleSystemRenderer>();
                pr.enabled = rendererEnabled;
                if (expectCulledOffscreen)
                {
                    pr.SetVisible(false);
                    Assert.False(pr.isVisible);
                }

                var main = ps.main;
                main.playOnAwake = false;
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                main.cullingMode = cullingMode;
                main.startSpeed = 0f;
                main.startLifetime = 5f;
                main.startSize = 1f;
                main.maxParticles = 100;

                var shape = ps.shape;
                shape.enabled = false;

                var emission = ps.emission;
                emission.enabled = true;
                emission.rateOverTime = 600f;
                emission.rateOverDistance = 0f;

                var originPos = new Vector3(-90f, -370f, 90f);
                var scaledPos = new Vector3(-9f, -37f, 9f);

                go.transform.position = originPos;
                ps.Clear();
                ps.Pause();

                // Prime emitter position at scaledPos with a zero-delta Simulate, then restore transform.
                go.transform.position = scaledPos;
                ps.Simulate(0f, false, false, false);
                go.transform.position = originPos;

                // Simulate engine frame updates while paused and sitting at originPos.
                Time.s_DeltaTime = 1f / 60f;
                Time.s_UnscaledDeltaTime = 1f / 60f;
                ParticleSystemManager.UpdateAll();
                ParticleSystemManager.UpdateAll();

                // Next manual Simulate at scaledPos must emit right at scaledPos (no interpolation from originPos).
                go.transform.position = scaledPos;
                ps.Simulate(1f / 60f, false, false, false);
                go.transform.position = originPos;

                var particles = new ParticleSystem.Particle[64];
                int count = ps.GetParticles(particles);
                Assert.True(count >= 5, $"Expected at least 5 emitted particles, got {count}");
                for (int i = 0; i < count; i++)
                {
                    float dist = Vector3.Distance(particles[i].position, scaledPos);
                    Assert.True(dist < 1e-3f, $"Particle {i} drifted to {particles[i].position} (dist={dist}) instead of {scaledPos}");
                }

                // Control: moving the simulated position between Simulate calls DOES interpolate emitted particles.
                var nextScaledPos = scaledPos + new Vector3(10f, 0f, 0f);
                ps.Clear();
                go.transform.position = nextScaledPos;
                ps.Simulate(1f / 60f, false, false, false);
                int movedCount = ps.GetParticles(particles);
                Assert.True(movedCount >= 5);
                bool anyBetween = false;
                for (int i = 0; i < movedCount; i++)
                {
                    if (particles[i].position.x > scaledPos.x + 0.5f && particles[i].position.x < nextScaledPos.x - 0.5f)
                        anyBetween = true;
                }
                Assert.True(anyBetween, "Control failed: expected particles interpolated between scaledPos and nextScaledPos");
            }
            finally
            {
                Time.s_DeltaTime = savedDelta;
                Time.s_UnscaledDeltaTime = savedUnscaled;
                Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void StoppedEmptySystemTracksPositionAcrossFramesBeforeReplay()
        {
            float savedDelta = Time.s_DeltaTime;
            float savedUnscaled = Time.s_UnscaledDeltaTime;
            var go = new GameObject("stopped-world-ps");
            try
            {
                var ps = go.AddComponent<ParticleSystem>();
                var main = ps.main;
                main.playOnAwake = false;
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                main.cullingMode = ParticleSystemCullingMode.AlwaysSimulate;
                main.startSpeed = 0f;
                main.startLifetime = 2f;
                main.startSize = 1f;
                main.maxParticles = 200;

                var shape = ps.shape;
                shape.enabled = false;

                var emission = ps.emission;
                emission.enabled = true;
                emission.rateOverTime = 600f;
                emission.rateOverDistance = 10f;

                var inherit = ps.inheritVelocity;
                inherit.enabled = true;
                inherit.mode = ParticleSystemInheritVelocityMode.Initial;
                inherit.curveMultiplier = 1f;

                var posA = new Vector3(0f, 0f, 0f);
                var posB = new Vector3(50f, 0f, 0f);
                Time.s_DeltaTime = 1f / 60f;
                Time.s_UnscaledDeltaTime = 1f / 60f;

                // Play at posA, then stop & clear so the system is stopped-empty (not paused).
                go.transform.position = posA;
                ps.Play();
                ParticleSystemManager.UpdateAll();
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                Assert.False(ps.isPlaying);
                Assert.False(ps.isPaused);
                Assert.Equal(0, ps.particleCount);

                // Move to posB across idle stopped frames so emitter tracking stays synced to posB.
                go.transform.position = posB;
                ParticleSystemManager.UpdateAll();
                ParticleSystemManager.UpdateAll();

                // Replaying at posB must emit right at posB with zero inherited teleport velocity
                // and no spurious rateOverDistance burst from posA -> posB.
                ps.Play();
                ParticleSystemManager.UpdateAll();

                var particles = new ParticleSystem.Particle[200];
                int count = ps.GetParticles(particles);
                Assert.InRange(count, 5, 15);
                for (int i = 0; i < count; i++)
                {
                    float dist = Vector3.Distance(particles[i].position, posB);
                    Assert.True(dist < 1e-3f, $"Replay particle {i} smeared to {particles[i].position} instead of {posB}");
                    Assert.True(particles[i].velocity.magnitude < 1e-3f, $"Replay particle {i} inherited stale velocity {particles[i].velocity}");
                }
            }
            finally
            {
                Time.s_DeltaTime = savedDelta;
                Time.s_UnscaledDeltaTime = savedUnscaled;
                Object.DestroyImmediate(go);
            }
        }
    }
}
