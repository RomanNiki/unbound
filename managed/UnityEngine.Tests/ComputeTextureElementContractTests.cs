using System;
using System.Linq;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Rendering;
using Xunit;
using Object = UnityEngine.Object;

namespace Unbound.Tests
{
    /// <summary>
    /// ComputeShader.SetTexture and CommandBuffer.SetComputeTextureParam with a
    /// RenderTextureSubElement (6000.0 Scripting API: the element indicates which data, Color, Depth
    /// or Stencil, is set from the render texture). Multisampled Depth bindings select depth on
    /// the measured rendering profile. Default and Color use the plain binding; unimplemented
    /// Depth and Stencil contexts are reported through Stubs.Ignored.
    ///
    /// What is asserted: the binding a dispatch would send, and that each Depth/Stencil binding is
    /// counted (Stubs.HitReport) with at most one logged warning per member for the process. The
    /// message text past the member key, and when Unity itself would report anything, are not
    /// asserted. The CommandBuffer report comes when the recorded command runs: that is Unbound's
    /// route (the identifier is resolved then), not a Unity timing claim.
    /// </summary>
    public class ComputeTextureElementContractTests
    {
        const string DepthMember = "ComputeShader.SetTexture(RenderTextureSubElement.Depth)";
        const string StencilMember = "ComputeShader.SetTexture(RenderTextureSubElement.Stencil)";

        static int Hits(string member) => Stubs.HitReport().FirstOrDefault(h => h.Key == member).Value;

        /// <summary>Forwards everything to the original handler, counting the warnings that carry a
        /// member key and every exception (a recorded command's failure is logged, not thrown).</summary>
        sealed class Capture : ILogHandler
        {
            readonly ILogHandler m_Inner;
            internal int DepthWarnings, StencilWarnings, Exceptions;
            internal Capture(ILogHandler inner) { m_Inner = inner; }

            public void LogFormat(LogType type, Object context, string format, params object[] args)
            {
                string message = args == null || args.Length == 0
                    ? format
                    : string.Format(System.Globalization.CultureInfo.InvariantCulture, format, args);
                if (type == LogType.Warning && message != null)
                {
                    if (message.Contains(DepthMember)) DepthWarnings++;
                    if (message.Contains(StencilMember)) StencilWarnings++;
                }
                m_Inner.LogFormat(type, context, format, args);
            }

            public void LogException(Exception exception, Object context)
            {
                Exceptions++;
                m_Inner.LogException(exception, context);
            }
        }

        /// <summary>Runs <paramref name="body"/> with the capture installed at the producer's logger;
        /// the logger's handler, enabled flag and filter are restored after.</summary>
        static Capture Captured(Action body)
        {
            var logger = Debug.unityLogger;
            var handler = logger.logHandler;
            bool enabled = logger.logEnabled;
            var filter = logger.filterLogType;
            var capture = new Capture(handler);
            logger.logHandler = capture;
            logger.logEnabled = true;
            logger.filterLogType = LogType.Log;
            try
            {
                body();
            }
            finally
            {
                logger.logHandler = handler;
                logger.logEnabled = enabled;
                logger.filterLogType = filter;
            }
            return capture;
        }

        static ComputeShader Shader(string name) =>
            ComputeShader.FromFile("Tests/" + name + ".compute", name, "#pragma kernel CSMain\n#pragma kernel CSOther\n");

        /// <summary>A target with colour and a depth/stencil buffer, so every element exists.</summary>
        static RenderTexture Target()
        {
            var rt = new RenderTexture(new RenderTextureDescriptor(8, 8, RenderTextureFormat.ARGB32, 24) { enableRandomWrite = true });
            rt.EnsureCreated();
            return rt;
        }

        /// <summary>What a dispatch of the kernel would bind (copied: the list is reused).</summary>
        static (string Name, byte Kind, ulong Handle, int Int)[] Bound(ComputeShader cs, int kernel) =>
            cs.Properties(kernel, null).Select(p => (p.Name, p.Kind, p.Handle, p.Int)).OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();

