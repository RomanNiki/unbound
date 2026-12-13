using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Collections;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Rendering;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Frames")]
    public unsafe class RenderWorldCullingTests
    {
        [Fact]
        public void NativeRenderWorldStructLayoutsMatchRust()
        {
            Assert.Equal(16, Unsafe.SizeOf<NativePlane>());
            Assert.Equal(32, Unsafe.SizeOf<NativeLodParams>());
            Assert.Equal(16, Unsafe.SizeOf<NativeCullCounts>());
            Assert.Equal(16, Unsafe.SizeOf<BoundingSphere>());
            Assert.Equal(8, Unsafe.SizeOf<NativeCullingGroupEvent>());
            Assert.Equal(232, Unsafe.SizeOf<NativeSrpCullParams>());
            Assert.Equal(296, Unsafe.SizeOf<NativeBuiltinCullParams>());
            Assert.Equal(1008, Unsafe.SizeOf<NativeShadowSplitCullParams>());
            Assert.Equal(616, Unsafe.SizeOf<NativeShadowCasterBoundsParams>());
            Assert.Equal(344, Unsafe.SizeOf<NativeBuiltinShadowCullParams>());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void TransformBoundsToWorldMatchesManagedBitForBit(bool measured)
        {
            Assert.True(RenderWorldNative.HasNative);
            using (TestRelease.Pin(measured ? TestRelease.Measured : TestRelease.Unmeasured))
            {
                var rng = new System.Random(1337);
                for (int i = 0; i < 64; i++)
                {
                    var pos = new Vector3((float)(rng.NextDouble() * 40 - 20), (float)(rng.NextDouble() * 40 - 20), (float)(rng.NextDouble() * 40 - 20));
                    var rot = Quaternion.Normalize(new Quaternion(
                        (float)(rng.NextDouble() * 2 - 1),
                        (float)(rng.NextDouble() * 2 - 1),
                        (float)(rng.NextDouble() * 2 - 1),
                        (float)(rng.NextDouble() * 2 - 1)));
                    var scale = new Vector3(
                        i % 5 == 0 ? -(float)(rng.NextDouble() * 3 + 0.1) : (float)(rng.NextDouble() * 3 + 0.1),
                        (float)(rng.NextDouble() * 3 - 1.5),
                        i % 7 == 0 ? 0f : (float)(rng.NextDouble() * 3 + 0.1));
                    var mat = Matrix4x4.TRS(pos, rot, scale);
                    var local = new Bounds
                    {
                        center = new Vector3((float)(rng.NextDouble() * 6 - 3), (float)(rng.NextDouble() * 6 - 3), (float)(rng.NextDouble() * 6 - 3)),
                        extents = i % 9 == 0
                            ? Vector3.zero
                            : new Vector3((float)(rng.NextDouble() * 4), (float)(rng.NextDouble() * 4), (float)(rng.NextDouble() * 4)),
                    };
                    var expected = Renderer.TransformBoundsToWorld(local, mat);
                    Assert.True(RenderWorldNative.TryTransformBoundsToWorld(in local, in mat, measured, out var actual));
                    AssertBitEqual(expected.center, actual.center);
                    AssertBitEqual(expected.extents, actual.extents);
                }

                // Infinite unrelated column control (measured vs unmeasured behavior).
                var infMat = Matrix4x4.identity;
                infMat.m02 = float.PositiveInfinity;
                var infLocal = new Bounds { center = Vector3.zero, extents = new Vector3(1f, 2f, 3f) };
                var expInf = Renderer.TransformBoundsToWorld(infLocal, infMat);
                Assert.True(RenderWorldNative.TryTransformBoundsToWorld(in infLocal, in infMat, measured, out var actInf));
                AssertBitEqual(expInf.center, actInf.center);
                AssertBitEqual(expInf.extents, actInf.extents);
            }
        }

        [Fact]
        public void SrpCullingBvhPreservesOrderHandlesDynamicMutationsAndZeroSteadyStateAllocs()
        {
            Assert.True(RenderWorldNative.HasNative);
            var created = new List<GameObject>();
            var mesh = new Mesh();
            mesh.vertices = new[] { new Vector3(-0.5f, -0.5f, -0.5f), new Vector3(0.5f, 0.5f, 0.5f) };
            mesh.RecalculateBounds();
            try
            {
                const int count = 700; // > BVH_THRESHOLD (512)
                var renderers = new MeshRenderer[count];
                for (int i = 0; i < count; i++)
                {
                    var go = new GameObject($"RW_{i}");
                    created.Add(go);
                    go.transform.position = new Vector3((i % 25) * 2f - 24f, 0f, (i / 25) * 2f + 2f);
                    go.layer = i % 3;
                    var mf = go.AddComponent<MeshFilter>();
                    mf.sharedMesh = mesh;
                    renderers[i] = go.AddComponent<MeshRenderer>();
                }

                var camGo = new GameObject("RW_Cam");
                created.Add(camGo);
                camGo.transform.position = new Vector3(0f, 5f, -15f);
                camGo.transform.LookAt(new Vector3(0f, 0f, 20f));
                var cam = camGo.AddComponent<Camera>();
                cam.cullingMask = 1 << 0; // Layer 0 only
                Assert.True(cam.TryGetCullingParameters(out var cullParams));

                var id1 = Culling.Cull(ref cullParams);
                var data1 = Culling.Get(id1);
                Assert.True(data1.UsedNativeCull);
                Assert.NotEmpty(data1.Visible);
                int prevIdx = -1;
                foreach (var r in data1.Visible)
                {
                    Assert.Equal(0, r.gameObject.layer);
                    int idx = RenderRegistry.Renderers.IndexOf(r);
                    Assert.True(idx > prevIdx);
                    prevIdx = idx;
                }
                Culling.EndFrame();

                // Steady-state native cull allocates 0 B in RenderWorldNative.CullCameraSrp.
                var id2 = Culling.Cull(ref cullParams);
                Culling.EndFrame();
                GC.Collect();
                long before = GC.GetAllocatedBytesForCurrentThread();
                var id3 = Culling.Cull(ref cullParams);
                long after = GC.GetAllocatedBytesForCurrentThread();
                Culling.EndFrame();
                Assert.True(after - before <= 256, $"Expected near-zero steady-state SRP Cull allocs, got {after - before} B");

                // Dynamic layer change, transform reparent, bounds override, and disable controls.
                var target = renderers[0]; // layer 0
                target.gameObject.layer = 1;
                var id4 = Culling.Cull(ref cullParams);
                Assert.DoesNotContain(target, Culling.Get(id4).Visible);
                Culling.EndFrame();

                target.gameObject.layer = 0;
                target.bounds = new Bounds(new Vector3(0f, 0f, 10000f), Vector3.one);
                var id5 = Culling.Cull(ref cullParams);
                Assert.DoesNotContain(target, Culling.Get(id5).Visible);
                Culling.EndFrame();

                target.ResetBounds();
                var parentGo = new GameObject("RW_Parent");
                created.Add(parentGo);
                parentGo.transform.position = new Vector3(0f, 0f, 5f);
                target.transform.SetParent(parentGo.transform, worldPositionStays: false);
                target.transform.localPosition = Vector3.zero;
                var id6 = Culling.Cull(ref cullParams);
                Assert.Contains(target, Culling.Get(id6).Visible);
                Culling.EndFrame();
            }
            finally
            {
                for (int i = 0; i < created.Count; i++)
                    if (created[i] != null) UnityEngine.Object.DestroyImmediate(created[i]);
                UnityEngine.Object.DestroyImmediate(mesh);
            }
        }

        [Fact]
        public void CullingGroupNativeEvaluationAndZeroAllocSteadyState()
        {
            Assert.True(RenderWorldNative.HasNative);
            var camGo = new GameObject("CG_Cam");
            var group = new CullingGroup();
            try
            {
                camGo.transform.position = Vector3.zero;
                camGo.transform.rotation = Quaternion.identity;
                var cam = camGo.AddComponent<Camera>();
                cam.nearClipPlane = 0.5f;
                cam.farClipPlane = 100f;

                var spheres = new[]
                {
                    new BoundingSphere(new Vector3(0f, 0f, 5f), 1f),
                    new BoundingSphere(new Vector3(0f, 0f, 25f), 1f),
                    new BoundingSphere(new Vector3(0f, 0f, -20f), 1f),
                };
                group.targetCamera = cam;
                group.SetBoundingSpheres(spheres);
                group.SetBoundingDistances(new[] { 10f, 20f });
                group.SetDistanceReferencePoint(Vector3.zero);

                var events = new List<CullingGroupEvent>();
                group.onStateChanged = e => events.Add(e);

                CullingGroup.EvaluateForCamera(cam);
                Assert.True(group.IsVisible(0));
                Assert.Equal(0, group.GetDistance(0));
                Assert.False(group.IsVisible(1)); // Beyond last distance 20
                Assert.Equal(2, group.GetDistance(1));
                Assert.False(group.IsVisible(2)); // Behind camera
                Assert.Equal(3, events.Count);

                // Steady-state re-evaluation with no state change allocates 0 B.
                events.Clear();
                GC.Collect();
                long before = GC.GetAllocatedBytesForCurrentThread();
                CullingGroup.EvaluateForCamera(cam);
                long after = GC.GetAllocatedBytesForCurrentThread();
                Assert.Empty(events);
                Assert.Equal(0L, after - before);
            }
            finally
            {
                group.Dispose();
                UnityEngine.Object.DestroyImmediate(camGo);
            }
        }

        [Fact]
        public void ObjectDispatcherNativeTransformGatherControls()
        {
            Assert.True(RenderWorldNative.HasNative);
            var parentGo = new GameObject("OD_Parent");
            var childGo = new GameObject("OD_Child");
            var dispatcher = new ObjectDispatcher();
            try
            {
                parentGo.transform.position = new Vector3(10f, 2f, -3f);
                childGo.transform.SetParent(parentGo.transform, false);
                childGo.transform.localPosition = new Vector3(1f, 2f, 3f);
                childGo.AddComponent<MeshRenderer>();

                dispatcher.EnableTransformTracking<MeshRenderer>(ObjectDispatcher.TransformTrackingType.GlobalTRS);
                dispatcher.EnableTransformTracking<MeshRenderer>(ObjectDispatcher.TransformTrackingType.LocalTRS);
                dispatcher.EnableTransformTracking<MeshRenderer>(ObjectDispatcher.TransformTrackingType.Hierarchy);

                // Drain initial seed (checking initial parentID from Hierarchy).
                dispatcher.GetTransformChangesAndClear(typeof(MeshRenderer), ObjectDispatcher.TransformTrackingType.GlobalTRS, Allocator.Temp).Dispose();
                dispatcher.GetTransformChangesAndClear(typeof(MeshRenderer), ObjectDispatcher.TransformTrackingType.LocalTRS, Allocator.Temp).Dispose();
                var initialHierarchy = dispatcher.GetTransformChangesAndClear(typeof(MeshRenderer), ObjectDispatcher.TransformTrackingType.Hierarchy, Allocator.Temp);
                try
                {
                    int childIdx = -1;
                    int childId = childGo.GetComponent<MeshRenderer>().GetInstanceID();
                    for (int i = 0; i < initialHierarchy.transformedID.Length; i++)
                    {
                        if (initialHierarchy.transformedID[i] == childId)
                        {
                            childIdx = i;
                            break;
                        }
                    }
                    Assert.True(childIdx >= 0);
                    Assert.Equal(parentGo.transform.GetInstanceID(), initialHierarchy.parentID[childIdx]);
                }
                finally
                {
                    initialHierarchy.Dispose();
                }

                // Mutate transform and verify native gathered values match managed Transform.
                childGo.transform.localPosition = new Vector3(4f, 5f, 6f);
                var globalData = dispatcher.GetTransformChangesAndClear(typeof(MeshRenderer), ObjectDispatcher.TransformTrackingType.GlobalTRS, Allocator.Temp);
                var localData = dispatcher.GetTransformChangesAndClear(typeof(MeshRenderer), ObjectDispatcher.TransformTrackingType.LocalTRS, Allocator.Temp);
                try
                {
                    Assert.Equal(1, globalData.transformedID.Length);
                    Assert.Equal(childGo.transform.localToWorldMatrix, globalData.localToWorldMatrices[0]);
                    Assert.Equal(new Vector3(4f, 5f, 6f), localData.positions[0]);
                    Assert.Equal(Quaternion.identity, localData.rotations[0]);
                    Assert.Equal(Vector3.one, localData.scales[0]);
                }
                finally
                {
                    globalData.Dispose();
                    localData.Dispose();
                }

                // Reparent to root to exercise Hierarchy tracking as well.
                childGo.transform.SetParent(null, false);
                var hierarchyData = dispatcher.GetTransformChangesAndClear(typeof(MeshRenderer), ObjectDispatcher.TransformTrackingType.Hierarchy, Allocator.Temp);
                try
                {
                    Assert.Equal(1, hierarchyData.transformedID.Length);
                    Assert.Equal(0, hierarchyData.parentID[0]);
                }
                finally
                {
                    hierarchyData.Dispose();
                }
            }
            finally
            {
                dispatcher.Dispose();
                UnityEngine.Object.DestroyImmediate(childGo);
                UnityEngine.Object.DestroyImmediate(parentGo);
            }
        }

        sealed class NestedCullCallback : MonoBehaviour
        {
            public Action OnVisible;
            public int VisibleCount;
            public int InvisibleCount;

            void OnBecameVisible()
            {
                VisibleCount++;
                OnVisible?.Invoke();
            }

            void OnBecameInvisible()
            {
                InvisibleCount++;
            }
        }

        [Fact]
        public void NestedCullFromOnBecameVisiblePreservesOuterResultsOnSrpAndBuiltin()
        {
            Assert.True(RenderWorldNative.HasNative);
            const int layerOuter = 26;
            const int layerInner = 27;
            var created = new List<UnityEngine.Object>();
            var mesh = new Mesh();
            mesh.vertices = new[] { new Vector3(-0.5f, -0.5f, -0.5f), new Vector3(0.5f, 0.5f, 0.5f) };
            mesh.RecalculateBounds();
            created.Add(mesh);
            try
            {
                MeshRenderer MakeBox(string name, int layer, Vector3 pos, out NestedCullCallback cb)
                {
                    var go = new GameObject(name);
                    created.Add(go);
                    go.layer = layer;
                    go.transform.position = pos;
                    go.AddComponent<MeshFilter>().sharedMesh = mesh;
                    var mr = go.AddComponent<MeshRenderer>();
                    cb = go.AddComponent<NestedCullCallback>();
                    return mr;
                }

                var first = MakeBox("NestedFirst", layerOuter, new Vector3(-1f, 0f, 5f), out var cbFirst);
                var second = MakeBox("NestedSecond", layerOuter, new Vector3(1f, 0f, 5f), out var cbSecond);
                var inner = MakeBox("NestedInner", layerInner, new Vector3(0f, 0f, 5f), out var cbInner);

                var outerCamGo = new GameObject("OuterCam");
                created.Add(outerCamGo);
                var outerCam = outerCamGo.AddComponent<Camera>();
                outerCam.cullingMask = 1 << layerOuter;

                var innerCamGo = new GameObject("InnerCam");
                created.Add(innerCamGo);
                var innerCam = innerCamGo.AddComponent<Camera>();
                innerCam.cullingMask = 1 << layerInner;

                // SRP nested cull triggered inside OnBecameVisible must not corrupt outer Visible or callbacks.
                bool nestedSrpRan = false;
                cbFirst.OnVisible = () =>
                {
                    if (nestedSrpRan) return;
                    nestedSrpRan = true;
                    Assert.True(innerCam.TryGetCullingParameters(out var innerParams));
                    var innerData = Culling.Get(Culling.Cull(ref innerParams));
                    Assert.Contains(inner, innerData.Visible);
                };

                Time.s_FrameCount = Math.Max(Time.s_FrameCount + 1, 100);
                try
                {
                    Assert.True(outerCam.TryGetCullingParameters(out var outerParams));
                    var outerData = Culling.Get(Culling.Cull(ref outerParams));
                    Assert.True(nestedSrpRan);
                    Assert.Contains(first, outerData.Visible);
                    Assert.Contains(second, outerData.Visible);
                    Assert.Equal(1, cbFirst.VisibleCount);
                    Assert.Equal(1, cbSecond.VisibleCount);
                    Assert.Equal(1, cbInner.VisibleCount);
                }
                finally
                {
                    Culling.EndFrame();
                }

                // Transition all three invisible (skip a full frame with no renders) so Built-in RP re-triggers OnBecameVisible.
                Time.s_FrameCount += 2;
                Renderer.NotifyInvisible();
                Assert.False(first.isVisible);
                Assert.False(second.isVisible);
                Assert.False(inner.isVisible);

                // Built-in RP nested CullCamera triggered inside OnBecameVisible must preserve remaining callbacks.
                bool nestedBuiltinRan = false;
                cbFirst.OnVisible = () =>
                {
                    if (nestedBuiltinRan) return;
                    nestedBuiltinRan = true;
                    FrameBuilder.CullCamera(innerCam);
                };
                Time.s_FrameCount++;
                FrameBuilder.CullCamera(outerCam);
                Assert.True(nestedBuiltinRan);
                Assert.Equal(2, cbFirst.VisibleCount);
                Assert.Equal(2, cbSecond.VisibleCount);
                Assert.Equal(2, cbInner.VisibleCount);
            }
            finally
            {
                for (int i = 0; i < created.Count; i++)
                    if (created[i] != null) UnityEngine.Object.DestroyImmediate(created[i]);
            }
        }

        [Fact]
        public void PostFilteredShadowCastersDoNotPoisonNativeVisibilityState()
        {
            Assert.True(RenderWorldNative.HasNative);
            const int layer = 28;
            var created = new List<UnityEngine.Object>();
            var mesh = new Mesh();
            mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
            mesh.triangles = new[] { 0, 1, 2 };
            mesh.RecalculateBounds();
            created.Add(mesh);
            var previousShaderCall = ShaderPassInfo.s_CallForTests;
            try
            {
                ShaderPassInfo.ResetForTests();
                ShaderPassInfo.s_CallForTests = name => System.Text.Json.JsonSerializer.Serialize(new
                {
                    shader = name,
                    found = true,
                    tags = new Dictionary<string, string>(),
                    passes = new[] { new { name = "ShadowCaster", tags = new Dictionary<string, string> { ["LightMode"] = "ShadowCaster" } } },
                });
                var shader = UnityEditor.ShaderUtil.CreateShaderAsset("Shader \"Tests/RWShadowFilter\" { SubShader { Pass { Tags { \"LightMode\"=\"ShadowCaster\" } } } }");
                var mat = new Material(shader) { renderQueue = 2000 };
                created.Add(shader);
                created.Add(mat);

                var camGo = new GameObject("ShadowFilterCam");
                created.Add(camGo);
                var cam = camGo.AddComponent<Camera>();
                cam.cullingMask = 1 << layer;

                var lightGo = new GameObject("ShadowFilterLight");
                created.Add(lightGo);
                var light = lightGo.AddComponent<Light>();
                light.type = LightType.Directional;
                light.shadows = LightShadows.Hard;
                light.cullingMask = 1 << layer;

                // Caster sits behind the camera so camera cull misses it, while directional shadow split sees it.
                var casterGo = new GameObject("SortingRejectedCaster");
                created.Add(casterGo);
                casterGo.layer = layer;
                casterGo.transform.position = new Vector3(0f, 0f, -15f);
                casterGo.AddComponent<MeshFilter>().sharedMesh = mesh;
                var caster = casterGo.AddComponent<MeshRenderer>();
                caster.sharedMaterial = mat;
                var cb = casterGo.AddComponent<NestedCullCallback>();

                Time.s_FrameCount = Math.Max(Time.s_FrameCount + 2, 200);
                try
                {
                    Assert.True(cam.TryGetCullingParameters(out var parameters));
                    var cullId = Culling.Cull(ref parameters);
                    var data = Culling.Get(cullId);
                    Assert.False(caster.isVisible);
                    data.ShadowSplits.Add(default);
                    data.ShadowLights.Add(new LightShadowCasterCullingInfo { splitRange = new RangeInt(0, 1) });
                    var tags = new List<ShaderTagId> { new ShaderTagId("ShadowCaster") };
                    // Restrictive sortingLayerRange excludes default sorting layer (value 0).
                    var filtering = new FilteringSettings(RenderQueueRange.all, 1 << layer)
                    {
                        sortingLayerRange = new SortingLayerRange(10, 20),
                    };
                    FrameBuilder.DrawRendererList(data, new DrawingSettings(tags[0], new SortingSettings(cam)), filtering,
                        tags, shadows: ShadowObjectsFilter.AllObjects, shadowLight: 0, shadowSplit: 0);
                    Assert.False(caster.isVisible);
                    Assert.Equal(0, cb.VisibleCount);
                }
                finally
                {
                    Culling.EndFrame();
                }

                // Now move caster into camera view: native visibility bit must NOT have been poisoned by the rejected shadow split.
                casterGo.transform.position = new Vector3(0f, 0f, 5f);
                Time.s_FrameCount++;
                try
                {
                    Assert.True(cam.TryGetCullingParameters(out var parameters));
                    Culling.Cull(ref parameters);
                    Assert.True(caster.isVisible);
                    Assert.Equal(1, cb.VisibleCount);
                }
                finally
                {
                    Culling.EndFrame();
                }

                // Built-in shadow caster rejection by Mixed Shadowmask (NonLightmappedOnly) must not
                // suppress OnBecameInvisible when an already-visible lightmapped renderer leaves camera view.
                caster.lightmapIndex = 0;
                light.bakingOutput = new LightBakingOutput
                {
                    isBaked = true,
                    lightmapBakeType = LightmapBakeType.Mixed,
                    mixedLightingMode = MixedLightingMode.Shadowmask,
                };
                light.lightShadowCasterMode = LightShadowCasterMode.NonLightmappedOnly;
                casterGo.transform.position = new Vector3(0f, 0f, -15f);
                Time.s_FrameCount++;
                var ctx = FrameBuilder.CullCamera(cam);
                FrameBuilder.CollectCasters(light, ctx);
                Renderer.NotifyInvisible();
                Assert.False(caster.isVisible);
                Assert.Equal(1, cb.InvisibleCount);
            }
            finally
            {
                ShaderPassInfo.ResetForTests();
                ShaderPassInfo.s_CallForTests = previousShaderCall;
                for (int i = 0; i < created.Count; i++)
                    if (created[i] != null) UnityEngine.Object.DestroyImmediate(created[i]);
            }
        }

        struct MoveIntoViewJob : UnityEngine.Jobs.IJobParallelForTransform
        {
            public Vector3 TargetPosition;
            public void Execute(int index, UnityEngine.Jobs.TransformAccess transform)
            {
                transform.position = TargetPosition;
            }
        }

        [Fact]
        public void TransformJobWritesSyncBeforeBuiltinCullAndShadowCasterBounds()
        {
            Assert.True(RenderWorldNative.HasNative);
            const int layer = 29;
            var created = new List<UnityEngine.Object>();
            var mesh = new Mesh();
            mesh.vertices = new[] { new Vector3(-0.5f, -0.5f, -0.5f), new Vector3(0.5f, 0.5f, 0.5f) };
            mesh.RecalculateBounds();
            created.Add(mesh);
            var taa = new UnityEngine.Jobs.TransformAccessArray(1);
            try
            {
                var boxGo = new GameObject("JobMovedBox");
                created.Add(boxGo);
                boxGo.layer = layer;
                boxGo.transform.position = new Vector3(500f, 0f, 5f);
                boxGo.AddComponent<MeshFilter>().sharedMesh = mesh;
                var mr = boxGo.AddComponent<MeshRenderer>();
                taa.Add(boxGo.transform);

                var camGo = new GameObject("JobCullCam");
                created.Add(camGo);
                var cam = camGo.AddComponent<Camera>();
                cam.cullingMask = 1 << layer;

                var lightGo = new GameObject("JobCullLight");
                created.Add(lightGo);
                var light = lightGo.AddComponent<Light>();
                light.type = LightType.Directional;
                light.shadows = LightShadows.Hard;
                light.cullingMask = 1 << layer;

                // Schedule transform job WITHOUT calling Complete() before Built-in CullCamera.
                Time.s_FrameCount = Math.Max(Time.s_FrameCount + 2, 300);
                var handle = UnityEngine.Jobs.IJobParallelForTransformExtensions.Schedule(
                    new MoveIntoViewJob { TargetPosition = new Vector3(0f, 0f, 5f) }, taa);
                FrameBuilder.CullCamera(cam);
                Assert.True(mr.isVisible);
                handle.Complete();

                // Schedule another move and call ComputeShadowCasterBounds via CullingResults without completing first.
                Time.s_FrameCount++;
                try
                {
                    Assert.True(cam.TryGetCullingParameters(out var parameters));
                    var cullId = Culling.Cull(ref parameters);
                    var results = new CullingResults { ptr = cullId };
                    var handle2 = UnityEngine.Jobs.IJobParallelForTransformExtensions.Schedule(
                        new MoveIntoViewJob { TargetPosition = new Vector3(0f, 1f, 8f) }, taa);
                    Assert.True(results.GetShadowCasterBounds(0, out var casterBounds));
                    Assert.InRange(casterBounds.center.z, 7.4f, 8.6f);
                    handle2.Complete();
                }
                finally
                {
                    Culling.EndFrame();
                }
            }
            finally
            {
                taa.Dispose();
                for (int i = 0; i < created.Count; i++)
                    if (created[i] != null) UnityEngine.Object.DestroyImmediate(created[i]);
            }
        }

        [Fact]
        public void TextMeshRectTransformAndCopyGeometryKeepNativeBoundsSynced()
        {
            Assert.True(RenderWorldNative.HasNative);
            const int layer = 25;
            var created = new List<UnityEngine.Object>();
            var mesh = new Mesh();
            mesh.vertices = new[] { new Vector3(-0.5f, -0.5f, -0.5f), new Vector3(0.5f, 0.5f, 0.5f) };
            mesh.RecalculateBounds();
            var farMesh = new Mesh();
            farMesh.vertices = new[] { new Vector3(99.5f, -0.5f, -0.5f), new Vector3(100.5f, 0.5f, 0.5f) };
            farMesh.RecalculateBounds();
            created.Add(mesh);
            created.Add(farMesh);
            try
            {
                var go = new GameObject("TransitionBox");
                created.Add(go);
                go.layer = layer;
                go.transform.position = new Vector3(0f, 0f, 5f);
                go.AddComponent<MeshFilter>().sharedMesh = mesh;
                var mr = go.AddComponent<MeshRenderer>();

                // 1. Add TextMesh (static -> dynamic) then destroy it (dynamic -> static); local bounds must survive.
                var tm = go.AddComponent<TextMesh>();
                Assert.True(mr.m_NativeDynamicBounds);
                UnityEngine.Object.DestroyImmediate(tm);
                Assert.False(mr.m_NativeDynamicBounds);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(mr, out var wbAfterText));
                Assert.Equal(new Vector3(0f, 0f, 5f), wbAfterText.center);
                Assert.Equal(new Vector3(0.5f, 0.5f, 0.5f), wbAfterText.extents);

                // 2. Reparent into a RectTransform hierarchy (static -> dynamic) and back out (dynamic -> static).
                var rectParent = new GameObject("RectParent", typeof(RectTransform));
                created.Add(rectParent);
                go.transform.SetParent(rectParent.transform, false);
                Assert.True(mr.m_NativeDynamicBounds);
                go.transform.SetParent(null, false);
                go.transform.position = new Vector3(0f, 0f, 6f);
                Assert.False(mr.m_NativeDynamicBounds);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(mr, out var wbAfterRect));
                Assert.Equal(new Vector3(0f, 0f, 6f), wbAfterRect.center);
                Assert.Equal(new Vector3(0.5f, 0.5f, 0.5f), wbAfterRect.extents);

                // 3. Mesh.CopyGeometryFrom must mark mesh bounds dirty so SyncDirtyMeshBoundsIfNeeded updates Rust.
                mesh.CopyGeometryFrom(farMesh);
                RenderWorldNative.SyncDirtyMeshBoundsIfNeeded();
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(mr, out var wbAfterCopy));
                Assert.Equal(new Vector3(100f, 0f, 6f), wbAfterCopy.center);

                // 4. AddComponent<RectTransform>() (ReplaceTransform / AdoptReplacedHierarchy) on an
                // existing GameObject with a MeshRenderer and a child MeshRenderer must transition both
                // to dynamic bounds and keep native world bounds updated when the RectTransform moves.
                var repGo = new GameObject("ReplaceWithRect");
                var repChild = new GameObject("ReplaceChild");
                created.Add(repChild);
                created.Add(repGo);
                repGo.layer = layer;
                repChild.layer = layer;
                repGo.transform.position = new Vector3(0f, 0f, 5f);
                repChild.transform.SetParent(repGo.transform, false);
                repChild.transform.localPosition = new Vector3(2f, 0f, 0f);
                var unitMesh = new Mesh();
                unitMesh.vertices = new[] { new Vector3(-0.5f, -0.5f, -0.5f), new Vector3(0.5f, 0.5f, 0.5f) };
                unitMesh.RecalculateBounds();
                created.Add(unitMesh);
                repGo.AddComponent<MeshFilter>().sharedMesh = unitMesh;
                var repMr = repGo.AddComponent<MeshRenderer>();
                repChild.AddComponent<MeshFilter>().sharedMesh = unitMesh;
                var repChildMr = repChild.AddComponent<MeshRenderer>();
                Assert.False(repMr.m_NativeDynamicBounds);
                Assert.False(repChildMr.m_NativeDynamicBounds);

                var rect = repGo.AddComponent<RectTransform>();
                Assert.True(repMr.m_NativeDynamicBounds);
                Assert.True(repChildMr.m_NativeDynamicBounds);
                rect.position = new Vector3(10f, 2f, 7f);
                RenderWorldNative.SyncDynamicRenderers(1u << layer, useCullingBounds: false, prepare: true);
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(repMr, out var repWb));
                Assert.True(RenderWorldNative.TryGetRendererWorldBounds(repChildMr, out var repChildWb));
                Assert.Equal(new Vector3(10f, 2f, 7f), repWb.center);
                Assert.Equal(new Vector3(12f, 2f, 7f), repChildWb.center);
            }
            finally
            {
                for (int i = 0; i < created.Count; i++)
                    if (created[i] != null) UnityEngine.Object.DestroyImmediate(created[i]);
            }
        }

        static void AssertBitEqual(Vector3 expected, Vector3 actual)
        {
            AssertFloatBitEqual(expected.x, actual.x);
            AssertFloatBitEqual(expected.y, actual.y);
            AssertFloatBitEqual(expected.z, actual.z);
        }

        static void AssertFloatBitEqual(float expected, float actual)
        {
            if (float.IsNaN(expected) && float.IsNaN(actual)) return;
            Assert.Equal(BitConverter.SingleToInt32Bits(expected), BitConverter.SingleToInt32Bits(actual));
        }
    }
}
