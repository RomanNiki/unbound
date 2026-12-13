using System;
using System.Collections.Generic;
using System.IO;
using Unbound.Runtime;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using EditModeView = Unbound.Editor.EditModeView;
using EditorSession = Unbound.Editor.EditorSession;

namespace Unbound.Host;

public static unsafe partial class EditorGuiNativeBridge
{
    static GameObject? s_GuiPrefabStageRoot;
    static string? s_GuiPrefabStageAssetPath;
    static bool s_GuiPrefabStageReadOnly;
    static bool s_GuiPrefabStageDirty;
    static Scene s_GuiPrefabStageModelScene;
    static int[]? s_GuiPrefabStagePrevSelectionIds;
    static Vector3 s_GuiPrefabStageSavedCamPos;
    static Quaternion s_GuiPrefabStageSavedCamRot;
    static bool s_GuiPrefabStageHasSavedCam;
    static readonly List<(Renderer Renderer, bool PrevForceOff)> s_GuiPrefabStageHiddenRenderers = new();

    static bool HasActiveGuiPrefabStage
    {
        get
        {
            if (s_GuiPrefabStageRoot is null) return false;
            if (s_GuiPrefabStageRoot.m_Destroyed)
            {
                CloseGuiPrefabStage(restoreContext: false);
                return false;
            }
            return true;
        }
    }

    static bool IsObjectInReadOnlyPrefabStage(Object? target)
    {
        if (!HasActiveGuiPrefabStage || !s_GuiPrefabStageReadOnly || s_GuiPrefabStageRoot == null)
            return false;
        if (target == null) return true;
        GameObject? go = target as GameObject ?? (target as Component)?.m_GameObject;
        return go != null && go.m_Scene == s_GuiPrefabStageRoot.m_Scene;
    }

    static void IsolatePrefabStageRenderers(SceneHandle stageSceneHandle)
    {
        RestorePrefabStageRenderers();
        foreach (var renderer in RenderRegistry.Renderers)
        {
            if (renderer == null || renderer.m_Destroyed) continue;
            var go = renderer.m_GameObject;
            if (go == null || go.m_Destroyed) continue;
            if (go.m_Scene == stageSceneHandle) continue;
            s_GuiPrefabStageHiddenRenderers.Add((renderer, renderer.forceRenderingOff));
            renderer.forceRenderingOff = true;
        }
    }

    static void RestorePrefabStageRenderers()
    {
        for (int i = 0; i < s_GuiPrefabStageHiddenRenderers.Count; i++)
        {
            var (renderer, prevForceOff) = s_GuiPrefabStageHiddenRenderers[i];
            if (renderer != null && !renderer.m_Destroyed)
                renderer.forceRenderingOff = prevForceOff;
        }
        s_GuiPrefabStageHiddenRenderers.Clear();
    }