        [Theory]
        [InlineData(2)]
        [InlineData(4)]
        [InlineData(8)]
        public void MultisampledDepthBindingSelectsDepthAndCanBeReplacedByColor(int samples)
        {
            string version = ProjectInfo.UnityVersion;
            ProjectInfo.UnityVersion = "6000.0.71f1";
            var rt = new RenderTexture(8, 4, 24) { antiAliasing = samples, bindTextureMS = true };
            try
            {
                var cs = Shader("MultisampledElements");
                int id = UnityEngine.Shader.PropertyToID("_Samples");
                cs.SetTexture(0, id, rt, 0, RenderTextureSubElement.Depth);
                var depth = Assert.Single(Bound(cs, 0));
                Assert.Equal(GfxStream.TextureKind, depth.Kind);
                Assert.Equal(rt.EnsureCreated() | TextureElements.DepthElement, depth.Handle);
                cs.SetTexture(0, id, rt, 0, RenderTextureSubElement.Color);
                Assert.Equal(rt.EnsureCreated(), Assert.Single(Bound(cs, 0)).Handle);
                cs.SetTexture(1, id, rt, 0, RenderTextureSubElement.Depth);
                Assert.Equal(depth.Handle, Assert.Single(Bound(cs, 1)).Handle);
                Assert.Equal(rt.EnsureCreated(), Assert.Single(Bound(cs, 0)).Handle);
            }
            finally { Object.DestroyImmediate(rt); ProjectInfo.UnityVersion = version; }
        }

        // ------------------------------------------------------------------ ComputeShader.SetTexture

        public static TheoryData<RenderTextureSubElement> Supported => new() { RenderTextureSubElement.Default, RenderTextureSubElement.Color };

        /// <summary>Default and Color: the plain overload's binding (mip included), by id and by
        /// name, with no element report.</summary>
        [Theory]
        [MemberData(nameof(Supported))]
        public void DefaultAndColorBindAsThePlainOverloadWithoutAReport(RenderTextureSubElement element)
        {
            var rt = Target();
            try
            {
                var plain = Shader("ElementPlain");
                var withElement = Shader("ElementSupported");
                int kernel = plain.FindKernel("CSMain");
                int id = UnityEngine.Shader.PropertyToID("_ElementSupportedTex");
                plain.SetTexture(kernel, id, rt, 1);
                plain.SetTexture(kernel, "_ElementSupportedByName", rt, 0);
                int depthBefore = Hits(DepthMember), stencilBefore = Hits(StencilMember);
                var capture = Captured(() =>
                {
                    withElement.SetTexture(kernel, id, rt, 1, element);
                    withElement.SetTexture(kernel, "_ElementSupportedByName", rt, 0, element);
                });
                Assert.Equal(Bound(plain, kernel), Bound(withElement, kernel));
                Assert.Contains(Bound(withElement, kernel), p => p.Name == "_ElementSupportedTex" && p.Kind == GfxStream.ImageKind && p.Int == 1);
                Assert.Equal(depthBefore, Hits(DepthMember));
                Assert.Equal(stencilBefore, Hits(StencilMember));
                Assert.Equal(0, capture.DepthWarnings + capture.StencilWarnings);
            }
            finally
            {
                Object.DestroyImmediate(rt);
            }
        }

        /// <summary>Depth by id: binds the DepthElement handle without emitting a stub warning.</summary>
        [Fact]
        public void ADepthElementBindsDepthHandleWithoutStubWarning()
        {
            var rt = Target();
            try
            {
                var cs = Shader("DepthElement");
                int kernel = cs.FindKernel("CSMain");
                int id = UnityEngine.Shader.PropertyToID("_ElementDepthTex");
                int before = Hits(DepthMember), stencilBefore = Hits(StencilMember);
                var capture = Captured(() =>
                {
                    cs.SetTexture(kernel, id, rt, 0, RenderTextureSubElement.Depth);
                    cs.SetTexture(kernel, id, rt, 0, RenderTextureSubElement.Depth);
                });
                Assert.Equal(before, Hits(DepthMember));
                Assert.Equal(stencilBefore, Hits(StencilMember));
                Assert.Equal(0, capture.DepthWarnings);
                var bound = Assert.Single(Bound(cs, kernel));
                Assert.Equal(GfxStream.TextureKind, bound.Kind);
                Assert.Equal(rt.EnsureCreated() | TextureElements.DepthElement, bound.Handle);
            }
            finally
            {
                Object.DestroyImmediate(rt);
            }
        }

