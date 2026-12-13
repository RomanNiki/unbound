/*
Copyright (c) 2009-2010 Mikko Mononen memon@inside.org
recast4j copyright (c) 2015-2019 Piotr Piastucki piotr@jtilia.org
DotRecast Copyright (c) 2023-2024 Choi Ikpil ikpil@naver.com

This software is provided 'as-is', without any express or implied
warranty.  In no event will the authors be held liable for any damages
arising from the use of this software.
Permission is granted to anyone to use this software for any purpose,
including commercial applications, and to alter it and redistribute it
freely, subject to the following restrictions:
1. The origin of this software must not be misrepresented; you must not
 claim that you wrote the original software. If you use this software
 in a product, an acknowledgment in the product documentation would be
 appreciated but is not required.
2. Altered source versions must be plainly marked as such, and must not be
 misrepresented as being the original software.
3. This notice may not be removed or altered from any source distribution.
*/

using System;
using System.Collections.Generic;
using System.Diagnostics;
using DotRecast.Core;
using DotRecast.Core.Numerics;


namespace DotRecast.Detour.Crowd
{
    /// Represents a dynamic polygon corridor used to plan agent movement.
    /// @ingroup crowd, detour
    internal class DtPathCorridor
    {
        private RcVec3f m_pos;
        private RcVec3f m_target;

        private long[] m_path;
        private int m_npath;
        private int m_maxPath;

        /// Unbound: a move that leaves the corridor's first polygons joins the polygon it reaches to
        /// the furthest corridor polygon it borders (DtPathUtils.JoinMovedStartToNeighbour); selected
        /// by the runtime compatibility profile.
        public bool joinMovedStart;

        /**
        @class dtPathCorridor
        @par

        The corridor is loaded with a path, usually obtained from a #dtNavMeshQuery::findPath() query. The corridor
        is then used to plan local movement, with the corridor automatically updating as needed to deal with inaccurate
        agent locomotion.

        Example of a common use case:

        -# Construct the corridor object and call #init() to allocate its path buffer.
        -# Obtain a path from a #dtNavMeshQuery object.
        -# Use #reset() to set the agent's current position. (At the beginning of the path.)
        -# Use #setCorridor() to load the path and target.
        -# Use #findCorners() to plan movement. (This handles dynamic path straightening.)
        -# Use #movePosition() to feed agent movement back into the corridor. (The corridor will automatically adjust as needed.)
        -# If the target is moving, use #moveTargetPosition() to update the end of the corridor.
           (The corridor will automatically adjust as needed.)
        -# Repeat the previous 3 steps to continue to move the agent.

        The corridor position and target are always constrained to the navigation mesh.

        One of the difficulties in maintaining a path is that floating point errors, locomotion inaccuracies, and/or local
        steering can result in the agent crossing the boundary of the path corridor, temporarily invalidating the path.
        This class uses local mesh queries to detect and update the corridor as needed to handle these types of issues.

        The fact that local mesh queries are used to move the position and target locations results in two beahviors that
        need to be considered:

        Every time a move function is used there is a chance that the path will become non-optimial. Basically, the further
        the target is moved from its original location, and the further the position is moved outside the original corridor,
        the more likely the path will become non-optimal. This issue can be addressed by periodically running the
        #optimizePathTopology() and #optimizePathVisibility() methods.

        All local mesh queries have distance limitations. (Review the #dtNavMeshQuery methods for details.) So the most accurate
        use case is to move the position and target in small increments. If a large increment is used, then the corridor
        may not be able to accurately find the new location.  Because of this limiation, if a position is moved in a large
        increment, then compare the desired and resulting polygon references. If the two do not match, then path replanning
        may be needed.  E.g. If you move the target, check #getLastPoly() to see if it is the expected polygon.
        */
        public DtPathCorridor()
        {
        }

        /// @par
        ///
        /// @warning Cannot be called more than once.
        /// Allocates the corridor's path buffer. 
        ///  @param[in]		maxPath		The maximum path size the corridor can handle.
        /// @return True if the initialization succeeded.
        public bool Init(int maxPath)
        {
            m_path = new long[maxPath];
            m_npath = 0;
            m_maxPath = maxPath;
            return true;
        }

        /// @par
        ///
        /// Essentially, the corridor is set of one polygon in size with the target
        /// equal to the position.
        /// 
        /// Resets the path corridor to the specified position.
        ///  @param[in]		ref		The polygon reference containing the position.
        ///  @param[in]		pos		The new position in the corridor. [(x, y, z)]
        public void Reset(long refs, RcVec3f pos)
        {
            m_pos = pos;
            m_target = pos;
            m_path[0] = refs;
            m_npath = 1;
        }

