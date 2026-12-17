using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unbound.Runtime;
using UnityEngine.Audio;

namespace UnityEngine.Audio
{
    public abstract partial class AudioResource : Object
    {
        protected internal AudioResource() { }
    }
}

namespace UnityEngine
{
    /// <summary>
    /// Audio data: an imported asset (decoded by the native importer with the active build
    /// target's AudioImporter settings), a player clip of an AssetBundle (its FSB5 bank decoded
    /// natively) or a clip made by <c>AudioClip.Create</c>. The samples live in the native mixer, by
    /// handle.
    /// </summary>
    [ClassId(83)]
    public sealed partial class AudioClip : AudioResource
    {
        public delegate void PCMReaderCallback(float[] data);

        public delegate void PCMSetPositionCallback(int position);

        sealed class AudioClipState : Unbound.Runtime.ISharedAssetState
        {
            internal ulong m_Handle;
            internal int m_Samples;
            internal int m_Channels;
            internal int m_Frequency;
            internal AudioClipLoadType m_LoadType;
            internal bool m_PreloadAudioData = true;
            internal bool m_Ambisonic;
            internal bool m_LoadInBackground;
            internal ClipLoadStatus m_LoadStatus = new ClipLoadStatus();
            internal bool m_OwnsLoadStatus = true;
            internal bool m_CloneAwaitingLoadRequest;
            internal bool m_PendingBackgroundHydrate;
            internal bool m_IsAsset;
            internal bool m_Stream;
            internal bool m_CreateStreamRequested;
            internal bool m_OwnsStartupMemory;
            internal int m_CompressionFormat;
            internal bool m_IsTracker;
            internal AudioSource m_StreamBufferOwner;
            internal AudioClip m_StreamBufferPrevious;
            internal AudioClip m_StreamBufferNext;
            internal bool m_StreamBufferMain;
            internal int m_StreamBufferToken;
            internal DownloadedForm m_Download;
            internal string m_ImportedFrom;
            internal SharedClipData m_SharedData;
        }
        readonly AudioClipState m_State = new AudioClipState();

        internal ulong m_Handle { get => m_State.m_Handle; set => m_State.m_Handle = value; }
        internal int m_Samples { get => m_State.m_Samples; set => m_State.m_Samples = value; }
        internal int m_Channels { get => m_State.m_Channels; set => m_State.m_Channels = value; }
        internal int m_Frequency { get => m_State.m_Frequency; set => m_State.m_Frequency = value; }
        internal AudioClipLoadType m_LoadType { get => m_State.m_LoadType; set => m_State.m_LoadType = value; }
        internal bool m_PreloadAudioData { get => m_State.m_PreloadAudioData; set => m_State.m_PreloadAudioData = value; }
        internal bool m_Ambisonic { get => m_State.m_Ambisonic; set => m_State.m_Ambisonic = value; }
        internal bool m_LoadInBackground { get => m_State.m_LoadInBackground; set => m_State.m_LoadInBackground = value; }
        sealed class ClipLoadStatus
        {
            internal AudioDataLoadState State = AudioDataLoadState.Unloaded;
            internal bool CountedAsLoaded;
            internal int Holders = 1;
        }
        ClipLoadStatus m_LoadStatus { get => m_State.m_LoadStatus; set => m_State.m_LoadStatus = value; }
        bool m_OwnsLoadStatus { get => m_State.m_OwnsLoadStatus; set => m_State.m_OwnsLoadStatus = value; }
        bool m_CloneAwaitingLoadRequest { get => m_State.m_CloneAwaitingLoadRequest; set => m_State.m_CloneAwaitingLoadRequest = value; }
        bool m_PendingBackgroundHydrate { get => m_State.m_PendingBackgroundHydrate; set => m_State.m_PendingBackgroundHydrate = value; }
        internal AudioDataLoadState m_LoadState { get => m_LoadStatus.State; set => SetLoadState(value); }

        void ReleaseLoadStatus()
        {
            var status = m_LoadStatus;
            if (status == null) return;
            if (System.Threading.Interlocked.Decrement(ref status.Holders) == 0 && status.CountedAsLoaded)
            {
                status.CountedAsLoaded = false;
                if (m_SharedData != null)
                    System.Threading.Interlocked.Decrement(ref m_SharedData.ActiveLoadedStatuses);
            }
        }

        void SetLoadState(AudioDataLoadState next)
        {
            var status = m_LoadStatus;
            status.State = next;
            var shared = m_SharedData;
            if (shared == null) return;
            bool wantsLoaded = next is AudioDataLoadState.Loaded or AudioDataLoadState.Loading;
            if (status.CountedAsLoaded != wantsLoaded)
            {
                status.CountedAsLoaded = wantsLoaded;
                if (wantsLoaded) System.Threading.Interlocked.Increment(ref shared.ActiveLoadedStatuses);
                else System.Threading.Interlocked.Decrement(ref shared.ActiveLoadedStatuses);
            }
        }

