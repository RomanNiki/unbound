using System;
using System.Collections.Generic;
using System.IO;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using EditModeView = Unbound.Editor.EditModeView;
using EditorSession = Unbound.Editor.EditorSession;

namespace Unbound.Host;

public static unsafe partial class EditorGuiNativeBridge
{
    static int[]? s_SavedMainStageSelectionIds;
    static Vector3 s_SavedMainStageCamPos;
    static Quaternion s_SavedMainStageCamRot;
    static bool s_HasSavedMainStageCam;

    static PreviewSceneStage? ActivePreviewStage =>
        StageNavigationManager.instance.currentStage is PreviewSceneStage pss && pss.isValid ? pss : null;

    static GameObject? ActiveStageRoot => ActivePreviewStage switch
    {
        PrefabStage ps => ps.prefabContentsRoot,
        ModelAssetPreviewStage ms => ms.ContentsRoot,
        _ => null,
    };

    static string? ActiveStageAssetPath => ActivePreviewStage?.assetPath;

    static bool ActiveStageIsReadOnly => ActivePreviewStage is ModelAssetPreviewStage;

    static bool ActiveStageIsDirty => ActivePreviewStage is PrefabStage ps && ps.hasUnsavedChanges;

    static bool HasActiveGuiPrefabStage => ActiveStageRoot != null;

    static bool IsObjectInReadOnlyPrefabStage(Object? target)
    {
        var root = ActiveStageRoot;
        if (!ActiveStageIsReadOnly || root == null)
            return false;
        if (target == null) return true;
        GameObject? go = target as GameObject ?? (target as Component)?.m_GameObject;
        return go != null && go.m_Scene == root.m_Scene;
    }

    static void CaptureMainStageContextIfNeeded()
    {
        if (HasActiveGuiPrefabStage) return;
        var curSel = Selection.CurrentIdsSpan;
        s_SavedMainStageSelectionIds = curSel.Length > 0 ? curSel.ToArray() : Array.Empty<int>();
        var cam = EditModeView.EnsureCamera();
        if (cam != null && !cam.m_Destroyed)
        {
            s_SavedMainStageCamPos = cam.transform.position;
            s_SavedMainStageCamRot = cam.transform.rotation;
            s_HasSavedMainStageCam = true;
        }
    }

    static void RestoreMainStageContext(bool clearSaved = true)
    {
        if (s_HasSavedMainStageCam)
        {
            var cam = EditModeView.EnsureCamera();
            if (cam != null && !cam.m_Destroyed)
            {
                cam.transform.position = s_SavedMainStageCamPos;
                cam.transform.rotation = s_SavedMainStageCamRot;
                EditModeView.SyncFromCameraTransform();
            }
        }
        if (s_SavedMainStageSelectionIds != null)
        {
            var restored = new List<Object>(s_SavedMainStageSelectionIds.Length);
            for (int i = 0; i < s_SavedMainStageSelectionIds.Length; i++)
            {
                if (ObjectRegistry.FindById(s_SavedMainStageSelectionIds[i]) is Object obj && !obj.m_Destroyed)
                    restored.Add(obj);
            }
            Selection.objects = restored.ToArray();
        }
        else
        {
            Selection.objects = Array.Empty<Object>();
        }
        EditModeView.UpdatePivotFromSelection();
        if (clearSaved)
        {
            s_SavedMainStageSelectionIds = null;
            s_HasSavedMainStageCam = false;
        }
    }

    static void CloseGuiPrefabStage(bool restoreContext = false)
    {
        ClearSceneDragPreviewState();
        bool hadStage = HasActiveGuiPrefabStage || StageNavigationManager.instance.currentStage is not MainStage;
        if (hadStage)
        {
            try
            {
                StageNavigationManager.instance.GoToMainStage(StageNavigationManager.Analytics.ChangeType.GoToMainViaUnknown);
            }
            catch (Exception e) { Debug.LogWarning($"Unbound: closing GUI prefab stage: {e.Message}"); }
        }
        if (restoreContext && hadStage)
            RestoreMainStageContext(clearSaved: true);
        else if (!hadStage && !restoreContext)
        {
            s_SavedMainStageSelectionIds = null;
            s_HasSavedMainStageCam = false;
        }
        SceneRegistry.BumpHierarchyRevision();
    }

    static bool HasTraversalSegment(string normalizedPath)
    {
        foreach (var seg in normalizedPath.Split('/'))
            if (seg == "..") return true;
        return false;
    }

    static bool IsRootedOrDrivePath(string rawPath)
    {
        if (string.IsNullOrEmpty(rawPath)) return false;
        if (rawPath[0] == '/' || rawPath[0] == '\\') return true;
        if (rawPath.Length >= 2 && rawPath[1] == ':') return true;
        return Path.IsPathRooted(rawPath);
    }

