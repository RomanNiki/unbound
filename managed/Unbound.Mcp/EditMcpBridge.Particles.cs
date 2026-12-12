using System;
using System.Collections.Generic;
using System.Globalization;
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
        // ── Section 15: ParticleSystem Authoring & Edit-Mode Preview ──────────────────────────

        static readonly string[] s_BuiltinParticleMaterialNames =
        {
            "Default-ParticleSystem.mat",
            "Default-Particle.mat",
            "Default-Material.mat",
            "Sprites-Default.mat",
            "Default-Diffuse.mat",
        };

        static ParticleSystem RequireParticleSystem(JsonElement args, string paramName = "id")
        {
            string handle = RequireString(args, paramName);
            var obj = RequireObject(handle, paramName);
            if (obj is ParticleSystem ps) return ps;
            if (obj is GameObject go)
            {
                return go.GetComponent<ParticleSystem>()
                    ?? throw new McpError("not_found", $"GameObject '{go.name}' does not have a ParticleSystem component.");
            }
            if (obj is ParticleSystemRenderer psr && psr.gameObject != null)
            {
                return psr.gameObject.GetComponent<ParticleSystem>()
                    ?? throw new McpError("not_found", $"GameObject '{psr.gameObject.name}' does not have a ParticleSystem component.");
            }
            throw new McpError("type_mismatch", $"Handle '{handle}' resolved to {obj.GetType().Name}, expected a ParticleSystem or GameObject with a ParticleSystem.");
        }

        static JsonNode HandleParticleSystemGet(JsonElement args)
        {
            var ps = RequireParticleSystem(args);
            return BuildParticleSystemJson(ps);
        }

        static JsonNode HandleParticleSystemSet(JsonElement args)
        {
            var ps = RequireParticleSystem(args);
            var renderer = ps.gameObject != null ? ps.gameObject.GetComponent<ParticleSystemRenderer>() : null;

            // Validate and parse every module patch up front so invalid arguments never leave partial mutations.
            var mainPatch = TryProp(args, "main", out var mainEl) && mainEl.ValueKind != JsonValueKind.Null
                ? ParseMainPatch(RequireObjectArg(mainEl, "main")) : null;
            var emissionPatch = TryProp(args, "emission", out var emEl) && emEl.ValueKind != JsonValueKind.Null
                ? ParseEmissionPatch(RequireObjectArg(emEl, "emission")) : null;
            var shapePatch = TryProp(args, "shape", out var shEl) && shEl.ValueKind != JsonValueKind.Null
                ? ParseShapePatch(RequireObjectArg(shEl, "shape")) : null;
            var colorPatch = TryProp(args, "colorOverLifetime", out var colEl) && colEl.ValueKind != JsonValueKind.Null
                ? ParseColorOverLifetimePatch(RequireObjectArg(colEl, "colorOverLifetime")) : null;
            var sizePatch = TryProp(args, "sizeOverLifetime", out var szEl) && szEl.ValueKind != JsonValueKind.Null
                ? ParseSizeOverLifetimePatch(RequireObjectArg(szEl, "sizeOverLifetime")) : null;
            var rendererPatch = TryProp(args, "renderer", out var renEl) && renEl.ValueKind != JsonValueKind.Null
                ? ParseRendererPatch(RequireObjectArg(renEl, "renderer")) : null;

            if (mainPatch == null && emissionPatch == null && shapePatch == null
                && colorPatch == null && sizePatch == null && rendererPatch == null)
            {
                throw new McpError(
                    "invalid_argument",
                    "particle_system_set requires at least one module object: main, emission, shape, colorOverLifetime, sizeOverLifetime, or renderer.");
            }

            if (rendererPatch != null && renderer == null)
            {
                throw new McpError(
                    "not_found",
                    $"GameObject '{ps.gameObject?.name}' has no ParticleSystemRenderer component.");
            }

            if (EditorSession.IsPlaying && mainPatch?.Duration != null && (ps.isPlaying || ps.m_Count > 0))
            {
                throw new McpError(
                    "invalid_operation",
                    "Cannot change main.duration while ParticleSystem is playing or has active particles in Play mode. Stop and clear the system first.");
            }

            var before = CaptureParticleSystemSnapshot(ps, renderer);

            ApplyParticlePatches(ps, renderer, mainPatch, emissionPatch, shapePatch, colorPatch, sizePatch, rendererPatch);

            var after = CaptureParticleSystemSnapshot(ps, renderer);

            if (!EditorSession.IsPlaying)
            {
                int undoGroup = BeginToolUndo(args, "ParticleSystem Set");
                string undoLabel = EffectiveUndoName(args, "ParticleSystem Set");
                var targetPs = ps;
                var targetRenderer = renderer;
                Undo.RegisterOperation(
                    undoLabel,
                    () =>
                    {
                        if (targetPs != null && !targetPs.m_Destroyed)
                        {
                            RestoreParticleSystemSnapshot(targetPs, targetRenderer, before);
                            MarkObjectSceneDirty(targetPs);
                        }
                    },
                    () =>
                    {
                        if (targetPs != null && !targetPs.m_Destroyed)
                        {
                            RestoreParticleSystemSnapshot(targetPs, targetRenderer, after);
                            MarkObjectSceneDirty(targetPs);
                        }
                    });
                EndToolUndo(undoGroup);
                MarkObjectSceneDirty(ps);
                if (renderer != null) EditorUtility.SetDirty(renderer);
            }

            return BuildParticleSystemJson(ps);
        }

        static JsonNode HandleParticleSystemPreview(JsonElement args)
        {
            var ps = RequireParticleSystem(args);
            bool clear = GetBool(args, "clear") ?? false;
            bool withChildren = GetBool(args, "withChildren") ?? true;
            bool restart = GetBool(args, "restart") ?? true;
            bool fixedTimeStep = GetBool(args, "fixedTimeStep") ?? true;
            float time = GetFloat(args, "time") ?? 0.5f;
            if (time < 0f)
                throw new McpError("invalid_argument", "Parameter 'time' must be >= 0.");

            if (clear)
            {
                ps.Stop(withChildren, ParticleSystemStopBehavior.StopEmittingAndClear);
                ps.time = 0f;
                if (withChildren && ps.gameObject != null)
                {
                    foreach (var child in ps.gameObject.GetComponentsInChildren<ParticleSystem>(includeInactive: true))
                        if (child != null && !child.m_Destroyed) child.time = 0f;
                }
            }
            else
            {
                ps.Simulate(time, withChildren, restart, fixedTimeStep);
            }

            var renderer = ps.gameObject != null ? ps.gameObject.GetComponent<ParticleSystemRenderer>() : null;
            JsonObject boundsNode = null;
            if (renderer != null && !renderer.m_Destroyed)
            {
                var b = renderer.bounds;
                boundsNode = ToJson(b);
            }

            return new JsonObject
            {
                ["id"] = MakeHandle(ps),
                ["gameObjectId"] = MakeHandle(ps.gameObject),
                ["name"] = ps.gameObject != null ? ps.gameObject.name : ps.name,
                ["cleared"] = clear,
                ["simulatedTime"] = clear ? 0f : SafeFiniteFloat(time),
                ["withChildren"] = withChildren,
                ["restart"] = restart,
                ["fixedTimeStep"] = fixedTimeStep,
                ["particleCount"] = ps.particleCount,
                ["time"] = SafeFiniteFloat(ps.time),
                ["isPlaying"] = ps.isPlaying,
                ["isPaused"] = ps.isPaused,
                ["isEmitting"] = ps.isEmitting,
                ["isStopped"] = ps.isStopped,
                ["bounds"] = boundsNode,
            };
        }

        // ── Serialization to MCP JSON ─────────────────────────────────────────────────────────

        static JsonObject BuildParticleSystemJson(ParticleSystem ps)
        {
            var main = ps.main;
            var emission = ps.emission;
            var shape = ps.shape;
            var col = ps.colorOverLifetime;
            var size = ps.sizeOverLifetime;
            var renderer = ps.gameObject != null ? ps.gameObject.GetComponent<ParticleSystemRenderer>() : null;

            var burstsArr = new JsonArray();
            int burstCount = emission.burstCount;
            if (burstCount > 0)
            {
                var bursts = new ParticleSystem.Burst[burstCount];
                emission.GetBursts(bursts);
                for (int i = 0; i < bursts.Length; i++)
                {
                    var b = bursts[i];
                    var bCount = b.count;
                    short minC = bCount.mode == ParticleSystemCurveMode.Constant ? b.maxCount : b.minCount;
                    burstsArr.Add(new JsonObject
                    {
                        ["time"] = SafeFiniteFloat(b.time),
                        ["count"] = MinMaxCurveToJson(bCount),
                        ["minCount"] = minC,
                        ["maxCount"] = b.maxCount,
                        ["cycleCount"] = b.cycleCount,
                        ["repeatInterval"] = SafeFiniteFloat(b.repeatInterval),
                        ["probability"] = SafeFiniteFloat(b.probability),
                    });
                }
            }

            var mainObj = new JsonObject
            {
                ["duration"] = SafeFiniteFloat(main.duration),
                ["loop"] = main.loop,
                ["prewarm"] = main.prewarm,
                ["startDelay"] = MinMaxCurveToJson(main.startDelay),
                ["startLifetime"] = MinMaxCurveToJson(main.startLifetime),
                ["startSpeed"] = MinMaxCurveToJson(main.startSpeed),
                ["startSize3D"] = main.startSize3D,
                ["startSize"] = MinMaxCurveToJson(main.startSize),
                ["startColor"] = MinMaxGradientToJson(main.startColor),
                ["gravityModifier"] = MinMaxCurveToJson(main.gravityModifier),
                ["simulationSpace"] = main.simulationSpace.ToString(),
                ["simulationSpeed"] = SafeFiniteFloat(main.simulationSpeed),
                ["scalingMode"] = main.scalingMode.ToString(),
                ["playOnAwake"] = main.playOnAwake,
                ["maxParticles"] = main.maxParticles,
                ["stopAction"] = main.stopAction.ToString(),
            };
            if (main.startSize3D)
            {
                mainObj["startSizeX"] = MinMaxCurveToJson(main.startSizeX);
                mainObj["startSizeY"] = MinMaxCurveToJson(main.startSizeY);
                mainObj["startSizeZ"] = MinMaxCurveToJson(main.startSizeZ);
            }

            var emissionObj = new JsonObject
            {
                ["enabled"] = emission.enabled,
                ["rateOverTime"] = MinMaxCurveToJson(emission.rateOverTime),
                ["rateOverDistance"] = MinMaxCurveToJson(emission.rateOverDistance),
                ["bursts"] = burstsArr,
            };

            var shapeObj = new JsonObject
            {
                ["enabled"] = shape.enabled,
                ["shapeType"] = shape.shapeType.ToString(),
                ["radius"] = SafeFiniteFloat(shape.radius),
                ["radiusThickness"] = SafeFiniteFloat(shape.radiusThickness),
                ["angle"] = SafeFiniteFloat(shape.angle),
                ["length"] = SafeFiniteFloat(shape.length),
                ["arc"] = SafeFiniteFloat(shape.arc),
                ["donutRadius"] = SafeFiniteFloat(shape.donutRadius),
                ["boxThickness"] = ToJson(shape.boxThickness),
                ["position"] = ToJson(shape.position),
                ["rotation"] = ToJson(shape.rotation),
                ["scale"] = ToJson(shape.scale),
                ["alignToDirection"] = shape.alignToDirection,
                ["randomDirectionAmount"] = SafeFiniteFloat(shape.randomDirectionAmount),
                ["sphericalDirectionAmount"] = SafeFiniteFloat(shape.sphericalDirectionAmount),
                ["randomPositionAmount"] = SafeFiniteFloat(shape.randomPositionAmount),
            };

            var colGradient = col.color;
            var colorOverLifetimeObj = new JsonObject
            {
                ["enabled"] = col.enabled,
                ["color"] = MinMaxGradientToJson(colGradient),
                ["gradient"] = colGradient.mode == ParticleSystemGradientMode.Gradient || colGradient.mode == ParticleSystemGradientMode.RandomColor
                    ? GradientToJson(colGradient.gradientMax)
                    : null,
            };

            var sizeCurve = size.size;
            var sizeOverLifetimeObj = new JsonObject
            {
                ["enabled"] = size.enabled,
                ["separateAxes"] = size.separateAxes,
                ["size"] = MinMaxCurveToJson(sizeCurve),
                ["curve"] = sizeCurve.mode == ParticleSystemCurveMode.Curve ? AnimationCurveToJson(sizeCurve.curveMax) : null,
            };
            if (size.separateAxes)
            {
                sizeOverLifetimeObj["x"] = MinMaxCurveToJson(size.x);
                sizeOverLifetimeObj["y"] = MinMaxCurveToJson(size.y);
                sizeOverLifetimeObj["z"] = MinMaxCurveToJson(size.z);
            }

            JsonObject rendererObj = null;
            if (renderer != null && !renderer.m_Destroyed)
            {
                rendererObj = new JsonObject
                {
                    ["id"] = MakeHandle(renderer),
                    ["enabled"] = renderer.enabled,
                    ["renderMode"] = renderer.renderMode.ToString(),
                    ["material"] = ObjectAssetSummary(renderer.sharedMaterial),
                    ["trailMaterial"] = ObjectAssetSummary(renderer.trailMaterial),
                    ["sortingOrder"] = renderer.sortingOrder,
                    ["sortingLayerName"] = renderer.sortingLayerName ?? "Default",
                    ["sortingLayerID"] = renderer.sortingLayerID,
                    ["sortMode"] = renderer.sortMode.ToString(),
                    ["alignment"] = renderer.alignment.ToString(),
                    ["minParticleSize"] = SafeFiniteFloat(renderer.minParticleSize),
                    ["maxParticleSize"] = SafeFiniteFloat(renderer.maxParticleSize),
                    ["lengthScale"] = SafeFiniteFloat(renderer.lengthScale),
                    ["velocityScale"] = SafeFiniteFloat(renderer.velocityScale),
                    ["mesh"] = ObjectAssetSummary(renderer.mesh),
                };
            }

            return new JsonObject
            {
                ["id"] = MakeHandle(ps),
                ["gameObjectId"] = MakeHandle(ps.gameObject),
                ["name"] = ps.gameObject != null ? ps.gameObject.name : ps.name,
                ["rendererId"] = renderer != null && !renderer.m_Destroyed ? MakeHandle(renderer) : null,
                ["state"] = new JsonObject
                {
                    ["isPlaying"] = ps.isPlaying,
                    ["isPaused"] = ps.isPaused,
                    ["isEmitting"] = ps.isEmitting,
                    ["isStopped"] = ps.isStopped,
                    ["particleCount"] = ps.particleCount,
                    ["time"] = SafeFiniteFloat(ps.time),
                },
                ["main"] = mainObj,
                ["emission"] = emissionObj,
                ["shape"] = shapeObj,
                ["colorOverLifetime"] = colorOverLifetimeObj,
                ["sizeOverLifetime"] = sizeOverLifetimeObj,
                ["renderer"] = rendererObj,
            };
        }

        static JsonObject ObjectAssetSummary(Object obj)
        {
            if (obj == null || obj.m_Destroyed) return null;
            string path = AssetDatabase.GetAssetPath(obj);
            string guid = !string.IsNullOrEmpty(path) ? AssetDatabase.AssetPathToGUID(path) : null;
            return new JsonObject
            {
                ["name"] = obj.name ?? "",
                ["assetPath"] = string.IsNullOrEmpty(path) ? null : path,
                ["guid"] = string.IsNullOrEmpty(guid) ? null : guid,
            };
        }

        static JsonObject MinMaxCurveToJson(ParticleSystem.MinMaxCurve c)
        {
            var obj = new JsonObject
            {
                ["mode"] = c.mode.ToString(),
            };
            switch (c.mode)
            {
                case ParticleSystemCurveMode.Constant:
                    obj["constant"] = SafeFiniteFloat(c.constant);
                    break;
                case ParticleSystemCurveMode.TwoConstants:
                    obj["constantMin"] = SafeFiniteFloat(c.constantMin);
                    obj["constantMax"] = SafeFiniteFloat(c.constantMax);
                    break;
                case ParticleSystemCurveMode.Curve:
                    obj["curveMultiplier"] = SafeFiniteFloat(c.curveMultiplier);
                    obj["curve"] = AnimationCurveToJson(c.curveMax);
                    break;
                case ParticleSystemCurveMode.TwoCurves:
                    obj["curveMultiplier"] = SafeFiniteFloat(c.curveMultiplier);
                    obj["curveMin"] = AnimationCurveToJson(c.curveMin);
                    obj["curveMax"] = AnimationCurveToJson(c.curveMax);
                    break;
            }
            return obj;
        }

        static JsonObject AnimationCurveToJson(AnimationCurve curve)
        {
            var keysArr = new JsonArray();
            if (curve != null)
            {
                var keys = curve.keys;
                for (int i = 0; i < keys.Length; i++)
                {
                    var k = keys[i];
                    keysArr.Add(new JsonObject
                    {
                        ["time"] = SafeFiniteFloat(k.time),
                        ["value"] = SafeFiniteFloat(k.value),
                        ["inTangent"] = SafeFiniteFloat(k.inTangent),
                        ["outTangent"] = SafeFiniteFloat(k.outTangent),
                    });
                }
            }
            return new JsonObject
            {
                ["keys"] = keysArr,
                ["preWrapMode"] = (curve?.preWrapMode ?? WrapMode.ClampForever).ToString(),
                ["postWrapMode"] = (curve?.postWrapMode ?? WrapMode.ClampForever).ToString(),
            };
        }

        static JsonObject MinMaxGradientToJson(ParticleSystem.MinMaxGradient g)
        {
            var obj = new JsonObject
            {
                ["mode"] = g.mode.ToString(),
            };
            switch (g.mode)
            {
                case ParticleSystemGradientMode.Color:
                    obj["color"] = ToJson(g.color);
                    break;
                case ParticleSystemGradientMode.TwoColors:
                    obj["colorMin"] = ToJson(g.colorMin);
                    obj["colorMax"] = ToJson(g.colorMax);
                    break;
                case ParticleSystemGradientMode.Gradient:
                case ParticleSystemGradientMode.RandomColor:
                    obj["gradient"] = GradientToJson(g.gradientMax);
                    break;
                case ParticleSystemGradientMode.TwoGradients:
                    obj["gradientMin"] = GradientToJson(g.gradientMin);
                    obj["gradientMax"] = GradientToJson(g.gradientMax);
                    break;
            }
            return obj;
        }

        static JsonObject GradientToJson(Gradient g)
        {
            var colorKeys = new JsonArray();
            var alphaKeys = new JsonArray();
            if (g != null)
            {
                foreach (var ck in g.colorKeys)
                {
                    colorKeys.Add(new JsonObject
                    {
                        ["color"] = ToJson(ck.color),
                        ["time"] = SafeFiniteFloat(ck.time),
                    });
                }
                foreach (var ak in g.alphaKeys)
                {
                    alphaKeys.Add(new JsonObject
                    {
                        ["alpha"] = SafeFiniteFloat(ak.alpha),
                        ["time"] = SafeFiniteFloat(ak.time),
                    });
                }
            }
            return new JsonObject
            {
                ["mode"] = (g?.mode ?? GradientMode.Blend).ToString(),
                ["colorKeys"] = colorKeys,
                ["alphaKeys"] = alphaKeys,
            };
        }

        // ── Argument Parsing & Validation ─────────────────────────────────────────────────────

        static JsonElement RequireObjectArg(JsonElement el, string name)
        {
            if (el.ValueKind != JsonValueKind.Object)
                throw new McpError("type_mismatch", $"Parameter '{name}' must be a JSON object.");
            return el;
        }

        static ParticleSystem.MinMaxCurve ParseMinMaxCurve(JsonElement el, string label)
        {
            if (el.ValueKind == JsonValueKind.Number)
                return new ParticleSystem.MinMaxCurve(ReadFloat(el, label));

            if (el.ValueKind == JsonValueKind.Array)
            {
                int len = el.GetArrayLength();
                if (len == 2 && el[0].ValueKind == JsonValueKind.Number && el[1].ValueKind == JsonValueKind.Number)
                    return new ParticleSystem.MinMaxCurve(ReadFloat(el[0], label), ReadFloat(el[1], label));
                if (len > 0 && el[0].ValueKind == JsonValueKind.Object)
                    return new ParticleSystem.MinMaxCurve(1f, ParseAnimationCurveKeys(el, label));
                throw new McpError("type_mismatch", $"'{label}' array must be [min, max] numbers or an array of keyframe objects [{{time, value}}].");
            }

            if (el.ValueKind == JsonValueKind.Object)
            {
                if (TryProp(el, "mode", out var modeEl) && modeEl.ValueKind != JsonValueKind.Null)
                {
                    var mode = ParseEnumArg<ParticleSystemCurveMode>(modeEl, label + ".mode");
                    switch (mode)
                    {
                        case ParticleSystemCurveMode.Constant:
                        {
                            float v = GetFloat(el, "constant") ?? GetFloat(el, "constantMax") ?? GetFloat(el, "value")
                                ?? throw new McpError("invalid_argument", $"'{label}' with mode 'Constant' requires numeric 'constant'.");
                            return new ParticleSystem.MinMaxCurve(v);
                        }
                        case ParticleSystemCurveMode.TwoConstants:
                        {
                            float min = GetFloat(el, "constantMin") ?? GetFloat(el, "min")
                                ?? throw new McpError("invalid_argument", $"'{label}' with mode 'TwoConstants' requires 'constantMin' (or 'min').");
                            float max = GetFloat(el, "constantMax") ?? GetFloat(el, "max")
                                ?? throw new McpError("invalid_argument", $"'{label}' with mode 'TwoConstants' requires 'constantMax' (or 'max').");
                            return new ParticleSystem.MinMaxCurve(min, max);
                        }
                        case ParticleSystemCurveMode.Curve:
                        {
                            float mult = GetFloat(el, "curveMultiplier") ?? GetFloat(el, "multiplier") ?? 1f;
                            AnimationCurve c;
                            if (TryProp(el, "curve", out var cEl) && cEl.ValueKind != JsonValueKind.Null)
                                c = ParseAnimationCurveArg(cEl, label + ".curve");
                            else if (TryProp(el, "curveMax", out var cMaxEl) && cMaxEl.ValueKind != JsonValueKind.Null)
                                c = ParseAnimationCurveArg(cMaxEl, label + ".curveMax");
                            else if (TryProp(el, "keys", out var keysEl) && keysEl.ValueKind != JsonValueKind.Null)
                                c = ParseAnimationCurveArg(el, label);
                            else
                                throw new McpError("invalid_argument", $"'{label}' with mode 'Curve' requires 'curve' or 'keys'.");
                            return new ParticleSystem.MinMaxCurve(mult, c);
                        }
                        case ParticleSystemCurveMode.TwoCurves:
                        {
                            float mult = GetFloat(el, "curveMultiplier") ?? GetFloat(el, "multiplier") ?? 1f;
                            if (!TryProp(el, "curveMin", out var minEl) || minEl.ValueKind == JsonValueKind.Null)
                                throw new McpError("invalid_argument", $"'{label}' with mode 'TwoCurves' requires 'curveMin'.");
                            if (!TryProp(el, "curveMax", out var maxEl) || maxEl.ValueKind == JsonValueKind.Null)
                                throw new McpError("invalid_argument", $"'{label}' with mode 'TwoCurves' requires 'curveMax'.");
                            return new ParticleSystem.MinMaxCurve(
                                mult,
                                ParseAnimationCurveArg(minEl, label + ".curveMin"),
                                ParseAnimationCurveArg(maxEl, label + ".curveMax"));
                        }
                    }
                }

                if (TryProp(el, "keys", out var kEl) && kEl.ValueKind != JsonValueKind.Null)
                {
                    float mult = GetFloat(el, "curveMultiplier") ?? GetFloat(el, "multiplier") ?? 1f;
                    return new ParticleSystem.MinMaxCurve(mult, ParseAnimationCurveArg(el, label));
                }
                if (TryProp(el, "curve", out var innerCurve) && innerCurve.ValueKind != JsonValueKind.Null)
                {
                    float mult = GetFloat(el, "curveMultiplier") ?? GetFloat(el, "multiplier") ?? 1f;
                    return new ParticleSystem.MinMaxCurve(mult, ParseAnimationCurveArg(innerCurve, label + ".curve"));
                }
                if ((HasProp(el, "constantMin") || HasProp(el, "min")) && (HasProp(el, "constantMax") || HasProp(el, "max")))
                {
                    float min = GetFloat(el, "constantMin") ?? GetFloat(el, "min") ?? 0f;
                    float max = GetFloat(el, "constantMax") ?? GetFloat(el, "max") ?? 0f;
                    return new ParticleSystem.MinMaxCurve(min, max);
                }
                if (GetFloat(el, "constant") is float cVal)
                    return new ParticleSystem.MinMaxCurve(cVal);
            }

            throw new McpError("type_mismatch", $"'{label}' must be a number, [min, max], keyframe array, or MinMaxCurve object.");
        }

        static AnimationCurve ParseAnimationCurveArg(JsonElement el, string label)
        {
            if (el.ValueKind == JsonValueKind.Array)
                return ParseAnimationCurveKeys(el, label);
            if (el.ValueKind == JsonValueKind.Object)
            {
                if (!TryProp(el, "keys", out var keysEl) || keysEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("invalid_argument", $"AnimationCurve '{label}' object must contain a 'keys' array.");
                var curve = ParseAnimationCurveKeys(keysEl, label + ".keys");
                if (TryProp(el, "preWrapMode", out var preEl) && preEl.ValueKind != JsonValueKind.Null)
                    curve.preWrapMode = ParseEnumArg<WrapMode>(preEl, label + ".preWrapMode");
                if (TryProp(el, "postWrapMode", out var postEl) && postEl.ValueKind != JsonValueKind.Null)
                    curve.postWrapMode = ParseEnumArg<WrapMode>(postEl, label + ".postWrapMode");
                return curve;
            }
            throw new McpError("type_mismatch", $"AnimationCurve '{label}' must be a keyframe array or {{keys: [...]}}.");
        }

        static AnimationCurve ParseAnimationCurveKeys(JsonElement arr, string label)
        {
            if (arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
                throw new McpError("invalid_argument", $"Curve '{label}' must contain at least one keyframe.");
            var keys = new Keyframe[arr.GetArrayLength()];
            for (int i = 0; i < keys.Length; i++)
            {
                var kEl = arr[i];
                if (kEl.ValueKind != JsonValueKind.Object)
                    throw new McpError("type_mismatch", $"Keyframe {i} in '{label}' must be an object {{time, value, inTangent?, outTangent?}}.");
                float t = GetFloat(kEl, "time") ?? throw new McpError("invalid_argument", $"Keyframe {i} in '{label}' is missing 'time'.");
                float v = GetFloat(kEl, "value") ?? throw new McpError("invalid_argument", $"Keyframe {i} in '{label}' is missing 'value'.");
                float inT = GetFloat(kEl, "inTangent") ?? 0f;
                float outT = GetFloat(kEl, "outTangent") ?? 0f;
                keys[i] = new Keyframe(t, v, inT, outT);
            }
            return new AnimationCurve(keys);
        }

        static ParticleSystem.MinMaxGradient ParseMinMaxGradient(JsonElement el, string label)
        {
            if (el.ValueKind == JsonValueKind.String || el.ValueKind == JsonValueKind.Array)
                return new ParticleSystem.MinMaxGradient(ParseColor(el, label));

            if (el.ValueKind == JsonValueKind.Object)
            {
                if (TryProp(el, "mode", out var modeEl) && modeEl.ValueKind != JsonValueKind.Null)
                {
                    string modeStr = modeEl.ValueKind == JsonValueKind.String ? (modeEl.GetString() ?? "") : "";
                    // Distinguish GradientMode ("Blend"/"Fixed") on a raw Gradient object from ParticleSystemGradientMode.
                    if (HasProp(el, "colorKeys") && (string.Equals(modeStr, "Blend", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(modeStr, "Fixed", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(modeStr, "PerceptualBlend", StringComparison.OrdinalIgnoreCase)))
                    {
                        return new ParticleSystem.MinMaxGradient(ParseGradientArg(el, label));
                    }

                    var mode = ParseEnumArg<ParticleSystemGradientMode>(modeEl, label + ".mode");
                    switch (mode)
                    {
                        case ParticleSystemGradientMode.Color:
                        {
                            var col = GetColor(el, "color") ?? GetColor(el, "colorMax")
                                ?? throw new McpError("invalid_argument", $"'{label}' with mode 'Color' requires 'color'.");
                            return new ParticleSystem.MinMaxGradient(col);
                        }
                        case ParticleSystemGradientMode.TwoColors:
                        {
                            var min = GetColor(el, "colorMin")
                                ?? throw new McpError("invalid_argument", $"'{label}' with mode 'TwoColors' requires 'colorMin'.");
                            var max = GetColor(el, "colorMax")
                                ?? throw new McpError("invalid_argument", $"'{label}' with mode 'TwoColors' requires 'colorMax'.");
                            return new ParticleSystem.MinMaxGradient(min, max);
                        }
                        case ParticleSystemGradientMode.Gradient:
                        case ParticleSystemGradientMode.RandomColor:
                        {
                            Gradient grad;
                            if (TryProp(el, "gradient", out var gEl) && gEl.ValueKind != JsonValueKind.Null)
                                grad = ParseGradientArg(gEl, label + ".gradient");
                            else if (TryProp(el, "gradientMax", out var gMaxEl) && gMaxEl.ValueKind != JsonValueKind.Null)
                                grad = ParseGradientArg(gMaxEl, label + ".gradientMax");
                            else if (HasProp(el, "colorKeys"))
                                grad = ParseGradientArg(el, label);
                            else
                                throw new McpError("invalid_argument", $"'{label}' with mode '{mode}' requires 'gradient' or 'colorKeys'.");
                            var mmg = new ParticleSystem.MinMaxGradient(grad);
                            mmg.mode = mode;
                            return mmg;
                        }
                        case ParticleSystemGradientMode.TwoGradients:
                        {
                            if (!TryProp(el, "gradientMin", out var minEl) || minEl.ValueKind == JsonValueKind.Null)
                                throw new McpError("invalid_argument", $"'{label}' with mode 'TwoGradients' requires 'gradientMin'.");
                            if (!TryProp(el, "gradientMax", out var maxEl) || maxEl.ValueKind == JsonValueKind.Null)
                                throw new McpError("invalid_argument", $"'{label}' with mode 'TwoGradients' requires 'gradientMax'.");
                            return new ParticleSystem.MinMaxGradient(
                                ParseGradientArg(minEl, label + ".gradientMin"),
                                ParseGradientArg(maxEl, label + ".gradientMax"));
                        }
                    }
                }

                if (HasProp(el, "colorKeys") || HasProp(el, "alphaKeys"))
                    return new ParticleSystem.MinMaxGradient(ParseGradientArg(el, label));
                if (TryProp(el, "gradient", out var rawGrad) && rawGrad.ValueKind != JsonValueKind.Null)
                    return new ParticleSystem.MinMaxGradient(ParseGradientArg(rawGrad, label + ".gradient"));
                if (GetColor(el, "colorMin") is Color cMin && GetColor(el, "colorMax") is Color cMax)
                    return new ParticleSystem.MinMaxGradient(cMin, cMax);
                if (GetColor(el, "color") is Color cOnly)
                    return new ParticleSystem.MinMaxGradient(cOnly);
                if (HasProp(el, "r") || HasProp(el, "g") || HasProp(el, "b"))
                    return new ParticleSystem.MinMaxGradient(ParseColor(el, label));
            }

            throw new McpError("type_mismatch", $"'{label}' must be a color, Gradient ({{colorKeys, alphaKeys?}}), or MinMaxGradient object.");
        }

        static Gradient ParseGradientArg(JsonElement el, string label)
        {
            if (el.ValueKind != JsonValueKind.Object)
                throw new McpError("type_mismatch", $"Gradient '{label}' must be an object with 'colorKeys' and optional 'alphaKeys'.");

            var g = new Gradient();
            if (TryProp(el, "mode", out var modeEl) && modeEl.ValueKind != JsonValueKind.Null)
                g.mode = ParseEnumArg<GradientMode>(modeEl, label + ".mode");

            GradientColorKey[] colorKeys = null;
            List<GradientAlphaKey> derivedAlphas = null;
            if (TryProp(el, "colorKeys", out var ckEl) && ckEl.ValueKind != JsonValueKind.Null)
            {
                if (ckEl.ValueKind != JsonValueKind.Array || ckEl.GetArrayLength() == 0)
                    throw new McpError("invalid_argument", $"'{label}.colorKeys' must be a non-empty array.");
                if (ckEl.GetArrayLength() > 8)
                    throw new McpError("invalid_argument", $"'{label}.colorKeys' supports at most 8 keys (Unity limit).");
                colorKeys = new GradientColorKey[ckEl.GetArrayLength()];
                derivedAlphas = new List<GradientAlphaKey>(colorKeys.Length);
                for (int i = 0; i < colorKeys.Length; i++)
                {
                    var item = ckEl[i];
                    if (item.ValueKind != JsonValueKind.Object)
                        throw new McpError("type_mismatch", $"Color key {i} in '{label}.colorKeys' must be {{color, time}}.");
                    var c = GetColor(item, "color") ?? throw new McpError("invalid_argument", $"Color key {i} in '{label}.colorKeys' is missing 'color'.");
                    float t = GetFloat(item, "time") ?? (colorKeys.Length == 1 ? 0f : (float)i / (colorKeys.Length - 1));
                    colorKeys[i] = new GradientColorKey(c, Mathf.Clamp01(t));
                    derivedAlphas.Add(new GradientAlphaKey(c.a, Mathf.Clamp01(t)));
                }
            }

            GradientAlphaKey[] alphaKeys = null;
            if (TryProp(el, "alphaKeys", out var akEl) && akEl.ValueKind != JsonValueKind.Null)
            {
                if (akEl.ValueKind != JsonValueKind.Array || akEl.GetArrayLength() == 0)
                    throw new McpError("invalid_argument", $"'{label}.alphaKeys' must be a non-empty array.");
                if (akEl.GetArrayLength() > 8)
                    throw new McpError("invalid_argument", $"'{label}.alphaKeys' supports at most 8 keys (Unity limit).");
                alphaKeys = new GradientAlphaKey[akEl.GetArrayLength()];
                for (int i = 0; i < alphaKeys.Length; i++)
                {
                    var item = akEl[i];
                    if (item.ValueKind != JsonValueKind.Object)
                        throw new McpError("type_mismatch", $"Alpha key {i} in '{label}.alphaKeys' must be {{alpha, time}}.");
                    float a = GetFloat(item, "alpha") ?? throw new McpError("invalid_argument", $"Alpha key {i} in '{label}.alphaKeys' is missing 'alpha'.");
                    float t = GetFloat(item, "time") ?? (alphaKeys.Length == 1 ? 0f : (float)i / (alphaKeys.Length - 1));
                    alphaKeys[i] = new GradientAlphaKey(Mathf.Clamp01(a), Mathf.Clamp01(t));
                }
            }

            if (colorKeys == null && alphaKeys == null)
                throw new McpError("invalid_argument", $"Gradient '{label}' must specify 'colorKeys' and/or 'alphaKeys'.");

            colorKeys ??= new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) };
            alphaKeys ??= derivedAlphas != null
                ? derivedAlphas.ToArray()
                : new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(1f, 1f) };

            g.SetKeys(colorKeys, alphaKeys);
            return g;
        }

        static Material ResolveParticleMaterial(JsonElement el, string label)
        {
            if (el.ValueKind == JsonValueKind.Null) return null;
            if (el.ValueKind != JsonValueKind.String)
                throw new McpError("type_mismatch", $"Parameter '{label}' must be a Material asset path string or null.");
            string path = (el.GetString() ?? "").Replace('\\', '/').Trim();
            if (string.IsNullOrEmpty(path)) return null;

            var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
            if (mat != null) return mat;

            foreach (var builtin in s_BuiltinParticleMaterialNames)
            {
                if (string.Equals(path, builtin, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(path, System.IO.Path.GetFileNameWithoutExtension(builtin), StringComparison.OrdinalIgnoreCase))
                {
                    mat = AssetDatabase.GetBuiltinExtraResource<Material>(builtin);
                    if (mat != null) return mat;
                }
            }

            throw new McpError("not_found", $"Material '{path}' for '{label}' could not be loaded.");
        }

        static Mesh ResolveParticleMesh(JsonElement el, string label)
        {
            if (el.ValueKind == JsonValueKind.Null) return null;
            if (el.ValueKind != JsonValueKind.String)
                throw new McpError("type_mismatch", $"Parameter '{label}' must be a Mesh asset path string or null.");
            string path = (el.GetString() ?? "").Replace('\\', '/').Trim();
            if (string.IsNullOrEmpty(path)) return null;

            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            if (mesh != null) return mesh;

            if (Enum.TryParse<PrimitiveType>(path, true, out var prim))
            {
                var primMesh = Primitives.MeshOf(prim);
                if (primMesh != null) return primMesh;
            }

            throw new McpError("not_found", $"Mesh '{path}' for '{label}' could not be loaded.");
        }

        // ── Patch Models ──────────────────────────────────────────────────────────────────────

        sealed class MainPatch
        {
            internal float? Duration;
            internal bool? Loop;
            internal bool? Prewarm;
            internal ParticleSystem.MinMaxCurve? StartDelay;
            internal ParticleSystem.MinMaxCurve? StartLifetime;
            internal ParticleSystem.MinMaxCurve? StartSpeed;
            internal bool? StartSize3D;
            internal ParticleSystem.MinMaxCurve? StartSize;
            internal ParticleSystem.MinMaxCurve? StartSizeX;
            internal ParticleSystem.MinMaxCurve? StartSizeY;
            internal ParticleSystem.MinMaxCurve? StartSizeZ;
            internal ParticleSystem.MinMaxGradient? StartColor;
            internal ParticleSystem.MinMaxCurve? GravityModifier;
            internal int? MaxParticles;
            internal ParticleSystemSimulationSpace? SimulationSpace;
            internal float? SimulationSpeed;
            internal ParticleSystemScalingMode? ScalingMode;
            internal bool? PlayOnAwake;
            internal ParticleSystemStopAction? StopAction;
        }

        sealed class EmissionPatch
        {
            internal bool? Enabled;
            internal ParticleSystem.MinMaxCurve? RateOverTime;
            internal ParticleSystem.MinMaxCurve? RateOverDistance;
            internal ParticleSystem.Burst[] Bursts;
        }

        sealed class ShapePatch
        {
            internal bool? Enabled;
            internal ParticleSystemShapeType? ShapeType;
            internal float? Radius;
            internal float? RadiusThickness;
            internal float? Angle;
            internal float? Length;
            internal float? Arc;
            internal float? DonutRadius;
            internal Vector3? BoxThickness;
            internal Vector3? Position;
            internal Vector3? Rotation;
            internal Vector3? Scale;
            internal bool? AlignToDirection;
            internal float? RandomDirectionAmount;
            internal float? SphericalDirectionAmount;
            internal float? RandomPositionAmount;
        }

        sealed class ColorOverLifetimePatch
        {
            internal bool? Enabled;
            internal ParticleSystem.MinMaxGradient? Color;
        }

        sealed class SizeOverLifetimePatch
        {
            internal bool? Enabled;
            internal bool? SeparateAxes;
            internal ParticleSystem.MinMaxCurve? Size;
            internal ParticleSystem.MinMaxCurve? X;
            internal ParticleSystem.MinMaxCurve? Y;
            internal ParticleSystem.MinMaxCurve? Z;
        }

        sealed class RendererPatch
        {
            internal bool? Enabled;
            internal ParticleSystemRenderMode? RenderMode;
            internal bool SetMaterial;
            internal Material Material;
            internal bool SetTrailMaterial;
            internal Material TrailMaterial;
            internal int? SortingOrder;
            internal string SortingLayerName;
            internal ParticleSystemSortMode? SortMode;
            internal ParticleSystemRenderSpace? Alignment;
            internal float? MinParticleSize;
            internal float? MaxParticleSize;
            internal float? LengthScale;
            internal float? VelocityScale;
            internal bool SetMesh;
            internal Mesh Mesh;
        }

        static MainPatch ParseMainPatch(JsonElement el)
        {
            var p = new MainPatch
            {
                Duration = GetFloat(el, "duration"),
                Loop = GetBool(el, "loop"),
                Prewarm = GetBool(el, "prewarm"),
                StartSize3D = GetBool(el, "startSize3D"),
                MaxParticles = GetInt(el, "maxParticles"),
                SimulationSpeed = GetFloat(el, "simulationSpeed"),
                PlayOnAwake = GetBool(el, "playOnAwake"),
            };
            if (p.Duration.HasValue && p.Duration.Value <= 0f)
                throw new McpError("invalid_argument", "main.duration must be > 0.");
            if (p.MaxParticles.HasValue && p.MaxParticles.Value < 0)
                throw new McpError("invalid_argument", "main.maxParticles must be >= 0.");
            if (p.SimulationSpeed.HasValue && p.SimulationSpeed.Value < 0f)
                throw new McpError("invalid_argument", "main.simulationSpeed must be >= 0.");

            if (TryProp(el, "startDelay", out var sdEl) && sdEl.ValueKind != JsonValueKind.Null)
                p.StartDelay = ParseMinMaxCurve(sdEl, "main.startDelay");
            if (TryProp(el, "startLifetime", out var slEl) && slEl.ValueKind != JsonValueKind.Null)
                p.StartLifetime = ParseMinMaxCurve(slEl, "main.startLifetime");
            if (TryProp(el, "startSpeed", out var ssEl) && ssEl.ValueKind != JsonValueKind.Null)
                p.StartSpeed = ParseMinMaxCurve(ssEl, "main.startSpeed");
            if (TryProp(el, "startSize", out var szEl) && szEl.ValueKind != JsonValueKind.Null)
                p.StartSize = ParseMinMaxCurve(szEl, "main.startSize");
            if (TryProp(el, "startSizeX", out var szxEl) && szxEl.ValueKind != JsonValueKind.Null)
                p.StartSizeX = ParseMinMaxCurve(szxEl, "main.startSizeX");
            if (TryProp(el, "startSizeY", out var szyEl) && szyEl.ValueKind != JsonValueKind.Null)
                p.StartSizeY = ParseMinMaxCurve(szyEl, "main.startSizeY");
            if (TryProp(el, "startSizeZ", out var szzEl) && szzEl.ValueKind != JsonValueKind.Null)
                p.StartSizeZ = ParseMinMaxCurve(szzEl, "main.startSizeZ");
            if (TryProp(el, "startColor", out var scEl) && scEl.ValueKind != JsonValueKind.Null)
                p.StartColor = ParseMinMaxGradient(scEl, "main.startColor");
            if (TryProp(el, "gravityModifier", out var gmEl) && gmEl.ValueKind != JsonValueKind.Null)
                p.GravityModifier = ParseMinMaxCurve(gmEl, "main.gravityModifier");
            if (TryProp(el, "simulationSpace", out var spEl) && spEl.ValueKind != JsonValueKind.Null)
                p.SimulationSpace = ParseEnumArg<ParticleSystemSimulationSpace>(spEl, "main.simulationSpace");
            if (TryProp(el, "scalingMode", out var smEl) && smEl.ValueKind != JsonValueKind.Null)
                p.ScalingMode = ParseEnumArg<ParticleSystemScalingMode>(smEl, "main.scalingMode");
            if (TryProp(el, "stopAction", out var saEl) && saEl.ValueKind != JsonValueKind.Null)
                p.StopAction = ParseEnumArg<ParticleSystemStopAction>(saEl, "main.stopAction");
            return p;
        }

        static EmissionPatch ParseEmissionPatch(JsonElement el)
        {
            var p = new EmissionPatch
            {
                Enabled = GetBool(el, "enabled"),
            };
            if (TryProp(el, "rateOverTime", out var rotEl) && rotEl.ValueKind != JsonValueKind.Null)
                p.RateOverTime = ParseMinMaxCurve(rotEl, "emission.rateOverTime");
            if (TryProp(el, "rateOverDistance", out var rodEl) && rodEl.ValueKind != JsonValueKind.Null)
                p.RateOverDistance = ParseMinMaxCurve(rodEl, "emission.rateOverDistance");
            if (TryProp(el, "bursts", out var bEl) && bEl.ValueKind != JsonValueKind.Null)
            {
                if (bEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "emission.bursts must be an array of burst objects.");
                var list = new ParticleSystem.Burst[bEl.GetArrayLength()];
                for (int i = 0; i < list.Length; i++)
                {
                    var item = bEl[i];
                    if (item.ValueKind != JsonValueKind.Object)
                        throw new McpError("type_mismatch", $"emission.bursts[{i}] must be an object.");
                    float time = GetFloat(item, "time") ?? 0f;
                    if (time < 0f)
                        throw new McpError("invalid_argument", $"emission.bursts[{i}].time must be >= 0.");
                    ParticleSystem.MinMaxCurve countCurve;
                    if (TryProp(item, "count", out var cntEl) && cntEl.ValueKind != JsonValueKind.Null)
                    {
                        countCurve = ParseMinMaxCurve(cntEl, $"emission.bursts[{i}].count");
                    }
                    else if (GetInt(item, "minCount") is int minC && GetInt(item, "maxCount") is int maxC)
                    {
                        if (minC < 0 || maxC < 0)
                            throw new McpError("invalid_argument", $"emission.bursts[{i}] counts must be >= 0.");
                        countCurve = new ParticleSystem.MinMaxCurve(minC, maxC);
                    }
                    else if (GetInt(item, "maxCount") is int onlyMax)
                    {
                        if (onlyMax < 0)
                            throw new McpError("invalid_argument", $"emission.bursts[{i}].maxCount must be >= 0.");
                        countCurve = new ParticleSystem.MinMaxCurve(onlyMax);
                    }
                    else
                    {
                        throw new McpError("invalid_argument", $"emission.bursts[{i}] requires 'count' (or 'minCount'/'maxCount').");
                    }

                    int cycleCount = GetInt(item, "cycleCount") ?? 1;
                    if (cycleCount < 0)
                        throw new McpError("invalid_argument", $"emission.bursts[{i}].cycleCount must be >= 0 (0 = infinite).");
                    float repeatInterval = GetFloat(item, "repeatInterval") ?? 0.01f;
                    if (repeatInterval < 0f)
                        throw new McpError("invalid_argument", $"emission.bursts[{i}].repeatInterval must be >= 0.");
                    float probability = GetFloat(item, "probability") ?? 1f;
                    if (probability < 0f || probability > 1f)
                        throw new McpError("invalid_argument", $"emission.bursts[{i}].probability must be between 0 and 1.");

                    var burst = new ParticleSystem.Burst(time, countCurve, cycleCount, repeatInterval)
                    {
                        probability = probability,
                    };
                    list[i] = burst;
                }
                p.Bursts = list;
            }
            return p;
        }

        static ShapePatch ParseShapePatch(JsonElement el)
        {
            var p = new ShapePatch
            {
                Enabled = GetBool(el, "enabled"),
                Radius = GetFloat(el, "radius"),
                RadiusThickness = GetFloat(el, "radiusThickness"),
                Angle = GetFloat(el, "angle"),
                Length = GetFloat(el, "length"),
                Arc = GetFloat(el, "arc"),
                DonutRadius = GetFloat(el, "donutRadius"),
                BoxThickness = GetVector3(el, "boxThickness"),
                Position = GetVector3(el, "position"),
                Rotation = GetVector3(el, "rotation"),
                Scale = GetVector3(el, "scale"),
                AlignToDirection = GetBool(el, "alignToDirection"),
                RandomDirectionAmount = GetFloat(el, "randomDirectionAmount"),
                SphericalDirectionAmount = GetFloat(el, "sphericalDirectionAmount"),
                RandomPositionAmount = GetFloat(el, "randomPositionAmount"),
            };
            if (TryProp(el, "shapeType", out var stEl) && stEl.ValueKind != JsonValueKind.Null)
                p.ShapeType = ParseEnumArg<ParticleSystemShapeType>(stEl, "shape.shapeType");
            if (p.Radius.HasValue && p.Radius.Value < 0f)
                throw new McpError("invalid_argument", "shape.radius must be >= 0.");
            if (p.RadiusThickness.HasValue && (p.RadiusThickness.Value < 0f || p.RadiusThickness.Value > 1f))
                throw new McpError("invalid_argument", "shape.radiusThickness must be between 0 and 1.");
            if (p.Angle.HasValue && (p.Angle.Value < 0f || p.Angle.Value > 90f))
                throw new McpError("invalid_argument", "shape.angle must be between 0 and 90.");
            if (p.Length.HasValue && p.Length.Value < 0f)
                throw new McpError("invalid_argument", "shape.length must be >= 0.");
            return p;
        }

        static ColorOverLifetimePatch ParseColorOverLifetimePatch(JsonElement el)
        {
            var p = new ColorOverLifetimePatch
            {
                Enabled = GetBool(el, "enabled"),
            };
            if (TryProp(el, "gradient", out var gEl) && gEl.ValueKind != JsonValueKind.Null)
                p.Color = ParseMinMaxGradient(gEl, "colorOverLifetime.gradient");
            else if (TryProp(el, "color", out var cEl) && cEl.ValueKind != JsonValueKind.Null)
                p.Color = ParseMinMaxGradient(cEl, "colorOverLifetime.color");
            return p;
        }

        static SizeOverLifetimePatch ParseSizeOverLifetimePatch(JsonElement el)
        {
            var p = new SizeOverLifetimePatch
            {
                Enabled = GetBool(el, "enabled"),
                SeparateAxes = GetBool(el, "separateAxes"),
            };
            if (TryProp(el, "curve", out var cEl) && cEl.ValueKind != JsonValueKind.Null)
                p.Size = ParseMinMaxCurve(cEl, "sizeOverLifetime.curve");
            else if (TryProp(el, "size", out var sEl) && sEl.ValueKind != JsonValueKind.Null)
                p.Size = ParseMinMaxCurve(sEl, "sizeOverLifetime.size");
            if (TryProp(el, "x", out var xEl) && xEl.ValueKind != JsonValueKind.Null)
                p.X = ParseMinMaxCurve(xEl, "sizeOverLifetime.x");
            if (TryProp(el, "y", out var yEl) && yEl.ValueKind != JsonValueKind.Null)
                p.Y = ParseMinMaxCurve(yEl, "sizeOverLifetime.y");
            if (TryProp(el, "z", out var zEl) && zEl.ValueKind != JsonValueKind.Null)
                p.Z = ParseMinMaxCurve(zEl, "sizeOverLifetime.z");
            return p;
        }

        static RendererPatch ParseRendererPatch(JsonElement el)
        {
            var p = new RendererPatch
            {
                Enabled = GetBool(el, "enabled"),
                SortingOrder = GetInt(el, "sortingOrder"),
                SortingLayerName = GetString(el, "sortingLayerName"),
                MinParticleSize = GetFloat(el, "minParticleSize"),
                MaxParticleSize = GetFloat(el, "maxParticleSize"),
                LengthScale = GetFloat(el, "lengthScale"),
                VelocityScale = GetFloat(el, "velocityScale"),
            };
            if (TryProp(el, "renderMode", out var rmEl) && rmEl.ValueKind != JsonValueKind.Null)
                p.RenderMode = ParseEnumArg<ParticleSystemRenderMode>(rmEl, "renderer.renderMode");
            if (TryProp(el, "sortMode", out var smEl) && smEl.ValueKind != JsonValueKind.Null)
                p.SortMode = ParseEnumArg<ParticleSystemSortMode>(smEl, "renderer.sortMode");
            if (TryProp(el, "alignment", out var alEl) && alEl.ValueKind != JsonValueKind.Null)
                p.Alignment = ParseEnumArg<ParticleSystemRenderSpace>(alEl, "renderer.alignment");
            if (TryProp(el, "material", out var matEl))
            {
                p.SetMaterial = true;
                p.Material = ResolveParticleMaterial(matEl, "renderer.material");
            }
            if (TryProp(el, "trailMaterial", out var tmatEl))
            {
                p.SetTrailMaterial = true;
                p.TrailMaterial = ResolveParticleMaterial(tmatEl, "renderer.trailMaterial");
            }
            if (TryProp(el, "mesh", out var meshEl))
            {
                p.SetMesh = true;
                p.Mesh = ResolveParticleMesh(meshEl, "renderer.mesh");
            }
            if (p.MinParticleSize.HasValue && p.MinParticleSize.Value < 0f)
                throw new McpError("invalid_argument", "renderer.minParticleSize must be >= 0.");
            if (p.MaxParticleSize.HasValue && p.MaxParticleSize.Value < 0f)
                throw new McpError("invalid_argument", "renderer.maxParticleSize must be >= 0.");
            return p;
        }

        static void ApplyParticlePatches(
            ParticleSystem ps,
            ParticleSystemRenderer renderer,
            MainPatch mainPatch,
            EmissionPatch emissionPatch,
            ShapePatch shapePatch,
            ColorOverLifetimePatch colorPatch,
            SizeOverLifetimePatch sizePatch,
            RendererPatch rendererPatch)
        {
            if (mainPatch != null)
            {
                var main = ps.main;
                if (mainPatch.Duration.HasValue)
                {
                    if (!EditorSession.IsPlaying)
                        ps.ModifiedByScript().m_Main.duration = Mathf.Max(0.05f, mainPatch.Duration.Value);
                    else
                        main.duration = mainPatch.Duration.Value;
                }
                if (mainPatch.Loop.HasValue) main.loop = mainPatch.Loop.Value;
                if (mainPatch.Prewarm.HasValue) main.prewarm = mainPatch.Prewarm.Value;
                if (mainPatch.StartDelay.HasValue) main.startDelay = mainPatch.StartDelay.Value;
                if (mainPatch.StartLifetime.HasValue) main.startLifetime = mainPatch.StartLifetime.Value;
                if (mainPatch.StartSpeed.HasValue) main.startSpeed = mainPatch.StartSpeed.Value;
                if (mainPatch.StartSize3D.HasValue) main.startSize3D = mainPatch.StartSize3D.Value;
                if (mainPatch.StartSize.HasValue) main.startSize = mainPatch.StartSize.Value;
                if (mainPatch.StartSizeX.HasValue) main.startSizeX = mainPatch.StartSizeX.Value;
                if (mainPatch.StartSizeY.HasValue) main.startSizeY = mainPatch.StartSizeY.Value;
                if (mainPatch.StartSizeZ.HasValue) main.startSizeZ = mainPatch.StartSizeZ.Value;
                if (mainPatch.StartColor.HasValue) main.startColor = mainPatch.StartColor.Value;
                if (mainPatch.GravityModifier.HasValue) main.gravityModifier = mainPatch.GravityModifier.Value;
                if (mainPatch.MaxParticles.HasValue) main.maxParticles = mainPatch.MaxParticles.Value;
                if (mainPatch.SimulationSpace.HasValue) main.simulationSpace = mainPatch.SimulationSpace.Value;
                if (mainPatch.SimulationSpeed.HasValue) main.simulationSpeed = mainPatch.SimulationSpeed.Value;
                if (mainPatch.ScalingMode.HasValue) main.scalingMode = mainPatch.ScalingMode.Value;
                if (mainPatch.PlayOnAwake.HasValue)
                {
                    main.playOnAwake = mainPatch.PlayOnAwake.Value;
                    if (!EditorSession.IsPlaying && !mainPatch.PlayOnAwake.Value && ps.m_Count == 0)
                    {
                        ps.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                        ps.time = 0f;
                    }
                }
                if (mainPatch.StopAction.HasValue) main.stopAction = mainPatch.StopAction.Value;
            }

            if (emissionPatch != null)
            {
                var emission = ps.emission;
                if (emissionPatch.Enabled.HasValue) emission.enabled = emissionPatch.Enabled.Value;
                if (emissionPatch.RateOverTime.HasValue) emission.rateOverTime = emissionPatch.RateOverTime.Value;
                if (emissionPatch.RateOverDistance.HasValue) emission.rateOverDistance = emissionPatch.RateOverDistance.Value;
                if (emissionPatch.Bursts != null) emission.SetBursts(emissionPatch.Bursts);
            }

            if (shapePatch != null)
            {
                var shape = ps.shape;
                if (shapePatch.Enabled.HasValue) shape.enabled = shapePatch.Enabled.Value;
                if (shapePatch.ShapeType.HasValue) shape.shapeType = shapePatch.ShapeType.Value;
                if (shapePatch.Radius.HasValue) shape.radius = shapePatch.Radius.Value;
                if (shapePatch.RadiusThickness.HasValue) shape.radiusThickness = shapePatch.RadiusThickness.Value;
                if (shapePatch.Angle.HasValue) shape.angle = shapePatch.Angle.Value;
                if (shapePatch.Length.HasValue) shape.length = shapePatch.Length.Value;
                if (shapePatch.Arc.HasValue) shape.arc = shapePatch.Arc.Value;
                if (shapePatch.DonutRadius.HasValue) shape.donutRadius = shapePatch.DonutRadius.Value;
                if (shapePatch.BoxThickness.HasValue) shape.boxThickness = shapePatch.BoxThickness.Value;
                if (shapePatch.Position.HasValue) shape.position = shapePatch.Position.Value;
                if (shapePatch.Rotation.HasValue) shape.rotation = shapePatch.Rotation.Value;
                if (shapePatch.Scale.HasValue) shape.scale = shapePatch.Scale.Value;
                if (shapePatch.AlignToDirection.HasValue) shape.alignToDirection = shapePatch.AlignToDirection.Value;
                if (shapePatch.RandomDirectionAmount.HasValue) shape.randomDirectionAmount = shapePatch.RandomDirectionAmount.Value;
                if (shapePatch.SphericalDirectionAmount.HasValue) shape.sphericalDirectionAmount = shapePatch.SphericalDirectionAmount.Value;
                if (shapePatch.RandomPositionAmount.HasValue) shape.randomPositionAmount = shapePatch.RandomPositionAmount.Value;
            }

            if (colorPatch != null)
            {
                var col = ps.colorOverLifetime;
                if (colorPatch.Enabled.HasValue) col.enabled = colorPatch.Enabled.Value;
                if (colorPatch.Color.HasValue) col.color = colorPatch.Color.Value;
            }

            if (sizePatch != null)
            {
                var size = ps.sizeOverLifetime;
                if (sizePatch.Enabled.HasValue) size.enabled = sizePatch.Enabled.Value;
                if (sizePatch.SeparateAxes.HasValue) size.separateAxes = sizePatch.SeparateAxes.Value;
                if (sizePatch.Size.HasValue) size.size = sizePatch.Size.Value;
                if (sizePatch.X.HasValue) size.x = sizePatch.X.Value;
                if (sizePatch.Y.HasValue) size.y = sizePatch.Y.Value;
                if (sizePatch.Z.HasValue) size.z = sizePatch.Z.Value;
            }

            if (rendererPatch != null && renderer != null)
            {
                if (rendererPatch.Enabled.HasValue) renderer.enabled = rendererPatch.Enabled.Value;
                if (rendererPatch.RenderMode.HasValue) renderer.renderMode = rendererPatch.RenderMode.Value;
                if (rendererPatch.SetMaterial) renderer.sharedMaterial = rendererPatch.Material;
                if (rendererPatch.SetTrailMaterial) renderer.trailMaterial = rendererPatch.TrailMaterial;
                if (rendererPatch.SortingOrder.HasValue) renderer.sortingOrder = rendererPatch.SortingOrder.Value;
                if (!string.IsNullOrEmpty(rendererPatch.SortingLayerName)) renderer.sortingLayerName = rendererPatch.SortingLayerName;
                if (rendererPatch.SortMode.HasValue) renderer.sortMode = rendererPatch.SortMode.Value;
                if (rendererPatch.Alignment.HasValue) renderer.alignment = rendererPatch.Alignment.Value;
                if (rendererPatch.MinParticleSize.HasValue) renderer.minParticleSize = rendererPatch.MinParticleSize.Value;
                if (rendererPatch.MaxParticleSize.HasValue) renderer.maxParticleSize = rendererPatch.MaxParticleSize.Value;
                if (rendererPatch.LengthScale.HasValue) renderer.lengthScale = rendererPatch.LengthScale.Value;
                if (rendererPatch.VelocityScale.HasValue) renderer.velocityScale = rendererPatch.VelocityScale.Value;
                if (rendererPatch.SetMesh) renderer.mesh = rendererPatch.Mesh;
            }
        }

        // ── Undo Snapshot ─────────────────────────────────────────────────────────────────────

        sealed class ParticleSystemUndoSnapshot
        {
            internal ParticleSystem.MainData Main;
            internal ParticleSystem.EmissionData Emission;
            internal ParticleSystem.ShapeData Shape;
            internal ParticleSystem.ColorData Color;
            internal ParticleSystem.SizeData Size;

            internal bool HasRenderer;
            internal bool RendererEnabled;
            internal ParticleSystemRenderMode RenderMode;
            internal Material[] SharedMaterials;
            internal int SortingOrder;
            internal int SortingLayerID;
            internal ParticleSystemSortMode SortMode;
            internal ParticleSystemRenderSpace Alignment;
            internal float MinParticleSize;
            internal float MaxParticleSize;
            internal float LengthScale;
            internal float VelocityScale;
            internal Mesh[] Meshes;
        }

        static ParticleSystem.ModuleCurve CloneModuleCurve(in ParticleSystem.ModuleCurve c)
        {
            var copy = c;
            copy.maxCurve = ParticleCopies.Curve(c.maxCurve);
            copy.minCurve = ParticleCopies.Curve(c.minCurve);
            return copy;
        }

        static List<ParticleSystem.Burst> CloneBursts(List<ParticleSystem.Burst> source)
        {
            var list = new List<ParticleSystem.Burst>(source.Count);
            for (int i = 0; i < source.Count; i++)
                list.Add(source[i].Stored());
            return list;
        }

        static ParticleSystemUndoSnapshot CaptureParticleSystemSnapshot(ParticleSystem ps, ParticleSystemRenderer r)
        {
            var main = (ParticleSystem.MainData)ps.m_Main.MemberwiseCopy();
            main.startDelay = CloneModuleCurve(ps.m_Main.startDelay);
            main.startLifetime = CloneModuleCurve(ps.m_Main.startLifetime);
            main.startSpeed = CloneModuleCurve(ps.m_Main.startSpeed);
            main.startSizeX = CloneModuleCurve(ps.m_Main.startSizeX);
            main.startSizeY = CloneModuleCurve(ps.m_Main.startSizeY);
            main.startSizeZ = CloneModuleCurve(ps.m_Main.startSizeZ);
            main.startColor = ps.m_Main.startColor.Clone();
            main.gravityModifier = CloneModuleCurve(ps.m_Main.gravityModifier);

            var emission = (ParticleSystem.EmissionData)ps.m_Emission.MemberwiseCopy();
            emission.rateOverTime = CloneModuleCurve(ps.m_Emission.rateOverTime);
            emission.rateOverDistance = CloneModuleCurve(ps.m_Emission.rateOverDistance);
            emission.bursts = CloneBursts(ps.m_Emission.bursts);

            var shape = (ParticleSystem.ShapeData)ps.m_Shape.MemberwiseCopy();
            var color = (ParticleSystem.ColorData)ps.m_Color.MemberwiseCopy();
            color.color = ps.m_Color.color.Clone();

            var size = (ParticleSystem.SizeData)ps.m_Size.MemberwiseCopy();
            size.x = CloneModuleCurve(ps.m_Size.x);
            size.y = CloneModuleCurve(ps.m_Size.y);
            size.z = CloneModuleCurve(ps.m_Size.z);

            var snap = new ParticleSystemUndoSnapshot
            {
                Main = main,
                Emission = emission,
                Shape = shape,
                Color = color,
                Size = size,
            };

            if (r != null && !r.m_Destroyed)
            {
                snap.HasRenderer = true;
                snap.RendererEnabled = r.enabled;
                snap.RenderMode = r.renderMode;
                snap.SharedMaterials = (Material[])r.sharedMaterials.Clone();
                snap.SortingOrder = r.sortingOrder;
                snap.SortingLayerID = r.sortingLayerID;
                snap.SortMode = r.sortMode;
                snap.Alignment = r.alignment;
                snap.MinParticleSize = r.minParticleSize;
                snap.MaxParticleSize = r.maxParticleSize;
                snap.LengthScale = r.lengthScale;
                snap.VelocityScale = r.velocityScale;
                snap.Meshes = r.m_Meshes.ToArray();
            }
            return snap;
        }

        static void RestoreParticleSystemSnapshot(ParticleSystem ps, ParticleSystemRenderer r, ParticleSystemUndoSnapshot snap)
        {
            ps.m_Main = (ParticleSystem.MainData)snap.Main.MemberwiseCopy();
            ps.m_Main.startDelay = CloneModuleCurve(snap.Main.startDelay);
            ps.m_Main.startLifetime = CloneModuleCurve(snap.Main.startLifetime);
            ps.m_Main.startSpeed = CloneModuleCurve(snap.Main.startSpeed);
            ps.m_Main.startSizeX = CloneModuleCurve(snap.Main.startSizeX);
            ps.m_Main.startSizeY = CloneModuleCurve(snap.Main.startSizeY);
            ps.m_Main.startSizeZ = CloneModuleCurve(snap.Main.startSizeZ);
            ps.m_Main.startColor = snap.Main.startColor.Clone();
            ps.m_Main.gravityModifier = CloneModuleCurve(snap.Main.gravityModifier);

            ps.m_Emission = (ParticleSystem.EmissionData)snap.Emission.MemberwiseCopy();
            ps.m_Emission.rateOverTime = CloneModuleCurve(snap.Emission.rateOverTime);
            ps.m_Emission.rateOverDistance = CloneModuleCurve(snap.Emission.rateOverDistance);
            ps.m_Emission.bursts = CloneBursts(snap.Emission.bursts);

            ps.m_Shape = (ParticleSystem.ShapeData)snap.Shape.MemberwiseCopy();

            ps.m_Color = (ParticleSystem.ColorData)snap.Color.MemberwiseCopy();
            ps.m_Color.color = snap.Color.color.Clone();

            ps.m_Size = (ParticleSystem.SizeData)snap.Size.MemberwiseCopy();
            ps.m_Size.x = CloneModuleCurve(snap.Size.x);
            ps.m_Size.y = CloneModuleCurve(snap.Size.y);
            ps.m_Size.z = CloneModuleCurve(snap.Size.z);
            ps.BurstsChanged();
            ps.ModifiedByScript();
            RenderWorldNative.InvalidateDynamicSync();

            if (snap.HasRenderer && r != null && !r.m_Destroyed)
            {
                r.enabled = snap.RendererEnabled;
                r.renderMode = snap.RenderMode;
                r.sharedMaterials = (Material[])snap.SharedMaterials.Clone();
                r.sortingOrder = snap.SortingOrder;
                r.sortingLayerID = snap.SortingLayerID;
                r.sortMode = snap.SortMode;
                r.alignment = snap.Alignment;
                r.minParticleSize = snap.MinParticleSize;
                r.maxParticleSize = snap.MaxParticleSize;
                r.lengthScale = snap.LengthScale;
                r.velocityScale = snap.VelocityScale;
                r.SetMeshes(snap.Meshes);
                EditorUtility.SetDirty(r);
            }
        }
    }
}
