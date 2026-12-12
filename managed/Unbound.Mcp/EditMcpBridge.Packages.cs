using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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
        // ── Section 17: Package & Assembly Definition Inspection / Authoring ──────────────────

        static readonly JsonDocumentOptions s_LenientJsonOptions = new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        static JsonNode HandlePackagesList(JsonElement args)
        {
            if (string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                throw new McpError("invalid_operation", "Project path is not set.");

            bool includeBuiltInModules = GetBool(args, "includeBuiltInModules") ?? true;
            bool includeIndirect = GetBool(args, "includeIndirect") ?? true;
            string search = GetString(args, "search");

            string packagesDir = Path.Combine(ProjectInfo.ProjectPath, "Packages");
            string realProjectRoot = !string.IsNullOrEmpty(ProjectInfo.ProjectRootPath)
                ? ProjectInfo.ProjectRootPath
                : ProjectInfo.ProjectPath;
            string realPackagesDir = Path.Combine(realProjectRoot, "Packages");
            string manifestFile = Path.Combine(packagesDir, "manifest.json");
            string lockFile = Path.Combine(packagesDir, "packages-lock.json");

            bool hasManifest = File.Exists(manifestFile);
            bool hasLock = File.Exists(lockFile);

            var requested = new Dictionary<string, string>(StringComparer.Ordinal);
            var scopedRegistries = new JsonArray();
            var testables = new JsonArray();

            if (hasManifest)
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(manifestFile), s_LenientJsonOptions);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        if (root.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var prop in deps.EnumerateObject())
                            {
                                if (prop.Value.ValueKind == JsonValueKind.String)
                                    requested[prop.Name] = prop.Value.GetString() ?? "";
                            }
                        }
                        if (root.TryGetProperty("scopedRegistries", out var regs) && regs.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var r in regs.EnumerateArray())
                                scopedRegistries.Add(JsonNode.Parse(r.GetRawText(), null, s_LenientJsonOptions));
                        }
                        if (root.TryGetProperty("testables", out var tests) && tests.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var t in tests.EnumerateArray())
                                if (t.ValueKind == JsonValueKind.String)
                                    testables.Add(t.GetString());
                        }
                    }
                }
                catch (Exception ex)
                {
                    throw new McpError("parse_error", $"Failed to parse Packages/manifest.json: {ex.Message}");
                }
            }

            var lockEntries = new Dictionary<string, LockPackageInfo>(StringComparer.Ordinal);
            if (hasLock)
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(lockFile), s_LenientJsonOptions);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object
                        && root.TryGetProperty("dependencies", out var deps)
                        && deps.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in deps.EnumerateObject())
                        {
                            if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                            var info = new LockPackageInfo
                            {
                                Version = GetString(prop.Value, "version"),
                                Source = GetString(prop.Value, "source"),
                                Depth = GetInt(prop.Value, "depth"),
                                Url = GetString(prop.Value, "url"),
                                Hash = GetString(prop.Value, "hash"),
                            };
                            if (prop.Value.TryGetProperty("dependencies", out var subDeps) && subDeps.ValueKind == JsonValueKind.Object)
                            {
                                info.Dependencies = new JsonObject();
                                foreach (var sub in subDeps.EnumerateObject())
                                    info.Dependencies[sub.Name] = sub.Value.ValueKind == JsonValueKind.String ? sub.Value.GetString() : sub.Value.GetRawText();
                            }
                            lockEntries[prop.Name] = info;
                        }
                    }
                }
                catch (Exception ex)
                {
                    throw new McpError("parse_error", $"Failed to parse Packages/packages-lock.json: {ex.Message}");
                }
            }

            // Detect genuinely embedded packages under the real project root's Packages/<dir>/package.json
            // (not ProjectView's symlinked built-in/registry package mounts).
            var embedded = new Dictionary<string, (string Version, string Folder)>(StringComparer.Ordinal);
            if (Directory.Exists(realPackagesDir))
            {
                foreach (var dir in Directory.GetDirectories(realPackagesDir))
                {
                    var pkgJson = Path.Combine(dir, "package.json");
                    if (!File.Exists(pkgJson)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(pkgJson), s_LenientJsonOptions);
                        if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                        string name = GetString(doc.RootElement, "name");
                        string ver = GetString(doc.RootElement, "version") ?? "";
                        if (!string.IsNullOrEmpty(name))
                            embedded[name] = (ver, Path.GetFileName(dir));
                    }
                    catch
                    {
                        // Ignore malformed embedded package manifests while listing others.
                    }
                }
            }

            var allNames = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var k in requested.Keys) allNames.Add(k);
            foreach (var k in lockEntries.Keys) allNames.Add(k);
            foreach (var k in embedded.Keys) allNames.Add(k);

            var packagesArr = new JsonArray();
            foreach (var name in allNames)
            {
                bool isDirect = requested.TryGetValue(name, out var reqVer);
                bool hasLockEntry = lockEntries.TryGetValue(name, out var lockInfo);
                bool isEmbedded = embedded.TryGetValue(name, out var embInfo);
                bool isBuiltIn = name.StartsWith("com.unity.modules.", StringComparison.Ordinal);

                if (!includeBuiltInModules && isBuiltIn) continue;
                if (!includeIndirect && !isDirect && !isEmbedded) continue;
                if (!string.IsNullOrEmpty(search) && name.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0) continue;

                string resolvedVersion = hasLockEntry && !string.IsNullOrEmpty(lockInfo.Version)
                    ? lockInfo.Version
                    : (isEmbedded && !string.IsNullOrEmpty(embInfo.Version) ? embInfo.Version : null);
                string source = hasLockEntry && !string.IsNullOrEmpty(lockInfo.Source)
                    ? lockInfo.Source
                    : InferPackageSource(name, reqVer, isEmbedded);
                int? depth = hasLockEntry && lockInfo.Depth.HasValue
                    ? lockInfo.Depth.Value
                    : (isDirect || isEmbedded ? 0 : (int?)null);

                var item = new JsonObject
                {
                    ["name"] = name,
                    ["version"] = resolvedVersion ?? reqVer ?? "",
                    ["requestedVersion"] = isDirect ? reqVer : null,
                    ["resolvedVersion"] = resolvedVersion,
                    ["source"] = source,
                    ["depth"] = depth,
                    ["direct"] = isDirect,
                    ["isBuiltInModule"] = isBuiltIn,
                };
                if (isEmbedded) item["embeddedPath"] = "Packages/" + embInfo.Folder;
                if (hasLockEntry && !string.IsNullOrEmpty(lockInfo.Url)) item["url"] = lockInfo.Url;
                if (hasLockEntry && !string.IsNullOrEmpty(lockInfo.Hash)) item["hash"] = lockInfo.Hash;
                if (hasLockEntry && lockInfo.Dependencies != null) item["dependencies"] = lockInfo.Dependencies.DeepClone();
                packagesArr.Add(item);
            }

            return new JsonObject
            {
                ["hasManifest"] = hasManifest,
                ["hasLockFile"] = hasLock,
                ["manifestPath"] = hasManifest ? "Packages/manifest.json" : null,
                ["lockPath"] = hasLock ? "Packages/packages-lock.json" : null,
                ["count"] = packagesArr.Count,
                ["packages"] = packagesArr,
                ["scopedRegistries"] = scopedRegistries,
                ["testables"] = testables,
            };
        }

        sealed class LockPackageInfo
        {
            internal string Version;
            internal string Source;
            internal int? Depth;
            internal string Url;
            internal string Hash;
            internal JsonObject Dependencies;
        }

        static string InferPackageSource(string name, string reqVer, bool isEmbedded)
        {
            if (isEmbedded) return "embedded";
            if (name.StartsWith("com.unity.modules.", StringComparison.Ordinal)) return "builtin";
            if (!string.IsNullOrEmpty(reqVer))
            {
                if (reqVer.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
                    return reqVer.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ? "local-tarball" : "local";
                if (reqVer.Contains("://", StringComparison.Ordinal) || reqVer.StartsWith("git+", StringComparison.OrdinalIgnoreCase) || reqVer.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
                    return "git";
            }
            return "registry";
        }

        // ── Assembly Definitions (.asmdef) ────────────────────────────────────────────────────

        static JsonNode HandleAsmdefList(JsonElement args)
        {
            if (string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                throw new McpError("invalid_operation", "Project path is not set.");

            bool includePackages = GetBool(args, "includePackages") ?? false;
            string search = GetString(args, "search");

            var roots = new List<(string Prefix, string FullDir)>
            {
                ("Assets", Path.Combine(ProjectInfo.ProjectPath, "Assets")),
            };
            if (includePackages)
                roots.Add(("Packages", Path.Combine(ProjectInfo.ProjectPath, "Packages")));

            // Collect all .asmdef / .asmref directories so script ownership counts match Unity's folder boundaries.
            var asmdefFiles = new List<(string AssetPath, string FullPath, string FullDir)>();
            var boundaryDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (prefix, fullRoot) in roots)
            {
                if (!Directory.Exists(fullRoot)) continue;
                foreach (var file in Directory.EnumerateFiles(fullRoot, "*.asmdef", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(ProjectInfo.ProjectPath, file).Replace('\\', '/');
                    var dir = Path.GetFullPath(Path.GetDirectoryName(file) ?? fullRoot);
                    asmdefFiles.Add((rel, file, dir));
                    boundaryDirs.Add(dir);
                }
                foreach (var file in Directory.EnumerateFiles(fullRoot, "*.asmref", SearchOption.AllDirectories))
                {
                    var dir = Path.GetFullPath(Path.GetDirectoryName(file) ?? fullRoot);
                    boundaryDirs.Add(dir);
                }
            }

            asmdefFiles.Sort((a, b) => string.CompareOrdinal(a.AssetPath, b.AssetPath));

            var assemblies = new JsonArray();
            foreach (var (assetPath, fullPath, fullDir) in asmdefFiles)
            {
                var entry = ReadAsmdefEntry(assetPath, fullPath, fullDir, boundaryDirs);
                if (!string.IsNullOrEmpty(search))
                {
                    string asmName = entry["name"]?.GetValue<string>() ?? "";
                    if (asmName.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0
                        && assetPath.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                }
                assemblies.Add(entry);
            }

            return new JsonObject
            {
                ["count"] = assemblies.Count,
                ["assemblies"] = assemblies,
            };
        }

        static JsonObject ReadAsmdefEntry(string assetPath, string fullPath, string fullDir, HashSet<string> boundaryDirs)
        {
            string asmName = Path.GetFileNameWithoutExtension(assetPath);
            string rootNamespace = "";
            var references = new JsonArray();
            var includePlatforms = new JsonArray();
            var excludePlatforms = new JsonArray();
            var precompiledReferences = new JsonArray();
            var defineConstraints = new JsonArray();
            var versionDefines = new JsonArray();
            bool allowUnsafeCode = false;
            bool overrideReferences = false;
            bool autoReferenced = true;
            bool noEngineReferences = false;
            bool isEditor = false;
            string parseError = null;

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(fullPath), s_LenientJsonOptions);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    asmName = GetString(root, "name") ?? asmName;
                    rootNamespace = GetString(root, "rootNamespace") ?? "";
                    allowUnsafeCode = GetBool(root, "allowUnsafeCode") ?? false;
                    overrideReferences = GetBool(root, "overrideReferences") ?? false;
                    autoReferenced = GetBool(root, "autoReferenced") ?? true;
                    noEngineReferences = GetBool(root, "noEngineReferences") ?? false;

                    CopyStringArrayProp(root, "references", references);
                    CopyStringArrayProp(root, "includePlatforms", includePlatforms);
                    CopyStringArrayProp(root, "excludePlatforms", excludePlatforms);
                    CopyStringArrayProp(root, "precompiledReferences", precompiledReferences);
                    CopyStringArrayProp(root, "defineConstraints", defineConstraints);
                    if (root.TryGetProperty("versionDefines", out var vdEl) && vdEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var v in vdEl.EnumerateArray())
                            versionDefines.Add(JsonNode.Parse(v.GetRawText(), null, s_LenientJsonOptions));
                    }
                    foreach (var p in includePlatforms)
                    {
                        if (string.Equals(p?.GetValue<string>(), "Editor", StringComparison.OrdinalIgnoreCase))
                        {
                            isEditor = true;
                            break;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                parseError = ex.Message;
            }

            string guid = ReadGuidForAsset(assetPath, fullPath);
            int slash = assetPath.LastIndexOf('/');
            string directory = slash > 0 ? assetPath.Substring(0, slash) : assetPath;
            int scriptCount = CountOwnedScripts(fullDir, boundaryDirs);

            var obj = new JsonObject
            {
                ["name"] = asmName,
                ["path"] = assetPath,
                ["directory"] = directory,
                ["guid"] = string.IsNullOrEmpty(guid) ? null : guid,
                ["rootNamespace"] = rootNamespace,
                ["references"] = references,
                ["includePlatforms"] = includePlatforms,
                ["excludePlatforms"] = excludePlatforms,
                ["allowUnsafeCode"] = allowUnsafeCode,
                ["overrideReferences"] = overrideReferences,
                ["precompiledReferences"] = precompiledReferences,
                ["autoReferenced"] = autoReferenced,
                ["defineConstraints"] = defineConstraints,
                ["versionDefines"] = versionDefines,
                ["noEngineReferences"] = noEngineReferences,
                ["isEditor"] = isEditor,
                ["scriptCount"] = scriptCount,
            };
            if (!string.IsNullOrEmpty(parseError)) obj["parseError"] = parseError;
            return obj;
        }

        static void CopyStringArrayProp(JsonElement obj, string propName, JsonArray dest)
        {
            if (!obj.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array) return;
            foreach (var item in arr.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String)
                    dest.Add(item.GetString());
        }

        static int CountOwnedScripts(string asmdefDir, HashSet<string> boundaryDirs)
        {
            if (!Directory.Exists(asmdefDir)) return 0;
            int count = 0;
            var stack = new Stack<string>();
            stack.Push(asmdefDir);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                foreach (var _ in Directory.EnumerateFiles(cur, "*.cs", SearchOption.TopDirectoryOnly))
                    count++;
                foreach (var sub in Directory.EnumerateDirectories(cur))
                {
                    var fullSub = Path.GetFullPath(sub);
                    if (boundaryDirs.Contains(fullSub)) continue;
                    stack.Push(fullSub);
                }
            }
            return count;
        }

        static string ReadGuidForAsset(string assetPath, string fullPath)
        {
            if (Native.IsReady)
            {
                string guid = AssetDatabase.AssetPathToGUID(assetPath);
                if (!string.IsNullOrEmpty(guid)) return guid;
            }
            string metaPath = fullPath + ".meta";
            if (!File.Exists(metaPath)) return null;
            foreach (var line in File.ReadLines(metaPath))
            {
                if (line.StartsWith("guid:", StringComparison.Ordinal))
                    return line.Substring(5).Trim();
            }
            return null;
        }

        static JsonNode HandleAsmdefCreate(JsonElement args)
        {
            RequireEditMode("asmdef_create");
            if (ProjectInfo.ReadOnly)
                throw new McpError("invalid_operation", "Cannot create an .asmdef in a read-only project.");
            if (string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                throw new McpError("invalid_operation", "Project path is not set.");

            string path = ValidateProjectAssetPath(RequireString(args, "path"));
            if (!path.StartsWith("Assets/", StringComparison.Ordinal))
                throw new McpError("invalid_argument", $"Parameter 'path' ('{path}') must be under 'Assets/'.");
            if (!path.EndsWith(".asmdef", StringComparison.OrdinalIgnoreCase))
                throw new McpError("invalid_argument", $"Parameter 'path' ('{path}') must end with '.asmdef'.");

            string defaultName = Path.GetFileNameWithoutExtension(path);
            if (string.IsNullOrWhiteSpace(defaultName))
                throw new McpError("invalid_argument", $"Parameter 'path' ('{path}') must have a non-empty filename before '.asmdef'.");
            string asmName = GetString(args, "name") ?? defaultName;
            if (string.IsNullOrWhiteSpace(asmName) || asmName.IndexOfAny(new[] { '/', '\\', '\0' }) >= 0)
                throw new McpError("invalid_argument", $"Invalid assembly name '{asmName}'.");

            string rootNamespace = GetString(args, "rootNamespace") ?? "";
            var references = ParseOptionalStringList(args, "references");
            var includePlatforms = ParseOptionalStringList(args, "includePlatforms");
            var excludePlatforms = ParseOptionalStringList(args, "excludePlatforms");
            bool allowUnsafeCode = GetBool(args, "allowUnsafeCode") ?? false;
            bool overrideReferences = GetBool(args, "overrideReferences") ?? false;
            var precompiledReferences = ParseOptionalStringList(args, "precompiledReferences");
            bool autoReferenced = GetBool(args, "autoReferenced") ?? true;
            var defineConstraints = ParseOptionalStringList(args, "defineConstraints");
            bool noEngineReferences = GetBool(args, "noEngineReferences") ?? false;
            bool overwrite = GetBool(args, "overwrite") ?? false;

            if (includePlatforms.Count > 0 && excludePlatforms.Count > 0)
            {
                throw new McpError(
                    "invalid_argument",
                    "Cannot specify both 'includePlatforms' and 'excludePlatforms' in the same .asmdef.");
            }

            var versionDefines = new List<(string Name, string Expression, string Define)>();
            if (TryProp(args, "versionDefines", out var vdEl) && vdEl.ValueKind != JsonValueKind.Null)
            {
                if (vdEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "Parameter 'versionDefines' must be an array of {name, expression, define}.");
                for (int i = 0; i < vdEl.GetArrayLength(); i++)
                {
                    var item = vdEl[i];
                    if (item.ValueKind != JsonValueKind.Object)
                        throw new McpError("type_mismatch", $"versionDefines[{i}] must be an object.");
                    string vdName = RequireString(item, "name");
                    string vdExpr = GetString(item, "expression") ?? "";
                    string vdDef = RequireString(item, "define");
                    versionDefines.Add((vdName, vdExpr, vdDef));
                }
            }

            string fullPath = Path.Combine(ProjectInfo.ProjectPath, path);
            string fullDir = Path.GetDirectoryName(fullPath);

            if (File.Exists(fullPath) && !overwrite)
                throw new McpError("already_exists", $"Assembly definition '{path}' already exists. Pass overwrite: true to replace it.");

            // Unity enforces at most one .asmdef or .asmref per folder.
            if (!string.IsNullOrEmpty(fullDir) && Directory.Exists(fullDir))
            {
                foreach (var existing in Directory.EnumerateFiles(fullDir, "*.asmdef", SearchOption.TopDirectoryOnly))
                {
                    if (!string.Equals(Path.GetFullPath(existing), Path.GetFullPath(fullPath), StringComparison.OrdinalIgnoreCase))
                    {
                        string otherRel = Path.GetRelativePath(ProjectInfo.ProjectPath, existing).Replace('\\', '/');
                        throw new McpError(
                            "invalid_operation",
                            $"Folder already contains another assembly definition '{otherRel}'. Unity allows only one .asmdef or .asmref per folder.");
                    }
                }
                foreach (var existing in Directory.EnumerateFiles(fullDir, "*.asmref", SearchOption.TopDirectoryOnly))
                {
                    string otherRel = Path.GetRelativePath(ProjectInfo.ProjectPath, existing).Replace('\\', '/');
                    throw new McpError(
                        "invalid_operation",
                        $"Folder already contains an assembly reference '{otherRel}'. Unity allows only one .asmdef or .asmref per folder.");
                }
            }

            if (Native.IsReady)
                EnsureParentFolderExists(path);
            if (!string.IsNullOrEmpty(fullDir))
                Directory.CreateDirectory(fullDir);

            string jsonText = FormatUnityAsmdefJson(
                asmName,
                rootNamespace,
                references,
                includePlatforms,
                excludePlatforms,
                allowUnsafeCode,
                overrideReferences,
                precompiledReferences,
                autoReferenced,
                defineConstraints,
                versionDefines,
                noEngineReferences);
            File.WriteAllText(fullPath, jsonText, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            // Generate standard Unity AssemblyDefinitionImporter .meta (preserving existing GUID on overwrite).
            string metaPath = fullPath + ".meta";
            if (!File.Exists(metaPath))
            {
                if (Native.IsReady)
                {
                    AssetDatabase.Refresh(ImportAssetOptions.Default);
                }
                if (!File.Exists(metaPath))
                {
                    string newGuid = Guid.NewGuid().ToString("N");
                    string metaContent =
                        "fileFormatVersion: 2\n" +
                        "guid: " + newGuid + "\n" +
                        "AssemblyDefinitionImporter:\n" +
                        "  externalObjects: {}\n" +
                        "  userData: \n" +
                        "  assetBundleName: \n" +
                        "  assetBundleVariant: \n";
                    File.WriteAllText(metaPath, metaContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                }
            }
            else if (Native.IsReady)
            {
                AssetDatabase.Refresh(ImportAssetOptions.Default);
            }

            string normalizedFullDir = Path.GetFullPath(fullDir ?? ProjectInfo.ProjectPath);
            var boundaryDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                normalizedFullDir,
            };
            if (Directory.Exists(normalizedFullDir))
            {
                foreach (var childAsmdef in Directory.EnumerateFiles(normalizedFullDir, "*.asmdef", SearchOption.AllDirectories))
                    boundaryDirs.Add(Path.GetFullPath(Path.GetDirectoryName(childAsmdef) ?? normalizedFullDir));
                foreach (var childAsmref in Directory.EnumerateFiles(normalizedFullDir, "*.asmref", SearchOption.AllDirectories))
                    boundaryDirs.Add(Path.GetFullPath(Path.GetDirectoryName(childAsmref) ?? normalizedFullDir));
            }
            var created = ReadAsmdefEntry(path, fullPath, normalizedFullDir, boundaryDirs);
            created["created"] = true;
            created["metaPath"] = path + ".meta";
            return created;
        }

        static List<string> ParseOptionalStringList(JsonElement obj, string propName)
        {
            var list = new List<string>();
            if (!TryProp(obj, propName, out var el) || el.ValueKind == JsonValueKind.Null) return list;
            if (el.ValueKind != JsonValueKind.Array)
                throw new McpError("type_mismatch", $"Parameter '{propName}' must be an array of strings.");
            foreach (var item in el.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String)
                    throw new McpError("type_mismatch", $"Every entry in '{propName}' must be a string.");
                var s = item.GetString();
                if (!string.IsNullOrEmpty(s))
                    list.Add(s);
            }
            return list;
        }

        static string FormatUnityAsmdefJson(
            string name,
            string rootNamespace,
            List<string> references,
            List<string> includePlatforms,
            List<string> excludePlatforms,
            bool allowUnsafeCode,
            bool overrideReferences,
            List<string> precompiledReferences,
            bool autoReferenced,
            List<string> defineConstraints,
            List<(string Name, string Expression, string Define)> versionDefines,
            bool noEngineReferences)
        {
            var sb = new StringBuilder();
            sb.Append("{\n");
            AppendJsonStringField(sb, "name", name, comma: true);
            AppendJsonStringField(sb, "rootNamespace", rootNamespace, comma: true);
            AppendJsonStringArrayField(sb, "references", references, comma: true);
            AppendJsonStringArrayField(sb, "includePlatforms", includePlatforms, comma: true);
            AppendJsonStringArrayField(sb, "excludePlatforms", excludePlatforms, comma: true);
            AppendJsonBoolField(sb, "allowUnsafeCode", allowUnsafeCode, comma: true);
            AppendJsonBoolField(sb, "overrideReferences", overrideReferences, comma: true);
            AppendJsonStringArrayField(sb, "precompiledReferences", precompiledReferences, comma: true);
            AppendJsonBoolField(sb, "autoReferenced", autoReferenced, comma: true);
            AppendJsonStringArrayField(sb, "defineConstraints", defineConstraints, comma: true);

            sb.Append("    \"versionDefines\": ");
            if (versionDefines.Count == 0)
            {
                sb.Append("[],\n");
            }
            else
            {
                sb.Append("[\n");
                for (int i = 0; i < versionDefines.Count; i++)
                {
                    var vd = versionDefines[i];
                    sb.Append("        {\n");
                    sb.Append("            \"name\": ").Append(JsonSerializer.Serialize(vd.Name)).Append(",\n");
                    sb.Append("            \"expression\": ").Append(JsonSerializer.Serialize(vd.Expression)).Append(",\n");
                    sb.Append("            \"define\": ").Append(JsonSerializer.Serialize(vd.Define)).Append('\n');
                    sb.Append(i + 1 < versionDefines.Count ? "        },\n" : "        }\n");
                }
                sb.Append("    ],\n");
            }

            AppendJsonBoolField(sb, "noEngineReferences", noEngineReferences, comma: false);
            sb.Append("}\n");
            return sb.ToString();
        }

        static void AppendJsonStringField(StringBuilder sb, string key, string value, bool comma)
        {
            sb.Append("    \"").Append(key).Append("\": ").Append(JsonSerializer.Serialize(value ?? ""));
            sb.Append(comma ? ",\n" : "\n");
        }

        static void AppendJsonBoolField(StringBuilder sb, string key, bool value, bool comma)
        {
            sb.Append("    \"").Append(key).Append("\": ").Append(value ? "true" : "false");
            sb.Append(comma ? ",\n" : "\n");
        }

        static void AppendJsonStringArrayField(StringBuilder sb, string key, List<string> values, bool comma)
        {
            sb.Append("    \"").Append(key).Append("\": ");
            if (values.Count == 0)
            {
                sb.Append(comma ? "[],\n" : "[]\n");
                return;
            }
            sb.Append("[\n");
            for (int i = 0; i < values.Count; i++)
            {
                sb.Append("        ").Append(JsonSerializer.Serialize(values[i]));
                sb.Append(i + 1 < values.Count ? ",\n" : "\n");
            }
            sb.Append(comma ? "    ],\n" : "    ]\n");
        }
    }
}
