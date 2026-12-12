using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

using Unbound.Runtime;

namespace Unbound.Mcp
{
    using Editor = UnityEditor.Editor;
    using EditorGuiStream = Unbound.Editor.EditorGuiStream;
    using EditorSession = Unbound.Editor.EditorSession;
    using EditModeView = Unbound.Editor.EditModeView;
    internal static partial class EditMcpBridge
    {
        // ── Section 6a: Assets & Importers ────────────────────────────────────────────────────

        static JsonNode HandleAssetList(JsonElement args)
        {
            string folder = GetString(args, "folder", "Assets")?.Replace('\\', '/').TrimEnd('/') ?? "Assets";
            string pattern = GetString(args, "pattern");
            string typeFilter = GetString(args, "type");
            int offset = Math.Max(0, GetInt(args, "offset") ?? 0);
            int limit = Math.Clamp(GetInt(args, "limit") ?? 200, 1, 5000);

            Regex globRegex = !string.IsNullOrEmpty(pattern) ? GlobToRegex(pattern) : null;
            var allPaths = AssetDatabase.GetAllAssetPaths();
            var filtered = new List<string>();
            string prefix = string.IsNullOrEmpty(folder) ? "" : folder + "/";

            foreach (var p in allPaths)
            {
                if (string.IsNullOrEmpty(p)) continue;
                if (!string.IsNullOrEmpty(folder)
                    && !string.Equals(p, folder, StringComparison.OrdinalIgnoreCase)
                    && !p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (globRegex != null && !globRegex.IsMatch(p) && !globRegex.IsMatch(Path.GetFileName(p)))
                    continue;
                if (!string.IsNullOrEmpty(typeFilter))
                {
                    var mainType = AssetDatabase.GetMainAssetTypeAtPath(p);
                    if (mainType == null
                        || (!string.Equals(mainType.Name, typeFilter, StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(mainType.FullName, typeFilter, StringComparison.OrdinalIgnoreCase)))
                        continue;
                }
                filtered.Add(p);
            }
            filtered.Sort(StringComparer.OrdinalIgnoreCase);

            var arr = new JsonArray();
            int end = Math.Min(filtered.Count, offset + limit);
            for (int i = offset; i < end; i++)
            {
                var p = filtered[i];
                var t = AssetDatabase.GetMainAssetTypeAtPath(p);
                arr.Add(new JsonObject
                {
                    ["path"] = p,
                    ["guid"] = AssetDatabase.AssetPathToGUID(p),
                    ["type"] = t?.Name ?? (AssetDatabase.IsValidFolder(p) ? "DefaultAsset" : "Object"),
                    ["isFolder"] = AssetDatabase.IsValidFolder(p),
                });
            }

            return new JsonObject
            {
                ["total"] = filtered.Count,
                ["offset"] = offset,
                ["limit"] = limit,
                ["assets"] = arr,
            };
        }

        static JsonNode HandleAssetFind(JsonElement args)
        {
            string guidArg = GetString(args, "guid");
            if (!string.IsNullOrEmpty(guidArg))
            {
                string path = AssetDatabase.GUIDToAssetPath(guidArg);
                var single = new JsonArray();
                if (!string.IsNullOrEmpty(path))
                    single.Add(BuildAssetSummary(path, guidArg));
                return new JsonObject
                {
                    ["total"] = single.Count,
                    ["offset"] = 0,
                    ["limit"] = 1,
                    ["assets"] = single,
                };
            }

            var filterParts = new List<string>();
            if (GetString(args, "query") is string q && !string.IsNullOrEmpty(q)) filterParts.Add(q);
            if (GetString(args, "type") is string t && !string.IsNullOrEmpty(t)) filterParts.Add("t:" + t);
            if (TryProp(args, "labels", out var labelsEl) && labelsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var l in labelsEl.EnumerateArray())
                    if (l.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(l.GetString()))
                        filterParts.Add("l:" + l.GetString());
            }

            string[] folders = null;
            if (TryProp(args, "folders", out var foldersEl) && foldersEl.ValueKind == JsonValueKind.Array)
            {
                folders = foldersEl.EnumerateArray()
                    .Where(e => e.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(e.GetString()))
                    .Select(e => e.GetString().Replace('\\', '/'))
                    .ToArray();
            }
            else if (GetString(args, "folder") is string singleFolder && !string.IsNullOrEmpty(singleFolder))
            {
                folders = new[] { singleFolder.Replace('\\', '/') };
            }

            string filter = string.Join(" ", filterParts);
            var guids = folders != null && folders.Length > 0
                ? AssetDatabase.FindAssets(filter, folders)
                : AssetDatabase.FindAssets(filter);

            int offset = Math.Max(0, GetInt(args, "offset") ?? 0);
            int limit = Math.Clamp(GetInt(args, "limit") ?? 200, 1, 5000);
            var results = new JsonArray();
            int end = Math.Min(guids.Length, offset + limit);
            for (int i = offset; i < end; i++)
            {
                var p = AssetDatabase.GUIDToAssetPath(guids[i]);
                if (!string.IsNullOrEmpty(p))
                    results.Add(BuildAssetSummary(p, guids[i]));
            }

            return new JsonObject
            {
                ["total"] = guids.Length,
                ["offset"] = offset,
                ["limit"] = limit,
                ["assets"] = results,
            };
        }

        static JsonNode HandleAssetInfo(JsonElement args)
        {
            string path = GetString(args, "path")?.Replace('\\', '/');
            string guid = GetString(args, "guid");
            if (string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(guid))
                path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path))
                throw new McpError("invalid_argument", "Provide 'path' or 'guid'.");
            if (!AssetDatabase.AssetPathExists(path))
                throw new McpError("not_found", $"Asset '{path}' does not exist.");

