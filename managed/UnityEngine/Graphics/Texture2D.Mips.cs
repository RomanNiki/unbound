using System;
using System.Runtime.InteropServices;
using Unbound.Runtime;
using UnityEngine.Experimental.Rendering;

namespace UnityEngine
{
    public sealed partial class Texture2D
    {
        // Level zero remains in m_Pixels/m_Hdr for font atlases and other engine users.
        Color32[][] m_MipPixels { get => m_State.m_MipPixels; set => m_State.m_MipPixels = value; }
        Color[][] m_MipHdr { get => m_State.m_MipHdr; set => m_State.m_MipHdr = value; }
        byte[] m_UnreadableRaw { get => m_State.m_UnreadableRaw; set => m_State.m_UnreadableRaw = value; }

        int MipWidth(int mip) => Math.Max(1, m_Width >> mip);
        int MipHeight(int mip) => Math.Max(1, m_Height >> mip);
        bool ValidMip(int mip) => mip >= 0 && mip < m_MipCount;

        void CheckMip(int mip, string api)
        {
            if (!ValidMip(mip)) throw PixelDataTransfer.InvalidMip(api, name);
        }

        /// <summary>The single-texel accessors' mip check: logged, the access does nothing
        /// (tests/projects/apierrors `texture.*_pixel*_bad_mip`).</summary>
        bool TexelMip(int mip, string api) => PixelDataTransfer.TexelAccess(ValidMip(mip), api, "mip", m_MipCount - 1);

        Color32[] ByteLevel(int mip)
        {
            if (mip == 0) return m_Pixels;
            m_MipPixels ??= new Color32[m_MipCount][];
            if (m_MipPixels[mip] == null)
            {
                var data = m_MipPixels[mip] = new Color32[MipWidth(mip) * MipHeight(mip)];
                for (int i = 0; i < data.Length; i++) data[i] = new Color32(205, 205, 205, 205);
            }
            return m_MipPixels[mip];
        }

        Color[] FloatLevel(int mip)
        {
            if (mip == 0) return m_Hdr;
            m_MipHdr ??= new Color[m_MipCount][];
            if (m_MipHdr[mip] == null)
            {
                var data = m_MipHdr[mip] = new Color[MipWidth(mip) * MipHeight(mip)];
                for (int i = 0; i < data.Length; i++) data[i] = Color.white * (205f / 255f);
            }
            return m_MipHdr[mip];
        }

        /// <summary>A texel's cell (byte formats), from the store while a pixel data view exists.</summary>
        Color32 Cell(int mip, int i)
        {
            CheckStoreRead();
            return CellStore ? Texture2DTexels.DecodeCell(m_Format, StoreTexel(mip, i)) : ByteLevel(mip)[i];
        }
        /// <summary>A texel's cell (R16 and float formats).</summary>
        Color FloatCell(int mip, int i)
        {
            CheckStoreRead();
            return CellStore ? Texture2DTexels.DecodeFloatCell(m_Format, StoreTexel(mip, i)) : FloatLevel(mip)[i];
        }

        void SetCell(int mip, int i, Color32 cell)
        {
            CheckStoreWrite();
            if (CellStore) Texture2DTexels.EncodeCell(m_Format, cell, StoreTexel(mip, i));
            else ByteLevel(mip)[i] = cell;
        }

        void SetFloatCell(int mip, int i, Color cell)
        {
            CheckStoreWrite();
            if (CellStore) Texture2DTexels.EncodeFloatCell(m_Format, cell, StoreTexel(mip, i));
            else FloatLevel(mip)[i] = cell;
        }

        Color Read(int i) => Read(0, i);
        bool UseFloatCells => m_Hdr != null || (CellStore && Texture2DTexels.FloatStored(m_Format));

        static bool CompactRawFormat(TextureFormat format)
        {
            if (BlockFormats.BlockBytes(format) > 0 || !Texture2DTexels.Coded(format)) return false;
            int texel = Texture2DTexels.TexelBytes(format);
            if (texel <= 0) return false;
            return Texture2DTexels.FloatStored(format) ? texel < 16 : texel < 4;
        }

