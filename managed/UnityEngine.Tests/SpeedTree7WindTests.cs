using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine.Rendering;
using Xunit;

namespace UnityEngine.Tests
{
    [Collection("Engine")]
    public class SpeedTree7WindTests
    {
        static SpeedTreeWindConfig8 MakeConfig8()
        {
            var cfg = new SpeedTreeWindConfig8
            {
                DirectionResponse = 2.5f,
                StrengthResponse = 5f,
                GlobalHeight = 10f,
                GlobalHeightExponent = 1f,
                GlobalDistance = new float[10],
                GlobalDirectionAdherence = new float[10],
                FrondRippleDistance = new float[10],
                Options = new bool[32],
                Oscillation = new float[10][],
                BranchLevels = new[]
                {
                    new SpeedTreeWindConfig8.Branch
                    {
                        Distance = new float[10],
                        DirectionAdherence = new float[10],
                        Whip = new float[10],
                    },
                    new SpeedTreeWindConfig8.Branch
                    {
                        Distance = new float[10],
                        DirectionAdherence = new float[10],
                        Whip = new float[10],
                    },
                },
                LeafGroups = new[]
                {
                    new SpeedTreeWindConfig8.Leaf
                    {
                        RippleDistance = new float[10],
                        TumbleFlip = new float[10],
                        TumbleTwist = new float[10],
                        TumbleDirectionAdherence = new float[10],
                        TwitchThrow = new float[10],
                    },
                    new SpeedTreeWindConfig8.Leaf
                    {
                        RippleDistance = new float[10],
                        TumbleFlip = new float[10],
                        TumbleTwist = new float[10],
                        TumbleDirectionAdherence = new float[10],
                        TwitchThrow = new float[10],
                    },
                },
            };
            for (int i = 0; i < 10; i++)
            {
                cfg.GlobalDistance[i] = i * 0.1f;
                cfg.Oscillation[i] = new float[10];
                for (int j = 0; j < 10; j++) cfg.Oscillation[i][j] = 1f;
            }
            return cfg;
        }

        [Fact]
        public void BillboardWrappedYawWrapsPositiveAndNegativeAnglesIntoTwoPi()
        {
            float yaw45 = BillboardRenderer.WrappedYawRadians(Quaternion.Euler(0f, 45f, 0f));
            Assert.InRange(yaw45, MathF.PI * 0.25f - 1e-4f, MathF.PI * 0.25f + 1e-4f);

            float yawNeg30 = BillboardRenderer.WrappedYawRadians(Quaternion.Euler(0f, -30f, 0f));
            float expected330 = 330f * Mathf.Deg2Rad;
            Assert.InRange(yawNeg30, expected330 - 1e-4f, expected330 + 1e-4f);

            float yawZero = BillboardRenderer.WrappedYawRadians(Quaternion.identity);
            Assert.Equal(0f, yawZero);
        }

        [Fact]
        public void StandaloneBillboardRendererSkipsSpeedTreeWindOnMeasuredRelease()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var asset = new SpeedTreeWindAsset(MakeConfig8());
            var zoneGo = new GameObject("DirWind");
            var zone = zoneGo.AddComponent<WindZone>();
            zone.mode = WindZoneMode.Directional;
            zone.windMain = 1f;
            var bbGo = new GameObject("BbTree");
            var br = bbGo.AddComponent<BillboardRenderer>();
            var tree = bbGo.AddComponent<Tree>();
            tree.windAsset = asset;
            try
            {
                Time.s_Time = 0.5;
                SpeedTreeWindSystem.Update();
                using (DrawPropertyPool.Begin())
                {
                    var initial = new Dictionary<int, object>();
                    var drawn = SpeedTreeWindSystem.Apply(br, null, initial);
                    Assert.Same(initial, drawn);
                    Assert.Empty(drawn);
                }
            }
            finally
            {
                Object.DestroyImmediate(bbGo);
                Object.DestroyImmediate(zoneGo);
                Object.DestroyImmediate(asset);
            }
        }

