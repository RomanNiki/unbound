using System;
using System.Runtime.InteropServices;
using System.Text.Json;
using Unbound.Runtime;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace UnityEngine
{
    /// <summary>The pixels of a texture with layers (an array's slices, a cube array's faces, a
    /// volume's depth) and mips, stored as Unity stores them: the bytes of the texture's format, an
    /// array's images each with its mip chain in turn, a volume's levels one after another (each
    /// level all its depth slices, which halve with the level). Readers decode, writers encode;
    /// <c>GetPixelData</c> is a view of the bytes.</summary>
    internal sealed class LayeredPixels
    {
        internal readonly int Width, Height, Layers, Mips;
        internal readonly bool Volume;
        internal readonly TextureFormat Format;
        internal readonly byte[] Data;
        readonly int[] m_Offsets;
        GCHandle m_Pinned;
        AtomicSafetyHandle m_Safety;

        internal LayeredPixels(int width, int height, int layers, int mips, bool volume, TextureFormat format, byte[] data = null)
        {
            Width = width;
            Height = height;
            Layers = layers;
            Mips = mips;
            Volume = volume;
            Format = format;
            if (width <= 0 || height <= 0 || layers <= 0 || mips <= 0)
                throw new UnityException($"Unbound: a layered texture needs positive dimensions and mip count, got {width}x{height}x{layers} with {mips} mips.");
            long offsets = (long)Images * mips + 1;
            if (offsets > Array.MaxLength / sizeof(int))
                throw new UnityException($"Unbound: a {width}x{height}x{layers} texture with {mips} mips needs {offsets} pixel offsets, exceeding one managed array.");
            // Check every product and sum before allocating storage or exposing a raw-data view.
            long texel = PixelFormats.Size(format, 1, 1), at = 0, texels = 0, total = 0, upload;
            try
            {
                checked
                {
                    for (int mip = 0; mip < mips; mip++)
                    {
                        texels += (long)W(mip) * H(mip) * D(mip) * Images;
                        total += LevelBytesLong(mip) * Images;
                    }
                    // Blocks go up as they are, or as what they decode to (EAC's 16-bit channels,
                    // RGBA8); texels as RGBA8 or float RGBA.
                    int decoded = BlockFormats.DecodedUploadBytes(format);
                    upload = Blocks
                        ? (decoded > 0 ? texels * decoded : total)
                        : texels * (GraphicsFormatUtility.IsHDRFormat(format) ? 16 : 4);
                }
            }
            catch (OverflowException)
            {
                throw new UnityException($"Unbound: the storage size of a {width}x{height}x{layers} {format} texture with {mips} mips exceeds 64-bit sizing.");
            }
            if (Math.Max(total, upload) > Array.MaxLength)
                throw new UnityException($"Unbound: a {width}x{height}x{layers} {format} texture with {mips} mips needs {total} bytes " +
                    $"({upload} to upload); Unbound keeps a layered texture's pixels in one array of at most {Array.MaxLength} bytes.");
            m_Offsets = new int[(int)offsets];
            for (int image = 0; image < Images; image++)
                for (int mip = 0; mip < mips; mip++)
                {
                    m_Offsets[image * mips + mip] = (int)at;
                    at += LevelBytes(mip);
                }
            m_Offsets[^1] = (int)at;
            if (data != null && data.Length < at)
                throw new ArgumentException($"the texture data has {data.Length} bytes; its {Images} images of {mips} mips need {at}");
            Data = data ?? new byte[at];
        }

        /// <summary>Whether Unbound keeps a layered texture of the format: its texels (which it
        /// reads and writes), or the blocks of a block format it decodes (DXT, BC, ETC1, ETC2
        /// color and RGBA1, EAC R and RG signed or not, ASTC, PVRTC), set through SetPixelData and
        /// read decoded (signed EAC is not read).</summary>
        internal static bool Supported(TextureFormat format) => PixelFormats.Size(format, 1, 1) > 0 || BlockStored(format);

        /// <summary>Whether Unbound keeps a `width` x `height` layered texture of the format
        /// (<see cref="Supported"/>): PVRTC only where its decoder reads every level, whose sides
        /// padded to their least (8 texels, 16 across at 2 bits) are powers of two (whole blocks,
        /// a power of two of them each way); the Editor's answer for other sizes is
        /// unmeasured.</summary>
        internal static bool Keeps(TextureFormat format, int width, int height)
        {
            if (!Supported(format)) return false;
            if (!BlockFormats.IsPvrtc(format)) return true;
            bool two = format is TextureFormat.PVRTC_RGB2 or TextureFormat.PVRTC_RGBA2;
            return System.Numerics.BitOperations.IsPow2(Math.Max(width, two ? 16 : 8))
                && System.Numerics.BitOperations.IsPow2(Math.Max(height, 8));
        }

        static bool BlockStored(TextureFormat format) => format == BlockFormats.Uncrunched(format)
            && BlockFormats.LayeredBlockBytes(format) > 0;

        /// <summary>The storage holds blocks (<see cref="Supported"/>).</summary>
        internal bool Blocks => BlockStored(Format);

        internal int Images => Volume ? 1 : Layers;
        internal int W(int mip) => Math.Max(1, Width >> mip);
        internal int H(int mip) => Math.Max(1, Height >> mip);
        internal int D(int mip) => Volume ? Math.Max(1, Layers >> mip) : 1;
        internal int Size(int mip) => W(mip) * H(mip) * D(mip);
        internal int LevelBytes(int mip) => (int)LevelBytesLong(mip);

        long LevelBytesLong(int mip)
        {
            if (!Blocks) return (long)PixelFormats.Size(Format, W(mip), H(mip)) * D(mip);
            return (long)BlockFormats.LevelSize(Format, W(mip), H(mip)) * D(mip);
        }

        /// <summary>Texel writes to block storage fail as Texture2D's do (its blocks are not
        /// encoded here; the layered case is unmeasured); the wrappers name the API and texture.</summary>
        void RequireTexels()
        {
            if (Blocks) throw new ArgumentException("texture uses an unsupported format.");
        }

        /// <summary>Signed EAC blocks are kept but not read: reads fail as texel writes do (the
        /// macOS Editor's GetPixels32 of an EAC_R_SIGNED array, tests/projects/nativegfx
        /// array.decode.EAC_*_SIGNED).</summary>
        void RequireReadableBlocks()
        {
            if (BlockFormats.IsSignedEac(Format)) throw new ArgumentException("texture uses an unsupported format.");
        }

        /// <summary>Texel `index` of a level of block storage, decoding only its block, as
        /// Texture2D's GetPixel reads a compressed texel (float for ASTC HDR; BC6H clamped to 0..1,
        /// warned).</summary>
        unsafe Color BlockTexel(int image, int mip, int index)
        {
            RequireReadableBlocks();
            // A PVRTC texel depends on its neighbouring blocks: its slice of the level decodes
            // whole.
            if (BlockFormats.IsPvrtc(Format))
            {
                int w0 = W(mip), h0 = H(mip), slice = LevelBytes(mip) / D(mip), z0 = index / (w0 * h0);
                var texels = BlockFormats.DecodeRgba(Format, new ReadOnlySpan<byte>(Data, Offset(image, mip) + z0 * slice, slice), w0, h0);
                int texel = index % (w0 * h0) * 4;
                return new Color(texels[texel] / 255f, texels[texel + 1] / 255f, texels[texel + 2] / 255f, texels[texel + 3] / 255f);
            }
            if (Format == TextureFormat.BC6H)
                Stubs.Ignored("layered BC6H blocks", "read back clamped to 0..1 in 8-bit steps: Unbound has no float decoding of them");
            int w = W(mip), h = H(mip), side = BlockFormats.Footprint(Format), size = BlockFormats.LayeredBlockBytes(Format);
            int z = index / (w * h), x = index % w, y = index / w % h;
            int at = Offset(image, mip) + z * (LevelBytes(mip) / D(mip)) + ((y / side) * ((w + side - 1) / side) + x / side) * size;
            var block = new ReadOnlySpan<byte>(Data, at, size);
            int k = (y % side) * side + x % side;
            if (BlockFormats.NativeDecoded(Format))
            {
                Color pixel = default;
                fixed (byte* input = block)
                    if (!Native.DecodeBlockTexel((int)Format, input, (uint)k, &pixel))
                        throw new UnityException("Compressed texel decoding failed.");
                if (Format == TextureFormat.BC6H) pixel.a = 1f;
                return pixel;
            }
            Color32 c = BlockFormats.DecodeTexel(Format, block, k);
            return new Color(c.r / 255f, c.g / 255f, c.b / 255f, c.a / 255f);
        }

        /// <summary>A level of block storage decoded to RGBA8 (or float RGBA), its depth slices
        /// one after another, as GetPixels reads compressed textures.</summary>
        byte[] DecodedBlocks(int image, int mip, bool floats)
        {
            RequireReadableBlocks();
            int slice = LevelBytes(mip) / D(mip), texel = floats ? 16 : 4, w = W(mip), h = H(mip);
            var result = new byte[Size(mip) * texel];
            for (int z = 0; z < D(mip); z++)
            {
                var blocks = new ReadOnlySpan<byte>(Data, Offset(image, mip) + z * slice, slice);
                int at = z * w * h * texel;
                if (BlockFormats.NativeDecoded(Format) || floats)
                {
                    var rgba = BlockFormats.DecodeRgba(Format, blocks, w, h, floats);
                    Buffer.BlockCopy(rgba, 0, result, at, Math.Min(rgba.Length, w * h * texel));
                    continue;
                }
                // DXT and BC4/BC5 blocks decode here, as Texture2D's do.
                int side = BlockFormats.Footprint(Format), size = BlockFormats.LayeredBlockBytes(Format), across = (w + side - 1) / side;
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        var c = BlockFormats.DecodeTexel(Format, blocks.Slice(((y / side) * across + x / side) * size, size),
                            (y % side) * side + x % side);
                        int i = at + (y * w + x) * 4;
                        result[i] = c.r; result[i + 1] = c.g; result[i + 2] = c.b; result[i + 3] = c.a;
                    }
            }
            return result;
        }
        int Offset(int image, int mip) => m_Offsets[image * Mips + mip];
        bool Hdr => GraphicsFormatUtility.IsHDRFormat(Format);

        internal static int FullMipCount(int width, int height, int depth) =>
            32 - System.Numerics.BitOperations.LeadingZeroCount((uint)Math.Max(1, Math.Max(width, Math.Max(height, depth))));

        byte[] Level(int image, int mip) => new ReadOnlySpan<byte>(Data, Offset(image, mip), LevelBytes(mip)).ToArray();

        /// <summary>As <c>GetPixels32</c> reads the stored bytes (R8 reads (r, 1, 1, 1), as the
        /// Unity 6000.0 Editor's array and volume readers do: tests/projects/texturearrays).</summary>
        internal Color32[] GetPixels32(int image, int mip)
        {
            var result = new Color32[Size(mip)];
            if (Blocks)
            {
                var rgba = DecodedBlocks(image, mip, false);
                for (int i = 0; i < result.Length; i++)
                    result[i] = new Color32(rgba[i * 4], rgba[i * 4 + 1], rgba[i * 4 + 2], rgba[i * 4 + 3]);
                return result;
            }
            if (Hdr)
            {
                var colors = GetPixels(image, mip);
                for (int i = 0; i < result.Length; i++) result[i] = colors[i];
                return result;
            }
            var bytes = Level(image, mip);
            if (Format == TextureFormat.R8)
                for (int i = 0; i < result.Length; i++) result[i] = new Color32(bytes[i], 255, 255, 255);
            else
                PixelFormats.Decode(Format, bytes, result);
            return result;
        }

        /// <summary>As <c>GetPixels</c> reads the stored values: a byte b is b × (1 / 255) in
        /// single precision (not b / 255; measured in tests/projects/texturearrays).</summary>
        internal Color[] GetPixels(int image, int mip)
        {
            var result = new Color[Size(mip)];
            if (Blocks)
            {
                if (BlockFormats.IsAstcHdr(Format))
                {
                    PixelFormats.DecodeFloat(TextureFormat.RGBAFloat, DecodedBlocks(image, mip, true), result);
                    return result;
                }
                // As Texture2D's: BC6H read back clamped to 0..1 in 8-bit steps, warned.
                if (Format == TextureFormat.BC6H)
                    Stubs.Ignored("layered BC6H blocks", "read back clamped to 0..1 in 8-bit steps: Unbound has no float decoding of them");
                var rgba = DecodedBlocks(image, mip, false);
                for (int i = 0; i < result.Length; i++)
                    result[i] = new Color(rgba[i * 4] * (1f / 255f), rgba[i * 4 + 1] * (1f / 255f), rgba[i * 4 + 2] * (1f / 255f),
                        Format == TextureFormat.BC6H ? 1f : rgba[i * 4 + 3] * (1f / 255f));
                return result;
            }
            if (Hdr)
            {
                PixelFormats.DecodeFloat(Format, Level(image, mip), result);
                // Channels an R or RG float format does not store read one
                // (tests/projects/resources floatformats.*.cpu).
                for (int i = 0; i < result.Length; i++) result[i] = PixelFormats.QuantizeFloat(Format, result[i]);
                return result;
            }
            const float scale = 1f / 255f;
            var bytes = GetPixels32(image, mip);
            for (int i = 0; i < result.Length; i++)
            {
                var c = bytes[i];
                result[i] = new Color(c.r * scale, c.g * scale, c.b * scale, c.a * scale);
            }
            return result;
        }

        /// <summary>One texel of a level, decoding only its bytes: as Texture3D.GetPixel reads it, a
        /// byte b is b / 255 (not GetPixels' b × (1 / 255); tests/projects/texturepixels).</summary>
        internal Color GetPixel(int image, int mip, int index)
        {
            if (Blocks) return BlockTexel(image, mip, index);
            int size = PixelFormats.Size(Format, 1, 1);
            var bytes = new byte[size];
            Buffer.BlockCopy(Data, Offset(image, mip) + index * size, bytes, 0, size);
            if (Hdr)
            {
                var one = new Color[1];
                PixelFormats.DecodeFloat(Format, bytes, one);
                return PixelFormats.QuantizeFloat(Format, one[0]);
            }
            var c = new Color32[1];
            if (Format == TextureFormat.R8) c[0] = new Color32(bytes[0], 255, 255, 255);
            else PixelFormats.Decode(Format, bytes, c);
            return c[0];
        }

        /// <summary>One texel of a level, encoding only its bytes: Texture3D.SetPixel rounds a byte
        /// half way between two values upward (tests/projects/texturepixels VolumeSetPixel).</summary>
        internal void SetPixel(int image, int mip, int index, Color color)
        {
            RequireTexels();
            static byte Channel(float v) => (byte)Math.Floor(Mathf.Clamp01(v) * 255f + 0.5f);
            var bytes = Hdr ? PixelFormats.EncodeFloat(Format, new[] { color })
                : PixelFormats.Encode(Format, new[] { new Color32(Channel(color.r), Channel(color.g), Channel(color.b), Channel(color.a)) });
            int size = PixelFormats.Size(Format, 1, 1);
            Buffer.BlockCopy(bytes, 0, Data, Offset(image, mip) + index * size, Math.Min(bytes.Length, size));
        }

        /// <summary>A level's texels from the start of <paramref name="colors"/> (at least the
        /// level's size; the public methods check, <see cref="PixelDataTransfer.CheckLayerLength"/>).</summary>
        internal void SetPixels(int image, int mip, Color[] colors)
        {
            RequireTexels();
            if (colors == null || colors.Length < Size(mip)) throw new ArgumentException("Array size must hold the mip level's size.", nameof(colors));
            if (Hdr)
            {
                Store(image, mip, PixelFormats.EncodeFloat(Format, colors));
                return;
            }
            var bytes = new Color32[colors.Length];
            for (int i = 0; i < colors.Length; i++) bytes[i] = colors[i];
            Store(image, mip, PixelFormats.Encode(Format, bytes));
        }

        internal void SetPixels32(int image, int mip, Color32[] colors)
        {
            RequireTexels();
            if (colors == null || colors.Length < Size(mip)) throw new ArgumentException("Array size must hold the mip level's size.", nameof(colors));
            if (Hdr)
            {
                SetPixels(image, mip, Array.ConvertAll(colors, c => (Color)c));
                return;
            }
            Store(image, mip, PixelFormats.Encode(Format, colors));
        }

        void Store(int image, int mip, byte[] bytes) =>
            Buffer.BlockCopy(bytes, 0, Data, Offset(image, mip), Math.Min(bytes.Length, LevelBytes(mip)));

        /// <summary>The stored bytes of one level (no copy, as in Unity).</summary>
        internal unsafe NativeArray<T> View<T>(int image, int mip) where T : struct
        {
            int size = UnsafeUtility.SizeOf<T>();
            if (!m_Pinned.IsAllocated) m_Pinned = GCHandle.Alloc(Data, GCHandleType.Pinned);
            if (m_Safety.versionNode == IntPtr.Zero) m_Safety = AtomicSafetyHandle.Create();
            var array = NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<T>(
                (byte*)m_Pinned.AddrOfPinnedObject() + Offset(image, mip), LevelBytes(mip) / size, Allocator.None);
            NativeArrayUnsafeUtility.SetAtomicSafetyHandle(ref array, m_Safety);
            return array;
        }

        internal void CopyIn(ReadOnlySpan<byte> bytes, int image, int mip)
        {
            int size = LevelBytes(mip);
            if (bytes.Length < size) throw new ArgumentException("SetPixelData: not enough data provided.");
            bytes.Slice(0, size).CopyTo(new Span<byte>(Data, Offset(image, mip), size));
        }

        /// <summary>Each mip a box filter of the one above (in x, y, and z for a volume).</summary>
        internal void BuildMips()
        {
            // Blocks keep the levels they were given (encoding new ones is not done; unmeasured).
            if (Blocks) return;
            for (int image = 0; image < Images; image++)
                for (int m = 1; m < Mips; m++)
                {
                    var src = GetPixels(image, m - 1);
                    var dst = new Color[Size(m)];
                    int sw = W(m - 1), sh = H(m - 1), sd = D(m - 1);
                    int w = W(m), h = H(m), d = D(m);
                    for (int z = 0; z < d; z++)
                        for (int y = 0; y < h; y++)
                            for (int x = 0; x < w; x++)
                            {
                                var sum = new Color(0, 0, 0, 0);
                                int n = 0;
                                for (int dz = 0; dz < (Volume && sd > 1 ? 2 : 1); dz++)
                                    for (int dy = 0; dy < (sh > 1 ? 2 : 1); dy++)
                                        for (int dx = 0; dx < (sw > 1 ? 2 : 1); dx++)
                                        {
                                            int sx = Math.Min(2 * x + dx, sw - 1), sy = Math.Min(2 * y + dy, sh - 1), sz = Math.Min(2 * z + dz, sd - 1);
                                            sum += src[(sz * sh + sy) * sw + sx];
                                            n++;
                                        }
                                dst[(z * h + y) * w + x] = sum / n;
                            }
                    SetPixels(image, m, dst);
                }
        }

        /// <summary>To the renderer: RGBA bytes (single channels sampled as (r, 0, 0, 1) and
        /// (0, 0, 0, a)), R8 and RG16 in one and two channels as Texture2D's
        /// (<see cref="PixelFormats.GpuChannelFormat"/>), or floats for HDR formats.</summary>
        internal unsafe void Upload(ulong handle, bool linear, FilterMode filter, TextureWrapMode wrapU, TextureWrapMode wrapV, TextureWrapMode wrapW, int aniso,
            TextureDimension? dimension = null)
        {
            if (Blocks)
            {
                UploadBlocks(handle, linear, filter, wrapU, wrapV, wrapW, aniso, dimension);
                return;
            }
            bool hdr = Hdr;
            int channels = hdr ? -1 : PixelFormats.GpuChannelFormat(Format, linear);
            int code = Format == TextureFormat.Alpha8 ? PixelFormats.GpuAlpha8
                : hdr ? PixelFormats.GpuFloatFormat(Format)
                : channels >= 0 ? channels : linear ? 1 : 0;
            int texelBytes = hdr ? 16 : PixelFormats.GpuTexelBytes(code);
            bool rgbaChannelFallback = !hdr && texelBytes == 4 && Format is TextureFormat.R8 or TextureFormat.RG16;
            int texels = 0;
            for (int image = 0; image < Images; image++)
                for (int mip = 0; mip < Mips; mip++) texels += Size(mip);
            var data = new byte[texels * texelBytes];
            int at = 0;
            for (int image = 0; image < Images; image++)
                for (int mip = 0; mip < Mips; mip++)
                {
                    if (hdr)
                    {
                        foreach (var c in GetPixels(image, mip))
                        {
                            BitConverter.TryWriteBytes(new Span<byte>(data, at, 4), c.r);
                            BitConverter.TryWriteBytes(new Span<byte>(data, at + 4, 4), c.g);
                            BitConverter.TryWriteBytes(new Span<byte>(data, at + 8, 4), c.b);
                            BitConverter.TryWriteBytes(new Span<byte>(data, at + 12, 4), c.a);
                            at += 16;
                        }
                    }
                    else
                    {
                        var level = new Color32[Size(mip)];
                        PixelFormats.Decode(Format, Level(image, mip), level);
                        if (rgbaChannelFallback)
                            PixelFormats.GpuRgbaFallbackTexels(Format, code, level, new Span<byte>(data, at, level.Length * texelBytes));
                        else
                            PixelFormats.GpuTexels(code, level, new Span<byte>(data, at, level.Length * texelBytes));
                        at += level.Length * texelBytes;
                    }
                }
            Send(handle, code, data, data.Length, filter, wrapU, wrapV, wrapW, aniso, dimension);
        }

        /// <summary>The blocks as stored: each image's levels in turn, a volume level's depth
        /// slices one after another.</summary>
        void UploadBlocks(ulong handle, bool linear, FilterMode filter, TextureWrapMode wrapU, TextureWrapMode wrapV,
            TextureWrapMode wrapW, int aniso, TextureDimension? dimension)
        {
            int code = BlockFormats.GpuCode(Format, linear);
            if (code >= 0)
            {
                Send(handle, code, Data, m_Offsets[^1], filter, wrapU, wrapV, wrapW, aniso, dimension);
                return;
            }
            // Blocks the renderer takes no blocks of (EAC): the channels they decode to, as
            // Texture2D uploads them, slice by slice.
            var texels = new System.IO.MemoryStream();
            for (int image = 0; image < Images; image++)
                for (int mip = 0; mip < Mips; mip++)
                {
                    int slice = LevelBytes(mip) / D(mip);
                    for (int z = 0; z < D(mip); z++)
                        texels.Write(BlockFormats.GpuData(Format, linear, new ReadOnlySpan<byte>(Data, Offset(image, mip) + z * slice, slice).ToArray(),
                            1, 1, W(mip), H(mip), out code));
                }
            var data = texels.ToArray();
            Send(handle, code, data, data.Length, filter, wrapU, wrapV, wrapW, aniso, dimension);
        }

        unsafe void Send(ulong handle, int code, byte[] data, int length, FilterMode filter, TextureWrapMode wrapU,
            TextureWrapMode wrapV, TextureWrapMode wrapW, int aniso, TextureDimension? dimension)
        {
            fixed (byte* p = data)
            {
                var packet = new TexturePacket
                {
                    Width = Width,
                    Height = Height,
                    Format = code,
                    MipCount = Mips,
                    Data = p,
                    DataLength = length,
                    FilterMode = (int)filter,
                    WrapU = (int)wrapU,
                    WrapV = (int)wrapV,
                    WrapW = (int)wrapW,
                    AnisoLevel = aniso,
                    RenderTarget = RenderTexture.PackedChannelBitsOf(GraphicsFormatUtility.GetGraphicsFormat(Format, false)),
                    Layers = Layers,
                    Dimension = (int)(dimension ?? (Volume ? TextureDimension.Tex3D : TextureDimension.Tex2DArray)),
                };
                Native.UploadTexture(handle, &packet);
            }
        }

        internal void Release()
        {
            TexturePixelStore.Release(ref m_Safety, ref m_Pinned);
        }
    }

    /// <summary>What array, cube array and volume textures share: the stored pixels, their
    /// readability, loading from a serialized asset or an imported image.</summary>
    internal static class LayeredTextures
    {
        /// <summary>The not-readable errors of the Unity 6000.0 Editor (tests/projects/texturearrays).</summary>
        internal static Exception NotReadable(string api, string name) =>
            new ArgumentException($"{api}: texture data is either not readable, corrupted or does not exist. (Texture '{name}')");

        /// <summary>Texel writes (SetPixel, SetPixels, SetPixels32) to block storage fail as
        /// Texture2D's do (tests/projects/texturecompression write.setpixels*; the layered case is
        /// unmeasured).</summary>
        internal static void CheckTexelWrite(LayeredPixels pixels, string api, string name)
        {
            if (pixels.Blocks)
                throw new ArgumentException($"{api}: texture uses an unsupported format. (Texture '{name}')");
        }

        /// <summary>Signed EAC blocks are not read (the macOS Editor's GetPixels32 of an
        /// EAC_R_SIGNED array, tests/projects/nativegfx array.decode.EAC_*_SIGNED).</summary>
        internal static void CheckTexelRead(LayeredPixels pixels, string api, string name)
        {
            if (BlockFormats.IsSignedEac(pixels.Format))
                throw new ArgumentException($"{api}: texture uses an unsupported format. (Texture '{name}')");
        }

        internal static Exception NoMemoryAccess(string name) =>
            new UnityException($"Texture '{name}' is not readable, the texture memory can not be accessed from scripts. You can make the texture readable in the Texture Import Settings.");

        internal readonly struct Serialized
        {
            internal readonly TextureFormat Format;
            internal readonly bool Srgb;
            internal readonly bool Readable;
            internal readonly int Mips;
            internal readonly byte[] Data;

            internal Serialized(TextureFormat format, bool srgb, bool readable, int mips, byte[] data)
            {
                Format = format;
                Srgb = srgb;
                Readable = readable;
                Mips = mips;
                Data = data;
            }
        }

        /// <summary>The first serialized version of a Texture3D asset whose <c>m_Format</c> is a
        /// GraphicsFormat with <c>m_ColorSpace</c> beside it: the release writes version 4
        /// (measured), and version 3 assets in packages (the Visual Effect Graph's Learning
        /// Templates' <c>Hand_SDF</c>) have the same fields, not measured. Version 2 keeps a
        /// TextureFormat there and no colour space (measured; the Visual Effect Graph package's
        /// <c>SignedDistanceField</c> and <c>vectorfield</c> textures). The release writes
        /// Texture2DArray and CubemapArray assets at version 3; their older forms are not
        /// measured.</summary>
        const int k_FirstGraphicsFormatVersion = 3;

        /// <summary>Whether the asset's <c>m_Format</c> is a TextureFormat: a Texture3D written
        /// before <see cref="k_FirstGraphicsFormatVersion"/>. A body without a version (a binary
        /// asset's) is of the release's form.</summary>
        static bool StoresTextureFormat(Texture texture, YNode body) =>
            texture is Texture3D && body.Get("serializedVersion") is YNode version
            && version.AsInt(k_FirstGraphicsFormatVersion) < k_FirstGraphicsFormatVersion;

        /// <summary>The fields a Texture3D, Texture2DArray or CubemapArray asset keeps: its
        /// GraphicsFormat (<c>m_Format</c>), colour space (1 sRGB), mips, readability, sampler and
        /// pixels (the YAML form's <c>_typelessdata</c>, a binary file's <c>image data</c>).</summary>
        /// <param name="width">The texture's width, and <paramref name="height"/> its height (a
        /// cube array's faces are square: its asset has no height).</param>
        internal static Serialized Read(Texture texture, YNode body, int width, int height)
        {
            if (texture is not Texture3D && body.Get("serializedVersion") is YNode version && version.AsInt(k_FirstGraphicsFormatVersion) < k_FirstGraphicsFormatVersion)
                Debug.LogWarning($"Unbound: {texture.GetType().Name} '{texture.name}' is an asset of an older form (serializedVersion {version.AsInt(0)}), whose format field is not measured: it is read as a GraphicsFormat.");
            GraphicsFormat graphics;
            TextureFormat format;
            bool srgb;
            if (StoresTextureFormat(texture, body))
            {
                // An older Texture3D asset keeps a TextureFormat and no colour space: its
                // pixels are linear (tests/projects/texturearrays `AssetVolumeLegacy*`).
                format = (TextureFormat)body.Int("m_Format");
                srgb = false;
                graphics = GraphicsFormatUtility.GetGraphicsFormat(format, false);
            }
            else
            {
                graphics = (GraphicsFormat)body.Int("m_Format");
                // The stored bytes follow the GraphicsFormat. B8G8R8A8 bytes are BGRA32's
                // (tests/projects/texturepixels), not ARGB32's, which the table also maps to it.
                format = graphics switch
                {
                    GraphicsFormat.B8G8R8A8_UNorm or GraphicsFormat.B8G8R8A8_SRGB => TextureFormat.BGRA32,
                    _ => GraphicsFormatUtility.StoredTextureFormat(graphics),
                };
                srgb = body.Int("m_ColorSpace") == 1 || GraphicsFormatUtility.IsSRGBFormat(graphics);
            }
            var settings = body.Get("m_TextureSettings");
            if (settings != null)
                texture.SetSamplerQuietly((FilterMode)settings.Int("m_FilterMode", 1), (TextureWrapMode)settings.Int("m_WrapU"),
                    (TextureWrapMode)settings.Int("m_WrapV"), (TextureWrapMode)settings.Int("m_WrapW"), settings.Int("m_Aniso", 1),
                    settings.Float("m_MipBias"));
            var rawBytes = body.HexBytes("_typelessdata");
            if (rawBytes.Length == 0) rawBytes = body.HexBytes("image data");
            byte[] data = rawBytes.Length > 0 ? rawBytes : null;
            if (data == null && body.Get("m_StreamData") is YNode stream && stream.Str("path").Length > 0)
                Debug.LogWarning($"Unbound: {texture.GetType().Name} '{texture.name}' keeps its pixels in a stream file ({stream.Str("path")}), which is not read yet: it has no pixels.");
            if (data != null && !LayeredPixels.Keeps(format, width, height))
            {
                Debug.LogWarning($"Unbound: {texture.GetType().Name} '{texture.name}' is stored as {graphics}, which Unbound does not read yet: it has no pixels.");
                data = null;
            }
            return new Serialized(format, srgb, body.Bool("m_IsReadable"), Math.Max(1, body.Int("m_MipCount", 1)), data);
        }

        /// <summary>An imported texture's images, mips and mip bias (<c>texture-layers</c>).</summary>
        internal static (int Layers, int Mips, float MipBias) ImportedLayers(string guid)
        {
            var json = Native.Call("texture-layers", $"{{\"guid\":\"{JsonEncodedText.Encode(guid ?? string.Empty)}\"}}");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return (root.GetProperty("layers").GetInt32(), root.GetProperty("mipCount").GetInt32(),
                root.GetProperty("mipBias").GetSingle());
        }

        /// <summary>The CPU copy of an imported readable texture, each image's levels from the
        /// importer (RGBA bytes, or floats stored in the texture's half or float format).</summary>
        internal static LayeredPixels FetchImported(string guid, string name, int width, int height, int layers, int mips, bool volume, TextureFormat format)
        {
            try
            {
                var pixels = new LayeredPixels(width, height, layers, mips, volume, format);
                for (int image = 0; image < pixels.Images; image++)
                    for (int mip = 0; mip < mips; mip++)
                    {
                        var json = Native.Call("texture-pixels", $"{{\"guid\":\"{JsonEncodedText.Encode(guid ?? string.Empty)}\",\"mip\":{mip},\"layer\":{image}}}");
                        using var doc = JsonDocument.Parse(json);
                        var root = doc.RootElement;
                        var bytes = Convert.FromBase64String(root.GetProperty("rgba").GetString());
                        if (root.TryGetProperty("format", out var f) && f.GetInt32() == 2)
                        {
                            var colors = new Color[pixels.Size(mip)];
                            PixelFormats.DecodeFloat(TextureFormat.RGBAFloat, bytes, colors);
                            pixels.SetPixels(image, mip, colors);
                        }
                        else
                        {
                            pixels.CopyIn(bytes, image, mip);
                        }
                    }
                return pixels;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: reading the pixels of {name}: {e.Message}");
                return null;
            }
        }

        /// <summary>SetPixelData's level check for a layered texture (after its element and face).</summary>
        internal static int PixelDataLevelBytes(LayeredPixels pixels, bool validImage, int mip, string api, string name)
        {
            if (!validImage) throw PixelDataTransfer.InvalidArgument(api, name);
            if (mip < 0 || mip >= pixels.Mips) throw PixelDataTransfer.InvalidMip(api, name);
            return pixels.LevelBytes(mip);
        }
    }

    /// <summary>An array of 2D textures of one size and format, sampled by slice.</summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute] [ClassId(187)]
    public sealed partial class Texture2DArray : Texture
    {
        sealed class Texture2DArrayState : Unbound.Runtime.ISharedAssetState
        {
            internal TextureFormat m_Format;
            internal bool m_Linear;
            internal bool m_Readable = true;
            internal LayeredPixels m_Pixels;
            internal int m_Depth;
            internal int m_MipCount = 1;
            internal string m_AssetGuid;
            internal string m_ImportedFrom;
            internal bool m_IgnoreMipmapLimit = true;
            internal uint m_ImportUpdateCount;
        }
        readonly Texture2DArrayState m_State = new Texture2DArrayState();

        TextureFormat m_Format { get => m_State.m_Format; set => m_State.m_Format = value; }
        internal bool m_Linear { get => m_State.m_Linear; set => m_State.m_Linear = value; }
        internal bool m_Readable { get => m_State.m_Readable; set => m_State.m_Readable = value; }
        internal LayeredPixels m_Pixels { get => m_State.m_Pixels; set => m_State.m_Pixels = value; }
        int m_Depth { get => m_State.m_Depth; set => m_State.m_Depth = value; }
        int m_MipCount { get => m_State.m_MipCount; set => m_State.m_MipCount = value; }
        /// <summary>An imported texture whose CPU copy the importer gives on first access.</summary>
        string m_AssetGuid { get => m_State.m_AssetGuid; set => m_State.m_AssetGuid = value; }
        internal string m_ImportedFrom { get => m_State.m_ImportedFrom; set => m_State.m_ImportedFrom = value; }
        internal bool IsImported => m_ImportedFrom != null;
        uint m_ImportUpdateCount { get => m_State.m_ImportUpdateCount; set => m_State.m_ImportUpdateCount = value; }

        [Unbound.EditorFaithful("a constant in Unity too")]
        public static int allSlices => -1;

        Texture2DArray() { }

        public Texture2DArray(int width, int height, int depth, TextureFormat textureFormat, bool mipChain) : this(width, height, depth, textureFormat, mipChain ? -1 : 1, false) { }
        public Texture2DArray(int width, int height, int depth, TextureFormat textureFormat, bool mipChain, bool linear) : this(width, height, depth, textureFormat, mipChain ? -1 : 1, linear) { }
        public Texture2DArray(int width, int height, int depth, TextureFormat textureFormat, bool mipChain, bool linear, bool createUninitialized)
            : this(width, height, depth, textureFormat, mipChain ? -1 : 1, linear, createUninitialized) { }

        public Texture2DArray(int width, int height, int depth, TextureFormat textureFormat, int mipCount, bool linear)
            : this(width, height, depth, textureFormat, mipCount, linear, false) { }

        public Texture2DArray(int width, int height, int depth, TextureFormat textureFormat, int mipCount, bool linear, bool createUninitialized)
        {
            Initialize(width, height, depth, textureFormat, mipCount, linear);
            RecordInitialAstcMemory(textureFormat, createUninitialized);
        }

        void Initialize(int width, int height, int depth, TextureFormat textureFormat, int mipCount, bool linear)
        {
            if (width <= 0 || height <= 0 || depth <= 0)
                throw new UnityException($"Failed to create 2D array texture because of invalid parameters. Width {width}, height {height}, depth {depth}.");
            m_Width = width;
            m_Height = height;
            m_Depth = depth;
            m_Format = textureFormat;
            m_Linear = linear;
            int full = LayeredPixels.FullMipCount(width, height, 1);
            m_MipCount = mipCount < 0 ? full : Math.Max(1, Math.Min(mipCount, full));
            m_Pixels = new LayeredPixels(width, height, depth, m_MipCount, false, PixelStorage(textureFormat, width, height));
        }

        public Texture2DArray(int width, int height, int depth, GraphicsFormat format, TextureCreationFlags flags) : this(width, height, depth, format, flags, (flags & TextureCreationFlags.MipChain) != 0 ? -1 : 1) { }

        public Texture2DArray(int width, int height, int depth, GraphicsFormat format, TextureCreationFlags flags, int mipCount)
            => Initialize(width, height, depth, GraphicsFormatUtility.StoredTextureFormat(format), mipCount,
                !GraphicsFormatUtility.IsSRGBFormat(format));

        public Texture2DArray(int width, int height, int depth, DefaultFormat format, TextureCreationFlags flags) : this(width, height, depth, SystemInfo.GetGraphicsFormat(format), flags) { }
        public Texture2DArray(int width, int height, int depth, DefaultFormat format, TextureCreationFlags flags, int mipCount) : this(width, height, depth, SystemInfo.GetGraphicsFormat(format), flags, mipCount) { }
        public Texture2DArray(int width, int height, int depth, DefaultFormat format, TextureCreationFlags flags, int mipCount, MipmapLimitDescriptor mipmapLimitDescriptor)
            : this(width, height, depth, SystemInfo.GetGraphicsFormat(format), flags, mipCount, mipmapLimitDescriptor) { }
        public Texture2DArray(int width, int height, int depth, GraphicsFormat format, TextureCreationFlags flags, int mipCount, MipmapLimitDescriptor mipmapLimitDescriptor)
            : this(width, height, depth, format, flags, mipCount)
        {
            ApplyMipmapLimitDescriptor(mipmapLimitDescriptor);
        }
        public Texture2DArray(int width, int height, int depth, TextureFormat textureFormat, int mipCount, bool linear, bool createUninitialized, MipmapLimitDescriptor mipmapLimitDescriptor)
            : this(width, height, depth, textureFormat, mipCount, linear, createUninitialized)
        {
            ApplyMipmapLimitDescriptor(mipmapLimitDescriptor);
        }

        internal override string ImportedAssetGuid => m_AssetGuid;

        void ApplyMipmapLimitDescriptor(MipmapLimitDescriptor descriptor)
        {
            m_IgnoreMipmapLimit = !descriptor.useMipmapLimit;
            ApplyMipmapLimitDescriptorInternal(descriptor);
            SyncMipmapLimit();
        }

        /// <summary>The format a layered texture keeps: its own, else RGBA32 texels (warned for a
        /// compressed format Unbound keeps no blocks of: crunched ones, and PVRTC of sizes its
        /// decoder cannot read, <see cref="LayeredPixels.Keeps"/>).</summary>
        internal static TextureFormat PixelStorage(TextureFormat format, int width, int height)
        {
            if (LayeredPixels.Keeps(format, width, height)) return format;
            if (GraphicsFormatUtility.IsCompressedFormat(format))
                Unbound.Runtime.Stubs.Ignored($"layered {format} textures", "keep RGBA32 texels instead of their blocks: SetPixelData takes RGBA32 data and SetPixels writes, unlike the Editor");
            return TextureFormat.RGBA32;
        }

        public int depth => m_Depth;
        public TextureFormat format => m_Format;
        public override bool isReadable => m_Readable;
        internal override int MipmapCount() => m_MipCount;
        public override TextureDimension dimension { get => TextureDimension.Tex2DArray; set => throw new NotImplementedException(); }

        /// <summary>A script's array ignores the quality level's mipmap limit (Unity's
        /// Texture2DArray C#: its constructors pass a default MipmapLimitDescriptor); an asset's
        /// flag is its file's or importer's.</summary>
        bool m_IgnoreMipmapLimit { get => m_State.m_IgnoreMipmapLimit; set => m_State.m_IgnoreMipmapLimit = value; }

        /// <summary>Whether the quality level's mipmap limit leaves the array whole; only a readable
        /// array's flag can be set, as a Texture2D's (Unity's Texture2DArray C#).</summary>
        public bool ignoreMipmapLimit
        {
            get => m_IgnoreMipmapLimit;
            set
            {
                if (!isReadable)
                    throw new UnityException($"Failed to toggle ignoreMipmapLimit, Texture '{name}' is not readable. You can make the texture readable in the Texture Import Settings.");
                m_IgnoreMipmapLimit = value;
                SyncMipmapLimit();
            }
        }

        internal override int MipmapLimitMaxDrop => m_IgnoreMipmapLimit ? 0 : MaxMipmapLimit(m_Width, m_Height, m_MipCount);

        public string mipmapLimitGroup
        {
            get
            {
                if (!Unbound.Runtime.Compat.MipmapLimitGroupsMeasured)
                {
                    Unbound.Runtime.Stubs.NotImplemented("UnityEngine.Texture2DArray.mipmapLimitGroup");
                    return null;
                }
                EnsureImportedMipmapLimitGroup();
                return m_MipmapLimitGroupName ?? "";
            }
        }

        /// <summary>The top mips the quality level's limit drops from every slice
        /// (tests/projects/mipmaplimit array.*, tests/projects/mipmaplimitgroups).</summary>
        public int activeMipmapLimit => Math.Min(EffectiveActiveMipmapLimit, MipmapLimitMaxDrop);
        internal override GraphicsFormat GraphicsFormatOf() => GraphicsFormatUtility.GetGraphicsFormat(m_Format, !m_Linear && QualitySettings.activeColorSpace == ColorSpace.Linear);

        LayeredPixels Pixels(string api)
        {
            if (m_Readable && m_Pixels == null && m_AssetGuid != null)
                m_Pixels = LayeredTextures.FetchImported(m_AssetGuid, name, m_Width, m_Height, m_Depth, m_MipCount, false, m_Format);
            if (!m_Readable || m_Pixels == null)
                throw api == null ? LayeredTextures.NoMemoryAccess(name) : LayeredTextures.NotReadable(api, name);
            return m_Pixels;
        }

        LayeredPixels Level(string api, int element, int mip, bool write = false)
        {
            var pixels = Pixels(api);
            if (element < 0 || element >= m_Depth) throw PixelDataTransfer.InvalidElement(api, name);
            if (mip < 0 || mip >= pixels.Mips) throw PixelDataTransfer.InvalidMip(api, name);
            if (write) LayeredTextures.CheckTexelWrite(pixels, api, name);
            else LayeredTextures.CheckTexelRead(pixels, api, name);
            return pixels;
        }

        public Color[] GetPixels(int arrayElement, int miplevel) => Level("Texture2DArray.GetPixels", arrayElement, miplevel).GetPixels(arrayElement, miplevel);
        public Color[] GetPixels(int arrayElement) => GetPixels(arrayElement, 0);

        public Color32[] GetPixels32(int arrayElement, int miplevel) => Level("Texture2DArray.GetPixels32", arrayElement, miplevel).GetPixels32(arrayElement, miplevel);
        public Color32[] GetPixels32(int arrayElement) => GetPixels32(arrayElement, 0);

        public void SetPixels(Color[] colors, int arrayElement, int miplevel)
        {
            var pixels = Level("Texture2DArray.SetPixels", arrayElement, miplevel, write: true);
            PixelDataTransfer.CheckLayerLength(colors, pixels.Size(miplevel), false, "Texture2DArray.SetPixels", name);
            pixels.SetPixels(arrayElement, miplevel, colors);
        }
        public void SetPixels(Color[] colors, int arrayElement) => SetPixels(colors, arrayElement, 0);

        public void SetPixels32(Color32[] colors, int arrayElement, int miplevel)
        {
            var pixels = Level("Texture2DArray.SetPixels32", arrayElement, miplevel, write: true);
            PixelDataTransfer.CheckLayerLength(colors, pixels.Size(miplevel), true, "Texture2DArray.SetPixels32", name);
            pixels.SetPixels32(arrayElement, miplevel, colors);
        }
        public void SetPixels32(Color32[] colors, int arrayElement) => SetPixels32(colors, arrayElement, 0);

        public NativeArray<T> GetPixelData<T>(int mipLevel, int element) where T : struct
        {
            var pixels = Pixels(null);
            if (mipLevel < 0 || mipLevel >= m_MipCount) throw PixelDataTransfer.MipRange(mipLevel, m_MipCount);
            if (element < 0 || element >= m_Depth) throw PixelDataTransfer.ElementRange(element, m_Depth);
            return pixels.View<T>(element, mipLevel);
        }

        const string PixelDataApi = "Texture2DArray.SetPixelData";

        public void SetPixelData<T>(T[] data, int mipLevel, int element, int sourceDataStartIndex = 0)
        {
            PixelDataTransfer.CheckStart(sourceDataStartIndex);
            var pixels = Pixels(null);
            int elementSize = PixelDataTransfer.ElementSize(data);
            int bytes = LayeredTextures.PixelDataLevelBytes(pixels, element >= 0 && element < m_Depth, mipLevel, PixelDataApi, name);
            pixels.CopyIn(PixelDataTransfer.Level(data, sourceDataStartIndex, elementSize, bytes, PixelDataApi, name), element, mipLevel);
        }

        public void SetPixelData<T>(NativeArray<T> data, int mipLevel, int element, int sourceDataStartIndex = 0) where T : struct
        {
            PixelDataTransfer.CheckStart(sourceDataStartIndex);
            var pixels = Pixels(null);
            int elementSize = PixelDataTransfer.ElementSize(data);
            int bytes = LayeredTextures.PixelDataLevelBytes(pixels, element >= 0 && element < m_Depth, mipLevel, PixelDataApi, name);
            pixels.CopyIn(PixelDataTransfer.Level(data, sourceDataStartIndex, elementSize, bytes, PixelDataApi, name), element, mipLevel);
        }

        public void Apply() => Apply(true, false);
        public void Apply(bool updateMipmaps) => Apply(updateMipmaps, false);

        public void Apply(bool updateMipmaps, bool makeNoLongerReadable)
        {
            if (!m_Readable) throw new UnityException($"Texture '{name}' is not readable.");
            var pixels = Pixels("Texture2DArray.Apply");
            if (updateMipmaps) pixels.BuildMips();
            if (m_NativeHandle == 0) m_NativeHandle = RenderHandles.Next();
            // Unreadable, it is not uploaded again: it keeps the mips this upload drops.
            if (makeNoLongerReadable) m_FrozenMipmapLimit = activeMipmapLimit;
            pixels.Upload(m_NativeHandle, m_Linear, filterMode, wrapModeU, wrapModeV, wrapModeW, anisoLevel);
            SyncMipmapLimit();
            if (m_AstcMemoryPendingUpload) RecordUploadedAstcMemory(m_Format);
            if (mipMapBias != 0f) EmitSamplerMetadata();
            IncrementUpdateCount();
            if (makeNoLongerReadable)
            {
                m_Readable = false;
                pixels.Release();
                m_Pixels = null;
            }
        }

        internal void ApplyQuietly(bool updateMipmaps, bool makeNoLongerReadable) => Apply(updateMipmaps, makeNoLongerReadable);

        /// <summary>A Texture2DArray asset; as in Unity, an unreadable one keeps no CPU copy.</summary>
        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_AssetGuid = null;
            m_ImportedFrom = null;
            m_Width = body.Int("m_Width");
            m_Height = body.Int("m_Height");
            m_Depth = Math.Max(1, body.Int("m_Depth", 1));
            var read = LayeredTextures.Read(this, body, m_Width, m_Height);
            m_Format = read.Format;
            m_Linear = !read.Srgb;
            m_MipCount = read.Mips;
            m_Readable = read.Readable;
            m_FrozenMipmapLimit = -1;
            m_IgnoreMipmapLimit = body.Bool("m_IgnoreMipmapLimit", body.Bool("m_IgnoreMasterTextureLimit"));
            m_MipmapLimitGroupLoaded = true;
            SetMipmapLimitGroupInternal(body.Str("m_MipmapLimitGroupName"));
            m_Pixels?.Release();
            m_Pixels = null;
            if (read.Data == null) return;
            var pixels = new LayeredPixels(m_Width, m_Height, m_Depth, m_MipCount, false, m_Format, read.Data);
            if (m_NativeHandle == 0) m_NativeHandle = RenderHandles.Next();
            pixels.Upload(m_NativeHandle, m_Linear, filterMode, wrapModeU, wrapModeV, wrapModeW, anisoLevel);
            SyncMipmapLimit();
            if (mipMapBias != 0f) EmitSamplerMetadata();
            m_Pixels = m_Readable ? pixels : null;
        }

        /// <summary>A texture asset of the Texture2DArray shape the renderer imported under
        /// <paramref name="handle"/>; a readable one gets its CPU copy from the importer when read.</summary>
        internal static Texture2DArray FromImport(ulong handle, string guid, string name, in ImportedTextureInfo info)
        {
            Texture2DArray texture;
            using (ObjectRegistry.AsAssets())
                texture = new Texture2DArray { m_Name = name, IsPersistentAsset = true };
            texture.m_NativeHandle = handle;
            texture.ApplyImport(guid, info);
            return texture;
        }

        void ApplyImport(string guid, in ImportedTextureInfo info)
        {
            var (layers, mips, mipBias) = LayeredTextures.ImportedLayers(guid);
            m_AssetGuid = guid;
            m_ImportedFrom = guid;
            m_Width = info.Width;
            m_Height = info.Height;
            m_Depth = layers;
            m_MipCount = Math.Max(1, mips);
            m_Readable = info.Readable != 0;
            m_FrozenMipmapLimit = -1;
            m_Linear = info.Srgb == 0 || info.Format == 2;
            // HDR sources keep half floats, or float32 with an RGBAFloat override, as 2D textures do.
            m_Format = info.Format switch
            {
                2 => TextureFormat.RGBAHalf,
                9 => TextureFormat.RGBAFloat,
                _ => TextureFormat.RGBA32,
            };
            SetSamplerQuietly((FilterMode)info.FilterMode, (TextureWrapMode)info.WrapU, (TextureWrapMode)info.WrapV,
                (TextureWrapMode)info.WrapW, info.AnisoLevel, mipBias);
            ReadSamplerMetadata();
            m_IgnoreMipmapLimit = info.IgnoreMipmapLimit != 0;
            m_MipmapLimitGroupName = null;
            m_MipmapLimitGroupLoaded = false;
            RegisterImportedMipmapLimitCandidate();
            SyncMipmapLimit();
            m_ImportUpdateCount = updateCount;
        }

        internal string TakeImport(Texture2DArray fresh)
        {
            if (fresh.m_NativeHandle != 0 && fresh.m_NativeHandle == m_NativeHandle)
            {
                uint count = updateCount;
                bool wasGrouped = m_RegisteredGrouped;
                bool wasCandidate = m_RegisteredImportedCandidate;
                Unbound.Runtime.AssetDatabaseRuntime.SwapContent(fresh, this);
                m_RegisteredGrouped = wasGrouped;
                m_RegisteredImportedCandidate = wasCandidate;
                fresh.m_RegisteredGrouped = false;
                fresh.m_RegisteredImportedCandidate = false;
                fresh.m_NativeHandle = 0;
                if (m_MipmapLimitGroupName != null)
                    RegisterGroupedTexture(this);
                else if (!m_MipmapLimitGroupLoaded)
                    RegisterImportedMipmapLimitCandidate();
                SyncMipmapLimit();
                uint applied = updateCount - m_ImportUpdateCount;
                m_ImportUpdateCount = count;
                SetUpdateCount(count + applied);
                return null;
            }
            var own = m_ImportedFrom;
            m_ImportedFrom = fresh.m_ImportedFrom ?? own;
            if (!ReloadImported())
            {
                m_ImportedFrom = own;
                return "keeps its old content (its new import is not a 2D texture array)";
            }
            fresh.m_ImportedFrom = own;
            return null;
        }

        internal bool ReloadImported()
        {
            if (m_ImportedFrom == null) return false;
            ulong handle = m_NativeHandle != 0 ? m_NativeHandle : RenderHandles.Next();
            var (ok, info) = Texture2D.Reimport(handle, m_ImportedFrom);
            if (!ok || info.Dimension != 5) return false;
            m_Pixels?.Release();
            m_Pixels = null;
            m_NativeHandle = handle;
            ApplyImport(m_ImportedFrom, info);
            return true;
        }

        internal override void OnEngineDestroy()
        {
            m_Pixels?.Release();
            m_Pixels = null;
            if (m_NativeHandle != 0) Native.ReleaseTexture(m_NativeHandle);
            m_NativeHandle = 0;
        }

        internal override Action CreateDetachedNativeReleaser()
        {
            ulong handle = m_NativeHandle;
            return handle != 0 ? () => Native.ReleaseTexture(handle) : null;
        }
    }

    /// <summary>An array of cube maps of one size and format: six faces each (layer element × 6 +
    /// face), sampled by direction and element.</summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute] [ClassId(188)]
    public sealed partial class CubemapArray : Texture
    {
        sealed class CubemapArrayState : Unbound.Runtime.ISharedAssetState
        {
            internal TextureFormat m_Format;
            internal bool m_Linear;
            internal bool m_Readable = true;
            internal LayeredPixels m_Pixels;
            internal int m_Count;
            internal int m_MipCount = 1;
        }
        readonly CubemapArrayState m_State = new CubemapArrayState();

        TextureFormat m_Format { get => m_State.m_Format; set => m_State.m_Format = value; }
        internal bool m_Linear { get => m_State.m_Linear; set => m_State.m_Linear = value; }
        bool m_Readable { get => m_State.m_Readable; set => m_State.m_Readable = value; }
        LayeredPixels m_Pixels { get => m_State.m_Pixels; set => m_State.m_Pixels = value; }
        int m_Count { get => m_State.m_Count; set => m_State.m_Count = value; }
        int m_MipCount { get => m_State.m_MipCount; set => m_State.m_MipCount = value; }

        CubemapArray() { }

        public CubemapArray(int width, int cubemapCount, TextureFormat textureFormat, bool mipChain) : this(width, cubemapCount, textureFormat, mipChain ? -1 : 1, false) { }
        public CubemapArray(int width, int cubemapCount, TextureFormat textureFormat, bool mipChain, bool linear) : this(width, cubemapCount, textureFormat, mipChain ? -1 : 1, linear) { }
        public CubemapArray(int width, int cubemapCount, TextureFormat textureFormat, bool mipChain, bool linear, bool createUninitialized) : this(width, cubemapCount, textureFormat, mipChain ? -1 : 1, linear) { }
        public CubemapArray(int width, int cubemapCount, TextureFormat textureFormat, int mipCount, bool linear, bool createUninitialized) : this(width, cubemapCount, textureFormat, mipCount, linear) { }

        public CubemapArray(int width, int cubemapCount, TextureFormat textureFormat, int mipCount, bool linear)
        {
            if (width <= 0 || cubemapCount <= 0)
                throw new UnityException($"Failed to create cubemap array texture because of invalid parameters. Width {width}, cubemap count {cubemapCount}.");
            if (cubemapCount > int.MaxValue / 6)
                throw new UnityException($"Unbound: {cubemapCount} cubemaps have too many faces for a layered texture.");
            m_Width = width;
            m_Height = width;
            m_Count = cubemapCount;
            m_Format = textureFormat;
            m_Linear = linear;
            int full = LayeredPixels.FullMipCount(width, width, 1);
            m_MipCount = mipCount < 0 ? full : Math.Max(1, Math.Min(mipCount, full));
            m_Pixels = new LayeredPixels(width, width, cubemapCount * 6, m_MipCount, false, Texture2DArray.PixelStorage(textureFormat, width, width));
        }

        public CubemapArray(int width, int cubemapCount, GraphicsFormat format, TextureCreationFlags flags) : this(width, cubemapCount, format, flags, (flags & TextureCreationFlags.MipChain) != 0 ? -1 : 1) { }

        public CubemapArray(int width, int cubemapCount, GraphicsFormat format, TextureCreationFlags flags, int mipCount)
            : this(width, cubemapCount, GraphicsFormatUtility.StoredTextureFormat(format), mipCount, !GraphicsFormatUtility.IsSRGBFormat(format)) { }

        public CubemapArray(int width, int cubemapCount, DefaultFormat format, TextureCreationFlags flags) : this(width, cubemapCount, SystemInfo.GetGraphicsFormat(format), flags) { }
        public CubemapArray(int width, int cubemapCount, DefaultFormat format, TextureCreationFlags flags, int mipCount) : this(width, cubemapCount, SystemInfo.GetGraphicsFormat(format), flags, mipCount) { }

        public int cubemapCount => m_Count;
        public TextureFormat format => m_Format;
        public override bool isReadable => m_Readable;
        internal override int MipmapCount() => m_MipCount;
        public override TextureDimension dimension { get => TextureDimension.CubeArray; set => throw new NotImplementedException(); }
        internal override GraphicsFormat GraphicsFormatOf() => GraphicsFormatUtility.GetGraphicsFormat(m_Format, !m_Linear && QualitySettings.activeColorSpace == ColorSpace.Linear);

        LayeredPixels Pixels(string api)
        {
            if (!m_Readable || m_Pixels == null)
                throw api == null ? LayeredTextures.NoMemoryAccess(name) : LayeredTextures.NotReadable(api, name);
            return m_Pixels;
        }

        LayeredPixels Level(string api, CubemapFace face, int element, int mip, bool write = false)
        {
            Pixels(api);
            if (!PixelDataTransfer.ValidFace(face)) throw PixelDataTransfer.InvalidFace(api, name);
            if (element < 0 || element >= m_Count) throw PixelDataTransfer.InvalidElement(api, name);
            if (mip < 0 || mip >= m_Pixels.Mips) throw PixelDataTransfer.InvalidMip(api, name);
            if (write) LayeredTextures.CheckTexelWrite(m_Pixels, api, name);
            else LayeredTextures.CheckTexelRead(m_Pixels, api, name);
            return m_Pixels;
        }

        static int Image(CubemapFace face, int element) => element * 6 + (int)face;

        public Color[] GetPixels(CubemapFace face, int arrayElement, int miplevel) => Level("CubemapArray.GetPixels", face, arrayElement, miplevel).GetPixels(Image(face, arrayElement), miplevel);
        public Color[] GetPixels(CubemapFace face, int arrayElement) => GetPixels(face, arrayElement, 0);
        public Color32[] GetPixels32(CubemapFace face, int arrayElement, int miplevel) => Level("CubemapArray.GetPixels32", face, arrayElement, miplevel).GetPixels32(Image(face, arrayElement), miplevel);
        public Color32[] GetPixels32(CubemapFace face, int arrayElement) => GetPixels32(face, arrayElement, 0);

        public void SetPixels(Color[] colors, CubemapFace face, int arrayElement, int miplevel)
        {
            var pixels = Level("CubemapArray.SetPixels", face, arrayElement, miplevel, write: true);
            PixelDataTransfer.CheckLayerLength(colors, pixels.Size(miplevel), false, "CubemapArray.SetPixels", name);
            pixels.SetPixels(Image(face, arrayElement), miplevel, colors);
        }
        public void SetPixels(Color[] colors, CubemapFace face, int arrayElement) => SetPixels(colors, face, arrayElement, 0);
        public void SetPixels32(Color32[] colors, CubemapFace face, int arrayElement, int miplevel)
        {
            var pixels = Level("CubemapArray.SetPixels32", face, arrayElement, miplevel, write: true);
            PixelDataTransfer.CheckLayerLength(colors, pixels.Size(miplevel), true, "CubemapArray.SetPixels32", name);
            pixels.SetPixels32(Image(face, arrayElement), miplevel, colors);
        }
        public void SetPixels32(Color32[] colors, CubemapFace face, int arrayElement) => SetPixels32(colors, face, arrayElement, 0);

        public NativeArray<T> GetPixelData<T>(int mipLevel, CubemapFace face, int element) where T : struct
        {
            var pixels = Pixels(null);
            if (mipLevel < 0 || mipLevel >= m_MipCount) throw PixelDataTransfer.MipRange(mipLevel, m_MipCount);
            if (!PixelDataTransfer.ValidFace(face)) throw PixelDataTransfer.FaceRange(face, array: true);
            if (element < 0 || element >= m_Count) throw PixelDataTransfer.ElementRange(element, m_Count);
            return pixels.View<T>(Image(face, element), mipLevel);
        }

        const string PixelDataApi = "CubemapArray.SetPixelData";

        bool ValidImage(CubemapFace face, int element) => PixelDataTransfer.ValidFace(face) && element >= 0 && element < m_Count;

        public void SetPixelData<T>(T[] data, int mipLevel, CubemapFace face, int element, int sourceDataStartIndex = 0)
        {
            PixelDataTransfer.CheckStart(sourceDataStartIndex);
            var pixels = Pixels(null);
            int elementSize = PixelDataTransfer.ElementSize(data);
            int bytes = LayeredTextures.PixelDataLevelBytes(pixels, ValidImage(face, element), mipLevel, PixelDataApi, name);
            pixels.CopyIn(PixelDataTransfer.Level(data, sourceDataStartIndex, elementSize, bytes, PixelDataApi, name), Image(face, element), mipLevel);
        }

        public void SetPixelData<T>(NativeArray<T> data, int mipLevel, CubemapFace face, int element, int sourceDataStartIndex = 0) where T : struct
        {
            PixelDataTransfer.CheckStart(sourceDataStartIndex);
            var pixels = Pixels(null);
            int elementSize = PixelDataTransfer.ElementSize(data);
            int bytes = LayeredTextures.PixelDataLevelBytes(pixels, ValidImage(face, element), mipLevel, PixelDataApi, name);
            pixels.CopyIn(PixelDataTransfer.Level(data, sourceDataStartIndex, elementSize, bytes, PixelDataApi, name), Image(face, element), mipLevel);
        }

        public void Apply() => Apply(true, false);
        public void Apply(bool updateMipmaps) => Apply(updateMipmaps, false);

        public void Apply(bool updateMipmaps, bool makeNoLongerReadable)
        {
            if (!m_Readable || m_Pixels == null) throw new UnityException($"Texture '{name}' is not readable.");
            if (updateMipmaps) m_Pixels.BuildMips();
            if (m_NativeHandle == 0) m_NativeHandle = RenderHandles.Next();
            m_Pixels.Upload(m_NativeHandle, m_Linear, filterMode, wrapModeU, wrapModeV, wrapModeW, anisoLevel, TextureDimension.CubeArray);
            if (mipMapBias != 0f) EmitSamplerMetadata();
            IncrementUpdateCount();
            if (makeNoLongerReadable)
            {
                m_Readable = false;
                m_Pixels.Release();
                m_Pixels = null;
            }
        }

        /// <summary>A CubemapArray asset: each cube's six faces (+X, -X, +Y, -Y, +Z, -Z), each
        /// face with its mip chain in turn.</summary>
        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_Width = m_Height = body.Int("m_Width");
            m_Count = Math.Max(1, body.Int("m_CubemapCount", 1));
            var read = LayeredTextures.Read(this, body, m_Width, m_Height);
            m_Format = read.Format;
            m_Linear = !read.Srgb;
            m_MipCount = read.Mips;
            m_Readable = read.Readable;
            m_Pixels?.Release();
            m_Pixels = null;
            if (read.Data == null) return;
            var pixels = new LayeredPixels(m_Width, m_Width, m_Count * 6, m_MipCount, false, m_Format, read.Data);
            if (m_NativeHandle == 0) m_NativeHandle = RenderHandles.Next();
            pixels.Upload(m_NativeHandle, m_Linear, filterMode, wrapModeU, wrapModeV, wrapModeW, anisoLevel, TextureDimension.CubeArray);
            if (mipMapBias != 0f) EmitSamplerMetadata();
            m_Pixels = m_Readable ? pixels : null;
        }

        internal override void OnEngineDestroy()
        {
            m_Pixels?.Release();
            m_Pixels = null;
            if (m_NativeHandle != 0) Native.ReleaseTexture(m_NativeHandle);
            m_NativeHandle = 0;
        }

        internal override Action CreateDetachedNativeReleaser()
        {
            ulong handle = m_NativeHandle;
            return handle != 0 ? () => Native.ReleaseTexture(handle) : null;
        }
    }

    /// <summary>A 3D texture: width × height × depth texels, sampled in three coordinates.</summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute] [ClassId(117)]
    public sealed partial class Texture3D : Texture
    {
        sealed class Texture3DState : Unbound.Runtime.ISharedAssetState
        {
            internal TextureFormat m_Format;
            internal bool m_Linear = true;
            internal bool m_Readable = true;
            internal LayeredPixels m_Pixels;
            internal int m_Depth;
            internal int m_MipCount = 1;
            internal string m_AssetGuid;
            internal string m_ImportedFrom;
            internal uint m_ImportUpdateCount;
        }
        readonly Texture3DState m_State = new Texture3DState();

        TextureFormat m_Format { get => m_State.m_Format; set => m_State.m_Format = value; }
        internal bool m_Linear { get => m_State.m_Linear; set => m_State.m_Linear = value; }
        internal bool m_Readable { get => m_State.m_Readable; set => m_State.m_Readable = value; }
        internal LayeredPixels m_Pixels { get => m_State.m_Pixels; set => m_State.m_Pixels = value; }
        int m_Depth { get => m_State.m_Depth; set => m_State.m_Depth = value; }
        int m_MipCount { get => m_State.m_MipCount; set => m_State.m_MipCount = value; }
        /// <summary>An imported texture whose CPU copy the importer gives on first access.</summary>
        string m_AssetGuid { get => m_State.m_AssetGuid; set => m_State.m_AssetGuid = value; }
        internal string m_ImportedFrom { get => m_State.m_ImportedFrom; set => m_State.m_ImportedFrom = value; }
        internal bool IsImported => m_ImportedFrom != null;
        uint m_ImportUpdateCount { get => m_State.m_ImportUpdateCount; set => m_State.m_ImportUpdateCount = value; }

        public static Texture3D CreateExternalTexture(int width, int height, int depth, TextureFormat format, bool mipChain, IntPtr nativeTex)
        {
            if (nativeTex == IntPtr.Zero) throw new ArgumentException("nativeTex may not be zero");
            if (width <= 0 || height <= 0 || depth <= 0)
                throw new UnityException($"Failed to create 3D texture because of invalid parameters. Width {width}, height {height}, depth {depth}.");
            var texture = new Texture3D { m_Width = width, m_Height = height, m_Depth = depth, m_Format = format,
                m_MipCount = mipChain ? LayeredPixels.FullMipCount(width, height, depth) : 1 };
            texture.UpdateExternalTexture(nativeTex);
            return texture;
        }

        public void UpdateExternalTexture(IntPtr nativeTex) => BindExternalTexture(nativeTex, m_Format, m_Linear, m_Depth);

        Texture3D() { }

        public Texture3D(int width, int height, int depth, TextureFormat textureFormat, bool mipChain) : this(width, height, depth, textureFormat, mipChain ? -1 : 1) { }
        public Texture3D(int width, int height, int depth, TextureFormat textureFormat, bool mipChain, bool createUninitialized) : this(width, height, depth, textureFormat, mipChain ? -1 : 1) { }

        public Texture3D(int width, int height, int depth, TextureFormat textureFormat, int mipCount)
        {
            if (width <= 0 || height <= 0 || depth <= 0)
                throw new UnityException($"Failed to create 3D texture because of invalid parameters. Width {width}, height {height}, depth {depth}.");
            // Measured on the macOS Editor's Metal device (tests/projects/nativegfx metal.jsonl
            // volume.make.*): no Crunched volume; the device's refused compressed formats log and throw.
            if (GraphicsFormatUtility.IsCrunchFormat(textureFormat))
                throw new ArgumentException("Crunched Texture3D is not supported.");
            var device = Unbound.Runtime.GraphicsDeviceProfile.Current;
            if (device.RefusedVolumeFormats != null && device.RefusedVolumeFormats.TryGetValue(textureFormat, out var refused))
            {
                Debug.LogError($"{device.Type} does not support {refused} texture format for Texture3D");
                throw new UnityException("Failed to create texture because of invalid parameters.");
            }
            m_Width = width;
            m_Height = height;
            m_Depth = depth;
            m_Format = textureFormat;
            int full = LayeredPixels.FullMipCount(width, height, depth);
            m_MipCount = mipCount < 0 ? full : Math.Max(1, Math.Min(mipCount, full));
            m_Pixels = new LayeredPixels(width, height, depth, m_MipCount, true, Texture2DArray.PixelStorage(textureFormat, width, height));
        }

        public Texture3D(int width, int height, int depth, GraphicsFormat format, TextureCreationFlags flags) : this(width, height, depth, format, flags, (flags & TextureCreationFlags.MipChain) != 0 ? -1 : 1) { }

        public Texture3D(int width, int height, int depth, GraphicsFormat format, TextureCreationFlags flags, int mipCount)
            : this(width, height, depth, GraphicsFormatUtility.StoredTextureFormat(format), mipCount) => m_Linear = !GraphicsFormatUtility.IsSRGBFormat(format);

        public Texture3D(int width, int height, int depth, DefaultFormat format, TextureCreationFlags flags) : this(width, height, depth, SystemInfo.GetGraphicsFormat(format), flags) { }
        public Texture3D(int width, int height, int depth, DefaultFormat format, TextureCreationFlags flags, int mipCount) : this(width, height, depth, SystemInfo.GetGraphicsFormat(format), flags, mipCount) { }

        public int depth => m_Depth;
        public TextureFormat format => m_Format;
        public override bool isReadable => m_Readable;
        internal override int MipmapCount() => m_MipCount;
        public override TextureDimension dimension { get => TextureDimension.Tex3D; set => throw new NotImplementedException(); }
        internal override GraphicsFormat GraphicsFormatOf() => GraphicsFormatUtility.GetGraphicsFormat(m_Format, !m_Linear && QualitySettings.activeColorSpace == ColorSpace.Linear);

        LayeredPixels Pixels(string api)
        {
            CheckExternalCpu(api ?? "Texture3D pixel data");
            if (m_Readable && m_Pixels == null && m_AssetGuid != null)
                m_Pixels = LayeredTextures.FetchImported(m_AssetGuid, name, m_Width, m_Height, m_Depth, m_MipCount, true, m_Format);
            if (!m_Readable || m_Pixels == null)
                throw api == null ? LayeredTextures.NoMemoryAccess(name) : LayeredTextures.NotReadable(api, name);
            return m_Pixels;
        }

        LayeredPixels Level(string api, int mip, bool write = false)
        {
            Pixels(api);
            if (mip < 0 || mip >= m_Pixels.Mips) throw PixelDataTransfer.InvalidMip(api, name);
            if (write) LayeredTextures.CheckTexelWrite(m_Pixels, api, name);
            else LayeredTextures.CheckTexelRead(m_Pixels, api, name);
            return m_Pixels;
        }

        public Color[] GetPixels(int miplevel) => Level("Texture3D.GetPixels", miplevel).GetPixels(0, miplevel);
        public Color[] GetPixels() => GetPixels(0);
        public Color32[] GetPixels32(int miplevel) => Level("Texture3D.GetPixels32", miplevel).GetPixels32(0, miplevel);
        public Color32[] GetPixels32() => GetPixels32(0);

        public void SetPixels(Color[] colors, int miplevel)
        {
            var pixels = Level("Texture3D.SetPixels", miplevel, write: true);
            PixelDataTransfer.CheckLayerLength(colors, pixels.Size(miplevel), false, "Texture3D.SetPixels", name);
            pixels.SetPixels(0, miplevel, colors);
        }
        public void SetPixels(Color[] colors) => SetPixels(colors, 0);
        public void SetPixels32(Color32[] colors, int miplevel)
        {
            var pixels = Level("Texture3D.SetPixels32", miplevel, write: true);
            PixelDataTransfer.CheckLayerLength(colors, pixels.Size(miplevel), true, "Texture3D.SetPixels32", name);
            pixels.SetPixels32(0, miplevel, colors);
        }
        public void SetPixels32(Color32[] colors) => SetPixels32(colors, 0);

        public NativeArray<T> GetPixelData<T>(int mipLevel) where T : struct
        {
            var pixels = Pixels(null);
            if (mipLevel < 0 || mipLevel >= m_MipCount) throw PixelDataTransfer.MipRange(mipLevel, m_MipCount, "  ");
            return pixels.View<T>(0, mipLevel);
        }

        const string PixelDataApi = "Texture3D.SetPixelData";

        public void SetPixelData<T>(T[] data, int mipLevel, int sourceDataStartIndex = 0)
        {
            PixelDataTransfer.CheckStart(sourceDataStartIndex);
            var pixels = Pixels(null);
            int elementSize = PixelDataTransfer.ElementSize(data);
            int bytes = LayeredTextures.PixelDataLevelBytes(pixels, true, mipLevel, PixelDataApi, name);
            pixels.CopyIn(PixelDataTransfer.Level(data, sourceDataStartIndex, elementSize, bytes, PixelDataApi, name), 0, mipLevel);
        }

        public void SetPixelData<T>(NativeArray<T> data, int mipLevel, int sourceDataStartIndex = 0) where T : struct
        {
            PixelDataTransfer.CheckStart(sourceDataStartIndex);
            var pixels = Pixels(null);
            int elementSize = PixelDataTransfer.ElementSize(data);
            int bytes = LayeredTextures.PixelDataLevelBytes(pixels, true, mipLevel, PixelDataApi, name);
            pixels.CopyIn(PixelDataTransfer.Level(data, sourceDataStartIndex, elementSize, bytes, PixelDataApi, name), 0, mipLevel);
        }

        public void SetPixel(int x, int y, int z, Color color) => SetPixel(x, y, z, color, 0);

        public void SetPixel(int x, int y, int z, Color color, int mipLevel)
        {
            var pixels = Pixels("Texture3D.SetPixel");
            if (!PixelDataTransfer.TexelAccess(mipLevel >= 0 && mipLevel < pixels.Mips, "SetPixel", "mip", pixels.Mips - 1)) return;
            LayeredTextures.CheckTexelWrite(pixels, "Texture3D.SetPixel", name);
            int w = pixels.W(mipLevel), h = pixels.H(mipLevel), d = pixels.D(mipLevel);
            if (x < 0 || y < 0 || z < 0 || x >= w || y >= h || z >= d) return;
            pixels.SetPixel(0, mipLevel, (z * h + y) * w + x, color);
        }

        public Color GetPixel(int x, int y, int z) => GetPixel(x, y, z, 0);

        public Color GetPixel(int x, int y, int z, int mipLevel)
        {
            // An undefined level reads as an undefined image (measured text).
            var pixels = Pixels("Texture3D.GetPixel");
            if (!PixelDataTransfer.TexelAccess(mipLevel >= 0 && mipLevel < pixels.Mips, "GetPixel", "image", pixels.Mips - 1)) return Color.white;
            LayeredTextures.CheckTexelRead(pixels, "Texture3D.GetPixel", name);
            int w = pixels.W(mipLevel), h = pixels.H(mipLevel), d = pixels.D(mipLevel);
            x = Mathf.Clamp(x, 0, w - 1);
            y = Mathf.Clamp(y, 0, h - 1);
            z = Mathf.Clamp(z, 0, d - 1);
            return pixels.GetPixel(0, mipLevel, (z * h + y) * w + x);
        }

        public void Apply() => Apply(true, false);
        public void Apply(bool updateMipmaps) => Apply(updateMipmaps, false);

        public void Apply(bool updateMipmaps, bool makeNoLongerReadable)
        {
            if (!m_Readable) throw new UnityException($"Texture '{name}' is not readable.");
            var pixels = Level("Texture3D.Apply", 0);
            if (updateMipmaps) pixels.BuildMips();
            if (m_NativeHandle == 0) m_NativeHandle = RenderHandles.Next();
            pixels.Upload(m_NativeHandle, m_Linear, filterMode, wrapModeU, wrapModeV, wrapModeW, anisoLevel);
            if (mipMapBias != 0f) EmitSamplerMetadata();
            IncrementUpdateCount();
            if (makeNoLongerReadable)
            {
                m_Readable = false;
                pixels.Release();
                m_Pixels = null;
            }
        }

        internal void ApplyQuietly(bool updateMipmaps, bool makeNoLongerReadable) => Apply(updateMipmaps, makeNoLongerReadable);

        /// <summary>A Texture3D asset: its levels one after another, each all its depth slices.</summary>
        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_AssetGuid = null;
            m_ImportedFrom = null;
            m_Width = body.Int("m_Width");
            m_Height = body.Int("m_Height");
            m_Depth = Math.Max(1, body.Int("m_Depth", 1));
            var read = LayeredTextures.Read(this, body, m_Width, m_Height);
            m_Format = read.Format;
            m_Linear = !read.Srgb;
            m_MipCount = read.Mips;
            m_Readable = read.Readable;
            m_Pixels?.Release();
            m_Pixels = null;
            if (read.Data == null) return;
            var pixels = new LayeredPixels(m_Width, m_Height, m_Depth, m_MipCount, true, m_Format, read.Data);
            if (m_NativeHandle == 0) m_NativeHandle = RenderHandles.Next();
            pixels.Upload(m_NativeHandle, m_Linear, filterMode, wrapModeU, wrapModeV, wrapModeW, anisoLevel);
            if (mipMapBias != 0f) EmitSamplerMetadata();
            m_Pixels = m_Readable ? pixels : null;
        }

        /// <summary>A texture asset of the Texture3D shape the renderer imported under
        /// <paramref name="handle"/>; a readable one gets its CPU copy from the importer when read.</summary>
        internal static Texture3D FromImport(ulong handle, string guid, string name, in ImportedTextureInfo info)
        {
            Texture3D texture;
            using (ObjectRegistry.AsAssets())
                texture = new Texture3D { m_Name = name, IsPersistentAsset = true };
            texture.m_NativeHandle = handle;
            texture.ApplyImport(guid, info);
            return texture;
        }

        void ApplyImport(string guid, in ImportedTextureInfo info)
        {
            var (layers, mips, mipBias) = LayeredTextures.ImportedLayers(guid);
            m_AssetGuid = guid;
            m_ImportedFrom = guid;
            m_Width = info.Width;
            m_Height = info.Height;
            m_Depth = layers;
            m_MipCount = Math.Max(1, mips);
            m_Readable = info.Readable != 0;
            m_Linear = info.Srgb == 0 || info.Format == 2;
            // HDR sources keep half floats, or float32 with an RGBAFloat override, as 2D textures do.
            m_Format = info.Format switch
            {
                2 => TextureFormat.RGBAHalf,
                9 => TextureFormat.RGBAFloat,
                _ => TextureFormat.RGBA32,
            };
            SetSamplerQuietly((FilterMode)info.FilterMode, (TextureWrapMode)info.WrapU, (TextureWrapMode)info.WrapV,
                (TextureWrapMode)info.WrapW, info.AnisoLevel, mipBias);
            ReadSamplerMetadata();
            m_ImportUpdateCount = updateCount;
        }

        internal string TakeImport(Texture3D fresh)
        {
            if (fresh.m_NativeHandle != 0 && fresh.m_NativeHandle == m_NativeHandle)
            {
                uint count = updateCount;
                Unbound.Runtime.AssetDatabaseRuntime.SwapContent(fresh, this);
                fresh.m_NativeHandle = 0;
                uint applied = updateCount - m_ImportUpdateCount;
                m_ImportUpdateCount = count;
                SetUpdateCount(count + applied);
                return null;
            }
            var own = m_ImportedFrom;
            m_ImportedFrom = fresh.m_ImportedFrom ?? own;
            if (!ReloadImported())
            {
                m_ImportedFrom = own;
                return "keeps its old content (its new import is not a 3D texture)";
            }
            fresh.m_ImportedFrom = own;
            return null;
        }

        internal bool ReloadImported()
        {
            if (m_ImportedFrom == null) return false;
            ulong handle = m_NativeHandle != 0 ? m_NativeHandle : RenderHandles.Next();
            var (ok, info) = Texture2D.Reimport(handle, m_ImportedFrom);
            if (!ok || info.Dimension != 3) return false;
            m_Pixels?.Release();
            m_Pixels = null;
            m_NativeHandle = handle;
            ApplyImport(m_ImportedFrom, info);
            return true;
        }

        internal override void OnEngineDestroy()
        {
            m_Pixels?.Release();
            m_Pixels = null;
            if (m_NativeHandle != 0) Native.ReleaseTexture(m_NativeHandle);
            m_NativeHandle = 0;
        }

        internal override Action CreateDetachedNativeReleaser()
        {
            ulong handle = m_NativeHandle;
            return handle != 0 ? () => Native.ReleaseTexture(handle) : null;
        }
    }
}
