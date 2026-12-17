using System;
using System.Collections.Generic;
using DotRecast.Core;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Recast;
using Unbound.Runtime;

namespace UnityEngine.AI
{
    /// <summary>
    /// Builds NavMeshData from sources with Recast, tile by tile on Unity's grid (tiles of
    /// <c>tileSize</c> voxels from the data's origin). The voxels are the agent's (cell size the
    /// voxel size, cell height half of it); the heightfield's floor is the sources' lowest point;
    /// spans snap their tops to the cell above the surface (as Unity does, measured); walkable
    /// spans erode by the agent radius; regions are partitioned monotonically; polygons have up to
    /// six vertices.
    /// </summary>
    public static partial class NavMeshBuilder
    {
        // ------------------------------------------------------------------ collecting sources

        public static void CollectSources(Bounds includedWorldBounds, int includedLayerMask, NavMeshCollectGeometry geometry, int defaultArea,
            List<NavMeshBuildMarkup> markups, List<NavMeshBuildSource> results) =>
            CollectSources(includedWorldBounds, includedLayerMask, geometry, defaultArea, false, markups, false, results);

        public static void CollectSources(Bounds includedWorldBounds, int includedLayerMask, NavMeshCollectGeometry geometry, int defaultArea,
            bool generateLinksByDefault, List<NavMeshBuildMarkup> markups, bool includeOnlyMarkedObjects, List<NavMeshBuildSource> results)
        {
            if (markups == null) throw new ArgumentNullException(nameof(markups));
            if (results == null) throw new ArgumentNullException(nameof(results));
            results.Clear();
            foreach (var go in AllGameObjects(null))
                Collect(go, includedLayerMask, geometry, defaultArea, generateLinksByDefault, markups, includeOnlyMarkedObjects, results, includedWorldBounds);
        }

        public static void CollectSources(Transform root, int includedLayerMask, NavMeshCollectGeometry geometry, int defaultArea,
            List<NavMeshBuildMarkup> markups, List<NavMeshBuildSource> results) =>
            CollectSources(root, includedLayerMask, geometry, defaultArea, false, markups, false, results);

        public static void CollectSources(Transform root, int includedLayerMask, NavMeshCollectGeometry geometry, int defaultArea,
            bool generateLinksByDefault, List<NavMeshBuildMarkup> markups, bool includeOnlyMarkedObjects, List<NavMeshBuildSource> results)
        {
            if (markups == null) throw new ArgumentNullException(nameof(markups));
            if (results == null) throw new ArgumentNullException(nameof(results));
            results.Clear();
            foreach (var go in AllGameObjects(root))
                Collect(go, includedLayerMask, geometry, defaultArea, generateLinksByDefault, markups, includeOnlyMarkedObjects, results, null);
        }

        /// <summary>CollectSources limited to the objects of one scene (an Editor stage's), as
        /// NavMeshEditorHelpers.CollectSourcesInStage asks.</summary>
        internal static void CollectSourcesInScene(Bounds? includedWorldBounds, Transform root, int includedLayerMask, NavMeshCollectGeometry geometry,
            int defaultArea, bool generateLinksByDefault, List<NavMeshBuildMarkup> markups, bool includeOnlyMarkedObjects,
            SceneManagement.Scene scene, List<NavMeshBuildSource> results)
        {
            if (markups == null) throw new ArgumentNullException(nameof(markups));
            if (results == null) throw new ArgumentNullException(nameof(results));
            results.Clear();
            foreach (var go in AllGameObjects(root))
                if (go.scene == scene)
                    Collect(go, includedLayerMask, geometry, defaultArea, generateLinksByDefault, markups, includeOnlyMarkedObjects, results, includedWorldBounds);
        }

        static IEnumerable<GameObject> AllGameObjects(Transform root)
        {
            if (root != null)
            {
                foreach (var t in root.GetComponentsInChildren<Transform>(false)) yield return t.gameObject;
                yield break;
            }
            foreach (var go in Object.FindObjectsByType<GameObject>(FindObjectsInactive.Exclude, FindObjectsSortMode.InstanceID))
                yield return go;
        }

        /// <summary>The markup that applies to an object: its own, else the nearest ancestor's that
        /// applies to children.</summary>
        static NavMeshBuildMarkup? MarkupOf(GameObject go, List<NavMeshBuildMarkup> markups)
        {
            for (var t = go.transform; t != null; t = t.parent)
                foreach (var m in markups)
                    if (m.root == t && (t == go.transform || m.applyToChildren)) return m;
            return null;
        }

