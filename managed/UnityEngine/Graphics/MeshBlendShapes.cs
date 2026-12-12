using System;
using System.Collections.Generic;
using Unbound.Runtime;

namespace UnityEngine
{
    // Blend shapes: named channels of frames, each frame a full weight and the deltas it adds to
    // the vertices, normals and tangents at that weight. A SkinnedMeshRenderer adds them before
    // skinning, by its weights (measured: tests/projects/blendshapes).
    public sealed partial class Mesh
    {
        internal sealed class BlendShapeFrame
        {
            internal float Weight;
            internal Vector3[] Vertices;
            /// <summary>Null when the frame has none (zero deltas).</summary>
            internal Vector3[] Normals, Tangents;

            internal BlendShapeFrame Clone() => new BlendShapeFrame
            {
                Weight = Weight,
                Vertices = (Vector3[])Vertices.Clone(),
                Normals = (Vector3[])Normals?.Clone(),
                Tangents = (Vector3[])Tangents?.Clone(),
            };
        }

        internal sealed class BlendShapeChannel
        {
            internal string Name;
            internal readonly List<BlendShapeFrame> Frames = new List<BlendShapeFrame>();
        }

        internal readonly List<BlendShapeChannel> m_BlendShapes = new List<BlendShapeChannel>();

        public int blendShapeCount => m_BlendShapes.Count;

        BlendShapeChannel Shape(int shapeIndex)
        {
            if (shapeIndex < 0 || shapeIndex >= m_BlendShapes.Count)
                throw new ArgumentException($"Shape index {shapeIndex} out of bounds (blendShapeCount is {m_BlendShapes.Count}).", nameof(shapeIndex));
            return m_BlendShapes[shapeIndex];
        }

        BlendShapeFrame Frame(int shapeIndex, int frameIndex)
        {
            var shape = Shape(shapeIndex);
            if (frameIndex < 0 || frameIndex >= shape.Frames.Count)
                throw new ArgumentException($"Frame index {frameIndex} out of bounds (blend shape {shapeIndex} has {shape.Frames.Count} frames).", nameof(frameIndex));
            return shape.Frames[frameIndex];
        }

        public void ClearBlendShapes()
        {
            m_BlendShapes.Clear();
            InvalidateBlendShapeBuffers();
            m_DeformVersion++;
            Changed(false, false);
        }

        public string GetBlendShapeName(int shapeIndex) => Shape(shapeIndex).Name;

        public int GetBlendShapeIndex(string blendShapeName)
        {
            for (int i = 0; i < m_BlendShapes.Count; i++)
                if (m_BlendShapes[i].Name == blendShapeName) return i;
            return -1;
        }

        public int GetBlendShapeFrameCount(int shapeIndex) => Shape(shapeIndex).Frames.Count;

        public float GetBlendShapeFrameWeight(int shapeIndex, int frameIndex) => Frame(shapeIndex, frameIndex).Weight;

        public void GetBlendShapeFrameVertices(int shapeIndex, int frameIndex, Vector3[] deltaVertices, Vector3[] deltaNormals, Vector3[] deltaTangents)
        {
            var frame = Frame(shapeIndex, frameIndex);
            int count = m_Vertices.Length;
            if ((deltaVertices != null && deltaVertices.Length != count) || (deltaNormals != null && deltaNormals.Length != count)
                || (deltaTangents != null && deltaTangents.Length != count))
                throw new ArgumentException("GetBlendShapeFrameVertices() output arrays size must match mesh vertex count");
            void Fill(Vector3[] into, Vector3[] from)
            {
                if (into == null) return;
                if (from != null) Array.Copy(from, into, Math.Min(from.Length, into.Length));
                else Array.Clear(into);
            }
            Fill(deltaVertices, frame.Vertices);
            Fill(deltaNormals, frame.Normals);
            Fill(deltaTangents, frame.Tangents);
        }

