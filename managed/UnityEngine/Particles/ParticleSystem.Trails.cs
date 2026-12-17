using System;
using System.Collections.Generic;
using R = Unbound.Runtime.ParticleRandom;

namespace UnityEngine
{
    // The trails module in Particles mode: a particle leaves a point wherever it has moved
    // minVertexDistance from the last one; a point lives the trail lifetime (a multiplier of the
    // particle's start lifetime); the renderer draws each trail as a camera-facing ribbon from the
    // particle back along its points, with the trail material.
    public sealed partial class ParticleSystem
    {
        internal sealed class Trail
        {
            internal readonly List<Vector3> Points = new List<Vector3>();
            internal readonly List<float> Times = new List<float>();
            /// <summary>How long a point lives.</summary>
            internal float Lifetime;
            /// <summary>Where the particle is now (the head; it stays put once the particle died).</summary>
            internal Vector3 Head;
            internal Color32 Color;
            internal float Width;
            internal float Age01;
            /// <summary>The particle died and the trail only fades (dieWithParticles off).</summary>
            internal bool Orphan;
            /// <summary>A fading trail whose points all expired: the dead particle carrying it leaves,
            /// and frees it, in the next update.</summary>
            internal bool Spent;
            /// <summary>The <see cref="RenderTrails"/> pass that last returned this trail.</summary>
            internal int RenderPass;
            internal float HeadTime;
            internal bool Ribbon;
            internal List<float> Widths;
            internal List<Color32> Colors;
            internal float WidthRandom, ColorRandom;
            internal Vector3? BirthPosition;
        }

        internal struct CapturedTrailSlot
        {
            internal int Start;
            internal int Count;
            internal float HeadTime;
            internal bool HasTrail;
        }

        /// <summary>What <c>GetTrails</c> captures: each particle's trail points by particle index,
        /// stored in flat lists so presizing <see cref="Trails.capacity"/> avoids per-capture
        /// allocations. Unity's <c>Trails</c> fields are internal (only <c>capacity</c> is public),
        /// so this is Unbound's representation beside them.</summary>
        internal sealed class TrailCapture
        {
            internal readonly List<CapturedTrailSlot> Slots = new List<CapturedTrailSlot>();
            internal readonly List<Vector3> Points = new List<Vector3>();
            internal readonly List<float> Times = new List<float>();
            /// <summary>The trail clock at the capture (point times are taken relative to it).</summary>
            internal double TrailTime;
            /// <summary>The storage dimensions captured for GetTrails/SetTrails.</summary>
            internal int StorageParticles, StoragePoints;

            internal void Reserve(int capacity)
            {
                if (Points.Capacity < capacity) Points.Capacity = capacity;
                if (Times.Capacity < capacity) Times.Capacity = capacity;
                if (Slots.Capacity < capacity) Slots.Capacity = capacity;
            }
        }

        /// <summary>The capture each Trails value holds, keyed by the storage list GetTrails gives it
        /// (copies of a Trails value share that list, so they share the capture, and GetTrails(ref)
        /// refills it in place). Kept beside the struct so its fields stay as they are.</summary>
        static readonly global::System.Runtime.CompilerServices.ConditionalWeakTable<List<Vector4>, TrailCapture> s_TrailCaptures =
            new global::System.Runtime.CompilerServices.ConditionalWeakTable<List<Vector4>, TrailCapture>();

        internal static void ReserveTrailCapture(List<Vector4> key, int capacity)
        {
            if (key == null) return;
            var capture = s_TrailCaptures.GetOrCreateValue(key);
            capture.Reserve(capacity);
        }

        static TrailCapture CaptureOf(in Trails trailData) =>
            trailData.positions != null && s_TrailCaptures.TryGetValue(trailData.positions, out var capture) ? capture : null;

        /// <summary>Trails by id (a particle's m_TrailId − 1); null slots are free.</summary>
        internal readonly List<Trail> m_TrailList = new List<Trail>();
        readonly Stack<int> m_FreeTrails = new Stack<int>();
        internal double m_TrailTime;
        /// <summary>High-water particle buffer capacity reserved by Play/Emit/Simulate (multiple of 32),
        /// used to size per-particle trail storage as in Unity 6000.0.71f1.</summary>
        internal int m_ParticleBufferCapacity;
        internal bool HasAliveTrails => m_TrailList.Count > m_FreeTrails.Count;

