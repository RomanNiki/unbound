using System;
using Unbound.Runtime.Humanoid;
using UnityEngine;
using Xunit;

namespace UnityEngine.Tests
{
    public sealed class HumanClipPartialTakeTests
    {
        [Fact]
        public void ClipKeyframes_SlicesInteriorAndPreservesCentralBoundarySlopes()
        {
            // y = t^2 sampled every 0.1 s on [0, 1] with exact slopes 2*t
            var src = new Keyframe[11];
            for (int i = 0; i <= 10; i++)
            {
                float t = i * 0.1f;
                float slope = 2f * t;
                src[i] = new Keyframe(t, t * t, slope, slope, 1f / 3f, 1f / 3f)
                {
                    weightedMode = WeightedMode.None,
                };
            }

            var sliced = HumanClipImport.ClipKeyframes(src, 0.3f, 0.7f);
            Assert.Equal(5, sliced.Length);
            Assert.Equal(0f, sliced[0].time, 5);
            Assert.Equal(0.09f, sliced[0].value, 5);
            // Boundary slope stays the take's central derivative (2 * 0.3 = 0.6), not a one-sided diff.
            Assert.Equal(0.6f, sliced[0].outTangent, 4);
            Assert.Equal(0.4f, sliced[4].time, 5);
            Assert.Equal(0.49f, sliced[4].value, 5);
            Assert.Equal(1.4f, sliced[4].inTangent, 4);
        }

        [Fact]
        public void ClipKeyframes_InterpolatesFractionalEndpointsWithHermite()
        {
            // Exact cubic y = t^3 on [0, 1] with analytical derivatives 3*t^2
            var src = new Keyframe[6];
            for (int i = 0; i <= 5; i++)
            {
                float t = i * 0.2f;
                float slope = 3f * t * t;
                src[i] = new Keyframe(t, t * t * t, slope, slope, 1f / 3f, 1f / 3f)
                {
                    weightedMode = WeightedMode.None,
                };
            }

            // Slice between keyframes at [0.1, 0.5]
            var sliced = HumanClipImport.ClipKeyframes(src, 0.1f, 0.5f);
            Assert.Equal(4, sliced.Length);
            Assert.Equal(0f, sliced[0].time, 5);
            Assert.Equal(0.001f, sliced[0].value, 4);
            Assert.Equal(0.03f, sliced[0].outTangent, 3);
            Assert.Equal(0.4f, sliced[3].time, 5);
            Assert.Equal(0.125f, sliced[3].value, 4);
            Assert.Equal(0.75f, sliced[3].inTangent, 3);
        }

        [Fact]
        public void ClipKeyframes_ClampsEndpointsOutsideSourceAndShiftsByOriginalStart()
        {
            var src = new[]
            {
                new Keyframe(0.2f, 1f, 0f, 0f),
                new Keyframe(0.4f, 2f, 0f, 0f),
                new Keyframe(0.6f, 3f, 0f, 0f),
            };

            // Past end: clamps end to 0.6, shifted by -0.4 => [0.0, 0.2]
            var pastEnd = HumanClipImport.ClipKeyframes(src, 0.4f, 1.2f);
            Assert.Equal(2, pastEnd.Length);
            Assert.Equal(0f, pastEnd[0].time, 5);
            Assert.Equal(0.2f, pastEnd[1].time, 5);
            Assert.Equal(3f, pastEnd[1].value, 5);

            // Before start: clamps start to 0.2, shifted by original start 0.0 => [0.2, 0.4]
            var beforeStart = HumanClipImport.ClipKeyframes(src, 0.0f, 0.4f);
            Assert.Equal(2, beforeStart.Length);
            Assert.Equal(0.2f, beforeStart[0].time, 5);
            Assert.Equal(0.4f, beforeStart[1].time, 5);

            // Disjoint, zero-width, or non-finite range yields empty
            Assert.Empty(HumanClipImport.ClipKeyframes(src, 0.8f, 1.0f));
            Assert.Empty(HumanClipImport.ClipKeyframes(src, 0.3f, 0.3005f));
            Assert.Empty(HumanClipImport.ClipKeyframes(src, float.NaN, 0.5f));
            Assert.Empty(HumanClipImport.ClipKeyframes(src, 0.2f, float.NaN));
            Assert.Empty(HumanClipImport.ClipKeyframes(src, float.NegativeInfinity, 0.5f));
            Assert.Empty(HumanClipImport.ClipKeyframes(src, 0.2f, float.PositiveInfinity));
        }

        [Fact]
        public void OffsetKeyframes_WrapsBodyMusclePastTwoPiIntoPrincipalRange()
        {
            // Muscle 0 (Spine Front-Back) on a synthetic Human whose Spine axes have [-pi/4, pi/4].
            float limit = MathF.PI / 4f; // 45 deg => 1 muscle unit = pi/4 rad, so 2*pi = 8 muscle units
            var skel = new Skeleton(1, 1);
            skel.Id[0] = 1;
            skel.AxesId[0] = 0;
            skel.AxesArray[0].Min = new F4(-limit, -limit, -limit, 0f);
            skel.AxesArray[0].Max = new F4(limit, limit, limit, 0f);
            var human = new Human { Skeleton = skel };
            human.BoneIndex[7] = 0; // Spine

            // Control: values already inside [-pi, pi] stay unchanged.
            var control = new[]
            {
                new Keyframe(0f, 0.5f, 1f, 1f),
                new Keyframe(0.1f, 0.7f, 1f, 1f),
            };
            HumanClipImport.OffsetKeyframes(human, 0, control);
            Assert.Equal(0.5f, control[0].value, 5);
            Assert.Equal(0.7f, control[1].value, 5);

            // Wrapped partial clip: unrolled muscle values sit around +2*pi (+8.0 muscle units).
            // OffsetKeyframes must shift the entire curve by -8.0 while preserving tangents.
            var wrapped = new[]
            {
                new Keyframe(0f, 8.5f, 1.25f, 1.25f),
                new Keyframe(0.1f, 8.7f, 1.25f, 1.25f),
            };
            HumanClipImport.OffsetKeyframes(human, 0, wrapped);
            Assert.Equal(0.5f, wrapped[0].value, 4);
            Assert.Equal(0.7f, wrapped[1].value, 4);
            Assert.Equal(1.25f, wrapped[0].outTangent, 5);
        }

        [Fact]
        public void ClipKeyframes_SlicesSingleTwoKeyReducedSpanWithoutMutatingOriginalEndpoints()
        {
            // Two-key cubic y = t^3 on [0, 1] with exact endpoint derivatives (0 at t=0, 3 at t=1)
            var src = new[]
            {
                new Keyframe(0f, 0f, 0f, 0f, 1f / 3f, 1f / 3f) { weightedMode = WeightedMode.None },
                new Keyframe(1f, 1f, 3f, 3f, 1f / 3f, 1f / 3f) { weightedMode = WeightedMode.None },
            };

            var sliced = HumanClipImport.ClipKeyframes(src, 0.25f, 0.75f);
            Assert.Equal(2, sliced.Length);
            Assert.Equal(0f, sliced[0].time, 5);
            Assert.Equal(0.5f, sliced[1].time, 5);
            Assert.Equal(0.25f * 0.25f * 0.25f, sliced[0].value, 5);
            Assert.Equal(3f * 0.25f * 0.25f, sliced[0].outTangent, 4);
            Assert.Equal(0.75f * 0.75f * 0.75f, sliced[1].value, 5);
            Assert.Equal(3f * 0.75f * 0.75f, sliced[1].inTangent, 4);
        }
    }
}
