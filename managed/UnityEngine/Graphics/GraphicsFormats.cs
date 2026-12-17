using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine.Experimental.Rendering
{
    /// <summary>
    /// What a graphics format is, read from its name (Unity's names spell out channels, bits and
    /// numeric type: <c>R16G16B16A16_SFloat</c>, <c>D24_UNorm_S8_UInt</c>, <c>RGBA_ASTC4X4_SRGB</c>),
    /// and the mappings between texture, render texture and graphics formats.
    /// </summary>
    public partial class GraphicsFormatUtility
    {
        struct Info
        {
            internal string Name;
            internal uint Components;
            internal uint AlphaComponents;
            internal uint BlockSize;
            internal uint BlockWidth;
            internal uint BlockHeight;
            internal int DepthBits;
            internal bool Stencil;
            internal bool Srgb;
            internal bool Float;
            internal bool Half;
            internal bool Compressed;
            internal bool Packed;
            internal bool Signed;
            internal bool Norm;
            internal bool Integer;
        }

        static readonly Dictionary<GraphicsFormat, Info> s_Info = Build();

        static Dictionary<GraphicsFormat, Info> Build()
        {
            var table = new Dictionary<GraphicsFormat, Info>();
            foreach (GraphicsFormat f in Enum.GetValues(typeof(GraphicsFormat)))
            {
                var name = f.ToString();
                if (table.ContainsKey(f)) continue;
                table[f] = Describe(name);
            }
            // Unnamed GraphicsFormat values returned for Alpha8 (54) and ARGB32 (87 sRGB, 88 UNorm)
            // in Unity 6000.0.71f1 (tests/projects/formatmapping, tests/projects/texturepixels).
            table[Texture2DAlpha8] = new Info { Name = "54", Components = 1, AlphaComponents = 1, BlockSize = 1, BlockWidth = 1, BlockHeight = 1, Norm = true };
            table[Texture2DARGB32SRGB] = new Info { Name = "87", Components = 4, AlphaComponents = 1, BlockSize = 4, BlockWidth = 1, BlockHeight = 1, Srgb = true };
            table[Texture2DARGB32UNorm] = new Info { Name = "88", Components = 4, AlphaComponents = 1, BlockSize = 4, BlockWidth = 1, BlockHeight = 1, Norm = true };
            return table;
        }

        static Info Describe(string name)
        {
            var info = new Info { Name = name, BlockWidth = 1, BlockHeight = 1 };
            info.Srgb = name.Contains("SRGB");
            info.Signed = name.Contains("SNorm") || name.Contains("SInt") || name.Contains("SFloat");
            info.Norm = name.Contains("Norm");
            info.Integer = name.EndsWith("UInt") && !name.StartsWith("D") || name.EndsWith("SInt") || name.Contains("_UIntPack") || name.Contains("_SIntPack");
            info.Float = name.Contains("Float");
            info.Packed = name.Contains("Pack");
            if (name.StartsWith("D16") || name.StartsWith("D24") || name.StartsWith("D32"))
            {
                info.DepthBits = int.Parse(name.Substring(1, 2));
                info.Stencil = name.Contains("S8");
                info.BlockSize = (uint)(info.DepthBits / 8 + (info.Stencil ? 1 : 0));
                if (name.StartsWith("D24")) info.BlockSize = 4;
                if (name.StartsWith("D32") && info.Stencil) info.BlockSize = 8;
                info.Components = 1;
                return info;
            }
            if (name == "S8_UInt")
            {
                info.Stencil = true;
                info.BlockSize = 1;
                info.Components = 1;
                return info;
            }
            foreach (var family in new[] { "DXT", "BC", "PVRTC", "ETC", "EAC", "ASTC" })
            {
                if (!name.Contains("_" + family) && !name.StartsWith(family)) continue;
                info.Compressed = true;
                info.BlockWidth = info.BlockHeight = 4;
                info.BlockSize = 16;
                if (name.Contains("DXT1") || name.Contains("BC4") || name.StartsWith("R_EAC") || name.Contains("RGB_ETC") || name.Contains("RGB_A1_ETC2")) info.BlockSize = 8;
                if (family == "PVRTC") { info.BlockSize = 8; info.BlockWidth = name.Contains("2Bpp") ? 8u : 4u; }
                if (family == "ASTC")
                {
                    int x = name.IndexOf("ASTC", StringComparison.Ordinal) + 4;
                    int sep = name.IndexOf('X', x);
                    info.BlockWidth = uint.Parse(name.Substring(x, sep - x));
                    int end = name.IndexOf('_', sep);
                    info.BlockHeight = uint.Parse(name.Substring(sep + 1, end - sep - 1));
                }
                info.Components = name.StartsWith("RGBA") ? 4u : name.StartsWith("RGB") ? 3u : name.StartsWith("RG") ? 2u : 1u;
                info.AlphaComponents = name.StartsWith("RGBA") || name.Contains("RGB_A1") ? 1u : 0u;
                info.Half = name.Contains("BC6H");
                return info;
            }
            // Channel letters followed by bit counts: R8G8B8A8, B10G11R11, A2B10G10R10, E5B9G9R9.
            var channels = name.Split('_')[0];
            int bits = 0;
            for (int i = 0; i < channels.Length;)
            {
                char c = channels[i++];
                int start = i;
                while (i < channels.Length && char.IsDigit(channels[i])) i++;
                int n = i > start ? int.Parse(channels.Substring(start, i - start)) : 0;
                bits += n;
                if (c == 'E') continue;
                if ("RGBA".IndexOf(c) >= 0) info.Components++;
                if (c == 'A') info.AlphaComponents = 1;
            }
            info.BlockSize = (uint)((bits + 7) / 8);
            info.Half = info.Float && name.Contains("16");
            if (name == "YUV2") { info.BlockSize = 2; info.Components = 3; }
            return info;
        }

        static Info Of(GraphicsFormat format) => s_Info.TryGetValue(format, out var info) ? info : default;

        static GraphicsFormat Named(string name, GraphicsFormat fallback) =>
            Enum.TryParse(name, out GraphicsFormat f) && s_Info.ContainsKey(f) ? f : fallback;

        public static bool IsSRGBFormat(GraphicsFormat format) => Of(format).Srgb;

        public static GraphicsFormat GetSRGBFormat(GraphicsFormat format)
        {
            if (format == Texture2DARGB32UNorm) return Texture2DARGB32SRGB;
            var name = Of(format).Name;
            if (name == null || name.Contains("SRGB")) return format;
            return Named(name.Replace("_UNorm", "_SRGB"), format);
        }

        public static GraphicsFormat GetLinearFormat(GraphicsFormat format)
        {
            if (format == Texture2DARGB32SRGB) return Texture2DARGB32UNorm;
            var name = Of(format).Name;
            if (name == null || !name.Contains("SRGB")) return format;
            return Named(name.Replace("_SRGB", "_UNorm"), format);
        }

        public static bool IsDepthFormat(GraphicsFormat format) => Of(format).DepthBits > 0;
        public static bool IsStencilFormat(GraphicsFormat format) => Of(format).Stencil;
        public static bool IsDepthStencilFormat(GraphicsFormat format) => IsDepthFormat(format) || IsStencilFormat(format);
        public static int GetDepthBits(GraphicsFormat format) => Of(format).DepthBits;

        public static GraphicsFormat GetDepthStencilFormat(int depthBits) => GetDepthStencilFormat(depthBits, depthBits >= 24 ? 8 : 0);

        public static GraphicsFormat GetDepthStencilFormat(int minimumDepthBits, int minimumStencilBits)
        {
            if (minimumDepthBits <= 0 && minimumStencilBits <= 0) return GraphicsFormat.None;
            if (minimumDepthBits <= 0) return GraphicsFormat.S8_UInt;
            if (minimumDepthBits <= 16 && minimumStencilBits <= 0) return GraphicsFormat.D16_UNorm;
            // 24 bits are the device's default depth-stencil (D24S8 on OpenGL Core, D32S8 on
            // Vulkan: tests/projects/urp CapsProbe RenderTextureDescriptor.depthStencilFormat).
            if (minimumDepthBits <= 24) return minimumStencilBits > 0 || minimumDepthBits > 16 ? Unbound.Runtime.GraphicsDeviceProfile.Current.DefaultDepthStencil : GraphicsFormat.D16_UNorm;
            if (minimumDepthBits <= 32) return minimumStencilBits > 0 ? GraphicsFormat.D32_SFloat_S8_UInt : GraphicsFormat.D32_SFloat;
            // No format has more depth: the device's default depth-stencil format (measured on
            // OpenGL Core: 40 bits give D24_UNorm_S8_UInt, tests/projects/rtdepth api.forBits.40).
            return SystemInfo.GetGraphicsFormat(DefaultFormat.DepthStencil);
        }

        /// <summary>The depth-stencil format of a depth buffer bit count (<c>depthBufferBits</c>).</summary>
        internal static GraphicsFormat DepthStencilFormatForBits(int bits) => bits switch
        {
            <= 0 => GraphicsFormat.None,
            <= 16 => GraphicsFormat.D16_UNorm,
            <= 24 => Unbound.Runtime.GraphicsDeviceProfile.Current.DefaultDepthStencil,
            _ => GraphicsFormat.D32_SFloat_S8_UInt,
        };

        /// <summary>The depth format of a Shadowmap descriptor's bit count: depth without stencil,
        /// 24 bits as D24_UNorm where the device renders it, else its compatible format (D32_SFloat
        /// on Metal; measured: tests/projects/urp CapsProbe RenderTextureDescriptor.depthStencilFormat.Shadowmap
        /// on the three devices; 16 and 32 bits are unmeasured).</summary>
        internal static GraphicsFormat ShadowmapDepthFormatForBits(int bits) => bits switch
        {
            <= 0 => GraphicsFormat.None,
            <= 16 => GraphicsFormat.D16_UNorm,
            <= 24 => SystemInfo.GetCompatibleFormat(GraphicsFormat.D24_UNorm, GraphicsFormatUsage.Render),
            _ => GraphicsFormat.D32_SFloat,
        };

        public static bool IsIEEE754Format(GraphicsFormat format) => Of(format).Float && !Of(format).Packed && !Of(format).Compressed && Of(format).DepthBits == 0;
        public static bool IsFloatFormat(GraphicsFormat format) => Of(format).Float && !Of(format).Half;
        public static bool IsHalfFormat(GraphicsFormat format) => Of(format).Half;
        public static bool IsHDRFormat(GraphicsFormat format) => Of(format).Float && Of(format).DepthBits == 0;
        public static bool IsHDRFormat(TextureFormat format) => IsHDRFormat(GetGraphicsFormat(format, false));
        public static bool IsUnsignedFormat(GraphicsFormat format) => !Of(format).Signed;
        public static bool IsSignedFormat(GraphicsFormat format) => Of(format).Signed;
        public static bool IsNormFormat(GraphicsFormat format) => Of(format).Norm;
        public static bool IsUNormFormat(GraphicsFormat format) => Of(format).Norm && !Of(format).Signed;
        public static bool IsSNormFormat(GraphicsFormat format) => Of(format).Norm && Of(format).Signed;
        public static bool IsIntegerFormat(GraphicsFormat format) => Of(format).Integer;
        public static bool IsUIntFormat(GraphicsFormat format) => Of(format).Integer && !Of(format).Signed;
        public static bool IsSIntFormat(GraphicsFormat format) => Of(format).Integer && Of(format).Signed;
        public static bool IsXRFormat(GraphicsFormat format) => Of(format).Name?.Contains("_XR") == true;
        public static bool IsCompressedFormat(GraphicsFormat format) => Of(format).Compressed;
        /// <summary>Whether a TextureFormat is block-compressed: DXT and BC, Crunched, PVRTC, ETC,
        /// EAC and ASTC formats, as the Unity 6000.0.71f1 Editor answers for every TextureFormat
        /// value, the obsolete negative ones false (tests/projects/nativegfx metal.jsonl
        /// compressed.formats, the macOS Editor).</summary>
        public static bool IsCompressedFormat(TextureFormat format) => (int)format switch
        {
            10 or 12 => true,          // DXT1, DXT5
            >= 24 and <= 34 => true,   // BC6H, BC7, BC4, BC5, DXT1/DXT5 Crunched, PVRTC, ETC_RGB4
            >= 41 and <= 53 => true,   // EAC, ETC2, ASTC 4x4..12x12
            >= 64 and <= 71 => true,   // ETC Crunched, ASTC HDR
            _ => false,
        };
        public static bool IsPackedFormat(GraphicsFormat format) => Of(format).Packed;
        public static bool Is16BitPackedFormat(GraphicsFormat format) => Of(format).Name?.Contains("Pack16") == true;
        public static bool IsDXTCFormat(GraphicsFormat format) => Of(format).Name?.Contains("DXT") == true;
        public static bool IsRGTCFormat(GraphicsFormat format) => Of(format).Name?.Contains("BC4") == true || Of(format).Name?.Contains("BC5") == true;
        public static bool IsBPTCFormat(GraphicsFormat format) => Of(format).Name?.Contains("BC6H") == true || Of(format).Name?.Contains("BC7") == true;
        public static bool IsBCFormat(GraphicsFormat format) => IsDXTCFormat(format) || IsRGTCFormat(format) || IsBPTCFormat(format);
        public static bool IsPVRTCFormat(GraphicsFormat format) => Of(format).Name?.Contains("PVRTC") == true;
        public static bool IsETCFormat(GraphicsFormat format) => Of(format).Name?.Contains("_ETC") == true;
        public static bool IsEACFormat(GraphicsFormat format) => Of(format).Name?.Contains("_EAC") == true;
        public static bool IsASTCFormat(GraphicsFormat format) => Of(format).Name?.Contains("ASTC") == true;
        public static bool HasAlphaChannel(GraphicsFormat format) => Of(format).AlphaComponents > 0;
        [Unbound.EditorFaithful("6000.0's GraphicsFormat enum names no alpha-only format (Alpha8's is the unnamed 54), so no named format is")]
        public static bool IsAlphaOnlyFormat(GraphicsFormat format) => false;

        /// <summary>Alpha8 is the one texture format of alpha only (an alpha-only texture previews
        /// with the alpha material, tests/projects/editorpreviewtexture pixels/6,1).</summary>
        public static bool IsAlphaOnlyFormat(TextureFormat format) => format == TextureFormat.Alpha8;
        public static uint GetColorComponentCount(GraphicsFormat format) => Of(format).Components - Of(format).AlphaComponents;
        public static uint GetAlphaComponentCount(GraphicsFormat format) => Of(format).AlphaComponents;
        public static uint GetComponentCount(GraphicsFormat format) => Of(format).Components;
        public static string GetFormatString(GraphicsFormat format) => Of(format).Name ?? format.ToString();

        /// <summary>Compressed format names recorded in texture creation diagnostics
        /// (tests/projects/texturecreationerrors and tests/projects/nativegfx).</summary>
        internal static string CompressedDisplayName(GraphicsFormat format)
        {
            string name = GetLinearFormat(format) switch
            {
                GraphicsFormat.RGBA_DXT1_UNorm => "RGB Compressed DXT1|BC1",
                GraphicsFormat.RGBA_DXT3_UNorm => "RGBA Compressed DXT3|BC2",
                GraphicsFormat.RGBA_DXT5_UNorm => "RGBA Compressed DXT5|BC3",
                GraphicsFormat.R_BC4_UNorm => "R Compressed BC4",
                GraphicsFormat.RG_BC5_UNorm => "RG Compressed BC5",
                GraphicsFormat.RGB_BC6H_UFloat => "RGB Compressed BC6H",
                GraphicsFormat.RGBA_BC7_UNorm => "RGBA Compressed BC7",
                GraphicsFormat.RGB_ETC_UNorm => "RGB Compressed ETC",
                GraphicsFormat.RGB_ETC2_UNorm => "RGB Compressed ETC2",
                GraphicsFormat.RGB_A1_ETC2_UNorm => "RGBA Compressed ETC2 punchthrough",
                GraphicsFormat.RGBA_ETC2_UNorm => "RGBA Compressed ETC2",
                GraphicsFormat.R_EAC_UNorm or GraphicsFormat.R_EAC_SNorm => "R Compressed EAC",
                GraphicsFormat.RG_EAC_UNorm or GraphicsFormat.RG_EAC_SNorm => "RG Compressed EAC",
                _ => null,
            };
            if (name == null) return null;
            return name + (format switch
            {
                GraphicsFormat.RGB_BC6H_UFloat => " UFloat",
                _ when IsSRGBFormat(format) => " sRGB",
                _ when IsSignedFormat(format) => " SNorm",
                _ => " UNorm",
            });
        }

        public static uint GetBlockSize(GraphicsFormat format) => Of(format).BlockSize;
        public static uint GetBlockWidth(GraphicsFormat format) => Of(format).BlockWidth;
        public static uint GetBlockHeight(GraphicsFormat format) => Of(format).BlockHeight;

        public static uint ComputeMipmapSize(int width, int height, GraphicsFormat format) => ComputeMipmapSize(width, height, 1, format);

        public static uint ComputeMipmapSize(int width, int height, int depth, GraphicsFormat format)
        {
            var info = Of(format);
            uint w = (uint)(Math.Max(1, width) + info.BlockWidth - 1) / Math.Max(1, info.BlockWidth);
            uint h = (uint)(Math.Max(1, height) + info.BlockHeight - 1) / Math.Max(1, info.BlockHeight);
            return w * h * (uint)Math.Max(1, depth) * info.BlockSize;
        }

        public static uint ComputeMipChainSize(int width, int height, GraphicsFormat format, [Internal.DefaultValue("-1")] int mipCount = -1) =>
            ComputeMipChainSize(width, height, 1, format, mipCount);

        public static uint ComputeMipChainSize(int width, int height, int depth, GraphicsFormat format, [Internal.DefaultValue("-1")] int mipCount = -1)
        {
            int levels = mipCount <= 0 ? 1 + (int)Math.Floor(Math.Log(Math.Max(width, Math.Max(height, depth)), 2)) : mipCount;
            uint total = 0;
            for (int i = 0; i < levels; i++)
                total += ComputeMipmapSize(Math.Max(1, width >> i), Math.Max(1, height >> i), Math.Max(1, depth >> i), format);
            return total;
        }

        // ------------------------------------------------------------ texture formats

        static readonly (TextureFormat Texture, GraphicsFormat Linear, GraphicsFormat Srgb)[] s_TextureFormats =
        {
            (TextureFormat.Alpha8, GraphicsFormat.R8_UNorm, GraphicsFormat.R8_UNorm),
            (TextureFormat.ARGB4444, GraphicsFormat.B4G4R4A4_UNormPack16, GraphicsFormat.B4G4R4A4_UNormPack16),
            (TextureFormat.RGB24, GraphicsFormat.R8G8B8_UNorm, GraphicsFormat.R8G8B8_SRGB),
            (TextureFormat.RGBA32, GraphicsFormat.R8G8B8A8_UNorm, GraphicsFormat.R8G8B8A8_SRGB),
            (TextureFormat.ARGB32, GraphicsFormat.B8G8R8A8_UNorm, GraphicsFormat.B8G8R8A8_SRGB),
            (TextureFormat.RGB565, GraphicsFormat.B5G6R5_UNormPack16, GraphicsFormat.B5G6R5_UNormPack16),
            (TextureFormat.R16, GraphicsFormat.R16_UNorm, GraphicsFormat.R16_UNorm),
            (TextureFormat.DXT1, GraphicsFormat.RGBA_DXT1_UNorm, GraphicsFormat.RGBA_DXT1_SRGB),
            (TextureFormat.DXT5, GraphicsFormat.RGBA_DXT5_UNorm, GraphicsFormat.RGBA_DXT5_SRGB),
            (TextureFormat.RGBA4444, GraphicsFormat.R4G4B4A4_UNormPack16, GraphicsFormat.R4G4B4A4_UNormPack16),
            (TextureFormat.BGRA32, GraphicsFormat.B8G8R8A8_UNorm, GraphicsFormat.B8G8R8A8_SRGB),
            (TextureFormat.RHalf, GraphicsFormat.R16_SFloat, GraphicsFormat.R16_SFloat),
            (TextureFormat.RGHalf, GraphicsFormat.R16G16_SFloat, GraphicsFormat.R16G16_SFloat),
            (TextureFormat.RGBAHalf, GraphicsFormat.R16G16B16A16_SFloat, GraphicsFormat.R16G16B16A16_SFloat),
            (TextureFormat.RFloat, GraphicsFormat.R32_SFloat, GraphicsFormat.R32_SFloat),
            (TextureFormat.RGFloat, GraphicsFormat.R32G32_SFloat, GraphicsFormat.R32G32_SFloat),
            (TextureFormat.RGBAFloat, GraphicsFormat.R32G32B32A32_SFloat, GraphicsFormat.R32G32B32A32_SFloat),
            (TextureFormat.RGB9e5Float, GraphicsFormat.E5B9G9R9_UFloatPack32, GraphicsFormat.E5B9G9R9_UFloatPack32),
            (TextureFormat.BC6H, GraphicsFormat.RGB_BC6H_UFloat, GraphicsFormat.RGB_BC6H_UFloat),
            (TextureFormat.BC7, GraphicsFormat.RGBA_BC7_UNorm, GraphicsFormat.RGBA_BC7_SRGB),
            (TextureFormat.BC4, GraphicsFormat.R_BC4_UNorm, GraphicsFormat.R_BC4_UNorm),
            (TextureFormat.BC5, GraphicsFormat.RG_BC5_UNorm, GraphicsFormat.RG_BC5_UNorm),
            (TextureFormat.ETC_RGB4, GraphicsFormat.RGB_ETC_UNorm, GraphicsFormat.RGB_ETC_UNorm),
            (TextureFormat.ETC2_RGB, GraphicsFormat.RGB_ETC2_UNorm, GraphicsFormat.RGB_ETC2_SRGB),
            (TextureFormat.ETC2_RGBA1, GraphicsFormat.RGB_A1_ETC2_UNorm, GraphicsFormat.RGB_A1_ETC2_SRGB),
            (TextureFormat.ETC2_RGBA8, GraphicsFormat.RGBA_ETC2_UNorm, GraphicsFormat.RGBA_ETC2_SRGB),
            (TextureFormat.ASTC_4x4, GraphicsFormat.RGBA_ASTC4X4_UNorm, GraphicsFormat.RGBA_ASTC4X4_SRGB),
            (TextureFormat.ASTC_5x5, GraphicsFormat.RGBA_ASTC5X5_UNorm, GraphicsFormat.RGBA_ASTC5X5_SRGB),
            (TextureFormat.ASTC_6x6, GraphicsFormat.RGBA_ASTC6X6_UNorm, GraphicsFormat.RGBA_ASTC6X6_SRGB),
            (TextureFormat.ASTC_8x8, GraphicsFormat.RGBA_ASTC8X8_UNorm, GraphicsFormat.RGBA_ASTC8X8_SRGB),
            (TextureFormat.ASTC_10x10, GraphicsFormat.RGBA_ASTC10X10_UNorm, GraphicsFormat.RGBA_ASTC10X10_SRGB),
            (TextureFormat.ASTC_12x12, GraphicsFormat.RGBA_ASTC12X12_UNorm, GraphicsFormat.RGBA_ASTC12X12_SRGB),
            (TextureFormat.ASTC_HDR_4x4, GraphicsFormat.RGBA_ASTC4X4_UFloat, GraphicsFormat.RGBA_ASTC4X4_UFloat),
            (TextureFormat.ASTC_HDR_5x5, GraphicsFormat.RGBA_ASTC5X5_UFloat, GraphicsFormat.RGBA_ASTC5X5_UFloat),
            (TextureFormat.ASTC_HDR_6x6, GraphicsFormat.RGBA_ASTC6X6_UFloat, GraphicsFormat.RGBA_ASTC6X6_UFloat),
            (TextureFormat.ASTC_HDR_8x8, GraphicsFormat.RGBA_ASTC8X8_UFloat, GraphicsFormat.RGBA_ASTC8X8_UFloat),
            (TextureFormat.ASTC_HDR_10x10, GraphicsFormat.RGBA_ASTC10X10_UFloat, GraphicsFormat.RGBA_ASTC10X10_UFloat),
            (TextureFormat.ASTC_HDR_12x12, GraphicsFormat.RGBA_ASTC12X12_UFloat, GraphicsFormat.RGBA_ASTC12X12_UFloat),
            (TextureFormat.R8, GraphicsFormat.R8_UNorm, GraphicsFormat.R8_SRGB),
            (TextureFormat.RG16, GraphicsFormat.R8G8_UNorm, GraphicsFormat.R8G8_SRGB),
            (TextureFormat.RG32, GraphicsFormat.R16G16_UNorm, GraphicsFormat.R16G16_UNorm),
            (TextureFormat.RGB48, GraphicsFormat.R16G16B16_UNorm, GraphicsFormat.R16G16B16_UNorm),
            (TextureFormat.RGBA64, GraphicsFormat.R16G16B16A16_UNorm, GraphicsFormat.R16G16B16A16_UNorm),
            (TextureFormat.EAC_R, GraphicsFormat.R_EAC_UNorm, GraphicsFormat.R_EAC_UNorm),
            (TextureFormat.EAC_R_SIGNED, GraphicsFormat.R_EAC_SNorm, GraphicsFormat.R_EAC_SNorm),
            (TextureFormat.EAC_RG, GraphicsFormat.RG_EAC_UNorm, GraphicsFormat.RG_EAC_UNorm),
            (TextureFormat.EAC_RG_SIGNED, GraphicsFormat.RG_EAC_SNorm, GraphicsFormat.RG_EAC_SNorm),
            (TextureFormat.R8_SIGNED, GraphicsFormat.R8_SNorm, GraphicsFormat.R8_SNorm),
            (TextureFormat.RG16_SIGNED, GraphicsFormat.R8G8_SNorm, GraphicsFormat.R8G8_SNorm),
            (TextureFormat.RGB24_SIGNED, GraphicsFormat.R8G8B8_SNorm, GraphicsFormat.R8G8B8_SNorm),
            (TextureFormat.RGBA32_SIGNED, GraphicsFormat.R8G8B8A8_SNorm, GraphicsFormat.R8G8B8A8_SNorm),
            (TextureFormat.R16_SIGNED, GraphicsFormat.R16_SNorm, GraphicsFormat.R16_SNorm),
            (TextureFormat.RG32_SIGNED, GraphicsFormat.R16G16_SNorm, GraphicsFormat.R16G16_SNorm),
            (TextureFormat.RGB48_SIGNED, GraphicsFormat.R16G16B16_SNorm, GraphicsFormat.R16G16B16_SNorm),
            (TextureFormat.RGBA64_SIGNED, GraphicsFormat.R16G16B16A16_SNorm, GraphicsFormat.R16G16B16A16_SNorm),
        };

        /// <summary>The graphics format of a texture format, linear or sRGB. Measured on Unity
        /// 6000.0.71f1 for every public TextureFormat (tests/projects/formatmapping graphics/*):
        /// Alpha8 maps to unnamed 54, ARGB32 to unnamed 88/87, YUY2 to YUV2, crunched formats to
        /// their underlying block format, PVRTC to its PVRTC graphics format, and ETC_RGB4 sRGB to
        /// RGB_ETC2_SRGB. Other release families retain the earlier unmeasured table.</summary>
        public static GraphicsFormat GetGraphicsFormat(TextureFormat format, bool isSRGB)
        {
            if (Compat.DefaultConstructorStateMeasured)
            {
                switch (format)
                {
                    case TextureFormat.Alpha8: return Texture2DAlpha8;
                    case TextureFormat.ARGB32: return isSRGB ? Texture2DARGB32SRGB : Texture2DARGB32UNorm;
                    case TextureFormat.YUY2: return GraphicsFormat.YUV2;
                    case TextureFormat.DXT1Crunched: return isSRGB ? GraphicsFormat.RGBA_DXT1_SRGB : GraphicsFormat.RGBA_DXT1_UNorm;
                    case TextureFormat.DXT5Crunched: return isSRGB ? GraphicsFormat.RGBA_DXT5_SRGB : GraphicsFormat.RGBA_DXT5_UNorm;
                    case TextureFormat.PVRTC_RGB2: return isSRGB ? GraphicsFormat.RGB_PVRTC_2Bpp_SRGB : GraphicsFormat.RGB_PVRTC_2Bpp_UNorm;
                    case TextureFormat.PVRTC_RGBA2: return isSRGB ? GraphicsFormat.RGBA_PVRTC_2Bpp_SRGB : GraphicsFormat.RGBA_PVRTC_2Bpp_UNorm;
                    case TextureFormat.PVRTC_RGB4: return isSRGB ? GraphicsFormat.RGB_PVRTC_4Bpp_SRGB : GraphicsFormat.RGB_PVRTC_4Bpp_UNorm;
                    case TextureFormat.PVRTC_RGBA4: return isSRGB ? GraphicsFormat.RGBA_PVRTC_4Bpp_SRGB : GraphicsFormat.RGBA_PVRTC_4Bpp_UNorm;
                    case TextureFormat.ETC_RGB4:
                    case TextureFormat.ETC_RGB4Crunched: return isSRGB ? GraphicsFormat.RGB_ETC2_SRGB : GraphicsFormat.RGB_ETC_UNorm;
                    case TextureFormat.ETC2_RGBA8Crunched: return isSRGB ? GraphicsFormat.RGBA_ETC2_SRGB : GraphicsFormat.RGBA_ETC2_UNorm;
                }
            }
            foreach (var (t, linear, srgb) in s_TextureFormats)
                if (t == format) return isSRGB ? srgb : linear;
            return GraphicsFormat.None;
        }

        // What a Texture2D reports as its graphicsFormat where that differs from GetGraphicsFormat,
        // measured on Unity 6000.0.71f1 (tests/projects/texturepixels *.info). ARGB32 and Alpha8
        // report GraphicsFormat values without an enum name.
        internal const GraphicsFormat Texture2DARGB32UNorm = (GraphicsFormat)88;
        internal const GraphicsFormat Texture2DARGB32SRGB = (GraphicsFormat)87;
        internal const GraphicsFormat Texture2DAlpha8 = (GraphicsFormat)54;

        /// <summary>Whether a texture format holds alpha: the formats with an alpha channel, Alpha8
        /// and the RGBA compressed ones, but not DXT1 (whose graphics format is an RGBA one) or the
        /// other RGB block formats. It decides a terrain layer's smoothness source as in the Unity
        /// 6000.0.71f1 Editor (tests/projects/terrain: DXT1 diffuse maps keep the slider;
        /// tests/projects/defaultreflection: RGBA32 ones take the alpha).</summary>
        public static bool HasAlphaChannel(TextureFormat format) => format switch
        {
            TextureFormat.Alpha8 or TextureFormat.ARGB4444 or TextureFormat.RGBA32 or TextureFormat.ARGB32
                or TextureFormat.DXT5 or TextureFormat.RGBA4444 or TextureFormat.BGRA32 or TextureFormat.RGBAHalf
                or TextureFormat.RGBAFloat or TextureFormat.BC7 or TextureFormat.DXT5Crunched or TextureFormat.PVRTC_RGBA2
                or TextureFormat.PVRTC_RGBA4 or TextureFormat.ETC2_RGBA1 or TextureFormat.ETC2_RGBA8
                or TextureFormat.ETC2_RGBA8Crunched or TextureFormat.RGBA64 or TextureFormat.RGBA32_SIGNED
                or TextureFormat.RGBA64_SIGNED => true,
            >= TextureFormat.ASTC_4x4 and <= TextureFormat.ASTC_12x12 => true,
            >= TextureFormat.ASTC_HDR_4x4 and <= TextureFormat.ASTC_HDR_12x12 => true,
            _ => false,
        };

        /// <summary>A Texture2D's graphicsFormat: ARGB32 and Alpha8 report the unnamed values above;
        /// other formats as <see cref="GetGraphicsFormat(TextureFormat, bool)"/>.</summary>
        internal static GraphicsFormat Texture2DGraphicsFormat(TextureFormat format, bool isSRGB) => format switch
        {
            TextureFormat.ARGB32 => isSRGB ? Texture2DARGB32SRGB : Texture2DARGB32UNorm,
            TextureFormat.Alpha8 => Texture2DAlpha8,
            _ when Unbound.Runtime.BlockFormats.IsCrunch(format) => GetGraphicsFormat(Unbound.Runtime.BlockFormats.Uncrunched(format), isSRGB),
            _ => GetGraphicsFormat(format, isSRGB),
        };

        /// <summary>The texture format of a graphics format, as Unity 6000.0.71f1 answers
        /// (tests/projects/formatmapping): R8_UNorm is R8, not Alpha8 (whose graphics format is
        /// another), and a few graphics formats name a texture format they do not come from.</summary>
        public static TextureFormat GetTextureFormat(GraphicsFormat format)
        {
            if (Compat.DefaultConstructorStateMeasured)
            {
                if (format == Texture2DAlpha8) return TextureFormat.Alpha8;
                if (format == Texture2DARGB32UNorm || format == Texture2DARGB32SRGB) return TextureFormat.ARGB32;
            }
            if (format == GraphicsFormat.B8G8R8A8_UNorm || format == GraphicsFormat.B8G8R8A8_SRGB)
                return TextureFormat.BGRA32;
            foreach (var (graphics, texture) in s_TextureFormatsOfGraphicsOnly)
                if (graphics == format) return texture;
            foreach (var (t, linear, srgb) in s_TextureFormats)
                if (t != TextureFormat.Alpha8 && (linear == format || srgb == format)) return t;
            return 0;
        }

        /// <summary>The texture formats 6000.0's enum does not name that GetTextureFormat answers for
        /// B8G8R8 and DXT3 graphics formats (tests/projects/formatmapping).</summary>
        const TextureFormat UnnamedBGR24 = (TextureFormat)8, UnnamedDXT3 = (TextureFormat)11;

        /// <summary>The texture format a texture created from <paramref name="format"/> stores its
        /// pixels in: <see cref="GetTextureFormat"/>'s, except the unnamed ones Unbound has no storage
        /// for (0: the caller's fallback).</summary>
        internal static TextureFormat StoredTextureFormat(GraphicsFormat format)
        {
            var t = GetTextureFormat(format);
            return t == UnnamedBGR24 || t == UnnamedDXT3 ? 0 : t;
        }

        /// <summary>Graphics formats whose texture format the forward table does not give back.</summary>
        static readonly (GraphicsFormat Graphics, TextureFormat Texture)[] s_TextureFormatsOfGraphicsOnly =
        {
            (GraphicsFormat.B8G8R8_UNorm, UnnamedBGR24),
            (GraphicsFormat.B8G8R8_SRGB, UnnamedBGR24),
            (GraphicsFormat.RGBA_DXT3_UNorm, UnnamedDXT3),
            (GraphicsFormat.RGBA_DXT3_SRGB, UnnamedDXT3),
            (GraphicsFormat.RGB_PVRTC_2Bpp_UNorm, TextureFormat.PVRTC_RGB2),
            (GraphicsFormat.RGB_PVRTC_2Bpp_SRGB, TextureFormat.PVRTC_RGB2),
            (GraphicsFormat.RGBA_PVRTC_2Bpp_UNorm, TextureFormat.PVRTC_RGBA2),
            (GraphicsFormat.RGBA_PVRTC_2Bpp_SRGB, TextureFormat.PVRTC_RGBA2),
            (GraphicsFormat.RGB_PVRTC_4Bpp_UNorm, TextureFormat.PVRTC_RGB4),
            (GraphicsFormat.RGB_PVRTC_4Bpp_SRGB, TextureFormat.PVRTC_RGB4),
            (GraphicsFormat.RGBA_PVRTC_4Bpp_UNorm, TextureFormat.PVRTC_RGBA4),
            (GraphicsFormat.RGBA_PVRTC_4Bpp_SRGB, TextureFormat.PVRTC_RGBA4),
            (GraphicsFormat.YUV2, TextureFormat.YUY2),
        };

        // ------------------------------------------------------------ render texture formats

        public static GraphicsFormat GetGraphicsFormat(RenderTextureFormat format, bool isSRGB)
        {
            switch (format)
            {
                case RenderTextureFormat.ARGB32:
                    return isSRGB ? GraphicsFormat.R8G8B8A8_SRGB : GraphicsFormat.R8G8B8A8_UNorm;
                // The device's LDR format (B8G8R8A8 on Metal: tests/projects/urp CapsProbe).
                case RenderTextureFormat.Default:
                    return Unbound.Runtime.GraphicsDeviceProfile.Current.Ldr(isSRGB);
                case RenderTextureFormat.BGRA32: return isSRGB ? GraphicsFormat.B8G8R8A8_SRGB : GraphicsFormat.B8G8R8A8_UNorm;
                case RenderTextureFormat.ARGBHalf:
                case RenderTextureFormat.DefaultHDR: return GraphicsFormat.R16G16B16A16_SFloat;
                case RenderTextureFormat.ARGBFloat: return GraphicsFormat.R32G32B32A32_SFloat;
                case RenderTextureFormat.RGFloat: return GraphicsFormat.R32G32_SFloat;
                case RenderTextureFormat.RGHalf: return GraphicsFormat.R16G16_SFloat;
                case RenderTextureFormat.RFloat: return GraphicsFormat.R32_SFloat;
                case RenderTextureFormat.RHalf: return GraphicsFormat.R16_SFloat;
                case RenderTextureFormat.R8: return GraphicsFormat.R8_UNorm;
                case RenderTextureFormat.R16: return GraphicsFormat.R16_UNorm;
                case RenderTextureFormat.RG16: return GraphicsFormat.R8G8_UNorm;
                case RenderTextureFormat.RG32: return GraphicsFormat.R16G16_UNorm;
                case RenderTextureFormat.ARGB64: return GraphicsFormat.R16G16B16A16_UNorm;
                case RenderTextureFormat.RGBAUShort: return GraphicsFormat.R16G16B16A16_UInt;
                case RenderTextureFormat.ARGBInt: return GraphicsFormat.R32G32B32A32_SInt;
                case RenderTextureFormat.RGInt: return GraphicsFormat.R32G32_SInt;
                case RenderTextureFormat.RInt: return GraphicsFormat.R32_SInt;
                case RenderTextureFormat.RGB565: return GraphicsFormat.B5G6R5_UNormPack16;
                case RenderTextureFormat.ARGB4444: return GraphicsFormat.B4G4R4A4_UNormPack16;
                case RenderTextureFormat.ARGB1555: return GraphicsFormat.B5G5R5A1_UNormPack16;
                case RenderTextureFormat.ARGB2101010: return GraphicsFormat.A2B10G10R10_UNormPack32;
                case RenderTextureFormat.RGB111110Float: return GraphicsFormat.B10G11R11_UFloatPack32;
                case RenderTextureFormat.BGRA10101010_XR:
                    return isSRGB ? GraphicsFormat.A10R10G10B10_XRSRGBPack32 : GraphicsFormat.A10R10G10B10_XRUNormPack32;
                case RenderTextureFormat.BGR101010_XR:
                    return isSRGB ? GraphicsFormat.R10G10B10_XRSRGBPack32 : GraphicsFormat.R10G10B10_XRUNormPack32;
                case RenderTextureFormat.Depth:
                case RenderTextureFormat.Shadowmap: return GraphicsFormat.None;
                default: return GraphicsFormat.None;
            }
        }

        /// <summary><c>Default</c> read-write is sRGB in linear-space projects.</summary>
        public static GraphicsFormat GetGraphicsFormat(RenderTextureFormat format, RenderTextureReadWrite readWrite)
        {
            bool srgb = readWrite == RenderTextureReadWrite.sRGB
                || readWrite == RenderTextureReadWrite.Default && QualitySettings.activeColorSpace == ColorSpace.Linear;
            return GetGraphicsFormat(format, srgb);
        }

        /// <summary>What GetRenderTextureFormat answers for a format no RenderTextureFormat names
        /// (also None and the depth and stencil formats): the value past the last one (Unity
        /// 6000.0.71f1, tests/projects/defaultcontrols rtformat.*).</summary>
        const RenderTextureFormat NoRenderTextureFormat = (RenderTextureFormat)29;

        /// <summary>What it answers for YUV2, a value RenderTextureFormat does not name (Unity
        /// 6000.0.71f1, tests/projects/defaultcontrols rtformat.141.YUV2).</summary>
        const RenderTextureFormat VideoRenderTextureFormat = (RenderTextureFormat)21;

        /// <summary>The RenderTextureFormat of a graphics format, every one measured in Unity
        /// 6000.0.71f1 (tests/projects/defaultcontrols rtformat.*); other releases keep the
        /// previous, unmeasured mapping of the formats it does not list.</summary>
        public static RenderTextureFormat GetRenderTextureFormat(GraphicsFormat format)
        {
            bool measured = Compat.DefaultConstructorStateMeasured;
            switch (format)
            {
                case GraphicsFormat.R8G8B8A8_SRGB:
                case GraphicsFormat.R8G8B8A8_UNorm: return RenderTextureFormat.ARGB32;
                case GraphicsFormat.B8G8R8A8_SRGB:
                case GraphicsFormat.B8G8R8A8_UNorm: return RenderTextureFormat.BGRA32;
                case GraphicsFormat.R16G16B16A16_SFloat: return RenderTextureFormat.ARGBHalf;
                case GraphicsFormat.R32G32B32A32_SFloat: return RenderTextureFormat.ARGBFloat;
                case GraphicsFormat.R32G32_SFloat: return RenderTextureFormat.RGFloat;
                case GraphicsFormat.R16G16_SFloat: return RenderTextureFormat.RGHalf;
                case GraphicsFormat.R32_SFloat: return RenderTextureFormat.RFloat;
                case GraphicsFormat.R16_SFloat: return RenderTextureFormat.RHalf;
                case GraphicsFormat.R8_UNorm: return RenderTextureFormat.R8;
                case GraphicsFormat.R16_UNorm: return RenderTextureFormat.R16;
                case GraphicsFormat.R8G8_UNorm: return RenderTextureFormat.RG16;
                case GraphicsFormat.R16G16_UNorm: return RenderTextureFormat.RG32;
                case GraphicsFormat.R16G16B16A16_UNorm: return RenderTextureFormat.ARGB64;
                case GraphicsFormat.R16G16B16A16_UInt: return RenderTextureFormat.RGBAUShort;
                case GraphicsFormat.R32G32B32A32_SInt: return RenderTextureFormat.ARGBInt;
                case GraphicsFormat.R32G32_SInt: return RenderTextureFormat.RGInt;
                case GraphicsFormat.R32_SInt: return RenderTextureFormat.RInt;
                case GraphicsFormat.B5G6R5_UNormPack16: return RenderTextureFormat.RGB565;
                case GraphicsFormat.B4G4R4A4_UNormPack16: return RenderTextureFormat.ARGB4444;
                case GraphicsFormat.B5G5R5A1_UNormPack16: return RenderTextureFormat.ARGB1555;
                case GraphicsFormat.A2B10G10R10_UNormPack32: return RenderTextureFormat.ARGB2101010;
                case GraphicsFormat.B10G11R11_UFloatPack32: return RenderTextureFormat.RGB111110Float;
                case GraphicsFormat.R8_SRGB when measured: return RenderTextureFormat.R8;
                case GraphicsFormat.R8G8_SRGB when measured: return RenderTextureFormat.RG16;
                case GraphicsFormat.A2R10G10B10_UNormPack32 when measured: return RenderTextureFormat.ARGB2101010;
                case GraphicsFormat.R10G10B10_XRUNormPack32 when measured: return RenderTextureFormat.BGR101010_XR;
                case GraphicsFormat.A10R10G10B10_XRUNormPack32 when measured: return RenderTextureFormat.BGRA10101010_XR;
                case GraphicsFormat.YUV2 when measured: return VideoRenderTextureFormat;
                case GraphicsFormat.None: return measured ? NoRenderTextureFormat : RenderTextureFormat.Depth;
                default: return measured ? NoRenderTextureFormat : RenderTextureFormat.ARGB32;
            }
        }
    }
}
