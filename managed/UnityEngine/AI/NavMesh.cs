using System;
using System.Collections.Generic;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Unbound.Runtime;

namespace UnityEngine.AI
{
    /// <summary>
    /// The NavMesh world and its queries, on Detour (the library Unity's NavMesh is built on).
    /// Positions snap to the NavMesh within an agent-sized box (radius, height, radius), as the
    /// Editor's queries do; heights come from the tiles' detail meshes.
    /// </summary>
    public static partial class NavMesh
    {
        public const int AllAreas = -1;
        const int MaxPath = 4096;
        /// <summary>The polygons a raycast visits (reused: scripts cast every frame; the NavMesh
        /// queries are main-thread only).</summary>
        static readonly long[] s_RayPath = new long[MaxPath];

        public delegate void OnNavMeshPreUpdate();

        public static OnNavMeshPreUpdate onPreUpdate;

        static float s_AvoidancePredictionTime = 2f;
        static int s_PathfindingIterationsPerFrame = 100;

        public static float avoidancePredictionTime
        {
            get => s_AvoidancePredictionTime;
            set => s_AvoidancePredictionTime = Mathf.Max(0f, value);
        }

        public static int pathfindingIterationsPerFrame
        {
            get => s_PathfindingIterationsPerFrame;
            set => s_PathfindingIterationsPerFrame = Math.Max(1, value);
        }

        internal static RcVec3f V(Vector3 v) => new RcVec3f(v.x, v.y, v.z);
        internal static Vector3 V(RcVec3f v) => new Vector3(v.X, v.Y, v.Z);

        /// <summary>The box a position snaps to the NavMesh within for an agent type.</summary>
        internal static RcVec3f AgentExtents(int agentTypeID)
        {
            var s = GetSettingsByID(agentTypeID);
            return new RcVec3f(s.agentRadius, s.agentHeight, s.agentRadius);
        }

        /// <summary>Half-sizes, in agent radii, of the box an agent finds the NavMesh within: where it
        /// is placed (enabled, activated, warped) and where SetDestination maps its target; across,
        /// and up and down (measured, Unity 6000.0.71f1: tests/projects/navlinks targets, radius 0.5
        /// reaches 10 m across and 7.5 m up and down, whatever the agent's height (2 or 4) and its
        /// type's radius (0.5 or 1.5), radius 1 reaches 15 m up; tests/projects/navpath snap.reach
        /// and snap.reachtype, placed with radii 0.5, 1 and 2, heights 2 and 4 and another agent
        /// type).</summary>
        const float AgentReachAcross = 20f, AgentReachUpDown = 15f;

        /// <summary>The box an agent finds the NavMesh within, by the agent's own radius: far larger
        /// than the queries' (<see cref="AgentExtents"/>).</summary>
        internal static RcVec3f AgentReach(float radius) =>
            new RcVec3f(radius * AgentReachAcross, radius * AgentReachUpDown, radius * AgentReachAcross);

        /// <summary>The nearest polygon to the position within the extents, and its nearest point.
        /// <paramref name="preferOver"/>: a polygon under or over the position is taken before any
        /// beside it, as Unity's SamplePosition, Raycast and FindClosestEdge do (its paths and agents
        /// take the nearer).</summary>
        internal static bool Nearest(NavWorld.Surface surface, Vector3 position, RcVec3f extents, IDtQueryFilter filter, out long polyRef, out Vector3 point, bool preferOver = false)
        {
            polyRef = 0;
            point = position;
            if (surface?.Query == null) return false;
            surface.Query.FindNearestPoly(V(position), extents, filter, preferOver, out polyRef, out var nearest, out _);
            point = V(nearest);
            return polyRef != 0;
        }

        static int AreaOf(NavWorld.Surface surface, long polyRef)
        {
            surface.Mesh.GetPolyArea(polyRef, out int area);
            return area;
        }

        // ------------------------------------------------------------------ queries

        public static bool SamplePosition(Vector3 sourcePosition, out NavMeshHit hit, float maxDistance, int areaMask) =>
            SamplePosition(sourcePosition, out hit, maxDistance, AreaFilter.Of(areaMask), -1);

