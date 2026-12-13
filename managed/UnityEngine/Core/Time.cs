using System;
using System.Diagnostics;
using Unbound.Runtime;
using Unity.IntegerTime;

namespace UnityEngine
{
    /// <summary>Frame and fixed-step time, advanced by the player loop.</summary>
    public partial class Time
    {

        internal static double s_Time;
        internal static double s_UnscaledTime;
        internal static double s_FixedTime;
        internal static double s_FixedUnscaledTime;
        internal static float s_DeltaTime;
        // Retain the frame duration before its public float conversion for audio velocity.
        internal static double s_FrameDeltaTime;
        internal static float s_UnscaledDeltaTime;
        internal static float s_SmoothDeltaTime;
        internal static float s_FixedDeltaTime = 0.02f;
        static double s_FixedClockDuration = 0.02f;
        static float s_FixedClockSource = 0.02f;
        // The last request, replayed when Play mode starts: a float step from the setter, or,
        // when s_FixedRequestDuration is not NaN, a stored duration (the TimeManager asset).
        // Replaying the converted float instead would truncate it a tick shorter.
        static float s_FixedRequestStep = 0.02f;
        static double s_FixedRequestDuration = double.NaN;
        /// <summary>deltaTime and unscaledDeltaTime before Play mode's first frame and in it:
        /// 2822399 of the clock's ticks, one short of 0.02 s, whatever the fixed timestep and the
        /// time scale are (matches the Unity 6000.0.71f1 Editor, tests/projects/capturestart).</summary>
        static readonly double PlayStartDelta = new RationalTime(2822399, RationalTime.TicksPerSecond.DefaultTicksPerSecond).ToDouble();

        internal static double FixedClockDuration
        {
            get
            {
                if (s_FixedClockSource != s_FixedDeltaTime) SetFixedDeltaTime(s_FixedDeltaTime);
                return s_FixedClockDuration;
            }
        }
        internal static float s_MaximumDeltaTime = 0.3333333f;
        internal static float s_MaximumParticleDeltaTime = 0.03f;
        internal static float s_TimeScale = 1f;
        internal static int s_FrameCount;
        internal static int s_RenderedFrameCount;
        internal static bool s_InFixedTimeStep;
        internal static double s_TimeSinceLevelLoadStart;
        internal static int s_CaptureFramerate;
        // Retain the requested float duration independently of its rounded integer FPS view.
        internal static float s_CaptureDeltaTime;
        static RationalTime CaptureStep => RationalTime.FromDouble(s_CaptureDeltaTime,
            RationalTime.TicksPerSecond.DefaultTicksPerSecond);
        static double CaptureDuration => CaptureStep.ToDouble();
        internal static long s_CaptureClockTicks;
        internal static double s_CaptureClockTime;
        /// <summary>The frame's real time, unclamped (audio runs in real time).</summary>
        internal static double s_RealDeltaTime;