        void InitCompactGreyRaw()
        {
            int chain = RawChainSize();
            var raw = new byte[chain];
            int n = TexelBytes;
            Span<byte> greyTexel = stackalloc byte[n];
            if (Texture2DTexels.FloatStored(m_Format))
            {
                var grey = new Color(205f / 255f, 205f / 255f, 205f / 255f, 205f / 255f);
                Texture2DTexels.EncodeFloatCell(m_Format, grey, greyTexel);
            }
            else
            {
                Texture2DTexels.EncodeCell(m_Format, new Color32(205, 205, 205, 205), greyTexel);
            }
            bool allSame = true;
            byte first = greyTexel[0];
            for (int k = 1; k < n; k++)
                if (greyTexel[k] != first) { allSame = false; break; }
            if (allSame)
                Array.Fill(raw, first);
            else
                for (int at = 0; at + n <= chain; at += n) greyTexel.CopyTo(raw.AsSpan(at, n));
            m_Raw = raw;
        }

        int RawMipOffset(int mip)
        {
            int offset = 0;
            for (int m = 0; m < mip; m++) offset = checked(offset + RawMipSize(m));
            return offset;
        }

        /// <summary>A texel as GetPixel reads it.</summary>
        Color Read(int mip, int i)
        {
            if (SourceCrunch)
            {
                if (Compat.RuntimeTextureCompressionMeasured) return Color.white;
                throw new UnityException("Texture2D.GetPixel of Crunch archives is unmeasured for this release.");
            }
            // While views of a compressed texture's blocks exist, a texel is read from its block.
            if (SourceBlocks && (m_Store != null || m_BlockCellsDirty)) return BlockTexel(mip, i);
            return UseFloatCells ? FloatCell(mip, i) : Texture2DTexels.Pixel(m_Format, Cell(mip, i));
        }
        void Write(int i, Color c) => Write(0, i, c);

        int FloatChannels => m_Format switch
        {
            TextureFormat.RHalf or TextureFormat.RFloat or TextureFormat.R16
                or TextureFormat.R8_SIGNED or TextureFormat.R16_SIGNED => 1,
            TextureFormat.RGHalf or TextureFormat.RGFloat or TextureFormat.RG32
                or TextureFormat.RG16_SIGNED or TextureFormat.RG32_SIGNED => 2,
            TextureFormat.RGB24_SIGNED or TextureFormat.RGB48_SIGNED => 3,
            _ => 4,
        };

        void Write(int mip, int i, Color c)
        {
            if (UseFloatCells)
            {
                if (Texture2DTexels.NormFloatStored(m_Format))
                {
                    SetFloatCell(mip, i, Texture2DTexels.QuantizeFloat(m_Format, c));
                    return;
                }
                int channels = FloatChannels;
                bool half = m_Format is TextureFormat.RHalf or TextureFormat.RGHalf or TextureFormat.RGBAHalf;
                for (int k = 0; k < 4; k++) c[k] = k >= channels ? 1f : half ? (float)(Half)c[k] : c[k];
                SetFloatCell(mip, i, c);
            }
            // Texture setters round half upward; Color32's managed conversion uses Round.
            else SetCell(mip, i, Texture2DTexels.Quantize(m_Format, c));
        }

        public Color GetPixel(int x, int y) => GetPixel(x, y, 0);
        public Color GetPixel(int x, int y, int mipLevel)
        {
            RequireReadable();
            if (!TexelMip(mipLevel, "GetPixel")) return Color.white;
            int w = MipWidth(mipLevel), h = MipHeight(mipLevel);
            return Read(mipLevel, Wrap(y, h, wrapModeV) * w + Wrap(x, w, wrapModeU));
        }

        static int Wrap(int v, int size, TextureWrapMode mode)
        {
            if (mode == TextureWrapMode.Repeat) return ((v % size) + size) % size;
            if (mode == TextureWrapMode.Mirror)
            {
                int i = ((v % (size * 2)) + size * 2) % (size * 2);
                return i >= size ? size * 2 - 1 - i : i;
            }
            if (mode == TextureWrapMode.MirrorOnce && v < 0) v = -1 - v;
            return Math.Max(0, Math.Min(size - 1, v));
        }

