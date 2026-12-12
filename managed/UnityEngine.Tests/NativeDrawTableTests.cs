using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using UnityEngine.Rendering;
using Unbound.Runtime;
using Unbound.Runtime.Profiling;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>Regression tests and controls for the native multi-table 3D DrawTable pipeline
    /// (FFI layout parity, material/mesh/MPB/transform invalidation, renderingLayerMask,
    /// ShadowCastingMode toggles, overrideMaterial bypass, and MotionVectors pre-filtering).</summary>
    [Collection("Frames")]
    public class NativeDrawTableTests : IDisposable
    {
        readonly List<Object> m_Owned = new List<Object>();
        readonly bool m_PrevSrpBatcher;
        readonly RenderPipelineAsset m_PrevPipelineAsset;
        readonly FrameBuilder.IDrawSource[] m_PrevSources;

        public NativeDrawTableTests()
        {
            m_PrevSrpBatcher = GraphicsSettings.useScriptableRenderPipelineBatching;
            m_PrevPipelineAsset = GraphicsSettings.defaultRenderPipeline;
            m_PrevSources = FrameBuilder.Sources.ToArray();
            FrameBuilder.Sources.Clear();
            StaticBatchingUtility.ResetDomainState();
            FrameBuilder.ClearShadowSlotCache();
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
            StaticBatchingUtility.ResetDomainState();
            FrameBuilder.ClearShadowSlotCache();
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

        IDisposable MockStandardPasses()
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
                    new { name = "UniversalForward", tags = new Dictionary<string, string> { ["LightMode"] = "UniversalForward" } },
                    new { name = "ShadowCaster", tags = new Dictionary<string, string> { ["LightMode"] = "ShadowCaster" } },
                    new { name = "MotionVectors", tags = new Dictionary<string, string> { ["LightMode"] = "MotionVectors" } },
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
                                name = "UniversalForward",
                                tags = new[] { new[] { "LightMode", "UniversalForward" } },
                                instancing = true,
                                keyword_sets = Array.Empty<string[]>(),
                            },
                            new
                            {
                                name = "ShadowCaster",
                                tags = new[] { new[] { "LightMode", "ShadowCaster" } },
                                instancing = true,
                                keyword_sets = Array.Empty<string[]>(),
                            },
                            new
                            {
                                name = "MotionVectors",
                                tags = new[] { new[] { "LightMode", "MotionVectors" } },
                                instancing = false,
                                keyword_sets = Array.Empty<string[]>(),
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

        Mesh MakeQuadMesh(string name = "DrawTableQuad")
        {
            var mesh = Track(new Mesh
            {
                name = name,
                vertices = new[]
                {
                    new Vector3(-0.5f, -0.5f, 0f),
                    new Vector3(0.5f, -0.5f, 0f),
                    new Vector3(0.5f, 0.5f, 0f),
                    new Vector3(-0.5f, 0.5f, 0f),
                },
                triangles = new[] { 0, 1, 2, 0, 2, 3 },
            });
            mesh.RecalculateBounds();
            return mesh;
        }

        Camera MakeCamera()
        {
            var go = Track(new GameObject("DrawTableCam"));
            go.transform.position = new Vector3(0f, 0f, -30f);
            go.transform.rotation = Quaternion.identity;
            var cam = go.AddComponent<Camera>();
            cam.nearClipPlane = 0.1f;
            cam.farClipPlane = 100f;
            return cam;
        }

        MeshRenderer MakeMeshRenderer(string name, Vector3 pos, Mesh mesh, params Material[] materials)
        {
            var go = Track(new GameObject(name));
            go.transform.position = pos;
            var mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterials = materials;
            return mr;
        }

        [Fact]
        public void DrawTableFfiStructLayoutsMatchNativeAbi()
        {
            Assert.Equal(192, Marshal.SizeOf<NativeDrawEntry>());
            Assert.Equal(32, (int)Marshal.OffsetOf<NativeDrawEntry>(nameof(NativeDrawEntry.StateMat)));
            Assert.Equal(40, (int)Marshal.OffsetOf<NativeDrawEntry>(nameof(NativeDrawEntry.Triangles)));
            Assert.Equal(56, (int)Marshal.OffsetOf<NativeDrawEntry>(nameof(NativeDrawEntry.QueueKey)));
            Assert.Equal(60, (int)Marshal.OffsetOf<NativeDrawEntry>(nameof(NativeDrawEntry.ShaderIdKey)));
            Assert.Equal(64, (int)Marshal.OffsetOf<NativeDrawEntry>(nameof(NativeDrawEntry.SubmeshOrIndexStart)));
            Assert.Equal(128, (int)Marshal.OffsetOf<NativeDrawEntry>(nameof(NativeDrawEntry.Model)));

            Assert.Equal(88, Marshal.SizeOf<NativeSortKey>());
            Assert.Equal(8, (int)Marshal.OffsetOf<NativeSortKey>(nameof(NativeSortKey.QueueDist)));
            Assert.Equal(40, (int)Marshal.OffsetOf<NativeSortKey>(nameof(NativeSortKey.Sequence)));
            Assert.Equal(48, (int)Marshal.OffsetOf<NativeSortKey>(nameof(NativeSortKey.ShaderId)));
            Assert.Equal(56, (int)Marshal.OffsetOf<NativeSortKey>(nameof(NativeSortKey.Index)));
            Assert.Equal(64, (int)Marshal.OffsetOf<NativeSortKey>(nameof(NativeSortKey.Distance)));
            Assert.Equal(84, (int)Marshal.OffsetOf<NativeSortKey>(nameof(NativeSortKey.GroupLevelCount)));

            Assert.Equal(56, Marshal.SizeOf<NativeShadowEmitParams>());
            Assert.Equal(0, (int)Marshal.OffsetOf<NativeShadowEmitParams>(nameof(NativeShadowEmitParams.SequenceStart)));
            Assert.Equal(32, (int)Marshal.OffsetOf<NativeShadowEmitParams>(nameof(NativeShadowEmitParams.DefaultRenderingLayerMask)));
            Assert.Equal(36, (int)Marshal.OffsetOf<NativeShadowEmitParams>(nameof(NativeShadowEmitParams.RenderingLayerStrId)));
            Assert.Equal(46, (int)Marshal.OffsetOf<NativeShadowEmitParams>(nameof(NativeShadowEmitParams.DirectSubmit)));

            Assert.Equal(96, Marshal.SizeOf<NativeVisibleEmitParams>());
            Assert.Equal(0, (int)Marshal.OffsetOf<NativeVisibleEmitParams>(nameof(NativeVisibleEmitParams.SequenceStart)));
            Assert.Equal(48, (int)Marshal.OffsetOf<NativeVisibleEmitParams>(nameof(NativeVisibleEmitParams.CamPos)));
            Assert.Equal(60, (int)Marshal.OffsetOf<NativeVisibleEmitParams>(nameof(NativeVisibleEmitParams.CamAxis)));
            Assert.Equal(84, (int)Marshal.OffsetOf<NativeVisibleEmitParams>(nameof(NativeVisibleEmitParams.AxisMode)));
            Assert.Equal(88, (int)Marshal.OffsetOf<NativeVisibleEmitParams>(nameof(NativeVisibleEmitParams.DirectSubmit)));

            Assert.Equal(88, Marshal.SizeOf<NativeEmitSegment>());
            Assert.Equal(48, (int)Marshal.OffsetOf<NativeEmitSegment>(nameof(NativeEmitSegment.FirstMaterial)));
            Assert.Equal(64, (int)Marshal.OffsetOf<NativeEmitSegment>(nameof(NativeEmitSegment.FirstSrpKey)));

            Assert.Equal(136, Marshal.SizeOf<NativeShadowEmitResult>());
            Assert.Equal(0, (int)Marshal.OffsetOf<NativeShadowEmitResult>(nameof(NativeShadowEmitResult.NextSequence)));
            Assert.Equal(8, (int)Marshal.OffsetOf<NativeShadowEmitResult>(nameof(NativeShadowEmitResult.StreamBytesPtr)));
            Assert.Equal(104, (int)Marshal.OffsetOf<NativeShadowEmitResult>(nameof(NativeShadowEmitResult.SubmittedDirect)));

            Assert.Equal(48, Marshal.SizeOf<NativeSortingGroupDesc>());
            Assert.Equal(16, Marshal.SizeOf<NativeSortLevel>());
            Assert.Equal(204, Marshal.SizeOf<NativeDrawStringIds>());
            Assert.Equal(344, Marshal.SizeOf<NativeSlotLighting>());
            Assert.Equal(352, Marshal.SizeOf<NativeBuiltinLight>());
        }

        [Fact]
        public void VisiblePassHandlesMaterialEditsMpbShadowToggleRlmAndTransformMirror()
        {
            Assert.True(RenderWorldNative.HasDrawTable, "libunbound_world DrawTable API should be loaded");
            using var mock = MockStandardPasses();
            GraphicsSettings.defaultRenderPipeline = Track(new DummyPipelineAsset());
            GraphicsSettings.useScriptableRenderPipelineBatching = false;
            GraphicsSettings.useScriptableRenderPipelineBatching = true;

            var cam = MakeCamera();
            var mesh = MakeQuadMesh();
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Unbound/TestDrawTableVisible\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var matA = Track(new Material(shader) { name = "MatA", renderQueue = 2000, enableInstancing = true });
            var matB = Track(new Material(shader) { name = "MatB", renderQueue = 2000, enableInstancing = true });
            var unrelatedMat = Track(new Material(shader) { name = "Unrelated", renderQueue = 2000 });

            var r1 = MakeMeshRenderer("R1", new Vector3(-2f, 0f, 0f), mesh, matA);
            var r2 = MakeMeshRenderer("R2", new Vector3(0f, 0f, 0f), mesh, matA);
            var r3 = MakeMeshRenderer("R3", new Vector3(2f, 0f, 0f), mesh, matB);

            long DrawVisiblePass(bool useOverride = false)
            {
                var ctx = new ScriptableRenderContext();
                Assert.True(cam.TryGetCullingParameters(out var cullParams));
                var culling = ctx.Cull(ref cullParams);
                var drawing = new DrawingSettings(new ShaderTagId("UniversalForward"), new SortingSettings(cam)
                {
                    criteria = SortingCriteria.CommonOpaque,
                })
                {
                    enableInstancing = true,
                    perObjectData = PerObjectData.None,
                    overrideMaterial = useOverride ? matB : null,
                };
                var filtering = new FilteringSettings(RenderQueueRange.opaque);
                var rlp = new RendererListParams(culling, drawing, filtering);
                var rl = ctx.CreateRendererList(ref rlp);
                var cb = new CommandBuffer();
                cb.DrawRendererList(rl);
                RenderStats.EndFrame();
                ctx.ExecuteCommandBuffer(cb);
                ctx.Submit();
                cb.Dispose();
                RenderStats.EndFrame();
                FrameBuilder.EndFrameShadowSlotCache();
                return RenderStats.LastDraws;
            }

            // Frame 1 (populate) + Frame 2 (cached hit after unrelated material edit).
            // r1 & r2 share matA (coalesced or 2 draws); r3 uses matB.
            long draws1 = DrawVisiblePass();
            Assert.Equal(2, draws1);
            unrelatedMat.SetFloat("_Dummy", 42f);
            long draws2 = DrawVisiblePass();
            Assert.Equal(draws1, draws2);

            // Toggle ShadowsOnly on r3: must be excluded from visible pass immediately (1 instanced draw for r1+r2).
            r3.shadowCastingMode = ShadowCastingMode.ShadowsOnly;
            long drawsShadowsOnly = DrawVisiblePass();
            Assert.Equal(1, drawsShadowsOnly);
            r3.shadowCastingMode = ShadowCastingMode.On;

            // Custom renderingLayerMask + mirrored negative scale + MaterialPropertyBlock breaks batching cleanly.
            r1.renderingLayerMask = 4u;
            r2.transform.localScale = new Vector3(-1f, 1f, 1f);
            var mpb = new MaterialPropertyBlock();
            mpb.SetFloat("_Tint", 0.5f);
            r1.SetPropertyBlock(mpb);
            long drawsCustom = DrawVisiblePass();
            Assert.Equal(3, drawsCustom);

            // Clearing MPB, restoring RLM & scale, and mutating mesh restores coalescing.
            r1.SetPropertyBlock(null);
            r1.renderingLayerMask = 1u;
            r2.transform.localScale = Vector3.one;
            mesh.MarkDynamic();
            long drawsAfterReset = DrawVisiblePass();
            Assert.Equal(2, drawsAfterReset);

            // Control: overrideMaterial bypasses DrawTable cleanly and merges all 3 onto matB.
            long drawsOverride = DrawVisiblePass(useOverride: true);
            Assert.Equal(1, drawsOverride);
        }

        [Fact]
        public void MotionVectorsPreFilterKeepsObjectMotionAndRespectsForceAllControl()
        {
            Assert.True(RenderWorldNative.HasDrawTable, "libunbound_world DrawTable API should be loaded");
            using var mock = MockStandardPasses();
            GraphicsSettings.defaultRenderPipeline = Track(new DummyPipelineAsset());
            GraphicsSettings.useScriptableRenderPipelineBatching = false;

            var cam = MakeCamera();
            var mesh = MakeQuadMesh("MotionQuad");
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Unbound/TestMotionPreFilter\" { SubShader { Pass { Tags { \"LightMode\"=\"MotionVectors\" } } } }"));
            var mat = Track(new Material(shader) { name = "MotionMat", renderQueue = 2000 });

            var staticCamMotion = MakeMeshRenderer("StaticCamMotion", new Vector3(-2f, 0f, 0f), mesh, mat);
            staticCamMotion.motionVectorGenerationMode = MotionVectorGenerationMode.Camera;

            var objectMotion = MakeMeshRenderer("ObjectMotion", new Vector3(0f, 0f, 0f), mesh, mat);
            objectMotion.motionVectorGenerationMode = MotionVectorGenerationMode.Object;

            var forceNoMotion = MakeMeshRenderer("ForceNoMotion", new Vector3(2f, 0f, 0f), mesh, mat);
            forceNoMotion.motionVectorGenerationMode = MotionVectorGenerationMode.ForceNoMotion;

            long DrawMotionPass(bool forceAll)
            {
                var ctx = new ScriptableRenderContext();
                Assert.True(cam.TryGetCullingParameters(out var cullParams));
                var culling = ctx.Cull(ref cullParams);
                var drawing = new DrawingSettings(new ShaderTagId("MotionVectors"), new SortingSettings(cam)
                {
                    criteria = SortingCriteria.CommonOpaque,
                })
                {
                    perObjectData = PerObjectData.MotionVectors,
                };
                var filtering = new FilteringSettings(RenderQueueRange.opaque)
                {
                    forceAllMotionVectorObjects = forceAll,
                };
                var rlp = new RendererListParams(culling, drawing, filtering);
                var rl = ctx.CreateRendererList(ref rlp);
                var cb = new CommandBuffer();
                cb.DrawRendererList(rl);
                RenderStats.EndFrame();
                ctx.ExecuteCommandBuffer(cb);
                ctx.Submit();
                cb.Dispose();
                RenderStats.EndFrame();
                return RenderStats.LastDraws;
            }

            // Default MotionVectors pass keeps Object + ForceNoMotion (2 draws), skipping Camera-only static renderer.
            long filteredDraws = DrawMotionPass(forceAll: false);
            Assert.Equal(2, filteredDraws);

            // Control: forceAllMotionVectorObjects = true draws all 3 renderers including Camera-mode renderer.
            long allDraws = DrawMotionPass(forceAll: true);
            Assert.Equal(3, allDraws);
        }

        static List<(ulong Material, Matrix4x4 Model)> ReadDrawOps(ReadOnlySpan<byte> buf)
        {
            var draws = new List<(ulong, Matrix4x4)>();
            int pos = 0;
            while (pos < buf.Length)
            {
                byte op = buf[pos++];
                switch (op)
                {
                    case 3: pos += 24; break; // SetTargetOp
                    case 4: pos += 25; break; // ClearOp
                    case 5: pos += 16; break; // ViewportOp
                    case 6: // CameraOp
                    {
                        uint flags = BitConverter.ToUInt32(buf.Slice(pos + 128, 4));
                        pos += 132 + ((flags & 512) != 0 ? 8 : 0);
                        break;
                    }
                    case 7: pos = SkipDrawProperty(buf, pos); break; // GlobalOp
                    case 8: pos += 5; break; // KeywordOp
                    case 9: // DrawOp
                    {
                        ulong mat = BitConverter.ToUInt64(buf.Slice(pos + 8, 8));
                        var m = new Matrix4x4();
                        int mPos = pos + 24;
                        for (int i = 0; i < 16; i++)
                            m[i] = BitConverter.ToSingle(buf.Slice(mPos + i * 4, 4));
                        draws.Add((mat, m));
                        pos += 24 + 64 + 16 + 8;
                        byte flags = buf[pos++];
                        pos += 16;
                        if ((flags & 32) == 0)
                        {
                            uint n = BitConverter.ToUInt32(buf.Slice(pos, 4));
                            pos += 4;
                            for (uint i = 0; i < n; i++) pos = SkipDrawProperty(buf, pos);
                        }
                        break;
                    }
                    case 15: pos += 4; break; // RenderPipelineOp
                    case 16: // PassTagsOp
                    {
                        uint n = BitConverter.ToUInt32(buf.Slice(pos, 4));
                        pos += 4 + (int)n * 4;
                        break;
                    }
                    case 19: pos += 1; break; // ColorSpaceOp
                    case 41: pos += 4; break; // DefaultRenderingLayerOp
                    case 44: // DefineStringOp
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
                        break;
                    }
                    case 46: pos += 12; break; // DrawIndexRangeOp
                    case 47: pos += 1; break;  // SrpBatchingOp
                    default:
                        throw new InvalidOperationException($"Unexpected opcode {op} at offset {pos - 1} (len={buf.Length})");
                }
            }
            return draws;
        }

        static int SkipDrawProperty(ReadOnlySpan<byte> buf, int pos)
        {
            pos += 4;
            byte kind = buf[pos++];
            return kind switch
            {
                0 => pos + 4,
                1 => pos + 16,
                2 => pos + 8 + 16,
                3 => pos + 4,
                4 => pos + 64,
                5 => pos + 8,
                6 => pos + 8 + (int)BitConverter.ToUInt32(buf.Slice(pos + 4, 4)) * 4,
                7 => pos + 12,
                8 => pos + 12 + (int)BitConverter.ToUInt32(buf.Slice(pos + 8, 4)) * 4,
                9 => pos + 4,
                _ => throw new InvalidOperationException($"Unexpected property kind {kind} at {pos - 1}"),
            };
        }

        List<(ulong Material, Matrix4x4 Model)> DrawVisibleAndCapture(Camera cam, SortingCriteria criteria = SortingCriteria.CommonOpaque, string passTag = "UniversalForward")
        {
            var ctx = new ScriptableRenderContext();
            Assert.True(cam.TryGetCullingParameters(out var cullParams));
            var culling = ctx.Cull(ref cullParams);
            var drawing = new DrawingSettings(new ShaderTagId(passTag), new SortingSettings(cam) { criteria = criteria })
            {
                enableInstancing = false,
                perObjectData = PerObjectData.None,
            };
            var filtering = new FilteringSettings(RenderQueueRange.opaque);
            var rlp = new RendererListParams(culling, drawing, filtering);
            var rl = ctx.CreateRendererList(ref rlp);
            var cb = new CommandBuffer();
            cb.DrawRendererList(rl);
            GfxStream.Flush();
            ctx.ExecuteCommandBuffer(cb);
            ctx.Submit();
            cb.Dispose();
            var ops = ReadDrawOps(GfxStream.Recorded);
            FrameBuilder.EndFrameShadowSlotCache();
            return ops;
        }

        [Fact]
        public void TransformReparentingAndCompactionInvalidateCachedDrawTableSlot()
        {
            Assert.True(RenderWorldNative.HasDrawTable);
            using var mock = MockStandardPasses();
            GraphicsSettings.defaultRenderPipeline = Track(new DummyPipelineAsset());
            GraphicsSettings.useScriptableRenderPipelineBatching = false;

            var cam = MakeCamera();
            var mesh = MakeQuadMesh("ReparentQuad");
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Unbound/TestReparent\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var mat = Track(new Material(shader) { name = "ReparentMat", renderQueue = 2000 });

            var rootA = Track(new GameObject("RootA"));
            rootA.transform.position = new Vector3(1f, 0f, 0f);
            var rootB = Track(new GameObject("RootB"));
            rootB.transform.position = new Vector3(5f, 0f, 0f);

            var mr = MakeMeshRenderer("Child", new Vector3(1f, 0f, 0f), mesh, mat);
            mr.transform.SetParent(rootA.transform, false);

            var ops1 = DrawVisibleAndCapture(cam);
            Assert.Single(ops1);
            Assert.Equal(2f, ops1[0].Model.m03, 3);

            // Reparenting updates TransformWorld handle via rw_renderer_set_transform; cached slot must invalidate.
            mr.transform.SetParent(rootB.transform, false);
            var ops2 = DrawVisibleAndCapture(cam);
            Assert.Single(ops2);
            Assert.Equal(6f, ops2[0].Model.m03, 3);

            // Churn sibling children under rootB so hierarchy compaction runs, then move rootB.
            for (int i = 0; i < 40; i++)
            {
                var tmp = new GameObject($"Tmp{i}");
                tmp.transform.SetParent(rootB.transform, false);
                Object.DestroyImmediate(tmp);
            }
            rootB.transform.position = new Vector3(7f, 0f, 0f);
            var ops3 = DrawVisibleAndCapture(cam);
            Assert.Single(ops3);
            Assert.Equal(8f, ops3[0].Model.m03, 3);

            // Adding a RectTransform under rootB sets HIERARCHY_FLAG_HAS_RECT; must still render at updated pose.
            var uiChild = Track(new GameObject("UiChild"));
            uiChild.AddComponent<RectTransform>();
            uiChild.transform.SetParent(rootB.transform, false);
            rootB.transform.position = new Vector3(-3f, 0f, 0f);
            var ops4 = DrawVisibleAndCapture(cam);
            Assert.Single(ops4);
            Assert.Equal(-2f, ops4[0].Model.m03, 3);
        }

        [Fact]
        public void StaticBatchRootMovementPreservesNonCombinedLocalOffset()
        {
            Assert.True(RenderWorldNative.HasDrawTable);
            using var mock = MockStandardPasses();
            GraphicsSettings.defaultRenderPipeline = Track(new DummyPipelineAsset());
            GraphicsSettings.useScriptableRenderPipelineBatching = false;

            var cam = MakeCamera();
            var mesh = MakeQuadMesh("SbQuad");
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Unbound/TestSbRoot\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var mat = Track(new Material(shader) { name = "SbMat", renderQueue = 2000 });

            var root = Track(new GameObject("SbRoot"));
            root.transform.position = new Vector3(2f, 0f, 0f);
            var mr = MakeMeshRenderer("NonCombinedSb", new Vector3(5f, 0f, 0f), mesh, mat);
            mr.m_StaticBatched = true;
            mr.m_StaticBatchRoot = root.transform;
            mr.m_StaticBatchLocal = Matrix4x4.Translate(new Vector3(3f, 0f, 0f));
            mr.m_StaticBatchLocalBounds = mesh.bounds;

            // Frame 1: root at x=2 + local offset x=3 => world x=5.
            var ops1 = DrawVisibleAndCapture(cam);
            Assert.Single(ops1);
            Assert.Equal(5f, ops1[0].Model.m03, 3);

            // Move root to x=4: non-combined static batch must keep local offset x=3 => world x=7.
            root.transform.position = new Vector3(4f, 0f, 0f);
            var ops2 = DrawVisibleAndCapture(cam);
            Assert.Single(ops2);
            Assert.Equal(7f, ops2[0].Model.m03, 3);
        }

        [Fact]
        public void RendererCompactionBetweenCullAndDrawFallsBackSafely()
        {
            Assert.True(RenderWorldNative.HasDrawTable);
            using var mock = MockStandardPasses();
            GraphicsSettings.defaultRenderPipeline = Track(new DummyPipelineAsset());
            GraphicsSettings.useScriptableRenderPipelineBatching = false;

            var cam = MakeCamera();
            var mesh = MakeQuadMesh("CompactQuad");
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Unbound/TestCompact\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var matA = Track(new Material(shader) { name = "CompactA", renderQueue = 2000 });
            var matB = Track(new Material(shader) { name = "CompactB", renderQueue = 2001 });

            var rRemoved = MakeMeshRenderer("Removed", new Vector3(-2f, 0f, 0f), mesh, matA);
            var rSurviving = MakeMeshRenderer("Surviving", new Vector3(2f, 0f, 0f), mesh, matB);

            var ctx = new ScriptableRenderContext();
            Assert.True(cam.TryGetCullingParameters(out var cullParams));
            var culling = ctx.Cull(ref cullParams);

            // Destroy the earlier renderer and compact OrderedRenderers BEFORE DrawRendererList runs.
            Object.DestroyImmediate(rRemoved.gameObject);
            RenderRegistry.Renderers.CompactNowForTests();

            var drawing = new DrawingSettings(new ShaderTagId("UniversalForward"), new SortingSettings(cam)
            {
                criteria = SortingCriteria.CommonOpaque,
            })
            {
                enableInstancing = false,
                perObjectData = PerObjectData.None,
            };
            var filtering = new FilteringSettings(RenderQueueRange.opaque);
            var rlp = new RendererListParams(culling, drawing, filtering);
            var rl = ctx.CreateRendererList(ref rlp);
            var cb = new CommandBuffer();
            cb.DrawRendererList(rl);
            GfxStream.Flush();
            ctx.ExecuteCommandBuffer(cb);
            ctx.Submit();
            cb.Dispose();

            var ops = ReadDrawOps(GfxStream.Recorded);
            Assert.Single(ops);
            Assert.Equal(2f, ops[0].Model.m03, 3);
            Assert.NotNull(rSurviving);
        }

        [Fact]
        public void SortingCriteriaNonePreservesCollectionOrderWithMixedNativeAndFallback()
        {
            Assert.True(RenderWorldNative.HasDrawTable);
            using var mock = MockStandardPasses();
            GraphicsSettings.defaultRenderPipeline = Track(new DummyPipelineAsset());
            GraphicsSettings.useScriptableRenderPipelineBatching = false;

            var cam = MakeCamera();
            var mesh = MakeQuadMesh("NoneSortQuad");
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Unbound/TestNoneSort\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var matA = Track(new Material(shader) { name = "MatA", renderQueue = 2000 });
            var matB = Track(new Material(shader) { name = "MatB", renderQueue = 2000 });
            var matC = Track(new Material(shader) { name = "MatC", renderQueue = 2000 });

            // R1 (native) -> R2 (fallback via MPB) -> R3 (native)
            MakeMeshRenderer("R1", new Vector3(-2f, 0f, 0f), mesh, matA);
            var r2 = MakeMeshRenderer("R2", new Vector3(0f, 0f, 0f), mesh, matB);
            var mpb = new MaterialPropertyBlock();
            mpb.SetFloat("_Val", 1f);
            r2.SetPropertyBlock(mpb);
            MakeMeshRenderer("R3", new Vector3(2f, 0f, 0f), mesh, matC);

            // Frame 1 and Frame 2 must preserve exact collection order (-2, 0, +2).
            for (int frame = 0; frame < 2; frame++)
            {
                var ops = DrawVisibleAndCapture(cam, SortingCriteria.None);
                Assert.Equal(3, ops.Count);
                Assert.Equal(-2f, ops[0].Model.m03, 3);
                Assert.Equal(0f, ops[1].Model.m03, 3);
                Assert.Equal(2f, ops[2].Model.m03, 3);
            }
        }

        [Fact]
        public void MixedReplayReRegistersPendingMaterialsAfterMidReplayFlushWithoutRlm()
        {
            Assert.True(RenderWorldNative.HasDrawTable);
            using var mock = MockStandardPasses();
            GraphicsSettings.defaultRenderPipeline = Track(new DummyPipelineAsset());
            GraphicsSettings.useScriptableRenderPipelineBatching = false;

            var cam = MakeCamera();
            var mesh = MakeQuadMesh("FlushQuad");
            var shaderNative = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Unbound/TestMixedFlushNative\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var shaderMid = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Unbound/TestMixedFlushMid\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            // Queues 2000 (native seg 1) -> 2001 (2 fallback renderers triggering mid-replay flush) -> 2002 (native seg 2).
            var mat1 = Track(new Material(shaderNative) { name = "Seg1Mat", renderQueue = 2000 });
            var matMid = Track(new Material(shaderMid) { name = "SegMidMat", renderQueue = 2001, enableInstancing = true });
            var mat2 = Track(new Material(shaderNative) { name = "Seg2Mat", renderQueue = 2002 });

            MakeMeshRenderer("Seg1", new Vector3(-4f, 0f, 0f), mesh, mat1);
            // Put SegMid1 & SegMid2 under a RectTransform parent so they route to DrawSlotFallback
            // while keeping HasNoPropertyBlocks == true (entering CanAutoInstance during replay).
            var rectRoot = Track(new GameObject("MidRectRoot"));
            rectRoot.AddComponent<RectTransform>();
            var rMid1 = MakeMeshRenderer("SegMid1", new Vector3(-1f, 0f, 0f), mesh, matMid);
            rMid1.transform.SetParent(rectRoot.transform, false);
            var rMid2 = MakeMeshRenderer("SegMid2", new Vector3(1f, 0f, 0f), mesh, matMid);
            rMid2.transform.SetParent(rectRoot.transform, false);
            MakeMeshRenderer("Seg2", new Vector3(4f, 0f, 0f), mesh, mat2);

            // Warm Frame 1 (instancing off so ShaderDeclarations is not cached for shaderMid yet).
            DrawVisibleAndCapture(cam);
            ShaderDeclarations.ResetForTests();

            // Wrap ShaderDeclarations.s_CallForTests so querying shaderMid inside ReplayNativeMixedList's
            // fallback auto-instancing check flushes GfxStream mid-replay between native Seg1 and Seg2
            // (with default renderingLayerMask, so mixRlmStrId == 0).
            var innerDecl = ShaderDeclarations.s_CallForTests;
            bool flushedMidReplay = false;
            ShaderDeclarations.s_CallForTests = (method, request) =>
            {
                if (!flushedMidReplay && request != null && request.Contains("Unbound/TestMixedFlushMid", StringComparison.Ordinal))
                {
                    flushedMidReplay = true;
                    GfxStream.Flush();
                }
                return innerDecl(method, request);
            };
            try
            {
                var ctx = new ScriptableRenderContext();
                Assert.True(cam.TryGetCullingParameters(out var cullParams));
                var culling = ctx.Cull(ref cullParams);
                var drawing = new DrawingSettings(new ShaderTagId("UniversalForward"), new SortingSettings(cam)
                {
                    criteria = SortingCriteria.CommonOpaque,
                })
                {
                    enableInstancing = true,
                    perObjectData = PerObjectData.None,
                };
                var filtering = new FilteringSettings(RenderQueueRange.opaque);
                var rlp = new RendererListParams(culling, drawing, filtering);
                var rl = ctx.CreateRendererList(ref rlp);
                var cb = new CommandBuffer();
                cb.DrawRendererList(rl);
                GfxStream.Flush();
                uint epochStart = GfxStream.CurrentStreamEpoch;
                ctx.ExecuteCommandBuffer(cb);
                ctx.Submit();
                cb.Dispose();

                // Confirm the fallback segment actually flushed GfxStream mid-replay.
                Assert.True(flushedMidReplay, "Expected mid-replay flush inside fallback segment");
                uint epochAfterReplay = GfxStream.CurrentStreamEpoch;
                Assert.NotEqual(epochStart, epochAfterReplay);

                // After replay, Seg2's material handle MUST be registered in GfxStream's pending materials
                // so FlushForMaterial(mat2) advances CurrentStreamEpoch!
                GfxStream.FlushForMaterial(mat2.Sync(profileDraw: false));
                Assert.NotEqual(epochAfterReplay, GfxStream.CurrentStreamEpoch);
            }
            finally
            {
                ShaderDeclarations.s_CallForTests = innerDecl;
            }
        }

        [Fact]
        public void VisiblePassBackToFrontTransparencySortModesAndRendererPriority()
        {
            Assert.True(RenderWorldNative.HasDrawTable);
            using var mock = MockStandardPasses();
            GraphicsSettings.defaultRenderPipeline = Track(new DummyPipelineAsset());
            GraphicsSettings.useScriptableRenderPipelineBatching = false;

            var cam = MakeCamera();
            cam.transform.position = Vector3.zero;
            cam.transform.rotation = Quaternion.identity;
            cam.fieldOfView = 90f;
            var mesh = MakeQuadMesh("TransQuad");
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Unbound/TestTransSort\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var mat = Track(new Material(shader) { name = "TransMat", renderQueue = 3000 });

            // Three distinct permutations across modes (all well inside camera frustum):
            // A (4.5,0,10):   Perspective dist^2 = 120.25; Ortho Z = 10.0; CustomAxis +X = 4.5
            // B (0,0,10.8):   Perspective dist^2 = 116.64; Ortho Z = 10.8; CustomAxis +X = 0.0
            // C (-4.5,0,10.4): Perspective dist^2 = 128.41; Ortho Z = 10.4; CustomAxis +X = -4.5
            var rA = MakeMeshRenderer("A", new Vector3(4.5f, 0f, 10f), mesh, mat);
            var rB = MakeMeshRenderer("B", new Vector3(0f, 0f, 10.8f), mesh, mat);
            var rC = MakeMeshRenderer("C", new Vector3(-4.5f, 0f, 10.4f), mesh, mat);

            List<(ulong Material, Matrix4x4 Model)> DrawTrans(SortingCriteria criteria)
            {
                var ctx = new ScriptableRenderContext();
                Assert.True(cam.TryGetCullingParameters(out var cullParams));
                var culling = ctx.Cull(ref cullParams);
                var drawing = new DrawingSettings(new ShaderTagId("UniversalForward"), new SortingSettings(cam)
                {
                    criteria = criteria,
                })
                {
                    enableInstancing = false,
                    perObjectData = PerObjectData.None,
                };
                var filtering = new FilteringSettings(RenderQueueRange.transparent);
                var rlp = new RendererListParams(culling, drawing, filtering);
                var rl = ctx.CreateRendererList(ref rlp);
                var cb = new CommandBuffer();
                cb.DrawRendererList(rl);
                GfxStream.Flush();
                ctx.ExecuteCommandBuffer(cb);
                ctx.Submit();
                cb.Dispose();
                var ops = ReadDrawOps(GfxStream.Recorded);
                FrameBuilder.EndFrameShadowSlotCache();
                return ops;
            }

            // 1. Perspective BackToFront: farthest sqrMagnitude first -> C (128.41), A (120.25), B (116.64)
            cam.transparencySortMode = TransparencySortMode.Perspective;
            for (int frame = 0; frame < 2; frame++)
            {
                var ops = DrawTrans(SortingCriteria.CommonTransparent);
                Assert.Equal(3, ops.Count);
                Assert.Equal(-4.5f, ops[0].Model.m03, 3);
                Assert.Equal(4.5f, ops[1].Model.m03, 3);
                Assert.Equal(0f, ops[2].Model.m03, 3);
            }

            // 2. Orthographic BackToFront: farthest along +Z first -> B (10.8), C (10.4), A (10.0)
            cam.transparencySortMode = TransparencySortMode.Orthographic;
            for (int frame = 0; frame < 2; frame++)
            {
                var ops = DrawTrans(SortingCriteria.CommonTransparent);
                Assert.Equal(3, ops.Count);
                Assert.Equal(0f, ops[0].Model.m03, 3);
                Assert.Equal(-4.5f, ops[1].Model.m03, 3);
                Assert.Equal(4.5f, ops[2].Model.m03, 3);
            }

            // 3. CustomAxis (+X) BackToFront: largest X first -> A (4.5), B (0), C (-4.5)
            cam.transparencySortMode = TransparencySortMode.CustomAxis;
            cam.transparencySortAxis = Vector3.right;
            for (int frame = 0; frame < 2; frame++)
            {
                var ops = DrawTrans(SortingCriteria.CommonTransparent);
                Assert.Equal(3, ops.Count);
                Assert.Equal(4.5f, ops[0].Model.m03, 3);
                Assert.Equal(0f, ops[1].Model.m03, 3);
                Assert.Equal(-4.5f, ops[2].Model.m03, 3);
            }

            // 4. RendererPriority control: lower priority draws first even when closer.
            rA.rendererPriority = 30;
            rB.rendererPriority = -10;
            rC.rendererPriority = 5;
            var priOps = DrawTrans(SortingCriteria.RendererPriority | SortingCriteria.RenderQueue);
            Assert.Equal(3, priOps.Count);
            Assert.Equal(0f, priOps[0].Model.m03, 3);    // B (-10)
            Assert.Equal(-4.5f, priOps[1].Model.m03, 3); // C (5)
            Assert.Equal(4.5f, priOps[2].Model.m03, 3);  // A (30)
        }

        [Fact]
        public void VisiblePassSortingGroupNestedSortAtRootDisabledAndLayerRange()
        {
            Assert.True(RenderWorldNative.HasDrawTable);
            using var mock = MockStandardPasses();
            GraphicsSettings.defaultRenderPipeline = Track(new DummyPipelineAsset());
            GraphicsSettings.useScriptableRenderPipelineBatching = false;

            var cam = MakeCamera();
            var mesh = MakeQuadMesh("SgQuad");
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Unbound/TestSg\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var mat = Track(new Material(shader) { name = "SgMat", renderQueue = 3000 });

            // Group A (order 20) contains child A1 (order 1) and nested group N (order -5, sortAtRoot = false) containing N1.
            // Group B (order 10) contains child B1 (order 99).
            var goGroupA = Track(new GameObject("GroupA"));
            goGroupA.transform.position = new Vector3(0f, 0f, 0f);
            var sgA = goGroupA.AddComponent<SortingGroup>();
            sgA.sortingOrder = 20;

            var rA1 = MakeMeshRenderer("A1", new Vector3(1f, 0f, 0f), mesh, mat);
            rA1.transform.SetParent(goGroupA.transform, false);
            rA1.sortingOrder = 1;

            var goNested = Track(new GameObject("Nested"));
            goNested.transform.SetParent(goGroupA.transform, false);
            var sgNested = goNested.AddComponent<SortingGroup>();
            sgNested.sortingOrder = -5;
            sgNested.sortAtRoot = false;

            var rN1 = MakeMeshRenderer("N1", new Vector3(2f, 0f, 0f), mesh, mat);
            rN1.transform.SetParent(goNested.transform, false);

            var goGroupB = Track(new GameObject("GroupB"));
            goGroupB.transform.position = new Vector3(0f, 0f, 0f);
            var sgB = goGroupB.AddComponent<SortingGroup>();
            sgB.sortingOrder = 10;

            var rB1 = MakeMeshRenderer("B1", new Vector3(3f, 0f, 0f), mesh, mat);
            rB1.transform.SetParent(goGroupB.transform, false);
            rB1.sortingOrder = 99;

            List<(ulong Material, Matrix4x4 Model)> DrawWithRange(SortingLayerRange layerRange)
            {
                var ctx = new ScriptableRenderContext();
                Assert.True(cam.TryGetCullingParameters(out var cullParams));
                var culling = ctx.Cull(ref cullParams);
                var drawing = new DrawingSettings(new ShaderTagId("UniversalForward"), new SortingSettings(cam)
                {
                    criteria = SortingCriteria.CommonTransparent,
                })
                {
                    enableInstancing = false,
                    perObjectData = PerObjectData.None,
                };
                var filtering = new FilteringSettings(RenderQueueRange.transparent)
                {
                    sortingLayerRange = layerRange,
                };
                var rlp = new RendererListParams(culling, drawing, filtering);
                var rl = ctx.CreateRendererList(ref rlp);
                var cb = new CommandBuffer();
                cb.DrawRendererList(rl);
                GfxStream.Flush();
                ctx.ExecuteCommandBuffer(cb);
                ctx.Submit();
                cb.Dispose();
                var ops = ReadDrawOps(GfxStream.Recorded);
                FrameBuilder.EndFrameShadowSlotCache();
                return ops;
            }

            // Nested sortAtRoot == false: Group B (order 10) -> Group A (order 20: Nested -5 before A1 +1) => B1 (3), N1 (2), A1 (1)
            for (int frame = 0; frame < 2; frame++)
            {
                var ops = DrawWithRange(SortingLayerRange.all);
                Assert.Equal(3, ops.Count);
                Assert.Equal(3f, ops[0].Model.m03, 3);
                Assert.Equal(2f, ops[1].Model.m03, 3);
                Assert.Equal(1f, ops[2].Model.m03, 3);
            }

            // Control: flip sgNested.sortAtRoot = true -> Nested (-5) escapes Group A and sorts BEFORE Group B (10)!
            // Order becomes: N1 (2), B1 (3), A1 (1)
            sgNested.sortAtRoot = true;
            var rootOps = DrawWithRange(SortingLayerRange.all);
            Assert.Equal(3, rootOps.Count);
            Assert.Equal(2f, rootOps[0].Model.m03, 3);
            Assert.Equal(3f, rootOps[1].Model.m03, 3);
            Assert.Equal(1f, rootOps[2].Model.m03, 3);

            // Control: disabling sgB lets rB1 (own order 99) sort AFTER Group A (order 20): N1 (2), A1 (1), B1 (3)
            sgB.enabled = false;
            var disOps = DrawWithRange(SortingLayerRange.all);
            Assert.Equal(3, disOps.Count);
            Assert.Equal(2f, disOps[0].Model.m03, 3);
            Assert.Equal(1f, disOps[1].Model.m03, 3);
            Assert.Equal(3f, disOps[2].Model.m03, 3);
        }

        [Fact]
        public void VisiblePassPerObjectDataEmitsLightsAndLightmapsNatively()
        {
            Assert.True(RenderWorldNative.HasDrawTable);
            using var mock = MockStandardPasses();
            GraphicsSettings.defaultRenderPipeline = Track(new DummyPipelineAsset());
            GraphicsSettings.useScriptableRenderPipelineBatching = false;

            var cam = MakeCamera();
            var mesh = MakeQuadMesh("PodQuad");
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Unbound/TestPod\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var mat = Track(new Material(shader) { name = "PodMat", renderQueue = 2000 });

            // Two renderers: rNear is inside point light range (0,0,0), rFar is outside (6,0,0) and well inside frustum.
            var rNear = MakeMeshRenderer("NearLit", new Vector3(0f, 0f, 0f), mesh, mat);
            var rFar = MakeMeshRenderer("FarUnlit", new Vector3(6f, 0f, 0f), mesh, mat);

            var lightGo = Track(new GameObject("PointLight"));
            lightGo.transform.position = new Vector3(0f, 0f, -1f);
            var point = lightGo.AddComponent<Light>();
            point.type = LightType.Point;
            point.range = 5f;
            point.intensity = 2f;

            var lmTex = Track(new Texture2D(4, 4));
            var prevLightmaps = LightmapSettings.lightmaps;
            try
            {
                LightmapSettings.lightmaps = new[] { new LightmapData { lightmapColor = lmTex } };
                rNear.lightmapIndex = 0;
                rNear.lightmapScaleOffset = new Vector4(0.5f, 0.5f, 0.25f, 0.75f);

                for (int frame = 0; frame < 2; frame++)
                {
                    var ctx = new ScriptableRenderContext();
                    Assert.True(cam.TryGetCullingParameters(out var cullParams));
                    var culling = ctx.Cull(ref cullParams);
                    var drawing = new DrawingSettings(new ShaderTagId("UniversalForward"), new SortingSettings(cam)
                    {
                        criteria = SortingCriteria.CommonOpaque,
                    })
                    {
                        enableInstancing = false,
                        perObjectData = PerObjectData.LightData | PerObjectData.LightIndices | PerObjectData.Lightmaps,
                    };
                    var filtering = new FilteringSettings(RenderQueueRange.opaque);
                    var rlp = new RendererListParams(culling, drawing, filtering);
                    var rl = ctx.CreateRendererList(ref rlp);
                    var cb = new CommandBuffer();
                    cb.DrawRendererList(rl);
                    GfxStream.Flush();
                    ctx.ExecuteCommandBuffer(cb);
                    ctx.Submit();
                    cb.Dispose();
                    var bytes = GfxStream.Recorded;
                    var ops = ReadDrawOps(bytes);
                    Assert.Equal(2, ops.Count);

                    // Verify native draw table emitted LIGHTMAP_ON + unity_LightData + unity_LightmapST directly into GfxStream.
                    Assert.True(GfxStream.TryGetInternedPropertyId(Shader.PropertyToID("unity_LightData")) != 0);
                    Assert.True(GfxStream.TryGetInternedPropertyId(Shader.PropertyToID("unity_LightmapST")) != 0);
                    FrameBuilder.EndFrameShadowSlotCache();
                }
            }
            finally
            {
                LightmapSettings.lightmaps = prevLightmaps;
                Assert.NotNull(rFar);
            }
        }

        [Fact]
        public void BuiltinForwardNativePassEmitsOpaqueTransparentAndForwardAddLights()
        {
            Assert.True(RenderWorldNative.HasDrawTable);
            FrameBuilder.EnsureRegistered();
            GraphicsSettings.defaultRenderPipeline = null;

            var prevPassCall = ShaderPassInfo.s_CallForTests;
            var prevPixelLights = QualitySettings.pixelLightCount;
            try
            {
                ShaderPassInfo.ResetForTests();
                ShaderPassInfo.s_CallForTests = name => JsonSerializer.Serialize(new
                {
                    shader = name,
                    found = true,
                    tags = new Dictionary<string, string>(),
                    passes = new[]
                    {
                        new { name = "BASE", tags = new Dictionary<string, string> { ["LightMode"] = "ForwardBase" } },
                        new { name = "ADD", tags = new Dictionary<string, string> { ["LightMode"] = "ForwardAdd" } },
                    },
                });
                QualitySettings.pixelLightCount = 4;

                var cam = MakeCamera();
                cam.enabled = false;
                cam.allowHDR = false;
                cam.allowMSAA = false;
                cam.clearFlags = CameraClearFlags.SolidColor;
                var target = Track(new RenderTexture(16, 16, 16));
                cam.targetTexture = target;

                var mesh = MakeQuadMesh("BuiltinQuad");
                var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                    "Shader \"Unbound/TestBuiltinNative\" { SubShader { Pass { Tags { \"LightMode\"=\"ForwardBase\" } } Pass { Tags { \"LightMode\"=\"ForwardAdd\" } } } }"));
                var opqMat = Track(new Material(shader) { name = "OpqMat", renderQueue = 2000 });
                var trnMat = Track(new Material(shader) { name = "TrnMat", renderQueue = 3000 });

                // Opaque near (z=-2) before far (z=2); Transparent far (z=3) before near (z=-3).
                MakeMeshRenderer("OpqFar", new Vector3(1f, 0f, 2f), mesh, opqMat);
                MakeMeshRenderer("OpqNear", new Vector3(-1f, 0f, -2f), mesh, opqMat);
                MakeMeshRenderer("TrnNear", new Vector3(-2f, 0f, -3f), mesh, trnMat);
                MakeMeshRenderer("TrnFar", new Vector3(2f, 0f, 3f), mesh, trnMat);

                var pointGo = Track(new GameObject("BuiltinPoint"));
                pointGo.transform.position = new Vector3(-1f, 0f, -2f);
                var point = pointGo.AddComponent<Light>();
                point.type = LightType.Point;
                point.range = 10f;
                point.intensity = 1.5f;

                for (int frame = 0; frame < 2; frame++)
                {
                    GfxStream.Flush();
                    cam.Render();
                    var ops = ReadDrawOps(GfxStream.Recorded);
                    // 4 ForwardBase draws + 4 ForwardAdd draws (point light covers all 4 quads) = 8 draws.
                    Assert.Equal(8, ops.Count);
                    // Opaque front-to-back: OpqNear (-1) + its ForwardAdd (-1), then OpqFar (1) + its ForwardAdd (1).
                    Assert.Equal(-1f, ops[0].Model.m03, 3);
                    Assert.Equal(-1f, ops[1].Model.m03, 3);
                    Assert.Equal(1f, ops[2].Model.m03, 3);
                    Assert.Equal(1f, ops[3].Model.m03, 3);
                    // Transparent back-to-front: TrnFar (2) + its ForwardAdd (2), then TrnNear (-2) + its ForwardAdd (-2).
                    Assert.Equal(2f, ops[4].Model.m03, 3);
                    Assert.Equal(2f, ops[5].Model.m03, 3);
                    Assert.Equal(-2f, ops[6].Model.m03, 3);
                    Assert.Equal(-2f, ops[7].Model.m03, 3);
                    FrameBuilder.EndFrameShadowSlotCache();
                }
            }
            finally
            {
                QualitySettings.pixelLightCount = prevPixelLights;
                ShaderPassInfo.ResetForTests();
                ShaderPassInfo.s_CallForTests = prevPassCall;
            }
        }

        [Fact]
        public void SteadyStateTransparentWithSortingGroupAndPerObjectLightsZeroManagedAllocations()
        {
            Assert.True(RenderWorldNative.HasDrawTable);
            using var mock = MockStandardPasses();
            GraphicsSettings.defaultRenderPipeline = Track(new DummyPipelineAsset());
            GraphicsSettings.useScriptableRenderPipelineBatching = false;

            var cam = MakeCamera();
            var mesh = MakeQuadMesh("ZeroAllocTransQuad");
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Unbound/TestZeroAllocTrans\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var mat = Track(new Material(shader) { name = "ZeroAllocTransMat", renderQueue = 3000 });

            var sgGo = Track(new GameObject("ZeroAllocSg"));
            var sg = sgGo.AddComponent<SortingGroup>();
            sg.sortingOrder = 5;
            for (int i = 0; i < 8; i++)
            {
                var mr = MakeMeshRenderer($"T{i}", new Vector3(i * 0.5f, 0f, i * 0.25f), mesh, mat);
                mr.transform.SetParent(sgGo.transform, false);
            }

            var lightGo = Track(new GameObject("ZeroAllocPoint"));
            lightGo.transform.position = new Vector3(1f, 0f, -1f);
            var point = lightGo.AddComponent<Light>();
            point.type = LightType.Point;
            point.range = 10f;

            var ctx = new ScriptableRenderContext();
            var cb = new CommandBuffer();
            Assert.True(cam.TryGetCullingParameters(out var cullParams));
            var culling = ctx.Cull(ref cullParams);
            var drawing = new DrawingSettings(new ShaderTagId("UniversalForward"), new SortingSettings(cam)
            {
                criteria = SortingCriteria.CommonTransparent,
            })
            {
                enableInstancing = false,
                perObjectData = PerObjectData.LightData | PerObjectData.LightIndices,
            };
            var filtering = new FilteringSettings(RenderQueueRange.transparent);
            var rlp = new RendererListParams(culling, drawing, filtering);
            var rl = ctx.CreateRendererList(ref rlp);

            // Warm up steady state.
            for (int w = 0; w < 3; w++)
            {
                cb.Clear();
                cb.DrawRendererList(rl);
                GfxStream.Flush();
                ctx.ExecuteCommandBuffer(cb);
                ctx.Submit();
                FrameBuilder.EndFrameShadowSlotCache();
            }

            long before = GC.GetAllocatedBytesForCurrentThread();
            cb.Clear();
            cb.DrawRendererList(rl);
            GfxStream.Flush();
            ctx.ExecuteCommandBuffer(cb);
            ctx.Submit();
            long after = GC.GetAllocatedBytesForCurrentThread();
            cb.Dispose();

            Assert.Equal(0L, after - before);
        }

        [Fact]
        public void AddingRendererUnderExistingSortingGroupSyncsNatively()
        {
            Assert.True(RenderWorldNative.HasDrawTable);
            using var mock = MockStandardPasses();
            GraphicsSettings.defaultRenderPipeline = Track(new DummyPipelineAsset());
            GraphicsSettings.useScriptableRenderPipelineBatching = false;

            var cam = MakeCamera();
            var mesh = MakeQuadMesh("LateSgQuad");
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Unbound/TestLateSg\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var mat = Track(new Material(shader) { name = "LateSgMat", renderQueue = 3000 });

            var goGroupA = Track(new GameObject("LateGroupA"));
            var sgA = goGroupA.AddComponent<SortingGroup>();
            sgA.sortingOrder = 5;

            var rA1 = MakeMeshRenderer("A1", new Vector3(-2f, 0f, 0f), mesh, mat);
            rA1.transform.SetParent(goGroupA.transform, false);
            rA1.sortingOrder = 10;

            var rOutside = MakeMeshRenderer("Outside", new Vector3(2f, 0f, 0f), mesh, mat);
            rOutside.sortingOrder = 10; // Outside group order 10 > Group A order 5.

            List<(ulong Material, Matrix4x4 Model)> DrawTrans()
            {
                var ctx = new ScriptableRenderContext();
                Assert.True(cam.TryGetCullingParameters(out var cullParams));
                var culling = ctx.Cull(ref cullParams);
                var drawing = new DrawingSettings(new ShaderTagId("UniversalForward"), new SortingSettings(cam)
                {
                    criteria = SortingCriteria.CommonTransparent,
                })
                {
                    enableInstancing = false,
                    perObjectData = PerObjectData.None,
                };
                var filtering = new FilteringSettings(RenderQueueRange.transparent);
                var rlp = new RendererListParams(culling, drawing, filtering);
                var rl = ctx.CreateRendererList(ref rlp);
                var cb = new CommandBuffer();
                cb.DrawRendererList(rl);
                GfxStream.Flush();
                ctx.ExecuteCommandBuffer(cb);
                ctx.Submit();
                cb.Dispose();
                var ops = ReadDrawOps(GfxStream.Recorded);
                FrameBuilder.EndFrameShadowSlotCache();
                return ops;
            }

            // Warm SortingGroup sync before adding the new child renderer.
            var ops1 = DrawTrans();
            Assert.Equal(2, ops1.Count);
            Assert.Equal(-2f, ops1[0].Model.m03, 3);
            Assert.Equal(2f, ops1[1].Model.m03, 3);

            // Add a brand-new renderer directly under existing GroupA (own order 99, but enclosed by GroupA order 5!).
            var rLate = Track(new GameObject("LateChild"));
            rLate.transform.SetParent(goGroupA.transform, false);
            rLate.transform.position = new Vector3(0f, 0f, 0f);
            rLate.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mrLate = rLate.AddComponent<MeshRenderer>();
            mrLate.sharedMaterial = mat;
            mrLate.sortingOrder = 99;

            // Must sort inside GroupA (order 5) BEFORE Outside (order 10), even though mrLate.sortingOrder == 99!
            var ops2 = DrawTrans();
            Assert.Equal(3, ops2.Count);
            Assert.Equal(-2f, ops2[0].Model.m03, 3); // A1 (GroupA 5, child 10)
            Assert.Equal(0f, ops2[1].Model.m03, 3);  // LateChild (GroupA 5, child 99)
            Assert.Equal(2f, ops2[2].Model.m03, 3);  // Outside (order 10)
        }

        [Fact]
        public void BuiltinMaterialShaderSwitchInvalidatesCachedDrawTable()
        {
            Assert.True(RenderWorldNative.HasDrawTable);
            FrameBuilder.EnsureRegistered();
            GraphicsSettings.defaultRenderPipeline = null;

            var prevPassCall = ShaderPassInfo.s_CallForTests;
            var prevPixelLights = QualitySettings.pixelLightCount;
            try
            {
                ShaderPassInfo.ResetForTests();
                ShaderPassInfo.s_CallForTests = name =>
                {
                    bool hasAdd = name.Contains("TestBuiltinLit", StringComparison.Ordinal);
                    object[] passes = hasAdd
                        ? new object[]
                        {
                            new { name = "BASE", tags = new Dictionary<string, string> { ["LightMode"] = "ForwardBase" } },
                            new { name = "ADD", tags = new Dictionary<string, string> { ["LightMode"] = "ForwardAdd" } },
                        }
                        : new object[]
                        {
                            new { name = "BASE", tags = new Dictionary<string, string> { ["LightMode"] = "ForwardBase" } },
                        };
                    return JsonSerializer.Serialize(new
                    {
                        shader = name,
                        found = true,
                        tags = new Dictionary<string, string>(),
                        passes,
                    });
                };
                QualitySettings.pixelLightCount = 4;

                var cam = MakeCamera();
                cam.enabled = false;
                cam.allowHDR = false;
                cam.allowMSAA = false;
                cam.clearFlags = CameraClearFlags.SolidColor;
                var target = Track(new RenderTexture(16, 16, 16));
                cam.targetTexture = target;

                var mesh = MakeQuadMesh("SwitchQuad");
                var unlitShader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                    "Shader \"Unbound/TestBuiltinUnlit\" { SubShader { Pass { Tags { \"LightMode\"=\"ForwardBase\" } } } }"));
                var litShader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                    "Shader \"Unbound/TestBuiltinLit\" { SubShader { Pass { Tags { \"LightMode\"=\"ForwardBase\" } } Pass { Tags { \"LightMode\"=\"ForwardAdd\" } } } }"));
                var mat = Track(new Material(unlitShader) { name = "SwitchMat", renderQueue = 2000 });
                MakeMeshRenderer("Target", Vector3.zero, mesh, mat);

                var pointGo = Track(new GameObject("SwitchPoint"));
                pointGo.transform.position = new Vector3(0f, 0f, -1f);
                var point = pointGo.AddComponent<Light>();
                point.type = LightType.Point;
                point.range = 10f;

                // Frame 1 & 2 with Unlit shader (1 ForwardBase draw, no ForwardAdd).
                GfxStream.Flush();
                cam.Render();
                Assert.Single(ReadDrawOps(GfxStream.Recorded));
                FrameBuilder.EndFrameShadowSlotCache();

                // Switch shader to Lit (same queue 2000, same ForwardPasses.Count = 1, now has ForwardAdd!).
                mat.shader = litShader;
                GfxStream.Flush();
                cam.Render();
                Assert.Equal(2, ReadDrawOps(GfxStream.Recorded).Count);
                FrameBuilder.EndFrameShadowSlotCache();
            }
            finally
            {
                QualitySettings.pixelLightCount = prevPixelLights;
                ShaderPassInfo.ResetForTests();
                ShaderPassInfo.s_CallForTests = prevPassCall;
            }
        }

        [Fact]
        public void PerObjectDataLightDataOffsetPopulatedWithoutPriorFillLightIndices()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            Assert.True(RenderWorldNative.HasDrawTable);
            using var mock = MockStandardPasses();
            GraphicsSettings.defaultRenderPipeline = Track(new DummyPipelineAsset());
            GraphicsSettings.useScriptableRenderPipelineBatching = false;

            const int testLayer = 29;
            var cam = MakeCamera();
            cam.cullingMask = 1 << testLayer;
            var mesh = MakeQuadMesh("LightOffsetQuad");
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Unbound/TestLightOffset\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var mat = Track(new Material(shader) { name = "LightOffsetMat", renderQueue = 2000 });

            var r0 = MakeMeshRenderer("R0", new Vector3(-1f, 0f, 0f), mesh, mat);
            var r1 = MakeMeshRenderer("R1", new Vector3(1f, 0f, 0f), mesh, mat);
            r0.gameObject.layer = testLayer;
            r1.gameObject.layer = testLayer;

            var lightGo = Track(new GameObject("OffsetPoint"));
            lightGo.transform.position = new Vector3(0f, 0f, -1f);
            var point = lightGo.AddComponent<Light>();
            point.type = LightType.Point;
            point.range = 10f;
            point.cullingMask = 1 << testLayer;

            var ctx = new ScriptableRenderContext();
            Assert.True(cam.TryGetCullingParameters(out var cullParams));
            var culling = ctx.Cull(ref cullParams);
            // Do NOT call culling.FillLightAndReflectionProbeIndices before drawing!
            var drawing = new DrawingSettings(new ShaderTagId("UniversalForward"), new SortingSettings(cam)
            {
                criteria = SortingCriteria.None,
            })
            {
                enableInstancing = false,
                perObjectData = PerObjectData.LightData | PerObjectData.LightIndices,
            };
            var filtering = new FilteringSettings(RenderQueueRange.opaque);
            var rlp = new RendererListParams(culling, drawing, filtering);
            var rl = ctx.CreateRendererList(ref rlp);
            var cb = new CommandBuffer();
            cb.DrawRendererList(rl);
            GfxStream.Flush();
            ctx.ExecuteCommandBuffer(cb);
            ctx.Submit();
            cb.Dispose();

            var bytes = GfxStream.Recorded;
            var ops = ReadDrawOps(bytes);
            Assert.Equal(2, ops.Count);

            // Inspect unity_LightData vectors in the stream: R0 gets offset 0 (count 1), R1 gets offset 1 (count 1)!
            uint lightDataStrId = GfxStream.TryGetInternedPropertyId(Shader.PropertyToID("unity_LightData"));
            Assert.NotEqual(0u, lightDataStrId);
            var lightDataVecs = ReadDrawVectorProps(bytes, lightDataStrId);
            Assert.Equal(2, lightDataVecs.Count);
            Assert.Equal(0f, lightDataVecs[0].x, 3);
            Assert.Equal(1f, lightDataVecs[0].y, 3);
            Assert.Equal(1f, lightDataVecs[1].x, 3);
            Assert.Equal(1f, lightDataVecs[1].y, 3);
            FrameBuilder.EndFrameShadowSlotCache();
        }

        [Fact]
        public void DynamicRendererMovingUpdatesLightProbesNatively()
        {
            Assert.True(RenderWorldNative.HasDrawTable);
            using var mock = MockStandardPasses();
            GraphicsSettings.defaultRenderPipeline = Track(new DummyPipelineAsset());
            GraphicsSettings.useScriptableRenderPipelineBatching = false;

            var cam = MakeCamera();
            var mesh = MakeQuadMesh("ProbeMoveQuad");
            var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Unbound/TestProbeMove\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var mat = Track(new Material(shader) { name = "ProbeMoveMat", renderQueue = 2000 });
            var mr = MakeMeshRenderer("Mover", new Vector3(-2f, 0f, 0f), mesh, mat);
            mr.lightProbeUsage = LightProbeUsage.BlendProbes;

            // Build a probe set where x = -2 has high red DC (1.0) and x = +2.5 has low red DC (0.1).
            var probePositions = new[]
            {
                new Vector3(-2f, 0f, 0f),
                new Vector3(2.5f, 0f, 0f),
                new Vector3(0f, 4f, 0f),
                new Vector3(0f, 0f, 4f),
            };
            string probeJson = JsonSerializer.Serialize(new
            {
                positions = probePositions.SelectMany(p => new[] { p.x, p.y, p.z }),
                coefficients = probePositions.SelectMany(p => Enumerable.Range(0, 27).Select(k => k == 0 ? (p.x < 0f ? 1.0f : 0.1f) : 0f)),
                hullRays = Array.Empty<float>(),
                tetrahedra = Array.Empty<object>(),
            });
            var probes = Track(LightProbes.FromJson(JsonDocument.Parse(probeJson).RootElement));
            var prevProbes = LightmapSettings.lightProbes;
            try
            {
                LightmapSettings.lightProbes = probes;

                Vector4 DrawAndReadShAr()
                {
                    var ctx = new ScriptableRenderContext();
                    Assert.True(cam.TryGetCullingParameters(out var cullParams));
                    var culling = ctx.Cull(ref cullParams);
                    var drawing = new DrawingSettings(new ShaderTagId("UniversalForward"), new SortingSettings(cam)
                    {
                        criteria = SortingCriteria.CommonOpaque,
                    })
                    {
                        enableInstancing = false,
                        perObjectData = PerObjectData.LightProbe,
                    };
                    var filtering = new FilteringSettings(RenderQueueRange.opaque);
                    var rlp = new RendererListParams(culling, drawing, filtering);
                    var rl = ctx.CreateRendererList(ref rlp);
                    var cb = new CommandBuffer();
                    cb.DrawRendererList(rl);
                    GfxStream.Flush();
                    ctx.ExecuteCommandBuffer(cb);
                    ctx.Submit();
                    cb.Dispose();
                    var bytes = GfxStream.Recorded;
                    uint shArId = GfxStream.TryGetInternedPropertyId(Shader.PropertyToID("unity_SHAr"));
                    Assert.NotEqual(0u, shArId);
                    var vecs = ReadDrawVectorProps(bytes, shArId);
                    Assert.Single(vecs);
                    FrameBuilder.EndFrameShadowSlotCache();
                    return vecs[0];
                }

                // Frame 1 at x = -2 (red region): SHAr.w should be higher than at x = +2 (blue region).
                var shAtRed = DrawAndReadShAr();
                mr.transform.position = new Vector3(2.5f, 0f, 0f);
                var shAtBlue = DrawAndReadShAr();
                Assert.True(shAtRed.w > shAtBlue.w + 0.1f, $"Expected moving renderer to update light probe SHAr.w: red={shAtRed.w}, blue={shAtBlue.w}");
            }
            finally
            {
                LightmapSettings.lightProbes = prevProbes;
            }
        }

        static List<Vector4> ReadDrawVectorProps(ReadOnlySpan<byte> buf, uint targetPropStrId)
        {
            var values = new List<Vector4>();
            int pos = 0;
            while (pos < buf.Length)
            {
                byte op = buf[pos++];
                switch (op)
                {
                    case 3: pos += 24; break;
                    case 4: pos += 25; break;
                    case 5: pos += 16; break;
                    case 6:
                    {
                        uint flags = BitConverter.ToUInt32(buf.Slice(pos + 128, 4));
                        pos += 132 + ((flags & 512) != 0 ? 8 : 0);
                        break;
                    }
                    case 7: pos = SkipDrawProperty(buf, pos); break;
                    case 8: pos += 5; break;
                    case 9:
                    {
                        pos += 24 + 64 + 16 + 8;
                        byte flags = buf[pos++];
                        pos += 16;
                        if ((flags & 32) == 0)
                        {
                            uint n = BitConverter.ToUInt32(buf.Slice(pos, 4));
                            pos += 4;
                            for (uint i = 0; i < n; i++)
                            {
                                uint strId = BitConverter.ToUInt32(buf.Slice(pos, 4));
                                byte kind = buf[pos + 4];
                                if (strId == targetPropStrId && kind == 1)
                                {
                                    values.Add(new Vector4(
                                        BitConverter.ToSingle(buf.Slice(pos + 5, 4)),
                                        BitConverter.ToSingle(buf.Slice(pos + 9, 4)),
                                        BitConverter.ToSingle(buf.Slice(pos + 13, 4)),
                                        BitConverter.ToSingle(buf.Slice(pos + 17, 4))));
                                }
                                pos = SkipDrawProperty(buf, pos);
                            }
                        }
                        break;
                    }
                    case 15: pos += 4; break;
                    case 16:
                    {
                        uint n = BitConverter.ToUInt32(buf.Slice(pos, 4));
                        pos += 4 + (int)n * 4;
                        break;
                    }
                    case 19: pos += 1; break;
                    case 41: pos += 4; break;
                    case 44:
                    {
                        uint len = BitConverter.ToUInt32(buf.Slice(pos + 4, 4));
                        pos += 8 + (int)len;
                        break;
                    }
                    case 45:
                    {
                        uint count = BitConverter.ToUInt32(buf.Slice(pos, 4));
                        byte flags = buf[pos + 4];
                        pos += 5;
                        int floats = (int)count * 16;
                        if ((flags & 1) != 0) floats += (int)count * 4;
                        if ((flags & 2) != 0) floats += (int)count * 2;
                        if ((flags & 4) != 0) floats += (int)count * 4;
                        pos += floats * 4;
                        break;
                    }
                    case 46: pos += 12; break;
                    case 47: pos += 1; break;
                    default:
                        throw new InvalidOperationException($"Unexpected opcode {op} at offset {pos - 1} (len={buf.Length})");
                }
            }
            return values;
        }
    }
}
