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
        [InlineData(ParticleSystemCullingMode.AlwaysSimulate, true)]
        [InlineData(ParticleSystemCullingMode.Pause, false)]
        [InlineData(ParticleSystemCullingMode.Automatic, false)]
        public void FrameUpdateDoesNotOverwritePausedEmitterPosition(ParticleSystemCullingMode cullingMode, bool rendererEnabled)
        {
            float savedDelta = Time.s_DeltaTime;
            float savedUnscaled = Time.s_UnscaledDeltaTime;
            var go = new GameObject("paused-world-ps");
            try
            {
                var ps = go.AddComponent<ParticleSystem>();
                var pr = go.GetComponent<ParticleSystemRenderer>();
                pr.enabled = rendererEnabled;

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
    }
}
