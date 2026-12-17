using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.Rendering;
using Xunit;

namespace Unbound.Tests
{
    /// <summary>The environment precomputed realtime GI reads, as the Unity 6000.0.71f1 Editor
    /// makes it (tests/projects/realtimegi: room-env*, room-gradient*, room-sky-none,
    /// room-ambient-custom, room-envdata*). The skybox's own faces need the renderer: the probe
    /// covers them.</summary>
    [Collection("RenderSettings state")]
    public class RealtimeGIEnvironmentTests
    {
        const int Face = 8 * 8 * 3;

        static void WithAmbient(Action test)
        {
            var mode = RenderSettings.ambientMode;
            var sky = RenderSettings.ambientSkyColor;
            var equator = RenderSettings.ambientEquatorColor;
            var ground = RenderSettings.ambientGroundColor;
            float intensity = RenderSettings.ambientIntensity;
            var skybox = RenderSettings.skybox;
            var probe = RenderSettings.s_EnvironmentProbe;
            var baked = RenderSettings.s_BakedProbe;
            var given = RenderSettings.s_CustomProbe;
            var serialized = RenderSettings.s_SerializedProbe;
            try
            {
                RenderSettings.skybox = null;
                RenderSettings.s_SerializedProbe = null;
                test();
            }
            finally
            {
                RenderSettings.s_EnvironmentProbe = probe;
                RenderSettings.s_BakedProbe = baked;
                RenderSettings.s_CustomProbe = given;
                RenderSettings.s_SerializedProbe = serialized;
                RenderSettings.skybox = skybox;
                RenderSettings.ambientMode = mode;
                RenderSettings.ambientSkyColor = sky;
                RenderSettings.ambientEquatorColor = equator;
                RenderSettings.ambientGroundColor = ground;
                RenderSettings.ambientIntensity = intensity;
                RenderSettings.skybox = skybox;
                RealtimeGI.EnvironmentChanged();
            }
        }

        // The sky Lightmapping.Bake takes (tests/projects/bakedbuffers Sky, SkyRealtime,
        // SkyRealtimeBaked): the ambient colour, unless Realtime Global Illumination keeps the
        // environment's light in its own lightmaps.
        [Theory]
        [InlineData(false, true, true)]
        [InlineData(true, true, false)]
        [InlineData(true, false, true)]
        public void ABakesSkyIsBlackWhereTheRealtimeLightmapsTakeTheEnvironment(bool realtimeGI, bool realtimeEnvironment, bool lit) =>
            WithAmbient(() =>
            {
                RenderSettings.ambientMode = AmbientMode.Flat;
                RenderSettings.ambientSkyColor = new Color(0.4f, 0.6f, 0.9f);
                var settings = new LightingSettings { bakedGI = true, realtimeGI = realtimeGI, realtimeEnvironmentLighting = realtimeEnvironment };
                var sky = BakedAtlas.SkyOf(settings);
                Assert.Equal(6 * 128 * 128 * 3, sky.Length);
                var linear = new Color(0.4f, 0.6f, 0.9f).linear;
                var want = lit ? new[] { linear.r, linear.g, linear.b } : new[] { 0f, 0f, 0f };
                for (int i = 0; i < sky.Length; i += 3)
                    Assert.Equal(want, new[] { sky[i], sky[i + 1], sky[i + 2] });
            });

        static void AssertFace(int face, Color gamma)
        {
            var linear = gamma.linear;
            var faces = RealtimeGI.EnvironmentFaces;
            for (int i = face * Face; i < (face + 1) * Face; i += 3)
            {
                Assert.Equal(linear.r, faces[i]);
                Assert.Equal(linear.g, faces[i + 1]);
                Assert.Equal(linear.b, faces[i + 2]);
            }
        }

        static float[] Cube()
        {
            var data = new float[8 * 8 * 6 * 4];
            for (int i = 0; i < data.Length; i++) data[i] = i * 0.001f;
            return data;
        }

        static void AssertCube(float[] data)
        {
            var faces = RealtimeGI.EnvironmentFaces;
            for (int texel = 0; texel < 6 * 64; texel++)
                for (int c = 0; c < 3; c++)
                    Assert.Equal(data[4 * texel + c], faces[3 * texel + c]);
        }

        [Fact]
        public void AnAmbientColorFillsTheCubeWhateverTheIntensity()
        {
            WithAmbient(() =>
            {
                var color = new Color(0.6f, 0.5f, 0.2f);
                RenderSettings.ambientMode = AmbientMode.Flat;
                RenderSettings.ambientLight = color;
                RenderSettings.ambientIntensity = 1f;
                RealtimeGI.UpdateEnvironment();
                for (int face = 0; face < 6; face++) AssertFace(face, color);
                // The intensity scales a skybox's light only: nothing is made again.
                int version = RealtimeGI.EnvironmentVersion;
                RenderSettings.ambientIntensity = 2f;
                RealtimeGI.UpdateEnvironment();
                Assert.Equal(version, RealtimeGI.EnvironmentVersion);
                // The color of a custom ambient mode, and of a skybox mode without a skybox.
                var other = new Color(0.2f, 0.7f, 0.3f);
                RenderSettings.ambientLight = other;
                foreach (var mode in new[] { AmbientMode.Custom, AmbientMode.Skybox })
                {
                    RenderSettings.ambientMode = mode;
                    RealtimeGI.UpdateEnvironment();
                    for (int face = 0; face < 6; face++) AssertFace(face, other);
                }
            });
        }

