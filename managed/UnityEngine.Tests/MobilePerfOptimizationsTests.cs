using System;
using System.Collections.Generic;
using Unbound.Runtime;
using Unbound.Runtime.Humanoid;
using Unbound.Runtime.Playables;
using Unbound.Runtime.Profiling;
using UnityEngine.AI;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public sealed class MobilePerfOptimizationsTests : IDisposable
    {
        readonly List<GameObject> m_Objects = new List<GameObject>();
        readonly List<NavMeshDataInstance> m_NavData = new List<NavMeshDataInstance>();
        readonly SimulationMode m_PrevSimMode;
        readonly Vector3 m_PrevGravity;
        readonly bool m_PrevAutoSync;
        readonly bool m_PrevCallbacks;

        public MobilePerfOptimizationsTests()
        {
            m_PrevSimMode = Physics.simulationMode;
            m_PrevGravity = Physics.gravity;
            m_PrevAutoSync = Physics.autoSyncTransforms;
            m_PrevCallbacks = Physics.invokeCollisionCallbacks;
            Physics.simulationMode = SimulationMode.Script;
            Physics.gravity = new Vector3(0f, -9.81f, 0f);
            Physics.autoSyncTransforms = true;
            Physics.invokeCollisionCallbacks = true;
            for (int i = 0; i < 32; i++)
                for (int j = 0; j < 32; j++)
                    Physics.IgnoreLayerCollision(i, j, false);
        }

        public void Dispose()
        {
            foreach (var d in m_NavData) NavMesh.RemoveNavMeshData(d);
            foreach (var go in m_Objects)
                if (go != null) Object.DestroyImmediate(go);
            for (int i = 0; i < 32; i++)
                for (int j = 0; j < 32; j++)
                    Physics.IgnoreLayerCollision(i, j, false);
            Physics.simulationMode = m_PrevSimMode;
            Physics.gravity = m_PrevGravity;
            Physics.autoSyncTransforms = m_PrevAutoSync;
            Physics.invokeCollisionCallbacks = m_PrevCallbacks;
        }

        GameObject Track(GameObject go)
        {
            m_Objects.Add(go);
            return go;
        }

        sealed class CollisionRecorder : MonoBehaviour
        {
            public int Enters;
            void OnCollisionEnter(Collision c) => Enters++;
        }

        [Fact]
        public void ReparentingColliderOntoRigidbodyRefreshesContactRequests()
        {
            var floor = Track(new GameObject("Floor"));
            floor.transform.position = new Vector3(0f, -0.5f, 0f);
            var floorCol = floor.AddComponent<BoxCollider>();
            floorCol.size = new Vector3(20f, 1f, 20f);

            var bodyGo = Track(new GameObject("Body"));
            bodyGo.transform.position = new Vector3(0f, 1.5f, 0f);
            bodyGo.AddComponent<Rigidbody>();
            var recorder = bodyGo.AddComponent<CollisionRecorder>();

            var orphanColGo = Track(new GameObject("OrphanCol"));
            orphanColGo.transform.position = new Vector3(10f, 10f, 0f);
            orphanColGo.AddComponent<BoxCollider>();

            // Warm cached contact request scan before reparenting.
            Physics.Simulate(0.02f);

            // Reparent static collider onto the Rigidbody so it becomes a compound shape on bodyGo.
            orphanColGo.transform.SetParent(bodyGo.transform, worldPositionStays: false);
            orphanColGo.transform.localPosition = Vector3.zero;
            bodyGo.transform.position = new Vector3(0f, 1.1f, 0f);

            for (int i = 0; i < 40 && recorder.Enters == 0; i++)
                Physics.Simulate(0.02f);

            Assert.True(recorder.Enters > 0, "Reparenting a collider onto a Rigidbody with OnCollisionEnter must refresh contact report flags.");
        }

        [Fact]
        public void PhysicsLayerAndMaterialChangesInvalidateCachedSync()
        {
            const int FloorLayer = 8;
            const int IgnoredLayer = 9;
            Physics.IgnoreLayerCollision(FloorLayer, IgnoredLayer, true);

            var floor = Track(new GameObject("LayerFloor"));
            floor.layer = FloorLayer;
            floor.transform.position = new Vector3(0f, -0.5f, 0f);
            floor.AddComponent<BoxCollider>().size = new Vector3(20f, 1f, 20f);

            var ball = Track(new GameObject("LayerBall"));
            ball.layer = FloorLayer;
            ball.transform.position = new Vector3(0f, 0.52f, 0f);
            var rb = ball.AddComponent<Rigidbody>();
            var col = ball.AddComponent<SphereCollider>();
            col.radius = 0.5f;

            // Warm cached layer & material sync versions while ball rests on floor.
            for (int i = 0; i < 10; i++) Physics.Simulate(0.02f);
            Assert.True(ball.transform.position.y > 0.35f, $"Ball should rest on floor before layer change, y={ball.transform.position.y}");

            // Mutate GameObject.layer -> cached layer sync must invalidate and refilter.
            ball.layer = IgnoredLayer;
            rb.WakeUp();
            for (int i = 0; i < 25; i++) Physics.Simulate(0.02f);
            Assert.True(ball.transform.position.y < -0.5f, $"Ball on ignored layer must fall through floor, y={ball.transform.position.y}");

            // Control: mutate PhysicsMaterial properties after warming cached material version.
            ball.layer = FloorLayer;
            var mat = new PhysicsMaterial("TestMat")
            {
                bounciness = 0f,
                bounceCombine = PhysicsMaterialCombine.Maximum,
            };
            col.sharedMaterial = mat;
            ball.transform.position = new Vector3(0f, 3f, 0f);
            rb.linearVelocity = Vector3.zero;
            Physics.Simulate(0.02f); // warms LastMaterialSyncVersion

            mat.bounciness = 0.9f;
            float maxUpwardVy = 0f;
            for (int i = 0; i < 80; i++)
            {
                Physics.Simulate(0.02f);
                if (rb.linearVelocity.y > maxUpwardVy) maxUpwardVy = rb.linearVelocity.y;
            }
            Assert.True(maxUpwardVy > 3f, $"Mutated PhysicsMaterial.bounciness must propagate to native shape, maxUpwardVy={maxUpwardVy}");
        }

        [Fact]
        public void WheelTopologyVersionTracksReparentSiblingOrderAndDisabledInstantiation()
        {
            var car = Track(new GameObject("Car"));
            car.AddComponent<Rigidbody>();
            var w0 = Track(new GameObject("W0"));
            w0.transform.SetParent(car.transform, false);
            w0.AddComponent<WheelCollider>();
            var w1 = Track(new GameObject("W1"));
            w1.transform.SetParent(car.transform, false);
            w1.AddComponent<WheelCollider>();

            Physics.Simulate(0.02f);

            // Control 1: sibling reorder bumps wheel topology version.
            long v0 = PhysicsWorld.WheelTopologyVersion;
            w1.transform.SetSiblingIndex(0);
            Assert.True(PhysicsWorld.WheelTopologyVersion > v0, "SetSiblingIndex must bump WheelTopologyVersion.");

            // Control 2: reparenting a WheelCollider onto the vehicle bumps version.
            var w2 = Track(new GameObject("W2"));
            w2.AddComponent<WheelCollider>();
            long v1 = PhysicsWorld.WheelTopologyVersion;
            w2.transform.SetParent(car.transform, false);
            Assert.True(PhysicsWorld.WheelTopologyVersion > v1, "Reparenting WheelCollider must bump WheelTopologyVersion.");

            // Control 3: instantiating a disabled WheelCollider prefab bumps version.
            var prefab = Track(new GameObject("DisabledWheelPrefab"));
            prefab.SetActive(false);
            prefab.AddComponent<WheelCollider>();
            long v2 = PhysicsWorld.WheelTopologyVersion;
            var clone = Track(Object.Instantiate(prefab, car.transform));
            Assert.False(clone.activeSelf);
            Assert.True(PhysicsWorld.WheelTopologyVersion > v2, "Instantiating a disabled WheelCollider must bump WheelTopologyVersion.");
        }

        [Fact]
        public void NavMeshPooledQueryStartEqualsEndAndPartialPath()
        {
            var sources = new List<NavMeshBuildSource>
            {
                new NavMeshBuildSource
                {
                    shape = NavMeshBuildSourceShape.Box,
                    size = new Vector3(12f, 1f, 12f),
                    transform = Matrix4x4.Translate(new Vector3(0f, -0.5f, 0f)),
                    area = 0,
                },
                new NavMeshBuildSource
                {
                    shape = NavMeshBuildSourceShape.Box,
                    size = new Vector3(6f, 1f, 6f),
                    transform = Matrix4x4.Translate(new Vector3(22f, -0.5f, 0f)),
                    area = 0,
                },
            };
            var data = NavMeshBuilder.BuildNavMeshData(
                NavMesh.GetSettingsByID(0),
                sources,
                new Bounds(new Vector3(10f, 0f, 0f), new Vector3(40f, 6f, 20f)),
                Vector3.zero,
                Quaternion.identity);
            m_NavData.Add(NavMesh.AddNavMeshData(data));

            // 1. Run a multi-step query to populate and return a pooled DtNavMeshQuery.
            var path1 = new NavMeshPath();
            Assert.True(NavMesh.CalculatePath(new Vector3(-4f, 0f, -4f), new Vector3(4f, 0f, 4f), NavMesh.AllAreas, path1));
            Assert.Equal(NavMeshPathStatus.PathComplete, path1.status);
            Assert.True(path1.corners.Length >= 2);

            // 2. Immediately run start == end on the reused pooled query (must not observe stale nodes).
            var samePoint = new Vector3(1f, 0f, 1f);
            var path2 = new NavMeshPath();
            Assert.True(NavMesh.CalculatePath(samePoint, samePoint, NavMesh.AllAreas, path2));
            Assert.Equal(NavMeshPathStatus.PathComplete, path2.status);
            Assert.True(path2.corners.Length >= 1);
            Assert.True(Vector3.Distance(path2.corners[path2.corners.Length - 1], samePoint) < 0.25f);

            // 3. Control: disconnected island yields PathPartial ending near the reachable island edge.
            var path3 = new NavMeshPath();
            Assert.True(NavMesh.CalculatePath(new Vector3(0f, 0f, 0f), new Vector3(22f, 0f, 0f), NavMesh.AllAreas, path3));
            Assert.Equal(NavMeshPathStatus.PathPartial, path3.status);
            Assert.True(path3.corners.Length >= 2);
            Assert.True(path3.corners[path3.corners.Length - 1].x < 7f);
        }

        [Fact]
        public void AnimationSingleLayerPlacedGoalsMatchesCombineLayersOnZeroAndNormalQuaternions()
        {
            var go = Track(new GameObject("HumanGoalTest"));
            var animator = go.AddComponent<Animator>();
            var bindings = new AnimationBindings(go);
            int rootQCurve = HumanClipImport.RootFirst + 3;
            for (int k = 0; k < 4; k++)
            {
                int ch = bindings.FloatCount;
                var grp = new HumanCurveGroup(animator, rootQCurve + k) { First = ch };
                bindings.Groups.Add(grp);
                bindings.FloatOwner[ch] = grp;
                bindings.Defaults[ch] = k == 3 ? 1f : 0f;
                bindings.FloatCount++;
            }
            Assert.True(bindings.HumanRotationStart(0));

            void Verify(float qx, float qy, float qz, float qw, float ex, float ey, float ez, float ew)
            {
                var pose = new AnimationPose();
                pose.Reset(bindings.FloatCount, bindings.ObjectCount);
                pose.Value[0] = qx; pose.Value[1] = qy; pose.Value[2] = qz; pose.Value[3] = qw;
                pose.Weight[0] = 1f; pose.Weight[1] = 1f; pose.Weight[2] = 1f; pose.Weight[3] = 1f;
                pose.Total = 1f;

                var layers = new[] { new LayerPose { AnimationPose = pose, Weight = 1f } };

                var combined = new float[4];
                var combinedAnim = new bool[4];
                PoseWriter.CombineLayers(bindings, layers, 1, combined, combinedAnim, overDefaults: true, placedGoals: true);

                var stream = new AnimStream();
                stream.PrepareForWriteLayers(bindings);
                PoseWriter.WriteLayers(bindings, layers, 1, stream: stream, placedGoals: true);

                for (int k = 0; k < 4; k++)
                {
                    Assert.Equal(combined[k], stream.Values[k], 5);
                }
                Assert.Equal(ex, stream.Values[0], 4);
                Assert.Equal(ey, stream.Values[1], 4);
                Assert.Equal(ez, stream.Values[2], 4);
                Assert.Equal(ew, stream.Values[3], 4);
            }

            // Zero quaternion must fall back to identity (0, 0, 0, 1) in both paths.
            Verify(0f, 0f, 0f, 0f, 0f, 0f, 0f, 1f);
            // Non-unit normal quaternion must normalize identically in both paths.
            Verify(0f, 2f, 0f, 2f, 0f, MathF.Sqrt(0.5f), 0f, MathF.Sqrt(0.5f));
        }

        [Fact]
        public void AnimationCompiledSamplePlanHandlesGoalCurvesAndAlternation()
        {
            var clip = new AnimationClip { name = "GoalPlanClip" };
            clip.SetCurve("", typeof(Animator), "RootT.x", AnimationCurve.Constant(0f, 1f, 3.25f));
            clip.SetCurve("", typeof(Animator), "RootT.y", AnimationCurve.Linear(0f, 1f, 1f, 5f));

            var bound = new BoundClip
            {
                Clip = clip,
                Float = new[] { 0, 1 },
                Object = Array.Empty<int>(),
            };
            int[] goalSlots = new[] { BoundClip.BodySlot - 0, BoundClip.BodySlot - 1 };

            var goalPlan = bound.GetSamplePlan(goalSlots);
            Assert.True(goalPlan.CanUseFastPath);
            Assert.Single(goalPlan.GoalConstants);
            Assert.Single(goalPlan.GoalScalars);
            Assert.Empty(goalPlan.Constants);
            Assert.Empty(goalPlan.Scalars);

            // Alternating between goals != null and goals == null returns distinct cached plans.
            var normalPlan = bound.GetSamplePlan(null);
            Assert.True(normalPlan.CanUseFastPath);
            Assert.Empty(normalPlan.GoalConstants);
            Assert.Empty(normalPlan.GoalScalars);
            Assert.Single(normalPlan.Constants);
            Assert.Single(normalPlan.Scalars);
            Assert.Same(goalPlan, bound.GetSamplePlan(goalSlots));
            Assert.Same(normalPlan, bound.GetSamplePlan(null));
        }

        [Fact]
        public void MeshHasGraphicsBufferSyncReflectsActiveSources()
        {
            var mesh = new Mesh();
            mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
            mesh.triangles = new[] { 0, 1, 2 };
            Assert.False(mesh.HasGraphicsBufferSync);

            var src = new Mesh();
            src.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
            src.triangles = new[] { 0, 1, 2 };

            // Bufferless source link (inactive, no GPU buffers on source) keeps fast path false.
            mesh.ShareDrawIndices(src);
            Assert.False(mesh.HasGraphicsBufferSync);

            // Requesting a GPU vertex buffer on the source flips HasGraphicsBufferSync to true.
            using var vb = src.GetVertexBuffer(0);
            Assert.True(src.HasGraphicsBufferSync);
            Assert.True(mesh.HasGraphicsBufferSync);
        }

        [Fact]
        public void StageProfileTestScopeDoesNotLeakDetailedTiming()
        {
            bool prevDetailed = ProfilerCore.DetailedTimingEnabled;
            ProfilerCore.DetailedTimingEnabled = false;
            try
            {
                Assert.False(ProfilerCore.DetailedTimingActive);
                using (StageProfile.OverrideForTests(true, _ => { }))
                {
                    Assert.True(ProfilerCore.DetailedTimingActive);
                    Assert.False(ProfilerCore.DetailedTimingEnabled);
                }
                Assert.False(ProfilerCore.DetailedTimingActive);
                Assert.False(ProfilerCore.DetailedTimingEnabled);
            }
            finally
            {
                ProfilerCore.DetailedTimingEnabled = prevDetailed;
            }
        }
    }
}