        internal void ReservePlayParticleCapacity()
        {
            float maxLife = Mathf.Max(0f, m_Main.startLifetime.MaxValue);
            float rate = m_Emission.enabled
                ? Mathf.Max(0f, m_Emission.rateOverTime.MaxValue) + Mathf.Max(0f, m_Emission.rateOverDistance.MaxValue)
                : 0f;
            double estimated = Math.Ceiling(rate * maxLife);
            if (m_Emission.enabled && m_Emission.bursts != null)
            {
                for (int i = 0; i < m_Emission.bursts.Count; i++)
                {
                    var bc = m_Emission.bursts[i].m_Count;
                    estimated += Math.Max(0f, Math.Max(bc.constantMin, bc.constantMax));
                }
            }
            int est = estimated > 50000d ? 50000 : (int)estimated;
            int limit = m_Main.ringBufferMode != ParticleSystemRingBufferMode.Disabled
                ? Math.Min(50000, m_Main.maxParticles * 2)
                : Math.Min(50000, m_Main.maxParticles);
            int target = Math.Min(est, limit);
            int aligned = (target + 31) & ~31;
            if (aligned > m_ParticleBufferCapacity) m_ParticleBufferCapacity = aligned;
        }

        bool TrailsEnabled => m_Trails.enabled;

        /// <summary>The salt of the per-particle draw the trail ratio compares with: a particle gets a
        /// trail when the draw is at or below the ratio (6000.0.71f1, tests/projects/particletrails
        /// pp/ratiobig, api/rt/ratio/dropfirst).</summary>
        const uint TrailRatioSalt = 0x0abff360u;
        const uint TrailRatioSaltMeasured = 0x8abff360u;

        /// <summary>Whether a particle with this seed gets a trail under the module's ratio.</summary>
        internal static bool GetsTrail(uint seed, float ratio) =>
            Unbound.Runtime.Compat.ParticleTrailsAndBakeMeasured
                ? ratio > 0f && (ratio >= 1f || TrailRandom(seed, TrailRatioSaltMeasured) <= ratio)
                : ratio >= 1f || TrailRandom(seed, TrailRatioSalt) < ratio;

        void EnsureTrailStorageForCount()
        {
            int stepSlots = Math.Max(MinTrailStorageParticles, (m_Count + 31) & ~31);
            if (Unbound.Runtime.Compat.ParticleTrailsAndBakeMeasured && m_ParticleBufferCapacity > stepSlots)
                stepSlots = m_ParticleBufferCapacity;
            m_TrailStorageParticles = Math.Max(m_TrailStorageParticles, stepSlots);
        }

        /// <summary>A newborn particle gets its trail (or not, by the ratio). On 6000.0,
        /// <see cref="Emit(int)"/> seeds the initial trail point immediately at birth while
        /// <see cref="Emit(EmitParams, int)"/> waits for the first simulation step.</summary>
        void StartTrail(ref Particle p, Vector3? birthPosition = null, bool seedInitialPoint = false)
        {
            p.m_TrailId = 0;
            if (!m_Trails.enabled) return;
            if (m_Trails.mode != ParticleSystemTrailMode.PerParticle) return;
            if (Unbound.Runtime.Compat.ParticleTrailsAndBakeMeasured) EnsureTrailStorageForCount();
            if (!GetsTrail(p.m_RandomSeed, m_Trails.ratio)) return;
            var trail = NewTrail(ref p);
            p.m_TrailId = AddTrail(trail) + 1;
            trail.BirthPosition = birthPosition.HasValue ? TrailSpacePoint(birthPosition.Value) : null;
            if (seedInitialPoint)
            {
                trail.Points.Add(trail.Head);
                trail.Times.Add((float)m_TrailTime);
                m_TrailStoragePoints = Math.Max(m_TrailStoragePoints, trail.Points.Count);
            }
        }

        /// <summary>A particle written into a live slot keeps the slot's trail, or its lack of one
        /// (what the trail ratio gave the slot's particle at birth); one written past the live
        /// slots is new and gets a trail by the ratio.</summary>
        void StartWrittenTrail(ref Particle p, bool newSlot)
        {
            if (newSlot) StartTrail(ref p);
        }

        /// <summary>Freed trails kept for reuse, so a birth does not allocate one.</summary>
        readonly Stack<Trail> m_TrailPool = new Stack<Trail>();

        /// <summary>An empty trail for the particle: its lifetime and draws come from its seed, its
        /// head from where it is.</summary>
        Trail NewTrail(ref Particle p)
        {
            var trail = m_TrailPool.Count > 0 ? m_TrailPool.Pop() : new Trail();
            SetTrailDraws(ref p, trail);
            UpdateTrailHead(ref p, trail);
            return trail;
        }

