// Editor enums extracted from Core/Enums.Generated.cs so UnityEngine.CoreModule has zero UnityEditor types.
using System;

namespace UnityEditor
{
    public enum AssetPathToGUIDOptions
    {
        IncludeRecentlyDeletedAssets = 0,
        OnlyExistingAssets = 1,
    }

    [Flags]
    public enum ImportAssetOptions
    {
        Default = 0,
        ForceUpdate = 1,
        ForceSynchronousImport = 8,
        ImportRecursive = 256,
        DontDownloadFromCacheServer = 8192,
        ForceUncompressedImport = 16384,
    }

    public enum BuildTarget
    {
        StandaloneOSX = 2,
        [global::System.@ObsoleteAttribute("Use StandaloneOSX instead (UnityUpgradable) -> StandaloneOSX", true)] StandaloneOSXUniversal = 3,
        [global::System.@ObsoleteAttribute("StandaloneOSXIntel has been removed in 2017.3")] StandaloneOSXIntel = 4,
        StandaloneWindows = 5,
        [global::System.@ObsoleteAttribute("WebPlayer has been removed in 5.4", true)] WebPlayer = 6,
        [global::System.@ObsoleteAttribute("WebPlayerStreamed has been removed in 5.4", true)] WebPlayerStreamed = 7,
        iOS = 9,
        [global::System.@ObsoleteAttribute("PS3 has been removed in >=5.5")] PS3 = 10,
        [global::System.@ObsoleteAttribute("XBOX360 has been removed in 5.5")] XBOX360 = 11,
        Android = 13,
        [global::System.@ObsoleteAttribute("StandaloneLinux has been removed in 2019.2")] StandaloneLinux = 17,
        StandaloneWindows64 = 19,
        WebGL = 20,
        WSAPlayer = 21,
        StandaloneLinux64 = 24,
        [global::System.@ObsoleteAttribute("StandaloneLinuxUniversal has been removed in 2019.2")] StandaloneLinuxUniversal = 25,
        [global::System.@ObsoleteAttribute("Use WSAPlayer with Windows Phone 8.1 selected")] WP8Player = 26,
        [global::System.@ObsoleteAttribute("StandaloneOSXIntel64 has been removed in 2017.3")] StandaloneOSXIntel64 = 27,
        [global::System.@ObsoleteAttribute("BlackBerry has been removed in 5.4")] BlackBerry = 28,
        [global::System.@ObsoleteAttribute("Tizen has been removed in 2017.3")] Tizen = 29,
        [global::System.@ObsoleteAttribute("PSP2 is no longer supported as of Unity 2018.3")] PSP2 = 30,
        PS4 = 31,
        [global::System.@ObsoleteAttribute("PSM has been removed in >= 5.3")] PSM = 32,
        XboxOne = 33,
        [global::System.@ObsoleteAttribute("SamsungTV has been removed in 2017.3")] SamsungTV = 34,
        [global::System.@ObsoleteAttribute("Nintendo 3DS support is unavailable since 2018.1")] N3DS = 35,
        [global::System.@ObsoleteAttribute("Wii U support was removed in 2018.1")] WiiU = 36,
        tvOS = 37,
        Switch = 38,
        [global::System.@ObsoleteAttribute("Lumin has been removed in 2022.2")] Lumin = 39,
        [global::System.@ObsoleteAttribute("Stadia has been removed in 2023.1")] Stadia = 40,
        [global::System.@ObsoleteAttribute("CloudRendering is deprecated, please use LinuxHeadlessSimulation (UnityUpgradable) -> LinuxHeadlessSimulation", false)] CloudRendering = 41,
        LinuxHeadlessSimulation = 41,
        [global::System.@ObsoleteAttribute("GameCoreScarlett is deprecated, please use GameCoreXboxSeries (UnityUpgradable) -> GameCoreXboxSeries", false)] GameCoreScarlett = 42,
        GameCoreXboxSeries = 42,
        GameCoreXboxOne = 43,
        PS5 = 44,
        EmbeddedLinux = 45,
        QNX = 46,
        VisionOS = 47,
        Switch2 = 48,
        Kepler = 49,
        [global::System.@ObsoleteAttribute("Use iOS instead (UnityUpgradable) -> iOS", true)] iPhone = -1,
        [global::System.@ObsoleteAttribute("BlackBerry has been removed in 5.4")] BB10 = -1,
        [global::System.@ObsoleteAttribute("Use WSAPlayer instead (UnityUpgradable) -> WSAPlayer", true)] MetroPlayer = -1,
        NoTarget = -2,
    }

