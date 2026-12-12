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
        // ── Section 27: Asset, Scene, Mesh & Texture Diagnostics ──────────────────────────────

        static readonly HashSet<string> s_DefaultReferenceScanExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".unity",
            ".prefab",
            ".mat",
            ".asset",
            ".controller",
            ".overrideController",
            ".anim",
            ".terrainlayer",
            ".spriteatlas",
            ".spriteatlasv2",
            ".physicMaterial",
            ".physicsMaterial",
            ".physicsMaterial2D",
            ".renderTexture",
            ".lighting",
            ".playable",
            ".mixer",
            ".mask",
            ".guiskin",
            ".fontsettings",
            ".flare",
            ".preset",
            ".signal",
            ".inputactions",
        };

        static readonly string[] s_DefaultTexturePlatformNames =
        {
            "DefaultTexturePlatform",
            "Standalone",
            "Android",
            "iPhone",
            "WebGL",
        };

        // ── scene_dependencies ────────────────────────────────────────────────────────────────

        static JsonNode HandleSceneDependencies(JsonElement args)
        {
            string sceneArg = GetString(args, "scene");
            bool recursive = GetBool(args, "recursive") ?? true;
            int maxResults = GetInt(args, "maxResults") ?? 500;
            if (maxResults < 1 || maxResults > 5000)
                throw new McpError("invalid_argument", $"maxResults must be in [1, 5000], got {maxResults}.");

            SceneData liveScene = null;
            string scenePath = null;
            if (!string.IsNullOrEmpty(sceneArg))
            {
                string norm = sceneArg.Replace('\\', '/');
                // Check if it matches an open scene first.
                foreach (var s in SceneRegistry.Loaded)
                {
                    if (s == null || SceneRegistry.IsDontDestroyOnLoad(s)) continue;
                    if (string.Equals(s.Path, norm, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(s.Name, norm, StringComparison.OrdinalIgnoreCase))
                    {
                        liveScene = s;
                        scenePath = s.Path;
                        break;
                    }
                }
                if (liveScene == null)
                {
                    scenePath = ValidateProjectAssetPath(norm, "scene");
                    if (!scenePath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                        throw new McpError("invalid_argument", $"Scene path '{scenePath}' must end with '.unity' or name a loaded scene.");
                    string full = ResolveProjectFullPath(scenePath);
                    if (!AssetDatabase.AssetPathExists(scenePath) && !File.Exists(full))
                        throw new McpError("not_found", $"Scene '{scenePath}' was not found.");
                }
            }
            else
            {
                liveScene = ResolveScene(null, requireLoaded: true);
                scenePath = liveScene.Path;
            }

            Dictionary<string, string> diskGuidToPath = null;
            string ResolveGuidToPath(string guid)
            {
                if (string.IsNullOrEmpty(guid)) return "";
                if (Native.IsReady)
                {
                    string p = AssetDatabase.GUIDToAssetPath(guid);
                    if (!string.IsNullOrEmpty(p)) return p;
                }
                diskGuidToPath ??= BuildDiskGuidMap(maxScanAssets: 25000);
                return diskGuidToPath.TryGetValue(guid, out var dp) ? dp : "";
            }

            string ResolvePathToGuid(string p) => string.IsNullOrEmpty(p) ? "" : (ResolveAssetGuidOrDiskMeta(p) ?? "");

            bool GuidAssetExists(string guid)
            {
                if (IsBuiltinUnityGuid(guid)) return true;
                string p = ResolveGuidToPath(guid);
                if (string.IsNullOrEmpty(p)) return false;
                if (Native.IsReady && AssetDatabase.AssetPathExists(p)) return true;
                if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                {
                    string full = ResolveProjectFullPath(p);
                    return File.Exists(full) || Directory.Exists(full);
                }
                return false;
            }

            string sceneGuid = !string.IsNullOrEmpty(scenePath) ? ResolvePathToGuid(scenePath) : "";
            var directByKey = new Dictionary<string, (string Guid, string Path, bool Exists)>(StringComparer.OrdinalIgnoreCase);
            var missingScripts = new JsonArray();
            var brokenRefs = new JsonArray();
            var brokenDedup = new HashSet<string>(StringComparer.Ordinal);
            var liveMissingScriptPaths = new HashSet<string>(StringComparer.Ordinal);
            var liveMissingPrefabPaths = new HashSet<string>(StringComparer.Ordinal);

            // 1) Collect live scene dependencies, missing scripts, and missing prefabs.
            if (liveScene != null)
            {
                foreach (var rootGo in liveScene.Roots)
                {
                    if (rootGo == null || rootGo.m_Destroyed) continue;
                    CollectLiveSceneDependenciesAndIssues(
                        rootGo,
                        sceneGuid,
                        ResolvePathToGuid,
                        directByKey,
                        missingScripts,
                        brokenRefs,
                        brokenDedup,
                        liveMissingScriptPaths,
                        liveMissingPrefabPaths);
                }

                // Include skybox / lighting references from RenderSettings if active scene.
                if (ReferenceEquals(liveScene, SceneRegistry.Active) && RenderSettings.skybox != null)
                    RecordLiveAssetDependency(RenderSettings.skybox, sceneGuid, ResolvePathToGuid, directByKey);
            }

            // 2) For saved scene files on disk, also scan YAML GUIDs to catch serialized references & dangling GUIDs.
            // Skip disk scanning when the live scene is dirty so unsaved edits don't surface stale disk refs.
            bool scannedDiskFile = false;
            if ((liveScene == null || !liveScene.IsDirty)
                && !string.IsNullOrEmpty(scenePath)
                && !string.IsNullOrEmpty(ProjectInfo.ProjectPath))
            {
                string fullPath = ResolveProjectFullPath(scenePath);
                if (File.Exists(fullPath))
                {
                    scannedDiskFile = true;
                    CollectDirectDependenciesForAsset(scenePath, sceneGuid, ResolveGuidToPath, ResolvePathToGuid, directByKey);

                    var diagCollector = new ValidationCollector(maxResults);
                    ScanYamlFileForDiagnostics(
                        fullPath,
                        scenePath,
                        isStandaloneAsset: liveScene == null,
                        liveMissingScriptPaths,
                        liveMissingPrefabPaths,
                        GuidAssetExists,
                        ResolveGuidToPath,
                        diagCollector);

                    foreach (var issueNode in diagCollector.Issues)
                    {
                        if (issueNode is not JsonObject io) continue;
                        string code = io["code"]?.GetValue<string>() ?? "";
                        string ownerPath = io["gameObjectPath"]?.GetValue<string>() ?? "";
                        string comp = io["component"]?.GetValue<string>() ?? "";
                        string field = io["field"]?.GetValue<string>() ?? "";
                        string msg = io["message"]?.GetValue<string>() ?? "";

                        if (code == "missing_script")
                        {
                            string k = $"ms|{ownerPath}|{msg}";
                            if (brokenDedup.Add(k))
                            {
                                missingScripts.Add(new JsonObject
                                {
                                    ["gameObjectPath"] = ownerPath,
                                    ["message"] = msg,
                                });
                            }
                        }
                        else if (code == "missing_asset_reference" || code == "missing_prefab_asset")
                        {
                            string extractedGuid = "";
                            var m = Regex.Match(msg, @"GUID '([0-9a-fA-F]{32})'");
                            if (m.Success) extractedGuid = m.Groups[1].Value;
                            string k = $"br|{code}|{ownerPath}|{comp}|{field}|{extractedGuid}";
                            if (brokenDedup.Add(k))
                            {
                                brokenRefs.Add(new JsonObject
                                {
                                    ["kind"] = code,
                                    ["guid"] = extractedGuid,
                                    ["ownerPath"] = ownerPath,
                                    ["component"] = comp,
                                    ["field"] = field,
                                    ["message"] = msg,
                                });
                            }
                        }
                    }
                }
            }

            // 3) Transitive dependency BFS (cycle-safe, bounded by maxResults).
            var allByKey = new Dictionary<string, (string Guid, string Path, bool Exists)>(directByKey, StringComparer.OrdinalIgnoreCase);
            bool truncated = allByKey.Count > maxResults;
            if (recursive && !truncated)
            {
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(sceneGuid)) visited.Add(sceneGuid);
                var queue = new Queue<(string Guid, string Path)>();
                foreach (var kv in directByKey)
                {
                    if (kv.Value.Exists && !string.IsNullOrEmpty(kv.Value.Path) && visited.Add(kv.Key))
                        queue.Enqueue((kv.Value.Guid, kv.Value.Path));
                }

                var stepMap = new Dictionary<string, (string Guid, string Path, bool Exists)>(StringComparer.OrdinalIgnoreCase);
                while (queue.Count > 0 && !truncated)
                {
                    var (curGuid, curPath) = queue.Dequeue();
                    stepMap.Clear();
                    CollectDirectDependenciesForAsset(curPath, curGuid, ResolveGuidToPath, ResolvePathToGuid, stepMap);
                    foreach (var kv in stepMap)
                    {
                        if (!string.IsNullOrEmpty(sceneGuid) && string.Equals(kv.Value.Guid, sceneGuid, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!allByKey.ContainsKey(kv.Key))
                        {
                            if (allByKey.Count >= maxResults)
                            {
                                truncated = true;
                                break;
                            }
                            allByKey[kv.Key] = kv.Value;
                        }
                        if (!truncated && kv.Value.Exists && !string.IsNullOrEmpty(kv.Value.Path) && visited.Add(kv.Key))
                            queue.Enqueue((kv.Value.Guid, kv.Value.Path));
                    }
                }
            }

            // Surface any broken/non-existent dependency GUIDs not already listed in brokenRefs.
            foreach (var dep in allByKey.Values)
            {
                if (!dep.Exists && !string.IsNullOrEmpty(dep.Guid))
                {
                    string k = $"br|missing_guid|{dep.Guid}";
                    bool alreadyPresent = false;
                    foreach (var br in brokenRefs)
                    {
                        if (br is JsonObject bo && string.Equals(bo["guid"]?.GetValue<string>(), dep.Guid, StringComparison.OrdinalIgnoreCase))
                        {
                            alreadyPresent = true;
                            break;
                        }
                    }
                    if (!alreadyPresent && brokenDedup.Add(k))
                    {
                        brokenRefs.Add(new JsonObject
                        {
                            ["kind"] = "missing_asset_reference",
                            ["guid"] = dep.Guid,
                            ["ownerPath"] = scenePath ?? liveScene?.Name ?? "",
                            ["component"] = "",
                            ["field"] = "",
                            ["message"] = $"Scene or dependency references missing asset GUID '{dep.Guid}'.",
                        });
                    }
                }
            }

            var directSorted = new List<(string Guid, string Path, bool Exists)>(directByKey.Values);
            directSorted.Sort((a, b) => string.CompareOrdinal(a.Path + "|" + a.Guid, b.Path + "|" + b.Guid));
            var directArr = new JsonArray();
            foreach (var dep in directSorted)
            {
                if (directArr.Count >= maxResults) { truncated = true; break; }
                directArr.Add(BuildDependencyEntryJson(dep.Guid, dep.Path, dep.Exists));
            }

            var allSorted = new List<(string Guid, string Path, bool Exists)>(allByKey.Values);
            allSorted.Sort((a, b) => string.CompareOrdinal(a.Path + "|" + a.Guid, b.Path + "|" + b.Guid));
            var allArr = new JsonArray();
            foreach (var dep in allSorted)
            {
                if (allArr.Count >= maxResults) { truncated = true; break; }
                allArr.Add(BuildDependencyEntryJson(dep.Guid, dep.Path, dep.Exists));
            }

            return new JsonObject
            {
                ["scene"] = !string.IsNullOrEmpty(scenePath) ? scenePath : (liveScene?.Name ?? ""),
                ["guid"] = string.IsNullOrEmpty(sceneGuid) ? null : sceneGuid,
                ["isDirty"] = liveScene?.IsDirty ?? false,
                ["scannedDiskFile"] = scannedDiskFile,
                ["recursive"] = recursive,
                ["ok"] = missingScripts.Count == 0 && brokenRefs.Count == 0,
                ["directCount"] = directByKey.Count,
                ["directDependencies"] = directArr,
                ["dependencyCount"] = allByKey.Count,
                ["dependencies"] = allArr,
                ["missingScriptCount"] = missingScripts.Count,
                ["missingScripts"] = missingScripts,
                ["brokenReferenceCount"] = brokenRefs.Count,
                ["brokenReferences"] = brokenRefs,
                ["truncated"] = truncated,
            };
        }

        static void CollectLiveSceneDependenciesAndIssues(
            GameObject go,
            string sceneGuid,
            Func<string, string> resolvePathToGuid,
            Dictionary<string, (string Guid, string Path, bool Exists)> directDeps,
            JsonArray missingScripts,
            JsonArray brokenRefs,
            HashSet<string> brokenDedup,
            HashSet<string> liveMissingScriptPaths,
            HashSet<string> liveMissingPrefabPaths)
        {
            string goPath = HierarchyPath(go.transform);

            if (go.m_MissingScriptCount > 0)
            {
                liveMissingScriptPaths.Add(goPath);
                string msg = go.m_MissingScriptCount == 1
                    ? $"GameObject '{goPath}' has a missing script component."
                    : $"GameObject '{goPath}' has {go.m_MissingScriptCount} missing script components.";
                if (brokenDedup.Add($"ms|{goPath}|{msg}"))
                {
                    missingScripts.Add(new JsonObject
                    {
                        ["gameObjectPath"] = goPath,
                        ["message"] = msg,
                    });
                }
            }

            if (PrefabUtility.IsAnyPrefabInstanceRoot(go))
            {
                if (PrefabUtility.IsPrefabAssetMissing(go))
                {
                    liveMissingPrefabPaths.Add(goPath);
                    string msg = $"Prefab instance '{goPath}' references a missing source prefab asset.";
                    if (brokenDedup.Add($"br|missing_prefab|{goPath}"))
                    {
                        brokenRefs.Add(new JsonObject
                        {
                            ["kind"] = "missing_prefab_asset",
                            ["guid"] = "",
                            ["ownerPath"] = goPath,
                            ["component"] = "PrefabInstance",
                            ["field"] = "m_SourcePrefab",
                            ["message"] = msg,
                        });
                    }
                }
                else
                {
                    var source = PrefabUtility.GetCorrespondingObjectFromSource(go);
                    if (source != null)
                        RecordLiveAssetDependency(source, sceneGuid, resolvePathToGuid, directDeps);
                }
            }

            foreach (var c in go.m_Components)
            {
                if (c == null)
                {
                    liveMissingScriptPaths.Add(goPath);
                    string msg = $"GameObject '{goPath}' contains a null/missing component entry.";
                    if (brokenDedup.Add($"ms|{goPath}|{msg}"))
                    {
                        missingScripts.Add(new JsonObject
                        {
                            ["gameObjectPath"] = goPath,
                            ["message"] = msg,
                        });
                    }
                    continue;
                }
                if (c.m_Destroyed) continue;

                // Record direct asset references from common Unity components & MonoBehaviours.
                if (c is MeshFilter mf && mf.sharedMesh != null)
                    RecordLiveAssetDependency(mf.sharedMesh, sceneGuid, resolvePathToGuid, directDeps);
                else if (c is SkinnedMeshRenderer smr)
                {
                    if (smr.sharedMesh != null) RecordLiveAssetDependency(smr.sharedMesh, sceneGuid, resolvePathToGuid, directDeps);
                    foreach (var mat in smr.sharedMaterials)
                        if (mat != null) RecordLiveAssetDependency(mat, sceneGuid, resolvePathToGuid, directDeps);
                }
                else if (c is Renderer rend)
                {
                    if (rend is SpriteRenderer sr && sr.sprite != null)
                        RecordLiveAssetDependency(sr.sprite, sceneGuid, resolvePathToGuid, directDeps);
                    foreach (var mat in rend.sharedMaterials)
                        if (mat != null) RecordLiveAssetDependency(mat, sceneGuid, resolvePathToGuid, directDeps);
                }
                else if (c is Light l)
                {
                    if (l.cookie != null) RecordLiveAssetDependency(l.cookie, sceneGuid, resolvePathToGuid, directDeps);
                    if (l.flare != null) RecordLiveAssetDependency(l.flare, sceneGuid, resolvePathToGuid, directDeps);
                }
                else if (c is Camera cam)
                {
                    if (cam.targetTexture != null) RecordLiveAssetDependency(cam.targetTexture, sceneGuid, resolvePathToGuid, directDeps);
                }
                else if (c is AudioSource src && src.clip != null)
                    RecordLiveAssetDependency(src.clip, sceneGuid, resolvePathToGuid, directDeps);
                else if (c is Animator anim && anim.runtimeAnimatorController != null)
                    RecordLiveAssetDependency(anim.runtimeAnimatorController, sceneGuid, resolvePathToGuid, directDeps);
                else if (c is Collider col3)
                {
                    if (col3.sharedMaterial != null) RecordLiveAssetDependency(col3.sharedMaterial, sceneGuid, resolvePathToGuid, directDeps);
                    if (col3 is MeshCollider mc && mc.sharedMesh != null) RecordLiveAssetDependency(mc.sharedMesh, sceneGuid, resolvePathToGuid, directDeps);
                    if (col3 is TerrainCollider tc && tc.terrainData != null) RecordLiveAssetDependency(tc.terrainData, sceneGuid, resolvePathToGuid, directDeps);
                }
                else if (c is Collider2D col2 && col2.sharedMaterial != null)
                    RecordLiveAssetDependency(col2.sharedMaterial, sceneGuid, resolvePathToGuid, directDeps);
                else if (c is Terrain terr)
                {
                    if (terr.terrainData != null) RecordLiveAssetDependency(terr.terrainData, sceneGuid, resolvePathToGuid, directDeps);
                    if (terr.materialTemplate != null) RecordLiveAssetDependency(terr.materialTemplate, sceneGuid, resolvePathToGuid, directDeps);
                }
                else if (c is MonoBehaviour mb)
                {
                    var script = MonoScript.FromMonoBehaviour(mb);
                    if (script != null) RecordLiveAssetDependency(script, sceneGuid, resolvePathToGuid, directDeps);
                    try
                    {
                        using var so = new SerializedObject(mb);
                        so.Update();
                        var it = so.GetIterator();
                        bool enter = true;
                        while (it.NextVisible(enter))
                        {
                            enter = false;
                            if (it.propertyType == SerializedPropertyType.ObjectReference && it.objectReferenceValue != null)
                                RecordLiveAssetDependency(it.objectReferenceValue, sceneGuid, resolvePathToGuid, directDeps);
                        }
                    }
                    catch { }
                }
            }

            var tr = go.transform;
            if (tr != null)
            {
                for (int i = 0; i < tr.childCount; i++)
                {
                    var child = tr.GetChild(i)?.gameObject;
                    if (child != null && !child.m_Destroyed)
                        CollectLiveSceneDependenciesAndIssues(
                            child,
                            sceneGuid,
                            resolvePathToGuid,
                            directDeps,
                            missingScripts,
                            brokenRefs,
                            brokenDedup,
                            liveMissingScriptPaths,
                            liveMissingPrefabPaths);
                }
            }
        }

        static void RecordLiveAssetDependency(
            Object asset,
            string sceneGuid,
            Func<string, string> resolvePathToGuid,
            Dictionary<string, (string Guid, string Path, bool Exists)> directDeps)
        {
            if (asset == null || asset.m_Destroyed) return;
            string path = TryGetAssetPathForObject(asset);
            if (string.IsNullOrEmpty(path)) return;
            if (path.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Library/", StringComparison.OrdinalIgnoreCase))
                return;

            string guid = resolvePathToGuid(path);
            if (IsBuiltinUnityGuid(guid)) return;
            if (!string.IsNullOrEmpty(sceneGuid) && string.Equals(guid, sceneGuid, StringComparison.OrdinalIgnoreCase))
                return;

            string key = !string.IsNullOrEmpty(guid) ? guid : "path:" + path;
            if (!directDeps.ContainsKey(key))
                directDeps[key] = (guid ?? "", path, true);
        }

        // ── asset_references_find ─────────────────────────────────────────────────────────────

        static JsonNode HandleAssetReferencesFind(JsonElement args)
        {
            string targetPath = GetString(args, "path")?.Replace('\\', '/');
            string targetGuid = GetString(args, "guid")?.Trim();

            if (!string.IsNullOrEmpty(targetGuid) && !IsHex32(targetGuid))
                throw new McpError("invalid_argument", $"guid must be a 32-character hex string, got '{targetGuid}'.");

            if (!string.IsNullOrEmpty(targetPath))
            {
                targetPath = ValidateProjectAssetPath(targetPath, "path");
                string resolvedFromPath = ResolveAssetGuidOrDiskMeta(targetPath);
                if (!string.IsNullOrEmpty(targetGuid)
                    && !string.IsNullOrEmpty(resolvedFromPath)
                    && !string.Equals(targetGuid, resolvedFromPath, StringComparison.OrdinalIgnoreCase))
                {
                    throw new McpError("invalid_argument", $"Conflicting 'path' ('{targetPath}', GUID '{resolvedFromPath}') and 'guid' ('{targetGuid}').");
                }
                if (string.IsNullOrEmpty(targetGuid))
                    targetGuid = resolvedFromPath;
            }
            else if (!string.IsNullOrEmpty(targetGuid))
            {
                if (Native.IsReady)
                    targetPath = AssetDatabase.GUIDToAssetPath(targetGuid);
                if (string.IsNullOrEmpty(targetPath))
                {
                    var diskMap = BuildDiskGuidMap(maxScanAssets: 50000);
                    diskMap.TryGetValue(targetGuid, out targetPath);
                }
            }
            else
            {
                throw new McpError("invalid_argument", "Provide 'path' or 'guid' to asset_references_find.");
            }

            if (string.IsNullOrEmpty(targetGuid))
                throw new McpError("not_found", $"Could not resolve a GUID for asset '{targetPath}'.");

            string folder = GetString(args, "folder", "Assets")?.Replace('\\', '/').TrimEnd('/') ?? "Assets";
            if (!folder.Equals("Assets", StringComparison.Ordinal) && !folder.StartsWith("Assets/", StringComparison.Ordinal))
                throw new McpError("invalid_argument", $"'folder' must be 'Assets' or a subfolder under 'Assets/', got '{folder}'.");
            if (folder.Contains("..", StringComparison.Ordinal))
                throw new McpError("invalid_argument", $"'folder' must not contain '..': '{folder}'.");

            bool includeMeta = GetBool(args, "includeMeta") ?? true;
            int maxResults = GetInt(args, "maxResults") ?? 500;
            int maxScanFiles = GetInt(args, "maxScanFiles") ?? 50000;
            if (maxResults < 1 || maxResults > 5000)
                throw new McpError("invalid_argument", $"maxResults must be in [1, 5000], got {maxResults}.");
            if (maxScanFiles < 1 || maxScanFiles > 100000)
                throw new McpError("invalid_argument", $"maxScanFiles must be in [1, 100000], got {maxScanFiles}.");

            HashSet<string> allowedExts = s_DefaultReferenceScanExtensions;
            if (TryProp(args, "extensions", out var extEl) && extEl.ValueKind != JsonValueKind.Null)
            {
                if (extEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "'extensions' must be an array of file extensions (e.g. [\".unity\", \".prefab\"]).");
                allowedExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in extEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                        throw new McpError("invalid_argument", "Each element of 'extensions' must be a non-empty string.");
                    string e = item.GetString().Trim();
                    if (!e.StartsWith(".", StringComparison.Ordinal)) e = "." + e;
                    allowedExts.Add(e);
                }
            }

            var refsArr = new JsonArray();
            int scannedFiles = 0;
            bool truncated = false;

            if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath))
            {
                string searchRoot = ResolveProjectFullPath(folder);
                if (Directory.Exists(searchRoot))
                {
                    foreach (var file in EnumerateProjectFilesSafe(searchRoot))
                    {
                        if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                        if (scannedFiles >= maxScanFiles) { truncated = true; break; }

                        string ext = Path.GetExtension(file) ?? "";
                        bool checkContent = allowedExts.Count == 0 || allowedExts.Contains(ext);
                        bool checkMeta = includeMeta && File.Exists(file + ".meta");
                        if (!checkContent && !checkMeta) continue;

                        scannedFiles++;
                        string rel = MakeProjectRelativePath(file);
                        if (!string.IsNullOrEmpty(targetPath) && string.Equals(rel, targetPath, StringComparison.OrdinalIgnoreCase))
                            continue;

                        int directMatches = checkContent ? CountGuidReferencesInFile(file, targetGuid) : 0;
                        int metaMatches = (directMatches == 0 && checkMeta) ? CountGuidReferencesInFile(file + ".meta", targetGuid) : 0;
                        int totalMatches = directMatches + metaMatches;
                        if (totalMatches == 0) continue;

                        if (refsArr.Count >= maxResults) { truncated = true; break; }
                        string refGuid = ResolveAssetGuidOrDiskMeta(rel) ?? "";
                        string refType = Native.IsReady ? (AssetDatabase.GetMainAssetTypeAtPath(rel)?.Name ?? GuessAssetTypeFromExtension(rel)) : GuessAssetTypeFromExtension(rel);

                        refsArr.Add(new JsonObject
                        {
                            ["path"] = rel,
                            ["guid"] = refGuid,
                            ["extension"] = ext.ToLowerInvariant(),
                            ["type"] = refType,
                            ["matchCount"] = totalMatches,
                            ["viaMeta"] = directMatches == 0 && metaMatches > 0,
                        });
                    }
                }
            }

            return new JsonObject
            {
                ["targetPath"] = string.IsNullOrEmpty(targetPath) ? null : targetPath,
                ["targetGuid"] = targetGuid,
                ["folder"] = folder,
                ["count"] = refsArr.Count,
                ["scannedFiles"] = scannedFiles,
                ["truncated"] = truncated,
                ["references"] = refsArr,
            };
        }

        static bool IsHex32(string s)
        {
            if (s == null || s.Length != 32) return false;
            for (int i = 0; i < 32; i++)
            {
                char c = s[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!ok) return false;
            }
            return true;
        }

        static bool IsYamlHeaderOrBomFile(string fullPath)
        {
            try
            {
                using var fs = File.OpenRead(fullPath);
                Span<byte> head = stackalloc byte[8];
                int n = fs.Read(head);
                int offset = (n >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) ? 3 : 0;
                return n - offset >= 5 && head.Slice(offset, 5).SequenceEqual("%YAML"u8);
            }
            catch
            {
                return false;
            }
        }

        static int CountGuidReferencesInFile(string filePath, string targetGuid)
        {
            try
            {
                if (!IsHex32(targetGuid)) return 0;
                string ext = Path.GetExtension(filePath) ?? "";
                bool isMetaOrJson = ext.Equals(".meta", StringComparison.OrdinalIgnoreCase)
                    || ext.Equals(".inputactions", StringComparison.OrdinalIgnoreCase);
                if (!isMetaOrJson && !IsYamlHeaderOrBomFile(filePath))
                    return 0;

                string text = File.ReadAllText(filePath);
                if (text.IndexOf(targetGuid, StringComparison.OrdinalIgnoreCase) < 0)
                    return 0;

                int count = 0;
                foreach (Match m in s_YamlGuidRefRegex.Matches(text))
                {
                    // Skip the asset's own top-level "guid: <self>" header line inside a .meta file.
                    if (isMetaOrJson && (m.Index == 0 || (m.Index > 0 && text[m.Index - 1] == '\n')))
                        continue;
                    if (string.Equals(m.Groups[1].Value, targetGuid, StringComparison.OrdinalIgnoreCase))
                        count++;
                }
                return count;
            }
            catch
            {
                return 0;
            }
        }

        // ── mesh_info ─────────────────────────────────────────────────────────────────────────

        static JsonNode HandleMeshInfo(JsonElement args)
        {
            string path = GetString(args, "path")?.Replace('\\', '/');
            string guid = GetString(args, "guid");
            string id = GetString(args, "id");
            string meshName = GetString(args, "meshName");
            bool includeSubMeshes = GetBool(args, "includeSubMeshes") ?? true;
            bool includeBlendShapes = GetBool(args, "includeBlendShapes") ?? true;

            if (string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(guid))
            {
                path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path))
                    throw new McpError("not_found", $"No asset found for GUID '{guid}'.");
            }

            var meshes = new List<Mesh>();
            string resolvedPath = path;
            string resolvedGuid = guid;

            if (!string.IsNullOrEmpty(id))
            {
                var obj = RequireObject(id, "id");
                Mesh found = null;
                if (obj is Mesh m) found = m;
                else if (obj is MeshFilter mf) found = mf.sharedMesh;
                else if (obj is SkinnedMeshRenderer smr) found = smr.sharedMesh;
                else if (obj is MeshCollider mc) found = mc.sharedMesh;
                else if (obj is GameObject go)
                {
                    found = go.GetComponent<MeshFilter>()?.sharedMesh
                        ?? go.GetComponent<SkinnedMeshRenderer>()?.sharedMesh
                        ?? go.GetComponent<MeshCollider>()?.sharedMesh;
                }
                else
                {
                    throw new McpError("type_mismatch", $"Handle '{id}' is a {obj.GetType().Name}, expected Mesh, MeshFilter, SkinnedMeshRenderer, MeshCollider, or GameObject.");
                }

                if (found == null)
                    throw new McpError("not_found", $"Target '{id}' does not have an assigned Mesh.");
                meshes.Add(found);
                resolvedPath = TryGetAssetPathForObject(found);
                if (!string.IsNullOrEmpty(resolvedPath))
                    resolvedGuid = ResolveAssetGuidOrDiskMeta(resolvedPath);
            }
            else if (!string.IsNullOrEmpty(path))
            {
                path = ValidateProjectAssetPath(path, "path");
                resolvedPath = path;
                resolvedGuid ??= ResolveAssetGuidOrDiskMeta(path);

                var allAssets = AssetDatabase.LoadAllAssetsAtPath(path);
                if (allAssets != null)
                {
                    foreach (var a in allAssets)
                    {
                        if (a is Mesh m && !m.m_Destroyed)
                            meshes.Add(m);
                    }
                }
                if (meshes.Count == 0)
                {
                    var main = AssetDatabase.LoadMainAssetAtPath(path);
                    if (main is Mesh mainMesh) meshes.Add(mainMesh);
                    else if (main is GameObject modelRoot)
                    {
                        foreach (var mf in modelRoot.GetComponentsInChildren<MeshFilter>(true))
                            if (mf.sharedMesh != null && !meshes.Contains(mf.sharedMesh)) meshes.Add(mf.sharedMesh);
                        foreach (var smr in modelRoot.GetComponentsInChildren<SkinnedMeshRenderer>(true))
                            if (smr.sharedMesh != null && !meshes.Contains(smr.sharedMesh)) meshes.Add(smr.sharedMesh);
                    }
                }
                if (meshes.Count == 0)
                {
                    bool exists = AssetDatabase.AssetPathExists(path) || (!string.IsNullOrEmpty(ProjectInfo.ProjectPath) && File.Exists(ResolveProjectFullPath(path)));
                    if (!exists)
                        throw new McpError("not_found", $"Asset '{path}' was not found.");
                    throw new McpError("type_mismatch", $"Asset '{path}' does not contain any Mesh objects.");
                }
            }
            else
            {
                throw new McpError("invalid_argument", "Provide 'path', 'guid', or 'id' to mesh_info.");
            }

            if (!string.IsNullOrEmpty(meshName))
            {
                var filtered = meshes.FindAll(m => string.Equals(m.name, meshName, StringComparison.OrdinalIgnoreCase));
                if (filtered.Count == 0)
                    throw new McpError("not_found", $"No mesh named '{meshName}' found in '{resolvedPath ?? id}'.");
                meshes = filtered;
            }

            var meshesArr = new JsonArray();
            JsonObject primary = null;
            for (int i = 0; i < meshes.Count; i++)
            {
                var detail = SerializeMeshDetails(meshes[i], includeSubMeshes, includeBlendShapes);
                if (i == 0) primary = detail;
                meshesArr.Add(detail);
            }

            var result = primary.DeepClone().AsObject();
            result["path"] = string.IsNullOrEmpty(resolvedPath) ? null : resolvedPath;
            result["guid"] = string.IsNullOrEmpty(resolvedGuid) ? null : resolvedGuid;
            result["meshCount"] = meshes.Count;
            result["meshes"] = meshesArr;
            return result;
        }

        static JsonObject SerializeMeshDetails(Mesh mesh, bool includeSubMeshes, bool includeBlendShapes)
        {
            mesh.EnsureModelLoaded();
            int subCount = mesh.subMeshCount;
            int totalIndices = 0;
            int totalTriangles = 0;
            var subMeshesArr = new JsonArray();
            for (int i = 0; i < subCount; i++)
            {
                var desc = mesh.GetSubMesh(i);
                int triCount = desc.topology == MeshTopology.Triangles ? desc.indexCount / 3 : 0;
                totalIndices += desc.indexCount;
                totalTriangles += triCount;
                if (includeSubMeshes)
                {
                    subMeshesArr.Add(new JsonObject
                    {
                        ["index"] = i,
                        ["topology"] = desc.topology.ToString(),
                        ["indexStart"] = desc.indexStart,
                        ["indexCount"] = desc.indexCount,
                        ["triangleCount"] = triCount,
                        ["baseVertex"] = desc.baseVertex,
                        ["firstVertex"] = desc.firstVertex,
                        ["vertexCount"] = desc.vertexCount,
                        ["bounds"] = ToJson(desc.bounds),
                    });
                }
            }

            var channels = new JsonObject
            {
                ["positions"] = mesh.HasVertexAttribute(VertexAttribute.Position),
                ["normals"] = mesh.HasVertexAttribute(VertexAttribute.Normal),
                ["tangents"] = mesh.HasVertexAttribute(VertexAttribute.Tangent),
                ["colors"] = mesh.HasVertexAttribute(VertexAttribute.Color),
                ["uv0"] = mesh.HasVertexAttribute(VertexAttribute.TexCoord0),
                ["uv1"] = mesh.HasVertexAttribute(VertexAttribute.TexCoord1),
                ["uv2"] = mesh.HasVertexAttribute(VertexAttribute.TexCoord2),
                ["uv3"] = mesh.HasVertexAttribute(VertexAttribute.TexCoord3),
                ["uv4"] = mesh.HasVertexAttribute(VertexAttribute.TexCoord4),
                ["uv5"] = mesh.HasVertexAttribute(VertexAttribute.TexCoord5),
                ["uv6"] = mesh.HasVertexAttribute(VertexAttribute.TexCoord6),
                ["uv7"] = mesh.HasVertexAttribute(VertexAttribute.TexCoord7),
                ["boneWeights"] = mesh.HasVertexAttribute(VertexAttribute.BlendWeight)
                    || (mesh.m_BoneWeights != null && mesh.m_BoneWeights.Length > 0),
                ["bindposesCount"] = mesh.bindposes?.Length ?? 0,
            };

            var blendShapesArr = new JsonArray();
            int bsCount = mesh.blendShapeCount;
            if (includeBlendShapes)
            {
                for (int i = 0; i < bsCount; i++)
                {
                    int frames = mesh.GetBlendShapeFrameCount(i);
                    var weightsArr = new JsonArray();
                    for (int f = 0; f < frames; f++)
                        weightsArr.Add(SafeFiniteFloat(mesh.GetBlendShapeFrameWeight(i, f)));
                    blendShapesArr.Add(new JsonObject
                    {
                        ["index"] = i,
                        ["name"] = mesh.GetBlendShapeName(i) ?? "",
                        ["frameCount"] = frames,
                        ["frameWeights"] = weightsArr,
                    });
                }
            }

            var b = mesh.bounds;
            var obj = new JsonObject
            {
                ["id"] = MakeHandle(mesh),
                ["name"] = mesh.name ?? "",
                ["vertexCount"] = mesh.vertexCount,
                ["triangleCount"] = totalTriangles,
                ["indexCount"] = totalIndices,
                ["indexFormat"] = mesh.indexFormat.ToString(),
                ["subMeshCount"] = subCount,
                ["isReadable"] = mesh.isReadable,
                ["bounds"] = new JsonObject
                {
                    ["center"] = ToJson(b.center),
                    ["size"] = ToJson(b.size),
                    ["min"] = ToJson(b.min),
                    ["max"] = ToJson(b.max),
                },
                ["channels"] = channels,
                ["blendShapeCount"] = bsCount,
            };
            if (includeSubMeshes) obj["subMeshes"] = subMeshesArr;
            if (includeBlendShapes) obj["blendShapes"] = blendShapesArr;
            return obj;
        }

        // ── texture_info ──────────────────────────────────────────────────────────────────────

        static JsonNode HandleTextureInfo(JsonElement args)
        {
            string path = GetString(args, "path")?.Replace('\\', '/');
            string guid = GetString(args, "guid");
            string id = GetString(args, "id");
            bool includePlatformOverrides = GetBool(args, "includePlatformOverrides") ?? true;

            if (string.IsNullOrEmpty(path) && !string.IsNullOrEmpty(guid))
            {
                path = AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path))
                    throw new McpError("not_found", $"No asset found for GUID '{guid}'.");
            }

            Texture tex = null;
            string resolvedPath = path;
            string resolvedGuid = guid;

            if (!string.IsNullOrEmpty(id))
            {
                var obj = RequireObject(id, "id");
                if (obj is Texture t) tex = t;
                else if (obj is Sprite sp) tex = sp.texture;
                else throw new McpError("type_mismatch", $"Handle '{id}' is a {obj.GetType().Name}, expected Texture or Sprite.");

                if (tex == null)
                    throw new McpError("not_found", $"Target '{id}' does not reference a valid Texture.");
                resolvedPath = TryGetAssetPathForObject(tex);
                if (!string.IsNullOrEmpty(resolvedPath))
                    resolvedGuid = ResolveAssetGuidOrDiskMeta(resolvedPath);
            }
            else if (!string.IsNullOrEmpty(path))
            {
                path = ValidateProjectAssetPath(path, "path");
                resolvedPath = path;
                resolvedGuid ??= ResolveAssetGuidOrDiskMeta(path);

                tex = AssetDatabase.LoadAssetAtPath<Texture>(path);
                if (tex == null)
                {
                    var main = AssetDatabase.LoadMainAssetAtPath(path);
                    if (main is Texture mt) tex = mt;
                    else if (main is Sprite sp) tex = sp.texture;
                }
                if (tex == null)
                {
                    bool exists = AssetDatabase.AssetPathExists(path) || (!string.IsNullOrEmpty(ProjectInfo.ProjectPath) && File.Exists(ResolveProjectFullPath(path)));
                    if (!exists)
                        throw new McpError("not_found", $"Texture asset '{path}' was not found.");
                    throw new McpError("type_mismatch", $"Asset '{path}' is not a Texture asset.");
                }
            }
            else
            {
                throw new McpError("invalid_argument", "Provide 'path', 'guid', or 'id' to texture_info.");
            }

            TextureImporter importer = !string.IsNullOrEmpty(resolvedPath)
                ? AssetImporter.GetAtPath(resolvedPath) as TextureImporter
                : null;

            string formatStr = tex is Texture2D t2d ? t2d.format.ToString()
                : tex is Cubemap cm ? cm.format.ToString()
                : tex is RenderTexture rt ? rt.format.ToString()
                : tex.graphicsFormat.ToString();

            bool isSrgb = importer != null
                ? importer.sRGBTexture
                : UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsSRGBFormat(tex.graphicsFormat);

            var result = new JsonObject
            {
                ["id"] = MakeHandle(tex),
                ["path"] = string.IsNullOrEmpty(resolvedPath) ? null : resolvedPath,
                ["guid"] = string.IsNullOrEmpty(resolvedGuid) ? null : resolvedGuid,
                ["name"] = tex.name ?? "",
                ["type"] = tex.GetType().Name,
                ["dimension"] = tex.dimension.ToString(),
                ["width"] = tex.width,
                ["height"] = tex.height,
                ["format"] = formatStr,
                ["graphicsFormat"] = tex.graphicsFormat.ToString(),
                ["mipmapCount"] = tex.mipmapCount,
                ["isReadable"] = tex.isReadable,
                ["sRGB"] = isSrgb,
                ["filterMode"] = tex.filterMode.ToString(),
                ["wrapMode"] = tex.wrapMode.ToString(),
                ["wrapModeU"] = tex.wrapModeU.ToString(),
                ["wrapModeV"] = tex.wrapModeV.ToString(),
                ["wrapModeW"] = tex.wrapModeW.ToString(),
                ["anisoLevel"] = tex.anisoLevel,
                ["mipMapBias"] = SafeFiniteFloat(tex.mipMapBias),
            };

            if (importer != null)
            {
                var impObj = new JsonObject
                {
                    ["textureType"] = importer.textureType.ToString(),
                    ["textureShape"] = importer.textureShape.ToString(),
                    ["sRGBTexture"] = importer.sRGBTexture,
                    ["mipmapEnabled"] = importer.mipmapEnabled,
                    ["isReadable"] = importer.isReadable,
                    ["alphaSource"] = importer.alphaSource.ToString(),
                    ["alphaIsTransparency"] = importer.alphaIsTransparency,
                    ["npotScale"] = importer.npotScale.ToString(),
                    ["maxTextureSize"] = importer.maxTextureSize,
                    ["textureCompression"] = importer.textureCompression.ToString(),
                    ["compressionQuality"] = importer.compressionQuality,
                    ["crunchedCompression"] = importer.crunchedCompression,
                    ["filterMode"] = importer.filterMode.ToString(),
                    ["wrapMode"] = importer.wrapMode.ToString(),
                    ["spriteImportMode"] = importer.spriteImportMode.ToString(),
                    ["spritePixelsPerUnit"] = SafeFiniteFloat(importer.spritePixelsPerUnit),
                    ["spritePivot"] = ToJson(importer.spritePivot),
                    ["spriteBorder"] = ToJson(importer.spriteBorder),
                };

                if (includePlatformOverrides)
                {
                    var platformsArr = new JsonArray();
                    foreach (var pName in s_DefaultTexturePlatformNames)
                    {
                        var ps = importer.GetPlatformTextureSettings(pName);
                        if (ps == null) continue;
                        platformsArr.Add(new JsonObject
                        {
                            ["name"] = ps.name ?? pName,
                            ["overridden"] = ps.overridden,
                            ["maxTextureSize"] = ps.maxTextureSize,
                            ["format"] = ps.format.ToString(),
                            ["textureCompression"] = ps.textureCompression.ToString(),
                            ["compressionQuality"] = ps.compressionQuality,
                            ["crunchedCompression"] = ps.crunchedCompression,
                        });
                    }
                    impObj["platformOverrides"] = platformsArr;
                }

                result["importer"] = impObj;
            }
            else
            {
                result["importer"] = null;
            }

            return result;
        }
    }
}
