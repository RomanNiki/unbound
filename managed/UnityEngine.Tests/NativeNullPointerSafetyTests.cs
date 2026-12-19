using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>
    /// Verifies that invoking native bridge wrappers and callers when <see cref="Native.IsReady"/>
    /// is true with a partial <see cref="NativeApi"/> struct (null unmanaged function pointers)
    /// returns the safe not-ready fallback instead of jumping to address 0.
    /// </summary>
    [Collection("Frames")]
    public unsafe class NativeNullPointerSafetyTests : IDisposable
    {
        const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        static readonly FieldInfo ApiField = typeof(Native).GetField("s_Api", PrivateStatic);
        static readonly FieldInfo ReadyField = typeof(Native).GetField("s_Ready", PrivateStatic);
        static readonly FieldInfo AudioCurrentField = typeof(AudioBackend).GetField("s_Current", PrivateStatic);

        readonly object m_PreviousApi;
        readonly object m_PreviousReady;
        readonly AudioBackend m_PreviousAudio;

        public NativeNullPointerSafetyTests()
        {
            m_PreviousApi = ApiField.GetValue(null);
            m_PreviousReady = ReadyField.GetValue(null);
            m_PreviousAudio = (AudioBackend)AudioCurrentField.GetValue(null);
            var partial = new NativeApi { Version = NativeApi.CurrentVersion };
            Native.Initialize(&partial);
        }

        public void Dispose()
        {
            GfxStream.Flush();
            ReadyField.SetValue(null, m_PreviousReady);
            ApiField.SetValue(null, m_PreviousApi);
            AudioBackend.Use(m_PreviousAudio);
            MainThreadContext.Instance.RunPending();
        }

        [Fact]
        public void NativeMethodsWithNullFunctionPointersReturnNotReadyFallbacks()
        {
            Assert.True(Native.IsReady);

            byte dummyByte = 0;
            Color pixel = default;
            Native.WriteDocumentSource(null, &dummyByte, 1);
            Assert.False(Native.DecodeBlockTexel(0, &dummyByte, 0, &pixel));
            Native.Free(new NativeBuffer { Data = &dummyByte, Length = 1 });

            var callEx = Assert.Throws<InvalidOperationException>(() => Native.Call("ping", "{}"));
            Assert.Equal("the native side is not connected", callEx.Message);
            var docsEx = Assert.Throws<InvalidOperationException>(() => Native.LoadDocuments("Assets/Missing.asset"));
            Assert.Equal("the native side is not connected", docsEx.Message);
            var videoEx = Assert.Throws<InvalidOperationException>(() => Native.VideoFrame(1, 0, 1, 2, 3));
            Assert.Equal("the native side is not connected", videoEx.Message);
            var genTexEx = Assert.Throws<InvalidOperationException>(() => Native.GenerateTexture(1, "{}", new byte[4]));
            Assert.Equal("the native side is not connected", genTexEx.Message);
            Assert.False(Native.HasCallBinary);
            var callBinEx = Assert.Throws<InvalidOperationException>(() => Native.CallBinary("ping", "{}", ReadOnlySpan<byte>.Empty, out _));
            Assert.Equal("the native side does not support binary calls", callBinEx.Message);
            var decBlocksEx = Assert.Throws<InvalidOperationException>(() => Native.DecodeBlockTexture(10, 4, 4, new byte[8]));
            Assert.Equal("the native side is not connected", decBlocksEx.Message);
            var compBlocksEx = Assert.Throws<InvalidOperationException>(() => Native.CompressBlockTexture(10, 4, 4, new byte[64]));
            Assert.Equal("the native side is not connected", compBlocksEx.Message);
            var ltIntEx = Assert.Throws<InvalidOperationException>(() => Native.LightTransportIntegrate(1, 0, new byte[12], ReadOnlySpan<byte>.Empty, false, 1, 1, 0.0001f, false, 0));
            Assert.Equal("the native side is not connected", ltIntEx.Message);
            var ltDerEx = Assert.Throws<InvalidOperationException>(() => Native.LightTransportDering(new byte[108]));
            Assert.Equal("the native side is not connected", ltDerEx.Message);

            Native.SubmitCommands(&dummyByte, 1);
            Native.Log(2, "partial-api-null-log-check");
            Assert.Null(Native.ReadPixels(1, 0, 0, 1, 1, false));
            Assert.Null(Native.ReadTexture(1, 0, 0, 0, 0, 1, 1, false));
            Assert.Null(Native.ReadBuffer(1, 0, 4));
            Span<byte> scratch = stackalloc byte[4];
            Assert.False(Native.ReadBuffer(1, 0, scratch));
            Assert.False(Native.HasAsyncReadback);
            Assert.Equal(0ul, Native.ReadBufferAsync(1, 0, 4));
            Assert.Equal(0ul, Native.ReadTextureAsync(1, 0, 0, 0, 0, 1, 1, false));
            Native.PollAsyncReadbacks();
            Assert.Equal(-1, Native.TryTakeAsyncReadback(1, out _));
            Assert.Null(Native.WaitAsyncReadback(1));
            Assert.False(Native.WaitAsyncReadback(1, scratch));
            Native.CancelAsyncReadback(1);

            Span<byte> family = stackalloc byte[6];
            Assert.Equal(0, Native.GamepadsState(family, scratch));
            Assert.False(Native.SetPresentationPacing(1, 60));
            Assert.False(Native.GamepadsRumble(family, 1, 0.5f, 0.5f));

            Span<float> audioOut = stackalloc float[4];
            Assert.Equal(0, Native.VideoAudioPull(1, audioOut));

            MeshPacket meshPacket = default;
            TexturePacket texPacket = default;
            MaterialPacket matPacket = default;
            Native.UploadMesh(1, &meshPacket);
            Native.UploadMeshDeformedNative(1, 1);
            Native.UploadParticleMeshNative(1, 1);
            Assert.False(Native.UploadModelMesh(1, "00000000000000000000000000000000", 0));
            Native.ReleaseMesh(1);
            Native.UploadTexture(1, &texPacket);
            Assert.False(Native.ImportTexture(1, "00000000000000000000000000000000", out _));
            Assert.Equal(1, Native.ImportTextureStatus(1, "00000000000000000000000000000000", out _));
            Native.ReleaseTexture(1);
            Native.UpdateMaterial(1, &matPacket);
            Native.ReleaseMaterial(1);

            Assert.False(Native.FontGlyph(1, 'A', 16f, 0, out _, out _));
            Assert.Equal(0u, Native.FontGlyphIndex(1, 'A'));
            Assert.False(Native.FontRenderGlyph(1, 1, 16, 0, 0, 0, out _, out _));

            Assert.False(Native.DecodeImage(new byte[] { 1, 2, 3, 4 }, out _, out _, out _, out _));
            Assert.Null(Native.EncodeImage(0, 75, new Color32[] { new Color32(255, 0, 0, 255) }, 1, 1));
        }

        [Fact]
        public void PartialRenderWorldApiWithNullFunctionPointersReturnsSafeFallbacks()
        {
            var apiField = typeof(RenderWorldNative).GetField("s_Api", PrivateStatic);
            var epochField = typeof(RenderWorldNative).GetField("s_TransformEpochPtr", PrivateStatic);
            var prevApi = apiField.GetValue(null);
            var prevEpoch = epochField.GetValue(null);
            try
            {
                var partial = new RenderWorldApi { Version = RenderWorldApi.CurrentVersion };
                RenderWorldNative.Install(&partial);
                RenderWorldNative.BumpTransformEpoch();
                Assert.False(RenderWorldNative.TryTransformBoundsToWorld(default, Matrix4x4.identity, true, out _));
                Assert.False(RenderWorldNative.ComputeShadowCasterBounds(default, out _));
                Assert.Equal(-1, RenderWorldNative.CollectInvisible(0, out _));
                Assert.Equal(-1, RenderWorldNative.EvaluateCullingGroup(
                    Array.Empty<BoundingSphere>(), 0, Array.Empty<byte>(), Array.Empty<byte>(),
                    new Plane[6], Array.Empty<float>(), Vector3.zero, true, out _));
                Assert.False(RenderWorldNative.GatherTransformDispatch(
                    new System.Collections.Generic.List<Component>(), RenderWorldNative.DispatchGlobalTrs,
                    null, null, null, null, null));
                Assert.False(RenderWorldNative.HasTerrainTrees);
                Assert.Equal(0u, RenderWorldNative.UpsertTerrainTrees(0, Vector3.zero, Vector3.one, ReadOnlySpan<NativeTerrainTreePartDesc>.Empty, ReadOnlySpan<NativeTerrainTreeInstance>.Empty));
                RenderWorldNative.DestroyTerrainTrees(1);
                Assert.False(RenderWorldNative.TryCullTerrainTrees(1, default, out _, out _));
                Assert.False(RenderWorldNative.HasLightIndexing);
                Assert.False(RenderWorldNative.TryAssignObjectLights(
                    ReadOnlySpan<NativePreparedLight>.Empty,
                    new NativeLightObject[1],
                    0u,
                    false,
                    out _,
                    out _,
                    out _));
                Assert.False(RenderWorldNative.TryAssignObjectProbes(
                    new NativePreparedProbe[1],
                    new NativeProbeObject[1],
                    0u,
                    out _));
                Assert.False(RenderWorldNative.HasDirectSink);
                Assert.False(RenderWorldNative.DrawTableSubmitSegment(0, 0));
                NativeDrawStringIds strIds = default;
                RenderWorldNative.DrawTableSetStringIds(in strIds);
                RenderWorldNative.DrawTableSetPerObjectLights(
                    false, false, false, 0, false,
                    ReadOnlySpan<NativePreparedLight>.Empty,
                    ReadOnlySpan<int>.Empty,
                    ReadOnlySpan<byte>.Empty,
                    ReadOnlySpan<NativeObjectIndexRange>.Empty);
                RenderWorldNative.DrawTableSetBuiltinLights(
                    4, false, new Vector4[7], ReadOnlySpan<NativeBuiltinLight>.Empty);
                var sortKeys = new NativeSortKey[2];
                RenderWorldNative.DrawTableSortKeys(sortKeys, ReadOnlySpan<NativeSortLevel>.Empty, 0u);
                RenderWorldNative.SyncSortingGroups(
                    ReadOnlySpan<NativeSortingGroupDesc>.Empty,
                    ReadOnlySpan<int>.Empty);
                RenderWorldNative.RendererSetSorting(0, 0, 0, -1);
            }
            finally
            {
                apiField.SetValue(null, prevApi);
                epochField.SetValue(null, prevEpoch);
            }
        }

        [Fact]
        public void PartialSkinningApiWithNullFunctionPointersReturnsSafeFallbacks()
        {
            var apiField = typeof(SkinningNative).GetField("s_Api", PrivateStatic);
            var prevApi = apiField.GetValue(null);
            try
            {
                var partial = new SkinningApi
                {
                    Version = SkinningApi.CurrentVersion,
                    BoneWeightSize = (uint)Unsafe.SizeOf<BoneWeight>(),
                    BoneWeight1Size = (uint)Unsafe.SizeOf<BoneWeight1>(),
                    BoneTransformSize = (uint)Unsafe.SizeOf<NativeBoneTransform>(),
                    BlendTermSize = (uint)Unsafe.SizeOf<NativeBlendShapeTerm>(),
                    SkinJobSize = (uint)Unsafe.SizeOf<NativeSkinJob>(),
                    BoundsSize = (uint)Unsafe.SizeOf<NativeSkinBounds>(),
                    RetainedJobSize = (uint)Unsafe.SizeOf<NativeRetainedSkinJob>(),
                    SourceDescSize = (uint)Unsafe.SizeOf<NativeSkinSourceDesc>(),
                    SourceBlendFrameSize = (uint)Unsafe.SizeOf<NativeSkinSourceBlendFrame>(),
                    OutputInfoSize = (uint)Unsafe.SizeOf<NativeSkinOutputInfo>(),
                };
                SkinningNative.Install(&partial);
                var identity = Matrix4x4.identity;
                var mats = new[] { identity };
                var binds = new[] { identity };
                var pos = new[] { Vector3.one };
                Assert.False(SkinningNative.TryAssembleBoneMatricesFromTransforms(
                    new NativeBoneTransform[1], binds, 1, identity, false, identity, identity, true, mats, null, true, out _));
                Assert.False(SkinningNative.TryAssembleBoneMatricesFromSkeleton(
                    mats, new[] { 0 }, binds, 1, identity, identity, false, identity, identity, mats, null, true, out _));
                Assert.False(SkinningNative.HasBatch);
                Assert.False(SkinningNative.HasRetained);
                Assert.Equal(0UL, SkinningNative.CreateOutput());
                SkinningNative.DestroyOutput(1);
                SkinningNative.DestroySource(1);
                Assert.False(SkinningNative.TrySkinMeshRetained(default));
                Assert.False(SkinningNative.TrySkinBatchRetained(new NativeRetainedSkinJob[1], 1));
                Assert.False(SkinningNative.TryReadbackOutput(1, 1, false, false, pos, null, null, out _));
                Assert.False(SkinningNative.TrySkinMesh(
                    1, true, true, pos, pos, null, null, null, null, new BoneWeight[1], null, mats, mats, 1, identity, identity, 4, null, 0, out _));
                Assert.False(SkinningNative.TrySkinBatch(new NativeSkinJob[1], 1));
                Assert.False(SkinningNative.TryApplyBlendShapes(1, pos, null, null, new ManagedBlendShapeTerm[1], 1));
                Assert.False(SkinningNative.TryTransformVertices(1, identity, pos, pos, null, null, null, null, out _));
            }
            finally
            {
                apiField.SetValue(null, prevApi);
            }
        }

        [Fact]
        public void PartialParticleMeshApiWithNullFunctionPointersReturnsSafeFallbacks()
        {
            var apiField = typeof(ParticleMeshNative).GetField("s_Api", PrivateStatic);
            var prevApi = apiField.GetValue(null);
            try
            {
                var partial = new ParticleMeshApi
                {
                    Version = ParticleMeshApi.CurrentVersion,
                    BuildConfigSize = (uint)Unsafe.SizeOf<NativeParticleBuildConfig>(),
                    OutputsSize = (uint)Unsafe.SizeOf<NativeParticleMeshOutputs>(),
                    ResultSize = (uint)Unsafe.SizeOf<NativeParticleMeshResult>(),
                    GradientSize = (uint)Unsafe.SizeOf<NativeParticleGradient>(),
                    SourceMeshSize = (uint)Unsafe.SizeOf<NativeSourceMesh>(),
                    TrailConfigSize = (uint)Unsafe.SizeOf<NativeTrailBuildConfig>(),
                    TrailInputSize = (uint)Unsafe.SizeOf<NativeTrailInput>(),
                };
                ParticleMeshNative.Install(&partial);
                Assert.False(ParticleMeshNative.HasNativeBuffers);
                Assert.Equal(0UL, ParticleMeshNative.CreateBuffer());
                ParticleMeshNative.DestroyBuffer(1);
                ParticleMeshNative.ResetBuffers();
                var particles = new ParticleSystem.Particle[2];
                var order = new int[2];
                var view = default(ParticleSystemRenderer.View);
                Assert.False(ParticleMeshNative.TrySortParticles(particles, 2, ParticleSystemSortMode.Distance, Matrix4x4.identity, in view, order, out _));
                Assert.False(ParticleMeshNative.TryBuildQuads(
                    particles, 2, default,
                    new NativeParticleCurve[ParticleMeshNative.MeshCurveSlots], null, 0,
                    new NativeParticleGradient[ParticleMeshNative.MeshGradientSlots], null, 0, null, 0,
                    null, 0, null, null, null,
                    new Vector3[8], null, null, null,
                    null, null, null, null, null, null, null, null,
                    new int[12], null, null, null, out _));
                Assert.False(ParticleMeshNative.TryBuildQuadsNative(
                    1, 8, 12, 1, particles, 2, default,
                    new NativeParticleCurve[ParticleMeshNative.MeshCurveSlots], null, 0,
                    new NativeParticleGradient[ParticleMeshNative.MeshGradientSlots], null, 0, null, 0,
                    null, 0, null, null, null, out _));
                var mesh = new Mesh();
                try
                {
                    mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
                    mesh.triangles = new[] { 0, 1, 2 };
                    Assert.False(ParticleMeshNative.TryBuildMeshes(
                        particles, 2, default,
                        new NativeParticleCurve[ParticleMeshNative.MeshCurveSlots], null, 0,
                        new NativeParticleGradient[ParticleMeshNative.MeshGradientSlots], null, 0, null, 0,
                        null, 0, null, null, null,
                        new System.Collections.Generic.List<Mesh> { mesh },
                        new Vector3[6], null, null, null,
                        null, null, null, null, null, null, null, null,
                        new int[6], null, null, null, null, out _));
                    Assert.False(ParticleMeshNative.TryBuildMeshesNative(
                        1, 6, 6, 1, particles, 2, default,
                        new NativeParticleCurve[ParticleMeshNative.MeshCurveSlots], null, 0,
                        new NativeParticleGradient[ParticleMeshNative.MeshGradientSlots], null, 0, null, 0,
                        null, 0, null, null, null,
                        new System.Collections.Generic.List<Mesh> { mesh }, out _));
                }
                finally { UnityEngine.Object.DestroyImmediate(mesh); }
                var trails = new System.Collections.Generic.List<ParticleSystem.Trail> { new ParticleSystem.Trail() };
                Assert.False(ParticleMeshNative.TryBuildTrails(
                    trails, default, null, 0, null, 0, null, 0, null,
                    new Vector3[4], null, null, null,
                    null, null, null, null, null, null, null, null,
                    new int[6], out _));
                Assert.False(ParticleMeshNative.TryBuildTrailsNative(
                    1, 4, 6, 1, trails, default, null, 0, null, 0, null, 0, null, out _));
            }
            finally
            {
                apiField.SetValue(null, prevApi);
            }
        }

        [Fact]
        public void NativeAudioBackendWithNullFunctionPointersDoesNotSegfault()
        {
            AudioBackend.Use(null);
            Assert.IsType<VirtualAudioBackend>(AudioBackend.Current);

            var backend = new NativeAudioBackend();
            Assert.False(backend.ImportClip(1, "guid", out _));
            Assert.False(backend.DecodeClip(1, new byte[4], 0, false, out _));
            backend.CreateClip(1, 16, 1, 48000, false);
            Span<float> samples = stackalloc float[4];
            Assert.False(backend.ClipData(1, 0, samples, false));
            backend.ReleaseClip(1);
            AudioSourcePacket packet = default;
            backend.UpdateSource(1, ref packet);
            Assert.False(backend.Command(1, default));
            Assert.Equal(default, backend.State(1));
            backend.ReleaseSource(1);
            backend.UpdateGroup(1, 1f, 1f);
            Assert.Equal(default, backend.Frame(default));
            Assert.Equal(0.0, backend.DspTime);
            backend.AdvanceClock(0.016);
            Assert.False(backend.OutputData(1, 0, samples, -1));
            backend.InstallCallback();
            Assert.False(backend.MicrophoneIsRecording(""));
            Assert.False(backend.MicrophoneIsAnyRecording());
            Assert.Equal(0, backend.MicrophoneGetPosition(""));
            backend.SourceSetSpatialize(1, true);
            Assert.False(backend.SetSpatializerFloat(1, 0, 1f));
            Assert.False(backend.GetSpatializerFloat(1, 0, out float spVal));
            Assert.Equal(0f, spVal);
            Assert.False(backend.SetAmbisonicDecoderFloat(1, 0, 1f));
            Assert.False(backend.GetAmbisonicDecoderFloat(1, 0, out float ambVal));
            Assert.Equal(0f, ambVal);
        }

        [Fact]
        public void FinalizedGraphicsTextureDrainedUnderPartialNativeApiDoesNotSegfault()
        {
            // Reproduces the cross-test crash: a standalone GraphicsTexture finalized by GC posts
            // Native.ReleaseTexture to MainThreadContext, which later drains while a test has
            // installed a partial NativeApi whose ReleaseTexture/SubmitCommands pointers are null.
            AllocateUnreferencedStandaloneGraphicsTexture();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            GfxStream.Viewport(new Rect(0, 0, 1, 1));
            NativePlugins.Boot();
            NativePlugins.DispatchEvents();
            NativePlugins.EndFrame();
            NativePlugins.Shutdown();
            Assert.NotEqual(IntPtr.Zero, NativePlugins.TexturePointer(1, false));
            var prevDevice = GraphicsDeviceProfile.Current.Type.ToString();
            var prevMode = GraphicsDeviceProfile.CurrentThreadingMode.ToString();
            try
            {
                GraphicsDeviceProfile.Select("Vulkan", "MultiThreaded");
                NativePlugins.SyncWithRenderThread();
            }
            finally
            {
                GraphicsDeviceProfile.Select(prevDevice, prevMode);
            }

            var ext = Texture2D.CreateExternalTexture(4, 4, TextureFormat.RGBA32, false, false, (IntPtr)0x1234);
            try { Assert.NotEqual(0UL, ext.EnsureExternalUploaded()); }
            finally { UnityEngine.Object.DestroyImmediate(ext); }

            var mesh = new Mesh();
            try
            {
                mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
                mesh.triangles = new[] { 0, 1, 2 };
                using (TestRelease.Pin(TestRelease.Measured))
                {
                    var uvs = UnityEditor.Unwrapping.GeneratePerTriangleUV(mesh);
                    Assert.Equal(3, uvs.Length);
                }
            }
            finally { UnityEngine.Object.DestroyImmediate(mesh); }

            MainThreadContext.Instance.RunPending();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void AllocateUnreferencedStandaloneGraphicsTexture()
        {
            var desc = new GraphicsTextureDescriptor
            {
                width = 4,
                height = 4,
                depth = 1,
                arrayLength = 0,
                format = GraphicsFormat.R8G8B8A8_UNorm,
                dimension = TextureDimension.Tex2D,
                mipCount = 1,
                numSamples = 1,
                flags = GraphicsTextureDescriptorFlags.None,
            };
            _ = new GraphicsTexture(desc);
        }

        [Fact]
        public void TextureImportFailureMessageDistinguishesGitLfsPointerStatus()
        {
            var lfsMessage = AssetImporters.TextureImportFailureMessage(Native.ImportTextureGitLfsPointer);
            Assert.Contains("Git LFS pointer", lfsMessage);
            Assert.Contains("git lfs pull", lfsMessage);

            var genericMessage = AssetImporters.TextureImportFailureMessage(1);
            Assert.Equal("the texture could not be imported", genericMessage);
        }
    }
}