        internal void EnsureNativeSamplesLoaded()
        {
            if (m_Handle == 0 || !m_IsAsset || m_Samples <= 0) return;
            var shared = m_SharedData;
            if (shared != null && shared.NativeSamplesLoaded) return;
            if (AudioBackend.Current.LoadClipData(m_Handle) && shared != null)
                shared.NativeSamplesLoaded = true;
        }

        internal void TryUnloadNativeSamples()
        {
            if (m_Handle == 0 || !m_IsAsset) return;
            var shared = m_SharedData;
            if (shared == null || !shared.NativeSamplesLoaded) return;
            if (shared.ActiveLoadedStatuses > 0) return;
            if (AudioBackend.Current.UnloadClipData(m_Handle))
                shared.NativeSamplesLoaded = false;
        }
        /// <summary>Made from an asset file (UnloadAudioData works on those only).</summary>
        internal bool m_IsAsset { get => m_State.m_IsAsset; set => m_State.m_IsAsset = value; }
        internal bool m_Stream { get => m_State.m_Stream; set => m_State.m_Stream = value; }
        /// <summary>The creation option, independent of the callback playback strategy.</summary>
        internal bool m_CreateStreamRequested { get => m_State.m_CreateStreamRequested; set => m_State.m_CreateStreamRequested = value; }
        internal bool m_OwnsStartupMemory { get => m_State.m_OwnsStartupMemory; set => m_State.m_OwnsStartupMemory = value; }
        /// <summary><c>AudioCompressionFormat</c> of an asset's data.</summary>
        internal int m_CompressionFormat { get => m_State.m_CompressionFormat; set => m_State.m_CompressionFormat = value; }
        /// <summary>True when this clip came from a tracker module (.mod, .xm, .s3m, .it).</summary>
        internal bool m_IsTracker { get => m_State.m_IsTracker; set => m_State.m_IsTracker = value; }
        // One node per streamed clip; the latest voice owns its cached buffer.
        // Control-thread transfers and cleanup unlink in constant time.
        internal AudioSource m_StreamBufferOwner { get => m_State.m_StreamBufferOwner; set => m_State.m_StreamBufferOwner = value; }
        internal AudioClip m_StreamBufferPrevious { get => m_State.m_StreamBufferPrevious; set => m_State.m_StreamBufferPrevious = value; }
        internal AudioClip m_StreamBufferNext { get => m_State.m_StreamBufferNext; set => m_State.m_StreamBufferNext = value; }
        internal bool m_StreamBufferMain { get => m_State.m_StreamBufferMain; set => m_State.m_StreamBufferMain = value; }
        internal int m_StreamBufferToken { get => m_State.m_StreamBufferToken; set => m_State.m_StreamBufferToken = value; }

        static int s_NextStreamToken;
        static readonly Dictionary<int, AudioClip> s_StreamTokens = new Dictionary<int, AudioClip>();

        /// <summary>Mono and stereo Streaming assets shorter than 0.5 s keep decoded or
        /// compressed-in-memory storage instead of a stream buffer (Unity 6000.0.71f1,
        /// tests/projects/mixersuspend).</summary>
        internal bool IsShortNonStreamedAsset =>
            m_IsAsset && m_LoadType == AudioClipLoadType.Streaming
            && m_Channels > 0 && m_Channels < 3
            && m_Frequency > 0 && (long)m_Samples * 2 < m_Frequency;

        /// <summary>Compressed-in-memory assets with three or more non-PCM channels use a stream
        /// buffer (Unity 6000.0.71f1, tests/projects/mixersuspend).</summary>
        internal bool IsMultichannelCompressedStream =>
            m_IsAsset && m_LoadType == AudioClipLoadType.CompressedInMemory
            && m_Channels >= 3 && m_CompressionFormat != (int)AudioCompressionFormat.PCM;

        internal bool UsesAssetStreamBuffer =>
            m_IsAsset && ((m_LoadType == AudioClipLoadType.Streaming && !IsShortNonStreamedAsset)
                || IsMultichannelCompressedStream);

        /// <summary>Compressed assets not decompressed on load ignore negative AudioSource.pitch
        /// (Unity 6000.0.71f1, tests/projects/mixersuspend).</summary>
        internal bool DisallowsNegativePitch =>
            m_IsAsset && m_LoadType != AudioClipLoadType.DecompressOnLoad
            && m_CompressionFormat != (int)AudioCompressionFormat.PCM;

        internal bool TracksStreamBuffer => Compat.StreamingClipBufferLifetimeMeasured && UsesAssetStreamBuffer;

        internal static int AllocateStreamToken()
        {
            int token = unchecked(++s_NextStreamToken);
            if (token == 0) token = unchecked(++s_NextStreamToken);
            return token;
        }

        internal void ClaimStreamBuffer(AudioSource source, bool main, int token = 0)
        {
            if (!TracksStreamBuffer) return;
            DetachStreamBuffer();
            m_StreamBufferOwner = source; m_StreamBufferMain = main;
            m_StreamBufferToken = token;
            if (token != 0) s_StreamTokens[token] = this;
            m_StreamBufferNext = source.m_StreamBuffers;
            if (!ReferenceEquals(m_StreamBufferNext, null)) m_StreamBufferNext.m_StreamBufferPrevious = this;
            source.m_StreamBuffers = this;
        }

