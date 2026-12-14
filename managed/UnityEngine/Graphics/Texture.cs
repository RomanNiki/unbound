using System;
using Unbound.Runtime;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

namespace UnityEngine
{
    /// <summary>Base of every texture. The pixels live on the native side under a handle.</summary>
    public partial class Texture : Object
    {
        public static readonly int GenerateAllMips = -1;

        /// <summary>Counts textures destroyed: materials holding one send it again
        /// (Material.Sync).</summary>
        internal static int s_DestroyedEpoch;

        /// <summary>Counts texture GPU-state transitions that bound materials must observe
        /// (pending deferred uploads, native handle changes, HDR decode metadata changes,
        /// render-texture descriptor/dynamic-scale changes). Materials check this single counter
        /// on their fast path so clean Sync() stays O(1) and 0-alloc.</summary>
        internal static int s_SyncEpoch;

        /// <summary>Sets the mipmap streaming debug view's material properties: Unbound streams no
        /// mipmaps, so there is nothing to show (measured to return: tests/projects/runtimeapis
        /// texture.streaming_debug_properties).</summary>
        [Unbound.EditorFaithful("no mipmap streaming: no streaming debug data; measured: tests/projects/runtimeapis texture.streaming_debug_properties")]
        public static void SetStreamingTextureMaterialDebugProperties() { }

        [Unbound.EditorFaithful("no mipmap streaming: no streaming debug data; measured: tests/projects/runtimeapis texture.streaming_debug_properties")]
        public static void SetStreamingTextureMaterialDebugProperties(int materialTextureSlot) { }
        sealed class TextureBaseState : Unbound.Runtime.ISharedAssetState
        {
            internal ulong m_NativeHandle;
            internal Unbound.Runtime.GpuHandleLease m_NativeLease;
            internal int m_Width;
            internal int m_Height;
            internal bool m_AstcMemoryPendingUpload;
            internal int m_AstcFallbackBytes;
            internal FilterMode m_FilterMode = FilterMode.Bilinear;
            internal TextureWrapMode m_WrapModeU = TextureWrapMode.Repeat;
            internal TextureWrapMode m_WrapModeV = TextureWrapMode.Repeat;
            internal TextureWrapMode m_WrapModeW = TextureWrapMode.Repeat;
            internal int m_AnisoLevel = 1;
            internal float m_MipMapBias;
            internal uint m_UpdateCount;
            internal Hash128 m_ImageContentsHash;
            internal int m_FrozenMipmapLimit = -1;
            internal string m_MipmapLimitGroupName;
            internal bool m_MipmapLimitGroupLoaded;
            internal int m_SentMipmapLimit;
            internal bool m_SentMipmapLimitFixed;
            internal ulong m_SentMipmapLimitHandle;
            internal IntPtr m_ExternalTexture;
            internal bool m_ExternalActive;
            internal bool m_ExternalBound;
            internal ExternalTextureInfo m_ExternalDescription;
        }
        readonly TextureBaseState m_BaseState = new TextureBaseState();

        /// <summary>The renderer's id of the texture (0: none yet).</summary>
        internal ulong m_NativeHandle
        {
            get => m_BaseState.m_NativeHandle;
            set
            {
                if (m_BaseState.m_NativeHandle != value)
                {
                    m_BaseState.m_NativeHandle = value;
                    m_BaseState.m_NativeLease = Unbound.Runtime.GpuHandleLease.Update(
                        m_BaseState.m_NativeLease, value, Unbound.Runtime.GpuHandleKind.Texture);
                    s_SyncEpoch++;
                }
            }
        }

