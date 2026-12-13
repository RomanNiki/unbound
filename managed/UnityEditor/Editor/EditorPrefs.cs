using System;
using System.Collections.Generic;
using System.IO;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>
    /// The Editor's machine-wide preferences. Values Unity saved on this machine
    /// (`~/.local/share/unity3d/prefs` on Linux, the `com.unity3d.UnityEditor5.x` preferences domain
    /// on macOS) are read; what the game changes goes to Unbound's own file
    /// (`$XDG_CACHE_HOME/unbound/EditorPrefs`), so the installed Editor's preferences are never written.
    /// <c>UNBOUND_EDITOR_PREFS</c> names a directory that stands in for the machine's preferences
    /// (probes, whose answers must not depend on the machine): Unity's values are read from its
    /// <c>prefs</c> file (the Linux format, on every OS; absent: none) and the game's go to its
    /// <c>EditorPrefs</c> file.
    /// </summary>
    public sealed partial class EditorPrefs
    {
        static Dictionary<string, object> s_Values;
        static HashSet<string> s_Deleted;

        internal delegate void ValueWasUpdated(string key);
        static ValueWasUpdated s_OnValueWasUpdated;
        internal static event ValueWasUpdated onValueWasUpdated
        {
            add
            {
                if (!Compat.EditorGuiPrefsHelpersMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.EditorPrefs.onValueWasUpdated");
                    return;
                }
                s_OnValueWasUpdated += value;
            }
            remove
            {
                if (!Compat.EditorGuiPrefsHelpersMeasured) return;
                s_OnValueWasUpdated -= value;
            }
        }

        /// <summary>The directory standing in for the machine's preferences, if any.</summary>
        static string Override => Environment.GetEnvironmentVariable("UNBOUND_EDITOR_PREFS") is { Length: > 0 } dir ? dir : null;

        static string UnityFile => Override is { } dir ? Path.Combine(dir, "prefs") : Path.Combine(Home(), ".local", "share", "unity3d", "prefs");

        static Dictionary<string, object> ReadUnity() =>
            Override == null && OperatingSystem.IsMacOS() ? MacPreferences.Read("com.unity3d.UnityEditor5.x") : UnityPrefsXml.Read(UnityFile);

        static string OwnFile
        {
            get
            {
                if (Override is { } dir) return Path.Combine(dir, "EditorPrefs");
                return Path.Combine(UserPaths.GlobalCacheRoot(), "EditorPrefs");
            }
        }

        static string Home() => UserPaths.HomeDirectory();

        static Dictionary<string, object> Values
        {
            get
            {
                if (s_Values != null) return s_Values;
                s_Values = new Dictionary<string, object>();
                s_Deleted = new HashSet<string>();
                try
                {
                    foreach (var pair in ReadUnity()) s_Values[pair.Key] = pair.Value;
                    var own = UnityPrefsXml.Read(OwnFile);
                    foreach (var pair in own) s_Values[pair.Key] = pair.Value;
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound: could not read EditorPrefs: {e.Message}");
                }
                return s_Values;
            }
        }

        static string NormalizeKey(string key) =>
            key != null ? key : Compat.EditorDialogsTagsMeasured ? "" : throw new ArgumentNullException(nameof(key));

        static void Set(string key, object value)
        {
            string storageKey = NormalizeKey(key);
            Values[storageKey] = value;
            s_Deleted.Remove(storageKey);
            Save();
            if (Compat.EditorGuiPrefsHelpersMeasured)
                s_OnValueWasUpdated?.Invoke(key);
        }

        /// <summary>Writes an integer preference without firing <see cref="onValueWasUpdated"/>
        /// (matches Unity's native <c>EditorGUIUtility.skinIndex</c> persisting <c>UserSkin</c>).</summary>
        internal static void SetIntSilent(string key, int value)
        {
            string storageKey = NormalizeKey(key);
            Values[storageKey] = value;
            s_Deleted.Remove(storageKey);
            Save();
        }

        /// <summary>Writes the values that differ from Unity's file to Unbound's.</summary>
        static void Save()
        {
            try
            {
                var unity = ReadUnity();
                var own = new Dictionary<string, object>();
                foreach (var pair in s_Values)
                    if (!unity.TryGetValue(pair.Key, out var v) || !Equals(v, pair.Value)) own[pair.Key] = pair.Value;
                UnityPrefsXml.Write(OwnFile, own);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: could not save EditorPrefs: {e.Message}");
            }
        }

        public static void SetInt(string key, int value) => Set(key, value);
        public static int GetInt(string key, [UnityEngine.Internal.DefaultValue("0")] int defaultValue) => Values.TryGetValue(NormalizeKey(key), out var v) && v is int i ? i : defaultValue;
        public static int GetInt(string key) => GetInt(key, 0);
        public static void SetFloat(string key, float value) => Set(key, value);
        public static float GetFloat(string key, [UnityEngine.Internal.DefaultValue("0.0F")] float defaultValue) => Values.TryGetValue(NormalizeKey(key), out var v) && v is float f ? f : defaultValue;
        public static float GetFloat(string key) => GetFloat(key, 0f);
        public static void SetString(string key, string value) => Set(key, value ?? "");
        public static string GetString(string key, [UnityEngine.Internal.DefaultValue("\"\"")] string defaultValue) =>
            Values.TryGetValue(NormalizeKey(key), out var v) && v is string s ? s : (Compat.EditorDialogsTagsMeasured ? defaultValue ?? "" : defaultValue);
        public static string GetString(string key) => GetString(key, "");
        /// <summary>Booleans are ints in Unity's file.</summary>
        public static void SetBool(string key, bool value) => Set(key, value ? 1 : 0);
        public static bool GetBool(string key, [UnityEngine.Internal.DefaultValue("false")] bool defaultValue) => Values.TryGetValue(NormalizeKey(key), out var v) && v is int i ? i != 0 : defaultValue;
        public static bool GetBool(string key) => GetBool(key, false);
        public static bool HasKey(string key) => Values.ContainsKey(NormalizeKey(key));

        public static void DeleteKey(string key)
        {
            if (Values.Remove(NormalizeKey(key))) Save();
        }

        public static void DeleteAll()
        {
            Values.Clear();
            Save();
        }

        internal static void Sync()
        {
            if (!Compat.EditorGuiPrefsHelpersMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorPrefs.Sync");
                return;
            }
            if (s_Values != null) Save();
        }
    }

    /// <summary>The build settings of the Play mode session: the active target is the --target the
    /// game runs for.</summary>
    public partial class EditorUserBuildSettings : UnityEngine.Object
    {
        public static BuildTarget activeBuildTarget => EditorUserBuildSettingsInfo.ActiveBuildTarget;
        static BuildTargetGroup? s_SelectedGroup;
        static readonly Dictionary<BuildTarget, string> s_BuildLocations = new Dictionary<BuildTarget, string>();

        /// <summary>The group the Build Settings window shows: the active one until set.</summary>
        public static BuildTargetGroup selectedBuildTargetGroup
        {
            get => s_SelectedGroup ?? EditorUserBuildSettingsInfo.ActiveGroup;
            set => s_SelectedGroup = value;
        }
        public static bool development { get; set; }
        public static bool allowDebugging { get; set; }
        public static bool connectProfiler { get; set; }
        public static bool buildScriptsOnly { get; set; }
        public static bool buildAppBundle { get; set; }
        public static bool exportAsGoogleAndroidProject { get; set; }
        public static string[] activeScriptCompilationDefines =>
            UnityEditor.Build.BuildDefines.HasDelegates ? UnityEditor.Build.BuildDefines.GetScriptCompilationDefines(activeBuildTarget, ProjectInfo.Defines) : ProjectInfo.Defines;

        public static bool SwitchActiveBuildTarget(BuildTargetGroup targetGroup, BuildTarget target)
        {
            if (target == activeBuildTarget) return true;
            if (EditorUserBuildSettingsInfo.AllowHeadlessTargetSwitch && target != BuildTarget.NoTarget)
            {
                var expectedGroup = BuildPipeline.GetBuildTargetGroup(target);
                if (targetGroup != BuildTargetGroup.Unknown && expectedGroup != BuildTargetGroup.Unknown && targetGroup != expectedGroup)
                {
                    Debug.LogError($"Build target '{target}' must be part of build target group '{expectedGroup}', not '{targetGroup}'.");
                    return false;
                }
                EditorUserBuildSettingsInfo.ActiveBuildTarget = target;
                EditorUserBuildSettingsInfo.ActiveGroup = expectedGroup != BuildTargetGroup.Unknown ? expectedGroup : targetGroup;
                selectedBuildTargetGroup = EditorUserBuildSettingsInfo.ActiveGroup;
                PlayerSettings.RefreshApplicationIdentifier();
#pragma warning disable CS0618
                activeBuildTargetChanged?.Invoke();
#pragma warning restore CS0618
                return true;
            }
            Debug.LogError("[Unbound] Switching the build target while playing is not supported; restart with --target.");
            return false;
        }

        public static string GetBuildLocation(BuildTarget target) => s_BuildLocations.TryGetValue(target, out var location) ? location : "";
        public static void SetBuildLocation(BuildTarget target, string location) => s_BuildLocations[target] = location ?? "";
    }

    public partial class BuildPipeline
    {
        public static BuildTargetGroup GetBuildTargetGroup(BuildTarget platform)
        {
            switch (platform)
            {
                case BuildTarget.StandaloneOSX:
                case BuildTarget.StandaloneWindows:
                case BuildTarget.StandaloneWindows64:
                case BuildTarget.StandaloneLinux64: return BuildTargetGroup.Standalone;
                case BuildTarget.iOS: return BuildTargetGroup.iOS;
                case BuildTarget.Android: return BuildTargetGroup.Android;
                case BuildTarget.WebGL: return BuildTargetGroup.WebGL;
                case BuildTarget.WSAPlayer: return BuildTargetGroup.WSA;
                case BuildTarget.PS4: return BuildTargetGroup.PS4;
                case BuildTarget.XboxOne: return BuildTargetGroup.XboxOne;
                case BuildTarget.tvOS: return BuildTargetGroup.tvOS;
                case BuildTarget.Switch: return BuildTargetGroup.Switch;
                case BuildTarget.LinuxHeadlessSimulation: return BuildTargetGroup.LinuxHeadlessSimulation;
                case BuildTarget.GameCoreXboxSeries: return BuildTargetGroup.GameCoreXboxSeries;
                case BuildTarget.GameCoreXboxOne: return BuildTargetGroup.GameCoreXboxOne;
                case BuildTarget.PS5: return BuildTargetGroup.PS5;
                case BuildTarget.EmbeddedLinux: return BuildTargetGroup.EmbeddedLinux;
                case BuildTarget.QNX: return BuildTargetGroup.QNX;
                case BuildTarget.VisionOS: return BuildTargetGroup.VisionOS;
                case BuildTarget.Switch2: return BuildTargetGroup.Switch2;
                case BuildTarget.Kepler: return BuildTargetGroup.Kepler;
                default: return BuildTargetGroup.Unknown;
            }
        }

        public static bool isBuildingPlayer => s_IsBuildingPlayer;
    }
}