    public enum BuildTargetGroup
    {
        Unknown = 0,
        Standalone = 1,
        [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [global::System.@ObsoleteAttribute("WebPlayer was removed in 5.4, consider using WebGL", true)] WebPlayer = 2,
        [global::System.ComponentModel.@EditorBrowsableAttribute((global::System.ComponentModel.EditorBrowsableState)1)] [global::System.@ObsoleteAttribute("Use iOS instead (UnityUpgradable) -> iOS", true)] iPhone = 4,
        iOS = 4,
        [global::System.@ObsoleteAttribute("PS3 has been removed in >=5.5")] PS3 = 5,
        [global::System.@ObsoleteAttribute("XBOX360 has been removed in 5.5")] XBOX360 = 6,
        Android = 7,
        WebGL = 13,
        WSA = 14,
        [global::System.@ObsoleteAttribute("Use WSA instead")] Metro = 14,
        [global::System.@ObsoleteAttribute("Use WSA instead")] WP8 = 15,
        [global::System.@ObsoleteAttribute("BlackBerry has been removed as of 5.4")] BlackBerry = 16,
        [global::System.@ObsoleteAttribute("Tizen has been removed in 2017.3")] Tizen = 17,
        [global::System.@ObsoleteAttribute("PSP2 is no longer supported as of Unity 2018.3")] PSP2 = 18,
        PS4 = 19,
        [global::System.@ObsoleteAttribute("PSM has been removed in >= 5.3")] PSM = 20,
        XboxOne = 21,
        [global::System.@ObsoleteAttribute("SamsungTV has been removed as of 2017.3")] SamsungTV = 22,
        [global::System.@ObsoleteAttribute("Nintendo 3DS support is unavailable since 2018.1")] N3DS = 23,
        [global::System.@ObsoleteAttribute("Wii U support was removed in 2018.1")] WiiU = 24,
        tvOS = 25,
        [global::System.@ObsoleteAttribute("Facebook support was removed in 2019.3")] Facebook = 26,
        Switch = 27,
        [global::System.@ObsoleteAttribute("Lumin has been removed in 2022.2")] Lumin = 28,
        [global::System.@ObsoleteAttribute("Stadia has been removed in 2023.1")] Stadia = 29,
        [global::System.@ObsoleteAttribute("CloudRendering is deprecated, please use LinuxHeadlessSimulation (UnityUpgradable) -> LinuxHeadlessSimulation", false)] CloudRendering = 30,
        LinuxHeadlessSimulation = 30,
        [global::System.@ObsoleteAttribute("GameCoreScarlett is deprecated, please use GameCoreXboxSeries (UnityUpgradable) -> GameCoreXboxSeries", false)] GameCoreScarlett = 31,
        GameCoreXboxSeries = 31,
        GameCoreXboxOne = 32,
        PS5 = 33,
        EmbeddedLinux = 34,
        QNX = 35,
        VisionOS = 36,
        Switch2 = 37,
        Kepler = 38,
    }

    public enum PauseState
    {
        Paused = 0,
        Unpaused = 1,
    }

    public enum PlayModeStateChange
    {
        EnteredEditMode = 0,
        ExitingEditMode = 1,
        EnteredPlayMode = 2,
        ExitingPlayMode = 3,
    }

    public enum PrefabAssetType
    {
        NotAPrefab = 0,
        Regular = 1,
        Model = 2,
        Variant = 3,
        MissingAsset = 4,
    }

    public enum PrefabInstanceStatus
    {
        NotAPrefab = 0,
        Connected = 1,
        [global::System.@ObsoleteAttribute("PrefabInstanceStatus.Disconnected has been deprecated and is not used. Prefabs can not be in a disconnected state.")] Disconnected = 2,
        MissingAsset = 3,
    }

    public enum SerializedPropertyNumericType
    {
        Unknown = 0,
        Int8 = 1,
        UInt8 = 2,
        Int16 = 3,
        UInt16 = 4,
        Int32 = 5,
        UInt32 = 6,
        Int64 = 7,
        UInt64 = 8,
        Float = 100,
        Double = 101,
    }

    public enum SerializedPropertyType
    {
        Generic = -1,
        Integer = 0,
        Boolean = 1,
        Float = 2,
        String = 3,
        Color = 4,
        ObjectReference = 5,
        LayerMask = 6,
        Enum = 7,
        Vector2 = 8,
        Vector3 = 9,
        Vector4 = 10,
        Rect = 11,
        ArraySize = 12,
        Character = 13,
        AnimationCurve = 14,
        Bounds = 15,
        Gradient = 16,
        Quaternion = 17,
        ExposedReference = 18,
        FixedBufferSize = 19,
        Vector2Int = 20,
        Vector3Int = 21,
        RectInt = 22,
        BoundsInt = 23,
        ManagedReference = 24,
        Hash128 = 25,
        RenderingLayerMask = 26,
    }
}

namespace UnityEditor.PackageManager
{
    public enum PackageSource
    {
        Unknown = 0,
        Registry = 1,
        BuiltIn = 2,
        Embedded = 3,
        Local = 4,
        Git = 5,
        LocalTarball = 6,
    }

    public enum StatusCode
    {
        InProgress = 0,
        Success = 1,
        Failure = 2,
    }
}