        [Fact]
        public void ASceneWithBakedEnvironmentLightingTakesOnlyAScriptsCube()
        {
            // tests/projects/realtimegi roombakedenvironment-*: the ambient source lights
            // nothing of such a scene's realtime GI (-color, -alone);
            // DynamicGI.SetEnvironmentData does (-envdata), also after the ambient color
            // changes (-envdata-color) or another source is chosen (-envdata-source), until
            // DynamicGI.UpdateEnvironment (-envdata-update). A skybox as the source and its
            // intensity (-envdata-sky, -envdata-intensity) need the renderer: the probe alone
            // covers them.
            WithAmbient(() =>
            {
                RenderSettings.ambientMode = AmbientMode.Flat;
                RenderSettings.ambientLight = new Color(0.6f, 0.5f, 0.2f);
                RealtimeGI.EnvironmentChanged();
                RealtimeGI.UpdateEnvironment();
                Assert.Contains(RealtimeGI.EnvironmentOf(false), v => v > 0f);
                Assert.All(RealtimeGI.EnvironmentOf(true), v => Assert.Equal(0f, v));
                var data = new float[6 * 8 * 8 * 4];
                for (int i = 0; i < data.Length; i++) data[i] = 0.25f;
                DynamicGI.SetEnvironmentData(data);
                Assert.All(RealtimeGI.EnvironmentOf(true), v => Assert.Equal(0.25f, v));
                Assert.All(RealtimeGI.EnvironmentOf(false), v => Assert.Equal(0.25f, v));
                // The ambient color changes: the other scenes take it, this one keeps the cube.
                int version = RealtimeGI.EnvironmentVersion;
                RenderSettings.ambientLight = new Color(0.1f, 0.5f, 0.2f);
                RealtimeGI.UpdateEnvironment();
                Assert.NotEqual(version, RealtimeGI.EnvironmentVersion);
                Assert.All(RealtimeGI.EnvironmentOf(true), v => Assert.Equal(0.25f, v));
                Assert.Contains(RealtimeGI.EnvironmentOf(false), v => v != 0.25f);
                // Another source: the same.
                version = RealtimeGI.EnvironmentVersion;
                RenderSettings.ambientMode = AmbientMode.Trilight;
                RealtimeGI.UpdateEnvironment();
                Assert.NotEqual(version, RealtimeGI.EnvironmentVersion);
                Assert.All(RealtimeGI.EnvironmentOf(true), v => Assert.Equal(0.25f, v));
                // DynamicGI.UpdateEnvironment drops it, and the scenes take the change at once.
                version = RealtimeGI.EnvironmentVersion;
                DynamicGI.UpdateEnvironment();
                Assert.NotEqual(version, RealtimeGI.EnvironmentVersion);
                Assert.All(RealtimeGI.EnvironmentOf(true), v => Assert.Equal(0f, v));
            });
        }

        [Fact]
        public void ASceneLoadedAloneTakesNothingOfAnEarlierCube()
        {
            // tests/projects/realtimegi room-envdata-loaded and
            // roombakedenvironment-envdata-loaded: after DynamicGI.SetEnvironmentData, a scene
            // loaded alone has the environment its ambient source makes, also when the source's
            // inputs are what they were when the cube was given; with baked environment
            // lighting it has none.
            WithAmbient(() =>
            {
                RenderSettings.ambientMode = AmbientMode.Flat;
                var ambient = new Color(0.6f, 0.5f, 0.2f);
                RenderSettings.ambientLight = ambient;
                RealtimeGI.EnvironmentChanged();
                RealtimeGI.UpdateEnvironment();
                var data = new float[6 * 8 * 8 * 4];
                for (int i = 0; i < data.Length; i++) data[i] = 0.25f;
                DynamicGI.SetEnvironmentData(data);
                RealtimeGI.UpdateEnvironment();
                Assert.All(RealtimeGI.EnvironmentOf(false), v => Assert.Equal(0.25f, v));
                Assert.All(RealtimeGI.EnvironmentOf(true), v => Assert.Equal(0.25f, v));
                RealtimeGI.Reset();
                Assert.All(RealtimeGI.EnvironmentOf(true), v => Assert.Equal(0f, v));
                RealtimeGI.UpdateEnvironment();
                for (int face = 0; face < 6; face++) AssertFace(face, ambient);
            });
        }

