#pragma warning disable CS0612 // the obsolete shell shape types still appear in data
using System;
using Unbound.Runtime;
using R = Unbound.Runtime.ParticleRandom;

namespace UnityEngine
{
    // Spaces: a particle lives in its system's simulation space. "Emitter space" is the system
    // transform's frame with the scale its scaling mode selects (hierarchy: lossy scale, local:
    // local scale, shape: none). Local simulation keeps particles in emitter space; world
    // simulation keeps them in world space; custom keeps them in the custom transform's space.
    public sealed partial class ParticleSystem
    {
        /// <summary>The world gravity a gravity source names: Physics.gravity or Physics2D.gravity
        /// (z = 0), so the project's DynamicsManager / Physics2DSettings and runtime changes, which
        /// a running system uses from its next step (measured).</summary>
        internal static Vector3 SourceGravity(ParticleSystemGravitySource source) =>
            source == ParticleSystemGravitySource.Physics2D ? (Vector3)Physics2D.gravity : Physics.gravity;

        Vector3 m_LastPosition;
        bool m_HasLastPosition;
        /// <summary>Where the emitter was when the current frame (or Simulate call) began.</summary>
        Vector3 m_FrameStartPosition;
        /// <summary>The part of the frame's emitter movement the current step covers, and its length:
        /// a particle is emitted where the emitter was at its birth (measured).</summary>
        float m_StepFrom, m_StepTo = 1f, m_StepDt;
        /// <summary>Errors already logged for the current step (Unity logs once per update pass).</summary>
        bool m_LoggedNewbornError;
        /// <summary>The emitter's world velocity (from its movement, or the custom value).</summary>
        internal Vector3 m_EmitterVelocity;
        /// <summary>The emitter's world movement of the current frame, spread over its steps.</summary>
        float m_FrameDistance;
        /// <summary>What the particles of the current step share (spaces, gravity, ...).</summary>
        StepContext m_Context;
        bool m_HasContext;
        /// <summary>The length of the last step.</summary>
        internal float m_LastStepDt;
        /// <summary>The custom data module's runs: the serial of the last one, and whether it was
        /// a run for particles being started rather than a step's update. Each run evaluates the
        /// color streams of every live particle and the vectors of the particles it is for, each
        /// at the age it has before it is integrated (<see cref="Particle.m_CustomAge"/>). A
        /// step's update runs over all particles before it ages them; a start run (a step's
        /// births, an Emit call, a sub-emitter emission) runs before the started particles are
        /// integrated, and again before each catch-up step, once the other particles have aged
        /// (6000.0.71f1, tests/projects/particles custom_data and custom_data_runs/*).</summary>
        internal uint m_CustomRun;
        internal bool m_CustomStartRun;
        /// <summary>Whether a step's emission is running, and whether it has started particles:
        /// a step starts all its births in one run, whichever way they are emitted; each Emit call
        /// and each sub-emitter emission outside the system's own step is a run of its own.</summary>
        bool m_InStepEmission, m_StepStartRunBegun;

        /// <summary>A custom data module run for the particles being started.</summary>
        void BeginCustomStartRun()
        {
            if (m_InStepEmission)
            {
                if (m_StepStartRunBegun) return;
                m_StepStartRunBegun = true;
            }
            m_CustomStartRun = true;
            m_CustomRun++;
        }

        // Birth newborns finish their own remaining Simulate call time when emitted,
        // after the child's existing particles have advanced.
        bool m_SimulatingBirths;
        /// <summary>Inside a prewarm (see Prewarm): sub-emitter children are bounded by the call
        /// time left and not aged by it.</summary>
        bool m_Prewarming;
        /// <summary>This sub-emitter's longest start lifetime, taken when a prewarm of the system
        /// emitting into it starts (see SubEmitterLifetimeSpan).</summary>
        float m_PrewarmLifetime;
        bool m_BirthDelayClock;
        float m_BirthCallRemaining;
        /// <summary>Playing only because the update of the system it is a sub-emitter of started
        /// it this frame (see <see cref="StartWithParent"/>); cleared at the end of the frame.</summary>
        internal bool m_StartedByParent;
        /// <summary>Birth emissions of one parent particle's step that share an initialization
        /// batch (reused, so emitting allocates nothing).</summary>
        readonly System.Collections.Generic.List<BirthEmission> m_BirthBatch = new System.Collections.Generic.List<BirthEmission>();

        /// <summary>The frame's update; whether it advanced the system. <paramref name="catchUp"/>
        /// is PauseAndCatchup's missed time, simulated with the frame's own time as one advance
        /// (split by Time.maximumParticleDeltaTime) inside the frame's collision and trigger
        /// collection (see CullingFrameUpdate).</summary>
        internal bool FrameUpdate(float catchUp = 0f)
        {
            if (m_IsPaused) return false;
            if (!m_IsPlaying && m_Count == 0 && !HasAliveTrails) return false;
            float raw = m_Main.useUnscaledTime ? Time.unscaledDeltaTime : Time.deltaTime;
            if (m_BatchTracked) m_BatchTracked = false;
            else TrackEmitter(raw);
            if (WaitsForSubEmitterParent()) return false;
            float dt = raw * m_Main.simulationSpeed;
            if (dt <= 0f) return false;
            m_CollisionEvents.Clear();
            ClearTriggerEvents();
            RefreshParticleStorage();
            m_Rays = Compat.ParticleCollisionVoxelCacheMeasured
                ? (m_AssignedRays > 0 ? (m_AssignedRays + 3) & ~3 : 0)
                : m_AssignedRays;
            m_CollectTriggers = true;
            BeginDistanceBatch();
            try
            {
                Advance(catchUp + dt, m_FrameDistance, true);
                FlushDistanceBatch();
            }
            finally
            {
                m_CollectDistanceBatch = false;
                m_CollectTriggers = false;
            }
            return true;
        }

        /// <summary>A sub-emitter starts playing, without emitting, in each update of the playing
        /// system it belongs to (any sub-emitter type, also before it has particles; its time runs
        /// from that update), and stops again, silently and keeping its time, at the end of a frame
        /// that leaves it empty (6000.0.71f1, tests/projects/particlerender birthstart/*: isPlaying
        /// after the update, whatever the update order; tests/projects/subemitters played/*: not
        /// playing in the next frame's Update; particlerender subcull/pause_*: not playing once its
        /// culled parent no longer updates). A parent paused, culled or whose time does not move
        /// does not start it. Unmeasured, Unbound's choices: a parent whose Sub Emitters module is
        /// disabled does not start it; one that is not playing does not either, unless its own
        /// parent starts it this frame (<see cref="StartsSubEmitters"/>).</summary>
        internal void StartWithParent(ParticleSystem parent)
        {
            if (m_IsPlaying || m_IsPaused || !Compat.ParticleSubEmitterStartMeasured || !parent.StartsSubEmitters(0)) return;
            if (!parent.Drives(this)) return;
            m_IsPlaying = true;
            m_StopEmitting = true;
            m_StartedByParent = true;
            ParticleSystemManager.NoteStartedByParent(this);
        }

        /// <summary>Whether this system's update this frame starts its sub-emitters: it plays (or,
        /// as a sub-emitter itself, its own parent starts it this frame, so a chain starts
        /// whatever the update order: Unbound's choice, unmeasured), is not paused, has an enabled
        /// Sub Emitters module and its time moves.</summary>
        bool StartsSubEmitters(int depth)
        {
            if (!m_Registered || m_IsPaused || !m_SubEmitters.enabled) return false;
            float raw = m_Main.useUnscaledTime ? Time.unscaledDeltaTime : Time.deltaTime;
            if (!(raw * m_Main.simulationSpeed > 0f) || !SimulatesThisFrame(depth)) return false;
            if (m_IsPlaying) return true;
            var parent = m_SubEmitterParent;
            return depth < MaxSubEmitterChain && parent != null && !parent.m_Destroyed && parent != this
                && parent.Drives(this) && parent.StartsSubEmitters(depth + 1);
        }

        /// <summary>How far up a chain of sub-emitters the start looks (a guard against cycles).</summary>
        const int MaxSubEmitterChain = 8;

        /// <summary>Whether this system's frame update simulates (is not culled) this frame: a
        /// sub-emitter while the system emitting into it simulates or its own renderer is seen,
        /// whatever its own culling mode (6000.0.71f1, tests/projects/particlerender subcull/*;
        /// followed up a chain of sub-emitters: unmeasured).</summary>
        internal bool SimulatesThisFrame(int depth = 0)
        {
            var parent = m_SubEmitterParent;
            if (parent == null || parent.m_Destroyed || parent.m_GameObject == null || parent == this || depth >= MaxSubEmitterChain)
                return Culling(m_Main.cullingMode) != CullingState.Culled;
            return parent.SimulatesThisFrame(depth + 1) || CullingRenderer is ParticleSystemRenderer own && own.enabled && own.isVisible;
        }

        bool Drives(ParticleSystem child)
        {
            foreach (var e in m_SubEmitters.emitters)
                if (e.system == child) return true;
            return false;
        }

        /// <summary>A sub-emitter that is not playing itself moves its particles only while the system
        /// emitting into it plays or has particles. Measured in 6000.0.71f1 (subemitters probe,
        /// played/stopped): particles that TriggerSubEmitter emits from OnParticleSystemStopped stay
        /// where they are, at their full lifetime, until the parent plays again, and then move on
        /// with it. A paused parent and the frame its last particle dies in are unmeasured.</summary>
        bool WaitsForSubEmitterParent()
        {
            var parent = m_SubEmitterParent;
            if (m_IsPlaying || parent == null || parent.m_Destroyed || parent.m_GameObject == null) return false;
            if (parent.m_IsPaused || !parent.m_IsPlaying && parent.m_Count == 0) return true;
            // Updated with its parent, it plays its particles from now on without emitting more
            // (played/update: TriggerSubEmitter in Update, isPlaying true from the next frame).
            m_IsPlaying = true;
            m_StopEmitting = true;
            return false;
        }

        bool HasSubEmitterSystems()
        {
            if (!m_SubEmitters.enabled) return false;
            foreach (var e in m_SubEmitters.emitters)
                if (e.system != null && e.system != this) return true;
            return false;
        }

        /// <summary>Whether a sub-emitter of this system still has particles (or waits for its own).</summary>
        internal bool SubEmittersHaveParticles()
        {
            foreach (var e in m_SubEmitters.emitters)
            {
                var child = e.system;
                if (child == null || child == this || child.m_Destroyed) continue;
                if (child.m_Count > 0 || child.m_StopPending) return true;
            }
            return false;
        }

        void TrackEmitter(float dt)
        {
            if (m_GameObject == null) return;
            var position = m_GameObject.m_Transform.position;
            if (!m_HasLastPosition)
            {
                m_LastPosition = position;
                m_HasLastPosition = true;
            }
            var delta = position - m_LastPosition;
            m_FrameStartPosition = m_LastPosition;
            m_LastPosition = position;
            m_FrameDistance = delta.magnitude;
            if (m_Main.emitterVelocityMode == ParticleSystemEmitterVelocityMode.Custom)
            {
                // The emitter counts as moving with the custom velocity over the frame, whatever
                // its transform did: newborns sit back along it from the current position and
                // emission over distance counts its distance (6000.0.71f1,
                // tests/projects/particlerandom inherit/*, moving/*).
                m_EmitterVelocity = m_Main.customEmitterVelocity;
                m_FrameStartPosition = position - m_EmitterVelocity * dt;
                m_FrameDistance = m_EmitterVelocity.magnitude * dt;
            }
            else if (dt > 0f)
                m_EmitterVelocity = delta / dt;
        }

        /// <summary>Advances by <paramref name="dt"/> (simulation speed applied) in equal steps no
        /// longer than Time.maximumParticleDeltaTime: Unity splits 0.05 s into two 0.025 s steps at the
        /// default 0.03 (measured: the system's time accumulates exactly those steps).</summary>
        /// <param name="carry">Whether the time earlier calls left unstepped (<see cref="m_StepRemainder"/>)
        /// joins this advance, and its own residual is kept for the next: not inside a fixed-step
        /// Simulate, which keeps that remainder itself.</param>
        internal void Advance(float dt, float distance, bool stopWhenPaused, float from = 0f, float to = 1f, bool carry = true,
            bool longSteps = false)
        {
            float max = Time.maximumParticleDeltaTime;
            int steps = max > 0f ? (int)Math.Ceiling(dt / max) : 1;
            steps = Math.Clamp(steps, 1, 100000);
            float step = dt / steps;
            float share = distance / steps;
            float remaining = carry ? dt + m_StepRemainder : dt;
            m_CallStartTime = m_Time;
            float previous = step, elapsed = 0f;
            // Long steps take fewer iterations than equal ones, except where the duration caps them
            // below the equal step (a huge span): then as many as they need.
            int guard = longSteps ? (int)Math.Min(int.MaxValue - 1, 100000.0 + Math.Ceiling(dt / Math.Max(Mathf.Min(m_Main.duration, 0.2f), 1e-4f))) : 100000;
            bool tookLong = false;
            try
            {
                for (int i = 0; remaining > 1e-6f && i < guard; i++)
                {
                    // The Native acceleration controls match subtraction of the remaining
                    // call time, with residuals at or below one microsecond left unstepped.
                    float used = Mathf.Min(step, remaining);
                    if (longSteps)
                    {
                        float stepped = LongStep(remaining, used, previous);
                        tookLong |= stepped != used;
                        used = stepped;
                    }
                    previous = used;
                    if (tookLong)
                    {
                        // Once a long step is taken the steps no longer count equal parts.
                        m_StepFrom = from + (to - from) * Mathf.Min(elapsed / dt, 1f);
                        m_StepTo = from + (to - from) * Mathf.Min((elapsed + used) / dt, 1f);
                        share = elapsed < dt ? distance * (Mathf.Min(used, dt - elapsed) / dt) : 0f;
                    }
                    else
                    {
                        m_StepFrom = from + (to - from) * Mathf.Min((float)i / steps, 1f);
                        m_StepTo = from + (to - from) * Mathf.Min((float)(i + 1) / steps, 1f);
                    }
                    elapsed += used;
                    m_StepDt = used;
                    Step(used, tookLong || i < steps ? share : 0f);
                    if (m_SimulatingBirths || m_Prewarming) m_BirthCallRemaining -= used;
                    remaining -= used;
                    if (stopWhenPaused && (m_IsPaused || !m_Registered)) break;
                }
                // Only the residual that ends the advance carries over (not the rest of an
                // advance a pause cut short).
                if (carry) m_StepRemainder = remaining > 0f && remaining <= 1e-6f ? remaining : 0f;
            }
            finally
            {
                m_StepFrom = 0f;
                m_StepTo = 1f;
                m_StepDt = 0f;
            }
        }

        /// <summary>A step of a prewarm (Simulate calls keep their equal steps, catchup/*; frame
        /// updates longer than 5 s, such as a culled system catching up, keep them too, unmeasured):
        /// while more than 10 s of the call are left the step is the previous one if longer than 1 s,
        /// else the duration up to 1 s; while more than 5 s are left, the previous one if longer than
        /// 0.2 s, else the duration up to 0.2 s; then the equal step (matches the Unity 6000.0.71f1
        /// Editor's prewarm, tests/projects/particlerender prewarm/birth_child6, birth_child8,
        /// birth_child12: spans of 6.7, 8.7 and 12.7 s).</summary>
        float LongStep(float remaining, float equal, float previous)
        {
            if (remaining > 10f) return previous > 1f ? previous : Mathf.Min(Mathf.Max(m_Main.duration, 0.0001f), 1f);
            if (remaining > 5f) return previous > 0.2f ? previous : Mathf.Min(Mathf.Max(m_Main.duration, 0.0001f), 0.2f);
            return equal;
        }

        /// <summary>The playback time where the current advance started: only an advance that starts
        /// at zero counts a start delay down.</summary>
        float m_CallStartTime;

        /// <summary>The emitter's world position a particle that has lived <paramref name="age"/>
        /// seconds of the current step was born at.</summary>
        Vector3 EmitterPositionAt(float age)
        {
            var position = m_GameObject.m_Transform.position;
            if (m_StepDt <= 0f || !m_HasLastPosition) return position;
            float f = Mathf.Clamp01(m_StepTo - (m_StepTo - m_StepFrom) * (age / m_StepDt));
            return Vector3.LerpUnclamped(m_FrameStartPosition, position, f);
        }

        /// <summary>One simulation step: existing particles age and move (those whose remaining
        /// lifetime drops below zero die), then the step's new particles are emitted, each advanced by
        /// the part of the step it has lived.</summary>
        /// <summary>Counts every system's steps: per-field checks are made once a step.</summary>
        internal static int s_StepSerial;

        internal void Step(float dt, float distance)
        {
            s_StepSerial++;
            BumpParticleStateVersion();
            if (m_Trails.enabled || HasAliveTrails)
                m_TrailTime = Compat.ParticleTrailsAndBakeMeasured ? m_TrailTime + dt : (float)((float)m_TrailTime + dt);
            m_LastStepDt = dt;
            m_CustomStartRun = false;
            m_CustomRun++;
            if (m_BatchPreStepped)
            {
                m_BatchPreStepped = false;
            }
            else
            {
                // Newborns sample the current scroll but only existing particles advance it.
                if (m_Noise.enabled && m_Count > 0)
                    m_NoiseScroll += m_Noise.scrollSpeed.Evaluate(StepEndNt(dt), 1f) * dt;
                m_Context = MakeContext(dt);
            }
            m_HasContext = true;
            m_LoggedNewbornError = false;
            m_LoggedUpdateError = false;
            try
            {
                UpdateParticles(dt);
                // A stopped system (one that played, then stopped or ran out of particles) keeps
                // its clock running without emitting (6000.0.71f1, tests/projects/subemitters
                // death/*/parent: Simulate after the emitted particles died). In played frames,
                // where a stopped system still updates for its trails or particles a script set,
                // the clock runs too (Unbound's choice, unmeasured).
                if ((m_IsPlaying || m_StopEmitting) && !m_BirthDelayClock)
                {
                    m_InStepEmission = true;
                    m_StepStartRunBegun = false;
                    try { AdvanceEmission(dt, distance); }
                    finally { m_InStepEmission = false; }
                }
                else if (m_HasDistWindow)
                    m_DistAfterDt += dt;
                if (m_TrailList.Count > 0 || (Compat.ParticleTrailsAndBakeMeasured && m_Trails.enabled && m_Trails.mode == ParticleSystemTrailMode.PerParticle && m_Count > 0))
                    UpdateTrails();
            }
            finally { m_HasContext = false; }
            m_SteppedOnce = true;
            // A sub-emitter its parent started this frame stays playing until the frame ends.
            if (!(m_CollectDistanceBatch && m_HasDistWindow))
                FinishStoppedIfEmpty();
        }

