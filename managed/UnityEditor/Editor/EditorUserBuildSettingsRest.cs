using System;
using System.Collections.Generic;
using System.Text;
using Unbound.Runtime;
using UnityEditor.Build;
using UnityEngine;

namespace UnityEditor
{
    /// <summary>
    /// Target and group name/display-name mappings on <see cref="BuildPipeline"/> measured against
    /// the Unity 6000.0.71f1 Editor (<c>tests/projects/editoruserbuildsettings</c>).
    /// Newly measured members gate on <see cref="Compat.EditorUserBuildSettingsMeasured"/> so
    /// unmeasured release families keep reporting <see cref="Stubs.NotImplemented"/>.
    /// </summary>
    public partial class BuildPipeline
    {
        public static string GetBuildTargetName(BuildTarget targetPlatform)
        {
            if (!Compat.EditorUserBuildSettingsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildPipeline.GetBuildTargetName");
                return default;
            }
            return targetPlatform switch
            {
                BuildTarget.StandaloneOSX => "OSXUniversal",
                BuildTarget.StandaloneWindows => "Win",
                BuildTarget.StandaloneWindows64 => "Win64",
                BuildTarget.StandaloneLinux64 => "Linux64",
                BuildTarget.iOS => "iOS",
                BuildTarget.Android => "Android",
                BuildTarget.WebGL => "WebGL",
                BuildTarget.WSAPlayer => "WindowsStoreApps",
                BuildTarget.PS4 => "PS4",
                BuildTarget.XboxOne => "XboxOne",
                BuildTarget.tvOS => "tvOS",
                BuildTarget.Switch => "Switch",
                BuildTarget.LinuxHeadlessSimulation => "CloudRendering",
                BuildTarget.GameCoreXboxSeries => "GameCoreScarlett",
                BuildTarget.GameCoreXboxOne => "GameCoreXboxOne",
                BuildTarget.PS5 => "PS5",
                BuildTarget.EmbeddedLinux => "EmbeddedLinux",
                BuildTarget.QNX => "QNX",
                BuildTarget.VisionOS => "VisionOS",
                BuildTarget.Switch2 => "Switch2",
                BuildTarget.Kepler => "Kepler",
                _ => "",
            };
        }

        internal static BuildTarget GetBuildTargetByName(string platform)
        {
            if (!Compat.EditorUserBuildSettingsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildPipeline.GetBuildTargetByName");
                return default;
            }
            if (string.IsNullOrEmpty(platform)) return BuildTarget.NoTarget;
            return platform.ToLowerInvariant() switch
            {
                "standalone" => EditorUserBuildSettings.DefaultHostStandaloneTarget,
                "osxuniversal" or "standaloneosx" or "osx" => BuildTarget.StandaloneOSX,
                "win" or "standalonewindows" => BuildTarget.StandaloneWindows,
                "win64" or "standalonewindows64" => BuildTarget.StandaloneWindows64,
                "linux64" or "standalonelinux64" => BuildTarget.StandaloneLinux64,
                "ios" or "iphone" => BuildTarget.iOS,
                "android" => BuildTarget.Android,
                "webgl" => BuildTarget.WebGL,
                "windowsstoreapps" or "wsaplayer" or "wsa" or "metro" => BuildTarget.WSAPlayer,
                "ps4" => BuildTarget.PS4,
                "xboxone" => BuildTarget.XboxOne,
                "tvos" => BuildTarget.tvOS,
                "switch" => BuildTarget.Switch,
                "cloudrendering" or "linuxheadlesssimulation" => BuildTarget.LinuxHeadlessSimulation,
                "gamecorescarlett" or "gamecorexboxseries" => BuildTarget.GameCoreXboxSeries,
                "gamecorexboxone" => BuildTarget.GameCoreXboxOne,
                "ps5" => BuildTarget.PS5,
                "embeddedlinux" => BuildTarget.EmbeddedLinux,
                "qnx" => BuildTarget.QNX,
                "visionos" => BuildTarget.VisionOS,
                "switch2" => BuildTarget.Switch2,
                "kepler" => BuildTarget.Kepler,
                _ => BuildTarget.NoTarget,
            };
        }

        internal static BuildTargetGroup GetBuildTargetGroupByName(string platform)
        {
            if (!Compat.EditorUserBuildSettingsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildPipeline.GetBuildTargetGroupByName");
                return default;
            }
            if (string.IsNullOrEmpty(platform)) return BuildTargetGroup.Unknown;
            return platform.ToLowerInvariant() switch
            {
                "standalone" => BuildTargetGroup.Standalone,
                "ios" or "iphone" => BuildTargetGroup.iOS,
                "android" => BuildTargetGroup.Android,
                "webgl" => BuildTargetGroup.WebGL,
                "wsa" or "metro" or "windows store apps" or "windowsstoreapps" => BuildTargetGroup.WSA,
                "ps4" => BuildTargetGroup.PS4,
                "xboxone" => BuildTargetGroup.XboxOne,
                "tvos" => BuildTargetGroup.tvOS,
                "switch" or "nintendo switch" => BuildTargetGroup.Switch,
                "linuxheadlesssimulation" or "cloudrendering" => BuildTargetGroup.LinuxHeadlessSimulation,
                "gamecorexboxseries" or "gamecorescarlett" => BuildTargetGroup.GameCoreXboxSeries,
                "gamecorexboxone" => BuildTargetGroup.GameCoreXboxOne,
                "ps5" => BuildTargetGroup.PS5,
                "embeddedlinux" => BuildTargetGroup.EmbeddedLinux,
                "qnx" => BuildTargetGroup.QNX,
                "visionos" => BuildTargetGroup.VisionOS,
                "switch2" or "nintendo switch 2" => BuildTargetGroup.Switch2,
                "kepler" => BuildTargetGroup.Kepler,
                _ => BuildTargetGroup.Unknown,
            };
        }

        internal static string GetBuildTargetGroupName(BuildTarget target)
        {
            if (!Compat.EditorUserBuildSettingsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildPipeline.GetBuildTargetGroupName");
                return default;
            }
            return GetBuildTargetGroupName(GetBuildTargetGroup(target));
        }

        internal static string GetBuildTargetGroupName(BuildTargetGroup buildTargetGroup)
        {
            if (!Compat.EditorUserBuildSettingsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildPipeline.GetBuildTargetGroupName");
                return default;
            }
            return buildTargetGroup switch
            {
                BuildTargetGroup.Standalone => "Standalone",
                BuildTargetGroup.iOS => "iPhone",
                BuildTargetGroup.Android => "Android",
                BuildTargetGroup.WebGL => "WebGL",
                BuildTargetGroup.WSA => "Windows Store Apps",
                BuildTargetGroup.PS4 => "PS4",
                BuildTargetGroup.XboxOne => "XboxOne",
                BuildTargetGroup.tvOS => "tvOS",
                BuildTargetGroup.Switch => "Nintendo Switch",
                BuildTargetGroup.LinuxHeadlessSimulation => "LinuxHeadlessSimulation",
                BuildTargetGroup.GameCoreXboxSeries => "GameCoreScarlett",
                BuildTargetGroup.GameCoreXboxOne => "GameCoreXboxOne",
                BuildTargetGroup.PS5 => "PS5",
                BuildTargetGroup.EmbeddedLinux => "EmbeddedLinux",
                BuildTargetGroup.QNX => "QNX",
                BuildTargetGroup.VisionOS => "VisionOS",
                BuildTargetGroup.Switch2 => "Nintendo Switch 2",
                BuildTargetGroup.Kepler => "Kepler",
                _ => "",
            };
        }

