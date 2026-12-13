using Unbound.Runtime;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Audio;
using B2BodyType = Unbound.Box2D.Dynamics.BodyType;

namespace Unbound.Runtime
{
    // Listener samples shared by the source and frame packets.
    internal struct AudioListenerPose
    {
        internal Vector3 Position, Forward, Up;
        internal static AudioListenerPose Identity => new AudioListenerPose { Forward = Vector3.forward, Up = Vector3.up };
        internal static AudioListenerPose Of(AudioListener listener) => new AudioListenerPose
        { Position = listener.transform.position, Forward = listener.transform.forward, Up = listener.transform.up };
    }

    /// <summary>
    /// The audio update (PlayerLoop PostLateUpdate.UpdateAudio, registered when an audio type is
    /// first used): snapshot transitions and mixer group levels, every active source's transform and
    /// settings, the listener; then the mixer's frame (the virtual device advances by the frame's
    /// real time). The doppler velocity of a source or listener whose <c>velocityUpdateMode</c>
    /// picks the fixed loop is sampled in FixedUpdate.AudioFixedUpdate instead (<see cref="FixedUpdate"/>).
    /// </summary>
    internal static unsafe class AudioSystem
    {
        static AudioFilterDescriptor[] s_ListenerFilters;
        static readonly List<AudioReverbZone> s_Zones = new List<AudioReverbZone>();
        // Disabled zones keep the shared return alive until their objects are destroyed.
        static readonly List<AudioReverbZone> s_InitializedZones = new List<AudioReverbZone>();
        // A new shared return starts when no initialized zone objects remain.
        static ulong s_ZoneGeneration;
        // A new shared return keeps a processing default until its request changes.
        // Requests survive return recreation (tests/projects/audiopitch listener-scripts).
        struct InitialZoneParameter
        {
            float m_Requested, m_Effective;
            internal InitialZoneParameter(float initial, float requested) { m_Requested = requested; m_Effective = initial; }
            internal void Restart(float initial) => m_Effective = initial;
            internal float Observe(float requested)
            {
                if (!float.IsFinite(requested)) return requested;
                if (requested != m_Requested) m_Effective = requested;
                m_Requested = requested;
                return m_Effective;
            }
        }
        // Descriptor order: dry, room, room HF, decay, decay HF, reflections, reflection delay,
        // reverb, reverb delay, diffusion, density, HF reference, room LF, LF reference.
        static readonly float[] s_ZoneDefaults = {
            -10000f, -10000f, 0f, 1f, 0.5f, -10000f, 0.02f,
            0f, 0.04f, 100f, 100f, 5000f, 0f, 250f
        };
        static readonly float[] s_InitialZoneRequests = {
            -10000f, -10000f, -10000f, 1f, 1f, -2602f, 0.007f,
            200f, 0.011f, 0f, 0f, 5000f, 0f, 250f
        };
        static readonly InitialZoneParameter[] s_ZoneParameters = CreateZoneParameters();
        static ulong s_ZoneParameterGeneration;

        static InitialZoneParameter[] CreateZoneParameters()
        {
            var parameters = new InitialZoneParameter[s_ZoneDefaults.Length];
            for (int i = 0; i < parameters.Length; i++)
                parameters[i] = new InitialZoneParameter(s_ZoneDefaults[i], s_InitialZoneRequests[i]);
            return parameters;
        }

        static void ResetZoneInitialization()
        {
            for (int i = 0; i < s_ZoneParameters.Length; i++)
                s_ZoneParameters[i] = new InitialZoneParameter(s_ZoneDefaults[i], s_InitialZoneRequests[i]);
            s_ZoneParameterGeneration = 0;
            s_InitializedZones.Clear();
            s_InitializedZones.AddRange(s_Zones);
            s_ZoneGeneration = s_InitializedZones.Count > 0 ? 1ul : 0ul;
        }

        /// <summary>The hearing listener's position at the last update (reverb zone mix curves).</summary>
        internal static Vector3 s_HearingPosition;
        internal static Vector3 s_HearingVelocity;
        internal static AudioListenerPose s_HearingPose = AudioListenerPose.Identity;
        static readonly List<AudioSource> s_Sources = new List<AudioSource>();
        static readonly List<AudioListener> s_Listeners = new List<AudioListener>();
        static int s_FixedModeSources;
        static int s_FixedModeListeners;
        static bool s_HasDynamicGlobalListenerSources;
        static readonly List<AudioListener> s_ListenerEffects = new List<AudioListener>();
        static readonly LinkedList<AudioListener> s_ListenerConnections = new LinkedList<AudioListener>();
        static bool s_ListenerConnectionsChanged;
        static readonly List<AudioMixer> s_Mixers = new List<AudioMixer>();
        static readonly List<AudioMixerGroup> s_Groups = new List<AudioMixerGroup>();
        static readonly List<AudioClip> s_Loading = new List<AudioClip>();
        static readonly List<AudioClip> s_PendingUnloads = new List<AudioClip>();
        static readonly List<AudioClip> s_DrainUnloads = new List<AudioClip>();
        static AudioSource[] s_Snapshot = new AudioSource[16];
        static float s_ListenerVolume = float.NaN;
        static bool s_ListenerPaused;
        static int s_WarnedListeners = 1;
        static bool s_WarnedNoListener;
        static AudioStatus s_Status;

        static AudioSystem()
        {
            // The virtual device counts the frame's real time as it starts, after the frame's
            // time update and before DirectorSampleTime and the scripts read the dsp clock.
            PlayerLoopDriver.Register(typeof(UnityEngine.PlayerLoop.TimeUpdate.WaitForLastPresentationAndUpdateTime), AdvanceClock);
            PlayerLoopDriver.Register(typeof(UnityEngine.PlayerLoop.PostLateUpdate.UpdateAudio), Update);
            PlayerLoopDriver.Register(typeof(UnityEngine.PlayerLoop.FixedUpdate.AudioFixedUpdate), FixedUpdate);
            try { AudioBackend.Current.InstallCallback(); }
            catch (Exception e) { Debug.LogException(e); }
        }

        internal static void EnsureRegistered() { }

        internal static IReadOnlyList<AudioListener> Listeners => s_Listeners;

        internal static float ListenerVolume
        {
            get
            {
                if (float.IsNaN(s_ListenerVolume)) s_ListenerVolume = Mathf.Clamp01(AudioBackend.Current.ProjectSettings.Volume);
                return s_ListenerVolume;
            }
            set => s_ListenerVolume = value;
        }

        internal static bool ListenerPaused
        {
            get => s_ListenerPaused;
            set => s_ListenerPaused = value;
        }

        internal static AudioStatus Status => s_Status;

        // ------------------------------------------------------------------ registries

        internal static void Add(AudioSource source)
        {
            if (!s_Sources.Contains(source))
            {
                s_Sources.Add(source);
                if (source.m_VelocityUpdateMode == AudioVelocityUpdateMode.Fixed && !source.m_TrackedFixedMode)
                {
                    source.m_TrackedFixedMode = true;
                    s_FixedModeSources++;
                }
            }
        }

