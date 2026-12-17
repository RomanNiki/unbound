using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Experimental.Rendering;

namespace UnityEngine
{
    /// <summary>
    /// A terrain's data (a binary `.asset` the Editor writes): the heightmap (heights in 1/32766 of
    /// the height, rows along z), the holes, the splat maps (four layers per RGBA texture) with their
    /// terrain layers, and the trees. Height and normal queries follow the Editor's (measured,
    /// tests/projects/terrain): a cell's two triangles share the diagonal from (x, z) to
    /// (x + 1, z + 1); a vertex's normal sums its quads' diagonal cross products, the heights
    /// extrapolated past the edges.
    /// </summary>
    [ClassId(156)]
    public sealed partial class TerrainData : Object
    {
        // Minimum thickness of flat terrain bounds in the defaultstate reference.
        const float MinimumBoundsHeight = 0.0002f;
        internal const int MaxHeight = 32766;
        internal static readonly int k_MaximumResolution = 4097;
        internal static readonly int k_MinimumDetailResolutionPerPatch = 8;
        internal static readonly int k_MaximumDetailResolutionPerPatch = 1000;
        internal static readonly int k_MaximumDetailPatchCount = 10000;
        internal static readonly int k_MinimumAlphamapResolution = 16;
        internal static readonly int k_MaximumAlphamapResolution = 4096;
        internal static readonly int k_MinimumBaseMapResolution = 16;
        internal static readonly int k_MaximumBaseMapResolution = 2048;

        int m_Resolution = 33;
        ushort[] m_Heights = new ushort[33 * 33];
        Vector3 m_Scale = new Vector3(1f, 600f, 1f) * 1f;
        /// <summary>Compact 1-bit-per-cell hole mask (bit=1 means hole, bit=0 means solid).
        /// Null when the terrain has no holes so solid terrains retain 0 bytes (8x smaller than bool[] when holes exist).</summary>
        byte[] m_HolesBits;
        int m_HoleCount;
        bool m_EnableHolesTextureCompression = true;
        int m_AlphamapResolution = 512;
        int m_BaseMapResolution = Compat.DefaultConstructorStateMeasured ? 512 : 1024;
        Texture2D[] m_AlphaTextures = new Texture2D[0];
        TerrainLayer[] m_Layers = new TerrainLayer[0];
        TreeInstance[] m_TreeInstances = new TreeInstance[0];
        TreePrototype[] m_TreePrototypes = new TreePrototype[0];
        DetailPrototype[] m_DetailPrototypes = new DetailPrototype[0];
        int m_DetailResolution, m_DetailResolutionPerPatch = 32;
        float m_WavingGrassStrength = 0.5f, m_WavingGrassAmount = 0.5f, m_WavingGrassSpeed = 0.5f;
        Color m_WavingGrassTint = new Color(0.7f, 0.6f, 0.5f, 0f);
        /// <summary>Bumped when the heights or holes change: colliders and meshes rebuild.</summary>
        internal int m_HeightsVersion;
        /// <summary>Bumped when the levels of detail follow the heights (all but SetHeightsDelayLOD).</summary>
        internal int m_LodVersion;
        struct DirtyRect
        {
            public bool Has;
            public int MinX, MinY, MaxX, MaxY;
            public void Clear() => Has = false;
            public void Add(RectInt region, int limit)
            {
                int x0 = Math.Max(0, region.xMin), y0 = Math.Max(0, region.yMin);
                int x1 = Math.Min(limit, region.xMax), y1 = Math.Min(limit, region.yMax);
                if (x1 <= x0 || y1 <= y0) return;
                if (!Has) { Has = true; MinX = x0; MinY = y0; MaxX = x1; MaxY = y1; }
                else
                {
                    if (x0 < MinX) MinX = x0;
                    if (y0 < MinY) MinY = y0;
                    if (x1 > MaxX) MaxX = x1;
                    if (y1 > MaxY) MaxY = y1;
                }
            }
            public RectInt Exact() => new RectInt(MinX, MinY, MaxX - MinX, MaxY - MinY);
            public RectInt HeightmapPatchAligned(int resolution)
            {
                const int cell = PatchHeights.Cells;
                int side = Math.Max(1, (resolution - 1) / cell);
                int px0 = Math.Min(side - 1, Math.Max(0, (MinX - 2) / cell));
                int py0 = Math.Min(side - 1, Math.Max(0, (MinY - 2) / cell));
                int px1 = Math.Min(side - 1, MaxX / cell);
                int py1 = Math.Min(side - 1, MaxY / cell);
                int x0 = px0 * cell, y0 = py0 * cell;
                int x1 = Math.Min(resolution, (px1 + 1) * cell + 1);
                int y1 = Math.Min(resolution, (py1 + 1) * cell + 1);
                return new RectInt(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
            }
            public RectInt HolesPatchAligned(int holesResolution)
            {
                const int cell = PatchHeights.Cells;
                int px0 = (MinX / cell) * cell;
                int py0 = (MinY / cell) * cell;
                int px1 = Math.Min(holesResolution, (((MaxX - 1) / cell) + 1) * cell);
                int py1 = Math.Min(holesResolution, (((MaxY - 1) / cell) + 1) * cell);
                return new RectInt(px0, py0, Math.Max(0, px1 - px0), Math.Max(0, py1 - py0));
            }
        }
        DirtyRect m_DirtyHeightmap;
        DirtyRect m_DirtyHoles;
        DirtyRect m_DirtyAlphamap;
        bool m_PendingHeightmapReadback;
        bool m_PendingHolesReadback;
        /// <summary>Optional test hook to supply synthetic RenderTexture pixels when running headless without a GPU.</summary>
        internal static Func<RenderTexture, RectInt, bool, byte[]> s_TestReadbackOverride;
        /// <summary>Bumped when the splat maps or layers change.</summary>
        internal int m_SplatVersion;
        /// <summary>Bumped when the trees or their prototypes change.</summary>
        internal int m_TreesVersion;
        /// <summary>The terrains and colliders that use this data.</summary>
        internal readonly List<Component> m_Users = new List<Component>();

        public TerrainData()
        {
            m_Scale = Compat.DefaultConstructorStateMeasured ? Vector3.one : new Vector3(1000f / 32f, 600f, 1000f / 32f);
        }

        // ------------------------------------------------------------ heightmap

        public int heightmapResolution
        {
            get => m_Resolution;
            set
            {
                // A power of two plus one, from 33 to 4097; the size stays.
                int resolution = GetAdjustedSize(value);
                var size = this.size;
                m_Resolution = resolution;
                m_Heights = new ushort[resolution * resolution];
                // "the overriden values get reset when the terrain resolution is changed" (Scripting
                // API, OverrideMaximumHeightError / OverrideMinMaxPatchHeights).
                ClearLodOverrides();
                m_HolesBits = null;
                m_HoleCount = 0;
                InvalidateHeightmapTexture();
                InvalidateHolesTexture();
                m_DirtyHeightmap.Clear();
                m_DirtyHoles.Clear();
                this.size = size;
                HeightsChanged();
                TerrainCallbacks.InvokeHeightmapChangedCallback(this, new RectInt(0, 0, resolution, resolution), true);
                TerrainCallbacks.InvokeTextureChangedCallback(this, HolesTextureName, new RectInt(0, 0, resolution - 1, resolution - 1), true);
            }
        }

        internal int GetAdjustedSize(int size)
        {
            int n = Mathf.Clamp(size, 33, k_MaximumResolution) - 1;
            return Mathf.ClosestPowerOfTwo(n) + 1;
        }

        [global::System.@ObsoleteAttribute("Please use heightmapResolution instead. (UnityUpgradable) -> heightmapResolution", false)]
        public int heightmapWidth => m_Resolution;
        [global::System.@ObsoleteAttribute("Please use heightmapResolution instead. (UnityUpgradable) -> heightmapResolution", false)]
        public int heightmapHeight => m_Resolution;

        public Vector3 heightmapScale => m_Scale;

