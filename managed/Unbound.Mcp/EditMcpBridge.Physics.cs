using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnityEngine;

using Unbound.Runtime;

namespace Unbound.Mcp
{
    using Editor = UnityEditor.Editor;
    using EditorGuiStream = Unbound.Editor.EditorGuiStream;
    using EditorSession = Unbound.Editor.EditorSession;
    using EditModeView = Unbound.Editor.EditModeView;
    internal static partial class EditMcpBridge
    {
        // ── Section 16: Physics & Physics2D Settings + Layer Collision Matrices ───────────────

        static JsonNode HandlePhysicsSettingsGet(JsonElement args)
        {
            string mode = (GetString(args, "mode", "both") ?? "both").ToLowerInvariant();
            if (mode != "both" && mode != "3d" && mode != "2d")
                throw new McpError("invalid_argument", $"Unknown physics_settings_get mode '{mode}'. Expected 'both', '3d', or '2d'.");

            bool includeMatrix = GetBool(args, "includeMatrix") ?? true;
            bool includeUnnamedLayers = GetBool(args, "includeUnnamedLayers") ?? false;

            var result = new JsonObject
            {
                ["layers"] = LayersJson(),
            };

            if (mode == "both" || mode == "3d")
            {
                Physics.EnsureSettings();
                result["physics3d"] = BuildPhysics3DJson(includeMatrix, includeUnnamedLayers);
            }

            if (mode == "both" || mode == "2d")
            {
                Physics2D.EnsureSettings();
                result["physics2d"] = BuildPhysics2DJson(includeMatrix, includeUnnamedLayers);
            }

            return result;
        }

        static JsonNode HandlePhysicsSettingsSet(JsonElement args)
        {
            RequireEditMode("physics_settings_set");
            if (ProjectInfo.ReadOnly)
                throw new McpError("invalid_operation", "Cannot modify physics settings in a read-only project.");
            if (string.IsNullOrEmpty(ProjectInfo.ProjectPath))
                throw new McpError("invalid_operation", "Project path is not set.");

            bool has3d = TryProp(args, "physics3d", out var p3dEl) && p3dEl.ValueKind != JsonValueKind.Null;
            bool has2d = TryProp(args, "physics2d", out var p2dEl) && p2dEl.ValueKind != JsonValueKind.Null;
            if (!has3d && !has2d)
                throw new McpError("invalid_argument", "physics_settings_set requires at least one of 'physics3d' or 'physics2d'.");

            // Validate every parameter up front before mutating live state or ProjectSettings assets.
            var patch3d = has3d ? ParsePhysics3DPatch(RequireObjectArg(p3dEl, "physics3d")) : null;
            var patch2d = has2d ? ParsePhysics2DPatch(RequireObjectArg(p2dEl, "physics2d")) : null;

            if (patch3d != null)
            {
                Physics.EnsureSettings();
                if (EnsureDynamicsManagerExists())
                {
                    var body = SettingsAssets.ReadBody("DynamicsManager")?.ToNode();
                    if (body != null) Physics.ReadSettings(body);
                }
                ApplyPhysics3DPatch(patch3d);
            }

            if (patch2d != null)
            {
                Physics2D.EnsureSettings();
                if (EnsurePhysics2DSettingsExists())
                {
                    var body = SettingsAssets.ReadBody("Physics2DSettings")?.ToNode();
                    if (body != null)
                    {
                        Physics2D.ReadSettings(body);
                        Physics2D.ApplyTuning();
                    }
                }
                ApplyPhysics2DPatch(patch2d);
            }

            SettingsAssets.Save();

            var result = new JsonObject
            {
                ["layers"] = LayersJson(),
                ["saved"] = true,
            };
            if (patch3d != null) result["physics3d"] = BuildPhysics3DJson(includeMatrix: true, includeUnnamedLayers: false);
            if (patch2d != null) result["physics2d"] = BuildPhysics2DJson(includeMatrix: true, includeUnnamedLayers: false);
            return result;
        }