        /// <summary>Computes a particle's current trail point lifetime from its age, seed, and size
        /// (6000.0.71f1, tests/projects/particletrails).</summary>
        float CalculateTrailLifetime(ref Particle p)
        {
            float t = Mathf.Clamp(p.m_AgePercent * 0.01f, 0f, 0.99999f);
            float mult = m_Trails.lifetime.Evaluate(t, TrailRandom(p.m_RandomSeed, 0x34bbab1bu));
            if (m_Trails.sizeAffectsLifetime)
            {
                var size = CurrentSize3D(ref p);
                mult *= hasNonUniformParticleSizes ? Mathf.Max(size.x, Mathf.Max(size.y, size.z)) : size.x;
            }
            return p.m_InvStartLifetime > 0f ? mult / p.m_InvStartLifetime : mult * p.m_StartLifetime;
        }

        /// <summary>The trail's lifetime and its width and color draws, from the particle's seed.</summary>
        void SetTrailDraws(ref Particle p, Trail trail)
        {
            trail.Lifetime = Unbound.Runtime.Compat.ParticleTrailsAndBakeMeasured
                ? CalculateTrailLifetime(ref p)
                : m_Trails.lifetime.Evaluate(0f, TrailRandom(p.m_RandomSeed, 0x34bbab1bu)) * p.m_StartLifetime;
            trail.WidthRandom = TrailRandom(p.m_RandomSeed, 0xfedc345bu);
            trail.ColorRandom = TrailRandom(p.m_RandomSeed, 0x6cf2ac20u);
            if (!Unbound.Runtime.Compat.ParticleTrailsAndBakeMeasured && m_Trails.sizeAffectsLifetime)
            {
                var size = CurrentSize3D(ref p);
                trail.Lifetime *= Mathf.Max(size.x, Mathf.Max(size.y, size.z));
            }
        }

        /// <summary>Puts a trail into a free slot; returns its id.</summary>
        int AddTrail(Trail trail)
        {
            int id = m_FreeTrails.Count > 0 ? m_FreeTrails.Pop() : m_TrailList.Count;
            if (id == m_TrailList.Count) m_TrailList.Add(trail);
            else m_TrailList[id] = trail;
            return id;
        }

        Vector3 TrailSpacePoint(Vector3 simulationPoint) =>
            m_Trails.worldSpace ? SimulationToWorld().MultiplyPoint3x4(simulationPoint) : simulationPoint;

        internal static float TrailRandom(uint seed, uint salt)
        {
            var state = Random.State.FromSeed(unchecked((int)(seed + salt)));
            return state.NextValue();
        }

        internal static Color32 TrailColor(Color color) => VertexColors.Bytes(color);

        // Native trail gradients are RGBA32 before their asymmetric byte tint multiply.
        internal static Color32 TrailTint(Color32 particle, Color32 gradient) => new Color32(
            (byte)(((particle.r + 1) * gradient.r) >> 8),
            (byte)(((particle.g + 1) * gradient.g) >> 8),
            (byte)(((particle.b + 1) * gradient.b) >> 8),
            (byte)(((particle.a + 1) * gradient.a) >> 8));

        void UpdateTrailHead(ref Particle p, Trail trail)
        {
            trail.Head = TrailSpacePoint(p.m_Position);
            trail.HeadTime = (float)m_TrailTime;
            var size = CurrentSize3D(ref p);
            float width = size.x;
            if (hasNonUniformParticleSizes)
                width = CullingRenderer is ParticleSystemRenderer pr && pr.renderMode == ParticleSystemRenderMode.Mesh
                    ? Mathf.Pow(size.x * size.y * size.z, 1f / 3f) : Mathf.Sqrt(size.x * size.y);
            trail.Width = m_Trails.sizeAffectsWidth ? width : 1f;
            trail.Age01 = p.Age01;
            Color32 color = m_Trails.inheritParticleColor ? CurrentColor(ref p) : new Color32(255, 255, 255, 255);
            // Lifetime tint adds one to the gradient operand, the reverse of the trail tint.
            trail.Color = TrailTint(TrailColor(m_Trails.colorOverLifetime.Evaluate(p.Age01,
                TrailRandom(p.m_RandomSeed, 0x591bc05cu))), color);
        }

        internal void RefreshTrailHeadPosition(ref Particle p)
        {
            int link = p.m_TrailId;
            if (link <= 0 || link > m_TrailList.Count) return;
            var trail = m_TrailList[link - 1];
            if (trail != null && !trail.Orphan)
                trail.Head = TrailSpacePoint(p.m_Position);
        }

        static bool TrailPointExpired(double now, float stamp, float lifetime, bool measured) =>
            measured ? now - stamp > lifetime : (float)now - stamp > lifetime;

