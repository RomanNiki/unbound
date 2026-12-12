using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnityEditor;
using UnityEngine;

using Unbound.Runtime;

namespace Unbound.Mcp
{
    using Editor = UnityEditor.Editor;
    using EditorGuiStream = Unbound.Editor.EditorGuiStream;
    using EditorSession = Unbound.Editor.EditorSession;
    using EditModeView = Unbound.Editor.EditModeView;
    internal static partial class EditMcpBridge
    {
        // ── Section 19: Audio Authoring & Inspection ──────────────────────────────────────────

        sealed class AudioSourceUndoSnapshot
        {
            internal bool Enabled;
            internal UnityEngine.Audio.AudioResource Resource;
            internal AudioClip Clip;
            internal float Volume;
            internal float Pitch;
            internal bool Loop;
            internal bool PlayOnAwake;
            internal bool Mute;
            internal Keyframe[] SpatialBlendKeys;
            internal float MinDistance;
            internal float MaxDistance;
            internal AudioRolloffMode RolloffMode;
            internal float DopplerLevel;
            internal int Priority;
            internal float PanStereo;
            internal bool BypassEffects;
            internal bool BypassListenerEffects;
            internal bool BypassReverbZones;
        }

        static AudioSource RequireAudioSource(string handle)
        {
            var obj = RequireObject(handle, "id");
            if (obj is AudioSource src) return src;
            if (obj is GameObject go)
            {
                var found = go.GetComponent<AudioSource>();
                if (found != null) return found;
                throw new McpError("not_found", $"GameObject '{go.name}' does not have an AudioSource component.");
            }
            throw new McpError("type_mismatch", $"Handle '{handle}' is a {obj.GetType().Name}, expected GameObject or AudioSource.");
        }

        static JsonNode HandleAudioSourceGet(JsonElement args)
        {
            var src = RequireAudioSource(RequireString(args, "id"));
            return SerializeAudioSource(src);
        }

