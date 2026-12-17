using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;

namespace Unbound.Runtime
{
    /// <summary>
    /// Opt-in, zero-overhead-when-disabled managed stage profiler emitting
    /// <c>[UNBOUND_STAGE]</c> lines aligned with the native Rust stage profiler.
    /// </summary>
    internal static class StageProfile
    {
        internal const string EnvVar = "UNBOUND_STAGE_PROFILE";
        internal const string CliFlag = "--unbound-stage-profile";

        static readonly bool s_DefaultEnabled = DetectEnabled();
        static readonly long s_LocalEpochTicks = Stopwatch.GetTimestamp();
        static readonly double s_TicksToMs = 1000.0 / Stopwatch.Frequency;

        static bool s_Enabled = s_DefaultEnabled;
        static Action<string> s_TestSink;

        /// <summary>Whether stage profiling is active for this run.</summary>
        internal static bool IsEnabled
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => s_Enabled;
        }

        internal static bool ParseFlagValue(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            var trimmed = value.Trim();
            return trimmed == "1"
                || string.Equals(trimmed, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "yes", StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, "on", StringComparison.OrdinalIgnoreCase);
        }

        static bool DetectEnabled()
        {
            try
            {
                if (ParseFlagValue(Environment.GetEnvironmentVariable(EnvVar)))
                    return true;
                var args = Environment.GetCommandLineArgs();
                if (args != null)
                {
                    for (int i = 0; i < args.Length; i++)
                    {
                        if (string.Equals(args[i], CliFlag, StringComparison.Ordinal))
                            return true;
                    }
                }
            }
            catch
            {
                // Ignore restricted environment/CLI access.
            }
            return false;
        }

