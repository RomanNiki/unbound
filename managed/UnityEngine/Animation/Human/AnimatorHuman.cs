using System;
using UnityEngine;

namespace Unbound.Runtime.Humanoid
{
    /// <summary>A humanoid Animator's human pose: the muscle curve values the layers write, turned
    /// into the skeleton (retargeting through the avatar's human, twist distribution) and written
    /// to the human skeleton's transforms after every evaluation, as the Editor's Animator does.</summary>
    internal sealed class AnimatorHuman
    {
        readonly Animator m_Animator;
        readonly AvatarConstant m_Constant;
        Transform[] m_Bound;
        readonly SkeletonPose m_AvatarPose, m_W0, m_W1, m_W2;
        readonly HumanPose m_Pose = new HumanPose();

        /// <summary>The retargeted pose of the last evaluation (world root and goals).</summary>
        internal readonly HumanPose Output = new HumanPose();
        internal bool HasOutput;

        readonly float[] m_Values = new float[HumanClipImport.CurveCount];
        readonly bool[] m_Present = new bool[HumanClipImport.CurveCount];
        bool m_Dirty;

        internal AvatarConstant Constant => m_Constant;

        internal Animator Animator => m_Animator;

        /// <summary>Binds the avatar's transforms again: the hierarchy was optimized or
        /// deoptimized, and the pose and its memory stay (6000.0.71f1, tests/projects/animoptimize
        /// h.deopt.played, h.rt.replayed: a deoptimized humanoid plays on).</summary>
        internal void Rebind()
        {
            m_Bound = AvatarBinding.Bind(m_Animator.AvatarRootTransform(), m_Constant);
            m_HumanNodes = null;
        }

        /// <summary>The bound transforms of the human skeleton's bones (the hips and below) and
        /// their human nodes, made on first use for the binding there is.</summary>
        System.Collections.Generic.Dictionary<Transform, int> m_HumanNodes;

        /// <summary>The node of the human skeleton a transform of the hierarchy is bound to as one
        /// of the avatar's bones (the hips or a bone below them; 0: none).</summary>
        internal int HumanNodeOf(Transform transform)
        {
            if (m_HumanNodes == null)
            {
                m_HumanNodes = new System.Collections.Generic.Dictionary<Transform, int>();
                var reverse = m_Constant.HumanSkeletonReverseIndexArray;
                for (int i = 1; i < m_Bound.Length && i < reverse.Length; i++)
                    if (m_Bound[i] != null && reverse[i] > 0) m_HumanNodes[m_Bound[i]] = reverse[i];
            }
            return m_HumanNodes.TryGetValue(transform, out int node) ? node : 0;
        }

        internal AnimatorHuman(Animator animator, AvatarConstant constant)
        {
            m_Animator = animator;
            m_Constant = constant;
            m_Bound = AvatarBinding.Bind(animator.AvatarRootTransform(), constant);
            int n = constant.AvatarSkeleton.Count, h = constant.Human.Skeleton.Count;
            m_AvatarPose = new SkeletonPose(n);
            m_W0 = new SkeletonPose(h);
            m_W1 = new SkeletonPose(h);
            m_W2 = new SkeletonPose(h);
            for (int i = 0; i < m_Values.Length; i++) m_Values[i] = DefaultValue(i);
        }

        /// <summary>A muscle curve's value when nothing animates it: 0, a rotation's w 1.</summary>
        internal static float DefaultValue(int curve) => curve < HumanClipImport.MuscleFirst && curve % 7 == 6 ? 1f : 0f;

        /// <summary>Set by the pose's writer when the evaluation asks for Foot IK (an
        /// AnimationClipPlayable's applyFootIK, a state's Foot IK); the next <see cref="ApplyPose"/>
        /// applies and clears it.</summary>
        internal bool FootIK;

        /// <summary>Set by the pose's writer when the goal curves it wrote hold the goals in the
        /// motion's frame, each placed by its clip's body already (an Animator Controller's,
        /// <see cref="HumanStateGoals"/>), instead of relative to the body; the next
        /// <see cref="ApplyPose"/> takes them so and clears it.</summary>
        internal bool GoalsInMotion;
        // Whether a goal curve was written since the last pose, and the frame of the held ones.
        bool m_GoalsWritten, m_HeldGoalsInMotion;