        static JsonObject BuildPhysics3DJson(bool includeMatrix, bool includeUnnamedLayers)
        {
            var obj = new JsonObject
            {
                ["gravity"] = ToJson(Physics.gravity),
                ["defaultSolverIterations"] = Physics.defaultSolverIterations,
                ["defaultSolverVelocityIterations"] = Physics.defaultSolverVelocityIterations,
                ["defaultContactOffset"] = SafeFiniteFloat(Physics.defaultContactOffset),
                ["bounceThreshold"] = SafeFiniteFloat(Physics.bounceThreshold),
                ["sleepThreshold"] = SafeFiniteFloat(Physics.sleepThreshold),
                ["defaultMaxAngularSpeed"] = SafeFiniteFloat(Physics.defaultMaxAngularSpeed),
                ["defaultMaxDepenetrationVelocity"] = SafeFiniteFloat(Physics.defaultMaxDepenetrationVelocity),
                ["queriesHitTriggers"] = Physics.queriesHitTriggers,
                ["queriesHitBackfaces"] = Physics.queriesHitBackfaces,
                ["autoSyncTransforms"] = Physics.autoSyncTransforms,
                ["reuseCollisionCallbacks"] = Physics.reuseCollisionCallbacks,
                ["invokeCollisionCallbacks"] = Physics.invokeCollisionCallbacks,
                ["simulationMode"] = Physics.simulationMode.ToString(),
            };
            if (includeMatrix)
            {
                obj["ignoredLayerPairs"] = BuildIgnoredPairsJson(Physics.s_LayerCollisionMatrix);
                obj["layerCollisionMasks"] = BuildLayerMasksJson(Physics.s_LayerCollisionMatrix, includeUnnamedLayers);
            }
            return obj;
        }

        static JsonObject BuildPhysics2DJson(bool includeMatrix, bool includeUnnamedLayers)
        {
            var obj = new JsonObject
            {
                ["gravity"] = ToJson(Physics2D.gravity),
                ["velocityIterations"] = Physics2D.velocityIterations,
                ["positionIterations"] = Physics2D.positionIterations,
                ["defaultContactOffset"] = SafeFiniteFloat(Physics2D.defaultContactOffset),
                ["bounceThreshold"] = SafeFiniteFloat(Physics2D.bounceThreshold),
                ["queriesHitTriggers"] = Physics2D.queriesHitTriggers,
                ["queriesStartInColliders"] = Physics2D.queriesStartInColliders,
                ["autoSyncTransforms"] = Physics2D.autoSyncTransforms,
                ["reuseCollisionCallbacks"] = Physics2D.reuseCollisionCallbacks,
                ["callbacksOnDisable"] = Physics2D.callbacksOnDisable,
                ["simulationMode"] = Physics2D.simulationMode.ToString(),
            };
            if (includeMatrix)
            {
                obj["ignoredLayerPairs"] = BuildIgnoredPairsJson(Physics2D.s_LayerCollisionMatrix);
                obj["layerCollisionMasks"] = BuildLayerMasksJson(Physics2D.s_LayerCollisionMatrix, includeUnnamedLayers);
            }
            return obj;
        }

        static JsonArray BuildIgnoredPairsJson(int[] matrix)
        {
            var arr = new JsonArray();
            for (int a = 0; a < 32; a++)
            {
                int mask = matrix[a];
                for (int b = a; b < 32; b++)
                {
                    if ((mask & (1 << b)) != 0) continue;
                    arr.Add(new JsonObject
                    {
                        ["layerA"] = a,
                        ["layerAName"] = LayerMask.LayerToName(a) ?? "",
                        ["layerB"] = b,
                        ["layerBName"] = LayerMask.LayerToName(b) ?? "",
                        ["collide"] = false,
                    });
                }
            }
            return arr;
        }

        static JsonArray BuildLayerMasksJson(int[] matrix, bool includeUnnamedLayers)
        {
            var arr = new JsonArray();
            for (int i = 0; i < 32; i++)
            {
                string name = LayerMask.LayerToName(i) ?? "";
                if (!includeUnnamedLayers && string.IsNullOrEmpty(name) && matrix[i] == -1)
                    continue;
                arr.Add(new JsonObject
                {
                    ["layer"] = i,
                    ["name"] = name,
                    ["mask"] = matrix[i],
                });
            }
            return arr;
        }

        // ── Validation & Patch Models ─────────────────────────────────────────────────────────

        readonly struct LayerCollisionEntry
        {
            internal readonly int LayerA;
            internal readonly int LayerB;
            internal readonly bool Collide;

            internal LayerCollisionEntry(int a, int b, bool collide)
            {
                LayerA = a;
                LayerB = b;
                Collide = collide;
            }
        }