        [Fact]
        public void TheAmbientSourceIsNotReadWhileEveryLoadedSceneHasBakedEnvironmentLighting()
        {
            // The faces are made once a scene takes them (no measurement of its own: nothing
            // reads them meanwhile).
            const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var scenes = (System.Collections.IList)typeof(RealtimeGI).GetField("s_Scenes", Hidden).GetValue(null);
            var type = typeof(RealtimeGI).GetNestedType("GIScene", Hidden);
            var baked = Activator.CreateInstance(type, true);
            type.GetField("BakedEnvironment", Hidden).SetValue(baked, true);
            WithAmbient(() =>
            {
                RenderSettings.ambientMode = AmbientMode.Flat;
                RenderSettings.ambientLight = new Color(0.6f, 0.5f, 0.2f);
                RealtimeGI.EnvironmentChanged();
                RealtimeGI.UpdateEnvironment();
                scenes.Add(baked);
                try
                {
                    var other = new Color(0.1f, 0.5f, 0.2f);
                    RenderSettings.ambientLight = other;
                    int version = RealtimeGI.EnvironmentVersion;
                    RealtimeGI.UpdateEnvironment();
                    Assert.Equal(version, RealtimeGI.EnvironmentVersion);
                    scenes.Remove(baked);
                    RealtimeGI.UpdateEnvironment();
                    Assert.NotEqual(version, RealtimeGI.EnvironmentVersion);
                    for (int face = 0; face < 6; face++) AssertFace(face, other);
                }
                finally
                {
                    scenes.Remove(baked);
                }
            });
        }

        [Fact]
        public void AGradientGivesItsColorsToTheFaces()
        {
            WithAmbient(() =>
            {
                Color sky = new Color(0.5f, 0.6f, 0.9f), equator = new Color(0.4f, 0.35f, 0.3f), ground = new Color(0.15f, 0.12f, 0.1f);
                RenderSettings.ambientMode = AmbientMode.Trilight;
                RenderSettings.ambientSkyColor = sky;
                RenderSettings.ambientEquatorColor = equator;
                RenderSettings.ambientGroundColor = ground;
                RenderSettings.ambientIntensity = 2f;
                RealtimeGI.UpdateEnvironment();
                // +X, -X, +Y, -Y, +Z, -Z.
                var expected = new[] { equator, equator, sky, ground, equator, equator };
                for (int face = 0; face < 6; face++) AssertFace(face, expected[face]);
                // One color changed: made again.
                ground = new Color(0.3f, 0.1f, 0.1f);
                RenderSettings.ambientGroundColor = ground;
                RealtimeGI.UpdateEnvironment();
                AssertFace(3, ground);
                AssertFace(2, sky);
            });
        }

        [Fact]
        public void SetEnvironmentDataStandsUntilTheAmbientSourceChanges()
        {
            WithAmbient(() =>
            {
                RenderSettings.ambientMode = AmbientMode.Flat;
                RenderSettings.ambientLight = new Color(0.1f, 0.2f, 0.3f);
                RealtimeGI.UpdateEnvironment();
                var data = Cube();
                int version = RealtimeGI.EnvironmentVersion;
                DynamicGI.SetEnvironmentData(data);
                Assert.NotEqual(version, RealtimeGI.EnvironmentVersion);
                AssertCube(data);
                // Later updates keep it, without making anything again.
                version = RealtimeGI.EnvironmentVersion;
                RealtimeGI.UpdateEnvironment();
                RealtimeGI.UpdateEnvironment();
                Assert.Equal(version, RealtimeGI.EnvironmentVersion);
                AssertCube(data);
                // A change of the ambient source replaces it.
                var color = new Color(0.3f, 0.2f, 0.1f);
                RenderSettings.ambientLight = color;
                RealtimeGI.UpdateEnvironment();
                AssertFace(0, color);
                // So does DynamicGI.UpdateEnvironment, with nothing changed.
                DynamicGI.SetEnvironmentData(data);
                AssertCube(data);
                DynamicGI.UpdateEnvironment();
                RealtimeGI.UpdateEnvironment();
                AssertFace(5, color);
                // And another ambient source (documented; tests/projects/realtimegi
                // room-envdata-source): the gradient's colors over the data.
                DynamicGI.SetEnvironmentData(data);
                var ground = new Color(0.15f, 0.12f, 0.1f);
                RenderSettings.ambientGroundColor = ground;
                RealtimeGI.UpdateEnvironment();
                AssertCube(data);
                RenderSettings.ambientMode = AmbientMode.Trilight;
                RealtimeGI.UpdateEnvironment();
                AssertFace(2, color);
                AssertFace(3, ground);
                // The ambient intensity scales nothing of a gradient, and data set there stands
                // when it changes (room-envdata-gradient-intensity).
                DynamicGI.SetEnvironmentData(data);
                RenderSettings.ambientIntensity = 3f;
                RealtimeGI.UpdateEnvironment();
                AssertCube(data);
            });
        }

