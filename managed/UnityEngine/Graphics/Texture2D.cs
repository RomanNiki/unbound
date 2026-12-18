using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;
using Unbound.Runtime;
using UnityEngine.Experimental.Rendering;

namespace UnityEngine
{
    /// <summary>A 2D texture: imported from an asset (pixels on the native side), or made by code
    /// (pixels kept here and uploaded on Apply).</summary>
    [ClassId(28)]
    [global::UnityEngine.@ExcludeFromPresetAttribute] [global::UnityEngine.@HelpURLAttribute("texture-type-default")] public sealed partial class Texture2D : Texture
    {
        sealed class Texture2DState : Unbound.Runtime.ISharedAssetState
        {
            internal TextureFormat m_Format = TextureFormat.RGBA32;
            internal bool m_ResizeMemoryPendingApply;
            internal bool m_ScriptTextureStorage;
            internal int m_MipCount = 1;
            internal int m_GpuMipCount = 1;
            internal bool m_IsReadable;
            internal bool m_Linear;
            internal int m_UsageMode;
            internal Color32[] m_Pixels;
            internal Color[] m_Hdr;
            internal byte[] m_Raw;
            internal byte[] m_SourceRaw;
            internal bool m_PixelsDirty;
            internal string m_AssetGuid;
            internal uint m_ImportUpdateCount;
            internal TextureFormat? m_SourceFormat;
            internal int m_SourceMips;
            internal bool m_AlphaIsTransparency;
            internal bool m_IgnoreMipmapLimit;
            internal bool m_QuietApply;
            internal byte[] m_GpuTexels;
            internal string m_ImportedFrom;
            internal Color32[][] m_MipPixels;
            internal Color[][] m_MipHdr;
            internal byte[] m_UnreadableRaw;
            internal byte[] m_Store;
            internal int[] m_StoreOffsets;
            internal GCHandle m_StorePin;
            internal Unity.Collections.LowLevel.Unsafe.AtomicSafetyHandle m_StoreSafety;
            internal Unity.Collections.LowLevel.Unsafe.AtomicSafetyHandle m_RetiredSafety;
            internal GCHandle m_RetiredPin;
            internal ulong[] m_BlockCellHashes;
            internal bool m_BlockCellsDirty;
            internal byte[] m_CrunchBlocks;
            internal ulong m_CrunchHash;
            internal int m_CrunchArchiveLength = -1;
            internal bool m_StreamingRead, m_Streaming, m_StreamsLevels, m_StreamingCopy;
            internal int m_StreamingPriority;
            internal int m_RequestedMipmapLevel = -1, m_MinimumMipmapLevel = -1, m_LoadedMipmapLevel;
            internal bool m_LoadAllMips;
            internal int m_StreamingIndex = -1;
            internal TextureStreamingManager.TrackingKind m_StreamingKind;
        }
        readonly Texture2DState m_State = new Texture2DState();

        internal TextureFormat m_Format { get => m_State.m_Format; set => m_State.m_Format = value; }
        internal bool m_ResizeMemoryPendingApply { get => m_State.m_ResizeMemoryPendingApply; set => m_State.m_ResizeMemoryPendingApply = value; }
        /// <summary>The texture started in a public runtime constructor, including empty images.</summary>
        internal bool m_ScriptTextureStorage { get => m_State.m_ScriptTextureStorage; set => m_State.m_ScriptTextureStorage = value; }
        internal int m_MipCount { get => m_State.m_MipCount; set => m_State.m_MipCount = value; }
        /// <summary>Mip levels of the renderer's copy, kept for sampler-only updates.</summary>
        int m_GpuMipCount { get => m_State.m_GpuMipCount; set => m_State.m_GpuMipCount = value; }
        internal bool m_IsReadable { get => m_State.m_IsReadable; set => m_State.m_IsReadable = value; }
        internal bool m_Linear
        {
            get => m_State.m_Linear;
            set
            {
                if (m_State.m_Linear != value)
                {
                    m_State.m_Linear = value;
                    s_SyncEpoch++;
                }
            }
        }
        /// <summary>How an imported lightmap stores its HDR radiance as bytes
        /// (<see cref="HdrDecode"/>; 1 double LDR, 2 RGBM, 0 none).</summary>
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
        /// <summary>CPU pixels of a texture made by code, bottom row first.</summary>
        internal Color32[] m_Pixels
        {
            get => m_State.m_Pixels;
            set
            {
                m_State.m_Pixels = value;
                if (value != null) m_State.m_Raw = null;
            }
        }
        /// <summary>The CPU pixels instead of <see cref="m_Pixels"/> for floating point formats
        /// (RGBAHalf, RFloat, ...): their values are not bytes.</summary>
        internal Color[] m_Hdr
        {
            get => m_State.m_Hdr;
            set
            {
                m_State.m_Hdr = value;
                if (value != null) m_State.m_Raw = null;
            }
        }
        /// <summary>A serialized texture's mip chain in its own format (Alpha8: a byte a pixel), kept
        /// instead of <see cref="m_Pixels"/> until a script reads or writes pixels.</summary>
        internal byte[] m_Raw { get => m_State.m_Raw; set => m_State.m_Raw = value; }
        byte[] m_SourceRaw { get => m_State.m_SourceRaw; set => m_State.m_SourceRaw = value; }
        internal long RawBytes => (m_Raw?.LongLength ?? 0) + (m_UnreadableRaw?.LongLength ?? 0) + (m_SourceRaw?.LongLength ?? 0) + (m_Store?.LongLength ?? 0);
        internal bool m_PixelsDirty
        {
            get => m_State.m_PixelsDirty;
            set
            {
                if (value && !m_State.m_PixelsDirty) Texture.s_SyncEpoch++;
                m_State.m_PixelsDirty = value;
            }
        }

        internal override bool HasPendingGpuSync =>
            IsExternalTexture ? base.HasPendingGpuSync
            : m_PixelsDirty || (m_NativeHandle == 0 && (HasCpuTexels || SourceBlocks));
        /// <summary>The asset GUID of an imported texture.</summary>
        internal string m_AssetGuid { get => m_State.m_AssetGuid; set => m_State.m_AssetGuid = value; }
        /// <summary>The update count when the texture was (re)imported.</summary>
        uint m_ImportUpdateCount { get => m_State.m_ImportUpdateCount; set => m_State.m_ImportUpdateCount = value; }

        /// <summary>Whether the texels are still the import's: imported, no texels held on the CPU
        /// (which scripts may have written) and not updated since the import.</summary>
        internal bool TexelsAsImported => m_AssetGuid != null && updateCount == m_ImportUpdateCount
            && m_Pixels == null && m_Hdr == null && m_Raw == null && m_Store == null && m_UnreadableRaw == null;

        Texture2D() { }

        public Texture2D(int width, int height)
        {
            m_IgnoreMipmapLimit = ScriptTextureIgnoresMipmapLimit;
            if (width == 0 && height == 0)
            {
                m_ScriptTextureStorage = true;
                InitEmpty(TextureFormat.RGBA32, false);
            }
            else Init(width, height, TextureFormat.RGBA32, -1, false);
        }

        public Texture2D(int width, int height, TextureFormat textureFormat, bool mipChain) : this(width, height, textureFormat, mipChain, false) { }

        public Texture2D(int width, int height, TextureFormat textureFormat, bool mipChain, bool linear)
        {
            m_IgnoreMipmapLimit = ScriptTextureIgnoresMipmapLimit;
            Init(width, height, textureFormat, mipChain ? -1 : 1, linear);
        }

        public Texture2D(int width, int height, TextureFormat textureFormat, int mipCount, bool linear)
        {
            m_IgnoreMipmapLimit = ScriptTextureIgnoresMipmapLimit;
            Init(width, height, textureFormat, mipCount, linear);
        }

        public Texture2D(int width, int height, TextureFormat textureFormat, bool mipChain, bool linear, bool createUninitialized)
        {
            m_IgnoreMipmapLimit = ScriptTextureIgnoresMipmapLimit;
            Init(width, height, textureFormat, mipChain ? -1 : 1, linear, createUninitialized: createUninitialized);
        }

        public Texture2D(int width, int height, GraphicsFormat format, TextureCreationFlags flags)
            : this(width, height, format, (flags & TextureCreationFlags.MipChain) != 0 ? -1 : 1, flags) { }

        /// <summary>A texture made by script ignores the mipmap limit (Unity's Texture2D C#: its
        /// constructors without a MipmapLimitDescriptor ask for none; matches the Unity 6000.0.71f1
        /// Editor's written file, tests/projects/scenesave create-assets, engine-assets).</summary>
        const bool ScriptTextureIgnoresMipmapLimit = true;

        public Texture2D(int width, int height, GraphicsFormat format, int mipCount, TextureCreationFlags flags)
            : this(width, height, format, mipCount, flags, new MipmapLimitDescriptor(!ScriptTextureIgnoresMipmapLimit, null)) { }

        public Texture2D(int width, int height, DefaultFormat format, TextureCreationFlags flags)
            : this(width, height, SystemInfo.GetGraphicsFormat(format), flags) { }

        public Texture2D(int width, int height, DefaultFormat format, int mipCount, TextureCreationFlags flags)
            : this(width, height, SystemInfo.GetGraphicsFormat(format), mipCount, flags) { }

        public Texture2D(int width, int height, DefaultFormat format, int mipCount, TextureCreationFlags flags, MipmapLimitDescriptor mipmapLimitDescriptor)
            : this(width, height, SystemInfo.GetGraphicsFormat(format), mipCount, flags, mipmapLimitDescriptor) { }

        public Texture2D(int width, int height, GraphicsFormat format, int mipCount, TextureCreationFlags flags, MipmapLimitDescriptor mipmapLimitDescriptor)
        {
            bool useMipmapLimit = mipmapLimitDescriptor.useMipmapLimit;
            if ((flags & TextureCreationFlags.IgnoreMipmapLimit) != 0)
                useMipmapLimit = false;
            ApplyMipmapLimitDescriptor(new MipmapLimitDescriptor(useMipmapLimit, mipmapLimitDescriptor.groupName));
            // A format the device cannot sample is refused: the texture is left destroyed (== null),
            // as the Editor's (measured for A2B10G10R10_UNormPack32 and integer formats on its
            // OpenGLCore device, tests/projects/textureformats .new).
            if (!SystemInfo.IsFormatSupported(format, GraphicsFormatUsage.Sample))
            {
                Debug.LogError($"Texture creation failed. '{format}' is not supported for Sample usage on this platform. Use 'SystemInfo.IsFormatSupported' C# API to check format support.");
                MarkDestroyed();
                return;
            }
            Init(width, height, TextureFormatOf(format), mipCount, !GraphicsFormatUtility.IsSRGBFormat(format),
                requestedFormat: format);
        }

        public Texture2D(int width, int height, TextureFormat textureFormat, int mipCount, bool linear, bool createUninitialized)
        {
            m_IgnoreMipmapLimit = ScriptTextureIgnoresMipmapLimit;
            Init(width, height, textureFormat, mipCount, linear, createUninitialized: createUninitialized);
        }

        public Texture2D(int width, int height, TextureFormat textureFormat, int mipCount, bool linear, bool createUninitialized, MipmapLimitDescriptor mipmapLimitDescriptor)
        {
            ApplyMipmapLimitDescriptor(mipmapLimitDescriptor);
            Init(width, height, textureFormat, mipCount, linear, createUninitialized: createUninitialized);
        }

        [global::System.Obsolete("Please provide mipmap limit information using a MipmapLimitDescriptor argument", false)]
        public Texture2D(int width, int height, DefaultFormat format, int mipCount, string mipmapLimitGroupName, TextureCreationFlags flags)
            : this(width, height, format, mipCount, flags, new MipmapLimitDescriptor(true, mipmapLimitGroupName)) { }

        [global::System.Obsolete("Please provide mipmap limit information using a MipmapLimitDescriptor argument", false)]
        public Texture2D(int width, int height, GraphicsFormat format, int mipCount, string mipmapLimitGroupName, TextureCreationFlags flags)
            : this(width, height, format, mipCount, flags, new MipmapLimitDescriptor(true, mipmapLimitGroupName)) { }

        [global::System.Obsolete("Please provide mipmap limit information using a MipmapLimitDescriptor argument", false)]
        public Texture2D(int width, int height, TextureFormat textureFormat, int mipCount, bool linear, bool createUninitialized, bool ignoreMipmapLimit, string mipmapLimitGroupName)
            : this(width, height, textureFormat, mipCount, linear, createUninitialized, new MipmapLimitDescriptor(!ignoreMipmapLimit, mipmapLimitGroupName)) { }

        internal override string ImportedAssetGuid => m_AssetGuid;

        void ApplyMipmapLimitDescriptor(MipmapLimitDescriptor descriptor)
        {
            m_IgnoreMipmapLimit = !descriptor.useMipmapLimit;
            ApplyMipmapLimitDescriptorInternal(descriptor);
        }

        /// <summary>The texture format holding a graphics format's pixels (RGBA32 for formats with
        /// no texture format).</summary>
        static TextureFormat TextureFormatOf(GraphicsFormat format)
        {
            var t = GraphicsFormatUtility.StoredTextureFormat(format);
            return t == 0 ? TextureFormat.RGBA32 : t;
        }

        /// <summary>The engine's size check of a texture being made or reinitialized: a side of
        /// zero or less is refused with its error, after an assertion for a negative side (the
        /// Unity 6000.0.71f1 Editor, tests/projects/apierrors `texture.new_*`, `texture.reinitialize_*`).</summary>
        static bool SidesValid(int width, int height)
        {
            if (width > 0 && height > 0) return true;
            if (width < 0 || height < 0)
                Log.Engine(LogType.Assert, "Assertion failed on expression: '!((width >> minSizeLog2) < 1 && (height >> minSizeLog2) < 1 && (depth >> minSizeLog2) < 1)'", null);
            Log.Engine(LogType.Error, width <= 0 ? "Texture must have width greater than 0." : "Texture must have height greater than 0.", null);
            return false;
        }

        void Init(int width, int height, TextureFormat format, int mipCount, bool linear, bool constructor = true,
            GraphicsFormat? requestedFormat = null, bool createUninitialized = false, bool skipGreyFill = false)
        {
            CheckMainThreadCreation("SupportsTextureFormatNative");
            if (!SidesValid(width, height)) throw new UnityException("Failed to create texture because of invalid parameters.");
            // Block formats need block-sized sides (checked before anything changes).
            bool measuredConstructor = constructor && Compat.TextureBlockSizeDiagnosticsMeasured;
            bool blockSized = measuredConstructor
                ? ConstructorBlockSized(width, height, format, linear, requestedFormat)
                : BlockSized(format, width, height);
            if (!blockSized)
                throw new UnityException("Failed to create texture because of invalid parameters.");
            ReleaseStore();
            m_ResizeMemoryPendingApply = false;
            m_AstcMemoryPendingUpload = false;
            m_Width = width;
            m_Height = height;
            m_Format = format;
            int fullMips = LayeredPixels.FullMipCount(width, height, 1);
            if (mipCount > fullMips) throw new UnityException("Failed to create texture because its mip count exceeds its dimensions.");
            if (constructor) m_ScriptTextureStorage = true;
            m_MipCount = mipCount <= 0 ? fullMips : mipCount;
            m_Linear = linear;
            m_IsReadable = true;
            m_FrozenMipmapLimit = -1;
            m_Raw = null;
            m_MipPixels = null;
            m_MipHdr = null;
            m_UnreadableRaw = null;
            m_SourceFormat = null;
            m_SourceMips = 0;
            m_SourceRaw = null;
            RefreshStreamingEligibility();
            ResetCrunch();
            m_BlockCellHashes = null;
            m_BlockCellsDirty = false;
            m_AssetGuid = null;
            if (BlockFormats.BlockBytes(format) > 0)
            {
                InitBlocks(format);
                if (constructor) RecordInitialAstcMemory(format, createUninitialized);
                TextureStreamingManager.OnTextureCreatedOrChanged(this);
                return;
            }
            // A new texture is grey (205,205,205,205) until written, as in Unity.
            // Compact coded formats stay in their native byte layout (m_Raw) until a pixel API
            // needs expanded cells, avoiding 2x-16x Color/Color32 bloat (e.g. R16 2B vs Color 16B).
            if (CompactRawFormat(format))
            {
                m_Pixels = null;
                m_Hdr = null;
                InitCompactGreyRaw();
            }
            else if (Texture2DTexels.FloatStored(format))
            {
                m_Pixels = null;
                m_Hdr = new Color[width * height];
                var grey = new Color(205f / 255f, 205f / 255f, 205f / 255f, 205f / 255f);
                for (int i = 0; i < m_Hdr.Length; i++) m_Hdr[i] = grey;
            }
            else
            {
                m_Hdr = null;
                m_Pixels = new Color32[width * height];
                if (!skipGreyFill)
                    Array.Fill(m_Pixels, new Color32(205, 205, 205, 205));
            }
            m_PixelsDirty = true;
            if (constructor && (requestedFormat is GraphicsFormat graphics
                ? GraphicsFormatUtility.IsCompressedFormat(graphics)
                : GraphicsFormatUtility.IsCompressedFormat(format)))
            {
                string requested = requestedFormat?.ToString() ?? format.ToString();
                Log.Write(LogType.Warning, $"{Log.DiagnosticPrefix}Texture2D uses uncompressed fallback storage for '{requested}'.",
                    "", null);
            }
            TextureStreamingManager.OnTextureCreatedOrChanged(this);
        }

        /// <summary>The texture <c>ScreenCapture.CaptureScreenshotAsTexture</c> returns for a size
        /// below one: ARGB32, linear, readable, 0x0 and without pixels (tests/projects/screencapture).</summary>
        internal static Texture2D EmptyCapture()
        {
            var texture = new Texture2D();
            texture.InitEmpty(TextureFormat.ARGB32, true);
            return texture;
        }

        /// <summary>Creates a linear, readable, single-mip RGBA32 texture populated directly from
        /// captured RGBA bytes without an intermediate grey fill.</summary>
        internal static Texture2D FromCapturedRgba32(int width, int height, byte[] bytes)
        {
            var texture = new Texture2D();
            texture.m_IgnoreMipmapLimit = ScriptTextureIgnoresMipmapLimit;
            texture.Init(width, height, TextureFormat.RGBA32, 1, linear: true, skipGreyFill: true);
            bytes.AsSpan(0, width * height * 4).CopyTo(MemoryMarshal.AsBytes(texture.m_Pixels.AsSpan()));
            texture.CpuTexelsChanged();
            return texture;
        }

        void InitEmpty(TextureFormat format, bool linear)
        {
            CheckMainThreadCreation("Internal_CreateEmptyImpl");
            m_Format = format;
            m_Linear = linear;
            m_IsReadable = true;
            m_FrozenMipmapLimit = -1;
            m_Name = "";
        }

        public TextureFormat format => m_SourceFormat ?? m_Format;

        /// <summary>A serialized texture's own format and mip count when Unbound keeps its pixels in
        /// another (an AssetBundle's block-compressed texture, decoded).</summary>
        TextureFormat? m_SourceFormat { get => m_State.m_SourceFormat; set => m_State.m_SourceFormat = value; }
        int m_SourceMips { get => m_State.m_SourceMips; set => m_State.m_SourceMips = value; }
        internal override GraphicsFormat GraphicsFormatOf() =>
            GraphicsFormatUtility.Texture2DGraphicsFormat(format, !m_Linear && QualitySettings.activeColorSpace == ColorSpace.Linear);
        public override bool isReadable => m_IsReadable;

        internal bool HasCpuTexels => m_Pixels != null || m_Hdr != null || m_Raw != null || CellStore;

        /// <summary>Toggles CPU readability for <c>FontEngineEditorUtilities.SetAtlasTextureIsReadable</c>
        /// while preserving pixel data across unreadable/readable transitions (measured on Unity
        /// 6000.0.71f1, <c>tests/projects/textcoreevents</c> <c>fontatlas.*</c>).</summary>
        internal void SetAtlasReadableInternal(bool isReadable)
        {
            if (m_IsReadable == isReadable) return;
            if (isReadable)
            {
                m_IsReadable = true;
                if (!SourceBlocks && m_Pixels == null && m_Hdr == null && m_Raw == null && m_UnreadableRaw != null)
                {
                    m_Raw = m_UnreadableRaw;
                    m_UnreadableRaw = null;
                }
                return;
            }

            if (m_NativeHandle == 0 && HasCpuTexels)
                Upload();

            byte[] rawCopy = null;
            if (!SourceBlocks && m_Width > 0 && m_Height > 0)
            {
                if (m_Store != null) rawCopy = m_Store;
                else if (m_Raw != null) rawCopy = m_Raw.Length > RawChainSize() ? RawExactOrSlice(m_Raw) : m_Raw;
                else if (m_Pixels != null || m_Hdr != null) rawCopy = EncodeMipChain();
            }
            RetireStore();
            m_Pixels = null;
            m_Hdr = null;
            m_Raw = null;
            m_MipPixels = null;
            m_MipHdr = null;
            m_GpuTexels = null;
            m_UnreadableRaw = rawCopy;
            m_IsReadable = false;
        }
        internal override int MipmapCount() => m_SourceMips > 0 ? m_SourceMips : m_MipCount;
        public bool alphaIsTransparency { get => m_State.m_AlphaIsTransparency; set => m_State.m_AlphaIsTransparency = value; }
        internal bool isPreProcessed => false;
        [Unbound.EditorFaithful("virtual texturing is an HDRP-only, opt-in player setting: no texture of a built-in or URP project is VT-only")]
        public bool vtOnly => false;
        internal bool m_IgnoreMipmapLimit { get => m_State.m_IgnoreMipmapLimit; set => m_State.m_IgnoreMipmapLimit = value; }

        /// <summary>Whether the quality level's mipmap limit leaves the texture whole. Only a
        /// readable texture's flag can be set (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/mipmaplimit ignoreFlipped.*.set); the change applies at once.</summary>
        public bool ignoreMipmapLimit
        {
            get => m_IgnoreMipmapLimit;
            set
            {
                if (!isReadable)
                    throw new UnityException($"Failed to toggle ignoreMipmapLimit, Texture '{name}' is not readable. You can make the texture readable in the Texture Import Settings.");
                m_IgnoreMipmapLimit = value;
                SyncMipmapLimit();
                TextureStreamingManager.OnTextureMipmapLimitChanged(this);
            }
        }

        internal override int MipmapLimitMaxDrop => m_IgnoreMipmapLimit ? 0 : MaxMipmapLimit(m_Width, m_Height, MipmapCount());

        public string mipmapLimitGroup
        {
            get
            {
                if (!Compat.MipmapLimitGroupsMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Texture2D.mipmapLimitGroup");
                    return null;
                }
                EnsureImportedMipmapLimitGroup();
                return m_MipmapLimitGroupName ?? "";
            }
        }

        /// <summary>The top mips the quality level's limit drops: what the renderer samples
        /// (tests/projects/mipmaplimit, tests/projects/mipmaplimitgroups).</summary>
        public int activeMipmapLimit => Math.Min(EffectiveActiveMipmapLimit, MipmapLimitMaxDrop);



        public static Texture2D whiteTexture => DefaultTextures.White;
        public static Texture2D blackTexture => DefaultTextures.Black;
        public static Texture2D redTexture => DefaultTextures.Red;
        public static Texture2D grayTexture => DefaultTextures.Gray;
        public static Texture2D linearGrayTexture => DefaultTextures.LinearGray;
        public static Texture2D normalTexture => DefaultTextures.Normal;

        /// <summary>The cells for an engine path that reads or writes <see cref="m_Pixels"/> itself:
        /// decoded from the raw data when only that is kept, taken back from a pixel data store.</summary>
        internal Color32[] EnsurePixels()
        {
            DecodeRaw();
            RefreshBlockCells();
            LeaveStore();
            return m_Pixels;
        }

        void DecodeRaw()
        {
            if (m_Raw != null)
            {
                var raw = m_Raw;
                m_Raw = null;
                DecodeMipChain(raw);
            }
        }

        /// <summary>Throws unless the texture is readable; makes its pixel cells available unless
        /// `pixels` is false (raw-data calls of a compressed texture made by code need its blocks
        /// alone) or `decodeRaw` is false (raw/store/upload paths operate directly on compact `m_Raw`).</summary>
        void RequireReadable(bool pixelArray = false, bool pixels = true, bool decodeRaw = true, [System.Runtime.CompilerServices.CallerMemberName] string caller = null)
        {
            CheckExternalCpu(caller, "Texture2D");
            if (pixelArray && m_Width == 0 && m_Height == 0)
                throw new ArgumentException("Texture contains no pixel data.");
            if (!m_IsReadable)
            {
                string message = UnreadableTextureMessage;
                if (pixelArray) throw new ArgumentException(message);
                throw new UnityException(message);
            }
            if (decodeRaw) DecodeRaw();
            // Whole-level reads see blocks written through views (single texels read them from
            // the blocks directly, Read).
            if (pixelArray) RefreshBlockCells();
            if (m_Pixels == null && m_Hdr == null && !CellStore && (decodeRaw || m_Raw == null))
            {
                // A compressed texture made by code decodes its blocks when its pixels are read.
                if (SourceBlocks && m_AssetGuid == null)
                {
                    if (pixels) DecodeAllBlocks();
                    return;
                }
                if (m_IsReadable && m_AssetGuid != null) FetchImportedPixels();
                if (m_Pixels == null && m_Hdr == null && !CellStore && (decodeRaw || m_Raw == null))
                    throw new UnityException(UnreadableTextureMessage);
            }
        }

        /// <summary>A texture of a serialized file (a built-in one), uploaded by the renderer from
        /// the file; null when it cannot be read.</summary>
        internal static Texture2D FromSerialized(string guid, long fileId)
        {
            Texture2D texture;
            using (ObjectRegistry.AsAssets())
                texture = new Texture2D(1, 1) { IsPersistentAsset = true };
            texture.m_Pixels = null;
            texture.m_IsReadable = false;
            texture.m_PixelsDirty = false;
            texture.m_NativeHandle = RenderHandles.Next();
            try
            {
                var json = Native.Call("load-texture-object", JsonSerializer.Serialize(new { guid, fileId, handle = texture.m_NativeHandle }));
                var root = JsonDocument.Parse(json).RootElement;
                texture.m_Name = root.GetProperty("name").GetString() ?? "";
                texture.m_Width = root.GetProperty("width").GetInt32();
                texture.m_Height = root.GetProperty("height").GetInt32();
                texture.m_Format = (TextureFormat)root.GetProperty("format").GetInt32();
                texture.m_MipCount = Math.Max(1, root.GetProperty("mipCount").GetInt32());
                texture.m_GpuMipCount = texture.m_MipCount;
                texture.m_Linear = root.TryGetProperty("linear", out var linear) && linear.GetBoolean();
                TextureStreamingManager.OnTextureCreatedOrChanged(texture);
                return texture;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: texture {fileId} of {guid} could not be loaded: {e.Message}");
                return null;
            }
        }

        /// <summary>The pixels for the engine's own use (a terrain's detail atlas), readable or not.</summary>
        internal Color32[] EnginePixels32() => EnginePixels32OrNull() ?? new Color32[m_Width * m_Height];

        /// <summary>The engine's texels as <see cref="EnginePixels32"/> gives them, or null for an
        /// imported texture whose texels Unbound could not read (no pixels kept, and none fetched
        /// from its import): a caller that must not treat them as black says so.</summary>
        internal Color32[] EnginePixels32OrNull()
        {
            DecodeRaw();
            SyncFromStore();
            RefreshBlockCells();
            if (m_Pixels == null && m_Hdr == null && m_UnreadableRaw != null && m_Store == null)
            {
                // Made non-readable by Apply: decode the kept data for the engine, leaving the
                // texture unreadable to scripts.
                DecodeMipChain(m_UnreadableRaw);
                var decoded = m_Pixels;
                var decodedHdr = m_Hdr;
                m_Pixels = null;
                m_Hdr = null;
                m_MipPixels = null;
                m_MipHdr = null;
                if (decoded != null) return decoded;
                if (decodedHdr != null)
                {
                    var converted = new Color32[decodedHdr.Length];
                    for (int i = 0; i < converted.Length; i++) converted[i] = decodedHdr[i];
                    return converted;
                }
            }
            if (m_Pixels == null && m_Hdr == null && DecodeTopBlocks() is { } blockPixels) return blockPixels;
            if (m_Pixels == null && m_Hdr == null && m_AssetGuid != null) FetchImportedPixels();
            if (m_Pixels != null) return (Color32[])m_Pixels.Clone();
            if (m_Hdr != null)
            {
                var result = new Color32[m_Hdr.Length];
                for (int i = 0; i < result.Length; i++) result[i] = m_Hdr[i];
                return result;
            }
            return m_AssetGuid != null ? null : new Color32[m_Width * m_Height];
        }

        void FetchImportedPixels()
        {
            try
            {
                for (int mip = 0; mip < m_MipCount; mip++)
                {
                    var json = Native.Call("texture-pixels", $"{{\"guid\":\"{JsonEncodedText.Encode(m_AssetGuid ?? string.Empty)}\",\"mip\":{mip}}}");
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    var bytes = Convert.FromBase64String(root.GetProperty("rgba").GetString());
                    if (root.TryGetProperty("format", out var format) && format.GetInt32() == 2)
                    {
                        m_Hdr ??= new Color[m_Width * m_Height];
                        m_Pixels = null;
                        PixelFormats.DecodeFloat(TextureFormat.RGBAFloat, bytes, FloatLevel(mip));
                    }
                    else
                    {
                        m_Pixels ??= new Color32[m_Width * m_Height];
                        PixelFormats.Decode(TextureFormat.RGBA32, bytes, ByteLevel(mip));
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: reading the pixels of {name}: {e.Message}");
            }
        }

        public void Apply(bool updateMipmaps, bool makeNoLongerReadable)
        {
            if (m_Width == 0 && m_Height == 0 && m_IsReadable)
            {
                if (makeNoLongerReadable) m_IsReadable = false;
                return;
            }
            // A block-compressed texture uploads its blocks: its pixels need not be decoded.
            // A compact raw texture without mip regeneration uploads directly from m_Raw without
            // expanding to Color/Color32 arrays.
            bool stayCompactRaw = !SourceBlocks && m_Raw != null && m_Pixels == null && m_Hdr == null
                && !CellStore && (!updateMipmaps || m_MipCount <= 1) && m_Raw.Length >= RawChainSize();
            RequireReadable(pixels: !SourceBlocks, decodeRaw: !stayCompactRaw);
            // A block-compressed texture's levels are its blocks: nothing regenerates them.
            if (updateMipmaps && !SourceBlocks && m_MipCount > 1) GenerateMipChain();
            // The store, when views were handed out, is the raw data itself: kept, not copied.
            // Standalone players drop CPU copies when made unreadable to match Unity's memory model.
            var rawCopy = makeNoLongerReadable && !SourceBlocks && KeepUnreadableCpuCopy
                ? m_Store ?? (stayCompactRaw ? RawExactOrSlice(m_Raw) : EncodeMipChain())
                : null;
            // Unreadable by a script's Apply, it is not uploaded again: it keeps the mips this upload
            // drops. The engine's own applies (an import's postprocessing) leave an asset that
            // keeps its file following the limit.
            if (makeNoLongerReadable && !m_QuietApply) m_FrozenMipmapLimit = activeMipmapLimit;
            // Upload() runs synchronously right below; setting the backing field directly avoids
            // invalidating unrelated materials when uploading in-place under an existing handle
            // (a brand-new handle still bumps Texture.s_SyncEpoch via m_NativeHandle).
            m_State.m_PixelsDirty = true;
            Upload();
            if (m_AstcMemoryPendingUpload || (m_ScriptTextureStorage && !IsPersistentAsset && m_ResizeMemoryPendingApply))
                RecordUploadedAstcMemory(format);
            m_ResizeMemoryPendingApply = false;
            // An asset's pixels applied are an Editor change, saved by SaveAssets, whether it was made
            // this session or read from its file; SetPixel alone does not mark it (matches the Unity
            // 6000.0.71f1 Editor, tests/projects/scenesave engine-assets alphaEdit, native-saves
            // texture.dirtySetPixel, texture.dirty).
            // The engine's own applies (font atlases, terrain alphamaps, imports) mark nothing; a script's,
            // LoadImage's among them, mark the asset.
            if (!m_QuietApply) MarkAssetEdited();
            if (makeNoLongerReadable)
            {
                RetireStore();
                m_Pixels = null;
                m_Hdr = null;
                m_Raw = null;
                m_MipPixels = null;
                m_MipHdr = null;
                m_GpuTexels = null;
                m_UnreadableRaw = rawCopy;
                if (!KeepUnreadableCpuCopy && m_NativeHandle != 0) m_SourceRaw = null;
                m_IsReadable = false;
            }
        }

        public void Apply(bool updateMipmaps) => Apply(updateMipmaps, false);

        bool m_QuietApply { get => m_State.m_QuietApply; set => m_State.m_QuietApply = value; }

        /// <summary>Apply by the engine itself (not a script's edit): the asset is not marked
        /// dirty, and an unreadable result keeps following the texture mipmap limit (only a script's
        /// Apply freezes it). Whether the Editor marks assets its own updates apply (a dynamic
        /// font's atlas, a terrain's alphamaps) is unmeasured; Unbound writes nothing for them.</summary>
        internal void ApplyQuietly(bool updateMipmaps = true, bool makeNoLongerReadable = false)
        {
            m_QuietApply = true;
            try { Apply(updateMipmaps, makeNoLongerReadable); }
            finally { m_QuietApply = false; }
        }

        public void Apply() => Apply(true, false);

        string UnreadableTextureMessage => $"Texture '{name}' is not readable, the texture memory can not be accessed from scripts. You can make the texture readable in the Texture Import Settings.";

        bool RejectUnreadableResize => Compat.TextureResizeMemoryMeasured && !IsExternalTexture && !m_IsReadable;

        public bool Reinitialize(int width, int height)
        {
            MainThreadCheck.Check("Reinitialize");
            if (RejectUnreadableResize) throw new UnityException(UnreadableTextureMessage);
            return Reinitialized(ReinitializeImage(width, height, format, MipmapCount() > 1, m_Linear));
        }

        /// <summary>An sRGB texture stays sRGB in a Linear project and becomes linear in a Gamma one,
        /// whatever the format; a linear texture stays linear (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/tmpatlas Gamma and Linear op.Reinit*, op.LinearReinitRGBA32); elsewhere the
        /// texture keeps its colour space.</summary>
        public bool Reinitialize(int width, int height, TextureFormat format, bool hasMipMap)
        {
            MainThreadCheck.Check("Reinitialize");
            if (RejectUnreadableResize)
            {
                Log.Engine(LogType.Error, "Texture is not readable.", this);
                return false;
            }
            bool linear = m_Linear || (Compat.ReinitializeFormatColorSpaceMeasured && QualitySettings.activeColorSpace != ColorSpace.Linear);
            return Reinitialized(ReinitializeImage(width, height, format, hasMipMap, linear));
        }

        public bool Reinitialize(int width, int height, GraphicsFormat format, bool hasMipMap)
        {
            MainThreadCheck.Check("Reinitialize");
            if (RejectUnreadableResize) throw new UnityException(UnreadableTextureMessage);
            return Reinitialized(ReinitializeImage(width, height, TextureFormatOf(format), hasMipMap, !GraphicsFormatUtility.IsSRGBFormat(format)));
        }

        /// <summary>A script's Reinitialize is an edit that dirties a texture asset, also to its own
        /// size (matches the Unity 6000.0.71f1 Editor, tests/projects/tmpatlas op.Reinit*: TextMeshPro's
        /// dynamic atlas as its first character is added, font.Dynamic.after).</summary>
        bool Reinitialized(bool done)
        {
            if (done && Compat.AssetEditsMeasured) MarkAssetEdited();
            return done;
        }

        /// <summary>The engine's own reinitialization of a texture it was given
        /// (ParticleSystemRenderer.BakeTexture): the texture keeps its colour space and is not dirtied
        /// (unmeasured for the engine's own calls).</summary>
        internal bool ReinitializeForEngine(int width, int height, TextureFormat format, bool hasMipMap)
        {
            MainThreadCheck.Check("Reinitialize");
            if (RejectUnreadableResize)
            {
                Log.Engine(LogType.Error, "Texture is not readable.", this);
                return false;
            }
            return ReinitializeImage(width, height, format, hasMipMap, m_Linear);
        }

        /// <summary>Replaces the engine's image storage even if its previous pixels are unreadable.</summary>
        internal bool ReplaceImage(int width, int height, TextureFormat format, bool hasMipMap)
        {
            MainThreadCheck.Check("Reinitialize");
            ClearExternalTexture();
            return ReinitializeImage(width, height, format, hasMipMap, m_Linear);
        }

        bool ReinitializeImage(int width, int height, TextureFormat format, bool hasMipMap, bool linear)
        {
            // A block format refuses sides that are not block-sized, leaving the texture as it was
            // (tests/projects/texturecompression reinit.odd).
            if (!SidesValid(width, height) || !BlockSized(format, width, height)) return false;
            bool wasReadable = m_IsReadable;
            Init(width, height, format, hasMipMap ? -1 : 1, linear, constructor: false);
            m_ResizeMemoryPendingApply = wasReadable;
            return true;
        }

        [Obsolete("Texture2D.Resize(int, int) has been deprecated because it actually reinitializes the texture. Use Texture2D.Reinitialize(int, int) instead (UnityUpgradable) -> Reinitialize([*] System.Int32, [*] System.Int32)", false)]
        public bool Resize(int width, int height) => Reinitialize(width, height);

        [Obsolete("Texture2D.Resize(int, int, TextureFormat, bool) has been deprecated because it actually reinitializes the texture. Use Texture2D.Reinitialize(int, int, TextureFormat, bool) instead (UnityUpgradable) -> Reinitialize([*] System.Int32, [*] System.Int32, UnityEngine.TextureFormat, [*] System.Boolean)", false)]
        public bool Resize(int width, int height, TextureFormat format, bool hasMipMap) => Reinitialize(width, height, format, hasMipMap);

        public void Compress(bool highQuality) => CompressToBlocks(highQuality);

        /// <summary>Copies a rectangle of the active render target (the screen when none) into the
        /// texture's CPU pixels at (destX, destY), after everything drawn so far.</summary>
        public void ReadPixels(Rect source, int destX, int destY, bool recalculateMipMaps)
        {
            RequireReadable();
            // The active target as drawn into: a screen camera's stand-in while it renders (what
            // the screen shows once it is presented), or an active standalone GraphicsTexture.
            var active = RenderTexture.ActiveTarget;
            var activeGt = active == null ? Rendering.GraphicsTexture.ActiveStandalone : null;
            // The level and layer Graphics.SetRenderTarget bound (a cube face, an array slice).
            ulong activeHandle = active != null ? active.EnsureCreated() : (activeGt != null ? activeGt.Handle : 0);
            var bound = GfxStream.Current;
            bool hasTarget = active != null || activeGt != null;
            bool level = hasTarget && bound.Color == activeHandle && (bound.Mip > 0 || bound.Slice > 0);
            int mip = level ? bound.Mip : 0, layer = level ? Math.Max(0, bound.Slice) : 0;
            // A dynamically scaled render texture while it is scaled: a rect past its scaled images
            // is refused with this error, one inside them reads zeros (the macOS Editor's Metal
            // device, tests/projects/nativegfx dynres.*.texels and scaledtexels, level 0; a bound
            // level or slice is unmeasured and taken alike, its images' size shifted by its mip).
            if (active != null && active.DynamicallyScaled)
            {
                if (source.x < 0 || source.y < 0 || source.xMax > Math.Max(1, active.ScaledWidth >> mip)
                    || source.yMax > Math.Max(1, active.ScaledHeight >> mip))
                {
                    Debug.LogError("Reading pixels out of bounds of the current active render texture");
                    return;
                }
                ReadZeros(source, destX, destY, recalculateMipMaps);
                return;
            }
            int sourceWidth = active != null ? Math.Max(1, active.width >> mip)
                : activeGt != null ? Math.Max(1, activeGt.Width >> mip) : Screen.width;
            int sourceHeight = active != null ? Math.Max(1, active.height >> mip)
                : activeGt != null ? Math.Max(1, activeGt.Height >> mip) : Screen.height;
            int x0 = Math.Max(0, (int)source.x), y0 = Math.Max(0, (int)source.y);
            int x1 = Math.Min(sourceWidth, (int)(source.x + source.width)), y1 = Math.Min(sourceHeight, (int)(source.y + source.height));
            // The destination clips too.
            x1 = Math.Min(x1, x0 + m_Width - (destX + x0 - (int)source.x));
            y1 = Math.Min(y1, y0 + m_Height - (destY + y0 - (int)source.y));
            if (x1 <= x0 || y1 <= y0 || destX < 0 || destY < 0)
            {
                Debug.LogError("Trying to read pixel out of bounds");
                return;
            }
            int w = x1 - x0, h = y1 - y0;
            // Outside the frame's drawing the Editor reads its window's framebuffer (measured in
            // Update: tests/projects/screencapture read.update), with an error.
            if (!hasTarget && !FrameBuilder.InDrawingFrame
                && (Compat.CameraSetupCurrentMeasured ? !FrameBuilder.CameraRendering : Camera.current == null))
                Debug.LogError("ReadPixels was called to read pixels from system frame buffer, while not inside drawing frame.");
            // A screen camera's stand-in is read as the screen it stands for (its texels, the
            // screen's checks: tests/projects/nativegfx screenself.read.pixels).
            var target = active != null && ReferenceEquals(active, RenderTexture.ScreenStandIn) ? null : active;
            GraphicsFormat? targetFormat = target != null ? target.graphicsFormat : (activeGt != null ? activeGt.Format : (GraphicsFormat?)null);
            // Depth-only render textures (graphicsFormat == None) have no color attachment to read;
            // on Unity 6000.0.71f1 (OpenGL Core and Vulkan, tests/projects/depthrt) ReadPixels logs
            // nothing (leaving the destination untouched on Vulkan). Unmeasured release families
            // retain the explicit unsupported diagnostic below.
            if (Compat.RenderingMeasured && targetFormat == GraphicsFormat.None)
                return;
            // The Editor's OpenGLCore device cannot read an integer target (a GL error; the texels
            // stay as they were: tests/projects/textureformats).
            if (targetFormat is { } tf && RenderTexture.IntegerPacketFormat(tf) >= 0)
            {
                Debug.LogError($"Unbound: ReadPixels cannot read the integer render texture '{(target != null ? target.name : "GraphicsTexture")}' ({tf}); the texture is left unchanged.");
                return;
            }
            bool conversion = Compat.DeviceTextureReadback && !GraphicsDeviceProfile.Current.FramebufferReadback;
            if (conversion && targetFormat is { } ctf && RefusesTarget(ctf))
                return;
            int channels = targetFormat is { } chf ? (int)GraphicsFormatUtility.GetComponentCount(chf) : 4;
            bool signedTransfer = Compat.DeviceTextureReadback && !conversion && targetFormat is { } stf
                && GraphicsFormatUtility.IsSNormFormat(stf);
            int componentBits = signedTransfer && targetFormat is { } cbf ? (int)GraphicsFormatUtility.GetBlockSize(cbf) * 8 / Math.Max(1, channels) : 0;
            var bytes = level ? Native.ReadTexture(activeHandle, mip, layer, x0, y0, w, h, true, currentAttachment: true)
                : Native.ReadPixels(activeHandle, x0, y0, w, h, true);
            if (bytes == null)
            {
                Debug.LogWarning("Unbound: Texture2D.ReadPixels has nothing to read (a headless run, or no screen of this size yet); the texture is left unchanged.");
                return;
            }
            if (targetFormat is { } qf) RenderTexture.QuantizeReadTexels(qf, bytes);
            // ReadPixels copies attachment values, including float-to-byte reads, regardless
            // of the destination's linear flag; the screen's are its 8-bit (in Linear,
            // sRGB-encoded) bytes.
            bool eightBit = targetFormat is { } ebf && ReadsAsBytes(ebf);
            // A signed normalized target read through the device's conversion on Metal (6000.0):
            // - SNorm8 -> UNorm8: s <= 0 ? 0 : s << 1 (127 -> 254); SNorm8 -> UNorm16: replicate u8;
            // - SNorm8 -> SNorm16: bit-replicated magnitude with +1 on negative (-127 -> -32766);
            // - SNorm16 -> UNorm8: rounds ((s * 255 + 16383) / 32767); SNorm16 -> UNorm16: s <= 0 ? 0 : s << 1;
            // - SNorm16 -> SNorm8: symmetric nearest rounding.
            // (Unity 6000.0.71f1 macOS Metal Editor, tests/projects/textureformats metal.jsonl and metal-signed.jsonl).
            var dstFormat = GraphicsFormatOf();
            bool metalSignedReadback = conversion && GraphicsDeviceProfile.Current.TargetReadback?.SignedToBytesTruncates == true
                && targetFormat is { } tsf && GraphicsFormatUtility.IsSNormFormat(tsf)
                && !GraphicsFormatUtility.IsHDRFormat(dstFormat) && !GraphicsFormatUtility.IsIEEE754Format(dstFormat);
            int srcSignedBits = metalSignedReadback && targetFormat is { } msf
                ? (int)GraphicsFormatUtility.GetBlockSize(msf) * 8 / Math.Max(1, channels) : 0;
            bool dstSigned = GraphicsFormatUtility.IsSNormFormat(dstFormat);
            bool dst16 = Texture2DTexels.Norm16(m_Format) || Texture2DTexels.SignedNorm16(m_Format);
            bool dst8 = AsyncReadbacks.EightBit(dstFormat);
            unsafe
            {
                fixed (byte* p = bytes)
                {
                    var f = (float*)p;
                    for (int row = 0; row < h; row++)
                    {
                        int ty = destY + (y0 - (int)source.y) + row;
                        for (int col = 0; col < w; col++)
                        {
                            int tx = destX + (x0 - (int)source.x) + col;
                            var c = new Color(f[0], f[1], f[2], f[3]);
                            f += 4;
                            if (conversion)
                                for (int k = channels; k < 4; k++) c[k] = 1f;
                            if (metalSignedReadback && (dst8 || dst16))
                            {
                                for (int k = 0; k < channels; k++)
                                {
                                    if (srcSignedBits == 8)
                                    {
                                        int s = Math.Clamp((int)Math.Round(c[k] * 127.0, MidpointRounding.AwayFromZero), -127, 127);
                                        if (dstSigned)
                                            c[k] = dst16 ? Texture2DTexels.SNorm8ToSNorm16(s) / 32767f : s / 127f;
                                        else
                                            c[k] = dst16 ? Texture2DTexels.SNorm8ToUNorm16(s) / 65535f : Texture2DTexels.SNorm8ToUNorm8(s) * (1f / 255f);
                                    }
                                    else if (srcSignedBits == 16)
                                    {
                                        int s = Math.Clamp((int)Math.Round(c[k] * 32767.0, MidpointRounding.AwayFromZero), -32767, 32767);
                                        if (dstSigned)
                                            c[k] = dst16 ? s / 32767f : Texture2DTexels.SNorm16ToSNorm8(s) / 127f;
                                        else
                                            c[k] = dst16 ? Texture2DTexels.SNorm16ToUNorm16(s) / 65535f : Texture2DTexels.SNorm16ToUNorm8(s) * (1f / 255f);
                                    }
                                }
                                if (UseFloatCells && (Texture2DTexels.Norm16(m_Format) || Texture2DTexels.SignedNorm(m_Format)))
                                {
                                    int dstChannels = Texture2DTexels.SignedNorm(m_Format)
                                        ? Texture2DTexels.SignedNormChannels(m_Format)
                                        : m_Format == TextureFormat.R16 ? 1 : m_Format == TextureFormat.RG32 ? 2 : 4;
                                    for (int k = dstChannels; k < 4; k++) c[k] = 1f;
                                    SetFloatCell(0, ty * m_Width + tx, c);
                                    continue;
                                }
                            }
                            if (eightBit)
                                for (int k = 0; k < 4; k++)
                                {
                                    float value = c[k];
                                    if (signedTransfer && k < channels)
                                    {
                                        float maximum = (1 << (componentBits - 1)) - 1;
                                        float stored = MathF.Round(value * maximum);
                                        value = (2f * stored + 1f) / ((1 << componentBits) - 1);
                                    }
                                    c[k] = (int)(Mathf.Clamp01(value) * 255f + 0.5f) * (1f / 255f);
                                }
                            Write(ty * m_Width + tx, c);
                        }
                    }
                }
            }
            if (recalculateMipMaps) GenerateMipChain();
            CpuTexelsChanged();
        }

        public void ReadPixels(Rect source, int destX, int destY) => ReadPixels(source, destX, destY, true);

        /// <summary>Zeros written where a read of <paramref name="source"/> at (destX, destY)
        /// lands in the texture.</summary>
        void ReadZeros(Rect source, int destX, int destY, bool recalculateMipMaps)
        {
            int w = Math.Min((int)source.width, m_Width - destX), h = Math.Min((int)source.height, m_Height - destY);
            if (w <= 0 || h <= 0 || destX < 0 || destY < 0)
            {
                Debug.LogError("Trying to read pixel out of bounds");
                return;
            }
            for (int row = 0; row < h; row++)
                for (int col = 0; col < w; col++)
                    Write((destY + row) * m_Width + destX + col, Color.clear);
            if (recalculateMipMaps) GenerateMipChain();
            CpuTexelsChanged();
        }

        /// <summary>Whether the device refuses to read a render texture of this format into this
        /// texture (logged as the Editor logs it; the texels stay as they were).</summary>
        bool RefusesTarget(GraphicsFormat source)
        {
            var device = GraphicsDeviceProfile.Current;
            var rule = device.TargetReadback;
            if (SystemInfo.IsFormatSupported(source, GraphicsFormatUsage.ReadPixels))
                return false;
            // A target without color (a depth-only one) is refused on every device.
            if (rule == null || source == GraphicsFormat.None)
            {
                Debug.LogError($"ReadPixels is unsupported for {source}; the texture is left unchanged.");
                return true;
            }
            if (rule.NoImageOperations.TryGetValue(source, out int id))
            {
                // Asserted twice (tests/projects/textureformats metal.jsonl readback.*.read.*).
                string message = $"The texture format is not supported for Image operations (id={id})";
                Debug.LogAssertion(message);
                Debug.LogAssertion(message);
                return true;
            }
            // Packed 10-bit texels convert to 8-bit ones, not to floats (measured into RGBAFloat
            // and RGBA32: readback.A2B10G10R10_UNormPack32.read.*).
            if (source == GraphicsFormat.A2B10G10R10_UNormPack32
                && (GraphicsFormatUtility.IsIEEE754Format(graphicsFormat) || GraphicsFormatUtility.IsHDRFormat(graphicsFormat)))
            {
                if (graphicsFormat == GraphicsFormat.R32G32B32A32_SFloat)
                    Debug.LogError($"Image blit conversion between formats {(int)source} -> {(int)graphicsFormat} is not supported");
                else
                    Debug.LogError($"Unbound: ReadPixels of an {source} target into {graphicsFormat} is unmeasured on {device.Type}; refused as into RGBAFloat (the texture is left unchanged).");
                return true;
            }
            if (rule.Converted.Contains(source))
                return false;
            Debug.LogError($"Unbound: ReadPixels of a {source} render texture is unmeasured on {device.Type}; the texture is left unchanged.");
            return true;
        }

        /// <summary>Whether ReadPixels from a target of <paramref name="source"/> reads 8-bit
        /// channels (b × (1 / 255) in a float texture): every target that is neither a float format
        /// nor the texture's own format. Measured on the Editor's OpenGLCore device
        /// (tests/projects/textureformats .read, .read64): R16, RG32, ARGB64 and ARGB2101010 targets
        /// read into RGBAFloat at 8 bits, ARGB64 into RGBA64 at 16, float targets at full precision.</summary>
        bool ReadsAsBytes(GraphicsFormat source) =>
            (!Compat.DeviceTextureReadback || GraphicsDeviceProfile.Current.FramebufferReadback || (AsyncReadbacks.EightBit(source) && !GraphicsFormatUtility.IsSNormFormat(source)))
            && !GraphicsFormatUtility.IsHDRFormat(source) && !GraphicsFormatUtility.IsIEEE754Format(source)
            && source != GraphicsFormatOf();

        public Rect[] PackTextures(Texture2D[] textures, int padding, int maximumAtlasSize, bool makeNoLongerReadable) =>
            TexturePacker.Pack(this, textures, padding, maximumAtlasSize, makeNoLongerReadable);

        public Rect[] PackTextures(Texture2D[] textures, int padding, int maximumAtlasSize) => PackTextures(textures, padding, maximumAtlasSize, false);

        public Rect[] PackTextures(Texture2D[] textures, int padding) => PackTextures(textures, padding, 2048, false);

        /// <summary>A texture showing a native texture: one a plugin made, or another texture's
        /// <see cref="Texture.GetNativeTexturePtr"/> (the same texels). The format and color
        /// space given here describe this texture (<c>format</c>, <c>graphicsFormat</c>); the
        /// native texture is sampled in its own. Matches the Unity 6000.0.71f1 Editor
        /// (tests/projects/nativegfx external.*, ext.*).</summary>
        public static Texture2D CreateExternalTexture(int width, int height, TextureFormat format, bool mipChain, bool linear, IntPtr nativeTex)
        {
            if (nativeTex == IntPtr.Zero) throw new ArgumentException("nativeTex can not be null");
            if (width <= 0 || height <= 0) throw new ArgumentException("Texture dimensions must be positive.");
            var texture = new Texture2D { m_IgnoreMipmapLimit = ScriptTextureIgnoresMipmapLimit };
            texture.InitEmpty(format, linear);
            texture.m_Width = width; texture.m_Height = height;
            texture.m_MipCount = mipChain ? 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)Math.Max(width, height)) : 1;
            texture.UpdateExternalTexture(nativeTex);
            TextureStreamingManager.OnTextureCreatedOrChanged(texture);
            return texture;
        }

        public void UpdateExternalTexture(IntPtr nativeTex)
        {
            m_PixelsDirty = false;
            BindExternalTexture(nativeTex, format, m_Linear);
        }

        internal override void OnSamplerChanged() => EmitSamplingProperties();

        /// <summary>Records a CPU texel write (SetPixel(s), SetPixels32, SetPixelData,
        /// LoadRawTextureData, ReadPixels). It changes only the retained CPU storage: once the
        /// texture has GPU storage its texels change through Apply or GPU copies, not at a later
        /// use. Measured on Unity 6000.0.71f1 for SetPixel (tests/projects/assetclones
        /// texture.dirty.source.gpu, sampled through Blit), SetPixels (tests/projects/samplerbias
        /// cache/pixels/unapplied, sampled through a material), and SetPixels32, SetPixelData,
        /// LoadRawTextureData, and ReadPixels on both sources and clones (tests/projects/assetclonewriters).
        /// A texture without GPU storage still uploads its current CPU texels at first use (<see cref="EnsureUploaded"/>).</summary>
        void CpuTexelsChanged()
        {
            if (m_NativeHandle == 0) m_PixelsDirty = true;
        }

        /// <summary>The renderer handle, uploading pending pixels first.</summary>
        internal ulong EnsureUploaded()
        {
            if (IsExternalTexture) return EnsureExternalUploaded();
            if (m_NativeHandle == 0 && (m_Pixels != null || m_Raw != null || m_Hdr != null || CellStore || SourceBlocks)) m_PixelsDirty = true;
            if (m_PixelsDirty) Upload();
            return m_NativeHandle;
        }

        unsafe void Upload()
        {
            if (IsExternalTexture)
            {
                // The native texture holds the texels.
                m_PixelsDirty = false;
                return;
            }
            if (SourceBlocks
                && (!SourceCrunch || (m_Raw == null && Native.IsReady && !CrunchArchive().IsEmpty))
                && CurrentBlocks() != null)
            {
                // A block-compressed texture uploads its blocks (also those written by scripts).
                if (m_NativeHandle == 0) m_NativeHandle = RenderHandles.Next();
                m_PixelsDirty = false;
                IncrementUpdateCount();
                UploadBlocks();
                DropIfNotReadable();
                return;
            }
            if (CellStore)
            {
                if (m_NativeHandle == 0) m_NativeHandle = RenderHandles.Next();
                m_PixelsDirty = false;
                IncrementUpdateCount();
                if (Texture2DTexels.FloatStored(m_Format)) UploadHdr();
                else UploadPixels();
                DropIfNotReadable();
                return;
            }
            if (m_Pixels == null && m_Hdr == null && m_Raw != null)
            {
                if (m_NativeHandle == 0) m_NativeHandle = RenderHandles.Next();
                m_PixelsDirty = false;
                IncrementUpdateCount();
                UploadRaw();
                DropIfNotReadable();
                return;
            }
            if (m_Hdr != null)
            {
                if (m_NativeHandle == 0) m_NativeHandle = RenderHandles.Next();
                m_PixelsDirty = false;
                IncrementUpdateCount();
                UploadHdr();
                DropIfNotReadable();
                return;
            }
            if (m_Pixels == null)
            {
                // Pixels only on the GPU (an imported or no longer readable texture): a sampler
                // change goes on its own (the renderer keeps the texels of a same-shaped texture).
                if (m_PixelsDirty && m_NativeHandle != 0) UploadSampler();
                m_PixelsDirty = false;
                return;
            }
            if (m_NativeHandle == 0) m_NativeHandle = RenderHandles.Next();
            m_PixelsDirty = false;
            IncrementUpdateCount();
            UploadPixels();
            DropIfNotReadable();
        }

        /// <summary>Drop decoded arrays for non-readable textures. The Editor's byte-array
        /// GetRawTextureData still returns their data, unlike the pixel APIs (resources probe).</summary>
        byte[] RawExactOrSlice(byte[] raw)
        {
            int chainSize = RawChainSize();
            return raw.Length == chainSize ? raw : raw.AsSpan(0, chainSize).ToArray();
        }

        /// <summary>True when a non-readable texture must retain CPU-side raw bytes after GPU
        /// upload: Editor sessions support byte-array <c>GetRawTextureData</c> on non-readable
        /// textures, whereas standalone players drop CPU copies to save RAM (matching Unity).</summary>
        static bool KeepUnreadableCpuCopy => !ProjectInfo.IsStandalonePlayer;

        void DropIfNotReadable()
        {
            if (m_IsReadable) return;
            if (KeepUnreadableCpuCopy)
            {
                // A block-compressed texture keeps its blocks (GetRawTextureData answers them).
                if (!SourceBlocks)
                    m_UnreadableRaw ??= m_Raw != null
                        ? (m_Raw.Length > RawChainSize() ? RawExactOrSlice(m_Raw) : m_Raw)
                        : EncodeMipChain();
            }
            else
            {
                m_UnreadableRaw = null;
                if (m_NativeHandle != 0) m_SourceRaw = null;
            }
            ReleaseLiveStore();
            m_Pixels = null;
            m_Hdr = null;
            m_Raw = null;
            m_MipPixels = null;
            m_MipHdr = null;
            m_GpuTexels = null;
        }

        /// <summary>RGBA float wire data; the renderer stores the declared component format.</summary>
        unsafe void UploadHdr()
        {
            m_GpuMipCount = m_MipCount;
            var pixels = UploadHdrChain();
            fixed (Color* p = pixels)
            {
                var packet = new TexturePacket
                {
                    Width = m_Width,
                    Height = m_Height,
                    Format = PixelFormats.GpuFloatFormat(m_Format),
                    MipCount = m_MipCount,
                    Data = (byte*)p,
                    DataLength = pixels.Length * 16,
                    FilterMode = (int)filterMode,
                    WrapU = (int)wrapModeU,
                    WrapV = (int)wrapModeV,
                    WrapW = (int)wrapModeW,
                    AnisoLevel = anisoLevel,
                };
                UploadTexture(&packet);
            }
        }

        /// <summary>Uploads the raw data: formats the renderer keeps as stored (RGBA32, Alpha8,
        /// and R8 and RG16 in their channels, <see cref="GpuByteFormat"/>) as they are, other
        /// formats via a transient upload buffer so compact `m_Raw` storage is not expanded
        /// permanently into `m_Hdr` or `m_Pixels`.</summary>
        unsafe void UploadRaw()
        {
            m_GpuMipCount = m_MipCount;
            if (Texture2DTexels.FloatStored(m_Format))
            {
                UploadRawHdr();
                return;
            }
            int format = GpuByteFormat();
            if (m_Format != TextureFormat.RGBA32 && PixelFormats.GpuTexelBytes(format) == 4)
            {
                UploadRawExpandedByte(format);
                return;
            }
            fixed (byte* data = m_Raw) UploadByteTexels(format, data, m_Raw.Length);
        }

        unsafe void UploadRawHdr()
        {
            int chainSize = RawChainSize();
            int n = TexelBytes;
            if (n <= 0 || !Texture2DTexels.Coded(m_Format) || m_Raw.Length < chainSize)
            {
                DecodeRaw();
                if (m_Hdr != null) UploadHdr();
                else UploadPixels();
                return;
            }
            int total = 0;
            for (int mip = 0; mip < m_MipCount; mip++) total += MipWidth(mip) * MipHeight(mip);
            var pixels = new Color[total];
            int channels = FloatChannels;
            int src = 0, dst = 0;
            for (int mip = 0; mip < m_MipCount; mip++)
            {
                int count = MipWidth(mip) * MipHeight(mip);
                var span = new ReadOnlySpan<byte>(m_Raw, src, count * n);
                for (int i = 0; i < count; i++)
                {
                    var c = Texture2DTexels.DecodeFloatCell(m_Format, span.Slice(i * n, n));
                    // CPU reads fill missing channels with one; the GPU fills RGB with zero.
                    for (int k = channels; k < 3; k++) c[k] = 0f;
                    pixels[dst++] = c;
                }
                src += count * n;
            }
            fixed (Color* p = pixels)
            {
                var packet = new TexturePacket
                {
                    Width = m_Width,
                    Height = m_Height,
                    Format = PixelFormats.GpuFloatFormat(m_Format),
                    MipCount = m_MipCount,
                    Data = (byte*)p,
                    DataLength = pixels.Length * 16,
                    FilterMode = (int)filterMode,
                    WrapU = (int)wrapModeU,
                    WrapV = (int)wrapModeV,
                    WrapW = (int)wrapModeW,
                    AnisoLevel = anisoLevel,
                };
                UploadTexture(&packet);
            }
        }

        unsafe void UploadRawExpandedByte(int format)
        {
            int chainSize = RawChainSize();
            int n = TexelBytes;
            if (n <= 0 || !Texture2DTexels.Coded(m_Format) || m_Raw.Length < chainSize)
            {
                DecodeRaw();
                if (m_Hdr != null) UploadHdr();
                else UploadPixels();
                return;
            }
            int total = 0;
            for (int mip = 0; mip < m_MipCount; mip++) total += MipWidth(mip) * MipHeight(mip);
            var pixels = new Color32[total];
            int src = 0, dst = 0;
            for (int mip = 0; mip < m_MipCount; mip++)
            {
                int count = MipWidth(mip) * MipHeight(mip);
                Texture2DTexels.DecodeCells(m_Format, new ReadOnlySpan<byte>(m_Raw, src, count * n), pixels.AsSpan(dst, count));
                dst += count;
                src += count * n;
            }
            if (m_Format is TextureFormat.R8 or TextureFormat.RG16)
            {
                int byteLen = pixels.Length * 4;
                var fallback = new byte[byteLen];
                PixelFormats.GpuRgbaFallbackTexels(m_Format, format, pixels, fallback);
                fixed (byte* t = fallback) UploadByteTexels(format, t, byteLen);
                return;
            }
            fixed (Color32* p = pixels) UploadByteTexels(format, (byte*)p, pixels.Length * 4);
        }

        unsafe void UploadSampler()
        {
            var packet = new TexturePacket
            {
                Width = m_Width,
                Height = m_Height,
                // The format the texels went up in: a different one would make a new, empty texture.
                Format = Texture2DTexels.FloatStored(m_Format) ? PixelFormats.GpuFloatFormat(m_Format) : GpuByteFormat(),
                MipCount = m_GpuMipCount,
                FilterMode = (int)filterMode,
                WrapU = (int)wrapModeU,
                WrapV = (int)wrapModeV,
                WrapW = (int)wrapModeW,
                AnisoLevel = anisoLevel,
            };
            UploadTexture(&packet);
        }

        /// <summary>The renderer's format code for 8-bit texels: Alpha8 alone, R8 and RG16 in one
        /// and two channels unless sampled through an sRGB view
        /// (<see cref="PixelFormats.GpuChannelFormat"/>), other formats as RGBA8.</summary>
        internal int GpuByteFormat()
        {
            if (m_Format == TextureFormat.Alpha8) return PixelFormats.GpuAlpha8;
            int channels = PixelFormats.GpuChannelFormat(m_Format, m_Linear);
            return channels >= 0 ? channels : m_Linear ? 1 : 0;
        }

        /// <summary>The one- and two-channel upload texels of the last <see cref="UploadPixels"/>.</summary>
        byte[] m_GpuTexels { get => m_State.m_GpuTexels; set => m_State.m_GpuTexels = value; }

        unsafe void UploadPixels()
        {
            m_GpuMipCount = m_MipCount;
            var pixels = UploadByteChain();
            int format = GpuByteFormat();
            int bytes = PixelFormats.GpuTexelBytes(format);
            if (bytes < 4)
            {
                // Reused across uploads (textures applied every frame).
                if (m_GpuTexels?.Length != pixels.Length * bytes) m_GpuTexels = new byte[pixels.Length * bytes];
                PixelFormats.GpuTexels(format, pixels, m_GpuTexels);
                fixed (byte* t = m_GpuTexels) UploadByteTexels(format, t, m_GpuTexels.Length);
                return;
            }
            if (m_Format is TextureFormat.R8 or TextureFormat.RG16)
            {
                // Reused across uploads so R8/RG16 sRGB fallback Apply() does not allocate.
                int byteLen = pixels.Length * 4;
                if (m_GpuTexels?.Length != byteLen) m_GpuTexels = new byte[byteLen];
                PixelFormats.GpuRgbaFallbackTexels(m_Format, format, pixels, m_GpuTexels);
                fixed (byte* t = m_GpuTexels) UploadByteTexels(format, t, byteLen);
                return;
            }
            fixed (Color32* p = pixels) UploadByteTexels(format, (byte*)p, pixels.Length * 4);
        }

        unsafe void UploadByteTexels(int format, byte* data, int length)
        {
            var packet = new TexturePacket
            {
                Width = m_Width,
                Height = m_Height,
                Format = format,
                MipCount = m_MipCount,
                Data = data,
                DataLength = length,
                FilterMode = (int)filterMode,
                WrapU = (int)wrapModeU,
                WrapV = (int)wrapModeV,
                WrapW = (int)wrapModeW,
                AnisoLevel = anisoLevel,
            };
            UploadTexture(&packet);
        }

        /// <summary>An asset texture: the native side imports it into a new handle.</summary>
        /// <summary>A texture the renderer imported under <paramref name="handle"/>.</summary>
        internal static Texture2D FromImport(ulong handle, string guid, string name, in ImportedTextureInfo info)
        {
            Texture2D texture;
            using (ObjectRegistry.AsAssets())
                texture = new Texture2D { m_Name = name, hideFlags = HideFlags.NotEditable, IsPersistentAsset = true, m_AssetGuid = guid, m_ImportedFrom = guid };
            texture.m_NativeHandle = handle;
            texture.ApplyImport(info);
            if (!BlockFormats.IsAstcHdr(texture.format)) texture.RecordUploadedAstcMemory(texture.format);
            texture.m_ImportUpdateCount = texture.updateCount;
            return texture;
        }

        /// <summary>The texture file this texture was imported from. Unlike <see cref="m_AssetGuid"/>
        /// it stays when a script reinitializes the texture: unloading reads the file again.</summary>
        internal string m_ImportedFrom { get => m_State.m_ImportedFrom; set => m_State.m_ImportedFrom = value; }

        /// <summary>Whether a texture file made this texture (it can be imported again in place).</summary>
        internal bool IsImported => m_ImportedFrom != null;

        /// <summary>Imports a texture file again under a renderer handle (tests replace it).</summary>
        internal static Func<ulong, string, (bool Ok, ImportedTextureInfo Info)> Reimport =
            (handle, guid) => (Native.ImportTexture(handle, guid, out var info), info);

        /// <summary>The shape, readability and sampler an import gives.</summary>
        void ApplyImport(in ImportedTextureInfo info)
        {
            m_Width = info.Width;
            m_Height = info.Height;
            m_MipCount = info.MipCount;
            m_GpuMipCount = Math.Max(1, info.MipCount);
            m_IsReadable = info.Readable != 0;
            m_FrozenMipmapLimit = -1;
            m_Linear = info.Srgb == 0 || info.Format == 2;
            m_Format = PixelFormats.ImportedFormat(info);
            m_UsageMode = info.UsageMode;
            // A block-compressed import reports its format and keeps its blocks; its pixels are
            // what the blocks decode to.
            if (PixelFormats.ImportedBlockFormat(info) is { } blocks)
            {
                m_SourceFormat = blocks;
                m_SourceMips = info.MipCount;
            }
            ApplyImportSampler(
                (FilterMode)info.FilterMode,
                (TextureWrapMode)info.WrapU,
                (TextureWrapMode)info.WrapV,
                (TextureWrapMode)info.WrapW,
                info.AnisoLevel);
            ReadSamplerMetadata();
            m_IgnoreMipmapLimit = info.IgnoreMipmapLimit != 0;
            m_MipmapLimitGroupName = null;
            m_MipmapLimitGroupLoaded = false;
            RegisterImportedMipmapLimitCandidate();
            SyncMipmapLimit();
            TextureStreamingManager.OnTextureCreatedOrChanged(this);
        }

        /// <summary>
        /// Resources.UnloadAsset of an imported texture (UnloadUnusedAssets keeps textures: it
        /// cannot load one back lazily): the file is imported again into the same renderer handle,
        /// so materials and sprites that bind the texture draw the saved texels. What scripts did
        /// to it (pixels, size, format, readability, sampler settings) is gone; the CPU pixels are
        /// read from the import when a script next asks for them, as after loading. The object
        /// stays the same one (as measured for materials, tests/projects/droppedparams
        /// unload.material; textures themselves are unmeasured). False, with nothing changed, for a
        /// texture no texture file made or a file that cannot be imported again. False too, with a
        /// warning, when the file now imports as a cubemap, an array or a 3D texture (its import
        /// settings changed while running): the renderer's data under the handle is already that
        /// new import, but this Texture2D keeps its own size, format and pixels.
        /// </summary>
        internal bool ReloadImported()
        {
            if (m_ImportedFrom == null) return false;
            ulong handle = m_NativeHandle != 0 ? m_NativeHandle : RenderHandles.Next();
            var (ok, info) = Reimport(handle, m_ImportedFrom);
            if (!ok) return false;
            if (info.Dimension is 3 or 4 or 5)
            {
                Debug.LogWarning($"Unbound: unloading texture '{m_Name}': its file now imports as a {(UnityEngine.Rendering.TextureDimension)info.Dimension} texture, not a Texture2D; its renderer data was replaced, the Texture2D was not.");
                return false;
            }
            ReleaseStore();
            m_Pixels = null;
            m_Hdr = null;
            m_Raw = null;
            m_SourceRaw = null;
            ResetCrunch();
            m_UnreadableRaw = null;
            m_MipPixels = null;
            m_MipHdr = null;
            m_SourceFormat = null;
            m_SourceMips = 0;
            m_BlockCellHashes = null;
            m_BlockCellsDirty = false;
            m_PixelsDirty = false;
            m_AssetGuid = m_ImportedFrom;
            m_NativeHandle = handle;
            // The mip bias is the import's again (read back from the renderer, 0 without one).
            SetSamplerQuietly(filterMode, wrapModeU, wrapModeV, m_WrapModeW, anisoLevel, 0f);
            ApplyImport(info);
            m_ImportUpdateCount = updateCount;
            return true;
        }

        /// <summary>A generated texture's (TextureGenerator): its texels are the native side's only copy.</summary>
        internal bool IsGenerated => EditorHooks.Current.IsGeneratedTextureKey(m_ImportedFrom);

        /// <summary>Takes <paramref name="fresh"/>, a new import of the same asset (destroyed next):
        /// one made under this texture's renderer handle (an asset texture read again in place, with
        /// what its postprocessors set) by trading their state, the copy giving up the handle;
        /// a generated one's new texels under this handle, the copy taking the old ones, which it
        /// releases. Null when taken, else what is not (nothing changed when its import is not a
        /// 2D texture). The caller counts the update.</summary>
        internal string TakeImport(Texture2D fresh)
        {
            if (fresh.m_NativeHandle != 0 && fresh.m_NativeHandle == m_NativeHandle)
            {
                uint count = updateCount;
                bool wasGrouped = m_RegisteredGrouped;
                bool wasCandidate = m_RegisteredImportedCandidate;
                TextureStreamingManager.RemoveTexture(this);
                TextureStreamingManager.RemoveTexture(fresh);
                Unbound.Runtime.AssetDatabaseRuntime.SwapContent(fresh, this);
                s_SyncEpoch++;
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
                TextureStreamingManager.OnTextureCreatedOrChanged(this);
                // The caller's count, and what the new import's postprocessors applied since it.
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
                return "keeps its old content (its new import is not a 2D texture)";
            }
            fresh.m_ImportedFrom = own;
            // Texels the postprocessors set on the copy after its import are in its handle only.
            return fresh.updateCount != fresh.m_ImportUpdateCount
                ? "takes the new import without what its postprocessors applied to it (not supported for a generated texture)"
                : null;
        }

        /// <summary>A texture serialized in an asset file (TextMeshPro atlases, package editor icons): its
        /// pixels or blocks as hex.</summary>
        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            ReleaseStore();
            m_Width = body.Int("m_Width");
            m_Height = body.Int("m_Height");
            m_Format = (TextureFormat)body.Int("m_TextureFormat", (int)TextureFormat.RGBA32);
            m_MipCount = Math.Max(1, body.Int("m_MipCount", 1));
            m_MipPixels = null;
            m_MipHdr = null;
            m_SourceFormat = body.Get("m_SourceTextureFormat") is YNode source ? (TextureFormat)source.AsInt() : null;
            m_SourceMips = body.Int("m_SourceMipCount", body.Int("m_MipCount", 1));
            var sourceBytes = body.HexBytes("m_SourceTextureData");
            ResetCrunch();
            m_BlockCellsDirty = false;
            m_IsReadable = body.Bool("m_IsReadable");
            m_SourceRaw = sourceBytes.Length > 0 ? (m_IsReadable ? (byte[])sourceBytes.Clone() : sourceBytes) : null;
            m_FrozenMipmapLimit = -1;
            // Files written before the setting's rename keep its former name.
            m_IgnoreMipmapLimit = body.Bool("m_IgnoreMipmapLimit", body.Bool("m_IgnoreMasterTextureLimit"));
            m_MipmapLimitGroupLoaded = true;
            SetMipmapLimitGroupInternal(body.Str("m_MipmapLimitGroupName"));
            // m_ColorSpace 0 is linear data (TextMeshPro's Alpha8 atlases, terrain splat maps).
            m_Linear = body.Int("m_ColorSpace", 1) == 0;
            m_UsageMode = body.Int("m_LightmapFormat");
            SetStreaming(body.Bool("m_StreamingMipmaps"), body.Int("m_StreamingMipmapsPriority"));
            var settings = body.Get("m_TextureSettings");
            if (settings != null)
            {
                // Every setting the Editor writes, as the file holds it (no edit of the asset).
                SetSamplerQuietly((FilterMode)settings.Int("m_FilterMode", 1), (TextureWrapMode)settings.Int("m_WrapU"), (TextureWrapMode)settings.Int("m_WrapV"),
                    (TextureWrapMode)settings.Int("m_WrapW"), settings.Int("m_Aniso", 1), settings.Float("m_MipBias"));
                OnSamplerChanged();
                EmitSamplerMetadata();
            }
            // The YAML form's pixels, else a binary asset's (`image data`, every mip level).
            var bytes = body.HexBytes("_typelessdata");
            if (bytes.Length == 0) bytes = body.HexBytes("image data");
            m_Pixels = null;
            m_Hdr = null;
            m_Raw = null;
            m_UnreadableRaw = null;
            m_AssetGuid = null;
            m_ImportedFrom = null;
            int count = Math.Max(0, m_Width * m_Height);
            if (bytes.Length == 0 || count == 0) m_Pixels = new Color32[count];
            else
            {
                int levelSize = Texture2DTexels.Size(m_Format, m_Width, m_Height);
                if (levelSize > 0 && bytes.Length >= levelSize)
                {
                    m_Raw = m_IsReadable ? (byte[])bytes.Clone() : bytes;
                }
                else if (!ReadSerializedBlocks(bytes))
                {
                    m_Pixels = new Color32[count];
                    // What GetRawTextureData answers of a texture that is not readable, in a format
                    // Unbound cannot encode: the file's bytes (short data of a format it encodes keeps
                    // the encoded chain, made when it becomes unreadable).
                    if (!m_IsReadable && levelSize == 0 && KeepUnreadableCpuCopy) m_UnreadableRaw = bytes;
                    Debug.LogWarning($"Unbound: texture '{m_Name}' has pixel data in {m_Format}, which is not supported.");
                }
            }
            if (body.Get("m_StreamData") is YNode stream && stream.Str("path").Length > 0)
                Debug.LogWarning($"Unbound: texture '{m_Name}' keeps its pixels in a stream file; it is not supported.");
            m_PixelsDirty = true;
            // As in Unity, a texture that is not readable goes to the GPU when it loads and keeps
            // no copy in memory.
            if (!m_IsReadable) EnsureUploaded();
        }

