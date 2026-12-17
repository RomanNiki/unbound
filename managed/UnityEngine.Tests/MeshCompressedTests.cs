using System;
using System.Collections.Generic;
using System.Text;
using Unbound.Runtime;
using UnityEngine.Rendering;
using Xunit;

namespace UnityEngine.Tests
{
    public class MeshCompressedTests
    {
        static string PackIntsHex(uint[] values, int bitSize)
        {
            if (bitSize <= 0 || values.Length == 0) return string.Empty;
            int totalBits = values.Length * bitSize;
            var bytes = new byte[(totalBits + 7) / 8];
            int bytePos = 0, bitPos = 0;
            uint mask = bitSize == 32 ? uint.MaxValue : ((1u << bitSize) - 1u);
            foreach (uint raw in values)
            {
                uint v = raw & mask;
                int written = 0;
                while (written < bitSize)
                {
                    int take = Math.Min(bitSize - written, 8 - bitPos);
                    uint chunk = (v >> written) & ((1u << take) - 1u);
                    bytes[bytePos] |= (byte)(chunk << bitPos);
                    bitPos += take;
                    written += take;
                    if (bitPos == 8) { bitPos = 0; bytePos++; }
                }
            }
            return Convert.ToHexString(bytes).ToLowerInvariant();
        }

        static (float start, float range, string hex) PackFloats(float[] values, int bitSize)
        {
            float min = float.PositiveInfinity, max = float.NegativeInfinity;
            foreach (float v in values)
            {
                if (v < min) min = v;
                if (v > max) max = v;
            }
            float range = max - min;
            if (bitSize <= 0 || range == 0f)
                return (min, 0f, string.Empty);
            uint mask = bitSize == 32 ? uint.MaxValue : ((1u << bitSize) - 1u);
            var quantized = new uint[values.Length];
            for (int i = 0; i < values.Length; i++)
            {
                double t = (values[i] - (double)min) / range;
                quantized[i] = (uint)Math.Clamp(Math.Round(t * mask), 0, mask);
            }
            return (min, range, PackIntsHex(quantized, bitSize));
        }

