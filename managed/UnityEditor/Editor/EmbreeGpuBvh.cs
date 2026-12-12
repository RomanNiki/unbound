using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unbound.Runtime;
using UnityEngine;

namespace UnityEditor.Embree
{
    public enum GpuBvhBuildQuality
    {
        Low = 0,
        Medium = 1,
        High = 2,
    }

    [StructLayout(LayoutKind.Sequential)]
    public partial struct GpuBvhBuildOptions
    {
        GpuBvhBuildQuality m_Quality;
        uint m_MinLeafSize;
        uint m_MaxLeafSize;
        bool m_AllowPrimitiveSplits;
        bool m_IsTopLevel;

        public GpuBvhBuildQuality quality
        {
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            readonly get
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhBuildOptions.quality"); return default; }
                return m_Quality;
            }
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            set
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhBuildOptions.quality"); return; }
                m_Quality = value;
            }
        }

        public uint minLeafSize
        {
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            readonly get
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhBuildOptions.minLeafSize"); return default; }
                return m_MinLeafSize;
            }
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            set
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhBuildOptions.minLeafSize"); return; }
                m_MinLeafSize = value;
            }
        }

        public uint maxLeafSize
        {
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            readonly get
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhBuildOptions.maxLeafSize"); return default; }
                return m_MaxLeafSize;
            }
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            set
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhBuildOptions.maxLeafSize"); return; }
                m_MaxLeafSize = value;
            }
        }

        public bool allowPrimitiveSplits
        {
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            readonly get
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhBuildOptions.allowPrimitiveSplits"); return default; }
                return m_AllowPrimitiveSplits;
            }
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            set
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhBuildOptions.allowPrimitiveSplits"); return; }
                m_AllowPrimitiveSplits = value;
            }
        }

        public bool isTopLevel
        {
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            readonly get
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhBuildOptions.isTopLevel"); return default; }
                return m_IsTopLevel;
            }
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            set
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhBuildOptions.isTopLevel"); return; }
                m_IsTopLevel = value;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    public partial struct GpuBvhPrimitiveDescriptor
    {
        Vector3 m_LowerBound;
        Vector3 m_UpperBound;
        uint m_PrimID;

        public Vector3 lowerBound
        {
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            readonly get
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhPrimitiveDescriptor.lowerBound"); return default; }
                return m_LowerBound;
            }
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            set
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhPrimitiveDescriptor.lowerBound"); return; }
                m_LowerBound = value;
            }
        }

        public Vector3 upperBound
        {
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            readonly get
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhPrimitiveDescriptor.upperBound"); return default; }
                return m_UpperBound;
            }
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            set
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhPrimitiveDescriptor.upperBound"); return; }
                m_UpperBound = value;
            }
        }

        public uint primID
        {
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            readonly get
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhPrimitiveDescriptor.primID"); return default; }
                return m_PrimID;
            }
            [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
            set
            {
                if (!Compat.EmbreeGpuBvhMeasured) { Stubs.NotImplemented("UnityEditor.Embree.GpuBvhPrimitiveDescriptor.primID"); return; }
                m_PrimID = value;
            }
        }
    }

    /// <summary>Builds Unity 6000.0's BVH2 GPU word buffer (16-word header, 16-word internal nodes,
    /// and 4-word bottom-level leaf primitive entries) using Embree's 30-bit Morton builder (<see cref="GpuBvhBuildQuality.Low"/>)
    /// or binned SAH builder (<see cref="GpuBvhBuildQuality.Medium"/> / <see cref="GpuBvhBuildQuality.High"/>).</summary>
    public static partial class GpuBvh
    {
        const int HeaderWords = 16;
        const int InternalNodeWords = 16;
        const int LeafPrimWords = 4;
        const uint FormatVersion = 1u;
        const uint LeafFlagBit = 1u << 31;
        const int LeafCountShift = 29;
        const uint LeafPayloadMask = (1u << 29) - 1u;
        const uint RootParentSentinel = int.MaxValue;
        const int MaxSupportedLeafSize = 4;
        const int MaxSahBinCount = 32;
        const float BinScaleFactor = 0.99f;
        const float MortonGridScale = 1024.0f * 0.99f;
        const int MortonGridMax = 1023;
        const float TraversalCost = 1.0f;

        struct Aabb
        {
            public Vector3 Min;
            public Vector3 Max;

            public static Aabb Empty => new Aabb
            {
                Min = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity),
                Max = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity),
            };

            public void Expand(Vector3 lo, Vector3 hi)
            {
                if (lo.x < Min.x) Min.x = lo.x;
                if (lo.y < Min.y) Min.y = lo.y;
                if (lo.z < Min.z) Min.z = lo.z;
                if (hi.x > Max.x) Max.x = hi.x;
                if (hi.y > Max.y) Max.y = hi.y;
                if (hi.z > Max.z) Max.z = hi.z;
            }

            public void Expand(in Aabb other) => Expand(other.Min, other.Max);

            public float HalfSurfaceArea()
            {
                float dx = Max.x - Min.x;
                float dy = Max.y - Min.y;
                float dz = Max.z - Min.z;
                if (dx < 0f || dy < 0f || dz < 0f || !float.IsFinite(dx) || !float.IsFinite(dy) || !float.IsFinite(dz))
                    return 0f;
                return dx * dy + dy * dz + dz * dx;
            }
        }

        struct BuildNode
        {
            public bool IsLeaf;
            public int Left;
            public int Right;
            public int PrimStart;
            public int PrimCount;
            public Aabb Bounds;
        }

        [Unbound.ImplementedIn(Compat.EmbreeGpuBvhFamily)]
        public static uint[] Build(GpuBvhBuildOptions options, Span<GpuBvhPrimitiveDescriptor> prims)
        {
            if (!Compat.EmbreeGpuBvhMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Embree.GpuBvh.Build");
                return Array.Empty<uint>();
            }
            if (prims.Length == 0)
                throw new ArgumentException("GpuBvh.Build requires at least one primitive.", nameof(prims));

            if (options.allowPrimitiveSplits)
                Stubs.Ignored("UnityEditor.Embree.GpuBvh.Build: allowPrimitiveSplits is not implemented; building without primitive splits");

            int rawMaxLeaf = options.maxLeafSize == 0u ? 1 : (int)Math.Min(options.maxLeafSize, (uint)int.MaxValue);
            int rawMinLeaf = options.minLeafSize == 0u ? 1 : (int)Math.Min(options.minLeafSize, (uint)rawMaxLeaf);
            int maxLeaf = Math.Min(rawMaxLeaf, MaxSupportedLeafSize);
            int minLeaf = Math.Min(rawMinLeaf, maxLeaf);

            int n = prims.Length;
            var order = new int[n];
            var scratch = new int[n];
            for (int i = 0; i < n; i++)
                order[i] = i;

            var nodes = new List<BuildNode>(Math.Max(1, 2 * n - 1));
            bool clampedOversizeLeaf = false;
            int rootIdx;
            if (options.quality == GpuBvhBuildQuality.Low)
            {
                rootIdx = BuildMorton(prims, order, minLeaf, rawMinLeaf, nodes, ref clampedOversizeLeaf);
            }
            else
            {
                // Medium/High SAH path stably orders primitives by ascending primID before building,
                // unifying single-leaf root header AABB, BLAS leaf order, TLAS leaf primID selection,
                // and coincident leaf ordering with Unity 6000.0.71f1.
                var sortKeys = new ulong[n];
                for (int i = 0; i < n; i++)
                    sortKeys[i] = ((ulong)prims[i].primID << 32) | (uint)i;
                Array.Sort(sortKeys, order);
                rootIdx = BuildSahRecursive(prims, order, scratch, 0, n, minLeaf, maxLeaf, rawMinLeaf, rawMaxLeaf, nodes, ref clampedOversizeLeaf);
            }

            if (clampedOversizeLeaf)
                Stubs.Ignored("UnityEditor.Embree.GpuBvh.Build: leaf sizes above 4 are clamped to 4 (2-bit leaf count limit)");

            if (nodes[rootIdx].IsLeaf)
            {
                // Single-leaf root: emit only the 16-word header using the bounds of the first
                // ordered primitive (lowest primID on Medium/High; first Morton-ordered primitive on Low).
                int firstIdx = order[0];
                var single = new uint[HeaderWords];
                single[0] = 0u;
                single[1] = 0u;
                single[2] = EncodeBlasLeafRef(nodes[rootIdx].PrimCount, 0u);
                single[3] = FormatVersion;
                WriteAabb(single, 4, prims[firstIdx].lowerBound, prims[firstIdx].upperBound);
                return single;
            }

            // Assign internal node indices and emit internal nodes + leaf primitives in a single BFS pass,
            // matching Unity 6000.0's level-wise BVH2 buffer conversion.
            int internalCount = 0;
            for (int i = 0; i < nodes.Count; i++)
                if (!nodes[i].IsLeaf)
                    internalCount++;

            bool isTopLevel = options.isTopLevel;
            int totalWords = HeaderWords + internalCount * InternalNodeWords + (isTopLevel ? 0 : n * LeafPrimWords);
            var words = new uint[totalWords];

            words[0] = (uint)internalCount;
            words[2] = 0u;
            words[3] = FormatVersion;
            WriteAabb(words, 4, nodes[rootIdx].Bounds.Min, nodes[rootIdx].Bounds.Max);

            int leafBaseWord = HeaderWords + internalCount * InternalNodeWords;
            int nextInternal = 1;
            int nextLeafPrim = 0;
            int emittedTlasLeaves = 0;
            var queue = new Queue<(int NodeIdx, int OutIdx, uint ParentOut)>(internalCount);
            queue.Enqueue((rootIdx, 0, RootParentSentinel));

            while (queue.Count > 0)
            {
                var (curIdx, curOut, parentOut) = queue.Dequeue();
                var node = nodes[curIdx];

                uint leftRef = EmitChildRef(node.Left, (uint)curOut, prims, order, nodes, isTopLevel, words, leafBaseWord, queue, ref nextInternal, ref nextLeafPrim, ref emittedTlasLeaves);
                uint rightRef = EmitChildRef(node.Right, (uint)curOut, prims, order, nodes, isTopLevel, words, leafBaseWord, queue, ref nextInternal, ref nextLeafPrim, ref emittedTlasLeaves);

                int baseWord = HeaderWords + curOut * InternalNodeWords;
                words[baseWord + 0] = leftRef;
                words[baseWord + 1] = rightRef;
                words[baseWord + 2] = parentOut;
                words[baseWord + 3] = 0u;
                WriteAabb(words, baseWord + 4, nodes[node.Left].Bounds.Min, nodes[node.Left].Bounds.Max);
                WriteAabb(words, baseWord + 10, nodes[node.Right].Bounds.Min, nodes[node.Right].Bounds.Max);
            }

            words[1] = isTopLevel ? (uint)emittedTlasLeaves : (uint)n;
            return words;
        }

        static uint EncodeBlasLeafRef(int primCount, uint payload)
        {
            uint countBits = (uint)Math.Clamp(primCount - 1, 0, 3);
            return LeafFlagBit | (countBits << LeafCountShift) | (payload & LeafPayloadMask);
        }

        static uint EmitChildRef(
            int childIdx,
            uint parentOut,
            Span<GpuBvhPrimitiveDescriptor> prims,
            int[] order,
            List<BuildNode> nodes,
            bool isTopLevel,
            uint[] words,
            int leafBaseWord,
            Queue<(int NodeIdx, int OutIdx, uint ParentOut)> queue,
            ref int nextInternal,
            ref int nextLeafPrim,
            ref int emittedTlasLeaves)
        {
            var child = nodes[childIdx];
            if (child.IsLeaf)
            {
                if (isTopLevel)
                {
                    emittedTlasLeaves++;
                    return LeafFlagBit | prims[order[child.PrimStart]].primID;
                }

                uint startOffset = (uint)nextLeafPrim;
                for (int i = 0; i < child.PrimCount; i++)
                {
                    int w = leafBaseWord + nextLeafPrim * LeafPrimWords;
                    words[w + 3] = prims[order[child.PrimStart + i]].primID;
                    nextLeafPrim++;
                }
                return EncodeBlasLeafRef(child.PrimCount, startOffset);
            }

            int childOut = nextInternal++;
            queue.Enqueue((childIdx, childOut, parentOut));
            return (uint)childOut;
        }

        static int BuildMorton(
            Span<GpuBvhPrimitiveDescriptor> prims,
            int[] order,
            int minLeaf,
            int rawMinLeaf,
            List<BuildNode> nodes,
            ref bool clampedOversizeLeaf)
        {
            int n = prims.Length;
            var cMin = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            var cMax = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            for (int i = 0; i < n; i++)
            {
                ref readonly var p = ref prims[i];
                var c = p.lowerBound + p.upperBound;
                if (c.x < cMin.x) cMin.x = c.x;
                if (c.y < cMin.y) cMin.y = c.y;
                if (c.z < cMin.z) cMin.z = c.z;
                if (c.x > cMax.x) cMax.x = c.x;
                if (c.y > cMax.y) cMax.y = c.y;
                if (c.z > cMax.z) cMax.z = c.z;
            }

            float extX = cMax.x - cMin.x;
            float extY = cMax.y - cMin.y;
            float extZ = cMax.z - cMin.z;
            float scaleX = extX > 0f && float.IsFinite(extX) ? MortonGridScale / extX : 0f;
            float scaleY = extY > 0f && float.IsFinite(extY) ? MortonGridScale / extY : 0f;
            float scaleZ = extZ > 0f && float.IsFinite(extZ) ? MortonGridScale / extZ : 0f;
            if (!float.IsFinite(scaleX)) scaleX = 0f;
            if (!float.IsFinite(scaleY)) scaleY = 0f;
            if (!float.IsFinite(scaleZ)) scaleZ = 0f;

            var codes = new uint[n];
            for (int i = 0; i < n; i++)
            {
                ref readonly var p = ref prims[i];
                var c = p.lowerBound + p.upperBound;
                uint qx = QuantizeMortonCoord((c.x - cMin.x) * scaleX);
                uint qy = QuantizeMortonCoord((c.y - cMin.y) * scaleY);
                uint qz = QuantizeMortonCoord((c.z - cMin.z) * scaleZ);
                codes[i] = ExpandBits10(qx) | (ExpandBits10(qy) << 1) | (ExpandBits10(qz) << 2);
            }

            Array.Sort(order, (a, b) =>
            {
                int cmp = codes[a].CompareTo(codes[b]);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
            var sortedCodes = new uint[n];
            for (int i = 0; i < n; i++)
                sortedCodes[i] = codes[order[i]];

            return BuildMortonRecursive(prims, order, sortedCodes, 0, n, minLeaf, rawMinLeaf, nodes, ref clampedOversizeLeaf);
        }

        static uint QuantizeMortonCoord(float value)
        {
            if (!float.IsFinite(value) || value <= 0f)
                return 0u;
            int q = (int)MathF.Round(value, MidpointRounding.ToEven);
            if (q < 0) return 0u;
            if (q > MortonGridMax) return (uint)MortonGridMax;
            return (uint)q;
        }

        static uint ExpandBits10(uint v)
        {
            v = (v | (v << 16)) & 50331903u;
            v = (v | (v << 8)) & 50393103u;
            v = (v | (v << 4)) & 51130563u;
            v = (v | (v << 2)) & 153391689u;
            return v;
        }

        static int BuildMortonRecursive(
            Span<GpuBvhPrimitiveDescriptor> prims,
            int[] order,
            uint[] sortedCodes,
            int start,
            int count,
            int minLeaf,
            int rawMinLeaf,
            List<BuildNode> nodes,
            ref bool clampedOversizeLeaf)
        {
            var bounds = Aabb.Empty;
            for (int i = start; i < start + count; i++)
            {
                ref readonly var p = ref prims[order[i]];
                bounds.Expand(p.lowerBound, p.upperBound);
            }

            if (count <= minLeaf)
                return AddLeaf(nodes, start, count, bounds);

            if (count <= rawMinLeaf)
                clampedOversizeLeaf = true;

            uint firstCode = sortedCodes[start];
            uint lastCode = sortedCodes[start + count - 1];
            int split;
            if (firstCode == lastCode)
            {
                split = start + count / 2;
            }
            else
            {
                uint diff = firstCode ^ lastCode;
                uint highestBit = 1u << (31 - System.Numerics.BitOperations.LeadingZeroCount(diff));
                int lo = start;
                int hi = start + count;
                while (lo < hi)
                {
                    int mid = lo + ((hi - lo) >> 1);
                    if ((sortedCodes[mid] & highestBit) == 0u)
                        lo = mid + 1;
                    else
                        hi = mid;
                }
                split = lo;
                if (split <= start || split >= start + count)
                    split = start + count / 2;
            }

            int leftCount = split - start;
            int rightCount = count - leftCount;
            int leftIdx = BuildMortonRecursive(prims, order, sortedCodes, start, leftCount, minLeaf, rawMinLeaf, nodes, ref clampedOversizeLeaf);
            int rightIdx = BuildMortonRecursive(prims, order, sortedCodes, split, rightCount, minLeaf, rawMinLeaf, nodes, ref clampedOversizeLeaf);

            int idx = nodes.Count;
            nodes.Add(new BuildNode
            {
                IsLeaf = false,
                Left = leftIdx,
                Right = rightIdx,
                Bounds = bounds,
            });
            return idx;
        }

        static int BuildSahRecursive(
            Span<GpuBvhPrimitiveDescriptor> prims,
            int[] order,
            int[] scratch,
            int start,
            int count,
            int minLeaf,
            int maxLeaf,
            int rawMinLeaf,
            int rawMaxLeaf,
            List<BuildNode> nodes,
            ref bool clampedOversizeLeaf)
        {
            var bounds = Aabb.Empty;
            var centroidMin = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            var centroidMax = new Vector3(float.NegativeInfinity, float.NegativeInfinity, float.NegativeInfinity);
            for (int i = start; i < start + count; i++)
            {
                ref readonly var p = ref prims[order[i]];
                bounds.Expand(p.lowerBound, p.upperBound);
                var c = p.lowerBound + p.upperBound;
                if (c.x < centroidMin.x) centroidMin.x = c.x;
                if (c.y < centroidMin.y) centroidMin.y = c.y;
                if (c.z < centroidMin.z) centroidMin.z = c.z;
                if (c.x > centroidMax.x) centroidMax.x = c.x;
                if (c.y > centroidMax.y) centroidMax.y = c.y;
                if (c.z > centroidMax.z) centroidMax.z = c.z;
            }

            if (count <= minLeaf)
                return AddLeaf(nodes, start, count, bounds);

            float parentArea = bounds.HalfSurfaceArea();
            bool foundSahSplit = EvaluateSahSplit(
                prims, order, start, count, centroidMin, centroidMax,
                out float bestSplitAreaCost, out int bestAxis, out int bestBin, out float bestScale, out float bestMin, out int numBins);
            bool sahPrefersLeaf = !foundSahSplit || TraversalCost * parentArea + bestSplitAreaCost >= parentArea * count;
            if (count <= maxLeaf && sahPrefersLeaf)
                return AddLeaf(nodes, start, count, bounds);

            if (count <= rawMinLeaf || (count <= rawMaxLeaf && sahPrefersLeaf))
                clampedOversizeLeaf = true;

            int split = foundSahSplit
                ? PartitionByBin(prims, order, scratch, start, count, bestAxis, bestBin, bestScale, bestMin, numBins)
                : start + count / 2;

            if (split <= start || split >= start + count)
                split = start + count / 2;

            int leftCount = split - start;
            int rightCount = count - leftCount;
            int leftIdx = BuildSahRecursive(prims, order, scratch, start, leftCount, minLeaf, maxLeaf, rawMinLeaf, rawMaxLeaf, nodes, ref clampedOversizeLeaf);
            int rightIdx = BuildSahRecursive(prims, order, scratch, split, rightCount, minLeaf, maxLeaf, rawMinLeaf, rawMaxLeaf, nodes, ref clampedOversizeLeaf);
            if (rightCount > leftCount)
            {
                (leftIdx, rightIdx) = (rightIdx, leftIdx);
            }

            int idx = nodes.Count;
            nodes.Add(new BuildNode
            {
                IsLeaf = false,
                Left = leftIdx,
                Right = rightIdx,
                Bounds = bounds,
            });
            return idx;
        }

        static int AddLeaf(List<BuildNode> nodes, int start, int count, in Aabb bounds)
        {
            int idx = nodes.Count;
            nodes.Add(new BuildNode
            {
                IsLeaf = true,
                PrimStart = start,
                PrimCount = count,
                Bounds = bounds,
            });
            return idx;
        }

        static bool EvaluateSahSplit(
            Span<GpuBvhPrimitiveDescriptor> prims,
            int[] order,
            int start,
            int count,
            Vector3 centroidMin,
            Vector3 centroidMax,
            out float bestSplitAreaCost,
            out int bestAxis,
            out int bestBin,
            out float bestScale,
            out float bestMin,
            out int numBins)
        {
            bestSplitAreaCost = float.PositiveInfinity;
            bestAxis = -1;
            bestBin = -1;
            bestScale = 0f;
            bestMin = 0f;
            numBins = Math.Min(MaxSahBinCount, (int)(4.0f + 0.05f * count));

            Span<Aabb> binBounds = stackalloc Aabb[MaxSahBinCount];
            Span<int> binCounts = stackalloc int[MaxSahBinCount];
            Span<Aabb> leftBounds = stackalloc Aabb[MaxSahBinCount - 1];
            Span<int> leftCounts = stackalloc int[MaxSahBinCount - 1];
            Span<Aabb> rightBounds = stackalloc Aabb[MaxSahBinCount - 1];
            Span<int> rightCounts = stackalloc int[MaxSahBinCount - 1];

            for (int axis = 0; axis < 3; axis++)
            {
                float cMin = GetAxis(centroidMin, axis);
                float cMax = GetAxis(centroidMax, axis);
                float extent = cMax - cMin;
                if (!(extent > 0f) || !float.IsFinite(extent))
                    continue;

                float scale = (numBins * BinScaleFactor) / extent;
                if (!float.IsFinite(scale) || scale <= 0f)
                    continue;

                for (int b = 0; b < numBins; b++)
                {
                    binBounds[b] = Aabb.Empty;
                    binCounts[b] = 0;
                }

                for (int i = start; i < start + count; i++)
                {
                    ref readonly var p = ref prims[order[i]];
                    float c = GetAxis(p.lowerBound, axis) + GetAxis(p.upperBound, axis);
                    int b = (int)((c - cMin) * scale);
                    if (b < 0) b = 0;
                    else if (b >= numBins) b = numBins - 1;
                    binCounts[b]++;
                    binBounds[b].Expand(p.lowerBound, p.upperBound);
                }

                var acc = Aabb.Empty;
                int accCount = 0;
                for (int b = 0; b < numBins - 1; b++)
                {
                    if (binCounts[b] > 0)
                    {
                        acc.Expand(binBounds[b]);
                        accCount += binCounts[b];
                    }
                    leftBounds[b] = acc;
                    leftCounts[b] = accCount;
                }

                acc = Aabb.Empty;
                accCount = 0;
                for (int b = numBins - 1; b >= 1; b--)
                {
                    if (binCounts[b] > 0)
                    {
                        acc.Expand(binBounds[b]);
                        accCount += binCounts[b];
                    }
                    rightBounds[b - 1] = acc;
                    rightCounts[b - 1] = accCount;
                }

                for (int b = 1; b < numBins; b++)
                {
                    int lc = leftCounts[b - 1];
                    int rc = rightCounts[b - 1];
                    if (lc == 0 || rc == 0)
                        continue;
                    float cost = leftBounds[b - 1].HalfSurfaceArea() * lc + rightBounds[b - 1].HalfSurfaceArea() * rc;
                    if (cost < bestSplitAreaCost)
                    {
                        bestSplitAreaCost = cost;
                        bestAxis = axis;
                        bestBin = b;
                        bestScale = scale;
                        bestMin = cMin;
                    }
                }
            }

            return bestAxis >= 0;
        }

        static int PartitionByBin(
            Span<GpuBvhPrimitiveDescriptor> prims,
            int[] order,
            int[] scratch,
            int start,
            int count,
            int bestAxis,
            int bestBin,
            float bestScale,
            float bestMin,
            int numBins)
        {
            int leftEnd = start;
            int rightCount = 0;
            for (int i = start; i < start + count; i++)
            {
                int idx = order[i];
                ref readonly var p = ref prims[idx];
                float c = GetAxis(p.lowerBound, bestAxis) + GetAxis(p.upperBound, bestAxis);
                int b = (int)((c - bestMin) * bestScale);
                if (b < 0) b = 0;
                else if (b >= numBins) b = numBins - 1;
                if (b < bestBin) order[leftEnd++] = idx;
                else scratch[rightCount++] = idx;
            }
            for (int i = 0; i < rightCount; i++)
                order[leftEnd + i] = scratch[i];
            return leftEnd;
        }

        static float GetAxis(Vector3 v, int axis) => axis == 0 ? v.x : axis == 1 ? v.y : v.z;

        static void WriteAabb(uint[] words, int offset, Vector3 lo, Vector3 hi)
        {
            words[offset + 0] = BitConverter.SingleToUInt32Bits(lo.x);
            words[offset + 1] = BitConverter.SingleToUInt32Bits(lo.y);
            words[offset + 2] = BitConverter.SingleToUInt32Bits(lo.z);
            words[offset + 3] = BitConverter.SingleToUInt32Bits(hi.x);
            words[offset + 4] = BitConverter.SingleToUInt32Bits(hi.y);
            words[offset + 5] = BitConverter.SingleToUInt32Bits(hi.z);
        }
    }
}
