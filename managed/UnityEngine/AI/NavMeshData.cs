using System;
using System.Collections.Generic;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Unbound.Runtime;

namespace UnityEngine.AI
{
    /// <summary>
    /// A built NavMesh: Detour tiles in the data's own space, the settings it was built with and
    /// the bounds of its sources. The Editor's baked assets hold Unity's tile format (read by
    /// <see cref="UnityNavMeshTiles"/>); runtime builds make tiles with Recast.
    /// </summary>
    [ClassId(238)]
    public sealed partial class NavMeshData : Object
    {
        internal readonly List<DtMeshData> m_Tiles = new List<DtMeshData>();
        internal NavMeshBuildSettings m_Settings = NavMeshBuildSettings.Default;
        internal Bounds m_SourceBounds;
        internal Vector3 m_Position;
        internal Quaternion m_Rotation = Quaternion.identity;
        /// <summary>The off-mesh links the Editor's bake generated (drop-downs, jumps across), in the
        /// data's own space: they come and go with each instance of the data.</summary>
        internal readonly List<BakedLink> m_Links = new List<BakedLink>();
        /// <summary>The baked height meshes (Build Height Mesh), in the data's own space: points on the
        /// NavMesh take their height from them (NavWorld.AdjustHeight).</summary>
        internal readonly List<NavMeshHeightMesh> m_HeightMeshes = new List<NavMeshHeightMesh>();
        /// <summary>The baked terrain heightmaps in the height mesh (m_Heightmaps).</summary>
        internal readonly List<NavMeshHeightmap> m_Heightmaps = new List<NavMeshHeightmap>();
        /// <summary>Bumped when the tiles change (instances of the data rebuild their world).</summary>
        internal int m_Version;

        public NavMeshData() : this(0) { }

        public NavMeshData(int agentTypeID)
        {
            m_Settings = NavMesh.GetSettingsByID(agentTypeID);
            m_Settings.agentTypeID = agentTypeID;
        }

        public Bounds sourceBounds => m_SourceBounds;

        public Vector3 position
        {
            get => m_Position;
            set => m_Position = value;
        }

        public Quaternion rotation
        {
            get => m_Rotation;
            set => m_Rotation = value;
        }

        internal bool hasHeightMeshData => m_HeightMeshes.Count > 0 || m_Heightmaps.Count > 0;

        internal NavMeshBuildSettings buildSettings => m_Settings;

        internal void ReadSerialized(YNode body, IReferenceResolver resolver)
        {
            m_Settings = NavMeshBuildSettings.Read(body.Get("m_NavMeshBuildSettings"));
            m_Settings.agentTypeID = body.Int("m_AgentTypeID", m_Settings.agentTypeID);
            var bounds = body.Get("m_SourceBounds");
            if (bounds != null) m_SourceBounds = new Bounds(bounds.Vector3("m_Center"), bounds.Vector3("m_Extent") * 2f);
            m_Position = body.Vector3("m_Position");
            m_Rotation = body.Quaternion("m_Rotation");
            m_Tiles.Clear();
            foreach (var tile in body.Get("m_NavMeshTiles")?.Seq() ?? Array.Empty<YNode>())
            {
                var hex = tile.Str("m_MeshData");
                if (string.IsNullOrEmpty(hex)) continue;
                try
                {
                    m_Tiles.Add(UnityNavMeshTiles.Read(Convert.FromHexString(hex), m_Settings));
                }
                catch (Exception e)
                {
                    Debug.LogError($"Unbound: NavMeshData '{m_Name}': a tile could not be read ({e.Message}); it is left out.");
                }
            }
            m_Links.Clear();
            bool warned = false;
            foreach (var link in body.Get("m_OffMeshLinks")?.Seq() ?? Array.Empty<YNode>())
            {
                // 0: one way, from start to end (measured on the bake's drop-down links:
                // tests/projects/navbaked `paths`). The bake writes 0 for its jump-across links
                // too, one from each side of a gap (navbaked's Jump scene; `jump` crosses it both
                // ways). Other values are not written by the bake: read as both ways, unmeasured.
                int direction = link.Int("m_LinkDirection", 0);
                if (direction != 0 && !warned)
                {
                    warned = true;
                    Debug.LogWarning($"Unbound: NavMeshData '{m_Name}' has a generated link with direction {direction}, which the bake does not write; it is taken as going both ways (unmeasured).");
                }
                m_Links.Add(new BakedLink
                {
                    Start = link.Vector3("m_Start"),
                    End = link.Vector3("m_End"),
                    Type = (OffMeshLinkType)link.Int("m_LinkType", 0),
                    Area = link.Int("m_Area", 0),
                    Bidirectional = direction != 0,
                });
            }
            m_HeightMeshes.Clear();
            foreach (var mesh in body.Get("m_HeightMeshes")?.Seq() ?? Array.Empty<YNode>())
            {
                if (NavMeshHeightMesh.Read(mesh) is NavMeshHeightMesh height) m_HeightMeshes.Add(height);
                else Debug.LogWarning($"Unbound: NavMeshData '{m_Name}' has a height mesh whose triangles could not be read; it is left out.");
            }
            m_Heightmaps.Clear();
            foreach (var hm in body.Get("m_Heightmaps")?.Seq() ?? Array.Empty<YNode>())
            {
                var td = resolver.Resolve(hm.Ref("terrainData"), typeof(TerrainData)) as TerrainData;
                if (td == null) continue;
                var m = hm.Get("surfaceToTerrain");
                var surfaceToTerrain = m != null ? ReadMatrix4x4(m) : Matrix4x4.identity;
                m_Heightmaps.Add(new NavMeshHeightmap
                {
                    SurfaceToTerrain = surfaceToTerrain,
                    TerrainToSurface = surfaceToTerrain.inverse,
                    TerrainData = td,
                    IsRotated = hm.Bool("isRotated"),
                });
            }
            m_Version++;
        }

