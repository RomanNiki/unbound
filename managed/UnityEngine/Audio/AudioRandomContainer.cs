using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.Playables;
using Object = UnityEngine.Object;

namespace UnityEngine
{
    internal partial struct PlayableSettings
    {
        internal AudioContainerElement m_Element;
        internal double m_ScheduledTime;
        internal float m_PitchOffset;
        internal float m_VolumeOffset;
        internal double m_TriggerTimeOffset;

        public readonly AudioContainerElement element => m_Element;
        public readonly double scheduledTime => m_ScheduledTime;
        public readonly float pitchOffset => m_PitchOffset;
        public readonly float volumeOffset => m_VolumeOffset;
        public readonly double triggerTimeOffset => m_TriggerTimeOffset;
    }

    internal partial struct ActivePlayable
    {
        internal PlayableSettings m_Settings;
        internal PlayableHandle m_ClipPlayableHandle;

        public readonly PlayableSettings settings => m_Settings;
        public readonly PlayableHandle clipPlayableHandle => m_ClipPlayableHandle;
    }
}

namespace UnityEngine.Audio
{
    internal enum AudioRandomContainerAutomaticTriggerMode
    {
        Pulse = 0,
        Offset = 1,
    }

    internal enum AudioRandomContainerLoopMode
    {
        Infinite = 0,
        Clips = 1,
        Cycles = 2,
    }

    internal enum AudioRandomContainerPlaybackMode
    {
        Sequential = 0,
        Shuffle = 1,
        Random = 2,
    }

    internal enum AudioRandomContainerTriggerMode
    {
        Manual = 0,
        Automatic = 1,
    }

    /// <summary>
    /// One entry in an <see cref="AudioRandomContainer"/>: an <see cref="AudioClip"/> reference,
    /// an enable toggle, and a dB volume offset clamped to [-80, 0] dB (matches the Unity
    /// 6000.0.71f1 Editor, tests/projects/audiorandomcontainer).
    /// </summary>
    [ClassId(1233149941)]
    internal sealed partial class AudioContainerElement : Object
    {
        internal const float MinVolumeDb = -80f;
        internal const float MaxVolumeDb = 0f;

        internal AudioClip m_AudioClip;
        internal float m_Volume;
        internal bool m_Enabled = true;

        internal AudioContainerElement() { }

