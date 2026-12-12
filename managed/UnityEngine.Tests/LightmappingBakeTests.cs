using System;
using System.Collections.Generic;
using Unbound.Runtime;
using UnityEditor;
using Xunit;

namespace UnityEngine.Tests
{
    /// <summary>Editor code that bakes from the domain load callbacks (only while a test asks).</summary>
    static class BakeFromDomainLoad
    {
        internal static bool Active;
        internal static readonly List<string> Results = new List<string>();

        static void Bake(string from)
        {
            if (!Active) return;
            var events = "";
            Action started = () => events += "S", completed = () => events += "C";
            Lightmapping.bakeStarted += started;
            Lightmapping.bakeCompleted += completed;
            try { Results.Add(from + ":" + Lightmapping.Bake() + ":" + events); }
            finally
            {
                Lightmapping.bakeStarted -= started;
                Lightmapping.bakeCompleted -= completed;
            }
        }

        [InitializeOnLoadMethod]
        static void OnLoad() => Bake("load");

        [UnityEditor.Callbacks.DidReloadScripts]
        static void OnReload() => Bake("reload");

        internal static void OnPlayModeState(PlayModeStateChange change)
        {
            if (change == PlayModeStateChange.ExitingEditMode) Bake("exiting");
        }
    }

    /// <summary>Lightmapping.Bake and BakeAsync from scripts in each phase of the Editor (Scripting
    /// API 6000.0; measured in the Unity 6000.0.71f1 Editor, tests/projects/realtimegi
    /// `script_bake.py`): refused with a warning in Play mode, a bake with its events as Play mode
    /// is entered and in Edit mode.</summary>
    public class LightmappingBakeTests
    {
        const string PlayMode = "Computing lightmaps is not available in play mode.";

        sealed class Logs : ILogHandler
        {
            internal readonly List<(LogType Type, string Message)> Messages = new List<(LogType, string)>();
            public void LogException(Exception exception, Object context) => Messages.Add((LogType.Exception, exception.Message));
            public void LogFormat(LogType logType, Object context, string format, params object[] args) =>
                Messages.Add((logType, args.Length == 0 ? format : string.Format(format, args)));
        }

        enum Phase { Edit, Entering, Play }

        static readonly System.Reflection.PropertyInfo s_PlayModeDomainLoading =
            typeof(EditorInitialization).GetProperty(nameof(EditorInitialization.PlayModeDomainLoading),
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);

        /// <summary>Runs <paramref name="body"/> in <paramref name="phase"/> with the log captured
        /// and the bake events listed ("S" started, "C" completed).</summary>
        static (Logs Logs, string Events) Run(Phase phase, Action body)
        {
            var logs = new Logs();
            var events = "";
            Action started = () => events += "S", completed = () => events += "C";
            var handler = Debug.unityLogger.logHandler;
            bool wasPlaying = EditorSession.IsPlaying;
            Lightmapping.bakeStarted += started;
            Lightmapping.bakeCompleted += completed;
            try
            {
                if (phase == Phase.Entering) s_PlayModeDomainLoading.SetValue(null, true);
                if (phase == Phase.Entering) EditorSession.BeginEnteringPlayMode();
                else EditorSession.IsPlaying = phase == Phase.Play;
                Debug.unityLogger.logHandler = logs;
                body();
            }
            finally
            {
                Debug.unityLogger.logHandler = handler;
                if (phase == Phase.Entering) EditorSession.EndEnteringPlayMode();
                if (phase == Phase.Entering) s_PlayModeDomainLoading.SetValue(null, false);
                EditorSession.IsPlaying = wasPlaying;
                Lightmapping.bakeStarted -= started;
                Lightmapping.bakeCompleted -= completed;
            }
            return (logs, events);
        }

        [Fact]
        public void InPlayModeNeitherBakeStartsAndBothWarn()
        {
            bool bake = true, bakeAsync = true;
            var (logs, events) = Run(Phase.Play, () =>
            {
                bake = Lightmapping.Bake();
                bakeAsync = Lightmapping.BakeAsync();
            });
            Assert.False(bake);
            Assert.False(bakeAsync);
            Assert.Equal("", events);
            Assert.Equal(new[] { (LogType.Warning, PlayMode), (LogType.Warning, PlayMode) }, logs.Messages);
        }

        [Fact]
        public void AsPlayModeIsEnteredBakeSendsItsEventsAndAnswersTrue()
        {
            bool result = false;
            var (logs, events) = Run(Phase.Entering, () => result = Lightmapping.Bake());
            Assert.True(result);
            Assert.Equal("SC", events);
            Assert.DoesNotContain(logs.Messages, m => m.Message == PlayMode);
            // Control: the same call once Play mode has started is refused.
            Assert.Equal("", Run(Phase.Play, () => Assert.False(Lightmapping.Bake())).Events);
        }

        /// <summary>The bake events with Lightmapping.isRunning at each: "S" bakeStarted, "U"
        /// lightingDataUpdated, "C" bakeCompleted.</summary>
        static List<string> BakeEvents(Action body)
        {
            var events = new List<string>();
            Action started = () => events.Add("S:" + Lightmapping.isRunning),
                updated = () => events.Add("U:" + Lightmapping.isRunning),
                completed = () => events.Add("C:" + Lightmapping.isRunning);
            Lightmapping.bakeStarted += started;
            Lightmapping.lightingDataUpdated += updated;
            Lightmapping.bakeCompleted += completed;
            try { body(); }
            finally
            {
                Lightmapping.bakeStarted -= started;
                Lightmapping.lightingDataUpdated -= updated;
                Lightmapping.bakeCompleted -= completed;
            }
            return events;
        }