        /// <summary>Records the initial trail point at the current trail clock for newly emitted
        /// particles whose trails have not yet been sampled by <see cref="UpdateTrails"/>.</summary>
        void SeedNewbornTrails()
        {
            if (!m_Trails.enabled || m_TrailList.Count == 0) return;
            EnsureTrailStorageForCount();
            float stamp = (float)m_TrailTime;
            for (int i = 0; i < m_Count; i++)
            {
                ref var p = ref m_Particles[i];
                if (p.m_TrailId == 0 || p.m_AgePercent >= 100f) continue;
                var trail = m_TrailList[p.m_TrailId - 1];
                if (trail == null || trail.Orphan || trail.Points.Count > 0) continue;
                UpdateTrailHead(ref p, trail);
                trail.Points.Add(trail.BirthPosition ?? trail.Head);
                trail.Times.Add(stamp);
                trail.BirthPosition = null;
                m_TrailStoragePoints = Math.Max(m_TrailStoragePoints, trail.Points.Count);
            }
        }

        /// <summary>After a step: each trail drops expired points and records a new point when the
        /// live particle passes the trail ratio and moved past minVertexDistance; orphaned trails
        /// only fade.</summary>
        void UpdateTrails()
        {
            bool measured = Unbound.Runtime.Compat.ParticleTrailsAndBakeMeasured;
            if (!measured)
            {
                if (m_TrailList.Count == 0) return;
                EnsureTrailStorageForCount();
                float legacyMinDist = Mathf.Max(m_Trails.minVertexDistance, 0f);
                double legacyNow = m_TrailTime;
                for (int i = 0; i < m_Count; i++)
                {
                    ref var p = ref m_Particles[i];
                    if (p.m_TrailId == 0) continue;
                    var trail = m_TrailList[p.m_TrailId - 1];
                    if (trail == null || trail.Orphan) continue;
                    UpdateTrailHead(ref p, trail);
                    if (p.m_AgePercent >= 100f) continue;
                    int newest = trail.Points.Count - 1;
                    bool stale = newest >= 0 && TrailPointExpired(legacyNow, trail.Times[newest], trail.Lifetime, false);
                    if (stale)
                    {
                        trail.Points.Clear();
                        trail.Times.Clear();
                    }
                    if (newest < 0 || stale || (trail.Head - trail.Points[newest]).sqrMagnitude > legacyMinDist * legacyMinDist)
                    {
                        trail.Points.Add(trail.BirthPosition ?? trail.Head);
                        trail.Times.Add((float)m_TrailTime);
                        trail.BirthPosition = null;
                    }
                }
                for (int id = 0; id < m_TrailList.Count; id++)
                {
                    var trail = m_TrailList[id];
                    if (trail == null) continue;
                    if (trail.Spent) continue;
                    int expired = 0;
                    while (expired < trail.Times.Count && TrailPointExpired(legacyNow, trail.Times[expired], trail.Lifetime, false)) expired++;
                    if (expired == trail.Times.Count && trail.Orphan)
                    {
                        trail.Points.Clear();
                        trail.Times.Clear();
                        trail.Spent = true;
                        continue;
                    }
                    expired = Mathf.Max(0, expired - 1);
                    if (expired > 0)
                    {
                        trail.Points.RemoveRange(0, expired);
                        trail.Times.RemoveRange(0, expired);
                    }
                    m_TrailStoragePoints = Math.Max(m_TrailStoragePoints, trail.Points.Count);
                }
                return;
            }

            // Unity 6000.0.71f1: expire points before checking ratio and appending a new point,
            // evaluating the trail ratio per particle on every step so SetTrails across shifted
            // indices stops recording on slots failing ratio and starts recording on slots passing
            // ratio (tests/projects/particletrails api/rt/ratio/dropfirst/0..2).
            bool perParticleActive = m_Trails.enabled && m_Trails.mode == ParticleSystemTrailMode.PerParticle;
            if (m_TrailList.Count == 0 && !(perParticleActive && m_Count > 0)) return;
            EnsureTrailStorageForCount();
            float minDistance = Mathf.Max(m_Trails.minVertexDistance, 0f);
            float minDistSq = minDistance * minDistance;
            double now = m_TrailTime;
            bool canAddPoints = perParticleActive && m_Trails.ratio > 0f;
            for (int i = 0; i < m_Count; i++)
            {
                ref var p = ref m_Particles[i];
                int link = p.m_TrailId;
                var trail = link > 0 && link <= m_TrailList.Count ? m_TrailList[link - 1] : null;
                if (trail != null && !trail.Spent && trail.Points.Count > 0)
                {
                    float lifetime = CalculateTrailLifetime(ref p);
                    trail.Lifetime = lifetime;
                    int count = trail.Points.Count;
                    int remove = 0;
                    while (count - remove >= 2 && TrailPointExpired(now, trail.Times[remove + 1], lifetime, true))
                        remove++;
                    if (remove > 0)
                    {
                        trail.Points.RemoveRange(0, remove);
                        trail.Times.RemoveRange(0, remove);
                    }
                    if (trail.Points.Count == 1 && TrailPointExpired(now, trail.Times[0], lifetime, true))
                    {
                        trail.Points.Clear();
                        trail.Times.Clear();
                        if (trail.Orphan) trail.Spent = true;
                    }
                }
                if (canAddPoints && p.m_AgePercent < 100f && GetsTrail(p.m_RandomSeed, m_Trails.ratio))
                {
                    if (trail == null)
                    {
                        trail = NewTrail(ref p);
                        p.m_TrailId = AddTrail(trail) + 1;
                    }
                    if (!trail.Orphan)
                    {
                        UpdateTrailHead(ref p, trail);
                        int newest = trail.Points.Count - 1;
                        if (newest < 0 || (trail.Points[newest] - trail.Head).sqrMagnitude > minDistSq)
                        {
                            trail.Points.Add(trail.BirthPosition ?? trail.Head);
                            trail.Times.Add((float)now);
                            trail.BirthPosition = null;
                        }
                        m_TrailStoragePoints = Math.Max(m_TrailStoragePoints, trail.Points.Count);
                    }
                }
                else if (trail != null && !trail.Orphan)
                {
                    UpdateTrailHead(ref p, trail);
                    if (trail.Points.Count > 0)
                        m_TrailStoragePoints = Math.Max(m_TrailStoragePoints, trail.Points.Count);
                }
            }
        }

