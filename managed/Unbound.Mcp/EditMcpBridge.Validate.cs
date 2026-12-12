using System;
using System.Collections.Generic;
using System.IO;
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
        // ── Section 20: Scene Validation & Asset Dependency Diagnostics ───────────────────────

        static readonly Regex s_YamlGuidRefRegex = new Regex(
            @"guid:\s*([0-9a-fA-F]{32})\b",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);

        sealed class ValidationCollector
        {
            internal readonly JsonArray Issues = new JsonArray();
            internal int ErrorCount;
            internal int WarningCount;
            internal int TotalIssues;
            internal bool Truncated;
            readonly int m_MaxIssues;
            readonly HashSet<string> m_Dedup = new HashSet<string>(StringComparer.Ordinal);

            internal ValidationCollector(int maxIssues)
            {
                m_MaxIssues = Math.Clamp(maxIssues, 1, 5000);
            }

            internal void Add(string severity, string code, string gameObjectPath, string component, string field, string message)
            {
                string key = $"{severity}|{code}|{gameObjectPath}|{component}|{field}|{message}";
                if (!m_Dedup.Add(key)) return;

                TotalIssues++;
                if (string.Equals(severity, "error", StringComparison.Ordinal)) ErrorCount++;
                else WarningCount++;

                if (Issues.Count >= m_MaxIssues)
                {
                    Truncated = true;
                    return;
                }

                Issues.Add(new JsonObject
                {
                    ["severity"] = severity,
                    ["code"] = code,
                    ["gameObjectPath"] = gameObjectPath ?? "",
                    ["component"] = component ?? "",
                    ["field"] = field ?? "",
                    ["message"] = message ?? "",
                });
            }
        }

        static bool IsBuiltinUnityGuid(string guid)
        {
            if (string.IsNullOrEmpty(guid) || guid.Length != 32) return false;
            // Built-in Unity resources and ProjectSettings singletons use 16 leading zeros.
            return guid.StartsWith("0000000000000000", StringComparison.Ordinal);
        }

        static JsonNode HandleSceneValidate(JsonElement args)
        {
            string sceneArg = GetString(args, "scene");
            string assetPathArg = GetString(args, "assetPath");
            if (!string.IsNullOrEmpty(sceneArg) && !string.IsNullOrEmpty(assetPathArg))
                throw new McpError("invalid_argument", "Specify either 'scene' or 'assetPath', not both.");

            int maxIssues = GetInt(args, "maxIssues") ?? 500;
            if (maxIssues < 1 || maxIssues > 5000)
                throw new McpError("invalid_argument", $"maxIssues must be in [1, 5000], got {maxIssues}.");

            var collector = new ValidationCollector(maxIssues);
            var checkedTargets = new JsonArray();
            Dictionary<string, string> diskGuidMap = null;

            string ResolveGuid(string guid)
            {
                if (string.IsNullOrEmpty(guid)) return "";
                if (Native.IsReady)
                {
                    string p = AssetDatabase.GUIDToAssetPath(guid);
                    if (!string.IsNullOrEmpty(p)) return p;
                }
                diskGuidMap ??= BuildDiskGuidMap(maxScanAssets: 25000);
                return diskGuidMap.TryGetValue(guid, out var diskPath) ? diskPath : "";
            }

            bool GuidAssetExists(string guid)
            {
                if (IsBuiltinUnityGuid(guid)) return true;
                string p = ResolveGuid(guid);
                if (string.IsNullOrEmpty(p)) return false;
                if (Native.IsReady && AssetDatabase.AssetPathExists(p)) return true;
                if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                {
                    string full = Path.Combine(ProjectInfo.ProjectPath, p.Replace('/', Path.DirectorySeparatorChar));
                    return File.Exists(full) || Directory.Exists(full);
                }
                return false;
            }

            if (!string.IsNullOrEmpty(assetPathArg))
            {
                string assetPath = ValidateProjectAssetPath(assetPathArg, "assetPath");
                bool isScene = assetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase);
                bool isPrefab = assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase);
                if (!isScene && !isPrefab)
                    throw new McpError("invalid_argument", $"assetPath '{assetPath}' must end with '.unity' or '.prefab'.");

                string fullPath = ResolveProjectFullPath(assetPath);
                if (!File.Exists(fullPath))
                    throw new McpError("not_found", $"Asset '{assetPath}' was not found.");

                checkedTargets.Add(assetPath);
                ScanYamlFileForDiagnostics(fullPath, assetPath, isStandaloneAsset: true, liveMissingScriptPaths: null, liveMissingPrefabPaths: null, GuidAssetExists, ResolveGuid, collector);

                bool checkBuild = GetBool(args, "checkBuildSettings") ?? false;
                if (checkBuild && isScene)
                    CheckSceneInBuildSettings(assetPath, collector);

                return BuildValidationResult(collector, checkedTargets);
            }

            // Open scene validation
            var scenesToCheck = new List<SceneData>();
            if (!string.IsNullOrEmpty(sceneArg))
            {
                scenesToCheck.Add(ResolveScene(sceneArg, requireLoaded: true));
            }
            else
            {
                foreach (var s in SceneRegistry.Loaded)
                {
                    if (s == null || SceneRegistry.IsDontDestroyOnLoad(s) || !s.IsLoaded) continue;
                    scenesToCheck.Add(s);
                }
            }

            var activeAudioListeners = new List<string>();
            var activeEventSystems = new List<string>();

            foreach (var scene in scenesToCheck)
            {
                string sceneLabel = !string.IsNullOrEmpty(scene.Path) ? scene.Path : (scene.Name ?? "<Untitled>");
                checkedTargets.Add(sceneLabel);
                var liveMissingScriptPaths = new HashSet<string>(StringComparer.Ordinal);
                var liveMissingPrefabPaths = new HashSet<string>(StringComparer.Ordinal);

                foreach (var rootGo in scene.Roots)
                {
                    if (rootGo == null || rootGo.m_Destroyed) continue;
                    ValidateLiveGameObjectTree(rootGo, liveMissingScriptPaths, liveMissingPrefabPaths, activeAudioListeners, activeEventSystems, collector);
                }

                // For clean saved scenes on disk, also scan the scene YAML to catch broken external GUID references
                // (missing meshes, materials, shaders, textures, sprites, audio clips, prefabs, scripts) that deserialized as null.
                if (!scene.IsDirty && !string.IsNullOrEmpty(scene.Path) && !string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                {
                    string fullPath = ResolveProjectFullPath(scene.Path);
                    if (File.Exists(fullPath))
                        ScanYamlFileForDiagnostics(fullPath, scene.Path, isStandaloneAsset: false, liveMissingScriptPaths, liveMissingPrefabPaths, GuidAssetExists, ResolveGuid, collector);
                }
            }

            if (activeAudioListeners.Count > 1)
            {
                for (int i = 1; i < activeAudioListeners.Count; i++)
                {
                    collector.Add(
                        "warning",
                        "duplicate_audio_listener",
                        activeAudioListeners[i],
                        "AudioListener",
                        "m_Enabled",
                        $"Multiple active AudioListener components found ({activeAudioListeners.Count} total; first at '{activeAudioListeners[0]}').");
                }
            }

            if (activeEventSystems.Count > 1)
            {
                for (int i = 1; i < activeEventSystems.Count; i++)
                {
                    collector.Add(
                        "warning",
                        "duplicate_event_system",
                        activeEventSystems[i],
                        "EventSystem",
                        "m_Enabled",
                        $"Multiple active EventSystem components found ({activeEventSystems.Count} total; first at '{activeEventSystems[0]}').");
                }
            }

            bool checkBuildSettings = GetBool(args, "checkBuildSettings") ?? true;
            if (checkBuildSettings)
            {
                var targetScene = !string.IsNullOrEmpty(sceneArg) && scenesToCheck.Count > 0
                    ? scenesToCheck[0]
                    : SceneRegistry.Active;
                if (targetScene != null && !SceneRegistry.IsDontDestroyOnLoad(targetScene))
                    CheckSceneInBuildSettings(targetScene.Path, collector);
            }

            return BuildValidationResult(collector, checkedTargets);
        }

        static JsonObject BuildValidationResult(ValidationCollector collector, JsonArray checkedTargets)
        {
            return new JsonObject
            {
                ["ok"] = collector.ErrorCount == 0 && collector.WarningCount == 0,
                ["errorCount"] = collector.ErrorCount,
                ["warningCount"] = collector.WarningCount,
                ["totalIssues"] = collector.TotalIssues,
                ["truncated"] = collector.Truncated,
                ["checked"] = checkedTargets,
                ["issues"] = collector.Issues,
            };
        }

        static void CheckSceneInBuildSettings(string scenePath, ValidationCollector collector)
        {
            if (string.IsNullOrEmpty(scenePath))
            {
                collector.Add(
                    "warning",
                    "scene_unsaved",
                    "",
                    "EditorBuildSettings",
                    "m_Scenes",
                    "Active scene has not been saved to a project path and is not in EditorBuildSettings.");
                return;
            }

            var buildScenes = EditorBuildSettings.scenes;
            bool found = false;
            bool enabled = false;
            for (int i = 0; i < buildScenes.Length; i++)
            {
                if (string.Equals(buildScenes[i].path, scenePath, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    if (buildScenes[i].enabled) { enabled = true; break; }
                }
            }

            if (!found)
            {
                collector.Add(
                    "warning",
                    "scene_not_in_build_settings",
                    scenePath,
                    "EditorBuildSettings",
                    "m_Scenes",
                    $"Active scene '{scenePath}' is missing from ProjectSettings/EditorBuildSettings.asset.");
            }
            else if (!enabled)
            {
                collector.Add(
                    "warning",
                    "scene_disabled_in_build_settings",
                    scenePath,
                    "EditorBuildSettings",
                    "m_Scenes",
                    $"Active scene '{scenePath}' is listed in EditorBuildSettings.asset but disabled.");
            }
        }

        static void ValidateLiveGameObjectTree(
            GameObject go,
            HashSet<string> liveMissingScriptPaths,
            HashSet<string> liveMissingPrefabPaths,
            List<string> activeAudioListeners,
            List<string> activeEventSystems,
            ValidationCollector collector)
        {
            string goPath = HierarchyPath(go.transform);

            if (go.m_MissingScriptCount > 0)
            {
                liveMissingScriptPaths.Add(goPath);
                collector.Add(
                    "error",
                    "missing_script",
                    goPath,
                    "MonoBehaviour",
                    "m_Script",
                    go.m_MissingScriptCount == 1
                        ? $"GameObject '{goPath}' has a missing script component."
                        : $"GameObject '{goPath}' has {go.m_MissingScriptCount} missing script components.");
            }

            if (PrefabUtility.IsPrefabAssetMissing(go) && PrefabUtility.IsAnyPrefabInstanceRoot(go))
            {
                liveMissingPrefabPaths.Add(goPath);
                collector.Add(
                    "error",
                    "missing_prefab_asset",
                    goPath,
                    "PrefabInstance",
                    "m_SourcePrefab",
                    $"Prefab instance '{goPath}' references a missing source prefab asset.");
            }

            Vector3 lossy = go.transform != null ? go.transform.lossyScale : Vector3.one;
            bool hasMeshRenderer = false;
            MeshFilter meshFilter = null;

            foreach (var c in go.m_Components)
            {
                if (c == null)
                {
                    liveMissingScriptPaths.Add(goPath);
                    collector.Add(
                        "error",
                        "missing_script",
                        goPath,
                        "MonoBehaviour",
                        "m_Script",
                        $"GameObject '{goPath}' contains a null/missing component entry.");
                    continue;
                }
                if (c.m_Destroyed) continue;

                if (c is AudioListener al && al.enabled && go.activeInHierarchy)
                    activeAudioListeners.Add(goPath);
                else if (c is Behaviour beh && beh.enabled && go.activeInHierarchy && IsEventSystemType(c.GetType()))
                    activeEventSystems.Add(goPath);

                if (c is MeshFilter mf)
                    meshFilter = mf;
                else if (c is MeshRenderer)
                    hasMeshRenderer = true;

                if (c is MeshCollider mc && mc.sharedMesh == null)
                {
                    collector.Add(
                        "error",
                        "missing_mesh_collider_mesh",
                        goPath,
                        "MeshCollider",
                        "m_Mesh",
                        $"MeshCollider on '{goPath}' has no sharedMesh assigned.");
                }

                if (c is Collider col3d)
                {
                    if (!IsValidPositiveScale3D(lossy))
                    {
                        collector.Add(
                            "error",
                            "invalid_collider_scale",
                            goPath,
                            col3d.GetType().Name,
                            "m_LocalScale",
                            $"{col3d.GetType().Name} on '{goPath}' has zero or negative world scale ({lossy.x:G4}, {lossy.y:G4}, {lossy.z:G4}).");
                    }
                }
                else if (c is Collider2D col2d)
                {
                    if (!IsValidNonZeroScale2D(lossy))
                    {
                        collector.Add(
                            "error",
                            "invalid_collider_scale",
                            goPath,
                            col2d.GetType().Name,
                            "m_LocalScale",
                            $"{col2d.GetType().Name} on '{goPath}' has zero or non-finite 2D world scale ({lossy.x:G4}, {lossy.y:G4}).");
                    }
                }

                if (c is Renderer renderer)
                {
                    bool skipEmptyRenderer = renderer is ParticleSystemRenderer psr && psr.renderMode == ParticleSystemRenderMode.None;
                    if (!skipEmptyRenderer)
                    {
                        var mats = renderer.sharedMaterials;
                        if (mats != null)
                        {
                            for (int i = 0; i < mats.Length; i++)
                            {
                                var mat = mats[i];
                                if (mat == null)
                                {
                                    collector.Add(
                                        "warning",
                                        "missing_material",
                                        goPath,
                                        renderer.GetType().Name,
                                        $"m_Materials.Array.data[{i}]",
                                        $"{renderer.GetType().Name} on '{goPath}' has a missing/null material at slot {i}.");
                                }
                                else if (mat.shader == null || string.Equals(mat.shader.name, "Hidden/InternalErrorShader", StringComparison.Ordinal))
                                {
                                    collector.Add(
                                        "error",
                                        "missing_shader",
                                        goPath,
                                        renderer.GetType().Name,
                                        $"m_Materials.Array.data[{i}].m_Shader",
                                        $"Material '{mat.name}' on '{goPath}' has a missing or error shader.");
                                }
                            }
                        }
                    }
                }
            }

            if (hasMeshRenderer && meshFilter != null && meshFilter.sharedMesh == null)
            {
                collector.Add(
                    "warning",
                    "missing_mesh",
                    goPath,
                    "MeshFilter",
                    "m_Mesh",
                    $"MeshFilter on '{goPath}' has no sharedMesh assigned.");
            }

            var tr = go.transform;
            if (tr != null)
            {
                for (int i = 0; i < tr.childCount; i++)
                {
                    var childGo = tr.GetChild(i)?.gameObject;
                    if (childGo != null && !childGo.m_Destroyed)
                        ValidateLiveGameObjectTree(childGo, liveMissingScriptPaths, liveMissingPrefabPaths, activeAudioListeners, activeEventSystems, collector);
                }
            }
        }

        static bool IsEventSystemType(Type t)
        {
            for (var cur = t; cur != null; cur = cur.BaseType)
            {
                if (string.Equals(cur.FullName, "UnityEngine.EventSystems.EventSystem", StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        static bool IsValidPositiveScale3D(Vector3 s) =>
            float.IsFinite(s.x) && float.IsFinite(s.y) && float.IsFinite(s.z)
            && s.x > 1e-6f && s.y > 1e-6f && s.z > 1e-6f;

        static bool IsValidNonZeroScale2D(Vector3 s) =>
            float.IsFinite(s.x) && float.IsFinite(s.y)
            && MathF.Abs(s.x) > 1e-6f && MathF.Abs(s.y) > 1e-6f;

        static void ScanYamlFileForDiagnostics(
            string fullPath,
            string assetPath,
            bool isStandaloneAsset,
            HashSet<string> liveMissingScriptPaths,
            HashSet<string> liveMissingPrefabPaths,
            Func<string, bool> guidExists,
            Func<string, string> resolveGuid,
            ValidationCollector collector)
        {
            string text;
            try
            {
                text = File.ReadAllText(fullPath);
            }
            catch (Exception ex)
            {
                collector.Add("error", "unreadable_asset", assetPath, "", "", $"Could not read '{assetPath}': {ex.Message}");
                return;
            }
            if (!text.StartsWith("%YAML", StringComparison.Ordinal))
                return;

            List<YTextDocument> docs;
            try
            {
                docs = UnityYamlText.Parse(text);
            }
            catch (Exception ex)
            {
                collector.Add("error", "yaml_parse_error", assetPath, "", "", $"Failed to parse YAML in '{assetPath}': {ex.Message}");
                return;
            }

            // Build fileId -> GameObject info and Transform hierarchy so issues report readable hierarchy paths.
            var goNames = new Dictionary<long, string>();
            var goActive = new Dictionary<long, bool>();
            var transformToGo = new Dictionary<long, long>();
            var goToTransform = new Dictionary<long, long>();
            var transformParent = new Dictionary<long, long>();
            var transformScale = new Dictionary<long, Vector3>();

            foreach (var doc in docs)
            {
                if (doc.Body == null) continue;
                if (doc.ClassId == 1) // GameObject
                {
                    var node = doc.Body.ToNode();
                    goNames[doc.FileId] = node.Str("m_Name", $"GameObject_{doc.FileId}");
                    goActive[doc.FileId] = node.Bool("m_IsActive", true);
                }
                else if (doc.ClassId == 4 || doc.ClassId == 224) // Transform / RectTransform
                {
                    var node = doc.Body.ToNode();
                    long ownerId = node.Ref("m_GameObject").FileId;
                    long fatherId = node.Ref("m_Father").FileId;
                    if (ownerId != 0)
                    {
                        transformToGo[doc.FileId] = ownerId;
                        goToTransform[ownerId] = doc.FileId;
                    }
                    if (fatherId != 0)
                        transformParent[doc.FileId] = fatherId;
                    var sc = node.Get("m_LocalScale");
                    if (sc != null && sc.Kind == YKind.Map)
                        transformScale[doc.FileId] = new Vector3(sc.Float("x", 1f), sc.Float("y", 1f), sc.Float("z", 1f));
                    else
                        transformScale[doc.FileId] = Vector3.one;
                }
            }

            string PathOfGameObject(long goFileId)
            {
                if (goFileId == 0) return assetPath;
                var parts = new List<string>();
                var visited = new HashSet<long>();
                long curGo = goFileId;
                while (curGo != 0 && visited.Add(curGo))
                {
                    parts.Add(goNames.TryGetValue(curGo, out var nm) ? nm : $"#{curGo}");
                    if (!goToTransform.TryGetValue(curGo, out var trId)) break;
                    if (!transformParent.TryGetValue(trId, out var parentTrId) || parentTrId == 0) break;
                    if (!transformToGo.TryGetValue(parentTrId, out curGo)) break;
                }
                parts.Reverse();
                return string.Join("/", parts);
            }

            bool IsGoActiveInHierarchy(long goFileId)
            {
                var visited = new HashSet<long>();
                long curGo = goFileId;
                while (curGo != 0 && visited.Add(curGo))
                {
                    if (goActive.TryGetValue(curGo, out bool act) && !act) return false;
                    if (!goToTransform.TryGetValue(curGo, out var trId)) break;
                    if (!transformParent.TryGetValue(trId, out var parentTrId) || parentTrId == 0) break;
                    if (!transformToGo.TryGetValue(parentTrId, out curGo)) break;
                }
                return true;
            }

            Vector3 WorldScaleOfGameObject(long goFileId)
            {
                Vector3 total = Vector3.one;
                var visited = new HashSet<long>();
                long curGo = goFileId;
                while (curGo != 0 && visited.Add(curGo))
                {
                    if (!goToTransform.TryGetValue(curGo, out var trId)) break;
                    if (transformScale.TryGetValue(trId, out var sc))
                        total = new Vector3(total.x * sc.x, total.y * sc.y, total.z * sc.z);
                    if (!transformParent.TryGetValue(trId, out var parentTrId) || parentTrId == 0) break;
                    if (!transformToGo.TryGetValue(parentTrId, out curGo)) break;
                }
                return total;
            }

            var yamlAudioListeners = new List<string>();
            var yamlEventSystems = new List<string>();

            foreach (var doc in docs)
            {
                if (doc.Body == null) continue;
                var node = doc.Body.ToNode();
                long ownerId = node.Ref("m_GameObject").FileId;
                string ownerPath = ownerId != 0
                    ? PathOfGameObject(ownerId)
                    : (doc.ClassId == 1 ? PathOfGameObject(doc.FileId) : assetPath);
                string compName = doc.ClassName ?? $"Class_{doc.ClassId}";

                // Check MonoBehaviour missing m_Script
                if (doc.ClassId == 114)
                {
                    var scriptRef = node.Ref("m_Script");
                    if (scriptRef.IsNull || (!string.IsNullOrEmpty(scriptRef.Guid) && !guidExists(scriptRef.Guid)))
                    {
                        if (liveMissingScriptPaths == null || !liveMissingScriptPaths.Contains(ownerPath))
                        {
                            collector.Add(
                                "error",
                                "missing_script",
                                ownerPath,
                                "MonoBehaviour",
                                "m_Script",
                                string.IsNullOrEmpty(scriptRef.Guid)
                                    ? $"MonoBehaviour on '{ownerPath}' has no m_Script reference."
                                    : $"MonoBehaviour on '{ownerPath}' references missing script GUID '{scriptRef.Guid}'.");
                        }
                    }
                    else if (isStandaloneAsset && node.Bool("m_Enabled", true) && IsGoActiveInHierarchy(ownerId))
                    {
                        string scriptPath = resolveGuid(scriptRef.Guid);
                        if (!string.IsNullOrEmpty(scriptPath) && Path.GetFileName(scriptPath).Equals("EventSystem.cs", StringComparison.OrdinalIgnoreCase))
                            yamlEventSystems.Add(ownerPath);
                    }
                }

                // Standalone YAML-only checks for AudioListener, MeshCollider, and Collider scales
                if (isStandaloneAsset)
                {
                    if (doc.ClassId == 81 && node.Bool("m_Enabled", true) && IsGoActiveInHierarchy(ownerId))
                        yamlAudioListeners.Add(ownerPath);

                    if (doc.ClassId == 64) // MeshCollider
                    {
                        var meshRef = node.Ref("m_Mesh");
                        if (meshRef.IsNull)
                        {
                            collector.Add(
                                "error",
                                "missing_mesh_collider_mesh",
                                ownerPath,
                                "MeshCollider",
                                "m_Mesh",
                                $"MeshCollider on '{ownerPath}' has no m_Mesh assigned.");
                        }
                    }

                    // 3D Colliders: MeshCollider (64), BoxCollider (65), SphereCollider (135), CapsuleCollider (136)
                    if (doc.ClassId is 64 or 65 or 135 or 136 && ownerId != 0)
                    {
                        var ws = WorldScaleOfGameObject(ownerId);
                        if (!IsValidPositiveScale3D(ws))
                        {
                            collector.Add(
                                "error",
                                "invalid_collider_scale",
                                ownerPath,
                                compName,
                                "m_LocalScale",
                                $"{compName} on '{ownerPath}' has zero or negative world scale ({ws.x:G4}, {ws.y:G4}, {ws.z:G4}).");
                        }
                    }
                    // 2D Colliders: CircleCollider2D (58), PolygonCollider2D (60), BoxCollider2D (61), EdgeCollider2D (68), CapsuleCollider2D (70)
                    else if (doc.ClassId is 58 or 60 or 61 or 68 or 70 && ownerId != 0)
                    {
                        var ws = WorldScaleOfGameObject(ownerId);
                        if (!IsValidNonZeroScale2D(ws))
                        {
                            collector.Add(
                                "error",
                                "invalid_collider_scale",
                                ownerPath,
                                compName,
                                "m_LocalScale",
                                $"{compName} on '{ownerPath}' has zero or non-finite 2D world scale ({ws.x:G4}, {ws.y:G4}).");
                        }
                    }
                }

                // Recursively inspect every external GUID reference in the document body.
                ScanYNodeForMissingGuids(doc.Body, "", ownerPath, compName, doc.ClassId, liveMissingPrefabPaths, guidExists, collector);
            }

            if (isStandaloneAsset)
            {
                if (yamlAudioListeners.Count > 1)
                {
                    for (int i = 1; i < yamlAudioListeners.Count; i++)
                    {
                        collector.Add(
                            "warning",
                            "duplicate_audio_listener",
                            yamlAudioListeners[i],
                            "AudioListener",
                            "m_Enabled",
                            $"Multiple active AudioListener components found ({yamlAudioListeners.Count} total; first at '{yamlAudioListeners[0]}').");
                    }
                }
                if (yamlEventSystems.Count > 1)
                {
                    for (int i = 1; i < yamlEventSystems.Count; i++)
                    {
                        collector.Add(
                            "warning",
                            "duplicate_event_system",
                            yamlEventSystems[i],
                            "EventSystem",
                            "m_Enabled",
                            $"Multiple active EventSystem components found ({yamlEventSystems.Count} total; first at '{yamlEventSystems[0]}').");
                    }
                }
            }
        }

        static void ScanYNodeForMissingGuids(
            YText node,
            string fieldPath,
            string ownerPath,
            string componentName,
            int classId,
            HashSet<string> liveMissingPrefabPaths,
            Func<string, bool> guidExists,
            ValidationCollector collector)
        {
            if (node == null) return;
            if (node.Kind == YKind.Map)
            {
                var guidNode = node.Get("guid");
                if (guidNode != null && node.Get("fileID") != null)
                {
                    string guid = guidNode.Text?.Trim() ?? "";
                    if (guid.Length == 32 && !IsBuiltinUnityGuid(guid) && !guidExists(guid))
                    {
                        // Skip m_Script (already reported as missing_script) and stripped m_CorrespondingSourceObject noise when PrefabInstance m_SourcePrefab is missing.
                        if (classId == 114 && string.Equals(fieldPath, "m_Script", StringComparison.Ordinal))
                            return;
                        if (string.Equals(fieldPath, "m_CorrespondingSourceObject", StringComparison.Ordinal)
                            || string.Equals(fieldPath, "m_PrefabAsset", StringComparison.Ordinal))
                            return;

                        if (string.Equals(fieldPath, "m_SourcePrefab", StringComparison.Ordinal)
                            && liveMissingPrefabPaths != null && liveMissingPrefabPaths.Count > 0)
                            return;

                        string code = string.Equals(fieldPath, "m_SourcePrefab", StringComparison.Ordinal)
                            ? "missing_prefab_asset"
                            : "missing_asset_reference";
                        collector.Add(
                            "error",
                            code,
                            ownerPath,
                            componentName,
                            fieldPath,
                            $"{componentName}.{fieldPath} on '{ownerPath}' references missing asset GUID '{guid}'.");
                    }
                    return;
                }

                for (int i = 0; i < node.Keys.Count; i++)
                {
                    string k = node.Keys[i];
                    string childPath = string.IsNullOrEmpty(fieldPath) ? k : $"{fieldPath}.{k}";
                    ScanYNodeForMissingGuids(node.Values[i], childPath, ownerPath, componentName, classId, liveMissingPrefabPaths, guidExists, collector);
                }
            }
            else if (node.Kind == YKind.Seq)
            {
                for (int i = 0; i < node.Items.Count; i++)
                {
                    string childPath = $"{fieldPath}[{i}]";
                    ScanYNodeForMissingGuids(node.Items[i], childPath, ownerPath, componentName, classId, liveMissingPrefabPaths, guidExists, collector);
                }
            }
        }

        // ── Asset Dependencies & Reverse Referencers ──────────────────────────────────────────

        static JsonNode HandleAssetDependencies(JsonElement args)
        {
            string assetPath = ValidateProjectAssetPath(RequireString(args, "path"), "path");
            bool recursive = GetBool(args, "recursive") ?? true;
            bool includeReferencers = GetBool(args, "includeReferencers") ?? false;
            int maxResults = GetInt(args, "maxResults") ?? 500;
            int maxScanAssets = GetInt(args, "maxScanAssets") ?? 5000;

            if (maxResults < 1 || maxResults > 5000)
                throw new McpError("invalid_argument", $"maxResults must be in [1, 5000], got {maxResults}.");
            if (maxScanAssets < 1 || maxScanAssets > 50000)
                throw new McpError("invalid_argument", $"maxScanAssets must be in [1, 50000], got {maxScanAssets}.");

            string fullPath = ResolveProjectFullPath(assetPath);
            bool exists = (Native.IsReady && AssetDatabase.AssetPathExists(assetPath))
                || File.Exists(fullPath)
                || Directory.Exists(fullPath);
            if (!exists)
                throw new McpError("not_found", $"Asset '{assetPath}' was not found.");

            Dictionary<string, string> diskGuidToPath = null;
            string ResolveGuidToPath(string guid)
            {
                if (string.IsNullOrEmpty(guid)) return "";
                if (Native.IsReady)
                {
                    string p = AssetDatabase.GUIDToAssetPath(guid);
                    if (!string.IsNullOrEmpty(p)) return p;
                }
                diskGuidToPath ??= BuildDiskGuidMap(maxScanAssets);
                return diskGuidToPath.TryGetValue(guid, out var dp) ? dp : "";
            }

            string ResolvePathToGuid(string p)
            {
                if (string.IsNullOrEmpty(p)) return "";
                string g = ResolveAssetGuidOrDiskMeta(p);
                return g ?? "";
            }

            string rootGuid = ResolvePathToGuid(assetPath);

            // Direct dependencies: combine AssetDatabase.GetDependencies (when ready) + raw YAML/meta GUID scan
            // so missing/dangling GUID references are also surfaced with exists=false.
            var directByKey = new Dictionary<string, (string Guid, string Path, bool Exists)>(StringComparer.OrdinalIgnoreCase);
            CollectDirectDependenciesForAsset(assetPath, rootGuid, ResolveGuidToPath, ResolvePathToGuid, directByKey);

            var directArr = new JsonArray();
            var directSorted = new List<(string Guid, string Path, bool Exists)>(directByKey.Values);
            directSorted.Sort((a, b) => string.CompareOrdinal(a.Path + "|" + a.Guid, b.Path + "|" + b.Guid));
            bool directTruncated = false;
            foreach (var dep in directSorted)
            {
                if (directArr.Count >= maxResults) { directTruncated = true; break; }
                directArr.Add(BuildDependencyEntryJson(dep.Guid, dep.Path, dep.Exists));
            }

            // Recursive traversal (BFS, cycle-safe, stops cleanly at maxResults)
            var allByKey = new Dictionary<string, (string Guid, string Path, bool Exists)>(directByKey, StringComparer.OrdinalIgnoreCase);
            bool depsTruncated = allByKey.Count > maxResults;
            if (recursive && !depsTruncated)
            {
                var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(rootGuid)) visited.Add(rootGuid);
                var queue = new Queue<(string Guid, string Path)>();
                foreach (var kv in directByKey)
                {
                    if (kv.Value.Exists && !string.IsNullOrEmpty(kv.Value.Path) && visited.Add(kv.Key))
                        queue.Enqueue((kv.Value.Guid, kv.Value.Path));
                }

                var stepMap = new Dictionary<string, (string Guid, string Path, bool Exists)>(StringComparer.OrdinalIgnoreCase);
                while (queue.Count > 0 && !depsTruncated)
                {
                    var (curGuid, curPath) = queue.Dequeue();
                    stepMap.Clear();
                    CollectDirectDependenciesForAsset(curPath, curGuid, ResolveGuidToPath, ResolvePathToGuid, stepMap);
                    foreach (var kv in stepMap)
                    {
                        if (!string.IsNullOrEmpty(rootGuid) && string.Equals(kv.Value.Guid, rootGuid, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!allByKey.ContainsKey(kv.Key))
                        {
                            if (allByKey.Count >= maxResults)
                            {
                                depsTruncated = true;
                                break;
                            }
                            allByKey[kv.Key] = kv.Value;
                        }
                        if (!depsTruncated && kv.Value.Exists && !string.IsNullOrEmpty(kv.Value.Path) && visited.Add(kv.Key))
                            queue.Enqueue((kv.Value.Guid, kv.Value.Path));
                    }
                }
            }

            var depsArr = new JsonArray();
            var allSorted = new List<(string Guid, string Path, bool Exists)>(allByKey.Values);
            allSorted.Sort((a, b) => string.CompareOrdinal(a.Path + "|" + a.Guid, b.Path + "|" + b.Guid));
            foreach (var dep in allSorted)
            {
                if (depsArr.Count >= maxResults) { depsTruncated = true; break; }
                depsArr.Add(BuildDependencyEntryJson(dep.Guid, dep.Path, dep.Exists));
            }

            var result = new JsonObject
            {
                ["path"] = assetPath,
                ["guid"] = rootGuid,
                ["exists"] = true,
                ["recursive"] = recursive,
                ["directCount"] = directByKey.Count,
                ["directTruncated"] = directTruncated,
                ["directDependencies"] = directArr,
                ["dependencyCount"] = allByKey.Count,
                ["dependenciesTruncated"] = depsTruncated,
                ["dependencies"] = depsArr,
            };

            if (includeReferencers)
            {
                var refArr = new JsonArray();
                int scanned = 0;
                bool refTruncated = false;

                if (!string.IsNullOrEmpty(rootGuid) && !string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                {
                    string assetsRoot = Path.Combine(ProjectInfo.ProjectPath, "Assets");
                    if (Directory.Exists(assetsRoot))
                    {
                        foreach (var file in EnumerateProjectFilesSafe(assetsRoot))
                        {
                            if (scanned >= maxScanAssets) { refTruncated = true; break; }
                            if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                            scanned++;

                            string rel = MakeProjectRelativePath(file);
                            if (string.Equals(rel, assetPath, StringComparison.OrdinalIgnoreCase)) continue;

                            bool referencesTarget = FileReferencesGuid(file, rootGuid)
                                || (File.Exists(file + ".meta") && IsMetaDependencyCarrier(file) && FileReferencesGuid(file + ".meta", rootGuid));
                            if (!referencesTarget) continue;

                            if (refArr.Count >= maxResults) { refTruncated = true; break; }
                            string refGuid = ResolvePathToGuid(rel);
                            refArr.Add(BuildDependencyEntryJson(refGuid, rel, exists: true));
                        }
                    }
                }

                result["referencerCount"] = refArr.Count;
                result["referencersScanned"] = scanned;
                result["referencersTruncated"] = refTruncated;
                result["referencers"] = refArr;
            }

            return result;
        }

        static void CollectDirectDependenciesForAsset(
            string assetPath,
            string selfGuid,
            Func<string, string> resolveGuidToPath,
            Func<string, string> resolvePathToGuid,
            Dictionary<string, (string Guid, string Path, bool Exists)> output)
        {
            if (Native.IsReady)
            {
                foreach (var depPath in AssetDatabase.GetDependencies(assetPath, recursive: false))
                {
                    if (string.Equals(depPath, assetPath, StringComparison.OrdinalIgnoreCase)) continue;
                    string depGuid = resolvePathToGuid(depPath);
                    string key = !string.IsNullOrEmpty(depGuid) ? depGuid : "path:" + depPath;
                    output[key] = (depGuid ?? "", depPath, true);
                }
            }

            string fullPath = ResolveProjectFullPath(assetPath);
            if (!File.Exists(fullPath)) return;

            var rawGuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (IsYamlHeaderFile(fullPath))
                ExtractReferencedGuids(fullPath, rawGuids);
            if (IsMetaDependencyCarrier(fullPath) && File.Exists(fullPath + ".meta"))
                ExtractReferencedGuids(fullPath + ".meta", rawGuids);

            foreach (var guid in rawGuids)
            {
                if (IsBuiltinUnityGuid(guid)) continue;
                if (!string.IsNullOrEmpty(selfGuid) && string.Equals(guid, selfGuid, StringComparison.OrdinalIgnoreCase)) continue;
                if (output.ContainsKey(guid)) continue;

                string resolvedPath = resolveGuidToPath(guid);
                bool depExists = !string.IsNullOrEmpty(resolvedPath)
                    && ((Native.IsReady && AssetDatabase.AssetPathExists(resolvedPath))
                        || File.Exists(ResolveProjectFullPath(resolvedPath))
                        || Directory.Exists(ResolveProjectFullPath(resolvedPath)));
                output[guid] = (guid, resolvedPath ?? "", depExists);
            }
        }

        static JsonObject BuildDependencyEntryJson(string guid, string path, bool exists)
        {
            string typeName = "";
            if (exists && !string.IsNullOrEmpty(path))
            {
                if (Native.IsReady)
                    typeName = AssetDatabase.GetMainAssetTypeAtPath(path)?.Name ?? "";
                if (string.IsNullOrEmpty(typeName))
                    typeName = GuessAssetTypeFromExtension(path);
            }

            return new JsonObject
            {
                ["guid"] = guid ?? "",
                ["path"] = path ?? "",
                ["type"] = typeName,
                ["exists"] = exists,
            };
        }

        static string GuessAssetTypeFromExtension(string path) => (Path.GetExtension(path) ?? "").ToLowerInvariant() switch
        {
            ".unity" => "SceneAsset",
            ".prefab" => "GameObject",
            ".mat" => "Material",
            ".cs" => "MonoScript",
            ".shader" => "Shader",
            ".anim" => "AnimationClip",
            ".controller" => "AnimatorController",
            ".wav" or ".ogg" or ".mp3" or ".aiff" or ".flac" => "AudioClip",
            ".png" or ".jpg" or ".jpeg" or ".tga" or ".psd" or ".exr" => "Texture2D",
            ".fbx" or ".obj" or ".dae" => "GameObject",
            ".asset" => "Object",
            _ => "Object",
        };

        static bool IsYamlHeaderFile(string fullPath)
        {
            try
            {
                using var fs = File.OpenRead(fullPath);
                Span<byte> head = stackalloc byte[5];
                return fs.Read(head) == 5 && head.SequenceEqual("%YAML"u8);
            }
            catch
            {
                return false;
            }
        }

        static bool IsMetaDependencyCarrier(string fullPath)
        {
            string ext = Path.GetExtension(fullPath) ?? "";
            return ext.Equals(".shader", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".tga", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".psd", StringComparison.OrdinalIgnoreCase);
        }

        static void ExtractReferencedGuids(string filePath, HashSet<string> target)
        {
            try
            {
                string text = File.ReadAllText(filePath);
                foreach (Match m in s_YamlGuidRefRegex.Matches(text))
                {
                    // Skip the top-level "guid: <self>" header line inside a .meta file.
                    if (m.Index == 0 || (m.Index > 0 && text[m.Index - 1] == '\n'))
                        continue;
                    target.Add(m.Groups[1].Value);
                }
            }
            catch
            {
                // Ignore unreadable files during dependency discovery.
            }
        }

        static bool FileReferencesGuid(string filePath, string targetGuid)
        {
            string ext = Path.GetExtension(filePath) ?? "";
            bool isMetaOrJson = ext.Equals(".meta", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".inputactions", StringComparison.OrdinalIgnoreCase);
            if (!isMetaOrJson && !IsYamlHeaderFile(filePath))
                return false;

            try
            {
                string text = File.ReadAllText(filePath);
                if (text.IndexOf(targetGuid, StringComparison.OrdinalIgnoreCase) < 0)
                    return false;
                foreach (Match m in s_YamlGuidRefRegex.Matches(text))
                {
                    if (m.Index == 0 || (m.Index > 0 && text[m.Index - 1] == '\n'))
                        continue;
                    if (string.Equals(m.Groups[1].Value, targetGuid, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch
            {
                // Ignore unreadable files.
            }
            return false;
        }

        static Dictionary<string, string> BuildDiskGuidMap(int maxScanAssets)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return map;
            string assetsDir = Path.Combine(ProjectInfo.ProjectPath, "Assets");
            if (!Directory.Exists(assetsDir)) return map;

            int scanned = 0;
            foreach (var metaFile in EnumerateProjectFilesSafe(assetsDir))
            {
                if (!metaFile.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)) continue;
                if (++scanned > maxScanAssets) break;
                try
                {
                    foreach (var line in File.ReadLines(metaFile))
                    {
                        if (line.StartsWith("guid:", StringComparison.Ordinal))
                        {
                            string guid = line.Substring(5).Trim();
                            if (guid.Length == 32)
                            {
                                string assetFile = metaFile.Substring(0, metaFile.Length - 5);
                                map[guid] = MakeProjectRelativePath(assetFile);
                            }
                            break;
                        }
                    }
                }
                catch
                {
                    // Skip unreadable meta files.
                }
            }
            return map;
        }

        static IEnumerable<string> EnumerateProjectFilesSafe(string rootDir)
        {
            var stack = new Stack<string>();
            stack.Push(rootDir);
            while (stack.Count > 0)
            {
                string dir = stack.Pop();
                string[] files;
                try { files = Directory.GetFiles(dir); }
                catch { continue; }
                Array.Sort(files, StringComparer.Ordinal);
                foreach (var f in files) yield return f;

                string[] subdirs;
                try { subdirs = Directory.GetDirectories(dir); }
                catch { continue; }
                Array.Sort(subdirs, StringComparer.Ordinal);
                for (int i = subdirs.Length - 1; i >= 0; i--)
                    stack.Push(subdirs[i]);
            }
        }

        static string ResolveProjectFullPath(string assetPath)
        {
            if (string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return assetPath;
            return Path.Combine(ProjectInfo.ProjectPath, assetPath.Replace('/', Path.DirectorySeparatorChar));
        }

        static string MakeProjectRelativePath(string fullPath)
        {
            if (string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                return fullPath.Replace('\\', '/');
            return Path.GetRelativePath(ProjectInfo.ProjectPath, fullPath).Replace('\\', '/');
        }
    }
}
