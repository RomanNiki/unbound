using System;
using System.ComponentModel;
using UnityEngine;

namespace UnityEditor.Build
{
    public enum OverrideTextureCompression
    {
        NoOverride = 0,
        ForceUncompressed = 1,
        ForceFastCompressor = 2,
        ForceNoCrunchCompression = 3,
    }

    public enum OSArchitecture
    {
        x64 = 0,
        ARM64 = 1,
        x64ARM64 = 2,
        x86 = 3,
    }
}

namespace UnityEditor
{
    public enum PS4BuildSubtarget
    {
        PCHosted = 0,
        Package = 1,
        Iso = 2,
        GP4Project = 3,
    }

    public enum PS4HardwareTarget
    {
        BaseOnly = 0,
        [EditorBrowsable(EditorBrowsableState.Never)]
        [Obsolete("Enum member PS4HardwareTarget.NeoAndBase has been deprecated. Use PS4HardwareTarget.ProAndBase instead (UnityUpgradable) -> ProAndBase", true)]
        NeoAndBase = 1,
        ProAndBase = 1,
    }

    public enum XboxBuildSubtarget
    {
        Development = 0,
        Master = 1,
        Debug = 2,
    }

    [Obsolete("The XDK Xbox One platform was removed in 2021.1", true)]
    public enum XboxOneDeployMethod
    {
        Push = 0,
        RunFromPC = 2,
        Package = 3,
        PackageStreaming = 4,
    }

    [Obsolete("The XDK Xbox One platform was removed in 2021.1", false)]
    public enum XboxOneDeployDrive
    {
        Default = 0,
        Retail = 1,
        Development = 2,
        Ext1 = 3,
        Ext2 = 4,
        Ext3 = 5,
        Ext4 = 6,
        Ext5 = 7,
        Ext6 = 8,
        Ext7 = 9,
    }

    [Obsolete("UnityEditor.AndroidCreateSymbols has been deprecated. Use UnityEditor.Android.DebugSymbols.level instead")]
    public enum AndroidCreateSymbols
    {
        Disabled = 0,
        Public = 1,
        Debugging = 2,
    }

    public enum MobileTextureSubtarget
    {
        Generic = 0,
        DXT = 1,
        PVRTC = 2,
        [Obsolete("UnityEditor.MobileTextureSubtarget.ATC has been deprecated. Use UnityEditor.MobileTextureSubtarget.ETC instead (UnityUpgradable) -> UnityEditor.MobileTextureSubtarget.ETC", true)]
        ATC = 3,
        ETC = 4,
        ETC2 = 5,
        ASTC = 6,
    }

    [Obsolete("AndroidETC2Fallback is obsolete and has no effect. It will be removed in a subsequent Unity release.")]
    public enum AndroidETC2Fallback
    {
        Quality32Bit = 0,
        Quality16Bit = 1,
        Quality32BitDownscaled = 2,
    }

    public enum WebGLTextureSubtarget
    {
        Generic = 0,
        DXT = 1,
        ETC2 = 3,
        ASTC = 4,
    }

    public enum WebGLClientBrowserType
    {
        Default = 0,
        Edge = 1,
        Safari = 2,
        Firefox = 3,
        Chrome = 4,
        Chromium = 5,
    }

    internal enum WebGLClientPlatform
    {
        Desktop = 0,
        Android = 1,
        iOS = 2,
    }

    [Obsolete("WSASubtarget is obsolete and has no effect. It will be removed in a subsequent Unity release.")]
    public enum WSASubtarget
    {
        AnyDevice = 0,
        PC = 1,
        Mobile = 2,
        HoloLens = 3,
    }

    public enum WSASDK
    {
        SDK80 = 0,
        SDK81 = 1,
        PhoneSDK81 = 2,
        UniversalSDK81 = 3,
        UWP = 4,
    }

    public enum WSAUWPBuildType
    {
        XAML = 0,
        D3D = 1,
        ExecutableOnly = 2,
    }

