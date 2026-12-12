using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Threading;
using UnityEngine;

namespace Unbound.Runtime
{
    internal sealed class NativeAudioParamDef
    {
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string Units { get; set; } = "";
        public float DisplayScale { get; set; } = 1f;
        public float DisplayExponent { get; set; } = 1f;
        public float MinRange { get; set; }
        public float MaxRange { get; set; }
        public float DefaultValue { get; set; }
    }

    /// <summary>The project's audio settings (ProjectSettings/AudioManager.asset).</summary>
    internal sealed class ProjectAudioSettings
    {
        public float Volume { get; set; } = 1f;
        public float RolloffScale { get; set; } = 1f;
        public float DopplerFactor { get; set; } = 1f;
        public int SpeakerMode { get; set; } = 2;
        public int SampleRate { get; set; }
        public int DspBufferSize { get; set; } = 1024;
        public int VirtualVoices { get; set; } = 512;
        public int RealVoices { get; set; } = 32;
        public bool DisableAudio { get; set; }
        public string SpatializerPlugin { get; set; } = "";
        public string AmbisonicDecoderPlugin { get; set; } = "";
    }

    /// <summary>
    /// Where the audio system's voices live. In a game it is the native mixer
    /// (<see cref="NativeAudioBackend"/>); without the native side (unit tests) a managed twin of its
    /// virtual device keeps the same play states and clock (<see cref="VirtualAudioBackend"/>).
    /// </summary>
    internal abstract class AudioBackend
    {
        internal const string MultichannelUnsupportedMessage = "Unbound: multichannel playback requires at most eight channels, a clip that is not a streamed download, and a 2D voice in Prologic output, in the measured audio profile.";

        /// <summary>The widest clip whose decoded inputs are measured (audiopitch INPUT_CONTEXTS.md).</summary>
        internal const int MaxMeasuredInputChannels = 8;

        internal static void ValidateMultichannelClip(AudioClip clip)
        {
            if (clip != null && clip.m_Channels > 2 && Compat.AudioMultichannelVoicesMeasured
                && (clip.m_Channels > MaxMeasuredInputChannels || clip.m_Download == AudioClip.DownloadedForm.Streamed))
                throw new NotSupportedException(MultichannelUnsupportedMessage);
        }
        static AudioBackend s_Current;
        static long s_NextHandle;
        int m_UserClipStartupConsumed;

        internal static AudioBackend Current => s_Current ??= Native.HasAudio ? new NativeAudioBackend() : new VirtualAudioBackend();

        /// <summary>Replaces the backend (tests).</summary>
        internal static void Use(AudioBackend backend) => s_Current = backend;

        internal static ulong NextHandle() => (ulong)Interlocked.Increment(ref s_NextHandle);

        /// <summary>Creating a script clip or successfully resetting audio consumes the
        /// first-creation state for this backend (tests/projects/clipstartupmemory).</summary>
        internal bool ConsumeUserClipStartup() => Interlocked.Exchange(ref m_UserClipStartupConsumed, 1) == 0;

        internal abstract bool ImportClip(ulong handle, string guid, out AudioClipInfo info);
        /// <summary>Hydrates PCM samples for a lazily imported clip on demand.</summary>
        internal virtual bool LoadClipData(ulong handle) => true;
        /// <summary>Releases PCM samples for an unused imported clip; returns true if unloaded.</summary>
        internal virtual bool UnloadClipData(ulong handle) => true;
        /// <summary>A downloaded file of the Unity <c>AudioType</c> decoded into the clip; with
        /// <paramref name="headerOnly"/>, only the format and length a partial file announces.</summary>
        internal abstract bool DecodeClip(ulong handle, ReadOnlySpan<byte> data, int audioType, bool headerOnly, out AudioClipInfo info);
        internal abstract void CreateClip(ulong handle, int frames, int channels, int frequency, bool stream);
        internal abstract bool ClipData(ulong handle, int offsetFrames, Span<float> data, bool write);
        internal abstract void ReleaseClip(ulong handle);
        /// <summary>The packet's curve and filter pointers are valid during the call only.</summary>
        internal abstract void UpdateSource(ulong handle, ref AudioSourcePacket packet);
        /// <summary>Reports admission under the same operation that changes the voice state.</summary>
        internal abstract bool Command(ulong handle, in AudioSourceCommand command);
        internal abstract AudioSourceState State(ulong handle);
        internal abstract void ReleaseSource(ulong handle);
        internal abstract void UpdateGroup(ulong handle, float gain, float pitch);
        internal virtual void UpdateGroup(UnityEngine.Audio.AudioMixerGroup group)
        {
            _ = group.DspConfigurationJson();
            UpdateGroup(group.m_Handle, group.EffectiveGain(0), group.EffectivePitch(0));
        }
        internal abstract AudioStatus Frame(in AudioFramePacket frame);
        /// <summary>The virtual device's time at the start of a frame: the real time since the
        /// last frame began, in whole dsp buffers (a real device keeps its own time).</summary>
        internal abstract void AdvanceClock(double realDelta);
        internal abstract double DspTime { get; }
        /// <summary>window &lt; 0: samples; else the spectrum with that FFTWindow.</summary>
        internal abstract bool OutputData(ulong handle, int channel, Span<float> data, int window);
        internal abstract ProjectAudioSettings ProjectSettings { get; }
        internal abstract AudioConfiguration Configuration { get; }
        /// <summary>The output device's speaker capability (<c>AudioSettings.driverCapabilities</c>).</summary>
        internal abstract AudioSpeakerMode DriverCapabilities { get; }
        /// <summary>The layout the mixer runs: the requested mode, lowered to the driver's
        /// capabilities (Prologic excepted). <see cref="Configuration"/> keeps the request.</summary>
        internal abstract AudioSpeakerMode ActiveSpeakerMode { get; }
        internal abstract bool Reset(AudioConfiguration configuration);
        internal abstract void InstallCallback();

        /// <summary>True when the backend resolves dynamic-source listener poses from the
        /// global AudioFramePacket rather than requiring per-source ListenerSnapshot fields.</summary>
        internal virtual bool SupportsGlobalListener => false;

        /// <summary>True when unplayed filterless sources can defer native handle creation until
        /// playback or output/plugin queries start.</summary>
        internal virtual bool SupportsLazySourceHandle => false;

        // ------------------------------------------------------------------ microphone
        internal virtual bool MicrophoneSupported => true;
        internal abstract string[] MicrophoneDevices();
        internal abstract void MicrophoneGetDeviceCaps(string deviceName, out int minFreq, out int maxFreq);
        internal abstract bool MicrophoneStart(string deviceName, bool loop, int lengthSec, int frequency, ulong clipHandle, out int channels, out int frames, out string error);
        internal abstract void MicrophoneEnd(string deviceName);
        internal abstract bool MicrophoneIsRecording(string deviceName);
        internal abstract bool MicrophoneIsAnyRecording();
        internal abstract int MicrophoneGetPosition(string deviceName);

        // ------------------------------------------------------------------ audio plugins
        internal abstract string[] SpatializerPluginNames();
        internal abstract string SpatializerPluginName();
        internal abstract bool SetSpatializerPluginName(string name);
        internal abstract void SourceSetSpatialize(ulong handle, bool spatialize);
        internal abstract bool SetSpatializerFloat(ulong handle, int index, float value);
        internal abstract bool GetSpatializerFloat(ulong handle, int index, out float value);
        internal abstract bool SetAmbisonicDecoderFloat(ulong handle, int index, float value);
        internal abstract bool GetAmbisonicDecoderFloat(ulong handle, int index, out float value);
        internal abstract string[] MixerEffectNames();
        internal abstract NativeAudioParamDef[] MixerEffectParams(string name);
        internal abstract bool MixerEffectCanBeSidechainTarget(string name);
        internal abstract bool GetMixerEffectFloatBuffer(ulong groupHandle, string effectId, string name, float[] data);
    }

    internal sealed unsafe class NativeAudioBackend : AudioBackend
    {
        ProjectAudioSettings m_Project;

        static string SingleStringArg(string key, string value) => value != null
            ? "{\"" + key + "\":\"" + JsonEncodedText.Encode(value) + "\"}"
            : "{\"" + key + "\":null}";

        static string[] ParseStringArray(string json)
        {
            if (string.IsNullOrEmpty(json)) return Array.Empty<string>();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return Array.Empty<string>();
            int count = doc.RootElement.GetArrayLength();
            if (count == 0) return Array.Empty<string>();
            var arr = new string[count];
            int i = 0;
            foreach (var el in doc.RootElement.EnumerateArray())
                arr[i++] = el.ValueKind == JsonValueKind.String ? el.GetString() : null;
            return arr;
        }