        void FinishStoppedIfEmpty()
        {
            if (m_IsPlaying && m_StopEmitting && m_Count == 0 && !m_StartedByParent)
            {
                // Stopped, not reset: its clock runs on (see above) and a non-restarting Simulate
                // advances it rather than starting a new playback.
                m_IsPlaying = false;
                // In the frame's update a system with sub-emitters reports itself stopped only once
                // their particles are gone too (6000.0.71f1 subemitters played/finish: isPlaying
                // false at once, IsAlive true, OnParticleSystemStopped in the frame the Death
                // children's last particles die). Simulate keeps the immediate stop (unmeasured).
                if (ParticleSystemManager.Updating && HasSubEmitterSystems()) m_StopPending = true;
                else OnStopped();
            }
        }

        // ------------------------------------------------------------------ spaces

        internal Vector3 EmitterScale()
        {
            var t = m_GameObject.m_Transform;
            switch (m_Main.scalingMode)
            {
                case ParticleSystemScalingMode.Hierarchy: return t.lossyScale;
                case ParticleSystemScalingMode.Local: return t.localScale;
                default: return Vector3.one;
            }
        }

        /// <summary>Emitter space to world. With Hierarchy scaling it is the transform's whole
        /// matrix, which keeps the skew of a rotated system under a non-uniformly scaled parent
        /// (the lossy scale cannot): 6000.0.71f1, tests/projects/particlerender
        /// meshscale/Hierarchy/Local/*/front/transform.</summary>
        internal Matrix4x4 EmitterMatrix()
        {
            var t = m_GameObject.m_Transform;
            if (m_Main.scalingMode == ParticleSystemScalingMode.Hierarchy) return t.localToWorldMatrix;
            return Matrix4x4.TRS(t.position, t.rotation, EmitterScale());
        }

        /// <summary><see cref="EmitterMatrix"/> moved to <paramref name="position"/> (where the
        /// emitter was when a particle was born).</summary>
        Matrix4x4 EmitterMatrixAt(Vector3 position) => Moved(EmitterMatrix(), position);

        static Matrix4x4 Moved(Matrix4x4 m, Vector3 position)
        {
            m.m03 = position.x; m.m13 = position.y; m.m23 = position.z;
            return m;
        }

        /// <summary>Simulation space to world.</summary>
        internal Matrix4x4 SimulationToWorld()
        {
            switch (m_Main.simulationSpace)
            {
                case ParticleSystemSimulationSpace.World:
                    return Matrix4x4.identity;
                case ParticleSystemSimulationSpace.Custom when m_Main.customSimulationSpace != null:
                    return m_Main.customSimulationSpace.localToWorldMatrix;
                default:
                    return EmitterMatrix();
            }
        }

        /// <summary>The rotation from world to simulation space (directions only).</summary>
        Quaternion WorldToSimulationRotation()
        {
            switch (m_Main.simulationSpace)
            {
                case ParticleSystemSimulationSpace.World:
                    return Quaternion.identity;
                case ParticleSystemSimulationSpace.Custom when m_Main.customSimulationSpace != null:
                    return Quaternion.Inverse(m_Main.customSimulationSpace.rotation);
                default:
                    return Quaternion.Inverse(m_GameObject.m_Transform.rotation);
            }
        }

        /// <summary>A module vector given in `space` (local or world) expressed in simulation space.</summary>
        Vector3 ModuleToSimulation(Vector3 v, ParticleSystemSimulationSpace space, Quaternion worldToSim)
        {
            bool simWorld = m_Main.simulationSpace == ParticleSystemSimulationSpace.World;
            if (space == ParticleSystemSimulationSpace.World)
                return simWorld ? v : worldToSim * v;
            // Local module space: the emitter's axes.
            return simWorld ? m_GameObject.m_Transform.rotation * v : (m_Main.simulationSpace == ParticleSystemSimulationSpace.Local ? v : worldToSim * (m_GameObject.m_Transform.rotation * v));
        }

        // ------------------------------------------------------------------ emission over time

        /// <summary>Advances the playback time by a step and emits what falls in it. The time wraps at
        /// the duration when looping; otherwise emission ends there. Sub-emitters' time runs without
        /// emitting (their parent emits for them).</summary>
        void AdvanceEmission(float dt, float distance)
        {
            m_EmissionRequests.Clear();
            try { AdvanceEmissionStep(dt, distance); }
            finally
            {
                m_CollectRateBatch = false;
                FlushRateBatch();
            }
        }

        void AdvanceEmissionStep(float dt, float distance)
        {
            // The span the step's rate births spread their ages over.
            float stepFullDt = dt, delayUsed = 0f;
            float ageSpan = dt;
            if (m_DelayRemaining > 0f)
            {
                float d = Mathf.Min(dt, m_DelayRemaining);
                delayUsed = d;
                distance *= dt > 0f ? (dt - d) / dt : 0f;
                if (!m_StopEmitting && m_CallStartTime == 0f)
                {
                    // An emitting system whose advance starts at playback time zero counts its
                    // start delay down; the step that ends it emits over the rest.
                    m_DelayRemaining -= d;
                    m_TotalTime += d;
                    ageSpan = dt - d;
                }
                // Otherwise (stopped, or resumed at a later time with delay left) the delay stays:
                // a step no longer than it leaves the clock where it is (no burst, module curves
                // unchanged), a longer one advances it by the excess, and births spread over the
                // whole step (6000.0.71f1, tests/projects/particlegravity delay/*,
                // particleemission stoppedSimulate/*/*/0.25, stoppedLongStep/*, mixedRemainder/*/true).
                dt -= d;
                if (dt <= 0f)
                {
                    if (m_HasDistWindow) m_DistAfterDt += stepFullDt;
                    return;
                }
            }
            float stepStartFrac = m_StepFrom + (m_StepTo - m_StepFrom) * (stepFullDt > 0f ? delayUsed / stepFullDt : 0f);
            float duration = Mathf.Max(m_Main.duration, 0.0001f);
            // The time keeps running after Stop (measured); only emission ends.
            bool emit = m_SubEmitterParent == null && !m_StopEmitting && m_Emission.enabled;
            // A burst cycle whose time passes while the system does not emit (stopped, or its
            // emission module off) does not fire when emission resumes later in that loop
            // (6000.0.71f1, tests/projects/particleemission stoppedSimulate/6/3, disabledBurst/*).
            // A sub-emitter's bursts belong to its parent's events instead.
            bool passBursts = !emit && m_SubEmitterParent == null;
            // One time-rate draw per step, shared across the loop boundary's segments.
            float rateRandom = emit ? NextEmissionValue() : 0f;
            float step = dt;
            float t0 = m_Time;
            float t1 = t0 + dt;
            m_TotalTime += dt;
            m_RateBatchStartLoop = m_Loop;
            m_UseRateBatch = StartsInBatches;
            bool planned = emit && (m_UseRateBatch ? PlanRate(t0, dt, duration, rateRandom) : PlanConstantRate(t0, dt, duration));
            if (planned) m_StepRateDt = ageSpan;
            m_CollectRateBatch = m_UseRateBatch && m_StepRateBirths > 0;
            // The step's loop ends carry the emission phase as far as the rate plan crossed them
            // (RateSpan: the loops a long step passes over carry none).
            int carries = planned && m_UseRateBatch ? m_StepPlanWraps : int.MaxValue;
            int guard = 0;
            var segment = BurstSegment.Within;
            m_StepBursts.Clear();
            m_StepBurstAge = float.PositiveInfinity;
            float segStartFrac = stepStartFrac;
            while (t1 >= duration && guard++ < 10000)
            {
                if (!m_Main.loop)
                {
                    if (emit)
                    {
                        EmitRate(t0, duration, false, 0f, duration, rateRandom);
                        CollectBursts(t0, duration, step, segment, duration);
                        EmitStepBursts(duration);
                        float segDt = Mathf.Max(0f, duration - t0);
                        float segDist = step > 0f ? distance * (segDt / step) : 0f;
                        if (m_UseRateBatch)
                        {
                            float segEndFrac = segStartFrac + (m_StepTo - stepStartFrac) * (step > 0f ? segDt / step : 1f);
                            RecordDistanceSegment(segDt, segDist, segStartFrac, segEndFrac, duration);
                            if (m_HasDistWindow) m_DistAfterDt += Mathf.Max(0f, t1 - duration);
                        }
                        else EmitOverDistance(t0, duration, 0f, step, segDist);
                    }
                    else if (m_HasDistWindow) m_DistAfterDt += step;
                    if (planned) m_RateAccumulator = m_StepRateRemainder;
                    m_Time = duration;
                    m_StopEmitting = true;
                    return;
                }
                float rest = t1 - duration;
                if (emit)
                {
                    EmitRate(t0, duration, false, rest, duration, rateRandom);
                    CollectBursts(t0, duration, step, BurstSegment.BeforeWrap, duration);
                    float segDt = Mathf.Max(0f, duration - t0);
                    float segDist = step > 0f ? distance * (segDt / step) : 0f;
                    if (m_UseRateBatch)
                    {
                        float segEndFrac = segStartFrac + (m_StepTo - stepStartFrac) * (step > 0f ? segDt / step : 1f);
                        RecordDistanceSegment(segDt, segDist, segStartFrac, segEndFrac, duration);
                        segStartFrac = segEndFrac;
                    }
                    else EmitOverDistance(t0, duration, rest, step, segDist);
                }
                else if (passBursts) CollectBursts(t0, duration, step, BurstSegment.BeforeWrap, duration, fire: false);
                m_Loop++;
                if (carries > 0)
                {
                    carries--;
                    CarryEmissionPhase(duration);
                }
                else m_LoopStart = true;
                Array.Clear(m_BurstCycles, 0, m_BurstCycles.Length);
                t0 = 0f;
                t1 = rest;
                segment = BurstSegment.AfterWrap;
            }
            if (emit)
            {
                EmitRate(t0, t1, true, 0f, duration, rateRandom);
                CollectBursts(t0, t1, step, segment, duration);
                EmitStepBursts(t1);
                float segDt = Mathf.Max(0f, t1 - t0);
                float segDist = step > 0f ? distance * (segDt / step) : 0f;
                if (m_UseRateBatch) RecordDistanceSegment(segDt, segDist, segStartFrac, m_StepTo, t1);
                else EmitOverDistance(t0, t1, 0f, step, segDist);
            }
            else
            {
                if (passBursts) CollectBursts(t0, t1, step, segment, duration, fire: false);
                if (m_HasDistWindow) m_DistAfterDt += step;
            }
            if (planned) m_RateAccumulator = m_StepRateRemainder;
            m_Time = t1;
        }

        int m_StepRateBirths;
        /// <summary>How many loop ends the step's rate plan crossed (<see cref="RateSpan"/>).</summary>
        int m_StepPlanWraps;
        float m_StepRateRemainder, m_StepRateInvGain, m_StepRateDt;
        bool m_RateBatchEmitted, m_UseRateBatch;

        /// <summary>New particles start as one batch of four-slot groups (a step's rate and
        /// burst births, an Emit call); measured for 6000.0.71f1, with and without a ring buffer.</summary>
        bool StartsInBatches => Compat.ParticleRateBatchesMeasured;

        /// <summary>The age percent of a particle the shape texture discards: just past its life,
        /// so the next update removes it (6000.0.71f1).</summary>
        const float DiscardedAgePercent = 100.00001f;

        /// <summary>What a looping system's step longer than its loop emits rate for: the loop time it
        /// advances, its end's place in the loop less its start's, a loop added when the end lies
        /// before the start, and a whole loop when it ends where it started (in float arithmetic, so
        /// ties fall as the Editor's do). The loops it passes over emit nothing, and the step's loop
        /// ends carry the emission phase only as far as this span crosses them
        /// (<see cref="m_StepPlanWraps"/>); its clock and its particles' ages still take the whole
        /// step, and its rate births spread over it. The Unity 6000.0.71f1 Editor,
        /// tests/projects/particlerender `prewarm/maxdelta/*` (steps of Time.maximumParticleDeltaTime
        /// above the duration); only the measured release's rate batch uses it
        /// (<see cref="StartsInBatches"/>). A step of up to one loop emits for all of it.</summary>
        float RateSpan(float t0, float dt, float duration)
        {
            if (!m_Main.loop || !(dt > duration)) return dt;
            float advance = (t0 + dt) % duration - t0;
            if (advance < 0f) advance += duration;
            // A step that ends where it started emits a loop; one ending a float rounding short of
            // its start keeps that span (0.2 s steps of a 0.05 s loop: the Editor's seed order).
            return advance > 1e-6f ? advance : duration;
        }

        // Count with the established float arithmetic, sharing the step's emission draw
        // across loops. Start curves use the final playback time of the whole batch.
        bool PlanRate(float t0, float dt, float duration, float rateRandom)
        {
            var curve = m_Emission.rateOverTime;
            m_RateBatchEmitted = false;
            m_StepRateBirths = 0;
            float counted = m_RateAccumulator, whole = counted, gain = 0f, phase = m_EmitPhase;
            float t1 = t0 + RateSpan(t0, dt, duration);
            int guard = 0;
            m_StepPlanWraps = 0;
            while (t1 >= duration && guard++ < 10000)
            {
                AddRateSegment(curve, rateRandom, t0, duration, false, duration, phase, ref counted, ref whole, ref gain);
                if (!m_Main.loop) break;
                m_StepPlanWraps++;
                float rest = t1 - duration;
                if (curve.mode == ParticleSystemCurveMode.Constant && curve.scalar > 0f)
                {
                    float due = curve.scalar * duration + phase;
                    phase = due - ((float)Math.Ceiling(due) - 1f);
                }
                else phase = 0f;
                t0 = 0f;
                t1 = rest;
            }
            if (t1 < duration)
                AddRateSegment(curve, rateRandom, t0, t1, true, duration, phase, ref counted, ref whole, ref gain);
            m_StepRateRemainder = whole - m_StepRateBirths;
            m_StepRateInvGain = gain > 0f ? 1f / gain : 0f;
            m_StepRateDt = dt;
            return true;
        }

        void AddRateSegment(in ModuleCurve curve, float random, float a, float b, bool included, float duration,
            float phase, ref float counted, ref float whole, ref float gain)
        {
            if (!(b > a)) return;
            float rate = curve.Evaluate(Mathf.Clamp01(a / duration), random);
            if (!(rate > 0f)) return;
            float segment = rate * (b - a);
            whole += segment;
            gain += segment;
            int count;
            if (curve.mode == ParticleSystemCurveMode.Constant)
            {
                count = ConstantRateBirths(rate, a, b, included, phase, ref counted, out _, out _);
            }
            else
            {
                counted += segment;
                count = (int)counted;
                counted -= count;
            }
            if (count <= 0) return;
            m_StepRateBirths += count;
        }

        /// <summary>The constant-rate births due in the playback time (a, b] (b excluded at a loop's
        /// end), counted from the accumulated rounded rate × span: the established count arithmetic,
        /// shared by planning and emission. <paramref name="last"/> is the birth index of the last
        /// one in the loop's rate × time + phase coordinate.</summary>
        static int ConstantRateBirths(float rate, float a, float b, bool endIncluded, float phase, ref float accumulator, out int last, out float due)
        {
            // Native accumulates the rounded rate * clock span for each subdivision.
            // Whole-clock multiplication loses the carried fraction at exact boundaries.
            accumulator += rate * (b - a);
            int count = endIncluded ? (int)accumulator
                : Math.Max(0, (int)Math.Ceiling(accumulator) - 1);
            accumulator -= count;
            due = rate * b + phase;
            // Keep the established float spawn-age and speed coordinates. Removing the
            // carried fraction identifies the last integral birth in those coordinates.
            last = (int)Math.Round(due - accumulator);
            if (!endIncluded)
            {
                // A birth at the duration belongs to the next loop's start values.
                double interval = 1f / rate;
                int end = (int)Math.Ceiling(b / interval + phase) - 1;
                int pending = Math.Min(count, Math.Max(0, last - end));
                count -= pending;
                last -= pending;
                accumulator += pending;
            }
            return count;
        }

        /// <summary>The loop's float birth-age coordinate: rate × time + phase identifies its
        /// births, while m_RateAccumulator carries their fractional count. A loop's end is exclusive
        /// and the next loop's start inclusive, so a particle
        /// due exactly at the end starts the next loop, and the rest of a particle carries over
        /// (measured: births evenly spaced across loops, the one at the end taking the next loop's
        /// start values).</summary>
        internal float m_EmitPhase;
        /// <summary>The next rate segment starts a loop (its start is inclusive).</summary>
        internal bool m_LoopStart;

        void CarryEmissionPhase(float duration)
        {
            var rate = m_Emission.rateOverTime;
            m_LoopStart = true;
            if (rate.mode != ParticleSystemCurveMode.Constant || !(rate.scalar > 0f))
            {
                m_EmitPhase = 0f;
                return;
            }
            float due = rate.scalar * duration + m_EmitPhase;
            m_EmitPhase = due - ((float)Math.Ceiling(due) - 1f);
        }

        /// <summary>Restarts the loop count at the current time (prewarm resets the playback time
        /// but keeps the emission's phase).</summary>
        internal void KeepEmissionPhase()
        {
            var rate = m_Emission.rateOverTime;
            if (rate.mode != ParticleSystemCurveMode.Constant || !(rate.scalar > 0f) || m_LoopStart && m_Time == 0f) return;
            float due = rate.scalar * m_Time + m_EmitPhase;
            m_EmitPhase = due - (float)Math.Floor(due);
            m_LoopStart = false;
        }

        bool PlanConstantRate(float t0, float dt, float duration)
        {
            var curve = m_Emission.rateOverTime;
            m_StepRateBirths = 0;
            if (curve.mode != ParticleSystemCurveMode.Constant || !(curve.scalar > 0f)) return false;
            float rate = curve.scalar;
            float counted = m_RateAccumulator, whole = m_RateAccumulator, gain = 0f, phase = m_EmitPhase;
            int births = 0;
            float t1 = t0 + dt;
            bool ended = false;
            int guard = 0;
            while (t1 >= duration && guard++ < 10000)
            {
                births += PlanRateSegment(rate, t0, duration, false, phase, ref counted, ref whole, ref gain);
                if (!m_Main.loop)
                {
                    ended = true;
                    break;
                }
                float rest = t1 - duration;
                float due = rate * duration + phase;
                phase = due - ((float)Math.Ceiling(due) - 1f);
                t0 = 0f;
                t1 = rest;
            }
            if (!ended) births += PlanRateSegment(rate, t0, t1, true, phase, ref counted, ref whole, ref gain);
            m_StepRateBirths = births;
            m_StepRateRemainder = whole - births;
            m_StepRateInvGain = gain > 0f ? 1f / gain : 0f;
            m_StepRateDt = dt;
            return true;
        }

        static int PlanRateSegment(float rate, float a, float b, bool endIncluded, float phase, ref float counted, ref float whole, ref float gain)
        {
            if (!(b > a)) return 0;
            float segment = rate * (b - a);
            whole += segment;
            gain += segment;
            return ConstantRateBirths(rate, a, b, endIncluded, phase, ref counted, out _, out _);
        }

        /// <summary>The age of the next constant-rate birth of the current step (see
        /// <see cref="PlanConstantRate"/>); births are emitted oldest first.</summary>
        float NextStepRateAge()
        {
            System.Diagnostics.Debug.Assert(m_StepRateBirths > 0, "a constant-rate birth the step did not plan");
            int later = Math.Max(0, --m_StepRateBirths);
            return m_StepRateDt * Mathf.Max((m_StepRateRemainder + later) * m_StepRateInvGain, 1e-6f);
        }