        public Vector3 size
        {
            get => new Vector3(m_Scale.x * (m_Resolution - 1), m_Scale.y, m_Scale.z * (m_Resolution - 1));
            set
            {
                m_Scale = new Vector3(value.x / (m_Resolution - 1), value.y, value.z / (m_Resolution - 1));
                HeightsChanged();
                if (Compat.EditorTerrainToolsStaticMeasured) EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        public Bounds bounds
        {
            get
            {
                var s = size;
                float low, high;
                if (m_ExtentsOverride != null && m_ExtentsOverride.Length > 0)
                {
                    // The whole heightmap's patch, the last of the overridden extents (matches the
                    // Unity 6000.0.71f1 Editor, tests/projects/terrainoverrides lod.extents*).
                    var root = m_ExtentsOverride[m_ExtentsOverride.Length - 1];
                    low = root.min * s.y;
                    high = root.max * s.y;
                }
                else
                {
                    var (min, max) = HeightRange();
                    low = min / (float)MaxHeight * s.y;
                    high = max / (float)MaxHeight * s.y;
                }
                return new Bounds(new Vector3(s.x * 0.5f, (low + high) * 0.5f, s.z * 0.5f), new Vector3(s.x, Math.Max(high - low, MinimumBoundsHeight), s.z));
            }
        }

        /// <summary>The heightmap's lowest and highest samples, kept until the heights change
        /// (renderers read the bounds once per patch and frame).</summary>
        (int, int) HeightRange()
        {
            if (!ReferenceEquals(m_RangeOf, m_Heights) || m_RangeVersion != m_HeightsVersion)
            {
                int min = ushort.MaxValue, max = 0;
                foreach (var h in m_Heights)
                {
                    if (h < min) min = h;
                    if (h > max) max = h;
                }
                if (m_Heights.Length == 0) min = max = 0;
                m_Range = (min, max);
                m_RangeOf = m_Heights;
                m_RangeVersion = m_HeightsVersion;
            }
            return m_Range;
        }

        (int, int) m_Range;
        ushort[] m_RangeOf;
        int m_RangeVersion;

        [Obsolete("Terrain thickness is no longer required by the physics engine. Set appropriate continuous collision detection modes to fast moving bodies.")]
        public float thickness { get; set; }

        /// <summary>A heightmap sample as stored (0..32766) at a clamped grid point.</summary>
        internal int RawHeight(int x, int y) => m_Heights[Mathf.Clamp(y, 0, m_Resolution - 1) * m_Resolution + Mathf.Clamp(x, 0, m_Resolution - 1)];

        /// <summary>A heightmap sample (0..1) at a clamped grid point.</summary>
        internal float Sample(int x, int y)
        {
            x = Mathf.Clamp(x, 0, m_Resolution - 1);
            y = Mathf.Clamp(y, 0, m_Resolution - 1);
            return m_Heights[y * m_Resolution + x] / (float)MaxHeight;
        }

        internal ushort[] RawHeights => m_Heights;

        public float GetHeight(int x, int y) => Sample(x, y) * m_Scale.y;

        public float[,] GetHeights(int xBase, int yBase, int width, int height)
        {
            if (xBase < 0 || yBase < 0 || width < 0 || height < 0 || xBase + width > m_Resolution || yBase + height > m_Resolution)
                throw new ArgumentException("Trying to access out-of-bounds terrain height information.");
            var result = new float[height, width];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    result[y, x] = m_Heights[(yBase + y) * m_Resolution + xBase + x] / (float)MaxHeight;
            return result;
        }

        public void SetHeights(int xBase, int yBase, float[,] heights) => SetHeightsCore(xBase, yBase, heights, delayLod: false);

        /// <summary>SetHeights without working out the levels of detail again: the patches the
        /// heights touch take an endless error (drawn at their finest) until SyncHeightmap, their
        /// height ranges follow at once (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/terrainlod).</summary>
        public void SetHeightsDelayLOD(int xBase, int yBase, float[,] heights) => SetHeightsCore(xBase, yBase, heights, delayLod: true);

        void SetHeightsCore(int xBase, int yBase, float[,] heights, bool delayLod)
        {
            var pendingPatches = delayLod && heights != null ? Patches() : null;
            if (heights == null) throw new NullReferenceException();
            int height = heights.GetLength(0), width = heights.GetLength(1);
            if (xBase < 0 || yBase < 0 || xBase + width > m_Resolution || yBase + height > m_Resolution)
                throw new ArgumentException("X or Y base out of bounds. Setting up to " + (xBase + width) + "x" + (yBase + height) + " while map size is " + m_Resolution + "x" + m_Resolution);
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                    m_Heights[(yBase + y) * m_Resolution + xBase + x] = QuantizeHeight(heights[y, x]);
            InvalidateHeightmapTexture();
            bool synched = !delayLod;
            var region = new RectInt(xBase, yBase, width, height);
            if (Compat.TerrainCallbacksMeasured && delayLod)
                m_DirtyHeightmap.Add(region, m_Resolution);
            HeightsChanged(synched);
            if (delayLod && pendingPatches != null && heights.Length > 0)
                pendingPatches.Touch(this, xBase, yBase, xBase + width - 1, yBase + height - 1);
            TerrainCallbacks.InvokeHeightmapChangedCallback(this, region, synched);
        }

        static ushort QuantizeHeight(float height)
        {
            if (Compat.TerrainTexturesMeasured)
            {
                // Unity 6000.0.71f1 rounds halfway samples up (0.75 * 32766 = 24574.5 -> 24575,
                // measured in tests/projects/terraintextures delayLod.beforeSync / afterSync).
                if (float.IsNaN(height)) return 0;
                return (ushort)(int)(Mathf.Clamp01(height) * MaxHeight + 0.5f);
            }
            return (ushort)Mathf.RoundToInt(Mathf.Clamp01(height) * MaxHeight);
        }

        static void ValidateRegion(RectInt region, int resolution)
        {
            if (region.x < 0 || region.x >= resolution)
                throw new ArgumentOutOfRangeException("region.x");
            if (region.width <= 0 || region.xMax > resolution)
                throw new ArgumentOutOfRangeException("region.width");
            if (region.y < 0 || region.y >= resolution)
                throw new ArgumentOutOfRangeException("region.y");
            if (region.height <= 0 || region.yMax > resolution)
                throw new ArgumentOutOfRangeException("region.height");
        }

        static RectInt ClampRegion(RectInt region, int resolution)
        {
            int x0 = Math.Max(0, region.xMin), y0 = Math.Max(0, region.yMin);
            int x1 = Math.Min(resolution, region.xMax), y1 = Math.Min(resolution, region.yMax);
            return new RectInt(x0, y0, Math.Max(0, x1 - x0), Math.Max(0, y1 - y0));
        }

        public void SyncHeightmap()
        {
            if (m_PendingHeightmapReadback && m_HeightmapTexture != null)
            {
                m_PendingHeightmapReadback = false;
                var syncRect = m_DirtyHeightmap.Has ? m_DirtyHeightmap.Exact() : new RectInt(0, 0, m_Resolution, m_Resolution);
                SyncHeightmapFromRenderTexture(m_HeightmapTexture, syncRect, syncRect.min);
            }
            HeightsChanged();
            if (!Compat.TerrainCallbacksMeasured || !m_DirtyHeightmap.Has) return;
            var region = m_DirtyHeightmap.HeightmapPatchAligned(m_Resolution);
            m_DirtyHeightmap.Clear();
            TerrainCallbacks.InvokeHeightmapChangedCallback(this, region, true);
        }

        public void DirtyHeightmapRegion(RectInt region, TerrainHeightmapSyncControl syncControl)
        {
            if (!Compat.TerrainCallbacksMeasured)
            {
                if (m_HeightmapTexture != null)
                {
                    var clamped = ClampRegion(region, m_Resolution);
                    if (clamped.width > 0 && clamped.height > 0)
                        SyncHeightmapFromRenderTexture(m_HeightmapTexture, clamped, clamped.min);
                }
                HeightsChanged();
                return;
            }
            ValidateRegion(region, m_Resolution);
            bool synched = syncControl == TerrainHeightmapSyncControl.HeightAndLod;
            if (m_HeightmapTexture != null)
            {
                if (syncControl == TerrainHeightmapSyncControl.None)
                    m_PendingHeightmapReadback = true;
                else
                {
                    RectInt syncRect = region;
                    if (m_PendingHeightmapReadback)
                    {
                        var pending = m_DirtyHeightmap;
                        pending.Add(region, m_Resolution);
                        syncRect = pending.Exact();
                        m_PendingHeightmapReadback = false;
                    }
                    SyncHeightmapFromRenderTexture(m_HeightmapTexture, syncRect, syncRect.min);
                }
            }
            if (!synched) m_DirtyHeightmap.Add(region, m_Resolution);
            HeightsChanged(synched);
            TerrainCallbacks.InvokeHeightmapChangedCallback(this, region, synched);
        }

        [global::System.@ObsoleteAttribute("Please use DirtyHeightmapRegion instead.", false)]
        public void UpdateDirtyRegion(int x, int y, int width, int height, bool syncHeightmapTextureImmediately) =>
            DirtyHeightmapRegion(new RectInt(x, y, width, height), syncHeightmapTextureImmediately ? TerrainHeightmapSyncControl.HeightOnly : TerrainHeightmapSyncControl.None);

        /// <summary>The trees changed: the terrains redraw them, the colliders rebuild theirs.</summary>
        internal void TreesChanged()
        {
            m_TreesVersion++;
            foreach (var user in m_Users.ToArray())
                if (user is TerrainCollider collider) collider.ShapeChanged();
        }

        /// <summary>The heights changed; with <paramref name="lod"/> the levels of detail follow.</summary>
        internal void HeightsChanged(bool lod = true)
        {
            m_HeightsVersion++;
            if (lod) m_LodVersion++;
            Unbound.Runtime.RenderWorldNative.InvalidateDynamicSync();
            foreach (var user in m_Users.ToArray())
                if (user is TerrainCollider collider) collider.ShapeChanged();
        }

        /// <summary>The height (in units) at normalized coordinates, on the cell's triangles.</summary>
        public float GetInterpolatedHeight(float x, float y)
        {
            float fx = Mathf.Clamp01(x) * (m_Resolution - 1), fy = Mathf.Clamp01(y) * (m_Resolution - 1);
            int cx = Math.Min((int)fx, m_Resolution - 2), cy = Math.Min((int)fy, m_Resolution - 2);
            float tx = fx - cx, ty = fy - cy;
            float h00 = Sample(cx, cy), h10 = Sample(cx + 1, cy), h01 = Sample(cx, cy + 1), h11 = Sample(cx + 1, cy + 1);
            float h = tx > ty
                ? h00 + (h10 - h00) * tx + (h11 - h10) * ty
                : h00 + (h01 - h00) * ty + (h11 - h01) * tx;
            return h * m_Scale.y;
        }

        public float[,] GetInterpolatedHeights(float xBase, float yBase, int xCount, int yCount, float xInterval, float yInterval)
        {
            var result = new float[yCount, xCount];
            GetInterpolatedHeights(result, 0, 0, xBase, yBase, xCount, yCount, xInterval, yInterval);
            return result;
        }

        public void GetInterpolatedHeights(float[,] results, int resultXOffset, int resultYOffset, float xBase, float yBase, int xCount, int yCount, float xInterval, float yInterval)
        {
            if (results == null) throw new ArgumentNullException(nameof(results));
            for (int y = 0; y < yCount; y++)
                for (int x = 0; x < xCount; x++)
                    results[resultYOffset + y, resultXOffset + x] = GetInterpolatedHeight(xBase + x * xInterval, yBase + y * yInterval);
        }

        /// <summary>A height (0..1) on the grid or past its edge, extrapolated linearly outward
        /// (diagonally past a corner), as the Editor's normals read it.</summary>
        float Extrapolated(int x, int y)
        {
            int n = m_Resolution - 1;
            int dx = x < 0 ? 1 : x > n ? -1 : 0, dy = y < 0 ? 1 : y > n ? -1 : 0;
            if (dx == 0 && dy == 0) return Sample(x, y);
            int ex = Mathf.Clamp(x, 0, n), ey = Mathf.Clamp(y, 0, n);
            return 2f * Sample(ex, ey) - Sample(ex + dx, ey + dy);
        }

        /// <summary>A grid point's normal: the sum of its four quads' normals (each the cross
        /// product of its diagonals), with heights extrapolated past the edges (measured).</summary>
        Vector3 VertexNormal(int x, int y)
        {
            float sx = m_Scale.x, sz = m_Scale.z;
            Vector3 sum = Vector3.zero;
            for (int cy = y - 1; cy <= y; cy++)
                for (int cx = x - 1; cx <= x; cx++)
                {
                    var p00 = new Vector3(cx * sx, Extrapolated(cx, cy) * m_Scale.y, cy * sz);
                    var p10 = new Vector3((cx + 1) * sx, Extrapolated(cx + 1, cy) * m_Scale.y, cy * sz);
                    var p01 = new Vector3(cx * sx, Extrapolated(cx, cy + 1) * m_Scale.y, (cy + 1) * sz);
                    var p11 = new Vector3((cx + 1) * sx, Extrapolated(cx + 1, cy + 1) * m_Scale.y, (cy + 1) * sz);
                    var n = Vector3.Cross(p01 - p10, p11 - p00);
                    if (n.y < 0f) n = -n;
                    sum += n;
                }
            return sum.normalized;
        }

        /// <summary>Weight sum across one axis of the 3x3 Sobel gradient kernel (2 × (1 + 2 + 1)).</summary>
        internal const float SobelNormalUpWeight = 8f;

        /// <summary>Unit surface normal from the eight 3×3 Sobel neighbour heights in world units
        /// and the cell spacing along X and Z.</summary>
        internal static Vector3 SobelNormal(
            float h00, float h01, float h02,
            float h10, float h12,
            float h20, float h21, float h22,
            float cellX, float cellZ)
        {
            float dx = -2f * h01 - h00 - h02 + h20 + 2f * h21 + h22;
            float dz = -2f * h10 - h00 - h20 + h02 + 2f * h12 + h22;
            float nx = cellX != 0f ? -(dx / cellX) : 0f;
            float nz = cellZ != 0f ? -(dz / cellZ) : 0f;
            float len = (float)Math.Sqrt(nx * nx + SobelNormalUpWeight * SobelNormalUpWeight + nz * nz);
            return new Vector3(nx / len, SobelNormalUpWeight / len, nz / len);
        }

        public Vector3 GetInterpolatedNormal(float x, float y)
        {
            float fx = Mathf.Clamp01(x) * (m_Resolution - 1), fy = Mathf.Clamp01(y) * (m_Resolution - 1);
            int cx = Math.Min((int)fx, m_Resolution - 2), cy = Math.Min((int)fy, m_Resolution - 2);
            float tx = fx - cx, ty = fy - cy;
            var n = (VertexNormal(cx, cy) * (1f - tx) + VertexNormal(cx + 1, cy) * tx) * (1f - ty)
                + (VertexNormal(cx, cy + 1) * (1f - tx) + VertexNormal(cx + 1, cy + 1) * tx) * ty;
            return n.normalized;
        }

        /// <summary>The slope in degrees: the arc cosine of the normal's y, as the Editor computes it
        /// (on nearly flat ground a last-digit difference of the normal shows: 0.8673 vs 0.8675).</summary>
        public float GetSteepness(float x, float y) => Mathf.Acos(Mathf.Clamp(GetInterpolatedNormal(x, y).y, -1f, 1f)) * Mathf.Rad2Deg;

        const int TextureUploadStripRows = 128;

        RenderTexture m_HeightmapTexture;
        RenderTexture m_HolesTexture;

        /// <summary>The heightmap render texture (<c>TerrainHeightMap</c>, <c>R16_UNorm</c>,
        /// bilinear, clamped, <c>HideFlags(125)</c>), populated with the raw 0..32766 height
        /// samples (so height 1.0 reads as 32766/65535), recreated after height or resolution
        /// changes and destroyed with this <see cref="TerrainData"/> (measured on Unity
        /// 6000.0.71f1, <c>tests/projects/terraintextures</c>).</summary>
        public RenderTexture heightmapTexture
        {
            [Unbound.ImplementedIn(Compat.TerrainTexturesFamily)]
            get
            {
                ThrowIfDestroyed();
                if (!Compat.TerrainTexturesMeasured)
                {
                    ReportUnsupported("heightmapTexture");
                    return null;
                }
                if (m_HeightmapTexture == null) m_HeightmapTexture = MakeHeightmapTexture();
                return m_HeightmapTexture;
            }
        }

        /// <summary>Unity's <c>UnpackHeightmap</c> in URP (<c>Common.hlsl</c>) and built-in
        /// (<c>UnityCG.cginc</c>) decodes <c>(r + g * 256) / 257</c> under <c>SHADER_API_VULKAN</c>,
        /// matching little-endian 16-bit samples stored as <c>R8G8_UNorm</c> (<c>RG16</c>); OpenGL
        /// Core and Metal read <c>R16_UNorm</c> (<c>height.r</c>) directly.</summary>
        internal static bool HeightmapUsesSplitR8G8 => SystemInfo.graphicsDeviceType == Rendering.GraphicsDeviceType.Vulkan;

        RenderTexture MakeHeightmapTexture()
        {
            int n = m_Resolution;
            bool splitR8G8 = HeightmapUsesSplitR8G8;
            var rtFormat = splitR8G8 ? GraphicsFormat.R8G8_UNorm : GraphicsFormat.R16_UNorm;
            var uploadFormat = splitR8G8 ? TextureFormat.RG16 : TextureFormat.R16;
            var rt = new RenderTexture(n, n, 0, rtFormat)
            {
                name = "TerrainHeightMap",
                useMipMap = false,
                autoGenerateMips = true,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 1,
                hideFlags = (HideFlags)125,
            };
            rt.Create();
            int stripRows = Math.Min(n, TextureUploadStripRows);
            var strip = new Texture2D(n, stripRows, uploadFormat, false, true)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave,
            };
            try
            {
                for (int y = 0; y < n; y += stripRows)
                {
                    int rows = Math.Min(stripRows, n - y);
                    if (rows == stripRows)
                    {
                        strip.SetPixelData(m_Heights, 0, sourceDataStartIndex: y * n);
                        strip.ApplyQuietly(false);
                        Graphics.CopyTexture(strip, 0, 0, 0, 0, n, rows, rt, 0, 0, 0, y);
                    }
                    else
                    {
                        var rem = new Texture2D(n, rows, uploadFormat, false, true)
                        {
                            filterMode = FilterMode.Point,
                            wrapMode = TextureWrapMode.Clamp,
                            hideFlags = HideFlags.HideAndDontSave,
                        };
                        try
                        {
                            rem.SetPixelData(m_Heights, 0, sourceDataStartIndex: y * n);
                            rem.ApplyQuietly(false);
                            Graphics.CopyTexture(rem, 0, 0, 0, 0, n, rows, rt, 0, 0, 0, y);
                        }
                        finally
                        {
                            DestroyImmediate(rem);
                        }
                    }
                }
            }
            finally
            {
                DestroyImmediate(strip);
            }
            return rt;
        }

        void InvalidateHeightmapTexture()
        {
            if (m_HeightmapTexture != null)
            {
                DestroyImmediate(m_HeightmapTexture);
                m_HeightmapTexture = null;
            }
            Unbound.Runtime.RenderWorldNative.InvalidateDynamicSync();
        }

        internal bool HasHolesAllocation => m_HolesBits != null;

        static byte[] ReadRenderTexturePixels(RenderTexture source, RectInt sourceRect, bool asFloat)
        {
            if (source == null || sourceRect.width <= 0 || sourceRect.height <= 0) return null;
            if (s_TestReadbackOverride != null)
                return s_TestReadbackOverride(source, sourceRect, asFloat);
            return Native.ReadPixels(source.EnsureCreated(), sourceRect.x, sourceRect.y, sourceRect.width, sourceRect.height, asFloat);
        }

        static void ValidateSourceRect(RectInt sourceRect, int width, int height)
        {
            if (sourceRect.x < 0 || sourceRect.x >= width)
                throw new ArgumentOutOfRangeException("sourceRect.x");
            if (sourceRect.width <= 0 || sourceRect.xMax > width)
                throw new ArgumentOutOfRangeException("sourceRect.width");
            if (sourceRect.y < 0 || sourceRect.y >= height)
                throw new ArgumentOutOfRangeException("sourceRect.y");
            if (sourceRect.height <= 0 || sourceRect.yMax > height)
                throw new ArgumentOutOfRangeException("sourceRect.height");
        }

        unsafe bool SyncHeightmapFromRenderTexture(RenderTexture source, RectInt sourceRect, Vector2Int dest)
        {
            var bytes = ReadRenderTexturePixels(source, sourceRect, asFloat: true);
            int w = sourceRect.width, h = sourceRect.height;
            if (bytes == null || bytes.Length < w * h * 16) return false;
            bool splitR8G8 = source.graphicsFormat == GraphicsFormat.R8G8_UNorm;
            fixed (byte* raw = bytes)
            {
                var f = (float*)raw;
                for (int y = 0; y < h; y++)
                {
                    int row = (dest.y + y) * m_Resolution + dest.x;
                    for (int x = 0; x < w; x++)
                    {
                        float r = f[0];
                        float g = f[1];
                        f += 4;
                        ushort sample;
                        if (splitR8G8)
                        {
                            int lo = Math.Clamp((int)(Mathf.Clamp01(r) * 255f + 0.5f), 0, 255);
                            int hi = Math.Clamp((int)(Mathf.Clamp01(g) * 255f + 0.5f), 0, 255);
                            sample = (ushort)Math.Clamp(lo | (hi << 8), 0, MaxHeight);
                        }
                        else
                        {
                            sample = float.IsNaN(r)
                                ? (ushort)0
                                : (ushort)Math.Clamp((int)(Mathf.Clamp01(r) * 65535f + 0.5f), 0, MaxHeight);
                        }
                        m_Heights[row + x] = sample;
                    }
                }
            }
            return true;
        }

        unsafe bool SyncHolesFromRenderTexture(RenderTexture source, RectInt sourceRect, Vector2Int dest)
        {
            var bytes = ReadRenderTexturePixels(source, sourceRect, asFloat: true);
            int w = sourceRect.width, h = sourceRect.height;
            if (bytes == null || bytes.Length < w * h * 16) return false;
            int n = holesResolution;
            fixed (byte* raw = bytes)
            {
                var f = (float*)raw;
                for (int y = 0; y < h; y++)
                {
                    int row = (dest.y + y) * n + dest.x;
                    for (int x = 0; x < w; x++)
                    {
                        float r = f[0];
                        f += 4;
                        SetSolidCell(row + x, !float.IsNaN(r) && r >= 0.5f);
                    }
                }
            }
            if (m_HoleCount == 0) m_HolesBits = null;
            return true;
        }

        unsafe bool SyncAlphamapFromRenderTexture(int textureIndex, RenderTexture source, RectInt sourceRect, Vector2Int dest)
        {
            var bytes = ReadRenderTexturePixels(source, sourceRect, asFloat: false);
            int w = sourceRect.width, h = sourceRect.height;
            if (bytes == null || bytes.Length < w * h * 4) return false;
            var texture = m_AlphaTextures[textureIndex];
            if (texture == null) return false;
            var pixels = texture.GetPixels32();
            int tw = texture.width;
            for (int y = 0; y < h; y++)
            {
                int dstRow = (dest.y + y) * tw + dest.x;
                int srcRow = y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    int off = srcRow + x * 4;
                    pixels[dstRow + x] = new Color32(bytes[off], bytes[off + 1], bytes[off + 2], bytes[off + 3]);
                }
            }
            texture.SetPixels32(pixels);
            texture.ApplyQuietly();
            return true;
        }

