using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unbound.Runtime;
using UnityEngine.Audio;

namespace UnityEngine
{
    public partial class AudioBehaviour : Behaviour
    {
    }

    /// <summary>
    /// A source of sound. Its playback (the main voice <c>Play</c> starts, the one-shots) runs in the
    /// native mixer; this side holds the serialized settings, sends them when they change and its
    /// transform once per frame (PostLateUpdate.UpdateAudio), and reads the play state back.
    ///
    /// Unity's rules: playing needs an active and enabled source ("Can not play a disabled audio
    /// source"); <c>playOnAwake</c> plays whenever the source becomes active and enabled; disabling
    /// stops it; <c>Play</c> restarts a playing source and resumes a paused one; assigning another
    /// clip stops the main voice; <c>time</c> set while stopped is where the next <c>Play</c> starts.
    /// </summary>
    [ClassId(82)]
    [RequireComponent(typeof(Transform))]
    public sealed partial class AudioSource : AudioBehaviour
    {
        internal ulong m_Handle;
        internal AudioResource m_Resource;
        internal AudioClip m_Clip;
        internal AudioRandomContainerRuntime m_ContainerRuntime;
        internal AudioClip m_StreamBuffers;
        internal AudioMixerGroup m_OutputGroup;
        internal float m_Volume = 1f;
        internal float m_Pitch = 1f;
        internal bool m_Loop;
        internal bool m_Mute;
        internal bool m_PlayOnAwake = true;
        internal int m_Priority = 128;
        internal float m_PanStereo;
        internal float m_DopplerLevel = 1f;
        internal float m_MinDistance = 1f;
        internal float m_MaxDistance = 500f;
        internal AudioRolloffMode m_RolloffMode = AudioRolloffMode.Logarithmic;
        internal bool m_BypassEffects;
        internal bool m_BypassListenerEffects;
        internal bool m_BypassReverbZones;
        internal bool m_IgnoreListenerVolume;
        internal bool m_IgnoreListenerPause;
        internal bool m_Spatialize;
        internal bool m_SpatializePostEffects;
        internal AudioVelocityUpdateMode m_VelocityUpdateMode = AudioVelocityUpdateMode.Auto;
        internal GamepadSpeakerOutputType m_GamepadSpeakerOutputType = GamepadSpeakerOutputType.Speaker;
        // The distance curves; a curve of one key is the constant the matching property reads.
        internal AnimationCurve m_RolloffCurve = new AnimationCurve(new Keyframe(0f, 1f), new Keyframe(1f, 0f));
        internal AnimationCurve m_SpatialBlendCurve = new AnimationCurve(new Keyframe(0f, 0f));
        internal AnimationCurve m_SpreadCurve = new AnimationCurve(new Keyframe(0f, 0f));
        internal AnimationCurve m_ReverbZoneMixCurve = new AnimationCurve(new Keyframe(0f, 1f));

        // Each curve retains the largest key reservation since construction (componentmemory, 6000.0).
        int m_RolloffReservedKeys, m_SpatialBlendReservedKeys, m_SpreadReservedKeys, m_ReverbZoneMixReservedKeys;

        internal long ProfilerReservedCurveKeys =>
            (long)m_RolloffReservedKeys + m_SpatialBlendReservedKeys + m_SpreadReservedKeys + m_ReverbZoneMixReservedKeys;

        internal bool m_Paused;
        internal bool m_Dirty = true;
        internal bool m_CurvesDirty = true;
        internal bool m_KeepOutput;
        internal bool m_HasFilter;
        // Filter component activation (Compat.AudioComponentActivationMeasured), see
        // AudioFilterChain.UpdateActivation and docs/AUDIO.md.
        internal bool m_ComponentsInactive;
        internal bool m_LastComponentActive;
        internal bool m_ActivationPending;
        internal bool m_ReconnectOnChange;
        internal bool m_EffectsStopped;
        internal bool m_ResetComponents;
        internal bool m_ReconnectionPending;
        internal ulong m_FilterIdentity;
        internal HashSet<int> m_FilterScripts, m_NextFilterScripts;
        internal bool m_HasAudioFrame;
        internal double m_PlaybackDspTime;
        internal Vector3 m_LastPosition;
        internal Vector3 m_Velocity;
        internal Vector3 m_SampledListenerVelocity;
        AudioListenerPose m_ListenerPose = AudioListenerPose.Identity;
        Vector3 m_DopplerListenerPosition;
        internal bool m_HasLastPosition;
        // The loop the last position was sampled in (false: the frame loop).
        internal bool m_MotionInFixedStep;
        internal bool m_TrackedFixedMode;
        float[] m_RolloffTable, m_SpatialBlendTable, m_SpreadTable;
        // The filter components sent with the last packet (reused), and the chain error reported.
        internal AudioFilterDescriptor[] m_FilterTable;
        internal Dictionary<ulong, AudioFilterDescriptor> m_FilterDescriptors;
        string m_FilterChainError;
        // Last packet submitted to the native mixer for m_Handle, used to skip redundant FFI syncs.
        AudioSourcePacket m_LastPacket;
        AudioBackend m_LastPacketBackend;
        uint m_LastPacketResetGen;
        int m_LastFilterCount;
        int m_LastRolloffBits;
        bool m_LastHasRolloffScalar;
        internal bool m_HasSentPacket;
        internal bool m_DeferredClipPresent;
        int m_LastReverbMixBits;
        float m_CachedReverbSend;
        bool m_HasCachedReverbSend;

        /// <summary>Samples per distance curve sent to the mixer.</summary>
        const int CurveSamples = 64;

        public AudioSource() { }

        static AudioSource() => AudioSystem.EnsureRegistered();

        // ------------------------------------------------------------------ properties

        public float volume
        {
            get { MainThreadCheck.Check("get_volume"); return m_Volume; }
            set
            {
                MainThreadCheck.Check("set_volume");
                float clamped = Mathf.Clamp01(value);
                bool changed = m_Volume != clamped;
                m_Volume = clamped;
                m_Dirty = true;
                if (changed) UnityEditor.EditorUtility.MarkObjectDirty(this);
            }
        }

        public float pitch
        {
            get { MainThreadCheck.Check("GetPitch"); return m_Pitch; }
            set
            { MainThreadCheck.Check("SetPitch");
                if (float.IsNaN(value) || float.IsInfinity(value))
                {
                    Debug.LogWarning("Attempt to set pitch to an invalid value", this);
                    return;
                }
                if (value < 0f && Compat.StreamingClipBufferLifetimeMeasured && m_Clip != null && m_Clip.DisallowsNegativePitch)
                {
                    LogNegativePitchIgnored();
                    return;
                }
                float clamped = Mathf.Clamp(value, -3f, 3f);
                // Unity 6000.0.71f1 compares pre-clamp pitch against m_Pitch before marking dirty
                // (measured: tests/projects/prefabdirtyapi clamped.same audPitch=True).
                bool changed = m_Pitch != value;
                m_Pitch = clamped;
                m_Dirty = true;
                if (changed) UnityEditor.EditorUtility.MarkObjectDirty(this);
                if (m_ContainerRuntime != null && m_Resource is AudioRandomContainer)
                    m_ContainerRuntime.Notify(AudioRandomContainer.ChangeEventType.Pitch);
            }
        }

        internal void SetPitchWithoutNotify(float clamped)
        {
            bool changed = m_Pitch != clamped;
            m_Pitch = clamped;
            m_Dirty = true;
            if (changed) UnityEditor.EditorUtility.MarkObjectDirty(this);
        }

        void LogNegativePitchIgnored() =>
            Debug.LogWarning("Attempt to set pitch to a negative value in AudioSource::SetPitch ignored! This is only supported for AudioClips which are stored in an uncompressed format or will be decompressed at load time.", this);

        public float time
        {
            get
            { MainThreadCheck.Check("get_time");
                var clip = m_Clip;
                if (clip == null)
                {
                    if (m_Resource != null && Compat.AudioRandomContainerMeasured)
                        Debug.LogWarning("Attempting to get `time` on an audio source that has a resource that is not a clip will always return 0.", this);
                    return 0f;
                }
                if (clip.m_Frequency <= 0) return 0f;
                var state = State("get_time");
                if (Compat.StreamingClipBufferLifetimeMeasured && state.HasChannel == 0) return 0f;
                return (float)(state.Position / clip.m_Frequency);
            }
            set
            { MainThreadCheck.Check("set_time");
                var clip = m_Clip;
                if (clip == null)
                {
                    if (m_Resource != null && Compat.AudioRandomContainerMeasured)
                        Debug.LogWarning("Attempting to set `time` on an audio source that has a resource assigned that is not a clip is ignored!", this);
                    return;
                }
                if (clip.m_Frequency <= 0) return;
                Seek((double)value * clip.m_Frequency, "set_time");
            }
        }