        public static float time { get { MainThreadCheck.Check("get_time"); return (float)(s_InFixedTimeStep ? s_FixedTime : s_Time); } }
        /// <summary>The engine's own reading of timeAsDouble, on any thread.</summary>
        internal static double TimeAsDoubleNoCheck => s_InFixedTimeStep ? s_FixedTime : s_Time;
        public static double timeAsDouble { get { MainThreadCheck.Check("get_timeAsDouble"); return s_InFixedTimeStep ? s_FixedTime : s_Time; } }
        public static float timeSinceLevelLoad { get { MainThreadCheck.Check("get_timeSinceLevelLoad"); return (float)(s_Time - s_TimeSinceLevelLoadStart); } }
        public static double timeSinceLevelLoadAsDouble { get { MainThreadCheck.Check("get_timeSinceLevelLoadAsDouble"); return s_Time - s_TimeSinceLevelLoadStart; } }
        /// <summary>The frame's step (the fixed timestep in the first frame, see BeginFrame).</summary>
        public static float deltaTime { get { MainThreadCheck.Check("get_deltaTime"); return s_InFixedTimeStep ? s_FixedDeltaTime : s_DeltaTime; } }
        public static float fixedTime { get { MainThreadCheck.Check("get_fixedTime"); return (float)s_FixedTime; } }
        public static double fixedTimeAsDouble { get { MainThreadCheck.Check("get_fixedTimeAsDouble"); return s_FixedTime; } }
        public static float unscaledTime { get { MainThreadCheck.Check("get_unscaledTime"); return (float)s_UnscaledTime; } }
        public static double unscaledTimeAsDouble { get { MainThreadCheck.Check("get_unscaledTimeAsDouble"); return s_UnscaledTime; } }
        public static float fixedUnscaledTime { get { MainThreadCheck.Check("get_fixedUnscaledTime"); return (float)s_FixedUnscaledTime; } }
        public static double fixedUnscaledTimeAsDouble { get { MainThreadCheck.Check("get_fixedUnscaledTimeAsDouble"); return s_FixedUnscaledTime; } }
        public static float unscaledDeltaTime { get { MainThreadCheck.Check("get_unscaledDeltaTime"); return s_InFixedTimeStep ? s_FixedDeltaTime : s_UnscaledDeltaTime; } }
        public static float fixedUnscaledDeltaTime { get { MainThreadCheck.Check("get_fixedUnscaledDeltaTime"); return s_FixedDeltaTime; } }
        public static float smoothDeltaTime { get { MainThreadCheck.Check("get_smoothDeltaTime"); return s_SmoothDeltaTime; } }
        public static bool inFixedTimeStep { get { MainThreadCheck.Check("get_inFixedTimeStep"); return s_InFixedTimeStep; } }
        public static int frameCount { get { MainThreadCheck.Check("get_frameCount"); return s_FrameCount; } }
        public static int renderedFrameCount { get { MainThreadCheck.Check("get_renderedFrameCount"); return s_RenderedFrameCount; } }
        public static float realtimeSinceStartup { get { MainThreadCheck.Check("get_realtimeSinceStartup"); return (float)Realtime(); } }
        public static double realtimeSinceStartupAsDouble { get { MainThreadCheck.Check("get_realtimeSinceStartupAsDouble"); return Realtime(); } }

        /// <summary>The real time at the start of this frame: the sum of the host's real frame
        /// deltas (wall time in a window; the simulated frame times headless, so real-time waits
        /// advance with the frames).</summary>
        static double s_FrameRealtime;
        /// <summary>Accumulated real time before the current Play session so
        /// <c>EditorApplication.timeSinceStartup</c> stays monotonic across Play mode entry.</summary>
        static double s_EditorRealtimeOffset;
        /// <summary>Whether <see cref="PlayStarting"/> started the Play mode real-time clock before
        /// the first frame began, so frame 0 carries it forward instead of resetting to 0.</summary>
        internal static bool s_PlayClockStarted;
        static readonly Stopwatch s_FrameClock = Stopwatch.StartNew();

        /// <summary>Under a scripted fixed frame rate (<c>--fixed-fps</c>, Unbound's deterministic
        /// mode), the frame's step; 0 when frames follow the wall clock.</summary>
        static double s_FixedRealStep;
        /// <summary>In fixed-step mode, where the next frame's unscaledTime will be, plus the
        /// paused time: the frame's real time ends there.</summary>
        static double s_FixedFrameEnd;
        /// <summary>In fixed-step mode, the real time of host frames that ran no Play mode frame
        /// (paused, Edit mode): one step each. unscaledTime does not count them.</summary>
        static double s_FixedOutsidePlay;
        /// <summary>The latest real time read in fixed-step mode, and how many reads this frame
        /// found the frame's real time used up.</summary>
        static double s_LastRealtime;
        static int s_OverrunReads;

        /// <summary>How far a read that finds the frame's fixed step of real time used up moves the
        /// clock: Unbound's choice, small against any frame step, so that a script waiting in
        /// one frame for more real time than the step still sees it pass.</summary>
        /// (Read-only rather than const: tests save and restore every settable static of Time.)
        static readonly double OverrunReadStep = 1e-6;