        internal void DetachStreamBuffer()
        {
            if (m_StreamBufferToken != 0)
            {
                s_StreamTokens.Remove(m_StreamBufferToken);
                m_StreamBufferToken = 0;
            }
            if (ReferenceEquals(m_StreamBufferOwner, null)) return;
            if (!ReferenceEquals(m_StreamBufferPrevious, null)) m_StreamBufferPrevious.m_StreamBufferNext = m_StreamBufferNext;
            else m_StreamBufferOwner.m_StreamBuffers = m_StreamBufferNext;
            if (!ReferenceEquals(m_StreamBufferNext, null)) m_StreamBufferNext.m_StreamBufferPrevious = m_StreamBufferPrevious;
            m_StreamBufferOwner = null; m_StreamBufferPrevious = null; m_StreamBufferNext = null;
        }

        internal void ReleaseStreamBuffer(bool deferNativeUnload = false)
        {
            DetachStreamBuffer();
            SetLoadState(AudioDataLoadState.Unloaded);
            if (deferNativeUnload) AudioSystem.QueueUnload(this);
            else TryUnloadNativeSamples();
        }

        internal static void ReleaseStreamBufferForToken(int token)
        {
            if (token != 0 && s_StreamTokens.TryGetValue(token, out var clip) && clip.m_StreamBufferToken == token)
                clip.ReleaseStreamBuffer(deferNativeUnload: true);
        }

        internal static void ResetStreamTokensForTests()
        {
            s_StreamTokens.Clear();
            s_NextStreamToken = 0;
        }

        event PCMReaderCallback m_PCMReaderCallback = null;
        event PCMSetPositionCallback m_PCMSetPositionCallback = null;

        /// <summary>Clips whose PCM callbacks the mixer calls, by handle.</summary>
        static readonly ConcurrentDictionary<ulong, AudioClip> s_WithCallbacks = new ConcurrentDictionary<ulong, AudioClip>();

        AudioClip() { }

        public float length => m_Frequency <= 0 ? 0f : !m_IsAsset && Compat.ScriptAudioClipDurationMeasured
            ? (long)m_Samples * 1000 / m_Frequency / 1000f
            : (float)((double)m_Samples / m_Frequency);

        public int samples => m_Samples;

        public int channels => m_Channels;

        public int frequency => m_Frequency;

        [Obsolete("Use AudioClip.loadState instead to get more detailed information about the loading process.")]
        public bool isReadyToPlay => loadState == AudioDataLoadState.Loaded;

        public AudioClipLoadType loadType => m_LoadType;

        internal bool UsesStreamingInput => m_Stream
            || m_Download == DownloadedForm.Streamed
            || (Compat.StreamingClipBufferLifetimeMeasured ? UsesAssetStreamBuffer : m_LoadType == AudioClipLoadType.Streaming);

        public bool preloadAudioData => m_PreloadAudioData;

        public bool ambisonic => m_Ambisonic;

        public bool loadInBackground => m_LoadInBackground;

        public AudioDataLoadState loadState => m_SharedData?.NeedsReload == true || m_CloneAwaitingLoadRequest
            ? AudioDataLoadState.Unloaded : m_LoadState;

        void InitializePreloadedData()
        {
            if (m_PreloadAudioData && (m_LoadType != AudioClipLoadType.Streaming || !Compat.StreamingClipBufferLifetimeMeasured))
                LoadAudioDataCore(hydrateNativeSamples: false);
        }

        public bool LoadAudioData() => LoadAudioDataCore(hydrateNativeSamples: true);

        bool LoadAudioDataCore(bool hydrateNativeSamples)
        {
            ThrowIfDestroyed();
            // A clip without data loads as nothing: an asset's empty clip, a download that did not decode.
            if (m_Handle == 0) return (m_IsAsset || m_Download != DownloadedForm.None) && m_Samples == 0;
            EnsureSharedData();
            m_CloneAwaitingLoadRequest = false;
            if (m_LoadState == AudioDataLoadState.Loaded || m_LoadState == AudioDataLoadState.Loading)
            {
                if (hydrateNativeSamples && m_LoadState == AudioDataLoadState.Loaded && !UsesStreamingInput)
                    EnsureNativeSamplesLoaded();
                else if (hydrateNativeSamples && m_LoadState == AudioDataLoadState.Loading && !UsesStreamingInput)
                    m_PendingBackgroundHydrate = true;
                return true;
            }
            // Retain the prior unloaded streaming state for unmeasured releases.
            if (m_IsAsset && m_LoadType == AudioClipLoadType.Streaming && !Compat.StreamingClipBufferLifetimeMeasured) return true;
            if (m_LoadInBackground)
            {
                if (m_IsTracker && Compat.TrackerAudioMeasured)
                {
                    Debug.LogWarning("At present background loading of tracked music files is not supported and will therefore block the system. Consider changing the load type of the AudioClip such that it is loaded when the scene is initialized.", this);
                    SetLoadState(AudioDataLoadState.Loaded);
                    if (hydrateNativeSamples && !UsesStreamingInput) EnsureNativeSamplesLoaded();
                }
                else
                {
                    // Loaded on the next audio update, as a background load completes a frame later.
                    m_PendingBackgroundHydrate = hydrateNativeSamples && !UsesStreamingInput;
                    SetLoadState(AudioDataLoadState.Loading);
                    AudioSystem.QueueLoad(this);
                }
            }
            else
            {
                SetLoadState(AudioDataLoadState.Loaded);
                if (hydrateNativeSamples && !UsesStreamingInput) EnsureNativeSamplesLoaded();
            }
            return true;
        }

