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

        static byte[] PackedBytes(YNode node, string key)
        {
            var n = node?.Get(key);
            if (n == null) return Array.Empty<byte>();
            if (n.Kind == YKind.Scalar) return n.AsHexBytes();
            if (n.Kind == YKind.Seq)
            {
                var bytes = new List<byte>();
                foreach (var e in n.Seq()) bytes.Add((byte)e.AsInt());
                return bytes.ToArray();
            }
            return Array.Empty<byte>();
        }

        const int MaxConstantPackedItems = 64 * 1024 * 1024;

        static uint[] UnpackIntVector(YNode vector)
        {
            if (vector == null) return Array.Empty<uint>();
            int numItems = vector.Int("m_NumItems");
            if (numItems <= 0) return Array.Empty<uint>();
            int bitSize = vector.Int("m_BitSize");
            if (bitSize <= 0)
            {
                if (numItems > MaxConstantPackedItems)
                {
                    Debug.LogWarning($"Unbound: compressed mesh constant int vector too large ({numItems} items).");
                    return Array.Empty<uint>();
                }
                return new uint[numItems];
            }
            if (bitSize > 32) bitSize = 32;
            var data = PackedBytes(vector, "m_Data");
            long requiredBytes = ((long)numItems * bitSize + 7L) / 8L;
            if (requiredBytes > data.Length)
            {
                Debug.LogWarning($"Unbound: compressed mesh packed int vector truncated (need {requiredBytes} bytes, have {data.Length}).");
                return Array.Empty<uint>();
            }
            var result = new uint[numItems];
            uint mask = bitSize == 32 ? uint.MaxValue : ((1u << bitSize) - 1u);
            int bytePos = 0, bitPos = 0;
            for (int i = 0; i < numItems; i++)
            {
                uint value = 0;
                int bitsRead = 0;
                while (bitsRead < bitSize)
                {
                    int b = data[bytePos];
                    value |= (uint)(b >> bitPos) << bitsRead;
                    int take = Math.Min(bitSize - bitsRead, 8 - bitPos);
                    bitPos += take;
                    bitsRead += take;
                    if (bitPos == 8)
                    {
                        bitPos = 0;
                        bytePos++;
                    }
                }
                result[i] = value & mask;
            }
            return result;
        }

        static float[] UnpackFloatVector(YNode vector)
        {
            if (vector == null) return Array.Empty<float>();
            int numItems = vector.Int("m_NumItems");
            if (numItems <= 0) return Array.Empty<float>();
            int bitSize = vector.Int("m_BitSize");
            double start = vector.Float("m_Start");
            double range = vector.Float("m_Range");
            if (bitSize <= 0)
            {
                if (numItems > MaxConstantPackedItems)
                {
                    Debug.LogWarning($"Unbound: compressed mesh constant float vector too large ({numItems} items).");
                    return Array.Empty<float>();
                }
                var filled = new float[numItems];
                Array.Fill(filled, (float)start);
                return filled;
            }
            if (bitSize > 32) bitSize = 32;
            var data = PackedBytes(vector, "m_Data");
            long requiredBytes = ((long)numItems * bitSize + 7L) / 8L;
            if (requiredBytes > data.Length)
            {
                Debug.LogWarning($"Unbound: compressed mesh packed float vector truncated (need {requiredBytes} bytes, have {data.Length}).");
                return Array.Empty<float>();
            }
            var result = new float[numItems];
            uint mask = bitSize == 32 ? uint.MaxValue : ((1u << bitSize) - 1u);
            double scale = range / mask;
            int bytePos = 0, bitPos = 0;
            for (int i = 0; i < numItems; i++)
            {
                uint value = 0;
                int bitsRead = 0;
                while (bitsRead < bitSize)
                {
                    int b = data[bytePos];
                    value |= (uint)(b >> bitPos) << bitsRead;
                    int take = Math.Min(bitSize - bitsRead, 8 - bitPos);
                    bitPos += take;
                    bitsRead += take;
                    if (bitPos == 8)
                    {
                        bitPos = 0;
                        bytePos++;
                    }
                }
                result[i] = (float)(start + (value & mask) * scale);
            }
            return result;
        }

        static byte FloatColorToByte(float v) => float.IsNaN(v) ? (byte)0 : (byte)(Math.Clamp(v, 0f, 1f) * 255f + 0.5f);

        static Vector3 ReconstructUnitVector(float x, float y, uint sign)
        {
            float zSq = 1f - x * x - y * y;
            float z;
            if (zSq >= 0f)
            {
                z = MathF.Sqrt(zSq);
            }
            else
            {
                z = 0f;
                float len = MathF.Sqrt(x * x + y * y);
                if (len > 0f)
                {
                    x /= len;
                    y /= len;
                }
            }
            if (sign == 0) z = -z;
            return new Vector3(x, y, z);
        }

        static void SetBoneSlot(ref BoneWeight bw, int slot, float weight, int boneIndex)
        {
            switch (slot)
            {
                case 0: bw.weight0 = weight; bw.boneIndex0 = boneIndex; break;
                case 1: bw.weight1 = weight; bw.boneIndex1 = boneIndex; break;
                case 2: bw.weight2 = weight; bw.boneIndex2 = boneIndex; break;
                case 3: bw.weight3 = weight; bw.boneIndex3 = boneIndex; break;
            }
        }

        /// <summary>Reads Unity's serialized mesh; false when the body is not one.</summary>
        internal bool ReadUnitySerialized(YNode body)
        {
            var vertexData = body.Get("m_VertexData");
            var compressed = body.Get("m_CompressedMesh");
            if (vertexData == null && compressed == null) return false;
            m_MeshCompression = body.Int("m_MeshCompression");
            int count = vertexData?.Int("m_VertexCount") ?? 0;
            var data = vertexData != null ? vertexData.HexBytes("_typelessdata") : Array.Empty<byte>();
            var channels = new List<(int Stream, int Offset, int Format, int Dimension)>();
            foreach (var c in vertexData?.Get("m_Channels")?.Seq() ?? Array.Empty<YNode>())
                channels.Add((c.Int("stream"), c.Int("offset"), c.Int("format"), c.Int("dimension") & 0xF));
            // The streams: each channel's stream's stride, the streams one after the other, each at a
            // multiple of 16 bytes.
            var strides = new int[8];
            foreach (var c in channels)
                if (c.Dimension > 0 && c.Stream >= 0 && c.Stream < 8)
                    strides[c.Stream] = Math.Max(strides[c.Stream], c.Offset + FormatSize(c.Format) * c.Dimension);
            var starts = new int[8];
            int at = 0;
            for (int s = 0; s < 8; s++)
            {
                starts[s] = at;
                if (strides[s] > 0) at = (at + strides[s] * count + 15) & ~15;
            }
            float ReadAt(int stream, int offset, int format, int size, int v, int k)
            {
                if (stream < 0 || stream >= 8) return 0f;
                int p = starts[stream] + v * strides[stream] + offset + k * size;
                return p >= 0 && p + size <= data.Length ? ReadComponent(data, p, format) : 0f;
            }
            bool HasChannel(int index) => index < channels.Count && channels[index].Dimension > 0 && channels[index].Stream >= 0 && channels[index].Stream < 8;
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
            else if (count > 0 && body.Get("m_Skin") is YNode skinNode && skinNode.Kind == YKind.Seq)
            {
                var skinList = new List<YNode>(skinNode.Seq());
                if (skinList.Count == count)
                {
                    var bw = new BoneWeight[count];
                    for (int v = 0; v < count; v++)
                    {
                        var e = skinList[v];
                        bw[v] = new BoneWeight
                        {
                            weight0 = e.Float("weight[0]"), weight1 = e.Float("weight[1]"),
                            weight2 = e.Float("weight[2]"), weight3 = e.Float("weight[3]"),
                            boneIndex0 = e.Int("boneIndex[0]"), boneIndex1 = e.Int("boneIndex[1]"),
                            boneIndex2 = e.Int("boneIndex[2]"), boneIndex3 = e.Int("boneIndex[3]"),
                        };
                    }
                    SetLegacyBoneWeights(bw);
                }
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

            uint[] compressedTriangles = null;
            if (compressed != null)
            {
                bool compressedApplied = false;
                bool corruptCompressed = false;
                var cVerts = UnpackFloatVector(compressed.Get("m_Vertices"));
                if (cVerts.Length > 0)
                {
                    if (cVerts.Length % 3 != 0)
                    {
                        Debug.LogWarning($"Unbound: corrupt compressed mesh '{m_Name}' (vertex float count {cVerts.Length} is not divisible by 3).");
                        corruptCompressed = true;
                    }
                    else
                    {
                        int vCount = cVerts.Length / 3;
                        count = vCount;
                        var vertsArr = new Vector3[vCount];
                        for (int v = 0; v < vCount; v++)
                            vertsArr[v] = new Vector3(cVerts[v * 3], cVerts[v * 3 + 1], cVerts[v * 3 + 2]);
                        AdoptVertices(vertsArr);
                        if (m_Normals != null && m_Normals.Length != vCount) { m_Normals = null; InvalidatePackedChannel(VertexAttribute.Normal); }
                        if (m_Tangents != null && m_Tangents.Length != vCount) { m_Tangents = null; InvalidatePackedChannel(VertexAttribute.Tangent); }
                        if (m_Colors != null && m_Colors.Length != vCount) { m_Colors = null; InvalidatePackedChannel(VertexAttribute.Color); }
                        for (int ch = 0; ch < 8; ch++)
                            if (m_UVs[ch] != null && m_UVs[ch].Length != vCount) SetUVsInternal(ch, null, 0);
                        if (m_BoneWeights != null && m_BoneWeights.Length != vCount) SetLegacyBoneWeights(null);
                        compressedApplied = true;
                    }
                }

                if (!corruptCompressed)
                {
                    var cUvs = UnpackFloatVector(compressed.Get("m_UV"));
                    if (cUvs.Length > 0 && count > 0)
                    {
                        uint uvInfo = (uint)compressed.Long("m_UVInfo");
                        if (uvInfo != 0)
                        {
                            int uvOffset = 0;
                            for (int ch = 0; ch < 8; ch++)
                            {
                                uint bits = (uvInfo >> (ch * 4)) & 0xFu;
                                if ((bits & 4u) == 0) continue;
                                int dim = (int)(bits & 3u) + 1;
                                long neededLong = (long)count * dim;
                                if (neededLong > cUvs.Length - uvOffset) break;
                                int needed = (int)neededLong;
                                var arr = new Vector4[count];
                                for (int v = 0; v < count; v++)
                                {
                                    int p = uvOffset + v * dim;
                                    arr[v] = new Vector4(
                                        cUvs[p],
                                        dim > 1 ? cUvs[p + 1] : 0f,
                                        dim > 2 ? cUvs[p + 2] : 0f,
                                        dim > 3 ? cUvs[p + 3] : 0f);
                                }
                                SetUVsInternal(ch, arr, dim);
                                uvOffset += needed;
                                compressedApplied = true;
                            }
                        }
                        else
                        {
                            // Legacy UV encoding without m_UVInfo: UV0 (2D), optionally followed by UV1 (2D).
                            if (cUvs.Length >= (long)count * 2)
                            {
                                var uv0 = new Vector4[count];
                                for (int v = 0; v < count; v++)
                                    uv0[v] = new Vector4(cUvs[v * 2], cUvs[v * 2 + 1], 0f, 0f);
                                SetUVsInternal(0, uv0, 2);
                                compressedApplied = true;
                            }
                            if (cUvs.Length >= (long)count * 4)
                            {
                                int baseIdx = count * 2;
                                var uv1 = new Vector4[count];
                                for (int v = 0; v < count; v++)
                                    uv1[v] = new Vector4(cUvs[baseIdx + v * 2], cUvs[baseIdx + v * 2 + 1], 0f, 0f);
                                SetUVsInternal(1, uv1, 2);
                            }
                        }
                    }

                    var cNormals = UnpackFloatVector(compressed.Get("m_Normals"));
                    if (cNormals.Length > 0 && count > 0 && cNormals.Length == (long)count * 2)
                    {
                        var nSigns = UnpackIntVector(compressed.Get("m_NormalSigns"));
                        if (nSigns.Length == count)
                        {
                            var normals = new Vector3[count];
                            for (int i = 0; i < count; i++)
                                normals[i] = ReconstructUnitVector(cNormals[i * 2], cNormals[i * 2 + 1], nSigns[i]);
                            m_Normals = normals;
                            InvalidatePackedChannel(VertexAttribute.Normal);
                            compressedApplied = true;
                        }
                    }

                    var cTangents = UnpackFloatVector(compressed.Get("m_Tangents"));
                    if (cTangents.Length > 0 && count > 0 && cTangents.Length == (long)count * 2)
                    {
                        var tSigns = UnpackIntVector(compressed.Get("m_TangentSigns"));
                        if (tSigns.Length == (long)count * 2)
                        {
                            var tangents = new Vector4[count];
                            for (int i = 0; i < count; i++)
                            {
                                uint zSign = tSigns[i * 2];
                                uint wSign = tSigns[i * 2 + 1];
                                var xyz = ReconstructUnitVector(cTangents[i * 2], cTangents[i * 2 + 1], zSign);
                                tangents[i] = new Vector4(xyz.x, xyz.y, xyz.z, wSign == 0 ? -1f : 1f);
                            }
                            m_Tangents = tangents;
                            InvalidatePackedChannel(VertexAttribute.Tangent);
                            compressedApplied = true;
                        }
                    }

                    var floatColorsNode = compressed.Get("m_FloatColors");
                    bool hasFloatColorsField = floatColorsNode != null && floatColorsNode.Int("m_NumItems") > 0;
                    var cFloatColors = UnpackFloatVector(floatColorsNode);
                    if (cFloatColors.Length > 0 && count > 0 && cFloatColors.Length == (long)count * 4)
                    {
                        float start = floatColorsNode.Float("m_Start");
                        float range = floatColorsNode.Float("m_Range");
                        // Matches Unity 6000.0.71f1: colors whose packed range lies within [0, 1]
                        // decompress as UNorm8 Color32; HDR/negative ranges stay Float32.
                        if (start >= 0f && (start + range) <= 1f)
                        {
                            var cols32 = new Color32[count];
                            for (int i = 0; i < count; i++)
                                cols32[i] = new Color32(
                                    FloatColorToByte(cFloatColors[i * 4]),
                                    FloatColorToByte(cFloatColors[i * 4 + 1]),
                                    FloatColorToByte(cFloatColors[i * 4 + 2]),
                                    FloatColorToByte(cFloatColors[i * 4 + 3]));
                            SetColors32Span(cols32);
                        }
                        else
                        {
                            var cols = new Color[count];
                            for (int i = 0; i < count; i++)
                                cols[i] = new Color(cFloatColors[i * 4], cFloatColors[i * 4 + 1], cFloatColors[i * 4 + 2], cFloatColors[i * 4 + 3]);
                            SetColorsFloatSpan(cols);
                        }
                        compressedApplied = true;
                    }
                    else if (!hasFloatColorsField)
                    {
                        // Legacy Unity 3.5/4.x compressed mesh colors: PackedIntVector of RGBA32.
                        var cLegacyColors = UnpackIntVector(compressed.Get("m_Colors"));
                        if (cLegacyColors.Length > 0 && count > 0 && cLegacyColors.Length == count)
                        {
                            var cols32 = new Color32[count];
                            for (int i = 0; i < count; i++)
                            {
                                uint rgba = cLegacyColors[i];
                                cols32[i] = new Color32(
                                    (byte)(rgba & 0xFFu),
                                    (byte)((rgba >> 8) & 0xFFu),
                                    (byte)((rgba >> 16) & 0xFFu),
                                    (byte)((rgba >> 24) & 0xFFu));
                            }
                            SetColors32Span(cols32);
                            compressedApplied = true;
                        }
                    }

                    var cWeights = UnpackIntVector(compressed.Get("m_Weights"));
                    var cBoneIndices = UnpackIntVector(compressed.Get("m_BoneIndices"));
                    if (cWeights.Length > 0 && cBoneIndices.Length > 0 && count > 0)
                    {
                        const double WeightScale = 31.0;
                        const int WeightSumMax = 31;
                        var bw = new BoneWeight[count];
                        int v = 0, j = 0, sum = 0, bPos = 0;
                        for (int wPos = 0; wPos < cWeights.Length; wPos++)
                        {
                            if (v >= count || bPos >= cBoneIndices.Length) break;
                            int w = (int)cWeights[wPos];
                            int b = (int)cBoneIndices[bPos++];
                            SetBoneSlot(ref bw[v], j, (float)(w / WeightScale), b);
                            j++;
                            sum += w;
                            if (sum >= WeightSumMax)
                            {
                                v++;
                                j = 0;
                                sum = 0;
                            }
                            else if (j == 3)
                            {
                                int bi = bPos < cBoneIndices.Length ? (int)cBoneIndices[bPos++] : 0;
                                SetBoneSlot(ref bw[v], 3, (float)((WeightSumMax - sum) / WeightScale), bi);
                                v++;
                                j = 0;
                                sum = 0;
                            }
                        }
                        SetLegacyBoneWeights(bw);
                        compressedApplied = true;
                    }

                    var cTris = UnpackIntVector(compressed.Get("m_Triangles"));
                    if (cTris.Length > 0) compressedTriangles = cTris;
                }

                if (compressedApplied) m_Layout = null;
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
            if (submeshes.Count == 0 && compressedTriangles != null)
                SetIndicesSpan(0, MemoryMarshal.Cast<uint, int>(compressedTriangles.AsSpan()), MeshTopology.Triangles, true, 0);
            for (int s = 0; s < submeshes.Count; s++)
            {
                var sm = submeshes[s];
                int first = Math.Max(0, sm.Int("firstByte") / indexSize);
                int totalIndices = compressedTriangles != null ? compressedTriangles.Length : indexBytes.Length / indexSize;
                int available = Math.Max(0, totalIndices - first);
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
                else if (compressedTriangles != null)
                {
                    var slice = MemoryMarshal.Cast<uint, int>(compressedTriangles.AsSpan(first, indexCount));
                    SetIndicesSpan(s, slice, topology, box == null, baseVertex);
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