        internal static string GetBuildTargetGroupDisplayName(BuildTargetGroup targetPlatformGroup)
        {
            if (!Compat.EditorUserBuildSettingsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildPipeline.GetBuildTargetGroupDisplayName");
                return default;
            }
            return targetPlatformGroup switch
            {
                BuildTargetGroup.Standalone => "Windows, Mac, Linux",
                BuildTargetGroup.iOS => "iOS",
                BuildTargetGroup.Android => "Android",
                BuildTargetGroup.WebGL => "Web",
                BuildTargetGroup.WSA => "Universal Windows Platform",
                BuildTargetGroup.PS4 => "PS4",
                BuildTargetGroup.XboxOne => "Xbox One (Legacy XDK)",
                BuildTargetGroup.tvOS => "tvOS",
                BuildTargetGroup.Switch => "Nintendo Switch",
                BuildTargetGroup.LinuxHeadlessSimulation => "Linux Headless Simulation",
                BuildTargetGroup.GameCoreXboxSeries => "Xbox Series X|S",
                BuildTargetGroup.GameCoreXboxOne => "Xbox One",
                BuildTargetGroup.PS5 => "PS5",
                BuildTargetGroup.EmbeddedLinux => "Embedded Linux",
                BuildTargetGroup.QNX => "QNX",
                BuildTargetGroup.VisionOS => "visionOS",
                BuildTargetGroup.Switch2 => "Nintendo Switch 2",
                BuildTargetGroup.Kepler => "Kepler",
                _ => "",
            };
        }

        internal static string GetEditorTargetName()
        {
            if (!Compat.EditorUserBuildSettingsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildPipeline.GetEditorTargetName");
                return default;
            }
            return "Editor";
        }
    }

    public sealed partial class PlayerSettings
    {
        internal static string GetPlatformName(BuildTargetGroup targetGroup)
        {
            if (!Compat.EditorUserBuildSettingsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.PlayerSettings.GetPlatformName");
                return default;
            }
            return BuildPipeline.GetBuildTargetGroupName(targetGroup);
        }
    }

    internal static partial class BuildTargetDiscovery
    {
        public static string GetModuleNameForBuildTarget(BuildTarget platform)
        {
            if (!Compat.EditorUserBuildSettingsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildTargetDiscovery.GetModuleNameForBuildTarget");
                return default;
            }
            return platform switch
            {
                BuildTarget.StandaloneOSX => "OSXStandalone",
                BuildTarget.StandaloneWindows or BuildTarget.StandaloneWindows64 => "WindowsStandalone",
                BuildTarget.StandaloneLinux64 => "LinuxStandalone",
                BuildTarget.iOS => "iOS",
                BuildTarget.Android => "Android",
                BuildTarget.WebGL => "WebGL",
                BuildTarget.WSAPlayer => "Metro",
                BuildTarget.PS4 => "PS4",
                BuildTarget.XboxOne => "XboxOne",
                BuildTarget.tvOS => "tvOS",
                BuildTarget.Switch => "Switch",
                BuildTarget.LinuxHeadlessSimulation => "LinuxHeadlessSimulation",
                BuildTarget.GameCoreXboxSeries => "GameCoreScarlett",
                BuildTarget.GameCoreXboxOne => "GameCoreXboxOne",
                BuildTarget.PS5 => "PS5",
                BuildTarget.EmbeddedLinux => "EmbeddedLinux",
                BuildTarget.QNX => "QNX",
                BuildTarget.VisionOS => "VisionOS",
                BuildTarget.Switch2 => "Switch2",
                BuildTarget.Kepler => "Kepler",
                _ => "",
            };
        }

        public static string GetModuleNameForBuildTargetGroup(BuildTargetGroup group)
        {
            if (!Compat.EditorUserBuildSettingsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.BuildTargetDiscovery.GetModuleNameForBuildTargetGroup");
                return default;
            }
            var target = group switch
            {
                BuildTargetGroup.Standalone => EditorUserBuildSettings.DefaultHostStandaloneTarget,
                BuildTargetGroup.iOS => BuildTarget.iOS,
                BuildTargetGroup.Android => BuildTarget.Android,
                BuildTargetGroup.WebGL => BuildTarget.WebGL,
                BuildTargetGroup.WSA => BuildTarget.WSAPlayer,
                BuildTargetGroup.PS4 => BuildTarget.PS4,
                BuildTargetGroup.XboxOne => BuildTarget.XboxOne,
                BuildTargetGroup.tvOS => BuildTarget.tvOS,
                BuildTargetGroup.Switch => BuildTarget.Switch,
                BuildTargetGroup.LinuxHeadlessSimulation => BuildTarget.LinuxHeadlessSimulation,
                BuildTargetGroup.GameCoreXboxSeries => BuildTarget.GameCoreXboxSeries,
                BuildTargetGroup.GameCoreXboxOne => BuildTarget.GameCoreXboxOne,
                BuildTargetGroup.PS5 => BuildTarget.PS5,
                BuildTargetGroup.EmbeddedLinux => BuildTarget.EmbeddedLinux,
                BuildTargetGroup.QNX => BuildTarget.QNX,
                BuildTargetGroup.VisionOS => BuildTarget.VisionOS,
                BuildTargetGroup.Switch2 => BuildTarget.Switch2,
                BuildTargetGroup.Kepler => BuildTarget.Kepler,
                _ => BuildTarget.NoTarget,
            };
            return GetModuleNameForBuildTarget(target);
        }
    }
}

namespace UnityEditor.Modules
{
    internal partial interface IBuildWindowExtension
    {
        void ShowPlatformBuildOptions();
        void ShowPlatformBuildWarnings();
        void ShowInternalPlatformBuildOptions();
        bool EnabledBuildButton();
        bool EnabledBuildAndRunButton();
        void GetBuildButtonTitles(out GUIContent buildButtonTitle, out GUIContent buildAndRunButtonTitle);
        bool AskForBuildLocation();
        bool ShouldDrawRunLastBuildButton();
        void DoRunLastBuildButtonGui();
        bool ShouldDrawScriptDebuggingCheckbox();
        bool ShouldDrawProfilerCheckbox();
        bool ShouldDrawDevelopmentPlayerCheckbox();
        bool ShouldDrawExplicitNullCheckbox();
        bool ShouldDrawExplicitDivideByZeroCheckbox();
        bool ShouldDrawExplicitArrayBoundsCheckbox();
        bool ShouldDrawForceOptimizeScriptsCheckbox();
        bool ShouldDrawWaitForManagedDebugger();
        bool ShouldDrawManagedDebuggerFixedPort();
        bool ShouldDisableManagedDebuggerCheckboxes();
    }

    internal static partial class ModuleManager
    {
        internal static string GetTargetStringFromBuildTarget(BuildTarget target)
        {
            if (!Compat.EditorUserBuildSettingsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Modules.ModuleManager.GetTargetStringFromBuildTarget");
                return default;
            }
            return BuildTargetDiscovery.GetModuleNameForBuildTarget(target);
        }

