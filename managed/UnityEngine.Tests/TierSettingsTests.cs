using System;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using Xunit;
using Object = UnityEngine.Object;

namespace Unbound.Tests
{
    /// <summary>EditorGraphicsSettings.GetTierSettings reads the session's table: a group's own
    /// entry, else the entry of group 0, which stands for the groups without a rule of their own
    /// (tests/projects/tiersettings); Lightmapping.lightingDataAsset names the scene's asset.</summary>
    [Collection("RenderSettings state")]
    public sealed class TierSettingsTests
    {
        static TierSettings Quality(ShaderQuality quality) => new TierSettings { standardShaderQuality = quality, hdrMode = CameraHDRMode.FP16 };

        [Fact]
        public void AGroupWithoutItsOwnEntryTakesTheOtherGroupsOne()
        {
            try
            {
                EditorGraphicsSettings.SetTierTable(new[]
                {
                    (0, 0, Quality(ShaderQuality.High)),
                    (7, 0, Quality(ShaderQuality.Low)),
                    (7, 2, Quality(ShaderQuality.Medium)),
                });
                Assert.Equal(ShaderQuality.Low, EditorGraphicsSettings.GetTierSettings(BuildTargetGroup.Android, GraphicsTier.Tier1).standardShaderQuality);
                Assert.Equal(ShaderQuality.Medium, EditorGraphicsSettings.GetTierSettings(NamedBuildTarget.Android, GraphicsTier.Tier3).standardShaderQuality);
                // WebGL has no entry of its own: group 0's.
                Assert.Equal(ShaderQuality.High, EditorGraphicsSettings.GetTierSettings(BuildTargetGroup.WebGL, GraphicsTier.Tier1).standardShaderQuality);
                // No entry for the tier at all: the session gave no table for it, loudly.
                Assert.Throws<InvalidOperationException>(() => EditorGraphicsSettings.GetTierSettings(BuildTargetGroup.WebGL, GraphicsTier.Tier2));
                Assert.Throws<ArgumentOutOfRangeException>(() => EditorGraphicsSettings.GetTierSettings(BuildTargetGroup.Android, (GraphicsTier)5));
                // Named targets whose name is not the group's: Windows Store Apps is WSA (14), Server
                // builds for Standalone (1).
                EditorGraphicsSettings.SetTierTable(new[]
                {
                    (0, 0, Quality(ShaderQuality.High)),
                    (1, 2, Quality(ShaderQuality.Medium)),
                    (14, 0, Quality(ShaderQuality.Low)),
                });
                Assert.Equal(ShaderQuality.Low, EditorGraphicsSettings.GetTierSettings(NamedBuildTarget.WindowsStoreApps, GraphicsTier.Tier1).standardShaderQuality);
                Assert.Equal(ShaderQuality.Medium, EditorGraphicsSettings.GetTierSettings(NamedBuildTarget.Server, GraphicsTier.Tier3).standardShaderQuality);
                Assert.Equal(BuildTargetGroup.Switch, NamedBuildTarget.NintendoSwitch.ToBuildTargetGroup());
                Assert.Equal(NamedBuildTarget.WindowsStoreApps, NamedBuildTarget.FromBuildTargetGroup(BuildTargetGroup.WSA));
                Assert.Equal(NamedBuildTarget.iOS, NamedBuildTarget.FromBuildTargetGroup(BuildTargetGroup.iOS));
                Assert.Equal(NamedBuildTarget.Unknown, NamedBuildTarget.FromBuildTargetGroup(BuildTargetGroup.Unknown));
                Assert.Equal(NamedBuildTarget.LinuxHeadlessSimulation, NamedBuildTarget.FromBuildTargetGroup(BuildTargetGroup.LinuxHeadlessSimulation));
                Assert.Equal("GameCoreScarlett", NamedBuildTarget.FromBuildTargetGroup(BuildTargetGroup.GameCoreXboxSeries).TargetName);
                Assert.Equal(BuildTargetGroup.GameCoreXboxSeries, NamedBuildTarget.FromBuildTargetGroup(BuildTargetGroup.GameCoreXboxSeries).ToBuildTargetGroup());
                Assert.Throws<ArgumentException>(() => NamedBuildTarget.FromBuildTargetGroup((BuildTargetGroup)2));
            }
            finally
            {
                EditorGraphicsSettings.SetTierTable(Array.Empty<(int, int, TierSettings)>());
            }
        }

