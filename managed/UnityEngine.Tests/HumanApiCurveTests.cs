using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine.Animations;
using UnityEngine.Playables;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>Humanoid curves set on a clip through AnimationClip.SetCurve or
    /// AnimationUtility.SetEditorCurve are the clip's humanoid curves, as an asset's (6000.0.71f1
    /// Editor, tests/projects/humanoid apiCurves.*): humanMotion is true, they play as a pose and
    /// mirror with the clip's Mirror setting.</summary>
    [Collection("Animation")]
    public sealed class HumanApiCurveTests : IDisposable
    {
        readonly List<Object> m_Created = new List<Object>();

        public void Dispose()
        {
            foreach (var o in m_Created)
                if (o != null) Object.DestroyImmediate(o);
        }

        static AnimationClip Clip(bool editorCurve, bool mirror)
        {
            var clip = new AnimationClip();
            void Set(string name, float value)
            {
                var curve = AnimationCurve.Constant(0f, 1f, value);
                if (editorCurve) AnimationUtility.SetEditorCurve(clip, EditorCurveBinding.FloatCurve("", typeof(Animator), name), curve);
                else clip.SetCurve("", typeof(Animator), name, curve);
            }
            Set("Left Arm Down-Up", 0.8f);
            Set("RootT.y", 0.9f);
            Set("RootQ.w", 1f);
            if (mirror)
            {
                var settings = AnimationUtility.GetAnimationClipSettings(clip);
                settings.mirror = true;
                AnimationUtility.SetAnimationClipSettings(clip, settings);
            }
            return clip;
        }

        /// <summary>The muscles a clip gives the test humanoid in a manual graph.</summary>
        float[] Muscles(AnimationClip clip)
        {
            var root = AnimationHumanStreamTests.Humanoid(out var animator);
            m_Created.Add(root);
            var graph = PlayableGraph.Create("api curves");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            var playable = AnimationClipPlayable.Create(graph, clip);
            playable.SetApplyFootIK(false);
            AnimationPlayableOutput.Create(graph, "out", animator).SetSourcePlayable(playable);
            try
            {
                graph.Evaluate(0f);
                var handler = new HumanPoseHandler(animator.avatar, root.transform);
                var pose = new HumanPose();
                handler.GetHumanPose(ref pose);
                handler.Dispose();
                return pose.muscles;
            }
            finally
            {
                graph.Destroy();
            }
        }

        static int Muscle(string name) => Array.IndexOf(HumanTrait.MuscleName, name);

        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void ApiSetHumanoidCurvesPlayAsTheClipsHumanoidCurves(bool editorCurve, bool mirror)
        {
            var clip = Clip(editorCurve, mirror);
            Assert.True(clip.humanMotion);
            var muscles = Muscles(clip);
            float left = muscles[Muscle("Left Arm Down-Up")], right = muscles[Muscle("Right Arm Down-Up")];
            Assert.Equal(mirror ? 0f : 0.8f, left, 3);
            Assert.Equal(mirror ? 0.8f : 0f, right, 3);
        }

        const string MirroredWithoutFootGoals = "AnimationClip mirrored humanoid clip without foot goal curves";

        static int Hits(string member)
        {
            foreach (var hit in Unbound.Runtime.Stubs.HitReport())
                if (hit.Key == member) return hit.Value;
            return 0;
        }

        [Theory]
        [InlineData(TestRelease.Measured, true, false)]
        [InlineData(TestRelease.Unmeasured, true, true)]
        [InlineData(TestRelease.Unmeasured, false, false)]
        public void AMirroredClipWithoutFootGoalsReportsUnmeasuredDefaults(string release, bool mirror, bool reports)
        {
            using var pin = TestRelease.Pin(release);
            var clip = Clip(false, mirror);
            m_Created.Add(clip);
            int before = Hits(MirroredWithoutFootGoals);
            Muscles(clip);
            Assert.Equal(reports ? before + 1 : before, Hits(MirroredWithoutFootGoals));
        }

        [Theory]
        [InlineData(TestRelease.Measured, false, false)]
        [InlineData(TestRelease.Unmeasured, false, true)]
        [InlineData(TestRelease.Unmeasured, true, false)]
        public void AClipWithOneFootGoalReportsItWhenItsMirrorDefaultsAreUnmeasured(
            string release, bool both, bool reports)
        {
            using var pin = TestRelease.Pin(release);
            var clip = Clip(false, false);
            m_Created.Add(clip);
            clip.SetCurve("", typeof(Animator), "LeftFootQ.w", AnimationCurve.Constant(0f, 1f, 1f));
            if (both) clip.SetCurve("", typeof(Animator), "RightFootT.y", AnimationCurve.Constant(0f, 1f, 0.1f));
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            settings.mirror = true;
            AnimationUtility.SetAnimationClipSettings(clip, settings);
            int before = Hits(MirroredWithoutFootGoals);
            _ = clip.humanMotion;
            Assert.Equal(reports ? before + 1 : before, Hits(MirroredWithoutFootGoals));
        }

        [Fact]
        public void APoseStreamMirrorsTheMissingComponentsOfFootAndHandGoalRotations()
        {
            using var pin = TestRelease.Pin(TestRelease.Measured);
            var clip = Clip(false, false);
            m_Created.Add(clip);
            clip.SetCurve("", typeof(Animator), "LeftFootQ.y", AnimationCurve.Constant(0f, 1f, .2f));
            clip.SetCurve("", typeof(Animator), "LeftHandQ.x", AnimationCurve.Constant(0f, 1f, .2f));
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            settings.mirror = true;
            AnimationUtility.SetAnimationClipSettings(clip, settings);

            var root = AnimationHumanStreamTests.Humanoid(out var animator);
            m_Created.Add(root);
            m_Created.Add(animator.avatar);
            animator.applyRootMotion = false;
            Quaternion foot = default, hand = default;
            var graph = AnimationHumanStreamTests.Graph(animator, (stream, _) =>
            {
                var pose = stream.AsHuman();
                foot = pose.GetGoalLocalRotation(AvatarIKGoal.RightFoot);
                hand = pose.GetGoalLocalRotation(AvatarIKGoal.RightHand);
            }, clip);
            try { graph.Evaluate(0f); }
            finally { graph.Destroy(); }

            Assert.True(Quaternion.Angle(new Quaternion(0f, 1f, 0f, .2f).normalized, foot) < .1f);
            Assert.True(Quaternion.Angle(new Quaternion(0f, -.2f, 1f, 0f).normalized, hand) < .1f);
        }

        /// <summary>Control: a Transform curve set through SetCurve stays a Transform curve, and a
        /// float curve on the Animator that is no humanoid curve does not make the clip a
        /// humanoid one.</summary>
        [Fact]
        public void OtherApiSetCurvesStayWhatTheyWere()
        {
            var clip = new AnimationClip();
            clip.SetCurve("Hips", typeof(Transform), "localPosition.x", AnimationCurve.Constant(0f, 1f, 1f));
            clip.SetCurve("", typeof(Animator), "Speed", AnimationCurve.Constant(0f, 1f, 2f));
            Assert.False(clip.humanMotion);
            var bindings = AnimationUtility.GetCurveBindings(clip);
            Assert.Contains(bindings, b => b.type == typeof(Transform) && b.propertyName == "m_LocalPosition.x");
            Assert.Contains(bindings, b => b.type == typeof(Animator) && b.propertyName == "Speed");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void RootPathAnimatorCurvesBindToEvaluatingOwnerWhenEarlierAnimatorExists(bool earlierHasHumanAvatar)
        {
            var root = AnimationHumanStreamTests.Humanoid(out var earlier);
            m_Created.Add(root);
            var avatar = earlier.avatar;
            m_Created.Add(avatar);
            if (!earlierHasHumanAvatar) earlier.avatar = null;

            // Attach a second Animator onto the same GameObject (as an unmeasured release or legacy
            // duplicate can produce) so root.GetComponent<Animator>() returns `earlier`, not `owner`.
            var owner = (Animator)Unbound.Runtime.ComponentFactory.Create(typeof(Animator), root);
            root.AddComponentToList(owner);
            owner.avatar = avatar;
            owner.applyRootMotion = false;
            Assert.Same(earlier, root.GetComponent<Animator>());
            Assert.NotSame(earlier, owner);

            // Control: a child GameObject with its own Animator and float parameter.
            var childGo = new GameObject("Child");
            childGo.transform.SetParent(root.transform, false);
            var childAnimator = childGo.AddComponent<Animator>();

            var earlierCtrl = new UnityEditor.Animations.AnimatorController();
            earlierCtrl.AddParameter("Speed", AnimatorControllerParameterType.Float);
            m_Created.Add(earlierCtrl);
            earlier.runtimeAnimatorController = earlierCtrl;

            var ownerCtrl = new UnityEditor.Animations.AnimatorController();
            ownerCtrl.AddParameter("Speed", AnimatorControllerParameterType.Float);
            m_Created.Add(ownerCtrl);
            owner.runtimeAnimatorController = ownerCtrl;

            var childCtrl = new UnityEditor.Animations.AnimatorController();
            childCtrl.AddParameter("ChildSpeed", AnimatorControllerParameterType.Float);
            m_Created.Add(childCtrl);
            childAnimator.runtimeAnimatorController = childCtrl;

            var clip = Clip(editorCurve: false, mirror: false);
            clip.SetCurve("", typeof(Animator), "Speed", AnimationCurve.Constant(0f, 1f, 3.5f));
            clip.SetCurve("Child", typeof(Animator), "ChildSpeed", AnimationCurve.Constant(0f, 1f, 7.25f));
            m_Created.Add(clip);

            var graph = PlayableGraph.Create("owner binding");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            var clipPlayable = AnimationClipPlayable.Create(graph, clip);
            clipPlayable.SetApplyFootIK(false);
            AnimationPlayableOutput.Create(graph, "out", owner).SetSourcePlayable(clipPlayable);
            try
            {
                graph.Evaluate(0f);
                var handler = new HumanPoseHandler(avatar, root.transform);
                var pose = new HumanPose();
                handler.GetHumanPose(ref pose);
                handler.Dispose();

                // Humanoid muscles drove the evaluating `owner` (not zero-muscle DefaultPoseUnlessWritten).
                Assert.Equal(0.8f, pose.muscles[Muscle("Left Arm Down-Up")], 3);
                // Root-path Animator float parameter drove `owner`, leaving `earlier` untouched.
                Assert.Equal(3.5f, owner.GetFloat("Speed"), 3);
                Assert.Equal(0f, earlier.GetFloat("Speed"), 3);
                // Child-path Animator float parameter still bound to the child's Animator.
                Assert.Equal(7.25f, childAnimator.GetFloat("ChildSpeed"), 3);

                // Hashed (player-clip) root-path Animator binding also targets `owner` over `earlier`.
                var hashedBinding = new Unbound.Runtime.CurveBinding
                {
                    Hashed = true,
                    PathHash = 0,
                    ClassId = 95,
                    Attribute = "",
                    AttributeHash = Unbound.Runtime.HashedBindings.Crc32("Speed"),
                };
                var hashedSpec = Unbound.Runtime.PropertyBinder.Resolve(root, root.transform, hashedBinding, false, null, offeredOnly: true, owner: owner);
                Assert.Same(owner, hashedSpec.Target);
            }
            finally
            {
                graph.Destroy();
            }
        }
    }
}
