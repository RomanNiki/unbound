using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace UnityEditor
{
    public partial class PlayModeWindow
    {
        /// <summary>Renders the Game view at a fixed size, shown scaled to the window (sizes below 1
        /// are taken as 1, unmeasured; <paramref name="baseName"/> names the Editor's size preset).</summary>
        public static void SetCustomRenderingResolution(uint width, uint height, string baseName) =>
            Screen.SetRenderingResolution((int)Math.Min(width, int.MaxValue), (int)Math.Min(height, int.MaxValue));

        /// <summary>The size last set, else the window's (unmeasured between the call and the
        /// next rendering).</summary>
        public static void GetRenderingResolution(out uint width, out uint height)
        {
            var size = Screen.RenderingResolution;
            width = (uint)size.x;
            height = (uint)size.y;
        }
    }

    public sealed partial class PlayerSettings
    {
        /// <summary>The scripting runtime: .NET 4.x equivalent, the only one Unity 6 has.</summary>
        [global::System.@ObsoleteAttribute("ScriptingRuntimeVersion has been deprecated in 2019.3 due to the removal of legacy mono")] [Unbound.EditorFaithful("Unity's obsolete property answers Latest and ignores what is set too")]
        public static ScriptingRuntimeVersion scriptingRuntimeVersion
        {
            get => ScriptingRuntimeVersion.Latest;
            set { }
        }

        /// <summary>ProjectSettings.asset as editor code edits it through SerializedObject.</summary>
        internal static SerializedObject GetSerializedObject() =>
            new SerializedObject(SettingsAssets.Singleton("PlayerSettings") ?? Project);

        /// <summary>A top-level value of ProjectSettings.asset set through the API: in effect at
        /// once, saved as the Editor saves settings (SettingsAssets.Edit).</summary>
        static void Save(string key, string value) =>
            SettingsAssets.Edit("ProjectSettings", body => body.Set(key, YText.Scalar(UnityYamlWriter.Scalar(value ?? ""))));

        // Build-only settings: nothing in Play mode acts on them.
        public partial class Android
        {
            static AndroidSdkVersions? s_MinSdkVersion, s_TargetSdkVersion;
            static AndroidSplashScreenScale? s_SplashScreenScale;

            internal static void ResetBuildOnlyCache()
            {
                s_MinSdkVersion = null;
                s_TargetSdkVersion = null;
                s_SplashScreenScale = null;
            }

            public static AndroidSdkVersions minSdkVersion
            {
                get => s_MinSdkVersion ?? (AndroidSdkVersions)ProjectSettingsText.Int("AndroidMinSdkVersion", 23);
                set { s_MinSdkVersion = value; Save("AndroidMinSdkVersion", ((int)value).ToString(System.Globalization.CultureInfo.InvariantCulture)); }
            }

            public static AndroidSdkVersions targetSdkVersion
            {
                get => s_TargetSdkVersion ?? (AndroidSdkVersions)ProjectSettingsText.Int("AndroidTargetSdkVersion", 0);
                set { s_TargetSdkVersion = value; Save("AndroidTargetSdkVersion", ((int)value).ToString(System.Globalization.CultureInfo.InvariantCulture)); }
            }

            public static AndroidSplashScreenScale splashScreenScale
            {
                get => s_SplashScreenScale ?? (AndroidSplashScreenScale)ProjectSettingsText.Int("AndroidSplashScreenScale", 0);
                set { s_SplashScreenScale = value; Save("AndroidSplashScreenScale", ((int)value).ToString(System.Globalization.CultureInfo.InvariantCulture)); }
            }
        }

        public partial class iOS
        {
            static string s_TargetOSVersionString;

            internal static void ResetBuildOnlyCache() => s_TargetOSVersionString = null;

            public static string targetOSVersionString
            {
                get => s_TargetOSVersionString ?? ProjectSettingsText.Text("iOSTargetOSVersionString", "13.0");
                set { s_TargetOSVersionString = value; Save("iOSTargetOSVersionString", value); }
            }
        }
    }

    /// <summary>Top-level values of ProjectSettings/ProjectSettings.asset, read once.</summary>
    internal static class ProjectSettingsText
    {
        static Dictionary<string, string> s_Values;
        static Dictionary<string, int[]> s_GraphicsApis;

        /// <summary>The file changed (an applied SerializedObject): read it again when next asked.</summary>
        internal static void Invalidate()
        {
            s_Values = null;
            s_GraphicsApis = null;
        }

        internal static string Text(string key, string fallback)
        {
            if (s_Values == null)
            {
                var values = new Dictionary<string, string>(StringComparer.Ordinal);
                var loaded = SettingsAssets.LoadedBody("ProjectSettings");
                if (loaded != null)
                {
                    for (int i = 0; i < loaded.Keys.Count; i++)
                        if (loaded.Values[i].Kind == YKind.Scalar)
                            values.TryAdd(loaded.Keys[i], loaded.Values[i].Text);
                }
                else
                {
                    try
                    {
                        var file = Path.Combine(ProjectInfo.ProjectPath, "ProjectSettings", "ProjectSettings.asset");
                        if (File.Exists(file))
                            foreach (Match m in Regex.Matches(File.ReadAllText(file), @"^  (\w+): ?(.*?)\s*$", RegexOptions.Multiline))
                                values.TryAdd(m.Groups[1].Value, m.Groups[2].Value);
                    }
                    catch (IOException) { }
                }
                s_Values = values;
            }
            return s_Values.TryGetValue(key, out var value) ? value : fallback;
        }

        internal static int Int(string key, int fallback) =>
            int.TryParse(Text(key, ""), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;

        /// <summary>The graphics APIs (<c>GraphicsDeviceType</c> values) a platform
        /// (<c>AndroidPlayer</c>, ...) lists in <c>m_BuildTargetGraphicsAPIs</c>; null when the
        /// platform has no entry or is left automatic. A hex list whose length is not whole 32-bit ids counts
        /// as an empty one.</summary>
        internal static int[] GraphicsApis(string buildTarget)
        {
            if (s_GraphicsApis == null)
            {
                var lists = new Dictionary<string, int[]>(StringComparer.Ordinal);
                var loaded = SettingsAssets.LoadedBody("ProjectSettings");
                if (loaded != null)
                {
                    var seq = loaded.Get("m_BuildTargetGraphicsAPIs");
                    if (seq != null && seq.Kind == YKind.Seq)
                    {
                        foreach (var entry in seq.Items)
                        {
                            if (entry.Kind != YKind.Map) continue;
                            var target = entry.Get("m_BuildTarget")?.Text;
                            if (string.IsNullOrEmpty(target) || entry.Get("m_Automatic")?.Text != "0") continue;
                            lists.TryAdd(target, ParseGraphicsApiHex(entry.Get("m_APIs")?.Text ?? ""));
                        }
                    }
                }
                else
                {
                    try
                    {
                        var file = Path.Combine(ProjectInfo.ProjectPath, "ProjectSettings", "ProjectSettings.asset");
                        if (File.Exists(file)) ReadGraphicsApis(File.ReadAllText(file), lists);
                    }
                    catch (IOException) { }
                }
                s_GraphicsApis = lists;
            }
            return s_GraphicsApis.TryGetValue(buildTarget, out var apis) ? apis : null;
        }

        static int[] ParseGraphicsApiHex(string hex)
        {
            if (hex.Length % 8 != 0) return Array.Empty<int>();
            var apis = new int[hex.Length / 8];
            try
            {
                for (int i = 0; i < apis.Length; i++)
                    apis[i] = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(Convert.FromHexString(hex.Substring(i * 8, 8)));
            }
            catch (FormatException) { return Array.Empty<int>(); }
            return apis;
        }

        static void ReadGraphicsApis(string text, Dictionary<string, int[]> into)
        {
            var section = Regex.Match(text, @"^  m_BuildTargetGraphicsAPIs:\s*\n((?:  - .*\n|    .*\n)*)", RegexOptions.Multiline);
            if (!section.Success) return;
            foreach (Match entry in Regex.Matches(section.Groups[1].Value,
                         @"^  - m_BuildTarget: (\w+)\s*\n    m_APIs: ([0-9a-fA-F]*)\s*\n    m_Automatic: (\d+)", RegexOptions.Multiline))
            {
                if (entry.Groups[3].Value != "0") continue;
                into.TryAdd(entry.Groups[1].Value, ParseGraphicsApiHex(entry.Groups[2].Value));
            }
        }
    }

    [global::System.@ObsoleteAttribute("ScriptingRuntimeVersion has been deprecated in 2019.3 now that legacy mono has been removed")] public enum ScriptingRuntimeVersion
    {
        Legacy = 0,
        Latest = 1,
    }

    public enum AndroidSplashScreenScale
    {
        Center = 0,
        ScaleToFit = 1,
        ScaleToFill = 2,
    }

    public enum AndroidSdkVersions
    {
        AndroidApiLevelAuto = 0,
        [global::System.@ObsoleteAttribute("Minimum supported Android API level is 23 (Android 6.0 Marshmallow). Please use AndroidApiLevel23 or higher", true)] AndroidApiLevel16 = 16,
        [global::System.@ObsoleteAttribute("Minimum supported Android API level is 23 (Android 6.0 Marshmallow). Please use AndroidApiLevel23 or higher", true)] AndroidApiLevel17 = 17,
        [global::System.@ObsoleteAttribute("Minimum supported Android API level is 23 (Android 6.0 Marshmallow). Please use AndroidApiLevel23 or higher", true)] AndroidApiLevel18 = 18,
        [global::System.@ObsoleteAttribute("Minimum supported Android API level is 23 (Android 6.0 Marshmallow). Please use AndroidApiLevel23 or higher", true)] AndroidApiLevel19 = 19,
        [global::System.@ObsoleteAttribute("Minimum supported Android API level is 23 (Android 6.0 Marshmallow). Please use AndroidApiLevel23 or higher", true)] AndroidApiLevel21 = 21,
        [global::System.@ObsoleteAttribute("Minimum supported Android API level is 23 (Android 6.0 Marshmallow). Please use AndroidApiLevel23 or higher", true)] AndroidApiLevel22 = 22,
        AndroidApiLevel23 = 23,
        AndroidApiLevel24 = 24,
        AndroidApiLevel25 = 25,
        AndroidApiLevel26 = 26,
        AndroidApiLevel27 = 27,
        AndroidApiLevel28 = 28,
        AndroidApiLevel29 = 29,
        AndroidApiLevel30 = 30,
        AndroidApiLevel31 = 31,
        AndroidApiLevel32 = 32,
        AndroidApiLevel33 = 33,
        AndroidApiLevel34 = 34,
        AndroidApiLevel35 = 35,
        AndroidApiLevel36 = 36,
    }

    [Flags]
    public enum BuildOptions
    {
        None = 0,
        Development = 1,
        AutoRunPlayer = 4,
        ShowBuiltPlayer = 8,
        BuildAdditionalStreamedScenes = 16,
        AcceptExternalModificationsToPlayer = 32,
        InstallInBuildFolder = 64,
        CleanBuildCache = 128,
        ConnectWithProfiler = 256,
        AllowDebugging = 512,
        [global::System.@ObsoleteAttribute("BuildOptions.SymlinkLibraries is obsolete. Use BuildOptions.SymlinkSources instead (UnityUpgradable) -> [UnityEditor] BuildOptions.SymlinkSources", false)] SymlinkLibraries = 1024,
        SymlinkSources = 1024,
        UncompressedAssetBundle = 2048,
        [Obsolete("Use BuildOptions.Development instead")] StripDebugSymbols = 0,
        [Obsolete("Texture Compression is now always enabled")] CompressTextures = 0,
        ConnectToHost = 4096,
        CustomConnectionID = 8192,
        [Obsolete("Use StandaloneBuildSubtarget.Server instead")] EnableHeadlessMode = 16384,
        BuildScriptsOnly = 32768,
        PatchPackage = 65536,
        [global::System.@ObsoleteAttribute("BuildOptions.IL2CPP is deprecated and has no effect. Use PlayerSettings.SetScriptingBackend() instead.", true)] [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] Il2CPP = 0,
        ForceEnableAssertions = 131072,
        CompressWithLz4 = 262144,
        CompressWithLz4HC = 524288,
        [Obsolete("Specify IL2CPP optimization level in Player Settings.")] ForceOptimizeScriptCompilation = 0,
        ComputeCRC = 1048576,
        StrictMode = 2097152,
        IncludeTestAssemblies = 4194304,
        NoUniqueIdentifier = 8388608,
        WaitForPlayerConnection = 33554432,
        EnableCodeCoverage = 67108864,
        EnableDeepProfilingSupport = 268435456,
        DetailedBuildReport = 536870912,
        [Obsolete("Shader LiveLink is no longer supported.")] ShaderLivelinkSupport = 0,
    }

    public enum StandaloneBuildSubtarget
    {
        Default = 0,
        Player = 2,
        Server = 1,
    }

    public enum PlayerConnectionInitiateMode
    {
        None = 0,
        PlayerConnectsToHost = 1,
        PlayerListens = 2,
    }

    public partial class EditorUserBuildSettings
    {
        static StandaloneBuildSubtarget s_StandaloneBuildSubtarget = StandaloneBuildSubtarget.Player;

        public static StandaloneBuildSubtarget standaloneBuildSubtarget
        {
            get => s_StandaloneBuildSubtarget;
            set
            {
                if (s_StandaloneBuildSubtarget == value) return;
                s_StandaloneBuildSubtarget = value;
                if (EditorUserBuildSettingsInfo.ActiveGroup == BuildTargetGroup.Standalone)
                    PlayerSettings.RefreshApplicationIdentifier();
            }
        }
    }

    public partial class BuildPipeline
    {
        /// <summary>The installed platform support folder of the target
        /// (<c>Data/PlaybackEngines/&lt;Platform&gt;Player</c>; on macOS the modules are beside
        /// <c>Unity.app</c>, the Editor's own Mac player inside it).</summary>
        public static string GetPlaybackEngineDirectory(BuildTarget target, BuildOptions options) =>
            GetPlaybackEngineDirectory(target, options, true);

        public static string GetPlaybackEngineDirectory(BuildTarget target, BuildOptions options, bool assertUnsupportedPlatforms)
        {
            string folder = target switch
            {
                BuildTarget.Android => "AndroidPlayer",
                BuildTarget.iOS => "iOSSupport",
                BuildTarget.WebGL => "WebGLSupport",
                BuildTarget.StandaloneLinux64 => "LinuxStandaloneSupport",
                BuildTarget.StandaloneWindows or BuildTarget.StandaloneWindows64 => "WindowsStandaloneSupport",
                BuildTarget.StandaloneOSX => "MacStandaloneSupport",
                _ => null,
            };
            if (folder != null)
                foreach (var root in PlaybackEngineRoots())
                {
                    var path = Path.Combine(root, folder);
                    if (Directory.Exists(path)) return path;
                }
            // The Linux Editor's own player support ships inside it.
            if (target == BuildTarget.StandaloneLinux64) return Path.Combine(PlaybackEngineRoots()[0], "LinuxStandaloneSupport");
            if (assertUnsupportedPlatforms) Debug.LogError($"Unable to find the playback engine of {target}: its module is not installed.");
            return "";
        }

        /// <summary>Where the installation keeps platform support folders: <c>Data/PlaybackEngines</c>
        /// and, on macOS, the modules' folder beside <c>Unity.app</c>.</summary>
        static string[] PlaybackEngineRoots()
        {
            var inside = Path.GetFullPath(Path.Combine(UnityInstallInfo.DataPath, "PlaybackEngines"));
            return OperatingSystem.IsMacOS()
                ? new[] { inside, Path.GetFullPath(Path.Combine(UnityInstallInfo.DataPath, "..", "..", "PlaybackEngines")) }
                : new[] { inside };
        }

        /// <summary>Every platform support folder the installation has.</summary>
        internal static IEnumerable<string> InstalledPlaybackEngineFolders()
        {
            foreach (var root in PlaybackEngineRoots())
                if (Directory.Exists(root))
                    foreach (var folder in Directory.GetDirectories(root)) yield return folder;
        }

        /// <summary>Whether this installation builds the target: the Editor's own standalone
        /// player always, another platform when its support module is installed (the
        /// installation's fact, as BuildPlatforms reads it).</summary>
        public static bool IsBuildTargetSupported(BuildTargetGroup buildTargetGroup, BuildTarget target)
        {
            var host = OperatingSystem.IsMacOS() ? BuildTarget.StandaloneOSX
                : OperatingSystem.IsWindows() ? BuildTarget.StandaloneWindows64
                : BuildTarget.StandaloneLinux64;
            if (target == host) return true;
            var directory = GetPlaybackEngineDirectory(target, BuildOptions.None, false);
            return directory.Length > 0 && Directory.Exists(directory);
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static string GetPlaybackEngineDirectory(BuildTargetGroup buildTargetGroup, BuildTarget target, BuildOptions options)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildPipeline.GetPlaybackEngineDirectory");
                return default;
            }
            return GetPlaybackEngineDirectory(buildTargetGroup, target, options, true);
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static string GetPlaybackEngineDirectory(BuildTargetGroup buildTargetGroup, BuildTarget target, BuildOptions options, bool assertUnsupportedPlatforms)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildPipeline.GetPlaybackEngineDirectory");
                return default;
            }
            return GetPlaybackEngineDirectory(target, options, assertUnsupportedPlatforms);
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        internal static string GetBuildToolsDirectory(BuildTarget target)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildPipeline.GetBuildToolsDirectory");
                return default;
            }
            return Path.Combine(GetPlaybackEngineDirectory(target, BuildOptions.None, false), "Tools");
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        internal static bool IsBuildPlatformSupported(BuildTarget target)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildPipeline.IsBuildPlatformSupported");
                return default;
            }
            if (target == BuildTarget.NoTarget) return false;
            return IsBuildTargetSupported(GetBuildTargetGroup(target), target);
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        internal static bool ValidateScenePaths(string[] scenes, out string errorMessage)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                errorMessage = default;
                Stubs.NotImplemented("UnityEditor.BuildPipeline.ValidateScenePaths");
                return default;
            }
            if (scenes != null)
            {
                for (int i = 0; i < scenes.Length; i++)
                {
                    string scenePath = scenes[i].Replace('\\', '/');
                    if (scenePath.Contains("///"))
                    {
                        errorMessage = string.Format("Scene path \"{0}\" contains invalid directory separators.", scenes[i]);
                        return false;
                    }
                }
            }
            errorMessage = "";
            return true;
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        internal static bool ValidateLocationPathNameForBuildTarget(string locationPathName, BuildTarget target, int subtarget, BuildOptions options, out string errorMessage)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                errorMessage = default;
                Stubs.NotImplemented("UnityEditor.BuildPipeline.ValidateLocationPathNameForBuildTarget");
                return default;
            }
            if (string.IsNullOrEmpty(locationPathName))
            {
                bool willInstallInBuildFolder = (options & BuildOptions.InstallInBuildFolder) != 0
                    && PostprocessBuildPlayer.SupportsInstallInBuildFolder(target);
                if (!willInstallInBuildFolder)
                {
                    errorMessage = "The 'locationPathName' parameter for BuildPipeline.BuildPlayer should not be null or empty.";
                    return false;
                }
            }
            else if (string.IsNullOrEmpty(Path.GetFileName(locationPathName)))
            {
                string extensionForBuildTarget = PostprocessBuildPlayer.GetExtensionForBuildTarget(target, subtarget, options);
                if (!string.IsNullOrEmpty(extensionForBuildTarget))
                {
                    errorMessage = string.Format(
                        "For the '{0}' target the 'locationPathName' parameter for BuildPipeline.BuildPlayer should not end with a directory separator.\n" +
                        "Provided path: '{1}', expected a path with the extension '.{2}'.",
                        target, locationPathName, extensionForBuildTarget);
                    return false;
                }
            }
            errorMessage = "";
            return true;
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static PlayerConnectionInitiateMode GetPlayerConnectionInitiateMode(BuildTarget targetPlatform, BuildOptions buildOptions)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildPipeline.GetPlayerConnectionInitiateMode");
                return default;
            }
            bool connectProfilerOnStartup = (buildOptions & BuildOptions.ConnectWithProfiler) != 0;
            bool connect = (buildOptions & BuildOptions.ConnectToHost) != 0
                || (connectProfilerOnStartup && DoesBuildTargetSupportPlayerConnectionPlayerToEditor(targetPlatform));
            return connect ? PlayerConnectionInitiateMode.PlayerConnectsToHost : PlayerConnectionInitiateMode.PlayerListens;
        }

        static bool DoesBuildTargetSupportPlayerConnectionPlayerToEditor(BuildTarget targetPlatform)
        {
            if (!IsBuildPlatformSupported(targetPlatform)) return false;
            switch (targetPlatform)
            {
                case BuildTarget.StandaloneOSX:
                case BuildTarget.Android:
                case BuildTarget.iOS:
                    return true;
                case BuildTarget.StandaloneLinux64:
                    return false;
                default:
                    Stubs.Ignored($"UnityEditor.BuildPipeline.GetPlayerConnectionInitiateMode.{targetPlatform}",
                        "is not measured for this installed build target yet");
                    return false;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        internal static string CompatibilityProfileToClassLibFolder(ApiCompatibilityLevel compatibilityLevel)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildPipeline.CompatibilityProfileToClassLibFolder");
                return default;
            }
            string suffix = BuildTargetDiscovery.GetPlatformProfileSuffix(EditorUserBuildSettings.activeBuildTarget);
            switch (compatibilityLevel)
            {
                case ApiCompatibilityLevel.NET_Unity_4_8:
                    return "unityjit-" + suffix;
                case ApiCompatibilityLevel.NET_Standard:
                    return "unityaot-" + suffix;
                default:
                    Debug.LogError($"Unknown API compatibility level: {compatibilityLevel}.");
                    return "unityjit";
            }
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static bool GetCRCForAssetBundle(string targetPath, out uint crc)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                crc = default;
                Stubs.NotImplemented("UnityEditor.BuildPipeline.GetCRCForAssetBundle");
                return default;
            }
            crc = 0;
            if (string.IsNullOrEmpty(targetPath)) return false;
            string manifestPath = targetPath + ".manifest";
            if (!File.Exists(manifestPath)) return false;
            try
            {
                foreach (var rawLine in File.ReadLines(manifestPath))
                {
                    var line = rawLine.Trim();
                    if (line.StartsWith("CRC:", StringComparison.Ordinal))
                    {
                        var val = line.Substring(4).Trim();
                        if (uint.TryParse(val, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out uint parsed))
                        {
                            crc = parsed;
                            return true;
                        }
                        return false;
                    }
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            return false;
        }

        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static bool GetHashForAssetBundle(string targetPath, out Hash128 hash)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                hash = default;
                Stubs.NotImplemented("UnityEditor.BuildPipeline.GetHashForAssetBundle");
                return default;
            }
            hash = default;
            if (string.IsNullOrEmpty(targetPath)) return false;
            string manifestPath = targetPath + ".manifest";
            if (!File.Exists(manifestPath)) return false;
            try
            {
                int sectionIndent = -1;
                foreach (var rawLine in File.ReadLines(manifestPath))
                {
                    int indent = 0;
                    while (indent < rawLine.Length && rawLine[indent] == ' ') indent++;
                    var trimmed = rawLine.Substring(indent).TrimEnd();
                    if (trimmed.Length == 0) continue;
                    if (sectionIndent >= 0)
                    {
                        if (indent <= sectionIndent)
                            break;
                        if (trimmed.StartsWith("Hash:", StringComparison.Ordinal))
                        {
                            var hex = trimmed.Substring(5).Trim();
                            if (hex.Length == 32)
                            {
                                var parsed = Hash128.Parse(hex);
                                if (parsed.isValid)
                                {
                                    hash = parsed;
                                    return true;
                                }
                            }
                            return false;
                        }
                    }
                    else if (trimmed == "AssetFileHash:")
                    {
                        sectionIndent = indent;
                    }
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { }
            return false;
        }
    }

    internal static partial class BuildTargetDiscovery
    {
        /// <summary>Root system profile suffix for a loaded build target (<c>"macos"</c> or
        /// <c>"linux"</c> for the measured installed targets <c>StandaloneOSX</c>, <c>iOS</c>,
        /// <c>StandaloneLinux64</c>, and <c>Android</c>; emits <see cref="Stubs.Ignored"/> for
        /// other installed targets), or empty when the target's support module is not installed
        /// (measured on Unity 6000.0.71f1 macOS and Linux, <c>tests/projects/editorgocallbacks</c>).</summary>
        [Unbound.ImplementedIn(Compat.EditorGoCallbacksFamily)]
        public static string GetPlatformProfileSuffix(BuildTarget buildTarget)
        {
            if (!Compat.EditorGoCallbacksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildTargetDiscovery.GetPlatformProfileSuffix");
                return default;
            }
            if (!BuildPipeline.IsBuildPlatformSupported(buildTarget))
                return string.Empty;
            switch (buildTarget)
            {
                case BuildTarget.StandaloneOSX:
                case BuildTarget.iOS:
                    return "macos";
                case BuildTarget.StandaloneLinux64:
                case BuildTarget.Android:
                    return "linux";
                default:
                    Stubs.Ignored($"UnityEditor.BuildTargetDiscovery.GetPlatformProfileSuffix.{buildTarget}",
                        "is not measured for this installed build target yet");
                    return "linux";
            }
        }
    }

    [global::System.@ObsoleteAttribute("PrefabType no longer tells everything about Prefab instance.")] public enum PrefabType
    {
        None = 0,
        Prefab = 1,
        ModelPrefab = 2,
        PrefabInstance = 3,
        ModelPrefabInstance = 4,
        MissingPrefabInstance = 5,
        [Obsolete("PrefabType.DisconnectedPrefabInstance has been deprecated and is not used. Prefabs can not be in a disconnected state.")] DisconnectedPrefabInstance = 6,
        [Obsolete("PrefabType.DisconnectedModelPrefabInstance has been deprecated and is not used. Prefabs can not be in a disconnected state.")] DisconnectedModelPrefabInstance = 7,
    }

    /// <summary>A menu item; there is no menu in Unbound's Editor, so it is only an attribute.</summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
    public sealed partial class MenuItem : Attribute
    {
        public string menuItem;
        public bool validate;
        public int priority;

        public MenuItem(string itemName) : this(itemName, false) { }

        public MenuItem(string itemName, bool isValidateFunction) : this(itemName, isValidateFunction, itemName.StartsWith("GameObject/Create Other") ? 10 : 1000) { }

        public MenuItem(string itemName, bool isValidateFunction, int priority)
        {
            menuItem = itemName;
            validate = isValidateFunction;
            this.priority = priority;
        }

        internal MenuItem(string itemName, bool isValidateFunction, int priority, bool internalMenu) : this(itemName, isValidateFunction, priority) { }

        internal MenuItem(string itemName, bool isValidateFunction, int priority, bool internalMenu, string[] editorModes) : this(itemName, isValidateFunction, priority) { }
    }

    /// <summary>A gizmo drawing method; the game view shows no gizmos.</summary>
    public sealed partial class DrawGizmo : Attribute
    {
        public Type drawnType;
        public GizmoType drawOptions;

        public DrawGizmo(GizmoType gizmo) => drawOptions = gizmo;

        public DrawGizmo(GizmoType gizmo, Type drawnGizmoType)
        {
            drawnType = drawnGizmoType;
            drawOptions = gizmo;
        }
    }

    [Flags]
    public enum GizmoType
    {
        Pickable = 1,
        NotInSelectionHierarchy = 2,
        NonSelected = 32,
        Selected = 4,
        Active = 8,
        InSelectionHierarchy = 16,
        [Obsolete("Use NotInSelectionHierarchy instead (UnityUpgradable) -> NotInSelectionHierarchy")] NotSelected = -127,
        [Obsolete("Use InSelectionHierarchy instead (UnityUpgradable) -> InSelectionHierarchy")] SelectedOrChild = -127,
    }

    public sealed partial class Tools : ScriptableObject
    {
        static int s_VisibleLayers = -1;

        /// <summary>The layers scene views show (every one at first); no scene view is open.</summary>
        public static int visibleLayers
        {
            get => s_VisibleLayers;
            set
            {
                if (s_VisibleLayers != value)
                {
                    s_VisibleLayers = value;
                    if (Unbound.Runtime.Compat.EditorToolsUtilsMeasured)
                        EditorGUIUtility.SetVisibleLayers(value);
                }
            }
        }
    }

    public sealed partial class EditorApplication
    {
        /// <summary>Asked for after settings that need a restart; Unbound's session goes on (restart
        /// it to apply them).</summary>
        internal static void RestartEditorAndRecompileScripts() =>
            Debug.LogWarning("[Unbound] The Editor was asked to restart and recompile scripts; restart the Unbound session to apply the change.");
    }

    public sealed partial class TextureImporter : AssetImporter
    {
        public TextureImporter() { }
    }

    internal partial class TextScriptImporter : AssetImporter
    {
        public TextScriptImporter() { }
    }

    [global::UnityEngine.@ExcludeFromPresetAttribute] public partial class MonoImporter : AssetImporter
    {
        public MonoImporter() { }

        /// <summary>The script asset this importer imports (Scripting API 6000.0, MonoImporter.GetScript).</summary>
        public MonoScript GetScript() => AssetDatabase.LoadAssetAtPath<MonoScript>(assetPath);

        /// <summary>The order the script's .meta file gives it (the Script Execution Order
        /// settings), 0 without one; a [DefaultExecutionOrder] attribute does not count, and a
        /// null script throws (matches the Unity 6000.0.71f1 Editor, tests/projects/monoimporter).</summary>
        public static int GetExecutionOrder(MonoScript script)
        {
            if (script == null) throw new ArgumentNullException(nameof(script));
            if (Compat.MonoShaderImportersMeasured && IsSingleScriptAsset(script))
            {
                ResolveScriptLocation(script, out var guid, out var path);
                if (!string.IsNullOrEmpty(guid) && GameDomain.TryGetExecutionOrder(guid, out var byGuid))
                    return byGuid;
                var cls = script.GetClass();
                if (cls != null && ScriptMessages.ExecutionOrders.TryGetValue(cls, out var classOrder))
                    return classOrder;
                if (!string.IsNullOrEmpty(path) && AssetImporter.GetAtPath(path) is MonoImporter importer)
                    return importer.m_ExecutionOrder;
                return 0;
            }
            var type = script.GetClass();
            return type != null && ScriptMessages.ExecutionOrders.TryGetValue(type, out var order) ? order : 0;
        }

        /// <summary>The scripts of the runtime (non-editor) assemblies.</summary>
        public static MonoScript[] GetAllRuntimeMonoScripts()
        {
            var scripts = new List<MonoScript>();
            foreach (var assembly in GameDomain.Descriptions)
            {
                if (assembly.Editor) continue;
                foreach (var (_, guid, _, _) in assembly.Scripts)
                    if (AssetDatabaseRuntime.LoadMain(guid, typeof(MonoScript)) is MonoScript script) scripts.Add(script);
            }
            return scripts.ToArray();
        }
    }
}

