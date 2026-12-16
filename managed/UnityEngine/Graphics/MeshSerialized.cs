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
            float[] Channel(int index)
            {
                if (index >= channels.Count) return null;
                var c = channels[index];
                if (c.Dimension == 0) return null;
                var values = new float[count * c.Dimension];
                int size = FormatSize(c.Format);
                for (int v = 0; v < count; v++)
                {
                    int p = starts[c.Stream] + v * strides[c.Stream] + c.Offset;
                    for (int k = 0; k < c.Dimension; k++)
                        if (p + (k + 1) * size <= data.Length) values[v * c.Dimension + k] = ReadComponent(data, p + k * size, c.Format);
                }
                return values;
            }
            int Dim(int index) => index < channels.Count ? channels[index].Dimension : 0;

            var positions = Channel(0);
            var verts = new Vector3[count];
            if (positions != null)
            {
                int d0 = Dim(0);
                for (int v = 0; v < count; v++)
                {
                    int b = v * d0;
                    verts[v] = new Vector3(positions[b], d0 > 1 ? positions[b + 1] : 0f, d0 > 2 ? positions[b + 2] : 0f);
                }
            }
            AdoptVertices(verts);
            var normalValues = Channel(1);
            if (normalValues != null)
            {
                if (count > 0)
                {
                    var n = new Vector3[count];
                    for (int v = 0; v < count; v++) n[v] = new Vector3(normalValues[v * 3], normalValues[v * 3 + 1], normalValues[v * 3 + 2]);
                    m_Normals = n;
                }
                else
                {
                    m_Normals = null;
                }
                InvalidatePackedChannel(VertexAttribute.Normal);
            }
            var tangentValues = Channel(2);
            if (tangentValues != null)
            {
                if (count > 0)
                {
                    var t = new Vector4[count];
                    int d2 = Dim(2);
                    for (int v = 0; v < count; v++)
                    {
                        int b = v * d2;
                        t[v] = new Vector4(tangentValues[b], d2 > 1 ? tangentValues[b + 1] : 0f, d2 > 2 ? tangentValues[b + 2] : 0f, d2 > 3 ? tangentValues[b + 3] : 1f);
                    }
                    m_Tangents = t;
                }
                else
                {
                    m_Tangents = null;
                }
                InvalidatePackedChannel(VertexAttribute.Tangent);
            }
            var colorValues = Channel(3);
            if (colorValues != null)
            {
                var c = new Color[count];
                int d = Dim(3);
                for (int v = 0; v < count; v++)
                {
                    int b = v * d;
                    c[v] = new Color(colorValues[b], d > 1 ? colorValues[b + 1] : 0f, d > 2 ? colorValues[b + 2] : 0f, d > 3 ? colorValues[b + 3] : 1f);
                }
                SetColorsFloatSpan(c);
            }
            for (int uv = 0; uv < 8; uv++)
            {
                var values = Channel(4 + uv);
                if (values == null) continue;
                int d = Dim(4 + uv);
                var arr = new Vector4[count];
                for (int v = 0; v < count; v++)
                {
                    int b = v * d;
                    arr[v] = new Vector4(values[b], d > 1 ? values[b + 1] : 0f, d > 2 ? values[b + 2] : 0f, d > 3 ? values[b + 3] : 0f);
                }
                SetUVsInternal(uv, arr, d <= 2 ? 2 : (d == 3 ? 3 : 4));
            }
            var weights = Channel(12);
            var bones = Channel(13);
            if (bones != null && (weights != null || Dim(13) == 1))
            {
                int dw = Dim(12), db = Dim(13);
                var bw = new BoneWeight[count];
                for (int v = 0; v < count; v++)
                {
                    float W(int k) => k < dw ? weights[v * dw + k] : 0f;
                    int B(int k) => k < db ? (int)bones[v * db + k] : 0;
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
                int first = sm.Int("firstByte") / indexSize, n = sm.Int("indexCount");
                var indices = new int[Math.Max(0, Math.Min(n, indexBytes.Length / indexSize - first))];
                for (int i = 0; i < indices.Length; i++)
                    indices[i] = wide ? (int)BitConverter.ToUInt32(indexBytes, (first + i) * 4) : BitConverter.ToUInt16(indexBytes, (first + i) * 2);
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
                SetIndices(indices, topology, s, box == null, sm.Int("baseVertex"));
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
