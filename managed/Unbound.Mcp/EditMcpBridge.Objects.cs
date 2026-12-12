using System;
using System.Collections;
using System.Collections.Generic;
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
    internal static partial class EditMcpBridge
    {
        static int? s_ExplicitUndoGroup;
        static string s_ExplicitUndoGroupName;

        static string EffectiveUndoName(JsonElement args, string defaultName) =>
            !string.IsNullOrEmpty(s_ExplicitUndoGroupName)
                ? s_ExplicitUndoGroupName
                : GetString(args, "undoGroupName", defaultName);

        static int BeginToolUndo(JsonElement args, string defaultName)
        {
            string groupName = EffectiveUndoName(args, defaultName);
            if (!s_ExplicitUndoGroup.HasValue)
            {
                Undo.IncrementCurrentGroup();
                Undo.SetCurrentGroupName(groupName);
            }
            return Undo.GetCurrentGroup();
        }

        static void EndToolUndo(int group)
        {
            if (!s_ExplicitUndoGroup.HasValue)
                Undo.CollapseUndoOperations(group);
        }

        // ── Section 4: GameObjects, Transforms, Components, Undo ──────────────────────────────

        static JsonNode HandleGameObjectCreate(JsonElement args)
        {
            string name = GetString(args, "name");
            string primitiveStr = GetString(args, "primitive");
            string parentId = GetString(args, "parentId");
            string sceneArg = GetString(args, "scene");

            // Validate every parameter up front so invalid arguments never leave orphaned objects.
            PrimitiveType? primitive = null;
            if (!string.IsNullOrEmpty(primitiveStr))
            {
                if (!Enum.TryParse<PrimitiveType>(primitiveStr, ignoreCase: true, out var parsedPrim))
                    throw new McpError("invalid_argument", $"Unknown primitive '{primitiveStr}'. Expected Cube, Sphere, Capsule, Cylinder, Plane, or Quad.");
                primitive = parsedPrim;
            }
            GameObject parentGo = !string.IsNullOrEmpty(parentId) ? RequireGameObject(parentId, "parentId") : null;
            SceneData targetScene = parentGo != null
                ? SceneRegistry.Get(parentGo.m_Scene)
                : ResolveScene(sceneArg, requireLoaded: true);
            bool? activeVal = GetBool(args, "active");
            string tagVal = GetString(args, "tag");
            if (tagVal != null) ValidateTagExists(tagVal);
            int? layerVal = TryProp(args, "layer", out var layerEl) && layerEl.ValueKind != JsonValueKind.Null
                ? ParseLayer(layerEl)
                : (int?)null;
            var parsedTransform = ParseOptionalTransform(args);

            int undoGroup = BeginToolUndo(args, string.IsNullOrEmpty(primitiveStr) ? "Create GameObject" : $"Create {primitiveStr}");
            GameObject go = primitive.HasValue
                ? GameObject.CreatePrimitive(primitive.Value)
                : new GameObject(string.IsNullOrEmpty(name) ? "GameObject" : name);
            if (primitive.HasValue && !string.IsNullOrEmpty(name)) go.name = name;

            if (targetScene != null && go.m_Scene != targetScene.Handle)
                SceneRegistry.MoveToScene(go, targetScene);

            if (parentGo != null)
                go.transform.SetParent(parentGo.transform, worldPositionStays: false);

            ApplyParsedTransform(go.transform, in parsedTransform, localByDefault: parentGo != null);

            if (activeVal.HasValue) go.SetActive(activeVal.Value);
            if (tagVal != null) go.tag = tagVal;
            if (layerVal.HasValue) go.layer = layerVal.Value;

            Undo.RegisterCreatedObjectUndo(go, EffectiveUndoName(args, "Create GameObject"));
            EndToolUndo(undoGroup);
            MarkObjectSceneDirty(go);
            return SerializeGameObjectSummary(go);
        }

        static JsonNode HandleGameObjectDuplicate(JsonElement args)
        {
            var src = RequireGameObject(RequireString(args, "id"));
            string newName = GetString(args, "name");
            string parentId = GetString(args, "parentId");
            GameObject parentGo = !string.IsNullOrEmpty(parentId) ? RequireGameObject(parentId, "parentId") : src.transform.parent?.gameObject;

            int undoGroup = BeginToolUndo(args, "Duplicate GameObject");
            var clone = Object.Instantiate(src, parentGo != null ? parentGo.transform : null);
            clone.name = !string.IsNullOrEmpty(newName) ? newName : src.name;
            if (parentGo == null && SceneRegistry.Get(src.m_Scene) is SceneData srcScene && clone.m_Scene != srcScene.Handle)
                SceneRegistry.MoveToScene(clone, srcScene);
            Undo.RegisterCreatedObjectUndo(clone, EffectiveUndoName(args, "Duplicate GameObject"));
            EndToolUndo(undoGroup);
            MarkObjectSceneDirty(clone);
            return SerializeGameObjectSummary(clone);
        }

        static JsonNode HandleGameObjectDelete(JsonElement args)
        {
            var go = RequireGameObject(RequireString(args, "id"));
            var scene = SceneRegistry.Get(go.m_Scene);
            string name = go.name ?? "";
            string id = MakeHandle(go);

            int undoGroup = BeginToolUndo(args, "Delete GameObject");
            if (EditorSession.IsPlaying)
                Object.Destroy(go);
            else
                Undo.DestroyObjectImmediate(go);
            EndToolUndo(undoGroup);
            if (scene != null && !scene.IsPreview && !EditorSession.IsPlaying)
                EditorSceneManager.Dirty(scene);
            return new JsonObject
            {
                ["deleted"] = true,
                ["id"] = id,
                ["name"] = name,
            };
        }

        static JsonNode HandleGameObjectModify(JsonElement args)
        {
            var go = RequireGameObject(RequireString(args, "id"));

            // Validate every requested mutation up front so validation failures leave zero partial changes.
            string newName = GetString(args, "name");
            bool? activeVal = GetBool(args, "active");
            string tagVal = GetString(args, "tag");
            if (tagVal != null) ValidateTagExists(tagVal);
            int? layerVal = TryProp(args, "layer", out var layerEl) && layerEl.ValueKind != JsonValueKind.Null
                ? ParseLayer(layerEl)
                : (int?)null;

            bool changeParent = false;
            GameObject newParent = null;
            bool worldStays = GetBool(args, "worldPositionStays") ?? true;
            if (TryProp(args, "parentId", out var parentEl))
            {
                changeParent = true;
                if (parentEl.ValueKind == JsonValueKind.Null || (parentEl.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(parentEl.GetString())))
                {
                    newParent = null;
                }
                else if (parentEl.ValueKind == JsonValueKind.String)
                {
                    newParent = RequireGameObject(parentEl.GetString(), "parentId");
                    if (newParent == go || newParent.transform.IsChildOf(go.transform))
                        throw new McpError("invalid_argument", "Cannot parent a GameObject to itself or one of its descendants.");
                }
                else
                {
                    throw new McpError("type_mismatch", "'parentId' must be a GameObject handle string or null.");
                }
            }
            int? siblingIdx = GetInt(args, "siblingIndex");
            bool? selectVal = GetBool(args, "select");

            int undoGroup = BeginToolUndo(args, "Modify GameObject");
            Undo.RecordObject(go, "Modify GameObject");

            if (newName != null) go.name = newName;
            if (activeVal.HasValue) go.SetActive(activeVal.Value);
            if (tagVal != null) go.tag = tagVal;
            if (layerVal.HasValue) go.layer = layerVal.Value;
            if (changeParent)
                Undo.SetTransformParent(go.transform, newParent != null ? newParent.transform : null, worldStays, "Reparent GameObject");
            if (siblingIdx.HasValue)
                Undo.SetSiblingIndex(go.transform, siblingIdx.Value, "Reorder Sibling");
            if (selectVal == true)
                Selection.activeGameObject = go;

            EndToolUndo(undoGroup);
            MarkObjectSceneDirty(go);
            return SerializeGameObjectSummary(go);
        }

        static JsonNode HandleTransformGet(JsonElement args)
        {
            var go = RequireGameObject(RequireString(args, "id"));
            var t = go.transform;
            return new JsonObject
            {
                ["id"] = MakeHandle(go),
                ["transformId"] = MakeHandle(t),
                ["position"] = ToJson(t.position),
                ["localPosition"] = ToJson(t.localPosition),
                ["rotation"] = ToJson(t.rotation),
                ["localRotation"] = ToJson(t.localRotation),
                ["eulerAngles"] = ToJson(t.eulerAngles),
                ["localEulerAngles"] = ToJson(t.localEulerAngles),
                ["localScale"] = ToJson(t.localScale),
                ["lossyScale"] = ToJson(t.lossyScale),
                ["forward"] = ToJson(t.forward),
                ["up"] = ToJson(t.up),
                ["right"] = ToJson(t.right),
            };
        }

        static JsonNode HandleTransformSet(JsonElement args)
        {
            var go = RequireGameObject(RequireString(args, "id"));
            var t = go.transform;
            string space = GetString(args, "space", "local")?.ToLowerInvariant() ?? "local";
            if (space != "local" && space != "world")
                throw new McpError("invalid_argument", $"Parameter 'space' must be 'local' or 'world', got '{space}'.");

            int undoGroup = BeginToolUndo(args, "Transform Set");
            Undo.RecordObject(t, "Transform Set");
            ApplyOptionalTransform(t, args, localByDefault: space == "local");
            EndToolUndo(undoGroup);
            PrefabUtility.RecordPrefabInstancePropertyModifications(t);
            MarkObjectSceneDirty(go);
            return HandleTransformGet(args);
        }

        readonly struct ParsedTransform
        {
            internal readonly Vector3? Position;
            internal readonly Vector3? LocalPosition;
            internal readonly Quaternion? Rotation;
            internal readonly Vector3? EulerAngles;
            internal readonly Quaternion? LocalRotation;
            internal readonly Vector3? LocalEulerAngles;
            internal readonly Vector3? LocalScale;

            internal ParsedTransform(
                Vector3? position,
                Vector3? localPosition,
                Quaternion? rotation,
                Vector3? eulerAngles,
                Quaternion? localRotation,
                Vector3? localEulerAngles,
                Vector3? localScale)
            {
                Position = position;
                LocalPosition = localPosition;
                Rotation = rotation;
                EulerAngles = eulerAngles;
                LocalRotation = localRotation;
                LocalEulerAngles = localEulerAngles;
                LocalScale = localScale;
            }
        }

        static ParsedTransform ParseOptionalTransform(JsonElement args) => new ParsedTransform(
            GetVector3(args, "position"),
            GetVector3(args, "localPosition"),
            GetQuaternion(args, "rotation"),
            GetVector3(args, "eulerAngles"),
            GetQuaternion(args, "localRotation"),
            GetVector3(args, "localEulerAngles"),
            GetVector3(args, "localScale"));

        static void ApplyParsedTransform(Transform t, in ParsedTransform p, bool localByDefault)
        {
            if (p.Position is Vector3 pos)
            {
                if (localByDefault) t.localPosition = pos;
                else t.position = pos;
            }
            if (p.LocalPosition is Vector3 lpos) t.localPosition = lpos;
            if (p.Rotation is Quaternion rot)
            {
                if (localByDefault) t.localRotation = rot;
                else t.rotation = rot;
            }
            else if (p.EulerAngles is Vector3 euler)
            {
                if (localByDefault) t.localEulerAngles = euler;
                else t.eulerAngles = euler;
            }
            if (p.LocalRotation is Quaternion lrot) t.localRotation = lrot;
            else if (p.LocalEulerAngles is Vector3 leuler) t.localEulerAngles = leuler;
            if (p.LocalScale is Vector3 scale) t.localScale = scale;
        }

        static void ApplyOptionalTransform(Transform t, JsonElement args, bool localByDefault)
        {
            var parsed = ParseOptionalTransform(args);
            ApplyParsedTransform(t, in parsed, localByDefault);
        }

        static JsonNode HandleComponentAdd(JsonElement args)
        {
            var go = RequireGameObject(RequireString(args, "gameObjectId"), "gameObjectId");
            string typeName = RequireString(args, "type");
            var type = ResolveType(typeName, typeof(Component));
            if (type.IsAbstract)
                throw new McpError("invalid_argument", $"Cannot add abstract component type '{type.FullName}'.");

            int undoGroup = BeginToolUndo(args, $"Add {type.Name}");
            var comp = EditorSession.IsPlaying ? go.AddComponent(type) : Undo.AddComponent(go, type);
            if (comp == null)
                throw new McpError("invalid_operation", $"Failed to add component '{type.FullName}' to '{go.name}'.");
            EndToolUndo(undoGroup);
            MarkObjectSceneDirty(go);
            return SerializeComponentSummary(comp, go.GetComponentIndex(comp));
        }

        static JsonNode HandleComponentRemove(JsonElement args)
        {
            var comp = RequireComponent(RequireString(args, "id"));
            if (comp is Transform)
                throw new McpError("invalid_operation", "Cannot remove the Transform component from a GameObject.");
            var go = comp.gameObject;
            string compType = comp.GetType().FullName ?? comp.GetType().Name;
            string id = MakeHandle(comp);

            int undoGroup = BeginToolUndo(args, $"Remove {comp.GetType().Name}");
            if (EditorSession.IsPlaying)
                Object.Destroy(comp);
            else
                Undo.DestroyObjectImmediate(comp);
            EndToolUndo(undoGroup);
            MarkObjectSceneDirty(go);
            return new JsonObject
            {
                ["removed"] = true,
                ["id"] = id,
                ["type"] = compType,
            };
        }

        static JsonNode HandleComponentSetEnabled(JsonElement args)
        {
            var comp = RequireComponent(RequireString(args, "id"));
            bool enabled = GetBool(args, "enabled")
                ?? throw new McpError("invalid_argument", "Missing required boolean parameter 'enabled'.");

            int undoGroup = BeginToolUndo(args, "Set Component Enabled");
            Undo.RecordObject(comp, "Set Component Enabled");
            if (comp is Behaviour b) b.enabled = enabled;
            else if (comp is Renderer r) r.enabled = enabled;
            else if (comp is Collider col) col.enabled = enabled;
            else throw new McpError("invalid_operation", $"Component type '{comp.GetType().Name}' does not have an 'enabled' property.");
            EndToolUndo(undoGroup);
            MarkObjectSceneDirty(comp);
            return SerializeComponentSummary(comp, comp.gameObject.GetComponentIndex(comp));
        }

        static JsonNode HandleComponentReorder(JsonElement args)
        {
            var comp = RequireComponent(RequireString(args, "id"));
            if (comp is Transform)
                throw new McpError("invalid_operation", "Transform is always pinned at component index 0 and cannot be reordered.");
            var go = comp.gameObject;
            int currentIdx = go.m_Components.IndexOf(comp);
            if (currentIdx <= 0)
                throw new McpError("not_found", "Component is not present in its GameObject's component list.");

            int targetIdx;
            if (GetInt(args, "targetIndex") is int explicitIdx)
            {
                targetIdx = explicitIdx;
            }
            else
            {
                string dir = GetString(args, "direction")?.ToLowerInvariant();
                targetIdx = dir switch
                {
                    "up" => currentIdx - 1,
                    "down" => currentIdx + 1,
                    _ => throw new McpError("invalid_argument", "Specify either 'direction' ('up' | 'down') or 'targetIndex' (>= 1)."),
                };
            }

            if (targetIdx < 1 || targetIdx >= go.m_Components.Count)
                throw new McpError("invalid_argument", $"Target component index {targetIdx} is out of valid range 1..{go.m_Components.Count - 1}.");

            if (targetIdx != currentIdx)
            {
                int from = currentIdx;
                int to = targetIdx;
                void Move(int srcIndex, int dstIndex)
                {
                    if (go == null || go.m_Destroyed) return;
                    if (srcIndex < 1 || srcIndex >= go.m_Components.Count) return;
                    dstIndex = Math.Clamp(dstIndex, 1, go.m_Components.Count - 1);
                    var item = go.m_Components[srcIndex];
                    go.m_Components.RemoveAt(srcIndex);
                    go.m_Components.Insert(dstIndex, item);
                    MarkObjectSceneDirty(go);
                }

                int undoGroup = BeginToolUndo(args, "Reorder Component");
                Move(from, to);
                Undo.RegisterOperation("Reorder Component", () => Move(to, from), () => Move(from, to));
                EndToolUndo(undoGroup);
            }

            var updated = new JsonArray();
            for (int i = 0; i < go.m_Components.Count; i++)
                if (go.m_Components[i] != null && !go.m_Components[i].m_Destroyed)
                    updated.Add(SerializeComponentSummary(go.m_Components[i], i));

            return new JsonObject
            {
                ["gameObjectId"] = MakeHandle(go),
                ["componentId"] = MakeHandle(comp),
                ["newIndex"] = go.m_Components.IndexOf(comp),
                ["components"] = updated,
            };
        }

        static JsonNode HandleUndoBeginGroup(JsonElement args)
        {
            string name = GetString(args, "name", "MCP Undo Group");
            Undo.IncrementCurrentGroup();
            int groupId = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(name);
            s_ExplicitUndoGroup = groupId;
            s_ExplicitUndoGroupName = name;
            return new JsonObject
            {
                ["groupId"] = groupId,
                ["name"] = name,
            };
        }

        static JsonNode HandleUndoEndGroup(JsonElement args)
        {
            int groupId = GetInt(args, "groupId") ?? s_ExplicitUndoGroup ?? Undo.GetCurrentGroup();
            bool collapse = GetBool(args, "collapse") ?? true;
            if (collapse) Undo.CollapseUndoOperations(groupId);
            s_ExplicitUndoGroup = null;
            s_ExplicitUndoGroupName = null;
            return new JsonObject
            {
                ["groupId"] = groupId,
                ["collapsed"] = collapse,
                ["canUndo"] = Undo.HasUndo(),
                ["canRedo"] = Undo.HasRedo(),
            };
        }

        static JsonNode HandleUndo(JsonElement args)
        {
            int steps = Math.Clamp(GetInt(args, "steps") ?? 1, 1, 100);
            int performed = 0;
            for (int i = 0; i < steps && Undo.HasUndo(); i++)
            {
                Undo.PerformUndo();
                performed++;
            }
            return new JsonObject
            {
                ["performed"] = performed,
                ["canUndo"] = Undo.HasUndo(),
                ["canRedo"] = Undo.HasRedo(),
            };
        }

        static JsonNode HandleRedo(JsonElement args)
        {
            int steps = Math.Clamp(GetInt(args, "steps") ?? 1, 1, 100);
            int performed = 0;
            for (int i = 0; i < steps && Undo.HasRedo(); i++)
            {
                Undo.PerformRedo();
                performed++;
            }
            return new JsonObject
            {
                ["performed"] = performed,
                ["canUndo"] = Undo.HasUndo(),
                ["canRedo"] = Undo.HasRedo(),
            };
        }

        static JsonNode HandleUndoRedo(JsonElement args)
        {
            RequireEditMode("undo_redo");
            if (s_ExplicitUndoGroup.HasValue)
            {
                throw new McpError(
                    "invalid_operation",
                    "Cannot call 'undo_redo' while an explicit Undo group from 'undo_begin_group' is open. Call 'undo_end_group' first.");
            }

            string action = RequireString(args, "action").Trim().ToLowerInvariant();
            if (action != "undo" && action != "redo")
                throw new McpError("invalid_argument", $"Parameter 'action' must be 'undo' or 'redo', got '{action}'.");

            int? stepsArg = GetInt(args, "steps");
            if (stepsArg.HasValue && (stepsArg.Value < 1 || stepsArg.Value > 100))
                throw new McpError("invalid_argument", $"Parameter 'steps' must be in 1..100, got {stepsArg.Value}.");
            int steps = stepsArg ?? 1;

            Undo.FlushUndoRecordObjects();
            int performed = 0;
            if (action == "undo")
            {
                for (int i = 0; i < steps && Undo.HasUndo(); i++)
                {
                    Undo.PerformUndo();
                    performed++;
                }
            }
            else
            {
                for (int i = 0; i < steps && Undo.HasRedo(); i++)
                {
                    Undo.PerformRedo();
                    performed++;
                }
            }

            var summary = BuildUndoHistoryNode(limit: 20);
            summary["action"] = action;
            summary["requestedSteps"] = steps;
            summary["performed"] = performed;
            return summary;
        }

        static JsonNode HandleUndoHistoryGet(JsonElement args)
        {
            int? limitArg = GetInt(args, "limit");
            if (limitArg.HasValue && (limitArg.Value < 1 || limitArg.Value > 500))
                throw new McpError("invalid_argument", $"Parameter 'limit' must be in 1..500, got {limitArg.Value}.");
            return BuildUndoHistoryNode(limitArg ?? 50);
        }

        static readonly FieldInfo s_UndoStackField = typeof(Undo).GetField("s_Undo", BindingFlags.Static | BindingFlags.NonPublic);
        static readonly FieldInfo s_RedoStackField = typeof(Undo).GetField("s_Redo", BindingFlags.Static | BindingFlags.NonPublic);
        static PropertyInfo s_UndoGroupDisplayNameProp;

        static bool TryReadUndoGroupNames(List<string> undoGroups, List<string> redoGroups)
        {
            if (s_UndoStackField == null || s_RedoStackField == null) return false;
            if (s_UndoStackField.GetValue(null) is not IList undoList || s_RedoStackField.GetValue(null) is not IList redoList)
                return false;

            string GetGroupDisplayName(object group)
            {
                if (group == null) return "";
                s_UndoGroupDisplayNameProp ??= group.GetType().GetProperty("DisplayName", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                return s_UndoGroupDisplayNameProp?.GetValue(group) as string ?? "";
            }

            undoGroups.Clear();
            for (int i = 0; i < undoList.Count; i++)
                undoGroups.Add(GetGroupDisplayName(undoList[i]));

            redoGroups.Clear();
            // s_Redo stores the next-to-redo group at the top (last index).
            for (int i = redoList.Count - 1; i >= 0; i--)
                redoGroups.Add(GetGroupDisplayName(redoList[i]));

            return true;
        }

        static JsonObject BuildUndoHistoryNode(int limit)
        {
            var undoNames = new List<string>();
            var redoNames = new List<string>();
            if (!TryReadUndoGroupNames(undoNames, redoNames))
                Undo.GetRecords(undoNames, redoNames);

            var undoArr = new JsonArray();
            int undoStart = Math.Max(0, undoNames.Count - limit);
            for (int i = undoStart; i < undoNames.Count; i++)
                undoArr.Add(undoNames[i] ?? "");

            var redoArr = new JsonArray();
            int redoEnd = Math.Min(redoNames.Count, limit);
            for (int i = 0; i < redoEnd; i++)
                redoArr.Add(redoNames[i] ?? "");

            return new JsonObject
            {
                ["canUndo"] = Undo.HasUndo(),
                ["canRedo"] = Undo.HasRedo(),
                ["currentGroup"] = Undo.GetCurrentGroup(),
                ["currentGroupName"] = Undo.GetCurrentGroupName() ?? "",
                ["explicitGroupOpen"] = s_ExplicitUndoGroup.HasValue,
                ["explicitGroupName"] = s_ExplicitUndoGroupName,
                ["undoCount"] = undoNames.Count,
                ["redoCount"] = redoNames.Count,
                ["latestUndo"] = undoNames.Count > 0 ? undoNames[undoNames.Count - 1] : null,
                ["nextRedo"] = redoNames.Count > 0 ? redoNames[0] : null,
                ["undoStack"] = undoArr,
                ["redoStack"] = redoArr,
                ["undoTruncated"] = undoNames.Count > limit,
                ["redoTruncated"] = redoNames.Count > limit,
            };
        }

        static void ValidateTagExists(string tag)
        {
            if (string.IsNullOrEmpty(tag))
                throw new McpError("invalid_argument", "Tag must not be empty.");
            var tags = UnityEditorInternal.InternalEditorUtility.tags;
            for (int i = 0; i < tags.Length; i++)
                if (string.Equals(tags[i], tag, StringComparison.Ordinal))
                    return;
            throw new McpError("not_found", $"Tag '{tag}' is not defined in TagManager. Add it via project_settings_set first.");
        }
    }
}
