using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Unbound.Runtime;
using Unbound.SpeedTree;
using UnityEditor;
using UnityEngine.Rendering;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>Unit tests for the SpeedTree 7 (.spm / SRT 07.0.0) reader, wind conversion,
    /// importer defaults, and BillboardRenderer serialization.</summary>
    public class SpeedTree7FileTests
    {
        static byte[] BuildSpm(
            bool hasBillboard = true,
            int[] windOptions = null,
            bool bigEndian = false,
            byte coordSys = 3,
            byte texCoordFlip = 0,
            byte vertexFormat = 0,
            bool indices32Bit = false)
        {
            using var gzMs = new MemoryStream();
            using (var gz = new GZipStream(gzMs, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
            {
                var xml = Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><SpeedTree Version=\"5\"/>");
                gz.Write(xml, 0, xml.Length);
            }
            byte[] gzBytes = gzMs.ToArray();

            using var srt = new MemoryStream();
            var header = new byte[1440];
            Array.Copy(SpeedTree7File.Signature, header, SpeedTree7File.Signature.Length);
            header[16] = (byte)(bigEndian ? 1 : 0);
            header[17] = coordSys;
            header[18] = texCoordFlip;
            // Bounds min/max at +20..+44.
            WriteFloat(header, 20, -1f);
            WriteFloat(header, 24, 0f);
            WriteFloat(header, 28, -2f);
            WriteFloat(header, 32, 3f);
            WriteFloat(header, 36, 10f);
            WriteFloat(header, 40, 4f);
            // Distinct wind values: StrengthResponse=14, DirectionResponse=12, GlobalHeight=50,
            // LeafGroup1.RollMaxScale=0.4, RollingBranchLightingAdjust=0.5, GustStrengthMin=0.25.
            WriteFloat(header, 64 + 0 * 4, 14f);
            WriteFloat(header, 64 + 1 * 4, 12f);
            WriteFloat(header, 64 + 104 * 4, 50f);
            WriteFloat(header, 64 + 106 * 4, 2f); // GlobalDistance[0]
            WriteFloat(header, 64 + 126 * 4, 4f); // BranchLevels[0].Distance[0]
            WriteFloat(header, 64 + 192 * 4, 6f); // LeafGroups[0].RippleDistance[0]
            WriteFloat(header, 64 + (192 + 51) * 4, 0.4f); // LeafGroups[0].RollMaxScale
            WriteFloat(header, 64 + (192 + 52) * 4, 0.1f); // LeafGroups[0].RollMinScale
            WriteFloat(header, 64 + (192 + 53) * 4, 2.5f); // LeafGroups[0].RollSpeed
            WriteFloat(header, 64 + (192 + 54) * 4, 0.7f); // LeafGroups[0].RollSeparation
            WriteFloat(header, 64 + 304 * 4, 8f); // FrondRippleDistance[0]
            WriteFloat(header, 64 + 316 * 4, 0.002f); // RollingNoiseSize
            WriteFloat(header, 64 + 322 * 4, 0.5f); // RollingBranchLightingAdjust
            WriteFloat(header, 64 + 327 * 4, 0.25f); // GustStrengthMin
            if (windOptions != null)
                foreach (int opt in windOptions)
                    header[1396 + opt] = 1;
            WriteFloat(header, 1424, -4f); // BranchWindAnchor.X
            WriteFloat(header, 1428, 2f); // BranchWindAnchor.Y
            WriteFloat(header, 1432, 10f); // BranchWindAnchor.Z
            WriteFloat(header, 1436, 20f); // MaxBranchLevel1Length
            srt.Write(header);

            // String table: 3 strings ("", "Bark.tga", "Bark_Normal.tga").
            string[] strings = { "", "Bark.tga", "Bark_Normal.tga" };
            var encoded = new byte[strings.Length][];
            WriteU32(srt, (uint)strings.Length);
            for (int i = 0; i < strings.Length; i++)
            {
                var raw = Encoding.UTF8.GetBytes(strings[i]);
                int padded = ((raw.Length + 1) + 3) & ~3;
                encoded[i] = new byte[padded];
                Array.Copy(raw, encoded[i], raw.Length);
                WriteU32(srt, 0);
                WriteU32(srt, (uint)padded);
            }
            foreach (var s in encoded) srt.Write(s);

            // 1 collision capsule.
            WriteU32(srt, 1);
            WriteU32(srt, 0);
            WriteU32(srt, 0);
            WriteF32(srt, 0f); WriteF32(srt, 0f); WriteF32(srt, 0f);
            WriteF32(srt, 0f); WriteF32(srt, 10f); WriteF32(srt, 0f);
            WriteF32(srt, 2f);

            // Vertical billboard.
            WriteF32(srt, 40f); // width
            WriteF32(srt, 30f); // top
            WriteF32(srt, -2f); // bottom
            if (hasBillboard)
            {
                WriteU32(srt, 2); // 2 images
                WriteF32(srt, 0.25f); WriteF32(srt, 0.75f); WriteF32(srt, -0.25f); WriteF32(srt, -0.5f);
                WriteF32(srt, 0.5f); WriteF32(srt, 1.0f); WriteF32(srt, 0.5f); WriteF32(srt, -0.5f);
                srt.Write(new byte[] { 1, 0, 0, 0 }); // rotated[0]=true, rotated[1]=false, padded to 4
                WriteU32(srt, 3); // 3 verts
                WriteU32(srt, 3); // 3 indices
                WriteF32(srt, 0f); WriteF32(srt, 0f);
                WriteF32(srt, 1f); WriteF32(srt, 0f);
                WriteF32(srt, 0.5f); WriteF32(srt, 1f);
                WriteU16(srt, 0); WriteU16(srt, 1); WriteU16(srt, 2); WriteU16(srt, 0); // padded to 4
            }
            else
            {
                WriteU32(srt, 0);
                WriteU32(srt, 0);
                WriteU32(srt, 0);
            }

            // Horizontal billboard + custom data (104 bytes).
            srt.Write(new byte[104]);

            // Render states: 1 3D (Branches) + 1 Billboard.
            WriteU32(srt, 1);
            var rs0 = new byte[720];
            WriteUInt(rs0, 8 + 4, 1); // tex[0] = Bark.tga
            WriteUInt(rs0, 16 + 4, 2); // tex[1] = Bark_Normal.tga
            rs0[236] = 1; // Branch
            for (int p = 0; p < 19; p++)
            {
                int b = 465 + p * 13;
                rs0[b] = 255;
                for (int k = 1; k <= 8; k++) rs0[b + k] = 255;
            }
            // prop[0] Position: 3 floats at 0, 4, 8
            SetProp(rs0, SpeedTree7File.PropPosition, vertexFormat, 0, 4, 8);
            // prop[1] Diffuse UV: 2 floats at 12, 16
            SetProp(rs0, SpeedTree7File.PropDiffuseTexCoords, vertexFormat, 12, 16);
            // prop[2] Normal: 3 floats at 20, 24, 28
            SetProp(rs0, SpeedTree7File.PropNormal, vertexFormat, 20, 24, 28);
            rs0[712] = 32; // stride
            srt.Write(rs0);

            var rsBb = new byte[720];
            WriteUInt(rsBb, 8 + 4, 1);
            rsBb[712] = 24;
            srt.Write(rsBb);

            // Geometry: 1 LOD, 1 draw call, 3 verts, 3 indices.
            WriteU32(srt, 0); WriteU32(srt, 0); WriteU32(srt, 0);
            WriteU32(srt, 1); // n_lods
            WriteU32(srt, 1); // lod[0].n_dc
            srt.Write(new byte[20]);
            var dc = new byte[40];
            WriteUInt(dc, 8, 0); // rs_idx
            WriteUInt(dc, 12, 3); // n_verts
            WriteUInt(dc, 24, 3); // n_inds
            dc[28] = (byte)(indices32Bit ? 1 : 0);
            srt.Write(dc);
            // 3 vertices * 32 bytes.
            for (int v = 0; v < 3; v++)
            {
                WriteF32(srt, v); WriteF32(srt, v * 2f); WriteF32(srt, 0f);
                WriteF32(srt, 0.25f); WriteF32(srt, 0.75f);
                WriteF32(srt, 0f); WriteF32(srt, 1f); WriteF32(srt, 0f);
            }
            if (indices32Bit)
            {
                WriteU32(srt, 0); WriteU32(srt, 1); WriteU32(srt, 2);
            }
            else
            {
                WriteU16(srt, 0); WriteU16(srt, 1); WriteU16(srt, 2); WriteU16(srt, 0);
            }

            byte[] srtBody = srt.ToArray();
            ushort chk = SpeedTree7File.Checksum(srtBody);
            var full = new byte[gzBytes.Length + srtBody.Length + 2];
            Array.Copy(gzBytes, 0, full, 0, gzBytes.Length);
            Array.Copy(srtBody, 0, full, gzBytes.Length, srtBody.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(full.AsSpan(full.Length - 2, 2), chk);
            return full;
        }

        static void SetProp(byte[] rs, int prop, byte fmt, params byte[] offsets)
        {
            int b = 465 + prop * 13;
            rs[b] = fmt;
            for (int i = 0; i < offsets.Length; i++)
            {
                rs[b + 1 + i] = (byte)i;
                rs[b + 5 + i] = (byte)i;
                rs[b + 9 + i] = offsets[i];
            }
        }

        static void WriteFloat(byte[] buf, int off, float v) => BinaryPrimitives.WriteSingleLittleEndian(buf.AsSpan(off, 4), v);
        static void WriteUInt(byte[] buf, int off, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(off, 4), v);
        static void WriteU32(Stream s, uint v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32LittleEndian(b, v); s.Write(b); }
        static void WriteU16(Stream s, ushort v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16LittleEndian(b, v); s.Write(b); }
        static void WriteF32(Stream s, float v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteSingleLittleEndian(b, v); s.Write(b); }

        [Fact]
        public void ParsesValidSpmAndExtractsWindBillboardAndGeometry()
        {
            var data = BuildSpm(hasBillboard: true, windOptions: new[] { 0, 16 });
            var file = SpeedTree7File.Read(data);
            Assert.True(file.HasBillboard);
            Assert.Equal(40f, file.Billboard.Width);
            Assert.Equal(30f, file.Billboard.Top);
            Assert.Equal(-2f, file.Billboard.Bottom);
            Assert.Equal(2, file.Billboard.TexCoords.Length);
            Assert.True(file.Billboard.Rotated[0]);
            Assert.False(file.Billboard.Rotated[1]);
            Assert.Single(file.Collisions);
            Assert.Equal(2f, file.Collisions[0].Radius);
            Assert.Single(file.RenderStates);
            Assert.Equal(SpeedTree7File.GeometryKind.Branch, file.RenderStates[0].Kind);
            Assert.Equal("Bark.tga", file.RenderStates[0].Textures[0]);
            Assert.Equal("Bark_Normal.tga", file.RenderStates[0].Textures[1]);
            Assert.Single(file.Lods);
            Assert.Single(file.Lods[0].DrawCalls);
            Assert.Equal(3, file.Lods[0].DrawCalls[0].VertexCount);
            Assert.Equal(new uint[] { 0, 1, 2 }, file.Lods[0].DrawCalls[0].Indices);
            Assert.Equal(4, file.WindConfig.BestWindQuality);

            // 32-bit index buffer support.
            var data32 = BuildSpm(hasBillboard: false, windOptions: new[] { 0, 2 }, indices32Bit: true);
            var file32 = SpeedTree7File.Read(data32);
            Assert.False(file32.HasBillboard);
            Assert.Equal(3, file32.WindConfig.BestWindQuality);
            Assert.Equal(new uint[] { 0, 1, 2 }, file32.Lods[0].DrawCalls[0].Indices);
        }

        [Theory]
        [InlineData(new int[0], 0)]
        [InlineData(new[] { 16 }, 0)]
        [InlineData(new[] { 0 }, 1)]
        [InlineData(new[] { 0, 14 }, 2)]
        [InlineData(new[] { 0, 2 }, 3)]
        [InlineData(new[] { 0, 2, 14 }, 3)]
        [InlineData(new[] { 0, 16 }, 4)]
        [InlineData(new[] { 0, 4, 16 }, 5)]
        public void BestWindQualityMatchesMeasuredPriority(int[] options, int expected)
        {
            var file = SpeedTree7File.Read(BuildSpm(windOptions: options));
            Assert.Equal(expected, file.WindConfig.BestWindQuality);
        }

        [Fact]
        public void WindConfigScalesAnchorAndDividesRollingBranchLightingAdjust()
        {
            var file = SpeedTree7File.Read(BuildSpm(windOptions: new[] { 0, 16 }));
            var cfg = SpeedTreeWindConfig8Factory.From(file.WindConfig, 0.5f);
            Assert.Equal(14f, cfg.StrengthResponse);
            Assert.Equal(12f, cfg.DirectionResponse);
            Assert.Equal(0.25f, cfg.GustStrengthMin);
            Assert.Equal(25f, cfg.GlobalHeight);
            Assert.Equal(1f, cfg.GlobalDistance[0]);
            Assert.Equal(2f, cfg.BranchLevels[0].Distance[0]);
            Assert.Equal(3f, cfg.LeafGroups[0].RippleDistance[0]);
            Assert.Equal(0.4f, cfg.LeafGroups[0].RollMaxScale);
            Assert.Equal(0.1f, cfg.LeafGroups[0].RollMinScale);
            Assert.Equal(2.5f, cfg.LeafGroups[0].RollSpeed);
            Assert.Equal(0.7f, cfg.LeafGroups[0].RollSeparation);
            Assert.Equal(4f, cfg.FrondRippleDistance[0]);
            Assert.Equal(0.002f, cfg.RollingNoiseSize);
            Assert.Equal(1.0f, cfg.RollingBranchLightingAdjust); // 0.5 / 0.5
            Assert.Equal(new Vector3(-2f, 1f, 5f), cfg.BranchWindAnchor);
            Assert.Equal(10f, cfg.MaxBranchLevel1Length);
        }

        [Fact]
        public void RejectsCorruptChecksumInvalidHeaderAndUnmeasuredLayouts()
        {
            var badChk = BuildSpm();
            badChk[^1] ^= 0xff;
            Assert.Throws<FormatException>(() => SpeedTree7File.Read(badChk));
            Assert.Throws<FormatException>(() => SpeedTree7File.Read(Encoding.ASCII.GetBytes("not gzip at all")));
            Assert.Throws<NotSupportedException>(() => SpeedTree7File.Read(BuildSpm(bigEndian: true)));
            Assert.Throws<NotSupportedException>(() => SpeedTree7File.Read(BuildSpm(coordSys: 1)));
            Assert.Throws<NotSupportedException>(() => SpeedTree7File.Read(BuildSpm(texCoordFlip: 1)));
            Assert.Throws<NotSupportedException>(() => SpeedTree7File.Read(BuildSpm(vertexFormat: 1)));
        }

        [Fact]
        public void SpeedTree7ImporterDefaultsToMotionVectorMinusOneAndIsNotV8()
        {
            var importer = (SpeedTreeImporter)AssetImporter.FromMeta(
                "Assets/Trees/Beech.spm",
                "8123456789abcdef0123456789abcdef",
                "SpeedTreeImporter",
                TestYaml.DocumentBody("SpeedTreeImporter:\n  serializedVersion: 6\n  scaleFactor: 0.3048\n  userData: \n"));
            Assert.False(importer.isV8);
            Assert.Equal(-1, importer.MotionVectorMode);
            Assert.Equal("Assets/Trees/Beech Materials", importer.materialFolderPath);
        }

        [Fact]
        public void BillboardRendererKeepsSharedMaterialsNullAndSerializesBillboardRef()
        {
            var go = new GameObject("TreeBillboard");
            var asset = new BillboardAsset { name = "Tree_Billboard", width = 10f, height = 12f, bottom = -1f };
            var shader = ShaderUtil.CreateShaderAsset("Shader \"Test/Billboard\" { SubShader { Pass { } } }");
            var mat = new Material(shader) { name = "BillboardMat" };
            asset.material = mat;
            try
            {
                var br = go.AddComponent<BillboardRenderer>();
                br.billboard = asset;
                Assert.Single(br.sharedMaterials);
                Assert.Null(br.sharedMaterials[0]);
                Assert.Same(mat, br.sharedMaterial);
                Assert.Same(mat, br.DrawnMaterial(0, null));

                var file = new LoadedFile { Guid = "99999999999999999999999999999999", Path = "Assets/Tree.spm", MainObject = go };
                file.Objects[100000] = go;
                file.Objects[400000] = go.transform;
                file.Objects[22700000] = br;
                file.Objects[22600000] = asset;
                string yaml = ImportedPrefabDocuments.Write(file, go);
                Assert.Contains("BillboardRenderer:", yaml);
                Assert.Contains("m_Billboard: {fileID: 22600000, guid: 99999999999999999999999999999999, type: 3}", yaml);
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(asset);
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void SortDrawCallsIsStableOnEqualVertexCounts()
        {
            var draws = new[]
            {
                new SpeedTree7File.DrawCall { RenderStateIndex = 0, VertexCount = 20 },
                new SpeedTree7File.DrawCall { RenderStateIndex = 1, VertexCount = 10 },
                new SpeedTree7File.DrawCall { RenderStateIndex = 2, VertexCount = 10 },
                new SpeedTree7File.DrawCall { RenderStateIndex = 3, VertexCount = 5 },
                new SpeedTree7File.DrawCall { RenderStateIndex = 4, VertexCount = 20 },
            };
            var sorted = SpeedTree7Imports.SortDrawCalls(draws);
            Assert.Equal(new[] { 3, 1, 2, 0, 4 }, Array.ConvertAll(sorted, d => d.RenderStateIndex));
        }

        [Fact]
        public void BuildLoadedFileOmitsNullWindAndUsesMeasuredFileIdRules()
        {
            var root = new GameObject("Tree");
            var mesh = new Mesh { name = "Tree_LOD0" };
            var bb = new BillboardAsset { name = "Tree_Billboard" };
            try
            {
                var legacy = SpeedTree8Imports.BuildLoadedFile(
                    root,
                    new System.Collections.Generic.List<Mesh> { mesh },
                    bb,
                    new System.Collections.Generic.List<(string, Material)>(),
                    wind: null,
                    fileIdType: 0,
                    hashMeshIds: true);
                Assert.Same(root, legacy.Objects[100000]);
                Assert.Same(root.transform, legacy.Objects[400000]);
                Assert.Same(mesh, legacy.Objects[SpeedTree8Imports.MeshFileId]);
                Assert.Same(bb, legacy.Objects[SpeedTree7Imports.BillboardAssetFileId]);
                Assert.False(legacy.Objects.ContainsKey(SpeedTree8Imports.WindFileId));

                var hashed = SpeedTree8Imports.BuildLoadedFile(
                    root,
                    new System.Collections.Generic.List<Mesh> { mesh },
                    bb,
                    new System.Collections.Generic.List<(string, Material)>(),
                    wind: null,
                    fileIdType: 2,
                    hashMeshIds: true);
                long meshId = (long)ScriptedImports.XxHash64(Encoding.UTF8.GetBytes("Type:Mesh->Tree_LOD00"));
                long bbId = (long)ScriptedImports.XxHash64(Encoding.UTF8.GetBytes("Type:BillboardAsset->Tree_Billboard0"));
                Assert.Same(mesh, hashed.Objects[meshId]);
                Assert.Same(bb, hashed.Objects[bbId]);
                Assert.False(hashed.Objects.ContainsKey(SpeedTree8Imports.WindFileId));
            }
            finally
            {
                Object.DestroyImmediate(root);
                Object.DestroyImmediate(mesh);
                Object.DestroyImmediate(bb);
            }
        }

        static void AssertBits(uint expectedHex, float actual) =>
            Assert.Equal(expectedHex, BitConverter.SingleToUInt32Bits(actual));

        /// <summary>SpeedTree 7 wind configs match Unity 6000.0.71f1's serialized m_Config8
        /// bit-for-bit across Broadleaf (feet and inches) and EuropeanBeech.</summary>
        [SpeedTreeSamplesFact]
        public void BroadleafAndBeechWindAssetsMatchUnityEditorValues()
        {
            var broadleaf = SpeedTree7File.Read(SpeedTreeSamples.Read("v7/Broadleaf_Desktop_OptionsOn.spm"));
            var blFeet = SpeedTreeWindConfig8Factory.From(broadleaf.WindConfig, 0.3048f);
            AssertBits(0x41600000u, blFeet.StrengthResponse);
            AssertBits(0x41600000u, blFeet.DirectionResponse);
            AssertBits(0x3fc00000u, blFeet.AnchorDistanceScale);
            AssertBits(0x3f0b175au, blFeet.Oscillation[0][9]);
            AssertBits(0x3fd04ef9u, blFeet.Oscillation[3][9]);
            AssertBits(0x41adfab7u, blFeet.GlobalHeight);
            AssertBits(0x3f800000u, blFeet.GlobalHeightExponent);
            AssertBits(0x3f1a7f3du, blFeet.GlobalDistance[9]);
            AssertBits(0x40411f0cu, blFeet.BranchLevels[0].Distance[9]);
            AssertBits(0x3f67bedcu, blFeet.BranchLevels[1].Distance[9]);
            AssertBits(0x3f1a7f3du, blFeet.LeafGroups[0].RippleDistance[9]);
            AssertBits(0x3d4cccceu, blFeet.LeafGroups[0].TwitchSharpness);
            AssertBits(0x00000000u, blFeet.LeafGroups[0].RollMaxScale);
            AssertBits(0x41f00000u, blFeet.FrondRippleTile);
            AssertBits(0x3a83126fu, blFeet.RollingNoiseSize);
            AssertBits(0x41100000u, blFeet.RollingNoiseTwist);
            AssertBits(0x38003266u, blFeet.RollingBranchFieldMin);
            AssertBits(0x3fd1f948u, blFeet.RollingBranchLightingAdjust);
            AssertBits(0xbf000000u, blFeet.RollingBranchVerticalOffset);
            AssertBits(0x3e800000u, blFeet.GustStrengthMin);
            AssertBits(0x3f0ccccdu, blFeet.GustStrengthMax);
            AssertBits(0xbf8e793cu, blFeet.BranchWindAnchor.x);
            AssertBits(0x3f01f562u, blFeet.BranchWindAnchor.y);
            AssertBits(0x4127cb6bu, blFeet.BranchWindAnchor.z);
            AssertBits(0x40c801a0u, blFeet.MaxBranchLevel1Length);

            var blInches = SpeedTreeWindConfig8Factory.From(broadleaf.WindConfig, 0.0254f);
            AssertBits(0x3fe7f8f4u, blInches.GlobalHeight);
            AssertBits(0x3d4dfefcu, blInches.GlobalDistance[9]);
            AssertBits(0x3e80bf5du, blInches.BranchLevels[0].Distance[9]);
            AssertBits(0x419d7af6u, blInches.RollingBranchLightingAdjust);
            AssertBits(0xbdbdf6fbu, blInches.BranchWindAnchor.x);
            AssertBits(0x3d2d472eu, blInches.BranchWindAnchor.y);
            AssertBits(0x3f5fb9e3u, blInches.BranchWindAnchor.z);
            AssertBits(0x3f05566au, blInches.MaxBranchLevel1Length);

            var beech = SpeedTree7File.Read(SpeedTreeSamples.Read("v7/EU_Beech/EuropeanBeech_Desktop.spm"));
            var beFeet = SpeedTreeWindConfig8Factory.From(beech.WindConfig, 0.3048f);
            AssertBits(0x3f0e147bu, beFeet.Oscillation[0][9]);
            AssertBits(0x4013d70au, beFeet.Oscillation[3][9]);
            AssertBits(0x419b63d5u, beFeet.GlobalHeight);
            AssertBits(0x3fc00000u, beFeet.GlobalHeightExponent);
            AssertBits(0x3f1055d9u, beFeet.GlobalDistance[9]);
            AssertBits(0x3f9a7f3du, beFeet.BranchLevels[0].Distance[9]);
            AssertBits(0x3e7731fbu, beFeet.LeafGroups[0].RippleDistance[9]);
            AssertBits(0x3ca3d70bu, beFeet.LeafGroups[0].TwitchSharpness);
            AssertBits(0x3fd1f948u, beFeet.RollingBranchLightingAdjust);
            AssertBits(0xbd15dc39u, beFeet.BranchWindAnchor.x);
            AssertBits(0xbe0d9314u, beFeet.BranchWindAnchor.y);
            AssertBits(0x4108c455u, beFeet.BranchWindAnchor.z);
            AssertBits(0x40e706d6u, beFeet.MaxBranchLevel1Length);
        }

        [Fact]
        public void BillboardRendererWithEmptySharedMaterialsDrawsBillboardMaterial()
        {
            var go = new GameObject("EmptyMatBillboard");
            var asset = new BillboardAsset { name = "BB", width = 4f, height = 6f, bottom = 0f };
            asset.SetImageTexCoords(new[] { new Vector4(0f, 0f, 1f, 1f) });
            asset.SetVertices(new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(0.5f, 1f) });
            asset.SetIndices(new ushort[] { 0, 1, 2 });
            var shader = ShaderUtil.CreateShaderAsset("Shader \"Test/BillboardDraw\" { SubShader { Pass { } } }");
            var mat = new Material(shader) { name = "BBMat" };
            asset.material = mat;
            try
            {
                var br = go.AddComponent<BillboardRenderer>();
                br.sharedMaterials = Array.Empty<Material>();
                br.billboard = asset;
                Assert.Empty(br.sharedMaterials);
                Assert.Same(mat, br.sharedMaterial);

                var draws = new System.Collections.Generic.List<FrameBuilder.DrawItem>();
                br.CollectDraws(new FrameBuilder.CameraContext { Forward = Vector3.forward }, draws);
                Assert.Single(draws);
                Assert.Same(mat, draws[0].Material);
            }
            finally
            {
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(asset);
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
            }
        }

        sealed class CapturingLogHandler : ILogHandler
        {
            internal readonly System.Collections.Generic.List<string> Messages = new System.Collections.Generic.List<string>();
            public void LogFormat(LogType logType, Object context, string format, params object[] args) =>
                Messages.Add(args == null || args.Length == 0 ? format : string.Format(format, args));
            public void LogException(Exception exception, Object context) => Messages.Add(exception.ToString());
        }

        [Fact]
        public void LodGroupRecalculateBoundsKeepsStubsIgnoredForRotatedOrScaledBillboard()
        {
            const string Notice = "LODGroup.RecalculateBounds of renderers other than mesh renderers";
            var prev = Debug.unityLogger.logHandler;
            var capture = new CapturingLogHandler();
            var asset = new BillboardAsset { name = "BB", width = 10f, height = 10f, bottom = 0f };
            var root = new GameObject("Root");
            var child = new GameObject("BBChild");
            try
            {
                Debug.unityLogger.logHandler = capture;
                Stubs.Forget(Notice);
                var lg = root.AddComponent<LODGroup>();
                child.transform.SetParent(root.transform, false);
                var br = child.AddComponent<BillboardRenderer>();
                br.billboard = asset;
                lg.SetLODs(new[] { new LOD(0.1f, new Renderer[] { br }) });

                // Identity transform: measured, no Stubs.Ignored notice.
                lg.RecalculateBounds();
                Assert.DoesNotContain(capture.Messages, m => m.Contains(Notice));
                Assert.Equal(10f, lg.size);

                // Rotated LODGroup: unmeasured, emits Stubs.Ignored notice loudly.
                root.transform.eulerAngles = new Vector3(0f, 45f, 0f);
                lg.RecalculateBounds();
                Assert.Contains(capture.Messages, m => m.Contains(Notice));
            }
            finally
            {
                Debug.unityLogger.logHandler = prev;
                Stubs.Forget(Notice);
                Object.DestroyImmediate(root);
                Object.DestroyImmediate(asset);
            }
        }

        static SpeedTreeImporter SampleImporter(int unitConversion = 4, float scaleFactor = 0.5f) =>
            (SpeedTreeImporter)AssetImporter.FromMeta(
                "Assets/Trees/Synth.spm",
                "8123456789abcdef0123456789abcdef",
                "SpeedTreeImporter",
                TestYaml.DocumentBody(
                    "SpeedTreeImporter:\n"
                    + "  serializedVersion: 7\n"
                    + "  mainColor: {r: 1, g: 1, b: 1, a: 1}\n"
                    + "  hueVariation: {r: 1, g: 0.5, b: 0, a: 0.1}\n"
                    + "  alphaTestRef: 0.33\n"
                    + "  enableHueVariation: 0\n"
                    + "  enableBumpMapping: 1\n"
                    + "  enableSubsurfaceScattering: 1\n"
                    + "  bestWindQuality: 4\n"
                    + "  selectedWindQuality: 4\n"
                    + "  enableShadowCasting: 1\n"
                    + "  enableShadowReceiving: 1\n"
                    + "  enableLightProbes: 1\n"
                    + "  reflectionProbeEnumValue: 1\n"
                    + "  hasBillboard: 1\n"
                    + "  lODSettings:\n"
                    + "  - enableSettingOverride: 0\n"
                    + "    height: 0.5\n"
                    + "    castShadows: 1\n"
                    + "    receiveShadows: 1\n"
                    + "    useLightProbes: 1\n"
                    + "    reflectionProbeUsage: 1\n"
                    + "    enableBump: 1\n"
                    + "    enableHue: 0\n"
                    + "    enableSubsurface: 1\n"
                    + "    windQuality: 4\n"
                    + "  - enableSettingOverride: 1\n"
                    + "    height: 0.01\n"
                    + "    castShadows: 1\n"
                    + "    receiveShadows: 1\n"
                    + "    useLightProbes: 0\n"
                    + "    reflectionProbeUsage: 0\n"
                    + "    enableBump: 1\n"
                    + "    enableHue: 0\n"
                    + "    enableSubsurface: 1\n"
                    + "    windQuality: 1\n"
                    + "  enableSmoothLODTransition: 1\n"
                    + "  animateCrossFading: 1\n"
                    + "  billboardTransitionCrossFadeWidth: 0.25\n"
                    + "  fadeOutWidth: 0.25\n"
                    + $"  scaleFactor: {scaleFactor.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n"
                    + $"  unitConversionEnumValue: {unitConversion}\n"
                    + "  motionVectorModeEnumValue: -1\n"
                    + "  generateColliders: 1\n"
                    + "  generateRigidbody: 1\n"
                    + "  materialLocation: 1\n"
                    + "  fileIDType: 2\n"
                    + "  userData: \n"));

        [Fact]
        public void SpeedTreeImporterSettersMutateSettingsAndValidateArrayLengths()
        {
            using var _ = TestRelease.Pin("6000.0.71f1");
            var imp = SampleImporter(unitConversion: 4, scaleFactor: 0.5f);
            imp.scaleFactor = 1.75f;
            imp.mainColor = new Color(0.2f, 0.3f, 0.4f, 0.5f);
            imp.hueVariation = new Color(0.6f, 0.7f, 0.8f, 0.9f);
            imp.alphaTestRef = 0.42f;
            imp.enableBumpByDefault = false;
            imp.enableHueByDefault = true;
            imp.enableSubsurfaceByDefault = false;
            imp.castShadowsByDefault = false;
            imp.receiveShadowsByDefault = false;
            imp.useLightProbesByDefault = false;
            imp.reflectionProbeUsagesByDefault = (int)ReflectionProbeUsage.Simple;
            imp.selectedWindQuality = 2;
            imp.generateRigidbody = false;
            imp.generateColliders = false;
            imp.enableSmoothLODTransition = false;
            imp.animateCrossFading = false;
            imp.billboardTransitionCrossFadeWidth = 0.35f;
            imp.fadeOutWidth = 0.45f;
            imp.materialLocation = SpeedTreeImporter.MaterialLocation.External;

            Assert.Equal(1.75f, imp.scaleFactor);
            Assert.Equal(new Color(0.2f, 0.3f, 0.4f, 0.5f), imp.mainColor);
            Assert.Equal(new Color(0.6f, 0.7f, 0.8f, 0.9f), imp.hueVariation);
            Assert.Equal(0.42f, imp.alphaTestRef);
            Assert.False(imp.enableBumpByDefault);
            Assert.True(imp.enableHueByDefault);
            Assert.False(imp.enableSubsurfaceByDefault);
            Assert.False(imp.castShadowsByDefault);
            Assert.False(imp.receiveShadowsByDefault);
            Assert.False(imp.useLightProbesByDefault);
            Assert.Equal((int)ReflectionProbeUsage.Simple, imp.reflectionProbeUsagesByDefault);
            Assert.Equal(2, imp.selectedWindQuality);
            Assert.False(imp.generateRigidbody);
            Assert.False(imp.generateColliders);
            Assert.False(imp.enableSmoothLODTransition);
            Assert.False(imp.animateCrossFading);
            Assert.Equal(0.35f, imp.billboardTransitionCrossFadeWidth);
            Assert.Equal(0.45f, imp.fadeOutWidth);
            Assert.Equal(SpeedTreeImporter.MaterialLocation.External, imp.materialLocation);

            // Per-LOD arrays update in place and validate length.
            imp.LODHeights = new[] { 0.6f, 0.05f };
            imp.enableSettingOverride = new[] { true, false };
            imp.castShadows = new[] { false, true };
            imp.receiveShadows = new[] { false, false };
            imp.useLightProbes = new[] { false, true };
            imp.reflectionProbeUsages = new[] { ReflectionProbeUsage.Off, ReflectionProbeUsage.BlendProbes };
            imp.enableBump = new[] { false, true };
            imp.enableHue = new[] { true, false };
            imp.enableSubsurface = new[] { false, true };
            imp.windQualities = new[] { 1, 3 };
            Assert.Equal(new[] { 0.6f, 0.05f }, imp.LODHeights);
            Assert.Equal(new[] { true, false }, imp.enableSettingOverride);
            Assert.Equal(new[] { false, true }, imp.castShadows);
            Assert.Equal(new[] { false, false }, imp.receiveShadows);
            Assert.Equal(new[] { false, true }, imp.useLightProbes);
            Assert.Equal(new[] { ReflectionProbeUsage.Off, ReflectionProbeUsage.BlendProbes }, imp.reflectionProbeUsages);
            Assert.Equal(new[] { false, true }, imp.enableBump);
            Assert.Equal(new[] { true, false }, imp.enableHue);
            Assert.Equal(new[] { false, true }, imp.enableSubsurface);
            Assert.Equal(new[] { 1, 3 }, imp.windQualities);

            var nullEx = Assert.Throws<ArgumentException>(() => imp.LODHeights = null);
            Assert.Equal("Array size mismatch.", nullEx.Message);
            var shortEx = Assert.Throws<ArgumentException>(() => imp.windQualities = new[] { 1 });
            Assert.Equal("Array size mismatch.", shortEx.Message);

            // Feet unit conversion (1): assigned scaleFactor reads back immediately, then reverts to
            // ImportScale (0.3048) after Reimported(), while selectedWindQuality clamps to bestWindQuality.
            var feet = SampleImporter(unitConversion: 1, scaleFactor: 0.3048f);
            feet.scaleFactor = 2.5f;
            feet.selectedWindQuality = 99;
            Assert.Equal(2.5f, feet.scaleFactor);
            Assert.Equal(99, feet.selectedWindQuality);
            feet.Reimported();
            Assert.Equal(0.3048f, feet.scaleFactor);
            Assert.Equal(4, feet.selectedWindQuality);
            Assert.Equal(4, feet.ImportLevels()[0].WindQuality);
        }

        [Fact]
        public void SpeedTreeImporterSettersStayUnmeasuredOnOtherReleaseFamilies()
        {
            using var _ = TestRelease.Pin(TestRelease.Unmeasured);
            var imp = SampleImporter(unitConversion: 4, scaleFactor: 0.5f);
            imp.scaleFactor = 2.0f;
            imp.alphaTestRef = 0.9f;
            imp.LODHeights = new[] { 0.8f, 0.2f };
            Assert.Equal(0.5f, imp.scaleFactor);
            Assert.Equal(0.33f, imp.alphaTestRef);
            Assert.Equal(new[] { 0.5f, 0.01f }, imp.LODHeights);
        }
    }
}
