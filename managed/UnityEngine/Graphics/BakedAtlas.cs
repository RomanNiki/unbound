using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Unbound.Runtime;

namespace UnityEngine
{
    /// <summary>
    /// The first parts of Unbound's own baker of baked lightmaps (Q677): where a bake in Edit mode
    /// (Lightmapping.Bake) puts each renderer of a scene whose Lighting Settings have Baked Global
    /// Illumination on, laid out natively as the Unity 6000.0.71f1 Editor lays out its baked
    /// lightmaps (tests/projects/bakedatlas): which lightmap, its lightmap scale and offset, and
    /// each lightmap's size. The bake does not make the lightmaps yet, so it gives renderers
    /// nothing (they keep what they had; said once per scene by the bake) and writes the layout
    /// to <c>Library/Unbound/BakedGI/&lt;scene GUID&gt;/atlas.json</c> for the next parts, the
    /// renderers in the order the Editor's bake numbers them. The native side also rasterizes
    /// each lightmap's texels and gathers the direct light of the scene's baked lights
    /// (<see cref="Lights"/>) as the Editor does (tests/projects/bakedbuffers), so far only to
    /// write them out where <c>UNBOUND_BAKED_GI_BUFFERS</c> names a folder.
    /// <para>The renderers laid out are those the Editor bakes: enabled MeshRenderers of
    /// active GameObjects with Contribute Global Illumination, made from the scene file, whose
    /// meshes have normals (the others are left out, said as the Editor says it). Those lit
    /// by light probes (Receive Global Illumination) go after the others into atlases of their own
    /// that are no lightmaps. A renderer that cannot be laid out (no mesh, a
    /// submesh that is not triangles) is left out and named; Lightmap Parameters that cannot be
    /// read, a built-in one other than Default-Medium, and a
    /// lightmapped Terrain, and lightmap UVs that span no area (a mesh without UVs) or are not
    /// numbers leave the scene without a layout (said once). A renderer with Scale In Lightmap 0
    /// takes its place in the layout without a lightmap (index 0xFFFE). A layout an earlier bake
    /// wrote is removed first.</para>
    /// </summary>
    internal static class BakedAtlas
    {
        const uint ContributeGI = 1;
        const long DefaultParametersFileId = 15204;
        const string BuiltinExtraGuid = "0000000000000000f000000000000000";

        static readonly HashSet<string> s_Warned = new HashSet<string>();

        static void Warn(string key, string message)
        {
            if (s_Warned.Add(key)) Debug.LogWarning("Unbound: " + message);
        }

        /// <summary>The fields of Lightmap Parameters that keep baked atlases apart.</summary>
        struct Parameters
        {
            internal float BackFaceTolerance, Pushoff;
            internal int AntiAliasingSamples, BakedLightmapTag, MaxLightmapCount;

            internal static Parameters DefaultMedium => new Parameters
            {
                BackFaceTolerance = 0.9f, AntiAliasingSamples = 2, Pushoff = 0.0001f, BakedLightmapTag = -1, MaxLightmapCount = 0,
            };
        }

        static readonly Dictionary<(string, long), Parameters?> s_Parameters = new Dictionary<(string, long), Parameters?>();

        /// <summary>A renderer's Lightmap Parameters (its own, else the scene's, else the built-in
        /// Default-Medium), or null with why they cannot be taken.</summary>
        static Parameters? ParametersOf(ObjectRef reference, LightingSettings settings, out string why)
        {
            why = null;
            if (reference.IsNull) reference = settings.DefaultLightmapParameters;
            if (reference.IsNull || (reference.Guid == BuiltinExtraGuid && reference.FileId == DefaultParametersFileId))
                return Parameters.DefaultMedium;
            if (reference.Guid == BuiltinExtraGuid)
            {
                why = "built-in Lightmap Parameters other than Default-Medium (not measured)";
                return null;
            }
            var key = (reference.Guid, reference.FileId);
            if (!s_Parameters.TryGetValue(key, out var read))
            {
                try
                {
                    foreach (var doc in Native.LoadDocuments(reference.Guid))
                    {
                        if (doc.ClassId != 1113 || doc.FileId != reference.FileId) continue;
                        var b = doc.Body;
                        read = new Parameters
                        {
                            BackFaceTolerance = b.Float("backFaceTolerance", 0.9f),
                            AntiAliasingSamples = b.Int("antiAliasingSamples", 2),
                            Pushoff = b.Float("pushoff", 0.0001f),
                            BakedLightmapTag = b.Int("bakedLightmapTag", -1),
                            MaxLightmapCount = b.Int("limitLightmapCount", 0) != 0 ? Math.Max(1, b.Int("maxLightmapCount", 1)) : 0,
                        };
                    }
                }
                catch (Exception) { read = null; }
                s_Parameters[key] = read;
            }
            if (read == null) why = "Lightmap Parameters that cannot be read";
            else if (read.Value.MaxLightmapCount != 0 && !Compat.BakeFilesMeasured)
            {
                why = "Lightmap Parameters with Limit Lightmap Count (measured only for Unity 6000.0)";
                return null;
            }
            return read;
        }

        /// <summary>Each renderer of the scene's active, enabled LOD Groups: its group index and
        /// the 8-bit mask of LOD levels (bits 0..8) that list it. A disabled or inactive LOD Group
        /// leaves its renderers outside any group, like the Editor; unmeasured combinations (more
        /// than 8 levels, a renderer in multiple active LOD Groups, a renderer shared across
        /// <summary>Per-renderer unmeasured LOD Group conditions collected by
        /// <see cref="LodMemberships"/> and emitted only for renderers that actually enter the
        /// baked lightmap layout (enabled, active, Contribute GI MeshRenderers).</summary>
        internal sealed class LodNotices
        {
            public readonly HashSet<Renderer> InactiveRefs = new HashSet<Renderer>();
            public readonly Dictionary<Renderer, (string GroupName, int LevelCount)> OverEightLevels = new Dictionary<Renderer, (string, int)>();
            public readonly HashSet<Renderer> MultiGroup = new HashSet<Renderer>();
            public readonly HashSet<Renderer> SharedLower = new HashSet<Renderer>();
        }

        /// <summary>The active LOD Group membership of each renderer in a scene file, ordered
        /// deterministically by the <see cref="LODGroup"/>'s scene file ID: the group index and
        /// the 8-bit level mask (bit <c>k</c> set when the renderer is listed at LOD level
        /// <c>k</c>). Disabled LOD Groups and inactive GameObjects are excluded; unmeasured
        /// conditions (more than 8 levels, a renderer listed by more than one active LOD Group,
        /// multiple lower LOD levels without LOD 0, or an inactive LOD Group referencing a
        /// renderer) are recorded into <paramref name="notices"/> so <see cref="Lay"/> emits
        /// <see cref="Approximated"/> only for baked renderers.</summary>
        internal static Dictionary<Renderer, (uint Group, byte Mask)> LodMemberships(LoadedFile file, LodNotices notices = null)
        {
            var groups = new List<(LODGroup Group, long FileId)>();
            foreach (var pair in file.Objects)
            {
                if (pair.Value is not LODGroup group || group == null || !group.enabled) continue;
                if (!group.gameObject.activeInHierarchy)
                {
                    if (notices != null)
                        foreach (var lod in group.GetLODs())
                            if (lod.renderers != null)
                                foreach (var r in lod.renderers)
                                    if (r != null) notices.InactiveRefs.Add(r);
                    continue;
                }
                groups.Add((group, pair.Key));
            }
            groups.Sort((a, b) => a.FileId.CompareTo(b.FileId));
            var memberships = new Dictionary<Renderer, (uint Group, byte Mask)>();
            uint groupId = 0;
            foreach (var (group, _) in groups)
            {
                var lods = group.GetLODs();
                if (lods.Length > 8 && notices != null)
                {
                    for (int level = 0; level < lods.Length; level++)
                    {
                        var renderers = lods[level].renderers;
                        if (renderers == null) continue;
                        foreach (var r in renderers)
                            if (r != null && !notices.OverEightLevels.ContainsKey(r))
                                notices.OverEightLevels[r] = (group.name, lods.Length);
                    }
                }
                int count = Math.Min(lods.Length, 8);
                bool any = false;
                for (int level = 0; level < count; level++)
                {
                    var renderers = lods[level].renderers;
                    if (renderers == null) continue;
                    foreach (var r in renderers)
                    {
                        if (r == null) continue;
                        byte bit = (byte)(1 << level);
                        if (memberships.TryGetValue(r, out var known))
                        {
                            if (known.Group == groupId)
                            {
                                memberships[r] = (groupId, (byte)(known.Mask | bit));
                                any = true;
                            }
                            else
                            {
                                notices?.MultiGroup.Add(r);
                            }
                        }
                        else
                        {
                            memberships[r] = (groupId, bit);
                            any = true;
                        }
                    }
                }
                if (any) groupId++;
            }
            if (notices != null)
            {
                foreach (var pair in memberships)
                {
                    byte mask = pair.Value.Mask;
                    if ((mask & 1) == 0 && (mask & (mask - 1)) != 0)
                        notices.SharedLower.Add(pair.Key);
                }
            }
            return memberships;
        }