        internal static string GetTargetStringFromBuildTargetGroup(BuildTargetGroup target)
        {
            if (!Compat.EditorUserBuildSettingsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Modules.ModuleManager.GetTargetStringFromBuildTargetGroup");
                return default;
            }
            return BuildTargetDiscovery.GetModuleNameForBuildTargetGroup(target);
        }

        internal static string GetTargetStringFrom(BuildTarget target) =>
            BuildTargetDiscovery.GetModuleNameForBuildTarget(target);

        [Obsolete("ModuleManager.GetTargetStringFrom(BuildTargetGroup targetGroup, BuildTarget target) is deprecated, please use ModuleManager.GetTargetStringFrom(BuildTarget target)")]
        internal static string GetTargetStringFrom(BuildTargetGroup targetGroup, BuildTarget target) =>
            GetTargetStringFrom(target);

        sealed class DefaultBuildWindowExtension : IBuildWindowExtension
        {
            public void ShowPlatformBuildOptions() { }
            public void ShowPlatformBuildWarnings() { }
            public void ShowInternalPlatformBuildOptions() { }
            public bool EnabledBuildButton() => true;
            public bool EnabledBuildAndRunButton() => true;
            public void GetBuildButtonTitles(out GUIContent buildButtonTitle, out GUIContent buildAndRunButtonTitle)
            {
                buildButtonTitle = new GUIContent("Build");
                buildAndRunButtonTitle = new GUIContent("Build And Run");
            }
            public bool AskForBuildLocation() => true;
            public bool ShouldDrawRunLastBuildButton() => false;
            public void DoRunLastBuildButtonGui() { }
            public bool ShouldDrawScriptDebuggingCheckbox() => true;
            public bool ShouldDrawProfilerCheckbox() => true;
            public bool ShouldDrawDevelopmentPlayerCheckbox() => true;
            public bool ShouldDrawExplicitNullCheckbox() => false;
            public bool ShouldDrawExplicitDivideByZeroCheckbox() => false;
            public bool ShouldDrawExplicitArrayBoundsCheckbox() => false;
            public bool ShouldDrawForceOptimizeScriptsCheckbox() => false;
            public bool ShouldDrawWaitForManagedDebugger() => false;
            public bool ShouldDrawManagedDebuggerFixedPort() => false;
            public bool ShouldDisableManagedDebuggerCheckboxes() => false;
        }

        static readonly IBuildWindowExtension s_DefaultBuildWindowExtension = new DefaultBuildWindowExtension();

        internal static IBuildWindowExtension GetBuildWindowExtension(string target) =>
            string.IsNullOrEmpty(target) ? null : s_DefaultBuildWindowExtension;
    }
}

namespace UnityEditor
{
    /// <summary>
    /// Remaining properties and helpers on <see cref="EditorUserBuildSettings"/> measured against
    /// the Unity 6000.0.71f1 Editor (<c>tests/projects/editoruserbuildsettings</c>).
    /// Newly measured members gate on <see cref="Compat.EditorUserBuildSettingsMeasured"/> so
    /// unmeasured release families keep reporting <see cref="Stubs.NotImplemented"/>.
    /// </summary>
    public partial class EditorUserBuildSettings
    {
        internal const string kSettingArchitecture = "Architecture";
        const string kSettingWaitForManagedDebugger = "WaitForManagedDebugger";
        const string kSettingManagedDebuggerFixedPort = "ManagedDebuggerFixedPort";

        static readonly Dictionary<(string Platform, string Name), string> s_PlatformSettings = new Dictionary<(string, string), string>();
        static readonly Dictionary<BuildTargetGroup, Compression> s_Compressions = new Dictionary<BuildTargetGroup, Compression>();

        static BuildTarget? s_SelectedStandaloneTarget;
        static StandaloneBuildSubtarget s_SelectedStandaloneBuildSubtarget = StandaloneBuildSubtarget.Player;
        static PS4BuildSubtarget s_Ps4BuildSubtarget = PS4BuildSubtarget.PCHosted;
        static PS4HardwareTarget s_Ps4HardwareTarget = PS4HardwareTarget.ProAndBase;
        static bool s_ExplicitNullChecks;
        static bool s_ExplicitDivideByZeroChecks;
        static bool s_ExplicitArrayBoundsChecks;
        static bool s_NeedSubmissionMaterials;
        static bool s_ForceInstallation;
        static bool s_MovePackageToDiscOuterEdge;
        static bool s_CompressFilesInPackage;
        static int s_StreamingInstallLaunchRange;
        static XboxBuildSubtarget s_XboxBuildSubtarget = XboxBuildSubtarget.Development;
        static int s_XboxOneDeployMethod;
#pragma warning disable 618
        static XboxOneDeployDrive s_XboxOneDeployDrive = XboxOneDeployDrive.Default;
        static string s_XboxOneUsername;
        static string s_XboxOneNetworkSharePath;
        static string s_XboxOneAdditionalDebugPorts;
        static bool s_XboxOneRebootIfDeployFailsAndRetry;
        static AndroidCreateSymbols s_AndroidCreateSymbols = AndroidCreateSymbols.Disabled;
        static EmbeddedLinuxArchitecture s_SelectedEmbeddedLinuxArchitecture = EmbeddedLinuxArchitecture.Arm64;
        static QNXArchitecture s_SelectedQnxArchitecture = QNXArchitecture.Arm64;
#pragma warning restore 618
        static MobileTextureSubtarget s_AndroidBuildSubtarget = MobileTextureSubtarget.Generic;
        static WebGLTextureSubtarget s_WebGLBuildSubtarget = WebGLTextureSubtarget.Generic;
        static string s_WebGLClientBrowserPath = "";
        static WebGLClientBrowserType s_WebGLClientBrowserType = WebGLClientBrowserType.Default;
        static WebGLClientPlatform s_WebGLClientPlatform = WebGLClientPlatform.Desktop;
        static AndroidBuildSystem s_AndroidBuildSystem = AndroidBuildSystem.Gradle;
        static AndroidBuildType s_AndroidBuildType = AndroidBuildType.Release;
        static string s_AndroidDeviceSocketAddress = "";
        static string s_AndroidCurrentDeploymentTargetId = "";
        static WSAUWPBuildType s_WsaUWPBuildType = WSAUWPBuildType.D3D;
        static string s_WsaUWPSDK = "";
        static string s_WsaMinUWPSDK = "";
        static string s_WsaArchitecture = "";
        static string s_WsaUWPVisualStudioVersion = "";
        static string s_WindowsDevicePortalAddress = "";
        static string s_WindowsDevicePortalUsername = "";
        static string s_WindowsDevicePortalPasswordEncoded;
        static WSABuildAndRunDeployTarget s_WsaBuildAndRunDeployTarget = WSABuildAndRunDeployTarget.LocalMachine;
        static WindowsBuildAndRunDeployTarget s_WindowsBuildAndRunDeployTarget = WindowsBuildAndRunDeployTarget.LocalMachine;
        static int s_OverrideMaxTextureSize;
        static OverrideTextureCompression s_OverrideTextureCompression = OverrideTextureCompression.NoOverride;
        static bool s_BuildWithDeepProfilingSupport;
        static bool s_WaitForPlayerConnection;
        static bool s_SymlinkSources;
        static bool s_SymlinkTrampoline;
        static XcodeBuildConfig s_IOSXcodeBuildConfig = XcodeBuildConfig.Release;
        static XcodeBuildConfig s_MacOSXcodeBuildConfig = XcodeBuildConfig.Release;
        static AppleBuildAndRunType s_AppleBuildAndRunType = AppleBuildAndRunType.Xcode;
        static string s_AppleDeviceId = "";
        static bool s_SwitchCreateRomFile;
        static bool s_SwitchEnableRomCompression;
        static bool s_SwitchSaveADF;
        static SwitchRomCompressionType s_SwitchRomCompressionType = SwitchRomCompressionType.Lz4;
        static int s_SwitchRomCompressionLevel;
        static string s_SwitchRomCompressionConfig = "";
        static bool s_SwitchNVNGraphicsDebugger;
        static bool s_GenerateNintendoSwitchShaderInfo;
        static bool s_SwitchNVNShaderDebugging;
        static bool s_SwitchNVNAftermath;
        static int s_SwitchNVNAftermathLevel;
        static bool s_SwitchNVNDrawValidationLight;
        static bool s_SwitchNVNDrawValidationHeavy;
        static bool s_SwitchEnableMemoryTracker;
        static bool s_SwitchWaitForMemoryTrackerOnStartup;
        static bool s_SwitchEnableDebugPad = true;
        static bool s_SwitchEnableHostIO = true;
        static bool s_SwitchHTCSScriptDebugging = true;
        static bool s_SwitchUseLegacyNvnPoolAllocator;
        static bool s_SwitchEnableUnpublishableErrors;
        static SwitchShaderCompilerConfig s_SwitchShaderCompilerConfig = new SwitchShaderCompilerConfig { debugInfoOutputPath = "" };
        static bool s_InstallInBuildFolder;
        static bool s_RemoteDeviceInfo;
        static string s_RemoteDeviceAddress = "";
        static string s_RemoteDeviceUsername = "";
        static string s_RemoteDeviceExports = "";
        static string s_PathOnRemoteDevice = "";
        static QNXOsVersion s_SelectedQnxOsVersion = QNXOsVersion.Neutrino71;