        /// <summary>Real time: the frame's start plus the wall time spent in the frame so far. In
        /// fixed-step mode a frame lasts its step of real time, as it does for unscaledTime: the
        /// clock starts each frame where unscaledTime does and, within the frame, follows the wall
        /// clock up to a read step short of the next frame's unscaledTime, then moves by a read step
        /// per read. A script that waited past that in one frame has the clock ahead by what it
        /// waited; the frames then hold it until unscaledTime (plus the paused time) catches up.</summary>
        static double Realtime()
        {
            double inFrame = s_FrameClock.Elapsed.TotalSeconds;
            if (!(s_FixedRealStep > 0))
            {
                double wall = s_FrameRealtime + inFrame;
                if (wall > s_LastRealtime) s_LastRealtime = wall;
                return wall;
            }
            double limit = s_FixedFrameEnd - OverrunReadStep;
            double value = s_FrameRealtime + inFrame < limit ? s_FrameRealtime + inFrame
                : Math.Max(s_FrameRealtime, limit) + ++s_OverrunReads * OverrunReadStep;
            if (value > s_LastRealtime) s_LastRealtime = value;
            return value;
        }

        internal static double EditorRealtime() => s_EditorRealtimeOffset + Realtime();

        public static float fixedDeltaTime
        {
            get
            {
                MainThreadCheck.Check("get_fixedDeltaTime");
                return s_FixedDeltaTime;
            }
            set
            {
                MainThreadCheck.Check("set_fixedDeltaTime");
                SetFixedDeltaTime(value);
            }
        }

        internal static void SetFixedDeltaTime(float value)
        {
            s_FixedRequestStep = value;
            s_FixedRequestDuration = double.NaN;
            ApplyFixedStep(value);
        }

        /// <summary>A stored step duration: TimeManager's Fixed Timestep, count ticks over a rate.
        /// The clock takes it as it is and the public step is its float, without the setter's
        /// truncating round trip: 2822399 ticks at 141120000 read back as 0.0199999921 in the
        /// Unity 6000.0.71f1 Editor (tests/projects/destroycontract).</summary>
        internal static void SetFixedClock(double duration)
        {
            s_FixedRequestStep = (float)duration;
            s_FixedRequestDuration = duration;
            if (!Compat.FixedClockTicksMeasured || !(duration >= 0.0001))
            {
                ApplyFixedStep((float)duration);
                return;
            }
            s_FixedClockDuration = duration;
            s_FixedDeltaTime = (float)duration;
            s_FixedClockSource = s_FixedDeltaTime;
        }

        static void ApplyFixedStep(float value)
        {
            s_FixedDeltaTime = Math.Max(value, 0.0001f);
            s_FixedClockSource = s_FixedDeltaTime;
            var rate = RationalTime.TicksPerSecond.DefaultTicksPerSecond;
            double ticks = s_FixedDeltaTime * (double)rate.Numerator / rate.Denominator;
            s_FixedClockDuration = Compat.FixedClockTicksMeasured && ticks >= 0 && ticks < long.MaxValue
                ? RationalTime.FromDouble(s_FixedDeltaTime, rate).ToDouble()
                : s_FixedDeltaTime;
            // Public fixed-step time and physics use the same converted clock duration.
            // tests/projects/audioreverb distinguishes this round trip at 44.1 kHz.
            if (Compat.FixedClockTicksMeasured) s_FixedDeltaTime = (float)s_FixedClockDuration;
            s_FixedClockSource = s_FixedDeltaTime;
        }

        public static float maximumDeltaTime
        {
            get => s_MaximumDeltaTime;
            set => s_MaximumDeltaTime = Math.Max(value, s_FixedDeltaTime);
        }

        public static float maximumParticleDeltaTime
        {
            get => s_MaximumParticleDeltaTime;
            set => s_MaximumParticleDeltaTime = value;
        }

        public static float timeScale
        {
            get
            {
                MainThreadCheck.Check("get_timeScale");
                return s_TimeScale;
            }
            set
            {
                MainThreadCheck.Check("set_timeScale");
                if (value < 0f || value > 100f || float.IsNaN(value))
                {
                    Debug.LogError("Time.timeScale is out of range. Needs to be between 0 and 100.");
                    return;
                }
                s_TimeScale = value;
            }
        }

        public static int captureFramerate
        {
            get => captureDeltaTime == 0f ? 0 : Mathf.RoundToInt(1f / captureDeltaTime);
            set => captureDeltaTime = value == 0 ? 0f : 1f / value;
        }

        public static float captureDeltaTime
        {
            // Native round trips use the already measured rational-time tick conversion.
            get => (float)CaptureDuration;
            set
            {
                s_CaptureDeltaTime = value > 0f ? value : 0f;
                s_CaptureFramerate = captureFramerate;
            }
        }

