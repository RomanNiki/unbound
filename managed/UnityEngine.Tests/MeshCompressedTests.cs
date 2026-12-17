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

        [Fact]
        public void CompressedMeshMatchesUnity6000StaticColorsFormatMultiUvUInt32AndSkinned()
        {
            // Real Unity 6000.0.71f1 Medium-compressed static mesh: [0, 1] colors must decode as UNorm8 Color32,
            // UV0/UV1/UV2(3D)/UV4(2D)/UV7(4D) must decode with exact dimensions, and multi-submesh baseVertex preserved.
            string staticMedYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!43 &4300000
Mesh:
  m_Name: Static_Med
  serializedVersion: 11
  m_SubMeshes:
  - serializedVersion: 2
    firstByte: 0
    indexCount: 6
    topology: 0
    baseVertex: 0
    firstVertex: 0
    vertexCount: 4
  - serializedVersion: 2
    firstByte: 12
    indexCount: 3
    topology: 0
    baseVertex: 3
    firstVertex: 0
    vertexCount: 3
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
      m_NumItems: 18
      m_Range: 6.25
      m_Start: -2
      m_Data: b81eeb5151b847e1703de17a8fc2ffff7b140000cccc333366665c8f09d71e850000295c
      m_BitSize: 16
    m_UV:
      m_NumItems: 78
      m_Range: 24
      m_Start: 0
      m_Data: 000000405501005055a82a0000aa0aab8255415500809008880868064404ab829901ef8088d04c480444049a0989808880664044b02a9819f00e8808cd84aac0aa0080d04c4804ac0a3403338388c0aa0200525551d50080aa4aaa2a0058554d550700ac2a561556150090aa8aaa06005455525501c0aa6aaa3a0060555155f9ffacaaaa6affbf556555f5ff9baaaeaaffff03
      m_BitSize: 15
    m_Normals:
      m_NumItems: 12
      m_Range: 2
      m_Start: -1
      m_Data: 8080cc80ff8059b380004040
      m_BitSize: 8
    m_Tangents:
      m_NumItems: 12
      m_Range: 1
      m_Start: 0
      m_Data: 0000000099009900ff0000ff
      m_BitSize: 8
    m_Weights:
      m_NumItems: 0
      m_Data:
      m_BitSize: 0
    m_NormalSigns:
      m_NumItems: 6
      m_Data: 09
      m_BitSize: 1
    m_TangentSigns:
      m_NumItems: 12
      m_Data: 2702
      m_BitSize: 1
    m_FloatColors:
      m_NumItems: 24
      m_Range: 1
      m_Start: 0
      m_Data: 3f00fcc00f8000f0432008fe463ebd7293fd
      m_BitSize: 6
    m_BoneIndices:
      m_NumItems: 0
      m_Data:
      m_BitSize: 0
    m_Triangles:
      m_NumItems: 9
      m_Data: 244e02
      m_BitSize: 2
    m_UVInfo: 1879377493
";
            var mesh = new Mesh();
            try
            {
                mesh.ReadSerialized(TestYaml.DocumentBody(staticMedYaml), new NullResolver());
                Assert.Equal(6, mesh.vertexCount);
                Assert.Equal(VertexAttributeFormat.UNorm8, mesh.GetVertexAttributeFormat(VertexAttribute.Color));
                var c32 = mesh.colors32;
                Assert.Equal(new Color32(0, 255, 0, 130), c32[1]);
                Assert.Equal(new Color32(24, 231, 77, 190), c32[4]);
                Assert.Equal(new Color32(202, 53, 101, 255), c32[5]);

                Assert.Equal(2, mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord4));
                Assert.Equal(4, mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord7));
                var uv4 = new List<Vector2>();
                var uv7 = new List<Vector4>();
                mesh.GetUVs(4, uv4);
                mesh.GetUVs(7, uv7);
                Assert.Equal(6, uv4.Count);
                Assert.Equal(6, uv7.Count);
                Assert.InRange(MathF.Abs(uv4[5].x - 12.000366f), 0f, 1e-4f);
                Assert.InRange(MathF.Abs(uv7[5].w - 24f), 0f, 1e-4f);

                Assert.Equal(2, mesh.subMeshCount);
                Assert.Equal(new[] { 0, 1, 2, 0, 2, 3 }, mesh.GetIndices(0, false));
                Assert.Equal(new[] { 0, 1, 2 }, mesh.GetIndices(1, false));
                Assert.Equal(3, mesh.GetSubMesh(1).baseVertex);
            }
            finally { Object.DestroyImmediate(mesh); }

            // HDR m_FloatColors (m_Start < 0 or m_Start + m_Range > 1) must stay Float32.
            string hdrYaml = staticMedYaml
                .Replace("m_Name: Static_Med", "m_Name: HdrColor_Med")
                .Replace("m_IndexFormat: 0", "m_IndexFormat: 1")
                .Replace("firstByte: 12", "firstByte: 24")
                .Replace("m_Range: 1\n      m_Start: 0\n      m_Data: 3f00fcc00f8000f0432008fe463ebd7293fd",
                         "m_Range: 2.25\n      m_Start: -0.25\n      m_Data: f1718c805a55c7f13b55558d0af8705d238d");
            var hdr = new Mesh();
            try
            {
                hdr.ReadSerialized(TestYaml.DocumentBody(hdrYaml), new NullResolver());
                Assert.Equal(IndexFormat.UInt32, hdr.indexFormat);
                Assert.Equal(VertexAttributeFormat.Float32, hdr.GetVertexAttributeFormat(VertexAttribute.Color));
                var cols = hdr.colors;
                Assert.InRange(MathF.Abs(cols[0].r - 1.5f), 0f, 1e-5f);
                Assert.InRange(MathF.Abs(cols[1].r - (-0.25f)), 0f, 1e-5f);
                Assert.InRange(MathF.Abs(cols[2].b - 2.0f), 0f, 1e-5f);
                Assert.Equal(new[] { 0, 1, 2 }, hdr.GetIndices(1, false));
            }
            finally { Object.DestroyImmediate(hdr); }

            // Real Unity 6000.0.71f1 compressed skinned mesh.
            string skinYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!43 &4300000