        static bool CheckMeasured(string member)
        {
            if (Compat.EditorUserBuildSettingsMeasured) return true;
            Stubs.NotImplemented(member);
            return false;
        }

        internal static BuildTarget DefaultHostStandaloneTarget =>
            OperatingSystem.IsMacOS() ? BuildTarget.StandaloneOSX
            : OperatingSystem.IsWindows() ? BuildTarget.StandaloneWindows64
            : BuildTarget.StandaloneLinux64;

        // ---- Platform settings & Base64 ----

        public static string GetPlatformSettings(string platformName, string name)
        {
            if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.GetPlatformSettings")) return default;
            return s_PlatformSettings.TryGetValue((platformName ?? "", name ?? ""), out var value) ? value : "";
        }

        public static string GetPlatformSettings(string buildTargetGroup, string platformName, string name) =>
            GetPlatformSettings(platformName, name);

        public static void SetPlatformSettings(string platformName, string name, string value)
        {
            if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.SetPlatformSettings")) return;
            s_PlatformSettings[(platformName ?? "", name ?? "")] = value ?? "";
        }

        public static void SetPlatformSettings(string buildTargetGroup, string buildTarget, string name, string value) =>
            SetPlatformSettings(buildTarget, name, value);

        internal static string EncodeBase64(string plainText)
        {
            if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.EncodeBase64")) return default;
            plainText ??= string.Empty;
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(plainText));
        }

        internal static string DecodeBase64(string base64Text)
        {
            if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.DecodeBase64")) return default;
            base64Text ??= string.Empty;
            try { return Encoding.UTF8.GetString(Convert.FromBase64String(base64Text)); }
            catch (FormatException) { return string.Empty; }
        }

        // ---- Standalone / Subtarget / Debugger ----

