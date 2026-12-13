using System;
using Unbound.Runtime;
using UnityEngine;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public class MobileUxParityTests
    {
        [Fact]
        public void MobileTouchTracker_LifecycleTransitionsAndFastSingleFrameTap()
        {
            var tracker = new MobileTouchTracker();
            Span<Touch> buf = stackalloc Touch[MobileTouchTracker.MaxTouches];

            // Frame 1: Began
            tracker.BeginFrame(1f / 60f);
            tracker.PushEvent(0, TouchPhase.Began, new Vector2(100f, 200f), multiTouchEnabled: true);
            int n = tracker.CopyTo(buf, multiTouchEnabled: true);
            Assert.Equal(1, n);
            Assert.Equal(TouchPhase.Began, buf[0].phase);
            Assert.Equal(new Vector2(100f, 200f), buf[0].position);
            Assert.Equal(new Vector2(100f, 200f), buf[0].rawPosition);
            Assert.Equal(Vector2.zero, buf[0].deltaPosition);
            Assert.Equal(1, buf[0].tapCount);

            // Frame 2: No new event -> transitions cleanly to Stationary with zero delta
            tracker.BeginFrame(1f / 60f);
            n = tracker.CopyTo(buf, multiTouchEnabled: true);
            Assert.Equal(1, n);
            Assert.Equal(TouchPhase.Stationary, buf[0].phase);
            Assert.Equal(Vector2.zero, buf[0].deltaPosition);
            Assert.Equal(new Vector2(100f, 200f), buf[0].rawPosition);

            // Frame 3: Two coalesced Moved events in one frame -> exact summed deltaPosition, rawPosition unchanged
            tracker.BeginFrame(0.02f);
            tracker.PushEvent(0, TouchPhase.Moved, new Vector2(110f, 205f), multiTouchEnabled: true);
            tracker.PushEvent(0, TouchPhase.Moved, new Vector2(125f, 220f), multiTouchEnabled: true);
            n = tracker.CopyTo(buf, multiTouchEnabled: true);
            Assert.Equal(1, n);
            Assert.Equal(TouchPhase.Moved, buf[0].phase);
            Assert.Equal(new Vector2(125f, 220f), buf[0].position);
            Assert.Equal(new Vector2(100f, 200f), buf[0].rawPosition);
            Assert.Equal(new Vector2(25f, 20f), buf[0].deltaPosition);
            Assert.Equal(0.02f, buf[0].deltaTime, 4);

            // Frame 4: Ended
            tracker.BeginFrame(1f / 60f);
            tracker.PushEvent(0, TouchPhase.Ended, new Vector2(130f, 225f), multiTouchEnabled: true);
            n = tracker.CopyTo(buf, multiTouchEnabled: true);
            Assert.Equal(1, n);
            Assert.Equal(TouchPhase.Ended, buf[0].phase);
            Assert.Equal(new Vector2(5f, 5f), buf[0].deltaPosition);

            // Frame 5: Ended touch is removed
            tracker.BeginFrame(1f / 60f);
            Assert.Equal(0, tracker.CopyTo(buf, multiTouchEnabled: true));

            // Fast single-frame tap (Began + Ended in the same frame) -> Began on frame N, Ended on frame N+1
            tracker.BeginFrame(1f / 60f);
            tracker.PushEvent(5, TouchPhase.Began, new Vector2(400f, 500f), multiTouchEnabled: true);
            tracker.PushEvent(5, TouchPhase.Ended, new Vector2(402f, 501f), multiTouchEnabled: true);
            n = tracker.CopyTo(buf, multiTouchEnabled: true);
            Assert.Equal(1, n);
            Assert.Equal(5, buf[0].fingerId);
            Assert.Equal(TouchPhase.Began, buf[0].phase);

            tracker.BeginFrame(1f / 60f);
            n = tracker.CopyTo(buf, multiTouchEnabled: true);
            Assert.Equal(1, n);
            Assert.Equal(5, buf[0].fingerId);
            Assert.Equal(TouchPhase.Ended, buf[0].phase);
            Assert.Equal(new Vector2(402f, 501f), buf[0].position);
            Assert.Equal(new Vector2(400f, 500f), buf[0].rawPosition);
            Assert.Equal(new Vector2(2f, 1f), buf[0].deltaPosition);

            tracker.BeginFrame(1f / 60f);
            Assert.Equal(0, tracker.CopyTo(buf, multiTouchEnabled: true));
        }

        [Fact]
        public void MobileTouchTracker_SimultaneousMultiTouchAndUnmovedFingerStaysStationary()
        {
            var tracker = new MobileTouchTracker();
            Span<Touch> buf = stackalloc Touch[MobileTouchTracker.MaxTouches];

            // Frame 1: Finger 0 and Finger 1 both down
            tracker.BeginFrame(1f / 60f);
            tracker.PushEvent(0, TouchPhase.Began, new Vector2(100f, 100f), multiTouchEnabled: true);
            tracker.PushEvent(1, TouchPhase.Began, new Vector2(500f, 600f), multiTouchEnabled: true);
            int n = tracker.CopyTo(buf, multiTouchEnabled: true);
            Assert.Equal(2, n);
            Assert.Equal(0, buf[0].fingerId);
            Assert.Equal(1, buf[1].fingerId);

            // Frame 2: Android ACTION_MOVE delivers both fingers, but Finger 0 did not move -> Stationary!
            tracker.BeginFrame(1f / 60f);
            tracker.PushEvent(0, TouchPhase.Moved, new Vector2(100f, 100f), multiTouchEnabled: true);
            tracker.PushEvent(1, TouchPhase.Moved, new Vector2(530f, 640f), multiTouchEnabled: true);
            n = tracker.CopyTo(buf, multiTouchEnabled: true);
            Assert.Equal(2, n);
            Assert.Equal(TouchPhase.Stationary, buf[0].phase);
            Assert.Equal(Vector2.zero, buf[0].deltaPosition);
            Assert.Equal(TouchPhase.Moved, buf[1].phase);
            Assert.Equal(new Vector2(30f, 40f), buf[1].deltaPosition);

            // Frame 3: Finger 0 ends while Finger 1 stays held -> Mouse0 must stay pressed under simulateMouseWithTouches
            bool prevSim = Input.simulateMouseWithTouches;
            bool prevMulti = Input.multiTouchEnabled;
            try
            {
                Input.simulateMouseWithTouches = true;
                Input.multiTouchEnabled = true;

                // Prime Mouse0 down from frame 2 touches
                Input.SetIosTouches(buf.Slice(0, n));
                Assert.True(Input.GetMouseButton(0));

                tracker.BeginFrame(1f / 60f);
                tracker.PushEvent(0, TouchPhase.Ended, new Vector2(100f, 100f), multiTouchEnabled: true);
                n = tracker.CopyTo(buf, multiTouchEnabled: true);
                Assert.Equal(2, n);
                Assert.Equal(TouchPhase.Ended, buf[0].phase);
                Assert.Equal(TouchPhase.Stationary, buf[1].phase);

                Input.SetIosTouches(buf.Slice(0, n));
                Assert.Equal(2, Input.touchCount);
                Assert.True(Input.GetMouseButton(0));
                Assert.False(Input.GetMouseButtonUp(0));

                // Frame 4: Finger 1 ends -> now Mouse0 lifts
                tracker.BeginFrame(1f / 60f);
                tracker.PushEvent(1, TouchPhase.Ended, new Vector2(530f, 640f), multiTouchEnabled: true);
                n = tracker.CopyTo(buf, multiTouchEnabled: true);
                Assert.Equal(1, n);
                Input.SetIosTouches(buf.Slice(0, n));
                Assert.False(Input.GetMouseButton(0));
                Assert.True(Input.GetMouseButtonUp(0));
            }
            finally
            {
                Input.SetIosTouches(ReadOnlySpan<Touch>.Empty);
                Input.simulateMouseWithTouches = prevSim;
                Input.multiTouchEnabled = prevMulti;
            }
        }

        [Fact]
        public void MobileTouchTracker_TapCountIncrementsAndResetsOnDelayOrDistanceControl()
        {
            var tracker = new MobileTouchTracker();
            Span<Touch> buf = stackalloc Touch[MobileTouchTracker.MaxTouches];

            // Tap 1
            tracker.BeginFrame(0.05f);
            tracker.PushEvent(0, TouchPhase.Began, new Vector2(250f, 350f), multiTouchEnabled: true);
            tracker.CopyTo(buf, true);
            Assert.Equal(1, buf[0].tapCount);

            tracker.BeginFrame(0.05f);
            tracker.PushEvent(0, TouchPhase.Ended, new Vector2(250f, 350f), multiTouchEnabled: true);
            tracker.CopyTo(buf, true);
            Assert.Equal(1, buf[0].tapCount);

            // Quick Tap 2 nearby (dt=0.10s -> within multi-tap window) -> tapCount == 2
            tracker.BeginFrame(0.10f);
            tracker.PushEvent(0, TouchPhase.Began, new Vector2(255f, 354f), multiTouchEnabled: true);
            tracker.CopyTo(buf, true);
            Assert.Equal(2, buf[0].tapCount);

            tracker.BeginFrame(0.05f);
            tracker.PushEvent(0, TouchPhase.Ended, new Vector2(255f, 354f), multiTouchEnabled: true);

            // Control 1: Tap after window expires (>0.35s) -> resets to 1
            tracker.BeginFrame(0.60f);
            tracker.PushEvent(0, TouchPhase.Began, new Vector2(255f, 354f), multiTouchEnabled: true);
            tracker.CopyTo(buf, true);
            Assert.Equal(1, buf[0].tapCount);

            tracker.BeginFrame(0.05f);
            tracker.PushEvent(0, TouchPhase.Ended, new Vector2(255f, 354f), multiTouchEnabled: true);

            // Control 2: Quick tap far away -> resets to 1
            tracker.BeginFrame(0.05f);
            tracker.PushEvent(0, TouchPhase.Began, new Vector2(900f, 900f), multiTouchEnabled: true);
            tracker.CopyTo(buf, true);
            Assert.Equal(1, buf[0].tapCount);
        }

        [Fact]
        public void MobileTouchTracker_MultiTouchDisabledControlIgnoresAdditionalFingers()
        {
            var tracker = new MobileTouchTracker();
            Span<Touch> buf = stackalloc Touch[MobileTouchTracker.MaxTouches];

            tracker.BeginFrame(1f / 60f);
            tracker.PushEvent(0, TouchPhase.Began, new Vector2(100f, 100f), multiTouchEnabled: false);
            tracker.PushEvent(1, TouchPhase.Began, new Vector2(300f, 300f), multiTouchEnabled: false);
            int n = tracker.CopyTo(buf, multiTouchEnabled: false);
            Assert.Equal(1, n);
            Assert.Equal(0, buf[0].fingerId);

            // Input.SetIosTouches also enforces Input.multiTouchEnabled == false
            bool prevMulti = Input.multiTouchEnabled;
            try
            {
                Input.multiTouchEnabled = false;
                var two = new[]
                {
                    new Touch { fingerId = 0, position = new Vector2(10f, 20f), phase = TouchPhase.Began },
                    new Touch { fingerId = 1, position = new Vector2(30f, 40f), phase = TouchPhase.Began },
                };
                Input.SetIosTouches(two);
                Assert.Equal(1, Input.touchCount);
                Assert.Equal(0, Input.GetTouch(0).fingerId);

                Input.SetIosTouches(ReadOnlySpan<Touch>.Empty);
                Assert.Same(Array.Empty<Touch>(), Input.touches);
            }
            finally
            {
                Input.SetIosTouches(ReadOnlySpan<Touch>.Empty);
                Input.multiTouchEnabled = prevMulti;
            }
        }

        [Fact]
        public void Screen_MobileDisplayMetricsExposeSafeAreaCutoutsDpiOrientationWithZeroAllocCaching()
        {
            bool prevAndroid = ProjectInfo.IsAndroidPlayer;
            int prevW = Screen.width;
            int prevH = Screen.height;
            try
            {
                ProjectInfo.IsAndroidPlayer = true;
                var cutout = new Rect(490f, 2282f, 100f, 118f);
                var safe = new Rect(0f, 63f, 1080f, 2219f);
                Span<Rect> cutouts = stackalloc Rect[1] { cutout };

                Screen.SetMobileDisplayMetrics(1080, 2400, 420f, safe, cutouts, ScreenOrientation.Portrait);
                Assert.Equal(1080, Screen.width);
                Assert.Equal(2400, Screen.height);
                Assert.Equal(420f, Screen.dpi);
                Assert.Equal(safe, Screen.safeArea);
                Assert.Equal(safe, UnityEngine.Device.Screen.safeArea);
                Assert.Equal(ScreenOrientation.Portrait, Screen.orientation);
                var firstCutouts = Screen.cutouts;
                Assert.Single(firstCutouts);
                Assert.Equal(cutout, firstCutouts[0]);
                Assert.Same(firstCutouts, Screen.cutouts);
                Assert.Same(firstCutouts, UnityEngine.Device.Screen.cutouts);

                // Calling again with identical cutouts reuses the exact cached array (zero allocation).
                Screen.SetMobileDisplayMetrics(1080, 2400, 420f, safe, cutouts, ScreenOrientation.Portrait);
                Assert.Same(firstCutouts, Screen.cutouts);

                // Android runtime allows Screen.orientation setter.
                Screen.orientation = ScreenOrientation.LandscapeLeft;
                Assert.Equal(ScreenOrientation.LandscapeLeft, Screen.orientation);

                // Control: empty cutouts returns Array.Empty<Rect>() with zero allocation.
                Screen.SetMobileDisplayMetrics(1920, 1080, 326f, new Rect(0f, 0f, 1920f, 1080f), ReadOnlySpan<Rect>.Empty, ScreenOrientation.LandscapeLeft);
                Assert.Same(Array.Empty<Rect>(), Screen.cutouts);
            }
            finally
            {
                Screen.ResetMobileDisplayMetricsForTests();
                Screen.Update(prevW, prevH);
                Screen.ConsumeSizeChanged();
                ProjectInfo.IsAndroidPlayer = prevAndroid;
            }
        }

        [Fact]
        public void HandheldVibrate_InvokesMobileOverrideAndPreservesEditorControl()
        {
            var prev = Handheld.VibrateOverride;
            try
            {
                int calls = 0;
                Handheld.VibrateOverride = () => calls++;
                Handheld.Vibrate();
                Assert.Equal(1, calls);

                // Control: clearing override falls back to desktop Editor behavior without invoking mobile callback.
                Handheld.VibrateOverride = null;
                Handheld.Vibrate();
                Assert.Equal(1, calls);
            }
            finally
            {
                Handheld.VibrateOverride = prev;
            }
        }

        [Fact]
        public void Input_SetIosTouchesResetsAnyKeyDownAfterBeganFrame()
        {
            bool prevSim = Input.simulateMouseWithTouches;
            bool prevMulti = Input.multiTouchEnabled;
            try
            {
                Input.simulateMouseWithTouches = true;
                Input.multiTouchEnabled = true;
                Input.SetIosTouches(ReadOnlySpan<Touch>.Empty);
                Assert.False(Input.anyKeyDown);

                Input.SetIosTouches(new[]
                {
                    new Touch { fingerId = 0, position = new Vector2(120f, 240f), phase = TouchPhase.Began },
                });
                Assert.True(Input.anyKeyDown);
                Assert.True(Input.GetMouseButtonDown(0));

                // Subsequent Stationary, Ended, and empty frames must clear Input.anyKeyDown.
                Input.SetIosTouches(new[]
                {
                    new Touch { fingerId = 0, position = new Vector2(120f, 240f), phase = TouchPhase.Stationary },
                });
                Assert.False(Input.anyKeyDown);
                Assert.True(Input.GetMouseButton(0));

                Input.SetIosTouches(new[]
                {
                    new Touch { fingerId = 0, position = new Vector2(120f, 240f), phase = TouchPhase.Ended },
                });
                Assert.False(Input.anyKeyDown);
                Assert.True(Input.GetMouseButtonUp(0));

                Input.SetIosTouches(ReadOnlySpan<Touch>.Empty);
                Assert.False(Input.anyKeyDown);
            }
            finally
            {
                Input.SetIosTouches(ReadOnlySpan<Touch>.Empty);
                Input.simulateMouseWithTouches = prevSim;
                Input.multiTouchEnabled = prevMulti;
            }
        }

        [Fact]
        public void Input_SetIosTouchesMultiTouchDisabledLocksPrimaryFingerAcrossReorderedSnapshots()
        {
            bool prevMulti = Input.multiTouchEnabled;
            try
            {
                Input.multiTouchEnabled = false;
                Input.SetIosTouches(ReadOnlySpan<Touch>.Empty);

                Input.SetIosTouches(new[]
                {
                    new Touch { fingerId = 0, position = new Vector2(100f, 100f), phase = TouchPhase.Began },
                });
                Assert.Equal(1, Input.touchCount);
                Assert.Equal(0, Input.GetTouch(0).fingerId);

                // Even if Finger 1 arrives ahead of Finger 0, primary Finger 0 must remain locked.
                Input.SetIosTouches(new[]
                {
                    new Touch { fingerId = 1, position = new Vector2(500f, 500f), phase = TouchPhase.Began },
                    new Touch { fingerId = 0, position = new Vector2(115f, 110f), phase = TouchPhase.Moved },
                });
                Assert.Equal(1, Input.touchCount);
                Assert.Equal(0, Input.GetTouch(0).fingerId);
                Assert.Equal(TouchPhase.Moved, Input.GetTouch(0).phase);

                // Finger 0 ends while Finger 1 stays down: deliver Finger 0 Ended only.
                Input.SetIosTouches(new[]
                {
                    new Touch { fingerId = 1, position = new Vector2(500f, 500f), phase = TouchPhase.Stationary },
                    new Touch { fingerId = 0, position = new Vector2(115f, 110f), phase = TouchPhase.Ended },
                });
                Assert.Equal(1, Input.touchCount);
                Assert.Equal(0, Input.GetTouch(0).fingerId);
                Assert.Equal(TouchPhase.Ended, Input.GetTouch(0).phase);

                // Next frame: ignored Finger 1 (without Began) must not materialize as Stationary.
                Input.SetIosTouches(new[]
                {
                    new Touch { fingerId = 1, position = new Vector2(500f, 500f), phase = TouchPhase.Stationary },
                });
                Assert.Equal(0, Input.touchCount);

                // A fresh touch with Began is accepted cleanly.
                Input.SetIosTouches(new[]
                {
                    new Touch { fingerId = 2, position = new Vector2(200f, 200f), phase = TouchPhase.Began },
                });
                Assert.Equal(1, Input.touchCount);
                Assert.Equal(2, Input.GetTouch(0).fingerId);
                Assert.Equal(TouchPhase.Began, Input.GetTouch(0).phase);
            }
            finally
            {
                Input.SetIosTouches(ReadOnlySpan<Touch>.Empty);
                Input.multiTouchEnabled = prevMulti;
            }
        }

        [Fact]
        public void MobileTouchTracker_MultiTouchDisabledSameFrameEndAndSecondFingerBeganDoesNotLeakStationary()
        {
            var tracker = new MobileTouchTracker();
            Span<Touch> buf = stackalloc Touch[MobileTouchTracker.MaxTouches];

            // Frame 1: Finger 0 begins.
            tracker.BeginFrame(1f / 60f);
            tracker.PushEvent(0, TouchPhase.Began, new Vector2(100f, 100f), multiTouchEnabled: false);
            Assert.Equal(1, tracker.CopyTo(buf, multiTouchEnabled: false));
            Assert.Equal(TouchPhase.Began, buf[0].phase);

            // Frame 2: Finger 0 ends AND Finger 1 begins on the same frame.
            tracker.BeginFrame(1f / 60f);
            tracker.PushEvent(0, TouchPhase.Ended, new Vector2(100f, 100f), multiTouchEnabled: false);
            tracker.PushEvent(1, TouchPhase.Began, new Vector2(400f, 400f), multiTouchEnabled: false);
            int n2 = tracker.CopyTo(buf, multiTouchEnabled: false);
            Assert.Equal(1, n2);
            Assert.Equal(0, buf[0].fingerId);
            Assert.Equal(TouchPhase.Ended, buf[0].phase);

            // Frame 3: Finger 0 is cleared and Finger 1 must NOT appear as an orphaned Stationary touch.
            tracker.BeginFrame(1f / 60f);
            Assert.Equal(0, tracker.CopyTo(buf, multiTouchEnabled: false));
        }

        [Fact]
        public void Screen_CutoutsCacheFiltersNonFiniteRectsWithoutPerFrameAllocation()
        {
            int prevW = Screen.width;
            int prevH = Screen.height;
            try
            {
                var valid = new Rect(0f, 2379f, 1179f, 177f);
                var nanRect = new Rect(float.NaN, 0f, 100f, 100f);
                var emptyRect = new Rect(0f, 0f, 0f, 100f);
                Span<Rect> mixed = stackalloc Rect[3] { nanRect, valid, emptyRect };

                Screen.SetMobileDisplayMetrics(1179, 2556, 460f, new Rect(0f, 102f, 1179f, 2277f), mixed, ScreenOrientation.Portrait);
                var first = Screen.cutouts;
                Assert.Single(first);
                Assert.Equal(valid, first[0]);

                // Repeating with the same mixed span (including NaN) must reuse the exact array.
                Screen.SetMobileDisplayMetrics(1179, 2556, 460f, new Rect(0f, 102f, 1179f, 2277f), mixed, ScreenOrientation.Portrait);
                Assert.Same(first, Screen.cutouts);
            }
            finally
            {
                Screen.ResetMobileDisplayMetricsForTests();
                Screen.Update(prevW, prevH);
                Screen.ConsumeSizeChanged();
            }
        }

        [Theory]
        [InlineData(1f, 390, 844, 163f)]
        [InlineData(2f, 390, 844, 326f)]
        [InlineData(3f, 393, 852, 460f)]
        public void TouchCoordinates_RetinaScaleAndYFlipRoundTripWorldAndUiHitDetection(
            float scale,
            int logicalWidth,
            int logicalHeight,
            float dpi)
        {
            int physW = Mathf.RoundToInt(logicalWidth * scale);
            int physH = Mathf.RoundToInt(logicalHeight * scale);
            int prevW = Screen.width;
            int prevH = Screen.height;
            bool prevSim = Input.simulateMouseWithTouches;
            bool prevIos = ProjectInfo.IsIosPlayer;
            GameObject camGo = null;
            GameObject canvasGo = null;
            try
            {
                ProjectInfo.IsIosPlayer = true;
                Input.simulateMouseWithTouches = true;
                Screen.SetMobileDisplayMetrics(
                    physW,
                    physH,
                    dpi,
                    new Rect(0f, 0f, physW, physH),
                    ReadOnlySpan<Rect>.Empty,
                    ScreenOrientation.Portrait);

                Assert.True(Input.touchSupported);
                Assert.Equal(physW, Screen.width);
                Assert.Equal(physH, Screen.height);

                // Orthographic 2D camera at (0, 0, -10) with size 5 -> visible Y in [-5, +5].
                camGo = new GameObject("TouchHitCam");
                camGo.transform.position = new Vector3(0f, 0f, -10f);
                var cam = camGo.AddComponent<Camera>();
                cam.orthographic = true;
                cam.orthographicSize = 5f;
                cam.nearClipPlane = 0.1f;
                cam.farClipPlane = 100f;

                // Target placed off-center in the top-right quadrant so both scale and Y-flip are tested.
                var worldTarget = new Vector3(1.25f, 3.0f, 0f);
                var expectedScreen = cam.WorldToScreenPoint(worldTarget);
                Assert.InRange(expectedScreen.x, physW * 0.55f, physW);
                Assert.InRange(expectedScreen.y, physH * 0.70f, physH);

                // Simulate UIKit top-left logical tap at the exact logical point of the target.
                float logicalTapX = expectedScreen.x / scale;
                float logicalTapY = (physH - expectedScreen.y) / scale;
                Vector2 converted = new Vector2(logicalTapX * scale, physH - logicalTapY * scale);

                // Drag 10 logical points upward (top-left Y decreases -> Unity Y increases by +10*scale).
                float dragLogicalY = logicalTapY - 10f;
                Vector2 movedConverted = new Vector2(logicalTapX * scale, physH - dragLogicalY * scale);
                Vector2 expectedDelta = movedConverted - converted;
                Assert.Equal(10f * scale, expectedDelta.y, 2);

                Input.SetIosTouches(ReadOnlySpan<Touch>.Empty);
                Input.SetIosTouches(new[]
                {
                    new Touch
                    {
                        fingerId = 4,
                        position = converted,
                        rawPosition = converted,
                        deltaPosition = Vector2.zero,
                        deltaTime = 1f / 60f,
                        tapCount = 1,
                        phase = TouchPhase.Began,
                        type = TouchType.Direct,
                    },
                });

                Assert.Equal(1, Input.touchCount);
                Assert.Equal(4, Input.GetTouch(0).fingerId);
                Assert.True(Input.GetMouseButtonDown(0));
                Assert.True(Input.GetMouseButton(0));
                Assert.Equal(converted.x, Input.mousePosition.x, 2);
                Assert.Equal(converted.y, Input.mousePosition.y, 2);
                Assert.Equal(Vector3.zero, Input.mousePositionDelta);

                // World-space round-trip hits the exact target coordinate.
                var hitWorld = cam.ScreenToWorldPoint(new Vector3(Input.GetTouch(0).position.x, Input.GetTouch(0).position.y, 10f));
                Assert.InRange(Mathf.Abs(hitWorld.x - worldTarget.x), 0f, 0.01f);
                Assert.InRange(Mathf.Abs(hitWorld.y - worldTarget.y), 0f, 0.01f);

                // Control 1: un-flipped top-left Y misses the top-right target (lands in bottom-right).
                var unflippedWorld = cam.ScreenToWorldPoint(new Vector3(logicalTapX * scale, logicalTapY * scale, 10f));
                Assert.True(Mathf.Abs(unflippedWorld.y - worldTarget.y) > 4.0f);

                // Control 2: unscaled logical point misses at 2x/3x Retina scales.
                if (scale > 1f)
                {
                    var unscaledWorld = cam.ScreenToWorldPoint(new Vector3(logicalTapX, physH - logicalTapY, 10f));
                    Assert.True(Mathf.Abs(unscaledWorld.x - worldTarget.x) > 0.5f);
                }

                // UI ScreenSpaceOverlay hit-test at the exact same physical screen coordinate.
                canvasGo = new GameObject("TouchHitCanvas", typeof(RectTransform), typeof(Canvas));
                var canvas = canvasGo.GetComponent<Canvas>();
                canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                var canvasRect = canvasGo.GetComponent<RectTransform>();
                canvasRect.position = new Vector3(physW * 0.5f, physH * 0.5f, 0f);
                canvasRect.sizeDelta = new Vector2(physW, physH);

                var buttonGo = new GameObject("TargetButton", typeof(RectTransform));
                buttonGo.transform.SetParent(canvasGo.transform, worldPositionStays: false);
                var buttonRect = buttonGo.GetComponent<RectTransform>();
                buttonRect.anchorMin = Vector2.zero;
                buttonRect.anchorMax = Vector2.zero;
                buttonRect.pivot = new Vector2(0.5f, 0.5f);
                buttonRect.sizeDelta = new Vector2(60f * scale, 60f * scale);
                buttonRect.position = new Vector3(expectedScreen.x, expectedScreen.y, 0f);

                Assert.True(RectTransformUtility.RectangleContainsScreenPoint(buttonRect, Input.GetTouch(0).position, null));
                Assert.True(RectTransformUtility.RectangleContainsScreenPoint(buttonRect, Input.mousePosition, null));
                // Control: un-flipped top-left pixel misses the UI button.
                Assert.False(RectTransformUtility.RectangleContainsScreenPoint(buttonRect, new Vector2(logicalTapX * scale, logicalTapY * scale), null));

                // Drag frame preserves rawPosition and scales deltaPosition cleanly.
                Input.SetIosTouches(new[]
                {
                    new Touch
                    {
                        fingerId = 4,
                        position = movedConverted,
                        rawPosition = converted,
                        deltaPosition = expectedDelta,
                        deltaTime = 1f / 60f,
                        tapCount = 1,
                        phase = TouchPhase.Moved,
                        type = TouchType.Direct,
                    },
                });
                Assert.Equal(converted, Input.GetTouch(0).rawPosition);
                Assert.Equal(expectedDelta.y, Input.GetTouch(0).deltaPosition.y, 2);
                Assert.Equal(expectedDelta.y, Input.mousePositionDelta.y, 2);
            }
            finally
            {
                if (canvasGo != null) UnityEngine.Object.DestroyImmediate(canvasGo);
                if (camGo != null) UnityEngine.Object.DestroyImmediate(camGo);
                Input.SetIosTouches(ReadOnlySpan<Touch>.Empty);
                Input.simulateMouseWithTouches = prevSim;
                ProjectInfo.IsIosPlayer = prevIos;
                Screen.ResetMobileDisplayMetricsForTests();
                Screen.Update(prevW, prevH);
                Screen.ConsumeSizeChanged();
            }
        }

        [Fact]
        public unsafe void AndroidTouchBegan_ZeroesSimulatedMouseDeltaAcrossDistantTaps()
        {
            int prevW = Screen.width;
            int prevH = Screen.height;
            int prevFrame = Time.s_FrameCount;
            bool prevSim = Input.simulateMouseWithTouches;
            bool prevAndroid = ProjectInfo.IsAndroidPlayer;
            try
            {
                ProjectInfo.IsAndroidPlayer = true;
                Input.simulateMouseWithTouches = true;
                Screen.SetInitialSize(1080, 2400);
                Time.s_FrameCount = 5;

                var tap1 = new[]
                {
                    new Touch { fingerId = 0, position = new Vector2(100f, 200f), rawPosition = new Vector2(100f, 200f), phase = TouchPhase.Began },
                };
                Input.SetAndroidTouches(tap1);
                var f1 = new FrameInput { ScreenWidth = 1080, ScreenHeight = 2400, MouseX = 100f, MouseY = 2200f, MouseButtons = 1u, PointerKnown = 1 };
                Input.BeginFrame(&f1);
                Assert.Equal(new Vector3(100f, 200f, 0f), Input.mousePosition);
                Assert.Equal(Vector3.zero, Input.mousePositionDelta);

                // Dragging reports the exact pixel delta.
                Time.s_FrameCount = 6;
                var drag1 = new[]
                {
                    new Touch { fingerId = 0, position = new Vector2(140f, 260f), rawPosition = new Vector2(100f, 200f), deltaPosition = new Vector2(40f, 60f), phase = TouchPhase.Moved },
                };
                Input.SetAndroidTouches(drag1);
                var f2 = new FrameInput { ScreenWidth = 1080, ScreenHeight = 2400, MouseX = 140f, MouseY = 2140f, MouseButtons = 1u, PointerKnown = 1 };
                Input.BeginFrame(&f2);
                Assert.Equal(new Vector3(40f, 60f, 0f), Input.mousePositionDelta);

                // New tap far away must start with zero mouse delta instead of jumping (+660, +1540).
                Time.s_FrameCount = 7;
                var tap2 = new[]
                {
                    new Touch { fingerId = 1, position = new Vector2(800f, 1800f), rawPosition = new Vector2(800f, 1800f), phase = TouchPhase.Began },
                };
                Input.SetAndroidTouches(tap2);
                var f3 = new FrameInput { ScreenWidth = 1080, ScreenHeight = 2400, MouseX = 800f, MouseY = 600f, MouseButtons = 1u, PointerKnown = 1 };
                Input.BeginFrame(&f3);
                Assert.Equal(new Vector3(800f, 1800f, 0f), Input.mousePosition);
                Assert.Equal(Vector3.zero, Input.mousePositionDelta);

                // Multi-touch primary handoff: finger 1 lifts while finger 2 stays held far away;
                // mousePositionDelta must use finger 2's own deltaPosition instead of jumping (-600, -1400).
                Time.s_FrameCount = 8;
                var handoff = new[]
                {
                    new Touch { fingerId = 1, position = new Vector2(800f, 1800f), rawPosition = new Vector2(800f, 1800f), phase = TouchPhase.Ended },
                    new Touch { fingerId = 2, position = new Vector2(200f, 400f), rawPosition = new Vector2(195f, 390f), deltaPosition = new Vector2(5f, 10f), phase = TouchPhase.Moved },
                };
                Input.SetAndroidTouches(handoff);
                var f4 = new FrameInput { ScreenWidth = 1080, ScreenHeight = 2400, MouseX = 200f, MouseY = 2000f, MouseButtons = 1u, PointerKnown = 1 };
                Input.BeginFrame(&f4);
                Assert.Equal(new Vector3(200f, 400f, 0f), Input.mousePosition);
                Assert.Equal(new Vector3(5f, 10f, 0f), Input.mousePositionDelta);
            }
            finally
            {
                Input.ResetAndroidTouchesForTests();
                var empty = new FrameInput { ScreenWidth = prevW, ScreenHeight = prevH };
                Input.BeginFrame(&empty);
                Time.s_FrameCount = prevFrame;
                Input.simulateMouseWithTouches = prevSim;
                ProjectInfo.IsAndroidPlayer = prevAndroid;
                Screen.SetInitialSize(prevW, prevH);
            }
        }
    }
}