        [Fact]
        public void ShouldDisableTerrainWindRespectsMaterialFlagsForSpeedTree8And9()
        {
            var shader8 = Shader.Create("Tests/ST8WindQuality", 2000);
            var shader9 = Shader.Create("Tests/ST9WindFlags", 2000);
            var asset8 = new SpeedTreeWindAsset(MakeConfig8());
            var asset9 = new SpeedTreeWindAsset(1, new SpeedTreeWindConfig9());
            var mat = new Material(shader8);
            var mat9 = new Material(shader9);
            try
            {
                // Missing _WindQuality disables SpeedTree 7/8 terrain wind.
                Assert.True(SpeedTreeWindSystem.ShouldDisableTerrainWind(null, asset8));
                Assert.True(SpeedTreeWindSystem.ShouldDisableTerrainWind(mat, asset8));

                // _WindQuality == 0 disables; non-zero enables.
                mat.SetFloat("_WindQuality", 0f);
                Assert.True(SpeedTreeWindSystem.ShouldDisableTerrainWind(mat, asset8));
                mat.SetFloat("_WindQuality", 4f);
                Assert.False(SpeedTreeWindSystem.ShouldDisableTerrainWind(mat, asset8));

                // SpeedTree 9 checks all four wind-part flags.
                Assert.True(SpeedTreeWindSystem.ShouldDisableTerrainWind(mat9, asset9));
                mat9.SetFloat("_WIND_SHARED", 0f);
                mat9.SetFloat("_WIND_BRANCH1", 0f);
                mat9.SetFloat("_WIND_BRANCH2", 0f);
                mat9.SetFloat("_WIND_RIPPLE", 0f);
                Assert.True(SpeedTreeWindSystem.ShouldDisableTerrainWind(mat9, asset9));
                mat9.SetFloat("_WIND_RIPPLE", 1f);
                Assert.False(SpeedTreeWindSystem.ShouldDisableTerrainWind(mat9, asset9));
            }
            finally
            {
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(mat9);
                Object.DestroyImmediate(asset8);
                Object.DestroyImmediate(asset9);
                Object.DestroyImmediate(shader8);
                Object.DestroyImmediate(shader9);
            }
        }