        [Fact]
        public void TheLightingDataAssetIsOneObjectPerAssetNamedAsItsFile()
        {
            Assert.Null(LightingDataAsset.Of(default));
            var builtin = new ObjectRef(20201, "0000000000000000f000000000000000", 0);
            var asset = LightingDataAsset.Of(builtin);
            Assert.Equal("LightingData", asset.name);
            Assert.Same(asset, LightingDataAsset.Of(builtin));
            if (Compat.LightmappingHooksMeasured)
            {
                var prevActive = SceneRegistry.Active;
                var prevLoaded = new System.Collections.Generic.List<SceneData>(SceneRegistry.Loaded);
                var s = SceneRegistry.Create("TestLda", "Assets/TestLda.unity", -1);
                s.IsLoaded = true;
                try
                {
                    SceneRegistry.Loaded.Clear();
                    SceneRegistry.Loaded.Add(s);
                    SceneRegistry.Active = s;
                    Lightmapping.lightingDataAsset = asset;
                    Assert.Same(asset, Lightmapping.lightingDataAsset);
                    Lightmapping.lightingDataAsset = null;
                    Assert.Null(Lightmapping.lightingDataAsset);
                }
                finally
                {
                    SceneRegistry.Loaded.Clear();
                    SceneRegistry.Loaded.AddRange(prevLoaded);
                    SceneRegistry.Active = prevActive;
                    SceneRegistry.Forget(s);
                }
            }
            else
            {
                Assert.Throws<NotSupportedException>(() => Lightmapping.lightingDataAsset = asset);
            }
        }

        [Fact]
        public void AProjectLightingDataAssetAnswersItsPath()
        {
            // A bake's LightingData.asset beside its scene: the asset database names its file.
            AssetDatabase.List("""
                [
                  {"guid":"00000000000000001000000000000000","path":"Assets","kind":"folder","importer":"DefaultImporter","labels":[]},
                  {"guid":"5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a","path":"Assets/Scenes/Lit/LightingData.asset","kind":"unknown","importer":"NativeFormatImporter","labels":[]}
                ]
                """);
            try
            {
                var asset = LightingDataAsset.Of(new ObjectRef(112000000, "5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a5a", 2));
                Assert.Equal("LightingData", asset.name);
                Assert.Equal("Assets/Scenes/Lit/LightingData.asset", AssetDatabase.GetAssetPath(asset));
            }
            finally
            {
                AssetDatabase.Invalidate();
            }
        }

