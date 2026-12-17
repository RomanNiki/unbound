using System;
using System.Collections.Generic;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>The window as the game sees it, like the Editor's Game view.</summary>
    public sealed partial class Screen
    {
        static int s_Width = 1080;
        static int s_Height = 1920;
        static bool s_SizeChanged;
        static int s_WindowWidth, s_WindowHeight;
        /// <summary>The Game view's custom rendering resolution
        /// (UnityEditor.PlayModeWindow.SetCustomRenderingResolution), 0 while it follows the window.
        /// The window shows it scaled, and mouse positions are scaled to it.</summary>
        static int s_RenderingWidth, s_RenderingHeight;
        static bool s_RenderingPending;
        static Rect? s_SafeAreaOverride;
        static Rect[] s_CutoutsOverride;
        static float? s_DpiOverride;
        static ScreenOrientation? s_OrientationOverride;

        /// <summary>Updates screen size, DPI, safe area (in pixels, bottom-left origin), cutouts,
        /// and orientation from a mobile host (Android or iOS) with zero allocations when unchanged.</summary>
        internal static void SetMobileDisplayMetrics(
            int width,
            int height,
            float dpi,
            Rect safeArea,
            ReadOnlySpan<Rect> cutouts,
            ScreenOrientation orientation)
        {
            if (width > 0 && height > 0)
            {
                s_WindowWidth = width;
                s_WindowHeight = height;
                Resize(width, height);
            }
            if (dpi > 0f && float.IsFinite(dpi)) s_DpiOverride = dpi;
            if (safeArea.width > 0f && safeArea.height > 0f
                && float.IsFinite(safeArea.x) && float.IsFinite(safeArea.y)
                && float.IsFinite(safeArea.width) && float.IsFinite(safeArea.height))
            {
                float sx = Mathf.Clamp(safeArea.x, 0f, s_Width);
                float sy = Mathf.Clamp(safeArea.y, 0f, s_Height);
                float sw = Mathf.Clamp(safeArea.width, 0f, s_Width - sx);
                float sh = Mathf.Clamp(safeArea.height, 0f, s_Height - sy);
                s_SafeAreaOverride = sw > 0f && sh > 0f
                    ? new Rect(sx, sy, sw, sh)
                    : new Rect(0f, 0f, s_Width, s_Height);
            }
            else
            {
                s_SafeAreaOverride = new Rect(0f, 0f, s_Width, s_Height);
            }
            UpdateCutoutsCache(cutouts);
            if (orientation != ScreenOrientation.Unknown) s_OrientationOverride = orientation;
        }

        static bool IsValidCutout(in Rect r) =>
            float.IsFinite(r.x) && float.IsFinite(r.y)
            && float.IsFinite(r.width) && float.IsFinite(r.height)
            && r.width > 0f && r.height > 0f;

        static void UpdateCutoutsCache(ReadOnlySpan<Rect> cutouts)
        {
            int validCount = 0;
            for (int i = 0; i < cutouts.Length; i++)
            {
                if (IsValidCutout(in cutouts[i])) validCount++;
            }
            if (validCount == 0)
            {
                s_CutoutsOverride = Array.Empty<Rect>();
                return;
            }
            var cur = s_CutoutsOverride;
            if (cur != null && cur.Length == validCount)
            {
                bool same = true;
                int idx = 0;
                for (int i = 0; i < cutouts.Length; i++)
                {
                    if (!IsValidCutout(in cutouts[i])) continue;
                    if (cur[idx++] != cutouts[i]) { same = false; break; }
                }
                if (same) return;
            }
            var next = new Rect[validCount];
            int write = 0;
            for (int i = 0; i < cutouts.Length; i++)
            {
                if (IsValidCutout(in cutouts[i])) next[write++] = cutouts[i];
            }
            s_CutoutsOverride = next;
        }

        /// <summary>Updates screen size, DPI, safe area (in pixels, bottom-left origin), and
        /// orientation from the iOS host.</summary>
        internal static void SetIosDisplayMetrics(
            int width,
            int height,
            float dpi,
            Rect safeArea,
            ScreenOrientation orientation) =>
            SetMobileDisplayMetrics(width, height, dpi, safeArea, ReadOnlySpan<Rect>.Empty, orientation);

        internal static void ResetMobileDisplayMetricsForTests()
        {
            s_SafeAreaOverride = null;
            s_CutoutsOverride = null;
            s_DpiOverride = null;
            s_OrientationOverride = null;
        }

        /// <summary>The Game view's size before Play mode's first callback: the Editor's Game view
        /// exists before Play mode, so scripts see its size from SubsystemRegistration on (matches
        /// the Unity 6000.0.71f1 Editor, tests/projects/screenboot).</summary>
        internal static void SetInitialSize(int width, int height)
        {
            if (width <= 0 || height <= 0) return;
            s_Width = width;
            s_Height = height;
        }

        internal static void Update(int width, int height)
        {
            s_DisplayFrame++;
            if (width <= 0 || height <= 0) return;
            s_WindowWidth = width;
            s_WindowHeight = height;
            if (s_RenderingWidth > 0)
            {
                width = s_RenderingWidth;
                height = s_RenderingHeight;
                s_RenderingPending = false;
            }
            Resize(width, height);
        }

        static void Resize(int width, int height)
        {
            if (width != s_Width || height != s_Height) s_SizeChanged = true;
            s_Width = width;
            s_Height = height;
        }

        /// <summary>Temporarily overrides <see cref="width"/> and <see cref="height"/> for an
        /// offscreen render (such as a Game view screenshot) without mutating display frame count,
        /// window size, custom rendering resolution, or <see cref="s_SizeChanged"/>.</summary>
        internal static (int width, int height) PushTemporarySize(int width, int height)
        {
            var prev = (s_Width, s_Height);
            if (width > 0 && height > 0)
            {
                s_Width = width;
                s_Height = height;
            }
            return prev;
        }

        internal static void PopTemporarySize((int width, int height) prev)
        {
            s_Width = prev.width;
            s_Height = prev.height;
        }

        /// <summary>Sets the Game view's rendering resolution. Scripts still see the old size for
        /// the rest of the frame's update; the frame's rendering already has the new one (matches
        /// the Unity 6000.0.71f1 Editor, tests/projects/screenread).</summary>
        internal static void SetRenderingResolution(int width, int height)
        {
            s_RenderingWidth = Math.Max(1, width);
            s_RenderingHeight = Math.Max(1, height);
            s_RenderingPending = true;
        }

        /// <summary>When the frame's rendering begins: a rendering resolution set during the frame
        /// takes effect.</summary>
        internal static void BeginRendering()
        {
            if (!s_RenderingPending) return;
            s_RenderingPending = false;
            Resize(s_RenderingWidth, s_RenderingHeight);
        }

        internal static void ResetRenderingResolutionForTests()
        {
            s_RenderingWidth = s_RenderingHeight = 0;
            s_RenderingPending = false;
        }

        /// <summary>The Game view's rendering resolution: the one last set, else the window's.</summary>
        internal static Vector2Int RenderingResolution => s_RenderingWidth > 0 ? new Vector2Int(s_RenderingWidth, s_RenderingHeight) : new Vector2Int(s_Width, s_Height);

        /// <summary>The frame's window size; every input reader after this works in the Game view's
        /// rendering pixels (the screen size and mouse position of <paramref name="input"/>).</summary>
        internal static unsafe void BeginFrame(FrameInput* input)
        {
            Update(input->ScreenWidth, input->ScreenHeight);
            WindowToRendering(ref input->MouseX, ref input->MouseY);
            if (input->WarpApplied != 0)
                WindowToRendering(ref input->WarpX, ref input->WarpY);
            input->ScreenWidth = s_Width;
            input->ScreenHeight = s_Height;
        }

        /// <summary>The centered default Game view scale, measured at one display pixel per
        /// point in Unity 6000.0.71f1, tests/projects/gameview. Larger targets shrink uniformly;
        /// smaller targets use an integer zoom. Other releases retain their previous stretch.</summary>
        internal static bool FixedGameView => Compat.RenderingMeasured && s_RenderingWidth > 0;

        internal static Rect PresentationRect
        {
            get
            {
                if (!FixedGameView || s_WindowWidth <= 0 || s_WindowHeight <= 0)
                    return new Rect(0, 0, s_WindowWidth, s_WindowHeight);
                float scale = Mathf.Min((float)s_WindowWidth / s_RenderingWidth, (float)s_WindowHeight / s_RenderingHeight);
                if (scale > 1f) scale = Mathf.Floor(scale);
                float width = s_RenderingWidth * scale, height = s_RenderingHeight * scale;
                return new Rect((s_WindowWidth - width) * 0.5f, (s_WindowHeight - height) * 0.5f, width, height);
            }
        }

        /// <summary>A rendering position in window pixels, including the presentation border.</summary>
        internal static Vector2 RenderingToWindow(Vector2 position)
        {
            if (s_RenderingWidth <= 0 || s_WindowWidth <= 0 || s_WindowHeight <= 0) return position;
            var rect = PresentationRect;
            return new Vector2(rect.x + position.x * rect.width / s_RenderingWidth,
                rect.y + position.y * rect.height / s_RenderingHeight);
        }

        /// <summary>A window position in rendering pixels. Points in a presentation border
        /// remain outside the rendering area, as documented for Input.mousePosition.</summary>
        internal static void WindowToRendering(ref float x, ref float y)
        {
            if (s_RenderingWidth <= 0 || s_WindowWidth <= 0 || s_WindowHeight <= 0) return;
            var rect = PresentationRect;
            x = (x - rect.x) * s_RenderingWidth / rect.width;
            y = (y - rect.y) * s_RenderingHeight / rect.height;
        }

        internal static bool ConsumeSizeChanged()
        {
            bool changed = s_SizeChanged;
            s_SizeChanged = false;
            return changed;
        }

        public static int width => s_Width;
        public static int height => s_Height;
        /// <summary>Physical display density from the host, or zero when it cannot be determined.
        /// Measured in the Linux 6000.0.71f1 Editor: inputplatform. Without a host, the existing
        /// fallback remains 96 with a diagnostic when connected.</summary>
        public static float dpi { get { MainThreadCheck.Check("get_dpi"); return s_DpiOverride ?? HostDisplay()?.Dpi ?? 96f; } }
        /// <summary>The desktop's current resolution and refresh rate on the display the window
        /// is on (documented: in windowed mode, the desktop's resolution, not the window's).
        /// Without a display, Unbound's constant: the window's size at 60 Hz.</summary>
        public static Resolution currentResolution => HostDisplay()?.Current
            ?? new Resolution { width = s_Width, height = s_Height, refreshRateRatio = new RefreshRate { numerator = 60, denominator = 1 } };
        /// <summary>The Editor's supported sizes, filtered to the host desktop. On the measured
        /// Linux release these are standard sizes at 60 Hz ordered by height then width, rather
        /// than the monitor's full-screen modes. Other releases retain host modes until measured.</summary>
        public static Resolution[] resolutions
        {
            get
            {
                var modes = HostDisplay()?.Modes;
                return modes != null && modes.Length > 0 ? (Resolution[])modes.Clone() : new[] { currentResolution };
            }
        }
        static FullScreenMode s_FullScreenMode = FullScreenMode.Windowed;
        internal static Func<string, string, string> s_ResolutionCallForTests;

        public static bool fullScreen
        {
            get => s_FullScreenMode != FullScreenMode.Windowed;
            set
            {
                var next = value
                    ? (s_FullScreenMode == FullScreenMode.Windowed ? FullScreenMode.FullScreenWindow : s_FullScreenMode)
                    : FullScreenMode.Windowed;
                fullScreenMode = next;
            }
        }

        public static FullScreenMode fullScreenMode
        {
            get => s_FullScreenMode;
            set
            {
                if (s_FullScreenMode == value) return;
                s_FullScreenMode = value;
                NotifyHostResolution(0, 0, value, default);
            }
        }
        /// <summary>The Editor's answer: Portrait whatever the window's shape, and setting it
        /// changes nothing (only a device rotates the screen).</summary>
        [Unbound.EditorFaithful("measured: tests/projects/platform (Portrait, setting it changes nothing)")]
        public static ScreenOrientation orientation
        {
            get => s_OrientationOverride ?? ScreenOrientation.Portrait;
            set { if (OperatingSystem.IsIOS() || ProjectInfo.IsIosPlayer || ProjectInfo.IsAndroidPlayer) s_OrientationOverride = value; }
        }
        public static bool autorotateToPortrait { get; set; } = true;
        public static bool autorotateToPortraitUpsideDown { get; set; } = true;
        public static bool autorotateToLandscapeLeft { get; set; } = true;
        public static bool autorotateToLandscapeRight { get; set; } = true;
        [Unbound.EditorFaithful("measured: tests/projects/devicefacade (reads NeverSleep, also right after SystemSetting is set)")]
        public static int sleepTimeout
        {
            get => SleepTimeout.NeverSleep;
            set { }
        }
        public static float brightness { get; set; } = 1f;
        public static Rect safeArea => s_SafeAreaOverride ?? new Rect(0, 0, s_Width, s_Height);
        [Unbound.EditorFaithful("measured: tests/projects/platform (no cutouts)")]
        public static Rect[] cutouts => s_CutoutsOverride ?? Array.Empty<Rect>();
        /// <summary>The back buffer's sample count: QualitySettings.antiAliasing until a scriptable
        /// render pipeline sets one with <see cref="SetMSAASamples"/>, then that count, unchecked,
        /// also when the anti-aliasing level changes or the pipeline is gone (measured:
        /// tests/projects/runtimeapis screen.*, srp.*).</summary>
        public static int msaaSamples => s_MsaaSamples ?? QualitySettings.antiAliasing;
        internal static int? s_MsaaSamples;

        /// <summary>Sets the back buffer's sample count for a scriptable render pipeline; with the
        /// built-in renderer it logs an error and changes nothing (measured: tests/projects/runtimeapis
        /// screen.set_msaa_*, srp.set_msaa_*).</summary>
        public static void SetMSAASamples(int numSamples)
        {
            if (Rendering.GraphicsSettings.currentRenderPipeline == null)
            {
                Log.Engine(LogType.Error, "SetMSAASamples is only available when using a scriptable render pipeline. Please use the Graphics Settings for the built-in renderer.", null);
                return;
            }
            s_MsaaSamples = numSamples;
        }
        [Unbound.EditorFaithful("a player-window API: the Editor answers zero")]
        public static Vector2Int mainWindowPosition => Vector2Int.zero;
        /// <summary>The host's actual refresh rate for frame pacing, read quietly (as
        /// <see cref="CurrentRefreshRateQuietly"/>).</summary>
        internal static double HostRefreshRate => HostDisplay(quiet: true)?.HostRefreshRate ?? 60;

        /// <summary><c>currentResolution</c>'s refresh rate for the engine's own per-frame use:
        /// a fallback warning is held back until game code reads <c>Screen</c> itself.</summary>
        internal static double CurrentRefreshRateQuietly => HostDisplay(quiet: true)?.Current.refreshRateRatio.value ?? 60;

        /// <summary>The host monitor's size, name, exact refresh ratio and desktop work area.
        /// DisplayInfo preserves the OS ratio; Screen.currentResolution separately describes the
        /// Editor's 60 Hz resolution choices on the measured Linux release.</summary>
        public static DisplayInfo mainWindowDisplayInfo => HostDisplay()?.Info
            ?? new DisplayInfo { width = s_Width, height = s_Height, name = "Unbound", refreshRate = new RefreshRate { numerator = 60, denominator = 1 } };

        /// <summary>The display the window is on, as the host reports it (`display-info`).</summary>
        sealed class DisplayAnswer
        {
            internal Resolution Current;
            internal Resolution[] Modes;
            internal float Dpi;
            internal DisplayInfo Info;
            internal double HostRefreshRate;
        }

        static readonly object s_DisplayLock = new object();
        static DisplayAnswer s_Display;
        static ulong? s_DisplayVersion;
        static ulong s_HostDisplayVersion;
        internal static void UpdateDisplayVersion(ulong version) => s_HostDisplayVersion = version;
        /// <summary>Counts the frames whose input passes <see cref="Update"/> (play and Edit mode;
        /// paused frames do not, so the answer is kept across them); used only by the frame-based test seam.</summary>
        static int s_DisplayFrame;
        static int s_DisplayAskedFrame = int.MinValue;
        /// <summary>Set when the host does not answer `display-info` (an older host): it will
        /// not for the rest of the session.</summary>
        static bool s_DisplayUnanswered;
        /// <summary>The reasons for falling back already warned about: each once a session.</summary>
        static readonly HashSet<string> s_DisplayWarned = new HashSet<string>(StringComparer.Ordinal);
        /// <summary>A warning an engine-side read found and held back (<see cref="CurrentRefreshRateQuietly"/>).</summary>
        static string s_DeferredDisplayWarning;

        /// <summary>Stands in for the native call in tests: (method, request) → answer, or throws
        /// as the native call does.</summary>
        internal static Func<string, string, string> s_DisplayCallForTests;
        /// <summary>The frame the answer is kept for (tests set it).</summary>
        internal static int? s_DisplayFrameForTests;

        internal static void ResetDisplayForTests()
        {
            lock (s_DisplayLock)
            {
                s_Display = null;
                s_DisplayVersion = null;
                s_HostDisplayVersion = 0;
                s_DisplayAskedFrame = int.MinValue;
                s_DisplayUnanswered = false;
                s_DisplayWarned.Clear();
                s_DeferredDisplayWarning = null;
            }
        }

        /// <summary>The display the window is on, read from the host when its cached version changes; null when there is none: before the
        /// window opens, a headless run, a remote session, no monitor, or a host that does not
        /// answer. Those keep Unbound's constants, with one warning for each reason. Without a
        /// native side at all (no host) the constants stay, quietly.</summary>
        static DisplayAnswer HostDisplay(bool quiet = false)
        {
            var call = s_DisplayCallForTests;
            if (call == null && !Native.IsReady) return null;
            int frame = s_DisplayFrameForTests ?? s_DisplayFrame;
            string warning = null;
            DisplayAnswer answer;
            lock (s_DisplayLock)
            {
                if (!s_DisplayUnanswered && (s_DisplayFrameForTests == null ? s_DisplayVersion != s_HostDisplayVersion : frame != s_DisplayAskedFrame))
                {
                    s_DisplayAskedFrame = frame;
                    ulong? before = s_DisplayVersion;
                    try
                    {
                        string request = s_DisplayVersion is ulong since ? "{\"since\":" + since + "}" : "{}";
                        string json = call != null ? call("display-info", request) : Native.Call("display-info", request);
                        try { warning = Read(json); }
                        catch (Exception e)
                        {
                            s_Display = null;
                            s_DisplayVersion = null;
                            warning = "the host's answer could not be read (" + e.Message + "): " + Kept;
                        }
                    }
                    catch (Exception e)
                    {
                        s_DisplayUnanswered = true;
                        s_Display = null;
                        warning = "the host does not answer (" + e.Message + "): " + Kept;
                    }
                    // A newer answer replaces the one a held-back warning was about.
                    if (s_DisplayVersion != before || s_DisplayUnanswered) s_DeferredDisplayWarning = null;
                }
                answer = s_Display;
                if (warning != null && s_DisplayWarned.Contains(warning)) warning = null;
                if (quiet)
                {
                    // The engine's own reads hold the warning back for the game's first read of
                    // the same answer.
                    if (warning != null) s_DeferredDisplayWarning = warning;
                    warning = null;
                }
                else
                {
                    warning ??= s_DeferredDisplayWarning;
                    s_DeferredDisplayWarning = null;
                    if (warning != null && !s_DisplayWarned.Add(warning)) warning = null;
                }
            }
            if (warning != null) WarnDisplay(warning);
            return answer;
        }

        static void WarnDisplay(string warning) =>
            Debug.LogWarning("Unbound: Screen.currentResolution, Screen.resolutions, Screen.dpi and Screen.mainWindowDisplayInfo: " + warning);

        const string Kept = "Unbound's constants are kept (the window's size at 60 Hz, 96 DPI)";

        /// <summary>Takes in a `display-info` answer (under the lock); returns a warning to give.</summary>
        static string Read(string json)
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            var root = document.RootElement;
            ulong version = root.GetProperty("version").GetUInt64();
            if (root.TryGetProperty("unchanged", out var unchanged) && unchanged.GetBoolean() && s_DisplayVersion == version)
                return null;
            s_DisplayVersion = version;
            if (!root.GetProperty("available").GetBoolean())
            {
                s_Display = null;
                string reason = root.TryGetProperty("reason", out var r) ? r.GetString() : "no reason given";
                return "there is no display to report (" + reason + "): " + Kept;
            }
            int width = root.GetProperty("width").GetInt32();
            int height = root.GetProperty("height").GetInt32();
            var rate = Rate(root.GetProperty("refreshRate"));
            string warning = null;
            if (rate.denominator == 0)
            {
                // Unbound's choice (unmeasured): Unity documents no answer for an unknown rate.
                rate = new RefreshRate { numerator = 60, denominator = 1 };
                warning = "the display reports no refresh rate: 60 Hz is assumed";
            }
            var modes = new List<Resolution>();
            foreach (var mode in root.GetProperty("modes").EnumerateArray())
            {
                var resolution = new Resolution
                {
                    width = mode.GetProperty("width").GetInt32(),
                    height = mode.GetProperty("height").GetInt32(),
                    refreshRateRatio = Rate(mode.GetProperty("refreshRate")),
                };
                // Modes that differ only in colour depth are one resolution (Unbound's choice
                // (unmeasured)); a mode without a known rate keeps 0/0 (value 0).
                if (!modes.Exists(m => m.width == resolution.width && m.height == resolution.height
                        && m.refreshRateRatio.numerator == resolution.refreshRateRatio.numerator
                        && m.refreshRateRatio.denominator == resolution.refreshRateRatio.denominator))
                    modes.Add(resolution);
            }
            modes.Sort((a, b) => a.width != b.width ? a.width.CompareTo(b.width)
                : a.height != b.height ? a.height.CompareTo(b.height)
                : a.refreshRateRatio.value.CompareTo(b.refreshRateRatio.value));
            bool editor = Compat.EditorDisplayMeasured;
            if (editor)
            {
                rate = new RefreshRate { numerator = 60, denominator = 1 };
                modes.Clear();
                foreach (var size in Compat.EditorDisplaySizes)
                    if (size.Width <= width && size.Height <= height)
                        modes.Add(new Resolution { width = size.Width, height = size.Height, refreshRateRatio = rate });
                warning = null;
            }
            var infoRate = root.TryGetProperty("infoRefreshRate", out var ir) ? Rate(ir) : Rate(root.GetProperty("refreshRate"));
            float density = root.TryGetProperty("dpi", out var dp) ? dp.GetSingle() : 0;
            RectInt workArea = new RectInt(0, 0, width, height);
            if (root.TryGetProperty("workArea", out var wa))
                workArea = new RectInt(wa[0].GetInt32(), wa[1].GetInt32(), wa[2].GetInt32(), wa[3].GetInt32());
            if (Compat.MacEditorDisplayMeasured && root.TryGetProperty("pointSize", out var points)
                && points.ValueKind == System.Text.Json.JsonValueKind.Array && workArea.width > 0 && workArea.height > 0)
            {
                // The measured macOS Editor: the usable area stands for the current mode; every
                // size is at the current rate; the desktop's points come without one.
                var sizes = new List<Resolution>
                {
                    new Resolution { width = points[0].GetInt32(), height = points[1].GetInt32(), refreshRateRatio = new RefreshRate { numerator = 0, denominator = 1 } },
                };
                foreach (var mode in modes)
                {
                    int modeWidth = mode.width, modeHeight = mode.height;
                    if (modeWidth == width && modeHeight == height) (modeWidth, modeHeight) = (workArea.width, workArea.height);
                    if (!sizes.Exists(m => m.width == modeWidth && m.height == modeHeight))
                        sizes.Add(new Resolution { width = modeWidth, height = modeHeight, refreshRateRatio = rate });
                }
                sizes.Sort((a, b) => a.width != b.width ? a.width.CompareTo(b.width) : a.height.CompareTo(b.height));
                modes = sizes;
                (width, height) = (workArea.width, workArea.height);
            }
            var name = root.GetProperty("name");
            s_Display = new DisplayAnswer
            {
                Current = new Resolution { width = width, height = height, refreshRateRatio = rate },
                Modes = modes.ToArray(),
                Dpi = density,
                HostRefreshRate = infoRate.value >= 1 ? infoRate.value : rate.value >= 1 ? rate.value : 60,
                Info = new DisplayInfo
                {
                    handle = root.GetProperty("id").GetUInt64(),
                    width = width,
                    height = height,
                    refreshRate = infoRate,
                    workArea = workArea,
                    // Unbound's choice (unmeasured): an unnamed monitor is named "".
                    name = name.ValueKind == System.Text.Json.JsonValueKind.String ? name.GetString() : "",
                },
            };
            return warning;
        }

        /// <summary>A `{"numerator":N,"denominator":D}` ratio; 0/0 for null (unknown).</summary>
        static RefreshRate Rate(System.Text.Json.JsonElement json) =>
            json.ValueKind == System.Text.Json.JsonValueKind.Null
                ? default
                : new RefreshRate { numerator = json.GetProperty("numerator").GetUInt32(), denominator = json.GetProperty("denominator").GetUInt32() };

        [global::System.@ObsoleteAttribute("Use Cursor.lockState and Cursor.visible instead.", false)] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)]
        public static bool lockCursor
        {
            get => Cursor.lockState == CursorLockMode.Locked;
            set => Cursor.lockState = value ? CursorLockMode.Locked : CursorLockMode.None;
        }

        public static void SetResolution(int width, int height, FullScreenMode fullscreenMode, RefreshRate preferredRefreshRate)
        {
            s_FullScreenMode = fullscreenMode;
            // When running without a native window host (unit tests / headless fallback), apply
            // the requested size locally. Under a live desktop host, forward the request and let
            // the window's resize event synchronize Screen.width/height on BeginFrame so Editor
            // overlays and mobile viewports never glitch for a frame.
            if (!Native.IsReady && !ProjectInfo.IsAndroidPlayer && !ProjectInfo.IsIosPlayer
                && width > 0 && height > 0)
            {
                s_WindowWidth = width;
                s_WindowHeight = height;
                if (s_RenderingWidth <= 0)
                    Resize(width, height);
            }
            NotifyHostResolution(width > 0 ? width : 0, height > 0 ? height : 0, fullscreenMode, preferredRefreshRate);
        }

        [global::System.@ObsoleteAttribute("SetResolution(int, int, FullScreenMode, int) is obsolete. Use SetResolution(int, int, FullScreenMode, RefreshRate) instead.")] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)]
        public static void SetResolution(int width, int height, FullScreenMode fullscreenMode, [Internal.DefaultValue("0")] int preferredRefreshRate) =>
            SetResolution(width, height, fullscreenMode, preferredRefreshRate > 0 ? new RefreshRate { numerator = (uint)preferredRefreshRate, denominator = 1 } : default);

        public static void SetResolution(int width, int height, FullScreenMode fullscreenMode) =>
            SetResolution(width, height, fullscreenMode, default(RefreshRate));

        [global::System.@ObsoleteAttribute("SetResolution(int, int, bool, int) is obsolete. Use SetResolution(int, int, FullScreenMode, RefreshRate) instead.")] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)]
        public static void SetResolution(int width, int height, bool fullscreen, [Internal.DefaultValue("0")] int preferredRefreshRate) =>
            SetResolution(width, height, fullscreen ? FullScreenMode.FullScreenWindow : FullScreenMode.Windowed, preferredRefreshRate);

        public static void SetResolution(int width, int height, bool fullscreen) => SetResolution(width, height, fullscreen, 0);

        static void NotifyHostResolution(int width, int height, FullScreenMode mode, RefreshRate refreshRate)
        {
            var call = s_ResolutionCallForTests;
            if (call == null && (!Native.IsReady || ProjectInfo.IsAndroidPlayer || ProjectInfo.IsIosPlayer))
                return;
            string payload = string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{{\"width\":{width},\"height\":{height},\"fullScreenMode\":{(int)mode},\"refreshNumerator\":{refreshRate.numerator},\"refreshDenominator\":{refreshRate.denominator}}}");
            try
            {
                if (call != null) call("screen-resolution", payload);
                else Native.Call("screen-resolution", payload);
            }
            catch (Exception)
            {
                // Ignore if running against a host/headless mode without window control.
            }
        }

        public static void GetDisplayLayout(List<DisplayInfo> displayLayout)
        {
            if (displayLayout == null) throw new ArgumentNullException();
            displayLayout.Clear();
            displayLayout.Add(mainWindowDisplayInfo);
        }

        public static AsyncOperation MoveMainWindowTo(in DisplayInfo display, Vector2Int position) => AsyncOperation.Completed();
    }

    public partial struct Resolution
    {
        int m_Width;
        int m_Height;
        RefreshRate m_RefreshRate;

        public int width { get => m_Width; set => m_Width = value; }
        public int height { get => m_Height; set => m_Height = value; }
        public RefreshRate refreshRateRatio { get => m_RefreshRate; set => m_RefreshRate = value; }

        [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [global::System.@ObsoleteAttribute("Resolution.refreshRate is obsolete. Use refreshRateRatio instead.", false)]
        public int refreshRate
        {
            get
            {
                double rounded = Math.Round(m_RefreshRate.value);
                if (!Compat.RefreshRateFractionsMeasured) return (int)rounded;
                // The measured conversion uses the minimum integer for invalid or out-of-range rates.
                return rounded >= int.MinValue && rounded <= int.MaxValue ? (int)rounded : int.MinValue;
            }
            set => m_RefreshRate = new RefreshRate { numerator = (uint)value, denominator = 1 };
        }

        public override string ToString() => $"{m_Width} x {m_Height} @ {m_RefreshRate}Hz";
    }

    public partial struct RefreshRate : IEquatable<RefreshRate>, IComparable<RefreshRate>
    {
        [global::UnityEngine.Scripting.@RequiredMemberAttribute] public uint numerator;
        [global::UnityEngine.Scripting.@RequiredMemberAttribute] public uint denominator;
        public double value => Compat.RefreshRateFractionsMeasured || denominator != 0 ? (double)numerator / denominator : 0;
        public bool Equals(RefreshRate other)
        {
            if (!Compat.RefreshRateFractionsMeasured) return value == other.value;
            if (denominator == 0 || other.denominator == 0) return denominator == other.denominator;
            return (ulong)numerator * other.denominator == (ulong)other.numerator * denominator;
        }
        public int CompareTo(RefreshRate other)
        {
            if (!Compat.RefreshRateFractionsMeasured) return value.CompareTo(other.value);
            if (denominator == 0 || other.denominator == 0)
                return denominator == other.denominator ? 0 : denominator == 0 ? 1 : -1;
            return ((ulong)numerator * other.denominator).CompareTo((ulong)other.numerator * denominator);
        }
        public override string ToString() => Compat.RefreshRateFractionsMeasured
            ? value.ToString("G15", System.Globalization.CultureInfo.InvariantCulture)
            : value.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public partial struct DisplayInfo : IEquatable<DisplayInfo>
    {
        [global::UnityEngine.Scripting.@RequiredMemberAttribute] internal ulong handle;
        [global::UnityEngine.Scripting.@RequiredMemberAttribute] public int width;
        [global::UnityEngine.Scripting.@RequiredMemberAttribute] public int height;
        [global::UnityEngine.Scripting.@RequiredMemberAttribute] public RefreshRate refreshRate;
        [global::UnityEngine.Scripting.@RequiredMemberAttribute] public RectInt workArea;
        [global::UnityEngine.Scripting.@RequiredMemberAttribute] public string name;
        public bool Equals(DisplayInfo other) => handle == other.handle && width == other.width && height == other.height && name == other.name;
    }

    public sealed partial class SleepTimeout
    {
        public const int NeverSleep = -1;
        public const int SystemSetting = -2;
    }

    /// <summary>The window's cursor: locked (the window holds it; the mouse's raw motion drives
    /// the deltas), confined, hidden, or an image. In the Editor the values read back as set and,
    /// while locked, Input.mousePosition follows the pointer (measured: tests/projects/messages).</summary>
    public partial class Cursor
    {
        static bool s_Visible = true;
        static CursorLockMode s_LockState;

        public static bool visible
        {
            get => s_Visible;
            set
            {
                if (s_Visible == value) return;
                s_Visible = value;
                Send(null, false);
            }
        }

        public static CursorLockMode lockState
        {
            get => s_LockState;
            set
            {
                if (s_LockState == value) return;
                s_LockState = value;
                Send(null, false);
            }
        }

        /// <summary>A texture's cursor picture as last handed to the window, while its pixels and the
        /// hotspot are unchanged: a cursor set again (an element hovered again) is not read again.</summary>
        sealed class SerializedImage
        {
            public uint updateCount;
            public int width, height, hotspotX, hotspotY;
            public string json;
        }

        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Texture2D, SerializedImage> s_Images =
            new System.Runtime.CompilerServices.ConditionalWeakTable<Texture2D, SerializedImage>();

        /// <summary>The cursor's image (null: the system's arrow), its hotspot in pixels from the
        /// top left. The texture's pixels must be readable, as Unity asks.</summary>
        public static void SetCursor(Texture2D texture, Vector2 hotspot, CursorMode cursorMode)
        {
            if (texture == null)
            {
                Send("null", true);
                return;
            }
            int width = texture.width, height = texture.height;
            if (width <= 0 || height <= 0) return;
            int hx = Mathf.Clamp(Mathf.RoundToInt(hotspot.x), 0, width - 1);
            int hy = Mathf.Clamp(Mathf.RoundToInt(hotspot.y), 0, height - 1);
            if (s_Images.TryGetValue(texture, out var cached) && cached.updateCount == texture.updateCount && cached.width == width && cached.height == height
                && cached.hotspotX == hx && cached.hotspotY == hy)
            {
                Send(cached.json, true);
                return;
            }
            Color32[] pixels;
            try
            {
                pixels = texture.GetPixels32();
            }
            catch (Exception e)
            {
                Debug.LogError($"Cursor.SetCursor: the texture '{texture.name}' has no readable pixels ({e.Message})");
                return;
            }
            if (pixels == null || pixels.Length < width * height) return;
            var rgba = new System.Text.StringBuilder(width * height * 16);
            // Texture rows go up from the bottom; a cursor's go down from the top.
            for (int y = height - 1; y >= 0; y--)
            {
                for (int x = 0; x < width; x++)
                {
                    var p = pixels[y * width + x];
                    if (rgba.Length > 0) rgba.Append(',');
                    rgba.Append(p.r).Append(',').Append(p.g).Append(',').Append(p.b).Append(',').Append(p.a);
                }
            }
            var json = $"{{\"width\":{width},\"height\":{height},\"rgba\":[{rgba}],\"hotspot\":[{hx},{hy}]}}";
            s_Images.AddOrUpdate(texture, new SerializedImage { updateCount = texture.updateCount, width = width, height = height, hotspotX = hx, hotspotY = hy, json = json });
            Send(json, true);
        }

        /// <summary>Hands the cursor to the window (the native side applies it after the frame).</summary>
        static void Send(string image, bool withImage)
        {
            var json = $"{{\"lock\":{(int)s_LockState},\"visible\":{(s_Visible ? "true" : "false")}" + (withImage ? $",\"image\":{image}" : "") + "}";
            try { Native.Call("cursor", json); }
            catch (Exception e) { Debug.LogException(e); }
        }
    }

    public partial struct Touch
    {
        int m_FingerId;
        Vector2 m_Position;
        Vector2 m_RawPosition;
        Vector2 m_PositionDelta;
        float m_TimeDelta;
        int m_TapCount;
        TouchPhase m_Phase;
        TouchType m_Type;
        float m_Pressure;
        float m_maximumPossiblePressure;
        float m_Radius;
        float m_RadiusVariance;
        float m_AltitudeAngle;
        float m_AzimuthAngle;

        public int fingerId { get => m_FingerId; set => m_FingerId = value; }
        public Vector2 position { get => m_Position; set => m_Position = value; }
        public Vector2 rawPosition { get => m_RawPosition; set => m_RawPosition = value; }
        public Vector2 deltaPosition { get => m_PositionDelta; set => m_PositionDelta = value; }
        public float deltaTime { get => m_TimeDelta; set => m_TimeDelta = value; }
        public int tapCount { get => m_TapCount; set => m_TapCount = value; }
        public TouchPhase phase { get => m_Phase; set => m_Phase = value; }
        public float pressure { get => m_Pressure; set => m_Pressure = value; }
        public float maximumPossiblePressure { get => m_maximumPossiblePressure; set => m_maximumPossiblePressure = value; }
        public TouchType type { get => m_Type; set => m_Type = value; }
        public float altitudeAngle { get => m_AltitudeAngle; set => m_AltitudeAngle = value; }
        public float azimuthAngle { get => m_AzimuthAngle; set => m_AzimuthAngle = value; }
        public float radius { get => m_Radius; set => m_Radius = value; }
        public float radiusVariance { get => m_RadiusVariance; set => m_RadiusVariance = value; }
    }

    /// <summary>The legacy Input Manager, fed by the native window once per frame.</summary>
    public partial class Input
    {
        const int KeyCount = 512;
        static readonly bool[] s_Keys = new bool[KeyCount];
        static readonly bool[] s_KeysDown = new bool[KeyCount];
        static readonly bool[] s_KeysUp = new bool[KeyCount];
        internal static Vector3 s_MousePosition;
        static Vector3 s_PreviousMouse;
        static Vector2 s_MouseDelta;
        static Vector2 s_Scroll;
        static string s_InputString = "";
        static bool s_AnyKeyDown;
        // Each name's entries: Unity reads them all (a key entry and a joystick entry of
        // "Horizontal" both drive it).
        static readonly Dictionary<string, List<AxisState>> s_Axes = new Dictionary<string, List<AxisState>>();
        static readonly List<Touch> s_Touches = new List<Touch>();
        static readonly List<Touch> s_AndroidTouches = new List<Touch>();
        static bool s_HasAndroidTouches;

        /// <summary>Updates the frame's native Android touch list from `Unbound.AndroidHost`.</summary>
        internal static void SetAndroidTouches(ReadOnlySpan<Touch> touches)
        {
            s_HasAndroidTouches = true;
            s_AndroidTouches.Clear();
            int limit = multiTouchEnabled ? touches.Length : Math.Min(touches.Length, 1);
            for (int i = 0; i < limit; i++) s_AndroidTouches.Add(touches[i]);
        }

        internal static void ResetAndroidTouchesForTests()
        {
            s_HasAndroidTouches = false;
            s_AndroidTouches.Clear();
            s_Touches.Clear();
        }
        static Vector2 s_TouchStart;
        static bool s_SimulatedTouchDown;

        /// <summary>Simulates a touch with the left mouse button, for mobile games tested on a desktop.</summary>
        internal static bool SimulateTouchWithMouse;

        /// <summary>Player Settings hand input to the Input System package alone: the members that
        /// read the Input Manager's input refuse, as Unity's do (tests/projects/input).</summary>
        internal static bool s_InputManagerDisabled;

        /// <summary>Whether Player Settings turned the Input Manager off (SendMouseEvents then
        /// reads no mouse).</summary>
        internal static bool CheckDisabled() => s_InputManagerDisabled;

        /// <summary>Whether the window holds a key, for the engine's own use (never refuses).</summary>
        internal static bool KeyHeld(KeyCode key) => (int)key >= 0 && (int)key < KeyCount && s_Keys[(int)key];

        /// <summary>Raw per-frame input readers for internal Editor UI (never refuse when
        /// Player Settings switch active input handling to the Input System package alone).</summary>
        internal static bool KeyDownRaw(KeyCode key) => (int)key >= 0 && (int)key < KeyCount && s_KeysDown[(int)key];
        internal static bool MouseButtonHeldRaw(int button) => button >= 0 && button < 7 && s_Keys[(int)KeyCode.Mouse0 + button];
        internal static bool MouseButtonDownRaw(int button) => button >= 0 && button < 7 && s_KeysDown[(int)KeyCode.Mouse0 + button];
        internal static bool MouseButtonUpRaw(int button) => button >= 0 && button < 7 && s_KeysUp[(int)KeyCode.Mouse0 + button];
        internal static Vector3 MousePositionRaw => s_MousePosition;
        internal static Vector2 MouseScrollDeltaRaw => s_Scroll;

        static void CheckEnabled()
        {
            if (s_InputManagerDisabled)
                throw new InvalidOperationException("You are trying to read Input using the UnityEngine.Input class, but you have switched active Input handling to Input System package in Player Settings.");
        }

        sealed class AxisState
        {
            internal InputAxis Config;
            internal float Value;
        }

        /// <summary>An axis of ProjectSettings/InputManager.asset.</summary>
        internal sealed class InputAxis
        {
            internal string Name;
            internal string Negative, Positive, AltNegative, AltPositive;
            internal float Gravity, Dead, Sensitivity;
            internal bool Snap, Invert;
            internal int Type; // 0 key or mouse button, 1 mouse movement, 2 joystick axis
            internal int Axis;
            internal int JoyNum; // 0 any joystick, else the joystick's number
        }

        internal static void ConfigureAxes(IEnumerable<InputAxis> axes)
        {
            s_Axes.Clear();
            foreach (var axis in axes)
            {
                if (!s_Axes.TryGetValue(axis.Name, out var entries))
                    s_Axes[axis.Name] = entries = new List<AxisState>();
                entries.Add(new AxisState { Config = axis });
            }
        }

        // The keys and buttons held after the frame's events (GetKey also counts those pressed
        // during the frame).
        static readonly bool[] s_Held = new bool[KeyCount];

        /// <summary>Takes the frame's input. Every press and release since the last frame counts,
        /// in order (measured, tests/projects/inputframes): a key pressed and released between two
        /// frames is down, up and held for that frame; one released and pressed again is down, up
        /// and held; FixedUpdate sees the frame's state.</summary>
        internal static unsafe void BeginFrame(FrameInput* input)
        {
            s_AnyKeyDown = false;
            Array.Clear(s_KeysDown);
            Array.Clear(s_KeysUp);
            for (int i = 0; i < input->KeyEventCount; i++)
            {
                var e = input->KeyEvents[i];
                if (e.Key <= 0 || e.Key >= KeyCount) continue;
                Change(e.Key, e.Pressed != 0);
            }
            // What changed without an event (taps, joysticks, a release the window never saw when
            // it lost the focus) changes now.
            for (int i = 0; i < KeyCount; i++)
            {
                bool down = input->Keys != null && (input->Keys[i >> 3] & (1 << (i & 7))) != 0;
                if (i >= (int)KeyCode.Mouse0 && i <= (int)KeyCode.Mouse6)
                    down = (input->MouseButtons & (1u << (i - (int)KeyCode.Mouse0))) != 0;
                else if (i >= (int)KeyCode.JoystickButton0 && i <= (int)KeyCode.Joystick8Button19)
                    down = JoystickKey(i);
                if (down != s_Held[i]) Change(i, down);
                s_Keys[i] = s_Held[i] || s_KeysDown[i];
                if (s_KeysDown[i]) s_AnyKeyDown = true;
            }
            s_PreviousMouse = s_MousePosition;
            // The native side reports pixels from the top-left; Unity counts from the bottom-left.
            s_MousePosition = new Vector3(input->MouseX, Screen.height - input->MouseY, 0f);
            var deltaOrigin = input->WarpApplied != 0
                ? new Vector3(input->WarpX, Screen.height - input->WarpY, 0f)
                : s_PreviousMouse;
            s_MouseDelta = Time.frameCount <= 1 ? Vector2.zero : (Vector2)(s_MousePosition - deltaOrigin);
            // On mobile touch-to-mouse simulation, tapping at a new location starts with zero
            // pointer delta and multi-touch primary handoff reports the active finger's delta
            // rather than jumping from the previous finger's position.
            if (s_HasAndroidTouches && simulateMouseWithTouches && s_AndroidTouches.Count > 0)
            {
                for (int i = 0; i < s_AndroidTouches.Count; i++)
                {
                    var ph = s_AndroidTouches[i].phase;
                    if (ph is TouchPhase.Began or TouchPhase.Moved or TouchPhase.Stationary)
                    {
                        s_MouseDelta = ph == TouchPhase.Began
                            ? Vector2.zero
                            : s_AndroidTouches[i].deltaPosition;
                        break;
                    }
                }
            }
            // A locked cursor stays put (or at the window's edge): the mouse's raw motion moves it.
            // On Linux X11 6000.0 (tests/projects/inputplatform linux_warp.py), legacy locked mouse
            // deltas scale raw pixel motion by 0.25 while Input System Mouse.delta keeps 1.0.
            if (Cursor.lockState == CursorLockMode.Locked && input->RawMotion != 0)
            {
                float scale = Compat.LinuxWarpCursorMeasured && input->RawMotion == FrameInput.RawMotionLinuxX11Locked
                    ? 0.25f
                    : 1f;
                s_MouseDelta = new Vector2(input->RawMotionX * scale, -input->RawMotionY * scale);
            }
            s_Scroll = new Vector2(input->ScrollX, input->ScrollY);
            if (Trace.InputOn && s_KeysDown[(int)KeyCode.Mouse0]) Trace.Pointer(s_MousePosition);
            // Return types "\r" (measured). On macOS 6000.0, IME insertText commits populate
            // Input.inputString when an IME input source is selected and omit it under a plain
            // keyboard layout (tests/projects/macime).
            s_InputString = ReadInputString(input);
            UpdateAxes();
            UpdateSimulatedTouch();
            GuiEvents.BeginFrame(input);
        }

        internal static void EndFrame() { }

        static unsafe string ReadInputString(FrameInput* input)
        {
            if (input->TextLength <= 0 || input->Text == null) return "";
            if (input->KeyEvents == null || input->KeyEventCount <= 0)
                return System.Text.Encoding.UTF8.GetString(input->Text, input->TextLength);
            bool hasImeCommit = false;
            bool hasLegacyOverride = false;
            for (int i = 0; i < input->KeyEventCount; i++)
            {
                var k = input->KeyEvents[i];
                if (k.IsImeCommit && k.TextLength > 0) hasImeCommit = true;
                else if (k.IsLegacyInputOverride && k.TextLength > 0) hasLegacyOverride = true;
            }
            bool filterMacCommit = Compat.MacImeMeasured && hasImeCommit && !ImeSelectedInternal;
            if (!filterMacCommit && !hasLegacyOverride)
                return System.Text.Encoding.UTF8.GetString(input->Text, input->TextLength);
            int total = input->TextLength;
            int cursor = 0;
            System.Text.StringBuilder sb = null;
            for (int i = 0; i < input->KeyEventCount; i++)
            {
                var k = input->KeyEvents[i];
                if (filterMacCommit && k.IsImeCommit && k.TextLength > 0)
                {
                    int start = Math.Clamp(k.TextStart, 0, total);
                    int end = Math.Clamp(k.TextStart + k.TextLength, start, total);
                    if (start > cursor)
                    {
                        sb ??= new System.Text.StringBuilder();
                        sb.Append(System.Text.Encoding.UTF8.GetString(input->Text + cursor, start - cursor));
                    }
                    if (end > cursor) cursor = end;
                }
                else if (hasLegacyOverride && k.IsLegacyInputOverride && k.TextLength > 0)
                {
                    // On Linux X11 6000.0 (tests/projects/linuxime), dead-key commits keep the
                    // uncomposed X11 key character in legacy Input.inputString while IMGUI and
                    // Input System receive the composed character. On unmeasured releases, skip
                    // the override slice so the composed text stays intact.
                    int ovStart = Math.Clamp(k.TextStart, 0, total);
                    int ovEnd = Math.Clamp(k.TextStart + k.TextLength, ovStart, total);
                    if (Compat.LinuxImeMeasured && i > 0)
                    {
                        var prev = input->KeyEvents[i - 1];
                        if (prev.TextLength > 0)
                        {
                            int pStart = Math.Clamp(prev.TextStart, 0, total);
                            int pEnd = Math.Clamp(prev.TextStart + prev.TextLength, pStart, total);
                            if (pStart > cursor)
                            {
                                sb ??= new System.Text.StringBuilder();
                                sb.Append(System.Text.Encoding.UTF8.GetString(input->Text + cursor, pStart - cursor));
                            }
                            if (ovEnd > ovStart)
                            {
                                sb ??= new System.Text.StringBuilder();
                                sb.Append(System.Text.Encoding.UTF8.GetString(input->Text + ovStart, ovEnd - ovStart));
                            }
                            cursor = Math.Max(cursor, Math.Max(pEnd, ovEnd));
                            continue;
                        }
                    }
                    if (ovStart > cursor)
                    {
                        sb ??= new System.Text.StringBuilder();
                        sb.Append(System.Text.Encoding.UTF8.GetString(input->Text + cursor, ovStart - cursor));
                    }
                    if (ovEnd > cursor) cursor = ovEnd;
                }
            }
            if (cursor < total)
            {
                if (sb == null) return System.Text.Encoding.UTF8.GetString(input->Text + cursor, total - cursor);
                sb.Append(System.Text.Encoding.UTF8.GetString(input->Text + cursor, total - cursor));
            }
            return sb == null ? "" : sb.ToString();
        }

        static void Change(int key, bool down)
        {
            if (down == s_Held[key]) return;
            s_Held[key] = down;
            if (down) s_KeysDown[key] = true;
            else s_KeysUp[key] = true;
        }

        /// <summary>A joystick button's key: "joystick button N" is any joystick's button N,
        /// "joystick J button N" joystick J's (SDL's button order, measured).</summary>
        static bool JoystickKey(int code)
        {
            int index = code - (int)KeyCode.JoystickButton0;
            if (index < 20)
            {
                for (int j = 1; j <= Gamepads.Attached.Count; j++)
                    if (Gamepads.Button(j, index)) return true;
                return false;
            }
            index -= 20;
            return Gamepads.Button(1 + index / 20, index % 20);
        }

        static void UpdateSimulatedTouch()
        {
            s_Touches.Clear();
            if (s_HasAndroidTouches)
            {
                for (int i = 0; i < s_AndroidTouches.Count; i++) s_Touches.Add(s_AndroidTouches[i]);
                return;
            }
            if (!SimulateTouchWithMouse) return;
            // A touch begins with a press and ends with the next release: a click within a frame
            // begins it and the next frame ends it; a button released and pressed again within a
            // frame ends it and the next frame begins another.
            bool pressed = !s_SimulatedTouchDown && (s_KeysDown[(int)KeyCode.Mouse0] || s_Held[(int)KeyCode.Mouse0]);
            bool released = s_SimulatedTouchDown && (s_KeysUp[(int)KeyCode.Mouse0] || !s_Held[(int)KeyCode.Mouse0]);
            if (!pressed && !s_SimulatedTouchDown) return;
            bool down = !released;
            if (pressed) s_TouchStart = s_MousePosition;
            var touch = new Touch
            {
                fingerId = 0,
                position = s_MousePosition,
                rawPosition = s_TouchStart,
                deltaPosition = pressed ? Vector2.zero : s_MouseDelta,
                deltaTime = Time.unscaledDeltaTime,
                tapCount = 1,
                phase = pressed ? TouchPhase.Began : released ? TouchPhase.Ended : s_MouseDelta.sqrMagnitude > 0f ? TouchPhase.Moved : TouchPhase.Stationary,
                type = TouchType.Direct,
                pressure = 1f,
                maximumPossiblePressure = 1f,
            };
            s_SimulatedTouchDown = down;
            s_Touches.Add(touch);
        }

        static void UpdateAxes()
        {
            float dt = Time.unscaledDeltaTime;
            foreach (var entries in s_Axes.Values)
            foreach (var state in entries)
            {
                var a = state.Config;
                if (a.Type == 2)
                {
                    // The dead zone is cut out and the rest stretched over the range (measured).
                    float v = Gamepads.Axis(a.JoyNum, a.Axis);
                    float magnitude = Mathf.Abs(v);
                    v = magnitude <= a.Dead || a.Dead >= 1f ? 0f : Mathf.Sign(v) * (magnitude - a.Dead) / (1f - a.Dead);
                    state.Value = v * a.Sensitivity * (a.Invert ? -1f : 1f);
                    continue;
                }
                if (a.Type == 1)
                {
                    float delta = a.Axis == 0 ? s_MouseDelta.x : a.Axis == 1 ? s_MouseDelta.y : s_Scroll.y;
                    state.Value = delta * a.Sensitivity * (a.Invert ? -1f : 1f);
                    continue;
                }
                if (a.Type != 0) { state.Value = 0f; continue; }
                bool positive = KeyByName(a.Positive) || KeyByName(a.AltPositive);
                bool negative = KeyByName(a.Negative) || KeyByName(a.AltNegative);
                float target = (positive ? 1f : 0f) - (negative ? 1f : 0f);
                if (a.Invert) target = -target;
                if (target != 0f)
                {
                    if (a.Snap && Mathf.Sign(target) != Mathf.Sign(state.Value)) state.Value = 0f;
                    state.Value = Mathf.MoveTowards(state.Value, target, a.Sensitivity * dt);
                }
                else
                {
                    state.Value = Mathf.MoveTowards(state.Value, 0f, a.Gravity * dt);
                }
            }
        }

        static bool KeyByName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            var code = KeyNames.Parse(name);
            return code != KeyCode.None && s_Keys[(int)code];
        }

        public static bool GetKey(KeyCode key) { MainThreadCheck.Check("GetKeyInt"); CheckEnabled(); return (int)key >= 0 && (int)key < KeyCount && s_Keys[(int)key]; }
        public static bool GetKeyDown(KeyCode key) { CheckEnabled(); return (int)key >= 0 && (int)key < KeyCount && s_KeysDown[(int)key]; }
        public static bool GetKeyUp(KeyCode key) { CheckEnabled(); return (int)key >= 0 && (int)key < KeyCount && s_KeysUp[(int)key]; }
        public static bool GetKey(string name) { MainThreadCheck.Check("GetKeyString"); return GetKey(ParseKey(name)); }
        public static bool GetKeyDown(string name) => GetKeyDown(ParseKey(name));
        public static bool GetKeyUp(string name) => GetKeyUp(ParseKey(name));

        static KeyCode ParseKey(string name)
        {
            var code = KeyNames.Parse(name);
            if (code == KeyCode.None) throw new ArgumentException($"Input Key named: {name} is unknown");
            return code;
        }

        public static bool GetMouseButton(int button) { CheckEnabled(); return button >= 0 && button < 7 && s_Keys[(int)KeyCode.Mouse0 + button]; }
        public static bool GetMouseButtonDown(int button) { CheckEnabled(); return button >= 0 && button < 7 && s_KeysDown[(int)KeyCode.Mouse0 + button]; }
        public static bool GetMouseButtonUp(int button) { CheckEnabled(); return button >= 0 && button < 7 && s_KeysUp[(int)KeyCode.Mouse0 + button]; }

        /// <summary>An axis's value: of its entries, the one pushed furthest.</summary>
        public static float GetAxis(string axisName)
        {
            float value = 0f;
            foreach (var state in Entries(axisName, "Axis"))
            {
                float v = state.Config.Type == 0 && Mathf.Abs(state.Value) < state.Config.Dead ? 0f : state.Value;
                if (Mathf.Abs(v) > Mathf.Abs(value)) value = v;
            }
            return value;
        }

        public static float GetAxisRaw(string axisName) => ReadAxisRaw(Entries(axisName, "Axis"));

        /// <summary>Non-throwing axis lookup for internal InputForUI polling so missing axes or a
        /// disabled Input Manager do not allocate exceptions every frame.</summary>
        internal static float GetAxisRawOrDefault(string axisName)
        {
            if (CheckDisabled() || string.IsNullOrEmpty(axisName) || !s_Axes.TryGetValue(axisName, out var entries))
                return 0f;
            return ReadAxisRaw(entries);
        }

        static float ReadAxisRaw(List<AxisState> entries)
        {
            float value = 0f;
            for (int i = 0; i < entries.Count; i++)
            {
                var state = entries[i];
                var a = state.Config;
                float v;
                if (a.Type != 0)
                {
                    v = state.Value;
                }
                else
                {
                    bool positive = KeyByName(a.Positive) || KeyByName(a.AltPositive);
                    bool negative = KeyByName(a.Negative) || KeyByName(a.AltNegative);
                    v = (positive ? 1f : 0f) - (negative ? 1f : 0f);
                    if (a.Invert) v = -v;
                }
                if (Mathf.Abs(v) > Mathf.Abs(value)) value = v;
            }
            return value;
        }

        static List<AxisState> Entries(string name, string kind)
        {
            CheckEnabled();
            if (!s_Axes.TryGetValue(name, out var entries))
                throw new ArgumentException($"Input {kind} {name} is not setup.\n To change the input settings use: {Compat.InputSettingsMenu}");
            return entries;
        }

        public static bool GetButton(string buttonName) => ButtonState(Entries(buttonName, "Button"), s_Keys);
        public static bool GetButtonDown(string buttonName) => ButtonState(Entries(buttonName, "Button"), s_KeysDown);
        public static bool GetButtonUp(string buttonName) => ButtonState(Entries(buttonName, "Button"), s_KeysUp);

        /// <summary>Non-throwing button-down lookup for internal InputForUI polling.</summary>
        internal static bool GetButtonDownOrDefault(string buttonName)
        {
            if (CheckDisabled() || string.IsNullOrEmpty(buttonName) || !s_Axes.TryGetValue(buttonName, out var entries))
                return false;
            return ButtonState(entries, s_KeysDown);
        }

        static bool ButtonState(List<AxisState> entries, bool[] keys)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                var a = entries[i].Config;
                if (KeyPressed(a.Positive, keys) || KeyPressed(a.AltPositive, keys)
                    || KeyPressed(a.Negative, keys) || KeyPressed(a.AltNegative, keys))
                    return true;
            }
            return false;
        }

        static bool KeyPressed(string key, bool[] keys)
        {
            if (string.IsNullOrEmpty(key)) return false;
            var code = KeyNames.Parse(key);
            return code != KeyCode.None && keys[(int)code];
        }

        public static void ResetInputAxes()
        {
            foreach (var entries in s_Axes.Values)
                foreach (var state in entries) state.Value = 0f;
        }

        public static string[] GetJoystickNames()
        {
            CheckEnabled();
            var names = new string[Gamepads.Attached.Count];
            for (int i = 0; i < names.Length; i++) names[i] = Gamepads.Attached[i].Name;
            return names;
        }

        public static bool anyKey
        {
            get
            {
                CheckEnabled();
                foreach (var k in s_Keys) if (k) return true;
                return false;
            }
        }

        public static bool anyKeyDown { get { CheckEnabled(); return s_AnyKeyDown; } }
        public static string inputString { get { CheckEnabled(); return s_InputString; } }
        public static Vector3 mousePosition { get { MainThreadCheck.Check("get_mousePosition"); CheckEnabled(); return s_MousePosition; } }
        public static Vector3 mousePositionDelta { get { CheckEnabled(); return s_MouseDelta; } }
        public static Vector2 mouseScrollDelta { get { CheckEnabled(); return s_Scroll; } }
        [Unbound.EditorFaithful("measured: tests/projects/gamepad (the Editor always has a mouse)")]
        public static bool mousePresent => true;
        public static bool simulateMouseWithTouches { get; set; } = true;
        public static bool touchSupported => ProjectInfo.IsAndroidPlayer || ProjectInfo.IsIosPlayer || OperatingSystem.IsIOS() || SimulateTouchWithMouse;
        public static bool multiTouchEnabled { get; set; } = true;
        [Unbound.EditorFaithful("measured: tests/projects/gamepad")]
        public static bool touchPressureSupported { get { if (Compat.MacPenMeasured) MainThreadCheck.Check("get_touchPressureSupported"); return false; } }
        [Unbound.EditorFaithful("measured: tests/projects/gamepad")]
        public static bool stylusTouchSupported { get { if (Compat.MacPenMeasured) MainThreadCheck.Check("get_stylusTouchSupported"); return false; } }
        public static int touchCount => s_Touches.Count;
        public static Touch[] touches => s_Touches.Count == 0 ? Array.Empty<Touch>() : s_Touches.ToArray();

        static int s_IosPrimaryFingerId = -1;

        internal static void SetIosTouches(ReadOnlySpan<Touch> touches)
        {
            s_Touches.Clear();
            if (multiTouchEnabled)
            {
                int firstLiving = -1;
                for (int i = 0; i < touches.Length; i++)
                {
                    s_Touches.Add(touches[i]);
                    if (firstLiving < 0 && touches[i].phase is not (TouchPhase.Ended or TouchPhase.Canceled))
                        firstLiving = touches[i].fingerId;
                }
                s_IosPrimaryFingerId = firstLiving;
            }
            else
            {
                bool matched = false;
                if (s_IosPrimaryFingerId >= 0)
                {
                    for (int i = 0; i < touches.Length; i++)
                    {
                        if (touches[i].fingerId == s_IosPrimaryFingerId)
                        {
                            s_Touches.Add(touches[i]);
                            if (touches[i].phase is TouchPhase.Ended or TouchPhase.Canceled)
                                s_IosPrimaryFingerId = -1;
                            matched = true;
                            break;
                        }
                    }
                    if (!matched) s_IosPrimaryFingerId = -1;
                }
                if (!matched && s_IosPrimaryFingerId < 0)
                {
                    for (int i = 0; i < touches.Length; i++)
                    {
                        if (touches[i].phase == TouchPhase.Began)
                        {
                            s_Touches.Add(touches[i]);
                            s_IosPrimaryFingerId = touches[i].fingerId;
                            break;
                        }
                    }
                }
            }

            const int mouse0 = (int)KeyCode.Mouse0;
            bool wasDown = s_Keys[mouse0];
            s_AnyKeyDown = false;
            s_KeysDown[mouse0] = false;
            s_KeysUp[mouse0] = false;
            s_MouseDelta = Vector3.zero;

            if (!simulateMouseWithTouches)
            {
                if (wasDown)
                {
                    s_Keys[mouse0] = false;
                    s_Held[mouse0] = false;
                    s_KeysUp[mouse0] = true;
                    NativeInput.PushMobilePointer(new Vector2(s_MousePosition.x, s_MousePosition.y), Vector2.zero, leftPressed: false);
                }
                return;
            }

            int activeCount = s_Touches.Count;
            if (activeCount > 0)
            {
                // Pick the first still-active touch (Began/Moved/Stationary) as primary so lifting
                // finger 0 while finger 1 remains down keeps Mouse0 pressed seamlessly.
                int primaryIdx = -1;
                bool anyDown = false;
                for (int i = 0; i < activeCount; i++)
                {
                    var ph = s_Touches[i].phase;
                    if (ph is TouchPhase.Began or TouchPhase.Moved or TouchPhase.Stationary)
                    {
                        if (primaryIdx < 0) primaryIdx = i;
                        anyDown = true;
                    }
                }
                if (primaryIdx < 0) primaryIdx = 0;
                var primary = s_Touches[primaryIdx];
                var nextPos = new Vector3(primary.position.x, primary.position.y, 0f);
                s_PreviousMouse = s_MousePosition;
                if (anyDown)
                {
                    if (primary.phase != TouchPhase.Began)
                        s_MouseDelta = new Vector3(primary.deltaPosition.x, primary.deltaPosition.y, 0f);
                    s_MousePosition = nextPos;
                    s_Keys[mouse0] = true;
                    s_Held[mouse0] = true;
                    if (!wasDown)
                    {
                        s_KeysDown[mouse0] = true;
                        s_AnyKeyDown = true;
                    }
                    NativeInput.PushMobilePointer(primary.position, s_MouseDelta, leftPressed: true);
                }
                else
                {
                    s_MousePosition = nextPos;
                    s_Keys[mouse0] = false;
                    s_Held[mouse0] = false;
                    s_KeysUp[mouse0] = wasDown;
                    NativeInput.PushMobilePointer(primary.position, Vector2.zero, leftPressed: false);
                }
            }
            else if (wasDown)
            {
                s_Keys[mouse0] = false;
                s_Held[mouse0] = false;
                s_KeysUp[mouse0] = true;
                NativeInput.PushMobilePointer(new Vector2(s_MousePosition.x, s_MousePosition.y), Vector2.zero, leftPressed: false);
            }
        }

        public static Touch GetTouch(int index)
        {
            if (index < 0 || index >= s_Touches.Count)
                throw new ArgumentException("Index out of bounds.");
            return s_Touches[index];
        }

        [global::System.@ObsoleteAttribute("isGyroAvailable property is deprecated. Please use SystemInfo.supportsGyroscope instead.")] [Unbound.EditorFaithful("the desktop Editor has no gyroscope; measured: tests/projects/platform")]
        public static bool isGyroAvailable => false;
        [Unbound.EditorFaithful("the desktop Editor has no accelerometer; measured: tests/projects/platform")]
        public static Vector3 acceleration => Vector3.zero;
        [Unbound.EditorFaithful("the desktop Editor has no accelerometer")]
        public static int accelerationEventCount => 0;
        [Unbound.EditorFaithful("the desktop Editor has no accelerometer")]
        public static AccelerationEvent[] accelerationEvents => Array.Empty<AccelerationEvent>();
        public static AccelerationEvent GetAccelerationEvent(int index) => throw new ArgumentException("Index out of bounds.");
        public static DeviceOrientation deviceOrientation => DeviceOrientation.Unknown;
        // IME (legacy Input Manager). The window's input method state is polled from the host once
        // when its cached version changes (`ime-state`); the game's mode and candidate-window position go
        // to the window as a request (`ime-request`). Text the input method commits reaches
        // inputString through the frame's text. Without a window that reads the input method
        // (headless, a remote session) the answers stay "" and false, with one warning.
        static IMECompositionMode s_ImeCompositionMode = IMECompositionMode.Auto;
        static Vector2 s_CompositionCursorPos;
        static bool s_TextFieldInput;
        static bool s_InImguiRepaint;
        static bool s_TextFieldInputBeforeRepaint;
        static bool s_ImePolled;
        static int s_ImeFrame;
        static bool s_ImeHostFailed;
        static bool s_ImeAvailable;
        static bool s_ImeSilentUnavailable;
        static string s_Composition = "";
        static bool s_ImeSelected;
        static bool s_ImeWarned;
        static string s_ImeUnavailableReason;
        static bool s_HasSentImeRequest;
        static bool s_LastSentImeEnabled;
        static Vector2 s_LastSentImeCursorPos;

        /// <summary>The IME's host calls (method, JSON request) → JSON answer; tests replace it.</summary>
        static readonly Func<string, string, string> s_NativeImeHost = Native.Call;
        internal static Func<string, string, string> ImeHost = s_NativeImeHost;
        static ulong s_ImeHostVersion;
        static ulong? s_ImeReadVersion;
        internal static void UpdateImeVersion(ulong version) => s_ImeHostVersion = version;

        /// <summary>Unity: Auto (the default) enables IME input only while a text field is
        /// selected (<see cref="GUIUtility.textFieldInput"/>), On enables it, Off disables it. A
        /// focused UI Toolkit text field sets On and its blur sets Auto (tests/projects/textcommands);
        /// a focused IMGUI text field sets <c>GUIUtility.textFieldInput</c> during OnGUI.</summary>
        public static IMECompositionMode imeCompositionMode
        {
            get
            {
                if (Compat.ImeMainThreadChecked) MainThreadCheck.Check("get_imeCompositionMode");
                return s_ImeCompositionMode;
            }
            set
            {
                if (Compat.ImeMainThreadChecked) MainThreadCheck.Check("set_imeCompositionMode");
                SetImeCompositionMode(value, warn: true);
            }
        }

        /// <summary>The same mode as set by the engine's text fields (GUIUtility): no warning.</summary>
        internal static void SetImeCompositionMode(IMECompositionMode value, bool warn)
        {
            if (s_ImeCompositionMode == value) return;
            s_ImeCompositionMode = value;
            SendImeRequest(warn);
        }

        /// <summary>Whether a focused IMGUI text field requested text input in the current frame
        /// (<see cref="GUIUtility.textFieldInput"/>); controls IME activation under
        /// <see cref="IMECompositionMode.Auto"/>.</summary>
        internal static bool TextFieldInput => s_TextFieldInput;

        internal static void SetTextFieldInput(bool value)
        {
            if (s_TextFieldInput == value) return;
            s_TextFieldInput = value;
            if (!s_InImguiRepaint && s_ImeCompositionMode == IMECompositionMode.Auto)
                SendImeRequest(warn: false);
        }

        /// <summary>On Linux 6000.0 (tests/projects/linuxime), resets
        /// <see cref="GUIUtility.textFieldInput"/> before an IMGUI Repaint pass while deferring
        /// host <c>ime-request</c> updates until <see cref="EndImguiRepaint"/> so steady-state
        /// focused text fields emit zero redundant requests. macOS and unmeasured release families
        /// keep <see cref="GUIUtility.textFieldInput"/> unchanged across Repaint.</summary>
        internal static void BeginImguiRepaint()
        {
            if (!Compat.LinuxImeMeasured) return;
            s_InImguiRepaint = true;
            s_TextFieldInputBeforeRepaint = s_TextFieldInput;
            s_TextFieldInput = false;
        }

        /// <summary>Flushes any <see cref="IMECompositionMode.Auto"/> IME request change after an
        /// IMGUI Repaint pass on Linux 6000.0.</summary>
        internal static void EndImguiRepaint()
        {
            if (!s_InImguiRepaint) return;
            s_InImguiRepaint = false;
            if (s_TextFieldInput != s_TextFieldInputBeforeRepaint && s_ImeCompositionMode == IMECompositionMode.Auto)
                SendImeRequest(warn: false);
        }

        public static string compositionString
        {
            get
            {
                if (Compat.ImeMainThreadChecked) MainThreadCheck.Check("get_compositionString");
                PollIme();
                WarnIfImeUnavailable();
                return s_Composition;
            }
        }

        /// <summary>The IME composition for the engine's own polling (InputForUI, Input System): no warning.</summary>
        internal static string CompositionString
        {
            get
            {
                PollIme();
                return s_Composition;
            }
        }

        /// <summary>Whether the user's keyboard input source is configured for IME input
        /// (on macOS 6000.0, Carbon TIS input-source type != keyboard layout; on Linux X11 6000.0,
        /// false matching the Linux Editor; elsewhere follows host availability).</summary>
        public static bool imeIsSelected
        {
            get
            {
                if (Compat.ImeMainThreadChecked) MainThreadCheck.Check("get_imeIsSelected");
                PollIme();
                WarnIfImeUnavailable();
                return s_ImeSelected;
            }
        }

        /// <summary>Whether a windowed host IME backend is attached (false in headless/batchmode
        /// or without a host window).</summary>
        internal static bool ImeAvailable
        {
            get
            {
                PollIme();
                return s_ImeAvailable;
            }
        }

        /// <summary>The IME selection state for the engine's own polling (Input System): no warning.</summary>
        internal static bool ImeSelectedInternal
        {
            get
            {
                PollIme();
                return s_ImeSelected;
            }
        }

        /// <summary>Where the input method opens its windows, in window pixels from the top left.</summary>
        public static Vector2 compositionCursorPos
        {
            get
            {
                if (Compat.ImeMainThreadChecked) MainThreadCheck.Check("get_compositionCursorPos");
                return s_CompositionCursorPos;
            }
            set
            {
                if (Compat.ImeMainThreadChecked) MainThreadCheck.Check("set_compositionCursorPos");
                SetCompositionCursorPos(value, warn: true);
            }
        }

        /// <summary>The same position as set by the engine's text fields (GUIUtility): no warning.</summary>
        internal static void SetCompositionCursorPos(Vector2 value, bool warn)
        {
            if (s_CompositionCursorPos.x.Equals(value.x) && s_CompositionCursorPos.y.Equals(value.y)) return;
            s_CompositionCursorPos = value;
            SendImeRequest(warn);
        }

        /// <summary>Reads the host's IME state when its cached version changes.</summary>
        static void PollIme()
        {
            int frame = Time.frameCount;
            if (ImeHost == s_NativeImeHost ? s_ImeReadVersion == s_ImeHostVersion : s_ImePolled && s_ImeFrame == frame) return;
            s_ImeReadVersion = s_ImeHostVersion;
            s_ImePolled = true;
            s_ImeFrame = frame;
            s_ImeAvailable = false;
            s_ImeSilentUnavailable = false;
            s_Composition = "";
            s_ImeSelected = false;
            if (s_ImeHostFailed) return;
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(ImeHost("ime-state", "{}"));
                var root = document.RootElement;
                if (!root.GetProperty("available").GetBoolean())
                {
                    s_ImeSilentUnavailable = root.TryGetProperty("silent", out var silent) && silent.GetBoolean();
                    s_ImeUnavailableReason = "composition is unsupported until an Editor reference with a configured input method is available";
                    return;
                }
                string composition = root.GetProperty("composition").GetString() ?? "";
                bool selected = root.GetProperty("selected").GetBoolean();
                s_ImeAvailable = true;
                s_Composition = composition;
                s_ImeSelected = selected;
            }
            catch (Exception e)
            {
                s_ImeHostFailed = true;
                s_ImeUnavailableReason = "the host's IME state is not read: " + e.Message;
            }
        }

        /// <summary>Hands the game's IME mode and position to the window (applied after the frame).</summary>
        static void SendImeRequest(bool warn)
        {
            if (!s_ImeHostFailed)
            {
                bool enabled = s_ImeCompositionMode == IMECompositionMode.On
                    || (s_ImeCompositionMode == IMECompositionMode.Auto && s_TextFieldInput);
                if (!s_HasSentImeRequest || s_LastSentImeEnabled != enabled
                    || !s_LastSentImeCursorPos.x.Equals(s_CompositionCursorPos.x)
                    || !s_LastSentImeCursorPos.y.Equals(s_CompositionCursorPos.y))
                {
                    s_HasSentImeRequest = true;
                    s_LastSentImeEnabled = enabled;
                    s_LastSentImeCursorPos = s_CompositionCursorPos;
                    string json = "{\"enabled\":" + (enabled ? "true" : "false") + ",\"position\":["
                        + ImeCoordinate(s_CompositionCursorPos.x) + "," + ImeCoordinate(s_CompositionCursorPos.y) + "]}";
                    try
                    {
                        ImeHost("ime-request", json);
                    }
                    catch (Exception e)
                    {
                        s_ImeHostFailed = true;
                        s_ImeAvailable = false;
                        s_ImeSilentUnavailable = false;
                        s_Composition = "";
                        s_ImeSelected = false;
                        s_ImeUnavailableReason = "the host takes no IME request: " + e.Message;
                    }
                }
            }
            PollIme();
            if (warn) WarnIfImeUnavailable();
        }

        /// <summary>A coordinate as a JSON number; a non-finite one goes as 0 (Unbound's choice,
        /// unmeasured).</summary>
        static string ImeCoordinate(float v) =>
            float.IsFinite(v) ? v.ToString("R", System.Globalization.CultureInfo.InvariantCulture) : "0";

        static void WarnIfImeUnavailable()
        {
            if (s_ImeAvailable || s_ImeSilentUnavailable || s_ImeWarned) return;
            s_ImeWarned = true;
            Debug.LogWarning("Unbound: IME input is not available (" + s_ImeUnavailableReason
                + "): Input.compositionString stays \"\" and Input.imeIsSelected false");
        }

        /// <summary>Forgets the IME state and restores the host calls, for tests.</summary>
        internal static void ResetIme()
        {
            s_ImeCompositionMode = IMECompositionMode.Auto;
            s_CompositionCursorPos = default;
            s_TextFieldInput = false;
            s_InImguiRepaint = false;
            s_TextFieldInputBeforeRepaint = false;
            s_ImePolled = false;
            s_ImeFrame = 0;
            s_ImeHostFailed = false;
            s_ImeAvailable = false;
            s_ImeSilentUnavailable = false;
            s_Composition = "";
            s_ImeSelected = false;
            s_ImeWarned = false;
            s_ImeUnavailableReason = null;
            s_HasSentImeRequest = false;
            s_LastSentImeEnabled = false;
            s_LastSentImeCursorPos = default;
            ImeHost = s_NativeImeHost;
            s_ImeReadVersion = null;
            s_ImeHostVersion = 0;
        }
        public static bool backButtonLeavesApp { get; set; }
        public static bool compensateSensors { get; set; } = true;
        public static LocationService location { get; } = new LocationService();
        public static Compass compass { get; } = new Compass();
        public static Gyroscope gyro { get; } = new Gyroscope(0);

        [Obsolete("eatKeyPressOnTextFieldFocus property is deprecated, and only provided to support legacy behavior.")]
        public static bool eatKeyPressOnTextFieldFocus { get; set; }
    }

    public partial struct AccelerationEvent
    {
        internal float x, y, z;
        internal float m_TimeDelta;
        public Vector3 acceleration => new Vector3(x, y, z);
        public float deltaTime => m_TimeDelta;
    }

    [Unbound.EditorFaithful("the desktop Editor has no location service: measured: tests/projects/platform")]
    public partial class LocationService
    {
        public bool isEnabledByUser => false;
        public LocationServiceStatus status => LocationServiceStatus.Stopped;
        public LocationInfo lastData => default;
        public void Start() { }
        public void Start(float desiredAccuracyInMeters) { }
        public void Start(float desiredAccuracyInMeters, float updateDistanceInMeters) { }
        public void Stop() { }
    }

    /// <summary>A copied location sample. The desktop service still returns an empty sample.</summary>
    public partial struct LocationInfo
    {
        internal double m_Timestamp;
        internal float m_Latitude;
        internal float m_Longitude;
        internal float m_Altitude;
        internal float m_HorizontalAccuracy;
        internal float m_VerticalAccuracy;

        public float latitude => m_Latitude;
        public float longitude => m_Longitude;
        public float altitude => m_Altitude;
        public float horizontalAccuracy => m_HorizontalAccuracy;
        public float verticalAccuracy => m_VerticalAccuracy;
        public double timestamp => m_Timestamp;
    }

    public enum LocationServiceStatus
    {
        Stopped = 0,
        Initializing = 1,
        Running = 2,
        Failed = 3,
    }

    [Unbound.EditorFaithful("the desktop Editor has no compass: measured: tests/projects/platform")]
    public partial class Compass
    {
        public float magneticHeading => 0f;
        public float trueHeading => 0f;
        public float headingAccuracy => 0f;
        public Vector3 rawVector => Vector3.zero;
        public double timestamp => 0;
        public bool enabled { get; set; }
    }

    [Unbound.EditorFaithful("the desktop Editor has no gyroscope: measured: tests/projects/platform")]
    public partial class Gyroscope
    {
        internal Gyroscope(int index) { }

        public Vector3 rotationRate => Vector3.zero;
        public Vector3 rotationRateUnbiased => Vector3.zero;
        public Vector3 gravity => new Vector3(0, -1, 0);
        public Vector3 userAcceleration => Vector3.zero;
        public Quaternion attitude => Quaternion.identity;
        public bool enabled { get; set; }
        public float updateInterval { get; set; } = 0.1f;
    }
}