        internal readonly struct CounterSnapshot
        {
            internal readonly ulong PsoCount;
            internal readonly ulong PsoUs;
            internal readonly ulong TexCount;
            internal readonly ulong TexUs;
            internal readonly ulong MeshCount;
            internal readonly ulong MeshUs;
            internal readonly double NativeTimeMs;
            internal readonly bool HasNativeTime;

            internal CounterSnapshot(
                ulong psoCount,
                ulong psoUs,
                ulong texCount,
                ulong texUs,
                ulong meshCount,
                ulong meshUs,
                double nativeTimeMs,
                bool hasNativeTime)
            {
                PsoCount = psoCount;
                PsoUs = psoUs;
                TexCount = texCount;
                TexUs = texUs;
                MeshCount = meshCount;
                MeshUs = meshUs;
                NativeTimeMs = nativeTimeMs;
                HasNativeTime = hasNativeTime;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static long BeginTimestamp() => s_Enabled ? Stopwatch.GetTimestamp() : 0L;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static double ElapsedMsSince(long startTicks)
        {
            if (startTicks == 0L) return 0.0;
            long delta = Stopwatch.GetTimestamp() - startTicks;
            return delta > 0 ? delta * s_TicksToMs : 0.0;
        }

        static double LocalElapsedMs()
        {
            long delta = Stopwatch.GetTimestamp() - s_LocalEpochTicks;
            return delta > 0 ? delta * s_TicksToMs : 0.0;
        }

        internal static CounterSnapshot SnapshotCounters(bool syncWatermark)
        {
            if (!s_Enabled) return default;
            if (!Native.IsReady && Native.CallOverride == null) return default;
            try
            {
                string reply = Native.Call("stage-profile-counters", syncWatermark ? "sync" : "");
                if (!string.IsNullOrEmpty(reply))
                    return ParseCounters(reply);
            }
            catch
            {
                // Native RPC unavailable (for example unit test stubs); fall back cleanly to local clock/zeros.
            }
            return default;
        }

        internal static CounterSnapshot ParseCounters(string text)
        {
            ulong psoCount = 0, psoUs = 0, texCount = 0, texUs = 0, meshCount = 0, meshUs = 0;
            double nativeTimeMs = 0.0;
            bool hasNativeTime = false;
            if (string.IsNullOrEmpty(text)) return default;

            int i = 0;
            int len = text.Length;
            while (i < len)
            {
                while (i < len && char.IsWhiteSpace(text[i])) i++;
                if (i >= len) break;
                int start = i;
                while (i < len && !char.IsWhiteSpace(text[i])) i++;
                ReadOnlySpan<char> token = text.AsSpan(start, i - start);
                int eq = token.IndexOf('=');
                if (eq <= 0 || eq + 1 >= token.Length) continue;
                ReadOnlySpan<char> key = token.Slice(0, eq);
                ReadOnlySpan<char> val = token.Slice(eq + 1);
                if (key.SequenceEqual("pso_count")) ulong.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out psoCount);
                else if (key.SequenceEqual("pso_us")) ulong.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out psoUs);
                else if (key.SequenceEqual("tex_count")) ulong.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out texCount);
                else if (key.SequenceEqual("tex_us")) ulong.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out texUs);
                else if (key.SequenceEqual("mesh_count")) ulong.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out meshCount);
                else if (key.SequenceEqual("mesh_us")) ulong.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out meshUs);
                else if (key.SequenceEqual("t_ms") && double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedTime))
                {
                    nativeTimeMs = parsedTime;
                    hasNativeTime = true;
                }
            }
            return new CounterSnapshot(psoCount, psoUs, texCount, texUs, meshCount, meshUs, nativeTimeMs, hasNativeTime);
        }

        internal static string SanitizeToken(string value)
        {
            if (string.IsNullOrEmpty(value)) return "unknown";
            bool needsSanitize = false;
            for (int i = 0; i < value.Length; i++)
            {
                if (char.IsWhiteSpace(value[i]))
                {
                    needsSanitize = true;
                    break;
                }
            }
            if (!needsSanitize) return value;
            var chars = value.ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                if (char.IsWhiteSpace(chars[i])) chars[i] = '_';
            }
            return new string(chars);
        }

        internal static string BundleBasename(string pathOrDescription)
        {
            if (string.IsNullOrEmpty(pathOrDescription)) return "unknown";
            string name = pathOrDescription;
            int query = name.IndexOf('?');
            if (query >= 0) name = name.Substring(0, query);
            try
            {
                string fileName = Path.GetFileName(name.TrimEnd('/', '\\'));
                if (!string.IsNullOrEmpty(fileName)) name = fileName;
            }
            catch
            {
                // Keep original description if it contains non-path characters.
            }
            return SanitizeToken(name);
        }

        internal static void EmitPhase(string phase, double durMs, string extra = null)
        {
            if (!s_Enabled) return;
            var snap = SnapshotCounters(syncWatermark: false);
            double tMs = snap.HasNativeTime ? snap.NativeTimeMs : LocalElapsedMs();
            EmitLine(phase, tMs, durMs, extra);
        }

        internal static void EmitFirstSceneLoad(string sceneName, double durMs)
        {
            if (!s_Enabled) return;
            var snap = SnapshotCounters(syncWatermark: false);
            double tMs = snap.HasNativeTime ? snap.NativeTimeMs : LocalElapsedMs();
            string sceneToken = SanitizeToken(sceneName);
            EmitLine("first_scene_load", tMs, durMs, $"scene={sceneToken}");
        }

        internal static void EmitSceneLoad(
            string sceneName,
            UnityEngine.SceneManagement.LoadSceneMode mode,
            bool async,
            double durMs,
            CounterSnapshot before)
        {
            if (!s_Enabled) return;
            var after = SnapshotCounters(syncWatermark: false);
            double tMs = after.HasNativeTime ? after.NativeTimeMs : LocalElapsedMs();
            ulong psoDeltaCount = after.PsoCount >= before.PsoCount ? after.PsoCount - before.PsoCount : 0UL;
            ulong psoDeltaUs = after.PsoUs >= before.PsoUs ? after.PsoUs - before.PsoUs : 0UL;
            ulong texDeltaUs = after.TexUs >= before.TexUs ? after.TexUs - before.TexUs : 0UL;
            string extra = string.Create(
                CultureInfo.InvariantCulture,
                $"scene={SanitizeToken(sceneName)} mode={mode} async={(async ? 1 : 0)} pso_delta_count={psoDeltaCount} pso_delta_ms={psoDeltaUs / 1000.0:F2} tex_delta_ms={texDeltaUs / 1000.0:F2} pso_total_count={after.PsoCount} pso_total_ms={after.PsoUs / 1000.0:F2} tex_total_ms={after.TexUs / 1000.0:F2} mesh_total_ms={after.MeshUs / 1000.0:F2}");
            EmitLine("scene_load", tMs, durMs, extra);
        }

        internal static void EmitAssetBundleLoad(string bundlePathOrName, bool async, double durMs)
        {
            if (!s_Enabled) return;
            var snap = SnapshotCounters(syncWatermark: false);
            double tMs = snap.HasNativeTime ? snap.NativeTimeMs : LocalElapsedMs();
            string extra = $"bundle={BundleBasename(bundlePathOrName)} async={(async ? 1 : 0)}";
            EmitLine("assetbundle_load", tMs, durMs, extra);
        }

        static void EmitLine(string phase, double tMs, double durMs, string extra)
        {
            double safeT = double.IsFinite(tMs) && tMs >= 0.0 ? tMs : 0.0;
            double safeDur = double.IsFinite(durMs) && durMs >= 0.0 ? durMs : 0.0;
            string line = string.IsNullOrEmpty(extra)
                ? string.Create(CultureInfo.InvariantCulture, $"[UNBOUND_STAGE] phase={SanitizeToken(phase)} t_ms={safeT:F2} dur_ms={safeDur:F2}")
                : string.Create(CultureInfo.InvariantCulture, $"[UNBOUND_STAGE] phase={SanitizeToken(phase)} t_ms={safeT:F2} dur_ms={safeDur:F2} {extra}");
            var sink = s_TestSink;
            if (sink != null)
            {
                sink(line);
                return;
            }
            Native.Log((int)UnityEngine.LogType.Log, line);
        }

        internal static IDisposable OverrideForTests(bool enabled, Action<string> sink)
        {
            bool prevEnabled = s_Enabled;
            Action<string> prevSink = s_TestSink;
            s_Enabled = enabled;
            s_TestSink = sink;
            return new TestScope(prevEnabled, prevSink);
        }

        sealed class TestScope : IDisposable
        {
            readonly bool m_PrevEnabled;
            readonly Action<string> m_PrevSink;

            internal TestScope(bool prevEnabled, Action<string> prevSink)
            {
                m_PrevEnabled = prevEnabled;
                m_PrevSink = prevSink;
            }

            public void Dispose()
            {
                s_Enabled = m_PrevEnabled;
                s_TestSink = m_PrevSink;
            }
        }
    }
}