        public int timeSamples
        {
            get
            {
                MainThreadCheck.Check("get_timeSamples");
                if (m_Clip == null)
                {
                    if (m_Resource != null && Compat.AudioRandomContainerMeasured)
                        Debug.LogWarning("Attempting to get `timeSamples` on an audio source that has a resource assigned that is not a clip is ignored!", this);
                    return 0;
                }
                return (int)State("get_timeSamples").Position;
            }
            set
            { MainThreadCheck.Check("set_timeSamples");
                if (m_Clip == null)
                {
                    if (m_Resource != null && Compat.AudioRandomContainerMeasured)
                        Debug.LogWarning("Attempting to set `timeSamples` on an audio source that has a resource assigned that is not a clip is ignored!", this);
                    return;
                }
                Seek(value, "set_timeSamples");
            }
        }

        public AudioClip clip
        {
            get { MainThreadCheck.Check("get_resource"); return m_Clip; }
            set { MainThreadCheck.Check("set_clip"); SetResource(value); }
        }

        public AudioResource resource
        {
            get { MainThreadCheck.Check("get_resource"); return m_Resource; }
            set { MainThreadCheck.Check("set_resource"); SetResource(value); }
        }

        void SetResource(AudioResource value)
        {
            if (value == null) value = null;
            if (value != null && value is not AudioClip && (value is not AudioRandomContainer || !Compat.AudioRandomContainerMeasured))
            {
                Debug.LogWarning($"Unbound: AudioSource.resource: {value.GetType().Name} is not supported; only AudioClips play.", this);
                return;
            }
            if (ReferenceEquals(m_Resource, value)) return;
            // Another resource stops the main voice (one-shots play on) and clears saved seek state.
            if (m_Handle != 0 && AudioSystem.IsCallerAllowed())
            {
                if (Compat.StreamingClipBufferLifetimeMeasured)
                {
                    AudioBackend.Current.Command(m_Handle, new AudioSourceCommand { Kind = AudioCommandKind.StopMain });
                }
                else
                {
                    var state = AudioBackend.Current.State(m_Handle);
                    if (state.Main != AudioVoiceState.None)
                        AudioBackend.Current.Command(m_Handle, new AudioSourceCommand { Kind = AudioCommandKind.StopMain });
                }
            }
            if (m_Clip != null && ReferenceEquals(m_Clip.m_StreamBufferOwner, this) && m_Clip.m_StreamBufferMain)
                m_Clip.ReleaseStreamBuffer();
            if (m_ContainerRuntime != null)
            {
                m_ContainerRuntime.Dispose();
                m_ContainerRuntime = null;
            }
            m_Paused = false;
            m_Resource = value;
            m_Clip = value as AudioClip;
            m_Dirty = true;
            if (value is AudioRandomContainer)
                AudioRandomContainerRuntime.SanitizeAudioSourcePitch(this);
        }

        public AudioMixerGroup outputAudioMixerGroup
        {
            get { MainThreadCheck.Check("get_outputAudioMixerGroup"); return m_OutputGroup; }
            set
            {
                MainThreadCheck.Check("set_outputAudioMixerGroup");
                if (value == null) value = null;
                value?.RefuseRouting();
                m_OutputGroup = value;
                m_Dirty = true;
            }
        }

        public GamepadSpeakerOutputType gamepadSpeakerOutputType
        {
            get { MainThreadCheck.Check("get_gamepadSpeakerOutputType"); return m_GamepadSpeakerOutputType; }
            set { MainThreadCheck.Check("set_gamepadSpeakerOutputType"); m_GamepadSpeakerOutputType = value; }
        }

        internal bool m_PendingPlayOnAwake;
        /// <summary>A VideoPlayer's track has played through this source: it reports itself playing
        /// from then on, also after the player stops (measured: tests/projects/videoaudio *.end),
        /// until the source's own Play, Pause or Stop or the player's destruction (Unbound's choice:
        /// the Editor's answer then is unmeasured).</summary>
        internal bool m_VideoAudioClaimed;

        public bool isPlaying
        {
            get
            { MainThreadCheck.Check("get_isPlaying");
                if (m_PendingPlayOnAwake || m_VideoAudioClaimed) return true;
                if (m_Paused) return false;
                if (m_Resource is AudioRandomContainer && Compat.AudioRandomContainerMeasured)
                    return m_ContainerRuntime != null && m_ContainerRuntime.IsPlaying();
                if (m_Handle == 0) return false;
                var state = State("get_isPlaying");
                return state.Main == AudioVoiceState.Playing || state.Main == AudioVoiceState.Scheduled || state.OneShots > 0;
            }
        }

        internal bool isContainerPlaying
        {
            get
            {
                MainThreadCheck.Check("get_isContainerPlaying");
                return m_Resource is AudioRandomContainer && m_ContainerRuntime != null && m_ContainerRuntime.IsContainerPlaying();
            }
        }

        internal ActivePlayable[] containerActivePlayables
        {
            get
            {
                MainThreadCheck.Check("get_containerActivePlayables");
                if (m_Resource is AudioRandomContainer && m_ContainerRuntime != null)
                    return m_ContainerRuntime.GetActivePlayables();
                return Array.Empty<ActivePlayable>();
            }
        }

        internal void SkipToNextElementIfHasContainer()
        {
            AudioSystem.CheckMainThread("SkipToNextElementIfHasContainer");
            ThrowIfDestroyed();
            if (m_Resource is AudioRandomContainer && m_ContainerRuntime != null)
                m_ContainerRuntime.Skip();
        }

        public bool isVirtual
        {
            get
            {
                MainThreadCheck.Check("get_isVirtual");
                if (m_Handle != 0 && !m_DeferredClipPresent) return State("get_isVirtual").IsVirtual != 0;
                if (!m_DeferredClipPresent) return false;
                ThrowIfDestroyed();
                return true;
            }
        }

        public bool loop
        {
            get { MainThreadCheck.Check("get_loop"); return m_Loop; }
            set { MainThreadCheck.Check("set_loop"); bool changed = m_Loop != value; m_Loop = value; m_Dirty = true; if (changed) UnityEditor.EditorUtility.MarkObjectDirty(this); }
        }

        public bool ignoreListenerVolume
        {
            get { MainThreadCheck.Check("get_ignoreListenerVolume"); return m_IgnoreListenerVolume; }
            set { MainThreadCheck.Check("set_ignoreListenerVolume"); m_IgnoreListenerVolume = value; m_Dirty = true; }
        }

        public bool playOnAwake
        {
            get { MainThreadCheck.Check("get_playOnAwake"); return m_PlayOnAwake; }
            set { MainThreadCheck.Check("set_playOnAwake"); m_PlayOnAwake = value; }
        }

        public bool ignoreListenerPause
        {
            get { MainThreadCheck.Check("get_ignoreListenerPause"); return m_IgnoreListenerPause; }
            set { MainThreadCheck.Check("set_ignoreListenerPause"); m_IgnoreListenerPause = value; m_Dirty = true; }
        }

        public AudioVelocityUpdateMode velocityUpdateMode
        {
            get { MainThreadCheck.Check("get_velocityUpdateMode"); return m_VelocityUpdateMode; }
            set
            {
                MainThreadCheck.Check("set_velocityUpdateMode");
                if (m_VelocityUpdateMode == value) return;
                m_VelocityUpdateMode = value;
                AudioSystem.UpdateSourceFixedMode(this);
            }
        }

        public float panStereo
        {
            get { MainThreadCheck.Check("get_panStereo"); return m_PanStereo; }
            set { MainThreadCheck.Check("set_panStereo"); m_PanStereo = Mathf.Clamp(value, -1f, 1f); m_Dirty = true; }
        }

        public float spatialBlend
        {
            get { MainThreadCheck.Check("get_spatialBlend"); return ConstantOf(m_SpatialBlendCurve); }
            set { MainThreadCheck.Check("set_spatialBlend"); SetConstant(ref m_SpatialBlendCurve, Mathf.Clamp01(value)); }
        }

