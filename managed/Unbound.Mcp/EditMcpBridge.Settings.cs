using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnityEditor;
using UnityEditor.Build;
using UnityEditorInternal;
using UnityEngine;

using Unbound.Runtime;

namespace Unbound.Mcp
{
    using Editor = UnityEditor.Editor;
    using EditorGuiStream = Unbound.Editor.EditorGuiStream;
    using EditorSession = Unbound.Editor.EditorSession;
    using EditModeView = Unbound.Editor.EditModeView;
    using TagManager = Unbound.Runtime.TagManager;
    internal static partial class EditMcpBridge
    {
        static readonly string[] s_BuiltinTags =
        {
            "Untagged", "Respawn", "Finish", "EditorOnly", "MainCamera", "Player", "GameController",
        };

        static bool IsBuiltinTagName(string tag)
        {
            for (int i = 0; i < s_BuiltinTags.Length; i++)
                if (string.Equals(s_BuiltinTags[i], tag, StringComparison.Ordinal)) return true;
            return false;
        }

        // ── Section 6b: Project Settings ──────────────────────────────────────────────────────

        static JsonNode HandleProjectSettingsGet(JsonElement args)
        {
            string section = GetString(args, "section", "all")?.ToLowerInvariant() ?? "all";
            switch (section)
            {
                case "scriptorder":
                {
                    var rows = new JsonArray();
                    foreach (var script in ProjectBehaviours())
                    {
                        rows.Add(new JsonObject
                        {
                            ["path"] = AssetDatabase.GetAssetPath(script),
                            ["order"] = MonoImporter.GetExecutionOrder(script),
                        });
                    }
                    return new JsonObject { ["scriptOrder"] = rows };
                }
                case "all":
                    return new JsonObject
                    {
                        ["buildScenes"] = BuildScenesJson(),
                        ["tags"] = TagsJson(),
                        ["layers"] = LayersJson(),
                        ["player"] = PlayerSettingsJson(),
                        ["editor"] = EditorSettingsJson(),
                    };
                case "buildscenes":
                    return new JsonObject { ["buildScenes"] = BuildScenesJson() };
                case "tags":
                    return new JsonObject { ["tags"] = TagsJson() };
                case "layers":
                    return new JsonObject { ["layers"] = LayersJson() };
                case "player":
                    return new JsonObject { ["player"] = PlayerSettingsJson() };
                case "editor":
                    return new JsonObject { ["editor"] = EditorSettingsJson() };
                case "asset":
                {
                    string assetName = RequireString(args, "assetName");
                    var obj = SettingsAssets.Singleton(assetName);
                    if (obj == null)
                        throw new McpError("not_found", $"ProjectSettings asset '{assetName}' was not found.");
                    var res = ReadSerializedProperties(obj, GetString(args, "propertyPath"));
                    res["assetName"] = assetName;
                    return res;
                }
                default:
                    throw new McpError("invalid_argument", $"Unknown project_settings section '{section}'. Expected all, buildScenes, tags, layers, player, editor, scriptOrder, or asset.");
            }
        }

        static IEnumerable<MonoScript> ProjectBehaviours()
        {
            if (!Compat.MonoShaderImportersMeasured)
                throw new McpError("unsupported", "Script execution order is unavailable for this Unity release.");
            foreach (var script in MonoImporter.GetAllRuntimeMonoScripts())
            {
                var path = AssetDatabase.GetAssetPath(script);
                if (path.StartsWith("Assets/", StringComparison.Ordinal)
                    && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                    && script.GetClass() is Type type && type.IsSubclassOf(typeof(MonoBehaviour))
                    && !type.IsAbstract && !type.ContainsGenericParameters)
                    yield return script;
            }
        }

        static JsonObject SetScriptOrder(JsonElement args)
        {
            if (!TryProp(args, "values", out var values) || values.ValueKind != JsonValueKind.Object)
                throw new McpError("invalid_argument", "Expected values with a script path and integer order.");
            string path = RequireString(values, "path");
            if (GetInt(values, "order") is not int order || order < short.MinValue || order > short.MaxValue)
                throw new McpError("invalid_argument", "Script order must be a signed 16-bit integer.");
            foreach (var script in ProjectBehaviours())
            {
                if (AssetDatabase.GetAssetPath(script) != path) continue;
                string meta = AssetDatabase.FileOf(path) + ".meta";
                if (!AssetDatabase.Editable(path) || !File.Exists(meta)
                    || UnityYamlText.ParseTopLevel(File.ReadAllText(meta)).Get("MonoImporter")?.Kind != YKind.Map)
                    throw new McpError("invalid_argument", $"No writable MonoImporter settings for '{path}'.");
                MonoImporter.SetExecutionOrder(script, order);
                var saved = UnityYamlText.ParseTopLevel(File.ReadAllText(meta)).Get("MonoImporter");
                if (saved?.Get("executionOrder")?.Text != order.ToString(CultureInfo.InvariantCulture))
                    throw new McpError("write_failed", $"Could not save script order for '{path}'.");
                return new JsonObject { ["path"] = path, ["order"] = order };
            }
            throw new McpError("not_found", $"No runtime MonoBehaviour script at '{path}'.");
        }