        sealed class Physics3DPatch
        {
            internal Vector3? Gravity;
            internal int? SolverIterations;
            internal int? SolverVelocityIterations;
            internal float? DefaultContactOffset;
            internal float? BounceThreshold;
            internal float? SleepThreshold;
            internal float? DefaultMaxAngularSpeed;
            internal float? DefaultMaxDepenetrationVelocity;
            internal bool? QueriesHitTriggers;
            internal bool? QueriesHitBackfaces;
            internal bool? AutoSyncTransforms;
            internal bool? ReuseCollisionCallbacks;
            internal bool? InvokeCollisionCallbacks;
            internal SimulationMode? SimulationMode;
            internal List<LayerCollisionEntry> LayerCollisions;
        }

        sealed class Physics2DPatch
        {
            internal Vector2? Gravity;
            internal int? VelocityIterations;
            internal int? PositionIterations;
            internal float? DefaultContactOffset;
            internal float? BounceThreshold;
            internal bool? QueriesHitTriggers;
            internal bool? QueriesStartInColliders;
            internal bool? AutoSyncTransforms;
            internal bool? ReuseCollisionCallbacks;
            internal bool? CallbacksOnDisable;
            internal SimulationMode2D? SimulationMode;
            internal List<LayerCollisionEntry> LayerCollisions;
        }

