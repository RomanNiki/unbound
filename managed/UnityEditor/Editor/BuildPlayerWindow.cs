using System;
using System.Collections.Generic;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>The options of a player build, as a script fills them for a build handler.</summary>
    public partial struct BuildPlayerOptions
    {
        public string[] scenes { get; set; }
        public string locationPathName { get; set; }
        public string assetBundleManifestPath { get; set; }
        public BuildTargetGroup targetGroup { get; set; }
        public BuildTarget target { get; set; }
        public int subtarget { get; set; }
        public BuildOptions options { get; set; }
        public string[] extraScriptingDefines { get; set; }
    }

    /// <summary>The Build Settings window's handlers and default build methods. Registered handlers
    /// are invoked by <see cref="CallBuildMethods"/> and by <c>unbound build</c> when custom
    /// commercial build pipelines register a <see cref="RegisterBuildPlayerHandler"/>.</summary>
    public partial class BuildPlayerWindow : EditorWindow
    {
        /// <summary>The window's initial size, place and title, as the release's constructor sets them.</summary>
        public BuildPlayerWindow()
        {
            minSize = new Vector2(640f, 580f);
            position = new Rect(50f, 50f, minSize.x, minSize.y);
            titleContent = EditorGUIUtility.TrTextContent("Build Settings", null, (Texture)null);
        }

        // The release's names: editor tooling reads them by reflection.
        static Func<BuildPlayerOptions, BuildPlayerOptions> getBuildPlayerOptionsHandler;
        static Action<BuildPlayerOptions> buildPlayerHandler;
        internal static Action<BuildReport> buildCompletionHandler;
        static bool s_InBuildPlayerHandler;

        internal static bool HasBuildPlayerHandler => buildPlayerHandler != null;
        internal static bool HasGetBuildPlayerOptionsHandler => getBuildPlayerOptionsHandler != null;
        internal static System.Reflection.Assembly RegisteredHandlerAssembly =>
            buildPlayerHandler?.Method?.DeclaringType?.Assembly
            ?? getBuildPlayerOptionsHandler?.Method?.DeclaringType?.Assembly;

        /// <summary>Replaces the handler; one replacing another logs a warning, null resets it
        /// without one (matches the Unity 6000.0.71f1 Editor, tests/projects/buildplayerhandlers).</summary>
        public static void RegisterGetBuildPlayerOptionsHandler(Func<BuildPlayerOptions, BuildPlayerOptions> func)
        {
            if (func != null && getBuildPlayerOptionsHandler != null)
                Debug.LogWarning("The get build player options handler in BuildPlayerWindow is being reassigned!");
            getBuildPlayerOptionsHandler = func;
        }

        public static void RegisterBuildPlayerHandler(Action<BuildPlayerOptions> func)
        {
            if (func != null && buildPlayerHandler != null)
                Debug.LogWarning("The build player handler in BuildPlayerWindow is being reassigned!");
            buildPlayerHandler = func;
        }

        /// <summary>Invokes the registered get-options and build-player handlers (or
        /// <see cref="DefaultBuildMethods"/> when none are registered).</summary>
        internal static void CallBuildMethods(bool askForBuildLocation, BuildOptions defaultBuildOptions)
        {
            var initial = new BuildPlayerOptions { options = defaultBuildOptions };
            var options = getBuildPlayerOptionsHandler != null
                ? getBuildPlayerOptionsHandler(initial)
                : DefaultBuildMethods.GetBuildPlayerOptionsInternal(askForBuildLocation, initial);
            InvokeRegisteredOrDefaultBuildPlayer(options);
        }

        /// <summary>Invokes the registered <c>BuildPlayerWindow</c> handlers with caller-supplied
        /// <paramref name="defaultOptions"/> (used by <c>unbound build</c> when a project registers a
        /// custom build handler).</summary>
        internal static void InvokeBuildPlayerHandler(BuildPlayerOptions defaultOptions)
        {
            var filled = DefaultBuildMethods.GetBuildPlayerOptionsInternal(false, defaultOptions);
            var options = getBuildPlayerOptionsHandler != null
                ? getBuildPlayerOptionsHandler(filled)
                : filled;
            InvokeRegisteredOrDefaultBuildPlayer(options);
        }

        static void InvokeRegisteredOrDefaultBuildPlayer(BuildPlayerOptions options)
        {
            var handler = buildPlayerHandler;
            if (handler != null && !s_InBuildPlayerHandler)
            {
                s_InBuildPlayerHandler = true;
                try
                {
                    handler(options);
                }
                finally
                {
                    s_InBuildPlayerHandler = false;
                }
                return;
            }
            DefaultBuildMethods.BuildPlayer(options);
        }

        public partial class BuildMethodException : Exception
        {
            public BuildMethodException() : base("") { }
            public BuildMethodException(string message) : base(message) { }
        }

        public static partial class DefaultBuildMethods
        {
            /// <summary>Runs <see cref="BuildPipeline.BuildPlayer(BuildPlayerOptions)"/> directly
            /// without re-invoking <see cref="RegisterBuildPlayerHandler"/>, so custom handlers can
            /// safely wrap the default player build.</summary>
            public static void BuildPlayer(BuildPlayerOptions options)
            {
                var report = BuildPipeline.BuildPlayer(options);
                buildCompletionHandler?.Invoke(report);
            }

            public static BuildPlayerOptions GetBuildPlayerOptions(BuildPlayerOptions defaultBuildPlayerOptions) =>
                GetBuildPlayerOptionsInternal(true, defaultBuildPlayerOptions);

            internal static BuildPlayerOptions GetBuildPlayerOptionsInternal(bool askForBuildLocation, BuildPlayerOptions defaultBuildPlayerOptions)
            {
                var options = defaultBuildPlayerOptions;
                if (options.target == BuildTarget.NoTarget || (int)options.target == 0)
                    options.target = EditorUserBuildSettings.activeBuildTarget;
                if (options.targetGroup == BuildTargetGroup.Unknown)
                    options.targetGroup = BuildPipeline.GetBuildTargetGroup(options.target);
                if (options.scenes == null || options.scenes.Length == 0)
                    options.scenes = CollectEnabledBuildScenes();
                if (string.IsNullOrEmpty(options.locationPathName))
                {
                    string saved = EditorUserBuildSettings.GetBuildLocation(options.target);
                    if (!string.IsNullOrEmpty(saved))
                        options.locationPathName = saved;
                }
                if (EditorUserBuildSettings.development)
                    options.options |= BuildOptions.Development;
                if (EditorUserBuildSettings.allowDebugging)
                    options.options |= BuildOptions.AllowDebugging;
                if (EditorUserBuildSettings.connectProfiler)
                    options.options |= BuildOptions.ConnectWithProfiler;
                if (askForBuildLocation && string.IsNullOrEmpty(options.locationPathName))
                    throw new BuildMethodException("Build location is not set.");
                return options;
            }

            internal static bool IsBuildPathValid(string path, out string errorMessage)
            {
                if (string.IsNullOrWhiteSpace(path))
                {
                    errorMessage = "Build location path cannot be empty.";
                    return false;
                }
                errorMessage = "";
                return true;
            }

            static string[] CollectEnabledBuildScenes()
            {
                var configured = EditorBuildSettings.scenes;
                if (configured == null || configured.Length == 0)
                    return Array.Empty<string>();
                var list = new List<string>(configured.Length);
                for (int i = 0; i < configured.Length; i++)
                {
                    var s = configured[i];
                    if (s != null && s.enabled && !string.IsNullOrEmpty(s.path))
                        list.Add(s.path);
                }
                return list.ToArray();
            }
        }
    }
}