        internal static void Remove(AudioSource source)
        {
            if (s_Sources.Remove(source) && source.m_TrackedFixedMode)
            {
                source.m_TrackedFixedMode = false;
                s_FixedModeSources = Math.Max(0, s_FixedModeSources - 1);
            }
        }

        internal static void UpdateSourceFixedMode(AudioSource source)
        {
            bool want = source.m_VelocityUpdateMode == AudioVelocityUpdateMode.Fixed && s_Sources.Contains(source);
            if (want == source.m_TrackedFixedMode) return;
            source.m_TrackedFixedMode = want;
            s_FixedModeSources = Math.Max(0, s_FixedModeSources + (want ? 1 : -1));
        }

        internal static void UpdateListenerFixedMode(AudioListener listener)
        {
            bool want = listener.m_VelocityUpdateMode == AudioVelocityUpdateMode.Fixed && s_Listeners.Contains(listener);
            if (want == listener.m_TrackedFixedMode) return;
            listener.m_TrackedFixedMode = want;
            s_FixedModeListeners = Math.Max(0, s_FixedModeListeners + (want ? 1 : -1));
        }

        internal static void Add(AudioListener listener)
        {
            s_Listeners.Remove(listener);
            s_Listeners.Add(listener);
            if (listener.m_VelocityUpdateMode == AudioVelocityUpdateMode.Fixed && !listener.m_TrackedFixedMode)
            {
                listener.m_TrackedFixedMode = true;
                s_FixedModeListeners++;
            }
            if (Compat.AudioListenerChainMeasured) ConnectListener(listener);
            s_HearingPose = AudioListenerPose.Of(listener);
            if (Compat.AudioSpatialStereoMeasured) s_HearingPosition = s_HearingPose.Position;
            s_HearingVelocity = listener.m_Velocity;
        }

        internal static void Remove(AudioListener listener)
        {
            bool wasHearing = s_Listeners.Count > 0 && ReferenceEquals(s_Listeners[s_Listeners.Count - 1], listener);
            s_Listeners.Remove(listener);
            if (listener.m_TrackedFixedMode)
            {
                listener.m_TrackedFixedMode = false;
                s_FixedModeListeners = Math.Max(0, s_FixedModeListeners - 1);
            }
            if (listener.m_FilterConnection?.List != null)
            {
                s_ListenerConnections.Remove(listener.m_FilterConnection);
                s_ListenerConnectionsChanged = true;
            }
            if (!wasHearing) return;
            s_Listeners.RemoveAll(l => l == null);
            var hearing = s_Listeners.Count > 0 ? s_Listeners[s_Listeners.Count - 1] : null;
            s_HearingPose = hearing != null ? AudioListenerPose.Of(hearing) : AudioListenerPose.Identity;
            if (Compat.AudioSpatialStereoMeasured) s_HearingPosition = s_HearingPose.Position;
            s_HearingVelocity = hearing != null ? hearing.m_Velocity : Vector3.zero;
        }

        // Enabling a listener and attaching a component to its GameObject both (re)append its
        // units to the connection order, the latter also while the listener is disabled.
        // Pose selection still uses the enabled-listener list.
        internal static void ListenerComponentAdded(AudioListener listener)
        {
            if (Compat.AudioListenerChainMeasured) ConnectListener(listener);
        }

        static void ConnectListener(AudioListener listener)
        {
            listener.m_FilterConnectionChanged = true;
            var connection = listener.m_FilterConnection ??= new LinkedListNode<AudioListener>(listener);
            if (connection.List != null) s_ListenerConnections.Remove(connection);
            s_ListenerConnections.AddLast(connection);
            if (s_ListenerEffects.Capacity < s_ListenerConnections.Count)
                s_ListenerEffects.Capacity = Math.Max(s_ListenerConnections.Count, Math.Max(4, s_ListenerEffects.Capacity * 2));
            s_ListenerConnectionsChanged = true;
        }

        static void PrepareListenerConnections()
        {
            if (!s_ListenerConnectionsChanged) return;
            s_ListenerEffects.Clear();
            foreach (var listener in s_ListenerConnections) s_ListenerEffects.Add(listener);
            s_ListenerConnectionsChanged = false;
        }

        internal static void Add(AudioReverbZone zone)
        {
            if (s_Zones.Contains(zone)) return;
            if (!s_InitializedZones.Contains(zone))
            {
                if (s_InitializedZones.Count == 0) s_ZoneGeneration++;
                s_InitializedZones.Add(zone);
            }
            s_Zones.Add(zone);
            if (Compat.AudioZoneStartupMeasured)
            {
                // Activation observes the zone's current pose before later script edits.
                float* parameters = stackalloc float[14];
                AudioReverbZone.Blend(s_Zones, s_HearingPosition, parameters);
                ApplyZoneParameters(parameters);
            }
        }

        static void ApplyZoneParameters(float* parameters)
        {
            if (s_ZoneParameterGeneration != s_ZoneGeneration)
            {
                for (int i = 0; i < s_ZoneParameters.Length; i++)
                    s_ZoneParameters[i].Restart(s_ZoneDefaults[i]);
                s_ZoneParameterGeneration = s_ZoneGeneration;
            }
            for (int i = 0; i < s_ZoneParameters.Length; i++)
                parameters[i] = s_ZoneParameters[i].Observe(parameters[i]);
        }

        internal static void Remove(AudioReverbZone zone)
        {
            if (s_Zones.Remove(zone) && Compat.AudioZoneStartupMeasured)
            {
                // Removing the last active zone submits an absent-zone request immediately,
                // even when another zone is created before the next audio frame.
                float* parameters = stackalloc float[14];
                AudioReverbZone.Blend(s_Zones, s_HearingPosition, parameters);
                ApplyZoneParameters(parameters);
            }
        }

        internal static void Forget(AudioReverbZone zone)
        {
            s_Zones.Remove(zone);
            s_InitializedZones.Remove(zone);
        }

        internal static void Add(AudioMixer mixer)
        {
            if (!s_Mixers.Contains(mixer)) s_Mixers.Add(mixer);
        }

        internal static void QueueLoad(AudioClip clip)
        {
            if (!s_Loading.Contains(clip)) s_Loading.Add(clip);
        }

        /// <summary>Defers native PCM release from re-entrant mixer callbacks until after
        /// <c>AudioBackend.Frame</c> releases the mixer lock.</summary>
        internal static void QueueUnload(AudioClip clip)
        {
            if (clip == null) return;
            lock (s_PendingUnloads)
                if (!s_PendingUnloads.Contains(clip)) s_PendingUnloads.Add(clip);
        }

        static void FlushPendingUnloads()
        {
            lock (s_PendingUnloads)
            {
                if (s_PendingUnloads.Count == 0) return;
                s_DrainUnloads.AddRange(s_PendingUnloads);
                s_PendingUnloads.Clear();
            }
            for (int i = 0; i < s_DrainUnloads.Count; i++)
                s_DrainUnloads[i]?.TryUnloadNativeSamples();
            s_DrainUnloads.Clear();
        }

