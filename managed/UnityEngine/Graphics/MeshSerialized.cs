using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unbound.Runtime;
using UnityEngine.Rendering;

namespace UnityEngine
{
    // A mesh in Unity's own serialization (a `.asset` mesh, an AssetBundle's mesh): the vertex data's
    // streams (each starting at a multiple of 16 bytes) of the channels Unity lists (position,
    // normal, tangent, color, eight texture coordinates, blend weights and indices), the index
    // buffer, the submeshes, the bind poses and the blend shapes (MeshBlendShapes.cs).
    public sealed partial class Mesh
    {
        static int FormatSize(int format) => format switch
        {
            0 => 4, // Float32
            1 => 2, // Float16
            2 or 3 or 6 or 7 => 1, // UNorm8, SNorm8, UInt8, SInt8
            4 or 5 or 8 or 9 => 2, // UNorm16, SNorm16, UInt16, SInt16
            _ => 4, // UInt32, SInt32
        };

        static float ReadComponent(byte[] data, int at, int format) => format switch
        {
            0 => BitConverter.ToSingle(data, at),
            1 => (float)BitConverter.ToHalf(data, at),
            2 => data[at] / 255f,
            3 => Math.Max((sbyte)data[at] / 127f, -1f),
            4 => BitConverter.ToUInt16(data, at) / 65535f,
            5 => Math.Max(BitConverter.ToInt16(data, at) / 32767f, -1f),
            6 => data[at],
            7 => (sbyte)data[at],
            8 => BitConverter.ToUInt16(data, at),
            9 => BitConverter.ToInt16(data, at),
            10 => BitConverter.ToUInt32(data, at),
            _ => BitConverter.ToInt32(data, at),
        };

        static byte[] Hex(string hex) => string.IsNullOrEmpty(hex) ? Array.Empty<byte>() : Convert.FromHexString(hex.Length % 2 == 0 ? hex : hex.Substring(0, hex.Length - 1));

        static Vector3 Vec3(YNode n) => n == null ? Vector3.zero : new Vector3(n.Float("x"), n.Float("y"), n.Float("z"));

