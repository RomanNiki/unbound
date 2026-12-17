using System;
using System.Collections.Generic;
using Unbound.Runtime;
using Unbound.Runtime.Playables;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using Object = UnityEngine.Object;

namespace Unbound.Runtime.Playables
{
    /// <summary>An AnimationClipPlayable: samples its clip at its time (wrapped when the clip loops,
    /// clamped otherwise) and fires the clip's events the time crosses during playback.</summary>
    internal sealed class ClipKind : AnimationKind
    {
        internal AnimationClip Clip;
        internal bool ApplyFootIK = true;
        internal bool ApplyPlayableIK;
        internal bool RemoveStartOffset = !Compat.AnimationStreamVelocityWrites;
        internal bool OverrideLoopTime;
        internal bool LoopTime;
        internal float SampleRate;
        readonly AnimationPose m_Pose = new AnimationPose();
        // The last evaluation's step and humanoid sample, reused by a replay (visibility re-blend).
        RootMotionStep m_LastMotion;
        Unbound.Runtime.Humanoid.HumanRootMotionSample m_LastBody;
        bool m_WarnedLegacy;
        // The step of time the last evaluation covered, for events.
        double m_From, m_To;
        float m_Weight;
        readonly System.Runtime.CompilerServices.ConditionalWeakTable<Animator, object> m_EventTargets = new();
        bool m_IncludeStart;

        bool Loops => OverrideLoopTime ? LoopTime : Clip != null && Clip.isLooping;

        internal override bool CanChangeInputs => false;
        internal override bool CanSetWeights => false;

        /// <summary>The clip's normalized time (time / length) at playable time <paramref name="t"/>
        /// as its pose and root motion read it (<see cref="ClipSampling.ClipNormalized"/>): a time
        /// between two singles samples the later one (6000.0.71f1, tests/projects/humanoid
        /// longClipA/B at 70000 s, clips of 1 s and 2/3 s; animculling clock/*/Manual: 0.0999999978 s
        /// samples the pose of 0.1 s), so a double time just below a loop's end already samples the
        /// loop's start.</summary>
        float Normalized(double t) => ClipSampling.ClipNormalized(t, Clip.length);

        /// <summary>The playable time as the clip's pose and root motion use it: its
        /// <see cref="Normalized"/> time in seconds (exact in double), so both agree on which loop a
        /// time is in.</summary>
        double ClipClock(double t) => Clip.length > 0f ? (double)Normalized(t) * Clip.length : (float)t;

        /// <summary>The playable time as the clip's events compare with it: the nearest single
        /// (animculling clock/*/Manual: an event at 0.1 s fires in the update that reaches
        /// 0.0999999978 s + 0.02 s, not at 0.0999999978 s, whose pose is the one of 0.1 s).</summary>
        static double EventClock(double t) => (float)t;

        /// <summary>The clip's local time at (single-precision) playable time <paramref name="t"/>.</summary>
        double ClipTime(double t)
        {
            float length = Clip.length;
            if (length <= 0f) return Clip.StartTime;
            if (!Loops) return Clip.StartTime + Math.Clamp(t, 0.0, length);
            if (Clip.m_CycleOffset != 0f)
            {
                double shifted = t / length + Clip.m_CycleOffset;
                double frac = shifted - Math.Floor(shifted);
                return Clip.StartTime + frac * length;
            }
            double local = t - Math.Floor(t / length) * length;
            return Clip.StartTime + local;
        }

        internal override void Bind(AnimationEvaluation e, PlayableNode node)
        {
            if (Clip == null) return;
            if (Clip.m_Legacy)
            {
                if (!m_WarnedLegacy)
                {
                    m_WarnedLegacy = true;
                    Debug.LogWarning($"The AnimationClip '{Clip.name}' used by an AnimationClipPlayable must not be legacy.", Clip);
                }
                return;
            }
            e.Bindings.Bind(Clip);
        }

        internal override void Evaluate(AnimationEvaluation e, PlayableNode node, int viaPort, float weight, AnimStream into)
        {
            if (Clip == null || Clip.m_Legacy) return;
            if (!e.ReferencePose && weight > 0f && ApplyPlayableIK) e.PlayableIK = true;
            if (!e.ReferencePose && weight > 0f && ApplyFootIK) into.FootIK = true;
            into.ClipSampled = true;
            var bound = e.Bindings.Bind(Clip);
            // A humanoid clip on a humanoid Animator: a whole human pose (WholeHuman).
            bool wholeHuman = e.Animator.Human != null && Clip.HasHumanCurves;
            if (!e.ReferencePose && wholeHuman && e.Animator.Human is { } human && Clip.length > 0f)
            {
                if (e.Replay) into.BodyMotion = m_LastBody;
                else
                {
                    human.SampleMotion(Clip, Clip.HumanClipMotion, new Unbound.Runtime.Humanoid.HumanClipMotionInput
                    {
                        Time = Normalized(node.Time),
                        PreviousTime = Normalized(node.LastPlaying ? node.PreviousTime : node.Time),
                        Speed = 1f,
                        OverrideLoopTime = Compat.AnimationStreamVelocityWrites && OverrideLoopTime,
                        LoopTime = LoopTime,
                    }, out into.BodyMotion);
                    m_LastBody = into.BodyMotion;
                }
            }
            double t = e.ReferencePose ? 0.0 : ClipClock(node.Time);
            m_Pose.Reset(e.Bindings.FloatCount, e.Bindings.ObjectCount);
            // The clip's loop pose applies as in the Animator's own sampling, generic and humanoid,
            // whatever the root motion (Unity 6000.0.71f1, tests/projects/rootcurves graph.*); an
            // additive reference pose keeps the plain curves of generic clips (unmeasured).
            ClipSampling.Sample(bound, (float)ClipTime(t), 1f, m_Pose,
                loopPose: !e.ReferencePose || e.MotionMode == RootMotionMode.Human);
            if (wholeHuman) ClipSampling.CompleteHuman(bound, e.Bindings, 1f, m_Pose);
            int n = Math.Min(into.FloatCount, e.Bindings.FloatCount);
            for (int c = 0; c < n; c++)
            {
                float w = m_Pose.Weight[c];
                if (w <= 0f) continue;
                into.Values[c] = m_Pose.Value[c] / w;
                into.Set(c);
            }
            if (wholeHuman) WholeHuman(e, into, (float)ClipTime(t));
            if (!e.ReferencePose && e.MotionMode != RootMotionMode.Unsupported)
            {
                var motion = e.Replay ? m_LastMotion : e.MotionMode == RootMotionMode.Compute ? Motion(e, bound, node) : RootMotionStep.Zero;
                motion.RootUnanimated = !AnimatesRoot(e);
                into.Motion = motion;
                m_LastMotion = motion;
            }
            // Under AnimationMotionXToDeltaPlayable, clips write their motion pose into root channels
            // (with optional start offset removal and root/human scale when root motion is active).
            if (e.RootMotion)
            {
                if (Compat.AnimationStreamVelocityWrites) WriteMotionX(e, bound, into, wholeHuman, (float)ClipTime(t));
                else if (RemoveStartOffset) RemoveStart(e, bound, into);
            }
            AnimationEvaluation.CaptureRootPoseRotation(e, into);
            if (!e.ReferencePose && into.BodyMotion.HasMotion)
            {
                AnimationEvaluation.GoalsToMotion(into, into.BodyMotion.Body, inverse: false);
                into.GoalsInMotion = true;
            }
            int m = Math.Min(into.ObjectCount, e.Bindings.ObjectCount);
            for (int c = 0; c < m; c++)
            {
                if (m_Pose.ObjectWeight[c] <= 0f) continue;
                into.Objects[c] = m_Pose.Objects[c];
                into.ObjectAnimated[c] = true;
            }
            if (e.ReferencePose || e.Replay || Clip.m_Events.Count == 0 || weight <= 0f) return;
            // Events fire for the time playback moved through (not for seeks).
            if ((node.FrameFlags & FrameData.Flags.SeekOccured) != 0) return;
            // Startup sampling fires time-zero events once even without advancement. A first
            // positive automatic sample includes zero too (6000.0.71f1, animstartup).
            m_IncludeStart = Compat.AnimatorStartupMeasured && e.AutomaticFrame && node.LastPlaying
                && node.PreviousTime == 0 && !m_EventTargets.TryGetValue(e.Animator, out _);
            if (node.PreviousTime == node.Time && !m_IncludeStart) return;
            m_From = EventClock(node.PreviousTime);
            m_To = EventClock(node.Time);
            m_Weight = weight * e.OutputWeight;
            e.Note(this, node);
        }

        /// <summary>A humanoid clip's stream holds a whole human pose, as the mixers that blend it
        /// take it (6000.0.71f1, tests/projects/humanoid bodyGraph.*): the body curves hold the
        /// clip's body read whole (<see cref="Unbound.Runtime.Humanoid.HumanRootMotion.ReadRoot"/>:
        /// the identity's components for the RootQ curves it lacks, normalized), so a clip with
        /// some or none of them blends as a rotation (bodyGraph.partial, bodyGraph.w,
        /// bodyGraph.none, bodyGraph.layerPartial). Missing goal components come from the clip's
        /// defaults, mirrored along with the curves, before the goals are placed at the body
        /// (<see cref="AnimationEvaluation.GoalsToMotion"/>). The muscles and translations it
        /// lacks are at rest already
        /// (<see cref="ClipSampling.CompleteHuman"/>).</summary>
        void WholeHuman(AnimationEvaluation e, AnimStream into, float clipTime)
        {
            var b = e.Bindings;
            b.SetHumanBody(into.Values, into.Animated,
                into.BodyMotion.HasMotion ? into.BodyMotion.Root : e.Animator.Human.SampleBody(Clip, clipTime));
            var present = Clip.HumanPresent;
            for (int curve = Unbound.Runtime.Humanoid.HumanClipImport.GoalFirst; curve < Unbound.Runtime.Humanoid.HumanClipImport.MuscleFirst; curve++)
            {
                if (present[curve]) continue;
                int c = b.HumanChannel(curve);
                if (c < 0 || c >= into.FloatCount) continue;
                into.Values[c] = Clip.HumanGoalDefault(curve);
                into.Set(c);
            }
        }

        bool BodyMoves(AnimationEvaluation e) => Clip.BodyMovesRoot(e.Animator);

        /// <summary>The clip just sampled has curves for the Animator transform's position or
        /// rotation, a root node's motion (MotionT/MotionQ curves) or body curves that move it.</summary>
        bool AnimatesRoot(AnimationEvaluation e)
        {
            if (Clip.MotionCurves() != null || BodyMoves(e) || !RootAnimation.Channels(e, out int pos, out int rot, out int euler)) return true;
            return RootAnimation.Any(m_Pose.Weight, e.Bindings.FloatCount, pos, rot, euler);
        }

        /// <summary>
        /// The root's movement over this evaluation: from the playable's previous local time to its
        /// time on the clip (wrapped when it loops, clamped otherwise), whole loops included, as the
        /// Animator's own clip root motion moves between a state's previous and current times. The
        /// root is the Animator's transform; a root node's MotionT/MotionQ curves move it when the
        /// clip has them. On Unity 6000.0.71f1 (tests/projects/playablerootmotion), Euler root
        /// curves contribute rotational motion and seeks still compute the delta between previous
        /// and current time; other releases skip seeks and read quaternion curves only.
        /// </summary>
        RootMotionStep Motion(AnimationEvaluation e, BoundClip bound, PlayableNode node)
        {
            if (!node.LastPlaying || (!Compat.AnimationStreamVelocityWrites && (node.FrameFlags & FrameData.Flags.SeekOccured) != 0))
                return RootMotionStep.Zero;
            double from = ClipClock(node.PreviousTime), to = ClipClock(node.Time);
            if ((node.FrameFlags & FrameData.Flags.Loop) != 0 && to < from && node.Duration > 0 && node.Duration < double.MaxValue)
                to += node.Duration;
            if (from == to) return RootMotionStep.Zero;
            var root = e.Animator.transform;
            int pos = e.Bindings.ChannelOf(root, "position"), rot = e.Bindings.ChannelOf(root, "rotation");
            int euler = Compat.AnimationStreamVelocityWrites ? e.Bindings.ChannelOf(root, "euler") : -1;
            if (pos < 0 && rot < 0 && euler < 0 && Clip.MotionCurves() == null && !BodyMoves(e)) return RootMotionStep.Zero;
            return Between(e, bound, from, to, pos, rot, euler);
        }