        /// <summary>Unbound: how near (in the ground plane) a leading corner counts as reached, in
        /// metres (Detour's; also Unity's reported corners and path end).</summary>
        public const float MIN_TARGET_DIST = 0.01f;

        /**
        @par

        This is the function used to plan local movement within the corridor. One or more corners can be
        detected in order to plan movement. It performs essentially the same function as #dtNavMeshQuery::findStraightPath.

        Due to internal optimizations, the maximum number of corners returned will be (@p maxCorners - 1)
        For example: If the buffers are sized to hold 10 corners, the function will never return more than 9 corners.
        So if 10 corners are needed, the buffers should be sized for 11 corners.

        If the target is within range, it will be the last corner and have a polygon reference id of zero.
        */
        /// Finds the corners in the corridor from the position toward the target. (The straightened path.)
        ///  @param[out]	cornerVerts		The corner vertices. [(x, y, z) * cornerCount] [Size: <= maxCorners]
        ///  @param[out]	cornerFlags		The flag for each corner. [(flag) * cornerCount] [Size: <= maxCorners]
        ///  @param[out]	cornerPolys		The polygon reference for each corner. [(polyRef) * cornerCount] 
        ///  								[Size: <= @p maxCorners]
        ///  @param[in]		maxCorners		The maximum number of corners the buffers can hold.
        ///  @param[in]		navquery		The query object used to build the corridor.
        ///  @param[in]		filter			The filter to apply to the operation.
        /// @return The number of corners returned in the corner buffers. [0 <= value <= @p maxCorners]
        public int FindCorners(Span<DtStraightPath> corners, int maxCorners, DtNavMeshQuery navquery, IDtQueryFilter filter)
        {
            int ncorners = 0;
            navquery.FindStraightPath(m_pos, m_target, m_path, m_npath, corners, out ncorners, maxCorners, 0);

            // Prune points in the beginning of the path which are too close (in the polygon's surface plane).
            var frame = m_npath > 0 ? navquery.MovedGroundSurfaceOf(m_path[0]) : null;
            var localPos = frame != null ? frame.ToLocal(m_pos) : m_pos;
            while (0 < ncorners)
            {
                // Unbound: the path's end stays however close (Unity's agents steer to it until a
                // step passes it; measured).
                var cornerPos = frame != null ? frame.ToLocal(corners[0].pos) : corners[0].pos;
                if ((corners[0].flags & DtStraightPathFlags.DT_STRAIGHTPATH_OFFMESH_CONNECTION) != 0 ||
                    (corners[0].flags & DtStraightPathFlags.DT_STRAIGHTPATH_END) != 0 ||
                    RcVec.Dist2DSqr(cornerPos, localPos) > RcMath.Sqr(MIN_TARGET_DIST))
                {
                    break;
                }

                ncorners--;
                if (0 < ncorners)
                {
                    RcSpans.Move(corners, 1, 0, 3);
                }
            }


            // Prune points after an off-mesh connection.
            for (int i = 0; i < ncorners; ++i)
            {
                if ((corners[i].flags & DtStraightPathFlags.DT_STRAIGHTPATH_OFFMESH_CONNECTION) != 0)
                {
                    ncorners = i + 1;
                    break;
                }
            }


            return ncorners;
        }

        // Unbound: Unity's constants of the corridor optimizations. Measured through their effect
        // (tests/projects/navpath `replan.*`): the cost comparison (water at 1 and 10), that a
        // search on a floor of many polygons is not used (8 iterations), a corner found again from
        // where the agent stands. Not separately measured: the 1 cm nearest corner, the least
        // cost of 1, the 32 polygons a shortcut ray keeps, the 8 polygons a search keeps, and that
        // a shortcut has no range limit (the probes' corners are at most about 13 m away).

        /// Unbound: the nearest a corner may be for the agent to shortcut towards it (1 cm, in 3D).
        private const float MinShortcutDistanceSqr = 1e-4f;

        /// Unbound: the least cost of the straight way to the second corner that the agent shortcuts
        /// towards.
        private const float MinShortcutCost = 1f;

        /// Unbound: the most polygons a shortcut ray takes into the corridor.
        private const int MaxShortcutPolys = 32;

        /// Unbound: the most polygons a topology search puts at the start of the corridor.
        public const int MaxTopologyPolys = 8;