        internal void Set(int curve, float value)
        {
            m_Values[curve] = value;
            m_Present[curve] = true;
            m_Dirty = true;
            if (HumanStateGoals.Slot(curve) >= 0) m_GoalsWritten = true;
        }

        internal float Value(int curve) => m_Values[curve];

        /// <summary>An evaluation that wrote no humanoid curve (its clips have none) still poses the
        /// avatar: every muscle 0, the body on the root (6000.0.71f1, tests/projects/humanoid
        /// genericOnHuman, genericOnHuman.graph).</summary>
        internal void DefaultPoseUnlessWritten()
        {
            if (m_Dirty) return;
            ClearMotion();
            for (int i = 0; i < m_Values.Length; i++) m_Values[i] = DefaultValue(i);
            Array.Clear(m_Present);
            m_HeldGoalsInMotion = false;
            m_Dirty = true;
        }

        // The mass center pose's curve values (layers whose mask leaves out Root left out), when set.
        readonly float[] m_MassCenterValues = new float[HumanClipImport.CurveCount];
        bool m_HasMassCenter;

        /// <summary>A curve value of the pose that places the body, when it differs from the
        /// animated pose (see AnimatorPlayer.WriteMassCenterPose); kept for the next
        /// <see cref="Apply"/>.</summary>
        internal void SetMassCenter(int curve, float value)
        {
            if (!m_HasMassCenter) Array.Copy(m_Values, m_MassCenterValues, m_Values.Length);
            m_MassCenterValues[curve] = value;
            m_HasMassCenter = true;
            m_Dirty = true;
        }

        readonly HumanPose m_Base = new HumanPose();

        // The root motion of this update: the body relative to the motion, the feet pivot.
        readonly HumanRootMotionMemory m_Memory = new HumanRootMotionMemory();
        HumanRootMotionSample m_Sample;
        bool m_HasSample;
        readonly float[] m_Previous = new float[HumanClipImport.CurveCount];
        readonly float[] m_Current = new float[HumanClipImport.CurveCount];
        readonly int[] m_MotionPrevHints = new int[HumanClipImport.MuscleFirst];
        readonly int[] m_MotionCurHints = new int[HumanClipImport.MuscleFirst];
        internal F4 PivotPosition;
        internal float PivotWeight => PivotHidden ? 0.5f : m_Memory.PivotWeight;
        /// <summary>Set by a playable output's motion while no root motion is requested: the public
        /// pivot weight then reads 0.5 (its position zero) while the feet memory still steps
        /// (6000.0.71f1, tests/projects/humanoid mixer.none).</summary>
        internal bool PivotHidden;

        internal void ClearMotion() => m_HasSample = false;

        /// <summary>A stream of an Animator Controller's pose, whose goal curves hold placed goals
        /// (<see cref="HumanStateGoals"/>), takes them relative to the body this update's motion
        /// and the stream's body curves give (<see cref="HumanRootMotion.PoseBody"/>), as the
        /// playable outputs that blend over it and write it have theirs.</summary>
        internal void PlacedGoalsToBody(Unbound.Runtime.Playables.AnimStream stream)
        {
            if (!m_HasSample) return;
            var b = stream.Bindings;
            float V(int curve)
            {
                int c = b.HumanChannel(curve);
                return c >= 0 && c < stream.FloatCount ? stream.Values[c] : DefaultValue(curve);
            }
            const int root = HumanClipImport.RootFirst;
            var rootX = new Trs(new F4(V(root), V(root + 1), V(root + 2), 0f),
                M.QNormalize(new F4(V(root + 3), V(root + 4), V(root + 5), V(root + 6))), F4.One3);
            Unbound.Runtime.Playables.AnimationEvaluation.GoalsToMotion(stream, HumanRootMotion.PoseBody(rootX, m_Sample), inverse: true);
        }

        /// <summary>A playable's body relative to its motion, retained for visibility replay.
        /// Does not apply root movement or step the feet-pivot memory.</summary>
        internal void SetPoseMotion(in HumanRootMotionSample sample)
        {
            m_Sample = sample;
            m_HasSample = true;
        }

