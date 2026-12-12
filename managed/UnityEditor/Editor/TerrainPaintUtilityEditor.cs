using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Scripting.APIUpdating;
using UnityEngine.TerrainTools;
using Object = UnityEngine.Object;

namespace UnityEditor.TerrainTools
{
    public enum TerrainBrushPreviewMode
    {
        SourceRenderTexture = 0,
        DestinationRenderTexture = 1,
    }

    /// <summary>Editor-side terrain paint undo, brush preview rendering, and terrain tool context
    /// helpers (matches Unity 6000.0.71f1, <c>tests/projects/terrainpaintcontext</c>).</summary>
    [MovedFrom("UnityEditor.Experimental.TerrainAPI")]
    public static partial class TerrainPaintUtilityEditor
    {
        static int s_CurrentOperationUndoGroup = -1;
        static readonly Dictionary<Object, int> s_CurrentOperationUndoStack = new Dictionary<Object, int>();
        static Material m_BrushPreviewMaterial;

        static TerrainPaintUtilityEditor()
        {
            PaintContext.AddInternalBeforePaintHook(OnTerrainTileBeforePaint);
        }

        static void OnTerrainTileBeforePaint(PaintContext.ITerrainInfo tile, PaintContext.ToolAction action, string editorUndoName)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
                return;
            if (Undo.GetCurrentGroup() != s_CurrentOperationUndoGroup)
            {
                s_CurrentOperationUndoGroup = Undo.GetCurrentGroup();
                s_CurrentOperationUndoStack.Clear();
            }

            if (string.IsNullOrEmpty(editorUndoName))
                return;

            if (!s_CurrentOperationUndoStack.TryGetValue(tile.terrain, out int recordedActions))
                recordedActions = 0;

            int newActions = ((int)action) & ~recordedActions;
            if (newActions != 0)
            {
                var undoObjects = new List<Object>();

                if ((newActions & (int)PaintContext.ToolAction.PaintTexture) != 0)
                {
                    undoObjects.AddRange(tile.terrain.terrainData.alphamapTextures);
                    recordedActions |= (int)PaintContext.ToolAction.PaintTexture;
                }

                const int kPaintHeightmapOrHoles = (int)(PaintContext.ToolAction.PaintHeightmap | PaintContext.ToolAction.PaintHoles | PaintContext.ToolAction.AddTerrainLayer);
                if ((newActions & kPaintHeightmapOrHoles) != 0)
                {
                    undoObjects.Add(tile.terrain.terrainData);
                    recordedActions |= kPaintHeightmapOrHoles;
                }

                if (undoObjects.Count > 0)
                {
                    Undo.RegisterCompleteObjectUndo(undoObjects.ToArray(), editorUndoName);
                    s_CurrentOperationUndoStack[tile.terrain] = recordedActions;
                }
            }
        }

        internal static void ClearDomainState()
        {
            s_CurrentOperationUndoGroup = -1;
            s_CurrentOperationUndoStack.Clear();
            m_BrushPreviewMaterial = null;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public static void UpdateTerrainDataUndo(TerrainData terrainData, string undoName)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintUtilityEditor.UpdateTerrainDataUndo");
                return;
            }
            if (Undo.GetCurrentGroup() != s_CurrentOperationUndoGroup)
            {
                s_CurrentOperationUndoGroup = Undo.GetCurrentGroup();
                s_CurrentOperationUndoStack.Clear();
            }