namespace UnityEditor.Compilation
{
    public enum CodeOptimization
    {
        None = 0,
        Debug = 1,
        Release = 2,
    }

    public static partial class CompilationPipeline
    {
        /// <summary>The Code Optimization mode this session's scripts were compiled with.</summary>
        internal static CodeOptimization s_CodeOptimization = CodeOptimization.Release;

        internal static bool IsScriptDebugInfoEnabled() => s_CodeOptimization == CodeOptimization.Debug;

        /// <summary>The Editor recompiles every script when this changes; Unbound compiles them
        /// when the game starts, so a change applies from the next start
        /// (<c>UNBOUND_CODE_OPTIMIZATION</c>, the <c>-debugCodeOptimization</c> option, or the
        /// "Code Optimization On Startup" preference).</summary>
        public static CodeOptimization codeOptimization
        {
            get => s_CodeOptimization;
            set
            {
                if (value == s_CodeOptimization) return;
                if (value != CodeOptimization.Debug && value != CodeOptimization.Release)
                    throw new ArgumentException($"Invalid argument {value} provided.");
                UnityEngine.Debug.LogWarning($"Unbound: scripts stay compiled in {s_CodeOptimization} code optimization until the game starts again " +
                    $"(set UNBOUND_CODE_OPTIMIZATION={value.ToString().ToLowerInvariant()} to start in {value})");
            }
        }
    }
}