        internal void CompleteBackgroundLoad()
        {
            if (m_LoadState != AudioDataLoadState.Loading) return;
            bool hydrate = m_PendingBackgroundHydrate;
            m_PendingBackgroundHydrate = false;
            SetLoadState(AudioDataLoadState.Loaded);
            if (hydrate) EnsureNativeSamplesLoaded();
        }

        public bool UnloadAudioData()
        {
            ThrowIfDestroyed();
            if (!m_IsAsset) return false;
            DetachStreamBuffer();
            m_PendingBackgroundHydrate = false;
            if (m_OwnsLoadStatus || m_SharedData == null || m_SharedData.References == 1 || m_LoadType == AudioClipLoadType.Streaming)
                SetLoadState(AudioDataLoadState.Unloaded);
            TryUnloadNativeSamples();
            return true;
        }

        /// <summary>Playing a clip loads its data, as Unity does.</summary>
        internal void EnsureLoaded()
        {
            EnsureLoadStateOnly();
            EnsureNativeSamplesLoaded();
        }

        void EnsureLoadStateOnly()
        {
            EnsureSharedData();
            m_CloneAwaitingLoadRequest = false;
            m_PendingBackgroundHydrate = false;
            if (m_LoadState == AudioDataLoadState.Unloaded || m_LoadState == AudioDataLoadState.Loading)
                SetLoadState(AudioDataLoadState.Loaded);
        }

        public bool GetData(Span<float> data, int offsetSamples)
        {
            if (!CheckChannels("GetData")) return false;
            return ReadData(data, offsetSamples);
        }

        public bool GetData(float[] data, int offsetSamples)
        {
            if (!CheckChannels("GetData")) return false;
            return ReadData(data.AsSpan(), offsetSamples);
        }

        public bool SetData(float[] data, int offsetSamples)
        {
            if (!CheckChannels("SetData")) return false;
            if (offsetSamples < 0 || offsetSamples >= samples)
                throw new ArgumentException("AudioClip.SetData failed; invalid offsetSamples");
            if (data == null || data.Length == 0)
                throw new ArgumentException("AudioClip.SetData failed; invalid data");
            return WriteData(data.AsSpan(), offsetSamples);
        }

        public bool SetData(ReadOnlySpan<float> data, int offsetSamples)
        {
            if (!CheckChannels("SetData")) return false;
            if (offsetSamples < 0 || offsetSamples >= samples)
                throw new ArgumentException("AudioClip.SetData failed; invalid offsetSamples");
            if (data.Length == 0)
                throw new ArgumentException("AudioClip.SetData failed; invalid data");
            return WriteData(data, offsetSamples);
        }

        bool CheckChannels(string api)
        {
            ThrowIfDestroyed();
            if (m_Channels > 0) return true;
            Debug.Log("AudioClip." + api + " failed; AudioClip " + m_Name + " contains no data");
            return false;
        }

        bool ReadData(Span<float> data, int offsetSamples)
        {
            ThrowIfDestroyed();
            if (m_Handle == 0) return false;
            if (Compat.AssetCloneResourcesMeasured) EnsureLoadStateOnly();
            else EnsureSharedData();
            if (UsesStreamingInput)
            {
                Debug.LogError($"Can't get data from streamed samples for audio clip \"{m_Name}\". If you created the audio clip with AudioClip.Create, set the 'stream' argument to false, so you can access the data with 'AudioClip.GetData'. For a disk-based audio clip, change the load type to 'DecompressOnLoad', so you can access the data with 'AudioClip.GetData'.", this);
                return false;
            }
            // Tracker clips with CompressedInMemory (regardless of compressionFormat) or downloaded
            // with compressed = true reject GetData without the "compressed samples" message
            // (matches the Unity 6000.0.71f1 Editor, tests/projects/audiotracker).
            if (m_IsTracker && Compat.TrackerAudioMeasured
                && ((m_IsAsset && m_LoadType == AudioClipLoadType.CompressedInMemory)
                    || m_Download == DownloadedForm.Compressed))
            {
                string detail = m_Download == DownloadedForm.Compressed
                    ? "downloaded with compression enabled"
                    : "with load type CompressedInMemory";
                Debug.LogError($"Cannot get data on tracker clip \"{DataName}\" ({detail}).", this);
                return false;
            }
            // Compressed data stays compressed in memory: only PCM reads back.
            bool compressedAsset = m_IsAsset
                && (m_LoadType == AudioClipLoadType.CompressedInMemory
                    || (Compat.StreamingClipBufferLifetimeMeasured && IsShortNonStreamedAsset))
                && m_CompressionFormat != (int)AudioCompressionFormat.PCM;
            if (compressedAsset || m_Download == DownloadedForm.Compressed)
            {
                Debug.LogError($"Cannot get data on compressed samples for audio clip \"{DataName}\". Changing the load type to DecompressOnLoad on the audio clip will fix this.", this);
                return false;
            }
            EnsureNativeSamplesLoaded();
            if (offsetSamples < 0) offsetSamples = 0;
            return AudioBackend.Current.ClipData(m_Handle, offsetSamples, data, write: false);
        }

