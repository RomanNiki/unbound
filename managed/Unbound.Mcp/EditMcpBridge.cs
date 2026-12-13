using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    /// <summary>
    /// Main-thread managed command bridge for <c>unbound edit</c>'s Rust-hosted MCP server.
    /// Invoked via <c>Unbound.Host.Entry.Call("mcp-exec", ...)</c> and <c>"mcp-status"</c>
    /// deterministically on the engine's main frame loop.
    /// </summary>
    internal static partial class EditMcpBridge
    {
        internal sealed class McpError : Exception
        {
            internal readonly string Code;
            internal readonly JsonNode Details;

            internal McpError(string code, string message, JsonNode details = null)
                : base(message)
            {
                Code = code;
                Details = details;
            }
        }

        static readonly JsonSerializerOptions s_JsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false,
        };

        /// <summary>Executes one MCP tool call encoded as UTF-8 JSON <c>{"tool": "...", "arguments": {...}}</c>.
        /// Never throws out to native callers; all failures become structured JSON errors.</summary>
        internal static string Execute(ReadOnlySpan<byte> body)
        {
            string tool = "";
            try
            {
                using var doc = JsonDocument.Parse(body.ToArray());
                var root = doc.RootElement;
                tool = root.TryGetProperty("tool", out var t) && t.ValueKind == JsonValueKind.String
                    ? t.GetString() ?? ""
                    : "";
                var args = root.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object
                    ? a
                    : default;

                if (string.IsNullOrEmpty(tool))
                    return ErrorJson("invalid_argument", "Missing required 'tool' name.");

                if (tool == "screenshot")
                    return HandleScreenshotResponse(args);

                if (tool == "scene_hierarchy")
                    return HandleSceneHierarchyResponse(args);

                JsonNode result = Dispatch(tool, args);
                var envelope = new JsonObject
                {
                    ["ok"] = true,
                    ["result"] = result ?? new JsonObject(),
                };
                return envelope.ToJsonString(s_JsonOptions);
            }
            catch (McpError err)
            {
                return ErrorJson(err.Code, err.Message, null, err.Details);
            }
            catch (TargetInvocationException tie) when (tie.InnerException != null)
            {
                return ErrorJson("exception", tie.InnerException.Message, tie.InnerException.ToString());
            }
            catch (Exception ex)
            {
                return ErrorJson("exception", $"Tool '{tool}' failed: {ex.Message}", ex.ToString());
            }
        }

        static string ErrorJson(string code, string message, string stackTrace = null, JsonNode details = null)
        {
            var err = new JsonObject
            {
                ["code"] = code,
                ["message"] = message ?? "",
                ["phase"] = CurrentPhaseName(),
            };
            if (!string.IsNullOrEmpty(stackTrace)) err["stackTrace"] = stackTrace;
            if (details != null) err["details"] = details;
            var envelope = new JsonObject
            {
                ["ok"] = false,
                ["error"] = err,
            };
            return envelope.ToJsonString(s_JsonOptions);
        }

        static string CurrentPhaseName()
        {
            if (EditorSession.IsEnteringPlayMode) return "EnteringPlay";
            if (EditorSession.IsPlaying)
                return EditorApplication.isPaused ? "Paused" : "Play";
            return "Edit";
        }

        internal static string StatusJson()
        {
            try
            {
                var status = BuildStatusNode();
                return status.ToJsonString(s_JsonOptions);
            }
            catch (Exception ex)
            {
                return new JsonObject
                {
                    ["error"] = ex.Message,
                    ["phase"] = CurrentPhaseName(),
                }.ToJsonString(s_JsonOptions);
            }
        }

        internal static JsonObject BuildStatusNode()
        {
            var scenes = new JsonArray();
            var activeScene = SceneRegistry.Active;
            foreach (var s in SceneRegistry.Loaded)
            {
                if (s == null || SceneRegistry.IsDontDestroyOnLoad(s)) continue;
                scenes.Add(new JsonObject
                {
                    ["handle"] = s.Handle.Value,
                    ["name"] = s.Name ?? "",
                    ["path"] = s.Path ?? "",
                    ["buildIndex"] = s.BuildIndex,
                    ["isLoaded"] = s.IsLoaded,
                    ["isDirty"] = s.IsDirty,
                    ["isActive"] = ReferenceEquals(s, activeScene),
                    ["rootCount"] = s.Roots.Count,
                });
            }

            var undoNames = new List<string>();
            var redoNames = new List<string>();
            Undo.GetRecords(undoNames, redoNames);
            var undoObj = new JsonObject
            {
                ["canUndo"] = Undo.HasUndo(),
                ["canRedo"] = Undo.HasRedo(),
                ["currentGroup"] = Undo.GetCurrentGroup(),
                ["undoCount"] = undoNames.Count,
                ["redoCount"] = redoNames.Count,
                ["latestUndo"] = undoNames.Count > 0 ? undoNames[undoNames.Count - 1] : null,
                ["latestRedo"] = redoNames.Count > 0 ? redoNames[redoNames.Count - 1] : null,
            };

            var selectedIds = new JsonArray();
            var rawSel = Selection.CurrentIdsSpan;
            for (int i = 0; i < rawSel.Length; i++)
            {
                if (ObjectRegistry.FindById(rawSel[i]) is GameObject selGo && !selGo.m_Destroyed)
                    selectedIds.Add(MakeHandle(selGo));
            }
            var activeSel = Selection.activeGameObject;

            return new JsonObject
            {
                ["phase"] = CurrentPhaseName(),
                ["isPlaying"] = EditorSession.IsPlaying,
                ["isPaused"] = EditorApplication.isPaused,
                ["sessionGeneration"] = EditorSession.SessionGeneration,
                ["openScenes"] = scenes,
                ["undo"] = undoObj,
                ["editorCamera"] = BuildEditorCameraNode(),
                ["selectedIds"] = selectedIds,
                ["activeSelectionId"] = (activeSel != null && !activeSel.m_Destroyed) ? MakeHandle(activeSel) : null,
                ["editorTool"] = EditModeView.CurrentToolName(),
                ["pivotSpace"] = EditModeView.CurrentPivotSpaceName(),
                ["openPrefabStages"] = s_PrefabEditSessions.Count,
            };
        }

        static JsonNode Dispatch(string tool, JsonElement args) => tool switch
        {
            // Section 2 — Session Lifecycle & Play Mode
            "session_close" => HandleSessionClose(args),
            "play_enter" => HandlePlayEnter(args),
            "play_stop" => HandlePlayStop(args),
            "play_pause" => HandlePlayPause(args),
            "play_resume" => HandlePlayResume(args),
            "play_step" => HandlePlayStep(args),

            // Section 3 — Scenes
            "scene_new" => HandleSceneNew(args),
            "scene_open" => HandleSceneOpen(args),
            "scene_close" => HandleSceneClose(args),
            "scene_set_active" => HandleSceneSetActive(args),
            "scene_save" => HandleSceneSave(args),
            "scene_save_as" => HandleSceneSaveAs(args),
            "scene_save_all" => HandleSceneSaveAll(args),
            "scene_hierarchy" => HandleSceneHierarchy(args),
            "scene_find" => HandleSceneFind(args),

            // Section 4 — GameObjects, Transforms, Components, Properties, Undo
            "gameobject_create" => HandleGameObjectCreate(args),
            "gameobject_duplicate" => HandleGameObjectDuplicate(args),
            "gameobject_delete" => HandleGameObjectDelete(args),
            "gameobject_modify" => HandleGameObjectModify(args),
            "transform_get" => HandleTransformGet(args),
            "transform_set" => HandleTransformSet(args),
            "component_add" => HandleComponentAdd(args),
            "component_remove" => HandleComponentRemove(args),
            "component_set_enabled" => HandleComponentSetEnabled(args),
            "component_reorder" => HandleComponentReorder(args),
            "property_get" => HandlePropertyGet(args),
            "property_set" => HandlePropertySet(args),
            "undo_begin_group" => HandleUndoBeginGroup(args),
            "undo_end_group" => HandleUndoEndGroup(args),
            "undo" => HandleUndo(args),
            "redo" => HandleRedo(args),

            // Section 5 — Prefabs
            "prefab_instantiate" => HandlePrefabInstantiate(args),
            "prefab_overrides_get" => HandlePrefabOverridesGet(args),
            "prefab_override_apply" => HandlePrefabOverrideApply(args),
            "prefab_override_revert" => HandlePrefabOverrideRevert(args),
            "prefab_create" => HandlePrefabCreate(args),
            "prefab_unpack" => HandlePrefabUnpack(args),
            "prefab_edit_open" => HandlePrefabEditOpen(args),
            "prefab_edit_save" => HandlePrefabEditSave(args),
            "prefab_edit_close" => HandlePrefabEditClose(args),

            // Section 6 — Assets & Settings
            "asset_list" => HandleAssetList(args),
            "asset_find" => HandleAssetFind(args),
            "asset_info" => HandleAssetInfo(args),
            "asset_create" => HandleAssetCreate(args),
            "asset_copy" => HandleAssetCopy(args),
            "asset_move" => HandleAssetMove(args),
            "asset_delete" => HandleAssetDelete(args),
            "asset_property_get" => HandleAssetPropertyGet(args),
            "asset_property_set" => HandleAssetPropertySet(args),
            "importer_get" => HandleImporterGet(args),
            "importer_set" => HandleImporterSet(args),
            "asset_refresh" => HandleAssetRefresh(args),
            "asset_reimport" => HandleAssetReimport(args),
            "project_settings_get" => HandleProjectSettingsGet(args),
            "project_settings_set" => HandleProjectSettingsSet(args),

            // Section 7 & 8 — Camera, Selection, Tool, Menus, Editor Invoke, Wait Probe
            "editor_camera_get" => HandleEditorCameraGet(args),
            "editor_camera_set" => HandleEditorCameraSet(args),
            "editor_camera_focus" => HandleEditorCameraFocus(args),
            "editor_selection_get" => HandleEditorSelectionGet(args),
            "editor_selection_set" => HandleEditorSelectionSet(args),
            "editor_tool_set" => HandleEditorToolSet(args),
            "menu_list" => HandleMenuList(args),
            "menu_execute" => HandleMenuExecute(args),
            "editor_invoke" => HandleEditorInvoke(args),
            "_wait_for_probe" => HandleWaitForProbe(args),

            // Section 9 — Introspection, Spatial Reasoning & Runtime Telemetry
            "type_inspect" => HandleTypeInspect(args),
            "shader_properties_list" => HandleShaderPropertiesList(args),
            "bounds_get" => HandleBoundsGet(args),
            "scene_raycast" => HandleSceneRaycast(args),
            "runtime_stats" => HandleRuntimeStats(args),

            // Section 10 — AnimationClip & AnimatorController Authoring
            "animation_clip_get" => HandleAnimationClipGet(args),
            "animation_clip_set_curve" => HandleAnimationClipSetCurve(args),
            "animator_controller_create" => HandleAnimatorControllerCreate(args),
            "animator_controller_inspect" => HandleAnimatorControllerInspect(args),
            "animator_controller_edit" => HandleAnimatorControllerEdit(args),

            // Section 11 — Batch Execution
            "batch_execute" => HandleBatchExecute(args),

            // Section 12 — uGUI / Canvas & RectTransform Authoring
            "ui_create" => HandleUiCreate(args),
            "rect_transform_get" => HandleRectTransformGet(args),
            "rect_transform_set" => HandleRectTransformSet(args),

            // Section 13 — Scene Lighting & RenderSettings
            "render_settings_get" => HandleRenderSettingsGet(args),
            "render_settings_set" => HandleRenderSettingsSet(args),

            // Section 14 — 2D Sprite Slicing & Tilemap Authoring
            "sprite_slice_set" => HandleSpriteSliceSet(args),
            "tilemap_create" => HandleTilemapCreate(args),
            "tilemap_set_tiles" => HandleTilemapSetTiles(args),
            "tilemap_get_tiles" => HandleTilemapGetTiles(args),

            // Section 15 — ParticleSystem Authoring & Edit-Mode Preview
            "particle_system_get" => HandleParticleSystemGet(args),
            "particle_system_set" => HandleParticleSystemSet(args),
            "particle_system_preview" => HandleParticleSystemPreview(args),

            // Section 16 — Physics & Physics2D Settings + Layer Collision Matrices
            "physics_settings_get" => HandlePhysicsSettingsGet(args),
            "physics_settings_set" => HandlePhysicsSettingsSet(args),

            // Section 17 — Package & Assembly Definition Inspection / Authoring
            "packages_list" => HandlePackagesList(args),
            "asmdef_list" => HandleAsmdefList(args),
            "asmdef_create" => HandleAsmdefCreate(args),

            // Section 18 — Dedicated Tags/Layers, Build, Quality & Player Settings
            "tags_layers_get" => HandleTagsLayersGet(args),
            "tags_layers_set" => HandleTagsLayersSet(args),
            "build_settings_get" => HandleBuildSettingsGet(args),
            "build_settings_set" => HandleBuildSettingsSet(args),
            "quality_settings_get" => HandleQualitySettingsGet(args),
            "quality_settings_set" => HandleQualitySettingsSet(args),
            "player_settings_get" => HandlePlayerSettingsGet(args),
            "player_settings_set" => HandlePlayerSettingsSet(args),

            // Section 19 — Audio Authoring & Inspection
            "audio_source_get" => HandleAudioSourceGet(args),
            "audio_source_set" => HandleAudioSourceSet(args),
            "audio_import_get" => HandleAudioImportGet(args),
            "audio_import_set" => HandleAudioImportSet(args),

            // Section 20 — Scene Validation & Asset Dependency Diagnostics
            "scene_validate" => HandleSceneValidate(args),
            "asset_dependencies" => HandleAssetDependencies(args),

            // Section 21 — NavMesh & Navigation
            "navmesh_bake" => HandleNavMeshBake(args),
            "navmesh_clear" => HandleNavMeshClear(args),
            "navmesh_settings_get" => HandleNavMeshSettingsGet(args),
            "navmesh_settings_set" => HandleNavMeshSettingsSet(args),
            "navmesh_query" => HandleNavMeshQuery(args),

            // Section 22 — ScriptableObject Asset CRUD
            "scriptable_object_create" => HandleScriptableObjectCreate(args),
            "scriptable_object_get" => HandleScriptableObjectGet(args),
            "scriptable_object_set" => HandleScriptableObjectSet(args),

            // Section 23 — Material & Shader Authoring
            "material_create" => HandleMaterialCreate(args),
            "material_get" => HandleMaterialGet(args),
            "material_set" => HandleMaterialSet(args),
            "shader_list" => HandleShaderList(args),

            // Section 24 — Camera & Light Inspection/Configuration + Undo/Redo Control
            "light_configure" => HandleLightConfigure(args),
            "camera_configure" => HandleCameraConfigure(args),
            "undo_redo" => HandleUndoRedo(args),
            "undo_history_get" => HandleUndoHistoryGet(args),

            // Section 25 — Terrain Authoring
            "terrain_create" => HandleTerrainCreate(args),
            "terrain_heights_get" => HandleTerrainHeightsGet(args),
            "terrain_heights_set" => HandleTerrainHeightsSet(args),
            "terrain_layers_set" => HandleTerrainLayersSet(args),

            // Section 26 — Physics & Colliders Authoring
            "collider_configure" => HandleColliderConfigure(args),
            "rigidbody_configure" => HandleRigidbodyConfigure(args),
            "physics_material_create" => HandlePhysicsMaterialCreate(args),

            // Section 27 — Asset, Scene, Mesh & Texture Diagnostics
            "scene_dependencies" => HandleSceneDependencies(args),
            "asset_references_find" => HandleAssetReferencesFind(args),
            "mesh_info" => HandleMeshInfo(args),
            "texture_info" => HandleTextureInfo(args),

            // Section 28 — C# Script, Component & SpriteAtlas Authoring
            "script_create" => HandleScriptCreate(args),
            "component_copy_values" => HandleComponentCopyValues(args),
            "sprite_atlas_create" => HandleSpriteAtlasCreate(args),
            "sprite_atlas_configure" => HandleSpriteAtlasConfigure(args),

            // Native Editor Custom GUI Streaming
            "_editor_gui_inspector" => HandleEditorGuiInspector(args),
            "_editor_gui_windows" => HandleEditorGuiWindows(args),
            "_editor_gui_window_render" => HandleEditorGuiWindowRender(args),
            "_editor_gui_window_close" => HandleEditorGuiWindowClose(args),

            _ => throw new McpError("unknown_tool", $"Unknown managed MCP tool '{tool}'."),
        };

        // ── Object handle encoding & generation validation ────────────────────────────────────

        internal static string MakeHandle(Object obj)
        {
            if (obj == null || obj.m_Destroyed) return null;
            string prefix = obj is GameObject ? "go" : obj is Component ? "comp" : "obj";
            return $"{prefix}:{EditorSession.SessionGeneration}:{obj.GetInstanceID()}";
        }

        internal static string TryGlobalIdString(Object obj)
        {
            if (obj == null || obj.m_Destroyed) return null;
            try
            {
                var gid = GlobalObjectId.GetGlobalObjectIdSlow(obj);
                if (gid.identifierType == 0) return null;
                return gid.ToString();
            }
            catch { return null; }
        }

        internal static Object RequireObject(string handle, string paramName = "id")
        {
            if (string.IsNullOrWhiteSpace(handle))
                throw new McpError("invalid_argument", $"Missing required parameter '{paramName}'.");

            if (handle.StartsWith("GlobalObjectId_V1-", StringComparison.Ordinal))
            {
                if (!GlobalObjectId.TryParse(handle, out var gid))
                    throw new McpError("invalid_argument", $"Invalid GlobalObjectId '{handle}'.");
                var resolved = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(gid);
                if (resolved == null || resolved.m_Destroyed)
                    throw new McpError("stale_object_handle", $"Object for GlobalObjectId '{handle}' does not exist or was destroyed.");
                return resolved;
            }

            string expectedPrefix = null;
            int instanceId;
            var parts = handle.Split(':');
            if (parts.Length == 3 && (parts[0] == "go" || parts[0] == "comp" || parts[0] == "obj"))
            {
                expectedPrefix = parts[0];
                if (!long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long gen))
                    throw new McpError("invalid_argument", $"Invalid generation in handle '{handle}'.");
                if (gen != EditorSession.SessionGeneration)
                {
                    throw new McpError(
                        "stale_object_handle",
                        $"Object handle '{handle}' belongs to session generation {gen}, but current generation is {EditorSession.SessionGeneration}. Re-query scene_hierarchy or scene_find to get fresh handles.");
                }
                if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out instanceId))
                    throw new McpError("invalid_argument", $"Invalid instance ID in handle '{handle}'.");
            }
            else if (int.TryParse(handle, NumberStyles.Integer, CultureInfo.InvariantCulture, out instanceId))
            {
                // Raw instance ID accepted for convenience.
            }
            else
            {
                throw new McpError("invalid_argument", $"Malformed object handle '{handle}'.");
            }

            var obj = ObjectRegistry.FindById(instanceId);
            if (obj == null || obj.m_Destroyed)
                throw new McpError("stale_object_handle", $"Object '{handle}' no longer exists (destroyed, unloaded, or closed).");

            if (obj is GameObject goCheck && !IsObjectInLiveScene(goCheck))
                throw new McpError("stale_object_handle", $"GameObject '{handle}' belongs to a closed or unloaded scene.");
            if (obj is Component compCheck && (compCheck.m_GameObject == null || compCheck.m_GameObject.m_Destroyed || !IsObjectInLiveScene(compCheck.m_GameObject)))
                throw new McpError("stale_object_handle", $"Component '{handle}' belongs to a destroyed object or closed scene.");

            if (expectedPrefix == "go" && obj is not GameObject)
                throw new McpError("type_mismatch", $"Handle '{handle}' expected a GameObject but resolved to {obj.GetType().Name}.");
            if (expectedPrefix == "comp" && obj is not Component)
                throw new McpError("type_mismatch", $"Handle '{handle}' expected a Component but resolved to {obj.GetType().Name}.");

            return obj;
        }

        static bool IsObjectInLiveScene(GameObject go)
        {
            if (go == null || go.m_Destroyed) return false;
            if (go.m_IsPrefabAsset) return true;
            var scene = SceneRegistry.Get(go.m_Scene);
            if (scene == null) return false;
            if (scene.IsPreview) return scene.IsLoaded;
            if (SceneRegistry.IsDontDestroyOnLoad(scene)) return true;
            return scene.IsLoaded && SceneRegistry.Loaded.Contains(scene);
        }

        internal static GameObject RequireGameObject(string handle, string paramName = "id")
        {
            var obj = RequireObject(handle, paramName);
            if (obj is GameObject go) return go;
            if (obj is Component c && c.gameObject != null) return c.gameObject;
            throw new McpError("type_mismatch", $"Handle '{handle}' is a {obj.GetType().Name}, not a GameObject.");
        }

        internal static Component RequireComponent(string handle, string paramName = "id")
        {
            var obj = RequireObject(handle, paramName);
            if (obj is Component c) return c;
            throw new McpError("type_mismatch", $"Handle '{handle}' is a {obj.GetType().Name}, not a Component.");
        }

        internal static SceneData ResolveScene(string sceneArg, bool requireLoaded = true)
        {
            if (string.IsNullOrWhiteSpace(sceneArg))
            {
                var active = SceneRegistry.Active ?? SceneRegistry.EnsureActive();
                if (requireLoaded && !active.IsLoaded)
                    throw new McpError("not_found", "Active scene is not loaded.");
                return active;
            }
            if (sceneArg.StartsWith("handle:", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(sceneArg.Substring(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int handleVal))
            {
                var byHandle = SceneRegistry.Get(new SceneHandle(handleVal));
                if (byHandle != null && !SceneRegistry.IsDontDestroyOnLoad(byHandle))
                {
                    if (requireLoaded && !byHandle.IsLoaded)
                        throw new McpError("not_found", $"Scene handle {handleVal} is not loaded.");
                    return byHandle;
                }
            }
            if (int.TryParse(sceneArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx))
            {
                var nonDdol = SceneRegistry.Loaded.Where(s => s != null && !SceneRegistry.IsDontDestroyOnLoad(s)).ToList();
                if (idx >= 0 && idx < nonDdol.Count)
                {
                    if (requireLoaded && !nonDdol[idx].IsLoaded)
                        throw new McpError("not_found", $"Scene at index {idx} is not loaded.");
                    return nonDdol[idx];
                }
            }
            string normalized = sceneArg.Replace('\\', '/');
            foreach (var s in SceneRegistry.Loaded)
            {
                if (s == null || SceneRegistry.IsDontDestroyOnLoad(s)) continue;
                if (string.Equals(s.Path, normalized, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(s.Name, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    if (requireLoaded && !s.IsLoaded)
                        throw new McpError("not_found", $"Scene '{sceneArg}' is not loaded.");
                    return s;
                }
            }
            throw new McpError("not_found", $"Open scene '{sceneArg}' not found.");
        }

        internal static void MarkObjectSceneDirty(Object obj)
        {
            if (obj == null || obj.m_Destroyed) return;
            GameObject go = obj as GameObject ?? (obj as Component)?.m_GameObject;
            var scene = go != null ? SceneRegistry.Get(go.m_Scene) : null;
            if (scene != null && !scene.IsPreview && !EditorSession.IsPlaying)
                EditorSceneManager.Dirty(scene);
            EditorUtility.SetDirty(obj);
        }

        internal static string HierarchyPath(Transform t)
        {
            if (t == null) return "";
            var parts = new Stack<string>();
            for (var cur = t; cur != null; cur = cur.parent)
                parts.Push(cur.gameObject != null ? cur.gameObject.name : "");
            return string.Join("/", parts);
        }

        internal static Type ResolveType(string typeName, Type requiredBase = null)
        {
            if (string.IsNullOrWhiteSpace(typeName))
                throw new McpError("invalid_argument", "Type name must not be empty.");

            var direct = GameDomain.ResolveType(typeName);
            if (direct != null && (requiredBase == null || requiredBase.IsAssignableFrom(direct)))
                return direct;

            // Search UnityEngine.CoreModule and all loaded game assemblies by full name first, then short name.
            var candidates = new List<Type>();
            void Scan(Assembly asm)
            {
                if (asm == null) return;
                foreach (var t in GameDomain.SafeTypes(asm))
                {
                    if (t == null) continue;
                    if (requiredBase != null && !requiredBase.IsAssignableFrom(t)) continue;
                    if (string.Equals(t.FullName, typeName, StringComparison.Ordinal)
                        || string.Equals(t.Name, typeName, StringComparison.Ordinal))
                        candidates.Add(t);
                }
            }

            Scan(typeof(GameObject).Assembly);
            Scan(typeof(Editor).Assembly);
            foreach (var asm in GameDomain.Assemblies()) Scan(asm);

            if (candidates.Count == 0)
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(asm) != System.Runtime.Loader.AssemblyLoadContext.Default)
                        continue;
                    var asmName = asm.GetName().Name ?? "";
                    if (asmName.StartsWith("System", StringComparison.Ordinal)
                        || asmName.StartsWith("Microsoft", StringComparison.Ordinal)
                        || asmName == "mscorlib"
                        || asmName == "netstandard")
                        continue;
                    Scan(asm);
                }
            }

            if (candidates.Count == 0)
            {
                // Case-insensitive fallback on short/full names.
                void ScanCI(Assembly asm)
                {
                    if (asm == null) return;
                    foreach (var t in GameDomain.SafeTypes(asm))
                    {
                        if (t == null) continue;
                        if (requiredBase != null && !requiredBase.IsAssignableFrom(t)) continue;
                        if (string.Equals(t.FullName, typeName, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase))
                            candidates.Add(t);
                    }
                }
                ScanCI(typeof(GameObject).Assembly);
                ScanCI(typeof(Editor).Assembly);
                foreach (var asm in GameDomain.Assemblies()) ScanCI(asm);
                if (candidates.Count == 0)
                {
                    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(asm) != System.Runtime.Loader.AssemblyLoadContext.Default)
                            continue;
                        var asmName = asm.GetName().Name ?? "";
                        if (asmName.StartsWith("System", StringComparison.Ordinal)
                            || asmName.StartsWith("Microsoft", StringComparison.Ordinal)
                            || asmName == "mscorlib"
                            || asmName == "netstandard")
                            continue;
                        ScanCI(asm);
                    }
                }
            }

            var exactFull = candidates.FirstOrDefault(t => string.Equals(t.FullName, typeName, StringComparison.OrdinalIgnoreCase));
            if (exactFull != null) return exactFull;
            var unityNs = candidates.FirstOrDefault(t => t.Namespace == "UnityEngine" || t.Namespace == "UnityEditor");
            if (unityNs != null) return unityNs;
            if (candidates.Count > 0) return candidates[0];

            throw new McpError("not_found", $"Type '{typeName}' could not be resolved.");
        }

        // ── JSON Argument Helpers ─────────────────────────────────────────────────────────────

        internal static bool HasProp(JsonElement obj, string name) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Undefined;

        internal static bool TryProp(JsonElement obj, string name, out JsonElement val)
        {
            if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out val) && val.ValueKind != JsonValueKind.Undefined)
                return true;
            val = default;
            return false;
        }

        internal static string GetString(JsonElement obj, string name, string fallback = null)
        {
            if (!TryProp(obj, name, out var v) || v.ValueKind == JsonValueKind.Null) return fallback;
            if (v.ValueKind != JsonValueKind.String)
                throw new McpError("invalid_argument", $"Parameter '{name}' must be a string.");
            return v.GetString();
        }

        internal static string RequireString(JsonElement obj, string name)
        {
            var s = GetString(obj, name);
            if (string.IsNullOrEmpty(s))
                throw new McpError("invalid_argument", $"Missing required string parameter '{name}'.");
            return s;
        }

        internal static bool? GetBool(JsonElement obj, string name)
        {
            if (!TryProp(obj, name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
            throw new McpError("invalid_argument", $"Parameter '{name}' must be a boolean.");
        }

        internal static int? GetInt(JsonElement obj, string name)
        {
            if (!TryProp(obj, name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out int n))
                throw new McpError("invalid_argument", $"Parameter '{name}' must be an integer.");
            return n;
        }

        internal static float? GetFloat(JsonElement obj, string name)
        {
            if (!TryProp(obj, name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetSingle(out float f) || !float.IsFinite(f))
                throw new McpError("invalid_argument", $"Parameter '{name}' must be a finite number.");
            return f;
        }

        internal static bool TryGetVector2Or3(JsonElement obj, string name, out Vector3 value)
        {
            value = Vector3.zero;
            if (!TryProp(obj, name, out var v) || v.ValueKind == JsonValueKind.Null) return false;
            if (v.ValueKind == JsonValueKind.Array)
            {
                int len = v.GetArrayLength();
                if (len == 2)
                {
                    value = new Vector3(ReadFloat(v[0], name), ReadFloat(v[1], name), 0f);
                    return true;
                }
                if (len == 3)
                {
                    value = new Vector3(ReadFloat(v[0], name), ReadFloat(v[1], name), ReadFloat(v[2], name));
                    return true;
                }
                throw new McpError("type_mismatch", $"'{name}' array must have 2 or 3 numbers.");
            }
            if (v.ValueKind == JsonValueKind.Object)
            {
                value = new Vector3(GetFloat(v, "x") ?? 0f, GetFloat(v, "y") ?? 0f, GetFloat(v, "z") ?? 0f);
                return true;
            }
            throw new McpError("type_mismatch", $"'{name}' must be [x, y], [x, y, z], or {{x, y, z?}}.");
        }

        internal static Vector2? GetVector2(JsonElement obj, string name)
        {
            if (!TryProp(obj, name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
            return ParseVector2(v, name);
        }

        internal static Vector3? GetVector3(JsonElement obj, string name)
        {
            if (!TryProp(obj, name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
            return ParseVector3(v, name);
        }

        internal static Vector4? GetVector4(JsonElement obj, string name)
        {
            if (!TryProp(obj, name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
            return ParseVector4(v, name);
        }

        internal static Quaternion? GetQuaternion(JsonElement obj, string name)
        {
            if (!TryProp(obj, name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
            return ParseQuaternion(v, name);
        }

        internal static Color? GetColor(JsonElement obj, string name)
        {
            if (!TryProp(obj, name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
            return ParseColor(v, name);
        }

        internal static Vector2 ParseVector2(JsonElement v, string label)
        {
            if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == 2)
                return new Vector2(ReadFloat(v[0], label), ReadFloat(v[1], label));
            if (v.ValueKind == JsonValueKind.Object)
                return new Vector2(GetFloat(v, "x") ?? 0f, GetFloat(v, "y") ?? 0f);
            throw new McpError("type_mismatch", $"'{label}' must be [x, y] or {{x, y}}.");
        }

        internal static Vector3 ParseVector3(JsonElement v, string label)
        {
            if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == 3)
                return new Vector3(ReadFloat(v[0], label), ReadFloat(v[1], label), ReadFloat(v[2], label));
            if (v.ValueKind == JsonValueKind.Object)
                return new Vector3(GetFloat(v, "x") ?? 0f, GetFloat(v, "y") ?? 0f, GetFloat(v, "z") ?? 0f);
            throw new McpError("type_mismatch", $"'{label}' must be [x, y, z] or {{x, y, z}}.");
        }

        internal static Vector4 ParseVector4(JsonElement v, string label)
        {
            if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == 4)
                return new Vector4(ReadFloat(v[0], label), ReadFloat(v[1], label), ReadFloat(v[2], label), ReadFloat(v[3], label));
            if (v.ValueKind == JsonValueKind.Object)
                return new Vector4(GetFloat(v, "x") ?? 0f, GetFloat(v, "y") ?? 0f, GetFloat(v, "z") ?? 0f, GetFloat(v, "w") ?? 0f);
            throw new McpError("type_mismatch", $"'{label}' must be [x, y, z, w] or {{x, y, z, w}}.");
        }

        internal static Quaternion ParseQuaternion(JsonElement v, string label)
        {
            if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == 4)
                return new Quaternion(ReadFloat(v[0], label), ReadFloat(v[1], label), ReadFloat(v[2], label), ReadFloat(v[3], label));
            if (v.ValueKind == JsonValueKind.Object)
                return new Quaternion(GetFloat(v, "x") ?? 0f, GetFloat(v, "y") ?? 0f, GetFloat(v, "z") ?? 0f, GetFloat(v, "w") ?? 1f);
            throw new McpError("type_mismatch", $"'{label}' must be [x, y, z, w] or {{x, y, z, w}}.");
        }

        internal static Color ParseColor(JsonElement v, string label)
        {
            if (v.ValueKind == JsonValueKind.Array && (v.GetArrayLength() == 3 || v.GetArrayLength() == 4))
                return new Color(ReadFloat(v[0], label), ReadFloat(v[1], label), ReadFloat(v[2], label), v.GetArrayLength() == 4 ? ReadFloat(v[3], label) : 1f);
            if (v.ValueKind == JsonValueKind.Object)
                return new Color(GetFloat(v, "r") ?? 0f, GetFloat(v, "g") ?? 0f, GetFloat(v, "b") ?? 0f, GetFloat(v, "a") ?? 1f);
            if (v.ValueKind == JsonValueKind.String && ColorUtility.TryParseHtmlString(v.GetString(), out var html))
                return html;
            throw new McpError("type_mismatch", $"'{label}' must be [r, g, b, a?], {{r, g, b, a?}}, or '#RRGGBB[AA]'.");
        }

        internal static float ReadFloat(JsonElement el, string label)
        {
            if (el.ValueKind != JsonValueKind.Number || !el.TryGetSingle(out float f) || !float.IsFinite(f))
                throw new McpError("type_mismatch", $"Expected finite numeric value in '{label}'.");
            return f;
        }

        internal static float SafeFiniteFloat(float v) => float.IsFinite(v) ? v : 0f;

        internal static int ReadInt(JsonElement el, string label)
        {
            if (el.ValueKind != JsonValueKind.Number || !el.TryGetInt32(out int n))
                throw new McpError("type_mismatch", $"Expected integer value in '{label}'.");
            return n;
        }

        internal static JsonArray ToJson(Vector2 v) => new JsonArray { v.x, v.y };
        internal static JsonArray ToJson(Vector3 v) => new JsonArray { v.x, v.y, v.z };
        internal static JsonArray ToJson(Vector4 v) => new JsonArray { v.x, v.y, v.z, v.w };
        internal static JsonArray ToJson(Vector2Int v) => new JsonArray { v.x, v.y };
        internal static JsonArray ToJson(Vector3Int v) => new JsonArray { v.x, v.y, v.z };
        internal static JsonArray ToJson(Quaternion q) => new JsonArray { q.x, q.y, q.z, q.w };
        internal static JsonArray ToJson(Color c) => new JsonArray { c.r, c.g, c.b, c.a };
        internal static JsonObject ToJson(Rect r) => new JsonObject { ["x"] = r.x, ["y"] = r.y, ["width"] = r.width, ["height"] = r.height };
        internal static JsonObject ToJson(RectInt r) => new JsonObject { ["x"] = r.x, ["y"] = r.y, ["width"] = r.width, ["height"] = r.height };
        internal static JsonObject ToJson(Bounds b) => new JsonObject { ["center"] = ToJson(b.center), ["size"] = ToJson(b.size) };
        internal static JsonObject ToJson(BoundsInt b) => new JsonObject { ["position"] = ToJson(b.position), ["size"] = ToJson(b.size) };

        internal static int ParseLayer(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int layerNum))
            {
                if (layerNum < 0 || layerNum > 31)
                    throw new McpError("invalid_argument", $"Layer index {layerNum} out of range 0..31.");
                return layerNum;
            }
            if (el.ValueKind == JsonValueKind.String)
            {
                var name = el.GetString() ?? "";
                int idx = LayerMask.NameToLayer(name);
                if (idx < 0)
                    throw new McpError("not_found", $"Layer '{name}' does not exist.");
                return idx;
            }
            throw new McpError("type_mismatch", "Layer must be an integer (0..31) or layer name string.");
        }
    }
}
