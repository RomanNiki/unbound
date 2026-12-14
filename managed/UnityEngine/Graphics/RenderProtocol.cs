using System;
using System.Runtime.InteropServices;
using UnityEngine;

namespace Unbound.Runtime
{
    // The structures of docs/RENDER_PROTOCOL.md, laid out as crates/unbound-render/src/protocol.rs.

    [StructLayout(LayoutKind.Sequential)]
    internal struct ExternalTextureInfo
    {
        internal const int MeasuredDeviceLayout = 1;
        internal int Width, Height, Depth, Format, MipCount, Dimension, Linear, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct SubMeshPacket
    {
        internal int IndexStart;
        internal int IndexCount;
        internal int Topology;
        internal int BaseVertex;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct MeshPacket
    {
        internal int VertexCount;
        internal Vector3* Positions;
        internal Vector3* Normals;
        internal Vector4* Tangents;
        internal Vector4* Colors;
        internal Vector4* Uv0;
        internal Vector4* Uv1;
        internal Vector4* Uv2;
        internal Vector4* Uv3;
        internal Vector4* Uv4;
        internal Vector4* Uv5;
        internal Vector4* Uv6;
        internal Vector4* Uv7;
        internal int IndexCount;
        internal uint* Indices;
        internal int SubmeshCount;
        internal SubMeshPacket* Submeshes;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct TexturePacket
    {
        // Packet tag for 32-bit floating depth with stencil; positive 32 has no stencil.
        internal const int Depth32StencilBits = -32;
        // Positive 24 keeps stencil; this tag preserves explicit depth-only storage.
        internal const int Depth24Bits = -24;
        /// <summary>RenderTarget flag: stored in the screen's channel order (NativeApi 82).</summary>
        internal const int ScreenOrder = 1 << 16;
        /// <summary>RenderTarget flag: Unity's B8G8R8A8 color, kept red first; a device that
        /// stores it blue first copies its bytes to and from red-first textures (NativeApi 91).</summary>
        internal const int BlueFirst = 1 << 19;

        internal static bool IsBlueFirst(UnityEngine.Experimental.Rendering.GraphicsFormat format) =>
            format is UnityEngine.Experimental.Rendering.GraphicsFormat.B8G8R8A8_UNorm
                or UnityEngine.Experimental.Rendering.GraphicsFormat.B8G8R8A8_SRGB;

        internal int Width;
        internal int Height;
        internal int Format;
        internal int MipCount;
        internal byte* Data;
        internal long DataLength;
        internal int FilterMode;
        internal int WrapU;
        internal int WrapV;
        internal int AnisoLevel;
        internal int RenderTarget;
        internal int DepthBits;
        /// <summary>Images (6 for a cubemap), each with its mip chain in turn; 0 is 1.</summary>
        internal int Layers;
        /// <summary>TextureDimension (0 is 2D).</summary>
        internal int Dimension;
        /// <summary>TextureWrapMode along W (NativeApi 14).</summary>
        internal int WrapW;
        /// <summary>A dynamically scaled render texture's size before scaling, which its
        /// _TexelSize gives (0: Width and Height, which hold the scaled size; NativeApi 81).</summary>
        internal int LogicalWidth;
        internal int LogicalHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ImportedTextureInfo
    {
        internal int Width;
        internal int Height;
        internal int MipCount;
        internal int Srgb;
        internal int FilterMode;
        internal int WrapU;
        internal int WrapV;
        internal int AnisoLevel;
        internal int Readable;
        internal int SpriteCount;
        /// <summary>The data's TexturePacket format: 0 sRGB RGBA8, 1 linear RGBA8, 2 RGBA float.</summary>
        internal int Format;
        /// <summary>TextureDimension: 2 a 2D texture, 3 a Texture3D, 4 a cubemap, 5 a Texture2DArray.</summary>
        internal int Dimension;
        /// <summary>The importer's wrapW (NativeApi 14).</summary>
        internal int WrapW;
        /// <summary>Unity's TextureFormat the Editor reports for the import, 0 when it is the one
        /// <see cref="Format"/>'s data gives (NativeApi 31).</summary>
        internal int TextureFormat;
        /// <summary>Unity's TextureUsageMode: HDR radiance stored as bytes (lightmaps, HDR
        /// cubemaps; NativeApi 79), a normal map's encoding; 0 otherwise.</summary>
        internal int UsageMode;
        /// <summary>The importer's ignoreMipmapLimit (NativeApi 97).</summary>
        internal int IgnoreMipmapLimit;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct MaterialPropertyPacket
    {
        internal byte* Name;
        internal int NameLength;
        internal int Kind;
        internal Vector4 Value;
        internal ulong Texture;
        internal Vector4 TextureST;
        /// <summary>A matrix's (16) or an array's floats; Components floats per array element.</summary>
        internal float* Data;
        internal int DataLength;
        internal int Components;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct MaterialPacket
    {
        internal byte* ShaderName;
        internal int ShaderNameLength;
        internal int RenderQueue;
        internal byte* Keywords;
        internal int KeywordsLength;
        internal int PropertyCount;
        internal MaterialPropertyPacket* Properties;
    }

    /// <summary>Handles of meshes, textures and materials on the renderer side.</summary>
    internal static class RenderHandles
    {
        static long s_Next;
        internal static ulong Next() => (ulong)System.Threading.Interlocked.Increment(ref s_Next);
    }

    internal enum GpuHandleKind : byte
    {
        Texture = 1,
        Mesh = 2,
        Material = 3,
    }

    /// <summary>Finalizer-backed ownership lease for a native GPU resource handle so runtime
    /// textures, meshes, and materials abandoned without <c>DestroyImmediate</c> (for example across
    /// Play Mode domain reloads) release their renderer allocations on GC without registering
    /// un-uploaded objects in the finalizer queue or retaining any managed object graph.</summary>
    internal sealed class GpuHandleLease
    {
        readonly struct PendingRelease
        {
            internal readonly ulong Handle;
            internal readonly GpuHandleKind Kind;

            internal PendingRelease(ulong handle, GpuHandleKind kind)
            {
                Handle = handle;
                Kind = kind;
            }
        }

        readonly struct PendingBufferRelease
        {
            internal readonly GpuBufferStorage Storage;
            internal readonly bool MeshView;

            internal PendingBufferRelease(GpuBufferStorage storage, bool meshView)
            {
                Storage = storage;
                MeshView = meshView;
            }
        }

        static readonly System.Collections.Concurrent.ConcurrentQueue<PendingRelease> s_PendingReleases =
            new System.Collections.Concurrent.ConcurrentQueue<PendingRelease>();
        static readonly System.Collections.Concurrent.ConcurrentQueue<PendingBufferRelease> s_PendingBufferReleases =
            new System.Collections.Concurrent.ConcurrentQueue<PendingBufferRelease>();

        /// <summary>Optional test hook observed on the main thread whenever a finalized handle is drained.</summary>
        internal static Action<ulong, GpuHandleKind> OnDrainReleaseForTest;

        ulong m_Handle;
        readonly GpuHandleKind m_Kind;

        GpuHandleLease(ulong handle, GpuHandleKind kind)
        {
            m_Handle = handle;
            m_Kind = kind;
        }

        internal static GpuHandleLease Update(GpuHandleLease current, ulong handle, GpuHandleKind kind)
        {
            if (handle == 0)
            {
                current?.Detach();
                return null;
            }
            if (current != null && current.m_Handle == handle)
                return current;
            current?.Detach();
            return new GpuHandleLease(handle, kind);
        }

        internal void Detach()
        {
            if (m_Handle == 0) return;
            m_Handle = 0;
            GC.SuppressFinalize(this);
        }

        internal static void EnqueueBufferRelease(GpuBufferStorage storage, bool meshView)
        {
            if (storage != null)
                s_PendingBufferReleases.Enqueue(new PendingBufferRelease(storage, meshView));
        }

        /// <summary>Drains finalized GPU resource releases on the main thread. Zero-allocation
        /// fast path when no finalized handles are queued.</summary>
        internal static int DrainPendingReleases(bool flushStream = false)
        {
            if (s_PendingReleases.IsEmpty && s_PendingBufferReleases.IsEmpty)
                return 0;

            int count = 0;
            bool releasedBuffers = false;
            var hook = OnDrainReleaseForTest;
            while (s_PendingReleases.TryDequeue(out var item))
            {
                count++;
                hook?.Invoke(item.Handle, item.Kind);
                if (!Native.IsReady) continue;
                switch (item.Kind)
                {
                    case GpuHandleKind.Texture:
                        Native.ReleaseTexture(item.Handle);
                        break;
                    case GpuHandleKind.Mesh:
                        Native.ReleaseMesh(item.Handle);
                        break;
                    case GpuHandleKind.Material:
                        Native.ReleaseMaterial(item.Handle);
                        break;
                }
            }
            while (s_PendingBufferReleases.TryDequeue(out var buf))
            {
                count++;
                if (buf.MeshView) buf.Storage.ReleaseView(fromFinalizer: true);
                else buf.Storage.ReleaseFromFinalizer();
                releasedBuffers = true;
            }
            if (flushStream && releasedBuffers && Native.IsReady)
                GfxStream.Flush();
            return count;
        }

        ~GpuHandleLease()
        {
            ulong handle = m_Handle;
            if (handle == 0) return;
            m_Handle = 0;
            s_PendingReleases.Enqueue(new PendingRelease(handle, m_Kind));
        }
    }
}
