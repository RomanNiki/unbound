using System;
using System.Collections.Generic;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using UnityEngine;
using UnityEngine.AI;
using Object = UnityEngine.Object;

namespace Unbound.Runtime
{
    /// <summary>
    /// The NavMesh world: the NavMeshData instances and links added to it, and per agent type a
    /// Detour mesh holding their tiles (in world space) with a query object. The meshes are rebuilt
    /// whenever data or links come and go; polygon references are only valid until then. Link
    /// activation can change query access in place. A carving
    /// change replaces only the tiles it reaches (their polygon references change, the others' stay).
    /// </summary>
    internal static class NavWorld
    {
        internal sealed class DataInstance
        {
            internal int Id;
            internal NavMeshData Data;
            internal Vector3 Position;
            internal Quaternion Rotation;
            internal int Owner;
            /// <summary>When the data was added or its tiles last changed (from the id counter):
            /// a waiting link start binds only to data stamped since it began waiting.</summary>
            internal int Stamp;
        }

        internal sealed class LinkInstance
        {
            internal int Id;
            internal NavMeshLinkData Link;
            internal Vector3 Position;
            internal Quaternion Rotation;
            internal int Owner;
            /// <summary>The data instance whose bake generated the link (0: added by itself).</summary>
            internal int Data;
            internal OffMeshLinkType Type;
            internal bool Active = true;
            internal Vector3 Start => Position + Rotation * Link.startPosition;
            internal Vector3 End => Position + Rotation * Link.endPosition;
        }

        internal sealed class Surface
        {
            internal int AgentTypeID;
            internal NavMeshBuildSettings Settings;
            internal DtNavMesh Mesh;
            internal DtNavMeshQuery Query;
            internal readonly Stack<DtNavMeshQuery> QueryPool = new Stack<DtNavMeshQuery>();

            internal DtNavMeshQuery RentQuery()
            {
                while (QueryPool.Count > 0)
                {
                    var q = QueryPool.Pop();
                    if (ReferenceEquals(q.GetAttachedNavMesh(), Mesh))
                        return q;
                }
                return new DtNavMeshQuery(Mesh);
            }

            internal void ReturnQuery(DtNavMeshQuery q)
            {
                if (q == null || !ReferenceEquals(q.GetAttachedNavMesh(), Mesh)) return;
                // Clear cached nodes so a subsequent InitSlicedFindPath(startRef == endRef), which
                // returns before m_nodePool.Clear(), never observes stale nodes from an earlier query.
                q.GetNodePool().Clear();
                if (QueryPool.Count < 16)
                    QueryPool.Push(q);
            }
            /// <summary>Off-mesh connection polygons by link id.</summary>
            internal readonly Dictionary<long, int> LinkOfPoly = new Dictionary<long, int>();
            /// <summary>The data instance each tile came from, by tile index.</summary>
            internal readonly Dictionary<int, DataInstance> DataOfTile = new Dictionary<int, DataInstance>();
            /// <summary>Every tile in the mesh: where it came from and where it lies.</summary>
            internal readonly List<PlacedTile> Tiles = new List<PlacedTile>();
            /// <summary>Old tile references and ground polygon counts for the last recuts with
            /// a removed footprint in bounds and no newly cut ground.</summary>
            internal readonly Dictionary<long, int> RemovedCarvingTiles = new();
        }

        /// <summary>A data instance's tile as placed in a surface's mesh.</summary>
        internal sealed class PlacedTile
        {
            internal DataInstance Instance;
            /// <summary>Its index in the data's tiles.</summary>
            internal int Index;
            /// <summary>Its reference in the mesh (a new one when it is cut again).</summary>
            internal long Ref;
            /// <summary>The surface (in its mesh) of the data instance it came from.</summary>
            internal DtSurface Surface;
            internal float MinX, MaxX, MinZ, MaxZ;
        }

        static readonly List<DataInstance> s_Data = new List<DataInstance>();
        static readonly List<LinkInstance> s_Links = new List<LinkInstance>();
        static readonly Dictionary<int, Vector3> s_LinkUp = new Dictionary<int, Vector3>();
        static readonly Dictionary<int, Surface> s_Surfaces = new Dictionary<int, Surface>();
        static int s_NextId = 1;
        static bool s_Dirty;
        /// <summary>Bumped on every rebuild (agents re-find their polygons).</summary>
        internal static int Version;
        /// <summary>Bumped when tiles are cut again in place (carving): the polygons of those tiles
        /// are new, every other polygon reference stays valid.</summary>
        internal static int TileVersion;
        /// <summary>Changes on every change of the meshes (a rebuild or tiles cut again).</summary>
        internal static int Changes => Version + TileVersion;
        /// <summary>World changes that make each agent's path stale. The measured 6000.0 family
        /// uses this version for link changes and tracks area changes per route.</summary>
        internal static int PathStaleVersion;

        internal static void MarkPathsStale() => PathStaleVersion++;

        /// <summary>The current NavMesh or link's up axis, cached when the world changes.</summary>
        internal static Vector3 UpAxis(Surface surface, long polyRef, int linkId)
        {
            if (linkId != 0 && s_LinkUp.TryGetValue(linkId, out var linkUp)) return linkUp;
            return surface != null && polyRef != 0
                && surface.DataOfTile.TryGetValue(DtDetour.DecodePolyIdTile(polyRef), out var data)
                ? data.Rotation * Vector3.up : Vector3.up;
        }

        /// <summary>The id of the data instance a polygon of the surface came from; 0 for none.</summary>
        internal static int DataOfPoly(Surface surface, long polyRef) =>
            surface != null && polyRef != 0 && surface.DataOfTile.TryGetValue(DtDetour.DecodePolyIdTile(polyRef), out var instance) ? instance.Id : 0;

        /// <summary>Whether any data in the NavMesh has a height mesh (AdjustHeight has work to do).</summary>
        internal static bool HasHeightMeshes { get; private set; }

