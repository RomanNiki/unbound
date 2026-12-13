using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.AI;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>NavMesh queries, paths, raycasts, obstacle avoidance, and NavMeshAgent movement on
    /// pitched/rolled NavMeshData surfaces (such as -90 deg X 2D XY surfaces and arbitrarily tilted
    /// 3D surfaces), paired with a flat XZ control (matches the Unity 6000.0.71f1 Editor).</summary>
    [Collection("Frames")]
    public sealed class NavMeshRotatedSurfaceTests : IDisposable
    {
        const int Blocked = 1;
        const float Dt = 0.02f;

        readonly float m_DeltaTime = Time.s_DeltaTime;
        readonly bool m_InFixedTimeStep = Time.s_InFixedTimeStep;
        readonly List<NavMeshDataInstance> m_Data = new List<NavMeshDataInstance>();
        readonly List<GameObject> m_Objects = new List<GameObject>();

        public NavMeshRotatedSurfaceTests()
        {
            Time.s_DeltaTime = Dt;
            Time.s_InFixedTimeStep = false;
        }

        public void Dispose()
        {
            foreach (var go in m_Objects) Object.DestroyImmediate(go);
            foreach (var data in m_Data) NavMesh.RemoveNavMeshData(data);
            Time.s_DeltaTime = m_DeltaTime;
            Time.s_InFixedTimeStep = m_InFixedTimeStep;
        }

        static NavMeshBuildSettings SmallTiles()
        {
            var settings = NavMesh.GetSettingsByID(0);
            settings.overrideTileSize = true;
            settings.tileSize = 32;
            return settings;
        }

        static NavMeshBuildSource Box(Vector3 center, Vector3 size, int area) => new NavMeshBuildSource
        {
            shape = NavMeshBuildSourceShape.Box,
            size = size,
            transform = Matrix4x4.Translate(center),
            area = area,
        };

        static NavMeshData BuildOpenFloor() => NavMeshBuilder.BuildNavMeshData(SmallTiles(), new List<NavMeshBuildSource>
        {
            Box(new Vector3(0f, -0.05f, 0f), new Vector3(32f, 0.1f, 32f), 0),
        }, new Bounds(Vector3.zero, new Vector3(36f, 10f, 36f)), Vector3.zero, Quaternion.identity);

        static NavMeshData BuildWalledLevel() => NavMeshBuilder.BuildNavMeshData(SmallTiles(), new List<NavMeshBuildSource>
        {
            Box(new Vector3(0.037f, -0.05f, 0.053f), new Vector3(16f, 0.1f, 16f), 0),
            Box(new Vector3(-2.463f, 0.5f, -1.947f), new Vector3(0.6f, 1f, 9f), Blocked),
            Box(new Vector3(2.837f, 0.5f, 3.053f), new Vector3(7f, 1f, 0.6f), Blocked),
        }, new Bounds(Vector3.zero, new Vector3(20f, 10f, 20f)), Vector3.zero, Quaternion.identity);

        public static IEnumerable<object[]> SurfacePoses() => new[]
        {
            // Flat XZ control
            new object[] { 0f, 0f, 0f, 0f, 0f, 0f },
            // 2D XY plane (-90 deg around X): surface local +Y maps to world -Z
            new object[] { 0f, 0f, 0f, -90f, 0f, 0f },
            // Vertical YZ plane (+90 deg around Z): surface local +Y maps to world -X
            new object[] { 4f, -2f, 3f, 0f, 0f, 90f },
            // Arbitrary 3D tilted surface with translation
            new object[] { 12.5f, -3.2f, 7.4f, 35f, 25f, -20f },
        };

        [Theory]
        [MemberData(nameof(SurfacePoses))]
        public void SamplePositionAcrossInteriorAndSeamsOnRotatedSurfaces(float px, float py, float pz, float rx, float ry, float rz)
        {
            var data = BuildOpenFloor();
            var built = NavMesh.AddNavMeshData(data);
            Assert.True(NavMesh.SamplePosition(Vector3.zero, out var refHit, 2f, NavMesh.AllAreas));
            float surfaceY = refHit.position.y;
            NavMesh.RemoveNavMeshData(built);

            var pos = new Vector3(px, py, pz);
            var rot = Quaternion.Euler(rx, ry, rz);
            m_Data.Add(NavMesh.AddNavMeshData(data, pos, rot));

            var probes = new[]
            {
                new Vector3(0f, 0f, 0f),
                new Vector3(5f, 0f, 1f),
                new Vector3(5f, 0f, 10f),
                new Vector3(-10f, 0f, 10f),
                new Vector3(-10f, 0f, -10f),
                new Vector3(12f, 0f, -12f),
                new Vector3(0f, 0.35f, 8.5f),
                new Vector3(-7.3f, -0.25f, 4.2f),
            };

            foreach (var lp in probes)
            {
                var world = pos + rot * lp;
                Assert.True(NavMesh.SamplePosition(world, out var hit, 2.55f, NavMesh.AllAreas), $"probe {lp}");
                var localHit = Quaternion.Inverse(rot) * (hit.position - pos);
                Assert.InRange(Mathf.Abs(localHit.x - lp.x), 0f, 1e-3f);
                Assert.InRange(Mathf.Abs(localHit.y - surfaceY), 0f, 1e-3f);
                Assert.InRange(Mathf.Abs(localHit.z - lp.z), 0f, 1e-3f);
                Assert.InRange(Mathf.Abs(hit.distance - Mathf.Abs(lp.y - surfaceY)), 0f, 2e-3f);
            }

            // Outside the floor: small search fails, larger search snaps to the border.
            var outside = pos + rot * new Vector3(20f, 0f, 0f);
            Assert.False(NavMesh.SamplePosition(outside, out _, 1f, NavMesh.AllAreas));
            Assert.True(NavMesh.SamplePosition(outside, out var edgeHit, 6f, NavMesh.AllAreas));
            var localEdge = Quaternion.Inverse(rot) * (edgeHit.position - pos);
            Assert.InRange(localEdge.x, 15f, 16.5f);
            Assert.InRange(Mathf.Abs(localEdge.z), 0f, 0.1f);
        }

        [Theory]
        [MemberData(nameof(SurfacePoses))]
        public void CalculatePathRaycastAndClosestEdgeMatchFlatControlOnRotatedSurfaces(float px, float py, float pz, float rx, float ry, float rz)
        {
            var data = BuildWalledLevel();
            var built = NavMesh.AddNavMeshData(data);

            var pathEnds = new[]
            {
                (new Vector3(-7f, 0f, -6f), new Vector3(6.5f, 0f, 6.5f)),
                (new Vector3(-6f, 0f, 7f), new Vector3(6f, 0f, -7f)),
                (new Vector3(0f, 0f, -6.5f), new Vector3(0f, 0f, 6.5f)),
            };
            var expectedPathLen = new float[pathEnds.Length];
            var expectedPathEnd = new Vector3[pathEnds.Length];
            for (int i = 0; i < pathEnds.Length; i++)
            {
                var p = new NavMeshPath();
                Assert.True(NavMesh.CalculatePath(pathEnds[i].Item1, pathEnds[i].Item2, NavMesh.AllAreas, p));
                Assert.Equal(NavMeshPathStatus.PathComplete, p.status);
                expectedPathLen[i] = PathLength(p.corners);
                expectedPathEnd[i] = p.corners[p.corners.Length - 1];
            }

            var rayEnds = new[]
            {
                (new Vector3(-7f, 0f, -7f), new Vector3(7f, 0f, 7f)),
                (new Vector3(-7f, 0f, -7.2f), new Vector3(7.2f, 0f, -7.1f)),
            };
            var expectedRays = new (bool blocked, float dist, Vector3 pos, Vector3 normal)[rayEnds.Length];
            for (int i = 0; i < rayEnds.Length; i++)
            {
                bool blocked = NavMesh.Raycast(rayEnds[i].Item1, rayEnds[i].Item2, out var h, NavMesh.AllAreas);
                expectedRays[i] = (blocked, h.distance, h.position, h.normal);
            }

            Assert.True(NavMesh.FindClosestEdge(new Vector3(-5f, 0f, 0f), out var refEdge, NavMesh.AllAreas));
            NavMesh.RemoveNavMeshData(built);

            var pos = new Vector3(px, py, pz);
            var rot = Quaternion.Euler(rx, ry, rz);
            m_Data.Add(NavMesh.AddNavMeshData(data, pos, rot));

            for (int i = 0; i < pathEnds.Length; i++)
            {
                var p = new NavMeshPath();
                Assert.True(NavMesh.CalculatePath(pos + rot * pathEnds[i].Item1, pos + rot * pathEnds[i].Item2, NavMesh.AllAreas, p));
                Assert.Equal(NavMeshPathStatus.PathComplete, p.status);
                Assert.InRange(Mathf.Abs(PathLength(p.corners) - expectedPathLen[i]), 0f, 5e-3f);
                var expectedEnd = pos + rot * expectedPathEnd[i];
                Assert.True((p.corners[p.corners.Length - 1] - expectedEnd).magnitude < 5e-3f);
            }

            for (int i = 0; i < rayEnds.Length; i++)
            {
                bool blocked = NavMesh.Raycast(pos + rot * rayEnds[i].Item1, pos + rot * rayEnds[i].Item2, out var h, NavMesh.AllAreas);
                Assert.Equal(expectedRays[i].blocked, blocked);
                Assert.InRange(Mathf.Abs(h.distance - expectedRays[i].dist), 0f, 5e-3f);
                Assert.True((h.position - (pos + rot * expectedRays[i].pos)).magnitude < 5e-3f, $"ray {i} pos {h.position}");
                Assert.True((h.normal - rot * expectedRays[i].normal).magnitude < 1e-3f, $"ray {i} normal {h.normal}");
            }

            Assert.True(NavMesh.FindClosestEdge(pos + rot * new Vector3(-5f, 0f, 0f), out var edge, NavMesh.AllAreas));
            Assert.InRange(Mathf.Abs(edge.distance - refEdge.distance), 0f, 5e-3f);
            Assert.True((edge.position - (pos + rot * refEdge.position)).magnitude < 5e-3f);
            Assert.True((edge.normal - rot * refEdge.normal).magnitude < 1e-3f);
        }

        [Theory]
        [InlineData(0f, 0f, 0f, false)]
        [InlineData(-90f, 0f, 0f, false)]
        [InlineData(-90f, 0f, 0f, true)]
        [InlineData(35f, 25f, -20f, false)]
        [InlineData(35f, 25f, -20f, true)]
        public void AgentPlacementBaseOffsetAndLossyScaleFollowSurfaceUpAxis(float rx, float ry, float rz, bool coupled)
        {
            var data = BuildOpenFloor();
            var built = NavMesh.AddNavMeshData(data);
            Assert.True(NavMesh.SamplePosition(Vector3.zero, out var refHit, 2f, NavMesh.AllAreas));
            float surfaceY = refHit.position.y;
            NavMesh.RemoveNavMeshData(built);

            var rot = Quaternion.Euler(rx, ry, rz);
            var up = rot * Vector3.up;
            m_Data.Add(NavMesh.AddNavMeshData(data, Vector3.zero, rot));

            var localPoints = new[]
            {
                new Vector3(0f, 0f, 0f),
                new Vector3(5f, 0f, 1f),
                new Vector3(5f, 0f, 10f),
                new Vector3(-10f, 0f, 10f),
                new Vector3(-10f, 0f, -10f),
                new Vector3(12f, 0f, -12f),
                // Pure local +Z offset (world +Y on -90 deg X): world XZ distance to origin is 0.
                new Vector3(0f, 0f, 8f),
            };

            const float baseOffset = 0.11f;
            var scale = new Vector3(1.43f, 1.4151757f, 1f);
            var targetWorld = rot * new Vector3(0f, 0f, 0f);

            foreach (var lp in localPoints)
            {
                var go = new GameObject("agent");
                m_Objects.Add(go);
                go.SetActive(false);
                go.transform.position = rot * lp;
                go.transform.localScale = scale;
                var agent = go.AddComponent<NavMeshAgent>();
                agent.radius = 0.17f;
                agent.height = 0.21f;
                agent.baseOffset = baseOffset;
                go.SetActive(true);

                // Configure 2D-style decoupled flags after activation (same order as Awake scripts).
                agent.updateRotation = false;
                agent.updateUpAxis = false;
                agent.updatePosition = coupled;

                Assert.True(agent.isOnNavMesh, $"point {lp} not on NavMesh");

                var expectedGround = rot * new Vector3(lp.x, surfaceY, lp.z);
                var expectedNext = expectedGround + up * (baseOffset * scale.y);
                Assert.True((agent.nextPosition - expectedNext).magnitude < 2e-3f,
                    $"point {lp}: expected {expectedNext}, got {agent.nextPosition}");

                Assert.True(agent.SetDestination(targetWorld));
                AgentSystem.Step();
                AgentSystem.Step();

                float expectedDist = new Vector2(lp.x, lp.z).magnitude;
                if (expectedDist > 0.05f)
                {
                    Assert.True(agent.hasPath, $"point {lp} expected hasPath=true");
                    Assert.Equal(NavMeshPathStatus.PathComplete, agent.pathStatus);
                    // After 2 frames at dt=0.02 the agent has barely accelerated, so remainingDistance
                    // is close to initial Euclidean distance along the surface.
                    Assert.InRange(agent.remainingDistance, expectedDist - 0.05f, expectedDist + 0.05f);
                }
                else
                {
                    Assert.InRange(agent.remainingDistance, 0f, 0.02f);
                }

                if (coupled)
                {
                    Assert.True((agent.transform.position - agent.nextPosition).magnitude < 1e-3f);
                }
            }
        }

        [Theory]
        [InlineData(0f, 0f, 0f, true)]
        [InlineData(-90f, 0f, 0f, true)]
        [InlineData(-90f, 0f, 0f, false)]
        [InlineData(35f, 25f, -20f, true)]
        public void AgentWalksAvoidsAndArrivesOnRotatedSurfaces(float rx, float ry, float rz, bool autoBraking)
        {
            var data = BuildOpenFloor();
            var built = NavMesh.AddNavMeshData(data);
            Assert.True(NavMesh.SamplePosition(Vector3.zero, out var refHit, 2f, NavMesh.AllAreas));
            float surfaceY = refHit.position.y;
            NavMesh.RemoveNavMeshData(built);

            var rot = Quaternion.Euler(rx, ry, rz);
            var up = rot * Vector3.up;
            m_Data.Add(NavMesh.AddNavMeshData(data, Vector3.zero, rot));

            // Walker moves purely along local +Z (which is world +Y on -90 deg X!) past a blocker.
            var walkerGo = new GameObject("walker");
            m_Objects.Add(walkerGo);
            walkerGo.transform.position = rot * new Vector3(0f, surfaceY, -5f);
            var walker = walkerGo.AddComponent<NavMeshAgent>();
            walker.radius = 0.4f;
            walker.height = 1.5f;
            walker.speed = 4f;
            walker.acceleration = 20f;
            walker.autoBraking = autoBraking;
            walker.obstacleAvoidanceType = ObstacleAvoidanceType.HighQualityObstacleAvoidance;
            walker.updateUpAxis = false;
            walker.updateRotation = false;

            // Neighbour sitting slightly offset along the path to exercise avoidance & local boundary.
            var blockerGo = new GameObject("blocker");
            m_Objects.Add(blockerGo);
            blockerGo.transform.position = rot * new Vector3(0.25f, surfaceY, 0f);
            var blocker = blockerGo.AddComponent<NavMeshAgent>();
            blocker.radius = 0.4f;
            blocker.height = 1.5f;
            blocker.speed = 0f;
            blocker.avoidancePriority = 10;
            blocker.obstacleAvoidanceType = ObstacleAvoidanceType.HighQualityObstacleAvoidance;
            blocker.updateUpAxis = false;
            blocker.updateRotation = false;

            var destination = rot * new Vector3(0f, surfaceY, 5f);
            Assert.True(walker.isOnNavMesh);
            Assert.True(blocker.isOnNavMesh);
            Assert.True(walker.SetDestination(destination));

            bool deflected = false;
            bool arrived = false;
            for (int frame = 0; frame < 400; frame++)
            {
                AgentSystem.Step();
                var localPos = Quaternion.Inverse(rot) * walker.nextPosition;
                // Must stay locked on the rotated surface plane throughout the walk.
                Assert.InRange(Mathf.Abs(localPos.y - surfaceY), 0f, 5e-3f);
                if (Mathf.Abs(localPos.x) > 0.1f) deflected = true;
                if (frame > 5 && (walker.nextPosition - destination).magnitude < 0.05f && walker.velocity == Vector3.zero)
                {
                    arrived = true;
                    break;
                }
            }

            Assert.True(deflected, "walker should steer around the neighbour in the surface plane");
            Assert.True(arrived, $"walker did not arrive: pos={Quaternion.Inverse(rot) * walker.nextPosition}, rem={walker.remainingDistance}");
            Assert.InRange(Mathf.Abs(Vector3.Dot(walker.nextPosition, up) - surfaceY), 0f, 5e-3f);
        }

        [Theory]
        [InlineData(-90f, 0f, 0f)]
        [InlineData(35f, 25f, -20f)]
        public void AgentMoveNextPositionAndWarpStayConstrainedToRotatedSurface(float rx, float ry, float rz)
        {
            var data = BuildOpenFloor();
            var built = NavMesh.AddNavMeshData(data);
            Assert.True(NavMesh.SamplePosition(Vector3.zero, out var refHit, 2f, NavMesh.AllAreas));
            float surfaceY = refHit.position.y;
            NavMesh.RemoveNavMeshData(built);

            var rot = Quaternion.Euler(rx, ry, rz);
            var up = rot * Vector3.up;
            m_Data.Add(NavMesh.AddNavMeshData(data, Vector3.zero, rot));

            var go = new GameObject("mover");
            m_Objects.Add(go);
            go.transform.position = rot * new Vector3(0f, surfaceY, 0f);
            var agent = go.AddComponent<NavMeshAgent>();
            agent.baseOffset = 0.2f;
            agent.updateUpAxis = false;
            agent.updateRotation = false;
            Assert.True(agent.isOnNavMesh);

            // Move along local +Z (world +Y on -90 deg X).
            agent.Move(rot * new Vector3(0f, 0f, 3f));
            var afterMove = Quaternion.Inverse(rot) * (agent.nextPosition - up * agent.baseOffset);
            Assert.InRange(Mathf.Abs(afterMove.x), 0f, 1e-3f);
            Assert.InRange(Mathf.Abs(afterMove.y - surfaceY), 0f, 1e-3f);
            Assert.InRange(Mathf.Abs(afterMove.z - 3f), 0f, 1e-3f);

            // nextPosition setter moves along the surface and preserves baseOffset along up.
            agent.nextPosition = rot * new Vector3(-4f, surfaceY, 6f) + up * agent.baseOffset;
            var afterSet = Quaternion.Inverse(rot) * (agent.nextPosition - up * agent.baseOffset);
            Assert.InRange(Mathf.Abs(afterSet.x - (-4f)), 0f, 1e-3f);
            Assert.InRange(Mathf.Abs(afterSet.y - surfaceY), 0f, 1e-3f);
            Assert.InRange(Mathf.Abs(afterSet.z - 6f), 0f, 1e-3f);

            // Warp to another quadrant of the rotated surface.
            Assert.True(agent.Warp(rot * new Vector3(8f, surfaceY, -7f)));
            var afterWarp = Quaternion.Inverse(rot) * (agent.nextPosition - up * agent.baseOffset);
            Assert.InRange(Mathf.Abs(afterWarp.x - 8f), 0f, 1e-3f);
            Assert.InRange(Mathf.Abs(afterWarp.y - surfaceY), 0f, 1e-3f);
            Assert.InRange(Mathf.Abs(afterWarp.z - (-7f)), 0f, 1e-3f);
        }

        [Theory]
        [InlineData(-90f, 0f, 0f)]
        [InlineData(0f, 0f, 90f)]
        [InlineData(35f, 25f, -20f)]
        public void UnmeasuredReleasePreservesRotatedSurfacePathsAndPlacement(float rx, float ry, float rz)
        {
            using var pinned = TestRelease.Pin(TestRelease.Unmeasured);
            var level = BuildWalledLevel();
            var built = NavMesh.AddNavMeshData(level);
            var refPath = new NavMeshPath();
            Assert.True(NavMesh.CalculatePath(new Vector3(-7f, 0f, -6f), new Vector3(6.5f, 0f, 6.5f), NavMesh.AllAreas, refPath));
            float expectedLen = PathLength(refPath.corners);
            Assert.True(NavMesh.SamplePosition(Vector3.zero, out var refHit, 2f, NavMesh.AllAreas));
            float surfaceY = refHit.position.y;
            NavMesh.RemoveNavMeshData(built);

            var rot = Quaternion.Euler(rx, ry, rz);
            var up = rot * Vector3.up;
            m_Data.Add(NavMesh.AddNavMeshData(level, Vector3.zero, rot));

            var path = new NavMeshPath();
            Assert.True(NavMesh.CalculatePath(rot * new Vector3(-7f, 0f, -6f), rot * new Vector3(6.5f, 0f, 6.5f), NavMesh.AllAreas, path));
            Assert.Equal(NavMeshPathStatus.PathComplete, path.status);
            Assert.InRange(Mathf.Abs(PathLength(path.corners) - expectedLen), 0f, 5e-3f);

            var go = new GameObject("unmeasured-agent");
            m_Objects.Add(go);
            go.SetActive(false);
            go.transform.position = rot * new Vector3(-5f, 0f, 2f);
            go.transform.localScale = new Vector3(1.2f, 1.4f, 1f);
            var agent = go.AddComponent<NavMeshAgent>();
            agent.radius = 0.2f;
            agent.baseOffset = 0.15f;
            go.SetActive(true);
            agent.updateRotation = false;
            agent.updateUpAxis = false;

            Assert.True(agent.isOnNavMesh);
            var expectedNext = rot * new Vector3(-5f, surfaceY, 2f) + up * (0.15f * 1.4f);
            Assert.True((agent.nextPosition - expectedNext).magnitude < 2e-3f,
                $"expected {expectedNext}, got {agent.nextPosition}");
        }

        [Fact]
        public void RejoinDoesNotPullDeferredAgentBackToTransformOnRotatedSurface()
        {
            var data = BuildOpenFloor();
            var rot = Quaternion.Euler(-90f, 0f, 0f);
            var up = rot * Vector3.up;
            m_Data.Add(NavMesh.AddNavMeshData(data, Vector3.zero, rot));
            Assert.True(NavMesh.SamplePosition(Vector3.zero, out var refHit, 2f, NavMesh.AllAreas));
            float surfaceZ = refHit.position.z;

            var go = new GameObject("rejoin-agent");
            m_Objects.Add(go);
            go.transform.position = new Vector3(0f, 0f, 0f);
            var agent = go.AddComponent<NavMeshAgent>();
            agent.baseOffset = 0.15f;
            agent.updateRotation = false;
            agent.updateUpAxis = false;
            Assert.True(agent.isOnNavMesh);

            // Move agent along the surface while decoupled from transform, then re-enable
            // updatePosition (which defers transform sync) and force a NavMesh rebuild (Rejoin).
            agent.updatePosition = false;
            var movedPos = new Vector3(4f, 3f, surfaceZ) + up * agent.baseOffset;
            agent.nextPosition = movedPos;
            Assert.True((agent.nextPosition - movedPos).magnitude < 2e-3f);
            agent.updatePosition = true;

            // Adding a second surface forces AgentSystem.SyncWorld() -> Rejoin().
            var extra = NavMesh.AddNavMeshData(data, new Vector3(100f, 0f, 0f), rot);
            m_Data.Add(extra);
            Assert.True(agent.isOnNavMesh);
            // Rejoin must NOT set m_PlacementMovePending and pull the agent back to transform (0,0,0).
            Assert.True((agent.nextPosition - movedPos).magnitude < 2e-3f,
                $"Rejoin pulled deferred agent from {movedPos} to {agent.nextPosition}");
        }

        [Theory]
        [InlineData(TestRelease.Measured, NavMeshObstacleShape.Box)]
        [InlineData(TestRelease.Measured, NavMeshObstacleShape.Capsule)]
        [InlineData(TestRelease.Unmeasured, NavMeshObstacleShape.Box)]
        [InlineData(TestRelease.Unmeasured, NavMeshObstacleShape.Capsule)]
        public void BoxAndCapsuleObstacleAvoidanceWorksOnRotatedSurface(string release, NavMeshObstacleShape shape)
        {
            using var pinned = TestRelease.Pin(release);
            var data = BuildOpenFloor();
            var rot = Quaternion.Euler(-90f, 0f, 0f);
            m_Data.Add(NavMesh.AddNavMeshData(data, Vector3.zero, rot));
            Assert.True(NavMesh.SamplePosition(Vector3.zero, out var refHit, 2f, NavMesh.AllAreas));
            float surfaceZ = refHit.position.z;

            var walkerGo = new GameObject("walker");
            m_Objects.Add(walkerGo);
            walkerGo.transform.position = new Vector3(0f, -5f, surfaceZ);
            var walker = walkerGo.AddComponent<NavMeshAgent>();
            walker.radius = 0.4f;
            walker.height = 1.5f;
            walker.speed = 4f;
            walker.acceleration = 20f;
            walker.obstacleAvoidanceType = ObstacleAvoidanceType.HighQualityObstacleAvoidance;
            walker.updateRotation = false;
            walker.updateUpAxis = false;

            var obsGo = new GameObject("obstacle");
            m_Objects.Add(obsGo);
            obsGo.transform.position = new Vector3(0.2f, 0f, surfaceZ);
            obsGo.transform.rotation = rot;
            var obs = obsGo.AddComponent<NavMeshObstacle>();
            obs.shape = shape;
            obs.carving = false;
            obs.size = new Vector3(1.2f, 2f, 1.2f);
            obs.radius = 0.6f;
            obs.height = 2f;

            var target = new Vector3(0f, 5f, surfaceZ);
            Assert.True(walker.SetDestination(target));
            bool deflected = false;
            bool arrived = false;
            for (int f = 0; f < 400; f++)
            {
                AgentSystem.Step();
                if (Mathf.Abs(walker.nextPosition.x) > 0.25f) deflected = true;
                if (f > 5 && (walker.nextPosition - target).magnitude < 0.08f && walker.velocity == Vector3.zero)
                {
                    arrived = true;
                    break;
                }
            }
            Assert.True(deflected, $"walker should deflect around {shape} obstacle on -90 deg X surface ({release})");
            Assert.True(arrived, $"walker should reach destination past {shape} obstacle ({release})");
        }

        [Fact]
        public void Crowded2DRotatedArenaPreservesLocalNeighboursAcrossSameXColumn()
        {
            var data = NavMeshBuilder.BuildNavMeshData(SmallTiles(), new List<NavMeshBuildSource>
            {
                Box(new Vector3(0f, -0.05f, 0f), new Vector3(12f, 0.1f, 90f), 0),
            }, new Bounds(Vector3.zero, new Vector3(16f, 10f, 96f)), Vector3.zero, Quaternion.identity);
            var rot = Quaternion.Euler(-90f, 0f, 0f);
            m_Data.Add(NavMesh.AddNavMeshData(data, Vector3.zero, rot));
            Assert.True(NavMesh.SamplePosition(Vector3.zero, out var refHit, 2f, NavMesh.AllAreas));
            float surfaceZ = refHit.position.z;

            // Place 72 distant idle agents in the exact same world-X column (x=0, far away along Y)
            // so a 1D world-XZ proximity grid would saturate its 64-candidate cap and evict the nearby blocker.
            for (int i = 0; i < 72; i++)
            {
                float y = (i < 36 ? -40f + i * 0.6f : 18f + (i - 36) * 0.6f);
                var decGo = new GameObject($"crowd-{i}");
                m_Objects.Add(decGo);
                decGo.transform.position = new Vector3(0f, y, surfaceZ);
                var dec = decGo.AddComponent<NavMeshAgent>();
                dec.radius = 0.3f;
                dec.speed = 0f;
                dec.avoidancePriority = 10;
                dec.updateRotation = false;
                dec.updateUpAxis = false;
            }

            var walkerGo = new GameObject("walker");
            m_Objects.Add(walkerGo);
            walkerGo.transform.position = new Vector3(0f, -4f, surfaceZ);
            var walker = walkerGo.AddComponent<NavMeshAgent>();
            walker.radius = 0.4f;
            walker.speed = 4f;
            walker.acceleration = 20f;
            walker.obstacleAvoidanceType = ObstacleAvoidanceType.HighQualityObstacleAvoidance;
            walker.updateRotation = false;
            walker.updateUpAxis = false;

            var blockerGo = new GameObject("blocker");
            m_Objects.Add(blockerGo);
            blockerGo.transform.position = new Vector3(0.2f, 0f, surfaceZ);
            var blocker = blockerGo.AddComponent<NavMeshAgent>();
            blocker.radius = 0.45f;
            blocker.speed = 0f;
            blocker.avoidancePriority = 5;
            blocker.updateRotation = false;
            blocker.updateUpAxis = false;

            var target = new Vector3(0f, 4f, surfaceZ);
            Assert.True(walker.SetDestination(target));
            bool deflected = false;
            for (int f = 0; f < 250; f++)
            {
                AgentSystem.Step();
                if (Mathf.Abs(walker.nextPosition.x) > 0.15f)
                {
                    deflected = true;
                    break;
                }
            }
            Assert.True(deflected, "walker should still see nearby blocker in crowded 2D XY column");
        }

        [Theory]
        [InlineData(0f)]
        [InlineData(2.5f)]
        public void PointAndWideOffMeshLinksAttachTraverseAndRejoinOnRotatedSurface(float width)
        {
            var island = NavMeshBuilder.BuildNavMeshData(SmallTiles(), new List<NavMeshBuildSource>
            {
                Box(new Vector3(0f, -0.05f, 0f), new Vector3(8f, 0.1f, 8f), 0),
            }, new Bounds(Vector3.zero, new Vector3(12f, 10f, 12f)), Vector3.zero, Quaternion.identity);

            var rot = Quaternion.Euler(-90f, 0f, 0f);
            // Two separate 2D islands stacked vertically along world Y (gap from y=4 to y=6).
            var posA = new Vector3(0f, 0f, 0f);
            var posB = new Vector3(0f, 10f, 0f);
            m_Data.Add(NavMesh.AddNavMeshData(island, posA, rot));
            m_Data.Add(NavMesh.AddNavMeshData(island, posB, rot));
            Assert.True(NavMesh.SamplePosition(posA, out var hitA, 2f, NavMesh.AllAreas));
            float surfaceZ = hitA.position.z;

            var invRot = Quaternion.Inverse(rot);
            var link = NavMesh.AddLink(new NavMeshLinkData
            {
                startPosition = invRot * new Vector3(0f, 3.2f, surfaceZ),
                endPosition = invRot * new Vector3(0f, 6.8f, surfaceZ),
                width = width,
                bidirectional = true,
                costModifier = -1f,
                area = 0,
            }, Vector3.zero, rot);

            try
            {
                var path = new NavMeshPath();
                Assert.True(NavMesh.CalculatePath(new Vector3(0f, -1f, surfaceZ), new Vector3(0f, 11f, surfaceZ), NavMesh.AllAreas, path));
                Assert.Equal(NavMeshPathStatus.PathComplete, path.status);
                Assert.True(path.corners.Length >= 4, $"expected link path with >=4 corners, got {path.corners.Length}");

                // Manual link traversal + Rejoin check while waiting at link entry.
                var go = new GameObject("link-agent");
                m_Objects.Add(go);
                go.transform.position = new Vector3(0.5f, 2.5f, surfaceZ);
                var agent = go.AddComponent<NavMeshAgent>();
                agent.speed = 5f;
                agent.acceleration = 30f;
                agent.autoTraverseOffMeshLink = false;
                agent.updateRotation = false;
                agent.updateUpAxis = false;
                Assert.True(agent.SetDestination(new Vector3(0.5f, 11f, surfaceZ)));

                bool reachedLink = false;
                for (int f = 0; f < 120; f++)
                {
                    AgentSystem.Step();
                    if (agent.isOnOffMeshLink)
                    {
                        reachedLink = true;
                        break;
                    }
                }
                Assert.True(reachedLink, $"agent should reach {(width > 0f ? "wide" : "point")} link on -90 deg X surface");

                // Trigger a NavMesh rebuild while waiting on link, then complete and walk to goal.
                var extra = NavMesh.AddNavMeshData(island, new Vector3(50f, 0f, 0f), rot);
                m_Data.Add(extra);
                AgentSystem.Step();
                Assert.True(agent.isOnOffMeshLink);
                agent.CompleteOffMeshLink();
                Assert.False(agent.isOnOffMeshLink);

                bool arrived = false;
                for (int f = 0; f < 200; f++)
                {
                    AgentSystem.Step();
                    if ((agent.nextPosition - new Vector3(0.5f, 11f, surfaceZ)).magnitude < 0.2f)
                    {
                        arrived = true;
                        break;
                    }
                }
                Assert.True(arrived, "agent should finish crossing onto second rotated island");
            }
            finally
            {
                NavMesh.RemoveLink(link);
            }
        }

        [Theory]
        [InlineData(-90f, 0f, 0f)]
        [InlineData(35f, 25f, -20f)]
        public void UpdateUpAxisAndUpdateRotationAlignAgentOnRotatedSurface(float rx, float ry, float rz)
        {
            var data = BuildOpenFloor();
            var rot = Quaternion.Euler(rx, ry, rz);
            var up = rot * Vector3.up;
            m_Data.Add(NavMesh.AddNavMeshData(data, Vector3.zero, rot));
            Assert.True(NavMesh.SamplePosition(Vector3.zero, out var refHit, 2f, NavMesh.AllAreas));

            var go = new GameObject("oriented-agent");
            m_Objects.Add(go);
            go.transform.position = refHit.position;
            var agent = go.AddComponent<NavMeshAgent>();
            agent.speed = 4f;
            agent.acceleration = 20f;
            agent.angularSpeed = 720f;
            agent.updateUpAxis = true;
            agent.updateRotation = true;
            Assert.True(agent.isOnNavMesh);

            var dest = rot * new Vector3(6f, 0f, 0f);
            var expectedForward = (rot * Vector3.right).normalized;
            Assert.True(agent.SetDestination(dest));
            for (int f = 0; f < 40; f++) AgentSystem.Step();

            if (Compat.NavMeshOrientationMeasured)
            {
                Assert.True(Vector3.Dot(go.transform.up, up) > 0.99f,
                    $"expected transform.up aligned to {up}, got {go.transform.up}");
                Assert.True(Vector3.Dot(go.transform.forward, expectedForward) > 0.95f,
                    $"expected transform.forward aligned to {expectedForward}, got {go.transform.forward}");
            }
            else
            {
                Assert.True(Vector3.Dot(go.transform.up, Vector3.up) > 0.99f,
                    $"unmeasured release keeps world up, got {go.transform.up}");
            }
        }

        [Fact]
        public void SetLocalVertsRebuildsDetailVertsForRotatedTileLookup()
        {
            var data = BuildOpenFloor();
            var rot = Quaternion.Euler(-90f, 0f, 0f);
            var inst = NavMesh.AddNavMeshData(data, new Vector3(3f, -2f, 1f), rot);
            m_Data.Add(inst);

            var surface = NavWorld.Get(0);
            Assert.NotNull(surface);
            Assert.True(NavMesh.SamplePosition(new Vector3(3f, -2f, 1f), out var beforeHit, 2f, NavMesh.AllAreas));

            // Simulate a carved tile on a moved/rotated surface losing its original local arrays and
            // rebuilding them via DtSurface.SetLocalVerts (which also rebuilds localDetailVerts).
            var mesh = surface.Mesh;
            for (int i = 0; i < mesh.GetMaxTiles(); i++)
            {
                var tile = mesh.GetTile(i);
                if (tile?.data?.surface == null) continue;
                tile.data.localVerts = null;
                tile.data.localDetailVerts = null;
                tile.data.surface.SetLocalVerts(tile.data);
                if (tile.data.detailVerts != null && tile.data.detailVerts.Length > 0)
                    Assert.Equal(tile.data.detailVerts.Length, tile.data.localDetailVerts.Length);
            }

            Assert.True(NavMesh.SamplePosition(new Vector3(3f, -2f, 1f), out var afterHit, 2f, NavMesh.AllAreas));
            Assert.True((afterHit.position - beforeHit.position).magnitude < 1e-3f,
                $"expected {beforeHit.position}, got {afterHit.position}");
        }

        static float PathLength(Vector3[] corners)
        {
            float length = 0f;
            for (int i = 1; i < corners.Length; i++) length += Vector3.Distance(corners[i - 1], corners[i]);
            return length;
        }
    }
}
