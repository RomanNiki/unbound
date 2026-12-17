using System;
using System.Collections.Generic;
using UnityEngine.Rendering;

namespace UnityEngine
{
    public sealed partial class QualitySettings
    {
        public static bool enableLODCrossFade { get; set; } = true;
    }

    public partial class Graphics
    {
        /// <summary>Player Settings' "Preserve framebuffer alpha" (off by default).</summary>
        public static bool preserveFramebufferAlpha => Unbound.Runtime.EditorHooks.Current.GetProjectSettingsInt("preserveFramebufferAlpha", 0) != 0;
    }

    /// <summary>The frame debugger: Unbound has none.</summary>
    public static partial class FrameDebugger
    {
        [Unbound.EditorFaithful("the frame debugger is only on while its window captures a frame, never in a game's Play mode run")]
        public static bool enabled => false;
        internal static bool IsLocalEnabled() => false;
        internal static bool IsRemoteEnabled() => false;
    }
}

namespace UnityEngine.Rendering
{
    public sealed partial class GraphicsSettings
    {
        /// <summary>The target's and its graphics tier's defines (what shaders compile with); the
        /// Linux Editor's OpenGLCore set until the session says.</summary>
        static HashSet<BuiltinShaderDefine> s_PlatformDefines = new()
        {
            BuiltinShaderDefine.SHADER_API_DESKTOP,
            BuiltinShaderDefine.UNITY_PBS_USE_BRDF1,
            BuiltinShaderDefine.UNITY_SPECCUBE_BOX_PROJECTION,
            BuiltinShaderDefine.UNITY_SPECCUBE_BLENDING,
            BuiltinShaderDefine.UNITY_ENABLE_DETAIL_NORMALMAP,
            BuiltinShaderDefine.UNITY_USE_DITHER_MASK_FOR_ALPHABLENDED_SHADOWS,
            BuiltinShaderDefine.UNITY_LIGHT_PROBE_PROXY_VOLUME,
            BuiltinShaderDefine.UNITY_LIGHTMAP_FULL_HDR,
        };

        internal static void SetPlatformShaderDefines(IEnumerable<string> names)
        {
            s_PlatformDefines = new HashSet<BuiltinShaderDefine>();
            foreach (var name in names)
                if (Enum.TryParse(name, out BuiltinShaderDefine define)) s_PlatformDefines.Add(define);
        }

        /// <summary>The built-in shader defines (measured; the color space one follows the project,
        /// the platform's ones the target, its tier settings and its lightmap encoding). The
        /// graphics tier defines are never answered, though programs compile with the highest
        /// tier's (matches the Unity 6000.0.71f1 Editor, tests/projects/lightmapencoding and
        /// tests/projects/urp CapsProbe).</summary>
        public static bool HasShaderDefine(BuiltinShaderDefine defineHash) => defineHash switch
        {
            BuiltinShaderDefine.UNITY_ENABLE_REFLECTION_BUFFERS => true,
            BuiltinShaderDefine.UNITY_COLORSPACE_GAMMA => QualitySettings.activeColorSpace == ColorSpace.Gamma,
            BuiltinShaderDefine.UNITY_HARDWARE_TIER1 or BuiltinShaderDefine.UNITY_HARDWARE_TIER2 or BuiltinShaderDefine.UNITY_HARDWARE_TIER3 => false,
            // Depth reads in a render pass, except where Metal's framebuffer fetch fallback is
            // compiled (the macOS Editor; tests/projects/urp CapsProbe).
            BuiltinShaderDefine.UNITY_PLATFORM_SUPPORTS_DEPTH_FETCH => !s_PlatformDefines.Contains(BuiltinShaderDefine.UNITY_NEEDS_RENDERPASS_FBFETCH_FALLBACK),
            _ => s_PlatformDefines.Contains(defineHash),
        };

        static readonly bool[] s_TierUseHDR = { true, true, true };

        /// <summary>Whether the active graphics tier enables HDR rendering for Built-in RP cameras
        /// (<c>TierSettings.hdr</c>; Unity 6000.0 defaults to <c>true</c> on Desktop 3D Tier1..Tier3
        /// and <c>false</c> on Android/iOS tiers unless overridden in <c>GraphicsSettings.asset</c>).</summary>
        internal static bool ActiveTierUseHDR
        {
            get
            {
                int idx = Math.Clamp((int)Graphics.activeTier, 0, 2);
                return s_TierUseHDR[idx];
            }
        }

        internal static void SetActivePlatformTierHDR(bool tier1, bool tier2, bool tier3)
        {
            s_TierUseHDR[0] = tier1;
            s_TierUseHDR[1] = tier2;
            s_TierUseHDR[2] = tier3;
        }

        public static bool HasShaderDefine(GraphicsTier tier, BuiltinShaderDefine defineHash) => HasShaderDefine(defineHash);
    }

    public partial class CommandBuffer
    {
        // Profiler samples: nothing a game observes (no profiler is attached) but their size
        // (measured: tests/projects/runtimeapis size.*_sample_sampler).
        public void BeginSample(Profiling.CustomSampler sampler) => Grow(16);
        public void EndSample(Profiling.CustomSampler sampler) => Grow(16);
    }
}