        Color Bilinear(float u, float v, int mip, bool texelCenters = false)
        {
            int w = MipWidth(mip), h = MipHeight(mip);
            float offset = texelCenters ? 0.5f : 0f;
            float x = u * w - offset, y = v * h - offset;
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
            float fx = x - x0, fy = y - y0;
            Color c00 = Read(mip, Wrap(y0, h, wrapModeV) * w + Wrap(x0, w, wrapModeU));
            Color c10 = Read(mip, Wrap(y0, h, wrapModeV) * w + Wrap(x0 + 1, w, wrapModeU));
            Color c01 = Read(mip, Wrap(y0 + 1, h, wrapModeV) * w + Wrap(x0, w, wrapModeU));
            Color c11 = Read(mip, Wrap(y0 + 1, h, wrapModeV) * w + Wrap(x0 + 1, w, wrapModeU));
            return Color.Lerp(Color.Lerp(c00, c10, fx), Color.Lerp(c01, c11, fx), fy);
        }

        public Color GetPixelBilinear(float u, float v) => GetPixelBilinear(u, v, 0);
        /// <summary>The four GetPixel values around (u w, v h) (no half-texel offset: a texel
        /// centre mixes its right and upper neighbours in), each lerp a (1 - t) + b t in single
        /// precision, along x first (tests/projects/texturepixels).</summary>
        public Color GetPixelBilinear(float u, float v, int mipLevel)
        {
            RequireReadable();
            if (!TexelMip(mipLevel, "GetPixelBilinear")) return Color.white;
            int w = MipWidth(mipLevel), h = MipHeight(mipLevel);
            float x = u * w, y = v * h;
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
            float fx = x - x0, fy = y - y0;
            int r0 = Wrap(y0, h, wrapModeV) * w, r1 = Wrap(y0 + 1, h, wrapModeV) * w;
            int c0 = Wrap(x0, w, wrapModeU), c1 = Wrap(x0 + 1, w, wrapModeU);
            Color a = Read(mipLevel, r0 + c0), b = Read(mipLevel, r0 + c1), c = Read(mipLevel, r1 + c0), d = Read(mipLevel, r1 + c1);
            static float Lerp(float p, float q, float t) => p * (1f - t) + q * t;
            var result = new Color();
            for (int k = 0; k < 4; k++) result[k] = Lerp(Lerp(a[k], b[k], fx), Lerp(c[k], d[k], fx), fy);
            return result;
        }

        public void SetPixel(int x, int y, Color color) => SetPixel(x, y, color, 0);
        public void SetPixel(int x, int y, Color color, int mipLevel)
        {
            RequireReadable();
            // A block-compressed texture's texels are not set one by one (no error in the Unity
            // 6000.0.71f1 Editor, tests/projects/texturecompression write.setpixel).
            if (SourceBlocks) return;
            if (!TexelMip(mipLevel, "SetPixel")) return;
            int w = MipWidth(mipLevel), h = MipHeight(mipLevel);
            // Outside the level, Unity clamps or repeats the coordinate by the texture's wrap
            // mode (SetPixel, 6000.0 Scripting API): U for x, V for y. Mirror and MirrorOnce
            // follow GetPixel's mapping; their SetPixel edges are not measured.
            x = Wrap(x, w, wrapModeU);
            y = Wrap(y, h, wrapModeV);
            Write(mipLevel, y * w + x, color);
            CpuTexelsChanged();
        }

        void CheckBlock(int x, int y, int w, int h, int mip, string api)
        {
            CheckMip(mip, api);
            if (x < 0 || y < 0 || w < 0 || h < 0 || (long)x + w > MipWidth(mip) || (long)y + h > MipHeight(mip))
                throw PixelDataTransfer.OutsideLevel(api, name);
        }

        public Color[] GetPixels() => GetPixels(0);
        public Color[] GetPixels(int miplevel)
        {
            ThrowIfCrunchPixels();
            // An unreadable texture has no data to read (the Unity 6000.0.71f1 Editor's message,
            // tests/projects/texturecompression SmoothUnreadable, NoiseUnreadable).
            if (m_Width == 0 || !m_IsReadable) throw LayeredTextures.NotReadable("Texture2D.GetPixels", name);
            RequireReadable(true);
            CheckMip(miplevel, "Texture2D.GetPixels");
            return BlockPadded(GetPixels(0, 0, MipWidth(miplevel), MipHeight(miplevel), miplevel), miplevel);
        }
        /// <summary>Level zero with each stored byte as b / 255 (the Color32 conversion), for engine
        /// paths that are not GetPixels.</summary>
        internal Color[] ColorsOfLevelZero()
        {
            RequireReadable(true);
            var result = new Color[m_Width * m_Height];
            for (int i = 0; i < result.Length; i++) result[i] = Read(0, i);
            return result;
        }

