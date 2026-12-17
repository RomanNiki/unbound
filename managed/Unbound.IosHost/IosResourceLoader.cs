using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text.Json;
using Unbound.Runtime;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Unbound.IosHost
{
    internal sealed class PackedSceneEntry
    {
        public string Name;
        public string Path;
        public string Guid;
        public int BuildIndex;
        public string DocPath;
    }

    /// <summary>
    /// Packed iOS scene/asset setup and custom importers for <c>Unbound.IosHost</c>.
    /// All asset/resource/shader/document queries run through the unified <see cref="NativeApi"/>
    /// table installed by <see cref="IosHost.Boot"/> (no static override patches).
    /// </summary>
    internal static class IosResourceLoader
    {
        static readonly List<PackedSceneEntry> s_Scenes = new();
        static readonly List<(string Guid, long FileId)> s_PreloadedAssets = new();
        static readonly List<Object> s_PreloadedObjects = new();
        static readonly Dictionary<string, string> s_ShaderNameByGuid = new(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, string> s_ShaderHeaders = new(StringComparer.Ordinal);
        static readonly Dictionary<string, Shader> s_ProjectShaders = new(StringComparer.Ordinal);

        internal static IReadOnlyList<PackedSceneEntry> Scenes => s_Scenes;

        internal static void Initialize(
            string dataDir,
            Dictionary<string, (string Assembly, string FullName, int ExecutionOrder)> scriptMap,
            Dictionary<string, string> pluginDllByGuid)
        {
            s_Scenes.Clear();
            s_PreloadedAssets.Clear();
            s_PreloadedObjects.Clear();
            s_ShaderNameByGuid.Clear();
            s_ShaderHeaders.Clear();
            s_ProjectShaders.Clear();

            // Register all AOT script GUIDs and precompiled plugin assemblies directly with GameDomain.
            RegisterStandaloneScripts(scriptMap, pluginDllByGuid);

            // Seed release-profile built-in resource tables (`unity_builtin_extra` + `unity default resources`)
            // via Native.Call("builtin-resources", "{}") matching desktop and Android.
            SeedBuiltinResources();

            // Register packed importers before loading resources.json so shader header lookups
            // resolve through ImportPackedShader cleanly.
            AssetImporters.EnsureRegistered();
            AssetDatabaseRuntime.Importers["text"] = ImportPackedText;
            AssetDatabaseRuntime.Importers["audio"] = ImportPackedAudio;
            AssetDatabaseRuntime.Importers["shader"] = ImportPackedShader;

            // Seed standard Unity default InputManager axes first so uGUI StandaloneInputModule
            // does not throw on `Submit`/`Cancel`/`Horizontal`/`Vertical` when InputManager.asset
            // is absent; packed `project_settings.input_axes` in `resources.json` replaces these.
            Input.ConfigureAxes(new[]
            {
                new Input.InputAxis { Name = "Horizontal", Negative = "left", Positive = "right", AltNegative = "a", AltPositive = "d", Gravity = 3f, Dead = 0.001f, Sensitivity = 3f, Snap = true, Type = 0 },
                new Input.InputAxis { Name = "Vertical", Negative = "down", Positive = "up", AltNegative = "s", AltPositive = "w", Gravity = 3f, Dead = 0.001f, Sensitivity = 3f, Snap = true, Type = 0 },
                new Input.InputAxis { Name = "Fire1", Positive = "left ctrl", AltPositive = "mouse 0", Gravity = 1000f, Dead = 0.001f, Sensitivity = 1000f, Type = 0 },
                new Input.InputAxis { Name = "Fire2", Positive = "left alt", AltPositive = "mouse 1", Gravity = 1000f, Dead = 0.001f, Sensitivity = 1000f, Type = 0 },
                new Input.InputAxis { Name = "Fire3", Positive = "left shift", AltPositive = "mouse 2", Gravity = 1000f, Dead = 0.001f, Sensitivity = 1000f, Type = 0 },
                new Input.InputAxis { Name = "Jump", Positive = "space", Gravity = 1000f, Dead = 0.001f, Sensitivity = 1000f, Type = 0 },
                new Input.InputAxis { Name = "Mouse X", Sensitivity = 0.1f, Type = 1, Axis = 0 },
                new Input.InputAxis { Name = "Mouse Y", Sensitivity = 0.1f, Type = 1, Axis = 1 },
                new Input.InputAxis { Name = "Mouse ScrollWheel", Sensitivity = 0.1f, Type = 1, Axis = 2 },
                new Input.InputAxis { Name = "Submit", Positive = "return", AltPositive = "joystick button 0", Gravity = 1000f, Dead = 0.001f, Sensitivity = 1000f, Type = 0 },
                new Input.InputAxis { Name = "Cancel", Positive = "escape", AltPositive = "joystick button 1", Gravity = 1000f, Dead = 0.001f, Sensitivity = 1000f, Type = 0 },
            });

            LoadResourcesIndex(dataDir ?? "");

            // Ensure ProjectInfo.Features enables legacy UnityEngine.UI GUID remapping.
            ProjectInfo.Features.Add("ImplicitUguiReferences");
        }

        static void RegisterStandaloneScripts(
            Dictionary<string, (string Assembly, string FullName, int ExecutionOrder)> scriptMap,
            Dictionary<string, string> pluginDllByGuid)
        {
            if (scriptMap != null)
            {
                foreach (var kv in scriptMap)
                {
                    var t = IosScriptRegistry.Resolve(kv.Key, kv.Value.FullName, kv.Value.Assembly);
                    if (t == null) continue;
                    GameDomain.RegisterStandaloneScript(kv.Key, t);
                    if (kv.Value.ExecutionOrder != 0)
                        ScriptMessages.SetExecutionOrder(t, kv.Value.ExecutionOrder);
                }
            }
            if (pluginDllByGuid != null)
            {
                foreach (var kv in pluginDllByGuid)
                {
                    if (string.IsNullOrEmpty(kv.Key) || string.IsNullOrEmpty(kv.Value)) continue;
                    try
                    {
                        var asm = GameDomain.Find(kv.Value) ?? Assembly.Load(kv.Value);
                        if (asm != null)
                            GameDomain.RegisterStandalonePluginAssembly(kv.Key, asm);
                    }
                    catch
                    {
                        // Assembly may have been trimmed if unused.
                    }
                }
            }
        }

        static void SeedBuiltinResources()
        {
            bool seeded = false;
            try
            {
                string json = Native.Call("builtin-resources", "{}");
                if (!string.IsNullOrEmpty(json))
                {
                    using var doc = JsonDocument.Parse(json);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var kindProp in root.EnumerateObject())
                        {
                            if (kindProp.Value.ValueKind != JsonValueKind.Object) continue;
                            bool isExtra = kindProp.Name == "extra";
                            var names = isExtra ? BuiltinShaders.ExtraNames : BuiltinShaders.DefaultNames;
                            var classes = isExtra ? BuiltinObjects.ExtraClasses : BuiltinObjects.DefaultClasses;
                            var paths = isExtra ? BuiltinResources.ExtraPaths : BuiltinResources.DefaultPaths;
                            foreach (var entryProp in kindProp.Value.EnumerateObject())
                            {
                                if (!long.TryParse(entryProp.Name, out long fileId)) continue;
                                var v = entryProp.Value;
                                string entryName = v.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                                int entryClass = v.TryGetProperty("class", out var c) && c.TryGetInt32(out var cv) ? cv : 0;
                                string entryPath = v.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
                                names[fileId] = entryName;
                                classes[fileId] = entryClass;
                                if (entryPath.Length > 0) paths[(entryPath, entryClass)] = fileId;
                                seeded = true;
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound iOS: failed loading builtin-resources table: {e.Message}");
            }

            if (!seeded)
            {
                static void SeedExtraShader(long fid, string shName)
                {
                    BuiltinShaders.ExtraNames[fid] = shName;
                    BuiltinObjects.ExtraClasses[fid] = 48;
                }
                SeedExtraShader(46, "Standard");
                SeedExtraShader(103, "Skybox/Cubemap");
                SeedExtraShader(104, "Skybox/6 Sided");
                SeedExtraShader(105, "Skybox/Panoramic");
                SeedExtraShader(106, "Skybox/Procedural");
                SeedExtraShader(200, "Particles/Standard Unlit");
                SeedExtraShader(201, "Particles/Standard Surface");
                SeedExtraShader(10750, "Unlit/Texture");
                SeedExtraShader(10751, "Unlit/Transparent");
                SeedExtraShader(10752, "Unlit/Transparent Cutout");
                SeedExtraShader(10753, "Sprites/Default");
                SeedExtraShader(10755, "Sprites/Mask");
                SeedExtraShader(10770, "UI/Default");
                SeedExtraShader(10771, "UI/DefaultETC1");
                SeedExtraShader(10782, "UI/Default Font");

                BuiltinResources.DefaultPaths[("LegacyRuntime.ttf", 128)] = 10102;
                BuiltinShaders.DefaultNames[10102] = "LegacyRuntime";
                BuiltinObjects.DefaultClasses[10102] = 128;
                BuiltinResources.DefaultPaths[("Cube.fbx", 43)] = 10202;
                BuiltinShaders.DefaultNames[10202] = "Cube";
                BuiltinObjects.DefaultClasses[10202] = 43;
                BuiltinResources.DefaultPaths[("Cylinder.fbx", 43)] = 10206;
                BuiltinShaders.DefaultNames[10206] = "Cylinder";
                BuiltinObjects.DefaultClasses[10206] = 43;
                BuiltinResources.DefaultPaths[("New-Sphere.fbx", 43)] = 10207;
                BuiltinResources.DefaultPaths[("Sphere.fbx", 43)] = 10207;
                BuiltinShaders.DefaultNames[10207] = "Sphere";
                BuiltinObjects.DefaultClasses[10207] = 43;
                BuiltinResources.DefaultPaths[("New-Capsule.fbx", 43)] = 10208;
                BuiltinShaders.DefaultNames[10208] = "Capsule";
                BuiltinObjects.DefaultClasses[10208] = 43;
                BuiltinResources.DefaultPaths[("Plane.fbx", 43)] = 10209;
                BuiltinShaders.DefaultNames[10209] = "Plane";
                BuiltinObjects.DefaultClasses[10209] = 43;
                BuiltinResources.DefaultPaths[("Quad.fbx", 43)] = 10210;
                BuiltinShaders.DefaultNames[10210] = "Quad";
                BuiltinObjects.DefaultClasses[10210] = 43;
            }
        }

        internal static void ApplyShaderHeaderState(Shader shader, string name)
        {
            if (shader == null || string.IsNullOrEmpty(name)) return;
            if (s_ShaderHeaders.TryGetValue(name, out var header) && !string.IsNullOrEmpty(header))
            {
                int q = ShaderLab.Queue(header);
                if (q > 0) shader.m_RenderQueue = q;
                shader.m_PassState = ShaderLab.ParsePassState(header);
            }
        }

        static void LoadResourcesIndex(string dataDir)
        {
            string indexPath = Path.Combine(dataDir, "unbound", "resources.json");
            if (!File.Exists(indexPath))
                return;

            try
            {
                string json = File.ReadAllText(indexPath);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                if (root.TryGetProperty("scenes", out var scenesArr) && scenesArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in scenesArr.EnumerateArray())
                    {
                        var scene = new PackedSceneEntry
                        {
                            Name = el.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                            Path = el.TryGetProperty("path", out var p) ? (p.GetString() ?? "").Replace('\\', '/') : "",
                            Guid = el.TryGetProperty("guid", out var g) ? g.GetString() ?? "" : "",
                            BuildIndex = el.TryGetProperty("build_index", out var bi) && bi.TryGetInt32(out var biv) ? biv : s_Scenes.Count,
                            DocPath = el.TryGetProperty("doc_path", out var d) ? d.GetString() ?? "" : "",
                        };
                        if (!string.IsNullOrEmpty(scene.DocPath))
                            s_Scenes.Add(scene);
                    }
                }
                if (root.TryGetProperty("preloaded_assets", out var preArr) && preArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var el in preArr.EnumerateArray())
                    {
                        string guid = el.TryGetProperty("guid", out var g) ? g.GetString() ?? "" : "";
                        long fileId = el.TryGetProperty("file_id", out var f) && f.TryGetInt64(out var fv) ? fv : 0;
                        if (!string.IsNullOrEmpty(guid) && fileId != 0)
                            s_PreloadedAssets.Add((guid, fileId));
                    }
                }
                if (root.TryGetProperty("shader_guids", out var shaderGuidObj) && shaderGuidObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in shaderGuidObj.EnumerateObject())
                    {
                        string sn = prop.Value.GetString() ?? "";
                        if (!string.IsNullOrEmpty(prop.Name) && !string.IsNullOrEmpty(sn))
                            s_ShaderNameByGuid[prop.Name] = sn;
                    }
                }
                if (root.TryGetProperty("shader_headers", out var shaderHdrObj) && shaderHdrObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in shaderHdrObj.EnumerateObject())
                    {
                        string hdr = prop.Value.GetString() ?? "";
                        if (!string.IsNullOrEmpty(prop.Name) && !string.IsNullOrEmpty(hdr))
                        {
                            s_ShaderHeaders[prop.Name] = hdr;
                            var existing = Shader.Find(prop.Name);
                            if (existing != null)
                                ApplyShaderHeaderState(existing, prop.Name);
                        }
                    }
                }
                if (root.TryGetProperty("project_settings", out var psObj) && psObj.ValueKind == JsonValueKind.Object)
                {
                    ApplyPackedProjectSettings(psObj);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"Unbound iOS: failed loading resources index: {e.Message}");
            }
        }

        static void ApplyPackedProjectSettings(JsonElement ps)
        {
            if (ps.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            {
                var tags = new List<string>();
                foreach (var t in tagsEl.EnumerateArray())
                    if (t.ValueKind == JsonValueKind.String) tags.Add(t.GetString() ?? "");
                if (tags.Count > 0) TagManager.SetProjectTags(tags);
            }
            if (ps.TryGetProperty("layers", out var layersEl) && layersEl.ValueKind == JsonValueKind.Array)
            {
                var layers = new List<string>();
                foreach (var l in layersEl.EnumerateArray())
                    if (l.ValueKind == JsonValueKind.String) layers.Add(l.GetString() ?? "");
                if (layers.Count > 0) TagManager.SetProjectLayers(layers);
            }
            if (ps.TryGetProperty("sorting_layers", out var slEl) && slEl.ValueKind == JsonValueKind.Array)
            {
                int added = 0;
                foreach (var sl in slEl.EnumerateArray())
                {
                    if (sl.ValueKind != JsonValueKind.Object) continue;
                    if (added == 0) SortingLayer.s_Layers.Clear();
                    string slName = sl.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    int slId = sl.TryGetProperty("id", out var id) && id.TryGetInt32(out var iv) ? iv : 0;
                    bool slLocked = sl.TryGetProperty("locked", out var lk) && lk.ValueKind == JsonValueKind.True;
                    SortingLayer.AddProjectLayer(slName, slId, slLocked);
                    added++;
                }
            }
            if (ps.TryGetProperty("fixed_delta_time", out var fdt) && fdt.TryGetSingle(out var fdtv) && fdtv > 0f)
                Time.SetFixedDeltaTime(fdtv);
            if (ps.TryGetProperty("maximum_delta_time", out var mdt) && mdt.TryGetSingle(out var mdtv) && mdtv > 0f)
                Time.s_MaximumDeltaTime = mdtv;
            if (ps.TryGetProperty("time_scale", out var ts) && ts.TryGetSingle(out var tsv) && tsv >= 0f)
                Time.s_TimeScale = tsv;
            if (ps.TryGetProperty("color_space", out var cs) && cs.TryGetInt32(out var csv))
                QualitySettings.s_ColorSpace = csv == 1 ? ColorSpace.Linear : ColorSpace.Gamma;
            if (ps.TryGetProperty("transparency_sort_mode", out var tsm) && tsm.TryGetInt32(out var tsmv))
                UnityEngine.Rendering.GraphicsSettings.transparencySortMode = (TransparencySortMode)tsmv;
            if (ps.TryGetProperty("transparency_sort_axis", out var tsa) && tsa.ValueKind == JsonValueKind.Array && tsa.GetArrayLength() == 3)
            {
                UnityEngine.Rendering.GraphicsSettings.transparencySortAxis = new Vector3(
                    tsa[0].GetSingle(), tsa[1].GetSingle(), tsa[2].GetSingle());
            }
            if (ps.TryGetProperty("tier_use_hdr", out var tuh) && tuh.ValueKind == JsonValueKind.Array && tuh.GetArrayLength() == 3)
            {
                UnityEngine.Rendering.GraphicsSettings.SetActivePlatformTierHDR(
                    tuh[0].GetBoolean(), tuh[1].GetBoolean(), tuh[2].GetBoolean());
            }
            else
            {
                UnityEngine.Rendering.GraphicsSettings.SetActivePlatformTierHDR(false, false, false);
            }
            if (ps.TryGetProperty("input_axes", out var axesEl) && axesEl.ValueKind == JsonValueKind.Array)
            {
                var axes = new List<Input.InputAxis>();
                foreach (var a in axesEl.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object) continue;
                    string name = a.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String ? nEl.GetString() ?? "" : "";
                    if (string.IsNullOrEmpty(name)) continue;
                    axes.Add(new Input.InputAxis
                    {
                        Name = name,
                        Negative = a.TryGetProperty("negative", out var neg) && neg.ValueKind == JsonValueKind.String ? neg.GetString() ?? "" : "",
                        Positive = a.TryGetProperty("positive", out var pos) && pos.ValueKind == JsonValueKind.String ? pos.GetString() ?? "" : "",
                        AltNegative = a.TryGetProperty("alt_negative", out var aneg) && aneg.ValueKind == JsonValueKind.String ? aneg.GetString() ?? "" : "",
                        AltPositive = a.TryGetProperty("alt_positive", out var apos) && apos.ValueKind == JsonValueKind.String ? apos.GetString() ?? "" : "",
                        Gravity = a.TryGetProperty("gravity", out var g) && g.TryGetSingle(out var gv) ? gv : 0f,
                        Dead = a.TryGetProperty("dead", out var d) && d.TryGetSingle(out var dv) ? dv : 0f,
                        Sensitivity = a.TryGetProperty("sensitivity", out var s) && s.TryGetSingle(out var sv) ? sv : 0f,
                        Snap = a.TryGetProperty("snap", out var sn) && sn.ValueKind == JsonValueKind.True,
                        Invert = a.TryGetProperty("invert", out var inv) && inv.ValueKind == JsonValueKind.True,
                        Type = a.TryGetProperty("kind", out var k) && k.TryGetInt32(out var kv) ? kv : 0,
                        Axis = a.TryGetProperty("axis", out var ax) && ax.TryGetInt32(out var axv) ? axv : 0,
                        JoyNum = a.TryGetProperty("joy_num", out var jn) && jn.TryGetInt32(out var jnv) ? jnv : 0,
                    });
                }
                if (axes.Count > 0)
                    Input.ConfigureAxes(axes);
            }
        }

        internal static void PreloadPlayerAssets()
        {
            PreloadedAssets.Refs.Clear();
            PreloadedAssets.ClearCache();
            s_PreloadedObjects.Clear();
            for (int i = 0; i < s_PreloadedAssets.Count; i++)
            {
                var (guid, fileId) = s_PreloadedAssets[i];
                PreloadedAssets.Refs.Add((guid, fileId));
                try
                {
                    var obj = AssetDatabaseRuntime.Load(guid, fileId, typeof(Object));
                    if (obj != null)
                        s_PreloadedObjects.Add(obj);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"Unbound iOS: failed preloading asset {guid}:{fileId}: {e.Message}");
                }
            }
            PreloadedAssets.Loaded = s_PreloadedObjects.ToArray();
        }

        static LoadedFile ImportPackedText(AssetDatabaseRuntime.AssetInfo info)
        {
            string name = Path.GetFileNameWithoutExtension(info.Path);
            if (string.IsNullOrEmpty(name)) name = info.Guid;
            long size = !string.IsNullOrEmpty(info.File) && File.Exists(info.File)
                ? new FileInfo(info.File).Length
                : 0;
            TextAsset asset;
            using (ObjectRegistry.AsAssets())
            {
                asset = !string.IsNullOrEmpty(info.File) && File.Exists(info.File)
                    ? new TextAsset(info.File, name, size)
                    : new TextAsset("") { name = name };
                asset.IsPersistentAsset = true;
                asset.hideFlags = HideFlags.NotEditable;
            }
            var file = new LoadedFile { MainObject = asset };
            file.Objects[4900000] = asset;
            return file;
        }

        static LoadedFile ImportPackedAudio(AssetDatabaseRuntime.AssetInfo info)
        {
            string name = Path.GetFileNameWithoutExtension(info.Path);
            if (string.IsNullOrEmpty(name)) name = info.Guid;
            AudioClip clip = null;
            if (Native.HasAudio && !string.IsNullOrEmpty(info.Guid))
            {
                try
                {
                    clip = AudioClip.FromImport(info.Guid, name);
                }
                catch
                {
                    clip = null;
                }
            }
            if (clip == null)
            {
                using (ObjectRegistry.AsAssets())
                {
                    clip = AudioClip.Create(name, 1, 1, 44100, stream: false);
                    clip.IsPersistentAsset = true;
                }
            }
            var file = new LoadedFile { MainObject = clip };
            file.Objects[8300000] = clip;
            return file;
        }

        static LoadedFile ImportPackedShader(AssetDatabaseRuntime.AssetInfo info)
        {
            string shaderName = !string.IsNullOrEmpty(info.Path) ? info.Path : info.Guid;
            if (s_ShaderNameByGuid.TryGetValue(info.Guid, out var mapped) && !string.IsNullOrEmpty(mapped))
                shaderName = mapped;
            if (!s_ProjectShaders.TryGetValue(shaderName, out var shader) || shader == null)
            {
                using (ObjectRegistry.AsAssets())
                    shader = Shader.Create(shaderName, BuiltinShaders.DefaultQueue(shaderName));
                ApplyShaderHeaderState(shader, shaderName);
                shader.IsPersistentAsset = true;
                s_ProjectShaders[shaderName] = shader;
            }
            var file = new LoadedFile { MainObject = shader };
            file.Objects[4800000] = shader;
            file.Objects[-6465566751694194690] = shader;
            return file;
        }
    }
}