        /// <summary>The scene's MeshRenderers made from its file, by their file IDs (the bake puts
        /// them in the order of the Editor's bake natively).</summary>
        static List<(MeshRenderer Renderer, long FileId)> FromFile(LoadedFile file)
        {
            var found = new List<(MeshRenderer, long)>();
            foreach (var pair in file.Objects)
                if (pair.Value is MeshRenderer r) found.Add((r, pair.Key));
            found.Sort((a, b) => a.Item2.CompareTo(b.Item2));
            return found;
        }

        /// <summary>Reads the native bake's answer for the renderers sent (their paths and file IDs
        /// in the order sent): the lightmaps' sizes into <paramref name="lightmaps"/>, and the
        /// bake's renderers in its order, each with its lightmap and scale and offset. A mesh
        /// without normals is left out of the bake, which is said as the Editor says it, once a
        /// bake (tests/projects/bakedbuffers Bare).</summary>
        internal static List<object> Read(string answer, IReadOnlyList<(string Path, long FileId)> sent, List<int[]> lightmaps)
        {
            var root = JsonDocument.Parse(answer).RootElement;
            if (root.GetProperty("invalidNormals").GetBoolean())
                Debug.LogWarning("Some meshes have invalid normals and will be ignored by the Global Illumination system.");
            foreach (var size in root.GetProperty("lightmaps").EnumerateArray())
                lightmaps.Add(new[] { size[0].GetInt32(), size[1].GetInt32() });
            var entries = new List<object>();
            foreach (var (path, fileId, lightmap, scaleOffset) in Placed(root, sent))
                entries.Add(new { path, fileId, lightmap, scaleOffset });
            return entries;
        }

        /// <summary>The bake's renderers in its order (of those sent: their paths and file IDs),
        /// each with its lightmap and scale and offset, from the native bake's answer.</summary>
        internal static List<(string Path, long FileId, int Lightmap, float[] ScaleOffset)> Placed(JsonElement root, IReadOnlyList<(string Path, long FileId)> sent)
        {
            var placements = root.GetProperty("placements");
            if (placements.GetArrayLength() != sent.Count) throw new InvalidOperationException($"{placements.GetArrayLength()} placements for {sent.Count} renderers");
            var placed = new List<(string, long, int, float[])>();
            foreach (var which in root.GetProperty("order").EnumerateArray())
            {
                var (path, fileId) = sent[which.GetInt32()];
                var p = placements[which.GetInt32()];
                var st = p.GetProperty("scaleOffset");
                placed.Add((path, fileId, p.GetProperty("lightmap").GetInt32(),
                    new[] { st[0].GetSingle(), st[1].GetSingle(), st[2].GetSingle(), st[3].GetSingle() }));
            }
            return placed;
        }

        /// <summary>The folder the bake's texel buffers are written to, when set
        /// (tests/projects/bakedbuffers).</summary>
        const string BuffersVariable = "UNBOUND_BAKED_GI_BUFFERS";

        /// <summary>The side of the faces of the sky a bake takes
        /// (tests/projects/bakedbuffers sky).</summary>
        const int SkyFaceSize = 128;

        /// <summary>Where a Unity installation keeps the blue noise data its bakes sample with.</summary>
        const string BlueNoiseData = "Resources/GI/SamplingData/bluenoisedata";

        /// <summary>A material's emission is baked when its flags have it emit for baked or
        /// for realtime lighting, unless they say it is black (measured: a material with
        /// RealtimeEmissive alone lights the baked lightmaps too, one with neither flag does
        /// not, tests/projects/bakedbuffers Glow; one with both an emissive flag and
        /// EmissiveIsBlack is not measured).</summary>
        internal static bool Emits(Material material) =>
            (material.globalIlluminationFlags & MaterialGlobalIlluminationFlags.AnyEmissive) != 0
            && (material.globalIlluminationFlags & MaterialGlobalIlluminationFlags.EmissiveIsBlack) == 0;

        static readonly Func<Material, bool> s_Emits = Emits;

        static readonly Action<string, string> s_Warn = Approximated;

        /// <summary>The sky a bake takes: the ambient source's six faces of
        /// <see cref="SkyFaceSize"/> texels a side, black where the environment's light goes to
        /// the realtime lightmaps instead (Realtime Global Illumination on, and
        /// LightingSettings.realtimeEnvironmentLighting: matches the Unity 6000.0.71f1 Editor,
        /// tests/projects/bakedbuffers SkyRealtime, SkyRealtimeBaked).</summary>
        internal static float[] SkyOf(LightingSettings settings) =>
            settings.realtimeEnvironmentLighting
                ? new float[6 * SkyFaceSize * SkyFaceSize * 3]
                : RealtimeGI.SkyFaces(SkyFaceSize);

        /// <summary>What the bake's material images draw a submesh whose material slot is empty
        /// with: white as Default-Material draws it (matches the Unity 6000.0.71f1 Editor in the
        /// built-in render pipeline, tests/projects/bakedbuffers SpareEmpty; a project with a
        /// render pipeline asset is not measured). The submesh stops no ray all the same.</summary>
        internal static Material EmptySlotMaterial() =>
            BuiltinShaders.Resolve(BuiltinShaders.ExtraGuid, BuiltinShaders.DefaultMaterialFileId) as Material;