        /// <summary>A group got a mixer handle: send its level now (a source may play this frame).</summary>
        internal static void PushGroup(AudioMixerGroup group)
        {
            if (!s_Groups.Contains(group)) s_Groups.Add(group);
            if (group.m_Mixer != null) Add(group.m_Mixer);
            group.ForceSync(AudioBackend.Current);
        }

        static ulong s_ClipResetEpoch;
        internal static uint s_ResetGeneration;

        /// <summary>AudioSettings.Reset stopped every voice.</summary>
        internal static void OnReset()
        {
            unchecked { s_ResetGeneration++; }
            s_HasDynamicGlobalListenerSources = false;
            s_HearingVelocity = Vector3.zero;
            RemoveNulls(s_Listeners);
            s_HearingPose = s_Listeners.Count > 0
                ? AudioListenerPose.Of(s_Listeners[s_Listeners.Count - 1]) : AudioListenerPose.Identity;
            if (Compat.AudioSpatialStereoMeasured) s_HearingPosition = s_HearingPose.Position;
            ResetZoneInitialization();
            if (Compat.AudioClipResetDataMeasured)
            {
                ulong epoch = ++s_ClipResetEpoch;
                foreach (AudioClip clip in ObjectRegistry.All(typeof(AudioClip))) clip.OnAudioReset(epoch);
            }
            foreach (var source in s_Sources)
            {
                source.m_Paused = false;
                source.m_Dirty = true;
                source.m_HasSentPacket = false;
                source.m_HasAudioFrame = false;
                source.OnAudioResetContainer();
            }
        }

        // ------------------------------------------------------------------ threading

        /// <summary>Audio lifecycle and capture entry points (such as AudioRenderer and
        /// AudioSettings.Reset) may only run on the main thread outside audio callbacks.</summary>
        internal static bool IsCallerAllowed() => !MainThreadCheck.t_InAudioCallback && MainThreadCheck.Allowed;

        internal static void CheckMainThread(string api)
        {
            if (!IsCallerAllowed()) MainThreadCheck.Throw(api);
        }

        internal static bool ValidSpectrumLength(int length)
        {
            if (length >= 64 && length <= 8192 && (length & (length - 1)) == 0) return true;
            Debug.LogError("Length of the samples array must be a power of two between 64 and 8192.");
            return false;
        }

        // ------------------------------------------------------------------ velocity update mode

        /// <summary>
        /// Whether the velocity of a source or listener on <paramref name="go"/> follows the fixed
        /// loop. Unity 6000.0 AudioVelocityUpdateMode: Fixed updates in the FixedUpdate loop,
        /// Dynamic in the Update loop, Auto in the FixedUpdate loop "if it is attached to a
        /// Rigidbody", dynamic otherwise. Unbound's choices (unmeasured): "attached" means a 3D
        /// Rigidbody on this GameObject or on a parent (what moves the object in fixed steps, as
        /// colliders attach to a parent's body); Rigidbody2D and ArticulationBody do not count (the
        /// page names Rigidbody); a value outside the enum is Dynamic.
        /// </summary>
        internal static bool UpdatesInFixedStep(AudioVelocityUpdateMode mode, GameObject go)
        {
            if (mode == AudioVelocityUpdateMode.Fixed) return true;
            if (mode != AudioVelocityUpdateMode.Auto || go == null || Rigidbody.s_LiveCount == 0) return false;
            for (var t = go.transform; t != null; t = t.m_Parent)
            {
                var owner = t.m_GameObject;
                if (owner == null) break;
                var components = owner.m_Components;
                for (int i = 0; i < components.Count; i++)
                    if (components[i] is Rigidbody body && !body.m_Destroyed) return true;
            }
            return false;
        }

        /// <summary>
        /// The position a fixed-loop sample of <paramref name="t"/> reads: the pose of the last
        /// physics step, not the pose between steps that an interpolated or extrapolated body's
        /// Transform shows (PreUpdate.PhysicsUpdate and PreUpdate.Physics2DUpdate write that pose to
        /// the Transform each frame). Unbound's choices (unmeasured): the nearest GameObject (this
        /// one or a parent) with a Rigidbody or a Rigidbody2D decides, and on one GameObject a
        /// Rigidbody counts before a Rigidbody2D. While a 3D body's Transform shows the in-between
        /// pose (it has a body, interpolates or extrapolates, the simulation runs in FixedUpdate,
        /// and no script moved the Transform since physics wrote it), the object keeps its current
        /// offset from the body's Transform, carried by the body's rotation: simulated position +
        /// simulated rotation × (inverse Transform rotation × (object position − body Transform
        /// position)). The body itself reads exactly its simulated position (the same pose
        /// <c>Rigidbody.position</c> returns). For a Rigidbody2D see <see cref="FixedStepPosition2D"/>.
        /// Otherwise the Transform's position.
        /// </summary>
        internal static Vector3 FixedStepPosition(Transform t)
        {
            for (var p = t; p != null; p = p.m_Parent)
            {
                var owner = p.m_GameObject;
                if (owner == null) break;
                Rigidbody2D body2D = null;
                foreach (var c in owner.m_Components)
                {
                    if (c is Rigidbody2D candidate)
                    {
                        if (body2D == null && !candidate.m_Destroyed) body2D = candidate;
                        continue;
                    }
                    if (c is not Rigidbody body || body.m_Destroyed) continue;
                    if (body.m_Body == 0 || body.m_Interpolation == RigidbodyInterpolation.None
                        || Physics.s_SimulationMode != SimulationMode.FixedUpdate
                        || p.m_Version != body.m_TransformVersion)
                        return t.position;
                    if (ReferenceEquals(p, t)) return body.m_CurrentPosition;
                    var offset = Quaternion.Inverse(p.rotation) * (t.position - p.position);
                    return body.m_CurrentPosition + body.m_CurrentRotation * offset;
                }
                if (body2D != null) return FixedStepPosition2D(t, p, body2D);
            }
            return t.position;
        }

        /// <summary>
        /// <see cref="FixedStepPosition"/> for an object on, or under, the Rigidbody2D
        /// <paramref name="rb"/> on <paramref name="p"/>. The Transform shows the in-between pose
        /// under the conditions PreUpdate.Physics2DUpdate writes it: the body exists, interpolates or
        /// extrapolates, is not static, 2D physics simulates in FixedUpdate, and no script moved the
        /// Transform since physics wrote it. Then the body reads its simulated position at its
        /// Transform's z (the pose <c>Rigidbody2D.position</c> returns; 2D physics keeps z), and a
        /// child keeps its current offset from the body's Transform, turned about z by the simulated
        /// angle minus the angle the Transform shows (Unbound's choice, unmeasured). Otherwise the
        /// Transform's position.
        /// </summary>
        static Vector3 FixedStepPosition2D(Transform t, Transform p, Rigidbody2D rb)
        {
            var body = rb.m_Body;
            if (body == null || rb.m_Interpolate == RigidbodyInterpolation2D.None
                || body.BodyType == B2BodyType.StaticBody
                || Physics2D.s_SimulationMode != SimulationMode2D.FixedUpdate
                || p.m_Version != rb.m_TransformVersion)
                return t.position;
            var at = p.position;
            var simulated = new Vector3(rb.m_CurrentPosition.x, rb.m_CurrentPosition.y, at.z);
            if (ReferenceEquals(p, t)) return simulated;
            var turn = QuaternionMath.AngleAxis((rb.m_CurrentAngle - rb.m_SyncAngle) * Mathf.Rad2Deg, Vector3.forward);
            return simulated + turn * (t.position - at);
        }

