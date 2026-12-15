using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Audio;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using EditModeView = Unbound.Editor.EditModeView;
using EditorSession = Unbound.Editor.EditorSession;

namespace Unbound.Host;

public static unsafe partial class EditorGuiNativeBridge
{
    // ── 1. Navigation (NavMesh Bake / Clear / Settings / Areas) ───────────────────────────────

    static float s_NavAgentRadius = 0.5f;
    static float s_NavAgentHeight = 2.0f;
    static float s_NavAgentSlope = 45.0f;
    static float s_NavAgentClimb = 0.4f;
    static readonly string[] s_NavAreaNames = InitNavAreaNames();

    static string[] InitNavAreaNames()
    {
        var arr = new string[32];
        arr[0] = "Walkable";
        arr[1] = "Not Walkable";
        arr[2] = "Jump";
        for (int i = 3; i < 32; i++) arr[i] = "";
        return arr;
    }

    static void SyncNavSettingsFromEngine()
    {
        if (NavMesh.GetSettingsCount() > 0)
        {
            var s = NavMesh.GetSettingsByIndex(0);
            if (s.agentRadius > 0f) s_NavAgentRadius = s.agentRadius;
            if (s.agentHeight > 0f) s_NavAgentHeight = s.agentHeight;
            if (s.agentSlope >= 0f && s.agentSlope <= 60f) s_NavAgentSlope = s.agentSlope;
            if (s.agentClimb >= 0f) s_NavAgentClimb = s.agentClimb;
        }
    }