namespace Unbound.Runtime
{
    /// <summary>Zero-allocation multi-touch state machine shared by mobile hosts and tests.
    /// Tracks active fingers in stable insertion order, enforces <see cref="UnityEngine.Input.multiTouchEnabled"/>,
    /// preserves <c>rawPosition</c> and per-frame <c>deltaPosition</c>, increments <c>tapCount</c> on quick
    /// successive taps, keeps unmoved fingers in <see cref="UnityEngine.TouchPhase.Stationary"/>, and
    /// defers same-frame <c>Ended</c>/<c>Canceled</c> events to the following frame so fast taps always
    /// deliver both <c>Began</c> and <c>Ended</c> to scripts and <c>EventSystem</c>.</summary>
    internal sealed class MobileTouchTracker
    {
        public const int MaxTouches = 16;
        const double MultiTapWindowSeconds = 0.35;

        struct Slot
        {
            public int FingerId;
            public UnityEngine.Vector2 Position;
            public UnityEngine.Vector2 RawPosition;
            public UnityEngine.Vector2 DeltaPosition;
            public float DeltaTime;
            public int TapCount;
            public UnityEngine.TouchPhase Phase;
            public byte DeferredEnd; // 0 = none, 3 = Ended, 4 = Canceled
            public UnityEngine.Vector2 DeferredPosition;
            public float Pressure;
            public float MaxPressure;
            public float Radius;
            public float RadiusVariance;
            public UnityEngine.TouchType Type;
            public bool BeganThisFrame;
        }