        [Fact]
        public void CompressedMeshDecompressesVerticesNormalsTangentsUvsColorsWeightsAndSubmeshes()
        {
            // 4 vertices forming two triangles across two submeshes.
            var expectedVerts = new[]
            {
                new Vector3(-1f, 0f, 2f),
                new Vector3(3f, 0f, 2f),
                new Vector3(3f, 4f, -1f),
                new Vector3(-1f, 4f, -1f),
            };
            var vertFlat = new float[expectedVerts.Length * 3];
            for (int i = 0; i < expectedVerts.Length; i++)
            {
                vertFlat[i * 3] = expectedVerts[i].x;
                vertFlat[i * 3 + 1] = expectedVerts[i].y;
                vertFlat[i * 3 + 2] = expectedVerts[i].z;
            }
            var pv = PackFloats(vertFlat, 16);

            // UV0 (2D) and UV2 (3D) encoded via m_UVInfo:
            // nibble 0 (UV0): present(4) | (dim-1=1) = 5
            // nibble 2 (UV2): present(4) | (dim-1=2) = 6 -> shifted by 8 bits
            uint uvInfo = 5u | (6u << 8);
            var uvFlat = new float[]
            {
                // UV0 (4 * 2)
                0f, 0f,  1f, 0f,  1f, 1f,  0f, 1f,
                // UV2 (4 * 3)
                0.1f, 0.2f, 0.3f,  0.4f, 0.5f, 0.6f,  0.7f, 0.8f, 0.9f,  0.25f, 0.5f, 0.75f,
            };
            var puv = PackFloats(uvFlat, 12);

            // Normals: positive Z, negative Z, pure X (z=0), and slight overshoot x^2+y^2>1 to test normalization.
            var normXY = new float[] { 0f, 0f,  0.6f, 0f,  1f, 0f,  0.8f, 0.8f };
            var normSigns = new uint[] { 1, 0, 1, 1 };
            var pn = PackFloats(normXY, 14);
            var pns = PackIntsHex(normSigns, 1);

            // Tangents: 4 combinations of (zSign, wSign).
            var tanXY = new float[] { 0f, 0f,  0f, 0f,  0.6f, 0f,  0.6f, 0f };
            var tanSigns = new uint[] { 1, 1,  1, 0,  0, 1,  0, 0 };
            var pt = PackFloats(tanXY, 14);
            var pts = PackIntsHex(tanSigns, 1);

            // Float colors.
            var colorFlat = new float[]
            {
                1f, 0f, 0f, 1f,
                0f, 1f, 0f, 0.5f,
                0f, 0f, 1f, 0.25f,
                0.5f, 0.5f, 0.5f, 1f,
            };
            var pc = PackFloats(colorFlat, 10);

            // Skin weights (out of 31):
            // v0: 1 bone (31) -> b=2
            // v1: 2 bones (20, 11) -> b=1, 3
            // v2: 3 bones (10, 10, 11) -> b=0, 2, 4
            // v3: 4 bones (8, 7, 6 + implicit 10) -> b=1, 2, 3, 5
            var weights = new uint[] { 31, 20, 11, 10, 10, 11, 8, 7, 6 };
            var boneIndices = new uint[] { 2, 1, 3, 0, 2, 4, 1, 2, 3, 5 };
            var pw = PackIntsHex(weights, 5);
            var pb = PackIntsHex(boneIndices, 4);

            // Triangle indices across 2 submeshes: [0,1,2] and [0,2,3].
            var tris = new uint[] { 0, 1, 2, 0, 2, 3 };
            var ptri = PackIntsHex(tris, 3);

            string yaml = $@"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!43 &4300000
Mesh:
  m_ObjectHideFlags: 0
  m_Name: CompressedQuad
  serializedVersion: 11
  m_SubMeshes:
  - serializedVersion: 2
    firstByte: 0
    indexCount: 3
    topology: 0
    baseVertex: 0
    firstVertex: 0
    vertexCount: 3
  - serializedVersion: 2
    firstByte: 6
    indexCount: 3
    topology: 0
    baseVertex: 0
    firstVertex: 0
    vertexCount: 4
  m_MeshCompression: 2
  m_IsReadable: 1
  m_IndexFormat: 0
  m_IndexBuffer:
  m_VertexData:
    serializedVersion: 3
    m_VertexCount: 0
    m_Channels: []
    m_DataSize: 0
    _typelessdata:
  m_CompressedMesh:
    m_Vertices:
      m_NumItems: {vertFlat.Length}
      m_Range: {pv.range:R}
      m_Start: {pv.start:R}
      m_Data: {pv.hex}
      m_BitSize: 16
    m_UV:
      m_NumItems: {uvFlat.Length}
      m_Range: {puv.range:R}
      m_Start: {puv.start:R}
      m_Data: {puv.hex}
      m_BitSize: 12
    m_Normals:
      m_NumItems: {normXY.Length}
      m_Range: {pn.range:R}
      m_Start: {pn.start:R}
      m_Data: {pn.hex}
      m_BitSize: 14
    m_Tangents:
      m_NumItems: {tanXY.Length}
      m_Range: {pt.range:R}
      m_Start: {pt.start:R}
      m_Data: {pt.hex}
      m_BitSize: 14
    m_Weights:
      m_NumItems: {weights.Length}
      m_Data: {pw}
      m_BitSize: 5
    m_NormalSigns:
      m_NumItems: {normSigns.Length}
      m_Data: {pns}
      m_BitSize: 1
    m_TangentSigns:
      m_NumItems: {tanSigns.Length}
      m_Data: {pts}
      m_BitSize: 1
    m_FloatColors:
      m_NumItems: {colorFlat.Length}
      m_Range: {pc.range:R}
      m_Start: {pc.start:R}
      m_Data: {pc.hex}
      m_BitSize: 10
    m_BoneIndices:
      m_NumItems: {boneIndices.Length}
      m_Data: {pb}
      m_BitSize: 4
    m_Triangles:
      m_NumItems: {tris.Length}
      m_Data: {ptri}
      m_BitSize: 3
    m_UVInfo: {uvInfo}
  m_LocalAABB:
    m_Center: {{x: 1, y: 2, z: 0.5}}
    m_Extent: {{x: 2, y: 2, z: 1.5}}
";
            var mesh = new Mesh();
            try
            {
                mesh.ReadSerialized(TestYaml.DocumentBody(yaml), new NullResolver());

                Assert.Equal(4, mesh.vertexCount);
                var verts = mesh.vertices;
                for (int i = 0; i < expectedVerts.Length; i++)
                {
                    Assert.InRange(MathF.Abs(verts[i].x - expectedVerts[i].x), 0f, 1e-3f);
                    Assert.InRange(MathF.Abs(verts[i].y - expectedVerts[i].y), 0f, 1e-3f);
                    Assert.InRange(MathF.Abs(verts[i].z - expectedVerts[i].z), 0f, 1e-3f);
                }

                // UV0 (2D) & UV2 (3D), UV1 absent.
                var uv0 = new List<Vector2>();
                mesh.GetUVs(0, uv0);
                Assert.Equal(4, uv0.Count);
                Assert.InRange(MathF.Abs(uv0[2].x - 1f), 0f, 1e-3f);
                Assert.InRange(MathF.Abs(uv0[2].y - 1f), 0f, 1e-3f);

                var uv1 = new List<Vector2>();
                mesh.GetUVs(1, uv1);
                Assert.Empty(uv1);

                var uv2 = new List<Vector3>();
                mesh.GetUVs(2, uv2);
                Assert.Equal(4, uv2.Count);
                Assert.InRange(MathF.Abs(uv2[3].x - 0.25f), 0f, 1e-3f);
                Assert.InRange(MathF.Abs(uv2[3].y - 0.5f), 0f, 1e-3f);
                Assert.InRange(MathF.Abs(uv2[3].z - 0.75f), 0f, 1e-3f);

                // Normals.
                var normals = mesh.normals;
                Assert.Equal(4, normals.Length);
                Assert.InRange(MathF.Abs(normals[0].z - 1f), 0f, 1e-3f);
                Assert.InRange(MathF.Abs(normals[1].x - 0.6f), 0f, 1e-3f);
                Assert.InRange(MathF.Abs(normals[1].z - (-0.8f)), 0f, 1e-3f);
                // Overshoot (0.8, 0.8) -> normalized to (0.7071, 0.7071, 0).
                Assert.InRange(MathF.Abs(normals[3].x - MathF.Sqrt(0.5f)), 0f, 1e-3f);
                Assert.InRange(MathF.Abs(normals[3].y - MathF.Sqrt(0.5f)), 0f, 1e-3f);
                Assert.InRange(MathF.Abs(normals[3].z), 0f, 1e-3f);

                // Tangents.
                var tangents = mesh.tangents;
                Assert.Equal(4, tangents.Length);
                Assert.Equal(1f, tangents[0].w);
                Assert.InRange(MathF.Abs(tangents[0].z - 1f), 0f, 1e-3f);
                Assert.Equal(-1f, tangents[1].w);
                Assert.InRange(MathF.Abs(tangents[1].z - 1f), 0f, 1e-3f);
                Assert.Equal(1f, tangents[2].w);
                Assert.InRange(MathF.Abs(tangents[2].z - (-0.8f)), 0f, 1e-3f);
                Assert.Equal(-1f, tangents[3].w);
                Assert.InRange(MathF.Abs(tangents[3].z - (-0.8f)), 0f, 1e-3f);

                // Colors.
                var colors = mesh.colors;
                Assert.Equal(4, colors.Length);
                Assert.InRange(MathF.Abs(colors[1].g - 1f), 0f, 2e-3f);
                Assert.InRange(MathF.Abs(colors[1].a - 0.5f), 0f, 2e-3f);

                // Bone weights (1, 2, 3, and implicit 4th weight).
                var bw = mesh.boneWeights;
                Assert.Equal(4, bw.Length);
                Assert.Equal(2, bw[0].boneIndex0);
                Assert.InRange(MathF.Abs(bw[0].weight0 - 1f), 0f, 1e-5f);
                Assert.Equal(0f, bw[0].weight1);

                Assert.Equal(1, bw[1].boneIndex0);
                Assert.Equal(3, bw[1].boneIndex1);
                Assert.InRange(MathF.Abs(bw[1].weight0 - 20f / 31f), 0f, 1e-5f);
                Assert.InRange(MathF.Abs(bw[1].weight1 - 11f / 31f), 0f, 1e-5f);
                Assert.Equal(0f, bw[1].weight2);

                Assert.Equal(4, bw[2].boneIndex2);
                Assert.InRange(MathF.Abs(bw[2].weight2 - 11f / 31f), 0f, 1e-5f);
                Assert.Equal(0f, bw[2].weight3);

                Assert.Equal(5, bw[3].boneIndex3);
                Assert.InRange(MathF.Abs(bw[3].weight0 - 8f / 31f), 0f, 1e-5f);
                Assert.InRange(MathF.Abs(bw[3].weight1 - 7f / 31f), 0f, 1e-5f);
                Assert.InRange(MathF.Abs(bw[3].weight2 - 6f / 31f), 0f, 1e-5f);
                Assert.InRange(MathF.Abs(bw[3].weight3 - 10f / 31f), 0f, 1e-5f);

                // Submeshes & indices.
                Assert.Equal(2, mesh.subMeshCount);
                Assert.Equal(new[] { 0, 1, 2 }, mesh.GetIndices(0));
                Assert.Equal(new[] { 0, 2, 3 }, mesh.GetIndices(1));
            }
            finally { Object.DestroyImmediate(mesh); }
        }