        /// <summary>A frame of a shape (a new shape the first time its name is used); frames of a
        /// shape go in increasing weights.</summary>
        public void AddBlendShapeFrame(string shapeName, float frameWeight, Vector3[] deltaVertices, Vector3[] deltaNormals, Vector3[] deltaTangents)
        {
            EnsureModelLoaded();
            int count = m_Vertices.Length;
            if (deltaVertices == null) throw new ArgumentException("deltaVertices must not be null", nameof(deltaVertices));
            if (deltaVertices.Length != count) throw new ArgumentException("deltaVertices size must match the mesh vertex count", nameof(deltaVertices));
            if (deltaNormals != null && deltaNormals.Length != count) throw new ArgumentException("deltaNormals size must match the mesh vertex count", nameof(deltaNormals));
            if (deltaTangents != null && deltaTangents.Length != count) throw new ArgumentException("deltaTangents size must match the mesh vertex count", nameof(deltaTangents));
            int index = GetBlendShapeIndex(shapeName);
            var shape = index >= 0 ? m_BlendShapes[index] : null;
            if (shape != null && frameWeight <= shape.Frames[shape.Frames.Count - 1].Weight)
                throw new ArgumentException($"Blend shape frame weight {frameWeight} must be larger than the last frame's ({shape.Frames[shape.Frames.Count - 1].Weight}) of '{shapeName}'.", nameof(frameWeight));
            if (shape == null) m_BlendShapes.Add(shape = new BlendShapeChannel { Name = shapeName });
            shape.Frames.Add(new BlendShapeFrame
            {
                Weight = frameWeight,
                Vertices = (Vector3[])deltaVertices.Clone(),
                Normals = (Vector3[])deltaNormals?.Clone(),
                Tangents = (Vector3[])deltaTangents?.Clone(),
            });
            InvalidateBlendShapeBuffers();
            m_DeformVersion++;
            Changed(false, false);
        }

        void CopyBlendShapesFrom(Mesh source)
        {
            m_BlendShapes.Clear();
            foreach (var s in source.m_BlendShapes)
            {
                var copy = new BlendShapeChannel { Name = s.Name };
                foreach (var f in s.Frames) copy.Frames.Add(f.Clone());
                m_BlendShapes.Add(copy);
            }
            InvalidateBlendShapeBuffers();
            m_DeformVersion++;
        }

        /// <summary>Whether any blend shape can deform this mesh at <paramref name="weights"/>
        /// (a non-zero weight, or a multi-frame shape starting below 0 so even weight 0 produces
        /// a non-zero interpolation/extrapolation).</summary>
        internal bool HasActiveBlendShapes(ReadOnlySpan<float> weights)
        {
            for (int i = 0; i < m_BlendShapes.Count; i++)
            {
                var frames = m_BlendShapes[i].Frames;
                if (frames.Count == 0) continue;
                if (i < weights.Length && weights[i] != 0f) return true;
                if (frames.Count > 1 && frames[0].Weight < 0f) return true;
            }
            return false;
        }

