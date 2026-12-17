using System;
using System.Collections.Generic;
using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    public class ConstantBufferOffsetTests
    {
        [Fact]
        public void MaterialAndShaderSetConstantBufferWithNonZeroOffsetEmitNoUnsupportedWarning()
        {
            var shader = UnityEditor.ShaderUtil.CreateShaderAsset("Shader \"Tests/ConstantBufferOffset\" { SubShader { Pass { } } }");
            var mat = new Material(shader);
            var cb = new ComputeBuffer(64, sizeof(float) * 4, ComputeBufferType.Constant);
            var gb = new GraphicsBuffer(GraphicsBuffer.Target.Constant, 64, sizeof(float) * 4);
            var mpb = new MaterialPropertyBlock();
            var warnings = new List<string>();
            Application.LogCallback onLog = (msg, _, type) =>
            {
                if (type == LogType.Warning) warnings.Add(msg);
            };
            try
            {
                Application.logMessageReceived += onLog;

                mat.SetConstantBuffer("_TestMatCBuffer", cb, 256, 64);
                mat.SetConstantBuffer("_TestMatCBuffer2", gb, 512, 128);
                Shader.SetGlobalConstantBuffer("_TestGlobalCBuffer", cb, 256, 64);
                Shader.SetGlobalConstantBuffer("_TestGlobalCBuffer2", gb, 512, 128);
                mpb.SetConstantBuffer("_TestMpbCBuffer", cb, 256, 64);

                Assert.DoesNotContain(warnings, w => w.Contains("constant buffers bound at an offset", StringComparison.OrdinalIgnoreCase));

                // Verify MaterialPropertyBlock stored the range IDs alongside the buffer.
                Assert.True(Shader.TryGetConstantBufferRangeIds(Shader.PropertyToID("_TestMpbCBuffer"), out int offId, out int szId));
                Assert.True(mpb.HasProperty(offId));
                Assert.True(mpb.HasProperty(szId));

                // Verify Material copy constructor preserves constant buffer ranges.
                var copy = new Material(mat);
                try
                {
                    Assert.Equal(2, copy.m_Buffers.Count);
                    Assert.NotNull(copy.m_ConstantBufferRanges);
                    Assert.Equal((256, 64), copy.m_ConstantBufferRanges[Shader.PropertyToID("_TestMatCBuffer")]);
                    Assert.Equal((512, 128), copy.m_ConstantBufferRanges[Shader.PropertyToID("_TestMatCBuffer2")]);

                    // Undo snapshot preserves and restores constant buffer ranges.
                    var snap = copy.CaptureUndoSnapshot();
                    copy.SetConstantBuffer("_TestMatCBuffer", (ComputeBuffer)null, 0, 0);
                    Assert.False(copy.m_ConstantBufferRanges.ContainsKey(Shader.PropertyToID("_TestMatCBuffer")));
                    copy.RestoreUndoSnapshot(snap);
                    Assert.Equal((256, 64), copy.m_ConstantBufferRanges[Shader.PropertyToID("_TestMatCBuffer")]);
                    Assert.Equal((512, 128), copy.m_ConstantBufferRanges[Shader.PropertyToID("_TestMatCBuffer2")]);

                    // Clearing via SetBuffer or null removes the constant buffer range cleanly.
                    copy.SetConstantBuffer("_TestMatCBuffer", (ComputeBuffer)null, 0, 0);
                    Assert.False(copy.m_ConstantBufferRanges.ContainsKey(Shader.PropertyToID("_TestMatCBuffer")));
                    copy.SetBuffer("_TestMatCBuffer2", cb);
                    Assert.False(copy.m_ConstantBufferRanges.ContainsKey(Shader.PropertyToID("_TestMatCBuffer2")));
                }
                finally { Object.DestroyImmediate(copy); }
            }
            finally
            {
                Application.logMessageReceived -= onLog;
                Shader.SetGlobalConstantBuffer("_TestGlobalCBuffer", (ComputeBuffer)null, 0, 0);
                Shader.SetGlobalConstantBuffer("_TestGlobalCBuffer2", (GraphicsBuffer)null, 0, 0);
                cb.Dispose();
                gb.Dispose();
                Object.DestroyImmediate(mat);
            }
        }
    }
}
