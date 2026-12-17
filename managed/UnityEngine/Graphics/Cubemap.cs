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
    /// <summary>A cube texture: six square faces, each with its mip chain. Script-made cubemaps
    /// keep their pixels (RGBA, floats for HDR formats) and upload on Apply; built-in ones load
    /// straight to the renderer.</summary>
    [global::UnityEngine.@ExcludeFromPresetAttribute] [ClassId(89)]
    public sealed partial class Cubemap : Texture
    {
        sealed class CubemapState : Unbound.Runtime.ISharedAssetState
        {
            internal TextureFormat m_Format = TextureFormat.RGBA32;
            internal int m_MipCount = 1;
            internal bool m_Readable = true;
            internal byte[] m_SerializedData;
            internal bool m_Linear;
            internal Color[][][] m_Pixels;
            internal Color[][][] m_UnreadablePixels;
            internal int m_UsageMode;
            internal bool m_UsageSrgb;
            internal string m_AssetGuid;
            internal string m_ImportedFrom;
            internal TextureFormat? m_SourceFormat;
            internal byte[] m_SourceRaw;
            internal string m_SourceGuid;
            internal GCHandle m_SourceRawPin;
            internal AtomicSafetyHandle m_SourceRawSafety;
            internal byte[] m_Store;
            internal int[] m_StoreOffsets;
            internal GCHandle m_StorePin;
            internal AtomicSafetyHandle m_StoreSafety;
            internal int m_RequestedMipmapLevel;
            internal bool m_LoadAllMips;
        }
        readonly CubemapState m_State = new CubemapState();

        TextureFormat m_Format { get => m_State.m_Format; set => m_State.m_Format = value; }
        int m_MipCount { get => m_State.m_MipCount; set => m_State.m_MipCount = value; }
        bool m_Readable { get => m_State.m_Readable; set => m_State.m_Readable = value; }
        /// <summary>A serialized cubemap's RGBA32 faces' first levels, one after the other, kept for
        /// the engine's own reading (<see cref="EngineFaces"/>).</summary>
        byte[] m_SerializedData { get => m_State.m_SerializedData; set => m_State.m_SerializedData = value; }

        /// <summary>The six faces' first levels of RGBA32 data holding each face's mip chain in turn;
        /// null when the data is shorter.</summary>
        static byte[] FirstLevels(byte[] data, int size, int mips)
        {
            int level = size * size * 4, chain = 0;
            for (int mip = 0; mip < mips; mip++) chain += Math.Max(1, size >> mip) * Math.Max(1, size >> mip) * 4;
            if (data.Length < chain * 6) return null;
            var first = new byte[level * 6];
            for (int f = 0; f < 6; f++) Buffer.BlockCopy(data, f * chain, first, f * level, level);
            return first;
        }
        internal bool m_Linear { get => m_State.m_Linear; set => m_State.m_Linear = value; }
        /// <summary>Per face, per mip level: the pixels (readable cubemaps).</summary>
        Color[][][] m_Pixels { get => m_State.m_Pixels; set => m_State.m_Pixels = value; }
        /// <summary>How its HDR radiance is stored as bytes (<see cref="HdrDecode"/>; 5 RGBM, 7
        /// double LDR, 0 none) and whether that data is sRGB.</summary>
        internal int m_UsageMode
        {
            get => m_State.m_UsageMode;
            set
            {
                if (m_State.m_UsageMode != value)
                {
                    m_State.m_UsageMode = value;
                    s_SyncEpoch++;
                }
            }
        }
        internal bool m_UsageSrgb
        {
            get => m_State.m_UsageSrgb;
            set
            {
                if (m_State.m_UsageSrgb != value)
                {
                    m_State.m_UsageSrgb = value;
                    s_SyncEpoch++;
                }
            }
        }
        /// <summary>An imported cubemap whose faces the importer gives on first access (an unreadable
        /// one's on its first clone).</summary>
        string m_AssetGuid { get => m_State.m_AssetGuid; set => m_State.m_AssetGuid = value; }
        internal string m_ImportedFrom { get => m_State.m_ImportedFrom; set => m_State.m_ImportedFrom = value; }

        public Cubemap(int width, TextureFormat textureFormat, bool mipChain) : this(width, textureFormat, mipChain ? -1 : 1, false) { }
        public Cubemap(int width, TextureFormat textureFormat, bool mipChain, bool createUninitialized) : this(width, textureFormat, mipChain ? -1 : 1, createUninitialized) { }
        public Cubemap(int width, TextureFormat format, int mipCount) : this(width, format, mipCount, false) { }

        public Cubemap(int width, TextureFormat format, int mipCount, bool createUninitialized)
        {
            Initialize(width, format, mipCount, linear: true);
            RecordInitialAstcMemory(format, createUninitialized);
        }

        void Initialize(int width, TextureFormat format, int mipCount, bool linear)
        {
            if (width <= 0) throw new ArgumentException("Cubemap width must be positive.", nameof(width));
            m_Width = m_Height = width;
            m_Format = format;
            m_MipCount = mipCount < 0 ? FullMipCount(width) : Math.Max(1, Math.Min(mipCount, FullMipCount(width)));
            m_Linear = linear;
            Allocate();
        }

        public Cubemap(int width, GraphicsFormat format, TextureCreationFlags flags) : this(width, format, flags, (flags & TextureCreationFlags.MipChain) != 0 ? -1 : 1) { }

        public Cubemap(int width, GraphicsFormat format, TextureCreationFlags flags, int mipCount)
            => Initialize(width, GraphicsFormatUtility.StoredTextureFormat(format), mipCount,
                !GraphicsFormatUtility.IsSRGBFormat(format));

        public Cubemap(int width, DefaultFormat format, TextureCreationFlags flags) : this(width, SystemInfo.GetGraphicsFormat(format), flags) { }
        public Cubemap(int width, DefaultFormat format, TextureCreationFlags flags, int mipCount) : this(width, SystemInfo.GetGraphicsFormat(format), flags, mipCount) { }

        public static Cubemap CreateExternalTexture(int width, TextureFormat format, bool mipmap, IntPtr nativeTex)
        {
            if (nativeTex == IntPtr.Zero) throw new ArgumentException("nativeTex can not be null");
            if (width <= 0) throw new ArgumentException("Cubemap width must be positive.", nameof(width));
            var texture = new Cubemap { m_Width = width, m_Height = width, m_Format = format,
                m_MipCount = mipmap ? FullMipCount(width) : 1, m_Linear = true };
            texture.UpdateExternalTexture(nativeTex);
            return texture;
        }

        public void UpdateExternalTexture(IntPtr nativeTexture) => BindExternalTexture(nativeTexture, m_Format, m_Linear);

        Cubemap() { }

        static int FullMipCount(int width) => 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)Math.Max(1, width));

        void Allocate()
        {
            m_Pixels = new Color[6][][];
            for (int f = 0; f < 6; f++)
            {
                m_Pixels[f] = new Color[m_MipCount][];
                for (int m = 0; m < m_MipCount; m++)
                {
                    int s = Math.Max(1, m_Width >> m);
                    // A new cubemap starts gray (205 in every channel, measured).
                    var pixels = m_Pixels[f][m] = new Color[s * s];
                    Array.Fill(pixels, new Color(205f / 255f, 205f / 255f, 205f / 255f, 205f / 255f));
                }
            }
        }

        /// <summary>The block format a compressed import is stored in, which it reports; its pixels
        /// (<see cref="m_Format"/>) are what the blocks decode to.</summary>
        internal TextureFormat? m_SourceFormat { get => m_State.m_SourceFormat; set => m_State.m_SourceFormat = value; }

        public TextureFormat format => m_SourceFormat ?? m_Format;

        /// <summary>The import's blocks once views of them were handed out (or a clone's copy):
        /// each face's mip chain in turn, rows top-down as the faces' texels.</summary>
        byte[] m_SourceRaw { get => m_State.m_SourceRaw; set => m_State.m_SourceRaw = value; }
        /// <summary>The import the blocks are read from (kept after the pixels are fetched).</summary>
        string m_SourceGuid { get => m_State.m_SourceGuid; set => m_State.m_SourceGuid = value; }
        GCHandle m_SourceRawPin { get => m_State.m_SourceRawPin; set => m_State.m_SourceRawPin = value; }
        AtomicSafetyHandle m_SourceRawSafety { get => m_State.m_SourceRawSafety; set => m_State.m_SourceRawSafety = value; }
        public override bool isReadable => m_Readable;
        internal override int MipmapCount() => m_MipCount;
        public override TextureDimension dimension { get => TextureDimension.Cube; set => throw new NotImplementedException(); }
        internal override GraphicsFormat GraphicsFormatOf() => GraphicsFormatUtility.GetGraphicsFormat(format, !m_Linear && QualitySettings.activeColorSpace == ColorSpace.Linear);

        /// <summary>The graphics format of the pixels (a compressed import's decoded ones).</summary>
        internal GraphicsFormat PixelGraphicsFormat => GraphicsFormatUtility.GetGraphicsFormat(m_Format, !m_Linear && QualitySettings.activeColorSpace == ColorSpace.Linear);
        internal bool isPreProcessed => false;
        public bool streamingMipmaps { get { Stubs.Ignored("Cubemap.streamingMipmaps", "is not read from the import settings: texture streaming is not simulated"); return false; } }
        public int streamingMipmapsPriority { get { Stubs.Ignored("Cubemap.streamingMipmapsPriority", "is not read from the import settings: texture streaming is not simulated"); return 0; } }
        public int requestedMipmapLevel { get => m_State.m_RequestedMipmapLevel; set => m_State.m_RequestedMipmapLevel = value; }
        internal bool loadAllMips { get => m_State.m_LoadAllMips; set => m_State.m_LoadAllMips = value; }
        public int desiredMipmapLevel { get { Stubs.Ignored("Cubemap.desiredMipmapLevel", "is not simulated: every mip of every texture is loaded"); return 0; } }
        public int loadingMipmapLevel { get { Stubs.Ignored("Cubemap.loadingMipmapLevel", "is not simulated: every mip of every texture is loaded"); return 0; } }
        public int loadedMipmapLevel { get { Stubs.Ignored("Cubemap.loadedMipmapLevel", "is not simulated: every mip of every texture is loaded"); return 0; } }

        public void ClearRequestedMipmapLevel() => requestedMipmapLevel = 0;
        public bool IsRequestedMipmapLevelLoaded()
        {
            Stubs.Ignored("Cubemap.IsRequestedMipmapLevelLoaded", "is not simulated: every mip of every texture is loaded");
            return true;
        }

        /// <summary>The faces of an imported readable cubemap from the importer: bytes read as
        /// b × (1 / 255), as array and volume textures, and each face's rows top row first (the
        /// importer keeps them bottom-up for the renderer); tests/projects/texturearrays.</summary>
        void FetchImported()
        {
            var pixels = new Color[6][][];
            try
            {
                for (int f = 0; f < 6; f++)
                {
                    pixels[f] = new Color[m_MipCount][];
                    for (int mip = 0; mip < m_MipCount; mip++)
                    {
                        var json = Native.Call("texture-pixels", $"{{\"guid\":\"{JsonEncodedText.Encode(m_AssetGuid ?? string.Empty)}\",\"mip\":{mip},\"layer\":{f}}}");
                        using var doc = JsonDocument.Parse(json);
                        var root = doc.RootElement;
                        var bytes = Convert.FromBase64String(root.GetProperty("rgba").GetString());
                        int s = Math.Max(1, m_Width >> mip);
                        var level = pixels[f][mip] = new Color[s * s];
                        int stride = bytes.Length / s;
                        var flipped = new byte[bytes.Length];
                        for (int y = 0; y < s; y++) Buffer.BlockCopy(bytes, (s - 1 - y) * stride, flipped, y * stride, stride);
                        bytes = flipped;
                        if (root.TryGetProperty("format", out var format) && format.GetInt32() == 2)
                        {
                            PixelFormats.DecodeFloat(TextureFormat.RGBAFloat, bytes, level);
                            for (int i = 0; i < level.Length; i++) level[i] = PixelFormats.QuantizeFloat(m_Format, level[i]);
                        }
                        else
                        {
                            const float scale = 1f / 255f;
                            for (int i = 0; i < level.Length; i++)
                                level[i] = new Color(bytes[i * 4] * scale, bytes[i * 4 + 1] * scale, bytes[i * 4 + 2] * scale, bytes[i * 4 + 3] * scale);
                        }
                    }
                }
                m_Pixels = pixels;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: reading the pixels of {name}: {e.Message}");
            }
            m_AssetGuid = null;
        }

        /// <summary>A face's level, current with the pixel data store while one exists.</summary>
        Color[] Level(CubemapFace face, int mip, string api, [System.Runtime.CompilerServices.CallerMemberName] string caller = null)
        {
            var level = CheckedLevel(face, mip, api, caller);
            if (m_Store != null) DecodeStored((int)face, mip, level);
            return level;
        }

        /// <summary>A face's level after the pixel APIs' checks (an undefined face or level fails
        /// with <paramref name="api"/>'s text).</summary>
        Color[] CheckedLevel(CubemapFace face, int mip, string api, [System.Runtime.CompilerServices.CallerMemberName] string caller = null)
        {
            RequireCpuPixels(caller);
            if (!PixelDataTransfer.ValidFace(face)) throw PixelDataTransfer.InvalidFace(api, name);
            if (!ValidMip(mip)) throw PixelDataTransfer.InvalidMip(api, name);
            return m_Pixels[(int)face][mip];
        }

        bool ValidMip(int mip) => mip >= 0 && mip < m_MipCount;

        void RequireCpuPixels(string caller)
        {
            CheckExternalCpu(caller, "Cubemap");
            CheckStoreRead();
            if (m_Readable && m_Pixels == null && m_AssetGuid != null) FetchImported();
            if (!m_Readable || m_Pixels == null) throw LayeredTextures.NoMemoryAccess(name);
        }

        /// <summary>GetPixel's and SetPixel's checks: an undefined face or level is logged and the
        /// access does nothing (tests/projects/apierrors `texture.cubemap.*_pixel_bad_*`).</summary>
        bool TexelAccess(CubemapFace face, int mip, string api, [System.Runtime.CompilerServices.CallerMemberName] string caller = null)
        {
            RequireCpuPixels(caller);
            return PixelDataTransfer.TexelAccess(PixelDataTransfer.ValidFace(face), api, "image", 5)
                && PixelDataTransfer.TexelAccess(ValidMip(mip), api, "mip", m_MipCount - 1);
        }

        public void SetPixel(CubemapFace face, int x, int y, Color color) => SetPixel(face, x, y, color, 0);

        public void SetPixel(CubemapFace face, int x, int y, Color color, int mip)
        {
            CheckStoreWrite();
            if (!TexelAccess(face, mip, "SetPixel")) return;
            var level = m_Pixels[(int)face][mip];
            // A compressed cube keeps its texels and logs its format's linear graphics format,
            // whatever the colour space (the Unity 6000.0.71f1 Editor, tests/projects/
            // cubeblocks write.*.setpixel: DXT1 97, ETC2_RGB 120 for sRGB data too).
            if (m_SourceFormat is TextureFormat blocks)
            {
                Debug.LogError($"Unsupported GraphicsFormat({(int)GraphicsFormatUtility.GetGraphicsFormat(blocks, false)}) for SetPixel operations.");
                return;
            }
            int s = Math.Max(1, m_Width >> mip);
            if (x < 0 || y < 0 || x >= s || y >= s) return;
            var c = level[y * s + x] = PixelFormats.QuantizeFloat(m_Format, color);
            if (m_Store != null) EncodeStored(c, StoreTexel((int)face, mip, y * s + x));
        }

        public Color GetPixel(CubemapFace face, int x, int y) => GetPixel(face, x, y, 0);

        public Color GetPixel(CubemapFace face, int x, int y, int mip)
        {
            if (!TexelAccess(face, mip, "GetPixel")) return Color.white;
            var level = m_Pixels[(int)face][mip];
            int s = Math.Max(1, m_Width >> mip);
            x = Mathf.Clamp(x, 0, s - 1);
            y = Mathf.Clamp(y, 0, s - 1);
            if (ReadsBlocks(out var blocks)) return BlockTexel(blocks, (int)face, mip, x, y);
            return m_Store != null ? DecodeStored(StoreTexel((int)face, mip, y * s + x)) : level[y * s + x];
        }

        public Color[] GetPixels(CubemapFace face) => GetPixels(face, 0);
        public Color[] GetPixels(CubemapFace face, int miplevel)
        {
            if (!m_Readable && Compat.AssetCloneResourcesMeasured)
                throw new ArgumentException($"Cubemap.GetPixels: texture data is either not readable, corrupted or does not exist. (Texture '{name}')");
            var level = (Color[])Level(face, miplevel, "Cubemap.GetPixels").Clone();
            if (ReadsBlocks(out var blocks))
            {
                int s = Math.Max(1, m_Width >> miplevel);
                for (int i = 0; i < level.Length; i++) level[i] = BlockTexel(blocks, (int)face, miplevel, i % s, i / s);
            }
            return level;
        }

        public void SetPixels(Color[] colors, CubemapFace face) => SetPixels(colors, face, 0);

        public void SetPixels(Color[] colors, CubemapFace face, int miplevel)
        {
            CheckStoreWrite();
            var level = CheckedLevel(face, miplevel, "Cubemap.SetPixels");
            if (m_SourceFormat != null) throw new ArgumentException($"Cubemap.SetPixels: texture uses an unsupported format. (Texture '{name}')");
            // No array has no data; a longer one is written from its start (tests/projects/apierrors
            // `texture.cubemap.set_pixels_*`).
            if (colors == null || colors.Length < level.Length) throw PixelDataTransfer.NotEnoughData("Cubemap.SetPixels", name);
            for (int i = 0; i < level.Length; i++) level[i] = PixelFormats.QuantizeFloat(m_Format, colors[i]);
            if (m_Store != null)
                for (int i = 0; i < level.Length; i++) EncodeStored(level[i], StoreTexel((int)face, miplevel, i));
        }

        /// <summary>Once a script asks for <see cref="GetPixelData{T}"/>: the six faces in the
        /// cubemap's format, each with its mip chain in turn, rows as <c>GetPixels</c> returns them
        /// (tests/projects/texturearrays CubeStrip*.raw). It is then the cubemap's pixels: readers and
        /// writers go through it, until the cubemap loses its CPU copy.</summary>
        byte[] m_Store { get => m_State.m_Store; set => m_State.m_Store = value; }
        int[] m_StoreOffsets { get => m_State.m_StoreOffsets; set => m_State.m_StoreOffsets = value; }
        GCHandle m_StorePin { get => m_State.m_StorePin; set => m_State.m_StorePin = value; }
        AtomicSafetyHandle m_StoreSafety { get => m_State.m_StoreSafety; set => m_State.m_StoreSafety = value; }

        void CheckStoreRead() { if (m_Store != null) AtomicSafetyHandle.CheckReadAndThrow(m_StoreSafety); }
        void CheckStoreWrite() { if (m_Store != null) AtomicSafetyHandle.CheckWriteAndThrow(m_StoreSafety); }

        int TexelBytes => PixelFormats.Size(m_Format, 1, 1);
        int LevelBytes(int mip) => PixelFormats.Size(m_Format, Math.Max(1, m_Width >> mip), Math.Max(1, m_Width >> mip));
        Span<byte> StoreTexel(int face, int mip, int i) => new Span<byte>(m_Store, m_StoreOffsets[face * m_MipCount + mip] + i * TexelBytes, TexelBytes);

        /// <summary>The stored bytes of a face's mip level (no copy, as in Unity); a compressed
        /// import's are its blocks, top row first (tests/projects/cubeblocks bytes.*,
        /// write.*.view*).</summary>
        public unsafe NativeArray<T> GetPixelData<T>(int mipLevel, CubemapFace face) where T : struct
        {
            RequireCpuPixels(nameof(GetPixelData));
            if (!ValidMip(mipLevel)) throw PixelDataTransfer.MipRange(mipLevel, m_MipCount);
            if (!PixelDataTransfer.ValidFace(face)) throw PixelDataTransfer.FaceRange(face, array: false);
            if (m_SourceFormat is TextureFormat blocks) return BlockData<T>(blocks, mipLevel, face);
            EnsureStore();
            int size = UnsafeUtility.SizeOf<T>();
            var array = NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<T>(
                (byte*)m_StorePin.AddrOfPinnedObject() + m_StoreOffsets[(int)face * m_MipCount + mipLevel], LevelBytes(mipLevel) / size, Allocator.None);
            NativeArrayUnsafeUtility.SetAtomicSafetyHandle(ref array, m_StoreSafety);
            return array;
        }

        const string PixelDataApi = "Cubemap.SetPixelData";

        public void SetPixelData<T>(T[] data, int mipLevel, CubemapFace face, int sourceDataStartIndex = 0)
        {
            PixelDataTransfer.CheckStart(sourceDataStartIndex);
            RequireCpuPixels(nameof(SetPixelData));
            int elementSize = PixelDataTransfer.ElementSize(data);
            int bytes = PixelDataLevelBytes(face, mipLevel);
            WritePixelData(PixelDataTransfer.Level(data, sourceDataStartIndex, elementSize, bytes, PixelDataApi, name), face, mipLevel);
        }

        public void SetPixelData<T>(NativeArray<T> data, int mipLevel, CubemapFace face, int sourceDataStartIndex = 0) where T : struct
        {
            PixelDataTransfer.CheckStart(sourceDataStartIndex);
            RequireCpuPixels(nameof(SetPixelData));
            int elementSize = PixelDataTransfer.ElementSize(data);
            int bytes = PixelDataLevelBytes(face, mipLevel);
            WritePixelData(PixelDataTransfer.Level(data, sourceDataStartIndex, elementSize, bytes, PixelDataApi, name), face, mipLevel);
        }

        /// <summary>SetPixelData's face and level checks (the face first, as the layered textures'),
        /// and the level's size in bytes: a compressed cube's blocks, otherwise its texels.</summary>
        int PixelDataLevelBytes(CubemapFace face, int mip)
        {
            if (!PixelDataTransfer.ValidFace(face)) throw PixelDataTransfer.InvalidArgument(PixelDataApi, name);
            if (!ValidMip(mip)) throw PixelDataTransfer.InvalidMip(PixelDataApi, name);
            if (m_SourceFormat is TextureFormat blocks) return BlockLevelSize(blocks, mip);
            if (TexelBytes == 0) throw new UnityException($"Unbound: Cubemap.SetPixelData of a {m_Format} cubemap is not supported.");
            return LevelBytes(mip);
        }

        /// <summary>A face level's bytes into the cubemap's pixel data (its held blocks when compressed),
        /// which its readers then read.</summary>
        void WritePixelData(ReadOnlySpan<byte> bytes, CubemapFace face, int mip)
        {
            CheckStoreWrite();
            if (m_SourceFormat is TextureFormat blocks)
            {
                m_SourceRaw ??= FetchBlocks();
                bytes.CopyTo(new Span<byte>(m_SourceRaw, BlockLevelOffset(blocks, (int)face, mip), bytes.Length));
                return;
            }
            EnsureStore();
            bytes.CopyTo(new Span<byte>(m_Store, m_StoreOffsets[(int)face * m_MipCount + mip], bytes.Length));
        }

        /// <summary>The pixel data store, made from the faces' texels at first use.</summary>
        void EnsureStore()
        {
            if (m_Store == null)
            {
                if (TexelBytes == 0) throw new UnityException($"Unbound: the pixel data of a {m_Format} cubemap is not supported.");
                var offsets = new int[6 * m_MipCount + 1];
                for (int i = 0; i < 6 * m_MipCount; i++) offsets[i + 1] = checked(offsets[i] + LevelBytes(i % m_MipCount));
                m_Store = new byte[offsets[^1]];
                m_StoreOffsets = offsets;
                for (int f = 0; f < 6; f++)
                    for (int m = 0; m < m_MipCount; m++)
                    {
                        var level = m_Pixels[f][m];
                        for (int i = 0; i < level.Length; i++) EncodeStored(level[i], StoreTexel(f, m, i));
                    }
                m_StorePin = GCHandle.Alloc(m_Store, GCHandleType.Pinned);
                m_StoreSafety = AtomicSafetyHandle.Create();
            }
        }

        unsafe NativeArray<T> BlockData<T>(TextureFormat blocks, int mipLevel, CubemapFace face) where T : struct
        {
            m_SourceRaw ??= FetchBlocks();
            if (!m_SourceRawPin.IsAllocated)
            {
                m_SourceRawPin = GCHandle.Alloc(m_SourceRaw, GCHandleType.Pinned);
                m_SourceRawSafety = AtomicSafetyHandle.Create();
            }
            int offset = BlockLevelOffset(blocks, (int)face, mipLevel), length = BlockLevelSize(blocks, mipLevel);
            var array = NativeArrayUnsafeUtility.ConvertExistingDataToNativeArray<T>(
                (byte*)m_SourceRawPin.AddrOfPinnedObject() + offset, length / UnsafeUtility.SizeOf<T>(), Allocator.None);
            NativeArrayUnsafeUtility.SetAtomicSafetyHandle(ref array, m_SourceRawSafety);
            return array;
        }

        /// <summary>The import's blocks: each face's mip chain in turn, rows top-down.</summary>
        byte[] FetchBlocks()
        {
            var json = Native.Call("texture-raw", $"{{\"guid\":\"{JsonEncodedText.Encode(m_SourceGuid ?? string.Empty)}\"}}");
            using var doc = JsonDocument.Parse(json);
            var raw = Convert.FromBase64String(doc.RootElement.GetProperty("raw").GetString());
            if (m_SourceFormat is TextureFormat blocks && raw.Length < BlockLevelOffset(blocks, 6, 0))
                throw new UnityException($"Unbound: the blocks of cubemap '{name}' are shorter than its faces' mip chains.");
            return raw;
        }

        int BlockLevelSize(TextureFormat blocks, int mip) => BlockFormats.LevelSize(blocks, Math.Max(1, m_Width >> mip), Math.Max(1, m_Width >> mip));

        int BlockLevelOffset(TextureFormat blocks, int face, int mip)
        {
            int offset = 0;
            for (int i = 0; i < face * m_MipCount + mip; i++) offset += BlockLevelSize(blocks, i % m_MipCount);
            return offset;
        }

        /// <summary>Whether a compressed cube's texels are read from its held blocks (views of them
        /// were handed out, or a clone copied them), as written through the views before or after
        /// Apply (the Unity 6000.0.71f1 Editor, tests/projects/cubeblocks write.*.view*).</summary>
        bool ReadsBlocks(out TextureFormat blocks)
        {
            blocks = m_SourceFormat ?? default;
            return m_SourceRaw != null && m_SourceFormat != null;
        }

        /// <summary>Texel (x, y) of a face's level (top row 0) decoded from its block.</summary>
        Color BlockTexel(TextureFormat blocks, int face, int mip, int x, int y)
        {
            var level = new ReadOnlySpan<byte>(m_SourceRaw, BlockLevelOffset(blocks, face, mip), BlockLevelSize(blocks, mip));
            Color c = BlockFormats.Texel(blocks, level, Math.Max(1, m_Width >> mip), x, y, out var pixel, out var texel) ? pixel : (Color)texel;
            return PixelFormats.QuantizeFloat(m_Format, c);
        }

        /// <summary>Uploads the held blocks (the renderer's packet of the format, or the texels
        /// they decode to where it takes no such blocks).</summary>
        void UploadBlocks(TextureFormat blocks) =>
            UploadStorage(BlockFormats.GpuData(blocks, m_Linear, m_SourceRaw, 6, m_MipCount, m_Width, m_Width, out int code), code);

        /// <summary>A stored texel: a byte b reads b × (1 / 255), as the cubemap's faces do.</summary>
        Color DecodeStored(ReadOnlySpan<byte> texel)
        {
            if (IsHdr)
                return PixelFormats.QuantizeFloat(m_Format, PixelFormats.DecodeFloatTexel(m_Format, texel));
            var c = Texture2DTexels.DecodeCell(m_Format, texel);
            const float scale = 1f / 255f;
            return new Color(c.r * scale, c.g * scale, c.b * scale, c.a * scale);
        }

        void DecodeStored(int face, int mip, Color[] level)
        {
            for (int i = 0; i < level.Length; i++) level[i] = DecodeStored(StoreTexel(face, mip, i));
        }

        /// <summary>A texel into the store; a byte half way between two values rounds upward.</summary>
        void EncodeStored(Color c, Span<byte> texel)
        {
            static byte Channel(float v) => (byte)Math.Floor(Mathf.Clamp01(v) * 255f + 0.5f);
            if (IsHdr) PixelFormats.EncodeFloatTexel(m_Format, c, texel);
            else Texture2DTexels.EncodeCell(m_Format, new Color32(Channel(c.r), Channel(c.g), Channel(c.b), Channel(c.a)), texel);
        }

        void ReleaseStore()
        {
            TexturePixelStore.Release(ref m_State.m_StoreSafety, ref m_State.m_StorePin);
            m_Store = null;
            m_StoreOffsets = null;
        }

        public void SmoothEdges() => Stubs.Ignored("Cubemap.SmoothEdges", "is not done: the faces' seams are left as they are");
        public void SmoothEdges(int smoothRegionWidthInPixels) => Stubs.Ignored("Cubemap.SmoothEdges", "is not done: the faces' seams are left as they are");

        public void Apply() => Apply(true, false);
        public void Apply(bool updateMipmaps) => Apply(updateMipmaps, false);

        public void Apply(bool updateMipmaps, bool makeNoLongerReadable)
        {
            if (updateMipmaps) CheckStoreWrite(); else CheckStoreRead();
            if (!m_Readable) throw new UnityException($"Texture '{name}' is not readable.");
            if (m_Pixels == null && m_AssetGuid != null) FetchImported();
            if (m_Pixels == null) throw new UnityException($"Texture '{name}' is not readable.");
            if (m_SourceFormat is not TextureFormat blocks) ApplyPixels(updateMipmaps);
            else
            {
                // A compressed cube's texels change through views of its blocks alone (SetPixel
                // and SetPixels refuse it), and its mips are not rebuilt (tests/projects/
                // cubeblocks write.*.apply*, write.*.view*).
                if (updateMipmaps) Debug.LogError("Rebuilding mipmaps of compressed textures is not supported");
                if (m_SourceRaw != null) UploadBlocks(blocks);
            }
            if (m_AstcMemoryPendingUpload) RecordUploadedAstcMemory(format);
            if (makeNoLongerReadable)
            {
                ReleaseStore();
                m_Readable = false;
                // Kept for clones only, as Texture2D keeps its retained storage.
                m_UnreadablePixels = m_Pixels;
                m_Pixels = null;
            }
        }

        /// <summary>Uploads the pixels (through the pixel data store while one exists), their mips
        /// rebuilt from the top level first if asked.</summary>
        void ApplyPixels(bool updateMipmaps)
        {
            if (m_Store != null)
                for (int f = 0; f < 6; f++)
                    for (int m = 0; m < m_MipCount; m++) DecodeStored(f, m, m_Pixels[f][m]);
            if (updateMipmaps)
                for (int f = 0; f < 6; f++)
                    for (int m = 1; m < m_MipCount; m++)
                    {
                        Downsample(m_Pixels[f][m - 1], Math.Max(1, m_Width >> (m - 1)), m_Pixels[f][m]);
                        if (m_Store != null)
                            for (int i = 0; i < m_Pixels[f][m].Length; i++) EncodeStored(m_Pixels[f][m][i], StoreTexel(f, m, i));
                    }
            Upload();
        }

        static void Downsample(Color[] source, int size, Color[] into)
        {
            int half = Math.Max(1, size / 2);
            for (int y = 0; y < half; y++)
                for (int x = 0; x < half; x++)
                {
                    int x0 = Math.Min(2 * x, size - 1), y0 = Math.Min(2 * y, size - 1);
                    int x1 = Math.Min(x0 + 1, size - 1), y1 = Math.Min(y0 + 1, size - 1);
                    into[y * half + x] = (source[y0 * size + x0] + source[y0 * size + x1] + source[y1 * size + x0] + source[y1 * size + x1]) * 0.25f;
                }
        }

        bool IsHdr => m_Format is TextureFormat.RGBAHalf or TextureFormat.RGBAFloat or TextureFormat.RGB9e5Float or TextureFormat.BC6H
            or TextureFormat.RHalf or TextureFormat.RGHalf or TextureFormat.RFloat or TextureFormat.RGFloat;

        /// <summary>The renderer's format: floats for HDR formats, Alpha8, R8 and RG16 in one and two
        /// channels as Texture2D's (<see cref="PixelFormats.GpuChannelFormat"/>), else RGBA8.</summary>
        int PacketFormat()
        {
            if (IsHdr) return PixelFormats.GpuFloatFormat(m_Format);
            if (m_Format == TextureFormat.Alpha8) return PixelFormats.GpuAlpha8;
            int channels = PixelFormats.GpuChannelFormat(m_Format, m_Linear);
            return channels >= 0 ? channels : m_Linear ? 1 : 0;
        }

        unsafe void Upload()
        {
            bool hdr = IsHdr;
            int packet = PacketFormat();
            int texelBytes = hdr ? 16 : PixelFormats.GpuTexelBytes(packet);
            bool rgbaChannelFallback = !hdr && texelBytes == 4 && m_Format is TextureFormat.R8 or TextureFormat.RG16;
            bool r8Fallback = rgbaChannelFallback && m_Format == TextureFormat.R8;
            byte fallbackBlue = (byte)(PixelFormats.SamplesBlueOne(m_Format, packet) ? 255 : 0);
            int pixels = 0;
            for (int m = 0; m < m_MipCount; m++) { int s = Math.Max(1, m_Width >> m); pixels += s * s; }
            var data = new byte[pixels * 6 * texelBytes];
            int at = 0;
            for (int f = 0; f < 6; f++)
                for (int m = 0; m < m_MipCount; m++)
                {
                    var level = m_Pixels[f][m];
                    for (int i = 0; i < level.Length; i++)
                    {
                        // A face's rows go up top row first, as GetPixels returns them: the GPU
                        // addresses cube faces top-down (tests/projects/texturepixels CubeStrip*.applied).
                        var c = level[i];
                        if (hdr)
                        {
                            BitConverter.TryWriteBytes(new Span<byte>(data, at, 4), c.r);
                            BitConverter.TryWriteBytes(new Span<byte>(data, at + 4, 4), c.g);
                            BitConverter.TryWriteBytes(new Span<byte>(data, at + 8, 4), c.b);
                            BitConverter.TryWriteBytes(new Span<byte>(data, at + 12, 4), c.a);
                            at += 16;
                        }
                        else
                        {
                            Color32 b = c;
                            if (rgbaChannelFallback)
                            {
                                if (r8Fallback) b.g = 0;
                                b.b = fallbackBlue;
                                b.a = 255;
                            }
                            PixelFormats.GpuTexels(packet, new ReadOnlySpan<Color32>(in b), new Span<byte>(data, at, texelBytes));
                            at += texelBytes;
                        }
                    }
                }
            UploadStorage(data);
        }

        void UploadStorage(byte[] data) => UploadStorage(data, PacketFormat());

        unsafe void UploadStorage(byte[] data, int format)
        {
            if (m_NativeHandle == 0) m_NativeHandle = RenderHandles.Next();
            fixed (byte* p = data)
            {
                var packet = new TexturePacket
                {
                    Width = m_Width,
                    Height = m_Height,
                    Format = format,
                    MipCount = m_MipCount,
                    Data = p,
                    DataLength = data?.Length ?? 0,
                    FilterMode = (int)filterMode,
                    WrapU = (int)wrapModeU,
                    WrapV = (int)wrapModeV,
                    WrapW = (int)wrapModeW,
                    AnisoLevel = anisoLevel,
                    Layers = 6,
                    Dimension = (int)TextureDimension.Cube,
                };
                UploadTexture(&packet);
            }
        }

        /// <summary>A cubemap in Unity's serialization (an AssetBundle's skybox reflection, or a
        /// serialized .asset cubemap): six images one after the other, each with its mip chain;
        /// RGBA32 (RGBM encoded when its lightmap format is 5) goes straight to the renderer, and
        /// readable cubemaps keep their decoded faces on the CPU.</summary>
        internal unsafe void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            ReleaseStore();
            TexturePixelStore.Release(ref m_State.m_SourceRawSafety, ref m_State.m_SourceRawPin);
            m_SourceRaw = null;
            m_SourceFormat = null;
            m_SourceGuid = null;
            m_AssetGuid = null;
            m_ImportedFrom = null;
            m_UnreadablePixels = null;
            m_Width = body.Int("m_Width");
            m_Height = body.Int("m_Height");
            m_Format = (TextureFormat)body.Int("m_TextureFormat", (int)TextureFormat.RGBA32);
            m_MipCount = Math.Max(1, body.Int("m_MipCount", 1));
            m_Readable = body.Bool("m_IsReadable");
            m_Pixels = null;
            m_UsageMode = body.Int("m_LightmapFormat");
            m_UsageSrgb = body.Int("m_ColorSpace", 1) == 1;
            m_Linear = m_UsageMode == HdrDecode.Rgbm || !m_UsageSrgb;
            var settings = body.Get("m_TextureSettings");
            if (settings != null)
            {
                SetSamplerQuietly((FilterMode)settings.Int("m_FilterMode", 1), (TextureWrapMode)settings.Int("m_WrapU"),
                    (TextureWrapMode)settings.Int("m_WrapV"), (TextureWrapMode)settings.Int("m_WrapW"),
                    settings.Int("m_Aniso", 1), settings.Float("m_MipBias"));
            }
            if (m_Format != TextureFormat.RGBA32)
            {
                Debug.LogWarning($"Unbound: cubemap '{m_Name}' is stored as {m_Format}, which Unbound does not read from serialized data yet.");
                return;
            }
            // The YAML form keeps its pixels in _typelessdata (`image data` is their size there); a binary
            // asset, in `image data`.
            var data = body.HexBytes("_typelessdata");
            if (data.Length == 0) data = body.HexBytes("image data");
            m_SerializedData = FirstLevels(data, m_Width, m_MipCount);
            if (m_Readable && m_Width > 0)
            {
                int chain = 0;
                for (int mip = 0; mip < m_MipCount; mip++) { int s = Math.Max(1, m_Width >> mip); chain += s * s * 4; }
                if (data.Length >= chain * 6)
                {
                    const float scale = 1f / 255f;
                    var faces = new Color[6][][];
                    int at = 0;
                    for (int f = 0; f < 6; f++)
                    {
                        faces[f] = new Color[m_MipCount][];
                        for (int mip = 0; mip < m_MipCount; mip++)
                        {
                            int s = Math.Max(1, m_Width >> mip);
                            var level = faces[f][mip] = new Color[s * s];
                            for (int i = 0; i < level.Length; i++, at += 4)
                                level[i] = new Color(data[at] * scale, data[at + 1] * scale, data[at + 2] * scale, data[at + 3] * scale);
                        }
                    }
                    m_Pixels = faces;
                }
            }
            if (m_NativeHandle == 0) m_NativeHandle = RenderHandles.Next();
            fixed (byte* p = data)
            {
                var packet = new TexturePacket
                {
                    Width = m_Width,
                    Height = m_Height,
                    Format = m_Linear ? 1 : 0,
                    MipCount = m_MipCount,
                    Data = p,
                    DataLength = data.Length,
                    FilterMode = (int)filterMode,
                    WrapU = (int)wrapModeU,
                    WrapV = (int)wrapModeV,
                    WrapW = (int)wrapModeW,
                    AnisoLevel = anisoLevel,
                    Layers = 6,
                    Dimension = (int)TextureDimension.Cube,
                };
                UploadTexture(&packet);
            }
        }

        /// <summary>Each face's first level for the engine's own use (a light's cookie in the bake),
        /// readable or not, rows as <see cref="GetPixels(CubemapFace)"/> returns them: from a
        /// serialized cubemap's data, else its CPU copy or its importer's; null when there is
        /// none.</summary>
        internal Color32[][] EngineFaces()
        {
            int s = m_Width;
            if (m_SerializedData != null)
            {
                var read = new Color32[6][];
                for (int f = 0; f < 6; f++)
                {
                    read[f] = new Color32[s * s];
                    for (int i = 0; i < s * s; i++)
                    {
                        int at = (f * s * s + i) * 4;
                        read[f][i] = new Color32(m_SerializedData[at], m_SerializedData[at + 1], m_SerializedData[at + 2], m_SerializedData[at + 3]);
                    }
                }
                return read;
            }
            var faces = RetainedFaces();
            if (faces == null) return null;
            var top = new Color32[6][];
            for (int f = 0; f < 6; f++)
            {
                top[f] = new Color32[faces[f][0].Length];
                for (int i = 0; i < top[f].Length; i++) top[f][i] = faces[f][0][i];
            }
            return top;
        }

        /// <summary>A cubemap the renderer imported from an image under <paramref name="handle"/>
        /// (a texture asset of the Cube shape): its pixels stay on the GPU.</summary>
        internal static Cubemap FromImport(ulong handle, string guid, string name, in ImportedTextureInfo info)
        {
            Cubemap cube;
            using (ObjectRegistry.AsAssets())
                cube = new Cubemap { IsPersistentAsset = true };
            cube.m_Name = name;
            cube.m_NativeHandle = handle;
            cube.ApplyImport(guid, info);
            return cube;
        }

        void ApplyImport(string guid, in ImportedTextureInfo info)
        {
            m_Readable = info.Readable != 0;
            // An unreadable cubemap reads its faces from the importer for its clones only.
            m_AssetGuid = guid;
            m_ImportedFrom = guid;
            m_Width = m_Height = info.Width;
            m_MipCount = Math.Max(1, info.MipCount);
            m_Linear = info.Srgb == 0 || info.Format == 2;
            m_Format = PixelFormats.ImportedFormat(info);
            m_SourceFormat = PixelFormats.ImportedBlockFormat(info);
            m_SourceGuid = m_SourceFormat != null ? guid : null;
            m_UsageMode = info.UsageMode;
            m_UsageSrgb = !m_Linear;
            m_WrapModeW = (TextureWrapMode)info.WrapW;
            filterMode = (FilterMode)info.FilterMode;
            wrapModeU = (TextureWrapMode)info.WrapU;
            wrapModeV = (TextureWrapMode)info.WrapV;
            anisoLevel = info.AnisoLevel;
            ReadSamplerMetadata();
        }

        internal bool ReloadImported()
        {
            if (m_ImportedFrom == null) return false;
            ulong handle = m_NativeHandle != 0 ? m_NativeHandle : RenderHandles.Next();
            var (ok, info) = Texture2D.Reimport(handle, m_ImportedFrom);
            if (!ok || info.Dimension != 4) return false;
            ReleaseStore();
            TexturePixelStore.Release(ref m_State.m_SourceRawSafety, ref m_State.m_SourceRawPin);
            m_Pixels = null;
            m_UnreadablePixels = null;
            m_SerializedData = null;
            m_SourceRaw = null;
            m_NativeHandle = handle;
            SetSamplerQuietly(filterMode, wrapModeU, wrapModeV, m_WrapModeW, anisoLevel, 0f);
            ApplyImport(m_ImportedFrom, info);
            return true;
        }

        /// <summary>A cubemap of a serialized file (the built-in default reflection), uploaded by
        /// the renderer from the file; null when it cannot be read.</summary>
        internal static Cubemap FromSerialized(string guid, long fileId)
        {
            Cubemap cube;
            using (ObjectRegistry.AsAssets())
                cube = new Cubemap { IsPersistentAsset = true, m_Readable = false, m_Linear = true };
            if (Compat.AssetCloneResourcesMeasured) cube.hideFlags = HideFlags.NotEditable;
            cube.m_NativeHandle = RenderHandles.Next();
            try
            {
                var json = Native.Call("load-texture-object", JsonSerializer.Serialize(new { guid, fileId, handle = cube.m_NativeHandle }));
                var root = JsonDocument.Parse(json).RootElement;
                cube.m_Name = root.GetProperty("name").GetString() ?? "";
                cube.m_Width = root.GetProperty("width").GetInt32();
                cube.m_Height = root.GetProperty("height").GetInt32();
                cube.m_MipCount = root.GetProperty("mipCount").GetInt32();
                cube.m_UsageMode = root.GetProperty("usageMode").GetInt32();
                cube.m_UsageSrgb = !root.GetProperty("linear").GetBoolean();
                // Its format and color space as the file has them, RGBM data too (the built-in
                // Default-Skybox-Cubemap, RGBM in RGBA32 of the sRGB color space, is
                // R8G8B8A8_SRGB in a project of Linear color space: tests/projects/bakeenvironment
                // EnvNoSky). The renderer samples it as the file says.
                cube.m_Format = (TextureFormat)root.GetProperty("format").GetInt32();
                cube.m_Linear = !cube.m_UsageSrgb;
                return cube;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: cubemap {fileId} of {guid} could not be loaded: {e.Message}");
                return null;
            }
        }

        internal override void OnEngineDestroy()
        {
            ReleaseStore();
            TexturePixelStore.Release(ref m_State.m_SourceRawSafety, ref m_State.m_SourceRawPin);
            m_SourceRaw = null;
            Native.ReleaseTexture(m_NativeHandle);
            m_NativeHandle = 0;
        }

        internal override Action CreateDetachedNativeReleaser()
        {
            ulong handle = m_NativeHandle;
            return handle != 0 ? () => Native.ReleaseTexture(handle) : null;
        }
    }
}