        /// <summary>Whether sampling this texture requires pending GPU work (deferred pixel upload,
        /// lazy creation/resize, or external texture binding) before a draw can use it.</summary>
        internal virtual bool HasPendingGpuSync => IsExternalTexture && !m_ExternalBound;
        internal int m_Width { get => m_BaseState.m_Width; set => m_BaseState.m_Width = value; }
        internal int m_Height { get => m_BaseState.m_Height; set => m_BaseState.m_Height = value; }
        /// <summary>CPU blocks of an uninitialized ASTC texture before the measured fallback upload.</summary>
        internal bool m_AstcMemoryPendingUpload { get => m_BaseState.m_AstcMemoryPendingUpload; set => m_BaseState.m_AstcMemoryPendingUpload = value; }
        /// <summary>Software ASTC setup bytes attributed to this texture by the profiler.</summary>
        internal int m_AstcFallbackBytes { get => m_BaseState.m_AstcFallbackBytes; set => m_BaseState.m_AstcFallbackBytes = value; }
        FilterMode m_FilterMode { get => m_BaseState.m_FilterMode; set => m_BaseState.m_FilterMode = value; }
        TextureWrapMode m_WrapModeU { get => m_BaseState.m_WrapModeU; set => m_BaseState.m_WrapModeU = value; }
        TextureWrapMode m_WrapModeV { get => m_BaseState.m_WrapModeV; set => m_BaseState.m_WrapModeV = value; }
        internal TextureWrapMode m_WrapModeW { get => m_BaseState.m_WrapModeW; set => m_BaseState.m_WrapModeW = value; }
        int m_AnisoLevel { get => m_BaseState.m_AnisoLevel; set => m_BaseState.m_AnisoLevel = value; }
        float m_MipMapBias { get => m_BaseState.m_MipMapBias; set => m_BaseState.m_MipMapBias = value; }

        protected Texture() { }

        public virtual int width
        {
            get => m_Width;
            set => throw new NotImplementedException("Setting width is not supported for this texture type.");
        }

        public virtual int height
        {
            get => m_Height;
            set => throw new NotImplementedException("Setting height is not supported for this texture type.");
        }

        public FilterMode filterMode { get => m_FilterMode; set { SamplerEdited(m_FilterMode != value); m_FilterMode = value; OnSamplerChanged(); } }
        public TextureWrapMode wrapMode
        {
            get => m_WrapModeU;
            set { SamplerEdited(m_WrapModeU != value || m_WrapModeV != value || m_WrapModeW != value); m_WrapModeU = m_WrapModeV = m_WrapModeW = value; OnSamplerChanged(); }
        }
        public TextureWrapMode wrapModeU { get => m_WrapModeU; set { SamplerEdited(m_WrapModeU != value); m_WrapModeU = value; OnSamplerChanged(); } }
        public TextureWrapMode wrapModeV { get => m_WrapModeV; set { SamplerEdited(m_WrapModeV != value); m_WrapModeV = value; OnSamplerChanged(); } }
        public TextureWrapMode wrapModeW { get => m_WrapModeW; set { SamplerEdited(m_WrapModeW != value); m_WrapModeW = value; OnSamplerChanged(); } }
        public int anisoLevel { get => m_AnisoLevel; set { SamplerEdited(m_AnisoLevel != value); m_AnisoLevel = value; OnSamplerChanged(); } }
        public float mipMapBias { get => m_MipMapBias; set { SamplerEdited(m_MipMapBias != value); m_MipMapBias = value; EmitSamplerMetadata(); } }

        /// <summary>The engine's own change of the filter mode during command-buffer shadow
        /// sampling switches: updates the managed field without marking persistent assets dirty
        /// or flushing the command stream (the new filter travels in the binary stream command).</summary>
        internal void SetFilterModeInStream(FilterMode mode) => m_FilterMode = mode;

        /// <summary>Applies all imported sampler properties together and emits one native update.</summary>
        internal void ApplyImportSampler(FilterMode filter, TextureWrapMode wrapU, TextureWrapMode wrapV, TextureWrapMode wrapW, int aniso)
        {
            m_FilterMode = filter;
            m_WrapModeU = wrapU;
            m_WrapModeV = wrapV;
            m_WrapModeW = wrapW;
            m_AnisoLevel = aniso;
            OnSamplerChanged();
        }

        /// <summary>The engine's own change of the mip bias (a supersampled screen capture's), no
        /// edit of an asset.</summary>
        internal void SetMipMapBiasQuietly(float bias)
        {
            m_MipMapBias = bias;
            EmitSamplerMetadata();
        }