        static void Collect(GameObject go, int layerMask, NavMeshCollectGeometry geometry, int defaultArea, bool generateLinks,
            List<NavMeshBuildMarkup> markups, bool onlyMarked, List<NavMeshBuildSource> results, Bounds? bounds)
        {
            if (!go.activeInHierarchy || (layerMask & (1 << go.layer)) == 0) return;
            var markup = MarkupOf(go, markups);
            if (onlyMarked && markup == null) return;
            if (markup is NavMeshBuildMarkup ignore && ignore.overrideIgnore && ignore.ignoreFromBuild) return;
            int area = markup is NavMeshBuildMarkup m && m.overrideArea ? m.area : defaultArea;
            bool links = markup is NavMeshBuildMarkup l && l.overrideGenerateLinks ? l.generateLinks : generateLinks;
            void Add(NavMeshBuildSource source, Bounds worldBounds)
            {
                if (bounds.HasValue && !bounds.Value.Intersects(worldBounds)) return;
                source.area = area;
                source.generateLinks = links;
                results.Add(source);
            }
            if (geometry == NavMeshCollectGeometry.RenderMeshes)
            {
                var filter = go.GetComponent<MeshFilter>();
                var renderer = go.GetComponent<MeshRenderer>();
                if (filter != null && filter.sharedMesh != null && renderer != null && renderer.enabled)
                    Add(new NavMeshBuildSource { shape = NavMeshBuildSourceShape.Mesh, sourceObject = filter.sharedMesh, transform = go.transform.localToWorldMatrix, component = filter }, renderer.bounds);
                var terrain = go.GetComponent<Terrain>();
                if (terrain != null && terrain.enabled && terrain.terrainData != null)
                {
                    var td = terrain.terrainData;
                    var tb = td.bounds;
                    tb.center += go.transform.position;
                    Add(new NavMeshBuildSource { shape = NavMeshBuildSourceShape.Terrain, sourceObject = td, transform = Matrix4x4.Translate(go.transform.position), size = td.size, component = terrain }, tb);
                }
                return;
            }
            foreach (var collider in go.GetComponents<Collider>())
            {
                if (!collider.enabled || collider.isTrigger) continue;
                var world = go.transform.localToWorldMatrix;
                switch (collider)
                {
                    case BoxCollider box:
                        Add(new NavMeshBuildSource { shape = NavMeshBuildSourceShape.Box, size = box.size, transform = world * Matrix4x4.Translate(box.center), component = box }, box.bounds);
                        break;
                    case SphereCollider sphere:
                        Add(new NavMeshBuildSource { shape = NavMeshBuildSourceShape.Sphere, size = Vector3.one * sphere.radius * 2f, transform = world * Matrix4x4.Translate(sphere.center), component = sphere }, sphere.bounds);
                        break;
                    case CapsuleCollider capsule:
                    {
                        var size = new Vector3(capsule.radius * 2f, capsule.height, capsule.radius * 2f);
                        var axis = capsule.direction == 0 ? Quaternion.Euler(0, 0, 90) : capsule.direction == 2 ? Quaternion.Euler(90, 0, 0) : Quaternion.identity;
                        Add(new NavMeshBuildSource { shape = NavMeshBuildSourceShape.Capsule, size = size, transform = world * Matrix4x4.TRS(capsule.center, axis, Vector3.one), component = capsule }, capsule.bounds);
                        break;
                    }
                    case MeshCollider meshCollider when meshCollider.sharedMesh != null:
                        Add(new NavMeshBuildSource { shape = NavMeshBuildSourceShape.Mesh, sourceObject = meshCollider.sharedMesh, transform = world, component = meshCollider }, meshCollider.bounds);
                        break;
                    case TerrainCollider tc when tc.terrainData != null:
                    {
                        var td = tc.terrainData;
                        var tb = td.bounds;
                        tb.center += go.transform.position;
                        Add(new NavMeshBuildSource { shape = NavMeshBuildSourceShape.Terrain, sourceObject = td, transform = Matrix4x4.Translate(go.transform.position), size = td.size, component = tc }, tb);
                        break;
                    }
                }
            }
        }

        // ------------------------------------------------------------------ building

        public static NavMeshData BuildNavMeshData(NavMeshBuildSettings buildSettings, List<NavMeshBuildSource> sources, Bounds localBounds, Vector3 position, Quaternion rotation)
        {
            if (sources == null) throw new ArgumentNullException(nameof(sources));
            // A new data has the settings it is built with, also when the build preserves tiles
            // (Unity 6000.0.71f1: tests/projects/navheight `preserve.small.build` uses its tile size).
            var data = new NavMeshData(buildSettings.agentTypeID) { position = position, rotation = rotation, m_Settings = buildSettings };
            UpdateNavMeshData(data, buildSettings, sources, localBounds);
            return data;
        }

        public static bool UpdateNavMeshData(NavMeshData data, NavMeshBuildSettings buildSettings, List<NavMeshBuildSource> sources, Bounds localBounds)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            if (sources == null) throw new ArgumentNullException(nameof(sources));
            // A preserving update builds with the data's settings (see NavMeshRecast.Preserving).
            var effective = buildSettings.preserveTilesOutsideBounds ? NavMeshRecast.Preserving(data.m_Settings, buildSettings) : buildSettings;
            var report = effective.ValidationReport(localBounds);
            if (report.Length > 0)
            {
                foreach (var line in report) Debug.LogError("NavMesh build: " + line);
                return false;
            }
            bool rebuilt = NavMeshRecast.Build(data, buildSettings, sources, localBounds);
            NavWorld.DataChanged(data);
            if (rebuilt && buildSettings.preserveTilesOutsideBounds) NavWorld.GeneratedLinksRemoved(data);
            return true;
        }

        /// <summary>Builds at once; the operation completes on the next frame.</summary>
        public static AsyncOperation UpdateNavMeshDataAsync(NavMeshData data, NavMeshBuildSettings buildSettings, List<NavMeshBuildSource> sources, Bounds localBounds)
        {
            UpdateNavMeshData(data, buildSettings, sources, localBounds);
            var op = new AsyncOperation();
            AsyncOperations.CompleteNextFrame(op);
            return op;
        }

        [Unbound.EditorFaithful("UpdateNavMeshDataAsync builds at once, so there is never a build left to cancel")]
        public static void Cancel(NavMeshData data) { }
    }
}

namespace Unbound.Runtime
{
    using UnityEngine;
    using UnityEngine.AI;

    /// <summary>The Recast build behind NavMeshBuilder.</summary>
    internal static class NavMeshRecast
    {
        sealed class Geometry
        {
            internal readonly List<float> Verts = new List<float>();
            internal readonly List<int> Tris = new List<int>();
            internal readonly List<int> Areas = new List<int>();
            internal readonly List<(Vector3 Min, Vector3 Max, int Area)> Modifiers = new List<(Vector3, Vector3, int)>();
            internal readonly List<(Vector3 Min, Vector3 Max)> LinkSources = new List<(Vector3, Vector3)>();
            internal Vector3 Min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            internal Vector3 Max = new Vector3(float.MinValue, float.MinValue, float.MinValue);