        [Fact]
        public void SetEnvironmentDataRefusesOtherArrays()
        {
            WithAmbient(() =>
            {
                RenderSettings.ambientMode = AmbientMode.Flat;
                var color = new Color(0.1f, 0.2f, 0.3f);
                RenderSettings.ambientLight = color;
                RealtimeGI.UpdateEnvironment();
                int version = RealtimeGI.EnvironmentVersion;
                var wrong = Assert.Throws<ArgumentException>(() => DynamicGI.SetEnvironmentData(new float[100]));
                Assert.Equal("Array size is wrong. It must have 1536 elements. The resolution of each face is 8x8 texels.", wrong.Message);
                Assert.Equal("input", Assert.Throws<ArgumentNullException>(() => DynamicGI.SetEnvironmentData(null)).ParamName);
                Assert.Throws<ArgumentException>(() => DynamicGI.SetEnvironmentData(new float[8 * 8 * 6 * 3]));
                // Nothing changed.
                Assert.Equal(version, RealtimeGI.EnvironmentVersion);
                AssertFace(0, color);
            });
        }

        sealed class RenderObjectCounter : MonoBehaviour
        {
            internal static int Calls;
            void OnRenderObject() => Calls++;
        }

        [Fact]
        public void TheSkysCaptureSendsScriptsNothing()
        {
            // The engine's own draws of the sky (realtime GI's faces and the ambient probe's) are
            // not cameras of the game: no camera events, no OnRenderObject.
            var sky = new Material(Shader.Create("Skybox/Procedural", 1000));
            var owner = new GameObject("environment callbacks test");
            int events = 0;
            Camera.CameraCallback count = _ => events++;
            Camera.onPreCull += count;
            Camera.onPreRender += count;
            Camera.onPostRender += count;
            var active = RenderTexture.ActiveTarget;
            var saved = GfxStream.Current;
            try
            {
                owner.AddComponent<RenderObjectCounter>();
                // A control: a camera of the game does raise them.
                var camera = owner.AddComponent<Camera>();
                camera.enabled = false;
                var target = new RenderTexture(8, 8, 24);
                camera.targetTexture = target;
                RenderObjectCounter.Calls = 0;
                camera.Render();
                Assert.Equal(3, events);
                Assert.Equal(1, RenderObjectCounter.Calls);
                camera.targetTexture = null;
                UnityEngine.Object.DestroyImmediate(target);
                events = 0;
                RenderObjectCounter.Calls = 0;
                WithAmbient(() =>
                {
                    RenderSettings.skybox = sky;
                    RenderSettings.ambientMode = AmbientMode.Skybox;
                    // Both captures run: the faces are made and the probe is derived.
                    RealtimeGI.EnvironmentChanged();
                    int version = RealtimeGI.EnvironmentVersion;
                    RealtimeGI.UpdateEnvironment();
                    Assert.NotEqual(version, RealtimeGI.EnvironmentVersion);
                    RenderSettings.s_EnvironmentProbe = null;
                    DynamicGI.UpdateEnvironment();
                    Assert.True(RenderSettings.s_EnvironmentProbe.HasValue);
                });
                Assert.Equal(0, events);
                Assert.Equal(0, RenderObjectCounter.Calls);
            }
            finally
            {
                Camera.onPreCull -= count;
                Camera.onPreRender -= count;
                Camera.onPostRender -= count;
                UnityEngine.Object.DestroyImmediate(owner);
                UnityEngine.Object.DestroyImmediate(sky);
                RenderTexture.SetActiveQuietly(active);
                GfxStream.Restore(saved);
            }
        }

        sealed class CountingPipelineAsset : RenderPipelineAsset
        {
            protected override RenderPipeline CreatePipeline() => new CountingPipeline();
        }

        sealed class CountingPipeline : RenderPipeline
        {
            internal static int Renders;
            protected override void Render(ScriptableRenderContext context, Camera[] cameras) => Renders++;
            protected override void Render(ScriptableRenderContext context, List<Camera> cameras) => Renders++;
        }

        sealed class Warnings : ILogHandler
        {
            internal readonly List<string> Lines = new List<string>();
            public void LogException(Exception exception, UnityEngine.Object context) { }
            public void LogFormat(LogType logType, UnityEngine.Object context, string format, params object[] args)
            {
                if (logType == LogType.Warning) Lines.Add(string.Format(format, args));
            }
        }

