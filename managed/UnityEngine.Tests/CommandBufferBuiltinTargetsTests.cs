using System;
using Unbound.Runtime;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Xunit;

namespace UnityEngine.Tests
{
    public class CommandBufferBuiltinTargetsTests
    {
        static RenderTexture MakeRt(string name, GraphicsFormat color = GraphicsFormat.R8G8B8A8_UNorm, GraphicsFormat depth = GraphicsFormat.None, int msaa = 1)
        {
            var desc = new RenderTextureDescriptor(16, 16, color, depth) { msaaSamples = msaa };
            return new RenderTexture(desc) { name = name };
        }

        [Fact]
        public void BuiltinTargetsResolveToDistinctCameraAttachmentsInsteadOfCameraTarget()
        {
            var camTarget = MakeRt("CamTarget");
            var depth = MakeRt("CamDepth", GraphicsFormat.None, GraphicsFormat.D24_UNorm_S8_UInt);
            var depthNormals = MakeRt("CamDepthNormals");
            var resolvedDepth = MakeRt("CamResolvedDepth", GraphicsFormat.None, GraphicsFormat.D24_UNorm_S8_UInt);
            var reflections = MakeRt("CamReflections", GraphicsFormat.R16G16B16A16_SFloat);
            var motion = MakeRt("CamMotion", GraphicsFormat.R16G16_SFloat);
            var gb0 = MakeRt("GB0");
            var gb1 = MakeRt("GB1");
            var gb2 = MakeRt("GB2");
            var gb3 = MakeRt("GB3");
            var gb4 = MakeRt("GB4");

            var ctx = CommandBuffer.Context.Rent(
                cameraTarget: camTarget,
                depth: depth,
                depthNormals: depthNormals,
                resolvedDepth: resolvedDepth,
                reflections: reflections,
                motionVectors: motion,
                gbuffer0: gb0,
                gbuffer1: gb1,
                gbuffer2: gb2,
                gbuffer3: gb3,
                gbuffer4: gb4);
            try
            {
                Assert.Same(camTarget, CommandBuffer.Resolve(BuiltinRenderTextureType.CameraTarget, ctx));
                Assert.Same(depth, CommandBuffer.Resolve(BuiltinRenderTextureType.Depth, ctx));
                Assert.Same(depthNormals, CommandBuffer.Resolve(BuiltinRenderTextureType.DepthNormals, ctx));
                Assert.Same(resolvedDepth, CommandBuffer.Resolve(BuiltinRenderTextureType.ResolvedDepth, ctx));
                Assert.Same(reflections, CommandBuffer.Resolve(BuiltinRenderTextureType.Reflections, ctx));
                Assert.Same(motion, CommandBuffer.Resolve(BuiltinRenderTextureType.MotionVectors, ctx));
                Assert.Same(gb0, CommandBuffer.Resolve(BuiltinRenderTextureType.GBuffer0, ctx));
                Assert.Same(gb1, CommandBuffer.Resolve(BuiltinRenderTextureType.GBuffer1, ctx));
                Assert.Same(gb2, CommandBuffer.Resolve(BuiltinRenderTextureType.GBuffer2, ctx));
                Assert.Same(gb3, CommandBuffer.Resolve(BuiltinRenderTextureType.GBuffer3, ctx));
                Assert.Same(gb4, CommandBuffer.Resolve(BuiltinRenderTextureType.GBuffer4, ctx));
                Assert.Null(CommandBuffer.Resolve(BuiltinRenderTextureType.GBuffer5, ctx));

                int depthProp = Shader.PropertyToID("_TestCmdBuiltinDepth");
                int gb2Prop = Shader.PropertyToID("_TestCmdBuiltinGB2");
                int motionProp = Shader.PropertyToID("_TestCmdBuiltinMotion");
                int reflProp = Shader.PropertyToID("_TestCmdBuiltinRefl");
                int resolvedProp = Shader.PropertyToID("_TestCmdBuiltinResolved");

                using var cb = new CommandBuffer { name = "BuiltinTest" };
                cb.SetGlobalTexture(depthProp, BuiltinRenderTextureType.Depth);
                cb.SetGlobalTexture(gb2Prop, BuiltinRenderTextureType.GBuffer2);
                cb.SetGlobalTexture(motionProp, BuiltinRenderTextureType.MotionVectors);
                cb.SetGlobalTexture(reflProp, BuiltinRenderTextureType.Reflections);
                cb.SetGlobalTexture(resolvedProp, BuiltinRenderTextureType.ResolvedDepth);
                cb.ExecuteIn(ctx);

                Assert.Same(depth, Shader.GetGlobalTexture(depthProp));
                Assert.Same(gb2, Shader.GetGlobalTexture(gb2Prop));
                Assert.Same(motion, Shader.GetGlobalTexture(motionProp));
                Assert.Same(reflections, Shader.GetGlobalTexture(reflProp));
                Assert.Same(resolvedDepth, Shader.GetGlobalTexture(resolvedProp));
            }
            finally
            {
                CommandBuffer.Context.Return(ctx);
                foreach (var rt in new[] { camTarget, depth, depthNormals, resolvedDepth, reflections, motion, gb0, gb1, gb2, gb3, gb4 })
                    Object.DestroyImmediate(rt);
            }
        }