        /// <summary>Resolves active blend-shape frame contributions into <paramref name="dst"/>
        /// using the exact Unity 6000.0 weight/frame interpolation and clamping rules. Returns the
        /// number of active terms written (zero heap allocations on steady-state calls).</summary>
        internal int ResolveBlendShapeTerms(
            ReadOnlySpan<float> weights,
            int vertexCount,
            bool clampWeights,
            ref ManagedBlendShapeTerm[] dst)
        {
            int shapeCount = Math.Min(m_BlendShapes.Count, weights.Length);
            if (shapeCount == 0 || vertexCount == 0) return 0;
            int termCount = 0;
            for (int s = 0; s < shapeCount; s++)
            {
                float w = clampWeights ? Mathf.Max(weights[s], 0f) : weights[s];
                var frames = m_BlendShapes[s].Frames;
                if (frames.Count == 0 || frames[0].Vertices.Length != vertexCount) continue;
                var first = frames[0];
                var last = frames[frames.Count - 1];
                bool multiFromNegative = frames.Count > 1 && first.Weight < 0f;
                if (w == 0f && !multiFromNegative) continue;
                if (dst == null || termCount >= dst.Length)
                    SkinningNative.GrowManagedTerms(ref dst, termCount, Math.Max(termCount + 1, shapeCount));
                if (frames.Count == 1 || w <= first.Weight)
                {
                    if (first.Weight != 0f)
                    {
                        float t = w / first.Weight;
                        if (clampWeights) t = Mathf.Clamp01(t);
                        dst[termCount++] = new ManagedBlendShapeTerm { FrameA = first, WeightA = t };
                    }
                    continue;
                }
                if (w >= last.Weight)
                {
                    float before = frames[frames.Count - 2].Weight;
                    float t = (w - before) / (last.Weight - before);
                    if (clampWeights) t = Mathf.Min(t, 1f);
                    dst[termCount++] = new ManagedBlendShapeTerm { FrameA = last, WeightA = t };
                    continue;
                }
                int j = 0;
                while (frames[j + 1].Weight < w) j++;
                float u = (w - frames[j].Weight) / (frames[j + 1].Weight - frames[j].Weight);
                dst[termCount++] = new ManagedBlendShapeTerm
                {
                    FrameA = frames[j],
                    FrameB = frames[j + 1],
                    WeightA = 1f - u,
                    WeightB = u,
                };
            }
            return termCount;
        }

        /// <summary>Adds the shapes at the weights (a shape's weight in percent, as the
        /// SkinnedMeshRenderer keeps them) to copies of the vertices, normals and tangents: below the
        /// first frame its deltas scaled by weight / its weight (negative weights too); between two
        /// frames the two interpolated; past the last frame the last frame's deltas scaled by where
        /// the weight lies past the frame before it (measured: tests/projects/blendshapes). When
        /// <see cref="UnityEditor.PlayerSettings.legacyClampBlendShapeWeights"/> is enabled on the
        /// measured release, negative weights clamp to 0 and normalized frame scales clamp to [0, 1]
        /// (measured: tests/projects/blendshapebuffers).</summary>
        internal void AddBlendShapes(ReadOnlySpan<float> weights, Vector3[] vertices, Vector3[] normals, Vector4[] tangents)
        {
            if (m_BlendShapes.Count == 0 || weights.Length == 0 || vertices.Length == 0) return;
            bool clampWeights = Compat.BlendShapeBuffersMeasured && EditorHooks.Current.LegacyClampBlendShapeWeightsFast;
            ManagedBlendShapeTerm[] terms = null;
            int termCount = ResolveBlendShapeTerms(weights, vertices.Length, clampWeights, ref terms);
            if (termCount == 0) return;
            if (SkinningNative.TryApplyBlendShapes(vertices.Length, vertices, normals, tangents, terms, termCount))
                return;
            for (int t = 0; t < termCount; t++)
            {
                ref readonly var term = ref terms[t];
                if (term.FrameB == null)
                    AddSingleFrame(term.FrameA, term.WeightA, vertices, normals, tangents);
                else
                    AddTwoFrames(term.FrameA, term.WeightA, term.FrameB, term.WeightB, vertices, normals, tangents);
            }
        }

