using System.Collections.Generic;
using System.Text;
using Unbound.Runtime;
using Unbound.Tests;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>
    /// ParticleSystemRenderer's serialized <c>m_ApplyActiveColorSpace</c> flag (default true):
    /// in Linear color space, particles and trails convert vertex colors from gamma to linear
    /// only when <c>m_ApplyActiveColorSpace</c> is enabled; when disabled, vertex colors remain
    /// in gamma space (matching Unity 6000.0.71f1).
    /// </summary>
    public sealed class ParticleApplyActiveColorSpaceTests
    {
        [Fact]
        public void DefaultSerializationAndCopyPreserveApplyActiveColorSpace()
        {
            var go = new GameObject("ps-color-space");
            var clone = new GameObject("ps-color-space-clone");
            try
            {
                go.AddComponent<ParticleSystem>();
                var renderer = go.GetComponent<ParticleSystemRenderer>();
                Assert.True(renderer.m_ApplyActiveColorSpace);

                // Deserializing without m_ApplyActiveColorSpace keeps the default true.
                var empty = UnityYaml.Parse("--- !u!199 &1\nParticleSystemRenderer:\n  m_RenderMode: 0\n")[0].Body;
                renderer.m_ApplyActiveColorSpace = false;
                renderer.ReadSerialized(empty, NullResolver.Instance);
                Assert.True(renderer.m_ApplyActiveColorSpace);

                // Deserializing m_ApplyActiveColorSpace: 0 sets it false, and WriteSerialized / CopyFrom preserve it.
                var off = UnityYaml.Parse("--- !u!199 &1\nParticleSystemRenderer:\n  m_RenderMode: 0\n  m_ApplyActiveColorSpace: 0\n")[0].Body;
                renderer.ReadSerialized(off, NullResolver.Instance);
                Assert.False(renderer.m_ApplyActiveColorSpace);

                var sb = new StringBuilder("--- !u!199 &1\nParticleSystemRenderer:\n");
                var writer = new UnityYamlWriter.Writer(
                    sb,
                    new Dictionary<Object, long>(ReferenceEqualityComparer.Instance),
                    null,
                    null,
                    new AssetDatabaseRuntime.Locations());
                renderer.WriteSerialized(writer);
                Assert.Contains("m_ApplyActiveColorSpace: 0", sb.ToString());

                clone.AddComponent<ParticleSystem>();
                var cloneRenderer = clone.GetComponent<ParticleSystemRenderer>();
                cloneRenderer.CopyFrom(renderer, o => o);
                Assert.False(cloneRenderer.m_ApplyActiveColorSpace);
            }
            finally
            {
                Object.DestroyImmediate(clone);
                Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void BakeMeshRespectsApplyActiveColorSpaceInLinearAndGamma()
        {
            var previousSpace = QualitySettings.activeColorSpace;
            var go = new GameObject("ps-bake-color");
            var camGo = new GameObject("cam");
            var meshOn = new Mesh();
            var meshOff = new Mesh();
            var meshGamma = new Mesh();
            try
            {
                var cam = camGo.AddComponent<Camera>();
                cam.transform.position = new Vector3(0f, 0f, -10f);

                var ps = go.AddComponent<ParticleSystem>();
                var main = ps.main;
                main.playOnAwake = false;
                main.startSpeed = 0f;
                main.startSize = 1f;
                main.startLifetime = 5f;
                // Mid-tone color where gamma (0.5 -> ~128) and linear (~0.214 -> ~55) differ clearly.
                main.startColor = new Color(0.5f, 0.5f, 0.5f, 1f);
                var emission = ps.emission;
                emission.enabled = false;
                ps.Emit(1);

                var renderer = go.GetComponent<ParticleSystemRenderer>();

                QualitySettings.s_ColorSpace = ColorSpace.Linear;
                renderer.m_ApplyActiveColorSpace = true;
                renderer.BakeMesh(meshOn, cam, ParticleSystemBakeMeshOptions.Default);

                renderer.m_ApplyActiveColorSpace = false;
                renderer.BakeMesh(meshOff, cam, ParticleSystemBakeMeshOptions.Default);

                // Control: in Gamma color space, m_ApplyActiveColorSpace = true keeps gamma vertex colors.
                QualitySettings.s_ColorSpace = ColorSpace.Gamma;
                renderer.m_ApplyActiveColorSpace = true;
                renderer.BakeMesh(meshGamma, cam, ParticleSystemBakeMeshOptions.Default);

                var cOn = meshOn.colors32;
                var cOff = meshOff.colors32;
                var cGamma = meshGamma.colors32;
                Assert.True(cOn.Length >= 4);
                Assert.True(cOff.Length >= 4);
                Assert.True(cGamma.Length >= 4);

                // Linear conversion lowers 0.5 sRGB (~128) to ~0.214 linear (~55).
                Assert.InRange(cOn[0].r, (byte)50, (byte)60);
                // With m_ApplyActiveColorSpace = false in Linear space, color stays in gamma (~128).
                Assert.InRange(cOff[0].r, (byte)125, (byte)130);
                // Gamma control matches m_ApplyActiveColorSpace = false.
                Assert.Equal(cGamma[0], cOff[0]);
            }
            finally
            {
                QualitySettings.s_ColorSpace = previousSpace;
                Object.DestroyImmediate(meshGamma);
                Object.DestroyImmediate(meshOff);
                Object.DestroyImmediate(meshOn);
                Object.DestroyImmediate(camGo);
                Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void BakeTrailsMeshRespectsApplyActiveColorSpaceInLinearAndGamma()
        {
            var previousSpace = QualitySettings.activeColorSpace;
            var go = new GameObject("ps-trail-color");
            var camGo = new GameObject("cam");
            var trailOn = new Mesh();
            var trailOff = new Mesh();
            var trailGamma = new Mesh();
            try
            {
                var cam = camGo.AddComponent<Camera>();
                cam.transform.position = new Vector3(0f, 0f, -10f);

                var ps = go.AddComponent<ParticleSystem>();
                var main = ps.main;
                main.playOnAwake = false;
                main.startSpeed = 4f;
                main.startSize = 1f;
                main.startLifetime = 5f;
                main.startColor = new Color(0.5f, 0.5f, 0.5f, 1f);
                var emission = ps.emission;
                emission.enabled = false;
                var trails = ps.trails;
                trails.enabled = true;
                trails.ratio = 1f;
                trails.lifetime = 1f;
                trails.minVertexDistance = 0.05f;
                trails.inheritParticleColor = true;
                trails.colorOverLifetime = Color.white;
                trails.colorOverTrail = Color.white;

                ps.Emit(1);
                for (int i = 0; i < 6; i++) ps.Simulate(0.05f, false, false, false);

                var renderer = go.GetComponent<ParticleSystemRenderer>();
                QualitySettings.s_ColorSpace = ColorSpace.Linear;

                renderer.m_ApplyActiveColorSpace = true;
                renderer.BakeTrailsMesh(trailOn, cam, ParticleSystemBakeMeshOptions.Default);

                renderer.m_ApplyActiveColorSpace = false;
                renderer.BakeTrailsMesh(trailOff, cam, ParticleSystemBakeMeshOptions.Default);

                // Control: in Gamma color space, m_ApplyActiveColorSpace = true keeps gamma vertex colors.
                QualitySettings.s_ColorSpace = ColorSpace.Gamma;
                renderer.m_ApplyActiveColorSpace = true;
                renderer.BakeTrailsMesh(trailGamma, cam, ParticleSystemBakeMeshOptions.Default);

                var cOn = trailOn.colors32;
                var cOff = trailOff.colors32;
                var cGamma = trailGamma.colors32;
                Assert.True(cOn.Length >= 4);
                Assert.True(cOff.Length >= 4);
                Assert.True(cGamma.Length >= 4);
                Assert.InRange(cOn[0].r, (byte)50, (byte)60);
                Assert.InRange(cOff[0].r, (byte)125, (byte)130);
                Assert.Equal(cGamma[0], cOff[0]);
            }
            finally
            {
                QualitySettings.s_ColorSpace = previousSpace;
                Object.DestroyImmediate(trailGamma);
                Object.DestroyImmediate(trailOff);
                Object.DestroyImmediate(trailOn);
                Object.DestroyImmediate(camGo);
                Object.DestroyImmediate(go);
            }
        }

        sealed class NullResolver : IReferenceResolver
        {
            internal static readonly NullResolver Instance = new NullResolver();
            public Object Resolve(ObjectRef reference, System.Type expectedType) => null;
        }
    }
}