        /// <summary>Velocity sampled on the selected update loop. A source's own Rigidbody supplies
        /// its velocity; listeners and other sources use a transform delta times reciprocal time.
        /// Measured by tests/projects/audiodistortion on 6000.0.71f1.</summary>
        internal static void SampleMotion(GameObject owner, bool useBodyVelocity, Vector3 position, double deltaTime,
            ref Vector3 previous, ref bool hasPrevious, ref Vector3 velocity)
        {
            Rigidbody body = null;
            if (useBodyVelocity && Compat.AudioSpatialStereoMeasured && owner != null && Rigidbody.s_LiveCount > 0)
            {
                var components = owner.m_Components;
                for (int i = 0; i < components.Count; i++)
                {
                    if (components[i] is Rigidbody candidate && !candidate.m_Destroyed)
                    {
                        body = candidate;
                        break;
                    }
                }
            }
            if (body != null)
                velocity = body.linearVelocity;
            else if (hasPrevious && deltaTime > 0f)
                velocity = Compat.AudioSpatialStereoMeasured
                    ? (position - previous) * (float)(1.0 / deltaTime)
                    : (position - previous) / (float)deltaTime;
            previous = position;
            hasPrevious = true;
        }

        /// <summary>
        /// Each fixed step (FixedUpdate.AudioFixedUpdate): the velocity of the sources and the
        /// hearing listener that follow the fixed loop, from the motion since the previous fixed
        /// step over the step's <c>fixedDeltaTime</c>. Unbound's choices (unmeasured): every step
        /// samples, so the frame's packet carries the last step's velocity; a frame without a step
        /// (also every frame at timeScale 0) keeps the previous velocity; positions are read at
        /// this node, before the step's physics, as the previous step's simulated pose for an
        /// interpolated or extrapolated body (<see cref="FixedStepPosition"/>); teleports are not
        /// filtered, as in the frame loop.
        /// </summary>
        internal static void FixedUpdate()
        {
            if (Rigidbody.s_LiveCount == 0 && s_FixedModeSources == 0 && s_FixedModeListeners == 0)
            {
                if (Compat.AudioSpatialStereoMeasured && s_Listeners.Count == 0)
                {
                    s_HearingVelocity = Vector3.zero;
                    s_HearingPose = AudioListenerPose.Identity;
                    s_HearingPosition = Vector3.zero;
                }
                return;
            }
            double step = Compat.AudioSpatialStereoMeasured ? Time.FixedClockDuration : Time.fixedDeltaTime;
            bool submit = false;
            var previousListenerPose = s_HearingPose;
            bool listenerInFixedStep = false;
            if (Compat.AudioSpatialStereoMeasured) listenerInFixedStep = SampleHearingMotion(fixedStep: true, step);
            int n = s_Sources.Count;
            if (n > 0)
            {
                if (s_Snapshot.Length < n) s_Snapshot = new AudioSource[Math.Max(n, s_Snapshot.Length * 2)];
                s_Sources.CopyTo(s_Snapshot);
                for (int i = 0; i < n; i++)
                {
                    var source = s_Snapshot[i];
                    s_Snapshot[i] = null;
                    if (source == null || source.m_GameObject == null) continue;
                    try
                    {
                        bool inFixedStep = source.SampleMotion(fixedStep: true, step, previousListenerPose);
                        if (Compat.AudioSpatialStereoMeasured && inFixedStep)
                        {
                            source.Flush(always: true);
                            submit = true;
                        }
                    }
                    catch (Exception e) { Debug.LogException(e, source); }
                }
            }
            RemoveNulls(s_Listeners);
            if (s_Listeners.Count > 0)
            {
                var listener = s_Listeners[s_Listeners.Count - 1];
                try
                {
                    if (!Compat.AudioSpatialStereoMeasured) listener.SampleMotion(fixedStep: true, step);
                    submit |= Compat.AudioSpatialStereoMeasured && listenerInFixedStep;
                }
                catch (Exception e) { Debug.LogException(e, listener); }
            }
            if (submit)
            {
                if (s_HasDynamicGlobalListenerSources)
                {
                    s_HasDynamicGlobalListenerSources = false;
                    for (int i = 0; i < s_Sources.Count; i++)
                    {
                        var source = s_Sources[i];
                        if (source != null && source.m_GameObject != null && source.m_Handle != 0
                            && !source.m_MotionInFixedStep)
                            source.Flush(always: true);
                    }
                }
                SubmitFrame(0, 0, fixedStep: true);
            }
        }

        // ------------------------------------------------------------------ the frame

        static void RemoveNulls<T>(List<T> list) where T : UnityEngine.Object
        {
            int write = 0;
            int count = list.Count;
            for (int read = 0; read < count; read++)
            {
                var item = list[read];
                if (item != null)
                {
                    if (write != read) list[write] = item;
                    write++;
                }
            }
            if (write < count) list.RemoveRange(write, count - write);
        }

        static bool SampleHearingMotion(bool fixedStep, double deltaTime)
        {
            RemoveNulls(s_Listeners);
            if (s_Listeners.Count == 0)
            {
                s_HearingVelocity = Vector3.zero;
                s_HearingPose = AudioListenerPose.Identity;
                s_HearingPosition = Vector3.zero;
                return false;
            }
            var listener = s_Listeners[s_Listeners.Count - 1];
            bool inFixedStep = listener.SampleMotion(fixedStep, deltaTime);
            s_HearingVelocity = listener.m_Velocity;
            if (fixedStep == inFixedStep)
            {
                s_HearingPose = AudioListenerPose.Of(listener);
                s_HearingPose.Position = listener.m_LastPosition;
                s_HearingPosition = s_HearingPose.Position;
            }
            return inFixedStep;
        }

        internal static void AdvanceClock()
        {
            try { AudioBackend.Current.AdvanceClock(Math.Max(0.0, Time.s_RealDeltaTime)); }
            catch (Exception e) { Debug.LogException(e); }
        }

