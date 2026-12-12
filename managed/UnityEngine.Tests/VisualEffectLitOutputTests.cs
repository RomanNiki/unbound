using System;
using System.Collections.Generic;
using Unbound.Runtime;
using Unbound.Runtime.Vfx;
using UnityEngine.Rendering;
using UnityEngine.VFX;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>Outputs of meshes and what an effect's renderer takes from its asset: with the
    /// simulation tests' effects (their helpers build the compiled graphs).</summary>
    public partial class VisualEffectSimulationTests
    {
        [Fact]
        public void AMeshOutputDrawsAnInstanceForEachParticleOfEachSubmeshItsMaskNames()
        {
            var shader = UnityEditor.ShaderUtil.CreateShaderAsset("Shader \"Tests/VfxMeshes\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForwardOnly\" } } } }");
            var material = new Material(shader);
            // Three submeshes of a triangle each.
            var mesh = new Mesh { vertices = new Vector3[9], subMeshCount = 3 };
            for (int i = 0; i < 3; i++) mesh.SetTriangles(new[] { 3 * i, 3 * i + 1, 3 * i + 2 }, i);
            var single = new Mesh { vertices = new Vector3[3], triangles = new[] { 0, 1, 2 } };
            var effect = Running(WithOutput(VFXTaskType.ParticleMeshOutput, material, new[] { VFXValueType.Mesh, VFXValueType.Uint32 },
                new VFXMapping("mesh", 1), new VFXMapping("subMeshMask", 2)));
            var eye = new GameObject("eye").AddComponent<Camera>();
            try
            {
                using var warnings = new Warnings();
                Assert.True(effect.TryGetComponent<VFXRenderer>(out var renderer));
                var camera = new FrameBuilder.CameraContext { Camera = eye, Position = new Vector3(0f, 0f, -10f), Forward = Vector3.forward };
                var draws = new List<FrameBuilder.DrawItem>();
                (int Submesh, uint Instances, ulong Mesh)[] Drawn(Mesh of, uint mask)
                {
                    effect.Values.SetObject(1, of);
                    effect.Values.SetWord(2, mask);
                    draws.Clear();
                    renderer.CollectDraws(camera, draws);
                    var drawn = new (int, uint, ulong)[draws.Count];
                    for (int i = 0; i < drawn.Length; i++)
                    {
                        Assert.Same(material, draws[i].Material);
                        Assert.Same(renderer, draws[i].Renderer);
                        // Instances of the mesh's own indices: none of a buffer's.
                        Assert.Equal((0ul, 0u), (draws[i].Setup.Value.Indices, draws[i].Setup.Value.IndexCount));
                        drawn[i] = (draws[i].Submesh, draws[i].Setup.Value.Instances, draws[i].Mesh);
                    }
                    return drawn;
                }
                // Nothing before the first step.
                Assert.Empty(Drawn(mesh, 0xffffffffu));
                Counts(effect, 4);
                ulong handle = mesh.Sync();
                // Every submesh, in the submeshes' order, each an instance per particle.
                Assert.Equal(new[] { (0, 4u, handle), (1, 4u, handle), (2, 4u, handle) }, Drawn(mesh, 0xffffffffu));
                Assert.Equal(new[] { (0, 4u, handle), (2, 4u, handle) }, Drawn(mesh, 0b101u));
                Assert.Equal(new[] { (1, 4u, handle) }, Drawn(mesh, 0b10u));
                // No submesh named, only ones the mesh does not have, no mesh, a destroyed one: no draw.
                Assert.Empty(Drawn(mesh, 0u));
                Assert.Empty(Drawn(mesh, 0xfffffff8u));
                Assert.Empty(Drawn(null, 0xffffffffu));
                Assert.Equal(new[] { (0, 4u, single.Sync()) }, Drawn(single, 0xffffffffu));
                Assert.Empty(Drawn(single, 0b110u));
                Object.DestroyImmediate(single);
                Assert.Empty(Drawn(single, 0xffffffffu));
                Assert.DoesNotContain(warnings.Messages, m => m.Contains("not drawn"));
            }
            finally
            {
                Object.DestroyImmediate(effect.gameObject);
                Object.DestroyImmediate(eye.gameObject);
                Object.DestroyImmediate(mesh);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void AnEffectsRendererCastsShadowsAndWritesMotionVectorsAsItsAssetsGraphCompiled()
        {
            var casting = Counting(30f);
            casting.m_Data.ShadowCastingMode = ShadowCastingMode.On;
            casting.m_Data.MotionVectorGenerationMode = MotionVectorGenerationMode.Object;
            casting.m_Settings.Renderer.receiveShadows = true;
            // What the asset saves of these two is not what its renderer takes.
            var plain = Counting(30f);
            plain.m_Settings.Renderer.shadowCastingMode = ShadowCastingMode.TwoSided;
            plain.m_Settings.Renderer.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;
            var effect = new GameObject("effect").AddComponent<VisualEffect>();
            try
            {
                Assert.True(effect.TryGetComponent<VFXRenderer>(out var renderer));
                (ShadowCastingMode, bool, MotionVectorGenerationMode) Asked() => (renderer.shadowCastingMode, renderer.receiveShadows, renderer.motionVectorGenerationMode);
                Assert.Equal((ShadowCastingMode.Off, false, MotionVectorGenerationMode.Camera), Asked());
                effect.visualEffectAsset = casting;
                Assert.Equal((ShadowCastingMode.On, true, MotionVectorGenerationMode.Object), Asked());
                // A renderer that casts shadows is in every light's list of casters: there too
                // it is culled by its own bounds, like a mesh's, not taken wherever it is.
                Assert.True(FrameBuilder.Culler.TrustsBounds(renderer));
                effect.visualEffectAsset = plain;
                Assert.Equal((ShadowCastingMode.Off, false, MotionVectorGenerationMode.Camera), Asked());
                effect.visualEffectAsset = casting;
                effect.visualEffectAsset = null;
                Assert.Equal((ShadowCastingMode.Off, false, MotionVectorGenerationMode.Camera), Asked());
                // A setter of an object takes one: none is refused whatever the name, and so
                // is an engine object that was destroyed.
                Assert.Equal("m", Assert.Throws<ArgumentNullException>(() => effect.SetMesh("Shape", null)).ParamName);
                Assert.Equal("t", Assert.Throws<ArgumentNullException>(() => effect.SetTexture("Nothing", null)).ParamName);
                Assert.Equal("c", Assert.Throws<ArgumentNullException>(() => effect.SetAnimationCurve("Nothing", null)).ParamName);
                Assert.Equal("g", Assert.Throws<ArgumentNullException>(() => effect.SetGradient("Nothing", null)).ParamName);
                var gone = new Mesh();
                Object.DestroyImmediate(gone);
                Assert.Throws<MissingReferenceException>(() => effect.SetMesh("Shape", gone));
                var goneTexture = new Texture2D(2, 2);
                Object.DestroyImmediate(goneTexture);
                Assert.Throws<MissingReferenceException>(() => effect.SetTexture("Nothing", goneTexture));
                // A name the effect does not have is no error with an object.
                var live = new Mesh();
                effect.SetMesh("Nothing", live);
                Object.DestroyImmediate(live);

                // The renderer lists the materials of the graph's outputs: by their sort
                // priority, and in the systems' and tasks' order where that is the same.
                Assert.Empty(renderer.sharedMaterials);
                var shader = UnityEditor.ShaderUtil.CreateShaderAsset("Shader \"Tests/VfxListed\" { SubShader { Pass { } } }");
                Material Named(string name) => new Material(shader) { name = name };
                Material a = Named("a"), b = Named("b"), c = Named("c"), d = Named("d");
                var listed = Counting(30f);
                VFXEditorTaskDesc Output(int priority) => new VFXEditorTaskDesc { type = VFXTaskType.ParticleQuadOutput, parameters = new[] { new VFXMapping("sortPriority", priority) } };
                listed.m_Data.Systems[0].tasks = new[] { new VFXEditorTaskDesc { type = VFXTaskType.ConstantRateSpawner }, new VFXEditorTaskDesc { type = VFXTaskType.ParticleQuadOutput } };
                listed.m_Data.Systems[1].tasks = new[] { new VFXEditorTaskDesc { type = VFXTaskType.Update }, Output(1), Output(-2), Output(1) };
                listed.m_Data.Processors = new[] { new Object[] { null, a }, new Object[] { null, b, c, d } };
                effect.visualEffectAsset = listed;
                Assert.Equal(new[] { c, a, b, d }, renderer.sharedMaterials);
                effect.visualEffectAsset = null;
                Assert.Empty(renderer.sharedMaterials);
                foreach (var material in new[] { a, b, c, d }) Object.DestroyImmediate(material);
                Object.DestroyImmediate(shader);
            }
            finally
            {
                Object.DestroyImmediate(effect.gameObject);
            }
        }
    }

    [Collection("RenderSettings state")]
    public sealed class VisualEffectLightProbesTests
    {
        [Fact]
        public void AnEffectsRendererBindsLightProbesAcrossModesAndAnchor()
        {
            var previousProbes = LightmapSettings.lightProbes;
            var previousStrategy = GraphicsSettings.lightProbeOutsideHullStrategy;
            var effect = new GameObject("vfx probes").AddComponent<VisualEffect>();
            var anchorGo = new GameObject("vfx anchor");
            int shArId = Shader.PropertyToID("unity_SHAr");
            int ownId = Shader.PropertyToID("_VfxOwnProbeTestProp");
            try
            {
                Assert.True(effect.TryGetComponent<VFXRenderer>(out var renderer));
                Assert.Equal(LightProbeUsage.Off, renderer.lightProbeUsage);

                // Two distinct probe clusters: red at x <= -1, blue at x >= +1.
                const string json = @"{
                    ""positions"": [-2,0,-1, -2,0,1, -2,2,-1, -2,2,1,  2,0,-1, 2,0,1, 2,2,-1, 2,2,1],
                    ""coefficients"": [
                        1,0,0,0,0,0,0,0,0, 0,0,0,0,0,0,0,0,0, 0,0,0,0,0,0,0,0,0,
                        1,0,0,0,0,0,0,0,0, 0,0,0,0,0,0,0,0,0, 0,0,0,0,0,0,0,0,0,
                        1,0,0,0,0,0,0,0,0, 0,0,0,0,0,0,0,0,0, 0,0,0,0,0,0,0,0,0,
                        1,0,0,0,0,0,0,0,0, 0,0,0,0,0,0,0,0,0, 0,0,0,0,0,0,0,0,0,
                        0,0,0,0,0,0,0,0,0, 0,0,0,0,0,0,0,0,0, 1,0,0,0,0,0,0,0,0,
                        0,0,0,0,0,0,0,0,0, 0,0,0,0,0,0,0,0,0, 1,0,0,0,0,0,0,0,0,
                        0,0,0,0,0,0,0,0,0, 0,0,0,0,0,0,0,0,0, 1,0,0,0,0,0,0,0,0,
                        0,0,0,0,0,0,0,0,0, 0,0,0,0,0,0,0,0,0, 1,0,0,0,0,0,0,0,0
                    ],
                    ""hullRays"": [],
                    ""tetrahedra"": []
                }";
                var probes = LightProbes.FromJson(System.Text.Json.JsonDocument.Parse(json).RootElement);
                LightmapSettings.lightProbes = probes;
                var own = new Dictionary<int, object> { [ownId] = 42f };
                var keywords = new List<string>();

                using (DrawPropertyPool.Begin())
                {
                    using (TestRelease.Pin("6000.0.71f1"))
                    {
                        // LightProbeUsage.Off: preserves draw properties without binding per-draw SH.
                        effect.transform.position = new Vector3(-2f, 1f, 0f);
                        var off = FrameBuilder.ApplyRendererLighting(renderer, null, own, keywords, lightmaps: true, probes: true, proxyVolumes: false, srp: true);
                        Assert.Same(own, off);
                        Assert.False(off.ContainsKey(shArId));

                        // LightProbeUsage.BlendProbes on the red side binds red SH and preserves VFX own properties.
                        renderer.lightProbeUsage = LightProbeUsage.BlendProbes;
                        var left = FrameBuilder.ApplyRendererLighting(renderer, null, own, keywords, lightmaps: true, probes: true, proxyVolumes: false, srp: true);
                        Assert.Equal(42f, left[ownId]);
                        var leftAr = (Vector4)left[shArId];
                        var leftAb = (Vector4)left[Shader.PropertyToID("unity_SHAb")];
                        Assert.True(leftAr.w > 0.2f && leftAb.w < 0.01f, $"expected red SH at left, got Ar.w={leftAr.w} Ab.w={leftAb.w}");

                        // Moving the VFX emitter to the blue side updates interpolated SH.
                        effect.transform.position = new Vector3(2f, 1f, 0f);
                        var right = FrameBuilder.ApplyRendererLighting(renderer, null, own, keywords, lightmaps: true, probes: true, proxyVolumes: false, srp: true);
                        var rightAr = (Vector4)right[shArId];
                        var rightAb = (Vector4)right[Shader.PropertyToID("unity_SHAb")];
                        Assert.True(rightAb.w > 0.2f && rightAr.w < 0.01f, $"expected blue SH at right, got Ar.w={rightAr.w} Ab.w={rightAb.w}");

                        // probeAnchor overrides the emitter's bounds center.
                        effect.transform.position = new Vector3(-2f, 1f, 0f);
                        anchorGo.transform.position = new Vector3(2f, 1f, 0f);
                        renderer.probeAnchor = anchorGo.transform;
                        var anchored = FrameBuilder.ApplyRendererLighting(renderer, null, own, keywords, lightmaps: true, probes: true, proxyVolumes: false, srp: true);
                        Assert.True(((Vector4)anchored[Shader.PropertyToID("unity_SHAb")]).w > 0.2f);
                        renderer.probeAnchor = null;

                        // LightProbeUsage.UseProxyVolume without proxyVolumes (as in URP 17) falls back to BlendProbes.
                        renderer.lightProbeUsage = LightProbeUsage.UseProxyVolume;
                        var lppvFallback = FrameBuilder.ApplyRendererLighting(renderer, null, own, keywords, lightmaps: true, probes: true, proxyVolumes: false, srp: true);
                        Assert.True(((Vector4)lppvFallback[shArId]).w > 0.2f);

                        // LightProbeUsage.CustomProvided on VFXRenderer binds zero SH (black): VFX outputs
                        // draw with their own property sheets rather than Renderer.SetPropertyBlock.
                        renderer.lightProbeUsage = LightProbeUsage.CustomProvided;
                        var customSh = new SphericalHarmonicsL2();
                        customSh.AddAmbientLight(new Color(0f, 1f, 0f, 1f));
                        var mpb = new MaterialPropertyBlock();
                        mpb.CopySHCoefficientArraysFrom(new[] { customSh });
                        renderer.SetPropertyBlock(mpb);
                        var custom = FrameBuilder.ApplyRendererLighting(renderer, null, own, keywords, lightmaps: true, probes: true, proxyVolumes: false, srp: true);
                        Assert.Equal(42f, custom[ownId]);
                        Assert.Equal(Vector4.zero, (Vector4)custom[shArId]);
                        Assert.Equal(Vector4.zero, (Vector4)custom[Shader.PropertyToID("unity_SHAg")]);
                        Assert.Equal(Vector4.zero, (Vector4)custom[Shader.PropertyToID("unity_SHAb")]);

                        // Outside probe AABB: kLightProbeUseAmbientProbe keeps the ambient probe; switching to
                        // kLightProbeSearchTetrahedralHull interpolates from the probe hull.
                        renderer.lightProbeUsage = LightProbeUsage.BlendProbes;
                        effect.transform.position = new Vector3(-6f, 1f, 0f);
                        GraphicsSettings.lightProbeOutsideHullStrategy = LightProbeOutsideHullStrategy.kLightProbeUseAmbientProbe;
                        var outsideAmbient = FrameBuilder.ApplyRendererLighting(renderer, null, own, keywords, lightmaps: true, probes: true, proxyVolumes: false, srp: true);
                        Assert.Same(own, outsideAmbient);
                        Assert.False(outsideAmbient.ContainsKey(shArId));

                        GraphicsSettings.lightProbeOutsideHullStrategy = LightProbeOutsideHullStrategy.kLightProbeSearchTetrahedralHull;
                        var outsideSearch = FrameBuilder.ApplyRendererLighting(renderer, null, own, keywords, lightmaps: true, probes: true, proxyVolumes: false, srp: true);
                        Assert.True(((Vector4)outsideSearch[shArId]).w > 0.2f);
                        GraphicsSettings.lightProbeOutsideHullStrategy = LightProbeOutsideHullStrategy.kLightProbeUseAmbientProbe;

                        // Non-finite renderer bounds fall back cleanly to origin without NaN SH.
                        renderer.bounds = new Bounds(new Vector3(float.NaN, 0f, 0f), Vector3.one);
                        var nanSafe = FrameBuilder.ApplyRendererLighting(renderer, null, own, keywords, lightmaps: true, probes: true, proxyVolumes: false, srp: true);
                        Assert.True(float.IsFinite(((Vector4)nanSafe[shArId]).w));
                        renderer.ResetBounds();
                    }

                    // Unmeasured release family keeps VFXRenderer unbound.
                    effect.transform.position = new Vector3(-2f, 1f, 0f);
                    using (TestRelease.Pin(TestRelease.Unmeasured))
                    {
                        var unmeasured = FrameBuilder.ApplyRendererLighting(renderer, null, own, keywords, lightmaps: true, probes: true, proxyVolumes: false, srp: true);
                        Assert.Same(own, unmeasured);
                    }
                }
            }
            finally
            {
                GraphicsSettings.lightProbeOutsideHullStrategy = previousStrategy;
                LightmapSettings.lightProbes = previousProbes;
                Object.DestroyImmediate(effect.gameObject);
                Object.DestroyImmediate(anchorGo);
            }
        }
    }
}
