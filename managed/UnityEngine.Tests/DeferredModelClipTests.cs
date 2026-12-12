using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using Unbound.Runtime;
using Xunit;

namespace UnityEngine.Tests
{
    public class DeferredModelClipTests
    {
        static YNode Scalar(string s) => new YNode { Kind = YKind.Scalar, Scalar = s };

        static YNode Map(params (string key, YNode value)[] entries)
        {
            var keys = new string[entries.Length];
            var vals = new YNode[entries.Length];
            for (int i = 0; i < entries.Length; i++)
            {
                keys[i] = entries[i].key;
                vals[i] = entries[i].value;
            }
            return new YNode { Kind = YKind.Map, Keys = keys, Values = vals };
        }

        static void WriteU32(List<byte> buf, uint v)
        {
            Span<byte> tmp = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(tmp, v);
            for (int i = 0; i < 4; i++) buf.Add(tmp[i]);
        }

        static void WriteF32(List<byte> buf, float v)
        {
            Span<byte> tmp = stackalloc byte[4];
            BinaryPrimitives.WriteSingleLittleEndian(tmp, v);
            for (int i = 0; i < 4; i++) buf.Add(tmp[i]);
        }

        static void WriteStr(List<byte> buf, string s)
        {
            var bytes = Encoding.UTF8.GetBytes(s);
            WriteU32(buf, (uint)bytes.Length);
            buf.AddRange(bytes);
        }

        [Fact]
        public void DeferredClipMetadataAndCloneWorkWithoutHydration()
        {
            var clip = new AnimationClip();
            AnimationClip clone = null;
            try
            {
                var body = Map(
                    ("m_Name", Scalar("DeferredWalk")),
                    ("m_SampleRate", Scalar("30")),
                    ("m_AnimationClipSettings", Map(
                        ("m_StartTime", Scalar("0")),
                        ("m_StopTime", Scalar("1.5")))),
                    ("m_UnboundModel", Scalar("0123456789abcdef0123456789abcdef")),
                    ("m_UnboundClip", Scalar("2")),
                    ("m_UnboundEmpty", Scalar("0")),
                    ("m_UnboundHasKeysAfterStart", Scalar("1")),
                    ("m_UnboundHasRootTransformCurves", Scalar("1")),
                    ("m_UnboundHasParameterCurves", Scalar("0")));
                clip.ReadSerialized(body, null);

                Assert.True(clip.HasDeferredModelCurves);
                Assert.False(clip.empty);
                Assert.Equal(1.5f, clip.length);
                Assert.True(clip.DeferredHasKeysAfterStart);
                Assert.True(clip.HasRootTransformCurves());
                Assert.False(clip.HasAnimatorParameterCurve("Speed"));
                // None of the metadata queries above should have hydrated curves.
                Assert.True(clip.HasDeferredModelCurves);

                clone = clip.Clone();
                Assert.True(clone.HasDeferredModelCurves);
                Assert.False(clone.empty);
                Assert.Equal(1.5f, clone.length);
                Assert.True(clone.HasRootTransformCurves());

                // ClearCurves drops the deferred reference without calling native hydration.
                clip.ClearCurves();
                Assert.False(clip.HasDeferredModelCurves);
                Assert.True(clip.empty);
                Assert.True(clone.HasDeferredModelCurves);
            }
            finally
            {
                if (clone != null) Object.DestroyImmediate(clone);
                Object.DestroyImmediate(clip);
            }
        }

