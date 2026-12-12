using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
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
        // ── Section 22: ScriptableObject Asset CRUD ───────────────────────────────────────────

        static JsonNode HandleScriptableObjectCreate(JsonElement args)
        {
            RequireEditMode("scriptable_object_create");
            RequireWritableProject("scriptable_object_create");

            string typeName = RequireString(args, "typeName");
            string path = ValidateProjectAssetPath(RequireString(args, "path"), "path");
            bool overwrite = GetBool(args, "overwrite") ?? false;

            if (!path.StartsWith("Assets/", StringComparison.Ordinal))
                throw new McpError("invalid_argument", $"ScriptableObject path '{path}' must be under 'Assets/'.");
            if (!path.EndsWith(".asset", StringComparison.OrdinalIgnoreCase))
                throw new McpError("invalid_argument", $"ScriptableObject path '{path}' must end with '.asset'.");
            if (!overwrite && AssetDatabase.AssetPathExists(path))
                throw new McpError("already_exists", $"Asset '{path}' already exists. Pass overwrite: true to replace it.");

            var type = ResolveType(typeName, typeof(ScriptableObject));
            if (type == typeof(ScriptableObject) || type.IsAbstract || type.ContainsGenericParameters)
                throw new McpError("invalid_argument", $"Type '{type.FullName}' is not a concrete ScriptableObject subclass.");
            if (typeof(Editor).IsAssignableFrom(type) || typeof(EditorWindow).IsAssignableFrom(type))
                throw new McpError("invalid_argument", $"Type '{type.FullName}' is an Editor/EditorWindow type and cannot be saved as a ScriptableObject asset.");

            bool hasFields = TryProp(args, "fields", out var fieldsEl) && fieldsEl.ValueKind != JsonValueKind.Null;
            if (hasFields && fieldsEl.ValueKind != JsonValueKind.Object)
                throw new McpError("type_mismatch", "'fields' must be a JSON object mapping field names/paths to values.");

            var inst = ScriptableObject.CreateInstance(type);
            if (inst == null)
                throw new McpError("invalid_operation", $"Failed to instantiate ScriptableObject '{type.FullName}'.");

            try
            {
                if (hasFields)
                {
                    using var so = new SerializedObject(inst);
                    so.Update();
                    foreach (var kv in fieldsEl.EnumerateObject())
                    {
                        if (IsProtectedScriptableObjectField(kv.Name))
                            throw new McpError("invalid_argument", $"Field '{kv.Name}' cannot be modified via scriptable_object_create.");
                        var prop = so.FindProperty(kv.Name);
                        if (prop == null)
                            throw new McpError("not_found", $"Serialized field '{kv.Name}' was not found on ScriptableObject '{type.FullName}'.");
                        ApplyJsonToProperty(prop, kv.Value, kv.Name);
                    }
                    so.ApplyModifiedPropertiesWithoutUndo();
                }

                EnsureParentFolderExists(path);
                inst.name = Path.GetFileNameWithoutExtension(path);
                AssetDatabase.CreateAsset(inst, path);
                AssetDatabase.SaveAssets();

                string fullPath = string.IsNullOrEmpty(ProjectInfo.ProjectPath)
                    ? null
                    : Path.Combine(ProjectInfo.ProjectPath, path);
                if (!AssetDatabase.AssetPathExists(path) && (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath)))
                    throw new McpError("invalid_operation", $"Failed to create ScriptableObject asset '{path}' for type '{type.FullName}'.");

                var loaded = AssetDatabase.LoadMainAssetAtPath(path) as ScriptableObject ?? inst;
                var result = SerializeScriptableObjectAsset(loaded, path, includeHidden: false);
                result["created"] = true;
                return result;
            }
            catch
            {
                if (inst != null && !inst.IsPersistentAsset)
                    Object.DestroyImmediate(inst);
                throw;
            }
        }

        static JsonNode HandleScriptableObjectGet(JsonElement args)
        {
            var (soAsset, assetPath, guid) = ResolveScriptableObjectAsset(args);
            string fieldPath = GetString(args, "field");
            bool includeHidden = GetBool(args, "includeHidden") ?? false;

            if (!string.IsNullOrEmpty(fieldPath))
            {
                using var so = new SerializedObject(soAsset);
                so.Update();
                var prop = so.FindProperty(fieldPath);
                if (prop == null)
                    throw new McpError("not_found", $"Serialized field '{fieldPath}' was not found on ScriptableObject '{soAsset.GetType().FullName}' at '{assetPath}'.");
                return new JsonObject
                {
                    ["path"] = assetPath,
                    ["guid"] = guid,
                    ["id"] = MakeHandle(soAsset),
                    ["name"] = soAsset.name ?? "",
                    ["type"] = soAsset.GetType().FullName ?? soAsset.GetType().Name,
                    ["shortType"] = soAsset.GetType().Name,
                    ["field"] = prop.propertyPath,
                    ["propertyType"] = prop.propertyType.ToString(),
                    ["typeName"] = prop.type ?? "",
                    ["isArray"] = prop.isArray && prop.propertyType != SerializedPropertyType.String,
                    ["value"] = SerializePropertyValue(prop),
                };
            }

            return SerializeScriptableObjectAsset(soAsset, assetPath, includeHidden);
        }

        static JsonNode HandleScriptableObjectSet(JsonElement args)
        {
            RequireEditMode("scriptable_object_set");
            RequireWritableProject("scriptable_object_set");

            var (soAsset, assetPath, _) = ResolveScriptableObjectAsset(args);
            EnsureMutableProjectAssetPath(assetPath, "scriptable_object_set");
            if (!TryProp(args, "fields", out var fieldsEl) || fieldsEl.ValueKind != JsonValueKind.Object)
                throw new McpError("invalid_argument", "Missing required object parameter 'fields'.");

            var updatedFields = new List<string>();
            bool save = GetBool(args, "save") ?? true;

            using (var so = new SerializedObject(soAsset))
            {
                so.Update();
                // Validate and stage all fields before ApplyModifiedProperties so errors cause zero partial writes.
                foreach (var kv in fieldsEl.EnumerateObject())
                {
                    if (IsProtectedScriptableObjectField(kv.Name))
                        throw new McpError("invalid_argument", $"Field '{kv.Name}' cannot be modified via scriptable_object_set.");
                    var prop = so.FindProperty(kv.Name);
                    if (prop == null)
                        throw new McpError("not_found", $"Serialized field '{kv.Name}' was not found on ScriptableObject '{soAsset.GetType().FullName}' at '{assetPath}'.");
                    ApplyJsonToProperty(prop, kv.Value, kv.Name);
                    updatedFields.Add(kv.Name);
                }

                if (updatedFields.Count == 0)
                    throw new McpError("invalid_argument", "'fields' must specify at least one field to update.");

                int undoGroup = BeginToolUndo(args, $"Modify ScriptableObject {soAsset.name}");
                so.ApplyModifiedProperties();
                Undo.FlushUndoRecordObjects();
                EndToolUndo(undoGroup);
            }

            EditorUtility.SetDirty(soAsset);
            if (save)
                AssetDatabase.SaveAssets();

            var updatedArr = new JsonArray();
            for (int i = 0; i < updatedFields.Count; i++) updatedArr.Add(updatedFields[i]);

            var result = SerializeScriptableObjectAsset(soAsset, assetPath, includeHidden: false);
            result["updatedFields"] = updatedArr;
            result["saved"] = save;
            return result;
        }

        // ── ScriptableObject Helpers ──────────────────────────────────────────────────────────

        static (ScriptableObject Asset, string Path, string Guid) ResolveScriptableObjectAsset(JsonElement args)
        {
            string path = GetString(args, "path")?.Replace('\\', '/');
            string guid = GetString(args, "guid");

            if (string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(guid))
            {
                path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path))
                    throw new McpError("not_found", $"No asset found for GUID '{guid}'.");
            }
            if (string.IsNullOrEmpty(path))
                throw new McpError("invalid_argument", "Provide 'path' or 'guid' for the ScriptableObject asset.");

            path = ValidateProjectAssetPath(path, "path");
            var obj = AssetDatabase.LoadMainAssetAtPath(path);
            if (obj == null)
                throw new McpError("not_found", $"Asset '{path}' was not found or could not be loaded.");
            if (obj is not ScriptableObject soAsset)
                throw new McpError("type_mismatch", $"Asset '{path}' is a {obj.GetType().Name}, not a ScriptableObject.");

            guid ??= AssetDatabase.AssetPathToGUID(path);
            return (soAsset, path, guid);
        }

        static bool IsProtectedScriptableObjectField(string fieldPath) =>
            string.Equals(fieldPath, "m_Script", StringComparison.Ordinal)
            || fieldPath.StartsWith("m_Script.", StringComparison.Ordinal);

        internal static void EnsureMutableProjectAssetPath(string assetPath, string toolName)
        {
            if (string.IsNullOrEmpty(assetPath)) return;
            string norm = assetPath.Replace('\\', '/');
            if (norm.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase)
                || norm.StartsWith("Library/", StringComparison.OrdinalIgnoreCase)
                || AssetDatabase.IsImmutablePackagePath(norm)
                || (!norm.StartsWith("Assets/", StringComparison.Ordinal) && !norm.StartsWith("Packages/", StringComparison.Ordinal)))
            {
                throw new McpError("invalid_operation", $"'{toolName}' cannot modify immutable or built-in asset '{assetPath}'.");
            }
        }

        static JsonObject SerializeScriptableObjectAsset(ScriptableObject soAsset, string assetPath, bool includeHidden)
        {
            var fieldsObj = new JsonObject();
            var metadataArr = new JsonArray();

            using (var so = new SerializedObject(soAsset))
            {
                so.Update();
                var it = so.GetIterator();
                bool enterChildren = true;
                while (includeHidden ? it.Next(enterChildren) : it.NextVisible(enterChildren))
                {
                    enterChildren = false;
                    if (!includeHidden && (it.name == "m_Script" || IsInternalSkippedProperty(it.name)))
                        continue;

                    bool isArray = it.isArray && it.propertyType != SerializedPropertyType.String;
                    fieldsObj[it.name] = SerializePropertyValue(it);
                    metadataArr.Add(new JsonObject
                    {
                        ["name"] = it.name,
                        ["propertyPath"] = it.propertyPath,
                        ["propertyType"] = it.propertyType.ToString(),
                        ["typeName"] = it.type ?? "",
                        ["isArray"] = isArray,
                    });
                }
            }

            return new JsonObject
            {
                ["path"] = assetPath,
                ["guid"] = AssetDatabase.AssetPathToGUID(assetPath),
                ["id"] = MakeHandle(soAsset),
                ["name"] = soAsset.name ?? "",
                ["type"] = soAsset.GetType().FullName ?? soAsset.GetType().Name,
                ["shortType"] = soAsset.GetType().Name,
                ["fields"] = fieldsObj,
                ["fieldMetadata"] = metadataArr,
            };
        }
    }
}
