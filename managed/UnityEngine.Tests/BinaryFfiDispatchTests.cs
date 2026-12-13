using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Unbound.Runtime;
using UnityEngine;
using Xunit;

namespace Unbound.Tests
{
    [Collection("Frames")]
    public unsafe class BinaryFfiDispatchTests : IDisposable
    {
        const BindingFlags PrivateStatic = BindingFlags.NonPublic | BindingFlags.Static;
        static readonly FieldInfo s_ApiField = typeof(Native).GetField("s_Api", PrivateStatic);
        static readonly FieldInfo s_ReadyField = typeof(Native).GetField("s_Ready", PrivateStatic);

        static int s_LegacyCallCount;
        static int s_LastFormat;
        static uint s_LastFlags;
        static int s_LastQuality;
        static int s_LastKind;
        static long s_LastIndicesLen;

        readonly object m_PrevApi = s_ApiField.GetValue(null);
        readonly object m_PrevReady = s_ReadyField.GetValue(null);

        public BinaryFfiDispatchTests()
        {
            s_LegacyCallCount = 0;
            s_LastFormat = 0;
            s_LastFlags = 0;
            s_LastQuality = 0;
            s_LastKind = -1;
            s_LastIndicesLen = 0;
            var api = new NativeApi
            {
                Version = NativeApi.CurrentVersion,
                Call = &FailIfLegacyCall,
                FreeBuffer = &Free,
                TextureDecodeBlocks = &DecodeBlocks,
                TextureCompressBlocks = &CompressBlocks,
                LightTransportIntegrate = &Integrate,
                LightTransportDering = &Dering,
                CallBinary = &CallBinary,
            };
            Native.Initialize(&api);
        }

        public void Dispose()
        {
            s_ReadyField.SetValue(null, m_PrevReady);
            s_ApiField.SetValue(null, m_PrevApi);
        }

        static NativeBuffer AllocCopy(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty) return default;
            byte* ptr = (byte*)NativeMemory.Alloc((nuint)bytes.Length);
            bytes.CopyTo(new Span<byte>(ptr, bytes.Length));
            return new NativeBuffer { Data = ptr, Length = bytes.Length };
        }

        [UnmanagedCallersOnly]
        static void Free(NativeBuffer buf)
        {
            if (buf.Data != null) NativeMemory.Free(buf.Data);
        }

        [UnmanagedCallersOnly]
        static int FailIfLegacyCall(byte* method, int methodLen, byte* req, int reqLen, NativeBuffer* outBuf)
        {
            s_LegacyCallCount++;
            *outBuf = AllocCopy(Encoding.UTF8.GetBytes("legacy JSON Call should not be used"));
            return 1;
        }

        [UnmanagedCallersOnly]
        static int DecodeBlocks(int format, uint width, uint height, uint flags, byte* data, long len, NativeBuffer* outBuf)
        {
            s_LastFormat = format;
            s_LastFlags = flags;
            var copy = new byte[len];
            new ReadOnlySpan<byte>(data, (int)len).CopyTo(copy);
            for (int i = 0; i < copy.Length; i++) copy[i] ^= 0x5A;
            *outBuf = AllocCopy(copy);
            return 0;
        }

        [UnmanagedCallersOnly]
        static int CompressBlocks(int format, uint width, uint height, uint flags, int quality, byte* data, long len, NativeBuffer* outBuf)
        {
            s_LastFormat = format;
            s_LastFlags = flags;
            s_LastQuality = quality;
            var copy = new byte[len];
            new ReadOnlySpan<byte>(data, (int)len).CopyTo(copy);
            for (int i = 0; i < copy.Length; i++) copy[i] ^= 0xA5;
            *outBuf = AllocCopy(copy);
            return 0;
        }

        [UnmanagedCallersOnly]
        static int Integrate(ulong worldId, int kind, byte* pos, long posLen, byte* idx, long idxLen,
            uint samples, uint bounces, float pushoff, int ignoreEnv, int maxLights, NativeBuffer* outBuf)
        {
            s_LastKind = kind;
            s_LastIndicesLen = idxLen;
            *outBuf = AllocCopy(new ReadOnlySpan<byte>(pos, (int)posLen));
            return 0;
        }

        [UnmanagedCallersOnly]
        static int Dering(byte* sh, long shLen, NativeBuffer* outBuf)
        {
            var copy = new byte[shLen];
            new ReadOnlySpan<byte>(sh, (int)shLen).CopyTo(copy);
            if (copy.Length > 0) copy[0] ^= 0xFF;
            *outBuf = AllocCopy(copy);
            return 0;
        }

        static string s_LastBinaryMethod;
        static string s_LastBinaryReq;
        static byte[] s_LastBinaryBlob;
        static ulong s_NextBundleId;