        /// <summary>A sampler setting changed by script dirties a texture asset (matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/tmpatlas op.Filter, op.Wrap, op.Aniso, op.MipBias; a
        /// setting set to the value it has is unmeasured: left clean).</summary>
        void SamplerEdited(bool changed)
        {
            if (changed && Compat.AssetEditsMeasured && IsNativeAsset) MarkAssetEdited();
        }
        public Vector2 texelSize => new Vector2(m_Width > 0 ? 1f / m_Width : 0f, m_Height > 0 ? 1f / m_Height : 0f);
        [Unbound.EditorFaithful("the base answer, as Unity's: render textures are not CPU-readable; readable texture classes (including Texture2D and WebCamTexture) override it")]
        public virtual bool isReadable => IsReadableOf();
        internal virtual bool IsReadableOf() => false;
        public virtual GraphicsFormat graphicsFormat => GraphicsFormatOf();
        internal virtual GraphicsFormat GraphicsFormatOf() => GraphicsFormat.R8G8B8A8_SRGB;
        public GraphicsTexture graphicsTexture => GraphicsTexture.Wrap(this);

        internal void RecordInitialAstcMemory(TextureFormat format, bool createUninitialized)
        {
            if (createUninitialized)
                m_AstcMemoryPendingUpload = MemorySizes.MeasuresAstcFallback(this, format);
            else
                MemorySizes.RecordAstcFallback(this, format);
        }

        internal void RecordUploadedAstcMemory(TextureFormat format)
        {
            MemorySizes.RecordAstcFallback(this, format);
            m_AstcMemoryPendingUpload = false;
        }

        public virtual TextureDimension dimension
        {
            get => TextureDimension.Tex2D;
            set => throw new NotImplementedException("Setting dimension is not supported for this texture type.");
        }
        public int mipmapCount => MipmapCount();

        /// <summary>The mip count of the kind of texture (mipmapCount is not virtual in Unity: game
        /// code may call it without virtual dispatch).</summary>
        internal virtual int MipmapCount() => 1;
        uint m_UpdateCount { get => m_BaseState.m_UpdateCount; set => m_BaseState.m_UpdateCount = value; }
        public uint updateCount => m_UpdateCount;
        public Hash128 imageContentsHash { get => m_BaseState.m_ImageContentsHash; set => m_BaseState.m_ImageContentsHash = value; }

        internal virtual void OnSamplerChanged() => EmitSamplingProperties();

        /// <summary>The anisotropic level the device samples the texture at before the global
        /// setting (QualitySettings.anisotropicFiltering and its limits) applies.</summary>
        internal virtual int SamplerAnisoLevel => m_AnisoLevel;

        internal void EmitSamplingProperties()
        {
            if (m_NativeHandle == 0 || !Unbound.Runtime.Native.IsReady) return;
            Unbound.Runtime.GfxStream.FlushForTexture(m_NativeHandle);
            Unbound.Runtime.Native.Call("texture-sampling-properties",
                $"{{\"handle\":{m_NativeHandle},\"filterMode\":{(int)m_FilterMode},\"wrapU\":{(int)m_WrapModeU},\"wrapV\":{(int)m_WrapModeV},\"wrapW\":{(int)m_WrapModeW},\"anisoLevel\":{SamplerAnisoLevel}}}");
        }

        // The mip bias uses the JSON control channel, outside the texture packet. Initial quiet
        // sampler state must be sent when its first handle is uploaded.
        internal unsafe void UploadTexture(TexturePacket* packet)
        {
            // Kept red first, a B8G8R8A8 color tells the renderer its order, which a copy into or
            // out of a red-first texture moves on a device storing it blue first (Metal).
            // Non-render-target 16-bit packed textures keep their declared packing too so copies
            // to or from native packed targets only repack when both sides share the same format.
            var gf = GraphicsFormatOf();
            if ((packet->RenderTarget & TexturePacket.ScreenOrder) == 0 && TexturePacket.IsBlueFirst(gf))
                packet->RenderTarget |= TexturePacket.BlueFirst;
            if ((packet->RenderTarget & RenderTexture.PackedMask) == 0)
                packet->RenderTarget |= RenderTexture.PackedChannelBitsOf(gf);
            Unbound.Runtime.Native.UploadTexture(m_NativeHandle, packet);
            if (m_MipMapBias != 0f) EmitSamplerMetadata();
            SyncMipmapLimit();
        }

        /// <summary>The smallest side a texture keeps under the quality level's mipmap limit.</summary>
        const int MipmapLimitMinimumSide = 8;