        public static bool SamplePosition(Vector3 sourcePosition, out NavMeshHit hit, float maxDistance, NavMeshQueryFilter filter) =>
            SamplePosition(sourcePosition, out hit, maxDistance, AreaFilter.Of(filter.areaMask, filter.costs), filter.agentTypeID);

        /// <summary>The nearest point within the distance on the NavMesh of an agent type (any
        /// type when negative: the nearest over all).</summary>
        static bool SamplePosition(Vector3 sourcePosition, out NavMeshHit hit, float maxDistance, AreaFilter filter, int agentTypeID)
        {
            hit = default;
            hit.position = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
            hit.distance = float.PositiveInfinity;
            bool found = false;
            NavWorld.Surface bestSurface = null;
            long bestRef = 0;
            foreach (var surface in NavWorld.Surfaces)
            {
                if (agentTypeID >= 0 && surface.AgentTypeID != agentTypeID) continue;
                if (!Nearest(surface, sourcePosition, new RcVec3f(maxDistance, maxDistance, maxDistance), filter, out var polyRef, out var point, preferOver: true)) continue;
                float dx = point.x - sourcePosition.x, dy = point.y - sourcePosition.y, dz = point.z - sourcePosition.z;
                float d = Mathf.Sqrt(dz * dz + dy * dy + dx * dx);
                if (d > maxDistance || d >= hit.distance) continue;
                hit.position = point;
                hit.distance = d;
                hit.mask = 1 << AreaOf(surface, polyRef);
                hit.normal = Vector3.zero;
                hit.hit = true;
                found = true;
                bestSurface = surface;
                bestRef = polyRef;
            }
            // On a height mesh, the point takes its height (its distance stays the one to the
            // NavMesh: measured, tests/projects/navbaked `height`).
            if (found)
            {
                var position = hit.position;
                if (NavWorld.AdjustHeight(bestSurface, bestRef, ref position)) hit.position = position;
            }
            return found;
        }

        public static bool Raycast(Vector3 sourcePosition, Vector3 targetPosition, out NavMeshHit hit, int areaMask) =>
            Raycast(sourcePosition, targetPosition, out hit, AreaFilter.Of(areaMask), 0);

        public static bool Raycast(Vector3 sourcePosition, Vector3 targetPosition, out NavMeshHit hit, NavMeshQueryFilter filter) =>
            Raycast(sourcePosition, targetPosition, out hit, AreaFilter.Of(filter.areaMask, filter.costs), filter.agentTypeID);

        /// <summary>Walks from the source towards the target over the NavMesh; true when an edge
        /// stops it before the target (the hit is where, with the edge's normal).</summary>
        internal static bool Raycast(Vector3 sourcePosition, Vector3 targetPosition, out NavMeshHit hit, AreaFilter filter, int agentTypeID)
        {
            hit = default;
            var surface = NavWorld.Get(agentTypeID);
            if (!Nearest(surface, sourcePosition, AgentExtents(agentTypeID), filter, out var startRef, out var start, preferOver: true))
            {
                // No polygon the filter allows near the source: no hit, at no position and distance
                // (measured, tests/projects/navpath ray.area: a start off the NavMesh and one on an
                // area the mask excludes).
                hit.position = new Vector3(float.PositiveInfinity, float.PositiveInfinity, float.PositiveInfinity);
                hit.distance = float.PositiveInfinity;
                return false;
            }
            var ray = new DtRaycastHit { path = s_RayPath, maxPath = MaxPath };
            surface.Query.Raycast(startRef, V(start), V(targetPosition), filter, 0, ref ray, 0);
            float t = ray.t;
            var normal = ray.hitNormal;
            long lastRef = ray.lastRef != 0 ? ray.lastRef : startRef;
            bool blocked = t < 1f;
            var end = blocked ? start + (targetPosition - start) * t : targetPosition;
            // The hit is on the NavMesh: project along the tile's local up axis onto the detail
            // surface (matches the Unity 6000.0.71f1 Editor on both flat and rotated surfaces).
            if (surface.Query.ProjectToPoly(lastRef, V(end), out var onPoly).Succeeded()) end = V(onPoly);
            // On a height mesh, the end takes its height, and the distance is measured to it
            // (tests/projects/navbaked `height`).
            NavWorld.AdjustHeight(surface, lastRef, ref end);
            hit.position = end;
            hit.normal = blocked ? V(normal) : Vector3.zero;
            // Measured from the position asked for, not the start on the NavMesh.
            hit.distance = Vector3.Distance(sourcePosition, end);
            // A ray stopped where the filter excludes the polygon beyond reports that polygon's
            // area; one stopped at the NavMesh's border reports none (tests/projects/navcost).
            hit.mask = !blocked ? 1 << AreaOf(surface, lastRef) : ray.blockedRef != 0 ? 1 << AreaOf(surface, ray.blockedRef) : 0;
            hit.hit = blocked;
            return blocked;
        }