    static BinVal BuildNavMeshStateBinVal(int lastSourceCount = 0)
    {
        SyncNavSettingsFromEngine();

        int tileCount = 0;
        int polyCount = 0;
        int vertCount = 0;
        int triCount = 0;
        bool hasData = false;

        foreach (var inst in NavWorld.Data)
        {
            var data = inst?.Data;
            if (data == null || data.m_Destroyed) continue;
            if (data.m_Tiles != null && data.m_Tiles.Count > 0)
            {
                hasData = true;
                tileCount += data.m_Tiles.Count;
                foreach (var tile in data.m_Tiles)
                {
                    if (tile?.header == null) continue;
                    polyCount += tile.header.polyCount;
                    vertCount += tile.header.vertCount;
                    triCount += tile.header.detailTriCount;
                }
            }
        }
        if (hasData && triCount == 0)
        {
            var tri = NavMesh.CalculateTriangulation();
            if (tri.indices != null) triCount = tri.indices.Length / 3;
            if (tri.vertices != null && vertCount == 0) vertCount = tri.vertices.Length;
        }

        var areas = new List<BinVal>(32);
        for (int i = 0; i < 32; i++)
        {
            string nm = i < s_NavAreaNames.Length ? s_NavAreaNames[i] : "";
            if (i >= 3 && string.IsNullOrEmpty(nm))
            {
                string fromNav = NavMesh.GetAreaFromName($"User {i}") >= 0 ? $"User {i}" : "";
                if (!string.IsNullOrEmpty(fromNav)) nm = fromNav;
            }
            float cost = NavMesh.GetAreaCost(i);
            if (!float.IsFinite(cost) || cost <= 0f) cost = 1f;
            areas.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["index"] = BinVal.I64(i),
                ["name"] = BinVal.Str(nm),
                ["cost"] = BinVal.F64(SafeFinite(cost)),
                ["builtin"] = BinVal.Bool(i < 3),
            }));
        }

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["hasData"] = BinVal.Bool(hasData),
            ["tileCount"] = BinVal.I64(tileCount),
            ["polygonCount"] = BinVal.I64(polyCount),
            ["vertexCount"] = BinVal.I64(vertCount),
            ["triangleCount"] = BinVal.I64(triCount),
            ["sourceCount"] = BinVal.I64(lastSourceCount),
            ["agentRadius"] = BinVal.F64(SafeFinite(s_NavAgentRadius)),
            ["agentHeight"] = BinVal.F64(SafeFinite(s_NavAgentHeight)),
            ["agentSlope"] = BinVal.F64(SafeFinite(s_NavAgentSlope)),
            ["agentClimb"] = BinVal.F64(SafeFinite(s_NavAgentClimb)),
            ["showNavMesh"] = BinVal.Bool(EditModeView.ShowNavMesh),
            ["areas"] = BinVal.Arr(areas),
        });
    }

    static BinVal OpNavMeshGet() => BuildNavMeshStateBinVal();

    static void CollectGuiNavMeshSources(
        SceneData scene,
        bool staticOnly,
        NavMeshCollectGeometry collectGeometry,
        int defaultArea,
        List<NavMeshBuildSource> sources,
        ref Bounds bounds,
        ref bool hasBounds)
    {
        if (scene == null || !scene.IsLoaded) return;
        foreach (var root in scene.Roots)
            if (root != null && !root.m_Destroyed)
                CollectGuiNavMeshSourcesWalk(root.m_Transform, staticOnly, collectGeometry, defaultArea, sources, ref bounds, ref hasBounds);
    }

    static void CollectGuiNavMeshSourcesWalk(
        Transform t,
        bool staticOnly,
        NavMeshCollectGeometry collectGeometry,
        int defaultArea,
        List<NavMeshBuildSource> sources,
        ref Bounds bounds,
        ref bool hasBounds)
    {
        var go = t.m_GameObject;
        if (go == null || go.m_Destroyed || !go.m_IsActive) return;

        bool navStatic = ((uint)GameObjectUtility.GetStaticEditorFlags(go) & 8u) != 0u;
        if (!staticOnly || navStatic)
        {
            if (collectGeometry == NavMeshCollectGeometry.RenderMeshes)
            {
                var mf = go.GetComponent<MeshFilter>();
                var mr = go.GetComponent<MeshRenderer>();
                if (mf != null && !mf.m_Destroyed && mr != null && !mr.m_Destroyed && mr.enabled && mf.sharedMesh != null)
                {
                    sources.Add(new NavMeshBuildSource
                    {
                        shape = NavMeshBuildSourceShape.Mesh,
                        sourceObject = mf.sharedMesh,
                        transform = t.localToWorldMatrix,
                        area = defaultArea,
                        component = mr,
                    });
                    var b = mr.bounds;
                    if (!hasBounds) { bounds = b; hasBounds = true; }
                    else bounds.Encapsulate(b);
                }
            }
            else
            {
                foreach (var c in go.m_Components)
                {
                    if (c is not Collider col || col.m_Destroyed || !col.enabled || col.isTrigger) continue;
                    NavMeshBuildSource src = default;
                    bool ok = false;
                    if (col is BoxCollider box)
                    {
                        src = new NavMeshBuildSource
                        {
                            shape = NavMeshBuildSourceShape.Box,
                            size = box.size,
                            transform = t.localToWorldMatrix * Matrix4x4.TRS(box.center, Quaternion.identity, Vector3.one),
                            area = defaultArea,
                            component = box,
                        };
                        ok = true;
                    }
                    else if (col is SphereCollider sph)
                    {
                        src = new NavMeshBuildSource
                        {
                            shape = NavMeshBuildSourceShape.Sphere,
                            size = new Vector3(sph.radius * 2f, sph.radius * 2f, sph.radius * 2f),
                            transform = t.localToWorldMatrix * Matrix4x4.TRS(sph.center, Quaternion.identity, Vector3.one),
                            area = defaultArea,
                            component = sph,
                        };
                        ok = true;
                    }
                    else if (col is CapsuleCollider cap)
                    {
                        src = new NavMeshBuildSource
                        {
                            shape = NavMeshBuildSourceShape.Capsule,
                            size = new Vector3(cap.radius * 2f, cap.height, cap.radius * 2f),
                            transform = t.localToWorldMatrix * Matrix4x4.TRS(cap.center, Quaternion.identity, Vector3.one),
                            area = defaultArea,
                            component = cap,
                        };
                        ok = true;
                    }
                    else if (col is MeshCollider mc && mc.sharedMesh != null)
                    {
                        src = new NavMeshBuildSource
                        {
                            shape = NavMeshBuildSourceShape.Mesh,
                            sourceObject = mc.sharedMesh,
                            transform = t.localToWorldMatrix,
                            area = defaultArea,
                            component = mc,
                        };
                        ok = true;
                    }
                    if (ok)
                    {
                        sources.Add(src);
                        var b = col.bounds;
                        if (!hasBounds) { bounds = b; hasBounds = true; }
                        else bounds.Encapsulate(b);
                    }
                }
            }
        }

        for (int i = 0; i < t.m_Children.Count; i++)
            CollectGuiNavMeshSourcesWalk(t.m_Children[i], staticOnly, collectGeometry, defaultArea, sources, ref bounds, ref hasBounds);
    }

    static BinVal OpNavMeshBake(ReadOnlySpan<byte> req, ref int pos)
    {
        var args = ReadBinVal(req, ref pos);
        float radius = Math.Clamp(args.GetFloat("agentRadius") ?? s_NavAgentRadius, 0.05f, 10f);
        float height = Math.Clamp(args.GetFloat("agentHeight") ?? s_NavAgentHeight, 0.1f, 20f);
        float slope = Math.Clamp(args.GetFloat("agentSlope") ?? s_NavAgentSlope, 0f, 60f);
        float climb = Math.Clamp(args.GetFloat("agentClimb") ?? s_NavAgentClimb, 0f, Math.Max(0.05f, height * 0.95f));
        bool staticOnly = args.GetBool("staticOnly") ?? false;
        string geomStr = args.GetStr("collectGeometry", "RenderMeshes") ?? "RenderMeshes";
        var collectGeometry = string.Equals(geomStr, "PhysicsColliders", StringComparison.OrdinalIgnoreCase)
            ? NavMeshCollectGeometry.PhysicsColliders
            : NavMeshCollectGeometry.RenderMeshes;

        s_NavAgentRadius = radius;
        s_NavAgentHeight = height;
        s_NavAgentSlope = slope;
        s_NavAgentClimb = climb;

        var settings = NavMesh.GetSettingsCount() > 0 ? NavMesh.GetSettingsByIndex(0) : NavMesh.CreateSettings();
        settings.agentRadius = radius;
        settings.agentHeight = height;
        settings.agentSlope = slope;
        settings.agentClimb = climb;

        var activeScene = SceneRegistry.Active ?? SceneRegistry.EnsureActive();
        var sources = new List<NavMeshBuildSource>();
        Bounds collectedBounds = default;
        bool hasBounds = false;
        CollectGuiNavMeshSources(activeScene, staticOnly, collectGeometry, 0, sources, ref collectedBounds, ref hasBounds);

        Bounds buildBounds;
        if (hasBounds)
        {
            float padXZ = MathF.Max(settings.agentRadius * 2f, settings.EffectiveVoxelSize * 4f);
            float padY = MathF.Max(settings.agentHeight, 1f);
            buildBounds = new Bounds(
                collectedBounds.center,
                new Vector3(
                    MathF.Max(collectedBounds.size.x, 0.1f) + padXZ * 2f,
                    MathF.Max(collectedBounds.size.y, 0.1f) + padY * 2f,
                    MathF.Max(collectedBounds.size.z, 0.1f) + padXZ * 2f));
        }
        else
        {
            buildBounds = new Bounds(Vector3.zero, new Vector3(10f, 4f, 10f));
        }

        var prevData = SceneNavMesh.GetSceneData(activeScene) as NavMeshData;
        var built = NavMeshBuilder.BuildNavMeshData(settings, sources, buildBounds, Vector3.zero, Quaternion.identity)
            ?? new NavMeshData(settings.agentTypeID);
        built.name = "NavMesh";

        SceneNavMesh.SetBakedData(activeScene, built);
        NavWorld.RefreshNow();
        EditModeView.InvalidateNavMeshOverlay();

        if (!EditorSession.IsPlaying)
        {
            var capturedScene = activeScene;
            var capturedPrev = prevData;
            var capturedNew = built;
            int group = BeginGuiUndo(null, "Bake NavMesh");
            try
            {
                Undo.RegisterOperation("Bake NavMesh",
                    () =>
                    {
                        if (capturedPrev != null && !capturedPrev.m_Destroyed)
                            SceneNavMesh.SetBakedData(capturedScene, capturedPrev);
                        else
                            SceneNavMesh.SetBakedData(capturedScene, null);
                        NavWorld.RefreshNow();
                        EditModeView.InvalidateNavMeshOverlay();
                    },
                    () =>
                    {
                        if (!capturedNew.m_Destroyed)
                            SceneNavMesh.SetBakedData(capturedScene, capturedNew);
                        NavWorld.RefreshNow();
                        EditModeView.InvalidateNavMeshOverlay();
                    });
            }
            finally { EndGuiUndo(group); }
        }

        return BuildNavMeshStateBinVal(sources.Count);
    }

    static BinVal OpNavMeshClear()
    {
        var activeScene = SceneRegistry.Active;
        var prevData = SceneNavMesh.GetSceneData(activeScene) as NavMeshData;
        if (activeScene != null)
            SceneNavMesh.SetBakedData(activeScene, null);
        NavMesh.RemoveAllNavMeshData();
        NavWorld.RefreshNow();
        EditModeView.InvalidateNavMeshOverlay();

        if (!EditorSession.IsPlaying && activeScene != null && prevData != null)
        {
            var capturedScene = activeScene;
            var capturedPrev = prevData;
            int group = BeginGuiUndo(null, "Clear NavMesh");
            try
            {
                Undo.RegisterOperation("Clear NavMesh",
                    () =>
                    {
                        if (!capturedPrev.m_Destroyed)
                            SceneNavMesh.SetBakedData(capturedScene, capturedPrev);
                        NavWorld.RefreshNow();
                        EditModeView.InvalidateNavMeshOverlay();
                    },
                    () =>
                    {
                        SceneNavMesh.SetBakedData(capturedScene, null);
                        NavMesh.RemoveAllNavMeshData();
                        NavWorld.RefreshNow();
                        EditModeView.InvalidateNavMeshOverlay();
                    });
            }
            finally { EndGuiUndo(group); }
        }

        return BuildNavMeshStateBinVal();
    }

    static BinVal OpNavMeshSetArea(ReadOnlySpan<byte> req, ref int pos)
    {
        var args = ReadBinVal(req, ref pos);
        int idx = args.GetInt("index") ?? -1;
        if (idx < 0 || idx >= 32)
            throw new GuiOpError("invalid_argument", $"Navigation area index must be 0..31 (got {idx}).");
        float prevCost = NavMesh.GetAreaCost(idx);
        string prevName = s_NavAreaNames[idx];
        float newCost = args.GetFloat("cost") ?? prevCost;
        if (!float.IsFinite(newCost) || newCost < 1f) newCost = 1f;
        string newName = idx >= 3 ? (args.GetStr("name") ?? prevName) : prevName;

        NavMesh.SetAreaCost(idx, newCost);
        s_NavAreaNames[idx] = newName;

        if (!EditorSession.IsPlaying && (MathF.Abs(newCost - prevCost) > 1e-5f || newName != prevName))
        {
            int cIdx = idx;
            float pCost = prevCost, nCost = newCost;
            string pName = prevName, nName = newName;
            int group = BeginGuiUndo(null, "Edit Navigation Area");
            try
            {
                Undo.RegisterOperation("Edit Navigation Area",
                    () => { NavMesh.SetAreaCost(cIdx, pCost); s_NavAreaNames[cIdx] = pName; },
                    () => { NavMesh.SetAreaCost(cIdx, nCost); s_NavAreaNames[cIdx] = nName; });
            }
            finally { EndGuiUndo(group); }
        }

        return BuildNavMeshStateBinVal();
    }

    // ── 2. Lighting Settings / GI Bake / Clear & Light Explorer ──────────────────────────────

    static BinVal BuildLightingStateBinVal(double lastBakeMs = 0.0)
    {
        Lightmapping.TryGetLightingSettings(out var ls);
        var effective = ls ?? Lightmapping.lightingSettingsDefaults;
        var maps = LightmapSettings.lightmaps ?? Array.Empty<LightmapData>();
        var mapsArr = new List<BinVal>(maps.Length);
        for (int i = 0; i < maps.Length; i++)
        {
            var m = maps[i];
            int w = m?.lightmapColor != null ? m.lightmapColor.width : 0;
            int h = m?.lightmapColor != null ? m.lightmapColor.height : 0;
            mapsArr.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["index"] = BinVal.I64(i),
                ["width"] = BinVal.I64(w),
                ["height"] = BinVal.I64(h),
                ["hasColor"] = BinVal.Bool(m?.lightmapColor != null),
                ["hasDir"] = BinVal.Bool(m?.lightmapDir != null),
                ["hasShadowMask"] = BinVal.Bool(m?.shadowMask != null),
            }));
        }

        int probeCount = LightmapSettings.lightProbes != null ? LightmapSettings.lightProbes.count : 0;

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["hasSettingsAsset"] = BinVal.Bool(ls != null),
            ["bakedGI"] = BinVal.Bool(effective.bakedGI),
            ["realtimeGI"] = BinVal.Bool(effective.realtimeGI),
            ["lightmapsMode"] = BinVal.Str(effective.directionalityMode.ToString()),
            ["lightmapMaxSize"] = BinVal.I64(effective.lightmapMaxSize),
            ["lightmapResolution"] = BinVal.F64(SafeFinite(effective.lightmapResolution)),
            ["maxBounces"] = BinVal.I64(effective.maxBounces),
            ["ambientOcclusion"] = BinVal.Bool(effective.ao),
            ["isBaking"] = BinVal.Bool(Lightmapping.isRunning),
            ["lightmapCount"] = BinVal.I64(maps.Length),
            ["lightProbeCount"] = BinVal.I64(probeCount),
            ["lastBakeMs"] = BinVal.F64(SafeFinite((float)lastBakeMs)),
            ["lightmaps"] = BinVal.Arr(mapsArr),
        });
    }

    static BinVal OpLightingStateGet() => BuildLightingStateBinVal();

    static BinVal OpLightingSettingsSet(ReadOnlySpan<byte> req, ref int pos)
    {
        var args = ReadBinVal(req, ref pos);
        if (!Lightmapping.TryGetLightingSettings(out var ls) || ls == null)
        {
            ls = new LightingSettings { name = "LightingSettings" };
            Lightmapping.lightingSettings = ls;
        }
        bool prevBaked = ls.bakedGI, prevRealtime = ls.realtimeGI, prevAo = ls.ao;
        int prevMaxSize = ls.lightmapMaxSize, prevBounces = ls.maxBounces;
        float prevRes = ls.lightmapResolution;
        var prevDir = ls.directionalityMode;

        if (args.GetBool("bakedGI") is bool bgi) ls.bakedGI = bgi;
        if (args.GetBool("realtimeGI") is bool rgi) ls.realtimeGI = rgi;
        if (args.GetBool("ambientOcclusion") is bool ao) ls.ao = ao;
        if (args.GetInt("lightmapMaxSize") is int ms) ls.lightmapMaxSize = Math.Clamp(ms, 32, 4096);
        if (args.GetFloat("lightmapResolution") is float res) ls.lightmapResolution = Math.Max(0.1f, res);
        if (args.GetInt("maxBounces") is int mb) ls.maxBounces = Math.Clamp(mb, 1, 8);
        if (args.TryGet("lightmapsMode", out var lmVal) && !lmVal.IsNull && ParseBinEnum<LightmapsMode>(lmVal) is LightmapsMode dirMode)
            ls.directionalityMode = dirMode;

        bool nextBaked = ls.bakedGI, nextRealtime = ls.realtimeGI, nextAo = ls.ao;
        int nextMaxSize = ls.lightmapMaxSize, nextBounces = ls.maxBounces;
        float nextRes = ls.lightmapResolution;
        var nextDir = ls.directionalityMode;

        if (!EditorSession.IsPlaying)
        {
            var captured = ls;
            int group = BeginGuiUndo(null, "Edit Lighting Settings");
            try
            {
                Undo.RegisterOperation("Edit Lighting Settings",
                    () =>
                    {
                        captured.bakedGI = prevBaked; captured.realtimeGI = prevRealtime; captured.ao = prevAo;
                        captured.lightmapMaxSize = prevMaxSize; captured.lightmapResolution = prevRes;
                        captured.maxBounces = prevBounces; captured.directionalityMode = prevDir;
                    },
                    () =>
                    {
                        captured.bakedGI = nextBaked; captured.realtimeGI = nextRealtime; captured.ao = nextAo;
                        captured.lightmapMaxSize = nextMaxSize; captured.lightmapResolution = nextRes;
                        captured.maxBounces = nextBounces; captured.directionalityMode = nextDir;
                    });
            }
            finally { EndGuiUndo(group); }
        }
        return BuildLightingStateBinVal();
    }

    static BinVal OpLightingBake()
    {
        RequireEditModeOp("lighting_bake");
        var sw = Stopwatch.StartNew();
        bool ok = Lightmapping.Bake();
        sw.Stop();
        var result = BuildLightingStateBinVal(sw.Elapsed.TotalMilliseconds);
        if (result.ObjVal != null) result.ObjVal["ok"] = BinVal.Bool(ok);
        return result;
    }

    static BinVal OpLightingClear()
    {
        RequireEditModeOp("lighting_clear");
        Lightmapping.Clear();
        Lightmapping.ClearLightingDataAsset();
        return BuildLightingStateBinVal();
    }

    static BinVal OpLightExplorerGet()
    {
        var lights = new List<BinVal>();
        var reflProbes = new List<BinVal>();
        var lightProbes = new List<BinVal>();
        var emissives = new List<BinVal>();

        void Walk(Transform t)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed) return;
            string goId = MakeObjectHandle(go);
            string goPath = BuildHierarchyPath(t);
            bool isStatic = GameObjectUtility.GetStaticEditorFlags(go) != 0;

            foreach (var c in go.m_Components)
            {
                if (c == null || c.m_Destroyed) continue;
                if (c is Light l)
                {
                    lights.Add(BinVal.Obj(new Dictionary<string, BinVal>
                    {
                        ["goId"] = BinVal.Str(goId),
                        ["compId"] = BinVal.Str(MakeObjectHandle(l)),
                        ["goName"] = BinVal.Str(go.name ?? ""),
                        ["goPath"] = BinVal.Str(goPath),
                        ["active"] = BinVal.Bool(go.activeInHierarchy),
                        ["enabled"] = BinVal.Bool(l.enabled),
                        ["layer"] = BinVal.I64(go.layer),
                        ["isStatic"] = BinVal.Bool(isStatic),
                        ["lightType"] = BinVal.Str(l.type.ToString()),
                        ["lightMode"] = BinVal.Str(l.lightmapBakeType.ToString()),
                        ["color"] = ToBinVal(l.color),
                        ["intensity"] = BinVal.F64(SafeFinite(l.intensity)),
                        ["range"] = BinVal.F64(SafeFinite(l.range)),
                        ["shadows"] = BinVal.Str(l.shadows.ToString()),
                    }));
                }
                else if (c is ReflectionProbe rp)
                {
                    reflProbes.Add(BinVal.Obj(new Dictionary<string, BinVal>
                    {
                        ["goId"] = BinVal.Str(goId),
                        ["compId"] = BinVal.Str(MakeObjectHandle(rp)),
                        ["goName"] = BinVal.Str(go.name ?? ""),
                        ["goPath"] = BinVal.Str(goPath),
                        ["active"] = BinVal.Bool(go.activeInHierarchy),
                        ["enabled"] = BinVal.Bool(rp.enabled),
                        ["mode"] = BinVal.Str(rp.mode.ToString()),
                        ["resolution"] = BinVal.I64(rp.resolution),
                        ["intensity"] = BinVal.F64(SafeFinite(rp.intensity)),
                        ["boxProjection"] = BinVal.Bool(rp.boxProjection),
                    }));
                }
                else if (c is LightProbeGroup lpg)
                {
                    lightProbes.Add(BinVal.Obj(new Dictionary<string, BinVal>
                    {
                        ["goId"] = BinVal.Str(goId),
                        ["compId"] = BinVal.Str(MakeObjectHandle(lpg)),
                        ["goName"] = BinVal.Str(go.name ?? ""),
                        ["goPath"] = BinVal.Str(goPath),
                        ["active"] = BinVal.Bool(go.activeInHierarchy),
                        ["enabled"] = BinVal.Bool(lpg.enabled),
                        ["probeCount"] = BinVal.I64(lpg.probePositions?.Length ?? 0),
                    }));
                }
                else if (isStatic && c is MeshRenderer mr && mr.sharedMaterials != null)
                {
                    for (int mi = 0; mi < mr.sharedMaterials.Length; mi++)
                    {
                        var mat = mr.sharedMaterials[mi];
                        if (mat == null || mat.m_Destroyed) continue;
                        if (mat.IsKeywordEnabled("_EMISSION") || (mat.HasProperty("_EmissionColor") && mat.GetColor("_EmissionColor").maxColorComponent > 0.001f))
                        {
                            var col = mat.HasProperty("_EmissionColor") ? mat.GetColor("_EmissionColor") : Color.black;
                            emissives.Add(BinVal.Obj(new Dictionary<string, BinVal>
                            {
                                ["goId"] = BinVal.Str(goId),
                                ["compId"] = BinVal.Str(MakeObjectHandle(mr)),
                                ["goName"] = BinVal.Str(go.name ?? ""),
                                ["goPath"] = BinVal.Str(goPath),
                                ["materialName"] = BinVal.Str(mat.name ?? ""),
                                ["emissionColor"] = ToBinVal(col),
                            }));
                            break;
                        }
                    }
                }
            }
            for (int i = 0; i < t.m_Children.Count; i++)
                Walk(t.m_Children[i]);
        }

        foreach (var sc in SceneRegistry.Loaded)
        {
            if (sc == null || !sc.IsLoaded || SceneRegistry.IsDontDestroyOnLoad(sc)) continue;
            foreach (var root in sc.Roots)
                if (root != null && !root.m_Destroyed) Walk(root.m_Transform);
        }

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["lights"] = BinVal.Arr(lights),
            ["reflectionProbes"] = BinVal.Arr(reflProbes),
            ["lightProbes"] = BinVal.Arr(lightProbes),
            ["emissives"] = BinVal.Arr(emissives),
        });
    }

    // ── 3. Animation Live Pose Preview (SampleAnimation + clean restore) ──────────────────────

    readonly struct SavedPoseNode
    {
        internal readonly Transform Transform;
        internal readonly Vector3 LocalPos;
        internal readonly Quaternion LocalRot;
        internal readonly Vector3 LocalScale;
        internal SavedPoseNode(Transform t)
        {
            Transform = t;
            LocalPos = t.localPosition;
            LocalRot = t.localRotation;
            LocalScale = t.localScale;
        }
    }

    static int s_AnimPreviewRootId;
    static readonly List<SavedPoseNode> s_AnimPreviewSavedPose = new();

    static void CapturePreviewPoseRecursive(Transform t)
    {
        if (t == null || t.m_GameObject == null || t.m_GameObject.m_Destroyed) return;
        s_AnimPreviewSavedPose.Add(new SavedPoseNode(t));
        for (int i = 0; i < t.m_Children.Count; i++)
            CapturePreviewPoseRecursive(t.m_Children[i]);
    }

    static void RestoreAnimPreviewPose()
    {
        for (int i = 0; i < s_AnimPreviewSavedPose.Count; i++)
        {
            var n = s_AnimPreviewSavedPose[i];
            if (n.Transform != null && n.Transform.m_GameObject != null && !n.Transform.m_GameObject.m_Destroyed)
            {
                n.Transform.localPosition = n.LocalPos;
                n.Transform.localRotation = n.LocalRot;
                n.Transform.localScale = n.LocalScale;
            }
        }
        s_AnimPreviewSavedPose.Clear();
        s_AnimPreviewRootId = 0;
    }

    static BinVal OpAnimationPreviewSample(ReadOnlySpan<byte> req, ref int pos)
    {
        var args = ReadBinVal(req, ref pos);
        bool active = args.GetBool("active") ?? false;
        if (!active)
        {
            RestoreAnimPreviewPose();
            return BinVal.Obj(new Dictionary<string, BinVal> { ["active"] = BinVal.Bool(false) });
        }

        string goHandle = args.GetStr("goId") ?? "";
        string clipPath = args.GetStr("clipPath") ?? "";
        float time = Math.Max(0f, args.GetFloat("time") ?? 0f);

        GameObject? target = !string.IsNullOrEmpty(goHandle)
            ? RequireObjectHandle(goHandle, "goId") as GameObject
            : Selection.activeGameObject;
        if (target == null || target.m_Destroyed)
            throw new GuiOpError("not_found", "No target GameObject selected for animation preview.");

        string validPath = ValidateGuiReadPath(clipPath, "clipPath");
        var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(validPath)
            ?? throw new GuiOpError("not_found", $"AnimationClip not found at '{validPath}'.");

        int targetId = target.GetInstanceID();
        if (s_AnimPreviewRootId != targetId)
        {
            RestoreAnimPreviewPose();
            s_AnimPreviewRootId = targetId;
            CapturePreviewPoseRecursive(target.transform);
        }

        clip.SampleAnimation(target, time);
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["active"] = BinVal.Bool(true),
            ["goId"] = BinVal.Str(MakeObjectHandle(target)),
            ["time"] = BinVal.F64(SafeFinite(time)),
        });
    }

    // ── 4. Audio Mixer Live State & Control ───────────────────────────────────────────────────

    static readonly List<AudioMixer> s_DiscoveredMixers = new();

    static List<AudioMixer> DiscoverProjectMixers()
    {
        s_DiscoveredMixers.Clear();
        var seen = new HashSet<int>();
        // 1. Mixers referenced by scene AudioSources
        foreach (var sc in SceneRegistry.Loaded)
        {
            if (sc == null || !sc.IsLoaded) continue;
            foreach (var root in sc.Roots)
                if (root != null && !root.m_Destroyed)
                    CollectSceneMixers(root.m_Transform, seen);
        }
        // 2. .mixer assets in project
        foreach (var guid in AssetDatabase.FindAssets("t:AudioMixer"))
        {
            var path = AssetDatabase.GUIDToAssetPath(guid);
            if (string.IsNullOrEmpty(path)) continue;
            var mixer = AssetDatabase.LoadAssetAtPath<AudioMixer>(path);
            if (mixer != null && !mixer.m_Destroyed && seen.Add(mixer.GetInstanceID()))
                s_DiscoveredMixers.Add(mixer);
        }
        return s_DiscoveredMixers;
    }

    static void CollectSceneMixers(Transform t, HashSet<int> seen)
    {
        var go = t.m_GameObject;
        if (go == null || go.m_Destroyed) return;
        foreach (var c in go.m_Components)
        {
            if (c is AudioSource src && !src.m_Destroyed && src.outputAudioMixerGroup?.m_Mixer is AudioMixer m && !m.m_Destroyed)
                if (seen.Add(m.GetInstanceID())) s_DiscoveredMixers.Add(m);
        }
        for (int i = 0; i < t.m_Children.Count; i++)
            CollectSceneMixers(t.m_Children[i], seen);
    }

    static BinVal OpAudioMixerStateGet()
    {
        var mixers = DiscoverProjectMixers();
        var mixersArr = new List<BinVal>(mixers.Count);
        foreach (var mixer in mixers)
        {
            var groupsArr = new List<BinVal>(mixer.m_Groups.Count);
            foreach (var g in mixer.m_Groups)
            {
                if (g == null || g.m_Destroyed) continue;
                float volDb = 0f;
                if (!string.IsNullOrEmpty(g.m_VolumeGuid))
                {
                    if (mixer.m_Overrides.TryGetValue(g.m_VolumeGuid, out var ov)) volDb = ov;
                    else if (mixer.m_Values.TryGetValue(g.m_VolumeGuid, out var val)) volDb = val;
                    else if (mixer.m_Defaults.TryGetValue(g.m_VolumeGuid, out var def)) volDb = def;
                }
                float pitch = 1f;
                if (!string.IsNullOrEmpty(g.m_PitchGuid))
                {
                    if (mixer.m_Overrides.TryGetValue(g.m_PitchGuid, out var ov)) pitch = ov;
                    else if (mixer.m_Values.TryGetValue(g.m_PitchGuid, out var val)) pitch = val;
                    else if (mixer.m_Defaults.TryGetValue(g.m_PitchGuid, out var def)) pitch = def;
                }
                groupsArr.Add(BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["name"] = BinVal.Str(g.name ?? "Group"),
                    ["path"] = BinVal.Str(g.Path ?? g.name ?? ""),
                    ["groupId"] = BinVal.Str(g.m_GroupId ?? ""),
                    ["handle"] = BinVal.I64(unchecked((long)g.m_Handle)),
                    ["volumeDb"] = BinVal.F64(SafeFinite(volDb)),
                    ["pitch"] = BinVal.F64(SafeFinite(pitch)),
                    ["muted"] = BinVal.Bool(g.m_Mute),
                    ["solo"] = BinVal.Bool(g.m_Solo),
                    ["bypassEffects"] = BinVal.Bool(g.m_BypassEffects),
                }));
            }
            var snapsArr = new List<BinVal>(mixer.m_Snapshots.Count);
            foreach (var snap in mixer.m_Snapshots)
            {
                if (snap == null || snap.m_Destroyed) continue;
                snapsArr.Add(BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["name"] = BinVal.Str(snap.name ?? ""),
                    ["active"] = BinVal.Bool(ReferenceEquals(snap, mixer.m_StartSnapshot)),
                }));
            }
            string assetPath = AssetDatabase.GetAssetPath(mixer);
            mixersArr.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["name"] = BinVal.Str(mixer.name ?? "AudioMixer"),
                ["path"] = BinVal.Str(assetPath ?? ""),
                ["groups"] = BinVal.Arr(groupsArr),
                ["snapshots"] = BinVal.Arr(snapsArr),
            }));
        }

        var sourcesArr = new List<BinVal>();
        void CollectSources(Transform t)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed) return;
            foreach (var c in go.m_Components)
            {
                if (c is AudioSource src && !src.m_Destroyed)
                {
                    sourcesArr.Add(BinVal.Obj(new Dictionary<string, BinVal>
                    {
                        ["goId"] = BinVal.Str(MakeObjectHandle(go)),
                        ["compId"] = BinVal.Str(MakeObjectHandle(src)),
                        ["goName"] = BinVal.Str(go.name ?? ""),
                        ["goPath"] = BinVal.Str(BuildHierarchyPath(t)),
                        ["clipName"] = BinVal.Str(src.clip != null ? src.clip.name : "None"),
                        ["enabled"] = BinVal.Bool(src.enabled),
                        ["volume"] = BinVal.F64(SafeFinite(src.volume)),
                        ["pitch"] = BinVal.F64(SafeFinite(src.pitch)),
                        ["mute"] = BinVal.Bool(src.mute),
                        ["loop"] = BinVal.Bool(src.loop),
                        ["isPlaying"] = BinVal.Bool(src.isPlaying),
                        ["mixerGroup"] = BinVal.Str(src.outputAudioMixerGroup?.name ?? "Master"),
                    }));
                }
            }
            for (int i = 0; i < t.m_Children.Count; i++)
                CollectSources(t.m_Children[i]);
        }
        foreach (var sc in SceneRegistry.Loaded)
        {
            if (sc == null || !sc.IsLoaded || SceneRegistry.IsDontDestroyOnLoad(sc)) continue;
            foreach (var root in sc.Roots)
                if (root != null && !root.m_Destroyed) CollectSources(root.m_Transform);
        }

        float listenerVol = Math.Clamp(AudioListener.volume, 0f, 2f);
        float listenerDb = listenerVol > 1e-4f ? 20f * MathF.Log10(listenerVol) : -80f;

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["masterVolumeDb"] = BinVal.F64(SafeFinite(listenerDb)),
            ["masterPaused"] = BinVal.Bool(AudioListener.pause),
            ["mixers"] = BinVal.Arr(mixersArr),
            ["sources"] = BinVal.Arr(sourcesArr),
        });
    }

    static BinVal OpAudioMixerSet(ReadOnlySpan<byte> req, ref int pos)
    {
        var args = ReadBinVal(req, ref pos);
        string op = (args.GetStr("op") ?? "").ToLowerInvariant();
        if (op == "master")
        {
            if (args.GetFloat("volumeDb") is float db)
            {
                float clamped = Math.Clamp(db, -80f, 6f);
                AudioListener.volume = clamped <= -79.5f ? 0f : MathF.Pow(10f, clamped / 20f);
            }
            if (args.GetBool("paused") is bool paused)
                AudioListener.pause = paused;
            AudioSystem.Update();
            return OpAudioMixerStateGet();
        }

        string mixerPath = args.GetStr("mixerPath") ?? "";
        string mixerName = args.GetStr("mixerName") ?? "";
        var mixers = DiscoverProjectMixers();
        AudioMixer? target = mixers.FirstOrDefault(m =>
            (!string.IsNullOrEmpty(mixerPath) && string.Equals(AssetDatabase.GetAssetPath(m), mixerPath, StringComparison.OrdinalIgnoreCase))
            || (!string.IsNullOrEmpty(mixerName) && string.Equals(m.name, mixerName, StringComparison.Ordinal)));
        if (target == null)
            throw new GuiOpError("not_found", $"AudioMixer '{mixerName}' not found.");

        if (op == "snapshot")
        {
            string snapName = args.GetStr("snapshot") ?? "";
            float time = Math.Max(0f, args.GetFloat("time") ?? 0f);
            var snap = target.FindSnapshot(snapName)
                ?? throw new GuiOpError("not_found", $"Snapshot '{snapName}' not found on mixer '{target.name}'.");
            snap.TransitionTo(time);
            AudioSystem.Update();
            return OpAudioMixerStateGet();
        }

        string groupPath = args.GetStr("groupPath") ?? "";
        string groupName = args.GetStr("groupName") ?? "";
        var group = target.m_Groups.FirstOrDefault(g =>
            g != null && ((!string.IsNullOrEmpty(groupPath) && string.Equals(g.Path, groupPath, StringComparison.Ordinal))
            || (!string.IsNullOrEmpty(groupName) && string.Equals(g.name, groupName, StringComparison.Ordinal))))
            ?? throw new GuiOpError("not_found", $"AudioMixerGroup '{groupName}' not found.");

        if (args.GetFloat("volumeDb") is float gDb && !string.IsNullOrEmpty(group.m_VolumeGuid))
            target.m_Overrides[group.m_VolumeGuid] = Math.Clamp(gDb, -80f, 20f);
        if (args.GetFloat("pitch") is float gPitch && !string.IsNullOrEmpty(group.m_PitchGuid))
            target.m_Overrides[group.m_PitchGuid] = Math.Clamp(gPitch, 0.01f, 10f);
        if (args.GetBool("muted") is bool m) group.m_Mute = m;
        if (args.GetBool("solo") is bool s) group.m_Solo = s;
        if (args.GetBool("bypassEffects") is bool b) group.m_BypassEffects = b;

        AudioSystem.Update();
        return OpAudioMixerStateGet();
    }

    // ── 5. Physics Debugger Live 3D & 2D Stats ────────────────────────────────────────────────

    static BinVal OpPhysicsDebugStatsGet()
    {
        int rb3d = 0, awake3d = 0, sleep3d = 0, kin3d = 0;
        int staticCol3d = 0, dynCol3d = 0, trig3d = 0;
        int rb2d = 0, awake2d = 0, sleep2d = 0, kin2d = 0;
        int staticCol2d = 0, dynCol2d = 0, trig2d = 0;

        void Walk(Transform t)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed || !go.m_IsActive) return;

            Rigidbody? body3 = null;
            Rigidbody2D? body2 = null;
            foreach (var c in go.m_Components)
            {
                if (c == null || c.m_Destroyed) continue;
                if (c is Rigidbody r3)
                {
                    body3 = r3;
                    rb3d++;
                    if (r3.isKinematic) kin3d++;
                    else if (r3.IsSleeping()) sleep3d++;
                    else awake3d++;
                }
                else if (c is Rigidbody2D r2)
                {
                    body2 = r2;
                    rb2d++;
                    if (r2.bodyType == RigidbodyType2D.Kinematic) kin2d++;
                    else if (r2.bodyType == RigidbodyType2D.Dynamic)
                    {
                        if (r2.IsSleeping()) sleep2d++;
                        else awake2d++;
                    }
                }
            }
            foreach (var c in go.m_Components)
            {
                if (c == null || c.m_Destroyed) continue;
                if (c is Collider col && col.enabled)
                {
                    if (col.isTrigger) trig3d++;
                    else if (body3 != null || col.attachedRigidbody != null) dynCol3d++;
                    else staticCol3d++;
                }
                else if (c is Collider2D col2 && col2.enabled)
                {
                    if (col2.isTrigger) trig2d++;
                    else if ((body2 ?? col2.attachedRigidbody) is { bodyType: not RigidbodyType2D.Static }) dynCol2d++;
                    else staticCol2d++;
                }
            }
            for (int i = 0; i < t.m_Children.Count; i++)
                Walk(t.m_Children[i]);
        }

        foreach (var sc in SceneRegistry.Loaded)
        {
            if (sc == null || !sc.IsLoaded || SceneRegistry.IsDontDestroyOnLoad(sc)) continue;
            foreach (var root in sc.Roots)
                if (root != null && !root.m_Destroyed) Walk(root.m_Transform);
        }

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["rigidbodies3d"] = BinVal.I64(rb3d),
            ["awake3d"] = BinVal.I64(awake3d),
            ["sleeping3d"] = BinVal.I64(sleep3d),
            ["kinematic3d"] = BinVal.I64(kin3d),
            ["staticColliders3d"] = BinVal.I64(staticCol3d),
            ["dynamicColliders3d"] = BinVal.I64(dynCol3d),
            ["triggers3d"] = BinVal.I64(trig3d),
            ["contacts3d"] = BinVal.I64(0),
            ["rigidbodies2d"] = BinVal.I64(rb2d),
            ["awake2d"] = BinVal.I64(awake2d),
            ["sleeping2d"] = BinVal.I64(sleep2d),
            ["kinematic2d"] = BinVal.I64(kin2d),
            ["staticColliders2d"] = BinVal.I64(staticCol2d),
            ["dynamicColliders2d"] = BinVal.I64(dynCol2d),
            ["triggers2d"] = BinVal.I64(trig2d),
            ["physicsDebugFlags"] = BinVal.I64(EditModeView.PhysicsDebugFlags),
        });
    }

    // ── 6. Occlusion Culling State / Bake / Clear ─────────────────────────────────────────────

    static float s_OccSmallestOccluder = 5.0f;
    static float s_OccSmallestHole = 0.25f;
    static float s_OccBackfaceThreshold = 100.0f;
    static int s_OccBakedDataKb;

    static BinVal BuildOcclusionStateBinVal()
    {
        int occluders = 0, occludees = 0, areas = 0, portals = 0;
        var volumesArr = new List<BinVal>();

        void Walk(Transform t)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed) return;
            uint flags = (uint)GameObjectUtility.GetStaticEditorFlags(go);
            bool hasRend = false;
            foreach (var c in go.m_Components)
            {
                if (c == null || c.m_Destroyed) continue;
                if (c is MeshRenderer) hasRend = true;
                else if (c is OcclusionArea oa)
                {
                    areas++;
                    volumesArr.Add(BinVal.Obj(new Dictionary<string, BinVal>
                    {
                        ["goId"] = BinVal.Str(MakeObjectHandle(go)),
                        ["name"] = BinVal.Str(go.name ?? ""),
                        ["kind"] = BinVal.Str("OcclusionArea"),
                        ["size"] = ToBinVal(oa.size),
                    }));
                }
                else if (c is OcclusionPortal op)
                {
                    portals++;
                    volumesArr.Add(BinVal.Obj(new Dictionary<string, BinVal>
                    {
                        ["goId"] = BinVal.Str(MakeObjectHandle(go)),
                        ["name"] = BinVal.Str(go.name ?? ""),
                        ["kind"] = BinVal.Str("OcclusionPortal"),
                        ["open"] = BinVal.Bool(op.open),
                    }));
                }
            }
            if (hasRend)
            {
                if ((flags & (uint)StaticEditorFlags.OccluderStatic) != 0u) occluders++;
                if ((flags & (uint)StaticEditorFlags.OccludeeStatic) != 0u) occludees++;
            }
            for (int i = 0; i < t.m_Children.Count; i++)
                Walk(t.m_Children[i]);
        }

        foreach (var sc in SceneRegistry.Loaded)
        {
            if (sc == null || !sc.IsLoaded || SceneRegistry.IsDontDestroyOnLoad(sc)) continue;
            foreach (var root in sc.Roots)
                if (root != null && !root.m_Destroyed) Walk(root.m_Transform);
        }

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["smallestOccluder"] = BinVal.F64(SafeFinite(s_OccSmallestOccluder)),
            ["smallestHole"] = BinVal.F64(SafeFinite(s_OccSmallestHole)),
            ["backfaceThreshold"] = BinVal.F64(SafeFinite(s_OccBackfaceThreshold)),
            ["occluderStaticCount"] = BinVal.I64(occluders),
            ["occludeeStaticCount"] = BinVal.I64(occludees),
            ["occlusionAreaCount"] = BinVal.I64(areas),
            ["occlusionPortalCount"] = BinVal.I64(portals),
            ["bakedCellCount"] = BinVal.I64(EditModeView.BakedOcclusionCells.Count),
            ["hasBakedData"] = BinVal.Bool(EditModeView.BakedOcclusionCells.Count > 0),
            ["dataSizeKb"] = BinVal.I64(s_OccBakedDataKb),
            ["showVisualization"] = BinVal.Bool(EditModeView.ShowOcclusionVisualization),
            ["volumes"] = BinVal.Arr(volumesArr),
        });
    }

    static BinVal OpOcclusionStateGet() => BuildOcclusionStateBinVal();

    static BinVal OpOcclusionBake(ReadOnlySpan<byte> req, ref int pos)
    {
        var args = ReadBinVal(req, ref pos);
        s_OccSmallestOccluder = Math.Clamp(args.GetFloat("smallestOccluder") ?? s_OccSmallestOccluder, 0.1f, 500f);
        s_OccSmallestHole = Math.Clamp(args.GetFloat("smallestHole") ?? s_OccSmallestHole, 0.05f, 100f);
        s_OccBackfaceThreshold = Math.Clamp(args.GetFloat("backfaceThreshold") ?? s_OccBackfaceThreshold, 5f, 100f);

        var prevCells = new List<Bounds>(EditModeView.BakedOcclusionCells);
        int prevKb = s_OccBakedDataKb;

        Bounds worldBounds = default;
        bool hasAny = false;
        void Walk(Transform t)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed || !go.m_IsActive) return;
            uint flags = (uint)GameObjectUtility.GetStaticEditorFlags(go);
            bool occ = (flags & ((uint)StaticEditorFlags.OccluderStatic | (uint)StaticEditorFlags.OccludeeStatic)) != 0u;
            foreach (var c in go.m_Components)
            {
                if (c == null || c.m_Destroyed) continue;
                if (c is OcclusionArea oa)
                {
                    var b = new Bounds(t.TransformPoint(oa.center), Vector3.Scale(oa.size, t.lossyScale));
                    if (!hasAny) { worldBounds = b; hasAny = true; } else worldBounds.Encapsulate(b);
                }
                else if (occ && c is Renderer r && r.enabled)
                {
                    var b = r.bounds;
                    if (!hasAny) { worldBounds = b; hasAny = true; } else worldBounds.Encapsulate(b);
                }
            }
            for (int i = 0; i < t.m_Children.Count; i++)
                Walk(t.m_Children[i]);
        }
        foreach (var sc in SceneRegistry.Loaded)
        {
            if (sc == null || !sc.IsLoaded || SceneRegistry.IsDontDestroyOnLoad(sc)) continue;
            foreach (var root in sc.Roots)
                if (root != null && !root.m_Destroyed) Walk(root.m_Transform);
        }

        var nextCells = new List<Bounds>();
        if (hasAny)
        {
            float cellSize = Math.Max(s_OccSmallestOccluder, 1.0f);
            int nx = Math.Clamp((int)MathF.Ceiling(worldBounds.size.x / cellSize), 1, 12);
            int ny = Math.Clamp((int)MathF.Ceiling(worldBounds.size.y / cellSize), 1, 6);
            int nz = Math.Clamp((int)MathF.Ceiling(worldBounds.size.z / cellSize), 1, 12);
            Vector3 step = new(
                Math.Max(worldBounds.size.x, cellSize) / nx,
                Math.Max(worldBounds.size.y, cellSize) / ny,
                Math.Max(worldBounds.size.z, cellSize) / nz);
            Vector3 min = worldBounds.min;
            for (int x = 0; x < nx; x++)
                for (int y = 0; y < ny; y++)
                    for (int z = 0; z < nz; z++)
                    {
                        Vector3 center = min + new Vector3((x + 0.5f) * step.x, (y + 0.5f) * step.y, (z + 0.5f) * step.z);
                        nextCells.Add(new Bounds(center, step));
                    }
        }
        int nextKb = Math.Max(nextCells.Count > 0 ? 4 : 0, nextCells.Count * 2);

        EditModeView.BakedOcclusionCells.Clear();
        EditModeView.BakedOcclusionCells.AddRange(nextCells);
        s_OccBakedDataKb = nextKb;

        if (!EditorSession.IsPlaying)
        {
            int group = BeginGuiUndo(null, "Bake Occlusion Culling");
            try
            {
                Undo.RegisterOperation("Bake Occlusion Culling",
                    () => { EditModeView.BakedOcclusionCells.Clear(); EditModeView.BakedOcclusionCells.AddRange(prevCells); s_OccBakedDataKb = prevKb; },
                    () => { EditModeView.BakedOcclusionCells.Clear(); EditModeView.BakedOcclusionCells.AddRange(nextCells); s_OccBakedDataKb = nextKb; });
            }
            finally { EndGuiUndo(group); }
        }

        return BuildOcclusionStateBinVal();
    }

    static BinVal OpOcclusionClear()
    {
        var prevCells = new List<Bounds>(EditModeView.BakedOcclusionCells);
        int prevKb = s_OccBakedDataKb;
        EditModeView.BakedOcclusionCells.Clear();
        s_OccBakedDataKb = 0;

        if (!EditorSession.IsPlaying && prevCells.Count > 0)
        {
            int group = BeginGuiUndo(null, "Clear Occlusion Culling");
            try
            {
                Undo.RegisterOperation("Clear Occlusion Culling",
                    () => { EditModeView.BakedOcclusionCells.Clear(); EditModeView.BakedOcclusionCells.AddRange(prevCells); s_OccBakedDataKb = prevKb; },
                    () => { EditModeView.BakedOcclusionCells.Clear(); s_OccBakedDataKb = 0; });
            }
            finally { EndGuiUndo(group); }
        }

        return BuildOcclusionStateBinVal();
    }
}