        /// Unbound: Unity's agents shortcut their corridor at every update, once they have found its
        /// corners (matches the Unity 6000.0.71f1 Editor, tests/projects/navpath `place.moved` walk):
        /// with one corner, towards it; with more, towards the second, when the straight way to it
        /// costs at least <see cref="MinShortcutCost"/> and less than the way through the first. When
        /// the ray from the agent reaches the point, the polygons it crosses replace the corridor's
        /// start up to the last of them the corridor holds. The corners are not found again. No range
        /// limit (Detour's pathOptimizationRange is not used).
        ///  @param[in]		corners		The corners found this update.
        ///  @param[in]		ncorners	Their number.
        ///  @param[in]		navquery	The query object used to build the corridor.
        ///  @param[in]		filter		The agent's filter (its area mask and costs).
        public void OptimizePathVisibility(ReadOnlySpan<DtStraightPath> corners, int ncorners, DtNavMeshQuery navquery, IDtQueryFilter filter)
        {
            if (ncorners == 0 || m_npath == 0)
            {
                return;
            }

            RcVec3f target = corners[ncorners == 1 ? 0 : 1].pos;
            if (RcVec3f.DistanceSquared(m_pos, target) < MinShortcutDistanceSqr)
            {
                return;
            }

            if (ncorners > 1)
            {
                float direct = StraightCost(navquery, m_path[0], m_pos, target, filter);
                if (direct < MinShortcutCost)
                {
                    return;
                }

                float around = StraightCost(navquery, m_path[0], m_pos, corners[0].pos, filter)
                               + StraightCost(navquery, corners[0].refs, corners[0].pos, target, filter);
                if (direct >= around)
                {
                    return;
                }
            }

            Span<long> res = stackalloc long[MaxShortcutPolys];
            var status = navquery.Raycast(m_path[0], m_pos, target, filter, out var t, out var _, res, out var nres, MaxShortcutPolys);
            if (status.Succeeded() && nres > 1 && t > 0.99f)
            {
                m_npath = DtPathUtils.MergeCorridorStartShortcut(m_path, m_npath, m_maxPath, res, nres);
            }
        }

        /// Unbound: the cost of the straight ray from <paramref name="from"/> towards
        /// <paramref name="to"/> over the NavMesh, up to where it stops (zero when it cannot be cast).
        private static float StraightCost(DtNavMeshQuery navquery, long startRef, RcVec3f from, RcVec3f to, IDtQueryFilter filter)
        {
            var hit = new DtRaycastHit();
            var status = navquery.Raycast(startRef, from, to, filter, DtRaycastOptions.UNBOUND_RAYCAST_STRAIGHT_COSTS, ref hit, 0);
            return status.Succeeded() ? hit.pathCost : 0f;
        }

        /// Unbound: Unity's re-search of the corridor's start (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/navpath `place.moved` walk): a path search from the corridor's first polygon
        /// to its last, given <paramref name="maxIterations"/> iterations, which is used only when it
        /// ends within them (it reached the last polygon or ran out of polygons); its way to the
        /// farthest corridor polygon it reached (its first <see cref="MaxTopologyPolys"/> polygons)
        /// then replaces the corridor's start.
        ///  @param[in]		navquery		The query object used to build the corridor.
        ///  @param[in]		filter			The agent's filter (its area mask and costs).
        ///  @param[in]		maxIterations	The search's iterations.
        /// @return True when the corridor's start was searched again.
        public bool OptimizePathTopology(DtNavMeshQuery navquery, IDtQueryFilter filter, int maxIterations)
        {
            if (m_npath < 3)
            {
                return false;
            }

            var status = navquery.InitSlicedFindPath(m_path[0], m_path[m_npath - 1], m_pos, m_target, filter, 0);
            if (status.Failed())
            {
                return false;
            }

            status = navquery.UpdateSlicedFindPath(maxIterations, out var _);
            if (!status.Succeeded())
            {
                return false;
            }

            Span<long> res = stackalloc long[MaxTopologyPolys];
            status = navquery.FinalizeSlicedFindPathPartial(m_path, m_npath, res, out var nres, MaxTopologyPolys);
            if (status.Succeeded() && nres > 0)
            {
                m_npath = DtPathUtils.MergeCorridorStartShortcut(m_path, m_npath, m_maxPath, res, nres);
                return true;
            }

            return false;
        }

        public bool MoveOverOffmeshConnection(long offMeshConRef, Span<long> refs, ref RcVec3f startPos, ref RcVec3f endPos, DtNavMeshQuery navquery) =>
            MoveOverOffmeshConnection(offMeshConRef, refs, m_pos, ref startPos, ref endPos, out _, navquery);

