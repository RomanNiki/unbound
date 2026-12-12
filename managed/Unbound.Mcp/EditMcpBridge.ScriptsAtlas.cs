using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.U2D;
using UnityEngine;
using UnityEngine.U2D;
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
        // ── Section 28: C# Script Authoring, Component Copy & SpriteAtlas ─────────────────────

        const int k_SpriteAtlasV1ClassId = 687078895;
        const long k_SpriteAtlasV1MainFileId = 4343727234628468602L;

        static readonly Regex s_CSharpIdentifierRegex = new Regex(
            @"^[A-Za-z_][A-Za-z0-9_]*$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        static readonly HashSet<string> s_CSharpKeywords = new HashSet<string>(StringComparer.Ordinal)
        {
            "abstract", "as", "base", "bool", "break", "byte", "case", "catch", "char", "checked",
            "class", "const", "continue", "decimal", "default", "delegate", "do", "double", "else",
            "enum", "event", "explicit", "extern", "false", "finally", "fixed", "float", "for",
            "foreach", "goto", "if", "implicit", "in", "int", "interface", "internal", "is", "lock",
            "long", "namespace", "new", "null", "object", "operator", "out", "override", "params",
            "private", "protected", "public", "readonly", "ref", "return", "sbyte", "sealed", "short",
            "sizeof", "stackalloc", "static", "string", "struct", "switch", "this", "throw", "true",
            "try", "typeof", "uint", "ulong", "unchecked", "unsafe", "ushort", "using", "virtual",
            "void", "volatile", "while",
        };

        static readonly HashSet<string> s_CopyValuesSkippedProperties = new HashSet<string>(StringComparer.Ordinal)
        {
            "m_ObjectHideFlags",
            "m_CorrespondingSourceObject",
            "m_PrefabInstance",
            "m_PrefabAsset",
            "m_GameObject",
            "m_Script",
            "m_EditorHideFlags",
            "m_EditorClassIdentifier",
            "m_Children",
            "m_Father",
        };

        // ── script_create ─────────────────────────────────────────────────────────────────────

        static JsonNode HandleScriptCreate(JsonElement args)
        {
            RequireEditMode("script_create");
            RequireWritableProject("script_create");

            bool compile = GetBool(args, "compile") ?? false;
            if (compile && s_InBatchExecute)
                throw new McpError("disallowed_in_batch", "script_create with compile=true cannot be executed inside 'batch_execute'. Invoke it directly or pass compile=false.");

            string path = ValidateProjectAssetPath(RequireString(args, "path"), "path");
            if (!path.StartsWith("Assets/", StringComparison.Ordinal))
                throw new McpError("invalid_argument", $"Script path '{path}' must be under 'Assets/'.");
            if (!path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                throw new McpError("invalid_argument", $"Script path '{path}' must end with '.cs'.");

            string templateRaw = GetString(args, "template", "MonoBehaviour");
            string template = NormalizeScriptTemplate(templateRaw);

            string ns = GetString(args, "namespace");
            if (!string.IsNullOrEmpty(ns))
                ValidateCSharpNamespace(ns);

            string targetType = GetString(args, "targetType");
            if (!string.IsNullOrEmpty(targetType))
                ValidateCSharpNamespace(targetType, "targetType");

            string menuName = GetString(args, "menuName");
            if (menuName != null && (menuName.IndexOf('\n') >= 0 || menuName.IndexOf('\r') >= 0))
                throw new McpError("invalid_argument", "'menuName' must not contain newline characters.");
            string body = GetString(args, "body");
            string explicitContents = GetString(args, "contents");
            if (body != null && explicitContents != null)
                throw new McpError("invalid_argument", "Specify either 'body' or 'contents', not both.");

            string explicitClassName = GetString(args, "className");
            string className;
            if (!string.IsNullOrEmpty(explicitClassName))
            {
                className = explicitClassName;
                ValidateCSharpIdentifier(className, "className");
            }
            else
            {
                className = Path.GetFileNameWithoutExtension(path);
                if (explicitContents == null)
                    ValidateCSharpIdentifier(className, "className");
            }

            bool overwrite = GetBool(args, "overwrite") ?? false;
            string fullPath = ResolveProjectFullPath(path);
            if (!overwrite && (AssetDatabase.AssetPathExists(path) || (!string.IsNullOrEmpty(ProjectInfo.ProjectPath) && File.Exists(fullPath))))
                throw new McpError("already_exists", $"Script '{path}' already exists. Pass overwrite: true to replace it.");

            string source = explicitContents ?? GenerateUnityScriptSource(path, template, className, ns, targetType, menuName, body);

            EnsureParentFolderExists(path);
            string dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(fullPath, source, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            string metaPath = fullPath + ".meta";
            string guid = null;
            if (File.Exists(metaPath))
            {
                foreach (var line in File.ReadLines(metaPath))
                {
                    if (line.StartsWith("guid:", StringComparison.Ordinal))
                    {
                        guid = line.Substring(5).Trim();
                        break;
                    }
                }
            }
            if (string.IsNullOrEmpty(guid))
            {
                guid = Guid.NewGuid().ToString("N");
                var metaSb = new StringBuilder();
                metaSb.Append("fileFormatVersion: 2\n");
                metaSb.Append("guid: ").Append(guid).Append('\n');
                metaSb.Append("MonoImporter:\n");
                metaSb.Append("  externalObjects: {}\n");
                metaSb.Append("  serializedVersion: 2\n");
                metaSb.Append("  defaultReferences: []\n");
                metaSb.Append("  executionOrder: 0\n");
                metaSb.Append("  icon: {instanceID: 0}\n");
                metaSb.Append("  userData: \n");
                metaSb.Append("  assetBundleName: \n");
                metaSb.Append("  assetBundleVariant: \n");
                File.WriteAllText(metaPath, metaSb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            }

            try { AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate); }
            catch { }
            string dbGuid = AssetDatabase.AssetPathToGUID(path);
            if (!string.IsNullOrEmpty(dbGuid)) guid = dbGuid;

            int lineCount = CountSourceLines(source);
            return new JsonObject
            {
                ["created"] = true,
                ["path"] = path,
                ["guid"] = guid,
                ["className"] = className,
                ["namespace"] = string.IsNullOrEmpty(ns) ? null : ns,
                ["template"] = template,
                ["lineCount"] = lineCount,
                ["compiled"] = false,
                ["compile"] = null,
            };
        }

        static int CountSourceLines(string source)
        {
            if (string.IsNullOrEmpty(source)) return 0;
            int count = 1;
            for (int i = 0; i < source.Length; i++)
                if (source[i] == '\n' && i < source.Length - 1) count++;
            return count;
        }

        static string NormalizeScriptTemplate(string raw) => (raw ?? "MonoBehaviour").Trim().ToLowerInvariant() switch
        {
            "monobehaviour" or "monobehavior" => "MonoBehaviour",
            "scriptableobject" => "ScriptableObject",
            "editor" => "Editor",
            "editorwindow" => "EditorWindow",
            "plainclass" or "plain" or "class" => "PlainClass",
            _ => throw new McpError("invalid_argument", $"Unknown script template '{raw}'. Expected 'MonoBehaviour', 'ScriptableObject', 'Editor', 'EditorWindow', or 'PlainClass'."),
        };

        static void ValidateCSharpIdentifier(string ident, string paramName)
        {
            if (string.IsNullOrWhiteSpace(ident) || !s_CSharpIdentifierRegex.IsMatch(ident) || s_CSharpKeywords.Contains(ident))
                throw new McpError("invalid_argument", $"'{paramName}' value '{ident}' is not a valid C# identifier.");
        }

        static void ValidateCSharpNamespace(string ns, string paramName = "namespace")
        {
            var parts = ns.Split('.');
            if (parts.Length == 0)
                throw new McpError("invalid_argument", $"'{paramName}' value '{ns}' is not valid.");
            foreach (var part in parts)
                ValidateCSharpIdentifier(part, paramName);
        }

        static bool IsUnderEditorFolder(string assetPath)
        {
            var segs = assetPath.Replace('\\', '/').Split('/');
            for (int i = 0; i < segs.Length - 1; i++)
                if (string.Equals(segs[i], "Editor", StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        static string GenerateUnityScriptSource(string assetPath, string template, string className, string ns, string targetType, string menuName, string body)
        {
            bool isEditorTemplate = template == "Editor" || template == "EditorWindow";
            bool needsEditorGuard = isEditorTemplate && !IsUnderEditorFolder(assetPath);
            var sb = new StringBuilder(512);

            if (needsEditorGuard)
                sb.Append("#if UNITY_EDITOR\n");

            if (template == "PlainClass")
            {
                sb.Append("using System;\n\n");
            }
            else if (isEditorTemplate)
            {
                sb.Append("using UnityEditor;\n");
                sb.Append("using UnityEngine;\n\n");
            }
            else
            {
                sb.Append("using UnityEngine;\n\n");
            }

            string indent = "";
            if (!string.IsNullOrEmpty(ns))
            {
                sb.Append("namespace ").Append(ns).Append('\n');
                sb.Append("{\n");
                indent = "    ";
            }

            if (template == "ScriptableObject" && !string.IsNullOrEmpty(menuName))
            {
                string escapedMenu = menuName.Replace("\\", "\\\\").Replace("\"", "\\\"");
                sb.Append(indent).Append($"[CreateAssetMenu(fileName = \"{className}\", menuName = \"{escapedMenu}\")]\n");
            }
            else if (template == "Editor" && !string.IsNullOrEmpty(targetType))
            {
                sb.Append(indent).Append($"[CustomEditor(typeof({targetType}))]\n");
            }

            string baseClause = template switch
            {
                "MonoBehaviour" => " : MonoBehaviour",
                "ScriptableObject" => " : ScriptableObject",
                "Editor" => " : UnityEditor.Editor",
                "EditorWindow" => " : EditorWindow",
                _ => "",
            };

            sb.Append(indent).Append("public class ").Append(className).Append(baseClause).Append('\n');
            sb.Append(indent).Append("{\n");

            if (!string.IsNullOrEmpty(body))
            {
                var lines = body.Replace("\r\n", "\n").Split('\n');
                foreach (var line in lines)
                {
                    if (line.Length == 0) sb.Append('\n');
                    else sb.Append(indent).Append("    ").Append(line).Append('\n');
                }
            }
            else if (template == "EditorWindow")
            {
                string winMenu = !string.IsNullOrEmpty(menuName) ? menuName : $"Window/{className}";
                string escapedWinMenu = winMenu.Replace("\\", "\\\\").Replace("\"", "\\\"");
                sb.Append(indent).Append($"    [MenuItem(\"{escapedWinMenu}\")]\n");
                sb.Append(indent).Append($"    public static void ShowWindow() => GetWindow<{className}>(\"{className}\");\n\n");
                sb.Append(indent).Append("    private void OnGUI()\n");
                sb.Append(indent).Append("    {\n");
                sb.Append(indent).Append("    }\n");
            }
            else if (template == "Editor")
            {
                sb.Append(indent).Append("    public override void OnInspectorGUI()\n");
                sb.Append(indent).Append("    {\n");
                sb.Append(indent).Append("        base.OnInspectorGUI();\n");
                sb.Append(indent).Append("    }\n");
            }

            sb.Append(indent).Append("}\n");

            if (!string.IsNullOrEmpty(ns))
                sb.Append("}\n");
            if (needsEditorGuard)
                sb.Append("#endif\n");

            return sb.ToString();
        }

        // ── component_copy_values ─────────────────────────────────────────────────────────────

        static JsonNode HandleComponentCopyValues(JsonElement args)
        {
            string sourceId = RequireString(args, "sourceId");
            string targetId = RequireString(args, "targetId");
            string compTypeName = GetString(args, "componentType");

            Component source = ResolveCopyComponent(sourceId, compTypeName, "sourceId");
            Component target = ResolveCopyComponent(targetId, compTypeName, "targetId");

            if (source.GetType() != target.GetType())
                throw new McpError("type_mismatch", $"Source component is {source.GetType().Name}, but target component is {target.GetType().Name}. Both must have the same type.");

            var excluded = new HashSet<string>(s_CopyValuesSkippedProperties, StringComparer.Ordinal);
            if (TryProp(args, "excludeFields", out var exclEl) && exclEl.ValueKind != JsonValueKind.Null)
            {
                if (exclEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "'excludeFields' must be an array of property names/paths.");
                foreach (var item in exclEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                        throw new McpError("invalid_argument", "Each entry in 'excludeFields' must be a non-empty string.");
                    excluded.Add(item.GetString());
                }
            }

            var copiedFields = new JsonArray();
            if (ReferenceEquals(source, target))
            {
                return new JsonObject
                {
                    ["copied"] = false,
                    ["componentType"] = source.GetType().FullName ?? source.GetType().Name,
                    ["sourceId"] = MakeHandle(source),
                    ["targetId"] = MakeHandle(target),
                    ["copiedCount"] = 0,
                    ["copiedFields"] = copiedFields,
                };
            }

            bool applied = false;
            using (var srcSo = new SerializedObject(source))
            using (var dstSo = new SerializedObject(target))
            {
                srcSo.Update();
                dstSo.Update();

                var it = srcSo.GetIterator();
                bool enterChildren = true;
                while (it.Next(enterChildren))
                {
                    if (excluded.Contains(it.name) || excluded.Contains(it.propertyPath))
                    {
                        enterChildren = false;
                        continue;
                    }

                    // If a descendant path of this compound property is excluded, recurse into its children
                    // instead of copying the entire parent subtree wholesale.
                    if (it.hasChildren
                        && it.propertyType != SerializedPropertyType.String
                        && HasExcludedDescendant(excluded, it.propertyPath))
                    {
                        enterChildren = true;
                        continue;
                    }

                    enterChildren = false;
                    if (dstSo.FindProperty(it.propertyPath) == null)
                        continue;

                    dstSo.CopyFromSerializedProperty(it);
                    copiedFields.Add(it.propertyPath);
                }

                if (copiedFields.Count > 0)
                {
                    if (!EditorSession.IsPlaying)
                    {
                        int undoGroup = BeginToolUndo(args, $"Copy {source.GetType().Name} Values");
                        applied = dstSo.ApplyModifiedProperties();
                        Undo.FlushUndoRecordObjects();
                        EndToolUndo(undoGroup);
                        if (applied)
                        {
                            PrefabUtility.RecordPrefabInstancePropertyModifications(target);
                            MarkObjectSceneDirty(target);
                        }
                    }
                    else
                    {
                        applied = dstSo.ApplyModifiedPropertiesWithoutUndo();
                    }
                }
            }

            return new JsonObject
            {
                ["copied"] = copiedFields.Count > 0,
                ["applied"] = applied,
                ["componentType"] = source.GetType().FullName ?? source.GetType().Name,
                ["sourceId"] = MakeHandle(source),
                ["targetId"] = MakeHandle(target),
                ["copiedCount"] = copiedFields.Count,
                ["copiedFields"] = copiedFields,
            };
        }

        static bool HasExcludedDescendant(HashSet<string> excluded, string parentPath)
        {
            if (string.IsNullOrEmpty(parentPath)) return false;
            string prefix = parentPath + ".";
            foreach (var ex in excluded)
            {
                if (ex.StartsWith(prefix, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        static Component ResolveCopyComponent(string handle, string compTypeName, string paramName)
        {
            var obj = RequireObject(handle, paramName);
            if (obj is Component c)
            {
                if (!string.IsNullOrEmpty(compTypeName)
                    && !string.Equals(c.GetType().Name, compTypeName, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(c.GetType().FullName, compTypeName, StringComparison.OrdinalIgnoreCase))
                    throw new McpError("type_mismatch", $"'{paramName}' is a {c.GetType().Name}, expected {compTypeName}.");
                return c;
            }
            if (obj is GameObject go)
            {
                if (string.IsNullOrEmpty(compTypeName))
                    throw new McpError("invalid_argument", $"'{paramName}' is a GameObject; pass a Component handle or specify 'componentType'.");
                var compType = ResolveType(compTypeName, typeof(Component));
                var found = go.GetComponent(compType);
                if (found == null)
                    throw new McpError("not_found", $"GameObject '{go.name}' does not have a '{compType.Name}' component.");
                return found;
            }
            throw new McpError("type_mismatch", $"'{paramName}' must be a Component or GameObject handle, got {obj.GetType().Name}.");
        }

        // ── sprite_atlas_create & sprite_atlas_configure ──────────────────────────────────────

        struct ParsedAtlasSettingsUpdate
        {
            internal bool HasPacking;
            internal int? Padding;
            internal int? BlockOffset;
            internal bool? EnableRotation;
            internal bool? EnableTightPacking;
            internal bool? EnableAlphaDilation;

            internal bool HasTexture;
            internal bool? SRGB;
            internal FilterMode? FilterMode;
            internal bool? GenerateMipMaps;
            internal bool? Readable;
            internal int? AnisoLevel;

            internal bool? IncludeInBuild;
        }

        sealed class SpriteAtlasUndoSnapshot
        {
            internal Object[] Packables;
            internal SpriteAtlasPackingSettings Packing;
            internal SpriteAtlasTextureSettings Texture;
            internal bool IncludeInBuild;
        }

        static JsonNode HandleSpriteAtlasCreate(JsonElement args)
        {
            RequireEditMode("sprite_atlas_create");
            RequireWritableProject("sprite_atlas_create");

            string path = ValidateProjectAssetPath(RequireString(args, "path"), "path");
            if (!path.StartsWith("Assets/", StringComparison.Ordinal))
                throw new McpError("invalid_argument", $"SpriteAtlas path '{path}' must be under 'Assets/'.");

            bool isV2 = path.EndsWith(".spriteatlasv2", StringComparison.OrdinalIgnoreCase);
            bool isV1 = path.EndsWith(".spriteatlas", StringComparison.OrdinalIgnoreCase);
            if (!isV2 && !isV1)
                throw new McpError("invalid_argument", $"SpriteAtlas path '{path}' must end with '.spriteatlasv2' or '.spriteatlas'.");

            bool overwrite = GetBool(args, "overwrite") ?? false;
            bool hasProjectDir = !string.IsNullOrEmpty(ProjectInfo.ProjectPath);
            if (!overwrite && (AssetDatabase.AssetPathExists(path) || (hasProjectDir && File.Exists(ResolveProjectFullPath(path)))))
                throw new McpError("already_exists", $"SpriteAtlas '{path}' already exists. Pass overwrite: true to replace it.");

            var packableObjs = ParsePackableArgList(args, "packables") ?? new List<Object>();
            var update = ParseSpriteAtlasSettingsArgs(args);

            var packing = SpriteAtlasPackingSettings.Default;
            ApplyPackingUpdate(ref packing, update);
            var texture = SpriteAtlasTextureSettings.Default;
            ApplyTextureUpdate(ref texture, update);
            bool includeInBuild = update.IncludeInBuild ?? true;

            EnsureParentFolderExists(path);
            if (overwrite && AssetDatabase.AssetPathExists(path))
                AssetDatabase.DeleteAsset(path);

            string guid;
            if (isV2)
            {
                var atlasAsset = new SpriteAtlasAsset { name = Path.GetFileNameWithoutExtension(path) };
                try
                {
                    if (packableObjs.Count > 0)
                        atlasAsset.Add(packableObjs.ToArray());
                    SpriteAtlasAsset.Save(atlasAsset, path);
                }
                finally
                {
                    Object.DestroyImmediate(atlasAsset);
                }

                // Write/update importer .meta with packing/texture/includeInBuild settings and import.
                try { AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate); }
                catch { }

                var importer = AssetImporter.GetAtPath(path) as SpriteAtlasImporter;
                if (importer != null)
                {
                    importer.packingSettings = packing;
                    importer.textureSettings = texture;
                    importer.includeInBuild = includeInBuild;
                    importer.SaveAndReimport();
                }
                else if (hasProjectDir)
                {
                    WriteSpriteAtlasV2MetaFallback(path, packing, texture, includeInBuild);
                    try { AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate); }
                    catch { }
                }

                guid = AssetDatabase.AssetPathToGUID(path);
                if (string.IsNullOrEmpty(guid)) guid = ResolveAssetGuidOrDiskMeta(path);
            }
            else
            {
                string fullPath = ResolveProjectFullPath(path);
                string dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                string yaml = FormatSpriteAtlasV1Yaml(
                    Path.GetFileNameWithoutExtension(path),
                    packableObjs,
                    packing,
                    texture,
                    includeInBuild);
                File.WriteAllText(fullPath, yaml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                guid = EnsureNativeFormatMetaAndImport(path, fullPath, k_SpriteAtlasV1MainFileId);
            }

            var result = SerializeSpriteAtlasState(path, guid, isV2, packableObjs, packing, texture, includeInBuild);
            result["created"] = true;
            return result;
        }

        static JsonNode HandleSpriteAtlasConfigure(JsonElement args)
        {
            string path = GetString(args, "path")?.Replace('\\', '/');
            string guid = GetString(args, "guid");

            if (string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(guid))
            {
                path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path))
                    throw new McpError("not_found", $"No SpriteAtlas found for GUID '{guid}'.");
            }
            if (string.IsNullOrEmpty(path))
                throw new McpError("invalid_argument", "Provide 'path' or 'guid' to sprite_atlas_configure.");

            path = ValidateProjectAssetPath(path, "path");
            bool isV2 = path.EndsWith(".spriteatlasv2", StringComparison.OrdinalIgnoreCase);
            bool isV1 = path.EndsWith(".spriteatlas", StringComparison.OrdinalIgnoreCase);
            if (!isV2 && !isV1)
                throw new McpError("invalid_argument", $"SpriteAtlas path '{path}' must end with '.spriteatlasv2' or '.spriteatlas'.");

            bool exists = AssetDatabase.AssetPathExists(path)
                || (!string.IsNullOrEmpty(ProjectInfo.ProjectPath) && File.Exists(ResolveProjectFullPath(path)));
            if (!exists)
                throw new McpError("not_found", $"SpriteAtlas '{path}' was not found.");

            guid ??= ResolveAssetGuidOrDiskMeta(path);

            var replacePackables = ParsePackableArgList(args, "packables");
            var addPackables = ParsePackableArgList(args, "addPackables");
            var removePackables = ParsePackableArgList(args, "removePackables");
            if (replacePackables != null && (addPackables != null || removePackables != null))
                throw new McpError("invalid_argument", "'packables' is mutually exclusive with 'addPackables'/'removePackables'.");

            var update = ParseSpriteAtlasSettingsArgs(args);
            bool hasWrites = replacePackables != null || addPackables != null || removePackables != null
                || update.HasPacking || update.HasTexture || update.IncludeInBuild.HasValue;

            if (hasWrites)
            {
                RequireEditMode("sprite_atlas_configure");
                RequireWritableProject("sprite_atlas_configure");
                EnsureMutableProjectAssetPath(path, "sprite_atlas_configure");
            }

            // Read current state.
            var before = ReadSpriteAtlasSnapshot(path, isV2);

            if (!hasWrites)
            {
                var readRes = SerializeSpriteAtlasState(
                    path,
                    guid,
                    isV2,
                    new List<Object>(before.Packables),
                    before.Packing,
                    before.Texture,
                    before.IncludeInBuild);
                readRes["modified"] = false;
                return readRes;
            }

            // Compute new state.
            bool packablesChanged = replacePackables != null || addPackables != null || removePackables != null;
            var nextPackables = new List<Object>();
            if (replacePackables != null)
            {
                nextPackables.AddRange(replacePackables);
            }
            else
            {
                nextPackables.AddRange(before.Packables);
                if (addPackables != null)
                {
                    foreach (var p in addPackables)
                        if (p != null && !nextPackables.Exists(x => SameAssetObject(x, p)))
                            nextPackables.Add(p);
                }
                if (removePackables != null)
                {
                    foreach (var p in removePackables)
                        if (p != null)
                            nextPackables.RemoveAll(x => SameAssetObject(x, p));
                }
            }

            var nextPacking = before.Packing;
            ApplyPackingUpdate(ref nextPacking, update);
            var nextTexture = before.Texture;
            ApplyTextureUpdate(ref nextTexture, update);
            bool nextIncludeInBuild = update.IncludeInBuild ?? before.IncludeInBuild;

            var after = new SpriteAtlasUndoSnapshot
            {
                Packables = nextPackables.ToArray(),
                Packing = nextPacking,
                Texture = nextTexture,
                IncludeInBuild = nextIncludeInBuild,
            };

            string fullPath = !string.IsNullOrEmpty(ProjectInfo.ProjectPath) ? ResolveProjectFullPath(path) : null;
            string metaPath = !string.IsNullOrEmpty(fullPath) ? fullPath + ".meta" : null;
            byte[] beforeFileBytes = (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath)) ? File.ReadAllBytes(fullPath) : null;
            byte[] beforeMetaBytes = (!string.IsNullOrEmpty(metaPath) && File.Exists(metaPath)) ? File.ReadAllBytes(metaPath) : null;

            int undoGroup = BeginToolUndo(args, $"Configure SpriteAtlas {Path.GetFileNameWithoutExtension(path)}");
            WriteSpriteAtlasSnapshot(path, isV2, after, packablesChanged, update.HasPacking, update.HasTexture, update.IncludeInBuild.HasValue);

            byte[] afterFileBytes = (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath)) ? File.ReadAllBytes(fullPath) : null;
            byte[] afterMetaBytes = (!string.IsNullOrEmpty(metaPath) && File.Exists(metaPath)) ? File.ReadAllBytes(metaPath) : null;

            string opName = EffectiveUndoName(args, $"Configure SpriteAtlas {Path.GetFileNameWithoutExtension(path)}");
            Undo.RegisterOperation(
                opName,
                () => RestoreSpriteAtlasRawFiles(path, fullPath, metaPath, isV2, beforeFileBytes, beforeMetaBytes),
                () => RestoreSpriteAtlasRawFiles(path, fullPath, metaPath, isV2, afterFileBytes, afterMetaBytes));
            EndToolUndo(undoGroup);

            var res = SerializeSpriteAtlasState(path, guid, isV2, nextPackables, nextPacking, nextTexture, nextIncludeInBuild);
            res["modified"] = true;
            return res;
        }

        // ── SpriteAtlas Helpers ───────────────────────────────────────────────────────────────

        static List<Object> ParsePackableArgList(JsonElement args, string name)
        {
            if (!TryProp(args, name, out var el) || el.ValueKind == JsonValueKind.Null) return null;
            if (el.ValueKind != JsonValueKind.Array)
                throw new McpError("type_mismatch", $"'{name}' must be an array of sprite, texture, or folder asset paths/GUIDs.");

            var list = new List<Object>();
            int idx = 0;
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                    throw new McpError("invalid_argument", $"'{name}[{idx}]' must be a non-empty asset path or GUID string.");
                string raw = item.GetString().Trim().Replace('\\', '/');
                string resolvedPath = raw;
                if (IsHex32(raw))
                {
                    resolvedPath = AssetDatabase.GUIDToAssetPath(raw);
                    if (string.IsNullOrEmpty(resolvedPath))
                        throw new McpError("not_found", $"Packable GUID '{raw}' in '{name}[{idx}]' was not found.");
                }
                else
                {
                    resolvedPath = ValidateProjectAssetPath(raw, $"{name}[{idx}]");
                }

                Object obj = null;
                if (AssetDatabase.IsValidFolder(resolvedPath))
                {
                    obj = AssetDatabase.LoadAssetAtPath(resolvedPath, typeof(Object));
                }
                else
                {
                    obj = AssetDatabase.LoadAssetAtPath<Sprite>(resolvedPath)
                        ?? (Object)AssetDatabase.LoadAssetAtPath<Texture2D>(resolvedPath)
                        ?? AssetDatabase.LoadMainAssetAtPath(resolvedPath);
                }

                if (obj == null)
                    throw new McpError("not_found", $"Packable asset '{resolvedPath}' in '{name}[{idx}]' could not be loaded.");
                list.Add(obj);
                idx++;
            }
            return list;
        }

        static ParsedAtlasSettingsUpdate ParseSpriteAtlasSettingsArgs(JsonElement args)
        {
            var u = new ParsedAtlasSettingsUpdate();

            void ReadPacking(JsonElement src)
            {
                if (GetInt(src, "padding") is int pad)
                {
                    if (pad < 0 || pad > 64)
                        throw new McpError("invalid_argument", $"padding must be in [0, 64], got {pad}.");
                    u.Padding = pad;
                    u.HasPacking = true;
                }
                if (GetInt(src, "blockOffset") is int bo)
                {
                    if (bo < 0) throw new McpError("invalid_argument", $"blockOffset must be >= 0, got {bo}.");
                    u.BlockOffset = bo;
                    u.HasPacking = true;
                }
                bool? allowRot = GetBool(src, "allowRotation");
                bool? enableRot = GetBool(src, "enableRotation");
                if (allowRot.HasValue && enableRot.HasValue && allowRot.Value != enableRot.Value)
                    throw new McpError("invalid_argument", "Conflicting 'allowRotation' and 'enableRotation' values.");
                if (allowRot.HasValue || enableRot.HasValue)
                {
                    u.EnableRotation = allowRot ?? enableRot;
                    u.HasPacking = true;
                }

                bool? tight = GetBool(src, "tightPacking");
                bool? enableTight = GetBool(src, "enableTightPacking");
                if (tight.HasValue && enableTight.HasValue && tight.Value != enableTight.Value)
                    throw new McpError("invalid_argument", "Conflicting 'tightPacking' and 'enableTightPacking' values.");
                if (tight.HasValue || enableTight.HasValue)
                {
                    u.EnableTightPacking = tight ?? enableTight;
                    u.HasPacking = true;
                }

                if (GetBool(src, "enableAlphaDilation") is bool alphaDil)
                {
                    u.EnableAlphaDilation = alphaDil;
                    u.HasPacking = true;
                }
            }

            void ReadTexture(JsonElement src)
            {
                if (GetBool(src, "sRGB") is bool srgb)
                {
                    u.SRGB = srgb;
                    u.HasTexture = true;
                }
                if (ParseOptionalEnumArg<FilterMode>(src, "filterMode") is FilterMode fm)
                {
                    u.FilterMode = fm;
                    u.HasTexture = true;
                }
                if (GetBool(src, "generateMipMaps") is bool mips)
                {
                    u.GenerateMipMaps = mips;
                    u.HasTexture = true;
                }
                if (GetBool(src, "readable") is bool rd)
                {
                    u.Readable = rd;
                    u.HasTexture = true;
                }
                if (GetInt(src, "anisoLevel") is int aniso)
                {
                    if (aniso < 0 || aniso > 16)
                        throw new McpError("invalid_argument", $"anisoLevel must be in [0, 16], got {aniso}.");
                    u.AnisoLevel = aniso;
                    u.HasTexture = true;
                }
            }

            // Accept both top-level ergonomic params AND nested packingSettings / textureSettings objects.
            ReadPacking(args);
            ReadTexture(args);

            if (TryProp(args, "packingSettings", out var packEl) && packEl.ValueKind != JsonValueKind.Null)
            {
                if (packEl.ValueKind != JsonValueKind.Object)
                    throw new McpError("type_mismatch", "'packingSettings' must be an object.");
                ReadPacking(packEl);
            }
            if (TryProp(args, "textureSettings", out var texEl) && texEl.ValueKind != JsonValueKind.Null)
            {
                if (texEl.ValueKind != JsonValueKind.Object)
                    throw new McpError("type_mismatch", "'textureSettings' must be an object.");
                ReadTexture(texEl);
            }

            u.IncludeInBuild = GetBool(args, "includeInBuild");
            return u;
        }

        static void ApplyPackingUpdate(ref SpriteAtlasPackingSettings s, ParsedAtlasSettingsUpdate u)
        {
            if (u.Padding.HasValue) s.padding = u.Padding.Value;
            if (u.BlockOffset.HasValue) s.blockOffset = u.BlockOffset.Value;
            if (u.EnableRotation.HasValue) s.enableRotation = u.EnableRotation.Value;
            if (u.EnableTightPacking.HasValue) s.enableTightPacking = u.EnableTightPacking.Value;
            if (u.EnableAlphaDilation.HasValue) s.enableAlphaDilation = u.EnableAlphaDilation.Value;
        }

        static void ApplyTextureUpdate(ref SpriteAtlasTextureSettings s, ParsedAtlasSettingsUpdate u)
        {
            if (u.SRGB.HasValue) s.sRGB = u.SRGB.Value;
            if (u.FilterMode.HasValue) s.filterMode = u.FilterMode.Value;
            if (u.GenerateMipMaps.HasValue) s.generateMipMaps = u.GenerateMipMaps.Value;
            if (u.Readable.HasValue) s.readable = u.Readable.Value;
            if (u.AnisoLevel.HasValue) s.anisoLevel = u.AnisoLevel.Value;
        }

        static bool SameAssetObject(Object a, Object b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            string pa = TryGetAssetPathForObject(a);
            string pb = TryGetAssetPathForObject(b);
            return !string.IsNullOrEmpty(pa) && string.Equals(pa, pb, StringComparison.OrdinalIgnoreCase) && a.GetType() == b.GetType();
        }

        static SpriteAtlasUndoSnapshot ReadSpriteAtlasSnapshot(string path, bool isV2)
        {
            var snap = new SpriteAtlasUndoSnapshot
            {
                Packables = Array.Empty<Object>(),
                Packing = SpriteAtlasPackingSettings.Default,
                Texture = SpriteAtlasTextureSettings.Default,
                IncludeInBuild = true,
            };

            var loadedAtlas = AssetDatabase.LoadAssetAtPath<SpriteAtlas>(path);
            if (loadedAtlas != null)
            {
                snap.Packables = loadedAtlas.GetPackables() ?? Array.Empty<Object>();
                snap.Packing = loadedAtlas.GetPackingSettings();
                snap.Texture = loadedAtlas.GetTextureSettings();
                snap.IncludeInBuild = loadedAtlas.IncludeInBuild;
            }
            else if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath))
            {
                // Fallback for unimported or managed-only environments: parse YAML directly so existing packables/settings are never lost.
                string fullPath = ResolveProjectFullPath(path);
                if (File.Exists(fullPath))
                {
                    try
                    {
                        var docs = UnityYamlText.Parse(File.ReadAllText(fullPath));
                        if (docs.Count > 0)
                        {
                            var body = docs[0].Body;
                            var container = isV2 ? body?.Get("m_ImporterData") : body?.Get("m_EditorData");
                            if (container != null)
                            {
                                var packSeq = container.Get("packables");
                                if (packSeq != null && packSeq.Items != null && packSeq.Items.Count > 0)
                                {
                                    var resolved = new List<Object>();
                                    foreach (var item in packSeq.Items)
                                    {
                                        var r = ParseYamlObjectRef(item.Text ?? "");
                                        if (!string.IsNullOrEmpty(r.Guid))
                                        {
                                            string rp = AssetDatabase.GUIDToAssetPath(r.Guid);
                                            if (!string.IsNullOrEmpty(rp))
                                            {
                                                var o = AssetDatabase.LoadMainAssetAtPath(rp);
                                                if (o != null) resolved.Add(o);
                                            }
                                        }
                                    }
                                    snap.Packables = resolved.ToArray();
                                }
                                if (!isV2)
                                {
                                    snap.Packing = ReadPackingFromYText(container.Get("packingSettings"));
                                    snap.Texture = ReadTextureFromYText(container.Get("textureSettings"));
                                    snap.IncludeInBuild = YTextBool(container, "bindAsDefault", true);
                                }
                            }
                        }
                    }
                    catch { }
                }
            }

            if (isV2)
            {
                if (AssetImporter.GetAtPath(path) is SpriteAtlasImporter imp)
                {
                    snap.Packing = imp.packingSettings;
                    snap.Texture = imp.textureSettings;
                    snap.IncludeInBuild = imp.includeInBuild;
                }
                else if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                {
                    string metaPath = ResolveProjectFullPath(path) + ".meta";
                    if (File.Exists(metaPath))
                    {
                        try
                        {
                            var metaDocs = UnityYamlText.Parse("--- !u!1 &1\nMeta:\n" + IndentMetaLines(File.ReadAllText(metaPath)));
                            var impNode = metaDocs.Count > 0 ? metaDocs[0].Body?.Get("SpriteAtlasImporter") : null;
                            if (impNode != null)
                            {
                                snap.Packing = ReadPackingFromYText(impNode.Get("packingSettings"));
                                snap.Texture = ReadTextureFromYText(impNode.Get("textureSettings"));
                                snap.IncludeInBuild = YTextBool(impNode, "bindAsDefault", true);
                            }
                        }
                        catch { }
                    }
                }
            }

            return snap;
        }

        static string IndentMetaLines(string text)
        {
            var sb = new StringBuilder(text.Length + 128);
            foreach (var rawLine in text.Replace("\r\n", "\n").Split('\n'))
                sb.Append("  ").Append(rawLine).Append('\n');
            return sb.ToString();
        }

        static int YTextInt(YText map, string key, int fallback)
        {
            var s = map?.Get(key)?.Text?.Trim();
            return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;
        }

        static bool YTextBool(YText map, string key, bool fallback)
        {
            var s = map?.Get(key)?.Text?.Trim();
            if (s == "1" || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)) return true;
            if (s == "0" || string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)) return false;
            return fallback;
        }

        static SpriteAtlasPackingSettings ReadPackingFromYText(YText map)
        {
            var s = SpriteAtlasPackingSettings.Default;
            if (map == null) return s;
            s.padding = YTextInt(map, "padding", s.padding);
            s.blockOffset = YTextInt(map, "blockOffset", s.blockOffset);
            s.enableRotation = YTextBool(map, "enableRotation", s.enableRotation);
            s.enableTightPacking = YTextBool(map, "enableTightPacking", s.enableTightPacking);
            s.enableAlphaDilation = YTextBool(map, "enableAlphaDilation", s.enableAlphaDilation);
            return s;
        }

        static SpriteAtlasTextureSettings ReadTextureFromYText(YText map)
        {
            var s = SpriteAtlasTextureSettings.Default;
            if (map == null) return s;
            s.anisoLevel = YTextInt(map, "anisoLevel", s.anisoLevel);
            s.filterMode = (FilterMode)YTextInt(map, "filterMode", (int)s.filterMode);
            s.generateMipMaps = YTextBool(map, "generateMipMaps", s.generateMipMaps);
            s.readable = YTextBool(map, "readable", s.readable);
            s.sRGB = YTextBool(map, "sRGB", s.sRGB);
            return s;
        }

        static (long FileId, string Guid) ParseYamlObjectRef(string text)
        {
            long fid = 0;
            string guid = null;
            var fm = Regex.Match(text, @"fileID:\s*(-?\d+)");
            if (fm.Success) long.TryParse(fm.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out fid);
            var gm = Regex.Match(text, @"guid:\s*([0-9a-fA-F]{32})");
            if (gm.Success) guid = gm.Groups[1].Value;
            return (fid, guid);
        }

        static void RestoreSpriteAtlasRawFiles(string path, string fullPath, string metaPath, bool isV2, byte[] fileBytes, byte[] metaBytes)
        {
            try
            {
                if (!string.IsNullOrEmpty(fullPath) && fileBytes != null)
                    File.WriteAllBytes(fullPath, fileBytes);
                if (!string.IsNullOrEmpty(metaPath) && metaBytes != null)
                    File.WriteAllBytes(metaPath, metaBytes);
                AssetImporter.Evict(path);
                string guid = AssetDatabase.AssetPathToGUID(path);
                if (isV2)
                {
                    try { AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate); }
                    catch { }
                }
                else if (!string.IsNullOrEmpty(guid))
                {
                    AssetDatabaseRuntime.Invalidate(guid);
                    if (Native.IsReady) AssetDatabaseRuntime.LoadFile(guid);
                }
            }
            catch { }
        }

        static void WriteSpriteAtlasSnapshot(
            string path,
            bool isV2,
            SpriteAtlasUndoSnapshot snap,
            bool packablesChanged,
            bool packingChanged,
            bool textureChanged,
            bool includeInBuildChanged)
        {
            string fullPath = !string.IsNullOrEmpty(ProjectInfo.ProjectPath) ? ResolveProjectFullPath(path) : null;
            if (isV2)
            {
                // Only touch the .spriteatlasv2 source file when packables changed; overlay only m_ImporterData.packables
                // so m_MasterAtlas, m_IsVariant, m_ScriptablePacker, and any other fields stay intact!
                if (packablesChanged)
                {
                    bool overlaid = false;
                    if (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath))
                    {
                        try
                        {
                            string existing = File.ReadAllText(fullPath);
                            var docs = UnityYamlText.Parse(existing);
                            var doc = docs.Find(d => d.ClassName == "SpriteAtlasAsset");
                            if (doc?.Body != null)
                            {
                                var impData = doc.Body.Get("m_ImporterData");
                                if (impData == null)
                                {
                                    impData = YText.Map();
                                    doc.Body.Set("m_ImporterData", impData);
                                }
                                impData.Set("packables", BuildPackablesYText(snap.Packables));
                                File.WriteAllText(fullPath, UnityYamlText.Write(docs), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                                overlaid = true;
                            }
                        }
                        catch { }
                    }
                    if (!overlaid)
                    {
                        var atlasAsset = SpriteAtlasAsset.Load(path) ?? new SpriteAtlasAsset { name = Path.GetFileNameWithoutExtension(path) };
                        try
                        {
                            var fresh = new SpriteAtlasAsset { name = Path.GetFileNameWithoutExtension(path) };
                            try
                            {
                                fresh.SetIsVariant(atlasAsset.isVariant);
                                var master = atlasAsset.GetMasterAtlas();
                                if (master != null) fresh.SetMasterAtlas(master);
                                var packer = atlasAsset.GetPacker();
                                if (packer != null) fresh.SetPacker(packer);
                                if (snap.Packables != null && snap.Packables.Length > 0)
                                    fresh.Add(snap.Packables);
                                SpriteAtlasAsset.Save(fresh, path);
                            }
                            finally { Object.DestroyImmediate(fresh); }
                        }
                        finally { Object.DestroyImmediate(atlasAsset); }
                    }
                }

                var imp = AssetImporter.GetAtPath(path) as SpriteAtlasImporter;
                if (imp != null)
                {
                    if (packingChanged) imp.packingSettings = snap.Packing;
                    if (textureChanged) imp.textureSettings = snap.Texture;
                    if (includeInBuildChanged) imp.includeInBuild = snap.IncludeInBuild;
                    imp.SaveAndReimport();
                }
                else if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                {
                    if (packingChanged || textureChanged || includeInBuildChanged)
                        WriteSpriteAtlasV2MetaFallback(path, snap.Packing, snap.Texture, snap.IncludeInBuild);
                    try { AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate); }
                    catch { }
                }
            }
            else
            {
                // Lossless V1 .spriteatlas overlay: preserve platformSettings, secondaryTextureSettings,
                // variantMultiplier, m_MasterAtlas, m_IsVariant, m_Tag, m_PackedSprites, and m_RenderDataMap!
                bool overlaid = false;
                if (!string.IsNullOrEmpty(fullPath) && File.Exists(fullPath))
                {
                    try
                    {
                        string existing = File.ReadAllText(fullPath);
                        var docs = UnityYamlText.Parse(existing);
                        var doc = docs.Find(d => d.ClassName == "SpriteAtlas");
                        var editorData = doc?.Body?.Get("m_EditorData");
                        if (editorData != null)
                        {
                            if (packingChanged) editorData.Set("packingSettings", snap.Packing.ToYText());
                            if (textureChanged) editorData.Set("textureSettings", snap.Texture.ToYText());
                            if (includeInBuildChanged) editorData.Set("bindAsDefault", YText.Scalar(snap.IncludeInBuild ? "1" : "0"));
                            if (packablesChanged) editorData.Set("packables", BuildPackablesYText(snap.Packables));
                            File.WriteAllText(fullPath, UnityYamlText.Write(docs), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                            overlaid = true;
                        }
                    }
                    catch { }
                }
                if (!overlaid && !string.IsNullOrEmpty(fullPath))
                {
                    string yaml = FormatSpriteAtlasV1Yaml(
                        Path.GetFileNameWithoutExtension(path),
                        snap.Packables ?? Array.Empty<Object>(),
                        snap.Packing,
                        snap.Texture,
                        snap.IncludeInBuild);
                    File.WriteAllText(fullPath, yaml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                }
                if (!string.IsNullOrEmpty(fullPath))
                    EnsureNativeFormatMetaAndImport(path, fullPath, k_SpriteAtlasV1MainFileId);
                string guid = AssetDatabase.AssetPathToGUID(path);
                if (!string.IsNullOrEmpty(guid))
                {
                    AssetDatabaseRuntime.Invalidate(guid);
                    if (Native.IsReady) AssetDatabaseRuntime.LoadFile(guid);
                }
            }
        }

        static YText BuildPackablesYText(IReadOnlyList<Object> packables)
        {
            bool empty = packables == null || packables.Count == 0;
            var seq = YText.Seq(flow: empty);
            if (!empty)
            {
                for (int i = 0; i < packables.Count; i++)
                {
                    if (packables[i] == null) continue;
                    seq.Items.Add(YText.Scalar(FormatPackableRef(packables[i])));
                }
                seq.Flow = seq.Items.Count == 0;
            }
            return seq;
        }

        static void WriteSpriteAtlasV2MetaFallback(string path, SpriteAtlasPackingSettings packing, SpriteAtlasTextureSettings texture, bool includeInBuild)
        {
            string fullPath = ResolveProjectFullPath(path);
            string metaPath = fullPath + ".meta";
            string guid = ResolveAssetGuidOrDiskMeta(path);
            if (string.IsNullOrEmpty(guid)) guid = Guid.NewGuid().ToString("N");

            var sb = new StringBuilder(512);
            sb.Append("fileFormatVersion: 2\n");
            sb.Append("guid: ").Append(guid).Append('\n');
            sb.Append("SpriteAtlasImporter:\n");
            sb.Append("  externalObjects: {}\n");
            sb.Append("  textureSettings:\n");
            sb.Append("    serializedVersion: 2\n");
            sb.Append("    anisoLevel: ").Append(texture.anisoLevel).Append('\n');
            sb.Append("    compressionQuality: 50\n");
            sb.Append("    maxTextureSize: ").Append(texture.maxTextureSize > 0 ? texture.maxTextureSize : 2048).Append('\n');
            sb.Append("    textureCompression: 0\n");
            sb.Append("    filterMode: ").Append((int)texture.filterMode).Append('\n');
            sb.Append("    generateMipMaps: ").Append(texture.generateMipMaps ? '1' : '0').Append('\n');
            sb.Append("    readable: ").Append(texture.readable ? '1' : '0').Append('\n');
            sb.Append("    crunchedCompression: 0\n");
            sb.Append("    sRGB: ").Append(texture.sRGB ? '1' : '0').Append('\n');
            sb.Append("  platformSettings: []\n");
            sb.Append("  packingSettings:\n");
            sb.Append("    serializedVersion: 2\n");
            sb.Append("    padding: ").Append(packing.padding).Append('\n');
            sb.Append("    blockOffset: ").Append(packing.blockOffset).Append('\n');
            sb.Append("    allowAlphaSplitting: 0\n");
            sb.Append("    enableRotation: ").Append(packing.enableRotation ? '1' : '0').Append('\n');
            sb.Append("    enableTightPacking: ").Append(packing.enableTightPacking ? '1' : '0').Append('\n');
            sb.Append("    enableAlphaDilation: ").Append(packing.enableAlphaDilation ? '1' : '0').Append('\n');
            sb.Append("  secondaryTextureSettings: {}\n");
            sb.Append("  variantMultiplier: 1\n");
            sb.Append("  bindAsDefault: ").Append(includeInBuild ? '1' : '0').Append('\n');
            sb.Append("  userData: \n");
            sb.Append("  assetBundleName: \n");
            sb.Append("  assetBundleVariant: \n");
            File.WriteAllText(metaPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }

        static string FormatSpriteAtlasV1Yaml(
            string name,
            IReadOnlyList<Object> packables,
            SpriteAtlasPackingSettings packing,
            SpriteAtlasTextureSettings texture,
            bool includeInBuild)
        {
            var sb = new StringBuilder(1024);
            sb.Append("%YAML 1.1\n");
            sb.Append("%TAG !u! tag:unity3d.com,2011:\n");
            sb.Append("--- !u!").Append(k_SpriteAtlasV1ClassId).Append(" &").Append(k_SpriteAtlasV1MainFileId).Append('\n');
            sb.Append("SpriteAtlas:\n");
            sb.Append("  m_ObjectHideFlags: 0\n");
            sb.Append("  m_CorrespondingSourceObject: {fileID: 0}\n");
            sb.Append("  m_PrefabInstance: {fileID: 0}\n");
            sb.Append("  m_PrefabAsset: {fileID: 0}\n");
            sb.Append("  m_Name: ").Append(UnityYamlWriter.Scalar(name)).Append('\n');
            sb.Append("  m_EditorData:\n");
            sb.Append("    serializedVersion: 2\n");
            sb.Append("    textureSettings:\n");
            sb.Append("      serializedVersion: 2\n");
            sb.Append("      anisoLevel: ").Append(texture.anisoLevel).Append('\n');
            sb.Append("      compressionQuality: 50\n");
            sb.Append("      maxTextureSize: ").Append(texture.maxTextureSize > 0 ? texture.maxTextureSize : 2048).Append('\n');
            sb.Append("      textureCompression: 0\n");
            sb.Append("      filterMode: ").Append((int)texture.filterMode).Append('\n');
            sb.Append("      generateMipMaps: ").Append(texture.generateMipMaps ? '1' : '0').Append('\n');
            sb.Append("      readable: ").Append(texture.readable ? '1' : '0').Append('\n');
            sb.Append("      crunchedCompression: 0\n");
            sb.Append("      sRGB: ").Append(texture.sRGB ? '1' : '0').Append('\n');
            sb.Append("    platformSettings: []\n");
            sb.Append("    packingSettings:\n");
            sb.Append("      serializedVersion: 2\n");
            sb.Append("      padding: ").Append(packing.padding).Append('\n');
            sb.Append("      blockOffset: ").Append(packing.blockOffset).Append('\n');
            sb.Append("      allowAlphaSplitting: 0\n");
            sb.Append("      enableRotation: ").Append(packing.enableRotation ? '1' : '0').Append('\n');
            sb.Append("      enableTightPacking: ").Append(packing.enableTightPacking ? '1' : '0').Append('\n');
            sb.Append("      enableAlphaDilation: ").Append(packing.enableAlphaDilation ? '1' : '0').Append('\n');
            sb.Append("    secondaryTextureSettings: {}\n");
            sb.Append("    variantMultiplier: 1\n");
            if (packables == null || packables.Count == 0)
            {
                sb.Append("    packables: []\n");
            }
            else
            {
                sb.Append("    packables:\n");
                for (int i = 0; i < packables.Count; i++)
                {
                    var obj = packables[i];
                    if (obj == null) continue;
                    string refText = FormatPackableRef(obj);
                    sb.Append("    - ").Append(refText).Append('\n');
                }
            }
            sb.Append("    bindAsDefault: ").Append(includeInBuild ? '1' : '0').Append('\n');
            sb.Append("    isAtlasV2: 0\n");
            sb.Append("    cachedData: {fileID: 0}\n");
            sb.Append("    packedSpriteRenderDataKeys: []\n");
            sb.Append("  m_MasterAtlas: {fileID: 0}\n");
            sb.Append("  m_PackedSprites: []\n");
            sb.Append("  m_PackedSpriteNamesToIndex: []\n");
            sb.Append("  m_RenderDataMap: {}\n");
            sb.Append("  m_Tag: ").Append(UnityYamlWriter.Scalar(name)).Append('\n');
            sb.Append("  m_IsVariant: 0\n");
            return sb.ToString();
        }

        static string FormatPackableRef(Object obj)
        {
            if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(obj, out string guid, out long fid) && !string.IsNullOrEmpty(guid))
            {
                string path = TryGetAssetPathForObject(obj);
                int typeCode = !string.IsNullOrEmpty(path) && AssetDatabase.IsValidFolder(path) ? 2 : 3;
                if (fid == 0)
                    fid = obj is Sprite ? 21300000L : obj is Texture2D ? 2800000L : 102900000L;
                return $"{{fileID: {fid}, guid: {guid}, type: {typeCode}}}";
            }
            string assetPath = TryGetAssetPathForObject(obj);
            if (!string.IsNullOrEmpty(assetPath))
            {
                string g = ResolveAssetGuidOrDiskMeta(assetPath);
                if (!string.IsNullOrEmpty(g))
                {
                    long fid2 = AssetDatabase.IsValidFolder(assetPath) ? 102900000L : obj is Sprite ? 21300000L : 2800000L;
                    int typeCode = AssetDatabase.IsValidFolder(assetPath) ? 2 : 3;
                    return $"{{fileID: {fid2}, guid: {g}, type: {typeCode}}}";
                }
            }
            return "{fileID: 0}";
        }

        static JsonObject SerializeSpriteAtlasState(
            string path,
            string guid,
            bool isV2,
            IReadOnlyList<Object> packables,
            SpriteAtlasPackingSettings packing,
            SpriteAtlasTextureSettings texture,
            bool includeInBuild)
        {
            var packArr = new JsonArray();
            foreach (var p in packables)
            {
                if (p == null) continue;
                string pPath = TryGetAssetPathForObject(p);
                packArr.Add(new JsonObject
                {
                    ["name"] = p.name ?? "",
                    ["type"] = p.GetType().Name,
                    ["path"] = string.IsNullOrEmpty(pPath) ? null : pPath,
                    ["guid"] = !string.IsNullOrEmpty(pPath) ? ResolveAssetGuidOrDiskMeta(pPath) : null,
                });
            }

            return new JsonObject
            {
                ["path"] = path,
                ["guid"] = guid,
                ["name"] = Path.GetFileNameWithoutExtension(path),
                ["version"] = isV2 ? "v2" : "v1",
                ["includeInBuild"] = includeInBuild,
                ["packableCount"] = packArr.Count,
                ["packables"] = packArr,
                ["packingSettings"] = new JsonObject
                {
                    ["padding"] = packing.padding,
                    ["blockOffset"] = packing.blockOffset,
                    ["allowRotation"] = packing.enableRotation,
                    ["enableRotation"] = packing.enableRotation,
                    ["tightPacking"] = packing.enableTightPacking,
                    ["enableTightPacking"] = packing.enableTightPacking,
                    ["enableAlphaDilation"] = packing.enableAlphaDilation,
                },
                ["textureSettings"] = new JsonObject
                {
                    ["sRGB"] = texture.sRGB,
                    ["filterMode"] = texture.filterMode.ToString(),
                    ["generateMipMaps"] = texture.generateMipMaps,
                    ["readable"] = texture.readable,
                    ["anisoLevel"] = texture.anisoLevel,
                    ["maxTextureSize"] = texture.maxTextureSize > 0 ? texture.maxTextureSize : 2048,
                },
            };
        }
    }
}