        static Matrix4x4 ReadMatrix4x4(YNode m)
        {
            var r = Matrix4x4.identity;
            r.m00 = m.Float("e00", 1f); r.m01 = m.Float("e01"); r.m02 = m.Float("e02"); r.m03 = m.Float("e03");
            r.m10 = m.Float("e10"); r.m11 = m.Float("e11", 1f); r.m12 = m.Float("e12"); r.m13 = m.Float("e13");
            r.m20 = m.Float("e20"); r.m21 = m.Float("e21"); r.m22 = m.Float("e22", 1f); r.m23 = m.Float("e23");
            r.m30 = m.Float("e30"); r.m31 = m.Float("e31"); r.m32 = m.Float("e32"); r.m33 = m.Float("e33", 1f);
            return r;
        }
    }
}

namespace Unbound.Runtime
{
    using UnityEngine;
    using UnityEngine.AI;

    /// <summary>One of Unity's AutoOffMeshLinkData: a link the bake generated.</summary>
    internal struct BakedLink
    {
        internal Vector3 Start, End;
        internal OffMeshLinkType Type;
        internal int Area;
        internal bool Bidirectional;
    }

    /// <summary>A terrain heightmap entry baked into a NavMeshData's height mesh.</summary>
    internal struct NavMeshHeightmap
    {
        internal Matrix4x4 SurfaceToTerrain;
        internal Matrix4x4 TerrainToSurface;
        internal TerrainData TerrainData;
        internal bool IsRotated;

        /// <summary>Samples terrain elevation at data-local (x, z) below <paramref name="top"/>,
        /// raising <paramref name="best"/> if higher.</summary>
        internal void Highest(float x, float z, float top, ref float best)
        {
            var td = TerrainData;
            if (td == null || td.heightmapResolution < 2) return;
            var size = td.size;
            if (size.x <= 0f || size.z <= 0f) return;
            var tp = SurfaceToTerrain.MultiplyPoint3x4(new Vector3(x, top, z));
            if (tp.x < 0f || tp.x > size.x || tp.z < 0f || tp.z > size.z) return;
            float u = tp.x / size.x;
            float v = tp.z / size.z;
            if (td.HasHoles)
            {
                int holesRes = td.holesResolution;
                int hx = Mathf.Clamp((int)(u * holesRes), 0, holesRes - 1);
                int hz = Mathf.Clamp((int)(v * holesRes), 0, holesRes - 1);
                if (!td.Solid(hx, hz)) return;
            }
            float terrainY = td.GetInterpolatedHeight(u, v);
            float dataY;
            if (IsRotated || SurfaceToTerrain.m10 != 0f || SurfaceToTerrain.m12 != 0f || SurfaceToTerrain.m11 != 1f)
            {
                var inv = TerrainToSurface.m33 != 0f ? TerrainToSurface : SurfaceToTerrain.inverse;
                dataY = inv.MultiplyPoint3x4(new Vector3(tp.x, terrainY, tp.z)).y;
            }
            else
            {
                dataY = terrainY - SurfaceToTerrain.m13;
            }
            if (dataY <= top && dataY > best) best = dataY;
        }
    }

