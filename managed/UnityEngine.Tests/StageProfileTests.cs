using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.Tests;
using Xunit;

namespace Unbound.Tests
{
    [Collection("Frames")]
    public sealed class StageProfileTests
    {
        [Theory]
        [InlineData("1", true)]
        [InlineData("true", true)]
        [InlineData("TRUE", true)]
        [InlineData("yes", true)]
        [InlineData(" on ", true)]
        [InlineData("", false)]
        [InlineData(null, false)]
        [InlineData("0", false)]
        [InlineData("false", false)]
        [InlineData("no", false)]
        [InlineData("off", false)]
        [InlineData("2", false)]
        public void ParseFlagValueMatchesExpectedRules(string input, bool expected)
        {
            Assert.Equal(expected, StageProfile.ParseFlagValue(input));
        }

        [Fact]
        public void DisabledModeIsNoOpAndEmitsNothing()
        {
            var lines = new List<string>();
            using (StageProfile.OverrideForTests(enabled: false, lines.Add))
            {
                Assert.False(StageProfile.IsEnabled);
                Assert.Equal(0L, StageProfile.BeginTimestamp());

                StageProfile.EmitPhase("runtime_init", 12.5);
                StageProfile.EmitFirstSceneLoad("MainMenu", 34.2);
                StageProfile.EmitSceneLoad("Level01", LoadSceneMode.Single, async: true, durMs: 55.0, default);
                StageProfile.EmitAssetBundleLoad("/tmp/assets/shared.bundle", async: false, durMs: 8.5);

                // Calling real AssetBundle APIs while disabled must not emit any stage telemetry.
                Assert.Null(AssetBundle.LoadFromMemory(new byte[] { 1, 2, 3, 4 }));
            }

            Assert.Empty(lines);
        }

        [Fact]
        public void EnabledModeEmitsStructuredSceneLoadWithNativeCounterDeltas()
        {
            var lines = new List<string>();
            var rpcRequests = new List<(string Method, string Req)>();
            int callIndex = 0;

            var prevOverride = Native.CallOverride;
            Native.CallOverride = (method, req) =>
            {
                rpcRequests.Add((method, req));
                if (method == "stage-profile-counters")
                {
                    callIndex++;
                    if (callIndex == 1)
                        return "enabled=1 t_ms=100.25 pso_count=10 pso_us=50000 tex_count=4 tex_us=20000 mesh_count=2 mesh_us=5000";
                    return "enabled=1 t_ms=245.75 pso_count=15 pso_us=87500 tex_count=7 tex_us=35250 mesh_count=3 mesh_us=8000";
                }
                return null;
            };

            try
            {
                using (StageProfile.OverrideForTests(enabled: true, lines.Add))
                {
                    Assert.True(StageProfile.IsEnabled);
                    Assert.NotEqual(0L, StageProfile.BeginTimestamp());

                    var before = StageProfile.SnapshotCounters(syncWatermark: false);
                    StageProfile.EmitSceneLoad("Game Arena", LoadSceneMode.Additive, async: true, durMs: 145.5, before);
                }
            }
            finally
            {
                Native.CallOverride = prevOverride;
            }

            Assert.Single(lines);
            Assert.Equal(
                "[UNBOUND_STAGE] phase=scene_load t_ms=245.75 dur_ms=145.50 scene=Game_Arena mode=Additive async=1 pso_delta_count=5 pso_delta_ms=37.50 tex_delta_ms=15.25 pso_total_count=15 pso_total_ms=87.50 tex_total_ms=35.25 mesh_total_ms=8.00",
                lines[0]);
            Assert.Equal(2, rpcRequests.Count);
            Assert.Equal(("stage-profile-counters", ""), rpcRequests[0]);
            Assert.Equal(("stage-profile-counters", ""), rpcRequests[1]);
        }