        public void CopyActiveRenderTextureToHeightmap(RectInt sourceRect, Vector2Int dest, TerrainHeightmapSyncControl syncControl)
        {
            ThrowIfDestroyed();
            var active = RenderTexture.active;
            if (active == null)
            {
                Debug.LogError("CopyActiveRenderTextureToHeightmap requires an active RenderTexture.");
                return;
            }
            ValidateSourceRect(sourceRect, active.width, active.height);
            var destRegion = new RectInt(dest.x, dest.y, sourceRect.width, sourceRect.height);
            ValidateRegion(destRegion, m_Resolution);
            bool formatMismatch = m_HeightmapTexture != null && !ReferenceEquals(active, m_HeightmapTexture) && active.graphicsFormat != m_HeightmapTexture.graphicsFormat;
            if (m_HeightmapTexture != null && !ReferenceEquals(active, m_HeightmapTexture) && !formatMismatch)
                Graphics.CopyTexture(active, 0, 0, sourceRect.x, sourceRect.y, sourceRect.width, sourceRect.height, m_HeightmapTexture, 0, 0, dest.x, dest.y);
            if (syncControl == TerrainHeightmapSyncControl.None && m_HeightmapTexture != null && !formatMismatch)
            {
                m_PendingHeightmapReadback = true;
            }
            else
            {
                SyncHeightmapFromRenderTexture(active, sourceRect, dest);
                if (formatMismatch)
                    InvalidateHeightmapTexture();
            }
            bool synched = syncControl == TerrainHeightmapSyncControl.HeightAndLod;
            if (Compat.TerrainCallbacksMeasured && !synched)
                m_DirtyHeightmap.Add(destRegion, m_Resolution);
            HeightsChanged(synched);
            TerrainCallbacks.InvokeHeightmapChangedCallback(this, destRegion, synched);
        }