        /// <summary>A block-compressed texture an asset file holds as its blocks (a package's editor
        /// icon in DXT5): the blocks become its storage and its pixels what they decode to, as for an
        /// import of that format. False (nothing changed) for a format that is not a plain block
        /// format (Crunch) or blocks too few for the mip chain.</summary>
        bool ReadSerializedBlocks(byte[] bytes)
        {
            var format = m_Format;
            if (m_SourceFormat != null || BlockFormats.BlockBytes(format) == 0 || BlockFormats.IsCrunch(format)) return false;
            m_SourceFormat = format;
            m_SourceMips = m_MipCount;
            int total = 0;
            for (int mip = 0; mip < m_SourceMips; mip++) total += SourceLevelSize(mip);
            if (bytes.Length < total)
            {
                m_SourceFormat = null;
                return false;
            }
            m_Format = format == TextureFormat.BC6H || BlockFormats.IsAstcHdr(format) ? TextureFormat.RGBAHalf : TextureFormat.RGBA32;
            m_SourceRaw = bytes.Length == total
                ? (m_IsReadable ? (byte[])bytes.Clone() : bytes)
                : bytes[..total];
            // The pixels are decoded when first read.
            m_BlockCellsDirty = m_IsReadable;
            return true;
        }

        internal override void OnEngineDestroy()
        {
            TextureStreamingManager.RemoveTexture(this);
            ReleaseStore();
            m_Pixels = null;
            m_Hdr = null;
            m_Raw = null;
            m_UnreadableRaw = null;
            m_SourceRaw = null;
            m_MipPixels = null;
            m_MipHdr = null;
            m_GpuTexels = null;
            m_BlockCellHashes = null;
            ResetCrunch();
            Native.ReleaseTexture(m_NativeHandle);
            m_NativeHandle = 0;
            // A generated texture's texels exist nowhere else.
            if (IsGenerated) EditorHooks.Current.ReleaseGeneratedTexture(m_ImportedFrom);
        }