        public Color[] GetPixels(int x, int y, int blockWidth, int blockHeight) => GetPixels(x, y, blockWidth, blockHeight, 0);
        public Color[] GetPixels(int x, int y, int blockWidth, int blockHeight, int miplevel)
        {
            ThrowIfCrunchPixels();
            RequireReadable(true);
            CheckBlock(x, y, blockWidth, blockHeight, miplevel, "Texture2D.GetPixels");
            var result = new Color[blockWidth * blockHeight];
            int width = MipWidth(miplevel);
            // GetPixels reads a stored byte b as b * (1 / 255) in single precision, which differs
            // from b / 255 (GetPixel, Alpha8's GetPixels) in the last bit for 126 of the 256 values.
            for (int j = 0; j < blockHeight; j++)
                for (int i = 0; i < blockWidth; i++)
                {
                    int at = (y + j) * width + x + i;
                    result[j * blockWidth + i] = UseFloatCells ? Texture2DTexels.Pixels(m_Format, FloatCell(miplevel, at)) : Texture2DTexels.Pixels(m_Format, Cell(miplevel, at));
                }
            return result;
        }

        /// <summary>Level 0's texels within a window, as GetPixels32 reads them (readable
        /// textures only), for the engine's own tracing.</summary>
        internal Color32[] GetPixels32Window(int x, int y, int blockWidth, int blockHeight)
        {
            RequireReadable(true);
            CheckBlock(x, y, blockWidth, blockHeight, 0, "Texture2D.GetPixels32");
            var result = new Color32[blockWidth * blockHeight];
            int width = MipWidth(0);
            for (int j = 0; j < blockHeight; j++)
                for (int i = 0; i < blockWidth; i++)
                {
                    int at = (y + j) * width + x + i;
                    result[j * blockWidth + i] = UseFloatCells ? Texture2DTexels.Pixel32(m_Format, FloatCell(0, at)) : Texture2DTexels.Pixel32(m_Format, Cell(0, at));
                }
            return result;
        }

        /// <summary><see cref="GetPixels32Window"/>, also for a texture Apply made non-readable
        /// (the texels it keeps for the engine).</summary>
        internal Color32[] EngineTexels32Window(int x, int y, int blockWidth, int blockHeight)
        {
            if (m_IsReadable) return GetPixels32Window(x, y, blockWidth, blockHeight);
            CheckBlock(x, y, blockWidth, blockHeight, 0, "Texture2D.GetPixels32");
            var level = EnginePixels32();
            var result = new Color32[blockWidth * blockHeight];
            for (int j = 0; j < blockHeight; j++)
                Array.Copy(level, (y + j) * m_Width + x, result, j * blockWidth, blockWidth);
            return result;
        }

        public Color32[] GetPixels32() => GetPixels32(0);
        public Color32[] GetPixels32(int miplevel)
        {
            RequireReadable(true);
            CheckMip(miplevel, "Texture2D.GetPixels32");
            var result = new Color32[MipWidth(miplevel) * MipHeight(miplevel)];
            // BC6H texels read as bytes truncate their decoded floats (the Unity 6000.0.71f1
            // Editor, tests/projects/texturecompression new.BC6H.pixels*).
            bool bc6h = UseFloatCells && SourceBlocks && BlockFormats.Uncrunched(m_SourceFormat.Value) == TextureFormat.BC6H;
            for (int i = 0; i < result.Length; i++)
                result[i] = bc6h ? TruncatedBytes(FloatCell(miplevel, i))
                    : UseFloatCells ? Texture2DTexels.Pixel32(m_Format, FloatCell(miplevel, i)) : Texture2DTexels.Pixel32(m_Format, Cell(miplevel, i));
            return BlockPadded(result, miplevel);
        }

        static Color32 TruncatedBytes(Color c) => new Color32(
            (byte)Mathf.Clamp(c.r * 255f, 0f, 255f), (byte)Mathf.Clamp(c.g * 255f, 0f, 255f),
            (byte)Mathf.Clamp(c.b * 255f, 0f, 255f), (byte)Mathf.Clamp(c.a * 255f, 0f, 255f));