        /// <summary>How many top mips the quality level's texture mipmap limit
        /// (QualitySettings.globalTextureMipmapLimit) may drop from a texture of this size and mip
        /// count: never its last mip, nor so many that its smaller side falls below 8 texels
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/mipmaplimit: 64x64 drops at most
        /// 3, 16x16 1, 8x8, 64x8 and 8x64 none, 64x64 with 3 mips 2; sides that are not powers of
        /// two are not measured).</summary>
        internal static int MaxMipmapLimit(int width, int height, int mipCount)
        {
            int side = Math.Min(width, height), drop = 0;
            while (drop < mipCount - 1 && (side >> (drop + 1)) >= MipmapLimitMinimumSide) drop++;
            return drop;
        }

        /// <summary>The most top mips the quality level's mipmap limit drops from this texture
        /// (0 for the kinds it leaves whole and for a texture that ignores it).</summary>
        internal virtual int MipmapLimitMaxDrop => 0;

        /// <summary>The top mips a texture whose CPU copy a script's Apply discarded dropped in that
        /// upload (-1: it follows the limit; the engine's own applies freeze nothing). Such a texture is not uploaded again when the limit changes
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/mipmaplimit scriptLocked.*; the
        /// Scripting API's Texture2D.Apply and Texture2DArray.Apply say so for both); it follows the
        /// limit again once it has pixels of its own again (Init, a reload).</summary>
        internal int m_FrozenMipmapLimit { get => m_BaseState.m_FrozenMipmapLimit; set => m_BaseState.m_FrozenMipmapLimit = value; }

        internal int FrozenMipmapLimit => m_FrozenMipmapLimit;

        internal string m_MipmapLimitGroupName { get => m_BaseState.m_MipmapLimitGroupName; set => m_BaseState.m_MipmapLimitGroupName = value; }
        internal bool m_MipmapLimitGroupLoaded { get => m_BaseState.m_MipmapLimitGroupLoaded; set => m_BaseState.m_MipmapLimitGroupLoaded = value; }
        // Registration flags stay per-wrapper because s_GroupedTextures and s_ImportedMipmapTextures
        // hold WeakReference<Texture> entries targeting individual managed wrappers.
        internal bool m_RegisteredGrouped;
        internal bool m_RegisteredImportedCandidate;
        static readonly System.Collections.Generic.List<WeakReference<Texture>> s_GroupedTextures = new System.Collections.Generic.List<WeakReference<Texture>>();
        static readonly System.Collections.Generic.List<WeakReference<Texture>> s_ImportedMipmapTextures = new System.Collections.Generic.List<WeakReference<Texture>>();

        internal void OnReloadWrapperCreated()
        {
            m_RegisteredGrouped = false;
            m_RegisteredImportedCandidate = false;
            if (!string.IsNullOrEmpty(m_MipmapLimitGroupName)) RegisterGroupedTexture(this);
            if (!m_MipmapLimitGroupLoaded && !string.IsNullOrEmpty(ImportedAssetGuid)) RegisterImportedMipmapLimitCandidate();
        }

        internal virtual string ImportedAssetGuid => null;

        internal void ApplyMipmapLimitDescriptorInternal(MipmapLimitDescriptor descriptor)
        {
            m_MipmapLimitGroupLoaded = true;
            if (Unbound.Runtime.Compat.MipmapLimitGroupsMeasured)
            {
                SetMipmapLimitGroupInternal(descriptor.groupName);
            }
            else
            {
                if (!string.IsNullOrEmpty(descriptor.groupName))
                    Unbound.Runtime.Stubs.Ignored("UnityEngine.MipmapLimitDescriptor.groupName", "texture mipmap limit groups are unmeasured on this release and fall back to the global texture mipmap limit");
                SetMipmapLimitGroupInternal(null);
            }
        }

        internal void RegisterImportedMipmapLimitCandidate()
        {
            if (m_MipmapLimitGroupLoaded || string.IsNullOrEmpty(ImportedAssetGuid)) return;
            if (QualitySettings.HasAnyMipmapLimitGroups && Unbound.Runtime.Compat.MipmapLimitGroupsMeasured)
            {
                EnsureImportedMipmapLimitGroup();
                return;
            }
            lock (s_ImportedMipmapTextures)
            {
                if (m_RegisteredImportedCandidate) return;
                m_RegisteredImportedCandidate = true;
                s_ImportedMipmapTextures.Add(new WeakReference<Texture>(this));
            }
        }