        bool WriteData(ReadOnlySpan<float> data, int offsetSamples)
        {
            ThrowIfDestroyed();
            if (m_Handle == 0) return false;
            if (Compat.AssetCloneResourcesMeasured) EnsureLoadStateOnly();
            else EnsureSharedData();
            if (UsesStreamingInput)
            {
                Debug.LogError($"Cannot set data on streamed samples for audio clip \"{m_Name}\". If the AudioClip was created via AudioClip.Create and no PCM read callback was provided, the 'stream' argument must be false. For a disk-based AudioClip changing the load type to DecompressOnLoad on the AudioClip will allow modification of the data.", this);
                return false;
            }
            if (m_IsTracker && m_IsAsset && m_LoadType == AudioClipLoadType.CompressedInMemory && Compat.TrackerAudioMeasured)
            {
                Debug.LogError($"Cannot set data on shared sample for audio clip \"{DataName}\"", this);
                return false;
            }
            bool compressedAsset = m_IsAsset
                && (m_LoadType == AudioClipLoadType.CompressedInMemory
                    || (Compat.StreamingClipBufferLifetimeMeasured && IsShortNonStreamedAsset))
                && m_CompressionFormat != (int)AudioCompressionFormat.PCM;
            if (compressedAsset || m_Download == DownloadedForm.Compressed)
            {
                Debug.LogError($"Cannot set data on compressed samples for audio clip \"{DataName}\". Changing the load type to DecompressOnLoad on the audio clip will fix this.", this);
                return false;
            }
            EnsureNativeSamplesLoaded();
            return AudioBackend.Current.ClipData(m_Handle, offsetSamples, MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(data), data.Length), write: true);
        }

        [Obsolete("The _3D argument of AudioClip is deprecated. Use the spatialBlend property of AudioSource instead to morph between 2D and 3D playback.")]
        public static AudioClip Create(string name, int lengthSamples, int channels, int frequency, bool _3D, bool stream) =>
            Create(name, lengthSamples, channels, frequency, stream);

        [Obsolete("The _3D argument of AudioClip is deprecated. Use the spatialBlend property of AudioSource instead to morph between 2D and 3D playback.")]
        public static AudioClip Create(string name, int lengthSamples, int channels, int frequency, bool _3D, bool stream, PCMReaderCallback pcmreadercallback) =>
            Create(name, lengthSamples, channels, frequency, stream, pcmreadercallback, null);

        [Obsolete("The _3D argument of AudioClip is deprecated. Use the spatialBlend property of AudioSource instead to morph between 2D and 3D playback.")]
        public static AudioClip Create(string name, int lengthSamples, int channels, int frequency, bool _3D, bool stream, PCMReaderCallback pcmreadercallback, PCMSetPositionCallback pcmsetpositioncallback) =>
            Create(name, lengthSamples, channels, frequency, stream, pcmreadercallback, pcmsetpositioncallback);

        public static AudioClip Create(string name, int lengthSamples, int channels, int frequency, bool stream) =>
            Create(name, lengthSamples, channels, frequency, stream, null, null);

        public static AudioClip Create(string name, int lengthSamples, int channels, int frequency, bool stream, PCMReaderCallback pcmreadercallback) =>
            Create(name, lengthSamples, channels, frequency, stream, pcmreadercallback, null);

        public static AudioClip Create(string name, int lengthSamples, int channels, int frequency, bool stream, PCMReaderCallback pcmreadercallback, PCMSetPositionCallback pcmsetpositioncallback)
        {
            if (name == null) throw new NullReferenceException();
            if (lengthSamples <= 0) throw new ArgumentException("Length of created clip must be larger than 0");
            if (channels <= 0) throw new ArgumentException("Number of channels in created clip must be greater than 0");
            if (frequency <= 0) throw new ArgumentException("Frequency in created clip must be greater than 0");
            var clip = new AudioClip();
            if (pcmreadercallback != null) clip.m_PCMReaderCallback += pcmreadercallback;
            if (pcmsetpositioncallback != null) clip.m_PCMSetPositionCallback += pcmsetpositioncallback;
            clip.CreateUserClip(name, lengthSamples, channels, frequency, stream);
            return clip;
        }

