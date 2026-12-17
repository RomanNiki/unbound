using System;
using System.Collections.Generic;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Animation")]
    public class PlayableHumanIKAndRootMotionTests : IDisposable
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

        sealed class IKRecorder : MonoBehaviour
        {
            internal readonly List<int> Layers = new List<int>();
            void OnAnimatorIK(int layerIndex) => Layers.Add(layerIndex);
        }

        struct ReadVelocityJob : IAnimationJob
        {
            internal static Vector3 LastVelocity;
            internal static Vector3 LastAngularVelocity;

            public void ProcessRootMotion(AnimationStream stream)
            {
                LastVelocity = stream.velocity;
                LastAngularVelocity = stream.angularVelocity;
            }

            public void ProcessAnimation(AnimationStream stream) { }
        }

        AnimationClip MakeHumanoidMoveClip(string name, float moveX)
        {
            var clip = Track(new AnimationClip { name = name });
            clip.SetCurve("", typeof(Animator), "RootT.x", AnimationCurve.Linear(0f, 0f, 1f, moveX));
            clip.SetCurve("", typeof(Animator), "RootT.y", AnimationCurve.Linear(0f, 0.9f, 1f, 0.9f));
            clip.SetCurve("", typeof(Animator), "RootT.z", AnimationCurve.Linear(0f, 0f, 1f, 0f));
            clip.SetCurve("", typeof(Animator), "RootQ.w", AnimationCurve.Linear(0f, 1f, 1f, 1f));
            return clip;
        }

        [Fact]
        public void AnimatorControllerPlayableDispatchesOnAnimatorIKForUpperLayers()
        {
            var root = Track(AnimationHumanStreamTests.Humanoid(out var animator));
            var recorder = root.AddComponent<IKRecorder>();
            var clip = MakeHumanoidMoveClip("Idle", 0f);

            var ctrl = Track(new AnimatorController());
            ctrl.AddLayer("Base");
            ctrl.AddLayer("UpperAim");
            ctrl.AddLayer("NoIKLayer");
            var layers = ctrl.layers;
            layers[0].iKPass = false;
            layers[1].iKPass = true;
            layers[1].defaultWeight = 1f;
            layers[2].iKPass = false;
            layers[2].defaultWeight = 1f;
            ctrl.layers = layers;
            layers[0].stateMachine.AddState("BaseIdle").motion = clip;
            layers[1].stateMachine.AddState("Aim").motion = clip;
            layers[2].stateMachine.AddState("Overlay").motion = clip;

            var graph = PlayableGraph.Create("upper-ik-pass");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            try
            {
                var ctrlPlayable = AnimatorControllerPlayable.Create(graph, ctrl);
                var output = AnimationPlayableOutput.Create(graph, "Anim", animator);
                output.SetSourcePlayable(ctrlPlayable);
                graph.Evaluate(0f);

                // Control: layer 0 and layer 2 have iKPass=false; only layer 1 should fire OnAnimatorIK(1).
                Assert.Single(recorder.Layers);
                Assert.Equal(1, recorder.Layers[0]);

                // Enable base layer IKPass too: both layer 0 and layer 1 fire in ascending order.
                recorder.Layers.Clear();
                var layers2 = ctrl.layers;
                layers2[0].iKPass = true;
                ctrl.layers = layers2;
                var ctrlPlayable2 = AnimatorControllerPlayable.Create(graph, ctrl);
                output.SetSourcePlayable(ctrlPlayable2);
                graph.Evaluate(0.1f);

                Assert.Equal(new[] { 0, 1 }, recorder.Layers);
            }
            finally
            {
                graph.Destroy();
            }
        }

        [Fact]
        public void AnimationJobAboveHumanoidControllerPlayableReadsRootMotionVelocity()
        {
            var root = Track(AnimationHumanStreamTests.Humanoid(out var animator));
            animator.applyRootMotion = true;
            var clip = MakeHumanoidMoveClip("WalkX", 4f); // +4 units/sec in clip units

            var ctrl = Track(new AnimatorController());
            ctrl.AddLayer("Base");
            ctrl.layers[0].stateMachine.AddState("Walk").motion = clip;

            var graph = PlayableGraph.Create("human-ctrl-job-vel");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            try
            {
                var ctrlPlayable = AnimatorControllerPlayable.Create(graph, ctrl);
                var job = AnimationScriptPlayable.Create(graph, new ReadVelocityJob(), 1);
                job.ConnectInput(0, ctrlPlayable, 0, 1f);
                var output = AnimationPlayableOutput.Create(graph, "Anim", animator);
                output.SetSourcePlayable(job);

                ReadVelocityJob.LastVelocity = Vector3.zero;
                graph.Evaluate(0f);
                graph.Evaluate(0.25f);

                // Velocity from humanoid AnimatorControllerPlayable is non-zero (~4 along X) and root moved.
                Assert.True(ReadVelocityJob.LastVelocity.x > 3.0f,
                    $"Expected humanoid controller job velocity.x > 3, got {ReadVelocityJob.LastVelocity}");
                Assert.True(root.transform.position.x > 0.5f,
                    $"Expected root to move along X, got {root.transform.position}");
            }
            finally
            {
                graph.Destroy();
            }
        }

        [Fact]
        public void AnimatorControllerPlayableBlendsHumanAndGenericStatesRootMotion()
        {
            var root = Track(AnimationHumanStreamTests.Humanoid(out var animator));
            animator.applyRootMotion = true;

            var humanClip = MakeHumanoidMoveClip("HumanMove", 4f);
            var genericClip = Track(new AnimationClip { name = "GenericMove" });
            genericClip.SetCurve("", typeof(Transform), "localPosition.z", AnimationCurve.Linear(0f, 0f, 1f, 4f));

            var ctrl = Track(new AnimatorController());
            ctrl.AddLayer("Base");
            var sm = ctrl.layers[0].stateMachine;
            var sHuman = sm.AddState("Human");
            var sGeneric = sm.AddState("Generic");
            sHuman.motion = humanClip;
            sGeneric.motion = genericClip;

            var graph = PlayableGraph.Create("human-generic-ctrl");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            try
            {
                var ctrlPlayable = AnimatorControllerPlayable.Create(graph, ctrl);
                var output = AnimationPlayableOutput.Create(graph, "Anim", animator);
                output.SetSourcePlayable(ctrlPlayable);

                graph.Evaluate(0f);
                graph.Evaluate(0.25f);
                float xAfterHuman = root.transform.position.x;
                Assert.True(xAfterHuman > 0.5f, $"Expected humanoid state root motion along X, got {root.transform.position}");

                // Switch to generic state on the same controller playable: root should move along Z.
                ctrlPlayable.Play("Generic", 0, 0f);
                graph.Evaluate(0f);
                float zBeforeGeneric = root.transform.position.z;
                graph.Evaluate(0.25f);
                float zAfterGeneric = root.transform.position.z;
                Assert.True(zAfterGeneric - zBeforeGeneric > 0.5f,
                    $"Expected generic state under humanoid AnimatorControllerPlayable to move along Z, delta={zAfterGeneric - zBeforeGeneric}");
            }
            finally
            {
                graph.Destroy();
            }
        }

        [Fact]
        public void GenericStateUnderScaledHumanoidControllerPlayableMatchesDirectHumanScale()
        {
            GameObject MakeTallHumanoid(out Animator anim, float boneScale)
            {
                var r = Track(AnimationHumanStreamTests.Humanoid(out anim));
                var src = anim.avatar;
                var desc = src.humanDescription;
                var skel = desc.skeleton;
                for (int i = 1; i < skel.Length; i++)
                    skel[i].position *= boneScale;
                desc.skeleton = skel;
                // Scale the live hierarchy transforms to match the scaled skeleton T-pose.
                foreach (var tf in r.GetComponentsInChildren<Transform>())
                    if (tf != r.transform) tf.localPosition *= boneScale;
                var tallAvatar = Track(AvatarBuilder.BuildHumanAvatar(r, desc));
                anim.avatar = tallAvatar;
                return r;
            }

            // Compare a tall humanoid (humanScale ~= 2.1) running a generic root-motion clip directly on
            // Animator.runtimeAnimatorController vs inside AnimatorControllerPlayable.
            var genericClip = Track(new AnimationClip { name = "GenericScaled" });
            genericClip.SetCurve("", typeof(Transform), "localPosition.z", AnimationCurve.Linear(0f, 0f, 1f, 4f));

            var ctrl = Track(new AnimatorController());
            ctrl.AddLayer("Base");
            ctrl.layers[0].stateMachine.AddState("Generic").motion = genericClip;

            // Direct Animator control.
            var directRoot = MakeTallHumanoid(out var directAnim, 2f);
            directAnim.applyRootMotion = true;
            directAnim.runtimeAnimatorController = ctrl;
            directAnim.Update(0f);
            directAnim.Update(0.25f);
            float directZ = directRoot.transform.position.z;

            // PlayableGraph AnimatorControllerPlayable.
            var graphRoot = MakeTallHumanoid(out var graphAnim, 2f);
            graphAnim.applyRootMotion = true;
            var graph = PlayableGraph.Create("scaled-generic-ctrl");
            graph.SetTimeUpdateMode(DirectorUpdateMode.Manual);
            try
            {
                var ctrlPlayable = AnimatorControllerPlayable.Create(graph, ctrl);
                var output = AnimationPlayableOutput.Create(graph, "Anim", graphAnim);
                output.SetSourcePlayable(ctrlPlayable);
                graph.Evaluate(0f);
                graph.Evaluate(0.25f);
                float graphZ = graphRoot.transform.position.z;

                Assert.True(graphAnim.humanScale > 1.8f, $"Expected scaled humanScale > 1.8, got {graphAnim.humanScale}");
                Assert.Equal(directZ, graphZ, 3);
            }
            finally
            {
                graph.Destroy();
            }
        }
    }
}