        internal static void LoadPendingImportedMipmapLimitGroups()
        {
            if (!Unbound.Runtime.Compat.MipmapLimitGroupsMeasured) return;
            System.Collections.Generic.List<Texture> pending = null;
            lock (s_ImportedMipmapTextures)
            {
                for (int i = s_ImportedMipmapTextures.Count - 1; i >= 0; i--)
                {
                    if (s_ImportedMipmapTextures[i].TryGetTarget(out var tex) && tex != null && tex && !tex.m_MipmapLimitGroupLoaded)
                    {
                        tex.m_RegisteredImportedCandidate = false;
                        pending ??= new System.Collections.Generic.List<Texture>();
                        pending.Add(tex);
                    }
                    s_ImportedMipmapTextures.RemoveAt(i);
                }
            }
            if (pending == null) return;
            for (int i = 0; i < pending.Count; i++)
                pending[i].EnsureImportedMipmapLimitGroup();
        }

        internal void EnsureImportedMipmapLimitGroup()
        {
            if (m_MipmapLimitGroupLoaded) return;
            m_MipmapLimitGroupLoaded = true;
            string guid = ImportedAssetGuid;
            if (string.IsNullOrEmpty(guid) || !Unbound.Runtime.Native.IsReady) return;
            try
            {
                var docs = Unbound.Runtime.Native.LoadDocuments("meta:" + guid);
                SetMipmapLimitGroupInternal(docs.Count > 0 ? docs[0].Body.Str("mipmapLimitGroupName") : null);
            }
            catch (Exception) { }
        }

        internal void SetMipmapLimitGroupInternal(string groupName)
        {
            string normalized = string.IsNullOrEmpty(groupName) ? null : groupName;
            m_MipmapLimitGroupName = normalized;
            if (normalized != null) RegisterGroupedTexture(this);
        }

        internal static void RegisterGroupedTexture(Texture texture)
        {
            if (texture == null) return;
            lock (s_GroupedTextures)
            {
                if (texture.m_RegisteredGrouped) return;
                texture.m_RegisteredGrouped = true;
                s_GroupedTextures.Add(new WeakReference<Texture>(texture));
            }
        }

        internal static void ResyncGroupedTextures(string groupName)
        {
            if (!Unbound.Runtime.Compat.MipmapLimitGroupsMeasured) return;
            System.Collections.Generic.List<Texture> toSync = null;
            lock (s_GroupedTextures)
            {
                for (int i = s_GroupedTextures.Count - 1; i >= 0; i--)
                {
                    if (!s_GroupedTextures[i].TryGetTarget(out var tex) || tex == null || !tex)
                    {
                        s_GroupedTextures.RemoveAt(i);
                        continue;
                    }
                    if (groupName == null || tex.m_MipmapLimitGroupName == groupName)
                    {
                        toSync ??= new System.Collections.Generic.List<Texture>();
                        toSync.Add(tex);
                    }
                }
            }
            if (toSync == null) return;
            for (int i = 0; i < toSync.Count; i++)
                toSync[i].SyncMipmapLimit();
            TextureStreamingManager.OnAllMipmapLimitsChanged();
        }

        internal int EffectiveActiveMipmapLimit =>
            m_MipmapLimitGroupName != null && Unbound.Runtime.Compat.MipmapLimitGroupsMeasured
                ? QualitySettings.ResolveMipmapLimitForGroup(m_MipmapLimitGroupName, s_ActiveMipmapLimit)
                : s_ActiveMipmapLimit;

        /// <summary>Whether the renderer samples fewer mips of this texture than it holds.</summary>
        internal bool UnderMipmapLimit => FrozenMipmapLimit > 0 || (FrozenMipmapLimit < 0 && Math.Min(EffectiveActiveMipmapLimit, MipmapLimitMaxDrop) > 0);

