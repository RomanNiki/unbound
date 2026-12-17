using System;
using System.Collections.Generic;
using System.Reflection;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.TerrainTools;
using UnityEngine;
using UnityEngine.TerrainTools;
using Xunit;
using Object = UnityEngine.Object;

namespace UnityEngine.Tests
{
    [Collection(CollectibleContexts.Name)]
    public class EditorTerrainPaintContextTests
    {
        static Terrain MakeTerrain(string name, Vector3 pos, Vector3 size, List<Object> cleanup,
            int heightmapRes = 33, int alphamapRes = 16, int detailRes = 16)
        {
            var data = new TerrainData
            {
                heightmapResolution = heightmapRes,
                size = size,
                alphamapResolution = alphamapRes,
            };
            data.SetDetailResolution(detailRes, 8);
            cleanup.Add(data);
            var go = new GameObject(name);
            cleanup.Add(go);
            go.transform.position = pos;
            var terrain = go.AddComponent<Terrain>();
            terrain.terrainData = data;
            return terrain;
        }

        static void DisposeAll(List<Object> cleanup)
        {
            for (int i = cleanup.Count - 1; i >= 0; i--)
                if (cleanup[i] != null)
                    Object.DestroyImmediate(cleanup[i]);
            cleanup.Clear();
        }

        [Fact]
        public void BrushTransform_OrthogonalShearedSingularAndFromRect()
        {
            using var pin = TestRelease.Pin("6000.0.71f1");

            var ortho = new BrushTransform(new Vector2(10f, 20f), new Vector2(4f, 0f), new Vector2(0f, 8f));
            Assert.Equal(new Vector2(0.25f, 0f), ortho.targetX);
            Assert.Equal(new Vector2(0f, 0.125f), ortho.targetY);
            Assert.Equal(new Vector2(-2.5f, -2.5f), ortho.targetOrigin);
            Assert.Equal(new Rect(10f, 20f, 4f, 8f), ortho.GetBrushXYBounds());
            Assert.Equal(new Vector2(11f, 24f), ortho.FromBrushUV(new Vector2(0.25f, 0.5f)));
            Assert.Equal(new Vector2(0.25f, 0.5f), ortho.ToBrushUV(new Vector2(11f, 24f)));

            var shear = new BrushTransform(new Vector2(5f, -3f), new Vector2(10f, 4f), new Vector2(-2f, 8f));
            Vector2 uv = new Vector2(0.3f, 0.7f);
            Vector2 rt = shear.ToBrushUV(shear.FromBrushUV(uv));
            Assert.InRange(Mathf.Abs(rt.x - uv.x), 0f, 1e-5f);
            Assert.InRange(Mathf.Abs(rt.y - uv.y), 0f, 1e-5f);

            var singular = new BrushTransform(new Vector2(1f, 2f), new Vector2(2f, 4f), new Vector2(1f, 2f));
            Assert.Equal(new Vector2(2f, -4f), singular.targetX);
            Assert.Equal(new Vector2(-1f, 2f), singular.targetY);
            Assert.Equal(new Vector2(0f, 0f), singular.targetOrigin);

            var fromRect = BrushTransform.FromRect(new Rect(10f, 20f, 30f, 40f));
            Assert.Equal(new Vector2(10f, 20f), fromRect.brushOrigin);
            Assert.Equal(new Vector2(30f, 0f), fromRect.brushU);
            Assert.Equal(new Vector2(0f, 40f), fromRect.brushV);
            Assert.Equal(new Rect(10f, 20f, 30f, 40f), fromRect.GetBrushXYBounds());
        }