        public void SetPixels(Color[] colors) => SetPixels(colors, 0);
        public void SetPixels(Color[] colors, int miplevel)
        {
            RequireReadable();
            ThrowIfBlocks("Texture2D.SetPixels");
            CheckMip(miplevel, "Texture2D.SetPixels");
            SetPixels(0, 0, MipWidth(miplevel), MipHeight(miplevel), colors, miplevel);
        }
        public void SetPixels(int x, int y, int blockWidth, int blockHeight, Color[] colors) => SetPixels(x, y, blockWidth, blockHeight, colors, 0);
        public void SetPixels(int x, int y, int blockWidth, int blockHeight, Color[] colors, int miplevel)
        {
            RequireReadable();
            ThrowIfBlocks("Texture2D.SetPixels");
            CheckBlock(x, y, blockWidth, blockHeight, miplevel, "Texture2D.SetPixels");
            // A missing array has no data (tests/projects/apierrors `texture.set_pixels_null`).
            if (colors == null || colors.Length < (long)blockWidth * blockHeight) throw PixelDataTransfer.NotEnoughData("Texture2D.SetPixels", name);
            int width = MipWidth(miplevel);
            for (int j = 0; j < blockHeight; j++)
                for (int i = 0; i < blockWidth; i++) Write(miplevel, (y + j) * width + x + i, colors[j * blockWidth + i]);
            CpuTexelsChanged();
        }

        public void SetPixels32(Color32[] colors) => SetPixels32(colors, 0);
        public void SetPixels32(Color32[] colors, int miplevel)
        {
            RequireReadable(true);
            ThrowIfBlocks("Texture2D.SetPixels32");
            CheckMip(miplevel, "Texture2D.SetPixels32");
            SetPixels32(0, 0, MipWidth(miplevel), MipHeight(miplevel), colors, miplevel);
        }
        public void SetPixels32(int x, int y, int blockWidth, int blockHeight, Color32[] colors) => SetPixels32(x, y, blockWidth, blockHeight, colors, 0);
        public void SetPixels32(int x, int y, int blockWidth, int blockHeight, Color32[] colors, int miplevel)
        {
            RequireReadable(true);
            ThrowIfBlocks("Texture2D.SetPixels32");
            CheckBlock(x, y, blockWidth, blockHeight, miplevel, "Texture2D.SetPixels32");
            if (colors == null || colors.Length < (long)blockWidth * blockHeight) throw PixelDataTransfer.NotEnoughData("Texture2D.SetPixels32", name);
            int width = MipWidth(miplevel);
            for (int j = 0; j < blockHeight; j++)
                for (int i = 0; i < blockWidth; i++)
                {
                    var pixel = colors[j * blockWidth + i];
                    if (UseFloatCells && Texture2DTexels.SignedNorm(m_Format) && Compat.DeviceTextureReadback)
                        SetFloatCell(miplevel, (y + j) * width + x + i, Texture2DTexels.SignedNormCellFromByte(m_Format, pixel));
                    else
                        Write(miplevel, (y + j) * width + x + i, pixel);
                }
            CpuTexelsChanged();
        }

        int RawMipSize(int mip) => Texture2DTexels.Size(m_Format, MipWidth(mip), MipHeight(mip));
        int RawChainSize()
        {
            int bytes = 0;
            for (int mip = 0; mip < m_MipCount; mip++) bytes = checked(bytes + RawMipSize(mip));
            return bytes;
        }

        /// <summary>A level from bytes in the texture's format (into the store while it exists).</summary>
        void DecodeLevel(ReadOnlySpan<byte> data, int mip)
        {
            int size = RawMipSize(mip);
            if (CellStore)
            {
                CheckStoreWrite();
                data.Slice(0, size).CopyTo(new Span<byte>(m_Store, m_StoreOffsets[mip], size));
                return;
            }
            int n = TexelBytes;
            if (m_Hdr != null)
            {
                var pixels = FloatLevel(mip);
                if (Texture2DTexels.NormFloatStored(m_Format))
                {
                    for (int i = 0; i < pixels.Length; i++) pixels[i] = Texture2DTexels.DecodeFloatCell(m_Format, data.Slice(i * n, n));
                    return;
                }
                PixelFormats.DecodeFloat(m_Format, data.ToArray(), pixels);
                for (int i = 0; i < pixels.Length; i++)
                    for (int k = FloatChannels; k < 4; k++) pixels[i][k] = 1f;
            }
            else if (Texture2DTexels.Coded(m_Format))
            {
                Texture2DTexels.DecodeCells(m_Format, data, ByteLevel(mip));
            }
            else PixelFormats.Decode(m_Format, data.ToArray(), ByteLevel(mip));
        }