        static int ParsePhysicsLayerRef(JsonElement el, string label)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int idx))
            {
                if (idx < 0 || idx > 31)
                    throw new McpError("invalid_argument", $"'{label}' layer index {idx} out of range 0..31.");
                return idx;
            }
            if (el.ValueKind == JsonValueKind.String)
            {
                string raw = (el.GetString() ?? "").Trim();
                if (string.IsNullOrEmpty(raw))
                    throw new McpError("invalid_argument", $"'{label}' must not be empty.");
                int byName = LayerMask.NameToLayer(raw);
                if (byName >= 0) return byName;
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedIdx)
                    && parsedIdx >= 0 && parsedIdx <= 31)
                    return parsedIdx;
                throw new McpError(
                    "not_found",
                    $"Unknown layer '{raw}' in '{label}'. Define custom layers first with project_settings_set (section: 'layers').");
            }
            throw new McpError("type_mismatch", $"'{label}' must be a layer index (0..31) or layer name string.");
        }

        static List<LayerCollisionEntry> ParseLayerCollisions(JsonElement el, string label)
        {
            if (el.ValueKind != JsonValueKind.Array)
                throw new McpError("type_mismatch", $"'{label}' must be an array of {{layerA, layerB, collide}}.");
            var list = new List<LayerCollisionEntry>(el.GetArrayLength());
            for (int i = 0; i < el.GetArrayLength(); i++)
            {
                var item = el[i];
                if (item.ValueKind != JsonValueKind.Object)
                    throw new McpError("type_mismatch", $"'{label}[{i}]' must be an object with layerA, layerB, collide.");
                if (!TryProp(item, "layerA", out var aEl))
                    throw new McpError("invalid_argument", $"'{label}[{i}]' is missing required 'layerA'.");
                if (!TryProp(item, "layerB", out var bEl))
                    throw new McpError("invalid_argument", $"'{label}[{i}]' is missing required 'layerB'.");
                bool collide = GetBool(item, "collide")
                    ?? throw new McpError("invalid_argument", $"'{label}[{i}]' is missing required boolean 'collide'.");
                int layerA = ParsePhysicsLayerRef(aEl, $"{label}[{i}].layerA");
                int layerB = ParsePhysicsLayerRef(bEl, $"{label}[{i}].layerB");
                list.Add(new LayerCollisionEntry(layerA, layerB, collide));
            }
            return list;
        }

        static Physics3DPatch ParsePhysics3DPatch(JsonElement el)
        {
            var p = new Physics3DPatch
            {
                Gravity = GetVector3(el, "gravity"),
                SolverIterations = GetInt(el, "defaultSolverIterations") ?? GetInt(el, "solverIterations"),
                SolverVelocityIterations = GetInt(el, "defaultSolverVelocityIterations") ?? GetInt(el, "solverVelocityIterations"),
                DefaultContactOffset = GetFloat(el, "defaultContactOffset"),
                BounceThreshold = GetFloat(el, "bounceThreshold"),
                SleepThreshold = GetFloat(el, "sleepThreshold"),
                DefaultMaxAngularSpeed = GetFloat(el, "defaultMaxAngularSpeed"),
                DefaultMaxDepenetrationVelocity = GetFloat(el, "defaultMaxDepenetrationVelocity"),
                QueriesHitTriggers = GetBool(el, "queriesHitTriggers"),
                QueriesHitBackfaces = GetBool(el, "queriesHitBackfaces"),
                AutoSyncTransforms = GetBool(el, "autoSyncTransforms"),
                ReuseCollisionCallbacks = GetBool(el, "reuseCollisionCallbacks"),
                InvokeCollisionCallbacks = GetBool(el, "invokeCollisionCallbacks"),
            };
            if (TryProp(el, "simulationMode", out var smEl) && smEl.ValueKind != JsonValueKind.Null)
                p.SimulationMode = ParseEnumArg<SimulationMode>(smEl, "physics3d.simulationMode");
            if (TryProp(el, "layerCollisions", out var lcEl) && lcEl.ValueKind != JsonValueKind.Null)
                p.LayerCollisions = ParseLayerCollisions(lcEl, "physics3d.layerCollisions");

            if (p.SolverIterations.HasValue && (p.SolverIterations.Value < 1 || p.SolverIterations.Value > 255))
                throw new McpError("invalid_argument", "physics3d.defaultSolverIterations must be between 1 and 255.");
            if (p.SolverVelocityIterations.HasValue && (p.SolverVelocityIterations.Value < 1 || p.SolverVelocityIterations.Value > 255))
                throw new McpError("invalid_argument", "physics3d.defaultSolverVelocityIterations must be between 1 and 255.");
            if (p.DefaultContactOffset.HasValue && p.DefaultContactOffset.Value <= 0f)
                throw new McpError("invalid_argument", "physics3d.defaultContactOffset must be > 0.");
            if (p.BounceThreshold.HasValue && p.BounceThreshold.Value < 0f)
                throw new McpError("invalid_argument", "physics3d.bounceThreshold must be >= 0.");
            if (p.SleepThreshold.HasValue && p.SleepThreshold.Value < 0f)
                throw new McpError("invalid_argument", "physics3d.sleepThreshold must be >= 0.");
            if (p.DefaultMaxAngularSpeed.HasValue && p.DefaultMaxAngularSpeed.Value < 0f)
                throw new McpError("invalid_argument", "physics3d.defaultMaxAngularSpeed must be >= 0.");
            if (p.DefaultMaxDepenetrationVelocity.HasValue && p.DefaultMaxDepenetrationVelocity.Value <= 0f)
                throw new McpError("invalid_argument", "physics3d.defaultMaxDepenetrationVelocity must be > 0.");
            return p;
        }

        static Physics2DPatch ParsePhysics2DPatch(JsonElement el)
        {
            var p = new Physics2DPatch
            {
                Gravity = GetVector2(el, "gravity"),
                VelocityIterations = GetInt(el, "velocityIterations"),
                PositionIterations = GetInt(el, "positionIterations"),
                DefaultContactOffset = GetFloat(el, "defaultContactOffset"),
                BounceThreshold = GetFloat(el, "bounceThreshold"),
                QueriesHitTriggers = GetBool(el, "queriesHitTriggers"),
                QueriesStartInColliders = GetBool(el, "queriesStartInColliders"),
                AutoSyncTransforms = GetBool(el, "autoSyncTransforms"),
                ReuseCollisionCallbacks = GetBool(el, "reuseCollisionCallbacks"),
                CallbacksOnDisable = GetBool(el, "callbacksOnDisable"),
            };
            if (TryProp(el, "simulationMode", out var smEl) && smEl.ValueKind != JsonValueKind.Null)
                p.SimulationMode = ParseEnumArg<SimulationMode2D>(smEl, "physics2d.simulationMode");
            if (TryProp(el, "layerCollisions", out var lcEl) && lcEl.ValueKind != JsonValueKind.Null)
                p.LayerCollisions = ParseLayerCollisions(lcEl, "physics2d.layerCollisions");

            if (p.VelocityIterations.HasValue && p.VelocityIterations.Value < 1)
                throw new McpError("invalid_argument", "physics2d.velocityIterations must be >= 1.");
            if (p.PositionIterations.HasValue && p.PositionIterations.Value < 1)
                throw new McpError("invalid_argument", "physics2d.positionIterations must be >= 1.");
            if (p.DefaultContactOffset.HasValue && p.DefaultContactOffset.Value <= 0f)
                throw new McpError("invalid_argument", "physics2d.defaultContactOffset must be > 0.");
            if (p.BounceThreshold.HasValue && p.BounceThreshold.Value < 0f)
                throw new McpError("invalid_argument", "physics2d.bounceThreshold must be >= 0.");
            return p;
        }

        // ── Apply & Persist to DynamicsManager.asset / Physics2DSettings.asset ───────────────

        static void ApplyPhysics3DPatch(Physics3DPatch p)
        {
            if (p.Gravity.HasValue) Physics.gravity = p.Gravity.Value;
            if (p.SolverIterations.HasValue) Physics.defaultSolverIterations = p.SolverIterations.Value;
            if (p.SolverVelocityIterations.HasValue) Physics.defaultSolverVelocityIterations = p.SolverVelocityIterations.Value;
            if (p.DefaultContactOffset.HasValue) Physics.defaultContactOffset = p.DefaultContactOffset.Value;
            if (p.BounceThreshold.HasValue) Physics.bounceThreshold = p.BounceThreshold.Value;
            if (p.SleepThreshold.HasValue) Physics.sleepThreshold = p.SleepThreshold.Value;
            if (p.DefaultMaxAngularSpeed.HasValue) Physics.defaultMaxAngularSpeed = p.DefaultMaxAngularSpeed.Value;
            if (p.DefaultMaxDepenetrationVelocity.HasValue) Physics.defaultMaxDepenetrationVelocity = p.DefaultMaxDepenetrationVelocity.Value;
            if (p.QueriesHitTriggers.HasValue) Physics.queriesHitTriggers = p.QueriesHitTriggers.Value;
            if (p.QueriesHitBackfaces.HasValue) Physics.queriesHitBackfaces = p.QueriesHitBackfaces.Value;
            if (p.AutoSyncTransforms.HasValue) Physics.autoSyncTransforms = p.AutoSyncTransforms.Value;
            if (p.ReuseCollisionCallbacks.HasValue) Physics.reuseCollisionCallbacks = p.ReuseCollisionCallbacks.Value;
            if (p.InvokeCollisionCallbacks.HasValue) Physics.invokeCollisionCallbacks = p.InvokeCollisionCallbacks.Value;
            if (p.SimulationMode.HasValue) Physics.simulationMode = p.SimulationMode.Value;
            if (p.LayerCollisions != null)
            {
                foreach (var entry in p.LayerCollisions)
                    Physics.IgnoreLayerCollision(entry.LayerA, entry.LayerB, !entry.Collide);
            }

            SettingsAssets.Edit("DynamicsManager", body =>
            {
                if (p.Gravity.HasValue) body.Set("m_Gravity", FlowVector3(Physics.gravity));
                if (p.SolverIterations.HasValue) body.Set("m_DefaultSolverIterations", YText.Scalar(Physics.defaultSolverIterations.ToString(CultureInfo.InvariantCulture)));
                if (p.SolverVelocityIterations.HasValue) body.Set("m_DefaultSolverVelocityIterations", YText.Scalar(Physics.defaultSolverVelocityIterations.ToString(CultureInfo.InvariantCulture)));
                if (p.DefaultContactOffset.HasValue) body.Set("m_DefaultContactOffset", YText.Scalar(FormatPhysicsFloat(Physics.defaultContactOffset)));
                if (p.BounceThreshold.HasValue) body.Set("m_BounceThreshold", YText.Scalar(FormatPhysicsFloat(Physics.bounceThreshold)));
                if (p.SleepThreshold.HasValue) body.Set("m_SleepThreshold", YText.Scalar(FormatPhysicsFloat(Physics.sleepThreshold)));
                if (p.DefaultMaxAngularSpeed.HasValue) body.Set("m_DefaultMaxAngularSpeed", YText.Scalar(FormatPhysicsFloat(Physics.defaultMaxAngularSpeed)));
                if (p.DefaultMaxDepenetrationVelocity.HasValue) body.Set("m_DefaultMaxDepenetrationVelocity", YText.Scalar(FormatPhysicsFloat(Physics.defaultMaxDepenetrationVelocity)));
                if (p.QueriesHitTriggers.HasValue) body.Set("m_QueriesHitTriggers", YText.Scalar(Physics.queriesHitTriggers ? "1" : "0"));
                if (p.QueriesHitBackfaces.HasValue) body.Set("m_QueriesHitBackfaces", YText.Scalar(Physics.queriesHitBackfaces ? "1" : "0"));
                if (p.AutoSyncTransforms.HasValue) body.Set("m_AutoSyncTransforms", YText.Scalar(Physics.autoSyncTransforms ? "1" : "0"));
                if (p.ReuseCollisionCallbacks.HasValue) body.Set("m_ReuseCollisionCallbacks", YText.Scalar(Physics.reuseCollisionCallbacks ? "1" : "0"));
                if (p.InvokeCollisionCallbacks.HasValue) body.Set("m_InvokeCollisionCallbacks", YText.Scalar(Physics.invokeCollisionCallbacks ? "1" : "0"));
                if (p.SimulationMode.HasValue) body.Set("m_SimulationMode", YText.Scalar(((int)Physics.simulationMode).ToString(CultureInfo.InvariantCulture)));
                if (p.LayerCollisions != null) body.Set("m_LayerCollisionMatrix", YText.Scalar(FormatLayerCollisionMatrixHex(Physics.s_LayerCollisionMatrix)));
            });
        }

        static void ApplyPhysics2DPatch(Physics2DPatch p)
        {
            if (p.Gravity.HasValue) Physics2D.gravity = p.Gravity.Value;
            if (p.VelocityIterations.HasValue) Physics2D.velocityIterations = p.VelocityIterations.Value;
            if (p.PositionIterations.HasValue) Physics2D.positionIterations = p.PositionIterations.Value;
            if (p.DefaultContactOffset.HasValue) Physics2D.defaultContactOffset = p.DefaultContactOffset.Value;
            if (p.BounceThreshold.HasValue) Physics2D.bounceThreshold = p.BounceThreshold.Value;
            if (p.QueriesHitTriggers.HasValue) Physics2D.queriesHitTriggers = p.QueriesHitTriggers.Value;
            if (p.QueriesStartInColliders.HasValue) Physics2D.queriesStartInColliders = p.QueriesStartInColliders.Value;
            if (p.AutoSyncTransforms.HasValue) Physics2D.autoSyncTransforms = p.AutoSyncTransforms.Value;
            if (p.ReuseCollisionCallbacks.HasValue) Physics2D.reuseCollisionCallbacks = p.ReuseCollisionCallbacks.Value;
            if (p.CallbacksOnDisable.HasValue) Physics2D.callbacksOnDisable = p.CallbacksOnDisable.Value;
            if (p.SimulationMode.HasValue) Physics2D.simulationMode = p.SimulationMode.Value;
            if (p.LayerCollisions != null)
            {
                foreach (var entry in p.LayerCollisions)
                    Physics2D.IgnoreLayerCollision(entry.LayerA, entry.LayerB, !entry.Collide);
            }

            SettingsAssets.Edit("Physics2DSettings", body =>
            {
                if (p.Gravity.HasValue) body.Set("m_Gravity", FlowVector2(Physics2D.gravity));
                if (p.VelocityIterations.HasValue) body.Set("m_VelocityIterations", YText.Scalar(Physics2D.velocityIterations.ToString(CultureInfo.InvariantCulture)));
                if (p.PositionIterations.HasValue) body.Set("m_PositionIterations", YText.Scalar(Physics2D.positionIterations.ToString(CultureInfo.InvariantCulture)));
                if (p.DefaultContactOffset.HasValue) body.Set("m_DefaultContactOffset", YText.Scalar(FormatPhysicsFloat(Physics2D.defaultContactOffset)));
                if (p.BounceThreshold.HasValue) body.Set("m_BounceThreshold", YText.Scalar(FormatPhysicsFloat(Physics2D.bounceThreshold)));
                if (p.QueriesHitTriggers.HasValue) body.Set("m_QueriesHitTriggers", YText.Scalar(Physics2D.queriesHitTriggers ? "1" : "0"));
                if (p.QueriesStartInColliders.HasValue) body.Set("m_QueriesStartInColliders", YText.Scalar(Physics2D.queriesStartInColliders ? "1" : "0"));
                if (p.AutoSyncTransforms.HasValue) body.Set("m_AutoSyncTransforms", YText.Scalar(Physics2D.autoSyncTransforms ? "1" : "0"));
                if (p.ReuseCollisionCallbacks.HasValue) body.Set("m_ReuseCollisionCallbacks", YText.Scalar(Physics2D.reuseCollisionCallbacks ? "1" : "0"));
                if (p.CallbacksOnDisable.HasValue) body.Set("m_CallbacksOnDisable", YText.Scalar(Physics2D.callbacksOnDisable ? "1" : "0"));
                if (p.SimulationMode.HasValue) body.Set("m_SimulationMode", YText.Scalar(((int)Physics2D.simulationMode).ToString(CultureInfo.InvariantCulture)));
                if (p.LayerCollisions != null) body.Set("m_LayerCollisionMatrix", YText.Scalar(FormatLayerCollisionMatrixHex(Physics2D.s_LayerCollisionMatrix)));
            });
        }

        internal static string FormatLayerCollisionMatrixHex(int[] matrix)
        {
            const string Hex = "0123456789abcdef";
            var chars = new char[32 * 8];
            for (int i = 0; i < 32; i++)
            {
                uint word = unchecked((uint)matrix[i]);
                for (int b = 0; b < 4; b++)
                {
                    byte v = (byte)((word >> (8 * b)) & 0xFFu);
                    int pos = i * 8 + b * 2;
                    chars[pos] = Hex[v >> 4];
                    chars[pos + 1] = Hex[v & 0xF];
                }
            }
            return new string(chars);
        }

        static string FormatPhysicsFloat(float v) => v == 0f ? "0" : v.ToString("G9", CultureInfo.InvariantCulture);

        static YText FlowVector2(Vector2 v)
        {
            var m = YText.Map(flow: true);
            m.Add("x", YText.Scalar(FormatPhysicsFloat(v.x)));
            m.Add("y", YText.Scalar(FormatPhysicsFloat(v.y)));
            return m;
        }

        static YText FlowVector3(Vector3 v)
        {
            var m = YText.Map(flow: true);
            m.Add("x", YText.Scalar(FormatPhysicsFloat(v.x)));
            m.Add("y", YText.Scalar(FormatPhysicsFloat(v.y)));
            m.Add("z", YText.Scalar(FormatPhysicsFloat(v.z)));
            return m;
        }

        static bool EnsureDynamicsManagerExists()
        {
            if (ProjectInfo.ReadOnly || string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return false;
            var dir = Path.Combine(ProjectInfo.ProjectPath, "ProjectSettings");
            var path = Path.Combine(dir, "DynamicsManager.asset");
            if (File.Exists(path)) return false;
            Directory.CreateDirectory(dir);
            const string defaultMatrix =
                "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff" +
                "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff" +
                "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff" +
                "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";
            var sb = new StringBuilder();
            sb.Append("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!55 &1\nPhysicsManager:\n");
            sb.Append("  m_ObjectHideFlags: 0\n");
            sb.Append("  serializedVersion: 23\n");
            sb.Append("  m_Gravity: {x: 0, y: -9.81, z: 0}\n");
            sb.Append("  m_DefaultMaterial: {fileID: 0}\n");
            sb.Append("  m_BounceThreshold: 2\n");
            sb.Append("  m_DefaultMaxDepenetrationVelocity: 10\n");
            sb.Append("  m_SleepThreshold: 0.005\n");
            sb.Append("  m_DefaultContactOffset: 0.01\n");
            sb.Append("  m_DefaultSolverIterations: 6\n");
            sb.Append("  m_DefaultSolverVelocityIterations: 1\n");
            sb.Append("  m_QueriesHitBackfaces: 0\n");
            sb.Append("  m_QueriesHitTriggers: 1\n");
            sb.Append("  m_EnableAdaptiveForce: 0\n");
            sb.Append("  m_ClothInterCollisionDistance: 0.1\n");
            sb.Append("  m_ClothInterCollisionStiffness: 0.2\n");
            sb.Append("  m_LayerCollisionMatrix: ").Append(defaultMatrix).Append('\n');
            sb.Append("  m_SimulationMode: 0\n");
            sb.Append("  m_AutoSyncTransforms: 0\n");
            sb.Append("  m_ReuseCollisionCallbacks: 0\n");
            sb.Append("  m_InvokeCollisionCallbacks: 1\n");
            sb.Append("  m_ClothInterCollisionSettingsToggle: 0\n");
            sb.Append("  m_ClothGravity: {x: 0, y: -9.81, z: 0}\n");
            sb.Append("  m_ContactPairsMode: 0\n");
            sb.Append("  m_BroadphaseType: 0\n");
            sb.Append("  m_WorldBounds:\n    m_Center: {x: 0, y: 0, z: 0}\n    m_Extent: {x: 256, y: 256, z: 256}\n");
            sb.Append("  m_WorldSubdivisions: 8\n");
            sb.Append("  m_FrictionType: 0\n");
            sb.Append("  m_EnableEnhancedDeterminism: 0\n");
            sb.Append("  m_ImprovedPatchFriction: 0\n");
            sb.Append("  m_GenerateOnTriggerStayEvents: 1\n");
            sb.Append("  m_SolverType: 0\n");
            sb.Append("  m_DefaultMaxAngularSpeed: 50\n");
            sb.Append("  m_ScratchBufferChunkCount: 4\n");
            sb.Append("  m_CurrentBackendId: 4072204805\n");
            sb.Append("  m_FastMotionThreshold: 3.4028235e+38\n");
            sb.Append("  m_SceneBuffersReleaseInterval: 0\n");
            sb.Append("  m_ReleaseSceneBuffers: 0\n");
            sb.Append("  m_LogVerbosity: 3\n");
            sb.Append("  m_IncrementalStaticBroadphase: 1\n");
            File.WriteAllText(path, sb.ToString());
            return true;
        }

        static bool EnsurePhysics2DSettingsExists()
        {
            if (ProjectInfo.ReadOnly || string.IsNullOrEmpty(ProjectInfo.ProjectPath)) return false;
            var dir = Path.Combine(ProjectInfo.ProjectPath, "ProjectSettings");
            var path = Path.Combine(dir, "Physics2DSettings.asset");
            if (File.Exists(path)) return false;
            Directory.CreateDirectory(dir);
            const string defaultMatrix =
                "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff" +
                "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff" +
                "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff" +
                "ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff";
            var sb = new StringBuilder();
            sb.Append("%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!19 &1\nPhysics2DSettings:\n");
            sb.Append("  m_ObjectHideFlags: 0\n");
            sb.Append("  serializedVersion: 6\n");
            sb.Append("  m_Gravity: {x: 0, y: -9.81}\n");
            sb.Append("  m_DefaultMaterial: {fileID: 0}\n");
            sb.Append("  m_VelocityIterations: 8\n");
            sb.Append("  m_PositionIterations: 3\n");
            sb.Append("  m_BounceThreshold: 1\n");
            sb.Append("  m_MaxLinearCorrection: 0.2\n");
            sb.Append("  m_MaxAngularCorrection: 8\n");
            sb.Append("  m_MaxTranslationSpeed: 100\n");
            sb.Append("  m_MaxRotationSpeed: 360\n");
            sb.Append("  m_BaumgarteScale: 0.2\n");
            sb.Append("  m_BaumgarteTimeOfImpactScale: 0.75\n");
            sb.Append("  m_TimeToSleep: 0.5\n");
            sb.Append("  m_LinearSleepTolerance: 0.01\n");
            sb.Append("  m_AngularSleepTolerance: 2\n");
            sb.Append("  m_DefaultContactOffset: 0.01\n");
            sb.Append("  m_ContactThreshold: 0\n");
            sb.Append("  m_SimulationMode: 0\n");
            sb.Append("  m_SimulationLayers:\n    serializedVersion: 2\n    m_Bits: 4294967295\n");
            sb.Append("  m_MaxSubStepCount: 4\n");
            sb.Append("  m_MinSubStepFPS: 30\n");
            sb.Append("  m_UseSubStepping: 0\n");
            sb.Append("  m_UseSubStepContacts: 0\n");
            sb.Append("  m_QueriesHitTriggers: 1\n");
            sb.Append("  m_QueriesStartInColliders: 1\n");
            sb.Append("  m_CallbacksOnDisable: 1\n");
            sb.Append("  m_ReuseCollisionCallbacks: 1\n");
            sb.Append("  m_AutoSyncTransforms: 0\n");
            sb.Append("  m_GizmoOptions: 10\n");
            sb.Append("  m_LayerCollisionMatrix: ").Append(defaultMatrix).Append('\n');
            File.WriteAllText(path, sb.ToString());
            return true;
        }
    }
}