        static void AdvanceCaptureTime()
        {
            var rate = RationalTime.TicksPerSecond.DefaultTicksPerSecond;
            // Capture advances in whole clock ticks. Convert the accumulated clock to public
            // float/double views after accumulation, rather than accumulating rounded deltas.
            if (s_Time != s_CaptureClockTime)
                s_CaptureClockTicks = (long)Math.Round(s_Time * rate.Numerator / rate.Denominator);
            long deltaTicks = (long)(CaptureStep.Count * (double)s_TimeScale);
            s_CaptureClockTicks += deltaTicks;
            s_FrameDeltaTime = new RationalTime(deltaTicks, rate).ToDouble();
            s_DeltaTime = (float)s_FrameDeltaTime;
            s_Time = new RationalTime(s_CaptureClockTicks, rate).ToDouble();
            s_CaptureClockTime = s_Time;
        }

        /// <summary>Starts a frame: advances the frame clocks by the real time elapsed.
        /// <paramref name="fixedStep"/> is the frame step of a scripted fixed frame rate, 0 when
        /// frames follow the wall clock.</summary>
        internal static void BeginFrame(double realDelta, double fixedStep = 0)
        {
            // The host's delta covers at least the wall time spent since the last frame began.
            // Play-mode real time starts at PlayStarting() and continues monotonically through
            // scene load and Awake into frame 0 (matching the Unity 6000.0.71f1 Editor), so timers
            // and UIElements schedules created in Awake never see the clock jump backwards. In
            // fixed-step mode (--fixed-fps) the frames' steps are the real time from frame 0 on,
            // floored at any pre-frame-0 reading so the clock never moves backwards.
            bool fromPlayStart = s_FrameCount == 0 && s_PlayClockStarted;
            s_PlayClockStarted = false;
            if (fixedStep > 0)
            {
                if (s_FrameCount == 0)
                {
                    double pre = fromPlayStart ? s_LastRealtime : 0.0;
                    s_FixedOutsidePlay = pre;
                    s_FrameRealtime = pre;
                    s_FixedFrameEnd = pre + fixedStep;
                }
                else
                {
                    double anchor = s_UnscaledTime + realDelta + s_FixedOutsidePlay;
                    s_FrameRealtime = Math.Max(anchor, s_LastRealtime);
                    s_FixedFrameEnd = anchor + fixedStep;
                }
            }
            else if (s_FrameCount == 0)
                s_FrameRealtime = fromPlayStart ? Realtime() : 0.0;
            else
                s_FrameRealtime = Math.Max(s_FrameRealtime + realDelta, Realtime());
            s_FixedRealStep = fixedStep;
            s_LastRealtime = s_FrameRealtime;
            s_OverrunReads = 0;
            s_FrameClock.Restart();
            s_RealDeltaTime = realDelta;
            // Under a capture rate the game clock steps by the capture delta while the unscaled
            // clock keeps real time (measured: unscaledDeltaTime 0.69 s, deltaTime 0.02).
            double step = s_CaptureDeltaTime > 0f ? CaptureDuration : realDelta;
            float unscaled = (float)Math.Min(step, s_MaximumDeltaTime);
            if (s_CaptureDeltaTime > 0f) unscaled = (float)step;
            if (s_FrameCount == 0)
            {
                // The first frame's deltas while the clocks stay at 0 (measured: deltaTime and
                // unscaledDeltaTime 0.0199999921 at time 0, whatever capture rate Start sets, and
                // whatever the fixed timestep and time scale: tests/projects/capturestart
                // fixedBefore, projectFixed). What steps by the frame's delta steps by it too.
                if (Compat.PlayStartDeltaMeasured)
                {
                    s_UnscaledDeltaTime = s_DeltaTime = (float)PlayStartDelta;
                    s_FrameDeltaTime = PlayStartDelta;
                }
                else
                {
                    s_UnscaledDeltaTime = s_FixedDeltaTime;
                    s_DeltaTime = s_FixedDeltaTime * s_TimeScale;
                    s_FrameDeltaTime = FixedClockDuration * s_TimeScale;
                }
                // A capture rate set before the first frame (in Awake) steps the game clock from
                // that frame on (measured, tests/projects/inputframes: captureFramerate 60 in Awake,
                // the first frame's time and deltaTime 1/60, its fixed step at 0).
                if (s_CaptureDeltaTime > 0f)
                    AdvanceCaptureTime();
            }
            else
            {
                // maximumDeltaTime clamps the game clock only: the unscaled clock keeps real time
                // through hitches (measured: unscaledTime equal to realtimeSinceStartup after a
                // load, time 10 s behind).
                s_UnscaledDeltaTime = (float)realDelta;
                s_UnscaledTime += realDelta;
                if (s_CaptureDeltaTime > 0f)
                    AdvanceCaptureTime();
                else
                {
                    s_DeltaTime = unscaled * s_TimeScale;
                    s_FrameDeltaTime = Math.Min(step, s_MaximumDeltaTime) * s_TimeScale;
                    s_Time += s_DeltaTime;
                }
            }
            // smoothDeltaTime starts at 0 in the first frame and at deltaTime in the second (measured).
            s_SmoothDeltaTime = s_FrameCount == 0 ? 0f : s_FrameCount == 1 ? s_DeltaTime : s_SmoothDeltaTime + (s_DeltaTime - s_SmoothDeltaTime) * 0.2f;
            s_FrameCount++;
        }