        RootMotionStep Between(AnimationEvaluation e, BoundClip bound, double from, double to, int pos, int rot, int euler)
        {
            float length = Clip.length;
            if (!Loops || length <= 0f) return Segment(e, bound, (float)ClipTime(from), (float)ClipTime(to), pos, rot, euler);
            if (to < from) return Between(e, bound, to, from, pos, rot, euler).Inverse();
            double first = Math.Floor(from / length), last = Math.Floor(to / length);
            if (first == last) return Segment(e, bound, (float)ClipTime(from), (float)ClipTime(to), pos, rot, euler);
            float start = Clip.StartTime, end = start + length;
            var motion = Segment(e, bound, (float)ClipTime(from), end, pos, rot, euler);
            var cycle = Segment(e, bound, start, end, pos, rot, euler);
            for (long n = (long)(last - first) - 1; n > 0; n >>= 1)
            {
                if ((n & 1) != 0) motion = motion.Then(cycle);
                cycle = cycle.Then(cycle);
            }
            return motion.Then(Segment(e, bound, start, (float)ClipTime(to), pos, rot, euler));
        }

        /// <summary>The root's movement from one clip time to another, in its frame at the first.</summary>
        RootMotionStep Segment(AnimationEvaluation e, BoundClip bound, float t0, float t1, int pos, int rot, int euler)
        {
            var (p0, r0) = RootPose(e, bound, t0, pos, rot, euler);
            var (p1, r1) = RootPose(e, bound, t1, pos, rot, euler);
            var inverse = Quaternion.Inverse(r0);
            return new RootMotionStep { Known = true, Delta = inverse * (p1 - p0), Turn = inverse * r1 };
        }

        (Vector3, Quaternion) RootPose(AnimationEvaluation e, BoundClip bound, float time, int pos, int rot, int euler)
        {
            if (Clip.MotionCurves() != null) return Clip.MotionPose(time);
            if (BodyMoves(e)) return Clip.BodyMotionPose(time);
            return ClipSampling.SampleRootPose(bound, time, pos, rot, euler, out _, out _);
        }

        /// <summary>The root's position and rotation relative to the clip's first frame.</summary>
        void RemoveStart(AnimationEvaluation e, BoundClip bound, AnimStream into)
        {
            var b = e.Bindings;
            var root = b.Root != null ? b.Root.transform : null;
            if (root == null) return;
            int pos = b.ChannelOf(root, "position"), rot = b.ChannelOf(root, "rotation");
            if ((pos < 0 || !into.Animated[pos]) && (rot < 0 || !into.Animated[rot])) return;
            var (startPos, startRot) = ClipSampling.SampleRootPose(bound, Clip.StartTime, pos, rot, -1, out bool hasPos, out _);
            var inverse = Quaternion.Inverse(startRot);
            if (pos >= 0 && into.Animated[pos] && hasPos)
            {
                var p = inverse * (new Vector3(into.Values[pos], into.Values[pos + 1], into.Values[pos + 2]) - startPos);
                into.Values[pos] = p.x; into.Values[pos + 1] = p.y; into.Values[pos + 2] = p.z;
            }
            if (rot >= 0 && into.Animated[rot])
                AnimationEvaluation.SetQ(into.Values, rot, inverse * AnimationEvaluation.Q(into.Values, rot));
        }

        /// <summary>Writes the clip's absolute motion pose into the stream's root position and
        /// rotation channels when evaluated under <see cref="MotionXToDeltaKind"/> (measured on
        /// Unity 6000.0.71f1, tests/projects/playablemotion m2d.* and remScale.*).</summary>
        void WriteMotionX(AnimationEvaluation e, BoundClip bound, AnimStream into, bool wholeHuman, float clipTime)
        {
            var b = e.Bindings;
            var root = e.Animator != null ? e.Animator.transform : (b.Root != null ? b.Root.transform : null);
            if (root == null) return;
            bool hasRootMotion = e.HasRootMotion;
            var clipRootScale = Vector3.one;
            if (hasRootMotion)
            {
                int sc = b.ChannelOf(root, "scale");
                if (sc >= 0 && sc + 2 < into.FloatCount && (into.Animated[sc] || into.Animated[sc + 1] || into.Animated[sc + 2]))
                {
                    var ls = root.localScale;
                    clipRootScale = new Vector3(
                        into.Animated[sc] ? into.Values[sc] : ls.x,
                        into.Animated[sc + 1] ? into.Values[sc + 1] : ls.y,
                        into.Animated[sc + 2] ? into.Values[sc + 2] : ls.z);
                }
                else clipRootScale = root.localScale;
            }
            int pos = b.ChannelOf(root, "position");
            int rot = b.ChannelOf(root, "rotation");
            int euler = b.ChannelOf(root, "euler");

            if (wholeHuman && into.BodyMotion.HasMotion)
            {
                var x = into.BodyMotion.Motion;
                if (RemoveStartOffset) x = Unbound.Runtime.Humanoid.M.InvMul(Clip.HumanClipMotion.MotionStartX, x);
                var p = new Vector3(x.t.x, x.t.y, x.t.z);
                if (hasRootMotion) p = Vector3.Scale(p, clipRootScale) * e.Animator.humanScale;
                var q = QuaternionMath.Normalize(new Quaternion(x.q.x, x.q.y, x.q.z, x.q.w));
                if (pos >= 0 && pos + 2 < into.FloatCount)
                {
                    into.Values[pos] = p.x; into.Values[pos + 1] = p.y; into.Values[pos + 2] = p.z;
                    for (int k = 0; k < 3; k++) into.Set(pos + k);
                }
                if (rot >= 0 && rot + 3 < into.FloatCount)
                {
                    AnimationEvaluation.SetQ(into.Values, rot, q);
                    for (int k = 0; k < 4; k++) into.Set(rot + k);
                    if (euler >= 0 && euler + 2 < into.FloatCount)
                        for (int k = 0; k < 3; k++) into.Animated[euler + k] = false;
                }
                into.RootPoseRotation = q;
                into.HasRootPoseRotation = true;
                return;
            }

            bool hasMotionCurves = Clip.MotionCurves() != null;
            bool bodyMoves = !hasMotionCurves && BodyMoves(e);
            if (hasMotionCurves || bodyMoves)
            {
                var (mp, mq) = hasMotionCurves ? Clip.MotionPose(clipTime) : Clip.BodyMotionPose(clipTime);
                if (pos >= 0 && pos + 2 < into.FloatCount)
                {
                    into.Values[pos] = mp.x; into.Values[pos + 1] = mp.y; into.Values[pos + 2] = mp.z;
                    for (int k = 0; k < 3; k++) into.Set(pos + k);
                }
                if (rot >= 0 && rot + 3 < into.FloatCount)
                {
                    AnimationEvaluation.SetQ(into.Values, rot, mq);
                    for (int k = 0; k < 4; k++) into.Set(rot + k);
                }
                into.RootPoseRotation = mq;
                into.HasRootPoseRotation = true;
            }
            else if (rot >= 0 && rot + 3 < into.FloatCount && !into.Animated[rot]
                && AnimationEvaluation.TryReadRootRotation(b, into, root, useBindDefaults: true, out var eq))
            {
                AnimationEvaluation.SetQ(into.Values, rot, eq);
                for (int k = 0; k < 4; k++) into.Set(rot + k);
                if (euler >= 0 && euler + 2 < into.FloatCount)
                    for (int k = 0; k < 3; k++) into.Animated[euler + k] = false;
                into.RootPoseRotation = eq;
                into.HasRootPoseRotation = true;
            }

            if (RemoveStartOffset)
            {
                var (startPos, startRot) = RootPose(e, bound, Clip.StartTime, pos, rot, euler);
                var inverse = Quaternion.Inverse(startRot);
                if (pos >= 0 && pos + 2 < into.FloatCount && (into.Animated[pos] || into.Animated[pos + 1] || into.Animated[pos + 2]))
                {
                    var curPos = new Vector3(
                        into.Animated[pos] ? into.Values[pos] : 0f,
                        into.Animated[pos + 1] ? into.Values[pos + 1] : 0f,
                        into.Animated[pos + 2] ? into.Values[pos + 2] : 0f);
                    var rel = inverse * (curPos - startPos);
                    into.Values[pos] = rel.x; into.Values[pos + 1] = rel.y; into.Values[pos + 2] = rel.z;
                    for (int k = 0; k < 3; k++) into.Set(pos + k);
                }
                if (rot >= 0 && rot + 3 < into.FloatCount && into.Animated[rot])
                {
                    var relQ = QuaternionMath.Normalize(inverse * AnimationEvaluation.Q(into.Values, rot));
                    AnimationEvaluation.SetQ(into.Values, rot, relQ);
                    into.RootPoseRotation = relQ;
                    into.HasRootPoseRotation = true;
                }
            }

            if (hasRootMotion && pos >= 0 && pos + 2 < into.FloatCount
                && (into.Animated[pos] || into.Animated[pos + 1] || into.Animated[pos + 2]))
            {
                float humanScale = e.Animator.Human != null ? e.Animator.humanScale : 1f;
                var factor = clipRootScale * humanScale;
                if (into.Animated[pos]) into.Values[pos] *= factor.x;
                if (into.Animated[pos + 1]) into.Values[pos + 1] *= factor.y;
                if (into.Animated[pos + 2]) into.Values[pos + 2] *= factor.z;
            }
        }

        internal override void AfterWrite(AnimationEvaluation e, PlayableNode node)
        {
            var animator = e.Animator;
            if (animator == null || !animator.m_FireEvents || Clip == null || Clip.length <= 0f) return;
            if (e.AutomaticFrame) m_EventTargets.GetValue(animator, _ => new object());
            FireInterval(animator, m_From, m_To, m_Weight, m_IncludeStart);
        }

        /// <summary>The event interval this evaluation fires, for a later replay.</summary>
        internal ClipEventInterval EventInterval(PlayableNode node) => new ClipEventInterval
        {
            Clip = this, Node = node, From = m_From, To = m_To, Weight = m_Weight, IncludeStart = m_IncludeStart,
        };

        readonly struct ClipEventSink : AnimationEvents.IAnimationEventSink
        {
            readonly GameObject m_Go;
            readonly AnimationClip m_Clip;
            readonly AnimatorClipInfo m_ClipInfo;

            internal ClipEventSink(GameObject go, AnimationClip clip, AnimatorClipInfo clipInfo)
            {
                m_Go = go;
                m_Clip = clip;
                m_ClipInfo = clipInfo;
            }

            public void Fire(AnimationEvent ev)
            {
                var fired = ev.Copy();
                fired.m_Source = AnimationEventSource.Animator;
                fired.m_AnimatorClipInfo = m_ClipInfo;
                AnimationEvents.Dispatch(m_Go, fired, m_Clip);
            }
        }

        internal void FireInterval(Animator animator, double from, double to, float weight, bool includeStart)
        {
            if (animator == null || !animator.m_FireEvents || Clip == null) return;
            float length = Clip.length;
            if (length <= 0f) return;
            var sink = new ClipEventSink(animator.m_GameObject, Clip, new AnimatorClipInfo { m_Clip = Clip, m_Weight = weight });
            AnimationEvents.FireCrossed(Clip, from / length, to / length, Loops, includeStart, ref sink);
        }
    }

    /// <summary>A clip playable's evaluated event interval, retained for visibility replay.</summary>
    internal struct ClipEventInterval
    {
        internal ClipKind Clip;
        internal PlayableNode Node;
        internal double From, To;
        internal float Weight;
        internal bool IncludeStart;

        internal void Fire(Animator animator)
        {
            if (!Node.Destroyed) Clip.FireInterval(animator, From, To, Weight, IncludeStart);
        }
    }

    /// <summary>An AnimationMixerPlayable: its inputs summed by weight (<see cref="InputWeight"/>),
    /// the remainder of weight one taken by the default values (channel by channel, over the
    /// inputs animating the channel); sums above one are not normalized.</summary>
    internal sealed class MixerKind : AnimationKind
    {
        /// <summary>Mixer trees deeper than this are not walked for humanoid motion (a guard
        /// against cyclic or runaway graphs; real graphs nest a few levels).</summary>
        const int MaxHumanTreeDepth = 64;