    static string ValidateGuiAssetPath(string? rawPath, string paramName = "path")
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            throw new GuiOpError("invalid_argument", $"Missing required '{paramName}'.");
        string trimmed = rawPath.Trim();
        if (IsRootedOrDrivePath(trimmed))
            throw new GuiOpError("invalid_argument", $"Asset path '{rawPath}' must be project-relative under Assets/.");
        string p = trimmed.Replace('\\', '/');
        if (HasTraversalSegment(p) || (!p.Equals("Assets", StringComparison.OrdinalIgnoreCase) && !p.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)))
            throw new GuiOpError("invalid_argument", $"Asset path '{rawPath}' must be inside Assets/.");
        return p;
    }

    static string ValidateGuiReadPath(string? rawPath, string paramName = "path")
    {
        if (string.IsNullOrWhiteSpace(rawPath))
            throw new GuiOpError("invalid_argument", $"Missing required '{paramName}'.");
        string trimmed = rawPath.Trim();
        if (IsRootedOrDrivePath(trimmed))
            throw new GuiOpError("invalid_argument", $"Asset path '{rawPath}' must be project-relative under Assets/ or Packages/.");
        string p = trimmed.Replace('\\', '/');
        bool inAssets = p.Equals("Assets", StringComparison.OrdinalIgnoreCase) || p.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase);
        bool inPackages = p.Equals("Packages", StringComparison.OrdinalIgnoreCase) || p.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase);
        if (HasTraversalSegment(p) || (!inAssets && !inPackages))
            throw new GuiOpError("invalid_argument", $"Asset path '{rawPath}' must be inside Assets/ or Packages/.");
        return p;
    }

    static string EnsureGuiFolderPath(string folderPath)
    {
        string normalized = folderPath.Replace('\\', '/').TrimEnd('/');
        if (AssetDatabase.IsValidFolder(normalized))
            return AssetDatabase.AssetPathToGUID(normalized);
        var parts = normalized.Split('/');
        string current = parts[0];
        for (int i = 1; i < parts.Length; i++)
        {
            string next = current + "/" + parts[i];
            if (!AssetDatabase.IsValidFolder(next))
                AssetDatabase.CreateFolder(current, parts[i]);
            current = next;
        }
        return AssetDatabase.AssetPathToGUID(normalized);
    }

    static void EnsureGuiParentFolderExists(string assetPath)
    {
        int slash = assetPath.LastIndexOf('/');
        if (slash > 0)
            EnsureGuiFolderPath(assetPath.Substring(0, slash));
    }

    static BinVal BuildAssetSummaryBinVal(string path, string? guid)
    {
        bool isFolder = AssetDatabase.IsValidFolder(path);
        var mainType = AssetDatabase.GetMainAssetTypeAtPath(path);
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["path"] = BinVal.Str(path),
            ["guid"] = BinVal.Str(guid ?? AssetDatabase.AssetPathToGUID(path)),
            ["type"] = BinVal.Str(mainType?.FullName ?? mainType?.Name ?? (isFolder ? "UnityEditor.DefaultAsset" : "UnityEngine.Object")),
            ["shortType"] = BinVal.Str(mainType?.Name ?? (isFolder ? "DefaultAsset" : "Object")),
            ["isFolder"] = BinVal.Bool(isFolder),
        });
    }

    // ── Prefabs ───────────────────────────────────────────────────────────────────────────────

    static BinVal? OpPrefabInstantiate(ReadOnlySpan<byte> req, ref int pos)
    {
        string assetPath = ValidateGuiReadPath(ReadUtf8(req, ref pos), "assetPath");
        string? parentId = ReadOptStr(req, ref pos);
        string? sceneArg = ReadOptStr(req, ref pos);
        Vector3? position = ReadOptVec3(req, ref pos);

        var prefabAsset = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
        if (prefabAsset == null)
            throw new GuiOpError("not_found", $"Prefab asset not found at '{assetPath}'.");

        GameObject? parentGo = !string.IsNullOrEmpty(parentId) ? RequireGameObjectHandle(parentId, "parentId") : null;
        var stageRoot = ActiveStageRoot;
        if (stageRoot != null)
        {
            if (ActiveStageIsReadOnly)
                throw new GuiOpError("read_only", "Cannot instantiate prefabs inside a read-only Model Asset preview.");
            parentGo ??= stageRoot;
        }
        SceneData targetScene = parentGo != null
            ? SceneRegistry.Get(parentGo.m_Scene)!
            : ResolveSceneHandle(sceneArg, requireLoaded: true);

        int undoGroup = BeginGuiUndo(null, $"Instantiate {prefabAsset.name}");
        Object? instObj = parentGo != null
            ? PrefabUtility.InstantiatePrefab(prefabAsset, parentGo.transform)
            : PrefabUtility.InstantiatePrefab(prefabAsset, new Scene(targetScene.Handle));
        if (instObj is not GameObject instGo)
            throw new GuiOpError("invalid_operation", $"Failed to instantiate prefab '{assetPath}'.");
        if (position.HasValue)
        {
            if (parentGo != null) instGo.transform.localPosition = position.Value;
            else instGo.transform.position = position.Value;
        }
        Undo.RegisterCreatedObjectUndo(instGo, $"Instantiate {prefabAsset.name}");
        EndGuiUndo(undoGroup);
        MarkObjectSceneDirty(instGo);
        return null;
    }

    static BinVal? OpPrefabCreate(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("prefab_create");
        RequireWritableProjectOp("prefab_create");
        var go = RequireGameObjectHandle(ReadUtf8(req, ref pos), "gameObjectId");
        string assetPath = ValidateGuiAssetPath(ReadUtf8(req, ref pos), "assetPath");
        bool connect = ReadBool(req, ref pos);
        if (connect && IsObjectInReadOnlyPrefabStage(go))
            throw new GuiOpError("read_only", "Cannot connect a prefab instance inside a read-only Model Asset preview.");
        if (!assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            throw new GuiOpError("invalid_argument", $"Prefab assetPath must end with '.prefab'.");
        EnsureGuiParentFolderExists(assetPath);
        bool ok;
        GameObject? prefabAsset = connect
            ? PrefabUtility.SaveAsPrefabAssetAndConnect(go, assetPath, InteractionMode.UserAction, out ok)
            : PrefabUtility.SaveAsPrefabAsset(go, assetPath, out ok);
        if (!ok || prefabAsset == null)
            throw new GuiOpError("save_failed", $"Failed to create prefab asset at '{assetPath}'.");
        MarkObjectSceneDirty(go);
        return null;
    }

    static BinVal? OpPrefabUnpack(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("prefab_unpack");
        var go = RequireGameObjectHandle(ReadUtf8(req, ref pos));
        if (IsObjectInReadOnlyPrefabStage(go))
            throw new GuiOpError("read_only", "Cannot unpack prefabs inside a read-only Model Asset preview.");
        string modeStr = ReadUtf8(req, ref pos);
        if (!PrefabUtility.IsPartOfPrefabInstance(go))
            throw new GuiOpError("invalid_argument", $"GameObject '{go.name}' is not part of a prefab instance.");
        var root = PrefabUtility.GetOutermostPrefabInstanceRoot(go) ?? go;
        var mode = string.Equals(modeStr, "Completely", StringComparison.OrdinalIgnoreCase)
            ? PrefabUnpackMode.Completely
            : PrefabUnpackMode.OutermostRoot;
        int undoGroup = BeginGuiUndo(null, $"Unpack Prefab {root.name}");
        try
        {
            PrefabUtility.UnpackPrefabInstance(root, mode, InteractionMode.UserAction);
        }
        finally
        {
            EndGuiUndo(undoGroup);
        }
        MarkObjectSceneDirty(root);
        return null;
    }

    static BinVal OpPrefabOverridesGet(ReadOnlySpan<byte> req, ref int pos)
    {
        var go = RequireGameObjectHandle(ReadUtf8(req, ref pos));
        if (!PrefabUtility.IsPartOfPrefabInstance(go))
            throw new GuiOpError("invalid_argument", $"GameObject '{go.name}' is not part of a prefab instance.");

        var root = PrefabUtility.GetNearestPrefabInstanceRoot(go) ?? go;
        string assetPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root) ?? "";
        string assetGuid = !string.IsNullOrEmpty(assetPath) ? (AssetDatabase.AssetPathToGUID(assetPath) ?? "") : "";
        bool isMissing = PrefabUtility.IsPrefabAssetMissing(root);
        bool hasOverrides = PrefabUtility.HasPrefabInstanceAnyOverrides(root, includeDefaultOverrides: false);

        var sourceToInstance = new Dictionary<Object, Object>(ReferenceEqualityComparer.Instance);
        void WalkPrefab(Transform? t)
        {
            if (t == null) return;
            var n = t.gameObject;
            if (n == null || n.m_Destroyed) return;
            var srcGo = PrefabUtility.GetCorrespondingObjectFromSource(n);
            if (srcGo != null) sourceToInstance[srcGo] = n;
            foreach (var c in n.m_Components)
            {
                if (c == null || c.m_Destroyed) continue;
                var srcComp = PrefabUtility.GetCorrespondingObjectFromSource(c);
                if (srcComp != null) sourceToInstance[srcComp] = c;
            }
            for (int i = 0; i < t.childCount; i++)
                WalkPrefab(t.GetChild(i));
        }
        WalkPrefab(root.transform);

        var propMods = new List<BinVal>();
        var mods = PrefabUtility.GetPropertyModifications(root);
        var sourceSos = new Dictionary<Object, SerializedObject>(ReferenceEqualityComparer.Instance);
        var instSos = new Dictionary<Object, SerializedObject>(ReferenceEqualityComparer.Instance);
        try
        {
            if (mods != null)
            {
                foreach (var m in mods)
                {
                    if (m == null) continue;
                    string path = m.propertyPath ?? "";
                    string? instanceObjId = null;
                    Object? instObj = null;
                    if (m.target != null && sourceToInstance.TryGetValue(m.target, out var mappedInst) && mappedInst != null && !mappedInst.m_Destroyed)
                    {
                        instObj = mappedInst;
                        instanceObjId = MakeObjectHandle(instObj);
                    }
                    string? assetValStr = null;
                    if (m.target != null && !m.target.m_Destroyed && !string.IsNullOrEmpty(path))
                    {
                        if (!sourceSos.TryGetValue(m.target, out var srcSo))
                        {
                            srcSo = new SerializedObject(m.target);
                            srcSo.Update();
                            sourceSos[m.target] = srcSo;
                        }
                        var srcProp = srcSo.FindProperty(path);
                        if (srcProp != null)
                            assetValStr = FormatSerializedPropertyDisplayValue(srcProp);
                    }
                    string? instValStr = null;
                    if (instObj != null && !string.IsNullOrEmpty(path))
                    {
                        if (!instSos.TryGetValue(instObj, out var instSo))
                        {
                            instSo = new SerializedObject(instObj);
                            instSo.Update();
                            instSos[instObj] = instSo;
                        }
                        var instProp = instSo.FindProperty(path);
                        if (instProp != null)
                            instValStr = FormatSerializedPropertyDisplayValue(instProp);
                    }
                    instValStr ??= m.objectReference != null ? m.objectReference.name : (m.value ?? "");
                    propMods.Add(BinVal.Obj(new Dictionary<string, BinVal>
                    {
                        ["targetName"] = BinVal.Str(m.target?.name),
                        ["targetType"] = BinVal.Str(m.target?.GetType().Name),
                        ["componentType"] = BinVal.Str(m.target?.GetType().FullName),
                        ["instanceObjectId"] = BinVal.Str(instanceObjId),
                        ["propertyPath"] = BinVal.Str(path),
                        ["value"] = BinVal.Str(instValStr),
                        ["assetValue"] = BinVal.Str(assetValStr),
                        ["objectReference"] = SerializeObjectRefBinVal(m.objectReference),
                    }));
                }
            }
        }
        finally
        {
            foreach (var so in sourceSos.Values)
                so.Dispose();
            foreach (var so in instSos.Values)
                so.Dispose();
        }

        var objOverrides = new List<BinVal>();
        foreach (var ov in PrefabUtility.GetObjectOverrides(root, includeDefaultOverrides: false))
        {
            objOverrides.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["instanceObjectId"] = BinVal.Str(MakeObjectHandle(ov.instanceObject)),
                ["instanceObjectName"] = BinVal.Str(ov.instanceObject?.name ?? ""),
                ["instanceObjectType"] = BinVal.Str(ov.instanceObject?.GetType().Name ?? ""),
            }));
        }

        var addedComps = new List<BinVal>();
        foreach (var ac in PrefabUtility.GetAddedComponents(root))
        {
            addedComps.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["componentId"] = BinVal.Str(MakeObjectHandle(ac.instanceComponent)),
                ["type"] = BinVal.Str(ac.instanceComponent?.GetType().FullName ?? ""),
                ["gameObjectId"] = BinVal.Str(MakeObjectHandle(ac.instanceComponent?.gameObject)),
                ["gameObjectPath"] = BinVal.Str(ac.instanceComponent?.gameObject != null ? BuildHierarchyPath(ac.instanceComponent.gameObject.transform) : ""),
            }));
        }

        var removedComps = new List<BinVal>();
        foreach (var rc in PrefabUtility.GetRemovedComponents(root))
        {
            removedComps.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["containingGameObjectId"] = BinVal.Str(MakeObjectHandle(rc.containingInstanceGameObject)),
                ["containingGameObjectPath"] = BinVal.Str(rc.containingInstanceGameObject != null ? BuildHierarchyPath(rc.containingInstanceGameObject.transform) : ""),
                ["assetComponentType"] = BinVal.Str(rc.assetComponent?.GetType().FullName ?? ""),
            }));
        }

        var addedGos = new List<BinVal>();
        foreach (var ago in PrefabUtility.GetAddedGameObjects(root))
        {
            addedGos.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["gameObjectId"] = BinVal.Str(MakeObjectHandle(ago.instanceGameObject)),
                ["name"] = BinVal.Str(ago.instanceGameObject?.name ?? ""),
                ["path"] = BinVal.Str(ago.instanceGameObject != null ? BuildHierarchyPath(ago.instanceGameObject.transform) : ""),
                ["parentGameObjectId"] = BinVal.Str(MakeObjectHandle(ago.instanceGameObject?.transform?.parent?.gameObject)),
            }));
        }

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["rootId"] = BinVal.Str(MakeObjectHandle(root)),
            ["prefabAssetPath"] = BinVal.Str(assetPath),
            ["prefabAssetGuid"] = BinVal.Str(assetGuid),
            ["isPrefabAssetMissing"] = BinVal.Bool(isMissing),
            ["isVariant"] = BinVal.Bool(PrefabUtility.IsPartOfVariantPrefab(root)),
            ["hasOverrides"] = BinVal.Bool(hasOverrides),
            ["propertyModifications"] = BinVal.Arr(propMods),
            ["objectOverrides"] = BinVal.Arr(objOverrides),
            ["addedComponents"] = BinVal.Arr(addedComps),
            ["removedComponents"] = BinVal.Arr(removedComps),
            ["addedGameObjects"] = BinVal.Arr(addedGos),
        });
    }

    static string FormatSerializedPropertyDisplayValue(SerializedProperty prop)
    {
        return prop.propertyType switch
        {
            SerializedPropertyType.Boolean => prop.boolValue ? "true" : "false",
            SerializedPropertyType.Integer => prop.intValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            SerializedPropertyType.Float => prop.floatValue.ToString("G6", System.Globalization.CultureInfo.InvariantCulture),
            SerializedPropertyType.String => prop.stringValue ?? "",
            SerializedPropertyType.Enum => prop.enumValueIndex >= 0 && prop.enumNames != null && prop.enumValueIndex < prop.enumNames.Length
                ? prop.enumNames[prop.enumValueIndex]
                : prop.intValue.ToString(System.Globalization.CultureInfo.InvariantCulture),
            SerializedPropertyType.ObjectReference => prop.objectReferenceValue != null ? prop.objectReferenceValue.name : "None",
            SerializedPropertyType.Color => prop.colorValue.ToString(),
            SerializedPropertyType.Vector2 => prop.vector2Value.ToString(),
            SerializedPropertyType.Vector3 => prop.vector3Value.ToString(),
            SerializedPropertyType.Vector4 => prop.vector4Value.ToString(),
            SerializedPropertyType.Quaternion => prop.quaternionValue.ToString(),
            _ => "",
        };
    }

    static void RequireTargetInPrefabInstance(Object targetObj, GameObject root)
    {
        var go = targetObj as GameObject ?? (targetObj as Component)?.gameObject;
        if (go == null || go.m_Destroyed)
            throw new GuiOpError("invalid_argument", "Target is not a valid object in prefab instance.");
        for (var t = go.transform; t != null; t = t.parent)
            if (ReferenceEquals(t.gameObject, root)) return;
        throw new GuiOpError("invalid_argument", $"Target '{targetObj.name}' does not belong to prefab instance '{root.name}'.");
    }

    static BinVal? OpPrefabOverrideApply(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("prefab_override_apply");
        RequireWritableProjectOp("prefab_override_apply");
        var go = RequireGameObjectHandle(ReadUtf8(req, ref pos));
        if (IsObjectInReadOnlyPrefabStage(go))
            throw new GuiOpError("read_only", "Cannot apply prefab overrides inside a read-only Model Asset preview.");
        string? targetId = ReadOptStr(req, ref pos);
        string? propPath = ReadOptStr(req, ref pos);
        if (!PrefabUtility.IsPartOfPrefabInstance(go))
            throw new GuiOpError("invalid_argument", $"GameObject '{go.name}' is not part of a prefab instance.");
        var root = PrefabUtility.GetNearestPrefabInstanceRoot(go) ?? go;
        if (PrefabUtility.IsPrefabAssetMissing(root))
            throw new GuiOpError("not_found", $"Source prefab asset for '{root.name}' is missing.");
        if (PrefabUtility.IsPartOfImmutablePrefab(root))
            throw new GuiOpError("invalid_operation", $"Cannot apply overrides to immutable prefab '{root.name}'.");
        string assetPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root);
        Object? targetObj = null;
        if (!string.IsNullOrEmpty(targetId))
        {
            targetObj = RequireObjectHandle(targetId, "targetId");
            RequireTargetInPrefabInstance(targetObj, root);
        }
        int undoGroup = BeginGuiUndo(null, $"Apply Prefab Overrides {root.name}");
        try
        {
            if (!string.IsNullOrEmpty(propPath) && propPath.StartsWith("__removed_component:", StringComparison.Ordinal))
            {
                string compTypeName = propPath.Substring("__removed_component:".Length);
                bool matched = false;
                foreach (var rc in PrefabUtility.GetRemovedComponents(root))
                {
                    if ((targetObj == null || ReferenceEquals(rc.containingInstanceGameObject, targetObj))
                        && string.Equals(rc.assetComponent?.GetType().FullName, compTypeName, StringComparison.Ordinal))
                    {
                        rc.Apply(assetPath, InteractionMode.UserAction);
                        matched = true;
                        break;
                    }
                }
                if (!matched) throw new GuiOpError("not_found", $"Removed component '{compTypeName}' not found.");
            }
            else if (targetObj != null && !string.IsNullOrEmpty(propPath))
            {
                using var so = new SerializedObject(targetObj);
                so.Update();
                var prop = so.FindProperty(propPath);
                if (prop == null) throw new GuiOpError("not_found", $"Property '{propPath}' not found.");
                PrefabUtility.ApplyPropertyOverride(prop, assetPath, InteractionMode.UserAction);
            }
            else if (targetObj is Component ac && PrefabUtility.IsAddedComponentOverride(ac))
                PrefabUtility.ApplyAddedComponent(ac, assetPath, InteractionMode.UserAction);
            else if (targetObj is GameObject ago && PrefabUtility.IsAddedGameObjectOverride(ago))
                PrefabUtility.ApplyAddedGameObject(ago, assetPath, InteractionMode.UserAction);
            else if (targetObj != null)
                PrefabUtility.ApplyObjectOverride(targetObj, assetPath, InteractionMode.UserAction);
            else
                PrefabUtility.ApplyPrefabInstance(root, InteractionMode.UserAction);
        }
        finally { EndGuiUndo(undoGroup); }
        AssetDatabase.SaveAssets();
        MarkObjectSceneDirty(root);
        return null;
    }

    static BinVal? OpPrefabOverrideRevert(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("prefab_override_revert");
        var go = RequireGameObjectHandle(ReadUtf8(req, ref pos));
        if (IsObjectInReadOnlyPrefabStage(go))
            throw new GuiOpError("read_only", "Cannot revert prefab overrides inside a read-only Model Asset preview.");
        string? targetId = ReadOptStr(req, ref pos);
        string? propPath = ReadOptStr(req, ref pos);
        if (!PrefabUtility.IsPartOfPrefabInstance(go))
            throw new GuiOpError("invalid_argument", $"GameObject '{go.name}' is not part of a prefab instance.");
        var root = PrefabUtility.GetNearestPrefabInstanceRoot(go) ?? go;
        if (PrefabUtility.IsPrefabAssetMissing(root))
            throw new GuiOpError("not_found", $"Source prefab asset for '{root.name}' is missing.");
        Object? targetObj = null;
        if (!string.IsNullOrEmpty(targetId))
        {
            targetObj = RequireObjectHandle(targetId, "targetId");
            RequireTargetInPrefabInstance(targetObj, root);
        }
        int undoGroup = BeginGuiUndo(null, $"Revert Prefab Overrides {root.name}");
        try
        {
            if (!string.IsNullOrEmpty(propPath) && propPath.StartsWith("__removed_component:", StringComparison.Ordinal))
            {
                string compTypeName = propPath.Substring("__removed_component:".Length);
                bool matched = false;
                foreach (var rc in PrefabUtility.GetRemovedComponents(root))
                {
                    if ((targetObj == null || ReferenceEquals(rc.containingInstanceGameObject, targetObj))
                        && string.Equals(rc.assetComponent?.GetType().FullName, compTypeName, StringComparison.Ordinal))
                    {
                        rc.Revert(InteractionMode.UserAction);
                        matched = true;
                        break;
                    }
                }
                if (!matched) throw new GuiOpError("not_found", $"Removed component '{compTypeName}' not found.");
            }
            else if (targetObj != null && !string.IsNullOrEmpty(propPath))
            {
                using var so = new SerializedObject(targetObj);
                so.Update();
                var prop = so.FindProperty(propPath);
                if (prop == null) throw new GuiOpError("not_found", $"Property '{propPath}' not found.");
                PrefabUtility.RevertPropertyOverride(prop, InteractionMode.UserAction);
            }
            else if (targetObj is Component ac && PrefabUtility.IsAddedComponentOverride(ac))
                PrefabUtility.RevertAddedComponent(ac, InteractionMode.UserAction);
            else if (targetObj is GameObject ago && PrefabUtility.IsAddedGameObjectOverride(ago))
                PrefabUtility.RevertAddedGameObject(ago, InteractionMode.UserAction);
            else if (targetObj != null)
                PrefabUtility.RevertObjectOverride(targetObj, InteractionMode.UserAction);
            else
                PrefabUtility.RevertPrefabInstance(root, InteractionMode.UserAction);
        }
        finally { EndGuiUndo(undoGroup); }
        MarkObjectSceneDirty(root);
        return null;
    }

    static BinVal? OpPrefabEditOpen(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("prefab_edit_open");
        string assetPath = ValidateGuiReadPath(ReadUtf8(req, ref pos), "assetPath");
        string? openedFromInstanceId = pos < req.Length ? ReadOptStr(req, ref pos) : null;
        byte modeByte = pos < req.Length ? ReadU8(req, ref pos) : (byte)0; // 0=Auto, 1=Isolation, 2=InContext
        ClearSceneDragPreviewState();
        bool saveCurrentBeforeOpen = pos < req.Length && ReadBool(req, ref pos);

        if (!AssetDatabase.AssetPathExists(assetPath))
            throw new GuiOpError("not_found", $"Prefab asset '{assetPath}' does not exist.");

        if (saveCurrentBeforeOpen)
            SaveDirtyPrefabStagesAboveOrThrow(0);

        CaptureMainStageContextIfNeeded();

        GameObject? root;
        bool isPrefabFile = assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase);
        if (isPrefabFile)
        {
            GameObject? openedFrom = null;
            if (!string.IsNullOrEmpty(openedFromInstanceId))
                openedFrom = RequireGameObjectHandle(openedFromInstanceId, "openedFromInstanceId");

            PrefabStage.Mode stageMode = modeByte switch
            {
                1 => PrefabStage.Mode.InIsolation,
                2 => openedFrom != null ? PrefabStage.Mode.InContext : PrefabStage.Mode.InIsolation,
                _ => openedFrom != null ? PrefabStage.Mode.InContext : PrefabStage.Mode.InIsolation,
            };
            if (stageMode == PrefabStage.Mode.InIsolation)
                openedFrom = null;

            PrefabStage? stage;
            try
            {
                stage = PrefabStageUtility.OpenPrefab(assetPath, openedFrom, stageMode);
            }
            catch (ArgumentException ex)
            {
                throw new GuiOpError("invalid_argument", ex.Message);
            }
            if (stage == null || !stage.isValid)
                throw new GuiOpError("invalid_operation", $"Failed to load prefab contents for '{assetPath}'.");
            root = stage.prefabContentsRoot;
        }
        else
        {
            var modelStage = ModelAssetPreviewStage.Create(assetPath);
            bool ok = StageNavigationManager.instance.SwitchToStage(
                modelStage,
                setAsFirstItemAfterMainStage: true,
                StageNavigationManager.Analytics.ChangeType.EnterViaAssetOpened);
            if (!ok || !modelStage.isValid || modelStage.ContentsRoot == null)
                throw new GuiOpError("invalid_operation", $"Failed to load model asset preview for '{assetPath}'.");
            root = modelStage.ContentsRoot;
        }

        Selection.activeGameObject = root;
        EditModeView.UpdatePivotFromSelection();
        EditModeView.Focus(root, null, null, null);
        SceneRegistry.BumpHierarchyRevision();
        return null;
    }

    static void SavePrefabStageOrThrow(PrefabStage ps)
    {
        RequireEditModeOp("prefab_edit_save");
        RequireWritableProjectOp("prefab_edit_save");
        if (!ps.Save())
            throw new GuiOpError("invalid_operation", $"Failed to save prefab '{ps.assetPath}'.");
    }

    static void SaveActivePrefabStageOrThrow()
    {
        RequireEditModeOp("prefab_edit_save");
        var stage = ActivePreviewStage;
        if (stage == null)
            throw new GuiOpError("invalid_operation", "No Prefab Stage is currently open.");
        if (stage is ModelAssetPreviewStage)
            throw new GuiOpError("read_only", $"Model asset '{stage.assetPath}' is read-only and cannot be saved from Prefab Stage.");
        if (stage is not PrefabStage ps)
            throw new GuiOpError("invalid_operation", "Current stage does not support saving.");
        SavePrefabStageOrThrow(ps);
    }

    static void SaveActivePrefabStageIfDirtyOrThrow()
    {
        if (ActivePreviewStage is PrefabStage ps && ps.isValid && ps.hasUnsavedChanges)
            SavePrefabStageOrThrow(ps);
    }

    static void SaveDirtyPrefabStagesAboveOrThrow(int keepIndex)
    {
        var history = StageNavigationManager.instance.stageHistory;
        for (int i = history.Count - 1; i > keepIndex; i--)
        {
            if (history[i] is PrefabStage ps && ps.isValid && ps.hasUnsavedChanges)
                SavePrefabStageOrThrow(ps);
        }
    }

    static BinVal? OpPrefabEditSave()
    {
        SaveActivePrefabStageOrThrow();
        InvalidateAssetPreviewObjectCache();
        return null;
    }

    static BinVal? OpPrefabEditClose(ReadOnlySpan<byte> req, ref int pos)
    {
        ClearSceneDragPreviewState();
        bool saveBeforeExit = pos < req.Length && ReadBool(req, ref pos);
        var snm = StageNavigationManager.instance;
        if (snm.currentStage is MainStage)
            return null;
        if (saveBeforeExit)
            SaveActivePrefabStageIfDirtyOrThrow();
        snm.NavigateBack(StageNavigationManager.Analytics.ChangeType.NavigateBackViaHierarchyHeaderLeftArrow);
        if (snm.currentStage is MainStage)
        {
            RestoreMainStageContext(clearSaved: true);
        }
        else if (ActiveStageRoot is GameObject root && !root.m_Destroyed)
        {
            Selection.activeGameObject = root;
            EditModeView.UpdatePivotFromSelection();
            EditModeView.Focus(root, null, null, null);
        }
        SceneRegistry.BumpHierarchyRevision();
        return null;
    }

    static BinVal? OpStageNavigateTo(ReadOnlySpan<byte> req, ref int pos)
    {
        ClearSceneDragPreviewState();
        int targetIndex = (int)ReadU32(req, ref pos);
        bool saveBeforeExit = pos < req.Length && ReadBool(req, ref pos);
        var snm = StageNavigationManager.instance;
        var history = snm.stageHistory;
        if (targetIndex < 0 || targetIndex >= history.Count)
            throw new GuiOpError("invalid_argument", $"Stage index {targetIndex} is out of range (count={history.Count}).");
        if (saveBeforeExit && !ReferenceEquals(snm.currentStage, history[targetIndex]))
            SaveDirtyPrefabStagesAboveOrThrow(targetIndex);
        if (targetIndex == 0)
        {
            CloseGuiPrefabStage(restoreContext: true);
            return null;
        }
        var targetStage = history[targetIndex];
        if (!ReferenceEquals(snm.currentStage, targetStage))
        {
            snm.SwitchToStage(targetStage, setAsFirstItemAfterMainStage: false, StageNavigationManager.Analytics.ChangeType.NavigateViaBreadcrumb);
            if (ActiveStageRoot is GameObject root && !root.m_Destroyed)
            {
                Selection.activeGameObject = root;
                EditModeView.UpdatePivotFromSelection();
                EditModeView.Focus(root, null, null, null);
            }
            SceneRegistry.BumpHierarchyRevision();
        }
        return null;
    }

    static BinVal? OpPrefabStageSetOptions(ReadOnlySpan<byte> req, ref int pos)
    {
        byte contextMode = ReadU8(req, ref pos);
        byte autoSave = ReadU8(req, ref pos);
        var snm = StageNavigationManager.instance;
        if (contextMode <= 2)
            snm.contextRenderMode = (StageUtility.ContextRenderMode)contextMode;
        if (autoSave <= 1)
        {
            bool enable = autoSave != 0;
            snm.autoSave = enable;
            if (enable && snm.currentStage is PrefabStage ps && ps.isValid && ps.hasUnsavedChanges)
                ps.Save();
        }
        return null;
    }

    internal static byte[] ExecuteGuiOpBytesForTests(int opCode, byte[]? reqBytes = null)
    {
        byte* outPtr = null;
        int outLen = 0;
        int rc;
        if (reqBytes != null && reqBytes.Length > 0)
        {
            fixed (byte* reqPtr = reqBytes)
                rc = ExecuteGuiOpCore(opCode, reqPtr, reqBytes.Length, &outPtr, &outLen);
        }
        else
        {
            rc = ExecuteGuiOpCore(opCode, null, 0, &outPtr, &outLen);
        }
        if (rc != 0) throw new InvalidOperationException($"ExecuteGuiOp returned {rc}");
        try
        {
            if (outPtr == null || outLen <= 0) return Array.Empty<byte>();
            var copy = new byte[outLen];
            new ReadOnlySpan<byte>(outPtr, outLen).CopyTo(copy);
            return copy;
        }
        finally { FreeBufferCore(outPtr); }
    }

    internal static byte[] ReadAssetListBytesForTests(int limit = 5000)
    {
        byte* outPtr = null;
        int outLen = 0;
        int rc = ReadAssetListCore(limit, &outPtr, &outLen);
        if (rc != 0) throw new InvalidOperationException($"ReadAssetList returned {rc}");
        try
        {
            if (outPtr == null || outLen <= 0) return Array.Empty<byte>();
            var copy = new byte[outLen];
            new ReadOnlySpan<byte>(outPtr, outLen).CopyTo(copy);
            return copy;
        }
        finally { FreeBufferCore(outPtr); }
    }

    internal static byte[] ReadHierarchyBytesForTests()
    {
        byte* outPtr = null;
        int outLen = 0;
        int rc = ReadHierarchyCore(&outPtr, &outLen);
        if (rc != 0) throw new InvalidOperationException($"ReadHierarchy returned {rc}");
        try
        {
            if (outPtr == null || outLen <= 0) return Array.Empty<byte>();
            var copy = new byte[outLen];
            new ReadOnlySpan<byte>(outPtr, outLen).CopyTo(copy);
            return copy;
        }
        finally { FreeBufferCore(outPtr); }
    }

    internal static byte[] ReadStatusBytesForTests()
    {
        byte* outPtr = null;
        int outLen = 0;
        int rc = ReadStatusCore(&outPtr, &outLen);
        if (rc != 0) throw new InvalidOperationException($"ReadStatus returned {rc}");
        try
        {
            if (outPtr == null || outLen <= 0) return Array.Empty<byte>();
            var copy = new byte[outLen];
            new ReadOnlySpan<byte>(outPtr, outLen).CopyTo(copy);
            return copy;
        }
        finally { FreeBufferCore(outPtr); }
    }

    // ── Assets ────────────────────────────────────────────────────────────────────────────────

    static BinVal OpAssetFind(ReadOnlySpan<byte> req, ref int pos)
    {
        string? query = ReadOptStr(req, ref pos);
        string? typeFilter = ReadOptStr(req, ref pos);
        int limit = Math.Clamp(ReadI32(req, ref pos), 1, 5000);

        var parts = new List<string>(2);
        if (!string.IsNullOrEmpty(query)) parts.Add(query);
        if (!string.IsNullOrEmpty(typeFilter)) parts.Add("t:" + typeFilter);
        string filter = string.Join(" ", parts);
        var guids = AssetDatabase.FindAssets(filter);
        int count = Math.Min(guids.Length, limit);
        var results = new List<BinVal>(count);
        for (int i = 0; i < count; i++)
        {
            var p = AssetDatabase.GUIDToAssetPath(guids[i]);
            if (!string.IsNullOrEmpty(p))
                results.Add(BuildAssetSummaryBinVal(p, guids[i]));
        }
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["total"] = BinVal.I64(guids.Length),
            ["assets"] = BinVal.Arr(results),
        });
    }

    static BinVal OpAssetInfo(ReadOnlySpan<byte> req, ref int pos)
    {
        string path = ValidateGuiReadPath(ReadUtf8(req, ref pos));
        if (string.IsNullOrEmpty(path) || !AssetDatabase.AssetPathExists(path))
            throw new GuiOpError("not_found", $"Asset '{path}' does not exist.");
        string guid = AssetDatabase.AssetPathToGUID(path);
        var info = BuildAssetSummaryBinVal(path, guid);
        var importer = AssetImporter.GetAtPath(path);
        info.ObjVal!["importerType"] = BinVal.Str(importer?.GetType().FullName);
        var mainAsset = AssetDatabase.LoadMainAssetAtPath(path);
        var labels = new List<BinVal>();
        if (mainAsset != null)
            foreach (var l in AssetDatabase.GetLabels(mainAsset))
                labels.Add(BinVal.Str(l));
        info.ObjVal["labels"] = BinVal.Arr(labels);
        var deps = new List<BinVal>();
        foreach (var dep in AssetDatabase.GetDependencies(path, recursive: true))
            if (!string.Equals(dep, path, StringComparison.OrdinalIgnoreCase))
                deps.Add(BinVal.Str(dep));
        info.ObjVal["dependencies"] = BinVal.Arr(deps);
        return info;
    }

    static BinVal OpAssetPropertyGet(ReadOnlySpan<byte> req, ref int pos)
    {
        string path = ValidateGuiReadPath(ReadUtf8(req, ref pos));
        var asset = AssetDatabase.LoadMainAssetAtPath(path);
        if (asset == null)
            throw new GuiOpError("not_found", $"Could not load asset at '{path}'.");
        using var so = new SerializedObject(asset);
        so.Update();
        var props = new List<BinVal>();
        var it = so.GetIterator();
        bool enterChildren = true;
        while (it.NextVisible(enterChildren))
        {
            enterChildren = false;
            props.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["propertyPath"] = BinVal.Str(it.propertyPath ?? ""),
                ["name"] = BinVal.Str(it.name ?? ""),
                ["propertyType"] = BinVal.Str(it.propertyType.ToString()),
                ["typeName"] = BinVal.Str(it.type ?? ""),
                ["isArray"] = BinVal.Bool(it.isArray && it.propertyType != SerializedPropertyType.String),
                ["value"] = SerializePropertyBinVal(it),
            }));
        }
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["targetId"] = BinVal.Str(MakeObjectHandle(asset)),
            ["targetType"] = BinVal.Str(asset.GetType().FullName ?? asset.GetType().Name),
            ["properties"] = BinVal.Arr(props),
        });
    }

    static bool TryFindMatShaderPropType(Material mat, string propName, out ShaderPropertyType propType)
    {
        propType = default;
        if (mat == null || string.IsNullOrEmpty(propName) || propName.Contains('.')) return false;
        var shader = mat.shader;
        if (shader != null && !shader.m_Destroyed)
        {
            int idx = shader.FindPropertyIndex(propName);
            if (idx >= 0) { propType = shader.GetPropertyType(idx); return true; }
        }
        if (mat.HasProperty(propName))
        {
            if (mat.HasColor(propName)) { propType = ShaderPropertyType.Color; return true; }
            if (mat.HasFloat(propName)) { propType = ShaderPropertyType.Float; return true; }
            if (mat.HasVector(propName)) { propType = ShaderPropertyType.Vector; return true; }
            if (mat.HasTexture(propName)) { propType = ShaderPropertyType.Texture; return true; }
            if (mat.HasInteger(propName)) { propType = ShaderPropertyType.Int; return true; }
        }
        return false;
    }

    static BinVal? OpAssetPropertySet(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("asset_property_set");
        RequireWritableProjectOp("asset_property_set");
        string path = ValidateGuiAssetPath(ReadUtf8(req, ref pos));
        string propPath = ReadUtf8(req, ref pos);
        var val = ReadBinVal(req, ref pos);
        bool save = ReadBool(req, ref pos);

        var asset = AssetDatabase.LoadMainAssetAtPath(path);
        if (asset == null)
            throw new GuiOpError("not_found", $"Could not load asset at '{path}'.");

        if (asset is Material mat && TryFindMatShaderPropType(mat, propPath, out var pt))
        {
            Undo.RecordObject(mat, $"Set Material {propPath}");
            switch (pt)
            {
                case ShaderPropertyType.Color: mat.SetColor(propPath, ParseBinColor(val, propPath)); break;
                case ShaderPropertyType.Vector: mat.SetVector(propPath, ParseBinVec4(val, propPath)); break;
                case ShaderPropertyType.Float:
                case ShaderPropertyType.Range: mat.SetFloat(propPath, val.AsFloat() ?? 0f); break;
                case ShaderPropertyType.Int: mat.SetInteger(propPath, val.AsInt() ?? 0); break;
                case ShaderPropertyType.Texture:
                {
                    var obj = ResolveBinObjectRef(val, typeof(Texture));
                    if (obj != null && obj is not Texture)
                        throw new GuiOpError("type_mismatch", $"Material texture '{propPath}' expects a Texture.");
                    mat.SetTexture(propPath, obj as Texture);
                    break;
                }
            }
        }
        else
        {
            WriteSerializedPropertyBin(asset, propPath, val, withUndo: true);
        }

        EditorUtility.SetDirty(asset);
        if (save) AssetDatabase.SaveAssetIfDirty(asset);
        return null;
    }

    static BinVal? OpAssetCreate(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("asset_create");
        RequireWritableProjectOp("asset_create");
        string kind = ReadUtf8(req, ref pos).ToLowerInvariant();
        string path = ValidateGuiAssetPath(ReadUtf8(req, ref pos));
        string? shaderName = ReadOptStr(req, ref pos);
        string? contents = ReadOptStr(req, ref pos);
        string? typeName = ReadOptStr(req, ref pos);

        switch (kind)
        {
            case "folder":
                EnsureGuiFolderPath(path);
                return null;
            case "material":
            {
                EnsureGuiParentFolderExists(path);
                string sh = string.IsNullOrEmpty(shaderName) ? "Standard" : shaderName;
                var shader = Shader.Find(sh) ?? throw new GuiOpError("not_found", $"Shader '{sh}' not found.");
                var mat = new Material(shader) { name = Path.GetFileNameWithoutExtension(path) };
                AssetDatabase.CreateAsset(mat, path);
                AssetDatabase.SaveAssets();
                return null;
            }
            case "scriptableobject":
            {
                if (string.IsNullOrEmpty(typeName))
                    throw new GuiOpError("invalid_argument", "Missing ScriptableObject typeName.");
                var type = ResolveManagedType(typeName, typeof(ScriptableObject));
                EnsureGuiParentFolderExists(path);
                var inst = ScriptableObject.CreateInstance(type) ?? throw new GuiOpError("invalid_operation", $"Failed to create {type.FullName}.");
                inst.name = Path.GetFileNameWithoutExtension(path);
                AssetDatabase.CreateAsset(inst, path);
                AssetDatabase.SaveAssets();
                return null;
            }
            case "animationclip":
            {
                EnsureGuiParentFolderExists(path);
                var clip = new AnimationClip { name = Path.GetFileNameWithoutExtension(path) };
                AssetDatabase.CreateAsset(clip, path);
                AssetDatabase.SaveAssets();
                return null;
            }
            case "prefab":
            {
                EnsureGuiParentFolderExists(path);
                var temp = new GameObject(Path.GetFileNameWithoutExtension(path));
                try
                {
                    PrefabUtility.SaveAsPrefabAsset(temp, path, out bool ok);
                    if (!ok) throw new GuiOpError("save_failed", $"Failed to create prefab '{path}'.");
                }
                finally { Object.DestroyImmediate(temp); }
                return null;
            }
            case "script":
            case "text":
            {
                EnsureGuiParentFolderExists(path);
                var full = Path.Combine(ProjectInfo.ProjectPath, path);
                if (File.Exists(full))
                    throw new GuiOpError("already_exists", $"File '{path}' already exists.");
                string body = contents ?? (kind == "script"
                    ? $"using UnityEngine;\n\npublic class {Path.GetFileNameWithoutExtension(path)} : MonoBehaviour\n{{\n}}\n"
                    : "");
                File.WriteAllText(full, body);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                return null;
            }
            case "shader":
            case "unlitshader":
            {
                EnsureGuiParentFolderExists(path);
                var full = Path.Combine(ProjectInfo.ProjectPath, path);
                if (File.Exists(full))
                    throw new GuiOpError("already_exists", $"File '{path}' already exists.");
                string shName = Path.GetFileNameWithoutExtension(path);
                string body = contents ?? (kind == "unlitshader"
                    ? $"Shader \"Unlit/{shName}\"\n{{\n    Properties\n    {{\n        _MainTex (\"Texture\", 2D) = \"white\" {{}}\n    }}\n    SubShader\n    {{\n        Tags {{ \"RenderType\"=\"Opaque\" }}\n        LOD 100\n        Pass\n        {{\n            CGPROGRAM\n            #pragma vertex vert\n            #pragma fragment frag\n            #include \"UnityCG.cginc\"\n            struct appdata {{ float4 vertex : POSITION; float2 uv : TEXCOORD0; }};\n            struct v2f {{ float2 uv : TEXCOORD0; float4 vertex : SV_POSITION; }};\n            sampler2D _MainTex;\n            float4 _MainTex_ST;\n            v2f vert (appdata v) {{ v2f o; o.vertex = UnityObjectToClipPos(v.vertex); o.uv = TRANSFORM_TEX(v.uv, _MainTex); return o; }}\n            fixed4 frag (v2f i) : SV_Target {{ return tex2D(_MainTex, i.uv); }}\n            ENDCG\n        }}\n    }}\n}}\n"
                    : $"Shader \"Custom/{shName}\"\n{{\n    Properties\n    {{\n        _Color (\"Color\", Color) = (1,1,1,1)\n        _MainTex (\"Albedo (RGB)\", 2D) = \"white\" {{}}\n        _Glossiness (\"Smoothness\", Range(0,1)) = 0.5\n        _Metallic (\"Metallic\", Range(0,1)) = 0.0\n    }}\n    SubShader\n    {{\n        Tags {{ \"RenderType\"=\"Opaque\" }}\n        LOD 200\n        CGPROGRAM\n        #pragma surface surf Standard fullforwardshadows\n        #pragma target 3.0\n        sampler2D _MainTex;\n        struct Input {{ float2 uv_MainTex; }};\n        half _Glossiness;\n        half _Metallic;\n        fixed4 _Color;\n        void surf (Input IN, inout SurfaceOutputStandard o)\n        {{\n            fixed4 c = tex2D (_MainTex, IN.uv_MainTex) * _Color;\n            o.Albedo = c.rgb;\n            o.Metallic = _Metallic;\n            o.Smoothness = _Glossiness;\n            o.Alpha = c.a;\n        }}\n        ENDCG\n    }}\n    FallBack \"Diffuse\"\n}}\n");
                File.WriteAllText(full, body);
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
                return null;
            }
            default:
                throw new GuiOpError("invalid_argument", $"Unsupported asset kind '{kind}'.");
        }
    }

    static BinVal? OpAssetCopy(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("asset_copy");
        RequireWritableProjectOp("asset_copy");
        string src = ValidateGuiAssetPath(ReadUtf8(req, ref pos), "sourcePath");
        string dst = ValidateGuiAssetPath(ReadUtf8(req, ref pos), "destPath");
        if (!AssetDatabase.AssetPathExists(src))
            throw new GuiOpError("not_found", $"Source asset '{src}' does not exist.");
        EnsureGuiParentFolderExists(dst);
        if (!AssetDatabase.CopyAsset(src, dst))
            throw new GuiOpError("invalid_operation", $"Failed to copy '{src}' to '{dst}'.");
        return null;
    }

    static BinVal? OpAssetMove(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("asset_move");
        RequireWritableProjectOp("asset_move");
        string src = ValidateGuiAssetPath(ReadUtf8(req, ref pos), "sourcePath");
        string dst = ValidateGuiAssetPath(ReadUtf8(req, ref pos), "destPath");
        if (!AssetDatabase.AssetPathExists(src))
            throw new GuiOpError("not_found", $"Source asset '{src}' does not exist.");
        EnsureGuiParentFolderExists(dst);
        string err = AssetDatabase.MoveAsset(src, dst);
        if (!string.IsNullOrEmpty(err))
            throw new GuiOpError("invalid_operation", $"Failed to move '{src}' to '{dst}': {err}");
        return null;
    }

    static BinVal? OpAssetDelete(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("asset_delete");
        RequireWritableProjectOp("asset_delete");
        string path = ValidateGuiAssetPath(ReadUtf8(req, ref pos));
        if (!AssetDatabase.AssetPathExists(path))
            throw new GuiOpError("not_found", $"Asset '{path}' does not exist.");
        if (!AssetDatabase.DeleteAsset(path))
            throw new GuiOpError("invalid_operation", $"Failed to delete '{path}'.");
        return null;
    }

    static BinVal? OpAssetRefresh()
    {
        AssetDatabase.Refresh(ImportAssetOptions.ForceUpdate);
        return null;
    }

    static BinVal? OpAssetReimport(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireWritableProjectOp("asset_reimport");
        string path = ValidateGuiAssetPath(ReadUtf8(req, ref pos));
        if (!AssetDatabase.AssetPathExists(path))
            throw new GuiOpError("not_found", $"Asset '{path}' does not exist.");
        AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceUpdate);
        InvalidateAssetPreviewObjectCache(path);
        s_SpriteMetaSubAssetCache.Remove(path);
        return null;
    }

    // Cached O(1) check for whether a texture asset's .meta configures textureType: 8 (Sprite),
    // keyed by asset path + .meta LastWriteTimeUtc ticks so ReadAssetList never loads textures.
    static readonly Dictionary<string, (long MetaTicks, bool HasSubAssets)> s_SpriteMetaSubAssetCache =
        new(StringComparer.OrdinalIgnoreCase);

    static bool AssetMayHaveSubAssets(string assetPath)
    {
        if (string.IsNullOrEmpty(assetPath)) return false;
        string ext = Path.GetExtension(assetPath);
        if (string.IsNullOrEmpty(ext)) return false;
        if (ext.Equals(".fbx", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".obj", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".glb", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gltf", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".dae", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".3ds", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".blend", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".controller", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".otf", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".spriteatlas", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".spriteatlasv2", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        if (ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tga", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".psd", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tiff", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase))
        {
            return TextureMetaIsSprite(assetPath);
        }
        return false;
    }

    static bool TextureMetaIsSprite(string assetPath)
    {
        try
        {
            string full = ResolveProjectAbsolutePath(assetPath);
            string metaPath = full + ".meta";
            if (!File.Exists(metaPath)) return false;
            long ticks = File.GetLastWriteTimeUtc(metaPath).Ticks;
            if (s_SpriteMetaSubAssetCache.TryGetValue(assetPath, out var cached) && cached.MetaTicks == ticks)
                return cached.HasSubAssets;
            bool isSprite = false;
            using (var sr = new StreamReader(metaPath))
            {
                string? line;
                int linesRead = 0;
                while ((line = sr.ReadLine()) != null && linesRead < 160)
                {
                    linesRead++;
                    int idx = line.IndexOf("textureType:", StringComparison.Ordinal);
                    if (idx >= 0)
                    {
                        var val = line.AsSpan(idx + "textureType:".Length).Trim();
                        isSprite = val.SequenceEqual("8");
                        break;
                    }
                }
            }
            if (s_SpriteMetaSubAssetCache.Count > 16384)
                s_SpriteMetaSubAssetCache.Clear();
            s_SpriteMetaSubAssetCache[assetPath] = (ticks, isSprite);
            return isSprite;
        }
        catch
        {
            return false;
        }
    }

    static BinVal OpAssetSubAssetsGet(ReadOnlySpan<byte> req, ref int pos)
    {
        string path = ValidateGuiReadPath(ReadUtf8(req, ref pos), "assetPath");
        if (string.IsNullOrEmpty(path) || !AssetDatabase.AssetPathExists(path))
            throw new GuiOpError("not_found", $"Asset '{path}' does not exist.");

        var reps = AssetDatabase.LoadAllAssetRepresentationsAtPath(path);
        var list = new List<BinVal>(reps.Length);
        var seen = new HashSet<int>(reps.Length);
        for (int i = 0; i < reps.Length; i++)
        {
            var sub = reps[i];
            if (sub == null || sub.m_Destroyed) continue;
            int instId = sub.GetInstanceID();
            if (!seen.Add(instId)) continue;
            var t = sub.GetType();
            long fileId = GetLocalFileId(sub);
            list.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["name"] = BinVal.Str(string.IsNullOrEmpty(sub.name) ? t.Name : sub.name),
                ["typeName"] = BinVal.Str(t.FullName ?? t.Name),
                ["shortType"] = BinVal.Str(t.Name),
                ["instanceId"] = BinVal.I64(instId),
                ["localFileId"] = BinVal.I64(fileId),
                ["objectId"] = BinVal.Str(MakeObjectHandle(sub)),
                ["assetPath"] = BinVal.Str(path),
            }));
        }

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["path"] = BinVal.Str(path),
            ["subAssets"] = BinVal.Arr(list),
        });
    }

    // ── Menus & Custom Windows ────────────────────────────────────────────────────────────────

    static void ExecuteMenuList(ReadOnlySpan<byte> req, ref int pos, byte** outPtr, int* outLen)
    {
        bool includeDisabled = pos >= req.Length || ReadBool(req, ref pos);
        var items = Menu.GetMenuItems("", includeSeparators: false, localized: false);
        var entries = new List<(string Path, string DisplayLabel, int Priority, byte Flags, byte Modifiers, ushort Key)>(items.Length);
        foreach (var item in items)
        {
            if (string.IsNullOrEmpty(item.path)) continue;
            // CONTEXT/... validators expect a target component in MenuCommand.context and are
            // only invoked when a context menu is opened on a matching target, never during
            // top menu-bar discovery; internal roots are likewise omitted from the menu bar.
            if (Menu.IsContextMenuPath(item.path) || Menu.IsInternalMenuPath(item.path)) continue;
            bool enabled = Menu.GetEnabledForGui(item.path);
            if (!includeDisabled && !enabled) continue;
            bool isChecked = Menu.GetChecked(item.path);
            Menu.TryGetItemMetaInternal(item.path, out string rawHotkey, out bool isBuiltin);
            byte modifiers = 0;
            ushort keyCode = 0;
            if (!string.IsNullOrEmpty(rawHotkey))
                Menu.TryParseMenuShortcut(rawHotkey, out modifiers, out keyCode);
            string displayLabel = Menu.GetDisplayLabel(item.path);
            byte flags = 0;
            if (enabled) flags |= 0x01;
            if (isChecked) flags |= 0x02;
            if (isBuiltin) flags |= 0x04;
            entries.Add((item.path, displayLabel, item.priority, flags, modifiers, keyCode));
        }

        s_Scratch.SetLength(0);
        using (var w = new BinaryWriter(s_Scratch, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            w.Write(MagicOpResp);
            w.Write((byte)0); // status = Ok
            w.Write(MagicMenuList);
            w.Write(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                WriteUtf8(w, e.Path);
                WriteUtf8(w, e.DisplayLabel);
                w.Write(e.Priority);
                w.Write(e.Flags);
                w.Write(e.Modifiers);
                w.Write(e.Key);
            }
            w.Flush();
        }
        ExportBuffer(s_Scratch, outPtr, outLen);
    }

    static BinVal? OpMenuExecute(ReadOnlySpan<byte> req, ref int pos)
    {
        string path = ReadUtf8(req, ref pos);
        if (!Menu.MenuItemExists(path))
            throw new GuiOpError("not_found", $"Menu item '{path}' does not exist.");
        EditorApplication.ExecuteMenuItem(path);
        return null;
    }

    static BinVal? OpCustomWindowClose(ReadOnlySpan<byte> req, ref int pos)
    {
        int instanceId = ReadI32(req, ref pos);
        var open = EditorWindow.OpenWindows;
        for (int i = 0; i < open.Count; i++)
        {
            var w = open[i];
            if (w != null && !w.m_Destroyed && w.GetInstanceID() == instanceId)
            {
                w.Close();
                return null;
            }
        }
        return null;
    }

    static BinVal? OpOpenSpriteEditor(ReadOnlySpan<byte> req, ref int pos)
    {
        string assetPath = ReadUtf8(req, ref pos);
        if (!string.IsNullOrEmpty(assetPath))
        {
            string validated = ValidateGuiReadPath(assetPath, "assetPath");
            var tex = AssetDatabase.LoadAssetAtPath<Texture2D>(validated)
                ?? AssetDatabase.LoadMainAssetAtPath(validated);
            if (tex != null)
                Selection.activeObject = tex;
        }
        const string menuPath = "Window/2D/Sprite Editor";
        if (!Menu.MenuItemExists(menuPath))
            throw new GuiOpError("not_found", "Sprite Editor menu item is not registered in this project.");
        EditorApplication.ExecuteMenuItem(menuPath);
        return null;
    }
}