        internal AudioClip audioClip
        {
            get => m_AudioClip;
            set
            {
                if (value == null) value = null;
                if (ReferenceEquals(m_AudioClip, value)) return;
                m_AudioClip = value;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal float volume
        {
            get => m_Volume;
            set
            {
                float clamped = ClampVolumeDb(value);
                if (m_Volume == clamped) return;
                m_Volume = clamped;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal bool enabled
        {
            get => m_Enabled;
            set
            {
                if (m_Enabled == value) return;
                m_Enabled = value;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal static float ClampVolumeDb(float value) => AudioRandomContainer.ClampFinite(value, MinVolumeDb, MaxVolumeDb);

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            if (!Compat.AudioRandomContainerMeasured)
            {
                Stubs.NotImplemented("UnityEngine.Audio.AudioContainerElement (asset load)");
                return;
            }
            var clipRef = body.Ref("m_AudioClip");
            m_AudioClip = clipRef.IsNull || resolver == null ? null : resolver.Resolve(clipRef, typeof(AudioClip)) as AudioClip;
            m_Volume = ClampVolumeDb(body.Float("m_Volume", 0f));
            m_Enabled = body.Bool("m_Enabled", true);
        }

        internal AudioContainerElement CloneObject()
        {
            var copy = new AudioContainerElement
            {
                m_Name = m_Name,
                m_AudioClip = m_AudioClip,
                m_Volume = m_Volume,
                m_Enabled = m_Enabled,
            };
            return copy;
        }
    }

    /// <summary>
    /// A serialized audio container resource holding a list of <see cref="AudioContainerElement"/>
    /// items with playback order, trigger mode, loop count, and volume/pitch/timing randomization
    /// settings (matches the Unity 6000.0.71f1 Editor, tests/projects/audiorandomcontainer).
    /// </summary>
    [ExcludeFromPreset]
    [ClassId(1307931743)]
    internal sealed partial class AudioRandomContainer : AudioResource
    {
        internal const float MinVolumeDb = -80f;
        internal const float MaxVolumeDb = 0f;
        internal const float MaxVolumeRangeDb = 80f;
        internal const float MinPitchCents = -1200f;
        internal const float MaxPitchCents = 1200f;
        internal const float MinTriggerTime = 0f;
        internal const float MaxTriggerTime = 120f;
        internal const float MinTriggerTimeRange = -60f;
        internal const float MaxTriggerTimeRange = 60f;
        internal const float MinInfinitePulseTime = 0.01f;
        internal const int MinLoopCount = 1;
        internal const int MaxLoopCount = 10000;
        internal const int MinLoopCountRange = -10;
        internal const int MaxLoopCountRange = 10;

        internal float m_Volume;
        internal float m_Pitch;
        internal float m_AutomaticTriggerTime;
        internal int m_LoopCount = 1;
        internal Vector2 m_VolumeRandomizationRange;
        internal Vector2 m_PitchRandomizationRange;
        internal Vector2 m_AutomaticTriggerTimeRandomizationRange;
        internal Vector2 m_LoopCountRandomizationRange;
        internal AudioContainerElement[] m_Elements = Array.Empty<AudioContainerElement>();
        internal int m_AvoidRepeatingLast;
        internal AudioRandomContainerPlaybackMode m_PlaybackMode = AudioRandomContainerPlaybackMode.Sequential;
        internal AudioRandomContainerTriggerMode m_TriggerMode = AudioRandomContainerTriggerMode.Automatic;
        internal AudioRandomContainerAutomaticTriggerMode m_AutomaticTriggerMode = AudioRandomContainerAutomaticTriggerMode.Offset;
        internal AudioRandomContainerLoopMode m_LoopMode = AudioRandomContainerLoopMode.Cycles;
        internal bool m_VolumeRandomizationEnabled;
        internal bool m_PitchRandomizationEnabled;
        internal bool m_AutomaticTriggerTimeRandomizationEnabled;
        internal bool m_LoopCountRandomizationEnabled;

        List<AudioRandomContainerRuntime> m_Observers;

        internal enum ChangeEventType
        {
            Volume = 0,
            Pitch = 1,
            List = 2,
        }

        internal AudioRandomContainer() { }

        internal static float ClampFinite(float value, float min, float max) =>
            float.IsNaN(value) ? Math.Clamp(0f, min, max) : Math.Clamp(value, min, max);

        internal static int ClampFiniteRoundToInt(float value, int min, int max)
        {
            if (float.IsNaN(value)) return Math.Clamp(0, min, max);
            if (float.IsPositiveInfinity(value)) return max;
            if (float.IsNegativeInfinity(value)) return min;
            return Mathf.Clamp(Mathf.RoundToInt(value), min, max);
        }

        internal float volume
        {
            get => m_Volume;
            set
            {
                float clamped = ClampFinite(value, MinVolumeDb, MaxVolumeDb);
                if (m_Volume == clamped) return;
                m_Volume = clamped;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
                NotifyObservers(ChangeEventType.Volume);
            }
        }

        internal Vector2 volumeRandomizationRange
        {
            get => m_VolumeRandomizationRange;
            set
            {
                var clamped = new Vector2(
                    ClampFinite(value.x, MinVolumeDb, 0f),
                    ClampFinite(value.y, 0f, MaxVolumeRangeDb));
                if (m_VolumeRandomizationRange == clamped) return;
                m_VolumeRandomizationRange = clamped;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal bool volumeRandomizationEnabled
        {
            get => m_VolumeRandomizationEnabled;
            set
            {
                if (m_VolumeRandomizationEnabled == value) return;
                m_VolumeRandomizationEnabled = value;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal float pitch
        {
            get => m_Pitch;
            set
            {
                float clamped = ClampFinite(value, MinPitchCents, MaxPitchCents);
                if (m_Pitch == clamped) return;
                m_Pitch = clamped;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
                NotifyObservers(ChangeEventType.Pitch);
            }
        }

        internal Vector2 pitchRandomizationRange
        {
            get => m_PitchRandomizationRange;
            set
            {
                var clamped = new Vector2(
                    ClampFinite(value.x, MinPitchCents, 0f),
                    ClampFinite(value.y, 0f, MaxPitchCents));
                if (m_PitchRandomizationRange == clamped) return;
                m_PitchRandomizationRange = clamped;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal bool pitchRandomizationEnabled
        {
            get => m_PitchRandomizationEnabled;
            set
            {
                if (m_PitchRandomizationEnabled == value) return;
                m_PitchRandomizationEnabled = value;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal AudioContainerElement[] elements
        {
            get
            {
                var copy = new AudioContainerElement[m_Elements.Length];
                Array.Copy(m_Elements, copy, m_Elements.Length);
                return copy;
            }
            set
            {
                var next = value ?? Array.Empty<AudioContainerElement>();
                bool same = next.Length == m_Elements.Length;
                for (int i = 0; same && i < next.Length; i++)
                {
                    var elem = next[i] == null ? null : next[i];
                    same = ReferenceEquals(elem, m_Elements[i]);
                }
                if (same) return;
                m_Elements = new AudioContainerElement[next.Length];
                for (int i = 0; i < next.Length; i++)
                    m_Elements[i] = next[i] == null ? null : next[i];
                m_AvoidRepeatingLast = ClampAvoidRepeatingLast(m_AvoidRepeatingLast);
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
                NotifyObservers(ChangeEventType.List);
            }
        }

        internal AudioRandomContainerTriggerMode triggerMode
        {
            get => m_TriggerMode;
            set
            {
                if (m_TriggerMode == value) return;
                m_TriggerMode = value;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal AudioRandomContainerPlaybackMode playbackMode
        {
            get => m_PlaybackMode;
            set
            {
                if (m_PlaybackMode == value) return;
                m_PlaybackMode = value;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal int avoidRepeatingLast
        {
            get => m_AvoidRepeatingLast;
            set
            {
                int clamped = ClampAvoidRepeatingLast(value);
                if (m_AvoidRepeatingLast == clamped) return;
                m_AvoidRepeatingLast = clamped;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal AudioRandomContainerAutomaticTriggerMode automaticTriggerMode
        {
            get => m_AutomaticTriggerMode;
            set
            {
                if (m_AutomaticTriggerMode == value) return;
                m_AutomaticTriggerMode = value;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal float automaticTriggerTime
        {
            get => m_AutomaticTriggerTime;
            set
            {
                float clamped = ClampFinite(value, MinTriggerTime, MaxTriggerTime);
                if (m_AutomaticTriggerTime == clamped) return;
                m_AutomaticTriggerTime = clamped;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal Vector2 automaticTriggerTimeRandomizationRange
        {
            get => m_AutomaticTriggerTimeRandomizationRange;
            set
            {
                var clamped = new Vector2(
                    ClampFinite(value.x, MinTriggerTimeRange, 0f),
                    ClampFinite(value.y, 0f, MaxTriggerTimeRange));
                if (m_AutomaticTriggerTimeRandomizationRange == clamped) return;
                m_AutomaticTriggerTimeRandomizationRange = clamped;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal bool automaticTriggerTimeRandomizationEnabled
        {
            get => m_AutomaticTriggerTimeRandomizationEnabled;
            set
            {
                if (m_AutomaticTriggerTimeRandomizationEnabled == value) return;
                m_AutomaticTriggerTimeRandomizationEnabled = value;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal AudioRandomContainerLoopMode loopMode
        {
            get => m_LoopMode;
            set
            {
                if (m_LoopMode == value) return;
                m_LoopMode = value;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal int loopCount
        {
            get => m_LoopCount;
            set
            {
                int clamped = Mathf.Clamp(value, MinLoopCount, MaxLoopCount);
                if (m_LoopCount == clamped) return;
                m_LoopCount = clamped;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal Vector2 loopCountRandomizationRange
        {
            get => m_LoopCountRandomizationRange;
            set
            {
                int min = ClampFiniteRoundToInt(value.x, MinLoopCountRange, 0);
                int max = ClampFiniteRoundToInt(value.y, 0, MaxLoopCountRange);
                var clamped = new Vector2(min, max);
                if (m_LoopCountRandomizationRange == clamped) return;
                m_LoopCountRandomizationRange = clamped;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal bool loopCountRandomizationEnabled
        {
            get => m_LoopCountRandomizationEnabled;
            set
            {
                if (m_LoopCountRandomizationEnabled == value) return;
                m_LoopCountRandomizationEnabled = value;
                Unbound.Runtime.EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        internal void AddObserver(AudioRandomContainerRuntime observer)
        {
            if (observer == null) return;
            m_Observers ??= new List<AudioRandomContainerRuntime>(2);
            if (!m_Observers.Contains(observer)) m_Observers.Add(observer);
        }

        internal void RemoveObserver(AudioRandomContainerRuntime observer)
        {
            m_Observers?.Remove(observer);
        }

        internal void NotifyObservers(ChangeEventType eventType)
        {
            if (m_Observers == null || m_Observers.Count == 0) return;
            for (int i = m_Observers.Count - 1; i >= 0; i--)
                m_Observers[i].Notify(eventType);
        }

        internal int GetNumValidElements()
        {
            int valid = 0;
            for (int i = 0; i < m_Elements.Length; i++)
            {
                var element = m_Elements[i];
                if (element != null && !element.m_Destroyed && element.m_Enabled
                    && element.m_AudioClip != null && !element.m_AudioClip.m_Destroyed)
                    valid++;
            }
            return valid;
        }

        internal int ClampAvoidRepeatingLast(int value)
        {
            int max = Math.Max(0, GetNumValidElements() - 1);
            return Mathf.Clamp(value, 0, max);
        }

        internal bool TimeSettingsAreValidForInfiniteLoop()
        {
            if (m_AutomaticTriggerMode != AudioRandomContainerAutomaticTriggerMode.Pulse) return true;
            if (m_AutomaticTriggerTime >= MinInfinitePulseTime) return true;
            return m_AutomaticTriggerTimeRandomizationEnabled && m_AutomaticTriggerTimeRandomizationRange.y >= MinInfinitePulseTime;
        }

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            if (!Compat.AudioRandomContainerMeasured)
            {
                Stubs.NotImplemented("UnityEngine.Audio.AudioRandomContainer (asset load)");
                return;
            }
            m_Volume = ClampFinite(body.Float("m_Volume", 0f), MinVolumeDb, MaxVolumeDb);
            m_Pitch = ClampFinite(body.Float("m_Pitch", 0f), MinPitchCents, MaxPitchCents);
            m_AutomaticTriggerTime = ClampFinite(body.Float("m_AutomaticTriggerTime", 0f), MinTriggerTime, MaxTriggerTime);
            m_LoopCount = Mathf.Clamp(body.Int("m_LoopCount", 1), MinLoopCount, MaxLoopCount);

            var volRange = body.Vector2("m_VolumeRandomizationRange");
            m_VolumeRandomizationRange = new Vector2(ClampFinite(volRange.x, MinVolumeDb, 0f), ClampFinite(volRange.y, 0f, MaxVolumeRangeDb));

            var pitchRange = body.Vector2("m_PitchRandomizationRange");
            m_PitchRandomizationRange = new Vector2(ClampFinite(pitchRange.x, MinPitchCents, 0f), ClampFinite(pitchRange.y, 0f, MaxPitchCents));

            var timeRange = body.Vector2("m_AutomaticTriggerTimeRandomizationRange");
            m_AutomaticTriggerTimeRandomizationRange = new Vector2(ClampFinite(timeRange.x, MinTriggerTimeRange, 0f), ClampFinite(timeRange.y, 0f, MaxTriggerTimeRange));

            var loopRange = body.Vector2("m_LoopCountRandomizationRange");
            m_LoopCountRandomizationRange = new Vector2(
                ClampFiniteRoundToInt(loopRange.x, MinLoopCountRange, 0),
                ClampFiniteRoundToInt(loopRange.y, 0, MaxLoopCountRange));

            List<AudioContainerElement> elements = null;
            foreach (var item in body.Get("m_Elements")?.Seq() ?? Array.Empty<YNode>())
            {
                var r = item.AsRef();
                var elem = r.IsNull || resolver == null ? null : resolver.Resolve(r, typeof(AudioContainerElement)) as AudioContainerElement;
                (elements ??= new List<AudioContainerElement>()).Add(elem);
            }
            m_Elements = elements != null ? elements.ToArray() : Array.Empty<AudioContainerElement>();

            m_AvoidRepeatingLast = Math.Max(0, body.Int("m_AvoidRepeatingLast", 0));
            m_PlaybackMode = (AudioRandomContainerPlaybackMode)body.Int("m_PlaybackMode", (int)AudioRandomContainerPlaybackMode.Sequential);
            m_TriggerMode = (AudioRandomContainerTriggerMode)body.Int("m_TriggerMode", (int)AudioRandomContainerTriggerMode.Automatic);
            m_AutomaticTriggerMode = (AudioRandomContainerAutomaticTriggerMode)body.Int("m_AutomaticTriggerMode", (int)AudioRandomContainerAutomaticTriggerMode.Offset);
            m_LoopMode = (AudioRandomContainerLoopMode)body.Int("m_LoopMode", (int)AudioRandomContainerLoopMode.Cycles);
            m_VolumeRandomizationEnabled = body.Bool("m_VolumeRandomizationEnabled", false);
            m_PitchRandomizationEnabled = body.Bool("m_PitchRandomizationEnabled", false);
            m_AutomaticTriggerTimeRandomizationEnabled = body.Bool("m_AutomaticTriggerTimeRandomizationEnabled", false);
            m_LoopCountRandomizationEnabled = body.Bool("m_LoopCountRandomizationEnabled", false);

            // Match Unity's CheckConsistency: an Infinite Pulse container enforces the 0.01s floor on load.
            if (m_LoopMode == AudioRandomContainerLoopMode.Infinite
                && m_AutomaticTriggerMode == AudioRandomContainerAutomaticTriggerMode.Pulse
                && !TimeSettingsAreValidForInfiniteLoop())
            {
                m_AutomaticTriggerTime = Mathf.Clamp(m_AutomaticTriggerTime, MinInfinitePulseTime, MaxTriggerTime);
            }
        }

        internal AudioRandomContainer CloneObject()
        {
            var elementsCopy = m_Elements.Length == 0
                ? Array.Empty<AudioContainerElement>()
                : new AudioContainerElement[m_Elements.Length];
            if (elementsCopy.Length > 0) Array.Copy(m_Elements, elementsCopy, elementsCopy.Length);
            return new AudioRandomContainer
            {
                m_Name = m_Name,
                m_Volume = m_Volume,
                m_Pitch = m_Pitch,
                m_AutomaticTriggerTime = m_AutomaticTriggerTime,
                m_LoopCount = m_LoopCount,
                m_VolumeRandomizationRange = m_VolumeRandomizationRange,
                m_PitchRandomizationRange = m_PitchRandomizationRange,
                m_AutomaticTriggerTimeRandomizationRange = m_AutomaticTriggerTimeRandomizationRange,
                m_LoopCountRandomizationRange = m_LoopCountRandomizationRange,
                m_Elements = elementsCopy,
                m_AvoidRepeatingLast = m_AvoidRepeatingLast,
                m_PlaybackMode = m_PlaybackMode,
                m_TriggerMode = m_TriggerMode,
                m_AutomaticTriggerMode = m_AutomaticTriggerMode,
                m_LoopMode = m_LoopMode,
                m_VolumeRandomizationEnabled = m_VolumeRandomizationEnabled,
                m_PitchRandomizationEnabled = m_PitchRandomizationEnabled,
                m_AutomaticTriggerTimeRandomizationEnabled = m_AutomaticTriggerTimeRandomizationEnabled,
                m_LoopCountRandomizationEnabled = m_LoopCountRandomizationEnabled,
            };
        }
    }
}

namespace Unbound.Runtime
{
    /// <summary>
    /// Playback controller for an <see cref="AudioSource"/> whose <see cref="AudioSource.resource"/>
    /// is an <see cref="AudioRandomContainer"/>. Reuses pooled mixer voice handles and pre-allocated
    /// selection buffers so per-frame updates and triggers stay allocation-free (matches the Unity
    /// 6000.0.71f1 Editor, tests/projects/audiorandomcontainer).
    /// </summary>
    internal sealed class AudioRandomContainerRuntime
    {
        internal const float MinSanitizedSourcePitch = 0.0001f;
        internal const float MaxLinearPitch = 3f;
        const double ScheduleLookaheadSeconds = 0.1;
        const int MaxTriggersPerUpdate = 64;

        internal const string SanitizedPitchWarning =
            "Unity automatically changed the pitch value of the AudioSource because the value was invalid. The pitch value must be above 0 when the AudioResource is an AudioRandomContainer. Unity changes negative numbers to their absolute value.";

        internal const string InfinitePulseStopWarning =
            "AudioSource Stopped: Triggering an infinite amount of samples at the same time in audio random containers is not supported. (Because 'automatic trigger mode' was set to 'pulse', 'time' was set to a very small number, and 'AudioSource.loop' was set to 'infinite'.)";

        enum PlaybackState
        {
            Starting = 0,
            Paused = 1,
            Playing = 2,
            Stopped = 3,
        }

        struct ActiveVoice
        {
            internal ulong Handle;
            internal bool Active;
            internal AudioContainerElement Element;
            internal AudioClip Clip;
            internal float VolumeOffsetDb;
            internal float PitchOffsetCents;
            internal float PlayableVolume;
            internal double ScheduledTime;
            internal double TriggerTimeOffset;
            internal double ExpectedEndDspTime;
        }

        static int s_SeedCounter = 1;

        readonly AudioSource m_Source;
        AudioRandomContainer m_Container;
        PlaybackState m_State = PlaybackState.Stopped;
        bool m_HasStarted;
        double m_ElapsedTime;
        double m_LastDspTime;
        double m_NextTriggerTime;
        int m_RemainingClips;

        // Reusable voice slots (pooled handles are retained across triggers and freed on Dispose).
        ActiveVoice[] m_Voices = Array.Empty<ActiveVoice>();
        int m_VoiceCapacity;
        int m_ActiveVoiceCount;

        // Reusable element-selection state (zero allocations during playback).
        readonly List<AudioContainerElement> m_ValidElements = new List<AudioContainerElement>(8);
        AudioRandomContainerPlaybackMode m_LastPlaybackMode;
        int m_SequentialIndex;
        int[] m_ShuffleHistory = Array.Empty<int>();
        int m_ShuffleHistoryLen;
        int m_ShufflePlayedCount;
        int[] m_RandomHistory = Array.Empty<int>();
        int m_RandomHistoryLen;
        int m_RandomHistoryCursor;
        int[] m_CandidateScratch = Array.Empty<int>();
        int[] m_BlockedGen = Array.Empty<int>();
        int m_BlockedEpoch;
        uint m_RngState;

        internal AudioRandomContainerRuntime(AudioSource source, AudioRandomContainer container)
        {
            m_Source = source;
            m_RngState = (uint)(Environment.TickCount ^ (System.Threading.Interlocked.Increment(ref s_SeedCounter) * 0x9E3779B9u));
            if (m_RngState == 0) m_RngState = 0x6D2B79F5u;
            SetContainer(container);
        }

        internal void SetContainer(AudioRandomContainer container)
        {
            if (ReferenceEquals(m_Container, container)) return;
            m_Container?.RemoveObserver(this);
            m_Container = container;
            m_Container?.AddObserver(this);
            Reset();
        }

        internal void Reset()
        {
            Stop();
            ResetSelectionLogic();
        }

        void ResetSelectionLogic()
        {
            m_SequentialIndex = 0;
            m_ShufflePlayedCount = 0;
            ClearHistory(m_ShuffleHistory, m_ShuffleHistoryLen);
            m_RandomHistoryCursor = 0;
            ClearHistory(m_RandomHistory, m_RandomHistoryLen);
        }

        static void ClearHistory(int[] buffer, int length)
        {
            for (int i = 0; i < length; i++) buffer[i] = -1;
        }

        internal static void SanitizeAudioSourcePitch(AudioSource source)
        {
            if (source == null) return;
            if (!float.IsFinite(source.m_Pitch) || source.m_Pitch < MinSanitizedSourcePitch)
            {
                Debug.LogWarning(SanitizedPitchWarning, source);
                float sanitized = float.IsNaN(source.m_Pitch)
                    ? MinSanitizedSourcePitch
                    : Mathf.Clamp(Mathf.Abs(source.m_Pitch), MinSanitizedSourcePitch, MaxLinearPitch);
                source.SetPitchWithoutNotify(sanitized);
            }
        }

        uint NextRandomU32()
        {
            uint x = m_RngState;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            m_RngState = x != 0 ? x : 0x6D2B79F5u;
            return m_RngState;
        }

        float NextUniform(float min, float max)
        {
            if (max <= min) return min;
            float u = (NextRandomU32() & 0xFFFFFFu) / (float)0x1000000u;
            return min + (max - min) * u;
        }

        float GetRandomTriggerTime()
        {
            if (m_Container == null || m_Container.m_TriggerMode == AudioRandomContainerTriggerMode.Manual)
                return 0f;
            float t = m_Container.m_AutomaticTriggerTime;
            if (m_Container.m_AutomaticTriggerTimeRandomizationEnabled)
            {
                t += NextUniform(m_Container.m_AutomaticTriggerTimeRandomizationRange.x, m_Container.m_AutomaticTriggerTimeRandomizationRange.y);
                return AudioRandomContainer.ClampFinite(t, AudioRandomContainer.MinInfinitePulseTime, AudioRandomContainer.MaxTriggerTime);
            }
            return AudioRandomContainer.ClampFinite(t, AudioRandomContainer.MinTriggerTime, AudioRandomContainer.MaxTriggerTime);
        }

        int GetRandomClipCount()
        {
            if (m_Container == null) return 0;
            int valid = m_Container.GetNumValidElements();
            if (valid <= 0) return 0;
            if (m_Container.m_TriggerMode == AudioRandomContainerTriggerMode.Manual) return 1;
            if (m_Container.m_LoopMode == AudioRandomContainerLoopMode.Infinite) return valid;

            int count = m_Container.m_LoopCount;
            if (m_Container.m_LoopCountRandomizationEnabled)
            {
                float delta = NextUniform(
                    m_Container.m_LoopCountRandomizationRange.x - 0.499f,
                    m_Container.m_LoopCountRandomizationRange.y + 0.499f);
                count += Mathf.RoundToInt(delta);
            }
            count = Math.Max(1, count);
            return m_Container.m_LoopMode == AudioRandomContainerLoopMode.Cycles ? count * valid : count;
        }

        float ComputePlayableVolume(AudioContainerElement element, float volumeOffsetDb)
        {
            float totalDb = m_Container.m_Volume + volumeOffsetDb + element.m_Volume;
            if (!float.IsFinite(totalDb)) return 0f;
            float linear = MathF.Pow(10f, totalDb / 20f);
            return float.IsFinite(linear) ? Mathf.Clamp01(linear) : 0f;
        }

        float GetLinearPitch(float pitchOffsetCents)
        {
            SanitizeAudioSourcePitch(m_Source);
            double cents = (double)m_Container.m_Pitch + pitchOffsetCents;
            if (!double.IsFinite(cents)) cents = 0.0;
            double ratio = Math.Pow(2.0, cents / 1200.0);
            float linear = (float)(ratio * m_Source.m_Pitch);
            return float.IsFinite(linear) ? Mathf.Clamp(linear, 0f, MaxLinearPitch) : 1f;
        }

        internal void Play(double delay)
        {
            if (m_Container == null || m_Container.m_Destroyed)
            {
                Debug.LogWarning($"Audio source {m_Source.m_GameObject?.m_Name} can not play as the referenced container is null.", m_Source);
                return;
            }
            SanitizeAudioSourcePitch(m_Source);
            m_Container.AddObserver(this);

            int count = GetRandomClipCount();
            m_RemainingClips = count;
            if (count <= 0)
            {
                Debug.LogWarning($"Audio source {m_Source.m_GameObject?.m_Name} can not play container {m_Container.m_Name} as it has no valid and enabled audio clips.", m_Source);
                return;
            }

            if (m_Container.m_TriggerMode == AudioRandomContainerTriggerMode.Automatic)
            {
                ResetSelectionLogic();
                StopActiveVoices();
            }
            else if (m_State == PlaybackState.Paused)
            {
                // Resume any previously paused Manual voices so they finish and are reclaimed cleanly.
                UnPauseActiveVoices();
            }

            m_NextTriggerTime = double.IsFinite(delay) && delay > 0.0 ? delay : 0.0;
            m_ElapsedTime = 0.0;
            m_LastDspTime = AudioSettings.dspTime;
            m_HasStarted = false;
            m_State = PlaybackState.Starting;
        }

        internal void Stop()
        {
            StopActiveVoices();
            m_RemainingClips = 0;
            m_HasStarted = false;
            m_State = PlaybackState.Stopped;
        }

        internal void Pause()
        {
            if (m_State == PlaybackState.Stopped || m_State == PlaybackState.Paused) return;
            m_State = PlaybackState.Paused;
            var backend = AudioBackend.Current;
            for (int i = 0; i < m_VoiceCapacity; i++)
            {
                if (m_Voices[i].Active && m_Voices[i].Handle != 0)
                    backend.Command(m_Voices[i].Handle, new AudioSourceCommand { Kind = AudioCommandKind.Pause });
            }
        }

        internal void UnPause()
        {
            if (m_State != PlaybackState.Paused) return;
            m_State = m_HasStarted ? PlaybackState.Playing : PlaybackState.Starting;
            m_LastDspTime = AudioSettings.dspTime;
            UnPauseActiveVoices();
        }

        void UnPauseActiveVoices()
        {
            var backend = AudioBackend.Current;
            for (int i = 0; i < m_VoiceCapacity; i++)
            {
                if (m_Voices[i].Active && m_Voices[i].Handle != 0)
                    backend.Command(m_Voices[i].Handle, new AudioSourceCommand { Kind = AudioCommandKind.UnPause });
            }
        }

        internal void Skip()
        {
            if (m_Container == null || m_Container.m_Destroyed)
            {
                Debug.LogWarning($"Audio source {m_Source.m_GameObject?.m_Name} can not call skip on AudioRandomContainer as the referenced container is null.", m_Source);
                return;
            }
            if (m_State == PlaybackState.Stopped || m_State == PlaybackState.Paused) return;
            CleanUpFinishedVoices();
            StopActiveVoices();
            m_NextTriggerTime = m_ElapsedTime;
            CheckTimeAndSchedulePlayable(AudioSettings.dspTime);
        }

        internal bool IsContainerPlaying() => m_State != PlaybackState.Stopped;

        internal bool IsPlaying()
        {
            if (m_State == PlaybackState.Stopped || m_State == PlaybackState.Paused) return false;
            if (m_State == PlaybackState.Playing && m_HasStarted)
            {
                CleanUpFinishedVoices();
                if (m_ActiveVoiceCount > 0) return true;
                if (m_RemainingClips <= 0) return false;
            }
            return m_Container != null && !m_Container.m_Destroyed && m_Container.GetNumValidElements() > 0;
        }

        internal ActivePlayable[] GetActivePlayables()
        {
            CleanUpFinishedVoices();
            if (m_ActiveVoiceCount == 0) return Array.Empty<ActivePlayable>();
            var result = new ActivePlayable[m_ActiveVoiceCount];
            int k = 0;
            for (int i = 0; i < m_VoiceCapacity; i++)
            {
                ref var voice = ref m_Voices[i];
                if (!voice.Active) continue;
                result[k++] = new ActivePlayable
                {
                    m_Settings = new PlayableSettings
                    {
                        m_Element = voice.Element,
                        m_ScheduledTime = voice.ScheduledTime,
                        m_PitchOffset = voice.PitchOffsetCents,
                        m_VolumeOffset = voice.VolumeOffsetDb,
                        m_TriggerTimeOffset = voice.TriggerTimeOffset,
                    },
                    m_ClipPlayableHandle = PlayableHandle.Null,
                };
            }
            return result;
        }

        internal void Notify(AudioRandomContainer.ChangeEventType eventType)
        {
            if (m_State == PlaybackState.Stopped) return;
            if (m_Container == null || m_Container.m_Destroyed)
            {
                Debug.LogWarning($"AudioRandomContainer on AudioSource {m_Source.m_GameObject?.m_Name} notify failed as container is null.", m_Source);
                return;
            }
            switch (eventType)
            {
                case AudioRandomContainer.ChangeEventType.Volume:
                    for (int i = 0; i < m_VoiceCapacity; i++)
                    {
                        ref var voice = ref m_Voices[i];
                        if (!voice.Active || voice.Element == null) continue;
                        voice.PlayableVolume = ComputePlayableVolume(voice.Element, voice.VolumeOffsetDb);
                    }
                    FlushActiveVoices();
                    break;
                case AudioRandomContainer.ChangeEventType.Pitch:
                    SanitizeAudioSourcePitch(m_Source);
                    FlushActiveVoices();
                    break;
                case AudioRandomContainer.ChangeEventType.List:
                    if (m_Container.GetNumValidElements() == 0)
                    {
                        m_Source.StopInternal();
                        Reset();
                    }
                    break;
            }
        }

        internal void Update()
        {
            if (m_State == PlaybackState.Stopped || m_State == PlaybackState.Paused) return;
            if (m_Container == null || m_Container.m_Destroyed)
            {
                Stop();
                return;
            }

            double dspTime = AudioSettings.dspTime;
            CleanUpFinishedVoices();

            if (m_State == PlaybackState.Starting)
            {
                m_LastDspTime = dspTime;
                CheckTimeAndSchedulePlayable(dspTime);
                m_HasStarted = true;
                m_State = PlaybackState.Playing;
            }

            if (m_State == PlaybackState.Playing)
            {
                double dt = Math.Max(0.0, dspTime - m_LastDspTime);
                m_ElapsedTime += dt;
                m_LastDspTime = dspTime;
                CheckTimeAndSchedulePlayable(dspTime);
            }

            FlushActiveVoices();

            if (m_State == PlaybackState.Playing && m_RemainingClips <= 0 && m_ActiveVoiceCount == 0)
                m_State = PlaybackState.Stopped;
        }

        void CheckTimeAndSchedulePlayable(double dspTime)
        {
            if (!double.IsFinite(m_NextTriggerTime))
            {
                Stop();
                return;
            }
            int scheduled = 0;
            while (scheduled < MaxTriggersPerUpdate)
            {
                if (m_RemainingClips <= 0)
                {
                    bool autoInfinite = m_Container.m_TriggerMode == AudioRandomContainerTriggerMode.Automatic
                        && m_Container.m_LoopMode == AudioRandomContainerLoopMode.Infinite;
                    if (!autoInfinite && !m_Source.m_Loop) return;
                    if ((m_Source.m_Loop || autoInfinite) && !m_Container.TimeSettingsAreValidForInfiniteLoop())
                    {
                        Debug.LogWarning(InfinitePulseStopWarning, m_Source);
                        Stop();
                        return;
                    }
                    m_RemainingClips = GetRandomClipCount();
                    if (m_RemainingClips <= 0)
                    {
                        Stop();
                        return;
                    }
                    if (m_Container.m_PlaybackMode != AudioRandomContainerPlaybackMode.Random
                        && m_Container.m_TriggerMode != AudioRandomContainerTriggerMode.Manual)
                        ResetSelectionLogic();
                }

                double deltaUntilNext = m_NextTriggerTime - m_ElapsedTime;
                if (!double.IsFinite(deltaUntilNext))
                {
                    Stop();
                    return;
                }
                if (deltaUntilNext > ScheduleLookaheadSeconds) return;

                if (!SelectNext(out var element, out float volumeOffsetDb, out float pitchOffsetCents))
                {
                    m_RemainingClips = 0;
                    return;
                }

                var clip = element.m_AudioClip;
                if (clip == null || clip.m_Destroyed)
                {
                    m_RemainingClips--;
                    scheduled++;
                    continue;
                }

                clip.EnsureLoaded();
                if (clip.channels == 0 || clip.samples == 0)
                {
                    m_RemainingClips--;
                    scheduled++;
                    continue;
                }
                AudioBackend.ValidateMultichannelClip(clip);

                float playableVolume = ComputePlayableVolume(element, volumeOffsetDb);
                float effectivePitch = GetLinearPitch(pitchOffsetCents);
                double startOffset = Math.Max(0.0, deltaUntilNext);
                double startDspTime = dspTime + startOffset;
                double triggerTimeOffset = GetRandomTriggerTime();
                double clipDuration = effectivePitch > 0f ? clip.length / effectivePitch : clip.length;

                int slot = AcquireVoiceSlot();
                ref var voice = ref m_Voices[slot];
                voice.Active = true;
                voice.Element = element;
                voice.Clip = clip;
                voice.VolumeOffsetDb = volumeOffsetDb;
                voice.PitchOffsetCents = pitchOffsetCents;
                voice.PlayableVolume = playableVolume;
                voice.ScheduledTime = startDspTime;
                voice.TriggerTimeOffset = triggerTimeOffset;
                voice.ExpectedEndDspTime = startDspTime + clipDuration;
                m_ActiveVoiceCount++;

                m_Source.SendPacket(voice.Handle, clip, m_Source.m_Volume * playableVolume, false, effectivePitch);
                AudioBackend.Current.Command(voice.Handle, new AudioSourceCommand
                {
                    Kind = AudioCommandKind.Play,
                    Time = startOffset > 0.0 ? startDspTime : 0.0,
                });

                m_NextTriggerTime += triggerTimeOffset;
                if (m_Container.m_TriggerMode == AudioRandomContainerTriggerMode.Manual
                    || m_Container.m_AutomaticTriggerMode == AudioRandomContainerAutomaticTriggerMode.Offset)
                {
                    m_NextTriggerTime += clipDuration;
                }

                m_RemainingClips--;
                scheduled++;
            }
        }

        bool SelectNext(out AudioContainerElement element, out float volumeOffsetDb, out float pitchOffsetCents)
        {
            element = null;
            volumeOffsetDb = 0f;
            pitchOffsetCents = 0f;

            var mode = m_Container.m_PlaybackMode;
            if (mode != m_LastPlaybackMode)
            {
                ResetSelectionLogic();
                m_LastPlaybackMode = mode;
            }

            m_ValidElements.Clear();
            var all = m_Container.m_Elements;
            for (int i = 0; i < all.Length; i++)
            {
                var candidate = all[i];
                if (candidate != null && !candidate.m_Destroyed && candidate.m_Enabled
                    && candidate.m_AudioClip != null && !candidate.m_AudioClip.m_Destroyed)
                    m_ValidElements.Add(candidate);
            }
            int validCount = m_ValidElements.Count;
            if (validCount == 0) return false;

            if (m_Container.m_VolumeRandomizationEnabled)
                volumeOffsetDb = NextUniform(m_Container.m_VolumeRandomizationRange.x, m_Container.m_VolumeRandomizationRange.y);
            if (m_Container.m_PitchRandomizationEnabled)
                pitchOffsetCents = NextUniform(m_Container.m_PitchRandomizationRange.x, m_Container.m_PitchRandomizationRange.y);

            int picked;
            switch (mode)
            {
                case AudioRandomContainerPlaybackMode.Sequential:
                    if (m_SequentialIndex >= validCount) m_SequentialIndex = 0;
                    picked = m_SequentialIndex++;
                    break;
                case AudioRandomContainerPlaybackMode.Shuffle:
                    picked = NextWithHistory(ref m_ShuffleHistory, ref m_ShuffleHistoryLen, ref m_ShufflePlayedCount, validCount, validCount - 1, resetWhenFull: true);
                    break;
                case AudioRandomContainerPlaybackMode.Random:
                    picked = NextWithHistory(ref m_RandomHistory, ref m_RandomHistoryLen, ref m_RandomHistoryCursor, validCount, Math.Min(m_Container.m_AvoidRepeatingLast, validCount - 1), resetWhenFull: false);
                    break;
                default:
                    picked = 0;
                    break;
            }

            element = m_ValidElements[picked];
            return true;
        }

        int NextWithHistory(ref int[] history, ref int historyLen, ref int cursor, int validCount, int avoidLast, bool resetWhenFull)
        {
            if (validCount <= 1) return 0;
            avoidLast = Math.Clamp(avoidLast, 0, validCount - 1);
            if (avoidLast == 0) return (int)(NextRandomU32() % (uint)validCount);

            if (historyLen != avoidLast)
            {
                if (history.Length < avoidLast) history = new int[avoidLast];
                historyLen = avoidLast;
                ClearHistory(history, historyLen);
                cursor = 0;
            }
            if (m_CandidateScratch.Length < validCount)
                m_CandidateScratch = new int[validCount];
            if (m_BlockedGen.Length < validCount)
                m_BlockedGen = new int[validCount];

            if (m_BlockedEpoch == int.MaxValue)
            {
                Array.Clear(m_BlockedGen, 0, m_BlockedGen.Length);
                m_BlockedEpoch = 0;
            }
            int epoch = ++m_BlockedEpoch;
            for (int h = 0; h < historyLen; h++)
            {
                int idx = history[h];
                if ((uint)idx < (uint)validCount) m_BlockedGen[idx] = epoch;
            }

            int candidateCount = 0;
            for (int i = 0; i < validCount; i++)
            {
                if (m_BlockedGen[i] != epoch) m_CandidateScratch[candidateCount++] = i;
            }
            int picked = candidateCount > 0
                ? m_CandidateScratch[(int)(NextRandomU32() % (uint)candidateCount)]
                : (int)(NextRandomU32() % (uint)validCount);

            if (resetWhenFull)
            {
                if (cursor < historyLen) history[cursor] = picked;
                cursor++;
                if (cursor >= validCount)
                {
                    ClearHistory(history, historyLen);
                    cursor = 0;
                }
            }
            else
            {
                history[cursor % historyLen] = picked;
                cursor = (cursor + 1) % historyLen;
            }
            return picked;
        }

        int AcquireVoiceSlot()
        {
            for (int i = 0; i < m_VoiceCapacity; i++)
            {
                if (!m_Voices[i].Active)
                {
                    if (m_Voices[i].Handle == 0) m_Voices[i].Handle = AudioBackend.NextHandle();
                    return i;
                }
            }
            int index = m_VoiceCapacity;
            int nextSize = m_VoiceCapacity == 0 ? 4 : m_VoiceCapacity * 2;
            Array.Resize(ref m_Voices, nextSize);
            m_VoiceCapacity = nextSize;
            m_Voices[index].Handle = AudioBackend.NextHandle();
            return index;
        }

        void CleanUpFinishedVoices()
        {
            if (m_ActiveVoiceCount == 0) return;
            var backend = AudioBackend.Current;
            for (int i = 0; i < m_VoiceCapacity; i++)
            {
                ref var voice = ref m_Voices[i];
                if (!voice.Active) continue;
                var state = backend.State(voice.Handle);
                if (state.Main == AudioVoiceState.None)
                {
                    // Reset per-source backend completion state (e.g. pending_position) before
                    // this pooled voice handle is reused for a subsequent container trigger.
                    backend.Command(voice.Handle, new AudioSourceCommand { Kind = AudioCommandKind.Stop });
                    voice.Active = false;
                    voice.Element = null;
                    voice.Clip = null;
                    m_ActiveVoiceCount--;
                }
            }
        }

        void StopActiveVoices()
        {
            if (m_ActiveVoiceCount == 0) return;
            var backend = AudioBackend.Current;
            for (int i = 0; i < m_VoiceCapacity; i++)
            {
                ref var voice = ref m_Voices[i];
                if (!voice.Active) continue;
                if (voice.Handle != 0)
                    backend.Command(voice.Handle, new AudioSourceCommand { Kind = AudioCommandKind.Stop });
                voice.Active = false;
                voice.Element = null;
                voice.Clip = null;
            }
            m_ActiveVoiceCount = 0;
        }

        void FlushActiveVoices()
        {
            if (m_ActiveVoiceCount == 0 || m_Container == null || m_Container.m_Destroyed) return;
            for (int i = 0; i < m_VoiceCapacity; i++)
            {
                ref var voice = ref m_Voices[i];
                if (!voice.Active || voice.Clip == null) continue;
                float effectivePitch = GetLinearPitch(voice.PitchOffsetCents);
                m_Source.SendPacket(voice.Handle, voice.Clip, m_Source.m_Volume * voice.PlayableVolume, false, effectivePitch);
            }
        }

        internal void OnAudioReset()
        {
            Stop();
        }

        internal void Dispose()
        {
            m_Container?.RemoveObserver(this);
            m_Container = null;
            StopActiveVoices();
            var backend = AudioBackend.Current;
            for (int i = 0; i < m_VoiceCapacity; i++)
            {
                if (m_Voices[i].Handle != 0)
                {
                    backend.ReleaseSource(m_Voices[i].Handle);
                    m_Voices[i].Handle = 0;
                }
            }
            m_VoiceCapacity = 0;
            m_State = PlaybackState.Stopped;
        }
    }
}