        void EmitLegacyRate(float a, float b, bool endIncluded, float extraAge, float duration, float rateRandom)
        {
            var rateCurve = m_Emission.rateOverTime;
            if (!(b > a)) return;
            m_LoopStart = false;
            if (rateCurve.mode == ParticleSystemCurveMode.Constant)
            {
                float rate = rateCurve.scalar;
                if (!(rate > 0f)) return;
                float phase = m_EmitPhase;
                int count = ConstantRateBirths(rate, a, b, endIncluded, phase, ref m_RateAccumulator, out int last, out _);
                int first = last - count + 1;
                for (int m = first; m <= last; m++)
                {
                    m_SpeedNt = Mathf.Clamp01((m - phase) / rate / duration);
                    EmitParticles(1, NextStepRateAge(), b, default, false, m - first, count);
                }
            }
            else
            {
                float rate = rateCurve.Evaluate(Mathf.Clamp01(a / duration), rateRandom);
                if (!(rate > 0f)) return;
                m_RateAccumulator += rate * (b - a);
                int n = (int)m_RateAccumulator;
                for (int k = 1; k <= n; k++)
                {
                    float age = (m_RateAccumulator - k) / rate;
                    m_SpeedNt = Mathf.Clamp01((b - age) / duration);
                    EmitParticles(1, age + extraAge, b, default, false, k - 1, n);
                }
                m_RateAccumulator -= n;
            }
            m_SpeedNt = -1f;
        }

        struct EmissionRequest
        {
            internal int count, spreadIndex, spreadCount;
            internal float preAge, birthTime, speedNt;
            internal Vector3 startPos, endPos;
            internal bool rate, distance;
        }
        readonly System.Collections.Generic.List<EmissionRequest> m_EmissionRequests = new();
        bool m_CollectRateBatch;
        int m_RateBatchStartLoop;
        internal bool m_CollectDistanceBatch;
        bool m_HasDistWindow;
        float m_DistDt, m_DistDistance, m_DistAfterDt, m_DistStartFrac, m_DistEndFrac, m_DistEndTime;

        bool HasPositiveRateOverDistance()
        {
            var r = m_Emission.rateOverDistance;
            return r.scalar > 0f || (r.mode == ParticleSystemCurveMode.TwoConstants && r.minScalar > 0f);
        }

        internal void BeginDistanceBatch()
        {
            m_CollectDistanceBatch = StartsInBatches && m_SubEmitterParent == null && m_Emission.enabled && HasPositiveRateOverDistance();
            m_HasDistWindow = false;
            m_DistDt = 0f;
            m_DistDistance = 0f;
            m_DistAfterDt = 0f;
            m_DistStartFrac = 0f;
            m_DistEndFrac = 1f;
            m_DistEndTime = m_Time;
        }

        void RecordDistanceSegment(float segDt, float segDistance, float startFrac, float endFrac, float endTime)
        {
            if (!m_CollectDistanceBatch || !(segDt > 0f)) return;
            if (!m_HasDistWindow)
            {
                m_HasDistWindow = true;
                m_DistStartFrac = startFrac;
            }
            m_DistDt += segDt;
            m_DistDistance += segDistance;
            m_DistEndFrac = endFrac;
            m_DistEndTime = endTime;
        }

        /// <summary>Frame-level rate-over-distance emission batch, flushed once after the call's
        /// internal simulation steps (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/particlerandom moving/distance/*): particles spawn youngest-first in one
        /// aligned four-lane batch over the call's active emitting span, placed along the emitter's
        /// path and integrated forward by their positive age.</summary>
        internal void FlushDistanceBatch()
        {
            bool collected = m_CollectDistanceBatch && m_HasDistWindow;
            m_CollectDistanceBatch = false;
            m_HasDistWindow = false;
            if (!collected) return;
            try
            {
                if (m_GameObject == null || !(m_DistDt > 0f) || !(m_DistDistance > 0f)
                    || !m_Emission.enabled || !HasPositiveRateOverDistance())
                    return;
                float duration = Mathf.Max(m_Main.duration, 0.0001f);
                float rateRandom = NextEmissionValue();
                float rate = Mathf.Max(0f, m_Emission.rateOverDistance.Evaluate(Mathf.Clamp01(m_DistEndTime / duration), rateRandom));
                float gained = rate * m_DistDistance;
                float acc = m_DistanceAccumulator + gained;
                int n = acc > 0f ? (int)Math.Min(Math.Floor(acc), int.MaxValue) : 0;
                float remainder = acc - n;
                m_DistanceAccumulator = remainder;
                if (n <= 0) return;
                float invGain = gained >= 1e-6f ? 1f / gained : 1f;
                Vector3 currentPos = m_GameObject.m_Transform.position;
                Vector3 distStartPos = Vector3.Lerp(m_FrameStartPosition, currentPos, m_DistStartFrac);
                Vector3 distEndPos = Vector3.Lerp(m_FrameStartPosition, currentPos, m_DistEndFrac);
                m_StepRateDt = m_DistDt;
                m_StepRateRemainder = remainder;
                m_StepRateInvGain = invGain;
                m_Context = MakeContext(0f);
                m_Context.Nt = Mathf.Clamp01(m_DistEndTime / duration);
                m_HasContext = true;
                m_EmissionRequests.Clear();
                m_EmissionRequests.Add(new EmissionRequest
                {
                    count = n,
                    distance = true,
                    birthTime = m_DistEndTime,
                    preAge = m_DistAfterDt,
                    startPos = distStartPos,
                    endPos = distEndPos,
                    spreadIndex = -1,
                });
                try
                {
                    FlushRateBatch(simulate: true);
                    SeedNewbornTrails();
                }
                finally
                {
                    m_EmissionRequests.Clear();
                    m_HasContext = false;
                }
            }
            finally
            {
                FinishStoppedIfEmpty();
            }
        }

        void EmitRate(float a, float b, bool endIncluded, float extraAge, float duration, float rateRandom)
        {
            if (!m_UseRateBatch)
            {
                EmitLegacyRate(a, b, endIncluded, extraAge, duration, rateRandom);
                return;
            }
            m_LoopStart = false;
            if (m_RateBatchEmitted) return;
            m_RateBatchEmitted = true;
            if (m_StepRateBirths > 0)
                m_EmissionRequests.Add(new EmissionRequest { count = m_StepRateBirths, rate = true, spreadIndex = -1 });
        }

        // Unity 6000.0.71f1, tests/projects/particlerandom: initialize the aligned
        // portion first, then the leading partial group. Rate ages increase in
        // sample order. Bursts in that step share the initialization batch. Emit(count)
        // initializes its particles as one such batch too, without simulating them
        // (tests/projects/particlemeshshape texture/clip/emit*).
        void FlushRateBatch(bool simulate = true)
        {
            if (m_EmissionRequests.Count == 0) return;
            int requested = 0;
            foreach (var request in m_EmissionRequests) requested = checked(requested + request.count);
            int start = m_Count;
            var ringMode = m_Main.ringBufferMode;
            // A ring buffer's batch may fill twice the maximum before the ring takes the excess.
            int capacity = ringMode == ParticleSystemRingBufferMode.Disabled ? m_Main.maxParticles : RingCapacity;
            int count = Math.Min(requested, Math.Max(0, capacity - start));
            if (count <= 0) return;
            BumpParticleStateVersion();
            BeginCustomStartRun();
            int aligned = checked((start + 3) & ~3);
            int lanes = checked((count + 3) & ~3);
            int required = checked(aligned + lanes);
            Reserve(required);
            NoteParticleBufferCapacity(required);
            m_Count = required;
            for (int i = aligned; i < m_Count; i++) ClearCustom(i);
            var marks = SlotMarks(m_Count);
            var overrides = default(EmitParams);
            var emitterFrame = EmitterMatrix();
            float duration = Mathf.Max(m_Main.duration, 0.0001f);
            int requestIndex = 0, requestStart = 0;
            m_Newborn = true;
            bool chunkedCollisions = simulate && !m_ProceduralPrewarm && Compat.ParticleCollisionVoxelCacheMeasured;
            if (simulate && !chunkedCollisions) BeginRayPass(aligned, aligned + lanes);
            for (int j = 0; j < lanes; j++)
            {
                if (chunkedCollisions && (j & 3) == 0)
                {
                    int chunkStart = aligned + j;
                    int chunkEnd = Math.Min(aligned + count, chunkStart + 4);
                    if (chunkStart < chunkEnd) BeginRayPass(chunkStart, chunkEnd);
                }
                while (requestIndex + 1 < m_EmissionRequests.Count && j >= requestStart + m_EmissionRequests[requestIndex].count)
                    requestStart += m_EmissionRequests[requestIndex++].count;
                var request = m_EmissionRequests[requestIndex];
                int local = j - requestStart;
                float age = request.preAge, birthTime = request.birthTime;
                m_SpeedNt = request.speedNt;
                Vector3 emitterPos;
                float shapeTime;
                if (request.distance)
                {
                    float frac = j < count ? Mathf.Clamp((m_StepRateRemainder + local) * m_StepRateInvGain, 1e-6f, 1f) : 1e-6f;
                    float birthAge = m_StepRateDt * frac;
                    age = birthAge + request.preAge;
                    birthTime = request.birthTime;
                    m_SpeedNt = Mathf.Clamp01((birthTime - birthAge) / duration);
                    emitterPos = Vector3.Lerp(request.endPos, request.startPos, frac);
                    shapeTime = m_TotalTime - age;
                }
                else
                {
                    if (request.rate)
                    {
                        age = m_StepRateDt * Mathf.Max((m_StepRateRemainder + local) * m_StepRateInvGain, 1e-6f);
                        birthTime = m_Time;
                        m_SpeedNt = Mathf.Clamp01((birthTime - age) / duration);
                    }
                    if (j >= count)
                    {
                        // Unused lanes take the age of the batch's last request: a burst's (they can
                        // expire at their start, tests/projects/particlemeshshape texture/clip/deathexpire),
                        // a rate birth's minimum (particlerandom ratebatch/*).
                        age = !simulate ? 0f : request.rate ? m_StepRateDt * 1e-6f : request.preAge;
                        birthTime = m_Time;
                        m_SpeedNt = Mathf.Clamp01((birthTime - age) / duration);
                    }
                    emitterPos = EmitterPositionAt(age);
                    shapeTime = m_TotalTime - age;
                }
                int index = aligned + j;
                var emitter = Moved(emitterFrame, emitterPos);
                m_ShapeTime = shapeTime;
                int spread = request.spreadIndex >= 0 ? request.spreadIndex : local;
                int spreadCount = request.spreadIndex >= 0 ? request.spreadCount : request.count;
                m_ShapeSampleDiscarded = j >= count;
                bool initialized = InitParticle(ref m_Particles[index], emitter, Mathf.Clamp01(birthTime / duration),
                    false, ref overrides, spread, spreadCount, null, j, requested);
                m_ShapeSampleDiscarded = false;
                if (!initialized) { marks[index] |= SlotMark.Dead; }
                else
                {
                    m_SlotPoints[index] = m_Particles[index].m_Position;
                    if (simulate)
                    {
                        BeginModuleSample(j, m_Particles[index].m_RandomSeed);
                        var context = m_Context;
                        if (j >= count)
                        {
                            context.BirthSubs = false;
                            context.TemporaryLane = true;
                        }
                        if (m_ProceduralPrewarm)
                        {
                            // Aged, not moved, until the prewarm ends; a burst dates from its step's start.
                            m_Particles[index].m_AgePercent = request.rate || j >= count ? age : m_LastStepDt;
                        }
                        else
                        {
                            m_IntegrateSlot = m_RingSlot = index;
                            if (!Integrate(ref m_Particles[index], age, ref context)) marks[index] |= SlotMark.Dead;
                        }
                    }
                }
                if (chunkedCollisions && (j & 3) == 3)
                {
                    m_IntegrateSlot = m_RingSlot = -1;
                    FlushCollisions(m_Context, marks);
                }
            }
            // The newborns' collision pass.
            m_IntegrateSlot = m_RingSlot = -1;
            if (!chunkedCollisions) FlushCollisions(m_Context, marks);
            // Initialize complete groups before removing the births that died at once
            // (expired, or discarded by the shape texture), in ascending slot order (the
            // existing particles' four-slot order regresses particlerandom ratebatch/edge).
            // The unused final lanes take the minimum age and take part in the compaction:
            // each dead lane, used or not, lowers the batch's count until it reaches zero,
            // so dead unused lanes cost live births their places and surviving unused lanes
            // can move into the places of dead births (6000.0.71f1,
            // tests/projects/particlemeshshape texture/clip/*: of ten births a step half
            // the texture discards, none or one stays). Lanes that expire at their start are
            // removed by the same rule (inferred: they leave with the discarded ones).
            // While the count is above zero each such lane also fires the system's Death
            // sub-emitters (6000.0.71f1, tests/projects/particlemeshshape texture/clip/deathsub:
            // six discarded lanes of a ten-particle burst emit six Death bursts).
            StartLightsRandom(aligned, lanes);
            bool deathSubs = m_SubEmitters.enabled && HasSubEmitters(ParticleSystemSubEmitterType.Death);
            int prefix = SettleBatch(start, aligned, ref count, deathSubs);
            for (int i = start; i < m_Count; i++)
            {
                int origin = i < aligned ? count - prefix + i - start : i - aligned;
                m_Particles[i].m_CustomRun = m_CustomRun;
                StartTrail(ref m_Particles[i], simulate ? m_SlotPoints[aligned + origin] : null,
                    seedInitialPoint: !simulate && Compat.ParticleTrailsAndBakeMeasured);
            }
            // Particles a step's births replace fire their Death sub-emitters; those an Emit call
            // replaces do not (6000.0.71f1, tests/projects/particlerandom ring/pause/ratedeath, deathsub).
            if (ringMode != ParticleSystemRingBufferMode.Disabled) WrapRingBuffer(start, ringMode, simulate && deathSubs);
            NoteMostParticles();
            m_Newborn = false;
            m_SpeedNt = -1f;
        }

        /// <summary>Settles a batch of new particles laid out from <paramref name="aligned"/> (the
        /// first multiple of four at or after <paramref name="start"/>, the live count before it) in
        /// four-slot groups: each lane marked dead, used or padding, lowers
        /// <paramref name="count"/> until it reaches zero (firing the Death sub-emitters while it
        /// does) and leaves; non-random light assignment runs on the surviving births before the
        /// batch's last particles fill the gap before <paramref name="aligned"/>. Returns how many
        /// moved there.</summary>
        int SettleBatch(int start, int aligned, ref int count, bool deathSubs)
        {
            for (int i = aligned; i < m_Count;)
            {
                if ((MarkOf(i) & SlotMark.Dead) == 0) { i++; continue; }
                if (count > 0)
                {
                    if (deathSubs)
                    {
                        var dying = m_Particles[i];
                        TriggerSubEmitters(ParticleSystemSubEmitterType.Death, ref dying);
                    }
                    count--;
                }
                RemoveSlot(i);
            }
            // Assign non-random lights in unrotated birth order over surviving slots (measured on
            // Unity 6000.0.71f1, tests/projects/particlelights dist.nonRandomUnalignedEmit).
            StartLightsNonRandom(aligned, count);
            int prefix = Math.Min(count, aligned - start);
            for (int i = 0; i < prefix; i++)
            {
                MoveSlot(start + i, aligned + count - prefix + i);
            }
            m_Count = start + count;
            return prefix;
        }

        /// <summary>The ring's next slot: where the next particle past the maximum goes.</summary>
        int m_RingIndex;

        /// <summary>A ring buffer holding more than its maximum after an emission (6000.0.71f1,
        /// tests/projects/particlerandom ring/*: a start batch, Emit with EmitParams):
        /// PauseUntilReplaced copies each particle past the maximum into the ring's next slot,
        /// whose particle leaves without firing Death sub-emitters (its trail ends), and keeps the
        /// maximum; LoopUntilReplaced swaps each new particle with the ring's next slot and keeps
        /// them all, up to twice the maximum (a full buffer then takes no new particle).</summary>
        void WrapRingBuffer(int start, ParticleSystemRingBufferMode mode, bool replacedDie)
        {
            int max = m_Main.maxParticles;
            if (m_Count <= max || max <= 0) return;
            if (m_RingIndex >= max) m_RingIndex = 0;
            if (mode == ParticleSystemRingBufferMode.PauseUntilReplaced)
            {
                for (int i = max; i < m_Count; i++)
                {
                    if (replacedDie)
                    {
                        var dying = m_Particles[m_RingIndex];
                        TriggerSubEmitters(ParticleSystemSubEmitterType.Death, ref dying);
                    }
                    EndTrail(ref m_Particles[m_RingIndex]);
                    MoveSlot(m_RingIndex, i);
                    m_RingIndex = (m_RingIndex + 1) % max;
                }
                m_Count = max;
                return;
            }
            for (int i = start; i < m_Count; i++)
            {
                SwapSlots(i, m_RingIndex);
                m_RingIndex = (m_RingIndex + 1) % max;
            }
        }

        /// <summary>A new slot past the live particles of a ring buffer that takes up to twice its
        /// maximum before <see cref="WrapRingBuffer"/>; -1 when full.</summary>
        int AppendRingSlot()
        {
            if (m_Count >= RingCapacity) return -1;
            Reserve(m_Count + 1);
            ClearCustom(m_Count);
            return m_Count++;
        }

        /// <summary>Rotates slots [start, start + count) right by <paramref name="shift"/> (at most
        /// count): the last <paramref name="shift"/> particles come first.</summary>
        void RotateSlotsRight(int start, int count, int shift)
        {
            shift = Math.Min(shift, count);
            if (shift <= 0 || shift == count) return;
            ReverseSlots(start, count);
            ReverseSlots(start, shift);
            ReverseSlots(start + shift, count - shift);
        }

        void ReverseSlots(int start, int count)
        {
            for (int i = start, j = start + count - 1; i < j; i++, j--) SwapSlots(i, j);
        }

        /// <summary>How many particles a ring buffer holds before it wraps: twice the maximum.</summary>
        int RingCapacity => (int)Math.Min(int.MaxValue, 2L * m_Main.maxParticles);

        /// <summary>The slot of the particle being integrated when it may sit past a ring buffer's
        /// maximum (the update and the emissions), else -1.</summary>
        int m_RingSlot = -1;

        void MoveSlot(int to, int from)
        {
            m_Particles[to] = m_Particles[from];
            for (int stream = 0; stream < 2; stream++)
                if (m_Custom[stream] != null) m_Custom[stream][to] = m_Custom[stream][from];
        }

        void SwapSlots(int a, int b)
        {
            if (a == b) return;
            (m_Particles[a], m_Particles[b]) = (m_Particles[b], m_Particles[a]);
            for (int stream = 0; stream < 2; stream++)
                if (m_Custom[stream] != null) (m_Custom[stream][a], m_Custom[stream][b]) = (m_Custom[stream][b], m_Custom[stream][a]);
        }