        /// <summary>Whether the trail a carrier holds is spent (or gone): Unity 6000.0.71f1 removes
        /// the carrier in the first update that starts so, with that update's dead and in their
        /// order (tests/projects/particletrails).</summary>
        bool CarriedTrailSpent(int link)
        {
            var trail = link > 0 && link <= m_TrailList.Count ? m_TrailList[link - 1] : null;
            return trail == null || trail.Spent;
        }

        /// <summary>A particle died: its trail goes with it, or stays to fade. A fading trail keeps
        /// its dead particle in the buffer as its carrier, at zero remaining lifetime and at rest:
        /// GetParticles and particleCount report it, the renderer does not draw it, and it holds its
        /// slot against maxParticles (6000.0.71f1, tests/projects/particletrails).</summary>
        bool KeepOrphanTrail(ref Particle p)
        {
            if (!KeepsOrphanTrail(in p)) return false;
            var trail = m_TrailList[p.m_TrailId - 1];
            trail.Orphan = true;
            p.m_Flags |= Particle.FlagOrphanTrail;
            p.m_Lifetime = 0f;
            p.m_Velocity = p.m_AnimatedVelocity = Vector3.zero;
            return true;
        }

        /// <summary>Whether a dying particle's trail stays to fade, the particle its carrier.</summary>
        bool KeepsOrphanTrail(in Particle p)
        {
            if (m_Trails.dieWithParticles || p.m_TrailId <= 0 || p.m_TrailId > m_TrailList.Count) return false;
            var trail = m_TrailList[p.m_TrailId - 1];
            if (trail == null) return false;
            return !Unbound.Runtime.Compat.ParticleTrailsAndBakeMeasured || trail.Points.Count > 0;
        }

        /// <summary>A particle leaves the buffer (a death that keeps no fading trail, or a carrier
        /// whose trail is spent): its trail goes with it.</summary>
        void EndTrail(ref Particle p)
        {
            int id = p.m_TrailId - 1;
            p.m_TrailId = 0;
            if (id >= 0 && id < m_TrailList.Count && m_TrailList[id] != null) FreeTrail(id);
        }

        bool[] m_HeldTrails = global::System.Array.Empty<bool>();

        /// <summary>Frees, in slot order, every trail no particle in the buffer holds: a trail lives
        /// as long as its particle (live, or dead and carrying it while it fades).</summary>
        void FreeUnheldTrails()
        {
            int slots = m_TrailList.Count;
            if (slots == 0) return;
            if (m_HeldTrails.Length < slots) m_HeldTrails = new bool[global::System.Math.Max(slots, m_HeldTrails.Length * 2)];
            else global::System.Array.Clear(m_HeldTrails, 0, slots);
            for (int i = 0; i < m_Count; i++)
            {
                int link = m_Particles[i].m_TrailId;
                if (link > 0 && link <= slots) m_HeldTrails[link - 1] = true;
            }
            for (int id = 0; id < slots; id++)
                if (!m_HeldTrails[id] && m_TrailList[id] != null) FreeTrail(id);
        }

        void FreeTrail(int id)
        {
            RecycleTrail(m_TrailList[id]);
            m_TrailList[id] = null;
            m_FreeTrails.Push(id);
        }

        void RecycleTrail(Trail trail)
        {
            if (trail == null || trail.Ribbon) return;
            trail.Points.Clear();
            trail.Times.Clear();
            trail.Orphan = trail.Spent = false;
            trail.RenderPass = 0;
            trail.BirthPosition = null;
            m_TrailPool.Push(trail);
        }