        readonly Slot[] m_Slots = new Slot[MaxTouches];
        int m_Count;
        double m_Clock;
        float m_LastDt = 1f / 60f;
        double m_LastTapTime = -10.0;
        UnityEngine.Vector2 m_LastTapPos;
        int m_LastTapCount;

        public void Reset()
        {
            m_Count = 0;
            m_Clock = 0.0;
            m_LastDt = 1f / 60f;
            m_LastTapTime = -10.0;
            m_LastTapPos = UnityEngine.Vector2.zero;
            m_LastTapCount = 0;
        }

        /// <summary>Advances active touches to a new frame: removes previously ended touches,
        /// promotes deferred same-frame releases to <c>Ended</c>/<c>Canceled</c>, and transitions
        /// living touches to <c>Stationary</c> with zero delta.</summary>
        public void BeginFrame(float dt)
        {
            float clampedDt = dt > 0f && float.IsFinite(dt) ? dt : (1f / 60f);
            m_LastDt = clampedDt;
            m_Clock += clampedDt;

            int write = 0;
            for (int read = 0; read < m_Count; read++)
            {
                var slot = m_Slots[read];
                if (slot.Phase is UnityEngine.TouchPhase.Ended or UnityEngine.TouchPhase.Canceled)
                    continue;

                if (slot.DeferredEnd != 0)
                {
                    slot.DeltaPosition = slot.DeferredPosition - slot.Position;
                    slot.Position = slot.DeferredPosition;
                    slot.DeltaTime = clampedDt;
                    slot.Phase = slot.DeferredEnd == 4 ? UnityEngine.TouchPhase.Canceled : UnityEngine.TouchPhase.Ended;
                    slot.DeferredEnd = 0;
                    slot.BeganThisFrame = false;
                }
                else
                {
                    slot.DeltaPosition = UnityEngine.Vector2.zero;
                    slot.DeltaTime = clampedDt;
                    slot.Phase = UnityEngine.TouchPhase.Stationary;
                    slot.BeganThisFrame = false;
                }
                m_Slots[write++] = slot;
            }
            m_Count = write;
        }

