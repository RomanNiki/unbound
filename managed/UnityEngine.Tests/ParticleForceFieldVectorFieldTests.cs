using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>A force field's vector field (tests/projects/particlecollision field/*): the stored
    /// velocity relaxes toward the nearest texel times the speed by attraction × 30 × dt, from the
    /// system's second step on, not at all without a positive attraction, unclamped.</summary>
    public class ParticleForceFieldVectorFieldTests
    {
        const int Size = 4;

        static Texture3D Field(Color centre)
        {
            var texture = new Texture3D(Size, Size, Size, TextureFormat.RGBAFloat, false);
            var colors = new Color[Size * Size * Size];
            for (int z = 0; z < Size; z++)
                for (int y = 0; y < Size; y++)
                    for (int x = 0; x < Size; x++)
                        colors[x + Size * (y + Size * z)] = new Color(x / 3f, 1f - y / 3f, .5f * z / 3f, 1f);
            // The texel the field's centre falls in: index (int)(4 × 0.5) = 2 on each axis.
            colors[2 + Size * (2 + Size * 2)] = centre;
            texture.SetPixels(colors);
            texture.Apply();
            return texture;
        }

        static Vector3[] Run(float attraction, Vector3 start, Texture3D texture, System.Action<Texture3D> between = null, float yaw = 0f, bool late = false, float drag = 0f)
        {
            var fieldObject = new GameObject("vector field");
            var systemObject = new GameObject("vector field particles");
            try
            {
                fieldObject.transform.rotation = Quaternion.Euler(0f, yaw, 0f);
                var field = fieldObject.AddComponent<ParticleSystemForceField>();
                field.shape = ParticleSystemForceFieldShape.Box;
                field.endRange = 2f;
                field.directionX = field.directionY = field.directionZ = 0f;
                field.gravity = 0f;
                field.drag = drag;
                field.vectorField = texture;
                field.vectorFieldSpeed = 3f;
                field.vectorFieldAttraction = attraction;
                systemObject.SetActive(false);
                var ps = systemObject.AddComponent<ParticleSystem>();
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                ps.useAutoRandomSeed = false; ps.randomSeed = 3;
                var main = ps.main; main.playOnAwake = false; main.startLifetime = 10; main.startSpeed = 0;
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                var emission = ps.emission; emission.enabled = false;
                var shape = ps.shape; shape.enabled = false;
                var external = ps.externalForces; external.enabled = true;
                systemObject.SetActive(true);
                if (late)
                {
                    // The system's first step, with a particle outside the field, before the measured one.
                    ps.Emit(new ParticleSystem.EmitParams { position = new Vector3(30f, 0, 0), startLifetime = 10 }, 1);
                    ps.Simulate(.02f, false, false, false);
                }
                ps.Emit(new ParticleSystem.EmitParams { position = start, velocity = new Vector3(.5f, 0, 0), startLifetime = 10 }, 1);
                var particles = new ParticleSystem.Particle[2];
                var velocities = new Vector3[3];
                for (int step = 0; step < 3; step++)
                {
                    if (step == 2) between?.Invoke(texture);
                    ps.Simulate(.02f, false, false, false);
                    Assert.Equal(late ? 2 : 1, ps.GetParticles(particles));
                    velocities[step] = particles[late ? 1 : 0].velocity;
                }
                return velocities;
            }
            finally
            {
                Object.DestroyImmediate(systemObject);
                Object.DestroyImmediate(fieldObject);
            }
        }

        static void Near(Vector3 expected, Vector3 actual)
        {
            Assert.Equal(expected.x, actual.x, 4);
            Assert.Equal(expected.y, actual.y, 4);
            Assert.Equal(expected.z, actual.z, 4);
        }

        [Theory]
        [InlineData(1f, .6f)]
        [InlineData(.5f, .3f)]
        [InlineData(2f, 1.2f)] // not clamped
        public void TheVelocityRelaxesTowardTheNearestTexelFromTheSecondStep(float attraction, float factor)
        {
            var v0 = new Vector3(.5f, 0, 0);
            var target = new Vector3(2f, 1f, 1f); // texel (2/3, 1/3, 1/3) × speed 3
            var velocities = Run(attraction, Vector3.zero, Field(new Color(2f / 3f, 1f / 3f, 1f / 3f, 1f)));
            Near(v0, velocities[0]);
            var v1 = v0 + (target - v0) * factor;
            Near(v1, velocities[1]);
            Near(v1 + (target - v1) * factor, velocities[2]);
        }

        [Fact]
        public void NoPositiveAttractionAndOutsideTheFieldLeaveTheVelocity()
        {
            var texture = Field(new Color(2f / 3f, 1f / 3f, 1f / 3f, 1f));
            foreach (var v in Run(0f, Vector3.zero, texture)) Near(new Vector3(.5f, 0, 0), v);
            foreach (var v in Run(1f, new Vector3(3f, 0, 0), texture)) Near(new Vector3(.5f, 0, 0), v);
        }

        [Fact]
        public void AnAppliedChangeOfTheTextureIsSampled()
        {
            var velocities = Run(1f, Vector3.zero, Field(new Color(2f / 3f, 1f / 3f, 1f / 3f, 1f)), texture =>
            {
                var colors = texture.GetPixels();
                colors[2 + Size * (2 + Size * 2)] = new Color(0f, 0f, 0f, 1f);
                texture.SetPixels(colors);
                texture.Apply();
            });
            var v1 = velocities[1];
            Near(v1 + (Vector3.zero - v1) * .6f, velocities[2]);
        }

        [Fact]
        public void AParticleEmittedIntoARunningSystemIsMovedInItsFirstStep()
        {
            var v0 = new Vector3(.5f, 0, 0);
            var velocities = Run(1f, Vector3.zero, Field(new Color(2f / 3f, 1f / 3f, 1f / 3f, 1f)), late: true);
            Near(v0 + (new Vector3(2f, 1f, 1f) - v0) * .6f, velocities[0]);
        }

        [Fact]
        public void ANegativeAttractionDoesNothingAndARotatedFieldTurnsItsVectors()
        {
            var texture = Field(new Color(2f / 3f, 1f / 3f, 1f / 3f, 1f));
            foreach (var v in Run(-1f, Vector3.zero, texture)) Near(new Vector3(.5f, 0, 0), v);
            // (2, 1, 1) turned 90 degrees about y (tests/projects/particlecollision field/rotated).
            var v0 = new Vector3(.5f, 0, 0);
            Near(v0 + (new Vector3(1f, 1f, -2f) - v0) * .6f, Run(1f, Vector3.zero, texture, yaw: 90f)[1]);
        }

        [Fact]
        public void ASystemThatStartsEmptyIsMovedFromItsSecondStep()
        {
            // tests/projects/particlecollision field/rate: rate emission at rest at the field's centre.
            var fieldObject = new GameObject("vector field");
            var systemObject = new GameObject("rate particles");
            try
            {
                var field = fieldObject.AddComponent<ParticleSystemForceField>();
                field.shape = ParticleSystemForceFieldShape.Box;
                field.endRange = 2f;
                field.directionX = field.directionY = field.directionZ = 0f;
                field.gravity = 0f;
                field.vectorField = Field(new Color(2f / 3f, 1f / 3f, 1f / 3f, 1f));
                field.vectorFieldSpeed = 3f;
                field.vectorFieldAttraction = 1f;
                systemObject.SetActive(false);
                var ps = systemObject.AddComponent<ParticleSystem>();
                ps.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                ps.useAutoRandomSeed = false; ps.randomSeed = 5;
                var main = ps.main; main.playOnAwake = false; main.startLifetime = 10; main.startSpeed = 0;
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                var emission = ps.emission; emission.rateOverTime = 50f;
                var shape = ps.shape; shape.enabled = false;
                var external = ps.externalForces; external.enabled = true;
                systemObject.SetActive(true);
                ps.Play();
                var particles = new ParticleSystem.Particle[4];
                ps.Simulate(.02f, true, false, false);
                Assert.Equal(1, ps.GetParticles(particles));
                Near(Vector3.zero, particles[0].velocity);
                ps.Simulate(.02f, true, false, false);
                Assert.Equal(2, ps.GetParticles(particles));
                Near(new Vector3(2f, 1f, 1f) * .6f, particles[0].velocity);
            }
            finally
            {
                Object.DestroyImmediate(systemObject);
                Object.DestroyImmediate(fieldObject);
            }
        }

        sealed class Warnings : ILogHandler
        {
            readonly ILogHandler m_Inner;
            internal readonly System.Collections.Generic.List<string> Logged = new System.Collections.Generic.List<string>();
            internal Warnings(ILogHandler inner) { m_Inner = inner; }
            public void LogFormat(LogType type, Object context, string format, params object[] args)
            {
                if (type == LogType.Warning) Logged.Add(args == null || args.Length == 0 ? format : string.Format(format, args));
                m_Inner.LogFormat(type, context, format, args);
            }
            public void LogException(System.Exception exception, Object context) => m_Inner.LogException(exception, context);
        }

        [Fact]
        public void AVectorFieldWithDragAppliesBothWithoutWarning()
        {
            var handler = Debug.unityLogger.logHandler;
            var warnings = new Warnings(handler);
            Debug.unityLogger.logHandler = warnings;
            try
            {
                var texture = Field(new Color(2f / 3f, 1f / 3f, 1f / 3f, 1f));
                var withDrag = Run(1f, Vector3.zero, texture, drag: .5f);
                // Drag slows along x and the vector field pulls toward the texel on y and z.
                Assert.True(withDrag[2].y > 0.1f, $"expected vector field Y pull, got {withDrag[2]}");
                Assert.True(withDrag[2].z > 0.1f, $"expected vector field Z pull, got {withDrag[2]}");
                Assert.DoesNotContain(warnings.Logged, w => w.Contains("vector field together with drag or rotation"));
            }
            finally { Debug.unityLogger.logHandler = handler; }
        }
    }
}
