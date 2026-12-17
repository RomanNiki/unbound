using System;
using UnityEngine.Playables;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Engine")]
    public class PlayableSyncAndLeadTimeTests
    {
        sealed class TrackingBehaviour : PlayableBehaviour
        {
            public int PrepareCount;
            public double LastTime;
            public PlayState LastEffectiveState;

            public override void PrepareFrame(Playable playable, FrameData info)
            {
                PrepareCount++;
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

                // Paused playable at t = -0.3s with leadTime = 0: does NOT get PrepareFrame (control).
                p.Pause();
                p.SetTime(-0.3);
                graph.Evaluate(0.016f);
                Assert.Equal(0, behaviour.PrepareCount);

                // Set leadTime = 0.5s: now t = -0.3 is within [-leadTime, 0], so PrepareFrame fires.
                p.SetLeadTime(0.5f);
                Assert.Equal(0.5f, p.GetLeadTime());
                graph.Evaluate(0.016f);
                Assert.Equal(1, behaviour.PrepareCount);
                Assert.Equal(PlayState.Paused, behaviour.LastEffectiveState);

                // Outside lead window (t = -1.0 < -0.5): does NOT fire PrepareFrame.
                p.SetTime(-1.0);
                graph.Evaluate(0.016f);
                Assert.Equal(1, behaviour.PrepareCount);
            }
            finally
            {
                graph.Destroy();
            }
        }
    }
}
