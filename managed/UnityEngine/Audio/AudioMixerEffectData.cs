using System;
using System.Collections.Generic;
using System.Text.Json;
using UnityEngine;
using UnityEngine.Audio;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>Extracts <see cref="AudioMixerEffectData"/> from a runtime or Editor mixer effect
    /// without adding non-Unity interfaces to <c>UnityEditor.Audio.AudioMixerEffectController</c>.</summary>
    internal static class AudioMixerEffectAdapters
    {
        internal static Func<Object, AudioMixerEffectData> Extract = static o => (o as RuntimeAudioMixerEffect)?.Data;
        internal static Func<Type, bool> IsEffectType = static t => t == typeof(RuntimeAudioMixerEffect);
    }

    /// <summary>Standalone runtime representation of an AudioMixer effect (<c>classID: 244</c>)
    /// when <c>UnityEditor.CoreModule</c> is not loaded; desktop/Editor overrides classID 244 with
    /// <c>UnityEditor.Audio.AudioMixerEffectController</c>.</summary>
    [ClassId(244)]
    internal sealed class RuntimeAudioMixerEffect : Object
    {
        internal readonly AudioMixerEffectData Data;

        internal RuntimeAudioMixerEffect() => Data = new AudioMixerEffectData(this);

        internal void ReadSerialized(YNode body, IReferenceResolver resolver) => Data.ReadSerialized(body, resolver);
    }

    /// <summary>Runtime state and DSP configuration of a mixer group effect (<c>classID: 244</c>).</summary>
    internal sealed class AudioMixerEffectData
    {
        internal readonly Object Owner;
        internal string m_EffectName;
        internal string m_EffectId;
        internal bool m_Bypass, m_EnableWetMix;
        internal string m_MixLevelGuid;
        internal AudioMixerEffectData m_SendTarget;
        internal readonly Dictionary<string, string> m_ParameterGuids = new Dictionary<string, string>(StringComparer.Ordinal);
        internal readonly List<string> m_Parameters = new List<string>();

        internal AudioMixerEffectData(Object owner = null) => Owner = owner;

        internal bool IsSend() => m_EffectName == "Send";
        internal bool IsReceive() => m_EffectName == "Receive";
        internal bool IsDuckVolume() => m_EffectName == DuckVolume;
        internal bool IsAttenuation() => m_EffectName == "Attenuation";

        internal string Parameter(string name) => m_ParameterGuids.TryGetValue(name, out var guid) ? guid : null;

        internal const string SfxReverb = "SFX Reverb";
        internal static readonly string[] SfxReverbParameters = {
            "Dry Level", "Room", "Room HF", "Decay Time", "Decay HF Ratio", "Reflections", "Reflect Delay",
            "Reverb", "Reverb Delay", "Diffusion", "Density", "HF Reference", "Room LF", "LF Reference" };
        internal static readonly float[] SfxReverbDefaults = {
            0f, -10000f, 0f, 1f, 0.5f, -10000f, 0.02f, 0f, 0.04f, 100f, 100f, 5000f, 0f, 250f };
        internal const string DuckVolume = "Duck Volume";
        internal static readonly string[] DuckParameters = {
            "Threshold", "Ratio", "Attack Time", "Release Time", "Make-up Gain", "Knee", "Sidechain Mix" };
        internal static readonly float[] DuckDefaults = { -10f, 2f, 0.1f, 0.3f, 0f, 10f, 1f };
        static readonly float[] DuckMinimums = { -80f, 0.2f, 0f, 0f, -80f, 0f, 0f };
        static readonly float[] DuckMaximums = { 0f, 10f, 10f, 10f, 40f, 50f, 1f };
        internal const string Compressor = "Compressor";
        internal const string ParamEq = "ParamEQ";
        internal const string PitchShifter = "Pitch Shifter";
        internal static readonly string[] PitchShifterParameters = { "Pitch", "FFT size", "Overlap", "Max channels" };
        static readonly float[] PitchShifterDefaults = { 1f, 1024f, 4f, 0f };
        static readonly float[] PitchShifterMinimums = { 0.5f, 256f, 1f, 0f };
        static readonly float[] PitchShifterMaximums = { 2f, 4096f, 32f, 16f };
        static readonly AudioSpeakerMode[] PitchShifterSpeakerModes = { AudioSpeakerMode.Mono, AudioSpeakerMode.Stereo,
            AudioSpeakerMode.Quad, AudioSpeakerMode.Surround, AudioSpeakerMode.Mode5point1, AudioSpeakerMode.Mode7point1 };
        internal const string Normalize = "Normalize";
        internal static readonly string[] NormalizeParameters = { "Fade in time", "Lowest volume", "Maximum amp" };
        static readonly float[] NormalizeDefaults = { 5000f, 0.1f, 20f };
        static readonly float[] NormalizeMinimums = { 0f, 0f, 0f };
        static readonly float[] NormalizeMaximums = { 20000f, 1f, 100000f };
        internal const string Flange = "Flange";
        internal static readonly string[] FlangeParameters = { "Drymix", "Wetmix", "Depth", "Rate" };
        static readonly float[] FlangeDefaults = { 0.45f, 0.55f, 1f, 0.1f };
        static readonly float[] FlangeMinimums = { 0f, 0f, 0.01f, 0f };
        static readonly float[] FlangeMaximums = { 1f, 1f, 1f, 20f };
        internal const string Chorus = "Chorus";
        internal static readonly string[] ChorusParameters = { "Dry mix", "Wet mix tap 1", "Wet mix tap 2", "Wet mix tap 3", "Delay", "Rate", "Depth", "Feedback" };
        static readonly float[] ChorusDefaults = { 0.5f, 0.5f, 0.5f, 0.5f, 40f, 0.8f, 0.03f, 0f };
        static readonly float[] ChorusMinimums = { 0f, 0f, 0f, 0f, 0f, 0f, 0f, -1f };
        static readonly float[] ChorusMaximums = { 1f, 1f, 1f, 1f, 100f, 20f, 1f, 1f };
        internal const string Distortion = "Distortion";
        static readonly string[] DistortionParameters = { "Level" };
        static readonly float[] DistortionDefaults = { 0.5f }, DistortionMinimums = { 0f }, DistortionMaximums = { 1f };
        internal static readonly string[] CompressorParameters = { "Threshold", "Attack", "Release", "Make up gain" };
        static readonly float[] CompressorDefaults = { 0f, 50f, 50f, 0f };
        static readonly float[] CompressorMinimums = { -60f, 10f, 20f, 0f };
        static readonly float[] CompressorMaximums = { 0f, 200f, 1000f, 30f };
        internal static readonly string[] ParamEqParameters = { "Center freq", "Octave range", "Frequency gain" };
        static readonly float[] ParamEqDefaults = { 8000f, 1f, 1f };
        static readonly float[] ParamEqMinimums = { 20f, 0.2f, 0.05f };
        static readonly float[] ParamEqMaximums = { 22000f, 5f, 3f };
        internal const float MaximumStaticWetDb = 30f;

        static readonly (string Name, bool Wet, bool StaticWet, float MaxWetDb)[] EffectKinds = {
            ("Attenuation", false, false, 0), ("Lowpass", false, false, 0),
            ("Highpass", false, false, 0), ("Echo", false, false, 0),
            (SfxReverb, true, false, 0), ("Send", false, false, 0),
            ("Receive", false, false, 0), (DuckVolume, false, false, 0),
            (Compressor, false, false, 0), (ParamEq, false, false, 0),
            ("Lowpass Simple", false, false, 0), ("Highpass Simple", false, false, 0),
            (Distortion, true, true, MaximumStaticWetDb), (Chorus, true, true, MaximumStaticWetDb),
            (Flange, true, true, MaximumStaticWetDb), (Normalize, true, true, MaximumStaticWetDb),
            (PitchShifter, true, true, MaximumStaticWetDb) };

        internal static (bool Supported, bool Wet, bool StaticWet, float MaxWetDb) Rule(string kind)
        {
            foreach (var rule in EffectKinds)
                if (rule.Name == kind) return (true, rule.Wet, rule.StaticWet,
                    kind == SfxReverb && Compat.AudioSurroundEffectsMeasured ? MaximumStaticWetDb : rule.MaxWetDb);
            return (false, false, false, 0);
        }

        internal static float CutoffDefault(string effect) => effect == "Highpass Simple" ? 1000f : 5000f;

        internal static (string[], float[], float[], float[]) Ranges(string effect) =>
            effect == Compressor ? (CompressorParameters, CompressorDefaults, CompressorMinimums, CompressorMaximums)
            : effect == ParamEq ? (ParamEqParameters, ParamEqDefaults, ParamEqMinimums, ParamEqMaximums)
            : effect == PitchShifter ? (PitchShifterParameters, PitchShifterDefaults, PitchShifterMinimums, PitchShifterMaximums)
            : effect == Normalize ? (NormalizeParameters, NormalizeDefaults, NormalizeMinimums, NormalizeMaximums)
            : effect == Flange ? (FlangeParameters, FlangeDefaults, FlangeMinimums, FlangeMaximums)
            : effect == Chorus ? (ChorusParameters, ChorusDefaults, ChorusMinimums, ChorusMaximums)
            : effect == Distortion ? (DistortionParameters, DistortionDefaults, DistortionMinimums, DistortionMaximums)
            : (null, null, null, null);

        float[] Values(AudioMixer mixer)
        {
            var (names, defaults, minimums, maximums) = Ranges(m_EffectName);
            var v = new float[names.Length];
            for (int i = 0; i < v.Length; i++)
            {
                v[i] = Parameter(names[i]) is string guid ? mixer.Value(guid) : defaults[i];
                if (Compat.MixerCompressorParametersMeasured && m_EffectName == Compressor)
                {
                    if (!float.IsFinite(v[i])) throw new NotSupportedException("AudioMixer Compressor " + names[i] + " must be finite");
                    v[i] = Mathf.Clamp(v[i], minimums[i], maximums[i]);
                }
                else if (!(v[i] >= minimums[i] && v[i] <= maximums[i]))
                    throw new NotSupportedException("AudioMixer " + m_EffectName + " " + names[i] + " " + v[i] + " is outside the Editor's range " + minimums[i] + " to " + maximums[i]);
            }
            return v;
        }
        internal void WriteNativePluginConfiguration(Utf8JsonWriter w, AudioMixer mixer, NativeAudioParamDef[] defs)
        {
            var values = new float[defs.Length];
            for (int i = 0; i < defs.Length; i++)
            {
                float v = Parameter(defs[i].Name) is string guid ? mixer.Value(guid) : defs[i].DefaultValue;
                if (!float.IsFinite(v))
                    throw new NotSupportedException("AudioMixer " + m_EffectName + " " + defs[i].Name + " must be finite");
                values[i] = v;
            }
            w.WriteStartObject();
            w.WritePropertyName("params");
            w.WriteStartArray();
            for (int i = 0; i < values.Length; i++) w.WriteNumberValue(values[i]);
            w.WriteEndArray();
            w.WriteBoolean("measured", Compat.AudioSpatializerPluginsMeasured);
            w.WriteEndObject();
        }
        internal void WriteCompressorConfiguration(Utf8JsonWriter w, AudioMixer mixer)
        {
            var v = Values(mixer);
            w.WriteStartObject();
            w.WriteNumber("threshold", v[0]);
            w.WriteNumber("attack", v[1]);
            w.WriteNumber("release", v[2]);
            w.WriteNumber("makeupGain", v[3]);
            w.WriteEndObject();
        }

        void RequireMeasured(bool measured)
        {
            if (!measured) throw new NotSupportedException("AudioMixer " + m_EffectName + " is measured only for " + Compat.MeasuredFamilies);
        }

        internal void RequireMeasuredOutput()
        {
            var config = AudioSettings.GetConfiguration();
            var mode = MeasuredOutputMode(config);
            bool layout = mode == AudioSpeakerMode.Stereo || (Compat.AudioSurroundEffectsMeasured
                && (mode == AudioSpeakerMode.Mono || MeasuredSpeakerOutput(mode)));
            bool standard = (config.sampleRate == 48000 || config.sampleRate == 44100) && config.dspBufferSize == 1024;
            if (!layout || !(standard || AdditionalMeasuredOutput(config, mode)))
                throw new NotSupportedException("AudioMixer " + m_EffectName + " is measured only at 48000/44100 Hz with 1024-frame stereo output or measured mono/surround output, or the additional measured output settings");
        }

        static AudioSpeakerMode MeasuredOutputMode(AudioConfiguration config)
        {
            var mode = AudioBackend.Current.ActiveSpeakerMode;
            if (Compat.AudioSurroundEffectsMeasured && mode == AudioSpeakerMode.Prologic
                && (config.sampleRate == 48000 || config.sampleRate == 44100) && config.dspBufferSize == 1024)
                return AudioSpeakerMode.Stereo;
            return mode;
        }

        static readonly int[] AdditionalOutputRates = { 32000, 44100, 48000, 96000 };
        static readonly int[] AdditionalOutputBuffers = { 32, 64, 128, 256, 340, 480, 512, 1024, 2048, 4096, 8192 };
        static bool MeasuredSpeakerOutput(AudioSpeakerMode mode) => mode == AudioSpeakerMode.Stereo
            || mode == AudioSpeakerMode.Quad || mode == AudioSpeakerMode.Surround
            || mode == AudioSpeakerMode.Mode5point1 || mode == AudioSpeakerMode.Mode7point1;

        static bool AdditionalMeasuredOutput(AudioConfiguration config, AudioSpeakerMode mode)
        {
            if (!Compat.AudioSurroundEffectsMeasured || !MeasuredSpeakerOutput(mode)) return false;
            return Array.IndexOf(AdditionalOutputRates, config.sampleRate) >= 0
                && Array.IndexOf(AdditionalOutputBuffers, config.dspBufferSize) >= 0
                && !(config.sampleRate == 32000 && config.dspBufferSize == 340)
                && !(config.sampleRate == 48000 && config.dspBufferSize == 256);
        }

        internal float DistortionConfiguration(AudioMixer mixer)
        {
            RequireMeasured(Compat.DistortionMeasured);
            float value = Parameter("Level") is string guid ? mixer.Value(guid) : 0.5f;
            if (!float.IsFinite(value)) throw new NotSupportedException("AudioMixer Distortion Level must be finite");
            return Mathf.Clamp01(value);
        }
        // Unity 6000.0.71f1 captures retain exposed values and clamp only the DSP inputs.
        internal void WritePitchShifterConfiguration(Utf8JsonWriter w, AudioMixer mixer)
        {
            RequireMeasured(Compat.MixerPitchShifterMeasured);
            var v = new float[4];
            for (int i = 0; i < v.Length; i++)
            {
                v[i] = Parameter(PitchShifterParameters[i]) is string guid ? mixer.Value(guid) : PitchShifterDefaults[i];
                if (!float.IsFinite(v[i])) throw new NotSupportedException("AudioMixer Pitch Shifter " + PitchShifterParameters[i] + " must be finite");
            }
            int fftSize = 256;
            while (fftSize < v[1] && fftSize < 4096) fftSize *= 2;
            int maxChannels = (int)Mathf.Clamp(v[3], PitchShifterMinimums[3], PitchShifterMaximums[3]);
            var config = AudioSettings.GetConfiguration();
            var mode = MeasuredOutputMode(config);
            bool standard = (config.sampleRate == 48000 || config.sampleRate == 44100)
                && Array.IndexOf(PitchShifterSpeakerModes, mode) >= 0
                && (config.dspBufferSize == 256 || config.dspBufferSize == 512 || config.dspBufferSize == 1024 || config.dspBufferSize == 2048);
            if (!(standard || AdditionalMeasuredOutput(config, mode)))
                throw new NotSupportedException("AudioMixer Pitch Shifter is measured only at 48000/44100 Hz with 256/512/1024/2048-frame mono, stereo, quad, 5.0, 5.1 or 7.1 output, or the additional measured output settings");
            w.WriteStartObject();
            w.WriteNumber("pitch", Mathf.Clamp(v[0], 0.5f, 2f));
            w.WriteNumber("fft_size", fftSize);
            w.WriteNumber("max_channels", maxChannels);
            w.WriteEndObject();
        }
        internal void WriteNormalizeConfiguration(Utf8JsonWriter w, AudioMixer mixer)
        {
            RequireMeasured(Compat.MixerNormalizeMeasured);
            var v = new float[3];
            for (int i = 0; i < v.Length; i++)
            {
                float value = Parameter(NormalizeParameters[i]) is string guid ? mixer.Value(guid) : NormalizeDefaults[i];
                if (!float.IsFinite(value)) throw new NotSupportedException("AudioMixer Normalize " + NormalizeParameters[i] + " must be finite");
                v[i] = Mathf.Clamp(value, NormalizeMinimums[i], NormalizeMaximums[i]);
            }
            RequireMeasuredOutput();
            w.WriteStartObject();
            w.WriteNumber("fade", v[0]);
            w.WriteNumber("lowest", v[1]);
            w.WriteNumber("maximum", v[2]);
            w.WriteEndObject();
        }
        internal void WriteFlangeConfiguration(Utf8JsonWriter w, AudioMixer mixer)
        {
            RequireMeasured(Compat.ModulatedDelayMeasured);
            var v = new float[4];
            for (int i = 0; i < v.Length; i++)
            {
                float value = Parameter(FlangeParameters[i]) is string guid ? mixer.Value(guid) : FlangeDefaults[i];
                if (!float.IsFinite(value)) throw new NotSupportedException("AudioMixer Flange " + FlangeParameters[i] + " must be finite");
                v[i] = Mathf.Clamp(value, FlangeMinimums[i], FlangeMaximums[i]);
            }
            w.WriteStartObject();
            w.WriteNumber("dry", v[0]);
            w.WriteNumber("wet", v[1]);
            w.WriteNumber("depth", v[2]);
            w.WriteNumber("rate", v[3]);
            w.WriteEndObject();
        }
        internal void WriteChorusConfiguration(Utf8JsonWriter w, AudioMixer mixer)
        {
            RequireMeasured(Compat.ModulatedDelayMeasured);
            var v = new float[7];
            for (int i = 0; i < v.Length; i++)
            {
                float value = Parameter(ChorusParameters[i]) is string guid ? mixer.Value(guid) : ChorusDefaults[i];
                if (!float.IsFinite(value)) throw new NotSupportedException("AudioMixer Chorus " + ChorusParameters[i] + " must be finite");
                v[i] = Mathf.Clamp(value, ChorusMinimums[i], ChorusMaximums[i]);
            }
            float rawDelay = Parameter("Delay") is string delayGuid ? mixer.Value(delayGuid) : ChorusDefaults[4];
            float? delay = rawDelay <= 100f ? Mathf.Max(0f, rawDelay) : null;
            w.WriteStartObject();
            w.WriteNumber("dry", v[0]);
            w.WriteNumber("wet1", v[1]);
            w.WriteNumber("wet2", v[2]);
            w.WriteNumber("wet3", v[3]);
            if (delay.HasValue) w.WriteNumber("delay", delay.Value);
            else w.WriteNull("delay");
            w.WriteNumber("rate", v[5]);
            w.WriteNumber("depth", v[6]);
            w.WriteEndObject();
        }
        internal void WriteParamEqConfiguration(Utf8JsonWriter w, AudioMixer mixer)
        {
            var v = Values(mixer);
            w.WriteStartObject();
            w.WriteNumber("center", v[0]);
            w.WriteNumber("octaves", v[1]);
            w.WriteNumber("gain", v[2]);
            w.WriteEndObject();
        }

        internal bool IsSidechain => m_EffectName == "Send" || m_EffectName == "Receive" || m_EffectName == DuckVolume;

        internal void CollectTimedSidechainChanges(AudioMixer mixer, Dictionary<string, float> target,
            AudioMixerSnapshot[] snapshots, float[] weights, HashSet<string> changing)
        {
            void Collect(string guid) { if (mixer.SnapshotTransitionChanges(guid, target, snapshots, weights)) changing.Add(guid); }
            if (m_EffectName == "Send") Collect(m_MixLevelGuid);
            else if (m_EffectName == DuckVolume)
                foreach (var name in DuckParameters) Collect(Parameter(name));
        }

        internal void WriteDuckConfiguration(Utf8JsonWriter w, AudioMixer mixer)
        {
            var v = new float[DuckParameters.Length];
            for (int i = 0; i < v.Length; i++)
            {
                string guid = Parameter(DuckParameters[i]);
                v[i] = guid != null ? mixer.Value(guid) : DuckDefaults[i];
                float minimum = DuckMinimums[i], maximum = DuckMaximums[i];
                float magnitude = Mathf.Max(Mathf.Abs(minimum), Mathf.Abs(maximum));
                float rounding = Compat.MixerTimedSidechainMeasured && guid != null && !mixer.HasDspOverride(guid)
                    ? MathF.BitIncrement(magnitude) - magnitude : 0f;
                if (!(v[i] >= minimum - rounding && v[i] <= maximum + rounding))
                    throw new NotSupportedException("AudioMixer Duck Volume " + DuckParameters[i] + " " + v[i] + " is outside the Editor's range " + DuckMinimums[i] + " to " + DuckMaximums[i]);
            }
            w.WriteStartObject();
            w.WriteNumber("threshold", v[0]);
            w.WriteNumber("ratio", v[1]);
            w.WriteNumber("attackTime", v[2]);
            w.WriteNumber("releaseTime", v[3]);
            w.WriteNumber("makeupGain", v[4]);
            w.WriteNumber("knee", v[5]);
            w.WriteNumber("sidechainMix", v[6]);
            w.WriteEndObject();
        }
        internal void WriteSfxReverbConfiguration(Utf8JsonWriter w, AudioMixer mixer)
        {
            var v = new float[SfxReverbParameters.Length];
            for (int i = 0; i < v.Length; i++)
                v[i] = Parameter(SfxReverbParameters[i]) is string guid ? mixer.Value(guid) : SfxReverbDefaults[i];
            w.WriteStartObject();
            w.WriteNumber("dryLevel", v[0]);
            w.WriteNumber("room", v[1]);
            w.WriteNumber("roomHf", v[2]);
            w.WriteNumber("decayTime", v[3]);
            w.WriteNumber("decayHfRatio", v[4]);
            w.WriteNumber("reflections", v[5]);
            w.WriteNumber("reflectDelay", v[6]);
            w.WriteNumber("reverb", v[7]);
            w.WriteNumber("reverbDelay", v[8]);
            w.WriteNumber("diffusion", v[9]);
            w.WriteNumber("density", v[10]);
            w.WriteNumber("hfReference", v[11]);
            w.WriteNumber("roomLf", v[12]);
            w.WriteNumber("lfReference", v[13]);
            w.WriteEndObject();
        }

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_EffectName = body.Str("m_EffectName");
            m_EffectId = body.Str("m_EffectID");
            m_Bypass = body.Bool("m_Bypass");
            m_EnableWetMix = body.Bool("m_EnableWetMix");
            var send = body.Ref("m_SendTarget");
            m_SendTarget = send.IsNull || resolver == null ? null
                : AudioMixerEffectAdapters.Extract(resolver.Resolve(send, typeof(Object)));
            m_ParameterGuids.Clear();
            m_Parameters.Clear();
            var mix = AudioMixerGroup.NullIfZero(body.Str("m_MixLevel"));
            m_MixLevelGuid = mix;
            if (mix != null) m_Parameters.Add(mix);
            foreach (var item in body.Get("m_Parameters")?.Seq() ?? Array.Empty<YNode>())
            {
                var guid = AudioMixerGroup.NullIfZero(item.Str("m_GUID"));
                if (guid != null)
                {
                    m_Parameters.Add(guid);
                    m_ParameterGuids[item.Str("m_ParameterName")] = guid;
                }
            }
        }
    }
}