        internal static void Update()
        {
            var backend = AudioBackend.Current;
            float realDelta = (float)Math.Max(0.0, Time.s_RealDeltaTime);
            // AudioRenderer controls distinguish the game frame step from elapsed wall time.
            double motionDelta = Compat.AudioSpatialStereoMeasured ? Time.s_FrameDeltaTime : realDelta;

            foreach (var mixer in s_Mixers) mixer.Tick(Time.deltaTime, realDelta);
            for (int i = s_Groups.Count - 1; i >= 0; i--)
            {
                var group = s_Groups[i];
                if (group == null || group.m_Handle == 0)
                {
                    s_Groups.RemoveAt(i);
                    continue;
                }
                group.SyncIfDirty(backend);
            }

            for (int i = s_Loading.Count - 1; i >= 0; i--)
            {
                var clip = s_Loading[i];
                if (clip != null && clip.m_LoadState == AudioDataLoadState.Loading) clip.CompleteBackgroundLoad();
            }
            s_Loading.Clear();
            FlushPendingUnloads();

            var previousListenerPose = s_HearingPose;
            bool hearingInFixedStep = false;
            if (Compat.AudioSpatialStereoMeasured)
            {
                hearingInFixedStep = SampleHearingMotion(fixedStep: false, motionDelta);
                // Frame sources use the listener's latest pose; fixed sources retain the pose
                // from before the fixed listener sample (tests/projects/audioreverb).
                previousListenerPose = s_HearingPose;
            }
            RemoveNulls(s_Listeners);
            if (s_Listeners.Count > 0)
            {
                var hearing = s_Listeners[s_Listeners.Count - 1];
                if (!Compat.AudioSpatialStereoMeasured) s_HearingPosition = hearing.transform.position;
            }
            int n = s_Sources.Count;
            if (s_Snapshot.Length < n) s_Snapshot = new AudioSource[Math.Max(n, s_Snapshot.Length * 2)];
            s_Sources.CopyTo(s_Snapshot);
            int playing = 0;
            bool needPlayingCount = s_Listeners.Count == 0 && !s_WarnedNoListener;
            bool measuredSpatial = Compat.AudioSpatialStereoMeasured;
            bool canUseGlobalListener = measuredSpatial && !hearingInFixedStep
                && Rigidbody.s_LiveCount == 0 && s_FixedModeSources == 0 && s_FixedModeListeners == 0
                && backend.SupportsGlobalListener;
            s_HasDynamicGlobalListenerSources = canUseGlobalListener && n > 0;
            bool lazyHandle = backend.SupportsLazySourceHandle;
            bool noLiveFilterComponents = AudioFilterChain.s_LiveFilterCount == 0;
            for (int i = 0; i < n; i++)
            {
                var source = s_Snapshot[i];
                if (source != null) source.m_PendingPlayOnAwake = false;
                s_Snapshot[i] = null;
                if (source == null || source.m_GameObject == null) continue;
                try
                {
                    bool inFixedStep = source.SampleMotion(fixedStep: false, motionDelta, previousListenerPose);
                    bool hasFilter;
                    if (lazyHandle && source.m_Handle == 0)
                    {
                        hasFilter = AudioFilters.HasAnyActiveFilterScript(source.m_GameObject);
                        if (hasFilter) hasFilter = AudioFilters.Update(source.Handle, source.m_GameObject);
                    }
                    else
                    {
                        hasFilter = AudioFilters.Update(source.Handle, source.m_GameObject);
                    }
                    source.m_HasFilter = hasFilter;
                    if (lazyHandle && source.m_Handle == 0 && !hasFilter && noLiveFilterComponents
                        && source.m_FilterScripts == null
                        && !source.m_Spatialize && !source.m_KeepOutput && !source.m_ResetComponents
                        && !source.IsContainerVoicePlaying)
                    {
                        if (source.m_OutputGroup != null && source.m_OutputGroup.m_Handle == 0)
                            _ = source.m_OutputGroup.Handle;
                        source.m_DeferredClipPresent = source.m_Clip != null && source.m_Clip.m_Handle != 0;
                        if (source.m_ActivationPending || source.m_ReconnectionPending)
                            AudioFilterChain.UpdateActivationNoFilters(source);
                        source.m_ReconnectionPending = false;
                        source.UpdateContainerRuntime();
                        source.m_HasAudioFrame = true;
                        continue;
                    }
                    source.FlushFromUpdate(canUseGlobalListener && !inFixedStep, sampledPositionValid: !inFixedStep);
                    source.UpdateContainerRuntime();
                    source.m_ReconnectionPending = false;
                    if (needPlayingCount && playing == 0 && !source.m_Paused)
                    {
                        bool isPlayingVoice = source.IsContainerVoicePlaying;
                        if (!isPlayingVoice && source.m_Handle != 0)
                        {
                            var state = backend.State(source.m_Handle);
                            isPlayingVoice = state.Main != AudioVoiceState.None || state.OneShots > 0;
                        }
                        if (isPlayingVoice) playing++;
                    }
                    source.m_HasAudioFrame = true;
                }
                catch (Exception e)
                {
                    Debug.LogException(e, source);
                }
            }

            // The frame's real time was counted as it started (AdvanceClock).
            SubmitFrame(playing, motionDelta, fixedStep: false);
        }

        // Listener units retain their connection order independently of hearing poses.
        static int CollectListenerFilters()
        {
            int count = 0, scriptOffset = 0;
            foreach (var listener in s_ListenerEffects)
            {
                int scripts = AudioFilters.ScriptCount(listener.m_GameObject);
                int local = AudioFilterChain.CollectListener(listener, scripts != 0, ref listener.m_FilterTable, scriptOffset);
                if (s_ListenerFilters == null || s_ListenerFilters.Length < count + local)
                    Array.Resize(ref s_ListenerFilters, Math.Max(4, Math.Max(count + local, (s_ListenerFilters?.Length ?? 0) * 2)));
                if (local > 0) Array.Copy(listener.m_FilterTable, 0, s_ListenerFilters, count, local);
                count += local;
                scriptOffset += scripts;
            }
            if (s_ListenerFilters != null) Array.Clear(s_ListenerFilters, count, s_ListenerFilters.Length - count);
            return count;
        }