        /// <summary>A negative input weight is stored as 0 (GetInputWeight reads 0); NaN is kept
        /// (6000.0.71f1, tests/projects/animculling humanMixerShape/negative and nan).</summary>
        internal override float StoredWeight(float weight) => weight < 0f ? 0f : weight;

        /// <summary>An input's weight as the mixer uses it: a NaN weight counts as 0 (pose,
        /// curves, root motion and events), others as stored, without normalizing the sum
        /// (6000.0.71f1, tests/projects/animculling genericMixerSum and humanMixerShape; the
        /// AnimationMixerPlayable page specifies no normalization).</summary>
        internal static float InputWeight(float weight) => weight > 0f ? weight : 0f;

        /// <summary>Whether a mixer and its inputs compose humanoid root motion through the
        /// humanoid sampler: every connected input is a humanoid motion clip or such a mixer (a
        /// mixer on measured releases, <see cref="Compat.HumanPlayableMixerMotionMeasured"/>, a layer
        /// mixer, <see cref="Compat.HumanPlayableLayerMixerMotionMeasured"/>),
        /// is reached through port 0 and feeds only this mixer, at a weight that is not infinite
        /// (any sum: <see cref="HumanRootMotion.Blend"/> sums the inputs unnormalized). A clip
        /// gives its body whole, with some of the body curves or none
        /// (<see cref="ClipKind.WholeHuman"/>).</summary>
        internal static bool HumanMotionTree(PlayableNode node, int depth = 0)
        {
            if (node == null || node.Destroyed || depth > MaxHumanTreeDepth || node.Traversal != PlayableTraversalMode.Mix) return false;
            if (node.Kind is MixerKind ? !Compat.HumanPlayableMixerMotionMeasured
                : node.Kind is not LayerMixerKind || !Compat.HumanPlayableLayerMixerMotionMeasured) return false;
            int connected = 0;
            foreach (var input in node.Inputs)
            {
                if (input.Node == null) continue;
                connected++;
                if (float.IsInfinity(input.Weight) || input.SourcePort != 0 || ConsumerCount(input.Node) != 1) return false;
                if (input.Node.Kind is MixerKind or LayerMixerKind)
                {
                    if (!HumanMotionTree(input.Node, depth + 1)) return false;
                    continue;
                }
                if (!AnimationEvaluation.HumanMotionClip(input.Node)) return false;
            }
            return connected > 0;
        }

        /// <summary>Whether a tree is only clips and mixers (the shapes the visibility re-blend
        /// is measured for).</summary>
        internal static bool ClipMixerTree(PlayableNode node, int depth = 0)
        {
            if (node == null || node.Destroyed || depth > MaxHumanTreeDepth) return false;
            if (node.Kind is ClipKind) return true;
            if (node.Kind is not MixerKind) return false;
            foreach (var input in node.Inputs)
                if (input.Node != null && !ClipMixerTree(input.Node, depth + 1)) return false;
            return true;
        }

        /// <summary>A hash of a mixer tree's input weights, to tell whether they changed
        /// between two evaluations.</summary>
        internal static int TreeWeights(PlayableNode node, int depth = 0)
        {
            int hash = 17;
            if (node == null || node.Destroyed || depth > MaxHumanTreeDepth) return hash;
            foreach (var input in node.Inputs)
            {
                if (input.Node == null) continue;
                hash = hash * 31 + BitConverter.SingleToInt32Bits(input.Weight);
                if (input.Node.Kind is MixerKind) hash = hash * 31 + TreeWeights(input.Node, depth + 1);
            }
            return hash;
        }

        internal static int ConsumerCount(PlayableNode node)
        {
            int consumers = 0;
            foreach (var output in node.Outputs)
                if (output.Node != null) consumers++;
            return consumers;
        }

        internal override void Evaluate(AnimationEvaluation e, PlayableNode node, int viaPort, float weight, AnimStream into) =>
            Mix(e, node, weight, into, 0);

        static readonly Stack<List<(AnimStream Stream, float Weight)>> s_InputLists = new Stack<List<(AnimStream, float)>>();

        internal static void Mix(AnimationEvaluation e, PlayableNode node, float weight, AnimStream into, int depth)
        {
            // Nested mixers and reentrant evaluations each rent their own input list.
            var inputs = s_InputLists.Count > 0 ? s_InputLists.Pop() : new List<(AnimStream, float)>();
            e.Combining++;
            try
            {
                foreach (var i in node.Inputs)
                {
                    if (i.Node == null) continue;
                    var s = AnimStream.Rent(e.Bindings);
                    s.DeltaTime = e.DeltaTime;
                    float w = InputWeight(i.Weight);
                    inputs.Add((s, w));
                    e.EvaluateInto(i.Node, i.SourcePort, weight * w, s, depth + 1);
                }
                AnimationEvaluation.MixInto(into, inputs);
                if (e.MotionMode == RootMotionMode.Human && into.BodyMotion.HasMotion) WriteHumanRoot(e, into);
                if (e.MotionMode != RootMotionMode.Unsupported)
                {
                    var motion = RootMotionStep.Mix(inputs);
                    // The mixer animates the root when an input does, whatever its weight, as its pose
                    // marks a channel any input animates (Unbound's choice, unmeasured).
                    if (motion.Known)
                    {
                        motion.RootUnanimated = true;
                        foreach (var (s, _) in inputs)
                            if (!s.Motion.RootUnanimated) { motion.RootUnanimated = false; break; }
                    }
                    into.Motion = motion;
                }
            }
            finally
            {
                e.Combining--;
                foreach (var (s, _) in inputs) AnimStream.Return(s);
                inputs.Clear();
                s_InputLists.Push(inputs);
            }
        }

        /// <summary>The body the mixer blended from its inputs' bodies (RootT/RootQ) replaces
        /// what the body curves' channels mixed to, so that the pose's body is exactly the
        /// blended one (HumanRootMotion.PoseBody takes any difference for an additional turn).</summary>
        static void WriteHumanRoot(AnimationEvaluation e, AnimStream into) =>
            e.Bindings.SetHumanBody(into.Values, into.Animated, into.BodyMotion.Root);
    }

    /// <summary>The root motion root's channels (the Animator transform's position and rotation),
    /// for <see cref="RootMotionStep.RootUnanimated"/>.</summary>
    internal static class RootAnimation
    {
        /// <summary>The first position and rotation channels of the Animator's transform (-1 when not
        /// bound); false without an Animator.</summary>
        internal static bool Channels(AnimationEvaluation e, out int pos, out int rot, out int euler)
        {
            pos = rot = euler = -1;
            var t = e.Animator != null ? e.Animator.transform : null;
            if (t == null || e.Bindings == null) return false;
            pos = e.Bindings.ChannelOf(t, "position");
            rot = e.Bindings.ChannelOf(t, "rotation");
            if (Compat.AnimationStreamVelocityWrites) euler = e.Bindings.ChannelOf(t, "euler");
            return true;
        }

        /// <summary>Any of the root's channels below <paramref name="count"/> has a weight.</summary>
        internal static bool Any(float[] weight, int count, int pos, int rot, int euler = -1)
        {
            count = Math.Min(count, weight.Length);
            for (int c = pos; pos >= 0 && c < pos + 3 && c < count; c++) if (weight[c] > 0f) return true;
            for (int c = rot; rot >= 0 && c < rot + 4 && c < count; c++) if (weight[c] > 0f) return true;
            for (int c = euler; euler >= 0 && c < euler + 3 && c < count; c++) if (weight[c] > 0f) return true;
            return false;
        }

        /// <summary>Any of the root's channels below <paramref name="count"/> is animated.</summary>
        internal static bool Any(bool[] animated, int count, int pos, int rot, int euler = -1)
        {
            count = Math.Min(count, animated.Length);
            for (int c = pos; pos >= 0 && c < pos + 3 && c < count; c++) if (animated[c]) return true;
            for (int c = rot; rot >= 0 && c < rot + 4 && c < count; c++) if (animated[c]) return true;
            for (int c = euler; euler >= 0 && c < euler + 3 && c < count; c++) if (animated[c]) return true;
            return false;
        }
    }

    /// <summary>An AnimationLayerMixerPlayable: each layer over the ones below, for the channels it
    /// animates and its mask allows; additive layers add their difference to their first frame.</summary>
    internal sealed class LayerMixerKind : AnimationKind
    {
        internal readonly List<AvatarMask> Masks = new List<AvatarMask>();
        internal readonly List<bool> Additive = new List<bool>();
        internal bool SingleLayerOptimization = true;
        readonly Dictionary<int, (AvatarMask Mask, int Count, Transform Root, Transform AnimatorRoot, bool Measured, bool[] Channels)> m_MaskCache = new Dictionary<int, (AvatarMask, int, Transform, Transform, bool, bool[])>();

        internal void Ensure(int layer)
        {
            while (Masks.Count <= layer) Masks.Add(null);
            while (Additive.Count <= layer) Additive.Add(false);
        }

        /// <summary>The channels a layer's mask lets it animate (null: all), by the same rule as an
        /// Animator controller layer's (<see cref="AvatarMask.AllowsGroup"/>): humanoid curves by
        /// body part (AnimationLayerMixerPlayable.SetLayerMaskFromAvatarMask).</summary>
        bool[] MaskChannels(AnimationEvaluation e, int layer)
        {
            var mask = layer < Masks.Count ? Masks[layer] : null;
            if (mask == null || !mask.Filters) return null;
            var b = e.Bindings;
            var root = b.PathRoot();
            bool measured = Compat.AnimationStreamVelocityWrites;
            var rootTransform = measured && mask.HasAnyActiveTransform && e.Animator != null
                ? e.Animator.transform : null;
            if (m_MaskCache.TryGetValue(layer, out var cached) && cached.Mask == mask && cached.Count == b.FloatCount
                && cached.Root == root && cached.AnimatorRoot == rootTransform && cached.Measured == measured)
                return cached.Channels;
            var channels = new bool[b.FloatCount];
            for (int c = 0; c < channels.Length; c++)
                channels[c] = mask.AllowsGroup(root, b.FloatOwner[c])
                    || (rootTransform != null && ReferenceEquals(b.FloatOwner[c]?.Transform, rootTransform));
            m_MaskCache[layer] = (mask, b.FloatCount, root, rootTransform, measured, channels);
            return channels;
        }

        readonly Dictionary<int, (bool[] Source, int Count, bool[] Channels)> m_AdditiveCache = new Dictionary<int, (bool[], int, bool[])>();
        readonly Dictionary<int, (bool[] Source, int Count, bool[] Channels)> m_AdditiveNoRootCache = new Dictionary<int, (bool[], int, bool[])>();

        /// <summary>An additive layer's channels: its mask's, without the humanoid goal curves
        /// (and optionally without the humanoid root body curves when composed in body space).</summary>
        bool[] AdditiveChannels(AnimationEvaluation e, int layer, bool[] mask, bool excludeRoot = false)
        {
            var b = e.Bindings;
            if (!excludeRoot
                && b.HumanChannel(Unbound.Runtime.Humanoid.HumanClipImport.GoalFirst) < 0 && b.HumanChannel(Unbound.Runtime.Humanoid.HumanClipImport.GoalFirst + 7) < 0
                && b.HumanChannel(Unbound.Runtime.Humanoid.HumanClipImport.GoalFirst + 14) < 0 && b.HumanChannel(Unbound.Runtime.Humanoid.HumanClipImport.GoalFirst + 21) < 0)
                return mask;
            var cache = excludeRoot ? m_AdditiveNoRootCache : m_AdditiveCache;
            if (cache.TryGetValue(layer, out var cached) && cached.Source == mask && cached.Count == b.FloatCount) return cached.Channels;
            var channels = new bool[b.FloatCount];
            for (int c = 0; c < channels.Length; c++) channels[c] = mask == null || mask[c];
            int first = excludeRoot ? Unbound.Runtime.Humanoid.HumanClipImport.RootFirst : Unbound.Runtime.Humanoid.HumanClipImport.GoalFirst;
            for (int curve = first; curve < Unbound.Runtime.Humanoid.HumanClipImport.MuscleFirst; curve++)
            {
                int c = b.HumanChannel(curve);
                if (c >= 0 && c < channels.Length) channels[c] = false;
            }
            cache[layer] = (mask, b.FloatCount, channels);
            return channels;
        }

