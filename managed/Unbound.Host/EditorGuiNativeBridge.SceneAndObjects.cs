using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
using EditModeView = Unbound.Editor.EditModeView;
using EditorSession = Unbound.Editor.EditorSession;

namespace Unbound.Host;

public static unsafe partial class EditorGuiNativeBridge
{
    static int? s_GuiUndoGroup;
    static string? s_GuiUndoGroupName;

    static void RequireEditModeOp(string opName)
    {
        if (EditorSession.IsPlaying)
            throw new GuiOpError("invalid_phase", $"'{opName}' is only allowed in Edit mode.");
    }

    static void RequireWritableProjectOp(string opName)
    {
        if (ProjectInfo.ReadOnly)
            throw new GuiOpError("invalid_operation", $"Cannot run '{opName}' in a read-only project.");
        if (string.IsNullOrEmpty(ProjectInfo.ProjectPath))
            throw new GuiOpError("invalid_operation", $"Project path is not set for '{opName}'.");
    }

    static string EffectiveGuiUndoName(string? explicitName, string defaultName) =>
        !string.IsNullOrEmpty(s_GuiUndoGroupName)
            ? s_GuiUndoGroupName
            : (!string.IsNullOrEmpty(explicitName) ? explicitName : defaultName);

    static int BeginGuiUndo(string? explicitName, string defaultName)
    {
        string groupName = EffectiveGuiUndoName(explicitName, defaultName);
        if (!s_GuiUndoGroup.HasValue)
        {
            Undo.IncrementCurrentGroup();
            Undo.SetCurrentGroupName(groupName);
        }
        return Undo.GetCurrentGroup();
    }

    static void EndGuiUndo(int group)
    {
        if (!s_GuiUndoGroup.HasValue)
            Undo.CollapseUndoOperations(group);
    }

    static bool IsGuiObjectInLiveScene(GameObject go)
    {
        if (go == null || go.m_Destroyed) return false;
        if (go.m_IsPrefabAsset) return true;
        var scene = SceneRegistry.Get(go.m_Scene);
        if (scene == null) return false;
        if (scene.IsPreview) return scene.IsLoaded;
        if (SceneRegistry.IsDontDestroyOnLoad(scene)) return true;
        return scene.IsLoaded && SceneRegistry.Loaded.Contains(scene);
    }

    static Object RequireObjectHandle(string? handle, string paramName = "id")
    {
        if (string.IsNullOrEmpty(handle))
            throw new GuiOpError("invalid_argument", $"Missing required handle '{paramName}'.");
        Object? obj = null;
        string? expectedPrefix = null;
        var parts = handle.Split(':');
        if (parts.Length == 3
            && (parts[0] == "go" || parts[0] == "comp" || parts[0] == "obj")
            && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long gen)
            && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
        {
            if (gen != EditorSession.SessionGeneration)
                throw new GuiOpError("stale_handle", $"Handle '{handle}' is from an older session generation.");
            expectedPrefix = parts[0];
            obj = ObjectRegistry.FindById(id);
        }
        else if (int.TryParse(handle, NumberStyles.Integer, CultureInfo.InvariantCulture, out int rawId))
        {
            obj = ObjectRegistry.FindById(rawId);
        }
        else
        {
            throw new GuiOpError("invalid_argument", $"Malformed object handle '{handle}' for '{paramName}'.");
        }

        if (obj == null || obj.m_Destroyed)
            throw new GuiOpError("stale_object_handle", $"Object '{handle}' no longer exists (destroyed, unloaded, or closed).");
        if (obj is GameObject goCheck && !IsGuiObjectInLiveScene(goCheck))
            throw new GuiOpError("stale_object_handle", $"GameObject '{handle}' belongs to a closed or unloaded scene.");
        if (obj is Component compCheck && (compCheck.m_GameObject == null || compCheck.m_GameObject.m_Destroyed || !IsGuiObjectInLiveScene(compCheck.m_GameObject)))
            throw new GuiOpError("stale_object_handle", $"Component '{handle}' belongs to a destroyed object or closed scene.");
        if (expectedPrefix == "go" && obj is not GameObject)
            throw new GuiOpError("type_mismatch", $"Handle '{handle}' expected a GameObject but resolved to {obj.GetType().Name}.");
        if (expectedPrefix == "comp" && obj is not Component)
            throw new GuiOpError("type_mismatch", $"Handle '{handle}' expected a Component but resolved to {obj.GetType().Name}.");
        return obj;
    }

    static GameObject RequireGameObjectHandle(string? handle, string paramName = "id")
    {
        var obj = RequireObjectHandle(handle, paramName);
        if (obj is GameObject go) return go;
        if (obj is Component c && c.m_GameObject != null && !c.m_GameObject.m_Destroyed) return c.m_GameObject;
        throw new GuiOpError("type_mismatch", $"Handle '{handle}' is {obj.GetType().Name}, expected GameObject.");
    }

    static Component RequireComponentHandle(string? handle, string paramName = "id")
    {
        var obj = RequireObjectHandle(handle, paramName);
        if (obj is Component c) return c;
        throw new GuiOpError("type_mismatch", $"Handle '{handle}' is {obj.GetType().Name}, expected Component.");
    }

    static SceneData ResolveSceneHandle(string? sceneArg, bool requireLoaded = true)
    {
        if (string.IsNullOrEmpty(sceneArg))
        {
            var active = SceneRegistry.Active;
            if (active != null && (!requireLoaded || active.IsLoaded))
                return active;
            foreach (var s in SceneRegistry.Loaded)
                if (s != null && !SceneRegistry.IsDontDestroyOnLoad(s) && (!requireLoaded || s.IsLoaded))
                    return s;
            throw new GuiOpError("not_found", "No open scene found.");
        }
        string normalized = sceneArg.Replace('\\', '/');
        foreach (var s in SceneRegistry.Loaded)
        {
            if (s == null || SceneRegistry.IsDontDestroyOnLoad(s)) continue;
            if (requireLoaded && !s.IsLoaded) continue;
            if (string.Equals(s.Path, normalized, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.Name, normalized, StringComparison.OrdinalIgnoreCase))
                return s;
        }
        throw new GuiOpError("not_found", $"Scene '{sceneArg}' is not open.");
    }

    static string BuildHierarchyPath(Transform? t)
    {
        if (t == null) return "";
        var parts = new List<string>(8);
        for (var cur = t; cur != null; cur = cur.parent)
            parts.Add(cur.name ?? "");
        parts.Reverse();
        return string.Join("/", parts);
    }