            guid ??= AssetDatabase.AssetPathToGUID(path);
            var info = BuildAssetSummary(path, guid);
            var importer = AssetImporter.GetAtPath(path);
            info["importerType"] = importer?.GetType().FullName;

            var mainAsset = AssetDatabase.LoadMainAssetAtPath(path);
            var labelsArr = new JsonArray();
            if (mainAsset != null)
            {
                foreach (var label in AssetDatabase.GetLabels(mainAsset))
                    labelsArr.Add(label);
            }
            info["labels"] = labelsArr;

            if (GetBool(args, "includeDependencies") ?? true)
            {
                bool recursive = GetBool(args, "recursiveDependencies") ?? true;
                var depsArr = new JsonArray();
                foreach (var dep in AssetDatabase.GetDependencies(path, recursive))
                    if (!string.Equals(dep, path, StringComparison.OrdinalIgnoreCase))
                        depsArr.Add(dep);
                info["dependencies"] = depsArr;
            }
            return info;
        }

        static JsonObject BuildAssetSummary(string path, string guid)
        {
            var mainType = AssetDatabase.GetMainAssetTypeAtPath(path);
            return new JsonObject
            {
                ["path"] = path,
                ["guid"] = guid ?? AssetDatabase.AssetPathToGUID(path),
                ["type"] = mainType?.FullName ?? mainType?.Name ?? (AssetDatabase.IsValidFolder(path) ? "UnityEditor.DefaultAsset" : "UnityEngine.Object"),
                ["shortType"] = mainType?.Name ?? (AssetDatabase.IsValidFolder(path) ? "DefaultAsset" : "Object"),
                ["isFolder"] = AssetDatabase.IsValidFolder(path),
            };
        }