        public static BuildTarget selectedStandaloneTarget
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.selectedStandaloneTarget")
                ? (s_SelectedStandaloneTarget ?? DefaultHostStandaloneTarget)
                : default;
            set
            {
                if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.selectedStandaloneTarget")) return;
                string platformName = BuildPipeline.GetBuildTargetName(value);
                var architecture = GetPlatformSettings(platformName, kSettingArchitecture).ToLowerInvariant();
                switch (value)
                {
                    case BuildTarget.StandaloneWindows:
                        if (architecture != "x86")
                            SetPlatformSettings(platformName, kSettingArchitecture, OSArchitecture.x86.ToString());
                        break;
                    case BuildTarget.StandaloneWindows64:
                        if (architecture != "x64" && architecture != "arm64")
                            SetPlatformSettings(platformName, kSettingArchitecture, OSArchitecture.x64.ToString());
                        break;
                }
                s_SelectedStandaloneTarget = value;
            }
        }

        internal static StandaloneBuildSubtarget selectedStandaloneBuildSubtarget
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.selectedStandaloneBuildSubtarget") ? s_SelectedStandaloneBuildSubtarget : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.selectedStandaloneBuildSubtarget")) s_SelectedStandaloneBuildSubtarget = value; }
        }

        internal static int GetSelectedSubtargetFor(BuildTarget target)
        {
            if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.GetSelectedSubtargetFor")) return default;
            if (BuildPipeline.GetBuildTargetGroup(target) == BuildTargetGroup.Standalone)
                return (int)s_SelectedStandaloneBuildSubtarget;
            return target switch
            {
                BuildTarget.Android => (int)s_AndroidBuildSubtarget,
                BuildTarget.WebGL => (int)s_WebGLBuildSubtarget,
                _ => 0,
            };
        }

        internal static void SetSelectedSubtargetFor(BuildTarget target, int subtarget)
        {
            if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.SetSelectedSubtargetFor")) return;
            if (BuildPipeline.GetBuildTargetGroup(target) == BuildTargetGroup.Standalone)
            {
                s_SelectedStandaloneBuildSubtarget = (StandaloneBuildSubtarget)subtarget;
                return;
            }
            switch (target)
            {
                case BuildTarget.Android:
                    s_AndroidBuildSubtarget = (MobileTextureSubtarget)subtarget;
                    break;
                case BuildTarget.WebGL:
                    s_WebGLBuildSubtarget = (WebGLTextureSubtarget)subtarget;
                    break;
            }
        }

        internal static int GetActiveSubtargetFor(BuildTarget target)
        {
            if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.GetActiveSubtargetFor")) return default;
            if (BuildPipeline.GetBuildTargetGroup(target) == BuildTargetGroup.Standalone)
                return (int)standaloneBuildSubtarget;
            return target switch
            {
                BuildTarget.Android => (int)s_AndroidBuildSubtarget,
                BuildTarget.WebGL => (int)s_WebGLBuildSubtarget,
                _ => 0,
            };
        }

        [Obsolete("Use EditorUserBuildSettings.standaloneBuildSubtarget instead.")]
        public static bool enableHeadlessMode
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.enableHeadlessMode") && standaloneBuildSubtarget == StandaloneBuildSubtarget.Server;
            set
            {
                if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.enableHeadlessMode")) return;
                standaloneBuildSubtarget = value ? StandaloneBuildSubtarget.Server : StandaloneBuildSubtarget.Player;
            }
        }

        public static bool waitForManagedDebugger
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.waitForManagedDebugger")
                && GetPlatformSettings("Editor", kSettingWaitForManagedDebugger) == "true";
            set
            {
                if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.waitForManagedDebugger")) return;
                SetPlatformSettings("Editor", kSettingWaitForManagedDebugger, value ? "true" : "false");
            }
        }

        public static int managedDebuggerFixedPort
        {
            get
            {
                if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.managedDebuggerFixedPort")) return default;
                if (int.TryParse(GetPlatformSettings("Editor", kSettingManagedDebuggerFixedPort), out int value)
                    && value > 0 && value <= 65535)
                    return value;
                return 0;
            }
            set
            {
                if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.managedDebuggerFixedPort")) return;
                SetPlatformSettings("Editor", kSettingManagedDebuggerFixedPort, value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        // ---- Active target switching & callbacks ----

        [Obsolete("UnityEditor.activeBuildTargetChanged has been deprecated.Use UnityEditor.Build.IActiveBuildTargetChanged instead.")]
        public static Action activeBuildTargetChanged;

#pragma warning disable 618
        internal static void Internal_ActiveBuildTargetChanged()
        {
            if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.Internal_ActiveBuildTargetChanged")) return;
            activeBuildTargetChanged?.Invoke();
        }
#pragma warning restore 618

        [Obsolete("Please use SwitchActiveBuildTarget(BuildTargetGroup targetGroup, BuildTarget target)")]
        public static bool SwitchActiveBuildTarget(BuildTarget target)
        {
            if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.SwitchActiveBuildTarget")) return default;
            return SwitchActiveBuildTarget(BuildPipeline.GetBuildTargetGroup(target), target);
        }

        public static bool SwitchActiveBuildTarget(NamedBuildTarget namedBuildTarget, BuildTarget target)
        {
            if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.SwitchActiveBuildTarget")) return default;
            var platform = BuildPlatforms.instance.BuildPlatformFromNamedBuildTarget(namedBuildTarget);
            if (BuildPipeline.GetBuildTargetGroup(target) != platform.namedBuildTarget.ToBuildTargetGroup())
            {
                Debug.LogError($"Build target {target} must be part of the {platform.namedBuildTarget.TargetName} group");
                return false;
            }
            if (platform is BuildPlatformWithSubtarget withSubtarget)
            {
                if (target == activeBuildTarget && (int)standaloneBuildSubtarget == withSubtarget.subtarget)
                    return true;
                Debug.LogError("[Unbound] Switching the build target while playing is not supported; restart with --target.");
                return false;
            }
            return SwitchActiveBuildTarget(platform.namedBuildTarget.ToBuildTargetGroup(), target);
        }

        public static bool SwitchActiveBuildTargetAsync(BuildTargetGroup targetGroup, BuildTarget target)
        {
            if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.SwitchActiveBuildTargetAsync")) return default;
            return SwitchActiveBuildTarget(targetGroup, target);
        }

        // ---- Texture override & general build flags ----

        public static int overrideMaxTextureSize
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.overrideMaxTextureSize") ? s_OverrideMaxTextureSize : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.overrideMaxTextureSize")) s_OverrideMaxTextureSize = value; }
        }

        public static OverrideTextureCompression overrideTextureCompression
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.overrideTextureCompression") ? s_OverrideTextureCompression : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.overrideTextureCompression")) s_OverrideTextureCompression = value; }
        }

        public static bool explicitNullChecks
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.explicitNullChecks") && s_ExplicitNullChecks;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.explicitNullChecks")) s_ExplicitNullChecks = value; }
        }

        public static bool explicitDivideByZeroChecks
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.explicitDivideByZeroChecks") && s_ExplicitDivideByZeroChecks;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.explicitDivideByZeroChecks")) s_ExplicitDivideByZeroChecks = value; }
        }

        public static bool explicitArrayBoundsChecks
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.explicitArrayBoundsChecks") && s_ExplicitArrayBoundsChecks;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.explicitArrayBoundsChecks")) s_ExplicitArrayBoundsChecks = value; }
        }

        public static bool buildWithDeepProfilingSupport
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.buildWithDeepProfilingSupport") && s_BuildWithDeepProfilingSupport;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.buildWithDeepProfilingSupport")) s_BuildWithDeepProfilingSupport = value; }
        }

        public static bool waitForPlayerConnection
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.waitForPlayerConnection") && s_WaitForPlayerConnection;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.waitForPlayerConnection")) s_WaitForPlayerConnection = value; }
        }

        public static bool installInBuildFolder
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.installInBuildFolder") && s_InstallInBuildFolder;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.installInBuildFolder")) s_InstallInBuildFolder = value; }
        }

        // ---- Apple / Xcode / Symlink ----

        [Obsolete("EditorUserBuildSettings.symlinkLibraries is obsolete. Use EditorUserBuildSettings.symlinkSources instead (UnityUpgradable) -> [UnityEditor] EditorUserBuildSettings.symlinkSources", false)]
        public static bool symlinkLibraries
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.symlinkLibraries") && symlinkSources;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.symlinkLibraries")) symlinkSources = value; }
        }

        public static bool symlinkSources
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.symlinkSources") && s_SymlinkSources;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.symlinkSources")) s_SymlinkSources = value; }
        }

        internal static bool symlinkTrampoline
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.symlinkTrampoline") && s_SymlinkTrampoline;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.symlinkTrampoline")) s_SymlinkTrampoline = value; }
        }

        public static XcodeBuildConfig iOSXcodeBuildConfig
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.iOSXcodeBuildConfig") ? s_IOSXcodeBuildConfig : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.iOSXcodeBuildConfig")) s_IOSXcodeBuildConfig = value; }
        }

        public static XcodeBuildConfig macOSXcodeBuildConfig
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.macOSXcodeBuildConfig") ? s_MacOSXcodeBuildConfig : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.macOSXcodeBuildConfig")) s_MacOSXcodeBuildConfig = value; }
        }

#pragma warning disable 618
        [Obsolete("iOSBuildConfigType is obsolete. Use iOSXcodeBuildConfig instead (UnityUpgradable) -> iOSXcodeBuildConfig", true)]
        public static iOSBuildType iOSBuildConfigType
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.iOSBuildConfigType") ? (iOSBuildType)iOSXcodeBuildConfig : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.iOSBuildConfigType")) iOSXcodeBuildConfig = (XcodeBuildConfig)value; }
        }
#pragma warning restore 618

        internal static AppleBuildAndRunType appleBuildAndRunType
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.appleBuildAndRunType") ? s_AppleBuildAndRunType : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.appleBuildAndRunType")) s_AppleBuildAndRunType = value; }
        }

        internal static string appleDeviceId
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.appleDeviceId") ? s_AppleDeviceId : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.appleDeviceId")) s_AppleDeviceId = value ?? ""; }
        }

        // ---- Android ----

        public static MobileTextureSubtarget androidBuildSubtarget
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.androidBuildSubtarget") ? s_AndroidBuildSubtarget : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.androidBuildSubtarget")) s_AndroidBuildSubtarget = value; }
        }

        public static AndroidBuildSystem androidBuildSystem
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.androidBuildSystem") ? s_AndroidBuildSystem : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.androidBuildSystem")) s_AndroidBuildSystem = value; }
        }

        public static AndroidBuildType androidBuildType
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.androidBuildType") ? s_AndroidBuildType : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.androidBuildType")) s_AndroidBuildType = value; }
        }

        [Obsolete("androidUseLegacySdkTools has been deprecated. It does not have any effect.")]
        public static bool androidUseLegacySdkTools
        {
            get { CheckMeasured("UnityEditor.EditorUserBuildSettings.androidUseLegacySdkTools"); return false; }
            set { CheckMeasured("UnityEditor.EditorUserBuildSettings.androidUseLegacySdkTools"); }
        }