        /// <summary>A level as bytes in the texture's format.</summary>
        byte[] EncodeLevel(int mip)
        {
            CheckStoreRead();
            int size = RawMipSize(mip);
            if (CellStore) return new ReadOnlySpan<byte>(m_Store, m_StoreOffsets[mip], size).ToArray();
            int n = TexelBytes, texels = MipWidth(mip) * MipHeight(mip);
            if (m_Hdr != null && !Texture2DTexels.NormFloatStored(m_Format)) return PixelFormats.EncodeFloat(m_Format, FloatLevel(mip));
            if (m_Hdr == null && !Texture2DTexels.Coded(m_Format)) return PixelFormats.Encode(m_Format, ByteLevel(mip));
            var bytes = new byte[size];
            if (m_Hdr != null)
            {
                var level = FloatLevel(mip);
                for (int i = 0; i < texels; i++)
                    Texture2DTexels.EncodeFloatCell(m_Format, level[i], new Span<byte>(bytes, i * n, n));
            }
            else
            {
                Texture2DTexels.EncodeCells(m_Format, ByteLevel(mip).AsSpan(0, texels), bytes);
            }
            return bytes;
        }

        // The empty-input answers are Unity's own C# (Texture.cs): the array and pointer forms log
        // and return, the NativeArray form throws.
        const string NoRawData = "No texture data provided to LoadRawTextureData";

        public void LoadRawTextureData(byte[] data)
        {
            RequireReadable(pixels: !SourceBlocks, decodeRaw: false);
            if (data == null || data.Length == 0)
            {
                Debug.LogError(NoRawData, this);
                return;
            }
            LoadRawSpan(data);
        }

        void LoadRawSpan(ReadOnlySpan<byte> data)
        {
            if (SourceBlocks)
            {
                LoadBlocks(data);
                CpuTexelsChanged();
                return;
            }
            int chainSize = RawChainSize();
            // The Unity 6000.0.71f1 Editor's message (tests/projects/texturecompression load.short).
            if (data.Length < chainSize) throw new UnityException("LoadRawTextureData: not enough data provided (will result in overread).");
            if (m_Raw != null && m_Pixels == null && m_Hdr == null && !CellStore && m_Raw.Length >= chainSize)
            {
                data.Slice(0, chainSize).CopyTo(m_Raw);
                CpuTexelsChanged();
                return;
            }
            DecodeMipChain(data);
            CpuTexelsChanged();
        }

        void DecodeMipChain(ReadOnlySpan<byte> data)
        {
            if (!CellStore)
            {
                if (Texture2DTexels.FloatStored(m_Format))
                {
                    m_Hdr ??= new Color[m_Width * m_Height];
                    m_Pixels = null;
                }
                else m_Pixels ??= new Color32[m_Width * m_Height];
            }
            int at = 0;
            for (int mip = 0; mip < m_MipCount; mip++)
            {
                int size = RawMipSize(mip);
                if (size == 0 || at + size > data.Length)
                    throw new UnityException($"Texture '{name}' has incomplete pixel data for mip {mip}.");
                DecodeLevel(data.Slice(at, size), mip);
                at += size;
            }
        }
        /// <summary>The data's bytes as LoadRawTextureData(byte[]) takes them; an uncreated or empty
        /// array throws (the readable check first), as Unity's C# has it (matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/smallstubs raw.*).</summary>
        public unsafe void LoadRawTextureData<T>(Unity.Collections.NativeArray<T> data) where T : struct
        {
            RequireReadable(pixels: !SourceBlocks, decodeRaw: false);
            if (!data.IsCreated || data.Length == 0) throw new UnityException("No texture data provided to LoadRawTextureData");
            long byteLen = (long)data.Length * Unity.Collections.LowLevel.Unsafe.UnsafeUtility.SizeOf<T>();
            if (byteLen > int.MaxValue) throw new UnityException("LoadRawTextureData: data exceeds maximum supported size.");
            var span = new ReadOnlySpan<byte>(Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(data), (int)byteLen);
            LoadRawSpan(span);
        }