        // A fixed sample reaches the backend at the fixed node. Dynamic listener state remains
        // at its last frame sample; this submission neither samples it nor advances mixer time.
        static void SubmitFrame(int playing, double motionDelta, bool fixedStep)
        {
            var frame = new AudioFramePacket
            {
                ListenerForward = Vector3.forward,
                ListenerUp = Vector3.up,
                ListenerVolume = ListenerVolume,
                Flags = (s_ListenerPaused ? AudioFrameFlags.Paused : 0)
                    | (Compat.AudioSurroundEffectsMeasured ? AudioFrameFlags.SurroundEffects : 0),
                ListenerMatrix = Matrix4x4.identity,
            };
            RemoveNulls(s_Listeners);
            if (Compat.AudioListenerChainMeasured) PrepareListenerConnections();
            int listeners = s_Listeners.Count;
            if (listeners > 0)
            {
                // The most recently enabled listener hears.
                var listener = s_Listeners[listeners - 1];
                var t = listener.transform;
                if (!fixedStep && !Compat.AudioSpatialStereoMeasured) listener.SampleMotion(fixedStep: false, motionDelta);
                var pose = Compat.AudioSpatialStereoMeasured ? s_HearingPose : AudioListenerPose.Of(listener);
                frame.ListenerPosition = pose.Position;
                frame.ListenerForward = pose.Forward;
                frame.ListenerUp = pose.Up;
                frame.ListenerVelocity = listener.m_Velocity;
                frame.ListenerMatrix = t.worldToLocalMatrix;
                if (Compat.MixerEffectTransitionsMeasured) frame.Flags |= AudioFrameFlags.EffectTransitions;
                if (Compat.AudioListenerChainMeasured) frame.Flags |= AudioFrameFlags.ListenerChain;
                frame.Flags |= AudioFrameFlags.HasListener;
                bool scripts = Compat.AudioListenerChainMeasured
                    ? AudioFilters.UpdateListeners(s_ListenerEffects)
                    : AudioFilters.Update(AudioFilters.ListenerKey, listener.m_GameObject);
                if (scripts) frame.Flags |= AudioFrameFlags.ListenerFilter;
                if (Compat.AudioListenerChainMeasured) frame.ListenerPlan = AudioFilters.ListenerPlan;
                frame.FilterCount = Compat.AudioListenerChainMeasured
                    ? CollectListenerFilters()
                    : AudioFilterChain.CollectListener(listener, scripts, ref s_ListenerFilters);
                s_WarnedNoListener = false;
            }
            else
            {
                AudioFilters.Update(AudioFilters.ListenerKey, null);
                if (playing > 0 && !s_WarnedNoListener)
                {
                    s_WarnedNoListener = true;
                    Debug.LogWarning("There are no audio listeners in the scene. Please ensure there is always one audio listener in the scene");
                }
            }
            if (listeners > 1 && listeners != s_WarnedListeners)
                Debug.LogWarning($"There are {listeners} audio listeners in the scene. Please ensure there is always exactly one audio listener in the scene.");
            s_WarnedListeners = Math.Max(1, listeners);

            RemoveNulls(s_Zones);
            if (s_Zones.Count > 0 || (Compat.AudioZoneStartupMeasured && s_InitializedZones.Count > 0))
            {
                frame.Zone.Kind = AudioFilterKind.Reverb;
                frame.Zone.Id = s_ZoneGeneration;
                if (Compat.AudioZoneStartupMeasured) frame.Flags |= AudioFrameFlags.ZoneStartup;
                AudioReverbZone.Blend(s_Zones, frame.ListenerPosition, frame.Zone.Reverb);
                if (Compat.AudioZoneStartupMeasured) ApplyZoneParameters(frame.Zone.Reverb);

            }
            else if (Compat.AudioZoneStartupMeasured && s_ZoneGeneration > 0)
            {
                // The absent-zone blend updates requests even while no return is connected.
                float* parameters = stackalloc float[14];
                AudioReverbZone.Blend(s_Zones, frame.ListenerPosition, parameters);
                ApplyZoneParameters(parameters);
            }
            fixed (AudioFilterDescriptor* filters = s_ListenerFilters)
            {
                if (frame.FilterCount > 0) frame.Filters = filters;
                s_Status = AudioBackend.Current.Frame(frame);
            }
            FlushPendingUnloads();
            AudioFilters.InstalledListenerPlan(frame.ListenerPlan, asyncDevice: s_Status.Device != 0);
            frame.Filters = null;
        }

        /// <summary>Prunes destroyed audio components and clears frame scratch caches across a
        /// domain reload so destroyed scene audio objects cannot retain an unloading collectible
        /// AssemblyLoadContext.</summary>
        internal static void ClearDomainState()
        {
            for (int i = s_Sources.Count - 1; i >= 0; i--)
            {
                var s = s_Sources[i];
                if (s is null || s.m_Destroyed)
                {
                    if (s is not null && s.m_TrackedFixedMode)
                    {
                        s.m_TrackedFixedMode = false;
                        s_FixedModeSources = Math.Max(0, s_FixedModeSources - 1);
                    }
                    s_Sources.RemoveAt(i);
                }
            }
            for (int i = s_Listeners.Count - 1; i >= 0; i--)
            {
                var l = s_Listeners[i];
                if (l is null || l.m_Destroyed)
                {
                    if (l is not null && l.m_TrackedFixedMode)
                    {
                        l.m_TrackedFixedMode = false;
                        s_FixedModeListeners = Math.Max(0, s_FixedModeListeners - 1);
                    }
                    s_Listeners.RemoveAt(i);
                }
            }
            for (var node = s_ListenerConnections.First; node != null; )
            {
                var next = node.Next;
                if (node.Value is null || node.Value.m_Destroyed)
                {
                    s_ListenerConnections.Remove(node);
                    s_ListenerConnectionsChanged = true;
                }
                node = next;
            }
            PrepareListenerConnections();
            for (int i = s_ListenerEffects.Count - 1; i >= 0; i--)
                if (s_ListenerEffects[i] is null || s_ListenerEffects[i].m_Destroyed)
                    s_ListenerEffects.RemoveAt(i);
            for (int i = s_Zones.Count - 1; i >= 0; i--)
                if (s_Zones[i] is null || s_Zones[i].m_Destroyed)
                    s_Zones.RemoveAt(i);
            for (int i = s_InitializedZones.Count - 1; i >= 0; i--)
                if (s_InitializedZones[i] is null || s_InitializedZones[i].m_Destroyed)
                    s_InitializedZones.RemoveAt(i);
            Array.Clear(s_Snapshot);
        }

        /// <summary>Forgets everything (tests).</summary>
        internal static void ResetForTests()
        {
            unchecked { s_ResetGeneration++; }
            s_HearingPose = AudioListenerPose.Identity;
            foreach (var source in s_Sources) if (source != null) source.m_TrackedFixedMode = false;
            foreach (var listener in s_Listeners) if (listener != null) listener.m_TrackedFixedMode = false;
            s_Sources.Clear();
            s_Listeners.Clear();
            s_FixedModeSources = 0;
            s_FixedModeListeners = 0;
            s_HasDynamicGlobalListenerSources = false;
            s_ListenerEffects.Clear();
            s_ListenerConnections.Clear();
            s_ListenerConnectionsChanged = false;
            s_Zones.Clear();
            ResetZoneInitialization();
            s_HearingPosition = Vector3.zero;
            s_HearingVelocity = Vector3.zero;
            s_Mixers.Clear();
            s_Groups.Clear();
            s_Loading.Clear();
            lock (s_PendingUnloads) s_PendingUnloads.Clear();
            s_DrainUnloads.Clear();
            s_Status = default;
            s_ListenerVolume = float.NaN;
            s_ListenerPaused = false;
            s_WarnedListeners = 1;
            s_WarnedNoListener = false;
            AudioFilterChain.ResetForTests();
            AudioFilters.ResetListenerPlansForTests();
            AudioClip.ResetStreamTokensForTests();
        }
    }

    /// <summary>
    /// <c>OnAudioFilterRead(float[] data, int channels)</c> of the scripts on a source's (or the
    /// listener's) GameObject. The mixer calls them on its own thread (the output device's), with
    /// interleaved stereo at the output rate; the lists are rebuilt on the main thread each frame.
    /// </summary>
    internal static unsafe class AudioFilters
    {
        internal const ulong ListenerKey = 0;

        static readonly ConcurrentDictionary<ulong, Action<float[], int>[]> s_Filters = new ConcurrentDictionary<ulong, Action<float[], int>[]>();
        static readonly ConcurrentDictionary<uint, Action<float[], int>[]> s_ListenerPlans = new();
        static readonly uint[] s_RetiringListenerPlans = new uint[32];
        static int s_RetiringPlanSlot;
        static Action<float[], int>[] s_ListenerPlanScripts;
        static uint s_ListenerPlanGeneration, s_InstalledListenerPlan;
        internal static uint ListenerPlan { get; private set; }