            internal int AddVertex(Vector3 p)
            {
                int i = Verts.Count / 3;
                Verts.Add(p.x);
                Verts.Add(p.y);
                Verts.Add(p.z);
                Min = Vector3.Min(Min, p);
                Max = Vector3.Max(Max, p);
                return i;
            }

            internal void AddTri(int ia, int ib, int ic, int area)
            {
                // Recast's triangles wind the other way from Unity's.
                Tris.Add(ia);
                Tris.Add(ic);
                Tris.Add(ib);
                Areas.Add(area);
            }

            internal void Triangle(Vector3 a, Vector3 b, Vector3 c, int area)
            {
                int ia = AddVertex(a);
                int ib = AddVertex(b);
                int ic = AddVertex(c);
                AddTri(ia, ib, ic, area);
            }
        }

        /// <summary>Unity area index to Recast area (0 is Recast's "not walkable").</summary>
        static int RecastArea(int area) => area == 1 ? RcRecast.RC_NULL_AREA : Mathf.Clamp(area, 0, 31) + 1;

        static Geometry Gather(List<NavMeshBuildSource> sources, Matrix4x4 worldToData, Bounds localBounds, float terrainPad)
        {
            using var engineReads = Mesh.EngineReads();
            var g = new Geometry();
            foreach (var source in sources)
            {
                var m = worldToData * source.transform;
                int area = RecastArea(source.area);
                int vertStart = g.Verts.Count;
                switch (source.shape)
                {
                    case NavMeshBuildSourceShape.Mesh:
                    {
                        var mesh = source.sourceObject as Mesh;
                        if (mesh == null) break;
                        mesh.EnsureModelLoaded();
                        var v = mesh.m_Vertices;
                        for (int s = 0; s < mesh.subMeshCount; s++)
                        {
                            if (mesh.GetTopology(s) != MeshTopology.Triangles) continue;
                            var t = mesh.GetTriangles(s);
                            for (int i = 0; i + 2 < t.Length; i += 3)
                                g.Triangle(m.MultiplyPoint3x4(v[t[i]]), m.MultiplyPoint3x4(v[t[i + 1]]), m.MultiplyPoint3x4(v[t[i + 2]]), area);
                        }
                        break;
                    }
                    case NavMeshBuildSourceShape.Box:
                        Box(g, m, source.size, area);
                        break;
                    case NavMeshBuildSourceShape.Sphere:
                    case NavMeshBuildSourceShape.Capsule:
                        Ellipsoid(g, m, source.size, area);
                        break;
                    case NavMeshBuildSourceShape.ModifierBox:
                    {
                        var min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                        var max = -min;
                        for (int i = 0; i < 8; i++)
                        {
                            var corner = Vector3.Scale(new Vector3((i & 1) != 0 ? 0.5f : -0.5f, (i & 2) != 0 ? 0.5f : -0.5f, (i & 4) != 0 ? 0.5f : -0.5f), source.size);
                            var p = m.MultiplyPoint3x4(corner);
                            min = Vector3.Min(min, p);
                            max = Vector3.Max(max, p);
                        }
                        g.Modifiers.Add((min, max, area));
                        break;
                    }
                    case NavMeshBuildSourceShape.Terrain:
                    {
                        var td = source.sourceObject as TerrainData;
                        if (td != null) Terrain(g, m, td, area, localBounds, terrainPad);
                        break;
                    }
                }
                if (source.generateLinks && g.Verts.Count > vertStart)
                {
                    var smin = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                    var smax = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                    for (int vi = vertStart; vi + 2 < g.Verts.Count; vi += 3)
                    {
                        var p = new Vector3(g.Verts[vi], g.Verts[vi + 1], g.Verts[vi + 2]);
                        smin = Vector3.Min(smin, p);
                        smax = Vector3.Max(smax, p);
                    }
                    g.LinkSources.Add((smin, smax));
                }
            }
            return g;
        }

