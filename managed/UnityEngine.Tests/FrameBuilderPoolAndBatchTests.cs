using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine.Rendering;
using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public class FrameBuilderPoolAndBatchTests
    {
        [Fact]
        public void CommandBuffer_PreservesOrderingReuseMpbIsolationAndZeroSteadyAllocations()
        {
            int floatId = Shader.PropertyToID("_PoolTest_TestFloat");
            int intId = Shader.PropertyToID("_PoolTest_TestInt");
            int integerId = Shader.PropertyToID("_PoolTest_TestInteger");
            int vecId = Shader.PropertyToID("_PoolTest_TestVec");
            int colorId = Shader.PropertyToID("_PoolTest_TestColor");
            int matId = Shader.PropertyToID("_PoolTest_TestMat");
            int floatArrId = Shader.PropertyToID("_PoolTest_TestFloatArr");
            int vecArrId = Shader.PropertyToID("_PoolTest_TestVecArr");
            int matArrId = Shader.PropertyToID("_PoolTest_TestMatArr");
            int texId = Shader.PropertyToID("_PoolTest_TestTex");
            int mpbValId = Shader.PropertyToID("_PoolTest_MpbVal");
            const string globalKw = "_PoolTest_GLOBAL_KW";
            const string localKw = "_PoolTest_LOCAL_KW";

            var rt = new RenderTexture(16, 16, 16);
            rt.Create();
            var rt2 = new RenderTexture(16, 16, 0);
            rt2.Create();
            var mesh = new Mesh
            {
                vertices = new[] { Vector3.zero, Vector3.up, Vector3.right },
                triangles = new[] { 0, 1, 2 },
            };
            var shader = UnityEditor.ShaderUtil.CreateShaderAsset("Shader \"PoolTest/CmdTest\" { SubShader { Pass { } } }");
            var material = new Material(shader);
            var mpb = new MaterialPropertyBlock();
            var floats = new[] { 1f, 2f, 3f };
            var vecs = new[] { new Vector4(1, 2, 3, 4), new Vector4(5, 6, 7, 8) };
            var mats = new[] { Matrix4x4.identity, Matrix4x4.Translate(new Vector3(1, 2, 3)) };
            var view = Matrix4x4.Translate(new Vector3(0, 0, -5));
            var proj = Matrix4x4.Perspective(60f, 1f, 0.1f, 100f);
            var rtId1 = new RenderTargetIdentifier(rt);
            var rtId2 = new RenderTargetIdentifier(rt2);
            var gk = GlobalKeyword.Create(globalKw);
            var lk = new LocalKeyword(shader, localKw);

            var attachments = new NativeArray<AttachmentDescriptor>(1, Allocator.Temp);
            attachments[0] = new AttachmentDescriptor(rt.graphicsFormat)
            {
                loadStoreTarget = rtId1,
                loadAction = RenderBufferLoadAction.DontCare,
                storeAction = RenderBufferStoreAction.Store,
            };
            var subPasses = new NativeArray<SubPassDescriptor>(1, Allocator.Temp);
            subPasses[0] = new SubPassDescriptor { colorOutputs = new AttachmentIndexArray(0) };

            using var cb = new CommandBuffer { name = "PoolTestCmd" };
            try
            {
                // Verify ordering, multiple executions without Clear(), and MPB snapshot isolation.
                cb.SetGlobalFloat(floatId, 1.5f);
                cb.SetGlobalFloat(floatId, 4.25f);
                cb.SetGlobalInt(intId, 7);
                cb.SetGlobalInteger(integerId, 19);
                cb.SetGlobalVector(vecId, new Vector4(1, 2, 3, 4));
                cb.SetGlobalColor(colorId, new Color(0.25f, 0.5f, 0.75f, 1f));
                cb.SetGlobalMatrix(matId, view);
                cb.EnableKeyword(gk);
                cb.SetKeyword(material, lk, true);
                mpb.SetFloat(mpbValId, 99f);
                int drawCmdIdx = cb.CommandCount;
                cb.DrawMesh(mesh, Matrix4x4.identity, material, 0, 0, mpb);
                // Mutating MPB after recording must not mutate the recorded snapshot.
                mpb.SetFloat(mpbValId, -1f);
                var recordedSnapshot = Assert.IsType<Dictionary<int, object>>(cb.m_Commands[drawCmdIdx].Obj2);
                Assert.NotSame(mpb.m_Values, recordedSnapshot);
                Assert.Equal(99f, (float)recordedSnapshot[mpbValId]);

                // Invalid DrawMesh calls must not allocate or leak a pooled MPB snapshot.
                int propDictUsedBeforeInvalid = cb.m_PropDictUsed;
                Assert.Throws<ArgumentNullException>(() => cb.DrawMesh(null, Matrix4x4.identity, material, 0, 0, mpb));
                Assert.Throws<ArgumentNullException>(() => cb.DrawMesh(mesh, Matrix4x4.identity, null, 0, 0, mpb));
                Assert.Equal(propDictUsedBeforeInvalid, cb.m_PropDictUsed);

                int countBefore = cb.CommandCount;
                int sizeBefore = cb.sizeInBytes;
                Assert.True(countBefore > 0);
                Assert.True(sizeBefore > 0);

                // Execute twice without Clear(): second execution must still see recorded state and 99f snapshot.
                Graphics.ExecuteCommandBuffer(cb);
                Assert.Equal(99f, (float)recordedSnapshot[mpbValId]);
                Assert.Equal(4.25f, Shader.GetGlobalFloat(floatId));
                Assert.Equal(7, Shader.GetGlobalInt(intId));
                Assert.Equal(19, Shader.GetGlobalInteger(integerId));
                Assert.Equal(new Vector4(1, 2, 3, 4), Shader.GetGlobalVector(vecId));
                Assert.Equal(new Vector4(0.25f, 0.5f, 0.75f, 1f), Shader.GetGlobalVector(colorId));
                Assert.Equal(view, Shader.GetGlobalMatrix(matId));
                Assert.True(Shader.IsKeywordEnabled(globalKw));
                Assert.True(material.IsKeywordEnabled(localKw));

                Shader.SetGlobalFloat(floatId, 0f);
                Shader.DisableKeyword(globalKw);
                Graphics.ExecuteCommandBuffer(cb);
                Assert.Equal(99f, (float)recordedSnapshot[mpbValId]);
                Assert.Equal(4.25f, Shader.GetGlobalFloat(floatId));
                Assert.True(Shader.IsKeywordEnabled(globalKw));
                Assert.Equal(countBefore, cb.CommandCount);
                Assert.Equal(sizeBefore, cb.sizeInBytes);

                void RecordOnly(float v)
                {
                    cb.Clear();
                    cb.SetGlobalFloat(floatId, v);
                    cb.SetGlobalInt(intId, 3);
                    cb.SetGlobalInteger(integerId, 11);
                    cb.SetGlobalVector(vecId, new Vector4(v, 2f, 3f, 4f));
                    cb.SetGlobalColor(colorId, Color.red);
                    cb.SetGlobalMatrix(matId, view);
                    cb.SetGlobalFloatArray(floatArrId, floats);
                    cb.SetGlobalVectorArray(vecArrId, vecs);
                    cb.SetGlobalMatrixArray(matArrId, mats);
                    cb.SetGlobalTexture(texId, rtId2);
                    cb.EnableShaderKeyword(globalKw);
                    cb.DisableShaderKeyword(globalKw);
                    cb.SetKeyword(gk, true);
                    cb.SetKeyword(gk, false);
                    cb.SetKeyword(material, lk, true);
                    cb.SetKeyword(material, lk, false);
                    cb.SetRenderTarget(rtId1);
                    cb.ClearRenderTarget(true, true, Color.black);
                    cb.SetViewport(new Rect(0, 0, 16, 16));
                    cb.EnableScissorRect(new Rect(0, 0, 8, 8));
                    cb.DisableScissorRect();
                    cb.SetViewProjectionMatrices(view, proj);
                    cb.SetViewMatrix(view);
                    cb.SetProjectionMatrix(proj);
                    cb.SetGlobalDepthBias(1f, 2f);
                    cb.SetInvertCulling(true);
                    cb.SetInvertCulling(false);
                    cb.SetWireframe(false);
                    cb.SetInstanceMultiplier(1u);
                    cb.DrawMesh(mesh, Matrix4x4.identity, material, 0, 0, mpb);
                    cb.Blit(rtId2, rtId1, material, 0);
                    cb.BeginRenderPass(16, 16, 1, 1, attachments, -1, subPasses);
                    cb.NextSubPass();
                    cb.EndRenderPass();
                }

                void RecordAndExecute(float v)
                {
                    RecordOnly(v);
                    Graphics.ExecuteCommandBuffer(cb);
                    GfxStream.Flush();
                }

                // Warm up backing buffers, material sync scratch, and global array pools.
                RecordAndExecute(1f);
                RecordAndExecute(2f);

                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 10; i++)
                    RecordAndExecute(3f + i);
                long allocAfter = GC.GetAllocatedBytesForCurrentThread();

                Assert.Equal(0L, allocAfter - allocBefore);
                Assert.Equal(12f, Shader.GetGlobalFloat(floatId));
            }
            finally
            {
                attachments.Dispose();
                subPasses.Dispose();
                Shader.DisableKeyword(globalKw);
                GfxStream.Flush();
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(shader);
                Object.DestroyImmediate(mesh);
                rt.Release();
                rt2.Release();
                Object.DestroyImmediate(rt);
                Object.DestroyImmediate(rt2);
            }
        }

        [Fact]
        public void Material_SyncAllocatesZeroBytesAndInvalidatesOnEveryMutation()
        {
            int floatId = Shader.PropertyToID("_PoolTest_MatFloat");
            int intId = Shader.PropertyToID("_PoolTest_MatInt");
            int vecId = Shader.PropertyToID("_PoolTest_MatVec");
            int colorId = Shader.PropertyToID("_PoolTest_MatColor");
            int matId = Shader.PropertyToID("_PoolTest_MatMatrix");
            int texId = Shader.PropertyToID("_MainTex");
            int texStId = Shader.PropertyToID("_MainTex_ST");
            int bufId = Shader.PropertyToID("_PoolTest_MatBuf");
            const string kw = "_PoolTest_MAT_KW";

            var shaderA = UnityEditor.ShaderUtil.CreateShaderAsset("Shader \"PoolTest/MatA\" { SubShader { Pass { } } }");
            var shaderB = UnityEditor.ShaderUtil.CreateShaderAsset("Shader \"PoolTest/MatB\" { SubShader { Pass { } } }");
            var material = new Material(shaderA);
            var copySrc = new Material(shaderA);
            var tex1 = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            var tex2 = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            var rt = new RenderTexture(8, 8, 16);
            rt.Create();
            var buffer = new ComputeBuffer(4, 4);

            try
            {
                // Initial population and warmup sync.
                material.SetFloat(floatId, 1f);
                material.SetInteger(intId, 2);
                material.SetVector(vecId, new Vector4(1, 2, 3, 4));
                material.SetColor(colorId, Color.green);
                material.SetMatrix(matId, Matrix4x4.identity);
                material.SetTexture(texId, tex1);
                material.SetTextureScale(texId, new Vector2(2f, 2f));
                material.SetTextureOffset(texId, new Vector2(0.5f, 0.25f));
                material.SetFloatArray("_PoolTest_ArrF", new[] { 1f, 2f });
                material.SetVectorArray("_PoolTest_ArrV", new[] { Vector4.one });
                material.SetMatrixArray("_PoolTest_ArrM", new[] { Matrix4x4.identity });
                material.EnableKeyword(kw);
                material.Sync();
                Assert.False(material.m_Dirty);

                // Bit-identical repeats keep m_Dirty == false.
                material.SetFloat(floatId, 1f);
                Assert.False(material.m_Dirty);
                material.SetInteger(intId, 2);
                Assert.False(material.m_Dirty);
                material.SetVector(vecId, new Vector4(1, 2, 3, 4));
                Assert.False(material.m_Dirty);
                material.SetColor(colorId, Color.green);
                Assert.False(material.m_Dirty);
                material.SetMatrix(matId, Matrix4x4.identity);
                Assert.False(material.m_Dirty);
                material.SetTexture(texId, tex1);
                Assert.False(material.m_Dirty);
                material.SetTextureScale(texId, new Vector2(2f, 2f));
                Assert.False(material.m_Dirty);
                material.SetTextureOffset(texId, new Vector2(0.5f, 0.25f));
                Assert.False(material.m_Dirty);
                material.SetVector(texStId, new Vector4(2f, 2f, 0.5f, 0.25f));
                Assert.False(material.m_Dirty);
                material.EnableKeyword(kw);
                Assert.False(material.m_Dirty);

                // Every real mutation invalidates m_Dirty.
                material.SetFloat(floatId, 0f);
                Assert.True(material.m_Dirty);
                material.Sync();
                // IEEE 754 negative zero differs bit-for-bit from +0f.
                material.SetFloat(floatId, -0f);
                Assert.True(material.m_Dirty);
                material.Sync();

                material.SetInteger(intId, 5);
                Assert.True(material.m_Dirty);
                material.Sync();

                material.SetColor(colorId, Color.blue);
                Assert.True(material.m_Dirty);
                material.Sync();

                material.SetVector(vecId, new Vector4(9, 8, 7, 6));
                Assert.True(material.m_Dirty);
                material.Sync();

                material.SetVector(texStId, new Vector4(3f, 3f, 0f, 0f));
                Assert.True(material.m_Dirty);
                material.Sync();

                material.SetTextureScale(texId, new Vector2(4f, 4f));
                Assert.True(material.m_Dirty);
                material.Sync();

                material.SetTextureOffset(texId, new Vector2(0.1f, 0.2f));
                Assert.True(material.m_Dirty);
                material.Sync();

                material.SetMatrix(matId, Matrix4x4.Translate(Vector3.one));
                Assert.True(material.m_Dirty);
                material.Sync();

                material.SetTexture(texId, tex2);
                Assert.True(material.m_Dirty);
                material.Sync();

                // Recreating a RenderTexture assigns a new native handle; re-setting must invalidate.
                material.SetTexture(texId, rt);
                Assert.True(material.m_Dirty);
                material.Sync();
                material.SetTexture(texId, rt);
                Assert.False(material.m_Dirty);
                rt.Release();
                rt.Create();
                material.SetTexture(texId, rt);
                Assert.True(material.m_Dirty);
                material.Sync();

                // Element change on the same RenderTexture must invalidate.
                material.SetTexture(texId, rt, RenderTextureSubElement.Depth);
                Assert.True(material.m_Dirty);
                material.Sync();

                // SetBuffer must invalidate.
                material.SetBuffer(bufId, buffer);
                Assert.True(material.m_Dirty);
                material.Sync();

                // DisableKeyword / EnableKeyword must invalidate.
                material.DisableKeyword(kw);
                Assert.True(material.m_Dirty);
                material.Sync();
                material.EnableKeyword(kw);
                Assert.True(material.m_Dirty);
                material.Sync();

                // CopyPropertiesFromMaterial must invalidate.
                copySrc.SetFloat(floatId, 42f);
                material.CopyPropertiesFromMaterial(copySrc);
                Assert.True(material.m_Dirty);
                Assert.Equal(42f, material.GetFloat(floatId));
                material.Sync();

                // renderQueue and shader changes must invalidate.
                material.renderQueue = 2501;
                Assert.True(material.m_Dirty);
                material.Sync();
                material.shader = shaderB;
                Assert.True(material.m_Dirty);
                material.Sync();

                // Zero steady-state allocations for both clean Sync() and dirty Sync().
                material.SetFloat(floatId, 100f);
                material.Sync();

                long cleanBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 20; i++) material.Sync();
                long cleanAfter = GC.GetAllocatedBytesForCurrentThread();
                Assert.Equal(0L, cleanAfter - cleanBefore);

                long dirtyBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 20; i++)
                {
                    material.SetFloat(floatId, 200f + i);
                    material.SetVector(vecId, new Vector4(i, 1f, 2f, 3f));
                    material.SetMatrix(matId, Matrix4x4.Translate(new Vector3(i, 0f, 0f)));
                    material.Sync();
                }
                long dirtyAfter = GC.GetAllocatedBytesForCurrentThread();
                Assert.Equal(0L, dirtyAfter - dirtyBefore);
            }
            finally
            {
                buffer.Release();
                rt.Release();
                Object.DestroyImmediate(rt);
                Object.DestroyImmediate(tex1);
                Object.DestroyImmediate(tex2);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(copySrc);
                Object.DestroyImmediate(shaderA);
                Object.DestroyImmediate(shaderB);
            }
        }

        [Fact]
        public void Shader_SetGlobalAllocatesZeroBytesInSteadyStateAndCopiesArrays()
        {
            int fId = Shader.PropertyToID("_PoolTest_GFloat");
            int iId = Shader.PropertyToID("_PoolTest_GInt");
            int vId = Shader.PropertyToID("_PoolTest_GVec");
            int mId = Shader.PropertyToID("_PoolTest_GMat");
            int faId = Shader.PropertyToID("_PoolTest_GFArr");
            int vaId = Shader.PropertyToID("_PoolTest_GVArr");
            int maId = Shader.PropertyToID("_PoolTest_GMArr");

            var fa = new[] { 1f, 2f, 3f, 4f };
            var va = new[] { new Vector4(10, 20, 30, 40), new Vector4(50, 60, 70, 80) };
            var ma = new[] { Matrix4x4.identity, Matrix4x4.Scale(new Vector3(2, 3, 4)) };

            void Push(float x)
            {
                Shader.SetGlobalFloat(fId, x);
                Shader.SetGlobalInteger(iId, (int)x);
                Shader.SetGlobalVector(vId, new Vector4(x, 1, 2, 3));
                Shader.SetGlobalMatrix(mId, Matrix4x4.Translate(new Vector3(x, 0, 0)));
                fa[0] = x;
                va[0] = new Vector4(x, 20, 30, 40);
                Shader.SetGlobalFloatArray(faId, fa);
                Shader.SetGlobalVectorArray(vaId, va);
                Shader.SetGlobalMatrixArray(maId, ma);
                GfxStream.Flush();
            }

            // Warm up boxes and array scratch buffers.
            Push(1f);
            Push(2f);

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 10; i++) Push(10f + i);
            long after = GC.GetAllocatedBytesForCurrentThread();

            Assert.Equal(0L, after - before);
            Assert.Equal(19f, Shader.GetGlobalFloat(fId));
            Assert.Equal(19, Shader.GetGlobalInteger(iId));
            Assert.Equal(new Vector4(19f, 20f, 30f, 40f), Shader.GetGlobalVector(vaId));

            // Mutating caller array after SetGlobalVectorArray must not change stored global.
            va[0] = new Vector4(-999f, 0f, 0f, 0f);
            Assert.Equal(new Vector4(19f, 20f, 30f, 40f), Shader.GetGlobalVector(vaId));
        }

        sealed class NestedDrawSource : FrameBuilder.IDrawSource
        {
            readonly CullingData m_InnerData;
            readonly List<ShaderTagId> m_InnerTags;
            internal bool RanInner;
            internal Vector3 OuterPositionBeforeInner;
            internal Vector3 OuterPositionAfterInner;

            internal NestedDrawSource(CullingData innerData, List<ShaderTagId> innerTags)
            {
                m_InnerData = innerData;
                m_InnerTags = innerTags;
            }

            public void CollectCameraDraws(FrameBuilder.CameraContext camera, List<FrameBuilder.DrawItem> into)
            {
                if (RanInner) return;
                RanInner = true;
                OuterPositionBeforeInner = camera.Position;
                var innerDrawing = new DrawingSettings(m_InnerTags[0], new SortingSettings(m_InnerData.Camera)
                {
                    cameraPosition = new Vector3(100f, 200f, 300f),
                });
                FrameBuilder.DrawRendererList(m_InnerData, innerDrawing, new FilteringSettings(RenderQueueRange.transparent), m_InnerTags);
                OuterPositionAfterInner = camera.Position;
            }

            public void CollectOverlayDraws(List<FrameBuilder.DrawItem> into) { }
        }

        [Fact]
        public void CameraContextAndRendererListPooling_NestedRendersDoNotAlias()
        {
            var camA = new GameObject("CamA").AddComponent<Camera>();
            var camB = new GameObject("CamB").AddComponent<Camera>();
            camA.transform.position = new Vector3(1f, 2f, 3f);
            camB.transform.position = new Vector3(10f, 20f, 30f);
            camA.cullingMask = 1 << 0;
            camB.cullingMask = 1 << 2;
            camA.layerCullDistances = new float[32];
            camA.layerCullDistances[0] = 25f;
            camB.layerCullDistances = new float[32];
            camB.layerCullDistances[2] = 75f;

            var savedSources = new List<FrameBuilder.IDrawSource>(FrameBuilder.Sources);
            var outerData = new CullingData { Camera = camA };
            var innerData = new CullingData { Camera = camB };
            try
            {
                // Nested RentContext must return distinct instances with no cross-camera aliasing.
                FrameBuilder.CameraContext firstRef;
                using (var outer = FrameBuilder.RentContext(camA))
                {
                    firstRef = outer.Context;
                    Assert.Same(camA, outer.Context.Camera);
                    Assert.Equal(new Vector3(1f, 2f, 3f), outer.Context.Position);
                    Assert.Equal(25f, outer.Context.LayerCullDistanceSpan[0]);
                    using (var inner = FrameBuilder.RentContext(camB))
                    {
                        Assert.NotSame(outer.Context, inner.Context);
                        Assert.Same(camB, inner.Context.Camera);
                        Assert.Equal(new Vector3(10f, 20f, 30f), inner.Context.Position);
                        Assert.Equal(75f, inner.Context.LayerCullDistanceSpan[2]);
                    }
                    // Outer context must remain untouched after inner scope disposes.
                    Assert.Same(camA, outer.Context.Camera);
                    Assert.Equal(new Vector3(1f, 2f, 3f), outer.Context.Position);
                    Assert.Equal(25f, outer.Context.LayerCullDistanceSpan[0]);
                }

                // Pool reuses instances and allocates 0 bytes on steady-state rent/return.
                AllocationMeasurement.EmptyAllocationContext();
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 10; i++)
                {
                    using var a = FrameBuilder.RentContext(camA);
                    using var b = FrameBuilder.RentContext(camB);
                    Assert.NotSame(a.Context, b.Context);
                }
                long allocAfter = GC.GetAllocatedBytesForCurrentThread();
                Assert.Equal(0L, allocAfter - allocBefore);

                // Nested DrawRendererList during collection must not corrupt outer context or scratch.
                var outerTags = new List<ShaderTagId> { new ShaderTagId("UniversalForward") };
                var innerTags = new List<ShaderTagId> { new ShaderTagId("ShadowCaster") };
                var nestedSource = new NestedDrawSource(innerData, innerTags);
                FrameBuilder.Sources.Clear();
                FrameBuilder.Sources.Add(nestedSource);

                var outerDrawing = new DrawingSettings(outerTags[0], new SortingSettings(camA)
                {
                    cameraPosition = new Vector3(5f, 6f, 7f),
                });
                FrameBuilder.DrawRendererList(outerData, outerDrawing, new FilteringSettings(RenderQueueRange.opaque), outerTags);

                Assert.True(nestedSource.RanInner);
                Assert.Equal(new Vector3(5f, 6f, 7f), nestedSource.OuterPositionBeforeInner);
                Assert.Equal(new Vector3(5f, 6f, 7f), nestedSource.OuterPositionAfterInner);

                // Domain reload cleanup empties pools safely.
                FrameBuilder.ClearDomainState();
                using (var fresh = FrameBuilder.RentContext(camA))
                {
                    Assert.NotSame(firstRef, fresh.Context);
                }
            }
            finally
            {
                outerData.Dispose();
                innerData.Dispose();
                FrameBuilder.Sources.Clear();
                FrameBuilder.Sources.AddRange(savedSources);
                Object.DestroyImmediate(camA.gameObject);
                Object.DestroyImmediate(camB.gameObject);
            }
        }

        [Fact]
        public void SplitCullContext_MatchesSeesSplitAndAllocatesZeroBytes()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var camera = new GameObject("ShadowCam").AddComponent<Camera>();
            var sun = new GameObject("Sun").AddComponent<Light>();
            CullingData data = null;
            try
            {
                sun.type = LightType.Directional;
                sun.shadows = LightShadows.Hard;
                sun.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
                Assert.True(camera.TryGetCullingParameters(out var parameters));
                parameters.shadowDistance = 50f;
                var ctx = new ScriptableRenderContext();
                var results = ctx.Cull(ref parameters);
                data = results.Data;

                var splits = new NativeArray<ShadowSplitData>(2, Allocator.Temp);
                var lights = new NativeArray<LightShadowCasterCullingInfo>(1, Allocator.Temp);
                try
                {
                    var s0 = new ShadowSplitData { cullingSphere = new Vector4(0f, 0f, 10f, 10f), shadowCascadeBlendCullingFactor = 1f, cullingPlaneCount = 1 };
                    s0.SetCullingPlane(0, new Plane(Vector3.right, 5f));
                    var s1 = new ShadowSplitData { cullingSphere = new Vector4(0f, 0f, 30f, 20f), shadowCascadeBlendCullingFactor = 1f, cullingPlaneCount = 1 };
                    s1.SetCullingPlane(0, new Plane(Vector3.right, 5f));
                    splits[0] = s0;
                    splits[1] = s1;
                    lights[0] = new LightShadowCasterCullingInfo { splitRange = new RangeInt(0, 2) };
                    ctx.CullShadowCasters(results, new ShadowCastersCullingInfos { splitBuffer = splits, perLightInfos = lights });
                }
                finally
                {
                    splits.Dispose();
                    lights.Dispose();
                }

                var testBounds = new[]
                {
                    new Bounds(new Vector3(0f, 0f, 10f), Vector3.one),
                    new Bounds(new Vector3(0f, 0f, 25f), Vector3.one),
                    new Bounds(new Vector3(-20f, 0f, 10f), Vector3.one),
                    new Bounds(new Vector3(50f, 0f, 50f), Vector3.one),
                };
                // Expected visibility per (split, bound):
                // [0] (0,0,10): held by cascade 0 -> split 0 true, split 1 false
                // [1] (0,0,25): outside cascade 0 sphere, inside cascade 1 -> split 0 false, split 1 true
                // [2] (-20,0,10): outside x >= -5 plane -> false in both splits
                // [3] (50,0,50): outside both cascade spheres -> false in both splits
                bool[,] expectedVisible =
                {
                    { true, false, false, false },
                    { false, true, false, false },
                };

                var camForward = ShadowCasterCulling.CameraForward(data);
                for (int split = 0; split < 2; split++)
                {
                    var hoisted = ShadowCasterCulling.SplitCullContext.Create(data, 0, split, default,
                        sun, data.LayerCullDistancesSnapshot, data.CameraLayerCullSpherical,
                        data.Parameters.origin, camForward);
                    for (int bi = 0; bi < testBounds.Length; bi++)
                    {
                        var b = testBounds[bi];
                        bool expected = expectedVisible[split, bi];
                        Assert.Equal(expected, hoisted.Sees(in b, 0, true));
                        Assert.Equal(expected, ShadowCasterCulling.SeesSplit(data, 0, split, b, default, 0, true));
                    }
                }

                // Warm up frustum storage once, then assert zero allocations on SplitCullContext + LightVisible + CasterBounds.
                var warm = ShadowCasterCulling.SplitCullContext.Create(data, 0, 0, default,
                    sun, data.LayerCullDistancesSnapshot, data.CameraLayerCullSpherical,
                    data.Parameters.origin, camForward);
                warm.Sees(in testBounds[0], 0, true);
                ShadowCasterCulling.LightVisible(sun, ref parameters);
                ShadowCasterCulling.CasterBounds(data, data.Lights[0], out _);

                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 10; i++)
                {
                    var sc = ShadowCasterCulling.SplitCullContext.Create(data, 0, i & 1, default,
                        sun, data.LayerCullDistancesSnapshot, data.CameraLayerCullSpherical,
                        data.Parameters.origin, camForward);
                    for (int j = 0; j < testBounds.Length; j++) sc.Sees(in testBounds[j], 0, true);
                    ShadowCasterCulling.LightVisible(sun, ref parameters);
                    ShadowCasterCulling.CasterBounds(data, data.Lights[0], out _);
                }
                long after = GC.GetAllocatedBytesForCurrentThread();
                Assert.Equal(0L, after - before);
            }
            finally
            {
                data?.Reset();
                Object.DestroyImmediate(sun.gameObject);
                Object.DestroyImmediate(camera.gameObject);
            }
        }

        [Fact]
        public void RendererLists_StructEntriesAndPassNamesAllocateZeroBytesInSteadyState()
        {
            var cam = new GameObject("RlCam").AddComponent<Camera>();
            var data = new CullingData { Camera = cam };
            var tag = new ShaderTagId("UniversalForward");
            var drawing = new DrawingSettings(tag, new SortingSettings(cam));
            var filtering = new FilteringSettings(RenderQueueRange.opaque);
            var passNames = new List<ShaderTagId>(4);
            var rlParams = new RendererListParams(default, drawing, filtering);
            var tagValues = new NativeArray<ShaderTagId>(1, Allocator.Temp);
            var stateBlocks = new NativeArray<RenderStateBlock>(1, Allocator.Temp);
            tagValues[0] = new ShaderTagId("Opaque");
            stateBlocks[0] = new RenderStateBlock(RenderStateMask.Depth) { depthState = new DepthState(true, CompareFunction.Less) };
            rlParams.tagName = new ShaderTagId("RenderType");
            rlParams.tagValues = tagValues;
            rlParams.stateBlocks = stateBlocks;

            try
            {
                // Warm up s_Lists and s_TaggedPool capacities.
                for (int i = 0; i < 4; i++)
                {
                    RendererLists.Create(rlParams);
                    RendererLists.Empty();
                    RendererLists.Skybox(cam);
                    drawing.FillPassNames(passNames);
                }
                RendererLists.EndFrame();

                bool allValid = true;
                bool allSingle = true;
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int frame = 0; frame < 10; frame++)
                {
                    for (int i = 0; i < 4; i++)
                    {
                        var rl = RendererLists.Create(rlParams);
                        allValid &= RendererLists.IsValid(rl);
                        RendererLists.Empty();
                        RendererLists.Skybox(cam);
                        drawing.FillPassNames(passNames);
                        allSingle &= passNames.Count == 1;
                    }
                    RendererLists.EndFrame();
                }
                long after = GC.GetAllocatedBytesForCurrentThread();
                Assert.True(allValid);
                Assert.True(allSingle);
                Assert.Equal(0L, after - before);
            }
            finally
            {
                tagValues.Dispose();
                stateBlocks.Dispose();
                RendererLists.EndFrame();
                data.Dispose();
                Object.DestroyImmediate(cam.gameObject);
            }
        }

        [Fact]
        public void AddMeshDraws_PreparesSimpleWindBeforeDrawnMaterialOnSubmeshZero()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var camGo = new GameObject("WindCam");
            var cam = camGo.AddComponent<Camera>();
            camGo.transform.position = new Vector3(0f, 0f, -10f);
            var windGo = new GameObject("DirWind");
            var zone = windGo.AddComponent<WindZone>();
            zone.mode = WindZoneMode.Directional;
            zone.windMain = 2f;
            var treeGo = new GameObject("StandaloneWindTree");
            var mesh = new Mesh
            {
                vertices = new[] { Vector3.zero, Vector3.up, Vector3.right },
                triangles = new[] { 0, 1, 2 },
            };
            mesh.RecalculateBounds();
            var shader = UnityEditor.ShaderUtil.CreateShaderAsset("Shader \"PoolTest/TreeWind\" { Properties { _Wind (\"Wind\", Vector) = (0,0,0,0) } SubShader { Pass { } } }");
            var material = new Material(shader);
            var mf = treeGo.AddComponent<MeshFilter>();
            mf.sharedMesh = mesh;
            var mr = treeGo.AddComponent<MeshRenderer>();
            mr.sharedMaterial = material;
            treeGo.AddComponent<Tree>();

            try
            {
                using var ctxScope = FrameBuilder.RentContext(cam);
                using var itemsScope = FrameBuilder.RentDrawItems(out var items);

                // Frame 1: PrepareSimpleWind must run before DrawnMaterial so submesh 0 gets _Wind immediately.
                FrameBuilder.AddMeshDraws(mr, mesh, treeGo.transform.localToWorldMatrix, Color.white, ctxScope.Context, items);
                Assert.Single(items);
                var wind1 = items[0].Material.GetVector("_Wind");
                Assert.NotEqual(Vector4.zero, wind1);

                // Frame 2: when WindZone changes, submesh 0 must reflect the new _Wind (not lag by a frame).
                zone.windMain = 5f;
                items.Clear();
                FrameBuilder.AddMeshDraws(mr, mesh, treeGo.transform.localToWorldMatrix, Color.white, ctxScope.Context, items);
                Assert.Single(items);
                var wind2 = items[0].Material.GetVector("_Wind");
                Assert.True(wind2.magnitude > wind1.magnitude * 1.5f, $"Expected updated _Wind on submesh 0: wind1={wind1}, wind2={wind2}");
            }
            finally
            {
                Object.DestroyImmediate(treeGo);
                Object.DestroyImmediate(windGo);
                Object.DestroyImmediate(camGo);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(shader);
                Object.DestroyImmediate(mesh);
            }
        }

        sealed class NestedCollectOnVisible : MonoBehaviour
        {
            internal Camera NestedCamera;
            internal int CollectedCount = -1;

            void OnBecameVisible()
            {
                if (NestedCamera == null || CollectedCount >= 0) return;
                using var nestedCtx = FrameBuilder.RentContext(NestedCamera);
                FrameBuilder.CollectCameraItems(nestedCtx.Context);
                CollectedCount = FrameBuilder.CollectedItemsForTests.Count;
            }
        }

        [Fact]
        public void DrawRendererList_SuspendsFilterAcrossMarkRenderedForNestedBuiltInCollect()
        {
            var outerCamGo = new GameObject("OuterShadowCam");
            var outerCam = outerCamGo.AddComponent<Camera>();
            outerCamGo.transform.position = new Vector3(0f, 0f, -10f);

            var nestedCamGo = new GameObject("NestedBuiltInCam");
            var nestedCam = nestedCamGo.AddComponent<Camera>();
            nestedCamGo.transform.position = new Vector3(0f, 0f, -10f);
            nestedCam.cullingMask = 1 << 9;

            var mesh = new Mesh
            {
                vertices = new[] { new Vector3(-0.5f, -0.5f, 0f), new Vector3(0f, 0.5f, 0f), new Vector3(0.5f, -0.5f, 0f) },
                triangles = new[] { 0, 1, 2 },
            };
            mesh.RecalculateBounds();
            var opaqueShader = UnityEditor.ShaderUtil.CreateShaderAsset("Shader \"PoolTest/OpaqueCaster\" { SubShader { Pass { Tags { \"LightMode\"=\"ShadowCaster\" } } } }");
            var transparentShader = UnityEditor.ShaderUtil.CreateShaderAsset("Shader \"PoolTest/TransparentOnly\" { SubShader { Tags { \"Queue\"=\"Transparent\" } Pass { Tags { \"LightMode\"=\"UniversalForward\" } } } }");
            var opaqueMat = new Material(opaqueShader) { renderQueue = 2000 };
            var transparentMat = new Material(transparentShader) { renderQueue = 3000 };

            var casterGo = new GameObject("ShadowCasterTrigger");
            casterGo.layer = 8;
            casterGo.AddComponent<MeshFilter>().sharedMesh = mesh;
            var casterMr = casterGo.AddComponent<MeshRenderer>();
            casterMr.sharedMaterial = opaqueMat;
            var trigger = casterGo.AddComponent<NestedCollectOnVisible>();
            trigger.NestedCamera = nestedCam;

            var nestedGo = new GameObject("NestedTransparentObj");
            nestedGo.layer = 9;
            nestedGo.AddComponent<MeshFilter>().sharedMesh = mesh;
            var nestedMr = nestedGo.AddComponent<MeshRenderer>();
            nestedMr.sharedMaterial = transparentMat;

            var data = new CullingData { Camera = outerCam };
            try
            {
                data.Renderers.Add(casterMr);
                data.Visible.Add(casterMr);
                data.Parameters.cullingMask = 1u << 8;
                data.Parameters.origin = outerCamGo.transform.position;
                data.Parameters.cullingMatrix = outerCam.projectionMatrix * outerCam.worldToCameraMatrix;

                var passNames = new List<ShaderTagId> { new ShaderTagId("ShadowCaster") };
                var drawing = new DrawingSettings(passNames[0], new SortingSettings(outerCam));
                // Restrict the outer shadow list to opaque queues only (0..2500).
                var filtering = new FilteringSettings(RenderQueueRange.opaque) { layerMask = 1 << 8 };

                FrameBuilder.DrawRendererList(data, drawing, filtering, passNames, shadows: ShadowObjectsFilter.AllObjects);
                GfxStream.Flush();

                // The nested built-in CollectCameraItems invoked from OnBecameVisible must NOT inherit
                // the outer shadow list's opaque queue range or ShadowCaster pass filter.
                Assert.Equal(1, trigger.CollectedCount);
            }
            finally
            {
                GfxStream.Flush();
                data.Dispose();
                Object.DestroyImmediate(casterGo);
                Object.DestroyImmediate(nestedGo);
                Object.DestroyImmediate(outerCamGo);
                Object.DestroyImmediate(nestedCamGo);
                Object.DestroyImmediate(opaqueMat);
                Object.DestroyImmediate(transparentMat);
                Object.DestroyImmediate(opaqueShader);
                Object.DestroyImmediate(transparentShader);
                Object.DestroyImmediate(mesh);
            }
        }

        [Fact]
        public void Material_ScaleOffsetCache_DoesNotPoisonUnregisteredPropertyId()
        {
            var shader = UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"PoolTest/ScaleOffsetCache\" { Properties { _FreshCacheTex (\"Tex\", 2D) = \"white\" {} } SubShader { Pass { } } }");
            var material = new Material(shader);
            var probeMaterial = new Material(shader);
            try
            {
                // Pick the next sequential ID that Shader.PropertyToID will assign to a brand-new _ST name.
                int probeBefore = Shader.PropertyToID("_FreshCacheProbe_" + Guid.NewGuid().ToString("N"));
                int nextId = probeBefore + 1;
                Assert.Null(Shader.IdToName(nextId));

                // Querying SetVector/HasVector on the unregistered ID must not cache a negative entry for it.
                Assert.False(material.HasVector(nextId));
                probeMaterial.SetVector(nextId, new Vector4(1f, 1f, 0f, 0f));

                string baseName = "_FreshCacheTex_" + Guid.NewGuid().ToString("N");
                string stName = baseName + "_ST";
                int stId = Shader.PropertyToID(stName);
                Assert.Equal(nextId, stId);

                int baseId = Shader.PropertyToID(baseName);
                material.SetTexture(baseId, Texture2D.whiteTexture);
                var expectedSt = new Vector4(3f, 4f, 0.25f, 0.75f);
                material.SetVector(stId, expectedSt);
                Assert.Equal(new Vector2(3f, 4f), material.GetTextureScale(baseId));
                Assert.Equal(new Vector2(0.25f, 0.75f), material.GetTextureOffset(baseId));
                Assert.Equal(expectedSt, material.GetVector(stId));
            }
            finally
            {
                Object.DestroyImmediate(probeMaterial);
                Object.DestroyImmediate(material);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void Shader_DrawnName_CachesAndInvalidatesOnLodOrSourceNameChange()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            int previousGlobal = Shader.globalMaximumLOD;
            var shader = UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"PoolTest/DrawnNameCache\" { SubShader { LOD 300 Pass { } } }");
            try
            {
                Shader.globalMaximumLOD = int.MaxValue;
                shader.maximumLOD = -1;
                Assert.Same(shader.SourceName, shader.DrawnName);

                // Setting maximumLOD caches the concatenated DrawnName without reallocating on repeat reads.
                shader.maximumLOD = 200;
                string lod200First = shader.DrawnName;
                Assert.Equal(shader.SourceName + "|lod=200", lod200First);
                long before = GC.GetAllocatedBytesForCurrentThread();
                string lod200Second = shader.DrawnName;
                Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
                Assert.Same(lod200First, lod200Second);

                // Changing maximumLOD invalidates the cached DrawnName.
                shader.maximumLOD = 100;
                string lod100 = shader.DrawnName;
                Assert.Equal(shader.SourceName + "|lod=100", lod100);
                Assert.NotSame(lod200First, lod100);

                // Edge case: int.MinValue LOD still caches and invalidates properly.
                shader.maximumLOD = int.MinValue;
                string lodMinFirst = shader.DrawnName;
                Assert.Equal(shader.SourceName + "|lod=" + int.MinValue.ToString(System.Globalization.CultureInfo.InvariantCulture), lodMinFirst);
                Assert.Same(lodMinFirst, shader.DrawnName);

                // Reverting maximumLOD to -1 follows globalMaximumLOD.
                shader.maximumLOD = -1;
                Shader.globalMaximumLOD = 250;
                string global250 = shader.DrawnName;
                Assert.Equal(shader.SourceName + "|lod=250", global250);
                Assert.Same(global250, shader.DrawnName);

                // Changing SourceName (via m_SourceKey) invalidates the cache.
                shader.m_SourceKey = "PoolTest/DrawnNameCache#0123456789abcdef";
                string withKey = shader.DrawnName;
                Assert.Equal("PoolTest/DrawnNameCache#0123456789abcdef|lod=250", withKey);
                Assert.Same(withKey, shader.DrawnName);
            }
            finally
            {
                Shader.globalMaximumLOD = previousGlobal;
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void DrawPropertyBuffer_TypedStorage_ReusesAndPreservesOverrideSemantics()
        {
            int vecId = Shader.PropertyToID("_PoolTestTypedVec");
            int matId = Shader.PropertyToID("_PoolTestTypedMat");
            int arrId = Shader.PropertyToID("_PoolTestTypedArr");
            var buf = new DrawPropertyBuffer(4);
            var mat = Matrix4x4.Translate(new Vector3(1f, 2f, 3f));
            var arr = new[] { new Vector4(1f, 2f, 3f, 4f) };

            buf.SetVector(vecId, new Vector4(2f, 4f, 6f, 8f));
            buf.SetMatrix(matId, in mat);
            buf.SetVectorArray(arrId, arr);

            // Upsert and scale must not allocate after initial capacity is reserved.
            long before = GC.GetAllocatedBytesForCurrentThread();
            buf.SetVector(vecId, new Vector4(4f, 8f, 12f, 16f));
            buf.ScaleVector(vecId, 0.5f);
            Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
            Assert.Equal(3, buf.Count);
            Assert.Equal(new Vector4(2f, 4f, 6f, 8f), buf[vecId]);

            var dict = new Dictionary<int, object>();
            buf.CopyTo(dict);
            Assert.Equal(new Vector4(2f, 4f, 6f, 8f), (Vector4)dict[vecId]);
            Assert.Equal(mat, (Matrix4x4)dict[matId]);
            Assert.Same(arr, dict[arrId]);
        }

        [Fact]
        public void SpeedTreeWind_ApplyToBuffer_MatchesDictionaryAndAllocatesNothing()
        {
            var go = new GameObject("SpeedTreeZeroAlloc");
            var mesh = new Mesh { vertices = new[] { Vector3.zero, Vector3.up, Vector3.right }, triangles = new[] { 0, 1, 2 } };
            var shader = UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"PoolTest/SpeedTreeZeroAlloc\" { SubShader { Pass { } } }");
            var mat = new Material(shader);
            var windZoneGo = new GameObject("DirWind");
            var zone = windZoneGo.AddComponent<WindZone>();
            zone.mode = WindZoneMode.Directional;
            zone.windMain = 1.5f;
            var cfg = new SpeedTreeWindConfig9 { doShared = 1 };
            var asset = new SpeedTreeWindAsset(1, cfg);
            double prevTime = Time.s_Time;
            try
            {
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                var mr = go.AddComponent<MeshRenderer>();
                mr.sharedMaterial = mat;
                var tree = go.AddComponent<Tree>();
                tree.windAsset = asset;

                Time.s_Time = 1f;
                SpeedTreeWindSystem.Update();
                var scratch = new DrawPropertyBuffer(32);

                // Warm up shared buffer and verify values match Dictionary path.
                var firstBuf = SpeedTreeWindSystem.ApplyToBuffer(mr, mat, null, scratch);
                Assert.NotNull(firstBuf);
                bool owned = false;
                var dictProps = SpeedTreeWindSystem.Apply(mr, mat, null, ref owned);
                int windVecId = Shader.PropertyToID("_ST_WindVector");
                Assert.Equal((Vector4)dictProps[windVecId], firstBuf[windVecId]);

                // Subsequent calls within the same wind epoch reuse the cached typed buffer with 0 allocations.
                long before = GC.GetAllocatedBytesForCurrentThread();
                var secondBuf = SpeedTreeWindSystem.ApplyToBuffer(mr, mat, null, scratch);
                Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
                Assert.Same(firstBuf, secondBuf);
            }
            finally
            {
                Time.s_Time = prevTime;
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(windZoneGo);
                Object.DestroyImmediate(asset);
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
                Object.DestroyImmediate(mesh);
                SpeedTreeWindSystem.Update();
            }
        }
    }
}