        static JsonNode HandleAudioSourceSet(JsonElement args)
        {
            var src = RequireAudioSource(RequireString(args, "id"));

            // Parse and validate every parameter upfront so invalid input causes zero mutations.
            bool hasClip = TryProp(args, "clip", out var clipEl);
            AudioClip resolvedClip = null;
            if (hasClip && clipEl.ValueKind != JsonValueKind.Null)
            {
                if (clipEl.ValueKind != JsonValueKind.String)
                    throw new McpError("type_mismatch", "'clip' must be an asset path, 32-char GUID, or null.");
                string clipRef = clipEl.GetString() ?? "";
                if (!string.IsNullOrEmpty(clipRef))
                    resolvedClip = ResolveAudioClipAsset(clipRef);
            }

            float? volume = GetFloat(args, "volume");
            if (volume.HasValue && (!float.IsFinite(volume.Value) || volume.Value < 0f || volume.Value > 1f))
                throw new McpError("invalid_argument", $"volume must be in [0, 1], got {volume.Value}.");

            float? pitch = GetFloat(args, "pitch");
            if (pitch.HasValue && (!float.IsFinite(pitch.Value) || pitch.Value < -3f || pitch.Value > 3f))
                throw new McpError("invalid_argument", $"pitch must be in [-3, 3], got {pitch.Value}.");

            bool? loop = GetBool(args, "loop");
            bool? playOnAwake = GetBool(args, "playOnAwake");
            bool? mute = GetBool(args, "mute");

            float? spatialBlend = GetFloat(args, "spatialBlend");
            if (spatialBlend.HasValue && (!float.IsFinite(spatialBlend.Value) || spatialBlend.Value < 0f || spatialBlend.Value > 1f))
                throw new McpError("invalid_argument", $"spatialBlend must be in [0, 1], got {spatialBlend.Value}.");

            float? minDistance = GetFloat(args, "minDistance");
            if (minDistance.HasValue && (!float.IsFinite(minDistance.Value) || minDistance.Value < 0f))
                throw new McpError("invalid_argument", $"minDistance must be >= 0, got {minDistance.Value}.");

            float? maxDistance = GetFloat(args, "maxDistance");
            if (maxDistance.HasValue && (!float.IsFinite(maxDistance.Value) || maxDistance.Value <= 0f))
                throw new McpError("invalid_argument", $"maxDistance must be > 0, got {maxDistance.Value}.");

            float effMin = minDistance ?? src.minDistance;
            float effMax = maxDistance ?? src.maxDistance;
            if (minDistance.HasValue && maxDistance.HasValue && effMin > effMax)
                throw new McpError("invalid_argument", $"minDistance ({effMin}) cannot exceed maxDistance ({effMax}).");

            AudioRolloffMode? rolloffMode = ParseOptionalEnumArg<AudioRolloffMode>(args, "rolloffMode");

            float? dopplerLevel = GetFloat(args, "dopplerLevel");
            if (dopplerLevel.HasValue && (!float.IsFinite(dopplerLevel.Value) || dopplerLevel.Value < 0f || dopplerLevel.Value > 5f))
                throw new McpError("invalid_argument", $"dopplerLevel must be in [0, 5], got {dopplerLevel.Value}.");

            int? priority = GetInt(args, "priority");
            if (priority.HasValue && (priority.Value < 0 || priority.Value > 256))
                throw new McpError("invalid_argument", $"priority must be in [0, 256], got {priority.Value}.");

            float? panStereo = GetFloat(args, "panStereo");
            if (panStereo.HasValue && (!float.IsFinite(panStereo.Value) || panStereo.Value < -1f || panStereo.Value > 1f))
                throw new McpError("invalid_argument", $"panStereo must be in [-1, 1], got {panStereo.Value}.");

            bool? bypassEffects = GetBool(args, "bypassEffects");
            bool? bypassListenerEffects = GetBool(args, "bypassListenerEffects");
            bool? bypassReverbZones = GetBool(args, "bypassReverbZones");
            bool? enabled = GetBool(args, "enabled");

            var before = CaptureAudioSourceSnapshot(src);

            int undoGroup = BeginToolUndo(args, $"Modify AudioSource {src.gameObject?.name}");
            if (enabled.HasValue) src.enabled = enabled.Value;
            if (hasClip) src.clip = resolvedClip;
            if (volume.HasValue) src.volume = volume.Value;
            if (pitch.HasValue) src.pitch = pitch.Value;
            if (loop.HasValue) src.loop = loop.Value;
            if (playOnAwake.HasValue) src.playOnAwake = playOnAwake.Value;
            if (mute.HasValue) src.mute = mute.Value;
            if (spatialBlend.HasValue) src.spatialBlend = spatialBlend.Value;
            if (minDistance.HasValue) src.minDistance = minDistance.Value;
            if (maxDistance.HasValue) src.maxDistance = maxDistance.Value;
            if (rolloffMode.HasValue) src.rolloffMode = rolloffMode.Value;
            if (dopplerLevel.HasValue) src.dopplerLevel = dopplerLevel.Value;
            if (priority.HasValue) src.priority = priority.Value;
            if (panStereo.HasValue) src.panStereo = panStereo.Value;
            if (bypassEffects.HasValue) src.bypassEffects = bypassEffects.Value;
            if (bypassListenerEffects.HasValue) src.bypassListenerEffects = bypassListenerEffects.Value;
            if (bypassReverbZones.HasValue) src.bypassReverbZones = bypassReverbZones.Value;

            var after = CaptureAudioSourceSnapshot(src);
            if (!EditorSession.IsPlaying)
            {
                string opName = GetString(args, "undoGroupName") ?? $"Modify AudioSource {src.gameObject?.name}";
                Undo.RegisterOperation(
                    opName,
                    () => RestoreAudioSourceSnapshot(src, before),
                    () => RestoreAudioSourceSnapshot(src, after));
            }
            EndToolUndo(undoGroup);

            PrefabUtility.RecordPrefabInstancePropertyModifications(src);
            MarkObjectSceneDirty(src);
            return SerializeAudioSource(src);
        }