        internal bool UsesSpatialBlend
        {
            get
            {
                if (m_SpatialBlendCurve.length <= 1) return spatialBlend > 0f;
                // Direct evaluation must also protect narrow intervals missed by the legacy table.
                if (Compat.AudioSpatialStereoMeasured && m_SpatialBlendCurve.Evaluate(CurveTimeAtListener()) > 0f) return true;
                for (int i = 0; i < m_SpatialBlendCurve.length; i++)
                    if (m_SpatialBlendCurve[i].value > 0f) return true;
                for (int i = 0; i < CurveSamples; i++)
                    if (m_SpatialBlendCurve.Evaluate(i / (float)(CurveSamples - 1)) > 0f) return true;
                return false;
            }
        }

        public bool spatialize
        {
            get { MainThreadCheck.Check("get_spatialize"); return m_Spatialize; }
            set
            {
                MainThreadCheck.Check("set_spatialize");
                bool changed = value != m_Spatialize;
                m_Spatialize = value;
                m_Dirty = true;
                if (changed && Compat.AudioSpatializerPluginsMeasured && (m_Handle != 0 || value))
                    AudioBackend.Current.SourceSetSpatialize(Handle, value);
            }
        }

        public bool spatializePostEffects
        {
            get { MainThreadCheck.Check("get_spatializePostEffects"); return m_SpatializePostEffects; }
            set { MainThreadCheck.Check("set_spatializePostEffects"); m_SpatializePostEffects = value; m_Dirty = true; }
        }

        public float reverbZoneMix
        {
            get { MainThreadCheck.Check("get_reverbZoneMix"); return ConstantOf(m_ReverbZoneMixCurve); }
            set { MainThreadCheck.Check("set_reverbZoneMix"); SetConstant(ref m_ReverbZoneMixCurve, Mathf.Clamp(value, 0f, 1.1f)); }
        }

        public bool bypassEffects
        {
            get { MainThreadCheck.Check("get_bypassEffects"); return m_BypassEffects; }
            set
            {
                MainThreadCheck.Check("set_bypassEffects");
                if (value != m_BypassEffects) m_ActivationPending = true;
                m_BypassEffects = value; m_Dirty = true;
            }
        }

        public bool bypassListenerEffects
        {
            get { MainThreadCheck.Check("get_bypassListenerEffects"); return m_BypassListenerEffects; }
            set
            {
                MainThreadCheck.Check("set_bypassListenerEffects");
                if (Compat.AudioComponentActivationMeasured && value != m_BypassListenerEffects) m_ActivationPending = true;
                m_BypassListenerEffects = value; m_Dirty = true;
            }
        }

        public bool bypassReverbZones
        {
            get { MainThreadCheck.Check("get_bypassReverbZones"); return m_BypassReverbZones; }
            set { MainThreadCheck.Check("set_bypassReverbZones"); m_BypassReverbZones = value; m_Dirty = true; }
        }

        public float dopplerLevel
        {
            get { MainThreadCheck.Check("get_dopplerLevel"); return m_DopplerLevel; }
            set { MainThreadCheck.Check("set_dopplerLevel"); m_DopplerLevel = Mathf.Clamp(value, 0f, 5f); m_Dirty = true; }
        }

        /// <summary>Degrees, 0 to 360 (the spread curve holds it normalized).</summary>
        public float spread
        {
            get { MainThreadCheck.Check("get_spread"); return ConstantOf(m_SpreadCurve) * 360f; }
            set { MainThreadCheck.Check("set_spread"); SetConstant(ref m_SpreadCurve, Mathf.Clamp(value, 0f, 360f) / 360f); }
        }

        public int priority
        {
            get { MainThreadCheck.Check("get_priority"); return m_Priority; }
            set { MainThreadCheck.Check("set_priority"); m_Priority = Mathf.Clamp(value, 0, 256); m_Dirty = true; }
        }

        public bool mute
        {
            get { MainThreadCheck.Check("get_mute"); return m_Mute; }
            set { MainThreadCheck.Check("set_mute"); bool changed = m_Mute != value; m_Mute = value; m_Dirty = true; if (changed) UnityEditor.EditorUtility.MarkObjectDirty(this); }
        }

        public float minDistance
        {
            get { MainThreadCheck.Check("get_minDistance"); return m_MinDistance; }
            set { MainThreadCheck.Check("set_minDistance"); m_MinDistance = Mathf.Max(0f, value); m_Dirty = true; }
        }

        public float maxDistance
        {
            get { MainThreadCheck.Check("get_maxDistance"); return m_MaxDistance; }
            set { MainThreadCheck.Check("set_maxDistance"); m_MaxDistance = Mathf.Max(0f, value); m_Dirty = true; }
        }

        public AudioRolloffMode rolloffMode
        {
            get { MainThreadCheck.Check("get_rolloffMode"); return m_RolloffMode; }
            set { MainThreadCheck.Check("set_rolloffMode"); m_RolloffMode = value; m_Dirty = true; m_CurvesDirty = true; }
        }

        static float ConstantOf(AnimationCurve curve) => curve.length > 0 ? curve[0].value : 0f;

        Vector3 AudioPosition => Compat.AudioSpatialStereoMeasured && m_MotionInFixedStep && m_HasLastPosition
            ? m_LastPosition : transform.position;

        float CurveTimeAtListener() => CurveTimeAtListener(AudioPosition);

        float CurveTimeAtListener(Vector3 audioPosition)
        {
            float distance = m_GameObject != null ? Vector3.Distance(audioPosition, Compat.AudioSpatialStereoMeasured ? m_DopplerListenerPosition : AudioSystem.s_HearingPosition) : 0f;
            return m_MaxDistance > 0f ? distance / m_MaxDistance : 1f;
        }

        /// <summary>The linear gain of this source's send into the reverb zones, as the Editor
        /// derives it: <c>reverbZoneMix</c> (a curve of more than one key at the listener's
        /// distance over maxDistance, measured for normalized keys in tests/projects/audioreverb)
        /// clamped to 0..1.1, then 2000 log10 of it in whole mB up to 1 and
        /// (mix - 1) * 10000 mB above; 0 with <c>bypassReverbZones</c>.</summary>
        internal float ReverbZoneSend() => ReverbZoneSend(AudioPosition);

        float ReverbZoneSend(Vector3 audioPosition)
        {
            if (m_BypassReverbZones) return 0f;
            float mix = m_ReverbZoneMixCurve.length <= 1 || !(m_MaxDistance > 0f) || m_GameObject == null
                ? ConstantOf(m_ReverbZoneMixCurve)
                : m_ReverbZoneMixCurve.Evaluate(CurveTimeAtListener(audioPosition));
            int mixBits = BitConverter.SingleToInt32Bits(mix);
            if (m_HasCachedReverbSend && mixBits == m_LastReverbMixBits) return m_CachedReverbSend;
            float clamped = Math.Min(1.1f, mix);
            if (clamped < 0f) clamped = 0f;
            int mB = clamped > 1f ? (int)((clamped - 1f) * 10000f) : clamped > 0f ? (int)(MathF.Log10(clamped) * 2000f) : -10000;
            float send = MathF.Pow(10f, mB / 2000f);
            m_LastReverbMixBits = mixBits;
            m_CachedReverbSend = send;
            m_HasCachedReverbSend = true;
            return send;
        }

        /// <summary>A distance curve's value for this source: a curve of more than one key at the
        /// listener's distance over maxDistance, else its first key (also without a positive
        /// maxDistance). <c>reverbZoneMix</c> (tests/projects/audioreverb) and
        /// AudioLowPassFilter's cutoff curve (tests/projects/audiolowpass) are read so.</summary>
        internal float DistanceCurveValue(AnimationCurve curve) =>
            curve.length == 1 || !(m_MaxDistance > 0f) || m_GameObject == null
                ? ConstantOf(curve)
                : curve.Evaluate(CurveTimeAtListener());

        /// <summary>A copy of a distance curve as a setter keeps it: a curve ending past one
        /// scales its times and tangents to end at one (negative keys keep their relative
        /// positions; tests/projects/audioreverb and tests/projects/audiolowpass, 6000.0.71f1).</summary>
        internal static AnimationCurve NormalizedDistanceCurve(AnimationCurve curve)
        {
            var copy = new AnimationCurve(curve.keys) { preWrapMode = curve.preWrapMode, postWrapMode = curve.postWrapMode };
            if (copy.length > 0 && copy[copy.length - 1].time > 1f) ScaleTimes(copy, 1f / copy[copy.length - 1].time);
            return copy;
        }

        /// <summary>Scales a curve's key times by <paramref name="scale"/> and its tangents by its
        /// inverse, so it keeps its shape over the scaled times.</summary>
        internal static void ScaleTimes(AnimationCurve curve, float scale)
        {
            var keys = curve.keys;
            for (int i = 0; i < keys.Length; i++)
            {
                keys[i].time *= scale;
                keys[i].inTangent /= scale;
                keys[i].outTangent /= scale;
            }
            curve.keys = keys;
        }