        /// <summary>Where a step's playback time span lies relative to the loop end: inside one loop,
        /// before a wrap the step crosses (the span ends at the duration), or after one.</summary>
        enum BurstSegment : byte { Within, BeforeWrap, AfterWrap }

        /// <summary>A burst due in the current step: its count and start-speed time; its own age
        /// within the step decides the age every burst of the step shares.</summary>
        struct StepBurst { internal int count; internal float speedNt; }
        readonly System.Collections.Generic.List<StepBurst> m_StepBursts = new();
        float m_StepBurstAge;

        /// <summary>The time past the loop end that a crossing step's first part is measured to,
        /// in seconds: a step that starts that long before the end ages the bursts of its first
        /// part by half the step (6000.0.71f1, tests/projects/particleburstloop edge/*).</summary>
        const float BurstWrapMargin = 0.0001f;

        /// <summary>Collects the bursts due in the playback time span (a, b) of a step of
        /// <paramref name="step"/> seconds (Unity 6000.0.71f1, tests/projects/particleburstloop):
        /// a burst fires in the step its time falls in, a repeat also at the span's end, none past
        /// the duration, except that a burst whose own time is the duration fires in a step crossing
        /// the loop end (a non-looping system never emits it). Its age within the step: the time
        /// since it was due inside one loop; across the loop end each part of the step stands for
        /// the whole step, the part before the end measured to <see cref="BurstWrapMargin"/>
        /// past it; repeats are aged the whole step. Probability and count are drawn here, in
        /// list order.</summary>
        /// <param name="fire">False counts the cycles due as passed, without drawing their
        /// probabilities or emitting (a step without emission).</param>
        void CollectBursts(float a, float b, float step, BurstSegment segment, float duration, bool fire = true)
        {
            var bursts = m_Emission.bursts;
            if (bursts.Count == 0) return;
            if (m_BurstCycles.Length != bursts.Count) Array.Resize(ref m_BurstCycles, bursts.Count);
            bool endIncluded = segment == BurstSegment.BeforeWrap;
            for (int i = 0; i < bursts.Count; i++)
            {
                var burst = bursts[i];
                int cycles = burst.cycleCount; // 0: forever
                float interval = Mathf.Max(burst.m_RepeatInterval, 0.0001f);
                int c = m_BurstCycles[i];
                while (cycles == 0 || c < cycles)
                {
                    float at = burst.m_Time + c * interval;
                    if (c == 0 ? (endIncluded ? at > b : at >= b) : at > b || at >= duration) break;
                    if (fire && (burst.probability >= 1f || burst.probability > 0f && NextEmissionValue() < burst.probability))
                    {
                        int count = BurstCount(burst.m_Count, at / duration);
                        if (count > 0)
                        {
                            // A burst that emits nothing does not set the step's age (Unbound's choice:
                            // only emitting bursts are measured).
                            float age = c > 0 ? step
                                : segment == BurstSegment.BeforeWrap ? step * ((b + BurstWrapMargin - at) / (b + BurstWrapMargin - a))
                                : segment == BurstSegment.AfterWrap ? step * Mathf.Clamp01((b - at) / b)
                                : b - at;
                            m_StepBurstAge = Mathf.Min(m_StepBurstAge, age);
                            m_StepBursts.Add(new StepBurst { count = count, speedNt = Mathf.Clamp01(at / duration) });
                        }
                    }
                    c++;
                    if (cycles == 0 && c > 100000) break;
                }
                m_BurstCycles[i] = c;
            }
        }

        /// <summary>The burst list changed through the emission module: each burst counts the
        /// cycles due before the current playback time as fired (a first cycle is due before its
        /// time is reached, a repeat once it is), so a burst still ahead in this loop fires when
        /// the time reaches it (6000.0.71f1, tests/projects/particlecurves sim/*/c: a burst set
        /// at the duration after 0.74 s fires at the loop end). That a burst already passed in
        /// this loop waits for the next one is Unbound's choice (unmeasured).</summary>
        internal void BurstsChanged()
        {
            m_Emission.serializedBurstCurves = null;
            var bursts = m_Emission.bursts;
            if (m_BurstCycles.Length != bursts.Count) m_BurstCycles = new int[bursts.Count];
            for (int i = 0; i < bursts.Count; i++)
            {
                var burst = bursts[i];
                float interval = Mathf.Max(burst.m_RepeatInterval, 0.0001f);
                int limit = burst.cycleCount > 0 ? burst.cycleCount : 100000;
                // A closed-form guess, settled by the same float test CollectBursts applies.
                double guess = burst.m_Time < m_Time ? Math.Floor((m_Time - burst.m_Time) / (double)interval) + 1.0 : 0.0;
                int c = (int)Math.Clamp(guess, 0.0, limit);
                while (c > 0 && !CycleDueBy(burst, c - 1, interval, m_Time)) c--;
                while (c < limit && CycleDueBy(burst, c, interval, m_Time)) c++;
                m_BurstCycles[i] = c;
            }
        }

        /// <summary>Whether cycle <paramref name="c"/> of a burst is due by playback time
        /// <paramref name="time"/>: a first cycle before it, a repeat at it too.</summary>
        static bool CycleDueBy(in Burst burst, int c, float interval, float time)
        {
            float at = burst.m_Time + c * interval;
            return c == 0 ? at < time : at <= time;
        }

        /// <summary>Emits the step's bursts, in the order they were collected, all aged as the
        /// youngest of them (measured: two bursts due in one step share their age) and born at the
        /// step's end, <paramref name="birthTime"/>, in its loop. They are initialized as one batch
        /// with the step's rate births (see <see cref="FlushRateBatch"/>), also without any:
        /// particleburstloop measures the batch's slot order for bursts alone.</summary>
        void EmitStepBursts(float birthTime)
        {
            bool collect = m_CollectRateBatch;
            m_CollectRateBatch = m_UseRateBatch;
            foreach (var burst in m_StepBursts)
            {
                m_SpeedNt = burst.speedNt;
                EmitParticles(burst.count, m_StepBurstAge, birthTime, default, false);
            }
            m_CollectRateBatch = collect;
            m_StepBursts.Clear();
            m_SpeedNt = -1f;
        }

        /// <summary>Rate-over-distance emission for the playback time (a, b), plus
        /// <paramref name="extraAge"/> (the step's time after b).</summary>
        void EmitOverDistance(float a, float b, float extraAge, float step, float distance)
        {
            float duration = Mathf.Max(m_Main.duration, 0.0001f);
            float perDistance = distance > 0f ? m_Emission.rateOverDistance.Evaluate(Mathf.Clamp01(a / duration), NextEmissionValue()) : 0f;
            if (perDistance > 0f && distance > 0f)
            {
                // Particles are due along the path, aged from where the emitter passed them.
                float before = m_DistanceAccumulator;
                float gained = perDistance * distance;
                m_DistanceAccumulator += gained;
                int n = (int)m_DistanceAccumulator;
                float span = b - a;
                for (int k = 1; k <= n; k++)
                {
                    float at = Mathf.Clamp01((k - before) / gained);
                    float age = (1f - at) * span + extraAge;
                    m_SpeedNt = Mathf.Clamp01((a + at * span) / duration);
                    EmitParticles(1, age, b, default, false, k - 1, n);
                }
                m_DistanceAccumulator -= n;
            }

            m_SpeedNt = -1f;
        }

        int BurstCount(MinMaxCurve count, float nt)
        {
            EnsureModuleRandom();
            return BurstCount(count, nt, ref m_EmissionRandom);
        }

        static int BurstCount(MinMaxCurve count, float nt, ref Random.State random)
        {
            if (count.mode == ParticleSystemCurveMode.Constant)
                return Mathf.Max(0, (int)count.constant);
            if (count.mode == ParticleSystemCurveMode.TwoConstants)
            {
                int min = (int)Mathf.Min(count.constantMin, count.constantMax);
                int max = (int)Mathf.Max(count.constantMin, count.constantMax);
                random.NextValue();
                return Mathf.Max(0, min + (int)(random.S3 % ((uint)(max - min) + 1u)));
            }
            return Mathf.Max(0, (int)count.Evaluate(nt, random.NextValue()));
        }

        // ------------------------------------------------------------------ emitting particles

        /// <summary>Emits <paramref name="count"/> particles born at playback time
        /// <paramref name="birthTime"/> (their start values are taken there) that have already lived
        /// <paramref name="preAge"/> seconds.</summary>
        internal void EmitParticles(int count, float preAge, float birthTime, EmitParams overrides, bool hasOverrides, int spreadIndex = -1, int spreadCount = 0, bool simulate = true)
        {
            if (m_GameObject == null) return;
            if (m_CollectRateBatch && count > 0)
            {
                m_EmissionRequests.Add(new EmissionRequest { count = count, preAge = preAge, birthTime = birthTime,
                    speedNt = m_SpeedNt, spreadIndex = spreadIndex, spreadCount = spreadCount });
                return;
            }
            if (count > 0) BumpParticleStateVersion();
            var emitter = EmitterMatrixAt(EmitterPositionAt(preAge));
            float nt = Mathf.Clamp01(birthTime / Mathf.Max(m_Main.duration, 0.0001f));
            if (!m_HasContext) m_Context = MakeContext();
            m_Newborn = true;
            m_ShapeTime = m_TotalTime - preAge;
            // The lowest slot a discarded newborn took: in a ring buffer a newborn can reuse an old
            // particle's slot below the live count.
            int firstDiscarded = int.MaxValue;
            var ring = StartsInBatches ? m_Main.ringBufferMode : ParticleSystemRingBufferMode.Disabled;
            int ringStart = m_Count;
            for (int k = 0; k < count; k++)
            {
                int index = ring != ParticleSystemRingBufferMode.Disabled ? AppendRingSlot() : Allocate();
                if (index < 0) break;
                if (k == 0) BeginCustomStartRun();
                int si = spreadIndex >= 0 ? spreadIndex : k;
                int sn = spreadIndex >= 0 ? spreadCount : count;
                if (!InitParticle(ref m_Particles[index], emitter, nt, hasOverrides, ref overrides, si, sn, null, si, sn))
                {
                    if (m_ShapeTextureDiscarded && hasOverrides && StartsInBatches)
                    {
                        // Emit with EmitParams keeps a discarded particle until the next update,
                        // which removes it as it ends its life (6000.0.71f1,
                        // tests/projects/particlemeshshape texture/clip/emitparams).
                        m_Particles[index].m_AgePercent = DiscardedAgePercent;
                        m_Particles[index].ExportLifetime();
                        StartTrail(ref m_Particles[index]);
                        continue;
                    }
                    if (m_ShapeTextureDiscarded)
                    {
                        ReportUnbatchedTextureClip();
                        m_Particles[index].m_Flags |= Particle.FlagShapeDiscarded;
                        firstDiscarded = Math.Min(firstDiscarded, index);
                    }
                    else RemoveNewborn(index, ref firstDiscarded);
                    continue;
                }
                m_Particles[index].m_CustomRun = m_CustomRun;
                var trailBirthPosition = m_Particles[index].m_Position;
                if (simulate) BeginModuleSample(si, m_Particles[index].m_RandomSeed);
                m_RingSlot = index;
                if (m_ProceduralPrewarm) m_Particles[index].m_AgePercent = preAge;
                bool alive = !simulate || m_ProceduralPrewarm || Integrate(ref m_Particles[index], preAge, ref m_Context);
                m_RingSlot = -1;
                if (!alive)
                    RemoveNewborn(index, ref firstDiscarded);
                else StartTrail(ref m_Particles[index], simulate ? trailBirthPosition : null);
            }
            // Particles the shape texture discarded leave after the whole call, in ascending
            // slot order, each taking the last particle in (6000.0.71f1,
            // tests/projects/particlemeshshape texture/clip/emit).
            for (int i = firstDiscarded; i < m_Count;)
            {
                if ((m_Particles[i].m_Flags & Particle.FlagShapeDiscarded) != 0) RemoveAt(i);
                else i++;
            }
            int emitted = m_Count - ringStart;
            if (emitted > 0) StartLights(ringStart, emitted, (emitted + 3) & ~3);
            // Emit with EmitParams lays its particles out as a start batch: after an unaligned count
            // its last ones fill the slots before the next multiple of four (6000.0.71f1,
            // tests/projects/particlerandom ring/*/emitparams).
            if (StartsInBatches && hasOverrides) RotateSlotsRight(ringStart, m_Count - ringStart, ((ringStart + 3) & ~3) - ringStart);
            if (ring != ParticleSystemRingBufferMode.Disabled && m_Count > ringStart) WrapRingBuffer(ringStart, ring, false);
            if (m_Count > ringStart) NoteMostParticles();
            m_Newborn = false;
        }

        /// <summary>Removes a newborn of an Emit call at once; the particle taking its slot may be a
        /// discarded one (a ring buffer reuses slots below the live count), so the final removal
        /// of discarded particles starts at that slot at the latest.</summary>
        void RemoveNewborn(int index, ref int firstDiscarded)
        {
            RemoveAt(index);
            if (index < m_Count && (m_Particles[index].m_Flags & Particle.FlagShapeDiscarded) != 0)
                firstDiscarded = Math.Min(firstDiscarded, index);
        }

        /// <summary>Integrating newborns (they share one error report per step).</summary>
        bool m_Newborn;
        /// <summary>The total time a particle being emitted was born at (the shape's arc and edge
        /// modes move with it).</summary>
        float m_ShapeTime;
        /// <summary>The normalized time the start speed is taken at: the start of the emitting step
        /// (measured: the other start values are taken at its end).</summary>
        float m_SpeedNt = -1f;

        /// <summary>A new particle with the main and shape modules' start values. `origin` (world)
        /// replaces the emitter's position (sub-emitters emit from their parent particle).</summary>
        bool InitParticle(ref Particle p, Matrix4x4 emitter, float nt, bool hasOverrides, ref EmitParams o, int spreadIndex, int spreadCount, Vector3? origin,
            int initializationIndex, int initializationCount, Vector3? inheritedAxis = null, Quaternion? originRotation = null)
        {
            var samples = InitialSamplesAt(initializationIndex, initializationCount, hasOverrides, ref o);
            uint seed = samples.seed;
            var M = m_Main;

            var noiseSum = p.m_NoiseSum;
            p = default;
            p.m_NoiseSum = noiseSum;
            p.m_RandomSeed = seed;
            float lifetime = M.startLifetime.Evaluate(nt, samples.lifetime);
            float lifetimeScale = LifetimeByEmitterSpeedScale(seed);
            float speed = M.startSpeed.Evaluate(m_SpeedNt >= 0f ? m_SpeedNt : nt, InitialSeedValue(seed, 2527743459u));
            Vector3 size;
            if (M.startSize3D)
                size = new Vector3(M.startSizeX.Evaluate(nt, samples.sizeX), M.startSizeY.Evaluate(nt, samples.sizeY), M.startSizeZ.Evaluate(nt, samples.sizeZ));
            else
            {
                float s = M.startSizeX.Evaluate(nt, samples.sizeX);
                size = new Vector3(s, s, s);
            }
            Vector3 rotation = M.startRotation3D
                ? new Vector3(M.startRotationX.Evaluate(nt, samples.rotationX), M.startRotationY.Evaluate(nt, samples.rotationY), M.startRotationZ.Evaluate(nt, samples.rotationZ))
                : new Vector3(0f, 0f, M.startRotationZ.Evaluate(nt, samples.rotationZ));
            if (M.flipRotation > 0f && InitialSeedValue(seed, 4281053604u) < M.flipRotation)
            {
                rotation = -rotation;
                p.m_Flags |= Particle.FlagFlipRotation;
            }
            var color = M.startColor.EvaluateParticle(nt, samples.color);

            BeginShapeSample(initializationIndex);
            SampleShape(spreadIndex, spreadCount, out var pos, out var dir);
            // Use Mesh Colors modulates the start colour with the sampled mesh colour, then the
            // shape texture tints it or discards the particle.
            Color32 startColor = m_ShapeColorSet ? ParticleColors.Multiply(color, ParticleColors.ToBytes(m_ShapeColor)) : color;
            bool kept = ApplyShapeTexture(ref startColor);
            m_ShapeTextureDiscarded = !kept;
            var shapeOffset = pos;
            var velocity = dir * speed;
            if (m_Shape.enabled && m_Shape.alignToDirection && dir.sqrMagnitude > 1e-12f)
            {
                // The 3D rotation gains the pitch and yaw that turn -Z to the start direction, no
                // roll (6000.0.71f1, tests/projects/particlemeshshape align/*: mesh, sphere, cone).
                var d = dir.normalized;
                rotation += new Vector3(-Mathf.Asin(Mathf.Clamp(d.y, -1f, 1f)), Mathf.Atan2(d.x, -d.z), 0f);
            }

            // Emitter space to simulation space.
            var simSpace = M.simulationSpace;
            if (simSpace == ParticleSystemSimulationSpace.Custom && M.customSimulationSpace == null) simSpace = ParticleSystemSimulationSpace.Local;
            if (origin.HasValue)
            {
                // Emitting from a world point with this system's orientation and scale.
                var t = m_GameObject.m_Transform;
                var frame = Matrix4x4.TRS(origin.Value, originRotation ?? t.rotation, EmitterScale());
                var worldPos = frame.MultiplyPoint3x4(pos);
                var worldVel = frame.MultiplyVector(velocity);
                FromWorld(simSpace, emitter, worldPos, worldVel, out pos, out velocity);
            }
            else if (simSpace != ParticleSystemSimulationSpace.Local)
            {
                if (m_ShapeFrameSet)
                {
                    // A renderer shape's sample is in the renderer's frame (measured), which local
                    // space keeps as it is.
                    var frame = Matrix4x4.TRS(m_ShapeFramePosition, m_ShapeFrameRotation, Vector3.one);
                    FromWorld(simSpace, emitter, frame.MultiplyPoint3x4(pos), m_ShapeFrameRotation * velocity, out pos, out velocity);
                }
                else
                {
                    // The emitter's scale places particles but does not change their speed (measured).
                    var worldVelocity = m_GameObject.m_Transform.rotation * velocity;
                    FromWorld(simSpace, emitter, emitter.MultiplyPoint3x4(pos), worldVelocity, out pos, out velocity);
                }
            }

            if (m_InheritVelocity.enabled && m_InheritVelocity.mode == ParticleSystemInheritVelocityMode.Initial && simSpace != ParticleSystemSimulationSpace.Local)
            {
                var emitterVelocity = simSpace == ParticleSystemSimulationSpace.World ? m_EmitterVelocity : WorldToSimulationRotation() * m_EmitterVelocity;
                // Constant modes add the inherited part to the start velocity once; curve modes keep
                // the birth velocity and scale it by the curve over the particle's life, as animated
                // velocity (6000.0.71f1, tests/projects/particlerandom inherit/initial/*).
                if (InheritsOverLifetime(m_InheritVelocity.curve.mode)) p.m_InheritedVelocity = emitterVelocity;
                else velocity += emitterVelocity * m_InheritVelocity.curve.Evaluate(nt, ModuleValue(seed, InheritVelocitySalt));
            }

            if (hasOverrides)
            {
                if (o.m_PositionSet)
                {
                    if (o.m_ApplyShapeToPosition)
                    {
                        var offset = simSpace == ParticleSystemSimulationSpace.Local ? shapeOffset : emitter.MultiplyVector(shapeOffset);
                        pos = o.m_Particle.m_Position + offset;
                    }
                    else pos = o.m_Particle.m_Position;
                }
                if (o.m_VelocitySet) velocity = o.m_Particle.m_Velocity;
                if (o.m_StartLifetimeSet) lifetime = o.m_Particle.m_StartLifetime;
                if (o.m_StartSizeSet) size = o.m_Particle.m_StartSize;
                if (o.m_RotationSet) rotation = o.m_Particle.m_Rotation;
                if (o.m_AngularVelocitySet) p.m_AngularVelocity = o.m_Particle.m_AngularVelocity;
                if (o.m_AxisOfRotationSet)
                {
                    MaterializeAxisOfRotation();
                    p.m_AxisOfRotation = o.m_Particle.m_AxisOfRotation;
                }
                if (o.m_StartColorSet) startColor = o.m_Particle.m_StartColor;
                if (o.m_MeshIndexSet)
                {
                    p.m_MeshIndex = o.m_Particle.m_MeshIndex;
                    p.m_Flags |= Particle.FlagMeshIndexSet;
                }
            }
            if (!(hasOverrides && o.m_AxisOfRotationSet)) p.m_AxisOfRotation = inheritedAxis ?? Vector3.forward;

            p.m_Position = pos;
            p.m_Velocity = velocity;
            p.m_StartSize = size;
            p.m_Rotation = rotation;
            p.m_StartColor = startColor;
            // Lifetime by Emitter Speed divides the start lifetime's reciprocal by its value.
            float invLifetime = StartLifetimeReciprocal(lifetime);
            if (lifetimeScale != 1f)
            {
                lifetime *= lifetimeScale;
                invLifetime /= lifetimeScale;
            }
            p.m_StartLifetime = lifetime;
            p.m_Lifetime = lifetime;
            p.m_InvStartLifetime = invLifetime;
            p.m_AgePercent = 0f;
            p.m_Flags |= Particle.FlagAgeInitialized;
            // A particle has its rotation modules' speed from its birth, also one a script emits
            // without simulating it (6000.0.71f1, tests/projects/particleseedaxis rotation_emit).
            if (!(hasOverrides && o.m_AngularVelocitySet) && (m_Rotation.enabled || m_RotationBySpeed.enabled))
                p.m_AngularVelocity = AngularVelocity(in p, 0f, velocity);
            return lifetime > 0f && kept;
        }

