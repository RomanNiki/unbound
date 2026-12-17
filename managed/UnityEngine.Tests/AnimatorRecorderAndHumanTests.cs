using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEditor.Animations;
using UnityEngine;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Animation")]
    public class AnimatorRecorderAndHumanTests : IDisposable
    {
        readonly List<Object> m_Created = new List<Object>();

        public void Dispose()
        {
            for (int i = m_Created.Count - 1; i >= 0; i--)
                if (m_Created[i] != null) Object.DestroyImmediate(m_Created[i]);
            m_Created.Clear();
        }

        T Track<T>(T obj) where T : Object
        {
            m_Created.Add(obj);
            return obj;
        }

        Animator CreateMovingRig(out Transform child, out AnimationClip clip)
        {
            var root = Track(new GameObject("RecorderRoot"));
            var childGo = Track(new GameObject("Child"));
            childGo.transform.SetParent(root.transform, false);
            child = childGo.transform;

            clip = Track(new AnimationClip { name = "MoveClip" });
            clip.SetCurve("Child", typeof(Transform), "localPosition.x",
                AnimationCurve.Linear(0f, 0f, 1f, 10f));
            clip.SetCurve("", typeof(Transform), "localPosition.z",
                AnimationCurve.Linear(0f, 0f, 1f, 4f));

            var ctrl = Track(new AnimatorController());
            ctrl.AddLayer("Base Layer");
            var state = ctrl.layers[0].stateMachine.AddState("Move");
            state.motion = clip;

            var animator = root.AddComponent<Animator>();
            animator.applyRootMotion = true;
            animator.runtimeAnimatorController = ctrl;
            return animator;
        }

        [Fact]
        public void RecorderCapturesAndScrubsPosesWithInterpolation()
        {
            var animator = CreateMovingRig(out var child, out _);
            Assert.Equal(AnimatorRecorderMode.Offline, animator.recorderMode);
            Assert.Equal(-1f, animator.recorderStartTime);
            Assert.Equal(-1f, animator.recorderStopTime);

            animator.StartRecording(0);
            Assert.Equal(AnimatorRecorderMode.Record, animator.recorderMode);

            // Record 5 frames at 0.25s steps (times 0.0, 0.25, 0.5, 0.75, 1.0).
            animator.Update(0f);
            for (int i = 0; i < 4; i++) animator.Update(0.25f);

            animator.StopRecording();
            Assert.Equal(AnimatorRecorderMode.Offline, animator.recorderMode);
            Assert.Equal(0f, animator.recorderStartTime, 4);
            Assert.Equal(1f, animator.recorderStopTime, 4);

            animator.StartPlayback();
            Assert.Equal(AnimatorRecorderMode.Playback, animator.recorderMode);
            Assert.Equal(0f, animator.playbackTime, 4);

            // Scrub to midpoint between recorded samples (0.375s -> child.x ~= 3.75).
            animator.playbackTime = 0.375f;
            Assert.Equal(0.375f, animator.playbackTime, 4);
            Assert.InRange(child.localPosition.x, 3.5f, 4.0f);

            // Scrub backwards to start (0s -> child.x ~= 0).
            animator.playbackTime = 0f;
            Assert.InRange(child.localPosition.x, -0.05f, 0.05f);

            // Scrub past end clamps to recorderStopTime.
            animator.playbackTime = 5f;
            Assert.Equal(1f, animator.playbackTime, 4);
            Assert.InRange(child.localPosition.x, 9.5f, 10.1f);

            // Updating in playback mode keeps the scrubbed pose instead of advancing.
            animator.playbackTime = 0.5f;
            float xAtHalf = child.localPosition.x;
            animator.Update(0.25f);
            Assert.Equal(xAtHalf, child.localPosition.x, 4);

            animator.StopPlayback();
            Assert.Equal(AnimatorRecorderMode.Offline, animator.recorderMode);
        }

        [Fact]
        public void RecorderRingBufferCapsFrameCountAndShiftsStartTime()
        {
            var animator = CreateMovingRig(out var child, out _);
            animator.StartRecording(frameCount: 3);

            // Record 6 frames at 0.1s steps: timestamps 0.0, 0.1, 0.2, 0.3, 0.4, 0.5.
            // Ring buffer of 3 keeps only the last 3 frames: [0.3, 0.4, 0.5].
            animator.Update(0f);
            for (int i = 0; i < 5; i++) animator.Update(0.1f);
            animator.StopRecording();

            Assert.Equal(0.3f, animator.recorderStartTime, 3);
            Assert.Equal(0.5f, animator.recorderStopTime, 3);

            animator.StartPlayback();
            animator.playbackTime = 0.0f; // clamps to recorderStartTime (0.3s)
            Assert.Equal(0.3f, animator.playbackTime, 3);
            Assert.InRange(child.localPosition.x, 2.8f, 3.2f);
        }

        [Fact]
        public void SetTargetPredictsFutureRootPoseInWorldSpace()
        {
            var animator = CreateMovingRig(out _, out _);
            animator.transform.position = new Vector3(1f, 0f, 2f);
            animator.Update(0f);

            // Control: before SetTarget, targetPosition is origin and targetRotation is identity.
            Assert.Equal(Vector3.zero, animator.targetPosition);
            Assert.Equal(Quaternion.identity, animator.targetRotation);

            // SetTarget at normalized time 0.5 (clip moves root +4 along local Z over 1s -> +2 at 0.5).
            animator.SetTarget(AvatarTarget.Root, 0.5f);
            Assert.Equal(1f, animator.targetPosition.x, 3);
            Assert.Equal(0f, animator.targetPosition.y, 3);
            Assert.Equal(4f, animator.targetPosition.z, 3);

            // SetTarget at normalized time 1.0 (+4 along Z -> world Z = 2 + 4 = 6).
            animator.SetTarget(AvatarTarget.Root, 1.0f);
            Assert.Equal(6f, animator.targetPosition.z, 3);
        }

        [Fact]
        public void FeetPivotActiveBlendsHumanoidRootMotionPivot()
        {
            static AnimationClip MakeStanceClip(string name, float footOffsetX, float footOffsetZ, float rootMoveZ)
            {
                var clip = new AnimationClip { name = name };
                clip.SetCurve("", typeof(Animator), "RootT.x", AnimationCurve.Linear(0f, 0f, 1f, 0f));
                clip.SetCurve("", typeof(Animator), "RootT.y", AnimationCurve.Linear(0f, 0.9f, 1f, 0.9f));
                clip.SetCurve("", typeof(Animator), "RootT.z", AnimationCurve.Linear(0f, 0f, 1f, rootMoveZ));
                clip.SetCurve("", typeof(Animator), "RootQ.x", AnimationCurve.Linear(0f, 0f, 1f, 0f));
                clip.SetCurve("", typeof(Animator), "RootQ.y", AnimationCurve.Linear(0f, 0f, 1f, 0f));
                clip.SetCurve("", typeof(Animator), "RootQ.z", AnimationCurve.Linear(0f, 0f, 1f, 0f));
                clip.SetCurve("", typeof(Animator), "RootQ.w", AnimationCurve.Linear(0f, 1f, 1f, 1f));
                clip.SetCurve("", typeof(Animator), "LeftFootT.x", AnimationCurve.Linear(0f, -0.2f + footOffsetX, 1f, -0.2f + footOffsetX));
                clip.SetCurve("", typeof(Animator), "LeftFootT.y", AnimationCurve.Linear(0f, 0f, 1f, 0f));
                clip.SetCurve("", typeof(Animator), "LeftFootT.z", AnimationCurve.Linear(0f, footOffsetZ, 1f, footOffsetZ));
                clip.SetCurve("", typeof(Animator), "LeftFootQ.w", AnimationCurve.Linear(0f, 1f, 1f, 1f));
                clip.SetCurve("", typeof(Animator), "RightFootT.x", AnimationCurve.Linear(0f, 0.2f + footOffsetX, 1f, 0.2f + footOffsetX));
                clip.SetCurve("", typeof(Animator), "RightFootT.y", AnimationCurve.Linear(0f, 0f, 1f, 0f));
                clip.SetCurve("", typeof(Animator), "RightFootT.z", AnimationCurve.Linear(0f, footOffsetZ, 1f, footOffsetZ));
                clip.SetCurve("", typeof(Animator), "RightFootQ.w", AnimationCurve.Linear(0f, 1f, 1f, 1f));
                return clip;
            }

            Vector3 RunWithFeetPivot(float feetPivot)
            {
                var root = Track(AnimationHumanStreamTests.Humanoid(out var animator));
                var clipA = Track(MakeStanceClip("StanceA", 0f, 0f, 0.2f));
                var clipB = Track(MakeStanceClip("StanceB", 0.5f, 0.6f, 0.2f));
                var ctrl = Track(new AnimatorController());
                ctrl.AddLayer("Base Layer");
                var stateA = ctrl.layers[0].stateMachine.AddState("A");
                var stateB = ctrl.layers[0].stateMachine.AddState("B");
                stateA.motion = clipA;
                stateB.motion = clipB;
                animator.applyRootMotion = true;
                animator.runtimeAnimatorController = ctrl;
                animator.feetPivotActive = feetPivot;
                animator.Update(0f);
                animator.Update(0.1f);
                // Crossfade to a state with shifted foot placement so the feet pivot correction engages.
                animator.CrossFade("B", 0.2f);
                animator.Update(0.1f);
                animator.Update(0.1f);
                return animator.transform.position;
            }

            var comPos = RunWithFeetPivot(0f);
            var feetPos = RunWithFeetPivot(1f);

            // Control: feetPivotActive=0 (COM pivot) vs feetPivotActive=1 (feet pivot) produces distinct root motion.
            Assert.True(Vector3.Distance(comPos, feetPos) > 0.05f,
                $"Expected feetPivotActive 0 vs 1 to change humanoid root motion, got com={comPos}, feet={feetPos}");
        }

        [Fact]
        public void StabilizeFeetDampsSmallFootJitterWithoutThrowing()
        {
            static AnimationClip MakeJitterFootClip()
            {
                var clip = new AnimationClip { name = "FootJitter" };
                clip.SetCurve("", typeof(Animator), "RootT.x", new AnimationCurve(new Keyframe(0f, 0f), new Keyframe(1f, 0f)));
                clip.SetCurve("", typeof(Animator), "RootT.y", new AnimationCurve(new Keyframe(0f, 0.9f), new Keyframe(1f, 0.9f)));
                clip.SetCurve("", typeof(Animator), "RootT.z", new AnimationCurve(new Keyframe(0f, 0f), new Keyframe(1f, 0f)));
                clip.SetCurve("", typeof(Animator), "RootQ.w", new AnimationCurve(new Keyframe(0f, 1f), new Keyframe(1f, 1f)));
                // Small 0.04m planted-foot jitter (body-relative y=-0.85 -> 0.05m above ground).
                clip.SetCurve("", typeof(Animator), "LeftFootT.x", new AnimationCurve(new Keyframe(0f, -0.1f), new Keyframe(0.5f, -0.06f), new Keyframe(1f, -0.06f)));
                clip.SetCurve("", typeof(Animator), "LeftFootT.y", new AnimationCurve(new Keyframe(0f, -0.85f), new Keyframe(1f, -0.85f)));
                clip.SetCurve("", typeof(Animator), "LeftFootT.z", new AnimationCurve(new Keyframe(0f, 0f), new Keyframe(0.5f, 0.03f), new Keyframe(1f, 0.03f)));
                clip.SetCurve("", typeof(Animator), "LeftFootQ.w", new AnimationCurve(new Keyframe(0f, 1f), new Keyframe(1f, 1f)));
                clip.SetCurve("", typeof(Animator), "RightFootT.x", new AnimationCurve(new Keyframe(0f, 0.1f), new Keyframe(1f, 0.1f)));
                clip.SetCurve("", typeof(Animator), "RightFootT.y", new AnimationCurve(new Keyframe(0f, -0.85f), new Keyframe(1f, -0.85f)));
                clip.SetCurve("", typeof(Animator), "RightFootT.z", new AnimationCurve(new Keyframe(0f, 0f), new Keyframe(1f, 0f)));
                clip.SetCurve("", typeof(Animator), "RightFootQ.w", new AnimationCurve(new Keyframe(0f, 1f), new Keyframe(1f, 1f)));
                return clip;
            }

            float MeasureFootDrift(bool stabilize)
            {
                var root = Track(AnimationHumanStreamTests.Humanoid(out var animator));
                var clip = Track(MakeJitterFootClip());
                var ctrl = Track(new AnimatorController());
                ctrl.AddLayer("Base Layer");
                var state = ctrl.layers[0].stateMachine.AddState("Idle");
                state.motion = clip;
                state.iKOnFeet = true;
                animator.stabilizeFeet = stabilize;
                animator.runtimeAnimatorController = ctrl;
                var leftFoot = animator.GetBoneTransform(HumanBodyBones.LeftFoot);

                animator.Update(0f);
                var p0 = leftFoot.position;
                animator.Update(0.5f);
                var p1 = leftFoot.position;
                return Vector3.Distance(p0, p1);
            }

            float unstablizedDrift = MeasureFootDrift(false);
            float stabilizedDrift = MeasureFootDrift(true);

            // Control: unstablized foot moves noticeably; stabilized foot locks onto previous planted pose.
            Assert.True(unstablizedDrift > 0.01f, $"Expected control unstablized foot drift > 0.01, got {unstablizedDrift}");
            Assert.True(stabilizedDrift < unstablizedDrift * 0.25f,
                $"Expected stabilizeFeet=true to damp foot drift ({stabilizedDrift}) well below control ({unstablizedDrift})");

            // Control: a lifted/swinging foot well above the ground plane moves freely even with stabilizeFeet=true.
            static AnimationClip MakeLiftedFootClip()
            {
                var clip = new AnimationClip { name = "LiftedFoot" };
                clip.SetCurve("", typeof(Animator), "RootT.x", AnimationCurve.Linear(0f, 0f, 1f, 0f));
                clip.SetCurve("", typeof(Animator), "RootT.y", AnimationCurve.Linear(0f, 0.9f, 1f, 0.9f));
                clip.SetCurve("", typeof(Animator), "RootT.z", AnimationCurve.Linear(0f, 0f, 1f, 0f));
                clip.SetCurve("", typeof(Animator), "RootQ.w", AnimationCurve.Linear(0f, 1f, 1f, 1f));
                // Foot lifted to 0.35m above ground (body-relative y=-0.55) with a small 0.04m displacement.
                clip.SetCurve("", typeof(Animator), "LeftFootT.x", AnimationCurve.Linear(0f, -0.1f, 0.5f, -0.06f));
                clip.SetCurve("", typeof(Animator), "LeftFootT.y", AnimationCurve.Linear(0f, -0.55f, 1f, -0.55f));
                clip.SetCurve("", typeof(Animator), "LeftFootT.z", AnimationCurve.Linear(0f, 0f, 0.5f, 0.03f));
                clip.SetCurve("", typeof(Animator), "LeftFootQ.w", AnimationCurve.Linear(0f, 1f, 1f, 1f));
                clip.SetCurve("", typeof(Animator), "RightFootT.x", AnimationCurve.Linear(0f, 0.1f, 1f, 0.1f));
                clip.SetCurve("", typeof(Animator), "RightFootT.y", AnimationCurve.Linear(0f, -0.85f, 1f, -0.85f));
                clip.SetCurve("", typeof(Animator), "RightFootT.z", AnimationCurve.Linear(0f, 0f, 1f, 0f));
                clip.SetCurve("", typeof(Animator), "RightFootQ.w", AnimationCurve.Linear(0f, 1f, 1f, 1f));
                return clip;
            }

            float MeasureLiftedDrift(bool stabilize)
            {
                var root = Track(AnimationHumanStreamTests.Humanoid(out var animator));
                var clip = Track(MakeLiftedFootClip());
                var ctrl = Track(new AnimatorController());
                ctrl.AddLayer("Base Layer");
                var state = ctrl.layers[0].stateMachine.AddState("Swing");
                state.motion = clip;
                state.iKOnFeet = true;
                animator.stabilizeFeet = stabilize;
                animator.runtimeAnimatorController = ctrl;
                var leftFoot = animator.GetBoneTransform(HumanBodyBones.LeftFoot);

                animator.Update(0f);
                var p0 = leftFoot.position;
                animator.Update(0.5f);
                var p1 = leftFoot.position;
                return Vector3.Distance(p0, p1);
            }

            float liftedUnstabilized = MeasureLiftedDrift(false);
            float liftedStabilized = MeasureLiftedDrift(true);
            Assert.True(liftedUnstabilized > 0.01f);
            Assert.Equal(liftedUnstabilized, liftedStabilized, 3);
        }

        [Fact]
        public void RecorderRingBufferWrapAfterLargerRecordingAndWithoutController()
        {
            var go = Track(new GameObject("RecorderWrap"));
            var animator = go.AddComponent<Animator>();
            animator.applyRootMotion = true;

            // First recording: 10 frames (grows internal pool to 10 frames).
            animator.StartRecording(10);
            for (int i = 0; i < 10; i++)
            {
                go.transform.localPosition = new Vector3(i * 10f, 0f, 0f);
                animator.Update(0.1f);
            }
            animator.StopRecording();

            // Second recording with smaller ring capacity (3 frames) wrapping across 5 frames.
            animator.StartRecording(3);
            for (int i = 0; i < 5; i++)
            {
                go.transform.localPosition = new Vector3(100f + i, 0f, 0f);
                animator.Update(0.1f);
            }
            animator.StopRecording();

            // Latest 3 frames are at t = 0.2, 0.3, 0.4 with localPosition.x = 102, 103, 104.
            Assert.Equal(0.2f, animator.recorderStartTime, 3);
            Assert.Equal(0.4f, animator.recorderStopTime, 3);

            // Scrubbing playbackTime works even when runtimeAnimatorController is null.
            animator.StartPlayback();
            animator.playbackTime = 0.2f;
            Assert.Equal(102f, go.transform.localPosition.x, 2);
            animator.playbackTime = 0.3f;
            Assert.Equal(103f, go.transform.localPosition.x, 2);
            animator.playbackTime = 0.4f;
            Assert.Equal(104f, go.transform.localPosition.x, 2);
            animator.StopPlayback();
        }

        [Fact]
        public void HumanPoseHandlerJointPathsRoundTripsAvatarAndHumanPoses()
        {
            var root = Track(AnimationHumanStreamTests.Humanoid(out var animator));
            var avatar = animator.avatar;
            string[] jointPaths =
            {
                "Hips",
                "Hips/Spine",
                "Hips/Spine/Chest",
                "Hips/Spine/Chest/LeftUpperArm",
                "Hips/Spine/Chest/LeftUpperArm/LeftLowerArm",
                "Hips/LeftUpperLeg",
                "Hips/LeftUpperLeg/LeftLowerLeg",
            };

            using var writer = new HumanPoseHandler(avatar, jointPaths);
            using var reader = new HumanPoseHandler(avatar, jointPaths);
            using var buffer = new NativeArray<float>(jointPaths.Length * 7, Allocator.Temp);

            var inputPose = new HumanPose
            {
                bodyPosition = new Vector3(0.1f, 0.95f, 0.2f),
                bodyRotation = Quaternion.Euler(0f, 30f, 0f),
                muscles = new float[HumanTrait.MuscleCount],
            };
            inputPose.muscles[0] = 0.4f;  // Spine Front-Back
            inputPose.muscles[40] = 0.6f; // Left Arm Down-Up
            writer.SetInternalHumanPose(ref inputPose);
            writer.GetInternalAvatarPose(buffer);

            // Control: verify non-trivial pose floats were written into the avatar pose buffer.
            bool anyNonZero = false;
            for (int i = 0; i < buffer.Length; i++)
                if (Mathf.Abs(buffer[i]) > 1e-4f) { anyNonZero = true; break; }
            Assert.True(anyNonZero);

            reader.SetInternalAvatarPose(buffer);
            var outputPose = default(HumanPose);
            reader.GetInternalHumanPose(ref outputPose);

            Assert.Equal(inputPose.muscles[0], outputPose.muscles[0], 2);
            Assert.Equal(inputPose.muscles[40], outputPose.muscles[40], 2);
        }
    }
}
