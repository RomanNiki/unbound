using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Unbound.Runtime;

namespace UnityEngine.Audio
{
    /// <summary>
    /// An AudioMixer asset (.mixer, the Editor's AudioMixerController): a tree of groups whose
    /// volumes (dB) and pitches are parameters. A parameter's value comes from the current snapshot
    /// (blended during a transition), unless an exposed parameter is set by <c>SetFloat</c>.
    /// Each frame the audio update sends the group graph and current parameters to the native
    /// mixer. Lowpass, Highpass, Echo, SFX Reverb, Send, Receive, Duck Volume and native DSP
    /// plugins process the summed group signal in serialized effect order.
    /// </summary>
    [ClassId(241)]
    [global::UnityEngine.@ExcludeFromPresetAttribute]
    [global::UnityEngine.@ExcludeFromObjectFactoryAttribute] public partial class AudioMixer : Object
    {
        internal AudioMixerGroup m_OutputGroup;
        internal AudioMixerGroup m_MasterGroup;
        internal readonly List<AudioMixerSnapshot> m_Snapshots = new List<AudioMixerSnapshot>();
        internal AudioMixerSnapshot m_StartSnapshot;
        internal AudioMixerSnapshot m_TargetSnapshot;
        internal AudioMixerUpdateMode m_UpdateMode;
        internal bool m_EnableSuspend = true;
        internal float m_SuspendThreshold = -80f;
        /// <summary>Exposed parameter name → parameter GUID.</summary>
        internal readonly Dictionary<string, string> m_Exposed = new Dictionary<string, string>(StringComparer.Ordinal);
        /// <summary>Parameter GUID → value set by the snapshots.</summary>
        internal readonly Dictionary<string, float> m_Values = new Dictionary<string, float>();
        /// <summary>Guards exposed parameter override maps so SetFloat/GetFloat/ClearFloat remain
        /// safe when called concurrently with AudioSystem.Update.</summary>
        readonly object m_ParamLock = new object();
        /// <summary>Exposed parameters set by SetFloat (they no longer follow the snapshots).</summary>
        internal readonly Dictionary<string, float> m_Overrides = new Dictionary<string, float>();
        internal readonly Dictionary<string, float> m_Defaults = new Dictionary<string, float>();
        internal readonly List<AudioMixerGroup> m_Groups = new List<AudioMixerGroup>();
        readonly Dictionary<AudioMixerEffectData, AudioMixerGroup> m_EffectGroups = new Dictionary<AudioMixerEffectData, AudioMixerGroup>();
        volatile bool m_Built;
        internal readonly HashSet<string> m_PendingClears = new HashSet<string>(StringComparer.Ordinal);
        readonly Dictionary<string, float> m_SubmittedOverrides = new Dictionary<string, float>(StringComparer.Ordinal);
        Dictionary<string, float> m_InstantTarget;
        HashSet<string> m_TimedSidechainParameters = new HashSet<string>();

        // A snapshot transition in progress.
        Dictionary<string, float> m_From;
        Dictionary<string, float> m_To;
        Dictionary<string, int> m_TransitionTypes;
        float m_Duration;
        float m_Elapsed;
        float m_Progress;
        AudioMixerSnapshot m_SelectedSnapshot;

        internal const float MinVolume = -80f;
        internal const float MaxVolume = 20f;
        // Static slot controls in the effect probes and mixerreverb.
        internal const float MeasuredWetAudibilityDb = -70f;
        internal const float LegacyWetAudibilityDb = -69f;

        internal AudioMixer() { }

        static AudioMixer() => AudioSystem.EnsureRegistered();

        public AudioMixerGroup outputAudioMixerGroup
        {
            get => m_OutputGroup;
            set
            {
                if (value == null) value = null;
                value?.RefuseRouting();
                m_OutputGroup = value;
            }
        }

        public AudioMixerUpdateMode updateMode
        {
            get => m_UpdateMode;
            set
            {
                lock (m_ParamLock)
                {
                    if (m_To != null)
                        foreach (var guid in m_TimedSidechainParameters)
                            if (!HasOverrideLocked(guid) && m_To.TryGetValue(guid, out var target)
                                && target != SnapshotValueLocked(guid) && !SupportsTimedSidechain(guid, m_TransitionTypes, value))
                                throw new NotSupportedException("AudioMixer updateMode would enable an unmeasured timed sidechain transition");
                    m_UpdateMode = value;
                }
            }
        }

        public AudioMixerSnapshot FindSnapshot(string name)
        {
            Build();
            foreach (var snapshot in m_Snapshots)
                if (snapshot != null && snapshot.m_Name == name) return snapshot;
            return null;
        }

        /// <summary>The groups whose path (<c>Master/Music/...</c>) has <paramref name="subPath"/> at
        /// the start of one of its segments; every group for an empty path.</summary>
        public AudioMixerGroup[] FindMatchingGroups(string subPath)
        {
            Build();
            var result = new List<AudioMixerGroup>();
            foreach (var group in m_Groups)
            {
                var path = group.Path;
                if (string.IsNullOrEmpty(subPath) || MatchesAtSegment(path, subPath)) result.Add(group);
            }
            return result.ToArray();
        }

        static bool MatchesAtSegment(string path, string subPath)
        {
            for (int i = 0; i <= path.Length - subPath.Length; i++)
            {
                if (i > 0 && path[i - 1] != '/') continue;
                if (string.Compare(path, i, subPath, 0, subPath.Length, StringComparison.OrdinalIgnoreCase) == 0) return true;
            }
            return false;
        }

        internal void TransitionToSnapshot(AudioMixerSnapshot snapshot, float timeToReach)
        {
            if (snapshot == null) throw new ArgumentException("null Snapshot passed to AudioMixerSnapshot.TransitionTo of AudioMixer '" + m_Name + "'");
            ScheduleTransition(new[] { snapshot }, new[] { 1f }, timeToReach, true, snapshot);
        }

        public void TransitionToSnapshots(AudioMixerSnapshot[] snapshots, float[] weights, float timeToReach)
            // 6000.0.71f1 uses linear transitions for this API, including one-element arrays.
            // Snapshot.TransitionTo applies overrides (tests/projects/mixerduck).
            => ScheduleTransition(snapshots, weights, timeToReach, !Compat.MixerSnapshotCurvesMeasured);

        void ScheduleTransition(AudioMixerSnapshot[] snapshots, float[] weights, float timeToReach, bool useOverrides, AudioMixerSnapshot selectedSnapshot = null)
        {
            if (snapshots == null || weights == null) throw new ArgumentNullException(snapshots == null ? nameof(snapshots) : nameof(weights));
            if (snapshots.Length != weights.Length) throw new ArgumentException("Snapshots and weights arrays must be of the same length");
            Build();
            lock (m_ParamLock)
            {
                // Re-selecting the same snapshot changes the duration without restarting progress.
                // Unity 6000.0.71f1, tests/projects/mixerduck. Weighted mixes always start anew.
                if (Compat.MixerSnapshotProgressMeasured && selectedSnapshot != null && selectedSnapshot == m_SelectedSnapshot)
                {
                    m_Duration = timeToReach;
                    return;
                }
                var target = new Dictionary<string, float>(m_Defaults);
                var types = new Dictionary<string, int>();
                float total = 0f;
                for (int i = 0; i < snapshots.Length; i++)
                    if (snapshots[i] != null) total += Mathf.Max(0f, weights[i]);
                if (total <= 0f) return;
                var keys = new List<string>(m_Defaults.Keys);
                foreach (var snapshot in snapshots)
                    if (snapshot != null)
                        foreach (var key in snapshot.m_Values.Keys)
                            if (!target.ContainsKey(key)) { target[key] = 0f; keys.Add(key); }
                foreach (var key in keys)
                {
                    float sum = 0f;
                    for (int i = 0; i < snapshots.Length; i++)
                    {
                        var snapshot = snapshots[i];
                        if (snapshot == null) continue;
                        float w = Mathf.Max(0f, weights[i]) / total;
                        sum += w * snapshot.ValueOf(key, m_Defaults);
                        if (useOverrides && !types.ContainsKey(key) && snapshot.m_TransitionTypes.TryGetValue(key, out var type)) types[key] = type;
                    }
                    target[key] = sum;
                }
                if (timeToReach <= 0f)
                {
                    m_SelectedSnapshot = selectedSnapshot;
                    m_InstantTarget = target;
                    m_To = null;
                    return;
                }
                // Validate every changing sidechain before scheduling anything. Exposed overrides
                // keep their values; ClearFloat checks again before releasing one.
                var changingSidechains = new HashSet<string>();
                foreach (var group in m_Groups)
                    foreach (var effect in group.m_Effects)
                        effect.CollectTimedSidechainChanges(this, target, snapshots, weights, changingSidechains);
                foreach (var guid in changingSidechains)
                    if (!HasOverrideLocked(guid) && !SupportsTimedSidechain(guid, types, m_UpdateMode))
                        throw new NotSupportedException("AudioMixer timed snapshot changes to Send levels or Duck Volume parameters require measured timed transitions");
                m_SelectedSnapshot = selectedSnapshot;
                m_TimedSidechainParameters = changingSidechains;
                m_InstantTarget = null;
                m_From = new Dictionary<string, float>(m_Values);
                if (Compat.MixerSnapshotProgressMeasured)
                    foreach (var pair in m_SubmittedOverrides) m_From[pair.Key] = pair.Value;
                m_To = target;
                m_TransitionTypes = types;
                m_Duration = timeToReach;
                m_Elapsed = 0f;
                m_Progress = 0f;
            }
        }

        public bool SetFloat(string name, float value)
        {
            Build();
            if (name == null || !m_Exposed.TryGetValue(name, out var guid))
            {
                if (Trace.AudioOn) Trace.Audio($"SetFloat '{name}' on mixer '{m_Name}': not an exposed parameter");
                return false;
            }
            lock (m_ParamLock)
            {
                m_PendingClears.Remove(guid);
                m_Overrides[guid] = value;
            }
            if (Trace.AudioOn) Trace.Audio($"SetFloat '{name}' = {value} on mixer '{m_Name}'");
            return true;
        }

        public bool ClearFloat(string name)
        {
            Build();
            if (name == null || !m_Exposed.TryGetValue(name, out var guid)) return false;
            lock (m_ParamLock)
            {
                if (m_To != null && m_TimedSidechainParameters.Contains(guid)
                    && !SupportsTimedSidechain(guid, m_TransitionTypes, m_UpdateMode)
                    && m_To.TryGetValue(guid, out var target) && target != SnapshotValueLocked(guid))
                    throw new NotSupportedException("AudioMixer ClearFloat would enable an unmeasured timed snapshot change to a Send level or Duck Volume parameter");
                m_PendingClears.Add(guid);
            }
            return true;
        }

        static bool SupportsTimedSidechain(string guid, Dictionary<string, int> types, AudioMixerUpdateMode mode)
            => Compat.MixerTimedSidechainMeasured && (mode == AudioMixerUpdateMode.Normal || mode == AudioMixerUpdateMode.UnscaledTime)
                && (types == null || !types.TryGetValue(guid, out var type) || type == 0
                    || (Compat.MixerSnapshotCurvesMeasured && type >= 1 && type <= 5));

        public bool GetFloat(string name, out float value)
        {
            Build();
            if (name == null || !m_Exposed.TryGetValue(name, out var guid))
            {
                value = 0f;
                return false;
            }
            lock (m_ParamLock)
            {
                if (!m_PendingClears.Contains(guid))
                {
                    value = ValueLocked(guid);
                    return true;
                }
                // Documented (6000.0 AudioMixer.GetFloat): after ClearFloat the snapshot value. The
                // 6000.0.71f1 captures add one exception: an override already submitted to audio
                // (mixerfilters set_lp) reads until the audio update consumes the clear, unlike a
                // set/clear before submission (audiodistortion mix_clear).
                if (Compat.MixerClearFloatSubmissionMeasured && m_SubmittedOverrides.TryGetValue(guid, out value))
                    return true;
                value = m_Values.TryGetValue(guid, out var snapshot) ? snapshot : m_Defaults.TryGetValue(guid, out var fallback) ? fallback : 0f;
                return true;
            }
        }

        internal float GetAbsoluteAudibilityFromGroup(AudioMixerGroup group) => group == null ? 0f : group.EffectiveGain(0);

        internal bool SnapshotTransitionChanges(string guid, Dictionary<string, float> target, AudioMixerSnapshot[] snapshots, float[] weights)
        {
            if (guid == null || !target.TryGetValue(guid, out var value)) return false;
            float current = SnapshotValue(guid);
            if (value == current) return false;
            if (!float.IsFinite(value)) return true;
            // Equal snapshot values can acquire a rounding difference during weighted summation.
            // That alone does not make an unrelated transition a sidechain parameter change.
            for (int i = 0; i < snapshots.Length; i++)
                if (snapshots[i] != null && weights[i] > 0f && snapshots[i].ValueOf(guid, m_Defaults) != current)
                    return true;
            return false;
        }

        internal AudioMixerSnapshot ActiveSnapshot
        {
            get
            {
                Build();
                lock (m_ParamLock) return m_SelectedSnapshot ?? m_TargetSnapshot ?? m_StartSnapshot;
            }
        }

        internal void SetParameterOverride(string guid, float value)
        {
            if (string.IsNullOrEmpty(guid)) return;
            Build();
            lock (m_ParamLock)
            {
                m_PendingClears.Remove(guid);
                m_Overrides[guid] = value;
            }
        }

        internal bool HasOverride(string guid)
        {
            lock (m_ParamLock) return HasOverrideLocked(guid);
        }

        bool HasOverrideLocked(string guid) => m_Overrides.ContainsKey(guid) && !m_PendingClears.Contains(guid);

        internal bool HasDspOverride(string guid)
        {
            lock (m_ParamLock) return m_Overrides.ContainsKey(guid);
        }

        internal float SnapshotValue(string guid)
        {
            lock (m_ParamLock) return SnapshotValueLocked(guid);
        }

        float SnapshotValueLocked(string guid) =>
            m_Values.TryGetValue(guid, out var value) ? value : m_Defaults.TryGetValue(guid, out value) ? value : 0f;

        /// <summary>A parameter's current value.</summary>
        internal float Value(string guid)
        {
            if (guid == null) return 0f;
            lock (m_ParamLock) return ValueLocked(guid);
        }

        float ValueLocked(string guid)
        {
            if (guid == null) return 0f;
            if (m_Overrides.TryGetValue(guid, out var v)) return v;
            if (m_Values.TryGetValue(guid, out v)) return v;
            return m_Defaults.TryGetValue(guid, out v) ? v : 0f;
        }

        internal AudioMixerGroup FindEffectGroup(AudioMixerEffectData effect) =>
            m_EffectGroups.TryGetValue(effect, out var group) ? group : null;

        internal bool AnySolo
        {
            get
            {
                foreach (var group in m_Groups) if (group.m_Solo) return true;
                return false;
            }
        }

        internal static float DecibelsToGain(float db) => db <= MinVolume ? 0f : Mathf.Pow(10f, Mathf.Min(db, MaxVolume) / 20f);

        // Unity's mixer DSP uses this quadratic exponent approximation. The parameter itself
        // remains in dB; the independently repeated gain matrix constrains this conversion.
        internal static float DspGain(float db) => DspGain(db, MaxVolume);
        internal static float DspGain(float db, float maximum)
        {
            if (db <= MinVolume) return 0f;
            float exponent = (Mathf.Min(db, maximum) * 0.05f) * 3.3229959f;
            int integral = Mathf.FloorToInt(exponent);
            float fraction = exponent - integral;
            float polynomial = (1f + fraction * 0.6822701f) + (fraction * fraction) * 0.31772992f;
            return polynomial * BitConverter.Int32BitsToSingle((integral + 127) << 23);
        }

        internal static float GainToDecibels(float gain) => gain <= 1e-4f ? MinVolume : Mathf.Clamp(20f * Mathf.Log10(gain), MinVolume, MaxVolume);

        /// <summary>Advances a snapshot transition (scaled or unscaled time, by update mode).</summary>
        internal void Tick(float scaledDelta, float unscaledDelta)
        {
            lock (m_ParamLock)
            {
                if (m_PendingClears.Count == 0 && m_Overrides.Count == 0 && m_SubmittedOverrides.Count == 0
                    && m_InstantTarget == null && m_To == null)
                    return;
                foreach (var guid in m_PendingClears) m_Overrides.Remove(guid);
                m_PendingClears.Clear();
                m_SubmittedOverrides.Clear();
                foreach (var pair in m_Overrides) m_SubmittedOverrides[pair.Key] = pair.Value;
                if (m_InstantTarget != null)
                {
                    foreach (var pair in m_InstantTarget) m_Values[pair.Key] = pair.Value;
                    m_InstantTarget = null;
                }
                if (m_To == null) return;
                float delta = m_UpdateMode == AudioMixerUpdateMode.UnscaledTime ? unscaledDelta : scaledDelta;
                m_Elapsed += delta;
                // Accumulate normalized progress, preserving rounding across changing frame durations.
                // Unity 6000.0.71f1, tests/projects/audiodistortion live snapshot controls.
                m_Progress += m_Duration > 0f ? delta / m_Duration : 1f;
                float t = m_Duration > 0f
                    ? Mathf.Clamp01(Compat.MixerSnapshotProgressMeasured ? m_Progress : m_Elapsed / m_Duration) : 1f;
                foreach (var pair in m_To)
                {
                    float from = m_From.TryGetValue(pair.Key, out var f) ? f : (m_Defaults.TryGetValue(pair.Key, out var d) ? d : 0f);
                    m_TransitionTypes.TryGetValue(pair.Key, out var type);
                    m_Values[pair.Key] = Interpolate(type, from, pair.Value, t);
                }
                if (t >= 1f) m_To = null;
            }
        }

        /// <summary>UnityEditor.Audio.ParameterTransitionType: Lerp, Smoothstep, Squared, SquareRoot,
        /// BrickwallStart, BrickwallEnd, Attenuation (volumes interpolated as amplitudes).</summary>
        internal static float Interpolate(int type, float from, float to, float t)
        {
            switch (type)
            {
                case 1: t = t * t * (3f - 2f * t); break;
                case 2: t = t * t; break;
                case 3: t = Mathf.Sqrt(t); break;
                case 4: t = t > 0f ? 1f : 0f; break;
                case 5: t = t >= 1f ? 1f : 0f; break;
                case 6: return GainToDecibels(Mathf.Lerp(DecibelsToGain(from), DecibelsToGain(to), t));
            }
            return from + (to - from) * t;
        }

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            T Resolve<T>(ObjectRef r) where T : Object => r.IsNull || resolver == null ? null : resolver.Resolve(r, typeof(T)) as T;
            m_OutputGroup = Resolve<AudioMixerGroup>(body.Ref("m_OutputGroup"));
            m_MasterGroup = Resolve<AudioMixerGroup>(body.Ref("m_MasterGroup"));
            m_Snapshots.Clear();
            foreach (var item in body.Get("m_Snapshots")?.Seq() ?? Array.Empty<YNode>())
            {
                var snapshot = Resolve<AudioMixerSnapshot>(item.AsRef());
                if (snapshot != null) m_Snapshots.Add(snapshot);
            }
            m_StartSnapshot = Resolve<AudioMixerSnapshot>(body.Ref("m_StartSnapshot")) ?? (m_Snapshots.Count > 0 ? m_Snapshots[0] : null);
            m_TargetSnapshot = Resolve<AudioMixerSnapshot>(body.Ref("m_TargetSnapshot"));
            m_UpdateMode = (AudioMixerUpdateMode)body.Int("m_UpdateMode");
            m_EnableSuspend = body.Bool("m_EnableSuspend", true);
            m_SuspendThreshold = body.Float("m_SuspendThreshold", -80f);
            m_Exposed.Clear();
            foreach (var item in body.Get("m_ExposedParameters")?.Seq() ?? Array.Empty<YNode>())
            {
                var name = item.Str("name");
                if (!string.IsNullOrEmpty(name)) m_Exposed[name] = item.Str("guid");
            }
            m_Built = false;
            AudioSystem.Add(this);
        }