        internal override Action CreateDetachedNativeReleaser()
        {
            ulong handle = m_NativeHandle;
            bool isGenerated = IsGenerated;
            string importedFrom = m_ImportedFrom;
            if (handle == 0 && !isGenerated) return null;
            return () =>
            {
                if (handle != 0) Native.ReleaseTexture(handle);
                if (isGenerated) EditorHooks.Current.ReleaseGeneratedTexture(importedFrom);
            };
        }
    }
}

namespace Unbound.Runtime
{
    internal static class TextureHandles
    {
        internal static ulong Of(UnityEngine.Texture texture)
        {
            if (texture == null) return 0;
            if (texture.IsExternalTexture) return texture.EnsureExternalUploaded();
            if (texture is UnityEngine.Texture2D t2d) return t2d.EnsureUploaded();
            if (texture is UnityEngine.RenderTexture rt) return rt.EnsureCreated();
            if (texture is UnityEngine.SparseTexture sparse) return sparse.Tiles != null ? sparse.Tiles.EnsureUploaded() : 0;
            return texture.m_NativeHandle;
        }
    }

    internal static class DefaultTextures
    {
        static UnityEngine.Texture2D s_White, s_Black, s_Red, s_Gray, s_LinearGray, s_HalfGray, s_Normal, s_AbsentLightmap;

