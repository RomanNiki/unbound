using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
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
        // ── Section 7: Editor Camera, Screenshots, Wait Probe ─────────────────────────────────

        internal static JsonObject BuildEditorCameraNode()
        {
            var cam = EditModeView.EnsureCamera();
            var t = cam.transform;
            return new JsonObject
            {
                ["position"] = ToJson(t.position),
                ["rotation"] = ToJson(t.rotation),
                ["eulerAngles"] = ToJson(t.eulerAngles),
                ["pivot"] = ToJson(EditModeView.Pivot),
                ["fov"] = cam.fieldOfView,
                ["orthographic"] = cam.orthographic,
                ["orthographicSize"] = cam.orthographicSize,
                ["nearClip"] = cam.nearClipPlane,
                ["farClip"] = cam.farClipPlane,
                ["backgroundColor"] = ToJson(cam.backgroundColor),
                ["showGrid"] = EditModeView.ShowGrid,
                ["showSelectionWire"] = EditModeView.ShowSelectionWire,
                ["showColliders"] = EditModeView.ShowColliders,
                ["showMarkers"] = EditModeView.ShowMarkers,
                ["showGizmos"] = EditModeView.ShowGizmos,
                ["showSkybox"] = EditModeView.ShowSkybox,
                ["sceneLighting"] = EditModeView.SceneLighting,
                ["is2D"] = EditModeView.Is2DMode,
                ["shadingMode"] = EditModeView.ShadingMode,
                ["snapEnabled"] = EditModeView.SnapEnabled,
                ["moveSnap"] = EditModeView.MoveSnapStep,
                ["rotateSnap"] = EditModeView.RotateSnapStep,
                ["scaleSnap"] = EditModeView.ScaleSnapStep,
                ["tool"] = EditModeView.CurrentToolName(),
                ["pivotSpace"] = EditModeView.CurrentPivotSpaceName(),
                ["pivotMode"] = EditModeView.CurrentPivotModeName(),
                ["viewportMode"] = EditModeView.RenderGameViewInEditMode ? "game" : "scene",
                ["muteAudio"] = EditModeView.MuteAudio,
                ["gameViewGizmos"] = Gizmos.GameViewEnabled,
                ["gameViewDisplay"] = EditModeView.GameViewDisplay,
            };
        }

        static JsonNode HandleEditorCameraGet(JsonElement args) => BuildEditorCameraNode();

        static JsonNode HandleEditorCameraSet(JsonElement args)
        {
            var cam = EditModeView.EnsureCamera();
            var t = cam.transform;
            bool movedTransform = false;
            if (GetVector3(args, "position") is Vector3 pos) { t.position = pos; movedTransform = true; }
            if (GetQuaternion(args, "rotation") is Quaternion rot) { t.rotation = rot; movedTransform = true; }
            else if (GetVector3(args, "eulerAngles") is Vector3 euler) { t.eulerAngles = euler; movedTransform = true; }
            if (movedTransform) EditModeView.SyncFromCameraTransform();
            if (GetFloat(args, "fov") is float fov) cam.fieldOfView = Mathf.Clamp(fov, 1f, 179f);
            if (GetBool(args, "orthographic") is bool ortho) cam.orthographic = ortho;
            if (GetFloat(args, "orthographicSize") is float orthoSize && orthoSize > 0f) cam.orthographicSize = orthoSize;
            if (GetFloat(args, "nearClip") is float near && near > 0f) cam.nearClipPlane = near;
            if (GetFloat(args, "farClip") is float far && far > 0f) cam.farClipPlane = far;
            if (GetColor(args, "backgroundColor") is Color bg)
            {
                cam.backgroundColor = bg;
                cam.clearFlags = CameraClearFlags.SolidColor;
            }
            if (GetBool(args, "showGrid") is bool grid) EditModeView.ShowGrid = grid;
            if (GetBool(args, "showSelectionWire") is bool showSelectionWire) EditModeView.ShowSelectionWire = showSelectionWire;
            if (GetBool(args, "showColliders") is bool showColliders) EditModeView.ShowColliders = showColliders;
            if (GetBool(args, "showMarkers") is bool showMarkers) EditModeView.ShowMarkers = showMarkers;
            if (GetBool(args, "showGizmos") is bool gizmos) EditModeView.ShowGizmos = gizmos;
            if (GetBool(args, "showSkybox") is bool skybox) EditModeView.ShowSkybox = skybox;
            if (GetBool(args, "sceneLighting") is bool lighting) EditModeView.SceneLighting = lighting;
            if (GetBool(args, "is2D") is bool is2D) EditModeView.Is2DMode = is2D;
            if (GetInt(args, "shadingMode") is int shadingMode) EditModeView.ShadingMode = shadingMode;
            if (GetBool(args, "snapEnabled") is bool snapEnabled) EditModeView.SnapEnabled = snapEnabled;
            if (GetFloat(args, "moveSnap") is float moveSnap && moveSnap > 0f) EditModeView.MoveSnapStep = moveSnap;
            if (GetFloat(args, "rotateSnap") is float rotateSnap && rotateSnap > 0f) EditModeView.RotateSnapStep = rotateSnap;
            if (GetFloat(args, "scaleSnap") is float scaleSnap && scaleSnap > 0f) EditModeView.ScaleSnapStep = scaleSnap;
            if (GetBool(args, "renderBothViewports") is bool bothVp) EditModeView.RenderBothViewports = bothVp;
            if (GetBool(args, "renderSceneInPlayMode") is bool scenePlay) EditModeView.RenderSceneInPlayMode = scenePlay;
            if (GetBool(args, "nativeOverlayOwnsShortcuts") is bool ownsKeys) EditModeView.NativeOverlayOwnsShortcuts = ownsKeys;
            if (GetBool(args, "muteAudio") is bool muteAudio) EditModeView.MuteAudio = muteAudio;
            if (GetBool(args, "gameViewGizmos") is bool gvGizmos) Gizmos.GameViewEnabled = gvGizmos;
            if (GetInt(args, "gameViewDisplay") is int gvDisplay) EditModeView.GameViewDisplay = gvDisplay;
            if (GetString(args, "tool") is string toolName && !string.IsNullOrEmpty(toolName))
            {
                if (!EditModeView.SetToolByName(toolName))
                    throw new McpError("invalid_argument", $"Unknown editor tool '{toolName}'. Expected 'view', 'move', 'rotate', 'scale', 'rect', or 'transform'.");
            }
            if (GetString(args, "pivotSpace") is string spaceName && !string.IsNullOrEmpty(spaceName))
            {
                if (!EditModeView.SetPivotSpaceByName(spaceName))
                    throw new McpError("invalid_argument", $"Unknown pivotSpace '{spaceName}'. Expected 'local' or 'global'.");
            }
            if (GetString(args, "pivotMode") is string modeName && !string.IsNullOrEmpty(modeName))
            {
                if (!EditModeView.SetPivotModeByName(modeName))
                    throw new McpError("invalid_argument", $"Unknown pivotMode '{modeName}'. Expected 'pivot' or 'center'.");
            }
            if (GetString(args, "viewportMode") is string vpMode && !string.IsNullOrEmpty(vpMode))
            {
                switch (vpMode.Trim().ToLowerInvariant())
                {
                    case "scene":
                        EditModeView.RenderGameViewInEditMode = false;
                        break;
                    case "game":
                        EditModeView.RenderGameViewInEditMode = true;
                        break;
                    default:
                        throw new McpError("invalid_argument", $"Unknown viewportMode '{vpMode}'. Expected 'scene' or 'game'.");
                }
            }
            return BuildEditorCameraNode();
        }

        static JsonNode HandleEditorCameraFocus(JsonElement args)
        {
            GameObject target = null;
            if (GetString(args, "targetId") is string targetId && !string.IsNullOrEmpty(targetId))
                target = RequireGameObject(targetId, "targetId");
            Vector3? point = GetVector3(args, "point");
            float? distance = GetFloat(args, "distance");
            Vector3? euler = GetVector3(args, "eulerAngles");
            EditModeView.Focus(target, point, distance, euler);
            return BuildEditorCameraNode();
        }

        static JsonObject BuildEditorSelectionNode()
        {
            var selectedIds = new JsonArray();
            var items = new JsonArray();
            var rawIds = Selection.CurrentIdsSpan;
            for (int i = 0; i < rawIds.Length; i++)
            {
                if (ObjectRegistry.FindById(rawIds[i]) is GameObject go && !go.m_Destroyed)
                {
                    var handle = MakeHandle(go);
                    selectedIds.Add(handle);
                    items.Add(new JsonObject
                    {
                        ["id"] = handle,
                        ["name"] = go.name ?? "",
                        ["path"] = HierarchyPath(go.transform),
                        ["instanceId"] = go.GetInstanceID(),
                    });
                }
            }
            var active = Selection.activeGameObject;
            bool hasActive = active != null && !active.m_Destroyed;
            return new JsonObject
            {
                ["activeId"] = hasActive ? MakeHandle(active) : null,
                ["activeName"] = hasActive ? (active.name ?? "") : null,
                ["selectedIds"] = selectedIds,
                ["count"] = selectedIds.Count,
                ["items"] = items,
            };
        }

        static JsonNode HandleEditorSelectionGet(JsonElement args) => BuildEditorSelectionNode();

        static JsonNode HandleEditorSelectionSet(JsonElement args)
        {
            bool clear = GetBool(args, "clear") ?? false;
            if (clear)
            {
                Selection.objects = Array.Empty<Object>();
                return BuildEditorSelectionNode();
            }

            var resolved = new List<Object>();
            var seen = new HashSet<int>();

            if (TryProp(args, "ids", out var idsEl) && idsEl.ValueKind != JsonValueKind.Null)
            {
                if (idsEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "Parameter 'ids' must be an array of GameObject handles.");
                foreach (var item in idsEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        throw new McpError("type_mismatch", "Each element of 'ids' must be a string GameObject handle.");
                    var go = RequireGameObject(item.GetString(), "ids");
                    if (seen.Add(go.GetInstanceID()))
                        resolved.Add(go);
                }
            }

            if (GetString(args, "id") is string singleId && !string.IsNullOrEmpty(singleId))
            {
                var go = RequireGameObject(singleId, "id");
                if (seen.Add(go.GetInstanceID()))
                    resolved.Add(go);
            }

            GameObject activeGo = null;
            if (GetString(args, "activeId") is string activeId && !string.IsNullOrEmpty(activeId))
            {
                activeGo = RequireGameObject(activeId, "activeId");
                if (seen.Add(activeGo.GetInstanceID()))
                    resolved.Add(activeGo);
            }

            if (resolved.Count == 0)
            {
                Selection.objects = Array.Empty<Object>();
            }
            else if (resolved.Count == 1)
            {
                Selection.activeGameObject = (GameObject)resolved[0];
            }
            else
            {
                // Selection.objects marks index 0 as activeObject while preserving the full set.
                if (activeGo != null)
                {
                    int idx = resolved.IndexOf(activeGo);
                    if (idx > 0)
                    {
                        resolved.RemoveAt(idx);
                        resolved.Insert(0, activeGo);
                    }
                }
                Selection.objects = resolved.ToArray();
            }

            EditModeView.UpdatePivotFromSelection();
            return BuildEditorSelectionNode();
        }

        static JsonNode HandleEditorToolSet(JsonElement args)
        {
            if (GetString(args, "tool") is string toolName && !string.IsNullOrEmpty(toolName))
            {
                if (!EditModeView.SetToolByName(toolName))
                    throw new McpError("invalid_argument", $"Unknown editor tool '{toolName}'. Expected 'view', 'move', 'rotate', 'scale', 'rect', or 'transform'.");
            }
            if (GetString(args, "pivotSpace") is string spaceName && !string.IsNullOrEmpty(spaceName))
            {
                if (!EditModeView.SetPivotSpaceByName(spaceName))
                    throw new McpError("invalid_argument", $"Unknown pivotSpace '{spaceName}'. Expected 'local' or 'global'.");
            }
            if (GetBool(args, "showGrid") is bool grid) EditModeView.ShowGrid = grid;
            if (GetBool(args, "showGizmos") is bool gizmos) EditModeView.ShowGizmos = gizmos;
            return new JsonObject
            {
                ["tool"] = EditModeView.CurrentToolName(),
                ["pivotSpace"] = EditModeView.CurrentPivotSpaceName(),
                ["showGrid"] = EditModeView.ShowGrid,
                ["showGizmos"] = EditModeView.ShowGizmos,
            };
        }

        static string HandleScreenshotResponse(JsonElement args)
        {
            string source = GetString(args, "source");
            string cameraId = GetString(args, "cameraId");
            string cameraPath = GetString(args, "cameraPath");
            int width = GetInt(args, "width") ?? Math.Max(Screen.width, 640);
            int height = GetInt(args, "height") ?? Math.Max(Screen.height, 360);
            string savePath = GetString(args, "savePath");

            Camera explicitCam = null;
            if (!string.IsNullOrEmpty(cameraId))
            {
                source = "camera";
                var obj = RequireObject(cameraId, "cameraId");
                explicitCam = obj as Camera ?? (obj as GameObject)?.GetComponent<Camera>();
                if (explicitCam == null)
                    throw new McpError("not_found", $"No Camera component found for cameraId '{cameraId}'.");
            }
            else if (!string.IsNullOrEmpty(cameraPath))
            {
                source = "camera";
                explicitCam = FindCameraByPath(cameraPath);
                if (explicitCam == null)
                    throw new McpError("not_found", $"No Camera found at hierarchy path '{cameraPath}'.");
            }
            else if (string.IsNullOrEmpty(source))
            {
                source = EditorSession.IsPlaying ? "game_view" : "editor_camera";
            }

            var png = EditModeView.CaptureScreenshotPng(source, explicitCam, width, height, savePath, out var resolvedSource, out var err);
            if (png == null)
                return ErrorJson("capture_failed", err ?? "Screenshot capture failed.");

            var meta = new JsonObject
            {
                ["source"] = resolvedSource,
                ["width"] = Math.Clamp(width > 0 ? width : Math.Max(Screen.width, 640), 16, 4096),
                ["height"] = Math.Clamp(height > 0 ? height : Math.Max(Screen.height, 360), 16, 4096),
                ["byteLength"] = png.Length,
                ["savePath"] = string.IsNullOrEmpty(savePath) ? null : System.IO.Path.GetFullPath(savePath),
            };
            var envelope = new JsonObject
            {
                ["ok"] = true,
                ["imageBase64"] = Convert.ToBase64String(png),
                ["mimeType"] = "image/png",
                ["metadata"] = meta,
            };
            return envelope.ToJsonString(s_JsonOptions);
        }

        static Camera FindCameraByPath(string path)
        {
            foreach (var s in SceneRegistry.Loaded)
            {
                if (s == null || !s.IsLoaded) continue;
                foreach (var root in s.Roots)
                {
                    if (root == null || root.m_Destroyed) continue;
                    var found = FindCameraInSubtree(root.m_Transform, path);
                    if (found != null) return found;
                }
            }
            return null;
        }

        static Camera FindCameraInSubtree(Transform t, string path)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed) return null;
            var curPath = HierarchyPath(t);
            if (string.Equals(curPath, path, StringComparison.Ordinal) || string.Equals(go.name, path, StringComparison.Ordinal))
            {
                var cam = go.GetComponent<Camera>();
                if (cam != null) return cam;
            }
            for (int i = 0; i < t.m_Children.Count; i++)
            {
                var childFound = FindCameraInSubtree(t.m_Children[i], path);
                if (childFound != null) return childFound;
            }
            return null;
        }

        static JsonNode HandleWaitForProbe(JsonElement args)
        {
            string kind = RequireString(args, "kind").ToLowerInvariant();
            switch (kind)
            {
                case "object_exists":
                case "object_missing":
                {
                    string name = GetString(args, "name");
                    string path = GetString(args, "path");
                    var found = FindFirstMatchingObject(name, path);
                    bool satisfied = kind == "object_exists" ? found != null : found == null;
                    return new JsonObject
                    {
                        ["satisfied"] = satisfied,
                        ["found"] = found != null ? SerializeGameObjectSummary(found) : null,
                    };
                }
                case "property":
                {
                    string targetId = RequireString(args, "targetId");
                    string propPath = RequireString(args, "propertyPath");
                    if (!TryProp(args, "expected", out var expectedEl))
                        throw new McpError("invalid_argument", "wait_for kind='property' requires 'expected'.");
                    var target = RequireObject(targetId, "targetId");
                    var read = ReadSerializedProperties(target, propPath);
                    var currentNode = read["value"];
                    bool satisfied = JsonNodesMatch(currentNode, expectedEl);
                    return new JsonObject
                    {
                        ["satisfied"] = satisfied,
                        ["value"] = currentNode?.DeepClone(),
                    };
                }
                default:
                    throw new McpError("invalid_argument", $"Unsupported wait_for probe kind '{kind}'.");
            }
        }

        static GameObject FindFirstMatchingObject(string name, string path)
        {
            foreach (var s in SceneRegistry.Loaded)
            {
                if (s == null || !s.IsLoaded) continue;
                foreach (var root in s.Roots)
                {
                    if (root == null || root.m_Destroyed) continue;
                    var found = FindObjectInSubtree(root.m_Transform, name, path);
                    if (found != null) return found;
                }
            }
            return null;
        }

        static GameObject FindObjectInSubtree(Transform t, string name, string path)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed) return null;
            bool match = true;
            if (!string.IsNullOrEmpty(name) && !string.Equals(go.name, name, StringComparison.Ordinal))
                match = false;
            if (!string.IsNullOrEmpty(path))
            {
                var p = HierarchyPath(t);
                if (!string.Equals(p, path, StringComparison.Ordinal) && !p.EndsWith("/" + path, StringComparison.Ordinal))
                    match = false;
            }
            if (match && (!string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(path))) return go;
            for (int i = 0; i < t.m_Children.Count; i++)
            {
                var c = FindObjectInSubtree(t.m_Children[i], name, path);
                if (c != null) return c;
            }
            return null;
        }

        static bool JsonNodesMatch(JsonNode current, JsonElement expected)
        {
            if (current == null) return expected.ValueKind == JsonValueKind.Null;
            if (expected.ValueKind == JsonValueKind.Number && current is JsonValue cv)
            {
                if (cv.TryGetValue<double>(out double cd) && expected.TryGetDouble(out double ed))
                    return Math.Abs(cd - ed) <= 1e-4;
                if (cv.TryGetValue<long>(out long cl) && expected.TryGetInt64(out long el))
                    return cl == el;
            }
            string a = current.ToJsonString();
            string b = expected.GetRawText();
            if (string.Equals(a, b, StringComparison.Ordinal)) return true;
            // Enum objects expose {index, value, name} — match against name or value if expected is primitive.
            if (current is JsonObject obj)
            {
                if (expected.ValueKind == JsonValueKind.String && obj["name"]?.GetValue<string>() is string en)
                    return string.Equals(en, expected.GetString(), StringComparison.OrdinalIgnoreCase);
                if (expected.ValueKind == JsonValueKind.Number && obj["value"] is JsonValue ev && ev.TryGetValue<int>(out int iv))
                    return expected.TryGetInt32(out int eiv) && iv == eiv;
            }
            return false;
        }

        // ── Section 8: Menus & Editor Invoke ──────────────────────────────────────────────────

        static JsonNode HandleMenuList(JsonElement args)
        {
            string prefix = GetString(args, "prefix", "") ?? "";
            bool includeDisabled = GetBool(args, "includeDisabled") ?? true;
            var items = Menu.GetMenuItems(prefix, includeSeparators: false, localized: false);
            var arr = new JsonArray();
            foreach (var item in items)
            {
                if (string.IsNullOrEmpty(item.path)) continue;
                // CONTEXT/... validators expect a target component in MenuCommand.context and
                // must not be invoked eagerly with a null context during global menu listing.
                bool enabled = Menu.IsContextMenuPath(item.path) || Menu.IsInternalMenuPath(item.path)
                    ? false
                    : Menu.GetEnabled(item.path);
                if (!includeDisabled && !enabled) continue;
                arr.Add(new JsonObject
                {
                    ["path"] = item.path,
                    ["priority"] = item.priority,
                    ["enabled"] = enabled,
                    ["checked"] = Menu.GetChecked(item.path),
                });
            }
            return new JsonObject
            {
                ["count"] = arr.Count,
                ["items"] = arr,
            };
        }

        static JsonNode HandleMenuExecute(JsonElement args)
        {
            string path = RequireString(args, "path");
            if (!Menu.MenuItemExists(path))
                throw new McpError("not_found", $"Menu item '{path}' does not exist.");
            bool executed = EditorApplication.ExecuteMenuItem(path);
            return new JsonObject
            {
                ["path"] = path,
                ["executed"] = executed,
            };
        }

        static JsonNode HandleEditorInvoke(JsonElement args)
        {
            string typeName = RequireString(args, "typeName");
            string methodName = RequireString(args, "methodName");
            var type = ResolveType(typeName);

            var rawArgs = new List<JsonElement>();
            if (TryProp(args, "args", out var argsEl) && argsEl.ValueKind != JsonValueKind.Null)
            {
                if (argsEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "'args' must be a JSON array.");
                foreach (var a in argsEl.EnumerateArray()) rawArgs.Add(a);
            }

            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
            var methods = type.GetMethods(flags)
                .Where(m => string.Equals(m.Name, methodName, StringComparison.Ordinal) && !m.ContainsGenericParameters)
                .ToList();
            if (methods.Count == 0)
                throw new McpError("not_found", $"Public static method '{type.FullName}.{methodName}' was not found.");

            MethodInfo chosen = null;
            object[] convertedArgs = null;
            foreach (var m in methods)
            {
                if (TryBindArguments(m.GetParameters(), rawArgs, out convertedArgs))
                {
                    chosen = m;
                    break;
                }
            }
            if (chosen == null)
                throw new McpError("invalid_argument", $"No overload of '{type.FullName}.{methodName}' matches the {rawArgs.Count} supplied argument(s).");

            object returnVal = chosen.Invoke(null, convertedArgs);
            return new JsonObject
            {
                ["typeName"] = type.FullName,
                ["methodName"] = chosen.Name,
                ["returnType"] = chosen.ReturnType.FullName,
                ["result"] = ConvertReturnValueToJson(returnVal),
            };
        }

        static bool TryBindArguments(ParameterInfo[] parameters, List<JsonElement> rawArgs, out object[] bound)
        {
            bound = null;
            if (rawArgs.Count > parameters.Length) return false;
            var values = new object[parameters.Length];
            for (int i = 0; i < parameters.Length; i++)
            {
                var p = parameters[i];
                if (i >= rawArgs.Count)
                {
                    if (!p.HasDefaultValue) return false;
                    values[i] = p.DefaultValue;
                    continue;
                }
                if (!TryConvertJsonArgument(rawArgs[i], p.ParameterType, out values[i]))
                    return false;
            }
            bound = values;
            return true;
        }

        static bool TryConvertJsonArgument(JsonElement el, Type targetType, out object value)
        {
            value = null;
            if (el.ValueKind == JsonValueKind.Null)
            {
                if (!targetType.IsValueType || Nullable.GetUnderlyingType(targetType) != null)
                    return true;
                return false;
            }
            var underlying = Nullable.GetUnderlyingType(targetType) ?? targetType;
            try
            {
                if (underlying == typeof(string)) { value = el.ValueKind == JsonValueKind.String ? el.GetString() : el.GetRawText(); return true; }
                if (underlying == typeof(bool)) { if (el.ValueKind is JsonValueKind.True or JsonValueKind.False) { value = el.GetBoolean(); return true; } return false; }
                if (underlying == typeof(int)) { if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int v)) { value = v; return true; } return false; }
                if (underlying == typeof(long)) { if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long v)) { value = v; return true; } return false; }
                if (underlying == typeof(float)) { if (el.ValueKind == JsonValueKind.Number && el.TryGetSingle(out float v)) { value = v; return true; } return false; }
                if (underlying == typeof(double)) { if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double v)) { value = v; return true; } return false; }
                if (underlying.IsEnum)
                {
                    if (el.ValueKind == JsonValueKind.String && Enum.TryParse(underlying, el.GetString(), true, out var ev)) { value = ev; return true; }
                    if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int ei)) { value = Enum.ToObject(underlying, ei); return true; }
                    return false;
                }
                if (underlying == typeof(Vector2)) { value = ParseVector2(el, "arg"); return true; }
                if (underlying == typeof(Vector3)) { value = ParseVector3(el, "arg"); return true; }
                if (underlying == typeof(Vector4)) { value = ParseVector4(el, "arg"); return true; }
                if (underlying == typeof(Quaternion)) { value = ParseQuaternion(el, "arg"); return true; }
                if (underlying == typeof(Color)) { value = ParseColor(el, "arg"); return true; }
                if (typeof(Object).IsAssignableFrom(underlying))
                {
                    var obj = ResolveObjectReferenceValue(el, "arg");
                    if (obj == null || underlying.IsInstanceOfType(obj)) { value = obj; return true; }
                    return false;
                }
                value = JsonSerializer.Deserialize(el.GetRawText(), underlying, s_JsonOptions);
                return true;
            }
            catch
            {
                return false;
            }
        }

        static JsonNode ConvertReturnValueToJson(object val)
        {
            if (val == null) return null;
            switch (val)
            {
                case bool b: return JsonValue.Create(b);
                case int i: return JsonValue.Create(i);
                case long l: return JsonValue.Create(l);
                case float f: return JsonValue.Create(f);
                case double d: return JsonValue.Create(d);
                case string s: return JsonValue.Create(s);
                case Vector2 v2: return ToJson(v2);
                case Vector3 v3: return ToJson(v3);
                case Vector4 v4: return ToJson(v4);
                case Quaternion q: return ToJson(q);
                case Color c: return ToJson(c);
                case Object uo: return SerializeObjectReference(uo);
                default:
                    try { return JsonSerializer.SerializeToNode(val, s_JsonOptions); }
                    catch { return JsonValue.Create(val.ToString()); }
            }
        }
    }
}