        void CreateUserClip(string name, int lengthSamples, int channels, int frequency, bool stream)
        {
            m_Name = name;
            m_Samples = lengthSamples;
            m_Channels = channels;
            m_Frequency = frequency;
            m_CreateStreamRequested = stream;
            m_Stream = stream && m_PCMReaderCallback != null;
            m_LoadType = AudioClipLoadType.DecompressOnLoad;
            m_LoadState = AudioDataLoadState.Loaded;
            m_Handle = AudioBackend.NextHandle();
            var backend = AudioBackend.Current;
            m_SharedData = new SharedClipData(backend, m_Handle);
            backend.CreateClip(m_Handle, lengthSamples, channels, frequency, m_Stream);
            m_OwnsStartupMemory = backend.ConsumeUserClipStartup() && !backend.ProjectSettings.DisableAudio;
            if (m_Stream)
            {
                s_WithCallbacks[m_Handle] = this;
            }
            else if (m_PCMReaderCallback != null)
            {
                // A non-streamed clip reads its whole data once, at creation.
                InvokePCMSetPosition(0);
                var data = new float[lengthSamples * channels];
                InvokePCMReader(data);
                AudioBackend.Current.ClipData(m_Handle, 0, data, write: true);
            }
        }

        internal void InvokePCMReader(float[] data) => m_PCMReaderCallback?.Invoke(data);

        /// <summary>Creates the mono AudioClip backed by an active <see cref="Microphone"/> recording
        /// handle that the backend already registered.</summary>
        internal static AudioClip CreateMicrophoneClip(ulong handle, int lengthSamples, int channels, int frequency)
        {
            var clip = new AudioClip
            {
                m_Name = "Microphone",
                m_Samples = lengthSamples,
                m_Channels = channels,
                m_Frequency = frequency,
                m_LoadType = AudioClipLoadType.DecompressOnLoad,
                m_LoadState = AudioDataLoadState.Loaded,
                m_Handle = handle,
            };
            clip.m_SharedData = new SharedClipData(AudioBackend.Current, handle);
            return clip;
        }

        internal void InvokePCMSetPosition(int position) => m_PCMSetPositionCallback?.Invoke(position);

        internal static AudioClip WithCallbacks(ulong handle) => s_WithCallbacks.TryGetValue(handle, out var clip) ? clip : null;

        /// <summary>How a downloaded clip keeps its data (<see cref="UnityEngine.Networking.DownloadHandlerAudioClip"/>):
        /// its samples read back as the clip's load type would let them, which stays DecompressOnLoad.</summary>
        internal enum DownloadedForm { None, Decompressed, Compressed, Streamed }

        internal DownloadedForm m_Download { get => m_State.m_Download; set => m_State.m_Download = value; }

        internal static void LogStreamedTrackerDownloadError() =>
            Debug.LogError("Tracker files (XM/IT/MOD/S3M) cannot be streamed in realtime but must be fully downloaded before they can play.");

        /// <summary>A downloaded clip, nameless: the file decoded as <paramref name="type"/>, or,
        /// <paramref name="headerOnly"/>, a clip of the length a partial file announces with no
        /// samples yet, to be filled by <see cref="FillDownload"/>. A compressed clip stays so for
        /// the codings played compressed (MP3 and ADPCM), the others are decoded. A file that does
        /// not decode gives a clip without data (no channels, samples or frequency) and logs the
        /// Editor's error; one of a type Unbound does not decode logs that instead.</summary>
        internal static AudioClip FromDownload(ReadOnlySpan<byte> data, AudioType type, DownloadedForm form, bool headerOnly)
        {
            if (form == DownloadedForm.Streamed && Compat.TrackerAudioMeasured
                && type is AudioType.MOD or AudioType.XM or AudioType.S3M or AudioType.IT)
            {
                LogStreamedTrackerDownloadError();
                return null;
            }
            var clip = new AudioClip { m_Name = "", m_LoadType = AudioClipLoadType.DecompressOnLoad, m_LoadState = AudioDataLoadState.Loaded, m_Download = form };
            clip.m_Handle = AudioBackend.NextHandle();
            clip.m_SharedData = new SharedClipData(AudioBackend.Current, clip.m_Handle);
            if (!AudioBackend.Current.DecodeClip(clip.m_Handle, data, (int)type, headerOnly, out var info))
            {
                clip.m_SharedData = null;
                clip.m_Handle = 0;
                if (headerOnly) return clip;
                if (type is AudioType.UNKNOWN or AudioType.AIFF or AudioType.MPEG or AudioType.OGGVORBIS or AudioType.WAV
                    or AudioType.MOD or AudioType.XM or AudioType.S3M or AudioType.IT)
                    Debug.LogError("Error: Cannot create FMOD::Sound instance for clip \"\" (FMOD error: Unsupported file or audio format. )");
                else
                    Debug.LogError($"Unbound: downloaded audio of AudioType.{type} is not supported; the clip has no data");
                return clip;
            }
            if (form == DownloadedForm.Streamed && info.IsTracker != 0 && Compat.TrackerAudioMeasured)
            {
                AudioBackend.Current.ReleaseClip(clip.m_Handle);
                clip.m_SharedData = null;
                clip.m_Handle = 0;
                LogStreamedTrackerDownloadError();
                return null;
            }
            // Until its file is complete a clip made from a header is silence of that length; a
            // voice already playing it reads the samples once they replace the silence.
            clip.m_IsTracker = info.IsTracker != 0;
            if (headerOnly) AudioBackend.Current.CreateClip(clip.m_Handle, info.Frames, info.Channels, info.Frequency, false);
            else if (form == DownloadedForm.Compressed && !(clip.m_IsTracker && Compat.TrackerAudioMeasured) && info.CompressionFormat is not ((int)AudioCompressionFormat.MP3 or (int)AudioCompressionFormat.ADPCM))
                clip.m_Download = DownloadedForm.Decompressed;
            clip.m_Samples = info.Frames;
            clip.m_Channels = info.Channels;
            clip.m_Frequency = info.Frequency;
            return clip;
        }