        [Fact]
        public void ASkyboxUnderARenderPipelineIsDrawnByTheEngineNotThePipeline()
        {
            // The sky's faces are the engine's own draw under a render pipeline too (the
            // Editor's realtime GI gets the sky there: tests/projects/realtimegi `--pipeline
            // urp` pipeline-sky*): the pipeline renders nothing for it, scripts get no camera
            // events, and nothing warns. The faces themselves need the renderer: the probe
            // covers them.
            var sky = new Material(Shader.Create("Skybox/Procedural", 1000));
            var asset = ScriptableObject.CreateInstance<CountingPipelineAsset>();
            var pipeline = GraphicsSettings.defaultRenderPipeline;
            var log = Debug.unityLogger.logHandler;
            var warnings = new Warnings();
            var active = RenderTexture.ActiveTarget;
            var saved = GfxStream.Current;
            int begun = 0;
            Action<ScriptableRenderContext, Camera> begin = (_, _) => begun++;
            RenderPipelineManager.beginCameraRendering += begin;
            try
            {
                GraphicsSettings.defaultRenderPipeline = asset;
                Debug.unityLogger.logHandler = warnings;
                CountingPipeline.Renders = 0;
                WithAmbient(() =>
                {
                    RenderSettings.ambientMode = AmbientMode.Flat;
                    var color = new Color(0.3f, 0.2f, 0.1f);
                    RenderSettings.ambientLight = color;
                    RealtimeGI.UpdateEnvironment();
                    AssertFace(4, color);
                    RenderSettings.skybox = sky;
                    RenderSettings.ambientMode = AmbientMode.Skybox;
                    int version = RealtimeGI.EnvironmentVersion;
                    RealtimeGI.UpdateEnvironment();
                    Assert.NotEqual(version, RealtimeGI.EnvironmentVersion);
                    // The intensity is an input of the sky's faces under a pipeline as well.
                    version = RealtimeGI.EnvironmentVersion;
                    RenderSettings.ambientIntensity = 2f;
                    RealtimeGI.UpdateEnvironment();
                    Assert.NotEqual(version, RealtimeGI.EnvironmentVersion);
                    var data = Cube();
                    DynamicGI.SetEnvironmentData(data);
                    RealtimeGI.UpdateEnvironment();
                    AssertCube(data);
                });
                // (Without a renderer the readback of the faces says it has nothing to read.)
                Assert.DoesNotContain(warnings.Lines, line => line.Contains("render pipeline"));
                Assert.Equal(0, CountingPipeline.Renders);
                Assert.Equal(0, begun);
            }
            finally
            {
                RenderPipelineManager.beginCameraRendering -= begin;
                Debug.unityLogger.logHandler = log;
                GraphicsSettings.defaultRenderPipeline = pipeline;
                RenderTexture.SetActiveQuietly(active);
                GfxStream.Restore(saved);
                UnityEngine.Object.DestroyImmediate(asset);
                UnityEngine.Object.DestroyImmediate(sky);
            }
        }

        [Fact]
        public void TheSunsColorCountsWhereTheCaptureDrawsWithIt()
        {
            // The measured release draws the capture without the sun's color, so only its
            // direction makes the faces again; other releases draw with it.
            string release = ProjectInfo.UnityVersion;
            var sky = new Material(Shader.Create("Skybox/Procedural", 1000));
            var owner = new GameObject("environment sun test");
            var oldSun = RenderSettings.NamedSun;
            var active = RenderTexture.ActiveTarget;
            var saved = GfxStream.Current;
            try
            {
                var sun = owner.AddComponent<Light>();
                sun.type = LightType.Directional;
                RenderSettings.sun = sun;
                WithAmbient(() =>
                {
                    RenderSettings.skybox = sky;
                    RenderSettings.ambientMode = AmbientMode.Skybox;
                    foreach (var (version, counts) in new[] { ("6000.0.71f1", false), ("6000.1.0f1", true) })
                    {
                        ProjectInfo.UnityVersion = version;
                        sun.color = Color.white;
                        RealtimeGI.UpdateEnvironment();
                        int made = RealtimeGI.EnvironmentVersion;
                        sun.color = new Color(1f, 0.5f, 0.25f);
                        RealtimeGI.UpdateEnvironment();
                        Assert.Equal(counts, made != RealtimeGI.EnvironmentVersion);
                        // The direction counts on both.
                        made = RealtimeGI.EnvironmentVersion;
                        owner.transform.rotation = Quaternion.Euler(version == release ? 30f : 50f, 20f, 0f) * owner.transform.rotation;
                        RealtimeGI.UpdateEnvironment();
                        Assert.NotEqual(made, RealtimeGI.EnvironmentVersion);
                    }
                });
            }
            finally
            {
                ProjectInfo.UnityVersion = release;
                RenderSettings.sun = oldSun;
                UnityEngine.Object.DestroyImmediate(owner);
                UnityEngine.Object.DestroyImmediate(sky);
                RenderTexture.SetActiveQuietly(active);
                GfxStream.Restore(saved);
            }
        }