        static AudioClip ResolveAudioClipAsset(string pathOrGuid)
        {
            string trimmed = pathOrGuid.Trim().Replace('\\', '/');
            string assetPath = trimmed;
            if (trimmed.Length == 32 && GUID.TryParse(trimmed, out _))
            {
                string byGuid = AssetDatabase.GUIDToAssetPath(trimmed);
                if (!string.IsNullOrEmpty(byGuid))
                    assetPath = byGuid;
            }
            else
            {
                assetPath = ValidateProjectAssetPath(trimmed, "clip");
            }

            var clip = AssetDatabase.LoadAssetAtPath<AudioClip>(assetPath);
            if (clip == null)
                throw new McpError("not_found", $"AudioClip asset '{pathOrGuid}' was not found or could not be loaded.");
            return clip;
        }

        static AudioSourceUndoSnapshot CaptureAudioSourceSnapshot(AudioSource src) => new AudioSourceUndoSnapshot
        {
            Enabled = src.enabled,
            Resource = src.m_Resource,
            Clip = src.m_Clip,
            Volume = src.volume,
            Pitch = src.pitch,
            Loop = src.loop,
            PlayOnAwake = src.playOnAwake,
            Mute = src.mute,
            SpatialBlendKeys = src.m_SpatialBlendCurve != null ? src.m_SpatialBlendCurve.keys : Array.Empty<Keyframe>(),
            MinDistance = src.minDistance,
            MaxDistance = src.maxDistance,
            RolloffMode = src.rolloffMode,
            DopplerLevel = src.dopplerLevel,
            Priority = src.priority,
            PanStereo = src.panStereo,
            BypassEffects = src.bypassEffects,
            BypassListenerEffects = src.bypassListenerEffects,
            BypassReverbZones = src.bypassReverbZones,
        };

        static void RestoreAudioSourceSnapshot(AudioSource src, AudioSourceUndoSnapshot snap)
        {
            if (src == null || src.m_Destroyed) return;
            src.enabled = snap.Enabled;
            src.m_Resource = snap.Resource;
            src.m_Clip = snap.Clip;
            src.volume = snap.Volume;
            src.pitch = snap.Pitch;
            src.loop = snap.Loop;
            src.playOnAwake = snap.PlayOnAwake;
            src.mute = snap.Mute;
            if (snap.SpatialBlendKeys != null && snap.SpatialBlendKeys.Length > 0)
                src.SetCustomCurve(AudioSourceCurveType.SpatialBlend, new AnimationCurve(snap.SpatialBlendKeys));
            src.minDistance = snap.MinDistance;
            src.maxDistance = snap.MaxDistance;
            src.rolloffMode = snap.RolloffMode;
            src.dopplerLevel = snap.DopplerLevel;
            src.priority = snap.Priority;
            src.panStereo = snap.PanStereo;
            src.bypassEffects = snap.BypassEffects;
            src.bypassListenerEffects = snap.BypassListenerEffects;
            src.bypassReverbZones = snap.BypassReverbZones;
            src.m_Dirty = true;
            src.m_CurvesDirty = true;
            PrefabUtility.RecordPrefabInstancePropertyModifications(src);
            MarkObjectSceneDirty(src);
        }