        [Fact]
        public void MissingDepthBindsGrayAndMissingDeferredTargetPreservesPreviousGlobal()
        {
            var camTarget = MakeRt("CamTargetControl");
            var sentinel = MakeRt("Sentinel");
            int depthProp = Shader.PropertyToID("_TestCmdMissingDepth");
            int gb0Prop = Shader.PropertyToID("_TestCmdMissingGB0");
            Shader.SetGlobalTexture(gb0Prop, sentinel);

            var ctx = CommandBuffer.Context.Rent(cameraTarget: camTarget);
            try
            {
                using var cb = new CommandBuffer { name = "MissingBuiltinControl" };
                cb.SetGlobalTexture(depthProp, BuiltinRenderTextureType.Depth);
                cb.SetGlobalTexture(gb0Prop, BuiltinRenderTextureType.GBuffer0);
                cb.ExecuteIn(ctx);

                // Control: without a generated depth texture, BuiltinRenderTextureType.Depth binds gray.
                Assert.Same(TextureElements.Gray, Shader.GetGlobalTexture(depthProp));
                // Missing GBuffer0 leaves the previous global texture untouched.
                Assert.Same(sentinel, Shader.GetGlobalTexture(gb0Prop));
            }
            finally
            {
                CommandBuffer.Context.Return(ctx);
                Shader.SetGlobalTexture(gb0Prop, null);
                Object.DestroyImmediate(camTarget);
                Object.DestroyImmediate(sentinel);
            }
        }

        [Theory]
        [InlineData(GraphicsDeviceType.OpenGLCore)]
        [InlineData(GraphicsDeviceType.Vulkan)]
        [InlineData(GraphicsDeviceType.Metal)]
        public void ResolveAntiAliasedSurfaceRecordsCommandOnOpenGLVulkanAndMetal(GraphicsDeviceType device)
        {
            var prev = GraphicsDeviceProfile.Current;
            var msaa = MakeRt("MsaaSrc", msaa: 4);
            var dst = MakeRt("ResolveDst", msaa: 1);
            try
            {
                GraphicsDeviceProfile.Select(device.ToString());
                using var cb = new CommandBuffer { name = "ResolveTest" };
                Assert.Equal(0, cb.sizeInBytes);
                cb.ResolveAntiAliasedSurface(msaa, dst);
                Assert.True(cb.sizeInBytes > 0);
                int afterExplicit = cb.sizeInBytes;
                cb.ResolveAntiAliasedSurface(msaa);
                Assert.True(cb.sizeInBytes > afterExplicit);
            }
            finally
            {
                GraphicsDeviceProfile.Select(prev.Type.ToString());
                Object.DestroyImmediate(msaa);
                Object.DestroyImmediate(dst);
            }
        }
    }
}
