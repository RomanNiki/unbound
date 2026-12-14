using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unbound.Runtime;
using UnityEngine;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection("Unity")]
    public class GpuHandleLeaseTests
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        static (ulong tex, ulong mesh, ulong mat) AllocateAbandonedResources()
        {
            var tex = new Texture2D(4, 4);
            ulong texHandle = RenderHandles.Next();
            tex.m_NativeHandle = texHandle;

            var mesh = new Mesh();
            ulong meshHandle = RenderHandles.Next();
            mesh.m_Handle = meshHandle;

            var mat = new Material();
            ulong matHandle = RenderHandles.Next();
            mat.m_Handle = matHandle;

            return (texHandle, meshHandle, matHandle);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (ulong tex, ulong mesh, ulong mat) AllocateAndDestroyResources()
        {
            var tex = new Texture2D(4, 4);
            ulong texHandle = RenderHandles.Next();
            tex.m_NativeHandle = texHandle;
            Object.DestroyImmediate(tex);

            var mesh = new Mesh();
            ulong meshHandle = RenderHandles.Next();
            mesh.m_Handle = meshHandle;
            Object.DestroyImmediate(mesh);

            var mat = new Material();
            ulong matHandle = RenderHandles.Next();
            mat.m_Handle = matHandle;
            Object.DestroyImmediate(mat);

            return (texHandle, meshHandle, matHandle);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static (ulong graphicsHandle, ulong computeHandle) AllocateAbandonedBuffers()
        {
            var gb = new GraphicsBuffer(GraphicsBuffer.Target.Structured, 16, 4);
            var cb = new ComputeBuffer(16, 4);
            return (gb.Handle, cb.Handle);
        }

        static void ForceFinalizers()
        {
            for (int i = 0; i < 3; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }
        }

        [Fact]
        public void AbandonedResources_ReleaseGpuHandlesOnFinalizationDrain()
        {
            GpuHandleLease.DrainPendingReleases();
            var drained = new List<(ulong Handle, GpuHandleKind Kind)>();
            var prev = GpuHandleLease.OnDrainReleaseForTest;
            GpuHandleLease.OnDrainReleaseForTest = (h, k) => drained.Add((h, k));
            try
            {
                var (tex, mesh, mat) = AllocateAbandonedResources();
                ForceFinalizers();
                int count = GpuHandleLease.DrainPendingReleases();

                Assert.True(count >= 3);
                Assert.Contains((tex, GpuHandleKind.Texture), drained);
                Assert.Contains((mesh, GpuHandleKind.Mesh), drained);
                Assert.Contains((mat, GpuHandleKind.Material), drained);
            }
            finally
            {
                GpuHandleLease.OnDrainReleaseForTest = prev;
                GpuHandleLease.DrainPendingReleases();
            }
        }

        [Fact]
        public void ExplicitlyDestroyedResources_SuppressFinalizerLease()
        {
            GpuHandleLease.DrainPendingReleases();
            var drained = new List<(ulong Handle, GpuHandleKind Kind)>();
            var prev = GpuHandleLease.OnDrainReleaseForTest;
            GpuHandleLease.OnDrainReleaseForTest = (h, k) => drained.Add((h, k));
            try
            {
                var (tex, mesh, mat) = AllocateAndDestroyResources();
                ForceFinalizers();
                GpuHandleLease.DrainPendingReleases();

                Assert.DoesNotContain((tex, GpuHandleKind.Texture), drained);
                Assert.DoesNotContain((mesh, GpuHandleKind.Mesh), drained);
                Assert.DoesNotContain((mat, GpuHandleKind.Material), drained);
            }
            finally
            {
                GpuHandleLease.OnDrainReleaseForTest = prev;
                GpuHandleLease.DrainPendingReleases();
            }
        }

        [Fact]
        public void AbandonedGraphicsAndComputeBuffers_ReleaseStorageOnFinalizationDrain()
        {
            GpuHandleLease.DrainPendingReleases();
            var (gbHandle, cbHandle) = AllocateAbandonedBuffers();
            Assert.NotNull(GpuBufferStorage.Find(gbHandle));
            Assert.NotNull(GpuBufferStorage.Find(cbHandle));

            ForceFinalizers();
            GpuHandleLease.DrainPendingReleases();

            Assert.Null(GpuBufferStorage.Find(gbHandle));
            Assert.Null(GpuBufferStorage.Find(cbHandle));
        }

        [Fact]
        public void RenderTextureTemporaries_ReclaimedOnDomainReloadAndFrameReset()
        {
            var freeRt = RenderTexture.GetTemporary(32, 32, 0);
            var activeRt = RenderTexture.GetTemporary(32, 32, 0);
            try
            {
                RenderTexture.ReleaseTemporary(freeRt);
                Assert.False(freeRt.m_Destroyed);
                Assert.False(activeRt.m_Destroyed);

                RenderTexture.ReleaseTemporariesForDomainReload();

                Assert.True(freeRt.m_Destroyed);
                Assert.False(activeRt.m_Destroyed);

                // Simulate Time.ResetForPlayMode() resetting Time.frameCount below m_LastUsedFrame.
                var rtAfterReset = RenderTexture.GetTemporary(16, 16, 0);
                RenderTexture.ReleaseTemporary(rtAfterReset);
                rtAfterReset.m_LastUsedFrame = Time.frameCount + 50;
                RenderTexture.CollectTemporaries();
                Assert.True(rtAfterReset.m_Destroyed);
            }
            finally
            {
                if (!activeRt.m_Destroyed)
                {
                    RenderTexture.ReleaseTemporary(activeRt);
                    RenderTexture.ReleaseTemporariesForDomainReload();
                }
            }
        }
    }
}