        /// <summary>
        /// What the bake's indirect light is made with: the Lighting Settings' Indirect Samples
        /// and bounces, the installation's blue noise data, and each renderer's albedo and
        /// emission images, drawn by its materials' meta passes over the bounds of its lightmap
        /// UVs at the size the layout (<paramref name="layout"/>, the bake's answer) gives it.
        /// Null, said, where they cannot be made: the direct light is baked alone.
        /// </summary>
        static object Indirect(string path, LightingSettings settings, List<(MeshRenderer renderer, long fileId)> placed, string layout, Native.BinaryBlobWriter blob)
        {
            string blueNoise = Path.Combine(EditorHooks.Current.ApplicationContentsPath ?? "", BlueNoiseData);
            if (!File.Exists(blueNoise))
            {
                Approximated("bluenoise:" + path, $"{path}: the Unity installation has no {BlueNoiseData} ({blueNoise}); Unbound's bake (Lightmapping.Bake) makes no indirect light without it.");
                return null;
            }
            var placements = JsonDocument.Parse(layout).RootElement.GetProperty("placements");
            if (placements.GetArrayLength() != placed.Count) throw new InvalidOperationException($"{placements.GetArrayLength()} placements for {placed.Count} renderers");
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            var materials = new List<object>();
            var withUVs = new Dictionary<Mesh, Mesh>();
            try
            {
                for (int i = 0; i < placed.Count; i++)
                {
                    var renderer = placed[i].renderer;
                    var p = placements[i];
                    // A renderer the bake leaves out (a mesh without normals) has no images.
                    int width = 1, height = 1;
                    var scaleOffset = new Vector4(1f, 1f, 0f, 0f);
                    if (p.ValueKind == JsonValueKind.Object)
                    {
                        width = p.GetProperty("image")[0].GetInt32();
                        height = p.GetProperty("image")[1].GetInt32();
                        var st = p.GetProperty("imageScaleOffset");
                        scaleOffset = new Vector4(st[0].GetSingle(), st[1].GetSingle(), st[2].GetSingle(), st[3].GetSingle());
                    }
                    var mesh = BakedUVs(renderer.RealtimeGIMesh(), withUVs);
                    var albedo = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, linear ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                    var emission = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                    try
                    {
                        foreach (var (target, emissive) in new[] { (albedo, false), (emission, true) })
                            GIMaterialImages.Draw(target, width, height, emissive, linear, settings.albedoBoost, realtimeUVs: false,
                                () => GIMaterialImages.DrawRenderer(renderer, mesh, scaleOffset, emissive, s_Emits, "the bake of baked lightmaps", s_Warn, EmptySlotMaterial()));
                        var albedoBytes = Native.ReadPixels(albedo.EnsureCreated(), 0, 0, width, height, false);
                        var emissionBytes = Native.ReadPixels(emission.EnsureCreated(), 0, 0, width, height, true);
                        if (albedoBytes == null || emissionBytes == null)
                        {
                            Approximated("headless:" + path, $"{path}: Unbound's bake (Lightmapping.Bake) needs a GPU for its materials' meta passes; it makes no indirect light without one.");
                            return null;
                        }
                        var shared = renderer.sharedMaterials;
                        var doubleSided = new bool[shared.Length];
                        for (int k = 0; k < shared.Length; k++) doubleSided[k] = shared[k] != null && shared[k].doubleSidedGI;
                        materials.Add(new
                        {
                            albedo = new { width, height, data = blob != null ? blob.AddBytes(albedoBytes) : (object)Convert.ToBase64String(albedoBytes) },
                            emissive = new { width, height, data = blob != null ? blob.AddBytes(emissionBytes) : (object)Convert.ToBase64String(emissionBytes) },
                            doubleSided,
                        });
                    }
                    finally
                    {
                        RenderTexture.ReleaseTemporary(albedo);
                        RenderTexture.ReleaseTemporary(emission);
                    }
                }
            }
            finally
            {
                foreach (var copy in withUVs.Values)
                    if (copy != null) Object.DestroyImmediate(copy);
            }
            var sky = SkyOf(settings);
            // (Ambient occlusion without bounces: the texels' rays are sent, measured under a
            // black sky; whether the sky's light then reaches the texels is not.)
            if (settings.ao && settings.maxBounces == 0 && Array.Exists(sky, v => v != 0f))
                Approximated("ao-nobounce-sky:" + path, $"{path}: ambient occlusion without bounces under a sky with light is not measured yet in Unbound's bake (Lightmapping.Bake).");
            object skyFaces = blob != null
                ? blob.AddValues<float>(sky)
                : Convert.ToBase64String(System.Runtime.InteropServices.MemoryMarshal.AsBytes(sky.AsSpan()));
            return new
            {
                samples = settings.indirectSampleCount,
                maxBounces = settings.maxBounces,
                minBounces = Math.Min(settings.minBounces, settings.maxBounces),
                aoMaxDistance = settings.aoMaxDistance,
                blueNoise,
                materials,
                environment = new
                {
                    samples = settings.environmentSampleCount,
                    importanceSampling = settings.environmentImportanceSampling,
                    side = SkyFaceSize,
                    faces = skyFaces,
                },
            };
        }

        /// <summary>The mesh a renderer's material images are drawn with: its own, or for a mesh
        /// without lightmap UVs a copy that has its UVs as them (the bake lays such a mesh out by
        /// its UVs).</summary>
        internal static Mesh BakedUVs(Mesh mesh, Dictionary<Mesh, Mesh> copies)
        {
            if (mesh == null) return null;
            using (Mesh.EngineReads())
            {
                if (mesh.uv2.Length == mesh.vertexCount) return mesh;
                if (!copies.TryGetValue(mesh, out var copy))
                {
                    copy = Object.Instantiate(mesh);
                    copy.hideFlags = HideFlags.HideAndDontSave;
                    copy.uv2 = mesh.uv;
                    copies[mesh] = copy;
                }
                return copy;
            }
        }

        static string LayoutPath(string guid) => ProjectInfo.UnboundPath("BakedGI", guid, "atlas.json");