namespace UnityEditor.Android
{
    public static partial class AndroidExternalToolsSettings
    {
        /// <summary>The Android SDK the Editor's preferences name (the module's own when unset).</summary>
        public static string sdkRootPath
        {
            get
            {
                var custom = EditorPrefs.GetString("AndroidSdkRoot", "");
                if (!string.IsNullOrEmpty(custom)) return custom;
                var player = BuildPipeline.GetPlaybackEngineDirectory(BuildTarget.Android, BuildOptions.None, false);
                var module = player.Length == 0 ? "" : Path.Combine(player, "SDK");
                return Directory.Exists(module) ? module : "";
            }
            set => EditorPrefs.SetString("AndroidSdkRoot", value ?? "");
        }
    }
}

namespace UnityEditor.PackageManager
{
    public sealed partial class PackageInfo
    {
        DependencyInfo[] m_Dependencies;

        /// <summary>The dependencies package.json declares.</summary>
        public DependencyInfo[] dependencies
        {
            get
            {
                if (m_Dependencies != null) return m_Dependencies;
                var list = new List<DependencyInfo>();
                try
                {
                    var file = Path.Combine(resolvedPath ?? "", "package.json");
                    if (File.Exists(file))
                    {
                        using var json = JsonDocument.Parse(File.ReadAllText(file));
                        if (json.RootElement.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Object)
                            foreach (var dep in deps.EnumerateObject())
                                list.Add(new DependencyInfo(dep.Name, dep.Value.GetString() ?? ""));
                    }
                }
                catch (Exception e) when (e is IOException || e is JsonException) { }
                return m_Dependencies = list.ToArray();
            }
        }
    }