        static void AssignCurve(ref AnimationCurve curve, ref int reservedKeys, AnimationCurve value)
        {
            curve = value;
            if (Compat.AudioSourceCurveStorageMeasured)
                reservedKeys = Math.Max(reservedKeys, value.length);
        }

        void SetConstant(ref AnimationCurve curve, float value)
        {
            curve = new AnimationCurve(new Keyframe(0f, value));
            m_Dirty = true;
            m_CurvesDirty = true;
        }

        public void SetCustomCurve(AudioSourceCurveType type, AnimationCurve curve)
        {
            bool measured = Compat.AudioSourceCurveStorageMeasured;
            if (measured)
            {
                ThrowIfNullArgument(this, "source");
                if (m_GameObject is null) throw new ArgumentNullException("source");
                if (curve == null) throw new ArgumentNullException(nameof(curve));
                if (curve.length == 0)
                {
                    Log.Engine(LogType.Error, "AudioSource.SetCustomCurve must be passed an AnimationCurve with at least 1 element.", this,
                            respectStackTraceSetting: true);
                    return;
                }
            }
            var copy = curve == null ? new AnimationCurve()
                : Compat.AudioSpatialStereoMeasured ? NormalizedDistanceCurve(curve)
                : new AnimationCurve(curve.keys) { preWrapMode = curve.preWrapMode, postWrapMode = curve.postWrapMode };
            switch (type)
            {
                case AudioSourceCurveType.CustomRolloff:
                    AssignCurve(ref m_RolloffCurve, ref m_RolloffReservedKeys, copy);
                    if (!Compat.AudioSpatialStereoMeasured) m_RolloffMode = AudioRolloffMode.Custom;
                    break;
                case AudioSourceCurveType.SpatialBlend:
                    AssignCurve(ref m_SpatialBlendCurve, ref m_SpatialBlendReservedKeys, copy);
                    break;
                case AudioSourceCurveType.ReverbZoneMix:
                    AssignCurve(ref m_ReverbZoneMixCurve, ref m_ReverbZoneMixReservedKeys, copy);
                    break;
                case AudioSourceCurveType.Spread:
                    AssignCurve(ref m_SpreadCurve, ref m_SpreadReservedKeys, copy);
                    break;
                default:
                    if (measured)
                    {
                        Log.Engine(LogType.Error, "Unknown AudioSourceCurveType passed to AudioSource.SetCustomCurve.", this,
                            respectStackTraceSetting: true);
                        return;
                    }
                    break;
            }
            m_Dirty = true;
            m_CurvesDirty = true;
        }

        public AnimationCurve GetCustomCurve(AudioSourceCurveType type)
        {
            var curve = type switch
            {
                AudioSourceCurveType.CustomRolloff => m_RolloffCurve,
                AudioSourceCurveType.SpatialBlend => m_SpatialBlendCurve,
                AudioSourceCurveType.ReverbZoneMix => m_ReverbZoneMixCurve,
                _ => m_SpreadCurve,
            };
            // The returned curve uses the default wrap modes in this measured release.
            if (Compat.AudioSpatialStereoMeasured) return new AnimationCurve(curve.keys);
            return new AnimationCurve(curve.keys) { preWrapMode = curve.preWrapMode, postWrapMode = curve.postWrapMode };
        }

        // ------------------------------------------------------------------ playback

        public void Play() => PlayAt(0.0, "Play");

        public void Play([UnityEngine.Internal.DefaultValue("0")] ulong delay) => PlayAt(delay == 0 ? 0.0 : -(delay / 44100.0), "Play");

        public void PlayDelayed(float delay) => PlayAt(delay < 0f ? 0.0 : -(double)delay, "PlayDelayed");

        public void PlayScheduled(double time) => PlayAt(time < 0.0 ? 0.0 : time, "PlayScheduled");

        /// <summary>Starts the main voice: time 0 now, &gt; 0 at that dsp time, &lt; 0 after that delay.</summary>
        void PlayAt(double time, string api)
        {
            m_VideoAudioClaimed = false;
            AudioSystem.CheckMainThread(api == "Play" ? "PlayHelper" : "Play");
            ThrowIfDestroyed();
            if (m_Resource != null) m_PendingPlayOnAwake = false;
            if (!isActiveAndEnabled)
            {
                Debug.LogWarning("Can not play a disabled audio source", this);
                return;
            }
            if (m_Resource is AudioRandomContainer container)
            {
                if (!Compat.AudioRandomContainerMeasured)
                {
                    Debug.LogWarning("Unbound: AudioSource.Play: AudioRandomContainer is not supported on this release.", this);
                    return;
                }
                m_Paused = false;
                ResetPlaybackHistoryIfIdle();
                PreparePlaybackMotion();
                if (m_ContainerRuntime == null)
                    m_ContainerRuntime = new AudioRandomContainerRuntime(this, container);
                else
                    m_ContainerRuntime.SetContainer(container);
                double delay = !double.IsFinite(time) || time == 0.0 ? 0.0 : time < 0.0 ? -time : time - AudioSettings.dspTime;
                m_ContainerRuntime.Play(delay);
                if (Trace.AudioOn) Trace.Audio($"{api} container '{container.m_Name}' on '{m_GameObject.m_Name}' delay {delay:F3}");
                return;
            }
            var clip = m_Clip != null ? m_Clip : null;
            if (clip != null && (clip.channels == 0 || clip.samples == 0)) return;
            m_Paused = false;
            // Playing a clip makes the next bypass change reconnect the filter chain; after a
            // Stop, Play restores the components' activation from bypassEffects.
            m_ReconnectOnChange = clip != null;
            if (m_EffectsStopped)
            {
                m_EffectsStopped = false;
                m_ComponentsInactive = m_BypassEffects;
                m_LastComponentActive = false;
            }
            ResetPlaybackHistoryIfIdle();
            clip?.EnsureLoaded();
            AudioBackend.ValidateMultichannelClip(clip);
            PreparePlaybackMotion();
            // Play can start a clipless OnAudioFilterRead generator before the first
            // audio update. Submit its callback identity with the Play command.
            bool hasFilter = AudioFilters.Update(Handle, m_GameObject);
            if (m_HasFilter != hasFilter) { m_HasFilter = hasFilter; m_Dirty = true; }
            if (clip != null && m_Pitch < 0f && Compat.StreamingClipBufferLifetimeMeasured && clip.DisallowsNegativePitch)
                LogNegativePitchIgnored();
            Flush();
            int streamToken = clip != null && clip.TracksStreamBuffer ? AudioClip.AllocateStreamToken() : 0;
            if (Command(new AudioSourceCommand { Kind = AudioCommandKind.Play, Time = time, StreamToken = streamToken }))
                clip?.ClaimStreamBuffer(this, main: true, streamToken);
            if (Trace.AudioOn) Trace.Audio($"{api} '{clip?.m_Name}' ({clip?.length:F2}s) on '{m_GameObject.m_Name}' at {time:F3}, loop {m_Loop}, volume {m_Volume}, group '{(m_OutputGroup != null ? m_OutputGroup.m_Name : null)}'");
        }

        internal bool HasRetainedVoices
        {
            get
            {
                if (m_Handle == 0) return false;
                var state = AudioBackend.Current.State(m_Handle);
                return state.Main != AudioVoiceState.None || state.OneShots > 0;
            }
        }

        bool ResetPlaybackHistoryIfIdle()
        {
            if (HasRetainedVoices) return false;
            m_HasAudioFrame = false;
            m_PlaybackDspTime = AudioSettings.dspTime;
            return true;
        }

        void PreparePlaybackMotion()
        {
            if (Compat.AudioSpatialStereoMeasured)
            {
                SampleListenerMotion();
                // Play establishes a fresh transform sample. A source's own body retains
                // the velocity from its selected loop, or supplies the first sample directly.
                if (m_GameObject.GetComponent<Rigidbody>() == null)
                {
                    m_Velocity = Vector3.zero;
                    UpdateMotion(0.0);
                }
                else if (!m_HasLastPosition) UpdateMotion(0.0);
                else m_LastPosition = transform.position;
            }
        }

        public void PlayOneShot(AudioClip clip) => PlayOneShot(clip, 1f);