        public static bool FindClosestEdge(Vector3 sourcePosition, out NavMeshHit hit, int areaMask) =>
            FindClosestEdge(sourcePosition, out hit, AreaFilter.Of(areaMask), 0);

        public static bool FindClosestEdge(Vector3 sourcePosition, out NavMeshHit hit, NavMeshQueryFilter filter) =>
            FindClosestEdge(sourcePosition, out hit, AreaFilter.Of(filter.areaMask, filter.costs), filter.agentTypeID);

        internal static bool FindClosestEdge(Vector3 sourcePosition, out NavMeshHit hit, AreaFilter filter, int agentTypeID)
        {
            hit = default;
            var surface = NavWorld.Get(agentTypeID);
            if (!Nearest(surface, sourcePosition, AgentExtents(agentTypeID), filter, out var startRef, out var start, preferOver: true)) return false;
            var status = surface.Query.FindDistanceToWall(startRef, V(start), 1e5f, filter, out float distance, out var position, out var normal);
            if (status.Failed()) return false;
            hit.position = V(position);
            hit.normal = V(normal);
            hit.distance = distance;
            hit.mask = 1 << AreaOf(surface, startRef);
            hit.hit = true;
            return true;
        }

        public static bool CalculatePath(Vector3 sourcePosition, Vector3 targetPosition, int areaMask, NavMeshPath path) =>
            CalculatePath(sourcePosition, targetPosition, AreaFilter.Of(areaMask), 0, path);

        public static bool CalculatePath(Vector3 sourcePosition, Vector3 targetPosition, NavMeshQueryFilter filter, NavMeshPath path) =>
            CalculatePath(sourcePosition, targetPosition, AreaFilter.Of(filter.areaMask, filter.costs), filter.agentTypeID, path);

        /// <summary>A path between two positions snapped to the NavMesh: Detour's A* over the
        /// polygons (area costs), then the straight path through their portals. A target off the
        /// reachable mesh gives a partial path to the nearest reachable point.</summary>
        internal static bool CalculatePath(Vector3 sourcePosition, Vector3 targetPosition, AreaFilter filter, int agentTypeID, NavMeshPath path)
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            path.ClearCorners();
            var surface = NavWorld.Get(agentTypeID);
            if (surface == null) return false;
            var extents = AgentExtents(agentTypeID);
            if (!Nearest(surface, sourcePosition, extents, filter, out var startRef, out var start)) return false;
            if (!Nearest(surface, targetPosition, extents, filter, out var endRef, out var end)) return false;
            var query = surface.RentQuery();
            try
            {
                query.InitSlicedFindPath(startRef, endRef, V(start), V(end), filter, 0);
                query.UpdateSlicedFindPath(int.MaxValue, out _);
                return PathSearch.FinishQuery(query, start, end, endRef, path);
            }
            finally
            {
                surface.ReturnQuery(query);
            }
        }

        /// <summary>A path search, stepped by A* iterations (agents share a budget of
        /// <see cref="pathfindingIterationsPerFrame"/> per frame, as in Unity).</summary>
        internal sealed class PathSearch
        {
            [ThreadStatic] static long[] t_PolysScratch;
            [ThreadStatic] static DtStraightPath[] t_StraightScratch;