        /// <summary>Decodes the whole file into a clip made from its header; the clip takes the
        /// decoded format and length.</summary>
        internal void FillDownload(ReadOnlySpan<byte> data, AudioType type)
        {
            if (m_Handle == 0) return;
            if (!AudioBackend.Current.DecodeClip(m_Handle, data, (int)type, false, out var info))
            {
                Debug.LogError("Error: Cannot create FMOD::Sound instance for clip \"\" (FMOD error: Unsupported file or audio format. )");
                return;
            }
            m_Samples = info.Frames;
            m_Channels = info.Channels;
            m_Frequency = info.Frequency;
            m_IsTracker = info.IsTracker != 0;
        }

        /// <summary>The clip of an imported audio asset.</summary>
        internal static AudioClip FromImport(string guid, string name)
        {
            AudioClip clip;
            using (ObjectRegistry.AsAssets())
                clip = new AudioClip { m_Name = name, IsPersistentAsset = true, m_IsAsset = true, m_ImportedFrom = guid };
            clip.m_Handle = AudioBackend.NextHandle();
            clip.m_SharedData = new SharedClipData(AudioBackend.Current, clip.m_Handle, guid);
            if (!AudioBackend.Current.ImportClip(clip.m_Handle, guid, out var info))
            {
                clip.m_Handle = 0;
                clip.m_LoadState = AudioDataLoadState.Failed;
                throw new InvalidOperationException("the audio clip could not be imported (see the error above)");
            }
            clip.ApplyImport(info);
            return clip;
        }

        /// <summary>The audio file an imported clip comes from (null for other clips).</summary>
        string m_ImportedFrom { get => m_State.m_ImportedFrom; set => m_State.m_ImportedFrom = value; }

        /// <summary>The properties an import gives; its data loads now when it preloads.</summary>
        void ApplyImport(in AudioClipInfo info)
        {
            m_Samples = info.Frames;
            m_Channels = info.Channels;
            m_Frequency = info.Frequency;
            m_LoadType = (AudioClipLoadType)info.LoadType;
            m_PreloadAudioData = info.Preload != 0;
            m_LoadInBackground = info.LoadInBackground != 0;
            m_Ambisonic = info.Ambisonic != 0;
            m_CompressionFormat = info.CompressionFormat;
            m_IsTracker = info.IsTracker != 0;
            InitializePreloadedData();
        }

        /// <summary>
        /// Resources.UnloadAsset of an imported clip (UnloadUnusedAssets keeps clips: it cannot load
        /// one back lazily): the file is imported
        /// again into the same mixer handle, so SetData's changes are gone and sources that hold
        /// the clip play the saved samples. Its load state starts over as after loading
        /// (preloaded or unloaded); that, and keeping the one object, are unmeasured for clips
        /// (materials are measured, tests/projects/droppedparams unload.material). False, with
        /// nothing changed, for a clip no audio file made or one that cannot be imported again.
        /// </summary>
        internal bool ReloadImported()
        {
            return ReloadData(m_ImportedFrom, restoreProperties: true);
        }

        bool ReloadData(string key, bool restoreProperties)
        {
            if (key == null || m_Handle == 0) return false;
            if (!AudioBackend.Current.ImportClip(m_Handle, key, out var info)) return false;
            m_SharedData.NeedsReload = false;
            m_SharedData.NativeSamplesLoaded = false;
            SetLoadState(AudioDataLoadState.Unloaded);
            if (restoreProperties) ApplyImport(info);
            return true;
        }