        static Unbound.Runtime.Humanoid.Trs ReadStreamHumanBody(AnimationBindings b, AnimStream s)
        {
            const int r = Unbound.Runtime.Humanoid.HumanClipImport.RootFirst;
            float V(int curve, float missing)
            {
                int c = b.HumanChannel(curve);
                return c >= 0 && c < s.FloatCount && s.Animated[c] ? s.Values[c] : missing;
            }
            var t = new Unbound.Runtime.Humanoid.F4(V(r, 0f), V(r + 1, 0f), V(r + 2, 0f), 0f);
            var q = Unbound.Runtime.Humanoid.M.QNormalize(new Unbound.Runtime.Humanoid.F4(V(r + 3, 0f), V(r + 4, 0f), V(r + 5, 0f), V(r + 6, 1f)));
            return new Unbound.Runtime.Humanoid.Trs(t, q, Unbound.Runtime.Humanoid.F4.One3);
        }

        /// <summary>A layer's humanoid body parts its mask lets through (null: all).</summary>
        bool[] HumanParts(int layer)
        {
            var mask = layer < Masks.Count ? Masks[layer] : null;
            return mask != null && mask.MasksHumanoidParts ? mask.m_HumanoidParts : null;
        }

        /// <summary>Whether a layer's mask lets it animate the Animator's own transform (the root
        /// motion root): its mask path is the empty path, the root entry, as <see cref="MaskChannels"/>
        /// takes it (the avatar root is that transform or below it). No mask, or an empty one, allows it.</summary>
        bool MaskAllowsRoot(AnimationEvaluation e, int layer)
        {
            var mask = layer < Masks.Count ? Masks[layer] : null;
            if (mask == null || mask.m_Elements.Count == 0) return true;
            // The Animator's own transform is the avatar root or above it: the mask's root entry.
            return mask.Allows("");
        }

        /// <summary>
        /// A layer's root motion over the motion of the layers below it. Unbound's choices
        /// (unmeasured; the Scripting API documents no root motion for layer mixers, only that
        /// "Additive layers blend with previous layers" and that layers otherwise "override the
        /// animation from previous layers"): layers apply in layer order, starting from no motion;
        /// only layers that animate the root contribute: an override layer of weight w blends the
        /// motion so far toward its own by w (deltas lerped, turns slerped, see
        /// <see cref="RootMotionStep.Over"/>); an additive layer adds its delta times w and turns by
        /// its turn slerped from none by w; a layer of weight 0, one whose mask excludes the root,
        /// or one whose playables animate neither the root's position nor its rotation nor a root
        /// node's motion (<see cref="RootMotionStep.RootUnanimated"/>) contributes nothing, as the
        /// layer's pose overrides only the channels it animates; a contributing layer whose motion
        /// is unknown makes the result unknown, unless a later override layer of weight 1 replaces
        /// it. The Animator's own controller layers instead sum their deltas by weight; this
        /// follows the layer mixer's pose rule instead. A weight above 1 (outside SetInputWeight's
        /// "between 0 and 1") scales an additive delta but not its turn, as the additive pose does
        /// (positions by w, rotations by a slerp clamped to 1); an override layer above 1 takes the
        /// layer's motion, as its pose's positions do.
        /// </summary>
        static RootMotionStep LayerMotion(RootMotionStep below, RootMotionStep layer, float w, bool additive)
        {
            if (w <= 0f) return below;
            // On Unity 6000.0.71f1 (tests/projects/playablerootmotion layer.additive*), additive
            // layers do not contribute to root motion.
            if (additive && Compat.AnimationStreamVelocityWrites) return below;
            if (!layer.Known) return RootMotionStep.Unknown;
            if (!additive) return RootMotionStep.Over(below, layer, w);
            return new RootMotionStep
            {
                Known = below.Known,
                Delta = below.Delta + layer.Delta * w,
                Turn = below.Turn * QuaternionMath.Slerp(Quaternion.identity, layer.Turn, Mathf.Clamp01(w)),
            };
        }

        internal override void Evaluate(AnimationEvaluation e, PlayableNode node, int viaPort, float weight, AnimStream into)
        {
            var motion = RootMotionStep.Zero;
            bool any = false, rootAnimated = false;
            // Humanoid body motion: override layers combine their inputs' samples as Animator
            // controller layers do (by layer weight, through their masks' body parts); additive
            // layers add their body difference through their body curves (HumanRootMotion.ApplyToPose).
            var body = default(Unbound.Runtime.Humanoid.HumanRootMotionSample);
            bool anyBody = false;
            Span<Unbound.Runtime.Humanoid.HumanRootMotionSample> layerBody = stackalloc Unbound.Runtime.Humanoid.HumanRootMotionSample[1];
            Span<Unbound.Runtime.Humanoid.Trs> additiveDiff = stackalloc Unbound.Runtime.Humanoid.Trs[1];
            Span<float> layerBodyWeight = stackalloc float[] { 1f };
            // The pose that places the body: the layers whose mask keeps Root, as an Animator
            // controller's layers (6000.0.71f1, tests/projects/humanoid mixer.upper, mixer.noRoot);
            // Animator.layersAffectMassCenter, a controller layers' setting, does not change it
            // (mixer.noRootMassCenter).
            AnimStream mass = null;
            bool goalsSet = false;
            for (int l = 0; l < node.Inputs.Count; l++)
            {
                var input = node.Inputs[l];
                if (input.Node == null) continue;
                var s = AnimStream.Rent(e.Bindings);
                s.DeltaTime = e.DeltaTime;
                e.Combining++;
                try { e.EvaluateInto(input.Node, input.SourcePort, weight * input.Weight, s); }
                finally { e.Combining--; }
                any = true;
                if (input.Weight > 0f && s.FootIK) into.FootIK = true;
                into.ClipSampled |= s.ClipSampled;
                into.JobRan |= s.JobRan;
                bool additive = l < Additive.Count && Additive[l];
                var parts = HumanParts(l);
                // Goals blend in one frame: the motion's when both sides have it there (the body
                // below is the one the lower layers' goals were placed with). Layers without weight
                // or goals do not decide.
                if (input.Weight > 0f && AnimationEvaluation.AnimatesGoals(s))
                {
                    if (!goalsSet) into.GoalsInMotion = s.GoalsInMotion;
                    else if (into.GoalsInMotion != s.GoalsInMotion)
                    {
                        if (into.GoalsInMotion) AnimationEvaluation.GoalsToBody(into, anyBody ? body : default);
                        else AnimationEvaluation.GoalsToBody(s, s.BodyMotion);
                    }
                    goalsSet = true;
                }
                if (!additive && s.BodyMotion.HasMotion)
                {
                    layerBody[0] = s.BodyMotion;
                    Unbound.Runtime.Humanoid.HumanRootMotion.CombineLayer(ref body, ref anyBody, layerBody,
                        ReadOnlySpan<Unbound.Runtime.Humanoid.Trs>.Empty, layerBodyWeight, false, input.Weight, parts);
                }
                // A layer that does not animate the root is skipped like a masked-out one.
                if (e.MotionMode != RootMotionMode.Unsupported && MaskAllowsRoot(e, l) && !s.Motion.RootUnanimated)
                {
                    motion = LayerMotion(motion, s.Motion, input.Weight, additive);
                    rootAnimated = true;
                }
                var mask = MaskChannels(e, l);
                bool keepsRoot = parts == null || parts[0];
                if (!keepsRoot && mass == null && e.Animator != null && e.Animator.isHuman && input.Weight > 0f)
                {
                    mass = AnimStream.Rent(e.Bindings);
                    mass.CopyFrom(into);
                }
                if (additive)
                {
                    bool was = e.ReferencePose;
                    e.ReferencePose = true;
                    var reference = AnimStream.Rent(e.Bindings);
                    e.EvaluateInto(input.Node, input.SourcePort, 0f, reference);
                    e.ReferencePose = was;
                    bool composeHumanBody = Compat.AnimationStreamVelocityWrites && e.Animator != null && e.Animator.isHuman
                        && anyBody && s.BodyMotion.HasMotion && keepsRoot && input.Weight > 0f;
                    if (composeHumanBody)
                    {
                        var curBody = ReadStreamHumanBody(e.Bindings, s);
                        var refBody = ReadStreamHumanBody(e.Bindings, reference);
                        additiveDiff[0] = Unbound.Runtime.Humanoid.M.InvMul(refBody, curBody);
                        Unbound.Runtime.Humanoid.HumanRootMotion.CombineLayer(ref body, ref anyBody,
                            ReadOnlySpan<Unbound.Runtime.Humanoid.HumanRootMotionSample>.Empty,
                            additiveDiff, layerBodyWeight, additive: true, input.Weight, parts);
                    }
                    // Additive humanoid layers leave the IK goals alone (6000.0.71f1, tests/projects/humanoid
                    // mixer.additiveNoRoot: its feet goals keep the layers' below under Foot IK).
                    var additiveMask = AdditiveChannels(e, l, mask, excludeRoot: composeHumanBody);
                    AnimationEvaluation.AddOver(into, s, reference, input.Weight, additiveMask);
                    if (mass != null && keepsRoot) AnimationEvaluation.AddOver(mass, s, reference, input.Weight, additiveMask);
                    AnimStream.Return(reference);
                }
                else
                {
                    AnimationEvaluation.BlendOver(into, s, input.Weight, mask);
                    if (mass != null && keepsRoot) AnimationEvaluation.BlendOver(mass, s, input.Weight, mask);
                }
                AnimStream.Return(s);
            }
            // Without a connected layer the motion is unknown, as for an empty mixer (Unbound's choice).
            // A layer mixer in a layer above animates the root when one of its layers does, whatever
            // its weight, as its pose marks the channels a layer animates (Unbound's choice, unmeasured).
            if (e.MotionMode != RootMotionMode.Unsupported)
            {
                if (any && motion.Known) motion.RootUnanimated = !rootAnimated;
                into.Motion = any ? motion : RootMotionStep.Unknown;
            }
            if (anyBody) into.BodyMotion = body;
            if (mass != null)
            {
                into.MassCenter ??= new float[Unbound.Runtime.Humanoid.HumanClipImport.CurveCount];
                var b = e.Bindings;
                for (int curve = 0; curve < into.MassCenter.Length; curve++)
                {
                    int c = b.HumanChannel(curve);
                    into.MassCenter[curve] = c >= 0 ? mass.Values[c] : 0f;
                }
                into.HasMassCenter = true;
                AnimStream.Return(mass);
            }
        }
    }

    /// <summary>An AnimatorControllerPlayable: a controller's state machines, advanced in the
    /// prepare pass and sampled into the stream. Its player animates the Animator of the first
    /// animation output that reaches it.</summary>
    internal sealed class ControllerKind : AnimationKind
    {
        internal RuntimeAnimatorController Controller;
        internal AnimatorPlayer Player;
        internal PlayableNode Node;
        /// <summary>Whether this playable has been bound/evaluated by an animation output on its
        /// target Animator (IsParameterControlledByCurve answers false before first evaluation;
        /// tests/projects/animrest <c>playablecurve.beforePlay</c>).</summary>
        internal bool Bound;
        AnimatorPlayer m_Detached;

        /// <summary>What the playable's own API reads and sets: the player made for the Animator of
        /// the graph's first animation output with a target (see <see cref="EnsurePlayer()"/>),
        /// else a detached one with the controller's state (the Unity
        /// 6000.0.71f1 Editor answers and warns for a playable no output plays,
        /// tests/projects/apierrors `playable.*`).</summary>
        internal AnimatorPlayer State
        {
            get
            {
                if (EnsurePlayer() is { } player) return player;
                if (Controller == null || Controller.Graph is not { } graph) return null;
                // A controller whose graph changed (an override controller given another base)
                // starts over.
                if (m_Detached == null || m_Detached.Graph != graph) m_Detached = AnimatorPlayer.Detached(Controller, graph);
                return m_Detached;
            }
        }

        internal override bool CanChangeInputs => false;
        internal override bool CanSetWeights => false;
        internal override bool FinishesAtDuration => false;