        /// <summary>Applies a raw platform touch event (Unity bottom-left pixel coordinates).</summary>
        public void PushEvent(
            int fingerId,
            UnityEngine.TouchPhase phase,
            UnityEngine.Vector2 position,
            bool multiTouchEnabled,
            int nativeTapCount = 0,
            float pressure = 1f,
            float maxPressure = 1f,
            float radius = 0f,
            float radiusVariance = 0f,
            UnityEngine.TouchType type = UnityEngine.TouchType.Direct)
        {
            int idx = FindSlot(fingerId);
            if (idx < 0)
            {
                if (phase is UnityEngine.TouchPhase.Ended or UnityEngine.TouchPhase.Canceled)
                    return;
                if (!multiTouchEnabled && m_Count > 0)
                    return;
                if (m_Count >= MaxTouches)
                    return;

                int tapCount = ComputeTapCount(position, nativeTapCount);
                m_Slots[m_Count++] = new Slot
                {
                    FingerId = fingerId,
                    Position = position,
                    RawPosition = position,
                    DeltaPosition = UnityEngine.Vector2.zero,
                    DeltaTime = m_LastDt,
                    TapCount = tapCount,
                    Phase = UnityEngine.TouchPhase.Began,
                    DeferredEnd = 0,
                    DeferredPosition = position,
                    Pressure = pressure,
                    MaxPressure = maxPressure,
                    Radius = radius,
                    RadiusVariance = radiusVariance,
                    Type = type,
                    BeganThisFrame = true,
                };
                return;
            }

            ref var cur = ref m_Slots[idx];
            if (phase == UnityEngine.TouchPhase.Began)
            {
                int tapCount = ComputeTapCount(position, nativeTapCount);
                cur.Position = position;
                cur.RawPosition = position;
                cur.DeltaPosition = UnityEngine.Vector2.zero;
                cur.DeltaTime = m_LastDt;
                cur.TapCount = tapCount;
                cur.Phase = UnityEngine.TouchPhase.Began;
                cur.DeferredEnd = 0;
                cur.DeferredPosition = position;
                cur.Pressure = pressure;
                cur.MaxPressure = maxPressure;
                cur.Radius = radius;
                cur.RadiusVariance = radiusVariance;
                cur.Type = type;
                cur.BeganThisFrame = true;
                return;
            }

            if (phase is UnityEngine.TouchPhase.Ended or UnityEngine.TouchPhase.Canceled)
            {
                if (cur.BeganThisFrame)
                {
                    cur.DeferredEnd = phase == UnityEngine.TouchPhase.Canceled ? (byte)4 : (byte)3;
                    cur.DeferredPosition = position;
                }
                else
                {
                    cur.DeltaPosition += position - cur.Position;
                    cur.Position = position;
                    cur.Phase = phase;
                }
                return;
            }

            // Moved / Stationary
            if (cur.DeferredEnd != 0 || cur.Phase is UnityEngine.TouchPhase.Ended or UnityEngine.TouchPhase.Canceled)
                return;

            var delta = position - cur.Position;
            cur.DeltaPosition += delta;
            cur.Position = position;
            cur.Pressure = pressure;
            cur.MaxPressure = maxPressure;
            cur.Radius = radius;
            cur.RadiusVariance = radiusVariance;
            if (!cur.BeganThisFrame && cur.DeltaPosition.sqrMagnitude > 0f)
                cur.Phase = UnityEngine.TouchPhase.Moved;
        }