        [Fact]
        public void InEditModeBakeRunsWithItsEventsAndAnswersTrue()
        {
            // Measured (script_bake.py --edit): bakeStarted with isRunning still false,
            // lightingDataUpdated while it runs, bakeCompleted with isRunning false again; twice.
            for (int call = 0; call < 2; call++)
            {
                bool result = false;
                List<string> events = null;
                var (logs, started) = Run(Phase.Edit, () => events = BakeEvents(() => result = Lightmapping.Bake()));
                Assert.True(result);
                Assert.Equal("SC", started);
                Assert.Equal(new[] { "S:False", "U:True", "C:False" }, events);
                Assert.False(Lightmapping.isRunning);
                Assert.DoesNotContain(logs.Messages, m => m.Message == PlayMode);
            }
        }

        [Fact]
        public void AnEditModeBakeBakesTheOpenScenesAndKeepsTheBakeForTheSession()
        {
            var scene = UnityEngine.SceneManagement.SceneManager.CreateScene("EditBaked");
            var data = scene.Data;
            data.Path = "Assets/EditBaked.unity";
            var settings = new LightingSettings { bakedGI = true, realtimeGI = true };
            data.LightingSettings = settings;
            var file = new LoadedFile { Path = data.Path };
            var made = new GameObject("Made");
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(made, scene);
            var renderer = made.AddComponent<MeshRenderer>();
            file.Objects[1] = renderer;
            RealtimeGI.SceneLoaded(data.Handle.Value, default, file, settings, true);
            // A renderer a script adds after the load is not baked: named.
            var added = new GameObject("Added") { m_StaticEditorFlags = 1 };
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(added, scene);
            added.AddComponent<MeshRenderer>();
            // One the bake would not take (not contributing to global illumination): not named.
            var preview = new GameObject("Preview");
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(preview, scene);
            preview.AddComponent<MeshRenderer>();
            RealtimeGI.s_Warned.Clear();
            try
            {
                Assert.False(RealtimeGI.ScriptBakedThisSession(data.Path));
                Assert.False(data.IsDirty);
                var environment = RenderSettings.BakedEnvironment(file);
                bool result = false;
                var (logs, events) = Run(Phase.Edit, () => result = Lightmapping.Bake());
                Assert.True(result);
                Assert.Equal("SC", events);
                // The scene is dirty and keeps the bake (its lighting data asset, which the Editor
                // writes and names, is not written: lightingDataAsset stays null, said once).
                Assert.True(data.IsDirty);
                Assert.True(RealtimeGI.ScriptBakedThisSession(data.Path));
                Assert.True(data.BakedOnOpen);
                Assert.Contains(logs.Messages, m => m.Type == LogType.Warning && m.Message.Contains("LightingData.asset"));
                // (Its lightmaps are not made: the renderer added after the load says so, below,
                // with that no lightmaps of the scene are written; no second note.)
                Assert.DoesNotContain(logs.Messages, m => m.Message.Contains("would make baked lightmaps"));
                Assert.Contains(logs.Messages, m => m.Type == LogType.Warning && m.Message.Contains("'Added'"));
                Assert.DoesNotContain(logs.Messages, m => m.Message.Contains("'Preview'"));
                Assert.DoesNotContain(logs.Messages, m => m.Message.Contains("'Made'"));
                // Where the bake makes no environment lighting (here: without the native side)
                // the scene keeps the one it had, also when it loads again.
                Assert.True(RealtimeGI.BakedEnvironmentKept(data.Path, environment.Probe, environment.Reflection));
                // Said once: a second bake says nothing again.
                var again = Run(Phase.Edit, () => Assert.True(Lightmapping.Bake()));
                Assert.DoesNotContain(again.Logs.Messages, m => m.Message.Contains("LightingData.asset") || m.Message.Contains("Q677"));
                // Without the added renderer the bake still makes no lightmaps here (without the
                // native side): now that is said, once.
                Object.DestroyImmediate(added);
                var plain = Run(Phase.Edit, () => Assert.True(Lightmapping.Bake()));
                Assert.Single(plain.Logs.Messages, m => m.Type == LogType.Warning && m.Message.Contains("would make baked lightmaps"));
            }
            finally
            {
                RealtimeGI.s_Warned.Clear();
                RealtimeGI.ForgetEnvironment(data.Path);
                RealtimeGI.SceneUnloaded(data.Handle.Value);
                // Closed now: a queued unload would leave the scene open for the next tests.
                UnityEngine.SceneManagement.SceneManagerInternal.Close(data, remove: true);
            }
        }

