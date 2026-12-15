using System;
using System.Collections.Generic;
using System.Diagnostics;
using Unbound.Runtime;
using UnityEditor.Build.Reporting;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace UnityEditor
{
    public partial class BuildPipeline
    {
        internal static bool s_IsBuildingPlayer;
        internal static bool s_InBuildPlayerCall;

        /// <summary>Native Unbound build delegate wired by <c>Unbound.Host.BuildPipelineHost</c>
        /// when running <c>unbound build</c> or <c>--execute-method</c>.</summary>
        internal static Func<BuildPlayerOptions, BuildReport> s_NativeBuildPlayer;

        /// <summary>Number of <see cref="BuildPlayer(BuildPlayerOptions)"/> invocations executed
        /// during the active build host session.</summary>
        internal static int s_BuildInvocationCount;

        internal static BuildReport s_LastBuildReport;

        /// <summary>Cumulative wall-clock milliseconds spent inside synchronous native
        /// <see cref="BuildPlayer(BuildPlayerOptions)"/> calls so editor update pipeline pumps
        /// do not count player compilation time against idle update-loop timeouts.</summary>
        internal static long s_BuildPlayerElapsedMs;

        internal static void ResetBuildInvocationTracking()
        {
            s_BuildInvocationCount = 0;
            s_LastBuildReport = null;
            s_BuildPlayerElapsedMs = 0;
        }

        public static BuildReport BuildPlayer(EditorBuildSettingsScene[] levels, string locationPathName, BuildTarget target, BuildOptions options)
        {
            string[] scenes;
            if (levels == null)
            {
                scenes = Array.Empty<string>();
            }
            else
            {
                var enabled = new List<string>(levels.Length);
                for (int i = 0; i < levels.Length; i++)
                {
                    var s = levels[i];
                    if (s != null && s.enabled && !string.IsNullOrEmpty(s.path))
                        enabled.Add(s.path);
                }
                scenes = enabled.ToArray();
            }
            return BuildPlayer(new BuildPlayerOptions
            {
                scenes = scenes,
                locationPathName = locationPathName,
                target = target,
                targetGroup = GetBuildTargetGroup(target),
                options = options,
            });
        }

        public static BuildReport BuildPlayer(string[] levels, string locationPathName, BuildTarget target, BuildOptions options)
        {
            return BuildPlayer(new BuildPlayerOptions
            {
                scenes = levels ?? Array.Empty<string>(),
                locationPathName = locationPathName,
                target = target,
                targetGroup = GetBuildTargetGroup(target),
                options = options,
            });
        }

        public static BuildReport BuildPlayer(BuildPlayerOptions buildPlayerOptions)
        {
            var startedAt = DateTime.UtcNow;
            var opts = buildPlayerOptions;
            if (opts.target == BuildTarget.NoTarget || (int)opts.target == 0)
                opts.target = EditorUserBuildSettings.activeBuildTarget;
            if (opts.targetGroup == BuildTargetGroup.Unknown)
                opts.targetGroup = GetBuildTargetGroup(opts.target);

            if (s_InBuildPlayerCall || s_IsBuildingPlayer)
            {
                const string err = "BuildPipeline.BuildPlayer cannot be invoked recursively while another player build is already in progress.";
                Debug.LogError(err);
                return FailedBuildReport(opts, startedAt, err);
            }

            if (Compat.EditorGoCallbacksMeasured)
            {
                if (!ValidateScenePaths(opts.scenes, out string sceneError))
                {
                    Debug.LogError(sceneError);
                    return RecordFailedBuild(opts, startedAt, sceneError);
                }
                if (!ValidateLocationPathNameForBuildTarget(opts.locationPathName, opts.target, opts.subtarget, opts.options, out string pathError))
                {
                    Debug.LogError(pathError);
                    return RecordFailedBuild(opts, startedAt, pathError);
                }
            }
            else if (string.IsNullOrEmpty(opts.locationPathName))
            {
                const string err = "The 'locationPathName' parameter for BuildPipeline.BuildPlayer should not be null or empty.";
                Debug.LogError(err);
                return RecordFailedBuild(opts, startedAt, err);
            }

            if (opts.scenes == null || opts.scenes.Length == 0)
            {
                var configured = EditorBuildSettings.scenes;
                if (configured != null && configured.Length > 0)
                {
                    var list = new List<string>(configured.Length);
                    for (int i = 0; i < configured.Length; i++)
                    {
                        var s = configured[i];
                        if (s != null && s.enabled && !string.IsNullOrEmpty(s.path))
                            list.Add(s.path);
                    }
                    opts.scenes = list.ToArray();
                }
                else
                {
                    opts.scenes = Array.Empty<string>();
                }
            }

            var nativeBuilder = s_NativeBuildPlayer;
            if (nativeBuilder == null)
            {
                const string err = "BuildPipeline.BuildPlayer is only available when running under `unbound build` (or `--execute-method`).";
                Debug.LogError(err);
                return RecordFailedBuild(opts, startedAt, err);
            }

            s_InBuildPlayerCall = true;
            s_IsBuildingPlayer = true;
            var buildSw = Stopwatch.StartNew();
            try
            {
                var report = nativeBuilder(opts) ?? FailedBuildReport(opts, startedAt, "Native build returned null BuildReport.");
                s_BuildInvocationCount++;
                s_LastBuildReport = report;
                return report;
            }
            catch (Exception e)
            {
                Debug.LogException(e);
                var failed = FailedBuildReport(opts, startedAt, e.Message);
                s_BuildInvocationCount++;
                s_LastBuildReport = failed;
                return failed;
            }
            finally
            {
                buildSw.Stop();
                s_BuildPlayerElapsedMs += buildSw.ElapsedMilliseconds;
                s_IsBuildingPlayer = false;
                s_InBuildPlayerCall = false;
            }
        }

        static BuildReport RecordFailedBuild(BuildPlayerOptions opts, DateTime startedAt, string errorSummary)
        {
            var failed = FailedBuildReport(opts, startedAt, errorSummary);
            s_BuildInvocationCount++;
            s_LastBuildReport = failed;
            return failed;
        }

        static BuildReport FailedBuildReport(BuildPlayerOptions opts, DateTime startedAt, string errorSummary)
        {
            var elapsed = DateTime.UtcNow - startedAt;
            var summary = BuildSummary.Create(
                platform: opts.target,
                platformGroup: opts.targetGroup,
                outputPath: opts.locationPathName ?? string.Empty,
                options: opts.options,
                result: BuildResult.Failed,
                totalSize: 0,
                totalTime: elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed,
                startedAt: startedAt,
                totalErrors: 1);
            return BuildReport.Create(summary, Array.Empty<BuildFile>(), errorSummary);
        }
    }
}