        /// <summary>A 4x4 RGBA32 texture of one colour (sRGB unless <paramref name="linear"/>; the
        /// built-in ones (<paramref name="builtin"/>) are all linear in a gamma project), with its
        /// mips when <paramref name="mips"/>.</summary>
        static UnityEngine.Texture2D Make(string name, UnityEngine.Color32 color, bool linear = false, bool mips = false, bool builtin = true)
        {
            linear |= builtin && UnityEngine.QualitySettings.activeColorSpace == UnityEngine.ColorSpace.Gamma;
            var t = new UnityEngine.Texture2D(4, 4, UnityEngine.TextureFormat.RGBA32, mips, linear) { name = name };
            var pixels = new UnityEngine.Color32[16];
            for (int i = 0; i < 16; i++) pixels[i] = color;
            t.SetPixels32(pixels);
            t.Apply(mips, false);
            return t;
        }

        // The Editor's built-in textures: names, colours, colour spaces and mips (matches the Unity
        // 6000.0.71f1 Editor, tests/projects/lightmapencoding default/*).
        internal static UnityEngine.Texture2D White => s_White ??= Make("UnityWhite", new UnityEngine.Color32(255, 255, 255, 255));
        internal static UnityEngine.Texture2D Black => s_Black ??= Make("UnityBlack", new UnityEngine.Color32(0, 0, 0, 0));
        internal static UnityEngine.Texture2D Red => s_Red ??= Make("UnityRed", new UnityEngine.Color32(255, 0, 0, 0), mips: true);
        internal static UnityEngine.Texture2D Gray => s_Gray ??= Make("UnityGrey", new UnityEngine.Color32(127, 127, 127, 127));
        internal static UnityEngine.Texture2D LinearGray => s_LinearGray ??= Make("UnityLinearGrey", new UnityEngine.Color32(127, 127, 127, 127), linear: true);
        /// <summary>Grey in every channel, alpha too: what a realtime lightmap index with no
        /// realtime lightmap samples (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/terrainlightmaps cases 29 and 30).</summary>
        /// <summary>What a terrain's lightmap index past the lightmaps samples: grey of 128, opaque
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/terrainlightmaps 06-index20; its
        /// name there is unmeasured).</summary>
        internal static UnityEngine.Texture2D AbsentLightmap => s_AbsentLightmap ??= Make("UnityGrey", new UnityEngine.Color32(128, 128, 128, 255), builtin: false);
        internal static UnityEngine.Texture2D HalfGray => s_HalfGray ??= Make("UnityHalfGrey", new UnityEngine.Color32(128, 128, 128, 128), builtin: false);
        /// <summary>A flat normal, linear data (R8G8B8A8_UNorm; tests/projects/defaulttextures);
        /// its alpha is half on Android, the target whose normal maps are
        /// stored XYZ (UNITY_NO_DXT5nm), and one on Standalone.</summary>
        internal static UnityEngine.Texture2D Normal => s_Normal ??= Make("UnityNormalMap",
            new UnityEngine.Color32(127, 127, 255, UnityEngine.Rendering.GraphicsSettings.HasShaderDefine(UnityEngine.Rendering.BuiltinShaderDefine.UNITY_NO_DXT5nm) ? (byte)127 : (byte)255), linear: true);
    }