        [Fact]
        public void AssigningLightingDataAssetReloadsLiveSceneLightingState()
        {
            if (!Compat.LightmappingHooksMeasured) return;
            var prevActive = SceneRegistry.Active;
            var prevLoaded = new System.Collections.Generic.List<SceneData>(SceneRegistry.Loaded);
            var prevReader = RenderSettings.s_ReadLightingDataForTests;
            var prevAmbientMode = RenderSettings.ambientMode;
            var prevSkybox = RenderSettings.skybox;
            var scene = SceneRegistry.Create("ReloadScene", "Assets/ReloadScene.unity", -1);
            scene.IsLoaded = true;
            var file = new LoadedFile { Path = scene.Path, Guid = "11111111111111111111111111111111" };
            var go = new GameObject("BakedCube");
            var mr = go.AddComponent<MeshRenderer>();
            var lightGo = new GameObject("BakedLight");
            var light = lightGo.AddComponent<Light>();
            scene.Roots.Add(go);
            scene.Roots.Add(lightGo);
            file.Objects[100] = mr;
            file.Objects[200] = light;
            scene.File = file;

            var refA = new ObjectRef(112000000, "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", 2);
            var refB = new ObjectRef(112000000, "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", 2);
            AssetDatabase.List("""
                [
                  {"guid":"00000000000000001000000000000000","path":"Assets","kind":"folder","importer":"DefaultImporter","labels":[]},
                  {"guid":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","path":"Assets/A/LightingData.asset","kind":"unknown","importer":"NativeFormatImporter","labels":[]},
                  {"guid":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","path":"Assets/B/LightingData.asset","kind":"unknown","importer":"NativeFormatImporter","labels":[]}
                ]
                """);
            try
            {
                var ldaA = LightingDataAsset.Of(refA);
                var ldaB = LightingDataAsset.Of(refB);
                SceneRegistry.Loaded.Clear();
                SceneRegistry.Loaded.Add(scene);
                SceneRegistry.Active = scene;
                RenderSettings.ambientMode = AmbientMode.Custom;
                RenderSettings.s_ReadLightingDataForTests = r =>
                {
                    if (r.Guid == refA.Guid)
                    {
                        return """
                            {
                              "ambientProbe": [0.5,0,0,0,0,0,0,0,0, 0.25,0,0,0,0,0,0,0,0, 0.125,0,0,0,0,0,0,0,0],
                              "lightmapsMode": 1,
                              "lightmaps": [{}],
                              "renderers": [{"object":100,"prefab":0,"index":0,"st":[0.5,0.5,0.25,0.125],"indexDynamic":65535,"stDynamic":[1,1,0,0]}],
                              "lights": [{"object":200,"prefab":0,"probeOcclusionLightIndex":0,"occlusionMaskChannel":-1,"lightmapBakeType":2,"mixedLightingMode":0,"isBaked":true}]
                            }
                            """;
                    }
                    if (r.Guid == refB.Guid)
                    {
                        return """
                            {
                              "ambientProbe": [0.1,0,0,0,0,0,0,0,0, 0.2,0,0,0,0,0,0,0,0, 0.8,0,0,0,0,0,0,0,0],
                              "lightmapsMode": 0,
                              "lightmaps": [{}, {}],
                              "renderers": [],
                              "lights": []
                            }
                            """;
                    }
                    return "null";
                };

                // Assign A -> populates lightmaps, renderer index/ST, light bakingOutput, ambientProbe.
                Lightmapping.lightingDataAsset = ldaA;
                Assert.Same(ldaA, Lightmapping.lightingDataAsset);
                Assert.Single(LightmapSettings.lightmaps);
                Assert.Equal(LightmapsMode.CombinedDirectional, LightmapSettings.lightmapsMode);
                Assert.Equal(0, mr.lightmapIndex);
                Assert.Equal(new Vector4(0.5f, 0.5f, 0.25f, 0.125f), mr.lightmapScaleOffset);
                Assert.True(light.bakingOutput.isBaked);
                Assert.Equal(LightmapBakeType.Baked, light.bakingOutput.lightmapBakeType);
                Assert.Equal(0.5f, RenderSettings.ambientProbe[0, 0], 4);

                // Assign null -> clears lightmaps, resets renderer/light/ambientProbe.
                Lightmapping.lightingDataAsset = null;
                Assert.Null(Lightmapping.lightingDataAsset);
                Assert.Empty(LightmapSettings.lightmaps);
                Assert.Equal(-1, mr.lightmapIndex);
                Assert.Equal(new Vector4(1f, 1f, 0f, 0f), mr.lightmapScaleOffset);
                Assert.False(light.bakingOutput.isBaked);
                Assert.Equal(LightmapBakeType.Realtime, light.bakingOutput.lightmapBakeType);
                Assert.Equal(-1, light.bakingOutput.occlusionMaskChannel);
                Assert.Equal(0f, RenderSettings.ambientProbe[0, 0], 4);

                // Assign B (another scene's LDA) -> updates lightmaps/mode/ambientProbe, leaves unmatched renderer reset.
                Lightmapping.lightingDataAsset = ldaB;
                Assert.Equal(2, LightmapSettings.lightmaps.Length);
                Assert.Equal(LightmapsMode.NonDirectional, LightmapSettings.lightmapsMode);
                Assert.Equal(-1, mr.lightmapIndex);
                Assert.False(light.bakingOutput.isBaked);
                Assert.Equal(0.8f, RenderSettings.ambientProbe[2, 0], 4);

                // Restore A -> live state returns.
                Lightmapping.lightingDataAsset = ldaA;
                Assert.Equal(0, mr.lightmapIndex);
                Assert.True(light.bakingOutput.isBaked);
                Assert.Equal(0.5f, RenderSettings.ambientProbe[0, 0], 4);
            }
            finally
            {
                RenderSettings.s_ReadLightingDataForTests = prevReader;
                RenderSettings.ambientMode = prevAmbientMode;
                RenderSettings.skybox = prevSkybox;
                LightmapSettings.Reset();
                Object.DestroyImmediate(go);
                Object.DestroyImmediate(lightGo);
                SceneRegistry.Loaded.Clear();
                SceneRegistry.Loaded.AddRange(prevLoaded);
                SceneRegistry.Active = prevActive;
                SceneRegistry.Forget(scene);
                AssetDatabase.Invalidate();
            }
        }
    }