        /// <summary>Links the groups (read after the mixer) and applies the initial snapshot.</summary>
        internal void Build()
        {
            if (m_Built) return;
            lock (m_ParamLock)
            {
                if (m_Built) return;
                m_Groups.Clear();
                m_EffectGroups.Clear();
                m_Defaults.Clear();
                if (m_MasterGroup != null) Collect(m_MasterGroup, null);
                m_Values.Clear();
                // The Editor resumes its saved snapshot selection when entering Play mode.
                // tests/projects/mixersuspend distinguishes that selection from the start snapshot.
                var initial = Compat.MixerSnapshotSelectionMeasured ? m_TargetSnapshot ?? m_StartSnapshot : m_StartSnapshot;
                m_SelectedSnapshot = initial;
                if (initial != null)
                    foreach (var pair in initial.m_Values) m_Values[pair.Key] = pair.Value;
                m_Built = true;
            }
        }

        internal void ActivateGroups()
        {
            Build();
            // Silent groups share the graph's processing lifetime, including gain changes
            // before their first source arrives (tests/projects/mixerduck).
            // Assign every handle first so Send targets and parent links cannot recurse.
            foreach (var group in m_Groups)
                if (group.m_Handle == 0) group.m_Handle = AudioBackend.NextHandle();
            foreach (var group in m_Groups) AudioSystem.PushGroup(group);
        }