            NavWorld.Surface m_Surface;
            DtNavMeshQuery m_Query;
            AreaFilter m_Filter;
            long m_StartRef, m_EndRef;
            Vector3 m_Start, m_End;
            bool m_Done;
            internal NavMeshPath Result;
            /// <summary>Where the search starts, on the NavMesh.</summary>
            internal Vector3 Origin => m_Start;
            /// <summary>Where the search targets, on the NavMesh.</summary>
            internal Vector3 Target => m_End;
            /// <summary>The polygon the search originally targeted.</summary>
            internal long EndPolygon => m_EndRef;
            internal int AreaMask => m_Filter.Mask;
            internal int ActivationVersion;
            internal int PathStaleVersion;
            internal bool AgentFilterChanged;

            internal static PathSearch Begin(NavWorld.Surface surface, Vector3 source, Vector3 target, AreaFilter filter, int agentTypeID) =>
                Begin(surface, source, target, AgentExtents(agentTypeID), filter, agentTypeID);

            internal static PathSearch Begin(NavWorld.Surface surface, Vector3 source, Vector3 target, RcVec3f targetExtents, AreaFilter filter, int agentTypeID)
            {
                var extents = AgentExtents(agentTypeID);
                if (!Nearest(surface, source, extents, filter, out var startRef, out var start)) return null;
                if (!Nearest(surface, target, targetExtents, filter, out var endRef, out var end)) return null;
                return Begin(surface, startRef, start, endRef, end, filter);
            }

            internal static PathSearch Begin(NavWorld.Surface surface, long startRef, Vector3 start, long endRef, Vector3 end, AreaFilter filter)
            {
                var query = surface.RentQuery();
                var search = new PathSearch
                {
                    m_Surface = surface,
                    m_Query = query,
                    m_Filter = filter,
                    m_StartRef = startRef,
                    m_EndRef = endRef,
                    m_Start = start,
                    m_End = end,
                    ActivationVersion = NavWorld.LinkActivationVersion,
                    PathStaleVersion = NavWorld.PathStaleVersion,
                };
                query.InitSlicedFindPath(startRef, endRef, V(start), V(end), filter, 0);
                return search;
            }

            internal void ReleaseQuery()
            {
                if (m_Query != null)
                {
                    m_Surface?.ReturnQuery(m_Query);
                    m_Query = null;
                }
            }

            // The query and this search share the filter. Save the costs before
            // a paused query can observe another frame's changes.
            internal void SnapshotCosts(float[] buffer)
            {
                m_Filter.Costs.CopyTo(buffer, 0);
                m_Filter.Costs = buffer;
            }

            /// <summary>Runs up to the budget's iterations (taking them from it); true when done.</summary>
            internal bool Step(ref int budget)
            {
                if (m_Done) return true;
                var status = m_Query.UpdateSlicedFindPath(Math.Max(1, budget), out int done);
                budget = Math.Max(0, budget - done);
                if (status.InProgress()) return false;
                m_Done = true;
                try
                {
                    var result = new NavMeshPath();
                    if (FinishQuery(m_Query, m_Start, m_End, m_EndRef, result))
                        Result = result;
                }
                finally
                {
                    ReleaseQuery();
                }
                return true;
            }