#pragma warning disable 618
        [Obsolete("androidCreateSymbolsZip has been deprecated. Use UnityEditor.Android.UserBuildSettings.DebugSymbols.level property")]
        public static bool androidCreateSymbolsZip
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.androidCreateSymbolsZip")
                && androidCreateSymbols != AndroidCreateSymbols.Disabled;
            set
            {
                if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.androidCreateSymbolsZip")) return;
                androidCreateSymbols = value ? AndroidCreateSymbols.Public : AndroidCreateSymbols.Disabled;
            }
        }

        [Obsolete("androidCreateSymbols has been deprecated. Use UnityEditor.Android.UserBuildSettings.DebugSymbols.level property")]
        public static AndroidCreateSymbols androidCreateSymbols
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.androidCreateSymbols") ? s_AndroidCreateSymbols : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.androidCreateSymbols")) s_AndroidCreateSymbols = value; }
        }

        [Obsolete("androidETC2Fallback is obsolete and has no effect. It will be removed in a subsequent Unity release.")]
        public static AndroidETC2Fallback androidETC2Fallback
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.androidETC2Fallback") ? AndroidETC2Fallback.Quality32Bit : default;
            set { CheckMeasured("UnityEditor.EditorUserBuildSettings.androidETC2Fallback"); }
        }

        [Obsolete("androidDebugMinification is obsolete. Use PlayerSettings.Android.minifyDebug")]
        public static AndroidMinification androidDebugMinification
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.androidDebugMinification")
                ? (PlayerSettings.Android.minifyDebug ? AndroidMinification.Gradle : AndroidMinification.None)
                : default;
            set
            {
                if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.androidDebugMinification")) return;
                PlayerSettings.Android.minifyDebug = value != AndroidMinification.None;
            }
        }

        [Obsolete("androidReleaseMinification is obsolete. Use PlayerSettings.Android.minifyRelease")]
        public static AndroidMinification androidReleaseMinification
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.androidReleaseMinification")
                ? (PlayerSettings.Android.minifyRelease ? AndroidMinification.Gradle : AndroidMinification.None)
                : default;
            set
            {
                if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.androidReleaseMinification")) return;
                PlayerSettings.Android.minifyRelease = value != AndroidMinification.None;
            }
        }
#pragma warning restore 618

        internal static string androidDeviceSocketAddress
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.androidDeviceSocketAddress") ? s_AndroidDeviceSocketAddress : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.androidDeviceSocketAddress")) s_AndroidDeviceSocketAddress = value ?? ""; }
        }

        internal static string androidCurrentDeploymentTargetId
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.androidCurrentDeploymentTargetId") ? s_AndroidCurrentDeploymentTargetId : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.androidCurrentDeploymentTargetId")) s_AndroidCurrentDeploymentTargetId = value ?? ""; }
        }

        // ---- WebGL & Compression ----

        public static WebGLTextureSubtarget webGLBuildSubtarget
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.webGLBuildSubtarget") ? s_WebGLBuildSubtarget : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.webGLBuildSubtarget")) s_WebGLBuildSubtarget = value; }
        }

        public static string webGLClientBrowserPath
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.webGLClientBrowserPath") ? s_WebGLClientBrowserPath : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.webGLClientBrowserPath")) s_WebGLClientBrowserPath = value ?? ""; }
        }

        public static WebGLClientBrowserType webGLClientBrowserType
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.webGLClientBrowserType") ? s_WebGLClientBrowserType : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.webGLClientBrowserType")) s_WebGLClientBrowserType = value; }
        }

        internal static WebGLClientPlatform webGLClientPlatform
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.webGLClientPlatform") ? s_WebGLClientPlatform : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.webGLClientPlatform")) s_WebGLClientPlatform = value; }
        }

        [Obsolete("Building with pre-built Engine option is no longer supported.", true)]
        public static bool webGLUsePreBuiltUnityEngine
        {
            get { CheckMeasured("UnityEditor.EditorUserBuildSettings.webGLUsePreBuiltUnityEngine"); return false; }
            set { CheckMeasured("UnityEditor.EditorUserBuildSettings.webGLUsePreBuiltUnityEngine"); }
        }

        internal static Compression GetCompressionType(BuildTargetGroup targetGroup)
        {
            if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.GetCompressionType")) return default;
            return s_Compressions.TryGetValue(targetGroup, out var type) ? type : (Compression)(-1);
        }

        internal static void SetCompressionType(BuildTargetGroup targetGroup, Compression type)
        {
            if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.SetCompressionType")) return;
            s_Compressions[targetGroup] = type;
        }

        // ---- WSA / Windows Device Portal ----

#pragma warning disable 618
        [Obsolete("EditorUserBuildSettings.wsaSubtarget is obsolete and has no effect. It will be removed in a subsequent Unity release.")]
        public static WSASubtarget wsaSubtarget
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaSubtarget") ? WSASubtarget.AnyDevice : default;
            set { CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaSubtarget"); }
        }

        [Obsolete("EditorUserBuildSettings.wsaSDK is obsolete and has no effect.It will be removed in a subsequent Unity release.")]
        public static WSASDK wsaSDK
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaSDK") ? WSASDK.UWP : default;
            set { CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaSDK"); }
        }