        void Collect(AudioMixerGroup group, AudioMixerGroup parent)
        {
            if (m_Groups.Contains(group)) return;
            m_Groups.Add(group);
            group.m_Mixer = this;
            group.m_Parent = parent;
            if (group.m_VolumeGuid != null) m_Defaults[group.m_VolumeGuid] = 0f;
            if (group.m_PitchGuid != null) m_Defaults[group.m_PitchGuid] = 1f;
            foreach (var effect in group.m_Effects)
            {
                m_EffectGroups[effect] = group;
                if (effect.Parameter("Cutoff freq") is string cutoff) m_Defaults[cutoff] = AudioMixerEffectData.CutoffDefault(effect.m_EffectName);
                if (effect.Parameter("Resonance") is string resonance) m_Defaults[resonance] = 1f;
                if (effect.m_EffectName == "Echo")
                {
                    if (effect.Parameter("Delay") is string delay) m_Defaults[delay] = 500f;
                    if (effect.Parameter("Decay") is string decay) m_Defaults[decay] = 0f;
                    if (effect.Parameter("Max channels") is string channels) m_Defaults[channels] = 0f;
                    if (effect.Parameter("Drymix") is string dry) m_Defaults[dry] = 1f;
                    if (effect.Parameter("Wetmix") is string wet) m_Defaults[wet] = 1f;
                }
                if (effect.m_EffectName == AudioMixerEffectData.SfxReverb)
                    for (int i = 0; i < AudioMixerEffectData.SfxReverbParameters.Length; i++)
                        if (effect.Parameter(AudioMixerEffectData.SfxReverbParameters[i]) is string guid)
                            m_Defaults[guid] = AudioMixerEffectData.SfxReverbDefaults[i];
                if (effect.m_EffectName == AudioMixerEffectData.DuckVolume)
                    for (int i = 0; i < AudioMixerEffectData.DuckParameters.Length; i++)
                        if (effect.Parameter(AudioMixerEffectData.DuckParameters[i]) is string guid)
                            m_Defaults[guid] = AudioMixerEffectData.DuckDefaults[i];
                var (names, defaults, _, _) = AudioMixerEffectData.Ranges(effect.m_EffectName);
                for (int i = 0; names != null && i < names.Length; i++)
                    if (effect.Parameter(names[i]) is string guid) m_Defaults[guid] = defaults[i];
                if (Compat.AudioSpatializerPluginsMeasured && !AudioMixerEffectData.Rule(effect.m_EffectName).Supported)
                {
                    var nativeParams = AudioBackend.Current.MixerEffectParams(effect.m_EffectName);
                    if (nativeParams != null)
                        for (int i = 0; i < nativeParams.Length; i++)
                            if (effect.Parameter(nativeParams[i].Name) is string guid)
                                m_Defaults[guid] = nativeParams[i].DefaultValue;
                }
                // A Send's level is its mix level, -80 dB until a snapshot sets it.
                if (effect.m_MixLevelGuid != null) m_Defaults[effect.m_MixLevelGuid] = effect.m_EffectName == "Send" ? MinVolume : 0f;
            }
            foreach (var guid in group.m_EffectParameters) if (!m_Defaults.ContainsKey(guid)) m_Defaults[guid] = 0f;
            foreach (var child in group.m_Children) if (child != null) Collect(child, group);
        }
    }

    /// <summary>A group of a mixer (AudioMixerGroupController in the asset).</summary>
    [ClassId(243)]
    public partial class AudioMixerGroup : Object, UnityEngine.Internal.ISubAssetNotDuplicatable
    {
        internal AudioMixer m_Mixer;
        internal AudioMixerGroup m_Parent;
        internal readonly List<AudioMixerGroup> m_Children = new List<AudioMixerGroup>();
        internal string m_GroupId;
        internal string m_VolumeGuid;
        internal string m_PitchGuid;
        internal bool m_Mute;
        internal bool m_Solo;
        internal bool m_BypassEffects;
        internal readonly List<string> m_EffectParameters = new List<string>();
        internal readonly List<AudioMixerEffectData> m_Effects = new List<AudioMixerEffectData>();
        internal ulong m_Handle;
        internal bool m_ObserveOutput;

        struct SyncState : IEquatable<SyncState>
        {
            internal AudioBackend Backend;
            internal uint ResetGeneration;
            internal ulong Handle, ParentHandle, MasterHandle;
            internal int GainBits, PitchBits;
            internal ulong Hash1, Hash2;

            public bool Equals(SyncState other) =>
                ReferenceEquals(Backend, other.Backend)
                && ResetGeneration == other.ResetGeneration
                && Handle == other.Handle
                && ParentHandle == other.ParentHandle
                && MasterHandle == other.MasterHandle
                && GainBits == other.GainBits
                && PitchBits == other.PitchBits
                && Hash1 == other.Hash1
                && Hash2 == other.Hash2;
        }

        bool m_HasSyncedState;
        SyncState m_SyncedState;

        static void Mix(ref ulong h1, ref ulong h2, ulong value)
        {
            h1 = (h1 ^ value) * 1099511628211UL;
            h2 = ((h2 << 13) | (h2 >> 51)) ^ (value * 0x9E3779B97F4A7C15UL);
        }

        static ulong HashString(string value)
        {
            if (value == null) return 0UL;
            return ((ulong)(uint)value.Length << 32) | (uint)string.GetHashCode(value, StringComparison.Ordinal);
        }

        static uint MixerCompatBits()
        {
            uint bits = 0;
            if (Compat.MixerSidechainMeasured) bits |= 1u << 0;
            if (Compat.MixerGraphStartupMeasured) bits |= 1u << 1;
            if (Compat.MixerParameterGainMeasured) bits |= 1u << 2;
            if (Compat.MixerStaticWetMeasured) bits |= 1u << 3;
            if (Compat.MixerEffectTransitionsMeasured) bits |= 1u << 4;
            if (Compat.AudioSurroundEffectsMeasured) bits |= 1u << 5;
            if (Compat.MixerWetTransitionsMeasured) bits |= 1u << 6;
            if (Compat.MixerCompressorParametersMeasured) bits |= 1u << 7;
            if (Compat.MixerPitchShifterMeasured) bits |= 1u << 8;
            if (Compat.MixerNormalizeMeasured) bits |= 1u << 9;
            if (Compat.ModulatedDelayMeasured) bits |= 1u << 10;
            if (Compat.DistortionMeasured) bits |= 1u << 11;
            if (Compat.MixerTimedSidechainMeasured) bits |= 1u << 12;
            if (Compat.AudioSpatializerPluginsMeasured) bits |= 1u << 13;
            return bits;
        }

        /// <summary>Computes a zero-allocation snapshot of every input that can change this
        /// group's backend gain/pitch or DSP configuration. Returns false when a handle still
        /// needs lazy allocation or a native plugin effect must be re-evaluated.</summary>
        bool TryComputeSyncState(AudioBackend backend, out SyncState state)
        {
            state = default;
            m_Mixer?.Build();
            var parent = m_Parent != null ? m_Parent : (m_Mixer != null && m_Mixer.m_OutputGroup != null ? m_Mixer.m_OutputGroup : null);
            if (parent != null && parent.m_Handle == 0) return false;
            var master = m_Mixer != null && m_Mixer.m_MasterGroup != null ? m_Mixer.m_MasterGroup : null;
            if (master != null && master.m_Handle == 0) return false;

            ulong h1 = 14695981039346656037UL;
            ulong h2 = 0x243F6A8885A308D3UL;
            Mix(ref h1, ref h2, MixerCompatBits());

            bool enableSuspend = m_Parent == null && m_Mixer != null && m_Mixer.m_EnableSuspend;
            float suspendThreshold = m_Mixer?.m_SuspendThreshold ?? -80f;
            bool muted = m_Mute || (m_Mixer != null && m_Mixer.AnySolo && !InSoloPath());
            uint flags = (enableSuspend ? 1u : 0u)
                | (muted ? 2u : 0u)
                | (m_BypassEffects ? 4u : 0u)
                | (m_ObserveOutput ? 8u : 0u);
            Mix(ref h1, ref h2, flags);
            Mix(ref h1, ref h2, (uint)BitConverter.SingleToInt32Bits(suspendThreshold));
            Mix(ref h1, ref h2, (uint)BitConverter.SingleToInt32Bits(m_Mixer?.Value(m_VolumeGuid) ?? 0f));
            Mix(ref h1, ref h2, (ulong)m_Effects.Count);

            for (int i = 0; i < m_Effects.Count; i++)
            {
                var effect = m_Effects[i];
                if (effect == null) return false;
                var rule = AudioMixerEffectData.Rule(effect.m_EffectName);
                if (!rule.Supported) return false;
                Mix(ref h1, ref h2, (uint)RuntimeHelpers.GetHashCode(effect));
                Mix(ref h1, ref h2, HashString(effect.m_EffectId));
                Mix(ref h1, ref h2, HashString(effect.m_EffectName));
                Mix(ref h1, ref h2, (effect.m_Bypass ? 1UL : 0UL) | (effect.m_EnableWetMix ? 2UL : 0UL));
                if (effect.m_MixLevelGuid != null)
                {
                    Mix(ref h1, ref h2, HashString(effect.m_MixLevelGuid));
                    Mix(ref h1, ref h2, (uint)BitConverter.SingleToInt32Bits(m_Mixer?.Value(effect.m_MixLevelGuid) ?? 0f));
                }
                else
                {
                    Mix(ref h1, ref h2, 0xFFUL);
                }
                if (effect.m_EffectName == "Send")
                {
                    var target = effect.m_SendTarget;
                    if (target != null && !target.IsReceive() && !target.IsDuckVolume()) return false;
                    Mix(ref h1, ref h2, target != null ? (uint)RuntimeHelpers.GetHashCode(target) : 0UL);
                    Mix(ref h1, ref h2, HashString(target?.m_EffectId));
                    var targetGroup = target != null ? m_Mixer?.FindEffectGroup(target) : null;
                    if (targetGroup != null && targetGroup.m_Handle == 0) return false;
                    Mix(ref h1, ref h2, targetGroup?.m_Handle ?? 0UL);
                }
                Mix(ref h1, ref h2, (ulong)effect.m_ParameterGuids.Count);
                foreach (var pair in effect.m_ParameterGuids)
                {
                    Mix(ref h1, ref h2, HashString(pair.Key));
                    Mix(ref h1, ref h2, HashString(pair.Value));
                    Mix(ref h1, ref h2, (uint)BitConverter.SingleToInt32Bits(m_Mixer?.Value(pair.Value) ?? 0f));
                    Mix(ref h1, ref h2, m_Mixer != null && m_Mixer.HasDspOverride(pair.Value) ? 1UL : 0UL);
                }
            }

            state = new SyncState
            {
                Backend = backend,
                ResetGeneration = AudioSystem.s_ResetGeneration,
                Handle = m_Handle,
                ParentHandle = parent != null ? parent.m_Handle : 0UL,
                MasterHandle = master != null ? master.m_Handle : 0UL,
                GainBits = BitConverter.SingleToInt32Bits(EffectiveGain(0)),
                PitchBits = BitConverter.SingleToInt32Bits(EffectivePitch(0)),
                Hash1 = h1,
                Hash2 = h2,
            };
            return true;
        }

        /// <summary>Pushes this group to <paramref name="backend"/> unconditionally, clearing
        /// cached sync state first so a throwing validation never leaves the group marked clean.</summary>
        internal void ForceSync(AudioBackend backend)
        {
            m_HasSyncedState = false;
            backend.UpdateGroup(this);
            MarkSynced(backend);
        }

        /// <summary>Pushes this group to <paramref name="backend"/> only when its state changed
        /// since the last successful submission, avoiding per-frame JSON/object allocations.</summary>
        internal void SyncIfDirty(AudioBackend backend)
        {
            if (TryComputeSyncState(backend, out var state) && m_HasSyncedState && m_SyncedState.Equals(state))
                return;
            ForceSync(backend);
        }

        internal void MarkSynced(AudioBackend backend)
        {
            if (TryComputeSyncState(backend, out var state))
            {
                m_SyncedState = state;
                m_HasSyncedState = true;
            }
            else
            {
                m_HasSyncedState = false;
            }
        }

        internal AudioMixerGroup() { }

        /// <summary>Made by Object.Instantiate: not one of its mixer's groups.</summary>
        internal bool m_Instantiated;

        /// <summary>Audio routed through an instantiated group is refused: how Unity mixes a group
        /// that is none of its mixer's (and shares its effects' sidechains) is not measured.</summary>
        internal void RefuseRouting()
        {
            if (m_Instantiated)
                throw new NotSupportedException("Unbound: routing audio through an instantiated AudioMixerGroup ('" + m_Name + "', none of its mixer's groups) is not supported: how Unity mixes it is not measured.");
        }

        public AudioMixer audioMixer => m_Mixer;

        /// <summary>A copy that keeps its mixer (and parent and children) but is none of the mixer's
        /// groups (Unity 6000.0.71f1: tests/projects/mixerclone).</summary>
        internal Object CloneObject()
        {
            if (!Compat.AssetCloneResourcesMeasured)
                throw new NotSupportedException("AudioMixerGroup instantiation is measured only for " + Compat.MeasuredFamilies + ".");
            // A loaded group gets its parent when its mixer is built (defensive: routing through a
            // clone is refused, so its parent is not used today).
            m_Mixer?.Build();
            var copy = new AudioMixerGroup
            {
                m_Mixer = m_Mixer,
                m_Parent = m_Parent,
                m_GroupId = m_GroupId,
                m_VolumeGuid = m_VolumeGuid,
                m_PitchGuid = m_PitchGuid,
                m_Mute = m_Mute,
                m_Solo = m_Solo,
                m_BypassEffects = m_BypassEffects,
                m_Instantiated = true,
            };
            copy.m_Children.AddRange(m_Children);
            copy.m_EffectParameters.AddRange(m_EffectParameters);
            copy.m_Effects.AddRange(m_Effects);
            return copy;
        }

        /// <summary>The group's mixer handle (sources route to it).</summary>
        internal ulong Handle
        {
            get
            {
                if (m_Handle == 0)
                {
                    RefuseRouting();
                    m_Mixer?.Build();
                    if (m_Mixer != null && Compat.MixerGraphStartupMeasured && m_Mixer.m_Groups.Contains(this))
                        m_Mixer.ActivateGroups();
                    else
                    {
                        m_Handle = AudioBackend.NextHandle();
                        AudioSystem.PushGroup(this);
                    }
                }
                return m_Handle;
            }
        }

        /// <summary>`Master/Music/...`.</summary>
        internal string Path => m_Parent == null ? m_Name : m_Parent.Path + "/" + m_Name;

        /// <summary>The linear gain of the group's chain to its mixer's master (and on through the
        /// mixer's output group): volumes, mute and solo.</summary>
        internal float EffectiveGain(int depth)
        {
            if (m_Mixer == null || depth > 8) return 1f;
            m_Mixer.Build();
            float gain = 1f;
            for (var g = this; g != null; g = g.m_Parent)
            {
                if (g.m_Mute) return 0f;
                gain *= AudioMixer.DecibelsToGain(m_Mixer.Value(g.m_VolumeGuid));
            }
            if (m_Mixer.AnySolo && !InSoloPath()) return 0f;
            var output = m_Mixer.m_OutputGroup;
            if (output != null && output.m_Mixer != m_Mixer) gain *= output.EffectiveGain(depth + 1);
            return gain;
        }

        internal float EffectivePitch(int depth)
        {
            if (m_Mixer == null || depth > 8) return 1f;
            m_Mixer.Build();
            float pitch = 1f;
            for (var g = this; g != null; g = g.m_Parent)
                if (g.m_PitchGuid != null) pitch *= m_Mixer.Value(g.m_PitchGuid);
            var output = m_Mixer.m_OutputGroup;
            if (output != null && output.m_Mixer != m_Mixer) pitch *= output.EffectivePitch(depth + 1);
            return pitch;
        }

        internal void ValidateSidechains()
        {
            m_Mixer?.Build();
            foreach (var effect in m_Effects)
            {
                if (!effect.IsSidechain) continue;
                if (!Compat.MixerSidechainMeasured)
                    throw new NotSupportedException("AudioMixer Send, Receive and Duck Volume are measured only for " + Compat.MeasuredFamilies);
                if (effect.m_EnableWetMix)
                    throw new NotSupportedException("AudioMixer wet mixing is unsupported for effect '" + effect.m_EffectName + "' in group '" + Path + "'");
                if (effect.m_SendTarget != null && m_Mixer.FindEffectGroup(effect.m_SendTarget) == null)
                    throw new NotSupportedException("AudioMixer sends to a target outside their mixer are unmeasured in group '" + Path + "'");
            }
        }

        internal string DspConfigurationJson()
        {
            ValidateSidechains();
            var buf = new ArrayBufferWriter<byte>(512);
            using var w = new Utf8JsonWriter(buf);
            w.WriteStartObject();
            w.WritePropertyName("effects");
            w.WriteStartArray();
            for (int effectIndex = 0; effectIndex < m_Effects.Count; effectIndex++)
            {
                var effect = m_Effects[effectIndex];
                // Native ignores bypass on Send, Receive and Duck Volume (the Editor disallows it).
                bool routed = effect.IsSidechain;
                bool bypass = !routed && (m_BypassEffects || effect.m_Bypass);
                bool reverb = effect.m_EffectName == AudioMixerEffectData.SfxReverb;
                var rule = AudioMixerEffectData.Rule(effect.m_EffectName);
                var nativeParams = !rule.Supported && Compat.AudioSpatializerPluginsMeasured
                    ? AudioBackend.Current.MixerEffectParams(effect.m_EffectName)
                    : null;
                bool isNativePlugin = nativeParams != null;
                bool measured = rule.Supported || isNativePlugin;
                bool wetAllowed = rule.Wet || isNativePlugin;
                bool staticWet = rule.StaticWet;
                float maxWetDb = isNativePlugin ? AudioMixerEffectData.MaximumStaticWetDb : rule.MaxWetDb;
                if (!bypass && !reverb && !routed && !measured)
                    throw new NotSupportedException("Unsupported AudioMixer effect '" + effect.m_EffectName + "' in group '" + Path + "'");
                bool simple = effect.m_EffectName == "Lowpass Simple" || effect.m_EffectName == "Highpass Simple";
                float simpleCutoff = effect.Parameter("Cutoff freq") is string simpleGuid ? m_Mixer.Value(simpleGuid) : AudioMixerEffectData.CutoffDefault(effect.m_EffectName);
                if (!bypass && simple && !(simpleCutoff >= 10f && simpleCutoff <= 22000f))
                    throw new NotSupportedException("AudioMixer " + effect.m_EffectName + " Cutoff freq " + simpleCutoff + " is outside the Editor's range 10 to 22000");
                // A send's target registers its group, which may have no source of its own.
                var target = effect.m_EffectName == "Send" ? effect.m_SendTarget : null;
                bool targetIsSidechain = target != null && (target.IsReceive() || target.IsDuckVolume()
                    || (Compat.AudioSpatializerPluginsMeasured && AudioBackend.Current.MixerEffectCanBeSidechainTarget(target.m_EffectName)));
                var targetGroup = targetIsSidechain ? m_Mixer?.FindEffectGroup(target) : null;
                if (targetGroup != null) _ = targetGroup.Handle;
                if (!bypass && effect.m_EnableWetMix && !wetAllowed)
                    throw new NotSupportedException("AudioMixer wet mixing is unsupported for effect '" + effect.m_EffectName + "' in group '" + Path + "'");
                float wetDb = effect.m_MixLevelGuid != null ? m_Mixer.Value(effect.m_MixLevelGuid) : 0f;
                if (!bypass && effect.m_EnableWetMix && (staticWet || (reverb && wetDb > 0f))) effect.RequireMeasuredOutput();
                if (!bypass && effect.m_EnableWetMix && staticWet && !Compat.MixerStaticWetMeasured)
                    throw new NotSupportedException("AudioMixer static wet mixing is measured only for " + Compat.MeasuredFamilies);
                if (!bypass && effect.m_EnableWetMix && (!float.IsFinite(wetDb) || wetDb > maxWetDb))
                    throw new NotSupportedException("AudioMixer wet level " + wetDb + " dB exceeds the measured maximum " + maxWetDb + " dB for effect '" + effect.m_EffectName + "' in group '" + Path + "'");
                // tests/projects/mixerduck measures Send levels up to 0 dB.
                if (targetGroup != null && !(wetDb <= 0f))
                    throw new NotSupportedException("AudioMixer send level " + wetDb + " dB above 0 dB is unmeasured in group '" + Path + "'");

                w.WriteStartObject();
                w.WriteString("id", effect.m_EffectId);
                w.WriteString("kind", effect.m_EffectName);
                w.WriteBoolean("bypass", effect.m_Bypass);
                w.WriteNumber("gain", AudioMixer.DspGain(m_Mixer.Value(m_VolumeGuid)));
                // A trailing attenuation is submitted directly; an interior one ramps per frame.
                w.WriteBoolean("gainImmediate", Compat.MixerParameterGainMeasured && effectIndex + 1 == m_Effects.Count);
                w.WriteBoolean("gainRampMeasured", Compat.MixerParameterGainMeasured && effectIndex + 1 < m_Effects.Count);
                w.WriteNumber("cutoff", effect.Parameter("Cutoff freq") is string cutoff ? m_Mixer.Value(cutoff) : AudioMixerEffectData.CutoffDefault(effect.m_EffectName));
                w.WriteNumber("resonance", effect.Parameter("Resonance") is string resonance ? m_Mixer.Value(resonance) : 1f);
                w.WriteNumber("delay", effect.Parameter("Delay") is string delay ? m_Mixer.Value(delay) : 500f);
                w.WriteNumber("decay", effect.Parameter("Decay") is string decay ? m_Mixer.Value(decay) : 0f);
                w.WriteNumber("maxChannels", effect.Parameter("Max channels") is string channels ? m_Mixer.Value(channels) : 0f);
                w.WriteNumber("dryMix", effect.Parameter("Drymix") is string dry ? m_Mixer.Value(dry) : 1f);
                w.WriteNumber("wetMix", effect.Parameter("Wetmix") is string wet ? m_Mixer.Value(wet) : 1f);
                w.WritePropertyName("sfx");
                if (reverb) effect.WriteSfxReverbConfiguration(w, m_Mixer);
                else w.WriteNullValue();
                // Slot Wet uses dB, separately from an effect's own linear wet-tap controls.
                if (!bypass && wetAllowed && effect.m_EnableWetMix)
                    w.WriteNumber("mixLevel", AudioMixer.DspGain(wetDb, maxWetDb));
                else
                    w.WriteNull("mixLevel");
                w.WriteBoolean("slotWetMeasured", Compat.MixerStaticWetMeasured);
                w.WriteBoolean("effectTransitionsMeasured", Compat.MixerEffectTransitionsMeasured);
                w.WriteBoolean("surroundEffectsMeasured", Compat.AudioSurroundEffectsMeasured);
                w.WriteBoolean("slotWetTransitionsMeasured", Compat.MixerWetTransitionsMeasured);
                w.WriteBoolean("mixAudible", wetDb > (Compat.MixerStaticWetMeasured ? AudioMixer.MeasuredWetAudibilityDb : AudioMixer.LegacyWetAudibilityDb));
                w.WritePropertyName("duck");
                if (effect.m_EffectName == AudioMixerEffectData.DuckVolume) effect.WriteDuckConfiguration(w, m_Mixer);
                else w.WriteNullValue();
                w.WritePropertyName("compressor");
                if (effect.m_EffectName == AudioMixerEffectData.Compressor && !bypass) effect.WriteCompressorConfiguration(w, m_Mixer);
                else w.WriteNullValue();
                w.WritePropertyName("pitchShifter");
                if (effect.m_EffectName == AudioMixerEffectData.PitchShifter && !bypass) effect.WritePitchShifterConfiguration(w, m_Mixer);
                else w.WriteNullValue();
                w.WritePropertyName("normalize");
                if (effect.m_EffectName == AudioMixerEffectData.Normalize && !bypass) effect.WriteNormalizeConfiguration(w, m_Mixer);
                else w.WriteNullValue();
                w.WritePropertyName("flange");
                if (effect.m_EffectName == AudioMixerEffectData.Flange && !bypass) effect.WriteFlangeConfiguration(w, m_Mixer);
                else w.WriteNullValue();
                w.WritePropertyName("chorus");
                if (effect.m_EffectName == AudioMixerEffectData.Chorus && !bypass) effect.WriteChorusConfiguration(w, m_Mixer);
                else w.WriteNullValue();
                if (effect.m_EffectName == AudioMixerEffectData.Distortion && !bypass)
                    w.WriteNumber("distortion", effect.DistortionConfiguration(m_Mixer));
                else
                    w.WriteNull("distortion");
                w.WritePropertyName("eq");
                if (effect.m_EffectName == AudioMixerEffectData.ParamEq && !bypass) effect.WriteParamEqConfiguration(w, m_Mixer);
                else w.WriteNullValue();
                w.WritePropertyName("nativePlugin");
                if (isNativePlugin) effect.WriteNativePluginConfiguration(w, m_Mixer, nativeParams);
                else w.WriteNullValue();
                if (targetGroup != null) w.WriteString("sendTarget", target.m_EffectId);
                else w.WriteNull("sendTarget");
                w.WriteNumber("sendLevel", targetGroup != null ? AudioMixer.DspGain(wetDb) : 0f);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            var parent = m_Parent != null ? m_Parent : (m_Mixer != null && m_Mixer.m_OutputGroup != null ? m_Mixer.m_OutputGroup : null);
            var master = m_Mixer != null && m_Mixer.m_MasterGroup != null ? m_Mixer.m_MasterGroup : null;
            w.WriteNumber("handle", m_Handle);
            w.WriteNumber("parent", parent != null ? parent.Handle : 0UL);
            w.WriteNumber("mixer", master != null ? master.Handle : 0UL);
            w.WriteBoolean("inputFadeFromMixer", Compat.MixerGraphStartupMeasured);
            w.WriteBoolean("enableSuspend", m_Parent == null && m_Mixer != null && m_Mixer.m_EnableSuspend);
            w.WriteNumber("suspendThreshold", SuspensionGain(m_Mixer?.m_SuspendThreshold ?? -80f));
            w.WriteBoolean("muted", m_Mute || (m_Mixer != null && m_Mixer.AnySolo && !InSoloPath()));
            w.WriteBoolean("bypass", m_BypassEffects);
            w.WriteBoolean("observe", m_ObserveOutput);
            w.WriteEndObject();
            w.Flush();
            return Encoding.UTF8.GetString(buf.WrittenSpan);
        }

        // The constant-tail boundary in tests/projects/mixersuspend distinguishes this
        // approximation from exact pow(10, db/20). Suspension has no attenuation mute floor.
        static float SuspensionGain(float db)
        {
            float exponent = (db * 0.05f) * 3.3229959f;
            int integral = Mathf.FloorToInt(exponent);
            float fraction = exponent - integral;
            float polynomial = (1f + fraction * 0.6822701f) + (fraction * fraction) * 0.31772992f;
            return polynomial * BitConverter.Int32BitsToSingle((integral + 127) << 23);
        }

        bool InSoloPath()
        {
            for (var g = this; g != null; g = g.m_Parent) if (g.m_Solo) return true;
            return HasSoloDescendant(this);
        }

        static bool HasSoloDescendant(AudioMixerGroup group)
        {
            foreach (var child in group.m_Children)
                if (child != null && (child.m_Solo || HasSoloDescendant(child))) return true;
            return false;
        }

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            T Resolve<T>(ObjectRef r) where T : Object => r.IsNull || resolver == null ? null : resolver.Resolve(r, typeof(T)) as T;
            m_Mixer = Resolve<AudioMixer>(body.Ref("m_AudioMixer"));
            m_GroupId = body.Str("m_GroupID");
            m_VolumeGuid = NullIfZero(body.Str("m_Volume"));
            m_PitchGuid = NullIfZero(body.Str("m_Pitch"));
            m_Mute = body.Bool("m_Mute");
            m_Solo = body.Bool("m_Solo");
            m_BypassEffects = body.Bool("m_BypassEffects");
            m_Children.Clear();
            foreach (var item in body.Get("m_Children")?.Seq() ?? Array.Empty<YNode>())
            {
                var child = Resolve<AudioMixerGroup>(item.AsRef());
                if (child != null) m_Children.Add(child);
            }
            m_EffectParameters.Clear();
            m_Effects.Clear();
            foreach (var item in body.Get("m_Effects")?.Seq() ?? Array.Empty<YNode>())
                if (AudioMixerEffectAdapters.Extract(Resolve<Object>(item.AsRef())) is AudioMixerEffectData effect)
                {
                    m_Effects.Add(effect);
                    m_EffectParameters.AddRange(effect.m_Parameters);
                }
        }

        internal static string NullIfZero(string guid) =>
            string.IsNullOrEmpty(guid) || guid.Trim('0').Length == 0 ? null : guid;
    }

    /// <summary>A snapshot: stored parameter values (and per-parameter transition types).</summary>
    [ClassId(245)]
    public partial class AudioMixerSnapshot : Object, UnityEngine.Internal.ISubAssetNotDuplicatable
    {
        internal AudioMixer m_Mixer;
        internal string m_SnapshotId;
        internal readonly Dictionary<string, float> m_Values = new Dictionary<string, float>();
        internal readonly Dictionary<string, int> m_TransitionTypes = new Dictionary<string, int>();

        internal AudioMixerSnapshot() { }

        public AudioMixer audioMixer => m_Mixer;

        /// <summary>An instantiated snapshot transitions too (measured: no error; what it changes is
        /// unmeasured), here to the values it copied, which no script can change.</summary>
        public void TransitionTo(float timeToReach) => audioMixer.TransitionToSnapshot(this, timeToReach);

        /// <summary>A copy that keeps its mixer and values but is none of the mixer's snapshots
        /// (Unity 6000.0.71f1: tests/projects/mixerclone).</summary>
        internal Object CloneObject()
        {
            if (!Compat.AssetCloneResourcesMeasured)
                throw new NotSupportedException("AudioMixerSnapshot instantiation is measured only for " + Compat.MeasuredFamilies + ".");
            var copy = new AudioMixerSnapshot { m_Mixer = m_Mixer, m_SnapshotId = m_SnapshotId };
            foreach (var pair in m_Values) copy.m_Values[pair.Key] = pair.Value;
            foreach (var pair in m_TransitionTypes) copy.m_TransitionTypes[pair.Key] = pair.Value;
            return copy;
        }

        internal float ValueOf(string guid, Dictionary<string, float> defaults) =>
            m_Values.TryGetValue(guid, out var v) ? v : defaults.TryGetValue(guid, out v) ? v : 0f;

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            var mixer = body.Ref("m_AudioMixer");
            m_Mixer = mixer.IsNull || resolver == null ? null : resolver.Resolve(mixer, typeof(AudioMixer)) as AudioMixer;
            m_SnapshotId = body.Str("m_SnapshotID");
            m_Values.Clear();
            if (body.Get("m_FloatValues") is YNode values && values.Kind == YKind.Map)
                for (int i = 0; i < values.Keys.Length; i++) m_Values[values.Keys[i]] = values.Values[i].AsFloat();
            m_TransitionTypes.Clear();
            if (body.Get("m_TransitionOverrides") is YNode overrides && overrides.Kind == YKind.Map)
                for (int i = 0; i < overrides.Keys.Length; i++) m_TransitionTypes[overrides.Keys[i]] = overrides.Values[i].AsInt();
        }
    }
}