        /// <summary>Writes the current frame's touches into <paramref name="destination"/> and
        /// returns the count written (respecting <paramref name="multiTouchEnabled"/>).</summary>
        public int CopyTo(Span<UnityEngine.Touch> destination, bool multiTouchEnabled)
        {
            int limit = Math.Min(m_Count, destination.Length);
            if (!multiTouchEnabled && limit > 1)
                limit = 1;
            for (int i = 0; i < limit; i++)
            {
                ref readonly var s = ref m_Slots[i];
                destination[i] = new UnityEngine.Touch
                {
                    fingerId = s.FingerId,
                    position = s.Position,
                    rawPosition = s.RawPosition,
                    deltaPosition = s.DeltaPosition,
                    deltaTime = s.DeltaTime,
                    tapCount = s.TapCount,
                    phase = s.Phase,
                    type = s.Type,
                    pressure = s.Pressure,
                    maximumPossiblePressure = s.MaxPressure,
                    radius = s.Radius,
                    radiusVariance = s.RadiusVariance,
                };
            }
            return limit;
        }

        int FindSlot(int fingerId)
        {
            for (int i = 0; i < m_Count; i++)
                if (m_Slots[i].FingerId == fingerId)
                    return i;
            return -1;
        }

        int ComputeTapCount(UnityEngine.Vector2 position, int nativeTapCount)
        {
            if (nativeTapCount > 0)
            {
                m_LastTapTime = m_Clock;
                m_LastTapPos = position;
                m_LastTapCount = nativeTapCount;
                return nativeTapCount;
            }
            float radius = Math.Max(48f, UnityEngine.Screen.dpi * 0.35f);
            bool withinTime = (m_Clock - m_LastTapTime) <= MultiTapWindowSeconds;
            bool withinDist = (position - m_LastTapPos).sqrMagnitude <= radius * radius;
            if (withinTime && withinDist && m_LastTapCount > 0)
                m_LastTapCount++;
            else
                m_LastTapCount = 1;
            m_LastTapTime = m_Clock;
            m_LastTapPos = position;
            return m_LastTapCount;
        }
    }