#pragma warning restore 618

        public static WSAUWPBuildType wsaUWPBuildType
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaUWPBuildType") ? s_WsaUWPBuildType : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaUWPBuildType")) s_WsaUWPBuildType = value; }
        }

        public static string wsaUWPSDK
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaUWPSDK") ? s_WsaUWPSDK : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaUWPSDK")) s_WsaUWPSDK = value ?? ""; }
        }

        public static string wsaMinUWPSDK
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaMinUWPSDK") ? s_WsaMinUWPSDK : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaMinUWPSDK")) s_WsaMinUWPSDK = value ?? ""; }
        }

        public static string wsaArchitecture
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaArchitecture") ? s_WsaArchitecture : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaArchitecture")) s_WsaArchitecture = value ?? ""; }
        }

        public static string wsaUWPVisualStudioVersion
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaUWPVisualStudioVersion") ? s_WsaUWPVisualStudioVersion : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaUWPVisualStudioVersion")) s_WsaUWPVisualStudioVersion = value ?? ""; }
        }

        public static string windowsDevicePortalAddress
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.windowsDevicePortalAddress") ? s_WindowsDevicePortalAddress : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.windowsDevicePortalAddress")) s_WindowsDevicePortalAddress = value ?? ""; }
        }

        public static string windowsDevicePortalUsername
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.windowsDevicePortalUsername") ? s_WindowsDevicePortalUsername : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.windowsDevicePortalUsername")) s_WindowsDevicePortalUsername = value ?? ""; }
        }

        public static string windowsDevicePortalPassword
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.windowsDevicePortalPassword")
                ? DecodeBase64(s_WindowsDevicePortalPasswordEncoded)
                : default;
            set
            {
                if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.windowsDevicePortalPassword")) return;
                s_WindowsDevicePortalPasswordEncoded = EncodeBase64(value);
            }
        }

        public static WSABuildAndRunDeployTarget wsaBuildAndRunDeployTarget
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaBuildAndRunDeployTarget") ? s_WsaBuildAndRunDeployTarget : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.wsaBuildAndRunDeployTarget")) s_WsaBuildAndRunDeployTarget = value; }
        }

        public static WindowsBuildAndRunDeployTarget windowsBuildAndRunDeployTarget
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.windowsBuildAndRunDeployTarget") ? s_WindowsBuildAndRunDeployTarget : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.windowsBuildAndRunDeployTarget")) s_WindowsBuildAndRunDeployTarget = value; }
        }

        // ---- PS4 ----

        public static PS4BuildSubtarget ps4BuildSubtarget
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.ps4BuildSubtarget") ? s_Ps4BuildSubtarget : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.ps4BuildSubtarget")) s_Ps4BuildSubtarget = value; }
        }

        public static PS4HardwareTarget ps4HardwareTarget
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.ps4HardwareTarget") ? s_Ps4HardwareTarget : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.ps4HardwareTarget")) s_Ps4HardwareTarget = value; }
        }

        public static bool needSubmissionMaterials
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.needSubmissionMaterials") && s_NeedSubmissionMaterials;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.needSubmissionMaterials")) s_NeedSubmissionMaterials = value; }
        }

        [Obsolete("EditorUserBuildSettings.compressWithPsArc is obsolete and has no effect. It will be removed in a subsequent Unity release.")]
        public static bool compressWithPsArc
        {
            get { CheckMeasured("UnityEditor.EditorUserBuildSettings.compressWithPsArc"); return false; }
            set { CheckMeasured("UnityEditor.EditorUserBuildSettings.compressWithPsArc"); }
        }

        public static bool forceInstallation
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.forceInstallation") && s_ForceInstallation;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.forceInstallation")) s_ForceInstallation = value; }
        }

        public static bool movePackageToDiscOuterEdge
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.movePackageToDiscOuterEdge") && s_MovePackageToDiscOuterEdge;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.movePackageToDiscOuterEdge")) s_MovePackageToDiscOuterEdge = value; }
        }

        public static bool compressFilesInPackage
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.compressFilesInPackage") && s_CompressFilesInPackage;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.compressFilesInPackage")) s_CompressFilesInPackage = value; }
        }

        // ---- Xbox (deprecated XDK) ----

        [Obsolete("The XDK Xbox One platform was removed in 2021.1", true)]
        public static int streamingInstallLaunchRange
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.streamingInstallLaunchRange") ? s_StreamingInstallLaunchRange : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.streamingInstallLaunchRange")) s_StreamingInstallLaunchRange = value; }
        }

        [Obsolete("The XDK Xbox One platform was removed in 2021.1", true)]
        public static XboxBuildSubtarget xboxBuildSubtarget
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.xboxBuildSubtarget") ? s_XboxBuildSubtarget : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.xboxBuildSubtarget")) s_XboxBuildSubtarget = value; }
        }

#pragma warning disable 618
        [Obsolete("The XDK Xbox One platform was removed in 2021.1", true)]
        public static XboxOneDeployMethod xboxOneDeployMethod
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.xboxOneDeployMethod") ? (XboxOneDeployMethod)s_XboxOneDeployMethod : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.xboxOneDeployMethod")) s_XboxOneDeployMethod = (int)value; }
        }

        [Obsolete("The XDK Xbox One platform was removed in 2021.1", false)]
        public static XboxOneDeployDrive xboxOneDeployDrive
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.xboxOneDeployDrive") ? s_XboxOneDeployDrive : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.xboxOneDeployDrive")) s_XboxOneDeployDrive = value; }
        }
