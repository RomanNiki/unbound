using System;
using Unbound.Runtime;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace UnityEditor
{
    /// <summary>
    /// The scenes' Lighting Settings (Scripting API "Lightmapping.lightingSettings", 6000.0: "Will
    /// throw an exception if it is null"). Matches the Unity 6000.0.71f1 Editor in Play mode
    /// (tests/projects/lightingassets): the active scene's settings, the ones its LightmapSettings
    /// reference when it loaded; reading them when the scene has none throws
    /// <see cref="Exception"/>, TryGetLightingSettings and GetLightingSettingsForScene answer
    /// false/null; assigning null takes them away without an exception. bakedGI and realtimeGI read
    /// the scene's settings or else the defaults, and setting one gives a scene without settings a
    /// new LightingSettings first. lightingSettingsDefaults is one shared object. Changing settings
    /// changes nothing drawn until the scene is baked again (<see cref="LightingSettings"/>).
    /// </summary>
    public static partial class Lightmapping
    {
        const string k_NoSettings = "Lightmapping.lightingSettings is null. Please assign it to an existing asset or a new instance. ";

        static LightingSettings s_Defaults;

        public static LightingSettings lightingSettingsDefaults => s_Defaults ??= new LightingSettings();

        /// <summary>Obsolete: OnDemand whatever is set, as Unity's own C# answers (the Unity
        /// 6000.0.71f1 Editor, tests/projects/graphicsgaps lightmapping.*).</summary>
        [Obsolete("Lightmapping.giWorkflowMode is obsolete.", false)]
        [Unbound.EditorFaithful("Unity's obsolete property answers OnDemand and ignores a set (tests/projects/graphicsgaps)")]
        public static GIWorkflowMode giWorkflowMode { get => GIWorkflowMode.OnDemand; set { } }

        public enum GIWorkflowMode
        {
            Iterative = 0,
            OnDemand = 1,
            Legacy = 2,
        }

        /// <summary>The Lighting Data asset the active scene's lighting settings name, one object
        /// per asset (named as its file; the built-in one, which scenes made in Unity 6 name,
        /// "LightingData"), or null when they name none. Matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/tiersettings, indirectspec, graphicscore, and lightingdatasetter. Assigning
        /// a LightingDataAsset (or null) updates the active scene's reference and reloads baked
        /// lighting live across all loaded scenes on Unity 6000.0; other release families retain the
        /// prior unmeasured refusal for non-null assignments.</summary>
        public static LightingDataAsset lightingDataAsset
        {
            get => LightingDataOf(SceneRegistry.Active, "Lightmapping.lightingDataAsset");
            set
            {
                if (value != null && !Compat.LightmappingHooksMeasured)
                    throw new NotSupportedException("Unbound: assigning Lightmapping.lightingDataAsset (replacing a scene's baked lighting) is measured only for Unity 6000.0.");
                var active = SceneRegistry.Active;
                if (active != null && active.IsLoaded)
                    SetLightingDataAssetForScene(new Scene(active.Handle), value);
            }
        }

        public static LightingDataAsset GetLightingDataAssetForScene(Scene scene) =>
            LightingDataOf(scene.Data, "Lightmapping.GetLightingDataAssetForScene");

        /// <summary>Sets or clears <paramref name="scene"/>'s lighting data asset and reloads baked
        /// lighting live across loaded scenes (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/graphicscore lm.setNull.*, lm.setRestore.*, and
        /// tests/projects/lightingdatasetter).</summary>
        public static void SetLightingDataAssetForScene(Scene scene, LightingDataAsset lda)
        {
            if (!scene.IsValid() || scene.Data == null || !scene.Data.IsLoaded)
                throw new ArgumentException("Scene is not valid.", nameof(scene));
            scene.Data.LightingDataRef = lda != null ? lda.Reference : default;
            scene.Data.BakedOnOpen = false;
            scene.Data.LightingDataWritten = true;
            if (Compat.LightmappingHooksMeasured)
            {
                RenderSettings.ReloadAllBakedLighting();
                return;
            }
            if (lda != null)
            {
                Stubs.Ignored("UnityEditor.Lightmapping.SetLightingDataAssetForScene",
                    "assigning a non-null LightingDataAsset updates the scene's lightingDataAsset reference without reloading baked lightmaps");
            }
        }

        /// <summary>Clears every loaded scene's lighting data asset reference in memory and raises
        /// <see cref="lightingDataAssetCleared"/> (matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/graphicscore lm.clearLda*). Persisted LightingData.asset and linked
        /// lightmap/reflection-probe assets on disk are not deleted (reported via
        /// <see cref="Stubs.Ignored"/>).</summary>
        public static void ClearLightingDataAsset()
        {
            Stubs.Ignored("UnityEditor.Lightmapping.ClearLightingDataAsset",
                "clears scene lighting data references in memory only; persisted LightingData.asset and linked lightmap/reflection-probe assets on disk are not deleted");
            foreach (var scene in SceneRegistry.Loaded)
            {
                if (!scene.IsLoaded) continue;
                scene.LightingDataRef = default;
                scene.BakedOnOpen = false;
                scene.LightingDataWritten = true;
            }
            RealtimeGI.ClearWrittenLightingData();
            lightingDataAssetCleared?.Invoke();
        }

        /// <summary>Clears runtime lightmaps and renderer lightmap indices without deleting scenes'
        /// <see cref="LightingDataAsset"/> references, and raises <see cref="lightingDataCleared"/>
        /// (matches the Unity 6000.0.71f1 Editor, tests/projects/graphicscore lm.clear*). Remaining
        /// runtime lighting state not yet cleared is reported via <see cref="Stubs.Ignored"/>.</summary>
        public static void Clear()
        {
            Stubs.Ignored("UnityEditor.Lightmapping.Clear",
                "clears LightmapSettings.lightmaps and Renderer.lightmapIndex only; Terrain lightmap indices, realtime indices/scale-offsets, Light.bakingOutput, LightmapSettings.lightProbes, and RealtimeGI atlases are not cleared yet");
            LightmapSettings.lightmaps = Array.Empty<LightmapData>();
            foreach (var scene in SceneRegistry.Loaded)
            {
                if (!scene.IsLoaded) continue;
                foreach (var root in scene.Roots)
                    if (root != null) ResetRendererLightmapIndices(root.transform);
            }
            lightingDataCleared?.Invoke();
        }

        static void ResetRendererLightmapIndices(Transform t)
        {
            foreach (var c in t.m_GameObject.m_Components)
                if (c is Renderer r && !r.m_Destroyed) r.lightmapIndex = -1;
            for (int i = 0; i < t.m_Children.Count; i++)
                ResetRendererLightmapIndices(t.m_Children[i]);
        }

        public static void ClearDiskCache()
        {
            Stubs.Ignored("UnityEditor.Lightmapping.ClearDiskCache",
                "does not delete Unbound's Library/Unbound/RealtimeGI or BakedGI disk caches");
        }

        static LightingDataAsset LightingDataOf(SceneData scene, string member)
        {
            // (A bake whose lighting data Unbound wrote names it, as the Editor's does.)
            if (scene == null || !scene.IsLoaded) return null;
            bool unwritten = scene.BakedOnOpen && !scene.LightingDataWritten;
            if (unwritten)
                Stubs.Ignored(member, "of a scene the Editor baked (when it opened it, or by Lightmapping.Bake) is the Editor's new asset; Unbound answers null");
            return unwritten ? null : LightingDataAsset.Of(scene.LightingDataRef);
        }

        const string k_PlayMode = "Computing lightmaps is not available in play mode.";

        /// <summary>
        /// "Starts a synchronous bake job ... Returns true if the bake ran successfully. Will
        /// return false and print a warning message if it's not possible to start the bake"
        /// (Scripting API 6000.0). Measured (the Unity 6000.0.71f1 Editor, batch mode,
        /// tests/projects/realtimegi `script_bake.py`): in Play mode it bakes nothing, warns and
        /// answers false; called by editor code that loads with the domain for Play mode
        /// ([InitializeOnLoad] and the other domain load callbacks) it bakes the open
        /// scenes, sending <see cref="bakeStarted"/> and <see cref="bakeCompleted"/> before it answers
        /// true, and writes their lighting data, but Play mode starts with the scenes as they were
        /// (no realtime GI from that bake). Unbound answers and sends the same then and writes no
        /// lighting data (which later sessions would use: said once). In Edit mode (`unbound
        /// test`, editor scripts) it bakes the open scenes' realtime GI with Unbound's own
        /// precompute (`script_bake.py --edit`; RealtimeGI.BakeInEditMode). Entering Play mode
        /// from Edit mode without a domain reload (`unbound test`), [InitializeOnEnterPlayMode]
        /// code gets the answer Direct Play gives with the domain kept (the Editor's is not
        /// measured there).
        /// </summary>
        public static bool Bake()
        {
            if (EditorSession.IsPlaying)
            {
                Debug.LogWarning(k_PlayMode);
                return false;
            }
            if (!EditorInitialization.PlayModeDomainLoading) return RealtimeGI.BakeInEditMode();
            Stubs.Ignored("Lightmapping.Bake", "as Play mode is entered writes the open scenes' lighting data in the Editor, which later sessions use; Unbound writes none");
            RaiseBakeStarted();
            RaiseBakeCompleted();
            return true;
        }

        /// <summary>Whether a bake is running: from just after bakeStarted to just before
        /// bakeCompleted (measured: tests/projects/realtimegi `script_bake.py --edit`).</summary>
        public static bool isRunning => RealtimeGI.Baking;

        internal static void RaiseBakeStarted() => bakeStarted?.Invoke();
        internal static void RaiseBakeCompleted() => bakeCompleted?.Invoke();
        internal static void RaiseBakeCancelled() => bakeCancelled?.Invoke();
        internal static void RaiseLightingDataUpdated() => lightingDataUpdated?.Invoke();

        public delegate void AdditionalBakeDelegate(ref float progress, ref bool done);

        static readonly AdditionalBakeDelegate s_DefaultAdditionalBakeDelegate = (ref float progress, ref bool done) =>
        {
            progress = 100.0f;
            done = true;
        };

        static AdditionalBakeDelegate s_AdditionalBakeDelegate = s_DefaultAdditionalBakeDelegate;

        public static void SetAdditionalBakeDelegate(AdditionalBakeDelegate del) =>
            s_AdditionalBakeDelegate = del ?? s_DefaultAdditionalBakeDelegate;

        public static AdditionalBakeDelegate GetAdditionalBakeDelegate() => s_AdditionalBakeDelegate;

        public static void ResetAdditionalBakeDelegate() => s_AdditionalBakeDelegate = s_DefaultAdditionalBakeDelegate;

        internal static bool IsDefaultAdditionalBakeDelegate => ReferenceEquals(s_AdditionalBakeDelegate, s_DefaultAdditionalBakeDelegate);

        internal static void AdditionalBake(ref float progress, ref bool done) =>
            s_AdditionalBakeDelegate(ref progress, ref done);

        public static void Cancel()
        {
            if (!Compat.LightmappingHooksMeasured)
            {
                Stubs.NotImplemented("UnityEditor.Lightmapping.Cancel");
                return;
            }
            RealtimeGI.RequestCancel();
        }

        /// <summary>In Play mode as <see cref="Bake"/> (measured: the same warning, false); an
        /// asynchronous bake outside Play mode is not implemented.</summary>
        public static bool BakeAsync()
        {
            if (EditorSession.IsPlaying)
            {
                Debug.LogWarning(k_PlayMode);
                return false;
            }
            Stubs.NotImplemented("UnityEditor.Lightmapping.BakeAsync outside Play mode");
            return false;
        }

        public static LightingSettings lightingSettings
        {
            get => Of(SceneRegistry.Active) ?? throw new Exception(k_NoSettings);
            set
            {
                if (SceneRegistry.Active != null) SceneRegistry.Active.LightingSettings = value;
            }
        }

        public static bool TryGetLightingSettings(out LightingSettings settings)
        {
            settings = Of(SceneRegistry.Active);
            return settings != null;
        }

        public static LightingSettings GetLightingSettingsForScene(Scene scene) => Of(scene.Data);

        public static void SetLightingSettingsForScene(Scene scene, LightingSettings lightingSettings)
        {
            if (scene.Data != null) scene.Data.LightingSettings = lightingSettings;
        }

        public static void SetLightingSettingsForScenes(Scene[] scenes, LightingSettings lightingSettings)
        {
            if (scenes == null) throw new ArgumentNullException(nameof(scenes));
            foreach (var scene in scenes) SetLightingSettingsForScene(scene, lightingSettings);
        }

        /// <summary>The texture compression a lightmap image is imported with for the Lighting
        /// Settings' lightmap compression.</summary>
        internal static TextureImporterCompression TextureCompressionOf(LightmapCompression compression) => compression switch
        {
            LightmapCompression.LowQuality => TextureImporterCompression.CompressedLQ,
            LightmapCompression.NormalQuality => TextureImporterCompression.Compressed,
            LightmapCompression.HighQuality => TextureImporterCompression.CompressedHQ,
            _ => TextureImporterCompression.Uncompressed,
        };

        public static bool bakedGI
        {
            get => GetLightingSettingsOrDefaultsFallback().bakedGI;
            set => GetOrCreateLightingsSettings().bakedGI = value;
        }

        public static bool realtimeGI
        {
            get => GetLightingSettingsOrDefaultsFallback().realtimeGI;
            set => GetOrCreateLightingsSettings().realtimeGI = value;
        }

        [global::System.@ObsoleteAttribute("Lightmapping.indirectOutputScale is obsolete, use LightingSettings.indirectScale instead. ", false)]
        public static float indirectOutputScale
        {
            get => GetLightingSettingsOrDefaultsFallback().indirectScale;
            set => GetOrCreateLightingsSettings().indirectScale = value;
        }

        [global::System.@ObsoleteAttribute("Lightmapping.bounceBoost is obsolete, use LightingSettings.albedoBoost instead. ", false)]
        public static float bounceBoost
        {
            get => GetLightingSettingsOrDefaultsFallback().albedoBoost;
            set => GetOrCreateLightingsSettings().albedoBoost = value;
        }

        internal static LightingSettings GetLightingSettingsOrDefaultsFallback() => Of(SceneRegistry.Active) ?? lightingSettingsDefaults;

        /// <summary>The active scene's settings; a scene without any gets a new one.</summary>
        internal static LightingSettings GetOrCreateLightingsSettings()
        {
            var scene = SceneRegistry.Active;
            var settings = Of(scene);
            if (settings == null)
            {
                settings = new LightingSettings();
                if (scene != null) scene.LightingSettings = settings;
            }
            return settings;
        }

        /// <summary>Removes duplicate probe positions strictly closer than 0.05 m to any earlier
        /// input position and builds the inner Delaunay tetrahedra (matches the Unity 6000.0.71f1
        /// Editor, tests/projects/lightprobes geometry.jsonl and unload-geometry.jsonl). Unmeasured
        /// release families retain the stub notice.</summary>
        public static void Tetrahedralize(Vector3[] positions, out int[] outIndices, out Vector3[] outPositions)
        {
            if (!Compat.LightProbesRuntimeMeasured)
            {
                outIndices = default;
                outPositions = default;
                Stubs.NotImplemented("UnityEditor.Lightmapping.Tetrahedralize");
                return;
            }
            outPositions = ProbeTetrahedralization.RemoveDuplicatePositions(positions);
            if (outPositions.Length < 4)
            {
                outIndices = Array.Empty<int>();
                return;
            }
            var set = new ProbeSet { Positions = outPositions };
            ProbeTetrahedralization.Build(set);
            int innerCount = 0;
            for (int i = 0; i < set.Cells.Length; i++)
                if (set.Cells[i].I3 >= 0) innerCount++;
            if (innerCount == 0)
            {
                outIndices = Array.Empty<int>();
                return;
            }
            outIndices = new int[innerCount * 4];
            int dst = 0;
            for (int i = 0; i < set.Cells.Length; i++)
            {
                ref readonly var cell = ref set.Cells[i];
                if (cell.I3 < 0) continue;
                outIndices[dst++] = cell.I0;
                outIndices[dst++] = cell.I1;
                outIndices[dst++] = cell.I2;
                outIndices[dst++] = cell.I3;
            }
        }

        /// <summary>A scene's settings; null when it has none (or they were destroyed).</summary>
        static LightingSettings Of(SceneData scene) => scene?.LightingSettings is LightingSettings s && s != null ? s : null;
    }
}
