using System.Linq;
using Unbound.Runtime;
using Unbound.Tests;
using UnityEngine.Animations;
using UnityEngine.Experimental.Animations;
using UnityEngine.Playables;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>
    /// AnimationStream root motion seen by animation jobs (Scripting API 6000.0: velocity and
    /// angularVelocity "for the evaluated frame", rootMotionPosition/rootMotionRotation "the root
    /// motion position/rotation for the evaluated frame", CopyAnimationStreamMotion "deep copies
    /// motion from a source animation stream", isHumanStream "true if the stream is from a humanoid
    /// avatar"). The values are derived from the Animator's existing root motion: these tests compare
    /// a controller playable's stream with the same controller run by the Animator itself, and keep
    /// Unbound's own unmeasured choices (world-space velocities like Animator.velocity, the root
    /// motion pose as the current root pose moved by them) from drifting. No Native capture backs
    /// them: they are not Unity measurements.
    /// </summary>
    [Collection("Animation")]
    public sealed class AnimationStreamRootMotionTests
    {
        /// <summary>Records the stream's motion in ProcessRootMotion; optionally sets a velocity
        /// first or copies the motion of an input stream.</summary>
        struct MotionJob : IAnimationJob
        {
            internal bool SetVelocity;
            internal Vector3 Velocity, AngularVelocity;
            internal int CopyFromInput;

            internal static Vector3 SeenVelocity, SeenAngularVelocity, SeenRootPosition;
            internal static Quaternion SeenRootRotation;
            internal static bool SeenHuman;
            internal static int Calls;

            public void ProcessRootMotion(AnimationStream stream)
            {
                if (CopyFromInput > 0) stream.CopyAnimationStreamMotion(stream.GetInputStream(CopyFromInput));
                if (SetVelocity)
                {
                    stream.velocity = Velocity;
                    stream.angularVelocity = AngularVelocity;
                    return;
                }
                SeenVelocity = stream.velocity;
                SeenAngularVelocity = stream.angularVelocity;
                SeenRootPosition = stream.rootMotionPosition;
                SeenRootRotation = stream.rootMotionRotation;
                SeenHuman = stream.isHumanStream;
                Calls++;
            }

            public void ProcessAnimation(AnimationStream stream) { }

            internal static void Reset()
            {
                SeenVelocity = SeenAngularVelocity = SeenRootPosition = new Vector3(float.NaN, float.NaN, float.NaN);
                SeenRootRotation = new Quaternion(float.NaN, float.NaN, float.NaN, float.NaN);
                SeenHuman = true;
                Calls = 0;
            }
        }

        static int Hits(string member) => Stubs.HitReport().FirstOrDefault(h => h.Key == member).Value;

        /// <summary>AnimationFixtures.RootMotion: Move moves the root along x (0 to 2 over a second)
        /// and turns it about y (0 to 90).</summary>
        static RuntimeAnimatorController Controller() =>
            (RuntimeAnimatorController)ObjectGraphBuilder.Build(UnityYaml.Parse(AnimationFixtures.RootMotion),
                "streammotion.asset", null, ObjectGraphBuilder.Kind.Asset, null).Objects[9100000];

        static GameObject Rig(string name, out Animator animator, bool applyRootMotion = true)
        {
            var root = new GameObject(name);
            new GameObject("Child").transform.SetParent(root.transform, false);
            animator = root.AddComponent<Animator>();
            animator.applyRootMotion = applyRootMotion;
            return root;
        }

        /// <summary>controller playable → job(s) → output on the Animator, Move playing from 0.</summary>
        static PlayableGraph Graph(Animator animator, RuntimeAnimatorController controller, params MotionJob[] jobs)
        {
            var g = PlayableGraph.Create("stream-motion");
            var output = AnimationPlayableOutput.Create(g, "anim", animator);
            var source = AnimatorControllerPlayable.Create(g, controller);
            Playable top = source;
            foreach (var data in jobs)
            {
                var job = AnimationScriptPlayable.Create(g, data, 1);
                job.ConnectInput(0, top, 0, 1f);
                top = job;
            }
            output.SetSourcePlayable(top);
            source.Play("Move", 0, 0f);
            g.Evaluate(0f);
            return g;
        }

        /// <summary>The same controller run by an Animator itself: its velocities after a step.</summary>
        static void Twin(RuntimeAnimatorController controller, float step, out Vector3 velocity, out Vector3 angular,
            out Vector3 position, out Quaternion rotation)
        {
            var root = Rig("Twin", out var animator);
            try
            {
                animator.runtimeAnimatorController = controller;
                animator.Play("Move", 0, 0);
                animator.Update(0);
                animator.Update(step);
                velocity = animator.velocity;
                angular = animator.angularVelocity;
                position = root.transform.position;
                rotation = root.transform.rotation;
            }
            finally { Object.DestroyImmediate(root); }
        }

        // Red at the base: velocity and angularVelocity were always zero, the pose zero/identity.
        [Fact]
        public void AControllerInputStreamReportsTheAnimatorsRootMotion()
        {
            var controller = Controller();
            Twin(controller, .25f, out var velocity, out var angular, out var position, out var rotation);
            Assert.True(velocity.sqrMagnitude > 1f, "the twin Animator moves");
            var root = Rig("Graph", out var animator);
            var g = Graph(animator, controller, new MotionJob());
            try
            {
                MotionJob.Reset();
                g.Evaluate(.25f);
                Assert.Equal(1, MotionJob.Calls);
                Near.Equal(velocity, MotionJob.SeenVelocity, 1e-4f);
                Near.Equal(angular, MotionJob.SeenAngularVelocity, 1e-4f);
                // Unbound's choice (unmeasured): where the root motion takes the root this frame,
                // i.e. where the Animator's own builtin root motion put its twin.
                Near.Equal(position, MotionJob.SeenRootPosition, 1e-4f);
                Near.Equal(rotation, MotionJob.SeenRootRotation, 1e-4f);
            }
            finally
            {
                g.Destroy();
                Object.DestroyImmediate(root);
            }
        }

        // Red at the base: every velocity read logged the "always zero" warning.
        [Fact]
        public void WithoutRequestedRootMotionTheStreamReportsNoneAndDoesNotWarn()
        {
            var root = Rig("Graph", out var animator, applyRootMotion: false);
            var g = Graph(animator, Controller(), new MotionJob());
            try
            {
                // The root's pose after the first evaluation wrote the controller's absolute root curves.
                var start = root.transform.position;
                var startRotation = root.transform.rotation;
                int before = Hits("AnimationStream.velocity");
                MotionJob.Reset();
                g.Evaluate(.25f);
                Assert.Equal(1, MotionJob.Calls);
                Assert.Equal(before, Hits("AnimationStream.velocity"));
                Near.Equal(Vector3.zero, MotionJob.SeenVelocity);
                Near.Equal(Vector3.zero, MotionJob.SeenAngularVelocity);
                if (Compat.AnimationStreamVelocityWrites)
                {
                    Near.Equal(Vector3.zero, MotionJob.SeenRootPosition, 1e-4f);
                    Near.Equal(Quaternion.identity, MotionJob.SeenRootRotation, 1e-4f);
                }
                else
                {
                    Near.Equal(start, MotionJob.SeenRootPosition, 1e-4f);
                    Near.Equal(startRotation, MotionJob.SeenRootRotation, 1e-4f);
                }
            }
            finally
            {
                g.Destroy();
                Object.DestroyImmediate(root);
            }
        }

        // Red at the base: the setter was ignored, the job above read zero.
        [Fact]
        public void AVelocitySetByAJobIsTheMotionOfTheJobAbove()
        {
            var root = Rig("Graph", out var animator);
            var set = new MotionJob { SetVelocity = true, Velocity = new Vector3(0f, 0f, 7f), AngularVelocity = new Vector3(0f, 2f, 0f) };
            var g = Graph(animator, Controller(), set, new MotionJob());
            try
            {
                int warned = Hits("AnimationStream.velocity (set)");
                MotionJob.Reset();
                g.Evaluate(.25f);
                Assert.Equal(1, MotionJob.Calls);
                Near.Equal(new Vector3(0f, 0f, 7f), MotionJob.SeenVelocity, 1e-4f);
                Near.Equal(new Vector3(0f, 2f, 0f), MotionJob.SeenAngularVelocity, 1e-4f);
                if (Compat.AnimationStreamVelocityWrites)
                    Assert.Equal(warned, Hits("AnimationStream.velocity (set)"));
                else
                    Assert.True(Hits("AnimationStream.velocity (set)") > warned);
            }
            finally
            {
                g.Destroy();
                Object.DestroyImmediate(root);
            }
        }

        // Red at the base: CopyAnimationStreamMotion copied nothing, velocity read zero.
        [Fact]
        public void CopyAnimationStreamMotionTakesAnInputStreamsMotion()
        {
            var controller = Controller();
            Twin(controller, .25f, out var velocity, out var angular, out _, out _);
            var root = Rig("Graph", out var animator);
            var g = PlayableGraph.Create("stream-motion-copy");
            try
            {
                var output = AnimationPlayableOutput.Create(g, "anim", animator);
                var source = AnimatorControllerPlayable.Create(g, controller);
                var job = AnimationScriptPlayable.Create(g, new MotionJob { CopyFromInput = 1 }, 2);
                // Input 0 has no root motion of its own; input 1 is the controller.
                job.ConnectInput(0, AnimationMixerPlayable.Create(g, 0), 0, 1f);
                job.ConnectInput(1, source, 0, 1f);
                output.SetSourcePlayable(job);
                source.Play("Move", 0, 0f);
                g.Evaluate(0f);
                MotionJob.Reset();
                g.Evaluate(.25f);
                Assert.Equal(1, MotionJob.Calls);
                Near.Equal(velocity, MotionJob.SeenVelocity, 1e-4f);
                Near.Equal(angular, MotionJob.SeenAngularVelocity, 1e-4f);
            }
            finally
            {
                g.Destroy();
                Object.DestroyImmediate(root);
            }
        }

        // Guard (green at the base too): streams Unbound computes no motion for stay loud.
        [Fact]
        public void AStreamWithoutComputedMotionStillWarns()
        {
            var root = Rig("Graph", out var animator);
            var g = PlayableGraph.Create("stream-motion-none");
            try
            {
                var output = AnimationPlayableOutput.Create(g, "anim", animator);
                var job = AnimationScriptPlayable.Create(g, new MotionJob(), 1);
                job.ConnectInput(0, AnimationMixerPlayable.Create(g, 0), 0, 1f);
                output.SetSourcePlayable(job);
                int before = Hits("AnimationStream.velocity");
                MotionJob.Reset();
                g.Evaluate(.25f);
                Assert.Equal(1, MotionJob.Calls);
                Near.Equal(Vector3.zero, MotionJob.SeenVelocity);
                if (Compat.AnimationStreamVelocityWrites)
                    Assert.Equal(before, Hits("AnimationStream.velocity"));
                else
                    Assert.True(Hits("AnimationStream.velocity") > before);
            }
            finally
            {
                g.Destroy();
                Object.DestroyImmediate(root);
            }
        }

        // Red at the base: isHumanStream logged "humanoid avatars are not supported" on every read.
        // (A humanoid avatar's true answer follows Animator.isHuman; no in-process humanoid fixture.)
        [Fact]
        public void IsHumanStreamFollowsTheAnimatorWithoutWarning()
        {
            var root = Rig("Graph", out var animator);
            var g = Graph(animator, Controller(), new MotionJob());
            try
            {
                int before = Hits("AnimationStream.isHumanStream");
                MotionJob.Reset();
                g.Evaluate(.25f);
                Assert.Equal(1, MotionJob.Calls);
                Assert.Equal(animator.isHuman, MotionJob.SeenHuman);
                Assert.False(MotionJob.SeenHuman);
                Assert.Equal(before, Hits("AnimationStream.isHumanStream"));
            }
            finally
            {
                g.Destroy();
                Object.DestroyImmediate(root);
            }
        }

        static AnimationClip EulerRootClip(string name, Vector3 posEnd, Vector3 eulerEnd)
        {
            var clip = new AnimationClip { name = name };
            clip.SetCurve("", typeof(Transform), "m_LocalPosition.x", AnimationCurve.Linear(0f, 0f, 1f, posEnd.x));
            clip.SetCurve("", typeof(Transform), "m_LocalPosition.y", AnimationCurve.Linear(0f, 0f, 1f, posEnd.y));
            clip.SetCurve("", typeof(Transform), "m_LocalPosition.z", AnimationCurve.Linear(0f, 0f, 1f, posEnd.z));
            clip.SetCurve("", typeof(Transform), "localEulerAnglesRaw.x", AnimationCurve.Linear(0f, 0f, 1f, eulerEnd.x));
            clip.SetCurve("", typeof(Transform), "localEulerAnglesRaw.y", AnimationCurve.Linear(0f, 0f, 1f, eulerEnd.y));
            clip.SetCurve("", typeof(Transform), "localEulerAnglesRaw.z", AnimationCurve.Linear(0f, 0f, 1f, eulerEnd.z));
            return clip;
        }

        // Measured on Unity 6000.0.71f1 (tests/projects/playablerootmotion): Euler root curves drive
        // generic playable root motion and local-space stream velocities, while unmeasured families
        // retain the legacy quaternion-only path.
        [Fact]
        public void EulerRootCurvesDriveGenericPlayableRootMotionOnMeasuredFamily()
        {
            var clip = EulerRootClip("EulerTurn", new Vector3(4f, 0f, 0f), new Vector3(0f, 90f, 0f));
            var parent = new GameObject("ScaledParent");
            parent.transform.SetPositionAndRotation(new Vector3(10f, 0f, 4f), Quaternion.Euler(0f, 30f, 0f));
            parent.transform.localScale = new Vector3(2f, 1f, 0.5f);
            var root = new GameObject("Actor");
            root.transform.SetParent(parent.transform, false);
            root.transform.localPosition = new Vector3(2f, 0f, 1f);
            root.transform.localRotation = Quaternion.Euler(0f, 20f, 0f);
            var animator = root.AddComponent<Animator>();
            animator.applyRootMotion = true;
            var g = PlayableGraph.Create("euler-root-motion");
            try
            {
                var output = AnimationPlayableOutput.Create(g, "anim", animator);
                var cp = AnimationClipPlayable.Create(g, clip);
                var job = AnimationScriptPlayable.Create(g, new MotionJob(), 1);
                job.ConnectInput(0, cp, 0, 1f);
                output.SetSourcePlayable(job);
                g.Play();
                g.Evaluate(0f);
                MotionJob.Reset();
                g.Evaluate(0.25f);
                Assert.Equal(1, MotionJob.Calls);
                if (Compat.AnimationStreamVelocityWrites)
                {
                    Near.Equal(new Vector3(4f, 0f, 0f), MotionJob.SeenVelocity, 1e-4f);
                    Near.Equal(new Vector3(0f, Mathf.PI * 0.5f, 0f), MotionJob.SeenAngularVelocity, 1e-4f);
                    Near.Equal(new Vector3(1f, 0f, 0f), MotionJob.SeenRootPosition, 1e-4f);
                    Near.Equal(Quaternion.Euler(0f, 22.5f, 0f), MotionJob.SeenRootRotation, 1e-4f);
                    Near.Equal(Quaternion.Euler(0f, 22.5f, 0f), animator.deltaRotation, 1e-4f);
                }
                else
                {
                    Near.Equal(Quaternion.identity, animator.deltaRotation, 1e-4f);
                }
            }
            finally
            {
                g.Destroy();
                Object.DestroyImmediate(parent);
                Object.DestroyImmediate(clip);
            }
        }

        // Measured on Unity 6000.0.71f1 (tests/projects/playablerootmotion): additive layers skip
        // root motion while still blending the stream's root pose; an AvatarMask that leaves ""
        // inactive and activates another bone masks root motion while keeping root pose updates.
        [Fact]
        public void LayerMixerAdditiveAndMaskedRootRulesMatchMeasuredFamily()
        {
            var clipA = EulerRootClip("A", new Vector3(4f, 0f, 0f), new Vector3(0f, 90f, 0f));
            var clipB = EulerRootClip("B", new Vector3(0f, 0f, 3f), new Vector3(90f, 0f, 0f));
            var mask = new AvatarMask();
            mask.transformCount = 2;
            mask.SetTransformPath(0, "");
            mask.SetTransformActive(0, false);
            mask.SetTransformPath(1, "Child");
            mask.SetTransformActive(1, true);
            var rootA = Rig("AddRig", out var animA);
            var rootM = Rig("MaskRig", out var animM);
            var gA = PlayableGraph.Create("layer-additive");
            var gM = PlayableGraph.Create("layer-masked");
            try
            {
                var lmA = AnimationLayerMixerPlayable.Create(gA, 2);
                gA.Connect(AnimationClipPlayable.Create(gA, clipA), 0, lmA, 0);
                gA.Connect(AnimationClipPlayable.Create(gA, clipB), 0, lmA, 1);
                lmA.SetInputWeight(0, 1f);
                lmA.SetInputWeight(1, 0.5f);
                lmA.SetLayerAdditive(1, true);
                var jobA = AnimationScriptPlayable.Create(gA, new MotionJob(), 1);
                jobA.ConnectInput(0, lmA, 0, 1f);
                AnimationPlayableOutput.Create(gA, "Out", animA).SetSourcePlayable(jobA);
                gA.Play();
                gA.Evaluate(0f);
                MotionJob.Reset();
                gA.Evaluate(0.4f);
                if (Compat.AnimationStreamVelocityWrites)
                {
                    Near.Equal(new Vector3(4f, 0f, 0f), MotionJob.SeenVelocity, 1e-4f);
                    Near.Equal(new Vector3(0f, Mathf.PI * 0.5f, 0f), MotionJob.SeenAngularVelocity, 1e-4f);
                    Near.Equal(new Vector3(1.6f, 0f, 0.6f), MotionJob.SeenRootPosition, 1e-4f);
                }

                var lmM = AnimationLayerMixerPlayable.Create(gM, 2);
                gM.Connect(AnimationClipPlayable.Create(gM, clipA), 0, lmM, 0);
                gM.Connect(AnimationClipPlayable.Create(gM, clipB), 0, lmM, 1);
                lmM.SetInputWeight(0, 1f);
                lmM.SetInputWeight(1, 1f);
                lmM.SetLayerMaskFromAvatarMask(1, mask);
                var jobM = AnimationScriptPlayable.Create(gM, new MotionJob(), 1);
                jobM.ConnectInput(0, lmM, 0, 1f);
                AnimationPlayableOutput.Create(gM, "Out", animM).SetSourcePlayable(jobM);
                gM.Play();
                gM.Evaluate(0f);
                MotionJob.Reset();
                gM.Evaluate(0.4f);
                if (Compat.AnimationStreamVelocityWrites)
                {
                    Near.Equal(new Vector3(4f, 0f, 0f), MotionJob.SeenVelocity, 1e-4f);
                    Near.Equal(new Vector3(0f, 0f, 1.2f), MotionJob.SeenRootPosition, 1e-4f);
                    Near.Equal(Quaternion.Euler(36f, 0f, 0f), MotionJob.SeenRootRotation, 1e-4f);
                }
            }
            finally
            {
                gA.Destroy();
                gM.Destroy();
                Object.DestroyImmediate(mask);
                Object.DestroyImmediate(rootA);
                Object.DestroyImmediate(rootM);
                Object.DestroyImmediate(clipA);
                Object.DestroyImmediate(clipB);
            }
        }

        // Measured on Unity 6000.0.71f1 (tests/projects/playablerootmotion): SetProcessInputs(false)
        // skips evaluating inputs so the job sees zero motion and can write its own velocity.
        [Fact]
        public void SetProcessInputsFalseSkipsInputMotionAndAllowsVelocityOverride()
        {
            var clip = EulerRootClip("A", new Vector3(4f, 0f, 0f), new Vector3(0f, 90f, 0f));
            var root = Rig("NoProc", out var animator);
            var g = PlayableGraph.Create("no-process-inputs");
            try
            {
                var cp = AnimationClipPlayable.Create(g, clip);
                var job = AnimationScriptPlayable.Create(g, new MotionJob
                {
                    SetVelocity = true,
                    Velocity = new Vector3(2f, -1f, 3f),
                    AngularVelocity = new Vector3(0.2f, 0.5f, -0.1f),
                }, 1);
                job.SetProcessInputs(false);
                job.ConnectInput(0, cp, 0, 1f);
                AnimationPlayableOutput.Create(g, "Out", animator).SetSourcePlayable(job);
                g.Play();
                g.Evaluate(0f);
                g.Evaluate(0.25f);
                if (Compat.AnimationStreamVelocityWrites)
                    Near.Equal(new Vector3(0.5f, -0.25f, 0.75f), animator.deltaPosition, 1e-4f);
            }
            finally
            {
                g.Destroy();
                Object.DestroyImmediate(root);
                Object.DestroyImmediate(clip);
            }
        }

        // Regression guard for Animation Rigging: a second output using
        // AnimationStreamSource.PreviousInputs with a 0-input job must preserve Output 0's root motion.
        [Fact]
        public void PreviousInputsRiggingJobPreservesFirstOutputsRootMotion()
        {
            var clip = EulerRootClip("Walk", new Vector3(4f, 0f, 0f), new Vector3(0f, 90f, 0f));
            var root = Rig("Rigged", out var animator);
            var g = PlayableGraph.Create("previous-inputs-rigging");
            try
            {
                var out0 = AnimationPlayableOutput.Create(g, "base", animator);
                out0.SetSourcePlayable(AnimationClipPlayable.Create(g, clip));
                var out1 = AnimationPlayableOutput.Create(g, "rig", animator);
                out1.SetAnimationStreamSource(AnimationStreamSource.PreviousInputs);
                out1.SetSourcePlayable(AnimationScriptPlayable.Create(g, new MotionJob(), 0));
                out1.SetWeight(1f);
                g.Play();
                g.Evaluate(0f);
                g.Evaluate(0.25f);
                Near.Equal(new Vector3(1f, 0f, 0f), animator.deltaPosition, 1e-4f);
                if (Compat.AnimationStreamVelocityWrites)
                    Near.Equal(Quaternion.Euler(0f, 22.5f, 0f), animator.deltaRotation, 1e-4f);
            }
            finally
            {
                g.Destroy();
                Object.DestroyImmediate(root);
                Object.DestroyImmediate(clip);
            }
        }

        // Regression guard: on unmeasured releases an offset playable feeding a job keeps
        // RootMotionStep.Unknown so ApplyRootMotion warns; on measured 6000.0 it passes motion on.
        [Theory]
        [InlineData(TestRelease.Unmeasured, false)]
        [InlineData(TestRelease.Measured, true)]
        public void UnsupportedMotionPlayableIntoJobStaysLoudAndKeepsRootCurves(string release, bool measured)
        {
            using var pin = TestRelease.Pin(release);
            var clip = EulerRootClip("OffsetWalk", new Vector3(4f, 0f, 0f), new Vector3(0f, 90f, 0f));
            var root = Rig("OffsetRig", out var animator);
            var g = PlayableGraph.Create("unsupported-node-job");
            try
            {
                var offset = AnimationOffsetPlayable.Create(g, new Vector3(1f, 0f, 0f), Quaternion.identity, 1);
                offset.ConnectInput(0, AnimationClipPlayable.Create(g, clip), 0, 1f);
                var job = AnimationScriptPlayable.Create(g, new MotionJob(), 1);
                job.ConnectInput(0, offset, 0, 1f);
                AnimationPlayableOutput.Create(g, "Out", animator).SetSourcePlayable(job);
                g.Play();
                g.Evaluate(0f);
                int before = Hits("Animator root motion of this playable graph output");
                g.Evaluate(0.25f);
                Assert.Equal(!measured, Hits("Animator root motion of this playable graph output") > before);
                Near.Equal(measured ? new Vector3(1f, 0f, 0f) : Vector3.zero, animator.deltaPosition, 1e-4f);
            }
            finally
            {
                g.Destroy();
                Object.DestroyImmediate(root);
                Object.DestroyImmediate(clip);
            }
        }

        struct OffsetBoneJob : IAnimationJob
        {
            public TransformStreamHandle Bone;
            public Vector3 Offset;
            internal static Vector3 SeenVelocity;
            public void ProcessRootMotion(AnimationStream stream) => SeenVelocity = stream.velocity;
            public void ProcessAnimation(AnimationStream stream)
            {
                if (!Bone.IsValid(stream)) return;
                Bone.SetLocalPosition(stream, Bone.GetLocalPosition(stream) + Offset);
            }
        }

        [Fact]
        public void AnimatorPlayableGraphExtraOutputRunsAndSurvivesControllerSwap()
        {
            var ctrl1 = Controller();
            var ctrl2 = Controller();
            var root = Rig("ControllerGraphRig", out var animator);
            var child = new GameObject("Bone");
            child.transform.SetParent(root.transform, false);
            child.transform.localPosition = new Vector3(0f, 2f, 0f);
            OffsetBoneJob.SeenVelocity = Vector3.zero;
            try
            {
                animator.runtimeAnimatorController = ctrl1;
                var boneHandle = animator.BindStreamTransform(child.transform);
                var graph = animator.playableGraph;
                Assert.True(graph.IsValid());
                Assert.Equal(1, graph.GetOutputCount());

                var job = new OffsetBoneJob { Bone = boneHandle, Offset = new Vector3(0f, 0f, 5f) };
                var playable = AnimationScriptPlayable.Create(graph, job, 0);
                var extra = AnimationPlayableOutput.Create(graph, "Procedural", animator);
                extra.SetAnimationStreamSource(AnimationStreamSource.PreviousInputs);
                extra.SetSourcePlayable(playable);
                Assert.Equal(2, graph.GetOutputCount());

                // Swapping runtimeAnimatorController must keep the existing playableGraph and its
                // user-added outputs, and rebind stream handles onto the new controller's bindings.
                animator.runtimeAnimatorController = ctrl2;
                Assert.Equal(2, animator.playableGraph.GetOutputCount());
                animator.Play("Move", 0, 0f);

                Time.s_DeltaTime = 0.25f;
                Unbound.Runtime.Playables.PlayableGraphData.UpdateAll();
                AnimationSystem.UpdateAnimators(fixedStep: false);
                AnimationPhases.WritePoses();

                // Second frame advances controller root motion and feeds it to the PreviousInputs job.
                Unbound.Runtime.Playables.PlayableGraphData.UpdateAll();
                AnimationSystem.UpdateAnimators(fixedStep: false);
                AnimationPhases.WritePoses();

                Near.Equal(new Vector3(0f, 2f, 5f), child.transform.localPosition, 1e-4f);
                Assert.True(OffsetBoneJob.SeenVelocity.sqrMagnitude > 0.01f,
                    $"Expected non-zero controller velocity in PreviousInputs job, got {OffsetBoneJob.SeenVelocity}");
                Near.Equal(animator.velocity, OffsetBoneJob.SeenVelocity, 1e-4f);
            }
            finally
            {
                Object.DestroyImmediate(root);
                Object.DestroyImmediate(ctrl1);
                Object.DestroyImmediate(ctrl2);
            }
        }
    }
}