    /// <summary>Raw pixel data of the common texture formats, to and from RGBA32.</summary>
    internal static class PixelFormats
    {
        /// <summary>The block format a block-compressed import is stored in (its pixels are what
        /// the blocks decode to), else null.</summary>
        internal static UnityEngine.TextureFormat? ImportedBlockFormat(in ImportedTextureInfo info) =>
            BlockFormats.BlockBytes((UnityEngine.TextureFormat)info.TextureFormat) > 0 ? (UnityEngine.TextureFormat)info.TextureFormat : null;

        /// <summary>The format an imported texture reports: the one the import names (Alpha8, R8,
        /// RGB24: what the Editor reports for automatic uncompressed formats), else its data's
        /// (the target override may keep HDR working pixels as float32 instead of half).</summary>
        internal static UnityEngine.TextureFormat ImportedFormat(in ImportedTextureInfo info) => info.TextureFormat switch
        {
            (int)UnityEngine.TextureFormat.Alpha8 => UnityEngine.TextureFormat.Alpha8,
            (int)UnityEngine.TextureFormat.R8 => UnityEngine.TextureFormat.R8,
            (int)UnityEngine.TextureFormat.RG16 => UnityEngine.TextureFormat.RG16,
            (int)UnityEngine.TextureFormat.RGBA32 => UnityEngine.TextureFormat.RGBA32,
            (int)UnityEngine.TextureFormat.ARGB32 when Compat.IhvArgb32StorageMeasured
                && info.Dimension == (int)UnityEngine.Rendering.TextureDimension.Tex2D => UnityEngine.TextureFormat.ARGB32,
            (int)UnityEngine.TextureFormat.RGB24 => UnityEngine.TextureFormat.RGB24,
            _ => info.Format switch
            {
                2 => UnityEngine.TextureFormat.RGBAHalf,
                9 => UnityEngine.TextureFormat.RGBAFloat,
                _ => UnityEngine.TextureFormat.RGBA32,
            },
        };

