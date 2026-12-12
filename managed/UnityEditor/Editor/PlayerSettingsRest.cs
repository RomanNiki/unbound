using System;
using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;
using Unbound.Runtime;
using UnityEditor.Build;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityEditor
{
    public enum ScriptingImplementation
    {
        Mono2x = 0,
        IL2CPP = 1,
        WinRTDotNET = 2,
        [global::System.Obsolete("CoreCLR support is still a work in progress and is disabled for now.")] CoreCLR = 3,
    }

    public enum Il2CppCompilerConfiguration
    {
        Debug = 0,
        Release = 1,
        Master = 2,
    }

    public enum Il2CppStacktraceInformation
    {
        MethodOnly = 0,
        MethodFileLineNumber = 1,
    }

    public enum ManagedStrippingLevel
    {
        Disabled = 0,
        Low = 1,
        Medium = 2,
        High = 3,
        Minimal = 4,
    }

    public enum StereoRenderingPath
    {
        MultiPass = 0,
        SinglePass = 1,
        Instancing = 2,
    }

    [global::System.Obsolete("The Display Resolution Dialog has been removed.", false)]
    public enum ResolutionDialogSetting
    {
        Disabled = 0,
        Enabled = 1,
        HiddenByDefault = 2,
    }

    public enum InsecureHttpOption
    {
        NotAllowed = 0,
        DevelopmentOnly = 1,
        AlwaysAllowed = 2,
    }

    public enum UIOrientation
    {
        Portrait = 0,
        PortraitUpsideDown = 1,
        LandscapeRight = 2,
        LandscapeLeft = 3,
        AutoRotation = 4,
    }

    [global::System.Flags]
    public enum AndroidArchitecture : uint
    {
        None = 0U,
        ARMv7 = 1U,
        ARM64 = 2U,
        [global::System.Obsolete("X86 is no longer supported.")] X86 = 4U,
        X86_64 = 8U,
        All = 4294967295U,
    }

    [global::System.Flags]
    public enum AndroidApplicationEntry : uint
    {
        Activity = 1U,
        GameActivity = 2U,
    }

    /// <summary>
    /// Additional PlayerSettings and PlayerSettings.Android properties and per-platform maps/vectors
    /// backed by ProjectSettings/ProjectSettings.asset (measured on Unity 6000.0.71f1,
    /// tests/projects/playersettingsrest).
    /// </summary>
    public sealed partial class PlayerSettings
    {
        static ResolutionDialogSetting s_DisplayResolutionDialog = ResolutionDialogSetting.Disabled;

        internal static void ResetSessionOnlyState()
        {
            s_DisplayResolutionDialog = ResolutionDialogSetting.Disabled;
            Android.s_KeystorePass = "";
            Android.s_KeyaliasPass = "";
        }

        static bool EditProjectSettings(string member, Action<YText> change)
        {
            if (SettingsAssets.ReadBody("ProjectSettings") == null)
            {
                Stubs.Ignored(member, "the project has no readable ProjectSettings.asset");
                return false;
            }
            SettingsAssets.Edit("ProjectSettings", change);
            return true;
        }

        static void RequireValidTarget(NamedBuildTarget buildTarget)
        {
            if (string.IsNullOrEmpty(buildTarget.TargetName))
                throw new ArgumentException($"The provided target platform group name ({buildTarget.TargetName}) is not valid.");
        }

        static bool TryReadTargetInt(string key, NamedBuildTarget buildTarget, out int value)
        {
            value = 0;
            if (string.IsNullOrEmpty(buildTarget.TargetName)) return false;
            var text = SettingsAssets.ReadBody("ProjectSettings")?.Get(key)?.Get(buildTarget.TargetName)?.Text;
            return text != null && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        static void WriteTargetInt(string member, string key, NamedBuildTarget buildTarget, int value)
        {
            RequireValidTarget(buildTarget);
            EditProjectSettings(member, body => SetTargetScalar(body, key, buildTarget.TargetName, value.ToString(CultureInfo.InvariantCulture)));
        }

        static void SetTargetScalar(YText body, string key, string target, string scalar)
        {
            var map = body.Get(key);
            if (map?.Kind != YKind.Map) map = YText.Map();
            map.Flow = false;
            map.Raw = null;
            SettingsAssets.SetInOrdinalOrder(map, target, YText.Scalar(scalar));
            body.Set(key, map);
        }

        static uint StoredUInt(string key, uint fallback) =>
            long.TryParse(SettingsAssets.Value("ProjectSettings", key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? unchecked((uint)value)
                : fallback;

        static void StoreChecked(string member, string key, int value) =>
            EditProjectSettings(member, body => body.Set(key, YText.Scalar(value.ToString(CultureInfo.InvariantCulture))));

        static void StoreCheckedUInt(string member, string key, uint value) =>
            EditProjectSettings(member, body => body.Set(key, YText.Scalar(value.ToString(CultureInfo.InvariantCulture))));

        static void SaveChecked(string member, string key, string value) =>
            EditProjectSettings(member, body => body.Set(key, YText.Scalar(UnityYamlWriter.Scalar(value ?? ""))));

        static bool IsMeasuredNamedTarget(NamedBuildTarget buildTarget) =>
            buildTarget == NamedBuildTarget.Standalone
            || buildTarget == NamedBuildTarget.Android
            || buildTarget == NamedBuildTarget.iOS
            || buildTarget == NamedBuildTarget.WebGL
            || buildTarget == NamedBuildTarget.Server
            || buildTarget == NamedBuildTarget.Unknown;

        static bool IsMeasuredBuildTarget(BuildTarget platform) => platform switch
        {
            BuildTarget.StandaloneWindows64 => true,
            BuildTarget.StandaloneOSX => true,
            BuildTarget.StandaloneLinux64 => true,
            BuildTarget.Android => true,
            BuildTarget.iOS => true,
            BuildTarget.WebGL => true,
            _ => false,
        };

        static void NoteUnmeasuredDefault(string member, bool platformMeasured = true)
        {
            if (!Compat.PlayerSettingsDefaultsMeasured)
                Stubs.Ignored(member, "per-platform PlayerSettings defaults are only measured for Unity 6000.0");
            else if (!platformMeasured)
                Stubs.Ignored(member, "per-platform PlayerSettings defaults are only measured for Standalone, Android, iOS, WebGL, and Server");
        }

        static ScriptingImplementation DefaultScriptingBackendForGroup(BuildTargetGroup group) => group switch
        {
            BuildTargetGroup.Android => ScriptingImplementation.IL2CPP,
            BuildTargetGroup.iOS => ScriptingImplementation.IL2CPP,
            BuildTargetGroup.WebGL => ScriptingImplementation.IL2CPP,
            BuildTargetGroup.tvOS => ScriptingImplementation.IL2CPP,
            BuildTargetGroup.VisionOS => ScriptingImplementation.IL2CPP,
            BuildTargetGroup.WSA => ScriptingImplementation.IL2CPP,
            BuildTargetGroup.PS4 => ScriptingImplementation.IL2CPP,
            BuildTargetGroup.PS5 => ScriptingImplementation.IL2CPP,
            BuildTargetGroup.XboxOne => ScriptingImplementation.IL2CPP,
            BuildTargetGroup.GameCoreXboxOne => ScriptingImplementation.IL2CPP,
            BuildTargetGroup.GameCoreXboxSeries => ScriptingImplementation.IL2CPP,
            BuildTargetGroup.Switch => ScriptingImplementation.IL2CPP,
            BuildTargetGroup.Switch2 => ScriptingImplementation.IL2CPP,
            _ => ScriptingImplementation.Mono2x,
        };

        // ---- Per-platform maps (NamedBuildTarget + obsolete BuildTargetGroup overloads) ----

        public static ScriptingImplementation GetDefaultScriptingBackend(NamedBuildTarget buildTarget)
        {
            NoteUnmeasuredDefault("UnityEditor.PlayerSettings.GetDefaultScriptingBackend", IsMeasuredNamedTarget(buildTarget));
            return DefaultScriptingBackendForGroup(buildTarget.ToBuildTargetGroup());
        }

        [global::System.Obsolete("Use GetDefaultScriptingBackend(NamedBuildTarget buildTarget) instead")]
        public static ScriptingImplementation GetDefaultScriptingBackend(BuildTargetGroup targetGroup) =>
            GetDefaultScriptingBackend(NamedBuildTarget.FromBuildTargetGroup(targetGroup));

        public static ScriptingImplementation GetScriptingBackend(NamedBuildTarget buildTarget)
        {
            if (TryReadTargetInt("scriptingBackend", buildTarget, out var value))
                return (ScriptingImplementation)value;
            NoteUnmeasuredDefault("UnityEditor.PlayerSettings.GetScriptingBackend", IsMeasuredNamedTarget(buildTarget));
            return DefaultScriptingBackendForGroup(buildTarget.ToBuildTargetGroup());
        }

        [global::System.Obsolete("Use GetScriptingBackend(NamedBuildTarget buildTarget) instead")]
        public static ScriptingImplementation GetScriptingBackend(BuildTargetGroup targetGroup) =>
            GetScriptingBackend(NamedBuildTarget.FromBuildTargetGroup(targetGroup));

        public static void SetScriptingBackend(NamedBuildTarget buildTarget, ScriptingImplementation backend) =>
            WriteTargetInt("UnityEditor.PlayerSettings.SetScriptingBackend", "scriptingBackend", buildTarget, (int)backend);

        [global::System.Obsolete("Use SetScriptingBackend(NamedBuildTarget buildTarget, ScriptingImplementation backend) instead")]
        public static void SetScriptingBackend(BuildTargetGroup targetGroup, ScriptingImplementation backend) =>
            SetScriptingBackend(NamedBuildTarget.FromBuildTargetGroup(targetGroup), backend);

        public static ApiCompatibilityLevel GetApiCompatibilityLevel(NamedBuildTarget buildTarget)
        {
            if (TryReadTargetInt("apiCompatibilityLevelPerPlatform", buildTarget, out var value))
                return (ApiCompatibilityLevel)value;
            return (ApiCompatibilityLevel)StoredInt("apiCompatibilityLevel", (int)ApiCompatibilityLevel.NET_Standard_2_0);
        }

        [global::System.Obsolete("Use GetApiCompatibilityLevel(NamedBuildTarget buildTarget) instead")]
        public static ApiCompatibilityLevel GetApiCompatibilityLevel(BuildTargetGroup buildTargetGroup) =>
            GetApiCompatibilityLevel(NamedBuildTarget.FromBuildTargetGroup(buildTargetGroup));

        public static void SetApiCompatibilityLevel(NamedBuildTarget buildTarget, ApiCompatibilityLevel value) =>
            WriteTargetInt("UnityEditor.PlayerSettings.SetApiCompatibilityLevel", "apiCompatibilityLevelPerPlatform", buildTarget, (int)value);

        [global::System.Obsolete("Use SetApiCompatibilityLevel(NamedBuildTarget buildTarget, ApiCompatibilityLevel value) instead")]
        public static void SetApiCompatibilityLevel(BuildTargetGroup buildTargetGroup, ApiCompatibilityLevel value) =>
            SetApiCompatibilityLevel(NamedBuildTarget.FromBuildTargetGroup(buildTargetGroup), value);

        [global::System.Obsolete("apiCompatibilityLevel is deprecated. Use PlayerSettings.GetApiCompatibilityLevel()/PlayerSettings.SetApiCompatibilityLevel() instead.")]
        public static ApiCompatibilityLevel apiCompatibilityLevel
        {
            get => GetApiCompatibilityLevel(EditorUserBuildSettings.activeBuildTargetGroup);
            set => SetApiCompatibilityLevel(EditorUserBuildSettings.activeBuildTargetGroup, value);
        }

        public static Il2CppCompilerConfiguration GetIl2CppCompilerConfiguration(NamedBuildTarget buildTarget) =>
            TryReadTargetInt("il2cppCompilerConfiguration", buildTarget, out var value)
                ? (Il2CppCompilerConfiguration)value
                : Il2CppCompilerConfiguration.Release;

        [global::System.Obsolete("Use GetIl2CppCompilerConfiguration(NamedBuildTarget buildTarget) instead")]
        public static Il2CppCompilerConfiguration GetIl2CppCompilerConfiguration(BuildTargetGroup targetGroup) =>
            GetIl2CppCompilerConfiguration(NamedBuildTarget.FromBuildTargetGroup(targetGroup));

        public static void SetIl2CppCompilerConfiguration(NamedBuildTarget buildTarget, Il2CppCompilerConfiguration configuration) =>
            WriteTargetInt("UnityEditor.PlayerSettings.SetIl2CppCompilerConfiguration", "il2cppCompilerConfiguration", buildTarget, (int)configuration);

        [global::System.Obsolete("Use SetIl2CppCompilerConfiguration(NamedBuildTarget buildTarget, Il2CppCompilerConfiguration configuration) instead")]
        public static void SetIl2CppCompilerConfiguration(BuildTargetGroup targetGroup, Il2CppCompilerConfiguration configuration) =>
            SetIl2CppCompilerConfiguration(NamedBuildTarget.FromBuildTargetGroup(targetGroup), configuration);

        public static Il2CppCodeGeneration GetIl2CppCodeGeneration(NamedBuildTarget buildTarget) =>
            TryReadTargetInt("il2cppCodeGeneration", buildTarget, out var value)
                ? (Il2CppCodeGeneration)value
                : Il2CppCodeGeneration.OptimizeSpeed;

        public static void SetIl2CppCodeGeneration(NamedBuildTarget buildTarget, Il2CppCodeGeneration value) =>
            WriteTargetInt("UnityEditor.PlayerSettings.SetIl2CppCodeGeneration", "il2cppCodeGeneration", buildTarget, (int)value);

        public static Il2CppStacktraceInformation GetIl2CppStacktraceInformation(NamedBuildTarget buildTarget) =>
            TryReadTargetInt("il2cppStacktraceInformation", buildTarget, out var value)
                ? (Il2CppStacktraceInformation)value
                : Il2CppStacktraceInformation.MethodOnly;

        public static void SetIl2CppStacktraceInformation(NamedBuildTarget buildTarget, Il2CppStacktraceInformation option)
        {
            RequireValidTarget(buildTarget);
            if (buildTarget == NamedBuildTarget.WebGL && option == Il2CppStacktraceInformation.MethodFileLineNumber)
            {
                Debug.LogWarning("The \"Method Name, File Name, and Line Number\" option for IL2CPP stack traces is not supported on WebGL.");
                option = Il2CppStacktraceInformation.MethodOnly;
            }
            EditProjectSettings("UnityEditor.PlayerSettings.SetIl2CppStacktraceInformation",
                body => SetTargetScalar(body, "il2cppStacktraceInformation", buildTarget.TargetName, ((int)option).ToString(CultureInfo.InvariantCulture)));
        }

        public static ManagedStrippingLevel GetManagedStrippingLevel(NamedBuildTarget buildTarget)
        {
            if (TryReadTargetInt("managedStrippingLevel", buildTarget, out var value))
                return (ManagedStrippingLevel)value;
            NoteUnmeasuredDefault("UnityEditor.PlayerSettings.GetManagedStrippingLevel", IsMeasuredNamedTarget(buildTarget));
            var backend = TryReadTargetInt("scriptingBackend", buildTarget, out var storedBackend)
                ? (ScriptingImplementation)storedBackend
                : DefaultScriptingBackendForGroup(buildTarget.ToBuildTargetGroup());
            return backend == ScriptingImplementation.IL2CPP
                ? ManagedStrippingLevel.Minimal
                : ManagedStrippingLevel.Disabled;
        }

        [global::System.Obsolete("Use GetManagedStrippingLevel(NamedBuildTarget buildTarget) instead")]
        public static ManagedStrippingLevel GetManagedStrippingLevel(BuildTargetGroup targetGroup) =>
            GetManagedStrippingLevel(NamedBuildTarget.FromBuildTargetGroup(targetGroup));

        public static void SetManagedStrippingLevel(NamedBuildTarget buildTarget, ManagedStrippingLevel level) =>
            WriteTargetInt("UnityEditor.PlayerSettings.SetManagedStrippingLevel", "managedStrippingLevel", buildTarget, (int)level);

        [global::System.Obsolete("Use SetManagedStrippingLevel(NamedBuildTarget buildTarget, ManagedStrippingLevel level) instead")]
        public static void SetManagedStrippingLevel(BuildTargetGroup targetGroup, ManagedStrippingLevel level) =>
            SetManagedStrippingLevel(NamedBuildTarget.FromBuildTargetGroup(targetGroup), level);

        public static int GetArchitecture(NamedBuildTarget buildTarget)
        {
            if (TryReadTargetInt("platformArchitecture", buildTarget, out var value))
                return value;
            NoteUnmeasuredDefault("UnityEditor.PlayerSettings.GetArchitecture", IsMeasuredNamedTarget(buildTarget));
            return buildTarget == NamedBuildTarget.iOS ? 1 : 0;
        }

        [global::System.Obsolete("Use GetArchitecture(NamedBuildTarget buildTarget) instead")]
        public static int GetArchitecture(BuildTargetGroup targetGroup) =>
            GetArchitecture(NamedBuildTarget.FromBuildTargetGroup(targetGroup));

        public static void SetArchitecture(NamedBuildTarget buildTarget, int architecture) =>
            WriteTargetInt("UnityEditor.PlayerSettings.SetArchitecture", "platformArchitecture", buildTarget, architecture);

        [global::System.Obsolete("Use SetArchitecture(NamedBuildTarget buildTarget, int architecture) instead")]
        public static void SetArchitecture(BuildTargetGroup targetGroup, int architecture) =>
            SetArchitecture(NamedBuildTarget.FromBuildTargetGroup(targetGroup), architecture);

        public static bool GetMobileMTRendering(NamedBuildTarget buildTarget)
        {
            if (string.IsNullOrEmpty(buildTarget.TargetName)) return false;
            var map = SettingsAssets.ReadBody("ProjectSettings")?.Get("mobileMTRendering");
            if (map != null)
            {
                var text = map.Get(buildTarget.TargetName)?.Text;
                return text != null && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value != 0;
            }
            NoteUnmeasuredDefault("UnityEditor.PlayerSettings.GetMobileMTRendering", IsMeasuredNamedTarget(buildTarget));
            return buildTarget == NamedBuildTarget.Android
                || buildTarget == NamedBuildTarget.iOS
                || buildTarget == NamedBuildTarget.tvOS
                || buildTarget == NamedBuildTarget.VisionOS;
        }

        [global::System.Obsolete("Use GetMobileMTRendering(NamedBuildTarget buildTarget) instead")]
        public static bool GetMobileMTRendering(BuildTargetGroup targetGroup) =>
            GetMobileMTRendering(NamedBuildTarget.FromBuildTargetGroup(targetGroup));

        public static void SetMobileMTRendering(NamedBuildTarget buildTarget, bool enable) =>
            WriteTargetInt("UnityEditor.PlayerSettings.SetMobileMTRendering", "mobileMTRendering", buildTarget, enable ? 1 : 0);

        [global::System.Obsolete("Use SetMobileMTRendering(NamedBuildTarget buildTarget, bool enable) instead")]
        public static void SetMobileMTRendering(BuildTargetGroup targetGroup, bool enable) =>
            SetMobileMTRendering(NamedBuildTarget.FromBuildTargetGroup(targetGroup), enable);

        // ---- Scalar PlayerSettings properties ----

        public static bool MTRendering
        {
            get => StoredInt("m_MTRendering", 1) != 0;
            set => StoreChecked("UnityEditor.PlayerSettings.MTRendering", "m_MTRendering", value ? 1 : 0);
        }

        public static bool gpuSkinning
        {
            get => StoredInt("gpuSkinning", 0) != 0;
            set => StoreChecked("UnityEditor.PlayerSettings.gpuSkinning", "gpuSkinning", value ? 1 : 0);
        }

        public static StereoRenderingPath stereoRenderingPath
        {
            get => (StereoRenderingPath)StoredInt("m_StereoRenderingPath", (int)StereoRenderingPath.MultiPass);
            set => StoreChecked("UnityEditor.PlayerSettings.stereoRenderingPath", "m_StereoRenderingPath", (int)value);
        }

        [global::System.Obsolete("displayResolutionDialog has been removed.", false)]
        public static ResolutionDialogSetting displayResolutionDialog
        {
            get => s_DisplayResolutionDialog;
            set => s_DisplayResolutionDialog = value;
        }

        public static bool useHDRDisplay
        {
            get => StoredInt("useHDRDisplay", 0) != 0;
            set => StoreChecked("UnityEditor.PlayerSettings.useHDRDisplay", "useHDRDisplay", value ? 1 : 0);
        }

        public static bool allowHDRDisplaySupport
        {
            get => StoredInt("allowHDRDisplaySupport", 0) != 0;
            set => StoreChecked("UnityEditor.PlayerSettings.allowHDRDisplaySupport", "allowHDRDisplaySupport", value ? 1 : 0);
        }

        public static bool suppressCommonWarnings
        {
            get => StoredInt("suppressCommonWarnings", 1) != 0;
            set => StoreChecked("UnityEditor.PlayerSettings.suppressCommonWarnings", "suppressCommonWarnings", value ? 1 : 0);
        }

        public static bool stripUnusedMeshComponents
        {
            get => StoredInt("StripUnusedMeshComponents", 0) != 0;
            set => StoreChecked("UnityEditor.PlayerSettings.stripUnusedMeshComponents", "StripUnusedMeshComponents", value ? 1 : 0);
        }

        public static bool bakeCollisionMeshes
        {
            get => StoredInt("bakeCollisionMeshes", 0) != 0;
            set => StoreChecked("UnityEditor.PlayerSettings.bakeCollisionMeshes", "bakeCollisionMeshes", value ? 1 : 0);
        }

        public static InsecureHttpOption insecureHttpOption
        {
            get => (InsecureHttpOption)StoredInt("insecureHttpOption", (int)InsecureHttpOption.NotAllowed);
            set => StoreChecked("UnityEditor.PlayerSettings.insecureHttpOption", "insecureHttpOption", (int)value);
        }

        public static bool mipStripping
        {
            get => StoredInt("mipStripping", 0) != 0;
            set => StoreChecked("UnityEditor.PlayerSettings.mipStripping", "mipStripping", value ? 1 : 0);
        }

        [global::System.Obsolete("cloudProjectId is deprecated, use CloudProjectSettings.projectId instead")]
        public static string cloudProjectId => StoredText("cloudProjectId");

        internal static void SetCloudProjectId(string projectId)
        {
            var value = projectId ?? "";
            if (EditProjectSettings("UnityEditor.PlayerSettings.SetCloudProjectId",
                body => body.Set("cloudProjectId", YText.Scalar(UnityYamlWriter.Scalar(value)))))
                ProjectInfo.CloudProjectId = value;
        }

        public static UIOrientation defaultInterfaceOrientation
        {
            get => (UIOrientation)StoredInt("defaultScreenOrientation", (int)UIOrientation.AutoRotation);
            set => StoreChecked("UnityEditor.PlayerSettings.defaultInterfaceOrientation", "defaultScreenOrientation", (int)value);
        }

        public static bool enableCrashReportAPI
        {
            get => StoredInt("enableCrashReportAPI", 0) != 0;
            set => StoreChecked("UnityEditor.PlayerSettings.enableCrashReportAPI", "enableCrashReportAPI", value ? 1 : 0);
        }

        [global::System.Obsolete("Use PlayerSettings.Android.keystorePass instead (UnityUpgradable) -> UnityEditor.PlayerSettings/Android.keystorePass", true)]
        public static string keystorePass
        {
            get => Android.keystorePass;
            set => Android.keystorePass = value;
        }

        [global::System.Obsolete("Use PlayerSettings.Android.keyaliasPass instead (UnityUpgradable) -> UnityEditor.PlayerSettings/Android.keyaliasPass", true)]
        public static string keyaliasPass
        {
            get => Android.keyaliasPass;
            set => Android.keyaliasPass = value;
        }

        [global::System.Obsolete("Use UnityEditor.PlayerSettings.SetGraphicsAPIs/GetGraphicsAPIs instead")]
        [Unbound.EditorFaithful("obsolete: Unity's setter does nothing; D3D11 is always the fallback")]
        public static bool useDirect3D11
        {
            get => GetUseDefaultGraphicsAPIs(BuildTarget.StandaloneWindows);
            set { }
        }

        // ---- StackTraceLogType (m_StackTraceTypes, 6 little-endian int32s) ----

        const int StackTraceSlotCount = 6;

        static int[] ReadStackTraceSlots(YText body)
        {
            var slots = new int[StackTraceSlotCount];
            for (int i = 0; i < slots.Length; i++) slots[i] = (int)StackTraceLogType.ScriptOnly;
            var hex = body?.Get("m_StackTraceTypes")?.Text;
            if (string.IsNullOrEmpty(hex)) return slots;
            int count = Math.Min(slots.Length, hex.Length / 8);
            Span<byte> buf = stackalloc byte[4];
            for (int i = 0; i < count; i++)
            {
                if (TryParseHexInt32(hex, i * 8, buf, out int v))
                    slots[i] = v;
            }
            return slots;
        }

        static bool TryParseHexInt32(string hex, int offset, Span<byte> buf, out int value)
        {
            value = 0;
            if (offset + 8 > hex.Length) return false;
            for (int b = 0; b < 4; b++)
            {
                char hi = hex[offset + b * 2];
                char lo = hex[offset + b * 2 + 1];
                if (!Uri.IsHexDigit(hi) || !Uri.IsHexDigit(lo)) return false;
                buf[b] = (byte)((Uri.FromHex(hi) << 4) | Uri.FromHex(lo));
            }
            value = BinaryPrimitives.ReadInt32LittleEndian(buf);
            return true;
        }

        static string EncodeInt32ListHex(ReadOnlySpan<int> values)
        {
            var sb = new StringBuilder(values.Length * 8);
            Span<byte> buf = stackalloc byte[4];
            for (int i = 0; i < values.Length; i++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(buf, values[i]);
                for (int b = 0; b < 4; b++)
                    sb.Append(buf[b].ToString("x2", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        internal static void SyncStackTraceTypesToApplication()
        {
            var body = SettingsAssets.ReadBody("ProjectSettings");
            if (body == null) return;
            var cloud = body.Get("cloudProjectId");
            if (cloud != null && cloud.Kind == YKind.Scalar)
                ProjectInfo.CloudProjectId = cloud.Text;
            if (string.IsNullOrEmpty(body.Get("m_StackTraceTypes")?.Text)) return;
            var slots = ReadStackTraceSlots(body);
            for (int i = 0; i < 5; i++)
                Application.SetStackTraceLogType((LogType)i, (StackTraceLogType)slots[i]);
        }

        public static StackTraceLogType GetStackTraceLogType(LogType logType)
        {
            int index = (int)logType;
            if (index < 0 || index >= StackTraceSlotCount) return StackTraceLogType.ScriptOnly;
            var body = SettingsAssets.ReadBody("ProjectSettings");
            if (body == null) return StackTraceLogType.ScriptOnly;
            return (StackTraceLogType)ReadStackTraceSlots(body)[index];
        }

        public static void SetStackTraceLogType(LogType logType, StackTraceLogType stackTraceType)
        {
            int index = (int)logType;
            if (index < 0 || index >= StackTraceSlotCount) return;
            if (!EditProjectSettings("UnityEditor.PlayerSettings.SetStackTraceLogType", body =>
            {
                var slots = ReadStackTraceSlots(body);
                slots[index] = (int)stackTraceType;
                body.Set("m_StackTraceTypes", YText.Scalar(EncodeInt32ListHex(slots)));
            }))
                return;
            Application.SetStackTraceLogType(logType, stackTraceType);
        }

        // ---- Per-platform vectors: Batching, Graphics Jobs, Graphics APIs ----

        static string BatchingKey(BuildTarget platform)
        {
            var group = BuildPipeline.GetBuildTargetGroup(platform);
            return group == BuildTargetGroup.Unknown ? platform.ToString() : NamedBuildTarget.FromBuildTargetGroup(group).TargetName;
        }

        static string GraphicsTargetKey(BuildTarget platform, string member) => platform switch
        {
            BuildTarget.Android => "AndroidPlayer",
            BuildTarget.iOS => "iOSSupport",
            BuildTarget.WebGL => "WebGLSupport",
            BuildTarget.StandaloneLinux64 => "LinuxStandaloneSupport",
            BuildTarget.StandaloneWindows or BuildTarget.StandaloneWindows64 => "WindowsStandaloneSupport",
            BuildTarget.StandaloneOSX => "MacStandaloneSupport",
            _ => UnmappedGraphicsTargetKey(platform, member),
        };

        static string UnmappedGraphicsTargetKey(BuildTarget platform, string member)
        {
            Stubs.Ignored(member, $"ProjectSettings graphics target key is not measured for {platform}");
            return platform.ToString();
        }

        static YText FindTargetEntry(YText seq, string targetKey)
        {
            if (seq == null || seq.Kind != YKind.Seq) return null;
            foreach (var item in seq.Items)
            {
                if (item.Kind == YKind.Map && item.Get("m_BuildTarget")?.Text == targetKey)
                    return item;
            }
            return null;
        }

        static YText EnsureSeq(YText body, string key)
        {
            var seq = body.Get(key);
            if (seq?.Kind != YKind.Seq)
            {
                seq = YText.Seq();
                body.Set(key, seq);
            }
            seq.Flow = false;
            seq.Raw = null;
            return seq;
        }

        internal static void GetBatchingForPlatform(BuildTarget platform, out int staticBatching, out int dynamicBatching)
        {
            var key = BatchingKey(platform);
            var entry = FindTargetEntry(SettingsAssets.ReadBody("ProjectSettings")?.Get("m_BuildTargetBatching"), key);
            if (entry != null)
            {
                staticBatching = int.TryParse(entry.Get("m_StaticBatching")?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && s != 0 ? 1 : 0;
                dynamicBatching = int.TryParse(entry.Get("m_DynamicBatching")?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d) && d != 0 ? 1 : 0;
                return;
            }
            NoteUnmeasuredDefault("UnityEditor.PlayerSettings.GetBatchingForPlatform", IsMeasuredBuildTarget(platform));
            staticBatching = platform == BuildTarget.WebGL ? 0 : 1;
            dynamicBatching = 1;
        }

        internal static void SetBatchingForPlatform(BuildTarget platform, int staticBatching, int dynamicBatching)
        {
            var key = BatchingKey(platform);
            EditProjectSettings("UnityEditor.PlayerSettings.SetBatchingForPlatform", body =>
            {
                var seq = EnsureSeq(body, "m_BuildTargetBatching");
                var entry = FindTargetEntry(seq, key);
                if (entry == null)
                {
                    entry = YText.Map();
                    entry.Add("m_BuildTarget", YText.Scalar(key));
                    seq.Items.Add(entry);
                }
                entry.Flow = false;
                entry.Raw = null;
                entry.Set("m_StaticBatching", YText.Scalar(staticBatching != 0 ? "1" : "0"));
                entry.Set("m_DynamicBatching", YText.Scalar(dynamicBatching != 0 ? "1" : "0"));
            });
        }

        public static bool GetStaticBatchingForPlatform(BuildTarget platform)
        {
            GetBatchingForPlatform(platform, out var staticBatching, out _);
            return staticBatching > 0;
        }

        /// <summary>Internal silent read of <c>m_StaticBatching</c> for <paramref name="platform"/>
        /// without emitting <c>Stubs.Ignored</c> on unmeasured platforms.</summary>
        internal static bool IsStaticBatchingEnabledSilent(BuildTarget platform)
        {
            var key = BatchingKey(platform);
            var entry = FindTargetEntry(SettingsAssets.ReadBody("ProjectSettings")?.Get("m_BuildTargetBatching"), key);
            if (entry != null)
                return int.TryParse(entry.Get("m_StaticBatching")?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) && s != 0;
            return platform != BuildTarget.WebGL;
        }

        public static void SetStaticBatchingForPlatform(BuildTarget platform, bool enable)
        {
            GetBatchingForPlatform(platform, out _, out var dynamicBatching);
            SetBatchingForPlatform(platform, enable ? 1 : 0, dynamicBatching);
        }

        public static bool GetDynamicBatchingForPlatform(BuildTarget platform)
        {
            GetBatchingForPlatform(platform, out _, out var dynamicBatching);
            return dynamicBatching > 0;
        }

        public static void SetDynamicBatchingForPlatform(BuildTarget platform, bool enable)
        {
            GetBatchingForPlatform(platform, out var staticBatching, out _);
            SetBatchingForPlatform(platform, staticBatching, enable ? 1 : 0);
        }

        public static bool graphicsJobs
        {
            get => GetGraphicsJobsForPlatform(EditorUserBuildSettings.activeBuildTarget);
            set => SetGraphicsJobsForPlatform(EditorUserBuildSettings.activeBuildTarget, value);
        }

        internal static bool GetGraphicsJobsForPlatform(BuildTarget platform)
        {
            var key = GraphicsTargetKey(platform, "UnityEditor.PlayerSettings.GetGraphicsJobsForPlatform");
            var entry = FindTargetEntry(SettingsAssets.ReadBody("ProjectSettings")?.Get("m_BuildTargetGraphicsJobs"), key);
            if (entry != null)
                return int.TryParse(entry.Get("m_GraphicsJobs")?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) && v != 0;
            NoteUnmeasuredDefault("UnityEditor.PlayerSettings.GetGraphicsJobsForPlatform", IsMeasuredBuildTarget(platform));
            return platform == BuildTarget.StandaloneWindows
                || platform == BuildTarget.StandaloneWindows64
                || platform == BuildTarget.StandaloneLinux64;
        }

        internal static void SetGraphicsJobsForPlatform(BuildTarget platform, bool graphicsJobs)
        {
            var key = GraphicsTargetKey(platform, "UnityEditor.PlayerSettings.SetGraphicsJobsForPlatform");
            EditProjectSettings("UnityEditor.PlayerSettings.SetGraphicsJobsForPlatform", body =>
            {
                var seq = EnsureSeq(body, "m_BuildTargetGraphicsJobs");
                var entry = FindTargetEntry(seq, key);
                if (entry == null)
                {
                    entry = YText.Map();
                    entry.Add("m_BuildTarget", YText.Scalar(key));
                    seq.Items.Add(entry);
                }
                entry.Flow = false;
                entry.Raw = null;
                entry.Set("m_GraphicsJobs", YText.Scalar(graphicsJobs ? "1" : "0"));
            });
        }

        static GraphicsDeviceType[] DefaultGraphicsAPIsForPlatform(BuildTarget platform) => platform switch
        {
            BuildTarget.StandaloneWindows or BuildTarget.StandaloneWindows64 => new[] { GraphicsDeviceType.Direct3D11 },
            BuildTarget.StandaloneOSX => new[] { GraphicsDeviceType.Metal },
            BuildTarget.StandaloneLinux64 => new[] { GraphicsDeviceType.OpenGLCore, GraphicsDeviceType.Vulkan },
            BuildTarget.Android => new[] { GraphicsDeviceType.Vulkan, GraphicsDeviceType.OpenGLES3 },
            BuildTarget.iOS or BuildTarget.tvOS or BuildTarget.VisionOS => new[] { GraphicsDeviceType.Metal },
            BuildTarget.WebGL => new[] { GraphicsDeviceType.OpenGLES3 },
            _ => Array.Empty<GraphicsDeviceType>(),
        };

        public static bool GetUseDefaultGraphicsAPIs(BuildTarget platform)
        {
            var key = GraphicsTargetKey(platform, "UnityEditor.PlayerSettings.GetUseDefaultGraphicsAPIs");
            var entry = FindTargetEntry(SettingsAssets.ReadBody("ProjectSettings")?.Get("m_BuildTargetGraphicsAPIs"), key);
            if (entry == null) return true;
            return !int.TryParse(entry.Get("m_Automatic")?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || v != 0;
        }

        static string EncodeGraphicsAPIs(GraphicsDeviceType[] apis)
        {
            var values = new int[apis?.Length ?? 0];
            for (int i = 0; i < values.Length; i++) values[i] = (int)apis[i];
            return EncodeInt32ListHex(values);
        }

        public static void SetUseDefaultGraphicsAPIs(BuildTarget platform, bool automatic)
        {
            var key = GraphicsTargetKey(platform, "UnityEditor.PlayerSettings.SetUseDefaultGraphicsAPIs");
            EditProjectSettings("UnityEditor.PlayerSettings.SetUseDefaultGraphicsAPIs", body =>
            {
                var seq = EnsureSeq(body, "m_BuildTargetGraphicsAPIs");
                var entry = FindTargetEntry(seq, key);
                if (entry == null)
                {
                    if (!automatic)
                        NoteUnmeasuredDefault("UnityEditor.PlayerSettings.SetUseDefaultGraphicsAPIs", IsMeasuredBuildTarget(platform));
                    var initialHex = automatic ? "" : EncodeGraphicsAPIs(DefaultGraphicsAPIsForPlatform(platform));
                    entry = YText.Map();
                    entry.Add("m_BuildTarget", YText.Scalar(key));
                    entry.Add("m_APIs", YText.Scalar(initialHex));
                    entry.Add("m_Automatic", YText.Scalar(automatic ? "1" : "0"));
                    seq.Items.Add(entry);
                }
                else
                {
                    entry.Flow = false;
                    entry.Raw = null;
                    if (!automatic && string.IsNullOrEmpty(entry.Get("m_APIs")?.Text))
                    {
                        NoteUnmeasuredDefault("UnityEditor.PlayerSettings.SetUseDefaultGraphicsAPIs", IsMeasuredBuildTarget(platform));
                        entry.Set("m_APIs", YText.Scalar(EncodeGraphicsAPIs(DefaultGraphicsAPIsForPlatform(platform))));
                    }
                    entry.Set("m_Automatic", YText.Scalar(automatic ? "1" : "0"));
                }
            });
        }

        public static GraphicsDeviceType[] GetGraphicsAPIs(BuildTarget platform)
        {
            var key = GraphicsTargetKey(platform, "UnityEditor.PlayerSettings.GetGraphicsAPIs");
            var entry = FindTargetEntry(SettingsAssets.ReadBody("ProjectSettings")?.Get("m_BuildTargetGraphicsAPIs"), key);
            if (entry != null && int.TryParse(entry.Get("m_Automatic")?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var autoVal) && autoVal == 0)
            {
                var hex = entry.Get("m_APIs")?.Text ?? "";
                if (hex.Length % 8 != 0) return Array.Empty<GraphicsDeviceType>();
                int count = hex.Length / 8;
                var list = new GraphicsDeviceType[count];
                Span<byte> buf = stackalloc byte[4];
                for (int i = 0; i < count; i++)
                {
                    if (!TryParseHexInt32(hex, i * 8, buf, out int api)) return Array.Empty<GraphicsDeviceType>();
                    list[i] = (GraphicsDeviceType)api;
                }
                return list;
            }
            NoteUnmeasuredDefault("UnityEditor.PlayerSettings.GetGraphicsAPIs", IsMeasuredBuildTarget(platform));
            return DefaultGraphicsAPIsForPlatform(platform);
        }

        /// <summary>Matches Unity 6000.0.71f1 (tests/projects/playersettingsrest gfxApi.setWhileAuto):
        /// when no entry exists yet, creates one with m_Automatic = 0; when an entry already exists
        /// (including m_Automatic = 1), updates m_APIs and preserves its m_Automatic flag.</summary>
        public static void SetGraphicsAPIs(BuildTarget platform, GraphicsDeviceType[] apis)
        {
            var key = GraphicsTargetKey(platform, "UnityEditor.PlayerSettings.SetGraphicsAPIs");
            var hex = EncodeGraphicsAPIs(apis);
            EditProjectSettings("UnityEditor.PlayerSettings.SetGraphicsAPIs", body =>
            {
                var seq = EnsureSeq(body, "m_BuildTargetGraphicsAPIs");
                var entry = FindTargetEntry(seq, key);
                if (entry == null)
                {
                    entry = YText.Map();
                    entry.Add("m_BuildTarget", YText.Scalar(key));
                    entry.Add("m_APIs", YText.Scalar(hex));
                    entry.Add("m_Automatic", YText.Scalar("0"));
                    seq.Items.Add(entry);
                }
                else
                {
                    entry.Flow = false;
                    entry.Raw = null;
                    entry.Set("m_APIs", YText.Scalar(hex));
                }
            });
        }

        // ---- PlayerSettings.Android ----

        public partial class Android
        {
            internal static string s_KeystorePass = "";
            internal static string s_KeyaliasPass = "";

            public static AndroidArchitecture targetArchitectures
            {
                get => (AndroidArchitecture)StoredUInt("AndroidTargetArchitectures", (uint)AndroidArchitecture.ARM64);
                set => StoreCheckedUInt("UnityEditor.PlayerSettings.Android.targetArchitectures", "AndroidTargetArchitectures", (uint)value);
            }

            public static bool splitApplicationBinary
            {
                get => StoredInt("androidSplitApplicationBinary", 0) != 0;
                set => StoreChecked("UnityEditor.PlayerSettings.Android.splitApplicationBinary", "androidSplitApplicationBinary", value ? 1 : 0);
            }

            [global::System.Obsolete("Renamed to match UI. Please use splitApplicationBinary instead. (UnityUpgradable) -> splitApplicationBinary", false)]
            public static bool useAPKExpansionFiles
            {
                get => splitApplicationBinary;
                set => splitApplicationBinary = value;
            }

            internal static int GetMinTargetAPILevel()
            {
                NoteUnmeasuredDefault("UnityEditor.PlayerSettings.Android.GetMinTargetAPILevel");
                return 23;
            }

            public static AndroidApplicationEntry applicationEntry
            {
                get => (AndroidApplicationEntry)StoredUInt("androidApplicationEntry", (uint)AndroidApplicationEntry.GameActivity);
                set => StoreCheckedUInt("UnityEditor.PlayerSettings.Android.applicationEntry", "androidApplicationEntry", (uint)value);
            }

            public static bool enableArmv9SecurityFeatures
            {
                get => StoredInt("AndroidEnableArmv9SecurityFeatures", 0) != 0;
                set => StoreChecked("UnityEditor.PlayerSettings.Android.enableArmv9SecurityFeatures", "AndroidEnableArmv9SecurityFeatures", value ? 1 : 0);
            }

            public static bool useCustomKeystore
            {
                get => StoredInt("androidUseCustomKeystore", 0) != 0;
                set => StoreChecked("UnityEditor.PlayerSettings.Android.useCustomKeystore", "androidUseCustomKeystore", value ? 1 : 0);
            }

            static string CanonicalDir(string path)
            {
                var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                if (OperatingSystem.IsMacOS())
                {
                    if (full == "/tmp" || full.StartsWith("/tmp/", StringComparison.Ordinal))
                        full = "/private" + full;
                    else if (full == "/var" || full.StartsWith("/var/", StringComparison.Ordinal))
                        full = "/private" + full;
                }
                return full;
            }

            static bool TryMakeRelativeTo(string root, string fullValue, StringComparison cmp, out string relative)
            {
                relative = null;
                if (string.IsNullOrEmpty(root)) return false;
                var fullRoot = CanonicalDir(root);
                if (!fullValue.StartsWith(fullRoot + Path.DirectorySeparatorChar, cmp)) return false;
                relative = fullValue.Substring(fullRoot.Length + 1).Replace('\\', '/');
                return true;
            }

            static string NormalizeKeystorePath(string value)
            {
                if (string.IsNullOrEmpty(value)) return "";
                if (Path.IsPathRooted(value))
                {
                    try
                    {
                        var fullValue = CanonicalDir(value);
                        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                        if (TryMakeRelativeTo(ProjectInfo.ProjectPath, fullValue, cmp, out var rel)
                            || TryMakeRelativeTo(ProjectInfo.ProjectRootPath, fullValue, cmp, out rel))
                            return rel;
                    }
                    catch (Exception e) when (e is ArgumentException || e is PathTooLongException || e is NotSupportedException) { }
                }
                return value;
            }

            public static string keystoreName
            {
                get => StoredText("AndroidKeystoreName");
                set => SaveChecked("UnityEditor.PlayerSettings.Android.keystoreName", "AndroidKeystoreName", NormalizeKeystorePath(value));
            }

            public static string keystorePass
            {
                get => s_KeystorePass;
                set => s_KeystorePass = value ?? "";
            }

            public static string keyaliasName
            {
                get => StoredText("AndroidKeyaliasName");
                set => SaveChecked("UnityEditor.PlayerSettings.Android.keyaliasName", "AndroidKeyaliasName", value);
            }

            public static string keyaliasPass
            {
                get => s_KeyaliasPass;
                set => s_KeyaliasPass = value ?? "";
            }

            public static bool renderOutsideSafeArea
            {
                get => StoredInt("androidRenderOutsideSafeArea", 1) != 0;
                set => StoreChecked("UnityEditor.PlayerSettings.Android.renderOutsideSafeArea", "androidRenderOutsideSafeArea", value ? 1 : 0);
            }

            public static bool startInFullscreen
            {
                get => StoredInt("androidStartInFullscreen", 1) != 0;
                set => StoreChecked("UnityEditor.PlayerSettings.Android.startInFullscreen", "androidStartInFullscreen", value ? 1 : 0);
            }

            public static bool forceSDCardPermission
            {
                get => StoredInt("ForceSDCardPermission", 0) != 0;
                set => StoreChecked("UnityEditor.PlayerSettings.Android.forceSDCardPermission", "ForceSDCardPermission", value ? 1 : 0);
            }

            public static bool androidTVCompatibility
            {
                get => StoredInt("AndroidTVCompatibility", 0) != 0;
                set => StoreChecked("UnityEditor.PlayerSettings.Android.androidTVCompatibility", "AndroidTVCompatibility", value ? 1 : 0);
            }

            public static bool minifyDebug
            {
                get => StoredInt("AndroidMinifyDebug", 0) != 0;
                set => StoreChecked("UnityEditor.PlayerSettings.Android.minifyDebug", "AndroidMinifyDebug", value ? 1 : 0);
            }

            public static bool minifyRelease
            {
                get => StoredInt("AndroidMinifyRelease", 0) != 0;
                set => StoreChecked("UnityEditor.PlayerSettings.Android.minifyRelease", "AndroidMinifyRelease", value ? 1 : 0);
            }
        }
    }
}

namespace UnityEditor.Build
{
    public enum Il2CppCodeGeneration
    {
        OptimizeSpeed = 0,
        OptimizeSize = 1,
    }
}
