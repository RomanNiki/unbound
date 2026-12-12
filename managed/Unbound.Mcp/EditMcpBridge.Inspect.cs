using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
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
        static readonly List<EditModeView.PickHit> s_McpRaycastHits = new List<EditModeView.PickHit>(64);

        // ── Section 9: Introspection, Spatial Reasoning & Runtime Telemetry ───────────────────

        static JsonNode HandleTypeInspect(JsonElement args)
        {
            string typeName = GetString(args, "typeName");
            string targetId = GetString(args, "targetId");
            string assetPath = GetString(args, "assetPath")?.Replace('\\', '/');
            bool includeHidden = GetBool(args, "includeHidden") ?? false;

            if (string.IsNullOrWhiteSpace(typeName) && string.IsNullOrWhiteSpace(targetId) && string.IsNullOrWhiteSpace(assetPath))
                throw new McpError("invalid_argument", "Provide at least one of 'typeName', 'targetId', or 'assetPath'.");

            Object liveTarget = null;
            Type targetType;
            if (!string.IsNullOrWhiteSpace(targetId))
            {
                liveTarget = RequireObject(targetId, "targetId");
                targetType = liveTarget.GetType();
            }
            else if (!string.IsNullOrWhiteSpace(assetPath))
            {
                assetPath = ValidateProjectAssetPath(assetPath, "assetPath");
                liveTarget = AssetDatabase.LoadMainAssetAtPath(assetPath);
                if (liveTarget == null)
                    throw new McpError("not_found", $"Could not load asset at '{assetPath}'.");
                targetType = liveTarget.GetType();
            }
            else
            {
                targetType = ResolveType(typeName, typeof(Object));
            }

            // Create an isolated default template instance when possible so callers always receive true default values.
            Object defaultObj = null;
            GameObject tempGo = null;
            try
            {
                TryCreateTempInspectInstance(targetType, out defaultObj, out tempGo);

                var inspectTarget = liveTarget ?? defaultObj;
                JsonArray properties;
                if (inspectTarget != null)
                {
                    using var liveSo = new SerializedObject(inspectTarget);
                    liveSo.Update();
                    SerializedObject defaultSo = null;
                    try
                    {
                        if (liveTarget != null && defaultObj != null)
                        {
                            defaultSo = new SerializedObject(defaultObj);
                            defaultSo.Update();
                        }
                        properties = BuildTypeInspectProperties(liveSo, defaultSo, includeHidden, hasLiveTarget: liveTarget != null);
                    }
                    finally
                    {
                        defaultSo?.Dispose();
                    }
                }
                else
                {
                    properties = BuildReflectionFallbackProperties(targetType, includeHidden);
                }

                var result = new JsonObject
                {
                    ["typeName"] = targetType.FullName ?? targetType.Name,
                    ["shortName"] = targetType.Name,
                    ["baseType"] = targetType.BaseType?.FullName,
                    ["isComponent"] = typeof(Component).IsAssignableFrom(targetType),
                    ["isMonoBehaviour"] = typeof(MonoBehaviour).IsAssignableFrom(targetType),
                    ["isScriptableObject"] = typeof(ScriptableObject).IsAssignableFrom(targetType),
                    ["isAbstract"] = targetType.IsAbstract,
                    ["propertyCount"] = properties.Count,
                    ["properties"] = properties,
                };

                if (liveTarget != null)
                {
                    result["targetId"] = MakeHandle(liveTarget);
                    result["targetName"] = liveTarget.name ?? "";
                    if (!string.IsNullOrEmpty(assetPath))
                        result["assetPath"] = assetPath;
                    if (liveTarget is GameObject go)
                    {
                        var comps = new JsonArray();
                        for (int i = 0; i < go.m_Components.Count; i++)
                        {
                            var c = go.m_Components[i];
                            if (c == null || c.m_Destroyed) continue;
                            comps.Add(SerializeComponentSummary(c, i));
                        }
                        result["components"] = comps;
                    }
                }

                return result;
            }
            finally
            {
                DestroyTempInspectObjectsSilently(defaultObj, tempGo);
            }
        }

        static void DestroyTempInspectObjectsSilently(Object defaultObj, GameObject tempGo)
        {
            if (tempGo != null && !tempGo.m_Destroyed)
            {
                // Destroy silently without firing user OnDisable/OnDestroy callbacks or hierarchy notifications.
                var comps = tempGo.m_Components;
                for (int i = comps.Count - 1; i >= 0; i--)
                {
                    var c = comps[i];
                    if (c != null && !c.m_Destroyed) c.MarkDestroyed();
                }
                SceneRegistry.RemoveRoot(tempGo);
                tempGo.MarkDestroyed();
            }
            else if (defaultObj != null && !defaultObj.m_Destroyed)
            {
                defaultObj.MarkDestroyed();
            }
        }

        static void TryCreateTempInspectInstance(Type type, out Object instance, out GameObject tempHost)
        {
            instance = null;
            tempHost = null;
            if (type == null || type.IsAbstract || type.IsInterface || type.IsGenericTypeDefinition || type.ContainsGenericParameters)
                return;

            try
            {
                if (type == typeof(GameObject))
                {
                    tempHost = GameObject.CreateDetached("__UnboundInspectTemp");
                    tempHost.m_IsActive = false;
                    instance = tempHost;
                    return;
                }
                if (typeof(Component).IsAssignableFrom(type))
                {
                    // Base/native-abstract component types cannot be instantiated directly; fall back to reflection.
                    if (type == typeof(Component) || type == typeof(Behaviour) || type == typeof(MonoBehaviour)
                        || Compat.NativeComponentIsAbstract(type))
                        return;

                    tempHost = GameObject.CreateDetached("__UnboundInspectTemp");
                    tempHost.m_IsActive = false;
                    if (type == typeof(Transform))
                    {
                        instance = tempHost.m_Transform;
                        return;
                    }
                    // ComponentFactory.Create skips Awake/OnEnable/OnValidate/Lifecycle hooks completely.
                    var added = ComponentFactory.Create(type, tempHost, deserializing: true);
                    if (added != null)
                    {
                        added.hideFlags = HideFlags.HideAndDontSave;
                        tempHost.AddComponentToList(added);
                        instance = added;
                        return;
                    }
                    DestroyTempInspectObjectsSilently(null, tempHost);
                    tempHost = null;
                    return;
                }
                if (typeof(ScriptableObject).IsAssignableFrom(type))
                {
                    if (type == typeof(ScriptableObject)) return;
                    var so = ScriptableObject.CreateInstanceWithoutCallbacks(type);
                    if (so != null)
                    {
                        so.hideFlags = HideFlags.HideAndDontSave;
                        instance = so;
                    }
                    return;
                }
                if (type == typeof(Material))
                {
                    var shader = Shader.Find("Standard") ?? Shader.Find("Unlit/Color");
                    if (shader != null)
                    {
                        var mat = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                        instance = mat;
                    }
                    return;
                }
                if (type == typeof(AnimationClip))
                {
                    instance = new AnimationClip { hideFlags = HideFlags.HideAndDontSave };
                }
            }
            catch
            {
                DestroyTempInspectObjectsSilently(instance, tempHost);
                tempHost = null;
                instance = null;
            }
        }

        static JsonArray BuildTypeInspectProperties(SerializedObject so, SerializedObject defaultSo, bool includeHidden, bool hasLiveTarget)
        {
            var list = new JsonArray();
            var root = so.m_UnboundRoot;
            if (root == null) return list;

            foreach (var child in root.Children)
                AppendInspectedNode(so, defaultSo, child, includeHidden, hasLiveTarget, list, depth: 0);

            return list;
        }

        static bool IsInternalSkippedProperty(string name) =>
            name == "m_ObjectHideFlags"
            || name == "m_CorrespondingSourceObject"
            || name == "m_PrefabInstance"
            || name == "m_PrefabAsset"
            || name == "m_GameObject"
            || name == "m_EditorHideFlags"
            || name == "m_EditorClassIdentifier";

        static void AppendInspectedNode(
            SerializedObject so,
            SerializedObject defaultSo,
            SerializedNode node,
            bool includeHidden,
            bool hasLiveTarget,
            JsonArray output,
            int depth)
        {
            if (node == null || depth > 6) return;
            if (!includeHidden && (node.Hidden || IsInternalSkippedProperty(node.Name)))
                return;

            var field = (node.Accessor as FieldAccessor)?.Field;
            bool fieldHidden = field != null && field.IsDefined(typeof(HideInInspector), inherit: true);
            if (!includeHidden && fieldHidden)
                return;

            var prop = so.FindProperty(node.Path);
            if (prop == null) return;

            bool isArray = prop.isArray && prop.propertyType != SerializedPropertyType.String;
            var entry = new JsonObject
            {
                ["propertyPath"] = prop.propertyPath,
                ["name"] = node.Name ?? prop.name ?? "",
                ["displayName"] = node.DisplayName ?? prop.displayName ?? "",
                ["propertyType"] = prop.propertyType.ToString(),
                ["typeName"] = prop.type ?? node.TypeName ?? "",
                ["isArray"] = isArray,
                ["readOnly"] = node.ReadOnly,
                ["hideInInspector"] = node.Hidden || fieldHidden,
            };

            if (isArray && node.ElementType != null)
            {
                entry["elementType"] = node.ElementType.FullName ?? node.ElementType.Name;
                if (node.ElementType.IsEnum)
                    PopulateEnumMetadata(entry, node.ElementType, null);
            }

            if (prop.propertyType == SerializedPropertyType.ObjectReference)
            {
                var refType = node.ClrType ?? field?.FieldType;
                if (refType != null)
                    entry["objectReferenceType"] = refType.FullName ?? refType.Name;
            }

            if (prop.propertyType == SerializedPropertyType.Enum)
            {
                PopulateEnumMetadata(entry, node.ClrType ?? field?.FieldType, prop);
            }

            PopulateAttributeMetadata(entry, field, node.Tooltip);

            JsonNode currentVal = SerializePropertyValue(prop);
            if (hasLiveTarget)
            {
                entry["currentValue"] = currentVal;
                if (defaultSo != null)
                {
                    var defProp = defaultSo.FindProperty(node.Path);
                    entry["defaultValue"] = defProp != null ? SerializePropertyValue(defProp) : null;
                }
            }
            else
            {
                entry["defaultValue"] = currentVal;
            }

            // Include nested struct/class children so agents discover exact dotted paths (e.g. "settings.speed").
            if (!isArray
                && (prop.propertyType == SerializedPropertyType.Generic || prop.propertyType == SerializedPropertyType.ManagedReference)
                && node.Children.Count > 0
                && depth < 5)
            {
                var childrenArr = new JsonArray();
                foreach (var sub in node.Children)
                    AppendInspectedNode(so, defaultSo, sub, includeHidden, hasLiveTarget, childrenArr, depth + 1);
                if (childrenArr.Count > 0)
                    entry["children"] = childrenArr;
            }

            output.Add(entry);
        }

        static void PopulateEnumMetadata(JsonObject entry, Type enumType, SerializedProperty prop)
        {
            var namesArr = new JsonArray();
            var valuesArr = new JsonArray();
            if (enumType != null && enumType.IsEnum)
            {
                var names = Enum.GetNames(enumType);
                var vals = Enum.GetValues(enumType);
                bool isUlong = Enum.GetUnderlyingType(enumType) == typeof(ulong);
                for (int i = 0; i < names.Length; i++)
                {
                    namesArr.Add(names[i]);
                    if (isUlong) valuesArr.Add(Convert.ToUInt64(vals.GetValue(i)));
                    else valuesArr.Add(Convert.ToInt64(vals.GetValue(i)));
                }
            }
            else if (prop != null && prop.enumNames != null)
            {
                var names = prop.enumNames;
                for (int i = 0; i < names.Length; i++)
                {
                    namesArr.Add(names[i]);
                    valuesArr.Add(i);
                }
            }

            if (namesArr.Count > 0)
            {
                entry["enumNames"] = namesArr;
                entry["enumValues"] = valuesArr;
            }
        }

        static void PopulateAttributeMetadata(JsonObject entry, FieldInfo field, string nodeTooltip)
        {
            string tooltip = nodeTooltip;
            if (field != null)
            {
                if (field.GetCustomAttribute<RangeAttribute>(inherit: true) is RangeAttribute range)
                {
                    entry["range"] = new JsonObject
                    {
                        ["min"] = range.min,
                        ["max"] = range.max,
                    };
                }
                if (field.GetCustomAttribute<MinAttribute>(inherit: true) is MinAttribute minAttr)
                    entry["min"] = minAttr.min;
                if (string.IsNullOrEmpty(tooltip) && field.GetCustomAttribute<TooltipAttribute>(inherit: true) is TooltipAttribute tipAttr)
                    tooltip = tipAttr.tooltip;
                if (field.GetCustomAttribute<HeaderAttribute>(inherit: true) is HeaderAttribute headerAttr)
                    entry["header"] = headerAttr.header ?? "";
                if (field.GetCustomAttribute<MultilineAttribute>(inherit: true) is MultilineAttribute multiAttr)
                    entry["multilineLines"] = multiAttr.lines;
                if (field.GetCustomAttribute<TextAreaAttribute>(inherit: true) is TextAreaAttribute textArea)
                {
                    entry["textArea"] = new JsonObject
                    {
                        ["minLines"] = textArea.minLines,
                        ["maxLines"] = textArea.maxLines,
                    };
                }
                if (field.GetCustomAttribute<ColorUsageAttribute>(inherit: true) is ColorUsageAttribute colorUsage)
                {
                    entry["colorUsage"] = new JsonObject
                    {
                        ["showAlpha"] = colorUsage.showAlpha,
                        ["hdr"] = colorUsage.hdr,
                    };
                }
            }
            if (!string.IsNullOrEmpty(tooltip))
                entry["tooltip"] = tooltip;
        }

        static JsonArray BuildReflectionFallbackProperties(Type type, bool includeHidden)
        {
            var list = new JsonArray();
            foreach (var member in SerializationRules.Members(type))
            {
                var field = member.Field;
                if (field == null) continue;
                bool hidden = field.IsDefined(typeof(HideInInspector), inherit: true);
                if (!includeHidden && hidden) continue;

                var ft = field.FieldType;
                bool isArray = ft.IsArray || (ft.IsGenericType && ft.GetGenericTypeDefinition() == typeof(List<>));
                var entry = new JsonObject
                {
                    ["propertyPath"] = member.Name,
                    ["name"] = member.Name,
                    ["displayName"] = ObjectNames.NicifyVariableName(member.Name),
                    ["propertyType"] = MapClrTypeToSerializedPropertyType(ft).ToString(),
                    ["typeName"] = ft.Name,
                    ["isArray"] = isArray,
                    ["readOnly"] = false,
                    ["hideInInspector"] = hidden,
                };
                if (isArray)
                {
                    var elem = ft.IsArray ? ft.GetElementType() : ft.GetGenericArguments()[0];
                    if (elem != null) entry["elementType"] = elem.FullName ?? elem.Name;
                }
                if (typeof(Object).IsAssignableFrom(ft))
                    entry["objectReferenceType"] = ft.FullName ?? ft.Name;
                if (ft.IsEnum)
                    PopulateEnumMetadata(entry, ft, null);
                PopulateAttributeMetadata(entry, field, null);
                list.Add(entry);
            }
            return list;
        }

        static SerializedPropertyType MapClrTypeToSerializedPropertyType(Type t)
        {
            if (t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) || t == typeof(sbyte) || t == typeof(uint) || t == typeof(ushort) || t == typeof(ulong))
                return SerializedPropertyType.Integer;
            if (t == typeof(bool)) return SerializedPropertyType.Boolean;
            if (t == typeof(float) || t == typeof(double)) return SerializedPropertyType.Float;
            if (t == typeof(string)) return SerializedPropertyType.String;
            if (t == typeof(Color) || t == typeof(Color32)) return SerializedPropertyType.Color;
            if (typeof(Object).IsAssignableFrom(t)) return SerializedPropertyType.ObjectReference;
            if (t == typeof(LayerMask)) return SerializedPropertyType.LayerMask;
            if (t.IsEnum) return SerializedPropertyType.Enum;
            if (t == typeof(Vector2)) return SerializedPropertyType.Vector2;
            if (t == typeof(Vector3)) return SerializedPropertyType.Vector3;
            if (t == typeof(Vector4)) return SerializedPropertyType.Vector4;
            if (t == typeof(Rect)) return SerializedPropertyType.Rect;
            if (t == typeof(AnimationCurve)) return SerializedPropertyType.AnimationCurve;
            if (t == typeof(Bounds)) return SerializedPropertyType.Bounds;
            if (t == typeof(Gradient)) return SerializedPropertyType.Gradient;
            if (t == typeof(Quaternion)) return SerializedPropertyType.Quaternion;
            if (t == typeof(Vector2Int)) return SerializedPropertyType.Vector2Int;
            if (t == typeof(Vector3Int)) return SerializedPropertyType.Vector3Int;
            if (t == typeof(RectInt)) return SerializedPropertyType.RectInt;
            if (t == typeof(BoundsInt)) return SerializedPropertyType.BoundsInt;
            if (t == typeof(Hash128)) return SerializedPropertyType.Hash128;
            return SerializedPropertyType.Generic;
        }

        // ── shader_properties_list ────────────────────────────────────────────────────────────

        static JsonNode HandleShaderPropertiesList(JsonElement args)
        {
            string shaderArg = GetString(args, "shader");
            string materialPath = GetString(args, "materialPath")?.Replace('\\', '/');
            string materialId = GetString(args, "materialId");
            bool includeHidden = GetBool(args, "includeHidden") ?? true;

            if (string.IsNullOrWhiteSpace(shaderArg) && string.IsNullOrWhiteSpace(materialPath) && string.IsNullOrWhiteSpace(materialId))
                throw new McpError("invalid_argument", "Provide 'shader', 'materialPath', or 'materialId'.");

            Material mat = null;
            Shader shader = null;

            if (!string.IsNullOrWhiteSpace(materialPath))
            {
                materialPath = ValidateProjectAssetPath(materialPath, "materialPath");
                mat = AssetDatabase.LoadAssetAtPath<Material>(materialPath);
                if (mat == null)
                    throw new McpError("not_found", $"Material asset '{materialPath}' was not found.");
                shader = mat.shader;
            }
            else if (!string.IsNullOrWhiteSpace(materialId))
            {
                var obj = RequireObject(materialId, "materialId");
                mat = obj as Material
                    ?? (obj as Renderer)?.sharedMaterial
                    ?? (obj as GameObject)?.GetComponent<Renderer>()?.sharedMaterial;
                if (mat == null)
                    throw new McpError("not_found", $"No Material found for handle '{materialId}'.");
                shader = mat.shader;
                if (string.IsNullOrEmpty(materialPath))
                {
                    var p = AssetDatabase.GetAssetPath(mat);
                    if (!string.IsNullOrEmpty(p)) materialPath = p;
                }
            }

            if (!string.IsNullOrWhiteSpace(shaderArg))
            {
                var normalized = shaderArg.Replace('\\', '/');
                if (normalized.StartsWith("Assets/", StringComparison.Ordinal) || normalized.StartsWith("Packages/", StringComparison.Ordinal))
                {
                    ValidateProjectAssetPath(normalized, "shader");
                    shader = AssetDatabase.LoadAssetAtPath<Shader>(normalized);
                }
                shader ??= Shader.Find(shaderArg);
                if (shader == null)
                    throw new McpError("not_found", $"Shader '{shaderArg}' was not found.");
            }

            if (shader == null || shader.m_Destroyed)
                throw new McpError("not_found", "Material has no assigned Shader.");

            var props = new JsonArray();
            int count = shader.GetPropertyCount();
            for (int i = 0; i < count; i++)
            {
                var flags = shader.GetPropertyFlags(i);
                bool isHidden = (flags & ShaderPropertyFlags.HideInInspector) != 0;
                if (!includeHidden && isHidden) continue;

                string name = shader.GetPropertyName(i);
                string desc = shader.GetPropertyDescription(i);
                var pt = shader.GetPropertyType(i);
                var entry = new JsonObject
                {
                    ["index"] = i,
                    ["name"] = name,
                    ["description"] = desc,
                    ["type"] = pt.ToString(),
                    ["hidden"] = isHidden,
                    ["flags"] = flags.ToString(),
                };

                switch (pt)
                {
                    case ShaderPropertyType.Color:
                    {
                        var def = shader.GetPropertyDefaultVectorValue(i);
                        entry["defaultValue"] = SafeColorJson(new Color(def.x, def.y, def.z, def.w));
                        if (mat != null) entry["currentValue"] = SafeColorJson(mat.GetColor(name));
                        break;
                    }
                    case ShaderPropertyType.Vector:
                    {
                        entry["defaultValue"] = SafeVector4Json(shader.GetPropertyDefaultVectorValue(i));
                        if (mat != null) entry["currentValue"] = SafeVector4Json(mat.GetVector(name));
                        break;
                    }
                    case ShaderPropertyType.Float:
                    {
                        entry["defaultValue"] = SafeFiniteFloat(shader.GetPropertyDefaultFloatValue(i));
                        if (mat != null) entry["currentValue"] = SafeFiniteFloat(mat.GetFloat(name));
                        break;
                    }
                    case ShaderPropertyType.Range:
                    {
                        var limits = shader.GetPropertyRangeLimits(i);
                        entry["range"] = new JsonArray { SafeFiniteFloat(limits.x), SafeFiniteFloat(limits.y) };
                        entry["defaultValue"] = SafeFiniteFloat(shader.GetPropertyDefaultFloatValue(i));
                        if (mat != null) entry["currentValue"] = SafeFiniteFloat(mat.GetFloat(name));
                        break;
                    }
                    case ShaderPropertyType.Int:
                    {
                        entry["defaultValue"] = shader.GetPropertyDefaultIntValue(i);
                        if (mat != null) entry["currentValue"] = mat.GetInteger(name);
                        break;
                    }
                    case ShaderPropertyType.Texture:
                    {
                        entry["textureDimension"] = shader.GetPropertyTextureDimension(i).ToString();
                        entry["defaultTextureName"] = shader.GetPropertyTextureDefaultName(i);
                        if (mat != null) entry["currentValue"] = SerializeObjectReference(mat.GetTexture(name));
                        break;
                    }
                }

                var attrs = shader.GetPropertyAttributes(i);
                if (attrs != null && attrs.Length > 0)
                {
                    var attrArr = new JsonArray();
                    for (int a = 0; a < attrs.Length; a++) attrArr.Add(attrs[a]);
                    entry["attributes"] = attrArr;
                }

                props.Add(entry);
            }

            var result = new JsonObject
            {
                ["shaderName"] = shader.name ?? "",
                ["renderQueue"] = shader.renderQueue,
                ["passCount"] = shader.passCount,
                ["propertyCount"] = props.Count,
                ["properties"] = props,
            };
            if (mat != null)
            {
                result["materialId"] = MakeHandle(mat);
                result["materialName"] = mat.name ?? "";
                if (!string.IsNullOrEmpty(materialPath))
                    result["materialPath"] = materialPath;
            }
            return result;
        }

        static JsonArray SafeColorJson(Color c) => new JsonArray
        {
            SafeFiniteFloat(c.r), SafeFiniteFloat(c.g), SafeFiniteFloat(c.b), SafeFiniteFloat(c.a),
        };

        static JsonArray SafeVector4Json(Vector4 v) => new JsonArray
        {
            SafeFiniteFloat(v.x), SafeFiniteFloat(v.y), SafeFiniteFloat(v.z), SafeFiniteFloat(v.w),
        };

        // ── bounds_get ────────────────────────────────────────────────────────────────────────

        static JsonNode HandleBoundsGet(JsonElement args)
        {
            var go = RequireGameObject(RequireString(args, "id"));
            bool includeChildren = GetBool(args, "includeChildren") ?? true;
            bool includeRenderers = GetBool(args, "includeRenderers") ?? true;
            bool includeColliders = GetBool(args, "includeColliders") ?? true;
            bool includeInactive = GetBool(args, "includeInactive") ?? false;

            bool hasBounds = EditModeView.TryComputeBounds(
                go,
                includeChildren,
                includeRenderers,
                includeColliders,
                includeInactive,
                out var bounds,
                out int sourceCount);

            if (!hasBounds)
            {
                var pos = go.transform.position;
                bounds = new Bounds(pos, Vector3.zero);
            }

            return new JsonObject
            {
                ["id"] = MakeHandle(go),
                ["name"] = go.name ?? "",
                ["path"] = HierarchyPath(go.transform),
                ["hasBounds"] = hasBounds,
                ["fallbackToTransform"] = !hasBounds,
                ["sourceCount"] = sourceCount,
                ["center"] = ToJson(bounds.center),
                ["size"] = ToJson(bounds.size),
                ["extents"] = ToJson(bounds.extents),
                ["min"] = ToJson(bounds.min),
                ["max"] = ToJson(bounds.max),
            };
        }

        // ── scene_raycast ─────────────────────────────────────────────────────────────────────

        static JsonNode HandleSceneRaycast(JsonElement args)
        {
            float maxDistance = GetFloat(args, "maxDistance") ?? 10000f;
            if (!float.IsFinite(maxDistance) || maxDistance <= 0f)
                throw new McpError("invalid_argument", "'maxDistance' must be a positive finite number.");
            bool includeRenderers = GetBool(args, "includeRenderers") ?? true;
            bool includeColliders = GetBool(args, "includeColliders") ?? true;
            bool includeInactive = GetBool(args, "includeInactive") ?? false;
            int maxHits = Math.Clamp(GetInt(args, "maxHits") ?? 32, 1, 256);

            int layerMask = ~0;
            if (TryProp(args, "layerMask", out var maskEl) && maskEl.ValueKind != JsonValueKind.Null)
                layerMask = ParseLayerMask(maskEl);

            HashSet<int> ignoreIds = null;
            if (TryProp(args, "ignoreIds", out var ignoreEl) && ignoreEl.ValueKind != JsonValueKind.Null)
            {
                if (ignoreEl.ValueKind != JsonValueKind.Array)
                    throw new McpError("type_mismatch", "'ignoreIds' must be an array of GameObject handles.");
                ignoreIds = new HashSet<int>();
                foreach (var item in ignoreEl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String)
                        throw new McpError("type_mismatch", "Each element of 'ignoreIds' must be a GameObject handle string.");
                    var ignoredGo = RequireGameObject(item.GetString(), "ignoreIds");
                    AddSubtreeInstanceIds(ignoredGo.transform, ignoreIds);
                }
            }

            Ray ray;
            if (TryProp(args, "screenUv", out var uvEl) && uvEl.ValueKind != JsonValueKind.Null)
            {
                Vector2 uv = ParseScreenUv(uvEl);
                Camera cam = ResolveRaycastCamera(args);
                ray = cam.ViewportPointToRay(new Vector3(uv.x, uv.y, 0f));
            }
            else
            {
                var origin = GetVector3(args, "origin")
                    ?? throw new McpError("invalid_argument", "Provide either 'origin' + 'direction' or 'screenUv'.");
                var direction = GetVector3(args, "direction")
                    ?? throw new McpError("invalid_argument", "Provide 'direction' together with 'origin'.");
                if (!float.IsFinite(origin.x) || !float.IsFinite(origin.y) || !float.IsFinite(origin.z)
                    || !float.IsFinite(direction.x) || !float.IsFinite(direction.y) || !float.IsFinite(direction.z))
                    throw new McpError("invalid_argument", "'origin' and 'direction' must contain finite numbers.");
                if (direction.sqrMagnitude <= 1e-12f)
                    throw new McpError("invalid_argument", "'direction' must be a non-zero vector.");
                ray = new Ray(origin, direction.normalized);
            }

            EditModeView.RaycastAll(ray, maxDistance, layerMask, includeRenderers, includeColliders,
                includeInactive, ignoreIds, s_McpRaycastHits);

            int totalHits = s_McpRaycastHits.Count;
            int emitCount = Math.Min(totalHits, maxHits);
            var hitsArr = new JsonArray();
            for (int i = 0; i < emitCount; i++)
            {
                var hit = s_McpRaycastHits[i];
                var go = hit.GameObject;
                if (go == null || go.m_Destroyed) continue;
                hitsArr.Add(new JsonObject
                {
                    ["objectId"] = MakeHandle(go),
                    ["name"] = go.name ?? "",
                    ["path"] = HierarchyPath(go.transform),
                    ["tag"] = go.tag ?? "Untagged",
                    ["layer"] = go.layer,
                    ["point"] = ToJson(hit.WorldPoint),
                    ["normal"] = ToJson(hit.WorldNormal),
                    ["distance"] = hit.Distance,
                    ["exactMeshHit"] = hit.ExactMeshHit,
                    ["hitSource"] = hit.Source.ToString(),
                });
            }

            return new JsonObject
            {
                ["ray"] = new JsonObject
                {
                    ["origin"] = ToJson(ray.origin),
                    ["direction"] = ToJson(ray.direction),
                },
                ["maxDistance"] = maxDistance,
                ["totalHits"] = totalHits,
                ["hitCount"] = hitsArr.Count,
                ["hits"] = hitsArr,
            };
        }

        static Vector2 ParseScreenUv(JsonElement v)
        {
            float u, vv;
            if (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() == 2)
            {
                u = ReadFloat(v[0], "screenUv");
                vv = ReadFloat(v[1], "screenUv");
            }
            else if (v.ValueKind == JsonValueKind.Object)
            {
                u = GetFloat(v, "u") ?? GetFloat(v, "x")
                    ?? throw new McpError("invalid_argument", "'screenUv' object must have 'u'/'v' or 'x'/'y'.");
                vv = GetFloat(v, "v") ?? GetFloat(v, "y")
                    ?? throw new McpError("invalid_argument", "'screenUv' object must have 'u'/'v' or 'x'/'y'.");
            }
            else
            {
                throw new McpError("type_mismatch", "'screenUv' must be [u, v] or {u, v}.");
            }
            if (!float.IsFinite(u) || !float.IsFinite(vv))
                throw new McpError("invalid_argument", "'screenUv' must contain finite numbers.");
            return new Vector2(u, vv);
        }

        static Camera ResolveRaycastCamera(JsonElement args)
        {
            string cameraId = GetString(args, "cameraId");
            if (!string.IsNullOrEmpty(cameraId))
            {
                var obj = RequireObject(cameraId, "cameraId");
                var cam = obj as Camera ?? (obj as GameObject)?.GetComponent<Camera>();
                if (cam == null)
                    throw new McpError("not_found", $"No Camera component found for cameraId '{cameraId}'.");
                return cam;
            }
            string cameraPath = GetString(args, "cameraPath");
            if (!string.IsNullOrEmpty(cameraPath))
            {
                var cam = FindCameraByPath(cameraPath);
                if (cam == null)
                    throw new McpError("not_found", $"No Camera found at hierarchy path '{cameraPath}'.");
                return cam;
            }
            return EditModeView.EnsureCamera();
        }

        static int ParseLayerMask(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int mask))
                return mask;
            if (el.ValueKind == JsonValueKind.String)
                return 1 << ParseLayer(el);
            if (el.ValueKind == JsonValueKind.Array)
            {
                int combined = 0;
                foreach (var item in el.EnumerateArray())
                    combined |= 1 << ParseLayer(item);
                return combined;
            }
            throw new McpError("type_mismatch", "'layerMask' must be an integer bitmask, layer name string, or array of layers.");
        }

        static void AddSubtreeInstanceIds(Transform t, HashSet<int> set)
        {
            if (t == null || t.m_GameObject == null || t.m_GameObject.m_Destroyed) return;
            set.Add(t.m_GameObject.GetInstanceID());
            for (int i = 0; i < t.m_Children.Count; i++)
                AddSubtreeInstanceIds(t.m_Children[i], set);
        }

        // ── runtime_stats ─────────────────────────────────────────────────────────────────────

        static JsonNode HandleRuntimeStats(JsonElement args)
        {
            int activeCameraCount = 0;
            int activeAudioSourceCount = 0;
            int playingAudioSourceCount = 0;
            int rigidbodyCount = 0;
            int rigidbody2DCount = 0;
            int gameObjectCount = 0;

            var scenes = SceneRegistry.Loaded;
            for (int si = 0; si < scenes.Count; si++)
            {
                var scene = scenes[si];
                if (scene == null || !scene.IsLoaded) continue;
                AccumulateSceneRuntimeStats(scene, ref gameObjectCount, ref activeCameraCount,
                    ref activeAudioSourceCount, ref playingAudioSourceCount, ref rigidbodyCount, ref rigidbody2DCount);
            }
            var ddol = SceneRegistry.ExistingDontDestroyOnLoad;
            if (ddol != null && ddol.IsLoaded && !scenes.Contains(ddol))
            {
                AccumulateSceneRuntimeStats(ddol, ref gameObjectCount, ref activeCameraCount,
                    ref activeAudioSourceCount, ref playingAudioSourceCount, ref rigidbodyCount, ref rigidbody2DCount);
            }

            float unscaledDt = Time.unscaledDeltaTime;
            float dt = Time.deltaTime;
            float frameTimeMs = float.IsFinite(unscaledDt) && unscaledDt > 0f ? unscaledDt * 1000f : 0f;
            float fps = float.IsFinite(unscaledDt) && unscaledDt > 1e-6f ? 1f / unscaledDt : 0f;
            double managedHeapMb = Math.Round(GC.GetTotalMemory(forceFullCollection: false) / (1024.0 * 1024.0), 3);

            string phaseLower = CurrentPhaseName() switch
            {
                "EnteringPlay" => "entering_play",
                "Paused" => "paused",
                "Play" => "play",
                _ => "edit",
            };

            return new JsonObject
            {
                ["phase"] = phaseLower,
                ["isPlaying"] = EditorSession.IsPlaying,
                ["isPaused"] = EditorApplication.isPaused,
                ["fps"] = Math.Round(fps, 2),
                ["frameTimeMs"] = Math.Round(frameTimeMs, 3),
                ["deltaTimeMs"] = Math.Round(float.IsFinite(dt) ? dt * 1000f : 0f, 3),
                ["fixedDeltaTimeMs"] = Math.Round(Time.fixedDeltaTime * 1000f, 3),
                ["timeScale"] = Time.timeScale,
                ["time"] = Time.time,
                ["unscaledTime"] = Time.unscaledTime,
                ["frameCount"] = Time.frameCount,
                ["realtimeSinceStartup"] = Time.realtimeSinceStartup,
                ["activeCameraCount"] = activeCameraCount,
                ["activeAudioSourceCount"] = activeAudioSourceCount,
                ["playingAudioSourceCount"] = playingAudioSourceCount,
                ["rigidbodyCount"] = rigidbodyCount,
                ["rigidbody2DCount"] = rigidbody2DCount,
                ["gameObjectCount"] = gameObjectCount,
                ["managedHeapMb"] = managedHeapMb,
                ["gcGen0Collections"] = GC.CollectionCount(0),
                ["gcGen1Collections"] = GC.CollectionCount(1),
                ["gcGen2Collections"] = GC.CollectionCount(2),
                ["screenWidth"] = Screen.width,
                ["screenHeight"] = Screen.height,
                ["rendering"] = new JsonObject
                {
                    ["drawCalls"] = Unbound.Runtime.Profiling.RenderStats.LastDraws,
                    ["batches"] = Unbound.Runtime.Profiling.RenderStats.LastDraws,
                    ["setPassCalls"] = Unbound.Runtime.Profiling.RenderStats.LastSetPasses,
                    ["triangles"] = Unbound.Runtime.Profiling.RenderStats.LastTriangles,
                    ["vertices"] = Unbound.Runtime.Profiling.RenderStats.LastVertices,
                },
                ["memory"] = new JsonObject
                {
                    ["totalAllocatedMb"] = managedHeapMb,
                    ["managedHeapMb"] = managedHeapMb,
                },
            };
        }

        static void AccumulateSceneRuntimeStats(
            SceneData scene,
            ref int gameObjectCount,
            ref int activeCameraCount,
            ref int activeAudioSourceCount,
            ref int playingAudioSourceCount,
            ref int rigidbodyCount,
            ref int rigidbody2DCount)
        {
            var roots = scene.Roots;
            for (int ri = 0; ri < roots.Count; ri++)
            {
                var root = roots[ri];
                if (root == null || root.m_Destroyed) continue;
                AccumulateRuntimeStats(root.m_Transform, ref gameObjectCount, ref activeCameraCount,
                    ref activeAudioSourceCount, ref playingAudioSourceCount, ref rigidbodyCount, ref rigidbody2DCount);
            }
        }

        static void AccumulateRuntimeStats(
            Transform t,
            ref int gameObjectCount,
            ref int activeCameraCount,
            ref int activeAudioSourceCount,
            ref int playingAudioSourceCount,
            ref int rigidbodyCount,
            ref int rigidbody2DCount)
        {
            var go = t.m_GameObject;
            if (go == null || go.m_Destroyed) return;
            if ((go.hideFlags & HideFlags.HideAndDontSave) == HideFlags.HideAndDontSave) return;

            gameObjectCount++;
            bool activeInHierarchy = go.activeInHierarchy;
            if (activeInHierarchy)
            {
                var comps = go.m_Components;
                for (int i = 0; i < comps.Count; i++)
                {
                    var c = comps[i];
                    if (c == null || c.m_Destroyed) continue;
                    if (c is Camera cam && cam.enabled && !EditModeView.IsEditorCamera(cam))
                        activeCameraCount++;
                    else if (c is AudioSource audio && audio.enabled)
                    {
                        activeAudioSourceCount++;
                        if (audio.isPlaying) playingAudioSourceCount++;
                    }
                    else if (c is Rigidbody)
                        rigidbodyCount++;
                    else if (c is Rigidbody2D)
                        rigidbody2DCount++;
                }
            }

            var children = t.m_Children;
            for (int i = 0; i < children.Count; i++)
                AccumulateRuntimeStats(children[i], ref gameObjectCount, ref activeCameraCount,
                    ref activeAudioSourceCount, ref playingAudioSourceCount, ref rigidbodyCount, ref rigidbody2DCount);
        }
    }
}