        /// Unbound: also gives the connection's own end point (<paramref name="linkEnd"/>); a wide
        /// connection is crossed from where <paramref name="agentPos"/> lies along it.
        public bool MoveOverOffmeshConnection(long offMeshConRef, Span<long> refs, RcVec3f agentPos, ref RcVec3f startPos, ref RcVec3f endPos, out RcVec3f linkEnd, DtNavMeshQuery navquery)
        {
            linkEnd = default;
            // Advance the path up to and over the off-mesh connection.
            long prevRef = 0, polyRef = m_path[0];
            int npos = 0;
            while (npos < m_npath && polyRef != offMeshConRef)
            {
                prevRef = polyRef;
                polyRef = m_path[npos];
                npos++;
            }

            if (npos == m_npath)
            {
                // Could not find offMeshConRef
                return false;
            }

            // Prune path
            for (int i = npos; i < m_npath; ++i)
                m_path[i-npos] = m_path[i];
            m_npath -= npos;

            refs[0] = prevRef;
            refs[1] = polyRef;

            DtNavMesh nav = navquery.GetAttachedNavMesh();
            RcDebug.Assert(null != nav);
            
            var startEnd = nav.GetOffMeshConnectionPolyEndPoints(refs[0], refs[1], m_npath > 0 ? m_path[0] : 0, agentPos, ref startPos, ref endPos, out linkEnd);
            if (startEnd.Succeeded())
            {
                m_pos = endPos;
                return true;
            }

            return false;
        }

        /**
        @par

        Behavior:

        - The movement is constrained to the surface of the navigation mesh.
        - The corridor is automatically adjusted (shorted or lengthened) in order to remain valid.
        - The new position will be located in the adjusted corridor's first polygon.

        The expected use case is that the desired position will be 'near' the current corridor. What is considered 'near'
        depends on local polygon density, query search half extents, etc.

        The resulting position will differ from the desired position if the desired position is not on the navigation mesh,
        or it can't be reached using a local search.
        */
        /// Moves the position from the current location to the desired location, adjusting the corridor 
        /// as needed to reflect the change.
        ///  @param[in]		npos		The desired new position. [(x, y, z)]
        ///  @param[in]		navquery	The query object used to build the corridor.
        ///  @param[in]		filter		The filter to apply to the operation.
        /// @return Returns true if move succeeded.
        public bool MovePosition(RcVec3f npos, DtNavMeshQuery navquery, IDtQueryFilter filter)
        {
            // Move along navmesh and update new position.
            const int MAX_VISITED = 16;
            Span<long> visited = stackalloc long[MAX_VISITED];
            var status = navquery.MoveAlongSurface(m_path[0], m_pos, npos, filter, out var result, visited, out var nvisited, MAX_VISITED);
            if (status.Succeeded())
            {
                m_npath = DtPathUtils.MergeCorridorStartMoved(m_path, m_npath, m_maxPath, visited, nvisited, out int prepended);
                if (joinMovedStart)
                    m_npath = DtPathUtils.JoinMovedStartToNeighbour(navquery.GetAttachedNavMesh(), m_path, m_npath, prepended);

                // Adjust the position to stay on top of the navmesh along the polygon's local up axis.
                m_pos = result;
                if (navquery.ProjectToPoly(m_path[0], result, out var projected).Succeeded())
                {
                    m_pos = projected;
                }

                return true;
            }

            return false;
        }

        /**
        @par

        Behavior:

        - The movement is constrained to the surface of the navigation mesh.
        - The corridor is automatically adjusted (shorted or lengthened) in order to remain valid.
        - The new target will be located in the adjusted corridor's last polygon.

        The expected use case is that the desired target will be 'near' the current corridor. What is considered 'near' depends on local polygon density, query search half extents, etc.

        The resulting target will differ from the desired target if the desired target is not on the navigation mesh, or it can't be reached using a local search.
        */
        /// Moves the target from the curent location to the desired location, adjusting the corridor
        /// as needed to reflect the change. 
        ///  @param[in]		npos		The desired new target position. [(x, y, z)]
        ///  @param[in]		navquery	The query object used to build the corridor.
        ///  @param[in]		filter		The filter to apply to the operation.
        /// @return Returns true if move succeeded.
        public bool MoveTargetPosition(RcVec3f npos, DtNavMeshQuery navquery, IDtQueryFilter filter)
        {
            // Move along navmesh and update new position.
            const int MAX_VISITED = 16;
            Span<long> visited = stackalloc long[MAX_VISITED];
            int nvisited = 0;
            var status = navquery.MoveAlongSurface(m_path[^1], m_target, npos, filter, out var result, visited, out nvisited, MAX_VISITED);
            if (status.Succeeded())
            {
                m_npath = DtPathUtils.MergeCorridorEndMoved(m_path, m_npath, m_maxPath, visited, nvisited);

                // TODO: should we do that?
                // Adjust the position to stay on top of the navmesh.
                /*
                 * float h = m_target.y; navquery->GetPolyHeight(m_path[m_npath-1],
                 * result, &h); result.y = h;
                 */
                m_target = result;
                return true;
            }

            return false;
        }

