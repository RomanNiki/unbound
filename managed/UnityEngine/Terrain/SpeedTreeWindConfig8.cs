namespace UnityEngine
{
    /// <summary>
    /// The wind of a SpeedTree 7 or 8 tree as its wind asset keeps it (the asset's <c>m_Config8</c>):
    /// the file's wind with its heights and distances in metres.
    /// </summary>
    internal sealed class SpeedTreeWindConfig8
    {
        internal float StrengthResponse, DirectionResponse, AnchorOffset, AnchorDistanceScale,
            GustFrequency, GustStrengthMin, GustStrengthMax, GustDurationMin, GustDurationMax, GustRiseScalar, GustFallScalar;
        internal float[][] Oscillation;
        internal float GlobalHeight, GlobalHeightExponent;
        internal float[] GlobalDistance, GlobalDirectionAdherence;
        internal Branch[] BranchLevels;
        internal Leaf[] LeafGroups;
        internal float[] FrondRippleDistance;
        internal float FrondRippleTile, FrondRippleLightingScalar;
        // The rolling noise of the wind asset of a tree whose file has none.
        internal float RollingNoiseSize = 0.005f, RollingNoiseTwist = 9f, RollingNoiseTurbulence = 32f, RollingNoisePeriod = 0.4f,
            RollingNoiseSpeed = 0.05f, RollingBranchFieldMin = 0.5f, RollingBranchLightingAdjust = 0.5f,
            RollingBranchVerticalOffset = -0.5f, RollingLeafRippleMin = 0.5f, RollingLeafTumbleMin = 0.5f;
        internal Vector3 BranchWindAnchor;
        internal float MaxBranchLevel1Length;
        /// <summary>The options, in SpeedTree8 wind-option order.</summary>
        internal bool[] Options;

        internal sealed class Branch
        {
            internal float[] Distance, DirectionAdherence, Whip;
            internal float Turbulence, Twitch, TwitchFreqScale;
        }

        internal sealed class Leaf
        {
            internal float[] RippleDistance, TumbleFlip, TumbleTwist, TumbleDirectionAdherence, TwitchThrow;
            internal float TwitchSharpness, RollMaxScale, RollMinScale, RollSpeed, RollSeparation, LeewardScalar;
        }
    }
}