        /// <summary>Whether <paramref name="target"/> is reachable from <paramref name="root"/>
        /// through connected inputs (zero-allocation, depth-capped).</summary>
        internal static bool Reaches(PlayableNode root, PlayableNode target, int depth = 0)
        {
            if (root == null || root.Destroyed || depth > 64) return false;
            if (ReferenceEquals(root, target)) return true;
            for (int i = 0; i < root.Inputs.Count; i++)
            {
                var inp = root.Inputs[i].Node;
                if (inp != null && Reaches(inp, target, depth + 1)) return true;
            }
            return false;
        }

        /// <summary>Whether any live animation output in <paramref name="node"/>'s graph targeting
        /// <paramref name="animator"/> currently reaches <paramref name="node"/>.</summary>
        internal static bool ReachesAnimator(PlayableNode node, Animator animator)
        {
            if (node == null || node.Destroyed || node.Graph == null || animator == null) return false;
            var outputs = node.Graph.Outputs;
            for (int i = 0; i < outputs.Count; i++)
            {
                var o = outputs[i];
                if (o.Destroyed || o.Source == null) continue;
                if (!ReferenceEquals((o.Engine as AnimationOutputState)?.Target, animator)) continue;
                if (Reaches(o.Source, node)) return true;
            }
            return false;
        }

        /// <summary>The player, made for the Animator an animation output of the graph targets.
        /// On Unity 6000.0.71f1 (tests/projects/animsynccurve), only outputs that actually reach
        /// this playable bind it.</summary>
        internal AnimatorPlayer EnsurePlayer()
        {
            if (Player != null || Controller == null || Node == null || Node.Destroyed || Node.Graph == null || Node.Graph.Destroyed) return Player;
            bool measured = Compat.AnimSyncAndPlayableCurveMeasured;
            foreach (var o in Node.Graph.Outputs)
            {
                if (o.Destroyed) continue;
                var target = (o.Engine as AnimationOutputState)?.Target;
                if (target == null) continue;
                if (measured && !Reaches(o.Source, Node)) continue;
                return EnsurePlayer(target);
            }
            return null;
        }

        internal AnimatorPlayer EnsurePlayer(Animator animator)
        {
            if (Player != null || Controller == null || animator == null) return Player;
            var graph = Controller.Graph;
            if (graph == null) return null;
            Player = new AnimatorPlayer(animator, Controller, graph, animator.StreamBindings)
            {
                Playable = new UnityEngine.Animations.AnimatorControllerPlayable(Node.ToHandle()),
            };
            if (m_Detached != null && m_Detached.Graph == graph) Player.AdoptFrom(m_Detached);
            m_Detached = null;
            Player.InstantiateBehaviours();
            return Player;
        }

        AnimatorPlayer BindPlayer(AnimationEvaluation e)
        {
            var player = EnsurePlayer(e.Animator);
            if (player == null) return null;
            if (!ReferenceEquals(player.Bindings, e.Bindings))
            {
                if (!ReferenceEquals(player.Bindings.Root, e.Bindings.Root) && !Compat.AnimSyncAndPlayableCurveMeasured)
                    return null;
                player.Rebind(e.Bindings, e.Animator);
            }
            Bound = true;
            return player;
        }

        internal override void Prepare(PlayableNode node, in FrameData info)
        {
            EnsurePlayer()?.StepLayers(info.deltaTime * info.effectiveSpeed);
        }

        internal override void Bind(AnimationEvaluation e, PlayableNode node)
        {
            BindPlayer(e);
        }

        internal override void Evaluate(AnimationEvaluation e, PlayableNode node, int viaPort, float weight, AnimStream into)
        {
            var player = BindPlayer(e);
            if (player == null) return;
            if (e.ReferencePose) return;
            player.EvaluateInto(into.Values, into.Animated, into.Objects, into.ObjectAnimated);
            AnimationEvaluation.CaptureRootPoseRotation(e, into);
            if (player.FootIK()) into.FootIK = true;
            if (e.Animator.Human is { } human)
            {
                // A supported generic controller uses the same default humanoid pose as a generic clip output.
                into.ClipSampled |= ReferenceEquals(e.GenericMotionController, this);
                Humanoid(e, player, human, weight, into);
            }
            // Its parameter curves drive its own float parameters from its own layers, before the
            // graph mixes this pose with anything (see PlayableParameters.Sample). Under an outer
            // mixer or layer mixer, a weight-0 branch is skipped and leaves parameters unchanged
            // (matches the Unity 6000.0.71f1 Editor, tests/projects/animsynccurve).
            if (!Compat.AnimSyncAndPlayableCurveMeasured || weight > 0f)
                PlayableParameters.Sample(player, e.Animator);
            e.Note(this, node);
        }

        Unbound.Runtime.Humanoid.HumanRootMotionSample m_LastBody;
        bool m_HumanClips;
        int m_HumanClipsVersion = -1;

        /// <summary>Whether one of the controller's clips is humanoid (its overrides included).</summary>
        internal bool HasHumanClips
        {
            get
            {
                if (Controller == null) return false;
                int version = Controller.OverrideVersion;
                if (m_HumanClipsVersion == version) return m_HumanClips;
                m_HumanClipsVersion = version;
                m_HumanClips = false;
                foreach (var clip in Controller.animationClips)
                    if (clip != null && clip.HasHumanCurves) { m_HumanClips = true; break; }
                return m_HumanClips;
            }
        }

        /// <summary>On a humanoid Animator the controller's stream carries what the Animator's own
        /// controller gives its pose and root motion passes: the humanoid root motion of its
        /// clips blended over its layers, the body and goal curves placed by it, the pose that
        /// places the body under layers masked without Root, and an IK pass for a base layer that
        /// asks for one. Matches the Unity 6000.0.71f1 Editor, tests/projects/humanoid
        /// controllerGraph.*: a controller as the source of an Animator's only output records
        /// the rows of the same controller on the Animator (a state, Foot IK, a transition, a
        /// blend tree, a Direct blend tree, an override and an additive layer, also with masks
        /// without Root and of the upper body). IK passes of the layers above the first,
        /// OnStateIK and the controller below mixers or jobs are unmeasured; other releases
        /// take the same path unmeasured. A paused playable is not prepared, so its states keep
        /// their last interval and every evaluation steps the root over it again
        /// (controllerGraph.paused: for eight updates of one delta time the Editor's root keeps
        /// the turn and the forward step of the update before the pause while the feet pivot
        /// goes on correcting the rest; another delta time while paused is unmeasured).</summary>
        void Humanoid(AnimationEvaluation e, AnimatorPlayer player, Unbound.Runtime.Humanoid.AnimatorHuman human, float weight, AnimStream into)
        {
            bool allowGenericCrossfade = ReferenceEquals(e.GenericCrossfadeController, this);
            if (e.Replay) into.BodyMotion = m_LastBody;
            else
            {
                player.BlendHumanMotion(human, out into.BodyMotion, ReferenceEquals(e.AdditiveBodyController, this),
                    ReferenceEquals(e.GenericMotionController, this), allowGenericCrossfade);
                m_LastBody = into.BodyMotion;
            }
            if (into.BodyMotion.HasMotion) into.GoalsInMotion = true;
            else if (e.MotionMode == RootMotionMode.Human
                && player.GenericLocalRootMotion(out var genericDelta, out var genericTurn, genericBaseOnly: false)
                && (genericDelta != Vector3.zero || !QuaternionMath.Equal(genericTurn, Quaternion.identity)))
            {
                into.BodyMotion = new Unbound.Runtime.Humanoid.HumanRootMotionSample
                {
                    HasMotion = true,
                    Delta = new Unbound.Runtime.Humanoid.Trs(
                        new Unbound.Runtime.Humanoid.F4(genericDelta.x, genericDelta.y, genericDelta.z, 0f),
                        new Unbound.Runtime.Humanoid.F4(genericTurn.x, genericTurn.y, genericTurn.z, genericTurn.w),
                        Unbound.Runtime.Humanoid.F4.One3),
                    Body = Unbound.Runtime.Humanoid.Trs.Identity,
                    Root = Unbound.Runtime.Humanoid.Trs.Identity,
                    Motion = Unbound.Runtime.Humanoid.Trs.Identity,
                    LeftFoot = Unbound.Runtime.Humanoid.Trs.Identity,
                    RightFoot = Unbound.Runtime.Humanoid.Trs.Identity,
                    LeftFootSlip = Unbound.Runtime.Humanoid.Trs.Identity,
                    RightFootSlip = Unbound.Runtime.Humanoid.Trs.Identity,
                    GravityWeight = 0f,
                };
            }
            if (!allowGenericCrossfade && player.TransitionMixesHumanAndGeneric && (e.Animator.m_ApplyRootMotion || MoveCallbacks.Any(e.Animator))
                && player.GenericLocalRootMotion(out var fadeDelta, out var fadeTurn, genericBaseOnly: false)
                && (fadeDelta != Vector3.zero || !QuaternionMath.Equal(fadeTurn, Quaternion.identity)))
            {
                var curT = into.BodyMotion.Delta.t;
                var curQ = into.BodyMotion.Delta.q;
                var combinedQ = QuaternionMath.Normalize(new Quaternion(curQ.x, curQ.y, curQ.z, curQ.w) * fadeTurn);
                into.BodyMotion.HasMotion = true;
                into.BodyMotion.Delta = new Unbound.Runtime.Humanoid.Trs(
                    new Unbound.Runtime.Humanoid.F4(curT.x + fadeDelta.x, curT.y + fadeDelta.y, curT.z + fadeDelta.z, 0f),
                    new Unbound.Runtime.Humanoid.F4(combinedQ.x, combinedQ.y, combinedQ.z, combinedQ.w),
                    Unbound.Runtime.Humanoid.F4.One3);
            }
            if (weight > 0f)
            {
                if (player.BaseLayerIKPass) e.PlayableIK = true;
                for (int layer = 0; layer < player.Layers.Length && layer < 64; layer++)
                    if (player.Layers[layer].Def.IKPass) e.PlayableIKLayerMask |= 1UL << layer;
            }
            player.MassCenterInto(into);
        }

        /// <summary>
        /// The root motion the controller's evaluation just carried into its stream (called right
        /// after <see cref="Evaluate"/>): the controller's own root motion as
        /// <see cref="AnimatorPlayer.StreamRootMotion"/> computes it for an animation stream fed by
        /// this playable, turned back into a step by <see cref="RootMotionStep.FromVelocities"/>,
        /// the conversion a job above a controller playable already uses. Zero when the Animator
        /// requests no root motion; unknown when the evaluation sampled nothing (no player, another
        /// Animator's bindings, an additive layer's reference) or humanoid clips play (their motion
        /// is the stream's body motion, <see cref="Humanoid"/>). Unbound's
        /// choices (unmeasured): the motion is the Animator's own controller root motion for the
        /// same states; a zero delta time carries no motion; the controller animates the root when
        /// its evaluation animated the root's position or rotation channels (its clips' curves,
        /// their write defaults, or, for a state without write defaults, every channel it keeps) or
        /// one of its sampled clips has a root node's motion.
        /// </summary>
        internal RootMotionStep RootMotion(AnimationEvaluation e, AnimStream into)
        {
            if (e.ReferencePose || e.MotionMode == RootMotionMode.Unsupported || e.Animator == null) return RootMotionStep.Unknown;
            var player = Player;
            if (player == null || player.Bindings != e.Bindings) return RootMotionStep.Unknown;
            var motion = RootMotionStep.Zero;
            if (e.MotionMode is not (RootMotionMode.Zero or RootMotionMode.GenericControllerWithoutRootMotion))
            {
                if (Compat.AnimationStreamVelocityWrites)
                {
                    if (!player.GenericLocalRootMotion(out var delta, out var turn,
                        genericBaseOnly: ReferenceEquals(e.GenericMotionController, this))) return RootMotionStep.Unknown;
                    motion = new RootMotionStep { Known = true, Delta = delta, Turn = turn };
                }
                else
                {
                    if (!player.StreamRootMotion(into.DeltaTime, out _, out _, out var velocity, out var angular,
                        genericBaseOnly: ReferenceEquals(e.GenericMotionController, this))) return RootMotionStep.Unknown;
                    motion = RootMotionStep.FromVelocities(e.Animator, into.DeltaTime, velocity, angular);
                }
            }
            motion.RootUnanimated = RootAnimation.Channels(e, out int pos, out int rot, out int euler)
                && !RootAnimation.Any(into.Animated, into.FloatCount, pos, rot, euler) && !player.SampledRootNodeMotion();
            return motion;
        }