        [Fact]
        public void PaintContextAndUtility_MultiTileBoundsMaterialsAndAlphamap()
        {
            using var pin = TestRelease.Pin("6000.0.71f1");
            var cleanup = new List<Object>();
            try
            {
                Assert.Equal(32766f / 65535f, PaintContext.kNormalizedHeightScale);
                Assert.Equal(1, PaintContext.ClampContextResolution(-10));
                Assert.Equal(1, PaintContext.ClampContextResolution(0));
                Assert.Equal(256, PaintContext.ClampContextResolution(256));
                Assert.Equal(8192, PaintContext.ClampContextResolution(99999));

                var mPaint = TerrainPaintUtility.GetBuiltinPaintMaterial();
                Assert.NotNull(mPaint);
                Assert.Same(mPaint, TerrainPaintUtility.GetBuiltinPaintMaterial());
                Assert.Equal("Hidden/TerrainEngine/PaintHeight", mPaint.shader.name);
                Assert.Equal("Hidden/TerrainEngine/TerrainBlitCopyZWrite", TerrainPaintUtility.GetBlitMaterial().shader.name);
                Assert.Equal("Hidden/TerrainEngine/HeightBlitCopy", TerrainPaintUtility.GetHeightBlitMaterial().shader.name);
                Assert.Equal("Hidden/TerrainEngine/TerrainLayerUtils", TerrainPaintUtility.GetCopyTerrainLayerMaterial().shader.name);
                Assert.Equal("Hidden/TerrainEngine/BrushPreview", TerrainPaintUtilityEditor.GetDefaultBrushPreviewMaterial().shader.name);

                TerrainPaintUtility.GetBrushWorldSizeLimits(out float min0, out float max0, 100f, 0);
                Assert.Equal(100f, min0);
                Assert.Equal(100f, max0);
                TerrainPaintUtility.GetBrushWorldSizeLimits(out float minC, out float maxC, 200f, 100, 2, 500);
                Assert.Equal(4f, minC);
                Assert.Equal(1000f, maxC);

                var t00 = MakeTerrain("T00", new Vector3(0f, 10f, 0f), new Vector3(100f, 50f, 100f), cleanup);
                var t10 = MakeTerrain("T10", new Vector3(100f, 5f, 0f), new Vector3(100f, 80f, 100f), cleanup);
                var t01 = MakeTerrain("T01", new Vector3(0f, 20f, 100f), new Vector3(100f, 40f, 100f), cleanup);
                var t11 = MakeTerrain("T11", new Vector3(100f, 0f, 100f), new Vector3(100f, 100f, 100f), cleanup);
                t00.SetNeighbors(null, t01, t10, null);
                t10.SetNeighbors(t00, t11, null, null);
                t01.SetNeighbors(null, null, t11, t00);
                t11.SetNeighbors(t01, null, null, t10);

                var pc = PaintContext.CreateFromBounds(t00, new Rect(80f, 80f, 40f, 40f), 16, 16, 0, true, true);
                Assert.Same(t00, pc.originTerrain);
                Assert.Equal(4, pc.terrainCount);
                Assert.Equal(0f, pc.heightWorldSpaceMin);
                Assert.Equal(100f, pc.heightWorldSpaceSize);

                var layer0 = new TerrainLayer { name = "L0" };
                var layer1 = new TerrainLayer { name = "L1" };
                cleanup.Add(layer0);
                cleanup.Add(layer1);

                Assert.Equal(-1, TerrainPaintUtility.FindTerrainLayerIndex(t00, layer0));
                Assert.Null(TerrainPaintUtility.BeginPaintTexture(t00, new Rect(0, 0, 50, 50), null));
                Assert.Throws<ArgumentException>(() => TerrainPaintUtility.GetTerrainAlphaMapChecked(t00, 5));
                Assert.Same(Texture2D.blackTexture, TerrainPaintUtility.GetTerrainAlphaMapChecked(t00, -1));
                Assert.Same(Texture2D.blackTexture, t00.terrainData.GetAlphamapTexture(-1));

                Assert.Equal(0, TerrainPaintUtility.AddTerrainLayer(t00, layer0));
                Assert.Equal(0, TerrainPaintUtility.FindTerrainLayerIndex(t00, layer0));
                Assert.NotNull(TerrainPaintUtility.GetTerrainAlphaMapChecked(t00, 0));

                var pcAlpha = TerrainPaintUtility.BeginPaintTexture(t00, new Rect(10, 10, 20, 20), layer1);
                Assert.NotNull(pcAlpha);
                Assert.Equal(2, t00.terrainData.terrainLayers.Length);
                Assert.Equal(1, TerrainPaintUtility.FindTerrainLayerIndex(t00, layer1));
                TerrainPaintUtility.ReleaseContextResources(pcAlpha);
                Assert.Null(pcAlpha.sourceRenderTexture);
                Assert.Null(pcAlpha.destinationRenderTexture);

                // TerrainPaintUtilityEditor undo deduplication per group
                Undo.IncrementCurrentGroup();
                TerrainPaintUtilityEditor.UpdateTerrainDataUndo(t00.terrainData, "UndoFirst");
                Assert.Equal("UndoFirst", Undo.GetCurrentGroupName());
                TerrainPaintUtilityEditor.UpdateTerrainDataUndo(t00.terrainData, "UndoSecondIgnored");
                Assert.Equal("UndoFirst", Undo.GetCurrentGroupName());
                Undo.IncrementCurrentGroup();
                TerrainPaintUtilityEditor.UpdateTerrainDataUndo(t00.terrainData, "UndoNextGroup");
                Assert.Equal("UndoNextGroup", Undo.GetCurrentGroupName());

                // DrawBrushPreview vertSkip halving and uniforms
                var hugePc = new PaintContext(t00, new RectInt(0, 0, 3000, 3000), 33, 33, true, true);
                hugePc.CreateRenderTargets(RenderTextureFormat.R8);
                var mat = new Material(Shader.Find("Hidden/TerrainEngine/BrushPreview"));
                cleanup.Add(mat);
                var brush = new Texture2D(4, 4, TextureFormat.RGBA32, false, true);
                cleanup.Add(brush);
                var xform = TerrainPaintUtility.CalculateBrushTransform(t00, new Vector2(0.5f, 0.5f), 20f, 0f);
                TerrainPaintUtilityEditor.DrawBrushPreview(hugePc, TerrainBrushPreviewMode.SourceRenderTexture, brush, xform, mat, 0);
                Vector4 quadRez = mat.GetVector("_QuadRez");
                Assert.True(quadRez.w >= 2f, $"Expected vertSkip >= 2 for 3000x3000 rect, got {quadRez}");
                Assert.True(quadRez.z <= 16777216 / 2f);
                hugePc.Cleanup();
            }
            finally
            {
                DisposeAll(cleanup);
            }
        }