        static readonly ConcurrentDictionary<ulong, Action<float[], int>> s_GroupOutputs = new ConcurrentDictionary<ulong, Action<float[], int>>();

        internal static void ObserveGroup(AudioMixerGroup group, Action<float[], int> observer)
        {
            ulong handle = group.Handle;
            if (observer == null) s_GroupOutputs.TryRemove(handle, out _);
            else s_GroupOutputs[handle] = observer;
            group.m_ObserveOutput = observer != null;
            AudioSystem.PushGroup(group);
        }

        static readonly Dictionary<Type, MethodInfo> s_Methods = new Dictionary<Type, MethodInfo>();

        internal static void ClearDomainState(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            s_Methods.Clear();
            if (oldContext == null) return;
            foreach (var pair in s_Filters)
            {
                if (pair.Value == null) continue;
                foreach (var cb in pair.Value)
                {
                    if (GameDomain.BelongsTo(cb, oldContext))
                    {
                        s_Filters.TryRemove(pair.Key, out _);
                        break;
                    }
                }
            }
            foreach (var pair in s_ListenerPlans)
            {
                if (pair.Value == null) continue;
                foreach (var cb in pair.Value)
                {
                    if (GameDomain.BelongsTo(cb, oldContext))
                    {
                        s_ListenerPlans.TryRemove(pair.Key, out _);
                        break;
                    }
                }
            }
            if (s_InstalledListenerPlan != 0 && !s_ListenerPlans.ContainsKey(s_InstalledListenerPlan))
                s_InstalledListenerPlan = 0;
            if (s_ListenerPlanScripts != null)
            {
                foreach (var cb in s_ListenerPlanScripts)
                {
                    if (GameDomain.BelongsTo(cb, oldContext))
                    {
                        s_ListenerPlanScripts = null;
                        ListenerPlan = 0;
                        break;
                    }
                }
            }
            foreach (var pair in s_GroupOutputs)
            {
                if (GameDomain.BelongsTo(pair.Value, oldContext))
                    s_GroupOutputs.TryRemove(pair.Key, out _);
            }
        }
        static readonly ConcurrentDictionary<ulong, Dictionary<int, float[]>> s_RenderBuffers = new();
        internal static Func<int, float[]> AllocateRenderBuffer = length => new float[length];
        [ThreadStatic] static float[] t_Buffer;
        [ThreadStatic] static Dictionary<int, float[]> t_PreparedBuffers;

        static MethodInfo MethodOf(Type type)
        {
            if (s_Methods.TryGetValue(type, out var method)) return method;
            for (var t = type; t != null && t != typeof(MonoBehaviour); t = t.BaseType)
            {
                method = t.GetMethod("OnAudioFilterRead", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    null, new[] { typeof(float[]), typeof(int) }, null);
                if (method != null && method.ReturnType == typeof(void)) break;
                method = null;
            }
            s_Methods[type] = method;
            return method;
        }

        /// <summary>Whether <see cref="Update"/> collects this component's OnAudioFilterRead.</summary>
        internal static bool IsFilterScript(Component c) =>
            HasFilterScript(c) && ((MonoBehaviour)c).isActiveAndEnabled;

        internal static bool HasFilterScript(Component c) =>
            c is MonoBehaviour mb && !mb.m_Destroyed && MethodOf(mb.GetType()) != null;

        /// <summary>Rebuilds the filters of one key from its GameObject; true when there are some.</summary>
        static void AppendScripts(GameObject go, ref List<Action<float[], int>> list)
        {
            if (go != null)
            {
                foreach (var c in go.m_Components)
                {
                    if (!(c is MonoBehaviour mb) || mb.m_Destroyed || !mb.isActiveAndEnabled) continue;
                    var method = MethodOf(mb.GetType());
                    if (method == null) continue;
                    (list ??= new List<Action<float[], int>>()).Add((Action<float[], int>)Delegate.CreateDelegate(typeof(Action<float[], int>), mb, method));
                }
            }
        }

        internal static int ScriptCount(GameObject go)
        {
            int count = 0;
            foreach (var component in go.m_Components)
                if (IsFilterScript(component)) count++;
            return count;
        }

        internal static bool HasAnyActiveFilterScript(GameObject go)
        {
            if (go == null) return false;
            var components = go.m_Components;
            for (int i = 0; i < components.Count; i++)
            {
                if (components[i] is MonoBehaviour mb && !mb.m_Destroyed && mb.isActiveAndEnabled && MethodOf(mb.GetType()) != null)
                    return true;
            }
            return false;
        }

        internal static bool Update(ulong key, GameObject go)
        {
            if (s_Filters.IsEmpty)
            {
                if (!HasAnyActiveFilterScript(go)) return false;
            }
            else if (go != null && s_Filters.TryGetValue(key, out var current))
            {
                int index = 0;
                if (SameScripts(current, go, ref index) && index == current.Length)
                    return true;
            }
            else if (!HasAnyActiveFilterScript(go))
            {
                s_Filters.TryRemove(key, out _);
                return false;
            }
            List<Action<float[], int>> list = null;
            AppendScripts(go, ref list);
            return Publish(key, list);
        }

        static bool SameScripts(Action<float[], int>[] current, GameObject go, ref int index)
        {
            foreach (var component in go.m_Components)
            {
                if (!IsFilterScript(component)) continue;
                if (index == current.Length || !ReferenceEquals(current[index].Target, component)
                    || current[index].Method != MethodOf(component.GetType())) return false;
                index++;
            }
            return true;
        }

        internal static bool UpdateListeners(IReadOnlyList<AudioListener> listeners)
        {
            bool same = s_Filters.TryGetValue(ListenerKey, out var scripts);
            int index = 0;
            if (same)
            {
                for (int i = 0; i < listeners.Count && same; i++)
                    same = SameScripts(scripts, listeners[i].m_GameObject, ref index);
                same &= index == scripts.Length;
            }
            else
            {
                bool any = false;
                for (int i = 0; i < listeners.Count; i++)
                {
                    if (HasAnyActiveFilterScript(listeners[i].m_GameObject))
                    {
                        any = true;
                        break;
                    }
                }
                if (!any) same = true;
            }
            if (!same)
            {
                List<Action<float[], int>> list = null;
                for (int i = 0; i < listeners.Count; i++) AppendScripts(listeners[i].m_GameObject, ref list);
                scripts = Publish(ListenerKey, list) ? s_Filters[ListenerKey] : null;
            }
            if (!ReferenceEquals(scripts, s_ListenerPlanScripts))
            {
                s_ListenerPlanScripts = scripts;
                ListenerPlan = 0;
                if (scripts != null)
                {
                    unchecked { s_ListenerPlanGeneration++; }
                    if (s_ListenerPlanGeneration == 0) s_ListenerPlanGeneration++;
                    ListenerPlan = s_ListenerPlanGeneration;
                    s_ListenerPlans[ListenerPlan] = scripts;
                }
            }
            return scripts != null;
        }

