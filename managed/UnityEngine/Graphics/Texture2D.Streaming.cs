using System;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>
    /// Mipmap streaming's per-texture state and queries (matches the Unity 6000.0.71f1 Editor,
    /// tests/projects/mipstreaming): a texture streams when its importer (or asset file) enables
    /// streaming mipmaps and it has at least two mip levels. Under the measured 6000.0 family,
    /// <see cref="TextureStreamingManager"/> tracks calculated, desired, loaded and loading levels
    /// per frame across scene renderers and cameras; other release families keep the unmeasured
    /// fallback with loud notices.
    /// </summary>
    public sealed partial class Texture2D
    {
        internal bool m_StreamingRead { get => m_State.m_StreamingRead; set => m_State.m_StreamingRead = value; }
        internal bool m_Streaming { get => m_State.m_Streaming; set => m_State.m_Streaming = value; }
        internal bool m_StreamsLevels { get => m_State.m_StreamsLevels; set => m_State.m_StreamsLevels = value; }
        internal bool m_StreamingCopy { get => m_State.m_StreamingCopy; set => m_State.m_StreamingCopy = value; }
        internal int m_StreamingPriority { get => m_State.m_StreamingPriority; set => m_State.m_StreamingPriority = value; }
        internal int m_RequestedMipmapLevel { get => m_State.m_RequestedMipmapLevel; set => m_State.m_RequestedMipmapLevel = value; }
        internal int m_MinimumMipmapLevel { get => m_State.m_MinimumMipmapLevel; set => m_State.m_MinimumMipmapLevel = value; }
        internal int m_LoadedMipmapLevel { get => m_State.m_LoadedMipmapLevel; set => m_State.m_LoadedMipmapLevel = value; }
        internal bool m_LoadAllMips { get => m_State.m_LoadAllMips; set => m_State.m_LoadAllMips = value; }
        internal int m_StreamingIndex { get => m_State.m_StreamingIndex; set => m_State.m_StreamingIndex = value; }
        internal TextureStreamingManager.TrackingKind m_StreamingKind { get => m_State.m_StreamingKind; set => m_State.m_StreamingKind = value; }

        /// <summary>A streaming texture's minimum level before a script sets one (any size measured: 3, 7 and 11 mips).</summary>
        const int k_StreamingMinimumLevel = TextureStreamingManager.DefaultMinimumMipLevel;

        internal void ReadStreaming()
        {
            if (m_StreamingRead) return;
            if (!Native.IsReady && !EditorHooks.Current.AssetDatabaseHasListing) return;
            string path = EditorHooks.Current.GetAssetPath(this);
            if (string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(m_AssetGuid))
                path = EditorHooks.Current.GUIDToAssetPath(m_AssetGuid);
            if (string.IsNullOrEmpty(path))
            {
                if (!string.IsNullOrEmpty(m_AssetGuid)) return;
                m_StreamingRead = true;
                return;
            }
            m_StreamingRead = true;
            if (EditorHooks.Current.TryGetTextureStreamingMipMaps(path, out var streamingMipmaps, out var streamingMipmapsPriority))
                SetStreaming(streamingMipmaps, streamingMipmapsPriority);
        }

        /// <summary>The streaming settings an imported or deserialized texture starts with.</summary>
        internal void SetStreaming(bool streaming, int priority)
        {
            m_StreamingRead = true;
            m_Streaming = streaming;
            m_StreamingPriority = priority;
            m_StreamsLevels = streaming && mipmapCount > 1;
            m_RequestedMipmapLevel = -1;
            m_MinimumMipmapLevel = m_StreamsLevels ? k_StreamingMinimumLevel : -1;
            TextureStreamingManager.OnTextureCreatedOrChanged(this);
        }

        /// <summary>Recomputes streaming eligibility after dimensions or mip count change (for example
        /// via <see cref="Reinitialize(int, int, TextureFormat, bool)"/>).</summary>
        internal void RefreshStreamingEligibility()
        {
            bool streamsLevels = m_Streaming && mipmapCount > 1;
            if (streamsLevels == m_StreamsLevels) return;
            m_StreamsLevels = streamsLevels;
            m_RequestedMipmapLevel = -1;
            m_MinimumMipmapLevel = m_StreamsLevels ? k_StreamingMinimumLevel : -1;
        }

        /// <summary>A copy's streaming state: its source's settings and priority, no requested level.</summary>
        void CopyStreamingTo(Texture2D copy)
        {
            ReadStreaming();
            copy.SetStreaming(m_Streaming, m_StreamingPriority);
            if (!Compat.MipmapStreamingMeasured)
            {
                copy.m_StreamingCopy = true;
                bool calculated = LegacyCalculated();
                int level = calculated ? LegacyDesiredLevel() : m_LoadedMipmapLevel;
                if (calculated ? LegacyCalculatedLevel() != level || (m_RequestedMipmapLevel >= 0 && m_RequestedMipmapLevel != level) : level > 0)
                    Stubs.Ignored("Texture2D.loadedMipmapLevel of a copy", "a copy reports its source's desired level (for a source not calculated, its loaded level) as loaded (measured where the source's requested, calculated and desired levels were all the same)");
                copy.m_LoadedMipmapLevel = Mathf.Max(0, level);
            }
        }

        public bool streamingMipmaps { get { ReadStreaming(); return m_Streaming; } }

        public int streamingMipmapsPriority { get { ReadStreaming(); return m_StreamingPriority; } }

        internal bool loadAllMips
        {
            get
            {
                if (!Compat.MipmapStreamingMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Texture2D.loadAllMips");
                    return false;
                }
                ReadStreaming();
                return m_LoadAllMips;
            }
            set
            {
                if (!Compat.MipmapStreamingMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.Texture2D.loadAllMips");
                    return;
                }
                ReadStreaming();
                m_LoadAllMips = value;
                TextureStreamingManager.SyncLoadAllMips(this, value);
            }
        }

        public int requestedMipmapLevel
        {
            get { ReadStreaming(); return m_RequestedMipmapLevel; }
            set
            {
                ReadStreaming();
                if (!m_StreamsLevels) return;
                m_RequestedMipmapLevel = Mathf.Clamp(value, 0, MostReducedLevel());
                TextureStreamingManager.SyncRequestedMipLevel(this, m_RequestedMipmapLevel);
            }
        }

        public void ClearRequestedMipmapLevel()
        {
            ReadStreaming();
            if (!m_StreamsLevels) return;
            m_RequestedMipmapLevel = -1;
            TextureStreamingManager.SyncRequestedMipLevel(this, -1);
        }

        public int minimumMipmapLevel
        {
            get { ReadStreaming(); return m_MinimumMipmapLevel; }
            set
            {
                ReadStreaming();
                if (!m_StreamsLevels) return;
                m_MinimumMipmapLevel = Mathf.Clamp(value, 0, MostReducedLevel());
                TextureStreamingManager.SyncMinimumMipLevel(this, m_MinimumMipmapLevel);
            }
        }

        /// <summary>Back to the level a streaming texture starts with (8, as the Editor reads it back).</summary>
        public void ClearMinimumMipmapLevel()
        {
            ReadStreaming();
            if (!m_StreamsLevels) return;
            m_MinimumMipmapLevel = k_StreamingMinimumLevel;
            TextureStreamingManager.SyncMinimumMipLevel(this, k_StreamingMinimumLevel);
        }

        /// <summary>The most a requested or minimum level can reduce a texture: the quality level's
        /// maximum level reduction, at most its last mip.</summary>
        int MostReducedLevel() =>
            Mathf.Min(Math.Max(0, QualitySettings.streamingMipmapsMaxLevelReduction), Mathf.Max(0, mipmapCount - 1));

        /// <summary>Unmeasured-release fallback: whether the texture reports a calculated level.</summary>
        bool LegacyCalculated()
        {
            ReadStreaming();
            if (m_Streaming && !m_StreamsLevels && QualitySettings.streamingMipmapsActive)
                Stubs.Ignored("Texture2D levels of a streaming texture without mipmaps", "while streaming is active they are not measured (the Editor's answers vary between runs): -1, as before streaming is active");
            return m_StreamsLevels && !m_StreamingCopy && QualitySettings.streamingMipmapsActive;
        }

        int LegacyCalculatedLevel()
        {
            Stubs.Ignored("Texture2D.calculatedMipmapLevel", "a drawn texture's level from its size on screen is not simulated: every streaming texture is calculated at the maximum level reduction, as one not drawn is");
            return QualitySettings.streamingMipmapsMaxLevelReduction;
        }

        int LegacyDesiredLevel() =>
            !LegacyCalculated() ? -1 : m_RequestedMipmapLevel >= 0 ? m_RequestedMipmapLevel : Mathf.Min(LegacyCalculatedLevel(), m_MinimumMipmapLevel);

        public int calculatedMipmapLevel
        {
            get
            {
                ReadStreaming();
                if (m_Streaming && !m_StreamsLevels && QualitySettings.streamingMipmapsActive)
                    Stubs.Ignored("Texture2D levels of a streaming texture without mipmaps", "while streaming is active they are not measured (the Editor's answers vary between runs): -1, as before streaming is active");
                if (!Compat.MipmapStreamingMeasured)
                    return LegacyCalculated() ? LegacyCalculatedLevel() : -1;
                return m_StreamsLevels ? TextureStreamingManager.GetCalculatedMipmapLevel(this) : -1;
            }
        }

        public int desiredMipmapLevel
        {
            get
            {
                ReadStreaming();
                if (m_Streaming && !m_StreamsLevels && QualitySettings.streamingMipmapsActive)
                    Stubs.Ignored("Texture2D levels of a streaming texture without mipmaps", "while streaming is active they are not measured (the Editor's answers vary between runs): -1, as before streaming is active");
                if (!Compat.MipmapStreamingMeasured)
                    return LegacyDesiredLevel();
                return m_StreamsLevels ? TextureStreamingManager.GetDesiredMipmapLevel(this) : -1;
            }
        }

        public int loadingMipmapLevel
        {
            get
            {
                ReadStreaming();
                return Compat.MipmapStreamingMeasured ? TextureStreamingManager.GetLoadingMipmapLevel(this) : m_LoadedMipmapLevel;
            }
        }

        public int loadedMipmapLevel
        {
            get
            {
                ReadStreaming();
                return Compat.MipmapStreamingMeasured ? TextureStreamingManager.GetLoadedMipmapLevel(this) : m_LoadedMipmapLevel;
            }
        }

        public bool IsRequestedMipmapLevelLoaded()
        {
            ReadStreaming();
            if (m_RequestedMipmapLevel < 0) return true;
            if (!Compat.MipmapStreamingMeasured) return m_RequestedMipmapLevel == m_LoadedMipmapLevel;
            return m_RequestedMipmapLevel == TextureStreamingManager.GetLoadedMipmapLevel(this)
                && m_RequestedMipmapLevel == TextureStreamingManager.GetLoadingMipmapLevel(this);
        }
    }
}