    static void CloseGuiPrefabStage(bool restoreContext = false, bool preserveSavedContext = false)
    {
        RestorePrefabStageRenderers();

        var prev = s_GuiPrefabStageRoot;
        bool hadStage = prev is not null;
        bool wasReadOnly = s_GuiPrefabStageReadOnly;
        var modelScene = s_GuiPrefabStageModelScene;
        s_GuiPrefabStageRoot = null;
        s_GuiPrefabStageAssetPath = null;
        s_GuiPrefabStageReadOnly = false;
        s_GuiPrefabStageDirty = false;
        s_GuiPrefabStageModelScene = default;

        if (hadStage && !prev!.m_Destroyed)
        {
            try
            {
                if (wasReadOnly)
                    Object.DestroyImmediate(prev);
                else
                    PrefabUtility.UnloadPrefabContents(prev);
            }
            catch (Exception e) { Debug.LogWarning($"Unbound: closing GUI prefab stage: {e.Message}"); }
        }
        if (wasReadOnly && modelScene.IsValid())
        {
            try { UnityEditor.SceneManagement.EditorSceneManager.ClosePreviewScene(modelScene); }
            catch (Exception e) { Debug.LogWarning($"Unbound: closing GUI model preview scene: {e.Message}"); }
        }

        if (restoreContext && hadStage)
        {
            if (s_GuiPrefabStageHasSavedCam)
            {
                var cam = EditModeView.EnsureCamera();
                if (cam != null && !cam.m_Destroyed)
                {
                    cam.transform.position = s_GuiPrefabStageSavedCamPos;
                    cam.transform.rotation = s_GuiPrefabStageSavedCamRot;
                    EditModeView.SyncFromCameraTransform();
                }
            }
            if (s_GuiPrefabStagePrevSelectionIds != null)
            {
                var restored = new List<Object>(s_GuiPrefabStagePrevSelectionIds.Length);
                for (int i = 0; i < s_GuiPrefabStagePrevSelectionIds.Length; i++)
                {
                    if (ObjectRegistry.FindById(s_GuiPrefabStagePrevSelectionIds[i]) is Object obj && !obj.m_Destroyed)
                        restored.Add(obj);
                }
                Selection.objects = restored.ToArray();
            }
            else
            {
                Selection.objects = Array.Empty<Object>();
            }
            EditModeView.UpdatePivotFromSelection();
        }
        if (!preserveSavedContext)
        {
            s_GuiPrefabStagePrevSelectionIds = null;
            s_GuiPrefabStageHasSavedCam = false;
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
        if (HasActiveGuiPrefabStage && s_GuiPrefabStageRoot != null)
        {
            if (s_GuiPrefabStageReadOnly)
                throw new GuiOpError("read_only", "Cannot instantiate prefabs inside a read-only Model Asset preview.");
            parentGo ??= s_GuiPrefabStageRoot;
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
        if (mods != null)
        {
            foreach (var m in mods)
            {
                if (m == null) continue;
                string path = m.propertyPath ?? "";
                string? instanceObjId = null;
                if (m.target != null && sourceToInstance.TryGetValue(m.target, out var instObj) && instObj != null && !instObj.m_Destroyed)
                    instanceObjId = MakeObjectHandle(instObj);
                propMods.Add(BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["targetName"] = BinVal.Str(m.target?.name),
                    ["targetType"] = BinVal.Str(m.target?.GetType().Name),
                    ["componentType"] = BinVal.Str(m.target?.GetType().FullName),
                    ["instanceObjectId"] = BinVal.Str(instanceObjId),
                    ["propertyPath"] = BinVal.Str(path),
                    ["value"] = BinVal.Str(m.value),
                    ["objectReference"] = SerializeObjectRefBinVal(m.objectReference),
                }));
            }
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
            ["hasOverrides"] = BinVal.Bool(hasOverrides),
            ["propertyModifications"] = BinVal.Arr(propMods),
            ["objectOverrides"] = BinVal.Arr(objOverrides),
            ["addedComponents"] = BinVal.Arr(addedComps),
            ["removedComponents"] = BinVal.Arr(removedComps),
            ["addedGameObjects"] = BinVal.Arr(addedGos),
        });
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
            if (targetObj != null && !string.IsNullOrEmpty(propPath))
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
            if (targetObj != null && !string.IsNullOrEmpty(propPath))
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
        if (!AssetDatabase.AssetPathExists(assetPath))
            throw new GuiOpError("not_found", $"Prefab asset '{assetPath}' does not exist.");

        GameObject? root = null;
        bool readOnly = false;
        Scene modelScene = default;

