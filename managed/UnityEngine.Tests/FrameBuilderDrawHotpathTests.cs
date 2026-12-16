using System;
using System.Collections.Generic;
using System.Text;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine.Rendering;
using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public class FrameBuilderDrawHotpathTests : IDisposable
    {
        readonly List<Object> m_Owned = new List<Object>();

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
            LightmapSettings.Reset();
            Shader.DisableKeyword("LIGHTMAP_ON");
            Shader.DisableKeyword("DIRLIGHTMAP_COMBINED");
            Shader.DisableKeyword("LOD_FADE_CROSSFADE");
            Shader.DisableKeyword("UNITY_UI_CLIP_RECT");
            GfxStream.Flush();
        }

        static bool TryFindInternedStringId(ReadOnlySpan<byte> recorded, string name, out uint id)
        {
            var utf8 = Encoding.UTF8.GetBytes(name);
            var tail = new byte[4 + utf8.Length];
            BitConverter.GetBytes((uint)utf8.Length).CopyTo(tail, 0);
            utf8.CopyTo(tail, 4);
            int pos = 5;
            while (pos <= recorded.Length - tail.Length)
            {
                int found = recorded.Slice(pos).IndexOf(tail);
                if (found < 0) break;
                int at = pos + found;
                if (recorded[at - 5] == 44) // GfxStream.DefineStringOp
                {
                    uint candidate = BitConverter.ToUInt32(recorded.Slice(at - 4, 4));
                    if (candidate > 0 && candidate < 1_000_000)
                    {
                        id = candidate;
                        return true;
                    }
                }
                pos = at + 1;
            }
            id = 0;
            return false;
        }

        static byte[] KeywordPattern(ReadOnlySpan<byte> recorded, string name, bool enabled)
        {
            if (!TryFindInternedStringId(recorded, name, out uint id)) return null;
            var pattern = new byte[6];
            pattern[0] = 8; // GfxStream.KeywordOp
            BitConverter.GetBytes(id).CopyTo(pattern, 1);
            pattern[5] = enabled ? (byte)1 : (byte)0;
            return pattern;
        }

        static int CountKeyword(ReadOnlySpan<byte> recorded, string name, bool enabled)
        {
            var pattern = KeywordPattern(recorded, name, enabled);
            return pattern == null ? 0 : CountOccurrences(recorded, pattern);
        }

        static int IndexOfKeyword(ReadOnlySpan<byte> recorded, string name, bool enabled)
        {
            var pattern = KeywordPattern(recorded, name, enabled);
            return pattern == null ? -1 : IndexOfPattern(recorded, pattern);
        }

        static int CountOccurrences(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
        {
            int count = 0;
            int pos = 0;
            while (pos <= haystack.Length - needle.Length)
            {
                int found = haystack.Slice(pos).IndexOf(needle);
                if (found < 0) break;
                count++;
                pos += found + 1;
            }
            return count;
        }

        static int IndexOfPattern(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle, int start = 0)
        {
            int found = haystack.Slice(start).IndexOf(needle);
            return found < 0 ? -1 : start + found;
        }

        Mesh MakeTriangleMesh()
        {
            var mesh = Track(new Mesh
            {
                vertices = new[] { Vector3.zero, Vector3.up, Vector3.right },
                triangles = new[] { 0, 1, 2 },
            });
            mesh.RecalculateBounds();
            return mesh;
        }

        Material MakeForwardMaterial(out Shader shader, int queue = 2000)
        {
            shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/HotpathForward\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            return Track(new Material(shader) { renderQueue = queue });
        }

        IDisposable MockForwardPassInfo()
        {
            var prev = ShaderPassInfo.s_CallForTests;
            ShaderPassInfo.ResetForTests();
            ShaderPassInfo.s_CallForTests = name =>
            {
                var deps = name == "Tests/HotpathTerrainSplat"
                    ? new Dictionary<string, string>
                    {
                        ["BaseMapShader"] = "Tests/HotpathTerrainBase",
                        ["BaseMapGenShader"] = "Tests/HotpathTerrainBase",
                    }
                    : new Dictionary<string, string>();
                return System.Text.Json.JsonSerializer.Serialize(new
                {
                    shader = name,
                    found = true,
                    tags = new Dictionary<string, string>(),
                    dependencies = deps,
                    passes = new[]
                    {
                        new { name = "ForwardLit", tags = new Dictionary<string, string> { ["LightMode"] = "UniversalForward" } },
                    },
                });
            };
            return new CallbackDispose(() =>
            {
                ShaderPassInfo.ResetForTests();
                ShaderPassInfo.s_CallForTests = prev;
            });
        }

        sealed class CallbackDispose : IDisposable
        {
            readonly Action m_Action;
            internal CallbackDispose(Action action) => m_Action = action;
            public void Dispose() => m_Action();
        }

        [Fact]
        public void KeywordCoalescing_ConsecutiveLightmappedDrawsEmitSingleTogglePair()
        {
            using var mock = MockForwardPassInfo();
            var prevSources = FrameBuilder.Sources.ToArray();
            var cam = Track(new GameObject("Cam")).AddComponent<Camera>();
            var mesh = MakeTriangleMesh();
            var mat = MakeForwardMaterial(out _);
            var lmColor = Track(new Texture2D(4, 4, TextureFormat.RGBA32, false));
            var lmDir = Track(new Texture2D(4, 4, TextureFormat.RGBA32, false));
            LightmapSettings.lightmapsMode = LightmapsMode.CombinedDirectional;
            LightmapSettings.lightmaps = new[] { new LightmapData { lightmapColor = lmColor, lightmapDir = lmDir } };

            var data = new CullingData { Camera = cam };
            try
            {
                FrameBuilder.Sources.Clear();
                for (int i = 0; i < 4; i++)
                {
                    var go = Track(new GameObject("LM" + i));
                    go.transform.position = new Vector3(0, 0, i + 1);
                    go.AddComponent<MeshFilter>().sharedMesh = mesh;
                    var r = go.AddComponent<MeshRenderer>();
                    r.sharedMaterial = mat;
                    r.lightmapIndex = 0;
                    r.lightmapScaleOffset = new Vector4(1f, 1f, i * 0.1f, 0f);
                    data.Visible.Add(r);
                }

                var tags = new List<ShaderTagId> { new ShaderTagId("UniversalForward") };
                var drawing = new DrawingSettings(tags[0], new SortingSettings(cam) { criteria = SortingCriteria.CommonOpaque })
                {
                    perObjectData = PerObjectData.Lightmaps,
                };
                var filtering = new FilteringSettings(RenderQueueRange.all);

                GfxStream.Flush();
                FrameBuilder.DrawRendererList(data, drawing, filtering, tags);
                var recorded = GfxStream.Recorded;
                Assert.Equal(1, CountKeyword(recorded, "LIGHTMAP_ON", true));
                Assert.Equal(1, CountKeyword(recorded, "LIGHTMAP_ON", false));
                Assert.Equal(1, CountKeyword(recorded, "DIRLIGHTMAP_COMBINED", true));
                Assert.Equal(1, CountKeyword(recorded, "DIRLIGHTMAP_COMBINED", false));
                Assert.False(Shader.IsKeywordEnabled("LIGHTMAP_ON"));

                // Alternating lightmapped -> unlightmapped -> lightmapped emits 2 enable + 2 disable pairs.
                data.Visible[1].lightmapIndex = -1;
                data.Visible[2].lightmapIndex = -1;
                GfxStream.Flush();
                FrameBuilder.DrawRendererList(data, drawing, filtering, tags);
                recorded = GfxStream.Recorded;
                Assert.Equal(2, CountKeyword(recorded, "LIGHTMAP_ON", true));
                Assert.Equal(2, CountKeyword(recorded, "LIGHTMAP_ON", false));

                // Control: globally enabled LIGHTMAP_ON emits zero stream toggles and remains enabled.
                Shader.EnableKeyword("LIGHTMAP_ON");
                GfxStream.Flush();
                FrameBuilder.DrawRendererList(data, drawing, filtering, tags);
                recorded = GfxStream.Recorded;
                Assert.Equal(0, CountKeyword(recorded, "LIGHTMAP_ON", true));
                Assert.Equal(0, CountKeyword(recorded, "LIGHTMAP_ON", false));
                Assert.True(Shader.IsKeywordEnabled("LIGHTMAP_ON"));
            }
            finally
            {
                data.Dispose();
                FrameBuilder.Sources.Clear();
                FrameBuilder.Sources.AddRange(prevSources);
            }
        }

        [Fact]
        public unsafe void KeywordCoalescing_BrgCrossFadeAndOrdinaryRendererTransitions()
        {
            using var mock = MockForwardPassInfo();
            var prevSources = FrameBuilder.Sources.ToArray();
            var cam = Track(new GameObject("Cam")).AddComponent<Camera>();
            var mesh = MakeTriangleMesh();
            var mat = MakeForwardMaterial(out _);

            var go = Track(new GameObject("Plain"));
            go.transform.position = new Vector3(0, 0, 5);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var renderer = go.AddComponent<MeshRenderer>();
            renderer.sharedMaterial = mat;

            BatchMeshID meshId = default;
            BatchMaterialID matId = default;
            BatchID batchId = default;
            BatchDrawCommandFlags cmd0Flags = BatchDrawCommandFlags.LODCrossFadeKeyword;
            BatchDrawCommandFlags cmd1Flags = BatchDrawCommandFlags.LODCrossFadeKeyword;
            BatchDrawCommandFlags cmd2Flags = BatchDrawCommandFlags.None;

            using var buf = new GraphicsBuffer(GraphicsBuffer.Target.Raw, 64, 4);
            using var group = new BatchRendererGroup((g, ctx, output, user) =>
            {
                var d = (BatchCullingOutputDrawCommands*)output.drawCommands.GetUnsafePtr();
                d->drawCommandCount = 3;
                d->drawCommands = (BatchDrawCommand*)UnsafeUtility.Malloc(3 * sizeof(BatchDrawCommand), 16, Allocator.TempJob);
                d->visibleInstanceCount = 3;
                d->visibleInstances = (int*)UnsafeUtility.Malloc(3 * sizeof(int), 16, Allocator.TempJob);
                d->visibleInstances[0] = 0;
                d->visibleInstances[1] = 1;
                d->visibleInstances[2] = 2;
                d->drawRangeCount = 1;
                d->drawRanges = (BatchDrawRange*)UnsafeUtility.Malloc(sizeof(BatchDrawRange), 16, Allocator.TempJob);
                d->drawRanges[0] = new BatchDrawRange
                {
                    drawCommandsType = BatchDrawCommandType.Direct,
                    drawCommandsBegin = 0,
                    drawCommandsCount = 3,
                    filterSettings = new BatchFilterSettings
                    {
                        renderingLayerMask = 1,
                        layer = 0,
                        shadowCastingMode = ShadowCastingMode.Off,
                        receiveShadows = true,
                        sceneCullingMask = 1UL << 63,
                    },
                };
                for (int i = 0; i < 3; i++)
                {
                    d->drawCommands[i] = new BatchDrawCommand
                    {
                        visibleOffset = (uint)i,
                        visibleCount = 1,
                        batchID = batchId,
                        materialID = matId,
                        meshID = meshId,
                        submeshIndex = 0,
                        flags = i == 0 ? cmd0Flags : i == 1 ? cmd1Flags : cmd2Flags,
                        sortingPosition = -10 - i,
                    };
                }
                return default;
            }, IntPtr.Zero);

            meshId = group.RegisterMesh(mesh);
            matId = group.RegisterMaterial(mat);
            using var meta = new NativeArray<MetadataValue>(0, Allocator.Temp);
            batchId = BatchRendererGroup.BufferTarget == BatchBufferTarget.ConstantBuffer
                ? group.AddBatch(meta, buf.bufferHandle, 0, 256)
                : group.AddBatch(meta, buf.bufferHandle);
            Assert.NotEqual(BatchID.Null, batchId);

            var data = new CullingData { Camera = cam };
            try
            {
                FrameBuilder.Sources.Clear();
                data.Visible.Add(renderer);
                cam.TryGetCullingParameters(out var cullParams);
                BatchCulling.CullCamera(data, ref cullParams, cam);

                var tags = new List<ShaderTagId> { new ShaderTagId("UniversalForward") };
                var drawing = new DrawingSettings(tags[0], new SortingSettings(cam) { criteria = SortingCriteria.None });
                var filtering = new FilteringSettings(RenderQueueRange.all);

                // Global LOD_FADE_CROSSFADE OFF: 2 consecutive crossfade BRG draws coalesce into 1 ON + 1 OFF.
                GfxStream.Flush();
                FrameBuilder.DrawRendererList(data, drawing, filtering, tags);
                var recorded = GfxStream.Recorded;
                if (Compat.RenderingMeasured)
                {
                    Assert.Equal(1, CountKeyword(recorded, "LOD_FADE_CROSSFADE", true));
                    Assert.Equal(1, CountKeyword(recorded, "LOD_FADE_CROSSFADE", false));
                }
                else
                {
                    Assert.Equal(0, CountKeyword(recorded, "LOD_FADE_CROSSFADE", true));
                }

                // Global LOD_FADE_CROSSFADE ON: plain renderer keeps it ON, cmd0/cmd1 keep it ON,
                // cmd2 (non-crossfade BRG) turns it OFF once and list end restores it ON once.
                Shader.EnableKeyword("LOD_FADE_CROSSFADE");
                GfxStream.Flush();
                FrameBuilder.DrawRendererList(data, drawing, filtering, tags);
                recorded = GfxStream.Recorded;
                if (Compat.RenderingMeasured)
                {
                    Assert.Equal(1, CountKeyword(recorded, "LOD_FADE_CROSSFADE", false));
                    Assert.Equal(1, CountKeyword(recorded, "LOD_FADE_CROSSFADE", true));
                }
                Assert.True(Shader.IsKeywordEnabled("LOD_FADE_CROSSFADE"));
            }
            finally
            {
                BatchCulling.Release(data.Batches);
                data.Dispose();
                FrameBuilder.Sources.Clear();
                FrameBuilder.Sources.AddRange(prevSources);
            }
        }

        sealed class CanvasAndPlainSource : FrameBuilder.IDrawSource
        {
            public Mesh Mesh;
            public Material Material;
            public void CollectCameraDraws(FrameBuilder.CameraContext camera, List<FrameBuilder.DrawItem> into)
            {
                ulong mh = Mesh.Sync();
                for (int i = 0; i < 3; i++)
                {
                    into.Add(new FrameBuilder.DrawItem
                    {
                        Mesh = mh,
                        Submesh = 0,
                        Material = Material,
                        Model = Matrix4x4.identity,
                        Color = Color.white,
                        Queue = Material.renderQueue,
                        Sequence = FrameBuilder.NextSequence(),
                        CanvasDraw = i < 2,
                    });
                }
            }
            public void CollectOverlayDraws(List<FrameBuilder.DrawItem> into) { }
        }

        [Fact]
        public void KeywordCoalescing_CanvasDrawDisablesAndRestoresGlobalUiClipRectOnce()
        {
            using var mock = MockForwardPassInfo();
            var prevSources = FrameBuilder.Sources.ToArray();
            var cam = Track(new GameObject("Cam")).AddComponent<Camera>();
            var mesh = MakeTriangleMesh();
            var mat = MakeForwardMaterial(out _);
            var data = new CullingData { Camera = cam };
            try
            {
                FrameBuilder.Sources.Clear();
                FrameBuilder.Sources.Add(new CanvasAndPlainSource { Mesh = mesh, Material = mat });
                Shader.EnableKeyword("UNITY_UI_CLIP_RECT");
                var tags = new List<ShaderTagId> { new ShaderTagId("UniversalForward") };
                var drawing = new DrawingSettings(tags[0], new SortingSettings(cam) { criteria = SortingCriteria.None });
                GfxStream.Flush();
                FrameBuilder.DrawRendererList(data, drawing, new FilteringSettings(RenderQueueRange.all), tags);
                var recorded = GfxStream.Recorded;
                // Two consecutive CanvasDraw items coalesce into a single OFF before item 0 and a single ON before item 2.
                Assert.Equal(1, CountKeyword(recorded, "UNITY_UI_CLIP_RECT", false));
                Assert.Equal(1, CountKeyword(recorded, "UNITY_UI_CLIP_RECT", true));
                Assert.True(Shader.IsKeywordEnabled("UNITY_UI_CLIP_RECT"));
            }
            finally
            {
                data.Dispose();
                FrameBuilder.Sources.Clear();
                FrameBuilder.Sources.AddRange(prevSources);
            }
        }

        [Fact]
        public void KeywordCoalescing_SpriteMaskInteractionFlushesBeforeMaskDraws()
        {
            using var mock = MockForwardPassInfo();
            var prevSources = FrameBuilder.Sources.ToArray();
            var cam = Track(new GameObject("Cam")).AddComponent<Camera>();
            var mesh = MakeTriangleMesh();
            var mat = MakeForwardMaterial(out _);
            var lmColor = Track(new Texture2D(4, 4, TextureFormat.RGBA32, false));
            LightmapSettings.lightmapsMode = LightmapsMode.NonDirectional;
            LightmapSettings.lightmaps = new[] { new LightmapData { lightmapColor = lmColor } };

            var lmGo = Track(new GameObject("LM"));
            lmGo.AddComponent<MeshFilter>().sharedMesh = mesh;
            var lmRenderer = lmGo.AddComponent<MeshRenderer>();
            lmRenderer.sharedMaterial = mat;
            lmRenderer.lightmapIndex = 0;

            var tex = Track(new Texture2D(4, 4, TextureFormat.RGBA32, false));
            var sprite = Track(Sprite.Create(tex, new Rect(0, 0, 4, 4), new Vector2(0.5f, 0.5f)));
            var maskGo = Track(new GameObject("Mask"));
            var mask = maskGo.AddComponent<SpriteMask>();
            mask.sprite = sprite;

            var maskedGo = Track(new GameObject("Masked"));
            var sr = maskedGo.AddComponent<SpriteRenderer>();
            sr.sprite = sprite;
            sr.sharedMaterial = mat;
            sr.maskInteraction = SpriteMaskInteraction.VisibleInsideMask;

            var data = new CullingData { Camera = cam };
            try
            {
                FrameBuilder.Sources.Clear();
                data.Visible.Add(lmRenderer);
                data.Visible.Add(sr);
                var tags = new List<ShaderTagId> { new ShaderTagId("UniversalForward") };
                var drawing = new DrawingSettings(tags[0], new SortingSettings(cam) { criteria = SortingCriteria.None })
                {
                    perObjectData = PerObjectData.Lightmaps,
                };
                GfxStream.Flush();
                FrameBuilder.DrawRendererList(data, drawing, new FilteringSettings(RenderQueueRange.all), tags);
                var recorded = GfxStream.Recorded;
                int lmOn = IndexOfKeyword(recorded, "LIGHTMAP_ON", true);
                int lmOff = IndexOfKeyword(recorded, "LIGHTMAP_ON", false);
                Assert.True(lmOn >= 0 && lmOff > lmOn);
                // SpriteMasking emits StateOverrideOp (18), hasBlock=1, mask=RenderStateMask.Stencil (8)
                // before drawing the mask / masked sprite; LIGHTMAP_ON must flush off first.
                byte[] stencilOverridePattern = { 18, 1, 8, 0, 0, 0 };
                int stateOverride = IndexOfPattern(recorded, stencilOverridePattern);
                Assert.True(stateOverride > lmOff, "Draw-scoped LIGHTMAP_ON must flush before SpriteMasking.Before");
            }
            finally
            {
                data.Dispose();
                FrameBuilder.Sources.Clear();
                FrameBuilder.Sources.AddRange(prevSources);
            }
        }

        [Fact]
        public void ReflectionProbes_GatedByPerObjectDataReflectionProbes()
        {
            using var mock = MockForwardPassInfo();
            var prevSources = FrameBuilder.Sources.ToArray();
            var cam = Track(new GameObject("Cam")).AddComponent<Camera>();
            var mesh = MakeTriangleMesh();
            var mat = MakeForwardMaterial(out _);
            var cube = Track(new Cubemap(4, TextureFormat.RGBA32, false));
            var probe = Track(new GameObject("Probe")).AddComponent<ReflectionProbe>();
            probe.mode = ReflectionProbeMode.Baked;
            probe.size = new Vector3(10f, 10f, 10f);
            probe.bakedTexture = cube;

            var go = Track(new GameObject("Cube"));
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r = go.AddComponent<MeshRenderer>();
            r.sharedMaterial = mat;

            var data = new CullingData { Camera = cam };
            try
            {
                FrameBuilder.Sources.Clear();
                data.Visible.Add(r);
                var tags = new List<ShaderTagId> { new ShaderTagId("UniversalForward") };
                var filtering = new FilteringSettings(RenderQueueRange.all);
                byte[] specCube0 = Encoding.UTF8.GetBytes("unity_SpecCube0");

                // PerObjectData.None (e.g., ShadowCaster / DepthOnly): no per-object reflection probe uniforms.
                var drawingNone = new DrawingSettings(tags[0], new SortingSettings(cam)) { perObjectData = PerObjectData.None };
                GfxStream.Flush();
                FrameBuilder.DrawRendererList(data, drawingNone, filtering, tags);
                Assert.Equal(0, CountOccurrences(GfxStream.Recorded, specCube0));

                // Control: PerObjectData.ReflectionProbes binds unity_SpecCube0.
                var drawingProbes = new DrawingSettings(tags[0], new SortingSettings(cam)) { perObjectData = PerObjectData.ReflectionProbes };
                GfxStream.Flush();
                FrameBuilder.DrawRendererList(data, drawingProbes, filtering, tags);
                Assert.True(CountOccurrences(GfxStream.Recorded, specCube0) > 0);
            }
            finally
            {
                data.Dispose();
                FrameBuilder.Sources.Clear();
                FrameBuilder.Sources.AddRange(prevSources);
            }
        }

        [Fact]
        public void PerObjectLights_PropertyBlockOverridesAndSharedZeroLightsStayIsolated()
        {
            var cam = Track(new GameObject("Cam")).AddComponent<Camera>();
            var mesh = MakeTriangleMesh();
            var mat = MakeForwardMaterial(out _);
            var light = Track(new GameObject("Sun")).AddComponent<Light>();
            light.type = LightType.Directional;

            var plainA = Track(new GameObject("PlainA"));
            plainA.AddComponent<MeshFilter>().sharedMesh = mesh;
            var rA = plainA.AddComponent<MeshRenderer>();
            rA.sharedMaterial = mat;

            var mpbGo = Track(new GameObject("WithBlock"));
            mpbGo.AddComponent<MeshFilter>().sharedMesh = mesh;
            var rB = mpbGo.AddComponent<MeshRenderer>();
            rB.sharedMaterial = mat;
            var block = new MaterialPropertyBlock();
            int lightDataId = Shader.PropertyToID("unity_LightData");
            int lightIndicesId = Shader.PropertyToID("unity_LightIndices");
            block.SetVector(lightDataId, new Vector4(9f, 7f, 0f, 0f));
            block.SetVectorArray(lightIndicesId, new[] { new Vector4(3f, 2f, 1f, 0f), Vector4.zero });
            rB.SetPropertyBlock(block);

            var plainC = Track(new GameObject("PlainC"));
            plainC.AddComponent<MeshFilter>().sharedMesh = mesh;
            var rC = plainC.AddComponent<MeshRenderer>();
            rC.sharedMaterial = mat;
            rC.renderingLayerMask = 1u << 3;

            var data = new CullingData { Camera = cam };
            data.Lights = new NativeArray<VisibleLight>(1, Allocator.Temp);
            data.Lights[0] = new VisibleLight(light, default, false, false, false);
            using var lightMap = new NativeArray<int>(new[] { -1 }, Allocator.Temp);
            data.SetLightIndexMap(lightMap);
            try
            {
                using var scope = DrawPropertyPool.Begin();
                var items = new List<FrameBuilder.DrawItem>
                {
                    new FrameBuilder.DrawItem { Renderer = rA, Material = rA.DrawnMaterial(0, mat) },
                    new FrameBuilder.DrawItem { Renderer = rB, Material = rB.DrawnMaterial(0, mat) },
                    new FrameBuilder.DrawItem { Renderer = rC, Material = rC.DrawnMaterial(0, mat) },
                };
                FrameBuilder.ApplyPerObjectLights(data, items, mainLight: 0, lightmaps: false);

                // Plain renderers A and C get mainLit=1, count=0.
                Assert.Equal(new Vector4(0f, 0f, 1f, 0f), (Vector4)items[0].Properties[lightDataId]);
                Assert.Equal(new Vector4(0f, 0f, 1f, 0f), (Vector4)items[2].Properties[lightDataId]);
                // Renderer B's MaterialPropertyBlock overrides unity_LightData and unity_LightIndices.
                Assert.Equal(new Vector4(9f, 7f, 0f, 0f), (Vector4)items[1].Properties[lightDataId]);
                var bIndices = Assert.IsType<Vector4[]>(items[1].Properties[lightIndicesId]);
                Assert.Equal(new Vector4(3f, 2f, 1f, 0f), bIndices[0]);

                // Mutating C through WithRenderingLayer must copy instead of mutating shared zero-light dictionary.
                bool owned = false;
                var withRlm = FrameBuilder.WithRenderingLayer(rC.renderingLayerMask, items[2].Properties, ref owned, srp: true);
                Assert.True(owned);
                Assert.True(withRlm.ContainsKey(Shader.PropertyToID("unity_RenderingLayer")));
                Assert.False(items[0].Properties.ContainsKey(Shader.PropertyToID("unity_RenderingLayer")));
                // Lightmapped renderer in SRP gets zero SH with unity_SHC.w == 1 (matching
                // default(SphericalHarmonicsL2).ShaderConstants).
                var prevPipeline = GraphicsSettings.defaultRenderPipeline;
                var fakePipeline = Track(ScriptableObject.CreateInstance<DummyPipelineAsset>());
                GraphicsSettings.defaultRenderPipeline = fakePipeline;
                try
                {
                    var lmGo = Track(new GameObject("LmShCheck"));
                    lmGo.AddComponent<MeshFilter>().sharedMesh = mesh;
                    var lmR = lmGo.AddComponent<MeshRenderer>();
                    lmR.sharedMaterial = mat;
                    lmR.lightmapIndex = 0;
                    var lmTex = Track(new Texture2D(4, 4, TextureFormat.RGBA32, false));
                    LightmapSettings.lightmaps = new[] { new LightmapData { lightmapColor = lmTex } };
                    var kw = new List<string>();
                    var lmProps = BakedLighting.Apply(lmR, null, kw, lightmaps: true, probes: true);
                    Assert.Equal(Vector4.zero, (Vector4)lmProps[Shader.PropertyToID("unity_SHAr")]);
                    Assert.Equal(Vector4.zero, (Vector4)lmProps[Shader.PropertyToID("unity_SHBb")]);
                    Assert.Equal(new Vector4(0f, 0f, 0f, 1f), (Vector4)lmProps[Shader.PropertyToID("unity_SHC")]);
                }
                finally
                {
                    GraphicsSettings.defaultRenderPipeline = prevPipeline;
                }
            }
            finally
            {
                data.Dispose();
            }
        }

        sealed class DummyPipelineAsset : RenderPipelineAsset
        {
            protected override RenderPipeline CreatePipeline() => null;
        }

        [Fact]
        public void SortRendererList_MatchesCompareForListAcrossCriteriaTieBreaksAndNaN()
        {
            var items = new List<FrameBuilder.DrawItem>
            {
                new FrameBuilder.DrawItem { Queue = 2000, Distance = 10f, Sequence = 5, SortingLayer = 0, SortingOrder = 0 },
                new FrameBuilder.DrawItem { Queue = 2000, Distance = 10f, Sequence = 2, SortingLayer = 0, SortingOrder = 0 },
                new FrameBuilder.DrawItem { Queue = 2000, Distance = -0f, Sequence = 9, SortingLayer = 0, SortingOrder = 0 },
                new FrameBuilder.DrawItem { Queue = 2000, Distance = 0f, Sequence = 4, SortingLayer = 0, SortingOrder = 0 },
                new FrameBuilder.DrawItem { Queue = 2000, Distance = float.NaN, Sequence = 7, SortingLayer = 0, SortingOrder = 0 },
                new FrameBuilder.DrawItem { Queue = 2000, Distance = float.NaN, Sequence = 1, SortingLayer = 0, SortingOrder = 0 },
                new FrameBuilder.DrawItem { Queue = 1999, Distance = 50f, Sequence = 8, SortingLayer = 0, SortingOrder = 0 },
                new FrameBuilder.DrawItem { Queue = 2450, Distance = 3f, Sequence = 3, SortingLayer = 0, SortingOrder = 0 },
                new FrameBuilder.DrawItem { Queue = 2000, Distance = 10f, Sequence = 6, SortingLayer = 0, SortingOrder = 0 },
            };

            var criteriaSet = new[]
            {
                SortingCriteria.CommonOpaque,
                SortingCriteria.CommonTransparent,
                SortingCriteria.RenderQueue | SortingCriteria.QuantizedFrontToBack,
                SortingCriteria.RenderQueue | SortingCriteria.BackToFront,
                SortingCriteria.RenderQueue,
                SortingCriteria.SortingLayer | SortingCriteria.RenderQueue,
                SortingCriteria.SortingLayer | SortingCriteria.RendererPriority | SortingCriteria.RenderQueue | SortingCriteria.BackToFront,
            };

            foreach (var criteria in criteriaSet)
            {
                // Non-monotonic initial order & non-monotonic Sequence.
                var actual = new[] { 8, 3, 0, 5, 2, 7, 1, 6, 4 };
                var expected = (int[])actual.Clone();
                FrameBuilder.SortRendererList(items, actual, criteria);
                Array.Sort(expected, (a, b) => FrameBuilder.CompareForList(items[a], items[b], criteria));
                Assert.Equal(expected, actual);
            }

            // Now with strictly monotonic Sequence and monotonic indices (triggers the 12-byte QueueDistKey fast path).
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                it.Sequence = i + 1;
                items[i] = it;
            }
            foreach (var criteria in criteriaSet)
            {
                var actual = new int[items.Count];
                for (int i = 0; i < actual.Length; i++) actual[i] = i;
                var expected = (int[])actual.Clone();
                FrameBuilder.SortRendererList(items, actual, criteria);
                Array.Sort(expected, (a, b) => FrameBuilder.CompareForList(items[a], items[b], criteria));
                Assert.Equal(expected, actual);
            }

            // Now with non-zero SortingLayer/SortingOrder and SortingGroups (triggers GeneralSortKey and fallback).
            var grouped = new List<FrameBuilder.DrawItem>
            {
                new FrameBuilder.DrawItem { Queue = 3000, Distance = 5f, Sequence = 1, SortingLayer = 1, SortingOrder = 2 },
                new FrameBuilder.DrawItem { Queue = 3000, Distance = 10f, Sequence = 2, SortingLayer = 0, SortingOrder = 5 },
                new FrameBuilder.DrawItem
                {
                    Queue = 3000, Distance = 1f, Sequence = 3, SortingLayer = 0, SortingOrder = 0,
                    Groups = new[] { new FrameBuilder.SortLevel { Id = 10, SortingLayer = 1, SortingOrder = 1, Distance = 20f } },
                },
                new FrameBuilder.DrawItem
                {
                    Queue = 3000, Distance = 2f, Sequence = 4, SortingLayer = 0, SortingOrder = 1,
                    Groups = new[] { new FrameBuilder.SortLevel { Id = 10, SortingLayer = 1, SortingOrder = 1, Distance = 20f } },
                },
            };
            var gActual = new[] { 0, 1, 2, 3 };
            var gExpected = new[] { 0, 1, 2, 3 };
            FrameBuilder.SortRendererList(grouped, gActual, SortingCriteria.CommonTransparent);
            Array.Sort(gExpected, (a, b) => FrameBuilder.CompareForList(grouped[a], grouped[b], SortingCriteria.CommonTransparent));
            Assert.Equal(gExpected, gActual);

            // Large N (> 16) with SortingGroups exercises IntroSortIndices + PartitionIndices.
            var largeGrouped = new List<FrameBuilder.DrawItem>(32);
            var groupA = new[] { new FrameBuilder.SortLevel { Id = 100, SortingLayer = 0, SortingOrder = 1, Distance = 12f } };
            var groupB = new[] { new FrameBuilder.SortLevel { Id = 200, SortingLayer = 0, SortingOrder = 0, Distance = 25f } };
            var groupNested = new[]
            {
                new FrameBuilder.SortLevel { Id = 100, SortingLayer = 0, SortingOrder = 1, Distance = 12f },
                new FrameBuilder.SortLevel { Id = 101, SortingLayer = 0, SortingOrder = 2, Distance = 8f },
            };
            var gRng = new System.Random(98765);
            for (int i = 0; i < 32; i++)
            {
                FrameBuilder.SortLevel[] g = (i % 4) switch
                {
                    0 => groupA,
                    1 => groupB,
                    2 => groupNested,
                    _ => null,
                };
                largeGrouped.Add(new FrameBuilder.DrawItem
                {
                    Queue = 3000,
                    Distance = (float)(gRng.NextDouble() * 50.0),
                    Sequence = i + 1,
                    SortingLayer = 0,
                    SortingOrder = (i % 7) - 3,
                    Groups = g,
                });
            }
            var lgActual = new int[largeGrouped.Count];
            for (int i = 0; i < lgActual.Length; i++) lgActual[i] = i;
            var lgExpected = (int[])lgActual.Clone();
            FrameBuilder.SortRendererList(largeGrouped, lgActual, SortingCriteria.CommonTransparent);
            Array.Sort(lgExpected, (a, b) => FrameBuilder.CompareForList(largeGrouped[a], largeGrouped[b], SortingCriteria.CommonTransparent));
            Assert.Equal(lgExpected, lgActual);

            // Non-transitive CompareTransparent control (> 16 items mixing grouped and ungrouped items
            // with identical sorting layer, order, and distance): PartitionIndices must stay in bounds.
            var nonTransitive = new List<FrameBuilder.DrawItem>(20);
            var ntGroup = new[] { new FrameBuilder.SortLevel { Id = 300, SortingLayer = 0, SortingOrder = 0, Distance = 5f } };
            for (int i = 0; i < 20; i++)
            {
                if (i == 0)
                    nonTransitive.Add(new FrameBuilder.DrawItem { Queue = 3000, Distance = 5f, Sequence = 0 });
                else if (i == 9)
                    nonTransitive.Add(new FrameBuilder.DrawItem { Queue = 2500, Distance = 5f, Sequence = 0, Groups = ntGroup });
                else if (i == 19)
                    nonTransitive.Add(new FrameBuilder.DrawItem { Queue = 2000, Distance = 5f, Sequence = 1 });
                else
                    nonTransitive.Add(new FrameBuilder.DrawItem { Queue = 3000, Distance = 1f, Sequence = i + 10 });
            }
            var ntOrder = new int[nonTransitive.Count];
            for (int i = 0; i < ntOrder.Length; i++) ntOrder[i] = i;
            FrameBuilder.SortRendererList(nonTransitive, ntOrder, SortingCriteria.CommonTransparent);
            var ntSorted = (int[])ntOrder.Clone();
            Array.Sort(ntSorted);
            for (int i = 0; i < ntSorted.Length; i++) Assert.Equal(i, ntSorted[i]);

            // Large N (> 16) exercises IntroSort partitioning, median-of-3, equal-distance ties, and NaN.
            var large = new List<FrameBuilder.DrawItem>(96);
            var rng = new System.Random(12345);
            for (int i = 0; i < 96; i++)
            {
                float dist = (i % 13 == 0) ? float.NaN : (i % 7 == 0) ? 10f : (float)(rng.NextDouble() * 100.0 - 20.0);
                large.Add(new FrameBuilder.DrawItem
                {
                    Queue = 2000 + (i % 4) * 100,
                    Distance = dist,
                    Sequence = i + 1,
                    SortingLayer = i % 3 == 0 ? 1 : 0,
                    SortingOrder = (i % 5) - 2,
                });
            }
            foreach (var criteria in new[] { SortingCriteria.CommonOpaque, SortingCriteria.CommonTransparent, SortingCriteria.RenderQueue | SortingCriteria.RendererPriority | SortingCriteria.QuantizedFrontToBack })
            {
                var lActual = new int[large.Count];
                for (int i = 0; i < lActual.Length; i++) lActual[i] = i;
                var lExpected = (int[])lActual.Clone();
                FrameBuilder.SortRendererList(large, lActual, criteria);
                Array.Sort(lExpected, (a, b) => FrameBuilder.CompareForList(large[a], large[b], criteria));
                Assert.Equal(lExpected, lActual);
            }
        }

        [Fact]
        public void DrawRendererList_SteadyStateZeroManagedAllocations()
        {
            using var mock = MockForwardPassInfo();
            var prevSources = FrameBuilder.Sources.ToArray();
            var cam = Track(new GameObject("Cam")).AddComponent<Camera>();
            var mesh = MakeTriangleMesh();
            var mat = MakeForwardMaterial(out _);
            var lmColor = Track(new Texture2D(4, 4, TextureFormat.RGBA32, false));
            LightmapSettings.lightmapsMode = LightmapsMode.NonDirectional;
            LightmapSettings.lightmaps = new[] { new LightmapData { lightmapColor = lmColor } };
            var cube = Track(new Cubemap(4, TextureFormat.RGBA32, false));
            var probe = Track(new GameObject("Probe")).AddComponent<ReflectionProbe>();
            probe.mode = ReflectionProbeMode.Baked;
            probe.size = new Vector3(50f, 50f, 50f);
            probe.bakedTexture = cube;
            var sun = Track(new GameObject("Sun")).AddComponent<Light>();
            sun.type = LightType.Directional;

            var data = new CullingData { Camera = cam };
            data.Lights = new NativeArray<VisibleLight>(1, Allocator.Temp);
            data.Lights[0] = new VisibleLight(sun, default, false, false, false);
            using var lightMap = new NativeArray<int>(new[] { -1 }, Allocator.Temp);
            data.SetLightIndexMap(lightMap);
            try
            {
                FrameBuilder.Sources.Clear();
                for (int i = 0; i < 16; i++)
                {
                    var go = Track(new GameObject("Obj" + i));
                    go.transform.position = new Vector3(i * 0.5f, 0f, 5f + i);
                    go.AddComponent<MeshFilter>().sharedMesh = mesh;
                    var r = go.AddComponent<MeshRenderer>();
                    r.sharedMaterial = mat;
                    r.lightmapIndex = (i % 2 == 0) ? 0 : -1;
                    r.lightmapScaleOffset = new Vector4(1f, 1f, i * 0.05f, 0f);
                    r.renderingLayerMask = (i % 3 == 0) ? (1u << 2) : 1u;
                    data.Visible.Add(r);
                }

                var tags = new List<ShaderTagId> { new ShaderTagId("UniversalForward") };
                var drawing = new DrawingSettings(tags[0], new SortingSettings(cam) { criteria = SortingCriteria.CommonOpaque })
                {
                    perObjectData = PerObjectData.Lightmaps | PerObjectData.LightData | PerObjectData.LightIndices | PerObjectData.ReflectionProbes,
                    mainLightIndex = 0,
                };
                var filtering = new FilteringSettings(RenderQueueRange.all);

                // Warm up pools, caches, and GfxStream backing buffer.
                for (int w = 0; w < 3; w++)
                {
                    FrameBuilder.DrawRendererList(data, drawing, filtering, tags);
                    GfxStream.Flush();
                }

                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int iter = 0; iter < 20; iter++)
                {
                    FrameBuilder.DrawRendererList(data, drawing, filtering, tags);
                    GfxStream.Flush();
                }
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                Assert.Equal(0L, allocated);
            }
            finally
            {
                data.Dispose();
                FrameBuilder.Sources.Clear();
                FrameBuilder.Sources.AddRange(prevSources);
            }
        }

        [Fact]
        public void TerrainRenderer_CachedPatchesFilterReuseAndInvalidation()
        {
            using var mock = MockForwardPassInfo();
            var prevSources = FrameBuilder.Sources.ToArray();
            var cam = Track(new GameObject("Cam")).AddComponent<Camera>();
            cam.transform.position = new Vector3(64f, 40f, -40f);
            cam.transform.LookAt(new Vector3(64f, 0f, 32f));
            var td = Track(new TerrainData { heightmapResolution = 65, size = new Vector3(64f, 10f, 64f) });
            var baseShader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/HotpathTerrainBase\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }"));
            var splatShader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/HotpathTerrainSplat\" { SubShader { Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } Dependency \"BaseMapShader\" = \"Tests/HotpathTerrainBase\" }"));
            var mat = Track(new Material(splatShader) { renderQueue = 2000 });
            var tGo = Track(new GameObject("Terrain"));
            var terrain = tGo.AddComponent<Terrain>();
            terrain.terrainData = td;
            terrain.materialTemplate = mat;
            terrain.drawTreesAndFoliage = false;
            terrain.basemapDistance = 500f;
            terrain.heightmapPixelError = 1f;

            // Give both terrains varied heights so fine LOD (level 0) is active before neighbor coarsening.
            var initHeights = td.GetHeights(0, 0, 65, 65);
            for (int y = 0; y < 65; y++)
                for (int x = 0; x < 65; x++)
                    initHeights[y, x] = ((x + y) & 1) == 0 ? 0.4f : 0.1f;
            td.SetHeights(0, 0, initHeights);

            // Right neighbor for LOD-stitching cache invalidation control.
            var rightTd = Track(new TerrainData { heightmapResolution = 65, size = new Vector3(64f, 10f, 64f) });
            var rightHeights = rightTd.GetHeights(0, 0, 65, 65);
            for (int y = 0; y < 65; y++)
                for (int x = 0; x < 65; x++)
                    rightHeights[y, x] = ((x + y) & 1) == 0 ? 0.5f : 0.1f;
            rightTd.SetHeights(0, 0, rightHeights);
            var rightGo = Track(new GameObject("TerrainRight"));
            rightGo.transform.position = new Vector3(64f, 0f, 0f);
            var rightTerrain = rightGo.AddComponent<Terrain>();
            rightTerrain.terrainData = rightTd;
            rightTerrain.materialTemplate = mat;
            rightTerrain.drawTreesAndFoliage = false;
            rightTerrain.basemapDistance = 500f;
            rightTerrain.heightmapPixelError = 1f;
            terrain.SetNeighbors(null, null, rightTerrain, null);
            rightTerrain.SetNeighbors(terrain, null, null, null);

            var data = new CullingData { Camera = cam };
            try
            {
                FrameBuilder.Sources.Clear();
                var tr = terrain.Renderer;
                var rightTr = rightTerrain.Renderer;
                Assert.NotNull(tr);
                Assert.NotNull(rightTr);
                data.Visible.Add(tr);

                var tags = new List<ShaderTagId> { new ShaderTagId("UniversalForward") };
                var drawing = new DrawingSettings(tags[0], new SortingSettings(cam) { criteria = SortingCriteria.CommonOpaque });

                // 1. Opaque list draws patches and caches them across repeated passes in the same frame.
                using (var ctxScope = FrameBuilder.RentContext(cam))
                {
                    // Populate both terrains' patch trees once so neighbors are linked.
                    var rightWarmup = new List<FrameBuilder.DrawItem>();
                    rightTr.CollectDraws(ctxScope.Context, rightWarmup);

                    var items1 = new List<FrameBuilder.DrawItem>();
                    tr.CollectDraws(ctxScope.Context, items1);
                    Assert.NotEmpty(items1);
                    Assert.NotNull(tr.BaseMaterialForTest);
                    Assert.Equal(tr.PassesForTest[0], items1[0].Material);

                    // Transparent list drops all opaque terrain patches via upfront material filter (0 commands).
                    GfxStream.PassTags(new[] { "UniversalForward" });
                    GfxStream.Flush();
                    FrameBuilder.DrawRendererList(data, drawing, new FilteringSettings(RenderQueueRange.transparent), tags);
                    Assert.Equal(0, GfxStream.Recorded.Length);

                    var items2 = new List<FrameBuilder.DrawItem>();
                    tr.CollectDraws(ctxScope.Context, items2);
                    Assert.Equal(items1.Count, items2.Count);
                    for (int i = 0; i < items1.Count; i++)
                        Assert.Equal(items1[i].Mesh, items2[i].Mesh);

                    // 3. Heightmap mutation invalidates cached patches and produces updated mesh handles.
                    var heights = td.GetHeights(0, 0, 65, 65);
                    heights[16, 16] = 0.8f;
                    td.SetHeights(0, 0, heights);
                    var items3 = new List<FrameBuilder.DrawItem>();
                    tr.CollectDraws(ctxScope.Context, items3);
                    Assert.NotEmpty(items3);
                    bool anyHeightMeshChanged = items3.Count != items1.Count;
                    for (int i = 0; !anyHeightMeshChanged && i < items3.Count; i++)
                        if (items3[i].Mesh != items1[i].Mesh) anyHeightMeshChanged = true;
                    Assert.True(anyHeightMeshChanged, "Heightmap change must invalidate cached terrain patches");

                    // 4. Neighbor LOD change invalidates cached patches via m_CachedNeighbourVer* (stitching).
                    var beforeNeighbor = new List<FrameBuilder.DrawItem>();
                    tr.CollectDraws(ctxScope.Context, beforeNeighbor);
                    rightTerrain.heightmapMaximumLOD = 1;
                    var rightCoarse = new List<FrameBuilder.DrawItem>();
                    rightTr.CollectDraws(ctxScope.Context, rightCoarse);
                    var afterNeighbor = new List<FrameBuilder.DrawItem>();
                    tr.CollectDraws(ctxScope.Context, afterNeighbor);
                    bool anyNeighborMeshChanged = afterNeighbor.Count != beforeNeighbor.Count;
                    for (int i = 0; !anyNeighborMeshChanged && i < afterNeighbor.Count; i++)
                        if (afterNeighbor[i].Mesh != beforeNeighbor[i].Mesh) anyNeighborMeshChanged = true;
                    Assert.True(anyNeighborMeshChanged, "Neighbor LOD StateVersion change must invalidate cached border patches");

                    // 5. basemapDistance change invalidates cached patches and switches splat -> base material.
                    terrain.basemapDistance = 0.5f;
                    var itemsBaseDist = new List<FrameBuilder.DrawItem>();
                    tr.CollectDraws(ctxScope.Context, itemsBaseDist);
                    Assert.NotEmpty(itemsBaseDist);
                    Assert.Equal(tr.BaseMaterialForTest, itemsBaseDist[0].Material);

                    // 6. Camera position change invalidates cached patches (crosses basemapDistance).
                    terrain.basemapDistance = 120f;
                    var itemsNearCam = new List<FrameBuilder.DrawItem>();
                    tr.CollectDraws(ctxScope.Context, itemsNearCam);
                    Assert.Equal(tr.PassesForTest[0], itemsNearCam[0].Material);
                }

                cam.transform.position = new Vector3(64f, 40f, -250f);
                cam.transform.LookAt(new Vector3(64f, 0f, 32f));
                using (var farCamCtx = FrameBuilder.RentContext(cam))
                {
                    var itemsFarCam = new List<FrameBuilder.DrawItem>();
                    tr.CollectDraws(farCamCtx.Context, itemsFarCam);
                    Assert.NotEmpty(itemsFarCam);
                    Assert.Equal(tr.BaseMaterialForTest, itemsFarCam[0].Material);
                }

                // 7. Terrain origin change invalidates cached patches (updates Model and basemap distance).
                cam.transform.position = new Vector3(64f, 40f, -40f);
                cam.transform.LookAt(new Vector3(64f, 0f, 32f));
                using (var originCtx = FrameBuilder.RentContext(cam))
                {
                    var itemsAtZero = new List<FrameBuilder.DrawItem>();
                    tr.CollectDraws(originCtx.Context, itemsAtZero);
                    Assert.Equal(tr.PassesForTest[0], itemsAtZero[0].Material);
                    Assert.Equal(0f, itemsAtZero[0].Model.m03);

                    tGo.transform.position = new Vector3(300f, 0f, 0f);
                    cam.transform.LookAt(new Vector3(332f, 0f, 32f));
                }
                using (var movedCtx = FrameBuilder.RentContext(cam))
                {
                    var itemsMoved = new List<FrameBuilder.DrawItem>();
                    tr.CollectDraws(movedCtx.Context, itemsMoved);
                    Assert.NotEmpty(itemsMoved);
                    Assert.Equal(300f, itemsMoved[0].Model.m03);
                    Assert.Equal(tr.BaseMaterialForTest, itemsMoved[0].Material);
                }
            }
            finally
            {
                data.Dispose();
                FrameBuilder.Sources.Clear();
                FrameBuilder.Sources.AddRange(prevSources);
            }
        }

        [Fact]
        public void RenderWorldNative_WorldBoundsOverrideResetAndReapplySameBounds()
        {
            Assert.True(RenderWorldNative.HasNative);
            var camGo = Track(new GameObject("Cam"));
            camGo.transform.position = Vector3.zero;
            camGo.transform.rotation = Quaternion.identity;
            var cam = camGo.AddComponent<Camera>();
            cam.nearClipPlane = 0.1f;
            cam.farClipPlane = 100f;
            cam.cullingMask = 1;

            var mesh = MakeTriangleMesh();
            var mat = MakeForwardMaterial(out _);
            var go = Track(new GameObject("StaticBoundsObj"));
            go.layer = 0;
            go.transform.position = new Vector3(0f, 0f, 5f);
            go.AddComponent<MeshFilter>().sharedMesh = mesh;
            var r = go.AddComponent<MeshRenderer>();
            r.sharedMaterial = mat;

            Assert.True(cam.TryGetCullingParameters(out var cullParams));

            // 1. Default transform/mesh bounds A are inside the camera frustum.
            var id0 = Culling.Cull(ref cullParams);
            Assert.Contains(r, Culling.Get(id0).Visible);
            Culling.EndFrame();

            // 2. Apply off-frustum world bounds override B: native cull must exclude r.
            var farBounds = new Bounds(new Vector3(0f, 0f, 10000f), Vector3.one);
            r.bounds = farBounds;
            var id1 = Culling.Cull(ref cullParams);
            Assert.DoesNotContain(r, Culling.Get(id1).Visible);
            Culling.EndFrame();

            // 3. ResetBounds restores transform/mesh bounds A in native RenderWorld.
            r.ResetBounds();
            var id2 = Culling.Cull(ref cullParams);
            Assert.Contains(r, Culling.Get(id2).Visible);
            Culling.EndFrame();

            // 4. Re-applying the exact same override B must push B to native again (not skip via stale cache).
            r.bounds = farBounds;
            var id3 = Culling.Cull(ref cullParams);
            Assert.DoesNotContain(r, Culling.Get(id3).Visible);
            Assert.True(RenderWorldNative.TryGetRendererWorldBounds(r, out var actualWb));
            Assert.Equal(farBounds.center, actualWb.center);
            Assert.Equal(farBounds.extents, actualWb.extents);
            Culling.EndFrame();
        }

        [Fact]
        public void BakedLighting_ApplyShadowmaskSetsKeywordsWithoutBoxingLightmapST()
        {
            var prevDefaultPipeline = GraphicsSettings.defaultRenderPipeline;
            var prevQualityPipeline = QualitySettings.renderPipeline;
            GraphicsSettings.defaultRenderPipeline = null;
            QualitySettings.renderPipeline = null;
            var prevMode = QualitySettings.shadowmaskMode;
            var lmColor = Track(new Texture2D(4, 4, TextureFormat.RGBA32, false));
            var lmMask = Track(new Texture2D(4, 4, TextureFormat.RGBA32, false));
            LightmapSettings.lightmaps = new[] { new LightmapData { lightmapColor = lmColor, shadowMask = lmMask } };
            var go = Track(new GameObject("Obj"));
            var r = go.AddComponent<MeshRenderer>();
            r.lightmapIndex = 0;
            r.lightmapScaleOffset = new Vector4(0.5f, 0.5f, 0.25f, 0.25f);
            var light = Track(new GameObject("Light")).AddComponent<Light>();
            light.type = LightType.Directional;
            light.bakingOutput = new LightBakingOutput
            {
                isBaked = true,
                lightmapBakeType = LightmapBakeType.Mixed,
                mixedLightingMode = MixedLightingMode.Shadowmask,
            };
            try
            {
                QualitySettings.shadowmaskMode = ShadowmaskMode.Shadowmask;
                var keywords = new List<string>();
                using (DrawPropertyPool.Begin())
                {
                    var props = BakedLighting.ApplyShadowmask(r, light, lightmaps: false, null, keywords);
                    Assert.Equal(new[] { "SHADOWS_SHADOWMASK", "LIGHTMAP_SHADOW_MIXING" }, keywords);
                    Assert.Equal(new Vector4(0.5f, 0.5f, 0.25f, 0.25f), (Vector4)props[Shader.PropertyToID("unity_LightmapST")]);
                }

                // Steady-state allocation check inside DrawPropertyPool.Begin().
                uint kwBits = 0;
                bool owned = false;
                using (DrawPropertyPool.Begin())
                    BakedLighting.ApplyShadowmask(r, light, lightmaps: false, null, ref owned, ref kwBits);

                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 20; i++)
                {
                    owned = false;
                    kwBits = 0;
                    using (DrawPropertyPool.Begin())
                        BakedLighting.ApplyShadowmask(r, light, lightmaps: false, null, ref owned, ref kwBits);
                }
                Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
                Assert.Equal(BakedLighting.KeywordShadowsShadowmask | BakedLighting.KeywordLightmapShadowMixing, kwBits);
            }
            finally
            {
                QualitySettings.shadowmaskMode = prevMode;
                GraphicsSettings.defaultRenderPipeline = prevDefaultPipeline;
                QualitySettings.renderPipeline = prevQualityPipeline;
            }
        }

        [Fact]
        public void BakedLighting_SubtractiveMixedLightSetsShadowMixingOrZeroesDirectLightOnLightmappedRenderers()
        {
            var prevDefaultPipeline = GraphicsSettings.defaultRenderPipeline;
            var prevQualityPipeline = QualitySettings.renderPipeline;
            var prevLightmaps = LightmapSettings.lightmaps;
            GraphicsSettings.defaultRenderPipeline = null;
            QualitySettings.renderPipeline = null;
            var lmColor = Track(new Texture2D(4, 4, TextureFormat.RGBA32, false));
            LightmapSettings.lightmaps = new[] { new LightmapData { lightmapColor = lmColor } };
            var staticGo = Track(new GameObject("StaticRoad"));
            var staticRenderer = staticGo.AddComponent<MeshRenderer>();
            staticRenderer.lightmapIndex = 0;
            var dynamicGo = Track(new GameObject("DynamicCar"));
            var dynamicRenderer = dynamicGo.AddComponent<MeshRenderer>();
            dynamicRenderer.lightmapIndex = -1;
            var sun = Track(new GameObject("Sun")).AddComponent<Light>();
            sun.type = LightType.Directional;
            sun.bakingOutput = new LightBakingOutput
            {
                isBaked = true,
                lightmapBakeType = LightmapBakeType.Mixed,
                mixedLightingMode = MixedLightingMode.Subtractive,
            };
            try
            {
                Assert.True(BakedLighting.MixesSubtractive(sun));
                Assert.False(BakedLighting.CastsRealtimeShadow(sun, staticRenderer));
                Assert.True(BakedLighting.CastsRealtimeShadow(sun, dynamicRenderer));

                var keywords = new List<string>();
                using (DrawPropertyPool.Begin())
                {
                    var props = BakedLighting.ApplyShadowmask(staticRenderer, sun, lightmaps: true, null, keywords, screenShadows: true);
                    Assert.Equal(new[] { "LIGHTMAP_SHADOW_MIXING" }, keywords);
                    Assert.Null(props);
                }

                // Without screen shadows, UnityGI_Base does not reset o_gi.light, so direct _LightColor0 is zeroed.
                keywords.Clear();
                using (DrawPropertyPool.Begin())
                {
                    var props = BakedLighting.ApplyShadowmask(staticRenderer, sun, lightmaps: true, null, keywords, screenShadows: false);
                    Assert.Empty(keywords);
                    Assert.NotNull(props);
                    Assert.Equal(Vector4.zero, (Vector4)props[Shader.PropertyToID("_LightColor0")]);
                }

                // Control: dynamic (non-lightmapped) renderers still receive full realtime direct light.
                keywords.Clear();
                using (DrawPropertyPool.Begin())
                {
                    var props = BakedLighting.ApplyShadowmask(dynamicRenderer, sun, lightmaps: true, null, keywords, screenShadows: true);
                    Assert.Empty(keywords);
                    Assert.Null(props);
                }

                // Controls: null light and SRP pipeline active both preserve CastsRealtimeShadow == true.
                Assert.True(BakedLighting.CastsRealtimeShadow(null, staticRenderer));
                var shadowmaskLight = Track(new GameObject("MaskSun")).AddComponent<Light>();
                shadowmaskLight.type = LightType.Directional;
                shadowmaskLight.lightShadowCasterMode = LightShadowCasterMode.NonLightmappedOnly;
                shadowmaskLight.bakingOutput = new LightBakingOutput
                {
                    isBaked = true,
                    lightmapBakeType = LightmapBakeType.Mixed,
                    mixedLightingMode = MixedLightingMode.Shadowmask,
                };
                Assert.False(BakedLighting.CastsRealtimeShadow(shadowmaskLight, staticRenderer));
                var dummyPipe = Track(ScriptableObject.CreateInstance<DummySrpAsset>());
                GraphicsSettings.defaultRenderPipeline = dummyPipe;
                Assert.True(BakedLighting.CastsRealtimeShadow(shadowmaskLight, staticRenderer));
                Assert.True(BakedLighting.CastsRealtimeShadow(sun, staticRenderer));
                GraphicsSettings.defaultRenderPipeline = null;

                // Control: ForwardLights.Classify skips Subtractive mixed point/vertex/SH lights for
                // lightmapped renderers while keeping them for dynamic renderers.
                var subPoint = Track(new GameObject("SubPoint")).AddComponent<Light>();
                subPoint.type = LightType.Point;
                subPoint.range = 20f;
                subPoint.intensity = 2f;
                subPoint.renderMode = LightRenderMode.ForceVertex;
                subPoint.bakingOutput = new LightBakingOutput
                {
                    isBaked = true,
                    lightmapBakeType = LightmapBakeType.Mixed,
                    mixedLightingMode = MixedLightingMode.Subtractive,
                };
                var cam = Track(new GameObject("Cam")).AddComponent<Camera>();
                ForwardLights.BeginCamera(cam);
                var objLights = new ForwardLights.ObjectLights();
                var bounds = new Bounds(Vector3.zero, Vector3.one);
                ForwardLights.Classify(bounds, 0, objLights, baseLight: sun, skipSubtractive: true);
                Assert.DoesNotContain(subPoint, objLights.Pixel);
                Assert.DoesNotContain(subPoint, objLights.Vertex);
                Assert.DoesNotContain(subPoint, objLights.Spherical);
                Assert.Contains(shadowmaskLight, objLights.Pixel);
                ForwardLights.Classify(bounds, 0, objLights, baseLight: sun, skipSubtractive: false);
                Assert.Contains(subPoint, objLights.Vertex);
            }
            finally
            {
                ForwardLights.ClearDomainState();
                LightmapSettings.lightmaps = prevLightmaps;
                GraphicsSettings.defaultRenderPipeline = prevDefaultPipeline;
                QualitySettings.renderPipeline = prevQualityPipeline;
            }
        }

        sealed class DummySrpAsset : UnityEngine.Rendering.RenderPipelineAsset
        {
            protected override UnityEngine.Rendering.RenderPipeline CreatePipeline() => null;
        }

        [Fact]
        public void ReflectionProbe_ApplyBoundsReusesPooledVector4BoxesInsideDrawScope()
        {
            var cube = Track(new Cubemap(4, TextureFormat.RGBA32, false));
            var probe = Track(new GameObject("Probe")).AddComponent<ReflectionProbe>();
            probe.mode = ReflectionProbeMode.Baked;
            probe.size = new Vector3(20f, 20f, 20f);
            probe.blendDistance = 1.5f;
            probe.bakedTexture = cube;
            ReflectionProbe.BeginFrame();

            var bounds = new Bounds(Vector3.zero, Vector3.one);
            int cube0 = Shader.PropertyToID("unity_SpecCube0");
            int min0 = Shader.PropertyToID("unity_SpecCube0_BoxMin");
            int max0 = Shader.PropertyToID("unity_SpecCube0_BoxMax");
            int pos0 = Shader.PropertyToID("unity_SpecCube0_ProbePosition");

            foreach (bool srp in new[] { false, true })
            {
                // Verify expected values inside a draw property scope.
                using (DrawPropertyPool.Begin())
                {
                    bool owned = false;
                    var props = ReflectionProbe.Apply(bounds, ReflectionProbeUsage.BlendProbes, null, ref owned, srp);
                    Assert.NotNull(props);
                    Assert.Same(cube, props[cube0]);
                    Assert.Equal(new Vector4(-10f, -10f, -10f, 1f), (Vector4)props[min0]);
                    Assert.Equal(new Vector4(10f, 10f, 10f, srp ? 1.5f : 0f), (Vector4)props[max0]);
                    Assert.Equal(Vector4.zero, (Vector4)props[pos0]);
                }

                // Warm up pool and verify steady-state zero heap allocations (no Vector4 boxing).
                using (DrawPropertyPool.Begin())
                {
                    bool owned = false;
                    ReflectionProbe.Apply(bounds, ReflectionProbeUsage.BlendProbes, null, ref owned, srp);
                }

                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 20; i++)
                {
                    bool owned = false;
                    using (DrawPropertyPool.Begin())
                        ReflectionProbe.Apply(bounds, ReflectionProbeUsage.BlendProbes, null, ref owned, srp);
                }
                Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - before);
            }

            // Control: outside any DrawPropertyPool scope, consecutive calls return independent boxes.
            var first = ReflectionProbe.Apply(new Bounds(Vector3.zero, Vector3.one), ReflectionProbeUsage.BlendProbes, null, srp: false);
            probe.size = new Vector3(40f, 40f, 40f);
            ReflectionProbe.BeginFrame();
            var second = ReflectionProbe.Apply(new Bounds(Vector3.zero, Vector3.one), ReflectionProbeUsage.BlendProbes, null, srp: false);
            Assert.Equal(new Vector4(-10f, -10f, -10f, 1f), (Vector4)first[min0]);
            Assert.Equal(new Vector4(-20f, -20f, -20f, 1f), (Vector4)second[min0]);
        }

        [Fact]
        public void BuiltinShadowCasters_SkipReflectionProbeProperties()
        {
            var prevPassInfo = ShaderPassInfo.s_CallForTests;
            var prevDefaultPipeline = GraphicsSettings.defaultRenderPipeline;
            var prevQualityPipeline = QualitySettings.renderPipeline;
            var prevShadows = QualitySettings.shadows;
            var prevShadowDist = QualitySettings.shadowDistance;
            var prevCascades = QualitySettings.shadowCascades;
            var prevSources = FrameBuilder.Sources.ToArray();
            ShaderPassInfo.ResetForTests();
            ShaderPassInfo.s_CallForTests = name => System.Text.Json.JsonSerializer.Serialize(new
            {
                shader = name,
                found = true,
                tags = new Dictionary<string, string> { ["RenderType"] = "Opaque" },
                passes = new[]
                {
                    new { name = "ForwardBase", tags = new Dictionary<string, string> { ["LightMode"] = "ForwardBase" } },
                    new { name = "ShadowCaster", tags = new Dictionary<string, string> { ["LightMode"] = "ShadowCaster" } },
                },
            });
            try
            {
                GraphicsSettings.defaultRenderPipeline = null;
                QualitySettings.renderPipeline = null;
                QualitySettings.shadows = ShadowQuality.All;
                QualitySettings.shadowDistance = 50f;
                QualitySettings.shadowCascades = 1;

                var camGo = Track(new GameObject("Cam"));
                camGo.transform.position = new Vector3(0f, 0f, -5f);
                camGo.transform.LookAt(Vector3.zero);
                var cam = camGo.AddComponent<Camera>();
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.nearClipPlane = 0.1f;
                cam.farClipPlane = 100f;

                var lightGo = Track(new GameObject("Sun"));
                lightGo.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
                var light = lightGo.AddComponent<Light>();
                light.type = LightType.Directional;
                light.shadows = LightShadows.Hard;

                var cube = Track(new Cubemap(4, TextureFormat.RGBA32, false));
                var probe = Track(new GameObject("Probe")).AddComponent<ReflectionProbe>();
                probe.mode = ReflectionProbeMode.Baked;
                probe.size = new Vector3(20f, 20f, 20f);
                probe.bakedTexture = cube;
                ReflectionProbe.BeginFrame();

                var shader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                    "Shader \"Tests/BuiltinShadowProbe\" { SubShader { Pass { Tags { \"LightMode\"=\"ForwardBase\" } } Pass { Tags { \"LightMode\"=\"ShadowCaster\" } } } }"));
                var mat = Track(new Material(shader) { renderQueue = 2000 });
                var mesh = MakeTriangleMesh();
                var go = Track(new GameObject("Caster"));
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                var r = go.AddComponent<MeshRenderer>();
                r.sharedMaterial = mat;
                r.shadowCastingMode = ShadowCastingMode.ShadowsOnly;

                // EmitLightingGlobals(srp: false) never emits unity_SpecCube0_BoxMax; only
                // per-object ReflectionProbe.Apply does.
                byte[] specCube0BoxMax = Encoding.UTF8.GetBytes("unity_SpecCube0_BoxMax");

                // ShadowsOnly draws only in the built-in ShadowCaster pass: must NOT bind per-object reflection probes.
                GfxStream.Flush();
                FrameBuilder.s_DrawCount = 0;
                cam.Render();
                Assert.True(FrameBuilder.s_DrawCount > 0);
                Assert.Null(r.m_ReflectionCache);
                Assert.Equal(0, CountOccurrences(GfxStream.Recorded, specCube0BoxMax));

                // Control: switching to ShadowCastingMode.On also draws ForwardBase, which DOES bind per-object reflection probes.
                r.shadowCastingMode = ShadowCastingMode.On;
                GfxStream.Flush();
                cam.Render();
                Assert.NotNull(r.m_ReflectionCache);
                Assert.True(CountOccurrences(GfxStream.Recorded, specCube0BoxMax) > 0);
            }
            finally
            {
                ShaderPassInfo.ResetForTests();
                ShaderPassInfo.s_CallForTests = prevPassInfo;
                GraphicsSettings.defaultRenderPipeline = prevDefaultPipeline;
                QualitySettings.renderPipeline = prevQualityPipeline;
                QualitySettings.shadows = prevShadows;
                QualitySettings.shadowDistance = prevShadowDist;
                QualitySettings.shadowCascades = prevCascades;
                FrameBuilder.Sources.Clear();
                FrameBuilder.Sources.AddRange(prevSources);
            }
        }
    }
}