    public enum WSABuildAndRunDeployTarget
    {
        LocalMachine = 0,
        [Obsolete("UnityEditor.WSABuildAndRunDeployTarget.WindowsPhone is obsolete.", true)]
        WindowsPhone = 1,
        DevicePortal = 2,
    }

    public enum WindowsBuildAndRunDeployTarget
    {
        LocalMachine = 0,
        DevicePortal = 2,
    }

    public enum XcodeBuildConfig
    {
        Debug = 0,
        Release = 1,
    }

    [Obsolete("iOSBuildType is obsolete. Use XcodeBuildConfig instead (UnityUpgradable) -> XcodeBuildConfig", true)]
    public enum iOSBuildType
    {
        Debug = 0,
        Release = 1,
    }

    internal enum Compression
    {
        None = 0,
        Lz4 = 2,
        Lz4HC = 3,
    }

    public enum AndroidBuildSystem
    {
        [EditorBrowsable(EditorBrowsableState.Never)]
        [Obsolete("Internal build system has been deprecated. Use Gradle instead (UnityUpgradable) -> UnityEditor.AndroidBuildSystem.Gradle", true)]
        Internal = 0,
        Gradle = 1,
        [EditorBrowsable(EditorBrowsableState.Never)]
        [Obsolete("ADT/eclipse project export for Android is no longer supported - please use Gradle export instead", true)]
        ADT = 2,
        VisualStudio = 3,
    }

    public enum AndroidBuildType
    {
        Debug = 0,
        Development = 1,
        Release = 2,
    }

    internal enum AppleBuildAndRunType
    {
        Xcode = 0,
        Xcodebuild = 1,
        iOSDeploy = 2,
    }

    [Obsolete("AndroidMinification enum is obsolete.", true)]
    public enum AndroidMinification
    {
        None = 0,
        Proguard = 1,
        Gradle = 2,
    }

    internal partial struct SwitchShaderCompilerConfig
    {
        internal int glslcDebugLevel;
        internal string debugInfoOutputPath;
    }

    public enum SwitchRomCompressionType
    {
        None = 0,
        Lz4 = 1,
    }

    public enum EmbeddedArchitecture
    {
        [InspectorName("Arm64")]
        Arm64 = 0,
        [Obsolete("Arm32 has been removed in 2023.2")]
        Arm32 = 1,
        [InspectorName("X64")]
        X64 = 2,
        [Obsolete("X86 has been removed in 2023.2")]
        X86 = 3,
    }

#pragma warning disable 618
    [Obsolete("EmbeddedLinuxArchitecture is deprecated. Use EmbeddedArchitecture. (UnityUpgradable) -> EmbeddedArchitecture", false)]
    public enum EmbeddedLinuxArchitecture
    {
        [InspectorName("Arm64")]
        Arm64 = EmbeddedArchitecture.Arm64,
        [Obsolete("Arm32 has been removed in 2023.2")]
        Arm32 = EmbeddedArchitecture.Arm32,
        [InspectorName("X64")]
        X64 = EmbeddedArchitecture.X64,
        [Obsolete("X86 has been removed in 2023.2")]
        X86 = EmbeddedArchitecture.X86,
    }

    public enum QNXOsVersion
    {
        [Obsolete("Neutrino RTOS 7.0 has been removed in 2023.2")]
        Neutrino70 = 0,
        [InspectorName("Neutrino RTOS 7.1")]
        Neutrino71 = 1,
    }

    [Obsolete("QNXArchitecture is deprecated. Use EmbeddedArchitecture. (UnityUpgradable) -> EmbeddedArchitecture", false)]
    public enum QNXArchitecture
    {
        [InspectorName("Arm64")]
        Arm64 = EmbeddedArchitecture.Arm64,
        [Obsolete("Arm32 has been removed in 2023.2")]
        Arm32 = EmbeddedArchitecture.Arm32,
        [InspectorName("X64")]
        X64 = EmbeddedArchitecture.X64,
        [Obsolete("X86 has been removed in 2023.2")]
        X86 = EmbeddedArchitecture.X86,
    }
#pragma warning restore 618

    public enum SemanticMergeMode
    {
        Off = 0,
        Premerge = 1,
        Ask = 2,
    }
}
