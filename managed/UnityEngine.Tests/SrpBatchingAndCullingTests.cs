using System;
using System.Collections.Generic;
using System.Text.Json;
using Unity.Profiling;
using UnityEngine.Rendering;
using Unbound.Runtime;
using Unbound.Runtime.Profiling;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>Regression tests and controls for SRP Batcher variant grouping, pass-scoped
    /// keywords, default batch-layer filtering, rootless static-batch native bounds, and
    /// SpeedTree shared-asset GPU instancing.</summary>
    [Collection("Frames")]
    public class SrpBatchingAndCullingTests : IDisposable
    {
        readonly List<Object> m_Owned = new List<Object>();
        readonly bool m_PrevSrpBatcher;
        readonly RenderPipelineAsset m_PrevPipelineAsset;
        readonly FrameBuilder.IDrawSource[] m_PrevSources;

        public SrpBatchingAndCullingTests()
        {
            m_PrevSrpBatcher = GraphicsSettings.useScriptableRenderPipelineBatching;
            m_PrevPipelineAsset = GraphicsSettings.defaultRenderPipeline;
            m_PrevSources = FrameBuilder.Sources.ToArray();
            FrameBuilder.Sources.Clear();
            StaticBatchingUtility.ResetDomainState();
        }

        T Track<T>(T obj) where T : Object
        {
            if (obj != null) m_Owned.Add(obj);
            return obj;
        }

        public void Dispose()
        {
            for (int i = m_Owned.Count - 1; i >= 0; i--)
                if (m_Owned[i] != null) Object.DestroyImmediate(m_Owned[i]);
            m_Owned.Clear();
            FrameBuilder.Sources.Clear();
            FrameBuilder.Sources.AddRange(m_PrevSources);
            LightmapSettings.Reset();
            StaticBatchingUtility.ResetDomainState();
            GraphicsSettings.useScriptableRenderPipelineBatching = m_PrevSrpBatcher;
            GraphicsSettings.defaultRenderPipeline = m_PrevPipelineAsset;
            GfxStream.Flush();
        }

        sealed class DummyPipeline : RenderPipeline
        {
            protected override void Render(ScriptableRenderContext context, Camera[] cameras) { }
        }

        sealed class DummyPipelineAsset : RenderPipelineAsset
        {
            protected override RenderPipeline CreatePipeline() => new DummyPipeline();
        }

        sealed class CallbackDispose : IDisposable
        {
            readonly Action m_Action;
            internal CallbackDispose(Action action) => m_Action = action;
            public void Dispose() => m_Action();
        }

        Mesh MakeQuadMesh()
        {
            var mesh = Track(new Mesh
            {
                name = "SrpTestQuad",
                vertices = new[]
                {
                    new Vector3(-0.5f, -0.5f, 0f),
                    new Vector3(0.5f, -0.5f, 0f),
                    new Vector3(0.5f, 0.5f, 0f),
                    new Vector3(-0.5f, 0.5f, 0f),
                },
                uv = new[]
                {
                    new Vector2(0f, 0f),
                    new Vector2(1f, 0f),
                    new Vector2(1f, 1f),
                    new Vector2(0f, 1f),
                },
                triangles = new[] { 0, 1, 2, 0, 2, 3 },
            });
            mesh.RecalculateBounds();
            return mesh;
        }

        Camera MakeCamera()
        {
            var go = Track(new GameObject("SrpTestCam"));
            go.transform.position = new Vector3(0f, 0f, -10f);
            go.transform.rotation = Quaternion.identity;
            var cam = go.AddComponent<Camera>();
            cam.nearClipPlane = 0.1f;
            cam.farClipPlane = 100f;
            return cam;
        }

        IDisposable MockPassesAndDecls(string[][] pass0Keywords, string[][] pass1Keywords, bool instancing = true)
        {
            var prevPassCall = ShaderPassInfo.s_CallForTests;
            var prevDeclCall = ShaderDeclarations.s_CallForTests;
            var prevDeclFrame = ShaderDeclarations.s_FrameForTests;
            ShaderPassInfo.ResetForTests();
            ShaderDeclarations.ResetForTests();
            ShaderDeclarations.s_FrameForTests = 1;

            ShaderPassInfo.s_CallForTests = name => JsonSerializer.Serialize(new
            {
                shader = name,
                found = true,
                tags = new Dictionary<string, string>(),
                dependencies = new Dictionary<string, string>(),
                passes = new[]
                {
                    new { name = "ShadowCaster", tags = new Dictionary<string, string> { ["LightMode"] = "ShadowCaster" } },
                    new { name = "UniversalForward", tags = new Dictionary<string, string> { ["LightMode"] = "UniversalForward" } },
                },
            });

            ShaderDeclarations.s_CallForTests = (method, name) => JsonSerializer.Serialize(new
            {
                found = true,
                subshaders_known = true,
                subshaders = new[]
                {
                    new
                    {
                        tags = Array.Empty<string[]>(),
                        lod = 100,
                        runs = true,
                        passes = new object[]
                        {
                            new
                            {
                                name = "ShadowCaster",
                                tags = new[] { new[] { "LightMode", "ShadowCaster" } },
                                instancing,
                                keyword_sets = pass0Keywords,
                            },
                            new
                            {
                                name = "UniversalForward",
                                tags = new[] { new[] { "LightMode", "UniversalForward" } },
                                instancing,
                                keyword_sets = pass1Keywords,
                            },
                        },
                    },
                },
            });

            return new CallbackDispose(() =>
            {
                ShaderPassInfo.ResetForTests();
                ShaderPassInfo.s_CallForTests = prevPassCall;
                ShaderDeclarations.s_CallForTests = prevDeclCall;
                ShaderDeclarations.s_FrameForTests = prevDeclFrame;
                ShaderDeclarations.ResetForTests();
            });
        }

        static (int Draws, int InstancedBatches) ScanStream(ReadOnlySpan<byte> buf)
        {
            int draws = 0;
            int instancedBatches = 0;
            int pos = 0;
            while (pos < buf.Length)
            {
                byte op = buf[pos++];
                switch (op)
                {
                    case 6: // CameraOp
                    {
                        uint flags = BitConverter.ToUInt32(buf.Slice(pos + 128, 4));
                        pos += 132 + ((flags & 512) != 0 ? 8 : 0);
                        break;
                    }
                    case 8: pos += 5; break; // KeywordOp
                    case 9: // DrawOp
                    {
                        draws++;
                        pos += 24 + 64 + 16 + 8;
                        byte flags = buf[pos++];
                        pos += 16;
                        if ((flags & 32) == 0)
                        {
                            uint n = BitConverter.ToUInt32(buf.Slice(pos, 4));
                            pos += 4;
                            for (uint i = 0; i < n; i++) pos = SkipProperty(buf, pos);
                        }
                        break;
                    }
                    case 16: // PassTagsOp
                    {
                        uint n = BitConverter.ToUInt32(buf.Slice(pos, 4));
                        pos += 4 + (int)n * 4;
                        break;
                    }
                    case 44: // DefineStringOp: id(4) + len(4) + utf8
                    {
                        uint len = BitConverter.ToUInt32(buf.Slice(pos + 4, 4));
                        pos += 8 + (int)len;
                        break;
                    }
                    case 45: // InstancedBatchOp
                    {
                        uint count = BitConverter.ToUInt32(buf.Slice(pos, 4));
                        byte flags = buf[pos + 4];
                        pos += 5;
                        int floats = (int)count * 16;
                        if ((flags & 1) != 0) floats += (int)count * 4;
                        if ((flags & 2) != 0) floats += (int)count * 2;
                        if ((flags & 4) != 0) floats += (int)count * 4;
                        pos += floats * 4;
                        instancedBatches++;
                        break;
                    }
                    case 46: pos += 12; break; // DrawIndexRangeOp
                    case 47: pos += 1; break;  // SrpBatchingOp
                    default:
                        throw new InvalidOperationException($"Unexpected opcode {op} at offset {pos - 1} (len={buf.Length})");
                }
            }
            return (draws, instancedBatches);
        }

        static int SkipProperty(ReadOnlySpan<byte> buf, int pos)
        {
            pos += 4; // interned name id
            byte kind = buf[pos++];
            return kind switch
            {
                0 => pos + 4,       // FloatKind
                1 => pos + 16,      // VectorKind
                2 => pos + 8 + 16,  // TextureKind
                3 => pos + 4,       // IntKind
                4 => pos + 64,      // MatrixKind
                5 => pos + 8,       // BufferKind
                6 or 8 => pos + 4 + 4 + (int)BitConverter.ToUInt32(buf.Slice(pos + 4, 4)) * (int)BitConverter.ToUInt32(buf.Slice(pos, 4)) * 4,
                7 => pos + 12,      // ImageKind
                9 => pos + 4,       // ArrayRefKind
                _ => throw new InvalidOperationException($"Unexpected property kind {kind} at {pos - 1}"),
            };
        }

        [Fact]
        public void FilteringSettings_BatchLayerMask_Bit0_GatesNonBrgRenderersAndQueuedDraws()
        {
            using var mock = MockPassesAndDecls(null, null);
            var cam = MakeCamera();
            var mesh = MakeQuadMesh();
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/BatchLayerMask\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var mat = Track(new Material(shader) { renderQueue = 2000 });

            var go = Track(new GameObject("LayerObj"));
            go.transform.position = Vector3.zero;
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterial = mat;

            var data = new CullingData { Camera = cam };
            data.Visible.Add(mr);
            data.QueuedVisible.Add(new Immediate.QueuedMesh
            {
                Mesh = mesh,
                Submesh = 0,
                Matrix = Matrix4x4.identity,
                Material = mat,
                Layer = 0,
                RenderingLayerMask = 1u,
                Lighting = new ImmediateLighting { Cast = ShadowCastingMode.On },
            });

            var passNames = new List<ShaderTagId> { new ShaderTagId("UniversalForward") };
            var drawing = new DrawingSettings(new ShaderTagId("UniversalForward"), new SortingSettings(cam) { criteria = SortingCriteria.CommonOpaque });

            using (TestRelease.Pin(TestRelease.Measured))
            {
                // Bit 0 cleared (e.g. BatchLayer.InstanceCullingIndirectMask = 1 << 28):
                // non-BRG MeshRenderer and Graphics.DrawMesh draws must both be excluded.
                var indirectOnly = new FilteringSettings(RenderQueueRange.opaque) { batchLayerMask = 1u << 28 };
                GfxStream.Flush();
                FrameBuilder.DrawRendererList(data, drawing, indirectOnly, passNames);
                var excluded = ScanStream(GfxStream.Recorded);
                Assert.Equal(0, excluded.Draws);

                // Control: bit 0 set includes both MeshRenderer and Graphics.DrawMesh.
                var defaultLayer = new FilteringSettings(RenderQueueRange.opaque) { batchLayerMask = 1u };
                GfxStream.Flush();
                FrameBuilder.DrawRendererList(data, drawing, defaultLayer, passNames);
                var included = ScanStream(GfxStream.Recorded);
                Assert.Equal(2, included.Draws);
            }

            // Control under unmeasured release: non-BRG renderers remain un-gated by batchLayerMask.
            using (TestRelease.Pin(TestRelease.Unmeasured))
            {
                var indirectOnly = new FilteringSettings(RenderQueueRange.opaque) { batchLayerMask = 1u << 28 };
                GfxStream.Flush();
                FrameBuilder.DrawRendererList(data, drawing, indirectOnly, passNames);
                var unmeasured = ScanStream(GfxStream.Recorded);
                Assert.Equal(2, unmeasured.Draws);
            }
        }

        [Fact]
        public void RootlessStaticBatchedRenderer_UsesBakedWorldBounds_OutsideDynamicList()
        {
            var mesh = MakeQuadMesh();
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/StaticBounds\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var mat = Track(new Material(shader) { renderQueue = 2000 });

            // Rootless static batching (staticBatchRoot == null).
            var a = Track(new GameObject("StaticA"));
            a.transform.position = new Vector3(2f, 0f, 0f);
            a.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mrA = a.AddComponent<MeshRenderer>();
            mrA.sharedMaterial = mat;

            var b = Track(new GameObject("StaticB"));
            b.transform.position = new Vector3(5f, 0f, 0f);
            b.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mrB = b.AddComponent<MeshRenderer>();
            mrB.sharedMaterial = mat;

            StaticBatchingUtility.Combine(new[] { a, b }, null);
            Assert.True(mrA.isPartOfStaticBatch);
            Assert.True(RenderWorldNative.UsesStaticBakedWorldBounds(mrA));
            Assert.False(RenderWorldNative.IsDynamicBoundsRenderer(mrA));
            uint flagsA = RenderWorldNative.ComputeFlags(mrA, dynamicBounds: false, trustsBounds: true, trustsShadowBounds: true, meshLikeShadow: true);
            Assert.NotEqual(0u, flagsA & RenderWorldNative.FlagWorldBoundsOverride);
            Assert.Equal(0u, flagsA & RenderWorldNative.FlagDynamicBounds);

            // Control 1: mutating localBounds / bounds overrides on a rootless static-batched renderer updates BoundsFast.
            var customLocal = new Bounds(new Vector3(1f, 2f, 3f), new Vector3(4f, 4f, 4f));
            mrA.localBounds = customLocal;
            Assert.Equal(new Vector3(3f, 2f, 3f), mrA.BoundsFast.center);
            mrA.ResetLocalBounds();
            Assert.Equal(new Vector3(2f, 0f, 0f), mrA.BoundsFast.center);

            // Control 2: movable static batch root stays dynamic so moving the root updates world bounds.
            var root = Track(new GameObject("MovableRoot"));
            var c = Track(new GameObject("StaticC"));
            c.transform.SetParent(root.transform, false);
            c.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mrC = c.AddComponent<MeshRenderer>();
            mrC.sharedMaterial = mat;
            var d = Track(new GameObject("StaticD"));
            d.transform.SetParent(root.transform, false);
            d.transform.localPosition = new Vector3(3f, 0f, 0f);
            d.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mrD = d.AddComponent<MeshRenderer>();
            mrD.sharedMaterial = mat;

            StaticBatchingUtility.Combine(new[] { c, d }, root);
            Assert.True(mrC.isPartOfStaticBatch);
            Assert.False(RenderWorldNative.UsesStaticBakedWorldBounds(mrC));
            Assert.True(RenderWorldNative.IsDynamicBoundsRenderer(mrC));
        }

        [Fact]
        public void SpeedTreeWind_SharedAssetTrees_AutoInstanceAndReuseProperties()
        {
            using var mock = MockPassesAndDecls(null, null, instancing: true);
            var cam = MakeCamera();
            var mesh = MakeQuadMesh();
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/TreeInstancing\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } HLSLPROGRAM\n#pragma multi_compile_instancing\nENDHLSL } } }"));
            var mat = Track(new Material(shader) { renderQueue = 2000, enableInstancing = true });

            var config = new SpeedTreeWindConfig9
            {
                strengthResponse = 1f,
                directionResponse = 1f,
                treeExtentX = 1f,
                treeExtentY = 2f,
                treeExtentZ = 1f,
                importScale = 1f,
                doShared = 1,
            };
            var assetA = Track(new SpeedTreeWindAsset(1, config));
            var assetB = Track(new SpeedTreeWindAsset(1, config));

            var wzGo = Track(new GameObject("DirWind"));
            var wz = wzGo.AddComponent<WindZone>();
            wz.mode = WindZoneMode.Directional;
            wz.windMain = 0.5f;

            var data = new CullingData { Camera = cam };
            var renderers = new MeshRenderer[4];
            for (int i = 0; i < 4; i++)
            {
                var go = Track(new GameObject($"Tree_{i}"));
                go.transform.position = new Vector3(i * 1.5f - 2f, 0f, 0f);
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = mat;
                var tree = go.AddComponent<Tree>();
                tree.windAsset = assetA;
                renderers[i] = mr;
                data.Visible.Add(mr);
            }

            SpeedTreeWindSystem.Update();
            Assert.True(SpeedTreeWindSystem.TryGetBatchWindKey(renderers[0], out var k0, out bool d0, out bool m0));
            Assert.True(SpeedTreeWindSystem.TryGetBatchWindKey(renderers[1], out var k1, out bool d1, out bool m1));
            Assert.Same(assetA, k0);
            Assert.Same(k0, k1);
            Assert.Equal(d0, d1);
            Assert.Equal(m0, m1);

            bool owned0 = false, owned1 = false;
            var props0 = SpeedTreeWindSystem.Apply(renderers[0], mat, null, ref owned0);
            var props1 = SpeedTreeWindSystem.Apply(renderers[1], mat, null, ref owned1);
            Assert.False(owned0);
            Assert.False(owned1);
            Assert.Same(props0, props1);

            // Draw all 4 shared-asset trees: must coalesce into 1 hardware GPU instanced batch.
            var passNames = new List<ShaderTagId> { new ShaderTagId("UniversalForward") };
            var drawing = new DrawingSettings(new ShaderTagId("UniversalForward"), new SortingSettings(cam) { criteria = SortingCriteria.CommonOpaque })
            {
                enableInstancing = true,
            };
            var filtering = new FilteringSettings(RenderQueueRange.opaque);
            GfxStream.Flush();
            FrameBuilder.DrawRendererList(data, drawing, filtering, passNames);
            var stream = ScanStream(GfxStream.Recorded);
            Assert.Equal(1, stream.InstancedBatches);
            Assert.Equal(1, stream.Draws);

            // Control 1: differing SpeedTreeWindAsset prevents merging into the same batch.
            renderers[2].gameObject.GetComponent<Tree>().windAsset = assetB;
            renderers[3].gameObject.GetComponent<Tree>().windAsset = assetB;
            SpeedTreeWindSystem.Update();
            GfxStream.Flush();
            FrameBuilder.DrawRendererList(data, drawing, filtering, passNames);
            var splitStream = ScanStream(GfxStream.Recorded);
            Assert.Equal(2, splitStream.InstancedBatches);
            Assert.Equal(2, splitStream.Draws);

            // Control 2: spherical local WindZone disables shared immutable wind batching.
            var sphereGo = Track(new GameObject("SphereWind"));
            var sphereWz = sphereGo.AddComponent<WindZone>();
            sphereWz.mode = WindZoneMode.Spherical;
            sphereWz.radius = 20f;
            sphereWz.windMain = 1f;
            SpeedTreeWindSystem.Update();
            Assert.False(SpeedTreeWindSystem.TryGetBatchWindKey(renderers[0], out _, out _, out _));
        }

        [Fact]
        public void SrpVariantKey_FiltersToPassDeclaredKeywords_AndGroupsSameShaderBeforeMaterial()
        {
            // Pass 0 (ShadowCaster) only declares _ALPHATEST_ON; Pass 1 (UniversalForward) also declares _NORMALMAP.
            using var mock = MockPassesAndDecls(
                pass0Keywords: new[] { new[] { "_", "_ALPHATEST_ON" } },
                pass1Keywords: new[] { new[] { "_", "_ALPHATEST_ON" }, new[] { "_", "_NORMALMAP" } });

            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/PassScopedVariants\" { SubShader { Pass { Tags { \"LightMode\"=\"ShadowCaster\" } } Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var matPlain = Track(new Material(shader) { renderQueue = 2000 });
            var matNormal = Track(new Material(shader) { renderQueue = 2000 });
            matNormal.EnableKeyword("_NORMALMAP");
            var matAlpha = Track(new Material(shader) { renderQueue = 2000 });
            matAlpha.EnableKeyword("_ALPHATEST_ON");

            // Pass 0 (ShadowCaster): _NORMALMAP is NOT declared by pass 0, so matPlain and matNormal share 1 variant key.
            ulong shdPlain = matPlain.SrpVariantKeyForPass(0, out int shdId0);
            ulong shdNormal = matNormal.SrpVariantKeyForPass(0, out int shdId1);
            ulong shdAlpha = matAlpha.SrpVariantKeyForPass(0, out _);
            Assert.NotEqual(0UL, shdPlain);
            Assert.Equal(shdId0, shdId1);
            Assert.Equal(shdPlain, shdNormal);
            Assert.NotEqual(shdPlain, shdAlpha);

            // Control (Pass 1 UniversalForward): _NORMALMAP IS declared by pass 1, so matPlain and matNormal differ.
            ulong fwdPlain = matPlain.SrpVariantKeyForPass(1, out _);
            ulong fwdNormal = matNormal.SrpVariantKeyForPass(1, out _);
            Assert.NotEqual(fwdPlain, fwdNormal);

            // Verify opaque sorting groups matPlain + matNormal together ahead of matAlpha in ShadowCaster,
            // and normalizes lightmapIndex=65534 (0xFFFE) with -1.
            var cam = MakeCamera();
            var mesh = MakeQuadMesh();
            var g1 = Track(new GameObject("ObjPlain"));
            g1.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r1 = g1.AddComponent<MeshRenderer>(); r1.sharedMaterial = matPlain; r1.lightmapIndex = -1;

            var g2 = Track(new GameObject("ObjAlpha"));
            g2.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r2 = g2.AddComponent<MeshRenderer>(); r2.sharedMaterial = matAlpha; r2.lightmapIndex = -1;

            var g3 = Track(new GameObject("ObjNormal"));
            g3.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r3 = g3.AddComponent<MeshRenderer>(); r3.sharedMaterial = matNormal; r3.lightmapIndex = 65534;

            GraphicsSettings.useScriptableRenderPipelineBatching = true;
            GraphicsSettings.defaultRenderPipeline = Track(ScriptableObject.CreateInstance<DummyPipelineAsset>());
            var data = new CullingData { Camera = cam };
            data.Visible.Add(r1);
            data.Visible.Add(r2);
            data.Visible.Add(r3);

            using var setPasses = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count");
            using var draws = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
            ProfilerCore.EndFrame();

            var shdDrawing = new DrawingSettings(new ShaderTagId("ShadowCaster"), new SortingSettings(cam) { criteria = SortingCriteria.CommonOpaque });
            var shdFiltering = new FilteringSettings(RenderQueueRange.opaque);
            GfxStream.Flush();
            FrameBuilder.DrawRendererList(data, shdDrawing, shdFiltering, new List<ShaderTagId> { new ShaderTagId("ShadowCaster") });
            ProfilerCore.EndFrame();
            // 3 draws: matPlain + matNormal share 1 ShadowCaster SetPass, matAlpha is a 2nd SetPass.
            Assert.Equal(3, draws.LastValue);
            Assert.Equal(2, setPasses.LastValue);

            // Control: in UniversalForward, all 3 materials have distinct variants -> 3 SetPass calls.
            var fwdDrawing = new DrawingSettings(new ShaderTagId("UniversalForward"), new SortingSettings(cam) { criteria = SortingCriteria.CommonOpaque });
            GfxStream.Flush();
            FrameBuilder.DrawRendererList(data, fwdDrawing, shdFiltering, new List<ShaderTagId> { new ShaderTagId("UniversalForward") });
            ProfilerCore.EndFrame();
            Assert.Equal(3, draws.LastValue);
            Assert.Equal(3, setPasses.LastValue);
        }

        [Fact]
        public void RenderStats_SrpBatcherSetPass_MergesMatchingKeyAndBreaksOnStateChange()
        {
            using var draws = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
            using var setPasses = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count");
            ProfilerCore.EndFrame();

            // Two different materials sharing the same non-zero SRP key and pass -> 2 draws, 1 SetPass.
            RenderStats.NextDrawSrpKey(0x12345678UL);
            RenderStats.Draw(100, 0);
            RenderStats.NextDrawSrpKey(0x12345678UL);
            RenderStats.Draw(200, 0);
            ProfilerCore.EndFrame();
            Assert.Equal(2, draws.LastValue);
            Assert.Equal(1, setPasses.LastValue);

            // Control 1: srpKey == 0 (SRP Batcher disabled / Built-in RP) -> 2 draws, 2 SetPass.
            RenderStats.Draw(100, 0);
            RenderStats.Draw(200, 0);
            ProfilerCore.EndFrame();
            Assert.Equal(2, draws.LastValue);
            Assert.Equal(2, setPasses.LastValue);

            // Control 2: BreakSrpBatch (triggered by keyword/target/state/passTag changes) forces a new SetPass.
            RenderStats.NextDrawSrpKey(0x12345678UL);
            RenderStats.Draw(100, 0);
            RenderStats.BreakSrpBatch();
            RenderStats.NextDrawSrpKey(0x12345678UL);
            RenderStats.Draw(200, 0);
            ProfilerCore.EndFrame();
            Assert.Equal(2, draws.LastValue);
            Assert.Equal(2, setPasses.LastValue);

            // Control 3: differing SRP key forces a new SetPass.
            RenderStats.NextDrawSrpKey(0x12345678UL);
            RenderStats.Draw(100, 0);
            RenderStats.NextDrawSrpKey(0x99999999UL);
            RenderStats.Draw(200, 0);
            ProfilerCore.EndFrame();
            Assert.Equal(2, draws.LastValue);
            Assert.Equal(2, setPasses.LastValue);
        }

        [Fact]
        public void Material_SetShaderPassEnabled_InvalidatesCachedSrpVariantKey()
        {
            using var mock = MockPassesAndDecls(
                pass0Keywords: new[] { new[] { "_", "_ALPHATEST_ON" } },
                pass1Keywords: new[] { new[] { "_", "_ALPHATEST_ON" } });

            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/PassToggleSrpKey\" { SubShader { Pass { Tags { \"LightMode\"=\"ShadowCaster\" } } Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var mat = Track(new Material(shader) { renderQueue = 2000 });

            ulong before = mat.SrpVariantKeyForPass(1, out _);
            Assert.NotEqual(0UL, before);

            mat.SetShaderPassEnabled("ShadowCaster", false);
            ulong disabled = mat.SrpVariantKeyForPass(1, out _);
            Assert.NotEqual(before, disabled);

            // Control: re-enabling the pass restores the original cached key.
            mat.SetShaderPassEnabled("ShadowCaster", true);
            ulong restored = mat.SrpVariantKeyForPass(1, out _);
            Assert.Equal(before, restored);
        }

        [Fact]
        public void DrawRendererList_OverrideShader_DoesNotMergeSrpSetPassUsingOriginalMaterial()
        {
            using var mock = MockPassesAndDecls(
                pass0Keywords: new[] { new[] { "_" } },
                pass1Keywords: new[] { new[] { "_", "_NORMALMAP" } });

            var cam = MakeCamera();
            var mesh = MakeQuadMesh();
            var origShader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/OrigNoKeywords\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var overrideShader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/OverrideWithKeywords\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var matA = Track(new Material(origShader) { renderQueue = 2000 });
            var matB = Track(new Material(origShader) { renderQueue = 2000 });
            matB.EnableKeyword("_NORMALMAP");

            var g1 = Track(new GameObject("Ov1"));
            g1.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r1 = g1.AddComponent<MeshRenderer>(); r1.sharedMaterial = matA;

            var g2 = Track(new GameObject("Ov2"));
            g2.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r2 = g2.AddComponent<MeshRenderer>(); r2.sharedMaterial = matB;

            GraphicsSettings.useScriptableRenderPipelineBatching = true;
            GraphicsSettings.defaultRenderPipeline = Track(ScriptableObject.CreateInstance<DummyPipelineAsset>());
            var data = new CullingData { Camera = cam };
            data.Visible.Add(r1);
            data.Visible.Add(r2);

            using var draws = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
            using var setPasses = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count");
            ProfilerCore.EndFrame();

            var drawing = new DrawingSettings(new ShaderTagId("UniversalForward"), new SortingSettings(cam) { criteria = SortingCriteria.CommonOpaque })
            {
                overrideShader = overrideShader,
                overrideShaderPassIndex = 0,
            };
            var filtering = new FilteringSettings(RenderQueueRange.opaque);
            GfxStream.Flush();
            FrameBuilder.DrawRendererList(data, drawing, filtering, new List<ShaderTagId> { new ShaderTagId("UniversalForward") });
            ProfilerCore.EndFrame();

            // With overrideShader set, DrawRendererList must not merge SetPass across distinct
            // materials using the original shader's pass key.
            Assert.Equal(2, draws.LastValue);
            Assert.Equal(2, setPasses.LastValue);
        }

        [Fact]
        public void GfxStream_Camera_BreaksSrpBatchOnPipelineFlagsChange()
        {
            using var draws = ProfilerRecorder.StartNew(ProfilerCategory.Render, "Draw Calls Count");
            using var setPasses = ProfilerRecorder.StartNew(ProfilerCategory.Render, "SetPass Calls Count");
            ProfilerCore.EndFrame();

            var view = Matrix4x4.identity;
            var proj = Matrix4x4.identity;
            GfxStream.Camera(view, proj, flags: 0u);
            RenderStats.BreakSrpBatch();

            // Control: unchanged camera pipeline flags preserve the SRP SetPass batch.
            RenderStats.NextDrawSrpKey(0xCAFEBABEUL);
            RenderStats.Draw(10, 0);
            GfxStream.Camera(view, proj, flags: 0u);
            RenderStats.NextDrawSrpKey(0xCAFEBABEUL);
            RenderStats.Draw(20, 0);
            ProfilerCore.EndFrame();
            Assert.Equal(2, draws.LastValue);
            Assert.Equal(1, setPasses.LastValue);

            // Flipping CameraInvertCulling breaks the SRP SetPass batch.
            RenderStats.NextDrawSrpKey(0xCAFEBABEUL);
            RenderStats.Draw(10, 0);
            GfxStream.Camera(view, proj, flags: GfxStream.CameraInvertCulling);
            RenderStats.NextDrawSrpKey(0xCAFEBABEUL);
            RenderStats.Draw(20, 0);
            ProfilerCore.EndFrame();
            Assert.Equal(2, draws.LastValue);
            Assert.Equal(2, setPasses.LastValue);

            // Restore camera flags.
            GfxStream.Camera(view, proj, flags: 0u);
        }

        [Fact]
        public void SyncDynamicRenderers_SeparatesPreparedMask_AndInvalidatesOnDynamicMutations()
        {
            Assert.True(RenderWorldNative.HasNative);
            const int layerA = 20;
            const int layerB = 21;
            uint maskA = 1u << layerA;
            uint maskB = 1u << layerB;

            var mesh = MakeQuadMesh();
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/DynSync\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var mat = Track(new Material(shader) { renderQueue = 2000 });

            // Layer A: LineRenderer (dynamic bounds without transform changes).
            var lineGo = Track(new GameObject("DynLine") { layer = layerA });
            var lr = lineGo.AddComponent<LineRenderer>();
            lr.sharedMaterial = mat;
            lr.useWorldSpace = true;
            lr.positionCount = 2;
            lr.SetPosition(0, Vector3.zero);
            lr.SetPosition(1, new Vector3(0f, 0f, 4f));

            // Layer B: ParticleSystemRenderer where PrepareCullingBounds sets ps.m_HasBounds = true.
            var psPrepareGo = Track(new GameObject("DynPsPrepare") { layer = layerB });
            var psPrepare = psPrepareGo.AddComponent<ParticleSystem>();
            var psrPrepare = psPrepareGo.GetComponent<ParticleSystemRenderer>();
            psrPrepare.sharedMaterial = mat;
            psPrepare.SetParticles(new[]
            {
                new ParticleSystem.Particle
                {
                    position = new Vector3(0f, 0f, 0f),
                    startSize = 1f,
                    remainingLifetime = 5f,
                    startLifetime = 5f,
                },
            }, 1);
            Assert.False(psrPrepare.CachedCullingBoundsCoverDraw);

            using (TestRelease.Pin(TestRelease.Measured))
            {
                RenderRegistry.Renderers.EnsureNativeSynced();
                RenderWorldNative.InvalidateDynamicSync();
                // 1. Call 1: prepare layerA only -> psrPrepare on layerB has not been prepared.
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(lr, out var lineWb1));
                Assert.Equal(2f, lineWb1.center.z, 3);
                Assert.False(psrPrepare.CachedCullingBoundsCoverDraw);

                // 2. Call 2: widen mask to layerA|layerB with prepare:false -> must NOT mark layerB as prepared.
                RenderWorldNative.SyncDynamicRenderers(maskA | maskB, useCullingBounds: false, prepare: false);
                Assert.False(psrPrepare.CachedCullingBoundsCoverDraw);

                // 3. Call 3: call with layerA|layerB and prepare:true -> MUST prepare layerB now.
                RenderWorldNative.SyncDynamicRenderers(maskA | maskB, useCullingBounds: false, prepare: true);
                Assert.True(psrPrepare.CachedCullingBoundsCoverDraw);
                Assert.True(psrPrepare.m_LastNativeTrustsBounds);

                // 4. Same-frame LineRenderer mutation without Transform move must invalidate memoization.
                lr.SetPosition(1, new Vector3(0f, 0f, 20f));
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(lr, out var lineWb2));
                Assert.Equal(10f, lineWb2.center.z, 3);

                // 5. Same-frame SkinnedMeshRenderer.localBounds mutation must invalidate memoization.
                var smrGo = Track(new GameObject("DynSmr") { layer = layerB });
                var smr = smrGo.AddComponent<SkinnedMeshRenderer>();
                smr.sharedMaterial = mat;
                smr.sharedMesh = mesh;
                smr.updateWhenOffscreen = false;
                RenderWorldNative.SyncDynamicRenderers(maskB, useCullingBounds: false, prepare: true);
                smr.localBounds = new Bounds(new Vector3(5f, 0f, 0f), new Vector3(2f, 2f, 2f));
                RenderWorldNative.SyncDynamicRenderers(maskB, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(smr, out var smrWb));
                Assert.Equal(5f, smrWb.center.x, 3);

                // 6. Same-frame Mesh.bounds mutation on a dynamic RectTransform-hosted MeshRenderer
                //    and on a SkinnedMeshRenderer mesh (m_UsedByMeshFilter == false).
                var rectGo = Track(new GameObject("DynRectMesh", typeof(RectTransform)) { layer = layerB });
                var rectMesh = MakeQuadMesh();
                rectGo.AddComponent<MeshFilter>().sharedMesh = rectMesh;
                var rectMr = rectGo.AddComponent<MeshRenderer>();
                rectMr.sharedMaterial = mat;
                Assert.True(rectMr.m_NativeDynamicBounds);
                RenderWorldNative.SyncDynamicRenderers(maskB, useCullingBounds: false, prepare: true);
                rectMesh.bounds = new Bounds(new Vector3(8f, 0f, 0f), new Vector3(2f, 2f, 2f));
                RenderWorldNative.SyncDynamicRenderers(maskB, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(rectMr, out var rectWb));
                Assert.Equal(8f, rectWb.center.x, 3);

                // 7. Same-frame BillboardRenderer.billboard mutation must invalidate memoization.
                var bbGo = Track(new GameObject("DynBillboard") { layer = layerA });
                var bb = bbGo.AddComponent<BillboardRenderer>();
                var bbAsset1 = Track(new BillboardAsset { width = 2f, height = 4f, bottom = 0f });
                var bbAsset2 = Track(new BillboardAsset { width = 10f, height = 20f, bottom = 0f });
                bb.billboard = bbAsset1;
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(bb, out var bbWb1));
                Assert.Equal(2f, bbWb1.center.y, 3);
                bb.billboard = bbAsset2;
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(bb, out var bbWb2));
                Assert.Equal(10f, bbWb2.center.y, 3);

                // 8. Same-frame ParticleSystem.SetParticles mutation must invalidate memoization.
                var psGo = Track(new GameObject("DynParticles") { layer = layerA });
                var ps = psGo.AddComponent<ParticleSystem>();
                var psr = psGo.GetComponent<ParticleSystemRenderer>();
                psr.sharedMaterial = mat;
                var main = ps.main;
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                ps.SetParticles(new[]
                {
                    new ParticleSystem.Particle
                    {
                        position = new Vector3(0f, 0f, 0f),
                        startSize = 1f,
                        remainingLifetime = 5f,
                        startLifetime = 5f,
                    },
                }, 1);
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(psr, out var psWb1));
                ps.SetParticles(new[]
                {
                    new ParticleSystem.Particle
                    {
                        position = new Vector3(0f, 30f, 0f),
                        startSize = 1f,
                        remainingLifetime = 5f,
                        startLifetime = 5f,
                    },
                }, 1);
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(psr, out var psWb2));
                Assert.True(psWb2.center.y > psWb1.center.y + 20f);

                // 9. Same-frame ParticleSystem.Emit(int) under measured StartsInBatches must invalidate memoization.
                var emitGo = Track(new GameObject("DynEmit") { layer = layerA });
                emitGo.transform.position = new Vector3(0f, 0f, 40f);
                var emitPs = emitGo.AddComponent<ParticleSystem>();
                var emitPsr = emitGo.GetComponent<ParticleSystemRenderer>();
                emitPsr.sharedMaterial = mat;
                var emitMain = emitPs.main;
                emitMain.playOnAwake = false;
                emitMain.simulationSpace = ParticleSystemSimulationSpace.World;
                emitMain.startSpeed = 0f;
                emitMain.startSize = 2f;
                emitPs.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(emitPsr, out var emitWbBefore));
                Assert.Equal(Vector3.zero, emitWbBefore.size);
                emitPs.Emit(1);
                Assert.Equal(1, emitPs.particleCount);
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(emitPsr, out var emitWbAfter));
                Assert.True(emitWbAfter.size.x > 0f);
                Assert.InRange(emitWbAfter.center.z, 38f, 42f);

                // 10. Same-frame RectTransform-hosted SpriteRenderer size/sprite mutation must invalidate memoization.
                var spriteGo = Track(new GameObject("DynRectSprite", typeof(RectTransform)) { layer = layerA });
                var sr = spriteGo.AddComponent<SpriteRenderer>();
                var tex = Track(new Texture2D(4, 4));
                var smallSprite = Track(Sprite.Create(tex, new Rect(0, 0, 2, 2), new Vector2(0.5f, 0.5f), 1f));
                sr.sprite = smallSprite;
                sr.drawMode = SpriteDrawMode.Sliced;
                sr.size = new Vector2(2f, 2f);
                Assert.True(sr.m_NativeDynamicBounds);
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(sr, out var srWb1));
                Assert.Equal(1f, srWb1.extents.x, 3);
                sr.size = new Vector2(12f, 4f);
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(sr, out var srWb2));
                Assert.Equal(6f, srWb2.extents.x, 3);

                // 11. Same-frame TerrainData.size mutation must invalidate memoization.
                var terrainGo = Track(new GameObject("DynTerrain") { layer = layerA });
                var terrain = terrainGo.AddComponent<Terrain>();
                var td = Track(new TerrainData { heightmapResolution = 33, size = new Vector3(10f, 5f, 10f) });
                terrain.terrainData = td;
                var tr = terrain.Renderer;
                Assert.NotNull(tr);
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(tr, out var tWb1));
                Assert.Equal(5f, tWb1.center.x, 3);
                td.size = new Vector3(40f, 5f, 40f);
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(tr, out var tWb2));
                Assert.Equal(20f, tWb2.center.x, 3);

                // 12. Same-frame ParticleSystem.TriggerSubEmitter must invalidate memoization on the child system.
                var subChildGo = Track(new GameObject("DynSubChild") { layer = layerA });
                subChildGo.transform.position = new Vector3(0f, 0f, 60f);
                var subChild = subChildGo.AddComponent<ParticleSystem>();
                var subChildR = subChildGo.GetComponent<ParticleSystemRenderer>();
                subChildR.sharedMaterial = mat;
                var subChildMain = subChild.main;
                subChildMain.playOnAwake = false;
                subChildMain.simulationSpace = ParticleSystemSimulationSpace.World;
                subChildMain.startSpeed = 0f;
                subChildMain.startSize = 2f;
                var subChildEmission = subChild.emission;
                subChildEmission.enabled = true;
                subChildEmission.SetBursts(new[] { new ParticleSystem.Burst(0f, 1) });
                subChild.Stop(true, ParticleSystemStopBehavior.StopEmittingAndClear);

                var subParentGo = Track(new GameObject("DynSubParent") { layer = layerA });
                subParentGo.transform.position = new Vector3(0f, 0f, 60f);
                var subParent = subParentGo.AddComponent<ParticleSystem>();
                var subParentMain = subParent.main;
                subParentMain.playOnAwake = false;
                subParentMain.simulationSpace = ParticleSystemSimulationSpace.World;
                var subMod = subParent.subEmitters;
                subMod.enabled = true;
                subMod.AddSubEmitter(subChild, ParticleSystemSubEmitterType.Manual, ParticleSystemSubEmitterProperties.InheritNothing);
                subParent.SetParticles(new[]
                {
                    new ParticleSystem.Particle
                    {
                        position = new Vector3(0f, 0f, 60f),
                        startSize = 1f,
                        remainingLifetime = 5f,
                        startLifetime = 5f,
                    },
                }, 1);
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(subChildR, out var subWbBefore));
                Assert.Equal(Vector3.zero, subWbBefore.size);
                subParent.TriggerSubEmitter(0);
                Assert.True(subChild.particleCount > 0);
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(subChildR, out var subWbAfter));
                Assert.True(subWbAfter.size.x > 0f);
                Assert.InRange(subWbAfter.center.z, 58f, 62f);

                // 13. Same-frame SpriteMask.sprite mutation must invalidate memoization.
                var maskGo = Track(new GameObject("DynSpriteMask") { layer = layerA });
                var sm = maskGo.AddComponent<SpriteMask>();
                var bigTex = Track(new Texture2D(16, 16));
                var bigSprite = Track(Sprite.Create(bigTex, new Rect(0, 0, 16, 16), new Vector2(0.5f, 0.5f), 1f));
                sm.sprite = smallSprite;
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(sm, out var smWb1));
                Assert.Equal(1f, smWb1.extents.x, 3);
                sm.sprite = bigSprite;
                RenderWorldNative.SyncDynamicRenderers(maskA, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(sm, out var smWb2));
                Assert.Equal(8f, smWb2.extents.x, 3);
            }

            // 14. Control under unmeasured release: Mesh.bounds mutation on a SkinnedMeshRenderer
            //     whose mesh is NOT attached to any MeshFilter (m_UsedByMeshFilter == false).
            using (TestRelease.Pin(TestRelease.Unmeasured))
            {
                var unmeasuredMesh = MakeQuadMesh();
                var unmeasuredSmrGo = Track(new GameObject("DynSmrUnmeasured") { layer = layerB });
                var unmeasuredSmr = unmeasuredSmrGo.AddComponent<SkinnedMeshRenderer>();
                unmeasuredSmr.sharedMaterial = mat;
                unmeasuredSmr.sharedMesh = unmeasuredMesh;
                RenderWorldNative.SyncDynamicRenderers(maskB, useCullingBounds: false, prepare: true);
                unmeasuredMesh.bounds = new Bounds(new Vector3(-7f, 0f, 0f), new Vector3(2f, 2f, 2f));
                RenderWorldNative.SyncDynamicRenderers(maskB, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(unmeasuredSmr, out var unmeasuredWb));
                Assert.Equal(-7f, unmeasuredWb.center.x, 3);
            }
        }

        [Fact]
        public void SyncDynamicRenderersAndWorldBounds_RecoverAfterRenderWorldResetAll()
        {
            Assert.True(RenderWorldNative.HasNative);
            const int layer = 22;
            uint mask = 1u << layer;

            var mesh = MakeQuadMesh();
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/ResetRecover\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var mat = Track(new Material(shader) { renderQueue = 2000 });

            // Keep a live renderer in RenderRegistry so ResetAll marks the registry desynced.
            var existingGo = Track(new GameObject("ExistingBeforeReset") { layer = layer });
            existingGo.AddComponent<MeshFilter>().sharedMesh = mesh;
            var existingMr = existingGo.AddComponent<MeshRenderer>();
            existingMr.sharedMaterial = mat;

            RenderWorldNative.ResetAll();

            // Newly added dynamic renderer skips immediate native registration while desynced.
            var lineGo = Track(new GameObject("PostResetLine") { layer = layer });
            var lr = lineGo.AddComponent<LineRenderer>();
            lr.sharedMaterial = mat;
            lr.useWorldSpace = true;
            lr.positionCount = 2;
            lr.SetPosition(0, Vector3.zero);
            lr.SetPosition(1, new Vector3(0f, 0f, 4f));
            Assert.True(lr.m_NativeRenderSlot < 0);

            // SyncDynamicRenderers must re-sync RenderRegistry before checking s_DynamicRenderers.
            RenderWorldNative.SyncDynamicRenderers(mask, useCullingBounds: false, prepare: true);
            Assert.True(lr.m_NativeRenderSlot >= 0);
            Assert.True(RenderWorldNative.TryGetRendererWorldBounds(lr, out var wb1));
            Assert.Equal(2f, wb1.center.z, 3);

            // Mutating the line after recovery updates native bounds cleanly.
            lr.SetPosition(1, new Vector3(0f, 0f, 12f));
            RenderWorldNative.SyncDynamicRenderers(mask, useCullingBounds: false, prepare: true);
            Assert.True(RenderWorldNative.TryGetRendererWorldBounds(lr, out var wb2));
            Assert.Equal(6f, wb2.center.z, 3);

            // Control: TryGetRendererWorldBounds alone also recovers after a subsequent ResetAll.
            RenderWorldNative.ResetAll();
            Assert.True(existingMr.m_NativeRenderSlot < 0);
            Assert.True(RenderWorldNative.TryGetRendererWorldBounds(existingMr, out _));
            Assert.True(existingMr.m_NativeRenderSlot >= 0);
        }
    }
}