        // ------------------------------------------------------------ level-of-detail overrides

        float[] m_ErrorOverride;
        PatchExtents[] m_ExtentsOverride;
        internal int m_LodOverrideVersion;

        /// <summary>The overridden largest height error of each patch, in the getter's order and
        /// units; null when not overridden.</summary>
        internal float[] ErrorOverride => m_ErrorOverride;

        /// <summary>The overridden lowest and highest heights of each patch; null when not overridden.</summary>
        internal PatchExtents[] ExtentsOverride => m_ExtentsOverride;

        /// <summary>Replaces the patches' "maximum tessellation height error" (Scripting API) the
        /// levels of detail are chosen by; one value a patch, in GetMaximumHeightError's order, else
        /// an error and nothing changes, and the getter keeps answering the heightmap's own errors
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/terrainoverrides lod.error*). As
        /// the Scripting API says, it lasts through painting and scripted height changes and is reset
        /// by a resolution change; its effect on drawing is not measured.</summary>
        public void OverrideMaximumHeightError(float[] maxError)
        {
            int given = maxError?.Length ?? 0, count = PatchCount();
            if (given != count)
            {
                Debug.LogError($"Override maximum height error array size {given} not equal to patchCount of {count} bytes");
                return;
            }
            m_ErrorOverride = (float[])maxError.Clone();
            m_LodOverrideVersion++;
        }

        /// <summary>Replaces "the minimum and maximum patch heights for every renderable terrain
        /// patch" (Scripting API); one pair a patch, in GetPatchMinMaxHeights' order (the sizes in
        /// the error count both heights of each), else an error and nothing changes. The getter keeps
        /// answering the heightmap's own ranges; the bounds take the whole heightmap's patch, the
        /// last, also after later height changes (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/terrainoverrides lod.extents*); a resolution change resets it, as the
        /// Scripting API says. The patches' culling and level-of-detail ranges use it too
        /// (Unbound's choice, not measured).</summary>
        public void OverrideMinMaxPatchHeights(PatchExtents[] minMaxHeights)
        {
            int given = minMaxHeights?.Length ?? 0, count = PatchCount();
            if (given != count)
            {
                Debug.LogError($"Override patch heights array size {given * 2} not equal to patchCount of {count * 2} bytes");
                return;
            }
            m_ExtentsOverride = (PatchExtents[])minMaxHeights.Clone();
            m_LodOverrideVersion++;
            Unbound.Runtime.RenderWorldNative.InvalidateDynamicSync();
        }

        void ClearLodOverrides()
        {
            if (m_ErrorOverride == null && m_ExtentsOverride == null) return;
            m_ErrorOverride = null;
            m_ExtentsOverride = null;
            m_LodOverrideVersion++;
            Unbound.Runtime.RenderWorldNative.InvalidateDynamicSync();
        }

        // ------------------------------------------------------------ holes

        public int holesResolution => m_Resolution - 1;

        public bool enableHolesTextureCompression
        {
            get => m_EnableHolesTextureCompression;
            set => m_EnableHolesTextureCompression = value;
        }

        /// <summary>Terrain holes textures are never compressed in the Editor (Unity 6000.0
        /// Scripting API <c>TerrainData.enableHolesTextureCompression</c> and
        /// <c>tests/projects/terraintextures</c>).</summary>
        internal bool IsHolesTextureCompressed() => !Compat.TerrainTexturesMeasured && m_EnableHolesTextureCompression;

