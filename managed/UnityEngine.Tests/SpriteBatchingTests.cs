using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Unbound.Runtime;
using UnityEngine.Rendering;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public unsafe class SpriteBatchingTests : IDisposable
    {
        const ulong MockBatchHandleBase = 1UL << 62;
        static ulong s_MockNextHandle;
        static int s_MockCallCount;
        static readonly List<int> s_MockBatchSizes = new List<int>();
        static readonly List<byte> s_MockBakeColors = new List<byte>();
        static readonly List<byte> s_MockMirrored = new List<byte>();

        readonly List<Object> m_Owned = new List<Object>();
        readonly delegate* unmanaged<void*, uint, void*, uint, uint> m_PrevOverride;
        readonly Func<string, string> m_PrevShaderPasses;

        public SpriteBatchingTests()
        {
            m_PrevOverride = Native.s_TestSpriteBatchOverride;
            m_PrevShaderPasses = ShaderPassInfo.s_CallForTests;
            ResetMock();
            Native.s_TestSpriteBatchOverride = &MockBuildAndUploadSpriteBatch;
            ShaderPassInfo.ResetForTests();
            ShaderPassInfo.s_CallForTests = name =>
            {
                if (name == "Tests/SpriteNullPassInfo")
                    throw new InvalidOperationException("simulated missing shader pass info");
                return System.Text.Json.JsonSerializer.Serialize(new
                {
                    shader = name,
                    found = true,
                    tags = name == "Tests/SpriteDisableBatch"
                        ? new Dictionary<string, string> { ["DisableBatching"] = "True" }
                        : new Dictionary<string, string>(),
                    dependencies = new Dictionary<string, string>(),
                    has_grab_pass = name == "Tests/SpriteGrabPass",
                    uses_sprite_color = name == "Tests/SpriteUsesSpriteColor",
                    passes = new[]
                    {
                        new { name = "Default", tags = new Dictionary<string, string>() },
                    },
                });
            };
            GfxStream.Flush();
        }

        static void ResetMock()
        {
            s_MockNextHandle = MockBatchHandleBase;
            s_MockCallCount = 0;
            s_MockBatchSizes.Clear();
            s_MockBakeColors.Clear();
            s_MockMirrored.Clear();
        }

        [UnmanagedCallersOnly]
        static uint MockBuildAndUploadSpriteBatch(void* itemsPtr, uint itemCount, void* outChunksPtr, uint maxChunks)
        {
            if (itemsPtr == null || outChunksPtr == null || itemCount == 0 || maxChunks == 0)
                return 0;
            var items = (Native.NativeSpriteBatchItem*)itemsPtr;
            var chunks = (Native.NativeSpriteBatchChunk*)outChunksPtr;
            s_MockCallCount++;
            s_MockBatchSizes.Add((int)itemCount);
            s_MockBakeColors.Add(items[0].BakeColor);
            s_MockMirrored.Add(items[0].Mirrored);
            chunks[0] = new Native.NativeSpriteBatchChunk
            {
                MeshHandle = s_MockNextHandle++,
                FirstItem = 0,
                ItemCount = itemCount,
                Triangles = itemCount * 2u,
                Vertices = itemCount * 4u,
            };
            return 1u;
        }

        T Track<T>(T obj) where T : Object
        {
            if (obj != null) m_Owned.Add(obj);
            return obj;
        }

        public void Dispose()
        {
            for (int i = m_Owned.Count - 1; i >= 0; i--)
                if (m_Owned[i] != null) Object.DestroyImmediate(m_Owned[i]);
            m_Owned.Clear();
            Native.s_TestSpriteBatchOverride = m_PrevOverride;
            ShaderPassInfo.ResetForTests();
            ShaderPassInfo.s_CallForTests = m_PrevShaderPasses;
            SpriteMasking.ClearDomainState();
            GfxStream.Flush();
        }

        Sprite MakeSprite(Texture2D tex, Rect? rect = null)
        {
            var r = rect ?? new Rect(0, 0, tex.width, tex.height);
            return Track(Sprite.Create(tex, r, new Vector2(0.5f, 0.5f), 100f));
        }

        Texture2D MakeTexture(string name = "Tex")
        {
            var t = Track(new Texture2D(16, 16) { name = name });
            t.Apply(false, false);
            return t;
        }

        Material MakeSpriteMaterial(string shaderName = "Tests/SpriteDefault", int queue = 3000)
        {
            var sh = Track(UnityEditor.ShaderUtil.CreateShaderAsset($"Shader \"{shaderName}\" {{ SubShader {{ Pass {{ }} }} }}"));
            return Track(new Material(sh) { name = shaderName + "_Mat", renderQueue = queue });
        }

        SpriteRenderer MakeSpriteRenderer(string name, Sprite sprite, Material mat, Vector3 pos,
            Color? color = null, int sortingOrder = 0, SpriteMaskInteraction mask = SpriteMaskInteraction.None)
        {
            var go = Track(new GameObject(name));
            go.transform.position = pos;
            var sr = go.AddComponent<SpriteRenderer>();
            sr.sprite = sprite;
            sr.sharedMaterial = mat;
            sr.color = color ?? Color.white;
            sr.sortingOrder = sortingOrder;
            sr.maskInteraction = mask;
            return sr;
        }

        Camera MakeOrthoCamera()
        {
            var go = Track(new GameObject("Cam"));
            go.transform.position = new Vector3(0f, 0f, -10f);
            var cam = go.AddComponent<Camera>();
            cam.orthographic = true;
            cam.orthographicSize = 10f;
            cam.allowMSAA = false;
            cam.allowHDR = false;
            cam.clearFlags = CameraClearFlags.SolidColor;
            return cam;
        }

        static (int Draws, List<ulong> Meshes, List<float> ModelM00) RenderAndCountDraws(Camera cam)
        {
            // Warm up one-time ShaderPassInfo queries (which flush GfxStream on first lookup)
            // before recording a steady-state frame.
            GfxStream.Flush();
            GfxStream.BeginFrame(320, 180, ColorSpace.Gamma);
            FrameBuilder.RenderCamera(cam, automatic: false);
            GfxStream.EndFrame();
            ResetMock();

            int drawCount = 0;
            var meshes = new List<ulong>();
            var m00s = new List<float>();
            GfxStream.Flush();
            GfxStream.BeginFrame(320, 180, ColorSpace.Gamma);
            FrameBuilder.RenderCamera(cam, automatic: false);
            var data = GfxStream.Recorded;
            int pos = 0;
            while (pos < data.Length)
            {
                byte op = data[pos++];
                if (op == 9) // DrawOp
                {
                    drawCount++;
                    meshes.Add(BitConverter.ToUInt64(data.Slice(pos, 8)));
                    m00s.Add(BitConverter.ToSingle(data.Slice(pos + 24, 4)));
                }
                pos = SkipOp(data, op, pos);
                if (pos < 0) break;
            }
            GfxStream.EndFrame();
            return (drawCount, meshes, m00s);
        }

        static int SkipOp(ReadOnlySpan<byte> buf, byte op, int pos)
        {
            switch (op)
            {
                case 1: return pos + 16; // BeginFrame
                case 2: return pos; // EndFrame
                case 3: return pos + 24; // SetTarget
                case 4: return pos + 25; // Clear
                case 5: return pos + 16; // Viewport
                case 6: // Camera: view(64)+proj(64)+flags(4)+optional clip(8)
                {
                    uint flags = BitConverter.ToUInt32(buf.Slice(pos + 128, 4));
                    return pos + 132 + ((flags & 512) != 0 ? 8 : 0);
                }
                case 7: // GlobalProperty
                    pos += 4;
                    return SkipPropValue(buf, pos);
                case 8: return pos + 5; // Keyword
                case 9: // Draw
                {
                    pos += 24 + 64 + 16 + 8;
                    byte flags = buf[pos++];
                    pos += 16; // clip
                    if ((flags & 32) == 0)
                    {
                        uint n = BitConverter.ToUInt32(buf.Slice(pos, 4));
                        pos += 4;
                        for (uint i = 0; i < n; i++)
                        {
                            pos += 4;
                            pos = SkipPropValue(buf, pos);
                        }
                    }
                    return pos;
                }
                case 17: return pos + 8; // DepthBias
                case 18: // StateOverride
                {
                    byte active = buf[pos++];
                    return active == 0 ? pos : pos + 35;
                }
                case 19: return pos + 4; // ColorSpace
                case 41: return pos + 4; // DefaultRenderingLayer
                case 44: // DefineString: id(4)+len(4)+bytes
                {
                    int len = (int)BitConverter.ToUInt32(buf.Slice(pos + 4, 4));
                    return pos + 8 + len;
                }
                case 47: return pos + 1; // SrpBatching
                case 48: return pos + 1; // ViewportTag
                default:
                    throw new InvalidOperationException($"Unexpected opcode {op} at offset {pos - 1}");
            }
        }

        static int SkipPropValue(ReadOnlySpan<byte> buf, int pos)
        {
            byte kind = buf[pos++];
            switch (kind)
            {
                case 0: return pos + 4; // FloatKind
                case 1: return pos + 16; // VectorKind
                case 2: return pos + 24; // TextureKind
                case 3: return pos + 4; // IntKind
                case 4: return pos + 64; // MatrixKind
                case 5: return pos + 8; // BufferKind
                case 6: // ArrayKind
                {
                    byte elem = buf[pos++];
                    int len = (int)BitConverter.ToUInt32(buf.Slice(pos, 4));
                    pos += 4;
                    int stride = elem == 0 ? 4 : elem == 1 ? 16 : 64;
                    return pos + len * stride;
                }
                default:
                    throw new InvalidOperationException($"Unexpected property kind {kind} at offset {pos - 1}");
            }
        }

        [Fact]
        public void AdjacentCompatibleSpritesWithDifferentColorsMergeIntoSingleDraw()
        {
            var cam = MakeOrthoCamera();
            var tex = MakeTexture("AtlasA");
            var mat = MakeSpriteMaterial();
            var sp1 = MakeSprite(tex, new Rect(0, 0, 8, 8));
            var sp2 = MakeSprite(tex, new Rect(8, 0, 8, 8));

            MakeSpriteRenderer("S0", sp1, mat, new Vector3(-2, 0, 0), Color.red, sortingOrder: 0);
            MakeSpriteRenderer("S1", sp2, mat, new Vector3(0, 0, 0), Color.green, sortingOrder: 1);
            MakeSpriteRenderer("S2", sp1, mat, new Vector3(2, 0, 0), new Color(0.5f, 0.5f, 0.5f, 0.3f), sortingOrder: 2);

            var (draws, meshes, _) = RenderAndCountDraws(cam);
            Assert.Equal(1, draws);
            Assert.Single(s_MockBatchSizes, 3);
            Assert.Equal(1, s_MockBakeColors[0]);
            Assert.Equal(MockBatchHandleBase, meshes[0]);
        }

        [Fact]
        public void SplitsOnMaterialTextureCustomMpbAndDisableBatchingBoundaries()
        {
            var cam = MakeOrthoCamera();
            var texA = MakeTexture("AtlasA");
            var texB = MakeTexture("AtlasB");
            var matA = MakeSpriteMaterial("Tests/SpriteA");
            var matB = MakeSpriteMaterial("Tests/SpriteB");
            var matNoBatch = MakeSpriteMaterial("Tests/SpriteDisableBatch");
            var spA = MakeSprite(texA);
            var spB = MakeSprite(texB);

            // 2 adjacent sprites on (matA, texA) -> batch #1 (size 2)
            MakeSpriteRenderer("A0", spA, matA, new Vector3(-4, 0, 0), sortingOrder: 0);
            MakeSpriteRenderer("A1", spA, matA, new Vector3(-3, 0, 0), sortingOrder: 1);
            // 1 sprite with custom MPB on (matA, texA) -> breaks batch! (draw #2)
            var srMpb = MakeSpriteRenderer("A_MPB", spA, matA, new Vector3(-2, 0, 0), sortingOrder: 2);
            var mpb = new MaterialPropertyBlock();
            mpb.SetFloat("_Flash", 1.0f);
            srMpb.SetPropertyBlock(mpb);
            // 2 adjacent sprites on (matA, texB) -> batch #2 (size 2, draw #3)
            MakeSpriteRenderer("B0", spB, matA, new Vector3(-1, 0, 0), sortingOrder: 3);
            MakeSpriteRenderer("B1", spB, matA, new Vector3(0, 0, 0), sortingOrder: 4);
            // 2 adjacent sprites on (matB, texB) -> batch #3 (size 2, draw #4)
            MakeSpriteRenderer("C0", spB, matB, new Vector3(1, 0, 0), sortingOrder: 5);
            MakeSpriteRenderer("C1", spB, matB, new Vector3(2, 0, 0), sortingOrder: 6);
            // 2 adjacent sprites on DisableBatching="True" -> NEVER batch (draws #5 and #6)
            MakeSpriteRenderer("D0", spA, matNoBatch, new Vector3(3, 0, 0), sortingOrder: 7);
            MakeSpriteRenderer("D1", spA, matNoBatch, new Vector3(4, 0, 0), sortingOrder: 8);

            var (draws, _, _) = RenderAndCountDraws(cam);
            Assert.Equal(6, draws);
            Assert.Equal(new[] { 2, 2, 2 }, s_MockBatchSizes);
        }

        [Fact]
        public void SplitsOnSpriteMaskInteractionAndCustomMaskRangeWhileMergingSameMaskRun()
        {
            var cam = MakeOrthoCamera();
            var tex = MakeTexture("Atlas");
            var mat = MakeSpriteMaterial();
            var sp = MakeSprite(tex);

            // Mask covering sortingOrder in (0, 5]
            var maskGo = Track(new GameObject("Mask"));
            var mask = maskGo.AddComponent<SpriteMask>();
            mask.sprite = sp;
            mask.sharedMaterial = MakeSpriteMaterial("Sprites/Mask");
            mask.isCustomRangeActive = true;
            mask.backSortingOrder = 0;
            mask.frontSortingOrder = 5;

            // 2 unmasked sprites at order 0 -> 1 batch
            MakeSpriteRenderer("U0", sp, mat, new Vector3(-3, 0, 0), sortingOrder: 0, mask: SpriteMaskInteraction.None);
            MakeSpriteRenderer("U1", sp, mat, new Vector3(-2, 0, 0), sortingOrder: 0, mask: SpriteMaskInteraction.None);
            // 2 VisibleInsideMask sprites inside mask range (orders 2, 3) -> 1 mask write + 1 merged batch
            MakeSpriteRenderer("M0", sp, mat, new Vector3(-1, 0, 0), sortingOrder: 2, mask: SpriteMaskInteraction.VisibleInsideMask);
            MakeSpriteRenderer("M1", sp, mat, new Vector3(0, 0, 0), sortingOrder: 3, mask: SpriteMaskInteraction.VisibleInsideMask);
            // 2 VisibleInsideMask sprites AFTER mask frontSortingOrder (orders 6, 7) -> 1 mask decrement + 1 merged batch
            MakeSpriteRenderer("O0", sp, mat, new Vector3(1, 0, 0), sortingOrder: 6, mask: SpriteMaskInteraction.VisibleInsideMask);
            MakeSpriteRenderer("O1", sp, mat, new Vector3(2, 0, 0), sortingOrder: 7, mask: SpriteMaskInteraction.VisibleInsideMask);

            var (draws, _, _) = RenderAndCountDraws(cam);
            // 3 merged sprite batches + 1 mask increment + 1 mask decrement = 5 draws
            Assert.Equal(5, draws);
            Assert.Equal(new[] { 2, 2, 2 }, s_MockBatchSizes);
        }

        [Fact]
        public void SpriteColorShaderMergesIdenticalColorsAndSplitsOnColorChange()
        {
            var cam = MakeOrthoCamera();
            var tex = MakeTexture("Atlas");
            var mat = MakeSpriteMaterial("Tests/SpriteUsesSpriteColor");
            var sp = MakeSprite(tex);

            MakeSpriteRenderer("C0", sp, mat, new Vector3(-2, 0, 0), Color.red, sortingOrder: 0);
            MakeSpriteRenderer("C1", sp, mat, new Vector3(-1, 0, 0), Color.red, sortingOrder: 1);
            MakeSpriteRenderer("C2", sp, mat, new Vector3(0, 0, 0), Color.blue, sortingOrder: 2);
            MakeSpriteRenderer("C3", sp, mat, new Vector3(1, 0, 0), Color.blue, sortingOrder: 3);

            var (draws, _, _) = RenderAndCountDraws(cam);
            Assert.Equal(2, draws);
            Assert.Equal(new[] { 2, 2 }, s_MockBatchSizes);
            Assert.Equal(new byte[] { 0, 0 }, s_MockBakeColors);
        }

        [Fact]
        public void MirroredScaleSpritesSplitFromPositiveAndEmitNegativeXModel()
        {
            var cam = MakeOrthoCamera();
            var tex = MakeTexture("Atlas");
            var mat = MakeSpriteMaterial();
            var sp = MakeSprite(tex);

            var p0 = MakeSpriteRenderer("P0", sp, mat, new Vector3(-2, 0, 0), sortingOrder: 0);
            var p1 = MakeSpriteRenderer("P1", sp, mat, new Vector3(-1, 0, 0), sortingOrder: 1);
            var n0 = MakeSpriteRenderer("N0", sp, mat, new Vector3(1, 0, 0), sortingOrder: 2);
            n0.transform.localScale = new Vector3(-1f, 1f, 1f);
            var n1 = MakeSpriteRenderer("N1", sp, mat, new Vector3(2, 0, 0), sortingOrder: 3);
            n1.transform.localScale = new Vector3(-2f, 1f, 1f);

            var (draws, _, m00s) = RenderAndCountDraws(cam);
            Assert.Equal(2, draws);
            Assert.Equal(new[] { 2, 2 }, s_MockBatchSizes);
            Assert.Equal(new byte[] { 0, 1 }, s_MockMirrored);
            Assert.Equal(1f, m00s[0]);
            Assert.Equal(-1f, m00s[1]);
            _ = (p0, p1);
        }

        [Fact]
        public void SortingGroupSplitsNonAdjacentRunsAndPreservesOrder()
        {
            var cam = MakeOrthoCamera();
            var texA = MakeTexture("AtlasA");
            var texB = MakeTexture("AtlasB");
            var mat = MakeSpriteMaterial();
            var spA = MakeSprite(texA);
            var spB = MakeSprite(texB);

            var g1 = Track(new GameObject("Group1"));
            var sg1 = g1.AddComponent<SortingGroup>();
            sg1.sortingOrder = 1;
            var s1a = MakeSpriteRenderer("G1_A", spA, mat, new Vector3(-2, 0, 0), sortingOrder: 0);
            s1a.transform.SetParent(g1.transform, false);
            var s1b = MakeSpriteRenderer("G1_B", spA, mat, new Vector3(-1, 0, 0), sortingOrder: 1);
            s1b.transform.SetParent(g1.transform, false);

            var g2 = Track(new GameObject("Group2"));
            var sg2 = g2.AddComponent<SortingGroup>();
            sg2.sortingOrder = 2;
            var s2 = MakeSpriteRenderer("G2_B", spB, mat, new Vector3(0, 0, 0), sortingOrder: 0);
            s2.transform.SetParent(g2.transform, false);

            var g3 = Track(new GameObject("Group3"));
            var sg3 = g3.AddComponent<SortingGroup>();
            sg3.sortingOrder = 3;
            var s3a = MakeSpriteRenderer("G3_A", spA, mat, new Vector3(1, 0, 0), sortingOrder: 0);
            s3a.transform.SetParent(g3.transform, false);
            var s3b = MakeSpriteRenderer("G3_B", spA, mat, new Vector3(2, 0, 0), sortingOrder: 1);
            s3b.transform.SetParent(g3.transform, false);

            var (draws, _, _) = RenderAndCountDraws(cam);
            // Group1 (2x texA -> 1 batch), Group2 (1x texB -> 1 draw), Group3 (2x texA -> 1 batch)
            Assert.Equal(3, draws);
            Assert.Equal(new[] { 2, 2 }, s_MockBatchSizes);
        }

        [Fact]
        public void SameCanvasAdjacentRenderersMergeAndSplitOnClipRectOrTexture()
        {
            var cam = MakeOrthoCamera();
            var texA = MakeTexture("UiAtlasA");
            var texB = MakeTexture("UiAtlasB");
            var mat = MakeSpriteMaterial("UI/Default");

            var canvasGo = Track(new GameObject("Canvas"));
            var canvas = canvasGo.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceCamera;
            canvas.worldCamera = cam;

            CanvasRenderer AddUiQuad(string name, Texture2D tex, Vector3 localPos, Rect? clipRect = null)
            {
                var go = Track(new GameObject(name));
                go.transform.SetParent(canvasGo.transform, false);
                go.transform.localPosition = localPos;
                var cr = go.AddComponent<CanvasRenderer>();
                var mesh = Track(new Mesh
                {
                    vertices = new[]
                    {
                        new Vector3(-10f, -10f, 0f),
                        new Vector3(-10f, 10f, 0f),
                        new Vector3(10f, 10f, 0f),
                        new Vector3(10f, -10f, 0f),
                    },
                    uv = new[] { Vector2.zero, Vector2.up, Vector2.one, Vector2.right },
                    colors = new[] { Color.white, Color.white, Color.white, Color.white },
                    triangles = new[] { 0, 1, 2, 2, 3, 0 },
                });
                cr.SetMesh(mesh);
                cr.materialCount = 1;
                cr.SetMaterial(mat, 0);
                cr.SetTexture(tex);
                if (clipRect.HasValue) cr.EnableRectClipping(clipRect.Value);
                return cr;
            }

            // 2 unclipped quads on texA -> 1 merged batch
            AddUiQuad("U0", texA, new Vector3(-20, 0, 0));
            AddUiQuad("U1", texA, new Vector3(0, 0, 0));
            // 2 clipped quads with same clip rect on texA -> 1 merged batch
            AddUiQuad("C0", texA, new Vector3(20, 0, 0), new Rect(-50, -50, 100, 100));
            AddUiQuad("C1", texA, new Vector3(40, 0, 0), new Rect(-50, -50, 100, 100));
            // 1 unclipped quad on texB -> separate draw
            AddUiQuad("B0", texB, new Vector3(60, 0, 0));

            var (draws, _, _) = RenderAndCountDraws(cam);
            Assert.Equal(3, draws);
            Assert.Equal(new[] { 2, 2 }, s_MockBatchSizes);
        }

        [Fact]
        public void NativeSpriteBatchAbiLayoutMatchesRust()
        {
            Assert.Equal(96, Marshal.SizeOf<Native.NativeSpriteBatchItem>());
            Assert.Equal(0, Marshal.OffsetOf<Native.NativeSpriteBatchItem>(nameof(Native.NativeSpriteBatchItem.MeshHandle)).ToInt32());
            Assert.Equal(8, Marshal.OffsetOf<Native.NativeSpriteBatchItem>(nameof(Native.NativeSpriteBatchItem.Model)).ToInt32());
            Assert.Equal(72, Marshal.OffsetOf<Native.NativeSpriteBatchItem>(nameof(Native.NativeSpriteBatchItem.Color)).ToInt32());
            Assert.Equal(88, Marshal.OffsetOf<Native.NativeSpriteBatchItem>(nameof(Native.NativeSpriteBatchItem.BakeColor)).ToInt32());
            Assert.Equal(89, Marshal.OffsetOf<Native.NativeSpriteBatchItem>(nameof(Native.NativeSpriteBatchItem.Mirrored)).ToInt32());

            Assert.Equal(24, Marshal.SizeOf<Native.NativeSpriteBatchChunk>());
            Assert.Equal(0, Marshal.OffsetOf<Native.NativeSpriteBatchChunk>(nameof(Native.NativeSpriteBatchChunk.MeshHandle)).ToInt32());
            Assert.Equal(8, Marshal.OffsetOf<Native.NativeSpriteBatchChunk>(nameof(Native.NativeSpriteBatchChunk.FirstItem)).ToInt32());
            Assert.Equal(12, Marshal.OffsetOf<Native.NativeSpriteBatchChunk>(nameof(Native.NativeSpriteBatchChunk.ItemCount)).ToInt32());
            Assert.Equal(16, Marshal.OffsetOf<Native.NativeSpriteBatchChunk>(nameof(Native.NativeSpriteBatchChunk.Triangles)).ToInt32());
            Assert.Equal(20, Marshal.OffsetOf<Native.NativeSpriteBatchChunk>(nameof(Native.NativeSpriteBatchChunk.Vertices)).ToInt32());
        }

        [Fact]
        public void GrabPassAndNullShaderPassInfoRefuseBatching()
        {
            var cam = MakeOrthoCamera();
            var tex = MakeTexture("Atlas");
            var sp = MakeSprite(tex);
            var grabMat = MakeSpriteMaterial("Tests/SpriteGrabPass");
            var nullInfoMat = MakeSpriteMaterial("Tests/SpriteNullPassInfo");

            MakeSpriteRenderer("G0", sp, grabMat, new Vector3(-2, 0, 0), sortingOrder: 0);
            MakeSpriteRenderer("G1", sp, grabMat, new Vector3(-1, 0, 0), sortingOrder: 1);
            MakeSpriteRenderer("N0", sp, nullInfoMat, new Vector3(1, 0, 0), sortingOrder: 2);
            MakeSpriteRenderer("N1", sp, nullInfoMat, new Vector3(2, 0, 0), sortingOrder: 3);

            // ShaderPassInfo.OfName flushes GfxStream on uncached null-info lookups, so verify
            // total draw count via RenderStats across the full camera render.
            Unbound.Runtime.Profiling.RenderStats.EndFrame();
            GfxStream.Flush();
            GfxStream.BeginFrame(320, 180, ColorSpace.Gamma);
            FrameBuilder.RenderCamera(cam, automatic: false);
            GfxStream.EndFrame();
            Unbound.Runtime.Profiling.RenderStats.EndFrame();

            Assert.Equal(4, Unbound.Runtime.Profiling.RenderStats.LastDraws);
            Assert.Empty(s_MockBatchSizes);
        }

        [Fact]
        public void CanvasClipVariantIsSharedFollowsParentAndCleansUpOnDestroy()
        {
            var sh = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/UiClipShare\" { Properties { _Val (\"Val\", Float) = 0 } SubShader { Pass { } } }"));
            var parentMat = Track(new Material(sh) { name = "Parent" });
            parentMat.SetFloat("_Val", 0.25f);
            var childMat = new Material(parentMat) { name = "Child", parent = parentMat };

            var goA = Track(new GameObject("CrA"));
            var crA = goA.AddComponent<CanvasRenderer>();
            var goB = Track(new GameObject("CrB"));
            var crB = goB.AddComponent<CanvasRenderer>();

            crA.EnableRectClipping(new Rect(0, 0, 10, 10));
            crB.EnableRectClipping(new Rect(5, 5, 20, 20));

            var vA = crA.CanvasMaterial(childMat);
            var vB = crB.CanvasMaterial(childMat);
            Assert.Same(vA, vB);
            Assert.NotSame(childMat, vA);
            Assert.True(vA.IsKeywordEnabled("UNITY_UI_CLIP_RECT"));
            Assert.False(childMat.IsKeywordEnabled("UNITY_UI_CLIP_RECT"));
            Assert.Equal(0.25f, vA.GetFloat("_Val"));

            // Parent mutation propagates cleanly through Inherit() -> ResetToCopyOf().
            parentMat.SetFloat("_Val", 0.75f);
            var vUpdated = crA.CanvasMaterial(childMat);
            Assert.Same(vA, vUpdated);
            Assert.Equal(0.75f, vUpdated.GetFloat("_Val"));
            Assert.True(vUpdated.IsKeywordEnabled("UNITY_UI_CLIP_RECT"));

            // Disabling clipping returns the source material directly.
            crA.DisableRectClipping();
            Assert.Same(childMat, crA.CanvasMaterial(childMat));

            // Destroying the source material destroys its shared clip variant.
            Object.DestroyImmediate(childMat);
            Assert.True(vA.m_Destroyed);
        }

        [Fact]
        public void TilemapRendererIndividualModeBatchesCellsAndChunkModeStaysSingleDraw()
        {
            var cam = MakeOrthoCamera();
            var tex = MakeTexture("Tiles");
            var mat = MakeSpriteMaterial();
            var sp = MakeSprite(tex);

            var gridGo = Track(new GameObject("Grid"));
            gridGo.AddComponent<Grid>();

            var tmGo = Track(new GameObject("Tilemap"));
            tmGo.transform.SetParent(gridGo.transform, false);
            var tm = tmGo.AddComponent<UnityEngine.Tilemaps.Tilemap>();
            var tr = tmGo.AddComponent<UnityEngine.Tilemaps.TilemapRenderer>();
            tr.sharedMaterial = mat;
            tr.mode = UnityEngine.Tilemaps.TilemapRenderer.Mode.Individual;

            var tile = Track(ScriptableObject.CreateInstance<UnityEngine.Tilemaps.Tile>());
            tile.sprite = sp;
            tm.SetTile(new Vector3Int(0, 0, 0), tile);
            tm.SetTile(new Vector3Int(1, 0, 0), tile);
            tm.SetTile(new Vector3Int(2, 0, 0), tile);

            var (indivDraws, _, _) = RenderAndCountDraws(cam);
            Assert.Equal(1, indivDraws);
            Assert.Single(s_MockBatchSizes, 3);

            tr.mode = UnityEngine.Tilemaps.TilemapRenderer.Mode.Chunk;
            var (chunkDraws, _, _) = RenderAndCountDraws(cam);
            Assert.Equal(1, chunkDraws);
            Assert.Empty(s_MockBatchSizes);
        }

        [Fact]
        public void SrpDrawRendererListRefusesSpriteBatchingWhenOverrideShaderIsSet()
        {
            var cam = MakeOrthoCamera();
            var tex = MakeTexture("Atlas");
            var sp = MakeSprite(tex);
            var mat = MakeSpriteMaterial("Tests/SpriteDefault");
            var overrideShader = Track(UnityEditor.ShaderUtil.CreateShaderAsset(
                "Shader \"Tests/SpriteDisableBatch\" { SubShader { Tags { \"DisableBatching\"=\"True\" } Pass { } } }"));

            MakeSpriteRenderer("S0", sp, mat, new Vector3(-1, 0, 0), sortingOrder: 0);
            MakeSpriteRenderer("S1", sp, mat, new Vector3(1, 0, 0), sortingOrder: 1);

            int RunSrpDraw(Shader ovShader)
            {
                var ctx = new ScriptableRenderContext();
                Assert.True(cam.TryGetCullingParameters(out var cp));
                var culling = ctx.Cull(ref cp);
                var ds = new DrawingSettings(new ShaderTagId("SRPDefaultUnlit"), new SortingSettings(cam))
                {
                    overrideShader = ovShader,
                    overrideShaderPassIndex = 0,
                };
                var fs = new FilteringSettings(RenderQueueRange.all);

                // Warm up ShaderPassInfo once before recording.
                GfxStream.Flush();
                GfxStream.BeginFrame(320, 180, ColorSpace.Gamma);
                ctx.DrawRenderers(culling, ref ds, ref fs);
                ctx.Submit();
                GfxStream.EndFrame();
                ResetMock();

                GfxStream.Flush();
                GfxStream.BeginFrame(320, 180, ColorSpace.Gamma);
                ctx.DrawRenderers(culling, ref ds, ref fs);
                ctx.Submit();
                var data = GfxStream.Recorded;
                int draws = 0;
                int pos = 0;
                while (pos < data.Length)
                {
                    byte op = data[pos++];
                    if (op == 9) draws++;
                    pos = SkipOp(data, op, pos);
                    if (pos < 0) break;
                }
                GfxStream.EndFrame();
                return draws;
            }

            // Control: without overrideShader, both sprites batch into 1 draw.
            int batchedDraws = RunSrpDraw(null);
            Assert.Equal(1, batchedDraws);
            Assert.Single(s_MockBatchSizes, 2);

            // With overrideShader set, Path 4 refuses batching and emits 2 draws.
            int overrideDraws = RunSrpDraw(overrideShader);
            Assert.Equal(2, overrideDraws);
            Assert.Empty(s_MockBatchSizes);
        }
    }
}