        [UnmanagedCallersOnly]
        static int CallBinary(byte* method, int methodLen, byte* req, int reqLen, byte* blob, long blobLen,
            NativeBuffer* outJson, NativeBuffer* outBlob)
        {
            s_LastBinaryMethod = Encoding.UTF8.GetString(method, methodLen);
            s_LastBinaryReq = Encoding.UTF8.GetString(req, reqLen);
            var payload = new ReadOnlySpan<byte>(blob, (int)blobLen).ToArray();
            s_LastBinaryBlob = payload;
            if (s_LastBinaryMethod == "bundle-open")
            {
                string bundleJson = JsonSerializer.Serialize(new
                {
                    id = ++s_NextBundleId,
                    files = Array.Empty<object>(),
                    unityVersion = "6000.0.71f1",
                });
                *outJson = AllocCopy(Encoding.UTF8.GetBytes(bundleJson));
                *outBlob = default;
                return 0;
            }
            string json = JsonSerializer.Serialize(new { echo = new { offset = 0, len = payload.Length } });
            *outJson = AllocCopy(Encoding.UTF8.GetBytes(json));
            *outBlob = AllocCopy(payload);
            return 0;
        }

        [Fact]
        public void DirectBinaryFfiBypassesLegacyJsonCall()
        {
            byte[] src = { 1, 2, 3, 4, 5, 6, 7, 8 };
            var decoded = Native.DecodeBlockTexture((int)TextureFormat.DXT1, 4, 4, src, floats: true, eac16: false);
            Assert.Equal(new byte[] { 1 ^ 0x5A, 2 ^ 0x5A, 3 ^ 0x5A, 4 ^ 0x5A, 5 ^ 0x5A, 6 ^ 0x5A, 7 ^ 0x5A, 8 ^ 0x5A }, decoded);
            Assert.Equal((int)TextureFormat.DXT1, s_LastFormat);
            Assert.Equal(1u, s_LastFlags);

            var compressed = Native.CompressBlockTexture((int)TextureFormat.DXT5, 4, 4, src, highQuality: true, import: false, quality: 75, srgb: true);
            Assert.Equal(new byte[] { 1 ^ 0xA5, 2 ^ 0xA5, 3 ^ 0xA5, 4 ^ 0xA5, 5 ^ 0xA5, 6 ^ 0xA5, 7 ^ 0xA5, 8 ^ 0xA5 }, compressed);
            Assert.Equal((int)TextureFormat.DXT5, s_LastFormat);
            Assert.Equal(1u | 4u, s_LastFlags);
            Assert.Equal(75, s_LastQuality);

            var integrated = Native.LightTransportIntegrate(42, 0, src, ReadOnlySpan<byte>.Empty, false, 16, 2, 0.0001f, false, 0);
            Assert.Equal(src, integrated);
            Assert.Equal(0, s_LastKind);
            Assert.Equal(-1L, s_LastIndicesLen);

            var derung = Native.LightTransportDering(src);
            Assert.Equal((byte)(src[0] ^ 0xFF), derung[0]);

            Assert.True(Native.HasCallBinary);
            var writer = new Native.BinaryBlobWriter(useBinary: true);
            var sliceDesc = writer.AddValues(new[] { 1.5f, -2.25f });
            string reqJson = JsonSerializer.Serialize(new { data = sliceDesc });
            string reply = Native.CallBinary("baked-gi-bake", reqJson, writer.AsSpan(), out var outBlob);
            using var doc = JsonDocument.Parse(reply);
            byte[] echoed = Native.ReadBlobSlice(doc.RootElement.GetProperty("echo"), outBlob);
            Assert.Equal(writer.ToArray(), echoed);

            // Legacy Base64 fallback in ReadBlobSlice also works seamlessly.
            using var b64Doc = JsonDocument.Parse(JsonSerializer.Serialize(Convert.ToBase64String(src)));
            Assert.Equal(src, Native.ReadBlobSlice(b64Doc.RootElement, null));

            Assert.Equal(0, s_LegacyCallCount);

            // AssetBundle.LoadFromMemory and LoadFromStream use binary FFI directly (no Base64).
            byte[] unityFsHeader = { 0x55, 0x6e, 0x69, 0x74, 0x79, 0x46, 0x53, 0x00, 11, 22, 33 };
            var memBundle = AssetBundle.LoadFromMemory(unityFsHeader, 12345u);
            Assert.NotNull(memBundle);
            Assert.Equal("bundle-open", s_LastBinaryMethod);
            Assert.Equal(unityFsHeader, s_LastBinaryBlob);
            using (var openDoc = JsonDocument.Parse(s_LastBinaryReq))
            {
                Assert.Equal(12345u, openDoc.RootElement.GetProperty("crc").GetUInt32());
                Assert.False(openDoc.RootElement.TryGetProperty("data", out _));
            }
            memBundle.Unload(false);

            using var ms = new System.IO.MemoryStream(unityFsHeader);
            var streamBundle = AssetBundle.LoadFromStream(ms, 67890u);
            Assert.NotNull(streamBundle);
            Assert.Equal("bundle-open", s_LastBinaryMethod);
            Assert.Equal(unityFsHeader, s_LastBinaryBlob);
            using (var openDoc = JsonDocument.Parse(s_LastBinaryReq))
                Assert.Equal(67890u, openDoc.RootElement.GetProperty("crc").GetUInt32());
            streamBundle.Unload(false);
        }
    }
}