        [Fact]
        public void PaintTreesDetailsAndDetailBrush_QuadrantsBoundsAndRepresentation()
        {
            using var pin = TestRelease.Pin("6000.0.71f1");
            var cleanup = new List<Object>();
            try
            {
                var c = MakeTerrain("C", new Vector3(100, 0, 100), new Vector3(100, 50, 100), cleanup);
                var l = MakeTerrain("L", new Vector3(0, 0, 100), new Vector3(100, 50, 100), cleanup);
                var r = MakeTerrain("R", new Vector3(200, 0, 100), new Vector3(100, 50, 100), cleanup);
                var t = MakeTerrain("T", new Vector3(100, 0, 200), new Vector3(100, 50, 100), cleanup);
                var b = MakeTerrain("B", new Vector3(100, 0, 0), new Vector3(100, 50, 100), cleanup);
                var lt = MakeTerrain("LT", new Vector3(0, 0, 200), new Vector3(100, 50, 100), cleanup);
                c.SetNeighbors(null, t, r, b);
                t.SetNeighbors(lt, null, null, c);

                var ctx = PaintTreesDetailsContext.Create(c, new Vector2(0.2f, 0.8f));
                Assert.Same(c, ctx.neighborTerrains[0]);
                Assert.Null(ctx.neighborTerrains[1]);
                Assert.Same(lt, ctx.neighborTerrains[2]);
                Assert.Same(t, ctx.neighborTerrains[3]);
                Assert.Equal(1.2f, ctx.neighborUvs[2].x, 5);
                Assert.Equal(-0.2f, ctx.neighborUvs[2].y, 5);

                var ctxMid = PaintTreesDetailsContext.Create(c, new Vector2(0.5f, 0.5f));
                Assert.Same(t, ctxMid.neighborTerrains[1]);
                Assert.Same(r, ctxMid.neighborTerrains[3]);

                var boundsEven = new DetailBrushBounds(c.terrainData, ctxMid, 4, 0);
                Assert.Equal(new Vector2Int(6, 6), boundsEven.min);
                Assert.Equal(new Vector2Int(10, 10), boundsEven.max);
                Assert.Equal(new RectInt(8, 8, 4, 4), boundsEven.bounds);
                Assert.Equal(new Vector2Int(2, 3), boundsEven.GetBrushOffset(2, 3));

                var rep = new DetailBrushRepresentation();
                rep.Update(null, 5);
                Assert.Equal(1f, rep.GetStrength(-5, 9));

                var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false, true);
                cleanup.Add(tex);
                for (int y = 0; y < 4; y++)
                    for (int x = 0; x < 4; x++)
                        tex.SetPixel(x, y, new Color((x + y * 4) / 15f, 0f, 0f, 1f));
                tex.Apply(false);

                rep.Update(tex, 3);
                Assert.Equal(1f, rep.GetStrength(1, 1));

                rep.Update(tex, 6);
                float before = rep.GetStrength(0, 0);
                tex.SetPixel(0, 0, Color.white);
                tex.SetPixel(1, 0, Color.white);
                tex.SetPixel(0, 1, Color.white);
                tex.SetPixel(1, 1, Color.white);
                tex.Apply(false);
                rep.Update(tex, 6, forceUpdate: false);
                Assert.Equal(before, rep.GetStrength(0, 0));
                rep.Update(tex, 6, forceUpdate: true);
                Assert.Equal(1f, rep.GetStrength(0, 0));

                var nrTex = new Texture2D(4, 4, TextureFormat.RGBA32, false, true);
                cleanup.Add(nrTex);
                for (int y = 0; y < 4; y++)
                    for (int x = 0; x < 4; x++)
                        nrTex.SetPixel(x, y, new Color(0.25f, 0f, 0f, 1f));
                nrTex.Apply(false, makeNoLongerReadable: true);
                var repNr = new DetailBrushRepresentation();
                repNr.Update(nrTex, 4);
                Assert.InRange(Mathf.Abs(repNr.GetStrength(2, 2) - 64f / 255f), 0f, 0.005f);

                // Contexts + SpriteMetaData
                var igc = new OnInspectorGUIContext();
                igc.ShowBrushesGUI(5, BrushGUIEditFlags.None);
                igc.ShowBrushesGUI(5, BrushGUIEditFlags.All);
                igc.Repaint(RepaintFlags.UI | RepaintFlags.Scene);

                var opc = new OnPaintContext(default, tex, new Vector2(0.3f, 0.7f), 0.8f, 12.5f);
                Assert.Same(tex, opc.brushTexture);
                Assert.False(opc.hitValidTerrain);
                opc.Set(true, default, null, new Vector2(0.1f, 0.2f), 0.4f, 6f);
                Assert.True(opc.hitValidTerrain);
                Assert.Equal(6f, opc.brushSize);

                var osg = new OnSceneGUIContext(null, default, tex, 0.5f, 10f, 42);
                Assert.Equal(42, osg.controlId);
                osg.Set(null, true, default, null, 0.9f, 20f, 99);
                Assert.Equal(99, osg.controlId);

                var smd = new SpriteMetaData
                {
                    name = "SliceA",
                    rect = new Rect(1, 2, 3, 4),
                    alignment = 9,
                    pivot = new Vector2(0.25f, 0.75f),
                    border = new Vector4(1, 2, 3, 4),
                    customData = "abc",
                };
                Assert.Equal("SliceA", smd.name);
                Assert.Equal("abc", smd.customData);
            }
            finally
            {
                DisposeAll(cleanup);
            }
        }

