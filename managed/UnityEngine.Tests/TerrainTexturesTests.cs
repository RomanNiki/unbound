using System;
using System.Collections.Generic;
using System.Reflection;
using Unbound.Runtime;
using UnityEngine.Experimental.Rendering;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>TerrainData.heightmapTexture and TerrainData.holesTexture as measured on Unity
    /// 6000.0.71f1 (tests/projects/terraintextures).</summary>
    public class TerrainTexturesTests
    {
        sealed class CapturingLogHandler : ILogHandler
        {
            public readonly List<(LogType Type, string Message)> Entries = new List<(LogType, string)>();
            public void LogFormat(LogType logType, Object context, string format, params object[] args) =>
                Entries.Add((logType, args != null && args.Length > 0 ? string.Format(format, args) : format));
            public void LogException(Exception exception, Object context) =>
                Entries.Add((LogType.Exception, exception.ToString()));
        }

        [Fact]
        public void DefaultTexturesMatchMeasuredDescriptorsAndPreserveActiveTarget()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var td = new TerrainData();
            var target = new RenderTexture(4, 4, 0);
            var previous = RenderTexture.active;
            try
            {
                RenderTexture.active = target;

                var hm = td.heightmapTexture;
                Assert.NotNull(hm);
                Assert.Same(hm, td.heightmapTexture);
                Assert.Equal("TerrainHeightMap", hm.name);
                Assert.Equal((33, 33), (hm.width, hm.height));
                Assert.Equal(GraphicsFormat.R16_UNorm, hm.graphicsFormat);
                Assert.Equal(RenderTextureFormat.R16, hm.format);
                Assert.Equal(GraphicsFormat.None, hm.depthStencilFormat);
                Assert.Equal(0, hm.depth);
                Assert.Equal(1, hm.antiAliasing);
                Assert.False(hm.sRGB);
                Assert.False(hm.useMipMap);
                Assert.True(hm.autoGenerateMips);
                Assert.Equal(1, hm.mipmapCount);
                Assert.Equal(FilterMode.Bilinear, hm.filterMode);
                Assert.Equal(TextureWrapMode.Clamp, hm.wrapMode);
                Assert.Equal(1, hm.anisoLevel);
                Assert.Equal(0f, hm.mipMapBias);
                Assert.False(hm.enableRandomWrite);
                Assert.True(hm.IsCreated());
                Assert.Equal((HideFlags)125, hm.hideFlags);

                Assert.False(td.IsHolesTextureCompressed());
                var holes = Assert.IsType<RenderTexture>(td.holesTexture);
                Assert.Same(holes, td.holesTexture);
                Assert.Same(holes, td.GetHolesTexture());
                Assert.Same(holes, td.holesRenderTexture);
                Assert.Equal("TerrainHolesMap", holes.name);
                Assert.Equal((32, 32), (holes.width, holes.height));
                Assert.Equal(GraphicsFormat.R8_UNorm, holes.graphicsFormat);
                Assert.Equal(RenderTextureFormat.R8, holes.format);
                Assert.Equal(GraphicsFormat.None, holes.depthStencilFormat);
                Assert.Equal(0, holes.depth);
                Assert.Equal(1, holes.antiAliasing);
                Assert.False(holes.sRGB);
                Assert.False(holes.useMipMap);
                Assert.True(holes.autoGenerateMips);
                Assert.Equal(1, holes.mipmapCount);
                Assert.Equal(FilterMode.Point, holes.filterMode);
                Assert.Equal(TextureWrapMode.Clamp, holes.wrapMode);
                Assert.Equal(1, holes.anisoLevel);
                Assert.Equal(0f, holes.mipMapBias);
                Assert.False(holes.enableRandomWrite);
                Assert.True(holes.IsCreated());
                Assert.Equal((HideFlags)125, holes.hideFlags);

                Assert.Same(target, RenderTexture.active);
            }
            finally
            {
                RenderTexture.active = previous;
                Object.DestroyImmediate(target);
                Object.DestroyImmediate(td);
            }
        }

        [Fact]
        public void SetHeightsRoundsHalfwayValuesUpOnMeasuredRelease()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var td = new TerrainData();
            try
            {
                td.SetHeights(0, 0, new float[,]
                {
                    { 0.25f, 0.5f, 0.75f, 1.0f },
                    { 0.5f / 32766f, float.NaN, -1f, 2f },
                });
                Assert.Equal(8192, td.RawHeight(0, 0));
                Assert.Equal(16383, td.RawHeight(1, 0));
                Assert.Equal(24575, td.RawHeight(2, 0));
                Assert.Equal(32766, td.RawHeight(3, 0));
                Assert.Equal(1, td.RawHeight(0, 1));
                Assert.Equal(0, td.RawHeight(1, 1));
                Assert.Equal(0, td.RawHeight(2, 1));
                Assert.Equal(32766, td.RawHeight(3, 1));
            }
            finally
            {
                Object.DestroyImmediate(td);
            }
        }

        [Fact]
        public void MutationsRecreateTexturesWhileSyncAndCompressionTogglePreserveThem()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var td = new TerrainData();
            RenderTexture hmLast = null;
            Texture holesLast = null;
            try
            {
                int tex2dBefore = LiveTexture2DCount();
                var hm0 = td.heightmapTexture;
                var holes0 = td.holesTexture;
                Assert.Equal(tex2dBefore, LiveTexture2DCount());
                AssertNoRetainedStaging(td);

                td.SetHeights(0, 0, new float[,] { { 0.5f } });
                var hm1 = td.heightmapTexture;
                Assert.NotSame(hm0, hm1);
                Assert.True(hm0 == null);

                td.SetHeightsDelayLOD(3, 3, new float[,] { { 0.75f } });
                var hm2 = td.heightmapTexture;
                Assert.NotSame(hm1, hm2);
                Assert.True(hm1 == null);

                td.SyncHeightmap();
                Assert.Same(hm2, td.heightmapTexture);

                td.SetHoles(0, 0, new bool[,] { { false } });
                var holes1 = td.holesTexture;
                Assert.NotSame(holes0, holes1);
                Assert.True(holes0 == null);

                td.SetHolesDelayLOD(4, 4, new bool[,] { { false } });
                var holes2 = td.holesTexture;
                Assert.NotSame(holes1, holes2);
                Assert.True(holes1 == null);

                td.SyncTexture(TerrainData.HolesTextureName);
                Assert.Same(holes2, td.holesTexture);

                td.enableHolesTextureCompression = false;
                Assert.Same(holes2, td.holesTexture);
                Assert.False(holes2 == null);

                td.heightmapResolution = 65;
                Assert.Equal(tex2dBefore, LiveTexture2DCount());
                var hm65 = td.heightmapTexture;
                var holes64 = td.holesTexture;
                Assert.Equal(tex2dBefore, LiveTexture2DCount());
                Assert.NotSame(hm2, hm65);
                Assert.True(hm2 == null);
                Assert.Equal((65, 65), (hm65.width, hm65.height));
                Assert.NotSame(holes2, holes64);
                Assert.True(holes2 == null);
                Assert.Equal((64, 64), (holes64.width, holes64.height));

                td.heightmapResolution = 33;
                Assert.Equal(tex2dBefore, LiveTexture2DCount());

                hmLast = td.heightmapTexture;
                holesLast = td.holesTexture;
            }
            finally
            {
                Object.DestroyImmediate(td);
            }

            Assert.True(hmLast == null);
            Assert.True(holesLast == null);
            Assert.Throws<MissingReferenceException>(() => _ = td.heightmapTexture);
            Assert.Throws<MissingReferenceException>(() => _ = td.holesTexture);
            Assert.Throws<MissingReferenceException>(() => _ = td.GetHolesTexture());
            Assert.Throws<MissingReferenceException>(() => _ = td.holesRenderTexture);
        }

        [Fact]
        public void ReadSerializedInvalidatesExistingTexturesAndReleasesStaging()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var td = new TerrainData();
            try
            {
                int tex2dBefore = LiveTexture2DCount();
                var hmBefore = td.heightmapTexture;
                var holesBefore = td.holesTexture;
                Assert.Equal((33, 33), (hmBefore.width, hmBefore.height));
                Assert.Equal((32, 32), (holesBefore.width, holesBefore.height));
                Assert.Equal(tex2dBefore, LiveTexture2DCount());
                AssertNoRetainedStaging(td);

                var doc = new YNode
                {
                    Kind = YKind.Map,
                    Keys = new[] { "m_Heightmap" },
                    Values = new[]
                    {
                        new YNode
                        {
                            Kind = YKind.Map,
                            Keys = new[] { "m_Resolution", "m_EnableHolesTextureCompression" },
                            Values = new[]
                            {
                                new YNode { Kind = YKind.Scalar, Scalar = "65" },
                                new YNode { Kind = YKind.Scalar, Scalar = "1" },
                            },
                        },
                    },
                };
                td.ReadSerialized(doc, null);

                Assert.True(hmBefore == null);
                Assert.True(holesBefore == null);
                Assert.Equal(tex2dBefore, LiveTexture2DCount());
                AssertNoRetainedStaging(td);

                var hmAfter = td.heightmapTexture;
                var holesAfter = td.holesTexture;
                Assert.NotSame(hmBefore, hmAfter);
                Assert.NotSame(holesBefore, holesAfter);
                Assert.Equal((65, 65), (hmAfter.width, hmAfter.height));
                Assert.Equal((64, 64), (holesAfter.width, holesAfter.height));
            }
            finally
            {
                Object.DestroyImmediate(td);
            }
        }

        [Fact]
        public void DirtyRegionSyncsFromMaterializedGpuTexturesWithoutWarning()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var prevHandler = Debug.unityLogger.logHandler;
            var capture = new CapturingLogHandler();
            var td = new TerrainData();
            try
            {
                TerrainData.ResetReportedUnsupported();
                Debug.unityLogger.logHandler = capture;

                var hmTex = td.heightmapTexture;
                var holesTex = td.holesTexture;
                Assert.NotNull(hmTex);
                Assert.NotNull(holesTex);

                // Inject synthetic GPU readback for heightmap (raw 16383 -> ~0.5 height) and holes (0 = hole at (0,0), 1 = solid elsewhere).
                TerrainData.s_TestReadbackOverride = (rt, rect, asFloat) =>
                {
                    int pixels = rect.width * rect.height;
                    var buf = new byte[pixels * 16];
                    if (ReferenceEquals(rt, hmTex))
                    {
                        bool split = rt.graphicsFormat == GraphicsFormat.R8G8_UNorm;
                        for (int i = 0; i < pixels; i++)
                        {
                            float r = split ? (16383 & 0xFF) / 255f : 16383f / 65535f;
                            float g = split ? ((16383 >> 8) & 0xFF) / 255f : 0f;
                            Buffer.BlockCopy(BitConverter.GetBytes(r), 0, buf, i * 16, 4);
                            Buffer.BlockCopy(BitConverter.GetBytes(g), 0, buf, i * 16 + 4, 4);
                        }
                    }
                    else if (ReferenceEquals(rt, holesTex))
                    {
                        for (int i = 0; i < pixels; i++)
                        {
                            float val = i == 0 ? 0f : 1f;
                            Buffer.BlockCopy(BitConverter.GetBytes(val), 0, buf, i * 16, 4);
                        }
                    }
                    return buf;
                };

                td.DirtyHeightmapRegion(new RectInt(1, 2, 2, 2), TerrainHeightmapSyncControl.HeightAndLod);
                td.DirtyTextureRegion(TerrainData.HolesTextureName, new RectInt(1, 2, 2, 2), false);

                Assert.DoesNotContain(capture.Entries, e => e.Message.Contains("DirtyHeightmapRegion"));
                Assert.DoesNotContain(capture.Entries, e => e.Message.Contains("DirtyTextureRegion"));
                var heights = td.GetHeights(1, 2, 2, 2);
                Assert.InRange(heights[0, 0], 0.499f, 0.501f);
                Assert.InRange(heights[1, 1], 0.499f, 0.501f);
                Assert.True(td.IsHole(1, 2));
                Assert.False(td.IsHole(2, 2));
            }
            finally
            {
                TerrainData.s_TestReadbackOverride = null;
                Debug.unityLogger.logHandler = prevHandler;
                Object.DestroyImmediate(td);
            }
        }

        [Fact]
        public void CopyActiveRenderTextureUpdatesHeightmapHolesAndAlphamap()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var td = new TerrainData
            {
                heightmapResolution = 33,
                alphamapResolution = 16,
                terrainLayers = new[] { new TerrainLayer(), new TerrainLayer() },
            };
            var rtHeight = new RenderTexture(8, 8, 0, GraphicsFormat.R16_UNorm);
            var rtHoles = new RenderTexture(8, 8, 0, GraphicsFormat.R8_UNorm);
            var rtAlpha = new RenderTexture(8, 8, 0, GraphicsFormat.R8G8B8A8_UNorm);
            var prevActive = RenderTexture.active;
            try
            {
                TerrainData.s_TestReadbackOverride = (rt, rect, asFloat) =>
                {
                    int pixels = rect.width * rect.height;
                    if (ReferenceEquals(rt, rtHeight))
                    {
                        var buf = new byte[pixels * 16];
                        float r = 24575f / 65535f; // 0.75 normalized terrain height
                        for (int i = 0; i < pixels; i++)
                            Buffer.BlockCopy(BitConverter.GetBytes(r), 0, buf, i * 16, 4);
                        return buf;
                    }
                    if (ReferenceEquals(rt, rtHoles))
                    {
                        var buf = new byte[pixels * 16];
                        for (int i = 0; i < pixels; i++)
                        {
                            float val = (i % 2 == 0) ? 0f : 1f;
                            Buffer.BlockCopy(BitConverter.GetBytes(val), 0, buf, i * 16, 4);
                        }
                        return buf;
                    }
                    if (ReferenceEquals(rt, rtAlpha))
                    {
                        var buf = new byte[pixels * 4];
                        for (int i = 0; i < pixels; i++)
                        {
                            buf[i * 4 + 0] = 64;
                            buf[i * 4 + 1] = 191;
                            buf[i * 4 + 2] = 0;
                            buf[i * 4 + 3] = 0;
                        }
                        return buf;
                    }
                    return null;
                };

                RenderTexture.active = rtHeight;
                td.CopyActiveRenderTextureToHeightmap(new RectInt(1, 1, 3, 2), new Vector2Int(4, 5), TerrainHeightmapSyncControl.HeightAndLod);
                var h = td.GetHeights(4, 5, 3, 2);
                Assert.InRange(h[0, 0], 0.749f, 0.751f);
                Assert.InRange(h[1, 2], 0.749f, 0.751f);
                // Control: untouched neighbor remains 0.
                Assert.Equal(0f, td.GetHeights(3, 5, 1, 1)[0, 0]);

                RenderTexture.active = rtHoles;
                td.CopyActiveRenderTextureToTexture(TerrainData.HolesTextureName, 0, new RectInt(0, 0, 2, 2), new Vector2Int(2, 3), false);
                Assert.True(td.IsHole(2, 3));
                Assert.False(td.IsHole(3, 3));

                RenderTexture.active = rtAlpha;
                td.CopyActiveRenderTextureToTexture(TerrainData.AlphamapTextureName, 0, new RectInt(0, 0, 2, 2), new Vector2Int(1, 1), false);
                var alpha = td.GetAlphamaps(1, 1, 2, 2);
                Assert.InRange(alpha[0, 0, 0], 64f / 255f - 1e-3f, 64f / 255f + 1e-3f);
                Assert.InRange(alpha[0, 0, 1], 191f / 255f - 1e-3f, 191f / 255f + 1e-3f);

                // Mixed delayed + immediate DirtyHeightmapRegion syncs the union of pending and immediate regions.
                var hmTex = td.heightmapTexture;
                TerrainData.s_TestReadbackOverride = (rt, rect, asFloat) =>
                {
                    if (!ReferenceEquals(rt, hmTex)) return null;
                    int pixels = rect.width * rect.height;
                    var buf = new byte[pixels * 16];
                    bool split = rt.graphicsFormat == GraphicsFormat.R8G8_UNorm;
                    for (int i = 0; i < pixels; i++)
                    {
                        float r = split ? (8192 & 0xFF) / 255f : 8192f / 65535f;
                        float g = split ? ((8192 >> 8) & 0xFF) / 255f : 0f;
                        Buffer.BlockCopy(BitConverter.GetBytes(r), 0, buf, i * 16, 4);
                        Buffer.BlockCopy(BitConverter.GetBytes(g), 0, buf, i * 16 + 4, 4);
                    }
                    return buf;
                };
                td.DirtyHeightmapRegion(new RectInt(0, 0, 1, 1), TerrainHeightmapSyncControl.None);
                td.DirtyHeightmapRegion(new RectInt(10, 10, 1, 1), TerrainHeightmapSyncControl.HeightAndLod);
                Assert.InRange(td.GetHeights(0, 0, 1, 1)[0, 0], 0.249f, 0.251f);
                Assert.InRange(td.GetHeights(10, 10, 1, 1)[0, 0], 0.249f, 0.251f);
            }
            finally
            {
                TerrainData.s_TestReadbackOverride = null;
                RenderTexture.active = prevActive;
                Object.DestroyImmediate(rtHeight);
                Object.DestroyImmediate(rtHoles);
                Object.DestroyImmediate(rtAlpha);
                Object.DestroyImmediate(td);
            }
        }

        [Fact]
        public void UnmeasuredReleaseRetainsUnsupportedNullFallbackAndLogsWarnings()
        {
            using var release = TestRelease.Pin(TestRelease.Unmeasured);
            var prevHandler = Debug.unityLogger.logHandler;
            var capture = new CapturingLogHandler();
            var td = new TerrainData();
            try
            {
                TerrainData.ResetReportedUnsupported();
                Debug.unityLogger.logHandler = capture;

                Assert.True(td.IsHolesTextureCompressed());
                Assert.Null(td.heightmapTexture);
                Assert.Null(td.holesTexture);
                Assert.Null(td.GetHolesTexture());
                Assert.Null(td.holesRenderTexture);

                Assert.Contains(capture.Entries, e => e.Type == LogType.Warning && e.Message.Contains("TerrainData.heightmapTexture"));
                Assert.Contains(capture.Entries, e => e.Type == LogType.Warning && e.Message.Contains("TerrainData.holesTexture"));
                Assert.Contains(capture.Entries, e => e.Type == LogType.Warning && e.Message.Contains("TerrainData.GetHolesTexture"));
            }
            finally
            {
                Debug.unityLogger.logHandler = prevHandler;
                Object.DestroyImmediate(td);
            }
            Assert.Throws<MissingReferenceException>(() => _ = td.heightmapTexture);
            Assert.Throws<MissingReferenceException>(() => _ = td.holesTexture);
            Assert.Throws<MissingReferenceException>(() => _ = td.GetHolesTexture());
            Assert.Throws<MissingReferenceException>(() => _ = td.holesRenderTexture);
        }

        [Fact]
        public void MultiStripHeightmapAndHolesReleaseStagingAndCompactHolesMask()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var td = new TerrainData { heightmapResolution = 257 };
            try
            {
                // Solid terrain allocates no holes mask at all.
                Assert.False(td.HasHoles);
                Assert.False(td.HasHolesAllocation);
                Assert.False(td.IsHole(0, 0));
                Assert.False(td.IsHole(255, 255));
                var solidPatch = td.GetHoles(125, 125, 6, 6);
                for (int y = 0; y < 6; y++)
                    for (int x = 0; x < 6; x++)
                        Assert.True(solidPatch[y, x]);

                int tex2dBefore = LiveTexture2DCount();
                // Multi-strip heightmap (257 = 2*128 + 1) and solid holes (256 = 2*128) retain no Texture2D staging.
                var hm = td.heightmapTexture;
                var holesTex = td.holesTexture;
                Assert.Equal((257, 257), (hm.width, hm.height));
                Assert.Equal((256, 256), (holesTex.width, holesTex.height));
                Assert.Equal(tex2dBefore, LiveTexture2DCount());
                AssertNoRetainedStaging(td);

                // Paint holes spanning bit-byte and strip boundaries.
                td.SetHoles(7, 127, new bool[,] { { false, true }, { true, false } });
                Assert.True(td.HasHoles);
                Assert.True(td.HasHolesAllocation);
                Assert.True(td.IsHole(7, 127));
                Assert.False(td.IsHole(8, 127));
                Assert.False(td.IsHole(7, 128));
                Assert.True(td.IsHole(8, 128));

                var readBack = td.GetHoles(7, 127, 2, 2);
                Assert.False(readBack[0, 0]);
                Assert.True(readBack[0, 1]);
                Assert.True(readBack[1, 0]);
                Assert.False(readBack[1, 1]);

                // Re-materializing holesTexture with holes set releases staging immediately.
                var holesTex2 = td.holesTexture;
                Assert.NotSame(holesTex, holesTex2);
                Assert.Equal(tex2dBefore, LiveTexture2DCount());
                AssertNoRetainedStaging(td);

                // Filling all holes back to solid reclaims the compact bitset.
                td.SetHoles(7, 127, new bool[,] { { true, true }, { true, true } });
                Assert.False(td.HasHoles);
                Assert.False(td.HasHolesAllocation);
                Assert.False(td.IsHole(7, 127));
                Assert.False(td.IsHole(8, 128));
            }
            finally
            {
                Object.DestroyImmediate(td);
            }
        }

        [Fact]
        public void ReadSerializedHolesHexStaysUnallocatedWhenAllSolidAndDecodesHolesExactly()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var td = new TerrainData();
            try
            {
                // All non-zero bytes (including uppercase/lowercase hex and odd trailing char): stays solid, no mask allocated.
                td.ReadSerialized(MakeHeightmapDoc(33, "ff01A5b3C"), null);
                Assert.False(td.HasHoles);
                Assert.False(td.HasHolesAllocation);

                // Explicit 00 holes at cell 0 and cell 35 (x=3, y=1 for holesResolution=32).
                var hexChars = new char[40 * 2];
                for (int i = 0; i < 40; i++) { hexChars[i * 2] = '0'; hexChars[i * 2 + 1] = '1'; }
                hexChars[0] = '0'; hexChars[1] = '0';
                hexChars[35 * 2] = '0'; hexChars[35 * 2 + 1] = '0';
                td.ReadSerialized(MakeHeightmapDoc(33, new string(hexChars)), null);
                Assert.True(td.HasHoles);
                Assert.True(td.HasHolesAllocation);
                Assert.True(td.IsHole(0, 0));
                Assert.False(td.IsHole(1, 0));
                Assert.True(td.IsHole(3, 1));
                Assert.False(td.IsHole(4, 1));
                // Cells beyond m_Holes length remain solid.
                Assert.False(td.IsHole(31, 31));

                // Reloading an all-solid m_Holes over an already-holed TerrainData resets HasHoles and reclaims the bitset.
                td.ReadSerialized(MakeHeightmapDoc(33, "01010101"), null);
                Assert.False(td.HasHoles);
                Assert.False(td.HasHolesAllocation);
                Assert.False(td.IsHole(0, 0));
                Assert.False(td.IsHole(3, 1));

                // m_Holes longer than cellCount * 2 clamps to cellCount without throwing and decodes cells within bounds.
                int cellCount = 32 * 32;
                var overlong = new char[(cellCount + 10) * 2];
                for (int i = 0; i < cellCount + 10; i++) { overlong[i * 2] = 'f'; overlong[i * 2 + 1] = 'f'; }
                overlong[(cellCount - 1) * 2] = '0'; overlong[(cellCount - 1) * 2 + 1] = '0';
                overlong[cellCount * 2] = '0'; overlong[cellCount * 2 + 1] = '0';
                td.ReadSerialized(MakeHeightmapDoc(33, new string(overlong)), null);
                Assert.True(td.HasHoles);
                Assert.True(td.IsHole(31, 31));
                Assert.False(td.IsHole(30, 31));

                // Invalid non-hex character throws FormatException.
                Assert.Throws<FormatException>(() => td.ReadSerialized(MakeHeightmapDoc(33, "01GG"), null));
            }
            finally
            {
                Object.DestroyImmediate(td);
            }
        }

        [Fact]
        public void TerrainRendererHolesTextureUsesR8AndReleasesWhenHolesCleared()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var td = new TerrainData { heightmapResolution = 33 };
            var go = new GameObject("renderer holes test");
            var terrain = go.AddComponent<Terrain>();
            var template = new Material { color = Color.white };
            terrain.terrainData = td;
            terrain.materialTemplate = template;
            var renderer = TerrainRenderer.For(terrain);
            int holesProp = Shader.PropertyToID("_TerrainHolesTexture");
            try
            {
                // Initial UpdateMaterials with no holes (also warms singleton DefaultTextures used by SetLayers).
                renderer.UpdateMaterials(terrain, td);
                int tex2dBaseline = LiveTexture2DCount();
                var pass0 = renderer.PassesForTest[0];
                Assert.False(pass0.IsKeywordEnabled("_ALPHATEST_ON"));
                Assert.Null(pass0.SlotTexture(holesProp));

                // Adding a hole creates the internal R8 Texture2D overlay and enables _ALPHATEST_ON.
                td.SetHoles(2, 3, new bool[,] { { false } });
                renderer.UpdateMaterials(terrain, td);
                var pass1 = renderer.PassesForTest[0];
                Assert.True(pass1.IsKeywordEnabled("_ALPHATEST_ON"));
                var holesTex = Assert.IsType<Texture2D>(pass1.SlotTexture(holesProp));
                Assert.Equal(TextureFormat.R8, holesTex.format);
                Assert.Equal(tex2dBaseline + 1, LiveTexture2DCount());
                var pixels = holesTex.GetPixels32();
                Assert.Equal(0, pixels[3 * 32 + 2].r);
                Assert.Equal(255, pixels[0].r);

                // Filling all holes back to solid destroys m_Holes, restores LiveTexture2DCount, disables _ALPHATEST_ON, and clears _TerrainHolesTexture.
                td.SetHoles(2, 3, new bool[,] { { true } });
                renderer.UpdateMaterials(terrain, td);
                var pass2 = renderer.PassesForTest[0];
                Assert.True(holesTex == null);
                Assert.False(pass2.IsKeywordEnabled("_ALPHATEST_ON"));
                Assert.Null(pass2.SlotTexture(holesProp));
                Assert.Equal(tex2dBaseline, LiveTexture2DCount());
            }
            finally
            {
                renderer.OnEngineDestroy();
                Object.DestroyImmediate(renderer);
                Object.DestroyImmediate(template);
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(td);
            }
        }

        [Fact]
        public void TerrainLayersFirstLayerFillCoversBothInitialAndExistingAlphaTexturePaths()
        {
            var td = new TerrainData { alphamapResolution = 16 };
            var layer0 = new TerrainLayer();
            var layer1 = new TerrainLayer();
            try
            {
                // Initial (!hadAlpha0) path: first layer fills SplatAlpha 0 with (255, 0, 0, 0).
                td.terrainLayers = new[] { layer0, layer1 };
                Assert.Equal(1, td.alphamapTextureCount);
                var alpha0 = td.GetAlphamapTexture(0);
                Assert.All(alpha0.GetPixels32(), c => Assert.Equal(new Color32(255, 0, 0, 0), c));

                // Paint non-default weights into layer 1, clear layers to empty (keeping alpha0), then reassign (hadAlpha0 path).
                var weights = new float[16, 16, 2];
                for (int y = 0; y < 16; y++)
                    for (int x = 0; x < 16; x++)
                        weights[y, x, 1] = 1f;
                td.SetAlphamaps(0, 0, weights);
                Assert.Equal(new Color32(0, 255, 0, 0), alpha0.GetPixels32()[0]);

                td.terrainLayers = Array.Empty<TerrainLayer>();
                Assert.Equal(1, td.alphamapTextureCount);
                td.terrainLayers = new[] { layer0 };
                Assert.Same(alpha0, td.GetAlphamapTexture(0));
                Assert.All(alpha0.GetPixels32(), c => Assert.Equal(new Color32(255, 0, 0, 0), c));
            }
            finally
            {
                Object.DestroyImmediate(layer0);
                Object.DestroyImmediate(layer1);
                Object.DestroyImmediate(td);
            }
        }

        [Fact]
        public void CompactHolesMaskRoundTripsAndReclaimsOnUnmeasuredRelease()
        {
            using var release = TestRelease.Pin(TestRelease.Unmeasured);
            var td = new TerrainData { heightmapResolution = 65 };
            try
            {
                Assert.False(td.HasHoles);
                Assert.False(td.HasHolesAllocation);

                td.SetHoles(5, 6, new bool[,] { { false, true }, { true, false } });
                td.SetHolesDelayLOD(15, 20, new bool[,] { { false } });
                Assert.True(td.HasHoles);
                Assert.True(td.HasHolesAllocation);
                Assert.True(td.IsHole(5, 6));
                Assert.False(td.IsHole(6, 6));
                Assert.True(td.IsHole(6, 7));
                Assert.True(td.IsHole(15, 20));

                var patch = td.GetHoles(5, 6, 2, 2);
                Assert.False(patch[0, 0]);
                Assert.True(patch[0, 1]);
                Assert.True(patch[1, 0]);
                Assert.False(patch[1, 1]);

                td.SetHoles(5, 6, new bool[,] { { true, true }, { true, true } });
                td.SetHolesDelayLOD(15, 20, new bool[,] { { true } });
                Assert.False(td.HasHoles);
                Assert.False(td.HasHolesAllocation);
                Assert.False(td.IsHole(5, 6));
                Assert.False(td.IsHole(15, 20));
            }
            finally
            {
                Object.DestroyImmediate(td);
            }
        }

        static void AssertNoRetainedStaging(TerrainData td)
        {
            foreach (var field in typeof(TerrainData).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public))
            {
                if (field.FieldType == typeof(Texture2D))
                    Assert.Null(field.GetValue(td));
                if (field.FieldType == typeof(byte[]) && field.Name != "m_HolesBits")
                    Assert.Null(field.GetValue(td));
            }
        }

        static YNode MakeHeightmapDoc(int resolution, string holesHex) =>
            new YNode
            {
                Kind = YKind.Map,
                Keys = new[] { "m_Heightmap" },
                Values = new[]
                {
                    new YNode
                    {
                        Kind = YKind.Map,
                        Keys = new[] { "m_Resolution", "m_Holes" },
                        Values = new[]
                        {
                            new YNode { Kind = YKind.Scalar, Scalar = resolution.ToString() },
                            new YNode { Kind = YKind.Scalar, Scalar = holesHex },
                        },
                    },
                },
            };

        static int LiveTexture2DCount()
        {
            int count = 0;
            foreach (var obj in ObjectRegistry.All(typeof(Texture2D)))
                if (obj is Texture2D t && !t.m_Destroyed) count++;
            return count;
        }
    }
}
