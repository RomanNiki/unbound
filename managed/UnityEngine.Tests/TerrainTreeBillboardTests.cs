using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unbound.Runtime;
using UnityEngine.Rendering;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>The numbers legacy trees and their billboards are drawn with
    /// (tests/projects/treebillboards), plus native terrain tree SoA instancing tests.</summary>
    [Collection("Frames")]
    public class TerrainTreeBillboardTests
    {
        [Fact]
        public void NativeTerrainTreeStructSizesMatchRustAbi()
        {
            Assert.True(RenderWorldNative.HasTerrainTrees);
            Assert.Equal(200, Unsafe.SizeOf<NativeTerrainTreePartDesc>());
            Assert.Equal(28, Unsafe.SizeOf<NativeTerrainTreeInstance>());
            Assert.Equal(56, Unsafe.SizeOf<NativeTerrainTreeCullParams>());
            Assert.Equal(108, Unsafe.SizeOf<NativeTerrainTreeVisibleDraw>());
            Assert.Equal(24, Unsafe.SizeOf<NativeTerrainLegacyBillboard>());
            Assert.Equal(16, Unsafe.SizeOf<NativeTerrainTreeCullCounts>());
        }

        [Fact]
        public void NativeTerrainTreesCreateZeroTreeRendererComponentsAndCullBatchAndSyncMutations()
        {
            var shader = Shader.Create("Tests/NativeTerrainTree", 2000);
            var matA = new Material(shader) { name = "TreeMatA" };
            var matB = new Material(shader) { name = "TreeMatB" };
            var matLod1 = new Material(shader) { name = "TreeMatLod1" };
            var meshA = new Mesh
            {
                vertices = new[] { new Vector3(-0.5f, 0f, 0f), new Vector3(0.5f, 0f, 0f), new Vector3(0f, 2f, 0f) },
                triangles = new[] { 0, 1, 2 },
            };
            meshA.RecalculateBounds();
            var meshB = new Mesh
            {
                vertices = new[] { new Vector3(-1f, 0f, 0f), new Vector3(1f, 0f, 0f), new Vector3(0f, 3f, 0f) },
                triangles = new[] { 0, 1, 2 },
            };
            meshB.RecalculateBounds();

            var prefabA = new GameObject("TreePrefabA") { IsPersistentAsset = true };
            prefabA.AddComponent<MeshFilter>().sharedMesh = meshA;
            var mrA = prefabA.AddComponent<MeshRenderer>();
            mrA.sharedMaterials = new[] { matA };
            mrA.shadowCastingMode = ShadowCastingMode.Off;

            var prefabB = new GameObject("TreePrefabB") { IsPersistentAsset = true };
            var lodGroup = prefabB.AddComponent<LODGroup>();
            var lod0Go = new GameObject("Lod0") { IsPersistentAsset = true };
            lod0Go.transform.SetParent(prefabB.transform, false);
            lod0Go.AddComponent<MeshFilter>().sharedMesh = meshB;
            var mrB0 = lod0Go.AddComponent<MeshRenderer>();
            mrB0.sharedMaterials = new[] { matB };
            mrB0.shadowCastingMode = ShadowCastingMode.On;

            var lod1Go = new GameObject("Lod1") { IsPersistentAsset = true };
            lod1Go.transform.SetParent(prefabB.transform, false);
            lod1Go.AddComponent<MeshFilter>().sharedMesh = meshA;
            var mrB1 = lod1Go.AddComponent<MeshRenderer>();
            mrB1.sharedMaterials = new[] { matLod1 };
            lodGroup.size = 4f;
            lodGroup.localReferencePoint = new Vector3(0f, 1.5f, 0f);
            lodGroup.m_LODs = new[]
            {
                new LOD(0.2f, new Renderer[] { mrB0 }),
                new LOD(0.01f, new Renderer[] { mrB1 }),
            };

            var data = new TerrainData
            {
                heightmapResolution = 33,
                size = new Vector3(1000f, 50f, 1000f),
                treePrototypes = new[]
                {
                    new TreePrototype { prefab = prefabA },
                    new TreePrototype { prefab = prefabB },
                },
            };

            // Populate 3,000 interleaved trees across both prototypes (20 near LOD0, 20 mid LOD1, 2960 far/culled).
            var instances = new TreeInstance[3000];
            for (int i = 0; i < instances.Length; i++)
            {
                float x = i < 40 ? 0.005f + (i % 10) * 0.0005f : 0.25f + (i % 700) * 0.001f;
                float z = i < 20 ? 0.005f : (i < 40 ? 0.045f : 0.25f + (i / 700) * 0.1f);
                instances[i] = new TreeInstance
                {
                    position = new Vector3(x, 0f, z),
                    widthScale = 1f,
                    heightScale = 1f,
                    rotation = (i % 8) * 0.25f,
                    color = Color.white,
                    lightmapColor = Color.white,
                    prototypeIndex = i & 1, // interleaved 0, 1, 0, 1...
                };
            }
            data.SetTreeInstances(instances, false);

            var terrainGo = Terrain.CreateTerrainGameObject(data);
            terrainGo.layer = 7;
            var terrain = terrainGo.GetComponent<Terrain>();
            terrain.treeDistance = 60f;
            var camGo = new GameObject("TreeTestCam");
            var cam = camGo.AddComponent<Camera>();
            cam.fieldOfView = 90f;
            camGo.transform.position = new Vector3(5f, 2f, 0f);

            try
            {
                var tr = terrain.Renderer;
                tr.renderingLayerMask = 1u << 3;
                var draws = new List<FrameBuilder.DrawItem>(64);
                var ctx = new FrameBuilder.CameraContext
                {
                    Camera = cam,
                    Position = camGo.transform.position,
                    Forward = Vector3.forward,
                };

                tr.CollectTrees(terrain, data, ctx, draws);

                // 1. ZERO per-tree TreeRenderer components created on the terrain GameObject.
                Assert.Empty(terrainGo.GetComponents<TreeRenderer>());
                Assert.Equal(40, draws.Count);

                // 2. Prototype-batched order: all 20 proto A draws first, then 20 proto B draws (10 LOD0 + 10 LOD1).
                int countA = 0, countB0 = 0, countB1 = 0;
                int phase = 0;
                for (int i = 0; i < draws.Count; i++)
                {
                    var d = draws[i];
                    Assert.Null(d.Renderer);
                    Assert.Equal(7, d.Layer);
                    Assert.Equal(1u << 3, d.RenderingLayerMask);
                    if (ReferenceEquals(d.Material, matA))
                    {
                        Assert.Equal(0, phase);
                        Assert.Equal(ShadowCastingMode.Off, d.Lighting.Cast);
                        countA++;
                    }
                    else if (ReferenceEquals(d.Material, matB))
                    {
                        Assert.True(phase <= 1);
                        phase = 1;
                        Assert.Equal(ShadowCastingMode.On, d.Lighting.Cast);
                        countB0++;
                    }
                    else if (ReferenceEquals(d.Material, matLod1))
                    {
                        Assert.True(phase <= 2);
                        phase = 2;
                        countB1++;
                    }
                    else
                    {
                        Assert.Fail($"Unexpected material {d.Material?.name}");
                    }
                }
                Assert.Equal(20, countA);
                Assert.Equal(10, countB0);
                Assert.Equal(10, countB1);

                // 3. Steady-state CollectTrees allocates 0 bytes!
                draws.Clear();
                tr.CollectTrees(terrain, data, ctx, draws);
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int k = 0; k < 5; k++)
                {
                    draws.Clear();
                    tr.CollectTrees(terrain, data, ctx, draws);
                }
                long allocAfter = GC.GetAllocatedBytesForCurrentThread();
                Assert.Equal(0L, allocAfter - allocBefore);

                // 4. Mutating TerrainData.treeInstances automatically syncs the native store.
                data.treeInstances = new[]
                {
                    new TreeInstance
                    {
                        position = new Vector3(0.005f, 0f, 0.005f),
                        widthScale = 1f,
                        heightScale = 1f,
                        rotation = 0f,
                        color = Color.white,
                        lightmapColor = Color.white,
                        prototypeIndex = 0,
                    },
                };
                draws.Clear();
                tr.CollectTrees(terrain, data, ctx, draws);
                Assert.Single(draws);
                Assert.Same(matA, draws[0].Material);
            }
            finally
            {
                Object.DestroyImmediate(camGo);
                Object.DestroyImmediate(terrainGo);
                Object.DestroyImmediate(data);
                Object.DestroyImmediate(prefabA, true);
                Object.DestroyImmediate(prefabB, true);
                Object.DestroyImmediate(meshA);
                Object.DestroyImmediate(meshB);
                Object.DestroyImmediate(matA);
                Object.DestroyImmediate(matB);
                Object.DestroyImmediate(matLod1);
                Object.DestroyImmediate(shader);
            }
        }
        [Fact]
        public void TheAtlasTakesTheNearestPowerOfTwo()
        {
            Assert.Equal(1, TerrainRenderer.NearestPowerOfTwo(0));
            Assert.Equal(128, TerrainRenderer.NearestPowerOfTwo(167));
            // A tie goes up.
            Assert.Equal(256, TerrainRenderer.NearestPowerOfTwo(192));
            Assert.Equal(256, TerrainRenderer.NearestPowerOfTwo(257));
            Assert.Equal(4096, TerrainRenderer.NearestPowerOfTwo(4000));
        }

        [Fact]
        public void BillboardsLeanAndComeForwardWithThePitch()
        {
            TerrainRenderer.BillboardFactors(0f, out float angle, out float offset);
            Assert.Equal(0f, angle);
            Assert.Equal(0.1f, offset);
            TerrainRenderer.BillboardFactors(90f, out angle, out offset);
            Assert.Equal(1f, angle, 5);
            Assert.Equal(1f, offset);
            // Halfway from 40 to 90 degrees the smoothstep is a half.
            TerrainRenderer.BillboardFactors(65f, out _, out offset);
            Assert.Equal(0.5f, offset, 5);
            // A camera looking up (350 degrees is -10) leans them as much as one looking down.
            TerrainRenderer.BillboardFactors(350f, out angle, out offset);
            Assert.Equal(1f - Mathf.Cos(10f * Mathf.Deg2Rad), angle, 5);
            Assert.Equal(0.1f, offset);
        }

        [Fact]
        public void MeshTreesSquashAcrossTheFade()
        {
            Assert.Equal(1f, TerrainRenderer.SquashAt(10f, 25f, 40f));
            Assert.Equal(1f, TerrainRenderer.SquashAt(25f, 25f, 40f));
            Assert.Equal(0.04f, TerrainRenderer.SquashAt(65f, 25f, 40f), 6);
            Assert.Equal(0.04f + 0.96f * 0.5f, TerrainRenderer.SquashAt(45f, 25f, 40f), 5);
            // No fade: no squash.
            Assert.Equal(1f, TerrainRenderer.SquashAt(30f, 25f, 0f));
        }

        [Fact]
        public void TheLightmapColorTintsByEighthBitSteps()
        {
            var white = new Color32(255, 255, 255, 255);
            Assert.Equal(new Color32(200, 100, 50, 255), TerrainRenderer.Tinted(new Color32(200, 100, 50, 255), white));
            Assert.Equal(new Color32(100, 50, 25, 126), TerrainRenderer.Tinted(new Color32(200, 100, 50, 255), new Color32(127, 127, 127, 126)));
        }

        [Fact]
        public void DestroyingPreResetTerrainDoesNotDeletePostResetTerrainTreeHandle()
        {
            var shader = Shader.Create("Tests/ResetEpochTerrainTree", 2000);
            var mat = new Material(shader);
            var mesh = new Mesh
            {
                vertices = new[] { Vector3.zero, Vector3.right, Vector3.up },
                triangles = new[] { 0, 1, 2 },
            };
            mesh.RecalculateBounds();
            var prefab = new GameObject("ResetTreePrefab") { IsPersistentAsset = true };
            prefab.AddComponent<MeshFilter>().sharedMesh = mesh;
            prefab.AddComponent<MeshRenderer>().sharedMaterials = new[] { mat };

            TerrainData MakeData() => new TerrainData
            {
                heightmapResolution = 33,
                size = new Vector3(100f, 10f, 100f),
                treePrototypes = new[] { new TreePrototype { prefab = prefab } },
                treeInstances = new[]
                {
                    new TreeInstance
                    {
                        position = new Vector3(0.5f, 0f, 0.5f),
                        widthScale = 1f,
                        heightScale = 1f,
                        color = Color.white,
                        lightmapColor = Color.white,
                        prototypeIndex = 0,
                    },
                },
            };

            var dataA = MakeData();
            var dataB = MakeData();
            var goA = Terrain.CreateTerrainGameObject(dataA);
            GameObject goB = null;
            var camGo = new GameObject("ResetCam");
            var cam = camGo.AddComponent<Camera>();
            camGo.transform.position = new Vector3(50f, 2f, 40f);
            try
            {
                var terrainA = goA.GetComponent<Terrain>();
                var ctx = new FrameBuilder.CameraContext { Camera = cam, Position = camGo.transform.position, Forward = Vector3.forward };
                var draws = new List<FrameBuilder.DrawItem>();
                terrainA.Renderer.CollectTrees(terrainA, dataA, ctx, draws);
                Assert.Single(draws);

                // Simulate RenderWorldNative.ResetAll(), create Terrain B (which receives handle 1),
                // then destroy old Terrain A (which also held handle 1 from the prior epoch!).
                RenderWorldNative.ResetAll();
                goB = Terrain.CreateTerrainGameObject(dataB);
                var terrainB = goB.GetComponent<Terrain>();
                draws.Clear();
                terrainB.Renderer.CollectTrees(terrainB, dataB, ctx, draws);
                Assert.Single(draws);

                Object.DestroyImmediate(goA);
                goA = null;

                // Terrain B's native handle must remain alive!
                draws.Clear();
                terrainB.Renderer.CollectTrees(terrainB, dataB, ctx, draws);
                Assert.Single(draws);
            }
            finally
            {
                if (goA != null) Object.DestroyImmediate(goA);
                if (goB != null) Object.DestroyImmediate(goB);
                Object.DestroyImmediate(camGo);
                Object.DestroyImmediate(dataA);
                Object.DestroyImmediate(dataB);
                Object.DestroyImmediate(prefab, true);
                Object.DestroyImmediate(mesh);
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
            }
        }
    }
}
