using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>The window waits for the vertical sync while QualitySettings.vSyncCount is above
    /// 0 and presents unsynchronized at 0 (Unity 6000.0 QualitySettings.vSyncCount); the window
    /// is told on the first frame and whenever that changes, not every frame.</summary>
    [Collection("Frames")]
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

        static int s_MockPacingCalls;
        static int s_MockVSyncCount;
        static int s_MockTargetFrameRate;

        [System.Runtime.InteropServices.UnmanagedCallersOnly]
        static void MockSetPresentationPacing(int vSyncCount, int targetFrameRate)
        {
            s_MockPacingCalls++;
            s_MockVSyncCount = vSyncCount;
            s_MockTargetFrameRate = targetFrameRate;
        }

        [Fact]
        public unsafe void SyncPacingToNativePushesOnlyOnChange()
        {
            var apiField = typeof(Native).GetField("s_Api", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var readyField = typeof(Native).GetField("s_Ready", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var prevApi = apiField.GetValue(null);
            var prevReady = readyField.GetValue(null);
            int prevVSync = QualitySettings.vSyncCount;
            int prevTarget = Application.targetFrameRate;
            try
            {
                var api = new NativeApi
                {
                    Version = NativeApi.CurrentVersion,
                    PresentationSetPacing = &MockSetPresentationPacing,
                };
                Native.Initialize(&api);
                s_MockPacingCalls = 0;
                s_MockVSyncCount = -1;
                s_MockTargetFrameRate = -99;
                PlayerLoopDriver.ResetPacingSyncCache();

                QualitySettings.vSyncCount = 1;
                Application.targetFrameRate = 60;
                PlayerLoopDriver.SyncPacingToNative();
                Assert.Equal(1, s_MockPacingCalls);
                Assert.Equal(1, s_MockVSyncCount);
                Assert.Equal(60, s_MockTargetFrameRate);

                // Unchanged steady-state frames must make zero FFI calls.
                PlayerLoopDriver.SyncPacingToNative();
                PlayerLoopDriver.SyncPacingToNative();
                Assert.Equal(1, s_MockPacingCalls);

                // Changing targetFrameRate or vSyncCount immediately pushes the new tuple.
                Application.targetFrameRate = -1;
                PlayerLoopDriver.SyncPacingToNative();
                Assert.Equal(2, s_MockPacingCalls);
                Assert.Equal(1, s_MockVSyncCount);
                Assert.Equal(-1, s_MockTargetFrameRate);

                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = 30;
                PlayerLoopDriver.SyncPacingToNative();
                Assert.Equal(3, s_MockPacingCalls);
                Assert.Equal(0, s_MockVSyncCount);
                Assert.Equal(30, s_MockTargetFrameRate);
            }
            finally
            {
                QualitySettings.vSyncCount = prevVSync;
                Application.targetFrameRate = prevTarget;
                PlayerLoopDriver.ResetPacingSyncCache();
                readyField.SetValue(null, prevReady);
                apiField.SetValue(null, prevApi);
            }
        }

        [Fact]
        public unsafe void TickWithHostOwnedPacingDoesNotSleepInsideCpuMain()
        {
            var apiField = typeof(Native).GetField("s_Api", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var readyField = typeof(Native).GetField("s_Ready", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var bootedField = typeof(PlayerLoopDriver).GetField("s_Booted", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var prevApi = apiField.GetValue(null);
            var prevReady = readyField.GetValue(null);
            var prevBooted = bootedField.GetValue(null);
            bool prevPlaying = EditorSession.IsPlaying;
            int prevVSync = QualitySettings.vSyncCount;
            int prevTarget = Application.targetFrameRate;
            try
            {
                var api = new NativeApi
                {
                    Version = NativeApi.CurrentVersion,
                    PresentationSetPacing = &MockSetPresentationPacing,
                };
                Native.Initialize(&api);
                bootedField.SetValue(null, true);
                EditorSession.IsPlaying = true;
                s_MockPacingCalls = 0;
                PlayerLoopDriver.ResetPacingSyncCache();

                // Control: targetFrameRate = 10 has a 100 ms frame period (300 ms for 3 frames if
                // managed Tick slept). When desktop host owns post-present pacing (`Paced = 0`),
                // Tick must NOT sleep inside CPU main, while still pushing (0, 10) to native so
                // the host paces after presentation.
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = 10;
                var input = new FrameInput
                {
                    RealDeltaTime = 1.0 / 60.0,
                    FixedStep = 1.0 / 60.0,
                    ScreenWidth = 320,
                    ScreenHeight = 180,
                    Paced = 0,
                    EditorFlags = FrameInput.EditorFlagVSyncOverride,
                };
                // Warm up one frame so JIT/default PlayerLoop init is excluded from the measurement.
                PlayerLoopDriver.Tick(&input);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                PlayerLoopDriver.Tick(&input);
                PlayerLoopDriver.Tick(&input);
                PlayerLoopDriver.Tick(&input);
                sw.Stop();

                Assert.True(
                    sw.Elapsed.TotalMilliseconds < 80.0,
                    $"Expected 3 host-paced Ticks (Paced=0) not to sleep 100 ms/frame inside CPU main, elapsed {sw.Elapsed.TotalMilliseconds:F2} ms");
                Assert.Equal(1, s_MockPacingCalls);
                Assert.Equal(0, s_MockVSyncCount);
                Assert.Equal(10, s_MockTargetFrameRate);
            }
            finally
            {
                EditorSession.IsPlaying = prevPlaying;
                bootedField.SetValue(null, prevBooted);
                QualitySettings.vSyncCount = prevVSync;
                Application.targetFrameRate = prevTarget;
                PlayerLoopDriver.ResetPacingSyncCache();
                readyField.SetValue(null, prevReady);
                apiField.SetValue(null, prevApi);
            }
        }
    }
}