            internal static bool FinishQuery(DtNavMeshQuery query, Vector3 start, Vector3 endPos, long endRef, NavMeshPath targetPath)
            {
                var polys = t_PolysScratch ??= new long[MaxPath];
                int count;
                var end = endPos;
                // Whether the search reached the target's polygon; if not, the reachable ground
                // polygon nearest to the target ends the path (found before finalizing, which
                // reverses the search's parent links); never an off-mesh link, which can lead
                // nowhere when its far end is not connected (measured: tests/projects/navlinks
                // snapnear).
                var pool = query.GetNodePool();
                bool complete = false;
                for (var n = pool.FindNode(endRef); n != null; n = n.next)
                {
                    if ((n.flags & (DtNodeFlags.DT_NODE_OPEN | DtNodeFlags.DT_NODE_CLOSED)) != 0)
                    {
                        complete = true;
                        break;
                    }
                }
                DtNode best = null;
                if (!complete)
                {
                    float bestDistance = float.MaxValue;
                    var mesh = query.GetAttachedNavMesh();
                    var vEnd = V(endPos);
                    int nodeCount = pool.GetNodeCount();
                    for (int i = 1; i <= nodeCount; i++)
                    {
                        var node = pool.GetNodeAtIdx(i);
                        if (node == null || node.id == 0 || (node.flags & (DtNodeFlags.DT_NODE_OPEN | DtNodeFlags.DT_NODE_CLOSED)) == 0) continue;
                        mesh.GetTileAndPolyByRefUnsafe(node.id, out _, out var nodePoly);
                        if (nodePoly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND) continue;
                        query.ClosestPointOnPoly(node.id, vEnd, out var p, out _);
                        float d = RcVec3f.DistanceSquared(p, vEnd);
                        if (d < bestDistance)
                        {
                            bestDistance = d;
                            best = node;
                        }
                    }
                }
                if (complete || best == null)
                {
                    var status = query.FinalizeSlicedFindPath(polys, out count, MaxPath);
                    if (status.Failed() || count == 0) return false;
                    complete = polys[count - 1] == endRef;
                }
                else
                {
                    query.GetPathToNode(best, polys, out count, MaxPath);
                    if (count == 0) return false;
                }
                if (!complete)
                {
                    query.ClosestPointOnPoly(polys[count - 1], V(endPos), out var closest, out _);
                    end = V(closest);
                }
                var straight = t_StraightScratch ??= new DtStraightPath[MaxPath];
                query.FindStraightPath(V(start), V(end), polys, count, straight, out int corners, MaxPath, 0);
                targetPath.m_Corners = new Vector3[corners];
                for (int i = 0; i < corners; i++) targetPath.m_Corners[i] = V(straight[i].pos);
                targetPath.m_Polygons = new long[count];
                Array.Copy(polys, targetPath.m_Polygons, count);
                targetPath.m_Status = complete ? NavMeshPathStatus.PathComplete : NavMeshPathStatus.PathPartial;
                return true;
            }
        }

        public static NavMeshTriangulation CalculateTriangulation()
        {
            var vertices = new List<Vector3>();
            var indices = new List<int>();
            var areas = new List<int>();
            foreach (var surface in NavWorld.Surfaces)
            {
                for (int i = 0; i < surface.Mesh.GetMaxTiles(); i++)
                {
                    var tile = surface.Mesh.GetTile(i);
                    if (tile?.data == null) continue;
                    var v = tile.data.verts;
                    foreach (var poly in tile.data.polys)
                    {
                        if (poly.GetPolyType() == DtPolyTypes.DT_POLYTYPE_OFFMESH_CONNECTION) continue;
                        int first = vertices.Count;
                        for (int k = 0; k < poly.vertCount; k++)
                        {
                            int vi = poly.verts[k] * 3;
                            vertices.Add(new Vector3(v[vi], v[vi + 1], v[vi + 2]));
                        }
                        for (int k = 2; k < poly.vertCount; k++)
                        {
                            indices.Add(first);
                            indices.Add(first + k - 1);
                            indices.Add(first + k);
                            areas.Add(poly.GetArea());
                        }
                    }
                }
            }
            return new NavMeshTriangulation { vertices = vertices.ToArray(), indices = indices.ToArray(), areas = areas.ToArray() };
        }

        [Obsolete("use NavMesh.CalculateTriangulation() instead.")]
        public static void Triangulate(out Vector3[] vertices, out int[] indices)
        {
            var t = CalculateTriangulation();
            vertices = t.vertices;
            indices = t.indices;
        }

        // ------------------------------------------------------------------ areas

        public static void SetAreaCost(int areaIndex, float cost)
        {
            NavMeshAreas.Ensure();
            if (areaIndex < 0 || areaIndex >= 32) return;
            // Changed area costs make the agents' paths stale (Scripting API, isPathStale).
            if (NavMeshAreas.Costs[areaIndex] != cost)
            {
                if (Compat.NavMeshAreaStalenessMeasured) AgentSystem.MarkDefaultAreaCostsStale();
                else NavWorld.MarkPathsStale();
            }
            NavMeshAreas.Costs[areaIndex] = cost;
            // "This will replace any custom area costs on all agents" (Scripting API 6000.0).
            NavMeshAgent.ReplaceAreaCost(areaIndex, cost);
        }