        /// <summary>Whether the cell at (x, y) of the holes map is solid.</summary>
        internal bool Solid(int x, int y)
        {
            int n = m_Resolution - 1;
            if (m_HolesBits == null || x < 0 || y < 0 || x >= n || y >= n) return true;
            int idx = y * n + x;
            return (m_HolesBits[idx >> 3] & (1 << (idx & 7))) == 0;
        }

        internal bool HasHoles => m_HoleCount > 0;

        void SetSolidCell(int idx, bool solid)
        {
            int byteIdx = idx >> 3;
            byte mask = (byte)(1 << (idx & 7));
            if (solid)
            {
                if (m_HolesBits == null) return;
                if ((m_HolesBits[byteIdx] & mask) != 0)
                {
                    m_HolesBits[byteIdx] &= (byte)~mask;
                    m_HoleCount--;
                }
            }
            else
            {
                if (m_HolesBits == null)
                {
                    int n = m_Resolution - 1;
                    m_HolesBits = new byte[(n * n + 7) >> 3];
                }
                if ((m_HolesBits[byteIdx] & mask) == 0)
                {
                    m_HolesBits[byteIdx] |= mask;
                    m_HoleCount++;
                }
            }
        }

        public bool IsHole(int x, int y) => !Solid(x, y);

        public bool[,] GetHoles(int xBase, int yBase, int width, int height)
        {
            int n = m_Resolution - 1;
            if (xBase < 0 || yBase < 0 || width < 0 || height < 0 || xBase + width > n || yBase + height > n)
                throw new ArgumentException("Trying to access out-of-bounds terrain holes information.");
            var result = new bool[height, width];
            var bits = m_HolesBits;
            if (bits == null)
            {
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                        result[y, x] = true;
                return result;
            }
            for (int y = 0; y < height; y++)
            {
                int row = (yBase + y) * n + xBase;
                for (int x = 0; x < width; x++)
                {
                    int idx = row + x;
                    result[y, x] = (bits[idx >> 3] & (1 << (idx & 7))) == 0;
                }
            }
            return result;
        }

        public void SetHoles(int xBase, int yBase, bool[,] holes) => SetHolesCore(xBase, yBase, holes, delayLod: false);

        public void SetHolesDelayLOD(int xBase, int yBase, bool[,] holes) =>
            SetHolesCore(xBase, yBase, holes, delayLod: Compat.TerrainCallbacksMeasured);

        void SetHolesCore(int xBase, int yBase, bool[,] holes, bool delayLod)
        {
            if (holes == null) throw new NullReferenceException();
            int n = m_Resolution - 1, height = holes.GetLength(0), width = holes.GetLength(1);
            if (xBase < 0 || yBase < 0 || xBase + width > n || yBase + height > n)
                throw new ArgumentException("Trying to access out-of-bounds terrain holes information.");
            for (int y = 0; y < height; y++)
            {
                int row = (yBase + y) * n + xBase;
                for (int x = 0; x < width; x++)
                    SetSolidCell(row + x, holes[y, x]);
            }
            if (m_HoleCount == 0) m_HolesBits = null;
            InvalidateHolesTexture();
            bool synched = !delayLod;
            var region = new RectInt(xBase, yBase, width, height);
            if (Compat.TerrainCallbacksMeasured)
            {
                if (delayLod) m_DirtyHoles.Add(region, holesResolution);
                HeightsChanged(synched);
                TerrainCallbacks.InvokeTextureChangedCallback(this, HolesTextureName, region, synched);
            }
            else
            {
                HeightsChanged();
            }
            if (Compat.EditorTerrainToolsStaticMeasured) EditorHooks.Current.MarkObjectDirty(this);
        }

        /// <summary>The holes render texture (<c>TerrainHolesMap</c>, <c>R8_UNorm</c>, point,
        /// clamped, <c>HideFlags(125)</c>), populated with 1 for solid cells and 0 for holes,
        /// recreated after hole or resolution changes and destroyed with this
        /// <see cref="TerrainData"/> (measured on Unity 6000.0.71f1,
        /// <c>tests/projects/terraintextures</c>).</summary>
        public Texture holesTexture
        {
            [Unbound.ImplementedIn(Compat.TerrainTexturesFamily)]
            get
            {
                ThrowIfDestroyed();
                if (!Compat.TerrainTexturesMeasured)
                {
                    ReportUnsupported("holesTexture");
                    return null;
                }
                return GetHolesTexture();
            }
        }

        [Unbound.ImplementedIn(Compat.TerrainTexturesFamily)]
        internal RenderTexture GetHolesTexture()
        {
            ThrowIfDestroyed();
            if (!Compat.TerrainTexturesMeasured)
            {
                ReportUnsupported("GetHolesTexture");
                return null;
            }
            if (m_HolesTexture == null) m_HolesTexture = MakeHolesTexture();
            return m_HolesTexture;
        }

        internal RenderTexture holesRenderTexture
        {
            [Unbound.ImplementedIn(Compat.TerrainTexturesFamily)]
            get => GetHolesTexture();
        }

        RenderTexture MakeHolesTexture()
        {
            int n = holesResolution;
            var rt = new RenderTexture(n, n, 0, GraphicsFormat.R8_UNorm)
            {
                name = "TerrainHolesMap",
                useMipMap = false,
                autoGenerateMips = true,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                anisoLevel = 1,
                hideFlags = (HideFlags)125,
            };
            rt.Create();
            int stripRows = Math.Min(n, TextureUploadStripRows);
            var strip = new Texture2D(n, stripRows, TextureFormat.R8, false, true)
            {
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave,
            };
            try
            {
                var stripBytes = new byte[n * stripRows];
                var bits = m_HolesBits;
                if (bits == null)
                {
                    Array.Fill(stripBytes, (byte)255);
                    strip.SetPixelData(stripBytes, 0);
                    strip.ApplyQuietly(false);
                    for (int y = 0; y < n; y += stripRows)
                    {
                        int rows = Math.Min(stripRows, n - y);
                        Graphics.CopyTexture(strip, 0, 0, 0, 0, n, rows, rt, 0, 0, 0, y);
                    }
                }
                else
                {
                    for (int y = 0; y < n; y += stripRows)
                    {
                        int rows = Math.Min(stripRows, n - y);
                        int start = y * n;
                        int count = rows * n;
                        for (int i = 0; i < count; i++)
                        {
                            int idx = start + i;
                            stripBytes[i] = (bits[idx >> 3] & (1 << (idx & 7))) == 0 ? (byte)255 : (byte)0;
                        }
                        strip.SetPixelData(stripBytes, 0);
                        strip.ApplyQuietly(false);
                        Graphics.CopyTexture(strip, 0, 0, 0, 0, n, rows, rt, 0, 0, 0, y);
                    }
                }
            }
            finally
            {
                DestroyImmediate(strip);
            }
            return rt;
        }

        void InvalidateHolesTexture()
        {
            if (m_HolesTexture != null)
            {
                DestroyImmediate(m_HolesTexture);
                m_HolesTexture = null;
            }
        }

        internal override void OnEngineDestroy()
        {
            base.OnEngineDestroy();
            InvalidateHeightmapTexture();
            InvalidateHolesTexture();
        }

        // ------------------------------------------------------------ splat maps

        [Unbound.EditorFaithful("a constant in Unity too")]
        public static string AlphamapTextureName => "alphamap";
        [Unbound.EditorFaithful("a constant in Unity too")]
        public static string HolesTextureName => "holes";

        public int alphamapLayers => m_Layers.Length;

        public int alphamapResolution
        {
            get => m_AlphamapResolution;
            set
            {
                m_AlphamapResolution = Mathf.Clamp(Mathf.ClosestPowerOfTwo(value), k_MinimumAlphamapResolution, k_MaximumAlphamapResolution);
                m_DirtyAlphamap.Clear();
                ResetAlphamaps();
                TerrainCallbacks.InvokeTextureChangedCallback(this, AlphamapTextureName, new RectInt(0, 0, m_AlphamapResolution, m_AlphamapResolution), true);
            }
        }

        public int alphamapWidth => m_AlphamapResolution;
        public int alphamapHeight => m_AlphamapResolution;

        public int baseMapResolution
        {
            get => m_BaseMapResolution;
            set => m_BaseMapResolution = Mathf.Clamp(Mathf.ClosestPowerOfTwo(value), k_MinimumBaseMapResolution, k_MaximumBaseMapResolution);
        }

        public int alphamapTextureCount => m_AlphaTextures.Length;

        public Texture2D[] alphamapTextures => (Texture2D[])m_AlphaTextures.Clone();

        internal Texture2D[] AlphaTextures => m_AlphaTextures;

        internal int SplatVersion => m_SplatVersion;

        public Texture2D GetAlphamapTexture(int index)
        {
            if (index < 0 || index >= m_AlphaTextures.Length)
            {
                if (Compat.EditorTerrainPaintContextMeasured)
                    return Texture2D.blackTexture;
                throw new ArgumentException("Invalid alphamap texture index.");
            }
            return m_AlphaTextures[index];
        }

        internal float GetAlphamapResolutionInternal() => m_AlphamapResolution;