        /// <summary>Removes the layout an earlier bake of the scene wrote.</summary>
        static void Forget(string path, string guid)
        {
            if (string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return;
            try
            {
                var file = LayoutPath(guid);
                if (File.Exists(file)) File.Delete(file);
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                Warn("forget:" + path, $"{path}: Unbound could not remove the layout of an earlier bake of its baked lightmaps: {e.Message}");
            }
        }

        /// <summary>The scene's light probes the bake lights: each enabled Light Probe Group of an
        /// active GameObject, with its file ID and its points in world space, as three numbers
        /// each.</summary>
        internal static List<object> Probes(LoadedFile file)
        {
            var groups = new List<object>();
            foreach (var pair in file.Objects)
            {
                if (!LightProbeGroup.TakenByBake(pair.Value, out var group)) continue;
                var world = group.WorldProbePositions();
                var points = new float[world.Length * 3];
                for (int i = 0; i < world.Length; i++)
                {
                    points[3 * i] = world[i].x;
                    points[3 * i + 1] = world[i].y;
                    points[3 * i + 2] = world[i].z;
                }
                groups.Add(new { fileId = pair.Key, points, dering = group.dering });
            }
            return groups;
        }

        /// <summary>Whether a scene's component takes part in a bake of its baked lightmaps (as the
        /// bake reads them from the scene file): an enabled, active Mesh Renderer contributing to
        /// global illumination, an enabled, active baked or mixed light, a LOD Group, a Terrain or
        /// a Light Probe Group.</summary>
        internal static bool TakenByBake(Component component) => component switch
        {
            MeshRenderer r => r.enabled && r.gameObject.activeInHierarchy && (r.gameObject.m_StaticEditorFlags & ContributeGI) != 0,
            Light l => l.enabled && l.gameObject.activeInHierarchy && l.lightmapBakeType != LightmapBakeType.Realtime,
            LODGroup or Terrain or LightProbeGroup => true,
            _ => false,
        };

        /// <summary>Why a bake's lightmaps (and its lighting data) are not written, or null: a
        /// renderer or light of a prefab instance (how the lighting data names it is not
        /// measured: its IDs combine the instance's and the prefab's), part of their light left
        /// out or approximated (said), no indirect light made, a light whose baking output is
        /// not measured (a mixed light without shadows in the Subtractive Lighting Mode).</summary>
        internal static string ImagesRefused(bool prefabs, bool approximated, bool indirectMade, bool lightsMeasured) =>
            prefabs ? "a baked renderer or light of a prefab instance: how the lighting data names it is not measured"
            : approximated || !indirectMade ? "it did not make all of the lightmaps' light (said)"
            : !lightsMeasured ? "a mixed light without shadows in the Subtractive Lighting Mode: what the lighting data keeps of it is not measured"
            : null;

        /// <summary>Whether the bake under way leaves out or approximates part of its light (a
        /// light it does not bake as the Editor does, the indirect light it cannot make): its
        /// lightmaps are then not written into the project.</summary>
        static bool s_Approximated;

        /// <summary>Says once that the bake leaves out or approximates part of its light.</summary>
        internal static void Approximated(string key, string message)
        {
            s_Approximated = true;
            Warn(key, message);
        }

        internal static bool LastApproximated => s_Approximated;
        internal static void ClearApproximated() => s_Approximated = false;

        internal static bool HasEmptySubmeshSlot(Material[] slots, int subMeshCount)
        {
            if (slots == null || slots.Length < subMeshCount) return true;
            for (int k = 0; k < subMeshCount; k++)
                if (slots[k] == null) return true;
            return false;
        }

        internal static bool CheckEmptySlotsForRenderPipeline(string path, long fileId, string rendererName, Material[] slots, int subMeshCount, Action<string, string> warn)
        {
            if (UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline == null || !HasEmptySubmeshSlot(slots, subMeshCount))
                return false;
            warn("empty-slot-rp:" + path + fileId, $"{path}: '{rendererName}' has an empty material slot with a render pipeline asset, which Unbound's bake (Lightmapping.Bake) has not measured yet.");
            return true;
        }

        internal readonly struct ExtractedLight
        {
            internal readonly object Json;
            internal readonly int Kind;
            internal readonly int Mode;
            internal readonly Vector3 Position;
            internal readonly Vector3 Forward;
            internal readonly float Range;
            internal readonly float SpotAngle;
            internal readonly float Luminance;

            internal ExtractedLight(object json, int kind, int mode, Vector3 position, Vector3 forward, float range, float spotAngle, float luminance)
            {
                Json = json;
                Kind = kind;
                Mode = mode;
                Position = position;
                Forward = forward;
                Range = range;
                SpotAngle = spotAngle;
                Luminance = luminance;
            }
        }

        internal static (uint? Group, int Mask) LodBakeFields(bool inLod, (uint Group, byte Mask) lod) =>
            inLod && Compat.BakedGiLodMeasured ? ((uint?)lod.Group, (int)lod.Mask) : (null, 0);

        /// <summary>Extracts baked/mixed lights for lightmap or LightTransport probe baking. When
        /// a render pipeline has registered a
        /// <see cref="UnityEngine.Experimental.GlobalIllumination.Lightmapping.RequestLightsDelegate"/>,
        /// lights are converted through that delegate. Unsupported or unmeasured cases invoke
        /// <paramref name="warn"/> (and are skipped when <paramref name="skipUnmeasured"/> is true).</summary>
        internal static List<ExtractedLight> ExtractLights(IReadOnlyList<(long FileId, Light Light)> active, string path,
            Action<string, string> warn, bool skipUnmeasured, bool renderPipeline, bool cookies = true, Native.BinaryBlobWriter blob = null)
        {
            var lights = new List<ExtractedLight>();
            if (active == null || active.Count == 0) return lights;
            if (UnityEngine.Experimental.GlobalIllumination.Lightmapping.HasCustomDelegate)
            {
                var requests = new Light[active.Count];
                for (int i = 0; i < active.Count; i++) requests[i] = active[i].Light;
                var converted = new Unity.Collections.NativeArray<UnityEngine.Experimental.GlobalIllumination.LightDataGI>(active.Count, Unity.Collections.Allocator.Temp);
                try
                {
                    try
                    {
                        UnityEngine.Experimental.GlobalIllumination.Lightmapping.GetDelegate()(requests, converted);
                    }
                    catch (Exception e)
                    {
                        warn("light-delegate-failed:" + path, $"{path}: the render pipeline's Lightmapping.RequestLightsDelegate failed ({e.Message}); Unbound's bake (Lightmapping.Bake) skips its lights.");
                        return lights;
                    }
                    for (int i = 0; i < active.Count; i++)
                    {
                        var (fileId, light) = active[i];
                        var data = converted[i];
                        if (data.mode == UnityEngine.Experimental.GlobalIllumination.LightMode.Unknown
                            || data.mode == UnityEngine.Experimental.GlobalIllumination.LightMode.Realtime)
                            continue;
                        int kind = data.type switch
                        {
                            UnityEngine.Experimental.GlobalIllumination.LightType.Directional => 0,
                            UnityEngine.Experimental.GlobalIllumination.LightType.Point => 1,
                            UnityEngine.Experimental.GlobalIllumination.LightType.Spot => 2,
                            UnityEngine.Experimental.GlobalIllumination.LightType.Rectangle => 3,
                            UnityEngine.Experimental.GlobalIllumination.LightType.Disc => 4,
                            _ => -1,
                        };
                        if (kind < 0)
                        {
                            warn("light-type:" + path + fileId, $"{path}: '{light.name}' is a {data.type} light, which Unbound's bake (Lightmapping.Bake) does not bake yet.");
                            continue;
                        }
                        bool srpMeasured = Compat.BakeFilesMeasured;
                        if (kind >= 3 && (!srpMeasured || data.mode != UnityEngine.Experimental.GlobalIllumination.LightMode.Baked))
                        {
                            warn("light-area-mode:" + path + fileId, $"{path}: '{light.name}' is a {data.mode} {data.type} light through Lightmapping.RequestLightsDelegate, which Unbound's bake (Lightmapping.Bake) has not measured yet.");
                            if (skipUnmeasured) continue;
                        }
                        if (UnityEngine.Rendering.GraphicsSettings.lightsUseLinearIntensity && kind != 0 && !srpMeasured)
                        {
                            warn("light-linear:" + path, $"{path}: non-directional lights whose intensity multiplies their linear colour (GraphicsSettings.lightsUseLinearIntensity) are not baked by Unbound's bake (Lightmapping.Bake) yet.");
                            if (skipUnmeasured) continue;
                        }
                        int falloff = 0;
                        if (kind != 0)
                        {
                            if (data.falloff == UnityEngine.Experimental.GlobalIllumination.FalloffType.Legacy)
                                falloff = 0;
                            else if (srpMeasured && data.falloff == UnityEngine.Experimental.GlobalIllumination.FalloffType.InverseSquared)
                                falloff = kind < 3 ? 1 : 0;
                            else
                            {
                                warn("light-falloff:" + path, $"{path}: non-directional lights with {data.falloff} falloff from Lightmapping.RequestLightsDelegate are not baked by Unbound's bake (Lightmapping.Bake) yet.");
                                if (skipUnmeasured) continue;
                            }
                        }
                        int angularFalloff = 0;
                        if (kind == 2)
                        {
                            if (data.shape1 == (float)UnityEngine.Experimental.GlobalIllumination.AngularFalloffType.LUT)
                                angularFalloff = 0;
                            else if (srpMeasured && data.shape1 == (float)UnityEngine.Experimental.GlobalIllumination.AngularFalloffType.AnalyticAndInnerAngle)
                                angularFalloff = 1;
                            else
                            {
                                warn("light-angular-falloff:" + path, $"{path}: spot lights with non-LUT angular falloff from Lightmapping.RequestLightsDelegate are not baked by Unbound's bake (Lightmapping.Bake) yet.");
                                if (skipUnmeasured) continue;
                            }
                        }
                        if (renderPipeline && data.mode == UnityEngine.Experimental.GlobalIllumination.LightMode.Mixed && !srpMeasured)
                        {
                            warn("light-rp-mixed:" + path + fileId, $"{path}: '{light.name}' is a Mixed light with a render pipeline asset, which Unbound's bake (Lightmapping.Bake) has not measured yet.");
                            if (skipUnmeasured) continue;
                        }
                        if (UnityEngine.Rendering.GraphicsSettings.lightsUseLinearIntensity && light.useColorTemperature && !srpMeasured)
                        {
                            warn("light-temp:" + path + fileId, $"{path}: '{light.name}' uses color temperature with GraphicsSettings.lightsUseLinearIntensity, which Unbound's bake (Lightmapping.Bake) has not measured yet.");
                            if (skipUnmeasured) continue;
                        }
                        if (light.cookie != null || data.cookieID != 0)
                            warn("light-cookie:" + path + fileId, $"{path}: '{light.name}' has a cookie through a render pipeline's light delegate, which Unbound's bake (Lightmapping.Bake) does not apply yet.");
                        float shadowSize = 0f;
                        if (kind < 3 && data.shape0 > 0f && data.shadow != 0)
                        {
                            if (srpMeasured && light.shadows == LightShadows.Soft)
                                shadowSize = data.shape0;
                            else if (light.shadows == LightShadows.Hard)
                            {
                                warn("light-soft:" + path + fileId, $"{path}: '{light.name}' has hard shadows with a Baked Shadow {(kind == 0 ? "Angle" : "Radius")}, which Unbound's bake (Lightmapping.Bake) has not measured yet.");
                                if (skipUnmeasured) continue;
                            }
                            else
                            {
                                warn("light-soft:" + path + fileId, $"{path}: '{light.name}' has soft baked shadows (its Baked Shadow {(kind == 0 ? "Angle" : "Radius")}), which Unbound's bake (Lightmapping.Bake) bakes hard yet.");
                            }
                        }
                        int mode = data.mode == UnityEngine.Experimental.GlobalIllumination.LightMode.Mixed ? 1 : 2;
                        float di = data.color.intensity, ii = data.indirectColor.intensity;
                        float r = data.color.red * di, g = data.color.green * di, b = data.color.blue * di;
                        float spotAngle = data.coneAngle * Mathf.Rad2Deg;
                        float innerSpotAngle = data.innerConeAngle * Mathf.Rad2Deg;
                        var size = kind == 3 ? new[] { data.shape0, data.shape1 }
                            : kind == 4 ? new[] { data.shape0, 0f }
                            : new[] { 0f, 0f };
                        var json = new
                        {
                            name = HierarchyPath(light.transform),
                            fileId,
                            kind,
                            mode,
                            color = new[] { r, g, b },
                            indirectColor = new[] { data.indirectColor.red * ii, data.indirectColor.green * ii, data.indirectColor.blue * ii },
                            position = new[] { data.position.x, data.position.y, data.position.z },
                            rotation = new[] { data.orientation.x, data.orientation.y, data.orientation.z, data.orientation.w },
                            range = data.range,
                            spotAngle,
                            innerSpotAngle,
                            falloff,
                            angularFalloff,
                            castsShadows = data.shadow != 0,
                            shadowSize,
                            size,
                        };
                        lights.Add(new ExtractedLight(json, kind, mode, data.position, data.orientation * Vector3.forward, data.range, spotAngle,
                            0.30f * r + 0.59f * g + 0.11f * b));
                    }
                    return lights;
                }
                finally
                {
                    converted.Dispose();
                }
            }
            long cookieTexels = 0;
            foreach (var (fileId, light) in active)
            {
                int kind = light.type switch
                {
                    LightType.Directional => 0,
                    LightType.Point => 1,
                    LightType.Spot => 2,
                    LightType.Rectangle => 3,
                    LightType.Disc => 4,
                    _ => -1,
                };
                if (kind < 0)
                {
                    warn("light-type:" + path + fileId, $"{path}: '{light.name}' is a {light.type} light, which Unbound's bake (Lightmapping.Bake) does not bake yet.");
                    continue;
                }
                // With GraphicsSettings.lightsUseLinearIntensity a light's intensity multiplies its
                // linear colour (Light.ScaledColor); its falloff is the same (tests/projects/
                // bakedbuffers Linear*). Color temperature without a RequestLightsDelegate and
                // Mixed lights under a delegate-less render pipeline remain unmeasured.
                if (UnityEngine.Rendering.GraphicsSettings.lightsUseLinearIntensity && light.useColorTemperature)
                {
                    warn("light-temp:" + path + fileId, $"{path}: '{light.name}' uses color temperature with GraphicsSettings.lightsUseLinearIntensity, which Unbound's bake (Lightmapping.Bake) has not measured yet.");
                    if (skipUnmeasured) continue;
                }
                if (renderPipeline && light.lightmapBakeType == LightmapBakeType.Mixed)
                {
                    warn("light-rp-mixed:" + path + fileId, $"{path}: '{light.name}' is a Mixed light with a render pipeline asset, which Unbound's bake (Lightmapping.Bake) has not measured yet.");
                    if (skipUnmeasured) continue;
                }
                object cookie = null;
                if (light.cookie != null && !cookies)
                    warn("light-cookie:" + path + fileId, $"{path}: '{light.name}' has a cookie, which Unbound's integration does not apply: not measured.");
                else if (light.cookie != null)
                    cookie = CookieWithBlob(light, kind, path, fileId, warn, blob);
                // An area light is baked (the Editor offers no other mode); a mixed one is not
                // measured.
                if (kind >= 3 && light.lightmapBakeType != LightmapBakeType.Baked)
                {
                    warn("light-area-mode:" + path + fileId, $"{path}: '{light.name}' is a {light.lightmapBakeType} area light, which Unbound's bake (Lightmapping.Bake) has not measured yet.");
                    if (skipUnmeasured) continue;
                }
                // Soft baked shadows: its Baked Shadow Angle (in radians) or Radius
                // (tests/projects/bakedbuffers Soft*); with hard shadows a size is not measured.
                float shadowSize = kind == 0 ? light.shadowAngle * Mathf.Deg2Rad : light.shadowRadius;
                if (shadowSize > 0f && light.shadows == LightShadows.Hard)
                {
                    warn("light-soft:" + path + fileId, $"{path}: '{light.name}' has hard shadows with a Baked Shadow {(kind == 0 ? "Angle" : "Radius")}, which Unbound's bake (Lightmapping.Bake) has not measured yet.");
                    if (skipUnmeasured) continue;
                }
                var t = light.transform;
                int mode = light.lightmapBakeType == LightmapBakeType.Mixed ? 1 : 2;
                Color direct = light.ScaledColor(light.intensity, linear: true), indirect = light.ScaledColor(light.intensity * light.bounceIntensity, linear: true);
                Vector3 position = t.position;
                Quaternion rotation = t.rotation;
                var json = new
                {
                    name = HierarchyPath(t),
                    fileId,
                    kind,
                    mode,
                    color = new[] { direct.r, direct.g, direct.b },
                    indirectColor = new[] { indirect.r, indirect.g, indirect.b },
                    position = new[] { position.x, position.y, position.z },
                    rotation = new[] { rotation.x, rotation.y, rotation.z, rotation.w },
                    // (An area light's dilated range, as its bake input has it: tests/projects/bakedbuffers
                    // SoftRect, SoftDisc.)
                    range = light.dilatedRange,
                    spotAngle = light.spotAngle,
                    castsShadows = light.shadows != LightShadows.None,
                    shadowSize = kind < 3 && light.shadows == LightShadows.Soft ? shadowSize : 0f,
                    size = new[] { light.areaSize.x, light.areaSize.y },
                    cookie,
                };
                // (Counted for the lights that are baked.)
                if (cookie != null) cookieTexels += (long)light.cookie.width * light.cookie.height * (kind == 1 ? 6 : 1);
                lights.Add(new ExtractedLight(json, kind, mode, position, t.forward, light.range, light.spotAngle,
                    0.30f * direct.r + 0.59f * direct.g + 0.11f * direct.b));
            }
            if (cookieTexels > MeasuredCookieTexels)
                warn("light-cookies-many:" + path, $"{path}: its lights' cookies hold {cookieTexels} texels in all, more than Unbound's bake (Lightmapping.Bake) has measured ({MeasuredCookieTexels}): each is applied at its own size.");
            return lights;
        }

        /// <summary>The texels of a scene's cookies in all that the bake is measured with, each at its
        /// own size (tests/projects/bakedbuffers CookieMany: one of 1024 a side and three of 256).</summary>
        const long MeasuredCookieTexels = 1024L * 1024 + 3 * 256 * 256;

        /// <summary>A light's cookie as the bake takes it (tests/projects/bakedbuffers Cookie*): its
        /// alpha, one byte a texel, rows from the bottom; a point light's cube cookie face after
        /// face; a directional light's Cookie Size; whether it repeats (its wrap mode). Null,
        /// said, where the bake does not apply it here: a cookie of an area light, a texture of
        /// another kind than the light takes (a 2D cookie for a spot or directional light, a cube
        /// for a point light), wrap modes that differ along its two axes.</summary>
        static object Cookie(Light light, int kind, string path, long fileId, Action<string, string> warn) =>
            CookieWithBlob(light, kind, path, fileId, warn, null);

        static object CookieWithBlob(Light light, int kind, string path, long fileId, Action<string, string> warn, Native.BinaryBlobWriter blob)
        {
            byte[] alpha;
            int width, height, slices;
            bool repeat;
            if ((kind == 0 || kind == 2) && light.cookie is Texture2D flat)
            {
                (width, height, slices) = (flat.width, flat.height, 1);
                var texels = flat.EnginePixels32OrNull();
                if (texels == null)
                {
                    warn("light-cookie:" + path + fileId, $"{path}: '{light.name}' has a cookie whose texels Unbound cannot read, which its bake (Lightmapping.Bake) does not apply.");
                    return null;
                }
                alpha = new byte[texels.Length];
                for (int i = 0; i < texels.Length; i++) alpha[i] = texels[i].a;
            }
            else if (kind == 1 && light.cookie is Cubemap cube)
            {
                (width, height, slices) = (cube.width, cube.height, 6);
                var faces = cube.EngineFaces();
                if (faces == null)
                {
                    warn("light-cookie:" + path + fileId, $"{path}: '{light.name}' has a cube cookie whose texels Unbound cannot read, which its bake (Lightmapping.Bake) does not apply.");
                    return null;
                }
                alpha = new byte[width * height * 6];
                for (int face = 0; face < 6; face++)
                    for (int i = 0; i < width * height; i++)
                        alpha[face * width * height + i] = faces[face][i].a;
            }
            else
            {
                warn("light-cookie:" + path + fileId, $"{path}: '{light.name}' has a cookie ({light.cookie.GetType().Name} on a {light.type} light), which Unbound's bake (Lightmapping.Bake) does not apply.");
                return null;
            }
            var texture = light.cookie;
            // (Only a directional light's cookie repeats; the others are clamped to their square
            // or face whatever their wrap mode.)
            if (kind == 0 && (texture.wrapModeU != texture.wrapModeV || (texture.wrapModeU != TextureWrapMode.Repeat && texture.wrapModeU != TextureWrapMode.Clamp)))
            {
                warn("light-cookie:" + path + fileId, $"{path}: '{light.name}' has a cookie wrapped {texture.wrapModeU} and {texture.wrapModeV}, which Unbound's bake (Lightmapping.Bake) has not measured (Repeat or Clamp along both axes): it is not applied.");
                return null;
            }
            repeat = kind == 0 && texture.wrapModeU == TextureWrapMode.Repeat;
            // Its first level, sampled bilinearly whatever its filter, at its own size (mipmaps,
            // Point and Trilinear filters, RGBA32 and Alpha8 up to 1024 a side: tests/projects/
            // bakedbuffers CookieLarge, CookieSunPoint, CookieHuge); a larger or compressed cookie is
            // not measured, said and applied so.
            var format = light.cookie is Texture2D flatTexture ? flatTexture.format : ((Cubemap)light.cookie).format;
            if (width > 1024 || height > 1024 || UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsCompressedFormat(format))
                warn("light-cookie-unmeasured:" + path + fileId, $"{path}: '{light.name}' has a cookie of {width}x{height} {format}, which Unbound's bake (Lightmapping.Bake) has not measured (more than 1024 texels a side, or compressed): its first level is applied as it decodes, sampled bilinearly.");
            return new
            {
                width,
                height,
                slices,
                repeat,
                alpha = blob != null ? blob.AddBytes(alpha) : (object)Convert.ToBase64String(alpha),
                size = light.cookieSize,
            };
        }

        /// <summary>Whether the bake samples a light sample by sample: an area light, or one with
        /// soft baked shadows (a Baked Shadow Radius or Angle).</summary>
        internal static bool IsSampled(Light light) =>
            light.type == LightType.Rectangle || light.type == LightType.Disc
            || ((light.type == LightType.Directional || light.type == LightType.Point || light.type == LightType.Spot)
                && light.shadows == LightShadows.Soft && (light.type == LightType.Directional ? light.shadowAngle : light.shadowRadius) > 0f);

        /// <summary>The scene's lights that take part in a bake: enabled mixed and baked lights of
        /// active GameObjects, made from its file, each with its colour as the bake takes it
        /// (times its intensity, and times its Indirect Multiplier, linear; when a render pipeline
        /// has registered a <see cref="UnityEngine.Experimental.GlobalIllumination.Lightmapping.RequestLightsDelegate"/>,
        /// converted through that delegate); rectangle and disc area lights with their size, soft baked
        /// shadows with their Baked Shadow Radius or Angle. On 6000.0, URP's delegate outputs
        /// (InverseSquared falloff, AnalyticAndInnerAngle spot falloff, linear-intensity color
        /// temperature, Mixed lights, Baked area lights, soft shadows) are baked; said once per scene
        /// and left out or simplified: other custom-delegate falloffs/modes, built-in color temperature
        /// under linear intensity, delegate-less render-pipeline Mixed lights, cookies through a
        /// RequestLightsDelegate or of a kind the light does not take (ignored), a Baked Shadow Radius
        /// or Angle with hard shadows.</summary>
        internal static List<object> Lights(LoadedFile file, string path, int maxBounces = 2, Native.BinaryBlobWriter blob = null)
        {
            var active = new List<(long FileId, Light Light)>();
            foreach (var pair in file.Objects)
            {
                if (!(pair.Value is Light light) || light == null || !light.enabled || !light.gameObject.activeInHierarchy) continue;
                if (light.lightmapBakeType == LightmapBakeType.Realtime) continue;
                active.Add((pair.Key, light));
            }
            var extracted = ExtractLights(active, path, Approximated, skipUnmeasured: true,
                renderPipeline: UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline != null, blob: blob);
            var lights = new List<object>(extracted.Count);
            for (int i = 0; i < extracted.Count; i++) lights.Add(extracted[i].Json);
            // An area light among more point, spot and area lights than a surface of the
            // indirect light tests: which of them a bounce picks, by their power and their place
            // among them, is not measured for area lights. (A path's first surface tests 4, each
            // further one 1 fewer, at least 1: the bake's grid, crates/unbound-gi/src/baked/grid.rs.)
            int nonDirectional = 0;
            bool area = false;
            foreach (var light in extracted)
            {
                if (light.Kind != 0) nonDirectional++;
                if (light.Kind >= 3) area = true;
            }
            int tested = Math.Max(1, 5 - Math.Max(1, maxBounces));
            if (area && maxBounces > 0 && nonDirectional > tested)
                Approximated("light-area-picked:" + path, $"{path}: an area light among more point, spot or area lights than a surface of the indirect light tests ({tested} with Max Bounces {maxBounces}) is picked by Unbound's bake (Lightmapping.Bake) as not measured yet.");
            return lights;
        }

        /// <summary>An array's values as they are in memory (little-endian), in base64: every float
        /// arrives natively as it is.</summary>
        internal static string Encoded<T>(T[] values) where T : unmanaged =>
            Convert.ToBase64String(System.Runtime.InteropServices.MemoryMarshal.AsBytes(new ReadOnlySpan<T>(values ?? Array.Empty<T>())));

        internal static string HierarchyPath(Transform t)
        {
            var parts = new List<string>();
            for (; t != null; t = t.parent) parts.Add(t.name);
            parts.Reverse();
            return string.Join("/", parts);
        }

        /// <summary>Lays out the baked lightmaps of the scene made from <paramref name="file"/> (Lightmapping.Bake in Edit
        /// mode) and writes the layout; nothing when its settings have baked global illumination off or
        /// no renderer of it is lightmapped.</summary>
        internal static BakeResult Lay(LoadedFile file, LightingSettings settings, bool images = false)
        {
            settings ??= EditorHooks.Current.GetDefaultLightingSettings();
            s_Approximated = false;
            string path = file.Path;
            string guid = string.IsNullOrEmpty(file.Guid) && Native.IsReady ? EditorHooks.Current.AssetPathToGUID(path) : file.Guid;
            // The layout of an earlier bake is not this one's, whatever this one makes.
            if (!string.IsNullOrEmpty(guid)) Forget(path, guid);
            if (!settings.bakedGI) return null;
            foreach (var obj in file.Objects.Values)
                if (obj is Terrain terrain && terrain != null && terrain.enabled && terrain.gameObject.activeInHierarchy
                    && (terrain.gameObject.m_StaticEditorFlags & ContributeGI) != 0)
                {
                    Warn("terrain:" + path, $"{path}: '{terrain.name}' is a lightmapped Terrain, which Unbound's layout of the baked lightmaps (Lightmapping.Bake) does not support; it lays out none for the scene.");
                    return null;
                }
            var lodNotices = new LodNotices();
            var lods = LodMemberships(file, lodNotices);
            bool lodMeasured = Compat.BakedGiLodMeasured;
            var renderers = new List<object>();
            var placed = new List<(MeshRenderer renderer, long fileId)>();
            var meshes = new List<object>();
            var meshIndex = new Dictionary<Mesh, int>();
            var blob = new Native.BinaryBlobWriter(Native.HasCallBinary);
            using (Mesh.EngineReads())
            {
                foreach (var (renderer, fileId) in FromFile(file))
                {
                    if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                    // A renderer with Scale In Lightmap 0, and one lit by light probes (in atlases of
                    // its own), is laid out too: it affects the lightmaps but gets none (index
                    // 0xFFFE, set natively).
                    if ((renderer.gameObject.m_StaticEditorFlags & ContributeGI) == 0) continue;
                    var mesh = renderer.GetComponent<MeshFilter>()?.sharedMesh;
                    string left = null;
                    if (mesh == null) left = "it has no mesh";
                    else
                        for (int sub = 0; sub < mesh.subMeshCount && left == null; sub++)
                            if (mesh.GetTopology(sub) != MeshTopology.Triangles) left = $"a submesh of {mesh.GetTopology(sub)} (not supported)";
                    if (left != null)
                    {
                        Warn("left:" + path + fileId, $"{path}: '{renderer.name}' is left out of Unbound's layout of the baked lightmaps (Lightmapping.Bake): {left}.");
                        continue;
                    }
                    if (string.IsNullOrEmpty(guid))
                    {
                        Warn("guid:" + path, $"{path}: a scene without a GUID; Unbound does not lay out its baked lightmaps (Lightmapping.Bake).");
                        return null;
                    }
                    if (!(ParametersOf(renderer.m_LightmapParameters, settings, out var why) is Parameters parameters))
                    {
                        Warn("parameters:" + path, $"{path}: '{renderer.name}' has {why}; Unbound does not lay out its baked lightmaps (Lightmapping.Bake).");
                        return null;
                    }
                    if (!meshIndex.TryGetValue(mesh, out int index))
                    {
                        meshIndex[mesh] = index = meshes.Count;
                        var submeshes = new object[mesh.subMeshCount];
                        for (int sub = 0; sub < submeshes.Length; sub++) submeshes[sub] = blob.AddValues<int>(mesh.GetTriangles(sub));
                        meshes.Add(new
                        {
                            positions = blob.AddValues<Vector3>(mesh.vertices),
                            normals = blob.AddValues<Vector3>(mesh.normals),
                            uv = blob.AddValues<Vector2>(mesh.uv),
                            uv2 = blob.AddValues<Vector2>(mesh.uv2),
                            submeshes,
                        });
                    }
                    var m = renderer.transform.localToWorldMatrix;
                    var matrix = new float[16];
                    for (int c = 0; c < 4; c++)
                        for (int r = 0; r < 4; r++) matrix[4 * c + r] = m[r, c];
                    // A submesh without a material is not drawn: the bake's rays pass it.
                    var slots = renderer.sharedMaterials;
                    var hasMaterial = new bool[slots.Length];
                    for (int k = 0; k < slots.Length; k++) hasMaterial[k] = slots[k] != null;
                    CheckEmptySlotsForRenderPipeline(path, fileId, renderer.name, slots, mesh.subMeshCount, Approximated);
                    bool inLod = lods.TryGetValue(renderer, out var lod) && lod.Mask != 0;
                    if (lodNotices.InactiveRefs.Contains(renderer))
                        Approximated("lod-inactive-group:" + path, $"{path}: '{renderer.name}' is referenced by an inactive LODGroup GameObject, which Unbound's bake (Lightmapping.Bake) has not measured yet.");
                    if (lodNotices.OverEightLevels.TryGetValue(renderer, out var overEight))
                        Approximated("lod-levels:" + path, $"{path}: '{overEight.GroupName}' has {overEight.LevelCount} LOD levels (more than 8), which Unbound's bake (Lightmapping.Bake) does not support beyond 8 levels.");
                    if (lodNotices.MultiGroup.Contains(renderer))
                        Approximated("lod-multi-group:" + path, $"{path}: '{renderer.name}' is listed by more than one active LODGroup, which Unbound's bake (Lightmapping.Bake) has not measured yet.");
                    if (lodNotices.SharedLower.Contains(renderer))
                        Approximated("lod-shared-lower:" + path, $"{path}: '{renderer.name}' is shared across multiple lower LOD levels without LOD 0 (mask 0x{lod.Mask:x}), which Unbound's bake (Lightmapping.Bake) has not measured yet.");
                    if (inLod && !lodMeasured)
                        Approximated("lod:" + path, $"{path}: '{renderer.name}' is in a LOD Group; LOD Group baked lightmapping is measured only for Unity 6000.0.");
                    if (inLod && lodMeasured && (lod.Mask & 1) == 0 && settings.maxBounces > 2)
                        Approximated("lod-bounces:" + path, $"{path}: lower-LOD renderers with maxBounces={settings.maxBounces} (> 2) are not measured yet in Unbound's bake (Lightmapping.Bake).");
                    if (inLod && (lod.Mask & 1) == 0 && settings.ao)
                        Approximated("lod-ao:" + path, $"{path}: the ambient occlusion of lower-LOD renderers is not measured yet in Unbound's bake (Lightmapping.Bake).");
                    int? lodLevel = inLod ? System.Numerics.BitOperations.TrailingZeroCount(lod.Mask) : (int?)null;
                    var (lodGroup, lodMask) = LodBakeFields(inLod, lod);
                    renderers.Add(new
                    {
                        name = renderer.name,
                        fileId,
                        mesh = index,
                        hasMaterial,
                        localToWorld = matrix,
                        scaleInLightmap = renderer.scaleInLightmap,
                        lodLevel,
                        lodGroup,
                        lodMask,
                        probeLit = renderer.receiveGI != ReceiveGI.Lightmaps,
                        castsShadows = renderer.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.Off,
                        receivesShadows = renderer.receiveShadows,
                        stitchSeams = renderer.stitchLightmapSeams,
                        parameters = new
                        {
                            backFaceTolerance = parameters.BackFaceTolerance,
                            antiAliasingSamples = parameters.AntiAliasingSamples,
                            pushoff = parameters.Pushoff,
                            bakedLightmapTag = parameters.BakedLightmapTag,
                            maxLightmapCount = parameters.MaxLightmapCount,
                        },
                    });
                    placed.Add((renderer, fileId));
                }
            }
            if (renderers.Count == 0) return null;
            bool fixedSize = settings.LightmapSizeFixed
                || EditorHooks.Current.HasPackage("com.unity.entities.graphics")
                || EditorHooks.Current.HasPackage("com.unity.rendering.hybrid");
            var lightmaps = new List<int[]>();
            List<object> entries;
            BakeResult result = null;
            try
            {
                var lights = Lights(file, path, settings.maxBounces, blob);
                var probes = Probes(file);
                // A probe's samples are the Light Probe Sample Multiplier times a texel's
                // (tests/projects/bakedbuffers SoftProbesMore: 8); a multiplier that is not a whole
                // number is not measured.
                float multiplier = settings.lightProbeSampleCountMultiplier;
                if (probes.Count > 0 && multiplier != MathF.Floor(multiplier))
                    Approximated("probe-multiplier:" + path, $"{path}: a Light Probe Sample Multiplier of {multiplier} (not a whole number) is not measured: Unbound's bake (Lightmapping.Bake) rounds the light probes' sample counts to the nearest whole number.");
                string Request(bool layoutOnly, object indirect) => JsonSerializer.Serialize(new
                {
                    maxSize = settings.lightmapMaxSize,
                    padding = settings.lightmapPadding,
                    resolution = settings.lightmapResolution,
                    fixedSize,
                    scene = guid,
                    meshes,
                    renderers,
                    lights,
                    mixedMode = (int)settings.mixedBakeMode,
                    directional = settings.directionalityMode == LightmapsMode.CombinedDirectional,
                    directSamples = settings.directSampleCount,
                    probeSampleMultiplier = multiplier,
                    probes,
                    layoutOnly,
                    indirect,
                    lightmapImages = images && !layoutOnly,
                    shadowmaskStitching = images && !layoutOnly && EditorHooks.Current.ShadowmaskStitching,
                    filtering = RealtimeGI.Filtering(settings),
                    indirectScale = settings.indirectScale,
                    ambientOcclusion = RealtimeGI.AmbientOcclusion(settings),
                });
                // The request, the bake (a renderer it refuses, named) and the reading of its
                // answer all fail the scene's layout, said.
                var paths = new List<(string, long)>();
                foreach (var (renderer, fileId) in placed) paths.Add((HierarchyPath(renderer.transform), fileId));
                // The indirect light needs the renderers' material images, whose sizes come
                // with the layout: the layout is asked for first. Nothing reads the bake's light
                // yet but the folder its texel buffers are written to, so without one the
                // materials are not drawn.
                object indirect = null;
                if (images || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(BuffersVariable)))
                {
                    string layoutAnswer = blob.UseBinary
                        ? Native.CallBinary("baked-gi-bake", Request(true, null), blob.AsSpan(), out _)
                        : Native.Call("baked-gi-bake", Request(true, null));
                    indirect = Indirect(path, settings, placed, layoutAnswer, blob);
                }
                byte[] outBlob = null;
                var answer = blob.UseBinary
                    ? Native.CallBinary("baked-gi-bake", Request(false, indirect), blob.AsSpan(), out outBlob)
                    : Native.Call("baked-gi-bake", Request(false, indirect));
                entries = Read(answer, paths, lightmaps);
                // A renderer or light of a prefab instance: how the lighting data names it is not
                // measured (its IDs combine the instance's and the prefab's), so none is written.
                bool prefabs = false;
                if (images)
                {
                    foreach (var (renderer, _) in placed) prefabs |= EditorHooks.Current.IsPartOfPrefabInstance(renderer);
                    foreach (var obj in file.Objects.Values)
                        if (obj is Light light && light != null && light.lightmapBakeType != LightmapBakeType.Realtime)
                            prefabs |= EditorHooks.Current.IsPartOfPrefabInstance(light);
                    var made = BakeResult.Of(answer, paths, outBlob);
                    string refused = ImagesRefused(prefabs, s_Approximated, indirect != null, made.LightsMeasured);
                    if (refused != null)
                        Warn("images:" + path, $"{path}: {refused}; Unbound's bake (Lightmapping.Bake) writes neither the lightmaps nor the lighting data.");
                    else result = made;
                }
            }
            catch (Exception e)
            {
                Warn("failed:" + path, $"{path}: Unbound's layout of its baked lightmaps (Lightmapping.Bake) failed: {e.Message}");
                return null;
            }
            try
            {
                var target = LayoutPath(guid);
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.WriteAllText(target,
                    JsonSerializer.Serialize(new { scene = path, lightmaps, renderers = entries }, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception e)
            {
                Warn("write:" + path, $"{path}: Unbound could not write the layout of its baked lightmaps: {e.Message}");
            }
            return result;
        }
    }

    /// <summary>What a bake made that its lighting data keeps: each lightmap's image
    /// (Lightmap-N_comp_light.exr), the bake's renderers in its order with their lightmap and
    /// scale and offset, and its lights' baking outputs (by their file IDs).</summary>
    internal sealed class BakeResult
    {
        internal byte[][] Images;
        /// <summary>Each lightmap's directions (Lightmap-N_comp_dir.png), shadowmask
        /// (Lightmap-N_comp_shadowmask.png), and extracted ambient occlusion (Lightmap-N_ao.exr),
        /// where the bake made them (else empty).</summary>
        internal byte[][] Directions, Shadowmasks, AoTextures;
        internal List<(long FileId, int Lightmap, float[] ScaleOffset)> Renderers;
        internal List<(long FileId, int BakeType, int MixedMode, int Channel, int ProbeIndex)> Lights;
        /// <summary>Whether what the lighting data keeps of every light is measured.</summary>
        internal bool LightsMeasured = true;
        /// <summary>The bake's light probes as its lighting data keeps them (the reply's
        /// <c>lightProbes</c>: points, sets, coefficients, occlusion and what of them is not
        /// measured), where it has any.</summary>
        internal JsonElement? LightProbes;

        internal static BakeResult Of(string answer, IReadOnlyList<(string Path, long FileId)> sent, byte[] outBlob = null)
        {
            var root = JsonDocument.Parse(answer).RootElement;
            var result = new BakeResult { Renderers = new(), Lights = new() };
            var images = root.GetProperty("images");
            result.Images = new byte[images.GetArrayLength()][];
            for (int i = 0; i < result.Images.Length; i++) result.Images[i] = Native.ReadBlobSlice(images[i], outBlob);
            byte[][] Decoded(string name) => root.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(e => Native.ReadBlobSlice(e, outBlob)).ToArray()
                : Array.Empty<byte[]>();
            result.Directions = Decoded("directionImages");
            result.Shadowmasks = Decoded("shadowmaskImages");
            result.AoTextures = Decoded("aoImages");
            if (root.TryGetProperty("lightProbes", out var probes) && probes.ValueKind == JsonValueKind.Object)
                result.LightProbes = probes.Clone();
            foreach (var (_, fileId, lightmap, scaleOffset) in BakedAtlas.Placed(root, sent))
                result.Renderers.Add((fileId, lightmap, scaleOffset));
            foreach (var l in root.GetProperty("lights").EnumerateArray())
            {
                result.LightsMeasured &= l.GetProperty("measured").GetBoolean();
                result.Lights.Add((l.GetProperty("fileId").GetInt64(), l.GetProperty("bakeType").GetInt32(), l.GetProperty("mixedMode").GetInt32(),
                    l.GetProperty("channel").GetInt32(), l.GetProperty("probeIndex").GetInt32()));
            }
            return result;
        }
    }
}