        static void Terrain(Geometry g, Matrix4x4 m, TerrainData td, int area, Bounds localBounds, float pad)
        {
            int res = td.heightmapResolution;
            if (res < 2) return;
            var size = td.size;
            if (size.x <= 0f || size.z <= 0f) return;
            float stepX = size.x / (res - 1);
            float stepZ = size.z / (res - 1);

            int x0 = 0, z0 = 0, x1 = res - 2, z1 = res - 2;
            // Clip heightmap cells to the build bounds (expanded by border) when the transform is invertible.
            if (MathF.Abs(m.determinant) > 1e-8f)
            {
                var inv = m.inverse;
                var minB = localBounds.min - new Vector3(pad, pad, pad);
                var maxB = localBounds.max + new Vector3(pad, pad, pad);
                float tMinX = float.MaxValue, tMaxX = float.MinValue;
                float tMinZ = float.MaxValue, tMaxZ = float.MinValue;
                for (int i = 0; i < 8; i++)
                {
                    var corner = new Vector3(
                        (i & 1) != 0 ? maxB.x : minB.x,
                        (i & 2) != 0 ? maxB.y : minB.y,
                        (i & 4) != 0 ? maxB.z : minB.z);
                    var lp = inv.MultiplyPoint3x4(corner);
                    if (lp.x < tMinX) tMinX = lp.x;
                    if (lp.x > tMaxX) tMaxX = lp.x;
                    if (lp.z < tMinZ) tMinZ = lp.z;
                    if (lp.z > tMaxZ) tMaxZ = lp.z;
                }
                x0 = Math.Max(0, (int)MathF.Floor(tMinX / stepX));
                z0 = Math.Max(0, (int)MathF.Floor(tMinZ / stepZ));
                x1 = Math.Min(res - 2, (int)MathF.Ceiling(tMaxX / stepX));
                z1 = Math.Min(res - 2, (int)MathF.Ceiling(tMaxZ / stepZ));
                if (x0 > x1 || z0 > z1) return;
            }

            int vxCount = x1 - x0 + 2;
            int vzCount = z1 - z0 + 2;
            int baseVert = g.Verts.Count / 3;
            bool hasHoles = td.HasHoles;

            for (int gz = z0; gz <= z1 + 1; gz++)
            {
                float lz = gz * stepZ;
                for (int gx = x0; gx <= x1 + 1; gx++)
                {
                    float h = td.GetHeight(gx, gz);
                    if (float.IsNaN(h) || float.IsInfinity(h)) h = 0f;
                    g.AddVertex(m.MultiplyPoint3x4(new Vector3(gx * stepX, h, lz)));
                }
            }

            for (int gz = z0; gz <= z1; gz++)
            {
                int row0 = baseVert + (gz - z0) * vxCount;
                int row1 = row0 + vxCount;
                for (int gx = x0; gx <= x1; gx++)
                {
                    if (hasHoles && !td.Solid(gx, gz)) continue;
                    int col = gx - x0;
                    int v00 = row0 + col;
                    int v10 = v00 + 1;
                    int v01 = row1 + col;
                    int v11 = v01 + 1;
                    // Standard Unity terrain diagonal (v00 -> v11), upward (+Y) normal in left-handed space.
                    g.AddTri(v00, v01, v11, area);
                    g.AddTri(v00, v11, v10, area);
                }
            }
        }

        static void Box(Geometry g, Matrix4x4 m, Vector3 size, int area)
        {
            var c = new Vector3[8];
            for (int i = 0; i < 8; i++)
                c[i] = m.MultiplyPoint3x4(Vector3.Scale(new Vector3((i & 1) != 0 ? 0.5f : -0.5f, (i & 2) != 0 ? 0.5f : -0.5f, (i & 4) != 0 ? 0.5f : -0.5f), size));
            int[][] faces = { new[] { 0, 2, 3, 1 }, new[] { 4, 5, 7, 6 }, new[] { 0, 1, 5, 4 }, new[] { 2, 6, 7, 3 }, new[] { 0, 4, 6, 2 }, new[] { 1, 3, 7, 5 } };
            foreach (var f in faces)
            {
                g.Triangle(c[f[0]], c[f[1]], c[f[2]], area);
                g.Triangle(c[f[0]], c[f[2]], c[f[3]], area);
            }
        }

        static void Ellipsoid(Geometry g, Matrix4x4 m, Vector3 size, int area)
        {
            const int rings = 8, segments = 16;
            Vector3 P(int r, int s)
            {
                float theta = Mathf.PI * r / rings, phi = 2f * Mathf.PI * s / segments;
                return m.MultiplyPoint3x4(Vector3.Scale(new Vector3(Mathf.Sin(theta) * Mathf.Cos(phi), Mathf.Cos(theta), Mathf.Sin(theta) * Mathf.Sin(phi)) * 0.5f, size));
            }
            for (int r = 0; r < rings; r++)
                for (int s = 0; s < segments; s++)
                {
                    g.Triangle(P(r, s), P(r + 1, s), P(r + 1, s + 1), area);
                    g.Triangle(P(r, s), P(r + 1, s + 1), P(r, s + 1), area);
                }
        }