        void FromWorld(ParticleSystemSimulationSpace simSpace, Matrix4x4 emitter, Vector3 worldPos, Vector3 worldVel, out Vector3 pos, out Vector3 vel)
        {
            switch (simSpace)
            {
                case ParticleSystemSimulationSpace.World:
                    pos = worldPos;
                    vel = worldVel;
                    return;
                case ParticleSystemSimulationSpace.Custom:
                {
                    // A start velocity keeps its speed: only its direction goes through the custom
                    // space's inverse transform, scale included (6000.0.71f1,
                    // tests/projects/particlegravity custom/rotated_scaled).
                    var inv = m_Main.customSimulationSpace.worldToLocalMatrix;
                    pos = inv.MultiplyPoint3x4(worldPos);
                    var direction = inv.MultiplyVector(worldVel);
                    float length = direction.magnitude;
                    vel = length > 0f ? direction * (worldVel.magnitude / length) : direction;
                    return;
                }
                default:
                {
                    var inv = emitter.inverseDoublePrecision;
                    pos = inv.MultiplyPoint3x4(worldPos);
                    vel = inv.MultiplyVector(worldVel);
                    return;
                }
            }
        }

        // ------------------------------------------------------------------ the shape module

        bool m_ObsoleteShapeReported;

        /// <summary>A start position and direction in emitter space.</summary>
        void SampleShape(int spreadIndex, int spreadCount, out Vector3 pos, out Vector3 dir)
        {
            var S = m_Shape;
            m_ShapeColorSet = false;
            m_ShapeFrameSet = false;
            m_ShapeUvState = ShapeUv.None;
            if (!S.enabled)
            {
                pos = Vector3.zero;
                dir = Vector3.forward;
                return;
            }
            bool measuredModifiers = (S.randomDirectionAmount > 0f || S.sphericalDirectionAmount > 0f || S.randomPositionAmount > 0f)
                && Compat.ParticleShapeModifiersMeasured;
            bool coneDirectionSampled = false;
            float radius = S.radius;
            float thickness = Mathf.Clamp01(S.radiusThickness);
            switch (S.shapeType)
            {
                case ParticleSystemShapeType.SphereShell:
                case ParticleSystemShapeType.HemisphereShell:
                case ParticleSystemShapeType.ConeShell:
                case ParticleSystemShapeType.ConeVolumeShell:
                case ParticleSystemShapeType.CircleEdge:
                    // The obsolete shell types (only a script can set them) are not sampled: the
                    // particle starts at the origin facing +Z, the texture untouched, and the
                    // Editor asserts (6000.0.71f1, tests/projects/particlemeshshape obsolete/*).
                    if (!m_ObsoleteShapeReported)
                    {
                        m_ObsoleteShapeReported = true;
                        Debug.LogAssertion("Assertion failed on expression: '!\"Shape not implemented.\"'", this);
                    }
                    pos = Vector3.zero;
                    dir = Vector3.forward;
                    break;
                case ParticleSystemShapeType.Sphere:
                case ParticleSystemShapeType.Hemisphere:
                {
                    float phi = ArcAngle(spreadIndex, spreadCount) * Mathf.Deg2Rad;
                    float height = ShapeValue();
                    bool hemisphere = S.shapeType == ParticleSystemShapeType.Hemisphere;
                    float z = hemisphere ? height : height * 2f - 1f;
                    float ring = Mathf.Sqrt(Mathf.Max(0f, 1f - z * z));
                    dir = new Vector3(ring * Mathf.Cos(phi), ring * Mathf.Sin(phi), z);
                    float inner = Mathf.Pow(1f - thickness, 3f);
                    float sample = ShapeValue();
                    float r = radius * ShapeCubeRoot((1f - sample) + inner * sample);
                    pos = dir * r;
                    SetShapeUv(phi / (2f * Mathf.PI), (z + 1f) * 0.5f);
                    break;
                }
                case ParticleSystemShapeType.Cone:
                case ParticleSystemShapeType.ConeVolume:
                {
                    float phi = ArcAngle(spreadIndex, spreadCount) * Mathf.Deg2Rad;
                    float sample = ShapeValue();
                    float r01 = Mathf.Sqrt((1f - sample) + Mathf.Max(0.001f, 1f - thickness) * sample);
                    float angle = Mathf.Clamp(S.angle, 0f, 90f) * Mathf.Deg2Rad;
                    float cos = Mathf.Cos(phi), sin = Mathf.Sin(phi);
                    float directionX = cos * r01, directionY = sin * r01;
                    if (measuredModifiers && S.shapeType == ParticleSystemShapeType.Cone && S.randomDirectionAmount > 0f)
                    {
                        // Cone direction randomization blends a second disc sample
                        // before applying the cone angle, independently of thickness.
                        float randomPhi = ShapeValue() * (Mathf.PI * 2f);
                        float randomRadius = ShapeValue();
                        randomRadius = Mathf.Sqrt((1f - randomRadius) + 0.001f * randomRadius);
                        directionX = Mathf.Lerp(directionX, Mathf.Cos(randomPhi) * randomRadius, S.randomDirectionAmount);
                        directionY = Mathf.Lerp(directionY, Mathf.Sin(randomPhi) * randomRadius, S.randomDirectionAmount);
                        coneDirectionSampled = true;
                    }
                    dir = new Vector3(directionX * Mathf.Sin(angle), directionY * Mathf.Sin(angle), Mathf.Cos(angle)).normalized;
                    pos = new Vector3(cos * radius * r01, sin * radius * r01, 0f);
                    SetShapeUv(0.5f + 0.5f * r01 * r01 * cos, 0.5f + 0.5f * r01 * r01 * sin);
                    if (S.shapeType == ParticleSystemShapeType.ConeVolume)
                    {
                        float along = ShapeValue() * S.length;
                        pos += dir * along;
                    }
                    break;
                }
                case ParticleSystemShapeType.Box:
                    pos = new Vector3(ShapeValue() - 0.5f, ShapeValue() - 0.5f, ShapeValue() - 0.5f);
                    dir = Vector3.forward;
                    SetShapeUv(pos.x + 0.5f, pos.y + 0.5f);
                    break;
                case ParticleSystemShapeType.BoxShell:
                case ParticleSystemShapeType.BoxEdge:
                {
                    // A point of the box, then an axis from the next whole draw word modulo 3:
                    // Shell moves the point onto the face of that axis on its own side, Edge onto
                    // the edge along that axis (the other two coordinates to their sides). Each
                    // point takes three further draws that do not move it (6000.0.71f1,
                    // tests/projects/particlemeshshape texture/uv/boxshell, boxedge).
                    pos = new Vector3(ShapeValue() - 0.5f, ShapeValue() - 0.5f, ShapeValue() - 0.5f);
                    int axis = (int)(ShapeWord() % 3u);
                    ShapeWord(); ShapeWord(); ShapeWord();
                    bool shell = S.shapeType == ParticleSystemShapeType.BoxShell;
                    for (int k = 0; k < 3; k++)
                    {
                        bool onSide = shell ? k == axis : k != axis;
                        if (onSide)
                        {
                            float sign = pos[k] >= 0f ? 1f : -1f;
                            float bt = Mathf.Clamp01(S.boxThickness[k]);
                            pos[k] = bt == 0f ? sign * 0.5f : sign * Mathf.Lerp(0.5f, Mathf.Abs(pos[k]), bt);
                        }
                    }
                    dir = Vector3.forward;
                    SetShapeUv(pos.x + 0.5f, pos.y + 0.5f);
                    break;
                }
                case ParticleSystemShapeType.Circle:
                {
                    float phi = ArcAngle(spreadIndex, spreadCount) * Mathf.Deg2Rad;
                    float inner = 1f - thickness;
                    float r01 = Mathf.Sqrt(inner * inner + (1f - inner * inner) * ShapeValue());
                    dir = new Vector3(Mathf.Cos(phi), Mathf.Sin(phi), 0f);
                    pos = dir * (radius * r01);
                    SetShapeUv(0.5f + 0.5f * r01 * dir.x, 0.5f + 0.5f * r01 * dir.y);
                    break;
                }
                case ParticleSystemShapeType.SingleSidedEdge:
                {
                    // Along the edge, the loop modes move 2 × speed units a second (measured).
                    float travel = S.radiusSpeed.Evaluate(0f, 1f) * m_ShapeTime / Mathf.Max(radius, 1e-4f);
                    float u;
                    switch (S.radiusMode)
                    {
                        case ParticleSystemShapeMultiModeValue.Loop: u = Frac(travel); break;
                        case ParticleSystemShapeMultiModeValue.PingPong: u = Mathf.PingPong(travel, 1f); break;
                        case ParticleSystemShapeMultiModeValue.BurstSpread: u = spreadCount > 1 ? spreadIndex / (float)(spreadCount - 1) : 0f; break;
                        default: u = ShapeValue(); break;
                    }
                    if (S.radiusSpread > 0f) u = Mathf.Floor(u / S.radiusSpread) * S.radiusSpread;
                    pos = new Vector3(Mathf.Lerp(-radius, radius, u), 0f, 0f);
                    dir = Vector3.up;
                    SetShapeUv(u, 0f);
                    break;
                }
                case ParticleSystemShapeType.Donut:
                {
                    float phi = ArcAngle(spreadIndex, spreadCount) * Mathf.Deg2Rad;
                    float theta = ShapeValue() * Mathf.PI * 2f;
                    float tubeFraction = Mathf.Lerp(Mathf.Max(0.001f, 1f - thickness), 1f, ShapeValue());
                    float tube = S.donutRadius * tubeFraction;
                    var ring = new Vector3(Mathf.Cos(phi), Mathf.Sin(phi), 0f);
                    dir = ring * Mathf.Cos(theta) + Vector3.forward * Mathf.Sin(theta);
                    pos = ring * radius + dir * tube;
                    SetShapeUv(0.5f + 0.5f * tubeFraction * Mathf.Cos(theta), 0.5f + 0.5f * tubeFraction * Mathf.Sin(theta));
                    break;
                }
                case ParticleSystemShapeType.Rectangle:
                    pos = new Vector3(ShapeValue() - 0.5f, ShapeValue() - 0.5f, 0f);
                    dir = Vector3.forward;
                    SetShapeUv(pos.x + 0.5f, pos.y + 0.5f);
                    break;
                case ParticleSystemShapeType.Mesh:
                case ParticleSystemShapeType.MeshRenderer:
                case ParticleSystemShapeType.SkinnedMeshRenderer:
                case ParticleSystemShapeType.Sprite:
                case ParticleSystemShapeType.SpriteRenderer:
                    SampleMeshShape(out pos, out dir);
                    break;
                default:
                    pos = Vector3.zero;
                    dir = Vector3.forward;
                    break;
            }

            if (measuredModifiers)
            {
                // Unity 6000.0.71f1, tests/projects/particlerandom: both blends use
                // shape coordinates, without normalizing between them. The outward
                // direction uses the basic position, before the separate jitter draw.
                if (!coneDirectionSampled && S.randomDirectionAmount > 0f)
                    dir = Vector3.Lerp(dir, ShapeModifierDirection(), S.randomDirectionAmount);
                if (S.sphericalDirectionAmount > 0f)
                    dir = Vector3.Lerp(dir, pos.normalized, S.sphericalDirectionAmount);
                if (S.randomPositionAmount > 0f)
                    pos += ShapeModifierDirection() * S.randomPositionAmount;
            }
            else if (S.randomPositionAmount > 0f)
                pos += RandomUnitVector() * (S.randomPositionAmount * Mathf.Pow(ShapeValue(), 1f / 3f));

            var rot = Quaternion.Euler(S.rotation);
            var shapeMatrix = Matrix4x4.TRS(S.position, rot, S.scale);
            pos = shapeMatrix.MultiplyPoint3x4(pos);
            var d = shapeMatrix.MultiplyVector(dir);
            dir = d.sqrMagnitude > 1e-12f ? d.normalized : rot * dir;

            if (!measuredModifiers && S.sphericalDirectionAmount > 0f)
            {
                var outward = (pos - S.position).sqrMagnitude > 1e-12f ? (pos - S.position).normalized : dir;
                dir = Vector3.Lerp(dir, outward, S.sphericalDirectionAmount).normalized;
            }
            if (!measuredModifiers && S.randomDirectionAmount > 0f)
            {
                var random = Vector3.Lerp(dir, RandomUnitVector(), S.randomDirectionAmount);
                dir = random.sqrMagnitude > 1e-12f ? random.normalized : dir;
            }
            if (m_Main.scalingMode == ParticleSystemScalingMode.Shape)
                pos = Vector3.Scale(pos, m_GameObject.m_Transform.lossyScale);
        }

        /// <summary>The angle (degrees) around the arc for a new particle, by the arc's mode.</summary>
        float ArcAngle(int index, int count)
        {
            var S = m_Shape;
            float arc = S.arc;
            float angle;
            switch (S.arcMode)
            {
                // Speed is in turns per second, cycling over the arc (measured).
                case ParticleSystemShapeMultiModeValue.Loop:
                    angle = Mathf.Repeat(S.arcSpeed.Evaluate(0f, 1f) * m_ShapeTime * 360f, Mathf.Max(arc, 1e-4f));
                    break;
                case ParticleSystemShapeMultiModeValue.PingPong:
                    angle = Mathf.PingPong(S.arcSpeed.Evaluate(0f, 1f) * m_ShapeTime * 360f, arc);
                    break;
                case ParticleSystemShapeMultiModeValue.BurstSpread:
                    angle = count > 0 ? index / (float)count * arc : 0f;
                    break;
                default:
                    angle = ShapeValue() * arc;
                    break;
            }
            if (S.arcSpread > 0f)
            {
                float spread = S.arcSpread * arc;
                angle = Mathf.Floor(angle / spread) * spread;
            }
            return angle;
        }

        static float Frac(float x) => x - Mathf.Floor(x);

        // Height precedes azimuth in the shared shape stream (ShapeModifierDirection draws
        // them the other way round).
        Vector3 RandomUnitVector()
        {
            float z = ShapeValue() * 2f - 1f;
            return UnitVector(z, ShapeValue() * Mathf.PI * 2f);
        }

        // ------------------------------------------------------------------ updating particles

        /// <summary>What every particle of a step shares.</summary>
        struct StepContext
        {
            public float Nt;
            public Quaternion WorldToSim;
            public Vector3 Gravity;
            public bool HasGravity;
            public Vector3 Center;
            public float NoiseTime;
            public Vector3 NoiseOffset;
            public bool HasNoiseOffset;
            public bool InheritCurrent;
            public bool InheritInitialOverLifetime;
            public bool BirthSubs;
            /// <summary>Whether a parent still emits Birth children in the step its life ends
            /// (releases other than the measured one keep the previous behaviour).</summary>
            public bool BirthsInFinalStep;
            public bool TemporaryLane;
            /// <summary>Simulation to world space and back, for collisions.</summary>
            public Matrix4x4 SimToWorld, WorldToSimMatrix;
        }

        /// <summary>The normalized playback time where a step of <paramref name="dt"/> seconds ends,
        /// at which system-time curves are read (the gravity modifier, the noise scroll speed). A
        /// start delay still left takes its part of the step first, the playback time staying
        /// where it is meanwhile, as in AdvanceEmissionStep (6000.0.71f1, tests/projects/particlegravity
        /// delay/*).</summary>
        float StepEndNt(float dt)
        {
            float duration = Mathf.Max(m_Main.duration, 0.0001f);
            float advance = dt;
            if (m_DelayRemaining > 0f && (m_IsPlaying || m_StopEmitting) && !m_BirthDelayClock)
                advance = Mathf.Max(0f, dt - m_DelayRemaining);
            float endTime = m_Time + advance;
            if (m_Main.loop) endTime %= duration;
            return Mathf.Clamp01(endTime / duration);
        }