        static JsonNode HandleProjectSettingsSet(JsonElement args)
        {
            RequireEditMode("project_settings_set");
            RequireWritableProject("project_settings_set");
            string section = RequireString(args, "section").ToLowerInvariant();
            switch (section)
            {
                case "scriptorder":
                    return SetScriptOrder(args);
                case "buildscenes":
                {
                    if (!TryProp(args, "values", out var valuesEl))
                        throw new McpError("invalid_argument", "Missing 'values' for buildScenes (expected array of {path, enabled?} or {scenes: [...]}).");
                    JsonElement listEl = valuesEl.ValueKind == JsonValueKind.Array
                        ? valuesEl
                        : (TryProp(valuesEl, "scenes", out var sc) && sc.ValueKind == JsonValueKind.Array
                            ? sc
                            : throw new McpError("type_mismatch", "buildScenes values must be an array or {scenes: [...]}."));
                    var scenes = new List<EditorBuildSettingsScene>();
                    foreach (var item in listEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            scenes.Add(new EditorBuildSettingsScene(item.GetString().Replace('\\', '/'), true));
                        }
                        else if (item.ValueKind == JsonValueKind.Object)
                        {
                            string p = RequireString(item, "path").Replace('\\', '/');
                            bool enabled = GetBool(item, "enabled") ?? true;
                            scenes.Add(new EditorBuildSettingsScene(p, enabled));
                        }
                        else
                        {
                            throw new McpError("type_mismatch", "Each build scene entry must be a path string or {path, enabled?}.");
                        }
                    }
                    EnsureEditorBuildSettingsExists();
                    EditorBuildSettings.scenes = scenes.ToArray();
                    SettingsAssets.Save();
                    return new JsonObject { ["buildScenes"] = BuildScenesJson() };
                }
                case "tags":
                {
                    if (!TryProp(args, "values", out var valuesEl) || valuesEl.ValueKind != JsonValueKind.Object)
                        throw new McpError("invalid_argument", "Missing 'values' object for tags (supports add: [...], remove: [...]).");
                    EnsureTagManagerExists();
                    if (TryProp(valuesEl, "add", out var addEl) && addEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in addEl.EnumerateArray())
                            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(item.GetString()))
                                InternalEditorUtility.AddTag(item.GetString());
                    }
                    if (TryProp(valuesEl, "remove", out var remEl) && remEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in remEl.EnumerateArray())
                            if (item.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(item.GetString()))
                                InternalEditorUtility.RemoveTag(item.GetString());
                    }
                    SettingsAssets.Save();
                    return new JsonObject { ["tags"] = TagsJson() };
                }
                case "layers":
                {
                    if (!TryProp(args, "values", out var valuesEl) || valuesEl.ValueKind != JsonValueKind.Object)
                        throw new McpError("invalid_argument", "Missing 'values' object mapping layer index (8..31) to name (e.g. {\"8\": \"Enemy\"}).");
                    EnsureTagManagerExists();
                    var tagManager = SettingsAssets.Singleton("TagManager");
                    if (tagManager == null)
                        throw new McpError("not_found", "TagManager settings asset could not be loaded.");
                    using (var so = new SerializedObject(tagManager))
                    {
                        so.Update();
                        var layersProp = so.FindProperty("layers");
                        if (layersProp == null || !layersProp.isArray)
                            throw new McpError("invalid_operation", "TagManager does not expose a 'layers' array.");
                        foreach (var kv in valuesEl.EnumerateObject())
                        {
                            if (!int.TryParse(kv.Name, out int layerIdx) || layerIdx < 0 || layerIdx > 31)
                                throw new McpError("invalid_argument", $"Invalid layer index '{kv.Name}'. Must be 0..31.");
                            if (layerIdx < 8)
                                throw new McpError("invalid_argument", $"Built-in layer index {layerIdx} cannot be renamed (user layers are 8..31).");
                            if (kv.Value.ValueKind != JsonValueKind.String && kv.Value.ValueKind != JsonValueKind.Null)
                                throw new McpError("type_mismatch", $"Layer {layerIdx} name must be a string or null.");
                            if (layersProp.arraySize <= layerIdx)
                                layersProp.arraySize = 32;
                            layersProp.GetArrayElementAtIndex(layerIdx).stringValue = kv.Value.ValueKind == JsonValueKind.Null ? "" : (kv.Value.GetString() ?? "");
                        }
                        so.ApplyModifiedProperties();
                    }
                    SettingsAssets.Save();
                    return new JsonObject { ["layers"] = LayersJson() };
                }
                case "player":
                {
                    if (!TryProp(args, "values", out var valuesEl) || valuesEl.ValueKind != JsonValueKind.Object)
                        throw new McpError("invalid_argument", "Missing 'values' object for player settings.");
                    if (GetString(valuesEl, "productName") is string prod) PlayerSettings.productName = prod;
                    if (GetString(valuesEl, "companyName") is string comp) PlayerSettings.companyName = comp;
                    if (GetString(valuesEl, "bundleVersion") is string ver) PlayerSettings.bundleVersion = ver;
                    if (GetInt(valuesEl, "defaultScreenWidth") is int w && w > 0) PlayerSettings.defaultScreenWidth = w;
                    if (GetInt(valuesEl, "defaultScreenHeight") is int h && h > 0) PlayerSettings.defaultScreenHeight = h;
                    if (TryProp(valuesEl, "scriptingDefineSymbols", out var defsEl))
                    {
                        var target = ResolveNamedBuildTarget(GetString(valuesEl, "buildTarget", "Standalone"));
                        if (defsEl.ValueKind == JsonValueKind.String)
                            PlayerSettings.SetScriptingDefineSymbols(target, defsEl.GetString() ?? "");
                        else if (defsEl.ValueKind == JsonValueKind.Array)
                        {
                            var syms = new List<string>();
                            foreach (var s in defsEl.EnumerateArray())
                                if (s.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(s.GetString()))
                                    syms.Add(s.GetString());
                            PlayerSettings.SetScriptingDefineSymbols(target, string.Join(";", syms));
                        }
                        else
                        {
                            throw new McpError("type_mismatch", "'scriptingDefineSymbols' must be a semicolon-separated string or string array.");
                        }
                    }
                    SettingsAssets.Save();
                    return new JsonObject { ["player"] = PlayerSettingsJson() };
                }
                case "editor":
                {
                    if (!TryProp(args, "values", out var valuesEl) || valuesEl.ValueKind != JsonValueKind.Object)
                        throw new McpError("invalid_argument", "Missing 'values' object for editor settings.");
                    if (GetBool(valuesEl, "playModeRamCache") is bool ramCache)
                        EditorSession.PlayModeRamCacheEnabled = ramCache;
                    if (GetBool(valuesEl, "enterPlayModeOptionsEnabled") is bool enabled)
                        EditorSettings.enterPlayModeOptionsEnabled = enabled;
                    if (TryProp(valuesEl, "enterPlayModeOptions", out var optsEl))
                    {
                        if (optsEl.ValueKind == JsonValueKind.Number && optsEl.TryGetInt32(out int raw))
                            EditorSettings.enterPlayModeOptions = (EnterPlayModeOptions)raw;
                        else if (optsEl.ValueKind == JsonValueKind.String && Enum.TryParse<EnterPlayModeOptions>(optsEl.GetString(), true, out var parsed))
                            EditorSettings.enterPlayModeOptions = parsed;
                        else
                            throw new McpError("type_mismatch", "'enterPlayModeOptions' must be an integer or EnterPlayModeOptions enum name.");
                    }
                    SettingsAssets.Save();
                    return new JsonObject { ["editor"] = EditorSettingsJson() };
                }
                case "asset":
                {
                    string assetName = RequireString(args, "assetName");
                    string propPath = RequireString(args, "propertyPath");
                    if (!TryProp(args, "value", out var valEl))
                        throw new McpError("invalid_argument", "Missing 'value' for project_settings asset edit.");
                    var obj = SettingsAssets.Singleton(assetName);
                    if (obj == null)
                        throw new McpError("not_found", $"ProjectSettings asset '{assetName}' was not found.");
                    var res = WriteSerializedProperty(obj, propPath, valEl, withUndo: true);
                    SettingsAssets.Save();
                    res["assetName"] = assetName;
                    return res;
                }
                default:
                    throw new McpError("invalid_argument", $"Unknown project_settings section '{section}'. Expected buildScenes, tags, layers, player, editor, scriptOrder, or asset.");
            }
        }

        static JsonArray BuildScenesJson()
        {
            var arr = new JsonArray();
            var scenes = EditorBuildSettings.scenes;
            for (int i = 0; i < scenes.Length; i++)
            {
                arr.Add(new JsonObject
                {
                    ["index"] = i,
                    ["path"] = scenes[i].path ?? "",
                    ["guid"] = scenes[i].guid.ToString(),
                    ["enabled"] = scenes[i].enabled,
                });
            }
            return arr;
        }

        static JsonArray TagsJson()
        {
            var arr = new JsonArray();
            foreach (var tag in InternalEditorUtility.tags)
                arr.Add(tag);
            return arr;
        }

        static JsonArray LayersJson()
        {
            var arr = new JsonArray();
            for (int i = 0; i < 32; i++)
            {
                string name = LayerMask.LayerToName(i) ?? "";
                if (!string.IsNullOrEmpty(name))
                    arr.Add(new JsonObject { ["index"] = i, ["name"] = name });
            }
            return arr;
        }

        static JsonObject PlayerSettingsJson()
        {
            return new JsonObject
            {
                ["productName"] = PlayerSettings.productName ?? "",
                ["companyName"] = PlayerSettings.companyName ?? "",
                ["bundleVersion"] = PlayerSettings.bundleVersion ?? "",
                ["defaultScreenWidth"] = PlayerSettings.defaultScreenWidth,
                ["defaultScreenHeight"] = PlayerSettings.defaultScreenHeight,
                ["scriptingDefineSymbols"] = new JsonObject
                {
                    ["Standalone"] = PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Standalone) ?? "",
                    ["Android"] = PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Android) ?? "",
                    ["iOS"] = PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.iOS) ?? "",
                    ["WebGL"] = PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.WebGL) ?? "",
                    ["Server"] = PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Server) ?? "",
                },
            };
        }

        static JsonObject EditorSettingsJson()
        {
            return new JsonObject
            {
                ["enterPlayModeOptionsEnabled"] = EditorSettings.enterPlayModeOptionsEnabled,
                ["enterPlayModeOptions"] = EditorSettings.enterPlayModeOptions.ToString(),
                ["enterPlayModeOptionsValue"] = (int)EditorSettings.enterPlayModeOptions,
                ["playModeRamCache"] = EditorSession.PlayModeRamCacheEnabled,
            };
        }

        static void EnsureEditorBuildSettingsExists()
        {
            if (ProjectInfo.ReadOnly || string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return;
            var dir = System.IO.Path.Combine(ProjectInfo.ProjectPath, "ProjectSettings");
            var path = System.IO.Path.Combine(dir, "EditorBuildSettings.asset");
            if (System.IO.File.Exists(path)) return;
            System.IO.Directory.CreateDirectory(dir);
            const string content =
                "%YAML 1.1\n" +
                "%TAG !u! tag:unity3d.com,2011:\n" +
                "--- !u!1045 &1\n" +
                "EditorBuildSettings:\n" +
                "  m_ObjectHideFlags: 0\n" +
                "  serializedVersion: 2\n" +
                "  m_Scenes: []\n" +
                "  m_configObjects: {}\n" +
                "  m_UseUCBPForAssetBundles: 0\n";
            System.IO.File.WriteAllText(path, content);
        }

        static void EnsureTagManagerExists()
        {
            if (ProjectInfo.ReadOnly || string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return;
            var dir = System.IO.Path.Combine(ProjectInfo.ProjectPath, "ProjectSettings");
            var path = System.IO.Path.Combine(dir, "TagManager.asset");
            if (System.IO.File.Exists(path)) return;
            System.IO.Directory.CreateDirectory(dir);
            var sb = new System.Text.StringBuilder();
            sb.Append("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!78 &1\nTagManager:\n  serializedVersion: 3\n  tags: []\n  layers:\n");
            string[] defaults = { "Default", "TransparentFX", "Ignore Raycast", "", "Water", "UI" };
            for (int i = 0; i < 32; i++)
            {
                string name = i < defaults.Length ? defaults[i] : "";
                sb.Append("  - ");
                sb.Append(name);
                sb.Append('\n');
            }
            sb.Append("  m_SortingLayers:\n  - name: Default\n    uniqueID: 0\n    locked: 0\n  m_RenderingLayers:\n  - Default\n");
            System.IO.File.WriteAllText(path, sb.ToString());
        }

        static NamedBuildTarget ResolveNamedBuildTarget(string name)
        {
            if (string.IsNullOrEmpty(name)) return NamedBuildTarget.Standalone;
            return name.ToLowerInvariant() switch
            {
                "standalone" => NamedBuildTarget.Standalone,
                "android" => NamedBuildTarget.Android,
                "ios" => NamedBuildTarget.iOS,
                "webgl" => NamedBuildTarget.WebGL,
                "server" => NamedBuildTarget.Server,
                _ => throw new McpError("invalid_argument", $"Unknown buildTarget '{name}'. Expected Standalone, Android, iOS, WebGL, or Server."),
            };
        }

        internal static void RequireWritableProject(string toolName)
        {
            if (ProjectInfo.ReadOnly)
                throw new McpError("invalid_operation", $"Cannot run '{toolName}' in a read-only project.");
            if (string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                throw new McpError("invalid_operation", $"Project path is not set for '{toolName}'.");
        }

        // ── Section 18: Dedicated Tags/Layers, Build, Quality & Player Settings ──────────────

        static JsonNode HandleTagsLayersGet(JsonElement args)
        {
            bool includeUnnamed = GetBool(args, "includeUnnamed") ?? false;
            var body = SettingsAssets.ReadBody("TagManager");

            List<string> customTags;
            string[] layers;
            List<(string Name, uint UniqueId, bool Locked)> sortingLayers;
            string[] renderingLayers;

            if (body != null)
            {
                ReadTagManagerState(body, out customTags, out layers, out sortingLayers, out renderingLayers);
            }
            else
            {
                customTags = new List<string>();
                foreach (var t in InternalEditorUtility.tags)
                    if (!IsBuiltinTagName(t)) customTags.Add(t);
                layers = (string[])TagManager.Layers.Clone();
                sortingLayers = new List<(string, uint, bool)>();
                foreach (var sl in SortingLayer.s_Layers)
                    sortingLayers.Add((sl.Name, unchecked((uint)sl.Id), sl.Locked));
                if (sortingLayers.Count == 0)
                    sortingLayers.Add(("Default", 0u, false));
                renderingLayers = RenderingLayerMask.s_Names != null && RenderingLayerMask.s_Names.Length > 0
                    ? (string[])RenderingLayerMask.s_Names.Clone()
                    : new[] { "Default" };
            }

            return BuildTagsLayersResponse(customTags, layers, sortingLayers, renderingLayers, includeUnnamed);
        }

        static JsonNode HandleTagsLayersSet(JsonElement args)
        {
            RequireEditMode("tags_layers_set");
            RequireWritableProject("tags_layers_set");

            bool hasTags = TryProp(args, "tags", out var tagsEl) && tagsEl.ValueKind != JsonValueKind.Null;
            bool hasLayers = TryProp(args, "layers", out var layersEl) && layersEl.ValueKind != JsonValueKind.Null;
            bool hasSorting = TryProp(args, "sortingLayers", out var sortingEl) && sortingEl.ValueKind != JsonValueKind.Null;
            if (!hasTags && !hasLayers && !hasSorting)
                throw new McpError("invalid_argument", "tags_layers_set requires at least one of 'tags', 'layers', or 'sortingLayers'.");

            // Read existing TagManager.asset if present, else validate against default state BEFORE creating any file on disk.
            var existingBody = SettingsAssets.ReadBody("TagManager");
            List<string> customTags;
            string[] layers;
            List<(string Name, uint UniqueId, bool Locked)> sortingLayers;
            string[] renderingLayers;
            if (existingBody != null)
            {
                ReadTagManagerState(existingBody, out customTags, out layers, out sortingLayers, out renderingLayers);
            }
            else
            {
                customTags = new List<string>();
                layers = TagManager.DefaultLayers();
                sortingLayers = new List<(string, uint, bool)> { ("Default", 0u, false) };
                renderingLayers = new[] { "Default" };
            }

            // Apply all edits to cloned working copies first so any validation failure leaves disk & memory untouched.
            var nextCustomTags = new List<string>(customTags);
            var nextLayers = (string[])layers.Clone();
            var nextSorting = new List<(string Name, uint UniqueId, bool Locked)>(sortingLayers);

            if (hasTags)
                ApplyTagEdits(RequireObjectArg(tagsEl, "tags"), nextCustomTags);
            if (hasLayers)
                ApplyLayerEdits(RequireObjectArg(layersEl, "layers"), nextLayers);
            if (hasSorting)
                ApplySortingLayerEdits(RequireObjectArg(sortingEl, "sortingLayers"), nextSorting);

            EnsureTagManagerExists();
            var settingsFile = SettingsAssets.AtPath("ProjectSettings/TagManager.asset");
            if (settingsFile?.Body == null)
                throw new McpError("not_found", "ProjectSettings/TagManager.asset could not be loaded.");

            WriteTagManagerState(settingsFile.Body, nextCustomTags, nextLayers, nextSorting, renderingLayers);
            SettingsAssets.Applied(settingsFile);
            SettingsAssets.Save(settingsFile);

            var resp = BuildTagsLayersResponse(nextCustomTags, nextLayers, nextSorting, renderingLayers, includeUnnamed: false);
            resp["saved"] = true;
            return resp;
        }

        static void ReadTagManagerState(
            YText body,
            out List<string> customTags,
            out string[] layers,
            out List<(string Name, uint UniqueId, bool Locked)> sortingLayers,
            out string[] renderingLayers)
        {
            var node = body.ToNode();
            customTags = new List<string>();
            var seenTags = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in node.Get("tags")?.Seq() ?? Array.Empty<YNode>())
            {
                string s = t.AsString();
                if (!string.IsNullOrEmpty(s) && !IsBuiltinTagName(s) && seenTags.Add(s))
                    customTags.Add(s);
            }

            var layerSeq = node.Get("layers")?.Seq();
            if (layerSeq != null)
            {
                var authored = new List<string>(32);
                foreach (var entry in layerSeq)
                    authored.Add(entry.AsString() ?? "");
                layers = TagManager.NormalizeLayerNames(authored);
            }
            else
            {
                layers = TagManager.DefaultLayers();
            }

            sortingLayers = new List<(string, uint, bool)>();
            bool hasDefault = false;
            foreach (var sl in node.Get("m_SortingLayers")?.Seq() ?? Array.Empty<YNode>())
            {
                uint uid = unchecked((uint)sl.Long("uniqueID"));
                string name = uid == 0 ? "Default" : (sl.Str("name") ?? "");
                bool locked = sl.Long("locked") != 0;
                if (uid == 0) hasDefault = true;
                sortingLayers.Add((name, uid, locked));
            }
            if (!hasDefault)
                sortingLayers.Insert(0, ("Default", 0u, false));

            var rlList = new List<string>();
            foreach (var rl in node.Get("m_RenderingLayers")?.Seq() ?? Array.Empty<YNode>())
                rlList.Add(rl.AsString() ?? "");
            renderingLayers = rlList.Count > 0 ? rlList.ToArray() : new[] { "Default" };
        }

        static void ApplyTagEdits(JsonElement tagsObj, List<string> customTags)
        {
            if (TryProp(tagsObj, "add", out var addEl) && addEl.ValueKind != JsonValueKind.Null)
            {
                if (addEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "tags.add must be an array of tag strings.");
                foreach (var item in addEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        throw new McpError("type_mismatch", "Each entry in tags.add must be a string.");
                    string tag = item.GetString() ?? "";
                    if (string.IsNullOrWhiteSpace(tag))
                        throw new McpError("invalid_argument", "Tag names cannot be empty or whitespace.");
                    if (!IsBuiltinTagName(tag) && !customTags.Contains(tag))
                        customTags.Add(tag);
                }
            }

            if (TryProp(tagsObj, "rename", out var renEl) && renEl.ValueKind != JsonValueKind.Null)
            {
                if (renEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "tags.rename must be an array of {from, to} objects.");
                foreach (var item in renEl.EnumerateArray())
                {
                    var obj = RequireObjectArg(item, "tags.rename[]");
                    string from = RequireString(obj, "from");
                    string to = RequireString(obj, "to");
                    if (string.IsNullOrWhiteSpace(to))
                        throw new McpError("invalid_argument", "Renamed tag 'to' cannot be empty or whitespace.");
                    if (IsBuiltinTagName(from))
                        throw new McpError("invalid_argument", $"Built-in tag '{from}' cannot be renamed.");
                    if (IsBuiltinTagName(to))
                        throw new McpError("invalid_argument", $"Cannot rename tag '{from}' to built-in tag '{to}'.");
                    int idx = customTags.IndexOf(from);
                    if (idx < 0)
                        throw new McpError("not_found", $"Custom tag '{from}' was not found.");
                    if (!string.Equals(from, to, StringComparison.Ordinal) && customTags.Contains(to))
                        throw new McpError("invalid_argument", $"Tag '{to}' already exists.");
                    customTags[idx] = to;
                }
            }

            if (TryProp(tagsObj, "remove", out var remEl) && remEl.ValueKind != JsonValueKind.Null)
            {
                if (remEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "tags.remove must be an array of tag strings.");
                foreach (var item in remEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        throw new McpError("type_mismatch", "Each entry in tags.remove must be a string.");
                    string tag = item.GetString() ?? "";
                    if (IsBuiltinTagName(tag))
                        throw new McpError("invalid_argument", $"Built-in tag '{tag}' cannot be removed.");
                    customTags.Remove(tag);
                }
            }
        }

        static void ApplyLayerEdits(JsonElement layersObj, string[] layers)
        {
            static void EnsureNoDuplicateLayerName(string[] arr, int targetIndex, string name)
            {
                if (string.IsNullOrEmpty(name)) return;
                for (int i = 0; i < arr.Length; i++)
                {
                    if (i != targetIndex && string.Equals(arr[i], name, StringComparison.Ordinal))
                        throw new McpError("invalid_argument", $"Layer name '{name}' is already assigned to layer {i}.");
                }
            }

            if (TryProp(layersObj, "set", out var setEl) && setEl.ValueKind != JsonValueKind.Null)
            {
                if (setEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "layers.set must be an array of {index, name} objects.");
                foreach (var item in setEl.EnumerateArray())
                {
                    var obj = RequireObjectArg(item, "layers.set[]");
                    int idx = RequireIntArg(obj, "index");
                    if (idx < 0 || idx > 31)
                        throw new McpError("invalid_argument", $"Layer index {idx} is out of range (must be 0..31).");
                    if (idx < 8)
                        throw new McpError("invalid_argument", $"Built-in layer index {idx} cannot be modified (user layers are 8..31).");
                    string name = "";
                    if (TryProp(obj, "name", out var nameEl) && nameEl.ValueKind != JsonValueKind.Null)
                    {
                        if (nameEl.ValueKind != JsonValueKind.String)
                            throw new McpError("type_mismatch", $"Layer {idx} 'name' must be a string or null.");
                        name = nameEl.GetString() ?? "";
                    }
                    EnsureNoDuplicateLayerName(layers, idx, name);
                    layers[idx] = name;
                }
            }

            if (TryProp(layersObj, "add", out var addEl) && addEl.ValueKind != JsonValueKind.Null)
            {
                if (addEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "layers.add must be an array of layer name strings.");
                foreach (var item in addEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        throw new McpError("type_mismatch", "Each entry in layers.add must be a string.");
                    string name = item.GetString() ?? "";
                    if (string.IsNullOrWhiteSpace(name))
                        throw new McpError("invalid_argument", "Layer names in layers.add cannot be empty or whitespace.");
                    bool exists = false;
                    for (int i = 0; i < layers.Length; i++)
                        if (string.Equals(layers[i], name, StringComparison.Ordinal)) { exists = true; break; }
                    if (exists) continue;
                    int freeSlot = -1;
                    for (int i = 8; i < 32; i++)
                        if (string.IsNullOrEmpty(layers[i])) { freeSlot = i; break; }
                    if (freeSlot < 0)
                        throw new McpError("invalid_operation", $"Cannot add layer '{name}': all user layer slots (8..31) are occupied.");
                    layers[freeSlot] = name;
                }
            }

            if (TryProp(layersObj, "rename", out var renEl) && renEl.ValueKind != JsonValueKind.Null)
            {
                if (renEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "layers.rename must be an array of {from, to} objects.");
                foreach (var item in renEl.EnumerateArray())
                {
                    var obj = RequireObjectArg(item, "layers.rename[]");
                    string to = RequireString(obj, "to");
                    if (string.IsNullOrWhiteSpace(to))
                        throw new McpError("invalid_argument", "Renamed layer 'to' cannot be empty or whitespace.");
                    int targetIdx = ResolveUserLayerTarget(obj, layers, "from");
                    EnsureNoDuplicateLayerName(layers, targetIdx, to);
                    layers[targetIdx] = to;
                }
            }

            if (TryProp(layersObj, "remove", out var remEl) && remEl.ValueKind != JsonValueKind.Null)
            {
                if (remEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "layers.remove must be an array of user layer indices (8..31) or names.");
                foreach (var item in remEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Number && item.TryGetInt32(out int idx))
                    {
                        if (idx < 0 || idx > 31)
                            throw new McpError("invalid_argument", $"Layer index {idx} is out of range (must be 0..31).");
                        if (idx < 8)
                            throw new McpError("invalid_argument", $"Built-in layer index {idx} cannot be removed (user layers are 8..31).");
                        layers[idx] = "";
                    }
                    else if (item.ValueKind == JsonValueKind.String)
                    {
                        string name = item.GetString() ?? "";
                        int found = -1;
                        for (int i = 0; i < layers.Length; i++)
                            if (string.Equals(layers[i], name, StringComparison.Ordinal)) { found = i; break; }
                        if (found >= 0 && found < 8)
                            throw new McpError("invalid_argument", $"Built-in layer '{name}' (index {found}) cannot be removed.");
                        if (found >= 8)
                            layers[found] = "";
                    }
                    else
                    {
                        throw new McpError("type_mismatch", "Each entry in layers.remove must be a layer index (8..31) or layer name string.");
                    }
                }
            }
        }

        static int ResolveUserLayerTarget(JsonElement obj, string[] layers, string propName)
        {
            if (!TryProp(obj, propName, out var el))
                throw new McpError("invalid_argument", $"Missing required '{propName}' on layer rename entry.");
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int idx))
            {
                if (idx < 0 || idx > 31)
                    throw new McpError("invalid_argument", $"Layer index {idx} is out of range (must be 0..31).");
                if (idx < 8)
                    throw new McpError("invalid_argument", $"Built-in layer index {idx} cannot be renamed (user layers are 8..31).");
                return idx;
            }
            if (el.ValueKind == JsonValueKind.String)
            {
                string name = el.GetString() ?? "";
                for (int i = 0; i < layers.Length; i++)
                {
                    if (string.Equals(layers[i], name, StringComparison.Ordinal))
                    {
                        if (i < 8)
                            throw new McpError("invalid_argument", $"Built-in layer '{name}' (index {i}) cannot be renamed.");
                        return i;
                    }
                }
                throw new McpError("not_found", $"User layer '{name}' was not found.");
            }
            throw new McpError("type_mismatch", $"'{propName}' must be a user layer index (8..31) or name string.");
        }

        static uint GenerateSortingLayerUniqueId(string name, List<(string Name, uint UniqueId, bool Locked)> existing)
        {
            uint hash = 2166136261u;
            for (int i = 0; i < name.Length; i++)
            {
                hash ^= name[i];
                hash *= 16777619u;
            }
            if (hash == 0) hash = 1u;
            while (true)
            {
                bool collision = false;
                for (int i = 0; i < existing.Count; i++)
                    if (existing[i].UniqueId == hash) { collision = true; break; }
                if (!collision) return hash;
                hash++;
                if (hash == 0) hash = 1u;
            }
        }

        static void ApplySortingLayerEdits(JsonElement slObj, List<(string Name, uint UniqueId, bool Locked)> sortingLayers)
        {
            if (TryProp(slObj, "add", out var addEl) && addEl.ValueKind != JsonValueKind.Null)
            {
                if (addEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "sortingLayers.add must be an array of layer names or {name, locked?} objects.");
                foreach (var item in addEl.EnumerateArray())
                {
                    string name;
                    bool locked = false;
                    if (item.ValueKind == JsonValueKind.String)
                    {
                        name = item.GetString() ?? "";
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        name = RequireString(item, "name");
                        locked = GetBool(item, "locked") ?? false;
                    }
                    else
                    {
                        throw new McpError("type_mismatch", "Each entry in sortingLayers.add must be a string or {name, locked?}.");
                    }
                    if (string.IsNullOrWhiteSpace(name))
                        throw new McpError("invalid_argument", "Sorting layer name cannot be empty or whitespace.");
                    bool exists = false;
                    for (int i = 0; i < sortingLayers.Count; i++)
                        if (string.Equals(sortingLayers[i].Name, name, StringComparison.Ordinal)) { exists = true; break; }
                    if (!exists)
                        sortingLayers.Add((name, GenerateSortingLayerUniqueId(name, sortingLayers), locked));
                }
            }

            if (TryProp(slObj, "rename", out var renEl) && renEl.ValueKind != JsonValueKind.Null)
            {
                if (renEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "sortingLayers.rename must be an array of {from, to} objects.");
                foreach (var item in renEl.EnumerateArray())
                {
                    var obj = RequireObjectArg(item, "sortingLayers.rename[]");
                    string from = RequireString(obj, "from");
                    string to = RequireString(obj, "to");
                    if (string.IsNullOrWhiteSpace(to))
                        throw new McpError("invalid_argument", "Renamed sorting layer 'to' cannot be empty or whitespace.");
                    int idx = -1;
                    for (int i = 0; i < sortingLayers.Count; i++)
                        if (string.Equals(sortingLayers[i].Name, from, StringComparison.Ordinal)) { idx = i; break; }
                    if (idx < 0)
                        throw new McpError("not_found", $"Sorting layer '{from}' was not found.");
                    if (sortingLayers[idx].UniqueId == 0)
                        throw new McpError("invalid_argument", "Built-in sorting layer 'Default' cannot be renamed.");
                    for (int i = 0; i < sortingLayers.Count; i++)
                        if (i != idx && string.Equals(sortingLayers[i].Name, to, StringComparison.Ordinal))
                            throw new McpError("invalid_argument", $"Sorting layer '{to}' already exists.");
                    sortingLayers[idx] = (to, sortingLayers[idx].UniqueId, sortingLayers[idx].Locked);
                }
            }

            if (TryProp(slObj, "setLocked", out var lockEl) && lockEl.ValueKind != JsonValueKind.Null)
            {
                if (lockEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "sortingLayers.setLocked must be an array of {name, locked} objects.");
                foreach (var item in lockEl.EnumerateArray())
                {
                    var obj = RequireObjectArg(item, "sortingLayers.setLocked[]");
                    string name = RequireString(obj, "name");
                    bool locked = GetBool(obj, "locked") ?? throw new McpError("invalid_argument", "sortingLayers.setLocked[] requires boolean 'locked'.");
                    int idx = -1;
                    for (int i = 0; i < sortingLayers.Count; i++)
                        if (string.Equals(sortingLayers[i].Name, name, StringComparison.Ordinal)) { idx = i; break; }
                    if (idx < 0)
                        throw new McpError("not_found", $"Sorting layer '{name}' was not found.");
                    sortingLayers[idx] = (sortingLayers[idx].Name, sortingLayers[idx].UniqueId, locked);
                }
            }

            if (TryProp(slObj, "remove", out var remEl) && remEl.ValueKind != JsonValueKind.Null)
            {
                if (remEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "sortingLayers.remove must be an array of sorting layer names.");
                foreach (var item in remEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        throw new McpError("type_mismatch", "Each entry in sortingLayers.remove must be a string.");
                    string name = item.GetString() ?? "";
                    int idx = -1;
                    for (int i = 0; i < sortingLayers.Count; i++)
                        if (string.Equals(sortingLayers[i].Name, name, StringComparison.Ordinal)) { idx = i; break; }
                    if (idx < 0) continue;
                    if (sortingLayers[idx].UniqueId == 0)
                        throw new McpError("invalid_argument", "Built-in sorting layer 'Default' cannot be removed.");
                    sortingLayers.RemoveAt(idx);
                }
            }

            if (TryProp(slObj, "reorder", out var reorderEl) && reorderEl.ValueKind != JsonValueKind.Null)
            {
                if (reorderEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "sortingLayers.reorder must be an array of all sorting layer names.");
                var desired = new List<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in reorderEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        throw new McpError("type_mismatch", "Each entry in sortingLayers.reorder must be a string.");
                    string name = item.GetString() ?? "";
                    if (!seen.Add(name))
                        throw new McpError("invalid_argument", $"Duplicate sorting layer '{name}' in sortingLayers.reorder.");
                    desired.Add(name);
                }
                if (desired.Count != sortingLayers.Count)
                    throw new McpError("invalid_argument", $"sortingLayers.reorder must include all {sortingLayers.Count} sorting layers (got {desired.Count}).");
                var reordered = new List<(string Name, uint UniqueId, bool Locked)>(sortingLayers.Count);
                foreach (var name in desired)
                {
                    int idx = -1;
                    for (int i = 0; i < sortingLayers.Count; i++)
                        if (string.Equals(sortingLayers[i].Name, name, StringComparison.Ordinal)) { idx = i; break; }
                    if (idx < 0)
                        throw new McpError("not_found", $"Sorting layer '{name}' in sortingLayers.reorder does not exist.");
                    reordered.Add(sortingLayers[idx]);
                }
                sortingLayers.Clear();
                sortingLayers.AddRange(reordered);
            }
        }

        static void WriteTagManagerState(
            YText body,
            List<string> customTags,
            string[] layers,
            List<(string Name, uint UniqueId, bool Locked)> sortingLayers,
            string[] renderingLayers)
        {
            var tagsSeq = YText.Seq();
            foreach (var t in customTags)
                tagsSeq.Items.Add(YText.Scalar(SettingsAssets.SerializeTagManagerName(t, 5, 4)));
            tagsSeq.Flow = tagsSeq.Items.Count == 0;
            body.Set("tags", tagsSeq);

            var layersSeq = YText.Seq();
            for (int i = 0; i < 32; i++)
                layersSeq.Items.Add(YText.Scalar(SettingsAssets.SerializeTagManagerName(layers[i] ?? "", 5, 4)));
            body.Set("layers", layersSeq);

            var slSeq = YText.Seq();
            foreach (var sl in sortingLayers)
            {
                var entry = YText.Map();
                entry.Add("name", YText.Scalar(SettingsAssets.SerializeTagManagerName(sl.Name ?? "", 11, 6)));
                entry.Add("uniqueID", YText.Scalar(sl.UniqueId.ToString(CultureInfo.InvariantCulture)));
                entry.Add("locked", YText.Scalar(sl.Locked ? "1" : "0"));
                slSeq.Items.Add(entry);
            }
            body.Set("m_SortingLayers", slSeq);

            var rlSeq = YText.Seq();
            foreach (var rl in renderingLayers)
                rlSeq.Items.Add(YText.Scalar(SettingsAssets.SerializeTagManagerName(rl ?? "", 5, 4)));
            body.Set("m_RenderingLayers", rlSeq);
        }

        static JsonObject BuildTagsLayersResponse(
            List<string> customTags,
            string[] layers,
            List<(string Name, uint UniqueId, bool Locked)> sortingLayers,
            string[] renderingLayers,
            bool includeUnnamed)
        {
            var builtinTagsArr = new JsonArray();
            var allTagsArr = new JsonArray();
            foreach (var t in s_BuiltinTags)
            {
                builtinTagsArr.Add(t);
                allTagsArr.Add(t);
            }
            var customTagsArr = new JsonArray();
            foreach (var t in customTags)
            {
                customTagsArr.Add(t);
                allTagsArr.Add(t);
            }

            var layersArr = new JsonArray();
            for (int i = 0; i < 32; i++)
            {
                string name = i < layers.Length ? (layers[i] ?? "") : "";
                if (!includeUnnamed && string.IsNullOrEmpty(name)) continue;
                layersArr.Add(new JsonObject
                {
                    ["index"] = i,
                    ["name"] = name,
                    ["builtin"] = i < 8,
                });
            }

            int defaultIdx = 0;
            for (int i = 0; i < sortingLayers.Count; i++)
                if (sortingLayers[i].UniqueId == 0) { defaultIdx = i; break; }

            var slArr = new JsonArray();
            for (int i = 0; i < sortingLayers.Count; i++)
            {
                var sl = sortingLayers[i];
                slArr.Add(new JsonObject
                {
                    ["index"] = i,
                    ["name"] = sl.Name,
                    ["id"] = unchecked((int)sl.UniqueId),
                    ["uniqueId"] = sl.UniqueId,
                    ["value"] = i - defaultIdx,
                    ["locked"] = sl.Locked,
                    ["builtin"] = sl.UniqueId == 0,
                });
            }

            var rlArr = new JsonArray();
            foreach (var rl in renderingLayers)
                rlArr.Add(rl);

            return new JsonObject
            {
                ["tags"] = new JsonObject
                {
                    ["builtin"] = builtinTagsArr,
                    ["custom"] = customTagsArr,
                    ["all"] = allTagsArr,
                },
                ["layers"] = layersArr,
                ["sortingLayers"] = slArr,
                ["renderingLayers"] = rlArr,
            };
        }

        // ── Build Settings ────────────────────────────────────────────────────────────────────

        static JsonNode HandleBuildSettingsGet(JsonElement args)
        {
            return BuildBuildSettingsResponse();
        }

        static JsonNode HandleBuildSettingsSet(JsonElement args)
        {
            RequireEditMode("build_settings_set");
            RequireWritableProject("build_settings_set");

            bool hasScenes = TryProp(args, "scenes", out var scenesEl) && scenesEl.ValueKind != JsonValueKind.Null;
            bool hasAdd = TryProp(args, "add", out var addEl) && addEl.ValueKind != JsonValueKind.Null;
            bool hasRemove = TryProp(args, "remove", out var removeEl) && removeEl.ValueKind != JsonValueKind.Null;
            bool hasSetEnabled = TryProp(args, "setEnabled", out var setEnabledEl) && setEnabledEl.ValueKind != JsonValueKind.Null;
            bool hasReorder = TryProp(args, "reorder", out var reorderEl) && reorderEl.ValueKind != JsonValueKind.Null;
            bool requireExisting = GetBool(args, "requireExisting") ?? true;

            if (!hasScenes && !hasAdd && !hasRemove && !hasSetEnabled && !hasReorder)
                throw new McpError("invalid_argument", "build_settings_set requires 'scenes' or at least one of 'add', 'remove', 'setEnabled', or 'reorder'.");
            if (hasScenes && (hasAdd || hasRemove || hasSetEnabled || hasReorder))
                throw new McpError("invalid_argument", "'scenes' replaces the full list and cannot be combined with 'add', 'remove', 'setEnabled', or 'reorder'.");

            List<EditorBuildSettingsScene> next;
            if (hasScenes)
            {
                if (scenesEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "'scenes' must be an array of {path, enabled?, guid?} objects or path strings.");
                next = new List<EditorBuildSettingsScene>();
                foreach (var item in scenesEl.EnumerateArray())
                    next.Add(ParseBuildSceneEntry(item, requireExisting));
            }
            else
            {
                next = new List<EditorBuildSettingsScene>(EditorBuildSettings.scenes);

                if (hasAdd)
                {
                    if (addEl.ValueKind != JsonValueKind.Array)
                        throw new McpError("type_mismatch", "'add' must be an array of {path, enabled?, guid?, index?} objects or path strings.");
                    foreach (var item in addEl.EnumerateArray())
                    {
                        var entry = ParseBuildSceneEntry(item, requireExisting);
                        int? insertAt = item.ValueKind == JsonValueKind.Object ? GetInt(item, "index") : null;
                        int existingIdx = next.FindIndex(s => string.Equals(s.path, entry.path, StringComparison.OrdinalIgnoreCase));
                        if (existingIdx >= 0)
                        {
                            next[existingIdx] = entry;
                        }
                        else if (insertAt.HasValue)
                        {
                            if (insertAt.Value < 0 || insertAt.Value > next.Count)
                                throw new McpError("invalid_argument", $"Build scene insert index {insertAt.Value} is out of range (0..{next.Count}).");
                            next.Insert(insertAt.Value, entry);
                        }
                        else
                        {
                            next.Add(entry);
                        }
                    }
                }

                if (hasRemove)
                {
                    if (removeEl.ValueKind != JsonValueKind.Array)
                        throw new McpError("type_mismatch", "'remove' must be an array of scene asset paths.");
                    foreach (var item in removeEl.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String)
                            throw new McpError("type_mismatch", "Each entry in 'remove' must be a scene path string.");
                        string p = NormalizeSceneBuildPath(item.GetString());
                        next.RemoveAll(s => string.Equals(s.path, p, StringComparison.OrdinalIgnoreCase));
                    }
                }

                if (hasSetEnabled)
                {
                    if (setEnabledEl.ValueKind != JsonValueKind.Array)
                        throw new McpError("type_mismatch", "'setEnabled' must be an array of {path, enabled} objects.");
                    foreach (var item in setEnabledEl.EnumerateArray())
                    {
                        var obj = RequireObjectArg(item, "setEnabled[]");
                        string p = NormalizeSceneBuildPath(RequireString(obj, "path"));
                        bool enabled = GetBool(obj, "enabled") ?? throw new McpError("invalid_argument", "setEnabled[] requires boolean 'enabled'.");
                        int idx = next.FindIndex(s => string.Equals(s.path, p, StringComparison.OrdinalIgnoreCase));
                        if (idx < 0)
                            throw new McpError("not_found", $"Scene '{p}' is not in EditorBuildSettings.");
                        next[idx].enabled = enabled;
                    }
                }

                if (hasReorder)
                {
                    if (reorderEl.ValueKind != JsonValueKind.Array)
                        throw new McpError("type_mismatch", "'reorder' must be an array of scene paths.");
                    var reordered = new List<EditorBuildSettingsScene>(next.Count);
                    var used = new HashSet<int>();
                    foreach (var item in reorderEl.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String)
                            throw new McpError("type_mismatch", "Each entry in 'reorder' must be a scene path string.");
                        string p = NormalizeSceneBuildPath(item.GetString());
                        int idx = next.FindIndex(s => string.Equals(s.path, p, StringComparison.OrdinalIgnoreCase));
                        if (idx < 0)
                            throw new McpError("not_found", $"Scene '{p}' in 'reorder' is not in EditorBuildSettings.");
                        if (!used.Add(idx))
                            throw new McpError("invalid_argument", $"Duplicate scene '{p}' in 'reorder'.");
                        reordered.Add(next[idx]);
                    }
                    if (reordered.Count != next.Count)
                        throw new McpError("invalid_argument", $"'reorder' must list all {next.Count} scenes currently in EditorBuildSettings (got {reordered.Count}).");
                    next = reordered;
                }
            }

            EnsureEditorBuildSettingsExists();
            EditorBuildSettings.scenes = next.ToArray();
            EditorBuildSettings.RefreshOpenSceneIndices();
            SettingsAssets.Save();

            var resp = BuildBuildSettingsResponse();
            resp["saved"] = true;
            return resp;
        }

        static string NormalizeSceneBuildPath(string rawPath)
        {
            string normalized = ValidateProjectAssetPath(rawPath, "path");
            if (!normalized.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                throw new McpError("invalid_argument", $"Build scene path '{normalized}' must end with '.unity'.");
            return normalized;
        }

        static string ResolveAssetGuidOrDiskMeta(string assetPath)
        {
            string guid = Native.IsReady ? AssetDatabase.AssetPathToGUID(assetPath) : null;
            if (!string.IsNullOrEmpty(guid)) return guid;
            if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath))
            {
                string metaPath = Path.Combine(ProjectInfo.ProjectPath, assetPath.Replace('/', Path.DirectorySeparatorChar)) + ".meta";
                if (File.Exists(metaPath))
                {
                    foreach (var line in File.ReadLines(metaPath))
                    {
                        if (line.StartsWith("guid:", StringComparison.Ordinal))
                        {
                            string candidate = line.Substring(5).Trim();
                            if (candidate.Length == 32) return candidate;
                        }
                    }
                }
            }
            return "";
        }

        static bool SceneAssetExists(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath)) return false;
            if (Native.IsReady && AssetDatabase.AssetPathExists(assetPath)) return true;
            if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath))
            {
                string full = Path.Combine(ProjectInfo.ProjectPath, assetPath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(full)) return true;
            }
            return false;
        }

        static EditorBuildSettingsScene ParseBuildSceneEntry(JsonElement item, bool requireExisting)
        {
            string path;
            bool enabled = true;
            string explicitGuid = null;
            if (item.ValueKind == JsonValueKind.String)
            {
                path = NormalizeSceneBuildPath(item.GetString());
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                path = NormalizeSceneBuildPath(RequireString(item, "path"));
                enabled = GetBool(item, "enabled") ?? true;
                explicitGuid = GetString(item, "guid");
            }
            else
            {
                throw new McpError("type_mismatch", "Each build scene entry must be a scene path string or {path, enabled?, guid?}.");
            }

            if (requireExisting && !SceneAssetExists(path))
                throw new McpError("not_found", $"Scene asset '{path}' does not exist (pass requireExisting: false to allow missing entries).");

            string guidStr = !string.IsNullOrEmpty(explicitGuid) ? explicitGuid : ResolveAssetGuidOrDiskMeta(path);
            if (!string.IsNullOrEmpty(guidStr) && !GUID.TryParse(guidStr, out _))
                throw new McpError("invalid_argument", $"Invalid GUID '{guidStr}' for scene '{path}'.");

            var entry = new EditorBuildSettingsScene
            {
                path = path,
                enabled = enabled,
                guid = string.IsNullOrEmpty(guidStr) ? new GUID() : new GUID(guidStr),
            };
            return entry;
        }

        static JsonObject BuildBuildSettingsResponse()
        {
            var scenes = EditorBuildSettings.scenes;
            var scenesArr = new JsonArray();
            int enabledCount = 0;
            for (int i = 0; i < scenes.Length; i++)
            {
                int? buildIndex = scenes[i].enabled ? enabledCount++ : null;
                string p = scenes[i].path ?? "";
                scenesArr.Add(new JsonObject
                {
                    ["index"] = i,
                    ["buildIndex"] = buildIndex,
                    ["path"] = p,
                    ["guid"] = scenes[i].guid.ToString(),
                    ["enabled"] = scenes[i].enabled,
                    ["exists"] = SceneAssetExists(p),
                });
            }

            var openArr = new JsonArray();
            var activeScene = SceneRegistry.Active;
            foreach (var s in SceneRegistry.Loaded)
            {
                if (s == null || SceneRegistry.IsDontDestroyOnLoad(s)) continue;
                string sp = s.Path ?? "";
                bool listed = false;
                bool enabledInBuild = false;
                int enabledIdx = -1;
                int curEnabled = 0;
                for (int i = 0; i < scenes.Length; i++)
                {
                    if (!string.IsNullOrEmpty(sp) && string.Equals(scenes[i].path, sp, StringComparison.OrdinalIgnoreCase))
                    {
                        listed = true;
                        if (scenes[i].enabled && !enabledInBuild)
                        {
                            enabledInBuild = true;
                            enabledIdx = curEnabled;
                        }
                    }
                    if (scenes[i].enabled) curEnabled++;
                }
                openArr.Add(new JsonObject
                {
                    ["name"] = s.Name ?? "",
                    ["path"] = sp,
                    ["isActive"] = ReferenceEquals(s, activeScene),
                    ["inBuildSettings"] = listed,
                    ["enabledInBuildSettings"] = enabledInBuild,
                    ["buildIndex"] = enabledIdx,
                });
            }

            return new JsonObject
            {
                ["count"] = scenes.Length,
                ["enabledCount"] = enabledCount,
                ["scenes"] = scenesArr,
                ["openScenes"] = openArr,
            };
        }

        // ── Quality Settings ──────────────────────────────────────────────────────────────────

        static JsonNode HandleQualitySettingsGet(JsonElement args)
        {
            var body = SettingsAssets.ReadBody("QualitySettings");
            if (body == null)
                return BuildLiveQualitySettingsFallback(args);

            int currentLevel = Math.Max(0, body.ToNode().Int("m_CurrentQuality", 0));
            var levelsSeq = body.Get("m_QualitySettings");
            if (levelsSeq == null || levelsSeq.Kind != YKind.Seq || levelsSeq.Items.Count == 0)
                return BuildLiveQualitySettingsFallback(args);

            currentLevel = Math.Clamp(currentLevel, 0, levelsSeq.Items.Count - 1);
            int selectedLevel = ResolveQualityLevelArg(args, "level", levelsSeq, currentLevel);
            return BuildQualitySettingsResponse(levelsSeq, currentLevel, selectedLevel);
        }

        static JsonNode HandleQualitySettingsSet(JsonElement args)
        {
            RequireEditMode("quality_settings_set");
            RequireWritableProject("quality_settings_set");

            // Validate every setting parameter up front before creating/mutating QualitySettings.asset.
            int? vSyncCount = GetInt(args, "vSyncCount");
            if (vSyncCount.HasValue && (vSyncCount.Value < 0 || vSyncCount.Value > 4))
                throw new McpError("invalid_argument", $"vSyncCount must be 0..4, got {vSyncCount.Value}.");

            ShadowQuality? shadows = ParseOptionalEnumArg<ShadowQuality>(args, "shadows");
            ShadowResolution? shadowResolution = ParseOptionalEnumArg<ShadowResolution>(args, "shadowResolution");
            ShadowProjection? shadowProjection = ParseOptionalEnumArg<ShadowProjection>(args, "shadowProjection");
            AnisotropicFiltering? anisotropicFiltering = ParseOptionalEnumArg<AnisotropicFiltering>(args, "anisotropicFiltering");

            float? shadowDistance = GetFloat(args, "shadowDistance");
            if (shadowDistance.HasValue && (!float.IsFinite(shadowDistance.Value) || shadowDistance.Value < 0f))
                throw new McpError("invalid_argument", $"shadowDistance must be a finite number >= 0, got {shadowDistance.Value}.");

            int? shadowCascades = GetInt(args, "shadowCascades");
            if (shadowCascades.HasValue && shadowCascades.Value != 1 && shadowCascades.Value != 2 && shadowCascades.Value != 4)
                throw new McpError("invalid_argument", $"shadowCascades must be 1, 2, or 4, got {shadowCascades.Value}.");

            int? antiAliasing = GetInt(args, "antiAliasing");
            if (antiAliasing.HasValue && antiAliasing.Value != 0 && antiAliasing.Value != 2 && antiAliasing.Value != 4 && antiAliasing.Value != 8)
                throw new McpError("invalid_argument", $"antiAliasing must be 0, 2, 4, or 8, got {antiAliasing.Value}.");

            int? pixelLightCount = GetInt(args, "pixelLightCount");
            if (pixelLightCount.HasValue && pixelLightCount.Value < 0)
                throw new McpError("invalid_argument", $"pixelLightCount must be >= 0, got {pixelLightCount.Value}.");

            float? lodBias = GetFloat(args, "lodBias");
            if (lodBias.HasValue && (!float.IsFinite(lodBias.Value) || lodBias.Value <= 0f))
                throw new McpError("invalid_argument", $"lodBias must be a finite number > 0, got {lodBias.Value}.");

            int? maximumLODLevel = GetInt(args, "maximumLODLevel");
            if (maximumLODLevel.HasValue && maximumLODLevel.Value < 0)
                throw new McpError("invalid_argument", $"maximumLODLevel must be >= 0, got {maximumLODLevel.Value}.");

            bool? softParticles = GetBool(args, "softParticles");
            bool? softVegetation = GetBool(args, "softVegetation");
            bool? realtimeReflectionProbes = GetBool(args, "realtimeReflectionProbes");
            int? globalTextureMipmapLimit = GetInt(args, "globalTextureMipmapLimit");
            if (globalTextureMipmapLimit.HasValue && globalTextureMipmapLimit.Value < 0)
                throw new McpError("invalid_argument", $"globalTextureMipmapLimit must be >= 0, got {globalTextureMipmapLimit.Value}.");

            bool hasCurrentLevel = TryProp(args, "currentLevel", out var curLevelEl) && curLevelEl.ValueKind != JsonValueKind.Null;
            bool hasPatch = vSyncCount.HasValue || shadows.HasValue || shadowResolution.HasValue || shadowProjection.HasValue
                || shadowDistance.HasValue || shadowCascades.HasValue || antiAliasing.HasValue || pixelLightCount.HasValue
                || anisotropicFiltering.HasValue || lodBias.HasValue || maximumLODLevel.HasValue
                || softParticles.HasValue || softVegetation.HasValue || realtimeReflectionProbes.HasValue
                || globalTextureMipmapLimit.HasValue;

            if (!hasCurrentLevel && !hasPatch)
                throw new McpError("invalid_argument", "quality_settings_set requires 'currentLevel' or at least one quality setting to update.");

            // Validate level/currentLevel selectors BEFORE materializing QualitySettings.asset on disk.
            var existingQualityBody = SettingsAssets.ReadBody("QualitySettings");
            int targetCurrent;
            int patchLevelIdx;
            if (existingQualityBody?.Get("m_QualitySettings") is YText existingSeq && existingSeq.Kind == YKind.Seq && existingSeq.Items.Count > 0)
            {
                int existingCurrent = Math.Clamp(existingQualityBody.ToNode().Int("m_CurrentQuality", 0), 0, existingSeq.Items.Count - 1);
                targetCurrent = hasCurrentLevel ? ResolveQualityLevelArg(args, "currentLevel", existingSeq, existingCurrent) : existingCurrent;
                patchLevelIdx = ResolveQualityLevelArg(args, "level", existingSeq, targetCurrent);
            }
            else
            {
                int defaultCurrent = s_DefaultQualityPresets.Length - 1;
                targetCurrent = hasCurrentLevel ? ResolveDefaultQualityLevelArg(args, "currentLevel", defaultCurrent) : defaultCurrent;
                patchLevelIdx = ResolveDefaultQualityLevelArg(args, "level", targetCurrent);
            }

            EnsureQualitySettingsExists();
            var settingsFile = SettingsAssets.AtPath("ProjectSettings/QualitySettings.asset");
            if (settingsFile?.Body == null)
                throw new McpError("not_found", "ProjectSettings/QualitySettings.asset could not be loaded.");

            var levelsSeq = settingsFile.Body.Get("m_QualitySettings");
            if (levelsSeq == null || levelsSeq.Kind != YKind.Seq || levelsSeq.Items.Count == 0)
                throw new McpError("invalid_operation", "QualitySettings.asset contains no m_QualitySettings entries.");

            SettingsAssets.Edit("QualitySettings", body =>
            {
                if (hasCurrentLevel)
                    body.Set("m_CurrentQuality", YText.Scalar(targetCurrent.ToString(CultureInfo.InvariantCulture)));
                if (hasPatch)
                {
                    var lvl = body.Get("m_QualitySettings").Items[patchLevelIdx];
                    if (vSyncCount.HasValue) lvl.Set("vSyncCount", YText.Scalar(vSyncCount.Value.ToString(CultureInfo.InvariantCulture)));
                    if (shadows.HasValue) lvl.Set("shadows", YText.Scalar(((int)shadows.Value).ToString(CultureInfo.InvariantCulture)));
                    if (shadowResolution.HasValue) lvl.Set("shadowResolution", YText.Scalar(((int)shadowResolution.Value).ToString(CultureInfo.InvariantCulture)));
                    if (shadowProjection.HasValue) lvl.Set("shadowProjection", YText.Scalar(((int)shadowProjection.Value).ToString(CultureInfo.InvariantCulture)));
                    if (shadowDistance.HasValue) lvl.Set("shadowDistance", YText.Scalar(FormatPhysicsFloat(shadowDistance.Value)));
                    if (shadowCascades.HasValue) lvl.Set("shadowCascades", YText.Scalar(shadowCascades.Value.ToString(CultureInfo.InvariantCulture)));
                    if (antiAliasing.HasValue) lvl.Set("antiAliasing", YText.Scalar(antiAliasing.Value.ToString(CultureInfo.InvariantCulture)));
                    if (pixelLightCount.HasValue) lvl.Set("pixelLightCount", YText.Scalar(pixelLightCount.Value.ToString(CultureInfo.InvariantCulture)));
                    if (anisotropicFiltering.HasValue) lvl.Set("anisotropicTextures", YText.Scalar(((int)anisotropicFiltering.Value).ToString(CultureInfo.InvariantCulture)));
                    if (lodBias.HasValue) lvl.Set("lodBias", YText.Scalar(FormatPhysicsFloat(lodBias.Value)));
                    if (maximumLODLevel.HasValue) lvl.Set("maximumLODLevel", YText.Scalar(maximumLODLevel.Value.ToString(CultureInfo.InvariantCulture)));
                    if (softParticles.HasValue) lvl.Set("softParticles", YText.Scalar(softParticles.Value ? "1" : "0"));
                    if (softVegetation.HasValue) lvl.Set("softVegetation", YText.Scalar(softVegetation.Value ? "1" : "0"));
                    if (realtimeReflectionProbes.HasValue) lvl.Set("realtimeReflectionProbes", YText.Scalar(realtimeReflectionProbes.Value ? "1" : "0"));
                    if (globalTextureMipmapLimit.HasValue) lvl.Set("globalTextureMipmapLimit", YText.Scalar(globalTextureMipmapLimit.Value.ToString(CultureInfo.InvariantCulture)));
                }
            });

            SettingsAssets.Save(settingsFile);
            SyncLiveQualitySettingsFromBody(settingsFile.Body);

            var resp = BuildQualitySettingsResponse(settingsFile.Body.Get("m_QualitySettings"), targetCurrent, patchLevelIdx);
            resp["saved"] = true;
            return resp;
        }

        static T? ParseOptionalEnumArg<T>(JsonElement args, string name) where T : struct, Enum
        {
            if (!TryProp(args, name, out var el) || el.ValueKind == JsonValueKind.Null) return null;
            if (el.ValueKind == JsonValueKind.String)
            {
                string s = el.GetString() ?? "";
                if (Enum.TryParse<T>(s, true, out var parsed) && Enum.IsDefined(typeof(T), parsed))
                    return parsed;
                throw new McpError("invalid_argument", $"Invalid {name} value '{s}'. Valid values: {string.Join(", ", Enum.GetNames(typeof(T)))}.");
            }
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int raw))
            {
                var boxed = (T)Enum.ToObject(typeof(T), raw);
                if (Enum.IsDefined(typeof(T), boxed)) return boxed;
                throw new McpError("invalid_argument", $"Invalid {name} enum integer {raw}.");
            }
            throw new McpError("type_mismatch", $"'{name}' must be a string enum name or integer.");
        }

        static int ResolveQualityLevelArg(JsonElement args, string propName, YText levelsSeq, int defaultIndex)
        {
            if (!TryProp(args, propName, out var el) || el.ValueKind == JsonValueKind.Null)
                return defaultIndex;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int idx))
            {
                if (idx < 0 || idx >= levelsSeq.Items.Count)
                    throw new McpError("invalid_argument", $"Quality level index {idx} is out of range (0..{levelsSeq.Items.Count - 1}).");
                return idx;
            }
            if (el.ValueKind == JsonValueKind.String)
            {
                string name = el.GetString() ?? "";
                for (int i = 0; i < levelsSeq.Items.Count; i++)
                {
                    string lvlName = levelsSeq.Items[i].Get("name")?.Text ?? "";
                    if (string.Equals(lvlName, name, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
                throw new McpError("not_found", $"Quality level '{name}' was not found.");
            }
            throw new McpError("type_mismatch", $"'{propName}' must be a quality level index or name string.");
        }

        static JsonObject QualityLevelNodeToJson(YNode n, int index)
        {
            return new JsonObject
            {
                ["index"] = index,
                ["name"] = n.Str("name", $"Level {index}"),
                ["vSyncCount"] = n.Int("vSyncCount", 1),
                ["shadows"] = ((ShadowQuality)n.Int("shadows", (int)ShadowQuality.All)).ToString(),
                ["shadowResolution"] = ((ShadowResolution)n.Int("shadowResolution", (int)ShadowResolution.High)).ToString(),
                ["shadowProjection"] = ((ShadowProjection)n.Int("shadowProjection", (int)ShadowProjection.StableFit)).ToString(),
                ["shadowDistance"] = SafeFiniteFloat(n.Float("shadowDistance", 50f)),
                ["shadowCascades"] = n.Int("shadowCascades", 4),
                ["antiAliasing"] = n.Int("antiAliasing", 0),
                ["pixelLightCount"] = n.Int("pixelLightCount", 4),
                ["anisotropicFiltering"] = ((AnisotropicFiltering)n.Int("anisotropicTextures", (int)AnisotropicFiltering.Enable)).ToString(),
                ["lodBias"] = SafeFiniteFloat(n.Float("lodBias", 1f)),
                ["maximumLODLevel"] = n.Int("maximumLODLevel", 0),
                ["softParticles"] = n.Bool("softParticles", false),
                ["softVegetation"] = n.Bool("softVegetation", false),
                ["realtimeReflectionProbes"] = n.Bool("realtimeReflectionProbes", false),
                ["globalTextureMipmapLimit"] = n.Int("globalTextureMipmapLimit", 0),
                ["skinWeights"] = ((SkinWeights)n.Int("skinWeights", (int)SkinWeights.FourBones)).ToString(),
            };
        }

        static JsonObject BuildQualitySettingsResponse(YText levelsSeq, int currentLevel, int selectedLevel)
        {
            var namesArr = new JsonArray();
            var levelsArr = new JsonArray();
            JsonObject selectedSettings = null;
            string currentName = "";
            string selectedName = "";

            for (int i = 0; i < levelsSeq.Items.Count; i++)
            {
                var node = levelsSeq.Items[i].ToNode();
                string name = node.Str("name", $"Level {i}");
                namesArr.Add(name);
                if (i == currentLevel) currentName = name;
                if (i == selectedLevel)
                {
                    selectedName = name;
                    selectedSettings = QualityLevelNodeToJson(node, i);
                }
                levelsArr.Add(new JsonObject
                {
                    ["index"] = i,
                    ["name"] = name,
                    ["vSyncCount"] = node.Int("vSyncCount", 1),
                    ["shadows"] = ((ShadowQuality)node.Int("shadows", (int)ShadowQuality.All)).ToString(),
                    ["shadowResolution"] = ((ShadowResolution)node.Int("shadowResolution", (int)ShadowResolution.High)).ToString(),
                    ["shadowDistance"] = SafeFiniteFloat(node.Float("shadowDistance", 50f)),
                    ["shadowCascades"] = node.Int("shadowCascades", 4),
                    ["antiAliasing"] = node.Int("antiAliasing", 0),
                    ["pixelLightCount"] = node.Int("pixelLightCount", 4),
                    ["anisotropicFiltering"] = ((AnisotropicFiltering)node.Int("anisotropicTextures", (int)AnisotropicFiltering.Enable)).ToString(),
                });
            }

            return new JsonObject
            {
                ["currentLevelIndex"] = currentLevel,
                ["currentLevelName"] = currentName,
                ["selectedLevelIndex"] = selectedLevel,
                ["selectedLevelName"] = selectedName,
                ["levelCount"] = levelsSeq.Items.Count,
                ["levelNames"] = namesArr,
                ["settings"] = selectedSettings ?? new JsonObject(),
                ["levels"] = levelsArr,
            };
        }

        readonly record struct DefaultQualityPreset(
            string Name, int PixelLights, int Shadows, int Res, int Cascades, float Dist, int Aniso, int Aa, int Vsync, float Lod, int Skin, int Soft);

        static readonly DefaultQualityPreset[] s_DefaultQualityPresets =
        {
            new("Very Low",  0, 0, 0, 1, 15f,  0, 0, 0, 0.3f, 1, 0),
            new("Low",       0, 0, 0, 1, 20f,  0, 0, 0, 0.4f, 2, 0),
            new("Medium",    1, 1, 1, 2, 40f,  1, 0, 1, 0.7f, 2, 0),
            new("High",      2, 2, 1, 2, 40f,  1, 0, 1, 1f,   4, 0),
            new("Very High", 3, 2, 2, 4, 70f,  2, 2, 1, 1.5f, 4, 1),
            new("Ultra",     4, 2, 3, 4, 150f, 2, 2, 1, 2f,   4, 1),
        };

        static int ResolveDefaultQualityLevelArg(JsonElement args, string propName, int defaultIndex)
        {
            if (!TryProp(args, propName, out var el) || el.ValueKind == JsonValueKind.Null)
                return defaultIndex;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int idx))
            {
                if (idx < 0 || idx >= s_DefaultQualityPresets.Length)
                    throw new McpError("invalid_argument", $"Quality level index {idx} is out of range (0..{s_DefaultQualityPresets.Length - 1}).");
                return idx;
            }
            if (el.ValueKind == JsonValueKind.String)
            {
                string targetName = el.GetString() ?? "";
                for (int i = 0; i < s_DefaultQualityPresets.Length; i++)
                    if (string.Equals(s_DefaultQualityPresets[i].Name, targetName, StringComparison.OrdinalIgnoreCase))
                        return i;
                throw new McpError("not_found", $"Quality level '{targetName}' was not found.");
            }
            throw new McpError("type_mismatch", $"'{propName}' must be a quality level index or name string.");
        }

        static JsonObject BuildLiveQualitySettingsFallback(JsonElement args)
        {
            // When QualitySettings.asset has not been materialized yet, expose the exact 6 standard Unity
            // quality levels that quality_settings_set will create so get and set agree on level indices/names.
            int currentLevel = s_DefaultQualityPresets.Length - 1;
            int selectedLevel = ResolveDefaultQualityLevelArg(args, "level", currentLevel);

            var namesArr = new JsonArray();
            var levelsArr = new JsonArray();
            JsonObject selectedSettings = null;
            for (int i = 0; i < s_DefaultQualityPresets.Length; i++)
            {
                var p = s_DefaultQualityPresets[i];
                namesArr.Add(p.Name);
                var summary = new JsonObject
                {
                    ["index"] = i,
                    ["name"] = p.Name,
                    ["vSyncCount"] = p.Vsync,
                    ["shadows"] = ((ShadowQuality)p.Shadows).ToString(),
                    ["shadowResolution"] = ((ShadowResolution)p.Res).ToString(),
                    ["shadowDistance"] = SafeFiniteFloat(p.Dist),
                    ["shadowCascades"] = p.Cascades,
                    ["antiAliasing"] = p.Aa,
                    ["pixelLightCount"] = p.PixelLights,
                    ["anisotropicFiltering"] = ((AnisotropicFiltering)p.Aniso).ToString(),
                };
                levelsArr.Add(summary);
                if (i == selectedLevel)
                {
                    selectedSettings = new JsonObject
                    {
                        ["index"] = i,
                        ["name"] = p.Name,
                        ["vSyncCount"] = p.Vsync,
                        ["shadows"] = ((ShadowQuality)p.Shadows).ToString(),
                        ["shadowResolution"] = ((ShadowResolution)p.Res).ToString(),
                        ["shadowProjection"] = ShadowProjection.StableFit.ToString(),
                        ["shadowDistance"] = SafeFiniteFloat(p.Dist),
                        ["shadowCascades"] = p.Cascades,
                        ["antiAliasing"] = p.Aa,
                        ["pixelLightCount"] = p.PixelLights,
                        ["anisotropicFiltering"] = ((AnisotropicFiltering)p.Aniso).ToString(),
                        ["lodBias"] = SafeFiniteFloat(p.Lod),
                        ["maximumLODLevel"] = 0,
                        ["softParticles"] = p.Soft != 0,
                        ["softVegetation"] = p.Soft != 0,
                        ["realtimeReflectionProbes"] = p.Soft != 0,
                        ["globalTextureMipmapLimit"] = 0,
                        ["skinWeights"] = ((SkinWeights)p.Skin).ToString(),
                    };
                }
            }

            return new JsonObject
            {
                ["currentLevelIndex"] = currentLevel,
                ["currentLevelName"] = s_DefaultQualityPresets[currentLevel].Name,
                ["selectedLevelIndex"] = selectedLevel,
                ["selectedLevelName"] = s_DefaultQualityPresets[selectedLevel].Name,
                ["levelCount"] = s_DefaultQualityPresets.Length,
                ["levelNames"] = namesArr,
                ["settings"] = selectedSettings ?? new JsonObject(),
                ["levels"] = levelsArr,
            };
        }

        static void SyncLiveQualitySettingsFromBody(YText body)
        {
            if (body == null) return;
            var rootNode = body.ToNode();
            var seqNode = rootNode.Get("m_QualitySettings");
            if (seqNode == null || seqNode.Kind != YKind.Seq || seqNode.Items == null || seqNode.Items.Length == 0) return;
            var seq = seqNode.Items;

            string activePlatform = BuildPipeline.GetBuildTargetGroupName(EditorUserBuildSettingsInfo.ActiveGroup);
            if (string.IsNullOrEmpty(activePlatform)) activePlatform = "Standalone";

            var allLevels = new List<(string Name, (string Guid, long FileId)? Pipeline, string[] ExcludedPlatforms)>(seq.Length);
            var filtered = new List<(int AssetIndex, YNode Node)>(seq.Length);

            for (int i = 0; i < seq.Length; i++)
            {
                var lvl = seq[i];
                string name = lvl.Str("name", "Default");
                var excludedList = new List<string>();
                bool isExcluded = false;
                foreach (var ex in lvl.Get("excludedTargetPlatforms")?.Seq() ?? Array.Empty<YNode>())
                {
                    string exName = ex.AsString() ?? "";
                    if (!string.IsNullOrEmpty(exName))
                    {
                        excludedList.Add(exName);
                        if (string.Equals(exName, activePlatform, StringComparison.Ordinal))
                            isExcluded = true;
                    }
                }
                (string Guid, long FileId)? pipelineRef = null;
                var crp = lvl.Ref("customRenderPipeline");
                if (!crp.IsNull && !string.IsNullOrEmpty(crp.Guid) && crp.FileId != 0)
                    pipelineRef = (crp.Guid, crp.FileId);

                allLevels.Add((name, pipelineRef, excludedList.ToArray()));
                if (!isExcluded)
                    filtered.Add((i, lvl));
            }

            if (filtered.Count == 0)
            {
                for (int i = 0; i < seq.Length; i++)
                    filtered.Add((i, seq[i]));
            }

            var existingDicts = QualitySettings.s_LevelSettings;
            var names = new string[filtered.Count];
            var levelDicts = new List<Dictionary<string, JsonElement>>(filtered.Count);

            for (int f = 0; f < filtered.Count; f++)
            {
                var lvl = filtered[f].Node;
                names[f] = lvl.Str("name", "Default");
                // Preserve any existing keys (such as mipmap limit groups or platform-specific entries) and update edited ones.
                var d = (existingDicts != null && f < existingDicts.Count && existingDicts[f] != null)
                    ? new Dictionary<string, JsonElement>(existingDicts[f], StringComparer.Ordinal)
                    : new Dictionary<string, JsonElement>(StringComparer.Ordinal);

                d["pixelLightCount"] = JsonSerializer.SerializeToElement(lvl.Int("pixelLightCount", 4));
                d["shadows"] = JsonSerializer.SerializeToElement(lvl.Int("shadows", 2));
                d["shadowResolution"] = JsonSerializer.SerializeToElement(lvl.Int("shadowResolution", 2));
                d["shadowProjection"] = JsonSerializer.SerializeToElement(lvl.Int("shadowProjection", 1));
                d["shadowCascades"] = JsonSerializer.SerializeToElement(lvl.Int("shadowCascades", 4));
                d["shadowDistance"] = JsonSerializer.SerializeToElement(lvl.Float("shadowDistance", 50f));
                d["shadowNearPlaneOffset"] = JsonSerializer.SerializeToElement(lvl.Float("shadowNearPlaneOffset", 3f));
                d["shadowCascade2Split"] = JsonSerializer.SerializeToElement(lvl.Float("shadowCascade2Split", 1f / 3f));
                var split4 = lvl.Get("shadowCascade4Split");
                if (split4 != null && split4.Kind == YKind.Map)
                {
                    d["shadowCascade4Split"] = JsonSerializer.SerializeToElement(new[]
                    {
                        split4.Float("x", 0.06666667f),
                        split4.Float("y", 0.2f),
                        split4.Float("z", 0.46666667f),
                    });
                }
                d["shadowmaskMode"] = JsonSerializer.SerializeToElement(lvl.Int("shadowmaskMode", 0));
                d["anisotropicTextures"] = JsonSerializer.SerializeToElement(lvl.Int("anisotropicTextures", 1));
                d["antiAliasing"] = JsonSerializer.SerializeToElement(lvl.Int("antiAliasing", 0));
                d["vSyncCount"] = JsonSerializer.SerializeToElement(lvl.Int("vSyncCount", 1));
                d["lodBias"] = JsonSerializer.SerializeToElement(lvl.Float("lodBias", 1f));
                d["maximumLODLevel"] = JsonSerializer.SerializeToElement(lvl.Int("maximumLODLevel", 0));
                d["softParticles"] = JsonSerializer.SerializeToElement(lvl.Bool("softParticles", false) ? 1 : 0);
                d["softVegetation"] = JsonSerializer.SerializeToElement(lvl.Bool("softVegetation", false) ? 1 : 0);
                d["realtimeReflectionProbes"] = JsonSerializer.SerializeToElement(lvl.Bool("realtimeReflectionProbes", false) ? 1 : 0);
                d["billboardsFaceCameraPosition"] = JsonSerializer.SerializeToElement(lvl.Bool("billboardsFaceCameraPosition", false) ? 1 : 0);
                d["useLegacyDetailDistribution"] = JsonSerializer.SerializeToElement(lvl.Bool("useLegacyDetailDistribution", false) ? 1 : 0);
                d["globalTextureMipmapLimit"] = JsonSerializer.SerializeToElement(lvl.Int("globalTextureMipmapLimit", 0));
                d["skinWeights"] = JsonSerializer.SerializeToElement(lvl.Int("skinWeights", 4));
                d["streamingMipmapsActive"] = JsonSerializer.SerializeToElement(lvl.Bool("streamingMipmapsActive", false) ? 1 : 0);
                d["streamingMipmapsMemoryBudget"] = JsonSerializer.SerializeToElement(lvl.Float("streamingMipmapsMemoryBudget", 512f));
                d["streamingMipmapsRenderersPerFrame"] = JsonSerializer.SerializeToElement(lvl.Int("streamingMipmapsRenderersPerFrame", 512));
                d["streamingMipmapsMaxLevelReduction"] = JsonSerializer.SerializeToElement(lvl.Int("streamingMipmapsMaxLevelReduction", 2));
                d["streamingMipmapsAddAllCameras"] = JsonSerializer.SerializeToElement(lvl.Bool("streamingMipmapsAddAllCameras", true) ? 1 : 0);
                d["streamingMipmapsMaxFileIORequests"] = JsonSerializer.SerializeToElement(lvl.Int("streamingMipmapsMaxFileIORequests", 1024));
                d["terrainQualityOverrides"] = JsonSerializer.SerializeToElement(lvl.Int("terrainQualityOverrides", 0));
                d["terrainPixelError"] = JsonSerializer.SerializeToElement(lvl.Float("terrainPixelError", 1f));
                d["terrainDetailDensityScale"] = JsonSerializer.SerializeToElement(lvl.Float("terrainDetailDensityScale", 1f));
                d["terrainBasemapDistance"] = JsonSerializer.SerializeToElement(lvl.Float("terrainBasemapDistance", 1000f));
                d["terrainDetailDistance"] = JsonSerializer.SerializeToElement(lvl.Float("terrainDetailDistance", 80f));
                d["terrainTreeDistance"] = JsonSerializer.SerializeToElement(lvl.Float("terrainTreeDistance", 5000f));
                d["terrainBillboardStart"] = JsonSerializer.SerializeToElement(lvl.Float("terrainBillboardStart", 50f));
                d["terrainFadeLength"] = JsonSerializer.SerializeToElement(lvl.Float("terrainFadeLength", 5f));
                d["terrainMaxTrees"] = JsonSerializer.SerializeToElement(lvl.Float("terrainMaxTrees", 50f));
                d["particleRaycastBudget"] = JsonSerializer.SerializeToElement(lvl.Int("particleRaycastBudget", 4096));
                d["realtimeGICPUUsage"] = JsonSerializer.SerializeToElement(lvl.Int("realtimeGICPUUsage", 25));
                d["asyncUploadTimeSlice"] = JsonSerializer.SerializeToElement(lvl.Int("asyncUploadTimeSlice", 2));
                d["asyncUploadBufferSize"] = JsonSerializer.SerializeToElement(lvl.Int("asyncUploadBufferSize", 16));
                d["asyncUploadPersistentBuffer"] = JsonSerializer.SerializeToElement(lvl.Bool("asyncUploadPersistentBuffer", true) ? 1 : 0);
                d["resolutionScalingFixedDPIFactor"] = JsonSerializer.SerializeToElement(lvl.Float("resolutionScalingFixedDPIFactor", 1f));
                levelDicts.Add(d);
            }

            int rawCurrent = Math.Max(0, rootNode.Int("m_CurrentQuality", 0));
            int offeredCurrent;
            if (rawCurrent >= seq.Length)
            {
                offeredCurrent = filtered.Count - 1;
            }
            else
            {
                offeredCurrent = 0;
                for (int f = 0; f < filtered.Count; f++)
                    if (filtered[f].AssetIndex == rawCurrent) { offeredCurrent = f; break; }
            }

            QualitySettings.Internal_SetAllLevels(allLevels);
            QualitySettings.Internal_SetNames(names);
            QualitySettings.s_LevelSettings = levelDicts;
            QualitySettings.SetQualityLevel(offeredCurrent, applyExpensiveChanges: true);
        }

        static void EnsureQualitySettingsExists()
        {
            if (ProjectInfo.ReadOnly || string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return;
            var dir = Path.Combine(ProjectInfo.ProjectPath, "ProjectSettings");
            var path = Path.Combine(dir, "QualitySettings.asset");
            if (File.Exists(path)) return;
            Directory.CreateDirectory(dir);
            var sb = new StringBuilder();
            sb.Append("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!47 &1\nQualitySettings:\n  m_ObjectHideFlags: 0\n  serializedVersion: 5\n  m_CurrentQuality: 5\n  m_QualitySettings:\n");
            foreach (var p in s_DefaultQualityPresets)
            {
                sb.Append("  - serializedVersion: 4\n");
                sb.Append("    name: ").Append(p.Name).Append('\n');
                sb.Append("    pixelLightCount: ").Append(p.PixelLights).Append('\n');
                sb.Append("    shadows: ").Append(p.Shadows).Append('\n');
                sb.Append("    shadowResolution: ").Append(p.Res).Append('\n');
                sb.Append("    shadowProjection: 1\n");
                sb.Append("    shadowCascades: ").Append(p.Cascades).Append('\n');
                sb.Append("    shadowDistance: ").Append(p.Dist.ToString(CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("    shadowNearPlaneOffset: 3\n");
                sb.Append("    shadowCascade2Split: 0.33333334\n");
                sb.Append("    shadowCascade4Split: {x: 0.06666667, y: 0.2, z: 0.46666667}\n");
                sb.Append("    shadowmaskMode: 0\n");
                sb.Append("    skinWeights: ").Append(p.Skin).Append('\n');
                sb.Append("    globalTextureMipmapLimit: 0\n");
                sb.Append("    textureMipmapLimitSettings: []\n");
                sb.Append("    anisotropicTextures: ").Append(p.Aniso).Append('\n');
                sb.Append("    antiAliasing: ").Append(p.Aa).Append('\n');
                sb.Append("    softParticles: ").Append(p.Soft).Append('\n');
                sb.Append("    softVegetation: ").Append(p.Soft).Append('\n');
                sb.Append("    realtimeReflectionProbes: ").Append(p.Soft).Append('\n');
                sb.Append("    billboardsFaceCameraPosition: ").Append(p.Soft).Append('\n');
                sb.Append("    useLegacyDetailDistribution: 0\n");
                sb.Append("    adaptiveVsync: 0\n");
                sb.Append("    vSyncCount: ").Append(p.Vsync).Append('\n');
                sb.Append("    realtimeGICPUUsage: 25\n");
                sb.Append("    adaptiveVsyncExtraA: 0\n");
                sb.Append("    adaptiveVsyncExtraB: 0\n");
                sb.Append("    lodBias: ").Append(p.Lod.ToString(CultureInfo.InvariantCulture)).Append('\n');
                sb.Append("    maximumLODLevel: 0\n");
                sb.Append("    enableLODCrossFade: 1\n");
                sb.Append("    streamingMipmapsActive: 0\n");
                sb.Append("    streamingMipmapsAddAllCameras: 1\n");
                sb.Append("    streamingMipmapsMemoryBudget: 512\n");
                sb.Append("    streamingMipmapsRenderersPerFrame: 512\n");
                sb.Append("    streamingMipmapsMaxLevelReduction: 2\n");
                sb.Append("    streamingMipmapsMaxFileIORequests: 1024\n");
                sb.Append("    particleRaycastBudget: 4096\n");
                sb.Append("    asyncUploadTimeSlice: 2\n");
                sb.Append("    asyncUploadBufferSize: 16\n");
                sb.Append("    asyncUploadPersistentBuffer: 1\n");
                sb.Append("    resolutionScalingFixedDPIFactor: 1\n");
                sb.Append("    customRenderPipeline: {fileID: 0}\n");
                sb.Append("    terrainQualityOverrides: 0\n");
                sb.Append("    terrainPixelError: 1\n");
                sb.Append("    terrainDetailDensityScale: 1\n");
                sb.Append("    terrainBasemapDistance: 1000\n");
                sb.Append("    terrainDetailDistance: 80\n");
                sb.Append("    terrainTreeDistance: 5000\n");
                sb.Append("    terrainBillboardStart: 50\n");
                sb.Append("    terrainFadeLength: 5\n");
                sb.Append("    terrainMaxTrees: 50\n");
                sb.Append("    excludedTargetPlatforms: []\n");
            }
            File.WriteAllText(path, sb.ToString());
        }

        // ── Player Settings ───────────────────────────────────────────────────────────────────

        static JsonNode HandlePlayerSettingsGet(JsonElement args)
        {
            var res = PlayerSettingsJson();
            res["runInBackground"] = PlayerSettings.runInBackground;
            res["fullScreenMode"] = PlayerSettings.fullScreenMode.ToString();
            res["colorSpace"] = QualitySettings.activeColorSpace.ToString();
            return res;
        }

        static JsonNode HandlePlayerSettingsSet(JsonElement args)
        {
            RequireEditMode("player_settings_set");
            RequireWritableProject("player_settings_set");

            string productName = GetString(args, "productName");
            string companyName = GetString(args, "companyName");
            string bundleVersion = GetString(args, "bundleVersion");
            int? width = GetInt(args, "defaultScreenWidth");
            int? height = GetInt(args, "defaultScreenHeight");
            if (width.HasValue && width.Value <= 0)
                throw new McpError("invalid_argument", $"defaultScreenWidth must be > 0, got {width.Value}.");
            if (height.HasValue && height.Value <= 0)
                throw new McpError("invalid_argument", $"defaultScreenHeight must be > 0, got {height.Value}.");

            bool? runInBackground = GetBool(args, "runInBackground");
            FullScreenMode? fullScreenMode = ParseOptionalEnumArg<FullScreenMode>(args, "fullScreenMode");
            ColorSpace? colorSpace = ParseOptionalEnumArg<ColorSpace>(args, "colorSpace");
            if (colorSpace.HasValue && colorSpace.Value == ColorSpace.Uninitialized)
                throw new McpError("invalid_argument", "colorSpace must be 'Gamma' or 'Linear'.");

            bool hasDefines = TryProp(args, "scriptingDefineSymbols", out var defsEl) && defsEl.ValueKind != JsonValueKind.Null;
            string definesStr = null;
            if (hasDefines)
            {
                if (defsEl.ValueKind == JsonValueKind.String)
                {
                    definesStr = defsEl.GetString() ?? "";
                }
                else if (defsEl.ValueKind == JsonValueKind.Array)
                {
                    var syms = new List<string>();
                    foreach (var s in defsEl.EnumerateArray())
                    {
                        if (s.ValueKind != JsonValueKind.String)
                            throw new McpError("type_mismatch", "scriptingDefineSymbols array entries must be strings.");
                        if (!string.IsNullOrEmpty(s.GetString())) syms.Add(s.GetString());
                    }
                    definesStr = string.Join(";", syms);
                }
                else
                {
                    throw new McpError("type_mismatch", "'scriptingDefineSymbols' must be a semicolon-separated string or string array.");
                }
            }

            if (productName == null && companyName == null && bundleVersion == null
                && !width.HasValue && !height.HasValue && !runInBackground.HasValue
                && !fullScreenMode.HasValue && !colorSpace.HasValue && !hasDefines)
            {
                throw new McpError("invalid_argument", "player_settings_set requires at least one setting to update.");
            }

            EnsureProjectSettingsExists();

            if (productName != null) PlayerSettings.productName = productName;
            if (companyName != null) PlayerSettings.companyName = companyName;
            if (bundleVersion != null)
            {
                PlayerSettings.bundleVersion = bundleVersion;
                SettingsAssets.Edit("ProjectSettings", body => body.Set("bundleVersion", YText.Scalar(UnityYamlWriter.Scalar(bundleVersion))));
            }
            if (width.HasValue)
            {
                PlayerSettings.defaultScreenWidth = width.Value;
                SettingsAssets.Edit("ProjectSettings", body => body.Set("defaultScreenWidth", YText.Scalar(width.Value.ToString(CultureInfo.InvariantCulture))));
            }
            if (height.HasValue)
            {
                PlayerSettings.defaultScreenHeight = height.Value;
                SettingsAssets.Edit("ProjectSettings", body => body.Set("defaultScreenHeight", YText.Scalar(height.Value.ToString(CultureInfo.InvariantCulture))));
            }
            if (runInBackground.HasValue)
            {
                Application.Internal_SyncRunInBackground(runInBackground.Value);
                SettingsAssets.Edit("ProjectSettings", body => body.Set("runInBackground", YText.Scalar(runInBackground.Value ? "1" : "0")));
            }
            if (fullScreenMode.HasValue)
            {
                PlayerSettings.fullScreenMode = fullScreenMode.Value;
                SettingsAssets.Edit("ProjectSettings", body => body.Set("fullscreenMode", YText.Scalar(((int)fullScreenMode.Value).ToString(CultureInfo.InvariantCulture))));
            }
            if (colorSpace.HasValue)
            {
                QualitySettings.s_ColorSpace = colorSpace.Value;
                SettingsAssets.Edit("ProjectSettings", body => body.Set("m_ActiveColorSpace", YText.Scalar(((int)colorSpace.Value).ToString(CultureInfo.InvariantCulture))));
            }
            if (hasDefines)
            {
                var target = ResolveNamedBuildTarget(GetString(args, "buildTarget", "Standalone"));
                if (Native.IsReady)
                {
                    PlayerSettings.SetScriptingDefineSymbols(target, definesStr ?? "");
                }
                else
                {
                    string targetName = target.TargetName ?? "Standalone";
                    SettingsAssets.Edit("ProjectSettings", body =>
                    {
                        var map = body.Get("scriptingDefineSymbols");
                        if (map == null || map.Kind != YKind.Map)
                        {
                            map = YText.Map();
                            body.Set("scriptingDefineSymbols", map);
                        }
                        map.Flow = false;
                        map.Raw = null;
                        SettingsAssets.SetInOrdinalOrder(map, targetName, YText.Scalar(UnityYamlWriter.Scalar(definesStr ?? "")));
                    });
                    var bodyNode = SettingsAssets.ReadBody("ProjectSettings")?.ToNode();
                    if (bodyNode != null) PlayerSettings.SyncFromProjectSettings(bodyNode);
                }
            }

            SettingsAssets.Save();

            var res = (JsonObject)HandlePlayerSettingsGet(args);
            res["saved"] = true;
            return res;
        }

        static void EnsureProjectSettingsExists()
        {
            if (ProjectInfo.ReadOnly || string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return;
            var dir = Path.Combine(ProjectInfo.ProjectPath, "ProjectSettings");
            var path = Path.Combine(dir, "ProjectSettings.asset");
            if (File.Exists(path)) return;
            Directory.CreateDirectory(dir);
            string guid = Guid.NewGuid().ToString("N");
            string content =
                "%YAML 1.1\n" +
                "%TAG !u! tag:unity3d.com,2011:\n" +
                "--- !u!129 &1\n" +
                "PlayerSettings:\n" +
                "  m_ObjectHideFlags: 0\n" +
                "  serializedVersion: 28\n" +
                $"  productGUID: {guid}\n" +
                $"  companyName: {UnityYamlWriter.Scalar(ProjectInfo.CompanyName ?? "DefaultCompany")}\n" +
                $"  productName: {UnityYamlWriter.Scalar(ProjectInfo.ProductName ?? "UnboundProject")}\n" +
                $"  bundleVersion: {UnityYamlWriter.Scalar(ProjectInfo.BundleVersion ?? "0.1")}\n" +
                "  defaultScreenWidth: 1024\n" +
                "  defaultScreenHeight: 768\n" +
                "  runInBackground: 1\n" +
                "  fullscreenMode: 1\n" +
                "  m_ActiveColorSpace: 0\n" +
                "  scriptingDefineSymbols: {}\n";
            File.WriteAllText(path, content);
        }

        static int RequireIntArg(JsonElement obj, string name)
        {
            if (!TryProp(obj, name, out var el))
                throw new McpError("invalid_argument", $"Missing required integer parameter '{name}'.");
            if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out int val))
                throw new McpError("type_mismatch", $"Parameter '{name}' must be an integer.");
            return val;
        }
    }
}