        [Fact]
        public void TheSkyboxProbeIsScaledByTheIntensityOfTheMoment()
        {
            // Measured (tests/projects/realtimegi, a linear project): after
            // DynamicGI.UpdateEnvironment at intensity 2, RenderSettings.ambientProbe at 0.5 and 1
            // without another call is the sky's probe times GammaToLinearSpace(intensity). A
            // gamma project scales the lighting data's probe the same way (measured); for the
            // sky's probe there that scale is inferred from it, not measured.
            var mode = RenderSettings.ambientMode;
            float intensity = RenderSettings.ambientIntensity;
            var probe = RenderSettings.s_EnvironmentProbe;
            var given = RenderSettings.s_CustomProbe;
            var skybox = RenderSettings.skybox;
            var colorSpace = QualitySettings.s_ColorSpace;
            var sky = new Material(Shader.Create("Skybox/Procedural", 1000));
            try
            {
                var sh = new SphericalHarmonicsL2();
                sh[0, 0] = 0.0979f; sh[1, 1] = 0.0366f; sh[2, 4] = -0.02f;
                RenderSettings.s_EnvironmentProbe = sh;
                RenderSettings.s_CustomProbe = null;
                // The intensity scales a skybox's light: the scene has a skybox material.
                RenderSettings.skybox = sky;
                RenderSettings.ambientMode = AmbientMode.Skybox;
                foreach (var space in new[] { ColorSpace.Linear, ColorSpace.Gamma })
                {
                    QualitySettings.s_ColorSpace = space;
                    foreach (var (value, scale) in new[] { (0.5f, 0.21404114f), (1f, 1f), (2f, 4.5947934f) })
                    {
                        RenderSettings.ambientIntensity = value;
                        float expected = scale;
                        var read = RenderSettings.ambientProbe;
                        Assert.Equal(0.0979f * expected, read[0, 0], 6);
                        Assert.Equal(0.0366f * expected, read[1, 1], 6);
                        Assert.Equal(-0.02f * expected, read[2, 4], 6);
                    }
                }
            }
            finally
            {
                QualitySettings.s_ColorSpace = colorSpace;
                RenderSettings.s_EnvironmentProbe = probe;
                RenderSettings.s_CustomProbe = given;
                RenderSettings.skybox = skybox;
                RenderSettings.ambientIntensity = intensity;
                RenderSettings.ambientMode = mode;
                UnityEngine.Object.DestroyImmediate(sky);
            }
        }

        [Fact]
        public void AProbeGivenStandsWhenAnotherScenesLightingDataIsRead()
        {
            // A scene loaded beside the active one reads its lighting data without its
            // RenderSettings taking effect: the probe a script gave is still the stored one.
            var reflection = RenderSettings.s_BakedReflection;
            WithAmbient(() =>
            {
                try
                {
                    RenderSettings.ambientMode = AmbientMode.Custom;
                    var given = new SphericalHarmonicsL2();
                    given[0, 0] = 0.25f; given[1, 3] = -0.5f;
                    RenderSettings.ambientProbe = given;
                    RenderSettings.ReadLightingData(default, null, firstScene: false);
                    AssertProbe(given, 1f, "after another scene's lighting data");
                }
                finally
                {
                    RenderSettings.s_BakedReflection = reflection;
                }
            });
        }

        static void AssertProbe(SphericalHarmonicsL2 expected, float scale, string what)
        {
            var read = RenderSettings.ambientProbe;
            for (int c = 0; c < 3; c++)
                for (int k = 0; k < 9; k++)
                    Assert.True(Mathf.Abs(expected[c, k] * scale - read[c, k]) < 2e-6f * Mathf.Max(1f, scale), $"{what}: [{c},{k}] {read[c, k]} != {expected[c, k] * scale}");
        }

        static SphericalHarmonicsL2 Flat(Color gamma)
        {
            var sh = new SphericalHarmonicsL2();
            sh.AddAmbientLight(gamma.linear);
            return sh;
        }

