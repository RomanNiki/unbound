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

        // Per-window frame breakdown accumulators (only updated when s_Enabled is true).
        static int s_FrameWindowCount;
        static long s_WindowTickTicks;
        static long s_WindowNativeSubmitTicks;
        static long s_CurrentFrameNativeSubmitTicks;
        static long s_WindowSrpTicks;
        static long s_WindowCamTicks;
        static long s_WindowOverlayTicks;
        static long s_WindowOverlayCollectTicks;
        static long s_WindowOverlaySpriteBatchTicks;
        static long s_WindowImguiTicks;
        static long s_WindowMeshUpTicks;
        static long s_WindowDeformUpTicks;
        static long s_WindowCanvasPrepTicks;
        static long s_CurSrpTicks;
        static long s_CurCamTicks;
        static long s_CurOverlayTicks;
        static long s_CurOverlayCollectTicks;
        static long s_CurOverlaySpriteBatchTicks;
        static long s_CurImguiTicks;
        static long s_CurMeshUpTicks;
        static long s_CurDeformUpTicks;
        static long s_CurCanvasPrepTicks;
        static double s_WindowScriptsMs;
        static double s_WindowPhysicsMs;
        static double s_WindowRenderMs;
        static double s_WindowAnimMs;
        static double s_WindowAudioMs;
        static double s_WindowUiMs;
        static double s_WindowWaitMs;
        static double s_WindowParticlesMs;
        static double s_WindowSkinningMs;
        static long s_WindowGcAllocBytes;
        static long s_WindowDraws;
        static long s_WindowSetPasses;
        static long s_WindowTris;
        static int s_LastGc0;
        static int s_LastGc1;
        static int s_LastGc2;
        static bool s_GcBaselineSet;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void AddNativeSubmitTicks(long ticks)
        {
            if (ticks > 0) s_CurrentFrameNativeSubmitTicks += ticks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void AddRenderPipelineTicks(long ticks, bool srp)
        {
            if (ticks <= 0) return;
            if (srp) s_CurSrpTicks += ticks;
            else s_CurCamTicks += ticks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void AddOverlayTicks(long ticks)
        {
            if (ticks > 0) s_CurOverlayTicks += ticks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void AddOverlayCollectTicks(long ticks)
        {
            if (ticks > 0) s_CurOverlayCollectTicks += ticks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void AddOverlaySpriteBatchTicks(long ticks)
        {
            if (ticks > 0) s_CurOverlaySpriteBatchTicks += ticks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void AddImguiTicks(long ticks)
        {
            if (ticks > 0) s_CurImguiTicks += ticks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void AddMeshUploadTicks(long ticks, bool deformNative)
        {
            if (ticks <= 0) return;
            if (deformNative) s_CurDeformUpTicks += ticks;
            else s_CurMeshUpTicks += ticks;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void AddCanvasPrepTicks(long ticks)
        {
            if (ticks > 0) s_CurCanvasPrepTicks += ticks;
        }

        internal static void RecordFrameEnd(long tickTicks)
        {
            if (!s_Enabled) return;
            if (!s_GcBaselineSet)
            {
                s_LastGc0 = GC.CollectionCount(0);
                s_LastGc1 = GC.CollectionCount(1);
                s_LastGc2 = GC.CollectionCount(2);
                s_GcBaselineSet = true;
            }
            s_FrameWindowCount++;
            s_WindowTickTicks += tickTicks;
            s_WindowNativeSubmitTicks += s_CurrentFrameNativeSubmitTicks;
            s_CurrentFrameNativeSubmitTicks = 0;
            s_WindowSrpTicks += s_CurSrpTicks;
            s_CurSrpTicks = 0;
            s_WindowCamTicks += s_CurCamTicks;
            s_CurCamTicks = 0;
            s_WindowOverlayTicks += s_CurOverlayTicks;
            s_CurOverlayTicks = 0;
            s_WindowOverlayCollectTicks += s_CurOverlayCollectTicks;
            s_CurOverlayCollectTicks = 0;
            s_WindowOverlaySpriteBatchTicks += s_CurOverlaySpriteBatchTicks;
            s_CurOverlaySpriteBatchTicks = 0;
            s_WindowImguiTicks += s_CurImguiTicks;
            s_CurImguiTicks = 0;
            s_WindowMeshUpTicks += s_CurMeshUpTicks;
            s_CurMeshUpTicks = 0;
            s_WindowDeformUpTicks += s_CurDeformUpTicks;
            s_CurDeformUpTicks = 0;
            s_WindowCanvasPrepTicks += s_CurCanvasPrepTicks;
            s_CurCanvasPrepTicks = 0;
            s_WindowScriptsMs += Profiling.ProfilerCore.LastScriptsMs;
            s_WindowPhysicsMs += Profiling.ProfilerCore.LastPhysicsMs;
            s_WindowRenderMs += Profiling.ProfilerCore.LastRenderingMs;
            s_WindowAnimMs += Profiling.ProfilerCore.LastAnimationMs;
            s_WindowAudioMs += Profiling.ProfilerCore.LastAudioMs;
            s_WindowUiMs += Profiling.ProfilerCore.LastUiMs;
            s_WindowWaitMs += Profiling.ProfilerCore.LastWaitMs;
            s_WindowParticlesMs += Profiling.ProfilerCore.LastParticlesMs;
            s_WindowSkinningMs += Profiling.ProfilerCore.LastSkinningMs;
            s_WindowGcAllocBytes += Profiling.ProfilerCore.LastGcAllocBytes;
            s_WindowDraws += Profiling.RenderStats.LastDraws;
            s_WindowSetPasses += Profiling.RenderStats.LastSetPasses;
            s_WindowTris += Profiling.RenderStats.LastTriangles;

            double totalMs = s_WindowTickTicks * s_TicksToMs;
            if (s_FrameWindowCount < 60 && (s_FrameWindowCount < 15 || totalMs < 2000.0))
                return;

            double n = s_FrameWindowCount;
            double avgTickMs = totalMs / n;
            double avgScripts = s_WindowScriptsMs / n;
            double avgPhysics = s_WindowPhysicsMs / n;
            double avgRenderTotal = s_WindowRenderMs / n;
            double avgPart = s_WindowParticlesMs / n;
            double avgSkin = s_WindowSkinningMs / n;
            double avgNativeSub = (s_WindowNativeSubmitTicks * s_TicksToMs) / n;
            double avgRenderCs = Math.Max(0.0, avgRenderTotal - avgPart - avgSkin - avgNativeSub);
            double avgAnim = s_WindowAnimMs / n;
            double avgUi = s_WindowUiMs / n;
            double avgAudio = s_WindowAudioMs / n;
            double avgWait = s_WindowWaitMs / n;
            double avgOther = Math.Max(0.0, avgTickMs - (avgScripts + avgPhysics + avgRenderTotal + avgAnim + avgUi + avgAudio + avgWait));
            double avgGcKb = (s_WindowGcAllocBytes / 1024.0) / n;
            double avgDraws = s_WindowDraws / n;
            double avgSetPass = s_WindowSetPasses / n;
            double avgTris = s_WindowTris / n;
            int gc0 = GC.CollectionCount(0);
            int gc1 = GC.CollectionCount(1);
            int gc2 = GC.CollectionCount(2);
            int dGc0 = gc0 - s_LastGc0;
            int dGc1 = gc1 - s_LastGc1;
            int dGc2 = gc2 - s_LastGc2;
            s_LastGc0 = gc0;
            s_LastGc1 = gc1;
            s_LastGc2 = gc2;

            double avgSrp = (s_WindowSrpTicks * s_TicksToMs) / n;
            double avgCam = (s_WindowCamTicks * s_TicksToMs) / n;
            double avgOv = (s_WindowOverlayTicks * s_TicksToMs) / n;
            double avgOvCol = (s_WindowOverlayCollectTicks * s_TicksToMs) / n;
            double avgOvSb = (s_WindowOverlaySpriteBatchTicks * s_TicksToMs) / n;
            double avgGui = (s_WindowImguiTicks * s_TicksToMs) / n;
            double avgMup = (s_WindowMeshUpTicks * s_TicksToMs) / n;
            double avgDup = (s_WindowDeformUpTicks * s_TicksToMs) / n;
            double avgCprep = (s_WindowCanvasPrepTicks * s_TicksToMs) / n;

            string extra = string.Create(
                CultureInfo.InvariantCulture,
                $"frames={s_FrameWindowCount} scripts_ms={avgScripts:F2} physics_ms={avgPhysics:F2} anim_ms={avgAnim:F2} part_ms={avgPart:F2} skin_ms={avgSkin:F2} ui_ms={avgUi:F2} audio_ms={avgAudio:F2} render_cs_ms={avgRenderCs:F2} render_rs_ms={avgNativeSub:F2} other_ms={avgOther:F2} srp_ms={avgSrp:F2} cam_ms={avgCam:F2} ov_ms={avgOv:F2} ov_col_ms={avgOvCol:F2} ov_sb_ms={avgOvSb:F2} gui_ms={avgGui:F2} mup_ms={avgMup:F2} dup_ms={avgDup:F2} cprep_ms={avgCprep:F2} gc_kb={avgGcKb:F1} gc0={dGc0} gc1={dGc1} gc2={dGc2} draws={avgDraws:F0} setpass={avgSetPass:F0} tris={avgTris:F0}");

            s_FrameWindowCount = 0;
            s_WindowTickTicks = 0;
            s_WindowNativeSubmitTicks = 0;
            s_WindowSrpTicks = 0;
            s_WindowCamTicks = 0;
            s_WindowOverlayTicks = 0;
            s_WindowOverlayCollectTicks = 0;
            s_WindowOverlaySpriteBatchTicks = 0;
            s_WindowImguiTicks = 0;
            s_WindowMeshUpTicks = 0;
            s_WindowDeformUpTicks = 0;
            s_WindowCanvasPrepTicks = 0;
            s_WindowScriptsMs = 0;
            s_WindowPhysicsMs = 0;
            s_WindowRenderMs = 0;
            s_WindowAnimMs = 0;
            s_WindowAudioMs = 0;
            s_WindowUiMs = 0;
            s_WindowWaitMs = 0;
            s_WindowParticlesMs = 0;
            s_WindowSkinningMs = 0;
            s_WindowGcAllocBytes = 0;
            s_WindowDraws = 0;
            s_WindowSetPasses = 0;
            s_WindowTris = 0;

            EmitLine("frame_perf", LocalElapsedMs(), avgTickMs, extra);
        }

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