        /// <summary>Stencil by name: binds the StencilElement handle on stencil-sampling devices
        /// (or nothing / 0 on devices without stencil sampling) without emitting a stub warning.</summary>
        [Fact]
        public void AStencilElementByNameBindsStencilHandleWithoutStubWarning()
        {
            var prev = GraphicsDeviceProfile.Current;
            var rt = Target();
            try
            {
                GraphicsDeviceProfile.Select("Vulkan");
                var cs = Shader("StencilElement");
                int kernel = cs.FindKernel("CSOther");
                int before = Hits(StencilMember), depthBefore = Hits(DepthMember);
                var capture = Captured(() => cs.SetTexture(kernel, "_ElementStencilTex", rt, 0, RenderTextureSubElement.Stencil));
                Assert.Equal(before, Hits(StencilMember));
                Assert.Equal(depthBefore, Hits(DepthMember));
                Assert.Equal(0, capture.StencilWarnings);
                var bound = Assert.Single(Bound(cs, kernel));
                Assert.Equal(GfxStream.TextureKind, bound.Kind);
                ulong expected = TextureElements.MaterialHandle(rt, RenderTextureSubElement.Stencil);
                Assert.Equal(expected, bound.Handle);
            }
            finally
            {
                GraphicsDeviceProfile.Select(prev.Type.ToString());
                Object.DestroyImmediate(rt);
            }
        }

        /// <summary>An invalid kernel throws as the plain overload does, before any report.</summary>
        [Fact]
        public void AnInvalidKernelThrowsWithoutAReport()
        {
            var rt = Target();
            try
            {
                var cs = Shader("ElementInvalidKernel");
                int before = Hits(DepthMember);
                Assert.Throws<ArgumentException>(() => cs.SetTexture(5, UnityEngine.Shader.PropertyToID("_ElementInvalidTex"), rt, 0, RenderTextureSubElement.Depth));
                Assert.Equal(before, Hits(DepthMember));
            }
            finally
            {
                Object.DestroyImmediate(rt);
            }
        }

        // ------------------------------------------------------------------ CommandBuffer.SetComputeTextureParam

        /// <summary>Default and Color through a command buffer: the plain overload's binding, by id
        /// and by name, with no element report.</summary>
        [Theory]
        [MemberData(nameof(Supported))]
        public void CommandDefaultAndColorBindAsThePlainOverloadWithoutAReport(RenderTextureSubElement element)
        {
            var rt = Target();
            try
            {
                var plain = Shader("CommandPlain");
                var cs = Shader("CommandSupported");
                int kernel = cs.FindKernel("CSMain");
                int id = UnityEngine.Shader.PropertyToID("_CommandSupportedTex");
                using var plainBuffer = new CommandBuffer();
                plainBuffer.SetComputeTextureParam(plain, kernel, id, rt, 1);
                plainBuffer.SetComputeTextureParam(plain, kernel, "_CommandSupportedByName", rt, 0);
                Graphics.ExecuteCommandBuffer(plainBuffer);
                using var buffer = new CommandBuffer();
                int depthBefore = Hits(DepthMember), stencilBefore = Hits(StencilMember);
                var capture = Captured(() =>
                {
                    buffer.SetComputeTextureParam(cs, kernel, id, rt, 1, element);
                    buffer.SetComputeTextureParam(cs, kernel, "_CommandSupportedByName", rt, 0, element);
                    Graphics.ExecuteCommandBuffer(buffer);
                });
                Assert.Equal(0, capture.Exceptions);
                Assert.Equal(Bound(plain, kernel), Bound(cs, kernel));
                Assert.Equal(depthBefore, Hits(DepthMember));
                Assert.Equal(stencilBefore, Hits(StencilMember));
                Assert.Equal(0, capture.DepthWarnings + capture.StencilWarnings);
            }
            finally
            {
                Object.DestroyImmediate(rt);
            }
        }

