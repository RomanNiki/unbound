using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.AI;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Engine")]
    public class NavMeshTerrainAndLinksTests : IDisposable
    {
        readonly List<Object> m_Created = new List<Object>();
        readonly List<NavMeshDataInstance> m_Instances = new List<NavMeshDataInstance>();

        public void Dispose()
        {
            foreach (var inst in m_Instances) inst.Remove();
            m_Instances.Clear();
            NavMesh.RemoveAllNavMeshData();
            for (int i = m_Created.Count - 1; i >= 0; i--)
                if (m_Created[i] != null) Object.DestroyImmediate(m_Created[i]);
            m_Created.Clear();
        }

        T Track<T>(T obj) where T : Object
        {
            m_Created.Add(obj);
            return obj;
        }

        TerrainData MakeSlopedTerrainData(bool withCenterHole)
        {
            var td = Track(new TerrainData
            {
                heightmapResolution = 33,
                size = new Vector3(32f, 10f, 32f),
            });
            // Gentle walkable slope rising linearly along X from 0m to 4m (angle ~7 deg, well under 45 deg).
            var heights = new float[33, 33];
            for (int z = 0; z < 33; z++)
                for (int x = 0; x < 33; x++)
                    heights[z, x] = (x / 32f) * 0.4f; // 0..4m
            td.SetHeights(0, 0, heights);

            if (withCenterHole)
            {
                // Carve an 8x8m hole across the middle (x in [12..20), z in [12..20)).
                var holes = new bool[8, 8];
                td.SetHoles(12, 12, holes);
            }
            return td;
        }

        [Fact]
        public void CollectSourcesIncludesTerrainAndTerrainCollider()
        {
            var td = MakeSlopedTerrainData(withCenterHole: false);
            var go = Track(new GameObject("WorldTerrain"));
            go.transform.position = new Vector3(10f, 0f, 20f);
            var terrain = go.AddComponent<Terrain>();
            terrain.terrainData = td;
            var collider = go.AddComponent<TerrainCollider>();
            collider.terrainData = td;

            var markups = new List<NavMeshBuildMarkup>();
            var renderSources = new List<NavMeshBuildSource>();
            NavMeshBuilder.CollectSources(go.transform, ~0, NavMeshCollectGeometry.RenderMeshes, 0, markups, renderSources);
            var rs = Assert.Single(renderSources);
            Assert.Equal(NavMeshBuildSourceShape.Terrain, rs.shape);
            Assert.Same(td, rs.sourceObject);
            Assert.Same(terrain, rs.component);
            Assert.Equal(new Vector3(10f, 0f, 20f), rs.transform.GetColumn(3) is var c ? new Vector3(c.x, c.y, c.z) : Vector3.zero);

            var colliderSources = new List<NavMeshBuildSource>();
            NavMeshBuilder.CollectSources(go.transform, ~0, NavMeshCollectGeometry.PhysicsColliders, 0, markups, colliderSources);
            var cs = Assert.Single(colliderSources);
            Assert.Equal(NavMeshBuildSourceShape.Terrain, cs.shape);
            Assert.Same(td, cs.sourceObject);
            Assert.Same(collider, cs.component);

            // Control: bounds outside terrain excludes it.
            var outOfBounds = new List<NavMeshBuildSource>();
            NavMeshBuilder.CollectSources(new Bounds(new Vector3(200f, 0f, 200f), new Vector3(10f, 10f, 10f)),
                ~0, NavMeshCollectGeometry.RenderMeshes, 0, markups, outOfBounds);
            Assert.Empty(outOfBounds);
        }

        [Fact]
        public void RuntimeNavMeshOnSlopedHoledTerrainWalksSlopeAndRoutesAroundHole()
        {
            NavMeshPath BuildAndPath(bool withHole, out float highSampleY)
            {
                NavMesh.RemoveAllNavMeshData();
                var td = MakeSlopedTerrainData(withCenterHole: withHole);
                var go = Track(new GameObject(withHole ? "HoledTerrain" : "SolidTerrain"));
                var tc = go.AddComponent<TerrainCollider>();
                tc.terrainData = td;

                var sources = new List<NavMeshBuildSource>();
                NavMeshBuilder.CollectSources(go.transform, ~0, NavMeshCollectGeometry.PhysicsColliders, 0,
                    new List<NavMeshBuildMarkup>(), sources);
                Assert.Single(sources);

                var settings = NavMesh.GetSettingsByID(0);
                settings.buildHeightMesh = true;
                var bounds = new Bounds(new Vector3(16f, 5f, 16f), new Vector3(36f, 20f, 36f));
                var data = Track(NavMeshBuilder.BuildNavMeshData(settings, sources, bounds, Vector3.zero, Quaternion.identity));
                var inst = NavMesh.AddNavMeshData(data);
                m_Instances.Add(inst);

                // Verify sloped elevation at x=28, z=16 (~3.5m height).
                Assert.True(NavMesh.SamplePosition(new Vector3(28f, 3.5f, 16f), out var hit, 3f, NavMesh.AllAreas));
                highSampleY = hit.position.y;

                // Verify center of hole has no walkable surface immediately inside when holed.
                if (withHole)
                {
                    bool hitHoleCenter = NavMesh.SamplePosition(new Vector3(16f, 2f, 16f), out var holeHit, 1.5f, NavMesh.AllAreas);
                    if (hitHoleCenter)
                    {
                        bool insideHole = holeHit.position.x > 13f && holeHit.position.x < 19f
                            && holeHit.position.z > 13f && holeHit.position.z < 19f;
                        Assert.False(insideHole, $"Expected hole center to be unwalkable, but sampled {holeHit.position}");
                    }
                }

                var path = new NavMeshPath();
                Assert.True(NavMesh.CalculatePath(new Vector3(4f, 0.5f, 16f), new Vector3(28f, 3.5f, 16f), NavMesh.AllAreas, path));
                Assert.Equal(NavMeshPathStatus.PathComplete, path.status);
                return path;
            }

            // Control: solid sloped terrain yields a straight path along z ~= 16.
            var solidPath = BuildAndPath(withHole: false, out float solidY);
            Assert.InRange(solidY, 3.1f, 3.9f);
            float maxSolidZDev = 0f;
            foreach (var c in solidPath.corners)
                maxSolidZDev = Mathf.Max(maxSolidZDev, Mathf.Abs(c.z - 16f));
            Assert.True(maxSolidZDev < 1.5f, $"Expected solid terrain path near z=16, max deviation={maxSolidZDev}");

            // Holed terrain: path must detour around the hole [12..20] x [12..20].
            var holedPath = BuildAndPath(withHole: true, out float holedY);
            Assert.InRange(holedY, 3.1f, 3.9f);
            float maxHoledZDev = 0f;
            foreach (var c in holedPath.corners)
                maxHoledZDev = Mathf.Max(maxHoledZDev, Mathf.Abs(c.z - 16f));
            Assert.True(maxHoledZDev > 3.0f, $"Expected path to route around terrain hole, max Z deviation={maxHoledZDev}");
        }

        [Fact]
        public void GenerateLinksCreatesDropDownAndJumpAcrossOffMeshLinks()
        {
            static List<NavMeshBuildSource> TwoPlatforms(Vector3 posA, Vector3 sizeA, Vector3 posB, Vector3 sizeB, bool generateLinks) =>
                new List<NavMeshBuildSource>
                {
                    new NavMeshBuildSource { shape = NavMeshBuildSourceShape.Box, transform = Matrix4x4.Translate(posA), size = sizeA, area = 0, generateLinks = generateLinks },
                    new NavMeshBuildSource { shape = NavMeshBuildSourceShape.Box, transform = Matrix4x4.Translate(posB), size = sizeB, area = 0, generateLinks = generateLinks },
                };

            NavMeshPathStatus BuildAndCheck(List<NavMeshBuildSource> sources, float dropHeight, float jumpDist, Vector3 start, Vector3 end)
            {
                NavMesh.RemoveAllNavMeshData();
                var settings = NavMesh.GetSettingsByID(0);
                settings.ledgeDropHeight = dropHeight;
                settings.maxJumpAcrossDistance = jumpDist;
                var bounds = new Bounds(new Vector3(0f, 2f, 0f), new Vector3(30f, 20f, 30f));
                var data = Track(NavMeshBuilder.BuildNavMeshData(settings, sources, bounds, Vector3.zero, Quaternion.identity));
                m_Instances.Add(NavMesh.AddNavMeshData(data));
                var path = new NavMeshPath();
                NavMesh.CalculatePath(start, end, NavMesh.AllAreas, path);
                return path.status;
            }

            // 1. Drop-down ledge: high platform (y=3, x in [-6..0]) to low platform (y=0, x in [0..6]).
            var ledgeSources = TwoPlatforms(new Vector3(-3f, 2.5f, 0f), new Vector3(6f, 1f, 6f),
                new Vector3(3f, -0.5f, 0f), new Vector3(6f, 1f, 6f), generateLinks: true);

            // Control: with ledgeDropHeight=0, no drop link is generated -> path incomplete/invalid.
            Assert.NotEqual(NavMeshPathStatus.PathComplete,
                BuildAndCheck(ledgeSources, dropHeight: 0f, jumpDist: 0f, new Vector3(-3f, 3f, 0f), new Vector3(3f, 0f, 0f)));

            // With ledgeDropHeight=4, drop link lets agent path down from high to low.
            Assert.Equal(NavMeshPathStatus.PathComplete,
                BuildAndCheck(ledgeSources, dropHeight: 4f, jumpDist: 0f, new Vector3(-3f, 3f, 0f), new Vector3(3f, 0f, 0f)));

            // Drop-down links are one-way: cannot walk back up the 3m cliff.
            Assert.NotEqual(NavMeshPathStatus.PathComplete,
                BuildAndCheck(ledgeSources, dropHeight: 4f, jumpDist: 0f, new Vector3(3f, 0f, 0f), new Vector3(-3f, 3f, 0f)));

            // 2. Jump-across gap: two level platforms at y=0 separated by a 2m gap (x in [-7..-1] and [1..7]).
            var gapSources = TwoPlatforms(new Vector3(-4f, -0.5f, 0f), new Vector3(6f, 1f, 6f),
                new Vector3(4f, -0.5f, 0f), new Vector3(6f, 1f, 6f), generateLinks: true);

            // Control: with maxJumpAcrossDistance=0, cannot cross the 2m gap.
            Assert.NotEqual(NavMeshPathStatus.PathComplete,
                BuildAndCheck(gapSources, dropHeight: 0f, jumpDist: 0f, new Vector3(-4f, 0f, 0f), new Vector3(4f, 0f, 0f)));

            // With maxJumpAcrossDistance=4, jump link bridges the gap in both directions.
            Assert.Equal(NavMeshPathStatus.PathComplete,
                BuildAndCheck(gapSources, dropHeight: 0f, jumpDist: 4f, new Vector3(-4f, 0f, 0f), new Vector3(4f, 0f, 0f)));
            Assert.Equal(NavMeshPathStatus.PathComplete,
                BuildAndCheck(gapSources, dropHeight: 0f, jumpDist: 4f, new Vector3(4f, 0f, 0f), new Vector3(-4f, 0f, 0f)));
        }

        [Fact]
        public void NavMeshDataHeightmapAdjustsSamplePositionElevationToTerrain()
        {
            NavMesh.RemoveAllNavMeshData();
            // Build a flat NavMesh polygon at y=0 covering x in [0..32], z in [0..32].
            var flatSource = new List<NavMeshBuildSource>
            {
                new NavMeshBuildSource
                {
                    shape = NavMeshBuildSourceShape.Box,
                    transform = Matrix4x4.Translate(new Vector3(16f, -0.5f, 16f)),
                    size = new Vector3(32f, 1f, 32f),
                    area = 0,
                }
            };
            var settings = NavMesh.GetSettingsByID(0);
            settings.agentClimb = 1.0f;
            var bounds = new Bounds(new Vector3(16f, 2f, 16f), new Vector3(36f, 10f, 36f));
            var data = Track(NavMeshBuilder.BuildNavMeshData(settings, flatSource, bounds, Vector3.zero, Quaternion.identity));

            // Control: without terrain heightmap attached, SamplePosition stays on flat NavMesh at y ~= 0.
            var inst = NavMesh.AddNavMeshData(data);
            m_Instances.Add(inst);
            Assert.True(NavMesh.SamplePosition(new Vector3(16f, 0f, 16f), out var flatHit, 2f, NavMesh.AllAreas));
            Assert.InRange(flatHit.position.y, -0.25f, 0.25f);

            // Attach a TerrainData heightmap raised by +0.65m at (16, 16) (within agentClimb=1.0).
            var td = Track(new TerrainData { heightmapResolution = 17, size = new Vector3(32f, 10f, 32f) });
            var heights = new float[17, 17];
            for (int z = 0; z < 17; z++)
                for (int x = 0; x < 17; x++)
                    heights[z, x] = 0.065f; // 0.65m
            td.SetHeights(0, 0, heights);

            data.m_Heightmaps.Add(new NavMeshHeightmap
            {
                SurfaceToTerrain = Matrix4x4.identity,
                TerrainData = td,
                IsRotated = false,
            });
            Assert.True(data.hasHeightMeshData);
            NavWorld.DataChanged(data);

            Assert.True(NavMesh.SamplePosition(new Vector3(16f, 0f, 16f), out var terrainHit, 2f, NavMesh.AllAreas));
            Assert.Equal(0.65f, terrainHit.position.y, 2);

            // Rotated + Y-scaled SurfaceToTerrain maps terrain elevation back through TerrainToSurface.
            var surfaceToTerrain = Matrix4x4.TRS(new Vector3(0f, 0.2f, 32f), Quaternion.Euler(0f, 90f, 0f), new Vector3(1f, 2f, 1f));
            data.m_Heightmaps.Clear();
            data.m_Heightmaps.Add(new NavMeshHeightmap
            {
                SurfaceToTerrain = surfaceToTerrain,
                TerrainToSurface = surfaceToTerrain.inverse,
                TerrainData = td,
                IsRotated = true,
            });
            NavWorld.DataChanged(data);
            Assert.True(NavMesh.SamplePosition(new Vector3(16f, 0f, 16f), out var rotatedHit, 2f, NavMesh.AllAreas));
            // terrainY = 0.65 => 2 * dataY + 0.2 = 0.65 => dataY = 0.225.
            Assert.Equal(0.225f, rotatedHit.position.y, 1e-3f);
        }

        [Fact]
        public void PreservingUpdateRemovesGeneratedLinksFromNavWorld()
        {
            NavMesh.RemoveAllNavMeshData();
            var sources = new List<NavMeshBuildSource>
            {
                new NavMeshBuildSource { shape = NavMeshBuildSourceShape.Box, transform = Matrix4x4.Translate(new Vector3(-3f, 2.5f, 0f)), size = new Vector3(6f, 1f, 6f), area = 0, generateLinks = true },
                new NavMeshBuildSource { shape = NavMeshBuildSourceShape.Box, transform = Matrix4x4.Translate(new Vector3(3f, -0.5f, 0f)), size = new Vector3(6f, 1f, 6f), area = 0, generateLinks = true },
            };
            var settings = NavMesh.GetSettingsByID(0);
            settings.overrideTileSize = true;
            settings.tileSize = 32;
            settings.ledgeDropHeight = 4f;
            var bounds = new Bounds(new Vector3(0f, 2f, 0f), new Vector3(30f, 20f, 30f));
            var data = Track(NavMeshBuilder.BuildNavMeshData(settings, sources, bounds, Vector3.zero, Quaternion.identity));
            m_Instances.Add(NavMesh.AddNavMeshData(data));

            var pathBefore = new NavMeshPath();
            Assert.True(NavMesh.CalculatePath(new Vector3(-3f, 3f, 0f), new Vector3(3f, 0f, 0f), NavMesh.AllAreas, pathBefore));
            Assert.Equal(NavMeshPathStatus.PathComplete, pathBefore.status);

            // A preserving update clears generated links in both NavMeshData and NavWorld.
            settings.preserveTilesOutsideBounds = true;
            Assert.True(NavMeshBuilder.UpdateNavMeshData(data, settings, sources, bounds));
            var pathAfter = new NavMeshPath();
            NavMesh.CalculatePath(new Vector3(-3f, 3f, 0f), new Vector3(3f, 0f, 0f), NavMesh.AllAreas, pathAfter);
            Assert.NotEqual(NavMeshPathStatus.PathComplete, pathAfter.status);
        }
    }
}