        internal void ClearTrails()
        {
            foreach (var trail in m_TrailList) RecycleTrail(trail);
            m_TrailList.Clear();
            m_FreeTrails.Clear();
            m_TrailTime = 0f;
        }

        /// <summary>The largest particle count and trail point count of this system's per-particle
        /// trails so far: the trail storage Unity grows and never shrinks, which GetTrails reports.</summary>
        internal int m_TrailStorageParticles, m_TrailStoragePoints;

        /// <summary>The trail storage slot count (particles capacity, multiple of 32 when allocated)
        /// and point count per trail (at least 4, power of two); 0 in Ribbon mode or when cleared to
        /// empty (6000.0.71f1, tests/projects/particletrails api/*, particletrailsbake trails.*).</summary>
        int TrailStorageSlotCount()
        {
            if (!m_Trails.enabled || m_Trails.mode != ParticleSystemTrailMode.PerParticle) return 0;
            if (Unbound.Runtime.Compat.ParticleTrailsAndBakeMeasured)
                return m_TrailStorageParticles > 0 ? Math.Max(MinTrailStorageParticles, m_TrailStorageParticles) : 0;
            return Math.Max(MinTrailStorageParticles, NextPowerOfTwo(m_TrailStorageParticles));
        }

        int TrailStoragePointCount()
        {
            if (!m_Trails.enabled || m_Trails.mode != ParticleSystemTrailMode.PerParticle) return 0;
            if (Unbound.Runtime.Compat.ParticleTrailsAndBakeMeasured && m_TrailStorageParticles == 0) return 0;
            return Math.Max(MinTrailStoragePoints, NextPowerOfTwo(m_TrailStoragePoints));
        }

        int TrailStorageSize() => TrailStorageSlotCount() * TrailStoragePointCount();

        const int MinTrailStorageParticles = 32, MinTrailStoragePoints = 4;

        static int NextPowerOfTwo(int n)
        {
            int p = 1;
            while (p < n && p < (1 << 30)) p <<= 1;
            return p;
        }

        /// <summary>Copies each particle's trail, by its index in the buffer, into the capture
        /// <paramref name="trailData"/> holds (Ribbon mode keeps none: ribbons are drawn from the
        /// particles). Its storage list must be set.</summary>
        internal void CaptureTrails(in Trails trailData)
        {
            if (!s_TrailCaptures.TryGetValue(trailData.positions, out var capture))
                capture = s_TrailCaptures.GetOrCreateValue(trailData.positions);
            capture.Slots.Clear();
            capture.Points.Clear();
            capture.Times.Clear();
            capture.TrailTime = m_TrailTime;
            capture.StorageParticles = m_TrailStorageParticles;
            capture.StoragePoints = m_TrailStoragePoints;
            if (m_Trails.mode != ParticleSystemTrailMode.PerParticle) return;
            if (Unbound.Runtime.Compat.ParticleTrailsAndBakeMeasured && m_TrailStorageParticles == 0) return;
            for (int i = 0; i < m_Count; i++)
            {
                int link = m_Particles[i].m_TrailId;
                var trail = link > 0 && link <= m_TrailList.Count ? m_TrailList[link - 1] : null;
                if (trail == null)
                {
                    capture.Slots.Add(default);
                    continue;
                }
                int start = capture.Points.Count;
                int count = trail.Points.Count;
                for (int k = 0; k < count; k++)
                {
                    capture.Points.Add(trail.Points[k]);
                    capture.Times.Add(trail.Times[k]);
                }
                capture.Slots.Add(new CapturedTrailSlot
                {
                    Start = start,
                    Count = count,
                    HeadTime = trail.HeadTime,
                    HasTrail = true,
                });
            }
        }