        [Fact]
        public void CompressedMeshHandlesZeroBitSizeAndLegacyUvInfoZero()
        {
            // BitSize == 0 float vector should fill every item with m_Start.
            // m_UVInfo == 0 with 4*vertexCount UV items should populate UV0 and UV1.
            var uvFlat = new float[]
            {
                0f, 0f,  1f, 0f,  0f, 1f,
                0.2f, 0.3f,  0.4f, 0.5f,  0.6f, 0.7f,
            };
            var puv = PackFloats(uvFlat, 10);
            var ptri = PackIntsHex(new uint[] { 0, 1, 2 }, 2);

            string yaml = $@"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!43 &4300000
Mesh:
  m_Name: LegacyCompressedUv
  m_SubMeshes:
  - firstByte: 0
    indexCount: 3
    topology: 0
    baseVertex: 0
  m_MeshCompression: 1
  m_IsReadable: 1
  m_IndexFormat: 0
  m_IndexBuffer:
  m_VertexData:
    m_VertexCount: 0
    m_Channels: []
    m_DataSize: 0
    _typelessdata:
  m_CompressedMesh:
    m_Vertices:
      m_NumItems: 9
      m_Range: 0
      m_Start: 2.5
      m_Data:
      m_BitSize: 0
    m_UV:
      m_NumItems: {uvFlat.Length}
      m_Range: {puv.range:R}
      m_Start: {puv.start:R}
      m_Data: {puv.hex}
      m_BitSize: 10
    m_Triangles:
      m_NumItems: 3
      m_Data: {ptri}
      m_BitSize: 2
    m_UVInfo: 0
";
            var mesh = new Mesh();
            try
            {
                mesh.ReadSerialized(TestYaml.DocumentBody(yaml), new NullResolver());
                Assert.Equal(3, mesh.vertexCount);
                foreach (var v in mesh.vertices)
                    Assert.Equal(new Vector3(2.5f, 2.5f, 2.5f), v);
                var uv0 = new List<Vector2>();
                var uv1 = new List<Vector2>();
                mesh.GetUVs(0, uv0);
                mesh.GetUVs(1, uv1);
                Assert.Equal(3, uv0.Count);
                Assert.Equal(3, uv1.Count);
                Assert.InRange(MathF.Abs(uv1[2].x - 0.6f), 0f, 2e-3f);
                Assert.InRange(MathF.Abs(uv1[2].y - 0.7f), 0f, 2e-3f);
                Assert.Equal(new[] { 0, 1, 2 }, mesh.GetIndices(0));
            }
            finally { Object.DestroyImmediate(mesh); }
        }
    }
}
