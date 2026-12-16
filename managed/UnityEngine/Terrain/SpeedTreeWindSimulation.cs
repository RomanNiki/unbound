using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine
{
    /// <summary>
    /// What every SpeedTree wind does alike (SpeedTree 8 and 9 assets, Unity 6000.0.71f1,
    /// tests/projects/speedtree9wind and speedtree8wind): its time, and its direction and strength
    /// easing toward the scene's wind over the asset's responses (see <see cref="SpeedTreeWindState"/>),
    /// and the reading of its curves at the strength.
    /// </summary>
    internal abstract class SpeedTreeWindMotion
    {
        /// <summary>A time not set yet.</summary>
        protected const float Unset = -1f;
        /// <summary>How close the direction and strength must be to their targets to count as
        /// arrived.</summary>
        protected const float Arrived = 1e-6f;
        protected float m_Time = Unset, m_PreviousTime = Unset;
        protected float m_Strength, m_PreviousStrength, m_StrengthTarget, m_StrengthFrom, m_StrengthStart, m_StrengthEnd;
        protected Vector3 m_Direction, m_PreviousDirection, m_DirectionTarget, m_DirectionFrom, m_DirectionMiddle;
        protected float m_DirectionStart, m_DirectionEnd;

        /// <summary>How close a local wind's parts, and its wind vector, must be to its asset's
        /// wind to count as the same.</summary>
        protected const float Close = 1e-5f, CloseSquared = Close * Close;
        /// <summary>A local wind's return to its asset's wind that would take longer (in seconds)
        /// jumps instead: SpeedTree 9 winds all their parts at once, SpeedTree 8 winds phase by phase
        /// (tests/projects/speedtree9wind, tests/projects/speedtree8wind profile zones).</summary>
        protected const float LongestReturn = 15f;

        /// <summary>The strength the constants and curves take (clamped to [0, 1]).</summary>
        internal float DrawnStrength => Clamp01(m_Strength);

        /// <summary>The wind's shader constants as typed Vector4 values (current, then history).</summary>
        internal abstract Vector4[] Constants { get; }

        /// <summary>The asset's direction and strength responses.</summary>
        protected abstract void Responses(SpeedTreeWindAsset asset, out float direction, out float strength);

        /// <summary>Moves the wind's parts (noise positions, phases) on by the time since the
        /// previous update, at the current strength.</summary>
        protected abstract void Step(SpeedTreeWindAsset asset);

        /// <summary>Takes another wind's parts, the current and the previous ones.</summary>
        protected abstract void CopyParts(SpeedTreeWindMotion from);

        /// <summary>Whether the parts are close enough to another wind's to be the same.</summary>
        protected abstract bool SameParts(SpeedTreeWindMotion other);

        /// <summary>Starts each part's return to the asset's wind (one not returning already) from
        /// <paramref name="now"/>, at the asset's wind's strength.</summary>
        protected abstract void StartReturn(SpeedTreeWindMotion asset, float now, SpeedTreeWindAsset owner, float strength);

        /// <summary>Moves each part along its return at <paramref name="time"/>.</summary>
        protected abstract void Return(float time, SpeedTreeWindMotion asset);

        /// <summary>Writes <see cref="Constants"/> from the wind's state.</summary>
        protected abstract void WriteAll(SpeedTreeWindAsset asset);

        /// <summary>
        /// Starts a local wind (a tree's own, in reach of spherical zones) from its asset's wind
        /// <paramref name="from"/>: its direction, strength, targets and time, and its parts, now
        /// easing toward <paramref name="wind"/> (the directional and the spherical wind at the
        /// tree) and its parts stepped once, when <paramref name="sync"/> (the asset's wind has
        /// strength); otherwise from rest. Until its first update the local wind gives the asset's
        /// wind's constants of this frame. The same for SpeedTree 8 and 9 winds, each with its own
        /// parts.
        /// </summary>
        internal void Begin(SpeedTreeWindMotion from, Vector3 wind, SpeedTreeWindAsset asset, bool sync)
        {
            var mine = Constants;
            var theirs = from.Constants;
            Array.Copy(theirs, mine, mine.Length);
            if (!sync) return;
            m_Direction = from.m_Direction;
            m_Strength = from.m_Strength;
            m_Time = from.m_Time;
            m_StrengthTarget = from.m_StrengthTarget;
            m_DirectionTarget = from.m_DirectionTarget;
            float time = from.m_Time;
            float length = MathF.Sqrt((wind.x * wind.x + wind.y * wind.y) + wind.z * wind.z);
            Responses(asset, out float directionResponse, out float strengthResponse);
            // The winds at the tree normalized: a spherical wind that cancels the directional
            // one exactly gives no direction (NaN, matches the Unity 6000.0.71f1 Editor,
            // tests/projects/speedtree9wind `Opposed`).
            SetDirection(time, Divide(wind, length), directionResponse);
            SetStrength(time, length, strengthResponse);
            Advance(time);
            CopyParts(from);
            Step(asset);
        }

        /// <summary>
        /// Advances a local wind to <paramref name="time"/>: it eases toward the directional wind
        /// plus the spherical wind at its tree (<paramref name="spherical"/>) as the asset's wind
        /// does toward the directional one, and its parts move while it has strength. Out of
        /// every spherical zone's reach, while the asset's wind blows, its parts return to the
        /// asset's wind's (<see cref="StartReturn"/>). Returns whether it has become the asset's
        /// wind again (arrived, the same wind vector and parts): its trees then take the asset's
        /// wind.
        /// </summary>
        internal bool UpdateLocal(float time, Vector3 directional, Vector3 spherical, SpeedTreeWindMotion assetWind, SpeedTreeWindAsset asset)
        {
            bool reached = (spherical.x * spherical.x + spherical.y * spherical.y) + spherical.z * spherical.z != 0f;
            var wind = new Vector3(directional.x + spherical.x, directional.y + spherical.y, directional.z + spherical.z);
            float length = MathF.Sqrt((wind.x * wind.x + wind.y * wind.y) + wind.z * wind.z);
            // While a spherical zone reaches the tree, the winds at it normalized (NaN when they
            // cancel exactly: tests/projects/speedtree9wind `Opposed`, whose winds cancel from its
            // start; winds that come to cancel later are unmeasured); out of reach toward the
            // directional wind, which keeps its direction when there is none.
            var direction = reached || length > 0f ? Divide(wind, length) : wind;
            Responses(asset, out float directionResponse, out float strengthResponse);
            SetDirection(time, direction, directionResponse);
            SetStrength(time, length, strengthResponse);
            Advance(time);
            float dt = m_Time - m_PreviousTime;
            if (Clamp01(m_Strength) > 0f) Step(asset);
            float assetStrength = Clamp01(assetWind.m_Strength);
            if (!reached && assetStrength > 0f && !SameParts(assetWind))
            {
                StartReturn(assetWind, time - dt, asset, assetStrength);
                Return(time, assetWind);
            }
            bool same = SameParts(assetWind);
            WriteAll(asset);
            if (InTransition) return false;
            float dx = directional.x - wind.x, dy = directional.y - wind.y, dz = directional.z - wind.z;
            return (dy * dy + dx * dx) + dz * dz <= CloseSquared && same;
        }

        /// <summary>Whether the wind still moves: on its way to its target, or with strength.</summary>
        internal bool Blowing => InTransition || Clamp01(m_Strength) > 0f;

        internal bool InTransition =>
            Math.Abs(m_Direction.x - m_DirectionTarget.x) > Arrived || Math.Abs(m_Direction.y - m_DirectionTarget.y) > Arrived ||
            Math.Abs(m_Direction.z - m_DirectionTarget.z) > Arrived || Math.Abs(m_Strength - m_StrengthTarget) > Arrived;

        protected void SetDirection(float time, Vector3 direction, float response)
        {
            if ((direction.x * direction.x + direction.y * direction.y) + direction.z * direction.z == 0f) return;
            if (direction.x == m_DirectionTarget.x && direction.y == m_DirectionTarget.y && m_DirectionStart <= time && direction.z == m_DirectionTarget.z) return;
            m_DirectionTarget = direction;
            float change = 1f - ((m_Direction.y * direction.y + m_Direction.x * direction.x) + m_Direction.z * direction.z + 1f) * 0.5f;
            float start = m_Time == Unset ? time : m_Time;
            m_DirectionStart = start;
            m_DirectionEnd = change * response + (1f - change) * (response * 0.5f) + start;
            m_DirectionFrom = m_Direction;
            var middle = new Vector3((m_DirectionTarget.x + m_DirectionFrom.x) * 0.5f, (m_DirectionFrom.y + m_DirectionTarget.y) * 0.5f,
                (m_DirectionTarget.z + m_DirectionFrom.z) * 0.5f);
            float length = (middle.y * middle.y + middle.x * middle.x) + middle.z * middle.z;
            m_DirectionMiddle = length != 0f ? Divide(middle, MathF.Sqrt(length)) : Vector3.zero;
        }

        protected void SetStrength(float time, float strength, float response)
        {
            if (m_StrengthTarget == strength && !(time < m_StrengthStart)) return;
            float start = m_Time > 0f ? m_Time : time;
            m_StrengthStart = start;
            float change = Math.Abs(strength - m_Strength);
            m_StrengthEnd = change * response + (1f - change) * (0.5f * response) + start;
            m_StrengthFrom = m_Strength;
            m_StrengthTarget = strength;
        }

        protected void Advance(float time)
        {
            float before = m_Time;
            m_PreviousTime = before == Unset ? time : before;
            m_PreviousDirection = m_Direction;
            m_PreviousStrength = Clamp01(m_Strength);
            m_Time = time;
            float f = m_DirectionEnd != m_DirectionStart ? Progress(time, m_DirectionStart, m_DirectionEnd) : 1f;
            // Half linear, half smoothstep.
            float s = f * 0.5f + (3f - (f + f)) * (f * f) * 0.5f;
            Vector3 d;
            if (s < 0.5f)
            {
                float u = s + s;
                d = new Vector3(u * m_DirectionMiddle.x + (1f - u) * m_DirectionFrom.x, u * m_DirectionMiddle.y + (1f - u) * m_DirectionFrom.y,
                    u * m_DirectionMiddle.z + (1f - u) * m_DirectionFrom.z);
            }
            else
            {
                float u = s + -0.5f;
                u += u;
                d = new Vector3(u * m_DirectionTarget.x + (1f - u) * m_DirectionMiddle.x, u * m_DirectionTarget.y + (1f - u) * m_DirectionMiddle.y,
                    u * m_DirectionTarget.z + (1f - u) * m_DirectionMiddle.z);
            }
            float length = MathF.Sqrt((d.y * d.y + d.x * d.x) + d.z * d.z);
            m_Direction = length > 0f ? Divide(d, length) : d;
            float g = m_StrengthEnd != m_StrengthStart ? Progress(time, m_StrengthStart, m_StrengthEnd) : 0f;
            float h = 0f * g + (3f - (g + g)) * (g * g);
            m_Strength = h * m_StrengthTarget + (1f - h) * m_StrengthFrom;
        }

        /// <summary>How far <paramref name="time"/> is from <paramref name="start"/> to
        /// <paramref name="end"/>, in [0, 1].</summary>
        protected static float Progress(float time, float start, float end)
        {
            float x = (time - start) / (end - start);
            return 0f > x ? 0f : 1f < x ? 1f : x;
        }

        protected static Vector3 Divide(Vector3 v, float length) => new Vector3(v.x / length, v.y / length, v.z / length);

        /// <summary>The strength as the curves read it.</summary>
        protected static float Clamp01(float strength)
        {
            float clamped = strength <= 1f ? strength : 1f;
            return strength < 0f ? 0f : clamped;
        }

        /// <summary>The two curve samples around <paramref name="strength"/> and the weight of the
        /// second.</summary>
        protected static void Curve(int samples, float strength, out int i0, out int i1, out float t)
        {
            float x = (samples - 1f) * strength;
            i0 = (int)x;
            i1 = i0 + 1;
            t = 0f;
            if (i1 >= samples)
            {
                i0 = i1 = samples - 1;
                return;
            }
            if (i0 < 0)
            {
                i0 = i1 = 0;
                return;
            }
            t = x - i0;
        }

        protected static unsafe float Sample(float* curve, int i0, int i1, float t) => curve[i1] * t + curve[i0] * (1f - t);

        protected static float Sample(float[] curve, int i0, int i1, float t) => curve[i1] * t + curve[i0] * (1f - t);
    }

    /// <summary>
    /// The wind one SpeedTree 9 wind asset gives its trees (Unity 6000.0.71f1,
    /// tests/projects/speedtree9wind). Each frame the wind eases toward the scene's directional wind:
    /// its direction over the asset's direction response, smoothed (half linear, half smoothstep)
    /// through the normalized middle of the old and the new direction; its strength over the
    /// strength response, smoothstepped. A larger change takes longer: the response time scales
    /// from half to all of the response with the change. The strength picks a point on the asset's
    /// 20-sample curves (bend, oscillation, turbulence, flexibility, speed); the speed moves each
    /// part's noise position against the wind. Gusts take no part (the measured release never
    /// turns them on). The shader constants of the SpeedTree 9 shaders hold the current values and,
    /// for motion vectors, the previous frame's. A tree in reach of a spherical zone gets a local
    /// wind of its own (<see cref="Begin"/>, <see cref="UpdateLocal"/>).
    /// </summary>
    internal sealed class SpeedTreeWindState : SpeedTreeWindMotion
    {
        internal const int ConstantCount = 22, HistoryOffset = 11;
        const int CurveSamples = 20;
        /// <summary>A local wind's noise positions converge with its asset's wind's at this many
        /// times the speed the noise drifts at.</summary>
        const float CatchUpSpeed = 4f;
        /// <summary>Distances below this (between noise positions) take no catching up.</summary>
        const float NoDistance = 1e-6f;

        /// <summary>The noise positions of the shared part, the two branch levels and the ripple,
        /// and those of the frame before.</summary>
        readonly Vector3[] m_Noise = new Vector3[4], m_PreviousNoise = new Vector3[4];
        /// <summary>A local wind's return to its asset's wind, per part: when it starts and ends
        /// (<see cref="Unset"/>: none), where its noise position starts and ends.</summary>
        readonly float[] m_ReturnStart = { Unset, Unset, Unset, Unset }, m_ReturnEnd = { Unset, Unset, Unset, Unset };
        readonly Vector3[] m_ReturnFrom = new Vector3[4], m_ReturnTo = new Vector3[4];

        /// <summary>The 22 constants as typed Vector4 values, updated in place each frame.</summary>
        internal readonly Vector4[] Values = new Vector4[ConstantCount];

        /// <summary>Advances the wind to <paramref name="time"/> under the scene's wind (a unit
        /// direction, or zero, and its strength) and updates <see cref="Values"/>.</summary>
        internal unsafe void Update(float time, Vector3 direction, float strength, ref SpeedTreeWindConfig9 config)
        {
            fixed (SpeedTreeWindConfig9* c = &config)
            {
                if (!InTransition && Clamp01(m_Strength) <= 0f && strength == 0f)
                {
                    // Calm: the timers start over (the time at zero, so a new wind's direction
                    // eases from the start of play).
                    m_Time = 0f;
                    m_PreviousTime = Unset;
                    m_PreviousStrength = 0f;
                    m_Strength = 0f;
                }
                else
                {
                    SetDirection(time, direction, c->directionResponse);
                    SetStrength(time, strength, c->strengthResponse);
                    Advance(time);
                    MoveNoises(c);
                }
                WriteAll(c);
            }
        }

        /// <summary>Moves each enabled part's noise position against the wind for the time since
        /// the previous update, at its speed for the current strength.</summary>
        unsafe void MoveNoises(SpeedTreeWindConfig9* c)
        {
            Curve(CurveSamples, Clamp01(m_Strength), out int i0, out int i1, out float t);
            float dt = m_Time - m_PreviousTime;
            var step = new Vector3(m_Direction.x * dt, m_Direction.y * dt, dt * m_Direction.z);
            if (c->doShared != 0) MoveNoise(0, step, Sample(c->speedShared, i0, i1, t));
            if (c->doBranch1 != 0) MoveNoise(1, step, Sample(c->speedBranch1, i0, i1, t));
            if (c->doBranch2 != 0) MoveNoise(2, step, Sample(c->speedBranch2, i0, i1, t));
            if (c->doRipple != 0) MoveNoise(3, step, Sample(c->speedRipple, i0, i1, t));
        }

        unsafe void WriteAll(SpeedTreeWindConfig9* c)
        {
            Write(0, c, m_Direction, Clamp01(m_Strength), m_Noise);
            Write(HistoryOffset, c, m_PreviousDirection, m_PreviousStrength, m_PreviousNoise);
        }

        internal override Vector4[] Constants => Values;

        protected override void Responses(SpeedTreeWindAsset asset, out float direction, out float strength)
        {
            direction = asset.Config.directionResponse;
            strength = asset.Config.strengthResponse;
        }

        protected override unsafe void Step(SpeedTreeWindAsset asset)
        {
            fixed (SpeedTreeWindConfig9* c = &asset.Config) MoveNoises(c);
        }

        protected override void CopyParts(SpeedTreeWindMotion from)
        {
            var other = (SpeedTreeWindState)from;
            Array.Copy(other.m_Noise, m_Noise, m_Noise.Length);
            Array.Copy(other.m_PreviousNoise, m_PreviousNoise, m_PreviousNoise.Length);
        }

        protected override bool SameParts(SpeedTreeWindMotion other) => SameNoise((SpeedTreeWindState)other);

        protected override unsafe void StartReturn(SpeedTreeWindMotion asset, float now, SpeedTreeWindAsset owner, float strength)
        {
            fixed (SpeedTreeWindConfig9* c = &owner.Config) StartReturn((SpeedTreeWindState)asset, now, c, strength);
        }

        protected override void Return(float time, SpeedTreeWindMotion asset) => Return(time);

        protected override unsafe void WriteAll(SpeedTreeWindAsset asset)
        {
            fixed (SpeedTreeWindConfig9* c = &asset.Config) WriteAll(c);
        }

        /// <summary>Whether each part's noise position is within <see cref="Close"/> of the other
        /// wind's. A NaN position (a local wind left without direction) never is: such a local
        /// wind is never given up, as in the Unity 6000.0.71f1 Editor
        /// (tests/projects/speedtree9wind `Opposed` after its zone has gone).</summary>
        bool SameNoise(SpeedTreeWindState other)
        {
            for (int part = 0; part < m_Noise.Length; part++)
            {
                var a = m_Noise[part];
                var b = other.m_Noise[part];
                float dx = b.x - a.x, dy = b.y - a.y, dz = b.z - a.z;
                if (!((dz * dz + dy * dy) + dx * dx <= CloseSquared)) return false;
            }
            return true;
        }

        /// <summary>
        /// Starts each part's return (one not already returning) to the asset's wind's noise
        /// position from <paramref name="now"/>: the asset's position drifts against the asset's
        /// wind at the part's speed; this one moves straight at <see cref="CatchUpSpeed"/> times
        /// that speed to where they meet, the earliest positive meeting time (none: it jumps). A
        /// part without speed whose positions already agree takes no return. When any part's
        /// meeting is later than <see cref="LongestReturn"/>, every part jumps to its meeting
        /// point. Every part counts, whether the asset's wind uses it or not.
        /// </summary>
        unsafe void StartReturn(SpeedTreeWindState asset, float now, SpeedTreeWindConfig9* c, float strength)
        {
            bool late = false;
            var direction = asset.m_Direction;
            Curve(CurveSamples, strength, out int i0, out int i1, out float t);
            for (int part = 0; part < 4; part++)
            {
                if (m_ReturnStart[part] != Unset) continue;
                float* curve = part switch { 0 => c->speedShared, 1 => c->speedBranch1, 2 => c->speedBranch2, _ => c->speedRipple };
                float speed = Sample(curve, i0, i1, t);
                var position = m_Noise[part];
                var target = asset.m_Noise[part];
                float dx = position.x - target.x, dy = position.y - target.y, dz = position.z - target.z;
                if (speed == 0f && (dy * dy + dx * dx) + dz * dz <= CloseSquared) continue;
                // The asset's position drifts against the wind.
                float vx = direction.x * speed, vy = direction.y * speed, vz = direction.z * speed;
                float drift_x = -vx, drift_y = -0f - vy, drift_z = -vz;
                float distance = MathF.Sqrt((dx * dx + dy * dy) + dz * dz);
                float meeting = 0f;
                if (Math.Abs(distance) > NoDistance)
                {
                    float driftSpeed = MathF.Sqrt((vx * vx + vy * vy) + vz * vz);
                    float ratio = speed * CatchUpSpeed / driftSpeed;
                    float cos = (drift_x / driftSpeed * (dx / distance) + dy / distance * (drift_y / driftSpeed)) + drift_z / driftSpeed * (dz / distance);
                    float discriminant = (cos * cos + ratio * ratio) + -1f;
                    if (!(0f > discriminant))
                    {
                        float root = MathF.Sqrt(discriminant);
                        if (ratio != 0f)
                        {
                            float scale = distance / (ratio * ratio + -1f);
                            float first = scale * (root - cos) / driftSpeed, second = scale * (-cos - root) / driftSpeed;
                            if (second > 0f && first > 0f) meeting = second > first ? first : second;
                            else
                            {
                                float later = first > second ? first : second;
                                meeting = later > 0f ? later : 0f;
                            }
                        }
                    }
                }
                late |= meeting > LongestReturn;
                m_ReturnStart[part] = now;
                m_ReturnEnd[part] = (meeting > LongestReturn ? 0f : meeting) + now;
                m_ReturnTo[part] = new Vector3(drift_x * meeting + target.x, drift_y * meeting + target.y, meeting * drift_z + target.z);
                m_ReturnFrom[part] = position;
            }
            if (!late) return;
            for (int part = 0; part < 4; part++) m_ReturnStart[part] = m_ReturnEnd[part] = now;
        }

        /// <summary>Moves each part's noise position along its return at <paramref name="time"/>
        /// (the previous position becomes the history); a part at the end of its return (or
        /// without one) is at its end point, and its return is over.</summary>
        void Return(float time)
        {
            for (int part = 0; part < 4; part++)
            {
                m_PreviousNoise[part] = m_Noise[part];
                float start = m_ReturnStart[part], span = m_ReturnEnd[part] - start;
                float f = span != 0f ? (time - start) / span : 1f;
                if (1f <= f) f = 1f;
                if (f <= 0f) f = 0f;
                float g = 1f - f;
                Vector3 a = m_ReturnFrom[part], b = m_ReturnTo[part];
                m_Noise[part] = new Vector3(a.x * g + b.x * f, a.y * g + b.y * f, g * a.z + b.z * f);
                if (f == 1f) m_ReturnStart[part] = m_ReturnEnd[part] = Unset;
            }
        }

        void MoveNoise(int part, Vector3 step, float speed)
        {
            var noise = m_Noise[part];
            m_PreviousNoise[part] = noise;
            m_Noise[part] = new Vector3(noise.x - step.x * speed, noise.y - step.y * speed, noise.z - speed * step.z);
        }

        /// <summary>One set of 11 constants: the wind vector, the tree's extents and limits, and
        /// each enabled part's noise position and curve values at <paramref name="strength"/> (a
        /// disabled part's stay zero).</summary>
        unsafe void Write(int at, SpeedTreeWindConfig9* c, Vector3 direction, float strength, Vector3[] noise)
        {
            Curve(CurveSamples, strength, out int i0, out int i1, out float t);
            Set(at + 0, new Vector4(direction.x, direction.y, direction.z, strength));
            Set(at + 1, new Vector4(c->treeExtentX, c->treeExtentY, c->treeExtentZ, c->sharedHeightStart));
            Set(at + 2, new Vector4(c->branch1StretchLimit, c->branch2StretchLimit, c->windIndependence, c->importScale));
            if (c->doShared != 0)
            {
                Set(at + 3, new Vector4(noise[0].x, noise[0].y, noise[0].z, c->independenceShared));
                Set(at + 4, new Vector4(Sample(c->bendShared, i0, i1, t), Sample(c->oscillationShared, i0, i1, t),
                    Sample(c->turbulenceShared, i0, i1, t), Sample(c->flexibilityShared, i0, i1, t)));
            }
            if (c->doBranch1 != 0)
            {
                Set(at + 5, new Vector4(noise[1].x, noise[1].y, noise[1].z, c->independenceBranch1));
                Set(at + 6, new Vector4(Sample(c->bendBranch1, i0, i1, t), Sample(c->oscillationBranch1, i0, i1, t),
                    Sample(c->turbulenceBranch1, i0, i1, t), Sample(c->flexibilityBranch1, i0, i1, t)));
            }
            if (c->doBranch2 != 0)
            {
                Set(at + 7, new Vector4(noise[2].x, noise[2].y, noise[2].z, c->independenceBranch2));
                Set(at + 8, new Vector4(Sample(c->bendBranch2, i0, i1, t), Sample(c->oscillationBranch2, i0, i1, t),
                    Sample(c->turbulenceBranch2, i0, i1, t), Sample(c->flexibilityBranch2, i0, i1, t)));
            }
            if (c->doRipple != 0)
            {
                Set(at + 9, new Vector4(noise[3].x, noise[3].y, noise[3].z, c->independenceRipple));
                Set(at + 10, new Vector4(Sample(c->planarRipple, i0, i1, t), Sample(c->directionalRipple, i0, i1, t),
                    Sample(c->flexibilityRipple, i0, i1, t), c->shimmerRipple));
            }
        }

        void Set(int index, Vector4 value) => Values[index] = value;
    }

    /// <summary>
    /// Runs the SpeedTree 9 winds (see <see cref="SpeedTreeWindState"/>) and hands their
    /// constants to the draws of trees' renderers. Each wind asset that exists keeps its wind,
    /// which moves once a frame in PreUpdate.WindUpdate toward the sum of the active directional
    /// wind zones (each its forward, through the hierarchy's rotations and scale signs,
    /// normalized, times windMain; pulse and turbulence take no part) at Time.time. A tree's
    /// renderer gets its constants when it first draws while the world has wind (a directional
    /// wind, a spherical zone or a wind still moving; not a directional zone without wind; a
    /// spherical zone without wind is unmeasured and counts) and from then on
    /// draws with its wind's constants of each frame, also once the wind has settled (its last
    /// direction, no strength, its noise where it stopped). Before that it draws with zeros (the
    /// Editor's draw reads whatever an earlier draw left).
    /// <para>
    /// A tree drawn while spherical zones reach its bounds (the bounds of its LOD group's tree
    /// renderers, else its renderer's) gets a local wind of its own after that draw (the draw
    /// still takes its asset's wind): each zone whose radius reaches the bounds blows from the
    /// zone's position toward the bounds' center raised by a quarter of their height, at its
    /// main wind. The local wind starts from the asset's wind and eases each frame toward the
    /// directional wind plus the spherical wind at the tree (<see cref="SpeedTreeWindState.UpdateLocal"/>);
    /// out of every zone's reach it returns to the asset's wind and is given up once it is that
    /// wind again. The trees of one LOD group with the same asset share the local wind of the
    /// group's first such renderer (tests/projects/speedtree9wind GroupLevel1).
    /// </para>
    /// The GPU Resident Drawer's trees (<see cref="WriteBuffer"/>) take the same constants from
    /// their instance data instead, which the drawer writes each frame they are visible.
    /// </summary>
    internal static class SpeedTreeWindSystem
    {
        static readonly List<SpeedTreeWindAsset> s_Assets = new List<SpeedTreeWindAsset>();
        /// <summary>The active trees, by game object (a tree's wind asset may be set after it is
        /// enabled; the draws read it).</summary>
        static readonly Dictionary<GameObject, Tree> s_Trees = new Dictionary<GameObject, Tree>();
        /// <summary>The constants of a tree not yet drawn with wind, and the history constants of a
        /// renderer without per-object motion vectors.</summary>
        static readonly Vector4[] s_Zero = new Vector4[SpeedTreeWindState.ConstantCount];
        static readonly int[] s_Ids = Ids();
        static readonly int[] s_Ids8 = Ids8();
        static readonly Vector4[] s_Zero8 = new Vector4[SpeedTree8WindState.ConstantCount];
        /// <summary>_ST_WindAnimation and its history, the last vectors of the SpeedTree 8 shaders'
        /// SpeedTreeWind buffers, which the wind never writes: once a tree's wind constants are
        /// bound the Unity 6000.0.71f1 Editor's draw reads whatever its engine buffer holds there,
        /// never the global or material value (tests/projects/speedtree8wind); before that the
        /// draw reads the global value as any constant. Bound as zero here.</summary>
        static readonly int s_Animation8 = Shader.PropertyToID("_ST_WindAnimation"), s_AnimationHistory8 = Shader.PropertyToID("_ST_WindAnimationHistory");
        static readonly int s_SimpleWindId = Shader.PropertyToID("_Wind");
        static readonly int s_WindQualityId = Shader.PropertyToID("_WindQuality");
        static readonly int s_WindSharedId = Shader.PropertyToID("_WIND_SHARED");
        static readonly int s_WindBranch1Id = Shader.PropertyToID("_WIND_BRANCH1");
        static readonly int s_WindBranch2Id = Shader.PropertyToID("_WIND_BRANCH2");
        static readonly int s_WindRippleId = Shader.PropertyToID("_WIND_RIPPLE");
        static readonly object s_ZeroVector = Vector4.zero;
        /// <summary>Whether a spherical zone was active at this frame's wind update (the draws
        /// look for local winds only then, though they take the zones active when they draw).</summary>
        static bool s_AnySpherical;
        /// <summary>The local winds, in the order they started, and the directional wind of this
        /// frame.</summary>
        static readonly List<LocalWind> s_Locals = new List<LocalWind>();
        static Vector3 s_Directional;
        static bool s_AnyWind;

        /// <summary>Per-instance SpeedTree wind state owned by a placed Terrain tree instance.</summary>
        internal sealed class TerrainTreeWind
        {
            internal readonly SpeedTreeWindAsset Asset;
            internal readonly Bounds WorldBounds;
            internal LocalWind Local;

            internal TerrainTreeWind(SpeedTreeWindAsset asset, Bounds worldBounds)
            {
                Asset = asset;
                WorldBounds = worldBounds;
            }
        }

        /// <summary>A local wind and the trees (or Terrain tree instance) that draw with it (its
        /// first tree's bounds say which zones reach it).</summary>
        internal sealed class LocalWind
        {
            /// <summary>The local wind, of the asset's kind (SpeedTree 8 or 9).</summary>
            internal readonly SpeedTreeWindMotion Wind;
            internal readonly SpeedTreeWindAsset Asset;
            internal readonly List<Tree> Trees = new List<Tree>();
            internal TerrainTreeWind TerrainTree;

            internal LocalWind(SpeedTreeWindAsset asset)
            {
                Asset = asset;
                Wind = asset.IsSpeedTree8 ? new SpeedTree8WindState() : new SpeedTreeWindState();
            }
        }

        /// <summary>The asset's own wind (SpeedTree 8 or 9).</summary>
        static SpeedTreeWindMotion AssetWind(SpeedTreeWindAsset asset) => asset.IsSpeedTree8 ? asset.Wind8 : asset.Wind;

        static int[] Ids()
        {
            string[] names =
            {
                "_ST_WindVector", "_ST_TreeExtents_SharedHeightStart", "_ST_BranchStretchLimits",
                "_ST_Shared_NoisePosTurbulence_Independence", "_ST_Shared_Bend_Oscillation_Turbulence_Flexibility",
                "_ST_Branch1_NoisePosTurbulence_Independence", "_ST_Branch1_Bend_Oscillation_Turbulence_Flexibility",
                "_ST_Branch2_NoisePosTurbulence_Independence", "_ST_Branch2_Bend_Oscillation_Turbulence_Flexibility",
                "_ST_Ripple_NoisePosTurbulence_Independence", "_ST_Ripple_Planar_Directional_Flexibility_Shimmer",
            };
            var ids = new int[SpeedTreeWindState.ConstantCount];
            for (int i = 0; i < names.Length; i++)
            {
                ids[i] = Shader.PropertyToID(names[i]);
                ids[SpeedTreeWindState.HistoryOffset + i] = Shader.PropertyToID(names[i].Insert(4, "History"));
            }
            return ids;
        }

        /// <summary>The SpeedTree 8 constants (Unity 6000.0.71f1's SpeedTreeWind buffer of 15, and
        /// SpeedTreeWindHistory, each name with "History" after it).</summary>
        static int[] Ids8()
        {
            string[] names =
            {
                "_ST_WindVector", "_ST_WindGlobal", "_ST_WindBranch", "_ST_WindBranchTwitch", "_ST_WindBranchWhip",
                "_ST_WindBranchAnchor", "_ST_WindBranchAdherences", "_ST_WindTurbulences", "_ST_WindLeaf1Ripple",
                "_ST_WindLeaf1Tumble", "_ST_WindLeaf1Twitch", "_ST_WindLeaf2Ripple", "_ST_WindLeaf2Tumble",
                "_ST_WindLeaf2Twitch", "_ST_WindFrondRipple",
            };
            var ids = new int[SpeedTree8WindState.ConstantCount];
            for (int i = 0; i < names.Length; i++)
            {
                ids[i] = Shader.PropertyToID(names[i]);
                ids[SpeedTree8WindState.HistoryOffset + i] = Shader.PropertyToID(names[i] + "History");
            }
            return ids;
        }

        internal static void Register(SpeedTreeWindAsset asset)
        {
            if (asset.m_NativeWindIndex >= 0 && asset.m_NativeWindIndex < s_Assets.Count
                && ReferenceEquals(s_Assets[asset.m_NativeWindIndex], asset))
                return;
            if (!s_Assets.Contains(asset))
            {
                asset.m_NativeWindIndex = s_Assets.Count;
                s_Assets.Add(asset);
                s_SyncedNativeWindEpoch = 0;
            }
        }

        internal static void Unregister(SpeedTreeWindAsset asset)
        {
            if (!s_Assets.Remove(asset)) return;
            asset.m_NativeWindIndex = -1;
            for (int i = 0; i < s_Assets.Count; i++) s_Assets[i].m_NativeWindIndex = i;
            s_TreeRegistryEpoch++;
            s_SyncedNativeWindEpoch = 0;
        }

        internal static void TreeWindAssetChanged() => s_TreeRegistryEpoch++;

        internal static void TreeEnabled(Tree tree)
        {
            if (s_Trees.TryAdd(tree.m_GameObject, tree)) s_TreeRegistryEpoch++;
        }

        internal static void TreeDisabled(Tree tree)
        {
            if (s_Trees.TryGetValue(tree.m_GameObject, out var known) && ReferenceEquals(known, tree))
            {
                s_Trees.Remove(tree.m_GameObject);
                s_TreeRegistryEpoch++;
            }
            Detach(tree);
        }

        /// <summary>Takes a tree off its local wind, which ends with its last tree.</summary>
        internal static void Detach(Tree tree)
        {
            var local = tree.m_LocalWind;
            if (local == null) return;
            tree.m_LocalWind = null;
            local.Trees.Remove(tree);
            if (local.Trees.Count == 0 && local.TerrainTree == null) s_Locals.Remove(local);
            s_TreeRegistryEpoch++;
        }

        /// <summary>Releases any active local wind owned by a placed Terrain SpeedTree instance.</summary>
        internal static void DetachTerrain(TerrainTreeWind instance)
        {
            var local = instance?.Local;
            if (local == null) return;
            instance.Local = null;
            local.TerrainTree = null;
            if (local.Trees.Count == 0) s_Locals.Remove(local);
        }

        /// <summary>PreUpdate.WindUpdate.</summary>
        internal static void Update()
        {
            if (WindZone.All.Count == 0 && s_Assets.Count == 0 && s_Locals.Count == 0 && !s_AnyWind && !s_AnySpherical)
                return;
            bool prevSpherical = s_AnySpherical;
            bool prevAnyWind = s_AnyWind;
            bool prevHadLocals = s_Locals.Count > 0;
            var wind = Vector3.zero;
            s_AnySpherical = false;
            foreach (var zone in WindZone.All)
            {
                if (zone.mode == WindZoneMode.Spherical)
                {
                    s_AnySpherical = true;
                    continue;
                }
                var d = zone.SpeedTreeDirection();
                float main = zone.windMain;
                wind = new Vector3(wind.x + d.x * main, wind.y + d.y * main, wind.z + main * d.z);
            }
            float strength = MathF.Sqrt((wind.x * wind.x + wind.y * wind.y) + wind.z * wind.z);
            var direction = strength != 0f ? new Vector3(wind.x / strength, wind.y / strength, wind.z / strength) : wind;
            float time = (float)Time.s_Time;
            bool blowing = false;
            foreach (var asset in s_Assets)
            {
                if (asset.IsSpeedTree8)
                {
                    asset.Wind8.Update(time, direction, strength, asset.Config8);
                    blowing |= asset.Wind8.Blowing;
                    continue;
                }
                asset.Wind.Update(time, direction, strength, ref asset.Config);
                blowing |= asset.Wind.Blowing;
            }
            s_Directional = wind;
            UpdateLocals(time);
            s_AnyWind = wind.x != 0f || wind.y != 0f || wind.z != 0f || s_AnySpherical || blowing || s_Locals.Count > 0;
            if (s_AnySpherical != prevSpherical
                || (!prevAnyWind && s_AnyWind)
                || ((s_Locals.Count > 0) != prevHadLocals))
            {
                s_TreeRegistryEpoch++;
            }
            if (s_Assets.Count > 0)
            {
                s_WindEpoch = unchecked(++s_WindEpoch == 0 ? 1 : s_WindEpoch);
                GfxStream.InvalidateDrawPropertyReuse();
            }
        }

        /// <summary>Advances the local winds after their assets' winds. A local wind that has
        /// become its asset's wind again gives up one tree a frame (its first; Unity's order is
        /// unmeasured, and the constants tests/projects/speedtree9wind records do not show it:
        /// they are the same with the last tree given up first, as a tree that leaves takes an
        /// asset's wind within <see cref="SpeedTreeWindState.Close"/> of its local wind); one
        /// whose asset is gone gives up all of them.</summary>
        static void UpdateLocals(float time)
        {
            for (int i = 0; i < s_Locals.Count; i++)
            {
                var local = s_Locals[i];
                var asset = local.Asset;
                if (asset == null)
                {
                    if (local.TerrainTree != null)
                    {
                        local.TerrainTree.Local = null;
                        local.TerrainTree = null;
                    }
                    foreach (var tree in local.Trees) tree.m_LocalWind = null;
                    local.Trees.Clear();
                    s_Locals.RemoveAt(i--);
                    continue;
                }
                if (local.TerrainTree != null)
                {
                    var terrainSpherical = SphericalWind(local.TerrainTree.WorldBounds);
                    if (!local.Wind.UpdateLocal(time, s_Directional, terrainSpherical, AssetWind(asset), asset)) continue;
                    local.TerrainTree.Local = null;
                    local.TerrainTree = null;
                    s_Locals.RemoveAt(i--);
                    continue;
                }
                // A safety net: destroying a tree detaches it. A destroyed first tree leaves, and
                // the same place is looked at again (the next wind, or this one's next tree).
                if (local.Trees.Count == 0 || local.Trees[0] == null)
                {
                    if (local.Trees.Count > 0) Detach(local.Trees[0]);
                    else s_Locals.RemoveAt(i);
                    i--;
                    continue;
                }
                var spherical = SphericalWind(TreeBounds(local.Trees[0]));
                if (!local.Wind.UpdateLocal(time, s_Directional, spherical, AssetWind(asset), asset)) continue;
                var first = local.Trees[0];
                Detach(first);
                if (local.Trees.Count == 0) i--;
            }
        }

        /// <summary>The wind of the active spherical zones at bounds: each zone whose radius
        /// reaches the bounds blows at its main wind from its position toward the bounds' center
        /// raised by a quarter of their height (Unity 6000.0.71f1, tests/projects/speedtree9wind).</summary>
        internal static Vector3 SphericalWind(Bounds bounds)
        {
            var sum = Vector3.zero;
            foreach (var zone in WindZone.All)
            {
                if (zone.mode != WindZoneMode.Spherical) continue;
                var position = zone.transform.position;
                float radius = zone.radius;
                // A zone without radius reaches nothing (unmeasured).
                if (!(radius > 0f) || 1f - bounds.SqrDistanceUnchecked(position) / (radius * radius) <= 0f) continue;
                Vector3 center = bounds.center, extents = bounds.extents;
                float x = center.x - position.x;
                float y = ((center.y + extents.y) - (center.y - extents.y)) * 0.25f + center.y - position.y;
                float z = center.z - position.z;
                float length = MathF.Sqrt((x * x + y * y) + z * z);
                // A zone exactly at the point blows nowhere (unmeasured).
                if (length == 0f) continue;
                float main = zone.windMain;
                sum = new Vector3(sum.x + x / length * main, sum.y + y / length * main, sum.z + z / length * main);
            }
            return sum;
        }

        /// <summary>The bounds the spherical zones reach a tree by: those of its LOD group's
        /// renderers with a Tree together (levels it does not draw included), else its renderer's
        /// (Unity 6000.0.71f1, tests/projects/speedtree9wind `SplitGroup`: a zone reaching only the
        /// moved renderer of a level the group does not draw gives the drawn level a local wind).</summary>
        static Bounds TreeBounds(Tree tree)
        {
            var renderer = tree.m_GameObject.GetComponent<MeshRenderer>();
            if (renderer is null) return new Bounds(tree.transform.position, Vector3.zero);
            var group = renderer.m_LODGroup;
            if (group is null || !group) return renderer.bounds;
            bool any = false;
            var bounds = default(Bounds);
            foreach (var lod in group.m_LODs)
            {
                if (lod.renderers == null) continue;
                foreach (var member in lod.renderers)
                {
                    if (member == null || member.m_GameObject.GetComponent<Tree>() is null) continue;
                    if (any) bounds.Encapsulate(member.bounds);
                    else bounds = member.bounds;
                    any = true;
                }
            }
            return any ? bounds : renderer.bounds;
        }

        /// <summary>The tree whose local wind a tree shares: the first renderer of its LOD group
        /// whose Tree has the same wind asset, else the tree itself.</summary>
        static Tree Sharer(Tree tree, Renderer renderer, SpeedTreeWindAsset asset)
        {
            var group = renderer.m_LODGroup;
            if (group is null || !group) return tree;
            foreach (var lod in group.m_LODs)
            {
                if (lod.renderers == null) continue;
                foreach (var member in lod.renderers)
                {
                    if (member == null) continue;
                    // An inactive level counts as the bounds do (unmeasured); its local wind is
                    // still updated.
                    var other = member.m_GameObject.GetComponent<Tree>();
                    if (other is not null && ReferenceEquals(other.windAsset, asset)) return other;
                }
            }
            return tree;
        }

        /// <summary>
        /// The wind a tree's draw takes: its local wind's, else its asset's. A tree drawn while
        /// spherical zones blow on it and without a local wind gets one after the draw (its group's
        /// sharer gets it first; the tree joins it at a later draw); when the asset's wind has
        /// strength it starts from the asset's wind, otherwise from rest (tests/projects/speedtree9wind LateSettled).
        /// </summary>
        static SpeedTreeWindMotion WindOf(Tree tree, Renderer renderer, SpeedTreeWindAsset asset)
        {
            var local = tree.m_LocalWind;
            if (local != null) return local.Wind;
            if (s_AnySpherical) Join(tree, renderer, asset);
            return AssetWind(asset);
        }

        static void Join(Tree tree, Renderer renderer, SpeedTreeWindAsset asset)
        {
            var spherical = SphericalWind(TreeBounds(tree));
            // Zones whose winds cancel exactly at the tree start no local wind (Unity 6000.0.71f1,
            // tests/projects/speedtree9wind `Cancelled`, measured with no directional wind).
            if (spherical.x == 0f && spherical.y == 0f && spherical.z == 0f) return;
            var sharer = Sharer(tree, renderer, asset);
            if (sharer.m_LocalWind != null)
            {
                if (ReferenceEquals(sharer, tree)) return;
                tree.m_LocalWind = sharer.m_LocalWind;
                sharer.m_LocalWind.Trees.Add(tree);
                return;
            }
            var local = new LocalWind(asset);
            local.Trees.Add(sharer);
            sharer.m_LocalWind = local;
            s_Locals.Add(local);
            var wind = new Vector3(s_Directional.x + spherical.x, s_Directional.y + spherical.y, s_Directional.z + spherical.z);
            var assetWind = AssetWind(asset);
            local.Wind.Begin(assetWind, wind, asset, assetWind.DrawnStrength != 0f);
        }

        /// <summary>The number of float4 wind parameters per drawer tree instance (the SpeedTree 8
        /// layout's 15 and one spare; SpeedTree 9 uses the first 11).</summary>
        const int BufferParams = 16;

        /// <summary>Whether the GPU Resident Drawer treats a renderer as a SpeedTree tree (its
        /// instances get wind parameters): its object has a Tree with a wind asset (Unity
        /// 6000.0.71f1, tests/projects/residentdrawer speedtree, whose trees all have one; a Tree
        /// without a wind asset is unmeasured).</summary>
        internal static bool HasTree(MeshRenderer renderer)
        {
            var tree = renderer.m_GameObject.GetComponent<Tree>();
            return tree is not null && tree.windAsset is not null;
        }

        /// <summary>
        /// SpeedTreeWindManager.UpdateWindAndWriteBufferWindParams: the wind parameters of the
        /// drawer's visible trees (by renderer ID) for its upload buffer (Unity 6000.0.71f1,
        /// tests/projects/residentdrawer speedtree). While the world has no wind (see
        /// <see cref="Update"/>) every listed instance gets zeros; so does it outside Play mode
        /// (unmeasured: the probe records Play mode only). Otherwise a tree with a wind asset gets
        /// its wind's 11 constants (a SpeedTree 8 tree its 15, in the order of the SpeedTree 8
        /// shaders' DOTS_ST_WindParam0..14; unmeasured), the previous frame's with <paramref name="history"/> (the
        /// drawer asks for those first for a tree that has just become visible, then copies them
        /// into its history parameters); a renderer without per-object motion vectors gets zeros
        /// for the history. The parameters the layout does not use, and those of an
        /// instance that is no longer a tree with a live wind asset (its Tree or asset was
        /// removed after the drawer took it), get zeros: the drawer uploads every parameter of
        /// every listed instance from a buffer it does not clear (what the Editor uploads for
        /// them is unmeasured).
        /// </summary>
        internal static unsafe void WriteBuffer(ReadOnlySpan<int> renderersID, in SpeedTreeWindParamsBufferIterator buffer, bool history)
        {
            uint* data = (uint*)buffer.bufferPtr;
            bool wind = Application.isPlaying && s_AnyWind;
            for (int i = 0; i < renderersID.Length; i++)
            {
                int at = buffer.uintStride * i;
                if (!wind)
                {
                    ClearParams(data, buffer, at);
                    continue;
                }
                if (s_Trees.Count == 0 || !(ObjectRegistry.FindById(renderersID[i]) is MeshRenderer renderer) ||
                    !s_Trees.TryGetValue(renderer.m_GameObject, out var tree) || tree.windAsset == null)
                {
                    ClearParams(data, buffer, at);
                    continue;
                }
                if (tree.windAsset.IsSpeedTree8)
                {
                    if (!s_SpeedTree8DrawerReported)
                    {
                        s_SpeedTree8DrawerReported = true;
                        Stubs.Ignored("SpeedTree 8 wind in the GPU Resident Drawer",
                            "gets the 15 constants in the SpeedTree 8 shaders' parameter order (unmeasured)");
                    }
                    if (history && renderer.m_MotionVectorGenerationMode != MotionVectorGenerationMode.Object)
                    {
                        ClearParams(data, buffer, at);
                        continue;
                    }
                    var eight = WindOf(tree, renderer, tree.windAsset).Constants;
                    int first = history ? SpeedTree8WindState.HistoryOffset : 0;
                    for (int p = 0; p < SpeedTree8WindState.HistoryOffset; p++)
                        *(Vector4*)(data + buffer.uintParamOffsets[p] + at) = eight[first + p];
                    ClearParams(data, buffer, at, SpeedTree8WindState.HistoryOffset);
                    continue;
                }
                var values = WindOf(tree, renderer, tree.windAsset).Constants;
                if (history && renderer.m_MotionVectorGenerationMode != MotionVectorGenerationMode.Object)
                {
                    ClearParams(data, buffer, at);
                    continue;
                }
                int from = history ? SpeedTreeWindState.HistoryOffset : 0;
                for (int p = 0; p < SpeedTreeWindState.HistoryOffset; p++)
                    *(Vector4*)(data + buffer.uintParamOffsets[p] + at) = values[from + p];
                ClearParams(data, buffer, at, SpeedTreeWindState.HistoryOffset);
            }
        }

        /// <summary>Whether the session has reported a SpeedTree 8 tree's drawer parameters (tests
        /// clear it).</summary>
        internal static bool s_SpeedTree8DrawerReported;
        /// <summary>Whether the session has reported unmeasured SpeedTree 9 wind on Terrain (tests
        /// clear it).</summary>
        internal static bool s_SpeedTree9TerrainReported;

        /// <summary>Zeros an instance's parameters from <paramref name="first"/> on.</summary>
        static unsafe void ClearParams(uint* data, in SpeedTreeWindParamsBufferIterator buffer, int at, int first = 0)
        {
            for (int p = first; p < BufferParams; p++) *(Vector4*)(data + buffer.uintParamOffsets[p] + at) = Vector4.zero;
        }

        /// <summary>Replaces a standalone non-SpeedTree <see cref="Tree"/> mesh renderer's root
        /// property block with local-space <c>_Wind</c> before <see cref="Renderer.DrawnMaterial"/>
        /// runs, matching Unity 6000.0.71f1 (<c>tests/projects/treewind</c> <c>standalone.*</c>,
        /// including <c>mpbHasBlockAfterRender</c>, <c>mpbGetWindAfterRender</c>, and zero-wind
        /// <c>mpbNoWind*</c>).</summary>
        internal static void PrepareSimpleWind(Renderer renderer)
        {
            if (s_Trees.Count == 0 || renderer is not MeshRenderer)
                return;
            if (!s_Trees.TryGetValue(renderer.m_GameObject, out var tree) || tree.hasSpeedTreeWind) return;
            if (!Compat.RenderingMeasured)
            {
                if (WindZone.All.Count > 0 || renderer.HasPropertyBlock())
                    Stubs.Ignored("UnityEngine.Tree._Wind", "standalone Tree simple wind (_Wind) is unmeasured for this Unity release family");
                return;
            }
            Vector4 simpleWind = WindZone.ComputeWindForce(renderer.bounds, Time.timeSinceLevelLoad);
            if (simpleWind != Vector4.zero)
            {
                Vector3 local = renderer.transform.InverseTransformDirection(new Vector3(simpleWind.x, simpleWind.y, simpleWind.z));
                simpleWind = new Vector4(local.x, local.y, local.z, simpleWind.w);
            }
            var block = renderer.m_OwnBlock ??= new MaterialPropertyBlock();
            bool changed = block.ReplaceWithBoxedVector(s_SimpleWindId, tree.SimpleWindBox(), simpleWind);
            if (changed || !ReferenceEquals(renderer.m_PropertyBlock, block))
            {
                renderer.m_PropertyBlock = block;
                renderer.Dirty();
            }
        }

        /// <summary>Whether a Terrain SpeedTree material disables wind: SpeedTree 7/8 checks
        /// <c>_WindQuality == 0</c> or missing (measured in Unity 6000.0.71f1,
        /// <c>tests/projects/speedtree7wind</c> <c>TerrainNoWind</c>); SpeedTree 9 checks all four
        /// wind-part flags (<c>_WIND_SHARED</c>, <c>_WIND_BRANCH1</c>, <c>_WIND_BRANCH2</c>,
        /// <c>_WIND_RIPPLE</c>) being zero or missing (unmeasured on Terrain).</summary>
        internal static bool ShouldDisableTerrainWind(Material material, SpeedTreeWindAsset asset)
        {
            if (material == null || asset == null) return true;
            if (asset.IsSpeedTree8)
                return !material.HasFloat(s_WindQualityId) || material.GetFloat(s_WindQualityId) == 0f;
            return (!material.HasFloat(s_WindSharedId) || material.GetFloat(s_WindSharedId) == 0f)
                && (!material.HasFloat(s_WindBranch1Id) || material.GetFloat(s_WindBranch1Id) == 0f)
                && (!material.HasFloat(s_WindBranch2Id) || material.GetFloat(s_WindBranch2Id) == 0f)
                && (!material.HasFloat(s_WindRippleId) || material.GetFloat(s_WindRippleId) == 0f);
        }

        /// <summary>Binds SpeedTree wind constants for a placed Terrain SpeedTree instance. Unlike
        /// standalone trees, Terrain mesh LODs bind their wind constants immediately (even before
        /// any WindZone exists) and check spherical zones directly at draw time; billboard LODs do
        /// not bind wind constants in Unity 6000.0.71f1 (<c>tests/projects/speedtree7wind</c>).</summary>
        internal static Dictionary<int, object> ApplyTerrain(TerrainTreeWind instance, Material material, bool isBillboard,
            MotionVectorGenerationMode motionVectors, Dictionary<int, object> properties)
        {
            bool owned = false;
            return ApplyTerrain(instance, material, isBillboard, motionVectors, properties, ref owned);
        }

        static bool TryResolveTerrainWind(TerrainTreeWind instance, Material material, bool isBillboard,
            out SpeedTreeWindAsset asset, out SpeedTreeWindMotion wind)
        {
            asset = null;
            wind = null;
            if (instance == null || instance.Asset == null) return false;
            if (!Compat.RenderingMeasured)
            {
                Stubs.Ignored("Terrain SpeedTree wind", "Terrain SpeedTree wind binding is unmeasured for this Unity release family");
                return false;
            }
            if (isBillboard) return false;
            asset = instance.Asset;
            if (!asset.IsSpeedTree8 && !s_SpeedTree9TerrainReported)
            {
                s_SpeedTree9TerrainReported = true;
                Stubs.Ignored("SpeedTree 9 wind on Terrain", "Terrain SpeedTree 9 wind binding is unmeasured in Unbound");
            }
            if (ShouldDisableTerrainWind(material, asset)) return false;

            if (instance.Local != null)
            {
                wind = instance.Local.Wind;
            }
            else
            {
                var assetWind = AssetWind(asset);
                var spherical = SphericalWind(instance.WorldBounds);
                if (spherical.x != 0f || spherical.y != 0f || spherical.z != 0f)
                {
                    var local = new LocalWind(asset) { TerrainTree = instance };
                    instance.Local = local;
                    s_Locals.Add(local);
                    var total = new Vector3(s_Directional.x + spherical.x, s_Directional.y + spherical.y, s_Directional.z + spherical.z);
                    local.Wind.Begin(assetWind, total, asset, assetWind.DrawnStrength != 0f);
                }
                wind = assetWind;
            }
            return true;
        }

        internal static Dictionary<int, object> ApplyTerrain(TerrainTreeWind instance, Material material, bool isBillboard,
            MotionVectorGenerationMode motionVectors, Dictionary<int, object> properties, ref bool owned)
        {
            if (!TryResolveTerrainWind(instance, material, isBillboard, out var asset, out var wind)) return properties;

            bool withHistory = motionVectors == MotionVectorGenerationMode.Object;
            var values = wind.Constants;
            var merged = DrawPropertyPool.EnsureMutable(properties, ref owned);
            var ids = asset.IsSpeedTree8 ? s_Ids8 : s_Ids;
            int historyOffset = asset.IsSpeedTree8 ? SpeedTree8WindState.HistoryOffset : SpeedTreeWindState.HistoryOffset;
            int count = withHistory ? ids.Length : historyOffset;
            for (int i = 0; i < count; i++) merged[ids[i]] = DrawPropertyPool.Vector4Box(values[i]);
            return merged;
        }

        static DrawPropertyBuffer ApplyTerrainToBuffer(TerrainTreeWind instance, Material material, bool isBillboard,
            MotionVectorGenerationMode motionVectors, DrawPropertyBuffer current, DrawPropertyBuffer scratch)
        {
            if (!TryResolveTerrainWind(instance, material, isBillboard, out var asset, out var wind)) return current;

            bool withHistory = motionVectors == MotionVectorGenerationMode.Object;
            var values = wind.Constants;
            if (!ReferenceEquals(current, scratch)) scratch.CopyFrom(current);
            var ids = asset.IsSpeedTree8 ? s_Ids8 : s_Ids;
            int historyOffset = asset.IsSpeedTree8 ? SpeedTree8WindState.HistoryOffset : SpeedTreeWindState.HistoryOffset;
            int count = withHistory ? ids.Length : historyOffset;
            for (int i = 0; i < count; i++) scratch.SetVector(ids[i], values[i]);
            return scratch;
        }

        internal static bool HasWindTrees => s_Trees.Count > 0;
        internal static int TreeRegistryEpoch => s_TreeRegistryEpoch;
        internal static bool IsWindTree(GameObject go) => s_Trees.Count > 0 && go != null && s_Trees.ContainsKey(go);
        internal static bool AnyWind => s_AnyWind;
        static int s_TreeRegistryEpoch = 1;
        static int s_WindEpoch = 1;
        static int s_SyncedNativeWindEpoch;
        static uint s_SyncedNativeStreamEpoch;
        static int s_SyncedNativeResetEpoch;
        static uint s_InternedWindStreamEpoch;
        static uint[] s_NativeIds9;
        static uint[] s_NativeIds8;
        static uint s_NativeAnimation8;
        static uint s_NativeAnimationHistory8;
        static NativeWindProfileRange[] s_NativeWindRanges = Array.Empty<NativeWindProfileRange>();
        static NativeWindProp[] s_NativeWindProps = Array.Empty<NativeWindProp>();

        const uint NativeProfileZero9 = 1u;
        const uint NativeProfileZero8 = 2u;
        const uint NativeProfileAssetsBase = 3u;

        /// <summary>
        /// Resolves a standalone <see cref="MeshRenderer"/>'s native <c>DrawTable</c> SpeedTree wind
        /// profile ID when it uses a shared asset/zero wind profile (no spherical/local wind and no
        /// non-SpeedTree simple <c>_Wind</c>). Returns <c>false</c> when the renderer must stay on the
        /// managed fallback path.
        /// </summary>
        internal static bool TryGetNativeWindProfile(MeshRenderer renderer, out uint profileId, out Tree pendingMarkTree)
        {
            profileId = 0u;
            pendingMarkTree = null;
            if (s_Trees.Count == 0 || !s_Trees.TryGetValue(renderer.m_GameObject, out var tree))
                return true;
            var asset = tree.windAsset;
            if (asset == null)
                return false;
            if (tree.m_LocalWind != null || s_AnySpherical)
                return false;
            int idx = asset.m_NativeWindIndex;
            if (idx < 0 || idx >= s_Assets.Count || !ReferenceEquals(s_Assets[idx], asset))
                return false;
            bool drawn = tree.m_DrawnWithWind;
            if (!drawn && !s_AnyWind)
            {
                profileId = asset.IsSpeedTree8 ? NativeProfileZero8 : NativeProfileZero9;
                return true;
            }
            bool objectMotion = renderer.m_MotionVectorGenerationMode == MotionVectorGenerationMode.Object;
            profileId = NativeProfileAssetsBase + (uint)(idx * 2 + (objectMotion ? 1 : 0));
            pendingMarkTree = drawn ? null : tree;
            return true;
        }

        /// <summary>Uploads the shared SpeedTree wind uniform profiles to native <c>RenderWorld</c>
        /// once per frame (or stream/world reset) so native <c>DrawTable</c> passes emit wind trees
        /// with zero managed fallback replay.</summary>
        internal static void SyncNativeWindProfiles()
        {
            if (s_Trees.Count == 0 || !RenderWorldNative.HasNative) return;
            uint streamEpoch = GfxStream.CurrentStreamEpoch;
            int resetEpoch = RenderWorldNative.ResetEpoch;
            if (s_WindEpoch == s_SyncedNativeWindEpoch
                && streamEpoch == s_SyncedNativeStreamEpoch
                && resetEpoch == s_SyncedNativeResetEpoch)
                return;

            if (s_NativeIds9 == null) s_NativeIds9 = new uint[s_Ids.Length];
            if (s_NativeIds8 == null) s_NativeIds8 = new uint[s_Ids8.Length];
            if (s_InternedWindStreamEpoch != streamEpoch)
            {
                for (int i = 0; i < s_Ids.Length; i++)
                    s_NativeIds9[i] = GfxStream.InternPropertyIdForNative(s_Ids[i]);
                for (int i = 0; i < s_Ids8.Length; i++)
                    s_NativeIds8[i] = GfxStream.InternPropertyIdForNative(s_Ids8[i]);
                s_NativeAnimation8 = GfxStream.InternPropertyIdForNative(s_Animation8);
                s_NativeAnimationHistory8 = GfxStream.InternPropertyIdForNative(s_AnimationHistory8);
                s_InternedWindStreamEpoch = GfxStream.CurrentStreamEpoch;
            }

            int assetCount = s_Assets.Count;
            int rangeCount = (int)NativeProfileAssetsBase + assetCount * 2;
            int totalProps = s_Ids.Length + s_Ids8.Length;
            for (int k = 0; k < assetCount; k++)
            {
                var asset = s_Assets[k];
                asset.m_NativeWindIndex = k;
                totalProps += 2 * (asset.IsSpeedTree8 ? (s_Ids8.Length + 2) : s_Ids.Length);
            }

            if (s_NativeWindRanges.Length < rangeCount)
                s_NativeWindRanges = new NativeWindProfileRange[Math.Max(rangeCount, s_NativeWindRanges.Length * 2)];
            if (s_NativeWindProps.Length < totalProps)
                s_NativeWindProps = new NativeWindProp[Math.Max(totalProps, s_NativeWindProps.Length * 2)];

            s_NativeWindRanges[0] = default;
            int propCursor = 0;

            // Profile 1: Zero9 (undrawn SpeedTree 9 tree).
            s_NativeWindRanges[NativeProfileZero9] = new NativeWindProfileRange
            {
                Offset = (uint)propCursor,
                Len = (uint)s_Ids.Length,
            };
            for (int i = 0; i < s_Ids.Length; i++)
                s_NativeWindProps[propCursor++] = new NativeWindProp { StrId = s_NativeIds9[i], Value = Vector4.zero };

            // Profile 2: Zero8 (undrawn SpeedTree 8 tree, without _ST_WindAnimation).
            s_NativeWindRanges[NativeProfileZero8] = new NativeWindProfileRange
            {
                Offset = (uint)propCursor,
                Len = (uint)s_Ids8.Length,
            };
            for (int i = 0; i < s_Ids8.Length; i++)
                s_NativeWindProps[propCursor++] = new NativeWindProp { StrId = s_NativeIds8[i], Value = Vector4.zero };

            for (int k = 0; k < assetCount; k++)
            {
                var asset = s_Assets[k];
                int baseProfile = (int)NativeProfileAssetsBase + k * 2;
                if (asset.IsSpeedTree8)
                {
                    var eight = asset.Wind8.Constants;
                    for (int m = 0; m < 2; m++)
                    {
                        var past = m != 0 ? eight : s_Zero8;
                        s_NativeWindRanges[baseProfile + m] = new NativeWindProfileRange
                        {
                            Offset = (uint)propCursor,
                            Len = (uint)(s_Ids8.Length + 2),
                        };
                        for (int i = 0; i < SpeedTree8WindState.HistoryOffset; i++)
                            s_NativeWindProps[propCursor++] = new NativeWindProp { StrId = s_NativeIds8[i], Value = eight[i] };
                        for (int i = SpeedTree8WindState.HistoryOffset; i < s_Ids8.Length; i++)
                            s_NativeWindProps[propCursor++] = new NativeWindProp { StrId = s_NativeIds8[i], Value = past[i] };
                        s_NativeWindProps[propCursor++] = new NativeWindProp { StrId = s_NativeAnimation8, Value = Vector4.zero };
                        s_NativeWindProps[propCursor++] = new NativeWindProp { StrId = s_NativeAnimationHistory8, Value = Vector4.zero };
                    }
                }
                else
                {
                    var values = asset.Wind.Constants;
                    for (int m = 0; m < 2; m++)
                    {
                        var history = m != 0 ? values : s_Zero;
                        s_NativeWindRanges[baseProfile + m] = new NativeWindProfileRange
                        {
                            Offset = (uint)propCursor,
                            Len = (uint)s_Ids.Length,
                        };
                        for (int i = 0; i < SpeedTreeWindState.HistoryOffset; i++)
                            s_NativeWindProps[propCursor++] = new NativeWindProp { StrId = s_NativeIds9[i], Value = values[i] };
                        for (int i = SpeedTreeWindState.HistoryOffset; i < s_Ids.Length; i++)
                            s_NativeWindProps[propCursor++] = new NativeWindProp { StrId = s_NativeIds9[i], Value = history[i] };
                    }
                }
            }

            RenderWorldNative.DrawTableSetWindProfiles(
                s_NativeWindRanges.AsSpan(0, rangeCount),
                s_NativeWindProps.AsSpan(0, propCursor));
            s_SyncedNativeWindEpoch = s_WindEpoch;
            s_SyncedNativeStreamEpoch = GfxStream.CurrentStreamEpoch;
            s_SyncedNativeResetEpoch = resetEpoch;
        }
        static Dictionary<int, object> s_ZeroProps;
        static Dictionary<int, object> s_Zero8Props;
        static DrawPropertyBuffer s_ZeroBuffer;
        static DrawPropertyBuffer s_Zero8Buffer;

        static Dictionary<int, object> ZeroProps()
        {
            if (s_ZeroProps != null) return s_ZeroProps;
            var d = new Dictionary<int, object>(s_Ids.Length);
            for (int i = 0; i < s_Ids.Length; i++) d[s_Ids[i]] = s_ZeroVector;
            return s_ZeroProps = d;
        }

        static Dictionary<int, object> Zero8Props()
        {
            if (s_Zero8Props != null) return s_Zero8Props;
            var d = new Dictionary<int, object>(s_Ids8.Length);
            for (int i = 0; i < s_Ids8.Length; i++) d[s_Ids8[i]] = s_ZeroVector;
            return s_Zero8Props = d;
        }

        static DrawPropertyBuffer ZeroBuffer()
        {
            if (s_ZeroBuffer != null) return s_ZeroBuffer;
            var b = new DrawPropertyBuffer(s_Ids.Length);
            for (int i = 0; i < s_Ids.Length; i++) b.SetVector(s_Ids[i], Vector4.zero);
            return s_ZeroBuffer = b;
        }

        static DrawPropertyBuffer Zero8Buffer()
        {
            if (s_Zero8Buffer != null) return s_Zero8Buffer;
            var b = new DrawPropertyBuffer(s_Ids8.Length);
            for (int i = 0; i < s_Ids8.Length; i++) b.SetVector(s_Ids8[i], Vector4.zero);
            return s_Zero8Buffer = b;
        }

        static DrawPropertyBuffer SharedAssetWindBuffer(SpeedTreeWindAsset asset, bool objectMotion)
        {
            int epoch = s_WindEpoch;
            if (objectMotion)
            {
                if (asset.m_SharedWindMotionBuffer != null && asset.m_SharedWindMotionBufferEpoch == epoch)
                    return asset.m_SharedWindMotionBuffer;
            }
            else if (asset.m_SharedWindStaticBuffer != null && asset.m_SharedWindStaticBufferEpoch == epoch)
            {
                return asset.m_SharedWindStaticBuffer;
            }

            if (asset.IsSpeedTree8)
            {
                var eight = asset.Wind8.Constants;
                var past = objectMotion ? eight : s_Zero8;
                var b = (objectMotion ? asset.m_SharedWindMotionBuffer : asset.m_SharedWindStaticBuffer)
                    ?? new DrawPropertyBuffer(s_Ids8.Length + 2);
                for (int i = 0; i < SpeedTree8WindState.HistoryOffset; i++) b.SetVector(s_Ids8[i], eight[i]);
                for (int i = SpeedTree8WindState.HistoryOffset; i < s_Ids8.Length; i++) b.SetVector(s_Ids8[i], past[i]);
                b.SetVector(s_Animation8, Vector4.zero);
                b.SetVector(s_AnimationHistory8, Vector4.zero);
                if (objectMotion) { asset.m_SharedWindMotionBuffer = b; asset.m_SharedWindMotionBufferEpoch = epoch; }
                else { asset.m_SharedWindStaticBuffer = b; asset.m_SharedWindStaticBufferEpoch = epoch; }
                return b;
            }
            else
            {
                var values = asset.Wind.Constants;
                var history = objectMotion ? values : s_Zero;
                var b = (objectMotion ? asset.m_SharedWindMotionBuffer : asset.m_SharedWindStaticBuffer)
                    ?? new DrawPropertyBuffer(s_Ids.Length);
                for (int i = 0; i < SpeedTreeWindState.HistoryOffset; i++) b.SetVector(s_Ids[i], values[i]);
                for (int i = SpeedTreeWindState.HistoryOffset; i < s_Ids.Length; i++) b.SetVector(s_Ids[i], history[i]);
                if (objectMotion) { asset.m_SharedWindMotionBuffer = b; asset.m_SharedWindMotionBufferEpoch = epoch; }
                else { asset.m_SharedWindStaticBuffer = b; asset.m_SharedWindStaticBufferEpoch = epoch; }
                return b;
            }
        }

        /// <summary>Applies SpeedTree wind constants directly into a reusable typed
        /// <see cref="DrawPropertyBuffer"/> without Dictionary or Vector4 boxing allocations.</summary>
        internal static DrawPropertyBuffer ApplyToBuffer(Renderer renderer, Material material, DrawPropertyBuffer current, DrawPropertyBuffer scratch)
        {
            if (renderer is TreeRenderer terrainTree && terrainTree.m_SpeedTreeWind != null)
                return ApplyTerrainToBuffer(terrainTree.m_SpeedTreeWind, material, terrainTree.m_IsBillboard,
                    terrainTree.m_MotionVectorGenerationMode, current, scratch);
            if (Compat.RenderingMeasured && renderer is not MeshRenderer) return current;
            if (s_Trees.Count == 0 || !s_Trees.TryGetValue(renderer.m_GameObject, out var tree)) return current;
            var asset = tree.windAsset;
            if (asset == null) return current;
            if (s_AnyWind) tree.m_DrawnWithWind = true;
            if ((current == null || current.Count == 0) && tree.m_LocalWind == null && !s_AnySpherical)
            {
                if (!tree.m_DrawnWithWind)
                    return asset.IsSpeedTree8 ? Zero8Buffer() : ZeroBuffer();
                return SharedAssetWindBuffer(asset, renderer.m_MotionVectorGenerationMode == MotionVectorGenerationMode.Object);
            }
            if (!ReferenceEquals(current, scratch)) scratch.CopyFrom(current);
            if (asset.IsSpeedTree8)
            {
                var eight = tree.m_DrawnWithWind ? WindOf(tree, renderer, asset).Constants : s_Zero8;
                var past = renderer.m_MotionVectorGenerationMode == MotionVectorGenerationMode.Object ? eight : s_Zero8;
                for (int i = 0; i < SpeedTree8WindState.HistoryOffset; i++) scratch.SetVector(s_Ids8[i], eight[i]);
                for (int i = SpeedTree8WindState.HistoryOffset; i < s_Ids8.Length; i++) scratch.SetVector(s_Ids8[i], past[i]);
                if (tree.m_DrawnWithWind)
                {
                    scratch.SetVector(s_Animation8, Vector4.zero);
                    scratch.SetVector(s_AnimationHistory8, Vector4.zero);
                }
                return scratch;
            }
            var wind = WindOf(tree, renderer, asset);
            var values = tree.m_DrawnWithWind ? wind.Constants : s_Zero;
            var history = renderer.m_MotionVectorGenerationMode == MotionVectorGenerationMode.Object ? values : s_Zero;
            for (int i = 0; i < SpeedTreeWindState.HistoryOffset; i++) scratch.SetVector(s_Ids[i], values[i]);
            for (int i = SpeedTreeWindState.HistoryOffset; i < s_Ids.Length; i++) scratch.SetVector(s_Ids[i], history[i]);
            return scratch;
        }

        /// <summary>Returns true when <paramref name="renderer"/>'s SpeedTree wind uniforms are
        /// shareable across instances in a batch (either not a wind tree, or using its asset's
        /// shared directional/zero wind with no spherical local wind).</summary>
        internal static bool TryGetBatchWindKey(MeshRenderer renderer, out SpeedTreeWindAsset asset, out bool drawnWithWind, out bool objectMotion)
        {
            asset = null;
            drawnWithWind = false;
            objectMotion = false;
            if (s_Trees.Count == 0 || !s_Trees.TryGetValue(renderer.m_GameObject, out var tree))
                return true;
            var wa = tree.windAsset;
            if (wa == null) return true;
            if (tree.m_LocalWind != null || s_AnySpherical) return false;
            asset = wa;
            drawnWithWind = tree.m_DrawnWithWind || s_AnyWind;
            objectMotion = renderer.m_MotionVectorGenerationMode == MotionVectorGenerationMode.Object;
            return true;
        }

        /// <summary>Marks a coalesced batch member's <see cref="Tree"/> as drawn while wind was
        /// active so subsequent calm frames preserve the same wind-history state as per-draw emission.</summary>
        internal static void MarkDrawnWithWind(Renderer renderer)
        {
            if (!s_AnyWind || renderer == null || s_Trees.Count == 0) return;
            if (s_Trees.TryGetValue(renderer.m_GameObject, out var tree) && tree.windAsset != null)
                tree.m_DrawnWithWind = true;
        }

        static Dictionary<int, object> SharedAssetWindProps(SpeedTreeWindAsset asset, bool objectMotion)
        {
            int epoch = s_WindEpoch;
            if (objectMotion)
            {
                if (asset.m_SharedWindMotionProps != null && asset.m_SharedWindMotionEpoch == epoch)
                    return asset.m_SharedWindMotionProps;
            }
            else if (asset.m_SharedWindStaticProps != null && asset.m_SharedWindStaticEpoch == epoch)
            {
                return asset.m_SharedWindStaticProps;
            }

            if (asset.IsSpeedTree8)
            {
                var eight = asset.Wind8.Constants;
                var past = objectMotion ? eight : s_Zero8;
                var d = (objectMotion ? asset.m_SharedWindMotionProps : asset.m_SharedWindStaticProps)
                    ?? new Dictionary<int, object>(s_Ids8.Length + 2);
                for (int i = 0; i < SpeedTree8WindState.HistoryOffset; i++) d[s_Ids8[i]] = eight[i];
                for (int i = SpeedTree8WindState.HistoryOffset; i < s_Ids8.Length; i++) d[s_Ids8[i]] = past[i];
                d[s_Animation8] = s_ZeroVector;
                d[s_AnimationHistory8] = s_ZeroVector;
                if (objectMotion) { asset.m_SharedWindMotionProps = d; asset.m_SharedWindMotionEpoch = epoch; }
                else { asset.m_SharedWindStaticProps = d; asset.m_SharedWindStaticEpoch = epoch; }
                return d;
            }
            else
            {
                var values = asset.Wind.Constants;
                var history = objectMotion ? values : s_Zero;
                var d = (objectMotion ? asset.m_SharedWindMotionProps : asset.m_SharedWindStaticProps)
                    ?? new Dictionary<int, object>(s_Ids.Length);
                for (int i = 0; i < SpeedTreeWindState.HistoryOffset; i++) d[s_Ids[i]] = values[i];
                for (int i = SpeedTreeWindState.HistoryOffset; i < s_Ids.Length; i++) d[s_Ids[i]] = history[i];
                if (objectMotion) { asset.m_SharedWindMotionProps = d; asset.m_SharedWindMotionEpoch = epoch; }
                else { asset.m_SharedWindStaticProps = d; asset.m_SharedWindStaticEpoch = epoch; }
                return d;
            }
        }

        /// <summary>A draw's properties with the wind constants of its renderer's tree, if it has
        /// one. Standalone <see cref="BillboardRenderer"/> components do not bind SpeedTree wind in
        /// Unity 6000.0.71f1 (<c>tests/projects/speedtree7wind</c>); the previous frame's constants
        /// are only for a renderer that draws per-object motion vectors (others draw with zeros
        /// there).</summary>
        internal static Dictionary<int, object> Apply(Renderer renderer, Dictionary<int, object> properties) =>
            Apply(renderer, null, properties);

        internal static Dictionary<int, object> Apply(Renderer renderer, Material material, Dictionary<int, object> properties)
        {
            bool owned = false;
            return Apply(renderer, material, properties, ref owned);
        }

        internal static Dictionary<int, object> Apply(Renderer renderer, Material material, Dictionary<int, object> properties, ref bool owned)
        {
            if (renderer is TreeRenderer terrainTree && terrainTree.m_SpeedTreeWind != null)
                return ApplyTerrain(terrainTree.m_SpeedTreeWind, material, terrainTree.m_IsBillboard,
                    terrainTree.m_MotionVectorGenerationMode, properties, ref owned);
            if (Compat.RenderingMeasured && renderer is not MeshRenderer) return properties;
            if (s_Trees.Count == 0 || !s_Trees.TryGetValue(renderer.m_GameObject, out var tree)) return properties;
            var asset = tree.windAsset;
            if (asset == null) return properties;
            if (s_AnyWind) tree.m_DrawnWithWind = true;
            if (properties == null && tree.m_LocalWind == null && !s_AnySpherical)
            {
                if (!tree.m_DrawnWithWind)
                    return asset.IsSpeedTree8 ? Zero8Props() : ZeroProps();
                return SharedAssetWindProps(asset, renderer.m_MotionVectorGenerationMode == MotionVectorGenerationMode.Object);
            }
            if (asset.IsSpeedTree8)
            {
                var eight = tree.m_DrawnWithWind ? WindOf(tree, renderer, asset).Constants : s_Zero8;
                var past = renderer.m_MotionVectorGenerationMode == MotionVectorGenerationMode.Object ? eight : s_Zero8;
                var with8 = DrawPropertyPool.EnsureMutable(properties, ref owned);
                for (int i = 0; i < SpeedTree8WindState.HistoryOffset; i++) with8[s_Ids8[i]] = DrawPropertyPool.Vector4Box(eight[i]);
                for (int i = SpeedTree8WindState.HistoryOffset; i < s_Ids8.Length; i++) with8[s_Ids8[i]] = DrawPropertyPool.Vector4Box(past[i]);
                if (tree.m_DrawnWithWind)
                {
                    with8[s_Animation8] = s_ZeroVector;
                    with8[s_AnimationHistory8] = s_ZeroVector;
                }
                return with8;
            }
            var wind = WindOf(tree, renderer, asset);
            var values = tree.m_DrawnWithWind ? wind.Constants : s_Zero;
            var history = renderer.m_MotionVectorGenerationMode == MotionVectorGenerationMode.Object ? values : s_Zero;
            var merged = DrawPropertyPool.EnsureMutable(properties, ref owned);
            for (int i = 0; i < SpeedTreeWindState.HistoryOffset; i++) merged[s_Ids[i]] = DrawPropertyPool.Vector4Box(values[i]);
            for (int i = SpeedTreeWindState.HistoryOffset; i < s_Ids.Length; i++) merged[s_Ids[i]] = DrawPropertyPool.Vector4Box(history[i]);
            return merged;
        }
    }
}