        [Fact]
        public void TheAmbientProbeFollowsTheModeAndOneStoredProbe()
        {
            // The Unity 6000.0.71f1 Editor's answers, tests/projects/realtimegi end-* (a linear
            // project; a scene whose lighting data was made without a sky: its probe is zero).
            var colorSpace = QualitySettings.s_ColorSpace;
            var sky = new Material(Shader.Create("Skybox/Procedural", 1000));
            WithAmbient(() =>
            {
                try
                {
                    QualitySettings.s_ColorSpace = ColorSpace.Linear;
                    var color = new Color(0.1f, 0.12f, 0.2f);
                    RenderSettings.s_BakedProbe = new SphericalHarmonicsL2();
                    RenderSettings.s_EnvironmentProbe = null;
                    RenderSettings.s_CustomProbe = null;
                    RenderSettings.ambientLight = color;
                    RenderSettings.ambientIntensity = 1f;
                    // The custom mode: the stored probe, here the lighting data's.
                    RenderSettings.ambientMode = AmbientMode.Custom;
                    AssertProbe(new SphericalHarmonicsL2(), 1f, "custom, as loaded");
                    var given = new SphericalHarmonicsL2();
                    given.AddAmbientLight(new Color(0.3f, 0.2f, 0.1f));
                    given.AddDirectionalLight(Vector3.up, new Color(0.1f, 0.4f, 0.2f), 1f);
                    RenderSettings.ambientProbe = given;
                    AssertProbe(given, 1f, "custom, given");
                    Assert.Equal(0.347058833f, RenderSettings.ambientProbe[0, 0], 6);
                    // The intensity does not scale it, and it stands through another mode.
                    RenderSettings.ambientIntensity = 2f;
                    AssertProbe(given, 1f, "custom, intensity 2");
                    RenderSettings.ambientMode = AmbientMode.Flat;
                    AssertProbe(Flat(color), 1f, "flat");
                    Assert.Equal(0.0100228256f, RenderSettings.ambientProbe[0, 0], 7);
                    RenderSettings.ambientMode = AmbientMode.Custom;
                    AssertProbe(given, 1f, "custom again");
                    // The skybox mode without a skybox material: the ambient color, unscaled;
                    // a skybox assigned alone does not make the probe again.
                    RenderSettings.ambientMode = AmbientMode.Skybox;
                    AssertProbe(Flat(color), 1f, "skybox mode without a skybox");
                    RenderSettings.skybox = sky;
                    AssertProbe(Flat(color), 1f, "a skybox assigned alone");
                    // With the material, the stored probe times the intensity as a gamma value.
                    RenderSettings.ambientIntensity = 1.5f;
                    AssertProbe(given, Mathf.Pow(1.5f, 2.2f), "skybox, intensity 1.5");
                    Assert.Equal(0.8468f, RenderSettings.ambientProbe[0, 0], 3);
                    var other = new SphericalHarmonicsL2();
                    other.AddAmbientLight(new Color(0.05f, 0.1f, 0.4f));
                    other.AddDirectionalLight(Vector3.right, new Color(0.5f, 0.1f, 0.1f), 1f);
                    RenderSettings.ambientProbe = other;
                    AssertProbe(other, Mathf.Pow(1.5f, 2.2f), "skybox, another probe given");
                    RenderSettings.ambientIntensity = 0.5f;
                    AssertProbe(other, Mathf.GammaToLinearSpace(0.5f), "skybox, intensity 0.5");
                    Assert.Equal(0.0611f, RenderSettings.ambientProbe[0, 0], 3);
                    // The flat mode gives its color whatever probe is given, and keeps the probe.
                    RenderSettings.ambientMode = AmbientMode.Flat;
                    RenderSettings.ambientProbe = given;
                    AssertProbe(Flat(color), 1f, "flat, a probe given");
                    var next = new Color(0.4f, 0.3f, 0.6f);
                    RenderSettings.ambientLight = next;
                    AssertProbe(Flat(next), 1f, "flat, another color");
                    RenderSettings.skybox = null;
                    RenderSettings.ambientMode = AmbientMode.Skybox;
                    AssertProbe(Flat(next), 1f, "skybox mode without a skybox, intensity 0.5");
                    RenderSettings.ambientMode = AmbientMode.Custom;
                    AssertProbe(given, 1f, "custom, the probe given in the flat mode");

                    // The sky's probe DynamicGI.UpdateEnvironment derives is the stored one from
                    // then on (room-ambient-custom: the custom mode gives it at intensity 3), and
                    // a skybox removed after the mode was set leaves the probe as it was made
                    // (room-sky-none).
                    var derived = new SphericalHarmonicsL2();
                    derived[0, 0] = 0.0979f; derived[1, 1] = 0.0366f; derived[2, 4] = -0.02f;
                    RenderSettings.SetEnvironmentProbe(derived);
                    RenderSettings.ambientIntensity = 3f;
                    AssertProbe(derived, 1f, "custom, the sky's probe");
                    RenderSettings.skybox = sky;
                    RenderSettings.ambientMode = AmbientMode.Skybox;
                    RenderSettings.skybox = null;
                    AssertProbe(derived, Mathf.Pow(3f, 2.2f), "skybox removed after the mode was set");
                    // The next change of an ambient input finds no skybox.
                    RenderSettings.ambientIntensity = 2f;
                    AssertProbe(Flat(next), 1f, "then an ambient input changed");

                    // A gradient does not read the stored probe either, nor one given in its
                    // mode, which the custom mode then returns (end-gradient*).
                    RenderSettings.ambientMode = AmbientMode.Trilight;
                    var gradient = RenderSettings.ambientProbe;
                    Assert.NotEqual(0f, gradient[0, 1]);
                    RenderSettings.ambientProbe = other;
                    AssertProbe(gradient, 1f, "gradient, a probe given");
                    RenderSettings.ambientMode = AmbientMode.Custom;
                    AssertProbe(other, 1f, "custom, the probe given in the gradient mode");

                    // A scene without lighting data has no stored probe: zero in the custom mode
                    // and in the skybox mode with a skybox material (nodata*-ambient, -custom).
                    RenderSettings.s_BakedProbe = null;
                    RenderSettings.s_EnvironmentProbe = null;
                    RenderSettings.s_CustomProbe = null;
                    AssertProbe(new SphericalHarmonicsL2(), 1f, "custom, no lighting data");
                    RenderSettings.skybox = sky;
                    RenderSettings.ambientMode = AmbientMode.Skybox;
                    AssertProbe(new SphericalHarmonicsL2(), 1f, "skybox, no lighting data");
                }
                finally
                {
                    QualitySettings.s_ColorSpace = colorSpace;
                    UnityEngine.Object.DestroyImmediate(sky);
                }
            });
        }

