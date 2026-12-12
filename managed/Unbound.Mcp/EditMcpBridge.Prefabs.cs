using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnityEditor;
using UnityEditor.SceneManagement;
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
        sealed class PrefabEditSession
        {
            internal string SessionId;
            internal string AssetPath;
            internal GameObject Root;
        }

        static readonly Dictionary<string, PrefabEditSession> s_PrefabEditSessions = new Dictionary<string, PrefabEditSession>(StringComparer.Ordinal);
        static string s_LatestPrefabEditSessionId;

        internal static void CloseAllPrefabEditSessions(bool save)
        {
            foreach (var session in new List<PrefabEditSession>(s_PrefabEditSessions.Values))
            {
                try
                {
                    if (session.Root != null && !session.Root.m_Destroyed)
                    {
                        if (save) PrefabUtility.SaveAsPrefabAsset(session.Root, session.AssetPath);
                        PrefabUtility.UnloadPrefabContents(session.Root);
                    }
                }
                catch (Exception e) { Debug.LogWarning($"Unbound: closing prefab stage '{session.AssetPath}': {e.Message}"); }
            }
            s_PrefabEditSessions.Clear();
            s_LatestPrefabEditSessionId = null;
        }

        // ── Section 5: Prefabs ────────────────────────────────────────────────────────────────

        static JsonNode HandlePrefabInstantiate(JsonElement args)
        {
            string assetPath = RequireString(args, "assetPath").Replace('\\', '/');
            var prefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
            if (prefabAsset == null)
                throw new McpError("not_found", $"Prefab asset not found at '{assetPath}'.");

            string name = GetString(args, "name");
            string parentId = GetString(args, "parentId");
            string sceneArg = GetString(args, "scene");
            GameObject parentGo = !string.IsNullOrEmpty(parentId) ? RequireGameObject(parentId, "parentId") : null;
            SceneData targetScene = parentGo != null
                ? SceneRegistry.Get(parentGo.m_Scene)
                : ResolveScene(sceneArg, requireLoaded: true);

            int undoGroup = BeginToolUndo(args, $"Instantiate {prefabAsset.name}");
            Object instObj = parentGo != null
                ? PrefabUtility.InstantiatePrefab(prefabAsset, parentGo.transform)
                : PrefabUtility.InstantiatePrefab(prefabAsset, new UnityEngine.SceneManagement.Scene(targetScene.Handle));
            if (instObj is not GameObject instGo)
                throw new McpError("invalid_operation", $"Failed to instantiate prefab '{assetPath}'.");

            if (!string.IsNullOrEmpty(name))
            {
                instGo.name = name;
                PrefabUtility.RecordPrefabInstancePropertyModifications(instGo);
            }
            ApplyOptionalTransform(instGo.transform, args, localByDefault: parentGo != null);
            Undo.RegisterCreatedObjectUndo(instGo, $"Instantiate {prefabAsset.name}");
            EndToolUndo(undoGroup);
            MarkObjectSceneDirty(instGo);
            return SerializeGameObjectSummary(instGo);
        }

        static JsonNode HandlePrefabOverridesGet(JsonElement args)
        {
            var go = RequireGameObject(RequireString(args, "id"));
            if (!PrefabUtility.IsPartOfPrefabInstance(go))
                throw new McpError("invalid_argument", $"GameObject '{go.name}' is not part of a prefab instance.");

            var root = PrefabUtility.GetNearestPrefabInstanceRoot(go) ?? go;
            string assetPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root) ?? "";
            string assetGuid = !string.IsNullOrEmpty(assetPath) ? (AssetDatabase.AssetPathToGUID(assetPath) ?? "") : "";
            bool isMissing = PrefabUtility.IsPrefabAssetMissing(root);
            bool hasOverrides = PrefabUtility.HasPrefabInstanceAnyOverrides(root, includeDefaultOverrides: false);

            // Build source->instance map once so propertyModifications can report both instanceValue and prefabValue.
            var sourceToInstance = BuildPrefabSourceToInstanceMap(root);
            var sourceSoCache = new Dictionary<Object, SerializedObject>(ReferenceEqualityComparer.Instance);
            var instanceSoCache = new Dictionary<Object, SerializedObject>(ReferenceEqualityComparer.Instance);

            try
            {
                var propMods = new JsonArray();
                var mods = PrefabUtility.GetPropertyModifications(root);
                if (mods != null)
                {
                    foreach (var m in mods)
                    {
                        if (m == null) continue;
                        string path = m.propertyPath ?? "";
                        JsonNode prefabVal = null;
                        JsonNode instanceVal = null;
                        string instanceObjId = null;

                        if (m.target != null && !string.IsNullOrEmpty(path))
                        {
                            prefabVal = TryReadSerializedPropertyValue(m.target, path, sourceSoCache);
                            if (sourceToInstance.TryGetValue(m.target, out var instObj) && instObj != null && !instObj.m_Destroyed)
                            {
                                instanceObjId = MakeHandle(instObj);
                                instanceVal = TryReadSerializedPropertyValue(instObj, path, instanceSoCache);
                            }
                        }

                        if (instanceVal == null)
                        {
                            instanceVal = m.objectReference != null
                                ? SerializeObjectReference(m.objectReference)
                                : (m.value != null ? JsonValue.Create(m.value) : null);
                        }

                        propMods.Add(new JsonObject
                        {
                            ["targetName"] = m.target != null ? m.target.name : null,
                            ["targetType"] = m.target != null ? m.target.GetType().Name : null,
                            ["componentType"] = m.target != null ? m.target.GetType().FullName : null,
                            ["instanceObjectId"] = instanceObjId,
                            ["propertyPath"] = path,
                            ["value"] = m.value,
                            ["instanceValue"] = instanceVal,
                            ["prefabValue"] = prefabVal,
                            ["objectReference"] = SerializeObjectReference(m.objectReference),
                        });
                    }
                }

                var objOverrides = new JsonArray();
                foreach (var ov in PrefabUtility.GetObjectOverrides(root, includeDefaultOverrides: false))
                {
                    objOverrides.Add(new JsonObject
                    {
                        ["instanceObjectId"] = MakeHandle(ov.instanceObject),
                        ["instanceObjectName"] = ov.instanceObject?.name ?? "",
                        ["instanceObjectType"] = ov.instanceObject?.GetType().Name ?? "",
                    });
                }

                var addedComps = new JsonArray();
                foreach (var ac in PrefabUtility.GetAddedComponents(root))
                {
                    addedComps.Add(new JsonObject
                    {
                        ["componentId"] = MakeHandle(ac.instanceComponent),
                        ["type"] = ac.instanceComponent?.GetType().FullName ?? "",
                        ["gameObjectId"] = MakeHandle(ac.instanceComponent?.gameObject),
                        ["gameObjectPath"] = ac.instanceComponent?.gameObject != null ? HierarchyPath(ac.instanceComponent.gameObject.transform) : "",
                    });
                }

                var removedComps = new JsonArray();
                foreach (var rc in PrefabUtility.GetRemovedComponents(root))
                {
                    removedComps.Add(new JsonObject
                    {
                        ["containingGameObjectId"] = MakeHandle(rc.containingInstanceGameObject),
                        ["containingGameObjectPath"] = rc.containingInstanceGameObject != null ? HierarchyPath(rc.containingInstanceGameObject.transform) : "",
                        ["assetComponentType"] = rc.assetComponent?.GetType().FullName ?? "",
                    });
                }

                var addedGos = new JsonArray();
                foreach (var ago in PrefabUtility.GetAddedGameObjects(root))
                {
                    addedGos.Add(new JsonObject
                    {
                        ["gameObjectId"] = MakeHandle(ago.instanceGameObject),
                        ["name"] = ago.instanceGameObject?.name ?? "",
                        ["path"] = ago.instanceGameObject != null ? HierarchyPath(ago.instanceGameObject.transform) : "",
                        ["parentGameObjectId"] = MakeHandle(ago.instanceGameObject?.transform?.parent?.gameObject),
                    });
                }

                return new JsonObject
                {
                    ["rootId"] = MakeHandle(root),
                    ["prefabAssetPath"] = assetPath,
                    ["prefabAssetGuid"] = assetGuid,
                    ["isPrefabAssetMissing"] = isMissing,
                    ["hasOverrides"] = hasOverrides,
                    ["propertyModifications"] = propMods,
                    ["objectOverrides"] = objOverrides,
                    ["addedComponents"] = addedComps,
                    ["removedComponents"] = removedComps,
                    ["addedGameObjects"] = addedGos,
                };
            }
            finally
            {
                foreach (var so in sourceSoCache.Values) so.Dispose();
                foreach (var so in instanceSoCache.Values) so.Dispose();
            }
        }

        static Dictionary<Object, Object> BuildPrefabSourceToInstanceMap(GameObject root)
        {
            var map = new Dictionary<Object, Object>(ReferenceEqualityComparer.Instance);
            void Walk(Transform t)
            {
                if (t == null) return;
                var go = t.gameObject;
                if (go == null || go.m_Destroyed) return;
                var srcGo = PrefabUtility.GetCorrespondingObjectFromSource(go);
                if (srcGo != null) map[srcGo] = go;
                foreach (var c in go.m_Components)
                {
                    if (c == null || c.m_Destroyed) continue;
                    var srcComp = PrefabUtility.GetCorrespondingObjectFromSource(c);
                    if (srcComp != null) map[srcComp] = c;
                }
                for (int i = 0; i < t.childCount; i++)
                    Walk(t.GetChild(i));
            }
            Walk(root.transform);
            return map;
        }

        static JsonNode TryReadSerializedPropertyValue(Object target, string propertyPath, Dictionary<Object, SerializedObject> cache)
        {
            if (target == null || target.m_Destroyed || string.IsNullOrEmpty(propertyPath)) return null;
            try
            {
                if (!cache.TryGetValue(target, out var so))
                {
                    so = new SerializedObject(target);
                    so.Update();
                    cache[target] = so;
                }
                var prop = so.FindProperty(propertyPath);
                if (prop != null) return SerializePropertyValue(prop);

                // Vector/Color/Quaternion/Rect sub-field fallback (e.g. "m_LocalScale.x", "m_LocalRotation.w", "m_Color.r").
                int lastDot = propertyPath.LastIndexOf('.');
                if (lastDot > 0 && lastDot < propertyPath.Length - 1)
                {
                    string parentPath = propertyPath.Substring(0, lastDot);
                    string leaf = propertyPath.Substring(lastDot + 1);
                    var parent = so.FindProperty(parentPath);
                    if (parent != null)
                    {
                        JsonNode componentVal = ExtractCompoundSubField(parent, leaf);
                        if (componentVal != null) return componentVal;
                    }
                }
            }
            catch
            {
                // Fall back cleanly when a modified property path is not exposed through SerializedObject.
            }
            return null;
        }

        static JsonNode ExtractCompoundSubField(SerializedProperty parent, string leaf)
        {
            switch (parent.propertyType)
            {
                case SerializedPropertyType.Vector2:
                {
                    var v = parent.vector2Value;
                    return leaf switch { "x" => JsonValue.Create(SafeFiniteFloat(v.x)), "y" => JsonValue.Create(SafeFiniteFloat(v.y)), _ => null };
                }
                case SerializedPropertyType.Vector3:
                {
                    var v = parent.vector3Value;
                    return leaf switch { "x" => JsonValue.Create(SafeFiniteFloat(v.x)), "y" => JsonValue.Create(SafeFiniteFloat(v.y)), "z" => JsonValue.Create(SafeFiniteFloat(v.z)), _ => null };
                }
                case SerializedPropertyType.Vector4:
                {
                    var v = parent.vector4Value;
                    return leaf switch { "x" => JsonValue.Create(SafeFiniteFloat(v.x)), "y" => JsonValue.Create(SafeFiniteFloat(v.y)), "z" => JsonValue.Create(SafeFiniteFloat(v.z)), "w" => JsonValue.Create(SafeFiniteFloat(v.w)), _ => null };
                }
                case SerializedPropertyType.Quaternion:
                {
                    var q = parent.quaternionValue;
                    return leaf switch { "x" => JsonValue.Create(SafeFiniteFloat(q.x)), "y" => JsonValue.Create(SafeFiniteFloat(q.y)), "z" => JsonValue.Create(SafeFiniteFloat(q.z)), "w" => JsonValue.Create(SafeFiniteFloat(q.w)), _ => null };
                }
                case SerializedPropertyType.Color:
                {
                    var c = parent.colorValue;
                    return leaf switch { "r" => JsonValue.Create(SafeFiniteFloat(c.r)), "g" => JsonValue.Create(SafeFiniteFloat(c.g)), "b" => JsonValue.Create(SafeFiniteFloat(c.b)), "a" => JsonValue.Create(SafeFiniteFloat(c.a)), _ => null };
                }
                case SerializedPropertyType.Rect:
                {
                    var r = parent.rectValue;
                    return leaf switch { "x" => JsonValue.Create(SafeFiniteFloat(r.x)), "y" => JsonValue.Create(SafeFiniteFloat(r.y)), "width" => JsonValue.Create(SafeFiniteFloat(r.width)), "height" => JsonValue.Create(SafeFiniteFloat(r.height)), _ => null };
                }
                default:
                    return null;
            }
        }

        static void RequireTargetBelongsToPrefabInstance(Object targetObj, GameObject instanceRoot)
        {
            var go = targetObj as GameObject ?? (targetObj as Component)?.gameObject;
            if (go == null || go.m_Destroyed)
                throw new McpError("invalid_argument", $"Target '{targetObj?.name}' is not a valid scene object in prefab instance '{instanceRoot.name}'.");
            for (var t = go.transform; t != null; t = t.parent)
            {
                if (ReferenceEquals(t.gameObject, instanceRoot))
                    return;
            }
            throw new McpError("invalid_argument", $"Target '{targetObj.name}' does not belong to prefab instance '{instanceRoot.name}'.");
        }

        static JsonNode HandlePrefabOverrideApply(JsonElement args)
        {
            RequireEditMode("prefab_override_apply");
            RequireWritableProject("prefab_override_apply");
            var go = RequireGameObject(RequireString(args, "id"));
            if (!PrefabUtility.IsPartOfPrefabInstance(go))
                throw new McpError("invalid_argument", $"GameObject '{go.name}' is not part of a prefab instance.");

            var root = PrefabUtility.GetNearestPrefabInstanceRoot(go) ?? go;
            if (PrefabUtility.IsPrefabAssetMissing(root))
                throw new McpError("not_found", $"Source prefab asset for '{root.name}' is missing.");
            if (PrefabUtility.IsPartOfImmutablePrefab(root))
                throw new McpError("invalid_operation", $"Cannot apply overrides to immutable prefab '{root.name}'.");

            string assetPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root);
            string targetId = GetString(args, "targetId");
            string propPath = GetString(args, "propertyPath");
            if (!string.IsNullOrEmpty(propPath) && string.IsNullOrEmpty(targetId))
                throw new McpError("invalid_argument", "'propertyPath' requires 'targetId'.");

            Object targetObj = null;
            if (!string.IsNullOrEmpty(targetId))
            {
                targetObj = RequireObject(targetId, "targetId");
                RequireTargetBelongsToPrefabInstance(targetObj, root);
            }

            int undoGroup = BeginToolUndo(args, $"Apply Prefab Overrides {root.name}");
            try
            {
                if (targetObj != null && !string.IsNullOrEmpty(propPath))
                {
                    using var so = new SerializedObject(targetObj);
                    so.Update();
                    var prop = so.FindProperty(propPath);
                    if (prop == null)
                        throw new McpError("not_found", $"Property '{propPath}' not found on target '{targetId}'.");
                    PrefabUtility.ApplyPropertyOverride(prop, assetPath, InteractionMode.UserAction);
                }
                else if (targetObj is Component addedComp && PrefabUtility.IsAddedComponentOverride(addedComp))
                {
                    PrefabUtility.ApplyAddedComponent(addedComp, assetPath, InteractionMode.UserAction);
                }
                else if (targetObj is GameObject addedGo && PrefabUtility.IsAddedGameObjectOverride(addedGo))
                {
                    PrefabUtility.ApplyAddedGameObject(addedGo, assetPath, InteractionMode.UserAction);
                }
                else if (targetObj != null)
                {
                    PrefabUtility.ApplyObjectOverride(targetObj, assetPath, InteractionMode.UserAction);
                }
                else
                {
                    PrefabUtility.ApplyPrefabInstance(root, InteractionMode.UserAction);
                }
            }
            finally
            {
                EndToolUndo(undoGroup);
            }

            AssetDatabase.SaveAssets();
            MarkObjectSceneDirty(root);
            var res = (JsonObject)HandlePrefabOverridesGet(args);
            res["applied"] = true;
            res["saved"] = true;
            return res;
        }

        static JsonNode HandlePrefabOverrideRevert(JsonElement args)
        {
            RequireEditMode("prefab_override_revert");
            var go = RequireGameObject(RequireString(args, "id"));
            if (!PrefabUtility.IsPartOfPrefabInstance(go))
                throw new McpError("invalid_argument", $"GameObject '{go.name}' is not part of a prefab instance.");

            var root = PrefabUtility.GetNearestPrefabInstanceRoot(go) ?? go;
            if (PrefabUtility.IsPrefabAssetMissing(root))
                throw new McpError("not_found", $"Source prefab asset for '{root.name}' is missing.");

            string targetId = GetString(args, "targetId");
            string propPath = GetString(args, "propertyPath");
            if (!string.IsNullOrEmpty(propPath) && string.IsNullOrEmpty(targetId))
                throw new McpError("invalid_argument", "'propertyPath' requires 'targetId'.");

            Object targetObj = null;
            if (!string.IsNullOrEmpty(targetId))
            {
                targetObj = RequireObject(targetId, "targetId");
                RequireTargetBelongsToPrefabInstance(targetObj, root);
            }

            int undoGroup = BeginToolUndo(args, $"Revert Prefab Overrides {root.name}");
            try
            {
                if (targetObj != null && !string.IsNullOrEmpty(propPath))
                {
                    using var so = new SerializedObject(targetObj);
                    so.Update();
                    var prop = so.FindProperty(propPath);
                    if (prop == null)
                        throw new McpError("not_found", $"Property '{propPath}' not found on target '{targetId}'.");
                    PrefabUtility.RevertPropertyOverride(prop, InteractionMode.UserAction);
                }
                else if (targetObj is Component addedComp && PrefabUtility.IsAddedComponentOverride(addedComp))
                {
                    PrefabUtility.RevertAddedComponent(addedComp, InteractionMode.UserAction);
                }
                else if (targetObj is GameObject addedGo && PrefabUtility.IsAddedGameObjectOverride(addedGo))
                {
                    PrefabUtility.RevertAddedGameObject(addedGo, InteractionMode.UserAction);
                }
                else if (targetObj != null)
                {
                    PrefabUtility.RevertObjectOverride(targetObj, InteractionMode.UserAction);
                }
                else
                {
                    PrefabUtility.RevertPrefabInstance(root, InteractionMode.UserAction);
                }
            }
            finally
            {
                EndToolUndo(undoGroup);
            }

            MarkObjectSceneDirty(root);
            var res = (JsonObject)HandlePrefabOverridesGet(args);
            res["reverted"] = true;
            return res;
        }

        static JsonNode HandlePrefabCreate(JsonElement args)
        {
            RequireEditMode("prefab_create");
            RequireWritableProject("prefab_create");
            var go = RequireGameObject(RequireString(args, "gameObjectId"), "gameObjectId");
            string assetPath = ValidateProjectAssetPath(RequireString(args, "assetPath"), "assetPath");
            if (!assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
                throw new McpError("invalid_argument", $"Prefab assetPath must end with '.prefab', got '{assetPath}'.");
            EnsureParentFolderExists(assetPath);

            bool connect = GetBool(args, "connect") ?? true;
            bool ok;
            GameObject prefabAsset = connect
                ? PrefabUtility.SaveAsPrefabAssetAndConnect(go, assetPath, InteractionMode.UserAction, out ok)
                : PrefabUtility.SaveAsPrefabAsset(go, assetPath, out ok);

            if (!ok || prefabAsset == null)
                throw new McpError("save_failed", $"Failed to create prefab asset at '{assetPath}'.");

            MarkObjectSceneDirty(go);
            return new JsonObject
            {
                ["assetPath"] = assetPath,
                ["guid"] = AssetDatabase.AssetPathToGUID(assetPath),
                ["isVariant"] = PrefabUtility.IsPartOfVariantPrefab(prefabAsset),
                ["connected"] = connect,
                ["gameObject"] = SerializeGameObjectSummary(go),
            };
        }

        static JsonNode HandlePrefabUnpack(JsonElement args)
        {
            RequireEditMode("prefab_unpack");
            var go = RequireGameObject(RequireString(args, "id"));
            if (!PrefabUtility.IsPartOfPrefabInstance(go))
                throw new McpError("invalid_argument", $"GameObject '{go.name}' is not part of a prefab instance.");

            var root = PrefabUtility.GetOutermostPrefabInstanceRoot(go) ?? go;
            bool? completelyArg = GetBool(args, "completely");
            string modeStr = GetString(args, "mode");

            PrefabUnpackMode mode;
            if (completelyArg.HasValue && !string.IsNullOrEmpty(modeStr))
            {
                var fromMode = ParsePrefabUnpackMode(modeStr);
                var fromBool = completelyArg.Value ? PrefabUnpackMode.Completely : PrefabUnpackMode.OutermostRoot;
                if (fromMode != fromBool)
                    throw new McpError("invalid_argument", $"Conflicting prefab_unpack parameters: mode='{modeStr}' and completely={completelyArg.Value}.");
                mode = fromBool;
            }
            else if (completelyArg.HasValue)
            {
                mode = completelyArg.Value ? PrefabUnpackMode.Completely : PrefabUnpackMode.OutermostRoot;
            }
            else if (!string.IsNullOrEmpty(modeStr))
            {
                mode = ParsePrefabUnpackMode(modeStr);
            }
            else
            {
                mode = PrefabUnpackMode.OutermostRoot;
            }

            int undoGroup = BeginToolUndo(args, $"Unpack Prefab {root.name}");
            try
            {
                PrefabUtility.UnpackPrefabInstance(root, mode, InteractionMode.UserAction);
            }
            finally
            {
                EndToolUndo(undoGroup);
            }
            MarkObjectSceneDirty(root);
            var summary = SerializeGameObjectSummary(root);
            summary["unpacked"] = true;
            summary["mode"] = mode.ToString();
            summary["completely"] = mode == PrefabUnpackMode.Completely;
            return summary;
        }

        static PrefabUnpackMode ParsePrefabUnpackMode(string modeStr)
        {
            if (string.Equals(modeStr, "Completely", StringComparison.OrdinalIgnoreCase))
                return PrefabUnpackMode.Completely;
            if (string.Equals(modeStr, "OutermostRoot", StringComparison.OrdinalIgnoreCase))
                return PrefabUnpackMode.OutermostRoot;
            throw new McpError("invalid_argument", $"Invalid prefab_unpack mode '{modeStr}'. Expected 'OutermostRoot' or 'Completely'.");
        }

        static JsonNode HandlePrefabEditOpen(JsonElement args)
        {
            RequireEditMode("prefab_edit_open");
            string assetPath = RequireString(args, "assetPath").Replace('\\', '/');
            if (!AssetDatabase.AssetPathExists(assetPath))
                throw new McpError("not_found", $"Prefab asset '{assetPath}' does not exist.");

            var root = PrefabUtility.LoadPrefabContents(assetPath);
            if (root == null)
                throw new McpError("invalid_operation", $"Failed to load prefab contents for '{assetPath}'.");

            string sessionId = "prefab_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            var session = new PrefabEditSession
            {
                SessionId = sessionId,
                AssetPath = assetPath,
                Root = root,
            };
            s_PrefabEditSessions[sessionId] = session;
            s_LatestPrefabEditSessionId = sessionId;

            return new JsonObject
            {
                ["sessionId"] = sessionId,
                ["assetPath"] = assetPath,
                ["rootId"] = MakeHandle(root),
                ["hierarchy"] = SerializeGameObjectNode(root, 0, int.MaxValue, includeComponents: true),
            };
        }

        static JsonNode HandlePrefabEditSave(JsonElement args)
        {
            RequireEditMode("prefab_edit_save");
            RequireWritableProject("prefab_edit_save");
            var session = ResolvePrefabEditSession(args);
            string targetPath = ValidateProjectAssetPath(GetString(args, "assetPath", session.AssetPath) ?? session.AssetPath, "assetPath");
            EnsureParentFolderExists(targetPath);
            var saved = PrefabUtility.SaveAsPrefabAsset(session.Root, targetPath, out bool success);
            if (!success || saved == null)
                throw new McpError("save_failed", $"Failed to save edited prefab to '{targetPath}'.");
            session.AssetPath = targetPath;
            return new JsonObject
            {
                ["sessionId"] = session.SessionId,
                ["assetPath"] = targetPath,
                ["guid"] = AssetDatabase.AssetPathToGUID(targetPath),
                ["saved"] = true,
            };
        }

        static JsonNode HandlePrefabEditClose(JsonElement args)
        {
            RequireEditMode("prefab_edit_close");
            var session = ResolvePrefabEditSession(args);
            bool save = GetBool(args, "save") ?? false;
            if (save)
            {
                RequireWritableProject("prefab_edit_close");
                PrefabUtility.SaveAsPrefabAsset(session.Root, session.AssetPath, out bool success);
                if (!success)
                    throw new McpError("save_failed", $"Failed to save prefab '{session.AssetPath}' before closing.");
            }
            PrefabUtility.UnloadPrefabContents(session.Root);
            s_PrefabEditSessions.Remove(session.SessionId);
            if (s_LatestPrefabEditSessionId == session.SessionId)
            {
                s_LatestPrefabEditSessionId = null;
                foreach (var remainingKey in s_PrefabEditSessions.Keys)
                    s_LatestPrefabEditSessionId = remainingKey;
            }

            return new JsonObject
            {
                ["sessionId"] = session.SessionId,
                ["assetPath"] = session.AssetPath,
                ["saved"] = save,
                ["closed"] = true,
            };
        }

        static PrefabEditSession ResolvePrefabEditSession(JsonElement args)
        {
            string id = GetString(args, "sessionId") ?? s_LatestPrefabEditSessionId;
            if (string.IsNullOrEmpty(id) || !s_PrefabEditSessions.TryGetValue(id, out var session))
                throw new McpError("not_found", "No open prefab edit session found. Call prefab_edit_open first.");
            if (session.Root == null || session.Root.m_Destroyed)
            {
                s_PrefabEditSessions.Remove(id);
                throw new McpError("stale_object_handle", $"Prefab edit session '{id}' root was destroyed.");
            }
            return session;
        }
    }
}