        [Fact]
        public void EnabledModeEmitsAssetBundleLoadForSyncAndAsyncEntryPoints()
        {
            var lines = new List<string>();
            var prevOverride = Native.CallOverride;
            Native.CallOverride = (method, req) =>
                method == "stage-profile-counters"
                    ? "enabled=1 t_ms=312.50 pso_count=0 pso_us=0 tex_count=0 tex_us=0 mesh_count=0 mesh_us=0"
                    : null;

            try
            {
                using (StageProfile.OverrideForTests(enabled: true, lines.Add))
                {
                    AssetBundle.LoadFromFile("/nonexistent/path/catalog_core.bundle");
                    AssetBundle.LoadFromFileAsync("/nonexistent/path/level_01.bundle");
                    AssetBundle.LoadFromMemory(new byte[] { 0x00, 0x01, 0x02, 0x03 });
                    using var stream = new MemoryStream(new byte[] { 0x00, 0x01, 0x02, 0x03 });
                    AssetBundle.LoadFromStreamAsync(stream);
                }
            }
            finally
            {
                Native.CallOverride = prevOverride;
            }

            Assert.Equal(4, lines.Count);
            Assert.Contains("phase=assetbundle_load t_ms=312.50 ", lines[0]);
            Assert.Contains("bundle=catalog_core.bundle async=0", lines[0]);
            Assert.Contains("phase=assetbundle_load t_ms=312.50 ", lines[1]);
            Assert.Contains("bundle=level_01.bundle async=1", lines[1]);
            Assert.Contains("phase=assetbundle_load t_ms=312.50 ", lines[2]);
            Assert.Contains("bundle=Memory async=0", lines[2]);
            Assert.Contains("phase=assetbundle_load t_ms=312.50 ", lines[3]);
            Assert.Contains("bundle=IO.Stream async=1", lines[3]);
        }

        [Fact]
        public void EnabledModeEmitsSceneLoadFromSceneManagerLoadScene()
        {
            var lines = new List<string>();
            int counterCalls = 0;
            var prevOverride = Native.CallOverride;
            Native.CallOverride = (method, req) =>
            {
                if (method != "stage-profile-counters") return null;
                counterCalls++;
                return counterCalls == 1
                    ? "enabled=1 t_ms=420.00 pso_count=3 pso_us=9000 tex_count=2 tex_us=4000 mesh_count=1 mesh_us=1000"
                    : "enabled=1 t_ms=500.00 pso_count=5 pso_us=19000 tex_count=3 tex_us=7500 mesh_count=1 mesh_us=1000";
            };

            var savedBuildScenes = ProjectInfo.BuildScenes.ToList();
            var originalReader = SceneLoader.DocumentReader;
            int savedFrameCount = Time.s_FrameCount;
            Scene loadedScene = default;

            try
            {
                ProjectInfo.BuildScenes.Clear();
                ProjectInfo.BuildScenes.Add(("Assets/Scenes/StageTestScene.unity", "11111111111111111111111111111111"));
                SceneLoader.DocumentReader = _ => new List<YDocument>();

                using (StageProfile.OverrideForTests(enabled: true, lines.Add))
                {
                    var op = SceneManager.LoadSceneAsync("StageTestScene", LoadSceneMode.Additive);
                    Assert.NotNull(op);
                    for (int step = 0; step < 8 && !op.isDone; step++)
                    {
                        Time.s_FrameCount++;
                        SceneManagerInternal.PreparePending();
                        SceneManagerInternal.ProcessPending();
                    }
                    Assert.True(op.isDone, "async scene load should complete");
                    loadedScene = SceneManager.GetSceneByName("StageTestScene");
                }
            }
            finally
            {
                if (loadedScene.IsValid() && loadedScene.isLoaded)
                {
                    var unload = SceneManager.UnloadSceneAsync(loadedScene);
                    for (int step = 0; step < 8 && unload != null && !unload.isDone; step++)
                    {
                        Time.s_FrameCount++;
                        SceneManagerInternal.PreparePending();
                        SceneManagerInternal.ProcessPending();
                    }
                }
                Time.s_FrameCount = savedFrameCount;
                SceneLoader.DocumentReader = originalReader;
                ProjectInfo.BuildScenes.Clear();
                ProjectInfo.BuildScenes.AddRange(savedBuildScenes);
                Native.CallOverride = prevOverride;
            }

            Assert.Single(lines);
            Assert.StartsWith("[UNBOUND_STAGE] phase=scene_load t_ms=500.00 dur_ms=", lines[0]);
            Assert.Contains(" scene=StageTestScene mode=Additive async=1 pso_delta_count=2 pso_delta_ms=10.00 tex_delta_ms=3.50 pso_total_count=5 pso_total_ms=19.00 tex_total_ms=7.50 mesh_total_ms=1.00", lines[0]);
        }

        [Fact]
        public void SanitizeAndBasenameHandleUrlsWhitespaceAndEmptyInputs()
        {
            Assert.Equal("unknown", StageProfile.SanitizeToken(""));
            Assert.Equal("Main_Menu_01", StageProfile.SanitizeToken("Main Menu\t01"));
            Assert.Equal("shared_assets.bundle", StageProfile.BundleBasename("https://cdn.example.test/v1/shared assets.bundle?sig=abc"));
            Assert.Equal("unknown", StageProfile.BundleBasename(null));
        }
    }
}