        /// <summary>A GPU copy or readback of a texture under the mipmap limit reads or writes its
        /// whole chain; the Editor's mip 0 is the dropped size there (Scripting API 6000.0,
        /// Texture2D.activeMipmapLimit). Said once.</summary>
        internal static void WarnCopyUnderMipmapLimit(string api, Texture texture)
        {
            if (texture == null || !texture.UnderMipmapLimit) return;
            // Each use counts; the member's name is built once per API.
            string member;
            lock (s_CopyWarnings)
                if (!s_CopyWarnings.TryGetValue(api, out member))
                    s_CopyWarnings[api] = member = api + " of a texture under the texture mipmap limit";
            Unbound.Runtime.Stubs.Ignored(member, "addresses the texture's whole mip chain, not the mips the limit keeps");
        }

        static readonly System.Collections.Generic.Dictionary<string, string> s_CopyWarnings = new System.Collections.Generic.Dictionary<string, string>();

        /// <summary>What the renderer holds for <see cref="m_SentMipmapLimitHandle"/>: the most mips
        /// it drops and whether that is a fixed count.</summary>
        int m_SentMipmapLimit { get => m_BaseState.m_SentMipmapLimit; set => m_BaseState.m_SentMipmapLimit = value; }
        bool m_SentMipmapLimitFixed { get => m_BaseState.m_SentMipmapLimitFixed; set => m_BaseState.m_SentMipmapLimitFixed = value; }
        ulong m_SentMipmapLimitHandle { get => m_BaseState.m_SentMipmapLimitHandle; set => m_BaseState.m_SentMipmapLimitHandle = value; }