        /// <summary>A clip's root motion between a state's previous and current times.</summary>
        internal void SampleMotion(AnimationClip clip, HumanClipMotion motion, in HumanClipMotionInput input, out HumanRootMotionSample sample)
        {
            bool? loopOverride = input.OverrideLoopTime ? input.LoopTime : (bool?)null;
            bool loop = loopOverride ?? motion.LoopTime;
            bool loopPose = loop && motion.Settings.LoopBlend;
            float previous = HumanRootMotion.ClipTime(motion, input.PreviousTime, input.Speed, input.CycleOffset, out _, loopOverride);
            float current = HumanRootMotion.ClipTime(motion, input.Time, input.Speed, input.CycleOffset, out _, loopOverride);
            // HumanRootMotion.Evaluate reads MotionT/MotionQ (0..6, when present), RootT/RootQ (RootFirst..+6),
            // and LeftFoot/RightFoot goals (GoalFirst..+13).
            int motionFirst = motion.HasMotionCurves ? 0 : HumanClipImport.RootFirst;
            const int motionEnd = HumanClipImport.GoalFirst + 14;
            clip.SampleHumanRange(previous, m_Previous, motionFirst, motionEnd, m_MotionPrevHints, loopPose);
            clip.SampleHumanRange(current, m_Current, motionFirst, motionEnd, m_MotionCurHints, loopPose);
            HumanRootMotion.Evaluate(motion, input, m_Previous, m_Current, clip.HumanPresent, out sample);
        }

        /// <summary>A clip's body at a clip time, read whole (<see cref="HumanRootMotion.ReadRoot"/>).</summary>
        internal Trs SampleBody(AnimationClip clip, float time)
        {
            clip.SampleHumanRange(time, m_Current, HumanClipImport.RootFirst, HumanClipImport.GoalFirst, m_MotionCurHints);
            return HumanRootMotion.ReadRoot(m_Current, clip.HumanPresent);
        }

        /// <summary>A target body part of a clip at <c>input.Time</c> relative to the clip's motion at
        /// <c>input.PreviousTime</c> (<see cref="HumanRootMotion.MatchPart"/>).</summary>
        internal Trs MatchPart(AnimationClip clip, HumanClipMotion motion, in HumanClipMotionInput input, int target)
        {
            // MatchPart reads MotionT/MotionQ (if present), RootT/RootQ, feet (if HeightFromFeet), and the target goal (if target >= 2).
            int first = motion.HasMotionCurves ? 0 : HumanClipImport.RootFirst;
            int fromEnd = motion.HeightFromFeet ? HumanClipImport.GoalFirst + 14 : HumanClipImport.GoalFirst;
            int toEnd = target >= 2 ? HumanClipImport.MuscleFirst : fromEnd;
            bool loopPose = motion.LoopTime && motion.Settings.LoopBlend;
            clip.SampleHumanRange(HumanRootMotion.ClipTime(motion, input.PreviousTime, input.Speed, input.CycleOffset, out _), m_Previous, first, fromEnd, loopPose);
            clip.SampleHumanRange(HumanRootMotion.ClipTime(motion, input.Time, input.Speed, input.CycleOffset, out _), m_Current, first, toEnd, loopPose);
            return HumanRootMotion.MatchPart(motion, input, m_Previous, m_Current, clip.HumanPresent, target);
        }

        /// <summary>A target body part in the previous evaluation's pose relative to its motion (the
        /// root motion pass runs before this evaluation's pose): nothing for the root, the body, or a
        /// goal in the API's goal frame. The body is the animated one, also when a mass center pose
        /// placed it (unmeasured).</summary>
        internal Trs PreviousPosePart(int target)
        {
            if (target == 0) return Trs.Identity;
            if (target == 1) return m_Pose.RootX;
            var x = m_Pose.Goals[target - 2].X;
            x.q = M.QNormalize(M.QMul(x.q, HumanIK.GoalOrientationOffset[target - 2]));
            return x;
        }

