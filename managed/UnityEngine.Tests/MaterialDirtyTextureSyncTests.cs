using System;
using System.Reflection;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Xunit;
using Object = UnityEngine.Object;

namespace Unbound.Tests
{
    /// <summary>Verifies that <see cref="Material.SetTexture(int, Texture)"/> and
    /// <see cref="Material.Sync"/> upload bound textures that have pending GPU work or changed
    /// native handles (with or without re-calling <c>SetTexture</c>), while preserving the
    /// zero-allocation fast path when bound textures are clean.</summary>
    public class MaterialDirtyTextureSyncTests
    {
        static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        static readonly int CubeId = Shader.PropertyToID("_Cube");

        static Shader MakeTestShader() => ShaderUtil.CreateShaderAsset(
            "Shader \"Tests/MaterialDirtyTextureSync\" {\n"
            + "Properties { _MainTex (\"Texture\", 2D) = \"white\" {} _Cube (\"Cube\", Cube) = \"\" {} }\n"
            + "SubShader { Pass { } } }");

        static ulong SlotSentHandle(Material mat, int propertyId)
        {
            var textures = (System.Collections.IDictionary)typeof(Material)
                .GetProperty("m_Textures", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(mat);
            object slot = textures[propertyId];
            Assert.NotNull(slot);
            return (ulong)slot.GetType().GetField("SentHandle", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(slot);
        }

        static object SlotSentHdrDecode(Material mat, int propertyId)
        {
            var textures = (System.Collections.IDictionary)typeof(Material)
                .GetProperty("m_Textures", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(mat);
            object slot = textures[propertyId];
            Assert.NotNull(slot);
            return slot.GetType().GetField("SentHdrDecode", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(slot);
        }

        [Fact]
        public void SetTextureSameInstanceUploadsPendingDirtyPixels()
        {
            var shader = MakeTestShader();
            var mat = new Material(shader);
            var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            try
            {
                mat.SetTexture(MainTexId, tex);
                mat.Sync(profileDraw: false);
                Assert.NotEqual(0UL, tex.m_NativeHandle);
                Assert.False(tex.m_PixelsDirty);
                uint beforeCount = tex.updateCount;

                // Simulate deferred in-place pixel mutation (such as dynamic font atlas rasterization).
                tex.EnsurePixels();
                tex.m_Pixels[0] = new Color32(10, 20, 30, 255);
                tex.m_PixelsDirty = true;

                mat.SetTexture(MainTexId, tex);
                mat.Sync(profileDraw: false);

                Assert.False(tex.m_PixelsDirty);
                Assert.Equal(beforeCount + 1, tex.updateCount);
                Assert.Equal(tex.m_NativeHandle, SlotSentHandle(mat, MainTexId));
            }
            finally
            {
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
                Object.DestroyImmediate(tex);
            }
        }

        [Fact]
        public void BlitSameTextureUploadsPendingDirtyPixels()
        {
            var tex = new Texture2D(4, 4, TextureFormat.Alpha8, false);
            var rt = new RenderTexture(4, 4, 0);
            try
            {
                GfxStream.Flush();
                Graphics.Blit(tex, rt);
                Assert.NotEqual(0UL, tex.m_NativeHandle);
                Assert.False(tex.m_PixelsDirty);
                uint beforeCount = tex.updateCount;

                tex.EnsurePixels();
                tex.m_Pixels[0] = new Color32(255, 255, 255, 180);
                tex.m_PixelsDirty = true;

                Graphics.Blit(tex, rt);
                GfxStream.Flush();

                Assert.False(tex.m_PixelsDirty);
                Assert.Equal(beforeCount + 1, tex.updateCount);
            }
            finally
            {
                GfxStream.Flush();
                Object.DestroyImmediate(rt);
                Object.DestroyImmediate(tex);
            }
        }

        [Fact]
        public void SyncWithoutRebindingUploadsPendingDirtyTexture()
        {
            var shader = MakeTestShader();
            var mat = new Material(shader);
            var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            try
            {
                mat.SetTexture(MainTexId, tex);
                mat.Sync(profileDraw: false);
                Assert.False(tex.m_PixelsDirty);
                uint beforeCount = tex.updateCount;

                // Mutate bound Texture2D in place without calling mat.SetTexture again.
                tex.EnsurePixels();
                tex.m_Pixels[0] = new Color32(200, 100, 50, 255);
                tex.m_PixelsDirty = true;

                mat.Sync(profileDraw: false);

                Assert.False(tex.m_PixelsDirty);
                Assert.Equal(beforeCount + 1, tex.updateCount);
                Assert.Equal(tex.m_NativeHandle, SlotSentHandle(mat, MainTexId));
            }
            finally
            {
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
                Object.DestroyImmediate(tex);
            }
        }

        [Fact]
        public void UnappliedSetPixelOnUploadedTextureDoesNotUploadOnSync()
        {
            var shader = MakeTestShader();
            var mat = new Material(shader);
            var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            try
            {
                mat.SetTexture(MainTexId, tex);
                mat.Sync(profileDraw: false);
                uint afterInitial = tex.updateCount;

                // Control: once GPU storage exists, SetPixel without Apply must not upload on draw.
                tex.SetPixel(0, 0, Color.red);
                mat.Sync(profileDraw: false);
                Assert.Equal(afterInitial, tex.updateCount);
                Assert.False(tex.m_PixelsDirty);

                // Calling Apply(false) uploads immediately and keeps the same handle.
                ulong handleBefore = tex.m_NativeHandle;
                tex.Apply(false);
                Assert.Equal(afterInitial + 1, tex.updateCount);
                Assert.Equal(handleBefore, tex.m_NativeHandle);
                Assert.False(tex.m_PixelsDirty);
                mat.Sync(profileDraw: false);
                Assert.Equal(afterInitial + 1, tex.updateCount);
            }
            finally
            {
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
                Object.DestroyImmediate(tex);
            }
        }

        [Fact]
        public void SyncPicksUpCubemapHandleAssignedByLaterApplyWithoutRebinding()
        {
            var shader = MakeTestShader();
            var mat = new Material(shader);
            var cube = new Cubemap(4, TextureFormat.RGBA32, false);
            try
            {
                Assert.Equal(0UL, cube.m_NativeHandle);
                mat.SetTexture(CubeId, cube);
                mat.Sync(profileDraw: false);
                Assert.Equal(0UL, SlotSentHandle(mat, CubeId));

                cube.Apply(false);
                Assert.NotEqual(0UL, cube.m_NativeHandle);

                // Sync without calling SetTexture again must pick up the newly allocated GPU handle.
                mat.Sync(profileDraw: false);
                Assert.Equal(cube.m_NativeHandle, SlotSentHandle(mat, CubeId));
            }
            finally
            {
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
                Object.DestroyImmediate(cube);
            }
        }

        [Fact]
        public void SyncRecreatesReleasedRenderTextureWithoutRebinding()
        {
            var shader = MakeTestShader();
            var mat = new Material(shader);
            var rt = new RenderTexture(8, 8, 0);
            try
            {
                mat.SetTexture(MainTexId, rt);
                mat.Sync(profileDraw: false);
                ulong firstHandle = rt.m_NativeHandle;
                Assert.True(rt.IsCreated());
                Assert.NotEqual(0UL, firstHandle);
                Assert.Equal(firstHandle, SlotSentHandle(mat, MainTexId));

                rt.Release();
                Assert.False(rt.IsCreated());
                Assert.Equal(0UL, rt.m_NativeHandle);

                mat.Sync(profileDraw: false);
                Assert.True(rt.IsCreated());
                Assert.NotEqual(0UL, rt.m_NativeHandle);
                Assert.NotEqual(firstHandle, rt.m_NativeHandle);
                Assert.Equal(rt.m_NativeHandle, SlotSentHandle(mat, MainTexId));
            }
            finally
            {
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
                Object.DestroyImmediate(rt);
            }
        }

        [Fact]
        public void SyncUploadsDirtySparseTextureBackingTiles()
        {
            var shader = MakeTestShader();
            var mat = new Material(shader);
            var sparse = new SparseTexture(256, 256, TextureFormat.RGBA32, 1);
            try
            {
                Assert.True(sparse.isCreated);
                mat.SetTexture(MainTexId, sparse);
                mat.Sync(profileDraw: false);
                Assert.False(sparse.Tiles.m_PixelsDirty);
                uint beforeCount = sparse.Tiles.updateCount;

                sparse.Tiles.m_PixelsDirty = true;
                mat.Sync(profileDraw: false);

                Assert.False(sparse.Tiles.m_PixelsDirty);
                Assert.Equal(beforeCount + 1, sparse.Tiles.updateCount);
                Assert.Equal(sparse.Tiles.m_NativeHandle, SlotSentHandle(mat, MainTexId));
            }
            finally
            {
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
                Object.DestroyImmediate(sparse);
            }
        }

        [Fact]
        public void CleanSyncAndNoopSetTextureStayZeroAlloc()
        {
            var shader = MakeTestShader();
            var mat = new Material(shader);
            var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            var unrelated = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            try
            {
                tex.Apply(false);
                unrelated.Apply(false);
                mat.SetTexture(MainTexId, tex);
                mat.Sync(profileDraw: false);
                // Warm up both SetTexture and Sync paths.
                mat.SetTexture(MainTexId, tex);
                mat.Sync(profileDraw: false);

                long beforeClean = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 64; i++)
                    mat.Sync(profileDraw: false);
                long cleanAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeClean;
                Assert.Equal(0L, cleanAlloc);

                long beforeRebind = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 64; i++)
                {
                    mat.SetTexture(MainTexId, tex);
                    mat.Sync(profileDraw: false);
                }
                long rebindAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeRebind;
                Assert.Equal(0L, rebindAlloc);

                // Even when an unrelated texture becomes dirty and bumps the global sync epoch,
                // checking bound textures on a clean material allocates nothing.
                unrelated.m_PixelsDirty = true;
                long beforeEpoch = GC.GetAllocatedBytesForCurrentThread();
                mat.Sync(profileDraw: false);
                long epochAlloc = GC.GetAllocatedBytesForCurrentThread() - beforeEpoch;
                Assert.Equal(0L, epochAlloc);
                Assert.True(unrelated.m_PixelsDirty);
            }
            finally
            {
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
                Object.DestroyImmediate(tex);
                Object.DestroyImmediate(unrelated);
            }
        }

        [Fact]
        public void SyncUpdatesHdrDecodeWhenTexture2DMetadataChangesInPlace()
        {
            var prevSpace = QualitySettings.s_ColorSpace;
            var prevReimport = Texture2D.Reimport;
            QualitySettings.s_ColorSpace = ColorSpace.Linear;
            var shader = MakeTestShader();
            var mat = new Material(shader);
            var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false, linear: false);
            try
            {
                tex.Apply(false);
                ulong handle = tex.m_NativeHandle;
                Assert.NotEqual(0UL, handle);

                mat.SetTexture(MainTexId, tex);
                mat.Sync(profileDraw: false);
                Assert.Same(HdrDecode.Boxed(0, srgb: true), SlotSentHdrDecode(mat, MainTexId));

                // In-place usage mode transition (e.g. lightmap reimport) under the same handle.
                tex.m_UsageMode = HdrDecode.LightmapRgbm;
                mat.Sync(profileDraw: false);
                Assert.Equal(handle, tex.m_NativeHandle);
                Assert.Same(HdrDecode.Boxed(HdrDecode.LightmapRgbm, srgb: true), SlotSentHdrDecode(mat, MainTexId));

                // In-place Reinitialize changing sRGB -> linear on an encoded texture.
                Assert.True(tex.Reinitialize(4, 4, GraphicsFormat.R8G8B8A8_UNorm, false));
                Assert.True(tex.m_Linear);
                mat.Sync(profileDraw: false);
                Assert.Same(HdrDecode.Boxed(HdrDecode.LightmapRgbm, srgb: false), SlotSentHdrDecode(mat, MainTexId));

                // In-place ReloadImported keeping the existing native handle while updating usage/sRGB.
                tex.m_ImportedFrom = "test-hdr-reimport-guid";
                Texture2D.Reimport = (h, guid) => (true, new ImportedTextureInfo
                {
                    Width = 4,
                    Height = 4,
                    MipCount = 1,
                    Readable = 1,
                    Srgb = 1,
                    Format = 0,
                    UsageMode = HdrDecode.LightmapDoubleLdr,
                    FilterMode = (int)FilterMode.Bilinear,
                    WrapU = (int)TextureWrapMode.Repeat,
                    WrapV = (int)TextureWrapMode.Repeat,
                    WrapW = (int)TextureWrapMode.Repeat,
                    AnisoLevel = 1,
                    Dimension = (int)TextureDimension.Tex2D,
                });
                Assert.True(tex.ReloadImported());
                Assert.Equal(handle, tex.m_NativeHandle);
                mat.Sync(profileDraw: false);
                Assert.Same(HdrDecode.Boxed(HdrDecode.LightmapDoubleLdr, srgb: true), SlotSentHdrDecode(mat, MainTexId));

                // In-place TakeImport swap keeping the existing native handle while updating usage/linear.
                var fresh = new Texture2D(4, 4, TextureFormat.RGBA32, false, linear: true);
                try
                {
                    fresh.m_NativeHandle = handle;
                    fresh.m_UsageMode = HdrDecode.LightmapRgbm;
                    Assert.Null(tex.TakeImport(fresh));
                    Assert.Equal(handle, tex.m_NativeHandle);
                    mat.Sync(profileDraw: false);
                    Assert.Same(HdrDecode.Boxed(HdrDecode.LightmapRgbm, srgb: false), SlotSentHdrDecode(mat, MainTexId));
                }
                finally
                {
                    Object.DestroyImmediate(fresh);
                }
            }
            finally
            {
                Texture2D.Reimport = prevReimport;
                QualitySettings.s_ColorSpace = prevSpace;
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
                Object.DestroyImmediate(tex);
            }
        }

        [Fact]
        public void SyncUpdatesHdrDecodeWhenCubemapMetadataChangesInPlace()
        {
            var prevSpace = QualitySettings.s_ColorSpace;
            QualitySettings.s_ColorSpace = ColorSpace.Linear;
            var shader = MakeTestShader();
            var mat = new Material(shader);
            var cube = new Cubemap(4, TextureFormat.RGBA32, false);
            try
            {
                cube.Apply(false);
                ulong handle = cube.m_NativeHandle;
                Assert.NotEqual(0UL, handle);

                mat.SetTexture(CubeId, cube);
                mat.Sync(profileDraw: false);
                Assert.Same(HdrDecode.Boxed(0, srgb: false), SlotSentHdrDecode(mat, CubeId));

                // In-place usage mode change under the same handle.
                cube.m_UsageMode = HdrDecode.Rgbm;
                mat.Sync(profileDraw: false);
                Assert.Equal(handle, cube.m_NativeHandle);
                Assert.Same(HdrDecode.Boxed(HdrDecode.Rgbm, srgb: false), SlotSentHdrDecode(mat, CubeId));

                // In-place sRGB flag change under the same handle.
                cube.m_UsageSrgb = true;
                mat.Sync(profileDraw: false);
                Assert.Equal(handle, cube.m_NativeHandle);
                Assert.Same(HdrDecode.Boxed(HdrDecode.Rgbm, srgb: true), SlotSentHdrDecode(mat, CubeId));
            }
            finally
            {
                QualitySettings.s_ColorSpace = prevSpace;
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
                Object.DestroyImmediate(cube);
            }
        }

        [Fact]
        public void UncreatedRenderTextureNothingBindingStaysCleanAndReactsToDescriptorChange()
        {
            var shader = MakeTestShader();
            var mat = new Material(shader);
            var colorOnlyRt = new RenderTexture(8, 8, 0);
            var depthOnlyRt = new RenderTexture(8, 8, 16, RenderTextureFormat.Depth);
            try
            {
                Assert.False(colorOnlyRt.IsCreated());
                Assert.False(depthOnlyRt.IsCreated());

                // Color-only RT bound for Depth resolves to Binding.Nothing: must not create RT.
                mat.SetTexture(MainTexId, colorOnlyRt, RenderTextureSubElement.Depth);
                mat.Sync(profileDraw: false);
                Assert.False(colorOnlyRt.IsCreated());
                Assert.Equal(0UL, SlotSentHandle(mat, MainTexId));
                Assert.False(mat.m_Dirty);

                // Repeating the identical Binding.Nothing SetTexture stays clean and does not create RT.
                mat.SetTexture(MainTexId, colorOnlyRt, RenderTextureSubElement.Depth);
                Assert.False(mat.m_Dirty);
                Assert.False(colorOnlyRt.IsCreated());

                long beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 32; i++)
                {
                    mat.SetTexture(MainTexId, colorOnlyRt, RenderTextureSubElement.Depth);
                    mat.Sync(profileDraw: false);
                }
                Assert.Equal(0L, GC.GetAllocatedBytesForCurrentThread() - beforeAlloc);
                Assert.False(colorOnlyRt.IsCreated());

                // Control: depth-only RT bound for Color also resolves to Binding.Nothing and stays clean.
                mat.SetTexture(CubeId, depthOnlyRt, RenderTextureSubElement.Color);
                mat.Sync(profileDraw: false);
                Assert.False(depthOnlyRt.IsCreated());
                Assert.Equal(0UL, SlotSentHandle(mat, CubeId));
                mat.SetTexture(CubeId, depthOnlyRt, RenderTextureSubElement.Color);
                Assert.False(mat.m_Dirty);
                Assert.False(depthOnlyRt.IsCreated());

                // Descriptor transition: adding depth to colorOnlyRt must be picked up by Sync() without rebinding.
                colorOnlyRt.depth = 24;
                mat.Sync(profileDraw: false);
                Assert.True(colorOnlyRt.IsCreated());
                Assert.NotEqual(0UL, colorOnlyRt.m_NativeHandle);
                Assert.Equal(colorOnlyRt.m_NativeHandle | TextureElements.DepthElement, SlotSentHandle(mat, MainTexId));
            }
            finally
            {
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
                Object.DestroyImmediate(colorOnlyRt);
                Object.DestroyImmediate(depthOnlyRt);
            }
        }

