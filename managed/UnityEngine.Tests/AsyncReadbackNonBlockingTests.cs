using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using Unbound.Runtime;
using Unity.Collections;
using Unbound.Runtime.Vfx;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.VFX;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public unsafe class AsyncReadbackNonBlockingTests : IDisposable
    {
        static readonly FieldInfo Api = typeof(Native).GetField("s_Api", BindingFlags.Static | BindingFlags.NonPublic);
        static readonly FieldInfo Ready = typeof(Native).GetField("s_Ready", BindingFlags.Static | BindingFlags.NonPublic);
        static readonly FieldInfo RendererPresent = typeof(GraphicsFences).GetField("s_RendererPresent", BindingFlags.Static | BindingFlags.NonPublic);
        static readonly MethodInfo UpdateMethod = typeof(AsyncReadbacks).GetMethod("Update", BindingFlags.Static | BindingFlags.NonPublic);

        sealed class MockState
        {
            internal ulong NextId;
            internal int SubmitCalls;
            internal int BlockingReadBufferCalls;
            internal int BlockingReadTextureCalls;
            internal int AsyncBufferCalls;
            internal int AsyncTextureCalls;
            internal int PollCalls;
            internal int WaitCalls;
            internal readonly List<ulong> CancelledIds = new List<ulong>();
            internal readonly Dictionary<ulong, (bool Ready, bool Error, byte[] Bytes)> Slots = new Dictionary<ulong, (bool, bool, byte[])>();
            internal byte[] NextBufferPayload = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
            internal byte[] NextTexturePayload = new byte[] { 10, 20, 30, 40 };
        }

        static MockState s_State;
        readonly object m_PreviousApi = Api.GetValue(null);
        readonly object m_PreviousReady = Ready.GetValue(null);
        readonly object m_PreviousRendererPresent = RendererPresent.GetValue(null);

        public AsyncReadbackNonBlockingTests()
        {
            GfxStream.Flush();
            AsyncReadbacks.ResetForDomainReload();
            s_State = new MockState();
            var api = new NativeApi
            {
                Version = NativeApi.CurrentVersion,
                Call = &NativeCall,
                SubmitCommands = &Submit,
                FreeBuffer = &Free,
                ReadBuffer = &BlockingReadBuffer,
                ReadTexture = &BlockingReadTexture,
                ReadBufferAsync = &ReadBufferAsync,
                ReadTextureAsync = &ReadTextureAsync,
                PollAsyncReadbacks = &PollAsyncReadbacks,
                TryTakeAsyncReadback = &TryTakeAsyncReadback,
                WaitAsyncReadback = &WaitAsyncReadback,
                CancelAsyncReadback = &CancelAsyncReadback,
            };
            Native.Initialize(&api);
            RendererPresent.SetValue(null, true);
        }

        public void Dispose()
        {
            AsyncReadbacks.ResetForDomainReload();
            GfxStream.Flush();
            s_State = null;
            RendererPresent.SetValue(null, m_PreviousRendererPresent);
            Ready.SetValue(null, m_PreviousReady);
            Api.SetValue(null, m_PreviousApi);
        }

        [UnmanagedCallersOnly]
        static int NativeCall(byte* method, int methodLen, byte* request, int requestLen, NativeBuffer* response)
        {
            response->Data = null;
            response->Length = 0;
            return 0;
        }

        [UnmanagedCallersOnly]
        static void Submit(byte* commands, long length)
        {
            if (s_State != null && length > 0) s_State.SubmitCalls++;
        }

        [UnmanagedCallersOnly]
        static void Free(NativeBuffer buffer)
        {
            if (buffer.Data != null) NativeMemory.Free(buffer.Data);
        }

        static int Copy(ReadOnlySpan<byte> bytes, NativeBuffer* result)
        {
            result->Length = bytes.Length;
            result->Data = bytes.Length > 0 ? (byte*)NativeMemory.Alloc((nuint)bytes.Length) : null;
            if (bytes.Length > 0) bytes.CopyTo(new Span<byte>(result->Data, bytes.Length));
            return 1;
        }

        [UnmanagedCallersOnly]
        static int BlockingReadBuffer(ulong handle, long offset, long size, NativeBuffer* result)
        {
            s_State.BlockingReadBufferCalls++;
            return Copy(s_State.NextBufferPayload.AsSpan((int)offset, (int)size), result);
        }

        [UnmanagedCallersOnly]
        static int BlockingReadTexture(ulong handle, int mip, int layer, int x, int y, int width, int height, int flags, NativeBuffer* result)
        {
            s_State.BlockingReadTextureCalls++;
            return Copy(s_State.NextTexturePayload, result);
        }

        [UnmanagedCallersOnly]
        static ulong ReadBufferAsync(ulong handle, long offset, long size)
        {
            s_State.AsyncBufferCalls++;
            ulong id = ++s_State.NextId;
            var payload = new byte[size];
            if (s_State.NextBufferPayload != null && offset + size <= s_State.NextBufferPayload.Length)
                Array.Copy(s_State.NextBufferPayload, offset, payload, 0, size);
            s_State.Slots[id] = (Ready: false, Error: false, Bytes: payload);
            return id;
        }

        [UnmanagedCallersOnly]
        static ulong ReadTextureAsync(ulong handle, int mip, int layer, int x, int y, int width, int height, int flags)
        {
            s_State.AsyncTextureCalls++;
            ulong id = ++s_State.NextId;
            var payload = (byte[])s_State.NextTexturePayload.Clone();
            s_State.Slots[id] = (Ready: false, Error: false, Bytes: payload);
            return id;
        }

        [UnmanagedCallersOnly]
        static void PollAsyncReadbacks() => s_State.PollCalls++;

        [UnmanagedCallersOnly]
        static int TryTakeAsyncReadback(ulong id, NativeBuffer* result)
        {
            if (!s_State.Slots.TryGetValue(id, out var slot)) return -1;
            if (!slot.Ready) return 0;
            s_State.Slots.Remove(id);
            if (slot.Error) return -1;
            return Copy(slot.Bytes, result);
        }

        [UnmanagedCallersOnly]
        static int WaitAsyncReadback(ulong id, NativeBuffer* result)
        {
            s_State.WaitCalls++;
            if (!s_State.Slots.TryGetValue(id, out var slot)) return 0;
            s_State.Slots.Remove(id);
            if (slot.Error) return 0;
            return Copy(slot.Bytes, result);
        }

        [UnmanagedCallersOnly]
        static void CancelAsyncReadback(ulong id)
        {
            s_State.CancelledIds.Add(id);
            s_State.Slots.Remove(id);
        }

        static void NextFrame()
        {
            Time.s_FrameCount++;
            UpdateMethod.Invoke(null, null);
        }

        static void MarkReady(ulong id, bool error = false)
        {
            var slot = s_State.Slots[id];
            s_State.Slots[id] = (true, error, slot.Bytes);
        }

        [Fact]
        public void BufferAndTextureReadbacksDoNotBlockAtRequestAndCompleteWhenGpuFinishes()
        {
            using var buffer = new ComputeBuffer(2, 4);
            var texture = new Texture2D(1, 1, TextureFormat.RGBA32, false)
                { m_NativeHandle = 77, m_PixelsDirty = false };
            try
            {
                var order = new List<string>();
                byte[] bufferData = null;
                byte[] textureData = null;

                var bufReq = AsyncGPUReadback.Request(buffer, r =>
                {
                    order.Add("buf");
                    bufferData = r.GetData<byte>().ToArray();
                });
                var texReq = AsyncGPUReadback.Request(texture, 0, r =>
                {
                    order.Add("tex");
                    textureData = r.GetData<byte>().ToArray();
                });

                Assert.Equal(0, s_State.BlockingReadBufferCalls);
                Assert.Equal(0, s_State.BlockingReadTextureCalls);
                Assert.Equal(1, s_State.AsyncBufferCalls);
                Assert.Equal(1, s_State.AsyncTextureCalls);
                Assert.False(bufReq.done);
                Assert.False(texReq.done);
                Assert.Equal(8, bufReq.width);
                Assert.Equal(1, bufReq.layerCount);
                Assert.Equal(8, bufReq.layerDataSize);
                Assert.Equal(1, texReq.width);
                Assert.Equal(1, texReq.height);
                Assert.Equal(1, texReq.depth);
                Assert.Equal(1, texReq.layerCount);
                Assert.Equal(4, texReq.layerDataSize);

                // Frame +1 while GPU still busy: poll happens, neither completes yet.
                NextFrame();
                Assert.Equal(1, s_State.PollCalls);
                Assert.False(bufReq.done);
                Assert.False(texReq.done);
                Assert.Empty(order);

                // Texture finishes before buffer: FIFO callback order holds until buffer finishes.
                MarkReady(2);
                NextFrame();
                Assert.False(bufReq.done);
                Assert.False(texReq.done);

                // Buffer finishes: both deliver in strict request order.
                MarkReady(1);
                NextFrame();
                Assert.True(bufReq.done);
                Assert.True(texReq.done);
                Assert.False(bufReq.hasError);
                Assert.False(texReq.hasError);
                Assert.Equal(new[] { "buf", "tex" }, order);
                Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, bufferData);
                Assert.Equal(new byte[] { 10, 20, 30, 40 }, textureData);
                Assert.Equal(0, s_State.WaitCalls);
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }

        [Fact]
        public void WaitForCompletionAndWaitAllRequestsBlockOnlyWhenExplicitlyCalled()
        {
            using var buffer = new ComputeBuffer(2, 4);
            var order = new List<string>();
            var reqA = AsyncGPUReadback.Request(buffer, _ => order.Add("a"));
            var reqB = AsyncGPUReadback.Request(buffer, 4, 4, _ => order.Add("b"));

            Assert.Equal(0, s_State.WaitCalls);
            reqB.WaitForCompletion();
            Assert.Equal(1, s_State.WaitCalls);
            Assert.True(reqB.done);
            Assert.False(reqB.hasError);
            Assert.False(reqA.done);
            Assert.Equal(new byte[] { 5, 6, 7, 8 }, reqB.GetData<byte>().ToArray());
            Assert.Equal(new[] { "b" }, order);

            AsyncGPUReadback.WaitAllRequests();
            Assert.Equal(2, s_State.WaitCalls);
            Assert.True(reqA.done);
            Assert.Equal(new[] { "b", "a" }, order);
        }

        [Fact]
        public void DestinationValidationAndAsyncErrorsCancelNativeHandlesAndUnlockNativeArrays()
        {
            using var buffer = new ComputeBuffer(2, 4);
            var tooSmall = new NativeArray<byte>(4, Allocator.Persistent);
            var temp = new NativeArray<byte>(8, Allocator.Temp);
            var target = new NativeArray<byte>(8, Allocator.Persistent);
            try
            {
                var failedSmall = AsyncGPUReadback.RequestIntoNativeArray(ref tooSmall, buffer);
                Assert.True(failedSmall.done);
                Assert.True(failedSmall.hasError);
                Assert.Single(s_State.CancelledIds);

                Assert.Throws<ArgumentException>(() => AsyncGPUReadback.RequestIntoNativeArray(ref temp, buffer));
                Assert.Equal(2, s_State.CancelledIds.Count);

                // An async error on a pending NativeArray readback must still release the safety lock.
                var errReq = AsyncGPUReadback.RequestIntoNativeArray(ref target, buffer);
                Assert.False(errReq.done);
                Assert.Throws<InvalidOperationException>(() => target[0]);
                MarkReady(s_State.NextId, error: true);
                NextFrame();
                Assert.True(errReq.done);
                Assert.True(errReq.hasError);
                Assert.Equal((byte)0, target[0]);

                // Domain reload cancels pending native handles and unlocks reserved arrays.
                var pendingReq = AsyncGPUReadback.RequestIntoNativeArray(ref target, buffer);
                Assert.False(pendingReq.done);
                ulong pendingNativeId = s_State.NextId;
                AsyncReadbacks.ResetForDomainReload();
                Assert.Contains(pendingNativeId, s_State.CancelledIds);
                Assert.Equal((byte)0, target[0]);
            }
            finally
            {
                tooSmall.Dispose();
                temp.Dispose();
                target.Dispose();
            }
        }

        [Fact]
        public void VfxAliveReadbackUsesNonBlockingAsyncPathWithoutBlockingReadBuffer()
        {
            var spawner = new VFXEditorSystemDesc
            {
                name = "Spawn",
                type = VFXSystemType.Spawner,
                layer = uint.MaxValue,
                buffers = new[] { new VFXMapping("spawner_output", 1) },
                tasks = new[]
                {
                    new VFXEditorTaskDesc
                    {
                        type = VFXTaskType.ConstantRateSpawner,
                        values = new[] { new VFXMapping("Rate", 0) },
                    },
                },
            };
            var particles = new VFXEditorSystemDesc
            {
                name = "Particles",
                type = VFXSystemType.Particle,
                layer = 0,
                capacity = 10,
                flags = VFXSystemFlag.SystemHasAttributeBuffer | VFXSystemFlag.SystemHasKill,
                buffers = new[]
                {
                    new VFXMapping("spawner_input", 1),
                    new VFXMapping("deadList", 0),
                },
                tasks = new[]
                {
                    new VFXEditorTaskDesc { type = VFXTaskType.Update },
                },
            };
            var data = VisualEffectSimulationTests.Data(
                new[] { VisualEffectSimulationTests.Value(VFXValueType.Float) },
                new[] { VisualEffectSimulationTests.Constant(0, 60f) },
                new[] { spawner, particles },
                new[]
                {
                    new VFXEventDesc { name = "OnPlay", startSystems = new uint[] { 0 }, stopSystems = Array.Empty<uint>(), initSystems = Array.Empty<uint>() },
                    new VFXEventDesc { name = "OnStop", startSystems = Array.Empty<uint>(), stopSystems = new uint[] { 0 }, initSystems = Array.Empty<uint>() },
                },
                spawners: 1);
            data.GpuBuffers = new[]
            {
                new VFXGPUBufferDesc { target = GraphicsBuffer.Target.Structured, size = 12, stride = 4 },
            };
            var asset = VisualEffectAsset.Create();
            asset.m_Data = data;
            asset.m_Settings.CullingFlags = VFXCullingFlags.CullNone;
            asset.m_Settings.PreWarmStepCount = 0;

            var go = new GameObject("VfxAsyncTest");
            var effect = go.AddComponent<VisualEffect>();
            effect.visualEffectAsset = asset;
            try
            {
                // Dead list count = 3 -> alive = capacity(10) - 3 = 7.
                s_State.NextBufferPayload = BitConverter.GetBytes(3u);
                var frameTime = new VFXManager.FrameTime
                {
                    FixedSteps = 1,
                    UnscaledFixedSteps = 1,
                    FixedTime = 1f / 30f,
                    UnscaledFixedTime = 1f / 30f,
                    DeltaTime = 1f / 30f,
                    UnscaledDeltaTime = 1f / 30f,
                };
                // First update wakes the system; next frame AskDue requests the alive count.
                var vfxFrameField = typeof(VFXManager).GetField("s_Frame", BindingFlags.Static | BindingFlags.NonPublic);
                uint f = (uint)vfxFrameField.GetValue(null) + 1;
                vfxFrameField.SetValue(null, f);
                effect.UpdateEffect(frameTime);
                VFXAliveReadback.AskDue(f);

                f++;
                vfxFrameField.SetValue(null, f);
                effect.UpdateEffect(frameTime);
                VFXAliveReadback.AskDue(f);

                Assert.Equal(0, s_State.BlockingReadBufferCalls);
                Assert.True(s_State.AsyncBufferCalls >= 1);
                Assert.Equal(-1, effect.aliveParticleCount);

                MarkReady(s_State.NextId);
                NextFrame();
                Assert.Equal(7, effect.aliveParticleCount);
                Assert.Equal(0, s_State.BlockingReadBufferCalls);
                Assert.Equal(0, s_State.WaitCalls);
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void WaitForCompletionDoesNotFlushPostRequestCommandsOrAdvancePostRequestFences()
        {
            var completedField = typeof(GraphicsFences).GetField("s_CompletedSubmitSequence", BindingFlags.Static | BindingFlags.NonPublic);
            using var buffer = new ComputeBuffer(2, 4);
            var preFence = Graphics.CreateGraphicsFence(GraphicsFenceType.CPUSynchronisation, SynchronisationStageFlags.AllGPUOperations);
            ulong preSeq = GraphicsFences.CurrentSequence;

            var req = AsyncGPUReadback.Request(buffer);
            int submitsAfterRequest = s_State.SubmitCalls;

            // Record a command and a fence AFTER the readback was enqueued.
            buffer.SetData(new uint[] { 99, 100 });
            var postFence = Graphics.CreateGraphicsFence(GraphicsFenceType.CPUSynchronisation, SynchronisationStageFlags.AllGPUOperations);
            ulong postSeq = GraphicsFences.CurrentSequence;
            Assert.True(postSeq > preSeq);

            req.WaitForCompletion();
            Assert.True(req.done);
            Assert.False(req.hasError);
            Assert.Equal(submitsAfterRequest, s_State.SubmitCalls);
            ulong completed = (ulong)completedField.GetValue(null);
            Assert.True(completed >= preSeq);
            Assert.True(completed < postSeq);
            _ = preFence;
            _ = postFence;
        }
    }
}