        /// <summary>Builds the data; false when a preserving update leaves it as it was.</summary>
        internal static bool Build(NavMeshData data, NavMeshBuildSettings settings, List<NavMeshBuildSource> sources, Bounds localBounds)
        {
            // Preserving tiles outside the bounds keeps every tile not wholly inside them and
            // builds only those; such a build makes no height mesh and drops the data's existing
            // one, as documented. With no tile wholly inside, the data is left as it was
            // (Unity 6000.0.71f1: tests/projects/navheight `preserve.*`).
            bool preserve = settings.preserveTilesOutsideBounds;
            // As documented, such an update keeps the data's own settings but for the region area,
            // the job workers, the debug settings and whether to build a height mesh.
            if (preserve) settings = Preserving(data.m_Settings, settings);
            int tileSize = settings.EffectiveTileSize;
            float cs = settings.EffectiveVoxelSize;
            float tileWorld = tileSize * cs;
            int walkableRadius = (int)MathF.Ceiling(settings.agentRadius / cs);
            int border = walkableRadius + 3;
            var dataToWorld = Matrix4x4.TRS(data.position, data.rotation, Vector3.one);
            var g = Gather(sources, dataToWorld.inverseDoublePrecision, localBounds, border * cs);
            // The tiles wholly inside the bounds, which a preserving build replaces (in whole voxels,
            // so bounds on a tile edge give that tile).
            int ix0 = CeilDiv(VoxelCeil(localBounds.min.x, cs), tileSize), iz0 = CeilDiv(VoxelCeil(localBounds.min.z, cs), tileSize);
            int ix1 = FloorDiv(VoxelFloor(localBounds.max.x, cs), tileSize) - 1, iz1 = FloorDiv(VoxelFloor(localBounds.max.z, cs), tileSize) - 1;
            if (preserve && (ix0 > ix1 || iz0 > iz1)) return false;
            data.m_Settings = settings;
            var kept = preserve ? new List<DtMeshData>(data.m_Tiles) : null;
            data.m_Tiles.Clear();
            data.m_HeightMeshes.Clear();
            data.m_Heightmaps.Clear();
            if (!preserve) data.m_Links.Clear();
            data.m_Version++;
            if (preserve)
                foreach (var tile in kept)
                    if (tile.header.x < ix0 || tile.header.x > ix1 || tile.header.y < iz0 || tile.header.y > iz1) data.m_Tiles.Add(tile);
            // The data covers the bounds it was built for (measured); a preserving update keeps the
            // bounds it had (tests/projects/navheight `preserve.*.update`).
            if (!preserve || kept.Count == 0) data.m_SourceBounds = localBounds;
            if (g.Areas.Count == 0) return true;
            float ch = cs * 0.5f;
            int walkableHeight = (int)MathF.Ceiling(settings.agentHeight / ch);
            int walkableClimb = (int)MathF.Floor(settings.agentClimb / ch);
            var dump = Environment.GetEnvironmentVariable("UNBOUND_NAVMESH_DUMP");
            if (!string.IsNullOrEmpty(dump))
            {
                // The build's input, for working on the build outside the engine.
                var w = new System.Text.StringBuilder();
                w.Append("verts ").AppendLine(string.Join(" ", g.Verts.ConvertAll(f => f.ToString("R", System.Globalization.CultureInfo.InvariantCulture))));
                w.Append("tris ").AppendLine(string.Join(" ", g.Tris));
                w.Append("areas ").AppendLine(string.Join(" ", g.Areas));
                foreach (var (min, max, area) in g.Modifiers)
                    w.AppendLine(FormattableString.Invariant($"modifier {min.x:R} {min.y:R} {min.z:R} {max.x:R} {max.y:R} {max.z:R} {area}"));
                w.AppendLine(FormattableString.Invariant($"settings {cs:R} {tileSize} {settings.agentHeight:R} {settings.agentClimb:R} {settings.agentRadius:R} {settings.agentSlope:R} {settings.minRegionArea:R} {g.Min.y:R} {g.Max.y:R}"));
                w.AppendLine(FormattableString.Invariant($"bounds {localBounds.min.x:R} {localBounds.min.y:R} {localBounds.min.z:R} {localBounds.max.x:R} {localBounds.max.y:R} {localBounds.max.z:R}"));
                System.IO.File.WriteAllText(dump + "." + data.GetInstanceID() + ".txt", w.ToString());
            }
            var verts = g.Verts.ToArray();
            var tris = g.Tris.ToArray();
            var areas = g.Areas.ToArray();
            var ctx = new RcContext();
            // Slopes too steep to walk are not walkable.
            float slopeCos = MathF.Cos(settings.agentSlope / 180f * MathF.PI);
            for (int i = 0; i < areas.Length; i++)
            {
                if (areas[i] == RcRecast.RC_NULL_AREA) continue;
                var a = new RcVec3f(verts[tris[i * 3] * 3], verts[tris[i * 3] * 3 + 1], verts[tris[i * 3] * 3 + 2]);
                var b = new RcVec3f(verts[tris[i * 3 + 1] * 3], verts[tris[i * 3 + 1] * 3 + 1], verts[tris[i * 3 + 1] * 3 + 2]);
                var c = new RcVec3f(verts[tris[i * 3 + 2] * 3], verts[tris[i * 3 + 2] * 3 + 1], verts[tris[i * 3 + 2] * 3 + 2]);
                var n = new RcVec3f();
                RcRecast.CalcTriNormal(a, b, c, ref n);
                // Either side up: meshes wind their faces either way (built-in planes and cubes differ).
                if (MathF.Abs(n.Y) <= slopeCos) areas[i] = RcRecast.RC_NULL_AREA;
            }
            // Build Height Mesh: the walkable source triangles give agents and queries their height
            // over the NavMesh's polygons (Unity 6000.0.71f1: tests/projects/navheight).
            if (settings.buildHeightMesh && !preserve
                && NavMeshHeightMesh.FromTriangles(verts, tris, t => areas[t] != RcRecast.RC_NULL_AREA && HasArea(verts, tris, t)) is NavMeshHeightMesh height)
                data.m_HeightMeshes.Add(height);
            // Clip the raster footprint before rounding to voxels. Padding beyond the source
            // geometry can otherwise shift the grid and its contours (Unity 6000.0.71f1,
            // tests/projects/navmesh build.surface and build.bounds controls).
            var bmin = Vector3.Max(localBounds.min, g.Min);
            var bmax = Vector3.Min(localBounds.max, g.Max);
            int tx0 = Mathf.FloorToInt(bmin.x / tileWorld), tx1 = Mathf.FloorToInt(bmax.x / tileWorld);
            int tz0 = Mathf.FloorToInt(bmin.z / tileWorld), tz1 = Mathf.FloorToInt(bmax.z / tileWorld);
            if (preserve)
            {
                // Only the tiles wholly inside the bounds.
                tx0 = Math.Max(tx0, ix0);
                tz0 = Math.Max(tz0, iz0);
                tx1 = Math.Min(tx1, ix1);
                tz1 = Math.Min(tz1, iz1);
            }
            for (int tz = tz0; tz <= tz1; tz++)
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    var tile = BuildTile(ctx, settings, verts, tris, areas, g, tx, tz, tileWorld, tileSize, cs, ch, border, walkableHeight, walkableClimb, walkableRadius, bmin, bmax);
                    if (tile != null) data.m_Tiles.Add(tile);
                }
            if (!preserve && g.LinkSources.Count > 0 && data.m_Tiles.Count > 0
                && (settings.ledgeDropHeight > settings.agentClimb || settings.maxJumpAcrossDistance > 0f))
            {
                GenerateAutoLinks(data, settings, g.LinkSources, cs);
            }
            return true;
        }