        [Fact]
        public void SyncSkipsStaleMismatchedSerializedPropertiesButKeepsScriptSetOnes()
        {
            var shader = ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/StaleYamlSync\" {\n"
                + "Properties { _Color (\"Color\", 2D) = \"white\" {} _Tint (\"Tint\", Color) = (1,1,1,1) _Scalar (\"Scalar\", Float) = 1 }\n"
                + "SubShader { Pass { } } }");
            var mat = new Material(shader);
            var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            var staleTex = new Texture2D(4, 4, TextureFormat.RGBA32, false);
            try
            {
                tex.Apply(false);
                staleTex.Apply(false);

                // Populate sheets as YAML deserialization does (without marking m_ScriptSet):
                // - _Color has both a stale Color vector and the declared 2D texture.
                // - _Tint has a stale Float alongside the declared Color vector.
                // - _Scalar has a stale Texture alongside a custom _Scalar_HDR vector.
                int colorId = Shader.PropertyToID("_Color");
                int tintId = Shader.PropertyToID("_Tint");
                int scalarId = Shader.PropertyToID("_Scalar");
                int scalarHdrId = Shader.PropertyToID("_Scalar_HDR");

                mat.m_Vectors[colorId] = new Vector4(1f, 1f, 1f, 1f);
                mat.m_Textures[colorId] = new Material.TextureSlot { Texture = tex, Scale = Vector2.one };
                mat.m_Floats[tintId] = 0.5f;
                mat.m_Vectors[tintId] = new Vector4(0.2f, 0.3f, 0.4f, 1f);
                mat.m_Textures[scalarId] = new Material.TextureSlot { Texture = staleTex, Scale = Vector2.one };
                mat.m_Floats[scalarId] = 2.5f;
                mat.m_Vectors[scalarHdrId] = new Vector4(3f, 1f, 0f, 0f);

                var props = mat.CollectSyncedPropertiesForTests();

                // Stale vector _Color, stale float _Tint, and stale texture _Scalar are omitted.
                Assert.DoesNotContain(props, p => p.Name == "_Color" && p.Kind == 1);
                Assert.Contains(props, p => p.Name == "_Color" && p.Kind == 2 && p.Texture == tex.m_NativeHandle);
                Assert.DoesNotContain(props, p => p.Name == "_Tint" && p.Kind == 0);
                Assert.Contains(props, p => p.Name == "_Tint" && p.Kind == 1);
                Assert.DoesNotContain(props, p => p.Name == "_Scalar" && p.Kind == 2);
                Assert.Contains(props, p => p.Name == "_Scalar" && p.Kind == 0 && p.Value.x == 2.5f);
                // Skipped stale texture _Scalar must not suppress the valid _Scalar_HDR vector.
                Assert.Contains(props, p => p.Name == "_Scalar_HDR" && p.Kind == 1 && p.Value.x == 3f);

                // Control: explicitly setting _Color as a vector from script marks m_ScriptSet so it is sent.
                mat.SetColor(colorId, new Color(0.25f, 0.5f, 0.75f, 1f));
                var afterScript = mat.CollectSyncedPropertiesForTests();
                Assert.Contains(afterScript, p => p.Name == "_Color" && p.Kind == 1);
                Assert.Contains(afterScript, p => p.Name == "_Color" && p.Kind == 2 && p.Texture == tex.m_NativeHandle);
            }
            finally
            {
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
                Object.DestroyImmediate(tex);
                Object.DestroyImmediate(staleTex);
            }
        }
    }
}