        /// <summary>A point on the NavMesh, on polygon <paramref name="polyRef"/>, moved in height onto
        /// the height mesh of the data the polygon came from, when it has one and a triangle of it lies
        /// within the build's voxel size of the point along x and z, below the point plus the agent
        /// climb: the highest such (Unity 6000.0.71f1: tests/projects/navbaked `height`, `height.agents`).
        /// False, and the point unchanged, otherwise.</summary>
        internal static bool AdjustHeight(Surface surface, long polyRef, ref Vector3 point)
        {
            if (!HasHeightMeshes || surface == null || polyRef == 0
                || !surface.DataOfTile.TryGetValue(DtDetour.DecodePolyIdTile(polyRef), out var instance)) return false;
            var data = instance.Data;
            if (data == null || (data.m_HeightMeshes.Count == 0 && data.m_Heightmaps.Count == 0)) return false;
            bool moved = !DtSurface.IsIdentity(instance.Position.x, instance.Position.y, instance.Position.z, instance.Rotation);
            var local = moved ? Quaternion.Inverse(instance.Rotation) * (point - instance.Position) : point;
            var settings = data.m_Settings;
            float reach = Mathf.Max(settings.voxelSize, NavMeshHeightMesh.MinReach);
            float top = local.y + settings.agentClimb;
            float best = float.NegativeInfinity;
            foreach (var mesh in data.m_HeightMeshes) mesh.Highest(local.x, local.z, reach, top, ref best);
            for (int i = 0; i < data.m_Heightmaps.Count; i++) data.m_Heightmaps[i].Highest(local.x, local.z, top, ref best);
            if (float.IsNegativeInfinity(best)) return false;
            local.y = best;
            point = moved ? instance.Position + instance.Rotation * local : local;
            return true;
        }

        internal static IReadOnlyList<DataInstance> Data => s_Data;
        internal static IReadOnlyList<LinkInstance> Links => s_Links;

        internal static int AddData(NavMeshData data, Vector3 position, Quaternion rotation)
        {
            var instance = new DataInstance { Id = s_NextId++, Data = data, Position = position, Rotation = rotation };
            instance.Stamp = instance.Id;
            s_Data.Add(instance);
            // The links the bake generated come with the data, placed by its pose.
            foreach (var baked in data.m_Links)
            {
                var link = new NavMeshLinkData
                {
                    startPosition = baked.Start,
                    endPosition = baked.End,
                    bidirectional = baked.Bidirectional,
                    area = baked.Area,
                    agentTypeID = data.m_Settings.agentTypeID,
                };
                s_Links.Add(new LinkInstance
                {
                    Id = s_NextId++, Link = link, Position = position, Rotation = rotation,
                    Data = instance.Id, Type = baked.Type,
                });
            }
            s_Dirty = true;
            return instance.Id;
        }

        internal static void RemoveData(int id)
        {
            if (s_Data.RemoveAll(d => d.Id == id) > 0) s_Dirty = true;
            s_Links.RemoveAll(l => l.Data == id);
            Unbind(id);
        }

        /// <summary>A preserving update removes the links the data's bake generated, in every instance
        /// of it (documented: NavMeshBuildSettings.preserveTilesOutsideBounds, 6000.0); links added
        /// by themselves stay.</summary>
        internal static void GeneratedLinksRemoved(NavMeshData data)
        {
            if (data.m_Links.Count == 0) return;
            data.m_Links.Clear();
            foreach (var d in s_Data)
                if (ReferenceEquals(d.Data, data)) s_Links.RemoveAll(l => l.Data == d.Id);
            s_Dirty = true;
        }

        internal static void RemoveAllData()
        {
            Unbind(0);
            s_Data.Clear();
            s_Links.RemoveAll(l => l.Data != 0);
            s_Dirty = true;
        }

        internal static DataInstance FindData(int id) => s_Data.Find(d => d.Id == id);

        internal static int AddLink(NavMeshLinkData link, Vector3 position, Quaternion rotation)
        {
            var instance = new LinkInstance { Id = s_NextId++, Link = link, Position = position, Rotation = rotation };
            s_Links.Add(instance);
            s_Dirty = true;
            return instance.Id;
        }

        internal static void RemoveLink(int id)
        {
            s_Bindings.Remove(id);
            if (s_Links.RemoveAll(l => l.Id == id) > 0) s_Dirty = true;
        }

        internal static LinkInstance FindLink(int id) => s_Links.Find(l => l.Id == id);

        internal static void MarkDirty() => s_Dirty = true;

        /// <summary>Activation changes since the agents last validated their corridors.</summary>
        internal static int LinkActivationVersion;

        /// <summary>Change query access without replacing the link's geometry or its occupied
        /// traversal. Existing corridors retain their polygons until the next AI update.</summary>
        internal static void SetLinkActive(LinkInstance link, bool active)
        {
            link.Active = active;
            MarkPathsStale();
            if (!Compat.NavMeshLinkActivationMeasured)
            {
                MarkDirty();
                return;
            }
            LinkActivationVersion++;
            if (s_Dirty) return;
            foreach (var surface in s_Surfaces.Values)
                foreach (var pair in surface.LinkOfPoly)
                    if (pair.Value == link.Id && surface.Mesh.GetTileAndPolyByRef(pair.Key, out _, out var poly).Succeeded())
                        poly.flags = active ? 1 : 0;
        }


        /// <summary>Rebuilds the NavMesh now if it changed (instead of at the next query).</summary>
        internal static void RefreshNow() => Refresh();

        /// <summary>A data instance's tiles changed (rebuilt or updated in place).</summary>
        internal static void DataChanged(NavMeshData data)
        {
            foreach (var d in s_Data)
            {
                if (!ReferenceEquals(d.Data, data)) continue;
                s_Links.RemoveAll(l => l.Data == d.Id);
                foreach (var baked in data.m_Links)
                {
                    var link = new NavMeshLinkData
                    {
                        startPosition = baked.Start,
                        endPosition = baked.End,
                        bidirectional = baked.Bidirectional,
                        area = baked.Area,
                        agentTypeID = data.m_Settings.agentTypeID,
                    };
                    s_Links.Add(new LinkInstance
                    {
                        Id = s_NextId++, Link = link, Position = d.Position, Rotation = d.Rotation,
                        Data = d.Id, Type = baked.Type,
                    });
                }
                s_Dirty = true;
                d.Stamp = s_NextId++;
            }
        }

        internal static IEnumerable<Surface> Surfaces
        {
            get
            {
                Refresh();
                return s_Surfaces.Values;
            }
        }

        internal static Surface Get(int agentTypeID)
        {
            Refresh();
            return s_Surfaces.TryGetValue(agentTypeID, out var surface) ? surface : null;
        }

