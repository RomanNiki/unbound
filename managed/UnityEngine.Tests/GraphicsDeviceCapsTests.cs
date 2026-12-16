using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Xunit;
using Xunit.Abstractions;

namespace Unbound.Tests
{
    /// <summary>SystemInfo's device answers on each graphics device against the Unity 6000.0.71f1
    /// Editor's (tests/projects/urp CapsProbe: OpenGL Core and Vulkan on the Linux Editor, Metal on
    /// the macOS Editor): the records CapsProbe.Record writes for SystemInfo, default formats,
    /// render texture descriptors, format support and BatchRendererGroup, made the same way here.
    /// The scene-dependent records (ambient, lights, spherical harmonics) and the built-in shader
    /// defines (the host passes the target's) are tested elsewhere. Tests do not run in parallel,
    /// so selecting a device for one is safe; it is put back after.</summary>
    public class GraphicsDeviceCapsTests
    {
        readonly ITestOutputHelper m_Output;
        public GraphicsDeviceCapsTests(ITestOutputHelper output) => m_Output = output;

        static string Reference(string name, [CallerFilePath] string here = "") =>
            Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here), "..", "..", "tests", "projects", "urp", "Reference", name));

        static Dictionary<string, string> Read(string path)
        {
            var values = new Dictionary<string, string>();
            foreach (var line in File.ReadLines(path))
            {
                using var row = JsonDocument.Parse(line);
                values[row.RootElement.GetProperty("key").GetString()] = row.RootElement.GetProperty("value").GetString();
            }
            return values;
        }

        /// <summary>What CapsProbe.Record writes before its built-in shader defines, as Unbound
        /// answers it.</summary>
        static Dictionary<string, string> Record()
        {
            var r = new Dictionary<string, string>();
            void Line(string key, object value) => r[key] = Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) switch
            {
                "True" => "True",
                "False" => "False",
                var text => text,
            };
            Line("graphicsDeviceType", SystemInfo.graphicsDeviceType);
            Line("usesReversedZBuffer", SystemInfo.usesReversedZBuffer);
            Line("graphicsUVStartsAtTop", SystemInfo.graphicsUVStartsAtTop);
            Line("supportsComputeShaders", SystemInfo.supportsComputeShaders);
            Line("usesLoadStoreActions", SystemInfo.usesLoadStoreActions);
            Line("supportsMultisampleResolveDepth", SystemInfo.supportsMultisampleResolveDepth);
            Line("supportsMultisampleResolveStencil", SystemInfo.supportsMultisampleResolveStencil);
            Line("supportsStoreAndResolveAction", SystemInfo.supportsStoreAndResolveAction);
            Line("supportsMultisampleAutoResolve", SystemInfo.supportsMultisampleAutoResolve);
            Line("supportsMultisampledBackBuffer", SystemInfo.supportsMultisampledBackBuffer);
            Line("hdrDisplaySupportFlags", SystemInfo.hdrDisplaySupportFlags);
            Line("supportsDepthFetchInRenderPass", SystemInfo.supportsDepthFetchInRenderPass);
            Line("supportsRenderTargetArrayIndexFromVertexShader", SystemInfo.supportsRenderTargetArrayIndexFromVertexShader);
            Line("supportsSetConstantBuffer", SystemInfo.supportsSetConstantBuffer);
            Line("constantBufferOffsetAlignment", SystemInfo.constantBufferOffsetAlignment);
            Line("maxConstantBufferSize", SystemInfo.maxConstantBufferSize);
            Line("supportedRandomWriteTargetCount", SystemInfo.supportedRandomWriteTargetCount);
            Line("supportsGraphicsFence", SystemInfo.supportsGraphicsFence);
            Line("supportsAsyncCompute", SystemInfo.supportsAsyncCompute);
            Line("supportsGeometryShaders", SystemInfo.supportsGeometryShaders);
            Line("supportsTessellationShaders", SystemInfo.supportsTessellationShaders);
            Line("supportsConservativeRaster", SystemInfo.supportsConservativeRaster);
            Line("supportsMultiview", SystemInfo.supportsMultiview);
            Line("supportsIndirectArgumentsBuffer", SystemInfo.supportsIndirectArgumentsBuffer);
            Line("supportsMultisampled2DArrayTextures", SystemInfo.supportsMultisampled2DArrayTextures);
            Line("maxTexture3DSize", SystemInfo.maxTexture3DSize);
            Line("maxTextureArraySlices", SystemInfo.maxTextureArraySlices);
            Line("maxComputeWorkGroupSize", SystemInfo.maxComputeWorkGroupSize);
            Line("computeSubGroupSize", SystemInfo.computeSubGroupSize);
            Line("renderingThreadingMode", SystemInfo.renderingThreadingMode);
            Line("hasMipMaxLevel", SystemInfo.hasMipMaxLevel);
            Line("supportsAnisotropicFilter", SystemInfo.supportsAnisotropicFilter);
            Line("maxAnisotropyLevel", SystemInfo.maxAnisotropyLevel);
            foreach (DefaultFormat f in Enum.GetValues(typeof(DefaultFormat)))
                Line("GetGraphicsFormat." + f, SystemInfo.GetGraphicsFormat(f));
            foreach (RenderTextureFormat f in new[] { RenderTextureFormat.Default, RenderTextureFormat.DefaultHDR, RenderTextureFormat.ARGB32, RenderTextureFormat.Depth, RenderTextureFormat.Shadowmap })
            {
                var d = new RenderTextureDescriptor(64, 64, f, 24);
                Line("RenderTextureDescriptor.graphicsFormat." + f, d.graphicsFormat);
                Line("RenderTextureDescriptor.depthStencilFormat." + f, d.depthStencilFormat);
                d.msaaSamples = 8;
                Line("GetRenderTextureSupportedMSAASampleCount.8." + f, SystemInfo.GetRenderTextureSupportedMSAASampleCount(d));
            }
            var allUsages = (GraphicsFormatUsage[])Enum.GetValues(typeof(GraphicsFormatUsage));
            foreach (GraphicsFormat f in Enum.GetValues(typeof(GraphicsFormat)))
            {
                if (f == GraphicsFormat.None) continue;
                long mask = 0;
                foreach (var u in allUsages)
                    if (u != GraphicsFormatUsage.None && SystemInfo.IsFormatSupported(f, u)) mask |= (long)u;
                Line("usages." + (int)f, mask);
                Line("compatible.render." + (int)f, (int)SystemInfo.GetCompatibleFormat(f, GraphicsFormatUsage.Render));
                Line("compatible.sample." + (int)f, (int)SystemInfo.GetCompatibleFormat(f, GraphicsFormatUsage.Sample));
                Line("compatible.blend." + (int)f, (int)SystemInfo.GetCompatibleFormat(f, GraphicsFormatUsage.Blend));
                Line("compatible.loadstore." + (int)f, (int)SystemInfo.GetCompatibleFormat(f, GraphicsFormatUsage.LoadStore));
            }
            foreach (RenderTextureFormat f in Enum.GetValues(typeof(RenderTextureFormat)))
            {
                try { Line("SupportsRenderTextureFormat." + f, SystemInfo.SupportsRenderTextureFormat(f)); } catch (Exception) { }
                try { Line("SupportsRandomWriteOnRenderTextureFormat." + f, SystemInfo.SupportsRandomWriteOnRenderTextureFormat(f)); } catch (Exception) { }
            }
            Line("BatchRendererGroup.BufferTarget", BatchRendererGroup.BufferTarget);
            Line("BatchRendererGroup.GetConstantBufferMaxWindowSize", BatchRendererGroup.GetConstantBufferMaxWindowSize());
            Line("BatchRendererGroup.GetConstantBufferOffsetAlignment", BatchRendererGroup.GetConstantBufferOffsetAlignment());
            return r;
        }

        /// <summary>The records of `reference` Unbound answers differently on `device`, as
        /// "key: Editor -> Unbound".</summary>
        List<string> Differences(string device, string reference, ColorSpace space)
        {
            var editor = Read(Reference(reference));
            var previous = GraphicsDeviceProfile.Current;
            var previousSpace = QualitySettings.activeColorSpace;
            Dictionary<string, string> ours;
            try
            {
                GraphicsDeviceProfile.Select(device);
                QualitySettings.s_ColorSpace = space;
                ours = Record();
            }
            finally
            {
                GraphicsDeviceProfile.Select(previous.Type.ToString());
                QualitySettings.s_ColorSpace = previousSpace;
            }
            var differences = new List<string>();
            foreach (var (key, value) in ours)
                if (!editor.TryGetValue(key, out var expected)) differences.Add($"{key}: (not recorded) -> {value}");
                else if (expected != value) differences.Add($"{key}: {expected} -> {value}");
            foreach (var d in differences) m_Output.WriteLine(d);
            differences.Sort(StringComparer.Ordinal);
            return differences;
        }

        static List<string> Sorted(List<string> values)
        {
            values.Sort(StringComparer.Ordinal);
            return values;
        }

        /// <summary>What Unbound's renderer does not do, on every device: it answers false where
        /// the Editors answer true (SystemInfo warns of each).</summary>
        static readonly string[] s_NotDrawn =
        {
            "supportsRenderTargetArrayIndexFromVertexShader: True -> False",
            "supportsMultisampled2DArrayTextures: True -> False",
        };

        /// <summary>What Unbound's Metal renderer does not do while the macOS Editor answers true.</summary>
        static readonly string[] s_MetalNotDrawn =
        {
            "supportsTessellationShaders: True -> False",
        };

        static List<string> LinuxSystemInfoResiduals(string device)
        {
            var expected = new List<string>(s_NotDrawn);
            if (device == "Vulkan")
                expected.AddRange(new[]
                {
                    // Not done by Unbound's renderer (no foveation, no GPU recorder).
                    "foveatedRenderingCaps: FoveationImage -> None",
                    "supportsGpuRecorder: True -> False",
                });
            return expected;
        }

        [Fact]
        public void LinuxDevicesAnswerAsTheLinuxEditor()
        {
            var expected = new List<string>(s_NotDrawn);
            Assert.Equal(Sorted(expected), Differences("OpenGLCore", "caps-6000.0.71f1.jsonl", ColorSpace.Gamma));
            // BGRA8 storage is a device feature the renderer does not request.
            expected.Add("SupportsRandomWriteOnRenderTextureFormat.BGRA32: True -> False");
            Assert.Equal(Sorted(expected), Differences("Vulkan", "unity-6000.0.71f1/caps-vulkan.jsonl", ColorSpace.Gamma));
        }

        /// <summary>Every SystemInfo property a device's Editor recorded (`device-*.jsonl`: the ones
        /// the machine decides are not recorded) against Unbound's answers on that device, as the
        /// differences "name: Editor -> Unbound". The GPU's own strings and ids are read from the
        /// device and the OS family is the host's, so they are compared on the device's own OS
        /// only.</summary>
        List<string> SystemInfoDifferences(string device, string reference, bool hostOs)
        {
            var editor = Read(Reference(reference));
            var identity = new[] { "graphicsDeviceVendor", "graphicsDeviceVersion", "graphicsDeviceVendorID", "graphicsDeviceID", "operatingSystemFamily" };
            var previous = GraphicsDeviceProfile.Current;
            var differences = new List<string>();
            try
            {
                GraphicsDeviceProfile.Select(device);
                foreach (var (key, recorded) in editor)
                {
                    if (!key.StartsWith("SystemInfo.", StringComparison.Ordinal)) continue;
                    var name = key.Substring("SystemInfo.".Length);
                    if (!hostOs && Array.IndexOf(identity, name) >= 0) continue;
                    var property = typeof(SystemInfo).GetProperty(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
                    string value;
                    try { value = Convert.ToString(property.GetValue(null), System.Globalization.CultureInfo.InvariantCulture); }
                    catch (Exception e) { value = "throws " + (e.InnerException ?? e).GetType().Name; }
                    if (value != recorded) differences.Add($"{name}: {recorded} -> {value}");
                }
            }
            finally
            {
                GraphicsDeviceProfile.Select(previous.Type.ToString());
            }
            foreach (var d in differences) m_Output.WriteLine($"{device}: {d}");
            return Sorted(differences);
        }

        [Fact]
        public void MetalSystemInfoAsTheMacEditor()
        {
            var expected = new List<string>
            {
                // Not done by Unbound's renderer (no foveation or HDR output).
                "foveatedRenderingCaps: NonUniformRaster -> None",
                "hdrDisplaySupportFlags: Supported, RuntimeSwitchable, AutomaticTonemapping -> None",
            };
            expected.AddRange(s_NotDrawn);
            expected.AddRange(s_MetalNotDrawn);
            Assert.Equal(Sorted(expected), SystemInfoDifferences("Metal", "unity-6000.0.71f1/device-metal.jsonl", OperatingSystem.IsMacOS()));
        }

        /// <summary>The Linux Editor's OpenGL Core and Vulkan devices (`device-opengl.jsonl`,
        /// `device-vulkan.jsonl`, NVIDIA RTX 4060): what differs is what Unbound's renderer does not
        /// do, and Vulkan's dynamic resolution, whose scaling is unmeasured (a stub).</summary>
        [Fact]
        public void LinuxSystemInfoAsTheLinuxEditor()
        {
            var expected = LinuxSystemInfoResiduals("OpenGLCore");
            Assert.Equal(Sorted(expected), SystemInfoDifferences("OpenGLCore", "unity-6000.0.71f1/device-opengl.jsonl", OperatingSystem.IsLinux()));
            expected = LinuxSystemInfoResiduals("Vulkan");
            Assert.Equal(Sorted(expected), SystemInfoDifferences("Vulkan", "unity-6000.0.71f1/device-vulkan.jsonl", OperatingSystem.IsLinux()));
        }

        /// <summary>maxGraphicsBufferSize on Metal is the device's maxBufferLength (the macOS
        /// Editor on an Apple M2 Pro with 16 GB answers 9534832640, that device's maxBufferLength;
        /// the value is the machine's, so it is not in the reference); on the Linux devices it is
        /// unmeasured and stays a stub (0), as Vulkan's dynamic resolution does. The members the
        /// Linux devices' references now hold answer their values without a stub.</summary>
        [Fact]
        public void MetalBufferLimitAndUnmeasuredDevices()
        {
            var previous = GraphicsDeviceProfile.Current;
            try
            {
                if (OperatingSystem.IsMacOS())
                {
                    GraphicsDeviceProfile.Select("Metal");
                    var gpu = GraphicsDeviceProfile.Metal.Identity;
                    Assert.NotNull(gpu);
                    Assert.True(gpu.MaxBufferBytes > 0);
                    Assert.Equal(gpu.MaxBufferBytes, SystemInfo.maxGraphicsBufferSize);
                }
                GraphicsDeviceProfile.Select("OpenGLCore");
                Assert.Equal(new[] { 16, 16, 16 }, new[] { SystemInfo.maxComputeBufferInputsVertex, SystemInfo.maxComputeBufferInputsGeometry, SystemInfo.maxComputeBufferInputsCompute });
                Assert.Equal(int.MaxValue, SystemInfo.maxTiledPixelStorageSize);
                Assert.Equal(16, SystemInfo.GetTiledRenderTargetStorageSize(GraphicsFormat.R8G8B8A8_UNorm, 4));
                Assert.False(SystemInfo.supportsDynamicResolution);
                Assert.False(SystemInfo.supportsCompressed3DTextures);
                Assert.Equal(2L << 30, SystemInfo.maxGraphicsBufferSize);
                GraphicsDeviceProfile.Select("Vulkan");
                // Control: the compute stage's limit differs from the graphics stages'.
                Assert.Equal(new[] { 1048576, 1048576, 32 }, new[] { SystemInfo.maxComputeBufferInputsVertex, SystemInfo.maxComputeBufferInputsGeometry, SystemInfo.maxComputeBufferInputsCompute });
                Assert.Equal(32, SystemInfo.maxTiledPixelStorageSize);
                Assert.Equal(16, SystemInfo.GetTiledRenderTargetStorageSize(GraphicsFormat.R8G8B8A8_UNorm, 4));
                Assert.True(SystemInfo.supportsCompressed3DTextures);
                Assert.True(SystemInfo.supportsParallelPSOCreation);
                Assert.True(SystemInfo.supportsDynamicResolution);
                Assert.Equal(2L << 30, SystemInfo.maxGraphicsBufferSize);
                Assert.Equal(32768, SystemInfo.maxTextureSize);
                GraphicsDeviceProfile.Select("Metal");
                Assert.Equal(16384, SystemInfo.maxTextureSize);
                Assert.Equal(31, SystemInfo.maxComputeBufferInputsCompute);
            }
            finally
            {
                GraphicsDeviceProfile.Select(previous.Type.ToString());
            }
        }

        /// <summary>GL.GetGPUProjectionMatrix on Metal, to the bit (`device-metal.jsonl`: the
        /// same matrices as the Vulkan Editor's).</summary>
        [Fact]
        public void MetalGpuProjectionAsTheMacEditor()
        {
            var editor = Read(Reference("unity-6000.0.71f1/device-metal.jsonl"));
            var projections = new (string, Matrix4x4)[]
            {
                ("perspective", Matrix4x4.Perspective(60f, 16f / 9f, 0.3f, 1000f)),
                ("ortho", Matrix4x4.Ortho(-5f, 5f, -3f, 3f, 1f, 11f)),
            };
            foreach (var (name, projection) in projections)
                foreach (var texture in new[] { false, true })
                {
                    var m = GraphicsDeviceProfile.Metal.GpuProjection(projection, texture);
                    // The Editor writes Mono's 9 significant digits: the same floats when parsed.
                    // The rows the device changes (y and depth) are compared; the others are
                    // Matrix4x4.Perspective's own.
                    var recorded = Array.ConvertAll(editor[$"GL.GetGPUProjectionMatrix.{name}.{texture}"].Split(' '),
                        v => float.Parse(v, System.Globalization.CultureInfo.InvariantCulture));
                    for (int column = 0; column < 4; column++)
                        for (int row = 1; row <= 2; row++)
                            Assert.Equal(recorded[column * 4 + row], m[row, column]);
                }
        }

        /// <summary>The framebuffer fetch defines on Metal with the defines the host passes
        /// (unbound_project's shader_defines): depth fetch is answered where the fallback is not
        /// compiled. The macOS Editor with the standalone target (`caps-metal.jsonl`), with a
        /// list of OpenGL Core and Vulkan (`caps-metal-list.jsonl`) and with Android active
        /// (`caps-metal-android.jsonl`, whose other mobile defines are tested elsewhere).</summary>
        [Fact]
        public void MetalFetchDefinesAsTheMacEditor()
        {
            var desktop = new[] { "SHADER_API_DESKTOP", "UNITY_PBS_USE_BRDF1", "UNITY_SPECCUBE_BOX_PROJECTION", "UNITY_SPECCUBE_BLENDING",
                "UNITY_ENABLE_DETAIL_NORMALMAP", "UNITY_USE_DITHER_MASK_FOR_ALPHABLENDED_SHADOWS", "UNITY_HARDWARE_TIER3" };
            var mobile = new[] { "SHADER_API_MOBILE", "UNITY_NO_DXT5nm", "UNITY_PBS_USE_BRDF2", "UNITY_NO_SCREENSPACE_SHADOWS", "UNITY_HARDWARE_TIER3" };
            var cases = new (string, string[])[]
            {
                ("caps-metal.jsonl", desktop.Concat(new[] { "UNITY_FRAMEBUFFER_FETCH_AVAILABLE", "UNITY_NEEDS_RENDERPASS_FBFETCH_FALLBACK" }).ToArray()),
                ("caps-metal-list.jsonl", desktop.Concat(new[] { "UNITY_FRAMEBUFFER_FETCH_AVAILABLE" }).ToArray()),
                ("caps-metal-android.jsonl", mobile.Concat(new[] { "UNITY_FRAMEBUFFER_FETCH_AVAILABLE" }).ToArray()),
            };
            var fetch = new[] { BuiltinShaderDefine.UNITY_FRAMEBUFFER_FETCH_AVAILABLE, BuiltinShaderDefine.UNITY_NEEDS_RENDERPASS_FBFETCH_FALLBACK,
                BuiltinShaderDefine.UNITY_PLATFORM_SUPPORTS_DEPTH_FETCH };
            try
            {
                foreach (var (reference, defines) in cases)
                {
                    var editor = Read(Reference("unity-6000.0.71f1/" + reference));
                    GraphicsSettings.SetPlatformShaderDefines(defines);
                    foreach (var define in fetch)
                        Assert.Equal(editor["HasShaderDefine." + define], GraphicsSettings.HasShaderDefine(define) ? "True" : "False");
                }
            }
            finally
            {
                GraphicsSettings.SetPlatformShaderDefines(desktop.Append("UNITY_LIGHT_PROBE_PROXY_VOLUME").Append("UNITY_LIGHTMAP_FULL_HDR").Where(d => d != "UNITY_HARDWARE_TIER3"));
            }
        }

        [Fact]
        public void MetalAnswersAsTheMacEditor()
        {
            // The macOS Editor's HDR display support is the display's (an HDR one here); Unbound
            // presents no HDR output.
            var expected = new List<string> { "hdrDisplaySupportFlags: Supported, RuntimeSwitchable, AutomaticTonemapping -> None" };
            expected.AddRange(s_NotDrawn);
            expected.AddRange(s_MetalNotDrawn);
            Assert.Equal(Sorted(expected), Differences("Metal", "unity-6000.0.71f1/caps-metal.jsonl", ColorSpace.Gamma));
            Assert.Equal(Sorted(expected), Differences("Metal", "unity-6000.0.71f1/caps-metal-linear.jsonl", ColorSpace.Linear));
        }

        [Fact]
        public void ObsoleteRenderTextureAndStencilCapabilitiesAnswerWithoutStubs()
        {
#pragma warning disable CS0618
            static int Hits(string member) => Unbound.Runtime.Stubs.HitReport()
                .Where(h => h.Key == member)
                .Select(h => h.Value)
                .FirstOrDefault();

            int beforeRt = Hits("UnityEngine.SystemInfo.supportsRenderTextures");
            int beforeStencil = Hits("UnityEngine.SystemInfo.supportsStencil");

            Assert.True(SystemInfo.supportsRenderTextures);
            Assert.Equal(1, SystemInfo.supportsStencil);

            using (UnityEngine.Tests.TestRelease.Pin(UnityEngine.Tests.TestRelease.Unmeasured))
            {
                Assert.True(SystemInfo.supportsRenderTextures);
                Assert.Equal(1, SystemInfo.supportsStencil);
            }

            Assert.Equal(beforeRt, Hits("UnityEngine.SystemInfo.supportsRenderTextures"));
            Assert.Equal(beforeStencil, Hits("UnityEngine.SystemInfo.supportsStencil"));

            var rtProp = typeof(SystemInfo).GetProperty(nameof(SystemInfo.supportsRenderTextures));
            var stencilProp = typeof(SystemInfo).GetProperty(nameof(SystemInfo.supportsStencil));
            Assert.NotNull(rtProp);
            Assert.NotNull(stencilProp);
            Assert.Null(Attribute.GetCustomAttribute(rtProp.GetMethod!, typeof(Unbound.StubAttribute)));
            Assert.Null(Attribute.GetCustomAttribute(stencilProp.GetMethod!, typeof(Unbound.StubAttribute)));

            var rtObs = (ObsoleteAttribute)Attribute.GetCustomAttribute(rtProp, typeof(ObsoleteAttribute));
            var stencilObs = (ObsoleteAttribute)Attribute.GetCustomAttribute(stencilProp, typeof(ObsoleteAttribute));
            Assert.Equal("supportsRenderTextures always returns true, no need to call it", rtObs?.Message);
            Assert.False(rtObs?.IsError ?? true);
            Assert.Equal("supportsStencil always returns true, no need to call it", stencilObs?.Message);
            Assert.False(stencilObs?.IsError ?? true);
#pragma warning restore CS0618
        }

        [Fact]
        public void LiveGpuShaderCapsClampMsaaSampleCountsAndMultisampledSupport()
        {
            var prev = Native.GpuShaderCapsOverride;
            try
            {
                // Ready bit set + msaa_mask = 1 (no MSAA > 1): clamp all requests to 1 and report 0.
                Native.GpuShaderCapsOverride = 0x80000000u | (4u << 16) | (1u << 20);
                Assert.Equal(0, SystemInfo.supportsMultisampledTextures);
                Assert.Equal(1, SystemInfo.GetRenderTextureSupportedMSAASampleCount(new RenderTextureDescriptor(64, 64) { msaaSamples = 4 }));
                Assert.Equal(1, SystemInfo.GetRenderTextureSupportedMSAASampleCount(new RenderTextureDescriptor(64, 64) { msaaSamples = 8 }));

                // Ready bit set + msaa_mask = 1 | 4 (e.g. Metal / 4x-only): 2 -> 1, 4 -> 4, 8 -> 4.
                Native.GpuShaderCapsOverride = 0x80000000u | (8u << 16) | ((1u | 4u) << 20);
                Assert.Equal(1, SystemInfo.supportsMultisampledTextures);
                Assert.Equal(1, SystemInfo.GetRenderTextureSupportedMSAASampleCount(new RenderTextureDescriptor(64, 64) { msaaSamples = 2 }));
                Assert.Equal(4, SystemInfo.GetRenderTextureSupportedMSAASampleCount(new RenderTextureDescriptor(64, 64) { msaaSamples = 4 }));
                Assert.Equal(4, SystemInfo.GetRenderTextureSupportedMSAASampleCount(new RenderTextureDescriptor(64, 64) { msaaSamples = 8 }));
            }
            finally
            {
                Native.GpuShaderCapsOverride = prev;
            }
        }
    }
}