        [Fact]
        public void TerrainSpeedTreeWindBindsImmediatelySupportsSphericalAndRespectsUnmeasuredFallback()
        {
            var shader = Shader.Create("Tests/TerrainST7", 2000);
            var matOn = new Material(shader);
            matOn.SetFloat("_WindQuality", 4f);
            var matOff = new Material(shader);
            matOff.SetFloat("_WindQuality", 0f);
            var asset = new SpeedTreeWindAsset(MakeConfig8());
            var instance = new SpeedTreeWindSystem.TerrainTreeWind(asset, new Bounds(new Vector3(10f, 5f, 0f), new Vector3(4f, 10f, 4f)));
            var sphereGo = new GameObject("SphericalZone");
            var sphere = sphereGo.AddComponent<WindZone>();
            sphere.mode = WindZoneMode.Spherical;
            sphere.radius = 12f;
            sphere.windMain = 1.2f;
            sphereGo.transform.position = new Vector3(8f, 0f, 0f);
            sphereGo.SetActive(false);

            int windGlobalId = Shader.PropertyToID("_ST_WindGlobal");
            int windVectorId = Shader.PropertyToID("_ST_WindVector");
            int windVectorHistId = Shader.PropertyToID("_ST_WindVectorHistory");
            try
            {
                using (TestRelease.Pin(TestRelease.Measured))
                {
                    // Even with zero WindZones, Terrain mesh LOD binds wind constants immediately.
                    Time.s_Time = 0.033333335;
                    SpeedTreeWindSystem.Update();
                    using (DrawPropertyPool.Begin())
                    {
                        var meshProps = SpeedTreeWindSystem.ApplyTerrain(instance, matOn, isBillboard: false, MotionVectorGenerationMode.Camera, null);
                        Assert.NotNull(meshProps);
                        Assert.True(meshProps.ContainsKey(windGlobalId));
                        Assert.False(meshProps.ContainsKey(windVectorHistId));
                        Assert.InRange(((Vector4)meshProps[windGlobalId]).z, 0.099f, 0.101f);

                        // Disabled-wind material control skips binding.
                        var noWindProps = SpeedTreeWindSystem.ApplyTerrain(instance, matOff, isBillboard: false, MotionVectorGenerationMode.Camera, null);
                        Assert.Null(noWindProps);

                        // Terrain billboard LOD skips wind binding on 6000.0.
                        var bbProps = SpeedTreeWindSystem.ApplyTerrain(instance, matOn, isBillboard: true, MotionVectorGenerationMode.Camera, null);
                        Assert.Null(bbProps);
                    }

                    // Activating a spherical WindZone after PreUpdate.WindUpdate immediately starts
                    // a per-instance local wind at draw time, which advances on the next update.
                    sphereGo.SetActive(true);
                    using (DrawPropertyPool.Begin())
                        SpeedTreeWindSystem.ApplyTerrain(instance, matOn, isBillboard: false, MotionVectorGenerationMode.Camera, null);
                    Assert.NotNull(instance.Local);

                    Time.s_Time = 0.5;
                    SpeedTreeWindSystem.Update();
                    Time.s_Time = 1.0;
                    SpeedTreeWindSystem.Update();
                    using (DrawPropertyPool.Begin())
                    {
                        var localProps = SpeedTreeWindSystem.ApplyTerrain(instance, matOn, isBillboard: false, MotionVectorGenerationMode.Object, null);
                        var vec = (Vector4)localProps[windVectorId];
                        Assert.True(vec.w > 0f);
                        Assert.True(localProps.ContainsKey(windVectorHistId));
                    }

                    SpeedTreeWindSystem.DetachTerrain(instance);
                    Assert.Null(instance.Local);
                }

                // Unmeasured release family skips Terrain SpeedTree wind binding.
                using (TestRelease.Pin(TestRelease.Unmeasured))
                using (DrawPropertyPool.Begin())
                {
                    var unmeasured = SpeedTreeWindSystem.ApplyTerrain(instance, matOn, isBillboard: false, MotionVectorGenerationMode.Camera, null);
                    Assert.Null(unmeasured);
                }
            }
            finally
            {
                SpeedTreeWindSystem.DetachTerrain(instance);
                Object.DestroyImmediate(sphereGo);
                Object.DestroyImmediate(matOn);
                Object.DestroyImmediate(matOff);
                Object.DestroyImmediate(asset);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void TerrainBillboardHandlesNegativeScaleLateMaterialAndDestroyedAsset()
        {
            var shader = Shader.Create("Tests/TerrainBbEdge", 2000);
            var lateMat = new Material(shader);
            var bbAsset = new BillboardAsset { width = 4f, height = 8f, bottom = 0f, material = null };
            bbAsset.SetVertices(new[] { new Vector2(0f, 0f), new Vector2(1f, 0f), new Vector2(1f, 1f), new Vector2(0f, 1f) });
            bbAsset.SetIndices(new ushort[] { 0, 2, 1, 0, 3, 2 });
            bbAsset.SetImageTexCoords(new[] { new Vector4(0f, 0f, 1f, 1f) });

            var prefab = new GameObject("BbPrefab") { IsPersistentAsset = true };
            var lodGroup = prefab.AddComponent<LODGroup>();
            var bbChild = new GameObject("BbChild") { IsPersistentAsset = true };
            bbChild.transform.SetParent(prefab.transform, false);
            var br = bbChild.AddComponent<BillboardRenderer>();
            br.billboard = bbAsset;
            // Include a LOD with a null renderers array alongside the billboard LOD.
            lodGroup.m_LODs = new[]
            {
                new LOD(0.5f, null),
                new LOD(0.01f, new Renderer[] { br }),
            };

            var data = new TerrainData();
            data.heightmapResolution = 33;
            data.size = new Vector3(100f, 10f, 100f);
            data.treePrototypes = new[] { new TreePrototype { prefab = prefab } };
            data.treeInstances = new[]
            {
                new TreeInstance
                {
                    position = new Vector3(0.5f, 0f, 0.5f),
                    widthScale = -2f,
                    heightScale = -1.5f,
                    rotation = 0.5f,
                    color = Color.white,
                    lightmapColor = Color.white,
                    prototypeIndex = 0,
                }
            };
            var terrainGo = Terrain.CreateTerrainGameObject(data);
            var terrain = terrainGo.GetComponent<Terrain>();
            var camGo = new GameObject("Cam");
            var cam = camGo.AddComponent<Camera>();
            cam.orthographic = true;
            cam.orthographicSize = 50f;
            camGo.transform.position = new Vector3(50f, 5f, 40f);
            try
            {
                var tr = terrain.Renderer;
                tr.BuildTrees(terrain, data, terrain.GetPosition());

                // Assign BillboardAsset.material after BuildTrees: DrawnMaterial falls back to it.
                bbAsset.material = lateMat;
                var draws = new List<FrameBuilder.DrawItem>();
                var ctx = new FrameBuilder.CameraContext { Camera = cam, Position = cam.transform.position, Forward = cam.transform.forward };
                tr.CollectTrees(terrain, data, ctx, draws);
                Assert.Single(draws);
                Assert.Same(lateMat, draws[0].Material);
                Assert.Null(draws[0].Renderer);
                // Negative scale must still yield non-negative AABB extents.
                Assert.True(draws[0].Bounds.extents.x >= 0f);
                Assert.True(draws[0].Bounds.extents.y >= 0f);
                Assert.True(draws[0].Bounds.extents.z >= 0f);

                // Destroying the BillboardAsset suppresses subsequent draws safely.
                Object.DestroyImmediate(bbAsset);
                draws.Clear();
                tr.CollectTrees(terrain, data, ctx, draws);
                Assert.Empty(draws);
            }
            finally
            {
                Object.DestroyImmediate(camGo);
                Object.DestroyImmediate(terrainGo);
                Object.DestroyImmediate(data);
                Object.DestroyImmediate(prefab, true);
                if (bbAsset) Object.DestroyImmediate(bbAsset);
                Object.DestroyImmediate(lateMat);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void DisablingTerrainDetachesActiveSpeedTreeLocalWinds()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var shader = Shader.Create("Tests/TerrainDisableWind", 2000);
            var mat = new Material(shader);
            mat.SetFloat("_WindQuality", 4f);
            var mesh = new Mesh
            {
                vertices = new[] { new Vector3(-1f, 0f, 0f), new Vector3(1f, 0f, 0f), new Vector3(0f, 4f, 0f) },
                triangles = new[] { 0, 1, 2 },
            };
            mesh.RecalculateBounds();
            var asset = new SpeedTreeWindAsset(MakeConfig8());

            var prefab = new GameObject("MeshTreePrefab") { IsPersistentAsset = true };
            prefab.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = prefab.AddComponent<MeshRenderer>();
            mr.sharedMaterials = new[] { mat };
            prefab.AddComponent<Tree>().windAsset = asset;

            var data = new TerrainData();
            data.heightmapResolution = 33;
            data.size = new Vector3(100f, 10f, 100f);
            data.treePrototypes = new[] { new TreePrototype { prefab = prefab } };
            data.treeInstances = new[]
            {
                new TreeInstance
                {
                    position = new Vector3(0.5f, 0f, 0.5f),
                    widthScale = 1f,
                    heightScale = 1f,
                    rotation = 0f,
                    color = Color.white,
                    lightmapColor = Color.white,
                    prototypeIndex = 0,
                }
            };
            var terrainGo = Terrain.CreateTerrainGameObject(data);
            var terrain = terrainGo.GetComponent<Terrain>();
            var sphereGo = new GameObject("DisableSphere");
            sphereGo.transform.position = new Vector3(50f, 1f, 50f);
            var sphere = sphereGo.AddComponent<WindZone>();
            sphere.mode = WindZoneMode.Spherical;
            sphere.radius = 10f;
            sphere.windMain = 1f;
            var camGo = new GameObject("DisableCam");
            var cam = camGo.AddComponent<Camera>();
            camGo.transform.position = new Vector3(50f, 2f, 40f);
            try
            {
                var tr = terrain.Renderer;
                var draws = new List<FrameBuilder.DrawItem>();
                var ctx = new FrameBuilder.CameraContext { Camera = cam, Position = cam.transform.position, Forward = cam.transform.forward };
                tr.CollectTrees(terrain, data, ctx, draws);
                Assert.Single(draws);
                Assert.Null(draws[0].Renderer);
                Assert.NotNull(draws[0].Properties);
                Assert.Equal(1, tr.TerrainWindCountForTest);
                var terrainWind = tr.GetTerrainWindForTest(0);
                Assert.NotNull(terrainWind.Local);

                terrain.enabled = false;
                Assert.Null(terrainWind.Local);
            }
            finally
            {
                Object.DestroyImmediate(camGo);
                Object.DestroyImmediate(sphereGo);
                Object.DestroyImmediate(terrainGo);
                Object.DestroyImmediate(data);
                Object.DestroyImmediate(prefab, true);
                Object.DestroyImmediate(mesh);
                Object.DestroyImmediate(asset);
                Object.DestroyImmediate(mat);
                Object.DestroyImmediate(shader);
            }
        }

        [Fact]
        public void MultiSubmeshSpeedTreeDoesNotClobberWindPropertiesAcrossSubmeshes()
        {
            using var release = TestRelease.Pin(TestRelease.Measured);
            var shader = Shader.Create("Tests/TerrainMultiSubmeshWind", 2000);
            var matWind = new Material(shader);
            matWind.SetFloat("_WindQuality", 4f);
            var matNoWind = new Material(shader);
            matNoWind.SetFloat("_WindQuality", 0f);
            var mesh = new Mesh
            {
                vertices = new[] { new Vector3(-1f, 0f, 0f), new Vector3(1f, 0f, 0f), new Vector3(0f, 4f, 0f) },
                subMeshCount = 2,
            };
            mesh.SetTriangles(new[] { 0, 1, 2 }, 0);
            mesh.SetTriangles(new[] { 0, 1, 2 }, 1);
            mesh.RecalculateBounds();
            var asset = new SpeedTreeWindAsset(MakeConfig8());

            var prefab = new GameObject("MultiSubmeshTreePrefab") { IsPersistentAsset = true };
            prefab.AddComponent<MeshFilter>().sharedMesh = mesh;
            var mr = prefab.AddComponent<MeshRenderer>();
            mr.sharedMaterials = new[] { matWind, matNoWind };
            prefab.AddComponent<Tree>().windAsset = asset;

            var data = new TerrainData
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
                        rotation = 0f,
                        color = Color.white,
                        lightmapColor = Color.white,
                        prototypeIndex = 0,
                    },
                },
            };
            var terrainGo = Terrain.CreateTerrainGameObject(data);
            var terrain = terrainGo.GetComponent<Terrain>();
            var camGo = new GameObject("MultiSubmeshCam");
            var cam = camGo.AddComponent<Camera>();
            camGo.transform.position = new Vector3(50f, 2f, 40f);
            try
            {
                var tr = terrain.Renderer;
                var draws = new List<FrameBuilder.DrawItem>();
                var ctx = new FrameBuilder.CameraContext { Camera = cam, Position = cam.transform.position, Forward = cam.transform.forward };
                tr.CollectTrees(terrain, data, ctx, draws);
                Assert.Equal(2, draws.Count);
                Assert.NotNull(draws[0].Properties);
                Assert.NotEmpty(draws[0].Properties);
                Assert.Null(draws[1].Properties);
            }
            finally
            {
                Object.DestroyImmediate(camGo);
                Object.DestroyImmediate(terrainGo);
                Object.DestroyImmediate(data);
                Object.DestroyImmediate(prefab, true);
                Object.DestroyImmediate(mesh);
                Object.DestroyImmediate(asset);
                Object.DestroyImmediate(matWind);
                Object.DestroyImmediate(matNoWind);
                Object.DestroyImmediate(shader);
            }
        }
    }
}
