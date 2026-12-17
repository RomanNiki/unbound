using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine.Video
{
    public enum Video3DLayout { No3D = 0, SideBySide3D = 1, OverUnder3D = 2 }
    public enum VideoAspectRatio { NoScaling = 0, FitVertically = 1, FitHorizontally = 2, FitInside = 3, FitOutside = 4, Stretch = 5 }
    public enum VideoAudioOutputMode { None = 0, AudioSource = 1, Direct = 2, APIOnly = 3 }
    public enum VideoRenderMode { CameraFarPlane = 0, CameraNearPlane = 1, RenderTexture = 2, MaterialOverride = 3, APIOnly = 4 }
    public enum VideoSource { VideoClip = 0, Url = 1 }
    public enum VideoTimeReference { Freerun = 0, InternalTime = 1, ExternalTime = 2 }
    [global::System.@ObsoleteAttribute("VideoTimeSource is deprecated. Use TimeUpdateMode instead. (UnityUpgradable) -> VideoTimeUpdateMode")] public enum VideoTimeSource { [global::System.@ObsoleteAttribute("AudioDSPTimeSource is deprecated. Use D\u0053PTime instead. (UnityUpgradable) -> D\u0053PTime")] AudioDSPTimeSource = 0, [global::System.@ObsoleteAttribute("GameTimeSource is deprecated. Use GameTime instead. (UnityUpgradable) -> GameTime")] GameTimeSource = 1 }
    public enum VideoTimeUpdateMode { DSPTime = 0, GameTime = 1, UnscaledGameTime = 2 }

    /// <summary>A video file of the project (a VideoClipImporter's asset): its properties come from
    /// ffprobe (audio tracks: their count, and per track its channels, sample rate and language), its
    /// sRGB flag from the importer's settings in the .meta; the VideoPlayer decodes it through
    /// ffmpeg.</summary>
    [ClassId(329)]
    public sealed partial class VideoClip : Object
    {
        internal string m_File = "";
        internal string m_OriginalPath = "";
        internal ulong m_FrameCount;
        internal double m_FrameRate;
        internal double m_Length;
        internal uint m_Width, m_Height;
        internal uint m_AspectNumerator = 1, m_AspectDenominator = 1;
        internal ushort m_AudioTracks;
        /// <summary>The stream has an alpha channel (VP8/VP9 WebM, measured: tests/projects/videoalpha),
        /// and its codec's name as ffprobe gives it.</summary>
        internal bool m_Alpha;
        internal string m_Codec = "";
        /// <summary>Each audio track's format, in the file's stream order; null when the host did not
        /// report it.</summary>
        internal AudioTrack[] m_AudioTrackInfo;
        /// <summary>VideoClipImporter.sRGBClip, copied into the clip on import.</summary>
        internal bool m_sRGB = true;

        /// <summary>An audio track's channel count, sample rate (Hz) and language tag ("" without one).</summary>
        internal readonly struct AudioTrack
        {
            internal readonly ushort Channels;
            internal readonly uint SampleRate;
            internal readonly string Language;

            internal AudioTrack(ushort channels, uint sampleRate, string language)
            {
                Channels = channels;
                SampleRate = sampleRate;
                Language = language ?? "";
            }
        }

        /// <summary>Stand-ins for the host in tests: its calls (method, request: answer) and the
        /// importer section of a guid's .meta.</summary>
        internal static Func<string, string, string> s_CallForTests;
        internal static Func<string, YNode> s_ImporterForTests;

        internal static string Call(string method, string request) =>
            s_CallForTests != null ? s_CallForTests(method, request) : Native.Call(method, request);

        VideoClip() { }

        public string originalPath => m_OriginalPath;
        public ulong frameCount => m_FrameCount;
        public double frameRate => m_FrameRate;
        public double length => m_Length;
        public uint width => m_Width;
        public uint height => m_Height;
        public uint pixelAspectRatioNumerator => m_AspectNumerator;
        public uint pixelAspectRatioDenominator => m_AspectDenominator;
        /// <summary>The importer's sRGB setting ("copied into the VideoClip.sRGB value of the
        /// resulting clip"). Pictures are still converted as sRGB: a clip without it warns when
        /// played.</summary>
        public bool sRGB => m_sRGB;
        public ushort audioTrackCount => m_AudioTracks;

        public ushort GetAudioChannelCount(ushort audioTrackIdx) =>
            TryTrack(m_AudioTrackInfo, m_AudioTracks, audioTrackIdx, "VideoClip.GetAudioChannelCount", out var track) ? track.Channels : (ushort)0;
        public uint GetAudioSampleRate(ushort audioTrackIdx) =>
            TryTrack(m_AudioTrackInfo, m_AudioTracks, audioTrackIdx, "VideoClip.GetAudioSampleRate", out var track) ? track.SampleRate : 0u;
        /// <summary>The track's language tag as the file has it; "" for a track without one (as
        /// documented).</summary>
        public string GetAudioLanguage(ushort audioTrackIdx) =>
            TryTrack(m_AudioTrackInfo, m_AudioTracks, audioTrackIdx, "VideoClip.GetAudioLanguage", out var track) ? track.Language : "";

        /// <summary>Track <paramref name="index"/> of <paramref name="count"/>. An index past the
        /// tracks answers 0 or "" without an error: Unity's documentation does not say what it does
        /// (Unbound's choice, unmeasured). A track whose format the host did not report says so
        /// once.</summary>
        internal static bool TryTrack(AudioTrack[] info, ushort count, ushort index, string member, out AudioTrack track)
        {
            track = default;
            if (index >= count) return false;
            if (info == null || index >= info.Length)
            {
                Stubs.Ignored(member, "is not known: the video host did not report the audio track's format");
                return false;
            }
            track = info[index];
            return true;
        }

        /// <summary>A clip of a file, its properties probed; an imported asset's (with its
        /// <paramref name="guid"/>) also reads its importer settings.</summary>
        internal static VideoClip Probe(string file, string assetPath, string guid = null) =>
            FromProbe(JsonDocument.Parse(Call("video-probe", JsonSerializer.Serialize(new { path = file }))).RootElement, file, assetPath, guid);

        /// <summary>A clip from the host's probe of a file (its properties as ffprobe reads them).</summary>
        internal static VideoClip FromProbe(JsonElement root, string file, string assetPath, string guid = null)
        {
            VideoClip clip;
            using (ObjectRegistry.AsAssets())
                clip = new VideoClip { IsPersistentAsset = true };
            clip.m_File = file;
            clip.m_OriginalPath = assetPath ?? file;
            clip.m_Name = System.IO.Path.GetFileNameWithoutExtension(assetPath ?? file);
            clip.m_Width = root.GetProperty("width").GetUInt32();
            clip.m_Height = root.GetProperty("height").GetUInt32();
            clip.m_FrameRate = root.GetProperty("frameRate").GetDouble();
            clip.m_FrameCount = root.GetProperty("frameCount").GetUInt64();
            clip.m_Length = root.GetProperty("length").GetDouble();
            if (clip.m_FrameCount > 0 && clip.m_FrameRate > 0) clip.m_Length = clip.m_FrameCount / clip.m_FrameRate;
            clip.m_AudioTracks = (ushort)root.GetProperty("audioTracks").GetInt32();
            clip.m_AspectNumerator = root.GetProperty("aspectNumerator").GetUInt32();
            clip.m_AspectDenominator = root.GetProperty("aspectDenominator").GetUInt32();
            clip.m_AudioTrackInfo = ReadAudioTracks(root);
            bool tagAlpha = root.TryGetProperty("alpha", out var alpha) && alpha.ValueKind == JsonValueKind.True;
            bool pixelAlpha = root.TryGetProperty("pixelAlpha", out var pa) && pa.ValueKind == JsonValueKind.True;
            clip.m_Alpha = tagAlpha || pixelAlpha;
            clip.m_Codec = root.TryGetProperty("codec", out var codec) ? codec.GetString() ?? "" : "";
            if (guid != null)
            {
                var importer = ImporterSettings(guid, assetPath ?? file);
                clip.m_sRGB = ReadSRGB(importer, assetPath ?? file);
                if (clip.m_Alpha) clip.m_Alpha = KeepsAlpha(importer, assetPath ?? file);
            }
            return clip;
        }

        /// <summary>The probe's per-track formats, in stream order; null from a host without them.</summary>
        static AudioTrack[] ReadAudioTracks(JsonElement root)
        {
            if (!root.TryGetProperty("audioTrackInfo", out var list) || list.ValueKind != JsonValueKind.Array) return null;
            var tracks = new AudioTrack[list.GetArrayLength()];
            int i = 0;
            foreach (var t in list.EnumerateArray())
            {
                tracks[i++] = new AudioTrack(
                    (ushort)Math.Min(t.GetProperty("channels").GetUInt64(), ushort.MaxValue),
                    (uint)Math.Min(t.GetProperty("sampleRate").GetUInt64(), uint.MaxValue),
                    t.GetProperty("language").GetString());
            }
            return tracks;
        }

        /// <summary>The VideoClipImporter section of the asset's .meta; null without one.</summary>
        static YNode ImporterSettings(string guid, string asset)
        {
            if (s_ImporterForTests != null) return s_ImporterForTests(guid);
            try
            {
                var docs = Native.LoadDocuments("meta:" + guid);
                return docs.Count > 0 && docs[0].TypeName == "VideoClipImporter" ? docs[0].Body : null;
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: the import settings of {asset} could not be read ({e.Message}); VideoClip.sRGB reports the importer's default (true)");
                return null;
            }
        }

        /// <summary>Whether a VP8 source's alpha survives its import: transcoding drops it unless Keep
        /// Alpha (encodeAlpha) is on (the Manual's Video Clip Importer: "Keep Alpha: Preserve the
        /// alpha channel and encode it during transcoding"; unmeasured). The default target entry
        /// (platform -2) decides; another platform's transcoding override and a clip transcoded with
        /// Keep Alpha (which Unity packs into the colour stream) keep the source's alpha, said once:
        /// both unmeasured.</summary>
        internal static bool KeepsAlpha(YNode importer, string asset)
        {
            if (importer == null) return true;
            var (defaultTranscodes, overrideTranscodes, overrideEntries) = Transcoding(importer.Get("targetSettings"));
            if (!defaultTranscodes)
            {
                if (overrideTranscodes)
                    Stubs.Ignored("UnityEngine.Video.VideoClip platform transcoding override", $"the source's alpha is drawn; a platform's own transcoding of {asset} is not applied (unmeasured)");
                return true;
            }
            if (overrideEntries)
                Stubs.Ignored("UnityEngine.Video.VideoClip platform transcoding override", $"the default entry's transcoding decides {asset}'s alpha; a platform's own entry is not applied (unmeasured)");
            if (importer.Int("encodeAlpha") == 0) return false;
            Stubs.Ignored("UnityEngine.Video.VideoClip transcoded with Keep Alpha", $"the source's alpha is drawn as decoded (Unity packs it into the colour stream of {asset}; unmeasured)");
            return true;
        }

        /// <summary>Whether an importer's target settings transcode for the default entry (platform
        /// key -2) and for any other platform, and whether any other platform has an entry (a list
        /// of first/second pairs, or a map).</summary>
        static (bool Default, bool Override, bool Overrides) Transcoding(YNode targets)
        {
            bool byDefault = false, byOverride = false, overrides = false;
            void Entry(string platform, YNode settings)
            {
                if (settings == null || settings.Kind != YKind.Map) return;
                if (platform != "-2") overrides = true;
                if (settings.Int("enableTranscoding") == 0) return;
                if (platform == "-2") byDefault = true;
                else byOverride = true;
            }
            if (targets?.Kind == YKind.Seq)
                foreach (var item in targets.Items) Entry(item.Str("first"), item.Get("second"));
            else if (targets?.Kind == YKind.Map)
                for (int i = 0; i < targets.Keys.Length; i++) Entry(targets.Keys[i], targets.Values[i]);
            return (byDefault, byOverride, overrides);
        }

        /// <summary>
        /// VideoClipImporter.sRGBClip from the importer's settings: the .meta key <c>colorSpace</c>.
        /// 0 is sRGB on: the Editor saved 0 for a clip imported with default settings
        /// (tests/projects/video/Assets/Video/clip.webm.meta), and the Manual says sRGB is on by
        /// default. 1 is sRGB off: the setting's other value (Unbound's choice, unmeasured). No key
        /// is the default (on); any other value warns and counts as the default.
        /// </summary>
        internal static bool ReadSRGB(YNode importer, string asset)
        {
            if (importer == null || !importer.TryGet("colorSpace", out var node) || node.IsNull) return true;
            switch (node.AsLong(-1))
            {
                case 0: return true;
                case 1: return false;
                default:
                    Debug.LogWarning($"Unbound: the VideoClipImporter colorSpace '{node.AsString()}' of {asset} is not understood; VideoClip.sRGB reports the importer's default (true)");
                    return true;
            }
        }
    }

    /// <summary>
    /// Plays a VideoClip (or a file URL): decoded frame by frame through ffmpeg into its texture,
    /// shown in a RenderTexture, a renderer's material property or nowhere (API only). Measured
    /// against the Editor (tests/projects/video): Prepare loads the clip (prepareCompleted), Pause
    /// shows frame 0, a paused player seeks frame by frame (frameReady, seekCompleted; asking for the
    /// frame it shows does nothing; stepping past the end does nothing), Play advances with the game
    /// time from where it is (started) to the end (loopPointReached), where it stops on the last frame.
    /// </summary>
    [ClassId(328)]
    [RequireComponent(typeof(Transform))]
    public sealed partial class VideoPlayer : Behaviour
    {
        VideoSource m_Source;
        string m_Url = "";
        VideoClip m_Clip;
        VideoRenderMode m_RenderMode = Compat.DefaultConstructorStateMeasured ? VideoRenderMode.RenderTexture : VideoRenderMode.CameraFarPlane;
        Camera m_TargetCamera;
        RenderTexture m_TargetTexture;
        Renderer m_TargetMaterialRenderer;
        string m_TargetMaterialProperty = Compat.DefaultConstructorStateMeasured ? "" : "_MainTex";
        VideoAspectRatio m_AspectRatio = VideoAspectRatio.FitHorizontally;
        float m_TargetCameraAlpha = 1f;
        Video3DLayout m_TargetCamera3DLayout;
        bool m_WaitForFirstFrame = true, m_PlayOnAwake = true, m_Looping, m_SkipOnDrop = true, m_SendFrameReadyEvents;
        float m_PlaybackSpeed = 1f;
        VideoTimeUpdateMode m_TimeUpdateMode = Compat.DefaultConstructorStateMeasured ? VideoTimeUpdateMode.UnscaledGameTime : VideoTimeUpdateMode.GameTime;
        VideoTimeReference m_TimeReference;
        double m_ExternalReferenceTime;
        VideoAudioOutputMode m_AudioOutputMode = Compat.DefaultConstructorStateMeasured ? VideoAudioOutputMode.Direct : VideoAudioOutputMode.AudioSource;
        ushort m_ControlledAudioTrackCount = 1;

        // Playback.
        bool m_Prepared, m_Preparing, m_Playing, m_Paused, m_StartPending;
        long m_Frame = -1;
        double m_Time;
        ulong m_Decoder;
        /// <summary>The frame's colours (VideoDecode's output) and its Y, U and V planes.</summary>
        RenderTexture m_Texture;
        Texture2D[] m_Planes;
        static Material s_Decode;
        /// <summary>Events to raise at the next video update, in order.</summary>
        readonly List<Action> m_Pending = new List<Action>();
        /// <summary>Events to raise at the update after the next (a seek's completion).</summary>
        readonly List<Action> m_PendingNext = new List<Action>();
        string m_File, m_Name;
        uint m_Width, m_Height;
        double m_FrameRate;
        ulong m_FrameCount;
        double m_Length;
        /// <summary>The opened source's audio tracks (a URL's are answered once prepared).</summary>
        ushort m_SourceAudioTracks;
        VideoClip.AudioTrack[] m_SourceAudioTrackInfo;

        static readonly List<VideoPlayer> s_Active = new List<VideoPlayer>();
        static bool s_Registered;
        static readonly HashSet<string> s_Warned = new HashSet<string>();

        public VideoPlayer() { }

        public delegate void EventHandler(VideoPlayer source);
        public delegate void ErrorEventHandler(VideoPlayer source, string message);
        public delegate void FrameReadyEventHandler(VideoPlayer source, long frameIdx);
        public delegate void TimeEventHandler(VideoPlayer source, double seconds);

        public event EventHandler prepareCompleted;
        public event EventHandler loopPointReached;
        public event EventHandler started;
        public event EventHandler frameDropped;
        public event ErrorEventHandler errorReceived;
        public event EventHandler seekCompleted;
        public event TimeEventHandler clockResyncOccurred;
        public event FrameReadyEventHandler frameReady;
        internal static event Action<string> analyticsSent;

        public VideoSource source { get => m_Source; set => m_Source = value; }
        public string url
        {
            get => m_Source == VideoSource.Url ? m_Url : "";
            set
            {
                m_Url = value ?? "";
                if (m_Url.Length > 0) m_Source = VideoSource.Url;
                Release();
            }
        }
        public VideoClip clip
        {
            get => m_Clip;
            set
            {
                if (m_Clip != value)
                {
                    m_Clip = value;
                    if (value != null)
                    {
                        m_Source = VideoSource.VideoClip;
                        // The player takes control of every audio track of the clip it is given
                        // (matches the Unity 6000.0.71f1 Editor, tests/projects/cookingforcesvideo
                        // video.*.player.before: two tracks, none).
                        m_ControlledAudioTrackCount = (ushort)Math.Min(value.audioTrackCount, controlledAudioTrackMaxCount);
                    }
                    Release();
                }
            }
        }
        public VideoRenderMode renderMode
        {
            get => m_RenderMode;
            set
            {
                if (m_RenderMode != value)
                {
                    m_RenderMode = value;
                    if (m_Frame >= 0) m_RenderModePending = true;
                }
            }
        }
        public Camera targetCamera { get => m_TargetCamera; set => m_TargetCamera = value; }
        public RenderTexture targetTexture { get => m_TargetTexture; set => m_TargetTexture = value; }
        public Renderer targetMaterialRenderer { get => m_TargetMaterialRenderer; set => m_TargetMaterialRenderer = value; }
        public string targetMaterialProperty { get => m_TargetMaterialProperty; set => m_TargetMaterialProperty = value; }
        internal string effectiveTargetMaterialProperty => string.IsNullOrEmpty(m_TargetMaterialProperty) ? "_MainTex" : m_TargetMaterialProperty;
        public VideoAspectRatio aspectRatio { get => m_AspectRatio; set => m_AspectRatio = value; }
        public float targetCameraAlpha { get => m_TargetCameraAlpha; set => m_TargetCameraAlpha = Mathf.Clamp01(value); }
        public Video3DLayout targetCamera3DLayout { get => m_TargetCamera3DLayout; set => m_TargetCamera3DLayout = value; }
        public Texture texture => m_Prepared ? m_Texture : null;
        public bool isPrepared => m_Prepared;
        public bool waitForFirstFrame { get => m_WaitForFirstFrame; set => m_WaitForFirstFrame = value; }
        public bool playOnAwake { get => m_PlayOnAwake; set => m_PlayOnAwake = value; }
        public bool isPlaying => m_Playing && !m_Paused;
        public bool isPaused => m_Paused;
        [Unbound.EditorFaithful("capability of the file backend; prepared and stopped states are measured in tests/projects/defaultstate")]
        public bool canSetTime => isPrepared;
        [Unbound.EditorFaithful("capability of the file backend; prepared and stopped states are measured in tests/projects/defaultstate")]
        public bool canStep => isPrepared;
        [Unbound.EditorFaithful("capability of the file backend; prepared and stopped states are measured in tests/projects/defaultstate")]
        public bool canSetPlaybackSpeed => true;
        [Unbound.EditorFaithful("capability of the file backend; prepared and stopped states are measured in tests/projects/defaultstate")]
        public bool canSetTimeUpdateMode => true;
        [Unbound.EditorFaithful("capability of the file backend; prepared and stopped states are measured in tests/projects/defaultstate")]
        public bool canSetSkipOnDrop => isPrepared;
        [Unbound.EditorFaithful("capability of the file backend; prepared and stopped states are measured in tests/projects/defaultstate")]
        public bool canSetDirectAudioVolume => isPrepared;
        public float playbackSpeed { get => m_PlaybackSpeed; set => m_PlaybackSpeed = Mathf.Max(0f, value); }
        public bool isLooping { get => m_Looping; set => m_Looping = value; }
        public VideoTimeUpdateMode timeUpdateMode { get => m_TimeUpdateMode; set => m_TimeUpdateMode = value; }
        public VideoTimeReference timeReference { get => m_TimeReference; set => m_TimeReference = value; }
        public double externalReferenceTime { get => m_ExternalReferenceTime; set => m_ExternalReferenceTime = value; }
        public bool skipOnDrop { get => m_SkipOnDrop; set => m_SkipOnDrop = value; }
        public ulong frameCount => m_Prepared ? m_FrameCount : 0;
        public float frameRate => m_Prepared ? (float)m_FrameRate : 0f;
        public double length => m_Prepared ? m_Length : 0;
        public uint width => m_Prepared ? m_Width : 0;
        public uint height => m_Prepared ? m_Height : 0;
        public uint pixelAspectRatioNumerator => m_Clip != null ? m_Clip.pixelAspectRatioNumerator : 1;
        public uint pixelAspectRatioDenominator => m_Clip != null ? m_Clip.pixelAspectRatioDenominator : 1;
        /// <summary>The configured source's audio tracks: the clip's, or a URL's once its preparation
        /// is completed ("For URL sources, this will only be set once the source preparation is
        /// completed"); 0 before.</summary>
        public ushort audioTrackCount => m_Source == VideoSource.Url
            ? (m_Prepared ? m_SourceAudioTracks : (ushort)0)
            : (m_Clip != null ? m_Clip.audioTrackCount : (ushort)0);
        [Unbound.EditorFaithful("a constant in Unity too (the desktop Editor's limit)")]
        public static ushort controlledAudioTrackMaxCount => 64;
        public ushort controlledAudioTrackCount { get => m_ControlledAudioTrackCount; set => m_ControlledAudioTrackCount = value; }
        public VideoAudioOutputMode audioOutputMode { get => m_AudioOutputMode; set => m_AudioOutputMode = value; }
        public bool sendFrameReadyEvents { get => m_SendFrameReadyEvents; set => m_SendFrameReadyEvents = value; }
        public double clockTime => m_TimeReference == VideoTimeReference.ExternalTime ? m_ExternalReferenceTime : m_Time;

        [Obsolete("VideoPlayer.canSetTimeSource is deprecated. Use canSetTimeUpdateMode instead. (UnityUpgradable) -> canSetTimeUpdateMode")]
        [Unbound.EditorFaithful("capability of the file backend; prepared and stopped states are measured in tests/projects/defaultstate")]
        public bool canSetTimeSource => !Compat.DefaultConstructorStateMeasured;

        [Obsolete("VideoPlayer.timeSource is deprecated. Use timeUpdateMode instead. (UnityUpgradable) -> timeUpdateMode")]
        public VideoTimeSource timeSource
        {
            get => m_TimeUpdateMode == VideoTimeUpdateMode.DSPTime ? VideoTimeSource.AudioDSPTimeSource : VideoTimeSource.GameTimeSource;
            set => m_TimeUpdateMode = value == VideoTimeSource.AudioDSPTimeSource ? VideoTimeUpdateMode.DSPTime : VideoTimeUpdateMode.GameTime;
        }

        public double time
        {
            get => m_Time;
            set => frame = m_FrameRate > 0 ? (long)Math.Floor(value * m_FrameRate + 1e-6) : 0;
        }

        public long frame
        {
            get => m_Frame;
            set
            {
                if (!m_Prepared) return;
                long target = Math.Clamp(value, 0, (long)Math.Max(1, m_FrameCount) - 1);
                if (target == m_Frame) return;
                ShowFrame(target);
                m_Time = target / m_FrameRate;
                RestartAudio(m_Time);
                // A seek completes an update later (after `started` of a Play right after it).
                m_PendingNext.Add(() => seekCompleted?.Invoke(this));
            }
        }

        // Audio: its tracks' formats are known (the probe); the sound plays through VideoPlayer.Audio.cs.
        // The current clip's tracks, or a URL's once prepared ("For URL sources, this will only be
        // set once the source preparation is completed"): 0 or "" before, and past the tracks
        // (Unbound's choice, unmeasured).
        public string GetAudioLanguageCode(ushort trackIndex) =>
            TryTrack(trackIndex, "VideoPlayer.GetAudioLanguageCode", out var track) ? track.Language : "";
        public ushort GetAudioChannelCount(ushort trackIndex) =>
            TryTrack(trackIndex, "VideoPlayer.GetAudioChannelCount", out var track) ? track.Channels : (ushort)0;
        public uint GetAudioSampleRate(ushort trackIndex) =>
            TryTrack(trackIndex, "VideoPlayer.GetAudioSampleRate", out var track) ? track.SampleRate : 0u;

        bool TryTrack(ushort index, string member, out VideoClip.AudioTrack track)
        {
            if (m_Source == VideoSource.Url)
            {
                if (m_Prepared) return VideoClip.TryTrack(m_SourceAudioTrackInfo, m_SourceAudioTracks, index, member, out track);
                track = default;
                return false;
            }
            if (m_Clip == null)
            {
                track = default;
                return false;
            }
            return VideoClip.TryTrack(m_Clip.m_AudioTrackInfo, m_Clip.m_AudioTracks, index, member, out track);
        }
        readonly Dictionary<ushort, (bool Enabled, float Volume, bool Mute, AudioSource Source)> m_Tracks = new Dictionary<ushort, (bool, float, bool, AudioSource)>();
        /// <summary>A player made at run time beside an AudioSource takes it as track 0's target (measured:
        /// tests/projects/videoaudio *.prepared, the source added before the player); a serialized
        /// player has its own targets.</summary>
        bool m_TargetDefaulted;

        (bool Enabled, float Volume, bool Mute, AudioSource Source) Track(ushort i)
        {
            if (!m_TargetDefaulted)
            {
                m_TargetDefaulted = true;
                var own = m_GameObject != null ? m_GameObject.GetComponent<AudioSource>() : null;
                if (own != null && !m_Tracks.ContainsKey(0)) m_Tracks[0] = (true, 1f, false, own);
            }
            return m_Tracks.TryGetValue(i, out var t) ? t : (true, 1f, false, null);
        }
        public void EnableAudioTrack(ushort trackIndex, bool enabled) { var t = Track(trackIndex); t.Enabled = enabled; m_Tracks[trackIndex] = t; }
        public bool IsAudioTrackEnabled(ushort trackIndex) => Track(trackIndex).Enabled;
        public float GetDirectAudioVolume(ushort trackIndex) => Track(trackIndex).Volume;
        public void SetDirectAudioVolume(ushort trackIndex, float volume) { var t = Track(trackIndex); t.Volume = volume; m_Tracks[trackIndex] = t; }
        public bool GetDirectAudioMute(ushort trackIndex) => Track(trackIndex).Mute;
        public void SetDirectAudioMute(ushort trackIndex, bool mute) { var t = Track(trackIndex); t.Mute = mute; m_Tracks[trackIndex] = t; }
        public AudioSource GetTargetAudioSource(ushort trackIndex) => Track(trackIndex).Source;
        public void SetTargetAudioSource(ushort trackIndex, AudioSource source) { var t = Track(trackIndex); t.Source = source; m_Tracks[trackIndex] = t; }

        static void Warn(string message)
        {
            if (s_Warned.Add(message)) Debug.LogWarning("Unbound: " + message);
        }

        // ------------------------------------------------------------ control

        public void Prepare()
        {
            if (m_Prepared || m_Preparing) return;
            Track();
            if (!Open()) return;
            m_Preparing = true;
        }

        public void Play()
        {
            if (!m_Prepared)
            {
                Prepare();
                if (!m_Preparing) return;
            }
            if (m_Playing && !m_Paused) return;
            m_Playing = true;
            m_Paused = false;
            m_StartPending = true;
        }

        public void Pause()
        {
            if (!m_Prepared)
            {
                Prepare();
                if (!m_Preparing) return;
            }
            m_Paused = true;
            if (m_Prepared && m_Frame < 0) ShowFrame(0);
        }

        public void Stop()
        {
            m_Playing = m_Paused = false;
            m_StartPending = false;
            Release();
        }

        public void StepForward()
        {
            if (!m_Prepared) return;
            m_Paused = true;
            m_Playing = false;
            if (m_Frame + 1 < (long)m_FrameCount) ShowFrame(m_Frame + 1);
        }

        /// <summary>Finds the clip's file and opens a decoder; false (an error) when it cannot.</summary>
        bool Open()
        {
            try
            {
                if (m_Source == VideoSource.Url)
                {
                    var path = m_Url.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? new Uri(m_Url).LocalPath : m_Url;
                    m_File = path;
                    if (IsRemote(m_Url))
                    {
                        // A network source is read by the host in its own thread; the player is prepared
                        // when it answers (VideoPlayer.Prepare is asynchronous: isPrepared is false right
                        // after it, measured: tests/projects/videourl *.afterPrepare).
                        using var started = JsonDocument.Parse(VideoClip.Call("video-probe-start", JsonSerializer.Serialize(new { path })));
                        m_UrlProbe = started.RootElement.GetProperty("id").GetUInt64();
                        return true;
                    }
                    var probed = VideoClip.Probe(path, null);
                    Adopt(probed);
                    DestroyImmediate(probed, true);
                }
                else
                {
                    if (m_Clip == null) return Fail("VideoPlayer cannot play: no VideoClip is set.");
                    m_File = m_Clip.m_File;
                    Adopt(m_Clip);
                    // The sRGB setting only changes the picture in Linear colour space.
                    if (!m_Clip.sRGB && QualitySettings.activeColorSpace == ColorSpace.Linear)
                        Warn($"video '{m_Name}' is imported without sRGB (VideoClipImporter sRGB off), but its pictures are still converted as sRGB colour in Linear colour space.");
                }
                OpenDecoder();
                return true;
            }
            catch (Exception e)
            {
                if (m_Source == VideoSource.Url && IsRemote(m_Url)) return UrlFailed(e.Message);
                return Fail($"VideoPlayer cannot play {m_File}: {e.Message}");
            }
        }

        /// <summary>A URL the host reads over the network (any scheme but file).</summary>
        static bool IsRemote(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri) && !uri.IsFile && !string.IsNullOrEmpty(uri.Scheme);

        /// <summary>The Editor's error for a URL it cannot read (a missing file on the server, a refused
        /// connection: measured, tests/projects/videourl *.prepared).</summary>
        string UrlError() => $"VideoPlayer cannot play url : {m_Url}\n\nCannot read file.";

        /// <summary>The network probe of a URL source being read (0: none).</summary>
        ulong m_UrlProbe;

        /// <summary>Whether a network source's probe has answered: adopts it and opens its decoder, or
        /// fails with the Editor's error; false while it reads.</summary>
        bool UrlProbeDone()
        {
            using var polled = JsonDocument.Parse(VideoClip.Call("video-probe-poll", JsonSerializer.Serialize(new { id = m_UrlProbe })));
            var root = polled.RootElement;
            if (!root.GetProperty("done").GetBoolean()) return false;
            m_UrlProbe = 0;
            if (!root.TryGetProperty("result", out var result))
            {
                UrlFailed(root.TryGetProperty("error", out var error) ? error.GetString() : null);
                return true;
            }
            try
            {
                var probed = VideoClip.FromProbe(result, m_File, null);
                Adopt(probed);
                DestroyImmediate(probed, true);
                OpenDecoder();
            }
            catch (Exception e)
            {
                UrlFailed(e.Message);
            }
            return true;
        }

        /// <summary>A network source that cannot be played: the Editor's error, Unbound's own reason
        /// warned beside it (a missing ffmpeg, a decoder's failure: unmeasured), and the player
        /// neither preparing nor playing, as a failed Prepare leaves it.</summary>
        bool UrlFailed(string reason)
        {
            m_Preparing = false;
            m_Playing = m_Paused = m_StartPending = false;
            if (!string.IsNullOrEmpty(reason)) Debug.LogWarning($"Unbound: {m_Url} cannot be read: {reason}");
            return Fail(UrlError());
        }

        void OpenDecoder()
        {
            using var opened = JsonDocument.Parse(VideoClip.Call("video-open", JsonSerializer.Serialize(new { path = m_File, width = m_Width, height = m_Height, fps = m_FrameRate, alpha = m_SourceAlpha, codec = m_SourceCodec })));
            m_Decoder = opened.RootElement.GetProperty("id").GetUInt64();
            // The decoder says whether it decodes the alpha (its codec and ffmpeg's decoders).
            m_SourceAlpha = opened.RootElement.TryGetProperty("alpha", out var decodes) && decodes.ValueKind == JsonValueKind.True;
        }

        void Adopt(VideoClip clip)
        {
            m_Name = clip.name;
            m_Width = clip.m_Width;
            m_Height = clip.m_Height;
            m_FrameRate = clip.m_FrameRate > 0 ? clip.m_FrameRate : 30;
            m_FrameCount = clip.m_FrameCount;
            m_Length = clip.m_Length;
            m_SourceAudioTracks = clip.m_AudioTracks;
            m_SourceAudioTrackInfo = clip.m_AudioTrackInfo;
            m_SourceAlpha = clip.m_Alpha;
            m_SourceCodec = clip.m_Codec;
        }

        /// <summary>The opened source has an alpha channel, and its codec.</summary>
        bool m_SourceAlpha;
        string m_SourceCodec = "";

        bool Fail(string message)
        {
            Debug.LogError(message, this);
            m_Pending.Add(() => errorReceived?.Invoke(this, message));
            Track();
            return false;
        }

        void Release()
        {
            CloseAllAudio();
            if (m_UrlProbe != 0)
            {
                try { VideoClip.Call("video-probe-forget", JsonSerializer.Serialize(new { id = m_UrlProbe })); } catch (Exception) { }
                m_UrlProbe = 0;
            }
            if (m_Decoder != 0)
            {
                try { VideoClip.Call("video-close", JsonSerializer.Serialize(new { id = m_Decoder })); } catch (Exception) { }
                m_Decoder = 0;
            }
            m_Prepared = m_Preparing = false;
            m_RenderModePending = false;
            m_Frame = -1;
            m_Time = 0;
        }

        /// <summary>Decodes a frame into the texture and shows it in the target.</summary>
        void ShowFrame(long n)
        {
            if (m_Decoder == 0) return;
            int width = (int)Math.Max(1, m_Width), height = (int)Math.Max(1, m_Height);
            // With alpha, Hidden/VideoDecode's YCbCrA passes read Y and A side by side and U and V
            // in the left halves of planes twice as wide.
            int across = m_SourceAlpha ? 2 : 1;
            if (m_Planes != null && m_Planes[0].width != across * width)
            {
                foreach (var plane in m_Planes) DestroyImmediate(plane);
                m_Planes = null;
            }
            if (m_Planes == null)
            {
                Texture2D Plane(string name, int w, int h)
                {
                    var plane = new Texture2D(w, h, TextureFormat.Alpha8, false)
                    {
                        name = name, hideFlags = HideFlags.HideAndDontSave,
                        filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
                    };
                    plane.Apply(false, true);
                    return plane;
                }
                m_Planes = new[]
                {
                    Plane("VideoY", across * width, height),
                    Plane("VideoU", across * ((width + 1) / 2), (height + 1) / 2),
                    Plane("VideoV", across * ((width + 1) / 2), (height + 1) / 2),
                };
            }
            if (m_Texture == null)
            {
                m_Texture = new RenderTexture(width, height, 0, RenderTextureFormat.ARGB32) { name = "VideoTexture", hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp };
                m_Texture.Create();
            }
            bool decoded;
            try
            {
                decoded = Native.VideoFrame(m_Decoder, n, m_Planes[0].EnsureUploaded(), m_Planes[1].EnsureUploaded(), m_Planes[2].EnsureUploaded());
            }
            catch (Exception e)
            {
                Fail($"VideoPlayer could not decode frame {n} of {m_File}: {e.Message}");
                return;
            }
            if (!decoded) return;
            Decode();
            m_Frame = n;
            Present();
            if (m_SendFrameReadyEvents)
            {
                long shown = n;
                m_Pending.Add(() => frameReady?.Invoke(this, shown));
            }
        }

        /// <summary>The planes into colours with Unity's own conversion (Hidden/VideoDecode's
        /// YCbCr_To_RGB1 pass: BT.601 limited range, chroma sampled per 2x2 pixels; with alpha its
        /// YCbCrA_To_RGBAFull pass, the alpha as decoded: tests/projects/videoalpha).</summary>
        void Decode()
        {
            if (s_Decode == null)
            {
                s_Decode = new Material(Shader.Find("Hidden/VideoDecode")) { hideFlags = HideFlags.HideAndDontSave };
                if (QualitySettings.activeColorSpace == ColorSpace.Linear) s_Decode.EnableKeyword("ADJUST_TO_LINEARSPACE");
            }
            s_Decode.SetTexture("_SecondTex", m_Planes[1]);
            s_Decode.SetTexture("_ThirdTex", m_Planes[2]);
            Graphics.Blit(m_Planes[0], m_Texture, s_Decode, m_SourceAlpha ? 1 : 0);
        }

        bool m_RenderModePending;

        /// <summary>The current frame in the render target or the renderer's material property.</summary>
        void Present()
        {
            switch (m_RenderMode)
            {
                case VideoRenderMode.RenderTexture when m_TargetTexture != null:
                    BlitAspect(m_Texture, m_TargetTexture);
                    break;
                case VideoRenderMode.MaterialOverride:
                {
                    var renderer = m_TargetMaterialRenderer != null ? m_TargetMaterialRenderer : GetComponent<Renderer>();
                    if (renderer == null) break;
                    var block = new MaterialPropertyBlock();
                    renderer.GetPropertyBlock(block);
                    block.SetTexture(effectiveTargetMaterialProperty, m_Texture);
                    renderer.SetPropertyBlock(block);
                    break;
                }
                case VideoRenderMode.CameraFarPlane:
                case VideoRenderMode.CameraNearPlane:
                    if (GraphicsSettings.currentRenderPipeline != null)
                    {
                        if (Compat.RenderingMeasured)
                        {
                            if (FrameBuilder.SrpCameraPlanes == null)
                                FrameBuilder.SrpCameraPlanes = CollectSrpCameraPlanes;
                        }
                        else
                        {
                            Warn($"VideoPlayer render mode {m_RenderMode} is not supported under a render pipeline asset yet; use RenderTexture or MaterialOverride (video '{m_Name}').");
                        }
                    }
                    else if (FrameBuilder.CameraPlanes == null)
                    {
                        FrameBuilder.CameraPlanes = DrawCameraPlanes;
                    }
                    break;
            }
        }

        const float kNearPlaneOffset = 0.00005f;
        const float kFarPlaneOffset = 0.01f;
        static readonly int s_MainTexProp = Shader.PropertyToID("_MainTex");
        static readonly int s_AlphaParamProp = Shader.PropertyToID("_AlphaParam");
        static readonly int s_RightEyeUVOffsetProp = Shader.PropertyToID("_RightEyeUVOffset");
        static Mesh s_Quad;
        Material m_Composite;

        static Mesh EnsureQuad()
        {
            if (s_Quad == null)
            {
                using (ObjectRegistry.AsAssets())
                    s_Quad = new Mesh
                    {
                        name = "Unbound Video Plane",
                        vertices = new[] { new Vector3(-0.5f, -0.5f, 0f), new Vector3(0.5f, -0.5f, 0f), new Vector3(0.5f, 0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f) },
                        uv = new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f) },
                        triangles = new[] { 0, 2, 1, 0, 3, 2 },
                    };
            }
            return s_Quad;
        }

        Material EnsureCompositeMaterial()
        {
            if (m_Composite == null)
            {
                var shader = Shader.Find("Hidden/VideoComposite");
                if (shader == null) return null;
                m_Composite = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            }
            return m_Composite;
        }

        Material PrepareCompositeMaterial()
        {
            if (m_TargetCamera3DLayout != Video3DLayout.No3D)
                Stubs.Ignored("VideoPlayer.targetCamera3DLayout", "stereoscopic 3D video layout is not measured");
            var mat = EnsureCompositeMaterial();
            if (mat == null) return null;
            mat.SetTexture(s_MainTexProp, m_Texture);
            mat.SetFloat(s_AlphaParamProp, m_TargetCameraAlpha);
            mat.SetVector(s_RightEyeUVOffsetProp, Vector4.zero);
            return mat;
        }

        internal Matrix4x4 ComputeCameraPlaneModel(Camera camera, bool near, out Vector3 worldCenter, out Vector3 worldSize)
        {
            float range = camera.farClipPlane - camera.nearClipPlane;
            float distance = near
                ? camera.nearClipPlane + range * kNearPlaneOffset
                : camera.farClipPlane - range * kFarPlaneOffset;
            float viewHeight = camera.orthographic
                ? 2f * camera.orthographicSize
                : 2f * distance * Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad);
            float viewWidth = viewHeight * camera.aspect;
            Vector2 scale;
            if (m_AspectRatio == VideoAspectRatio.NoScaling)
            {
                var pr = camera.pixelRect;
                scale = AspectScale(Math.Max(1f, pr.width), Math.Max(1f, pr.height));
            }
            else
            {
                scale = AspectScale(viewWidth, viewHeight);
            }
            float quadW = viewWidth * scale.x;
            float quadH = viewHeight * scale.y;
            var transform = camera.transform;
            var model = Matrix4x4.TRS(transform.position, transform.rotation, Vector3.one)
                * Matrix4x4.TRS(new Vector3(0f, 0f, distance), Quaternion.identity, new Vector3(quadW, quadH, 1f));
            worldCenter = model.MultiplyPoint3x4(Vector3.zero);
            var r = transform.right;
            var u = transform.up;
            var f = transform.forward;
            worldSize = new Vector3(
                Mathf.Abs(r.x) * quadW + Mathf.Abs(u.x) * quadH + Mathf.Abs(f.x) * 0.01f,
                Mathf.Abs(r.y) * quadW + Mathf.Abs(u.y) * quadH + Mathf.Abs(f.y) * 0.01f,
                Mathf.Abs(r.z) * quadW + Mathf.Abs(u.z) * quadH + Mathf.Abs(f.z) * 0.01f);
            return model;
        }

        /// <summary>The players showing on a camera's far or near plane: their frames on a quad there
        /// (Hidden/VideoComposite: blended by targetCameraAlpha, writing depth), placed and sized as
        /// the aspect ratio mode fits the frame to the view (the space around shows the scene).</summary>
        static void DrawCameraPlanes(Camera camera, bool near)
        {
            var mode = near ? VideoRenderMode.CameraNearPlane : VideoRenderMode.CameraFarPlane;
            for (int i = 0; i < s_Active.Count; i++)
            {
                var player = s_Active[i];
                if (!player || player.m_RenderMode != mode || player.m_TargetCamera != camera || player.m_Frame < 0 || player.m_Texture == null || player.m_RenderModePending) continue;
                if (!player.isActiveAndEnabled) continue;
                player.DrawOn(camera, near);
            }
        }

        /// <summary>Collects camera-aligned video quads into SRP renderer lists (URP Transparent pass),
        /// respecting cullingMask, FilteringSettings.layerMask, renderingLayerMask, and renderQueueRange
        /// (matches Unity 6000.0.71f1, tests/projects/videourp).</summary>
        static void CollectSrpCameraPlanes(FrameBuilder.CameraContext context, uint cullingMask, FilteringSettings filtering, List<FrameBuilder.DrawItem> into)
        {
            if (!Compat.RenderingMeasured || context.Camera == null) return;
            if ((filtering.renderingLayerMask & 1u) == 0) return;
            var camera = context.Camera;
            int filterMask = filtering.layerMask;
            var queueRange = filtering.renderQueueRange;
            for (int i = 0; i < s_Active.Count; i++)
            {
                var player = s_Active[i];
                if (!player || !player.isActiveAndEnabled || player.m_TargetCamera != camera || player.m_Frame < 0 || player.m_Texture == null || player.m_RenderModePending) continue;
                bool near;
                if (player.m_RenderMode == VideoRenderMode.CameraFarPlane) near = false;
                else if (player.m_RenderMode == VideoRenderMode.CameraNearPlane) near = true;
                else continue;
                int layer = player.m_GameObject.m_Layer;
                uint layerBit = 1u << layer;
                if ((cullingMask & layerBit) == 0 || ((uint)filterMask & layerBit) == 0) continue;
                var mat = player.EnsureCompositeMaterial();
                if (mat == null) continue;
                int queue = mat.QueueForDraw();
                if (queue < queueRange.lowerBound || queue > queueRange.upperBound) continue;
                mat = player.PrepareCompositeMaterial();
                if (mat == null) continue;
                if (camera.cameraType != CameraType.Game)
                    Stubs.Ignored("VideoPlayer.SrpCameraType", "VideoPlayer camera planes under SRP are only measured for CameraType.Game");
                if (context.Metric == UnityEngine.Rendering.DistanceMetric.CustomAxis)
                    Stubs.Ignored("VideoPlayer.SrpCustomSortAxis", "VideoPlayer camera-plane sorting under TransparencySortMode.CustomAxis is not measured");
                var quad = EnsureQuad();
                ulong meshHandle = quad.Sync();
                var model = player.ComputeCameraPlaneModel(camera, near, out var center, out var size);
                float distance = FrameBuilder.Distance(context, center);
                var bounds = new Bounds(center, size);
                into.Add(new FrameBuilder.DrawItem
                {
                    Mesh = meshHandle,
                    Submesh = 0,
                    Triangles = 2,
                    Vertices = 4,
                    Material = mat,
                    Model = model,
                    Color = Color.white,
                    Queue = queue,
                    SortingLayer = 0,
                    SortingOrder = 0,
                    Distance = distance,
                    Sequence = FrameBuilder.NextSequence(),
                    Bounds = bounds,
                    CullBounds = bounds,
                    Layer = layer,
                });
            }
        }

        void DrawOn(Camera camera, bool near)
        {
            var mat = PrepareCompositeMaterial();
            if (mat == null) return;
            var quad = EnsureQuad();
            var model = ComputeCameraPlaneModel(camera, near, out _, out _);
            Unbound.Runtime.Profiling.RenderStats.NextDrawMesh(quad, 0);
            GfxStream.Draw(quad.Sync(), 0, mat.Sync(), 0, model, Color.white);
        }

        /// <summary>The frame into the target as the aspect ratio mode places it (black around it).</summary>
        void BlitAspect(Texture source, RenderTexture target)
        {
            var scale = AspectScale(target.width, target.height);
            if (Mathf.Approximately(scale.x, 1f) && Mathf.Approximately(scale.y, 1f))
            {
                Graphics.Blit(source, target);
                return;
            }
            // The frame covers the middle of the target: sampled with the inverse scale around the center.
            var inverse = new Vector2(1f / scale.x, 1f / scale.y);
            var previous = RenderTexture.SaveActive();
            RenderTexture.active = target;
            GL.Clear(false, true, Color.black);
            RenderTexture.RestoreActiveAndBind(previous);
            Graphics.Blit(source, target, inverse, (Vector2.one - inverse) * 0.5f);
        }

        /// <summary>The frame's size in a target of the given size, as fractions of it, by the aspect
        /// ratio mode.</summary>
        Vector2 AspectScale(float tw, float th)
        {
            float sw = Math.Max(1, m_Width), sh = Math.Max(1, m_Height);
            Vector2 scale = Vector2.one;
            switch (m_AspectRatio)
            {
                case VideoAspectRatio.FitHorizontally: scale = new Vector2(1f, (sh / sw) * (tw / th)); break;
                case VideoAspectRatio.FitVertically: scale = new Vector2((sw / sh) * (th / tw), 1f); break;
                case VideoAspectRatio.FitInside:
                {
                    float s = Math.Min(tw / sw, th / sh);
                    scale = new Vector2(sw * s / tw, sh * s / th);
                    break;
                }
                case VideoAspectRatio.FitOutside:
                {
                    float s = Math.Max(tw / sw, th / sh);
                    scale = new Vector2(sw * s / tw, sh * s / th);
                    break;
                }
                case VideoAspectRatio.NoScaling: scale = new Vector2(sw / tw, sh / th); break;
            }
            return scale;
        }

        // ------------------------------------------------------------ the update

        void Track()
        {
            if (!s_Active.Contains(this)) s_Active.Add(this);
            if (!s_Registered)
            {
                s_Registered = true;
                PlayerLoopDriver.Register(typeof(UnityEngine.PlayerLoop.PostLateUpdate.UpdateVideo), UpdateAll);
            }
        }

        static void UpdateAll()
        {
            foreach (var player in s_Active.ToArray())
            {
                if (!player) { s_Active.Remove(player); continue; }
                try { player.UpdatePlayback(); }
                catch (Exception e) { Debug.LogException(e, player); }
            }
        }

        double ResolveExternalTime()
        {
            double ext = m_ExternalReferenceTime;
            if (!double.IsFinite(ext) || ext < 0.0) return 0.0;
            if (m_Length <= 0.0) return ext;
            if (m_Looping) return ext % Math.Max(m_Length, 1e-6);
            return Math.Min(ext, m_Length);
        }

        void UpdatePlayback()
        {
            // A network source prepares when its probe has answered.
            bool reading = m_Preparing && m_UrlProbe != 0 && !UrlProbeDone();
            if (m_Preparing && !reading)
            {
                m_Preparing = false;
                m_Prepared = true;
                m_Pending.Add(() => prepareCompleted?.Invoke(this));
                if (m_Paused && m_Frame < 0) ShowFrame(0);
            }
            if (m_Prepared && m_Playing && !m_Paused)
            {
                if (m_StartPending)
                {
                    m_StartPending = false;
                    if (m_TimeReference == VideoTimeReference.ExternalTime)
                    {
                        double ext = ResolveExternalTime();
                        m_Time = ext;
                        long target = m_FrameCount > 0
                            ? Math.Clamp((long)Math.Floor(m_Time * m_FrameRate + 1e-6), 0, (long)m_FrameCount - 1)
                            : 0;
                        ShowFrame(target);
                        RestartAudio(m_Time);
                    }
                    else
                    {
                        if (m_Frame < 0) ShowFrame(0);
                        SyncAudio();
                    }
                    m_Pending.Add(() => started?.Invoke(this));
                }
                else if (m_TimeReference == VideoTimeReference.ExternalTime)
                {
                    double prev = m_Time;
                    double ext = ResolveExternalTime();
                    m_Time = ext;
                    if (m_FrameCount > 0)
                    {
                        long target = Math.Clamp((long)Math.Floor(m_Time * m_FrameRate + 1e-6), 0, (long)m_FrameCount - 1);
                        if (target != m_Frame)
                        {
                            ShowFrame(target);
                            if (m_Time < prev || Math.Abs(m_Time - prev) > 0.5) RestartAudio(m_Time);
                        }
                    }
                }
                else
                {
                    float dt = m_TimeUpdateMode == VideoTimeUpdateMode.UnscaledGameTime ? Time.unscaledDeltaTime : Time.deltaTime;
                    m_Time += dt * m_PlaybackSpeed;
                    if (m_Time >= m_Length)
                    {
                        m_Pending.Add(() => loopPointReached?.Invoke(this));
                        if (m_Looping)
                        {
                            m_Time %= Math.Max(m_Length, 1e-6);
                            ShowFrame((long)Math.Floor(m_Time * m_FrameRate + 1e-6));
                            RestartAudio(m_Time);
                        }
                        else
                        {
                            m_Time = m_Length;
                            m_Playing = false;
                            if (m_Frame != (long)m_FrameCount - 1) ShowFrame((long)m_FrameCount - 1);
                        }
                    }
                    else
                    {
                        long target = Math.Min((long)Math.Floor(m_Time * m_FrameRate + 1e-6), (long)m_FrameCount - 1);
                        if (target != m_Frame) ShowFrame(target);
                    }
                }
            }
            if (m_Prepared && m_Frame >= 0 && m_RenderModePending)
            {
                m_RenderModePending = false;
                Present();
            }
            UpdateAudio();
            if (m_Pending.Count > 0)
            {
                var events = m_Pending.ToArray();
                m_Pending.Clear();
                foreach (var e in events) e();
            }
            if (m_PendingNext.Count > 0)
            {
                m_Pending.AddRange(m_PendingNext);
                m_PendingNext.Clear();
            }
        }

        // ------------------------------------------------------------ lifecycle

        internal override void OnEngineEnable()
        {
            Track();
            // Play On Awake starts a player that has something to play.
            bool hasSource = m_Source == VideoSource.Url ? !string.IsNullOrEmpty(m_Url) : m_Clip != null;
            if (m_PlayOnAwake && !m_Playing && hasSource) Play();
        }

        internal override void OnEngineDisable()
        {
            Stop();
            FlushDeferredProviders();
            s_Active.Remove(this);
        }

        internal override void OnEngineDestroy()
        {
            Stop();
            FlushDeferredProviders();
            ReleaseAudioClaims();
            s_Active.Remove(this);
            if (m_Texture != null) DestroyImmediate(m_Texture);
            if (m_Composite != null) DestroyImmediate(m_Composite);
            if (m_Planes != null)
                foreach (var plane in m_Planes) DestroyImmediate(plane);
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            T Ref<T>(string key) where T : Object
            {
                var r = body.Ref(key);
                return r.IsNull ? null : resolver.Resolve(r, typeof(T)) as T;
            }
            m_Clip = Ref<VideoClip>("m_VideoClip");
            m_TargetCamera = Ref<Camera>("m_TargetCamera");
            m_TargetTexture = Ref<RenderTexture>("m_TargetTexture");
            m_TargetMaterialRenderer = Ref<Renderer>("m_TargetMaterialRenderer");
            m_TargetMaterialProperty = body.Str("m_TargetMaterialProperty", m_TargetMaterialProperty);
            m_TargetCameraAlpha = body.Float("m_TargetCameraAlpha", 1f);
            m_TargetCamera3DLayout = (Video3DLayout)body.Int("m_TargetCamera3DLayout");
            m_TimeReference = (VideoTimeReference)body.Int("m_TimeReference");
            m_RenderMode = (VideoRenderMode)body.Int("m_RenderMode", (int)m_RenderMode);
            m_AspectRatio = (VideoAspectRatio)body.Int("m_AspectRatio", 2);
            m_Source = (VideoSource)body.Int("m_DataSource");
            m_TimeUpdateMode = (VideoTimeUpdateMode)body.Int("m_TimeUpdateMode", (int)m_TimeUpdateMode);
            m_PlaybackSpeed = body.Float("m_PlaybackSpeed", 1f);
            m_AudioOutputMode = (VideoAudioOutputMode)body.Int("m_AudioOutputMode", (int)m_AudioOutputMode);
            m_Url = body.Str("m_Url");
            m_ControlledAudioTrackCount = (ushort)body.Int("m_ControlledAudioTrackCount", 1);
            ReadAudioTracks(body, resolver);
            m_PlayOnAwake = body.Bool("m_PlayOnAwake", true);
            m_SkipOnDrop = body.Bool("m_SkipOnDrop", true);
            m_Looping = body.Bool("m_Looping");
            m_WaitForFirstFrame = body.Bool("m_WaitForFirstFrame", true);
            m_SendFrameReadyEvents = body.Bool("m_FrameReadyEventEnabled");
        }

        /// <summary>Each audio track's target source, direct volume, enabled flag and mute as the
        /// Editor writes them (lists of references and volumes; the flags as hex bytes, "01").</summary>
        void ReadAudioTracks(YNode body, IReferenceResolver resolver)
        {
            var targets = body.Get("m_TargetAudioSources")?.Seq().ToList() ?? new List<YNode>();
            var volumes = body.Get("m_DirectAudioVolumes")?.Seq().ToList() ?? new List<YNode>();
            bool[] ReadFlags(string key, bool fallback)
            {
                var node = body.Get(key);
                if (node == null) return Array.Empty<bool>();
                if (BuiltinReaders.IsHexOpLog(node))
                {
                    var values = BuiltinReaders.HexArrayWithOps(node, typeof(bool), v => v.AsBool(fallback));
                    var arr = new bool[values.Count];
                    for (int i = 0; i < values.Count; i++) arr[i] = (bool)values[i];
                    return arr;
                }
                if (node.Kind == YKind.Seq)
                {
                    var items = node.Items;
                    var arr = new bool[items.Length];
                    for (int i = 0; i < items.Length; i++) arr[i] = items[i].AsBool(fallback);
                    return arr;
                }
                var hex = node.AsString();
                var res = new bool[hex.Length / 2];
                for (int i = 0; i < res.Length; i++)
                    res[i] = byte.TryParse(hex.AsSpan(2 * i, 2), System.Globalization.NumberStyles.HexNumber, null, out var b) ? b != 0 : fallback;
                return res;
            }
            var enabledFlags = ReadFlags("m_EnabledAudioTracks", true);
            var muteFlags = ReadFlags("m_DirectAudioMutes", false);
            int count = Math.Max(Math.Max(targets.Count, volumes.Count), Math.Max(enabledFlags.Length, muteFlags.Length));
            m_Tracks.Clear();
            for (int i = 0; i < count; i++)
            {
                var r = i < targets.Count ? targets[i].AsRef() : default;
                var source = r.IsNull ? null : resolver.Resolve(r, typeof(AudioSource)) as AudioSource;
                m_Tracks[(ushort)i] = (i < enabledFlags.Length ? enabledFlags[i] : true, i < volumes.Count ? volumes[i].AsFloat(1f) : 1f, i < muteFlags.Length && muteFlags[i], source);
            }
            m_TargetDefaulted = true;
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (VideoPlayer)source;
            m_Tracks.Clear();
            foreach (var pair in s.m_Tracks)
                m_Tracks[pair.Key] = (pair.Value.Enabled, pair.Value.Volume, pair.Value.Mute, remap(pair.Value.Source) as AudioSource);
            m_TargetDefaulted = s.m_TargetDefaulted;
            m_Clip = remap(s.m_Clip) as VideoClip;
            m_TargetCamera = remap(s.m_TargetCamera) as Camera;
            m_TargetTexture = remap(s.m_TargetTexture) as RenderTexture;
            m_TargetMaterialRenderer = remap(s.m_TargetMaterialRenderer) as Renderer;
            m_TargetMaterialProperty = s.m_TargetMaterialProperty;
            m_TargetCameraAlpha = s.m_TargetCameraAlpha;
            m_TargetCamera3DLayout = s.m_TargetCamera3DLayout;
            m_TimeReference = s.m_TimeReference;
            m_RenderMode = s.m_RenderMode;
            m_AspectRatio = s.m_AspectRatio;
            m_Source = s.m_Source;
            m_TimeUpdateMode = s.m_TimeUpdateMode;
            m_PlaybackSpeed = s.m_PlaybackSpeed;
            m_AudioOutputMode = s.m_AudioOutputMode;
            m_Url = s.m_Url;
            m_ControlledAudioTrackCount = s.m_ControlledAudioTrackCount;
            m_PlayOnAwake = s.m_PlayOnAwake;
            m_SkipOnDrop = s.m_SkipOnDrop;
            m_Looping = s.m_Looping;
            m_WaitForFirstFrame = s.m_WaitForFirstFrame;
            m_SendFrameReadyEvents = s.m_SendFrameReadyEvents;
        }
    }
}