        /// <summary>An additive layer clip's body difference at a state's time: its body (RootX)
        /// relative to the body of its additive reference pose (the reference clip at the reference
        /// time, else the clip's first frame), reference⁻¹ · body.</summary>
        internal Trs AdditiveBodyDifference(AnimationClip clip, HumanClipMotion motion, in HumanClipMotionInput input,
            bool extendCycles = true)
        {
            float time = HumanRootMotion.ClipTime(motion, input.Time, input.Speed, input.CycleOffset, out float cycle);
            if (!extendCycles) cycle = 0f;
            int first = motion.HasMotionCurves ? 0 : HumanClipImport.RootFirst;
            int end = motion.HeightFromFeet ? HumanClipImport.GoalFirst + 14 : HumanClipImport.GoalFirst;
            clip.SampleHumanRange(time, m_Current, first, end);
            var body = HumanRootMotion.ReadRoot(m_Current, clip.HumanPresent);
            if ((motion.HasMotionCurves || motion.HasRootCurves) && motion.LoopTime && (motion.Settings.LoopBlend || cycle != 0f))
            {
                // The body relative to its motion takes the clip's loop pose; a looping clip's body
                // goes on with its motion across whole cycles (tests/projects/humanoid additiveLoopPose).
                var x = motion.HasMotionCurves
                    ? HumanRootMotion.ReadMotion(m_Current, clip.HumanPresent)
                    : HumanRootMotion.MotionX(motion, body.t, body.q, motion.HeightFromFeet ? HumanRootMotion.FeetY(m_Current, body) : 0f);
                var relative = HumanRootMotion.LoopBlend(motion, M.InvMul(x, body), time);
                if (cycle != 0f) x = HumanRootMotion.CycleX(x, motion.MotionStartX, motion.MotionStopX, (int)cycle);
                body = M.Mul(x, relative);
            }
            bool referenced = clip.m_HasAdditiveReferencePose && clip.m_AdditiveReferencePoseClip != null;
            var source = referenced ? clip.m_AdditiveReferencePoseClip : clip;
            float referenceTime = source.StartTime + (clip.m_HasAdditiveReferencePose ? clip.m_AdditiveReferencePoseTime : 0f);
            source.SampleHumanRange(referenceTime, m_Previous, HumanClipImport.RootFirst, HumanClipImport.GoalFirst);
            var present = source.HumanPresent;
            if (!HumanRootMotion.HasRoot(present))
                Unbound.Runtime.Stubs.Ignored("Animator additive humanoid reference without a body",
                    "an additive reference clip without body curves (RootT, RootQ) counts as the identity body (not measured)");
            var reference = HumanRootMotion.ReadRoot(m_Previous, present);
            return M.InvMul(reference, body);
        }

        /// <summary>The update's (blended) root motion: the root's delta, the feet pivot, and the
        /// body relative to the motion for this update's pose.</summary>
        internal void ApplyMotion(in HumanRootMotionSample sample, float deltaTime, out AnimatorRootMotion result)
        {
            PivotHidden = false;
            m_Sample = sample;
            m_HasSample = true;
            HumanRootMotion.ApplyToAnimator(m_Sample, AvatarX(), deltaTime, m_Constant.Human.Scale, m_Animator.m_FeetPivotActive, m_Memory, out result);
            PivotPosition = result.PivotPosition;
            HumanRootMotion.EndUpdate(m_Memory, deltaTime);
        }

        /// <summary>An update in which no humanoid clip plays (<see cref="HumanRootMotion.Idle"/>).</summary>
        internal void IdleMotion(float deltaTime)
        {
            PivotHidden = false;
            PivotPosition = HumanRootMotion.Idle(m_Memory, AvatarX(), deltaTime);
        }

        /// <summary>A re-blended sample replaces the retained one (mixer weights changed while
        /// culled): the feet pivot is placed between its feet again, with the pivot weight kept
        /// (6000.0.71f1, tests/projects/animculling humanMixerShape/live: the pivot is the new
        /// body's at the return). Nothing else of the motion memory changes.</summary>
        internal void RepivotMotion(in HumanRootMotionSample sample)
        {
            var a = sample.LeftFoot.t;
            var b = sample.RightFoot.t;
            float pw = m_Memory.PivotWeight;
            m_Memory.Pivot = new F4((b.x - a.x) * pw + a.x, (b.y - a.y) * pw + a.y, (b.z - a.z) * pw + a.z, (b.w - a.w) * pw + a.w);
        }