        public static float GetAreaCost(int areaIndex)
        {
            NavMeshAreas.Ensure();
            return areaIndex >= 0 && areaIndex < 32 ? NavMeshAreas.Costs[areaIndex] : 0f;
        }

        public static int GetAreaFromName(string areaName)
        {
            NavMeshAreas.Ensure();
            var target = areaName ?? "";
            for (int i = 0; i < 32; i++)
                if ((NavMeshAreas.Names[i] ?? "") == target) return i;
            return -1;
        }

        public static string[] GetAreaNames()
        {
            NavMeshAreas.Ensure();
            var names = new List<string>();
            foreach (var n in NavMeshAreas.Names) if (!string.IsNullOrEmpty(n)) names.Add(n);
            return names.ToArray();
        }

        [Obsolete("Use SetAreaCost instead.")]
        public static void SetLayerCost(int layer, float cost) => SetAreaCost(layer, cost);

        [Obsolete("Use GetAreaCost instead.")]
        public static float GetLayerCost(int layer) => GetAreaCost(layer);

        [Obsolete("Use GetAreaFromName instead.")]
        public static int GetNavMeshLayerFromName(string layerName) => GetAreaFromName(layerName);

        // ------------------------------------------------------------------ agent types

        public static NavMeshBuildSettings CreateSettings()
        {
            NavMeshAreas.Ensure();
            int id = 1;
            while (NavMeshAreas.Agents.Exists(a => a.Settings.agentTypeID == id)) id++;
            var settings = NavMeshBuildSettings.Default;
            settings.agentTypeID = id;
            NavMeshAreas.Agents.Add(("", settings));
            return settings;
        }

        public static void RemoveSettings(int agentTypeID)
        {
            NavMeshAreas.Ensure();
            if (agentTypeID != 0) NavMeshAreas.Agents.RemoveAll(a => a.Settings.agentTypeID == agentTypeID);
        }

        public static NavMeshBuildSettings GetSettingsByID(int agentTypeID)
        {
            NavMeshAreas.Ensure();
            foreach (var a in NavMeshAreas.Agents)
                if (a.Settings.agentTypeID == agentTypeID) return a.Settings;
            var none = new NavMeshBuildSettings();
            none.agentTypeID = -1;
            return none;
        }

        public static int GetSettingsCount()
        {
            NavMeshAreas.Ensure();
            return NavMeshAreas.Agents.Count;
        }

        public static NavMeshBuildSettings GetSettingsByIndex(int index)
        {
            NavMeshAreas.Ensure();
            if (index < 0 || index >= NavMeshAreas.Agents.Count) return GetSettingsByID(-1);
            return NavMeshAreas.Agents[index].Settings;
        }

        public static string GetSettingsNameFromID(int agentTypeID)
        {
            NavMeshAreas.Ensure();
            foreach (var a in NavMeshAreas.Agents)
                if (a.Settings.agentTypeID == agentTypeID) return a.Name;
            return null;
        }

        // ------------------------------------------------------------------ data

        public static NavMeshDataInstance AddNavMeshData(NavMeshData navMeshData) =>
            new NavMeshDataInstance { id = AddNavMeshDataInternal(navMeshData) };

        public static NavMeshDataInstance AddNavMeshData(NavMeshData navMeshData, Vector3 position, Quaternion rotation) =>
            new NavMeshDataInstance { id = AddNavMeshDataTransformedInternal(navMeshData, position, rotation) };

        public static void RemoveNavMeshData(NavMeshDataInstance handle) => RemoveNavMeshDataInternal(handle.id);

        public static void RemoveAllNavMeshData() => NavWorld.RemoveAllData();

        internal static bool IsValidNavMeshDataHandle(int handle) => NavWorld.FindData(handle) != null;

        internal static bool IsValidLinkHandle(int handle) => NavWorld.FindLink(handle) != null;

        internal static Object InternalGetOwner(int dataID) => NavWorld.FindData(dataID) is NavWorld.DataInstance d ? ObjectRegistry.FindById(d.Owner) : null;

        internal static bool InternalSetOwner(int dataID, int ownerID)
        {
            var d = NavWorld.FindData(dataID);
            if (d == null) return false;
            d.Owner = ownerID;
            return true;
        }