        internal void OnAudioReset(ulong epoch)
        {
            DetachStreamBuffer();
            if (m_Handle == 0 || (m_SharedData == null || m_SharedData.Backend != AudioBackend.Current)) return;
            if (m_SharedData.Import != null)
            {
                // Reset starts each object's new load request independently of its earlier
                // loaded-resource status. The decoded resource is still shared.
                ReleaseLoadStatus();
                m_LoadStatus = new ClipLoadStatus();
                m_OwnsLoadStatus = true;
                m_CloneAwaitingLoadRequest = false;
                m_PendingBackgroundHydrate = false;
                if (m_SharedData.ResetEpoch != epoch && !ReloadData(m_SharedData.Import, restoreProperties: false))
                {
                    Debug.LogError($"Unbound: AudioSettings.Reset could not reload AudioClip '{m_Name}'.", this);
                    return;
                }
                m_SharedData.ResetEpoch = epoch;
                SetLoadState(AudioDataLoadState.Unloaded);
                return;
            }
            // The object and frequency remain, but the generated sound has no frames or
            // channels. GetData/SetData leave the caller's data untouched and return false.
            OnEngineDestroy();
            m_Samples = 0;
            m_Channels = 0;
        }

        /// <summary>A player clip (an AssetBundle's): its properties, and its FSB5 bank, in the
        /// bundle's stream file, decoded natively.</summary>
        /// <summary>Marks a bundle clip's key as ambisonic for the native importer.</summary>
        internal const string AmbisonicKeySuffix = "#ambisonic";

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_IsAsset = true;
            m_LoadType = (AudioClipLoadType)body.Int("m_LoadType");
            m_Channels = body.Int("m_Channels");
            m_Frequency = body.Int("m_Frequency");
            m_Samples = (int)Math.Round(body.Float("m_Length") * (double)m_Frequency);
            m_PreloadAudioData = body.Bool("m_PreloadAudioData");
            m_LoadInBackground = body.Bool("m_LoadInBackground");
            m_Ambisonic = body.Bool("m_Ambisonic");
            m_CompressionFormat = body.Int("m_CompressionFormat");
            var resource = body.Get("m_Resource");
            var stream = resource?.Str("m_Source") ?? "";
            ulong bundle = resolver is LoadedFile file ? BundleFiles.NativeId(file.Guid) : 0;
            if (bundle == 0 || stream.Length == 0)
            {
                Debug.LogError($"Unbound: audio clip '{m_Name}' has no audio data Unbound can read (only AssetBundles' clips keep theirs in the clip).", this);
                return;
            }
            var key = $"bundle:{bundle}/{stream.Substring(stream.LastIndexOf('/') + 1)}:{resource.Long("m_Offset")}:{resource.Long("m_Size")}:{body.Int("m_SubsoundIndex")}";
            // The mixer decodes an ambisonic clip through the selected ambisonic decoder.
            if (m_Ambisonic) key += AmbisonicKeySuffix;
            m_ImportedFrom = key;
            m_Handle = AudioBackend.NextHandle();
            m_SharedData = new SharedClipData(AudioBackend.Current, m_Handle, key);
            if (!AudioBackend.Current.ImportClip(m_Handle, key, out var info))
            {
                m_Handle = 0;
                m_LoadState = AudioDataLoadState.Failed;
                Debug.LogError($"Unbound: the audio of clip '{m_Name}' could not be read (see the error above).", this);
                return;
            }
            m_Samples = info.Frames;
            InitializePreloadedData();
        }

        internal override void OnEngineDestroy()
        {
            DetachStreamBuffer();
            if (m_Handle == 0) return;
            s_WithCallbacks.TryRemove(m_Handle, out _);
            if (m_SharedData != null)
            {
                ReleaseLoadStatus();
                if (IsPersistentAsset) m_SharedData.NeedsReload = true;
                if (System.Threading.Interlocked.Decrement(ref m_SharedData.References) == 0)
                    m_SharedData.Backend.ReleaseClip(m_SharedData.Handle);
            }
            m_Handle = 0;
            m_SharedData = null;
        }

        internal override Action CreateDetachedNativeReleaser()
        {
            ulong handle = m_Handle;
            var shared = m_SharedData;
            bool isPersistent = IsPersistentAsset;
            if (handle == 0 && shared == null) return null;
            return () =>
            {
                if (handle != 0) s_WithCallbacks.TryRemove(handle, out _);
                if (shared != null)
                {
                    if (isPersistent) shared.NeedsReload = true;
                    if (System.Threading.Interlocked.Decrement(ref shared.References) == 0)
                        shared.Backend.ReleaseClip(shared.Handle);
                }
            };
        }
    }
}

namespace Unbound.Runtime
{
    using UnityEngine;

    /// <summary>The objects of an imported audio file: its AudioClip.</summary>
    internal static class AudioClipImporter
    {
        internal const long AudioClipFileId = 8300000;

        internal static LoadedFile Import(AssetDatabaseRuntime.AssetInfo info)
        {
            EditorHooks.Current.EnsureAssetPreprocessed(info.Path, "audio", info.Guid);
            var clip = AudioClip.FromImport(info.Guid, System.IO.Path.GetFileNameWithoutExtension(info.Path));
            EditorHooks.Current.PostprocessAudio(info.Path, clip);
            var file = new LoadedFile { MainObject = clip };
            file.Objects[AudioClipFileId] = clip;
            return file;
        }
    }
}