        internal override void AfterWrite(AnimationEvaluation e, PlayableNode node) => Player?.AfterEvaluate();
    }

    /// <summary>An AnimationOffsetPlayable: evaluates its inputs and applies a local position and
    /// rotation offset to bound root transform channels while passing root motion through unchanged
    /// (measured on Unity 6000.0.71f1, tests/projects/playablemotion offset.*).</summary>
    internal sealed class OffsetKind : AnimationKind
    {
        internal Vector3 Position;
        internal Quaternion Rotation = Quaternion.identity;

        internal static Quaternion NormalizedRotation(Quaternion q)
        {
            float sq = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            if (sq < 1e-12f) return Quaternion.identity;
            float inv = 1f / MathF.Sqrt(sq);
            return new Quaternion(q.x * inv, q.y * inv, q.z * inv, q.w * inv);
        }

        internal override void Evaluate(AnimationEvaluation e, PlayableNode node, int viaPort, float weight, AnimStream into)
        {
            if (!Compat.AnimationStreamVelocityWrites)
            {
                if (node.Inputs.Count > 0 && node.Inputs[0].Node != null)
                    e.EvaluateInto(node.Inputs[0].Node, node.Inputs[0].SourcePort, weight, into);
                if (Position == Vector3.zero && QuaternionMath.Equal(Rotation, Quaternion.identity)) return;
                var ob = e.Bindings;
                int opos = ob.BindChannel(CurveBinding.ForType("", "m_LocalPosition.x", typeof(Transform)), false);
                int orot = ob.BindChannel(CurveBinding.ForType("", "m_LocalRotation.x", typeof(Transform)), false);
                if (opos >= 0 && opos + 2 < into.FloatCount && into.Animated[opos])
                {
                    var p = Rotation * new Vector3(into.Values[opos], into.Values[opos + 1], into.Values[opos + 2]) + Position;
                    into.Values[opos] = p.x; into.Values[opos + 1] = p.y; into.Values[opos + 2] = p.z;
                }
                if (orot >= 0 && orot + 3 < into.FloatCount && into.Animated[orot])
                    AnimationEvaluation.SetQ(into.Values, orot, Rotation * AnimationEvaluation.Q(into.Values, orot));
                return;
            }

            int connected = 0;
            for (int i = 0; i < node.Inputs.Count; i++)
            {
                var input = node.Inputs[i];
                if (input.Node == null) continue;
                connected++;
                e.EvaluateInto(input.Node, input.SourcePort, weight * input.Weight, into);
            }
            if (connected == 0 && e.MotionMode != RootMotionMode.Unsupported)
                into.Motion = new RootMotionStep { Known = true, Turn = Quaternion.identity, RootUnanimated = true };

            var root = e.Animator != null ? e.Animator.transform : (e.Bindings?.Root != null ? e.Bindings.Root.transform : null);
            if (root == null) return;
            var b = e.Bindings;
            int pos = b.ChannelOf(root, "position");
            int rot = b.ChannelOf(root, "rotation");
            int euler = b.ChannelOf(root, "euler");
            var rotOff = NormalizedRotation(Rotation);
            if (pos >= 0 && pos + 2 < into.FloatCount)
            {
                var curPos = (into.Animated[pos] || into.Animated[pos + 1] || into.Animated[pos + 2])
                    ? new Vector3(
                        into.Animated[pos] ? into.Values[pos] : 0f,
                        into.Animated[pos + 1] ? into.Values[pos + 1] : 0f,
                        into.Animated[pos + 2] ? into.Values[pos + 2] : 0f)
                    : Vector3.zero;
                var outPos = rotOff * curPos + Position;
                into.Values[pos] = outPos.x; into.Values[pos + 1] = outPos.y; into.Values[pos + 2] = outPos.z;
                for (int k = 0; k < 3; k++) into.Set(pos + k);
            }
            if (rot >= 0 || euler >= 0)
            {
                Quaternion curRot;
                if (into.HasRootPoseRotation) curRot = into.RootPoseRotation;
                else if (AnimationEvaluation.TryReadRootRotation(b, into, root, useBindDefaults: false, out var rq)) curRot = rq;
                else curRot = Quaternion.identity;
                var outRot = QuaternionMath.Normalize(rotOff * curRot);
                into.RootPoseRotation = outRot;
                into.HasRootPoseRotation = true;
                if (rot >= 0 && rot + 3 < into.FloatCount)
                {
                    AnimationEvaluation.SetQ(into.Values, rot, outRot);
                    for (int k = 0; k < 4; k++) into.Set(rot + k);
                    if (euler >= 0 && euler + 2 < into.FloatCount)
                        for (int k = 0; k < 3; k++) into.Animated[euler + k] = false;
                }
                else if (euler >= 0 && euler + 2 < into.FloatCount)
                {
                    var deg = outRot.eulerAngles;
                    into.Values[euler] = deg.x; into.Values[euler + 1] = deg.y; into.Values[euler + 2] = deg.z;
                    for (int k = 0; k < 3; k++) into.Set(euler + k);
                }
            }
        }
    }

    /// <summary>An AnimationMotionXToDeltaPlayable: converts an input stream's absolute root motion
    /// pose into per-step root-motion deltas when root motion is active, or applies relative/absolute
    /// root placement when root motion is off (measured on Unity 6000.0.71f1,
    /// tests/projects/playablemotion m2d.*).</summary>
    internal sealed class MotionXToDeltaKind : AnimationKind
    {
        internal bool AbsoluteMotion = Compat.AnimationStreamVelocityWrites;
        bool m_HasPrevious;
        Vector3 m_PrevPos;
        Quaternion m_PrevRot = Quaternion.identity;
        Vector3 m_PrevScale = Vector3.one;
        RootMotionStep m_LastMotion = RootMotionStep.Zero;
        Unbound.Runtime.Humanoid.HumanRootMotionSample m_LastBody;

        internal override void Bind(AnimationEvaluation e, PlayableNode node)
        {
            if (!Compat.AnimationStreamVelocityWrites || e.Bindings == null) return;
            e.Bindings.BindChannel(CurveBinding.ForType("", "m_LocalPosition.x", typeof(Transform)), false);
            e.Bindings.BindChannel(CurveBinding.ForType("", "m_LocalRotation.x", typeof(Transform)), false);
        }

        internal override void Evaluate(AnimationEvaluation e, PlayableNode node, int viaPort, float weight, AnimStream into)
        {
            if (node.Inputs.Count == 0 || node.Inputs[0].Node == null)
            {
                if (Compat.AnimationStreamVelocityWrites && e.MotionMode != RootMotionMode.Unsupported)
                    into.Motion = new RootMotionStep { Known = true, Turn = Quaternion.identity, RootUnanimated = true };
                return;
            }
            bool was = e.RootMotion;
            e.RootMotion = true;
            try
            {
                var input = node.Inputs[0];
                e.EvaluateInto(input.Node, input.SourcePort, weight * input.Weight, into);
            }
            finally
            {
                e.RootMotion = was;
            }

            var b = e.Bindings;
            var root = e.Animator != null ? e.Animator.transform : (b?.Root != null ? b.Root.transform : null);
            if (root == null) return;

            if (!Compat.AnimationStreamVelocityWrites)
            {
                if (AbsoluteMotion) return;
                int lpos = b.ChannelOf(root, "position"), lrot = b.ChannelOf(root, "rotation");
                var baseRot = lrot >= 0 ? AnimationEvaluation.Q(b.Defaults, lrot) : Quaternion.identity;
                if (lpos >= 0 && into.Animated[lpos])
                {
                    var p = new Vector3(b.Defaults[lpos], b.Defaults[lpos + 1], b.Defaults[lpos + 2])
                        + baseRot * new Vector3(into.Values[lpos], into.Values[lpos + 1], into.Values[lpos + 2]);
                    into.Values[lpos] = p.x; into.Values[lpos + 1] = p.y; into.Values[lpos + 2] = p.z;
                }
                if (lrot >= 0 && into.Animated[lrot])
                    AnimationEvaluation.SetQ(into.Values, lrot, baseRot * AnimationEvaluation.Q(into.Values, lrot));
                return;
            }

            // Reference pose and visibility replay passes must not mutate previous-frame delta state.
            if (e.ReferencePose) return;
            if (e.Replay)
            {
                into.Motion = m_LastMotion;
                if (m_LastBody.HasMotion) into.BodyMotion = m_LastBody;
                return;
            }

            int pos = b.ChannelOf(root, "position");
            int rot = b.ChannelOf(root, "rotation");
            int euler = b.ChannelOf(root, "euler");
            bool hasPos = pos >= 0 && pos + 2 < into.FloatCount && (into.Animated[pos] || into.Animated[pos + 1] || into.Animated[pos + 2]);
            bool hasRot = into.HasRootPoseRotation
                || (rot >= 0 && rot + 3 < into.FloatCount && into.Animated[rot])
                || (euler >= 0 && euler + 2 < into.FloatCount && (into.Animated[euler] || into.Animated[euler + 1] || into.Animated[euler + 2]));

            var rootLocalPos = root.localPosition;
            var rootLocalRot = root.localRotation;
            var rootLocalScale = root.localScale;
            var streamPos = hasPos
                ? new Vector3(
                    into.Animated[pos] ? into.Values[pos] : rootLocalPos.x,
                    into.Animated[pos + 1] ? into.Values[pos + 1] : rootLocalPos.y,
                    into.Animated[pos + 2] ? into.Values[pos + 2] : rootLocalPos.z)
                : rootLocalPos;
            Quaternion streamRot;
            if (into.HasRootPoseRotation) streamRot = into.RootPoseRotation;
            else if (AnimationEvaluation.TryReadRootRotation(b, into, root, useBindDefaults: false, out var rq)) streamRot = rq;
            else streamRot = rootLocalRot;

            bool hasRootMotion = e.HasRootMotion;
            if (!hasRootMotion)
            {
                into.Motion = RootMotionStep.Zero;
                if (AbsoluteMotion || !(hasPos || hasRot)) return;
                if (!m_HasPrevious)
                {
                    m_HasPrevious = true;
                    var invStreamQ = Quaternion.Inverse(streamRot);
                    m_PrevRot = QuaternionMath.Normalize(rootLocalRot * invStreamQ);
                    m_PrevPos = rootLocalPos + m_PrevRot * -streamPos;
                }
                var outPos = m_PrevPos + m_PrevRot * streamPos;
                var outRot = QuaternionMath.Normalize(m_PrevRot * streamRot);
                if (pos >= 0 && pos + 2 < into.FloatCount)
                {
                    into.Values[pos] = outPos.x; into.Values[pos + 1] = outPos.y; into.Values[pos + 2] = outPos.z;
                    for (int k = 0; k < 3; k++) into.Set(pos + k);
                }
                if (rot >= 0 && rot + 3 < into.FloatCount)
                {
                    AnimationEvaluation.SetQ(into.Values, rot, outRot);
                    for (int k = 0; k < 4; k++) into.Set(rot + k);
                    if (euler >= 0 && euler + 2 < into.FloatCount)
                        for (int k = 0; k < 3; k++) into.Animated[euler + k] = false;
                }
                into.RootPoseRotation = outRot;
                into.HasRootPoseRotation = true;
                return;
            }

            Vector3 targetPos, targetScale;
            Quaternion targetRot;
            bool prevValid;
            if (AbsoluteMotion)
            {
                RootMotionStep.RootFrame(e.Animator, out var curWorldPos, out var curWorldRot, out var curWorldScale);
                m_PrevPos = curWorldPos;
                m_PrevRot = curWorldRot;
                m_PrevScale = curWorldScale;
                prevValid = true;
                var parent = root.parent;
                if (parent != null)
                {
                    targetPos = parent.position + parent.rotation * Vector3.Scale(parent.lossyScale, streamPos);
                    targetRot = QuaternionMath.Normalize(parent.rotation * streamRot);
                    targetScale = Vector3.Scale(parent.lossyScale, rootLocalScale);
                }
                else
                {
                    targetPos = streamPos;
                    targetRot = streamRot;
                    targetScale = rootLocalScale;
                }
            }
            else
            {
                prevValid = m_HasPrevious;
                targetPos = streamPos;
                targetRot = streamRot;
                targetScale = rootLocalScale;
            }
            m_HasPrevious = hasPos || hasRot;

            if (prevValid && (hasPos || hasRot))
            {
                var invPrevQ = Quaternion.Inverse(m_PrevRot);
                var local = invPrevQ * (targetPos - m_PrevPos);
                var delta = new Vector3(
                    m_PrevScale.x != 0f ? local.x / m_PrevScale.x : 0f,
                    m_PrevScale.y != 0f ? local.y / m_PrevScale.y : 0f,
                    m_PrevScale.z != 0f ? local.z / m_PrevScale.z : 0f);
                var turn = QuaternionMath.Normalize(invPrevQ * targetRot);
                if (e.Animator.Human != null)
                {
                    float hs = e.Animator.humanScale;
                    if (hs != 0f) delta /= hs;
                    if (!into.BodyMotion.HasMotion)
                    {
                        into.BodyMotion = Unbound.Runtime.Humanoid.HumanRootMotion.NoMotion;
                        into.BodyMotion.HasMotion = true;
                    }
                    into.BodyMotion.Delta = new Unbound.Runtime.Humanoid.Trs(
                        new Unbound.Runtime.Humanoid.F4(delta.x, delta.y, delta.z, 0f),
                        new Unbound.Runtime.Humanoid.F4(turn.x, turn.y, turn.z, turn.w),
                        Unbound.Runtime.Humanoid.F4.One3);
                    into.BodyMotion.GravityWeight = 0f;
                }
                into.Motion = new RootMotionStep { Known = true, Delta = delta, Turn = turn };
            }
            else
            {
                into.Motion = RootMotionStep.Zero;
                if (e.Animator.Human != null && into.BodyMotion.HasMotion)
                {
                    into.BodyMotion.Delta = Unbound.Runtime.Humanoid.Trs.Identity;
                    into.BodyMotion.GravityWeight = 0f;
                }
            }
            if (hasPos || hasRot)
            {
                m_PrevPos = targetPos;
                m_PrevRot = targetRot;
                m_PrevScale = targetScale;
            }
            m_LastMotion = into.Motion;
            m_LastBody = into.BodyMotion;
        }
    }

