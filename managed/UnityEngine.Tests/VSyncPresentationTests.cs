using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>The window waits for the vertical sync while QualitySettings.vSyncCount is above
    /// 0 and presents unsynchronized at 0 (Unity 6000.0 QualitySettings.vSyncCount); the window
    /// is told on the first frame and whenever that changes, not every frame.</summary>
    public sealed class VSyncPresentationTests
    {
        [Fact]
        public void TheWindowIsToldWhenTheSyncChanges()
        {
            int presented = -1;
            Assert.Equal("0", PlayerLoopDriver.VSyncRequest(ref presented, 0));
            Assert.Null(PlayerLoopDriver.VSyncRequest(ref presented, 0));
            Assert.Equal("1", PlayerLoopDriver.VSyncRequest(ref presented, 2));
            // Another count above 0 keeps the sync (the frame pacing divides the refresh).
            Assert.Null(PlayerLoopDriver.VSyncRequest(ref presented, 1));
            Assert.Equal("0", PlayerLoopDriver.VSyncRequest(ref presented, 0));
            presented = -1;
            Assert.Equal("1", PlayerLoopDriver.VSyncRequest(ref presented, 1));
        }

        [Fact]
        public void WithoutVSyncTheTargetFrameRatePacesFrames()
        {
            Assert.Equal(0, PlayerLoopDriver.FramePeriod(-1, 0));
            Assert.Equal(1.0 / 30, PlayerLoopDriver.FramePeriod(30, 0), 9);
        }

        [Fact]
        public void EditorVSyncOverrideDecouplesPlayModePacingFromQualitySettings()
        {
            // Control: standalone runs (no override bit) honor QualitySettings.vSyncCount directly.
            Assert.Equal(1, PlayerLoopDriver.EffectiveVSyncCount(1, 0));
            Assert.Equal(2, PlayerLoopDriver.EffectiveVSyncCount(2, 0));
            Assert.Equal(0, PlayerLoopDriver.EffectiveVSyncCount(0, 0));

            // Game View VSync OFF overrides QualitySettings.vSyncCount = 1 -> uncapped when targetFrameRate = -1.
            int offCount = PlayerLoopDriver.EffectiveVSyncCount(1, FrameInput.EditorFlagVSyncOverride);
            Assert.Equal(0, offCount);
            Assert.Equal(0, PlayerLoopDriver.FramePeriod(-1, offCount));
            Assert.Equal(1.0 / 120, PlayerLoopDriver.FramePeriod(120, offCount), 9);

            // Game View VSync ON overrides QualitySettings.vSyncCount = 0 -> display-refresh paced.
            int onCount = PlayerLoopDriver.EffectiveVSyncCount(
                0,
                FrameInput.EditorFlagVSyncOverride | FrameInput.EditorFlagVSyncEnabled);
            Assert.Equal(1, onCount);
            Assert.True(PlayerLoopDriver.FramePeriod(-1, onCount) > 0);
        }

        [Fact]
        public void TargetFrameRateNotifiesMobileHookOnChangesWhileDesktopRemainsUncapped()
        {
            int previousTarget = Application.targetFrameRate;
            var previousHook = Application.TargetFrameRateChanged;
            var observed = new System.Collections.Generic.List<int>();
            try
            {
                Application.TargetFrameRateChanged = null;
                Application.targetFrameRate = -1;
                Assert.Equal(-1, Application.targetFrameRate);

                // Desktop FramePeriod with vSyncCount=0 and targetFrameRate=-1 stays uncapped (0).
                Assert.Equal(0, PlayerLoopDriver.FramePeriod(Application.targetFrameRate, 0));

                Application.TargetFrameRateChanged = fps => observed.Add(fps);
                // Re-setting the same value must not emit redundant native FFI notifications.
                Application.targetFrameRate = -1;
                Assert.Empty(observed);

                Application.targetFrameRate = 60;
                Application.targetFrameRate = 120;
                Application.targetFrameRate = 24;
                Application.targetFrameRate = -1;

                Assert.Equal(new[] { 60, 120, 24, -1 }, observed);
                Assert.Equal(-1, Application.targetFrameRate);
            }
            finally
            {
                Application.TargetFrameRateChanged = previousHook;
                Application.targetFrameRate = previousTarget;
            }
        }
    }
}