        /// @par
        ///
        /// The current corridor position is expected to be within the first polygon in the path. The target 
        /// is expected to be in the last polygon. 
        /// 
        /// @warning The size of the path must not exceed the size of corridor's path buffer set during #init().
        /// Loads a new path and target into the corridor.
        ///  @param[in]		target		The target location within the last polygon of the path. [(x, y, z)]
        ///  @param[in]		path		The path corridor. [(polyRef) * @p npolys]
        ///  @param[in]		npath		The number of polygons in the path.
        public void SetCorridor(RcVec3f target, Span<long> path, int npath)
        {
            m_target = target;
            RcSpans.Copy<long>(path, 0, m_path, 0, npath);
            m_npath = npath;
        }

        public void FixPathStart(long safeRef, RcVec3f safePos)
        {
            m_pos = safePos;
            if (m_npath < 3 && m_npath > 0)
            {
                m_path[0] = safeRef;
                m_path[1] = 0;
                m_path[2] = m_path[m_npath-1];
                m_npath = 3;
            }
            else
            {
                m_path[0] = safeRef;
                m_path[1] = 0;
                m_npath = 2;
            }
        }

        public bool TrimInvalidPath(long safeRef, float[] safePos, DtNavMeshQuery navquery, IDtQueryFilter filter)
        {
            // Keep valid path as far as possible.
            int n = 0;
            while (n < m_npath && navquery.IsValidPolyRef(m_path[n], filter))
            {
                n++;
            }

            if (m_npath == n)
            {
                // All valid, no need to fix.
                return true;
            }
            else if (n == 0)
            {
                // The first polyref is bad, use current safe values.
                m_pos = safePos.ToVec3();
                m_path[0] = safeRef;
                m_npath = 1;
            }
            else if (n < m_npath)
            {
                // The path is partially usable.
                m_npath = n;
            }

            // Clamp target pos to last poly
            RcVec3f tgt = m_target;
            navquery.ClosestPointOnPolyBoundary(m_path[m_npath - 1], tgt, out m_target);
            return true;
        }

        /// @par
        ///
        /// The path can be invalidated if there are structural changes to the underlying navigation mesh, or the state of 
        /// a polygon within the path changes resulting in it being filtered out. (E.g. An exclusion or inclusion flag changes.)
        /// Checks the current corridor path to see if its polygon references remain valid.
        /// 
        ///  @param[in]		maxLookAhead	The number of polygons from the beginning of the corridor to search.
        ///  @param[in]		navquery		The query object used to build the corridor.
        ///  @param[in]		filter			The filter to apply to the operation.	
        public bool IsValid(int maxLookAhead, DtNavMeshQuery navquery, IDtQueryFilter filter)
        {
            // Check that all polygons still pass query filter.
            int n = Math.Min(m_npath, maxLookAhead);
            for (int i = 0; i < n; ++i)
            {
                if (!navquery.IsValidPolyRef(m_path[i], filter))
                {
                    return false;
                }
            }

            return true;
        }

        /// Gets the current position within the corridor. (In the first polygon.)
        /// @return The current position within the corridor.
        public RcVec3f GetPos()
        {
            return m_pos;
        }

        /// Gets the current target within the corridor. (In the last polygon.)
        /// @return The current target within the corridor.
        public RcVec3f GetTarget()
        {
            return m_target;
        }

        /// The polygon reference id of the first polygon in the corridor, the polygon containing the position.
        /// @return The polygon reference id of the first polygon in the corridor. (Or zero if there is no path.)
        public long GetFirstPoly()
        {
            return 0 == m_npath ? 0 : m_path[0];
        }

        /// The polygon reference id of the last polygon in the corridor, the polygon containing the target.
        /// @return The polygon reference id of the last polygon in the corridor. (Or zero if there is no path.)
        public long GetLastPoly()
        {
            return 0 == m_npath ? 0 : m_path[m_npath - 1];
        }

        /// The corridor's path.
        /// @return The corridor's path. [(polyRef) * #getPathCount()]
        public Span<long> GetPath()
        {
            return m_path;
        }

        /// The number of polygons in the current corridor path.
        /// @return The number of polygons in the current corridor path.
        public int GetPathCount()
        {
            return m_npath;
        }
    }
}