using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Unbound.Runtime;
using UnityEditor;
using UnityEditor.Animations;
using UnityEditor.Build;
using UnityEditor.SceneManagement;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Rendering;
using AnimatorController = UnityEditor.Animations.AnimatorController;
using AnimatorControllerParameter = UnityEngine.AnimatorControllerParameter;
using AnimatorControllerParameterType = UnityEngine.AnimatorControllerParameterType;
using Object = UnityEngine.Object;
using TagManager = Unbound.Runtime.TagManager;

namespace Unbound.Host;

public static unsafe partial class EditorGuiNativeBridge
{
    static readonly string[] s_GuiBuiltinTags =
    {
        "Untagged", "Respawn", "Finish", "EditorOnly", "MainCamera", "Player", "GameController",
    };

    static bool IsGuiBuiltinTag(string tag)
    {
        for (int i = 0; i < s_GuiBuiltinTags.Length; i++)
            if (string.Equals(s_GuiBuiltinTags[i], tag, StringComparison.Ordinal)) return true;
        return false;
    }

    static string FormatSettingsFloat(float v) => v == 0f ? "0" : v.ToString("G9", CultureInfo.InvariantCulture);

    static NamedBuildTarget ResolveGuiNamedBuildTarget(string? name) => (name ?? "Standalone").ToLowerInvariant() switch
    {
        "standalone" or "" => NamedBuildTarget.Standalone,
        "android" => NamedBuildTarget.Android,
        "ios" => NamedBuildTarget.iOS,
        "webgl" => NamedBuildTarget.WebGL,
        "server" => NamedBuildTarget.Server,
        _ => throw new GuiOpError("invalid_argument", $"Unknown buildTarget '{name}'."),
    };

    static T? ParseBinEnum<T>(BinVal? v) where T : struct, Enum
    {
        if (v == null || v.IsNull) return null;
        if (v.AsInt() is int iv) return (T)Enum.ToObject(typeof(T), iv);
        if (v.Tag == ValString && Enum.TryParse<T>(v.StrVal, ignoreCase: true, out var parsed)) return parsed;
        throw new GuiOpError("invalid_argument", $"Invalid enum value for {typeof(T).Name}.");
    }

    // ── Tags & Layers ─────────────────────────────────────────────────────────────────────────