#pragma warning restore 618

        [Obsolete("xboxOneUsername is deprecated, it is unnecessary and non-functional.")]
        public static string xboxOneUsername
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.xboxOneUsername") ? s_XboxOneUsername : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.xboxOneUsername")) s_XboxOneUsername = value; }
        }

        [Obsolete("xboxOneNetworkSharePath is deprecated, it is unnecessary and non-functional.")]
        public static string xboxOneNetworkSharePath
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.xboxOneNetworkSharePath") ? s_XboxOneNetworkSharePath : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.xboxOneNetworkSharePath")) s_XboxOneNetworkSharePath = value; }
        }

        [Obsolete("The XDK Xbox One platform was removed in 2021.1", false)]
        public static string xboxOneAdditionalDebugPorts
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.xboxOneAdditionalDebugPorts") ? s_XboxOneAdditionalDebugPorts : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.xboxOneAdditionalDebugPorts")) s_XboxOneAdditionalDebugPorts = value; }
        }

        [Obsolete("The XDK Xbox One platform was removed in 2021.1", false)]
        public static bool xboxOneRebootIfDeployFailsAndRetry
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.xboxOneRebootIfDeployFailsAndRetry") && s_XboxOneRebootIfDeployFailsAndRetry;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.xboxOneRebootIfDeployFailsAndRetry")) s_XboxOneRebootIfDeployFailsAndRetry = value; }
        }

        // ---- Nintendo Switch ----

        public static bool switchCreateRomFile
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchCreateRomFile") && s_SwitchCreateRomFile;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchCreateRomFile")) s_SwitchCreateRomFile = value; }
        }

        public static bool switchEnableRomCompression
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchEnableRomCompression") && s_SwitchEnableRomCompression;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchEnableRomCompression")) s_SwitchEnableRomCompression = value; }
        }

        public static bool switchSaveADF
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchSaveADF") && s_SwitchSaveADF;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchSaveADF")) s_SwitchSaveADF = value; }
        }

        public static SwitchRomCompressionType switchRomCompressionType
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchRomCompressionType") ? s_SwitchRomCompressionType : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchRomCompressionType")) s_SwitchRomCompressionType = value; }
        }

        public static int switchRomCompressionLevel
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchRomCompressionLevel") ? s_SwitchRomCompressionLevel : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchRomCompressionLevel")) s_SwitchRomCompressionLevel = value; }
        }

        public static string switchRomCompressionConfig
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchRomCompressionConfig") ? s_SwitchRomCompressionConfig : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchRomCompressionConfig")) s_SwitchRomCompressionConfig = value ?? ""; }
        }

        public static bool switchNVNGraphicsDebugger
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchNVNGraphicsDebugger") && s_SwitchNVNGraphicsDebugger;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchNVNGraphicsDebugger")) s_SwitchNVNGraphicsDebugger = value; }
        }

        public static bool generateNintendoSwitchShaderInfo
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.generateNintendoSwitchShaderInfo") && s_GenerateNintendoSwitchShaderInfo;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.generateNintendoSwitchShaderInfo")) s_GenerateNintendoSwitchShaderInfo = value; }
        }

        public static bool switchNVNShaderDebugging
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchNVNShaderDebugging") && s_SwitchNVNShaderDebugging;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchNVNShaderDebugging")) s_SwitchNVNShaderDebugging = value; }
        }

        [Obsolete("switchNVNAftermath is deprecated, use switchNVNAftermathLevel instead.")]
        public static bool switchNVNAftermath
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchNVNAftermath") && s_SwitchNVNAftermath;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchNVNAftermath")) s_SwitchNVNAftermath = value; }
        }

        public static int switchNVNAftermathLevel
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchNVNAftermathLevel") ? s_SwitchNVNAftermathLevel : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchNVNAftermathLevel")) s_SwitchNVNAftermathLevel = value; }
        }

        [Obsolete("switchNVNDrawValidation is deprecated, use switchNVNDrawValidation_Heavy instead.")]
        public static bool switchNVNDrawValidation
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchNVNDrawValidation") && switchNVNDrawValidation_Heavy;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchNVNDrawValidation")) switchNVNDrawValidation_Heavy = value; }
        }

        public static bool switchNVNDrawValidation_Light
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchNVNDrawValidation_Light") && s_SwitchNVNDrawValidationLight;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchNVNDrawValidation_Light")) s_SwitchNVNDrawValidationLight = value; }
        }

        public static bool switchNVNDrawValidation_Heavy
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchNVNDrawValidation_Heavy") && s_SwitchNVNDrawValidationHeavy;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchNVNDrawValidation_Heavy")) s_SwitchNVNDrawValidationHeavy = value; }
        }

        public static bool switchEnableMemoryTracker
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchEnableMemoryTracker") && s_SwitchEnableMemoryTracker;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchEnableMemoryTracker")) s_SwitchEnableMemoryTracker = value; }
        }

        public static bool switchWaitForMemoryTrackerOnStartup
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchWaitForMemoryTrackerOnStartup") && s_SwitchWaitForMemoryTrackerOnStartup;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchWaitForMemoryTrackerOnStartup")) s_SwitchWaitForMemoryTrackerOnStartup = value; }
        }

        public static bool switchEnableDebugPad
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchEnableDebugPad") && s_SwitchEnableDebugPad;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchEnableDebugPad")) s_SwitchEnableDebugPad = value; }
        }

        [Obsolete("EditorUserBuildSettings.switchRedirectWritesToHostMount is obsolete. Use EditorUserBuildSettings.switchEnableHostIO instead (UnityUpgradable) -> switchEnableHostIO", false)]
        public static bool switchRedirectWritesToHostMount
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchRedirectWritesToHostMount") && switchEnableHostIO;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchRedirectWritesToHostMount")) switchEnableHostIO = value; }
        }

        public static bool switchEnableHostIO
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchEnableHostIO") && s_SwitchEnableHostIO;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchEnableHostIO")) s_SwitchEnableHostIO = value; }
        }

        public static bool switchHTCSScriptDebugging
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchHTCSScriptDebugging") && s_SwitchHTCSScriptDebugging;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchHTCSScriptDebugging")) s_SwitchHTCSScriptDebugging = value; }
        }

        public static bool switchUseLegacyNvnPoolAllocator
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchUseLegacyNvnPoolAllocator") && s_SwitchUseLegacyNvnPoolAllocator;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchUseLegacyNvnPoolAllocator")) s_SwitchUseLegacyNvnPoolAllocator = value; }
        }

        public static bool switchEnableUnpublishableErrors
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchEnableUnpublishableErrors") && s_SwitchEnableUnpublishableErrors;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.switchEnableUnpublishableErrors")) s_SwitchEnableUnpublishableErrors = value; }
        }

        internal static SwitchShaderCompilerConfig switchShaderCompilerConfig
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.switchShaderCompilerConfig") ? s_SwitchShaderCompilerConfig : default;
            set
            {
                if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.switchShaderCompilerConfig")) return;
                value.debugInfoOutputPath ??= "";
                s_SwitchShaderCompilerConfig = value;
            }
        }

        // ---- Embedded Linux / QNX / Remote device ----

        public static bool remoteDeviceInfo
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.remoteDeviceInfo") && s_RemoteDeviceInfo;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.remoteDeviceInfo")) s_RemoteDeviceInfo = value; }
        }

        public static string remoteDeviceAddress
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.remoteDeviceAddress") ? s_RemoteDeviceAddress : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.remoteDeviceAddress")) s_RemoteDeviceAddress = value ?? ""; }
        }

        public static string remoteDeviceUsername
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.remoteDeviceUsername") ? s_RemoteDeviceUsername : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.remoteDeviceUsername")) s_RemoteDeviceUsername = value ?? ""; }
        }

        public static string remoteDeviceExports
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.remoteDeviceExports") ? s_RemoteDeviceExports : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.remoteDeviceExports")) s_RemoteDeviceExports = value ?? ""; }
        }

        public static string pathOnRemoteDevice
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.pathOnRemoteDevice") ? s_PathOnRemoteDevice : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.pathOnRemoteDevice")) s_PathOnRemoteDevice = value ?? ""; }
        }

#pragma warning disable 618
        [Obsolete("EditorUserBuildSettings.selectedEmbeddedLinuxArchitecture is deprecated. EmbeddedLinux.Settings.architecture instead. (UnityUpgradable) -> [UnityEditor.EmbeddedLinux.Extensions] UnityEditor.EmbeddedLinux.Settings.architecture", false)]
        public static EmbeddedLinuxArchitecture selectedEmbeddedLinuxArchitecture
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.selectedEmbeddedLinuxArchitecture") ? s_SelectedEmbeddedLinuxArchitecture : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.selectedEmbeddedLinuxArchitecture")) s_SelectedEmbeddedLinuxArchitecture = value; }
        }

        [Obsolete("EditorUserBuildSettings.selectedQnxOsVersion is deprecated. Use QNX.Settings.osVersion instead. (UnityUpgradable) -> [UnityEditor.QNX.Extensions] UnityEditor.QNX.Settings.osVersion", false)]
        public static QNXOsVersion selectedQnxOsVersion
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.selectedQnxOsVersion") ? s_SelectedQnxOsVersion : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.selectedQnxOsVersion")) s_SelectedQnxOsVersion = value; }
        }

        [Obsolete("EditorUserBuildSettings.selectedQnxArchitecture is deprecated. Use QNX.Settings.architecture instead. (UnityUpgradable) -> [UnityEditor.QNX.Extensions] UnityEditor.QNX.Settings.architecture", false)]
        public static QNXArchitecture selectedQnxArchitecture
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.selectedQnxArchitecture") ? s_SelectedQnxArchitecture : default;
            set { if (CheckMeasured("UnityEditor.EditorUserBuildSettings.selectedQnxArchitecture")) s_SelectedQnxArchitecture = value; }
        }
#pragma warning restore 618

        // ---- Obsolete constants ----

        [Obsolete("forceOptimizeScriptCompilation is obsolete - will always return false. Control script optimization using the 'IL2CPP optimization level' configuration in Player Settings / Other.")]
        public static bool forceOptimizeScriptCompilation
        {
            get { CheckMeasured("UnityEditor.EditorUserBuildSettings.forceOptimizeScriptCompilation"); return false; }
        }

        [Obsolete("Use PlayerSettings.SetIl2CppCodeGeneration and PlayerSettings.GetIl2CppCodeGeneration instead.", true)]
        public static Il2CppCodeGeneration il2CppCodeGeneration
        {
            get => CheckMeasured("UnityEditor.EditorUserBuildSettings.il2CppCodeGeneration") ? Il2CppCodeGeneration.OptimizeSpeed : default;
            set
            {
                if (!CheckMeasured("UnityEditor.EditorUserBuildSettings.il2CppCodeGeneration")) return;
                Debug.LogWarning("EditorUserBuildSettings.il2CppCodeGeneration is obsolete. Please use PlayerSettings.SetIl2CppCodeGeneration and PlayerSettings.GetIl2CppCodeGeneration instead.");
            }
        }
    }
}
