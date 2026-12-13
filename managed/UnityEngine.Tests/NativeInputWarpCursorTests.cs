using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using Unbound.Runtime;
using UnityEngineInternal.Input;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>The mouse's warp command (Input System 1.19 <c>Mouse.WarpCursorPosition</c>, the
    /// 'WPMS' command with the position in player window space as its payload), next to the device
    /// command answers the Linux Editor gave in tests/projects/input/Reference.</summary>
    [Collection("Frames")]
    public unsafe class NativeInputWarpCursorTests
    {
        const int Warp = 0x57504D53; // 'WPMS'

        static string Reference([System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
            Path.Combine(Path.GetDirectoryName(source), "..", "..", "tests", "projects", "input", "Reference", "unity-6000.0.71f1.jsonl");

        /// <summary>The measured command answers of one device: the command's FourCC (the label's
        /// first four characters) and the result.</summary>
        static List<(int Code, long Result, string Label)> Answers(string device)
        {
            var answers = new List<(int, long, string)>();
            foreach (var line in File.ReadAllLines(Reference()))
            {
                if (line.Trim().Length == 0) continue;
                var r = JsonDocument.Parse(line).RootElement;
                if (!r.TryGetProperty("k", out var k) || k.GetString() != "ioctl" || r.GetProperty("device").GetString() != device) continue;
                string label = r.GetProperty("type").GetString();
                int code = (label[0] << 24) | (label[1] << 16) | (label[2] << 8) | label[3];
                answers.Add((code, r.GetProperty("result").GetInt64(), label));
            }
            return answers;
        }

        /// <summary>Runs <paramref name="body"/> with the Input System's backends on and the warps
        /// the window would get collected (answering <paramref name="accept"/>).</summary>
        static List<Vector2> WithWarps(Action body, bool accept = true)
        {
            var warps = new List<Vector2>();
            var send = NativeInput.RequestWarp;
            NativeInput.Enabled = true;
            NativeInput.RequestWarp = position => { warps.Add(position); return accept; };
            try { body(); }
            finally
            {
                NativeInput.RequestWarp = send;
                NativeInput.Enabled = false;
            }
            return warps;
        }

        static long Command(int device, int code, float x, float y, int size = 8)
        {
            var payload = stackalloc float[64];
            payload[0] = x;
            payload[1] = y;
            return NativeInputSystem.IOCTL(device, code, (IntPtr)payload, size);
        }

        [Fact]
        public void TheMouseWarpSucceedsAndHandsTheWindowItsPosition()
        {
            long result = 0;
            var warps = WithWarps(() => result = Command(NativeInput.MouseId, Warp, 123.5f, 234f));
            Assert.Equal(1, result);
            // Player window space as given: Unity's screen coordinates, from the bottom left.
            Assert.Equal(new[] { new Vector2(123.5f, 234f) }, warps);
        }

        [Fact]
        public void AWarpTheWindowRefusesFails()
        {
            long result = 0;
            var warps = WithWarps(() => result = Command(NativeInput.MouseId, Warp, 10f, 20f), accept: false);
            Assert.Equal(-1, result);
            Assert.Single(warps);
        }

        [Fact]
        public void AWarpWithoutAPositionFailsWithoutMovingTheCursor()
        {
            var results = new List<long>();
            var warps = WithWarps(() =>
            {
                results.Add(Command(NativeInput.MouseId, Warp, 10f, 20f, size: 4));
                results.Add(Command(NativeInput.MouseId, Warp, float.NaN, 20f));
                results.Add(Command(NativeInput.MouseId, Warp, 10f, float.PositiveInfinity));
                results.Add(NativeInputSystem.IOCTL(NativeInput.MouseId, Warp, IntPtr.Zero, 8));
            });
            Assert.Equal(new long[] { -1, -1, -1, -1 }, results);
            Assert.Empty(warps);
        }

        [Fact]
        public void AWarpFailsWhileTheInputSystemsBackendsAreOff()
        {
            long result = 0;
            var warps = WithWarps(() =>
            {
                NativeInput.Enabled = false;
                result = Command(NativeInput.MouseId, Warp, 10f, 20f);
            });
            Assert.Equal(-1, result);
            Assert.Empty(warps);
        }

        [Fact]
        public void TheKeyboardAnswersAsBeforeAndDoesNotWarp()
        {
            var answers = Answers("Keyboard");
            Assert.Equal(13, answers.Count);
            var buffer = new byte[300];
            var results = new List<long>();
            long warp = 0;
            var warps = WithWarps(() =>
            {
                fixed (byte* p = buffer)
                {
                    foreach (var (code, _, _) in answers)
                    {
                        Array.Clear(buffer);
                        results.Add(NativeInputSystem.IOCTL(NativeInput.KeyboardId, code, (IntPtr)p, 256));
                    }
                    // The layout name, as before.
                    Array.Clear(buffer);
                    NativeInputSystem.IOCTL(NativeInput.KeyboardId, 0x4B424C54, (IntPtr)p, 256);
                    Assert.Equal("English (US)", new string((char*)(p + 2), 0, *(ushort*)p));
                    // KYCF for Key.A (15): scan code 15, name "A".
                    Array.Clear(buffer);
                    *(int*)p = 15;
                    Assert.Equal(1, NativeInputSystem.IOCTL(NativeInput.KeyboardId, 0x4B594346, (IntPtr)p, 260));
                    Assert.Equal(15, *(int*)p);
                    Assert.Equal("A", new string((char*)(p + 6), 0, *(ushort*)(p + 4)));
                }
                warp = Command(NativeInput.KeyboardId, Warp, 10f, 20f);
            });
            for (int i = 0; i < answers.Count; i++)
                Assert.True(answers[i].Result == results[i], $"Keyboard {answers[i].Label}: the Editor answered {answers[i].Result}, Unbound {results[i]}");
            Assert.Equal(-1, warp);
            Assert.Empty(warps);
        }

        [Fact]
        public void TheMouseStillFailsEveryCommandTheEditorFailed()
        {
            var answers = Answers("Mouse");
            Assert.Equal(13, answers.Count);
            var results = new List<long>();
            // An 8-byte payload, as large as the warp's: only the command decides.
            var warps = WithWarps(() =>
            {
                foreach (var (code, _, _) in answers)
                    results.Add(Command(NativeInput.MouseId, code, 10f, 20f));
                // A device the window does not have.
                results.Add(Command(NativeInput.KeyboardId + 1, Warp, 10f, 20f));
            });
            for (int i = 0; i < answers.Count; i++)
                Assert.True(answers[i].Result == results[i], $"Mouse {answers[i].Label}: the Editor answered {answers[i].Result}, Unbound {results[i]}");
            Assert.Equal(-1, results[answers.Count]);
            Assert.Empty(warps);
        }

        static List<byte[]> TakeEvents()
        {
            var events = new List<byte[]>();
            NativeInputSystem.onUpdate = (_, ptr) =>
            {
                var buffer = (NativeInputEventBuffer*)ptr;
                byte* p = (byte*)buffer->eventBuffer;
                for (int i = 0; i < buffer->eventCount; i++)
                {
                    int size = ((NativeInputEvent*)p)->sizeInBytes;
                    var bytes = new byte[size];
                    Marshal.Copy((IntPtr)p, bytes, 0, size);
                    events.Add(bytes);
                    p += (size + 3) & ~3;
                }
                buffer->eventCount = 0;
                buffer->sizeInBytes = 0;
            };
            try { NativeInput.Update(NativeInputUpdateType.Dynamic); }
            finally { NativeInputSystem.onUpdate = null; }
            return events;
        }

        static void StepFrame(
            float unityX,
            float unityY,
            int width = 640,
            int height = 360,
            float rawX = 0f,
            float rawY = 0f,
            int rawMotion = 1,
            Vector2? hostWarpUnity = null)
        {
            var keys = new byte[64];
            fixed (byte* k = keys)
            {
                var input = new FrameInput
                {
                    Keys = k,
                    ScreenWidth = width,
                    ScreenHeight = height,
                    MouseX = unityX,
                    MouseY = height - unityY,
                    PointerKnown = 1,
                    RawMotion = rawMotion,
                    RawMotionX = rawX,
                    RawMotionY = rawY,
                    WarpApplied = hostWarpUnity.HasValue ? 1 : 0,
                    WarpX = hostWarpUnity.HasValue ? hostWarpUnity.Value.x : 0f,
                    WarpY = hostWarpUnity.HasValue ? height - hostWarpUnity.Value.y : 0f,
                };
                Screen.BeginFrame(&input);
                Input.BeginFrame(&input);
                NativeInput.BeginFrame(&input);
            }
        }

        [Theory]
        [InlineData(TestRelease.Measured)]
        [InlineData(TestRelease.Unmeasured)]
        public void HostConfirmedWarpExcludesWarpJumpPreservesPhysicalMotionAndHandlesFocusTiming(string release)
        {
            using var pinned = TestRelease.Pin(release);
            bool expectMacMeasured = OperatingSystem.IsMacOS() && release == TestRelease.Measured;
            bool expectLinuxMeasured = OperatingSystem.IsLinux() && release == TestRelease.Measured;
            Assert.Equal(expectMacMeasured, Compat.MacWarpCursorMeasured);
            Assert.Equal(expectLinuxMeasured, Compat.LinuxWarpCursorMeasured);
            var payload = NativeInput.WarpPayload(new Vector2(120f, 80f));
            Assert.Equal(expectMacMeasured, payload.Contains("\"mac_measured\":true", StringComparison.Ordinal));
            Assert.Equal(expectLinuxMeasured, payload.Contains("\"linux_measured\":true", StringComparison.Ordinal));

            bool prevDisabled = Input.s_InputManagerDisabled;
            bool prevReports = NativeInput.ReportsUnmovedPointer;
            int prevFrame = Time.s_FrameCount;
            int prevScreenWidth = Screen.width;
            int prevScreenHeight = Screen.height;
            Input.s_InputManagerDisabled = false;
            NativeInput.ReportsUnmovedPointer = false;
            Cursor.lockState = CursorLockMode.None;
            Screen.ResetRenderingResolutionForTests();
            NativeInput.ResetWindowPointer();

            try
            {
                WithWarps(() =>
                {
                    TakeEvents();
                    // Advance past frame 1 and establish initial mouse position at (100, 50).
                    Time.s_FrameCount = 1;
                    StepFrame(90f, 40f);
                    TakeEvents();

                    Time.s_FrameCount = 2;
                    StepFrame(100f, 50f);
                    TakeEvents();

                    // Warp requested from OnApplicationFocus(true) BEFORE BeginFrame of frame 3:
                    // frame 3 still runs with WarpApplied=0 (old cursor), then the host applies the
                    // warp after frame 3 and confirms WarpApplied=1 on frame 4.
                    Assert.Equal(1, Command(NativeInput.MouseId, Warp, 240f, 140f));
                    Time.s_FrameCount = 3;
                    StepFrame(100f, 50f);
                    Assert.Empty(TakeEvents());
                    Assert.Equal(new Vector2(100f, 50f), (Vector2)Input.mousePosition);
                    Assert.Equal(Vector2.zero, (Vector2)Input.mousePositionDelta);

                    // Frame 4: host confirmed warp landed at (240, 140), cursor stationary -> delta (0, 0).
                    Time.s_FrameCount = 4;
                    StepFrame(240f, 140f, hostWarpUnity: expectMacMeasured ? new Vector2(240f, 140f) : null);
                    var evIn = Assert.Single(TakeEvents());
                    Assert.Equal(new Vector2(240f, 140f), (Vector2)Input.mousePosition);
                    Assert.Equal(new Vector2(240f, 140f), new Vector2(BitConverter.ToSingle(evIn, 24), BitConverter.ToSingle(evIn, 28)));
                    var expectedDeltaIn = expectMacMeasured ? Vector2.zero : new Vector2(140f, 90f);
                    Assert.Equal(expectedDeltaIn, (Vector2)Input.mousePositionDelta);
                    Assert.Equal(expectedDeltaIn, new Vector2(BitConverter.ToSingle(evIn, 32), BitConverter.ToSingle(evIn, 36)));

                    // Unlocked warp + genuine physical mouse movement (+12, +5) arriving before next frame:
                    // the warp jump (240, 140) -> (200, 100) is excluded, while (+12, +5) is preserved in both backends.
                    Assert.Equal(1, Command(NativeInput.MouseId, Warp, 200f, 100f));
                    Time.s_FrameCount = 5;
                    StepFrame(212f, 105f, hostWarpUnity: expectMacMeasured ? new Vector2(200f, 100f) : null);
                    var evWarpPlusMove = Assert.Single(TakeEvents());
                    Assert.Equal(new Vector2(212f, 105f), (Vector2)Input.mousePosition);
                    Assert.Equal(new Vector2(212f, 105f), new Vector2(BitConverter.ToSingle(evWarpPlusMove, 24), BitConverter.ToSingle(evWarpPlusMove, 28)));
                    var expectedWarpPlusMoveDelta = expectMacMeasured ? new Vector2(12f, 5f) : new Vector2(-28f, -35f);
                    Assert.Equal(expectedWarpPlusMoveDelta, (Vector2)Input.mousePositionDelta);
                    Assert.Equal(expectedWarpPlusMoveDelta, new Vector2(BitConverter.ToSingle(evWarpPlusMove, 32), BitConverter.ToSingle(evWarpPlusMove, 36)));

                    // Subsequent non-warp move must produce a normal delta.
                    Time.s_FrameCount = 6;
                    StepFrame(222f, 120f);
                    var evMove = Assert.Single(TakeEvents());
                    Assert.Equal(new Vector2(10f, 15f), (Vector2)Input.mousePositionDelta);
                    Assert.Equal(new Vector2(10f, 15f), new Vector2(BitConverter.ToSingle(evMove, 32), BitConverter.ToSingle(evMove, 36)));

                    // Outside-window warp: (-40, 400)
                    Assert.Equal(1, Command(NativeInput.MouseId, Warp, -40f, 400f));
                    Time.s_FrameCount = 7;
                    StepFrame(-40f, 400f, hostWarpUnity: expectMacMeasured ? new Vector2(-40f, 400f) : null);
                    var evOut = Assert.Single(TakeEvents());
                    Assert.Equal(new Vector2(-40f, 400f), (Vector2)Input.mousePosition);
                    Assert.Equal(new Vector2(-40f, 400f), new Vector2(BitConverter.ToSingle(evOut, 24), BitConverter.ToSingle(evOut, 28)));
                    var expectedDeltaOut = expectMacMeasured ? Vector2.zero : new Vector2(-262f, 280f);
                    Assert.Equal(expectedDeltaOut, (Vector2)Input.mousePositionDelta);
                    Assert.Equal(expectedDeltaOut, new Vector2(BitConverter.ToSingle(evOut, 32), BitConverter.ToSingle(evOut, 36)));

                    // Same-position warp: (-40, 400) -> (-40, 400)
                    Assert.Equal(1, Command(NativeInput.MouseId, Warp, -40f, 400f));
                    Time.s_FrameCount = 8;
                    StepFrame(-40f, 400f, hostWarpUnity: expectMacMeasured ? new Vector2(-40f, 400f) : null);
                    var evSame = TakeEvents();
                    Assert.Equal(Vector2.zero, (Vector2)Input.mousePositionDelta);
                    if (expectMacMeasured)
                    {
                        var same = Assert.Single(evSame);
                        Assert.Equal(new Vector2(-40f, 400f), new Vector2(BitConverter.ToSingle(same, 24), BitConverter.ToSingle(same, 28)));
                        Assert.Equal(Vector2.zero, new Vector2(BitConverter.ToSingle(same, 32), BitConverter.ToSingle(same, 36)));
                    }
                    else
                    {
                        Assert.Empty(evSame);
                    }

                    // Locked cursor warp: (180, 90) with zero raw motion -> delta (0, 0); with raw motion -> raw motion.
                    Cursor.lockState = CursorLockMode.Locked;
                    Assert.Equal(1, Command(NativeInput.MouseId, Warp, 180f, 90f));
                    Time.s_FrameCount = 9;
                    StepFrame(180f, 90f, rawX: 0f, rawY: 0f, hostWarpUnity: expectMacMeasured ? new Vector2(180f, 90f) : null);
                    var evLocked = Assert.Single(TakeEvents());
                    Assert.Equal(new Vector2(180f, 90f), (Vector2)Input.mousePosition);
                    Assert.Equal(new Vector2(180f, 90f), new Vector2(BitConverter.ToSingle(evLocked, 24), BitConverter.ToSingle(evLocked, 28)));
                    Assert.Equal(Vector2.zero, (Vector2)Input.mousePositionDelta);
                    Assert.Equal(Vector2.zero, new Vector2(BitConverter.ToSingle(evLocked, 32), BitConverter.ToSingle(evLocked, 36)));

                    // Locked physical motion after warp produces delta while position remains at (180, 90).
                    // Generic RawMotion=1 (non-X11 / Wayland / macOS / unmeasured) keeps 1.0x in both backends.
                    Time.s_FrameCount = 10;
                    StepFrame(180f, 90f, rawX: 12f, rawY: -7f, rawMotion: 1);
                    var evLockedMotion = Assert.Single(TakeEvents());
                    Assert.Equal(new Vector2(180f, 90f), (Vector2)Input.mousePosition);
                    Assert.Equal(new Vector2(12f, 7f), (Vector2)Input.mousePositionDelta);
                    Assert.Equal(new Vector2(12f, 7f), new Vector2(BitConverter.ToSingle(evLockedMotion, 32), BitConverter.ToSingle(evLockedMotion, 36)));

                    // Measured Linux X11 locked motion (RawMotion=RawMotionLinuxX11Locked) scales legacy
                    // Input.mousePositionDelta by 0.25 on 6000.0 while Input System Mouse.delta keeps 1.0,
                    // and unmeasured release families keep 1.0 (tests/projects/inputplatform linux_warp.py).
                    Time.s_FrameCount = 11;
                    StepFrame(180f, 90f, rawX: 12f, rawY: -7f, rawMotion: FrameInput.RawMotionLinuxX11Locked);
                    var evX11LockedMotion = Assert.Single(TakeEvents());
                    Assert.Equal(new Vector2(180f, 90f), (Vector2)Input.mousePosition);
                    var expectedLegacyLockedDelta = expectLinuxMeasured ? new Vector2(3f, 1.75f) : new Vector2(12f, 7f);
                    Assert.Equal(expectedLegacyLockedDelta, (Vector2)Input.mousePositionDelta);
                    Assert.Equal(new Vector2(12f, 7f), new Vector2(BitConverter.ToSingle(evX11LockedMotion, 32), BitConverter.ToSingle(evX11LockedMotion, 36)));
                });
            }
            finally
            {
                Cursor.lockState = CursorLockMode.None;
                Time.s_FrameCount = prevFrame;
                Input.s_InputManagerDisabled = prevDisabled;
                NativeInput.ReportsUnmovedPointer = prevReports;
                NativeInput.ResetWindowPointer();
                Screen.ResetRenderingResolutionForTests();
                Screen.Update(prevScreenWidth, prevScreenHeight);
                Screen.ConsumeSizeChanged();
            }
        }
    }
}