    /// <summary>An AnimationRemoveScalePlayable: removes root/human scale from root motion without
    /// altering bone or transform scale curves (measured on Unity 6000.0.71f1,
    /// tests/projects/playablemotion remScale.*).</summary>
    internal sealed class RemoveScaleKind : AnimationKind
    {
        internal override void Evaluate(AnimationEvaluation e, PlayableNode node, int viaPort, float weight, AnimStream into)
        {
            int connected = 0;
            for (int i = 0; i < node.Inputs.Count; i++)
            {
                var input = node.Inputs[i];
                if (input.Node == null) continue;
                connected++;
                e.EvaluateInto(input.Node, input.SourcePort, weight * input.Weight, into);
            }
            if (!Compat.AnimationStreamVelocityWrites) return;
            if (connected == 0 && e.MotionMode != RootMotionMode.Unsupported)
                into.Motion = new RootMotionStep { Known = true, Turn = Quaternion.identity, RootUnanimated = true };

            bool hasRootMotion = e.HasRootMotion;
            if (!hasRootMotion) return;

            float humanFactor = e.Animator.Human != null ? e.Animator.humanScale : 1f;
            if (e.RootMotion)
            {
                var root = e.Animator.transform;
                int pos = e.Bindings.ChannelOf(root, "position");
                if (pos >= 0 && pos + 2 < into.FloatCount
                    && (into.Animated[pos] || into.Animated[pos + 1] || into.Animated[pos + 2]))
                {
                    var ls = root.localScale;
                    float sx = ls.x * humanFactor; if (sx == 0f) sx = 1f;
                    float sy = ls.y * humanFactor; if (sy == 0f) sy = 1f;
                    float sz = ls.z * humanFactor; if (sz == 0f) sz = 1f;
                    if (into.Animated[pos]) into.Values[pos] /= sx;
                    if (into.Animated[pos + 1]) into.Values[pos + 1] /= sy;
                    if (into.Animated[pos + 2]) into.Values[pos + 2] /= sz;
                }
                if (e.Animator.Human != null && into.BodyMotion.HasMotion)
                    into.BodyMotion.GravityWeight = 0f;
            }
            else
            {
                if (e.Animator.Human != null && into.BodyMotion.HasMotion)
                {
                    if (humanFactor != 0f) into.BodyMotion.Delta.t = into.BodyMotion.Delta.t * (1f / humanFactor);
                    into.BodyMotion.GravityWeight = 0f;
                }
                else if (into.Motion.Known && humanFactor != 0f && humanFactor != 1f)
                {
                    into.Motion.Delta /= humanFactor;
                }
            }
        }
    }

    /// <summary>An AnimationPosePlayable: retains its configuration properties and safely evaluates
    /// default/captured pose values without crashing.</summary>
    internal sealed class PoseKind : AnimationKind
    {
        internal bool MustReadPreviousPose;
        internal bool ReadDefaultPose;
        internal bool ApplyFootIK;
        float[] m_SavedValues;
        bool[] m_SavedMask;
        int m_SavedCount;

        internal override void Evaluate(AnimationEvaluation e, PlayableNode node, int viaPort, float weight, AnimStream into)
        {
            if (Compat.AnimationStreamVelocityWrites)
            {
                if (MustReadPreviousPose)
                {
                    int n = e.Bindings.FloatCount;
                    if (m_SavedValues == null || m_SavedValues.Length < n)
                    {
                        m_SavedValues = new float[n];
                        m_SavedMask = new bool[n];
                    }
                    m_SavedCount = n;
                    Array.Clear(m_SavedMask, 0, n);
                    foreach (var g in e.Bindings.Groups)
                    {
                        if (!g.Alive || g.IsObject) continue;
                        g.Read(m_SavedValues, g.First);
                        for (int i = 0; i < g.Width; i++) m_SavedMask[g.First + i] = true;
                    }
                    MustReadPreviousPose = false;
                }
                if (m_SavedCount > 0)
                {
                    int n = Math.Min(into.FloatCount, m_SavedCount);
                    var src = ReadDefaultPose ? e.Bindings.Defaults : m_SavedValues;
                    for (int i = 0; i < n; i++)
                    {
                        if (!m_SavedMask[i]) continue;
                        into.Values[i] = src[i];
                        into.Set(i);
                    }
                }
                if (ApplyFootIK && weight > 0f) into.FootIK = true;
                if (e.MotionMode != RootMotionMode.Unsupported)
                    into.Motion = new RootMotionStep { Known = true, Turn = Quaternion.identity, RootUnanimated = true };
                return;
            }
            if (!MustReadPreviousPose) return;
            foreach (var g in e.Bindings.Groups)
            {
                if (!g.Alive || g.IsObject) continue;
                g.Read(into.Values, g.First);
                for (int i = 0; i < g.Width; i++) into.Set(g.First + i);
            }
        }
    }

    internal static class AnimationPlayableUtil
    {
        internal static PlayableHandle Create(PlayableGraph graph, Type type, PlayableKind kind, int inputCount, bool propagateSetTime = false)
        {
            var g = PlayableGraphData.Get(graph) ?? throw new InvalidOperationException("The PlayableGraph is invalid.");
            var n = g.CreateNode(type);
            n.Kind = kind;
            n.PropagateSetTime = propagateSetTime;
            g.SetInputCount(n, inputCount);
            AnimationOutputs.EnsureRegistered();
            return n.ToHandle();
        }

        internal static T Kind<T>(PlayableHandle handle) where T : PlayableKind =>
            PlayableGraphData.Get(handle)?.Kind as T ?? throw new InvalidOperationException("The playable is invalid or not of type " + typeof(T).Name + ".");

        internal static void Check<T>(PlayableHandle handle, string name)
        {
            if (handle.IsValid() && !handle.IsPlayableOfType<T>())
                throw new InvalidCastException("Can't set handle: the playable is not an " + name + ".");
        }
    }
}

namespace UnityEngine.Animations
{
    public partial struct AnimationClipPlayable : IPlayable, IEquatable<AnimationClipPlayable>
    {
        PlayableHandle m_Handle;

        public static AnimationClipPlayable Create(PlayableGraph graph, AnimationClip clip)
        {
            var kind = new ClipKind { Clip = clip, SampleRate = clip != null ? clip.frameRate : 60f };
            return new AnimationClipPlayable(AnimationPlayableUtil.Create(graph, typeof(AnimationClipPlayable), kind, 0));
        }

        internal AnimationClipPlayable(PlayableHandle handle)
        {
            AnimationPlayableUtil.Check<AnimationClipPlayable>(handle, "AnimationClipPlayable");
            m_Handle = handle;
        }

        public PlayableHandle GetHandle() => m_Handle;

        public static implicit operator Playable(AnimationClipPlayable playable) => new Playable(playable.GetHandle());

        public static explicit operator AnimationClipPlayable(Playable playable) => new AnimationClipPlayable(playable.GetHandle());

        public bool Equals(AnimationClipPlayable other) => GetHandle() == other.GetHandle();

        ClipKind Kind => AnimationPlayableUtil.Kind<ClipKind>(m_Handle);

        public AnimationClip GetAnimationClip() => Kind.Clip;

        public bool GetApplyFootIK() => Kind.ApplyFootIK;

        public void SetApplyFootIK(bool value) => Kind.ApplyFootIK = value;

        public bool GetApplyPlayableIK() => Kind.ApplyPlayableIK;

        public void SetApplyPlayableIK(bool value) => Kind.ApplyPlayableIK = value;

        internal bool GetRemoveStartOffset() => Kind.RemoveStartOffset;

        internal void SetRemoveStartOffset(bool value) => Kind.RemoveStartOffset = value;

        internal bool GetOverrideLoopTime() => Kind.OverrideLoopTime;

        internal void SetOverrideLoopTime(bool value) => Kind.OverrideLoopTime = value;

        internal bool GetLoopTime() => Kind.LoopTime;

        internal void SetLoopTime(bool value) => Kind.LoopTime = value;

        internal float GetSampleRate() => Kind.SampleRate;

        internal void SetSampleRate(float value) => Kind.SampleRate = value;
    }

    public partial struct AnimationMixerPlayable : IPlayable, IEquatable<AnimationMixerPlayable>
    {
        PlayableHandle m_Handle;

        static readonly AnimationMixerPlayable m_NullPlayable = new AnimationMixerPlayable(PlayableHandle.Null);

        public static AnimationMixerPlayable Null => m_NullPlayable;

        [Obsolete("normalizeWeights is obsolete. It has no effect and will be removed.")]
        public static AnimationMixerPlayable Create(PlayableGraph graph, int inputCount, bool normalizeWeights) => Create(graph, inputCount);

        public static AnimationMixerPlayable Create(PlayableGraph graph, int inputCount = 0) =>
            new AnimationMixerPlayable(AnimationPlayableUtil.Create(graph, typeof(AnimationMixerPlayable), new MixerKind(), inputCount));

        internal AnimationMixerPlayable(PlayableHandle handle)
        {
            AnimationPlayableUtil.Check<AnimationMixerPlayable>(handle, "AnimationMixerPlayable");
            m_Handle = handle;
        }

        public PlayableHandle GetHandle() => m_Handle;

        public static implicit operator Playable(AnimationMixerPlayable playable) => new Playable(playable.GetHandle());

        public static explicit operator AnimationMixerPlayable(Playable playable) => new AnimationMixerPlayable(playable.GetHandle());

        public bool Equals(AnimationMixerPlayable other) => GetHandle() == other.GetHandle();
    }

    public partial struct AnimationLayerMixerPlayable : IPlayable, IEquatable<AnimationLayerMixerPlayable>
    {
        PlayableHandle m_Handle;

        static readonly AnimationLayerMixerPlayable m_NullPlayable = new AnimationLayerMixerPlayable(PlayableHandle.Null);

        public static AnimationLayerMixerPlayable Null => m_NullPlayable;

        public static AnimationLayerMixerPlayable Create(PlayableGraph graph, int inputCount = 0) => Create(graph, inputCount, true);

