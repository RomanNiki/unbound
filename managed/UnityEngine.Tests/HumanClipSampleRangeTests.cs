using System;
using System.Collections.Generic;
using Unbound.Runtime;
using Unbound.Runtime.Humanoid;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>
    /// How a Humanoid model clip's conversion samples the clip (6000.0.71f1 Editor). The clip
    /// ends at its last key, the frame count times the frame length in single precision. The
    /// samples are a frame apart from the first key, ceil(span / frame length) + 1 of them; for
    /// some frame counts that division rounds past the count, and the sample after the last key
    /// halves the last key's slope (the mean of the slopes on both sides, the far one flat)
    /// without becoming a key. Measured: tests/projects/modelclips HumanLong (31 frames at 30 a
    /// second: 32 keys a curve, the last slope halved, length 1.03333342), and an import of the
    /// same rig with other clip lengths outside the reference (7 frames at 24 a second and 61
    /// and 62 at 30: one key per frame and one at the end, the last slope halved; 8 at 24 and
    /// 20 and 30 at 30: the same keys, the last slope whole). The Manual and the Scripting API
    /// do not describe the sampling.
    /// </summary>
    [Collection("Animation")]
    public sealed class HumanClipSampleRangeTests : IDisposable
    {
        readonly List<Object> m_Created = new List<Object>();

        public void Dispose()
        {
            foreach (var o in m_Created)
                if (o != null) Object.DestroyImmediate(o);
        }

        /// <summary>A model clip as the importer hands it over: rotation keys of one leg on every
        /// frame, at the frame count times the frame length; hips position keys ending at the
        /// take's end; the clip ending at its last key.</summary>
        AnimationClip ModelClip(float rate, int frames)
        {
            var root = AnimationHumanStreamTests.Humanoid(out var animator);
            m_Created.Add(root);
            m_Created.Add(animator.avatar);
            float frame = 1f / rate, end = frames * frame;
            var clip = new AnimationClip { frameRate = rate };
            m_Created.Add(clip);
            var rotation = new[] { new Keyframe[frames + 1], new Keyframe[frames + 1], new Keyframe[frames + 1], new Keyframe[frames + 1] };
            var height = new Keyframe[frames + 1];
            for (int i = 0; i <= frames; i++)
            {
                var q = Quaternion.Euler(40f * MathF.Sin(i * 0.3f), 0f, 0f);
                for (int c = 0; c < 4; c++) rotation[c][i] = new Keyframe(i * frame, q[c]);
                height[i] = new Keyframe(i == frames ? (float)(frames / (double)rate) : i * frame, 1f + 0.01f * i);
            }
            for (int c = 0; c < 4; c++)
                clip.m_Curves.Add(new ClipCurve
                {
                    Binding = new CurveBinding { Path = "Hips/LeftUpperLeg", Attribute = "m_LocalRotation." + "xyzw"[c], ClassId = EngineTypes.TransformId },
                    Curve = new AnimationCurve(rotation[c]),
                });
            clip.m_Curves.Add(new ClipCurve
            {
                Binding = new CurveBinding { Path = "Hips", Attribute = "m_LocalPosition.y", ClassId = EngineTypes.TransformId },
                Curve = new AnimationCurve(height),
            });
            clip.m_HumanAvatar = animator.avatar;
            clip.m_StartTime = 0f;
            clip.m_StopTime = end;
            clip.m_HasRange = true;
            return clip;
        }

        /// <summary>The lengths measured in the Editor. At 7 frames of 1/24 s and at 31, 61 and
        /// 62 frames of 1/30 s the clip's length divided by the frame length rounds past the
        /// frame count: one sample more, which halves the last key's slope. The other lengths
        /// are the controls with the last slope whole.</summary>
        [Theory]
        [InlineData(24f, 7, true)]
        [InlineData(24f, 8, false)]
        [InlineData(30f, 20, false)]
        [InlineData(30f, 30, false)]
        [InlineData(30f, 31, true)]
        [InlineData(30f, 61, true)]
        [InlineData(30f, 62, true)]
        public void AHumanoidClipKeepsOneKeyPerFrameOfItsRange(float rate, int frames, bool sampledPastTheEnd)
        {
            var clip = ModelClip(rate, frames);
            float frame = 1f / rate;
            Assert.Equal(sampledPastTheEnd, MathF.Ceiling(clip.m_StopTime / frame) > frames);

            clip.ConvertHumanCurves();

            int moving = 0;
            foreach (var c in clip.m_Curves)
            {
                Assert.NotEqual(EngineTypes.TransformId, c.Binding.ClassId);
                Assert.Equal(frames + 1, c.Curve.length);
                for (int i = 0; i <= frames; i++) Assert.Equal(i * frame, c.Curve[i].time);
                Keyframe last = c.Curve[frames], before = c.Curve[frames - 1];
                float slope = (last.value - before.value) / (last.time - before.time);
                if (MathF.Abs(slope) < 1e-3f) continue;
                moving++;
                Assert.Equal(sampledPastTheEnd ? 0.5f * slope : slope, last.inTangent);
                Assert.Equal(last.inTangent, last.outTangent);
            }
            Assert.True(moving > 0);
            Assert.Equal(frames * frame, clip.length);
        }

        /// <summary>A Humanoid clip with a range and no curve on the avatar's nodes (a take
        /// without keys in its span, or curves of another hierarchy) gains no muscle curves:
        /// the samples span the curves' keys, not the clip's range, so nothing is sampled from
        /// the avatar's default pose. Not measured in the Editor.</summary>
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AClipWithoutCurvesOfTheAvatarsNodesIsLeftAsItIs(bool foreignCurve)
        {
            var clip = ModelClip(30f, 20);
            clip.m_Curves.Clear();
            if (foreignCurve)
                clip.m_Curves.Add(new ClipCurve
                {
                    Binding = new CurveBinding { Path = "Elsewhere/Bone", Attribute = "m_LocalPosition.y", ClassId = EngineTypes.TransformId },
                    Curve = AnimationCurve.Linear(0f, 0f, 20f / 30f, 1f),
                });

            clip.ConvertHumanCurves();

            Assert.Equal(foreignCurve ? 1 : 0, clip.m_Curves.Count);
            foreach (var c in clip.m_Curves) Assert.Equal(EngineTypes.TransformId, c.Binding.ClassId);
        }

        /// <summary>A clip on frames 1 to 31 of a take at 30 fps (tests/projects/modelclips
        /// HumanLate): the Editor steps from the clip's start on the take's times and moves the
        /// samples back, so the third is 0.06666668 (not 2 / 30 = 0.06666667) and the 31st,
        /// 0.99999994, is the last one inside the span; the 32nd lies past it. A take from 0
        /// keeps the plain steps.</summary>
        [Fact]
        public void SamplesStepOnTheTakesTimesFromTheClipsStart()
        {
            float frame = 1f / 30f;
            float stop = 31f * frame - frame;
            var times = HumanClipImport.SampleTimes(0f, stop, 30f, 1, frame);
            Assert.Equal(32, times.Length);
            Assert.Equal(0.06666668f, times[2]);
            Assert.Equal(0.99999994f, times[30]);
            Assert.True(times[31] > stop);
            Assert.Equal(2f * frame, HumanClipImport.SampleTimes(0f, stop, 30f, 1)[2]);
        }

        /// <summary>A converted clip ends at its last key or event: on frames 1 to 31 of a take at 30 fps
        /// its transform keys end at 1.00000012 (the importer's range), its muscle keys at
        /// 0.99999994, which is its length (tests/projects/modelclips keys.HumanLate); a transform
        /// curve the clip keeps that ends at 1.00000012 keeps that length
        /// (ends.HumanTwistLate).
        /// An event at the range's end (1, the span) ends the clip there too, and lies at its
        /// normalized end (ends.HumanLateEvents); the settings' stop time agrees when read first.</summary>
        [Theory]
        [InlineData(false, false, 0.99999994f)]
        [InlineData(true, false, 1.00000012f)]
        [InlineData(false, true, 1f)]
        public void AConvertedClipEndsAtItsLastKey(bool keptCurve, bool endEvent, float length)
        {
            var root = AnimationHumanStreamTests.Humanoid(out var animator);
            m_Created.Add(root);
            m_Created.Add(animator.avatar);
            float frame = 1f / 30f;
            var clip = new AnimationClip { frameRate = 30f };
            m_Created.Add(clip);
            var rotation = new[] { new Keyframe[31], new Keyframe[31], new Keyframe[31], new Keyframe[31] };
            var kept = new Keyframe[31];
            for (int i = 0; i <= 30; i++)
            {
                // The take's frame times moved back by the clip's start (frame 1).
                float time = (i + 1) * frame - frame;
                var q = Quaternion.Euler(40f * MathF.Sin(i * 0.3f), 0f, 0f);
                for (int c = 0; c < 4; c++) rotation[c][i] = new Keyframe(time, q[c]);
                kept[i] = new Keyframe(time, 1f + 0.01f * i);
            }
            Assert.Equal(1.00000012f, rotation[0][30].time);
            for (int c = 0; c < 4; c++)
                clip.m_Curves.Add(new ClipCurve
                {
                    Binding = new CurveBinding { Path = "Hips/LeftUpperLeg", Attribute = "m_LocalRotation." + "xyzw"[c], ClassId = EngineTypes.TransformId },
                    Curve = new AnimationCurve(rotation[c]),
                });
            if (keptCurve)
                clip.m_Curves.Add(new ClipCurve
                {
                    Binding = new CurveBinding { Path = "Extra", Attribute = "m_LocalScale.x", ClassId = EngineTypes.TransformId },
                    Curve = new AnimationCurve(kept),
                });
            if (endEvent) clip.AddEvent(new AnimationEvent { time = 1f, functionName = "End" });
            clip.m_HumanAvatar = animator.avatar;
            clip.m_TakeStart = frame;
            clip.m_StartTime = 0f;
            clip.m_StopTime = 1.00000012f;
            clip.m_HasRange = true;
            // Reading the settings or the length converts the clip first.
            Assert.Equal(length, UnityEditor.AnimationUtility.GetAnimationClipSettings(clip).stopTime);
            Assert.Equal(length, clip.length);
            Assert.True(clip.HasHumanCurves);
            if (endEvent) Assert.Equal(clip.length, clip.events[0].time);
        }

        /// <summary>Builds a single-pose Humanoid model clip whose transform curves have either
        /// one keyframe at <paramref name="time"/> (<paramref name="twoKeys"/> false) or two
        /// identical keyframes spanning one frame at 30 fps (control).</summary>
        AnimationClip SinglePoseModelClip(Avatar avatar, float time, float angleDeg, float hipsY, bool twoKeys, float reduction = 0f)
        {
            const float rate = 30f;
            float frame = 1f / rate;
            var clip = new AnimationClip { frameRate = rate, m_HumanKeyReduction = reduction };
            m_Created.Add(clip);
            var q = Quaternion.Euler(angleDeg, 0f, 0f);
            float[] keyTimes = twoKeys ? new[] { time, time + frame } : new[] { time };
            for (int c = 0; c < 4; c++)
            {
                var keys = new Keyframe[keyTimes.Length];
                for (int i = 0; i < keyTimes.Length; i++) keys[i] = new Keyframe(keyTimes[i], q[c]);
                clip.m_Curves.Add(new ClipCurve
                {
                    Binding = new CurveBinding { Path = "Hips/LeftUpperLeg", Attribute = "m_LocalRotation." + "xyzw"[c], ClassId = EngineTypes.TransformId },
                    Curve = new AnimationCurve(keys),
                });
            }
            var hKeys = new Keyframe[keyTimes.Length];
            for (int i = 0; i < keyTimes.Length; i++) hKeys[i] = new Keyframe(keyTimes[i], hipsY);
            clip.m_Curves.Add(new ClipCurve
            {
                Binding = new CurveBinding { Path = "Hips", Attribute = "m_LocalPosition.y", ClassId = EngineTypes.TransformId },
                Curve = new AnimationCurve(hKeys),
            });
            clip.m_HumanAvatar = avatar;
            clip.m_StartTime = 0f;
            clip.m_StopTime = keyTimes[keyTimes.Length - 1];
            clip.m_HasRange = true;
            return clip;
        }

        /// <summary>A 1-keyframe Humanoid clip (both at t=0 and at t>0, with or without keyframe
        /// reduction) converts its transform curves into muscle curves matching a 2-keyframe
        /// constant clip, sets <c>isHumanMotion</c>/<c>humanMotion</c>, and drives the Animator
        /// bone pose.</summary>
        [Theory]
        [InlineData(0f, 0f)]
        [InlineData(0.5f, 0f)]
        [InlineData(0f, 0.005f)]
        [InlineData(0.5f, 0.005f)]
        public void SingleKeyframeHumanoidClipConvertsAtZeroAndNonZeroTime(float time, float reduction)
        {
            Assert.Equal(new[] { time }, HumanClipImport.SampleTimes(time, time, 30f, 1));

            var root = AnimationHumanStreamTests.Humanoid(out var animator);
            m_Created.Add(root);
            m_Created.Add(animator.avatar);

            var oneKey = SinglePoseModelClip(animator.avatar, time, 45f, 1.08f, twoKeys: false, reduction: reduction);
            var twoKey = SinglePoseModelClip(animator.avatar, time, 45f, 1.08f, twoKeys: true, reduction: reduction);

            Assert.True(oneKey.humanMotion);
            Assert.True(oneKey.isHumanMotion);
            Assert.True(oneKey.HasHumanCurves);
            Assert.False(oneKey.empty);
            Assert.True(twoKey.humanMotion);

            Assert.Equal(twoKey.m_Curves.Count, oneKey.m_Curves.Count);
            foreach (var c in oneKey.m_Curves)
            {
                Assert.NotEqual(EngineTypes.TransformId, c.Binding.ClassId);
                Assert.Equal(1, c.Curve.length);
                Assert.Equal(time, c.Curve[0].time);
                Assert.Equal(0f, c.Curve[0].inTangent);
                Assert.Equal(0f, c.Curve[0].outTangent);
            }

            var oneVals = new float[HumanClipImport.CurveCount];
            var twoVals = new float[HumanClipImport.CurveCount];
            oneKey.SampleHuman(time, oneVals);
            twoKey.SampleHuman(time, twoVals);
            for (int i = 0; i < HumanClipImport.CurveCount; i++)
                Assert.Equal(twoVals[i], oneVals[i], 5);

            // Direct Animator playback produces the same retargeted bone rotation as the 2-key control.
            var restRot = animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg).localRotation;
            var ctrlOne = new UnityEditor.Animations.AnimatorController();
            ctrlOne.AddLayer("Base");
            ctrlOne.layers[0].stateMachine.AddState("Pose").motion = oneKey;
            m_Created.Add(ctrlOne);
            animator.runtimeAnimatorController = ctrlOne;
            animator.Rebind();
            animator.Update(0f);
            var playedOne = animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg).localRotation;

            var ctrlTwo = new UnityEditor.Animations.AnimatorController();
            ctrlTwo.AddLayer("Base");
            ctrlTwo.layers[0].stateMachine.AddState("Pose").motion = twoKey;
            m_Created.Add(ctrlTwo);
            animator.runtimeAnimatorController = ctrlTwo;
            animator.Rebind();
            animator.Update(0f);
            var playedTwo = animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg).localRotation;

            Assert.True(Quaternion.Angle(restRot, playedOne) > 5f);
            Assert.True(Quaternion.Angle(playedOne, playedTwo) < 1e-3f);
        }

        /// <summary>A 1-keyframe Humanoid clip inside a 1D BlendTree keeps
        /// <c>BlendTree.isHumanMotion</c> true and blends smoothly with another Humanoid clip,
        /// matching a 2-keyframe constant control.</summary>
        [Fact]
        public void SingleKeyframeHumanoidClipBlendsInBlendTree()
        {
            var root = AnimationHumanStreamTests.Humanoid(out var animator);
            m_Created.Add(root);
            m_Created.Add(animator.avatar);

            var poseAOne = SinglePoseModelClip(animator.avatar, 0f, -35f, 0.95f, twoKeys: false);
            var poseATwo = SinglePoseModelClip(animator.avatar, 0f, -35f, 0.95f, twoKeys: true);
            var poseB = SinglePoseModelClip(animator.avatar, 0f, 55f, 1.15f, twoKeys: true);

            Quaternion EvalBlendTree(AnimationClip firstClip, float blend)
            {
                var ctrl = new UnityEditor.Animations.AnimatorController();
                ctrl.AddParameter("Blend", AnimatorControllerParameterType.Float);
                ctrl.AddLayer("Base");
                var tree = new UnityEditor.Animations.BlendTree
                {
                    blendType = UnityEditor.Animations.BlendTreeType.Simple1D,
                    blendParameter = "Blend",
                    useAutomaticThresholds = false,
                };
                tree.AddChild(firstClip, 0f);
                tree.AddChild(poseB, 1f);
                m_Created.Add(tree);
                m_Created.Add(ctrl);
                Assert.True(tree.isHumanMotion);
                ctrl.layers[0].stateMachine.AddState("BT").motion = tree;
                animator.runtimeAnimatorController = ctrl;
                animator.Rebind();
                animator.SetFloat("Blend", blend);
                animator.Update(0f);
                return animator.GetBoneTransform(HumanBodyBones.LeftUpperLeg).localRotation;
            }

            var oneAt0 = EvalBlendTree(poseAOne, 0f);
            var twoAt0 = EvalBlendTree(poseATwo, 0f);
            var oneAtHalf = EvalBlendTree(poseAOne, 0.5f);
            var twoAtHalf = EvalBlendTree(poseATwo, 0.5f);
            var oneAt1 = EvalBlendTree(poseAOne, 1f);

            Assert.True(Quaternion.Angle(oneAt0, twoAt0) < 1e-3f);
            Assert.True(Quaternion.Angle(oneAtHalf, twoAtHalf) < 1e-3f);
            Assert.True(Quaternion.Angle(oneAt0, oneAtHalf) > 5f);
            Assert.True(Quaternion.Angle(oneAtHalf, oneAt1) > 5f);
        }

        /// <summary>Control: an empty Humanoid clip (no curves, 0-key curves, or invalid NaN/reversed
        /// sample range) gains no muscle curves and keeps <c>isHumanMotion</c> false.</summary>
        [Fact]
        public void EmptyAndInvalidRangeHumanoidClipControlsRemainUnconverted()
        {
            var root = AnimationHumanStreamTests.Humanoid(out var animator);
            m_Created.Add(root);
            m_Created.Add(animator.avatar);

            var emptyClip = new AnimationClip { frameRate = 30f, m_HumanAvatar = animator.avatar, m_StartTime = 0f, m_StopTime = 1f, m_HasRange = true };
            m_Created.Add(emptyClip);
            Assert.False(emptyClip.humanMotion);
            Assert.False(emptyClip.isHumanMotion);
            Assert.False(emptyClip.HasHumanCurves);
            Assert.True(emptyClip.empty);

            var zeroKeyCurveClip = new AnimationClip { frameRate = 30f, m_HumanAvatar = animator.avatar };
            m_Created.Add(zeroKeyCurveClip);
            zeroKeyCurveClip.m_Curves.Add(new ClipCurve
            {
                Binding = new CurveBinding { Path = "Hips", Attribute = "m_LocalPosition.y", ClassId = EngineTypes.TransformId },
                Curve = new AnimationCurve(),
            });
            Assert.False(zeroKeyCurveClip.humanMotion);
            Assert.False(zeroKeyCurveClip.HasHumanCurves);

            foreach (float badTime in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity })
            {
                var badClip = new AnimationClip { frameRate = 30f, m_HumanAvatar = animator.avatar };
                m_Created.Add(badClip);
                badClip.m_Curves.Add(new ClipCurve
                {
                    Binding = new CurveBinding { Path = "Hips", Attribute = "m_LocalPosition.y", ClassId = EngineTypes.TransformId },
                    Curve = new AnimationCurve(new[] { new Keyframe(badTime, 1f) }),
                });
                Assert.False(badClip.humanMotion);
                Assert.False(badClip.HasHumanCurves);
            }

            Assert.Throws<ArgumentOutOfRangeException>(() => HumanClipImport.SampleTimes(1f, 0f, 30f, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => HumanClipImport.SampleTimes(float.NaN, 0f, 30f, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => HumanClipImport.SampleTimes(float.PositiveInfinity, float.PositiveInfinity, 30f, 1));
            Assert.Throws<ArgumentOutOfRangeException>(() => HumanClipImport.SampleTimes(float.NegativeInfinity, 0f, 30f, 1));
        }
    }
}