        internal static int GpuFloatFormat(UnityEngine.TextureFormat format) => format switch
        {
            UnityEngine.TextureFormat.RFloat => 6,
            UnityEngine.TextureFormat.R16 => GpuR16UNorm,
            UnityEngine.TextureFormat.RG32 => GpuRG16UNorm,
            UnityEngine.TextureFormat.RGBA64 => GpuRGBA16UNorm,
            UnityEngine.TextureFormat.R8_SIGNED => GpuR8SNorm,
            UnityEngine.TextureFormat.RG16_SIGNED => GpuRG8SNorm,
            UnityEngine.TextureFormat.RGB24_SIGNED => GpuRGBA8SNorm,
            UnityEngine.TextureFormat.RGBA32_SIGNED => GpuRGBA8SNorm,
            UnityEngine.TextureFormat.R16_SIGNED => GpuR16SNorm,
            UnityEngine.TextureFormat.RG32_SIGNED => GpuRG16SNorm,
            // Metal has no native 3-channel 16-bit SNorm texture format; Unity 6000.0.71f1
            // macOS Metal Editor uploads RGB48_SIGNED as float so raw -32768 preserves -1.00003052.
            UnityEngine.TextureFormat.RGB48_SIGNED => Compat.DeviceTextureReadback
                && GraphicsDeviceProfile.Current.Type == UnityEngine.Rendering.GraphicsDeviceType.Metal
                ? 9 : GpuRGB16SNorm,
            UnityEngine.TextureFormat.RGBA64_SIGNED => GpuRGBA16SNorm,
            UnityEngine.TextureFormat.RGBAFloat => 9,
            UnityEngine.TextureFormat.RGFloat => 10,
            UnityEngine.TextureFormat.RHalf => 11,
            UnityEngine.TextureFormat.RGHalf => 12,
            _ => 2,
        };