    static void ReadGuiTagManagerState(
        YText? body,
        out List<string> customTags,
        out string[] layers,
        out List<(string Name, uint UniqueId, bool Locked)> sortingLayers,
        out string[] renderingLayers)
    {
        if (body != null)
        {
            var node = body.ToNode();
            customTags = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in node.Get("tags")?.Seq() ?? Array.Empty<YNode>())
            {
                string s = t.AsString();
                if (!string.IsNullOrEmpty(s) && !IsGuiBuiltinTag(s) && seen.Add(s))
                    customTags.Add(s);
            }
            var layerSeq = node.Get("layers")?.Seq();
            if (layerSeq != null)
            {
                var authored = new List<string>(32);
                foreach (var entry in layerSeq) authored.Add(entry.AsString() ?? "");
                layers = TagManager.NormalizeLayerNames(authored);
            }
            else layers = TagManager.DefaultLayers();

            sortingLayers = new List<(string, uint, bool)>();
            bool hasDefault = false;
            foreach (var sl in node.Get("m_SortingLayers")?.Seq() ?? Array.Empty<YNode>())
            {
                uint uid = unchecked((uint)sl.Long("uniqueID"));
                string nm = uid == 0 ? "Default" : (sl.Str("name") ?? "");
                bool locked = sl.Long("locked") != 0;
                if (uid == 0) hasDefault = true;
                sortingLayers.Add((nm, uid, locked));
            }
            if (!hasDefault) sortingLayers.Insert(0, ("Default", 0u, false));

            var rlList = new List<string>();
            foreach (var rl in node.Get("m_RenderingLayers")?.Seq() ?? Array.Empty<YNode>())
                rlList.Add(rl.AsString() ?? "");
            renderingLayers = rlList.Count > 0 ? rlList.ToArray() : new[] { "Default" };
        }
        else
        {
            customTags = new List<string>();
            foreach (var t in InternalEditorUtility.tags)
                if (!IsGuiBuiltinTag(t)) customTags.Add(t);
            layers = (string[])TagManager.Layers.Clone();
            sortingLayers = new List<(string, uint, bool)>();
            foreach (var sl in SortingLayer.s_Layers)
                sortingLayers.Add((sl.Name, unchecked((uint)sl.Id), sl.Locked));
            if (sortingLayers.Count == 0) sortingLayers.Add(("Default", 0u, false));
            renderingLayers = RenderingLayerMask.s_Names != null && RenderingLayerMask.s_Names.Length > 0
                ? (string[])RenderingLayerMask.s_Names.Clone()
                : new[] { "Default" };
        }
    }

    static BinVal BuildTagsLayersBinVal(
        List<string> customTags,
        string[] layers,
        List<(string Name, uint UniqueId, bool Locked)> sortingLayers,
        string[] renderingLayers)
    {
        var builtinArr = new List<BinVal>(s_GuiBuiltinTags.Length);
        var allArr = new List<BinVal>(s_GuiBuiltinTags.Length + customTags.Count);
        foreach (var t in s_GuiBuiltinTags) { builtinArr.Add(BinVal.Str(t)); allArr.Add(BinVal.Str(t)); }
        var customArr = new List<BinVal>(customTags.Count);
        foreach (var t in customTags) { customArr.Add(BinVal.Str(t)); allArr.Add(BinVal.Str(t)); }

        var layersArr = new List<BinVal>(32);
        for (int i = 0; i < 32; i++)
        {
            string nm = i < layers.Length ? (layers[i] ?? "") : "";
            if (string.IsNullOrEmpty(nm)) continue;
            layersArr.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["index"] = BinVal.I64(i),
                ["name"] = BinVal.Str(nm),
                ["builtin"] = BinVal.Bool(i < 8),
            }));
        }

        int defIdx = 0;
        for (int i = 0; i < sortingLayers.Count; i++)
            if (sortingLayers[i].UniqueId == 0) { defIdx = i; break; }
        var slArr = new List<BinVal>(sortingLayers.Count);
        for (int i = 0; i < sortingLayers.Count; i++)
        {
            var sl = sortingLayers[i];
            slArr.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["index"] = BinVal.I64(i),
                ["name"] = BinVal.Str(sl.Name),
                ["id"] = BinVal.I64(unchecked((int)sl.UniqueId)),
                ["uniqueId"] = BinVal.I64(sl.UniqueId),
                ["value"] = BinVal.I64(i - defIdx),
                ["locked"] = BinVal.Bool(sl.Locked),
                ["builtin"] = BinVal.Bool(sl.UniqueId == 0),
            }));
        }

        var rlArr = new List<BinVal>(renderingLayers.Length);
        foreach (var rl in renderingLayers) rlArr.Add(BinVal.Str(rl));

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["tags"] = BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["builtin"] = BinVal.Arr(builtinArr),
                ["custom"] = BinVal.Arr(customArr),
                ["all"] = BinVal.Arr(allArr),
            }),
            ["layers"] = BinVal.Arr(layersArr),
            ["sortingLayers"] = BinVal.Arr(slArr),
            ["renderingLayers"] = BinVal.Arr(rlArr),
        });
    }

    static BinVal OpTagsLayersGet()
    {
        ReadGuiTagManagerState(SettingsAssets.ReadBody("TagManager"), out var ct, out var l, out var sl, out var rl);
        return BuildTagsLayersBinVal(ct, l, sl, rl);
    }

    static void EnsureGuiTagManagerExists()
    {
        if (ProjectInfo.ReadOnly || string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return;
        var dir = Path.Combine(ProjectInfo.ProjectPath, "ProjectSettings");
        var path = Path.Combine(dir, "TagManager.asset");
        if (File.Exists(path)) return;
        Directory.CreateDirectory(dir);
        var sb = new StringBuilder();
        sb.Append("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!78 &1\nTagManager:\n  serializedVersion: 3\n  tags: []\n  layers:\n");
        string[] defaults = { "Default", "TransparentFX", "Ignore Raycast", "", "Water", "UI" };
        for (int i = 0; i < 32; i++)
            sb.Append("  - ").Append(i < defaults.Length ? defaults[i] : "").Append('\n');
        sb.Append("  m_SortingLayers:\n  - name: Default\n    uniqueID: 0\n    locked: 0\n  m_RenderingLayers:\n  - Default\n");
        File.WriteAllText(path, sb.ToString());
    }

    static BinVal OpTagsLayersSet(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("tags_layers_set");
        RequireWritableProjectOp("tags_layers_set");
        var args = ReadBinVal(req, ref pos);
        ReadGuiTagManagerState(SettingsAssets.ReadBody("TagManager"), out var customTags, out var layers, out var sortingLayers, out var renderingLayers);

        if (args.GetObj("tags") is { } tagsObj)
        {
            if (tagsObj.GetArr("add") is { } addArr)
            {
                foreach (var item in addArr)
                {
                    string t = item.StrVal ?? "";
                    if (!string.IsNullOrEmpty(t) && !IsGuiBuiltinTag(t) && !customTags.Contains(t))
                        customTags.Add(t);
                }
            }
            if (tagsObj.GetArr("remove") is { } remArr)
            {
                foreach (var item in remArr)
                {
                    string t = item.StrVal ?? "";
                    if (!IsGuiBuiltinTag(t)) customTags.Remove(t);
                }
            }
        }

        if (args.GetObj("layers") is { } layersObj)
        {
            if (layersObj.GetArr("set") is { } setArr)
            {
                foreach (var item in setArr)
                {
                    int idx = item.GetInt("index") ?? -1;
                    if (idx < 8 || idx >= 32) throw new GuiOpError("invalid_argument", $"User layer index must be 8..31 (got {idx}).");
                    layers[idx] = item.GetStr("name", "") ?? "";
                }
            }
            if (layersObj.GetArr("remove") is { } remArr)
            {
                foreach (var item in remArr)
                {
                    if (item.AsInt() is int idx && idx >= 8 && idx < 32) layers[idx] = "";
                    else if (item.Tag == ValString)
                    {
                        for (int i = 8; i < 32; i++)
                            if (string.Equals(layers[i], item.StrVal, StringComparison.Ordinal)) layers[i] = "";
                    }
                }
            }
        }

        if (args.GetObj("sortingLayers") is { } slObj)
        {
            if (slObj.GetArr("add") is { } addArr)
            {
                foreach (var item in addArr)
                {
                    string nm = item.Tag == ValString ? (item.StrVal ?? "") : (item.GetStr("name") ?? "");
                    if (string.IsNullOrEmpty(nm) || sortingLayers.Any(s => string.Equals(s.Name, nm, StringComparison.Ordinal))) continue;
                    uint uid = unchecked((uint)nm.GetHashCode(StringComparison.Ordinal));
                    if (uid == 0) uid = 1;
                    while (sortingLayers.Any(s => s.UniqueId == uid)) uid++;
                    sortingLayers.Add((nm, uid, false));
                }
            }
            if (slObj.GetArr("remove") is { } remArr)
            {
                foreach (var item in remArr)
                {
                    string nm = item.Tag == ValString ? (item.StrVal ?? "") : (item.GetStr("name") ?? "");
                    sortingLayers.RemoveAll(s => s.UniqueId != 0 && string.Equals(s.Name, nm, StringComparison.Ordinal));
                }
            }
            if (slObj.GetArr("reorder") is { } reordArr)
            {
                var next = new List<(string Name, uint UniqueId, bool Locked)>(sortingLayers.Count);
                foreach (var item in reordArr)
                {
                    string nm = item.StrVal ?? "";
                    int idx = sortingLayers.FindIndex(s => string.Equals(s.Name, nm, StringComparison.Ordinal));
                    if (idx >= 0) next.Add(sortingLayers[idx]);
                }
                if (next.Count == sortingLayers.Count) sortingLayers = next;
            }
        }

        EnsureGuiTagManagerExists();
        var file = SettingsAssets.AtPath("ProjectSettings/TagManager.asset");
        if (file?.Body == null)
            throw new GuiOpError("not_found", "ProjectSettings/TagManager.asset could not be loaded.");

        var tagsSeq = YText.Seq();
        foreach (var t in customTags) tagsSeq.Items.Add(YText.Scalar(SettingsAssets.SerializeTagManagerName(t, 5, 4)));
        file.Body.Set("tags", tagsSeq);

        var layerSeq = YText.Seq();
        for (int i = 0; i < 32; i++)
            layerSeq.Items.Add(YText.Scalar(SettingsAssets.SerializeTagManagerName(i < layers.Length ? (layers[i] ?? "") : "", 5, 4)));
        file.Body.Set("layers", layerSeq);

        var slSeq = YText.Seq();
        foreach (var sl in sortingLayers)
        {
            var m = YText.Map();
            m.Set("name", YText.Scalar(SettingsAssets.SerializeTagManagerName(sl.Name, 5, 6)));
            m.Set("uniqueID", YText.Scalar(sl.UniqueId.ToString(CultureInfo.InvariantCulture)));
            m.Set("locked", YText.Scalar(sl.Locked ? "1" : "0"));
            slSeq.Items.Add(m);
        }
        file.Body.Set("m_SortingLayers", slSeq);

        SettingsAssets.Applied(file);
        SettingsAssets.Save(file);
        return BuildTagsLayersBinVal(customTags, layers, sortingLayers, renderingLayers);
    }

    // ── RenderSettings ────────────────────────────────────────────────────────────────────────

    static BinVal OpRenderSettingsGet()
    {
        var activeScene = SceneRegistry.Active;
        var skybox = RenderSettings.skybox;
        var explicitSun = RenderSettings.NamedSun;
        var effectiveSun = RenderSettings.sun;

        BinVal skyNode = BinVal.Null;
        if (skybox != null && !skybox.m_Destroyed)
        {
            string skyPath = AssetDatabase.GetAssetPath(skybox);
            string skyGuid = !string.IsNullOrEmpty(skyPath) ? AssetDatabase.AssetPathToGUID(skyPath) : "";
            skyNode = BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["name"] = BinVal.Str(skybox.name ?? ""),
                ["assetPath"] = BinVal.Str(string.IsNullOrEmpty(skyPath) ? null : skyPath),
                ["guid"] = BinVal.Str(string.IsNullOrEmpty(skyGuid) ? null : skyGuid),
            });
        }
        BinVal sunNode = BinVal.Null;
        if (effectiveSun != null && !effectiveSun.m_Destroyed)
        {
            sunNode = BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["id"] = BinVal.Str(MakeObjectHandle(effectiveSun)),
                ["gameObjectId"] = BinVal.Str(MakeObjectHandle(effectiveSun.gameObject)),
                ["name"] = BinVal.Str(effectiveSun.gameObject != null ? effectiveSun.gameObject.name : effectiveSun.name),
                ["isExplicit"] = BinVal.Bool(explicitSun != null && ReferenceEquals(explicitSun, effectiveSun)),
            });
        }

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["scene"] = BinVal.Str(activeScene != null ? (string.IsNullOrEmpty(activeScene.Path) ? activeScene.Name : activeScene.Path) : ""),
            ["ambientMode"] = BinVal.Str(RenderSettings.ambientMode.ToString()),
            ["ambientLight"] = ToBinVal(RenderSettings.ambientLight),
            ["ambientSkyColor"] = ToBinVal(RenderSettings.ambientSkyColor),
            ["ambientEquatorColor"] = ToBinVal(RenderSettings.ambientEquatorColor),
            ["ambientGroundColor"] = ToBinVal(RenderSettings.ambientGroundColor),
            ["ambientIntensity"] = BinVal.F64(SafeFinite(RenderSettings.ambientIntensity)),
            ["fog"] = BinVal.Bool(RenderSettings.fog),
            ["fogMode"] = BinVal.Str(RenderSettings.fogMode.ToString()),
            ["fogColor"] = ToBinVal(RenderSettings.fogColor),
            ["fogDensity"] = BinVal.F64(SafeFinite(RenderSettings.fogDensity)),
            ["fogStartDistance"] = BinVal.F64(SafeFinite(RenderSettings.fogStartDistance)),
            ["fogEndDistance"] = BinVal.F64(SafeFinite(RenderSettings.fogEndDistance)),
            ["skybox"] = skyNode,
            ["sun"] = sunNode,
            ["subtractiveShadowColor"] = ToBinVal(RenderSettings.subtractiveShadowColor),
            ["reflectionIntensity"] = BinVal.F64(SafeFinite(RenderSettings.reflectionIntensity)),
            ["reflectionBounces"] = BinVal.I64(RenderSettings.reflectionBounces),
        });
    }

    static BinVal OpRenderSettingsSet(ReadOnlySpan<byte> req, ref int pos)
    {
        var args = ReadBinVal(req, ref pos);
        var activeScene = SceneRegistry.Active ?? SceneRegistry.EnsureActive();
        RenderSettings.BindToScene(activeScene);

        var prevAmbientMode = RenderSettings.ambientMode;
        var prevSky = RenderSettings.ambientSkyColor;
        var prevEq = RenderSettings.ambientEquatorColor;
        var prevGrd = RenderSettings.ambientGroundColor;
        var prevInt = RenderSettings.ambientIntensity;
        var prevFog = RenderSettings.fog;
        var prevFogMode = RenderSettings.fogMode;
        var prevFogCol = RenderSettings.fogColor;
        var prevFogDen = RenderSettings.fogDensity;
        var prevFogS = RenderSettings.fogStartDistance;
        var prevFogE = RenderSettings.fogEndDistance;
        var prevSkyMat = RenderSettings.skybox;

        if (args.TryGet("ambientMode", out var amVal) && !amVal.IsNull && ParseBinEnum<AmbientMode>(amVal) is AmbientMode am) RenderSettings.ambientMode = am;
        if (args.TryGet("ambientSkyColor", out var asc) && !asc.IsNull) RenderSettings.ambientSkyColor = ParseBinColor(asc, "ambientSkyColor");
        else if (args.TryGet("ambientLight", out var al) && !al.IsNull) RenderSettings.ambientLight = ParseBinColor(al, "ambientLight");
        if (args.TryGet("ambientEquatorColor", out var aec) && !aec.IsNull) RenderSettings.ambientEquatorColor = ParseBinColor(aec, "ambientEquatorColor");
        if (args.TryGet("ambientGroundColor", out var agc) && !agc.IsNull) RenderSettings.ambientGroundColor = ParseBinColor(agc, "ambientGroundColor");
        if (args.GetFloat("ambientIntensity") is float ai && ai >= 0f) RenderSettings.ambientIntensity = ai;
        if (args.GetBool("fog") is bool fog) RenderSettings.fog = fog;
        if (args.TryGet("fogMode", out var fmVal) && !fmVal.IsNull && ParseBinEnum<FogMode>(fmVal) is FogMode fm) RenderSettings.fogMode = fm;
        if (args.TryGet("fogColor", out var fc) && !fc.IsNull) RenderSettings.fogColor = ParseBinColor(fc, "fogColor");
        if (args.GetFloat("fogDensity") is float fd && fd >= 0f) RenderSettings.fogDensity = fd;
        if (args.GetFloat("fogStartDistance") is float fs) RenderSettings.fogStartDistance = fs;
        if (args.GetFloat("fogEndDistance") is float fe) RenderSettings.fogEndDistance = fe;
        if (args.TryGet("skybox", out var skyEl))
        {
            if (skyEl.IsNull || string.IsNullOrEmpty(skyEl.StrVal)) RenderSettings.skybox = null;
            else
            {
                string sp = skyEl.StrVal!.Replace('\\', '/');
                var mat = AssetDatabase.LoadAssetAtPath<Material>(sp)
                    ?? (string.Equals(sp, "Default-Skybox.mat", StringComparison.OrdinalIgnoreCase)
                        ? AssetDatabase.GetBuiltinExtraResource<Material>("Default-Skybox.mat")
                        : null);
                if (mat == null) throw new GuiOpError("not_found", $"Skybox material '{sp}' not found.");
                RenderSettings.skybox = mat;
            }
        }

        if (!EditorSession.IsPlaying)
        {
            var nextAmbientMode = RenderSettings.ambientMode;
            var nextSky = RenderSettings.ambientSkyColor;
            var nextEq = RenderSettings.ambientEquatorColor;
            var nextGrd = RenderSettings.ambientGroundColor;
            var nextInt = RenderSettings.ambientIntensity;
            var nextFog = RenderSettings.fog;
            var nextFogMode = RenderSettings.fogMode;
            var nextFogCol = RenderSettings.fogColor;
            var nextFogDen = RenderSettings.fogDensity;
            var nextFogS = RenderSettings.fogStartDistance;
            var nextFogE = RenderSettings.fogEndDistance;
            var nextSkyMat = RenderSettings.skybox;
            var targetScene = activeScene;
            int undoGroup = BeginGuiUndo(null, "RenderSettings Set");
            Undo.RegisterOperation("RenderSettings Set",
                () =>
                {
                    if (targetScene != null && targetScene.IsLoaded) RenderSettings.BindToScene(targetScene);
                    RenderSettings.ambientMode = prevAmbientMode; RenderSettings.ambientSkyColor = prevSky;
                    RenderSettings.ambientEquatorColor = prevEq; RenderSettings.ambientGroundColor = prevGrd;
                    RenderSettings.ambientIntensity = prevInt; RenderSettings.fog = prevFog;
                    RenderSettings.fogMode = prevFogMode; RenderSettings.fogColor = prevFogCol;
                    RenderSettings.fogDensity = prevFogDen; RenderSettings.fogStartDistance = prevFogS;
                    RenderSettings.fogEndDistance = prevFogE; RenderSettings.skybox = prevSkyMat;
                    if (targetScene != null && !targetScene.IsPreview) EditorSceneManager.Dirty(targetScene);
                },
                () =>
                {
                    if (targetScene != null && targetScene.IsLoaded) RenderSettings.BindToScene(targetScene);
                    RenderSettings.ambientMode = nextAmbientMode; RenderSettings.ambientSkyColor = nextSky;
                    RenderSettings.ambientEquatorColor = nextEq; RenderSettings.ambientGroundColor = nextGrd;
                    RenderSettings.ambientIntensity = nextInt; RenderSettings.fog = nextFog;
                    RenderSettings.fogMode = nextFogMode; RenderSettings.fogColor = nextFogCol;
                    RenderSettings.fogDensity = nextFogDen; RenderSettings.fogStartDistance = nextFogS;
                    RenderSettings.fogEndDistance = nextFogE; RenderSettings.skybox = nextSkyMat;
                    if (targetScene != null && !targetScene.IsPreview) EditorSceneManager.Dirty(targetScene);
                });
            EndGuiUndo(undoGroup);
            if (activeScene != null && !activeScene.IsPreview) EditorSceneManager.Dirty(activeScene);
        }
        return OpRenderSettingsGet();
    }

    // ── Physics & Physics2D Settings ──────────────────────────────────────────────────────────

    static BinVal BuildLayersBinVal()
    {
        var arr = new List<BinVal>();
        for (int i = 0; i < 32; i++)
        {
            string nm = LayerMask.LayerToName(i) ?? "";
            if (!string.IsNullOrEmpty(nm))
                arr.Add(BinVal.Obj(new Dictionary<string, BinVal> { ["index"] = BinVal.I64(i), ["name"] = BinVal.Str(nm) }));
        }
        return BinVal.Arr(arr);
    }

    static BinVal BuildIgnoredPairsBinVal(int[] matrix)
    {
        var arr = new List<BinVal>();
        for (int a = 0; a < 32; a++)
        {
            int mask = matrix[a];
            for (int b = a; b < 32; b++)
            {
                if ((mask & (1 << b)) != 0) continue;
                arr.Add(BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["layerA"] = BinVal.I64(a),
                    ["layerB"] = BinVal.I64(b),
                    ["nameA"] = BinVal.Str(LayerMask.LayerToName(a) ?? ""),
                    ["nameB"] = BinVal.Str(LayerMask.LayerToName(b) ?? ""),
                }));
            }
        }
        return BinVal.Arr(arr);
    }

    static BinVal BuildLayerMasksBinVal(int[] matrix)
    {
        var arr = new List<BinVal>();
        for (int i = 0; i < 32; i++)
        {
            string nm = LayerMask.LayerToName(i) ?? "";
            if (string.IsNullOrEmpty(nm)) continue;
            arr.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["layer"] = BinVal.I64(i),
                ["name"] = BinVal.Str(nm),
                ["mask"] = BinVal.I64(unchecked((uint)matrix[i])),
            }));
        }
        return BinVal.Arr(arr);
    }

    static BinVal OpPhysicsSettingsGet(ReadOnlySpan<byte> req, ref int pos)
    {
        Physics.EnsureSettings();
        Physics2D.EnsureSettings();
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["layers"] = BuildLayersBinVal(),
            ["physics3d"] = BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["gravity"] = ToBinVal(Physics.gravity),
                ["defaultSolverIterations"] = BinVal.I64(Physics.defaultSolverIterations),
                ["defaultSolverVelocityIterations"] = BinVal.I64(Physics.defaultSolverVelocityIterations),
                ["defaultContactOffset"] = BinVal.F64(SafeFinite(Physics.defaultContactOffset)),
                ["bounceThreshold"] = BinVal.F64(SafeFinite(Physics.bounceThreshold)),
                ["sleepThreshold"] = BinVal.F64(SafeFinite(Physics.sleepThreshold)),
                ["defaultMaxAngularSpeed"] = BinVal.F64(SafeFinite(Physics.defaultMaxAngularSpeed)),
                ["defaultMaxDepenetrationVelocity"] = BinVal.F64(SafeFinite(Physics.defaultMaxDepenetrationVelocity)),
                ["queriesHitTriggers"] = BinVal.Bool(Physics.queriesHitTriggers),
                ["queriesHitBackfaces"] = BinVal.Bool(Physics.queriesHitBackfaces),
                ["autoSyncTransforms"] = BinVal.Bool(Physics.autoSyncTransforms),
                ["reuseCollisionCallbacks"] = BinVal.Bool(Physics.reuseCollisionCallbacks),
                ["invokeCollisionCallbacks"] = BinVal.Bool(Physics.invokeCollisionCallbacks),
                ["simulationMode"] = BinVal.Str(Physics.simulationMode.ToString()),
                ["ignoredLayerPairs"] = BuildIgnoredPairsBinVal(Physics.s_LayerCollisionMatrix),
                ["layerCollisionMasks"] = BuildLayerMasksBinVal(Physics.s_LayerCollisionMatrix),
            }),
            ["physics2d"] = BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["gravity"] = ToBinVal(Physics2D.gravity),
                ["velocityIterations"] = BinVal.I64(Physics2D.velocityIterations),
                ["positionIterations"] = BinVal.I64(Physics2D.positionIterations),
                ["defaultContactOffset"] = BinVal.F64(SafeFinite(Physics2D.defaultContactOffset)),
                ["bounceThreshold"] = BinVal.F64(SafeFinite(Physics2D.bounceThreshold)),
                ["queriesHitTriggers"] = BinVal.Bool(Physics2D.queriesHitTriggers),
                ["queriesStartInColliders"] = BinVal.Bool(Physics2D.queriesStartInColliders),
                ["autoSyncTransforms"] = BinVal.Bool(Physics2D.autoSyncTransforms),
                ["reuseCollisionCallbacks"] = BinVal.Bool(Physics2D.reuseCollisionCallbacks),
                ["callbacksOnDisable"] = BinVal.Bool(Physics2D.callbacksOnDisable),
                ["simulationMode"] = BinVal.Str(Physics2D.simulationMode.ToString()),
                ["ignoredLayerPairs"] = BuildIgnoredPairsBinVal(Physics2D.s_LayerCollisionMatrix),
                ["layerCollisionMasks"] = BuildLayerMasksBinVal(Physics2D.s_LayerCollisionMatrix),
            }),
        });
    }

    static string FormatMatrixHex(int[] matrix)
    {
        var sb = new StringBuilder(32 * 8);
        for (int i = 0; i < 32; i++)
        {
            uint v = unchecked((uint)matrix[i]);
            sb.Append((v & 0xFF).ToString("x2", CultureInfo.InvariantCulture));
            sb.Append(((v >> 8) & 0xFF).ToString("x2", CultureInfo.InvariantCulture));
            sb.Append(((v >> 16) & 0xFF).ToString("x2", CultureInfo.InvariantCulture));
            sb.Append(((v >> 24) & 0xFF).ToString("x2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    static BinVal OpPhysicsSettingsSet(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("physics_settings_set");
        RequireWritableProjectOp("physics_settings_set");
        var args = ReadBinVal(req, ref pos);

        if (args.GetObj("physics3d") is { } p3)
        {
            Physics.EnsureSettings();
            if (p3.TryGet("gravity", out var g) && !g.IsNull)
            {
                var gv = ParseBinVec3(g, "gravity");
                Physics.gravity = gv;
                SettingsAssets.Edit("DynamicsManager", b =>
                {
                    var m = YText.Map(); m.Flow = true;
                    m.Set("x", YText.Scalar(FormatSettingsFloat(gv.x)));
                    m.Set("y", YText.Scalar(FormatSettingsFloat(gv.y)));
                    m.Set("z", YText.Scalar(FormatSettingsFloat(gv.z)));
                    b.Set("m_Gravity", m);
                });
            }
            if (p3.GetInt("defaultSolverIterations") is int dsi) { Physics.defaultSolverIterations = dsi; SettingsAssets.Edit("DynamicsManager", b => b.Set("m_DefaultSolverIterations", YText.Scalar(dsi.ToString(CultureInfo.InvariantCulture)))); }
            if (p3.GetInt("defaultSolverVelocityIterations") is int dsvi) { Physics.defaultSolverVelocityIterations = dsvi; SettingsAssets.Edit("DynamicsManager", b => b.Set("m_DefaultSolverVelocityIterations", YText.Scalar(dsvi.ToString(CultureInfo.InvariantCulture)))); }
            if (p3.GetFloat("defaultContactOffset") is float dco) { Physics.defaultContactOffset = dco; SettingsAssets.Edit("DynamicsManager", b => b.Set("m_DefaultContactOffset", YText.Scalar(FormatSettingsFloat(dco)))); }
            if (p3.GetFloat("bounceThreshold") is float bt) { Physics.bounceThreshold = bt; SettingsAssets.Edit("DynamicsManager", b => b.Set("m_BounceThreshold", YText.Scalar(FormatSettingsFloat(bt)))); }
            if (p3.GetFloat("sleepThreshold") is float st) { Physics.sleepThreshold = st; SettingsAssets.Edit("DynamicsManager", b => b.Set("m_SleepThreshold", YText.Scalar(FormatSettingsFloat(st)))); }
            if (p3.GetBool("queriesHitTriggers") is bool qht) { Physics.queriesHitTriggers = qht; SettingsAssets.Edit("DynamicsManager", b => b.Set("m_QueriesHitTriggers", YText.Scalar(qht ? "1" : "0"))); }
            if (p3.GetBool("queriesHitBackfaces") is bool qhb) { Physics.queriesHitBackfaces = qhb; SettingsAssets.Edit("DynamicsManager", b => b.Set("m_QueriesHitBackfaces", YText.Scalar(qhb ? "1" : "0"))); }
            if (p3.GetBool("autoSyncTransforms") is bool ast) { Physics.autoSyncTransforms = ast; SettingsAssets.Edit("DynamicsManager", b => b.Set("m_AutoSyncTransforms", YText.Scalar(ast ? "1" : "0"))); }
            if (p3.GetArr("layerCollisions") is { } lcs)
            {
                foreach (var lc in lcs)
                {
                    int a = lc.GetInt("layerA") ?? -1;
                    int b = lc.GetInt("layerB") ?? -1;
                    bool ignore = lc.GetBool("collide") is bool col ? !col : (lc.GetBool("ignore") ?? false);
                    if (a >= 0 && a < 32 && b >= 0 && b < 32)
                        Physics.IgnoreLayerCollision(a, b, ignore);
                }
                SettingsAssets.Edit("DynamicsManager", b => b.Set("m_LayerCollisionMatrix", YText.Scalar(FormatMatrixHex(Physics.s_LayerCollisionMatrix))));
            }
        }

        if (args.GetObj("physics2d") is { } p2)
        {
            Physics2D.EnsureSettings();
            if (p2.TryGet("gravity", out var g) && !g.IsNull)
            {
                var gv = ParseBinVec2(g, "gravity");
                Physics2D.gravity = gv;
                SettingsAssets.Edit("Physics2DSettings", b =>
                {
                    var m = YText.Map(); m.Flow = true;
                    m.Set("x", YText.Scalar(FormatSettingsFloat(gv.x)));
                    m.Set("y", YText.Scalar(FormatSettingsFloat(gv.y)));
                    b.Set("m_Gravity", m);
                });
            }
            if (p2.GetInt("velocityIterations") is int vi) { Physics2D.velocityIterations = vi; SettingsAssets.Edit("Physics2DSettings", b => b.Set("m_VelocityIterations", YText.Scalar(vi.ToString(CultureInfo.InvariantCulture)))); }
            if (p2.GetInt("positionIterations") is int pi) { Physics2D.positionIterations = pi; SettingsAssets.Edit("Physics2DSettings", b => b.Set("m_PositionIterations", YText.Scalar(pi.ToString(CultureInfo.InvariantCulture)))); }
            if (p2.GetFloat("defaultContactOffset") is float dco) { Physics2D.defaultContactOffset = dco; SettingsAssets.Edit("Physics2DSettings", b => b.Set("m_DefaultContactOffset", YText.Scalar(FormatSettingsFloat(dco)))); }
            if (p2.GetBool("queriesHitTriggers") is bool qht) { Physics2D.queriesHitTriggers = qht; SettingsAssets.Edit("Physics2DSettings", b => b.Set("m_QueriesHitTriggers", YText.Scalar(qht ? "1" : "0"))); }
            if (p2.GetBool("queriesStartInColliders") is bool qsc) { Physics2D.queriesStartInColliders = qsc; SettingsAssets.Edit("Physics2DSettings", b => b.Set("m_QueriesStartInColliders", YText.Scalar(qsc ? "1" : "0"))); }
            if (p2.GetBool("autoSyncTransforms") is bool ast) { Physics2D.autoSyncTransforms = ast; SettingsAssets.Edit("Physics2DSettings", b => b.Set("m_AutoSyncTransforms", YText.Scalar(ast ? "1" : "0"))); }
            if (p2.GetArr("layerCollisions") is { } lcs)
            {
                foreach (var lc in lcs)
                {
                    int a = lc.GetInt("layerA") ?? -1;
                    int b = lc.GetInt("layerB") ?? -1;
                    bool ignore = lc.GetBool("collide") is bool col ? !col : (lc.GetBool("ignore") ?? false);
                    if (a >= 0 && a < 32 && b >= 0 && b < 32)
                        Physics2D.IgnoreLayerCollision(a, b, ignore);
                }
                SettingsAssets.Edit("Physics2DSettings", b => b.Set("m_LayerCollisionMatrix", YText.Scalar(FormatMatrixHex(Physics2D.s_LayerCollisionMatrix))));
            }
        }

        SettingsAssets.Save();
        int dummyPos = 0;
        return OpPhysicsSettingsGet(ReadOnlySpan<byte>.Empty, ref dummyPos);
    }

    // ── Build Settings ────────────────────────────────────────────────────────────────────────

    static BinVal OpBuildSettingsGet()
    {
        var scenes = EditorBuildSettings.scenes;
        var scenesArr = new List<BinVal>(scenes.Length);
        int enabledCount = 0;
        for (int i = 0; i < scenes.Length; i++)
        {
            int? bi = scenes[i].enabled ? enabledCount++ : null;
            string p = scenes[i].path ?? "";
            bool exists = !string.IsNullOrEmpty(p) && (AssetDatabase.AssetPathExists(p) || File.Exists(Path.Combine(ProjectInfo.ProjectPath ?? "", p)));
            scenesArr.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["index"] = BinVal.I64(i),
                ["buildIndex"] = bi.HasValue ? BinVal.I64(bi.Value) : BinVal.Null,
                ["path"] = BinVal.Str(p),
                ["guid"] = BinVal.Str(scenes[i].guid.ToString()),
                ["enabled"] = BinVal.Bool(scenes[i].enabled),
                ["exists"] = BinVal.Bool(exists),
            }));
        }
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["count"] = BinVal.I64(scenes.Length),
            ["enabledCount"] = BinVal.I64(enabledCount),
            ["scenes"] = BinVal.Arr(scenesArr),
        });
    }

    static BinVal OpBuildSettingsSet(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("build_settings_set");
        RequireWritableProjectOp("build_settings_set");
        var args = ReadBinVal(req, ref pos);
        var next = new List<EditorBuildSettingsScene>(EditorBuildSettings.scenes);

        if (args.GetArr("add") is { } addArr)
        {
            foreach (var item in addArr)
            {
                string p = (item.Tag == ValString ? item.StrVal : item.GetStr("path"))?.Replace('\\', '/') ?? "";
                bool enabled = item.Tag == ValObject ? (item.GetBool("enabled") ?? true) : true;
                if (string.IsNullOrEmpty(p)) continue;
                int existing = next.FindIndex(s => string.Equals(s.path, p, StringComparison.OrdinalIgnoreCase));
                var entry = new EditorBuildSettingsScene(p, enabled);
                if (existing >= 0) next[existing] = entry;
                else next.Add(entry);
            }
        }
        if (args.GetArr("remove") is { } remArr)
        {
            foreach (var item in remArr)
            {
                string p = (item.StrVal ?? "").Replace('\\', '/');
                next.RemoveAll(s => string.Equals(s.path, p, StringComparison.OrdinalIgnoreCase));
            }
        }
        if (args.GetArr("setEnabled") is { } seArr)
        {
            foreach (var item in seArr)
            {
                string p = (item.GetStr("path") ?? "").Replace('\\', '/');
                bool en = item.GetBool("enabled") ?? true;
                int idx = next.FindIndex(s => string.Equals(s.path, p, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) next[idx].enabled = en;
            }
        }
        if (args.GetArr("reorder") is { } reordArr)
        {
            var reordered = new List<EditorBuildSettingsScene>(next.Count);
            foreach (var item in reordArr)
            {
                string p = (item.StrVal ?? "").Replace('\\', '/');
                int idx = next.FindIndex(s => string.Equals(s.path, p, StringComparison.OrdinalIgnoreCase));
                if (idx >= 0) reordered.Add(next[idx]);
            }
            if (reordered.Count == next.Count) next = reordered;
        }

        EditorBuildSettings.scenes = next.ToArray();
        EditorBuildSettings.RefreshOpenSceneIndices();
        SettingsAssets.Save();
        return OpBuildSettingsGet();
    }

    // ── Quality Settings ──────────────────────────────────────────────────────────────────────

    static BinVal QualityLevelToBinVal(YNode n, int index) => BinVal.Obj(new Dictionary<string, BinVal>
    {
        ["index"] = BinVal.I64(index),
        ["name"] = BinVal.Str(n.Str("name", $"Level {index}")),
        ["vSyncCount"] = BinVal.I64(n.Int("vSyncCount", 1)),
        ["shadows"] = BinVal.Str(((ShadowQuality)n.Int("shadows", (int)ShadowQuality.All)).ToString()),
        ["shadowResolution"] = BinVal.Str(((ShadowResolution)n.Int("shadowResolution", (int)ShadowResolution.High)).ToString()),
        ["shadowProjection"] = BinVal.Str(((ShadowProjection)n.Int("shadowProjection", (int)ShadowProjection.StableFit)).ToString()),
        ["shadowDistance"] = BinVal.F64(SafeFinite(n.Float("shadowDistance", 50f))),
        ["shadowCascades"] = BinVal.I64(n.Int("shadowCascades", 4)),
        ["antiAliasing"] = BinVal.I64(n.Int("antiAliasing", 0)),
        ["pixelLightCount"] = BinVal.I64(n.Int("pixelLightCount", 4)),
        ["anisotropicFiltering"] = BinVal.Str(((AnisotropicFiltering)n.Int("anisotropicTextures", (int)AnisotropicFiltering.Enable)).ToString()),
        ["lodBias"] = BinVal.F64(SafeFinite(n.Float("lodBias", 1f))),
        ["maximumLODLevel"] = BinVal.I64(n.Int("maximumLODLevel", 0)),
        ["softParticles"] = BinVal.Bool(n.Bool("softParticles", false)),
        ["softVegetation"] = BinVal.Bool(n.Bool("softVegetation", false)),
        ["realtimeReflectionProbes"] = BinVal.Bool(n.Bool("realtimeReflectionProbes", false)),
        ["globalTextureMipmapLimit"] = BinVal.I64(n.Int("globalTextureMipmapLimit", 0)),
        ["skinWeights"] = BinVal.Str(((SkinWeights)n.Int("skinWeights", (int)SkinWeights.FourBones)).ToString()),
    });

    static BinVal OpQualitySettingsGet()
    {
        var body = SettingsAssets.ReadBody("QualitySettings");
        var levelsSeq = body?.Get("m_QualitySettings");
        if (body == null || levelsSeq == null || levelsSeq.Kind != YKind.Seq || levelsSeq.Items.Count == 0)
        {
            var cur = QualitySettings.GetQualityLevel();
            var names = QualitySettings.names ?? new[] { "Default" };
            var nameList = names.Select(BinVal.Str).ToList();
            return BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["currentLevelIndex"] = BinVal.I64(cur),
                ["currentLevelName"] = BinVal.Str(cur >= 0 && cur < names.Length ? names[cur] : "Default"),
                ["levelCount"] = BinVal.I64(names.Length),
                ["levelNames"] = BinVal.Arr(nameList),
                ["settings"] = BinVal.Obj(new Dictionary<string, BinVal>
                {
                    ["vSyncCount"] = BinVal.I64(QualitySettings.vSyncCount),
                    ["shadows"] = BinVal.Str(QualitySettings.shadows.ToString()),
                    ["shadowResolution"] = BinVal.Str(QualitySettings.shadowResolution.ToString()),
                    ["shadowDistance"] = BinVal.F64(SafeFinite(QualitySettings.shadowDistance)),
                    ["shadowCascades"] = BinVal.I64(QualitySettings.shadowCascades),
                    ["antiAliasing"] = BinVal.I64(QualitySettings.antiAliasing),
                    ["pixelLightCount"] = BinVal.I64(QualitySettings.pixelLightCount),
                    ["anisotropicFiltering"] = BinVal.Str(QualitySettings.anisotropicFiltering.ToString()),
                    ["lodBias"] = BinVal.F64(SafeFinite(QualitySettings.lodBias)),
                    ["softParticles"] = BinVal.Bool(QualitySettings.softParticles),
                    ["realtimeReflectionProbes"] = BinVal.Bool(QualitySettings.realtimeReflectionProbes),
                }),
            });
        }
        int current = Math.Clamp(body.ToNode().Int("m_CurrentQuality", 0), 0, levelsSeq.Items.Count - 1);
        var namesArr = new List<BinVal>(levelsSeq.Items.Count);
        var levelsArr = new List<BinVal>(levelsSeq.Items.Count);
        BinVal selectedSettings = BinVal.Obj();
        string curName = "";
        for (int i = 0; i < levelsSeq.Items.Count; i++)
        {
            var node = levelsSeq.Items[i].ToNode();
            string nm = node.Str("name", $"Level {i}");
            namesArr.Add(BinVal.Str(nm));
            var entry = QualityLevelToBinVal(node, i);
            levelsArr.Add(entry);
            if (i == current) { curName = nm; selectedSettings = entry; }
        }
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["currentLevelIndex"] = BinVal.I64(current),
            ["currentLevelName"] = BinVal.Str(curName),
            ["selectedLevelIndex"] = BinVal.I64(current),
            ["selectedLevelName"] = BinVal.Str(curName),
            ["levelCount"] = BinVal.I64(levelsSeq.Items.Count),
            ["levelNames"] = BinVal.Arr(namesArr),
            ["settings"] = selectedSettings,
            ["levels"] = BinVal.Arr(levelsArr),
        });
    }

    static BinVal OpQualitySettingsSet(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("quality_settings_set");
        RequireWritableProjectOp("quality_settings_set");
        var args = ReadBinVal(req, ref pos);
        var body = SettingsAssets.ReadBody("QualitySettings");
        var seq = body?.Get("m_QualitySettings");
        if (body == null || seq == null || seq.Kind != YKind.Seq || seq.Items.Count == 0)
            throw new GuiOpError("not_found", "ProjectSettings/QualitySettings.asset not found.");

        int current = Math.Clamp(body.ToNode().Int("m_CurrentQuality", 0), 0, seq.Items.Count - 1);
        int targetCurrent = current;
        if (args.TryGet("currentLevel", out var cl) && !cl.IsNull)
        {
            if (cl.AsInt() is int idx && idx >= 0 && idx < seq.Items.Count) targetCurrent = idx;
            else if (cl.Tag == ValString)
            {
                for (int i = 0; i < seq.Items.Count; i++)
                    if (string.Equals(seq.Items[i].ToNode().Str("name", ""), cl.StrVal, StringComparison.OrdinalIgnoreCase))
                    { targetCurrent = i; break; }
            }
        }

        SettingsAssets.Edit("QualitySettings", b =>
        {
            b.Set("m_CurrentQuality", YText.Scalar(targetCurrent.ToString(CultureInfo.InvariantCulture)));
            var lvl = b.Get("m_QualitySettings").Items[targetCurrent];
            if (args.GetInt("vSyncCount") is int vs) lvl.Set("vSyncCount", YText.Scalar(vs.ToString(CultureInfo.InvariantCulture)));
            if (args.TryGet("shadows", out var sh) && !sh.IsNull && ParseBinEnum<ShadowQuality>(sh) is ShadowQuality sq) lvl.Set("shadows", YText.Scalar(((int)sq).ToString(CultureInfo.InvariantCulture)));
            if (args.TryGet("shadowResolution", out var sr) && !sr.IsNull && ParseBinEnum<ShadowResolution>(sr) is ShadowResolution sres) lvl.Set("shadowResolution", YText.Scalar(((int)sres).ToString(CultureInfo.InvariantCulture)));
            if (args.GetFloat("shadowDistance") is float sd) lvl.Set("shadowDistance", YText.Scalar(FormatSettingsFloat(sd)));
            if (args.GetInt("shadowCascades") is int sc) lvl.Set("shadowCascades", YText.Scalar(sc.ToString(CultureInfo.InvariantCulture)));
            if (args.GetInt("antiAliasing") is int aa) lvl.Set("antiAliasing", YText.Scalar(aa.ToString(CultureInfo.InvariantCulture)));
            if (args.GetInt("pixelLightCount") is int plc) lvl.Set("pixelLightCount", YText.Scalar(plc.ToString(CultureInfo.InvariantCulture)));
            if (args.TryGet("anisotropicFiltering", out var af) && !af.IsNull && ParseBinEnum<AnisotropicFiltering>(af) is AnisotropicFiltering afilt) lvl.Set("anisotropicTextures", YText.Scalar(((int)afilt).ToString(CultureInfo.InvariantCulture)));
            if (args.GetFloat("lodBias") is float lb) lvl.Set("lodBias", YText.Scalar(FormatSettingsFloat(lb)));
            if (args.GetBool("softParticles") is bool sp) lvl.Set("softParticles", YText.Scalar(sp ? "1" : "0"));
            if (args.GetBool("realtimeReflectionProbes") is bool rrp) lvl.Set("realtimeReflectionProbes", YText.Scalar(rrp ? "1" : "0"));
        });
        QualitySettings.SetQualityLevel(targetCurrent, applyExpensiveChanges: true);
        SettingsAssets.Save();
        return OpQualitySettingsGet();
    }

    // ── Player & Project Settings ─────────────────────────────────────────────────────────────

    static BinVal OpPlayerSettingsGet() => BinVal.Obj(new Dictionary<string, BinVal>
    {
        ["productName"] = BinVal.Str(PlayerSettings.productName ?? ""),
        ["companyName"] = BinVal.Str(PlayerSettings.companyName ?? ""),
        ["bundleVersion"] = BinVal.Str(PlayerSettings.bundleVersion ?? ""),
        ["defaultScreenWidth"] = BinVal.I64(PlayerSettings.defaultScreenWidth),
        ["defaultScreenHeight"] = BinVal.I64(PlayerSettings.defaultScreenHeight),
        ["runInBackground"] = BinVal.Bool(PlayerSettings.runInBackground),
        ["fullScreenMode"] = BinVal.Str(PlayerSettings.fullScreenMode.ToString()),
        ["colorSpace"] = BinVal.Str(QualitySettings.activeColorSpace.ToString()),
        ["scriptingDefineSymbols"] = BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["Standalone"] = BinVal.Str(PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Standalone) ?? ""),
            ["Android"] = BinVal.Str(PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Android) ?? ""),
            ["iOS"] = BinVal.Str(PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.iOS) ?? ""),
            ["WebGL"] = BinVal.Str(PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.WebGL) ?? ""),
            ["Server"] = BinVal.Str(PlayerSettings.GetScriptingDefineSymbols(NamedBuildTarget.Server) ?? ""),
        }),
    });

    static BinVal OpPlayerSettingsSet(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("player_settings_set");
        RequireWritableProjectOp("player_settings_set");
        var args = ReadBinVal(req, ref pos);
        if (args.GetStr("productName") is string pn) PlayerSettings.productName = pn;
        if (args.GetStr("companyName") is string cn) PlayerSettings.companyName = cn;
        if (args.GetStr("bundleVersion") is string bv)
        {
            PlayerSettings.bundleVersion = bv;
            SettingsAssets.Edit("ProjectSettings", b => b.Set("bundleVersion", YText.Scalar(UnityYamlWriter.Scalar(bv))));
        }
        if (args.GetInt("defaultScreenWidth") is int w && w > 0)
        {
            PlayerSettings.defaultScreenWidth = w;
            SettingsAssets.Edit("ProjectSettings", b => b.Set("defaultScreenWidth", YText.Scalar(w.ToString(CultureInfo.InvariantCulture))));
        }
        if (args.GetInt("defaultScreenHeight") is int h && h > 0)
        {
            PlayerSettings.defaultScreenHeight = h;
            SettingsAssets.Edit("ProjectSettings", b => b.Set("defaultScreenHeight", YText.Scalar(h.ToString(CultureInfo.InvariantCulture))));
        }
        if (args.GetBool("runInBackground") is bool rib)
        {
            Application.Internal_SyncRunInBackground(rib);
            SettingsAssets.Edit("ProjectSettings", b => b.Set("runInBackground", YText.Scalar(rib ? "1" : "0")));
        }
        if (args.TryGet("fullScreenMode", out var fsm) && !fsm.IsNull && ParseBinEnum<FullScreenMode>(fsm) is FullScreenMode f)
        {
            PlayerSettings.fullScreenMode = f;
            SettingsAssets.Edit("ProjectSettings", b => b.Set("fullscreenMode", YText.Scalar(((int)f).ToString(CultureInfo.InvariantCulture))));
        }
        if (args.TryGet("colorSpace", out var cs) && !cs.IsNull && ParseBinEnum<ColorSpace>(cs) is ColorSpace c && c != ColorSpace.Uninitialized)
        {
            QualitySettings.s_ColorSpace = c;
            SettingsAssets.Edit("ProjectSettings", b => b.Set("m_ActiveColorSpace", YText.Scalar(((int)c).ToString(CultureInfo.InvariantCulture))));
        }
        if (args.GetStr("scriptingDefineSymbols") is string defs)
        {
            var target = ResolveGuiNamedBuildTarget(args.GetStr("buildTarget", "Standalone"));
            PlayerSettings.SetScriptingDefineSymbols(target, defs);
        }
        SettingsAssets.Save();
        return OpPlayerSettingsGet();
    }

    static IEnumerable<MonoScript> EnumerateProjectBehaviourScripts()
    {
        if (!Compat.MonoShaderImportersMeasured)
            throw new GuiOpError("unsupported", "Script execution order is unavailable for this Unity release.");
        foreach (var script in MonoImporter.GetAllRuntimeMonoScripts())
        {
            var p = AssetDatabase.GetAssetPath(script);
            if (p.StartsWith("Assets/", StringComparison.Ordinal)
                && p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                && script.GetClass() is Type t && t.IsSubclassOf(typeof(MonoBehaviour))
                && !t.IsAbstract && !t.ContainsGenericParameters)
                yield return script;
        }
    }

    static BinVal BuildEditorSettingsBinVal() => BinVal.Obj(new Dictionary<string, BinVal>
    {
        ["enterPlayModeOptionsEnabled"] = BinVal.Bool(EditorSettings.enterPlayModeOptionsEnabled),
        ["enterPlayModeOptions"] = BinVal.Str(EditorSettings.enterPlayModeOptions.ToString()),
        ["enterPlayModeOptionsValue"] = BinVal.I64((int)EditorSettings.enterPlayModeOptions),
        ["playModeRamCache"] = BinVal.Bool(EditorSession.PlayModeRamCacheEnabled),
    });

    static BinVal OpProjectSettingsGet(ReadOnlySpan<byte> req, ref int pos)
    {
        string section = ReadUtf8(req, ref pos).ToLowerInvariant();
        string? assetName = ReadOptStr(req, ref pos);
        switch (section)
        {
            case "editor":
                return BinVal.Obj(new Dictionary<string, BinVal> { ["editor"] = BuildEditorSettingsBinVal() });
            case "scriptorder":
            {
                var rows = new List<BinVal>();
                foreach (var script in EnumerateProjectBehaviourScripts())
                {
                    rows.Add(BinVal.Obj(new Dictionary<string, BinVal>
                    {
                        ["path"] = BinVal.Str(AssetDatabase.GetAssetPath(script)),
                        ["order"] = BinVal.I64(MonoImporter.GetExecutionOrder(script)),
                    }));
                }
                return BinVal.Obj(new Dictionary<string, BinVal> { ["scriptOrder"] = BinVal.Arr(rows) });
            }
            case "asset":
            {
                if (string.IsNullOrEmpty(assetName))
                    throw new GuiOpError("invalid_argument", "Missing assetName.");
                var obj = SettingsAssets.Singleton(assetName)
                    ?? throw new GuiOpError("not_found", $"ProjectSettings asset '{assetName}' not found.");
                using var so = new SerializedObject(obj);
                so.Update();
                var props = new List<BinVal>();
                var it = so.GetIterator();
                bool enter = true;
                while (it.NextVisible(enter))
                {
                    enter = false;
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
                    ["assetName"] = BinVal.Str(assetName),
                    ["properties"] = BinVal.Arr(props),
                });
            }
            default:
                throw new GuiOpError("invalid_argument", $"Unknown project_settings section '{section}'.");
        }
    }

    static BinVal OpProjectSettingsSet(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("project_settings_set");
        RequireWritableProjectOp("project_settings_set");
        string section = ReadUtf8(req, ref pos).ToLowerInvariant();
        string? assetName = ReadOptStr(req, ref pos);
        string? propPath = ReadOptStr(req, ref pos);
        var values = ReadBinVal(req, ref pos);

        switch (section)
        {
            case "editor":
            {
                if (values.GetBool("playModeRamCache") is bool ramCache)
                    EditorSession.PlayModeRamCacheEnabled = ramCache;
                if (values.GetBool("enterPlayModeOptionsEnabled") is bool en)
                    EditorSettings.enterPlayModeOptionsEnabled = en;
                if (values.GetInt("enterPlayModeOptions") is int raw)
                    EditorSettings.enterPlayModeOptions = (EnterPlayModeOptions)raw;
                SettingsAssets.Save();
                return BinVal.Obj(new Dictionary<string, BinVal> { ["editor"] = BuildEditorSettingsBinVal() });
            }
            case "scriptorder":
            {
                string path = values.GetStr("path") ?? throw new GuiOpError("invalid_argument", "Missing script path.");
                int order = values.GetInt("order") ?? throw new GuiOpError("invalid_argument", "Missing script order.");
                foreach (var script in EnumerateProjectBehaviourScripts())
                {
                    if (AssetDatabase.GetAssetPath(script) != path) continue;
                    MonoImporter.SetExecutionOrder(script, order);
                    return BinVal.Obj(new Dictionary<string, BinVal> { ["path"] = BinVal.Str(path), ["order"] = BinVal.I64(order) });
                }
                throw new GuiOpError("not_found", $"No runtime MonoBehaviour script at '{path}'.");
            }
            case "asset":
            {
                if (string.IsNullOrEmpty(assetName) || string.IsNullOrEmpty(propPath))
                    throw new GuiOpError("invalid_argument", "Missing assetName or propertyPath.");
                var obj = SettingsAssets.Singleton(assetName)
                    ?? throw new GuiOpError("not_found", $"ProjectSettings asset '{assetName}' not found.");
                WriteSerializedPropertyBin(obj, propPath, values, withUndo: true);
                SettingsAssets.Save();
                return BinVal.Obj(new Dictionary<string, BinVal> { ["assetName"] = BinVal.Str(assetName), ["saved"] = BinVal.Bool(true) });
            }
            default:
                throw new GuiOpError("invalid_argument", $"Unknown project_settings section '{section}'.");
        }
    }

    // ── Packages List & Scene Validate ────────────────────────────────────────────────────────

    static BinVal OpPackagesList()
    {
        if (string.IsNullOrEmpty(ProjectInfo.ProjectPath))
            throw new GuiOpError("invalid_operation", "Project path is not set.");
        var opts = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        string packagesDir = Path.Combine(ProjectInfo.ProjectPath, "Packages");
        string manifestFile = Path.Combine(packagesDir, "manifest.json");
        string lockFile = Path.Combine(packagesDir, "packages-lock.json");

        var requested = new Dictionary<string, string>(StringComparer.Ordinal);
        if (File.Exists(manifestFile))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(manifestFile), opts);
            if (doc.RootElement.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Object)
                foreach (var p in deps.EnumerateObject())
                    if (p.Value.ValueKind == JsonValueKind.String) requested[p.Name] = p.Value.GetString() ?? "";
        }

        var locked = new Dictionary<string, (string Version, string Source)>(StringComparer.Ordinal);
        if (File.Exists(lockFile))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(lockFile), opts);
            if (doc.RootElement.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Object)
                foreach (var p in deps.EnumerateObject())
                {
                    if (p.Value.ValueKind != JsonValueKind.Object) continue;
                    string ver = p.Value.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";
                    string src = p.Value.TryGetProperty("source", out var s) && s.ValueKind == JsonValueKind.String ? (s.GetString() ?? "") : "";
                    locked[p.Name] = (ver, src);
                }
        }

        var allNames = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var k in requested.Keys) allNames.Add(k);
        foreach (var k in locked.Keys) allNames.Add(k);

        var arr = new List<BinVal>(allNames.Count);
        foreach (var name in allNames)
        {
            bool isDirect = requested.TryGetValue(name, out var reqVer);
            bool hasLock = locked.TryGetValue(name, out var lockInfo);
            string ver = hasLock && !string.IsNullOrEmpty(lockInfo.Version) ? lockInfo.Version : (reqVer ?? "");
            string src = hasLock && !string.IsNullOrEmpty(lockInfo.Source) ? lockInfo.Source
                : name.StartsWith("com.unity.modules.", StringComparison.Ordinal) ? "builtin" : "registry";
            arr.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["name"] = BinVal.Str(name),
                ["version"] = BinVal.Str(ver),
                ["source"] = BinVal.Str(src),
                ["direct"] = BinVal.Bool(isDirect),
                ["isBuiltInModule"] = BinVal.Bool(name.StartsWith("com.unity.modules.", StringComparison.Ordinal)),
            }));
        }
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["count"] = BinVal.I64(arr.Count),
            ["packages"] = BinVal.Arr(arr),
        });
    }

    static BinVal OpSceneValidate()
    {
        var issues = new List<BinVal>();
        int errors = 0, warnings = 0;
        var audioListeners = new List<string>();
        var eventSystems = new List<string>();

        void AddIssue(string sev, string code, string goPath, string comp, string msg)
        {
            if (issues.Count >= 500) return;
            if (sev == "error") errors++;
            else if (sev == "warning") warnings++;
            issues.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["severity"] = BinVal.Str(sev),
                ["code"] = BinVal.Str(code),
                ["objectPath"] = BinVal.Str(goPath),
                ["component"] = BinVal.Str(comp),
                ["message"] = BinVal.Str(msg),
            }));
        }

        void Walk(GameObject go)
        {
            string goPath = BuildHierarchyPath(go.m_Transform);
            if (PrefabUtility.IsPartOfPrefabInstance(go) && PrefabUtility.IsPrefabAssetMissing(go))
                AddIssue("error", "missing_prefab", goPath, "GameObject", $"Prefab asset for '{go.name}' is missing.");

            foreach (var c in go.m_Components)
            {
                if (c == null)
                {
                    AddIssue("error", "missing_script", goPath, "MonoBehaviour", $"Missing script on '{goPath}'.");
                    continue;
                }
                if (c.m_Destroyed) continue;
                if (c is AudioListener al && go.activeInHierarchy && al.enabled)
                    audioListeners.Add(goPath);
                if (c.GetType().FullName == "UnityEngine.EventSystems.EventSystem" && go.activeInHierarchy && c is Behaviour eb && eb.enabled)
                    eventSystems.Add(goPath);
                if (c is MeshFilter mf && mf.sharedMesh == null)
                    AddIssue("warning", "missing_mesh", goPath, "MeshFilter", $"MeshFilter on '{goPath}' has no Mesh assigned.");
                if (c is Renderer rend && (rend.sharedMaterials == null || rend.sharedMaterials.Any(m => m == null)))
                    AddIssue("warning", "missing_material", goPath, c.GetType().Name, $"Renderer on '{goPath}' has a null Material slot.");
            }
            var tr = go.m_Transform;
            if (tr != null)
                for (int i = 0; i < tr.m_Children.Count; i++)
                    if (tr.m_Children[i]?.m_GameObject is { m_Destroyed: false } child)
                        Walk(child);
        }

        foreach (var s in SceneRegistry.Loaded)
        {
            if (s == null || SceneRegistry.IsDontDestroyOnLoad(s) || !s.IsLoaded) continue;
            foreach (var root in s.Roots)
                if (root != null && !root.m_Destroyed) Walk(root);
        }
        for (int i = 1; i < audioListeners.Count; i++)
            AddIssue("warning", "duplicate_audio_listener", audioListeners[i], "AudioListener", $"Multiple active AudioListeners ({audioListeners.Count} total; first at '{audioListeners[0]}').");
        for (int i = 1; i < eventSystems.Count; i++)
            AddIssue("warning", "duplicate_event_system", eventSystems[i], "EventSystem", $"Multiple active EventSystems ({eventSystems.Count} total; first at '{eventSystems[0]}').");

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["ok"] = BinVal.Bool(errors == 0 && warnings == 0),
            ["errorCount"] = BinVal.I64(errors),
            ["warningCount"] = BinVal.I64(warnings),
            ["totalIssues"] = BinVal.I64(issues.Count),
            ["issues"] = BinVal.Arr(issues),
        });
    }

    // ── AnimationClip & AnimatorController ────────────────────────────────────────────────────

    static BinVal BuildAnimationClipBinVal(AnimationClip clip, string path)
    {
        var settings = AnimationUtility.GetAnimationClipSettings(clip);
        var bindings = AnimationUtility.GetCurveBindings(clip);
        var curvesArr = new List<BinVal>(bindings.Length);
        foreach (var b in bindings)
        {
            var curve = AnimationUtility.GetEditorCurve(clip, b);
            var keysArr = new List<BinVal>();
            if (curve != null)
            {
                foreach (var kf in curve.keys)
                {
                    keysArr.Add(BinVal.Obj(new Dictionary<string, BinVal>
                    {
                        ["time"] = BinVal.F64(SafeFinite(kf.time)),
                        ["value"] = BinVal.F64(SafeFinite(kf.value)),
                        ["inTangent"] = BinVal.F64(SafeFinite(kf.inTangent)),
                        ["outTangent"] = BinVal.F64(SafeFinite(kf.outTangent)),
                        ["inWeight"] = BinVal.F64(SafeFinite(kf.inWeight)),
                        ["outWeight"] = BinVal.F64(SafeFinite(kf.outWeight)),
                        ["weightedMode"] = BinVal.Str(kf.weightedMode.ToString()),
                    }));
                }
            }
            curvesArr.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["relativePath"] = BinVal.Str(b.path ?? ""),
                ["componentType"] = BinVal.Str(b.type?.FullName ?? b.type?.Name ?? ""),
                ["shortType"] = BinVal.Str(b.type?.Name ?? ""),
                ["propertyName"] = BinVal.Str(b.propertyName ?? ""),
                ["keys"] = BinVal.Arr(keysArr),
            }));
        }
        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["path"] = BinVal.Str(path),
            ["name"] = BinVal.Str(clip.name ?? ""),
            ["length"] = BinVal.F64(SafeFinite(clip.length)),
            ["sampleRate"] = BinVal.F64(SafeFinite(clip.frameRate)),
            ["loopTime"] = BinVal.Bool(settings.loopTime),
            ["curves"] = BinVal.Arr(curvesArr),
        });
    }

    static BinVal OpAnimationClipGet(ReadOnlySpan<byte> req, ref int pos)
    {
        string path = ReadUtf8(req, ref pos).Replace('\\', '/');
        var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path)
            ?? throw new GuiOpError("not_found", $"AnimationClip not found at '{path}'.");
        return BuildAnimationClipBinVal(clip, path);
    }

    static BinVal OpAnimationClipSetCurve(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("animation_clip_set_curve");
        var args = ReadBinVal(req, ref pos);
        string path = ValidateGuiAssetPath(args.GetStr("path"));
        bool createIfMissing = args.GetBool("createIfMissing") ?? false;

        var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(path);
        if (clip == null)
        {
            if (!createIfMissing) throw new GuiOpError("not_found", $"AnimationClip not found at '{path}'.");
            EnsureGuiParentFolderExists(path);
            clip = new AnimationClip { name = Path.GetFileNameWithoutExtension(path) };
            AssetDatabase.CreateAsset(clip, path);
        }

        if (args.GetBool("loopTime") is bool lt)
        {
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            settings.loopTime = lt;
            AnimationUtility.SetAnimationClipSettings(clip, settings);
        }

        if (args.GetStr("componentType") is string ctName && args.GetStr("propertyName") is string propName)
        {
            string relPath = args.GetStr("relativePath", "") ?? "";
            var compType = ResolveManagedType(ctName, typeof(Component));
            var binding = EditorCurveBinding.FloatCurve(relPath, compType, propName);
            if (args.GetArr("keys") is { } keysArr)
            {
                var kfs = new List<Keyframe>(keysArr.Count);
                foreach (var k in keysArr)
                    kfs.Add(new Keyframe(k.GetFloat("time") ?? 0f, k.GetFloat("value") ?? 0f));
                kfs.Sort((a, b) => a.time.CompareTo(b.time));
                var curve = new AnimationCurve(kfs.ToArray());
                AnimationUtility.SetEditorCurve(clip, binding, curve);
            }
            else
            {
                AnimationUtility.SetEditorCurve(clip, binding, null);
            }
        }

        EditorUtility.SetDirty(clip);
        AssetDatabase.SaveAssets();
        return BuildAnimationClipBinVal(clip, path);
    }

    static BinVal SerializeTransitionBinVal(AnimatorTransitionBase tr)
    {
        var conds = new List<BinVal>();
        foreach (var c in tr.conditions)
        {
            conds.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["parameter"] = BinVal.Str(c.parameter ?? ""),
                ["mode"] = BinVal.Str(c.mode.ToString()),
                ["threshold"] = BinVal.F64(SafeFinite(c.threshold)),
            }));
        }
        var map = new Dictionary<string, BinVal>
        {
            ["to"] = BinVal.Str(tr.isExit ? "Exit" : (tr.destinationState?.name ?? tr.destinationStateMachine?.name ?? "")),
            ["isExit"] = BinVal.Bool(tr.isExit),
            ["solo"] = BinVal.Bool(tr.solo),
            ["mute"] = BinVal.Bool(tr.mute),
            ["conditions"] = BinVal.Arr(conds),
        };
        if (tr is AnimatorStateTransition st)
        {
            map["hasExitTime"] = BinVal.Bool(st.hasExitTime);
            map["exitTime"] = BinVal.F64(SafeFinite(st.exitTime));
            map["duration"] = BinVal.F64(SafeFinite(st.duration));
            map["hasFixedDuration"] = BinVal.Bool(st.hasFixedDuration);
            map["offset"] = BinVal.F64(SafeFinite(st.offset));
            map["canTransitionToSelf"] = BinVal.Bool(st.canTransitionToSelf);
        }
        return BinVal.Obj(map);
    }

    static BinVal BuildAnimatorControllerBinVal(AnimatorController controller, string path)
    {
        var paramsArr = new List<BinVal>();
        foreach (var p in controller.parameters)
        {
            paramsArr.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["name"] = BinVal.Str(p.name ?? ""),
                ["type"] = BinVal.Str(p.type.ToString()),
                ["defaultFloat"] = BinVal.F64(SafeFinite(p.defaultFloat)),
                ["defaultInt"] = BinVal.I64(p.defaultInt),
                ["defaultBool"] = BinVal.Bool(p.defaultBool),
            }));
        }

        var layersArr = new List<BinVal>();
        var layers = controller.layers;
        for (int li = 0; li < layers.Length; li++)
        {
            var layer = layers[li];
            var sm = layer.stateMachine;
            var statesArr = new List<BinVal>();
            var anyTrans = new List<BinVal>();
            var entryTrans = new List<BinVal>();
            if (sm != null)
            {
                foreach (var cs in sm.states)
                {
                    var st = cs.state;
                    if (st == null) continue;
                    string? mp = st.motion != null ? AssetDatabase.GetAssetPath(st.motion) : null;
                    var stTrans = new List<BinVal>();
                    foreach (var tr in st.transitions)
                        if (tr != null) stTrans.Add(SerializeTransitionBinVal(tr));
                    statesArr.Add(BinVal.Obj(new Dictionary<string, BinVal>
                    {
                        ["name"] = BinVal.Str(st.name ?? ""),
                        ["motionPath"] = BinVal.Str(string.IsNullOrEmpty(mp) ? null : mp),
                        ["motionName"] = BinVal.Str(st.motion?.name),
                        ["speed"] = BinVal.F64(SafeFinite(st.speed)),
                        ["cycleOffset"] = BinVal.F64(SafeFinite(st.cycleOffset)),
                        ["writeDefaultValues"] = BinVal.Bool(st.writeDefaultValues),
                        ["mirror"] = BinVal.Bool(st.mirror),
                        ["tag"] = BinVal.Str(st.tag ?? ""),
                        ["position"] = ToBinVal(cs.position),
                        ["transitions"] = BinVal.Arr(stTrans),
                    }));
                }
                foreach (var tr in sm.anyStateTransitions) if (tr != null) anyTrans.Add(SerializeTransitionBinVal(tr));
                foreach (var tr in sm.entryTransitions) if (tr != null) entryTrans.Add(SerializeTransitionBinVal(tr));
            }
            layersArr.Add(BinVal.Obj(new Dictionary<string, BinVal>
            {
                ["index"] = BinVal.I64(li),
                ["name"] = BinVal.Str(layer.name ?? ""),
                ["defaultWeight"] = BinVal.F64(SafeFinite(layer.defaultWeight)),
                ["blendingMode"] = BinVal.Str(layer.blendingMode.ToString()),
                ["ikPass"] = BinVal.Bool(layer.iKPass),
                ["syncedLayerIndex"] = BinVal.I64(layer.syncedLayerIndex),
                ["defaultState"] = BinVal.Str(sm?.defaultState?.name),
                ["states"] = BinVal.Arr(statesArr),
                ["anyStateTransitions"] = BinVal.Arr(anyTrans),
                ["entryTransitions"] = BinVal.Arr(entryTrans),
            }));
        }

        return BinVal.Obj(new Dictionary<string, BinVal>
        {
            ["path"] = BinVal.Str(path),
            ["guid"] = BinVal.Str(AssetDatabase.AssetPathToGUID(path)),
            ["name"] = BinVal.Str(controller.name ?? ""),
            ["parameterCount"] = BinVal.I64(paramsArr.Count),
            ["parameters"] = BinVal.Arr(paramsArr),
            ["layerCount"] = BinVal.I64(layersArr.Count),
            ["layers"] = BinVal.Arr(layersArr),
        });
    }

    static BinVal OpAnimatorControllerInspect(ReadOnlySpan<byte> req, ref int pos)
    {
        string path = ReadUtf8(req, ref pos).Replace('\\', '/');
        var ctrl = AssetDatabase.LoadAssetAtPath<AnimatorController>(path)
            ?? throw new GuiOpError("not_found", $"AnimatorController not found at '{path}'.");
        return BuildAnimatorControllerBinVal(ctrl, path);
    }

    static BinVal OpAnimatorControllerEdit(ReadOnlySpan<byte> req, ref int pos)
    {
        RequireEditModeOp("animator_controller_edit");
        var spec = ReadBinVal(req, ref pos);
        string path = ValidateGuiAssetPath(spec.GetStr("path"));
        var ctrl = AssetDatabase.LoadAssetAtPath<AnimatorController>(path)
            ?? throw new GuiOpError("not_found", $"AnimatorController not found at '{path}'.");

        string op = (spec.GetStr("op") ?? "").ToLowerInvariant();
        int layerIdx = Math.Clamp(spec.GetInt("layer") ?? 0, 0, Math.Max(0, ctrl.layers.Length - 1));
        var sm = ctrl.layers.Length > 0 ? ctrl.layers[layerIdx].stateMachine : null;

        AnimatorState? FindState(string? nm)
        {
            if (sm == null || string.IsNullOrEmpty(nm)) return null;
            foreach (var cs in sm.states)
                if (cs.state != null && string.Equals(cs.state.name, nm, StringComparison.Ordinal))
                    return cs.state;
            return null;
        }

        switch (op)
        {
            case "add_parameter":
            {
                string nm = spec.GetStr("name") ?? throw new GuiOpError("invalid_argument", "Missing parameter name.");
                var pt = ParseBinEnum<AnimatorControllerParameterType>(spec.TryGet("type", out var tv) ? tv : null) ?? AnimatorControllerParameterType.Float;
                var p = new AnimatorControllerParameter { name = nm, type = pt };
                if (spec.GetFloat("defaultFloat") is float df) p.defaultFloat = df;
                if (spec.GetInt("defaultInt") is int di) p.defaultInt = di;
                if (spec.GetBool("defaultBool") is bool db) p.defaultBool = db;
                ctrl.AddParameter(p);
                break;
            }
            case "remove_parameter":
            {
                string nm = spec.GetStr("name") ?? "";
                var ps = ctrl.parameters;
                for (int i = 0; i < ps.Length; i++)
                    if (string.Equals(ps[i].name, nm, StringComparison.Ordinal)) { ctrl.RemoveParameter(i); break; }
                break;
            }
            case "add_layer":
            {
                string nm = spec.GetStr("name") ?? "New Layer";
                ctrl.AddLayer(nm);
                break;
            }
            case "remove_layer":
            {
                if (ctrl.layers.Length <= 1) throw new GuiOpError("invalid_operation", "Cannot remove the last layer.");
                ctrl.RemoveLayer(layerIdx);
                break;
            }
            case "add_state":
            {
                if (sm == null) throw new GuiOpError("invalid_operation", "Layer has no StateMachine.");
                string nm = spec.GetStr("name") ?? "New State";
                var posVal = spec.TryGet("position", out var pv) && !pv.IsNull ? ParseBinVec3(pv, "position") : new Vector3(240f, 80f, 0f);
                var st = sm.AddState(nm, posVal);
                if (spec.GetBool("setDefault") == true) sm.defaultState = st;
                break;
            }
            case "edit_state":
            {
                if (sm == null) throw new GuiOpError("invalid_operation", "Layer has no StateMachine.");
                string nm = spec.GetStr("name") ?? "";
                var st = FindState(nm) ?? throw new GuiOpError("not_found", $"State '{nm}' not found.");
                if (spec.GetStr("newName") is string nn && !string.IsNullOrEmpty(nn)) st.name = nn;
                if (spec.GetFloat("speed") is float sp) st.speed = sp;
                if (spec.GetFloat("cycleOffset") is float co) st.cycleOffset = co;
                if (spec.GetBool("writeDefaultValues") is bool wdv) st.writeDefaultValues = wdv;
                if (spec.GetBool("mirror") is bool mir) st.mirror = mir;
                if (spec.GetStr("tag") is string tag) st.tag = tag;
                if (spec.TryGet("motionPath", out var mpVal))
                {
                    if (mpVal.IsNull || string.IsNullOrEmpty(mpVal.StrVal)) st.motion = null;
                    else st.motion = AssetDatabase.LoadAssetAtPath<Motion>(mpVal.StrVal!.Replace('\\', '/'));
                }
                if (spec.TryGet("position", out var pv) && !pv.IsNull)
                {
                    var newPos = ParseBinVec3(pv, "position");
                    var arr = sm.states;
                    for (int i = 0; i < arr.Length; i++)
                    {
                        if (ReferenceEquals(arr[i].state, st))
                        {
                            var cs = arr[i];
                            cs.position = newPos;
                            arr[i] = cs;
                            sm.states = arr;
                            break;
                        }
                    }
                }
                if (spec.GetBool("setDefault") == true) sm.defaultState = st;
                break;
            }
            case "remove_state":
            {
                if (sm == null) throw new GuiOpError("invalid_operation", "Layer has no StateMachine.");
                var st = FindState(spec.GetStr("name")) ?? throw new GuiOpError("not_found", "State not found.");
                sm.RemoveState(st);
                break;
            }
            case "set_default_state":
            {
                if (sm == null) throw new GuiOpError("invalid_operation", "Layer has no StateMachine.");
                var st = FindState(spec.GetStr("name")) ?? throw new GuiOpError("not_found", "State not found.");
                sm.defaultState = st;
                break;
            }
            case "add_transition":
            {
                if (sm == null) throw new GuiOpError("invalid_operation", "Layer has no StateMachine.");
                string from = spec.GetStr("from") ?? "";
                string to = spec.GetStr("to") ?? "";
                bool toExit = string.Equals(to, "Exit", StringComparison.OrdinalIgnoreCase);
                AnimatorState? dst = toExit ? null : FindState(to);
                AnimatorTransitionBase tr;
                if (string.Equals(from, "AnyState", StringComparison.OrdinalIgnoreCase))
                {
                    tr = dst != null ? sm.AddAnyStateTransition(dst) : throw new GuiOpError("not_found", $"Destination state '{to}' not found.");
                }
                else if (string.Equals(from, "Entry", StringComparison.OrdinalIgnoreCase))
                {
                    tr = dst != null ? sm.AddEntryTransition(dst) : throw new GuiOpError("not_found", $"Destination state '{to}' not found.");
                }
                else
                {
                    var src = FindState(from) ?? throw new GuiOpError("not_found", $"Source state '{from}' not found.");
                    tr = toExit ? src.AddExitTransition() : (dst != null ? src.AddTransition(dst) : throw new GuiOpError("not_found", $"Destination state '{to}' not found."));
                }
                if (tr is AnimatorStateTransition ast)
                {
                    if (spec.GetBool("hasExitTime") is bool het) ast.hasExitTime = het;
                    if (spec.GetFloat("exitTime") is float et) ast.exitTime = et;
                    if (spec.GetFloat("duration") is float dur) ast.duration = dur;
                    if (spec.GetBool("hasFixedDuration") is bool hfd) ast.hasFixedDuration = hfd;
                    if (spec.GetFloat("offset") is float off) ast.offset = off;
                }
                if (spec.GetArr("conditions") is { } conds)
                {
                    foreach (var c in conds)
                    {
                        string pName = c.GetStr("parameter") ?? "";
                        var mode = ParseBinEnum<AnimatorConditionMode>(c.TryGet("mode", out var mv) ? mv : null) ?? AnimatorConditionMode.If;
                        float thresh = c.GetFloat("threshold") ?? 0f;
                        tr.AddCondition(mode, thresh, pName);
                    }
                }
                break;
            }
            case "remove_transition":
            {
                if (sm == null) throw new GuiOpError("invalid_operation", "Layer has no StateMachine.");
                string from = spec.GetStr("from") ?? "";
                int index = spec.GetInt("index") ?? -1;
                if (string.Equals(from, "AnyState", StringComparison.OrdinalIgnoreCase))
                {
                    var list = sm.anyStateTransitions;
                    if (index >= 0 && index < list.Length) sm.RemoveAnyStateTransition(list[index]);
                }
                else if (string.Equals(from, "Entry", StringComparison.OrdinalIgnoreCase))
                {
                    var list = sm.entryTransitions;
                    if (index >= 0 && index < list.Length) sm.RemoveEntryTransition(list[index]);
                }
                else
                {
                    var src = FindState(from);
                    if (src != null)
                    {
                        var list = src.transitions;
                        if (index >= 0 && index < list.Length) src.RemoveTransition(list[index]);
                    }
                }
                break;
            }
            default:
                throw new GuiOpError("invalid_argument", $"Unknown AnimatorController edit op '{op}'.");
        }

        EditorUtility.SetDirty(ctrl);
        AssetDatabase.SaveAssets();
        return BuildAnimatorControllerBinVal(ctrl, path);
    }
}