        internal void ReplayMotion(in AnimatorRootMotion motion, float deltaTime, out AnimatorRootMotion result)
        {
            HumanRootMotion.ProjectMotion(motion.Delta, AvatarX(), deltaTime, m_Constant.Human.Scale,
                m_Memory.Pivot, out result);
            PivotPosition = result.PivotPosition;
        }

        readonly HumanRootMotionMemory m_StreamMemory = new HumanRootMotionMemory();
        readonly System.Collections.Generic.Stack<Unbound.Runtime.Playables.HumanStreamPose> m_StreamPoses =
            new System.Collections.Generic.Stack<Unbound.Runtime.Playables.HumanStreamPose>();

        /// <summary>A human stream pose for an animation job (one per open human stream, reused).</summary>
        internal Unbound.Runtime.Playables.HumanStreamPose RentStreamPose() =>
            m_StreamPoses.Count > 0 ? m_StreamPoses.Pop() : new Unbound.Runtime.Playables.HumanStreamPose(m_Constant);

        internal void ReturnStreamPose(Unbound.Runtime.Playables.HumanStreamPose pose)
        {
            if (pose.Constant == m_Constant) m_StreamPoses.Push(pose);
        }

        /// <summary>The avatar root's world transform as an animation job's human stream sees it: an
        /// evaluation whose humanoid root motion moves the root by the built-in root motion has
        /// moved it already (the root motion pass runs before the jobs' animation pass; measured,
        /// 6000.0.71f1 tests/projects/humanoid stream.*); otherwise where it is. Root motion that a
        /// script (OnAnimatorMove), a Rigidbody or a CharacterController applies uses the root
        /// before it while the movement has yet to run. A measured manual job reads that frame
        /// on a kinematic body (bone.kinematicRoot) or the frame left by its already delivered
        /// OnAnimatorMove callback (bone.scriptedRoot). Other scripted or physics cases report
        /// the root placement they use.</summary>
        internal Trs StreamRoot(bool humanMotion, in HumanRootMotionSample sample, float deltaTime,
            bool useKinematicAnimationRoot, bool useMovedAnimationRoot)
        {
            var root = AvatarX();
            if (!humanMotion || useMovedAnimationRoot) return root;
            var animator = m_Animator;
            bool hasMove = MoveCallbacks.Any(animator);
            if (!animator.m_ApplyRootMotion && !hasMove) return root;
            var body = hasMove ? null : animator.GetComponent<Rigidbody>();
            if (hasMove || body != null || animator.GetComponent<CharacterController>() != null)
            {
                bool measuredKinematic = useKinematicAnimationRoot && !hasMove && body != null && body.isKinematic
                    && body.interpolation == RigidbodyInterpolation.None && animator.updateMode == AnimatorUpdateMode.Normal
                    && animator.GetComponent<CharacterController>() == null;
                if (!measuredKinematic)
                    Unbound.Runtime.Stubs.Ignored("AnimationHumanStream root with scripted or physics root motion",
                        "reads and writes world values in the avatar root's frame before this update's root motion when OnAnimatorMove, a Rigidbody or a CharacterController applies it (not measured)");
                return root;
            }
            PredictMotion(sample, deltaTime, out var result);
            return new Trs(result.Root.t, result.Root.q, root.s);
        }

        /// <summary>This update's root motion step of a sample (<see cref="ApplyMotion"/>) without
        /// stepping the feet pivot memory.</summary>
        internal void PredictMotion(in HumanRootMotionSample sample, float deltaTime, out AnimatorRootMotion result)
        {
            m_StreamMemory.Pivot = m_Memory.Pivot;
            m_StreamMemory.PivotWeight = m_Memory.PivotWeight;
            m_StreamMemory.FirstEvaluation = m_Memory.FirstEvaluation;
            HumanRootMotion.ApplyToAnimator(sample.HasMotion ? sample : HumanRootMotion.NoMotion, AvatarX(), deltaTime, m_Constant.Human.Scale, m_Animator.m_FeetPivotActive,
                m_StreamMemory, out result);
        }