        /// <summary>Reads Unity's serialized mesh; false when the body is not one.</summary>
        internal bool ReadUnitySerialized(YNode body)
        {
            var vertexData = body.Get("m_VertexData");
            if (vertexData == null) return false;
            m_MeshCompression = body.Int("m_MeshCompression");
            if (m_MeshCompression != 0)
                Debug.LogWarning($"Unbound: mesh '{m_Name}' is stored compressed (Mesh Compression), which is not supported yet; it stays empty.");
            int count = vertexData.Int("m_VertexCount");
            var data = vertexData.HexBytes("_typelessdata");
            var channels = new List<(int Stream, int Offset, int Format, int Dimension)>();
            foreach (var c in vertexData.Get("m_Channels")?.Seq() ?? Array.Empty<YNode>())
                channels.Add((c.Int("stream"), c.Int("offset"), c.Int("format"), c.Int("dimension") & 0xF));
            // The streams: each channel's stream's stride, the streams one after the other, each at a
            // multiple of 16 bytes.
            var strides = new int[8];
            foreach (var c in channels)
                if (c.Dimension > 0) strides[c.Stream] = Math.Max(strides[c.Stream], c.Offset + FormatSize(c.Format) * c.Dimension);
            var starts = new int[8];
            int at = 0;
            for (int s = 0; s < 8; s++)
            {
                starts[s] = at;
                if (strides[s] > 0) at = (at + strides[s] * count + 15) & ~15;
            }
            float ReadAt(int stream, int offset, int format, int size, int v, int k)
            {
                int p = starts[stream] + v * strides[stream] + offset + k * size;
                return p >= 0 && p + size <= data.Length ? ReadComponent(data, p, format) : 0f;
            }
            bool HasChannel(int index) => index < channels.Count && channels[index].Dimension > 0;
            static bool BoundsFit(int start, int stride, int count, int width, int len) =>
                count > 0 && start >= 0 && (long)start + (long)(count - 1) * stride + width <= len;

            var verts = new Vector3[count];
            if (HasChannel(0) && count > 0)
            {
                var c = channels[0];
                int stride = strides[c.Stream], baseOff = starts[c.Stream] + c.Offset;
                if (c.Format == 0 && c.Dimension >= 3 && BitConverter.IsLittleEndian
                    && BoundsFit(baseOff, stride, count, 12, data.Length))
                {
                    var span = data.AsSpan();
                    for (int v = 0; v < count; v++)
                        verts[v] = MemoryMarshal.Read<Vector3>(span.Slice(baseOff + v * stride, 12));
                }
                else
                {
                    int size = FormatSize(c.Format);
                    for (int v = 0; v < count; v++)
                        verts[v] = new Vector3(
                            ReadAt(c.Stream, c.Offset, c.Format, size, v, 0),
                            c.Dimension > 1 ? ReadAt(c.Stream, c.Offset, c.Format, size, v, 1) : 0f,
                            c.Dimension > 2 ? ReadAt(c.Stream, c.Offset, c.Format, size, v, 2) : 0f);
                }
            }
            AdoptVertices(verts);

            if (HasChannel(1))
            {
                if (count > 0)
                {
                    var c = channels[1];
                    int stride = strides[c.Stream], baseOff = starts[c.Stream] + c.Offset;
                    var n = new Vector3[count];
                    if (c.Format == 0 && c.Dimension >= 3 && BitConverter.IsLittleEndian
                        && BoundsFit(baseOff, stride, count, 12, data.Length))
                    {
                        var span = data.AsSpan();
                        for (int v = 0; v < count; v++)
                            n[v] = MemoryMarshal.Read<Vector3>(span.Slice(baseOff + v * stride, 12));
                    }
                    else
                    {
                        int size = FormatSize(c.Format);
                        for (int v = 0; v < count; v++)
                            n[v] = new Vector3(
                                ReadAt(c.Stream, c.Offset, c.Format, size, v, 0),
                                c.Dimension > 1 ? ReadAt(c.Stream, c.Offset, c.Format, size, v, 1) : 0f,
                                c.Dimension > 2 ? ReadAt(c.Stream, c.Offset, c.Format, size, v, 2) : 0f);
                    }
                    m_Normals = n;
                }
                else
                {
                    m_Normals = null;
                }
                InvalidatePackedChannel(VertexAttribute.Normal);
            }

            if (HasChannel(2))
            {
                if (count > 0)
                {
                    var c = channels[2];
                    int stride = strides[c.Stream], baseOff = starts[c.Stream] + c.Offset;
                    var t = new Vector4[count];
                    if (c.Format == 0 && c.Dimension >= 4 && BitConverter.IsLittleEndian
                        && BoundsFit(baseOff, stride, count, 16, data.Length))
                    {
                        var span = data.AsSpan();
                        for (int v = 0; v < count; v++)
                            t[v] = MemoryMarshal.Read<Vector4>(span.Slice(baseOff + v * stride, 16));
                    }
                    else
                    {
                        int size = FormatSize(c.Format);
                        for (int v = 0; v < count; v++)
                            t[v] = new Vector4(
                                ReadAt(c.Stream, c.Offset, c.Format, size, v, 0),
                                c.Dimension > 1 ? ReadAt(c.Stream, c.Offset, c.Format, size, v, 1) : 0f,
                                c.Dimension > 2 ? ReadAt(c.Stream, c.Offset, c.Format, size, v, 2) : 0f,
                                c.Dimension > 3 ? ReadAt(c.Stream, c.Offset, c.Format, size, v, 3) : 1f);
                    }
                    m_Tangents = t;
                }
                else
                {
                    m_Tangents = null;
                }
                InvalidatePackedChannel(VertexAttribute.Tangent);
            }

            if (HasChannel(3))
            {
                var c = channels[3];
                if (c.Format == 2 && count > 0)
                {
                    int stride = strides[c.Stream], baseOff = starts[c.Stream] + c.Offset;
                    var cols32 = new Color32[count];
                    if (c.Dimension >= 4 && BoundsFit(baseOff, stride, count, 4, data.Length))
                    {
                        for (int v = 0; v < count; v++)
                        {
                            int p = baseOff + v * stride;
                            cols32[v] = new Color32(data[p], data[p + 1], data[p + 2], data[p + 3]);
                        }
                    }
                    else
                    {
                        for (int v = 0; v < count; v++)
                        {
                            int p = baseOff + v * stride;
                            byte r = p >= 0 && p < data.Length ? data[p] : (byte)0;
                            byte g = c.Dimension > 1 && p + 1 >= 0 && p + 1 < data.Length ? data[p + 1] : (byte)0;
                            byte b = c.Dimension > 2 && p + 2 >= 0 && p + 2 < data.Length ? data[p + 2] : (byte)0;
                            byte a = c.Dimension > 3 ? (p + 3 >= 0 && p + 3 < data.Length ? data[p + 3] : (byte)0) : (byte)255;
                            cols32[v] = new Color32(r, g, b, a);
                        }
                    }
                    SetColors32Span(cols32);
                }
                else
                {
                    int size = FormatSize(c.Format);
                    var cols = new Color[count];
                    for (int v = 0; v < count; v++)
                        cols[v] = new Color(
                            ReadAt(c.Stream, c.Offset, c.Format, size, v, 0),
                            c.Dimension > 1 ? ReadAt(c.Stream, c.Offset, c.Format, size, v, 1) : 0f,
                            c.Dimension > 2 ? ReadAt(c.Stream, c.Offset, c.Format, size, v, 2) : 0f,
                            c.Dimension > 3 ? ReadAt(c.Stream, c.Offset, c.Format, size, v, 3) : 1f);
                    SetColorsFloatSpan(cols);
                }
            }

            for (int uv = 0; uv < 8; uv++)
            {
                if (!HasChannel(4 + uv)) continue;
                var c = channels[4 + uv];
                int d = c.Dimension;
                var arr = new Vector4[count];
                if (count > 0)
                {
                    int stride = strides[c.Stream], baseOff = starts[c.Stream] + c.Offset;
                    if (c.Format == 0 && d == 2 && BitConverter.IsLittleEndian
                        && BoundsFit(baseOff, stride, count, 8, data.Length))
                    {
                        var span = data.AsSpan();
                        for (int v = 0; v < count; v++)
                        {
                            var uv2 = MemoryMarshal.Read<Vector2>(span.Slice(baseOff + v * stride, 8));
                            arr[v] = new Vector4(uv2.x, uv2.y, 0f, 0f);
                        }
                    }
                    else if (c.Format == 0 && d == 4 && BitConverter.IsLittleEndian
                        && BoundsFit(baseOff, stride, count, 16, data.Length))
                    {
                        var span = data.AsSpan();
                        for (int v = 0; v < count; v++)
                            arr[v] = MemoryMarshal.Read<Vector4>(span.Slice(baseOff + v * stride, 16));
                    }
                    else
                    {
                        int size = FormatSize(c.Format);
                        for (int v = 0; v < count; v++)
                            arr[v] = new Vector4(
                                ReadAt(c.Stream, c.Offset, c.Format, size, v, 0),
                                d > 1 ? ReadAt(c.Stream, c.Offset, c.Format, size, v, 1) : 0f,
                                d > 2 ? ReadAt(c.Stream, c.Offset, c.Format, size, v, 2) : 0f,
                                d > 3 ? ReadAt(c.Stream, c.Offset, c.Format, size, v, 3) : 0f);
                    }
                }
                SetUVsInternal(uv, arr, d <= 2 ? 2 : (d == 3 ? 3 : 4));
            }

            if (HasChannel(13) && (HasChannel(12) || channels[13].Dimension == 1))
            {
                var cw = HasChannel(12) ? channels[12] : default;
                var cb = channels[13];
                int dw = cw.Dimension, db = cb.Dimension;
                int sw = FormatSize(cw.Format), sb = FormatSize(cb.Format);
                var bw = new BoneWeight[count];
                for (int v = 0; v < count; v++)
                {
                    float W(int k) => k < dw ? ReadAt(cw.Stream, cw.Offset, cw.Format, sw, v, k) : 0f;
                    int B(int k) => k < db ? (int)ReadAt(cb.Stream, cb.Offset, cb.Format, sb, v, k) : 0;
                    bw[v] = new BoneWeight
                    {
                        weight0 = dw == 0 ? 1f : W(0), weight1 = W(1), weight2 = W(2), weight3 = W(3),
                        boneIndex0 = B(0), boneIndex1 = B(1), boneIndex2 = B(2), boneIndex3 = B(3),
                    };
                }
                SetLegacyBoneWeights(bw);
            }
            var variable = Hex(body.Get("m_VariableBoneCountWeights")?.Str("m_Data"));
            if (variable.Length > 0)
            {
                var packedWeights = variable.Length % sizeof(uint) == 0
                    ? MeshSkinWeightData.ReadPackedWords(MemoryMarshal.Cast<byte, uint>(variable.AsSpan())) : null;
                if (packedWeights == null)
                    Debug.LogWarning($"Unbound: mesh '{m_Name}' has invalid variable bone weight data; only its fixed vertex weights are available.");
                else
                {
                    InvalidateBoneWeightArrays();
                    RestorePackedSkinWeights(packedWeights, SkinWeights.Unlimited);
                }
            }

            // The vertex layout the file holds: each channel's format, dimension and stream, as
            // SetVertexBufferParams would give it (written back as it was read).
            var layout = new List<VertexAttributeDescriptor>();
            for (int i = 0; i < channels.Count && i <= (int)VertexAttribute.BlendIndices; i++)
                if (channels[i].Dimension > 0)
                    layout.Add(new VertexAttributeDescriptor((VertexAttribute)i, (VertexAttributeFormat)channels[i].Format, channels[i].Dimension, channels[i].Stream));
            m_Layout = layout.Count > 0 ? layout.ToArray() : null;
            if (m_BoneWeights != null && count > 0)
            {
                foreach (var descriptor in layout)
                {
                    if (descriptor.attribute is not (VertexAttribute.BlendWeight or VertexAttribute.BlendIndices)) continue;
                    var channel = channels[(int)descriptor.attribute];
                    int width = FormatSize(channel.Format) * channel.Dimension;
                    int stride = strides[channel.Stream];
                    long start = (long)starts[channel.Stream] + channel.Offset;
                    if (start < 0 || start + (long)(count - 1) * stride + width > data.Length) continue;

                    var bytes = new byte[checked(width * count)];
                    for (int v = 0; v < count; v++)
                        data.AsSpan((int)start + v * stride, width).CopyTo(bytes.AsSpan(v * width, width));
                    m_PackedChannels ??= new PackedChannel[MaxVertexAttributes];
                    m_PackedChannels[(int)descriptor.attribute] = new PackedChannel
                    {
                        Descriptor = descriptor, Count = count, Bytes = bytes,
                    };
                }
            }

            // Indices and submeshes.
            var indexBytes = body.HexBytes("m_IndexBuffer");
            bool wide = body.Int("m_IndexFormat") == 1;
            int indexSize = wide ? 4 : 2;
            var submeshes = new List<YNode>(body.Get("m_SubMeshes")?.Seq() ?? Array.Empty<YNode>());
            // Changing indexFormat resets subMeshCount to one (Mesh.indexFormat, 6000.0), so the
            // format goes first.
            if (wide) indexFormat = IndexFormat.UInt32;
            subMeshCount = Math.Max(1, submeshes.Count);
            for (int s = 0; s < submeshes.Count; s++)
            {
                var sm = submeshes[s];
                int first = Math.Max(0, sm.Int("firstByte") / indexSize);
                int available = Math.Max(0, indexBytes.Length / indexSize - first);
                int indexCount = Math.Max(0, Math.Min(sm.Int("indexCount"), available));
                var topology = sm.Int("topology") switch
                {
                    2 => MeshTopology.Quads,
                    3 => MeshTopology.Lines,
                    4 => MeshTopology.LineStrip,
                    5 => MeshTopology.Points,
                    _ => MeshTopology.Triangles,
                };
                // The sub-mesh's bounds and vertex range are those the file holds, as the mesh's own
                // m_LocalAABB is; measured from the vertices when the file has none.
                var box = sm.Get("localAABB");
                int baseVertex = sm.Int("baseVertex");
                if (indexCount == 0)
                {
                    SetIndicesSpan(s, ReadOnlySpan<int>.Empty, topology, box == null, baseVertex);
                }
                else if (BitConverter.IsLittleEndian)
                {
                    var slice = indexBytes.AsSpan(first * indexSize, indexCount * indexSize);
                    if (wide)
                        SetIndicesSpan(s, MemoryMarshal.Cast<byte, int>(slice), topology, box == null, baseVertex);
                    else
                        SetIndicesSpan(s, MemoryMarshal.Cast<byte, ushort>(slice), topology, box == null, baseVertex);
                }
                else
                {
                    var indices = new int[indexCount];
                    for (int i = 0; i < indices.Length; i++)
                        indices[i] = wide ? (int)BitConverter.ToUInt32(indexBytes, (first + i) * 4) : BitConverter.ToUInt16(indexBytes, (first + i) * 2);
                    SetIndices(indices, topology, s, box == null, baseVertex);
                }
                if (box != null)
                {
                    var read = m_SubMeshes[s];
                    read.Bounds = new Bounds(Vec3(box.Get("m_Center")), Vec3(box.Get("m_Extent")) * 2f);
                    if (sm.Get("vertexCount") != null)
                    {
                        read.FirstVertex = sm.Int("firstVertex");
                        read.VertexCount = sm.Int("vertexCount");
                    }
                }
            }

            var poses = new List<Matrix4x4>();
            foreach (var m in body.Get("m_BindPose")?.Seq() ?? Array.Empty<YNode>())
            {
                var matrix = new Matrix4x4();
                for (int r = 0; r < 4; r++)
                    for (int c = 0; c < 4; c++)
                        matrix[r, c] = m.Float($"e{r}{c}");
                poses.Add(matrix);
            }
            if (poses.Count > 0) StoreBindposes(CollectionsMarshal.AsSpan(poses), true);

            ReadBlendShapes(body.Get("m_Shapes"), count);

            // The bones' names (their paths' CRC32), kept for the file's next write.
            var hashBytes = Hex(body.Str("m_BoneNameHashes"));
            if (hashBytes.Length >= 4)
            {
                var hashes = new uint[hashBytes.Length / 4];
                for (int i = 0; i < hashes.Length; i++) hashes[i] = BitConverter.ToUInt32(hashBytes, i * 4);
                m_BoneNameHashes = hashes;
            }
            if (body.Get("m_RootBoneNameHash") != null) m_RootBoneNameHash = (uint)body.Long("m_RootBoneNameHash");

            var aabb = body.Get("m_LocalAABB");
            if (aabb != null) bounds = new Bounds(Vec3(aabb.Get("m_Center")), Vec3(aabb.Get("m_Extent")) * 2f);
            m_UVMetrics[0] = body.Float("m_MeshMetrics[0]", 1f);
            m_UVMetrics[1] = body.Float("m_MeshMetrics[1]", 1f);
            m_IsReadable = body.Bool("m_IsReadable", true);
            return true;
        }
    }
}