        public void PlayOneShot(AudioClip clip, [UnityEngine.Internal.DefaultValue("1.0F")] float volumeScale)
        {
            if (clip == null)
            {
                Debug.LogWarning("PlayOneShot was called with a null AudioClip.");
                return;
            }
            AudioSystem.CheckMainThread("PlayOneShot");
            ThrowIfDestroyed();
            if (!isActiveAndEnabled)
            {
                Debug.LogWarning("Can not play a disabled audio source", this);
                return;
            }
            clip.EnsureLoaded();
            AudioBackend.ValidateMultichannelClip(clip);
            if (ResetPlaybackHistoryIfIdle()) PreparePlaybackMotion();
            // A one-shot also makes the next bypass change reconnect the filter chain.
            m_ReconnectOnChange = true;
            if (m_Clip != null && m_Pitch < 0f && Compat.StreamingClipBufferLifetimeMeasured && m_Clip.DisallowsNegativePitch)
                LogNegativePitchIgnored();
            Flush();
            int streamToken = clip.TracksStreamBuffer ? AudioClip.AllocateStreamToken() : 0;
            if (Command(new AudioSourceCommand { Kind = AudioCommandKind.PlayOneShot, Clip = clip.m_Handle, VolumeScale = volumeScale, StreamToken = streamToken }))
                clip.ClaimStreamBuffer(this, main: false, streamToken);
            if (Trace.AudioOn) Trace.Audio($"PlayOneShot '{clip.m_Name}' on '{m_GameObject.m_Name}'");
        }

        public void SetScheduledStartTime(double time)
        {
            AudioSystem.CheckMainThread("SetScheduledStartTime");
            if (m_Resource != null && m_Clip == null && Compat.AudioRandomContainerMeasured)
            {
                Debug.LogWarning("Calling `SetScheduledStartTime` on an audio source that has a resource assigned that is not a clip is ignored!", this);
                return;
            }
            if (m_Handle == 0) return;
            Command(new AudioSourceCommand { Kind = AudioCommandKind.SetScheduledStart, Time = time });
        }

        public void SetScheduledEndTime(double time)
        {
            AudioSystem.CheckMainThread("SetScheduledEndTime");
            if (m_Resource != null && m_Clip == null && Compat.AudioRandomContainerMeasured)
            {
                Debug.LogWarning("Calling `SetScheduledEndTime` on an audio source that has a resource assigned that is not a clip is ignored!", this);
                return;
            }
            if (m_Handle == 0) return;
            Command(new AudioSourceCommand { Kind = AudioCommandKind.SetScheduledEnd, Time = time });
        }

        public void Stop()
        {
            m_VideoAudioClaimed = false;
            AudioSystem.CheckMainThread("Stop");
            ThrowIfDestroyed();
            StopInternal();
        }

        internal void StopInternal()
        {
            m_PendingPlayOnAwake = false;
            m_HasAudioFrame = false;
            m_Paused = false;
            m_EffectsStopped = true;
            m_ContainerRuntime?.Stop();
            if (m_Handle != 0)
            {
                if (Trace.AudioOn) Trace.Audio($"Stop '{m_Clip?.m_Name}' on '{m_GameObject?.m_Name}'");
                Command(new AudioSourceCommand { Kind = AudioCommandKind.Stop });
            }
            ReleaseStreamBuffers();
        }

        public void Pause()
        {
            m_VideoAudioClaimed = false;
            AudioSystem.CheckMainThread("Pause");
            ThrowIfDestroyed();
            bool containerActive = m_Resource is AudioRandomContainer && m_ContainerRuntime != null && m_ContainerRuntime.IsContainerPlaying();
            bool handleActive = false;
            if (m_Handle != 0)
            {
                var state = AudioBackend.Current.State(m_Handle);
                handleActive = state.Main != AudioVoiceState.None || state.OneShots > 0;
            }
            if (!containerActive && !handleActive) return;
            m_Paused = true;
            if (containerActive) m_ContainerRuntime.Pause();
            if (handleActive) Command(new AudioSourceCommand { Kind = AudioCommandKind.Pause });
        }

        public void UnPause()
        {
            AudioSystem.CheckMainThread("UnPause");
            ThrowIfDestroyed();
            if (!m_Paused) return;
            m_Paused = false;
            if (m_Resource is AudioRandomContainer && m_ContainerRuntime != null)
                m_ContainerRuntime.UnPause();
            if (m_Handle != 0) Command(new AudioSourceCommand { Kind = AudioCommandKind.UnPause });
        }

        public static void PlayClipAtPoint(AudioClip clip, Vector3 position) => PlayClipAtPoint(clip, position, 1f);

        public static void PlayClipAtPoint(AudioClip clip, Vector3 position, [UnityEngine.Internal.DefaultValue("1.0F")] float volume)
        {
            var gameObject = new GameObject("One shot audio");
            gameObject.transform.position = position;
            var audioSource = (AudioSource)gameObject.AddComponent(typeof(AudioSource));
            audioSource.clip = clip;
            audioSource.spatialBlend = 1f;
            audioSource.volume = volume;
            audioSource.Play();
            Object.Destroy(gameObject, clip.length * ((Time.timeScale < 0.01f) ? 0.01f : Time.timeScale));
        }

        // ------------------------------------------------------------------ platform features

        // Gamepad speakers (consoles) do not exist here:
        // these report failure as Unity does without them.
        [Unbound.EditorFaithful("gamepad speakers exist on consoles only: the desktop Editor fails too")]
        public bool PlayOnGamepad(int slot) => false;

        [Unbound.EditorFaithful("gamepad speakers exist on consoles only: the desktop Editor fails too")]
        public bool DisableGamepadOutput() => false;

        [Unbound.EditorFaithful("gamepad speakers exist on consoles only: the desktop Editor fails too")]
        public bool SetGamepadSpeakerMixLevel(int slot, int mixLevel) => false;

        [Unbound.EditorFaithful("gamepad speakers exist on consoles only: the desktop Editor fails too")]
        public bool SetGamepadSpeakerMixLevelDefault(int slot) => false;

        [Unbound.EditorFaithful("gamepad speakers exist on consoles only: the desktop Editor fails too")]
        public bool SetGamepadSpeakerRestrictedAudio(int slot, bool restricted) => false;

        [Unbound.EditorFaithful("gamepad speakers exist on consoles only: the desktop Editor fails too")]
        public static bool GamepadSpeakerSupportsOutputType(GamepadSpeakerOutputType outputType) => false;

        public bool SetSpatializerFloat(int index, float value)
        {
            AudioSystem.CheckMainThread("SetSpatializerFloat");
            ThrowIfDestroyed();
            if (!Compat.AudioSpatializerPluginsMeasured)
            {
                Unbound.Runtime.Stubs.Ignored("AudioSource.SetSpatializerFloat", "fails: spatializer plugins are not loaded");
                return false;
            }
            if (!m_Spatialize) return false;
            Flush();
            return AudioBackend.Current.SetSpatializerFloat(Handle, index, value);
        }

        public bool GetSpatializerFloat(int index, out float value)
        {
            AudioSystem.CheckMainThread("GetSpatializerFloat");
            ThrowIfDestroyed();
            value = 0f;
            if (!Compat.AudioSpatializerPluginsMeasured) return false;
            if (!m_Spatialize) return false;
            Flush();
            return AudioBackend.Current.GetSpatializerFloat(Handle, index, out value);
        }

        public bool GetAmbisonicDecoderFloat(int index, out float value)
        {
            AudioSystem.CheckMainThread("GetAmbisonicDecoderFloat");
            ThrowIfDestroyed();
            value = 0f;
            if (!Compat.AudioSpatializerPluginsMeasured) return false;
            return AudioBackend.Current.GetAmbisonicDecoderFloat(Handle, index, out value);
        }

        public bool SetAmbisonicDecoderFloat(int index, float value)
        {
            AudioSystem.CheckMainThread("SetAmbisonicDecoderFloat");
            ThrowIfDestroyed();
            if (!Compat.AudioSpatializerPluginsMeasured)
            {
                Unbound.Runtime.Stubs.Ignored("AudioSource.SetAmbisonicDecoderFloat", "fails: ambisonic decoder plugins are not loaded");
                return false;
            }
            return AudioBackend.Current.SetAmbisonicDecoderFloat(Handle, index, value);
        }

        // ------------------------------------------------------------------ output data

        [Obsolete("GetOutputData returning a float[] is deprecated, use GetOutputData and pass a pre allocated array instead.")]
        public float[] GetOutputData(int numSamples, int channel)
        {
            var samples = new float[numSamples];
            GetOutputData(samples, channel);
            return samples;
        }