        /// <summary>Puts a capture back by particle index (6000.0.71f1, tests/projects/particletrails
        /// api/rt): the particle at index i takes the trail captured at index i, or none if the
        /// particle there had none, whatever particle held it then, so a capture also restores into
        /// another system, and after SetParticles moved or dropped particles the trails stay with
        /// the indices. Passing an initialized empty Trails clears all active trails (6000.0.71f1,
        /// tests/projects/particletrailsbake trails.presizedEmpty.*).</summary>
        internal void RestoreTrails(in Trails trailData)
        {
            if (!m_Trails.enabled || m_Trails.mode != ParticleSystemTrailMode.PerParticle) return;
            var capture = CaptureOf(trailData);
            if (capture == null || (Unbound.Runtime.Compat.ParticleTrailsAndBakeMeasured && trailData.positions.Count == 0 && capture.Slots.Count == 0))
            {
                if (!Unbound.Runtime.Compat.ParticleTrailsAndBakeMeasured) return;
                foreach (var t in m_TrailList) RecycleTrail(t);
                m_TrailList.Clear();
                m_FreeTrails.Clear();
                for (int i = 0; i < m_Count; i++) m_Particles[i].m_TrailId = 0;
                m_TrailStorageParticles = 0;
                m_TrailStoragePoints = 0;
                return;
            }
            if (Unbound.Runtime.Compat.ParticleTrailsAndBakeMeasured)
            {
                m_TrailStorageParticles = capture.StorageParticles;
                m_TrailStoragePoints = capture.StoragePoints;
            }
            else
            {
                // Unmeasured fallback: rewind the trail clock to the capture's.
                double shift = capture.TrailTime - m_TrailTime;
                m_TrailTime = capture.TrailTime;
                int legacyN = Math.Min(m_Count, capture.Slots.Count);
                for (int i = legacyN; i < m_Count; i++)
                {
                    int kept = m_Particles[i].m_TrailId;
                    var other = kept > 0 && kept <= m_TrailList.Count ? m_TrailList[kept - 1] : null;
                    if (other == null) continue;
                    for (int t = 0; t < other.Times.Count; t++) other.Times[t] += (float)shift;
                    other.HeadTime += (float)shift;
                }
            }
            int n = Math.Min(m_Count, capture.Slots.Count);
            for (int i = 0; i < n; i++)
            {
                ref var p = ref m_Particles[i];
                var slot = capture.Slots[i];
                if (!slot.HasTrail)
                {
                    p.m_TrailId = 0;
                    continue;
                }
                var trail = NewTrail(ref p);
                for (int k = 0; k < slot.Count; k++)
                {
                    trail.Points.Add(capture.Points[slot.Start + k]);
                    trail.Times.Add(capture.Times[slot.Start + k]);
                }
                trail.HeadTime = slot.HeadTime;
                // A particle that only carries a fading trail keeps fading the restored one.
                trail.Orphan = p.IsTrailCarrier;
                trail.Spent = trail.Orphan && trail.Points.Count == 0;
                int link = p.m_TrailId;
                if (link > 0 && link <= m_TrailList.Count && m_TrailList[link - 1] != null)
                {
                    RecycleTrail(m_TrailList[link - 1]);
                    m_TrailList[link - 1] = trail;
                }
                else p.m_TrailId = AddTrail(trail) + 1;
            }
            // On 6000.0, destination slots beyond the capture lose their old points while keeping
            // their trail slot so live particles resume recording on the next step
            // (tests/projects/particletrailsbake trails.restore.fewerSlots.*).
            if (Unbound.Runtime.Compat.ParticleTrailsAndBakeMeasured)
            {
                for (int i = n; i < m_Count; i++)
                {
                    int link = m_Particles[i].m_TrailId;
                    if (link <= 0 || link > m_TrailList.Count) continue;
                    var trail = m_TrailList[link - 1];
                    if (trail == null) continue;
                    trail.Points.Clear();
                    trail.Times.Clear();
                    trail.BirthPosition = null;
                    trail.Orphan = m_Particles[i].IsTrailCarrier;
                    trail.Spent = trail.Orphan;
                }
            }
            FreeUnheldTrails();
        }

        int m_RenderPass;
        /// <summary>The Ribbon trails of the last <see cref="RenderTrails"/> call, reused (with
        /// their lists) by the next one.</summary>
        readonly List<Trail> m_RibbonTrails = new List<Trail>();
        readonly List<int> m_RibbonOrder = new List<int>();
        readonly Dictionary<uint, int> m_RibbonSubGroupMap = new Dictionary<uint, int>();
        readonly List<List<int>> m_RibbonSubGroups = new List<List<int>>();
        Comparison<int> m_RibbonComparison;

        /// <summary>A ribbon joins its particles youngest first by their age in hundredths of a
        /// second, the age percentage over the inverse start lifetime in single precision, equal
        /// ages in index order, so the oldest particle ends the ribbon (6000.0.71f1,
        /// tests/projects/particletrails ribbon/*: a burst's particles, of different lifetimes,
        /// are a float step apart in that quotient). A particle of infinite start lifetime, whose
        /// quotient is 0 over 0, counts as newborn (Unbound's choice, unmeasured), so the order
        /// stays a total one.</summary>
        int CompareRibbonAge(int a, int b)
        {
            float ageA = RibbonAge(a), ageB = RibbonAge(b);
            return ageA < ageB ? -1 : ageA > ageB ? 1 : a.CompareTo(b);
        }

        float RibbonAge(int index)
        {
            float age = m_Particles[index].m_AgePercent / m_Particles[index].m_InvStartLifetime;
            return float.IsNaN(age) ? 0f : age;
        }