        internal static Object InternalGetLinkOwner(int linkID) => NavWorld.FindLink(linkID) is NavWorld.LinkInstance l ? ObjectRegistry.FindById(l.Owner) : null;

        internal static bool InternalSetLinkOwner(int linkID, int ownerID)
        {
            var l = NavWorld.FindLink(linkID);
            if (l == null) return false;
            l.Owner = ownerID;
            return true;
        }

        internal static int AddNavMeshDataInternal(NavMeshData navMeshData)
        {
            if (navMeshData == null) throw new ArgumentNullException(nameof(navMeshData));
            return NavWorld.AddData(navMeshData, navMeshData.position, navMeshData.rotation);
        }

        internal static int AddNavMeshDataTransformedInternal(NavMeshData navMeshData, Vector3 position, Quaternion rotation)
        {
            if (navMeshData == null) throw new ArgumentNullException(nameof(navMeshData));
            return NavWorld.AddData(navMeshData, position, rotation);
        }

        internal static void RemoveNavMeshDataInternal(int handle) => NavWorld.RemoveData(handle);

        // ------------------------------------------------------------------ links

        public static NavMeshLinkInstance AddLink(NavMeshLinkData link) =>
            new NavMeshLinkInstance { id = AddLinkInternal(link, Vector3.zero, Quaternion.identity) };

        public static NavMeshLinkInstance AddLink(NavMeshLinkData link, Vector3 position, Quaternion rotation) =>
            new NavMeshLinkInstance { id = AddLinkInternal(link, position, rotation) };

        public static void RemoveLink(NavMeshLinkInstance handle) => RemoveLinkInternal(handle.id);

        public static bool IsLinkActive(NavMeshLinkInstance handle) => IsOffMeshConnectionActive(handle.id);

        public static void SetLinkActive(NavMeshLinkInstance handle, bool value) => SetOffMeshConnectionActive(handle.id, value);

        public static bool IsLinkOccupied(NavMeshLinkInstance handle) => IsOffMeshConnectionOccupied(handle.id);

        public static bool IsLinkValid(NavMeshLinkInstance handle) => IsValidLinkHandle(handle.id);

        public static Object GetLinkOwner(NavMeshLinkInstance handle) => InternalGetLinkOwner(handle.id);

        public static void SetLinkOwner(NavMeshLinkInstance handle, Object owner)
        {
            int ownerID = owner != null ? owner.GetInstanceID() : 0;
            if (!InternalSetLinkOwner(handle.id, ownerID))
                Debug.LogError("Cannot set 'owner' on an invalid NavMeshLinkInstance");
        }

        // A link enabled or disabled makes the agents' paths stale (Scripting API, isPathStale);
        // the link components enable and disable by adding and removing their link.
        internal static int AddLinkInternal(NavMeshLinkData link, Vector3 position, Quaternion rotation)
        {
            NavWorld.MarkPathsStale();
            return NavWorld.AddLink(link, position, rotation);
        }

        internal static void RemoveLinkInternal(int handle)
        {
            if (NavWorld.FindLink(handle) == null) return;
            NavWorld.MarkPathsStale();
            NavWorld.RemoveLink(handle);
        }

        internal static bool IsOffMeshConnectionOccupied(int handle) => NavMeshAgent.LinkOccupied(handle);

        internal static bool IsOffMeshConnectionActive(int linkHandle) => NavWorld.FindLink(linkHandle)?.Active ?? false;

        internal static void SetOffMeshConnectionActive(int linkHandle, bool activated)
        {
            var link = NavWorld.FindLink(linkHandle);
            if (link == null || link.Active == activated) return;
            NavWorld.SetLinkActive(link, activated);
        }

        [Obsolete("AddOffMeshLinks has no effect and is deprecated.")]
        [Unbound.EditorFaithful("obsolete: has no effect in Unity either")]
        public static void AddOffMeshLinks() { }

        [Obsolete("RestoreNavMesh has no effect and is deprecated.")]
        [Unbound.EditorFaithful("obsolete: has no effect in Unity either")]
        public static void RestoreNavMesh() { }
    }
}