        /// <summary>A human bone's local rotation in the IK step's skeleton pose (relative to its
        /// parent human bone), which the next IK solve and the twist distribution start from.</summary>
        internal void SetBoneLocalRotation(int monoBone, F4 rotation)
        {
            int node = m_Constant.HumanNodeOf(monoBone);
            if (node >= 0) m_W0.X[node].q = rotation;
        }

        /// <summary>Set while OnAnimatorIK runs (the IK API is meant for it).</summary>
        internal bool InIKPass;

        /// <summary>After the layers are written: the pose of the muscle values onto the skeleton,
        /// then each layer with an IK pass (<see cref="RunIK"/>), as the Editor's Animator does in an
        /// explicit evaluation. The player loop runs the IK passes of all Animators layer by layer
        /// instead (<see cref="Unbound.Runtime.AnimationPhases"/>).</summary>
        /// <paramref name="playableIK"/>: playable outputs request an IK pass on the base layer;
        /// the controller's layers request theirs by their IK pass setting.
        internal void Apply(Unbound.Runtime.AnimatorPlayer player, bool playableIK, ulong playableIKLayerMask = 0)
        {
            int layers = ApplyPose(player, playableIK, playableIKLayerMask);
            for (int layer = 0; layer < layers; layer++) RunIK(layer);
        }

        Unbound.Runtime.AnimatorPlayer m_IKPlayer;
        bool m_IKPlayable;
        ulong m_IKPlayableLayerMask;
        int m_IKLayers;
        bool m_HasPrevFeet;
        Trs m_PrevLeftFoot, m_PrevRightFoot;

        /// <summary>Retargets and writes the pose the layers wrote, before any IK pass. Returns the
        /// number of layers whose IK pass <see cref="RunIK"/> may run (0 when nothing was posed).</summary>
        internal int ApplyPose(Unbound.Runtime.AnimatorPlayer player, bool playableIK, ulong playableIKLayerMask = 0)
        {
            m_IKLayers = 0;
            bool footIK = FootIK;
            FootIK = false;
            bool goalsInMotion = GoalsInMotion;
            GoalsInMotion = false;
            if (!m_Dirty) return 0;
            m_Dirty = false;
            // Goal curves nobody wrote this time stay in the frame they were written in.
            if (m_GoalsWritten) m_HeldGoalsInMotion = goalsInMotion;
            m_GoalsWritten = false;
            var placed = m_HeldGoalsInMotion ? m_Present : null;
            var human = m_Constant.Human;
            HumanClipImport.PoseFromCurves(m_Values, m_Present, m_Pose);
            if (m_HasSample) HumanRootMotion.ApplyToPose(m_Pose, m_Sample, placed);
            // The mass center pose places the body, then the animated pose's muscles apply.
            bool massCenter = m_HasMassCenter;
            m_HasMassCenter = false;
            if (massCenter)
            {
                HumanClipImport.PoseFromCurves(m_MassCenterValues, m_Present, m_Base);
                if (m_HasSample) HumanRootMotion.ApplyToPose(m_Base, m_Sample, placed);
            }
            HumanIK.Retarget(human, m_Base, m_Pose, !massCenter, AvatarX(), Output, m_W0, m_W1, true);
            HasOutput = true;
            // Foot IK: after the retarget step, the feet goals take full weight, left foot first,
            // and the solve below moves the legs onto them.
            if (footIK)
            {
                var avatarX = AvatarX();
                bool firstFootEval = !m_HasPrevFeet;
                HumanIK.SetIKOnFeet(true, human, Output, avatarX, m_Animator.m_StabilizeFeet, firstFootEval, m_PrevLeftFoot);
                HumanIK.SetIKOnFeet(false, human, Output, avatarX, m_Animator.m_StabilizeFeet, firstFootEval, m_PrevRightFoot);
            }
            HumanIK.EvaluateIK(human, Output, m_W0, m_W1, m_W2, true, out m_PrevLeftFoot, out m_PrevRightFoot);
            m_HasPrevFeet = true;
            HumanIK.EvaluateEnd(m_Constant, AvatarX(), m_W0, m_W1, m_W2, m_AvatarPose);
            Write();
            m_IKPlayer = player;
            m_IKPlayable = playableIK;
            m_IKPlayableLayerMask = playableIKLayerMask;
            int maskLayers = 0;
            if (playableIKLayerMask != 0)
            {
                ulong m = playableIKLayerMask;
                while (m != 0) { m >>= 1; maskLayers++; }
            }
            m_IKLayers = Math.Max(Math.Max(playableIK ? 1 : 0, maskLayers), player?.Layers.Length ?? 0);
            return m_IKLayers;
        }