        const int JumpArea = 2;

        static void GenerateAutoLinks(NavMeshData data, NavMeshBuildSettings settings, List<(Vector3 Min, Vector3 Max)> linkSources, float cs)
        {
            float pad = settings.agentRadius + cs * 2f;
            float edgeSpacing = MathF.Max(settings.agentRadius * 2f, 1.0f);
            float dedupSq = edgeSpacing * edgeSpacing;
            float dropMax = settings.ledgeDropHeight;
            float jumpMax = settings.maxJumpAcrossDistance;
            float climb = settings.agentClimb;
            float radius = settings.agentRadius;
            float stepDist = MathF.Max(cs * 2f, radius * 0.5f);

            bool PointInLinkSource(Vector3 p)
            {
                for (int i = 0; i < linkSources.Count; i++)
                {
                    var (min, max) = linkSources[i];
                    if (p.x >= min.x - pad && p.x <= max.x + pad
                        && p.y >= min.y - pad && p.y <= max.y + pad
                        && p.z >= min.z - pad && p.z <= max.z + pad)
                        return true;
                }
                return false;
            }

            bool HasDuplicate(OffMeshLinkType type, Vector3 start, Vector3 end)
            {
                for (int i = 0; i < data.m_Links.Count; i++)
                {
                    var existing = data.m_Links[i];
                    if (existing.Type != type) continue;
                    if ((existing.Start - start).sqrMagnitude < dedupSq && (existing.End - end).sqrMagnitude < dedupSq)
                        return true;
                }
                return false;
            }

            bool FindPolygonAt(float px, float pz, float minY, float maxY, DtMeshData excludeTile, int excludePoly, out float bestY)
            {
                bestY = float.NegativeInfinity;
                bool found = false;
                for (int ti = 0; ti < data.m_Tiles.Count; ti++)
                {
                    var tile = data.m_Tiles[ti];
                    var h = tile.header;
                    if (px < h.bmin.X || px > h.bmax.X || pz < h.bmin.Z || pz > h.bmax.Z
                        || h.bmax.Y < minY || h.bmin.Y > maxY) continue;
                    var tv = tile.verts;
                    var polys = tile.polys;
                    for (int pi = 0; pi < h.polyCount; pi++)
                    {
                        if (ReferenceEquals(tile, excludeTile) && pi == excludePoly) continue;
                        var poly = polys[pi];
                        int vc = poly.vertCount;
                        if (vc < 3) continue;
                        if (!PointInPolyXZ(tv, poly.verts, vc, px, pz)) continue;
                        float py = PolyHeightAt(tv, poly.verts, vc, px, pz);
                        if (py >= minY && py <= maxY && py > bestY)
                        {
                            bestY = py;
                            found = true;
                        }
                    }
                }
                return found;
            }

            for (int ti = 0; ti < data.m_Tiles.Count; ti++)
            {
                var tile = data.m_Tiles[ti];
                var tv = tile.verts;
                int polyCount = tile.header.polyCount;
                for (int pi = 0; pi < polyCount; pi++)
                {
                    var poly = tile.polys[pi];
                    int vc = poly.vertCount;
                    if (vc < 3) continue;

                    // Compute polygon centroid in XZ to orient outward edge normals.
                    float cx = 0f, cz = 0f;
                    for (int k = 0; k < vc; k++)
                    {
                        int vi = poly.verts[k] * 3;
                        cx += tv[vi];
                        cz += tv[vi + 2];
                    }
                    cx /= vc;
                    cz /= vc;

                    for (int k = 0; k < vc; k++)
                    {
                        // Skip internal shared edges; only inspect boundary/tile-border edges.
                        if (poly.neis[k] != 0 && (poly.neis[k] & DtDetour.DT_EXT_LINK) == 0) continue;
                        int i0 = poly.verts[k] * 3;
                        int i1 = poly.verts[(k + 1) % vc] * 3;
                        var va = new Vector3(tv[i0], tv[i0 + 1], tv[i0 + 2]);
                        var vb = new Vector3(tv[i1], tv[i1 + 1], tv[i1 + 2]);
                        float ex = vb.x - va.x, ez = vb.z - va.z;
                        float len = MathF.Sqrt(ex * ex + ez * ez);
                        if (len < 0.05f) continue;

                        // Outward unit normal in XZ pointing away from polygon centroid.
                        float nx = -ez / len, nz = ex / len;
                        float mx = (va.x + vb.x) * 0.5f, mz = (va.z + vb.z) * 0.5f;
                        if (nx * (mx - cx) + nz * (mz - cz) < 0f) { nx = -nx; nz = -nz; }

                        int samples = Math.Max(1, (int)MathF.Floor(len / edgeSpacing));
                        for (int s = 0; s < samples; s++)
                        {
                            float frac = (s + 0.5f) / samples;
                            var edgePt = Vector3.Lerp(va, vb, frac);
                            if (!PointInLinkSource(edgePt)) continue;

                            // If a connected walkable surface exists just across the edge at the same height, skip.
                            float nearProbeX = edgePt.x + nx * MathF.Max(cs, radius * 0.5f);
                            float nearProbeZ = edgePt.z + nz * MathF.Max(cs, radius * 0.5f);
                            if (FindPolygonAt(nearProbeX, nearProbeZ, edgePt.y - climb, edgePt.y + climb, tile, pi, out _))
                                continue;

                            float inset = MathF.Min(0.05f, radius * 0.25f);
                            var startPos = new Vector3(edgePt.x - nx * inset, edgePt.y, edgePt.z - nz * inset);

                            // Drop-down link: march outward across the eroded ledge margin to find a landing
                            // surface strictly below climb and within ledgeDropHeight.
                            if (dropMax > climb)
                            {
                                float dropMaxDist = MathF.Max(radius * 3f + cs * 2f, 1.5f);
                                for (float dist = radius; dist <= dropMaxDist; dist += stepDist)
                                {
                                    float dx = edgePt.x + nx * dist;
                                    float dz = edgePt.z + nz * dist;
                                    if (!FindPolygonAt(dx, dz, edgePt.y - dropMax, edgePt.y - climb - 1e-3f, tile, pi, out float landY))
                                        continue;
                                    var endPos = new Vector3(dx, landY, dz);
                                    if (!HasDuplicate(OffMeshLinkType.LinkTypeDropDown, startPos, endPos))
                                    {
                                        data.m_Links.Add(new BakedLink
                                        {
                                            Start = startPos,
                                            End = endPos,
                                            Type = OffMeshLinkType.LinkTypeDropDown,
                                            Area = JumpArea,
                                            Bidirectional = false,
                                        });
                                    }
                                    break;
                                }
                            }

                            // Jump-across link: landing surface across an open gap within maxJumpAcrossDistance.
                            if (jumpMax > 0f)
                            {
                                float maxReach = jumpMax + radius * 1.5f;
                                for (float dist = radius * 1.25f; dist <= maxReach; dist += stepDist)
                                {
                                    float jx = edgePt.x + nx * dist;
                                    float jz = edgePt.z + nz * dist;
                                    if (!FindPolygonAt(jx, jz, edgePt.y - climb, edgePt.y + climb, tile, pi, out float landY))
                                        continue;
                                    // Verify the jump link starts and ends within the configured horizontal span.
                                    var endPos = new Vector3(jx, landY, jz);
                                    float horizDist = MathF.Sqrt((endPos.x - startPos.x) * (endPos.x - startPos.x) + (endPos.z - startPos.z) * (endPos.z - startPos.z));
                                    if (horizDist <= jumpMax + radius && !HasDuplicate(OffMeshLinkType.LinkTypeJumpAcross, startPos, endPos))
                                    {
                                        data.m_Links.Add(new BakedLink
                                        {
                                            Start = startPos,
                                            End = endPos,
                                            Type = OffMeshLinkType.LinkTypeJumpAcross,
                                            Area = JumpArea,
                                            Bidirectional = false,
                                        });
                                    }
                                    break;
                                }
                            }
                        }
                    }
                }
            }
        }