        /// <summary>The layers themselves (<see cref="terrainLayers"/> returns a copy).</summary>
        internal TerrainLayer[] Layers => m_Layers;

        public TerrainLayer[] terrainLayers
        {
            get => (TerrainLayer[])m_Layers.Clone();
            set
            {
                var layers = value ?? new TerrainLayer[0];
                bool wasEmpty = m_Layers.Length == 0;
                bool hadAlpha0 = m_AlphaTextures.Length > 0;
                m_Layers = (TerrainLayer[])layers.Clone();
                EnsureAlphaTextures(fillFirstLayer: wasEmpty && m_Layers.Length > 0);
                // The first layer of a terrain without any covers it all.
                if (wasEmpty && m_Layers.Length > 0 && hadAlpha0)
                {
                    var t = m_AlphaTextures[0];
                    var pixels = new Color32[m_AlphamapResolution * m_AlphamapResolution];
                    Array.Fill(pixels, new Color32(255, 0, 0, 0));
                    t.SetPixels32(pixels);
                    t.ApplyQuietly();
                }
                m_SplatVersion++;
            }
        }

        public void SetTerrainLayersRegisterUndo(TerrainLayer[] terrainLayers, string undoName) => this.terrainLayers = terrainLayers;

        [global::System.@ObsoleteAttribute("TerrainData.splatPrototypes is obsolete. Use TerrainData.terrainLayers instead.", false)]
        public SplatPrototype[] splatPrototypes
        {
            get
            {
                ReportUnsupported("splatPrototypes");
                return new SplatPrototype[0];
            }
            set => ReportUnsupported("splatPrototypes");
        }

        void EnsureAlphaTextures(bool fillFirstLayer = false)
        {
            int needed = (m_Layers.Length + 3) / 4;
            if (m_AlphaTextures.Length >= needed) return;
            int old = m_AlphaTextures.Length;
            Array.Resize(ref m_AlphaTextures, needed);
            for (int i = old; i < needed; i++) m_AlphaTextures[i] = NewAlphaTexture(i, fillFirstLayer && i == 0);
        }

        Texture2D NewAlphaTexture(int index, bool fillFirstLayer = false)
        {
            var t = new Texture2D(m_AlphamapResolution, m_AlphamapResolution, TextureFormat.RGBA32, true, true)
            {
                name = "SplatAlpha " + index,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            var pixels = new Color32[m_AlphamapResolution * m_AlphamapResolution];
            if (fillFirstLayer) Array.Fill(pixels, new Color32(255, 0, 0, 0));
            t.SetPixels32(pixels);
            t.ApplyQuietly();
            return t;
        }

        void ResetAlphamaps()
        {
            m_AlphaTextures = new Texture2D[0];
            var layers = m_Layers;
            m_Layers = new TerrainLayer[0];
            terrainLayers = layers;
        }

        public float[,,] GetAlphamaps(int x, int y, int width, int height)
        {
            if (x < 0 || y < 0 || width < 0 || height < 0 || x + width > m_AlphamapResolution || y + height > m_AlphamapResolution)
                throw new ArgumentException("Invalid argument for GetAlphaMaps");
            int layers = m_Layers.Length;
            var result = new float[height, width, layers];
            for (int t = 0; t * 4 < layers && t < m_AlphaTextures.Length; t++)
            {
                var texture = m_AlphaTextures[t];
                if (texture == null) continue;
                var pixels = texture.GetPixels32();
                int w = texture.width;
                for (int j = 0; j < height; j++)
                    for (int i = 0; i < width; i++)
                    {
                        var c = pixels[(y + j) * w + x + i];
                        for (int k = 0; k < 4 && t * 4 + k < layers; k++)
                            result[j, i, t * 4 + k] = (k switch { 0 => c.r, 1 => c.g, 2 => c.b, _ => c.a }) * (1f / 255f);
                    }
            }
            return result;
        }

        public void SetAlphamaps(int x, int y, float[,,] map)
        {
            if (map == null) throw new NullReferenceException();
            int height = map.GetLength(0), width = map.GetLength(1), layers = map.GetLength(2);
            if (layers != m_Layers.Length) throw new ArgumentException("Float array size wrong (layers should be " + m_Layers.Length + ")");
            if (x < 0 || y < 0 || x + width > m_AlphamapResolution || y + height > m_AlphamapResolution)
                throw new ArgumentException("Invalid argument for SetAlphamaps");
            EnsureAlphaTextures();
            for (int t = 0; t < m_AlphaTextures.Length; t++)
            {
                var texture = m_AlphaTextures[t];
                var pixels = texture.GetPixels32();
                int w = texture.width;
                for (int j = 0; j < height; j++)
                    for (int i = 0; i < width; i++)
                    {
                        ref var c = ref pixels[(y + j) * w + x + i];
                        for (int k = 0; k < 4 && t * 4 + k < layers; k++)
                        {
                            byte b = (byte)Mathf.RoundToInt(Mathf.Clamp01(map[j, i, t * 4 + k]) * 255f);
                            switch (k)
                            {
                                case 0: c.r = b; break;
                                case 1: c.g = b; break;
                                case 2: c.b = b; break;
                                default: c.a = b; break;
                            }
                        }
                    }
                texture.SetPixels32(pixels);
                texture.ApplyQuietly();
            }
            m_DirtyAlphamap.Clear();
            m_SplatVersion++;
            TerrainCallbacks.InvokeTextureChangedCallback(this, AlphamapTextureName, new RectInt(x, y, width, height), true);
        }

        public void SetBaseMapDirty() => m_SplatVersion++;

        public void SyncTexture(string textureName)
        {
            if (!Compat.TerrainCallbacksMeasured)
            {
                m_SplatVersion++;
                return;
            }
            if (string.IsNullOrEmpty(textureName))
                throw new ArgumentNullException("textureName");
            if (textureName == AlphamapTextureName)
            {
                m_SplatVersion++;
                if (!m_DirtyAlphamap.Has) return;
                var region = m_DirtyAlphamap.Exact();
                m_DirtyAlphamap.Clear();
                TerrainCallbacks.InvokeTextureChangedCallback(this, AlphamapTextureName, region, true);
                return;
            }
            if (textureName == HolesTextureName)
            {
                if (m_PendingHolesReadback && m_HolesTexture != null)
                {
                    m_PendingHolesReadback = false;
                    var syncRect = m_DirtyHoles.Has ? m_DirtyHoles.Exact() : new RectInt(0, 0, holesResolution, holesResolution);
                    SyncHolesFromRenderTexture(m_HolesTexture, syncRect, syncRect.min);
                }
                HeightsChanged();
                if (!m_DirtyHoles.Has) return;
                var region = m_DirtyHoles.HolesPatchAligned(holesResolution);
                m_DirtyHoles.Clear();
                TerrainCallbacks.InvokeTextureChangedCallback(this, HolesTextureName, region, true);
                return;
            }
            throw new ArgumentException($"Unrecognized terrain texture name: \"{textureName}\"");
        }

        public void DirtyTextureRegion(string textureName, RectInt region, bool allowDelayedCPUSync)
        {
            if (!Compat.TerrainCallbacksMeasured)
            {
                if (textureName == HolesTextureName && m_HolesTexture != null)
                {
                    var clamped = ClampRegion(region, holesResolution);
                    if (clamped.width > 0 && clamped.height > 0)
                        SyncHolesFromRenderTexture(m_HolesTexture, clamped, clamped.min);
                }
                m_SplatVersion++;
                return;
            }
            if (string.IsNullOrEmpty(textureName))
                throw new ArgumentNullException("textureName");
            int resolution;
            if (textureName == AlphamapTextureName)
                resolution = m_AlphamapResolution;
            else if (textureName == HolesTextureName)
                resolution = holesResolution;
            else
                throw new ArgumentException($"Unrecognized terrain texture name: \"{textureName}\"");
            ValidateRegion(region, resolution);
            if (textureName == HolesTextureName)
            {
                m_DirtyHoles.Add(region, holesResolution);
                if (m_HolesTexture != null)
                {
                    if (allowDelayedCPUSync)
                        m_PendingHolesReadback = true;
                    else
                    {
                        var syncRect = m_PendingHolesReadback ? m_DirtyHoles.Exact() : region;
                        m_PendingHolesReadback = false;
                        SyncHolesFromRenderTexture(m_HolesTexture, syncRect, syncRect.min);
                    }
                }
                if (!allowDelayedCPUSync)
                    SyncTexture(textureName);
                else
                {
                    HeightsChanged(false);
                    TerrainCallbacks.InvokeTextureChangedCallback(this, HolesTextureName, region, false);
                }
                return;
            }
            m_DirtyAlphamap.Add(region, m_AlphamapResolution);
            if (!allowDelayedCPUSync)
                SyncTexture(textureName);
            else
            {
                m_SplatVersion++;
                TerrainCallbacks.InvokeTextureChangedCallback(this, AlphamapTextureName, region, false);
            }
        }

        public void CopyActiveRenderTextureToTexture(string textureName, int textureIndex, RectInt sourceRect, Vector2Int dest, bool allowDelayedCPUSync)
        {
            ThrowIfDestroyed();
            if (string.IsNullOrEmpty(textureName))
                throw new ArgumentNullException("textureName");
            var active = RenderTexture.active;
            if (active == null)
            {
                Debug.LogError("CopyActiveRenderTextureToTexture requires an active RenderTexture.");
                return;
            }
            ValidateSourceRect(sourceRect, active.width, active.height);
            if (textureName == HolesTextureName)
            {
                if (textureIndex != 0)
                    throw new ArgumentOutOfRangeException(nameof(textureIndex));
                var destRegion = new RectInt(dest.x, dest.y, sourceRect.width, sourceRect.height);
                ValidateRegion(destRegion, holesResolution);
                bool holesFormatMismatch = m_HolesTexture != null && !ReferenceEquals(active, m_HolesTexture) && active.graphicsFormat != m_HolesTexture.graphicsFormat;
                if (m_HolesTexture != null && !ReferenceEquals(active, m_HolesTexture) && !holesFormatMismatch)
                    Graphics.CopyTexture(active, 0, 0, sourceRect.x, sourceRect.y, sourceRect.width, sourceRect.height, m_HolesTexture, 0, 0, dest.x, dest.y);
                SyncHolesFromRenderTexture(active, sourceRect, dest);
                if (holesFormatMismatch)
                    InvalidateHolesTexture();
                if (Compat.TerrainCallbacksMeasured)
                {
                    m_DirtyHoles.Add(destRegion, holesResolution);
                    if (!allowDelayedCPUSync)
                        SyncTexture(HolesTextureName);
                    else
                    {
                        HeightsChanged(false);
                        TerrainCallbacks.InvokeTextureChangedCallback(this, HolesTextureName, destRegion, false);
                    }
                }
                else
                {
                    HeightsChanged();
                }
                return;
            }
            if (textureName == AlphamapTextureName)
            {
                EnsureAlphaTextures();
                if (textureIndex < 0 || textureIndex >= m_AlphaTextures.Length)
                    throw new ArgumentOutOfRangeException(nameof(textureIndex));
                var destRegion = new RectInt(dest.x, dest.y, sourceRect.width, sourceRect.height);
                ValidateRegion(destRegion, m_AlphamapResolution);
                SyncAlphamapFromRenderTexture(textureIndex, active, sourceRect, dest);
                if (Compat.TerrainCallbacksMeasured)
                {
                    m_DirtyAlphamap.Add(destRegion, m_AlphamapResolution);
                    if (!allowDelayedCPUSync)
                        SyncTexture(AlphamapTextureName);
                    else
                    {
                        m_SplatVersion++;
                        TerrainCallbacks.InvokeTextureChangedCallback(this, AlphamapTextureName, destRegion, false);
                    }
                }
                else
                {
                    m_SplatVersion++;
                }
                return;
            }
            throw new ArgumentException($"Unrecognized terrain texture name: \"{textureName}\"");
        }

        // ------------------------------------------------------------ trees and details

        public TreeInstance[] treeInstances
        {
            get => (TreeInstance[])m_TreeInstances.Clone();
            set
            {
                m_TreeInstances = value != null ? (TreeInstance[])value.Clone() : new TreeInstance[0];
                TreesChanged();
            }
        }

        public int treeInstanceCount => m_TreeInstances.Length;

        public TreeInstance GetTreeInstance(int index)
        {
            if (index < 0 || index >= m_TreeInstances.Length) throw new ArgumentOutOfRangeException(nameof(index));
            return m_TreeInstances[index];
        }

        public void SetTreeInstance(int index, TreeInstance instance)
        {
            if (index < 0 || index >= m_TreeInstances.Length) throw new ArgumentOutOfRangeException(nameof(index));
            m_TreeInstances[index] = instance;
            TreesChanged();
        }

        public void SetTreeInstances(TreeInstance[] instances, bool snapToHeightmap)
        {
            var copy = instances != null ? (TreeInstance[])instances.Clone() : new TreeInstance[0];
            if (snapToHeightmap)
                for (int i = 0; i < copy.Length; i++)
                    copy[i].position.y = GetInterpolatedHeight(copy[i].position.x, copy[i].position.z) / Mathf.Max(m_Scale.y, 1e-6f);
            m_TreeInstances = copy;
            TreesChanged();
        }

        internal void AddTree(ref TreeInstance tree)
        {
            Array.Resize(ref m_TreeInstances, m_TreeInstances.Length + 1);
            m_TreeInstances[^1] = tree;
            TreesChanged();
        }

        internal int RemoveTrees(Vector2 position, float radius, int prototypeIndex)
        {
            var kept = new List<TreeInstance>();
            int removed = 0;
            foreach (var t in m_TreeInstances)
            {
                var d = new Vector2(t.position.x - position.x, t.position.z - position.y);
                if (d.sqrMagnitude <= radius * radius && (prototypeIndex < 0 || t.prototypeIndex == prototypeIndex)) removed++;
                else kept.Add(t);
            }
            m_TreeInstances = kept.ToArray();
            TreesChanged();
            return removed;
        }

        public TreePrototype[] treePrototypes
        {
            get => (TreePrototype[])m_TreePrototypes.Clone();
            set
            {
                m_TreePrototypes = value != null ? (TreePrototype[])value.Clone() : new TreePrototype[0];
                RefreshTreePrototypes();
            }
        }

        /// <summary>A tree prototype's prefab is drawn only when it is an asset: setting prototypes
        /// with one that is a scene or run-time object is an error and its trees are not drawn
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/treebillboards `wide`). The same
        /// check on RefreshPrototypes, the prototype kept in the list and nothing said for a
        /// missing prefab are Unbound's choices (unmeasured).</summary>
        internal static bool IsPersistentPrefab(GameObject prefab) => prefab != null && (prefab.IsPersistentAsset || prefab.m_IsPrefabAsset);