        /// <summary>How many layers the last <see cref="ApplyPose"/> may run an IK pass on.</summary>
        internal int IKLayers => m_IKLayers;

        /// <summary>Whether the last <see cref="ApplyPose"/> requested an IK pass on a layer.</summary>
        internal bool HasIKPass(int layer) => layer < m_IKLayers
            && (layer == 0 && m_IKPlayable
                || (layer < 64 && (m_IKPlayableLayerMask & (1UL << layer)) != 0)
                || m_IKPlayer != null && layer < m_IKPlayer.Layers.Length && m_IKPlayer.Layers[layer].Def.IKPass);

        /// <summary>One layer's IK pass: OnAnimatorIK(layer), then OnStateIK of that layer's
        /// states, then the solve of the goals they set (6000.0.71f1, tests/projects/animcallbacks).</summary>
        internal void RunIK(int layer)
        {
            if (!HasIKPass(layer)) return;
            InIKPass = true;
            var player = m_IKPlayer != null && m_IKPlayer.Attached ? m_IKPlayer : null;
            bool outer = player?.EnterDeferred() ?? false;
            try
            {
                SendOnAnimatorIK(layer);
                player?.InvokeStateIK(m_Animator, layer);
            }
            finally
            {
                InIKPass = false;
                player?.ExitDeferred(outer);
            }
            HumanIK.EvaluateIK(m_Constant.Human, Output, m_W0, m_W1, m_W2, false, out _, out _);
            HumanIK.EvaluateEnd(m_Constant, AvatarX(), m_W0, m_W1, m_W2, m_AvatarPose);
            Write();
        }

        /// <summary>The avatar root's world transform (position, rotation, lossy scale).</summary>
        Trs AvatarX()
        {
            var t = m_Animator.transform;
            return new Trs(AvatarBuild.V(t.position), AvatarBuild.Q(t.rotation), AvatarBuild.V(t.lossyScale));
        }

        static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.MethodInfo> s_OnAnimatorIK =
            new System.Collections.Concurrent.ConcurrentDictionary<Type, System.Reflection.MethodInfo>();

        internal static void ClearDomainCaches() => s_OnAnimatorIK.Clear();

        /// <summary>OnAnimatorIK(layerIndex) to the Animator's GameObject's scripts (SendMessage).</summary>
        void SendOnAnimatorIK(int layer)
        {
            var go = m_Animator.gameObject;
            if (go == null) return;
            // Reentrant IK passes (an evaluation inside OnAnimatorIK) each take their own buffers.
            var behaviours = s_Behaviours.Count > 0 ? s_Behaviours.Pop() : new System.Collections.Generic.List<MonoBehaviour>();
            var args = LayerArguments(layer);
            go.GetComponents(behaviours);
            try
            {
                SendOnAnimatorIK(behaviours, args);
            }
            finally
            {
                behaviours.Clear();
                s_Behaviours.Push(behaviours);
            }
        }

        static readonly System.Collections.Generic.Stack<System.Collections.Generic.List<MonoBehaviour>> s_Behaviours =
            new System.Collections.Generic.Stack<System.Collections.Generic.List<MonoBehaviour>>();
        // The callee cannot keep or change a reflection argument array: one per layer index.
        static object[][] s_LayerArguments = Array.Empty<object[]>();