        /// <summary>Depth and Stencil through a command buffer: nothing is bound while the commands
        /// are only recorded; executing binds the Depth and Stencil element handles cleanly.</summary>
        [Fact]
        public void CommandDepthAndStencilBindElementHandlesWhenTheCommandRuns()
        {
            var prev = GraphicsDeviceProfile.Current;
            var rt = Target();
            try
            {
                GraphicsDeviceProfile.Select("Vulkan");
                var cs = Shader("CommandElement");
                int kernel = cs.FindKernel("CSMain");
                int depthId = UnityEngine.Shader.PropertyToID("_CommandDepthTex");
                using var buffer = new CommandBuffer();
                int depthBefore = Hits(DepthMember), stencilBefore = Hits(StencilMember);
                int boundRecorded = -1;
                var capture = Captured(() =>
                {
                    buffer.SetComputeTextureParam(cs, kernel, depthId, rt, 0, RenderTextureSubElement.Depth);
                    buffer.SetComputeTextureParam(cs, kernel, "_CommandStencilTex", rt, 0, RenderTextureSubElement.Stencil);
                    boundRecorded = Bound(cs, kernel).Length;
                    Graphics.ExecuteCommandBuffer(buffer);
                });
                Assert.Equal(0, capture.Exceptions);
                Assert.Equal(0, boundRecorded);
                Assert.Equal(depthBefore, Hits(DepthMember));
                Assert.Equal(stencilBefore, Hits(StencilMember));
                Assert.Equal(0, capture.DepthWarnings);
                Assert.Equal(0, capture.StencilWarnings);
                var bound = Bound(cs, kernel);
                Assert.Contains(bound, p => p.Name == "_CommandDepthTex" && p.Kind == GfxStream.TextureKind && p.Handle == (rt.EnsureCreated() | TextureElements.DepthElement));
                Assert.Contains(bound, p => p.Name == "_CommandStencilTex" && p.Kind == GfxStream.TextureKind && p.Handle == TextureElements.MaterialHandle(rt, RenderTextureSubElement.Stencil));
            }
            finally
            {
                GraphicsDeviceProfile.Select(prev.Type.ToString());
                Object.DestroyImmediate(rt);
            }
        }

        /// <summary>An identifier that resolves to a texture other than a render texture has no
        /// element to select: it is bound as itself, as by the plain overload, and not reported.</summary>
        [Fact]
        public void CommandElementOfANonRenderTextureBindsItWithoutAReport()
        {
            var texture = new Texture2D(2, 2);
            try
            {
                var plain = Shader("CommandTexturePlain");
                var cs = Shader("CommandTextureElement");
                int kernel = cs.FindKernel("CSMain");
                int id = UnityEngine.Shader.PropertyToID("_CommandTexture2D");
                using var plainBuffer = new CommandBuffer();
                plainBuffer.SetComputeTextureParam(plain, kernel, id, texture, 0);
                Graphics.ExecuteCommandBuffer(plainBuffer);
                using var buffer = new CommandBuffer();
                int depthBefore = Hits(DepthMember);
                var capture = Captured(() =>
                {
                    buffer.SetComputeTextureParam(cs, kernel, id, texture, 0, RenderTextureSubElement.Depth);
                    Graphics.ExecuteCommandBuffer(buffer);
                });
                Assert.Equal(0, capture.Exceptions);
                Assert.Equal(depthBefore, Hits(DepthMember));
                Assert.Equal(0, capture.DepthWarnings);
                Assert.Equal(Bound(plain, kernel), Bound(cs, kernel));
                Assert.Contains(Bound(cs, kernel), p => p.Name == "_CommandTexture2D" && p.Kind == GfxStream.TextureKind);
            }
            finally
            {
                Object.DestroyImmediate(texture);
            }
        }
    }
}