        internal struct TreePrototypeBoundsSnapshot
        {
            internal bool Renderable;
            internal Vector3 Extent;
        }

        internal TreePrototypeBoundsSnapshot[] m_TreePrototypeBoundsCache;

        void RefreshTreePrototypes()
        {
            foreach (var prototype in m_TreePrototypes)
                if (prototype?.m_Prefab is GameObject prefab && !IsPersistentPrefab(prefab))
                    Debug.LogError($"Tree '{prefab.name}' couldn't be selected because it is not persistent.", this);
            m_TreePrototypeBoundsCache = EditorHooks.Current.SnapshotTerrainPrototypeBounds(m_TreePrototypes);
            TreesChanged();
        }

        internal bool TryGetTreePrototypeBounds(int prototypeIndex, out Vector3 extent)
        {
            if (prototypeIndex < 0 || prototypeIndex >= m_TreePrototypes.Length)
            {
                extent = new Vector3(float.NaN, float.NaN, float.NaN);
                return false;
            }
            if (m_TreePrototypeBoundsCache == null || m_TreePrototypeBoundsCache.Length != m_TreePrototypes.Length)
                m_TreePrototypeBoundsCache = EditorHooks.Current.SnapshotTerrainPrototypeBounds(m_TreePrototypes);
            var entry = m_TreePrototypeBoundsCache[prototypeIndex];
            extent = entry.Extent;
            return entry.Renderable;
        }

        internal void RemoveTreePrototype(int index)
        {
            var list = new List<TreePrototype>(m_TreePrototypes);
            list.RemoveAt(index);
            m_TreePrototypes = list.ToArray();
            if (m_TreePrototypeBoundsCache != null && index >= 0 && index < m_TreePrototypeBoundsCache.Length)
            {
                var cache = new List<TreePrototypeBoundsSnapshot>(m_TreePrototypeBoundsCache);
                cache.RemoveAt(index);
                m_TreePrototypeBoundsCache = cache.ToArray();
            }
            else
            {
                m_TreePrototypeBoundsCache = null;
            }
            TreesChanged();
        }

        public void RefreshPrototypes() => RefreshTreePrototypes();

        public DetailPrototype[] detailPrototypes
        {
            get => (DetailPrototype[])m_DetailPrototypes.Clone();
            set
            {
                m_DetailPrototypes = value != null ? (DetailPrototype[])value.Clone() : new DetailPrototype[0];
                if (m_DetailLayers.Length > m_DetailPrototypes.Length) Array.Resize(ref m_DetailLayers, m_DetailPrototypes.Length);
                TruncatePatchLayers(m_DetailPrototypes.Length);
                m_DetailsVersion++;
                if (Compat.EditorTerrainToolsStaticMeasured) EditorHooks.Current.MarkObjectDirty(this);
            }
        }

        public void RemoveDetailPrototype(int index)
        {
            var list = new List<DetailPrototype>(m_DetailPrototypes);
            list.RemoveAt(index);
            m_DetailPrototypes = list.ToArray();
            if (index < m_DetailLayers.Length)
            {
                var layers = new List<byte[]>(m_DetailLayers);
                layers.RemoveAt(index);
                m_DetailLayers = layers.ToArray();
            }
            RemovePatchLayer(index);
            m_DetailsVersion++;
            if (Compat.EditorTerrainToolsStaticMeasured) EditorHooks.Current.MarkObjectDirty(this);
        }

        public int detailWidth => m_DetailResolution;
        public int detailHeight => m_DetailResolution;
        public int detailResolution => m_DetailResolution;
        public int detailResolutionPerPatch => m_DetailResolutionPerPatch;
        public int detailPatchCount => m_DetailResolutionPerPatch > 0 ? (m_DetailResolution + m_DetailResolutionPerPatch - 1) / m_DetailResolutionPerPatch : 0;