        public unsafe void LoadRawTextureData(IntPtr data, int size)
        {
            RequireReadable(pixels: !SourceBlocks, decodeRaw: false);
            if (data == IntPtr.Zero || size <= 0)
            {
                Debug.LogError(NoRawData, this);
                return;
            }
            LoadRawSpan(new ReadOnlySpan<byte>((void*)data, size));
        }
        const string PixelDataApi = "Texture2D.SetPixelData";

        public void SetPixelData<T>(T[] data, int mipLevel, int sourceDataStartIndex = 0)
        {
            PixelDataTransfer.CheckStart(sourceDataStartIndex);
            RequireReadable(pixels: !SourceBlocks, decodeRaw: false);
            int elementSize = PixelDataTransfer.ElementSize(data);
            SetPixelBytes(PixelDataTransfer.Level(data, sourceDataStartIndex, elementSize, PixelDataLevelBytes(mipLevel), PixelDataApi, name), mipLevel);
        }

        public void SetPixelData<T>(Unity.Collections.NativeArray<T> data, int mipLevel, int sourceDataStartIndex = 0) where T : struct
        {
            PixelDataTransfer.CheckStart(sourceDataStartIndex);
            RequireReadable(pixels: !SourceBlocks, decodeRaw: false);
            int elementSize = PixelDataTransfer.ElementSize(data);
            SetPixelBytes(PixelDataTransfer.Level(data, sourceDataStartIndex, elementSize, PixelDataLevelBytes(mipLevel), PixelDataApi, name), mipLevel);
        }

        /// <summary>The bytes SetPixelData writes to a level: its blocks for a compressed texture.</summary>
        int PixelDataLevelBytes(int mip)
        {
            if (!ValidMip(mip)) throw PixelDataTransfer.InvalidMip(PixelDataApi, name);
            return SourceBlocks ? SourceLevelSize(mip) : RawMipSize(mip);
        }

        /// <summary>SetPixelData's bytes for one level, in the texture's format.</summary>
        void SetPixelBytes(ReadOnlySpan<byte> bytes, int mipLevel)
        {
            if (SourceBlocks) SetBlockLevel(bytes, mipLevel);
            else if (m_Raw != null && m_Pixels == null && m_Hdr == null && !CellStore)
            {
                int offset = RawMipOffset(mipLevel);
                int size = RawMipSize(mipLevel);
                if (offset + size <= m_Raw.Length)
                    bytes.Slice(0, size).CopyTo(m_Raw.AsSpan(offset, size));
                else
                {
                    DecodeRaw();
                    DecodeLevel(bytes, mipLevel);
                }
            }
            else DecodeLevel(bytes, mipLevel);
            CpuTexelsChanged();
        }
        public byte[] GetRawTextureData()
        {
            // The blocks of a compressed texture, readable or not (the Unity 6000.0.71f1 Editor
            // answers an unreadable compressed import's too: tests/projects/texturecompression
            // SmoothUnreadable.raw).
            if (SourceCrunch) return CrunchArchive().ToArray();
            if (SourceBlocks)
            {
                var blocks = CurrentBlocks();
                if (blocks != null) return (byte[])blocks.Clone();
            }
            if (m_SourceRaw != null) return (byte[])m_SourceRaw.Clone();
            if (!m_IsReadable && KeepUnreadableCpuCopy)
            {
                if (m_UnreadableRaw != null) return (byte[])m_UnreadableRaw.Clone();
                if (m_AssetGuid != null)
                {
                    FetchImportedPixels();
                    if (m_Pixels != null || m_Hdr != null)
                    {
                        var encoded = EncodeMipChain();
                        m_UnreadableRaw = encoded;
                        DropIfNotReadable();
                        return (byte[])encoded.Clone();
                    }
                }
            }
            RequireReadable(decodeRaw: false);
            if (m_Raw != null && m_Pixels == null && m_Hdr == null && !CellStore && m_Raw.Length >= RawChainSize())
                return m_Raw.Length == RawChainSize() ? (byte[])m_Raw.Clone() : m_Raw.AsSpan(0, RawChainSize()).ToArray();
            return EncodeMipChain();
        }

