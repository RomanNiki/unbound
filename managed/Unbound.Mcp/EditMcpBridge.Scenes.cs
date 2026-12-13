using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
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

        static readonly MemoryStream s_HierarchyJsonScratch = new MemoryStream(65536);
        static readonly PrefabUtility.PrefabHierarchyCache s_HierarchyPrefabCache = new PrefabUtility.PrefabHierarchyCache();
        static readonly Dictionary<Type, (string FullName, string ShortName)> s_HierarchyTypeNames = new Dictionary<Type, (string, string)>();

        static string[] CaptureLayerNames()
        {
            var names = new string[32];
            for (int i = 0; i < 32; i++)
                names[i] = LayerMask.LayerToName(i) ?? "";
            return names;
        }

        static string ResolveSceneGuidString(SceneData scene)
        {
            if (scene == null || string.IsNullOrEmpty(scene.Path)) return null;
            var raw = AssetDatabase.AssetPathToGUID(scene.Path);
            return string.IsNullOrEmpty(raw) ? null : new GUID(raw).ToString();
        }

        static string ResolveSceneLabel(SceneData scene) => scene?.Path ?? scene?.Name ?? "";

        static (string FullName, string ShortName) GetCachedTypeNames(Type ct)
        {
            if (!s_HierarchyTypeNames.TryGetValue(ct, out var names))
            {
                string shortName = ct.Name;
                names = (ct.FullName ?? shortName, shortName);
                s_HierarchyTypeNames[ct] = names;
            }
            return names;
        }

        static void WriteHandleProperty(Utf8JsonWriter w, string propName, string prefix, long gen, int instanceId)
        {
            Span<char> buf = stackalloc char[64];
            prefix.AsSpan().CopyTo(buf);
            int pos = prefix.Length;
            buf[pos++] = ':';
            gen.TryFormat(buf.Slice(pos), out int genLen, default, CultureInfo.InvariantCulture);
            pos += genLen;
            buf[pos++] = ':';
            instanceId.TryFormat(buf.Slice(pos), out int idLen, default, CultureInfo.InvariantCulture);
            pos += idLen;
            w.WriteString(propName, buf.Slice(0, pos));
        }

        static void WriteGlobalObjectIdProperty(
            Utf8JsonWriter w,
            Object obj,
            SceneData sceneData,
            bool sceneIsInLoaded,
            string sceneGuidStr)
        {
            if (obj == null || obj.m_Destroyed)
            {
                w.WriteNull("globalObjectId");
                return;
            }
            if (!AssetDatabaseRuntime.TryGetLocation(obj, out _, out _))
            {
                if (sceneIsInLoaded && sceneData != null && sceneData.FileIds.TryGetValue(obj, out long fileId))
                {
                    if (!string.IsNullOrEmpty(sceneGuidStr))
                    {
                        Span<char> buf = stackalloc char[128];
                        ReadOnlySpan<char> head = "GlobalObjectId_V1-2-";
                        head.CopyTo(buf);
                        int pos = head.Length;
                        sceneGuidStr.AsSpan().CopyTo(buf.Slice(pos));
                        pos += sceneGuidStr.Length;
                        buf[pos++] = '-';
                        unchecked((ulong)fileId).TryFormat(buf.Slice(pos), out int fidLen, default, CultureInfo.InvariantCulture);
                        pos += fidLen;
                        buf[pos++] = '-';
                        buf[pos++] = '0';
                        w.WriteString("globalObjectId", buf.Slice(0, pos));
                    }
                    else
                    {
                        w.WriteNull("globalObjectId");
                    }
                    return;
                }
                if (SceneRegistry.Loaded.Count == 0 || (sceneIsInLoaded && SceneRegistry.Loaded.Count == 1))
                {
                    w.WriteNull("globalObjectId");
                    return;
                }
            }
            string gid = TryGlobalIdString(obj);
            if (gid == null) w.WriteNull("globalObjectId");
            else w.WriteString("globalObjectId", gid);
        }

        static void WriteGameObjectNodeJson(
            Utf8JsonWriter w,
            GameObject go,
            int depth,
            int maxDepth,
            bool includeComponents,
            long sessionGen,
            string parentPath,
            string sceneLabel,
            SceneData sceneData,
            bool sceneIsInLoaded,
            string sceneGuidStr,
            bool parentActiveInHierarchy,
            int siblingIndex,
            string[] layerNames)
        {
            string name = go.m_Name ?? "";
            string path = parentPath == null ? name : string.Concat(parentPath, "/", name);
            bool activeSelf = go.m_IsActive;
            bool activeInHierarchy = parentActiveInHierarchy && !go.m_IsPrefabAsset && activeSelf && !go.m_AwaitingSceneAwake;

            s_HierarchyPrefabCache.Resolve(go, out bool isPrefabInst, out bool isPrefabRoot, out string prefabAssetPath);

            w.WriteStartObject();
            WriteHandleProperty(w, "id", "go", sessionGen, go.m_InstanceID);
            w.WriteNumber("instanceId", go.m_InstanceID);
            WriteGlobalObjectIdProperty(w, go, sceneData, sceneIsInLoaded, sceneGuidStr);
            w.WriteString("name", name);
            w.WriteString("path", path);
            w.WriteString("scene", sceneLabel);
            w.WriteBoolean("activeSelf", activeSelf);
            w.WriteBoolean("activeInHierarchy", activeInHierarchy);
            w.WriteString("tag", go.m_Tag ?? "Untagged");
            int layer = go.m_Layer;
            w.WriteNumber("layer", layer);
            string layerName = (uint)layer < 32u ? layerNames[layer] : (LayerMask.LayerToName(layer) ?? "");
            w.WriteString("layerName", layerName);
            w.WriteNumber("siblingIndex", siblingIndex);

            if (includeComponents)
            {
                w.WriteStartArray("components");
                var comps = go.m_Components;
                for (int i = 0; i < comps.Count; i++)
                {
                    var c = comps[i];
                    if (c == null || c.m_Destroyed) continue;
                    var (fullType, shortType) = GetCachedTypeNames(c.GetType());
                    w.WriteStartObject();
                    WriteHandleProperty(w, "id", "comp", sessionGen, c.m_InstanceID);
                    w.WriteNumber("instanceId", c.m_InstanceID);
                    WriteGlobalObjectIdProperty(w, c, sceneData, sceneIsInLoaded, sceneGuidStr);
                    w.WriteString("type", fullType);
                    w.WriteString("shortType", shortType);
                    w.WriteNumber("index", i);
                    if (c is Behaviour b) w.WriteBoolean("enabled", b.m_Enabled);
                    else if (c is Renderer r) w.WriteBoolean("enabled", r.m_Enabled);
                    else if (c is Collider col) w.WriteBoolean("enabled", col.m_Enabled);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }

            w.WriteStartObject("prefab");
            w.WriteBoolean("isPrefabInstance", isPrefabInst);
            w.WriteBoolean("isPrefabRoot", isPrefabRoot);
            if (prefabAssetPath == null) w.WriteNull("prefabAssetPath");
            else w.WriteString("prefabAssetPath", prefabAssetPath);
            w.WriteEndObject();

            w.WriteStartArray("children");
            if (depth < maxDepth)
            {
                var children = go.m_Transform.m_Children;
                for (int i = 0; i < children.Count; i++)
                {
                    var childGo = children[i].m_GameObject;
                    if (childGo == null || childGo.m_Destroyed) continue;
                    WriteGameObjectNodeJson(
                        w,
                        childGo,
                        depth + 1,
                        maxDepth,
                        includeComponents,
                        sessionGen,
                        path,
                        sceneLabel,
                        sceneData,
                        sceneIsInLoaded,
                        sceneGuidStr,
                        activeInHierarchy,
                        i,
                        layerNames);
                }
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }

        static string HandleSceneHierarchyResponse(JsonElement args)
        {
            MainThreadCheck.EnsureRunningOnMainThread();
            string sceneArg = GetString(args, "scene");
            string rootId = GetString(args, "rootId");
            int maxDepth = GetInt(args, "maxDepth") ?? int.MaxValue;
            bool includeComponents = GetBool(args, "includeComponents") ?? true;

            long sessionGen = EditorSession.SessionGeneration;
            var layerNames = CaptureLayerNames();
            s_HierarchyPrefabCache.Clear();
            s_HierarchyTypeNames.Clear();

            try
            {
                if (!string.IsNullOrEmpty(rootId))
                {
                    var rootGo = RequireGameObject(rootId, "rootId");
                    var rootScene = SceneRegistry.Get(rootGo.m_Scene);
                    bool inLoaded = rootScene != null && SceneRegistry.Loaded.Contains(rootScene);
                    string sceneLabel = ResolveSceneLabel(rootScene);
                    string sceneGuidStr = inLoaded ? ResolveSceneGuidString(rootScene) : null;
                    var parentTr = rootGo.m_Transform?.m_Parent;
                    string parentPath = parentTr != null ? HierarchyPath(parentTr) : null;
                    bool parentActive = parentTr == null || parentTr.m_GameObject.ActiveInHierarchyNoThrow;
                    int siblingIndex = rootGo.m_Transform.GetSiblingIndex();

                    s_HierarchyJsonScratch.SetLength(0);
                    using (var w = new Utf8JsonWriter(s_HierarchyJsonScratch))
                    {
                        w.WriteStartObject();
                        w.WriteBoolean("ok", true);
                        w.WriteStartObject("result");
                        w.WriteNumber("sessionGeneration", sessionGen);
                        w.WritePropertyName("root");
                        WriteGameObjectNodeJson(
                            w,
                            rootGo,
                            0,
                            maxDepth,
                            includeComponents,
                            sessionGen,
                            parentPath,
                            sceneLabel,
                            rootScene,
                            inLoaded,
                            sceneGuidStr,
                            parentActive,
                            siblingIndex,
                            layerNames);
                        w.WriteEndObject();
                        w.WriteEndObject();
                    }
                    return Encoding.UTF8.GetString(s_HierarchyJsonScratch.GetBuffer(), 0, (int)s_HierarchyJsonScratch.Length);
                }

                List<SceneData> targetScenes;
                if (string.IsNullOrEmpty(sceneArg))
                {
                    var loaded = SceneRegistry.Loaded;
                    targetScenes = new List<SceneData>(loaded.Count);
                    for (int i = 0; i < loaded.Count; i++)
                    {
                        var s = loaded[i];
                        if (s != null && !SceneRegistry.IsDontDestroyOnLoad(s))
                            targetScenes.Add(s);
                    }
                }
                else
                {
                    targetScenes = new List<SceneData>(1) { ResolveScene(sceneArg, requireLoaded: false) };
                }

                s_HierarchyJsonScratch.SetLength(0);
                using (var w = new Utf8JsonWriter(s_HierarchyJsonScratch))
                {
                    w.WriteStartObject();
                    w.WriteBoolean("ok", true);
                    w.WriteStartObject("result");
                    w.WriteNumber("sessionGeneration", sessionGen);
                    w.WriteStartArray("scenes");
                    for (int si = 0; si < targetScenes.Count; si++)
                    {
                        var s = targetScenes[si];
                        w.WriteStartObject();
                        w.WriteString("name", s.Name ?? "");
                        w.WriteString("path", s.Path ?? "");
                        w.WriteBoolean("isLoaded", s.IsLoaded);
                        w.WriteBoolean("isDirty", s.IsDirty);
                        w.WriteBoolean("isActive", ReferenceEquals(s, SceneRegistry.Active));
                        w.WriteStartArray("roots");
                        if (s.IsLoaded)
                        {
                            string sceneLabel = ResolveSceneLabel(s);
                            bool inLoaded = SceneRegistry.Loaded.Contains(s);
                            string sceneGuidStr = inLoaded ? ResolveSceneGuidString(s) : null;
                            for (int r = 0; r < s.Roots.Count; r++)
                            {
                                var root = s.Roots[r];
                                if (root == null || root.m_Destroyed) continue;
                                WriteGameObjectNodeJson(
                                    w,
                                    root,
                                    0,
                                    maxDepth,
                                    includeComponents,
                                    sessionGen,
                                    parentPath: null,
                                    sceneLabel,
                                    s,
                                    inLoaded,
                                    sceneGuidStr,
                                    parentActiveInHierarchy: true,
                                    siblingIndex: r,
                                    layerNames);
                            }
                        }
                        w.WriteEndArray();
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                    w.WriteEndObject();
                }
                return Encoding.UTF8.GetString(s_HierarchyJsonScratch.GetBuffer(), 0, (int)s_HierarchyJsonScratch.Length);
            }
            finally
            {
                // Release Type and PrefabInstanceData references so collectible game domains can unload cleanly.
                s_HierarchyTypeNames.Clear();
                s_HierarchyPrefabCache.Clear();
            }
        }

        static JsonNode HandleSceneHierarchy(JsonElement args)
        {
            string sceneArg = GetString(args, "scene");
            string rootId = GetString(args, "rootId");
            int maxDepth = GetInt(args, "maxDepth") ?? int.MaxValue;
            bool includeComponents = GetBool(args, "includeComponents") ?? true;
            var layerNames = CaptureLayerNames();
            s_HierarchyPrefabCache.Clear();
            try
            {
                if (!string.IsNullOrEmpty(rootId))
                {
                    var rootGo = RequireGameObject(rootId, "rootId");
                    var rootScene = SceneRegistry.Get(rootGo.m_Scene);
                    var parentTr = rootGo.m_Transform?.m_Parent;
                    string parentPath = parentTr != null ? HierarchyPath(parentTr) : null;
                    bool parentActive = parentTr == null || parentTr.m_GameObject.ActiveInHierarchyNoThrow;
                    return new JsonObject
                    {
                        ["sessionGeneration"] = EditorSession.SessionGeneration,
                        ["root"] = SerializeGameObjectNode(
                            rootGo, 0, maxDepth, includeComponents, parentPath, ResolveSceneLabel(rootScene),
                            parentActive, rootGo.m_Transform.GetSiblingIndex(), layerNames, s_HierarchyPrefabCache),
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
                        string sceneLabel = ResolveSceneLabel(s);
                        for (int r = 0; r < s.Roots.Count; r++)
                        {
                            var root = s.Roots[r];
                            if (root == null || root.m_Destroyed) continue;
                            rootsArr.Add(SerializeGameObjectNode(
                                root, 0, maxDepth, includeComponents, parentPath: null, sceneLabel,
                                parentActiveInHierarchy: true, siblingIndex: r, layerNames, s_HierarchyPrefabCache));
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
            finally
            {
                s_HierarchyPrefabCache.Clear();
            }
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
            bool needPath = !string.IsNullOrEmpty(pathFilter);
            string pathSuffix = needPath ? "/" + pathFilter : null;
            void Visit(Transform t, int depth, string parentPath)
            {
                var go = t.m_GameObject;
                if (go == null || go.m_Destroyed) return;
                string curPath = needPath
                    ? (parentPath == null ? (go.m_Name ?? "") : string.Concat(parentPath, "/", go.m_Name ?? ""))
                    : null;
                if (MatchesFilter(go, nameFilter, matchMode, nameRegex, pathFilter, pathSuffix, curPath, tagFilter, layerFilter, compTypeFilter, resolvedCompType, prefabFilter, s_HierarchyPrefabCache))
                    matches.Add(go);
                if (depth < maxDepth)
                {
                    for (int i = 0; i < t.m_Children.Count; i++)
                        Visit(t.m_Children[i], depth + 1, curPath);
                }
            }

            s_HierarchyPrefabCache.Clear();
            try
            {
                foreach (var s in scenes)
                    foreach (var root in s.Roots)
                        if (root != null && !root.m_Destroyed) Visit(root.m_Transform, 0, null);
            }
            finally
            {
                s_HierarchyPrefabCache.Clear();
            }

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
            string pathSuffix,
            string currentPath,
            string tagFilter,
            int? layerFilter,
            string compTypeFilter,
            Type resolvedCompType,
            string prefabFilter,
            PrefabUtility.PrefabHierarchyCache prefabCache)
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
                var p = currentPath ?? HierarchyPath(go.m_Transform);
                if (!string.Equals(p, pathFilter, StringComparison.Ordinal)
                    && !p.EndsWith(pathSuffix, StringComparison.Ordinal))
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
                var pPath = prefabCache.ResolvePath(go, out _)?.Replace('\\', '/');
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

        internal static JsonObject SerializeGameObjectSummary(GameObject go) =>
            SerializeGameObjectSummary(go, includeComponents: true, pathOverride: null, sceneLabelOverride: null,
                activeInHierarchyOverride: null, siblingIndexOverride: null, layerNames: null, prefabCache: null);

        static JsonObject SerializeGameObjectSummary(
            GameObject go,
            bool includeComponents,
            string pathOverride,
            string sceneLabelOverride,
            bool? activeInHierarchyOverride,
            int? siblingIndexOverride,
            string[] layerNames,
            PrefabUtility.PrefabHierarchyCache prefabCache)
        {
            bool isPrefabInst;
            bool isPrefabRoot;
            string prefabAssetPath;
            if (prefabCache != null)
            {
                prefabCache.Resolve(go, out isPrefabInst, out isPrefabRoot, out prefabAssetPath);
            }
            else
            {
                isPrefabInst = PrefabUtility.IsPartOfPrefabInstance(go);
                isPrefabRoot = PrefabUtility.IsAnyPrefabInstanceRoot(go);
                prefabAssetPath = isPrefabInst ? PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go) : null;
            }

            string sceneLabel = sceneLabelOverride ?? ResolveSceneLabel(SceneRegistry.Get(go.m_Scene));
            int layer = go.m_Layer;
            string layerName = layerNames != null && (uint)layer < 32u
                ? layerNames[layer]
                : (LayerMask.LayerToName(layer) ?? "");

            var node = new JsonObject
            {
                ["id"] = MakeHandle(go),
                ["instanceId"] = go.GetInstanceID(),
                ["globalObjectId"] = TryGlobalIdString(go),
                ["name"] = go.name ?? "",
                ["path"] = pathOverride ?? HierarchyPath(go.m_Transform),
                ["scene"] = sceneLabel,
                ["activeSelf"] = go.activeSelf,
                ["activeInHierarchy"] = activeInHierarchyOverride ?? go.activeInHierarchy,
                ["tag"] = go.m_Tag ?? "Untagged",
                ["layer"] = layer,
                ["layerName"] = layerName,
                ["siblingIndex"] = siblingIndexOverride ?? go.m_Transform.GetSiblingIndex(),
            };
            if (includeComponents)
            {
                var comps = new JsonArray();
                for (int i = 0; i < go.m_Components.Count; i++)
                {
                    var c = go.m_Components[i];
                    if (c == null || c.m_Destroyed) continue;
                    comps.Add(SerializeComponentSummary(c, i));
                }
                node["components"] = comps;
            }
            node["prefab"] = new JsonObject
            {
                ["isPrefabInstance"] = isPrefabInst,
                ["isPrefabRoot"] = isPrefabRoot,
                ["prefabAssetPath"] = prefabAssetPath,
            };
            return node;
        }

        internal static JsonObject SerializeGameObjectNode(GameObject go, int depth, int maxDepth, bool includeComponents)
        {
            var scene = SceneRegistry.Get(go.m_Scene);
            var parentTr = go.m_Transform?.m_Parent;
            string parentPath = parentTr != null ? HierarchyPath(parentTr) : null;
            bool parentActive = parentTr == null || parentTr.m_GameObject.ActiveInHierarchyNoThrow;
            var cache = new PrefabUtility.PrefabHierarchyCache();
            return SerializeGameObjectNode(
                go, depth, maxDepth, includeComponents, parentPath, ResolveSceneLabel(scene),
                parentActive, go.m_Transform.GetSiblingIndex(), CaptureLayerNames(), cache);
        }

        static JsonObject SerializeGameObjectNode(
            GameObject go,
            int depth,
            int maxDepth,
            bool includeComponents,
            string parentPath,
            string sceneLabel,
            bool parentActiveInHierarchy,
            int siblingIndex,
            string[] layerNames,
            PrefabUtility.PrefabHierarchyCache prefabCache)
        {
            string name = go.m_Name ?? "";
            string path = parentPath == null ? name : string.Concat(parentPath, "/", name);
            bool activeInHierarchy = parentActiveInHierarchy && !go.m_IsPrefabAsset && go.m_IsActive && !go.m_AwaitingSceneAwake;
            var node = SerializeGameObjectSummary(go, includeComponents, path, sceneLabel, activeInHierarchy, siblingIndex, layerNames, prefabCache);
            var children = new JsonArray();
            if (depth < maxDepth)
            {
                for (int i = 0; i < go.m_Transform.m_Children.Count; i++)
                {
                    var childGo = go.m_Transform.m_Children[i].m_GameObject;
                    if (childGo == null || childGo.m_Destroyed) continue;
                    children.Add(SerializeGameObjectNode(
                        childGo, depth + 1, maxDepth, includeComponents, path, sceneLabel,
                        activeInHierarchy, i, layerNames, prefabCache));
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