        /// <summary>Keeps whole patches: the resolution becomes the patch count (the resolution
        /// over the clamped samples per patch, rounded down) times the samples per patch.</summary>
        public void SetDetailResolution(int detailResolution, int resolutionPerPatch)
        {
            if (detailResolution < 0)
            {
                Debug.LogWarning("detailResolution must not be negative.");
                detailResolution = 0;
            }
            if (resolutionPerPatch < k_MinimumDetailResolutionPerPatch || resolutionPerPatch > k_MaximumDetailResolutionPerPatch)
            {
                Debug.LogWarning("resolutionPerPatch is clamped to the range of [" + k_MinimumDetailResolutionPerPatch + ", " + k_MaximumDetailResolutionPerPatch + "].");
                resolutionPerPatch = Math.Min(k_MaximumDetailResolutionPerPatch, Math.Max(resolutionPerPatch, k_MinimumDetailResolutionPerPatch));
            }
            int patchCount = detailResolution / resolutionPerPatch;
            if (patchCount > k_MaximumDetailPatchCount)
            {
                Debug.LogWarning("Patch count (detailResolution / resolutionPerPatch) is clamped to the range of [0, " + k_MaximumDetailPatchCount + "].");
                patchCount = k_MaximumDetailPatchCount;
            }
            m_DetailResolution = patchCount * resolutionPerPatch;
            m_DetailResolutionPerPatch = resolutionPerPatch;
            // A new resolution starts the layers empty.
            m_DetailLayers = new byte[m_DetailPrototypes.Length][];
            ResetPatchLayers();
            m_DetailsVersion++;
            if (Compat.EditorTerrainToolsStaticMeasured) EditorHooks.Current.MarkObjectDirty(this);
        }

        public float wavingGrassStrength { get => m_WavingGrassStrength; set => m_WavingGrassStrength = value; }
        public float wavingGrassAmount { get => m_WavingGrassAmount; set => m_WavingGrassAmount = value; }
        public float wavingGrassSpeed { get => m_WavingGrassSpeed; set => m_WavingGrassSpeed = value; }
        public Color wavingGrassTint { get => m_WavingGrassTint; set => m_WavingGrassTint = value; }

        internal Terrain[] users
        {
            get
            {
                var list = new List<Terrain>();
                foreach (var u in m_Users) if (u is Terrain t) list.Add(t);
                return list.ToArray();
            }
        }

        /// <summary>A serialized ColorRGBA: packed (`rgba`, red in the low byte) or by channel.</summary>
        static Color32 ColorRGBA(YNode node)
        {
            if (node == null) return new Color32(255, 255, 255, 255);
            if (node.Get("rgba") is YNode packed)
            {
                uint v = (uint)packed.AsLong();
                return new Color32((byte)v, (byte)(v >> 8), (byte)(v >> 16), (byte)(v >> 24));
            }
            return (Color32)new Color(node.Float("r", 1f), node.Float("g", 1f), node.Float("b", 1f), node.Float("a", 1f));
        }

        static readonly HashSet<string> s_Reported = new HashSet<string>();

        static void ReportUnsupported(string what)
        {
            if (s_Reported.Add(what))
                Debug.LogWarning($"Unbound: TerrainData.{what} is not supported yet.");
        }

        internal static void ResetReportedUnsupported() => s_Reported.Clear();

        // ------------------------------------------------------------ the asset

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            var heightmap = body.Get("m_Heightmap");
            if (heightmap != null)
            {
                m_Resolution = Math.Max(2, heightmap.Int("m_Resolution", 33));
                var scale = heightmap.Get("m_Scale");
                if (scale != null) m_Scale = heightmap.Vector3("m_Scale");
                m_Heights = new ushort[m_Resolution * m_Resolution];
                int i = 0;
                foreach (var h in heightmap.Get("m_Heights")?.Seq() ?? Array.Empty<YNode>())
                {
                    if (i >= m_Heights.Length) break;
                    m_Heights[i++] = (ushort)Math.Clamp(h.AsInt(), 0, MaxHeight);
                }
                int n = m_Resolution - 1;
                int cellCount = n * n;
                m_HolesBits = null;
                m_HoleCount = 0;
                var holes = heightmap.Str("m_Holes");
                if (holes.Length >= 2)
                {
                    int pairCount = Math.Min(holes.Length / 2, cellCount);
                    for (int k = 0; k < pairCount; k++)
                    {
                        int hi = HexDigit(holes[k * 2]);
                        int lo = HexDigit(holes[k * 2 + 1]);
                        if (hi < 0 || lo < 0)
                            throw new FormatException("The input is not a valid Hex string as it contains a non-hex character.");
                        if ((hi | lo) == 0) SetSolidCell(k, false);
                    }
                }
                m_EnableHolesTextureCompression = heightmap.Bool("m_EnableHolesTextureCompression", true);
                InvalidateHeightmapTexture();
                InvalidateHolesTexture();
            }
            var splat = body.Get("m_SplatDatabase");
            if (splat != null)
            {
                var layers = new List<TerrainLayer>();
                foreach (var r in splat.Get("m_TerrainLayers")?.Seq() ?? Array.Empty<YNode>())
                {
                    var reference = r.AsRef();
                    layers.Add(reference.IsNull ? null : resolver.Resolve(reference, typeof(TerrainLayer)) as TerrainLayer);
                }
                m_Layers = layers.ToArray();
                var textures = new List<Texture2D>();
                foreach (var r in splat.Get("m_AlphaTextures")?.Seq() ?? Array.Empty<YNode>())
                {
                    var reference = r.AsRef();
                    textures.Add(reference.IsNull ? null : resolver.Resolve(reference, typeof(Texture2D)) as Texture2D);
                }
                m_AlphaTextures = textures.ToArray();
                m_AlphamapResolution = splat.Int("m_AlphamapResolution", 512);
                m_BaseMapResolution = splat.Int("m_BaseMapResolution", 1024);
            }
            var detail = body.Get("m_DetailDatabase");
            if (detail != null)
            {
                var trees = new List<TreeInstance>();
                foreach (var t in detail.Get("m_TreeInstances")?.Seq() ?? Array.Empty<YNode>())
                {
                    trees.Add(new TreeInstance
                    {
                        position = t.Vector3("position"),
                        widthScale = t.Float("widthScale", 1f),
                        heightScale = t.Float("heightScale", 1f),
                        rotation = t.Float("rotation"),
                        color = ColorRGBA(t.Get("color")),
                        lightmapColor = ColorRGBA(t.Get("lightmapColor")),
                        prototypeIndex = t.Int("index"),
                    });
                }
                m_TreeInstances = trees.ToArray();
                var prototypes = new List<TreePrototype>();
                foreach (var p in detail.Get("m_TreePrototypes")?.Seq() ?? Array.Empty<YNode>())
                {
                    var prefab = p.Ref("prefab");
                    prototypes.Add(new TreePrototype
                    {
                        prefab = prefab.IsNull ? null : resolver.Resolve(prefab, typeof(GameObject)) as GameObject,
                        bendFactor = p.Float("bendFactor"),
                        navMeshLod = p.Int("navMeshLod"),
                    });
                }
                m_TreePrototypes = prototypes.ToArray();
                m_WavingGrassStrength = detail.Float("m_WavingGrassStrength", 0.5f);
                m_WavingGrassAmount = detail.Float("m_WavingGrassAmount", 0.5f);
                m_WavingGrassSpeed = detail.Float("m_WavingGrassSpeed", 0.5f);
                m_WavingGrassTint = detail.Color("WavingGrassTint", m_WavingGrassTint);
                ReadDetails(detail, resolver);
            }
            m_HeightsVersion++;
            m_LodVersion++;
            m_SplatVersion++;
            m_TreesVersion++;
        }

        static int HexDigit(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }
    }

    /// <summary>A tree a terrain places: its prefab and how it bends in the wind.</summary>
    public sealed partial class TreePrototype
    {
        internal GameObject m_Prefab;
        internal float m_BendFactor;
        internal int m_NavMeshLod;

        public TreePrototype() { }

        public TreePrototype(TreePrototype other)
        {
            m_Prefab = other.m_Prefab;
            m_BendFactor = other.m_BendFactor;
            m_NavMeshLod = other.m_NavMeshLod;
        }

        public GameObject prefab { get => m_Prefab; set => m_Prefab = value; }
        public float bendFactor { get => m_BendFactor; set => m_BendFactor = value; }
        public int navMeshLod { get => m_NavMeshLod; set => m_NavMeshLod = value; }

        public override bool Equals(object obj) =>
            obj is TreePrototype o && o.m_Prefab == m_Prefab && o.m_BendFactor == m_BendFactor && o.m_NavMeshLod == m_NavMeshLod;

        public override int GetHashCode() => HashCode.Combine(m_Prefab, m_BendFactor, m_NavMeshLod);

        internal bool Validate(out string errorMessage) => ValidateTreePrototype(this, out errorMessage);

        internal static bool ValidateTreePrototype(TreePrototype prototype, out string errorMessage)
        {
            errorMessage = prototype?.m_Prefab == null ? "Tree prefab is null" : "";
            return prototype?.m_Prefab != null;
        }
    }
}
