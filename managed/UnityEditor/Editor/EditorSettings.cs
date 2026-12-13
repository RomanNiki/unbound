using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor
{
    public enum SerializationMode
    {
        Mixed = 0,
        ForceBinary = 1,
        ForceText = 2,
    }

    public enum EditorBehaviorMode
    {
        Mode3D = 0,
        Mode2D = 1,
    }

    public enum SpritePackerMode
    {
        Disabled = 0,
        [Obsolete("Sprite Packing Tags are deprecated. Please use Sprite Atlas asset.")]
        BuildTimeOnly = 1,
        [Obsolete("Sprite Packing Tags are deprecated. Please use Sprite Atlas asset.")]
        AlwaysOn = 2,
        BuildTimeOnlyAtlas = 3,
        AlwaysOnAtlas = 4,
        SpriteAtlasV2 = 5,
        SpriteAtlasV2Build = 6,
    }

    public enum AssetPipelineMode
    {
        Version1 = 0,
        Version2 = 1,
    }

    public enum CacheServerMode
    {
        AsPreferences = 0,
        Enabled = 1,
        Disabled = 2,
    }

    public enum CacheServerValidationMode
    {
        Disabled = 0,
        UploadOnly = 1,
        Enabled = 2,
        Required = 3,
    }

    public sealed partial class AssetDatabase
    {
        public enum RefreshImportMode
        {
            InProcess = 0,
            OutOfProcessPerQueue = 1,
        }
    }

    public sealed partial class EditorSettings
    {
        internal enum Bc7TextureCompressor
        {
            Default = 0,
            Ispc = 1,
            Bc7e = 2,
        }

        // Offset between the serialized EditorSettings.asset enum value and the 0-based
        // C# property value (matches the Unity 6000.0.71f1 Editor, tests/projects/editorsettings
        // es.etc.zero, es.etc.four, es.etc.oob).
        const int EtcFastNormalOffset = 1;
        const int EtcBestOffset = 3;

        const string DefaultProjectGenerationExtensions = "txt;xml;fnt;cd;asmdef;asmref;rsp;java;cpp;c;mm;m;h";

        static string ReadString(string key, string fallback)
        {
            var node = SettingsAssets.ReadBody("EditorSettings")?.Get(key);
            return node != null ? node.Text : fallback;
        }

        static void WriteString(string key, string value)
        {
            if (SettingsAssets.ReadBody("EditorSettings") == null)
            {
                Stubs.Ignored("UnityEditor.EditorSettings." + key, "the project has no readable EditorSettings.asset");
                return;
            }
            SettingsAssets.Edit("EditorSettings", body => body.Set(key, YText.Scalar(UnityYamlWriter.Scalar(value ?? ""))), keptFromPlayMode: Compat.SettingsPersistenceMeasured);
        }

        static int ReadInt(string key, int fallback) =>
            int.TryParse(SettingsAssets.ReadBody("EditorSettings")?.Get(key)?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value : fallback;

        static void WriteInt(string key, int value)
        {
            if (SettingsAssets.ReadBody("EditorSettings") == null)
            {
                Stubs.Ignored("UnityEditor.EditorSettings." + key, "the project has no readable EditorSettings.asset");
                return;
            }
            SettingsAssets.Edit("EditorSettings", body => body.Set(key, YText.Scalar(value.ToString(CultureInfo.InvariantCulture))), keptFromPlayMode: Compat.SettingsPersistenceMeasured);
        }

        static bool ReadBool(string key, bool fallback)
        {
            var node = SettingsAssets.ReadBody("EditorSettings")?.Get(key);
            if (node == null) return fallback;
            var text = node.Text.Trim();
            return text != "0" && text.Length > 0 && !text.Equals("false", StringComparison.OrdinalIgnoreCase);
        }

        static void WriteBool(string key, bool value)
        {
            if (SettingsAssets.ReadBody("EditorSettings") == null)
            {
                Stubs.Ignored("UnityEditor.EditorSettings." + key, "the project has no readable EditorSettings.asset");
                return;
            }
            SettingsAssets.Edit("EditorSettings", body => body.Set(key, YText.Scalar(value ? "1" : "0")), keptFromPlayMode: Compat.SettingsPersistenceMeasured);
        }

        internal static EditorSettings GetEditorSettings() =>
            SettingsAssets.AtPath("ProjectSettings/EditorSettings.asset")?.Object as EditorSettings;

        internal static void SetEtcTextureCompressorLegacyBehavior()
        {
            if (!Compat.EditorSettingsEtcOffsetsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorSettings.SetEtcTextureCompressorLegacyBehavior");
                return;
            }
            etcTextureFastCompressor = 1;
            etcTextureNormalCompressor = 1;
            etcTextureBestCompressor = 2;
        }

        internal static void SetEtcTextureCompressorDefaultBehavior()
        {
            if (!Compat.EditorSettingsEtcOffsetsMeasured)
            {
                Stubs.NotImplemented("UnityEditor.EditorSettings.SetEtcTextureCompressorDefaultBehavior");
                return;
            }
            etcTextureFastCompressor = 0;
            etcTextureNormalCompressor = 1;
            etcTextureBestCompressor = 1;
        }

        public static string unityRemoteDevice
        {
            get => EditorUserSettings.GetConfigValue("UnityRemoteDevice") ?? "";
            set => EditorUserSettings.SetConfigValue("UnityRemoteDevice", value);
        }

        public static string unityRemoteCompression
        {
            get => EditorUserSettings.GetConfigValue("UnityRemoteCompression") ?? "";
            set => EditorUserSettings.SetConfigValue("UnityRemoteCompression", value);
        }

        public static string unityRemoteResolution
        {
            get => EditorUserSettings.GetConfigValue("UnityRemoteResolution") ?? "";
            set => EditorUserSettings.SetConfigValue("UnityRemoteResolution", value);
        }

        public static string unityRemoteJoystickSource
        {
            get => EditorUserSettings.GetConfigValue("UnityRemoteJoystickSource") ?? "";
            set => EditorUserSettings.SetConfigValue("UnityRemoteJoystickSource", value);
        }

        [Obsolete("Use VersionControlSettings.mode instead.")]
        public static string externalVersionControl
        {
            get => VersionControlSettings.mode;
            set => VersionControlSettings.mode = value;
        }

        public static SerializationMode serializationMode
        {
            get => (SerializationMode)ReadInt("m_SerializationMode", (int)SerializationMode.ForceText);
            set => WriteInt("m_SerializationMode", (int)value);
        }

        [Obsolete("EditorSettings.webSecurityEmulationEnabled is no longer supported, since the Unity Web Player is no longer supported by Unity.")]
        [Unbound.EditorFaithful("Unity's obsolete property always returns false and ignores writes (tests/projects/editorsettings es.set)")]
        public static bool webSecurityEmulationEnabled
        {
            get => false;
            set { }
        }

        [Obsolete("EditorSettings.webSecurityEmulationHostUrl is no longer supported, since the Unity Web Player is no longer supported by Unity.")]
        [Unbound.EditorFaithful("Unity's obsolete property always returns empty string and ignores writes (tests/projects/editorsettings es.set)")]
        public static string webSecurityEmulationHostUrl
        {
            get => "";
            set { }
        }

        public static EditorBehaviorMode defaultBehaviorMode
        {
            get => (EditorBehaviorMode)ReadInt("m_DefaultBehaviorMode", (int)EditorBehaviorMode.Mode3D);
            set => WriteInt("m_DefaultBehaviorMode", (int)value);
        }

        public static SceneAsset prefabRegularEnvironment
        {
            get => SettingsAssets.ReadObjectRef("EditorSettings", "m_PrefabRegularEnvironment") as SceneAsset;
            set
            {
                if (!SettingsAssets.WriteObjectRef("EditorSettings", "m_PrefabRegularEnvironment", value, keptFromPlayMode: Compat.SettingsPersistenceMeasured))
                    Stubs.Ignored("UnityEditor.EditorSettings.prefabRegularEnvironment", "the project has no readable EditorSettings.asset");
            }
        }

        public static SceneAsset prefabUIEnvironment
        {
            get => SettingsAssets.ReadObjectRef("EditorSettings", "m_PrefabUIEnvironment") as SceneAsset;
            set
            {
                if (!SettingsAssets.WriteObjectRef("EditorSettings", "m_PrefabUIEnvironment", value, keptFromPlayMode: Compat.SettingsPersistenceMeasured))
                    Stubs.Ignored("UnityEditor.EditorSettings.prefabUIEnvironment", "the project has no readable EditorSettings.asset");
            }
        }

        public static bool prefabModeAllowAutoSave
        {
            get => ReadBool("m_PrefabModeAllowAutoSave", true);
            set => WriteBool("m_PrefabModeAllowAutoSave", value);
        }

        public static SpritePackerMode spritePackerMode
        {
            get => (SpritePackerMode)SpritePackerModeValue;
            set
            {
                if (SettingsAssets.ReadBody("EditorSettings") == null)
                    Stubs.Ignored("UnityEditor.EditorSettings.m_SpritePackerMode", "the project has no readable EditorSettings.asset");
                SpritePackerModeValue = (int)value;
            }
        }

        public static int spritePackerPaddingPower
        {
            get => ReadInt("m_SpritePackerPaddingPower", 1);
            set => WriteInt("m_SpritePackerPaddingPower", value);
        }

        internal static Bc7TextureCompressor bc7TextureCompressor
        {
            get => (Bc7TextureCompressor)ReadInt("m_Bc7TextureCompressor", (int)Bc7TextureCompressor.Default);
            set => WriteInt("m_Bc7TextureCompressor", (int)value);
        }

        public static int etcTextureCompressorBehavior
        {
            get => ReadInt("m_EtcTextureCompressorBehavior", 1);
            set => WriteInt("m_EtcTextureCompressorBehavior", value);
        }

        public static int etcTextureFastCompressor
        {
            get
            {
                int raw = ReadInt("m_EtcTextureFastCompressor", 1);
                if (!Compat.EditorSettingsEtcOffsetsMeasured)
                {
                    Stubs.Ignored("UnityEditor.EditorSettings.etcTextureFastCompressor", "ETC texture compressor offsets are not measured for this Unity release family");
                    return raw;
                }
                return unchecked(raw - EtcFastNormalOffset);
            }
            set
            {
                if (!Compat.EditorSettingsEtcOffsetsMeasured)
                {
                    Stubs.Ignored("UnityEditor.EditorSettings.etcTextureFastCompressor", "ETC texture compressor offsets are not measured for this Unity release family");
                    WriteInt("m_EtcTextureFastCompressor", value);
                    return;
                }
                WriteInt("m_EtcTextureFastCompressor", unchecked(value + EtcFastNormalOffset));
            }
        }

        public static int etcTextureNormalCompressor
        {
            get
            {
                int raw = ReadInt("m_EtcTextureNormalCompressor", 2);
                if (!Compat.EditorSettingsEtcOffsetsMeasured)
                {
                    Stubs.Ignored("UnityEditor.EditorSettings.etcTextureNormalCompressor", "ETC texture compressor offsets are not measured for this Unity release family");
                    return raw;
                }
                return unchecked(raw - EtcFastNormalOffset);
            }
            set
            {
                if (!Compat.EditorSettingsEtcOffsetsMeasured)
                {
                    Stubs.Ignored("UnityEditor.EditorSettings.etcTextureNormalCompressor", "ETC texture compressor offsets are not measured for this Unity release family");
                    WriteInt("m_EtcTextureNormalCompressor", value);
                    return;
                }
                WriteInt("m_EtcTextureNormalCompressor", unchecked(value + EtcFastNormalOffset));
            }
        }

        public static int etcTextureBestCompressor
        {
            get
            {
                int raw = ReadInt("m_EtcTextureBestCompressor", 4);
                if (!Compat.EditorSettingsEtcOffsetsMeasured)
                {
                    Stubs.Ignored("UnityEditor.EditorSettings.etcTextureBestCompressor", "ETC texture compressor offsets are not measured for this Unity release family");
                    return raw;
                }
                return unchecked(raw - EtcBestOffset);
            }
            set
            {
                if (!Compat.EditorSettingsEtcOffsetsMeasured)
                {
                    Stubs.Ignored("UnityEditor.EditorSettings.etcTextureBestCompressor", "ETC texture compressor offsets are not measured for this Unity release family");
                    WriteInt("m_EtcTextureBestCompressor", value);
                    return;
                }
                WriteInt("m_EtcTextureBestCompressor", unchecked(value + EtcBestOffset));
            }
        }

        public static bool enableTextureStreamingInEditMode
        {
            get => ReadBool("m_EnableTextureStreamingInEditMode", true);
            set => WriteBool("m_EnableTextureStreamingInEditMode", value);
        }

        public static bool enableTextureStreamingInPlayMode
        {
            get => ReadBool("m_EnableTextureStreamingInPlayMode", true);
            set => WriteBool("m_EnableTextureStreamingInPlayMode", value);
        }

        public static bool asyncShaderCompilation
        {
            get => ReadBool("m_AsyncShaderCompilation", true);
            set
            {
                WriteBool("m_AsyncShaderCompilation", value);
                Native.SetAsyncShaderCompilation(value);
            }
        }

        /// <summary>Synchronizes the persisted <c>m_AsyncShaderCompilation</c> flag from
        /// <c>ProjectSettings/EditorSettings.asset</c> into the native renderer toggle during startup.</summary>
        internal static void SyncNativeAsyncShaderCompilation() =>
            Native.SetAsyncShaderCompilation(asyncShaderCompilation);

        [Unbound.EditorFaithful("Unity 6000.0 always returns true and ignores writes (tests/projects/editorsettings es.set)")]
        public static bool cachingShaderPreprocessor
        {
            get => true;
            set { }
        }

        public static string[] projectGenerationUserExtensions
        {
            get => Internal_ProjectGenerationUserExtensions
                .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.TrimStart('.', '*'))
                .ToArray();
            set
            {
                if (value == null) throw new ArgumentNullException(nameof(value));
                Internal_ProjectGenerationUserExtensions = string.Join(";", value);
            }
        }

        [EditorBrowsable(EditorBrowsableState.Never)]
        public static string[] projectGenerationBuiltinExtensions =>
            new[] { "cs", "uxml", "uss", "shader", "compute", "cginc", "hlsl", "glslinc", "template", "raytrace" };

        internal static string Internal_ProjectGenerationUserExtensions
        {
            get => ReadString("m_ProjectGenerationIncludedExtensions", DefaultProjectGenerationExtensions);
            set => WriteString("m_ProjectGenerationIncludedExtensions", value);
        }

        public static bool useLegacyProbeSampleCount
        {
            get => ReadBool("m_UseLegacyProbeSampleCount", false);
            set => WriteBool("m_UseLegacyProbeSampleCount", value);
        }

        [Obsolete("The disableCookiesInLightmapper setting is no longer supported. Cookies are always enabled in the Progressive Lightmapper.", true)]
        [Unbound.EditorFaithful("Unity's obsolete property always returns false and ignores writes (tests/projects/editorsettings es.set)")]
        public static bool disableCookiesInLightmapper
        {
            get => false;
            set { }
        }

        [Obsolete("The enableCookiesInLightmapper setting is no longer supported. Cookies are always enabled in the Progressive Lightmapper.")]
        [Unbound.EditorFaithful("Unity's obsolete property always returns true and ignores writes (tests/projects/editorsettings es.set)")]
        public static bool enableCookiesInLightmapper
        {
            get => true;
            set { }
        }

        [Obsolete("Bake with the Progressive Lightmapper.The backend that uses Enlighten to bake is obsolete.", true)]
        public static bool enableEnlightenBakedGI
        {
            get => ReadBool("m_EnableEnlightenBakedGI", false);
            set => WriteBool("m_EnableEnlightenBakedGI", value);
        }

        public static bool serializeInlineMappingsOnOneLine
        {
            get => ReadBool("m_SerializeInlineMappingsOnOneLine", true);
            set => WriteBool("m_SerializeInlineMappingsOnOneLine", value);
        }

        public static AssetPipelineMode assetPipelineMode =>
            (AssetPipelineMode)ReadInt("m_AssetPipelineMode", (int)AssetPipelineMode.Version2);

        public static CacheServerMode cacheServerMode
        {
            get => (CacheServerMode)ReadInt("m_CacheServerMode", (int)CacheServerMode.AsPreferences);
            set => WriteInt("m_CacheServerMode", (int)value);
        }

        public static AssetDatabase.RefreshImportMode refreshImportMode
        {
            get => (AssetDatabase.RefreshImportMode)ReadInt("m_RefreshImportMode", (int)AssetDatabase.RefreshImportMode.InProcess);
            set => WriteInt("m_RefreshImportMode", (int)value);
        }

        public static string cacheServerEndpoint
        {
            get => ReadString("m_CacheServerEndpoint", "");
            set => WriteString("m_CacheServerEndpoint", value);
        }

        public static string cacheServerNamespacePrefix
        {
            get => ReadString("m_CacheServerNamespacePrefix", "default");
            set => WriteString("m_CacheServerNamespacePrefix", value);
        }

        public static bool cacheServerEnableDownload
        {
            get => ReadBool("m_CacheServerEnableDownload", true);
            set => WriteBool("m_CacheServerEnableDownload", value);
        }

        public static bool cacheServerEnableUpload
        {
            get => ReadBool("m_CacheServerEnableUpload", true);
            set => WriteBool("m_CacheServerEnableUpload", value);
        }

        public static bool cacheServerEnableAuth
        {
            get => ReadBool("m_CacheServerEnableAuth", false);
            set => WriteBool("m_CacheServerEnableAuth", value);
        }

        public static bool cacheServerEnableTls
        {
            get => ReadBool("m_CacheServerEnableTls", false);
            set => WriteBool("m_CacheServerEnableTls", value);
        }

        public static CacheServerValidationMode cacheServerValidationMode
        {
            get => (CacheServerValidationMode)ReadInt("m_CacheServerValidationMode", (int)CacheServerValidationMode.Enabled);
            set => WriteInt("m_CacheServerValidationMode", (int)value);
        }

        public static int cacheServerDownloadBatchSize
        {
            get => ReadInt("m_CacheServerDownloadBatchSize", 128);
            set => WriteInt("m_CacheServerDownloadBatchSize", value);
        }

        public static bool assetNamingUsesSpace
        {
            get => ReadBool("m_AssetNamingUsesSpace", true);
            set => WriteBool("m_AssetNamingUsesSpace", value);
        }

        public static bool referencedClipsExactNaming
        {
            get => ReadBool("m_ReferencedClipsExactNaming", true);
            set => WriteBool("m_ReferencedClipsExactNaming", value);
        }
    }
}