        bool isPrefabFile = assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase);
        if (isPrefabFile)
        {
            root = PrefabUtility.LoadPrefabContents(assetPath);
        }
        else
        {
            var mainAsset = AssetDatabase.LoadMainAssetAtPath(assetPath) as GameObject;
            if (mainAsset != null)
            {
                var preview = SceneRegistry.CreatePreview(Path.GetFileNameWithoutExtension(assetPath), assetPath);
                var clone = Instantiation.Prepare(mainAsset, mainAsset, preview.Handle, "");
                Instantiation.Place(clone, null, preview.Handle, false, false, null, null);
                root = clone.RootGo;
                modelScene = new Scene(preview.Handle);
                readOnly = true;
            }
        }
        if (root == null)
            throw new GuiOpError("invalid_operation", $"Failed to load prefab contents for '{assetPath}'.");

        bool wasInPrefabStage = HasActiveGuiPrefabStage;
        if (!wasInPrefabStage)
        {
            var curSel = Selection.CurrentIdsSpan;
            s_GuiPrefabStagePrevSelectionIds = curSel.Length > 0 ? curSel.ToArray() : Array.Empty<int>();
            var cam = EditModeView.EnsureCamera();
            if (cam != null && !cam.m_Destroyed)
            {
                s_GuiPrefabStageSavedCamPos = cam.transform.position;
                s_GuiPrefabStageSavedCamRot = cam.transform.rotation;
                s_GuiPrefabStageHasSavedCam = true;
            }
        }
        else
        {
            CloseGuiPrefabStage(restoreContext: false, preserveSavedContext: true);
        }

        s_GuiPrefabStageRoot = root;
        s_GuiPrefabStageAssetPath = assetPath;
        s_GuiPrefabStageReadOnly = readOnly;
        s_GuiPrefabStageDirty = false;
        s_GuiPrefabStageModelScene = modelScene;

        IsolatePrefabStageRenderers(root.m_Scene);
        Selection.activeGameObject = root;
        EditModeView.UpdatePivotFromSelection();
        EditModeView.Focus(root, null, null, null);
        SceneRegistry.BumpHierarchyRevision();
        return null;
    }

    static BinVal? OpPrefabEditSave()
    {
        RequireEditModeOp("prefab_edit_save");
        if (!HasActiveGuiPrefabStage || s_GuiPrefabStageRoot == null || string.IsNullOrEmpty(s_GuiPrefabStageAssetPath))
            throw new GuiOpError("invalid_operation", "No Prefab Stage is currently open.");
        if (s_GuiPrefabStageReadOnly)
            throw new GuiOpError("read_only", $"Model asset '{s_GuiPrefabStageAssetPath}' is read-only and cannot be saved from Prefab Stage.");
        RequireWritableProjectOp("prefab_edit_save");
        PrefabUtility.SaveAsPrefabAsset(s_GuiPrefabStageRoot, s_GuiPrefabStageAssetPath, out bool saved);
        if (!saved)
            throw new GuiOpError("invalid_operation", $"Failed to save prefab '{s_GuiPrefabStageAssetPath}'.");
        s_GuiPrefabStageDirty = false;
        var stageScene = SceneRegistry.Get(s_GuiPrefabStageRoot.m_Scene);
        if (stageScene != null) stageScene.IsDirty = false;
        return null;
    }

    static BinVal? OpPrefabEditClose()
    {
        CloseGuiPrefabStage(restoreContext: true);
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
        return null;
    }

    // ── Menus & Custom Windows ────────────────────────────────────────────────────────────────

    static BinVal OpMenuList(ReadOnlySpan<byte> req, ref int pos)
    {
        bool includeDisabled = pos >= req.Length || ReadBool(req, ref pos);
        var items = Menu.GetMenuItems("", includeSeparators: false, localized: false);
        var arr = new List<BinVal>(items.Length);
        foreach (var item in items)
        {
            if (string.IsNullOrEmpty(item.path)) continue;
            bool enabled = Menu.GetEnabled(item.path);
            if (!includeDisabled && !enabled) continue;
            arr.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["path"] = BinVal.Str(item.path),
                ["priority"] = BinVal.I64(item.priority),
                ["enabled"] = BinVal.Bool(enabled),
                ["checked"] = BinVal.Bool(Menu.GetChecked(item.path)),
            }));
        }
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["count"] = BinVal.I64(arr.Count),
            ["items"] = BinVal.Arr(arr),
        });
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
}
