using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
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
        // ── Section 2: Session Lifecycle & Play Mode ──────────────────────────────────────────

        static JsonNode HandleSessionClose(JsonElement args)
        {
            bool save = GetBool(args, "save") ?? false;
            bool discard = GetBool(args, "discard") ?? false;
            if (save && discard)
                throw new McpError("invalid_argument", "Cannot specify both 'save: true' and 'discard: true'.");

            if (EditorSession.IsPlaying)
            {
                EditorApplication.isPlaying = false;
                EditorSession.ApplyRequest();
            }

            var dirtyScenes = new List<SceneData>();
            foreach (var s in SceneRegistry.Loaded)
            {
                if (s != null && !SceneRegistry.IsDontDestroyOnLoad(s) && s.IsDirty)
                    dirtyScenes.Add(s);
            }

            if (dirtyScenes.Count > 0 && !save && !discard)
            {
                var list = new JsonArray();
                foreach (var s in dirtyScenes)
                {
                    list.Add(new JsonObject
                    {
                        ["name"] = s.Name ?? "",
                        ["path"] = s.Path ?? "",
                        ["untitled"] = string.IsNullOrEmpty(s.Path),
                    });
                }
                return new JsonObject
                {
                    ["closed"] = false,
                    ["refused"] = true,
                    ["reason"] = "Unsaved changes exist in open scenes. Pass save: true or discard: true to close.",
                    ["dirtyScenes"] = list,
                };
            }

            if (save && dirtyScenes.Count > 0)
            {
                var untitled = dirtyScenes.Where(s => string.IsNullOrEmpty(s.Path)).ToList();
                if (untitled.Count > 0)
                {
                    throw new McpError(
                        "dirty_scenes",
                        "Cannot save untitled dirty scenes without a path. Call scene_save_as first or pass discard: true.");
                }
                if (!EditorSceneManager.SaveOpenScenes())
                    throw new McpError("save_failed", SceneFiles.LastWriteError ?? "Failed to save one or more dirty scenes before closing.");
                AssetDatabase.SaveAssets();
            }

            CloseAllPrefabEditSessions(save: save);
            PlayerLoopDriver.RequestQuit(0);
            return new JsonObject
            {
                ["closed"] = true,
                ["saved"] = save,
                ["discarded"] = discard,
            };
        }

        static JsonNode HandlePlayEnter(JsonElement args)
        {
            if (EditorSession.IsPlaying)
            {
                return new JsonObject
                {
                    ["isPlaying"] = true,
                    ["alreadyPlaying"] = true,
                    ["sessionGeneration"] = EditorSession.SessionGeneration,
                };
            }

            bool? disableDomain = GetBool(args, "disableDomainReload");
            bool? disableScene = GetBool(args, "disableSceneReload");
            if (disableDomain.HasValue || disableScene.HasValue)
            {
                var opts = EditorSettings.enterPlayModeOptionsEnabled
                    ? EditorSettings.enterPlayModeOptions
                    : EnterPlayModeOptions.None;
                if (disableDomain.HasValue)
                {
                    if (disableDomain.Value) opts |= EnterPlayModeOptions.DisableDomainReload;
                    else opts &= ~EnterPlayModeOptions.DisableDomainReload;
                }
                if (disableScene.HasValue)
                {
                    if (disableScene.Value) opts |= EnterPlayModeOptions.DisableSceneReload;
                    else opts &= ~EnterPlayModeOptions.DisableSceneReload;
                }
                EditorSession.PlayModeOptionsOverride = opts;
            }

            try
            {
                EditorApplication.EnterPlaymode();
                EditorSession.ApplyRequest();
            }
            catch (InvalidOperationException ex)
            {
                EditorSession.PlayModeOptionsOverride = null;
                throw new McpError("snapshot_failed", $"Could not enter Play mode because snapshotting open scenes failed (Edit scene was left untouched): {ex.Message}");
            }
            return new JsonObject
            {
                ["isPlaying"] = EditorSession.IsPlaying,
                ["isPaused"] = EditorApplication.isPaused,
                ["sessionGeneration"] = EditorSession.SessionGeneration,
            };
        }

        static JsonNode HandlePlayStop(JsonElement args)
        {
            if (!EditorSession.IsPlaying)
            {
                return new JsonObject
                {
                    ["isPlaying"] = false,
                    ["alreadyStopped"] = true,
                    ["sessionGeneration"] = EditorSession.SessionGeneration,
                };
            }
            EditorApplication.ExitPlaymode();
            EditorSession.ApplyRequest();
            return new JsonObject
            {
                ["isPlaying"] = EditorSession.IsPlaying,
                ["isPaused"] = EditorApplication.isPaused,
                ["sessionGeneration"] = EditorSession.SessionGeneration,
                ["openScenes"] = BuildStatusNode()["openScenes"]?.DeepClone(),
            };
        }

        static JsonNode HandlePlayPause(JsonElement args)
        {
            EditorApplication.isPaused = true;
            return new JsonObject
            {
                ["isPlaying"] = EditorSession.IsPlaying,
                ["isPaused"] = EditorApplication.isPaused,
            };
        }

        static JsonNode HandlePlayResume(JsonElement args)
        {
            EditorApplication.isPaused = false;
            return new JsonObject
            {
                ["isPlaying"] = EditorSession.IsPlaying,
                ["isPaused"] = EditorApplication.isPaused,
            };
        }

        static JsonNode HandlePlayStep(JsonElement args)
        {
            if (!EditorSession.IsPlaying)
                throw new McpError("invalid_phase", "play_step requires Play mode.");
            EditorApplication.Step();
            return new JsonObject
            {
                ["isPlaying"] = EditorSession.IsPlaying,
                ["isPaused"] = EditorApplication.isPaused,
                ["stepped"] = true,
            };
        }

        // ── Section 3: Scenes ─────────────────────────────────────────────────────────────────

        static JsonNode HandleSceneNew(JsonElement args)
        {
            RequireEditMode("scene_new");
            string setupStr = GetString(args, "setup", "DefaultGameObjects");
            string modeStr = GetString(args, "mode", "Single");

            var setup = string.Equals(setupStr, "EmptyScene", StringComparison.OrdinalIgnoreCase)
                ? NewSceneSetup.EmptyScene
                : NewSceneSetup.DefaultGameObjects;
            var mode = string.Equals(modeStr, "Additive", StringComparison.OrdinalIgnoreCase)
                ? NewSceneMode.Additive
                : NewSceneMode.Single;

            if (mode == NewSceneMode.Single)
            {
                EditModeView.CancelInteraction();
                EditorSession.ClearPlayModeRamCache();
            }
            var scene = EditorSceneManager.NewScene(setup, mode);
            if (mode == NewSceneMode.Single) EditorSession.BumpSessionGeneration();
            return SceneInfoJson(scene);
        }

        static JsonNode HandleSceneOpen(JsonElement args)
        {
            RequireEditMode("scene_open");
            string path = RequireString(args, "path").Replace('\\', '/');
            string modeStr = GetString(args, "mode", "Single");
            var mode = modeStr?.ToLowerInvariant() switch
            {
                "additive" => OpenSceneMode.Additive,
                "additivewithoutloading" => OpenSceneMode.AdditiveWithoutLoading,
                _ => OpenSceneMode.Single,
            };
            if (mode == OpenSceneMode.Single)
            {
                EditModeView.CancelInteraction();
                EditorSession.ClearPlayModeRamCache();
            }
            var scene = EditorSceneManager.OpenScene(path, mode);
            if (!scene.IsValid())
                throw new McpError("not_found", $"Failed to open scene '{path}'.");
            if (mode == OpenSceneMode.Single) EditorSession.BumpSessionGeneration();
            return SceneInfoJson(scene);
        }

        static JsonNode HandleSceneClose(JsonElement args)
        {
            RequireEditMode("scene_close");
            var data = ResolveScene(GetString(args, "scene"), requireLoaded: false);
            bool remove = GetBool(args, "remove") ?? true;
            var scene = new Scene(data.Handle);
            EditModeView.CancelInteraction();
            bool closed = EditorSceneManager.CloseScene(scene, remove);
            if (!closed)
                throw new McpError("invalid_operation", $"Could not close scene '{data.Name}' (cannot remove the last open scene).");
            return new JsonObject
            {
                ["closed"] = true,
                ["removed"] = remove,
                ["name"] = data.Name ?? "",
                ["path"] = data.Path ?? "",
            };
        }

        static JsonNode HandleSceneSetActive(JsonElement args)
        {
            var data = ResolveScene(RequireString(args, "scene"), requireLoaded: true);
            bool ok = SceneManager.SetActiveScene(new Scene(data.Handle));
            if (!ok)
                throw new McpError("invalid_operation", $"Failed to set active scene to '{data.Name}'.");
            return SceneInfoJson(new Scene(data.Handle));
        }

        static JsonNode HandleSceneSave(JsonElement args)
        {
            RequireEditMode("scene_save");
            var data = ResolveScene(GetString(args, "scene"), requireLoaded: true);
            string dstPath = GetString(args, "path", "")?.Replace('\\', '/') ?? "";
            if (string.IsNullOrEmpty(dstPath) && string.IsNullOrEmpty(data.Path))
                throw new McpError("invalid_argument", "Untitled scene requires a 'path' argument (e.g. 'Assets/Scenes/MyScene.unity').");
            var scene = new Scene(data.Handle);
            bool ok = EditorSceneManager.SaveScene(scene, dstPath, saveAsCopy: false);
            if (!ok)
                throw new McpError("save_failed", SceneFiles.LastWriteError ?? $"Failed to save scene '{data.Name}'.");
            return SceneInfoJson(scene);
        }

        static JsonNode HandleSceneSaveAs(JsonElement args)
        {
            RequireEditMode("scene_save_as");
            var data = ResolveScene(GetString(args, "scene"), requireLoaded: true);
            string dstPath = RequireString(args, "path").Replace('\\', '/');
            bool saveAsCopy = GetBool(args, "saveAsCopy") ?? false;
            var scene = new Scene(data.Handle);
            bool ok = EditorSceneManager.SaveScene(scene, dstPath, saveAsCopy);
            if (!ok)
                throw new McpError("save_failed", SceneFiles.LastWriteError ?? $"Failed to save scene as '{dstPath}'.");
            return SceneInfoJson(scene);
        }

        static JsonNode HandleSceneSaveAll(JsonElement args)
        {
            RequireEditMode("scene_save_all");
            foreach (var s in SceneRegistry.Loaded)
            {
                if (s != null && !SceneRegistry.IsDontDestroyOnLoad(s) && s.IsLoaded && string.IsNullOrEmpty(s.Path) && s.IsDirty)
                    throw new McpError("invalid_argument", "Cannot save_all while an untitled scene is dirty. Call scene_save_as first.");
            }
            bool ok = EditorSceneManager.SaveOpenScenes();
            if (!ok) throw new McpError("save_failed", SceneFiles.LastWriteError ?? "Failed to save all open scenes.");
            return new JsonObject
            {
                ["saved"] = true,
                ["openScenes"] = BuildStatusNode()["openScenes"]?.DeepClone(),
            };
        }

        static JsonNode HandleSceneHierarchy(JsonElement args)
        {
            string sceneArg = GetString(args, "scene");
            string rootId = GetString(args, "rootId");
            int maxDepth = GetInt(args, "maxDepth") ?? int.MaxValue;
            bool includeComponents = GetBool(args, "includeComponents") ?? true;

            if (!string.IsNullOrEmpty(rootId))
            {
                var rootGo = RequireGameObject(rootId, "rootId");
                return new JsonObject
                {
                    ["sessionGeneration"] = EditorSession.SessionGeneration,
                    ["root"] = SerializeGameObjectNode(rootGo, 0, maxDepth, includeComponents),
                };
            }

            var scenesArr = new JsonArray();
            IEnumerable<SceneData> targetScenes = string.IsNullOrEmpty(sceneArg)
                ? SceneRegistry.Loaded.Where(s => s != null && !SceneRegistry.IsDontDestroyOnLoad(s))
                : new[] { ResolveScene(sceneArg, requireLoaded: false) };

            foreach (var s in targetScenes)
            {
                var rootsArr = new JsonArray();
                if (s.IsLoaded)
                {
                    foreach (var root in s.Roots)
                    {
                        if (root == null || root.m_Destroyed) continue;
                        rootsArr.Add(SerializeGameObjectNode(root, 0, maxDepth, includeComponents));
                    }
                }
                scenesArr.Add(new JsonObject
                {
                    ["name"] = s.Name ?? "",
                    ["path"] = s.Path ?? "",
                    ["isLoaded"] = s.IsLoaded,
                    ["isDirty"] = s.IsDirty,
                    ["isActive"] = ReferenceEquals(s, SceneRegistry.Active),
                    ["roots"] = rootsArr,
                });
            }

            return new JsonObject
            {
                ["sessionGeneration"] = EditorSession.SessionGeneration,
                ["scenes"] = scenesArr,
            };
        }

        static JsonNode HandleSceneFind(JsonElement args)
        {
            string nameFilter = GetString(args, "name");
            string matchMode = GetString(args, "matchMode", "substring")?.ToLowerInvariant() ?? "substring";
            string pathFilter = GetString(args, "path");
            string tagFilter = GetString(args, "tag");
            int? layerFilter = TryProp(args, "layer", out var layerEl) && layerEl.ValueKind != JsonValueKind.Null
                ? ParseLayer(layerEl)
                : (int?)null;
            string compTypeFilter = GetString(args, "componentType");
            string prefabFilter = GetString(args, "prefabAssetPath")?.Replace('\\', '/');
            string sceneArg = GetString(args, "scene");
            int maxDepth = GetInt(args, "maxDepth") ?? int.MaxValue;
            int offset = Math.Max(0, GetInt(args, "offset") ?? 0);
            int limit = Math.Clamp(GetInt(args, "limit") ?? 200, 1, 5000);

            Regex nameRegex = null;
            if (!string.IsNullOrEmpty(nameFilter) && matchMode == "regex")
            {
                try { nameRegex = new Regex(nameFilter, RegexOptions.CultureInvariant); }
                catch (ArgumentException ex) { throw new McpError("invalid_argument", $"Invalid regex '{nameFilter}': {ex.Message}"); }
            }

            Type resolvedCompType = null;
            if (!string.IsNullOrEmpty(compTypeFilter))
            {
                try { resolvedCompType = ResolveType(compTypeFilter, typeof(Component)); }
                catch (McpError) { resolvedCompType = null; }
            }

            IEnumerable<SceneData> scenes = string.IsNullOrEmpty(sceneArg)
                ? SceneRegistry.Loaded.Where(s => s != null && s.IsLoaded && !SceneRegistry.IsDontDestroyOnLoad(s))
                : new[] { ResolveScene(sceneArg, requireLoaded: true) };

            var matches = new List<GameObject>();
            void Visit(Transform t, int depth)
            {
                var go = t.m_GameObject;
                if (go == null || go.m_Destroyed) return;
                if (MatchesFilter(go, nameFilter, matchMode, nameRegex, pathFilter, tagFilter, layerFilter, compTypeFilter, resolvedCompType, prefabFilter))
                    matches.Add(go);
                if (depth < maxDepth)
                {
                    for (int i = 0; i < t.m_Children.Count; i++)
                        Visit(t.m_Children[i], depth + 1);
                }
            }

            foreach (var s in scenes)
                foreach (var root in s.Roots)
                    if (root != null && !root.m_Destroyed) Visit(root.m_Transform, 0);

            var page = new JsonArray();
            int end = Math.Min(matches.Count, offset + limit);
            for (int i = offset; i < end; i++)
                page.Add(SerializeGameObjectSummary(matches[i]));

            return new JsonObject
            {
                ["sessionGeneration"] = EditorSession.SessionGeneration,
                ["total"] = matches.Count,
                ["offset"] = offset,
                ["limit"] = limit,
                ["results"] = page,
            };
        }

        static bool MatchesFilter(
            GameObject go,
            string nameFilter,
            string matchMode,
            Regex nameRegex,
            string pathFilter,
            string tagFilter,
            int? layerFilter,
            string compTypeFilter,
            Type resolvedCompType,
            string prefabFilter)
        {
            if (!string.IsNullOrEmpty(nameFilter))
            {
                bool ok = matchMode switch
                {
                    "exact" => string.Equals(go.name, nameFilter, StringComparison.Ordinal),
                    "regex" => nameRegex != null && nameRegex.IsMatch(go.name ?? ""),
                    _ => (go.name ?? "").IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) >= 0,
                };
                if (!ok) return false;
            }
            if (!string.IsNullOrEmpty(pathFilter))
            {
                var p = HierarchyPath(go.m_Transform);
                if (!string.Equals(p, pathFilter, StringComparison.Ordinal)
                    && !p.EndsWith("/" + pathFilter, StringComparison.Ordinal))
                    return false;
            }
            if (!string.IsNullOrEmpty(tagFilter) && !string.Equals(go.m_Tag, tagFilter, StringComparison.Ordinal))
                return false;
            if (layerFilter.HasValue && go.m_Layer != layerFilter.Value)
                return false;
            if (!string.IsNullOrEmpty(compTypeFilter))
            {
                bool hasComp = false;
                for (int i = 0; i < go.m_Components.Count; i++)
                {
                    var c = go.m_Components[i];
                    if (c == null || c.m_Destroyed) continue;
                    var ct = c.GetType();
                    if ((resolvedCompType != null && resolvedCompType.IsAssignableFrom(ct))
                        || string.Equals(ct.Name, compTypeFilter, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ct.FullName, compTypeFilter, StringComparison.OrdinalIgnoreCase))
                    {
                        hasComp = true;
                        break;
                    }
                }
                if (!hasComp) return false;
            }
            if (!string.IsNullOrEmpty(prefabFilter))
            {
                var pPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go)?.Replace('\\', '/');
                if (!string.Equals(pPath, prefabFilter, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return true;
        }

        internal static JsonObject SceneInfoJson(Scene scene)
        {
            var data = SceneRegistry.Get(new SceneHandle(scene.handle));
            return new JsonObject
            {
                ["handle"] = scene.handle,
                ["name"] = scene.name ?? "",
                ["path"] = scene.path ?? "",
                ["buildIndex"] = scene.buildIndex,
                ["isLoaded"] = scene.isLoaded,
                ["isDirty"] = scene.isDirty,
                ["isActive"] = ReferenceEquals(data, SceneRegistry.Active),
                ["rootCount"] = scene.rootCount,
                ["sessionGeneration"] = EditorSession.SessionGeneration,
            };
        }

        internal static JsonObject SerializeGameObjectSummary(GameObject go)
        {
            var comps = new JsonArray();
            for (int i = 0; i < go.m_Components.Count; i++)
            {
                var c = go.m_Components[i];
                if (c == null || c.m_Destroyed) continue;
                comps.Add(SerializeComponentSummary(c, i));
            }

            bool isPrefabInst = PrefabUtility.IsPartOfPrefabInstance(go);
            bool isPrefabRoot = PrefabUtility.IsAnyPrefabInstanceRoot(go);
            string prefabAssetPath = isPrefabInst ? PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go) : null;

            return new JsonObject
            {
                ["id"] = MakeHandle(go),
                ["instanceId"] = go.GetInstanceID(),
                ["globalObjectId"] = TryGlobalIdString(go),
                ["name"] = go.name ?? "",
                ["path"] = HierarchyPath(go.m_Transform),
                ["scene"] = SceneRegistry.Get(go.m_Scene)?.Path ?? SceneRegistry.Get(go.m_Scene)?.Name ?? "",
                ["activeSelf"] = go.activeSelf,
                ["activeInHierarchy"] = go.activeInHierarchy,
                ["tag"] = go.m_Tag ?? "Untagged",
                ["layer"] = go.m_Layer,
                ["layerName"] = LayerMask.LayerToName(go.m_Layer) ?? "",
                ["siblingIndex"] = go.m_Transform.GetSiblingIndex(),
                ["components"] = comps,
                ["prefab"] = new JsonObject
                {
                    ["isPrefabInstance"] = isPrefabInst,
                    ["isPrefabRoot"] = isPrefabRoot,
                    ["prefabAssetPath"] = prefabAssetPath,
                },
            };
        }

        internal static JsonObject SerializeGameObjectNode(GameObject go, int depth, int maxDepth, bool includeComponents)
        {
            var node = SerializeGameObjectSummary(go);
            if (!includeComponents) node.Remove("components");
            var children = new JsonArray();
            if (depth < maxDepth)
            {
                for (int i = 0; i < go.m_Transform.m_Children.Count; i++)
                {
                    var childGo = go.m_Transform.m_Children[i].m_GameObject;
                    if (childGo == null || childGo.m_Destroyed) continue;
                    children.Add(SerializeGameObjectNode(childGo, depth + 1, maxDepth, includeComponents));
                }
            }
            node["children"] = children;
            return node;
        }

        internal static JsonObject SerializeComponentSummary(Component c, int index = -1)
        {
            bool? enabled = c is Behaviour b ? b.enabled
                : c is Renderer r ? r.enabled
                : c is Collider col ? col.enabled
                : (bool?)null;
            var obj = new JsonObject
            {
                ["id"] = MakeHandle(c),
                ["instanceId"] = c.GetInstanceID(),
                ["globalObjectId"] = TryGlobalIdString(c),
                ["type"] = c.GetType().FullName ?? c.GetType().Name,
                ["shortType"] = c.GetType().Name,
            };
            if (index >= 0) obj["index"] = index;
            if (enabled.HasValue) obj["enabled"] = enabled.Value;
            return obj;
        }

        internal static void RequireEditMode(string toolName)
        {
            if (EditorSession.IsPlaying)
                throw new McpError("invalid_phase", $"'{toolName}' cannot be called while in Play mode. Call play_stop first.");
        }
    }
}
