using System;
using System.Collections.Generic;
using System.Runtime.Loader;
using Unbound.Runtime;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Scripting.APIUpdating;
using UnityEngine.TerrainUtils;

namespace UnityEngine.TerrainTools
{
    /// <summary>Multi-tile terrain paint context managing render targets, gather/scatter blits,
    /// and delayed post-paint sync actions (matches Unity 6000.0.71f1,
    /// <c>tests/projects/terrainpaintcontext</c>).</summary>
    [MovedFrom("UnityEngine.Experimental.TerrainAPI")]
    public partial class PaintContext
    {
        internal const int k_MinimumResolution = 1;
        internal const int k_MaximumResolution = 8192;

        readonly Terrain m_OriginTerrain;
        readonly RectInt m_PixelRect;
        readonly int m_TargetTextureWidth;
        readonly int m_TargetTextureHeight;
        readonly Vector2 m_PixelSize;

        RenderTexture m_SourceRenderTexture;
        RenderTexture m_DestinationRenderTexture;
        RenderTexture m_OldRenderTexture;

        List<TerrainTile> m_TerrainTiles;
        float m_HeightWorldSpaceMin;
        float m_HeightWorldSpaceMax;

        public partial interface ITerrainInfo
        {
            Terrain terrain { get; }
            RectInt clippedTerrainPixels { get; }
            RectInt clippedPCPixels { get; }
            RectInt paddedTerrainPixels { get; }
            RectInt paddedPCPixels { get; }
            bool gatherEnable { get; set; }
            bool scatterEnable { get; set; }
            object userData { get; set; }
        }

        [Flags]
        internal enum ToolAction
        {
            None = 0,
            PaintHeightmap = 1 << 0,
            PaintTexture = 1 << 1,
            PaintHoles = 1 << 2,
            AddTerrainLayer = 1 << 3,
        }

        sealed class TerrainTile : ITerrainInfo
        {
            public Terrain terrain;
            public Vector2Int tileOriginPixels;
            public RectInt clippedTerrainPixels;
            public RectInt clippedPCPixels;
            public RectInt paddedTerrainPixels;
            public RectInt paddedPCPixels;
            public object userData;
            public bool gatherEnable;
            public bool scatterEnable;

            Terrain ITerrainInfo.terrain => terrain;
            RectInt ITerrainInfo.clippedTerrainPixels => clippedTerrainPixels;
            RectInt ITerrainInfo.clippedPCPixels => clippedPCPixels;
            RectInt ITerrainInfo.paddedTerrainPixels => paddedTerrainPixels;
            RectInt ITerrainInfo.paddedPCPixels => paddedPCPixels;
            bool ITerrainInfo.gatherEnable { get => gatherEnable; set => gatherEnable = value; }
            bool ITerrainInfo.scatterEnable { get => scatterEnable; set => scatterEnable = value; }
            object ITerrainInfo.userData { get => userData; set => userData = value; }