        static object[] LayerArguments(int layer)
        {
            if (layer >= s_LayerArguments.Length)
            {
                var grown = new object[layer + 8][];
                Array.Copy(s_LayerArguments, grown, s_LayerArguments.Length);
                for (int i = s_LayerArguments.Length; i < grown.Length; i++) grown[i] = new object[] { i };
                s_LayerArguments = grown;
            }
            return s_LayerArguments[layer];
        }

        void SendOnAnimatorIK(System.Collections.Generic.List<MonoBehaviour> behaviours, object[] args)
        {
            foreach (var behaviour in behaviours)
            {
                if (behaviour == null || (Compat.DestroyPhasesMeasured && !behaviour.IsActiveAndEnabledNoThrow)) continue;
                var method = s_OnAnimatorIK.GetOrAdd(behaviour.GetType(), type => ScriptMessages.Find(type, "OnAnimatorIK", new[] { typeof(int) }));
                if (method == null) continue;
                try
                {
                    method.Invoke(behaviour, args);
                }
                catch (System.Reflection.TargetInvocationException e)
                {
                    Debug.LogException(e.InnerException ?? e, behaviour);
                }
            }
        }

        bool[] m_Nodes;

        /// <summary>The bound transforms below the root take the pose's local positions and rotations
        /// (the skeleton's nodes, for an Animator without its transform hierarchy).</summary>
        void Write()
        {
            using var physics = AnimatedPhysicsWrites.Begin(m_Animator);
            var skeleton = m_Animator.m_NoHierarchy ? m_Animator.Skeleton : null;
            if (skeleton != null && skeleton.Avatar == m_Constant)
            {
                m_Nodes ??= AvatarBinding.Nodes(m_Constant);
                for (int i = 1; i < m_Nodes.Length; i++)
                {
                    if (!m_Nodes[i]) continue;
                    // The pose as the human gives it, its scale included (the hips carry the
                    // avatar's scale: tests/projects/animoptimize HumanOpt).
                    var x = m_AvatarPose.X[i];
                    var q = Rotation(x.q);
                    x.q = new F4(q.x, q.y, q.z, q.w);
                    skeleton.SetLocal(i, x);
                }
                skeleton.Apply();
                return;
            }
            for (int i = 1; i < m_Bound.Length; i++)
            {
                var t = m_Bound[i];
                if (t == null) continue;
                var x = m_AvatarPose.X[i];
                t.localPosition = new Vector3(x.t.x, x.t.y, x.t.z);
                t.localRotation = Rotation(x.q);
            }
        }

        internal static Quaternion Rotation(F4 q)
        {
            float a = q.y * q.y + q.x * q.x, b = q.w * q.w + q.z * q.z;
            if (b + a <= 1e-30f) return Quaternion.identity;
            var n = M.QNormalize(q);
            return new Quaternion(n.x, n.y, n.z, n.w);
        }
    }
}

namespace UnityEngine
{
    using Unbound.Runtime.Humanoid;

    public partial class Animator
    {
        AnimatorHuman m_Human;

        /// <summary>The human pose state of a humanoid Animator (null otherwise).</summary>
        internal AnimatorHuman Human
        {
            get
            {
                var c = AvatarConstant;
                if (c == null || !c.IsHuman || m_GameObject == null) return m_Human = null;
                if (m_Human == null || m_Human.Constant != c) m_Human = new AnimatorHuman(this, c);
                return m_Human;
            }
        }

        /// <summary>Applies the human pose the layers just wrote (humanoid Animators).</summary>
        internal void ApplyHumanPose()
        {
            var h = m_Human;
            var player = m_Player;
            if (h == null) return;
            Unbound.Runtime.AnimationPhases.ApplyHuman(h, player, playableIK: false);
        }

        /// <summary>Applies the combined playable pose and its requested IK pass. Measured in
        /// Unity 6000.0.71f1: clip and mixer outputs request one pass on a humanoid Animator,
        /// including when its attached controller also requests IK.</summary>
        internal void ApplyPlayableHumanPose(bool playableIK, ulong playableIKLayerMask = 0)
        {
            var h = m_Human;
            var player = m_Player;
            if (h == null) return;
            Unbound.Runtime.AnimationPhases.ApplyHuman(h, player, playableIK, playableIKLayerMask);
        }
    }
}