    [Collection("Frames")]
    public sealed class BuiltinTierHdrTests
    {
        [Fact]
        public void BuiltinCameraEffectiveHdrHonorsActiveTierUseHdr()
        {
            var prevTier = Graphics.activeTier;
            var go = new GameObject("TierHdrCam");
            var cam = go.AddComponent<Camera>();
            cam.allowHDR = true;
            try
            {
                // Mobile default: all tiers disable HDR even when Camera.allowHDR is true.
                GraphicsSettings.SetActivePlatformTierHDR(false, false, false);
                Graphics.activeTier = GraphicsTier.Tier3;
                Assert.False(FrameBuilder.EffectiveAllowHDR(cam));
                FrameBuilder.PlanScreenStacks(new System.Collections.Generic.List<Camera> { cam });
                Assert.False(FrameBuilder.s_StackNeeds[cam].Hdr);

                // Control: enabling HDR on the active tier turns EffectiveAllowHDR and stack HDR on.
                GraphicsSettings.SetActivePlatformTierHDR(false, true, false);
                Assert.False(FrameBuilder.EffectiveAllowHDR(cam));
                Graphics.activeTier = GraphicsTier.Tier2;
                Assert.True(FrameBuilder.EffectiveAllowHDR(cam));
                FrameBuilder.PlanScreenStacks(new System.Collections.Generic.List<Camera> { cam });
                Assert.True(FrameBuilder.s_StackNeeds[cam].Hdr);

                // Camera.allowHDR == false still disables HDR even when the tier allows it.
                cam.allowHDR = false;
                Assert.False(FrameBuilder.EffectiveAllowHDR(cam));

                // Out-of-range activeTier clamps safely to [Tier1, Tier3].
                cam.allowHDR = true;
                GraphicsSettings.SetActivePlatformTierHDR(false, false, true);
                Graphics.activeTier = (GraphicsTier)99;
                Assert.True(FrameBuilder.EffectiveAllowHDR(cam));
            }
            finally
            {
                Graphics.activeTier = prevTier;
                GraphicsSettings.SetActivePlatformTierHDR(true, true, true);
                FrameBuilder.s_StackNeeds.Clear();
                Object.DestroyImmediate(go);
            }
        }

        [Fact]
        public void DeferredPathHonorsActiveTierUseHdr()
        {
            var prevTier = Graphics.activeTier;
            var go = new GameObject("DeferredTierHdrCam");
            var cam = go.AddComponent<Camera>();
            cam.allowHDR = true;
            cam.renderingPath = RenderingPath.DeferredShading;
            var lightRt = new RenderTexture(8, 8, 0, RenderTextureFormat.ARGB32);
            var depthRt = new RenderTexture(8, 8, 24, RenderTextureFormat.Depth);
            try
            {
                byte[] HdrEnablePattern()
                {
                    // Resolve the stream-local string ID inside the current GfxStream epoch, after
                    // RenderDeferredOpaque has emitted commands into GfxStream.Recorded.
                    uint hdrKeywordId = GfxStream.InternStringForNative("UNITY_HDR_ON");
                    byte[] pattern = new byte[6];
                    pattern[0] = 8; // GfxStream.KeywordOp
                    BitConverter.TryWriteBytes(pattern.AsSpan(1, 4), hdrKeywordId);
                    pattern[5] = 1;
                    return pattern;
                }

                var ctx = new FrameBuilder.CameraContext
                {
                    View = Matrix4x4.identity,
                    Projection = Matrix4x4.identity,
                    NearClip = 0.1f,
                    FarClip = 100f,
                };
                var vp = new Rect(0, 0, 8, 8);
                ulong depthHandle = TextureHandles.Of(depthRt);

                Graphics.activeTier = GraphicsTier.Tier3;
                GraphicsSettings.SetActivePlatformTierHDR(false, false, false);
                GfxStream.Flush();
                FrameBuilder.RenderDeferredOpaque(cam, ctx, lightRt, depthRt, depthHandle, vp, 0);
                Assert.Equal(-1, GfxStream.Recorded.IndexOf(HdrEnablePattern()));
                GfxStream.Flush();

                // Control: enabling active-tier HDR enables UNITY_HDR_ON in the deferred pass.
                GraphicsSettings.SetActivePlatformTierHDR(false, false, true);
                GfxStream.Flush();
                FrameBuilder.RenderDeferredOpaque(cam, ctx, lightRt, depthRt, depthHandle, vp, 0);
                Assert.True(GfxStream.Recorded.IndexOf(HdrEnablePattern()) >= 0);
                GfxStream.Flush();
            }
            finally
            {
                GfxStream.Flush();
                Graphics.activeTier = prevTier;
                GraphicsSettings.SetActivePlatformTierHDR(true, true, true);
                Object.DestroyImmediate(lightRt);
                Object.DestroyImmediate(depthRt);
                Object.DestroyImmediate(go);
            }
        }
    }
}