    [global::System.Serializable]
    public partial struct DependencyInfo
    {
        internal DependencyInfo(string name, string version)
        {
            m_Name = name;
            m_Version = version;
        }

        [global::UnityEngine.@SerializeField] string m_Name;
        [global::UnityEngine.@SerializeField] string m_Version;
        public string name { get => m_Name; }
        public string version { get => m_Version; }
    }
}

namespace UnityEditor.PackageManager.UI
{
    public partial interface IPackageManagerExtension
    {
        void OnPackageSelectionChange(PackageInfo packageInfo);
        void OnPackageAddedOrUpdated(PackageInfo packageInfo);
        void OnPackageRemoved(PackageInfo packageInfo);
    }

    /// <summary>Package Manager window extensions: kept, though the window never opens.</summary>
    public static partial class PackageManagerExtensions
    {
        static readonly List<IPackageManagerExtension> s_Extensions = new List<IPackageManagerExtension>();

        public static void RegisterExtension(IPackageManagerExtension extension)
        {
            if (extension != null) s_Extensions.Add(extension);
        }

        internal static void ClearDomainState(System.Runtime.Loader.AssemblyLoadContext oldContext)
        {
            if (oldContext == null) return;
            s_Extensions.RemoveAll(e => e is not null && Unbound.Runtime.GameDomain.BelongsTo(e.GetType(), oldContext));
        }
    }
}