        internal static void LevelLoaded() => s_TimeSinceLevelLoadStart = s_Time;

        /// <summary>A host frame that runs no Play mode frame (paused, Edit mode). In fixed-step
        /// mode, once Play mode has run a frame, real time moves by its step, as for a frame;
        /// otherwise (and in Edit mode before Play mode) it keeps following the wall clock.</summary>
        internal static void HostFrameOutsidePlay(double fixedStep)
        {
            if (!(fixedStep > 0) || !(s_FixedRealStep > 0)) return;
            s_FixedOutsidePlay += fixedStep;
            double anchor = s_FixedFrameEnd;
            s_FrameRealtime = Math.Max(anchor, s_LastRealtime);
            s_FixedFrameEnd = anchor + fixedStep;
            s_FixedRealStep = fixedStep;
            s_LastRealtime = s_FrameRealtime;
            s_OverrunReads = 0;
            s_FrameClock.Restart();
        }

        /// <summary>Play mode starts its clocks from zero (the first frame has no delta).</summary>
        /// <summary>Play mode has run its first fixed step (at fixed time 0).</summary>
        internal static bool s_FixedStarted;

        /// <summary>Whether the current frame will execute at least one FixedUpdate step.</summary>
        internal static bool HasFixedTimeStep => !s_FixedStarted || s_FixedTime + FixedClockDuration <= s_Time + 1e-7;

        /// <summary>Play mode starts (a session's own start, or entered from Edit mode): before
        /// the first frame (the load callbacks, Awake, OnEnable) the deltas already read what
        /// they read in it (tests/projects/capturestart set.*, at.*).</summary>
        internal static void PlayStarting()
        {
            s_EditorRealtimeOffset += Realtime();
            s_FrameRealtime = 0.0;
            s_LastRealtime = 0.0;
            s_FixedRealStep = 0.0;
            s_FixedFrameEnd = 0.0;
            s_FixedOutsidePlay = 0.0;
            s_OverrunReads = 0;
            s_PlayClockStarted = true;
            s_FrameClock.Restart();
            s_DeltaTime = s_UnscaledDeltaTime = Compat.PlayStartDeltaMeasured ? (float)PlayStartDelta : 0f;
            s_SmoothDeltaTime = 0f;
        }

        internal static void ResetForPlayMode()
        {
            if (s_FixedClockSource != s_FixedDeltaTime) SetFixedDeltaTime(s_FixedDeltaTime);
            else if (double.IsNaN(s_FixedRequestDuration)) SetFixedDeltaTime(s_FixedRequestStep);
            else SetFixedClock(s_FixedRequestDuration);
            s_FixedStarted = false;
            s_Time = s_UnscaledTime = s_FixedTime = s_FixedUnscaledTime = 0;
            s_CaptureClockTicks = 0;
            s_CaptureClockTime = 0;
            PlayStarting();
            s_FrameDeltaTime = 0;
            s_TimeSinceLevelLoadStart = 0;
            s_FrameCount = 0;
        }
    }
}