        sealed class SettingsJson
        {
            public ProjectAudioSettings Project { get; set; }
            public ConfigurationJson Configuration { get; set; }
            public bool Device { get; set; }
            public int DriverCapabilities { get; set; }
            public int ActiveSpeakerMode { get; set; }
        }

        sealed class ConfigurationJson
        {
            public int SpeakerMode { get; set; }
            public int DspBufferSize { get; set; }
            public int SampleRate { get; set; }
            public int NumRealVoices { get; set; }
            public int NumVirtualVoices { get; set; }
            public bool FinishCaptureBuffer { get; set; }
        }

        static SettingsJson DefaultStandaloneSettings() => new SettingsJson
        {
            Project = new ProjectAudioSettings(),
            Configuration = new ConfigurationJson
            {
                SpeakerMode = (int)AudioSpeakerMode.Stereo,
                DspBufferSize = 1024,
                SampleRate = 48000,
                NumRealVoices = 32,
                NumVirtualVoices = 512,
            },
            DriverCapabilities = (int)AudioSpeakerMode.Stereo,
            ActiveSpeakerMode = (int)AudioSpeakerMode.Stereo,
        };

        static SettingsJson ParseSettingsJson(string json)
        {
            var result = DefaultStandaloneSettings();
            if (string.IsNullOrEmpty(json)) return result;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("project", out var proj) && proj.ValueKind == JsonValueKind.Object)
            {
                var p = result.Project;
                if (proj.TryGetProperty("volume", out var v) && v.TryGetSingle(out var vf)) p.Volume = vf;
                if (proj.TryGetProperty("rolloffScale", out v) && v.TryGetSingle(out vf)) p.RolloffScale = vf;
                if (proj.TryGetProperty("dopplerFactor", out v) && v.TryGetSingle(out vf)) p.DopplerFactor = vf;
                if (proj.TryGetProperty("speakerMode", out v) && v.TryGetInt32(out var vi)) p.SpeakerMode = vi;
                if (proj.TryGetProperty("sampleRate", out v) && v.TryGetInt32(out vi)) p.SampleRate = vi;
                if (proj.TryGetProperty("dspBufferSize", out v) && v.TryGetInt32(out vi)) p.DspBufferSize = vi;
                if (proj.TryGetProperty("virtualVoices", out v) && v.TryGetInt32(out vi)) p.VirtualVoices = vi;
                if (proj.TryGetProperty("realVoices", out v) && v.TryGetInt32(out vi)) p.RealVoices = vi;
                if (proj.TryGetProperty("disableAudio", out v) && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.False)) p.DisableAudio = v.GetBoolean();
                if (proj.TryGetProperty("spatializerPlugin", out v) && v.ValueKind == JsonValueKind.String) p.SpatializerPlugin = v.GetString() ?? "";
                if (proj.TryGetProperty("ambisonicDecoderPlugin", out v) && v.ValueKind == JsonValueKind.String) p.AmbisonicDecoderPlugin = v.GetString() ?? "";
            }
            if (root.TryGetProperty("configuration", out var cfg) && cfg.ValueKind == JsonValueKind.Object)
            {
                var c = result.Configuration;
                if (cfg.TryGetProperty("speakerMode", out var v) && v.TryGetInt32(out var vi)) c.SpeakerMode = vi;
                if (cfg.TryGetProperty("dspBufferSize", out v) && v.TryGetInt32(out vi)) c.DspBufferSize = vi;
                if (cfg.TryGetProperty("sampleRate", out v) && v.TryGetInt32(out vi)) c.SampleRate = vi;
                if (cfg.TryGetProperty("numRealVoices", out v) && v.TryGetInt32(out vi)) c.NumRealVoices = vi;
                if (cfg.TryGetProperty("numVirtualVoices", out v) && v.TryGetInt32(out vi)) c.NumVirtualVoices = vi;
            }
            if (root.TryGetProperty("device", out var dv) && (dv.ValueKind == JsonValueKind.True || dv.ValueKind == JsonValueKind.False))
                result.Device = dv.GetBoolean();
            if (root.TryGetProperty("driverCapabilities", out var dc) && dc.TryGetInt32(out var dci))
                result.DriverCapabilities = dci;
            if (root.TryGetProperty("activeSpeakerMode", out var sm) && sm.TryGetInt32(out var smi))
                result.ActiveSpeakerMode = smi;
            return result;
        }

        SettingsJson Query()
        {
            if (!Native.IsReady)
            {
                if (Native.CallOverride == null)
                    return DefaultStandaloneSettings();
                try
                {
                    return ParseSettingsJson(Native.Call("audio-settings", "{}"));
                }
                catch
                {
                    return DefaultStandaloneSettings();
                }
            }
            return ParseSettingsJson(Native.Call("audio-settings", "{}"));
        }

        internal override bool ImportClip(ulong handle, string guid, out AudioClipInfo info)
        {
            info = default;
            var fn = Native.Api.AudioImportClip;
            if (!Native.IsReady || fn == null) return false;
            var bytes = Encoding.UTF8.GetBytes(guid);
            fixed (byte* p = bytes)
            fixed (AudioClipInfo* i = &info)
                return fn(handle, p, bytes.Length, i) == 0;
        }

        internal override bool LoadClipData(ulong handle)
        {
            if (handle == 0) return false;
            if (!Native.IsReady && Native.CallOverride == null) return Native.IsReady;
            try
            {
                var json = Native.Call("audio-load-clip", "{\"handle\":" + handle + "}");
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("ok", out var ok) && ok.GetBoolean();
            }
            catch (Exception e)
            {
                Debug.LogError($"Unbound: failed to load audio clip data (handle {handle}): {e.Message}");
                return false;
            }
        }

        internal override bool UnloadClipData(ulong handle)
        {
            if (handle == 0 || (!Native.IsReady && Native.CallOverride == null)) return false;
            try
            {
                var json = Native.Call("audio-unload-clip", "{\"handle\":" + handle + "}");
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.TryGetProperty("unloaded", out var unloaded) && unloaded.GetBoolean();
            }
            catch (Exception e)
            {
                Debug.LogError($"Unbound: failed to unload audio clip data (handle {handle}): {e.Message}");
                return false;
            }
        }

        internal override bool DecodeClip(ulong handle, ReadOnlySpan<byte> data, int audioType, bool headerOnly, out AudioClipInfo info)
        {
            info = default;
            var fn = Native.Api.AudioDecodeClip;
            if (!Native.IsReady || fn == null) return false;
            fixed (byte* p = data)
            fixed (AudioClipInfo* i = &info)
                return fn(handle, p, data.Length, audioType, headerOnly ? 1 : 0, i) == 0;
        }

        internal override void CreateClip(ulong handle, int frames, int channels, int frequency, bool stream)
        {
            var fn = Native.Api.AudioCreateClip;
            if (Native.IsReady && fn != null) fn(handle, frames, channels, frequency, stream ? 1 : 0);
        }

        internal override bool ClipData(ulong handle, int offsetFrames, Span<float> data, bool write)
        {
            var fn = Native.Api.AudioClipData;
            if (!Native.IsReady || fn == null) return false;
            fixed (float* p = data)
                return fn(handle, offsetFrames, p, data.Length, write ? 1 : 0) != 0;
        }

        internal override void ReleaseClip(ulong handle)
        {
            var fn = Native.Api.AudioReleaseClip;
            if (handle != 0 && Native.IsReady && fn != null) fn(handle);
        }

        internal override void UpdateSource(ulong handle, ref AudioSourcePacket packet)
        {
            var fn = Native.Api.AudioUpdateSource;
            if (!Native.IsReady || fn == null) return;
            int result;
            fixed (AudioSourcePacket* p = &packet) result = fn(handle, p);
            if (result < 0) Debug.LogError(MultichannelUnsupportedMessage);
        }

        internal override bool Command(ulong handle, in AudioSourceCommand command)
        {
            var fn = Native.Api.AudioSourceCommand;
            if (!Native.IsReady || fn == null) return false;
            var c = command;
            int result = fn(handle, &c);
            if (result < 0) throw new NotSupportedException(MultichannelUnsupportedMessage);
            return result > 0;
        }

        internal override AudioSourceState State(ulong handle)
        {
            var fn = Native.Api.AudioSourceState;
            if (!Native.IsReady || fn == null) return default;
            AudioSourceState state;
            fn(handle, &state);
            return state;
        }

        internal override void ReleaseSource(ulong handle)
        {
            var fn = Native.Api.AudioReleaseSource;
            if (handle != 0 && Native.IsReady && fn != null) fn(handle);
        }

        internal override void UpdateGroup(ulong handle, float gain, float pitch)
        {
            var fn = Native.Api.AudioUpdateGroup;
            if (Native.IsReady && fn != null) fn(handle, gain, pitch);
        }

        internal override void UpdateGroup(UnityEngine.Audio.AudioMixerGroup group)
        {
            if (!Native.IsReady)
            {
                UpdateGroup(group.m_Handle, group.EffectiveGain(0), group.EffectivePitch(0));
                return;
            }
            var configurationJson = group.DspConfigurationJson(); // Registers the parent before its child.
            UpdateGroup(group.m_Handle, group.EffectiveGain(0), group.EffectivePitch(0));
            Native.Call("audio-mixer-group", configurationJson);
        }

        internal override AudioStatus Frame(in AudioFramePacket frame)
        {
            var fn = Native.Api.AudioFrame;
            if (!Native.IsReady || fn == null) return default;
            var f = frame;
            AudioStatus status;
            fn(&f, &status);
            return status;
        }

        internal override double DspTime
        {
            get
            {
                var fn = Native.Api.AudioDspTime;
                return Native.IsReady && fn != null ? fn() : 0.0;
            }
        }

        internal override void AdvanceClock(double realDelta)
        {
            var fn = Native.Api.AudioAdvance;
            if (Native.IsReady && fn != null) fn(realDelta);
        }

        internal override bool OutputData(ulong handle, int channel, Span<float> data, int window)
        {
            var fn = Native.Api.AudioOutputData;
            if (!Native.IsReady || fn == null) return false;
            fixed (float* p = data)
                return fn(handle, channel, p, data.Length, window) != 0;
        }

        internal override ProjectAudioSettings ProjectSettings => m_Project ??= Query().Project ?? new ProjectAudioSettings();

        internal override AudioConfiguration Configuration
        {
            get
            {
                var c = Query().Configuration;
                return new AudioConfiguration
                {
                    speakerMode = (AudioSpeakerMode)c.SpeakerMode,
                    dspBufferSize = c.DspBufferSize,
                    sampleRate = c.SampleRate,
                    numRealVoices = c.NumRealVoices,
                    numVirtualVoices = c.NumVirtualVoices,
                };
            }
        }

        internal override AudioSpeakerMode DriverCapabilities => (AudioSpeakerMode)Query().DriverCapabilities;
        internal override AudioSpeakerMode ActiveSpeakerMode => (AudioSpeakerMode)Query().ActiveSpeakerMode;

        internal override bool Reset(AudioConfiguration configuration)
        {
            if (!Native.IsReady && Native.CallOverride == null) return false;
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string finishTail = Compat.AudioResetCaptureTailMeasured ? "true" : "false";
            string request = string.Create(
                inv,
                $"{{\"speakerMode\":{(int)configuration.speakerMode},\"dspBufferSize\":{configuration.dspBufferSize},\"sampleRate\":{configuration.sampleRate},\"numRealVoices\":{configuration.numRealVoices},\"numVirtualVoices\":{configuration.numVirtualVoices},\"finishCaptureBuffer\":{finishTail}}}");
            using var doc = JsonDocument.Parse(Native.Call("audio-reset", request));
            return doc.RootElement.GetProperty("ok").GetBoolean();
        }

        internal override void InstallCallback()
        {
            var fn = Native.Api.AudioSetCallback;
            if (Native.IsReady && fn != null) fn((delegate* unmanaged<int, ulong, float*, int, int, long, void>)&AudioFilters.Invoke);
        }

        internal override bool SupportsGlobalListener => true;
        internal override bool SupportsLazySourceHandle => true;

        internal override bool MicrophoneSupported => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

        internal override string[] MicrophoneDevices()
        {
            if (!Native.IsReady) return Array.Empty<string>();
            return ParseStringArray(Native.Call("audio-mic-devices", "{}"));
        }

        internal override void MicrophoneGetDeviceCaps(string deviceName, out int minFreq, out int maxFreq)
        {
            if (!Native.IsReady)
            {
                minFreq = 0;
                maxFreq = 0;
                return;
            }
            var req = SingleStringArg("deviceName", deviceName);
            using var doc = JsonDocument.Parse(Native.Call("audio-mic-caps", req));
            minFreq = doc.RootElement.GetProperty("minFreq").GetInt32();
            maxFreq = doc.RootElement.GetProperty("maxFreq").GetInt32();
        }

        internal override bool MicrophoneStart(string deviceName, bool loop, int lengthSec, int frequency, ulong clipHandle, out int channels, out int frames, out string error)
        {
            if (!Native.IsReady)
            {
                channels = 0;
                frames = 0;
                error = "Microphone recording is not available on this standalone host";
                return false;
            }
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            string devJson = deviceName != null ? "\"" + JsonEncodedText.Encode(deviceName) + "\"" : "null";
            string req = string.Create(
                inv,
                $"{{\"deviceName\":{devJson},\"loop\":{(loop ? "true" : "false")},\"lengthSec\":{lengthSec},\"frequency\":{frequency},\"clipHandle\":{clipHandle}}}");
            using var doc = JsonDocument.Parse(Native.Call("audio-mic-start", req));
            var root = doc.RootElement;
            if (root.GetProperty("ok").GetBoolean())
            {
                channels = root.GetProperty("channels").GetInt32();
                frames = root.GetProperty("frames").GetInt32();
                error = null;
                return true;
            }
            channels = 0;
            frames = 0;
            error = root.TryGetProperty("error", out var err) ? err.GetString() : "Microphone recording failed";
            return false;
        }

        internal override void MicrophoneEnd(string deviceName)
        {
            if (!Native.IsReady) return;
            Native.Call("audio-mic-end", SingleStringArg("deviceName", deviceName));
        }

        static int CallWithUtf8Device(string deviceName, delegate* unmanaged<byte*, int, int> fn)
        {
            if (!Native.IsReady || fn == null) return 0;
            if (string.IsNullOrEmpty(deviceName))
                return fn(null, 0);
            int maxBytes = System.Text.Encoding.UTF8.GetMaxByteCount(deviceName.Length);
            if (maxBytes <= 256)
            {
                Span<byte> buf = stackalloc byte[256];
                int len = System.Text.Encoding.UTF8.GetBytes(deviceName, buf);
                fixed (byte* ptr = buf)
                    return fn(ptr, len);
            }
            var heap = System.Text.Encoding.UTF8.GetBytes(deviceName);
            fixed (byte* ptr = heap)
                return fn(ptr, heap.Length);
        }

        internal override bool MicrophoneIsRecording(string deviceName) =>
            CallWithUtf8Device(deviceName, Native.Api.AudioMicIsRecording) != 0;

        internal override bool MicrophoneIsAnyRecording()
        {
            var fn = Native.Api.AudioMicIsAnyRecording;
            return Native.IsReady && fn != null && fn() != 0;
        }

        internal override int MicrophoneGetPosition(string deviceName) =>
            CallWithUtf8Device(deviceName, Native.Api.AudioMicPosition);

        internal override string[] SpatializerPluginNames()
        {
            if (!Native.IsReady) return Array.Empty<string>();
            return ParseStringArray(Native.Call("audio-spatializer-names", "{}"));
        }

        internal override string SpatializerPluginName()
        {
            if (!Native.IsReady) return "";
            var json = Native.Call("audio-spatializer-name", "{}");
            if (string.IsNullOrEmpty(json)) return "";
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.String ? (doc.RootElement.GetString() ?? "") : "";
        }

        internal override bool SetSpatializerPluginName(string name)
        {
            if (!Native.IsReady) return false;
            using var doc = JsonDocument.Parse(Native.Call("audio-spatializer-set", SingleStringArg("name", name)));
            return doc.RootElement.GetProperty("ok").GetBoolean();
        }

        internal override void SourceSetSpatialize(ulong handle, bool spatialize)
        {
            var fn = Native.Api.AudioSourceSetSpatialize;
            if (Native.IsReady && fn != null) fn(handle, spatialize ? 1 : 0);
        }

        internal override bool SetSpatializerFloat(ulong handle, int index, float value)
        {
            var fn = Native.Api.AudioSetSpatializerFloat;
            return Native.IsReady && fn != null && fn(handle, index, value) != 0;
        }

        internal override bool GetSpatializerFloat(ulong handle, int index, out float value)
        {
            var fn = Native.Api.AudioGetSpatializerFloat;
            if (!Native.IsReady || fn == null) { value = 0f; return false; }
            float v = 0f;
            bool ok = fn(handle, index, &v) != 0;
            value = ok ? v : 0f;
            return ok;
        }

        internal override bool SetAmbisonicDecoderFloat(ulong handle, int index, float value)
        {
            var fn = Native.Api.AudioSetAmbisonicFloat;
            return Native.IsReady && fn != null && fn(handle, index, value) != 0;
        }

        internal override bool GetAmbisonicDecoderFloat(ulong handle, int index, out float value)
        {
            var fn = Native.Api.AudioGetAmbisonicFloat;
            if (!Native.IsReady || fn == null) { value = 0f; return false; }
            float v = 0f;
            bool ok = fn(handle, index, &v) != 0;
            value = ok ? v : 0f;
            return ok;
        }

        int m_MixerPluginCacheEpoch = -1;
        string[] m_CachedMixerEffectNames;
        readonly Dictionary<string, NativeAudioParamDef[]> m_CachedMixerEffectParams = new Dictionary<string, NativeAudioParamDef[]>(StringComparer.Ordinal);
        readonly Dictionary<string, bool> m_CachedMixerEffectSidechain = new Dictionary<string, bool>(StringComparer.Ordinal);

        void SyncMixerPluginCache()
        {
            int epoch = NativePlugins.AudioPluginEpoch;
            if (m_MixerPluginCacheEpoch == epoch) return;
            m_MixerPluginCacheEpoch = epoch;
            m_CachedMixerEffectNames = null;
            m_CachedMixerEffectParams.Clear();
            m_CachedMixerEffectSidechain.Clear();
        }

        internal override string[] MixerEffectNames()
        {
            if (!Native.IsReady) return Array.Empty<string>();
            SyncMixerPluginCache();
            return m_CachedMixerEffectNames ??= ParseStringArray(Native.Call("audio-mixer-effect-names", "{}"));
        }

        internal override NativeAudioParamDef[] MixerEffectParams(string name)
        {
            if (!Native.IsReady || string.IsNullOrEmpty(name)) return null;
            SyncMixerPluginCache();
            if (m_CachedMixerEffectParams.TryGetValue(name, out var cached)) return cached;
            var json = Native.Call("audio-mixer-effect-params", SingleStringArg("name", name));
            NativeAudioParamDef[] defs = null;
            if (!string.IsNullOrEmpty(json) && json != "null")
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    int count = doc.RootElement.GetArrayLength();
                    defs = new NativeAudioParamDef[count];
                    int i = 0;
                    foreach (var w in doc.RootElement.EnumerateArray())
                    {
                        defs[i++] = new NativeAudioParamDef
                        {
                            Name = w.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : "",
                            Description = w.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : "",
                            Units = w.TryGetProperty("units", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : "",
                            DisplayScale = BitConverter.UInt32BitsToSingle(w.TryGetProperty("displayScaleBits", out var ds) ? ds.GetUInt32() : 0u),
                            DisplayExponent = BitConverter.UInt32BitsToSingle(w.TryGetProperty("displayExponentBits", out var de) ? de.GetUInt32() : 0u),
                            MinRange = BitConverter.UInt32BitsToSingle(w.TryGetProperty("minRangeBits", out var mn) ? mn.GetUInt32() : 0u),
                            MaxRange = BitConverter.UInt32BitsToSingle(w.TryGetProperty("maxRangeBits", out var mx) ? mx.GetUInt32() : 0u),
                            DefaultValue = BitConverter.UInt32BitsToSingle(w.TryGetProperty("defaultValueBits", out var dv) ? dv.GetUInt32() : 0u),
                        };
                    }
                }
            }
            m_CachedMixerEffectParams[name] = defs;
            return defs;
        }

        internal override bool MixerEffectCanBeSidechainTarget(string name)
        {
            if (!Native.IsReady || string.IsNullOrEmpty(name)) return false;
            SyncMixerPluginCache();
            if (m_CachedMixerEffectSidechain.TryGetValue(name, out var cached)) return cached;
            using var doc = JsonDocument.Parse(Native.Call("audio-mixer-effect-sidechain", SingleStringArg("name", name)));
            bool ok = doc.RootElement.GetProperty("ok").GetBoolean();
            m_CachedMixerEffectSidechain[name] = ok;
            return ok;
        }

        internal override unsafe bool GetMixerEffectFloatBuffer(ulong groupHandle, string effectId, string name, float[] data)
        {
            if (!Native.IsReady || Native.Api.AudioMixerEffectGetFloatBuffer == null
                || data == null || data.Length == 0
                || string.IsNullOrEmpty(effectId) || string.IsNullOrEmpty(name))
                return false;
            int idMax = Encoding.UTF8.GetMaxByteCount(effectId.Length);
            int nameMax = Encoding.UTF8.GetMaxByteCount(name.Length);
            byte[] idRented = null, nameRented = null;
            Span<byte> idBuf = idMax <= 256 ? stackalloc byte[256] : (idRented = System.Buffers.ArrayPool<byte>.Shared.Rent(idMax));
            Span<byte> nameBuf = nameMax <= 256 ? stackalloc byte[256] : (nameRented = System.Buffers.ArrayPool<byte>.Shared.Rent(nameMax));
            try
            {
                int idLen = Encoding.UTF8.GetBytes(effectId, idBuf);
                int nameLen = Encoding.UTF8.GetBytes(name, nameBuf);
                fixed (byte* idPtr = idBuf)
                fixed (byte* namePtr = nameBuf)
                fixed (float* dataPtr = data)
                {
                    return Native.Api.AudioMixerEffectGetFloatBuffer(groupHandle, idPtr, idLen, namePtr, nameLen, dataPtr, data.Length) != 0;
                }
            }
            finally
            {
                if (idRented != null) System.Buffers.ArrayPool<byte>.Shared.Return(idRented);
                if (nameRented != null) System.Buffers.ArrayPool<byte>.Shared.Return(nameRented);
            }
        }
    }

    /// <summary>
    /// The managed twin of the native mixer's virtual device, for tests: the same play states,
    /// positions, scheduling and clock in whole DSP buffers, without mixing samples (no
    /// spatialization, doppler or output data).
    /// </summary>
    internal sealed class VirtualAudioBackend : AudioBackend
    {
        internal bool EnableLazySourceHandle;
        internal override bool SupportsLazySourceHandle => EnableLazySourceHandle;

        // Unity 6000.0.71f1, tests/projects/audiopitch configuration controls.
        const int MaximumMeasuredDspBuffer = 8192;
        sealed class Clip
        {
            internal int Channels, Frequency, Frames;
            internal float[] Samples;
            internal string BackingGuid;
            internal bool SamplesLoaded;
            internal bool Stream;
            internal bool StreamingInput;
            internal bool DisallowsNegativePitch;
        }

        struct CompletedVoice
        {
            internal long End;
            internal int StreamToken;
            internal bool StreamReleased;
        }

        sealed class Voice
        {
            internal ulong Clip;
            internal double Position;
            internal long StartAt;
            internal long EndAt = long.MaxValue;
            internal bool Paused;
            internal int StreamToken;
        }

        sealed class Source
        {
            internal AudioSourcePacket Params;
            /// <summary>The filter descriptors, copied out of the packet.</summary>
            internal AudioFilterDescriptor[] Filters = Array.Empty<AudioFilterDescriptor>();
            internal Voice Main;
            internal readonly List<Voice> OneShots = new List<Voice>();
            internal CompletedVoice? CompletedMain;
            internal readonly List<CompletedVoice> CompletedShots = new List<CompletedVoice>();
            internal double Pending;
            internal double SavedSeek;
            internal bool TwoDInput = true;
            internal VirtualAudioPlugin SpatializerDsp;
            internal float[] SpatializerValues;
            internal float[] AmbisonicValues;
        }

        internal sealed class VirtualAudioPlugin
        {
            internal string Name;
            internal bool IsSpatializer;
            internal bool IsAmbisonic;
            internal bool IsSidechainTarget;
            internal NativeAudioParamDef[] ParamDefs;
            internal (float Min, float Max, float Default)[] Parameters;
            internal Func<string, float[], bool> FloatBufferHandler;
        }

        readonly List<VirtualAudioPlugin> m_VirtualPlugins = new List<VirtualAudioPlugin>();
        string m_SelectedSpatializer;
        string m_SelectedAmbisonic;

        internal void RegisterVirtualAudioPlugin(string name, bool isSpatializer, bool isAmbisonic, params (float Min, float Max, float Default)[] parameters)
        {
            if (string.IsNullOrEmpty(name) || m_VirtualPlugins.Exists(p => p.Name == name)) return;
            m_VirtualPlugins.Add(new VirtualAudioPlugin { Name = name, IsSpatializer = isSpatializer, IsAmbisonic = isAmbisonic, Parameters = parameters ?? Array.Empty<(float, float, float)>() });
        }

        internal void RegisterVirtualMixerPlugin(string name, bool isSidechainTarget, NativeAudioParamDef[] paramDefs, Func<string, float[], bool> floatBufferHandler = null)
        {
            if (string.IsNullOrEmpty(name) || m_VirtualPlugins.Exists(p => p.Name == name)) return;
            var defs = paramDefs ?? Array.Empty<NativeAudioParamDef>();
            var ranges = new (float, float, float)[defs.Length];
            for (int i = 0; i < defs.Length; i++) ranges[i] = (defs[i].MinRange, defs[i].MaxRange, defs[i].DefaultValue);
            m_VirtualPlugins.Add(new VirtualAudioPlugin
            {
                Name = name,
                IsSidechainTarget = isSidechainTarget,
                ParamDefs = defs,
                Parameters = ranges,
                FloatBufferHandler = floatBufferHandler,
            });
        }

        VirtualAudioPlugin FindVirtualSpatializer(string name) =>
            string.IsNullOrEmpty(name) ? null : m_VirtualPlugins.Find(p => p.IsSpatializer && p.Name == name);

        VirtualAudioPlugin ActiveVirtualSpatializer() =>
            FindVirtualSpatializer(m_SelectedSpatializer ?? Project.SpatializerPlugin);

        VirtualAudioPlugin ActiveVirtualAmbisonic()
        {
            var name = m_SelectedAmbisonic ?? Project.AmbisonicDecoderPlugin;
            return string.IsNullOrEmpty(name) ? null : m_VirtualPlugins.Find(p => p.IsAmbisonic && p.Name == name);
        }

        readonly Dictionary<ulong, Clip> m_Clips = new Dictionary<ulong, Clip>();
        readonly Dictionary<ulong, Source> m_Sources = new Dictionary<ulong, Source>();
        readonly Dictionary<ulong, (float Gain, float Pitch)> m_Groups = new Dictionary<ulong, (float, float)>();
        AudioConfiguration m_Configuration = new AudioConfiguration
        {
            speakerMode = AudioSpeakerMode.Stereo, dspBufferSize = 1024, sampleRate = 48000, numRealVoices = 32, numVirtualVoices = 512,
        };
        long m_Frames;
        double m_Owed;
        bool m_ListenerPaused;

        internal ProjectAudioSettings Project = new ProjectAudioSettings();
        /// <summary>Clips "imported" by GUID (tests register them here).</summary>
        internal readonly Dictionary<string, (AudioClipInfo Info, float[] Samples)> Assets = new Dictionary<string, (AudioClipInfo, float[])>();

        internal VirtualAudioBackend(int sampleRate = 48000, int bufferSize = 1024)
        {
            m_Configuration.sampleRate = sampleRate;
            m_Configuration.dspBufferSize = bufferSize;
        }

        long FrameOf(double seconds) => (long)Math.Round(Math.Max(0, seconds) * m_Configuration.sampleRate);

        internal override bool ImportClip(ulong handle, string guid, out AudioClipInfo info)
        {
            if (!Assets.TryGetValue(guid, out var asset))
            {
                info = default;
                return false;
            }
            info = asset.Info;
            m_Clips[handle] = new Clip
            {
                Channels = info.Channels,
                Frequency = info.Frequency,
                Frames = info.Frames,
                Samples = Array.Empty<float>(),
                BackingGuid = guid,
                SamplesLoaded = info.Frames <= 0,
                StreamingInput = info.LoadType == 2,
                DisallowsNegativePitch = info.LoadType != 0 && info.CompressionFormat != 0,
            };
            return true;
        }

        bool IsClipInUse(ulong handle)
        {
            foreach (var source in m_Sources.Values)
            {
                if (source.Main != null && source.Main.Clip == handle) return true;
                for (int i = 0; i < source.OneShots.Count; i++)
                    if (source.OneShots[i].Clip == handle) return true;
            }
            return false;
        }

        internal override bool LoadClipData(ulong handle)
        {
            if (!m_Clips.TryGetValue(handle, out var clip)) return false;
            if (clip.Stream || clip.SamplesLoaded || clip.Frames <= 0 || clip.BackingGuid == null) return true;
            if (!Assets.TryGetValue(clip.BackingGuid, out var asset)) return false;
            clip.Samples = asset.Samples != null ? (float[])asset.Samples.Clone() : Array.Empty<float>();
            clip.SamplesLoaded = true;
            return true;
        }

        internal override bool UnloadClipData(ulong handle)
        {
            if (IsClipInUse(handle)) return false;
            if (!m_Clips.TryGetValue(handle, out var clip) || clip.BackingGuid == null) return false;
            if (clip.Samples.Length > 0) clip.Samples = Array.Empty<float>();
            clip.SamplesLoaded = false;
            return true;
        }

        internal long ClipSampleBytes(ulong handle) =>
            m_Clips.TryGetValue(handle, out var clip) && clip.Samples != null ? (long)clip.Samples.Length * sizeof(float) : 0L;

        internal long TotalClipSampleBytes()
        {
            long total = 0;
            foreach (var clip in m_Clips.Values)
                if (clip.Samples != null) total += (long)clip.Samples.Length * sizeof(float);
            return total;
        }

        /// <summary>Decodes downloaded files (tests set it): their info and samples, or null.</summary>
        internal Func<byte[], int, bool, (AudioClipInfo Info, float[] Samples)?> Downloads;

        internal override bool DecodeClip(ulong handle, ReadOnlySpan<byte> data, int audioType, bool headerOnly, out AudioClipInfo info)
        {
            info = default;
            if (Downloads?.Invoke(data.ToArray(), audioType, headerOnly) is not { } decoded) return false;
            info = decoded.Info;
            if (!headerOnly)
                m_Clips[handle] = new Clip { Channels = info.Channels, Frequency = info.Frequency, Frames = info.Frames, Samples = decoded.Samples };
            return true;
        }

        internal override void CreateClip(ulong handle, int frames, int channels, int frequency, bool stream) =>
            m_Clips[handle] = new Clip { Channels = channels, Frequency = frequency, Frames = frames, Samples = stream ? Array.Empty<float>() : new float[frames * channels], Stream = stream };

        internal override bool ClipData(ulong handle, int offsetFrames, Span<float> data, bool write)
        {
            if (!m_Clips.TryGetValue(handle, out var clip) || clip.Stream) return false;
            if (!clip.SamplesLoaded && clip.BackingGuid != null && clip.Frames > 0)
                LoadClipData(handle);
            if (clip.Samples.Length == 0) return false;
            int total = clip.Samples.Length;
            int start = offsetFrames % Math.Max(1, clip.Frames) * clip.Channels;
            for (int i = 0; i < data.Length; i++)
            {
                int at = (start + i) % total;
                if (write) clip.Samples[at] = data[i];
                else data[i] = clip.Samples[at];
            }
            return true;
        }

        internal override void ReleaseClip(ulong handle)
        {
            var dead = new List<int>();
            foreach (var kv in m_MicRecordings)
                if (kv.Value.ClipHandle == handle) dead.Add(kv.Key);
            foreach (var id in dead) m_MicRecordings.Remove(id);
            m_Clips.Remove(handle);
        }

        Source SourceOf(ulong handle)
        {
            if (!m_Sources.TryGetValue(handle, out var source))
                m_Sources[handle] = source = new Source { Params = new AudioSourcePacket { Volume = 1, Pitch = 1, Priority = 128 } };
            return source;
        }

        unsafe static bool TwoDInput(in AudioSourcePacket packet)
        {
            if (!(packet.SpatialBlend <= 0f)) return false;
            if (packet.SpatialBlendCurve != null)
                for (int i = 0; i < packet.CurveLength; i++)
                    if (!(packet.SpatialBlendCurve[i] <= 0f)) return false;
            return true;
        }

        bool RejectsMultichannel(Source source, ulong handle)
        {
            return Compat.AudioMultichannelVoicesMeasured
                && m_Clips.TryGetValue(handle, out var clip) && clip.Channels > 2
                && (clip.Channels > MaxMeasuredInputChannels
                    || (!source.TwoDInput && ActiveSpeakerMode == AudioSpeakerMode.Prologic));
        }

        internal override void UpdateSource(ulong handle, ref AudioSourcePacket packet)
        {
            var copy = packet;
            var source = SourceOf(handle);
            unsafe
            {
                copy.RolloffCurve = null;
                copy.SpatialBlendCurve = null;
                copy.SpreadCurve = null;
                // As the native mixer: the descriptors are copied now, a refused set keeps the
                // previous one, and the rest of the packet applies either way.
                var error = CopyFilters(packet, out var filters);
                if (error == null) source.Filters = filters;
                else FilterRejections.Add(error);
                copy.FilterCount = source.Filters.Length;
                copy.Filters = null;
            }
            source.Params = copy;
            source.TwoDInput = TwoDInput(packet);
            bool rejected = false;
            if (source.Main != null && RejectsMultichannel(source, source.Main.Clip))
            {
                int token = source.Main.StreamToken;
                source.Main = null;
                source.CompletedMain = null;
                source.Pending = 0;
                source.SavedSeek = 0;
                if (token != 0) AudioClip.ReleaseStreamBufferForToken(token);
                rejected = true;
            }
            int retained = 0;
            for (int i = 0; i < source.OneShots.Count; i++)
            {
                var voice = source.OneShots[i];
                if (RejectsMultichannel(source, voice.Clip))
                {
                    if (voice.StreamToken != 0) AudioClip.ReleaseStreamBufferForToken(voice.StreamToken);
                    rejected = true;
                }
                else source.OneShots[retained++] = voice;
            }
            source.OneShots.RemoveRange(retained, source.OneShots.Count - retained);
            if (rejected) Debug.LogError(MultichannelUnsupportedMessage);
        }

        /// <summary>Why packets' filter descriptors were refused (tests).</summary>
        internal readonly List<string> FilterRejections = new List<string>();

        /// <summary>Filter chain reconnections requested of this backend (tests).</summary>
        internal int ComponentResets;

        /// <summary>A source's last packet, with its pointers cleared (tests).</summary>
        internal AudioSourcePacket ParamsOf(ulong handle) =>
            m_Sources.TryGetValue(handle, out var source) ? source.Params : default;

        /// <summary>A source's filter descriptors, as last accepted (tests).</summary>
        internal AudioFilterDescriptor[] FiltersOf(ulong handle) =>
            m_Sources.TryGetValue(handle, out var source) ? source.Filters : Array.Empty<AudioFilterDescriptor>();

        /// <summary>The native mixer's checks on a packet's descriptors (decode_descriptors in
        /// crates/unbound-runtime/src/audio/mixer.rs); null when they are valid.</summary>
        internal static unsafe string CopyFilters(in AudioSourcePacket p, out AudioFilterDescriptor[] filters)
        {
            filters = Array.Empty<AudioFilterDescriptor>();
            if (p.FilterCount < 0 || p.FilterCount > AudioFilterDescriptor.MaxPerSource) return "filter count " + p.FilterCount + " is outside 0.." + AudioFilterDescriptor.MaxPerSource;
            if (p.FilterCount == 0) return null;
            if (p.Filters == null) return "filter descriptors are null";
            if ((ulong)p.Filters % 8 != 0) return "filter descriptors are misaligned";
            var copy = new ReadOnlySpan<AudioFilterDescriptor>(p.Filters, p.FilterCount).ToArray();
            bool generator = p.Clip == 0 && (p.Flags & AudioSourceFlags.Filter) != 0;
            for (int i = 0; i < copy.Length; i++)
            {
                var f = copy[i];
                if (!AudioFilterKind.Supported(f.Kind)) return "unsupported filter kind " + f.Kind;
                if ((f.Stage & ~(AudioFilterStage.AfterScripts | AudioFilterStage.Bypassed)) != 0) return "invalid filter stage " + f.Stage;
                if (generator && f.Stage == AudioFilterStage.BeforeScripts) return "a filter component above a clipless OnAudioFilterRead generator is unsupported";
                if (!float.IsFinite(f.Cutoff) || !float.IsFinite(f.Resonance) || !float.IsFinite(f.Delay)
                    || !float.IsFinite(f.Decay) || !float.IsFinite(f.DryMix) || !float.IsFinite(f.WetMix)) return "filter parameters must be finite";
                for (int j = 0; j < AudioFilterDescriptor.ReverbCount; j++)
                    if (!float.IsFinite(f.Reverb[j])) return "filter parameters must be finite";
                for (int j = 0; j < i; j++)
                    if (copy[j].Id == f.Id) return "duplicate filter component " + f.Id;
            }
            filters = copy;
            return null;
        }

        internal override bool Command(ulong handle, in AudioSourceCommand command)
        {
            var source = SourceOf(handle);
            bool rejected = command.Kind == AudioCommandKind.Play ? RejectsMultichannel(source, source.Params.Clip)
                : command.Kind == AudioCommandKind.PlayOneShot && RejectsMultichannel(source, command.Clip);
            if (command.Kind == AudioCommandKind.UnPause)
            {
                rejected |= source.Main != null && RejectsMultichannel(source, source.Main.Clip);
                for (int i = 0; i < source.OneShots.Count; i++) rejected |= RejectsMultichannel(source, source.OneShots[i].Clip);
            }
            if (rejected) throw new NotSupportedException(MultichannelUnsupportedMessage);
            long now = m_Frames;
            long Start(double time) => time < 0 ? now + FrameOf(-time) : Math.Max(now, FrameOf(time));
            switch (command.Kind)
            {
                case AudioCommandKind.Play:
                {
                    if (source.Main != null && source.Main.Paused)
                    {
                        source.Main.Paused = false;
                        if (command.StreamToken != 0) source.Main.StreamToken = command.StreamToken;
                        foreach (var v in source.OneShots) v.Paused = false;
                        return true;
                    }
                    if (!m_Clips.TryGetValue(source.Params.Clip, out var clip))
                    {
                        source.Main = null;
                        return false;
                    }
                    source.CompletedMain = null;
                    double position = Compat.StreamingClipBufferLifetimeMeasured
                        ? Math.Clamp(source.Pending, 0, clip.Frames)
                        : source.Pending;
                    source.Pending = 0;
                    float effPitch = Compat.StreamingClipBufferLifetimeMeasured && clip.DisallowsNegativePitch && source.Params.Pitch < 0f ? 0f : source.Params.Pitch;
                    if (position == 0 && effPitch < 0 && !clip.Stream) position = clip.Frames;
                    source.Main = new Voice { Clip = source.Params.Clip, Position = position, StartAt = Start(command.Time), StreamToken = command.StreamToken };
                    break;
                }
                case AudioCommandKind.Stop:
                    source.Main = null;
                    source.CompletedMain = null;
                    source.OneShots.Clear();
                    source.CompletedShots.Clear();
                    source.Pending = 0;
                    source.SavedSeek = 0;
                    break;
                case AudioCommandKind.StopMain:
                    source.Main = null;
                    source.CompletedMain = null;
                    source.Pending = 0;
                    source.SavedSeek = 0;
                    break;
                case AudioCommandKind.Pause:
                    if (source.Main != null) source.Main.Paused = true;
                    foreach (var v in source.OneShots) v.Paused = true;
                    break;
                case AudioCommandKind.UnPause:
                    if (source.Main != null) source.Main.Paused = false;
                    foreach (var v in source.OneShots) v.Paused = false;
                    break;
                case AudioCommandKind.PlayOneShot:
                    if (!m_Clips.TryGetValue(command.Clip, out var shot)) return false;
                    float shotPitch = Compat.StreamingClipBufferLifetimeMeasured && shot.DisallowsNegativePitch && source.Params.Pitch < 0f ? 0f : source.Params.Pitch;
                    source.OneShots.Add(new Voice { Clip = command.Clip, Position = shotPitch < 0 && !shot.Stream ? shot.Frames : 0, StartAt = now, StreamToken = command.StreamToken });
                    source.CompletedShots.EnsureCapacity(source.CompletedShots.Count + source.OneShots.Count);
                    break;
                case AudioCommandKind.Seek:
                {
                    ulong clipHandle = source.Main?.Clip ?? source.Params.Clip;
                    double frames = m_Clips.TryGetValue(clipHandle, out var c) ? c.Frames : 0;
                    double position = Math.Clamp(command.Time, 0, frames);
                    if (Compat.StreamingClipBufferLifetimeMeasured) source.SavedSeek = position;
                    if (source.Main != null) source.Main.Position = position;
                    else source.Pending = position;
                    break;
                }
                case AudioCommandKind.SetScheduledStart:
                    if (source.Main != null && now < source.Main.StartAt) source.Main.StartAt = Start(command.Time);
                    break;
                case AudioCommandKind.SetScheduledEnd:
                    if (source.Main != null) source.Main.EndAt = FrameOf(command.Time);
                    break;
                case AudioCommandKind.ResetComponents:
                    ComponentResets++;
                    break;
                default: return false;
            }
            return true;
        }

        internal override AudioSourceState State(ulong handle)
        {
            if (!m_Sources.TryGetValue(handle, out var source)) return default;
            var state = new AudioSourceState
            {
                OneShots = source.OneShots.Count + source.CompletedShots.Count,
                HasChannel = source.Main != null || (source.CompletedMain is { StreamReleased: false }) ? 1 : 0,
                Position = source.Pending,
            };
            if (source.Main != null)
            {
                state.Main = source.Main.Paused ? AudioVoiceState.Paused : m_Frames < source.Main.StartAt ? AudioVoiceState.Scheduled : AudioVoiceState.Playing;
                state.Position = source.Main.Position;
            }
            return state;
        }

        internal override void ReleaseSource(ulong handle) => m_Sources.Remove(handle);

        internal override void UpdateGroup(ulong handle, float gain, float pitch) => m_Groups[handle] = (gain, pitch);

        internal float GroupGain(ulong handle) => m_Groups.TryGetValue(handle, out var g) ? g.Gain : 1f;

        /// <summary>The last frame packet (tests; its pointers are stale after the call).</summary>
        internal AudioFramePacket LastFrame;

        internal override AudioStatus Frame(in AudioFramePacket frame)
        {
            LastFrame = frame;
            m_ListenerPaused = (frame.Flags & AudioFrameFlags.Paused) != 0;
            bool measured = Compat.StreamingClipBufferLifetimeMeasured;
            foreach (var source in m_Sources.Values)
            {
                int keepShots = 0;
                for (int i = 0; i < source.CompletedShots.Count; i++)
                {
                    var shot = source.CompletedShots[i];
                    if (!shot.StreamReleased && m_Frames >= shot.End)
                    {
                        shot.StreamReleased = true;
                        if (shot.StreamToken != 0) AudioClip.ReleaseStreamBufferForToken(shot.StreamToken);
                    }
                    if (m_Frames <= shot.End) source.CompletedShots[keepShots++] = shot;
                }
                source.CompletedShots.RemoveRange(keepShots, source.CompletedShots.Count - keepShots);
                if (source.CompletedMain is { } main)
                {
                    if (m_Frames >= main.End)
                    {
                        if (!main.StreamReleased)
                        {
                            main.StreamReleased = true;
                            source.Pending = measured ? source.SavedSeek : 0;
                            if (main.StreamToken != 0) AudioClip.ReleaseStreamBufferForToken(main.StreamToken);
                        }
                        else if (!measured)
                        {
                            source.Pending = 0;
                        }
                    }
                    source.CompletedMain = m_Frames > main.End ? null : main;
                }
            }
            int rate = m_Configuration.sampleRate, buffer = Math.Max(1, m_Configuration.dspBufferSize);
            return new AudioStatus { DspTime = DspTime, SampleRate = rate, BufferSize = buffer, SpeakerMode = (int)m_Configuration.speakerMode, RealVoices = m_Configuration.numRealVoices };
        }

        internal override void AdvanceClock(double realDelta)
        {
            int rate = m_Configuration.sampleRate, buffer = Math.Max(1, m_Configuration.dspBufferSize);
            m_Owed += Math.Max(0, realDelta);
            long buffers = (long)Math.Floor(m_Owed * rate / buffer);
            if (buffers > 0)
            {
                if (Compat.StreamingClipBufferLifetimeMeasured)
                {
                    for (long i = 0; i < buffers; i++)
                    {
                        if (!HasActiveVoice())
                        {
                            m_Frames += (buffers - i) * buffer;
                            break;
                        }
                        Advance(buffer);
                    }
                }
                else
                {
                    Advance(buffers * buffer);
                }
                m_Owed -= (double)(buffers * buffer) / rate;
            }
        }

        bool HasActiveVoice()
        {
            foreach (var source in m_Sources.Values)
                if (source.Main != null || source.OneShots.Count > 0)
                    return true;
            return false;
        }

        void Advance(long n)
        {
            long t0 = m_Frames, t1 = m_Frames + n;
            bool measured = Compat.StreamingClipBufferLifetimeMeasured;
            foreach (var source in m_Sources.Values)
            {
                if (m_ListenerPaused && (source.Params.Flags & AudioSourceFlags.IgnoreListenerPause) == 0) continue;
                float groupPitch = m_Groups.TryGetValue(source.Params.Group, out var g) ? g.Pitch : 1f;
                bool loop = (source.Params.Flags & AudioSourceFlags.Loop) != 0;
                if (source.Main != null && AdvanceVoice(source.Main, t0, t1, source.Params.Pitch, groupPitch, loop, measured))
                {
                    var finished = source.Main;
                    source.Main = null;
                    if (measured)
                    {
                        source.Pending = finished.Position;
                        source.CompletedMain = new CompletedVoice { End = t1, StreamToken = finished.StreamToken };
                    }
                    else
                    {
                        source.Pending = 0;
                        if (finished.StreamToken != 0) AudioClip.ReleaseStreamBufferForToken(finished.StreamToken);
                    }
                }
                int keep = 0;
                for (int i = 0; i < source.OneShots.Count; i++)
                {
                    var shot = source.OneShots[i];
                    if (AdvanceVoice(shot, t0, t1, source.Params.Pitch, groupPitch, false, measured))
                    {
                        if (measured)
                            source.CompletedShots.Add(new CompletedVoice { End = t1, StreamToken = shot.StreamToken });
                        else if (shot.StreamToken != 0)
                            AudioClip.ReleaseStreamBufferForToken(shot.StreamToken);
                    }
                    else
                    {
                        source.OneShots[keep++] = shot;
                    }
                }
                source.OneShots.RemoveRange(keep, source.OneShots.Count - keep);
            }
            m_Frames = t1;
        }

        /// <summary>True when the voice finished within [t0, t1).</summary>
        bool AdvanceVoice(Voice voice, long t0, long t1, float sourcePitch, float groupPitch, bool loop, bool measured)
        {
            if (!m_Clips.TryGetValue(voice.Clip, out var clip) || clip.Frames == 0) return true;
            if (voice.Paused) return false;
            float effSourcePitch = measured && clip.DisallowsNegativePitch && sourcePitch < 0f ? 0f : sourcePitch;
            double pitch = effSourcePitch * groupPitch;
            long from = Math.Max(t0, voice.StartAt), to = Math.Min(t1, voice.EndAt);
            double step = pitch * clip.Frequency / m_Configuration.sampleRate;
            if (to > from)
            {
                voice.Position += step * (to - from);
                if (voice.Position >= clip.Frames || voice.Position < 0)
                {
                    if (!loop)
                    {
                        voice.Position = Math.Clamp(voice.Position, 0, clip.Frames);
                        return true;
                    }
                    voice.Position = ((voice.Position % clip.Frames) + clip.Frames) % clip.Frames;
                }
            }
            return voice.EndAt < t1;
        }

        internal override double DspTime => (double)m_Frames / m_Configuration.sampleRate;

        internal override bool OutputData(ulong handle, int channel, Span<float> data, int window)
        {
            data.Clear();
            return handle == 0 || m_Sources.ContainsKey(handle);
        }

        internal override ProjectAudioSettings ProjectSettings => Project;

        internal override AudioConfiguration Configuration => m_Configuration;
        // Without the native backend there is no device: a stereo driver, as the native virtual
        // device's default. The rule mirrors active_speaker_mode in audio/mod.rs for that driver.
        internal override AudioSpeakerMode DriverCapabilities => AudioSpeakerMode.Stereo;
        internal override AudioSpeakerMode ActiveSpeakerMode =>
            m_Configuration.speakerMode > AudioSpeakerMode.Stereo && m_Configuration.speakerMode != AudioSpeakerMode.Prologic
                ? AudioSpeakerMode.Stereo : m_Configuration.speakerMode;

        internal override bool Reset(AudioConfiguration configuration)
        {
            double seconds = DspTime;
            m_Configuration = configuration;
            if (m_Configuration.sampleRate <= 0) m_Configuration.sampleRate = 48000;
            if (m_Configuration.dspBufferSize <= 0) m_Configuration.dspBufferSize = 1024;
            if (Compat.AudioSurroundEffectsMeasured) m_Configuration.dspBufferSize = Math.Min(m_Configuration.dspBufferSize, MaximumMeasuredDspBuffer);
            m_Frames = FrameOf(seconds);
            foreach (var source in m_Sources.Values)
            {
                source.Main = null;
                source.CompletedMain = null;
                source.OneShots.Clear();
                source.CompletedShots.Clear();
                source.Pending = 0;
                source.SavedSeek = 0;
                source.SpatializerDsp = null;
                source.SpatializerValues = null;
            }
            m_MicRecordings.Clear();
            return true;
        }

        internal override void InstallCallback() { }

        // ------------------------------------------------------------------ virtual microphone
        internal sealed class VirtualMicRecording
        {
            internal ulong ClipHandle;
            internal bool Loop;
            internal int Frames;
            internal int Position;
        }

        /// <summary>Virtual input devices for unit tests (empty by default, like a headless host without audio input).</summary>
        internal bool VirtualMicSupported = true;
        internal override bool MicrophoneSupported => VirtualMicSupported;
        internal readonly List<string> VirtualMicDevices = new List<string>();
        internal readonly Dictionary<int, VirtualMicRecording> m_MicRecordings = new Dictionary<int, VirtualMicRecording>();

        int ResolveVirtualMicId(string deviceName)
        {
            if (Project.DisableAudio || VirtualMicDevices.Count == 0) return -1;
            if (string.IsNullOrEmpty(deviceName)) return 0;
            return VirtualMicDevices.IndexOf(deviceName);
        }

        internal override string[] MicrophoneDevices() =>
            Project.DisableAudio ? Array.Empty<string>() : VirtualMicDevices.ToArray();

        internal override void MicrophoneGetDeviceCaps(string deviceName, out int minFreq, out int maxFreq)
        {
            minFreq = 0;
            maxFreq = 0;
        }

        internal override bool MicrophoneStart(string deviceName, bool loop, int lengthSec, int frequency, ulong clipHandle, out int channels, out int frames, out string error)
        {
            int id = ResolveVirtualMicId(deviceName);
            if (id < 0)
            {
                channels = 0;
                frames = 0;
                error = "Couldn't acquire device ID for device name " + deviceName;
                return false;
            }
            long total = (long)lengthSec * frequency;
            if (total <= 0 || total > int.MaxValue)
            {
                channels = 0;
                frames = 0;
                error = "Recording buffer size out of range";
                return false;
            }
            channels = 1;
            frames = (int)total;
            CreateClip(clipHandle, frames, channels, frequency, stream: false);
            m_MicRecordings[id] = new VirtualMicRecording { ClipHandle = clipHandle, Loop = loop, Frames = frames, Position = 0 };
            error = null;
            return true;
        }

        internal override void MicrophoneEnd(string deviceName)
        {
            int id = ResolveVirtualMicId(deviceName);
            if (id >= 0) m_MicRecordings.Remove(id);
        }

        internal override bool MicrophoneIsRecording(string deviceName)
        {
            int id = ResolveVirtualMicId(deviceName);
            return id >= 0 && m_MicRecordings.ContainsKey(id);
        }

        internal override bool MicrophoneIsAnyRecording() => m_MicRecordings.Count > 0;

        internal override int MicrophoneGetPosition(string deviceName)
        {
            int id = ResolveVirtualMicId(deviceName);
            return id >= 0 && m_MicRecordings.TryGetValue(id, out var rec) ? rec.Position : 0;
        }

        /// <summary>Advances a virtual microphone recording in unit tests, matching native ring semantics.</summary>
        internal void AdvanceVirtualMic(string deviceName, ReadOnlySpan<float> samples)
        {
            int id = ResolveVirtualMicId(deviceName);
            if (id < 0 || !m_MicRecordings.TryGetValue(id, out var rec)) return;
            if (!m_Clips.TryGetValue(rec.ClipHandle, out var clip) || clip.Samples == null) { m_MicRecordings.Remove(id); return; }
            int cap = Math.Min(rec.Frames, clip.Samples.Length);
            int src = 0;
            while (src < samples.Length)
            {
                int take = Math.Min(samples.Length - src, cap - rec.Position);
                samples.Slice(src, take).CopyTo(clip.Samples.AsSpan(rec.Position, take));
                src += take;
                rec.Position += take;
                if (rec.Position >= cap)
                {
                    rec.Position = 0;
                    if (!rec.Loop)
                    {
                        m_MicRecordings.Remove(id);
                        return;
                    }
                }
            }
        }

        internal override string[] SpatializerPluginNames()
        {
            var list = new List<string>();
            foreach (var p in m_VirtualPlugins)
                if (p.IsSpatializer) list.Add(p.Name);
            return list.ToArray();
        }

        internal override string SpatializerPluginName() => ActiveVirtualSpatializer()?.Name ?? "";

        internal override bool SetSpatializerPluginName(string name)
        {
            if (string.IsNullOrEmpty(name))
            {
                m_SelectedSpatializer = "";
                return true;
            }
            if (FindVirtualSpatializer(name) == null) return false;
            m_SelectedSpatializer = name;
            return true;
        }

        void EnsureVirtualSpatializer(Source source)
        {
            if ((source.Params.Flags & AudioSourceFlags.Spatialize) == 0) return;
            if (source.SpatializerDsp != null) return;
            var def = ActiveVirtualSpatializer();
            if (def == null) return;
            source.SpatializerDsp = def;
            source.SpatializerValues = new float[def.Parameters.Length];
            for (int i = 0; i < def.Parameters.Length; i++) source.SpatializerValues[i] = def.Parameters[i].Default;
        }

        internal override void SourceSetSpatialize(ulong handle, bool spatialize)
        {
            var source = SourceOf(handle);
            if (spatialize)
            {
                source.Params.Flags |= AudioSourceFlags.Spatialize;
                EnsureVirtualSpatializer(source);
            }
            else
            {
                source.Params.Flags &= ~AudioSourceFlags.Spatialize;
                source.SpatializerDsp = null;
                source.SpatializerValues = null;
            }
        }

        internal override bool SetSpatializerFloat(ulong handle, int index, float value)
        {
            var source = SourceOf(handle);
            EnsureVirtualSpatializer(source);
            if (source.SpatializerDsp == null || index < 0 || index >= source.SpatializerValues.Length) return false;
            var p = source.SpatializerDsp.Parameters[index];
            source.SpatializerValues[index] = p.Min <= p.Max ? Math.Clamp(value, p.Min, p.Max) : value;
            return true;
        }

        internal override bool GetSpatializerFloat(ulong handle, int index, out float value)
        {
            value = 0f;
            var source = SourceOf(handle);
            EnsureVirtualSpatializer(source);
            if (source.SpatializerDsp == null || index < 0 || index >= source.SpatializerValues.Length) return false;
            value = source.SpatializerValues[index];
            return true;
        }

        internal override bool SetAmbisonicDecoderFloat(ulong handle, int index, float value)
        {
            var def = ActiveVirtualAmbisonic();
            if (def == null || index < 0 || index >= def.Parameters.Length) return false;
            var source = SourceOf(handle);
            if (source.AmbisonicValues == null || source.AmbisonicValues.Length < def.Parameters.Length)
            {
                int prev = source.AmbisonicValues?.Length ?? 0;
                Array.Resize(ref source.AmbisonicValues, def.Parameters.Length);
                for (int i = prev; i < def.Parameters.Length; i++) source.AmbisonicValues[i] = float.PositiveInfinity;
            }
            source.AmbisonicValues[index] = value;
            return true;
        }

        internal override bool GetAmbisonicDecoderFloat(ulong handle, int index, out float value)
        {
            value = 0f;
            var def = ActiveVirtualAmbisonic();
            if (def == null || index < 0 || index >= def.Parameters.Length) return false;
            if (!m_Sources.TryGetValue(handle, out var source) || source.AmbisonicValues == null || index >= source.AmbisonicValues.Length) return false;
            float v = source.AmbisonicValues[index];
            if (!(v < float.PositiveInfinity)) return false;
            value = v;
            return true;
        }

        internal readonly Dictionary<ulong, Dictionary<string, string>> m_GroupEffectKinds = new Dictionary<ulong, Dictionary<string, string>>();
        internal int GroupUpdateCount;
        internal bool FailNextGroupUpdate;

        internal override void UpdateGroup(UnityEngine.Audio.AudioMixerGroup group)
        {
            GroupUpdateCount++;
            if (FailNextGroupUpdate)
            {
                FailNextGroupUpdate = false;
                throw new InvalidOperationException("Simulated group sync failure");
            }
            base.UpdateGroup(group);
            if (group != null && group.m_Handle != 0)
            {
                if (!m_GroupEffectKinds.TryGetValue(group.m_Handle, out var map))
                    m_GroupEffectKinds[group.m_Handle] = map = new Dictionary<string, string>(StringComparer.Ordinal);
                map.Clear();
                foreach (var e in group.m_Effects)
                    if (!string.IsNullOrEmpty(e.m_EffectId)) map[e.m_EffectId] = e.m_EffectName;
            }
        }

        internal override string[] MixerEffectNames()
        {
            var list = new List<string>();
            foreach (var p in m_VirtualPlugins)
                if (!p.IsSpatializer && !p.IsAmbisonic) list.Add(p.Name);
            return list.ToArray();
        }

        internal override NativeAudioParamDef[] MixerEffectParams(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            var p = m_VirtualPlugins.Find(x => !x.IsSpatializer && !x.IsAmbisonic && x.Name == name);
            if (p == null) return null;
            return p.ParamDefs ?? Array.Empty<NativeAudioParamDef>();
        }

        internal override bool MixerEffectCanBeSidechainTarget(string name)
        {
            if (name == "Receive" || name == "Duck Volume") return true;
            var p = m_VirtualPlugins.Find(x => !x.IsSpatializer && !x.IsAmbisonic && x.Name == name);
            return p != null && p.IsSidechainTarget;
        }

        internal override bool GetMixerEffectFloatBuffer(ulong groupHandle, string effectId, string name, float[] data)
        {
            if (data == null || string.IsNullOrEmpty(effectId) || string.IsNullOrEmpty(name)) return false;
            if (!m_GroupEffectKinds.TryGetValue(groupHandle, out var map) || !map.TryGetValue(effectId, out var kind))
                return false;
            var p = m_VirtualPlugins.Find(x => x.Name == kind);
            return p?.FloatBufferHandler?.Invoke(name, data) ?? false;
        }
    }
}