        public void GetOutputData(float[] samples, int channel)
        {
            AudioSystem.CheckMainThread("GetOutputData");
            if (samples == null) throw new ArgumentNullException(nameof(samples));
            m_KeepOutput = true;
            if (m_Handle == 0)
            {
                Array.Clear(samples, 0, samples.Length);
                return;
            }
            AudioBackend.Current.OutputData(m_Handle, channel, samples, -1);
        }

        [Obsolete("GetSpectrumData returning a float[] is deprecated, use GetSpectrumData and pass a pre allocated array instead.")]
        public float[] GetSpectrumData(int numSamples, int channel, FFTWindow window)
        {
            var samples = new float[numSamples];
            GetSpectrumData(samples, channel, window);
            return samples;
        }

        public void GetSpectrumData(float[] samples, int channel, FFTWindow window)
        {
            AudioSystem.CheckMainThread("GetSpectrumData");
            if (samples == null) throw new ArgumentNullException(nameof(samples));
            if (!AudioSystem.ValidSpectrumLength(samples.Length)) return;
            m_KeepOutput = true;
            if (m_Handle == 0)
            {
                Array.Clear(samples, 0, samples.Length);
                return;
            }
            AudioBackend.Current.OutputData(m_Handle, channel, samples, (int)window);
        }

        // ------------------------------------------------------------------ mixer link

        internal ulong Handle => m_Handle != 0 ? m_Handle : (m_Handle = AudioBackend.NextHandle());

        AudioSourceState State(string api)
        {
            MainThreadCheck.Check(api);
            ThrowIfDestroyed();
            return m_Handle == 0 ? default : AudioBackend.Current.State(m_Handle);
        }

        void Seek(double frames, string api)
        {
            MainThreadCheck.Check(api);
            ThrowIfDestroyed();
            Flush();
            Command(new AudioSourceCommand { Kind = AudioCommandKind.Seek, Time = Math.Max(0.0, frames) });
        }

        bool Command(in AudioSourceCommand command) => AudioBackend.Current.Command(Handle, command);

        void ReleaseStreamBuffers()
        {
            while (!ReferenceEquals(m_StreamBuffers, null)) m_StreamBuffers.ReleaseStreamBuffer();
        }

        /// <summary>Sends the settings (and the transform) to the mixer when they changed.</summary>
        internal void Flush(bool always = false)
        {
            ulong clipHandle = m_Clip != null ? m_Clip.m_Handle : 0;
            bool staleRefs = clipHandle != m_LastPacket.Clip
                || (m_OutputGroup == null && m_LastPacket.Group != 0);
            if (!m_Dirty && !always && !staleRefs && m_Handle != 0 && !m_DeferredClipPresent && m_HasSentPacket) return;
            m_Dirty = false;
            SendPacket(Handle, m_Clip, m_Volume, m_Loop);
        }

        internal void FlushFromUpdate(bool useGlobalListener, bool sampledPositionValid)
        {
            m_Dirty = false;
            SendPacket(Handle, m_Clip, m_Volume, m_Loop, m_Pitch, useGlobalListener, sampledPositionValid);
        }

        /// <summary>This source's settings (and transform) for a mixer source: its own, or a voice
        /// playing another clip through it (audio playables or container voices).</summary>
        internal void SendPacket(ulong handle, AudioClip clip, float volume, bool loop) =>
            SendPacket(handle, clip, volume, loop, m_Pitch, useGlobalListener: false, sampledPositionValid: false);

        internal void SendPacket(ulong handle, AudioClip clip, float volume, bool loop, float pitch) =>
            SendPacket(handle, clip, volume, loop, pitch, useGlobalListener: false, sampledPositionValid: false);