        static JsonObject SerializeAudioSource(AudioSource src)
        {
            JsonObject clipNode = null;
            var clip = src.clip;
            if (clip != null)
            {
                string clipPath = AssetDatabase.GetAssetPath(clip) ?? "";
                string clipGuid = !string.IsNullOrEmpty(clipPath) ? AssetDatabase.AssetPathToGUID(clipPath) : "";
                clipNode = new JsonObject
                {
                    ["name"] = clip.name ?? "",
                    ["path"] = clipPath,
                    ["guid"] = clipGuid ?? "",
                    ["length"] = SafeFiniteFloat(clip.length),
                    ["frequency"] = clip.frequency,
                    ["channels"] = clip.channels,
                    ["samples"] = clip.samples,
                    ["loadType"] = clip.loadType.ToString(),
                    ["preloadAudioData"] = clip.preloadAudioData,
                };
            }

            return new JsonObject
            {
                ["gameObjectId"] = MakeHandle(src.gameObject),
                ["componentId"] = MakeHandle(src),
                ["gameObjectPath"] = src.gameObject != null ? HierarchyPath(src.gameObject.transform) : "",
                ["enabled"] = src.enabled,
                ["clip"] = clipNode,
                ["volume"] = SafeFiniteFloat(src.volume),
                ["pitch"] = SafeFiniteFloat(src.pitch),
                ["loop"] = src.loop,
                ["playOnAwake"] = src.playOnAwake,
                ["mute"] = src.mute,
                ["spatialBlend"] = SafeFiniteFloat(src.spatialBlend),
                ["minDistance"] = SafeFiniteFloat(src.minDistance),
                ["maxDistance"] = SafeFiniteFloat(src.maxDistance),
                ["rolloffMode"] = src.rolloffMode.ToString(),
                ["dopplerLevel"] = SafeFiniteFloat(src.dopplerLevel),
                ["priority"] = src.priority,
                ["panStereo"] = SafeFiniteFloat(src.panStereo),
                ["bypassEffects"] = src.bypassEffects,
                ["bypassListenerEffects"] = src.bypassListenerEffects,
                ["bypassReverbZones"] = src.bypassReverbZones,
                ["isPlaying"] = src.isPlaying,
            };
        }

        // ── AudioImporter (.meta) Inspection & Authoring ──────────────────────────────────────

        static readonly string[] s_AudioExtensions = { ".wav", ".ogg", ".mp3", ".aiff", ".aif", ".flac", ".mod", ".it", ".s3m", ".xm" };