    static IEnumerable<Assembly> EnumerateLiveManagedAssemblies()
    {
        var seen = new HashSet<Assembly>();
        var core = typeof(GameObject).Assembly;
        if (seen.Add(core)) yield return core;
        foreach (var asm in GameDomain.Assemblies())
            if (asm != null && seen.Add(asm)) yield return asm;
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (asm == null || AssemblyLoadContext.GetLoadContext(asm) != AssemblyLoadContext.Default)
                continue;
            var asmName = asm.GetName().Name ?? "";
            if (asmName.StartsWith("System", StringComparison.Ordinal)
                || asmName.StartsWith("Microsoft", StringComparison.Ordinal)
                || asmName == "mscorlib"
                || asmName == "netstandard")
                continue;
            if (seen.Add(asm)) yield return asm;
        }
    }

    static Type ResolveManagedType(string typeName, Type? requiredBase = null)
    {
        if (string.IsNullOrWhiteSpace(typeName))
            throw new GuiOpError("invalid_argument", "Type name is empty.");

        var direct = GameDomain.ResolveType(typeName);
        if (direct != null && (requiredBase == null || requiredBase.IsAssignableFrom(direct)))
            return direct;

        var candidates = new List<Type>();
        void Scan(Assembly asm, StringComparison cmp)
        {
            foreach (var t in GameDomain.SafeTypes(asm))
            {
                if (t == null) continue;
                if (requiredBase != null && !requiredBase.IsAssignableFrom(t)) continue;
                if (string.Equals(t.FullName, typeName, cmp) || string.Equals(t.Name, typeName, cmp))
                    candidates.Add(t);
            }
        }

        foreach (var asm in EnumerateLiveManagedAssemblies())
            Scan(asm, StringComparison.Ordinal);
        if (candidates.Count == 0)
        {
            foreach (var asm in EnumerateLiveManagedAssemblies())
                Scan(asm, StringComparison.OrdinalIgnoreCase);
        }

        var exactFull = candidates.FirstOrDefault(t => string.Equals(t.FullName, typeName, StringComparison.OrdinalIgnoreCase));
        if (exactFull != null) return exactFull;
        var unityNs = candidates.FirstOrDefault(t => t.Namespace == "UnityEngine" || t.Namespace == "UnityEditor");
        if (unityNs != null) return unityNs;
        if (candidates.Count > 0) return candidates[0];
        throw new GuiOpError("not_found", $"Type '{typeName}' could not be resolved.");
    }

    static BinVal Vec3Arr(Vector3 v) => BinVal.Arr(new List<BinVal>
    {
        BinVal.F64(SafeFinite(v.x)), BinVal.F64(SafeFinite(v.y)), BinVal.F64(SafeFinite(v.z)),
    });

    static BinVal QuatArr(Quaternion q) => BinVal.Arr(new List<BinVal>
    {
        BinVal.F64(SafeFinite(q.x)), BinVal.F64(SafeFinite(q.y)), BinVal.F64(SafeFinite(q.z)), BinVal.F64(SafeFinite(q.w)),
    });

    static BinVal ColorArr(Color c) => BinVal.Arr(new List<BinVal>
    {
        BinVal.F64(SafeFinite(c.r)), BinVal.F64(SafeFinite(c.g)), BinVal.F64(SafeFinite(c.b)), BinVal.F64(SafeFinite(c.a)),
    });

    static BinVal BuildEditorCameraBinVal()
    {
        var cam = EditModeView.EnsureCamera();
        var t = cam.transform;
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["position"] = Vec3Arr(t.position),
            ["rotation"] = QuatArr(t.rotation),
            ["eulerAngles"] = Vec3Arr(t.eulerAngles),
            ["pivot"] = Vec3Arr(EditModeView.Pivot),
            ["fov"] = BinVal.F64(SafeFinite(cam.fieldOfView)),
            ["orthographic"] = BinVal.Bool(cam.orthographic),
            ["orthographicSize"] = BinVal.F64(SafeFinite(cam.orthographicSize)),
            ["nearClip"] = BinVal.F64(SafeFinite(cam.nearClipPlane)),
            ["farClip"] = BinVal.F64(SafeFinite(cam.farClipPlane)),
            ["backgroundColor"] = ColorArr(cam.backgroundColor),
            ["showGrid"] = BinVal.Bool(EditModeView.ShowGrid),
            ["gridPlane"] = BinVal.I64(EditModeView.GridPlane),
            ["gridOffset"] = Vec3Arr(EditModeView.GridOffset),
            ["consoleErrorPause"] = BinVal.Bool(EditModeView.ConsoleErrorPause),
            ["showSelectionOutline"] = BinVal.Bool(EditModeView.ShowSelectionOutline),
            ["showSelectionWire"] = BinVal.Bool(EditModeView.ShowSelectionWire),
            ["showColliders"] = BinVal.Bool(EditModeView.ShowColliders),
            ["showMarkers"] = BinVal.Bool(EditModeView.ShowMarkers),
            ["showGizmos"] = BinVal.Bool(EditModeView.ShowGizmos),
            ["effectsEnabled"] = BinVal.Bool(EditModeView.EffectsEnabled),
            ["showSkybox"] = BinVal.Bool(EditModeView.ShowSkybox),
            ["showFog"] = BinVal.Bool(EditModeView.ShowFog),
            ["showFlares"] = BinVal.Bool(EditModeView.ShowFlares),
            ["showParticles"] = BinVal.Bool(EditModeView.ShowParticles),
            ["showAnimatedMaterials"] = BinVal.Bool(EditModeView.ShowAnimatedMaterials),
            ["showPostProcessing"] = BinVal.Bool(EditModeView.ShowPostProcessing),
            ["sceneLighting"] = BinVal.Bool(EditModeView.SceneLighting),
            ["sceneAudio"] = BinVal.Bool(EditModeView.SceneAudio),
            ["is2D"] = BinVal.Bool(EditModeView.Is2DMode),
            ["shadingMode"] = BinVal.I64(EditModeView.ShadingMode),
            ["snapEnabled"] = BinVal.Bool(EditModeView.SnapEnabled),
            ["moveSnap"] = BinVal.F64(SafeFinite(EditModeView.MoveSnapStep)),
            ["rotateSnap"] = BinVal.F64(SafeFinite(EditModeView.RotateSnapStep)),
            ["scaleSnap"] = BinVal.F64(SafeFinite(EditModeView.ScaleSnapStep)),
            ["flySpeed"] = BinVal.F64(SafeFinite(EditModeView.FlySpeed)),
            ["lockToSelected"] = BinVal.Bool(EditModeView.LockToSelected),
            ["marqueeActive"] = BinVal.Bool(EditModeView.MarqueeActive),
            ["marqueeRect"] = BinVal.Arr(new List<BinVal>
            {
                BinVal.F64(SafeFinite(EditModeView.MarqueeViewportRect.x)),
                BinVal.F64(SafeFinite(EditModeView.MarqueeViewportRect.y)),
                BinVal.F64(SafeFinite(EditModeView.MarqueeViewportRect.z)),
                BinVal.F64(SafeFinite(EditModeView.MarqueeViewportRect.w)),
            }),
            ["tool"] = BinVal.Str(EditModeView.CurrentToolName()),
            ["pivotSpace"] = BinVal.Str(EditModeView.CurrentPivotSpaceName()),
            ["pivotMode"] = BinVal.Str(EditModeView.CurrentPivotModeName()),
            ["viewportMode"] = BinVal.Str(EditModeView.RenderGameViewInEditMode ? "game" : "scene"),
            ["muteAudio"] = BinVal.Bool(EditModeView.MuteAudio),
            ["gameViewGizmos"] = BinVal.Bool(Gizmos.GameViewEnabled),
            ["gameViewDisplay"] = BinVal.I64(EditModeView.GameViewDisplay),
        });
    }

    // ── Play Mode ─────────────────────────────────────────────────────────────────────────────

    static BinVal? OpPlayEnter(ReadOnlySpan<byte> req, ref int pos)
    {
        if (EditorSession.IsPlaying) return null;
        bool savePrefabBeforePlay = pos < req.Length && ReadBool(req, ref pos);
        if (savePrefabBeforePlay)
            SaveDirtyPrefabStagesAboveOrThrow(0);
        s_GuiUndoGroup = null;
        s_GuiUndoGroupName = null;
        RestoreAnimPreviewPose();
        ClearSceneDragPreviewState();
        DisposeAudioPreviewResources();
        CloseGuiPrefabStage();
        try
        {
            EditorApplication.EnterPlaymode();
            EditorSession.ApplyRequest();
        }
        catch (InvalidOperationException ex)
        {
            EditorSession.PlayModeOptionsOverride = null;
            throw new GuiOpError("snapshot_failed", $"Could not enter Play mode: {ex.Message}");
        }
        return null;
    }

    static BinVal? OpPlayStop()
    {
        s_GuiUndoGroup = null;
        s_GuiUndoGroupName = null;
        if (!EditorSession.IsPlaying) return null;
        EditorApplication.ExitPlaymode();
        EditorSession.ApplyRequest();
        return null;
    }

    static BinVal? OpPlayPause()
    {
        EditorApplication.isPaused = true;
        return null;
    }

    static BinVal? OpPlayResume()
    {
        EditorApplication.isPaused = false;
        return null;
    }

    static BinVal? OpPlayStep()
    {
        if (!EditorSession.IsPlaying)
            throw new GuiOpError("invalid_phase", "Step requires Play mode.");
        EditorApplication.Step();
        return null;
    }

    // ── Undo / Redo ───────────────────────────────────────────────────────────────────────────

    static BinVal? OpUndo(ReadOnlySpan<byte> req, ref int pos)
    {
        int steps = pos < req.Length ? Math.Clamp(ReadI32(req, ref pos), 1, 100) : 1;
        for (int i = 0; i < steps && Undo.HasUndo(); i++)
            Undo.PerformUndo();
        if (ActivePreviewStage is UnityEditor.SceneManagement.PrefabStage ps)
            ps.MarkStageDirty(triggerAutoSave: true);
        return null;
    }

    static BinVal? OpRedo(ReadOnlySpan<byte> req, ref int pos)
    {
        int steps = pos < req.Length ? Math.Clamp(ReadI32(req, ref pos), 1, 100) : 1;
        for (int i = 0; i < steps && Undo.HasRedo(); i++)
            Undo.PerformRedo();
        if (ActivePreviewStage is UnityEditor.SceneManagement.PrefabStage ps)
            ps.MarkStageDirty(triggerAutoSave: true);
        return null;
    }

    static BinVal? OpUndoBeginGroup(ReadOnlySpan<byte> req, ref int pos)
    {
        string name = pos < req.Length ? ReadUtf8(req, ref pos) : "Edit";
        if (string.IsNullOrEmpty(name)) name = "Edit";
        Undo.IncrementCurrentGroup();
        int groupId = Undo.GetCurrentGroup();
        Undo.SetCurrentGroupName(name);
        s_GuiUndoGroup = groupId;
        s_GuiUndoGroupName = name;
        return null;
    }

    static BinVal? OpUndoEndGroup(ReadOnlySpan<byte> req, ref int pos)
    {
        bool collapse = pos >= req.Length || ReadBool(req, ref pos);
        int groupId = s_GuiUndoGroup ?? Undo.GetCurrentGroup();
        if (collapse) Undo.CollapseUndoOperations(groupId);
        s_GuiUndoGroup = null;
        s_GuiUndoGroupName = null;
        if (!EditorSession.IsPlaying
            && StageNavigationManager.instance.autoSave
            && ActivePreviewStage is PrefabStage ps
            && ps.isValid
            && ps.hasUnsavedChanges)
        {
            ps.Save();
        }
        return null;
    }

    // ── Selection, Tool, Camera ───────────────────────────────────────────────────────────────

    static BinVal? OpEditorSelectionSet(ReadOnlySpan<byte> req, ref int pos)
    {
        bool clear = ReadBool(req, ref pos);
        var ids = ReadStrList(req, ref pos);
        string? activeId = ReadOptStr(req, ref pos);
        if (clear)
        {
            Selection.objects = Array.Empty<Object>();
            EditModeView.UpdatePivotFromSelection();
            return null;
        }

        var resolved = new List<Object>(ids.Count + 1);
        var seen = new HashSet<int>();
        foreach (var id in ids)
        {
            if (string.IsNullOrEmpty(id)) continue;
            var go = RequireGameObjectHandle(id, "ids");
            if (seen.Add(go.GetInstanceID()))
                resolved.Add(go);
        }
        GameObject? activeGo = null;
        if (!string.IsNullOrEmpty(activeId))
        {
            activeGo = RequireGameObjectHandle(activeId, "activeId");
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
        return null;
    }

    static BinVal? OpEditorToolSet(ReadOnlySpan<byte> req, ref int pos)
    {
        string? tool = ReadOptStr(req, ref pos);
        string? pivotSpace = ReadOptStr(req, ref pos);
        if (!string.IsNullOrEmpty(tool) && !EditModeView.SetToolByName(tool))
            throw new GuiOpError("invalid_argument", $"Unknown editor tool '{tool}'.");
        if (!string.IsNullOrEmpty(pivotSpace) && !EditModeView.SetPivotSpaceByName(pivotSpace))
            throw new GuiOpError("invalid_argument", $"Unknown pivotSpace '{pivotSpace}'.");
        return null;
    }

    static BinVal? OpEditorCameraSet(ReadOnlySpan<byte> req, ref int pos)
    {
        uint magic = ReadU32(req, ref pos);
        if (magic != MagicCameraPatch)
            throw new GuiOpError("invalid_request", $"Invalid EditorCameraPatch magic 0x{magic:x8}.");
        ulong mask = ReadU64(req, ref pos);
        bool Has(int bit) => (mask & (1UL << bit)) != 0UL;

        var cam = EditModeView.EnsureCamera();
        var t = cam.transform;
        bool moved = false;
        if (Has(0)) { t.position = new Vector3(ReadF32(req, ref pos), ReadF32(req, ref pos), ReadF32(req, ref pos)); moved = true; }
        if (Has(1)) { t.eulerAngles = new Vector3(ReadF32(req, ref pos), ReadF32(req, ref pos), ReadF32(req, ref pos)); moved = true; }
        if (moved) EditModeView.SyncFromCameraTransform();
        if (Has(2)) cam.fieldOfView = Mathf.Clamp(ReadF32(req, ref pos), 1f, 179f);
        if (Has(3)) cam.orthographic = ReadBool(req, ref pos);
        if (Has(4)) { float orthoSize = ReadF32(req, ref pos); if (orthoSize > 0f) cam.orthographicSize = orthoSize; }
        if (Has(5)) EditModeView.ShowGrid = ReadBool(req, ref pos);
        if (Has(6)) EditModeView.ShowSelectionOutline = ReadBool(req, ref pos);
        if (Has(7)) EditModeView.ShowSelectionWire = ReadBool(req, ref pos);
        if (Has(8)) EditModeView.ShowColliders = ReadBool(req, ref pos);
        if (Has(9)) EditModeView.ShowMarkers = ReadBool(req, ref pos);
        if (Has(10)) EditModeView.ShowGizmos = ReadBool(req, ref pos);
        if (Has(11)) EditModeView.ShowSkybox = ReadBool(req, ref pos);
        if (Has(12)) EditModeView.ShowFog = ReadBool(req, ref pos);
        if (Has(13)) EditModeView.ShowFlares = ReadBool(req, ref pos);
        if (Has(14)) EditModeView.ShowParticles = ReadBool(req, ref pos);
        if (Has(15)) EditModeView.ShowAnimatedMaterials = ReadBool(req, ref pos);
        if (Has(16)) EditModeView.ShowPostProcessing = ReadBool(req, ref pos);
        if (Has(17)) EditModeView.EffectsEnabled = ReadBool(req, ref pos);
        if (Has(18)) EditModeView.SceneLighting = ReadBool(req, ref pos);
        if (Has(19)) EditModeView.SceneAudio = ReadBool(req, ref pos);
        if (Has(20)) EditModeView.Is2DMode = ReadBool(req, ref pos);
        if (Has(21)) EditModeView.ShadingMode = ReadI32(req, ref pos);
        if (Has(22)) EditModeView.SnapEnabled = ReadBool(req, ref pos);
        if (Has(23)) { float ms = ReadF32(req, ref pos); if (ms > 0f) EditModeView.MoveSnapStep = ms; }
        if (Has(24)) { float rs = ReadF32(req, ref pos); if (rs > 0f) EditModeView.RotateSnapStep = rs; }
        if (Has(25)) { float ss = ReadF32(req, ref pos); if (ss > 0f) EditModeView.ScaleSnapStep = ss; }
        if (Has(26)) EditModeView.FlySpeed = ReadF32(req, ref pos);
        if (Has(27)) EditModeView.LockToSelected = ReadBool(req, ref pos);
        if (Has(28)) EditModeView.RenderBothViewports = ReadBool(req, ref pos);
        if (Has(29)) EditModeView.RenderSceneInPlayMode = ReadBool(req, ref pos);
        if (Has(30)) EditModeView.NativeOverlayOwnsShortcuts = ReadBool(req, ref pos);
        if (Has(31)) EditModeView.MuteAudio = ReadBool(req, ref pos);
        if (Has(32)) Gizmos.GameViewEnabled = ReadBool(req, ref pos);
        if (Has(33)) EditModeView.GameViewDisplay = ReadI32(req, ref pos);
        if (Has(34)) { int gvw = ReadI32(req, ref pos); if (gvw >= 0) EditModeView.GameViewportWidth = gvw; }
        if (Has(35)) { int gvh = ReadI32(req, ref pos); if (gvh >= 0) EditModeView.GameViewportHeight = gvh; }
        if (Has(36)) { int svw = ReadI32(req, ref pos); if (svw >= 0) EditModeView.SceneViewportWidth = svw; }
        if (Has(37)) { int svh = ReadI32(req, ref pos); if (svh >= 0) EditModeView.SceneViewportHeight = svh; }
        if (Has(38)) { string toolName = ReadUtf8(req, ref pos); if (!string.IsNullOrEmpty(toolName)) EditModeView.SetToolByName(toolName); }
        if (Has(39)) { string spaceName = ReadUtf8(req, ref pos); if (!string.IsNullOrEmpty(spaceName)) EditModeView.SetPivotSpaceByName(spaceName); }
        if (Has(40)) { string modeName = ReadUtf8(req, ref pos); if (!string.IsNullOrEmpty(modeName)) EditModeView.SetPivotModeByName(modeName); }
        if (Has(41))
        {
            byte vpMode = ReadU8(req, ref pos);
            EditModeView.RenderGameViewInEditMode = vpMode == 1;
        }
        if (Has(42)) EditModeView.GridPlane = ReadU8(req, ref pos);
        if (Has(43)) EditModeView.GridOffset = new Vector3(ReadF32(req, ref pos), ReadF32(req, ref pos), ReadF32(req, ref pos));
        if (Has(44)) { bool push = ReadBool(req, ref pos); if (push) EditModeView.PushGridToSelected(); }
        if (Has(45)) EditModeView.ConsoleErrorPause = ReadBool(req, ref pos);
        if (Has(46)) EditModeView.ShowNavMesh = ReadBool(req, ref pos);
        if (Has(47)) EditModeView.PhysicsDebugFlags = ReadU32(req, ref pos);
        if (Has(48)) EditModeView.ShowOcclusionVisualization = ReadBool(req, ref pos);
        if (Has(49)) Unbound.Runtime.Profiling.ProfilerCore.DetailedTimingEnabled = ReadBool(req, ref pos);
        return null;
    }

    // ── Scene View Drag-and-Drop Preview / Commit (Prefabs, Models, Materials) & Marquee ─────

    static string? s_SceneDragAssetPath;
    static GameObject? s_SceneDragGhost;
    static Renderer? s_SceneDragMatRenderer;
    static Material[]? s_SceneDragOriginalMaterials;
    static readonly HashSet<int> s_SceneDragIgnoreIds = new HashSet<int>(16);

    static bool IsSceneDragPrefabOrModel(string path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string lower = path.ToLowerInvariant();
        return lower.EndsWith(".prefab", StringComparison.Ordinal)
            || lower.EndsWith(".fbx", StringComparison.Ordinal)
            || lower.EndsWith(".obj", StringComparison.Ordinal)
            || lower.EndsWith(".glb", StringComparison.Ordinal)
            || lower.EndsWith(".gltf", StringComparison.Ordinal);
    }

    static bool IsSceneDragMaterial(string path) =>
        !string.IsNullOrEmpty(path) && path.EndsWith(".mat", StringComparison.OrdinalIgnoreCase);

    static void MarkSubtreeHideAndDontSave(Transform t)
    {
        if (t == null || t.m_Destroyed) return;
        var go = t.m_GameObject;
        if (go != null && !go.m_Destroyed)
        {
            go.hideFlags |= HideFlags.HideAndDontSave;
            for (int i = 0; i < go.m_Components.Count; i++)
            {
                var c = go.m_Components[i];
                if (c != null && !c.m_Destroyed) c.hideFlags |= HideFlags.HideAndDontSave;
            }
        }
        for (int i = 0; i < t.m_Children.Count; i++)
            MarkSubtreeHideAndDontSave(t.m_Children[i]);
    }

    static void CollectSubtreeIdsInto(Transform t, HashSet<int> set)
    {
        if (t == null || t.m_Destroyed) return;
        var go = t.m_GameObject;
        if (go != null && !go.m_Destroyed) set.Add(go.GetInstanceID());
        for (int i = 0; i < t.m_Children.Count; i++)
            CollectSubtreeIdsInto(t.m_Children[i], set);
    }

    internal static void ClearSceneDragPreviewState()
    {
        if (s_SceneDragGhost != null)
        {
            if (!s_SceneDragGhost.m_Destroyed)
                Object.DestroyImmediate(s_SceneDragGhost);
            s_SceneDragGhost = null;
        }
        RestoreSceneDragMaterialPreview();
        s_SceneDragAssetPath = null;
    }

    static void RestoreSceneDragMaterialPreview()
    {
        if (s_SceneDragMatRenderer != null)
        {
            if (!s_SceneDragMatRenderer.m_Destroyed && s_SceneDragOriginalMaterials != null)
                s_SceneDragMatRenderer.sharedMaterials = s_SceneDragOriginalMaterials;
            s_SceneDragMatRenderer = null;
            s_SceneDragOriginalMaterials = null;
        }
    }

    static Vector2 ViewportUvToScreenPos(Camera cam, float u, float v)
    {
        float w = Mathf.Max(1f, cam.pixelWidth > 0 ? cam.pixelWidth : Screen.width);
        float h = Mathf.Max(1f, cam.pixelHeight > 0 ? cam.pixelHeight : Screen.height);
        return new Vector2(Mathf.Clamp01(u) * w, Mathf.Clamp01(v) * h);
    }

    static Vector3 ComputeSceneDragPlacementPoint(Camera cam, float viewportU, float viewportV, HashSet<int>? ignoreIds)
    {
        var screenPos = ViewportUvToScreenPos(cam, viewportU, viewportV);
        if (EditModeView.TryComputeSurfaceSnapPoint(cam, screenPos, ignoreIds, out var hitPoint, out _, out _))
        {
            return ApplyMoveSnapIfEnabled(hitPoint);
        }
        var ray = cam.ScreenPointToRay(new Vector3(screenPos.x, screenPos.y, 0f));
        Vector3 planeNormal = EditModeView.Is2DMode || EditModeView.GridPlane == 2
            ? Vector3.forward
            : EditModeView.GridPlane == 1 ? Vector3.right : Vector3.up;
        if (EditModeView.IntersectRayPlane(ray, Vector3.zero, planeNormal, out var planeHit))
            return ApplyMoveSnapIfEnabled(planeHit);
        return ApplyMoveSnapIfEnabled(ray.GetPoint(Mathf.Clamp(EditModeView.PivotDistance, 1f, 50f)));
    }

    static Vector3 ApplyMoveSnapIfEnabled(Vector3 p)
    {
        if (!EditModeView.SnapEnabled || EditModeView.MoveSnapStep <= 1e-4f) return p;
        float s = EditModeView.MoveSnapStep;
        return new Vector3(
            Mathf.Round(p.x / s) * s,
            Mathf.Round(p.y / s) * s,
            Mathf.Round(p.z / s) * s);
    }

    static void PlaceInActiveStageScene(GameObject go)
    {
        var snm = StageNavigationManager.instance;
        if (snm.currentStage is PreviewSceneStage pss && pss.isValid && pss.scene.Data is SceneData previewData)
        {
            SceneRegistry.MoveToScene(go, previewData);
            if (pss is PrefabStage ps && ps.prefabContentsRoot != null && !ps.prefabContentsRoot.m_Destroyed)
                go.transform.SetParent(ps.prefabContentsRoot.transform, worldPositionStays: true);
        }
    }

    static Renderer? FindHoveredSceneDragRenderer(Camera cam, float viewportU, float viewportV)
    {
        var screenPos = ViewportUvToScreenPos(cam, viewportU, viewportV);
        if (!EditModeView.TryComputeSurfaceSnapPoint(cam, screenPos, ignoreIds: null, out _, out _, out var hitGo)
            || hitGo == null || hitGo.m_Destroyed)
            return null;
        var mr = hitGo.GetComponent<MeshRenderer>();
        if (mr != null && !mr.m_Destroyed && mr.enabled) return mr;
        var smr = hitGo.GetComponent<SkinnedMeshRenderer>();
        if (smr != null && !smr.m_Destroyed && smr.enabled) return smr;
        return hitGo.GetComponent<Renderer>();
    }

    static BinVal? OpSceneDragPreview(ReadOnlySpan<byte> req, ref int pos)
    {
        string rawPath = ReadUtf8(req, ref pos);
        float viewportU = ReadF32(req, ref pos);
        float viewportV = ReadF32(req, ref pos);
        bool cancel = ReadBool(req, ref pos);

        if (cancel || EditorSession.IsPlaying || string.IsNullOrWhiteSpace(rawPath))
        {
            ClearSceneDragPreviewState();
            return null;
        }

        string assetPath = ValidateGuiReadPath(rawPath);
        var cam = EditModeView.EnsureCamera();
        bool overrideSize = EditModeView.SceneViewportWidth >= 64 && EditModeView.SceneViewportHeight >= 64;
        var prevSize = overrideSize ? Screen.PushTemporarySize(EditModeView.SceneViewportWidth, EditModeView.SceneViewportHeight) : default;
        try
        {
            if (IsSceneDragPrefabOrModel(assetPath))
            {
                RestoreSceneDragMaterialPreview();
                if (!string.Equals(s_SceneDragAssetPath, assetPath, StringComparison.Ordinal)
                    || s_SceneDragGhost == null || s_SceneDragGhost.m_Destroyed)
                {
                    ClearSceneDragPreviewState();
                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath);
                    if (prefab == null) return null;
                    var ghost = Object.Instantiate(prefab);
                    if (ghost == null) return null;
                    ghost.name = $"__UnboundDragPreview_{prefab.name}";
                    PlaceInActiveStageScene(ghost);
                    MarkSubtreeHideAndDontSave(ghost.transform);
                    s_SceneDragGhost = ghost;
                    s_SceneDragAssetPath = assetPath;
                }
                s_SceneDragIgnoreIds.Clear();
                CollectSubtreeIdsInto(s_SceneDragGhost.transform, s_SceneDragIgnoreIds);
                Vector3 targetPos = ComputeSceneDragPlacementPoint(cam, viewportU, viewportV, s_SceneDragIgnoreIds);
                s_SceneDragGhost.transform.position = targetPos;
                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["kind"] = BinVal.Str("prefab"),
                    ["position"] = Vec3Arr(targetPos),
                });
            }

            if (IsSceneDragMaterial(assetPath))
            {
                if (s_SceneDragGhost != null)
                {
                    if (!s_SceneDragGhost.m_Destroyed) Object.DestroyImmediate(s_SceneDragGhost);
                    s_SceneDragGhost = null;
                }
                var mat = AssetDatabase.LoadAssetAtPath<Material>(assetPath);
                if (mat == null)
                {
                    RestoreSceneDragMaterialPreview();
                    return null;
                }
                var hovered = FindHoveredSceneDragRenderer(cam, viewportU, viewportV);
                if (!ReferenceEquals(hovered, s_SceneDragMatRenderer))
                {
                    RestoreSceneDragMaterialPreview();
                    if (hovered != null)
                    {
                        s_SceneDragMatRenderer = hovered;
                        var orig = hovered.sharedMaterials;
                        s_SceneDragOriginalMaterials = orig != null ? (Material[])orig.Clone() : Array.Empty<Material>();
                        var previewMats = s_SceneDragOriginalMaterials.Length > 0
                            ? (Material[])s_SceneDragOriginalMaterials.Clone()
                            : new Material[1];
                        previewMats[0] = mat;
                        hovered.sharedMaterials = previewMats;
                    }
                }
                else if (hovered != null && !string.Equals(s_SceneDragAssetPath, assetPath, StringComparison.Ordinal))
                {
                    var previewMats = s_SceneDragOriginalMaterials != null && s_SceneDragOriginalMaterials.Length > 0
                        ? (Material[])s_SceneDragOriginalMaterials.Clone()
                        : new Material[1];
                    previewMats[0] = mat;
                    hovered.sharedMaterials = previewMats;
                }
                s_SceneDragAssetPath = assetPath;
                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["kind"] = BinVal.Str("material"),
                    ["targetId"] = hovered != null && hovered.m_GameObject != null
                        ? BinVal.Str(MakeObjectHandle(hovered.m_GameObject))
                        : BinVal.Null,
                });
            }

            ClearSceneDragPreviewState();
            return null;
        }
        finally
        {
            if (overrideSize) Screen.PopTemporarySize(prevSize);
        }
    }

    static BinVal? OpSceneDragCommit(ReadOnlySpan<byte> req, ref int pos)
    {
        ClearSceneDragPreviewState();
        RequireEditModeOp("scene_drag_commit");
        string assetPath = ValidateGuiReadPath(ReadUtf8(req, ref pos));
        float viewportU = ReadF32(req, ref pos);
        float viewportV = ReadF32(req, ref pos);

        var cam = EditModeView.EnsureCamera();
        bool overrideSize = EditModeView.SceneViewportWidth >= 64 && EditModeView.SceneViewportHeight >= 64;
        var prevSize = overrideSize ? Screen.PushTemporarySize(EditModeView.SceneViewportWidth, EditModeView.SceneViewportHeight) : default;
        try
        {
            if (IsSceneDragPrefabOrModel(assetPath))
            {
                Vector3 dropPos = ComputeSceneDragPlacementPoint(cam, viewportU, viewportV, ignoreIds: null);

                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(assetPath)
                    ?? throw new GuiOpError("not_found", $"Prefab or model asset '{assetPath}' could not be loaded.");

                Undo.IncrementCurrentGroup();
                int group = Undo.GetCurrentGroup();
                Undo.SetCurrentGroupName($"Instantiate {prefab.name}");

                GameObject? inst = PrefabUtility.InstantiatePrefab(prefab) as GameObject;
                if (inst == null)
                {
                    inst = Object.Instantiate(prefab);
                    inst.name = prefab.name;
                }
                PlaceInActiveStageScene(inst);
                inst.transform.position = dropPos;
                Undo.RegisterCreatedObjectUndo(inst, $"Instantiate {prefab.name}");
                Undo.CollapseUndoOperations(group);

                MarkObjectStageOrSceneDirty(inst);
                Selection.activeGameObject = inst;
                EditModeView.UpdatePivotFromSelection();
                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["kind"] = BinVal.Str("prefab"),
                    ["id"] = BinVal.Str(MakeObjectHandle(inst)),
                    ["position"] = Vec3Arr(dropPos),
                });
            }

            if (IsSceneDragMaterial(assetPath))
            {
                var mat = AssetDatabase.LoadAssetAtPath<Material>(assetPath)
                    ?? throw new GuiOpError("not_found", $"Material asset '{assetPath}' could not be loaded.");
                var targetRenderer = FindHoveredSceneDragRenderer(cam, viewportU, viewportV);
                if (targetRenderer == null || targetRenderer.m_Destroyed)
                    return null;

                Undo.IncrementCurrentGroup();
                int group = Undo.GetCurrentGroup();
                Undo.SetCurrentGroupName($"Assign Material {mat.name}");
                Undo.RecordObject(targetRenderer, $"Assign Material {mat.name}");
                targetRenderer.sharedMaterial = mat;
                PrefabUtility.RecordPrefabInstancePropertyModifications(targetRenderer);
                EditorUtility.SetDirty(targetRenderer);
                Undo.CollapseUndoOperations(group);

                if (targetRenderer.m_GameObject != null)
                    MarkObjectStageOrSceneDirty(targetRenderer.m_GameObject);

                return BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["kind"] = BinVal.Str("material"),
                    ["targetId"] = targetRenderer.m_GameObject != null
                        ? BinVal.Str(MakeObjectHandle(targetRenderer.m_GameObject))
                        : BinVal.Null,
                    ["material"] = BinVal.Str(assetPath),
                });
            }

            return null;
        }
        finally
        {
            if (overrideSize) Screen.PopTemporarySize(prevSize);
        }
    }

    static void MarkObjectStageOrSceneDirty(GameObject go)
    {
        if (go == null || go.m_Destroyed || EditorSession.IsPlaying) return;
        var sd = SceneRegistry.Get(go.m_Scene);
        if (sd != null && !sd.IsPreview)
        {
            EditorSceneManager.MarkSceneDirty(go.scene);
        }
        else if (sd != null && sd.IsPreview
            && StageNavigationManager.instance.currentStage is PrefabStage ps
            && ps.isValid && ps.scene.m_Handle == go.m_Scene.Value)
        {
            ps.MarkStageDirty(triggerAutoSave: true);
        }
    }

    static BinVal? OpSceneMarqueeSelect(ReadOnlySpan<byte> req, ref int pos)
    {
        float uMin = ReadF32(req, ref pos);
        float vMin = ReadF32(req, ref pos);
        float uMax = ReadF32(req, ref pos);
        float vMax = ReadF32(req, ref pos);
        byte mode = ReadU8(req, ref pos);
        int matched = EditModeView.SelectObjectsInMarqueeViewportUV(uMin, vMin, uMax, vMax, mode);
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["matchedCount"] = BinVal.I64(matched),
            ["selectedCount"] = BinVal.I64(Selection.CurrentIdsSpan.Length),
        });
    }

    static BinVal? OpEditorCameraFocus(ReadOnlySpan<byte> req, ref int pos)
    {
        string? targetId = ReadOptStr(req, ref pos);
        GameObject? target = !string.IsNullOrEmpty(targetId) ? RequireGameObjectHandle(targetId, "targetId") : null;
        EditModeView.Focus(target, null, null, null);
        return null;
    }

    // ── Scenes ────────────────────────────────────────────────────────────────────────────────

    static BinVal? OpSceneNew(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("scene_new");
        string setupStr = ReadUtf8(req, ref pos);
        string modeStr = ReadUtf8(req, ref pos);
        var setup = string.Equals(setupStr, "EmptyScene", StringComparison.OrdinalIgnoreCase)
            ? NewSceneSetup.EmptyScene
            : NewSceneSetup.DefaultGameObjects;
        var mode = string.Equals(modeStr, "Additive", StringComparison.OrdinalIgnoreCase)
            ? NewSceneMode.Additive
            : NewSceneMode.Single;
        if (mode == NewSceneMode.Single)
        {
            ClearSceneDragPreviewState();
            CloseGuiPrefabStage();
            EditModeView.CancelInteraction();
            EditorSession.ClearPlayModeRamCache();
        }
        EditorSceneManager.NewScene(setup, mode);
        if (mode == NewSceneMode.Single) EditorSession.BumpSessionGeneration();
        return null;
    }

    static BinVal? OpSceneOpen(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("scene_open");
        string path = ValidateGuiReadPath(ReadUtf8(req, ref pos));
        string modeStr = ReadUtf8(req, ref pos);
        var mode = modeStr.ToLowerInvariant() switch
        {
            "additive" => OpenSceneMode.Additive,
            "additivewithoutloading" => OpenSceneMode.AdditiveWithoutLoading,
            _ => OpenSceneMode.Single,
        };
        if (mode == OpenSceneMode.Single)
        {
            ClearSceneDragPreviewState();
            CloseGuiPrefabStage();
            EditModeView.CancelInteraction();
            EditorSession.ClearPlayModeRamCache();
        }
        var scene = EditorSceneManager.OpenScene(path, mode);
        if (!scene.IsValid())
            throw new GuiOpError("not_found", $"Failed to open scene '{path}'.");
        if (mode == OpenSceneMode.Single) EditorSession.BumpSessionGeneration();
        return null;
    }

    static BinVal? OpSceneClose(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("scene_close");
        string? sceneArg = ReadOptStr(req, ref pos);
        bool remove = ReadBool(req, ref pos);
        var data = ResolveSceneHandle(sceneArg, requireLoaded: false);
        ClearSceneDragPreviewState();
        EditModeView.CancelInteraction();
        if (!EditorSceneManager.CloseScene(new Scene(data.Handle), remove))
            throw new GuiOpError("invalid_operation", $"Could not close scene '{data.Name}'.");
        return null;
    }

    static BinVal? OpSceneSetActive(ReadOnlySpan<byte> req, ref int pos)
    {
        string sceneArg = ReadUtf8(req, ref pos);
        var data = ResolveSceneHandle(sceneArg, requireLoaded: true);
        if (!SceneManager.SetActiveScene(new Scene(data.Handle)))
            throw new GuiOpError("invalid_operation", $"Failed to set active scene '{data.Name}'.");
        return null;
    }

    static BinVal? OpSceneSave(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("scene_save");
        RequireWritableProjectOp("scene_save");
        RestoreAnimPreviewPose();
        string? sceneArg = ReadOptStr(req, ref pos);
        string? rawDst = ReadOptStr(req, ref pos);
        string? dstPath = !string.IsNullOrWhiteSpace(rawDst) ? ValidateGuiAssetPath(rawDst) : null;
        var data = ResolveSceneHandle(sceneArg, requireLoaded: true);
        if (string.IsNullOrEmpty(dstPath) && string.IsNullOrEmpty(data.Path))
            throw new GuiOpError("invalid_argument", "Untitled scene requires a destination path.");
        if (!EditorSceneManager.SaveScene(new Scene(data.Handle), dstPath ?? "", saveAsCopy: false))
            throw new GuiOpError("save_failed", SceneFiles.LastWriteError ?? $"Failed to save scene '{data.Name}'.");
        return null;
    }

    static BinVal? OpSceneSaveAll()
    {
        RequireEditModeOp("scene_save_all");
        RequireWritableProjectOp("scene_save_all");
        RestoreAnimPreviewPose();
        foreach (var s in SceneRegistry.Loaded)
        {
            if (s != null && !SceneRegistry.IsDontDestroyOnLoad(s) && s.IsLoaded && string.IsNullOrEmpty(s.Path) && s.IsDirty)
                throw new GuiOpError("invalid_argument", "Cannot save all while an untitled scene is dirty.");
        }
        if (!EditorSceneManager.SaveOpenScenes())
            throw new GuiOpError("save_failed", SceneFiles.LastWriteError ?? "Failed to save open scenes.");
        return null;
    }

    // ── GameObjects, Transforms, Components, Properties, UI ───────────────────────────────────

    static BinVal? OpGameObjectCreate(ReadOnlySpan<byte> req, ref int pos)
    {
        string name = ReadUtf8(req, ref pos);
        string? primitiveStr = ReadOptStr(req, ref pos);
        string? parentId = ReadOptStr(req, ref pos);
        string? sceneArg = ReadOptStr(req, ref pos);
        Vector3? position = ReadOptVec3(req, ref pos);
        Vector3? localEuler = ReadOptVec3(req, ref pos);
        var components = ReadStrList(req, ref pos);
        int? lightType = ReadOptI32(req, ref pos);
        bool select = ReadBool(req, ref pos);
        string? undoName = ReadOptStr(req, ref pos);

        PrimitiveType? primitive = null;
        if (!string.IsNullOrEmpty(primitiveStr))
        {
            if (!Enum.TryParse<PrimitiveType>(primitiveStr, ignoreCase: true, out var parsedPrim))
                throw new GuiOpError("invalid_argument", $"Unknown primitive '{primitiveStr}'.");
            primitive = parsedPrim;
        }
        GameObject? parentGo = !string.IsNullOrEmpty(parentId) ? RequireGameObjectHandle(parentId, "parentId") : null;
        var stageRoot = ActiveStageRoot;
        if (stageRoot != null)
        {
            if (ActiveStageIsReadOnly)
                throw new GuiOpError("read_only", "Cannot create GameObjects inside a read-only Model Asset preview.");
            parentGo ??= stageRoot;
        }
        SceneData targetScene = parentGo != null
            ? SceneRegistry.Get(parentGo.m_Scene)!
            : ResolveSceneHandle(sceneArg, requireLoaded: true);

        var resolvedTypes = new List<Type>(components.Count);
        foreach (var cname in components)
        {
            var t = ResolveManagedType(cname, typeof(Component));
            if (t.IsAbstract)
                throw new GuiOpError("invalid_argument", $"Cannot add abstract component '{t.FullName}'.");
            resolvedTypes.Add(t);
        }

        string defaultUndo = string.IsNullOrEmpty(primitiveStr) ? $"Create {(string.IsNullOrEmpty(name) ? "GameObject" : name)}" : $"Create {primitiveStr}";
        int undoGroup = BeginGuiUndo(undoName, defaultUndo);
        GameObject go;
        try
        {
            go = primitive.HasValue
                ? GameObject.CreatePrimitive(primitive.Value)
                : new GameObject(string.IsNullOrEmpty(name) ? "GameObject" : name);
            if (primitive.HasValue && !string.IsNullOrEmpty(name)) go.name = name;
            if (targetScene != null && go.m_Scene != targetScene.Handle)
                SceneRegistry.MoveToScene(go, targetScene);
            if (parentGo != null)
                go.transform.SetParent(parentGo.transform, worldPositionStays: false);
            if (position.HasValue)
            {
                if (parentGo != null) go.transform.localPosition = position.Value;
                else go.transform.position = position.Value;
            }
            if (localEuler.HasValue)
                go.transform.localEulerAngles = localEuler.Value;

            Undo.RegisterCreatedObjectUndo(go, EffectiveGuiUndoName(undoName, defaultUndo));

            foreach (var ct in resolvedTypes)
            {
                var added = EditorSession.IsPlaying ? go.AddComponent(ct) : Undo.AddComponent(go, ct);
                if (added is Light light && lightType.HasValue)
                    light.type = (LightType)lightType.Value;
            }

            if (select)
            {
                Selection.activeGameObject = go;
                EditModeView.UpdatePivotFromSelection();
            }
        }
        finally { EndGuiUndo(undoGroup); }
        MarkObjectSceneDirty(go);
        return null;
    }

    static BinVal? OpGameObjectDuplicate(ReadOnlySpan<byte> req, ref int pos)
    {
        var src = RequireGameObjectHandle(ReadUtf8(req, ref pos));
        if (IsObjectInReadOnlyPrefabStage(src))
            throw new GuiOpError("read_only", "Cannot duplicate objects inside a read-only Model Asset preview.");
        if (ActiveStageRoot != null && ReferenceEquals(src, ActiveStageRoot))
            throw new GuiOpError("invalid_operation", "Cannot duplicate the Prefab Stage root object.");
        var parentGo = src.transform.parent?.gameObject;
        int undoGroup = BeginGuiUndo(null, "Duplicate GameObject");
        GameObject clone;
        try
        {
            clone = Object.Instantiate(src, parentGo != null ? parentGo.transform : null);
            clone.name = src.name;
            if (parentGo == null && SceneRegistry.Get(src.m_Scene) is SceneData srcScene && clone.m_Scene != srcScene.Handle)
                SceneRegistry.MoveToScene(clone, srcScene);
            Undo.RegisterCreatedObjectUndo(clone, EffectiveGuiUndoName(null, "Duplicate GameObject"));
        }
        finally { EndGuiUndo(undoGroup); }
        MarkObjectSceneDirty(clone);
        return null;
    }

    static BinVal? OpGameObjectDelete(ReadOnlySpan<byte> req, ref int pos)
    {
        var go = RequireGameObjectHandle(ReadUtf8(req, ref pos));
        if (IsObjectInReadOnlyPrefabStage(go))
            throw new GuiOpError("read_only", "Cannot delete objects inside a read-only Model Asset preview.");
        var stageRoot = ActiveStageRoot;
        if (stageRoot != null && ReferenceEquals(go, stageRoot))
            throw new GuiOpError("invalid_operation", "Cannot delete the Prefab Stage root object.");
        var scene = SceneRegistry.Get(go.m_Scene);
        var editableStage = ActivePreviewStage as UnityEditor.SceneManagement.PrefabStage;
        bool inEditablePrefabStage = editableStage != null && go.m_Scene.Value == editableStage.scene.m_Handle;
        int undoGroup = BeginGuiUndo(null, "Delete GameObject");
        try
        {
            if (EditorSession.IsPlaying)
                Object.Destroy(go);
            else
                Undo.DestroyObjectImmediate(go);
        }
        finally { EndGuiUndo(undoGroup); }
        if (inEditablePrefabStage)
            editableStage!.MarkStageDirty(triggerAutoSave: true);
        if (scene != null && !scene.IsPreview && !EditorSession.IsPlaying)
            EditorSceneManager.Dirty(scene);
        return null;
    }

    static BinVal? OpGameObjectModify(ReadOnlySpan<byte> req, ref int pos)
    {
        var go = RequireGameObjectHandle(ReadUtf8(req, ref pos));
        if (IsObjectInReadOnlyPrefabStage(go))
            throw new GuiOpError("read_only", "Cannot modify objects inside a read-only Model Asset preview.");
        string? newName = ReadOptStr(req, ref pos);
        bool? active = ReadOptBool(req, ref pos);
        string? tag = ReadOptStr(req, ref pos);
        int? layer = ReadOptI32(req, ref pos);
        bool? isStatic = ReadOptBool(req, ref pos);
        byte parentMode = ReadU8(req, ref pos);
        string? parentId = parentMode == 2 ? ReadUtf8(req, ref pos) : null;
        bool worldStays = ReadOptBool(req, ref pos) ?? true;
        int? siblingIdx = ReadOptI32(req, ref pos);
        string? undoName = ReadOptStr(req, ref pos);

        List<string>? extraIds = null;
        uint staticSetMask = 0;
        uint staticClearMask = 0;
        bool applyToChildren = false;
        if (pos < req.Length)
        {
            extraIds = ReadStrList(req, ref pos);
            staticSetMask = ReadU32(req, ref pos);
            staticClearMask = ReadU32(req, ref pos);
            applyToChildren = ReadBool(req, ref pos);
        }

        var targets = new List<GameObject>(1 + (extraIds?.Count ?? 0)) { go };
        if (extraIds != null)
        {
            var seenIds = new HashSet<int> { go.GetInstanceID() };
            for (int i = 0; i < extraIds.Count; i++)
            {
                var other = RequireGameObjectHandle(extraIds[i], "extraIds");
                if (IsObjectInReadOnlyPrefabStage(other))
                    throw new GuiOpError("read_only", "Cannot modify objects inside a read-only Model Asset preview.");
                if (seenIds.Add(other.GetInstanceID()))
                    targets.Add(other);
            }
        }

        GameObject? newParent = null;
        var stageRoot = ActiveStageRoot;
        if (parentMode != 0 && stageRoot != null)
        {
            if (ReferenceEquals(go, stageRoot))
                throw new GuiOpError("invalid_operation", "Cannot reparent the Prefab Stage root object.");
            if (parentMode == 1 && go.m_Scene == stageRoot.m_Scene)
                throw new GuiOpError("invalid_operation", "Cannot unparent objects to scene root inside Prefab Stage.");
        }
        if (parentMode == 2)
        {
            newParent = RequireGameObjectHandle(parentId, "parentId");
            if (IsObjectInReadOnlyPrefabStage(newParent))
                throw new GuiOpError("read_only", "Cannot reparent objects inside a read-only Model Asset preview.");
            if (stageRoot != null
                && (go.m_Scene == stageRoot.m_Scene) != (newParent.m_Scene == stageRoot.m_Scene))
            {
                throw new GuiOpError("invalid_operation", "Cannot reparent objects across the Prefab Stage boundary.");
            }
            if (newParent == go || newParent.transform.IsChildOf(go.transform))
                throw new GuiOpError("invalid_argument", "Cannot parent a GameObject to itself or a descendant.");
        }
        if (tag != null && !UnityEditorInternal.InternalEditorUtility.tags.Contains(tag))
            throw new GuiOpError("invalid_argument", $"Tag '{tag}' is not defined in TagManager.");

        void ApplyRecursive(GameObject cur, Action<GameObject> action)
        {
            action(cur);
            if (!applyToChildren) return;
            var tr = cur.m_Transform;
            if (tr == null) return;
            for (int c = 0; c < tr.m_Children.Count; c++)
            {
                var childGo = tr.m_Children[c]?.m_GameObject;
                if (childGo != null && !childGo.m_Destroyed)
                    ApplyRecursive(childGo, action);
            }
        }

        int undoGroup = BeginGuiUndo(undoName, "Modify GameObject");
        try
        {
            string effUndo = EffectiveGuiUndoName(undoName, "Modify GameObject");
            for (int i = 0; i < targets.Count; i++)
            {
                var cur = targets[i];
                Undo.RecordObject(cur, effUndo);
                if (newName != null) cur.name = newName;
                if (active.HasValue) cur.SetActive(active.Value);
                if (tag != null) cur.tag = tag;
                if (layer.HasValue)
                {
                    int clampedLayer = Math.Clamp(layer.Value, 0, 31);
                    ApplyRecursive(cur, g =>
                    {
                        Undo.RecordObject(g, effUndo);
                        g.layer = clampedLayer;
                    });
                }
                if (isStatic.HasValue)
                {
                    bool stVal = isStatic.Value;
                    ApplyRecursive(cur, g =>
                    {
                        Undo.RecordObject(g, effUndo);
                        g.isStatic = stVal;
                    });
                }
                if (staticSetMask != 0 || staticClearMask != 0)
                {
                    ApplyRecursive(cur, g =>
                    {
                        Undo.RecordObject(g, effUndo);
                        g.m_StaticEditorFlags = (g.m_StaticEditorFlags | staticSetMask) & ~staticClearMask;
                    });
                }
            }
            if (parentMode != 0)
                Undo.SetTransformParent(go.transform, parentMode == 2 ? newParent!.transform : null, worldStays, "Reparent GameObject");
            if (siblingIdx.HasValue)
                Undo.SetSiblingIndex(go.transform, siblingIdx.Value, "Reorder Sibling");
        }
        finally { EndGuiUndo(undoGroup); }
        for (int i = 0; i < targets.Count; i++)
            MarkObjectSceneDirty(targets[i]);
        return null;
    }

    static BinVal? OpTransformSet(ReadOnlySpan<byte> req, ref int pos)
    {
        var go = RequireGameObjectHandle(ReadUtf8(req, ref pos));
        if (IsObjectInReadOnlyPrefabStage(go))
            throw new GuiOpError("read_only", "Cannot edit Transform inside a read-only Model Asset preview.");
        string space = ReadUtf8(req, ref pos);
        Vector3? position = ReadOptVec3(req, ref pos);
        Vector3? localPosition = ReadOptVec3(req, ref pos);
        Vector3? eulerAngles = ReadOptVec3(req, ref pos);
        Vector3? localEulerAngles = ReadOptVec3(req, ref pos);
        Vector3? localScale = ReadOptVec3(req, ref pos);
        string? undoName = ReadOptStr(req, ref pos);

        List<string>? extraIds = null;
        byte posMask = 7, rotMask = 7, scaleMask = 7;
        if (pos < req.Length)
        {
            extraIds = ReadStrList(req, ref pos);
            posMask = ReadU8(req, ref pos);
            rotMask = ReadU8(req, ref pos);
            scaleMask = ReadU8(req, ref pos);
        }

        var targets = new List<GameObject>(1 + (extraIds?.Count ?? 0)) { go };
        if (extraIds != null)
        {
            var seenIds = new HashSet<int> { go.GetInstanceID() };
            for (int i = 0; i < extraIds.Count; i++)
            {
                var other = RequireGameObjectHandle(extraIds[i], "extraIds");
                if (IsObjectInReadOnlyPrefabStage(other))
                    throw new GuiOpError("read_only", "Cannot edit Transform inside a read-only Model Asset preview.");
                if (seenIds.Add(other.GetInstanceID()))
                    targets.Add(other);
            }
        }

        static Vector3 MergeAxis(Vector3 cur, Vector3 next, byte mask) => new Vector3(
            (mask & 1) != 0 ? next.x : cur.x,
            (mask & 2) != 0 ? next.y : cur.y,
            (mask & 4) != 0 ? next.z : cur.z);

        bool localDefault = !string.Equals(space, "world", StringComparison.OrdinalIgnoreCase);
        int undoGroup = BeginGuiUndo(undoName, "Transform Set");
        try
        {
            string effUndo = EffectiveGuiUndoName(undoName, "Transform Set");
            for (int i = 0; i < targets.Count; i++)
            {
                var t = targets[i].transform;
                Undo.RecordObject(t, effUndo);
                if (position.HasValue)
                {
                    if (localDefault) t.localPosition = MergeAxis(t.localPosition, position.Value, posMask);
                    else t.position = MergeAxis(t.position, position.Value, posMask);
                }
                if (localPosition.HasValue)
                    t.localPosition = MergeAxis(t.localPosition, localPosition.Value, posMask);
                if (eulerAngles.HasValue)
                {
                    if (localDefault) t.localEulerAngles = MergeAxis(t.localEulerAngles, eulerAngles.Value, rotMask);
                    else t.eulerAngles = MergeAxis(t.eulerAngles, eulerAngles.Value, rotMask);
                }
                if (localEulerAngles.HasValue)
                    t.localEulerAngles = MergeAxis(t.localEulerAngles, localEulerAngles.Value, rotMask);
                if (localScale.HasValue)
                    t.localScale = MergeAxis(t.localScale, localScale.Value, scaleMask);
            }
        }
        finally { EndGuiUndo(undoGroup); }
        for (int i = 0; i < targets.Count; i++)
        {
            PrefabUtility.RecordPrefabInstancePropertyModifications(targets[i].transform);
            MarkObjectSceneDirty(targets[i]);
        }
        return null;
    }

    static BinVal? OpComponentAdd(ReadOnlySpan<byte> req, ref int pos)
    {
        var go = RequireGameObjectHandle(ReadUtf8(req, ref pos), "gameObjectId");
        if (IsObjectInReadOnlyPrefabStage(go))
            throw new GuiOpError("read_only", "Cannot add components inside a read-only Model Asset preview.");
        string typeName = ReadUtf8(req, ref pos);
        List<string>? extraIds = pos < req.Length ? ReadStrList(req, ref pos) : null;

        var type = ResolveManagedType(typeName, typeof(Component));
        if (type.IsAbstract)
            throw new GuiOpError("invalid_argument", $"Cannot add abstract component '{type.FullName}'.");

        var targets = new List<GameObject>(1 + (extraIds?.Count ?? 0)) { go };
        if (extraIds != null)
        {
            var seenIds = new HashSet<int> { go.GetInstanceID() };
            for (int i = 0; i < extraIds.Count; i++)
            {
                var other = RequireGameObjectHandle(extraIds[i], "extraIds");
                if (IsObjectInReadOnlyPrefabStage(other))
                    throw new GuiOpError("read_only", "Cannot add components inside a read-only Model Asset preview.");
                if (seenIds.Add(other.GetInstanceID()))
                    targets.Add(other);
            }
        }

        int undoGroup = BeginGuiUndo(null, $"Add {type.Name}");
        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                var comp = EditorSession.IsPlaying ? targets[i].AddComponent(type) : Undo.AddComponent(targets[i], type);
                if (comp == null)
                    throw new GuiOpError("invalid_operation", $"Failed to add component '{type.FullName}'.");
            }
        }
        finally { EndGuiUndo(undoGroup); }
        for (int i = 0; i < targets.Count; i++)
            MarkObjectSceneDirty(targets[i]);
        return null;
    }

    static BinVal? OpComponentRemove(ReadOnlySpan<byte> req, ref int pos)
    {
        var comp = RequireComponentHandle(ReadUtf8(req, ref pos));
        if (IsObjectInReadOnlyPrefabStage(comp))
            throw new GuiOpError("read_only", "Cannot remove components inside a read-only Model Asset preview.");
        if (comp is Transform)
            throw new GuiOpError("invalid_operation", "Cannot remove Transform component.");
        var go = comp.gameObject;
        int undoGroup = BeginGuiUndo(null, $"Remove {comp.GetType().Name}");
        try
        {
            if (EditorSession.IsPlaying)
                Object.Destroy(comp);
            else
                Undo.DestroyObjectImmediate(comp);
        }
        finally { EndGuiUndo(undoGroup); }
        MarkObjectSceneDirty(go);
        return null;
    }

    static BinVal? OpComponentSetEnabled(ReadOnlySpan<byte> req, ref int pos)
    {
        var comp = RequireComponentHandle(ReadUtf8(req, ref pos));
        if (IsObjectInReadOnlyPrefabStage(comp))
            throw new GuiOpError("read_only", "Cannot modify components inside a read-only Model Asset preview.");
        bool enabled = ReadBool(req, ref pos);
        if (comp is not Behaviour && comp is not Renderer && comp is not Collider)
            throw new GuiOpError("invalid_operation", $"Component '{comp.GetType().Name}' has no 'enabled' property.");
        int undoGroup = BeginGuiUndo(null, "Set Component Enabled");
        try
        {
            Undo.RecordObject(comp, "Set Component Enabled");
            if (comp is Behaviour b) b.enabled = enabled;
            else if (comp is Renderer r) r.enabled = enabled;
            else if (comp is Collider col) col.enabled = enabled;
        }
        finally { EndGuiUndo(undoGroup); }
        MarkObjectSceneDirty(comp);
        return null;
    }

    static BinVal? OpComponentReorder(ReadOnlySpan<byte> req, ref int pos)
    {
        var comp = RequireComponentHandle(ReadUtf8(req, ref pos));
        if (IsObjectInReadOnlyPrefabStage(comp))
            throw new GuiOpError("read_only", "Cannot reorder components inside a read-only Model Asset preview.");
        string dir = ReadUtf8(req, ref pos).ToLowerInvariant();
        if (comp is Transform)
            throw new GuiOpError("invalid_operation", "Transform cannot be reordered.");
        var go = comp.gameObject;
        int cur = go.m_Components.IndexOf(comp);
        if (cur <= 0)
            throw new GuiOpError("not_found", "Component not found on GameObject.");
        int target = dir == "up" ? cur - 1 : dir == "down" ? cur + 1 : cur;
        if (target < 1 || target >= go.m_Components.Count || target == cur)
            return null;
        int from = cur;
        int to = target;
        void Move(int srcIdx, int dstIdx)
        {
            if (go == null || go.m_Destroyed) return;
            if (srcIdx < 1 || srcIdx >= go.m_Components.Count) return;
            dstIdx = Math.Clamp(dstIdx, 1, go.m_Components.Count - 1);
            var item = go.m_Components[srcIdx];
            go.m_Components.RemoveAt(srcIdx);
            go.m_Components.Insert(dstIdx, item);
            MarkObjectSceneDirty(go);
        }
        int undoGroup = BeginGuiUndo(null, "Reorder Component");
        try
        {
            Move(from, to);
            Undo.RegisterOperation("Reorder Component", () => Move(to, from), () => Move(from, to));
        }
        finally { EndGuiUndo(undoGroup); }
        return null;
    }

    static BinVal? OpPropertySet(ReadOnlySpan<byte> req, ref int pos)
    {
        var target = RequireObjectHandle(ReadUtf8(req, ref pos), "targetId");
        string propPath = ReadUtf8(req, ref pos);
        var val = ReadBinVal(req, ref pos);
        string? undoName = pos < req.Length ? ReadOptStr(req, ref pos) : null;

        if (IsObjectInReadOnlyPrefabStage(target))
            throw new GuiOpError("read_only", "Cannot edit properties inside a read-only Model Asset preview.");

        int undoGroup = BeginGuiUndo(undoName, $"Set {propPath}");
        try
        {
            if (propPath == "__SetNativeSize" && target is Component comp)
            {
                var mi = comp.GetType().GetMethod("SetNativeSize", BindingFlags.Public | BindingFlags.Instance, null, Type.EmptyTypes, null);
                if (mi == null)
                    throw new GuiOpError("invalid_operation", $"Component '{comp.GetType().Name}' does not support SetNativeSize.");
                if (!EditorSession.IsPlaying && comp.gameObject.transform is RectTransform rt)
                    Undo.RecordObject(rt, EffectiveGuiUndoName(undoName, "Set Native Size"));
                mi.Invoke(comp, null);
            }
            else
            {
                WriteSerializedPropertyBin(target, propPath, val, withUndo: !EditorSession.IsPlaying);
            }
        }
        finally { EndGuiUndo(undoGroup); }
        MarkObjectSceneDirty(target);
        return null;
    }

    static void WriteSerializedPropertyBin(Object target, string propertyPath, BinVal val, bool withUndo)
    {
        using var so = new SerializedObject(target);
        so.Update();
        var prop = so.FindProperty(propertyPath);
        if (prop == null)
            throw new GuiOpError("not_found", $"Property '{propertyPath}' not found on {target.GetType().Name}.");
        ApplyBinValToProperty(prop, val, propertyPath);
        if (withUndo) so.ApplyModifiedProperties();
        else so.ApplyModifiedPropertiesWithoutUndo();
    }

    static void ApplyBinValToProperty(SerializedProperty prop, BinVal val, string path)
    {
        if (prop.isArray && prop.propertyType != SerializedPropertyType.String)
        {
            if (val.Tag != ValArray || val.ArrVal == null)
                throw new GuiOpError("type_mismatch", $"Property '{path}' expects an array.");
            prop.arraySize = val.ArrVal.Count;
            for (int i = 0; i < val.ArrVal.Count; i++)
                ApplyBinValToProperty(prop.GetArrayElementAtIndex(i), val.ArrVal[i], $"{path}[{i}]");
            return;
        }
        switch (prop.propertyType)
        {
            case SerializedPropertyType.Integer:
            case SerializedPropertyType.ArraySize:
            case SerializedPropertyType.LayerMask:
            {
                long l = val.AsLong() ?? throw new GuiOpError("type_mismatch", $"Property '{path}' expects an integer.");
                if (prop.type == "long" || prop.type == "int64") prop.longValue = l;
                else prop.intValue = checked((int)l);
                break;
            }
            case SerializedPropertyType.Boolean:
                if (val.Tag != ValBool) throw new GuiOpError("type_mismatch", $"Property '{path}' expects a boolean.");
                prop.boolValue = val.BoolVal;
                break;
            case SerializedPropertyType.Float:
            {
                double d = val.AsDouble() ?? throw new GuiOpError("type_mismatch", $"Property '{path}' expects a number.");
                if (prop.type == "double") prop.doubleValue = d;
                else prop.floatValue = (float)d;
                break;
            }
            case SerializedPropertyType.String:
                prop.stringValue = val.Tag == ValNull ? "" : (val.Tag == ValString ? (val.StrVal ?? "") : throw new GuiOpError("type_mismatch", $"Property '{path}' expects a string."));
                break;
            case SerializedPropertyType.Character:
                if (val.Tag == ValString && !string.IsNullOrEmpty(val.StrVal)) prop.intValue = val.StrVal[0];
                else if (val.AsInt() is int ch) prop.intValue = ch;
                else throw new GuiOpError("type_mismatch", $"Property '{path}' expects a character.");
                break;
            case SerializedPropertyType.Enum:
            {
                if (val.AsInt() is int ev)
                {
                    prop.intValue = ev;
                }
                else if (val.Tag == ValString)
                {
                    string ename = val.StrVal ?? "";
                    var names = prop.enumNames;
                    int idx = -1;
                    if (names != null)
                        for (int i = 0; i < names.Length; i++)
                            if (string.Equals(names[i], ename, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
                    if (idx < 0)
                        throw new GuiOpError("invalid_argument", $"Invalid enum value '{ename}' for '{path}'.");
                    prop.enumValueIndex = idx;
                }
                else if (val.Tag == ValObject)
                {
                    if (val.GetStr("name") is string n) ApplyBinValToProperty(prop, BinVal.Str(n), path);
                    else if (val.GetInt("value") is int v) prop.intValue = v;
                    else if (val.GetInt("index") is int idx) prop.enumValueIndex = idx;
                    else throw new GuiOpError("type_mismatch", $"Invalid enum object for '{path}'.");
                }
                else throw new GuiOpError("type_mismatch", $"Property '{path}' expects an enum value.");
                break;
            }
            case SerializedPropertyType.Vector2:
                prop.vector2Value = ParseBinVec2(val, path);
                break;
            case SerializedPropertyType.Vector3:
                prop.vector3Value = ParseBinVec3(val, path);
                break;
            case SerializedPropertyType.Vector4:
                prop.vector4Value = ParseBinVec4(val, path);
                break;
            case SerializedPropertyType.Quaternion:
            {
                var v = ParseBinVec4(val, path);
                prop.quaternionValue = new Quaternion(v.x, v.y, v.z, v.w);
                break;
            }
            case SerializedPropertyType.Color:
                prop.colorValue = ParseBinColor(val, path);
                break;
            case SerializedPropertyType.Vector2Int:
            {
                if (val.Tag == ValArray && val.ArrVal is { Count: 2 })
                    prop.vector2IntValue = new Vector2Int(val.ArrVal[0].AsInt() ?? 0, val.ArrVal[1].AsInt() ?? 0);
                else if (val.Tag == ValObject)
                    prop.vector2IntValue = new Vector2Int(val.GetInt("x") ?? 0, val.GetInt("y") ?? 0);
                else throw new GuiOpError("type_mismatch", $"'{path}' expects Vector2Int.");
                break;
            }
            case SerializedPropertyType.Vector3Int:
            {
                if (val.Tag == ValArray && val.ArrVal is { Count: 3 })
                    prop.vector3IntValue = new Vector3Int(val.ArrVal[0].AsInt() ?? 0, val.ArrVal[1].AsInt() ?? 0, val.ArrVal[2].AsInt() ?? 0);
                else if (val.Tag == ValObject)
                    prop.vector3IntValue = new Vector3Int(val.GetInt("x") ?? 0, val.GetInt("y") ?? 0, val.GetInt("z") ?? 0);
                else throw new GuiOpError("type_mismatch", $"'{path}' expects Vector3Int.");
                break;
            }
            case SerializedPropertyType.Rect:
            {
                if (val.Tag == ValObject)
                    prop.rectValue = new Rect(val.GetFloat("x") ?? 0f, val.GetFloat("y") ?? 0f, val.GetFloat("width") ?? 0f, val.GetFloat("height") ?? 0f);
                else if (val.Tag == ValArray && val.ArrVal is { Count: 4 })
                    prop.rectValue = new Rect(val.ArrVal[0].AsFloat() ?? 0f, val.ArrVal[1].AsFloat() ?? 0f, val.ArrVal[2].AsFloat() ?? 0f, val.ArrVal[3].AsFloat() ?? 0f);
                else throw new GuiOpError("type_mismatch", $"'{path}' expects Rect.");
                break;
            }
            case SerializedPropertyType.RectInt:
            {
                if (val.Tag == ValObject)
                    prop.rectIntValue = new RectInt(val.GetInt("x") ?? 0, val.GetInt("y") ?? 0, val.GetInt("width") ?? 0, val.GetInt("height") ?? 0);
                else if (val.Tag == ValArray && val.ArrVal is { Count: 4 })
                    prop.rectIntValue = new RectInt(val.ArrVal[0].AsInt() ?? 0, val.ArrVal[1].AsInt() ?? 0, val.ArrVal[2].AsInt() ?? 0, val.ArrVal[3].AsInt() ?? 0);
                else throw new GuiOpError("type_mismatch", $"'{path}' expects RectInt.");
                break;
            }
            case SerializedPropertyType.Bounds:
            {
                var c = val.TryGet("center", out var cVal) ? ParseBinVec3(cVal, path + ".center") : Vector3.zero;
                var s = val.TryGet("size", out var sVal) ? ParseBinVec3(sVal, path + ".size") : Vector3.zero;
                prop.boundsValue = new Bounds(c, s);
                break;
            }
            case SerializedPropertyType.BoundsInt:
            {
                Vector3Int ReadV3I(BinVal v) => v.Tag == ValObject
                    ? new Vector3Int(v.GetInt("x") ?? 0, v.GetInt("y") ?? 0, v.GetInt("z") ?? 0)
                    : (v.Tag == ValArray && v.ArrVal is { Count: 3 } ? new Vector3Int(v.ArrVal[0].AsInt() ?? 0, v.ArrVal[1].AsInt() ?? 0, v.ArrVal[2].AsInt() ?? 0) : Vector3Int.zero);
                var p = val.TryGet("position", out var pVal) ? ReadV3I(pVal) : Vector3Int.zero;
                var s = val.TryGet("size", out var sVal) ? ReadV3I(sVal) : Vector3Int.zero;
                prop.boundsIntValue = new BoundsInt(p, s);
                break;
            }
            case SerializedPropertyType.AnimationCurve:
            {
                var keys = new List<Keyframe>();
                if (val.GetArr("keys") is { } arr)
                {
                    foreach (var k in arr)
                    {
                        var kf = new Keyframe(k.GetFloat("time") ?? 0f, k.GetFloat("value") ?? 0f, k.GetFloat("inTangent") ?? 0f, k.GetFloat("outTangent") ?? 0f);
                        if (k.GetFloat("inWeight") is float iw) kf.inWeight = iw;
                        if (k.GetFloat("outWeight") is float ow) kf.outWeight = ow;
                        if (k.GetStr("weightedMode") is string wm && Enum.TryParse<WeightedMode>(wm, true, out var pwm)) kf.weightedMode = pwm;
                        keys.Add(kf);
                    }
                }
                var curve = new AnimationCurve(keys.ToArray());
                if (val.GetStr("preWrapMode") is string pre && Enum.TryParse<WrapMode>(pre, true, out var pm)) curve.preWrapMode = pm;
                if (val.GetStr("postWrapMode") is string post && Enum.TryParse<WrapMode>(post, true, out var qm)) curve.postWrapMode = qm;
                prop.animationCurveValue = curve;
                break;
            }
            case SerializedPropertyType.Gradient:
            {
                var cks = new List<GradientColorKey>();
                var aks = new List<GradientAlphaKey>();
                if (val.GetArr("colorKeys") is { } ca)
                    foreach (var k in ca)
                        cks.Add(new GradientColorKey(k.TryGet("color", out var col) ? ParseBinColor(col, path) : Color.white, k.GetFloat("time") ?? 0f));
                if (val.GetArr("alphaKeys") is { } aa)
                    foreach (var k in aa)
                        aks.Add(new GradientAlphaKey(k.GetFloat("alpha") ?? 1f, k.GetFloat("time") ?? 0f));
                var grad = new Gradient();
                grad.SetKeys(cks.ToArray(), aks.ToArray());
                if (val.GetStr("mode") is string gm && Enum.TryParse<GradientMode>(gm, true, out var pgm)) grad.mode = pgm;
                prop.gradientValue = grad;
                break;
            }
            case SerializedPropertyType.Hash128:
                prop.hash128Value = Hash128.Parse(val.StrVal ?? "");
                break;
            case SerializedPropertyType.ObjectReference:
                prop.objectReferenceValue = ResolveBinObjectRef(val, prop.UnboundNode?.ClrType);
                break;
            case SerializedPropertyType.Generic:
            case SerializedPropertyType.ManagedReference:
                if (val.Tag != ValObject || val.ObjVal == null)
                    throw new GuiOpError("type_mismatch", $"Struct property '{path}' expects an object.");
                foreach (var kv in val.ObjVal)
                {
                    var rel = prop.FindPropertyRelative(kv.Key);
                    if (rel == null)
                        throw new GuiOpError("not_found", $"Nested property '{kv.Key}' not found on '{path}'.");
                    ApplyBinValToProperty(rel, kv.Value, $"{path}.{kv.Key}");
                }
                break;
            default:
                throw new GuiOpError("unsupported", $"Setting property '{path}' of type '{prop.propertyType}' is not supported.");
        }
    }

    static Object? ResolveBinObjectRef(BinVal val, Type? expectedType = null)
    {
        if (val.IsNull) return null;
        string? assetPath = null;
        string? guid = null;
        string? handle = null;
        if (val.Tag == ValString)
        {
            string s = val.StrVal ?? "";
            if (string.IsNullOrEmpty(s)) return null;
            if (s.StartsWith("go:", StringComparison.Ordinal) || s.StartsWith("comp:", StringComparison.Ordinal) || s.StartsWith("obj:", StringComparison.Ordinal))
                handle = s;
            else
                assetPath = s;
        }
        else if (val.Tag == ValObject)
        {
            handle = val.GetStr("id");
            assetPath = val.GetStr("assetPath");
            guid = val.GetStr("guid");
        }

        Object? resolved = null;
        if (!string.IsNullOrEmpty(handle))
            resolved = RequireObjectHandle(handle, "value");
        else if (!string.IsNullOrEmpty(assetPath))
        {
            string p = assetPath.Replace('\\', '/');
            resolved = expectedType != null && typeof(Object).IsAssignableFrom(expectedType)
                ? AssetDatabase.LoadAssetAtPath(p, expectedType) ?? AssetDatabase.LoadMainAssetAtPath(p)
                : AssetDatabase.LoadMainAssetAtPath(p);
        }
        else if (!string.IsNullOrEmpty(guid))
        {
            string p = AssetDatabase.GUIDToAssetPath(guid);
            if (!string.IsNullOrEmpty(p))
                resolved = expectedType != null && typeof(Object).IsAssignableFrom(expectedType)
                    ? AssetDatabase.LoadAssetAtPath(p, expectedType) ?? AssetDatabase.LoadMainAssetAtPath(p)
                    : AssetDatabase.LoadMainAssetAtPath(p);
        }

        if (resolved != null && expectedType != null && !expectedType.IsInstanceOfType(resolved))
        {
            if (resolved is GameObject go && typeof(Component).IsAssignableFrom(expectedType))
                resolved = go.GetComponent(expectedType);
            else if (resolved is Component c && expectedType == typeof(GameObject))
                resolved = c.gameObject;
        }
        return resolved;
    }

    // ── uGUI / Canvas Creation ────────────────────────────────────────────────────────────────

    static BinVal? OpUiCreate(ReadOnlySpan<byte> req, ref int pos)
    {
        string kind = ReadUtf8(req, ref pos).Trim().ToLowerInvariant();
        string? parentId = ReadOptStr(req, ref pos);
        string? sceneArg = ReadOptStr(req, ref pos);

        GameObject? parentGo = !string.IsNullOrEmpty(parentId) ? RequireGameObjectHandle(parentId, "parentId") : null;
        var stageRoot = ActiveStageRoot;
        if (stageRoot != null)
        {
            if (ActiveStageIsReadOnly)
                throw new GuiOpError("read_only", "Cannot create UI objects inside a read-only Model Asset preview.");
            parentGo ??= stageRoot;
        }
        SceneData targetScene = parentGo != null
            ? SceneRegistry.Get(parentGo.m_Scene)!
            : ResolveSceneHandle(sceneArg, requireLoaded: true);

        int undoGroup = BeginGuiUndo(null, $"Create UI {kind}");
        GameObject created;
        try
        {
            if (kind == "canvas")
            {
                created = CreateCanvasObject(targetScene, parentGo);
            }
            else
            {
                GameObject hostParent = EnsureUiParentCanvas(targetScene, parentGo);
                created = CreateUiElementObject(kind, hostParent);
            }
            Undo.RegisterCreatedObjectUndo(created, $"Create UI {kind}");
            Selection.activeGameObject = created;
            EditModeView.UpdatePivotFromSelection();
        }
        finally { EndGuiUndo(undoGroup); }
        MarkObjectSceneDirty(created);
        return null;
    }

    static GameObject CreateCanvasObject(SceneData targetScene, GameObject? parentGo)
    {
        var go = new GameObject("Canvas");
        go.layer = 5; // UI
        if (targetScene != null && go.m_Scene != targetScene.Handle)
            SceneRegistry.MoveToScene(go, targetScene);
        if (parentGo != null)
            go.transform.SetParent(parentGo.transform, worldPositionStays: false);
        go.AddComponent<RectTransform>();
        var canvas = go.AddComponent<Canvas>();
        canvas.renderMode = RenderMode.ScreenSpaceOverlay;
        AddOptionalUiComponent(go, "UnityEngine.UI.CanvasScaler");
        AddOptionalUiComponent(go, "UnityEngine.UI.GraphicRaycaster");
        if (targetScene != null) EnsureUiEventSystem(targetScene);
        return go;
    }

    static GameObject EnsureUiParentCanvas(SceneData targetScene, GameObject? parentGo)
    {
        if (parentGo != null && parentGo.GetComponentInParent<Canvas>() != null)
            return parentGo;
        foreach (var root in targetScene.Roots)
        {
            if (root == null || root.m_Destroyed) continue;
            var existing = root.GetComponentInChildren<Canvas>(includeInactive: true);
            if (existing != null && !existing.m_Destroyed)
                return existing.gameObject;
        }
        var canvas = CreateCanvasObject(targetScene, null);
        Undo.RegisterCreatedObjectUndo(canvas, "Create Canvas");
        return canvas;
    }

    static void EnsureUiEventSystem(SceneData targetScene)
    {
        var esType = TryFindUiType("UnityEngine.EventSystems.EventSystem");
        if (esType == null) return;
        foreach (var root in targetScene.Roots)
        {
            if (root != null && !root.m_Destroyed && root.GetComponentInChildren(esType, includeInactive: true) != null)
                return;
        }
        var esGo = new GameObject("EventSystem");
        if (targetScene != null && esGo.m_Scene != targetScene.Handle)
            SceneRegistry.MoveToScene(esGo, targetScene);
        esGo.AddComponent(esType);
        var inputSysType = TryFindUiType("UnityEngine.InputSystem.UI.InputSystemUIInputModule");
        var standaloneType = TryFindUiType("UnityEngine.EventSystems.StandaloneInputModule");
        bool preferInputSys = inputSysType != null && PlayerSettings.s_ActiveInputHandler != 0;
        if (preferInputSys) esGo.AddComponent(inputSysType!);
        else if (standaloneType != null) esGo.AddComponent(standaloneType);
        else if (inputSysType != null) esGo.AddComponent(inputSysType);
        Undo.RegisterCreatedObjectUndo(esGo, "Create EventSystem");
    }

    static void AssignDefaultFontToUiTexts(GameObject root)
    {
        var textType = TryFindUiType("UnityEngine.UI.Text");
        if (textType == null) return;
        var fontProp = textType.GetProperty("font", BindingFlags.Public | BindingFlags.Instance);
        if (fontProp == null || !fontProp.CanWrite) return;
        var font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf")
            ?? Resources.GetBuiltinResource<Font>("Arial.ttf");
        if (font == null) return;
        foreach (var comp in root.GetComponentsInChildren(textType, includeInactive: true))
        {
            if (fontProp.GetValue(comp) == null)
                fontProp.SetValue(comp, font);
        }
    }

    static GameObject CreateUiElementObject(string kind, GameObject parentCanvas)
    {
        string method = kind switch
        {
            "panel" => "CreatePanel",
            "image" => "CreateImage",
            "raw_image" or "rawimage" => "CreateRawImage",
            "text" => "CreateText",
            "button" => "CreateButton",
            "toggle" => "CreateToggle",
            "slider" => "CreateSlider",
            "scrollbar" => "CreateScrollbar",
            "dropdown" => "CreateDropdown",
            "input_field" or "inputfield" => "CreateInputField",
            "scroll_view" or "scrollview" => "CreateScrollView",
            _ => "",
        };
        GameObject? go = null;
        if (!string.IsNullOrEmpty(method))
        {
            var dcType = TryFindUiType("UnityEngine.UI.DefaultControls");
            var resType = dcType?.GetNestedType("Resources");
            var createMi = dcType?.GetMethod(method, BindingFlags.Public | BindingFlags.Static);
            if (dcType != null && resType != null && createMi != null)
            {
                var res = Activator.CreateInstance(resType);
                go = createMi.Invoke(null, new[] { res }) as GameObject;
            }
        }
        if (go == null)
        {
            go = new GameObject(string.IsNullOrEmpty(kind) ? "UIElement" : kind);
            go.AddComponent<RectTransform>();
            if (kind == "image" || kind == "panel") AddOptionalUiComponent(go, "UnityEngine.UI.Image");
            else if (kind == "text") AddOptionalUiComponent(go, "UnityEngine.UI.Text");
            else if (kind == "button") { AddOptionalUiComponent(go, "UnityEngine.UI.Image"); AddOptionalUiComponent(go, "UnityEngine.UI.Button"); }
        }
        go.layer = 5;
        go.transform.SetParent(parentCanvas.transform, worldPositionStays: false);
        AssignDefaultFontToUiTexts(go);
        return go;
    }

    static Type? TryFindUiType(string fullName)
    {
        var direct = GameDomain.ResolveType(fullName);
        if (direct != null) return direct;
        foreach (var asm in EnumerateLiveManagedAssemblies())
        {
            var t = asm.GetType(fullName, throwOnError: false);
            if (t != null) return t;
        }
        return null;
    }

    static void AddOptionalUiComponent(GameObject go, string fullName)
    {
        var t = TryFindUiType(fullName);
        if (t != null && typeof(Component).IsAssignableFrom(t))
            go.AddComponent(t);
    }

    // ── E011: ComponentReset, ComponentPasteAsNew, ComponentCatalogGet, MultiPropertySet,
    //          ObjectIconSet, FindReferencesInScene, ColliderEditSet ────────────────────────────

    static bool IsStructuralComponentProp(string name) =>
        name is "m_GameObject" or "m_Script" or "m_ObjectHideFlags" or "m_FileID" or "m_PathID"
            or "m_PrefabInstance" or "m_PrefabAsset" or "m_CorrespondingSourceObject"
            or "m_Children" or "m_Father" or "m_LocalIdentfierInFile";

    static void CopyComponentSerializedFields(Component src, Component dst)
    {
        using var soSrc = new SerializedObject(src);
        using var soDst = new SerializedObject(dst);
        soSrc.Update();
        soDst.Update();
        var it = soSrc.GetIterator();
        bool enter = true;
        while (it.Next(enter))
        {
            enter = false;
            if (it.depth != 0) continue;
            if (IsStructuralComponentProp(it.name ?? "")) continue;
            soDst.CopyFromSerializedProperty(it);
        }
        soDst.ApplyModifiedPropertiesWithoutUndo();
    }

    static BinVal? OpComponentReset(ReadOnlySpan<byte> req, ref int pos)
    {
        var compIds = ReadStrList(req, ref pos);
        if (compIds.Count == 0)
            throw new GuiOpError("invalid_argument", "ComponentReset requires at least one component handle.");

        var comps = new List<Component>(compIds.Count);
        for (int i = 0; i < compIds.Count; i++)
        {
            var c = RequireComponentHandle(compIds[i], "compIds");
            if (IsObjectInReadOnlyPrefabStage(c))
                throw new GuiOpError("read_only", "Cannot reset components inside a read-only Model Asset preview.");
            comps.Add(c);
        }

        string undoName = $"Reset {comps[0].GetType().Name}";
        int undoGroup = BeginGuiUndo(null, undoName);
        try
        {
            for (int i = 0; i < comps.Count; i++)
            {
                var comp = comps[i];
                if (!EditorSession.IsPlaying)
                    Undo.RecordObject(comp, undoName);

                if (comp is RectTransform rt)
                {
                    rt.localPosition = Vector3.zero;
                    rt.localRotation = Quaternion.identity;
                    rt.localScale = Vector3.one;
                    rt.anchorMin = new Vector2(0.5f, 0.5f);
                    rt.anchorMax = new Vector2(0.5f, 0.5f);
                    rt.pivot = new Vector2(0.5f, 0.5f);
                    rt.anchoredPosition3D = Vector3.zero;
                    rt.sizeDelta = new Vector2(100f, 100f);
                }
                else if (comp is Transform tr)
                {
                    tr.localPosition = Vector3.zero;
                    tr.localRotation = Quaternion.identity;
                    tr.localScale = Vector3.one;
                }
                else
                {
                    GameObject? tempGo = null;
                    try
                    {
                        tempGo = new GameObject("__UnboundResetScratch") { hideFlags = HideFlags.HideAndDontSave };
                        // Deactivate before AddComponent so Play Mode or [ExecuteAlways]/[ExecuteInEditMode]
                        // behaviours do not fire Awake/OnEnable/OnDisable/OnDestroy on the scratch instance.
                        tempGo.SetActive(false);
                        if (comp.gameObject != null && comp.gameObject.transform is RectTransform)
                            tempGo.AddComponent<RectTransform>();
                        var fresh = tempGo.AddComponent(comp.GetType());
                        if (fresh != null)
                            CopyComponentSerializedFields(fresh, comp);
                    }
                    finally
                    {
                        if (tempGo != null && !tempGo.m_Destroyed)
                            Object.DestroyImmediate(tempGo);
                    }

                    if (comp is MonoBehaviour mb)
                    {
                        var resetMi = mb.GetType().GetMethod(
                            "Reset",
                            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                            null,
                            Type.EmptyTypes,
                            null);
                        if (resetMi != null)
                        {
                            try { resetMi.Invoke(mb, null); }
                            catch (TargetInvocationException tie) { Debug.LogException(tie.InnerException ?? tie, mb); }
                            catch (Exception ex) { Debug.LogException(ex, mb); }
                        }
                    }
                }

                if (!EditorSession.IsPlaying)
                {
                    PrefabUtility.RecordPrefabInstancePropertyModifications(comp);
                    EditorUtility.SetDirty(comp);
                }
            }
        }
        finally { EndGuiUndo(undoGroup); }
        for (int i = 0; i < comps.Count; i++)
            MarkObjectSceneDirty(comps[i]);
        return null;
    }

    static BinVal? OpComponentPasteAsNew(ReadOnlySpan<byte> req, ref int pos)
    {
        var goIds = ReadStrList(req, ref pos);
        string typeName = ReadUtf8(req, ref pos);
        string? sourceCompId = ReadOptStr(req, ref pos);
        var fallbackProps = ReadBinVal(req, ref pos);

        if (goIds.Count == 0)
            throw new GuiOpError("invalid_argument", "ComponentPasteAsNew requires at least one target GameObject.");

        var type = ResolveManagedType(typeName, typeof(Component));
        if (type.IsAbstract || typeof(Transform).IsAssignableFrom(type))
            throw new GuiOpError("invalid_argument", $"Cannot paste component '{type.FullName}' as new.");

        var targets = new List<GameObject>(goIds.Count);
        for (int i = 0; i < goIds.Count; i++)
        {
            var go = RequireGameObjectHandle(goIds[i], "goIds");
            if (IsObjectInReadOnlyPrefabStage(go))
                throw new GuiOpError("read_only", "Cannot paste components inside a read-only Model Asset preview.");
            targets.Add(go);
        }

        Component? liveSrc = null;
        if (!string.IsNullOrEmpty(sourceCompId))
        {
            try
            {
                var c = RequireComponentHandle(sourceCompId, "sourceCompId");
                if (c.GetType() == type) liveSrc = c;
            }
            catch { }
        }

        string undoName = $"Paste {type.Name} As New";
        int undoGroup = BeginGuiUndo(null, undoName);
        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                var added = EditorSession.IsPlaying ? targets[i].AddComponent(type) : Undo.AddComponent(targets[i], type);
                if (added == null)
                    throw new GuiOpError("invalid_operation", $"Failed to add component '{type.FullName}'.");

                if (liveSrc != null)
                {
                    CopyComponentSerializedFields(liveSrc, added);
                }
                else if (fallbackProps.Tag == ValArray && fallbackProps.ArrVal != null)
                {
                    using var so = new SerializedObject(added);
                    so.Update();
                    for (int p = 0; p < fallbackProps.ArrVal.Count; p++)
                    {
                        var pair = fallbackProps.ArrVal[p];
                        if (pair.Tag != ValObject) continue;
                        string? pPath = pair.GetStr("path");
                        if (string.IsNullOrEmpty(pPath) || IsStructuralComponentProp(pPath)) continue;
                        if (!pair.TryGet("value", out var pVal)) continue;
                        var sp = so.FindProperty(pPath);
                        if (sp == null) continue;
                        try { ApplyBinValToProperty(sp, pVal, pPath); }
                        catch { }
                    }
                    so.ApplyModifiedPropertiesWithoutUndo();
                }

                if (!EditorSession.IsPlaying)
                {
                    PrefabUtility.RecordPrefabInstancePropertyModifications(added);
                    EditorUtility.SetDirty(added);
                }
            }
        }
        finally { EndGuiUndo(undoGroup); }
        for (int i = 0; i < targets.Count; i++)
            MarkObjectSceneDirty(targets[i]);
        return null;
    }

    static BinVal? s_ComponentCatalogCache;
    static int s_ComponentCatalogDomainGen = -1;

    static string InferBuiltinComponentCategory(Type t)
    {
        string name = t.Name;
        string ns = t.Namespace ?? "";
        if (ns.Contains("UI", StringComparison.Ordinal) || ns.Contains("EventSystems", StringComparison.Ordinal)
            || ns.Contains("TMPro", StringComparison.Ordinal)
            || name is "Canvas" or "CanvasRenderer" or "CanvasGroup")
            return "UI";
        if (name.EndsWith("2D", StringComparison.Ordinal) || ns.Contains("Physics2D", StringComparison.Ordinal))
            return "Physics 2D";
        if (name.Contains("Collider", StringComparison.Ordinal) || name.Contains("Rigidbody", StringComparison.Ordinal)
            || name.Contains("Joint", StringComparison.Ordinal) || name == "CharacterController"
            || name == "Cloth" || name == "ConstantForce" || name == "ArticulationBody")
            return "Physics";
        if (name.Contains("Audio", StringComparison.Ordinal))
            return "Audio";
        if (name.Contains("NavMesh", StringComparison.Ordinal) || name == "OffMeshLink")
            return "Navigation";
        if (name.Contains("Particle", StringComparison.Ordinal) || name.Contains("Trail", StringComparison.Ordinal)
            || name.Contains("LineRenderer", StringComparison.Ordinal) || name.Contains("LensFlare", StringComparison.Ordinal)
            || name.Contains("Projector", StringComparison.Ordinal))
            return "Effects";
        if (name == "MeshFilter" || name == "MeshRenderer" || name == "SkinnedMeshRenderer" || name == "TextMesh")
            return "Mesh";
        if (name.Contains("Camera", StringComparison.Ordinal) || name.Contains("Light", StringComparison.Ordinal)
            || name.Contains("Renderer", StringComparison.Ordinal) || name.Contains("Probe", StringComparison.Ordinal)
            || name is "LODGroup" or "Skybox" or "FlareLayer" or "OcclusionArea" or "OcclusionPortal" or "SortingGroup")
            return "Rendering";
        if (name.Contains("Animat", StringComparison.Ordinal) || name == "PlayableDirector")
            return "Miscellaneous";
        if (name.Contains("Tilemap", StringComparison.Ordinal) || name == "Grid")
            return "Tilemap";
        if (name.Contains("Video", StringComparison.Ordinal))
            return "Video";
        return "Miscellaneous";
    }

    static BinVal OpComponentCatalogGet()
    {
        int gen = GameDomain.Generation;
        if (s_ComponentCatalogCache != null && s_ComponentCatalogDomainGen == gen)
            return s_ComponentCatalogCache;

        var seen = new HashSet<Type>();
        var items = new List<(string MenuPath, string Category, string DisplayName, string TypeName, string FullName, bool IsScript, int Order)>(256);

        void Consider(Type t)
        {
            if (t == null || !seen.Add(t)) return;
            if (t.IsAbstract || t.IsInterface || t.ContainsGenericParameters) return;
            if (!typeof(Component).IsAssignableFrom(t)) return;
            if (t == typeof(Component) || t == typeof(Behaviour) || t == typeof(MonoBehaviour)
                || t == typeof(Transform) || t == typeof(RectTransform))
                return;

            bool isEngineAsm = EditorHooks.IsEngineOrEditorAssembly(t.Assembly);
            if (isEngineAsm && !t.IsPublic && !t.IsNestedPublic) return;
            if (!isEngineAsm && t.IsNestedPrivate) return;
            if ((t.Namespace ?? "").StartsWith("Unbound.", StringComparison.Ordinal)) return;

            var menuAttr = t.GetCustomAttribute<AddComponentMenu>(inherit: true);
            if (menuAttr != null && string.IsNullOrWhiteSpace(menuAttr.componentMenu))
                return; // [AddComponentMenu("")] explicitly hides a component from Add Component.

            bool isScript = !isEngineAsm && typeof(MonoBehaviour).IsAssignableFrom(t);
            string menuPath;
            string category;
            string displayName;
            int order = menuAttr?.componentOrder ?? 0;

            if (menuAttr != null && !string.IsNullOrEmpty(menuAttr.componentMenu))
            {
                menuPath = menuAttr.componentMenu.Trim('/');
                int lastSlash = menuPath.LastIndexOf('/');
                if (lastSlash > 0)
                {
                    category = menuPath.Substring(0, lastSlash);
                    displayName = menuPath.Substring(lastSlash + 1);
                }
                else
                {
                    category = isScript ? "Scripts" : InferBuiltinComponentCategory(t);
                    displayName = menuPath;
                    menuPath = $"{category}/{displayName}";
                }
            }
            else
            {
                category = isScript ? "Scripts" : InferBuiltinComponentCategory(t);
                displayName = t.Name;
                menuPath = $"{category}/{displayName}";
            }

            items.Add((menuPath, category, displayName, t.Name, t.FullName ?? t.Name, isScript, order));
        }

        foreach (var t in TypeCache.GetTypesDerivedFrom<Component>())
            Consider(t);
        foreach (var asm in EnumerateLiveManagedAssemblies())
            foreach (var t in GameDomain.SafeTypes(asm))
                Consider(t);

        items.Sort((a, b) =>
        {
            int c = string.Compare(a.Category, b.Category, StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
            c = a.Order.CompareTo(b.Order);
            if (c != 0) return c;
            return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
        });

        var arr = new List<BinVal>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            var it = items[i];
            arr.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["menuPath"] = BinVal.Str(it.MenuPath),
                ["category"] = BinVal.Str(it.Category),
                ["displayName"] = BinVal.Str(it.DisplayName),
                ["typeName"] = BinVal.Str(it.TypeName),
                ["fullName"] = BinVal.Str(it.FullName),
                ["isScript"] = BinVal.Bool(it.IsScript),
                ["order"] = BinVal.I64(it.Order),
            }));
        }

        s_ComponentCatalogCache = BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["generation"] = BinVal.I64(gen),
            ["items"] = BinVal.Arr(arr),
        });
        s_ComponentCatalogDomainGen = gen;
        return s_ComponentCatalogCache;
    }

    static BinVal? OpMultiPropertySet(ReadOnlySpan<byte> req, ref int pos)
    {
        var targetIds = ReadStrList(req, ref pos);
        string propPath = ReadUtf8(req, ref pos);
        var val = ReadBinVal(req, ref pos);
        string? undoName = pos < req.Length ? ReadOptStr(req, ref pos) : null;

        if (targetIds.Count == 0)
            throw new GuiOpError("invalid_argument", "MultiPropertySet requires at least one target handle.");

        var targets = new List<Object>(targetIds.Count);
        for (int i = 0; i < targetIds.Count; i++)
        {
            var obj = RequireObjectHandle(targetIds[i], "targetIds");
            if (IsObjectInReadOnlyPrefabStage(obj))
                throw new GuiOpError("read_only", "Cannot edit properties inside a read-only Model Asset preview.");
            targets.Add(obj);
        }

        bool sameType = true;
        var firstType = targets[0].GetType();
        for (int i = 1; i < targets.Count; i++)
            if (targets[i].GetType() != firstType) { sameType = false; break; }

        int undoGroup = BeginGuiUndo(undoName, $"Set {propPath}");
        try
        {
            if (sameType)
            {
                using var so = new SerializedObject(targets.ToArray());
                so.Update();
                var prop = so.FindProperty(propPath);
                if (prop == null)
                    throw new GuiOpError("not_found", $"Property '{propPath}' not found on {firstType.Name}.");
                ApplyBinValToProperty(prop, val, propPath);
                if (!EditorSession.IsPlaying) so.ApplyModifiedProperties();
                else so.ApplyModifiedPropertiesWithoutUndo();
            }
            else
            {
                for (int i = 0; i < targets.Count; i++)
                    WriteSerializedPropertyBin(targets[i], propPath, val, withUndo: !EditorSession.IsPlaying);
            }
        }
        finally { EndGuiUndo(undoGroup); }

        for (int i = 0; i < targets.Count; i++)
            MarkObjectSceneDirty(targets[i]);
        return null;
    }

    static readonly string[] s_ObjectIconPresetNames =
    {
        "sv_label_0", "sv_label_1", "sv_label_2", "sv_label_3",
        "sv_label_4", "sv_label_5", "sv_label_6", "sv_label_7",
        "sv_icon_dot0_pix16_gizmo", "sv_icon_dot1_pix16_gizmo", "sv_icon_dot2_pix16_gizmo", "sv_icon_dot3_pix16_gizmo",
        "sv_icon_dot4_pix16_gizmo", "sv_icon_dot5_pix16_gizmo", "sv_icon_dot6_pix16_gizmo", "sv_icon_dot7_pix16_gizmo",
    };

    static readonly Texture2D?[] s_ObjectIconPresetTextures = new Texture2D?[16];

    static Texture2D GetOrCreatePresetIconTexture(int presetId)
    {
        var existing = s_ObjectIconPresetTextures[presetId];
        if (existing != null && !existing.m_Destroyed)
            return existing;
        var tex = new Texture2D(16, 16)
        {
            name = s_ObjectIconPresetNames[presetId],
            hideFlags = HideFlags.HideAndDontSave,
        };
        s_ObjectIconPresetTextures[presetId] = tex;
        return tex;
    }

    static int GetObjectIconPresetId(GameObject go)
    {
        var icon = EditorGUIUtility.GetIconForObject(go);
        if (icon == null || icon.m_Destroyed) return -1;
        string name = icon.name ?? "";
        for (int i = 0; i < s_ObjectIconPresetNames.Length; i++)
            if (string.Equals(name, s_ObjectIconPresetNames[i], StringComparison.Ordinal))
                return i;
        return 100;
    }

    static BinVal? OpObjectIconSet(ReadOnlySpan<byte> req, ref int pos)
    {
        var targetIds = ReadStrList(req, ref pos);
        int presetId = ReadI32(req, ref pos);
        string? assetPath = ReadOptStr(req, ref pos);

        if (targetIds.Count == 0)
            throw new GuiOpError("invalid_argument", "ObjectIconSet requires at least one target handle.");

        var targets = new List<Object>(targetIds.Count);
        for (int i = 0; i < targetIds.Count; i++)
        {
            var obj = RequireObjectHandle(targetIds[i], "targetIds");
            if (IsObjectInReadOnlyPrefabStage(obj))
                throw new GuiOpError("read_only", "Cannot edit icons inside a read-only Model Asset preview.");
            targets.Add(obj);
        }

        Texture2D? iconTex = null;
        if (presetId >= 0 && presetId < s_ObjectIconPresetNames.Length)
        {
            iconTex = GetOrCreatePresetIconTexture(presetId);
        }
        else if (!string.IsNullOrEmpty(assetPath))
        {
            iconTex = AssetDatabase.LoadAssetAtPath<Texture2D>(assetPath.Replace('\\', '/'));
            if (iconTex == null)
                throw new GuiOpError("not_found", $"Texture icon asset '{assetPath}' could not be loaded.");
        }

        int undoGroup = BeginGuiUndo(null, "Set Object Icon");
        try
        {
            for (int i = 0; i < targets.Count; i++)
            {
                if (!EditorSession.IsPlaying)
                    Undo.RecordObject(targets[i], "Set Object Icon");
                EditorGUIUtility.SetIconForObject(targets[i], iconTex);
            }
        }
        finally { EndGuiUndo(undoGroup); }
        for (int i = 0; i < targets.Count; i++)
            MarkObjectSceneDirty(targets[i]);
        return null;
    }

    static BinVal OpFindReferencesInScene(ReadOnlySpan<byte> req, ref int pos)
    {
        string targetSpec = ReadUtf8(req, ref pos);
        if (string.IsNullOrEmpty(targetSpec))
            throw new GuiOpError("invalid_argument", "FindReferencesInScene requires a target handle or asset path.");

        var matchTargets = new HashSet<Object>();
        if (targetSpec.StartsWith("go:", StringComparison.Ordinal)
            || targetSpec.StartsWith("comp:", StringComparison.Ordinal)
            || targetSpec.StartsWith("obj:", StringComparison.Ordinal)
            || int.TryParse(targetSpec, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            var obj = RequireObjectHandle(targetSpec, "target");
            matchTargets.Add(obj);
            if (obj is GameObject targetGo)
            {
                for (int i = 0; i < targetGo.m_Components.Count; i++)
                    if (targetGo.m_Components[i] is Component c && !c.m_Destroyed)
                        matchTargets.Add(c);
            }
        }
        else
        {
            string p = ValidateGuiReadPath(targetSpec);
            foreach (var asset in AssetDatabase.LoadAllAssetsAtPath(p))
                if (asset != null && !asset.m_Destroyed)
                    matchTargets.Add(asset);
            var main = AssetDatabase.LoadMainAssetAtPath(p);
            if (main != null && !main.m_Destroyed)
                matchTargets.Add(main);
        }

        var matches = new List<BinVal>();
        var matchedGoIds = new HashSet<int>();

        void ScanGameObject(GameObject go)
        {
            if (go == null || go.m_Destroyed) return;
            var comps = go.m_Components;
            for (int i = 0; i < comps.Count; i++)
            {
                var c = comps[i];
                if (c == null || c.m_Destroyed || c is Transform) continue;
                try
                {
                    using var so = new SerializedObject(c);
                    so.Update();
                    var it = so.GetIterator();
                    bool enter = true;
                    while (it.Next(enter))
                    {
                        enter = true;
                        if (it.propertyType != SerializedPropertyType.ObjectReference) continue;
                        if (it.name is "m_GameObject" or "m_PrefabInstance" or "m_PrefabAsset" or "m_CorrespondingSourceObject")
                            continue;
                        var refObj = it.objectReferenceValue;
                        if (refObj != null && !refObj.m_Destroyed && matchTargets.Contains(refObj))
                        {
                            if (matchedGoIds.Add(go.GetInstanceID()))
                            {
                                matches.Add(BinVal.Obj(new Dictionary<string, BinVal>
                                {
                                    ["id"] = BinVal.Str($"go:{EditorSession.SessionGeneration}:{go.GetInstanceID()}"),
                                    ["name"] = BinVal.Str(go.name ?? ""),
                                    ["path"] = BinVal.Str(BuildHierarchyPath(go.transform)),
                                    ["componentName"] = BinVal.Str(c.GetType().Name),
                                    ["propertyPath"] = BinVal.Str(it.propertyPath ?? ""),
                                }));
                            }
                            break;
                        }
                    }
                }
                catch { }
            }
            var tr = go.m_Transform;
            if (tr != null)
            {
                for (int i = 0; i < tr.m_Children.Count; i++)
                {
                    var childGo = tr.m_Children[i]?.m_GameObject;
                    if (childGo != null && !childGo.m_Destroyed)
                        ScanGameObject(childGo);
                }
            }
        }

        var stageRoot = ActiveStageRoot;
        if (stageRoot != null)
        {
            ScanGameObject(stageRoot);
        }
        else
        {
            var loaded = SceneRegistry.Loaded;
            for (int s = 0; s < loaded.Count; s++)
            {
                var sc = loaded[s];
                if (sc == null || !sc.IsLoaded || SceneRegistry.IsDontDestroyOnLoad(sc)) continue;
                for (int r = 0; r < sc.Roots.Count; r++)
                    ScanGameObject(sc.Roots[r]);
            }
        }

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["count"] = BinVal.I64(matches.Count),
            ["matches"] = BinVal.Arr(matches),
        });
    }

    static BinVal? OpColliderEditSet(ReadOnlySpan<byte> req, ref int pos)
    {
        string? compId = ReadOptStr(req, ref pos);
        if (string.IsNullOrEmpty(compId))
        {
            EditModeView.EditingCollider = null;
            return null;
        }
        var comp = RequireComponentHandle(compId, "compId");
        if (comp is not Collider col)
            throw new GuiOpError("type_mismatch", $"Component '{comp.GetType().Name}' is not a Collider.");
        EditModeView.EditingCollider = col;
        return null;
    }

    // ── E014: Scene Visibility, Scene Picking & Multi-Selection Copy/Cut/Paste/Duplicate ──────

    static UnityEngine.SceneManagement.Scene? ResolveSceneByRef(string sceneRef)
    {
        if (string.IsNullOrEmpty(sceneRef)) return null;
        for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
        {
            var s = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
            if (!s.IsValid() || !s.isLoaded) continue;
            if (string.Equals(s.path, sceneRef, StringComparison.OrdinalIgnoreCase)
                || string.Equals(s.name, sceneRef, StringComparison.OrdinalIgnoreCase))
            {
                return s;
            }
        }
        return null;
    }

    static List<GameObject> ResolveGameObjectHandles(ReadOnlySpan<byte> req, ref int pos)
    {
        int count = (int)Math.Min(ReadU32(req, ref pos), 65536u);
        var list = new List<GameObject>(count);
        var seen = new HashSet<int>();
        for (int i = 0; i < count; i++)
        {
            string id = ReadUtf8(req, ref pos);
            if (TryResolveGameObjectHandle(id, out var go) && go != null && !go.m_Destroyed && seen.Add(go.m_InstanceID))
                list.Add(go);
        }
        return list;
    }

    static bool TryResolveGameObjectHandle(string handle, out GameObject? go)
    {
        go = null;
        if (string.IsNullOrEmpty(handle)) return false;
        try
        {
            go = RequireGameObjectHandle(handle);
            return go != null && !go.m_Destroyed;
        }
        catch
        {
            return false;
        }
    }

    static BinVal OpSceneVisibilitySet(ReadOnlySpan<byte> req, ref int pos)
    {
        // action: 0=Hide, 1=Show, 2=Toggle, 3=Isolate, 4=ExitIsolation, 5=ShowAll, 6=HideAll, 7=SetEnabled, 8=ToggleScene
        byte action = ReadU8(req, ref pos);
        bool includeDescendants = ReadBool(req, ref pos);
        var svm = SceneVisibilityManager.instance;

        switch (action)
        {
            case 0: // Hide
            {
                var gos = ResolveGameObjectHandles(req, ref pos);
                if (gos.Count > 0) svm.Hide(gos.ToArray(), includeDescendants);
                break;
            }
            case 1: // Show
            {
                var gos = ResolveGameObjectHandles(req, ref pos);
                if (gos.Count > 0) svm.Show(gos.ToArray(), includeDescendants);
                break;
            }
            case 2: // Toggle
            {
                var gos = ResolveGameObjectHandles(req, ref pos);
                if (gos.Count == 1)
                {
                    svm.ToggleVisibility(gos[0], includeDescendants);
                }
                else if (gos.Count > 1)
                {
                    bool anyVisible = false;
                    for (int i = 0; i < gos.Count; i++)
                    {
                        if (!svm.IsHidden(gos[i])) { anyVisible = true; break; }
                    }
                    if (anyVisible) svm.Hide(gos.ToArray(), includeDescendants);
                    else svm.Show(gos.ToArray(), includeDescendants);
                }
                break;
            }
            case 3: // Isolate
            {
                var gos = ResolveGameObjectHandles(req, ref pos);
                if (gos.Count > 0)
                {
                    if (svm.IsCurrentStageIsolated() && IsExactIsolatedSelection(svm, gos, includeDescendants))
                    {
                        svm.ExitIsolation();
                        break;
                    }
                    svm.Isolate(gos.ToArray(), includeDescendants);
                    if (ActiveStageRoot is { } stageRoot && !stageRoot.m_Destroyed)
                    {
                        svm.Hide(stageRoot, includeDescendants: true);
                        svm.Show(gos.ToArray(), includeDescendants);
                    }
                }
                break;
            }
            case 4: // ExitIsolation
            {
                _ = ReadU32(req, ref pos);
                svm.ExitIsolation();
                break;
            }
            case 5: // ShowAll
            {
                _ = ReadU32(req, ref pos);
                if (svm.IsCurrentStageIsolated())
                    svm.ExitIsolation();
                svm.ShowAll();
                if (ActiveStageRoot is { } stageRoot && !stageRoot.m_Destroyed)
                    svm.Show(stageRoot, includeDescendants: true);
                break;
            }
            case 6: // HideAll
            {
                _ = ReadU32(req, ref pos);
                svm.HideAll();
                if (ActiveStageRoot is { } stageRoot && !stageRoot.m_Destroyed)
                    svm.Hide(stageRoot, includeDescendants: true);
                break;
            }
            case 7: // SetEnabled
            {
                _ = ReadU32(req, ref pos);
                svm.enableSceneVisibility = includeDescendants;
                break;
            }
            case 8: // ToggleScene
            {
                int count = (int)Math.Min(ReadU32(req, ref pos), 64u);
                for (int i = 0; i < count; i++)
                {
                    string sceneRef = ReadUtf8(req, ref pos);
                    var sceneOpt = ResolveSceneByRef(sceneRef);
                    if (sceneOpt is { } sc)
                    {
                        if (svm.IsHidden(sc)) svm.Show(sc);
                        else svm.Hide(sc);
                    }
                }
                break;
            }
            default:
                throw new GuiOpError("invalid_argument", $"Unknown SceneVisibilitySet action {action}.");
        }

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["isIsolated"] = BinVal.Bool(svm.IsCurrentStageIsolated()),
            ["visibilityEnabled"] = BinVal.Bool(svm.enableSceneVisibility),
        });
    }

    static bool IsExactIsolatedSelection(SceneVisibilityManager svm, List<GameObject> targets, bool includeDescendants)
    {
        var expectedVisible = new HashSet<int>();
        void AddExpected(GameObject go)
        {
            expectedVisible.Add(go.GetInstanceID());
            if (!includeDescendants) return;
            var tr = go.transform;
            for (int i = 0; i < tr.childCount; i++)
                AddExpected(tr.GetChild(i).gameObject);
        }
        for (int i = 0; i < targets.Count; i++)
            AddExpected(targets[i]);

        bool MatchesTree(GameObject go)
        {
            bool shouldBeVisible = expectedVisible.Contains(go.GetInstanceID());
            bool isVisible = !svm.IsHidden(go);
            if (isVisible != shouldBeVisible) return false;
            var tr = go.transform;
            for (int i = 0; i < tr.childCount; i++)
                if (!MatchesTree(tr.GetChild(i).gameObject)) return false;
            return true;
        }

        if (ActiveStageRoot is { } stageRoot && !stageRoot.m_Destroyed)
            return MatchesTree(stageRoot);

        for (int s = 0; s < SceneManager.sceneCount; s++)
        {
            var sc = SceneManager.GetSceneAt(s);
            if (!sc.isLoaded) continue;
            var data = SceneRegistry.Get(new SceneHandle(sc.m_Handle));
            if (data == null) continue;
            var roots = data.Roots;
            for (int r = 0; r < roots.Count; r++)
            {
                var root = roots[r];
                if (root == null || root.m_Destroyed) continue;
                if (!MatchesTree(root)) return false;
            }
        }
        return true;
    }

    static BinVal OpScenePickingSet(ReadOnlySpan<byte> req, ref int pos)
    {
        // action: 0=Disable, 1=Enable, 2=Toggle, 3=EnableAll, 4=DisableAll, 5=SetEnabled, 6=ToggleScene
        byte action = ReadU8(req, ref pos);
        bool includeDescendants = ReadBool(req, ref pos);
        var svm = SceneVisibilityManager.instance;

        switch (action)
        {
            case 0: // Disable
            {
                var gos = ResolveGameObjectHandles(req, ref pos);
                if (gos.Count > 0) svm.DisablePicking(gos.ToArray(), includeDescendants);
                break;
            }
            case 1: // Enable
            {
                var gos = ResolveGameObjectHandles(req, ref pos);
                if (gos.Count > 0) svm.EnablePicking(gos.ToArray(), includeDescendants);
                break;
            }
            case 2: // Toggle
            {
                var gos = ResolveGameObjectHandles(req, ref pos);
                if (gos.Count == 1)
                {
                    svm.TogglePicking(gos[0], includeDescendants);
                }
                else if (gos.Count > 1)
                {
                    bool anyPickable = false;
                    for (int i = 0; i < gos.Count; i++)
                    {
                        if (!svm.IsPickingDisabled(gos[i])) { anyPickable = true; break; }
                    }
                    if (anyPickable) svm.DisablePicking(gos.ToArray(), includeDescendants);
                    else svm.EnablePicking(gos.ToArray(), includeDescendants);
                }
                break;
            }
            case 3: // EnableAll
            {
                _ = ReadU32(req, ref pos);
                svm.EnableAllPicking();
                if (ActiveStageRoot is { } stageRoot && !stageRoot.m_Destroyed)
                    svm.EnablePicking(stageRoot, includeDescendants: true);
                break;
            }
            case 4: // DisableAll
            {
                _ = ReadU32(req, ref pos);
                svm.DisableAllPicking();
                if (ActiveStageRoot is { } stageRoot && !stageRoot.m_Destroyed)
                    svm.DisablePicking(stageRoot, includeDescendants: true);
                break;
            }
            case 5: // SetEnabled
            {
                _ = ReadU32(req, ref pos);
                svm.enableScenePicking = includeDescendants;
                break;
            }
            case 6: // ToggleScene
            {
                int count = (int)Math.Min(ReadU32(req, ref pos), 64u);
                for (int i = 0; i < count; i++)
                {
                    string sceneRef = ReadUtf8(req, ref pos);
                    var sceneOpt = ResolveSceneByRef(sceneRef);
                    if (sceneOpt is { } sc)
                    {
                        if (svm.IsPickingDisabled(sc)) svm.EnablePicking(sc);
                        else svm.DisablePicking(sc);
                    }
                }
                break;
            }
            default:
                throw new GuiOpError("invalid_argument", $"Unknown ScenePickingSet action {action}.");
        }

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["pickingEnabled"] = BinVal.Bool(svm.enableScenePicking),
        });
    }

    // ── GameObject Clipboard (detached inactive preview holder; safe across Cut & Delete) ─────

    static UnityEngine.SceneManagement.Scene s_ClipboardScene;
    static GameObject? s_ClipboardHolder;
    static readonly List<GameObject> s_ClipboardItems = new();
    static int s_ClipboardDomainGen = -1;
    static long s_ClipboardSessionGen = -1;

    static void ResetClipboardIfStale()
    {
        if (s_ClipboardDomainGen == GameDomain.Generation
            && s_ClipboardSessionGen == EditorSession.SessionGeneration
            && s_ClipboardScene.IsValid()
            && s_ClipboardHolder != null && !s_ClipboardHolder.m_Destroyed)
        {
            return;
        }
        DisposeClipboardResources();
        s_ClipboardDomainGen = GameDomain.Generation;
        s_ClipboardSessionGen = EditorSession.SessionGeneration;
    }

    internal static void DisposeClipboardForTests() => DisposeClipboardResources();

    static void DisposeClipboardResources()
    {
        for (int i = 0; i < s_ClipboardItems.Count; i++)
        {
            var item = s_ClipboardItems[i];
            if (item != null && !item.m_Destroyed)
            {
                try { Object.DestroyImmediate(item); } catch { }
            }
        }
        s_ClipboardItems.Clear();
        if (s_ClipboardHolder != null && !s_ClipboardHolder.m_Destroyed)
        {
            try { Object.DestroyImmediate(s_ClipboardHolder); } catch { }
        }
        s_ClipboardHolder = null;
        if (s_ClipboardScene.IsValid())
        {
            try { EditorSceneManager.ClosePreviewScene(s_ClipboardScene); } catch { }
            s_ClipboardScene = default;
        }
    }

    static void EnsureClipboardHolder()
    {
        ResetClipboardIfStale();
        if (!s_ClipboardScene.IsValid())
            s_ClipboardScene = EditorSceneManager.NewPreviewScene();
        if (s_ClipboardHolder == null || s_ClipboardHolder.m_Destroyed)
        {
            s_ClipboardHolder = new GameObject("__UnboundClipboardHolder")
            {
                hideFlags = HideFlags.HideAndDontSave,
            };
            s_ClipboardHolder.SetActive(false);
            UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(s_ClipboardHolder, s_ClipboardScene);
        }
    }

    static List<GameObject> FilterTopLevelGameObjects(List<GameObject> input)
    {
        if (input.Count <= 1) return input;
        var idSet = new HashSet<int>(input.Count);
        for (int i = 0; i < input.Count; i++)
            idSet.Add(input[i].m_InstanceID);

        var roots = new List<GameObject>(input.Count);
        for (int i = 0; i < input.Count; i++)
        {
            var go = input[i];
            bool hasSelectedAncestor = false;
            for (var p = go.transform.parent; p != null; p = p.parent)
            {
                if (idSet.Contains(p.gameObject.m_InstanceID))
                {
                    hasSelectedAncestor = true;
                    break;
                }
            }
            if (!hasSelectedAncestor)
                roots.Add(go);
        }
        return roots;
    }

    static void SetHideFlagsRecursiveClipboard(GameObject go, HideFlags flags)
    {
        go.hideFlags = flags;
        var t = go.transform;
        for (int i = 0; i < t.childCount; i++)
            SetHideFlagsRecursiveClipboard(t.GetChild(i).gameObject, flags);
    }

    static void CopyIntoClipboard(List<GameObject> topLevel)
    {
        EnsureClipboardHolder();
        for (int i = 0; i < s_ClipboardItems.Count; i++)
        {
            var prev = s_ClipboardItems[i];
            if (prev != null && !prev.m_Destroyed)
            {
                try { Object.DestroyImmediate(prev); } catch { }
            }
        }
        s_ClipboardItems.Clear();

        for (int i = 0; i < topLevel.Count; i++)
        {
            var src = topLevel[i];
            if (src == null || src.m_Destroyed) continue;
            var template = Object.Instantiate(src, s_ClipboardHolder!.transform, worldPositionStays: false);
            template.name = src.name;
            SetHideFlagsRecursiveClipboard(template, HideFlags.HideAndDontSave);
            s_ClipboardItems.Add(template);
        }
    }

    static BinVal OpGameObjectCopyPaste(ReadOnlySpan<byte> req, ref int pos)
    {
        // action: 0=Copy, 1=Cut, 2=Paste, 3=PasteAsChild, 4=Duplicate
        byte action = ReadU8(req, ref pos);
        string? targetParentId = ReadOptStr(req, ref pos);
        string? targetSceneName = ReadOptStr(req, ref pos);
        var requested = ResolveGameObjectHandles(req, ref pos);
        var topLevel = FilterTopLevelGameObjects(requested);

        var createdIds = new List<BinVal>();
        var createdGos = new List<GameObject>();

        switch (action)
        {
            case 0: // Copy
            {
                if (topLevel.Count > 0)
                    CopyIntoClipboard(topLevel);
                break;
            }
            case 1: // Cut
            {
                var stageRoot = ActiveStageRoot;
                var cuttable = new List<GameObject>(topLevel.Count);
                for (int i = 0; i < topLevel.Count; i++)
                {
                    var go = topLevel[i];
                    if (IsObjectInReadOnlyPrefabStage(go))
                        throw new GuiOpError("read_only", "Cannot cut objects inside a read-only Model Asset preview.");
                    if (stageRoot != null && ReferenceEquals(go, stageRoot))
                        continue;
                    cuttable.Add(go);
                }
                if (cuttable.Count > 0)
                {
                    CopyIntoClipboard(cuttable);
                    int undoGroup = BeginGuiUndo(null, "Cut GameObject");
                    try
                    {
                        for (int i = 0; i < cuttable.Count; i++)
                        {
                            var go = cuttable[i];
                            if (go == null || go.m_Destroyed) continue;
                            var sc = SceneRegistry.Get(go.m_Scene);
                            if (EditorSession.IsPlaying)
                                Object.Destroy(go);
                            else
                                Undo.DestroyObjectImmediate(go);
                            if (sc != null && !sc.IsPreview && !EditorSession.IsPlaying)
                                EditorSceneManager.MarkSceneDirty(new UnityEngine.SceneManagement.Scene { m_Handle = sc.Handle.Value });
                        }
                    }
                    finally { EndGuiUndo(undoGroup); }
                    if (ActivePreviewStage is PrefabStage ps && ps.isValid)
                        ps.MarkStageDirty(triggerAutoSave: true);
                    SceneRegistry.BumpHierarchyRevision();
                }
                break;
            }
            case 2: // Paste
            case 3: // PasteAsChild
            {
                ResetClipboardIfStale();
                if (s_ClipboardItems.Count == 0)
                    break;
                if (ActiveStageIsReadOnly)
                    throw new GuiOpError("read_only", "Cannot paste objects inside a read-only Model Asset preview.");

                Transform? parentTr = null;
                SceneData? destScene = null;
                if (!string.IsNullOrEmpty(targetParentId) && TryResolveGameObjectHandle(targetParentId, out var targetGo) && targetGo != null)
                {
                    if (action == 3)
                    {
                        parentTr = targetGo.transform;
                    }
                    else
                    {
                        parentTr = targetGo.transform.parent;
                        if (parentTr == null)
                            destScene = SceneRegistry.Get(targetGo.m_Scene);
                    }
                }
                if (parentTr == null && ActiveStageRoot is { } stageRoot && !stageRoot.m_Destroyed)
                {
                    // Inside a Prefab Stage, pasting with the stage root (or nothing) selected must
                    // parent under stageRoot so the pasted subtree stays visible and saved with the prefab.
                    parentTr = stageRoot.transform;
                    destScene = null;
                }
                else if (parentTr == null && destScene == null && !string.IsNullOrEmpty(targetSceneName) && ResolveSceneByRef(targetSceneName) is { } sc)
                {
                    destScene = SceneRegistry.Get(new SceneHandle(sc.m_Handle));
                }
                if (parentTr == null && destScene == null)
                    destScene = SceneRegistry.Active;

                string undoName = action == 3 ? "Paste As Child" : "Paste GameObject";
                int undoGroup = BeginGuiUndo(null, undoName);
                try
                {
                    for (int i = 0; i < s_ClipboardItems.Count; i++)
                    {
                        var tpl = s_ClipboardItems[i];
                        if (tpl == null || tpl.m_Destroyed) continue;
                        var inst = Object.Instantiate(tpl, parentTr, worldPositionStays: false);
                        inst.name = tpl.name;
                        SetHideFlagsRecursiveClipboard(inst, HideFlags.None);
                        if (parentTr == null && destScene != null && inst.m_Scene != destScene.Handle)
                            SceneRegistry.MoveToScene(inst, destScene);
                        Undo.RegisterCreatedObjectUndo(inst, EffectiveGuiUndoName(null, undoName));
                        MarkObjectStageOrSceneDirty(inst);
                        createdGos.Add(inst);
                        createdIds.Add(BinVal.Str(MakeObjectHandle(inst)));
                    }
                }
                finally { EndGuiUndo(undoGroup); }

                if (createdGos.Count > 0)
                {
                    Selection.objects = createdGos.ToArray();
                    EditModeView.UpdatePivotFromSelection();
                    SceneRegistry.BumpHierarchyRevision();
                }
                break;
            }
            case 4: // Duplicate (multi-selection, single Undo step)
            {
                var stageRoot = ActiveStageRoot;
                var dupList = new List<GameObject>(topLevel.Count);
                for (int i = 0; i < topLevel.Count; i++)
                {
                    var src = topLevel[i];
                    if (IsObjectInReadOnlyPrefabStage(src))
                        throw new GuiOpError("read_only", "Cannot duplicate objects inside a read-only Model Asset preview.");
                    if (stageRoot != null && ReferenceEquals(src, stageRoot))
                        continue;
                    dupList.Add(src);
                }
                if (dupList.Count > 0)
                {
                    int undoGroup = BeginGuiUndo(null, "Duplicate GameObject");
                    try
                    {
                        for (int i = 0; i < dupList.Count; i++)
                        {
                            var src = dupList[i];
                            var parentTr = src.transform.parent;
                            int origSibling = src.transform.GetSiblingIndex();
                            var clone = Object.Instantiate(src, parentTr, worldPositionStays: false);
                            clone.name = src.name;
                            if (parentTr == null && SceneRegistry.Get(src.m_Scene) is SceneData srcScene && clone.m_Scene != srcScene.Handle)
                                SceneRegistry.MoveToScene(clone, srcScene);
                            if (parentTr != null)
                                clone.transform.SetSiblingIndex(origSibling + 1);
                            Undo.RegisterCreatedObjectUndo(clone, EffectiveGuiUndoName(null, "Duplicate GameObject"));
                            MarkObjectStageOrSceneDirty(clone);
                            createdGos.Add(clone);
                            createdIds.Add(BinVal.Str(MakeObjectHandle(clone)));
                        }
                    }
                    finally { EndGuiUndo(undoGroup); }

                    if (createdGos.Count > 0)
                    {
                        Selection.objects = createdGos.ToArray();
                        EditModeView.UpdatePivotFromSelection();
                        SceneRegistry.BumpHierarchyRevision();
                    }
                }
                break;
            }
            default:
                throw new GuiOpError("invalid_argument", $"Unknown GameObjectCopyPaste action {action}.");
        }

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["ids"] = BinVal.Arr(createdIds),
            ["clipboardCount"] = BinVal.I64(s_ClipboardItems.Count),
        });
    }
}