        // With a synchronous virtual device, Frame() has already installed `plan`, so `previous`
        // can retire immediately. With a real-time device, Frame() enqueues lock-free, so retain
        // replaced plans across several frames so an in-flight audio block never misses its plan.
        internal static void InstalledListenerPlan(uint plan, bool asyncDevice = false)
        {
            uint previous = s_InstalledListenerPlan;
            s_InstalledListenerPlan = plan;
            uint toRetire = previous != 0 && previous != plan ? previous : 0;
            if (!asyncDevice)
            {
                if (toRetire != 0) s_ListenerPlans.TryRemove(toRetire, out _);
                for (int i = 0; i < s_RetiringListenerPlans.Length; i++)
                {
                    uint retained = s_RetiringListenerPlans[i];
                    if (retained != 0)
                    {
                        s_RetiringListenerPlans[i] = 0;
                        if (retained != plan) s_ListenerPlans.TryRemove(retained, out _);
                    }
                }
                s_RetiringPlanSlot = 0;
            }
            else
            {
                uint evicted = s_RetiringListenerPlans[s_RetiringPlanSlot];
                s_RetiringListenerPlans[s_RetiringPlanSlot] = toRetire;
                s_RetiringPlanSlot = (s_RetiringPlanSlot + 1) % s_RetiringListenerPlans.Length;
                if (evicted != 0 && evicted != plan && evicted != s_InstalledListenerPlan)
                    s_ListenerPlans.TryRemove(evicted, out _);
            }
            if (plan == 0)
            {
                ListenerPlan = 0;
                s_ListenerPlanScripts = null;
            }
        }

        internal static void ResetListenerPlansForTests()
        {
            s_Filters.TryRemove(ListenerKey, out _);
            s_ListenerPlans.Clear();
            Array.Clear(s_RetiringListenerPlans, 0, s_RetiringListenerPlans.Length);
            s_RetiringPlanSlot = 0;
            s_ListenerPlanScripts = null;
            ListenerPlan = s_InstalledListenerPlan = 0;
        }

        /// <summary>Drops the scripts of a voice that is gone (a VideoPlayer track's).</summary>
        internal static void Forget(ulong key) => s_Filters.TryRemove(key, out _);

        static bool Publish(ulong key, List<Action<float[], int>> list)
        {
            if (list == null)
            {
                s_Filters.TryRemove(key, out _);
                return false;
            }
            // Keep the same delegates when nothing changed (no allocation for the audio thread).
            if (s_Filters.TryGetValue(key, out var current) && Same(current, list)) return true;
            s_Filters[key] = list.ToArray();
            return true;
        }

        static bool Same(Action<float[], int>[] current, List<Action<float[], int>> list)
        {
            if (current.Length != list.Count) return false;
            for (int i = 0; i < current.Length; i++)
                if (current[i].Target != list[i].Target || current[i].Method != list[i].Method) return false;
            return true;
        }

        static float[] Buffer(int length)
        {
            if (t_PreparedBuffers != null)
            {
                if (t_PreparedBuffers.TryGetValue(length, out var prepared)) return prepared;
                throw new InvalidOperationException("Audio render callback buffer was not prepared");
            }
            var buffer = t_Buffer;
            if (buffer == null || buffer.Length != length) t_Buffer = buffer = new float[length];
            return buffer;
        }

        /// <summary>The mixer's calls into managed code.</summary>
        [UnmanagedCallersOnly]
        internal static void Invoke(int kind, ulong handle, float* data, int frames, int channels, long arg)
        {
            if (kind == AudioCallbackKind.StreamVoiceCompleted)
            {
                try { AudioClip.ReleaseStreamBufferForToken((int)arg); }
                catch (Exception e) { Debug.LogException(e); }
                return;
            }
            bool was = MainThreadCheck.t_InAudioCallback;
            MainThreadCheck.t_InAudioCallback = true;
            try
            {
                Dispatch(kind, handle, data, frames, channels, arg);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
            finally
            {
                MainThreadCheck.t_InAudioCallback = was;
            }
        }

        internal static void Dispatch(int kind, ulong handle, float* data, int frames, int channels, long arg)
        {
            int count = frames * channels;
            switch (kind)
            {
                case AudioCallbackKind.PrepareRenderBuffer:
                {
                    if (!s_RenderBuffers.TryGetValue(handle, out var buffers))
                        s_RenderBuffers[handle] = buffers = new Dictionary<int, float[]>();
                    if (!buffers.ContainsKey(count)) buffers.Add(count, AllocateRenderBuffer(count)
                        ?? throw new InvalidOperationException("Audio callback buffer allocation returned null"));
                    if (data != null) *data = 1;
                    break;
                }
                case AudioCallbackKind.RenderBufferScope:
                    t_PreparedBuffers = arg != 0 ? s_RenderBuffers[handle] : null;
                    break;
                case AudioCallbackKind.ReleaseRenderBuffers:
                    s_RenderBuffers.TryRemove(handle, out _);
                    break;
                case AudioCallbackKind.SourceFilter:
                case AudioCallbackKind.ListenerFilter:
                {
                    var key = kind == AudioCallbackKind.ListenerFilter ? ListenerKey : handle;
                    Action<float[], int>[] filters;
                    bool found = kind == AudioCallbackKind.ListenerFilter && handle != 0
                        ? s_ListenerPlans.TryGetValue((uint)handle, out filters)
                        : s_Filters.TryGetValue(key, out filters);
                    if (!found || count <= 0) return;
                    var buffer = Buffer(count);
                    new Span<float>(data, count).CopyTo(buffer);
                    int first = kind == AudioCallbackKind.ListenerFilter && arg != 0 ? (int)(uint)arg - 1 : 0;
                    int end = kind == AudioCallbackKind.ListenerFilter && arg != 0 ? Math.Min(filters.Length, (int)(arg >> 32)) : filters.Length;
                    for (int i = first; i < end; i++)
                    {
                        var filter = filters[i];
                        try { filter(buffer, channels); }
                        catch (Exception e) { Debug.LogException(e, filter.Target as UnityEngine.Object); }
                    }
                    buffer.AsSpan().CopyTo(new Span<float>(data, count));
                    break;
                }
                case AudioCallbackKind.GroupOutput:
                {
                    if (count <= 0 || !s_GroupOutputs.TryGetValue(handle, out var observer)) return;
                    var buffer = Buffer(count);
                    new Span<float>(data, count).CopyTo(buffer);
                    observer(buffer, channels); // Observers cannot modify the production group buffer.
                    break;
                }
                case AudioCallbackKind.PcmRead:
                {
                    var clip = AudioClip.WithCallbacks(handle);
                    if (clip == null || count <= 0) return;
                    var buffer = Buffer(count);
                    Array.Clear(buffer, 0, buffer.Length);
                    clip.InvokePCMReader(buffer);
                    buffer.AsSpan().CopyTo(new Span<float>(data, count));
                    break;
                }
                case AudioCallbackKind.PcmSetPosition:
                    AudioClip.WithCallbacks(handle)?.InvokePCMSetPosition((int)arg);
                    break;
                case AudioCallbackKind.StreamVoiceCompleted:
                    AudioClip.ReleaseStreamBufferForToken((int)arg);
                    break;
            }
        }
    }
}
