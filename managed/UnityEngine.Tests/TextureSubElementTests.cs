using System;
using Unbound.Runtime;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Xunit;

namespace UnityEngine.Tests
{
    public class TextureSubElementTests
    {
        static RenderTexture MakeRt(GraphicsFormat color, GraphicsFormat depth, int msaa = 1, bool bindMs = false)
        {
            var desc = new RenderTextureDescriptor(8, 8, color, depth)
            {
                msaaSamples = msaa,
                bindMS = bindMs,
            };
            return new RenderTexture(desc);
        }

        [Fact]
        public void TextureElementsEncodesDepthAndStencilBitsWhenSupportedByDevice()
        {
            var prev = GraphicsDeviceProfile.Current;
            var colorDepthStencil = MakeRt(GraphicsFormat.R8G8B8A8_UNorm, GraphicsFormat.D24_UNorm_S8_UInt);
            var colorOnly = MakeRt(GraphicsFormat.R8G8B8A8_UNorm, GraphicsFormat.None);
            var depthOnly = MakeRt(GraphicsFormat.None, GraphicsFormat.D24_UNorm_S8_UInt);
            try
            {
                GraphicsDeviceProfile.Select("Vulkan");

                ulong baseHandle = TextureHandles.Of(colorDepthStencil);
                ulong depthHandle = TextureElements.MaterialHandle(colorDepthStencil, RenderTextureSubElement.Depth);
                Assert.Equal(baseHandle | TextureElements.DepthElement, depthHandle);

                // Stencil on Vulkan encodes StencilElement bit rather than collapsing to plain color handle.
                if (SystemInfo.IsFormatSupported(GraphicsFormat.D24_UNorm_S8_UInt, GraphicsFormatUsage.StencilSampling))
                {
                    ulong stencilHandle = TextureElements.MaterialHandle(colorDepthStencil, RenderTextureSubElement.Stencil);
                    Assert.Equal(baseHandle | TextureElements.StencilElement, stencilHandle);
                    Assert.NotEqual(baseHandle, stencilHandle);

                    ulong globalStencil = TextureElements.GlobalHandle(colorDepthStencil, RenderTextureSubElement.Stencil);
                    Assert.Equal(baseHandle | TextureElements.StencilElement, globalStencil);
                }

                // Controls: depth-only target's Depth is plain handle; color-only target's Depth is nothing (0 / Gray).
                Assert.Equal(TextureHandles.Of(depthOnly), TextureElements.MaterialHandle(depthOnly, RenderTextureSubElement.Depth));
                Assert.Equal(0UL, TextureElements.MaterialHandle(colorOnly, RenderTextureSubElement.Depth));
                Assert.Equal(TextureHandles.Of(TextureElements.Gray), TextureElements.GlobalHandle(colorOnly, RenderTextureSubElement.Depth));
                Assert.Equal(0UL, TextureElements.MaterialHandle(colorOnly, RenderTextureSubElement.Stencil));

                // Control on OpenGLCore where StencilSampling is unsupported: Stencil binds nothing (0 / Gray).
                GraphicsDeviceProfile.Select("OpenGLCore");
                Assert.False(SystemInfo.IsFormatSupported(GraphicsFormat.D24_UNorm_S8_UInt, GraphicsFormatUsage.StencilSampling));
                Assert.Equal(0UL, TextureElements.MaterialHandle(colorDepthStencil, RenderTextureSubElement.Stencil));
                Assert.Equal(TextureHandles.Of(TextureElements.Gray), TextureElements.GlobalHandle(colorDepthStencil, RenderTextureSubElement.Stencil));
            }
            finally
            {
                GraphicsDeviceProfile.Select(prev.Type.ToString());
                Object.DestroyImmediate(colorDepthStencil);
                Object.DestroyImmediate(colorOnly);
                Object.DestroyImmediate(depthOnly);
            }
        }

        [Fact]
        public void ComputeShaderSetTextureDepthAndStencilDoesNotEmitIgnoredStub()
        {
            var prev = GraphicsDeviceProfile.Current;
            var cs = ComputeShader.FromFile("Tests/SubElement.compute", "SubElement", "#pragma kernel CSMain\n");
            var rt = MakeRt(GraphicsFormat.R8G8B8A8_UNorm, GraphicsFormat.D24_UNorm_S8_UInt);
            var msRt = MakeRt(GraphicsFormat.R8G8B8A8_UNorm, GraphicsFormat.D24_UNorm_S8_UInt, msaa: 4, bindMs: true);
            var warnings = new System.Collections.Generic.List<string>();
            Application.LogCallback cb = (msg, _, type) =>
            {
                if (type == LogType.Warning) warnings.Add(msg);
            };
            try
            {
                GraphicsDeviceProfile.Select("Vulkan");
                Stubs.Forget("ComputeShader.SetTexture(RenderTextureSubElement.Depth)");
                Stubs.Forget("ComputeShader.SetTexture(RenderTextureSubElement.Stencil)");
                Application.logMessageReceived += cb;

                int k = cs.FindKernel("CSMain");
                cs.SetTexture(k, "_DepthTex", rt, 0, RenderTextureSubElement.Depth);
                cs.SetTexture(k, "_StencilTex", rt, 0, RenderTextureSubElement.Stencil);
                cs.SetTexture(k, "_MsDepthTex", msRt, 0, RenderTextureSubElement.Depth);
                cs.SetTexture(k, "_MsStencilTex", msRt, 0, RenderTextureSubElement.Stencil);

                Assert.DoesNotContain(warnings, w => w.Contains("ComputeShader.SetTexture", StringComparison.Ordinal));
            }
            finally
            {
                Application.logMessageReceived -= cb;
                GraphicsDeviceProfile.Select(prev.Type.ToString());
                Object.DestroyImmediate(cs);
                Object.DestroyImmediate(rt);
                Object.DestroyImmediate(msRt);
            }
        }
    }
}