        static JsonNode HandleAssetCreate(JsonElement args)
        {
            RequireEditMode("asset_create");
            string kind = RequireString(args, "kind").ToLowerInvariant();
            string path = ValidateProjectAssetPath(RequireString(args, "path"));
            bool overwrite = GetBool(args, "overwrite") ?? false;

            switch (kind)
            {
                case "folder":
                {
                    var guid = EnsureFolderPath(path);
                    return new JsonObject
                    {
                        ["created"] = true,
                        ["kind"] = "folder",
                        ["path"] = path,
                        ["guid"] = guid,
                        ["isFolder"] = true,
                        ["shortType"] = "DefaultAsset",
                        ["type"] = "UnityEditor.DefaultAsset",
                    };
                }
                case "material":
                {
                    if (!path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
                        throw new McpError("invalid_argument", "Material path must end with '.mat'.");
                    EnsureParentFolderExists(path);
                    if (overwrite && AssetDatabase.AssetPathExists(path)) AssetDatabase.DeleteAsset(path);
                    string shaderName = GetString(args, "shader", "Standard");
                    var shader = Shader.Find(shaderName);
                    if (shader == null)
                        throw new McpError("not_found", $"Shader '{shaderName}' was not found.");
                    var mat = new Material(shader) { name = Path.GetFileNameWithoutExtension(path) };
                    AssetDatabase.CreateAsset(mat, path);
                    AssetDatabase.SaveAssets();
                    return BuildAssetSummary(path, AssetDatabase.AssetPathToGUID(path));
                }
                case "scriptableobject":
                {
                    if (!path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
                        throw new McpError("invalid_argument", "ScriptableObject path must end with '.asset'.");
                    string typeName = RequireString(args, "typeName");
                    var type = ResolveType(typeName, typeof(ScriptableObject));
                    if (type.IsAbstract)
                        throw new McpError("invalid_argument", $"Cannot create abstract ScriptableObject '{type.FullName}'.");
                    EnsureParentFolderExists(path);
                    if (overwrite && AssetDatabase.AssetPathExists(path)) AssetDatabase.DeleteAsset(path);
                    var inst = ScriptableObject.CreateInstance(type);
                    if (inst == null)
                        throw new McpError("invalid_operation", $"Failed to instantiate ScriptableObject '{type.FullName}'.");
                    inst.name = Path.GetFileNameWithoutExtension(path);
                    AssetDatabase.CreateAsset(inst, path);
                    AssetDatabase.SaveAssets();
                    return BuildAssetSummary(path, AssetDatabase.AssetPathToGUID(path));
                }
                case "animationclip":
                {
                    if (!path.EndsWith(".anim", StringComparison.OrdinalIgnoreCase))
                        throw new McpError("invalid_argument", "AnimationClip path must end with '.anim'.");
                    EnsureParentFolderExists(path);
                    if (overwrite && AssetDatabase.AssetPathExists(path)) AssetDatabase.DeleteAsset(path);
                    var clip = new AnimationClip { name = Path.GetFileNameWithoutExtension(path) };
                    AssetDatabase.CreateAsset(clip, path);
                    AssetDatabase.SaveAssets();
                    return BuildAssetSummary(path, AssetDatabase.AssetPathToGUID(path));
                }
                case "prefab":
                {
                    if (!path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                        throw new McpError("invalid_argument", "Prefab path must end with '.prefab'.");
                    EnsureParentFolderExists(path);
                    var temp = new GameObject(Path.GetFileNameWithoutExtension(path));
                    try
                    {
                        var saved = PrefabUtility.SaveAsPrefabAsset(temp, path, out bool ok);
                        if (!ok || saved == null)
                            throw new McpError("save_failed", $"Failed to create prefab '{path}'.");
                    }
                    finally { Object.DestroyImmediate(temp); }
                    return BuildAssetSummary(path, AssetDatabase.AssetPathToGUID(path));
                }
                case "script":
                case "text":
                {
                    EnsureParentFolderExists(path);
                    var full = Path.Combine(ProjectInfo.ProjectPath, path);
                    if (!overwrite && File.Exists(full))
                        throw new McpError("already_exists", $"File '{path}' already exists. Pass overwrite: true to replace it.");
                    string contents = GetString(args, "contents");
                    if (contents == null)
                    {
                        string clsName = Path.GetFileNameWithoutExtension(path);
                        contents = kind == "script"
                            ? $"using UnityEngine;\n\npublic class {clsName} : MonoBehaviour\n{{\n}}\n"
                            : "";
                    }
                    File.WriteAllText(full, contents);
                    AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                    return BuildAssetSummary(path, AssetDatabase.AssetPathToGUID(path));
                }
                default:
                    throw new McpError("invalid_argument", $"Unsupported asset kind '{kind}'. Expected folder, material, scriptableObject, script, animationClip, prefab, or text.");
            }
        }

        static JsonNode HandleAssetCopy(JsonElement args)
        {
            RequireEditMode("asset_copy");
            string src = ValidateProjectAssetPath(RequireString(args, "sourcePath"), "sourcePath");
            string dst = ValidateProjectAssetPath(RequireString(args, "destPath"), "destPath");
            if (!AssetDatabase.AssetPathExists(src))
                throw new McpError("not_found", $"Source asset '{src}' does not exist.");
            EnsureParentFolderExists(dst);
            if (!AssetDatabase.CopyAsset(src, dst))
                throw new McpError("invalid_operation", $"Failed to copy asset '{src}' to '{dst}'.");
            return BuildAssetSummary(dst, AssetDatabase.AssetPathToGUID(dst));
        }

        static JsonNode HandleAssetMove(JsonElement args)
        {
            RequireEditMode("asset_move");
            string src = ValidateProjectAssetPath(RequireString(args, "sourcePath"), "sourcePath");
            string dst = ValidateProjectAssetPath(RequireString(args, "destPath"), "destPath");
            if (!AssetDatabase.AssetPathExists(src))
                throw new McpError("not_found", $"Source asset '{src}' does not exist.");
            EnsureParentFolderExists(dst);
            string err = AssetDatabase.MoveAsset(src, dst);
            if (!string.IsNullOrEmpty(err))
                throw new McpError("invalid_operation", $"Failed to move asset '{src}' to '{dst}': {err}");
            return BuildAssetSummary(dst, AssetDatabase.AssetPathToGUID(dst));
        }

        static JsonNode HandleAssetDelete(JsonElement args)
        {
            RequireEditMode("asset_delete");
            string path = ValidateProjectAssetPath(RequireString(args, "path"));
            if (!AssetDatabase.AssetPathExists(path))
                throw new McpError("not_found", $"Asset '{path}' does not exist.");
            if (!AssetDatabase.DeleteAsset(path))
                throw new McpError("invalid_operation", $"Failed to delete asset '{path}'.");
            return new JsonObject
            {
                ["deleted"] = true,
                ["path"] = path,
            };
        }

        static JsonNode HandleAssetPropertyGet(JsonElement args)
        {
            string path = RequireString(args, "path").Replace('\\', '/');
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            if (asset == null)
                throw new McpError("not_found", $"Could not load asset at '{path}'.");
            string propPath = GetString(args, "propertyPath");
            if (asset is Material mat && !string.IsNullOrEmpty(propPath) && TryReadMaterialShaderProperty(mat, propPath, out var shaderPropNode))
            {
                shaderPropNode["assetPath"] = path;
                return shaderPropNode;
            }
            var res = ReadSerializedProperties(asset, propPath);
            if (asset is Material matAll && string.IsNullOrEmpty(propPath))
                res["shaderProperties"] = ReadMaterialShaderSummary(matAll);
            return res;
        }

        static JsonNode HandleAssetPropertySet(JsonElement args)
        {
            RequireEditMode("asset_property_set");
            string path = RequireString(args, "path").Replace('\\', '/');
            var asset = AssetDatabase.LoadMainAssetAtPath(path);
            if (asset == null)
                throw new McpError("not_found", $"Could not load asset at '{path}'.");
            string propPath = RequireString(args, "propertyPath");
            if (!TryProp(args, "value", out var valEl))
                throw new McpError("invalid_argument", "Missing required parameter 'value'.");

            JsonObject result;
            if (asset is Material mat && TryWriteMaterialShaderProperty(mat, propPath, valEl, out var matRes))
            {
                result = matRes;
            }
            else
            {
                result = WriteSerializedProperty(asset, propPath, valEl, withUndo: true);
            }
            EditorUtility.SetDirty(asset);
            bool save = GetBool(args, "save") ?? true;
            if (save) AssetDatabase.SaveAssetIfDirty(asset);
            result["assetPath"] = path;
            result["saved"] = save;
            return result;
        }

        static JsonObject ReadMaterialShaderSummary(Material mat)
        {
            var summary = new JsonObject();
            var shader = mat.shader;
            if (shader != null && !shader.m_Destroyed)
            {
                int count = shader.GetPropertyCount();
                for (int i = 0; i < count; i++)
                {
                    string name = shader.GetPropertyName(i);
                    var pt = shader.GetPropertyType(i);
                    JsonNode val = pt switch
                    {
                        UnityEngine.Rendering.ShaderPropertyType.Color => ToJson(mat.GetColor(name)),
                        UnityEngine.Rendering.ShaderPropertyType.Vector => ToJson(mat.GetVector(name)),
                        UnityEngine.Rendering.ShaderPropertyType.Float or UnityEngine.Rendering.ShaderPropertyType.Range => JsonValue.Create(mat.GetFloat(name)),
                        UnityEngine.Rendering.ShaderPropertyType.Int => JsonValue.Create(mat.GetInteger(name)),
                        UnityEngine.Rendering.ShaderPropertyType.Texture => SerializeObjectReference(mat.GetTexture(name)),
                        _ => null,
                    };
                    summary[name] = new JsonObject
                    {
                        ["type"] = pt.ToString(),
                        ["value"] = val,
                    };
                }
            }
            return summary;
        }

        static bool TryFindMaterialShaderPropertyType(Material mat, string propName, out UnityEngine.Rendering.ShaderPropertyType propType)
        {
            propType = default;
            if (mat == null || string.IsNullOrEmpty(propName) || propName.Contains('.')) return false;
            var shader = mat.shader;
            if (shader != null && !shader.m_Destroyed)
            {
                int idx = shader.FindPropertyIndex(propName);
                if (idx >= 0)
                {
                    propType = shader.GetPropertyType(idx);
                    return true;
                }
            }
            if (mat.HasProperty(propName))
            {
                if (mat.HasColor(propName)) { propType = UnityEngine.Rendering.ShaderPropertyType.Color; return true; }
                if (mat.HasFloat(propName)) { propType = UnityEngine.Rendering.ShaderPropertyType.Float; return true; }
                if (mat.HasVector(propName)) { propType = UnityEngine.Rendering.ShaderPropertyType.Vector; return true; }
                if (mat.HasTexture(propName)) { propType = UnityEngine.Rendering.ShaderPropertyType.Texture; return true; }
                if (mat.HasInteger(propName)) { propType = UnityEngine.Rendering.ShaderPropertyType.Int; return true; }
            }
            return false;
        }

        static bool TryReadMaterialShaderProperty(Material mat, string propName, out JsonObject result)
        {
            result = null;
            if (!TryFindMaterialShaderPropertyType(mat, propName, out var pt)) return false;
            JsonNode val = pt switch
            {
                UnityEngine.Rendering.ShaderPropertyType.Color => ToJson(mat.GetColor(propName)),
                UnityEngine.Rendering.ShaderPropertyType.Vector => ToJson(mat.GetVector(propName)),
                UnityEngine.Rendering.ShaderPropertyType.Float or UnityEngine.Rendering.ShaderPropertyType.Range => JsonValue.Create(mat.GetFloat(propName)),
                UnityEngine.Rendering.ShaderPropertyType.Int => JsonValue.Create(mat.GetInteger(propName)),
                UnityEngine.Rendering.ShaderPropertyType.Texture => SerializeObjectReference(mat.GetTexture(propName)),
                _ => null,
            };
            result = new JsonObject
            {
                ["targetId"] = MakeHandle(mat),
                ["targetType"] = mat.GetType().FullName ?? nameof(Material),
                ["propertyPath"] = propName,
                ["propertyType"] = pt.ToString(),
                ["value"] = val,
            };
            return true;
        }

        static bool TryWriteMaterialShaderProperty(Material mat, string propName, JsonElement valEl, out JsonObject result)
        {
            result = null;
            if (!TryFindMaterialShaderPropertyType(mat, propName, out var pt)) return false;
            switch (pt)
            {
                case UnityEngine.Rendering.ShaderPropertyType.Color:
                {
                    var c = ParseColor(valEl, propName);
                    Undo.RecordObject(mat, $"Set Material {propName}");
                    mat.SetColor(propName, c);
                    break;
                }
                case UnityEngine.Rendering.ShaderPropertyType.Vector:
                {
                    var v = ParseVector4(valEl, propName);
                    Undo.RecordObject(mat, $"Set Material {propName}");
                    mat.SetVector(propName, v);
                    break;
                }
                case UnityEngine.Rendering.ShaderPropertyType.Float:
                case UnityEngine.Rendering.ShaderPropertyType.Range:
                {
                    var f = ReadFloat(valEl, propName);
                    Undo.RecordObject(mat, $"Set Material {propName}");
                    mat.SetFloat(propName, f);
                    break;
                }
                case UnityEngine.Rendering.ShaderPropertyType.Int:
                {
                    var i = ReadInt(valEl, propName);
                    Undo.RecordObject(mat, $"Set Material {propName}");
                    mat.SetInteger(propName, i);
                    break;
                }
                case UnityEngine.Rendering.ShaderPropertyType.Texture:
                {
                    var obj = ResolveObjectReferenceValue(valEl, propName);
                    if (obj != null && obj is not Texture)
                        throw new McpError("type_mismatch", $"Material texture property '{propName}' requires a Texture asset, got {obj.GetType().Name}.");
                    Undo.RecordObject(mat, $"Set Material {propName}");
                    mat.SetTexture(propName, obj as Texture);
                    break;
                }
                default:
                    return false;
            }
            if (!TryReadMaterialShaderProperty(mat, propName, out result) || result == null)
            {
                result = new JsonObject
                {
                    ["targetId"] = MakeHandle(mat),
                    ["targetType"] = mat.GetType().FullName ?? nameof(Material),
                    ["propertyPath"] = propName,
                    ["propertyType"] = pt.ToString(),
                };
            }
            result["applied"] = true;
            return true;
        }

        static JsonNode HandleImporterGet(JsonElement args)
        {
            string path = RequireString(args, "path").Replace('\\', '/');
            var importer = AssetImporter.GetAtPath(path);
            if (importer == null)
                throw new McpError("not_found", $"No AssetImporter found for '{path}'.");
            var res = ReadSerializedProperties(importer, GetString(args, "propertyPath"));
            res["assetPath"] = path;
            res["importerType"] = importer.GetType().FullName;
            return res;
        }

        static JsonNode HandleImporterSet(JsonElement args)
        {
            RequireEditMode("importer_set");
            string path = RequireString(args, "path").Replace('\\', '/');
            var importer = AssetImporter.GetAtPath(path);
            if (importer == null)
                throw new McpError("not_found", $"No AssetImporter found for '{path}'.");
            bool reimport = GetBool(args, "reimport") ?? true;

            var updatedPaths = new JsonArray();
            using (var so = new SerializedObject(importer))
            {
                so.Update();
                if (TryProp(args, "properties", out var propsObj) && propsObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (var kv in propsObj.EnumerateObject())
                    {
                        var prop = so.FindProperty(kv.Name);
                        if (prop == null)
                            throw new McpError("not_found", $"Importer property '{kv.Name}' not found on {importer.GetType().Name}.");
                        ApplyJsonToProperty(prop, kv.Value, kv.Name);
                        updatedPaths.Add(kv.Name);
                    }
                }
                else
                {
                    string propPath = RequireString(args, "propertyPath");
                    if (!TryProp(args, "value", out var valEl))
                        throw new McpError("invalid_argument", "Provide 'properties' object or 'propertyPath' + 'value'.");
                    var prop = so.FindProperty(propPath);
                    if (prop == null)
                        throw new McpError("not_found", $"Importer property '{propPath}' not found on {importer.GetType().Name}.");
                    ApplyJsonToProperty(prop, valEl, propPath);
                    updatedPaths.Add(propPath);
                }
                so.ApplyModifiedProperties();
            }

            if (reimport) importer.SaveAndReimport();
            else AssetDatabase.WriteImportSettingsIfDirty(path);

            return new JsonObject
            {
                ["assetPath"] = path,
                ["importerType"] = importer.GetType().FullName,
                ["reimported"] = reimport,
                ["updated"] = updatedPaths,
            };
        }

        static JsonNode HandleAssetRefresh(JsonElement args)
        {
            AssetDatabase.Refresh(ImportAssetOptions.Default);
            return new JsonObject
            {
                ["refreshed"] = true,
            };
        }

        static JsonNode HandleAssetReimport(JsonElement args)
        {
            string path = RequireString(args, "path").Replace('\\', '/');
            if (!AssetDatabase.AssetPathExists(path))
                throw new McpError("not_found", $"Asset '{path}' does not exist.");
            AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
            return BuildAssetSummary(path, AssetDatabase.AssetPathToGUID(path));
        }

        internal static string ValidateProjectAssetPath(string rawPath, string paramName = "path")
        {
            var normalized = (rawPath ?? "").Replace('\\', '/').Trim();
            if (!normalized.StartsWith("Assets/", StringComparison.Ordinal)
                && !normalized.StartsWith("Packages/", StringComparison.Ordinal)
                && !string.Equals(normalized, "Assets", StringComparison.Ordinal))
                throw new McpError("invalid_argument", $"Parameter '{paramName}' ('{rawPath}') must stay under 'Assets/' or 'Packages/'.");

            var segments = normalized.Split('/');
            for (int i = 0; i < segments.Length; i++)
                if (segments[i] == "..")
                    throw new McpError("invalid_argument", $"Parameter '{paramName}' ('{rawPath}') must not contain '..' traversal segments.");

            if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath))
            {
                var rootFull = Path.GetFullPath(ProjectInfo.ProjectPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                var candidateFull = Path.GetFullPath(Path.Combine(ProjectInfo.ProjectPath, normalized));
                if (!candidateFull.StartsWith(rootFull, StringComparison.Ordinal))
                    throw new McpError("invalid_argument", $"Parameter '{paramName}' ('{rawPath}') resolves outside the project directory.");
            }
            return normalized;
        }

        internal static void EnsureParentFolderExists(string assetPath)
        {
            var normalized = assetPath.Replace('\\', '/');
            int slash = normalized.LastIndexOf('/');
            if (slash > 0) EnsureFolderPath(normalized.Substring(0, slash));
        }

        internal static string EnsureFolderPath(string folderPath)
        {
            var normalized = folderPath.Replace('\\', '/').TrimEnd('/');
            if (AssetDatabase.IsValidFolder(normalized))
                return AssetDatabase.AssetPathToGUID(normalized);

            var parts = normalized.Split('/');
            if (parts.Length == 0 || (parts[0] != "Assets" && parts[0] != "Packages"))
                throw new McpError("invalid_argument", $"Folder path '{folderPath}' must start with 'Assets' or 'Packages'.");

            string current = parts[0];
            string guid = AssetDatabase.AssetPathToGUID(current);
            for (int i = 1; i < parts.Length; i++)
            {
                string next = current + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next))
                {
                    guid = AssetDatabase.CreateFolder(current, parts[i]);
                    if (string.IsNullOrEmpty(guid) && !Native.IsReady && !string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                        Directory.CreateDirectory(Path.Combine(ProjectInfo.ProjectPath, next));
                }
                else
                {
                    guid = AssetDatabase.AssetPathToGUID(next);
                }
                current = next;
            }
            return guid;
        }

        static Regex GlobToRegex(string glob)
        {
            var escaped = Regex.Escape(glob).Replace("\\*", ".*").Replace("\\?", ".");
            return new Regex("^" + escaped + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
    }
}