        byte[] EncodeMipChain()
        {
            if (m_Width <= 0 || m_Height <= 0) return Array.Empty<byte>();
            if (m_Store != null)
            {
                CheckStoreRead();
                return (byte[])m_Store.Clone();
            }
            if (m_Raw != null && m_Pixels == null && m_Hdr == null)
            {
                if (m_Raw.Length >= RawChainSize())
                    return m_Raw.Length == RawChainSize() ? (byte[])m_Raw.Clone() : m_Raw.AsSpan(0, RawChainSize()).ToArray();
                DecodeRaw();
            }
            if (m_MipCount == 1) return EncodeLevel(0);
            var data = new byte[RawChainSize()];
            int at = 0;
            for (int mip = 0; mip < m_MipCount; mip++)
            {
                var bytes = EncodeLevel(mip);
                bytes.CopyTo(data, at);
                at += bytes.Length;
            }
            return data;
        }

        /// <summary>Unity generates each level by bilinearly sampling the previous one at the new
        /// texel centers. Byte results truncate after each axis, including NPOT dimensions
        /// (resources mips probe).</summary>
        void GenerateMipChain()
        {
            for (int mip = 1; mip < m_MipCount; mip++)
            {
                int w = MipWidth(mip), h = MipHeight(mip);
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        var c = Bilinear((x + 0.5f) / w, (y + 0.5f) / h, mip - 1, true);
                        if (UseFloatCells) Write(mip, y * w + x, c);
                        else
                        {
                            int sw = MipWidth(mip - 1), sh = MipHeight(mip - 1);
                            float sx = (x + 0.5f) * sw / w - 0.5f, sy = (y + 0.5f) * sh / h - 0.5f;
                            int ix = (int)Math.Floor(sx), iy = (int)Math.Floor(sy);
                            float fx = sx - ix, fy = sy - iy;
                            var a = Cell(mip - 1, Math.Clamp(iy, 0, sh - 1) * sw + Math.Clamp(ix, 0, sw - 1));
                            var b = Cell(mip - 1, Math.Clamp(iy, 0, sh - 1) * sw + Math.Clamp(ix + 1, 0, sw - 1));
                            var d = Cell(mip - 1, Math.Clamp(iy + 1, 0, sh - 1) * sw + Math.Clamp(ix, 0, sw - 1));
                            var e = Cell(mip - 1, Math.Clamp(iy + 1, 0, sh - 1) * sw + Math.Clamp(ix + 1, 0, sw - 1));
                            byte Filter(byte av, byte bv, byte dv, byte ev)
                            {
                                int top = (int)Math.Floor(av + (bv - av) * fx);
                                int bottom = (int)Math.Floor(dv + (ev - dv) * fx);
                                return (byte)Math.Clamp((int)Math.Floor(top + (bottom - top) * fy), 0, 255);
                            }
                            SetCell(mip, y * w + x, Texture2DTexels.Canonical(m_Format, new Color32(Filter(a.r, b.r, d.r, e.r), Filter(a.g, b.g, d.g, e.g),
                                Filter(a.b, b.b, d.b, e.b), Filter(a.a, b.a, d.a, e.a))));
                        }
                    }
            }
        }

        Color32[] UploadByteChain()
        {
            if (m_MipCount == 1 && !CellStore) return m_Pixels;
            int count = 0;
            for (int mip = 0; mip < m_MipCount; mip++) count += MipWidth(mip) * MipHeight(mip);
            var result = new Color32[count];
            int at = 0;
            for (int mip = 0; mip < m_MipCount; mip++)
            {
                int n = MipWidth(mip) * MipHeight(mip);
                if (CellStore)
                    for (int i = 0; i < n; i++) result[at + i] = Cell(mip, i);
                else ByteLevel(mip).CopyTo(result, at);
                at += n;
            }
            return result;
        }

        Color[] UploadHdrChain()
        {
            if (m_MipCount == 1 && !CellStore && FloatChannels >= 3) return m_Hdr;
            int count = 0;
            for (int mip = 0; mip < m_MipCount; mip++) count += MipWidth(mip) * MipHeight(mip);
            var result = new Color[count];
            int at = 0;
            for (int mip = 0; mip < m_MipCount; mip++)
                for (int i = 0, n = MipWidth(mip) * MipHeight(mip); i < n; i++)
                {
                    var c = FloatCell(mip, i);
                    // CPU reads fill missing channels with one; the GPU fills RGB with zero.
                    for (int k = FloatChannels; k < 3; k++) c[k] = 0f;
                    result[at++] = c;
                }
            return result;
        }
    }
}