        [Fact]
        public void DecodeBinaryCurvesParsesAllCurveKindsAndWrapModes()
        {
            var payload = new List<byte>();
            payload.AddRange(Encoding.ASCII.GetBytes("UMC1"));
            WriteU32(payload, 5); // position, rotation, scale, float, parameter

            // 1. Position (kind 0)
            payload.Add(0);
            WriteStr(payload, "Hips");
            WriteU32(payload, 1);
            WriteF32(payload, 0.25f);
            WriteF32(payload, 1f); WriteF32(payload, 2f); WriteF32(payload, 3f);
            WriteF32(payload, 0.1f); WriteF32(payload, 0.2f); WriteF32(payload, 0.3f);
            WriteF32(payload, 0.4f); WriteF32(payload, 0.5f); WriteF32(payload, 0.6f);

            // 2. Rotation (kind 1)
            payload.Add(1);
            WriteStr(payload, "Hips");
            WriteU32(payload, 1);
            WriteF32(payload, 0.5f);
            WriteF32(payload, 0f); WriteF32(payload, 0.5f); WriteF32(payload, 0f); WriteF32(payload, 0.866f);
            WriteF32(payload, 0f); WriteF32(payload, 1f); WriteF32(payload, 0f); WriteF32(payload, -1f);
            WriteF32(payload, 0f); WriteF32(payload, 2f); WriteF32(payload, 0f); WriteF32(payload, -2f);

            // 3. Scale (kind 2)
            payload.Add(2);
            WriteStr(payload, "Arm");
            WriteU32(payload, 1);
            WriteF32(payload, 0.75f);
            WriteF32(payload, 2f); WriteF32(payload, 3f); WriteF32(payload, 4f);
            WriteF32(payload, 0f); WriteF32(payload, 0f); WriteF32(payload, 0f);
            WriteF32(payload, 0f); WriteF32(payload, 0f); WriteF32(payload, 0f);

            // 4. Float (kind 3)
            payload.Add(3);
            WriteStr(payload, "Body");
            WriteStr(payload, "blendShape.Blink");
            WriteU32(payload, 137);
            WriteU32(payload, 1);
            WriteF32(payload, 1.0f);
            WriteF32(payload, 75f);
            WriteF32(payload, 10f);
            WriteF32(payload, -10f);

            // 5. Parameter (kind 4)
            payload.Add(4);
            WriteStr(payload, "");
            WriteStr(payload, "Speed");
            WriteU32(payload, 95); // Animator
            WriteU32(payload, 1);  // Loop
            WriteU32(payload, 0);  // PingPong
            WriteU32(payload, 1);
            WriteF32(payload, 0.5f);
            WriteF32(payload, 4.5f);
            WriteF32(payload, 0.25f);
            WriteF32(payload, -0.25f);
            WriteU32(payload, 34); // tangentMode
            WriteU32(payload, 3);  // WeightedMode.Both
            WriteF32(payload, 0.2f);
            WriteF32(payload, 0.8f);

            var curves = new List<ClipCurve>();
            AnimationClip.DecodeBinaryCurves(payload.ToArray(), curves);

            // 3 pos + 4 rot + 3 scale + 1 float + 1 param = 12 curves in exact order.
            Assert.Equal(12, curves.Count);
            Assert.Equal("Hips", curves[0].Binding.Path);
            Assert.Equal("m_LocalPosition.x", curves[0].Binding.Attribute);
            Assert.Equal(1f, curves[0].Curve[0].value);
            Assert.Equal(0.1f, curves[0].Curve[0].inTangent);
            Assert.Equal(0.4f, curves[0].Curve[0].outTangent);
            Assert.Equal(WeightedMode.None, curves[0].Curve[0].weightedMode);
            Assert.Equal("m_LocalPosition.z", curves[2].Binding.Attribute);
            Assert.Equal(3f, curves[2].Curve[0].value);

            Assert.Equal("m_LocalRotation.w", curves[6].Binding.Attribute);
            Assert.Equal(0.866f, curves[6].Curve[0].value);
            Assert.Equal(-2f, curves[6].Curve[0].outTangent);
            Assert.Equal(WeightedMode.None, curves[6].Curve[0].weightedMode);

            Assert.Equal("Arm", curves[7].Binding.Path);
            Assert.Equal("m_LocalScale.x", curves[7].Binding.Attribute);
            Assert.Equal(2f, curves[7].Curve[0].value);
            Assert.Equal(WeightedMode.None, curves[7].Curve[0].weightedMode);

            Assert.Equal("Body", curves[10].Binding.Path);
            Assert.Equal("blendShape.Blink", curves[10].Binding.Attribute);
            Assert.Equal(137, curves[10].Binding.ClassId);
            Assert.Equal(75f, curves[10].Curve[0].value);
            Assert.Equal(WeightedMode.None, curves[10].Curve[0].weightedMode);

            Assert.Equal("", curves[11].Binding.Path);
            Assert.Equal("Speed", curves[11].Binding.Attribute);
            Assert.Equal(95, curves[11].Binding.ClassId);
            Assert.Equal(WrapMode.Loop, curves[11].Curve.preWrapMode);
            Assert.Equal(WrapMode.PingPong, curves[11].Curve.postWrapMode);
            Assert.Equal(WeightedMode.Both, curves[11].Curve[0].weightedMode);
            Assert.Equal(0.2f, curves[11].Curve[0].inWeight);
            Assert.Equal(0.8f, curves[11].Curve[0].outWeight);
        }

        [Fact]
        public void DecodeBinaryCurvesRejectsTruncatedPayloadBeforeAllocatingKeys()
        {
            // Header declares 1 position curve with 0x7FFFFFF0 keys, but no key bytes follow.
            var corrupt = new List<byte>();
            corrupt.AddRange(Encoding.ASCII.GetBytes("UMC1"));
            WriteU32(corrupt, 1);
            corrupt.Add(0);
            WriteStr(corrupt, "Hips");
            WriteU32(corrupt, 0x7FFFFFF0u);

            var curves = new List<ClipCurve>();
            Assert.Throws<InvalidOperationException>(() =>
                AnimationClip.DecodeBinaryCurves(corrupt.ToArray(), curves));
            Assert.Empty(curves);
        }
    }
}