        /// <param name="dt">The step's length: system-time curves are read where it ends (measured
        /// for the gravity modifier, as for the noise scroll speed).</param>
        StepContext MakeContext(float dt = 0f)
        {
            var c = new StepContext();
            c.Nt = StepEndNt(dt);
            c.WorldToSim = WorldToSimulationRotation();
            c.HasGravity = m_Main.gravityModifier.mode != ParticleSystemCurveMode.Constant || m_Main.gravityModifier.scalar != 0f;
            bool simWorld = m_Main.simulationSpace == ParticleSystemSimulationSpace.World;
            if (c.HasGravity)
            {
                // Into simulation space with its scale: local space divides by the scaling mode's
                // emitter scale, custom space by the custom transform's (measured).
                var gravityWorld = SourceGravity(m_Main.gravitySource);
                c.Gravity = simWorld ? gravityWorld : SimulationToWorld().inverseDoublePrecision.MultiplyVector(gravityWorld);
            }
            c.Center = simWorld ? m_GameObject.m_Transform.position : Vector3.zero;
            if (m_Main.simulationSpace == ParticleSystemSimulationSpace.Custom && m_Main.customSimulationSpace != null)
                c.Center = m_Main.customSimulationSpace.InverseTransformPoint(m_GameObject.m_Transform.position);
            c.InheritCurrent = m_InheritVelocity.enabled && m_InheritVelocity.mode == ParticleSystemInheritVelocityMode.Current && simWorld;
            c.InheritInitialOverLifetime = m_InheritVelocity.enabled && m_InheritVelocity.mode == ParticleSystemInheritVelocityMode.Initial
                && InheritsOverLifetime(m_InheritVelocity.curve.mode);
            c.NoiseTime = m_NoiseScroll;
            c.BirthSubs = m_SubEmitters.enabled && HasSubEmitters(ParticleSystemSubEmitterType.Birth);
            c.BirthsInFinalStep = !Compat.ParticleBirthStepsMeasured;
            if (m_Collision.enabled || c.BirthSubs)
                c.SimToWorld = SimulationToWorld();
            if (m_Collision.enabled)
            {
                c.WorldToSimMatrix = c.SimToWorld.inverseDoublePrecision;
                if (m_Collision.type == ParticleSystemCollisionType.Planes) PrepareCollisionPlanes(c.WorldToSimMatrix, simWorld);
            }
            return c;
        }

        /// <summary>Ages and moves the particles by a step; a particle whose remaining lifetime drops
        /// below zero dies (Unity keeps one at exactly zero until the next step).
        /// <para>Every particle in the buffer at the start of the step is updated in its own slot
        /// before any death is compacted, so the four-lane module samples (randomized force lanes,
        /// the speed modifier's group seed) never depend on which particles die. A carrier of a
        /// fading trail still occupies its lane. The dead then leave by
        /// <see cref="RemoveDeadSlots"/> (6000.0.71f1, particlerandom model/death/).</para></summary>
        void UpdateParticles(float dt)
        {
            if (m_Count == 0) return;
            if (m_ProceduralPrewarm)
            {
                AgeProcedurally(dt);
                return;
            }
            bool deathSubs = m_SubEmitters.enabled && HasSubEmitters(ParticleSystemSubEmitterType.Death);
            int count = m_Count;
            bool anyDead = false;
            if (m_BatchStepApplied)
            {
                m_BatchStepApplied = false;
                uint batchBits = m_BatchResultBits;
                m_BatchResultBits = 0;
                FinishNativeStep(dt, count, m_SlotMarks, batchBits, out anyDead);
                if (anyDead) RemoveDeadSlots(0, deathSubs ? DeadSlotRemoval.DeathWithSubEmitters : DeadSlotRemoval.Death);
                return;
            }
            var marks = SlotMarks(count);
            if (TryStepParticlesNative(dt, count, marks, deathSubs, out anyDead))
            {
                if (anyDead) RemoveDeadSlots(0, deathSubs ? DeadSlotRemoval.DeathWithSubEmitters : DeadSlotRemoval.Death);
                return;
            }
            BeginRayPass(0, count);
            for (int i = 0; i < count; i++)
            {
                BeginModuleSample(i, m_Particles[i].m_RandomSeed);
                if (m_Particles[i].IsTrailCarrier)
                {
                    // It stays at rest until its trail is spent, then leaves with this step's dead.
                    if (CarriedTrailSpent(m_Particles[i].m_TrailId)) { marks[i] = SlotMark.Dead; anyDead = true; }
                    continue;
                }
                // A particle a trigger killed in the previous update dies now, without ageing again,
                // like one whose life ran out exactly at the end of that update.
                bool killed = (m_Particles[i].m_Flags & Particle.FlagKilled) != 0;
                float ageBefore = 0f;
                if (deathSubs)
                {
                    // Integrate's first action; its lifetime curves use the age before the step.
                    if (!killed && (m_Particles[i].m_Flags & Particle.FlagAgeInitialized) == 0) m_Particles[i].InitializeAge();
                    ageBefore = m_Particles[i].Age01;
                }
                bool agedOut = false;
                m_IntegrateSlot = m_RingSlot = i;
                if (!killed && Integrate(ref m_Particles[i], dt, ref m_Context, true, out agedOut)) continue;
                marks[i] = SlotMark.Dead;
                anyDead = true;
                if (deathSubs)
                {
                    // Its Death sub-emitters fire where the whole step's movement takes it, not where
                    // its life ran out (6000.0.71f1 trigger lifetime natural/trigger_death_child and
                    // broad sub_emitters_child: .46 at 2/s with .013 s left of a .025 s step emits at
                    // .51; killed at .51, it emits at .56 in the next step; the broad parent dying in
                    // the first of two steps emits at 1.05). Only the event's position moves: the
                    // particle itself, its trail and what children inherit from it stay as they were.
                    // The movement uses this slot's module samples, so it is taken now.
                    var end = m_Particles[i];
                    if (killed || agedOut) Move(ref end, dt, ref m_Context, ageBefore, out _);
                    m_SlotPoints[i] = end.m_Position;
                }
            }
            // The step's collision pass answers its hits once all particles moved.
            m_IntegrateSlot = m_RingSlot = -1;
            FlushCollisions(m_Context);
            // Death sub-emitters fire while the dead leave; a cycle back to this system can
            // append particles, which RemoveDeadSlots treats as alive.
            if (anyDead) RemoveDeadSlots(0, deathSubs ? DeadSlotRemoval.DeathWithSubEmitters : DeadSlotRemoval.Death);
        }

        /// <summary>Advances one particle by <paramref name="dt"/>; false when it dies. The lifetime
        /// curves are evaluated at the particle's age before the step (measured: velocity over
        /// lifetime moves a newborn not at all in its first step). <paramref name="existing"/>: the
        /// particle was alive before this update (false for a newborn being emitted).</summary>
        bool Integrate(ref Particle p, float dt, ref StepContext c, bool existing = false) => Integrate(ref p, dt, ref c, existing, out _);

        /// <summary>A particle a collision or trigger kills in a step: a newborn is not added
        /// (false); an existing one keeps its moved state at zero remaining lifetime for the next
        /// update to remove (see Integrate).</summary>
        static bool EndLifeInStep(ref Particle p, bool existing)
        {
            if (!existing) return false;
            p.m_AgePercent = 100f;
            p.m_Lifetime = 0f;
            p.m_Flags |= Particle.FlagKilled;
            return true;
        }

        /// <summary>As above; <paramref name="agedOut"/>: it died because its life ran out in this
        /// step, before it moved (not in a collision).</summary>
        bool Integrate(ref Particle p, float dt, ref StepContext c, bool existing, out bool agedOut)
        {
            agedOut = false;
            if ((p.m_Flags & Particle.FlagAgeInitialized) == 0) p.InitializeAge();
            float age = p.Age01;
            p.m_CustomAge = age;
            float ageBefore = p.m_StartLifetime - p.m_Lifetime;
            // Collisions and triggers see the size a particle had where its previous step ended (a
            // newborn's where its first step ends, below): the sizes are updated after them.
            bool events = !c.TemporaryLane && (m_Collision.enabled || m_Trigger.enabled);
            var eventSize = events && existing ? CurrentSize3D(ref p) : default;
            // Native stores age in percent, not a repeatedly subtracted remaining lifetime.
            // Exact boundaries such as .5 seconds in .025 steps otherwise die one step early.
            if (p.m_AgePercent <= 100f)
                p.m_AgePercent = Mathf.Min(p.m_AgePercent + p.m_InvStartLifetime * (dt * 100f), 100.00000762939453f);
            p.ExportLifetime();
            var ring = m_Main.ringBufferMode;
            // Only the ring's own slots loop; a particle in the overflow past the maximum (after a
            // start batch) ends its life (6000.0.71f1, tests/projects/particlerandom ring/loop/short).
            if (ring == ParticleSystemRingBufferMode.LoopUntilReplaced && p.m_StartLifetime > 0f
                && (m_RingSlot < 0 || m_RingSlot < m_Main.maxParticles))
            {
                var range = m_Main.ringBufferLoopRange;
                float start = Mathf.Clamp01(Mathf.Min(range.x, range.y)), end = Mathf.Clamp01(Mathf.Max(range.x, range.y));
                if (end > start && p.Age01 >= end)
                {
                    p.m_AgePercent = start * 100f;
                    p.ExportLifetime();
                }
            }
            if (p.m_AgePercent > 100f)
            {
                if (ring != ParticleSystemRingBufferMode.PauseUntilReplaced)
                {
                    agedOut = true;
                    return false;
                }
                p.m_AgePercent = 100f;
                p.m_Lifetime = 0f;
                return true;
            }
            var before = p.m_Position;
            float speedModifier = Move(ref p, dt, ref c, age, out var moving);
            // The step's rotation comes before collisions and triggers, so a Collision or Trigger
            // sub-emitter inherits the parent's rotation at the end of the step (6000.0.71f1,
            // particlerender inherit/collision/rotation, inherit/trigger/rotation); it depends only
            // on the age and the velocity the particle moved with.
            if (m_Rotation.enabled || m_RotationBySpeed.enabled) p.m_AngularVelocity = AngularVelocity(in p, age, moving);
            p.m_Rotation += p.m_AngularVelocity * dt;
            if (events && !existing) eventSize = CurrentSize3D(ref p);
            bool deferred = false;
            if (events && m_Collision.enabled && !Collide(ref p, eventSize, moving * speedModifier, dt, speedModifier, c, out deferred))
                return EndLifeInStep(ref p, existing);
            if (deferred)
            {
                // Its step goes on once the collision pass answers the hit (FlushCollisions).
                CompletePendingCollision(ageBefore, before, existing, c.BirthSubs, c.BirthsInFinalStep, eventSize);
                return true;
            }
            if (events && m_Trigger.enabled && !Trigger(ref p, eventSize))
            {
                // A newborn killed while it is emitted is never added (measured: none is
                // reported, even in a call's last step). An existing particle's life ends
                // here: it keeps its moved state with zero remaining lifetime, and the next
                // update removes it (measured for triggers: killed in a call's last internal
                // step it is reported at lifetime 0, killed in an earlier one it is gone; for
                // collisions, tests/projects/particletrails pp/collision: reported at lifetime 0
                // with its bounced velocity, then left at rest carrying its fading trail). The
                // rest of this update still skips it, as before.
                return EndLifeInStep(ref p, existing);
            }

            // A particle whose life ends exactly at the end of this step (kept at zero life until
            // the next) emits no Birth children in it, as one that dies inside it (6000.0.71f1,
            // tests/projects/particlerender birthstart/deathtie05 and deathin05, subcull/*).
            if (c.BirthSubs && (p.m_AgePercent < 100f || c.BirthsInFinalStep)) BirthSubEmitters(ref p, ageBefore, p.m_StartLifetime - p.m_Lifetime, dt, before, in c.SimToWorld);
            return true;
        }

        /// <summary>The angular velocity the rotation modules give a particle at normalized age
        /// <paramref name="age"/> moving with <paramref name="moving"/> (GetParticles reports it).</summary>
        Vector3 AngularVelocity(in Particle p, float age, Vector3 moving)
        {
            uint seed = p.m_RandomSeed;
            var RO = m_Rotation;
            var RS = m_RotationBySpeed;
            var w = Vector3.zero;
            if (RO.enabled)
            {
                float r = ModuleValue(seed, 1793934638u);
                w += RO.separateAxes ? new Vector3(RO.x.Evaluate(age, r), RO.y.Evaluate(age, r), RO.z.Evaluate(age, r)) : new Vector3(0f, 0f, RO.z.Evaluate(age, r));
            }
            if (RS.enabled)
            {
                float s = Mathf.InverseLerp(RS.range.x, RS.range.y, moving.magnitude);
                float r = ModuleValue(seed, 3737431713u);
                w += RS.separateAxes ? new Vector3(RS.x.Evaluate(s, r), RS.y.Evaluate(s, r), RS.z.Evaluate(s, r)) : new Vector3(0f, 0f, RS.z.Evaluate(s, r));
            }
            return (p.m_Flags & Particle.FlagFlipRotation) != 0 ? -w : w;
        }

        /// <summary>The velocity modules and one step's movement: sets the particle's velocity,
        /// animated velocity and position, with the lifetime curves at <paramref name="age"/>. Returns
        /// the speed modifier; <paramref name="moving"/> is the whole velocity it moved with.</summary>
        float Move(ref Particle p, float dt, ref StepContext c, float age, out Vector3 moving)
        {
            uint seed = p.m_RandomSeed;
            var v = p.m_Velocity;
            var V = m_Velocity;
            var F = m_Force;

            if (c.HasGravity)
                v += c.Gravity * (m_Main.gravityModifier.Evaluate(c.Nt, ModuleValue(seed, 3803694019u)) * dt);

            if (m_ExternalForces.enabled)
                ApplyForceFields(ref p, ref v, age, c.WorldToSim, dt);

            if (F.enabled)
            {
                // The axes are evaluated in the first axis' mode: a constant reads a curve's
                // multiplier (a module stores one scalar for both).
                var random = F.randomized ? m_ForceSamples[m_ModuleLane] : ModuleVector(seed, 306581307u);
                var mode = F.x.mode;
                var f = new Vector3(InMode(F.x, mode).Evaluate(age, random.x), InMode(F.y, mode).Evaluate(age, random.y), InMode(F.z, mode).Evaluate(age, random.z));
                v += ModuleToSimulation(f, F.space, c.WorldToSim) * dt;
            }

            var animated = Vector3.zero;
            float speedModifier = 1f;
            if (V.enabled)
            {
                if (V.x.mode == V.y.mode && V.y.mode == V.z.mode)
                {
                    var random = ModuleVector(seed, 3774601268u);
                    var lin = new Vector3(V.x.Evaluate(age, random.x), V.y.Evaluate(age, random.y), V.z.Evaluate(age, random.z));
                    if (lin != Vector3.zero) animated += ModuleToSimulation(lin, V.space, c.WorldToSim);
                }
                else ReportOncePerPass("Particle Velocity curves must all be in the same mode");
                speedModifier = V.speedModifier.Evaluate(age, ModuleValue(m_ModuleGroupSeed, 3129089844u));
                var orbitRandom = ModuleVector(seed, 3509140396u);
                var orbital = Vector3.zero;
                if (V.orbitalX.mode == V.orbitalY.mode && V.orbitalY.mode == V.orbitalZ.mode)
                    orbital = new Vector3(V.orbitalX.Evaluate(age, orbitRandom.x), V.orbitalY.Evaluate(age, orbitRandom.y), V.orbitalZ.Evaluate(age, orbitRandom.z));
                else ReportOncePerPass("Particle Orbital Velocity curves must all be in the same mode");
                float radial = V.radial.Evaluate(age, ModuleValue(seed, 3400765981u));
                if ((orbital != Vector3.zero || radial != 0f) && dt > 1e-5f)
                {
                    // The offset from the center turns by orbital × dt and moves out by radial × dt
                    // (both times the speed modifier); the velocity reported is that movement over
                    // the step without the modifier (measured exactly).
                    var offset = new Vector3(V.orbitalOffsetX.Evaluate(age, orbitRandom.x), V.orbitalOffsetY.Evaluate(age, orbitRandom.y), V.orbitalOffsetZ.Evaluate(age, orbitRandom.z));
                    var rel = p.m_Position - (c.Center + offset);
                    float scaled = dt * speedModifier;
                    var turned = orbital != Vector3.zero ? Quaternion.Euler(orbital * (scaled * Mathf.Rad2Deg)) * rel : rel;
                    if (radial != 0f && turned.sqrMagnitude > 1e-12f) turned += turned.normalized * (radial * scaled);
                    if (speedModifier != 0f) animated += (turned - rel) / scaled;
                }
            }
            if (m_Noise.enabled) animated += NoiseVelocity(ref p, age, c.NoiseTime, dt);
            if (c.InheritCurrent)
                animated += m_EmitterVelocity * m_InheritVelocity.curve.Evaluate(age, ModuleValue(seed, InheritVelocitySalt));
            else if (c.InheritInitialOverLifetime)
                animated += p.m_InheritedVelocity * m_InheritVelocity.curve.Evaluate(age, ModuleValue(seed, InheritVelocitySalt));

            // The limit applies to the whole velocity and takes the excess off the particle's own.
            if (m_LimitVelocity.enabled) LimitVelocity(ref v, animated, ref p, age, c.WorldToSim, dt);
            p.m_Velocity = v;

            p.m_AnimatedVelocity = animated;
            moving = v + animated;
            p.m_Position += moving * (speedModifier * dt);
            return speedModifier;
        }

        /// <summary>The module salts of the Inherit Velocity and Lifetime by Emitter Speed random
        /// values (6000.0.71f1, tests/projects/particlerandom inherit/*, lbes/*).</summary>
        const uint InheritVelocitySalt = 3401255u, LifetimeByEmitterSpeedSalt = 3401256u;
        /// <summary>Whether Inherit Velocity's Initial mode applies its curve over the particle's
        /// life (curve modes) instead of once at birth (constant modes).</summary>
        static bool InheritsOverLifetime(ParticleSystemCurveMode mode) =>
            mode == ParticleSystemCurveMode.Curve || mode == ParticleSystemCurveMode.TwoCurves;

        /// <summary>The smallest factor Lifetime by Emitter Speed applies, the startLifetime
        /// setter's floor (6000.0.71f1: a factor of 0 leaves no particle past its first step,
        /// tests/projects/particlerandom lbes/zero; the value itself is not observable there).</summary>
        const float MinLifetimeByEmitterSpeedScale = 0.0001f;

        /// <summary>Lifetime by Emitter Speed's factor of a new particle's lifetime: the curve at the
        /// emitter speed's place in the range (clamped to [0, 1]), at least
        /// <see cref="MinLifetimeByEmitterSpeedScale"/>; 1 when the module is off.</summary>
        float LifetimeByEmitterSpeedScale(uint seed)
        {
            var L = m_LifetimeByEmitterSpeed;
            if (!L.enabled) return 1f;
            var range = L.range;
            float span = range.y - range.x;
            // The range maps to [0, 1] as speed·scale + offset; a range narrower than
            // InverseLerpMinSpan keeps its start as the scale, so a speed past an empty range
            // reads 1 (6000.0.71f1, tests/projects/particlerandom lbes/degenerate).
            float scale = Mathf.Abs(span) > InverseLerpMinSpan ? 1f / span : range.x;
            float offset = -(range.x * scale);
            float s = Mathf.Clamp01(m_EmitterVelocity.magnitude * scale + offset);
            return Mathf.Max(L.curve.Evaluate(s, ModuleValue(seed, LifetimeByEmitterSpeedSalt)), MinLifetimeByEmitterSpeedScale);
        }

