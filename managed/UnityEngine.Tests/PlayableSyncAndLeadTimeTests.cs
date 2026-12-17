using System;
using UnityEditor.Animations;
using UnityEngine.Animations;
using UnityEngine.Playables;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Engine")]
    public class PlayableSyncAndLeadTimeTests
    {
        sealed class TrackingBehaviour : PlayableBehaviour
        {
            public int PrepareDataCount;
            public int PrepareFrameCount;
            public double LastTime;
            public PlayState LastEffectiveState;

            public override void PrepareData(Playable playable, FrameData info)
            {
                PrepareDataCount++;
                LastTime = playable.GetTime();
                LastEffectiveState = info.effectivePlayState;
            }

            public override void PrepareFrame(Playable playable, FrameData info)
            {
                PrepareFrameCount++;
                LastTime = playable.GetTime();
                LastEffectiveState = info.effectivePlayState;
            }
        }

        [Fact]
        public void SynchronizeEvaluationCopiesUpdateModeMatchFrameRateAndAccumulator()
        {
            var master = PlayableGraph.Create("master");
            var child = PlayableGraph.Create("child");
            try
            {
                master.SetTimeUpdateMode(DirectorUpdateMode.UnscaledGameTime);
                master.EnableMatchFrameRate(FrameRate.k_30Fps);
                child.SetTimeUpdateMode(DirectorUpdateMode.Manual);
                child.DisableMatchFrameRate();

                // Advance master's internal frame accumulator by half a 30fps frame (no step yet).
                var masterData = Unbound.Runtime.Playables.PlayableGraphData.Get(master);
                double step1 = masterData.ApplyFrameRate(0.015);
                Assert.Equal(0.0, step1, 6);
                Assert.True(masterData.FrameAccumulator > 0.014);

                // Synchronize child to master: child inherits update mode, frame rate, and accumulator.
                child.SynchronizeEvaluation(master);
                Assert.Equal(DirectorUpdateMode.UnscaledGameTime, child.GetTimeUpdateMode());
                Assert.True(child.IsMatchFrameRateEnabled());
                Assert.Equal(FrameRate.k_30Fps, child.GetFrameRate());

                var childData = Unbound.Runtime.Playables.PlayableGraphData.Get(child);
                // Because child synced the accumulator (0.015s), adding 0.020s crosses 1/30s (0.0333s).
                double syncedStep = childData.ApplyFrameRate(0.020);
                Assert.InRange(syncedStep, 0.033, 0.034);

                // Control: disabling MatchFrameRate on master and re-syncing clears it on child too.
                master.DisableMatchFrameRate();
                child.SynchronizeEvaluation(master);
                Assert.False(child.IsMatchFrameRateEnabled());
            }
            finally
            {
                child.Destroy();
                master.Destroy();
            }
        }

        [Fact]
        public void LeadTimeClampsNegativeAndPreparesPausedPlayableInsideLeadWindow()
        {
            var graph = PlayableGraph.Create("leadtime");
            try
            {
                var p = ScriptPlayable<TrackingBehaviour>.Create(graph);
                var behaviour = p.GetBehaviour();
                var output = ScriptPlayableOutput.Create(graph, "out");
                output.SetSourcePlayable(p);

                // Negative lead time clamps to 0.
                p.SetLeadTime(-0.5f);
                Assert.Equal(0f, p.GetLeadTime());

                // Paused playable at t = -0.3s with leadTime = 0: neither PrepareData nor PrepareFrame fires (control).
                p.Pause();
                p.SetTime(-0.3);
                graph.Evaluate(0.016f);
                Assert.Equal(0, behaviour.PrepareDataCount);
                Assert.Equal(0, behaviour.PrepareFrameCount);

                // Set leadTime = 0.5s: now t = -0.3 is within [-leadTime, 0], so PrepareData fires (NOT PrepareFrame).
                p.SetLeadTime(0.5f);
                Assert.Equal(0.5f, p.GetLeadTime());
                graph.Evaluate(0.016f);
                Assert.Equal(1, behaviour.PrepareDataCount);
                Assert.Equal(0, behaviour.PrepareFrameCount);
                Assert.Equal(PlayState.Paused, behaviour.LastEffectiveState);

                // Outside lead window (t = -1.0 < -0.5): neither fires.
                p.SetTime(-1.0);
                graph.Evaluate(0.016f);
                Assert.Equal(1, behaviour.PrepareDataCount);
                Assert.Equal(0, behaviour.PrepareFrameCount);

                // Control: a paused AnimatorControllerPlayable inside its LeadTime window does NOT step state time.
                var go = new GameObject("LeadCtrl");
                var animator = go.AddComponent<Animator>();
                var clip = new AnimationClip { name = "LeadClip" };
                clip.SetCurve("", typeof(Transform), "localPosition.x", AnimationCurve.Linear(0f, 0f, 1f, 5f));
                var ctrl = new AnimatorController();
                ctrl.AddLayer("Base");
                ctrl.layers[0].stateMachine.AddState("Run").motion = clip;
                try
                {
                    var ctrlPlayable = AnimatorControllerPlayable.Create(graph, ctrl);
                    var animOutput = AnimationPlayableOutput.Create(graph, "Anim", animator);
                    animOutput.SetSourcePlayable(ctrlPlayable);
                    ctrlPlayable.Pause();
                    ctrlPlayable.SetTime(-0.2);
                    ctrlPlayable.SetLeadTime(0.5f);
                    graph.Evaluate(0.25f);
                    Assert.Equal(0f, ctrlPlayable.GetCurrentAnimatorStateInfo(0).normalizedTime, 3);
                }
                finally
                {
                    Object.DestroyImmediate(ctrl);
                    Object.DestroyImmediate(clip);
                    Object.DestroyImmediate(go);
                }
            }
            finally
            {
                graph.Destroy();
            }
        }
    }
}
