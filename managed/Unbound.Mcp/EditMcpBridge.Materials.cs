using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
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
        // ── Section 23: Material & Shader Authoring ───────────────────────────────────────────

        static readonly Regex s_ShaderHeaderRegex = new Regex(
            @"^\s*Shader\s+""([^""]+)""",
            RegexOptions.Compiled | RegexOptions.Multiline);

        static readonly string[] s_FallbackBuiltinShaderNames =
        {
            "Standard",
            "Standard (Specular setup)",
            "Unlit/Color",
            "Unlit/Texture",
            "Unlit/Transparent",
            "Unlit/Transparent Cutout",
            "Sprites/Default",
            "Sprites/Diffuse",
            "Sprites/Mask",
            "UI/Default",
            "Particles/Standard Unlit",
            "Particles/Standard Surface",
            "Legacy Shaders/Diffuse",
            "Legacy Shaders/Specular",
            "Legacy Shaders/Transparent/Diffuse",
            "Skybox/Procedural",
            "Skybox/6 Sided",
            "Skybox/Cubemap",
            "Mobile/Diffuse",
            "Mobile/Unlit (Supports Lightmap)",
        };

        sealed class ParsedMaterialPropertyOp
        {
            internal string Name;
            internal ShaderPropertyType Kind;
            internal Color ColorValue;
            internal Vector4 VectorValue;
            internal float FloatValue;
            internal int IntValue;
            internal bool HasTexture;
            internal Texture TextureValue;
            internal Vector2? TextureScale;
            internal Vector2? TextureOffset;
        }

        static JsonNode HandleMaterialCreate(JsonElement args)
        {
            RequireEditMode("material_create");
            RequireWritableProject("material_create");

            string path = ValidateProjectAssetPath(RequireString(args, "path"), "path");
            if (!path.StartsWith("Assets/", StringComparison.Ordinal))
                throw new McpError("invalid_argument", $"Material path '{path}' must be under 'Assets/'.");
            if (!path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase))
                throw new McpError("invalid_argument", $"Material path '{path}' must end with '.mat'.");

            bool overwrite = GetBool(args, "overwrite") ?? false;
            if (!overwrite && AssetDatabase.AssetPathExists(path))
                throw new McpError("already_exists", $"Material '{path}' already exists. Pass overwrite: true to replace it.");

            string shaderArg = GetString(args, "shader", "Standard");
            var shader = ResolveShaderOrThrow(shaderArg, "shader");

            int? renderQueue = GetInt(args, "renderQueue");
            if (renderQueue.HasValue && (renderQueue.Value < -1 || renderQueue.Value > 5000))
                throw new McpError("invalid_argument", $"renderQueue must be -1 (shader default) or in [0, 5000], got {renderQueue.Value}.");
            bool? enableInstancing = GetBool(args, "enableInstancing");
            bool? doubleSidedGI = GetBool(args, "doubleSidedGI");
            List<string> keywords = ParseNullableStringList(args, "keywords");

            var mat = new Material(shader) { name = Path.GetFileNameWithoutExtension(path) };
            try
            {
                var propOps = ParseMaterialPropertyOps(mat, shader, args);
                ApplyMaterialPropertyOps(mat, propOps);

                if (keywords != null)
                {
                    foreach (var kw in keywords)
                        if (!string.IsNullOrEmpty(kw)) mat.EnableKeyword(kw);
                }
                if (renderQueue.HasValue) mat.renderQueue = renderQueue.Value;
                if (enableInstancing.HasValue) mat.enableInstancing = enableInstancing.Value;
                if (doubleSidedGI.HasValue) mat.doubleSidedGI = doubleSidedGI.Value;

                EnsureParentFolderExists(path);
                AssetDatabase.CreateAsset(mat, path);
                AssetDatabase.SaveAssets();

                string fullPath = string.IsNullOrEmpty(ProjectInfo.ProjectPath)
                    ? null
                    : Path.Combine(ProjectInfo.ProjectPath, path);
                if (!AssetDatabase.AssetPathExists(path) && (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath)))
                    throw new McpError("invalid_operation", $"Failed to create Material asset '{path}'.");

                var loaded = AssetDatabase.LoadAssetAtPath<Material>(path) ?? mat;
                var result = SerializeMaterialDetails(loaded, path, includeHidden: false);
                result["created"] = true;
                return result;
            }
            catch
            {
                if (mat != null && !mat.IsPersistentAsset)
                    Object.DestroyImmediate(mat);
                throw;
            }
        }

        static JsonNode HandleMaterialGet(JsonElement args)
        {
            var (mat, assetPath) = ResolveMaterialTarget(args);
            bool includeHidden = GetBool(args, "includeHidden") ?? false;
            return SerializeMaterialDetails(mat, assetPath, includeHidden);
        }

        static JsonNode HandleMaterialSet(JsonElement args)
        {
            RequireEditMode("material_set");
            var (mat, assetPath) = ResolveMaterialTarget(args);
            bool save = GetBool(args, "save") ?? true;
            if (!string.IsNullOrEmpty(assetPath))
                EnsureMutableProjectAssetPath(assetPath, "material_set");
            if (save && mat.IsPersistentAsset)
                RequireWritableProject("material_set");

            // Validate every parameter upfront before mutating the material.
            Shader nextShader = null;
            if (GetString(args, "shader") is string shaderArg && !string.IsNullOrWhiteSpace(shaderArg))
                nextShader = ResolveShaderOrThrow(shaderArg, "shader");

            var effectiveShader = nextShader ?? mat.shader;
            // When switching shaders, validate properties strictly against nextShader (not the old material's properties).
            var propOps = ParseMaterialPropertyOps(nextShader != null ? null : mat, effectiveShader, args);

            List<string> replaceKeywords = ParseNullableStringList(args, "keywords");
            List<string> enableKeywords = ParseNullableStringList(args, "enableKeywords");
            List<string> disableKeywords = ParseNullableStringList(args, "disableKeywords");
            if (replaceKeywords != null && (enableKeywords != null || disableKeywords != null))
                throw new McpError("invalid_argument", "'keywords' (full replacement) cannot be combined with 'enableKeywords' or 'disableKeywords'.");

            int? renderQueue = GetInt(args, "renderQueue");
            if (renderQueue.HasValue && (renderQueue.Value < -1 || renderQueue.Value > 5000))
                throw new McpError("invalid_argument", $"renderQueue must be -1 (shader default) or in [0, 5000], got {renderQueue.Value}.");
            bool? enableInstancing = GetBool(args, "enableInstancing");
            bool? doubleSidedGI = GetBool(args, "doubleSidedGI");

            bool hasWrites = nextShader != null || propOps.Count > 0
                || replaceKeywords != null || enableKeywords != null || disableKeywords != null
                || renderQueue.HasValue || enableInstancing.HasValue || doubleSidedGI.HasValue;

            bool saved = false;
            if (hasWrites)
            {
                var before = mat.CaptureUndoSnapshot();

                int undoGroup = BeginToolUndo(args, $"Modify Material {mat.name}");
                if (nextShader != null)
                    mat.shader = nextShader;

                ApplyMaterialPropertyOps(mat, propOps);

                if (replaceKeywords != null)
                {
                    mat.shaderKeywords = replaceKeywords.ToArray();
                }
                else
                {
                    if (enableKeywords != null)
                        foreach (var kw in enableKeywords)
                            if (!string.IsNullOrEmpty(kw)) mat.EnableKeyword(kw);
                    if (disableKeywords != null)
                        foreach (var kw in disableKeywords)
                            if (!string.IsNullOrEmpty(kw)) mat.DisableKeyword(kw);
                }

                if (renderQueue.HasValue) mat.renderQueue = renderQueue.Value;
                if (enableInstancing.HasValue) mat.enableInstancing = enableInstancing.Value;
                if (doubleSidedGI.HasValue) mat.doubleSidedGI = doubleSidedGI.Value;

                var after = mat.CaptureUndoSnapshot();
                string opName = EffectiveUndoName(args, $"Modify Material {mat.name}");
                Undo.RegisterOperation(
                    opName,
                    () =>
                    {
                        if (mat == null || mat.m_Destroyed) return;
                        mat.RestoreUndoSnapshot(before);
                        EditorUtility.SetDirty(mat);
                    },
                    () =>
                    {
                        if (mat == null || mat.m_Destroyed) return;
                        mat.RestoreUndoSnapshot(after);
                        EditorUtility.SetDirty(mat);
                    });
                EndToolUndo(undoGroup);

                EditorUtility.SetDirty(mat);
                if (save && mat.IsPersistentAsset)
                {
                    AssetDatabase.SaveAssets();
                    saved = true;
                }
            }

            var result = SerializeMaterialDetails(mat, assetPath, includeHidden: false);
            result["modified"] = hasWrites;
            result["saved"] = saved;
            return result;
        }

        static JsonNode HandleShaderList(JsonElement args)
        {
            string filter = GetString(args, "filter");
            bool includeHidden = GetBool(args, "includeHidden") ?? false;
            bool includeBuiltIn = GetBool(args, "includeBuiltIn") ?? true;
            bool includeProject = GetBool(args, "includeProject") ?? true;
            int limit = Math.Clamp(GetInt(args, "limit") ?? 500, 1, 5000);

            var entries = new Dictionary<string, (string Name, bool IsBuiltIn, string AssetPath, string Guid, bool IsSupported)>(StringComparer.Ordinal);

            // 1. Project & package .shader assets.
            if (includeProject)
            {
                var allPaths = AssetDatabase.GetAllAssetPaths();
                for (int i = 0; i < allPaths.Length; i++)
                {
                    var p = allPaths[i];
                    if (string.IsNullOrEmpty(p) || !p.EndsWith(".shader", StringComparison.OrdinalIgnoreCase)) continue;
                    string shaderName = TryReadShaderNameFromAssetFile(p) ?? Path.GetFileNameWithoutExtension(p);
                    if (string.IsNullOrEmpty(shaderName)) continue;
                    string guid = AssetDatabase.AssetPathToGUID(p);
                    entries[shaderName] = (shaderName, false, p, string.IsNullOrEmpty(guid) ? null : guid, true);
                }
            }

            // 2. Built-in and declared shaders.
            if (includeBuiltIn)
            {
                foreach (var name in ShaderDeclarations.AllShaderNames())
                {
                    if (string.IsNullOrEmpty(name) || entries.ContainsKey(name)) continue;
                    entries[name] = (name, true, null, null, true);
                }

                int shaderClassId = EngineTypes.EngineClassIdOf(typeof(Shader));
                foreach (var kv in BuiltinShaders.ExtraNames)
                {
                    if (BuiltinObjects.ExtraClasses.TryGetValue(kv.Key, out int cid) && cid != shaderClassId) continue;
                    if (!string.IsNullOrEmpty(kv.Value) && !entries.ContainsKey(kv.Value))
                        entries[kv.Value] = (kv.Value, true, "Resources/unity_builtin_extra", BuiltinShaders.ExtraGuid, true);
                }
                foreach (var kv in BuiltinShaders.DefaultNames)
                {
                    if (BuiltinObjects.DefaultClasses.TryGetValue(kv.Key, out int cid) && cid != shaderClassId) continue;
                    if (!string.IsNullOrEmpty(kv.Value) && !entries.ContainsKey(kv.Value))
                        entries[kv.Value] = (kv.Value, true, "Library/unity default resources", BuiltinShaders.DefaultGuid, true);
                }

                for (int i = 0; i < s_FallbackBuiltinShaderNames.Length; i++)
                {
                    var name = s_FallbackBuiltinShaderNames[i];
                    if (!entries.ContainsKey(name))
                        entries[name] = (name, true, null, null, true);
                }
            }

            // 3. Any loaded Shader objects in memory.
            foreach (var s in Resources.FindObjectsOfTypeAll<Shader>())
            {
                if (s == null || s.m_Destroyed || s.m_Variant || string.IsNullOrEmpty(s.name)) continue;
                if (entries.ContainsKey(s.name)) continue;
                string ap = null;
                string g = null;
                try
                {
                    ap = AssetDatabase.GetAssetPath(s);
                    if (!string.IsNullOrEmpty(ap)) g = AssetDatabase.AssetPathToGUID(ap);
                }
                catch { }
                bool isBuiltIn = string.IsNullOrEmpty(ap)
                    || ap.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase)
                    || ap.StartsWith("Library/", StringComparison.OrdinalIgnoreCase);
                if (isBuiltIn && !includeBuiltIn) continue;
                if (!isBuiltIn && !includeProject) continue;
                entries[s.name] = (s.name, isBuiltIn, string.IsNullOrEmpty(ap) ? null : ap, string.IsNullOrEmpty(g) ? null : g, s.isSupported);
            }

            var filtered = new List<(string Name, bool IsBuiltIn, string AssetPath, string Guid, bool IsSupported)>();
            foreach (var item in entries.Values)
            {
                bool isHidden = item.Name.StartsWith("Hidden/", StringComparison.OrdinalIgnoreCase);
                if (!includeHidden && isHidden) continue;
                if (!string.IsNullOrEmpty(filter))
                {
                    bool nameMatch = item.Name.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
                    bool pathMatch = !string.IsNullOrEmpty(item.AssetPath)
                        && item.AssetPath.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!nameMatch && !pathMatch) continue;
                }
                filtered.Add(item);
            }
            filtered.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));

            var arr = new JsonArray();
            int count = Math.Min(filtered.Count, limit);
            for (int i = 0; i < count; i++)
            {
                var item = filtered[i];
                arr.Add(new JsonObject
                {
                    ["name"] = item.Name,
                    ["isBuiltIn"] = item.IsBuiltIn,
                    ["assetPath"] = item.AssetPath,
                    ["guid"] = item.Guid,
                    ["isSupported"] = item.IsSupported,
                });
            }

            return new JsonObject
            {
                ["total"] = filtered.Count,
                ["returned"] = arr.Count,
                ["truncated"] = filtered.Count > limit,
                ["shaders"] = arr,
            };
        }

        // ── Material & Shader Helpers ─────────────────────────────────────────────────────────

        static Shader ResolveShaderOrThrow(string shaderArg, string paramName)
        {
            if (string.IsNullOrWhiteSpace(shaderArg))
                throw new McpError("invalid_argument", $"Parameter '{paramName}' must not be empty.");
            string normalized = shaderArg.Replace('\\', '/').Trim();
            Shader shader = null;
            if (normalized.StartsWith("Assets/", StringComparison.Ordinal) || normalized.StartsWith("Packages/", StringComparison.Ordinal))
            {
                ValidateProjectAssetPath(normalized, paramName);
                shader = AssetDatabase.LoadAssetAtPath<Shader>(normalized);
                if (shader == null && TryReadShaderNameFromAssetFile(normalized) is string parsedName)
                    shader = Shader.Find(parsedName);
            }
            shader ??= Shader.Find(shaderArg.Trim());
            if (shader == null || shader.m_Destroyed)
                throw new McpError("not_found", $"Shader '{shaderArg}' was not found.");
            return shader;
        }

        static (Material Mat, string AssetPath) ResolveMaterialTarget(JsonElement args)
        {
            string path = GetString(args, "path")?.Replace('\\', '/');
            string guid = GetString(args, "guid");
            string id = GetString(args, "id");

            if (string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(guid))
            {
                path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path))
                    throw new McpError("not_found", $"No asset found for GUID '{guid}'.");
            }

            if (!string.IsNullOrEmpty(path))
            {
                path = ValidateProjectAssetPath(path, "path");
                var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (mat == null)
                    throw new McpError("not_found", $"Material asset '{path}' was not found or could not be loaded.");
                return (mat, path);
            }

            if (!string.IsNullOrEmpty(id))
            {
                var obj = RequireObject(id, "id");
                var mat = obj as Material
                    ?? (obj as Renderer)?.sharedMaterial
                    ?? (obj as GameObject)?.GetComponent<Renderer>()?.sharedMaterial;
                if (mat == null)
                    throw new McpError("not_found", $"No Material found for handle '{id}'.");
                string ap = null;
                try { ap = AssetDatabase.GetAssetPath(mat); }
                catch { }
                return (mat, string.IsNullOrEmpty(ap) ? null : ap);
            }

            throw new McpError("invalid_argument", "Provide 'path', 'guid', or 'id' to identify the Material.");
        }

        static List<string> ParseNullableStringList(JsonElement args, string name)
        {
            if (!TryProp(args, name, out var el) || el.ValueKind == JsonValueKind.Null) return null;
            return ParseOptionalStringList(args, name);
        }

        static List<ParsedMaterialPropertyOp> ParseMaterialPropertyOps(Material mat, Shader shader, JsonElement args)
        {
            var ops = new List<ParsedMaterialPropertyOp>();
            if (!TryProp(args, "properties", out var propsEl) || propsEl.ValueKind == JsonValueKind.Null)
                return ops;
            if (propsEl.ValueKind != JsonValueKind.Object)
                throw new McpError("type_mismatch", "'properties' must be a JSON object mapping property names to values.");

            foreach (var kv in propsEl.EnumerateObject())
            {
                string propName = kv.Name;
                var valEl = kv.Value;

                if (!TryFindShaderOrMaterialPropertyType(mat, shader, propName, out var pt))
                    throw new McpError("not_found", $"Shader property '{propName}' does not exist on shader '{shader?.name ?? "(none)"}'.");

                var op = new ParsedMaterialPropertyOp { Name = propName, Kind = pt };
                switch (pt)
                {
                    case ShaderPropertyType.Color:
                        op.ColorValue = ParseColor(valEl, propName);
                        break;
                    case ShaderPropertyType.Vector:
                        op.VectorValue = ParseVector4(valEl, propName);
                        break;
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range:
                        op.FloatValue = ReadFloat(valEl, propName);
                        break;
                    case ShaderPropertyType.Int:
                        op.IntValue = ReadInt(valEl, propName);
                        break;
                    case ShaderPropertyType.Texture:
                        ParseTexturePropertySpec(valEl, propName, op);
                        break;
                    default:
                        throw new McpError("unsupported", $"Material property '{propName}' of type '{pt}' is not supported.");
                }
                ops.Add(op);
            }
            return ops;
        }

        static bool TryFindShaderOrMaterialPropertyType(Material mat, Shader shader, string propName, out ShaderPropertyType propType)
        {
            propType = default;
            if (string.IsNullOrEmpty(propName)) return false;
            if (shader != null && !shader.m_Destroyed)
            {
                int idx = shader.FindPropertyIndex(propName);
                if (idx >= 0)
                {
                    propType = shader.GetPropertyType(idx);
                    return true;
                }
            }
            if (mat != null && mat.HasProperty(propName))
            {
                if (mat.HasColor(propName)) { propType = ShaderPropertyType.Color; return true; }
                if (mat.HasTexture(propName)) { propType = ShaderPropertyType.Texture; return true; }
                if (mat.HasFloat(propName)) { propType = ShaderPropertyType.Float; return true; }
                if (mat.HasVector(propName)) { propType = ShaderPropertyType.Vector; return true; }
                if (mat.HasInteger(propName)) { propType = ShaderPropertyType.Int; return true; }
            }
            return false;
        }

        static void ParseTexturePropertySpec(JsonElement valEl, string propName, ParsedMaterialPropertyOp op)
        {
            if (valEl.ValueKind == JsonValueKind.Null)
            {
                op.HasTexture = true;
                op.TextureValue = null;
                return;
            }
            if (valEl.ValueKind == JsonValueKind.String)
            {
                op.HasTexture = true;
                op.TextureValue = ResolveTextureAssetOrThrow(valEl.GetString(), propName);
                return;
            }
            if (valEl.ValueKind == JsonValueKind.Object)
            {
                bool any = false;
                if (TryProp(valEl, "texture", out var texEl))
                {
                    any = true;
                    op.HasTexture = true;
                    if (texEl.ValueKind == JsonValueKind.Null)
                        op.TextureValue = null;
                    else if (texEl.ValueKind == JsonValueKind.String)
                        op.TextureValue = ResolveTextureAssetOrThrow(texEl.GetString(), propName + ".texture");
                    else
                        throw new McpError("type_mismatch", $"'{propName}.texture' must be a texture asset path, GUID, or null.");
                }
                else if (TryProp(valEl, "assetPath", out var apEl) || TryProp(valEl, "guid", out apEl) || TryProp(valEl, "id", out apEl))
                {
                    any = true;
                    op.HasTexture = true;
                    var resolved = ResolveObjectReferenceValue(valEl, propName, typeof(Texture));
                    if (resolved != null && resolved is not Texture)
                        throw new McpError("type_mismatch", $"Material texture property '{propName}' requires a Texture, got {resolved.GetType().Name}.");
                    op.TextureValue = resolved as Texture;
                }
                if (TryProp(valEl, "scale", out var scaleEl) && scaleEl.ValueKind != JsonValueKind.Null)
                {
                    any = true;
                    op.TextureScale = ParseVector2(scaleEl, propName + ".scale");
                }
                if (TryProp(valEl, "offset", out var offsetEl) && offsetEl.ValueKind != JsonValueKind.Null)
                {
                    any = true;
                    op.TextureOffset = ParseVector2(offsetEl, propName + ".offset");
                }
                if (!any)
                    throw new McpError("invalid_argument", $"Texture specification for '{propName}' must provide 'texture', 'scale', and/or 'offset'.");
                return;
            }
            throw new McpError("type_mismatch", $"Texture property '{propName}' must be an asset path, GUID, null, or {{texture?, scale?, offset?}}.");
        }

        static Texture ResolveTextureAssetOrThrow(string pathOrGuid, string paramName)
        {
            if (string.IsNullOrWhiteSpace(pathOrGuid)) return null;
            string trimmed = pathOrGuid.Trim().Replace('\\', '/');
            string assetPath = trimmed;
            if (trimmed.Length == 32 && GUID.TryParse(trimmed, out _))
            {
                string byGuid = AssetDatabase.GUIDToAssetPath(trimmed);
                if (!string.IsNullOrEmpty(byGuid)) assetPath = byGuid;
            }
            else
            {
                assetPath = ValidateProjectAssetPath(trimmed, paramName);
            }
            var tex = AssetDatabase.LoadAssetAtPath<Texture>(assetPath);
            if (tex == null)
                throw new McpError("not_found", $"Texture asset '{pathOrGuid}' for '{paramName}' was not found or could not be loaded.");
            return tex;
        }

        static void ApplyMaterialPropertyOps(Material mat, List<ParsedMaterialPropertyOp> ops)
        {
            for (int i = 0; i < ops.Count; i++)
            {
                var op = ops[i];
                switch (op.Kind)
                {
                    case ShaderPropertyType.Color:
                        mat.SetColor(op.Name, op.ColorValue);
                        break;
                    case ShaderPropertyType.Vector:
                        mat.SetVector(op.Name, op.VectorValue);
                        break;
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range:
                        mat.SetFloat(op.Name, op.FloatValue);
                        break;
                    case ShaderPropertyType.Int:
                        mat.SetInteger(op.Name, op.IntValue);
                        break;
                    case ShaderPropertyType.Texture:
                        if (op.HasTexture) mat.SetTexture(op.Name, op.TextureValue);
                        if (op.TextureScale.HasValue) mat.SetTextureScale(op.Name, op.TextureScale.Value);
                        if (op.TextureOffset.HasValue) mat.SetTextureOffset(op.Name, op.TextureOffset.Value);
                        break;
                }
            }
        }

        static JsonObject SerializeMaterialDetails(Material mat, string assetPath, bool includeHidden)
        {
            var shader = mat.shader;
            string shaderAssetPath = null;
            string shaderGuid = null;
            if (shader != null && !shader.m_Destroyed)
            {
                try
                {
                    shaderAssetPath = AssetDatabase.GetAssetPath(shader);
                    if (!string.IsNullOrEmpty(shaderAssetPath))
                        shaderGuid = AssetDatabase.AssetPathToGUID(shaderAssetPath);
                }
                catch { }
            }

            var keywords = mat.shaderKeywords ?? Array.Empty<string>();
            Array.Sort(keywords, StringComparer.Ordinal);
            var kwArr = new JsonArray();
            for (int i = 0; i < keywords.Length; i++)
                if (!string.IsNullOrEmpty(keywords[i])) kwArr.Add(keywords[i]);

            var propsObj = new JsonObject();
            if (shader != null && !shader.m_Destroyed)
            {
                int count = shader.GetPropertyCount();
                for (int i = 0; i < count; i++)
                {
                    var flags = shader.GetPropertyFlags(i);
                    bool isHidden = (flags & ShaderPropertyFlags.HideInInspector) != 0;
                    if (!includeHidden && isHidden) continue;

                    string name = shader.GetPropertyName(i);
                    string desc = shader.GetPropertyDescription(i);
                    var pt = shader.GetPropertyType(i);
                    var entry = new JsonObject
                    {
                        ["type"] = pt.ToString(),
                        ["description"] = desc ?? "",
                        ["hidden"] = isHidden,
                    };

                    switch (pt)
                    {
                        case ShaderPropertyType.Color:
                            entry["value"] = ToJson(mat.GetColor(name));
                            break;
                        case ShaderPropertyType.Vector:
                            entry["value"] = ToJson(mat.GetVector(name));
                            break;
                        case ShaderPropertyType.Float:
                            entry["value"] = SafeFiniteFloat(mat.GetFloat(name));
                            break;
                        case ShaderPropertyType.Range:
                        {
                            entry["value"] = SafeFiniteFloat(mat.GetFloat(name));
                            var limits = shader.GetPropertyRangeLimits(i);
                            entry["min"] = SafeFiniteFloat(limits.x);
                            entry["max"] = SafeFiniteFloat(limits.y);
                            break;
                        }
                        case ShaderPropertyType.Int:
                            entry["value"] = mat.GetInteger(name);
                            break;
                        case ShaderPropertyType.Texture:
                            entry["value"] = SerializeObjectReference(mat.GetTexture(name));
                            entry["scale"] = ToJson(mat.GetTextureScale(name));
                            entry["offset"] = ToJson(mat.GetTextureOffset(name));
                            break;
                    }
                    propsObj[name] = entry;
                }
            }

            string guid = !string.IsNullOrEmpty(assetPath) ? AssetDatabase.AssetPathToGUID(assetPath) : null;
            return new JsonObject
            {
                ["path"] = assetPath,
                ["guid"] = string.IsNullOrEmpty(guid) ? null : guid,
                ["id"] = MakeHandle(mat),
                ["name"] = mat.name ?? "",
                ["shader"] = shader != null && !shader.m_Destroyed
                    ? new JsonObject
                    {
                        ["name"] = shader.name ?? "",
                        ["assetPath"] = string.IsNullOrEmpty(shaderAssetPath) ? null : shaderAssetPath,
                        ["guid"] = string.IsNullOrEmpty(shaderGuid) ? null : shaderGuid,
                        ["isSupported"] = shader.isSupported,
                        ["renderQueue"] = shader.renderQueue,
                    }
                    : null,
                ["renderQueue"] = mat.renderQueue,
                ["customRenderQueue"] = mat.SerializedRenderQueue,
                ["enableInstancing"] = mat.enableInstancing,
                ["doubleSidedGI"] = mat.doubleSidedGI,
                ["globalIlluminationFlags"] = mat.globalIlluminationFlags.ToString(),
                ["enabledKeywords"] = kwArr,
                ["propertyCount"] = propsObj.Count,
                ["properties"] = propsObj,
            };
        }

        static string TryReadShaderNameFromAssetFile(string assetPath)
        {
            if (string.IsNullOrEmpty(ProjectInfo.ProjectPath) || string.IsNullOrEmpty(assetPath)) return null;
            string full = Path.Combine(ProjectInfo.ProjectPath, assetPath);
            if (!File.Exists(full)) return null;
            try
            {
                using var sr = new StreamReader(full);
                char[] buf = new char[2048];
                int n = sr.Read(buf, 0, buf.Length);
                if (n <= 0) return null;
                var match = s_ShaderHeaderRegex.Match(new string(buf, 0, n));
                return match.Success ? match.Groups[1].Value : null;
            }
            catch
            {
                return null;
            }
        }
    }
}