        public static AnimationLayerMixerPlayable Create(PlayableGraph graph, int inputCount, bool singleLayerOptimization)
        {
            var kind = new LayerMixerKind { SingleLayerOptimization = singleLayerOptimization };
            return new AnimationLayerMixerPlayable(AnimationPlayableUtil.Create(graph, typeof(AnimationLayerMixerPlayable), kind, inputCount), singleLayerOptimization);
        }

        internal AnimationLayerMixerPlayable(PlayableHandle handle, bool singleLayerOptimization = true)
        {
            AnimationPlayableUtil.Check<AnimationLayerMixerPlayable>(handle, "AnimationLayerMixerPlayable");
            m_Handle = handle;
        }

        public PlayableHandle GetHandle() => m_Handle;

        public static implicit operator Playable(AnimationLayerMixerPlayable playable) => new Playable(playable.GetHandle());

        public static explicit operator AnimationLayerMixerPlayable(Playable playable) => new AnimationLayerMixerPlayable(playable.GetHandle());

        public bool Equals(AnimationLayerMixerPlayable other) => GetHandle() == other.GetHandle();

        LayerMixerKind Kind => AnimationPlayableUtil.Kind<LayerMixerKind>(m_Handle);

        void CheckLayer(uint layerIndex)
        {
            if (layerIndex >= m_Handle.GetInputCount())
                throw new ArgumentOutOfRangeException(nameof(layerIndex), $"layerIndex {layerIndex} must be in the range of 0 to {m_Handle.GetInputCount() - 1}.");
        }

        public bool IsLayerAdditive(uint layerIndex)
        {
            CheckLayer(layerIndex);
            var k = Kind;
            return layerIndex < k.Additive.Count && k.Additive[(int)layerIndex];
        }

        public void SetLayerAdditive(uint layerIndex, bool value)
        {
            CheckLayer(layerIndex);
            var k = Kind;
            k.Ensure((int)layerIndex);
            k.Additive[(int)layerIndex] = value;
        }

        public void SetLayerMaskFromAvatarMask(uint layerIndex, AvatarMask mask)
        {
            CheckLayer(layerIndex);
            if (mask == null) throw new ArgumentNullException(nameof(mask));
            var k = Kind;
            k.Ensure((int)layerIndex);
            // The mask is copied, as Unity does: its transforms and its humanoid body parts.
            var copy = new AvatarMask();
            copy.Copy(mask);
            k.Masks[(int)layerIndex] = copy;
        }
    }

    internal partial struct AnimationOffsetPlayable : IPlayable, IEquatable<AnimationOffsetPlayable>
    {
        PlayableHandle m_Handle;

        static readonly AnimationOffsetPlayable m_NullPlayable = new AnimationOffsetPlayable(PlayableHandle.Null);

        public static AnimationOffsetPlayable Null => m_NullPlayable;

        public static AnimationOffsetPlayable Create(PlayableGraph graph, Vector3 position, Quaternion rotation, int inputCount) =>
            new AnimationOffsetPlayable(AnimationPlayableUtil.Create(graph, typeof(AnimationOffsetPlayable), new OffsetKind { Position = position, Rotation = rotation }, inputCount, propagateSetTime: true));

        internal AnimationOffsetPlayable(PlayableHandle handle)
        {
            AnimationPlayableUtil.Check<AnimationOffsetPlayable>(handle, "AnimationOffsetPlayable");
            m_Handle = handle;
        }

        public PlayableHandle GetHandle() => m_Handle;

        public static implicit operator Playable(AnimationOffsetPlayable playable) => new Playable(playable.GetHandle());

        public static explicit operator AnimationOffsetPlayable(Playable playable) => new AnimationOffsetPlayable(playable.GetHandle());

        public bool Equals(AnimationOffsetPlayable other) => GetHandle() == other.GetHandle();

        public Vector3 GetPosition() => AnimationPlayableUtil.Kind<OffsetKind>(m_Handle).Position;

        public void SetPosition(Vector3 value) => AnimationPlayableUtil.Kind<OffsetKind>(m_Handle).Position = value;

        public Quaternion GetRotation()
        {
            var r = AnimationPlayableUtil.Kind<OffsetKind>(m_Handle).Rotation;
            return Compat.AnimationStreamVelocityWrites ? OffsetKind.NormalizedRotation(r) : r;
        }

        public void SetRotation(Quaternion value) => AnimationPlayableUtil.Kind<OffsetKind>(m_Handle).Rotation = value;
    }

    internal partial struct AnimationMotionXToDeltaPlayable : IPlayable, IEquatable<AnimationMotionXToDeltaPlayable>
    {
        PlayableHandle m_Handle;

        static readonly AnimationMotionXToDeltaPlayable m_NullPlayable = new AnimationMotionXToDeltaPlayable(PlayableHandle.Null);

        public static AnimationMotionXToDeltaPlayable Null => m_NullPlayable;

        public static AnimationMotionXToDeltaPlayable Create(PlayableGraph graph) =>
            new AnimationMotionXToDeltaPlayable(AnimationPlayableUtil.Create(graph, typeof(AnimationMotionXToDeltaPlayable), new MotionXToDeltaKind(), 1));

        AnimationMotionXToDeltaPlayable(PlayableHandle handle)
        {
            AnimationPlayableUtil.Check<AnimationMotionXToDeltaPlayable>(handle, "AnimationMotionXToDeltaPlayable");
            m_Handle = handle;
        }

        public PlayableHandle GetHandle() => m_Handle;

        public static implicit operator Playable(AnimationMotionXToDeltaPlayable playable) => new Playable(playable.GetHandle());

        public static explicit operator AnimationMotionXToDeltaPlayable(Playable playable) => new AnimationMotionXToDeltaPlayable(playable.GetHandle());

        public bool Equals(AnimationMotionXToDeltaPlayable other) => GetHandle() == other.GetHandle();

        public bool IsAbsoluteMotion() => AnimationPlayableUtil.Kind<MotionXToDeltaKind>(m_Handle).AbsoluteMotion;

        public void SetAbsoluteMotion(bool value) => AnimationPlayableUtil.Kind<MotionXToDeltaKind>(m_Handle).AbsoluteMotion = value;
    }

    internal partial struct AnimationRemoveScalePlayable : IPlayable, IEquatable<AnimationRemoveScalePlayable>
    {
        PlayableHandle m_Handle;

        static readonly AnimationRemoveScalePlayable m_NullPlayable = new AnimationRemoveScalePlayable(PlayableHandle.Null);

        public static AnimationRemoveScalePlayable Null => m_NullPlayable;

        public static AnimationRemoveScalePlayable Create(PlayableGraph graph, int inputCount) =>
            new AnimationRemoveScalePlayable(AnimationPlayableUtil.Create(graph, typeof(AnimationRemoveScalePlayable), new RemoveScaleKind(), inputCount, propagateSetTime: true));

        internal AnimationRemoveScalePlayable(PlayableHandle handle)
        {
            AnimationPlayableUtil.Check<AnimationRemoveScalePlayable>(handle, "AnimationRemoveScalePlayable");
            m_Handle = handle;
        }

        public PlayableHandle GetHandle() => m_Handle;

        public static implicit operator Playable(AnimationRemoveScalePlayable playable) => new Playable(playable.GetHandle());

        public static explicit operator AnimationRemoveScalePlayable(Playable playable) => new AnimationRemoveScalePlayable(playable.GetHandle());

        public bool Equals(AnimationRemoveScalePlayable other) => GetHandle() == other.GetHandle();
    }

    internal partial struct AnimationPosePlayable : IPlayable, IEquatable<AnimationPosePlayable>
    {
        PlayableHandle m_Handle;

        static readonly AnimationPosePlayable m_NullPlayable = new AnimationPosePlayable(PlayableHandle.Null);

        public static AnimationPosePlayable Null => m_NullPlayable;

        public static AnimationPosePlayable Create(PlayableGraph graph) =>
            new AnimationPosePlayable(AnimationPlayableUtil.Create(graph, typeof(AnimationPosePlayable), new PoseKind(), 0));

        internal AnimationPosePlayable(PlayableHandle handle)
        {
            AnimationPlayableUtil.Check<AnimationPosePlayable>(handle, "AnimationPosePlayable");
            m_Handle = handle;
        }

        public PlayableHandle GetHandle() => m_Handle;

        public static implicit operator Playable(AnimationPosePlayable playable) => new Playable(playable.GetHandle());

        public static explicit operator AnimationPosePlayable(Playable playable) => new AnimationPosePlayable(playable.GetHandle());

        public bool Equals(AnimationPosePlayable other) => GetHandle() == other.GetHandle();

        PoseKind Kind => AnimationPlayableUtil.Kind<PoseKind>(m_Handle);

        public bool GetMustReadPreviousPose() => Kind.MustReadPreviousPose;

        public void SetMustReadPreviousPose(bool value) => Kind.MustReadPreviousPose = value;

        public bool GetReadDefaultPose() => Kind.ReadDefaultPose;

        public void SetReadDefaultPose(bool value) => Kind.ReadDefaultPose = value;

        public bool GetApplyFootIK() => Kind.ApplyFootIK;

        public void SetApplyFootIK(bool value) => Kind.ApplyFootIK = value;
    }

    public static partial class AnimationPlayableExtensions
    {
        /// <summary>Declares the properties a playable animates ahead of time (the Animator binds
        /// them); Unbound binds what clips animate when they are evaluated.</summary>
        public static void SetAnimatedProperties<U>(this U playable, AnimationClip clip) where U : struct, IPlayable
        {
            var handle = playable.GetHandle();
            SetAnimatedPropertiesInternal(ref handle, clip);
        }

        internal static void SetAnimatedPropertiesInternal(ref PlayableHandle playable, AnimationClip animatedProperties) { }
    }
}

namespace UnityEngine.Playables
{
    public static partial class AnimationPlayableUtilities
    {
        [Obsolete("This function is no longer used as it overrides the Time Update Mode of the Playable Graph. Refer to the documentation for an example of an equivalent function.")]
        public static void Play(Animator animator, Playable playable, PlayableGraph graph)
        {
            var output = UnityEngine.Animations.AnimationPlayableOutput.Create(graph, "AnimationClip", animator);
            output.SetSourcePlayable(playable, 0);
            graph.SyncUpdateAndTimeMode(animator);
            graph.Play();
        }

        public static UnityEngine.Animations.AnimationClipPlayable PlayClip(Animator animator, AnimationClip clip, out PlayableGraph graph)
        {
            graph = PlayableGraph.Create();
            var output = UnityEngine.Animations.AnimationPlayableOutput.Create(graph, "AnimationClip", animator);
            var playable = UnityEngine.Animations.AnimationClipPlayable.Create(graph, clip);
            return PlayOn(output, playable, animator, graph);
        }

        public static UnityEngine.Animations.AnimationMixerPlayable PlayMixer(Animator animator, int inputCount, out PlayableGraph graph)
        {
            graph = PlayableGraph.Create();
            var output = UnityEngine.Animations.AnimationPlayableOutput.Create(graph, "Mixer", animator);
            var playable = UnityEngine.Animations.AnimationMixerPlayable.Create(graph, inputCount);
            return PlayOn(output, playable, animator, graph);
        }

        public static UnityEngine.Animations.AnimationLayerMixerPlayable PlayLayerMixer(Animator animator, int inputCount, out PlayableGraph graph)
        {
            graph = PlayableGraph.Create();
            var output = UnityEngine.Animations.AnimationPlayableOutput.Create(graph, "Mixer", animator);
            var playable = UnityEngine.Animations.AnimationLayerMixerPlayable.Create(graph, inputCount);
            return PlayOn(output, playable, animator, graph);
        }

        public static UnityEngine.Animations.AnimatorControllerPlayable PlayAnimatorController(Animator animator, RuntimeAnimatorController controller, out PlayableGraph graph)
        {
            graph = PlayableGraph.Create();
            var output = UnityEngine.Animations.AnimationPlayableOutput.Create(graph, "AnimatorControllerPlayable", animator);
            var playable = UnityEngine.Animations.AnimatorControllerPlayable.Create(graph, controller);
            return PlayOn(output, playable, animator, graph);
        }

        static V PlayOn<V>(UnityEngine.Animations.AnimationPlayableOutput output, V playable, Animator animator, PlayableGraph graph) where V : struct, IPlayable
        {
            output.SetSourcePlayable(playable);
            graph.SyncUpdateAndTimeMode(animator);
            graph.Play();
            return playable;
        }
    }
}