        static bool PointInPolyXZ(float[] verts, int[] polyVerts, int vc, float px, float pz)
        {
            bool inside = false;
            for (int i = 0, j = vc - 1; i < vc; j = i++)
            {
                int vi = polyVerts[i] * 3, vj = polyVerts[j] * 3;
                float xi = verts[vi], zi = verts[vi + 2];
                float xj = verts[vj], zj = verts[vj + 2];
                if (((zi > pz) != (zj > pz)) && (px < (xj - xi) * (pz - zi) / (zj - zi) + xi))
                    inside = !inside;
            }
            return inside;
        }

        static float PolyHeightAt(float[] verts, int[] polyVerts, int vc, float px, float pz)
        {
            // Triangle fan interpolation from polyVerts[0].
            int i0 = polyVerts[0] * 3;
            float ax = verts[i0], ay = verts[i0 + 1], az = verts[i0 + 2];
            for (int k = 1; k + 1 < vc; k++)
            {
                int i1 = polyVerts[k] * 3, i2 = polyVerts[k + 1] * 3;
                float bx = verts[i1], by = verts[i1 + 1], bz = verts[i1 + 2];
                float cx = verts[i2], cy = verts[i2 + 1], cz = verts[i2 + 2];
                float v0x = bx - ax, v0z = bz - az;
                float v1x = cx - ax, v1z = cz - az;
                float v2x = px - ax, v2z = pz - az;
                float denom = v0x * v1z - v1x * v0z;
                if (MathF.Abs(denom) < 1e-8f) continue;
                float u = (v2x * v1z - v1x * v2z) / denom;
                float v = (v0x * v2z - v2x * v0z) / denom;
                if (u >= -1e-4f && v >= -1e-4f && u + v <= 1f + 1e-4f)
                    return ay + u * (by - ay) + v * (cy - ay);
            }
            return ay;
        }

        /// <summary>Whether triangle t encloses any area (one with coincident or collinear corners,
        /// whose normal is undefined, does not belong to a height mesh).</summary>
        static bool HasArea(float[] v, int[] tris, int t)
        {
            int a = tris[t * 3] * 3, b = tris[t * 3 + 1] * 3, c = tris[t * 3 + 2] * 3;
            float ux = v[b] - v[a], uy = v[b + 1] - v[a + 1], uz = v[b + 2] - v[a + 2];
            float wx = v[c] - v[a], wy = v[c + 1] - v[a + 1], wz = v[c + 2] - v[a + 2];
            float nx = uy * wz - uz * wy, ny = uz * wx - ux * wz, nz = ux * wy - uy * wx;
            float area = nx * nx + ny * ny + nz * nz;
            return area > 0f && !float.IsNaN(area) && !float.IsInfinity(area);
        }

        internal static NavMeshBuildSettings Preserving(NavMeshBuildSettings data, NavMeshBuildSettings given)
        {
            data.minRegionArea = given.minRegionArea;
            data.maxJobWorkers = given.maxJobWorkers;
            data.debug = given.debug;
            data.buildHeightMesh = given.buildHeightMesh;
            data.preserveTilesOutsideBounds = true;
            return data;
        }