        [Fact]
        public void UpdateEnvironmentDefersWhenSkyReadbackUnavailableThenFlushes()
        {
            var sky = new Material(Shader.Create("Skybox/Procedural", 1000));
            var saved = GfxStream.Current;
            var active = RenderTexture.ActiveTarget;
            try
            {
                WithAmbient(() =>
                {
                    RenderSettings.skybox = sky;
                    RenderSettings.ambientMode = AmbientMode.Skybox;
                    RenderSettings.s_EnvironmentProbe = null;
                    DynamicGI.s_PendingEnvironmentUpdate = false;
                    DynamicGI.s_SkyReadableForTests = () => false;

                    DynamicGI.UpdateEnvironment();
                    Assert.True(DynamicGI.s_PendingEnvironmentUpdate);
                    Assert.False(RenderSettings.s_EnvironmentProbe.HasValue);

                    // Flushing while still unreadable keeps the update pending.
                    DynamicGI.FlushPendingEnvironmentUpdate();
                    Assert.True(DynamicGI.s_PendingEnvironmentUpdate);
                    Assert.False(RenderSettings.s_EnvironmentProbe.HasValue);

                    // Once readable, flushing computes the probe and clears the pending flag.
                    DynamicGI.s_SkyReadableForTests = () => true;
                    DynamicGI.FlushPendingEnvironmentUpdate();
                    Assert.False(DynamicGI.s_PendingEnvironmentUpdate);
                    Assert.True(RenderSettings.s_EnvironmentProbe.HasValue);

                    // Control: a custom ambientProbe assigned after a deferred UpdateEnvironment
                    // cancels the pending update so the later assignment is not overwritten.
                    RenderSettings.s_EnvironmentProbe = null;
                    DynamicGI.s_SkyReadableForTests = () => false;
                    DynamicGI.UpdateEnvironment();
                    Assert.True(DynamicGI.s_PendingEnvironmentUpdate);

                    var custom = new SphericalHarmonicsL2();
                    custom[0, 0] = 0.42f;
                    custom[1, 0] = 0.24f;
                    custom[2, 0] = 0.12f;
                    RenderSettings.ambientProbe = custom;
                    Assert.False(DynamicGI.s_PendingEnvironmentUpdate);

                    DynamicGI.s_SkyReadableForTests = () => true;
                    DynamicGI.FlushPendingEnvironmentUpdate();
                    Assert.True(RenderSettings.s_CustomProbe.HasValue);
                    Assert.Equal(0.42f, RenderSettings.s_CustomProbe.Value[0, 0], 4);
                    Assert.False(RenderSettings.s_EnvironmentProbe.HasValue);
                });
            }
            finally
            {
                DynamicGI.s_SkyReadableForTests = null;
                DynamicGI.s_PendingEnvironmentUpdate = false;
                UnityEngine.Object.DestroyImmediate(sky);
                RenderTexture.SetActiveQuietly(active);
                GfxStream.Restore(saved);
            }
        }

        [Fact]
        public void EnvironmentCaptureDoesNotTriggerSceneStaticBatching()
        {
            var sky = new Material(Shader.Create("Skybox/Procedural", 1000));
            var mat = new Material(Shader.Create("Standard", 1001));
            var mesh = new Mesh();
            mesh.vertices = new[] { Vector3.zero, Vector3.right, Vector3.up };
            mesh.triangles = new[] { 0, 1, 2 };
            var go1 = new GameObject("static-a") { isStatic = true };
            var go2 = new GameObject("static-b") { isStatic = true };
            var camGo = new GameObject("game-cam");
            var saved = GfxStream.Current;
            var active = RenderTexture.ActiveTarget;
            try
            {
                go1.AddComponent<MeshFilter>().sharedMesh = mesh;
                var mr1 = go1.AddComponent<MeshRenderer>();
                mr1.sharedMaterial = mat;
                go2.AddComponent<MeshFilter>().sharedMesh = mesh;
                var mr2 = go2.AddComponent<MeshRenderer>();
                mr2.sharedMaterial = mat;

                WithAmbient(() =>
                {
                    RenderSettings.skybox = sky;
                    RenderSettings.ambientMode = AmbientMode.Skybox;
                    DynamicGI.UpdateEnvironment();
                });

                // Skybox environment capture (cullingMask == 0, m_EnvironmentCapture) must not
                // combine static meshes prematurely (scripts in Awake may still assign lightmap STs).
                Assert.False(mr1.isPartOfStaticBatch);
                Assert.False(mr2.isPartOfStaticBatch);

                // Control: a regular game camera does trigger automatic scene static batching.
                var cam = camGo.AddComponent<Camera>();
                cam.enabled = false;
                var rt = new RenderTexture(8, 8, 24);
                try
                {
                    cam.targetTexture = rt;
                    cam.Render();
                    Assert.True(mr1.isPartOfStaticBatch);
                    Assert.True(mr2.isPartOfStaticBatch);
                }
                finally
                {
                    cam.targetTexture = null;
                    UnityEngine.Object.DestroyImmediate(rt);
                }
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(camGo);
                UnityEngine.Object.DestroyImmediate(go1);
                UnityEngine.Object.DestroyImmediate(go2);
                UnityEngine.Object.DestroyImmediate(mesh);
                UnityEngine.Object.DestroyImmediate(mat);
                UnityEngine.Object.DestroyImmediate(sky);
                RenderTexture.SetActiveQuietly(active);
                GfxStream.Restore(saved);
            }
        }
    }
}
