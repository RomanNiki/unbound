namespace Unbound.SpeedTree
{
    using UnityEngine;

    /// <summary>Factory constructing <see cref="SpeedTreeWindConfig8"/> from SpeedTree 7/8 files.</summary>
    internal static class SpeedTreeWindConfig8Factory
    {
        /// <summary>The wind asset's configuration of a SpeedTree 8 file's wind at the import's
        /// <paramref name="scale"/>.</summary>
        internal static SpeedTreeWindConfig8 From(SpeedTree8File.Wind wind, float scale)
        {
            var config = new SpeedTreeWindConfig8
            {
                StrengthResponse = wind.StrengthResponse,
                DirectionResponse = wind.DirectionResponse,
                AnchorOffset = wind.AnchorOffset,
                AnchorDistanceScale = wind.AnchorDistanceScale,
                GustFrequency = wind.GustFrequency,
                GustStrengthMin = wind.GustStrengthMin,
                GustStrengthMax = wind.GustStrengthMax,
                GustDurationMin = wind.GustDurationMin,
                GustDurationMax = wind.GustDurationMax,
                GustRiseScalar = wind.GustRiseScalar,
                GustFallScalar = wind.GustFallScalar,
                Oscillation = new float[wind.Oscillation.Length][],
                GlobalHeight = wind.GlobalHeight * scale,
                GlobalHeightExponent = wind.GlobalHeightExponent,
                GlobalDistance = Scaled(wind.GlobalDistance, scale),
                GlobalDirectionAdherence = (float[])wind.GlobalDirectionAdherence.Clone(),
                BranchLevels = new SpeedTreeWindConfig8.Branch[wind.BranchLevels.Length],
                LeafGroups = new SpeedTreeWindConfig8.Leaf[wind.LeafGroups.Length],
                FrondRippleDistance = Scaled(wind.FrondRippleDistance, scale),
                FrondRippleTile = wind.FrondRippleTile,
                FrondRippleLightingScalar = wind.FrondRippleLightingScalar,
                BranchWindAnchor = new Vector3(wind.BranchWindAnchor.X, wind.BranchWindAnchor.Y, wind.BranchWindAnchor.Z),
                MaxBranchLevel1Length = wind.MaxBranchLevel1Length * scale,
                Options = (bool[])wind.Options.Clone(),
            };
            for (int i = 0; i < config.Oscillation.Length; i++) config.Oscillation[i] = (float[])wind.Oscillation[i].Clone();
            for (int i = 0; i < config.BranchLevels.Length; i++)
            {
                var b = wind.BranchLevels[i];
                config.BranchLevels[i] = new SpeedTreeWindConfig8.Branch
                {
                    Distance = Scaled(b.Distance, scale),
                    DirectionAdherence = (float[])b.DirectionAdherence.Clone(),
                    Whip = (float[])b.Whip.Clone(),
                    Turbulence = b.Turbulence,
                    Twitch = b.Twitch,
                    TwitchFreqScale = b.TwitchFreqScale,
                };
            }
            for (int i = 0; i < config.LeafGroups.Length; i++)
            {
                var l = wind.LeafGroups[i];
                config.LeafGroups[i] = new SpeedTreeWindConfig8.Leaf
                {
                    RippleDistance = Scaled(l.RippleDistance, scale),
                    TumbleFlip = (float[])l.TumbleFlip.Clone(),
                    TumbleTwist = (float[])l.TumbleTwist.Clone(),
                    TumbleDirectionAdherence = (float[])l.TumbleDirectionAdherence.Clone(),
                    TwitchThrow = (float[])l.TwitchThrow.Clone(),
                    TwitchSharpness = l.TwitchSharpness,
                    LeewardScalar = l.LeewardScalar,
                };
            }
            return config;
        }

        /// <summary>The wind asset's configuration of a SpeedTree 7 file's wind at the import's
        /// <paramref name="scale"/> (Unity 6000.0.71f1: unlike SpeedTree 8, the branch wind anchor is
        /// scaled by <paramref name="scale"/>, <c>RollingBranchLightingAdjust</c> is divided by
        /// <paramref name="scale"/>, and the leaf roll and rolling noise parameters come from the
        /// file).</summary>
        internal static SpeedTreeWindConfig8 From(SpeedTree7File.Wind wind, float scale)
        {
            var config = new SpeedTreeWindConfig8
            {
                StrengthResponse = wind.StrengthResponse,
                DirectionResponse = wind.DirectionResponse,
                AnchorOffset = wind.AnchorOffset,
                AnchorDistanceScale = wind.AnchorDistanceScale,
                GustFrequency = wind.GustFrequency,
                GustStrengthMin = wind.GustStrengthMin,
                GustStrengthMax = wind.GustStrengthMax,
                GustDurationMin = wind.GustDurationMin,
                GustDurationMax = wind.GustDurationMax,
                GustRiseScalar = wind.GustRiseScalar,
                GustFallScalar = wind.GustFallScalar,
                Oscillation = new float[wind.Oscillation.Length][],
                GlobalHeight = wind.GlobalHeight * scale,
                GlobalHeightExponent = wind.GlobalHeightExponent,
                GlobalDistance = Scaled(wind.GlobalDistance, scale),
                GlobalDirectionAdherence = (float[])wind.GlobalDirectionAdherence.Clone(),
                BranchLevels = new SpeedTreeWindConfig8.Branch[wind.BranchLevels.Length],
                LeafGroups = new SpeedTreeWindConfig8.Leaf[wind.LeafGroups.Length],
                FrondRippleDistance = Scaled(wind.FrondRippleDistance, scale),
                FrondRippleTile = wind.FrondRippleTile,
                FrondRippleLightingScalar = wind.FrondRippleLightingScalar,
                RollingNoiseSize = wind.RollingNoiseSize,
                RollingNoiseTwist = wind.RollingNoiseTwist,
                RollingNoiseTurbulence = wind.RollingNoiseTurbulence,
                RollingNoisePeriod = wind.RollingNoisePeriod,
                RollingNoiseSpeed = wind.RollingNoiseSpeed,
                RollingBranchFieldMin = wind.RollingBranchFieldMin,
                RollingBranchLightingAdjust = scale != 0f ? wind.RollingBranchLightingAdjust / scale : wind.RollingBranchLightingAdjust,
                RollingBranchVerticalOffset = wind.RollingBranchVerticalOffset,
                RollingLeafRippleMin = wind.RollingLeafRippleMin,
                RollingLeafTumbleMin = wind.RollingLeafTumbleMin,
                BranchWindAnchor = new Vector3(wind.BranchWindAnchor.X * scale, wind.BranchWindAnchor.Y * scale, wind.BranchWindAnchor.Z * scale),
                MaxBranchLevel1Length = wind.MaxBranchLevel1Length * scale,
                Options = (bool[])wind.Options.Clone(),
            };
            for (int i = 0; i < config.Oscillation.Length; i++) config.Oscillation[i] = (float[])wind.Oscillation[i].Clone();
            for (int i = 0; i < config.BranchLevels.Length; i++)
            {
                var b = wind.BranchLevels[i];
                config.BranchLevels[i] = new SpeedTreeWindConfig8.Branch
                {
                    Distance = Scaled(b.Distance, scale),
                    DirectionAdherence = (float[])b.DirectionAdherence.Clone(),
                    Whip = (float[])b.Whip.Clone(),
                    Turbulence = b.Turbulence,
                    Twitch = b.Twitch,
                    TwitchFreqScale = b.TwitchFreqScale,
                };
            }
            for (int i = 0; i < config.LeafGroups.Length; i++)
            {
                var l = wind.LeafGroups[i];
                config.LeafGroups[i] = new SpeedTreeWindConfig8.Leaf
                {
                    RippleDistance = Scaled(l.RippleDistance, scale),
                    TumbleFlip = (float[])l.TumbleFlip.Clone(),
                    TumbleTwist = (float[])l.TumbleTwist.Clone(),
                    TumbleDirectionAdherence = (float[])l.TumbleDirectionAdherence.Clone(),
                    TwitchThrow = (float[])l.TwitchThrow.Clone(),
                    TwitchSharpness = l.TwitchSharpness,
                    RollMaxScale = l.RollMaxScale,
                    RollMinScale = l.RollMinScale,
                    RollSpeed = l.RollSpeed,
                    RollSeparation = l.RollSeparation,
                    LeewardScalar = l.LeewardScalar,
                };
            }
            return config;
        }

        static float[] Scaled(float[] curve, float scale)
        {
            var scaled = new float[curve.Length];
            for (int i = 0; i < scaled.Length; i++) scaled[i] = curve[i] * scale;
            return scaled;
        }
    }
}