        /// <summary>How far, in voxels, a bound may lie from a whole voxel and still count as on it
        /// (float division of a coordinate built from voxels lands just beside the whole number;
        /// bounds within this of a tile edge are taken as on it, unmeasured).</summary>
        const float VoxelRounding = 1e-3f;

        static int VoxelCeil(float v, float cs) => (int)MathF.Ceiling(v / cs - VoxelRounding);
        static int VoxelFloor(float v, float cs) => (int)MathF.Floor(v / cs + VoxelRounding);
        static int FloorDiv(int a, int b) => a >= 0 ? a / b : -((-a + b - 1) / b);
        static int CeilDiv(int a, int b) => -FloorDiv(-a, b);

        static DtMeshData BuildTile(RcContext ctx, NavMeshBuildSettings settings, float[] verts, int[] tris, int[] areas, Geometry g,
            int tx, int tz, float tileWorld, int tileSize, float cs, float ch, int border, int walkableHeight, int walkableClimb, int walkableRadius, Vector3 buildMin, Vector3 buildMax)
        {
            // The tile holds the voxels of the build bounds, rounded out to whole voxels, that lie in
            // it (a tile the bounds reach by less than a voxel holds that voxel; none: no tile), so
            // the NavMesh ends within a voxel past the bounds (Unity 6000.0.71f1:
            // tests/projects/navpath `place.adjacent`).
            float perVoxel = 1f / cs;
            int vx0 = Math.Max((int)MathF.Floor(buildMin.x * perVoxel), tx * tileSize);
            int vz0 = Math.Max((int)MathF.Floor(buildMin.z * perVoxel), tz * tileSize);
            int vx1 = Math.Min((int)MathF.Ceiling(buildMax.x * perVoxel), (tx + 1) * tileSize);
            int vz1 = Math.Min((int)MathF.Ceiling(buildMax.z * perVoxel), (tz + 1) * tileSize);
            if (vx0 >= vx1 || vz0 >= vz1) return null;
            var hmin = new RcVec3f((vx0 - border) * cs, g.Min.y, (vz0 - border) * cs);
            var hmax = new RcVec3f((vx1 + border) * cs, g.Max.y + walkableHeight * ch, (vz1 + border) * cs);
            var solid = new RcHeightfield(vx1 - vx0 + border * 2, vz1 - vz0 + border * 2, hmin, hmax, cs, ch, border);
            RcRasterizations.RasterizeTriangles(ctx, verts, tris, areas, areas.Length, solid, walkableClimb);
            RcFilters.FilterLowHangingWalkableObstacles(ctx, walkableClimb, solid);
            // Unity's ledges are drops of more than one voxel over the climb (measured: a ramp's foot).
            RcFilters.FilterLedgeSpans(ctx, walkableHeight, walkableClimb + 1, solid);
            RcFilters.FilterWalkableLowHeightSpans(ctx, walkableHeight, solid);
            var chf = RcCompacts.BuildCompactHeightfield(ctx, walkableHeight, walkableClimb, solid);
            RcAreas.ErodeWalkableArea(ctx, walkableRadius, chf);
            // A volume marks the cells whose centre it holds (measured: a volume from x -2 to 2 gives
            // polygons from -2 to 2, not to the next cell).
            float half = cs * 0.5f;
            foreach (var (min, max, area) in g.Modifiers)
                RcAreas.MarkBoxArea(ctx, new[] { min.x + half, min.y, min.z + half }, new[] { max.x - half, max.y, max.z - half }, new RcAreaModification(area), chf);
            // Keep monotone strips, but allow a one-cell region to join a compatible neighbour
            // (Unity 6000.0.71f1, tests/projects/navmesh build.bounds.translated).
            // Larger regions keep their boundaries where they meet a tile border.
            int minRegion = (int)(settings.minRegionArea / (cs * cs));
            int mergeRegionCells = Compat.NavMeshRegionMergingMeasured ? 1 : 0;
            RcRegions.BuildRegionsMonotone(ctx, chf, minRegion, mergeRegionCells);
            var cset = RcContours.BuildContours(ctx, chf, 1.3f, 0, RcBuildContoursFlags.RC_CONTOUR_TESS_WALL_EDGES);
            if (cset.conts.Count == 0) return null;
            var pmesh = RcMeshs.BuildPolyMesh(ctx, cset, DtDetour.DT_VERTS_PER_POLYGON);
            if (pmesh.npolys == 0) return null;
            var dmesh = RcMeshDetails.BuildPolyMeshDetail(ctx, pmesh, chf, cs * 6f, ch);
            for (int i = 0; i < pmesh.npolys; i++)
            {
                pmesh.flags[i] = 1;
                pmesh.areas[i] = Math.Max(0, pmesh.areas[i] - 1);
            }
            var p = new DtNavMeshCreateParams
            {
                verts = pmesh.verts,
                vertCount = pmesh.nverts,
                polys = pmesh.polys,
                polyAreas = pmesh.areas,
                polyFlags = pmesh.flags,
                polyCount = pmesh.npolys,
                nvp = pmesh.nvp,
                detailMeshes = dmesh?.meshes,
                detailVerts = dmesh?.verts,
                detailVertsCount = dmesh?.nverts ?? 0,
                detailTris = dmesh?.tris,
                detailTriCount = dmesh?.ntris ?? 0,
                walkableHeight = settings.agentHeight,
                walkableRadius = settings.agentRadius,
                walkableClimb = settings.agentClimb,
                bmin = pmesh.bmin,
                bmax = pmesh.bmax,
                cs = cs,
                ch = ch,
                buildBvTree = true,
                tileX = tx,
                tileZ = tz,
            };
            return DtNavMeshBuilder.CreateNavMeshData(p);
        }
    }
}