        void SendPacket(ulong handle, AudioClip clip, float volume, bool loop, float pitch, bool useGlobalListener, bool sampledPositionValid)
        {
            bool curvesRebuilt = m_CurvesDirty;
            if (curvesRebuilt)
            {
                m_CurvesDirty = false;
                if (Compat.AudioSpatialStereoMeasured)
                {
                    // Evaluate the actual curves once per source update, before the audio thread.
                    // A one-value rolloff table uses the existing packet layout and storage.
                    m_RolloffTable = m_RolloffMode == AudioRolloffMode.Custom ? new float[1] : null;
                    m_SpatialBlendTable = null;
                    m_SpreadTable = null;
                }
                else
                {
                    m_RolloffTable = m_RolloffMode == AudioRolloffMode.Custom ? Sample(m_RolloffCurve) : null;
                    m_SpatialBlendTable = m_SpatialBlendCurve.length > 1 ? Sample(m_SpatialBlendCurve) : null;
                    m_SpreadTable = m_SpreadCurve.length > 1 ? Sample(m_SpreadCurve) : null;
                }
            }
            Vector3 audioPosition = m_GameObject != null
                ? (sampledPositionValid || (Compat.AudioSpatialStereoMeasured && m_MotionInFixedStep && m_HasLastPosition)
                    ? m_LastPosition : transform.position)
                : Vector3.zero;
            float blendValue = ConstantOf(m_SpatialBlendCurve);
            float spreadValue = ConstantOf(m_SpreadCurve);
            if (Compat.AudioSpatialStereoMeasured)
            {
                bool evalRolloff = m_RolloffTable != null;
                bool evalBlend = m_SpatialBlendCurve.length > 1;
                bool evalSpread = m_SpreadCurve.length > 1;
                if (evalRolloff || evalBlend || evalSpread)
                {
                    float time = CurveTimeAtListener(audioPosition);
                    if (evalRolloff) m_RolloffTable[0] = m_RolloffCurve.Evaluate(time);
                    if (evalBlend) blendValue = m_SpatialBlendCurve.Evaluate(time);
                    if (evalSpread) spreadValue = m_SpreadCurve.Evaluate(time);
                }
            }
            bool useSnapshot = Compat.AudioSpatialStereoMeasured && !useGlobalListener;
            uint flags = 0;
            if (loop) flags |= AudioSourceFlags.Loop;
            if (m_Mute) flags |= AudioSourceFlags.Mute;
            if (m_IgnoreListenerVolume) flags |= AudioSourceFlags.IgnoreListenerVolume;
            if (m_IgnoreListenerPause) flags |= AudioSourceFlags.IgnoreListenerPause;
            if (m_BypassEffects) flags |= AudioSourceFlags.BypassEffects;
            // Listener routing is separate from bypassing this source's components. In the
            // measured release bypassEffects does not skip listener filters, even unrouted.
            if (m_BypassListenerEffects || (m_BypassEffects && !Compat.AudioListenerChainMeasured))
                flags |= AudioSourceFlags.BypassListenerEffects;
            if (m_BypassReverbZones) flags |= AudioSourceFlags.BypassReverbZones;
            if (m_Spatialize) flags |= AudioSourceFlags.Spatialize;
            if (Compat.AudioSpatializerPluginsMeasured && m_SpatializePostEffects) flags |= AudioSourceFlags.SpatializePostEffects;
            if (m_KeepOutput) flags |= AudioSourceFlags.KeepOutput;
            if (Compat.DecodedAudioResamplingMeasured) flags |= AudioSourceFlags.DecodedResampling;
            if (Compat.AudioComponentTailMeasured) flags |= AudioSourceFlags.ComponentFilterTail;
            if (Compat.AudioComponentActivationMeasured) flags |= AudioSourceFlags.ComponentHistory;
            if (Compat.AudioSpatialStereoMeasured) flags |= AudioSourceFlags.SpatialStereo;
            if (useSnapshot) flags |= AudioSourceFlags.ListenerSnapshot;
            if (Compat.AudioZoneVoiceSendMeasured) flags |= AudioSourceFlags.ZoneVoiceSend;
            if (m_HasFilter && isActiveAndEnabled) flags |= AudioSourceFlags.Filter;
            // Component parameter changes share the measured mixer effect transitions.
            if (Compat.MixerEffectTransitionsMeasured) flags |= AudioSourceFlags.EffectTransitions;
            if (Compat.AudioSurroundEffectsMeasured) flags |= AudioSourceFlags.SurroundEffects;
            bool needsSourceMatrix = m_Spatialize || (clip != null && clip.ambisonic);
            var packet = new AudioSourcePacket
            {
                Clip = clip != null ? clip.m_Handle : 0,
                Group = m_OutputGroup != null ? m_OutputGroup.Handle : 0,
                Position = audioPosition,
                Velocity = useSnapshot ? m_Velocity - m_SampledListenerVelocity : m_Velocity,
                ListenerPosition = useSnapshot ? m_ListenerPose.Position : default,
                ListenerForward = useSnapshot ? m_ListenerPose.Forward : default,
                ListenerUp = useSnapshot ? m_ListenerPose.Up : default,
                DopplerListenerPosition = useSnapshot ? m_DopplerListenerPosition : default,
                Volume = volume,
                Pitch = Compat.StreamingClipBufferLifetimeMeasured && clip != null && clip.DisallowsNegativePitch && pitch < 0f ? 1f : pitch,
                PanStereo = m_PanStereo,
                SpatialBlend = blendValue,
                Spread = spreadValue * 360f,
                DopplerLevel = m_DopplerLevel,
                MinDistance = m_MinDistance,
                MaxDistance = m_MaxDistance,
                ReverbZoneMix = ReverbZoneSend(audioPosition),
                RolloffMode = (int)m_RolloffMode,
                Priority = m_Priority,
                Flags = flags,
                CurveLength = Compat.AudioSpatialStereoMeasured ? 1 : CurveSamples,
                SourceMatrix = needsSourceMatrix && m_GameObject != null ? transform.localToWorldMatrix : Matrix4x4.identity,
            };
            // A clipless source with OnAudioFilterRead plays its first script as the clip.
            bool generator = packet.Clip == 0 && (flags & AudioSourceFlags.Filter) != 0;
            int filterCount;
            if (AudioFilterChain.s_LiveFilterCount == 0 && !m_HasFilter && m_FilterScripts == null
                && m_FilterIdentity == 0 && m_FilterTable == null && m_FilterChainError == null)
            {
                filterCount = 0;
                if (m_ActivationPending || m_ReconnectionPending) AudioFilterChain.UpdateActivationNoFilters(this);
            }
            else
            {
                filterCount = AudioFilterChain.Collect(this, generator, ref m_FilterTable);
            }
            if (Compat.AudioComponentActivationMeasured && m_BypassEffects && m_ComponentsInactive)
            {
                packet.Flags |= AudioSourceFlags.ComponentsInactive;
                if (m_LastComponentActive) packet.Flags |= AudioSourceFlags.LastComponentActive;
            }
            packet.FilterCount = filterCount;
            var backend = AudioBackend.Current;
            bool isOwnHandle = handle == m_Handle && handle != 0;
            bool hasRolloffScalar = m_RolloffTable != null && packet.CurveLength == 1;
            int rolloffBits = hasRolloffScalar ? BitConverter.SingleToInt32Bits(m_RolloffTable[0]) : 0;
            bool canCompare = isOwnHandle && !curvesRebuilt && filterCount == 0 && m_LastFilterCount == 0
                && m_SpatialBlendTable == null && m_SpreadTable == null
                && (m_RolloffTable == null || hasRolloffScalar);
            bool unchanged = canCompare
                && m_HasSentPacket
                && ReferenceEquals(m_LastPacketBackend, backend)
                && m_LastPacketResetGen == AudioSystem.s_ResetGeneration
                && m_LastHasRolloffScalar == hasRolloffScalar
                && (!hasRolloffScalar || m_LastRolloffBits == rolloffBits)
                && MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref packet, 1))
                    .SequenceEqual(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref m_LastPacket, 1)));
            if (!unchanged)
            {
                if (isOwnHandle)
                {
                    m_LastPacket = packet;
                    m_LastPacketBackend = backend;
                    m_LastPacketResetGen = AudioSystem.s_ResetGeneration;
                    m_LastFilterCount = filterCount;
                    m_LastHasRolloffScalar = hasRolloffScalar;
                    m_LastRolloffBits = rolloffBits;
                    m_HasSentPacket = true;
                    m_DeferredClipPresent = false;
                }
                unsafe
                {
                    fixed (float* rolloff = m_RolloffTable)
                    fixed (float* blend = m_SpatialBlendTable)
                    fixed (float* spread = m_SpreadTable)
                    fixed (AudioFilterDescriptor* filters = m_FilterTable)
                    {
                        packet.RolloffCurve = rolloff;
                        packet.SpatialBlendCurve = blend;
                        packet.SpreadCurve = spread;
                        packet.Filters = filterCount > 0 ? filters : null;
                        backend.UpdateSource(handle, ref packet);
                    }
                }
            }
            if (m_ResetComponents)
            {
                m_ResetComponents = false;
                backend.Command(handle, new AudioSourceCommand { Kind = AudioCommandKind.ResetComponents });
            }
        }

        /// <summary>Logs a filter chain Unbound cannot place once, until it changes.</summary>
        internal void ReportFilterChain(string error)
        {
            if (error == m_FilterChainError) return;
            m_FilterChainError = error;
            if (error != null) Debug.LogError("Unbound: AudioSource on '" + m_GameObject?.m_Name + "': " + error + "; its filter components are not applied", this);
        }

        static float[] Sample(AnimationCurve curve)
        {
            var table = new float[CurveSamples];
            for (int i = 0; i < CurveSamples; i++) table[i] = curve.Evaluate(i / (float)(CurveSamples - 1));
            return table;
        }

        /// <summary>The source's Rigidbody velocity, or its transform's motion since the last sample.</summary>
        internal void UpdateMotion(double deltaTime, AudioListenerPose? previousListenerPose = null)
        {
            var position = transform.position;
            AudioSystem.SampleMotion(m_GameObject, true, position, deltaTime,
                ref m_LastPosition, ref m_HasLastPosition, ref m_Velocity);
            SampleListenerMotion(previousListenerPose);
        }

        /// <summary>Samples the velocity when <paramref name="fixedStep"/> is the loop
        /// <c>velocityUpdateMode</c> picks (<see cref="AudioSystem.UpdatesInFixedStep"/>). When the
        /// picked loop changes, sampling starts again from the next position and the last velocity
        /// is kept until then (Unbound's choice, unmeasured).</summary>
        internal bool SampleMotion(bool fixedStep, double deltaTime, AudioListenerPose? previousListenerPose = null)
        {
            bool inFixedStep = AudioSystem.UpdatesInFixedStep(m_VelocityUpdateMode, m_GameObject);
            if (inFixedStep != fixedStep) return inFixedStep;
            if (inFixedStep != m_MotionInFixedStep)
            {
                m_MotionInFixedStep = inFixedStep;
                m_HasLastPosition = false;
            }
            if (!fixedStep)
            {
                UpdateMotion(deltaTime, previousListenerPose);
                return false;
            }
            // The step's simulated pose, not an interpolated Transform's (Unbound's choice, unmeasured).
            var position = AudioSystem.FixedStepPosition(transform);
            AudioSystem.SampleMotion(m_GameObject, true, position, deltaTime,
                ref m_LastPosition, ref m_HasLastPosition, ref m_Velocity);
            SampleListenerMotion(previousListenerPose);
            return true;
        }

        void SampleListenerMotion(AudioListenerPose? previousListenerPose = null)
        {
            m_ListenerPose = previousListenerPose ?? AudioSystem.s_HearingPose;
            m_DopplerListenerPosition = AudioSystem.s_HearingPose.Position;
            m_SampledListenerVelocity = AudioSystem.s_HearingVelocity;
        }

        internal void UpdateContainerRuntime()
        {
            if (m_Resource is AudioRandomContainer && m_ContainerRuntime != null)
                m_ContainerRuntime.Update();
        }

        internal bool IsContainerVoicePlaying =>
            m_Resource is AudioRandomContainer && m_ContainerRuntime != null && m_ContainerRuntime.IsPlaying();

        internal void OnAudioResetContainer()
        {
            m_ContainerRuntime?.OnAudioReset();
        }

        // ------------------------------------------------------------------ engine hooks

        internal override void OnEngineEnable()
        {
            bool allowPlayOnAwake = !EditorSession.InteractiveEditMode || Application.IsPlayingRuntime;
            m_PendingPlayOnAwake = allowPlayOnAwake && Compat.MainThreadContextsMeasured && m_PlayOnAwake && m_Resource == null;
            m_HasAudioFrame = false;
            m_HasSentPacket = false;
            AudioSystem.Add(this);
            m_HasLastPosition = false;
            m_Velocity = Vector3.zero;
            m_Dirty = true;
            if (allowPlayOnAwake && m_PlayOnAwake && m_Resource != null) Play();
        }

        internal override void OnEngineDisable()
        {
            m_PendingPlayOnAwake = false;
            m_HasSentPacket = false;
            AudioSystem.Remove(this);
            if ((m_Handle != 0 || m_ContainerRuntime != null) && AudioSystem.IsCallerAllowed()) StopInternal();
        }

        internal override void OnEngineDestroyRequested()
        {
            if (AudioSystem.IsCallerAllowed() && Compat.AudioSourceDestroyRequestMeasured) StopInternal();
        }

        internal override void OnEngineDestroy()
        {
            if (m_ContainerRuntime != null)
            {
                m_ContainerRuntime.Dispose();
                m_ContainerRuntime = null;
            }
            m_HasSentPacket = false;
            m_DeferredClipPresent = false;
            AudioSystem.Remove(this);
            if (m_Handle != 0)
            {
                AudioBackend.Current.ReleaseSource(m_Handle);
                m_Handle = 0;
            }
            ReleaseStreamBuffers();
        }

        internal override void OnAttached()
        {
            base.OnAttached();
            // Loads and clones take their first reservation from the keys they receive.
            if (!Compat.AudioSourceCurveStorageMeasured || ComponentFactory.IsDeserializing) return;
            m_RolloffReservedKeys = m_RolloffCurve.length;
            m_SpatialBlendReservedKeys = m_SpatialBlendCurve.length;
            m_SpreadReservedKeys = m_SpreadCurve.length;
            m_ReverbZoneMixReservedKeys = m_ReverbZoneMixCurve.length;
        }

        internal override void CopyFrom(Component source, Func<Object, Object> remap)
        {
            var s = (AudioSource)source;
            m_Resource = s.m_Resource;
            m_Clip = s.m_Clip;
            m_OutputGroup = s.m_OutputGroup;
            m_Volume = s.m_Volume;
            m_Pitch = s.m_Pitch;
            m_Loop = s.m_Loop;
            m_Mute = s.m_Mute;
            m_PlayOnAwake = s.m_PlayOnAwake;
            m_Priority = s.m_Priority;
            m_PanStereo = s.m_PanStereo;
            m_DopplerLevel = s.m_DopplerLevel;
            m_MinDistance = s.m_MinDistance;
            m_MaxDistance = s.m_MaxDistance;
            m_RolloffMode = s.m_RolloffMode;
            m_BypassEffects = s.m_BypassEffects;
            m_BypassListenerEffects = s.m_BypassListenerEffects;
            m_BypassReverbZones = s.m_BypassReverbZones;
            m_IgnoreListenerVolume = s.m_IgnoreListenerVolume;
            m_IgnoreListenerPause = s.m_IgnoreListenerPause;
            m_Spatialize = s.m_Spatialize;
            m_SpatializePostEffects = s.m_SpatializePostEffects;
            m_VelocityUpdateMode = s.m_VelocityUpdateMode;
            AudioSystem.UpdateSourceFixedMode(this);
            AssignCurve(ref m_RolloffCurve, ref m_RolloffReservedKeys, new AnimationCurve(s.m_RolloffCurve.keys));
            AssignCurve(ref m_SpatialBlendCurve, ref m_SpatialBlendReservedKeys, new AnimationCurve(s.m_SpatialBlendCurve.keys));
            AssignCurve(ref m_SpreadCurve, ref m_SpreadReservedKeys, new AnimationCurve(s.m_SpreadCurve.keys));
            AssignCurve(ref m_ReverbZoneMixCurve, ref m_ReverbZoneMixReservedKeys, new AnimationCurve(s.m_ReverbZoneMixCurve.keys));
            m_Dirty = true;
            m_CurvesDirty = true;
        }

        internal override void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            T Resolve<T>(string key) where T : Object
            {
                var r = body.Ref(key);
                return r.IsNull || resolver == null ? null : resolver.Resolve(r, typeof(T)) as T;
            }
            m_OutputGroup = Resolve<AudioMixerGroup>("OutputAudioMixerGroup");
            // Unity 6 serializes the AudioResource; earlier releases the clip.
            m_Resource = Resolve<AudioResource>("m_Resource") ?? Resolve<AudioClip>("m_audioClip");
            m_Clip = m_Resource as AudioClip;
            m_PlayOnAwake = body.Bool("m_PlayOnAwake", true);
            m_Volume = Mathf.Clamp01(body.Float("m_Volume", 1f));
            m_Pitch = body.Float("m_Pitch", 1f);
            m_Loop = body.Bool("Loop");
            m_Mute = body.Bool("Mute");
            m_Spatialize = body.Bool("Spatialize");
            m_SpatializePostEffects = body.Bool("SpatializePostEffects");
            m_Priority = body.Int("Priority", 128);
            m_DopplerLevel = body.Float("DopplerLevel", 1f);
            m_MinDistance = body.Float("MinDistance", 1f);
            m_MaxDistance = body.Float("MaxDistance", 500f);
            m_PanStereo = body.Float("Pan2D");
            m_RolloffMode = (AudioRolloffMode)body.Int("rolloffMode");
            m_BypassEffects = body.Bool("BypassEffects");
            m_BypassListenerEffects = body.Bool("BypassListenerEffects");
            m_BypassReverbZones = body.Bool("BypassReverbZones");
            AnimationCurve Curve(string key, AnimationCurve fallback) =>
                body.Get(key) is YNode node && node.Kind == YKind.Map && (node.Get("m_Curve")?.Count ?? 0) > 0 ? BuiltinReaders.AnimationCurve(node) : fallback;
            AssignCurve(ref m_RolloffCurve, ref m_RolloffReservedKeys, Curve("rolloffCustomCurve", m_RolloffCurve));
            AssignCurve(ref m_SpatialBlendCurve, ref m_SpatialBlendReservedKeys, Curve("panLevelCustomCurve", m_SpatialBlendCurve));
            AssignCurve(ref m_SpreadCurve, ref m_SpreadReservedKeys, Curve("spreadCustomCurve", m_SpreadCurve));
            AssignCurve(ref m_ReverbZoneMixCurve, ref m_ReverbZoneMixReservedKeys, Curve("reverbZoneMixCustomCurve", m_ReverbZoneMixCurve));
            m_Dirty = true;
            m_CurvesDirty = true;
        }

        internal override void WriteSerialized(UnityYamlWriter.Writer w)
        {
            w.Bool("m_Enabled", m_Enabled);
            w.Int("serializedVersion", 4);
            w.Ref("OutputAudioMixerGroup", m_OutputGroup);
            w.Ref("m_audioClip", m_Clip);
            w.Ref("m_Resource", m_Resource ?? m_Clip);
            w.Bool("m_PlayOnAwake", m_PlayOnAwake);
            w.Float("m_Volume", m_Volume);
            w.Float("m_Pitch", m_Pitch);
            w.Bool("Loop", m_Loop);
            w.Bool("Mute", m_Mute);
            w.Bool("Spatialize", m_Spatialize);
            w.Bool("SpatializePostEffects", m_SpatializePostEffects);
            w.Int("Priority", m_Priority);
            w.Float("DopplerLevel", m_DopplerLevel);
            w.Float("MinDistance", m_MinDistance);
            w.Float("MaxDistance", m_MaxDistance);
            w.Float("Pan2D", m_PanStereo);
            w.Int("rolloffMode", (int)m_RolloffMode);
            w.Bool("BypassEffects", m_BypassEffects);
            w.Bool("BypassListenerEffects", m_BypassListenerEffects);
            w.Bool("BypassReverbZones", m_BypassReverbZones);
            w.AnimationCurveField("rolloffCustomCurve", WithDefaultWeights(m_RolloffCurve));
            w.AnimationCurveField("panLevelCustomCurve", WithDefaultWeights(m_SpatialBlendCurve));
            w.AnimationCurveField("spreadCustomCurve", WithDefaultWeights(m_SpreadCurve));
            w.AnimationCurveField("reverbZoneMixCustomCurve", WithDefaultWeights(m_ReverbZoneMixCurve));
        }

        static AnimationCurve WithDefaultWeights(AnimationCurve curve)
        {
            if (curve == null) return null;
            var keys = curve.keys;
            bool needsPatch = false;
            for (int i = 0; i < keys.Length; i++)
            {
                if (keys[i].inWeight == 0f && keys[i].outWeight == 0f && keys[i].weightedMode == WeightedMode.None)
                {
                    needsPatch = true;
                    break;
                }
            }
            if (!needsPatch) return curve;
            const float defaultWeight = 1f / 3f;
            for (int i = 0; i < keys.Length; i++)
            {
                if (keys[i].inWeight == 0f && keys[i].outWeight == 0f && keys[i].weightedMode == WeightedMode.None)
                {
                    keys[i].inWeight = defaultWeight;
                    keys[i].outWeight = defaultWeight;
                }
            }
            return new AnimationCurve(keys) { preWrapMode = curve.preWrapMode, postWrapMode = curve.postWrapMode };
        }
    }
}
