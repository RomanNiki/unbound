using System.Collections.Generic;
using System.Linq;
using UnityEngine.Rendering;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("RenderSettings state")]
    public class ReflectionProbeTests
    {
        static ReflectionProbe Probe(string name, Vector3 position, Vector3 size, int importance, Vector3 center = default)
        {
            var go = new GameObject(name);
            go.transform.position = position;
            var probe = go.AddComponent<ReflectionProbe>();
            probe.mode = ReflectionProbeMode.Custom;
            probe.size = size;
            probe.center = center;
            probe.importance = importance;
            probe.customBakedTexture = new Cubemap(4, TextureFormat.RGBA32, false);
            return probe;
        }

        static string Closest(Vector3 position, float scale = 1f, ReflectionProbeUsage usage = ReflectionProbeUsage.BlendProbes)
        {
            var go = new GameObject("R");
            go.transform.position = position;
            go.transform.localScale = Vector3.one * scale;
            using (new BuiltinPathTable().Default(10202, "Cube.fbx", "Cube", 43))
                go.AddComponent<MeshFilter>().sharedMesh = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
            var renderer = go.AddComponent<MeshRenderer>();
            renderer.reflectionProbeUsage = usage;
            var list = new List<ReflectionProbeBlendInfo>();
            renderer.GetClosestReflectionProbes(list);
            Object.DestroyImmediate(go);
            return string.Join("; ", list.Select(b => $"{b.probe.name}:{b.weight:F3}"));
        }

        [Fact]
        public void RenderersReflectTheProbesTheEditorPicks()
        {
            // The 6000.0 Editor's GetClosestReflectionProbes for the same layout.
            var probes = new[]
            {
                Probe("A", Vector3.zero, new Vector3(10, 10, 10), 1),
                Probe("B", new Vector3(4, 0, 0), new Vector3(4, 4, 4), 1),
                Probe("C", new Vector3(-4, 0, 0), new Vector3(4, 4, 4), 2),
                Probe("D", new Vector3(20, 0, 0), new Vector3(4, 4, 4), 0),
                Probe("E", new Vector3(0, 0, 20), new Vector3(4, 4, 4), 0, new Vector3(3, 0, 0)),
            };
            try
            {
                Assert.Equal("A:1.000", Closest(Vector3.zero));
                Assert.Equal("B:0.500; A:0.500", Closest(new Vector3(4, 0, 0)));
                Assert.Equal("B:1.000; A:0.000", Closest(new Vector3(5.5f, 0, 0)));
                Assert.Equal("C:1.000; A:0.000", Closest(new Vector3(-4, 0, 0)));
                Assert.Equal("C:0.296; A:0.704", Closest(new Vector3(-4, 0, 0), 6f));
                Assert.Equal("", Closest(new Vector3(0, 5.6f, 0)));
                Assert.Equal("D:1.000", Closest(new Vector3(21.9f, 0, 0)));
                Assert.Equal("E:1.000", Closest(new Vector3(3, 0, 20)));
                Assert.Equal("", Closest(new Vector3(0, 0, 20)));
                Assert.Equal("B:1.000; A:0.000", Closest(new Vector3(5.5f, 0, 0), 1f, ReflectionProbeUsage.Simple));
                Assert.Equal("", Closest(Vector3.zero, 1f, ReflectionProbeUsage.Off));
                probes[0].intensity = 0.9f;
                Assert.Equal(new Vector4(0.9f, 1f, 0f, 0f), probes[0].textureHDRDecodeValues);
            }
            finally
            {
                foreach (var p in probes) Object.DestroyImmediate(p.gameObject);
            }
        }

        [Fact]
        public void TextureHDRDecodeValuesConvertsIntensityToLinearInLinearColorSpace()
        {
            var prev = QualitySettings.s_ColorSpace;
            var probe = Probe("LinearIntensity", Vector3.zero, new Vector3(4, 4, 4), 1);
            try
            {
                probe.intensity = 0.61f;
                QualitySettings.s_ColorSpace = ColorSpace.Gamma;
                Assert.Equal(0.61f, probe.textureHDRDecodeValues.x, 5);

                QualitySettings.s_ColorSpace = ColorSpace.Linear;
                Assert.Equal(Mathf.GammaToLinearSpace(0.61f), probe.textureHDRDecodeValues.x, 5);
            }
            finally
            {
                QualitySettings.s_ColorSpace = prev;
                Object.DestroyImmediate(probe.gameObject);
            }
        }

        [Fact]
        public void TiedProbesGoByDistanceAndFurtherOnesWeighNothing()
        {
            // tests/projects/reflectionprobes weights.equal.*, weights.three.* (6000.0.71f1).
            var probes = new[]
            {
                Probe("A", Vector3.zero, new Vector3(4, 4, 4), 1),
                Probe("B", new Vector3(2, 0, 0), new Vector3(4, 4, 4), 1),
            };
            try
            {
                Assert.Equal("A:0.500; B:0.500", Closest(new Vector3(1f, 0, 0), 0.5f));
                Assert.Equal("B:0.500; A:0.500", Closest(new Vector3(1.25f, 0, 0), 0.5f));
                Assert.Equal("A:0.667; B:0.333", Closest(Vector3.zero, 0.5f));
                var c = Probe("C", new Vector3(1, 0, 0), new Vector3(3, 3, 3), 1);
                Assert.Equal("A:0.500; C:0.500; B:0.000", Closest(Vector3.zero, 0.5f));
                Assert.Equal("C:0.500; A:0.500; B:0.000", Closest(new Vector3(1f, 0, 0), 0.5f));
                Object.DestroyImmediate(c.gameObject);
            }
            finally
            {
                foreach (var p in probes) Object.DestroyImmediate(p.gameObject);
            }
        }

        [Fact]
        public void ABoxProjectedProbesBoxHoldsTheRenderer()
        {
            // tests/projects/reflectionprobes forward_box: a floor larger than the probe.
            var probe = Probe("A", Vector3.zero, new Vector3(4, 4, 4), 1);
            try
            {
                var floor = new Bounds(new Vector3(1, -1, 0), new Vector3(10, 0, 10));
                var plain = ReflectionProbe.Apply(floor, ReflectionProbeUsage.BlendProbes, null, false);
                Assert.Equal(new Vector4(-2, -2, -2, 1), V(plain, "unity_SpecCube0_BoxMin"));
                probe.boxProjection = true;
                var boxed = ReflectionProbe.Apply(floor, ReflectionProbeUsage.BlendProbes, null, false);
                Assert.Equal(new Vector4(-4, -2, -5, 1), V(boxed, "unity_SpecCube0_BoxMin"));
                Assert.Equal(new Vector4(6, 2, 5, 0), V(boxed, "unity_SpecCube0_BoxMax"));
                // A render pipeline's draw keeps the probe's own box.
                var srp = ReflectionProbe.Apply(floor, ReflectionProbeUsage.BlendProbes, null, true);
                Assert.Equal(-2f, V(srp, "unity_SpecCube0_BoxMin").x);
            }
            finally
            {
                Object.DestroyImmediate(probe.gameObject);
            }
        }

        [Fact]
        public void AProjectsBakedCubeIsReadAgainOnceItsFileIsNotItsSource()
        {
            // A bake's ReflectionProbe-0.exr imported again keeps its GUID: the cube read before
            // is no longer what the file loads to, so the lighting data's reference reads it again
            // (here: a file the project does not have, so none) rather than keep the old texels.
            const string Guid = "6b6b6b6b6b6b6b6b6b6b6b6b6b6b6b6b";
            var stale = new Cubemap(1, TextureFormat.RGBA32, false);
            var previous = Debug.unityLogger.logHandler;
            Debug.unityLogger.logHandler = new Silent();
            try
            {
                RenderSettings.s_Cubemaps[(Guid, 8900000)] = stale;
                Assert.NotSame(stale, RenderSettings.BakedReflection(Guid, 8900000));
            }
            finally
            {
                Debug.unityLogger.logHandler = previous;
                RenderSettings.s_Cubemaps.Remove((Guid, 8900000));
                Object.DestroyImmediate(stale);
            }
        }

        sealed class Silent : ILogHandler
        {
            public void LogFormat(LogType type, Object context, string format, params object[] args) { }
            public void LogException(System.Exception exception, Object context) { }
        }

        [Fact]
        public void AScenesDefaultReflectionIsABlackCubeWithoutOne()
        {
            // The Unity 6000.0.71f1 Editor, tests/projects/realtimegi end-reflection (a scene
            // whose lighting data was made without a sky): a cube of one texel named
            // UnityBlackCube, decoded as it is stored.
            var mode = RenderSettings.defaultReflectionMode;
            var custom = RenderSettings.customReflectionTexture;
            var baked = RenderSettings.s_BakedReflection;
            var serialized = RenderSettings.s_SerializedReflection;
            float intensity = RenderSettings.reflectionIntensity;
            var own = new Cubemap(4, TextureFormat.RGBA32, false);
            try
            {
                RenderSettings.s_BakedReflection = null;
                RenderSettings.s_SerializedReflection = null;
                RenderSettings.customReflectionTexture = null;
                foreach (var source in new[] { DefaultReflectionMode.Skybox, DefaultReflectionMode.Custom })
                {
                    RenderSettings.defaultReflectionMode = source;
                    var black = Assert.IsType<Cubemap>(ReflectionProbe.defaultTexture);
                    Assert.Equal("UnityBlackCube", black.name);
                    Assert.Equal(1, black.width);
                    Assert.Equal(TextureDimension.Cube, black.dimension);
                    // Stored as sRGB (tests/projects/bakeenvironment EnvNoBaking: R8G8B8A8_SRGB in
                    // a project of Linear color space).
                    Assert.False(black.m_Linear);
                    Assert.Equal(TextureFormat.RGBA32, black.format);
                    for (int face = 0; face < 6; face++)
                        Assert.Equal(new Color(0f, 0f, 0f, 0f), black.GetPixel((CubemapFace)face, 0, 0) * new Color(1f, 1f, 1f, 0f));
                    Assert.Equal(new Vector4(1f, 1f, 0f, 0f), ReflectionProbe.defaultTextureHDRDecodeValues);
                }
                // The decode values carry the reflection intensity in the project's color space
                // all the same (6000.0.71f1, tests/projects/indirectspec: 0.25 gives 0.25 in gamma
                // and 0.05087609 in linear).
                RenderSettings.reflectionIntensity = 0.25f;
                float expected = QualitySettings.activeColorSpace == ColorSpace.Linear ? 0.05087609f : 0.25f;
                Assert.Equal(new Vector4(expected, 1f, 0f, 0f), ReflectionProbe.defaultTextureHDRDecodeValues);
                // Control: a scene's own reflection is the default one.
                RenderSettings.customReflectionTexture = own;
                Assert.Same(own, ReflectionProbe.defaultTexture);
                RenderSettings.defaultReflectionMode = DefaultReflectionMode.Skybox;
                RenderSettings.s_BakedReflection = own;
                Assert.Same(own, ReflectionProbe.defaultTexture);
            }
            finally
            {
                RenderSettings.defaultReflectionMode = mode;
                RenderSettings.customReflectionTexture = custom;
                RenderSettings.s_BakedReflection = baked;
                RenderSettings.s_SerializedReflection = serialized;
                RenderSettings.reflectionIntensity = intensity;
                Object.DestroyImmediate(own);
            }
        }

        static Dictionary<int, object> Apply(Vector3 position, ReflectionProbeUsage usage, bool srp) =>
            ReflectionProbe.Apply(new Bounds(position, Vector3.one), usage, null, srp);

        static Vector4 V(Dictionary<int, object> p, string name) => (Vector4)p[Shader.PropertyToID(name)];

        [Fact]
        public void RenderPipelineDrawsGetBlendDistancesAndTheImportanceSign()
        {
            // The URP forward path's per-object constants in the 6000.0 Editor
            // (tests/projects/urp per-object-constants.jsonl).
            var low = Probe("Low", new Vector3(-1.5f, 1, 0), new Vector3(4, 3, 5), 1);
            low.blendDistance = 1f;
            low.boxProjection = true;
            var high = Probe("High", new Vector3(1.5f, 1, 0), new Vector3(4, 3, 5), 2);
            high.blendDistance = 0.5f;
            try
            {
                // Two probes: the more important first, the sign of its importance over the second.
                var both = Apply(new Vector3(0, 0.6f, 0), ReflectionProbeUsage.BlendProbes, true);
                Assert.Equal(new Vector4(-0.5f, -0.5f, -2.5f, 1f), V(both, "unity_SpecCube0_BoxMin"));
                Assert.Equal(new Vector4(3.5f, 2.5f, 2.5f, 0.5f), V(both, "unity_SpecCube0_BoxMax"));
                Assert.Equal(new Vector4(-3.5f, -0.5f, -2.5f, 1f), V(both, "unity_SpecCube1_BoxMin"));
                Assert.Equal(new Vector4(0.5f, 2.5f, 2.5f, 1f), V(both, "unity_SpecCube1_BoxMax"));
                Assert.Equal(new Vector4(-1.5f, 1f, 0f, 1f), V(both, "unity_SpecCube1_ProbePosition"));
                // Simple samples both too: the pipeline's setting decides.
                Assert.Equal(V(both, "unity_SpecCube1_BoxMin"), V(Apply(new Vector3(0, 0.6f, 0), ReflectionProbeUsage.Simple, true), "unity_SpecCube1_BoxMin"));
                // One probe: the second slot is the default reflection over an unbounded box.
                var one = Apply(new Vector3(2.2f, 0.6f, 0), ReflectionProbeUsage.BlendProbes, true);
                Assert.Equal(new Vector4(3.5f, 2.5f, 2.5f, 0.5f), V(one, "unity_SpecCube0_BoxMax"));
                Assert.Equal(new Vector4(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity, 1f), V(one, "unity_SpecCube1_BoxMin"));
                Assert.Equal(new Vector4(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity, 0f), V(one, "unity_SpecCube1_BoxMax"));
                Assert.Equal(Vector4.zero, V(one, "unity_SpecCube1_ProbePosition"));
                // Equally important probes: no dominance (sign 0).
                high.importance = 1;
                var equal = Apply(new Vector3(0, 0.6f, 0), ReflectionProbeUsage.BlendProbes, true);
                Assert.Equal(0f, V(equal, "unity_SpecCube1_BoxMin").w);
                // No probe: nothing per object (the frame's unbounded defaults).
                Assert.Null(Apply(new Vector3(0, 0.6f, -9f), ReflectionProbeUsage.BlendProbes, true));
                Assert.Null(Apply(new Vector3(0, 0.6f, 0), ReflectionProbeUsage.Off, true));
                // Control, the built-in pipeline's layout: no blend distance; Simple keeps one probe.
                high.importance = 2;
                var builtin = Apply(new Vector3(0, 0.6f, 0), ReflectionProbeUsage.BlendProbes, false);
                Assert.Equal(0f, V(builtin, "unity_SpecCube0_BoxMax").w);
                Assert.Equal(0f, V(builtin, "unity_SpecCube1_BoxMin").w);
                var simple = Apply(new Vector3(0, 0.6f, 0), ReflectionProbeUsage.Simple, false);
                Assert.Equal(V(simple, "unity_SpecCube0_BoxMax"), V(simple, "unity_SpecCube1_BoxMax"));
            }
            finally
            {
                Object.DestroyImmediate(low.gameObject);
                Object.DestroyImmediate(high.gameObject);
            }
        }
    }
}