            if (!s_CurrentOperationUndoStack.ContainsKey(terrainData))
            {
                s_CurrentOperationUndoStack.Add(terrainData, 0);
                Undo.RegisterCompleteObjectUndo(terrainData, undoName);
            }
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public static void ShowDefaultPreviewBrush(Terrain terrain, Texture brushTexture, float brushSize)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintUtilityEditor.ShowDefaultPreviewBrush");
                return;
            }
            Ray mouseRay = HandleUtility.GUIPointToWorldRay(Event.current.mousePosition);
            if (terrain.GetComponent<Collider>().Raycast(mouseRay, out RaycastHit hit, Mathf.Infinity))
            {
                BrushTransform brushXform = TerrainPaintUtility.CalculateBrushTransform(terrain, hit.textureCoord, brushSize, 0.0f);
                PaintContext ctx = TerrainPaintUtility.BeginPaintHeightmap(terrain, brushXform.GetBrushXYBounds(), 1);
                DrawBrushPreview(ctx, TerrainBrushPreviewMode.SourceRenderTexture, brushTexture, brushXform, GetDefaultBrushPreviewMaterial(), 0);
                TerrainPaintUtility.ReleaseContextResources(ctx);
            }
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public static Material GetDefaultBrushPreviewMaterial()
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintUtilityEditor.GetDefaultBrushPreviewMaterial");
                return default;
            }
            if (m_BrushPreviewMaterial == null)
                m_BrushPreviewMaterial = new Material(Shader.Find("Hidden/TerrainEngine/BrushPreview"));
            return m_BrushPreviewMaterial;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public static void DrawBrushPreview(
            PaintContext heightmapPC,
            TerrainBrushPreviewMode previewTexture,
            Texture brushTexture,
            BrushTransform brushXform,
            Material proceduralMaterial,
            int materialPassIndex)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.TerrainPaintUtilityEditor.DrawBrushPreview");
                return;
            }
            int quadsX = heightmapPC.pixelRect.width - 1;
            int quadsY = heightmapPC.pixelRect.height - 1;
            int vertexCount = quadsX * quadsY * (2 * 3);

            const int kMaxFP32Int = 16777216;
            int vertSkip = 1;
            while (vertexCount > kMaxFP32Int / 2)
            {
                quadsX = (quadsX + 1) / 2;
                quadsY = (quadsY + 1) / 2;
                vertexCount = quadsX * quadsY * (2 * 3);
                vertSkip *= 2;
            }

            proceduralMaterial.SetVector("_QuadRez", new Vector4(quadsX, quadsY, vertexCount, vertSkip));

            Texture heightmapTexture = previewTexture == TerrainBrushPreviewMode.SourceRenderTexture
                ? heightmapPC.sourceRenderTexture
                : heightmapPC.destinationRenderTexture;
            float invWidth = 1.0f / heightmapTexture.width;
            float invHeight = 1.0f / heightmapTexture.height;
            proceduralMaterial.SetVector("_HeightmapUV_PCPixelsX", new Vector4(invWidth, 0.0f, 0.0f, 0.0f));
            proceduralMaterial.SetVector("_HeightmapUV_PCPixelsY", new Vector4(0.0f, invHeight, 0.0f, 0.0f));
            proceduralMaterial.SetVector("_HeightmapUV_Offset", new Vector4(0.5f * invWidth, 0.5f * invHeight, 0.0f, 0.0f));

            FilterMode oldFilter = heightmapTexture.filterMode;
            heightmapTexture.filterMode = FilterMode.Point;
            proceduralMaterial.SetTexture("_Heightmap", heightmapTexture);

            float scaleX = heightmapPC.pixelSize.x;
            float scaleY = heightmapPC.heightWorldSpaceSize / PaintContext.kNormalizedHeightScale;
            float scaleZ = heightmapPC.pixelSize.y;
            proceduralMaterial.SetVector("_ObjectPos_PCPixelsX", new Vector4(scaleX, 0.0f, 0.0f, 0.0f));
            proceduralMaterial.SetVector("_ObjectPos_HeightMapSample", new Vector4(0.0f, scaleY, 0.0f, 0.0f));
            proceduralMaterial.SetVector("_ObjectPos_PCPixelsY", new Vector4(0.0f, 0.0f, scaleZ, 0.0f));
            proceduralMaterial.SetVector("_ObjectPos_Offset", new Vector4(
                heightmapPC.pixelRect.xMin * scaleX,
                heightmapPC.heightWorldSpaceMin - heightmapPC.originTerrain.GetPosition().y,
                heightmapPC.pixelRect.yMin * scaleZ,
                1.0f));

            float pcOriginX = heightmapPC.pixelRect.xMin * heightmapPC.pixelSize.x;
            float pcOriginZ = heightmapPC.pixelRect.yMin * heightmapPC.pixelSize.y;
            float pcSizeX = heightmapPC.pixelSize.x;
            float pcSizeZ = heightmapPC.pixelSize.y;

            Vector2 scaleU = pcSizeX * brushXform.targetX;
            Vector2 scaleV = pcSizeZ * brushXform.targetY;
            Vector2 offset = brushXform.targetOrigin + pcOriginX * brushXform.targetX + pcOriginZ * brushXform.targetY;
            proceduralMaterial.SetVector("_BrushUV_PCPixelsX", new Vector4(scaleU.x, scaleU.y, 0.0f, 0.0f));
            proceduralMaterial.SetVector("_BrushUV_PCPixelsY", new Vector4(scaleV.x, scaleV.y, 0.0f, 0.0f));
            proceduralMaterial.SetVector("_BrushUV_Offset", new Vector4(offset.x, offset.y, 0.0f, 1.0f));
            proceduralMaterial.SetTexture("_BrushTex", brushTexture);

            Vector3 terrainPos = heightmapPC.originTerrain.GetPosition();
            proceduralMaterial.SetVector("_TerrainObjectToWorldOffset", terrainPos);

            proceduralMaterial.SetPass(materialPassIndex);
            Graphics.DrawProceduralNow(MeshTopology.Triangles, vertexCount);

            heightmapTexture.filterMode = oldFilter;
        }
    }

    /// <summary>Neighbor terrain/UV lookup for painting trees and details across tile borders
    /// (matches Unity 6000.0.71f1, <c>tests/projects/terrainpaintcontext</c>).</summary>
    public partial class PaintTreesDetailsContext
    {
        static readonly Terrain[] s_Nbrs = new Terrain[8];
        static readonly Vector2[] s_Uvs = new Vector2[8];
        Terrain[] m_Terrains = new Terrain[4];
        Vector2[] m_Uvs = new Vector2[4];

        internal static void ClearDomainState()
        {
            Array.Clear(s_Nbrs, 0, s_Nbrs.Length);
            Array.Clear(s_Uvs, 0, s_Uvs.Length);
        }

        public Terrain[] neighborTerrains
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.PaintTreesDetailsContext.neighborTerrains");
                    return Array.Empty<Terrain>();
                }
                return m_Terrains;
            }
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            set
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.PaintTreesDetailsContext.neighborTerrains");
                    return;
                }
                m_Terrains = value;
            }
        }

        public Vector2[] neighborUvs
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.PaintTreesDetailsContext.neighborUvs");
                    return Array.Empty<Vector2>();
                }
                return m_Uvs;
            }
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            set
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.PaintTreesDetailsContext.neighborUvs");
                    return;
                }
                m_Uvs = value;
            }
        }

        PaintTreesDetailsContext() { }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public static PaintTreesDetailsContext Create(Terrain terrain, Vector2 uv)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.PaintTreesDetailsContext.Create");
                return default;
            }

            s_Nbrs[0] = terrain.leftNeighbor;
            s_Nbrs[1] = terrain.leftNeighbor ? terrain.leftNeighbor.topNeighbor : (terrain.topNeighbor ? terrain.topNeighbor.leftNeighbor : null);
            s_Nbrs[2] = terrain.topNeighbor;
            s_Nbrs[3] = terrain.rightNeighbor ? terrain.rightNeighbor.topNeighbor : (terrain.topNeighbor ? terrain.topNeighbor.rightNeighbor : null);
            s_Nbrs[4] = terrain.rightNeighbor;
            s_Nbrs[5] = terrain.rightNeighbor ? terrain.rightNeighbor.bottomNeighbor : (terrain.bottomNeighbor ? terrain.bottomNeighbor.rightNeighbor : null);
            s_Nbrs[6] = terrain.bottomNeighbor;
            s_Nbrs[7] = terrain.leftNeighbor ? terrain.leftNeighbor.bottomNeighbor : (terrain.bottomNeighbor ? terrain.bottomNeighbor.leftNeighbor : null);

            s_Uvs[0] = new Vector2(uv.x + 1.0f, uv.y);
            s_Uvs[1] = new Vector2(uv.x + 1.0f, uv.y - 1.0f);
            s_Uvs[2] = new Vector2(uv.x, uv.y - 1.0f);
            s_Uvs[3] = new Vector2(uv.x - 1.0f, uv.y - 1.0f);
            s_Uvs[4] = new Vector2(uv.x - 1.0f, uv.y);
            s_Uvs[5] = new Vector2(uv.x - 1.0f, uv.y + 1.0f);
            s_Uvs[6] = new Vector2(uv.x, uv.y + 1.0f);
            s_Uvs[7] = new Vector2(uv.x + 1.0f, uv.y + 1.0f);

            PaintTreesDetailsContext ctx = new PaintTreesDetailsContext();
            ctx.neighborTerrains[0] = terrain;
            ctx.neighborUvs[0] = uv;

            bool left = uv.x < 0.5f;
            bool right = !left;
            bool bottom = uv.y < 0.5f;
            bool top = !bottom;

            int t = 0;
            if (right && top)
                t = 2;
            else if (right && bottom)
                t = 4;
            else if (left && bottom)
                t = 6;

            for (int i = 1; i < 4; ++i, t = (t + 1) % 8)
            {
                ctx.neighborTerrains[i] = s_Nbrs[t];
                ctx.neighborUvs[i] = s_Uvs[t];
            }

            return ctx;
        }
    }

    /// <summary>Clamped detail-layer pixel bounds for a brush stroke on a terrain tile
    /// (matches Unity 6000.0.71f1, <c>tests/projects/terrainpaintcontext</c>).</summary>
    public readonly partial struct DetailBrushBounds
    {
        readonly int m_Radius;
        readonly int m_Fraction;
        readonly Vector2Int m_Min;
        readonly Vector2Int m_Max;
        readonly RectInt m_Bounds;

        public Vector2Int min
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.DetailBrushBounds.min");
                    return default;
                }
                return m_Min;
            }
        }

        public Vector2Int max
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.DetailBrushBounds.max");
                    return default;
                }
                return m_Max;
            }
        }

        public RectInt bounds
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.DetailBrushBounds.bounds");
                    return default;
                }
                return m_Bounds;
            }
        }

        public DetailBrushBounds(TerrainData terrainData, PaintTreesDetailsContext ctx, int size, int uvIndex = 0)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.DetailBrushBounds.ctor");
                m_Radius = default;
                m_Fraction = default;
                m_Min = default;
                m_Max = default;
                m_Bounds = default;
                return;
            }

            Vector2 ctxUV = ctx.neighborUvs[uvIndex];
            m_Bounds = new RectInt
            {
                x = Mathf.FloorToInt(ctxUV.x * terrainData.detailWidth),
                y = Mathf.FloorToInt(ctxUV.y * terrainData.detailHeight),
            };

            m_Radius = Mathf.RoundToInt(size) / 2;
            m_Fraction = Mathf.RoundToInt(size) % 2;

            m_Min = new Vector2Int(m_Bounds.x - m_Radius, m_Bounds.y - m_Radius);
            m_Max = new Vector2Int(m_Bounds.x + m_Radius + m_Fraction, m_Bounds.y + m_Radius + m_Fraction);

            if (m_Min.x >= terrainData.detailWidth || m_Min.y >= terrainData.detailHeight || m_Max.x <= 0 || m_Max.y <= 0)
                return;

            m_Min.x = Mathf.Clamp(m_Min.x, 0, terrainData.detailWidth - 1);
            m_Min.y = Mathf.Clamp(m_Min.y, 0, terrainData.detailHeight - 1);

            m_Max.x = Mathf.Clamp(m_Max.x, 0, terrainData.detailWidth);
            m_Max.y = Mathf.Clamp(m_Max.y, 0, terrainData.detailHeight);

            m_Bounds.size = new Vector2Int(m_Max.x - m_Min.x, m_Max.y - m_Min.y);
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public Vector2Int GetBrushOffset(int xPos, int yPos)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.DetailBrushBounds.GetBrushOffset");
                return default;
            }
            return new Vector2Int(
                (m_Min.x + xPos) - (m_Bounds.x - m_Radius + m_Fraction),
                (m_Min.y + yPos) - (m_Bounds.y - m_Radius + m_Fraction));
        }
    }

    /// <summary>Cached CPU brush strength array sampled from a brush mask texture for detail
    /// painting (matches Unity 6000.0.71f1, <c>tests/projects/terrainpaintcontext</c>).</summary>
    public partial class DetailBrushRepresentation
    {
        const int kMinBrushSize = 3;

        int m_Size;
        float[] m_Strength;
        Texture2D m_OldBrushTex;

        public DetailBrushRepresentation()
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.DetailBrushRepresentation.ctor");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public float GetStrength(int ix, int iy)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.DetailBrushRepresentation.GetStrength");
                return default;
            }
            ix = Mathf.Clamp(ix, 0, m_Size - 1);
            iy = Mathf.Clamp(iy, 0, m_Size - 1);
            return m_Strength[iy * m_Size + ix];
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public float GetStrength(Vector2Int position)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.DetailBrushRepresentation.GetStrength");
                return default;
            }
            return GetStrength(position.x, position.y);
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void Update(Texture2D brushTex, int size, bool forceUpdate = false)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.DetailBrushRepresentation.Update");
                return;
            }
            if (!forceUpdate && size == m_Size && m_OldBrushTex == brushTex && m_Strength != null)
                return;

            Texture2D mask = brushTex;
            if (mask != null)
            {
                Texture2D readableTexture;
                if (!mask.isReadable)
                {
                    readableTexture = new Texture2D(mask.width, mask.height, mask.format, mask.mipmapCount > 1);
                    Graphics.CopyTexture(mask, readableTexture);
                    readableTexture.Apply();
                }
                else
                {
                    readableTexture = mask;
                }

                float fSize = size;
                m_Size = size;
                m_Strength = new float[m_Size * m_Size];
                if (m_Size > kMinBrushSize)
                {
                    for (int y = 0; y < m_Size; y++)
                    {
                        float v = y / fSize;
                        for (int x = 0; x < m_Size; x++)
                        {
                            float u = x / fSize;
                            m_Strength[y * m_Size + x] = readableTexture.GetPixelBilinear(u, v).r;
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < m_Strength.Length; i++)
                        m_Strength[i] = 1.0f;
                }

                if (readableTexture != mask)
                    Object.DestroyImmediate(readableTexture);
            }
            else
            {
                m_Strength = new float[1];
                m_Strength[0] = 1.0f;
                m_Size = 1;
            }

            m_OldBrushTex = brushTex;
        }
    }

    /// <summary>Inspector GUI edit context passed to terrain paint tools
    /// (matches Unity 6000.0.71f1, <c>tests/projects/terrainpaintcontext</c>).</summary>
    public partial class OnInspectorGUIContext : IOnInspectorGUI
    {
        public OnInspectorGUIContext()
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
                Stubs.NotImplemented("UnityEditor.TerrainTools.OnInspectorGUIContext.ctor");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void ShowBrushesGUI(int spacing = 5, BrushGUIEditFlags flags = BrushGUIEditFlags.All, int textureResolutionPerTile = 0)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.OnInspectorGUIContext.ShowBrushesGUI");
                return;
            }
            if (flags == BrushGUIEditFlags.None)
                return;
            var inspector = TerrainInspectorLookup.ActiveInstance;
            if (inspector == null)
                return;
            TerrainInspectorLookup.ShowBrushes(
                inspector,
                spacing,
                (flags & BrushGUIEditFlags.Select) != 0,
                (flags & BrushGUIEditFlags.Inspect) != 0,
                (flags & BrushGUIEditFlags.Size) != 0,
                (flags & BrushGUIEditFlags.Opacity) != 0,
                textureResolutionPerTile);
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void Repaint(RepaintFlags flags)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.OnInspectorGUIContext.Repaint");
                return;
            }
            if ((flags & RepaintFlags.UI) != 0)
                InspectorWindow.RepaintAllInspectors();
            if ((flags & RepaintFlags.Scene) != 0)
                EditorApplication.SetSceneRepaintDirty();
        }
    }

    /// <summary>Internal paint callback context passed to terrain paint tools
    /// (matches Unity 6000.0.71f1, <c>tests/projects/terrainpaintcontext</c>).</summary>
    internal partial class OnPaintContext : IOnPaint
    {
        internal Texture m_BrushTexture;
        internal Vector2 m_UV;
        internal float m_BrushStrength;
        internal float m_BrushSize;
        internal bool m_HitValidTerrain;
        internal RaycastHit m_RaycastHit;

        public OnPaintContext(RaycastHit raycastHit, Texture brushTexture, Vector2 uv, float brushStrength, float brushSize)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.OnPaintContext.ctor");
                return;
            }
            Set(false, raycastHit, brushTexture, uv, brushStrength, brushSize);
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public OnPaintContext Set(bool hitValidTerrain, RaycastHit raycastHit, Texture brushTexture, Vector2 uv, float brushStrength, float brushSize)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.OnPaintContext.Set");
                return default;
            }
            m_BrushTexture = brushTexture;
            m_UV = uv;
            m_BrushStrength = brushStrength;
            m_BrushSize = brushSize;
            m_HitValidTerrain = hitValidTerrain;
            m_RaycastHit = raycastHit;
            return this;
        }

        public Texture brushTexture
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.OnPaintContext.brushTexture");
                    return default;
                }
                return m_BrushTexture;
            }
        }

        public Vector2 uv
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.OnPaintContext.uv");
                    return default;
                }
                return m_UV;
            }
        }

        public float brushStrength
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.OnPaintContext.brushStrength");
                    return default;
                }
                return m_BrushStrength;
            }
        }

        public float brushSize
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.OnPaintContext.brushSize");
                    return default;
                }
                return m_BrushSize;
            }
        }

        public bool hitValidTerrain
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.OnPaintContext.hitValidTerrain");
                    return default;
                }
                return m_HitValidTerrain;
            }
        }

        public RaycastHit raycastHit
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.OnPaintContext.raycastHit");
                    return default;
                }
                return m_RaycastHit;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void RepaintAllInspectors()
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.OnPaintContext.RepaintAllInspectors");
                return;
            }
            Repaint(RepaintFlags.UI);
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void Repaint(RepaintFlags flags)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.OnPaintContext.Repaint");
                return;
            }
            if ((flags & RepaintFlags.UI) != 0)
                InspectorWindow.RepaintAllInspectors();
            if ((flags & RepaintFlags.Scene) != 0)
                EditorApplication.SetSceneRepaintDirty();
        }
    }

    /// <summary>Internal Scene GUI callback context passed to terrain paint tools
    /// (matches Unity 6000.0.71f1, <c>tests/projects/terrainpaintcontext</c>).</summary>
    internal partial class OnSceneGUIContext : IOnSceneGUI
    {
        internal SceneView m_SceneView;
        internal Texture m_BrushTexture;
        internal float m_BrushStrength;
        internal float m_BrushSize;
        internal bool m_HitValidTerrain;
        internal RaycastHit m_RaycastHit;
        internal int m_ControlId;

        public OnSceneGUIContext(SceneView sceneView, RaycastHit raycastHit, Texture brushTexture, float brushStrength, float brushSize, int controlId)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.OnSceneGUIContext.ctor");
                return;
            }
            Set(sceneView, false, raycastHit, brushTexture, brushStrength, brushSize, controlId);
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public OnSceneGUIContext Set(SceneView sceneView, bool hitValidTerrain, RaycastHit raycastHit, Texture brushTexture, float brushStrength, float brushSize, int controlId)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.OnSceneGUIContext.Set");
                return default;
            }
            m_SceneView = sceneView;
            m_BrushTexture = brushTexture;
            m_BrushStrength = brushStrength;
            m_BrushSize = brushSize;
            m_HitValidTerrain = hitValidTerrain;
            m_RaycastHit = raycastHit;
            m_ControlId = controlId;
            return this;
        }

        public SceneView sceneView
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.OnSceneGUIContext.sceneView");
                    return default;
                }
                return m_SceneView;
            }
        }

        public Texture brushTexture
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.OnSceneGUIContext.brushTexture");
                    return default;
                }
                return m_BrushTexture;
            }
        }

        public float brushStrength
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.OnSceneGUIContext.brushStrength");
                    return default;
                }
                return m_BrushStrength;
            }
        }

        public float brushSize
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.OnSceneGUIContext.brushSize");
                    return default;
                }
                return m_BrushSize;
            }
        }

        public bool hitValidTerrain
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.OnSceneGUIContext.hitValidTerrain");
                    return default;
                }
                return m_HitValidTerrain;
            }
        }

        public RaycastHit raycastHit
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.OnSceneGUIContext.raycastHit");
                    return default;
                }
                return m_RaycastHit;
            }
        }

        public int controlId
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEditor.TerrainTools.OnSceneGUIContext.controlId");
                    return default;
                }
                return m_ControlId;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void Repaint(RepaintFlags flags)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEditor.TerrainTools.OnSceneGUIContext.Repaint");
                return;
            }
            if ((flags & RepaintFlags.UI) != 0)
                InspectorWindow.RepaintAllInspectors();
            if ((flags & RepaintFlags.Scene) != 0)
                EditorApplication.SetSceneRepaintDirty();
        }
    }
}
