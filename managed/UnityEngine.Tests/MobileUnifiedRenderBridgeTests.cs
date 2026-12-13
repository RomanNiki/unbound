using System;
using Unbound.Runtime;
using UnityEngine;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>
    /// Verifies that Android and iOS players drive the unified <see cref="FrameBuilder"/> ->
    /// <see cref="GfxStream"/> (<c>CommandStream</c>) pipeline rather than a separate mobile
    /// draw-list bridge, and that NativeAOT-safe sprite metadata parsing works without reflection.
    /// </summary>
    [Collection("Frames")]
    public class MobileUnifiedRenderBridgeTests
    {
        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public void StandaloneMobilePlayersDriveUnifiedFrameBuilderAndCommandStream(bool isAndroid, bool isIos)
        {
            bool prevAndroid = ProjectInfo.IsAndroidPlayer;
            bool prevIos = ProjectInfo.IsIosPlayer;
            int prevWidth = Screen.width;
            int prevHeight = Screen.height;

            GameObject camGo = null;
            GameObject cubeGo = null;
            Mesh mesh = null;
            Material mat = null;
            try
            {
                ProjectInfo.IsAndroidPlayer = isAndroid;
                ProjectInfo.IsIosPlayer = isIos;
                Assert.True(ProjectInfo.IsStandalonePlayer);

                Screen.SetInitialSize(720, 1280);
                FrameBuilder.EnsureRegistered();

                camGo = new GameObject("MobileUnifiedCam");
                var cam = camGo.AddComponent<Camera>();
                cam.clearFlags = CameraClearFlags.SolidColor;
                cam.backgroundColor = new Color(0.2f, 0.3f, 0.4f, 1f);
                camGo.transform.position = new Vector3(0f, 0f, -5f);

                cubeGo = new GameObject("MobileUnifiedMesh");
                var mf = cubeGo.AddComponent<MeshFilter>();
                var mr = cubeGo.AddComponent<MeshRenderer>();
                mesh = new Mesh
                {
                    vertices = new[] { Vector3.zero, Vector3.right, Vector3.up },
                    normals = new[] { Vector3.back, Vector3.back, Vector3.back },
                };
                mesh.SetTriangles(new[] { 0, 1, 2 }, 0);
                mf.sharedMesh = mesh;
                mat = new Material(Shader.Create("Standard", 2000));
                mr.sharedMaterial = mat;

                long flushesBefore = GfxStream.FlushCount;
                PlayerLoopDriver.StepStandaloneFrame(1f / 60f);
                long flushesAfter = GfxStream.FlushCount;

                Assert.True(flushesAfter > flushesBefore, "Expected unified GfxStream flush on mobile player.");
                Assert.True(FrameBuilder.s_DrawCount >= 1, "Expected FrameBuilder to emit MeshRenderer draw on mobile.");
            }
            finally
            {
                if (cubeGo != null) Object.DestroyImmediate(cubeGo);
                if (camGo != null) Object.DestroyImmediate(camGo);
                if (mesh != null) Object.DestroyImmediate(mesh);
                if (mat != null) Object.DestroyImmediate(mat);
                Screen.SetInitialSize(prevWidth, prevHeight);
                ProjectInfo.IsAndroidPlayer = prevAndroid;
                ProjectInfo.IsIosPlayer = prevIos;
            }
        }

        [Fact]
        public void ParseImportedSpritesAotHandlesAtlasEntriesAndEmptyLists()
        {
            const string json = """
                {
                  "name": "HeroAtlas",
                  "sprites": [
                    {
                      "fileId": 21300000,
                      "name": "Hero_Idle_0",
                      "spriteId": "abc123",
                      "rect": [0, 0, 64, 64],
                      "pivot": [0.5, 0.25],
                      "border": [2, 3, 4, 5],
                      "pixelsPerUnit": 32,
                      "meshType": 1,
                      "polygon": false
                    }
                  ]
                }
                """;
            var tex = new Texture2D(64, 64);
            try
            {
                var parsed = AssetImporters.ParseImportedSpritesAot(tex, "Fallback", json);
                Assert.Single(parsed);
                var (fileId, sprite) = parsed[0];
                Assert.Equal(21300000L, fileId);
                Assert.Equal("Hero_Idle_0", sprite.name);
                Assert.Equal(new Rect(0f, 0f, 64f, 64f), sprite.rect);
                Assert.Equal(32f, sprite.pixelsPerUnit);
                Assert.Equal(new Vector4(2f, 3f, 4f, 5f), sprite.border);

                // Control: empty sprite payload returns cleanly without reflection exceptions.
                var empty = AssetImporters.ParseImportedSpritesAot(tex, "Empty", """{"name":"Empty","sprites":[]}""");
                Assert.Empty(empty);
            }
            finally
            {
                Object.DestroyImmediate(tex);
            }
        }

        [Fact]
        public void FrameworkCompatMetadataTokenReturnsDeterministicTokensAndRejectsNull()
        {
            var field = typeof(Vector3).GetField(nameof(Vector3.x));
            var method = typeof(Vector3).GetMethod(nameof(Vector3.Normalize), Type.EmptyTypes);
            Assert.NotNull(field);
            Assert.NotNull(method);

            int fieldToken1 = Unbound.FrameworkCompat.get_MetadataToken(field);
            int fieldToken2 = Unbound.FrameworkCompat.get_MetadataToken(field);
            int methodToken = Unbound.FrameworkCompat.get_MetadataToken(method);

            Assert.Equal(fieldToken1, fieldToken2);
            Assert.NotEqual(0, fieldToken1);
            Assert.NotEqual(fieldToken1, methodToken);
            Assert.Throws<NullReferenceException>(() => Unbound.FrameworkCompat.get_MetadataToken(null));
        }

        sealed class StubRenderPipelineAsset : UnityEngine.Rendering.RenderPipelineAsset
        {
            protected override UnityEngine.Rendering.RenderPipeline CreatePipeline() => null;
        }

        [Fact]
        public void LoadProjectRenderPipelinesFromSettingsReadsGraphicsAndQualityAssets()
        {
            string tempRoot = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "unbound-srp-settings-test-" + Guid.NewGuid().ToString("N"));
            string settingsDir = System.IO.Path.Combine(tempRoot, "ProjectSettings");
            System.IO.Directory.CreateDirectory(settingsDir);
            string gfxAsset = System.IO.Path.Combine(settingsDir, "GraphicsSettings.asset");
            string qualityAsset = System.IO.Path.Combine(settingsDir, "QualitySettings.asset");
            System.IO.File.WriteAllText(gfxAsset, "%YAML 1.1\n");
            System.IO.File.WriteAllText(qualityAsset, "%YAML 1.1\n");

            string prevProjectPath = ProjectInfo.ProjectPath;
            var prevLoader = Native.DocumentLoaderOverride;
            var prevProject = UnityEngine.Rendering.GraphicsSettings.Project;
            bool prevLinear = UnityEngine.Rendering.GraphicsSettings.lightsUseLinearIntensity;
            bool prevColorTemp = UnityEngine.Rendering.GraphicsSettings.lightsUseColorTemperature;
            var prevSortMode = UnityEngine.Rendering.GraphicsSettings.transparencySortMode;
            string[] prevQualityNames = QualitySettings.names;
            int prevQualityLevel = QualitySettings.GetQualityLevel();
            const string rpGuid = "1234567890abcdef1234567890abcdef";
            const string qualityRpGuid = "fedcba0987654321fedcba0987654321";
            var qualityRp = ScriptableObject.CreateInstance<StubRenderPipelineAsset>();
            int qualityChangedEvents = 0;
            Action<int, int> onQualityChanged = (_, _) => qualityChangedEvents++;
            QualitySettings.activeQualityLevelChanged += onQualityChanged;
            try
            {
                AssetDatabaseRuntime.SetCachedObjectForTests(qualityRpGuid, 11400000L, qualityRp);
                ProjectInfo.ProjectPath = tempRoot;
                Native.DocumentLoaderOverride = path =>
                {
                    if (string.Equals(path, gfxAsset, StringComparison.Ordinal))
                    {
                        var rpRef = new YNode
                        {
                            Kind = YKind.Map,
                            Keys = new[] { "fileID", "guid", "type" },
                            Values = new[]
                            {
                                new YNode { Kind = YKind.Scalar, Scalar = "11400000" },
                                new YNode { Kind = YKind.Scalar, Scalar = rpGuid },
                                new YNode { Kind = YKind.Scalar, Scalar = "2" },
                            },
                        };
                        var body = new YNode
                        {
                            Kind = YKind.Map,
                            Keys = new[]
                            {
                                "m_CustomRenderPipeline",
                                "m_LightsUseLinearIntensity",
                                "m_LightsUseColorTemperature",
                                "m_TransparencySortMode",
                            },
                            Values = new[]
                            {
                                rpRef,
                                new YNode { Kind = YKind.Scalar, Scalar = "1" },
                                new YNode { Kind = YKind.Scalar, Scalar = "1" },
                                new YNode { Kind = YKind.Scalar, Scalar = "2" },
                            },
                        };
                        return new System.Collections.Generic.List<YDocument>
                        {
                            new YDocument { ClassId = 30, FileId = 1, TypeName = "GraphicsSettings", Body = body },
                        };
                    }
                    if (string.Equals(path, qualityAsset, StringComparison.Ordinal))
                    {
                        var nullRef = new YNode
                        {
                            Kind = YKind.Map,
                            Keys = new[] { "fileID" },
                            Values = new[] { new YNode { Kind = YKind.Scalar, Scalar = "0" } },
                        };
                        var qlRpRef = new YNode
                        {
                            Kind = YKind.Map,
                            Keys = new[] { "fileID", "guid", "type" },
                            Values = new[]
                            {
                                new YNode { Kind = YKind.Scalar, Scalar = "11400000" },
                                new YNode { Kind = YKind.Scalar, Scalar = qualityRpGuid },
                                new YNode { Kind = YKind.Scalar, Scalar = "2" },
                            },
                        };
                        var low = new YNode
                        {
                            Kind = YKind.Map,
                            Keys = new[] { "name", "customRenderPipeline" },
                            Values = new[] { new YNode { Kind = YKind.Scalar, Scalar = "Low" }, nullRef },
                        };
                        var high = new YNode
                        {
                            Kind = YKind.Map,
                            Keys = new[] { "name", "customRenderPipeline" },
                            Values = new[] { new YNode { Kind = YKind.Scalar, Scalar = "High" }, qlRpRef },
                        };
                        var body = new YNode
                        {
                            Kind = YKind.Map,
                            Keys = new[] { "m_CurrentQuality", "m_QualitySettings" },
                            Values = new[]
                            {
                                new YNode { Kind = YKind.Scalar, Scalar = "1" },
                                new YNode { Kind = YKind.Seq, Items = new[] { low, high } },
                            },
                        };
                        return new System.Collections.Generic.List<YDocument>
                        {
                            new YDocument { ClassId = 47, FileId = 1, TypeName = "QualitySettings", Body = body },
                        };
                    }
                    return new System.Collections.Generic.List<YDocument>();
                };

                UnityEngine.Rendering.GraphicsSettings.LoadProjectRenderPipelinesFromSettings();

                Assert.NotNull(UnityEngine.Rendering.GraphicsSettings.Project.Default);
                Assert.Equal(rpGuid, UnityEngine.Rendering.GraphicsSettings.Project.Default.Value.Guid);
                Assert.Equal(11400000L, UnityEngine.Rendering.GraphicsSettings.Project.Default.Value.FileId);
                Assert.True(UnityEngine.Rendering.GraphicsSettings.lightsUseLinearIntensity);
                Assert.True(UnityEngine.Rendering.GraphicsSettings.lightsUseColorTemperature);
                Assert.Equal(TransparencySortMode.Orthographic, UnityEngine.Rendering.GraphicsSettings.transparencySortMode);
                // Per-quality-level customRenderPipeline must resolve non-null (not poisoned by an early SetQualityLevel)
                // and must not fire activeQualityLevelChanged during initial boot.
                Assert.Equal(1, QualitySettings.GetQualityLevel());
                Assert.Same(qualityRp, QualitySettings.renderPipeline);
                Assert.Same(qualityRp, UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline);
                Assert.Equal(0, qualityChangedEvents);
            }
            finally
            {
                QualitySettings.activeQualityLevelChanged -= onQualityChanged;
                AssetDatabaseRuntime.SetCachedObjectForTests(qualityRpGuid, 11400000L, null);
                Object.DestroyImmediate(qualityRp);
                UnityEngine.Rendering.GraphicsSettings.Project = prevProject;
                UnityEngine.Rendering.GraphicsSettings.lightsUseLinearIntensity = prevLinear;
                UnityEngine.Rendering.GraphicsSettings.lightsUseColorTemperature = prevColorTemp;
                UnityEngine.Rendering.GraphicsSettings.transparencySortMode = prevSortMode;
                QualitySettings.Internal_SetNames(prevQualityNames);
                QualitySettings.ClearPipelineCache();
                QualitySettings.Internal_SetInitialQualityLevel(prevQualityLevel);
                Native.DocumentLoaderOverride = prevLoader;
                ProjectInfo.ProjectPath = prevProjectPath;
                if (System.IO.Directory.Exists(tempRoot))
                    System.IO.Directory.Delete(tempRoot, recursive: true);
            }
        }
    }
}