        /// <summary>Fills <paramref name="into"/> with the trails to draw. Per-particle trails come
        /// in the order of the particles holding them (live, or dead and carrying a fading trail), as
        /// Unity bakes and draws them (6000.0.71f1, tests/projects/particletrails: a particle moved by
        /// a death takes its trail along). Ribbons are rebuilt from the particles into trails this
        /// system keeps, so drawing every frame allocates nothing.</summary>
        internal void RenderTrails(List<Trail> into)
        {
            into.Clear();
            if (m_Trails.mode == ParticleSystemTrailMode.PerParticle)
            {
                int pass = ++m_RenderPass;
                for (int i = 0; i < m_Count; i++)
                {
                    int link = m_Particles[i].m_TrailId;
                    var trail = link > 0 && link <= m_TrailList.Count ? m_TrailList[link - 1] : null;
                    if (trail == null || trail.RenderPass == pass) continue;
                    if (Unbound.Runtime.Compat.ParticleTrailsAndBakeMeasured)
                        trail.Lifetime = CalculateTrailLifetime(ref m_Particles[i]);
                    trail.RenderPass = pass;
                    into.Add(trail);
                }
                return;
            }
            int ribbons = Mathf.Max(1, m_Trails.ribbonCount);
            bool attach = m_Trails.attachRibbonsToTransform;
            int minParticles = attach ? 1 : 2;
            Vector3 anchorPoint = attach
                ? (m_Trails.worldSpace ? transform.position : SimulationToWorld().inverse.MultiplyPoint3x4(transform.position))
                : Vector3.zero;
            int used = 0;

            void EmitRibbon(List<int> order)
            {
                if (order.Count < minParticles) return;
                if (used == m_RibbonTrails.Count)
                    m_RibbonTrails.Add(new Trail { Ribbon = true, Widths = new List<float>(), Colors = new List<Color32>() });
                var trail = m_RibbonTrails[used];
                trail.Points.Clear(); trail.Times.Clear(); trail.Widths.Clear(); trail.Colors.Clear();
                trail.Lifetime = float.PositiveInfinity;
                order.Sort(m_RibbonComparison ??= CompareRibbonAge);
                if (attach)
                {
                    UpdateTrailHead(ref m_Particles[order[0]], trail);
                    trail.Points.Add(anchorPoint); trail.Times.Add((float)m_TrailTime);
                    trail.Widths.Add(trail.Width); trail.Colors.Add(trail.Color);
                }
                for (int k = 0; k < order.Count; k++)
                {
                    UpdateTrailHead(ref m_Particles[order[k]], trail);
                    trail.Points.Add(trail.Head); trail.Times.Add((float)m_TrailTime);
                    trail.Widths.Add(trail.Width); trail.Colors.Add(trail.Color);
                }
                if (trail.Points.Count > 1) { into.Add(trail); used++; }
            }

            if (m_Trails.splitSubEmitterRibbons)
            {
                if (m_Count < minParticles) return;
                m_RibbonSubGroupMap.Clear();
                int groupCount = 0;
                for (int i = 0; i < m_Count; i++)
                {
                    uint parentSeed = m_Particles[i].m_ParentRandomSeed;
                    if (!m_RibbonSubGroupMap.TryGetValue(parentSeed, out int groupIdx))
                    {
                        groupIdx = groupCount++;
                        m_RibbonSubGroupMap[parentSeed] = groupIdx;
                        if (groupIdx == m_RibbonSubGroups.Count) m_RibbonSubGroups.Add(new List<int>());
                        else m_RibbonSubGroups[groupIdx].Clear();
                    }
                    m_RibbonSubGroups[groupIdx].Add(i);
                }
                for (int g = 0; g < groupCount; g++)
                {
                    var groupIndices = m_RibbonSubGroups[g];
                    int count = groupIndices.Count;
                    if (count < minParticles) continue;
                    if (ribbons == 1)
                    {
                        EmitRibbon(groupIndices);
                    }
                    else
                    {
                        for (int offset = 0; offset < Mathf.Min(ribbons, count); offset++)
                        {
                            int mod = (count - 1 - offset) % ribbons;
                            m_RibbonOrder.Clear();
                            for (int k = mod; k < count; k += ribbons) m_RibbonOrder.Add(groupIndices[k]);
                            EmitRibbon(m_RibbonOrder);
                        }
                    }
                }
                return;
            }

            if (attach ? m_Count < 1 : m_Count / ribbons < 2) return;
            for (int offset = 0; offset < Mathf.Min(ribbons, m_Count); offset++)
            {
                int group = (m_Count - 1 - offset) % ribbons;
                m_RibbonOrder.Clear();
                for (int i = group; i < m_Count; i += ribbons) m_RibbonOrder.Add(i);
                EmitRibbon(m_RibbonOrder);
            }
        }
    }
}