        /// <summary>Tells the renderer the most top mips this texture drops under the quality
        /// level's limit (or the fixed count of a frozen or grouped texture), when that changed.</summary>
        internal void SyncMipmapLimit()
        {
            if (m_NativeHandle == 0 || !Unbound.Runtime.Native.IsReady) return;
            int frozen = FrozenMipmapLimit;
            bool grouped = m_MipmapLimitGroupName != null && Unbound.Runtime.Compat.MipmapLimitGroupsMeasured;
            bool isFixed = frozen >= 0 || grouped;
            int drop = frozen >= 0
                ? frozen
                : (grouped ? Math.Min(EffectiveActiveMipmapLimit, MipmapLimitMaxDrop) : MipmapLimitMaxDrop);
            bool known = m_SentMipmapLimitHandle == m_NativeHandle;
            int sent = known ? m_SentMipmapLimit : 0;
            bool sentFixed = known && m_SentMipmapLimitFixed;
            m_SentMipmapLimitHandle = m_NativeHandle;
            m_SentMipmapLimit = drop;
            m_SentMipmapLimitFixed = isFixed;
            if (drop == sent && (isFixed == sentFixed || drop == 0)) return;
            Unbound.Runtime.GfxStream.FlushForTexture(m_NativeHandle);
            Unbound.Runtime.Native.Call("texture-mipmap-limit", string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{{\"handle\":{m_NativeHandle},\"maxDrop\":{drop},\"fixed\":{(isFixed ? "true" : "false")}}}"));
        }

        internal void EmitSamplerMetadata()
        {
            if (m_NativeHandle == 0 || !Unbound.Runtime.Native.IsReady) return;
            Unbound.Runtime.GfxStream.FlushForTexture(m_NativeHandle);
            float bias = float.IsFinite(m_MipMapBias) ? m_MipMapBias : 0f;
            Unbound.Runtime.Native.Call("texture-sampler-state", string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{{\"handle\":{m_NativeHandle},\"mipBias\":{bias:R}}}"));
        }

        internal void ReadSamplerMetadata()
        {
            if (!Unbound.Runtime.Native.IsReady) return;
            var reply = Unbound.Runtime.Native.Call("texture-sampler-state", string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{{\"handle\":{m_NativeHandle}}}"));
            using var doc = System.Text.Json.JsonDocument.Parse(reply);
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Number && doc.RootElement.TryGetSingle(out var bias))
                m_MipMapBias = bias;
        }

        /// <summary>Sets the sampler without telling the renderer (before the texture exists).</summary>
        internal void SetSamplerQuietly(FilterMode filter, TextureWrapMode u, TextureWrapMode v, TextureWrapMode w, int aniso, float mipBias)
        {
            m_FilterMode = filter;
            m_WrapModeU = u;
            m_WrapModeV = v;
            m_WrapModeW = w;
            m_AnisoLevel = aniso;
            m_MipMapBias = mipBias;
        }

        /// <summary>The device's native texture pointer, sharing the renderer's storage
        /// (<see cref="NativePlugins.TexturePointer"/>).</summary>
        public IntPtr GetNativeTexturePtr() => NativePointer();

        internal virtual IntPtr NativePointer() => IsExternalTexture ? ExternalNativePointer() : NativePlugins.TexturePointer(TextureHandles.Of(this), false);

        public void IncrementUpdateCount() => m_UpdateCount++;

        /// <summary>The update count a texture taking a new import in place carries on with.</summary>
        internal void SetUpdateCount(uint count) => m_UpdateCount = count;

        /// <summary>The texture mipmap limit textures are sampled under: what the quality level's
        /// limit sets, and these two set without changing the level's (matches the Unity
        /// 6000.0.71f1 Editor, tests/projects/mipmaplimit textureLimits.*, afterMaster3).</summary>
        static int s_ActiveMipmapLimit;

        internal static int ActiveMipmapLimit => s_ActiveMipmapLimit;

        /// <summary>Makes <paramref name="limit"/> (at least 0; a negative limit set here is not
        /// measured, the quality level's reads 0) the limit the renderer samples textures under.</summary>
        internal static void SetActiveMipmapLimit(int limit)
        {
            s_ActiveMipmapLimit = Math.Max(0, limit);
            if (s_ActiveMipmapLimit > 0 && SystemInfo.graphicsDeviceType == GraphicsDeviceType.Metal && !Unbound.Runtime.Compat.TextureMipmapLimitMetalMeasured)
                Unbound.Runtime.Stubs.Ignored("the texture mipmap limit on Metal", "keeps the 8-texel floor measured on Unity 6000.0.71f1 (tests/projects/mipmaplimit); this release's Metal device is not measured");
            Unbound.Runtime.GfxStream.MipmapLimit(s_ActiveMipmapLimit);
            ResyncGroupedTextures(null);
            TextureStreamingManager.OnAllMipmapLimitsChanged();
        }

        [global::System.@ObsoleteAttribute("masterTextureLimit has been deprecated. Use globalMipmapLimit instead (UnityUpgradable) -> globalMipmapLimit", false)] public static int masterTextureLimit { get => s_ActiveMipmapLimit; set => SetActiveMipmapLimit(value); }
        [global::System.@ObsoleteAttribute("globalMipmapLimit is not supported. Use QualitySettings.globalTextureMipmapLimit or Mipmap Limit Groups instead.", false)] public static int globalMipmapLimit { get => s_ActiveMipmapLimit; set => SetActiveMipmapLimit(value); }
        static AnisotropicFiltering s_Anisotropic = AnisotropicFiltering.Enable;
        static int s_ForcedMinAniso = 9, s_GlobalMaxAniso = 16;

        /// <summary>Disable: no texture filters anisotropically; Enable: as each texture says;
        /// ForceEnable: every texture at least at the forced minimum level.</summary>
        public static AnisotropicFiltering anisotropicFiltering
        {
            get => s_Anisotropic;
            set
            {
                s_Anisotropic = value;
                EmitAnisotropicFiltering();
            }
        }
        public static bool allowThreadedTextureCreation { get; set; } = true;
        static bool s_StreamingTextureForceLoadAll;
        static bool s_StreamingTextureDiscardUnusedMips;

        public static bool streamingTextureForceLoadAll
        {
            get => s_StreamingTextureForceLoadAll;
            set
            {
                s_StreamingTextureForceLoadAll = value;
                TextureStreamingManager.SetForceLoadAll(value);
            }
        }

        public static bool streamingTextureDiscardUnusedMips
        {
            get => s_StreamingTextureDiscardUnusedMips;
            set
            {
                s_StreamingTextureDiscardUnusedMips = value;
                TextureStreamingManager.SetDiscardUnusedMips(value);
            }
        }

        public static ulong totalTextureMemory
        {
            get
            {
                MainThreadCheck.Check("get_totalTextureMemory");
                if (!Compat.MipmapStreamingMeasured)
                {
                    Stubs.Ignored("Texture.totalTextureMemory", "is not tracked yet: it answers 0");
                    return 0;
                }
                return TextureStreamingManager.GetTotalTextureMemory();
            }
        }

        public static ulong currentTextureMemory
        {
            get
            {
                MainThreadCheck.Check("get_currentTextureMemory");
                if (!Compat.MipmapStreamingMeasured)
                {
                    Stubs.Ignored("Texture.currentTextureMemory", "is not tracked yet: it answers 0");
                    return 0;
                }
                return TextureStreamingManager.GetCurrentTextureMemory();
            }
        }

        public static ulong desiredTextureMemory
        {
            get
            {
                MainThreadCheck.Check("get_desiredTextureMemory");
                if (!Compat.MipmapStreamingMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Texture.desiredTextureMemory");
                    return 0;
                }
                return TextureStreamingManager.GetDesiredTextureMemory();
            }
        }

        public static ulong targetTextureMemory
        {
            get
            {
                MainThreadCheck.Check("get_targetTextureMemory");
                if (!Compat.MipmapStreamingMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Texture.targetTextureMemory");
                    return 0;
                }
                return TextureStreamingManager.GetTargetTextureMemory();
            }
        }

        public static ulong nonStreamingTextureMemory
        {
            get
            {
                MainThreadCheck.Check("get_nonStreamingTextureMemory");
                if (!Compat.MipmapStreamingMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Texture.nonStreamingTextureMemory");
                    return 0;
                }
                return TextureStreamingManager.GetNonStreamingTextureMemory();
            }
        }

        public static ulong streamingMipmapUploadCount
        {
            get
            {
                MainThreadCheck.Check("get_streamingMipmapUploadCount");
                if (!Compat.MipmapStreamingMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Texture.streamingMipmapUploadCount");
                    return 0;
                }
                return TextureStreamingManager.GetStreamingMipmapUploadCount();
            }
        }

        public static ulong streamingRendererCount
        {
            get
            {
                MainThreadCheck.Check("get_streamingRendererCount");
                if (!Compat.MipmapStreamingMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Texture.streamingRendererCount");
                    return 0;
                }
                return TextureStreamingManager.GetStreamingRendererCount();
            }
        }

        public static ulong streamingTextureCount
        {
            get
            {
                MainThreadCheck.Check("get_streamingTextureCount");
                if (!Compat.MipmapStreamingMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Texture.streamingTextureCount");
                    return 0;
                }
                return TextureStreamingManager.GetStreamingTextureCount();
            }
        }

        public static ulong nonStreamingTextureCount
        {
            get
            {
                MainThreadCheck.Check("get_nonStreamingTextureCount");
                if (!Compat.MipmapStreamingMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Texture.nonStreamingTextureCount");
                    return 0;
                }
                return TextureStreamingManager.GetNonStreamingTextureCount();
            }
        }

        public static ulong streamingTexturePendingLoadCount
        {
            get
            {
                MainThreadCheck.Check("get_streamingTexturePendingLoadCount");
                if (!Compat.MipmapStreamingMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Texture.streamingTexturePendingLoadCount");
                    return 0;
                }
                return TextureStreamingManager.GetStreamingTexturePendingLoadCount();
            }
        }

        public static ulong streamingTextureLoadingCount
        {
            get
            {
                MainThreadCheck.Check("get_streamingTextureLoadingCount");
                if (!Compat.MipmapStreamingMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Texture.streamingTextureLoadingCount");
                    return 0;
                }
                return TextureStreamingManager.GetStreamingTextureLoadingCount();
            }
        }

        /// <summary>The forced minimum (ForceEnable) and the maximum anisotropic level; -1 keeps
        /// the default (9, 16).</summary>
        public static void SetGlobalAnisotropicFilteringLimits(int forcedMin, int globalMax)
        {
            s_ForcedMinAniso = forcedMin < 0 ? 9 : forcedMin;
            s_GlobalMaxAniso = globalMax < 0 ? 16 : globalMax;
            EmitAnisotropicFiltering();
        }

        internal static void EmitAnisotropicFiltering() =>
            Unbound.Runtime.GfxStream.Anisotropy((int)s_Anisotropic, s_ForcedMinAniso, s_GlobalMaxAniso);
    }
}