        /// <summary>The smallest range span Lifetime by Emitter Speed divides by.</summary>
        const float InverseLerpMinSpan = 1e-9f;

        static ModuleCurve InMode(ModuleCurve curve, ParticleSystemCurveMode mode)
        {
            curve.mode = mode;
            return curve;
        }

        void ReportOncePerPass(string message)
        {
            if (m_Newborn)
            {
                if (m_LoggedNewbornError) return;
                m_LoggedNewbornError = true;
            }
            else
            {
                if (m_LoggedUpdateError) return;
                m_LoggedUpdateError = true;
            }
            Debug.LogError(message);
        }

        bool m_LoggedUpdateError;

        /// <summary>Speed limit, dampen and drag. Above the limit the excess decays by (1 − dampen)
        /// every 1/30 s; drag slows by drag × (π r² of the particle) × (its speed) per second, as
        /// enabled (measured).</summary>
        void LimitVelocity(ref Vector3 v, Vector3 animated, ref Particle p, float age, Quaternion worldToSim, float dt)
        {
            var L = m_LimitVelocity;
            uint seed = p.m_RandomSeed;
            float r = ModuleValue(seed, 322376503u);
            float dampen = Mathf.Clamp01(L.dampen);
            float keep = dampen >= 1f ? 0f : Mathf.Pow(1f - dampen, dt * 30f);
            var total = v + animated;
            if (L.separateAxes)
            {
                var random = ModuleVector(seed, 322376503u);
                var limits = new Vector3(L.limitX.Evaluate(age, random.x), L.limitY.Evaluate(age, random.y), L.limitZ.Evaluate(age, random.z));
                // Limits are given in the module's space.
                bool convert = L.space == ParticleSystemSimulationSpace.World != (m_Main.simulationSpace == ParticleSystemSimulationSpace.World);
                var toModule = L.space == ParticleSystemSimulationSpace.World ? Quaternion.Inverse(worldToSim) : worldToSim;
                var local = convert ? toModule * total : total;
                for (int a = 0; a < 3; a++)
                {
                    float lim = Mathf.Abs(limits[a]);
                    float comp = local[a];
                    if (Mathf.Abs(comp) > lim) local[a] = Mathf.Sign(comp) * (lim + (Mathf.Abs(comp) - lim) * keep);
                }
                total = convert ? Quaternion.Inverse(toModule) * local : local;
            }
            else
            {
                float lim = Mathf.Abs(L.limit.Evaluate(age, r));
                float speed = total.magnitude;
                if (speed > lim && speed > 0f) total *= (lim + (speed - lim) * keep) / speed;
            }
            float drag = L.drag.Evaluate(age, ModuleValue(seed, 2792948374u));
            if (drag > 0f)
            {
                if (L.multiplyDragByParticleSize)
                {
                    var size = CurrentSize3D(ref p);
                    float radius = Mathf.Max(size.x, Mathf.Max(size.y, size.z)) * 0.5f;
                    drag *= Mathf.PI * radius * radius;
                }
                if (L.multiplyDragByParticleVelocity) drag *= total.magnitude;
                total *= Mathf.Max(0f, 1f - drag * dt);
            }
            v = total - animated;
        }

        // ------------------------------------------------------------------ noise

        // ------------------------------------------------------------------ sub-emitters

        bool HasSubEmitters(ParticleSystemSubEmitterType type)
        {
            foreach (var e in m_SubEmitters.emitters)
                if (e.type == type && e.system != null) return true;
            return false;
        }

        void TriggerSubEmitters(ParticleSystemSubEmitterType type, ref Particle parent)
        {
            var emitters = m_SubEmitters.emitters;
            for (int i = 0; i < emitters.Count; i++)
            {
                var e = emitters[i];
                if (e.type != type || FiredEarlier(emitters, i)) continue;
                TriggerSubEmitterAt(e, ref parent);
            }
        }

        /// <summary>Whether an earlier slot of the same type already emits from the same child: a
        /// child in two Death slots emits once, from the first slot (6000.0.71f1 subemitters
        /// death/two_slots; different children both emit, death/two_children).</summary>
        static bool FiredEarlier(System.Collections.Generic.List<SubEmitter> emitters, int index)
        {
            var e = emitters[index];
            if (e.system == null) return false;
            for (int j = 0; j < index; j++)
                if (emitters[j].type == e.type && emitters[j].system == e.system) return true;
            return false;
        }

        /// <summary>A Death sub-emitter, or one triggered from script (Manual): the child emits its
        /// first burst at the particle, along the particle's direction of travel.
        /// <paramref name="fromScript"/>: TriggerSubEmitter called by a script, outside the
        /// particle update.</summary>
        void TriggerSubEmitterAt(SubEmitter sub, ref Particle parent, bool fromScript = false)
        {
            var child = sub.system;
            if (child == null || child == this || child.m_GameObject == null) return;
            if (sub.emitProbability <= 0f || sub.emitProbability < 1f && ModuleValue(parent.m_RandomSeed, 1520730008u) > sub.emitProbability) return;
            int count = child.EventBurstCount(parent.m_RandomSeed, EventSeed);
            if (count <= 0) return;
            if (m_Prewarming)
            {
                if (PrewarmKeeps(child)) child.EmitFromParent(this, ref parent, sub.properties, count, 0f, eventEmission: true);
                return;
            }
            if (ParticleSystemManager.Updating)
                ParticleSystemManager.HoldEventEmission(new ParticleSystemManager.EventEmission
                {
                    child = child, parentSystem = this, parent = parent, properties = sub.properties, count = count,
                });
            else child.EmitFromParent(this, ref parent, sub.properties, count, 0f, eventEmission: true, keepSpent: fromScript,
                eventCatchup: fromScript ? -1f : EventCatchup, scriptTriggered: fromScript);
        }

        /// <summary>The catch-up of a Death, Collision or Trigger child a Simulate step emits: the
        /// call time left at the start of the step, in steps of Time.fixedDeltaTime as a Birth
        /// child's (see <see cref="CatchUp"/>), the child having advanced its own particles before
        /// (6000.0.71f1, tests/projects/subemitters death/*, timing/*: ages 0.1, 0.06, 0.04 and
        /// 0.02 s for deaths in the four 0.025 s steps of a 0.1 s call, 0.1, 0.07, 0.05 and 0.02 s
        /// with a fixed timestep of 0.01; event/collision/*, event/trigger/*: the same ages).
        /// Unlike a Birth emission, none is skipped when that time reaches the child's start
        /// lifetime: such children are made and die in the catch-up (unmeasured for these types).
        /// None outside Simulate.</summary>
        float EventCatchup => m_SimulatingBirths ? m_BirthCallRemaining : -1f;

        /// <summary>A Death, Collision or Trigger emission the frame's update held (see
        /// ParticleSystemManager): emitted now, after the update pass, and the child plays the
        /// particles it received. Children an InheritLifetime leaves at zero life stay until the
        /// child's next update, as from a script (6000.0.71f1, particlerender inherit/death/lifetime:
        /// counted at the frame's end, gone after the next).</summary>
        internal void EmitEventNow(ParticleSystem parentSystem, ref Particle parent, ParticleSystemSubEmitterProperties properties, int count)
        {
            EmitFromParent(parentSystem, ref parent, properties, count, 0f, eventEmission: true, keepSpent: true);
            if (m_Count > 0 && !m_IsPlaying)
            {
                m_IsPlaying = true;
                m_StopEmitting = true;
            }
        }

        /// <summary>Inside a prewarm, event (Death, Collision, Trigger) children come at once, not
        /// aged by the rest of the call, and only while the call time left at the step's start is
        /// below the child's longest start lifetime, as Birth children (6000.0.71f1, particlerender
        /// prewarm/death; Collision and Trigger follow it, unmeasured).</summary>
        bool PrewarmKeeps(ParticleSystem child) => m_BirthCallRemaining < child.m_PrewarmLifetime;

        /// <summary>A Birth emission the frame's update held (see ParticleSystemManager): its
        /// children are emitted now with the ages they reach at the end of the frame, and the
        /// child plays the particles it received.</summary>
        internal void EmitBirthNow(ParticleSystem parentSystem, ref Particle parent, ParticleSystemSubEmitterProperties properties, int count,
            in BirthEmission first, System.Collections.Generic.List<BirthEmission> requests)
        {
            // No catch-up: the held ages already end at the end of the frame.
            EmitFromParent(parentSystem, ref parent, properties, count, first.age, birthCatchup: 0f, birthSpacing: first.spacing,
                birthVelocity: first.velocity, birthRequests: requests);
            if (m_Count > 0 && !m_IsPlaying)
            {
                m_IsPlaying = true;
                m_StopEmitting = true;
            }
        }

        /// <summary>How many particles a Death, Manual, Collision or Trigger sub-emitter's child
        /// emits for one parent particle. SubEmittersModule.death0 and collision0 (6000.0): the
        /// sub-emitter "uses the first set of emission burst properties ... If the system does not
        /// contain burst properties, then the system emits nothing; if the system contains more than
        /// one set of burst properties, then it ignores the additional properties." Measured in
        /// 6000.0.71f1 (subemitters probe) for Death and for TriggerSubEmitter on Manual and Death
        /// slots: the first burst in the list (not the earliest), at once, whatever its time; its count
        /// once (cycles, also infinite ones, and the interval are ignored); its probability applies;
        /// the child's Emission module may be disabled. Collision and Trigger follow the same rule
        /// (unmeasured).</summary>
        int EventBurstCount(uint parentSeed, uint eventSeed)
        {
            var bursts = m_Emission.bursts;
            if (bursts.Count == 0) return 0;
            var burst = bursts[0];
            var random = ModuleRandom(parentSeed, eventSeed);
            if (burst.probability <= 0f || burst.probability < 1f && random.NextValue() >= burst.probability) return 0;
            return BurstCount(burst.m_Count, 0f, ref random);
        }

        // Rates precede bursts in one measured Birth initialization batch. Each part
        // keeps its own age and origin while sharing the start-sample advancement.
        internal struct BirthEmission
        {
            internal int count;
            internal float age, spacing;
            internal Vector3 position, velocity;
        }

        /// <summary>Birth sub-emitters emit with their own rate and bursts over the parent particle's life.
        /// The measured emission intervals, ages and origins (particlerandom, Simulate) hold in the
        /// frame's update too, without Simulate's catch-up: a child due a time before the end of
        /// its parent's internal step has that age at the end of the frame, also when a later
        /// internal step of the same frame follows (6000.0.71f1, tests/projects/particlerender
        /// birthstart/play05 frame 11; subcull/*: a rate that reaches a whole particle exactly at a
        /// step's end). Played children are emitted after every system has updated, as Death
        /// children are, so the update order does not age them again (birthstart/order02).</summary>
        /// <summary>How close (in births) a Birth child's rate count at the end of a non-looping
        /// child's duration must come to a whole count for that birth to count as due exactly at
        /// the end: float noise of the summed step intervals, far below one birth.</summary>
        const float BirthEndTie = 1e-4f;

        static int TakeBirthCount(ref float accumulator, bool endsAtDuration)
        {
            int count;
            if (endsAtDuration)
            {
                float whole = Mathf.Round(accumulator);
                if (Mathf.Abs(accumulator - whole) <= BirthEndTie) accumulator = whole;
                count = Math.Max(0, (int)Math.Ceiling(accumulator) - 1);
            }
            else count = (int)accumulator;
            accumulator -= count;
            return count;
        }

        void DispatchBirthEmission(ParticleSystem child, ref Particle parent, ParticleSystemSubEmitterProperties properties,
            int count, in BirthEmission first, System.Collections.Generic.List<BirthEmission> requests, bool held)
        {
            if (held)
            {
                var birth = parent;
                birth.m_Position = first.position;
                ParticleSystemManager.HoldBirthEmission(child, this, ref birth, properties, count, first, requests);
            }
            else if (m_SimulatingBirths)
            {
                var birth = parent;
                birth.m_Position = first.position;
                child.EmitFromParent(this, ref birth, properties, count, first.age,
                    birthCatchup: m_BirthCallRemaining, birthSpacing: first.spacing,
                    birthVelocity: first.velocity, birthRequests: requests);
            }
            else child.EmitFromParent(this, ref parent, properties, count, 0f);
        }

        void BirthSubEmitters(ref Particle parent, float ageBefore, float ageAfter, float dt, Vector3 positionBefore, in Matrix4x4 simToWorld)
        {
            bool held = !m_SimulatingBirths && ParticleSystemManager.Updating && Compat.ParticleBirthStepsMeasured;
            bool intervals = m_SimulatingBirths || held;
            bool firstBirth = ageBefore <= 0f && (!intervals || (parent.m_Flags & Particle.FlagBirthBurstsDone) == 0);
            // Reconstruct the previous endpoint in the stored percent clock, then
            // divide both normalized endpoints by inverse lifetime. Subtracting
            // exported remaining seconds loses boundary bits before rate scaling.
            if (intervals && float.IsFinite(ageBefore) && float.IsFinite(ageAfter)
                && ageAfter >= ageBefore && parent.m_InvStartLifetime > 0f)
            {
                ageAfter = (parent.m_AgePercent * .01f) / parent.m_InvStartLifetime;
                ageBefore = ((parent.m_AgePercent - parent.m_InvStartLifetime * (dt * 100f)) * .01f)
                    / parent.m_InvStartLifetime;
            }
            int slot = 0;
            foreach (var e in m_SubEmitters.emitters)
            {
                if (e.type != ParticleSystemSubEmitterType.Birth) continue;
                var child = e.system;
                if (child == null || child == this || child.m_GameObject == null) { slot++; continue; }
                if (e.emitProbability <= 0f || e.emitProbability < 1f && ModuleValue(parent.m_RandomSeed, 1520730008u) > e.emitProbability) { slot++; continue; }
                float age01 = parent.Age01;
                int n = 0;
                float birthAge = 0f, spacing = 0f;
                BirthEmission firstEmission = default;
                var batch = m_BirthBatch;
                batch.Clear();
                var travel = dt > 0f ? (parent.m_Position - positionBefore) / dt : Vector3.zero;
                // The child's own Emission module being disabled does not matter: its rate and
                // bursts still drive Birth emission (6000.0.71f1, particlerender
                // birthstart/disabled*, Play and Simulate; Death children, subemitters probe).
                var emissionRandom = ModuleRandom(parent.m_RandomSeed, PlaybackSeed);
                // The measured percent-clock endpoints retain rate boundary bits.
                // The first interval cannot precede the newborn's integration span.
                // Infinite lifetimes and a ring's age rewind have no such interval;
                // retain their existing integration-delta path until measured.
                bool useInterval = intervals && float.IsFinite(ageBefore)
                    && float.IsFinite(ageAfter) && ageAfter >= ageBefore;
                float delay = useInterval ? Mathf.Max(0f,
                    child.m_Main.startDelay.Evaluate(0f, ModuleValue(child.PlaybackSeed, 0u))) : 0f;
                float from = Mathf.Max(0f, ageBefore - delay);
                float to = Mathf.Max(0f, ageAfter - delay);
                if (!child.m_Main.loop)
                {
                    from = Mathf.Min(from, child.m_Main.duration);
                    to = Mathf.Min(to, child.m_Main.duration);
                }
                float emissionDt = useInterval ? to - from : dt;
                if (useInterval && firstBirth) emissionDt = Mathf.Min(emissionDt, dt);
                float tail = useInterval ? Mathf.Max(0f, ageAfter - delay - to) : 0f;
                // A non-looping child's duration ends its rate exclusively, as a loop's end: a
                // birth due exactly there is not emitted, in Play, Simulate and prewarm alike
                // (6000.0.71f1, particlerender birthstart/childdur*: a 1 s child at 10/s under a
                // parent living 1.5 s emits nine). The step's summed intervals can land a hair
                // above that whole count, which still counts as due at the end.
                bool endsAtDuration = useInterval && !child.m_Main.loop && ageAfter - delay >= child.m_Main.duration;
                ref float accumulator = ref (slot == 0 ? ref parent.m_EmitAccumulator0 : ref parent.m_EmitAccumulator1);
                // Rate over distance precedes rate over time and shares the parent particle's
                // per-slot accumulator (6000.0.71f1, tests/projects/subemitters birth/distance/*).
                // A zero scalar skips evaluation without drawing from emissionRandom. Curve modes
                // evaluate at 0 for looping children and at to / duration for non-looping children;
                // world speed and birth-position back-interpolation use the particle's velocity
                // before VelocityOverLifetime.speedModifier.
                var distCurve = child.m_Emission.rateOverDistance;
                if (distCurve.scalar != 0f)
                {
                    float distT = child.m_Main.loop ? 0f : (child.m_Main.duration > 0f ? to / child.m_Main.duration : 0f);
                    float distRate = Mathf.Max(0f, distCurve.Evaluate(distT, emissionRandom.NextValue()));
                    var simVelocity = parent.m_Velocity + parent.m_AnimatedVelocity;
                    float worldSpeed = m_Main.simulationSpace == ParticleSystemSimulationSpace.World
                        ? simVelocity.magnitude
                        : simToWorld.MultiplyVector(simVelocity).magnitude;
                    float toEmit = distRate * emissionDt * worldSpeed;
                    if (toEmit > 0f)
                    {
                        accumulator += toEmit;
                        int distCount = TakeBirthCount(ref accumulator, endsAtDuration);
                        if (distCount > 0)
                        {
                            float distRemainder = accumulator;
                            float distSpacing = toEmit < 1e-4f ? 1f : 1f / toEmit;
                            float distAge = Mathf.Clamp(distRemainder * distSpacing, 1e-6f, 1f) * emissionDt + tail;
                            var distEmission = new BirthEmission
                            {
                                count = distCount,
                                age = distAge,
                                spacing = -distSpacing * emissionDt,
                                velocity = simVelocity,
                                position = parent.m_Position - simVelocity * distAge,
                            };
                            DispatchBirthEmission(child, ref parent, e.properties, distCount, distEmission, null, held);
                        }
                    }
                }
                float rate = child.m_Emission.rateOverTime.Evaluate(age01, emissionRandom.NextValue());
                accumulator += rate * emissionDt;
                n = TakeBirthCount(ref accumulator, endsAtDuration);
                if (n > 0 && rate > 0f)
                {
                    float remainder = accumulator;
                    birthAge = remainder / rate + tail;
                    spacing = -1f / rate;
                    firstEmission = new BirthEmission { count = n, age = birthAge, spacing = spacing, velocity = travel,
                        position = Vector3.LerpUnclamped(positionBefore, parent.m_Position, dt > 0f ? 1f - birthAge / dt : 0f) };
                }
                foreach (var burst in child.m_Emission.bursts)
                {
                    float at = burst.m_Time;
                    bool first = firstBirth && at <= 0f;
                    if ((first || (at > ageBefore && at <= ageAfter)) &&
                        (burst.probability >= 1f || burst.probability > 0f && emissionRandom.NextValue() < burst.probability))
                    {
                        int burstCount = BurstCount(burst.m_Count, age01, ref emissionRandom);
                        if (burstCount > 0 && intervals)
                        {
                            float preAge = first ? dt : Mathf.Max(0f, ageAfter - at);
                            var emission = new BirthEmission { count = burstCount, age = preAge,
                                position = Vector3.LerpUnclamped(positionBefore, parent.m_Position,
                                    dt > 0f ? 1f - preAge / dt : 0f) };
                            if (firstEmission.count == 0) firstEmission = emission;
                            else
                            {
                                if (batch.Count == 0) batch.Add(firstEmission);
                                batch.Add(emission);
                            }
                        }
                        n += burstCount;
                    }
                }
                if (n > 0)
                    DispatchBirthEmission(child, ref parent, e.properties, n, firstEmission, batch.Count > 0 ? batch : null, held);
                slot++;
            }
            if (intervals) parent.m_Flags |= Particle.FlagBirthBurstsDone;
        }