        /// <summary>Packet formats the renderer keeps at their own precision where the device can
        /// (else as linear RGBA8, with a warning): normalized 16-bit R, RG and RGBA, packed
        /// 10-10-10-2 and signed normalized 8-bit R, RG and RGBA. Their upload data is four floats
        /// per texel.</summary>
        internal const int GpuRG16UNorm = 13, GpuRGBA16UNorm = 14, GpuRGB10A2UNorm = 15, GpuR16UNorm = 16,
            GpuR8SNorm = 35, GpuRG8SNorm = 36, GpuRGBA8SNorm = 37,
            GpuRGB10A2UInt = 73, GpuR16SNorm = 74, GpuRG16SNorm = 75, GpuRGBA16SNorm = 76, GpuRGB16SNorm = 77;

        /// <summary>Packet formats of 8-bit texels with fewer than four channels: Alpha8 (one
        /// byte, sampled (0, 0, 0, a) via native R8Unorm view swizzle where supported, else RGBA8),
        /// R8_UNorm and R8G8_UNorm (one and two bytes, sampled (r, 0, 0, 1) and (r, g, 0, 1); kept
        /// in their channels where the device can, else as linear RGBA8 with a warning).</summary>
        internal const int GpuAlpha8 = 3, GpuR8UNorm = 45, GpuRG8UNorm = 46;

        /// <summary>The packet format of R8 and RG16 texels sampled without sRGB decoding (linear
        /// ones, and sRGB ones in a gamma project: R8_UNorm and R8G8_UNorm there), or -1. R8_SRGB
        /// and R8G8_SRGB (sRGB in a linear project) stay RGBA8 sampled through an sRGB view: the
        /// device has no one- or two-channel sRGB formats (the Unity 6000.0.71f1 Editor,
        /// tests/projects/texturecompression channels.*).</summary>
        internal static int GpuChannelFormat(UnityEngine.TextureFormat format, bool linear)
        {
            if (!linear && UnityEngine.QualitySettings.activeColorSpace == UnityEngine.ColorSpace.Linear) return -1;
            return format switch
            {
                UnityEngine.TextureFormat.R8 => GpuR8UNorm,
                UnityEngine.TextureFormat.RG16 => GpuRG8UNorm,
                _ => -1,
            };
        }