    /// <summary>
    /// Unity's NavMesh tile format (version 16, as the 6000.0 Editor bakes it), read into Detour
    /// tile data: a header of counts and bounds (no link or off-mesh counts), vertices, polygons
    /// of 32 bytes (6 vertex and 6 neighbour indices, flags, vertex count, area), detail meshes
    /// (bases and 16-bit counts), detail vertices, detail triangles of four 16-bit values, and a
    /// bounding-volume tree (rebuilt by Detour's linear search here: it is left out).
    /// </summary>
    internal static class UnityNavMeshTiles
    {
        const int Magic = 'D' << 24 | 'N' << 16 | 'A' << 8 | 'V';
        const int Version = 16;
        const int PolySize = 32;

        internal static DtMeshData Read(byte[] b, NavMeshBuildSettings settings)
        {
            int o = 0;
            int I() { int v = BitConverter.ToInt32(b, o); o += 4; return v; }
            float F() { float v = BitConverter.ToSingle(b, o); o += 4; return v; }
            ushort U() { ushort v = BitConverter.ToUInt16(b, o); o += 2; return v; }
            if (I() != Magic) throw new FormatException("not a NavMesh tile");
            int version = I();
            if (version != Version) throw new FormatException($"tile format version {version} (only {Version} is known)");
            var header = new DtMeshHeader
            {
                magic = DtDetour.DT_NAVMESH_MAGIC,
                version = DtDetour.DT_NAVMESH_VERSION,
                x = I(),
                y = I(),
                layer = I(),
                polyCount = I(),
                vertCount = I(),
                detailMeshCount = I(),
                detailVertCount = I(),
                detailTriCount = I(),
                bvNodeCount = I(),
            };
            header.bmin = new RcVec3f(F(), F(), F());
            header.bmax = new RcVec3f(F(), F(), F());
            header.bvQuantFactor = F();
            header.walkableHeight = settings.agentHeight;
            header.walkableRadius = settings.agentRadius;
            header.walkableClimb = settings.agentClimb;
            var data = new DtMeshData { header = header };
            data.verts = new float[header.vertCount * 3];
            for (int i = 0; i < data.verts.Length; i++) data.verts[i] = F();
            data.polys = new DtPoly[header.polyCount];
            int edges = 0;
            for (int i = 0; i < header.polyCount; i++)
            {
                int start = o;
                var poly = new DtPoly(i, DtDetour.DT_VERTS_PER_POLYGON);
                for (int k = 0; k < 6; k++) poly.verts[k] = U();
                for (int k = 0; k < 6; k++) poly.neis[k] = U();
                poly.flags = BitConverter.ToInt32(b, start + 24);
                poly.vertCount = b[start + 28];
                poly.areaAndtype = b[start + 29];
                edges += poly.vertCount;
                data.polys[i] = poly;
                o = start + PolySize;
            }
            header.maxLinkCount = edges * 4 + 16;
            data.detailMeshes = new DtPolyDetail[header.detailMeshCount];
            for (int i = 0; i < header.detailMeshCount; i++)
            {
                int vertBase = I(), triBase = I();
                int vertCount = U(), triCount = U();
                data.detailMeshes[i] = new DtPolyDetail(vertBase, triBase, (byte)vertCount, (byte)triCount);
            }
            data.detailVerts = new float[header.detailVertCount * 3];
            for (int i = 0; i < data.detailVerts.Length; i++) data.detailVerts[i] = F();
            data.detailTris = new int[header.detailTriCount * 4];
            for (int i = 0; i < data.detailTris.Length; i++) data.detailTris[i] = U();
            // The bounding volume tree (Detour's nodes: quantized bounds, then the polygon index or a
            // negative escape): queries walk it, so polygons found together come in Unity's order.
            data.bvTree = null;
            if (header.bvNodeCount > 0 && o + header.bvNodeCount * 16 <= b.Length)
            {
                var nodes = new DtBVNode[header.bvNodeCount];
                bool valid = true;
                for (int i = 0; i < nodes.Length; i++)
                {
                    var node = new DtBVNode();
                    node.bmin = new RcVec3i(U(), U(), U());
                    node.bmax = new RcVec3i(U(), U(), U());
                    node.i = I();
                    if (node.i >= header.polyCount || node.i < -nodes.Length) valid = false;
                    nodes[i] = node;
                }
                if (valid) data.bvTree = nodes;
            }
            if (data.bvTree == null) header.bvNodeCount = 0;
            data.offMeshCons = Array.Empty<DtOffMeshConnection>();
            header.offMeshConCount = 0;
            header.offMeshBase = header.polyCount;
            return data;
        }
    }
}