        static unsafe void AddSingleFrame(BlendShapeFrame a, float wa, Vector3[] vertices, Vector3[] normals, Vector4[] tangents)
        {
            if (a.Vertices != null)
            {
                int vCount = Math.Min(vertices.Length, a.Vertices.Length);
                if (vCount > 0)
                {
                    fixed (Vector3* dstV = vertices, srcV = a.Vertices)
                    {
                        for (int i = 0; i < vCount; i++)
                        {
                            var d = srcV[i];
                            dstV[i].x += d.x * wa;
                            dstV[i].y += d.y * wa;
                            dstV[i].z += d.z * wa;
                        }
                    }
                }
            }
            if (normals != null && a.Normals != null)
            {
                int nCount = Math.Min(normals.Length, a.Normals.Length);
                if (nCount > 0)
                {
                    fixed (Vector3* dstN = normals, srcN = a.Normals)
                    {
                        for (int i = 0; i < nCount; i++)
                        {
                            var d = srcN[i];
                            dstN[i].x += d.x * wa;
                            dstN[i].y += d.y * wa;
                            dstN[i].z += d.z * wa;
                        }
                    }
                }
            }
            if (tangents != null && a.Tangents != null)
            {
                int tCount = Math.Min(tangents.Length, a.Tangents.Length);
                if (tCount > 0)
                {
                    fixed (Vector4* dstT = tangents)
                    fixed (Vector3* srcT = a.Tangents)
                    {
                        for (int i = 0; i < tCount; i++)
                        {
                            var d = srcT[i];
                            dstT[i].x += d.x * wa;
                            dstT[i].y += d.y * wa;
                            dstT[i].z += d.z * wa;
                        }
                    }
                }
            }
        }

        static unsafe void AddTwoFrames(BlendShapeFrame a, float wa, BlendShapeFrame b, float wb, Vector3[] vertices, Vector3[] normals, Vector4[] tangents)
        {
            if (a.Vertices != null && b.Vertices != null)
            {
                int vCount = Math.Min(vertices.Length, Math.Min(a.Vertices.Length, b.Vertices.Length));
                if (vCount > 0)
                {
                    fixed (Vector3* dstV = vertices, srcVA = a.Vertices, srcVB = b.Vertices)
                    {
                        for (int i = 0; i < vCount; i++)
                        {
                            var da = srcVA[i];
                            var db = srcVB[i];
                            dstV[i].x += da.x * wa + db.x * wb;
                            dstV[i].y += da.y * wa + db.y * wb;
                            dstV[i].z += da.z * wa + db.z * wb;
                        }
                    }
                }
            }
            if (normals != null)
            {
                if (a.Normals != null && b.Normals != null)
                {
                    int nCount = Math.Min(normals.Length, Math.Min(a.Normals.Length, b.Normals.Length));
                    if (nCount > 0)
                    {
                        fixed (Vector3* dstN = normals, srcNA = a.Normals, srcNB = b.Normals)
                        {
                            for (int i = 0; i < nCount; i++)
                            {
                                var da = srcNA[i];
                                var db = srcNB[i];
                                dstN[i].x += da.x * wa + db.x * wb;
                                dstN[i].y += da.y * wa + db.y * wb;
                                dstN[i].z += da.z * wa + db.z * wb;
                            }
                        }
                    }
                }
                else if (a.Normals != null)
                {
                    int nCount = Math.Min(normals.Length, a.Normals.Length);
                    if (nCount > 0)
                    {
                        fixed (Vector3* dstN = normals, srcNA = a.Normals)
                        {
                            for (int i = 0; i < nCount; i++)
                            {
                                var da = srcNA[i];
                                dstN[i].x += da.x * wa;
                                dstN[i].y += da.y * wa;
                                dstN[i].z += da.z * wa;
                            }
                        }
                    }
                }
                else if (b.Normals != null)
                {
                    int nCount = Math.Min(normals.Length, b.Normals.Length);
                    if (nCount > 0)
                    {
                        fixed (Vector3* dstN = normals, srcNB = b.Normals)
                        {
                            for (int i = 0; i < nCount; i++)
                            {
                                var db = srcNB[i];
                                dstN[i].x += db.x * wb;
                                dstN[i].y += db.y * wb;
                                dstN[i].z += db.z * wb;
                            }
                        }
                    }
                }
            }
            if (tangents != null)
            {
                if (a.Tangents != null && b.Tangents != null)
                {
                    int tCount = Math.Min(tangents.Length, Math.Min(a.Tangents.Length, b.Tangents.Length));
                    if (tCount > 0)
                    {
                        fixed (Vector4* dstT = tangents)
                        fixed (Vector3* srcTA = a.Tangents, srcTB = b.Tangents)
                        {
                            for (int i = 0; i < tCount; i++)
                            {
                                var da = srcTA[i];
                                var db = srcTB[i];
                                dstT[i].x += da.x * wa + db.x * wb;
                                dstT[i].y += da.y * wa + db.y * wb;
                                dstT[i].z += da.z * wa + db.z * wb;
                            }
                        }
                    }
                }
                else if (a.Tangents != null)
                {
                    int tCount = Math.Min(tangents.Length, a.Tangents.Length);
                    if (tCount > 0)
                    {
                        fixed (Vector4* dstT = tangents)
                        fixed (Vector3* srcTA = a.Tangents)
                        {
                            for (int i = 0; i < tCount; i++)
                            {
                                var da = srcTA[i];
                                dstT[i].x += da.x * wa;
                                dstT[i].y += da.y * wa;
                                dstT[i].z += da.z * wa;
                            }
                        }
                    }
                }
                else if (b.Tangents != null)
                {
                    int tCount = Math.Min(tangents.Length, b.Tangents.Length);
                    if (tCount > 0)
                    {
                        fixed (Vector4* dstT = tangents)
                        fixed (Vector3* srcTB = b.Tangents)
                        {
                            for (int i = 0; i < tCount; i++)
                            {
                                var db = srcTB[i];
                                dstT[i].x += db.x * wb;
                                dstT[i].y += db.y * wb;
                                dstT[i].z += db.z * wb;
                            }
                        }
                    }
                }
            }
        }