        sealed class DeactivateFlushTool : TerrainPaintToolWithOverlays<DeactivateFlushTool>
        {
            public int ExitCount;
            public override string GetName() => "DeactivateFlushTool";
            public override string GetDescription() => "Test";
            public override void OnExitToolMode() => ExitCount++;
        }

        [Fact]
        public void ApplyDelayedActions_And_OnWillBeDeactivated_SyncsDirtyTerrainAndResetsRenderFlags()
        {
            using var pin = TestRelease.Pin("6000.0.71f1");
            var cleanup = new List<Object>();
            bool sawSynchedHeightmap = false;
            bool sawSynchedHoles = false;
            TerrainCallbacks.HeightmapChangedCallback onHeight = (terrain, region, synched) =>
            {
                if (synched) sawSynchedHeightmap = true;
            };
            TerrainCallbacks.TextureChangedCallback onTex = (terrain, texName, region, synched) =>
            {
                if (synched && texName == TerrainData.HolesTextureName) sawSynchedHoles = true;
            };
            TerrainCallbacks.heightmapChanged += onHeight;
            TerrainCallbacks.textureChanged += onTex;
            try
            {
                var t = MakeTerrain("DelayedT", Vector3.zero, new Vector3(100, 50, 100), cleanup);
                t.editorRenderFlags = TerrainRenderFlags.Heightmap;
                t.terrainData.SetHeightsDelayLOD(0, 0, new float[,] { { 0.5f } });
                t.terrainData.SetHolesDelayLOD(0, 0, new bool[,] { { false } });
                Assert.False(sawSynchedHeightmap);
                Assert.False(sawSynchedHoles);

                // Record both PaintHeightmap and PaintHoles actions on t, then deactivate tool
                var pc = new PaintContext(t, new RectInt(0, 0, 4, 4), 32, 32, false, true);
                pc.CreateRenderTargets(RenderTextureFormat.R8);
                pc.ScatterHoles("TestHoles");
                pc.Cleanup();

                var onPainted = typeof(PaintContext).GetMethod("OnTerrainPainted", BindingFlags.Static | BindingFlags.NonPublic);
                var tileList = (System.Collections.IList)typeof(PaintContext).GetField("m_TerrainTiles", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(pc);
                onPainted.Invoke(null, new object[] { tileList[0], PaintContext.ToolAction.PaintHeightmap });

                var tool = ScriptableObject.CreateInstance<DeactivateFlushTool>();
                cleanup.Add(tool);
                tool.OnWillBeDeactivated();

                Assert.Equal(1, tool.ExitCount);
                Assert.Equal(TerrainRenderFlags.All, t.editorRenderFlags);
                Assert.True(sawSynchedHeightmap);
                Assert.True(sawSynchedHoles);
            }
            finally
            {
                TerrainCallbacks.heightmapChanged -= onHeight;
                TerrainCallbacks.textureChanged -= onTex;
                PaintContext.ClearDomainState();
                DisposeAll(cleanup);
            }
        }

        [Fact]
        public void DomainReload_ResetsPaintContextAndUtilityCachesWhileKeepingEditorUndoHook()
        {
            using var pin = TestRelease.Pin("6000.0.71f1");
            var cleanup = new List<Object>();
            try
            {
                CollectibleContexts.Use("TerrainPaintReloadTestAlc", alc =>
                {
                    var matBefore = TerrainPaintUtility.GetBuiltinPaintMaterial();
                var prevBefore = TerrainPaintUtilityEditor.GetDefaultBrushPreviewMaterial();
                Assert.NotNull(matBefore);
                Assert.NotNull(prevBefore);

                var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("public class DomainPaintMarker { }");
                var refs = new List<Microsoft.CodeAnalysis.MetadataReference>();
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                    if (!a.IsDynamic && !string.IsNullOrEmpty(a.Location) && System.IO.File.Exists(a.Location))
                        refs.Add(Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(a.Location));
                var comp = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
                    "TerrainPaintDomainTestAsm",
                    new[] { tree },
                    refs,
                    new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary));
                using var pe = new System.IO.MemoryStream();
                var emit = comp.Emit(pe);
                Assert.True(emit.Success, string.Join("\n", emit.Diagnostics));
                pe.Position = 0;
                var asm = alc.LoadFromStream(pe);
                var markerType = asm.GetType("DomainPaintMarker");
                var holderType = typeof(DomainBeforePaintHolder<>).MakeGenericType(markerType);
                var holder = Activator.CreateInstance(holderType);
                int domainCalls = 0;
                holderType.GetField("Callback").SetValue(holder, new Action(() => domainCalls++));
                var handler = (Action<PaintContext.ITerrainInfo, PaintContext.ToolAction, string>)
                    Delegate.CreateDelegate(typeof(Action<PaintContext.ITerrainInfo, PaintContext.ToolAction, string>), holder, holderType.GetMethod("OnBeforePaint"));
                PaintContext.onTerrainTileBeforePaint += handler;

                EditStartupDomainReload.StripAllDomainDelegates(alc);
                EditStartupDomainReload.ClearDomainState(alc);

                var matAfter = TerrainPaintUtility.GetBuiltinPaintMaterial();
                var prevAfter = TerrainPaintUtilityEditor.GetDefaultBrushPreviewMaterial();
                Assert.NotSame(matBefore, matAfter);
                Assert.NotSame(prevBefore, prevAfter);

                // Built-in TerrainPaintUtilityEditor hook still fires on AddTerrainLayer after reload,
                // while the old game-domain subscriber was stripped.
                var t = MakeTerrain("ReloadT", Vector3.zero, new Vector3(100, 50, 100), cleanup);
                var layer = new TerrainLayer { name = "ReloadL" };
                cleanup.Add(layer);
                Undo.IncrementCurrentGroup();
                var pc = TerrainPaintUtility.BeginPaintTexture(t, new Rect(0, 0, 20, 20), layer);
                Assert.Equal("Adding Terrain Layer", Undo.GetCurrentGroupName());
                Assert.Equal(0, domainCalls);
                    TerrainPaintUtility.ReleaseContextResources(pc);
                });
            }
            finally
            {
                DisposeAll(cleanup);
            }
        }

        sealed class DomainBeforePaintHolder<T>
        {
            public Action Callback;
            public void OnBeforePaint(PaintContext.ITerrainInfo info, PaintContext.ToolAction action, string undoName) => Callback?.Invoke();
        }

        [Fact]
        public void UnmeasuredRelease_ReportsNotImplementedAndPreservesGetAlphamapTextureException()
        {
            using var pin = TestRelease.Pin(TestRelease.Unmeasured);
            var cleanup = new List<Object>();
            static int HitsOf(string key)
            {
                foreach (var kv in Stubs.HitReport())
                    if (kv.Key == key) return kv.Value;
                return 0;
            }
            string[] keys =
            {
                "UnityEngine.TerrainTools.BrushTransform.ctor",
                "UnityEngine.TerrainTools.PaintContext.ApplyDelayedActions",
                "UnityEngine.TerrainTools.TerrainPaintUtility.GetBuiltinPaintMaterial",
                "UnityEditor.TerrainTools.TerrainPaintUtilityEditor.GetDefaultBrushPreviewMaterial",
                "UnityEditor.TerrainTools.DetailBrushRepresentation.Update",
                "UnityEditor.TerrainTools.OnInspectorGUIContext.ShowBrushesGUI",
            };
            foreach (var k in keys) Stubs.Forget(k);
            Stubs.Forget("UnityEngine.TerrainTools.PaintContext.onTerrainTileBeforePaint");
            try
            {
                var bt = new BrushTransform(Vector2.zero, Vector2.right, Vector2.up);
                Assert.Equal(default, bt.brushOrigin);
                Assert.Equal(default, bt.GetBrushXYBounds());
                Assert.Equal(default, BrushTransform.FromRect(new Rect(0, 0, 1, 1)));
                Assert.Equal(default, bt.ToBrushUV(Vector2.one));
                Assert.Equal(default, bt.FromBrushUV(Vector2.one));

                Assert.Equal(0f, PaintContext.kNormalizedHeightScale);
                Assert.Equal(0, PaintContext.ClampContextResolution(64));
                PaintContext.ApplyDelayedActions();

                Assert.Null(TerrainPaintUtility.GetBuiltinPaintMaterial());
                Assert.Null(TerrainPaintUtility.GetBlitMaterial());
                Assert.Null(TerrainPaintUtility.GetHeightBlitMaterial());
                Assert.Null(TerrainPaintUtility.GetCopyTerrainLayerMaterial());
                Assert.Null(TerrainPaintUtilityEditor.GetDefaultBrushPreviewMaterial());
                Assert.Null(PaintTreesDetailsContext.Create(null, Vector2.zero));

                var rep = new DetailBrushRepresentation();
                rep.Update(null, 5);
                Assert.Equal(0f, rep.GetStrength(0, 0));

                var igc = new OnInspectorGUIContext();
                igc.ShowBrushesGUI();
                igc.Repaint(RepaintFlags.UI);

                var t = MakeTerrain("UnmT", Vector3.zero, new Vector3(100, 50, 100), cleanup);
                Assert.Throws<ArgumentException>(() => t.terrainData.GetAlphamapTexture(-1));

                foreach (var k in keys)
                    Assert.True(HitsOf(k) > 0, $"Expected Stubs.NotImplemented hit for {k} on unmeasured release");
                Assert.Equal(0, HitsOf("UnityEngine.TerrainTools.PaintContext.onTerrainTileBeforePaint"));
            }
            finally
            {
                DisposeAll(cleanup);
            }
        }

        [Fact]
        public void GatherHeightmapAndGatherHolesExecuteOnMeasuredReleaseAndStubOnUnmeasured()
        {
            var cleanup = new List<Object>();
            static int HitsOf(string key)
            {
                foreach (var kv in Stubs.HitReport())
                    if (kv.Key == key) return kv.Value;
                return 0;
            }
            const string heightKey = "UnityEngine.TerrainTools.PaintContext.GatherHeightmap";
            const string holesKey = "UnityEngine.TerrainTools.PaintContext.GatherHoles";
            Stubs.Forget(heightKey);
            Stubs.Forget(holesKey);
            try
            {
                using (TestRelease.Pin("6000.0.71f1"))
                {
                    var t = MakeTerrain("GatherImplT", Vector3.zero, new Vector3(100, 50, 100), cleanup);
                    var pcH = TerrainPaintUtility.BeginPaintHeightmap(t, new Rect(0, 0, 20, 20));
                    Assert.NotNull(pcH);
                    Assert.Equal(0, HitsOf(heightKey));
                    Assert.NotNull(pcH.sourceRenderTexture);
                    TerrainPaintUtility.EndPaintHeightmap(pcH, "TestHeight");

                    var pcHoles = TerrainPaintUtility.BeginPaintHoles(t, new Rect(0, 0, 20, 20));
                    Assert.NotNull(pcHoles);
                    Assert.Equal(0, HitsOf(holesKey));
                    Assert.NotNull(pcHoles.sourceRenderTexture);
                    TerrainPaintUtility.EndPaintHoles(pcHoles, "TestHoles");
                }

                // Control: unmeasured release family retains the Stubs.NotImplemented diagnostic.
                using (TestRelease.Pin(TestRelease.Unmeasured))
                {
                    var t = MakeTerrain("GatherStubUnmeasT", Vector3.zero, new Vector3(100, 50, 100), cleanup);
                    var ctx = new PaintContext(t, new RectInt(0, 0, 4, 4), 33, 33);
                    ctx.GatherHeightmap();
                    ctx.GatherHoles();
                    Assert.True(HitsOf(heightKey) > 0);
                    Assert.True(HitsOf(holesKey) > 0);
                }
            }
            finally
            {
                PaintContext.ClearDomainState();
                DisposeAll(cleanup);
            }
        }
    }
}