            public static TerrainTile Make(Terrain terrain, int tileOriginPixelsX, int tileOriginPixelsY,
                RectInt pixelRect, int targetTextureWidth, int targetTextureHeight, int edgePad = 0)
            {
                var tile = new TerrainTile
                {
                    terrain = terrain,
                    gatherEnable = true,
                    scatterEnable = true,
                    tileOriginPixels = new Vector2Int(tileOriginPixelsX, tileOriginPixelsY),
                    clippedTerrainPixels = new RectInt
                    {
                        x = Mathf.Max(0, pixelRect.x - tileOriginPixelsX),
                        y = Mathf.Max(0, pixelRect.y - tileOriginPixelsY),
                        xMax = Mathf.Min(targetTextureWidth, pixelRect.xMax - tileOriginPixelsX),
                        yMax = Mathf.Min(targetTextureHeight, pixelRect.yMax - tileOriginPixelsY),
                    },
                };
                tile.clippedPCPixels = new RectInt(
                    tile.clippedTerrainPixels.x + tile.tileOriginPixels.x - pixelRect.x,
                    tile.clippedTerrainPixels.y + tile.tileOriginPixels.y - pixelRect.y,
                    tile.clippedTerrainPixels.width,
                    tile.clippedTerrainPixels.height);

                int leftPad = terrain.leftNeighbor == null ? edgePad : 0;
                int rightPad = terrain.rightNeighbor == null ? edgePad : 0;
                int bottomPad = terrain.bottomNeighbor == null ? edgePad : 0;
                int topPad = terrain.topNeighbor == null ? edgePad : 0;

                tile.paddedTerrainPixels = new RectInt
                {
                    x = Mathf.Max(-leftPad, pixelRect.x - tileOriginPixelsX - leftPad),
                    y = Mathf.Max(-bottomPad, pixelRect.y - tileOriginPixelsY - bottomPad),
                    xMax = Mathf.Min(targetTextureWidth + rightPad, pixelRect.xMax - tileOriginPixelsX + rightPad),
                    yMax = Mathf.Min(targetTextureHeight + topPad, pixelRect.yMax - tileOriginPixelsY + topPad),
                };
                tile.paddedPCPixels = new RectInt(
                    tile.clippedPCPixels.min + (tile.paddedTerrainPixels.min - tile.clippedTerrainPixels.min),
                    tile.clippedPCPixels.size + (tile.paddedTerrainPixels.size - tile.clippedTerrainPixels.size));

                if (tile.clippedTerrainPixels.width == 0 || tile.clippedTerrainPixels.height == 0)
                {
                    tile.gatherEnable = false;
                    tile.scatterEnable = false;
                    Debug.LogError("PaintContext.ClipTerrainTiles found 0 content rect");
                }

                return tile;
            }
        }

        sealed class SplatmapUserData
        {
            public TerrainLayer terrainLayer;
            public int terrainLayerIndex;
            public int mapIndex;
            public int channelIndex;
        }

        struct PaintedTerrain
        {
            public Terrain terrain;
            public ToolAction action;
        }

        static readonly List<PaintedTerrain> s_PaintedTerrain = new List<PaintedTerrain>();
        static Action<ITerrainInfo, ToolAction, string> s_OnTerrainTileBeforePaint;

        internal static void ClearDomainState()
        {
            s_PaintedTerrain.Clear();
        }

        internal static void AddInternalBeforePaintHook(Action<ITerrainInfo, ToolAction, string> handler)
        {
            s_OnTerrainTileBeforePaint += handler;
        }

        internal static void RemoveDomainDelegates(AssemblyLoadContext oldContext)
        {
            if (oldContext == null || s_OnTerrainTileBeforePaint == null) return;
            foreach (var d in s_OnTerrainTileBeforePaint.GetInvocationList())
            {
                if (GameDomain.BelongsTo(d, oldContext))
                    s_OnTerrainTileBeforePaint -= (Action<ITerrainInfo, ToolAction, string>)d;
            }
        }