        /// <summary>Unity's serialized shapes (m_Shapes): the frames' deltas, vertex by vertex with
        /// their indices, each frame a range of them; the channels name runs of frames, with their
        /// weights in fullWeights.</summary>
        void ReadBlendShapes(YNode shapes, int count)
        {
            m_BlendShapes.Clear();
            InvalidateBlendShapeBuffers();
            m_DeformVersion++;
            if (shapes == null) return;
            var deltas = new List<YNode>(shapes.Get("vertices")?.Seq() ?? Array.Empty<YNode>());
            var frames = new List<YNode>(shapes.Get("shapes")?.Seq() ?? Array.Empty<YNode>());
            var weights = new List<YNode>(shapes.Get("fullWeights")?.Seq() ?? Array.Empty<YNode>());
            foreach (var channel in shapes.Get("channels")?.Seq() ?? Array.Empty<YNode>())
            {
                var shape = new BlendShapeChannel { Name = channel.Str("name") };
                int start = channel.Int("frameIndex"), frameCount = channel.Int("frameCount");
                for (int f = start; f < start + frameCount && f < frames.Count; f++)
                {
                    var range = frames[f];
                    var frame = new BlendShapeFrame
                    {
                        Weight = f < weights.Count ? weights[f].AsFloat() : 100f,
                        Vertices = new Vector3[count],
                        Normals = range.Bool("hasNormals") ? new Vector3[count] : null,
                        Tangents = range.Bool("hasTangents") ? new Vector3[count] : null,
                    };
                    int first = range.Int("firstVertex"), n = range.Int("vertexCount");
                    for (int k = first; k < first + n && k < deltas.Count; k++)
                    {
                        var d = deltas[k];
                        int index = d.Int("index");
                        if (index < 0 || index >= count) continue;
                        frame.Vertices[index] = Vec3(d.Get("vertex"));
                        if (frame.Normals != null) frame.Normals[index] = Vec3(d.Get("normal"));
                        if (frame.Tangents != null) frame.Tangents[index] = Vec3(d.Get("tangent"));
                    }
                    shape.Frames.Add(frame);
                }
                m_BlendShapes.Add(shape);
            }
        }
    }
}