        static bool IsSupportedAudioExtension(string assetPath)
        {
            string ext = Path.GetExtension(assetPath) ?? "";
            for (int i = 0; i < s_AudioExtensions.Length; i++)
                if (string.Equals(ext, s_AudioExtensions[i], StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static JsonNode HandleAudioImportGet(JsonElement args)
        {
            string path = ValidateProjectAssetPath(RequireString(args, "path"), "path");
            if (Native.IsReady)
            {
                var importer = AssetImporter.GetAtPath(path);
                if (importer == null)
                    throw new McpError("not_found", $"Audio asset '{path}' was not found.");
                if (importer is not AudioImporter audioImp)
                    throw new McpError("type_mismatch", $"Asset '{path}' uses {importer.GetType().Name}, not AudioImporter.");
                var sample = audioImp.defaultSampleSettings;
                return BuildAudioImportResponse(
                    path,
                    AssetDatabase.AssetPathToGUID(path) ?? "",
                    audioImp.forceToMono,
                    audioImp.loadInBackground,
                    audioImp.ambisonic,
                    sample,
                    AssetDatabase.LoadAssetAtPath<AudioClip>(path));
            }

            // Disk fallback for isolated managed unit tests when native host is not initialized.
            ReadAudioMetaFromDisk(path, out string guid, out bool forceToMono, out bool loadInBackground, out bool ambisonic, out var sampleSettings);
            return BuildAudioImportResponse(path, guid, forceToMono, loadInBackground, ambisonic, sampleSettings, clip: null);
        }

        static JsonNode HandleAudioImportSet(JsonElement args)
        {
            RequireEditMode("audio_import_set");
            RequireWritableProject("audio_import_set");

            string path = ValidateProjectAssetPath(RequireString(args, "path"), "path");
            bool reimport = GetBool(args, "reimport") ?? true;

            bool? forceToMono = GetBool(args, "forceToMono");
            bool? loadInBackground = GetBool(args, "loadInBackground");
            bool? ambisonic = GetBool(args, "ambisonic");

            JsonElement? nestedSample = null;
            if (TryProp(args, "defaultSampleSettings", out var sampleEl) && sampleEl.ValueKind != JsonValueKind.Null)
                nestedSample = RequireObjectArg(sampleEl, "defaultSampleSettings");

            AudioClipLoadType? loadType = ResolveAudioSampleEnum<AudioClipLoadType>(args, nestedSample, "loadType");
            AudioCompressionFormat? compressionFormat = ResolveAudioSampleEnum<AudioCompressionFormat>(args, nestedSample, "compressionFormat");
            AudioSampleRateSetting? sampleRateSetting = ResolveAudioSampleEnum<AudioSampleRateSetting>(args, nestedSample, "sampleRateSetting");
            float? quality = ResolveAudioSampleFloat(args, nestedSample, "quality");
            int? sampleRateOverride = ResolveAudioSampleInt(args, nestedSample, "sampleRateOverride");
            bool? preloadAudioData = ResolveAudioSampleBool(args, nestedSample, "preloadAudioData");
            int? conversionMode = ResolveAudioSampleInt(args, nestedSample, "conversionMode");

            if (quality.HasValue && (!float.IsFinite(quality.Value) || quality.Value < 0f || quality.Value > 1f))
                throw new McpError("invalid_argument", $"quality must be in [0, 1], got {quality.Value}.");
            if (sampleRateOverride.HasValue && sampleRateOverride.Value <= 0)
                throw new McpError("invalid_argument", $"sampleRateOverride must be > 0, got {sampleRateOverride.Value}.");
            if (conversionMode.HasValue && conversionMode.Value < 0)
                throw new McpError("invalid_argument", $"conversionMode must be >= 0, got {conversionMode.Value}.");

            bool anyChange = forceToMono.HasValue || loadInBackground.HasValue || ambisonic.HasValue
                || loadType.HasValue || compressionFormat.HasValue || sampleRateSetting.HasValue
                || quality.HasValue || sampleRateOverride.HasValue || preloadAudioData.HasValue || conversionMode.HasValue;
            if (!anyChange)
                throw new McpError("invalid_argument", "audio_import_set requires at least one importer setting to update.");

            if (Native.IsReady)
            {
                var importer = AssetImporter.GetAtPath(path);
                if (importer == null)
                    throw new McpError("not_found", $"Audio asset '{path}' was not found.");
                if (importer is not AudioImporter audioImp)
                    throw new McpError("type_mismatch", $"Asset '{path}' uses {importer.GetType().Name}, not AudioImporter.");

                if (forceToMono.HasValue) audioImp.forceToMono = forceToMono.Value;
                if (loadInBackground.HasValue) audioImp.loadInBackground = loadInBackground.Value;
                if (ambisonic.HasValue) audioImp.ambisonic = ambisonic.Value;

                if (loadType.HasValue || compressionFormat.HasValue || sampleRateSetting.HasValue
                    || quality.HasValue || sampleRateOverride.HasValue || preloadAudioData.HasValue || conversionMode.HasValue)
                {
                    var s = audioImp.defaultSampleSettings;
                    if (loadType.HasValue) s.loadType = loadType.Value;
                    if (compressionFormat.HasValue) s.compressionFormat = compressionFormat.Value;
                    if (sampleRateSetting.HasValue) s.sampleRateSetting = sampleRateSetting.Value;
                    if (quality.HasValue) s.quality = quality.Value;
                    if (sampleRateOverride.HasValue) s.sampleRateOverride = (uint)sampleRateOverride.Value;
                    if (preloadAudioData.HasValue) s.preloadAudioData = preloadAudioData.Value;
                    if (conversionMode.HasValue) s.conversionMode = conversionMode.Value;
                    audioImp.defaultSampleSettings = s;
                }

                if (reimport) audioImp.SaveAndReimport();
                else AssetDatabase.WriteImportSettingsIfDirty(path);

                var res = BuildAudioImportResponse(
                    path,
                    AssetDatabase.AssetPathToGUID(path) ?? "",
                    audioImp.forceToMono,
                    audioImp.loadInBackground,
                    audioImp.ambisonic,
                    audioImp.defaultSampleSettings,
                    AssetDatabase.LoadAssetAtPath<AudioClip>(path));
                res["saved"] = true;
                res["reimported"] = reimport;
                return res;
            }

            // Disk fallback for isolated managed unit tests when native host is not initialized.
            ReadAudioMetaFromDisk(path, out string guid, out bool curMono, out bool curBg, out bool curAmb, out var curSample);
            if (forceToMono.HasValue) curMono = forceToMono.Value;
            if (loadInBackground.HasValue) curBg = loadInBackground.Value;
            if (ambisonic.HasValue) curAmb = ambisonic.Value;
            if (loadType.HasValue) curSample.loadType = loadType.Value;
            if (compressionFormat.HasValue) curSample.compressionFormat = compressionFormat.Value;
            if (sampleRateSetting.HasValue) curSample.sampleRateSetting = sampleRateSetting.Value;
            if (quality.HasValue) curSample.quality = quality.Value;
            if (sampleRateOverride.HasValue) curSample.sampleRateOverride = (uint)sampleRateOverride.Value;
            if (preloadAudioData.HasValue) curSample.preloadAudioData = preloadAudioData.Value;
            if (conversionMode.HasValue) curSample.conversionMode = conversionMode.Value;

            WriteAudioMetaToDisk(path, guid, curMono, curBg, curAmb, curSample);

            var diskRes = BuildAudioImportResponse(path, guid, curMono, curBg, curAmb, curSample, clip: null);
            diskRes["saved"] = true;
            diskRes["reimported"] = false;
            return diskRes;
        }

        static T? ResolveAudioSampleEnum<T>(JsonElement root, JsonElement? nested, string name) where T : struct, Enum
        {
            T? topVal = ParseOptionalEnumArg<T>(root, name);
            T? nestedVal = nested.HasValue ? ParseOptionalEnumArg<T>(nested.Value, name) : null;
            if (topVal.HasValue && nestedVal.HasValue && !topVal.Value.Equals(nestedVal.Value))
                throw new McpError("invalid_argument", $"Conflicting values for '{name}' at top-level and inside 'defaultSampleSettings'.");
            return topVal ?? nestedVal;
        }

        static float? ResolveAudioSampleFloat(JsonElement root, JsonElement? nested, string name)
        {
            float? topVal = GetFloat(root, name);
            float? nestedVal = nested.HasValue ? GetFloat(nested.Value, name) : null;
            if (topVal.HasValue && nestedVal.HasValue && MathF.Abs(topVal.Value - nestedVal.Value) > 1e-6f)
                throw new McpError("invalid_argument", $"Conflicting values for '{name}' at top-level and inside 'defaultSampleSettings'.");
            return topVal ?? nestedVal;
        }

        static int? ResolveAudioSampleInt(JsonElement root, JsonElement? nested, string name)
        {
            int? topVal = GetInt(root, name);
            int? nestedVal = nested.HasValue ? GetInt(nested.Value, name) : null;
            if (topVal.HasValue && nestedVal.HasValue && topVal.Value != nestedVal.Value)
                throw new McpError("invalid_argument", $"Conflicting values for '{name}' at top-level and inside 'defaultSampleSettings'.");
            return topVal ?? nestedVal;
        }

        static bool? ResolveAudioSampleBool(JsonElement root, JsonElement? nested, string name)
        {
            bool? topVal = GetBool(root, name);
            bool? nestedVal = nested.HasValue ? GetBool(nested.Value, name) : null;
            if (topVal.HasValue && nestedVal.HasValue && topVal.Value != nestedVal.Value)
                throw new McpError("invalid_argument", $"Conflicting values for '{name}' at top-level and inside 'defaultSampleSettings'.");
            return topVal ?? nestedVal;
        }

        static void ReadAudioMetaFromDisk(
            string assetPath,
            out string guid,
            out bool forceToMono,
            out bool loadInBackground,
            out bool ambisonic,
            out AudioImporterSampleSettings sampleSettings)
        {
            if (string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                throw new McpError("invalid_operation", "Project path is not set.");
            string fullAsset = Path.Combine(ProjectInfo.ProjectPath, assetPath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(fullAsset))
                throw new McpError("not_found", $"Audio asset '{assetPath}' was not found.");
            if (!IsSupportedAudioExtension(assetPath))
                throw new McpError("type_mismatch", $"Asset '{assetPath}' is not a supported audio clip file.");

            string metaPath = fullAsset + ".meta";
            guid = "";
            forceToMono = false;
            loadInBackground = false;
            ambisonic = false;
            sampleSettings = new AudioImporterSampleSettings
            {
                loadType = AudioClipLoadType.DecompressOnLoad,
                sampleRateSetting = AudioSampleRateSetting.PreserveSampleRate,
                sampleRateOverride = 44100,
                compressionFormat = AudioCompressionFormat.Vorbis,
                quality = 1f,
                conversionMode = 0,
                preloadAudioData = true,
            };

            if (!File.Exists(metaPath)) return;
            var top = UnityYamlText.ParseTopLevel(File.ReadAllText(metaPath));
            guid = top.Get("guid")?.Text ?? "";
            var sec = top.Get("AudioImporter");
            if (sec == null || sec.Kind != YKind.Map) return;
            var node = sec.ToNode();
            forceToMono = node.Bool("forceToMono", false);
            loadInBackground = node.Bool("loadInBackground", false);
            ambisonic = node.Bool("ambisonic", false);
            var ds = node.Get("defaultSettings");
            if (ds != null && ds.Kind == YKind.Map)
            {
                sampleSettings.loadType = (AudioClipLoadType)ds.Int("loadType", 0);
                sampleSettings.sampleRateSetting = (AudioSampleRateSetting)ds.Int("sampleRateSetting", 0);
                sampleSettings.sampleRateOverride = (uint)Math.Max(1, ds.Int("sampleRateOverride", 44100));
                sampleSettings.compressionFormat = (AudioCompressionFormat)ds.Int("compressionFormat", 1);
                sampleSettings.quality = ds.Float("quality", 1f);
                sampleSettings.conversionMode = ds.Int("conversionMode", 0);
                sampleSettings.preloadAudioData = ds.Bool("preloadAudioData", true);
            }
        }

        static void WriteAudioMetaToDisk(
            string assetPath,
            string guid,
            bool forceToMono,
            bool loadInBackground,
            bool ambisonic,
            AudioImporterSampleSettings sample)
        {
            string fullAsset = Path.Combine(ProjectInfo.ProjectPath, assetPath.Replace('/', Path.DirectorySeparatorChar));
            string metaPath = fullAsset + ".meta";
            if (string.IsNullOrEmpty(guid))
                guid = Guid.NewGuid().ToString("N");

            YText root;
            if (File.Exists(metaPath))
            {
                root = UnityYamlText.ParseTopLevel(File.ReadAllText(metaPath));
            }
            else
            {
                root = YText.Map();
                root.Add("fileFormatVersion", YText.Scalar("2"));
                root.Add("guid", YText.Scalar(guid));
            }

            var sec = root.Get("AudioImporter");
            if (sec == null || sec.Kind != YKind.Map)
            {
                sec = YText.Map();
                sec.Add("externalObjects", new YText { Kind = YKind.Map, Flow = true });
                sec.Add("serializedVersion", YText.Scalar("8"));
                sec.Add("defaultSettings", YText.Map());
                sec.Add("platformSettingOverrides", new YText { Kind = YKind.Map, Flow = true });
                sec.Add("forceToMono", YText.Scalar("0"));
                sec.Add("normalize", YText.Scalar("1"));
                sec.Add("loadInBackground", YText.Scalar("0"));
                sec.Add("ambisonic", YText.Scalar("0"));
                sec.Add("3D", YText.Scalar("1"));
                sec.Add("userData", YText.Scalar(""));
                sec.Add("assetBundleName", YText.Scalar(""));
                sec.Add("assetBundleVariant", YText.Scalar(""));
                root.Set("AudioImporter", sec);
            }

            var ds = sec.Get("defaultSettings");
            if (ds == null || ds.Kind != YKind.Map)
            {
                ds = YText.Map();
                sec.Set("defaultSettings", ds);
            }
            if (ds.Get("serializedVersion") == null)
                ds.Set("serializedVersion", YText.Scalar("2"));
            ds.Set("loadType", YText.Scalar(((int)sample.loadType).ToString(CultureInfo.InvariantCulture)));
            ds.Set("sampleRateSetting", YText.Scalar(((int)sample.sampleRateSetting).ToString(CultureInfo.InvariantCulture)));
            ds.Set("sampleRateOverride", YText.Scalar(sample.sampleRateOverride.ToString(CultureInfo.InvariantCulture)));
            ds.Set("compressionFormat", YText.Scalar(((int)sample.compressionFormat).ToString(CultureInfo.InvariantCulture)));
            ds.Set("quality", YText.Scalar(FormatPhysicsFloat(sample.quality)));
            ds.Set("conversionMode", YText.Scalar(sample.conversionMode.ToString(CultureInfo.InvariantCulture)));
            ds.Set("preloadAudioData", YText.Scalar(sample.preloadAudioData ? "1" : "0"));

            sec.Set("forceToMono", YText.Scalar(forceToMono ? "1" : "0"));
            sec.Set("loadInBackground", YText.Scalar(loadInBackground ? "1" : "0"));
            sec.Set("ambisonic", YText.Scalar(ambisonic ? "1" : "0"));

            File.WriteAllText(metaPath, UnityYamlText.WriteTopLevel(root));
        }

        static JsonObject BuildAudioImportResponse(
            string assetPath,
            string guid,
            bool forceToMono,
            bool loadInBackground,
            bool ambisonic,
            AudioImporterSampleSettings sample,
            AudioClip clip)
        {
            var resp = new JsonObject
            {
                ["assetPath"] = assetPath,
                ["guid"] = guid,
                ["importerType"] = "UnityEditor.AudioImporter",
                ["forceToMono"] = forceToMono,
                ["loadInBackground"] = loadInBackground,
                ["ambisonic"] = ambisonic,
                ["defaultSampleSettings"] = new JsonObject
                {
                    ["loadType"] = sample.loadType.ToString(),
                    ["compressionFormat"] = sample.compressionFormat.ToString(),
                    ["quality"] = SafeFiniteFloat(sample.quality),
                    ["sampleRateSetting"] = sample.sampleRateSetting.ToString(),
                    ["sampleRateOverride"] = sample.sampleRateOverride,
                    ["preloadAudioData"] = sample.preloadAudioData,
                    ["conversionMode"] = sample.conversionMode,
                },
            };

            if (clip != null)
            {
                resp["clipMetadata"] = new JsonObject
                {
                    ["length"] = SafeFiniteFloat(clip.length),
                    ["frequency"] = clip.frequency,
                    ["channels"] = clip.channels,
                    ["samples"] = clip.samples,
                };
            }

            return resp;
        }
    }
}
