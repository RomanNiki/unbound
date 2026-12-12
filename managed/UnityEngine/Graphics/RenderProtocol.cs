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
}
