#pragma warning disable 0618
using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace UnityEditor
{
    [Obsolete("LightmapBakeQuality has been deprecated.", false)]
    public enum LightmapBakeQuality
    {
        High = 0,
        Low = 1,
    }

    /// <summary>
    /// Legacy Editor lightmap settings facade delegating to the active scene's <see cref="LightingSettings"/>
    /// (Unity 6000.0 <c>LightmapEditorSettings</c>, measured in tests/projects/graphicsrest).
    /// </summary>
    public static partial class LightmapEditorSettings
    {
        static int s_MaxAtlasHeight = 1024;
        static LightmapSettings s_LightmapSettings;

        internal static UnityEngine.Object GetLightmapSettings()
        {
            if (s_LightmapSettings == null)
                s_LightmapSettings = new LightmapSettings { hideFlags = HideFlags.HideAndDontSave };
            return s_LightmapSettings;
        }

        [Obsolete("LightmapEditorSettings.lightmapper is obsolete, use LightingSettings.lightmapper instead. ", false)]
        public static Lightmapper lightmapper
        {
            get => ConvertToOldLightmapperEnum(Lightmapping.GetLightingSettingsOrDefaultsFallback().lightmapper);
            set => Lightmapping.GetOrCreateLightingsSettings().lightmapper = ConvertToNewLightmapperEnum(value);
        }

        static Lightmapper ConvertToOldLightmapperEnum(LightingSettings.Lightmapper value) => value switch
        {
            LightingSettings.Lightmapper.ProgressiveCPU => Lightmapper.ProgressiveCPU,
            LightingSettings.Lightmapper.ProgressiveGPU => Lightmapper.ProgressiveGPU,
            _ => LogAndFallback("Unsupported Lightmapper type was added and not handled correctly. ", Lightmapper.ProgressiveCPU),
        };

        static LightingSettings.Lightmapper ConvertToNewLightmapperEnum(Lightmapper value) => value switch
        {
            Lightmapper.ProgressiveCPU => LightingSettings.Lightmapper.ProgressiveCPU,
            Lightmapper.ProgressiveGPU => LightingSettings.Lightmapper.ProgressiveGPU,
            _ => LogAndFallback("Unsupported Lightmapper type was added and not handled correctly. ", LightingSettings.Lightmapper.ProgressiveCPU),
        };

        [Obsolete("LightmapEditorSettings.lightmapsMode is obsolete, use LightingSettings.directionalityMode instead. ", false)]
        public static LightmapsMode lightmapsMode
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().directionalityMode;
            set => Lightmapping.GetOrCreateLightingsSettings().directionalityMode = value;
        }

        [Obsolete("LightmapEditorSettings.mixedBakeMode is obsolete, use LightingSettings.mixedBakeMode instead. ", false)]
        public static MixedLightingMode mixedBakeMode
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().mixedBakeMode;
            set => Lightmapping.GetOrCreateLightingsSettings().mixedBakeMode = value;
        }

        [Obsolete("LightmapEditorSettings.sampling is obsolete, use LightingSettings.sampling instead. ", false)]
        public static Sampling sampling
        {
            get => ConvertToOldSamplingEnum(Lightmapping.GetLightingSettingsOrDefaultsFallback().sampling);
            set => Lightmapping.GetOrCreateLightingsSettings().sampling = ConvertToNewSamplingEnum(value);
        }

        static Sampling ConvertToOldSamplingEnum(LightingSettings.Sampling value) => value switch
        {
            LightingSettings.Sampling.Auto => Sampling.Auto,
            LightingSettings.Sampling.Fixed => Sampling.Fixed,
            _ => LogAndFallback("Unsupported Sampling type was added and not handled correctly. ", Sampling.Fixed),
        };

        static LightingSettings.Sampling ConvertToNewSamplingEnum(Sampling value) => value switch
        {
            Sampling.Auto => LightingSettings.Sampling.Auto,
            Sampling.Fixed => LightingSettings.Sampling.Fixed,
            _ => LogAndFallback("Unsupported Sampling type was added and not handled correctly. ", LightingSettings.Sampling.Fixed),
        };

        [Obsolete("LightmapEditorSettings.directSampleCount is obsolete, use LightingSettings.directSampleCount instead. ", false)]
        public static int directSampleCount
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().directSampleCount;
            set => Lightmapping.GetOrCreateLightingsSettings().directSampleCount = value;
        }

        [Obsolete("LightmapEditorSettings.indirectSampleCount is obsolete, use LightingSettings.indirectSampleCount instead. ", false)]
        public static int indirectSampleCount
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().indirectSampleCount;
            set => Lightmapping.GetOrCreateLightingsSettings().indirectSampleCount = value;
        }

        [Obsolete("LightmapEditorSettings.bounces is obsolete, use LightingSettings.maxBounces instead. ", false)]
        public static int bounces
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().maxBounces;
            set => Lightmapping.GetOrCreateLightingsSettings().maxBounces = value;
        }

        [Obsolete("LightmapEditorSettings.prioritizeView is obsolete, use LightingSettings.prioritizeView instead. ", false)]
        public static bool prioritizeView
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().prioritizeView;
            set => Lightmapping.GetOrCreateLightingsSettings().prioritizeView = value;
        }

        [Obsolete("LightmapEditorSettings.filteringMode is obsolete, use LightingSettings.filteringMode instead. ", false)]
        public static FilterMode filteringMode
        {
            get => ConvertToOldFilteringModeEnum(Lightmapping.GetLightingSettingsOrDefaultsFallback().filteringMode);
            set => Lightmapping.GetOrCreateLightingsSettings().filteringMode = ConvertToNewFilteringModeEnum(value);
        }

        static FilterMode ConvertToOldFilteringModeEnum(LightingSettings.FilterMode value) => value switch
        {
            LightingSettings.FilterMode.None => FilterMode.None,
            LightingSettings.FilterMode.Auto => FilterMode.Auto,
            LightingSettings.FilterMode.Advanced => FilterMode.Advanced,
            _ => LogAndFallback("Unsupported FilterMode type was added and not handled correctly. ", FilterMode.Advanced),
        };

        static LightingSettings.FilterMode ConvertToNewFilteringModeEnum(FilterMode value) => value switch
        {
            FilterMode.None => LightingSettings.FilterMode.None,
            FilterMode.Auto => LightingSettings.FilterMode.Auto,
            FilterMode.Advanced => LightingSettings.FilterMode.Advanced,
            _ => LogAndFallback("Unsupported FilterMode type was added and not handled correctly. ", LightingSettings.FilterMode.Advanced),
        };

        [Obsolete("LightmapEditorSettings.denoiserTypeDirect is obsolete, use LightingSettings.denoiserTypeDirect instead. ", false)]
        public static DenoiserType denoiserTypeDirect
        {
            get => ConvertToOldDenoiserTypeEnum(Lightmapping.GetLightingSettingsOrDefaultsFallback().denoiserTypeDirect);
            set => Lightmapping.GetOrCreateLightingsSettings().denoiserTypeDirect = ConvertToNewDenoiserTypeEnum(value);
        }

        [Obsolete("LightmapEditorSettings.denoiserTypeIndirect is obsolete, use LightingSettings.denoiserTypeIndirect instead. ", false)]
        public static DenoiserType denoiserTypeIndirect
        {
            get => ConvertToOldDenoiserTypeEnum(Lightmapping.GetLightingSettingsOrDefaultsFallback().denoiserTypeIndirect);
            set => Lightmapping.GetOrCreateLightingsSettings().denoiserTypeIndirect = ConvertToNewDenoiserTypeEnum(value);
        }

        [Obsolete("LightmapEditorSettings.denoiserTypeAO is obsolete, use LightingSettings.denoiserTypeAO instead. ", false)]
        public static DenoiserType denoiserTypeAO
        {
            get => ConvertToOldDenoiserTypeEnum(Lightmapping.GetLightingSettingsOrDefaultsFallback().denoiserTypeAO);
            set => Lightmapping.GetOrCreateLightingsSettings().denoiserTypeAO = ConvertToNewDenoiserTypeEnum(value);
        }

        static DenoiserType ConvertToOldDenoiserTypeEnum(LightingSettings.DenoiserType value) => value switch
        {
            LightingSettings.DenoiserType.None => DenoiserType.None,
            LightingSettings.DenoiserType.Optix => DenoiserType.Optix,
            LightingSettings.DenoiserType.OpenImage => DenoiserType.OpenImage,
            _ => LogAndFallback("Unsupported DenoiserType type was added and not handled correctly. ", DenoiserType.None),
        };

        static LightingSettings.DenoiserType ConvertToNewDenoiserTypeEnum(DenoiserType value) => value switch
        {
            DenoiserType.None => LightingSettings.DenoiserType.None,
            DenoiserType.Optix => LightingSettings.DenoiserType.Optix,
            DenoiserType.OpenImage => LightingSettings.DenoiserType.OpenImage,
            _ => LogAndFallback("Unsupported DenoiserType type was added and not handled correctly. ", LightingSettings.DenoiserType.None),
        };

        [Obsolete("LightmapEditorSettings.filterTypeDirect is obsolete, use LightingSettings.filterTypeDirect instead. ", false)]
        public static FilterType filterTypeDirect
        {
            get => ConvertToOldFilterTypeEnum(Lightmapping.GetLightingSettingsOrDefaultsFallback().filterTypeDirect);
            set => Lightmapping.GetOrCreateLightingsSettings().filterTypeDirect = ConvertToNewFilterTypeEnum(value);
        }

        [Obsolete("LightmapEditorSettings.filterTypeIndirect is obsolete, use LightingSettings.filterTypeIndirect instead. ", false)]
        public static FilterType filterTypeIndirect
        {
            get => ConvertToOldFilterTypeEnum(Lightmapping.GetLightingSettingsOrDefaultsFallback().filterTypeIndirect);
            set => Lightmapping.GetOrCreateLightingsSettings().filterTypeIndirect = ConvertToNewFilterTypeEnum(value);
        }

        [Obsolete("LightmapEditorSettings.filterTypeAO is obsolete, use LightingSettings.filterTypeAO instead. ", false)]
        public static FilterType filterTypeAO
        {
            get => ConvertToOldFilterTypeEnum(Lightmapping.GetLightingSettingsOrDefaultsFallback().filterTypeAO);
            set => Lightmapping.GetOrCreateLightingsSettings().filterTypeAO = ConvertToNewFilterTypeEnum(value);
        }

        static FilterType ConvertToOldFilterTypeEnum(LightingSettings.FilterType value) => value switch
        {
            LightingSettings.FilterType.Gaussian => FilterType.Gaussian,
            LightingSettings.FilterType.ATrous => FilterType.ATrous,
            LightingSettings.FilterType.None => FilterType.None,
            _ => LogAndFallback("Unsupported FilterType type was added and not handled correctly. ", FilterType.None),
        };

        static LightingSettings.FilterType ConvertToNewFilterTypeEnum(FilterType value) => value switch
        {
            FilterType.Gaussian => LightingSettings.FilterType.Gaussian,
            FilterType.ATrous => LightingSettings.FilterType.ATrous,
            FilterType.None => LightingSettings.FilterType.None,
            _ => LogAndFallback("Unsupported FilterType type was added and not handled correctly. ", LightingSettings.FilterType.None),
        };

        [Obsolete("LightmapEditorSettings.filteringGaussRadiusDirect is obsolete, use LightingSettings.filteringGaussianRadiusDirect instead. ", false)]
        public static int filteringGaussRadiusDirect
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().filteringGaussRadiusDirect;
            set => Lightmapping.GetOrCreateLightingsSettings().filteringGaussRadiusDirect = value;
        }

        [Obsolete("LightmapEditorSettings.filteringGaussRadiusIndirect is obsolete, use LightingSettings.filteringGaussianRadiusIndirect instead. ", false)]
        public static int filteringGaussRadiusIndirect
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().filteringGaussRadiusIndirect;
            set => Lightmapping.GetOrCreateLightingsSettings().filteringGaussRadiusIndirect = value;
        }

        [Obsolete("LightmapEditorSettings.filteringGaussRadiusAO is obsolete, use LightingSettings.filteringGaussianRadiusAO instead. ", false)]
        public static int filteringGaussRadiusAO
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().filteringGaussRadiusAO;
            set => Lightmapping.GetOrCreateLightingsSettings().filteringGaussRadiusAO = value;
        }

        [Obsolete("LightmapEditorSettings.filteringAtrousPositionSigmaDirect is obsolete, use LightingSettings.filteringAtrousPositionSigmaDirect instead. ", false)]
        public static float filteringAtrousPositionSigmaDirect
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().filteringAtrousPositionSigmaDirect;
            set => Lightmapping.GetOrCreateLightingsSettings().filteringAtrousPositionSigmaDirect = value;
        }

        [Obsolete("LightmapEditorSettings.filteringAtrousPositionSigmaIndirect is obsolete, use LightingSettings.filteringAtrousPositionSigmaIndirect instead. ", false)]
        public static float filteringAtrousPositionSigmaIndirect
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().filteringAtrousPositionSigmaIndirect;
            set => Lightmapping.GetOrCreateLightingsSettings().filteringAtrousPositionSigmaIndirect = value;
        }

        // Matches Unity 6000.0.71f1 (reads and writes filteringAtrousPositionSigmaIndirect; tests/projects/graphicsrest lm.def.atrous & lm.mut.denoiseFilter).
        [Obsolete("LightmapEditorSettings.filteringAtrousPositionSigmaIndirect is obsolete, use LightingSettings.filteringAtrousPositionSigmaIndirect instead. ", false)]
        public static float filteringAtrousPositionSigmaAO
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().filteringAtrousPositionSigmaIndirect;
            set => Lightmapping.GetOrCreateLightingsSettings().filteringAtrousPositionSigmaIndirect = value;
        }

        [Obsolete("LightmapEditorSettings.environmentMIS is obsolete, use LightingSettings.environmentImportanceSampling instead. ", false)]
        internal static int environmentMIS
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().environmentImportanceSampling ? 1 : 0;
            set => Lightmapping.GetOrCreateLightingsSettings().environmentImportanceSampling = value != 0;
        }

        [Obsolete("LightmapEditorSettings.environmentSampleCount is obsolete, use LightingSettings.environmentSampleCount instead. ", false)]
        public static int environmentSampleCount
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().environmentSampleCount;
            set => Lightmapping.GetOrCreateLightingsSettings().environmentSampleCount = value;
        }

        [Obsolete("LightmapEditorSettings.environmentReferencePointCount is obsolete, use LightingSettings.environmentReferencePointCount instead. ", false)]
        internal static int environmentReferencePointCount
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().environmentReferencePointCount;
            set => Lightmapping.GetOrCreateLightingsSettings().environmentReferencePointCount = value;
        }

        [Obsolete("LightmapEditorSettings.lightProbeSampleCountMultiplier is obsolete, use LightingSettings.lightProbeSampleCountMultiplier instead. ", false)]
        internal static float lightProbeSampleCountMultiplier
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().lightProbeSampleCountMultiplier;
            set => Lightmapping.GetOrCreateLightingsSettings().lightProbeSampleCountMultiplier = value;
        }

        [Obsolete("LightmapEditorSettings.maxAtlasSize is obsolete, use LightingSettings.lightmapMaxSize instead. ", false)]
        public static int maxAtlasSize
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().lightmapMaxSize;
            set => Lightmapping.GetOrCreateLightingsSettings().lightmapMaxSize = value;
        }

        [Obsolete("LightmapEditorSettings.realtimeResolution is obsolete, use LightingSettings.indirectResolution instead. ", false)]
        public static float realtimeResolution
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().indirectResolution;
            set => Lightmapping.GetOrCreateLightingsSettings().indirectResolution = value;
        }

        [Obsolete("LightmapEditorSettings.bakeResolution is obsolete, use LightingSettings.lightmapResolution instead. ", false)]
        public static float bakeResolution
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().lightmapResolution;
            set => Lightmapping.GetOrCreateLightingsSettings().lightmapResolution = value;
        }

        [Obsolete("LightmapEditorSettings.textureCompression is obsolete, use LightingSettings.compressLightmaps instead. ", false)]
        public static bool textureCompression
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().compressLightmaps;
            set => Lightmapping.GetOrCreateLightingsSettings().compressLightmaps = value;
        }

        public static ReflectionCubemapCompression reflectionCubemapCompression
        {
            get => UnityEngine.SceneManagement.SceneManager.GetActiveScene().Data?.ReflectionCubemapCompression ?? ReflectionCubemapCompression.Auto;
            set
            {
                var data = UnityEngine.SceneManagement.SceneManager.GetActiveScene().Data;
                if (data != null) data.ReflectionCubemapCompression = value;
            }
        }

        [Obsolete("LightmapEditorSettings.enableAmbientOcclusion is obsolete, use LightingSettings.ao instead. ", false)]
        public static bool enableAmbientOcclusion
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().ao;
            set => Lightmapping.GetOrCreateLightingsSettings().ao = value;
        }

        [Obsolete("LightmapEditorSettings.aoMaxDistance is obsolete, use LightingSettings.aoMaxDistance instead. ", false)]
        public static float aoMaxDistance
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().aoMaxDistance;
            set => Lightmapping.GetOrCreateLightingsSettings().aoMaxDistance = value;
        }

        [Obsolete("LightmapEditorSettings.aoExponentIndirect is obsolete, use LightingSettings.aoExponentIndirect instead. ", false)]
        public static float aoExponentIndirect
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().aoExponentIndirect;
            set => Lightmapping.GetOrCreateLightingsSettings().aoExponentIndirect = value;
        }

        [Obsolete("LightmapEditorSettings.aoExponentDirect is obsolete, use LightingSettings.aoExponentDirect instead. ", false)]
        public static float aoExponentDirect
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().aoExponentDirect;
            set => Lightmapping.GetOrCreateLightingsSettings().aoExponentDirect = value;
        }

        [Obsolete("LightmapEditorSettings.padding is obsolete, use LightingSettings.lightmapPadding instead. ", false)]
        public static int padding
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().lightmapPadding;
            set => Lightmapping.GetOrCreateLightingsSettings().lightmapPadding = value;
        }

        [Obsolete("LightmapEditorSettings.exportTrainingData is obsolete, use LightingSettings.exportTrainingData instead. ", false)]
        public static bool exportTrainingData
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().exportTrainingData;
            set => Lightmapping.GetOrCreateLightingsSettings().exportTrainingData = value;
        }

        [Obsolete("LightmapEditorSettings.trainingDataDestination is obsolete, use LightingSettings.trainingDataDestination instead. ", false)]
        public static string trainingDataDestination
        {
            get => Lightmapping.GetLightingSettingsOrDefaultsFallback().trainingDataDestination;
            set => Lightmapping.GetOrCreateLightingsSettings().trainingDataDestination = value;
        }

        // Deprecated removed-feature properties (measured in tests/projects/graphicsrest lm.depr.def)
        [Obsolete("LightmapEditorSettings.aoContrast has been deprecated.", false)] [Unbound.EditorFaithful("deprecated removed setting returns 0 and ignores set (tests/projects/graphicsrest lm.depr.def)")]
        public static float aoContrast { get => 0f; set { } }
        [Obsolete("LightmapEditorSettings.aoAmount has been deprecated.", false)] [Unbound.EditorFaithful("deprecated removed setting returns 0 and ignores set (tests/projects/graphicsrest lm.depr.def)")]
        public static float aoAmount { get => 0f; set { } }
        [Obsolete("LightmapEditorSettings.lockAtlas has been deprecated.", false)] [Unbound.EditorFaithful("deprecated removed setting returns false and ignores set (tests/projects/graphicsrest lm.depr.def)")]
        public static bool lockAtlas { get => false; set { } }
        [Obsolete("LightmapEditorSettings.skyLightColor has been deprecated.", false)] [Unbound.EditorFaithful("deprecated removed setting returns black and ignores set (tests/projects/graphicsrest lm.depr.def)")]
        public static Color skyLightColor { get => Color.black; set { } }
        [Obsolete("LightmapEditorSettings.skyLightIntensity has been deprecated.", false)] [Unbound.EditorFaithful("deprecated removed setting returns 0 and ignores set (tests/projects/graphicsrest lm.depr.def)")]
        public static float skyLightIntensity { get => 0f; set { } }
        [Obsolete("LightmapEditorSettings.quality has been deprecated.", false)] [Unbound.EditorFaithful("deprecated removed setting returns High and ignores set (tests/projects/graphicsrest lm.depr.def)")]
        public static LightmapBakeQuality quality { get => LightmapBakeQuality.High; set { } }
        [Obsolete("LightmapEditorSettings.bounceBoost has been deprecated.", false)] [Unbound.EditorFaithful("deprecated removed setting returns 0 and ignores set (tests/projects/graphicsrest lm.depr.def)")]
        public static float bounceBoost { get => 0f; set { } }
        [Obsolete("LightmapEditorSettings.finalGatherRays has been deprecated.", false)] [Unbound.EditorFaithful("deprecated removed setting returns 0 and ignores set (tests/projects/graphicsrest lm.depr.def)")]
        public static int finalGatherRays { get => 0; set { } }
        [Obsolete("LightmapEditorSettings.finalGatherContrastThreshold has been deprecated.", false)] [Unbound.EditorFaithful("deprecated removed setting returns 0 and ignores set")]
        public static float finalGatherContrastThreshold { get => 0f; set { } }
        [Obsolete("LightmapEditorSettings.finalGatherGradientThreshold has been deprecated.", false)] [Unbound.EditorFaithful("deprecated removed setting returns 0 and ignores set")]
        public static float finalGatherGradientThreshold { get => 0f; set { } }
        [Obsolete("LightmapEditorSettings.finalGatherInterpolationPoints has been deprecated.", false)] [Unbound.EditorFaithful("deprecated removed setting returns 0 and ignores set")]
        public static int finalGatherInterpolationPoints { get => 0; set { } }
        [Obsolete("LightmapEditorSettings.lastUsedResolution has been deprecated.", false)] [Unbound.EditorFaithful("deprecated removed setting returns 0 and ignores set (tests/projects/graphicsrest lm.depr.def)")]
        public static float lastUsedResolution { get => 0f; set { } }
        [Obsolete("LightmapEditorSettings.bounceIntensity has been deprecated.", false)] [Unbound.EditorFaithful("deprecated removed setting returns 0 and ignores set (tests/projects/graphicsrest lm.depr.def)")]
        public static float bounceIntensity { get => 0f; set { } }
        [Obsolete("resolution is now called realtimeResolution (UnityUpgradable) -> realtimeResolution", false)]
        public static float resolution { get => realtimeResolution; set => realtimeResolution = value; }
        [Obsolete("LightmapEditorSettings.maxAtlasWidth is now called maxAtlasSize (UnityUpgradable) -> maxAtlasSize", false)]
        public static int maxAtlasWidth { get => maxAtlasSize; set => maxAtlasSize = value; }
        [Obsolete("LightmapEditorSettings.maxAtlasHeight has been deprecated. Only square atlases are supported, please use the maxAtlasSize instead. ")]
        public static int maxAtlasHeight { get => s_MaxAtlasHeight; set => s_MaxAtlasHeight = value; }

        static T LogAndFallback<T>(string message, T fallback)
        {
            Debug.LogError(message);
            return fallback;
        }

        [Obsolete("LightmapEditorSettings.Lightmapper is obsolete. Use LightingSettings.Lightmapper instead. ", false)]
        public enum Lightmapper
        {
            [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
            [Obsolete("Use Lightmapper.ProgressiveCPU instead. (UnityUpgradable) -> UnityEditor.LightmapEditorSettings/Lightmapper.ProgressiveCPU", true)]
            Radiosity = 0,
            [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
            [Obsolete("Use Lightmapper.ProgressiveCPU instead. (UnityUpgradable) -> UnityEditor.LightmapEditorSettings/Lightmapper.ProgressiveCPU", true)]
            Enlighten = 0,
            [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
            [Obsolete("Use Lightmapper.ProgressiveCPU instead. (UnityUpgradable) -> UnityEditor.LightmapEditorSettings/Lightmapper.ProgressiveCPU", true)]
            PathTracer = 1,
            ProgressiveCPU = 1,
            ProgressiveGPU = 2,
        }

        [Obsolete("LightmapEditorSettings.Sampling is obsolete. Use LightingSettings.Sampling instead. ", false)]
        public enum Sampling
        {
            Auto = 0,
            Fixed = 1,
        }

        [Obsolete("LightmapEditorSettings.FilterMode is obsolete. Use LightingSettings.FilterMode instead. ", false)]
        public enum FilterMode
        {
            None = 0,
            Auto = 1,
            Advanced = 2,
        }

        [Obsolete("LightmapEditorSettings.DenoiserType is obsolete. Use LightingSettings.DenoiserType instead. ", false)]
        public enum DenoiserType
        {
            None = 0,
            Optix = 1,
            OpenImage = 2,
            RadeonPro = 3,
        }

        [Obsolete("LightmapEditorSettings.FilterType is obsolete. Use LightingSettings.FilterType instead. ", false)]
        public enum FilterType
        {
            Gaussian = 0,
            ATrous = 1,
            None = 2,
        }
    }
}