        internal static event Action<ITerrainInfo, ToolAction, string> onTerrainTileBeforePaint
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            add
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.onTerrainTileBeforePaint");
                    return;
                }
                s_OnTerrainTileBeforePaint += value;
            }
            remove
            {
                s_OnTerrainTileBeforePaint -= value;
            }
        }

        public Terrain originTerrain
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.originTerrain");
                    return default;
                }
                return m_OriginTerrain;
            }
        }

        public RectInt pixelRect
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.pixelRect");
                    return default;
                }
                return m_PixelRect;
            }
        }

        public int targetTextureWidth
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.targetTextureWidth");
                    return default;
                }
                return m_TargetTextureWidth;
            }
        }

        public int targetTextureHeight
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.targetTextureHeight");
                    return default;
                }
                return m_TargetTextureHeight;
            }
        }

        public Vector2 pixelSize
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.pixelSize");
                    return default;
                }
                return m_PixelSize;
            }
        }

        public RenderTexture sourceRenderTexture
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.sourceRenderTexture");
                    return default;
                }
                return m_SourceRenderTexture;
            }
            private set => m_SourceRenderTexture = value;
        }

        public RenderTexture destinationRenderTexture
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.destinationRenderTexture");
                    return default;
                }
                return m_DestinationRenderTexture;
            }
            private set => m_DestinationRenderTexture = value;
        }

        public RenderTexture oldRenderTexture
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.oldRenderTexture");
                    return default;
                }
                return m_OldRenderTexture;
            }
            private set => m_OldRenderTexture = value;
        }

        public int terrainCount
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.terrainCount");
                    return default;
                }
                return m_TerrainTiles?.Count ?? 0;
            }
        }

        public float heightWorldSpaceMin
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.heightWorldSpaceMin");
                    return default;
                }
                return m_HeightWorldSpaceMin;
            }
        }

        public float heightWorldSpaceSize
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.heightWorldSpaceSize");
                    return default;
                }
                return m_HeightWorldSpaceMax - m_HeightWorldSpaceMin;
            }
        }

        public static float kNormalizedHeightScale
        {
            [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
            get
            {
                if (!Compat.EditorTerrainPaintContextMeasured)
                {
                    Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.kNormalizedHeightScale");
                    return default;
                }
                return 32766.0f / 65535.0f;
            }
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public Terrain GetTerrain(int terrainIndex)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.GetTerrain");
                return default;
            }
            return m_TerrainTiles[terrainIndex].terrain;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public RectInt GetClippedPixelRectInTerrainPixels(int terrainIndex)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.GetClippedPixelRectInTerrainPixels");
                return default;
            }
            return m_TerrainTiles[terrainIndex].clippedTerrainPixels;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public RectInt GetClippedPixelRectInRenderTexturePixels(int terrainIndex)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.GetClippedPixelRectInRenderTexturePixels");
                return default;
            }
            return m_TerrainTiles[terrainIndex].clippedPCPixels;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        internal static int ClampContextResolution(int resolution)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.ClampContextResolution");
                return default;
            }
            return Mathf.Clamp(resolution, k_MinimumResolution, k_MaximumResolution);
        }

        public PaintContext(Terrain terrain, RectInt pixelRect, int targetTextureWidth, int targetTextureHeight,
            bool sharedBoundaryTexel = true, bool fillOutsideTerrain = true)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.ctor");
                return;
            }
            m_OriginTerrain = terrain;
            m_PixelRect = pixelRect;
            m_TargetTextureWidth = targetTextureWidth;
            m_TargetTextureHeight = targetTextureHeight;
            TerrainData terrainData = terrain.terrainData;
            m_PixelSize = new Vector2(
                terrainData.size.x / (targetTextureWidth - (sharedBoundaryTexel ? 1.0f : 0.0f)),
                terrainData.size.z / (targetTextureHeight - (sharedBoundaryTexel ? 1.0f : 0.0f)));

            FindTerrainTilesUnlimited(sharedBoundaryTexel, fillOutsideTerrain);
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public static PaintContext CreateFromBounds(Terrain terrain, Rect boundsInTerrainSpace,
            int inputTextureWidth, int inputTextureHeight,
            int extraBorderPixels = 0, bool sharedBoundaryTexel = true, bool fillOutsideTerrain = true)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.CreateFromBounds");
                return default;
            }
            return new PaintContext(
                terrain,
                TerrainPaintUtility.CalcPixelRectFromBounds(terrain, boundsInTerrainSpace,
                    inputTextureWidth, inputTextureHeight, extraBorderPixels, sharedBoundaryTexel),
                inputTextureWidth, inputTextureHeight, sharedBoundaryTexel, fillOutsideTerrain);
        }

        void FindTerrainTilesUnlimited(bool sharedBoundaryTexel, bool fillOutsideTerrain)
        {
            float minX = m_OriginTerrain.transform.position.x + m_PixelSize.x * m_PixelRect.xMin;
            float minZ = m_OriginTerrain.transform.position.z + m_PixelSize.y * m_PixelRect.yMin;
            float maxX = m_OriginTerrain.transform.position.x + m_PixelSize.x * (m_PixelRect.xMax - 1);
            float maxZ = m_OriginTerrain.transform.position.z + m_PixelSize.y * (m_PixelRect.yMax - 1);

            m_HeightWorldSpaceMin = m_OriginTerrain.GetPosition().y;
            m_HeightWorldSpaceMax = m_HeightWorldSpaceMin + m_OriginTerrain.terrainData.size.y;

            Predicate<Terrain> filterOverlap = t =>
            {
                float tminX = t.transform.position.x;
                float tminZ = t.transform.position.z;
                float tmaxX = t.transform.position.x + t.terrainData.size.x;
                float tmaxZ = t.transform.position.z + t.terrainData.size.z;
                return (tminX <= maxX) && (tmaxX >= minX) && (tminZ <= maxZ) && (tmaxZ >= minZ);
            };

            TerrainMap terrainMap = TerrainMap.CreateFromConnectedNeighbors(m_OriginTerrain, filterOverlap, false);
            m_TerrainTiles = new List<TerrainTile>();
            if (terrainMap != null)
            {
                foreach (var cur in terrainMap.terrainTiles)
                {
                    var coord = cur.Key;
                    Terrain terrain = cur.Value;

                    int minPixelX = coord.tileX * (m_TargetTextureWidth - (sharedBoundaryTexel ? 1 : 0));
                    int minPixelZ = coord.tileZ * (m_TargetTextureHeight - (sharedBoundaryTexel ? 1 : 0));
                    RectInt terrainPixelRect = new RectInt(minPixelX, minPixelZ, m_TargetTextureWidth, m_TargetTextureHeight);
                    if (m_PixelRect.Overlaps(terrainPixelRect))
                    {
                        int edgePad = fillOutsideTerrain ? Mathf.Max(m_TargetTextureWidth, m_TargetTextureHeight) : 0;
                        m_TerrainTiles.Add(
                            TerrainTile.Make(
                                terrain,
                                minPixelX,
                                minPixelZ,
                                m_PixelRect,
                                m_TargetTextureWidth,
                                m_TargetTextureHeight,
                                edgePad));
                        m_HeightWorldSpaceMin = Mathf.Min(m_HeightWorldSpaceMin, terrain.GetPosition().y);
                        m_HeightWorldSpaceMax = Mathf.Max(m_HeightWorldSpaceMax, terrain.GetPosition().y + terrain.terrainData.size.y);
                    }
                }
            }
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void CreateRenderTargets(RenderTextureFormat colorFormat)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.CreateRenderTargets");
                return;
            }
            int width = ClampContextResolution(m_PixelRect.width);
            int height = ClampContextResolution(m_PixelRect.height);
            if (width != m_PixelRect.width || height != m_PixelRect.height)
            {
                Debug.LogWarning($@"
TERRAIN EDITOR INTERNAL ERROR: An attempt to create a PaintContext with dimensions of {m_PixelRect.width}x{m_PixelRect.height} was made,
whereas the maximum supported resolution is {k_MaximumResolution}. The size has been clamped to {k_MaximumResolution}."
                );
            }
            sourceRenderTexture = RenderTexture.GetTemporary(width, height, 16, colorFormat, RenderTextureReadWrite.Linear);
            destinationRenderTexture = RenderTexture.GetTemporary(width, height, 0, colorFormat, RenderTextureReadWrite.Linear);
            sourceRenderTexture.wrapMode = TextureWrapMode.Clamp;
            sourceRenderTexture.filterMode = FilterMode.Point;
            oldRenderTexture = RenderTexture.active;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void Cleanup(bool restoreRenderTexture = true)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.Cleanup");
                return;
            }
            if (restoreRenderTexture)
                RenderTexture.active = oldRenderTexture;
            RenderTexture.ReleaseTemporary(sourceRenderTexture);
            RenderTexture.ReleaseTemporary(destinationRenderTexture);
            sourceRenderTexture = null;
            destinationRenderTexture = null;
            oldRenderTexture = null;
        }

        void GatherInternal(
            Func<ITerrainInfo, Texture> terrainToTexture,
            Color defaultColor,
            string operationName,
            Material blitMaterial = null,
            int blitPass = 0,
            Action<ITerrainInfo> beforeBlit = null,
            Action<ITerrainInfo> afterBlit = null)
        {
            if (blitMaterial == null)
                blitMaterial = TerrainPaintUtility.GetBlitMaterial();

            RenderTexture.active = sourceRenderTexture;
            GL.Clear(true, true, defaultColor);

            GL.PushMatrix();
            GL.LoadPixelMatrix(0, m_PixelRect.width, 0, m_PixelRect.height);
            for (int i = 0; i < m_TerrainTiles.Count; i++)
            {
                TerrainTile terrainTile = m_TerrainTiles[i];
                if (!terrainTile.gatherEnable)
                    continue;

                Texture sourceTexture = terrainToTexture(terrainTile);
                if (sourceTexture == null || !terrainTile.gatherEnable)
                    continue;

                if (sourceTexture.width != m_TargetTextureWidth || sourceTexture.height != m_TargetTextureHeight)
                {
                    Debug.LogWarning(operationName + " requires the same resolution texture for all Terrains - mismatched Terrains are ignored.", terrainTile.terrain);
                    continue;
                }

                beforeBlit?.Invoke(terrainTile);
                if (!terrainTile.gatherEnable)
                    continue;

                FilterMode oldFilterMode = sourceTexture.filterMode;
                sourceTexture.filterMode = FilterMode.Point;

                blitMaterial.SetTexture("_MainTex", sourceTexture);
                blitMaterial.SetPass(blitPass);
                TerrainPaintUtility.DrawQuadPadded(terrainTile.clippedPCPixels, terrainTile.paddedPCPixels,
                    terrainTile.clippedTerrainPixels, terrainTile.paddedTerrainPixels, sourceTexture);

                sourceTexture.filterMode = oldFilterMode;

                afterBlit?.Invoke(terrainTile);
            }
            GL.PopMatrix();
            RenderTexture.active = oldRenderTexture;
        }

        void ScatterInternal(
            Func<ITerrainInfo, RenderTexture> terrainToRT,
            string operationName,
            Material blitMaterial = null,
            int blitPass = 0,
            Action<ITerrainInfo> beforeBlit = null,
            Action<ITerrainInfo> afterBlit = null)
        {
            var oldRT = RenderTexture.active;

            if (blitMaterial == null)
                blitMaterial = TerrainPaintUtility.GetBlitMaterial();

            for (int i = 0; i < m_TerrainTiles.Count; i++)
            {
                TerrainTile terrainTile = m_TerrainTiles[i];
                if (!terrainTile.scatterEnable)
                    continue;

                RenderTexture target = terrainToRT(terrainTile);
                if (target == null || !terrainTile.scatterEnable)
                    continue;

                if (target.width != m_TargetTextureWidth || target.height != m_TargetTextureHeight)
                {
                    Debug.LogWarning(operationName + " requires the same resolution for all Terrains - mismatched Terrains are ignored.", terrainTile.terrain);
                    continue;
                }

                beforeBlit?.Invoke(terrainTile);
                if (!terrainTile.scatterEnable)
                    continue;

                RenderTexture.active = target;
                GL.PushMatrix();
                GL.LoadPixelMatrix(0, target.width, 0, target.height);
                {
                    FilterMode oldFilterMode = destinationRenderTexture.filterMode;
                    destinationRenderTexture.filterMode = FilterMode.Point;

                    blitMaterial.SetTexture("_MainTex", destinationRenderTexture);
                    blitMaterial.SetPass(blitPass);
                    TerrainPaintUtility.DrawQuad(terrainTile.clippedTerrainPixels, terrainTile.clippedPCPixels, destinationRenderTexture);

                    destinationRenderTexture.filterMode = oldFilterMode;
                }
                GL.PopMatrix();

                afterBlit?.Invoke(terrainTile);
            }

            RenderTexture.active = oldRT;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void Gather(Func<ITerrainInfo, Texture> terrainSource, Color defaultColor,
            Material blitMaterial = null, int blitPass = 0,
            Action<ITerrainInfo> beforeBlit = null, Action<ITerrainInfo> afterBlit = null)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.Gather");
                return;
            }
            if (terrainSource != null)
                GatherInternal(terrainSource, defaultColor, "PaintContext.Gather", blitMaterial, blitPass, beforeBlit, afterBlit);
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void Scatter(Func<ITerrainInfo, RenderTexture> terrainDest,
            Material blitMaterial = null, int blitPass = 0,
            Action<ITerrainInfo> beforeBlit = null, Action<ITerrainInfo> afterBlit = null)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.Scatter");
                return;
            }
            if (terrainDest != null)
                ScatterInternal(terrainDest, "PaintContext.Scatter", blitMaterial, blitPass, beforeBlit, afterBlit);
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void GatherHeightmap()
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.GatherHeightmap");
                return;
            }
            var blitMaterial = TerrainPaintUtility.GetHeightBlitMaterial();
            blitMaterial.SetFloat("_Height_Offset", 0.0f);
            blitMaterial.SetFloat("_Height_Scale", 1.0f);

            GatherInternal(
                t => t.terrain.terrainData.heightmapTexture,
                new Color(0.0f, 0.0f, 0.0f, 0.0f),
                "PaintContext.GatherHeightmap",
                blitMaterial: blitMaterial,
                beforeBlit: t =>
                {
                    float invSize = heightWorldSpaceSize > 0f ? 1f / heightWorldSpaceSize : 0f;
                    blitMaterial.SetFloat("_Height_Offset", (t.terrain.GetPosition().y - heightWorldSpaceMin) * invSize * kNormalizedHeightScale);
                    blitMaterial.SetFloat("_Height_Scale", t.terrain.terrainData.size.y * invSize);
                });
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void ScatterHeightmap(string editorUndoName)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.ScatterHeightmap");
                return;
            }
            var blitMaterial = TerrainPaintUtility.GetHeightBlitMaterial();
            blitMaterial.SetFloat("_Height_Offset", 0.0f);
            blitMaterial.SetFloat("_Height_Scale", 1.0f);

            ScatterInternal(
                t => t.terrain.terrainData.heightmapTexture,
                "PaintContext.ScatterHeightmap",
                blitMaterial: blitMaterial,
                beforeBlit: t =>
                {
                    s_OnTerrainTileBeforePaint?.Invoke(t, ToolAction.PaintHeightmap, editorUndoName);
                    blitMaterial.SetFloat("_Height_Offset", (heightWorldSpaceMin - t.terrain.GetPosition().y) / t.terrain.terrainData.size.y * kNormalizedHeightScale);
                    blitMaterial.SetFloat("_Height_Scale", heightWorldSpaceSize / t.terrain.terrainData.size.y);
                },
                afterBlit: t =>
                {
                    var syncMethod = t.terrain.drawInstanced
                        ? TerrainHeightmapSyncControl.None
                        : TerrainHeightmapSyncControl.HeightAndLod;
                    t.terrain.terrainData.DirtyHeightmapRegion(t.clippedTerrainPixels, syncMethod);
                    OnTerrainPainted(t, ToolAction.PaintHeightmap);
                });
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void GatherHoles()
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.GatherHoles");
                return;
            }
            GatherInternal(
                t => t.terrain.terrainData.holesTexture,
                new Color(0.0f, 0.0f, 0.0f, 0.0f),
                "PaintContext.GatherHoles");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void ScatterHoles(string editorUndoName)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.ScatterHoles");
                return;
            }
            ScatterInternal(
                t =>
                {
                    s_OnTerrainTileBeforePaint?.Invoke(t, ToolAction.PaintHoles, editorUndoName);
                    t.terrain.terrainData.CopyActiveRenderTextureToTexture(TerrainData.HolesTextureName, 0, t.clippedPCPixels, t.clippedTerrainPixels.min, true);
                    OnTerrainPainted(t, ToolAction.PaintHoles);
                    return null;
                },
                "PaintContext.ScatterHoles");
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void GatherNormals()
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.GatherNormals");
                return;
            }
            GatherInternal(
                t => t.terrain.normalmapTexture,
                new Color(0.5f, 0.5f, 0.5f, 0.5f),
                "PaintContext.GatherNormals");
        }

        SplatmapUserData GetTerrainLayerUserData(ITerrainInfo context, TerrainLayer terrainLayer = null, bool addLayerIfDoesntExist = false)
        {
            SplatmapUserData userData = context.userData as SplatmapUserData;
            if (userData != null)
            {
                if (terrainLayer == null || terrainLayer == userData.terrainLayer)
                    return userData;
                userData = null;
            }

            if (userData == null)
            {
                int tileLayerIndex = -1;
                if (terrainLayer != null)
                {
                    tileLayerIndex = TerrainPaintUtility.FindTerrainLayerIndex(context.terrain, terrainLayer);
                    if (tileLayerIndex == -1 && addLayerIfDoesntExist)
                    {
                        s_OnTerrainTileBeforePaint?.Invoke(context, ToolAction.AddTerrainLayer, "Adding Terrain Layer");
                        tileLayerIndex = TerrainPaintUtility.AddTerrainLayer(context.terrain, terrainLayer);
                    }
                }

                if (tileLayerIndex != -1)
                {
                    userData = new SplatmapUserData
                    {
                        terrainLayer = terrainLayer,
                        terrainLayerIndex = tileLayerIndex,
                        mapIndex = tileLayerIndex >> 2,
                        channelIndex = tileLayerIndex & 0x3,
                    };
                }
                context.userData = userData;
            }
            return userData;
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void GatherAlphamap(TerrainLayer inputLayer, bool addLayerIfDoesntExist = true)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.GatherAlphamap");
                return;
            }
            if (inputLayer == null)
                return;

            Material copyTerrainLayerMaterial = TerrainPaintUtility.GetCopyTerrainLayerMaterial();
            Vector4[] layerMasks = { new Vector4(1, 0, 0, 0), new Vector4(0, 1, 0, 0), new Vector4(0, 0, 1, 0), new Vector4(0, 0, 0, 1) };

            GatherInternal(
                t =>
                {
                    SplatmapUserData userData = GetTerrainLayerUserData(t, inputLayer, addLayerIfDoesntExist);
                    return userData != null ? TerrainPaintUtility.GetTerrainAlphaMapChecked(t.terrain, userData.mapIndex) : null;
                },
                new Color(0.0f, 0.0f, 0.0f, 0.0f),
                "PaintContext.GatherAlphamap",
                copyTerrainLayerMaterial, 0,
                t =>
                {
                    SplatmapUserData userData = GetTerrainLayerUserData(t);
                    if (userData == null)
                        return;
                    copyTerrainLayerMaterial.SetVector("_LayerMask", layerMasks[userData.channelIndex]);
                });
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public void ScatterAlphamap(string editorUndoName)
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.ScatterAlphamap");
                return;
            }
            Vector4[] layerMasks = { new Vector4(1, 0, 0, 0), new Vector4(0, 1, 0, 0), new Vector4(0, 0, 1, 0), new Vector4(0, 0, 0, 1) };
            Material copyTerrainLayerMaterial = TerrainPaintUtility.GetCopyTerrainLayerMaterial();

            var rtdesc = new RenderTextureDescriptor(destinationRenderTexture.width, destinationRenderTexture.height, GraphicsFormat.R8G8B8A8_UNorm, GraphicsFormat.None)
            {
                sRGB = false,
                useMipMap = false,
                autoGenerateMips = false,
            };
            RenderTexture tempTarget = RenderTexture.GetTemporary(rtdesc);

            ScatterInternal(
                t =>
                {
                    SplatmapUserData userData = GetTerrainLayerUserData(t);
                    if (userData != null)
                    {
                        s_OnTerrainTileBeforePaint?.Invoke(t, ToolAction.PaintTexture, editorUndoName);

                        int targetAlphamapIndex = userData.mapIndex;
                        int targetChannelIndex = userData.channelIndex;
                        Texture2D targetAlphamapTexture = t.terrain.terrainData.alphamapTextures[targetAlphamapIndex];

                        destinationRenderTexture.filterMode = FilterMode.Point;
                        sourceRenderTexture.filterMode = FilterMode.Point;

                        for (int i = 0; i <= t.terrain.terrainData.alphamapTextureCount; i++)
                        {
                            if (i == targetAlphamapIndex)
                                continue;
                            int alphamapIndex = (i == t.terrain.terrainData.alphamapTextureCount) ? targetAlphamapIndex : i;

                            Texture2D alphamapTexture = t.terrain.terrainData.alphamapTextures[alphamapIndex];
                            if (alphamapTexture.width != m_TargetTextureWidth || alphamapTexture.height != m_TargetTextureHeight)
                            {
                                Debug.LogWarning("PaintContext alphamap operations must use the same resolution for all Terrains - mismatched Terrains are ignored.", t.terrain);
                                continue;
                            }

                            RenderTexture.active = tempTarget;
                            GL.PushMatrix();
                            GL.LoadPixelMatrix(0, tempTarget.width, 0, tempTarget.height);
                            {
                                copyTerrainLayerMaterial.SetTexture("_MainTex", destinationRenderTexture);
                                copyTerrainLayerMaterial.SetTexture("_OldAlphaMapTexture", sourceRenderTexture);
                                copyTerrainLayerMaterial.SetTexture("_OriginalTargetAlphaMap", targetAlphamapTexture);

                                copyTerrainLayerMaterial.SetTexture("_AlphaMapTexture", alphamapTexture);
                                copyTerrainLayerMaterial.SetVector("_LayerMask", alphamapIndex == targetAlphamapIndex ? layerMasks[targetChannelIndex] : Vector4.zero);
                                copyTerrainLayerMaterial.SetVector("_OriginalTargetAlphaMask", layerMasks[targetChannelIndex]);
                                copyTerrainLayerMaterial.SetPass(1);

                                TerrainPaintUtility.DrawQuad2(t.clippedPCPixels, t.clippedPCPixels, destinationRenderTexture, t.clippedTerrainPixels, alphamapTexture);
                            }
                            GL.PopMatrix();

                            t.terrain.terrainData.CopyActiveRenderTextureToTexture(TerrainData.AlphamapTextureName, alphamapIndex, t.clippedPCPixels, t.clippedTerrainPixels.min, true);
                        }

                        RenderTexture.active = null;
                        OnTerrainPainted(t, ToolAction.PaintTexture);
                    }
                    return null;
                },
                "PaintContext.ScatterAlphamap",
                copyTerrainLayerMaterial, 0);

            RenderTexture.ReleaseTemporary(tempTarget);
        }

        static void OnTerrainPainted(ITerrainInfo tile, ToolAction action)
        {
            for (int i = 0; i < s_PaintedTerrain.Count; ++i)
            {
                if (tile.terrain == s_PaintedTerrain[i].terrain)
                {
                    var pt = s_PaintedTerrain[i];
                    pt.action |= action;
                    s_PaintedTerrain[i] = pt;
                    return;
                }
            }
            s_PaintedTerrain.Add(new PaintedTerrain { terrain = tile.terrain, action = action });
        }

        [Unbound.ImplementedIn(Compat.EditorTerrainPaintContextFamily)]
        public static void ApplyDelayedActions()
        {
            if (!Compat.EditorTerrainPaintContextMeasured)
            {
                Stubs.NotImplemented("UnityEngine.TerrainTools.PaintContext.ApplyDelayedActions");
                return;
            }
            for (int i = 0; i < s_PaintedTerrain.Count; ++i)
            {
                var pt = s_PaintedTerrain[i];
                if (pt.terrain == null)
                    continue;
                var terrainData = pt.terrain.terrainData;
                if (terrainData == null)
                    continue;
                if ((pt.action & ToolAction.PaintHeightmap) != 0)
                    terrainData.SyncHeightmap();
                if ((pt.action & ToolAction.PaintHoles) != 0)
                    terrainData.SyncTexture(TerrainData.HolesTextureName);
                if ((pt.action & ToolAction.PaintTexture) != 0)
                {
                    terrainData.SetBaseMapDirty();
                    terrainData.SyncTexture(TerrainData.AlphamapTextureName);
                }
                pt.terrain.editorRenderFlags = TerrainRenderFlags.All;
            }
            s_PaintedTerrain.Clear();
        }
    }
}
