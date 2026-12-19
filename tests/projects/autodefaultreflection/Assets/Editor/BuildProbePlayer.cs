using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

/// <summary>
/// Builds a StandaloneLinux64 player for the project in either Gamma or Linear colour space
/// (<c>AUTO_DEFAULT_REFLECTION_COLOR_SPACE</c>) to <c>AUTO_DEFAULT_REFLECTION_BUILD_OUT</c>.
/// </summary>
public static class BuildProbePlayer
{
    public static void Build()
    {
        var csName = Environment.GetEnvironmentVariable("AUTO_DEFAULT_REFLECTION_COLOR_SPACE") ?? "Linear";
        var outPath = Environment.GetEnvironmentVariable("AUTO_DEFAULT_REFLECTION_BUILD_OUT");
        if (string.IsNullOrEmpty(outPath))
            throw new InvalidOperationException("AUTO_DEFAULT_REFLECTION_BUILD_OUT must be set");

        PlayerSettings.colorSpace = csName.Equals("Gamma", StringComparison.OrdinalIgnoreCase)
            ? ColorSpace.Gamma
            : ColorSpace.Linear;
        AssetDatabase.SaveAssets();

        Directory.CreateDirectory(Path.GetDirectoryName(outPath));
        var scenes = EditorBuildSettings.scenes.Where(s => s.enabled).Select(s => s.path).ToArray();
        var options = new BuildPlayerOptions
        {
            scenes = scenes,
            locationPathName = outPath,
            target = BuildTarget.StandaloneLinux64,
            options = BuildOptions.None,
        };
        var report = BuildPipeline.BuildPlayer(options);
        if (report.summary.result != BuildResult.Succeeded)
        {
            Debug.LogError($"BuildProbePlayer failed: {report.summary.result} ({report.summary.totalErrors} errors)");
            EditorApplication.Exit(1);
            return;
        }
        EditorApplication.Exit(0);
    }
}