    /// <summary>Key names of the Input Manager ("a", "left shift", "mouse 0", "joystick button 1").</summary>
    internal static class KeyNames
    {
        static readonly Dictionary<string, UnityEngine.KeyCode> s_ByName = Build();

        static Dictionary<string, UnityEngine.KeyCode> Build()
        {
            var map = new Dictionary<string, UnityEngine.KeyCode>(StringComparer.OrdinalIgnoreCase);
            foreach (UnityEngine.KeyCode code in Enum.GetValues(typeof(UnityEngine.KeyCode)))
                map[code.ToString()] = code;
            for (char c = 'a'; c <= 'z'; c++) map[c.ToString()] = (UnityEngine.KeyCode)c;
            for (int i = 0; i <= 9; i++)
            {
                map[i.ToString()] = UnityEngine.KeyCode.Alpha0 + i;
                map[$"[{i}]"] = UnityEngine.KeyCode.Keypad0 + i;
            }
            for (int i = 0; i <= 6; i++) map[$"mouse {i}"] = UnityEngine.KeyCode.Mouse0 + i;
            for (int i = 1; i <= 15; i++) map[$"f{i}"] = UnityEngine.KeyCode.F1 + (i - 1);
            for (int i = 0; i < 20; i++)
            {
                map[$"joystick button {i}"] = UnityEngine.KeyCode.JoystickButton0 + i;
                for (int j = 1; j <= 8; j++) map[$"joystick {j} button {i}"] = UnityEngine.KeyCode.Joystick1Button0 + (j - 1) * 20 + i;
            }
            void Add(string name, UnityEngine.KeyCode code) => map[name] = code;
            Add("space", UnityEngine.KeyCode.Space); Add("return", UnityEngine.KeyCode.Return); Add("enter", UnityEngine.KeyCode.KeypadEnter);
            Add("escape", UnityEngine.KeyCode.Escape); Add("backspace", UnityEngine.KeyCode.Backspace); Add("tab", UnityEngine.KeyCode.Tab);
            Add("delete", UnityEngine.KeyCode.Delete); Add("insert", UnityEngine.KeyCode.Insert); Add("home", UnityEngine.KeyCode.Home);
            Add("end", UnityEngine.KeyCode.End); Add("page up", UnityEngine.KeyCode.PageUp); Add("page down", UnityEngine.KeyCode.PageDown);
            Add("up", UnityEngine.KeyCode.UpArrow); Add("down", UnityEngine.KeyCode.DownArrow); Add("left", UnityEngine.KeyCode.LeftArrow); Add("right", UnityEngine.KeyCode.RightArrow);
            Add("left shift", UnityEngine.KeyCode.LeftShift); Add("right shift", UnityEngine.KeyCode.RightShift);
            Add("left ctrl", UnityEngine.KeyCode.LeftControl); Add("right ctrl", UnityEngine.KeyCode.RightControl);
            Add("left alt", UnityEngine.KeyCode.LeftAlt); Add("right alt", UnityEngine.KeyCode.RightAlt);
            Add("left cmd", UnityEngine.KeyCode.LeftCommand); Add("right cmd", UnityEngine.KeyCode.RightCommand);
            Add("caps lock", UnityEngine.KeyCode.CapsLock); Add("numlock", UnityEngine.KeyCode.Numlock);
            Add("-", UnityEngine.KeyCode.Minus); Add("=", UnityEngine.KeyCode.Equals); Add("[", UnityEngine.KeyCode.LeftBracket); Add("]", UnityEngine.KeyCode.RightBracket);
            Add(";", UnityEngine.KeyCode.Semicolon); Add("'", UnityEngine.KeyCode.Quote); Add(",", UnityEngine.KeyCode.Comma); Add(".", UnityEngine.KeyCode.Period);
            Add("/", UnityEngine.KeyCode.Slash); Add("\\", UnityEngine.KeyCode.Backslash); Add("`", UnityEngine.KeyCode.BackQuote);
            return map;
        }

        internal static UnityEngine.KeyCode Parse(string name) =>
            name != null && s_ByName.TryGetValue(name.Trim(), out var code) ? code : UnityEngine.KeyCode.None;
    }
}