Mesh:
  m_Name: Skinned_Med
  serializedVersion: 11
  m_SubMeshes:
  - serializedVersion: 2
    firstByte: 0
    indexCount: 9
    topology: 0
    baseVertex: 0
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
      m_NumItems: 18
      m_Range: 1
      m_Start: 0
      m_Data: 000000000000ffff00000000ffffffff00000000ffff000000000000ffffffffffffffff
      m_BitSize: 16
    m_Weights:
      m_NumItems: 14
      m_Data: 9fae970e4be69ce303
      m_BitSize: 5
    m_BoneIndices:
      m_NumItems: 16
      m_Data: 220c404e10454e650008
      m_BitSize: 5
    m_Triangles:
      m_NumItems: 9
      m_Data: 88a08905
      m_BitSize: 3
    m_UVInfo: 0
";
            var skinned = new Mesh();
            try
            {
                skinned.ReadSerialized(TestYaml.DocumentBody(skinYaml), new NullResolver());
                var bw = skinned.boneWeights;
                Assert.Equal(6, bw.Length);
                Assert.Equal(2, bw[0].boneIndex0);
                Assert.InRange(MathF.Abs(bw[0].weight0 - 1f), 0f, 1e-6f);
                Assert.Equal(18, bw[3].boneIndex3);
                Assert.InRange(MathF.Abs(bw[3].weight3 - 4f / 31f), 0f, 1e-6f);
                Assert.Equal(19, bw[4].boneIndex0);
                Assert.InRange(MathF.Abs(bw[4].weight3 - 10f / 31f), 0f, 1e-6f);
                Assert.Equal(1, bw[5].boneIndex1);
                Assert.InRange(MathF.Abs(bw[5].weight1 - 1f / 31f), 0f, 1e-6f);
            }
            finally { Object.DestroyImmediate(skinned); }
        }

        [Fact]
        public void CompressedMeshDecodesLegacyRgba32ColorsAndHardensEdgeCases()
        {
            // Legacy Unity 3.5/4.x PackedIntVector RGBA32 colors + 1D UV + no m_SubMeshes.
            string legacyColorHex = PackIntsHex(new uint[] { 0xFF_33_66_CCu, 0x80_00_FF_11u, 0x40_AA_55_00u }, 32);
            var puv = PackFloats(new[] { 0.25f, 0.5f, 0.75f }, 8);
            // m_UVInfo: UV0 present (4) | (dim-1=0) = 4 (1D UV).
            string yaml = $@"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!43 &4300000
Mesh:
  m_Name: LegacyColorsAnd1DUv
  m_MeshCompression: 1
  m_IsReadable: 1
  m_IndexFormat: 0
  m_CompressedMesh:
    m_Vertices:
      m_NumItems: 9
      m_Range: 0
      m_Start: 0
      m_Data:
      m_BitSize: 0
    m_UV:
      m_NumItems: 3
      m_Range: {puv.range:R}
      m_Start: {puv.start:R}
      m_Data: {puv.hex}
      m_BitSize: 8
    m_Colors:
      m_NumItems: 3
      m_Data: {legacyColorHex}
      m_BitSize: 32
    m_Weights:
      m_NumItems: 1
      m_Data: 1f
      m_BitSize: 5
    m_BoneIndices:
      m_NumItems: 1
      m_Data: 07
      m_BitSize: 4
    m_Triangles:
      m_NumItems: 3
      m_Data: 24
      m_BitSize: 2
    m_UVInfo: 4
";
            var mesh = new Mesh();
            try
            {
                mesh.ReadSerialized(TestYaml.DocumentBody(yaml), new NullResolver());
                Assert.Equal(3, mesh.vertexCount);
                Assert.Equal(VertexAttributeFormat.UNorm8, mesh.GetVertexAttributeFormat(VertexAttribute.Color));
                var c32 = mesh.colors32;
                Assert.Equal(new Color32(0xCC, 0x66, 0x33, 0xFF), c32[0]);
                Assert.Equal(new Color32(0x11, 0xFF, 0x00, 0x80), c32[1]);
                Assert.Equal(new Color32(0x00, 0x55, 0xAA, 0x40), c32[2]);
                Assert.Equal(1, mesh.GetVertexAttributeDimension(VertexAttribute.TexCoord0));
                Assert.Equal(new[] { 0, 1, 2 }, mesh.GetIndices(0));
                // Truncated m_Weights leaves vertices 1 and 2 zeroed rather than setting weight3 = 1.
                var bw = mesh.boneWeights;
                Assert.Equal(7, bw[0].boneIndex0);
                Assert.Equal(1f, bw[0].weight0);
                Assert.Equal(0f, bw[1].weight3);
                Assert.Equal(0f, bw[2].weight3);
            }
            finally { Object.DestroyImmediate(mesh); }

            // Corrupt/truncated packed vector must not throw or allocate huge buffers.
            string truncatedYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!43 &4300000
Mesh:
  m_Name: TruncatedMesh
  m_CompressedMesh:
    m_Vertices:
      m_NumItems: 9000000
      m_Range: 1
      m_Start: 0
      m_Data: 00
      m_BitSize: 16
";
            var truncated = new Mesh();
            try
            {
                truncated.ReadSerialized(TestYaml.DocumentBody(truncatedYaml), new NullResolver());
                Assert.Equal(0, truncated.vertexCount);
            }
            finally { Object.DestroyImmediate(truncated); }

            // Huge constant-vector m_NumItems with m_BitSize: 0 must be rejected without OOM.
            string hugeConstYaml = @"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!43 &4300000
Mesh:
  m_Name: HugeConstMesh
  m_CompressedMesh:
    m_Vertices:
      m_NumItems: 1000000000
      m_Range: 0
      m_Start: 0
      m_Data:
      m_BitSize: 0
";
            var hugeConst = new Mesh();
            try
            {
                hugeConst.ReadSerialized(TestYaml.DocumentBody(hugeConstYaml), new NullResolver());
                Assert.Equal(0, hugeConst.vertexCount);
            }
            finally { Object.DestroyImmediate(hugeConst); }

            // When both m_FloatColors and legacy m_Colors exist, m_FloatColors takes precedence.
            string bothColorsYaml = $@"%YAML 1.1
%TAG !u! tag:unity3d.com,2011:
--- !u!43 &4300000
Mesh:
  m_Name: FloatColorsPrecedence
  m_CompressedMesh:
    m_Vertices:
      m_NumItems: 3
      m_Range: 0
      m_Start: 0
      m_Data:
      m_BitSize: 0
    m_FloatColors:
      m_NumItems: 4
      m_Range: 0
      m_Start: 0.5
      m_Data:
      m_BitSize: 0
    m_Colors:
      m_NumItems: 1
      m_Data: {PackIntsHex(new uint[] { 0xFF_00_00_FFu }, 32)}
      m_BitSize: 32
";
            var both = new Mesh();
            try
            {
                both.ReadSerialized(TestYaml.DocumentBody(bothColorsYaml), new NullResolver());
                Assert.Equal(new Color32(128, 128, 128, 128), both.colors32[0]);
            }
            finally { Object.DestroyImmediate(both); }
        }
    }
}