        /// <summary>Emits `count` particles at a parent system's particle, inheriting what the
        /// sub-emitter's properties ask for.
        /// <para><paramref name="eventEmission"/> (Death and Manual) follows what 6000.0.71f1 shows for
        /// those (subemitters probe): the child's emission frame turns its +Z to the parent
        /// particle's world direction of travel and its +Y towards +Z as far as that direction
        /// allows (Quaternion.LookRotation(direction, Vector3.forward)), measured for an unrotated
        /// parent and child with axis-aligned and oblique directions and a shifted shape; a still
        /// particle leaves the child's own frame; under a rotated parent the child's rotation that it
        /// inherits from the parent does not turn the direction (direction/rotated_parent). Unbound's
        /// choices (unmeasured): the up axis is the parent's simulation-space +Z, travel along it keeps
        /// those axes and travel against it turns 180° about Y. A child rotated against its parent
        /// combines that rotation with the frame in a way not reproduced here (Unbound applies it
        /// inside the frame); its emission direction stays a known difference. InheritLifetime
        /// multiplies the start lifetime by the parent's remaining lifetime in seconds, not its
        /// fraction (2.013 × 3.863 s left gives 7.776; a dying parent leaves the children none).</para></summary>
        /// <param name="keepSpent">Children whose inherited lifetime is zero stay, at zero life,
        /// until the child's next update removes them: emissions outside an update pass
        /// (TriggerSubEmitter from script on a dead particle carrying its trail: 6000.0.71f1,
        /// tests/projects/particletriggerapi carrier/inherit; held Death, Collision and Trigger
        /// emissions after the frame's update: particlerender inherit/death/lifetime). Emissions
        /// inside a Simulate meet that removal at once, so their spent children never show
        /// (subemitters probe).</param>
        void EmitFromParent(ParticleSystem parentSystem, ref Particle parent, ParticleSystemSubEmitterProperties properties, int count, float preAge, bool eventEmission = false, float birthCatchup = -1f, float birthSpacing = 0f, Vector3 birthVelocity = default, System.Collections.Generic.List<BirthEmission> birthRequests = null, bool keepSpent = false, float eventCatchup = -1f, bool scriptTriggered = false)
        {
            // A script's TriggerSubEmitter emits into the child's storage as it is (measured,
            // particleseedaxis inherit_*); a parent's event emission is taken in the child's
            // update with the storage its modules ask for (Unbound's choice, unmeasured).
            if (!scriptTriggered) RefreshParticleStorage();
            // A Simulate Birth emission whose remaining call time reaches the child's own
            // start-lifetime bound is skipped before it consumes start samples (measured
            // for constant child lifetimes, with and without inheritance: the bound is the
            // start lifetime before InheritLifetime scales it; a two-constant child loses
            // one more child in Unity in a long call, open). Curve
            // lifetimes and lifetime by emitter speed have no such bound here: their
            // children are initialized and expire during the catch-up instead (unmeasured).
            // A prewarm (no catch-up follows) bounds every lifetime mode by its longest value
            // (measured for constant and two-constant children: particlerender prewarm/*).
            var lifetime = m_Main.startLifetime;
            bool prewarm = parentSystem.m_Prewarming;
            if (birthCatchup >= 0f && (prewarm || !m_LifetimeByEmitterSpeed.enabled
                && (lifetime.mode == ParticleSystemCurveMode.Constant || lifetime.mode == ParticleSystemCurveMode.TwoConstants))
                && birthCatchup >= (prewarm ? m_PrewarmLifetime : lifetime.MaxValue)) return;
            var origin = parentSystem.SimulationToWorld().MultiplyPoint3x4(parent.m_Position);
            Quaternion? frame = null;
            if (eventEmission || birthCatchup >= 0f)
            {
                var travel = parentSystem.SimulationToWorld().MultiplyVector(parent.m_Velocity + parent.m_AnimatedVelocity);
                if (travel.sqrMagnitude > 1e-12f)
                {
                    var simRotation = Quaternion.Inverse(parentSystem.WorldToSimulationRotation());
                    var forward = travel.normalized;
                    // The frame looks along the travel with its up between the child's forward and
                    // up axes (more of the up the more the travel follows the forward); the child's
                    // rotation relative to the parent then applies in it. Birth, Death, Manual,
                    // Collision and Trigger children alike (6000.0.71f1, tests/projects/particlerandom
                    // Birth frames; tests/projects/subemitters direction/*, event/*: children turned
                    // about y and x for nine directions of travel).
                    var childRotation = m_GameObject.m_Transform.rotation;
                    var childForward = childRotation * Vector3.forward;
                    float blend = Mathf.Abs(Vector3.Dot(forward, childForward));
                    var up = Vector3.LerpUnclamped(childForward, childRotation * Vector3.up, blend);
                    float along = Vector3.Dot(forward, up);
                    var align = Mathf.Abs(along) < 1f - 1e-6f ? QuaternionMath.LookRotation(forward, up)
                        : along > 0f ? simRotation : simRotation * QuaternionMath.AngleAxis(180f, Vector3.up);
                    var parentTransform = parentSystem.m_GameObject.m_Transform.rotation;
                    frame = align * (Quaternion.Inverse(parentTransform) * m_GameObject.m_Transform.rotation);
                }
            }
            var emitter = EmitterMatrix();
            Color parentColor = parentSystem.CurrentColor(ref parent);
            var parentSize = parentSystem.CurrentSize3D(ref parent);
            var parentRotation = parent.m_Rotation;
            // InheritLifetime multiplies by the parent's remaining seconds after its
            // integration step, for every event type, in Simulate and in Play, whatever
            // the parent's and child's lifetime modes (6000.0.71f1, particlerandom
            // birthlife/ and model/inherit/). Every child of one emission shares it,
            // including rate births with different initial ages.
            float parentLife = Mathf.Max(parent.m_Lifetime, 0f);
            // A sub-emitter child's start values sample their curves at the parent particle's
            // normalized age (a dying parent's is 1), not at the child's playback time, for every
            // sub-emitter type, with or without InheritDuration (6000.0.71f1, particlerender
            // inherit/*: a Birth child's start size curve at the parent's age after its step).
            float startNt = parent.Age01;
            EmitParams none = default;
            var context = MakeContext();
            int requestIndex = 0, requestStart = 0;
            // Each emission starts as its own batch of four-slot groups: from the first multiple
            // of four, padded to a multiple of four, settled like a step's births (6000.0.71f1,
            // tests/projects/particlemeshshape texture/clip/deathsub, subbirths). A ring buffer
            // keeps adding one particle after another (unmeasured).
            bool batched = StartsInBatches && m_Main.ringBufferMode == ParticleSystemRingBufferMode.Disabled;
            int start = m_Count, aligned = start, lanes = count, used = count;
            SlotMark[] marks = null;
            // A Death cycle can bring an emission into this system while an outer pass over its
            // buffer holds marks: they are kept for it.
            int outerMarkedFrom = m_MarkedFrom, outerMarkedSlots = m_MarkedSlots;
            if (batched)
            {
                used = Math.Min(count, Math.Max(0, m_Main.maxParticles - start));
                if (used <= 0) return;
                aligned = checked((start + 3) & ~3);
                lanes = checked((used + 3) & ~3);
                Reserve(checked(aligned + lanes));
                m_Count = aligned + lanes;
                for (int i = aligned; i < m_Count; i++) ClearCustom(i);
                marks = SlotMarksFrom(aligned, m_Count);
            }
            bool rentedSubSlots = false;
            Span<int> unbatchedSlots = !batched
                ? (lanes <= 64 ? stackalloc int[64] : RentUnbatchedSubSlots(lanes, out rentedSubSlots))
                : Span<int>.Empty;
            int unbatchedCount = 0;
            try
            {
                for (int k = 0; k < lanes; k++)
            {
                int index = batched ? aligned + k : Allocate();
                if (index < 0) break;
                if (k == 0)
                {
                    BumpParticleStateVersion();
                    BeginCustomStartRun();
                }
                ref var p = ref m_Particles[index];
                // A padding lane takes the last particle's age and place.
                bool padding = k >= used;
                int lane = padding ? used - 1 : k;
                var birthOrigin = origin + parentSystem.SimulationToWorld().MultiplyVector(birthVelocity) * (birthSpacing * lane);
                float particleAge = Mathf.Max(0f, preAge - birthSpacing * lane);
                if (birthRequests != null)
                {
                    while (requestIndex + 1 < birthRequests.Count && lane >= requestStart + birthRequests[requestIndex].count)
                        requestStart += birthRequests[requestIndex++].count;
                    var request = birthRequests[requestIndex];
                    int local = lane - requestStart;
                    particleAge = Mathf.Max(0f, request.age - request.spacing * local);
                    birthOrigin = parentSystem.SimulationToWorld().MultiplyPoint3x4(request.position + request.velocity * (request.spacing * local));
                }
                m_ShapeSampleDiscarded = padding;
                bool initialized = InitParticle(ref p, emitter, startNt, false, ref none, k, count, birthOrigin,
                    k, count, (properties & ParticleSystemSubEmitterProperties.InheritRotation) != 0 ? parent.m_AxisOfRotation : null, frame);
                m_ShapeSampleDiscarded = false;
                if (!initialized)
                {
                    if (batched) marks[index] |= SlotMark.Dead;
                    else
                    {
                        if (m_ShapeTextureDiscarded) ReportUnbatchedTextureClip();
                        RemoveSubSlot(index, unbatchedSlots, ref unbatchedCount);
                    }
                    continue;
                }
                p.m_ParentRandomSeed = parent.m_RandomSeed;
                p.m_CustomRun = m_CustomRun;
                if ((properties & ParticleSystemSubEmitterProperties.InheritColor) != 0)
                    p.m_StartColor = (Color)p.m_StartColor * parentColor;
                if ((properties & ParticleSystemSubEmitterProperties.InheritSize) != 0)
                    p.m_StartSize = Vector3.Scale(p.m_StartSize, parentSize);
                // The parent's x and y rotations join only a child whose own start rotation is 3D;
                // its z rotation joins any child (6000.0.71f1, tests/projects/particleseedaxis
                // inherit_rot_*: a 3D child through its rotation modules alone takes z only).
                if ((properties & ParticleSystemSubEmitterProperties.InheritRotation) != 0)
                    p.m_Rotation += m_Main.startRotation3D ? parentRotation : new Vector3(0f, 0f, parentRotation.z);
                if ((properties & ParticleSystemSubEmitterProperties.InheritLifetime) != 0)
                {
                    p.m_StartLifetime *= parentLife;
                    p.m_Lifetime = p.m_StartLifetime;
                    p.m_InvStartLifetime = StartLifetimeReciprocal(p.m_StartLifetime);
                    p.m_AgePercent = 0f;
                    if (p.m_Lifetime <= 0f)
                    {
                        if (keepSpent) p.m_Lifetime = 0f;
                        else if (batched) marks[index] |= SlotMark.Dead;
                        else RemoveSubSlot(index, unbatchedSlots, ref unbatchedCount);
                        if (!batched && keepSpent)
                        {
                            StartTrail(ref p);
                            unbatchedSlots[unbatchedCount++] = index;
                        }
                        continue;
                    }
                }
                BeginModuleSample(k, p.m_RandomSeed);
                var laneContext = context;
                if (padding)
                {
                    laneContext.BirthSubs = false;
                    laneContext.TemporaryLane = true;
                }
                bool alive = Integrate(ref p, particleAge, ref laneContext);
                FitParticleStorage(ref p);
                if (batched)
                {
                    if (!alive) marks[index] |= SlotMark.Dead;
                }
                else if (alive && CatchUp(ref p, birthCatchup >= 0f ? birthCatchup : eventCatchup, prewarm, ref context))
                {
                    StartTrail(ref p);
                    unbatchedSlots[unbatchedCount++] = index;
                }
                else RemoveSubSlot(index, unbatchedSlots, ref unbatchedCount);
            }
                if (!batched)
                {
                    if (unbatchedCount > 0) StartLightsForSlots(unbatchedSlots.Slice(0, unbatchedCount));
                    return;
                }
            }
            finally
            {
                if (rentedSubSlots) m_UnbatchedSubSlotsInUse = false;
            }
            StartLightsRandom(aligned, lanes);
            bool deathSubs = m_SubEmitters.enabled && HasSubEmitters(ParticleSystemSubEmitterType.Death);
            SettleBatch(start, aligned, ref used, deathSubs);
            m_MarkedFrom = outerMarkedFrom;
            m_MarkedSlots = outerMarkedSlots;
            // The batch's particles are caught up once it is settled, whichever lanes stayed; one
            // the catch-up ends leaves outside the batch's count, without Death sub-emitters
            // (unmeasured; as before the batches).
            for (int i = start; i < m_Count;)
            {
                BeginModuleSample(i - start, m_Particles[i].m_RandomSeed);
                if (CatchUp(ref m_Particles[i], birthCatchup >= 0f ? birthCatchup : eventCatchup, prewarm, ref context)) StartTrail(ref m_Particles[i++]);
                else RemoveAt(i);
            }
            NoteMostParticles();
        }

        int[] m_UnbatchedSubSlots = Array.Empty<int>();
        bool m_UnbatchedSubSlotsInUse;
        int[] RentUnbatchedSubSlots(int lanes, out bool rented)
        {
            if (m_UnbatchedSubSlotsInUse)
            {
                rented = false;
                return new int[lanes];
            }
            m_UnbatchedSubSlotsInUse = true;
            rented = true;
            if (m_UnbatchedSubSlots.Length < lanes)
                m_UnbatchedSubSlots = new int[Math.Max(lanes, m_UnbatchedSubSlots.Length * 2)];
            return m_UnbatchedSubSlots;
        }

        void RemoveSubSlot(int index, Span<int> slots, ref int count)
        {
            for (int i = 0; i < count;)
            {
                if (slots[i] == index)
                {
                    for (int j = i + 1; j < count; j++) slots[j - 1] = slots[j];
                    count--;
                }
                else i++;
            }
            int last = m_Count - 1;
            RemoveAt(index);
            if (last != index)
            {
                for (int i = 0; i < count; i++)
                    if (slots[i] == last) slots[i] = index;
            }
        }

        /// <summary>Advances a Birth child of a Simulate call over the call time left after its
        /// step (<paramref name="birthCatchup"/>, none below zero or in a prewarm) in steps of
        /// Time.fixedDeltaTime; false when it dies.
        /// Approximation (unmeasured, open): every catch-up step reuses the context made once for
        /// the emission, so system-time curves (gravity modifier, system-time module curves) and
        /// the emitter's transform stay those of the emission.</summary>
        bool CatchUp(ref Particle p, float birthCatchup, bool prewarm, ref StepContext context)
        {
            if (birthCatchup < 0f || prewarm) return true;
            float remaining = birthCatchup;
            float step = Mathf.Max(Time.fixedDeltaTime, 0.0001f);
            for (int guard = 0; remaining >= step && guard < 100000; guard++)
            {
                remaining -= step;
                if (!Integrate(ref p, step, ref context)) return false;
            }
            return true;
        }

        // ------------------------------------------------------------------ current values

        /// <summary>A particle's size now: start size, size over lifetime, size by speed.</summary>
        internal Vector3 CurrentSize3D(ref Particle p, bool includeNoise = true)
        {
            // Storage for uniform sizes keeps the x size alone (particleseedaxis inherit_size_*).
            var size = m_Storage3DSize ? p.m_StartSize : new Vector3(p.m_StartSize.x, p.m_StartSize.x, p.m_StartSize.x);
            uint seed = p.m_RandomSeed;
            if (m_Size.enabled)
            {
                float age = p.Age01;
                float r = ModuleValue(seed, 2368504881u);
                if (m_Size.separateAxes)
                    size = Vector3.Scale(size, new Vector3(m_Size.x.Evaluate(age, r), m_Size.y.Evaluate(age, r), m_Size.z.Evaluate(age, r)));
                else
                    size *= m_Size.x.Evaluate(age, r);
            }
            if (m_SizeBySpeed.enabled)
            {
                var range = m_SizeBySpeed.range;
                float s = Mathf.InverseLerp(range.x, range.y, (p.m_Velocity + p.m_AnimatedVelocity).magnitude);
                float r = ModuleValue(seed, 4085612399u);
                if (m_SizeBySpeed.separateAxes)
                    size = Vector3.Scale(size, new Vector3(m_SizeBySpeed.x.Evaluate(s, r), m_SizeBySpeed.y.Evaluate(s, r), m_SizeBySpeed.z.Evaluate(s, r)));
                else
                    size *= m_SizeBySpeed.x.Evaluate(s, r);
            }
            if (includeNoise && m_Noise.enabled) size = NoiseSize(ref p, size);
            return size;
        }

        /// <summary>A particle's color now: start color, color over lifetime, color by speed.</summary>
        internal Color32 CurrentColor(ref Particle p)
        {
            // Modulated as bytes (6000.0.71f1, tests/projects/particlecurves gradient/particles).
            Color32 c = p.m_StartColor;
            uint seed = p.m_RandomSeed;
            if (m_Color.enabled)
                c = ParticleColors.Modulate(c, m_Color.color.EvaluateParticle(p.Age01, ModuleValue(seed, 1494990940u)));
            if (m_ColorBySpeed.enabled)
            {
                var range = m_ColorBySpeed.range;
                float s = Mathf.InverseLerp(range.x, range.y, (p.m_Velocity + p.m_AnimatedVelocity).magnitude);
                c = ParticleColors.Modulate(c, m_ColorBySpeed.color.EvaluateParticle(s, ModuleValue(seed, 1089181156u)));
            }
            return c;
        }

        internal int MeshIndexOf(ref Particle p) => MeshIndexOf(ref p, RendererMeshCount);

        /// <summary>The meshes the system's renderer picks from (1 without a renderer).</summary>
        internal int RendererMeshCount => CullingRenderer is ParticleSystemRenderer renderer ? renderer.meshCount : 1;

        /// <summary>A particle's mesh index among <paramref name="meshCount"/> meshes: the one set on
        /// it, else one its random seed picks.</summary>
        internal static int MeshIndexOf(ref Particle p, int meshCount)
        {
            if ((p.m_Flags & Particle.FlagMeshIndexSet) != 0) return p.m_MeshIndex;
            if (meshCount <= 1) return 0;
            return (int)(ModuleWord(p.m_RandomSeed, 3159510623u) % (uint)meshCount);
        }
    }
}