        /// <summary>Whether texels of `format` uploaded as `packet` (RGBA8) sample blue one: RG16
        /// sampled through an sRGB view on devices where `R8G8_SRGB` is unsupported for sampling
        /// and falls back to `R8G8B8A8_SRGB` (the Unity 6000.0.71f1 Editor on OpenGL Core and
        /// Vulkan, tests/projects/texturecompression channels.RG16.srgb, tests/projects/
        /// textureformats opengl-r8-srgb/vulkan-r8-srgb). On devices that support `R8G8_SRGB`
        /// natively (Metal), blue stays zero.</summary>
        internal static bool SamplesBlueOne(UnityEngine.TextureFormat format, int packet) =>
            format == UnityEngine.TextureFormat.RG16 && packet == 0
            && !UnityEngine.SystemInfo.IsFormatSupported(
                UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8_SRGB,
                UnityEngine.Experimental.Rendering.GraphicsFormatUsage.Sample);

        /// <summary>Writes RGBA8 fallback upload texels for R8/RG16, clamping unused channels so
        /// uninitialized textures (205,205,205,205) still sample alpha 1 and the expected G/B.</summary>
        internal static void GpuRgbaFallbackTexels(UnityEngine.TextureFormat format, int packet,
            ReadOnlySpan<UnityEngine.Color32> cells, Span<byte> into)
        {
            bool r8 = format == UnityEngine.TextureFormat.R8;
            byte blue = (byte)(SamplesBlueOne(format, packet) ? 255 : 0);
            for (int i = 0; i < cells.Length; i++)
            {
                var c = cells[i];
                into[i * 4] = c.r;
                into[i * 4 + 1] = r8 ? (byte)0 : c.g;
                into[i * 4 + 2] = blue;
                into[i * 4 + 3] = 255;
            }
        }

        /// <summary>Bytes per texel of an 8-bit packet format's upload data.</summary>
        internal static int GpuTexelBytes(int format) => format switch
        {
            GpuAlpha8 or GpuR8UNorm => 1,
            GpuRG8UNorm => 2,
            _ => 4,
        };

        /// <summary>The upload texels of an 8-bit packet format from cells that hold what the GPU
        /// samples ((0, 0, 0, a), (r, 0, 0, 1), (r, g, 0, 1)): alpha, red, red and green.</summary>
        internal static void GpuTexels(int format, ReadOnlySpan<UnityEngine.Color32> cells, Span<byte> into)
        {
            switch (format)
            {
                case GpuAlpha8:
                    for (int i = 0; i < cells.Length; i++) into[i] = cells[i].a;
                    break;
                case GpuR8UNorm:
                    for (int i = 0; i < cells.Length; i++) into[i] = cells[i].r;
                    break;
                case GpuRG8UNorm:
                    for (int i = 0; i < cells.Length; i++)
                    {
                        into[i * 2] = cells[i].r;
                        into[i * 2 + 1] = cells[i].g;
                    }
                    break;
                default:
                    MemoryMarshal.AsBytes(cells).CopyTo(into);
                    break;
            }
        }

        /// <summary>The packet format of a normalized 16-bit, 10-10-10-2, signed normalized 8-bit or
        /// one- or two-channel normalized 8-bit graphics format, or -1. Textures and render textures of one format share it (copies
        /// between them need it).</summary>
        internal static int GpuNormFormat(UnityEngine.Experimental.Rendering.GraphicsFormat format) => format switch
        {
            UnityEngine.Experimental.Rendering.GraphicsFormat.R16_SNorm => GpuR16SNorm,
            UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16_SNorm => GpuRG16SNorm,
            UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16B16A16_SNorm => GpuRGBA16SNorm,
            UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16B16_SNorm => GpuRGB16SNorm,
            UnityEngine.Experimental.Rendering.GraphicsFormat.R16_UNorm => GpuR16UNorm,
            UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16_UNorm => GpuRG16UNorm,
            UnityEngine.Experimental.Rendering.GraphicsFormat.R16G16B16A16_UNorm => GpuRGBA16UNorm,
            UnityEngine.Experimental.Rendering.GraphicsFormat.A2B10G10R10_UNormPack32 => GpuRGB10A2UNorm,
            UnityEngine.Experimental.Rendering.GraphicsFormat.R8_SNorm => GpuR8SNorm,
            UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8_SNorm => GpuRG8SNorm,
            UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8B8A8_SNorm => GpuRGBA8SNorm,
            UnityEngine.Experimental.Rendering.GraphicsFormat.R8_UNorm => GpuR8UNorm,
            UnityEngine.Experimental.Rendering.GraphicsFormatUtility.Texture2DAlpha8 => GpuR8UNorm,
            UnityEngine.Experimental.Rendering.GraphicsFormat.R8G8_UNorm => GpuRG8UNorm,
            _ => -1,
        };

        /// <summary>Bytes of one mip level, or 0 for formats not handled.</summary>
        internal static int Size(UnityEngine.TextureFormat format, int width, int height)
        {
            switch (format)
            {
                case UnityEngine.TextureFormat.Alpha8:
                case UnityEngine.TextureFormat.R8:
                    return width * height;
                case UnityEngine.TextureFormat.RG16:
                    return width * height * 2;
                case UnityEngine.TextureFormat.RGB24:
                    return width * height * 3;
                case UnityEngine.TextureFormat.RGBA32:
                case UnityEngine.TextureFormat.ARGB32:
                case UnityEngine.TextureFormat.BGRA32:
                    return width * height * 4;
                case UnityEngine.TextureFormat.RHalf: return width * height * 2;
                case UnityEngine.TextureFormat.RGHalf:
                case UnityEngine.TextureFormat.RFloat: return width * height * 4;
                case UnityEngine.TextureFormat.RGBAHalf:
                case UnityEngine.TextureFormat.RGFloat: return width * height * 8;
                case UnityEngine.TextureFormat.RGBAFloat: return width * height * 16;
                default:
                    return 0;
            }
        }

        internal static void Decode(UnityEngine.TextureFormat format, byte[] data, UnityEngine.Color32[] into)
        {
            int n = into.Length;
            switch (format)
            {
                case UnityEngine.TextureFormat.RGBA32:
                    if (data.Length >= n * 4)
                        data.AsSpan(0, n * 4).CopyTo(MemoryMarshal.AsBytes(into.AsSpan()));
                    else
                        for (int i = 0; i < n && i * 4 + 3 < data.Length; i++) into[i] = new UnityEngine.Color32(data[i * 4], data[i * 4 + 1], data[i * 4 + 2], data[i * 4 + 3]);
                    break;
                case UnityEngine.TextureFormat.ARGB32:
                    for (int i = 0; i < n && i * 4 + 3 < data.Length; i++) into[i] = new UnityEngine.Color32(data[i * 4 + 1], data[i * 4 + 2], data[i * 4 + 3], data[i * 4]);
                    break;
                case UnityEngine.TextureFormat.BGRA32:
                    for (int i = 0; i < n && i * 4 + 3 < data.Length; i++) into[i] = new UnityEngine.Color32(data[i * 4 + 2], data[i * 4 + 1], data[i * 4], data[i * 4 + 3]);
                    break;
                case UnityEngine.TextureFormat.RGB24:
                    for (int i = 0; i < n && i * 3 + 2 < data.Length; i++) into[i] = new UnityEngine.Color32(data[i * 3], data[i * 3 + 1], data[i * 3 + 2], 255);
                    break;
                case UnityEngine.TextureFormat.Alpha8:
                    for (int i = 0; i < n && i < data.Length; i++) into[i] = new UnityEngine.Color32(255, 255, 255, data[i]);
                    break;
                case UnityEngine.TextureFormat.R8:
                    for (int i = 0; i < n && i < data.Length; i++) into[i] = new UnityEngine.Color32(data[i], 0, 0, 255);
                    break;
                case UnityEngine.TextureFormat.RG16:
                    for (int i = 0; i < n && i * 2 + 1 < data.Length; i++) into[i] = new UnityEngine.Color32(data[i * 2], data[i * 2 + 1], 0, 255);
                    break;
                default:
                    UnityEngine.Debug.LogWarning($"Unbound: raw texture data in {format} is not supported.");
                    break;
            }
        }

        /// <summary>Channels and bytes per channel of the floating point formats.</summary>
        static (int Channels, int Bytes) FloatLayout(UnityEngine.TextureFormat format) => format switch
        {
            UnityEngine.TextureFormat.RHalf => (1, 2),
            UnityEngine.TextureFormat.RGHalf => (2, 2),
            UnityEngine.TextureFormat.RGBAHalf => (4, 2),
            UnityEngine.TextureFormat.RFloat => (1, 4),
            UnityEngine.TextureFormat.RGFloat => (2, 4),
            UnityEngine.TextureFormat.RGBAFloat => (4, 4),
            _ => (0, 0),
        };

        /// <summary>Float setters store the declared precision; missing CPU channels read one.</summary>
        internal static UnityEngine.Color QuantizeFloat(UnityEngine.TextureFormat format, UnityEngine.Color color)
        {
            var (channels, size) = FloatLayout(format);
            if (channels == 0) return color;
            for (int k = 0; k < 4; k++) color[k] = k >= channels ? 1f : size == 2 ? (float)(Half)color[k] : color[k];
            return color;
        }

        internal static void DecodeFloat(UnityEngine.TextureFormat format, byte[] data, UnityEngine.Color[] into)
        {
            var (channels, size) = FloatLayout(format);
            if (channels == 0)
            {
                UnityEngine.Debug.LogWarning($"Unbound: raw texture data in {format} is not supported.");
                return;
            }
            for (int i = 0; i < into.Length && (i + 1) * channels * size <= data.Length; i++)
                into[i] = DecodeFloatTexel(format, data.AsSpan(i * channels * size, channels * size));
        }

        internal static UnityEngine.Color DecodeFloatTexel(UnityEngine.TextureFormat format, ReadOnlySpan<byte> data)
        {
            var (channels, size) = FloatLayout(format);
            if (channels == 0) throw new NotSupportedException($"Unbound: floating texels in {format} are not supported.");
            var color = new UnityEngine.Color(0f, 0f, 0f, 1f);
            for (int k = 0; k < channels; k++)
                color[k] = size == 2 ? (float)BitConverter.ToHalf(data.Slice(k * size, size)) : BitConverter.ToSingle(data.Slice(k * size, size));
            return color;
        }

        internal static void EncodeFloatTexel(UnityEngine.TextureFormat format, UnityEngine.Color pixel, Span<byte> data)
        {
            var (channels, size) = FloatLayout(format);
            if (channels == 0) throw new NotSupportedException($"Unbound: floating texels in {format} are not supported.");
            for (int k = 0; k < channels; k++)
            {
                if (size == 2) BitConverter.TryWriteBytes(data.Slice(k * size, size), (Half)pixel[k]);
                else BitConverter.TryWriteBytes(data.Slice(k * size, size), pixel[k]);
            }
        }

        internal static byte[] EncodeFloat(UnityEngine.TextureFormat format, UnityEngine.Color[] pixels)
        {
            var (channels, size) = FloatLayout(format);
            if (channels == 0) return new byte[0];
            var bytes = new byte[pixels.Length * channels * size];
            for (int i = 0; i < pixels.Length; i++)
                EncodeFloatTexel(format, pixels[i], bytes.AsSpan(i * channels * size, channels * size));
            return bytes;
        }

        internal static byte[] Encode(UnityEngine.TextureFormat format, UnityEngine.Color32[] pixels)
        {
            switch (format)
            {
                case UnityEngine.TextureFormat.Alpha8:
                {
                    var a = new byte[pixels.Length];
                    for (int i = 0; i < pixels.Length; i++) a[i] = pixels[i].a;
                    return a;
                }
                case UnityEngine.TextureFormat.R8:
                {
                    var b = new byte[pixels.Length];
                    for (int i = 0; i < pixels.Length; i++) b[i] = pixels[i].r;
                    return b;
                }
                case UnityEngine.TextureFormat.RG16:
                {
                    var b = new byte[pixels.Length * 2];
                    for (int i = 0; i < pixels.Length; i++) { b[i * 2] = pixels[i].r; b[i * 2 + 1] = pixels[i].g; }
                    return b;
                }
                case UnityEngine.TextureFormat.ARGB32:
                case UnityEngine.TextureFormat.BGRA32:
                {
                    var b = new byte[pixels.Length * 4];
                    for (int i = 0; i < pixels.Length; i++)
                    {
                        var c = pixels[i];
                        if (format == UnityEngine.TextureFormat.ARGB32) { b[i * 4] = c.a; b[i * 4 + 1] = c.r; b[i * 4 + 2] = c.g; b[i * 4 + 3] = c.b; }
                        else { b[i * 4] = c.b; b[i * 4 + 1] = c.g; b[i * 4 + 2] = c.r; b[i * 4 + 3] = c.a; }
                    }
                    return b;
                }
                case UnityEngine.TextureFormat.RGB24:
                {
                    var b = new byte[pixels.Length * 3];
                    for (int i = 0; i < pixels.Length; i++) { b[i * 3] = pixels[i].r; b[i * 3 + 1] = pixels[i].g; b[i * 3 + 2] = pixels[i].b; }
                    return b;
                }
                default:
                {
                    var b = new byte[pixels.Length * 4];
                    MemoryMarshal.AsBytes(pixels.AsSpan()).CopyTo(b);
                    return b;
                }
            }
        }
    }
}