        [Fact]
        public void TheLightingDataIsWrittenForACompleteEnvironmentBakeOfAProjectScene()
        {
            var environment = new LightingSettings { bakedGI = false, realtimeGI = false };
            // (The project's own assets: Assets/ here.)
            System.Func<string, bool> own = path => path.StartsWith("Assets/", System.StringComparison.Ordinal);
            string Unwritten(LightingSettings settings, string folder, bool made, bool lightmaps = false, string probes = null, bool realtimeMade = true) =>
                RealtimeGI.Unwritten(settings, folder, made, lightmaps, probes, own, realtimeMade);
            try
            {
                using (TestRelease.Pin(TestRelease.Measured))
                {
                    // Control: an environment bake that made all of it, of a scene in Assets/.
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", made: true));
                    // No Lighting Settings: not written.
                    Assert.Contains("without Lighting Settings", Unwritten(null, "Assets/Scenes/Lit", true));
                    // Realtime-only GI: written when realtime GI was made, refused when it failed or probes failed.
                    environment.realtimeGI = true;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, realtimeMade: true));
                    Assert.Contains("realtime global illumination", Unwritten(environment, "Assets/Scenes/Lit", true, realtimeMade: false));
                    Assert.Equal("why", Unwritten(environment, "Assets/Scenes/Lit", true, probes: "why", realtimeMade: true));
                    // Combined baked + realtime GI: not measured yet, refused regardless of
                    // realtimeEnvironmentLighting (tests/projects/bakedbuffers SkyRealtime, SkyRealtimeBaked).
                    environment.bakedGI = true;
                    environment.realtimeEnvironmentLighting = true;
                    Assert.Contains("combined baked and realtime", Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true, realtimeMade: true));
                    environment.realtimeEnvironmentLighting = false;
                    Assert.Contains("combined baked and realtime", Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true, realtimeMade: true));
                    Assert.Contains("combined baked and realtime", Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: false, probes: "why", realtimeMade: true));
                    environment.realtimeGI = false;
                    environment.bakedGI = false;
                    // Baked GI (non-directional, without the Shadowmask Lighting Mode): written with
                    // its lightmaps, not without them or with light probes.
                    environment.bakedGI = true;
                    environment.directionalityMode = LightmapsMode.NonDirectional;
                    environment.mixedBakeMode = MixedLightingMode.IndirectOnly;
                    environment.lightmapCompression = LightmapCompression.None;
                    environment.filteringMode = LightingSettings.FilterMode.None;
                    environment.ao = false;
                    environment.indirectScale = 1f;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    Assert.Contains("lightmaps", Unwritten(environment, "Assets/Scenes/Lit", true));
                    // The scene's own reason comes first (no lightmaps were asked for it).
                    Assert.Contains("untitled", Unwritten(environment, null, true));
                    // Light probes the bake could not write as measured: why.
                    Assert.Equal("why", Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true, probes: "why"));
                    // Directional lightmaps and the Shadowmask Lighting Mode (with or without a
                    // light on a shadowmask channel: tests/projects/bakedbuffers ShadowmaskNone)
                    // are written too.
                    environment.directionalityMode = LightmapsMode.CombinedDirectional;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    // (tests/projects/bakedbuffers DirectionalShadowmask, DirectionalSubtractive.)
                    environment.mixedBakeMode = MixedLightingMode.Shadowmask;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.mixedBakeMode = MixedLightingMode.Subtractive;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.directionalityMode = LightmapsMode.NonDirectional;
                    environment.mixedBakeMode = MixedLightingMode.Shadowmask;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.mixedBakeMode = MixedLightingMode.IndirectOnly;
                    // Filtering, ambient occlusion and another Indirect Intensity: not made or not
                    // measured (each control by itself).
                    string Json(object value) => System.Text.Json.JsonSerializer.Serialize(value);
                    // The Auto filtering: both parts denoised by Open Image Denoise and filtered by a
                    // Gaussian filter of radius 1, whatever the Advanced settings say
                    // (tests/projects/bakedbuffers DenoiseAuto, DenoiseAutoOver).
                    environment.filteringMode = LightingSettings.FilterMode.Auto;
                    environment.denoiserTypeDirect = environment.denoiserTypeIndirect = LightingSettings.DenoiserType.Optix;
                    environment.filterTypeDirect = environment.filterTypeIndirect = LightingSettings.FilterType.ATrous;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    const string auto = "{\"denoise\":true,\"filter\":{\"gaussian\":1}}";
                    Assert.Equal($"{{\"direct\":{auto},\"indirect\":{auto}}}", Json(RealtimeGI.Filtering(environment)));
                    // The Advanced filtering with the OptiX denoiser, which the Editor runs only on
                    // Windows: not made.
                    environment.filteringMode = LightingSettings.FilterMode.Advanced;
                    Assert.Contains("OptiX", Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    Assert.Null(RealtimeGI.Filtering(environment));
                    // The Advanced filtering with Gaussian or A-Trous filters and no denoiser is made
                    // (tests/projects/bakedbuffers Filter*): the radii go to the bake.
                    environment.filteringMode = LightingSettings.FilterMode.Advanced;
                    environment.denoiserTypeDirect = environment.denoiserTypeIndirect = LightingSettings.DenoiserType.None;
                    environment.denoiserTypeAO = LightingSettings.DenoiserType.OpenImage;
                    environment.filterTypeDirect = LightingSettings.FilterType.Gaussian;
                    environment.filterTypeIndirect = LightingSettings.FilterType.None;
                    environment.filterTypeAO = LightingSettings.FilterType.ATrous;
                    environment.filteringGaussianRadiusDirect = 2.5f;
                    environment.filteringGaussianRadiusIndirect = 5f;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    Assert.Equal("{\"direct\":{\"denoise\":false,\"filter\":{\"gaussian\":2.5}},\"indirect\":{\"denoise\":false,\"filter\":null}}", Json(RealtimeGI.Filtering(environment)));
                    // Open Image Denoise as a part's denoiser is made too (DenoiseOidn).
                    environment.denoiserTypeIndirect = LightingSettings.DenoiserType.OpenImage;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    Assert.Equal("{\"direct\":{\"denoise\":false,\"filter\":{\"gaussian\":2.5}},\"indirect\":{\"denoise\":true,\"filter\":null}}", Json(RealtimeGI.Filtering(environment)));
                    environment.denoiserTypeDirect = LightingSettings.DenoiserType.Optix;
                    Assert.Contains("OptiX", Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.denoiserTypeDirect = (LightingSettings.DenoiserType)3;
                    Assert.Contains("Radeon Pro", Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.denoiserTypeDirect = environment.denoiserTypeIndirect = LightingSettings.DenoiserType.None;
                    // The A-Trous filter is made too (tests/projects/bakedbuffers FilterAtrous).
                    environment.filterTypeIndirect = LightingSettings.FilterType.ATrous;
                    environment.filteringAtrousPositionSigmaIndirect = 1.5f;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    Assert.Equal("{\"direct\":{\"denoise\":false,\"filter\":{\"gaussian\":2.5}},\"indirect\":{\"denoise\":false,\"filter\":{\"aTrous\":1.5}}}", Json(RealtimeGI.Filtering(environment)));
                    environment.filterTypeIndirect = LightingSettings.FilterType.Gaussian;
                    // Filtered in the Shadowmask and Subtractive modes and with directional lightmaps
                    // (tests/projects/bakedbuffers FilterShadowmask*, FilterSubtractive*,
                    // FilterDirectional*).
                    environment.mixedBakeMode = MixedLightingMode.Shadowmask;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.mixedBakeMode = MixedLightingMode.Subtractive;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.mixedBakeMode = MixedLightingMode.IndirectOnly;
                    environment.directionalityMode = LightmapsMode.CombinedDirectional;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    Assert.NotNull(RealtimeGI.Filtering(environment));
                    environment.directionalityMode = LightmapsMode.NonDirectional;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.filteringMode = LightingSettings.FilterMode.None;
                    Assert.Null(RealtimeGI.Filtering(environment));
                    // Ambient occlusion (including Extract Ambient Occlusion) is made across all Lighting Modes
                    // and Advanced targets (Gaussian, A-Trous, Open Image Denoise; tests/projects/bakedbuffers Ao*):
                    // OptiX / Radeon Pro on the AO target still decline when AO is enabled.
                    environment.ao = true;
                    environment.aoExponentIndirect = 2.5f;
                    environment.aoExponentDirect = 0.7f;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    Assert.Equal("{\"indirectExponent\":2.5,\"directExponent\":0.7,\"extract\":false,\"filtering\":null}", Json(RealtimeGI.AmbientOcclusion(environment)));
                    environment.filteringMode = LightingSettings.FilterMode.Auto;
                    Assert.Equal("{\"indirectExponent\":2.5,\"directExponent\":0.7,\"extract\":false,\"filtering\":{\"denoise\":true,\"filter\":{\"gaussian\":1}}}", Json(RealtimeGI.AmbientOcclusion(environment)));
                    environment.filteringMode = LightingSettings.FilterMode.Advanced;
                    environment.denoiserTypeDirect = environment.denoiserTypeIndirect = LightingSettings.DenoiserType.None;
                    environment.denoiserTypeAO = LightingSettings.DenoiserType.None;
                    environment.filterTypeAO = LightingSettings.FilterType.Gaussian;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.filterTypeAO = LightingSettings.FilterType.ATrous;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.filterTypeAO = LightingSettings.FilterType.Gaussian;
                    environment.denoiserTypeAO = LightingSettings.DenoiserType.OpenImage;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.denoiserTypeAO = LightingSettings.DenoiserType.Optix;
                    Assert.Contains("OptiX", Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.denoiserTypeAO = (LightingSettings.DenoiserType)3;
                    Assert.Contains("Radeon Pro", Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.denoiserTypeAO = LightingSettings.DenoiserType.None;
                    environment.filteringMode = LightingSettings.FilterMode.None;
                    environment.mixedBakeMode = MixedLightingMode.Shadowmask;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.mixedBakeMode = MixedLightingMode.Subtractive;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.mixedBakeMode = MixedLightingMode.IndirectOnly;
                    environment.extractAO = true;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    Assert.Equal("{\"indirectExponent\":2.5,\"directExponent\":0.7,\"extract\":true,\"filtering\":null}", Json(RealtimeGI.AmbientOcclusion(environment)));
                    // Extracting AO denoises with Open Image Denoise even when both exponents are 0.
                    environment.filteringMode = LightingSettings.FilterMode.Advanced;
                    environment.denoiserTypeDirect = environment.denoiserTypeIndirect = LightingSettings.DenoiserType.None;
                    environment.denoiserTypeAO = LightingSettings.DenoiserType.OpenImage;
                    environment.aoExponentIndirect = 0f;
                    environment.aoExponentDirect = 0f;
                    var prevUnavailable = RealtimeGI.DenoiserUnavailable;
                    try
                    {
                        RealtimeGI.DenoiserUnavailable = () => "missing-oidn";
                        Assert.Contains("missing-oidn", Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    }
                    finally { RealtimeGI.DenoiserUnavailable = prevUnavailable; }
                    environment.filteringMode = LightingSettings.FilterMode.None;
                    environment.denoiserTypeAO = LightingSettings.DenoiserType.None;
                    environment.aoExponentIndirect = 1f;
                    Assert.False(RealtimeGI.Stale(0, RealtimeGI.AoImageSuffix, 1, 0, 0, 1));
                    Assert.True(RealtimeGI.Stale(0, RealtimeGI.AoImageSuffix, 1, 0, 0, 0));
                    environment.ao = false;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.extractAO = false;
                    Assert.Null(RealtimeGI.AmbientOcclusion(environment));
                    environment.indirectScale = 2f;
                    // Indirect Intensity other than 1 is made across directional lightmaps, all
                    // Lighting Modes, and Advanced A-Trous indirect filtering
                    // (tests/projects/bakedbuffers Intensity*).
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.directionalityMode = LightmapsMode.CombinedDirectional;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.directionalityMode = LightmapsMode.NonDirectional;
                    environment.mixedBakeMode = MixedLightingMode.Shadowmask;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.mixedBakeMode = MixedLightingMode.Subtractive;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.mixedBakeMode = MixedLightingMode.IndirectOnly;
                    environment.filteringMode = LightingSettings.FilterMode.Advanced;
                    environment.denoiserTypeDirect = environment.denoiserTypeIndirect = LightingSettings.DenoiserType.None;
                    environment.filterTypeIndirect = LightingSettings.FilterType.Gaussian;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.filterTypeIndirect = LightingSettings.FilterType.ATrous;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.filteringMode = LightingSettings.FilterMode.None;
                    environment.indirectScale = 1f;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    // Compressed lightmaps are written (tests/projects/bakedbuffers Compress*), their
                    // images imported with the texture compression of the lightmap compression.
                    environment.lightmapCompression = LightmapCompression.NormalQuality;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    Assert.Equal(UnityEditor.TextureImporterCompression.CompressedLQ, UnityEditor.Lightmapping.TextureCompressionOf(LightmapCompression.LowQuality));
                    Assert.Equal(UnityEditor.TextureImporterCompression.Compressed, UnityEditor.Lightmapping.TextureCompressionOf(LightmapCompression.NormalQuality));
                    Assert.Equal(UnityEditor.TextureImporterCompression.CompressedHQ, UnityEditor.Lightmapping.TextureCompressionOf(LightmapCompression.HighQuality));
                    Assert.Equal(UnityEditor.TextureImporterCompression.Uncompressed, UnityEditor.Lightmapping.TextureCompressionOf(LightmapCompression.None));
                    environment.bakedGI = false;
                    // An environment kept in part (several scenes, gamma, Custom sources, no device),
                    // an untitled scene, a scene of a package the project does not hold: not written.
                    Assert.Contains("did not make", Unwritten(environment, "Assets/Scenes/Lit", false));
                    Assert.Contains("untitled", Unwritten(environment, null, true));
                    // Baked GI combinations are written across Baked Indirect, Directional,
                    // Shadowmask, Subtractive, compressed lightmaps, LightProbeGroups, and
                    // environment-only bakes on 6000.0 (tests/projects/bakedbuffers, apvbake, urpbake).
                    environment.lightmapCompression = LightmapCompression.None;
                    environment.bakedGI = true;
                    environment.directionalityMode = LightmapsMode.NonDirectional;
                    environment.mixedBakeMode = MixedLightingMode.IndirectOnly;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.lightmapCompression = LightmapCompression.HighQuality;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.lightmapCompression = LightmapCompression.None;
                    environment.directionalityMode = LightmapsMode.CombinedDirectional;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.directionalityMode = LightmapsMode.NonDirectional;
                    environment.mixedBakeMode = MixedLightingMode.Shadowmask;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.mixedBakeMode = MixedLightingMode.Subtractive;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.mixedBakeMode = MixedLightingMode.IndirectOnly;
                    environment.bakedGI = false;
                    Assert.Null(Unwritten(environment, "Assets/Scenes/Lit", true));
                    Assert.Contains("own assets", Unwritten(environment, "Packages/com.unity.render-pipelines.core/Samples/Lit", true));
                }
                // Another release family: not measured, not written (environment-only, realtime-only, baked-only).
                using (TestRelease.Pin(TestRelease.Unmeasured))
                {
                    Assert.Contains("not measured", Unwritten(environment, "Assets/Scenes/Lit", true));
                    environment.realtimeGI = true;
                    Assert.Contains("not measured", Unwritten(environment, "Assets/Scenes/Lit", true, realtimeMade: true));
                    environment.realtimeGI = false;
                    environment.bakedGI = true;
                    Assert.Contains("not measured", Unwritten(environment, "Assets/Scenes/Lit", true, lightmaps: true));
                    environment.bakedGI = false;
                }
            }
            finally
            {
                Object.DestroyImmediate(environment);
            }
        }

        [Fact]
        public void AnEarlierBakesImagesThisBakeDoesNotMakeAreStale()
        {
            // This bake: two lightmaps, the first with its directions, none with a shadowmask.
            Assert.False(RealtimeGI.Stale(0, RealtimeGI.LightImage, 2, 1, 0));
            Assert.False(RealtimeGI.Stale(1, RealtimeGI.LightImage, 2, 1, 0));
            Assert.True(RealtimeGI.Stale(2, RealtimeGI.LightImage, 2, 1, 0));
            Assert.False(RealtimeGI.Stale(0, RealtimeGI.DirectionsImage, 2, 1, 0));
            Assert.True(RealtimeGI.Stale(1, RealtimeGI.DirectionsImage, 2, 1, 0));
            Assert.True(RealtimeGI.Stale(0, RealtimeGI.ShadowmaskImage, 2, 1, 0));
            // A shadowmask this bake makes again stays; one beyond its lightmaps does not.
            Assert.False(RealtimeGI.Stale(1, RealtimeGI.ShadowmaskImage, 2, 0, 2));
            Assert.True(RealtimeGI.Stale(2, RealtimeGI.ShadowmaskImage, 2, 0, 2));
        }

        [Fact]
        public void ABakeThatWritesNothingNamesNoWrittenLightingData()
        {
            // A scene whose earlier bake wrote its lighting data, baked again with baked GI on:
            // nothing is written and the scene no longer counts as written.
            var data = new Unbound.Runtime.SceneData { Path = "Assets/Scenes/Lit.unity", LightingDataWritten = true };
            var settings = new LightingSettings { bakedGI = true };
            RealtimeGI.s_Warned.Clear();
            try
            {
                var (logs, _) = Run(Phase.Edit, () => RealtimeGI.WriteLightingData(data, null, settings, new RealtimeGI.EnvironmentBake(true, null)));
                Assert.False(data.LightingDataWritten);
                Assert.Contains(logs.Messages, m => m.Type == LogType.Warning && m.Message.Contains("LightingData.asset"));
            }
            finally
            {
                RealtimeGI.s_Warned.Clear();
                Object.DestroyImmediate(settings);
            }
        }

        [Fact]
        public void ARealtimeContributorLitByProbesIsBakedAsLightmappedAndNamed()
        {
            // Receive Global Illumination is read from the scene; what the Editor's realtime GI
            // makes of such a contributor is not measured, so the bake keeps taking it as
            // lightmapped and says so.
            var lit = new GameObject("ProbeLit");
            var plain = new GameObject("Plain");
            RealtimeGI.s_Warned.Clear();
            try
            {
                lit.m_StaticEditorFlags = plain.m_StaticEditorFlags = 1;
                var renderer = lit.AddComponent<MeshRenderer>();
                renderer.ReadSerialized(YNode.MakeMap(("m_ReceiveGI", YNode.MakeScalar("2"))), null);
                var other = plain.AddComponent<MeshRenderer>();
                var none = new HashSet<Renderer>();
                var (logs, _) = Run(Phase.Edit, () =>
                {
                    Assert.True(RealtimeGI.TakesContributor("Assets/ProbeLit.unity", 1, renderer, none));
                    Assert.True(RealtimeGI.TakesContributor("Assets/ProbeLit.unity", 2, other, none));
                    Assert.False(RealtimeGI.TakesContributor("Assets/ProbeLit.unity", 1, renderer, new HashSet<Renderer> { renderer }));
                });
                var said = logs.Messages.FindAll(m => m.Type == LogType.Warning && m.Message.Contains("is lit by light probes"));
                Assert.Single(said);
                Assert.Contains("'ProbeLit'", said[0].Message);
            }
            finally
            {
                RealtimeGI.s_Warned.Clear();
                Object.DestroyImmediate(lit);
                Object.DestroyImmediate(plain);
            }
        }

        [Fact]
        public void EditCodeThatAsksForPlayModeOrRunsAsItIsLeftBakesInEditMode()
        {
            // Play mode requested in Edit mode, and ExitingEditMode (sent before the domain
            // reloads): the bake is an Edit-mode one.
            bool wasPlaying = EditorSession.IsPlaying, wasEditMode = EditorSession.StartedInEditMode;
            try
            {
                EditorSession.StartedInEditMode = true;
                EditorSession.IsPlaying = false;
                EditorSession.Request(true);
                Assert.True(EditorSession.WillChange);
                var (logs, events) = Run(Phase.Edit, () => Assert.True(Lightmapping.Bake()));
                Assert.Equal("SC", events);
                Assert.DoesNotContain(logs.Messages, m => m.Message == PlayMode);
            }
            finally
            {
                EditorSession.Request(false);
                EditorSession.StartedInEditMode = wasEditMode;
                EditorSession.IsPlaying = wasPlaying;
            }
            var exiting = Run(Phase.Edit, () =>
            {
                EditorSession.BeginEnteringPlayMode();
                try { Assert.True(Lightmapping.Bake()); }
                finally { EditorSession.EndEnteringPlayMode(); }
            });
            Assert.Equal("SC", exiting.Events);
        }

        [Fact]
        public void TheDomainLoadForPlayModeBakesAndExitingEditModeBakesInEditMode()
        {
            // The domain loads for Play mode with this assembly's editor code: its load callbacks
            // bake; ExitingEditMode, sent between them, is an Edit-mode bake.
            var assemblies = (List<System.Reflection.Assembly>)typeof(GameDomain)
                .GetField("s_Assemblies", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic).GetValue(null);
            var own = typeof(BakeFromDomainLoad).Assembly;
            bool added = !assemblies.Contains(own);
            bool wasPlaying = EditorSession.IsPlaying;
            var logs = new Logs();
            var handler = Debug.unityLogger.logHandler;
            if (added) assemblies.Add(own);
            BakeFromDomainLoad.Results.Clear();
            BakeFromDomainLoad.Active = true;
            EditorApplication.playModeStateChanged += BakeFromDomainLoad.OnPlayModeState;
            try
            {
                Debug.unityLogger.logHandler = logs;
                EditorSession.BeginEnteringPlayMode();
                EditorInitialization.LoadEditorDomain(enteringPlayMode: true);
            }
            finally
            {
                EditorSession.EndEnteringPlayMode();
                EditorSession.IsPlaying = wasPlaying;
                Debug.unityLogger.logHandler = handler;
                EditorApplication.playModeStateChanged -= BakeFromDomainLoad.OnPlayModeState;
                BakeFromDomainLoad.Active = false;
                if (added) assemblies.Remove(own);
                ScriptedImports.ClearDomainCache();
            }
            Assert.Equal(new[] { "load:True:SC", "exiting:True:SC", "reload:True:SC" }, BakeFromDomainLoad.Results);
            Assert.False(EditorInitialization.PlayModeDomainLoading);
        }

        [Fact]
        public void StaticEditorFlagsAreTheGameObjectsOwn()
        {
            var go = new GameObject("flags");
            try
            {
                Assert.Equal((StaticEditorFlags)0, GameObjectUtility.GetStaticEditorFlags(go));
                go.m_StaticEditorFlags = (uint)(StaticEditorFlags.ContributeGI | StaticEditorFlags.BatchingStatic);
                Assert.Equal(StaticEditorFlags.ContributeGI | StaticEditorFlags.BatchingStatic, GameObjectUtility.GetStaticEditorFlags(go));
                Assert.Throws<ArgumentNullException>(() => GameObjectUtility.GetStaticEditorFlags(null));
            }
            finally
            {
                Object.DestroyImmediate(go);
            }
            // A destroyed GameObject is null to Unity's check.
            Assert.Throws<ArgumentNullException>(() => GameObjectUtility.GetStaticEditorFlags(go));
        }

        [Fact]
        public void GetLightingDataAssetForSceneResolvesActiveNonActiveAndUnloadedScenes()
        {
            Assert.Null(Lightmapping.GetLightingDataAssetForScene(default));
            var previousActive = SceneRegistry.Active;
            var activeSceneData = SceneRegistry.Create("PlainTest", "Assets/PlainTest.unity", -1);
            activeSceneData.IsLoaded = true;
            var bakedSceneData = SceneRegistry.Create("BakedTest", "Assets/BakedTest.unity", -1);
            bakedSceneData.IsLoaded = true;
            bakedSceneData.LightingDataRef = new ObjectRef(112000000, "0000000000000000f000000000000000", 0);
            var activeScene = new UnityEngine.SceneManagement.Scene { m_Handle = activeSceneData.Handle.Value };
            var bakedScene = new UnityEngine.SceneManagement.Scene { m_Handle = bakedSceneData.Handle.Value };
            try
            {
                SceneRegistry.Active = activeSceneData;
                Assert.Null(Lightmapping.GetLightingDataAssetForScene(activeScene));
                Assert.Null(Lightmapping.lightingDataAsset);

                // Non-active loaded scene returns its own LightingDataAsset while active stays null.
                var nonActive = Lightmapping.GetLightingDataAssetForScene(bakedScene);
                Assert.NotNull(nonActive);
                Assert.Equal("LightingData", nonActive.name);
                Assert.Null(Lightmapping.lightingDataAsset);

                // Active baked scene returns the same instance as Lightmapping.lightingDataAsset.
                SceneRegistry.Active = bakedSceneData;
                var active = Lightmapping.GetLightingDataAssetForScene(bakedScene);
                Assert.Same(nonActive, active);
                Assert.Same(active, Lightmapping.lightingDataAsset);

                // Unloaded scene returns null.
                SceneRegistry.Active = activeSceneData;
                bakedSceneData.IsLoaded = false;
                Assert.Null(Lightmapping.GetLightingDataAssetForScene(bakedScene));
            }
            finally
            {
                SceneRegistry.Forget(bakedSceneData);
                SceneRegistry.Forget(activeSceneData);
                SceneRegistry.Active = previousActive;
            }
        }

        [Fact]
        public void AdditionalBakeDelegateStepsUntilDoneAndCancelFiresBakeCancelled()
        {
            var defaultDelegate = Lightmapping.GetAdditionalBakeDelegate();
            Assert.NotNull(defaultDelegate);
            float p0 = 0f;
            bool d0 = false;
            defaultDelegate(ref p0, ref d0);
            Assert.Equal(100f, p0);
            Assert.True(d0);

            Lightmapping.SetAdditionalBakeDelegate(null);
            Assert.Same(defaultDelegate, Lightmapping.GetAdditionalBakeDelegate());

            var events = new List<string>();
            int step = 0;
            Lightmapping.AdditionalBakeDelegate multiStep = (ref float progress, ref bool done) =>
            {
                step++;
                events.Add($"A{step}:{progress:0.#}:{done}:{Lightmapping.isRunning}");
                progress = step * 0.5f;
                done = step >= 2;
            };
            Action onStart = () =>
            {
                events.Add("S:" + Lightmapping.isRunning);
                Lightmapping.SetAdditionalBakeDelegate(multiStep);
            };
            Action onUpd = () => events.Add("U:" + Lightmapping.isRunning);
            Action onDone = () => events.Add("C:" + Lightmapping.isRunning);
            Action onCancel = () => events.Add("X:" + Lightmapping.isRunning);
            Lightmapping.bakeStarted += onStart;
            Lightmapping.lightingDataUpdated += onUpd;
            Lightmapping.bakeCompleted += onDone;
            Lightmapping.bakeCancelled += onCancel;
            try
            {
                using (TestRelease.Pin(TestRelease.Measured))
                {
                    bool result = false;
                    Run(Phase.Edit, () => result = Lightmapping.Bake());
                    Assert.True(result);
                    Assert.Same(multiStep, Lightmapping.GetAdditionalBakeDelegate());
                    Assert.Equal(new[] { "S:False", "U:True", "A1:0:False:True", "A2:0.5:False:True", "U:True", "C:False" }, events);

                    events.Clear();
                    step = 0;
                    Lightmapping.bakeStarted -= onStart;
                    Lightmapping.AdditionalBakeDelegate cancelStep = (ref float progress, ref bool done) =>
                    {
                        step++;
                        events.Add($"A{step}:{Lightmapping.isRunning}");
                        Lightmapping.Cancel();
                        done = false;
                    };
                    Action onStartCancel = () =>
                    {
                        events.Add("S:" + Lightmapping.isRunning);
                        Lightmapping.SetAdditionalBakeDelegate(cancelStep);
                    };
                    Lightmapping.bakeStarted += onStartCancel;
                    try
                    {
                        Run(Phase.Edit, () => result = Lightmapping.Bake());
                        Assert.True(result);
                        Assert.Equal(1, step);
                        Assert.Equal(new[] { "S:False", "U:True", "A1:True", "X:False", "C:False" }, events);
                    }
                    finally { Lightmapping.bakeStarted -= onStartCancel; }

                    // Cancel outside a bake is a no-op; Cancel inside bakeStarted aborts and returns false.
                    events.Clear();
                    step = 0;
                    Lightmapping.Cancel();
                    Action onStartAbort = () =>
                    {
                        events.Add("S:" + Lightmapping.isRunning);
                        Lightmapping.SetAdditionalBakeDelegate(multiStep);
                        Lightmapping.Cancel();
                    };
                    Lightmapping.bakeStarted += onStartAbort;
                    try
                    {
                        Run(Phase.Edit, () => result = Lightmapping.Bake());
                        Assert.False(result);
                        Assert.Equal(0, step);
                        Assert.Equal(new[] { "S:False" }, events);
                    }
                    finally { Lightmapping.bakeStarted -= onStartAbort; }

                    // Cancel inside pre-additional lightingDataUpdated skips additional bake and fires X -> C.
                    events.Clear();
                    step = 0;
                    bool cancelledInUpd = false;
                    Action onUpdCancel = () =>
                    {
                        if (!cancelledInUpd)
                        {
                            cancelledInUpd = true;
                            Lightmapping.Cancel();
                        }
                    };
                    Lightmapping.bakeStarted += onStart;
                    Lightmapping.lightingDataUpdated += onUpdCancel;
                    try
                    {
                        Run(Phase.Edit, () => result = Lightmapping.Bake());
                        Assert.True(result);
                        Assert.Equal(0, step);
                        Assert.Equal(new[] { "S:False", "U:True", "X:False", "C:False" }, events);
                    }
                    finally { Lightmapping.lightingDataUpdated -= onUpdCancel; }
                }

                // Unmeasured release family keeps Cancel() loud and skips 6000.0-measured stepping.
                using (TestRelease.Pin(TestRelease.Unmeasured))
                {
                    events.Clear();
                    step = 0;
                    int beforeHits = 0;
                    foreach (var h in Stubs.HitReport()) if (h.Key == "UnityEditor.Lightmapping.Cancel") beforeHits = h.Value;
                    Lightmapping.Cancel();
                    int afterHits = 0;
                    foreach (var h in Stubs.HitReport()) if (h.Key == "UnityEditor.Lightmapping.Cancel") afterHits = h.Value;
                    Assert.Equal(beforeHits + 1, afterHits);
                    bool result = false;
                    Run(Phase.Edit, () => result = Lightmapping.Bake());
                    Assert.True(result);
                    Assert.Equal(0, step);
                    Assert.Equal(new[] { "S:False", "U:True", "C:False" }, events);
                }
            }
            finally
            {
                Lightmapping.bakeStarted -= onStart;
                Lightmapping.lightingDataUpdated -= onUpd;
                Lightmapping.bakeCompleted -= onDone;
                Lightmapping.bakeCancelled -= onCancel;
                Lightmapping.ResetAdditionalBakeDelegate();
            }
            Assert.Same(defaultDelegate, Lightmapping.GetAdditionalBakeDelegate());
        }

        [Fact]
        public void ExcludedRealtimeContributorsAndProbeSetsAreHandledCleanly()
        {
            var made = new List<Object>();
            try
            {
                var settings = new LightingSettings { bakedGI = false, realtimeGI = true };
                var mesh = new Mesh();
                mesh.SetVertices(new[] { Vector3.zero, Vector3.right, Vector3.up, new Vector3(1f, 1f, 0f) });
                mesh.SetNormals(new[] { Vector3.back, Vector3.back, Vector3.back, Vector3.back });
                mesh.SetUVs(0, new[] { Vector2.zero, Vector2.right, Vector2.up, Vector2.one });
                mesh.SetTriangles(new[] { 0, 1, 2, 1, 3, 2 }, 0);
                made.Add(mesh);

                // Scale In Lightmap 0 -> legitimately excluded (null request, null refusal).
                var zeroScale = new GameObject("ZeroScale");
                made.Add(zeroScale);
                zeroScale.AddComponent<MeshFilter>().sharedMesh = mesh;
                var mrZero = zeroScale.AddComponent<MeshRenderer>();
                mrZero.scaleInLightmap = 0f;
                Assert.Null(RealtimeGI.BakeRequestOf(1, mrZero, 2f, settings, out string why));
                Assert.Null(why);

                // All-zero transform scale -> legitimately excluded (null request, null refusal).
                var collapsed = new GameObject("Collapsed");
                made.Add(collapsed);
                collapsed.transform.localScale = Vector3.zero;
                collapsed.AddComponent<MeshFilter>().sharedMesh = mesh;
                var mrCollapsed = collapsed.AddComponent<MeshRenderer>();
                Assert.Null(RealtimeGI.BakeRequestOf(2, mrCollapsed, 2f, settings, out why));
                Assert.Null(why);

                // Control: valid non-zero contributor produces a bake request.
                var valid = new GameObject("Valid");
                made.Add(valid);
                valid.AddComponent<MeshFilter>().sharedMesh = mesh;
                var mrValid = valid.AddComponent<MeshRenderer>();
                Assert.NotNull(RealtimeGI.BakeRequestOf(3, mrValid, 2f, settings, out why));
                Assert.Null(why);

                // LightProbesOf: multiple realtime probe sets accumulate offsets (0, then 2).
                var positions = new[]
                {
                    new Vector3(0, 0, 0), new Vector3(2, 0, 0),
                    new Vector3(0, 2, 0), new Vector3(0, 0, 2),
                    new Vector3(2, 2, 2),
                };
                var sets = new[] { (new byte[16], 2), (new byte[16], 3) };
                sets[1].Item1[0] = 7;
                var lp = RealtimeGI.LightProbesOf(null, null, out why, sets, positions);
                Assert.Null(why);
                Assert.NotNull(lp);
                using (var doc = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(lp)))
                {
                    var s = doc.RootElement.GetProperty("sets");
                    Assert.Equal(2, s.GetArrayLength());
                    Assert.Equal(0, s[0].GetProperty("offset").GetInt32());
                    Assert.Equal(2, s[0].GetProperty("size").GetInt32());
                    Assert.Equal(2, s[1].GetProperty("offset").GetInt32());
                    Assert.Equal(3, s[1].GetProperty("size").GetInt32());
                }

                // LightProbesOf: a scene with a LightProbeGroup but no baked or realtime probes
                // reports why instead of silently omitting LightProbes from LightingData.asset.
                var file = new LoadedFile { Path = "Assets/ProbeOnly.unity" };
                var probeGo = new GameObject("Probes");
                made.Add(probeGo);
                var group = probeGo.AddComponent<LightProbeGroup>();
                group.probePositions = positions;
                file.Objects[10] = group;
                Assert.Null(RealtimeGI.LightProbesOf(file, null, out why));
                Assert.NotNull(why);
                Assert.Contains("no light probes", why);
            }
            finally
            {
                foreach (var o in made) Object.DestroyImmediate(o);
            }
        }
    }
}