        static void Refresh()
        {
            if (!s_Dirty) return;
            s_Dirty = false;
            s_LinkUp.Clear();
            foreach (var link in s_Links) s_LinkUp[link.Id] = link.Rotation * Vector3.up;
            Version++;
            s_Surfaces.Clear();
            HasHeightMeshes = false;
            var pending = new List<(Surface Surface, DataInstance Instance, int Index, DtMeshData Placed, DtSurface MeshSurface)>();
            foreach (var instance in s_Data)
            {
                if (instance.Data != null && instance.Data.hasHeightMeshData) HasHeightMeshes = true;
                if (instance.Data == null) continue;
                int agentType = instance.Data.m_Settings.agentTypeID;
                if (!s_Surfaces.TryGetValue(agentType, out var surface))
                {
                    var settings = instance.Data.m_Settings;
                    float tileWorld = settings.EffectiveTileSize * settings.EffectiveVoxelSize;
                    var param = new DtNavMeshParams
                    {
                        orig = RcVec3f.Zero,
                        tileWidth = tileWorld,
                        tileHeight = tileWorld,
                        maxTiles = 1 << 12,
                        maxPolys = 1 << 14,
                    };
                    surface = new Surface
                    {
                        AgentTypeID = agentType,
                        Settings = settings,
                        Mesh = new DtNavMesh
                        {
                            exactStraightPathMerge = Compat.NavMeshStraightPathExactMergeMeasured,
                            projectPointLinkEnds = Compat.NavMeshPointLinkProjectionMeasured,
                            dotProductDetailHeight = Compat.NavMeshDotProductHeightMeasured,
                            apexTileFunnelFrame = Compat.NavMeshStraightPathApexFrameMeasured,
                            fractionalRaycastStraightCost = Compat.NavMeshRaycastFractionalCostMeasured,
                        },
                    };
                    surface.Mesh.Init(param, DtDetour.DT_VERTS_PER_POLYGON);
                    s_Surfaces[agentType] = surface;
                }
                // Each data instance is a surface of its own: its tiles keep their places in its
                // grid, and its ground polygons connect only among themselves.
                var dataSettings = instance.Data.m_Settings;
                float dataTile = dataSettings.EffectiveTileSize * dataSettings.EffectiveVoxelSize;
                var meshSurface = new DtSurface(instance.Id, new RcVec3f(instance.Position.x, instance.Position.y, instance.Position.z), instance.Rotation, dataTile, dataTile);
                surface.Mesh.AddSurface(meshSurface);
                for (int index = 0; index < instance.Data.m_Tiles.Count; index++)
                {
                    var tile = instance.Data.m_Tiles[index];
                    var placed = NavMeshCarving.Carve(Place(tile, instance.Position, instance.Rotation), instance.Data.m_Settings, ObstacleSystem.Holes);
                    Attach(placed, meshSurface, tile.header);
                    placed.ownerData = instance.Id;
                    pending.Add((surface, instance, index, placed, meshSurface));
                }
            }
            // Each point link's ends bind to the nearest polygon of all the surface's tiles.
            BindLinks(pending);
            foreach (var (surface, instance, index, placed, meshSurface) in pending)
            {
                AddLinks(surface, placed);
                // Tiles of different data at the same place go on further layers.
                surface.Mesh.CalcTileLoc(Center(placed.header), out int tx, out int ty);
                placed.header.x = tx;
                placed.header.y = ty;
                int layer = 0;
                while (surface.Mesh.GetTileRefAt(tx, ty, layer) != 0) layer++;
                placed.header.layer = layer;
                surface.Mesh.AddTile(placed, 0, 0, out long tileRef);
                if (tileRef == 0) continue;
                surface.DataOfTile[DtDetour.DecodePolyIdTile(tileRef)] = instance;
                surface.Tiles.Add(new PlacedTile
                {
                    Instance = instance, Index = index, Ref = tileRef, Surface = meshSurface,
                    MinX = placed.header.bmin.X, MaxX = placed.header.bmax.X, MinZ = placed.header.bmin.Z, MaxZ = placed.header.bmax.Z,
                });
            }
            foreach (var surface in s_Surfaces.Values)
            {
                surface.QueryPool.Clear();
                surface.Query = new DtNavMeshQuery(surface.Mesh, Compat.NavMeshWallProjectionMeasured);
                if (Compat.NavMeshCarvingCorridorMeasured)
                    surface.RemovedCarvingTiles.EnsureCapacity(surface.Tiles.Count);
                var polyDump = Environment.GetEnvironmentVariable("UNBOUND_NAVMESH_POLYS");
                if (polyDump != null)
                {
                    var sb = new System.Text.StringBuilder();
                    for (int i = 0; i < surface.Mesh.GetMaxTiles(); i++)
                    {
                        var tile = surface.Mesh.GetTile(i);
                        if (tile?.data == null) continue;
                        long baseRef = surface.Mesh.GetPolyRefBase(tile);
                        for (int p = 0; p < tile.data.header.polyCount; p++)
                        {
                            var poly = tile.data.polys[p];
                            sb.Append(baseRef | (long)p).Append(' ').Append(poly.GetArea()).Append(' ').Append(poly.GetPolyType());
                            for (int v = 0; v < poly.vertCount; v++)
                            {
                                int vi = poly.verts[v] * 3;
                                sb.Append(' ').Append(tile.data.verts[vi].ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
                                  .Append(tile.data.verts[vi + 1].ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append(',')
                                  .Append(tile.data.verts[vi + 2].ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                            }
                            sb.Append(" |");
                            for (int l = poly.firstLink; l != DtDetour.DT_NULL_LINK; l = tile.links[l].next)
                                sb.Append(' ').Append(tile.links[l].refs).Append(':').Append(tile.links[l].edge);
                            sb.Append('\n');
                        }
                    }
                    System.IO.File.WriteAllText(polyDump + "." + surface.AgentTypeID + "." + (s_PolyDumps++) + ".txt", sb.ToString());
                }
                surface.LinkOfPoly.Clear();
                for (int i = 0; i < surface.Mesh.GetMaxTiles(); i++)
                {
                    var tile = surface.Mesh.GetTile(i);
                    if (tile?.data != null) MapLinks(surface, tile, true);
                }
            }
        }

        /// <summary>The tile's off-mesh connection polygons entered in (or removed from) the
        /// surface's links by polygon.</summary>
        static void MapLinks(Surface surface, DtMeshTile tile, bool add)
        {
            long baseRef = surface.Mesh.GetPolyRefBase(tile);
            for (int c = 0; c < tile.data.header.offMeshConCount; c++)
            {
                var con = tile.data.offMeshCons[c];
                if (add) surface.LinkOfPoly[baseRef | (long)con.poly] = con.userId;
                else surface.LinkOfPoly.Remove(baseRef | (long)con.poly);
            }
        }

        /// <summary>Carving holes changed: the tiles the changed holes (their outlines before and
        /// after) reach are cut again and replaced in their meshes, the others are kept with their
        /// polygon references. A NavMesh waiting for a rebuild is rebuilt whole instead.</summary>
        internal static void HolesChanged(List<NavMeshCarving.Footprint> removed, HashSet<NavMeshCarving.Footprint> addedHoles)
        {
            if (s_Dirty)
            {
                Refresh();
                return;
            }
            bool replaced = false;
            bool trackRemoved = Compat.NavMeshCarvingCorridorMeasured;
            CollectUnboundEnds();
            // Each changed hole's bounds, per agent radius (usually one).
            var bounds = new Dictionary<float, (float MinX, float MaxX, float MinZ, float MaxZ)[]>();
            foreach (var surface in s_Surfaces.Values)
            {
                surface.RemovedCarvingTiles.Clear();
                foreach (var placed in surface.Tiles)
                {
                    var settings = placed.Instance.Data.m_Settings;
                    if (!bounds.TryGetValue(settings.agentRadius, out var holes))
                    {
                        holes = new (float, float, float, float)[removed.Count + addedHoles.Count];
                        int i = 0;
                        foreach (var hole in removed) holes[i++] = NavMeshCarving.HoleBounds(hole, settings.agentRadius);
                        foreach (var hole in addedHoles) holes[i++] = NavMeshCarving.HoleBounds(hole, settings.agentRadius);
                        bounds[settings.agentRadius] = holes;
                    }
                    bool removedHere = trackRemoved && Reaches(placed, holes.AsSpan(0, removed.Count));
                    if (!removedHere && !Reaches(placed, holes.AsSpan(trackRemoved ? removed.Count : 0))) continue;
                    var old = surface.Mesh.GetTileByRef(placed.Ref);
                    if (old?.data == null) continue;
                    var source = placed.Instance.Data.m_Tiles[placed.Index];
                    var tile = NavMeshCarving.Carve(Place(source, placed.Instance.Position, placed.Instance.Rotation),
                        settings, ObstacleSystem.Holes, removedHere && addedHoles.Count != 0 ? addedHoles : null, out bool addedCut);
                    Attach(tile, placed.Surface, source.header);
                    // A link end bound to nothing that the tile cut anew lets attach: the whole
                    // NavMesh is built again, where binding chooses among all data.
                    if (UnboundEndAttaches(surface, tile))
                    {
                        if (replaced) TileVersion++;
                        s_Dirty = true;
                        Refresh();
                        return;
                    }
                    tile.ownerData = placed.Instance.Id;
                    AddLinks(surface, tile);
                    tile.header.x = old.data.header.x;
                    tile.header.y = old.data.header.y;
                    tile.header.layer = old.data.header.layer;
                    long replacedRef = placed.Ref;
                    int groundCount = old.data.header.offMeshBase;
                    MapLinks(surface, old, false);
                    surface.Mesh.RemoveTile(replacedRef);
                    replaced = true;
                    surface.Mesh.AddTile(tile, 0, 0, out long tileRef);
                    placed.Ref = tileRef;
                    if (tileRef == 0)
                    {
                        // Not added back (no room): the whole NavMesh is built again instead.
                        TileVersion++;
                        s_Dirty = true;
                        Refresh();
                        return;
                    }
                    var added = surface.Mesh.GetTileByRef(tileRef);
                    surface.DataOfTile[DtDetour.DecodePolyIdTile(tileRef)] = placed.Instance;
                    MapLinks(surface, added, true);
                    if (removedHere && !addedCut) surface.RemovedCarvingTiles.Add(replacedRef, groundCount);
                }
            }
            if (replaced) TileVersion++;
        }

        /// <summary>The ends bound to nothing that may bind again, by agent type: an end (of a link
        /// whose start is not waiting for its data to come back) and a start that never bound.</summary>
        static readonly List<(int AgentType, Vector3 Point)> s_UnboundEnds = new List<(int, Vector3)>();

        static void CollectUnboundEnds()
        {
            s_UnboundEnds.Clear();
            if (s_Bindings.Count == 0) return;
            foreach (var link in s_Links)
            {
                if (!s_Bindings.TryGetValue(link.Id, out var b)) continue;
                if (b.Start == 0 && b.StartAfter != 0) continue;
                if (b.Start == 0) s_UnboundEnds.Add((link.Link.agentTypeID, link.Start));
                if (b.End == 0) s_UnboundEnds.Add((link.Link.agentTypeID, link.End));
            }
        }

        /// <summary>Whether one of <see cref="s_UnboundEnds"/> of the surface's agent type attaches in
        /// this newly cut tile (not yet added), as Detour would attach it.</summary>
        static bool UnboundEndAttaches(Surface surface, DtMeshData tile)
        {
            if (s_UnboundEnds.Count == 0) return false;
            float snap = SnapRadius(surface);
            float climb = NavMesh.GetSettingsByID(surface.AgentTypeID).agentClimb;
            var h = tile.header;
            foreach (var (agentType, point) in s_UnboundEnds)
            {
                if (agentType != surface.AgentTypeID) continue;
                if (point.x < h.bmin.X - snap || point.x > h.bmax.X + snap || point.z < h.bmin.Z - snap || point.z > h.bmax.Z + snap) continue;
                if (surface.Mesh.AttachesInData(tile, new RcVec3f(point.x, point.y, point.z), snap, climb, out _)) return true;
            }
            return false;
        }

        /// <summary>A changed hole, grown by the agent radius as it is cut, reaches the tile.</summary>
        static bool Reaches(PlacedTile tile, ReadOnlySpan<(float MinX, float MaxX, float MinZ, float MaxZ)> holes)
        {
            foreach (var hole in holes)
                if (hole.MaxX >= tile.MinX && hole.MinX <= tile.MaxX && hole.MaxZ >= tile.MinZ && hole.MinZ <= tile.MaxZ)
                    return true;
            return false;
        }

        static RcVec3f Center(DtMeshHeader h) => new RcVec3f((h.bmin.X + h.bmax.X) * 0.5f, (h.bmin.Y + h.bmax.Y) * 0.5f, (h.bmin.Z + h.bmax.Z) * 0.5f);

        /// <summary>A copy of a tile moved into the world by a data instance's pose.</summary>
        static DtMeshData Place(DtMeshData tile, Vector3 position, Quaternion rotation)
        {
            var copy = new DtMeshData
            {
                header = Copy(tile.header),
                polys = new DtPoly[tile.polys.Length],
                verts = (float[])tile.verts.Clone(),
                detailMeshes = tile.detailMeshes,
                detailVerts = (float[])tile.detailVerts.Clone(),
                detailTris = tile.detailTris,
                bvTree = null,
                offMeshCons = (DtOffMeshConnection[])tile.offMeshCons.Clone(),
            };
            for (int i = 0; i < tile.polys.Length; i++)
            {
                var src = tile.polys[i];
                var poly = new DtPoly(i, DtDetour.DT_VERTS_PER_POLYGON);
                Array.Copy(src.verts, poly.verts, poly.verts.Length);
                Array.Copy(src.neis, poly.neis, poly.neis.Length);
                poly.flags = src.flags;
                poly.vertCount = src.vertCount;
                poly.areaAndtype = src.areaAndtype;
                copy.polys[i] = poly;
            }
            // Queries walk the tile's bounding volume tree (its node order decides which of equally
            // near polygons a query finds first, as in Unity: tests/projects/navmesh and navbaked
            // `sample` on area boundaries), in the frame of its data as built: queries turn their
            // box into it (DtSurface).
            bool hasTree = tile.bvTree != null && tile.header.bvNodeCount > 0;
            copy.header.bvNodeCount = hasTree ? tile.header.bvNodeCount : 0;
            if (hasTree) copy.bvTree = tile.bvTree;
            // Exactly where it was built (the same test as its surface's: DtSurface.moved).
            if (DtSurface.IsIdentity(position.x, position.y, position.z, rotation)) return copy;
            copy.localVerts = tile.verts;
            copy.localDetailVerts = tile.detailVerts;
            copy.localBmin = tile.header.bmin;
            copy.localBmax = tile.header.bmax;
            void Move(float[] v)
            {
                for (int i = 0; i + 2 < v.Length; i += 3)
                {
                    var p = position + rotation * new Vector3(v[i], v[i + 1], v[i + 2]);
                    v[i] = p.x;
                    v[i + 1] = p.y;
                    v[i + 2] = p.z;
                }
            }
            Move(copy.verts);
            Move(copy.detailVerts);
            var min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            var max = -min;
            for (int i = 0; i < 8; i++)
            {
                var h = tile.header;
                var corner = new Vector3((i & 1) != 0 ? h.bmax.X : h.bmin.X, (i & 2) != 0 ? h.bmax.Y : h.bmin.Y, (i & 4) != 0 ? h.bmax.Z : h.bmin.Z);
                var p = position + rotation * corner;
                min = Vector3.Min(min, p);
                max = Vector3.Max(max, p);
            }
            copy.header.bmin = new RcVec3f(min.x, min.y, min.z);
            copy.header.bmax = new RcVec3f(max.x, max.y, max.z);
            return copy;
        }

        /// <summary>A placed (and maybe cut) tile joins its data instance's surface at the place
        /// its source tile has in the data's grid. A tile cut by carving has its own vertices; their
        /// copy in the surface's frame is made when it is added (DtNavMesh.AddTile).</summary>
        static void Attach(DtMeshData placed, DtSurface surface, DtMeshHeader source)
        {
            placed.surface = surface;
            placed.surfaceX = source.x;
            placed.surfaceY = source.y;
        }

        static DtMeshHeader Copy(DtMeshHeader h) => new DtMeshHeader
        {
            magic = h.magic,
            version = h.version,
            x = h.x,
            y = h.y,
            layer = h.layer,
            userId = h.userId,
            polyCount = h.polyCount,
            vertCount = h.vertCount,
            maxLinkCount = h.maxLinkCount,
            detailMeshCount = h.detailMeshCount,
            detailVertCount = h.detailVertCount,
            detailTriCount = h.detailTriCount,
            bvNodeCount = h.bvNodeCount,
            offMeshConCount = h.offMeshConCount,
            offMeshBase = h.offMeshBase,
            walkableHeight = h.walkableHeight,
            walkableRadius = h.walkableRadius,
            walkableClimb = h.walkableClimb,
            bmin = h.bmin,
            bmax = h.bmax,
            bvQuantFactor = h.bvQuantFactor,
        };

        /// <summary>A runtime point link's ends, each bound to the data instance where it attaches
        /// nearest among all the surface's tiles (DtNavMesh.AttachesInData: within the snap radius
        /// across and the agent type's climb up and down); 0 when none is near. Within that data an
        /// end attaches as before (to each of its tiles it lies over). Wide links attach along their
        /// ends, and the links a bake generated with its data attach in every tile, as before.</summary>
        struct Binding
        {
            /// <summary>The data instance ids the ends are bound to (0: none).</summary>
            internal int Start, End;
            /// <summary>For a start unbound by its data's removal, the stamp (DataInstance.Stamp)
            /// data needs to bind it: data added, or whose tiles changed, since. 0 for a start that
            /// has bound to nothing yet: it tries all data at every full refresh.</summary>
            internal int StartAfter;
        }

        static readonly Dictionary<int, Binding> s_Bindings = new Dictionary<int, Binding>();
        static readonly HashSet<int> s_LiveIds = new HashSet<int>();
        static readonly List<int> s_BindingIds = new List<int>();

        /// <summary>Data <paramref name="id"/> (0: all data) is removed: the link starts bound to it
        /// wait for data added after this, the ends bound to it bind again at the next refresh.</summary>
        static void Unbind(int id)
        {
            s_BindingIds.Clear();
            s_BindingIds.AddRange(s_Bindings.Keys);
            foreach (var link in s_BindingIds)
            {
                var b = s_Bindings[link];
                if (b.Start != 0 && (id == 0 || b.Start == id)) { b.Start = 0; b.StartAfter = s_NextId; }
                if (b.End != 0 && (id == 0 || b.End == id)) b.End = 0;
                s_Bindings[link] = b;
            }
        }

        /// <summary>The bindings (Unity 6000.0.71f1: tests/projects/navpath `--profile layers`
        /// rebind, addCloser and climb): an end binds to the nearest polygon within the agent
        /// type's climb and keeps it while its data stays, also when nearer data comes. A start
        /// whose data is removed attaches nowhere until data is next added, then binds again (here
        /// to the data added or changed since; the measured case re-adds the same floor); an end
        /// whose data is removed binds again at once to the nearest polygon left. An end with no
        /// polygon within reach attaches nowhere. Adding the link again binds both anew.</summary>
        static void BindLinks(List<(Surface Surface, DataInstance Instance, int Index, DtMeshData Placed, DtSurface MeshSurface)> pending)
        {
            if (!Compat.NavMeshLinkBindingMeasured) { s_Bindings.Clear(); return; }
            s_LiveIds.Clear();
            foreach (var link in s_Links) s_LiveIds.Add(link.Id);
            // Links removed with their data drop their bindings.
            if (s_Bindings.Count > 0)
            {
                s_BindingIds.Clear();
                foreach (var id in s_Bindings.Keys) if (!s_LiveIds.Contains(id)) s_BindingIds.Add(id);
                foreach (var id in s_BindingIds) s_Bindings.Remove(id);
            }
            foreach (var link in s_Links)
            {
                if (link.Link.width > 0f || link.Data != 0) continue;
                s_Surfaces.TryGetValue(link.Link.agentTypeID, out var surface);
                float snap = surface != null ? SnapRadius(surface) : 0f;
                float climb = NavMesh.GetSettingsByID(link.Link.agentTypeID).agentClimb;
                if (!s_Bindings.TryGetValue(link.Id, out var b))
                {
                    b.Start = Nearest(pending, surface, link.Start, snap, climb, 0);
                    b.End = Nearest(pending, surface, link.End, snap, climb, 0);
                    b.StartAfter = 0;
                }
                else
                {
                    if (b.Start == 0) b.Start = Nearest(pending, surface, link.Start, snap, climb, b.StartAfter);
                    if (b.End == 0) b.End = Nearest(pending, surface, link.End, snap, climb, 0);
                }
                s_Bindings[link.Id] = b;
            }
        }

        /// <summary>The id of the data stamped at or after <paramref name="after"/> in whose tiles
        /// an end at <paramref name="point"/> attaches nearest (by Detour's ranking), or 0.</summary>
        static int Nearest(List<(Surface Surface, DataInstance Instance, int Index, DtMeshData Placed, DtSurface MeshSurface)> pending,
            Surface surface, Vector3 point, float snap, float climb, int after)
        {
            if (surface == null) return 0;
            var p = new RcVec3f(point.x, point.y, point.z);
            float best = float.MaxValue;
            int data = 0;
            foreach (var item in pending)
            {
                if (item.Surface != surface || item.Instance.Stamp < after) continue;
                var ms = item.MeshSurface;
                if (ms != null && ms.tilted)
                {
                    var lp = ms.ToLocal(p);
                    var bmin = item.Placed.FrameBmin;
                    var bmax = item.Placed.FrameBmax;
                    if (lp.X < bmin.X - snap || lp.X > bmax.X + snap || lp.Z < bmin.Z - snap || lp.Z > bmax.Z + snap
                        || lp.Y < bmin.Y - climb || lp.Y > bmax.Y + climb) continue;
                }
                else
                {
                    var h = item.Placed.header;
                    if (p.X < h.bmin.X - snap || p.X > h.bmax.X + snap || p.Z < h.bmin.Z - snap || p.Z > h.bmax.Z + snap
                        || p.Y < h.bmin.Y - climb || p.Y > h.bmax.Y + climb) continue;
                }
                if (surface.Mesh.AttachesInData(item.Placed, p, snap, climb, out float rank) && rank < best)
                {
                    best = rank;
                    data = item.Instance.Id;
                }
            }
            return data;
        }

        /// <summary>The active links of the surface's agent type whose start lies over this tile
        /// become its off-mesh connections (Detour connects their ends when tiles are added).
        /// A start on the edge between two tiles lies over both and is added to each; every copy's
        /// end lands in the tiles it lies over (DtNavMesh.LandTiles). The links whose end lies over
        /// this tile (or within the snap radius of it) land in it, and a bidirectional landing takes one of this tile's link slots for the way
        /// back, so this tile reserves slots for them too, whether or not it holds any start.</summary>
        static void AddLinks(Surface surface, DtMeshData tile)
        {
            var h = tile.header;
            var add = new List<(LinkInstance Link, Vector3 Start, Vector3 End)>();
            int ends = 0;
            foreach (var link in s_Links)
            {
                if ((!link.Active && !Compat.NavMeshLinkActivationMeasured) || link.Link.agentTypeID != surface.AgentTypeID) continue;
                var end = link.End;
                // Over the tile or within the snap radius of it: an end lands on a polygon of the
                // tile it lies over up to the snap radius away (DtNavMesh.ConnectOffMeshEnd).
                float snap = SnapRadius(surface);
                var ms = tile.surface;
                if (ms != null && ms.tilted)
                {
                    var bmin = tile.FrameBmin;
                    var bmax = tile.FrameBmax;
                    var le = ms.ToLocal(new RcVec3f(end.x, end.y, end.z));
                    if (!(le.X < bmin.X - snap || le.X > bmax.X + snap || le.Z < bmin.Z - snap || le.Z > bmax.Z + snap)) ends++;
                    var start = link.Start;
                    var ls = ms.ToLocal(new RcVec3f(start.x, start.y, start.z));
                    if (ls.X < bmin.X || ls.X > bmax.X || ls.Z < bmin.Z || ls.Z > bmax.Z) continue;
                    if (s_Bindings.TryGetValue(link.Id, out var bound) && bound.Start != tile.ownerData) continue;
                    add.Add((link, start, end));
                    continue;
                }
                if (!(end.x < h.bmin.X - snap || end.x > h.bmax.X + snap || end.z < h.bmin.Z - snap || end.z > h.bmax.Z + snap)) ends++;
                var startWorld = link.Start;
                if (startWorld.x < h.bmin.X || startWorld.x > h.bmax.X || startWorld.z < h.bmin.Z || startWorld.z > h.bmax.Z) continue;
                // A bound point link starts in the data of its start's nearest polygon only (and
                // nowhere while its start is unbound).
                if (s_Bindings.TryGetValue(link.Id, out var boundWorld) && boundWorld.Start != tile.ownerData) continue;
                add.Add((link, startWorld, end));
            }
            // Three link slots per end that can land here. DotRecast's own tile builder reserves two
            // per end inside the tile for baked connections (DtNavMeshBuilder.CreateNavMeshData:
            // offMeshConLinkCount counts each end inside the tile, maxLinkCount adds it twice), but it
            // stores each connection in one tile only. Here a start on a tile edge or corner is added
            // to every tile it lies over, up to four; each copy's bidirectional landing takes a slot of
            // the landing tile for the way back, and up to three copies besides this tile's own (which
            // the start reservation below covers) can land here. So deliberately more than the builder.
            h.maxLinkCount += ends * 3;
            if (add.Count == 0) return;
            int baseVert = h.vertCount, basePoly = h.polyCount;
            var verts = new float[(h.vertCount + add.Count * 2) * 3];
            Array.Copy(tile.verts, verts, tile.verts.Length);
            var polys = new DtPoly[h.polyCount + add.Count];
            Array.Copy(tile.polys, polys, tile.polys.Length);
            var cons = new DtOffMeshConnection[tile.offMeshCons.Length + add.Count];
            Array.Copy(tile.offMeshCons, cons, tile.offMeshCons.Length);
            for (int i = 0; i < add.Count; i++)
            {
                var (link, start, end) = add[i];
                int v = baseVert + i * 2;
                verts[v * 3] = start.x; verts[v * 3 + 1] = start.y; verts[v * 3 + 2] = start.z;
                verts[v * 3 + 3] = end.x; verts[v * 3 + 4] = end.y; verts[v * 3 + 5] = end.z;
                var endPos = new RcVec3f(end.x, end.y, end.z);
                var poly = new DtPoly(basePoly + i, DtDetour.DT_VERTS_PER_POLYGON);
                poly.verts[0] = v;
                poly.verts[1] = v + 1;
                poly.vertCount = 2;
                poly.flags = link.Active ? 1 : 0;
                poly.SetArea(link.Link.area);
                poly.SetPolyType(DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION);
                polys[basePoly + i] = poly;
                var con = new DtOffMeshConnection
                {
                    pos = new[] { new RcVec3f(start.x, start.y, start.z), endPos },
                    rad = SnapRadius(surface),
                    poly = basePoly + i,
                    flags = link.Link.bidirectional ? DtDetour.DT_OFFMESH_CON_BIDIR : 0,
                    // Its end lands in the tiles it lies over, whichever (DtNavMesh.LandTiles).
                    userId = link.Id,
                    costModifier = link.Link.costModifier >= 0f ? link.Link.costModifier : -1f,
                    halfWidth = HalfWidth(link, start, end),
                    landData = s_Bindings.TryGetValue(link.Id, out var b) ? (b.End != 0 ? b.End : -1) : 0,
                    climb = s_Bindings.ContainsKey(link.Id) ? NavMesh.GetSettingsByID(link.Link.agentTypeID).agentClimb : 0f,
                };
                cons[tile.offMeshCons.Length + i] = con;
            }
            tile.verts = verts;
            tile.polys = polys;
            tile.offMeshCons = cons;
            h.offMeshBase = h.offMeshConCount == 0 ? basePoly : h.offMeshBase;
            h.vertCount += add.Count * 2;
            h.polyCount += add.Count;
            h.offMeshConCount += add.Count;
            h.maxLinkCount += add.Count * 4;
            // The detail meshes cover the ground polygons only (Detour skips connection polygons).
        }

        /// <summary>Half a wide link's width across it: along the link's up (its rotation's) crossed
        /// with the way from start to end; zero for a link without width (or one whose up runs along
        /// it). Matches the Unity 6000.0.71f1 Editor, tests/projects/navlinks wide.</summary>
        static RcVec3f HalfWidth(LinkInstance link, Vector3 start, Vector3 end)
        {
            float width = link.Link.width;
            if (!(width > 0f)) return RcVec3f.Zero;
            var along = end - start;
            var dir = along.magnitude > Vector3.kEpsilon ? along.normalized : Vector3.forward;
            var across = Vector3.Cross(link.Rotation * Vector3.up, dir);
            if (across.sqrMagnitude <= MinAcrossSq) return RcVec3f.Zero;
            var half = across.normalized * (width * 0.5f);
            return new RcVec3f(half.x, half.y, half.z);
        }

        /// <summary>A link whose up runs (almost) along it has no width across it: FLT_EPSILON.</summary>
        const float MinAcrossSq = 1.1920929e-7f;

        static int s_PolyDumps;

        /// <summary>How far (in x, z) a link's end may lie from the NavMesh and still connect: the
        /// agent type's radius, every link alike (vertically: its climb, the tiles' walkableClimb).
        /// Matches the Unity 6000.0.71f1 Editor, tests/projects/navlinks snap, snapnear, snapfar.</summary>
        internal static float SnapRadius(Surface surface) => surface.Settings.agentRadius;
    }

    /// <summary>
    /// The NavMesh each loaded scene was baked with the legacy way (the Navigation window: the
    /// scene's NavMeshSettings.m_NavMeshData, usually <c>&lt;Scene&gt;/NavMesh.asset</c>). It is added
    /// when the scene loads, before its objects wake (an agent in the scene is on it in Awake), and
    /// removed when the scene unloads; additively loaded scenes add theirs beside the others'
    /// (measured, Unity 6000.0.71f1: tests/projects/navbaked).
    /// </summary>
    internal static class SceneNavMesh
    {
        static readonly Dictionary<int, int> s_ByScene = new Dictionary<int, int>();
        static readonly Dictionary<int, Object> s_SceneAssets = new Dictionary<int, Object>();

        internal static void SceneLoaded(SceneData scene, YNode body, IReferenceResolver resolver)
        {
            int handle = scene?.Handle.Value ?? 0;
            SceneUnloaded(handle);
            var reference = body.Ref("m_NavMeshData");
            if (reference.IsNull) return;
            var data = resolver?.Resolve(reference, typeof(NavMeshData)) as NavMeshData;
            if (data == null)
            {
                // A deleted NavMesh asset leaves the reference behind (no error measured in Unity).
                Debug.LogWarning($"Unbound: the baked NavMesh of scene {scene?.Path} (guid {reference.Guid}, fileID {reference.FileId}) was not found; the scene has no NavMesh.");
                return;
            }
            s_ByScene[handle] = NavWorld.AddData(data, data.position, data.rotation);
            s_SceneAssets[handle] = data;
        }

        internal static void SceneUnloaded(int handle)
        {
            if (s_ByScene.Remove(handle, out int id)) NavWorld.RemoveData(id);
            s_SceneAssets.Remove(handle);
        }

        internal static Object GetSceneData(SceneData scene)
        {
            if (scene == null) return null;
            return s_SceneAssets.TryGetValue(scene.Handle.Value, out var data) ? data : null;
        }

        /// <summary>Removes only the scene's live <see cref="NavWorld"/> instance without altering
        /// its serialized <c>m_NavMeshData</c> reference.</summary>
        internal static void ClearLiveWorld(SceneData scene)
        {
            if (scene == null) return;
            if (s_ByScene.Remove(scene.Handle.Value, out int id)) NavWorld.RemoveData(id);
        }

        /// <summary>Updates the scene's serialized <c>m_NavMeshData</c> reference without modifying
        /// the live <see cref="NavWorld"/> (measured: tests/projects/navmesheditor
        /// <c>navb.sceneData.sample</c>, <c>navb.multi.two</c>).</summary>
        internal static void SetSceneData(SceneData scene, Object data)
        {
            if (scene == null) return;
            int handle = scene.Handle.Value;
            if (data == null)
                s_SceneAssets.Remove(handle);
            else
                s_SceneAssets[handle] = data;
        }

        /// <summary>Replaces both the scene's <c>m_NavMeshData</c> reference and its live
        /// <see cref="NavWorld"/> instance after a legacy <c>BuildNavMesh</c> bake.</summary>
        internal static void SetBakedData(SceneData scene, Object data)
        {
            if (scene == null) return;
            int handle = scene.Handle.Value;
            if (s_ByScene.Remove(handle, out int id)) NavWorld.RemoveData(id);
            if (data == null)
            {
                s_SceneAssets.Remove(handle);
                return;
            }
            s_SceneAssets[handle] = data;
            if (data is NavMeshData navMeshData)
                s_ByScene[handle] = NavWorld.AddData(navMeshData, navMeshData.position, navMeshData.rotation);
        }

        internal static void ClearAll()
        {
            foreach (var id in s_ByScene.Values)
                NavWorld.RemoveData(id);
            s_ByScene.Clear();
            s_SceneAssets.Clear();
        }
    }

    /// <summary>Unity's area mask and costs as a Detour filter.</summary>
    internal sealed class AreaFilter : IDtQueryFilter
    {
        internal int Mask = -1;
        internal float[] Costs;
        internal bool GroundOnly;

        internal static AreaFilter Of(int mask, float[] costs = null)
        {
            NavMeshAreas.Ensure();
            return new AreaFilter { Mask = mask, Costs = costs ?? NavMeshAreas.Costs };
        }

        public bool PassFilter(long refs, DtMeshTile tile, DtPoly poly) =>
            (Mask & (1 << poly.GetArea())) != 0
            && (poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION || (!GroundOnly && poly.flags != 0));

        public float GetCost(RcVec3f pa, RcVec3f pb, long prevRef, DtMeshTile prevTile, DtPoly prevPoly, long curRef, DtMeshTile curTile,
            DtPoly curPoly, long nextRef, DtMeshTile nextTile, DtPoly nextPoly)
        {
            return RcVec3f.Distance(pa, pb) * CostPerMetre(curTile, curPoly);
        }

        public float GetAreaCost(int area) => Costs[area];

        /// <summary>A polygon's cost per metre: its area's; a link's cost modifier in place of its
        /// area's when that is zero or more (AI Navigation 2.0 manual, NavMeshLink Cost Modifier;
        /// measured: tests/projects/navlinks costhigh).</summary>
        float CostPerMetre(DtMeshTile tile, DtPoly poly)
        {
            if (poly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION && tile?.data != null)
            {
                int i = poly.index - tile.data.header.offMeshBase;
                var cons = tile.data.offMeshCons;
                if (cons != null && i >= 0 && i < cons.Length && cons[i].costModifier >= 0f) return cons[i].costModifier;
            }
            return Costs[poly.GetArea()];
        }
    }

    /// <summary>The project's NavMesh areas and agent types (ProjectSettings/NavMeshAreas.asset).</summary>
    internal static class NavMeshAreas
    {
        internal static readonly string[] Names = new string[32];
        internal static readonly float[] Costs = new float[32];
        internal static readonly List<(string Name, NavMeshBuildSettings Settings)> Agents = new List<(string, NavMeshBuildSettings)>();
        static bool s_Loaded;

        internal static void Ensure()
        {
            if (s_Loaded) return;
            s_Loaded = true;
            for (int i = 0; i < 32; i++)
            {
                Names[i] = "";
                Costs[i] = 1f;
            }
            Names[0] = "Walkable";
            Names[1] = "Not Walkable";
            Names[2] = "Jump";
            Costs[2] = 2f;
            try
            {
                if (Native.IsReady && !string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                {
                    var path = System.IO.Path.Combine(ProjectInfo.ProjectPath, "ProjectSettings", "NavMeshAreas.asset");
                    if (System.IO.File.Exists(path))
                        foreach (var doc in Native.LoadDocuments(path))
                            if (doc.ClassId == 126) Read(doc.Body);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound: reading NavMeshAreas: {e.Message}");
            }
            if (Agents.Count == 0) Agents.Add(("Humanoid", NavMeshBuildSettings.Default));
        }

        internal static void Read(YNode body)
        {
            int i = 0;
            foreach (var area in body.Get("areas")?.Seq() ?? Array.Empty<YNode>())
            {
                if (i >= 32) break;
                Names[i] = area.Str("name");
                Costs[i] = area.Float("cost", 1f);
                i++;
            }
            var names = new List<string>();
            foreach (var n in body.Get("m_SettingNames")?.Seq() ?? Array.Empty<YNode>()) names.Add(n.Scalar);
            int k = 0;
            foreach (var s in body.Get("m_Settings")?.Seq() ?? Array.Empty<YNode>())
            {
                Agents.Add((k < names.Count ? names[k] : "", NavMeshBuildSettings.Read(s)));
                k++;
            }
        }
    }
}
