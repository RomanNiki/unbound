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
        // ── Universal SerializedObject / SerializedProperty Reader & Writer ───────────────────

        static JsonNode HandlePropertyGet(JsonElement args)
        {
            var target = RequireObject(RequireString(args, "targetId"), "targetId");
            string propPath = GetString(args, "propertyPath");
            return ReadSerializedProperties(target, propPath);
        }

        static JsonNode HandlePropertySet(JsonElement args)
        {
            var target = RequireObject(RequireString(args, "targetId"), "targetId");
            string propPath = RequireString(args, "propertyPath");
            if (!TryProp(args, "value", out var valueEl))
                throw new McpError("invalid_argument", "Missing required parameter 'value'.");

            int undoGroup = BeginToolUndo(args, $"Set {propPath}");
            var updated = WriteSerializedProperty(target, propPath, valueEl, withUndo: !EditorSession.IsPlaying);
            EndToolUndo(undoGroup);
            MarkObjectSceneDirty(target);
            return updated;
        }

        internal static JsonObject ReadSerializedProperties(Object target, string propertyPath)
        {
            using var so = new SerializedObject(target);
            so.Update();
            if (!string.IsNullOrEmpty(propertyPath))
            {
                var prop = so.FindProperty(propertyPath);
                if (prop == null)
                    throw new McpError("not_found", $"Property '{propertyPath}' was not found on {target.GetType().Name} '{target.name}'.");
                return new JsonObject
                {
                    ["targetId"] = MakeHandle(target),
                    ["targetType"] = target.GetType().FullName ?? target.GetType().Name,
                    ["propertyPath"] = prop.propertyPath,
                    ["propertyType"] = prop.propertyType.ToString(),
                    ["typeName"] = prop.type ?? "",
                    ["isArray"] = prop.isArray && prop.propertyType != SerializedPropertyType.String,
                    ["value"] = SerializePropertyValue(prop),
                };
            }

            var list = new JsonArray();
            var it = so.GetIterator();
            bool enterChildren = true;
            while (it.NextVisible(enterChildren))
            {
                enterChildren = false;
                list.Add(new JsonObject
                {
                    ["propertyPath"] = it.propertyPath,
                    ["name"] = it.name,
                    ["propertyType"] = it.propertyType.ToString(),
                    ["typeName"] = it.type ?? "",
                    ["isArray"] = it.isArray && it.propertyType != SerializedPropertyType.String,
                    ["value"] = SerializePropertyValue(it),
                });
            }
            return new JsonObject
            {
                ["targetId"] = MakeHandle(target),
                ["targetType"] = target.GetType().FullName ?? target.GetType().Name,
                ["properties"] = list,
            };
        }

        internal static JsonObject WriteSerializedProperty(Object target, string propertyPath, JsonElement valueEl, bool withUndo)
        {
            using var so = new SerializedObject(target);
            so.Update();
            var prop = so.FindProperty(propertyPath);
            if (prop == null)
                throw new McpError("not_found", $"Property '{propertyPath}' was not found on {target.GetType().Name} '{target.name}'.");

            // All validation and mutation happens on the SerializedObject buffer first;
            // ApplyModifiedProperties is ONLY called if the entire write succeeds, preventing partial state.
            ApplyJsonToProperty(prop, valueEl, propertyPath);

            bool applied = withUndo ? so.ApplyModifiedProperties() : so.ApplyModifiedPropertiesWithoutUndo();
            so.Update();
            var readBack = so.FindProperty(propertyPath);
            return new JsonObject
            {
                ["targetId"] = MakeHandle(target),
                ["propertyPath"] = propertyPath,
                ["applied"] = applied,
                ["propertyType"] = readBack != null ? readBack.propertyType.ToString() : prop.propertyType.ToString(),
                ["value"] = readBack != null ? SerializePropertyValue(readBack) : null,
            };
        }

        internal static JsonNode SerializePropertyValue(SerializedProperty prop)
        {
            if (prop == null) return null;
            if (prop.isArray && prop.propertyType != SerializedPropertyType.String)
            {
                var arr = new JsonArray();
                int count = prop.arraySize;
                for (int i = 0; i < count; i++)
                    arr.Add(SerializePropertyValue(prop.GetArrayElementAtIndex(i)));
                return arr;
            }

            switch (prop.propertyType)
            {
                case SerializedPropertyType.Integer:
                    return prop.type == "long" || prop.type == "int64" ? JsonValue.Create(prop.longValue) : JsonValue.Create(prop.intValue);
                case SerializedPropertyType.Boolean:
                    return JsonValue.Create(prop.boolValue);
                case SerializedPropertyType.Float:
                    return prop.type == "double" ? JsonValue.Create(prop.doubleValue) : JsonValue.Create(prop.floatValue);
                case SerializedPropertyType.String:
                    return JsonValue.Create(prop.stringValue ?? "");
                case SerializedPropertyType.Color:
                    return ToJson(prop.colorValue);
                case SerializedPropertyType.ObjectReference:
                    return SerializeObjectReference(prop.objectReferenceValue);
                case SerializedPropertyType.LayerMask:
                    return JsonValue.Create(prop.intValue);
                case SerializedPropertyType.Enum:
                {
                    var names = prop.enumNames;
                    int idx = prop.enumValueIndex;
                    string name = (names != null && idx >= 0 && idx < names.Length) ? names[idx] : null;
                    return new JsonObject
                    {
                        ["index"] = idx,
                        ["value"] = prop.intValue,
                        ["name"] = name,
                    };
                }
                case SerializedPropertyType.Vector2:
                    return ToJson(prop.vector2Value);
                case SerializedPropertyType.Vector3:
                    return ToJson(prop.vector3Value);
                case SerializedPropertyType.Vector4:
                    return ToJson(prop.vector4Value);
                case SerializedPropertyType.Rect:
                    return ToJson(prop.rectValue);
                case SerializedPropertyType.ArraySize:
                    return JsonValue.Create(prop.intValue);
                case SerializedPropertyType.Character:
                    return JsonValue.Create(((char)prop.intValue).ToString());
                case SerializedPropertyType.AnimationCurve:
                    return SerializeAnimationCurve(prop.animationCurveValue);
                case SerializedPropertyType.Bounds:
                    return ToJson(prop.boundsValue);
                case SerializedPropertyType.Gradient:
                    return SerializeGradient(prop.gradientValue);
                case SerializedPropertyType.Quaternion:
                    return ToJson(prop.quaternionValue);
                case SerializedPropertyType.Vector2Int:
                    return ToJson(prop.vector2IntValue);
                case SerializedPropertyType.Vector3Int:
                    return ToJson(prop.vector3IntValue);
                case SerializedPropertyType.RectInt:
                    return ToJson(prop.rectIntValue);
                case SerializedPropertyType.BoundsInt:
                    return ToJson(prop.boundsIntValue);
                case SerializedPropertyType.Hash128:
                    return JsonValue.Create(prop.hash128Value.ToString());
                case SerializedPropertyType.Generic:
                case SerializedPropertyType.ManagedReference:
                {
                    var obj = new JsonObject();
                    var child = prop.Copy();
                    var end = prop.GetEndProperty();
                    if (child.Next(true))
                    {
                        int childDepth = prop.depth + 1;
                        while (!SerializedProperty.EqualContents(child, end))
                        {
                            if (child.depth == childDepth)
                                obj[child.name] = SerializePropertyValue(child);
                            if (!child.Next(false)) break;
                        }
                    }
                    return obj;
                }
                default:
                    return JsonValue.Create(prop.propertyType.ToString());
            }
        }

        static JsonNode SerializeObjectReference(Object obj)
        {
            if (obj == null || obj.m_Destroyed) return null;
            string assetPath = null;
            string guid = null;
            if (AssetDatabaseRuntime.TryGetLocation(obj, out var locGuid, out _))
            {
                guid = locGuid;
                try { assetPath = AssetDatabase.GetAssetPath(obj); }
                catch { }
            }
            else if (!string.IsNullOrEmpty(ProjectInfo.ProjectPath))
            {
                try
                {
                    assetPath = AssetDatabase.GetAssetPath(obj);
                    if (!string.IsNullOrEmpty(assetPath))
                        guid = AssetDatabase.AssetPathToGUID(assetPath);
                }
                catch { }
            }
            return new JsonObject
            {
                ["id"] = MakeHandle(obj),
                ["instanceId"] = obj.GetInstanceID(),
                ["name"] = obj.name ?? "",
                ["type"] = obj.GetType().FullName ?? obj.GetType().Name,
                ["assetPath"] = string.IsNullOrEmpty(assetPath) ? null : assetPath,
                ["guid"] = string.IsNullOrEmpty(guid) ? null : guid,
            };
        }

        static JsonObject SerializeAnimationCurve(AnimationCurve curve)
        {
            if (curve == null) return null;
            var keysArr = new JsonArray();
            foreach (var k in curve.keys)
            {
                keysArr.Add(new JsonObject
                {
                    ["time"] = k.time,
                    ["value"] = k.value,
                    ["inTangent"] = k.inTangent,
                    ["outTangent"] = k.outTangent,
                    ["inWeight"] = k.inWeight,
                    ["outWeight"] = k.outWeight,
                    ["weightedMode"] = k.weightedMode.ToString(),
                });
            }
            return new JsonObject
            {
                ["preWrapMode"] = curve.preWrapMode.ToString(),
                ["postWrapMode"] = curve.postWrapMode.ToString(),
                ["keys"] = keysArr,
            };
        }

        static JsonObject SerializeGradient(Gradient g)
        {
            if (g == null) return null;
            var colorKeys = new JsonArray();
            foreach (var ck in g.colorKeys)
                colorKeys.Add(new JsonObject { ["color"] = ToJson(ck.color), ["time"] = ck.time });
            var alphaKeys = new JsonArray();
            foreach (var ak in g.alphaKeys)
                alphaKeys.Add(new JsonObject { ["alpha"] = ak.alpha, ["time"] = ak.time });
            return new JsonObject
            {
                ["mode"] = g.mode.ToString(),
                ["colorKeys"] = colorKeys,
                ["alphaKeys"] = alphaKeys,
            };
        }

        internal static void ApplyJsonToProperty(SerializedProperty prop, JsonElement val, string path)
        {
            if (prop.isArray && prop.propertyType != SerializedPropertyType.String)
            {
                if (val.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", $"Property '{path}' is an array/list and requires a JSON array value.");
                int len = val.GetArrayLength();
                prop.arraySize = len;
                for (int i = 0; i < len; i++)
                {
                    var elem = prop.GetArrayElementAtIndex(i);
                    ApplyJsonToProperty(elem, val[i], $"{path}[{i}]");
                }
                return;
            }

            switch (prop.propertyType)
            {
                case SerializedPropertyType.Integer:
                case SerializedPropertyType.ArraySize:
                case SerializedPropertyType.LayerMask:
                {
                    if (val.ValueKind != JsonValueKind.Number)
                        throw new McpError("type_mismatch", $"Property '{path}' expects an integer.");
                    if (val.TryGetInt64(out long l))
                    {
                        if (prop.type == "long" || prop.type == "int64") prop.longValue = l;
                        else prop.intValue = checked((int)l);
                    }
                    else
                    {
                        throw new McpError("type_mismatch", $"Property '{path}' expects an integer (got floating-point number).");
                    }
                    break;
                }
                case SerializedPropertyType.Boolean:
                {
                    if (val.ValueKind == JsonValueKind.True) prop.boolValue = true;
                    else if (val.ValueKind == JsonValueKind.False) prop.boolValue = false;
                    else throw new McpError("type_mismatch", $"Property '{path}' expects a boolean.");
                    break;
                }
                case SerializedPropertyType.Float:
                {
                    if (val.ValueKind != JsonValueKind.Number)
                        throw new McpError("type_mismatch", $"Property '{path}' expects a number.");
                    if (prop.type == "double") prop.doubleValue = val.GetDouble();
                    else prop.floatValue = val.GetSingle();
                    break;
                }
                case SerializedPropertyType.String:
                {
                    if (val.ValueKind == JsonValueKind.Null) prop.stringValue = "";
                    else if (val.ValueKind == JsonValueKind.String) prop.stringValue = val.GetString() ?? "";
                    else throw new McpError("type_mismatch", $"Property '{path}' expects a string.");
                    break;
                }
                case SerializedPropertyType.Character:
                {
                    if (val.ValueKind == JsonValueKind.String && (val.GetString()?.Length ?? 0) == 1)
                        prop.intValue = val.GetString()[0];
                    else if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int ch))
                        prop.intValue = ch;
                    else
                        throw new McpError("type_mismatch", $"Property '{path}' expects a single character or int.");
                    break;
                }
                case SerializedPropertyType.Enum:
                {
                    if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int ev))
                    {
                        prop.intValue = ev;
                    }
                    else if (val.ValueKind == JsonValueKind.String)
                    {
                        string ename = val.GetString() ?? "";
                        var names = prop.enumNames;
                        int idx = -1;
                        if (names != null)
                        {
                            for (int i = 0; i < names.Length; i++)
                                if (string.Equals(names[i], ename, StringComparison.OrdinalIgnoreCase))
                                { idx = i; break; }
                        }
                        if (idx < 0)
                            throw new McpError("invalid_argument", $"Enum value '{ename}' is not valid for '{path}'. Valid values: [{string.Join(", ", names ?? Array.Empty<string>())}].");
                        prop.enumValueIndex = idx;
                    }
                    else if (val.ValueKind == JsonValueKind.Object)
                    {
                        if (TryProp(val, "name", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                            ApplyJsonToProperty(prop, nEl, path);
                        else if (TryProp(val, "value", out var vEl) && vEl.ValueKind == JsonValueKind.Number)
                            prop.intValue = vEl.GetInt32();
                        else if (TryProp(val, "index", out var iEl) && iEl.ValueKind == JsonValueKind.Number)
                            prop.enumValueIndex = iEl.GetInt32();
                        else
                            throw new McpError("type_mismatch", $"Enum property '{path}' expects a string name, integer, or {{name|value|index}}.");
                    }
                    else
                    {
                        throw new McpError("type_mismatch", $"Enum property '{path}' expects a string name or integer.");
                    }
                    break;
                }
                case SerializedPropertyType.Vector2:
                    prop.vector2Value = ParseVector2(val, path);
                    break;
                case SerializedPropertyType.Vector3:
                    prop.vector3Value = ParseVector3(val, path);
                    break;
                case SerializedPropertyType.Vector4:
                    prop.vector4Value = ParseVector4(val, path);
                    break;
                case SerializedPropertyType.Vector2Int:
                {
                    if (val.ValueKind == JsonValueKind.Array && val.GetArrayLength() == 2)
                        prop.vector2IntValue = new Vector2Int(ReadInt(val[0], path), ReadInt(val[1], path));
                    else if (val.ValueKind == JsonValueKind.Object)
                        prop.vector2IntValue = new Vector2Int(GetInt(val, "x") ?? 0, GetInt(val, "y") ?? 0);
                    else throw new McpError("type_mismatch", $"'{path}' must be [x, y] or {{x, y}} integers.");
                    break;
                }
                case SerializedPropertyType.Vector3Int:
                {
                    if (val.ValueKind == JsonValueKind.Array && val.GetArrayLength() == 3)
                        prop.vector3IntValue = new Vector3Int(ReadInt(val[0], path), ReadInt(val[1], path), ReadInt(val[2], path));
                    else if (val.ValueKind == JsonValueKind.Object)
                        prop.vector3IntValue = new Vector3Int(GetInt(val, "x") ?? 0, GetInt(val, "y") ?? 0, GetInt(val, "z") ?? 0);
                    else throw new McpError("type_mismatch", $"'{path}' must be [x, y, z] or {{x, y, z}} integers.");
                    break;
                }
                case SerializedPropertyType.Quaternion:
                    prop.quaternionValue = ParseQuaternion(val, path);
                    break;
                case SerializedPropertyType.Color:
                    prop.colorValue = ParseColor(val, path);
                    break;
                case SerializedPropertyType.Rect:
                {
                    if (val.ValueKind == JsonValueKind.Object)
                        prop.rectValue = new Rect(GetFloat(val, "x") ?? 0f, GetFloat(val, "y") ?? 0f, GetFloat(val, "width") ?? 0f, GetFloat(val, "height") ?? 0f);
                    else if (val.ValueKind == JsonValueKind.Array && val.GetArrayLength() == 4)
                        prop.rectValue = new Rect(ReadFloat(val[0], path), ReadFloat(val[1], path), ReadFloat(val[2], path), ReadFloat(val[3], path));
                    else throw new McpError("type_mismatch", $"'{path}' must be {{x, y, width, height}} or [x, y, width, height].");
                    break;
                }
                case SerializedPropertyType.RectInt:
                {
                    if (val.ValueKind == JsonValueKind.Object)
                        prop.rectIntValue = new RectInt(GetInt(val, "x") ?? 0, GetInt(val, "y") ?? 0, GetInt(val, "width") ?? 0, GetInt(val, "height") ?? 0);
                    else if (val.ValueKind == JsonValueKind.Array && val.GetArrayLength() == 4)
                        prop.rectIntValue = new RectInt(ReadInt(val[0], path), ReadInt(val[1], path), ReadInt(val[2], path), ReadInt(val[3], path));
                    else throw new McpError("type_mismatch", $"'{path}' must be {{x, y, width, height}} or [x, y, width, height] integers.");
                    break;
                }
                case SerializedPropertyType.Bounds:
                {
                    if (val.ValueKind != JsonValueKind.Object)
                        throw new McpError("type_mismatch", $"'{path}' must be {{center: [x,y,z], size: [x,y,z]}}.");
                    var center = GetVector3(val, "center") ?? Vector3.zero;
                    var size = GetVector3(val, "size") ?? Vector3.zero;
                    prop.boundsValue = new Bounds(center, size);
                    break;
                }
                case SerializedPropertyType.BoundsInt:
                {
                    if (val.ValueKind != JsonValueKind.Object)
                        throw new McpError("type_mismatch", $"'{path}' must be {{position: [x,y,z], size: [x,y,z]}}.");
                    var pos = TryProp(val, "position", out var pEl) ? ParseVector3Int(pEl, path + ".position") : Vector3Int.zero;
                    var sz = TryProp(val, "size", out var sEl) ? ParseVector3Int(sEl, path + ".size") : Vector3Int.zero;
                    prop.boundsIntValue = new BoundsInt(pos, sz);
                    break;
                }
                case SerializedPropertyType.AnimationCurve:
                    prop.animationCurveValue = ParseAnimationCurve(val, path);
                    break;
                case SerializedPropertyType.Gradient:
                    prop.gradientValue = ParseGradient(val, path);
                    break;
                case SerializedPropertyType.Hash128:
                {
                    if (val.ValueKind != JsonValueKind.String)
                        throw new McpError("type_mismatch", $"'{path}' expects a hex Hash128 string.");
                    prop.hash128Value = Hash128.Parse(val.GetString() ?? "");
                    break;
                }
                case SerializedPropertyType.ObjectReference:
                    prop.objectReferenceValue = ResolveObjectReferenceValue(val, path, prop.UnboundNode?.ClrType);
                    break;
                case SerializedPropertyType.Generic:
                case SerializedPropertyType.ManagedReference:
                {
                    if (val.ValueKind != JsonValueKind.Object)
                        throw new McpError("type_mismatch", $"Struct/object property '{path}' requires a JSON object.");
                    foreach (var field in val.EnumerateObject())
                    {
                        var rel = prop.FindPropertyRelative(field.Name);
                        if (rel == null)
                            throw new McpError("not_found", $"Nested property '{field.Name}' was not found on '{path}'.");
                        ApplyJsonToProperty(rel, field.Value, $"{path}.{field.Name}");
                    }
                    break;
                }
                default:
                    throw new McpError("unsupported", $"Setting property '{path}' of type '{prop.propertyType}' is not supported.");
            }
        }

        static Vector3Int ParseVector3Int(JsonElement val, string label)
        {
            if (val.ValueKind == JsonValueKind.Array && val.GetArrayLength() == 3)
                return new Vector3Int(ReadInt(val[0], label), ReadInt(val[1], label), ReadInt(val[2], label));
            if (val.ValueKind == JsonValueKind.Object)
                return new Vector3Int(GetInt(val, "x") ?? 0, GetInt(val, "y") ?? 0, GetInt(val, "z") ?? 0);
            throw new McpError("type_mismatch", $"'{label}' must be [x, y, z] or {{x, y, z}} integers.");
        }

        static AnimationCurve ParseAnimationCurve(JsonElement val, string path)
        {
            if (val.ValueKind != JsonValueKind.Object)
                throw new McpError("type_mismatch", $"AnimationCurve '{path}' must be an object with 'keys' array.");
            var keys = new List<Keyframe>();
            if (TryProp(val, "keys", out var keysEl))
            {
                if (keysEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", $"'{path}.keys' must be an array.");
                foreach (var k in keysEl.EnumerateArray())
                {
                    float time = GetFloat(k, "time") ?? 0f;
                    float v = GetFloat(k, "value") ?? 0f;
                    float inT = GetFloat(k, "inTangent") ?? 0f;
                    float outT = GetFloat(k, "outTangent") ?? 0f;
                    var kf = new Keyframe(time, v, inT, outT);
                    if (GetFloat(k, "inWeight") is float iw) kf.inWeight = iw;
                    if (GetFloat(k, "outWeight") is float ow) kf.outWeight = ow;
                    if (GetString(k, "weightedMode") is string wm && Enum.TryParse<WeightedMode>(wm, true, out var parsedWm))
                        kf.weightedMode = parsedWm;
                    keys.Add(kf);
                }
            }
            var curve = new AnimationCurve(keys.ToArray());
            if (GetString(val, "preWrapMode") is string pre && Enum.TryParse<WrapMode>(pre, true, out var preMode))
                curve.preWrapMode = preMode;
            if (GetString(val, "postWrapMode") is string post && Enum.TryParse<WrapMode>(post, true, out var postMode))
                curve.postWrapMode = postMode;
            return curve;
        }

        static Gradient ParseGradient(JsonElement val, string path)
        {
            if (val.ValueKind != JsonValueKind.Object)
                throw new McpError("type_mismatch", $"Gradient '{path}' must be an object with 'colorKeys' and/or 'alphaKeys'.");
            var colorKeys = new List<GradientColorKey>();
            var alphaKeys = new List<GradientAlphaKey>();
            if (TryProp(val, "colorKeys", out var ckEl))
            {
                if (ckEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", $"'{path}.colorKeys' must be an array.");
                foreach (var k in ckEl.EnumerateArray())
                {
                    var col = TryProp(k, "color", out var cEl) ? ParseColor(cEl, path + ".colorKeys.color") : Color.white;
                    float time = GetFloat(k, "time") ?? 0f;
                    colorKeys.Add(new GradientColorKey(col, time));
                }
            }
            if (TryProp(val, "alphaKeys", out var akEl))
            {
                if (akEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", $"'{path}.alphaKeys' must be an array.");
                foreach (var k in akEl.EnumerateArray())
                {
                    float alpha = GetFloat(k, "alpha") ?? 1f;
                    float time = GetFloat(k, "time") ?? 0f;
                    alphaKeys.Add(new GradientAlphaKey(alpha, time));
                }
            }
            if (colorKeys.Count == 0)
            {
                colorKeys.Add(new GradientColorKey(Color.white, 0f));
                colorKeys.Add(new GradientColorKey(Color.white, 1f));
            }
            if (alphaKeys.Count == 0)
            {
                alphaKeys.Add(new GradientAlphaKey(1f, 0f));
                alphaKeys.Add(new GradientAlphaKey(1f, 1f));
            }
            var g = new Gradient();
            g.SetKeys(colorKeys.ToArray(), alphaKeys.ToArray());
            if (GetString(val, "mode") is string modeStr && Enum.TryParse<GradientMode>(modeStr, true, out var gMode))
                g.mode = gMode;
            return g;
        }

        static Object LoadAssetForReference(string assetPath, string subAssetName, Type expectedType, string propPath)
        {
            string normalized = assetPath.Replace('\\', '/');
            if (!string.IsNullOrEmpty(subAssetName))
            {
                var all = AssetDatabase.LoadAllAssetsAtPath(normalized);
                Object matched = null;
                foreach (var obj in all)
                {
                    if (obj == null || obj.m_Destroyed) continue;
                    if (expectedType != null && !expectedType.IsInstanceOfType(obj)) continue;
                    if (string.Equals(obj.name, subAssetName, StringComparison.Ordinal))
                        return obj;
                    if (matched == null && string.Equals(obj.name, subAssetName, StringComparison.OrdinalIgnoreCase))
                        matched = obj;
                }
                if (matched != null) return matched;
                throw new McpError("not_found", $"Sub-asset '{subAssetName}' was not found in '{normalized}' for property '{propPath}'.");
            }

            if (expectedType != null && typeof(Object).IsAssignableFrom(expectedType) && expectedType != typeof(Object))
            {
                var typed = AssetDatabase.LoadAssetAtPath(normalized, expectedType);
                if (typed != null) return typed;
            }

            var main = AssetDatabase.LoadMainAssetAtPath(normalized);
            if (main == null)
                throw new McpError("not_found", $"No asset found at '{normalized}' for property '{propPath}'.");
            return main;
        }

        static Object CoerceObjectReferenceForExpectedType(Object resolved, Type expectedType, string propPath)
        {
            if (resolved == null || expectedType == null || expectedType == typeof(Object))
                return resolved;
            if (expectedType.IsInstanceOfType(resolved))
                return resolved;
            if (resolved is GameObject go && typeof(Component).IsAssignableFrom(expectedType))
            {
                var comp = go.GetComponent(expectedType);
                if (comp != null && !comp.m_Destroyed)
                    return comp;
                throw new McpError(
                    "type_mismatch",
                    $"Property '{propPath}' expects '{expectedType.Name}', but GameObject '{go.name}' does not have a '{expectedType.Name}' component.");
            }
            if (resolved is Component srcComp && expectedType == typeof(GameObject) && srcComp.gameObject != null)
                return srcComp.gameObject;
            throw new McpError(
                "type_mismatch",
                $"Property '{propPath}' expects '{expectedType.Name}', but resolved value is '{resolved.GetType().Name}'.");
        }

        static Object ResolveObjectReferenceValue(JsonElement val, string path, Type expectedType = null)
        {
            if (val.ValueKind == JsonValueKind.Null) return null;
            if (val.ValueKind == JsonValueKind.String)
            {
                string s = val.GetString() ?? "";
                if (string.IsNullOrEmpty(s)) return null;
                if (s.StartsWith("go:", StringComparison.Ordinal) || s.StartsWith("comp:", StringComparison.Ordinal)
                    || s.StartsWith("obj:", StringComparison.Ordinal) || s.StartsWith("GlobalObjectId_V1-", StringComparison.Ordinal))
                    return CoerceObjectReferenceForExpectedType(RequireObject(s, path), expectedType, path);
                if (s.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) || s.StartsWith("Packages/", StringComparison.OrdinalIgnoreCase))
                {
                    SplitAssetAndSubAssetSpec(s, out string assetPath, out string subName);
                    return CoerceObjectReferenceForExpectedType(LoadAssetForReference(assetPath, subName, expectedType, path), expectedType, path);
                }
                // Try GUID lookup.
                var guidPath = AssetDatabase.GUIDToAssetPath(s);
                if (!string.IsNullOrEmpty(guidPath))
                    return CoerceObjectReferenceForExpectedType(LoadAssetForReference(guidPath, null, expectedType, path), expectedType, path);
                return CoerceObjectReferenceForExpectedType(RequireObject(s, path), expectedType, path);
            }
            if (val.ValueKind == JsonValueKind.Number && val.TryGetInt32(out int id))
            {
                if (id == 0) return null;
                return CoerceObjectReferenceForExpectedType(RequireObject(id.ToString(CultureInfo.InvariantCulture), path), expectedType, path);
            }
            if (val.ValueKind == JsonValueKind.Object)
            {
                if (GetString(val, "id") is string handle && !string.IsNullOrEmpty(handle))
                    return CoerceObjectReferenceForExpectedType(RequireObject(handle, path), expectedType, path);
                string assetPath = GetString(val, "assetPath");
                string subName = GetString(val, "subAssetName");
                if (string.IsNullOrEmpty(assetPath) && GetString(val, "guid") is string guid && !string.IsNullOrEmpty(guid))
                    assetPath = AssetDatabase.GUIDToAssetPath(guid);
                if (!string.IsNullOrEmpty(assetPath))
                {
                    if (string.IsNullOrEmpty(subName))
                        SplitAssetAndSubAssetSpec(assetPath, out assetPath, out subName);
                    string subTypeName = GetString(val, "type");
                    Type reqType = !string.IsNullOrEmpty(subTypeName)
                        ? ResolveType(subTypeName, typeof(Object))
                        : expectedType;
                    return CoerceObjectReferenceForExpectedType(LoadAssetForReference(assetPath, subName, reqType, path), expectedType, path);
                }
                throw new McpError("invalid_argument", $"ObjectReference for '{path}' must specify 'id', 'assetPath', or 'guid'.");
            }
            throw new McpError("type_mismatch", $"Property '{path}' expects null, an object handle, an asset path, a GUID, or {{id|assetPath|guid}}.");
        }
    }
}
