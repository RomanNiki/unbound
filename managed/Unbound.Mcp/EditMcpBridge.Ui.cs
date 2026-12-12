using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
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
        const int UiLayerIndex = 5;

        // ── Section 12: uGUI / Canvas & RectTransform Authoring ───────────────────────────────

        readonly struct ParsedRectTransform
        {
            internal readonly string Preset;
            internal readonly Vector2? AnchorMin;
            internal readonly Vector2? AnchorMax;
            internal readonly Vector2? Pivot;
            internal readonly Vector2? AnchoredPosition;
            internal readonly Vector3? AnchoredPosition3D;
            internal readonly Vector2? SizeDelta;
            internal readonly Vector2? OffsetMin;
            internal readonly Vector2? OffsetMax;
            internal readonly Vector3? LocalScale;
            internal readonly Vector3? LocalEulerAngles;

            internal ParsedRectTransform(
                string preset,
                Vector2? anchorMin,
                Vector2? anchorMax,
                Vector2? pivot,
                Vector2? anchoredPosition,
                Vector3? anchoredPosition3D,
                Vector2? sizeDelta,
                Vector2? offsetMin,
                Vector2? offsetMax,
                Vector3? localScale,
                Vector3? localEulerAngles)
            {
                Preset = preset;
                AnchorMin = anchorMin;
                AnchorMax = anchorMax;
                Pivot = pivot;
                AnchoredPosition = anchoredPosition;
                AnchoredPosition3D = anchoredPosition3D;
                SizeDelta = sizeDelta;
                OffsetMin = offsetMin;
                OffsetMax = offsetMax;
                LocalScale = localScale;
                LocalEulerAngles = localEulerAngles;
            }

            internal bool HasAny =>
                !string.IsNullOrEmpty(Preset)
                || AnchorMin.HasValue || AnchorMax.HasValue || Pivot.HasValue
                || AnchoredPosition.HasValue || AnchoredPosition3D.HasValue
                || SizeDelta.HasValue || OffsetMin.HasValue || OffsetMax.HasValue
                || LocalScale.HasValue || LocalEulerAngles.HasValue;
        }

        static bool TryGetRectPreset(string preset, out Vector2 anchorMin, out Vector2 anchorMax, out Vector2 pivot, out bool isFullStretch)
        {
            isFullStretch = false;
            switch (preset?.Trim().ToLowerInvariant())
            {
                case "stretch":
                case "stretch_all":
                    anchorMin = Vector2.zero;
                    anchorMax = Vector2.one;
                    pivot = new Vector2(0.5f, 0.5f);
                    isFullStretch = true;
                    return true;
                case "center":
                case "middle_center":
                    anchorMin = new Vector2(0.5f, 0.5f);
                    anchorMax = new Vector2(0.5f, 0.5f);
                    pivot = new Vector2(0.5f, 0.5f);
                    return true;
                case "top_left":
                    anchorMin = new Vector2(0f, 1f);
                    anchorMax = new Vector2(0f, 1f);
                    pivot = new Vector2(0f, 1f);
                    return true;
                case "top_center":
                    anchorMin = new Vector2(0.5f, 1f);
                    anchorMax = new Vector2(0.5f, 1f);
                    pivot = new Vector2(0.5f, 1f);
                    return true;
                case "top_right":
                    anchorMin = new Vector2(1f, 1f);
                    anchorMax = new Vector2(1f, 1f);
                    pivot = new Vector2(1f, 1f);
                    return true;
                case "middle_left":
                    anchorMin = new Vector2(0f, 0.5f);
                    anchorMax = new Vector2(0f, 0.5f);
                    pivot = new Vector2(0f, 0.5f);
                    return true;
                case "middle_right":
                    anchorMin = new Vector2(1f, 0.5f);
                    anchorMax = new Vector2(1f, 0.5f);
                    pivot = new Vector2(1f, 0.5f);
                    return true;
                case "bottom_left":
                    anchorMin = new Vector2(0f, 0f);
                    anchorMax = new Vector2(0f, 0f);
                    pivot = new Vector2(0f, 0f);
                    return true;
                case "bottom_center":
                    anchorMin = new Vector2(0.5f, 0f);
                    anchorMax = new Vector2(0.5f, 0f);
                    pivot = new Vector2(0.5f, 0f);
                    return true;
                case "bottom_right":
                    anchorMin = new Vector2(1f, 0f);
                    anchorMax = new Vector2(1f, 0f);
                    pivot = new Vector2(1f, 0f);
                    return true;
                case "top_stretch":
                    anchorMin = new Vector2(0f, 1f);
                    anchorMax = new Vector2(1f, 1f);
                    pivot = new Vector2(0.5f, 1f);
                    return true;
                case "middle_stretch":
                    anchorMin = new Vector2(0f, 0.5f);
                    anchorMax = new Vector2(1f, 0.5f);
                    pivot = new Vector2(0.5f, 0.5f);
                    return true;
                case "bottom_stretch":
                    anchorMin = new Vector2(0f, 0f);
                    anchorMax = new Vector2(1f, 0f);
                    pivot = new Vector2(0.5f, 0f);
                    return true;
                case "stretch_left":
                    anchorMin = new Vector2(0f, 0f);
                    anchorMax = new Vector2(0f, 1f);
                    pivot = new Vector2(0f, 0.5f);
                    return true;
                case "stretch_center":
                    anchorMin = new Vector2(0.5f, 0f);
                    anchorMax = new Vector2(0.5f, 1f);
                    pivot = new Vector2(0.5f, 0.5f);
                    return true;
                case "stretch_right":
                    anchorMin = new Vector2(1f, 0f);
                    anchorMax = new Vector2(1f, 1f);
                    pivot = new Vector2(1f, 0.5f);
                    return true;
                default:
                    anchorMin = anchorMax = pivot = Vector2.zero;
                    return false;
            }
        }

        static ParsedRectTransform ParseOptionalRectTransform(JsonElement args)
        {
            string preset = GetString(args, "preset");
            if (!string.IsNullOrEmpty(preset) && !TryGetRectPreset(preset, out _, out _, out _, out _))
            {
                throw new McpError(
                    "invalid_argument",
                    $"Unknown RectTransform preset '{preset}'. Expected stretch, center, top_left, top_center, top_right, middle_left, middle_center, middle_right, bottom_left, bottom_center, bottom_right, top_stretch, middle_stretch, bottom_stretch, stretch_left, stretch_center, or stretch_right.");
            }
            return new ParsedRectTransform(
                preset,
                GetVector2(args, "anchorMin"),
                GetVector2(args, "anchorMax"),
                GetVector2(args, "pivot"),
                GetVector2(args, "anchoredPosition"),
                GetVector3(args, "anchoredPosition3D"),
                GetVector2(args, "sizeDelta"),
                GetVector2(args, "offsetMin"),
                GetVector2(args, "offsetMax"),
                GetVector3(args, "localScale"),
                GetVector3(args, "localEulerAngles"));
        }

        static void ApplyParsedRectTransform(RectTransform rt, in ParsedRectTransform p)
        {
            if (!string.IsNullOrEmpty(p.Preset)
                && TryGetRectPreset(p.Preset, out var pMin, out var pMax, out var pPivot, out bool isFullStretch))
            {
                rt.anchorMin = pMin;
                rt.anchorMax = pMax;
                if (!p.Pivot.HasValue) rt.pivot = pPivot;
                if (isFullStretch && !p.OffsetMin.HasValue && !p.OffsetMax.HasValue && !p.SizeDelta.HasValue && !p.AnchoredPosition.HasValue && !p.AnchoredPosition3D.HasValue)
                {
                    rt.offsetMin = Vector2.zero;
                    rt.offsetMax = Vector2.zero;
                }
            }

            if (p.AnchorMin.HasValue) rt.anchorMin = p.AnchorMin.Value;
            if (p.AnchorMax.HasValue) rt.anchorMax = p.AnchorMax.Value;
            if (p.Pivot.HasValue) rt.pivot = p.Pivot.Value;
            if (p.AnchoredPosition3D.HasValue) rt.anchoredPosition3D = p.AnchoredPosition3D.Value;
            else if (p.AnchoredPosition.HasValue) rt.anchoredPosition = p.AnchoredPosition.Value;
            if (p.SizeDelta.HasValue) rt.sizeDelta = p.SizeDelta.Value;
            if (p.OffsetMin.HasValue) rt.offsetMin = p.OffsetMin.Value;
            if (p.OffsetMax.HasValue) rt.offsetMax = p.OffsetMax.Value;
            if (p.LocalScale.HasValue) rt.localScale = p.LocalScale.Value;
            if (p.LocalEulerAngles.HasValue) rt.localEulerAngles = p.LocalEulerAngles.Value;
        }

        static JsonObject SerializeRectTransform(RectTransform rt)
        {
            var go = rt.gameObject;
            var r = rt.rect;
            return new JsonObject
            {
                ["id"] = MakeHandle(go),
                ["rectTransformId"] = MakeHandle(rt),
                ["anchorMin"] = ToJson(rt.anchorMin),
                ["anchorMax"] = ToJson(rt.anchorMax),
                ["pivot"] = ToJson(rt.pivot),
                ["anchoredPosition"] = ToJson(rt.anchoredPosition),
                ["anchoredPosition3D"] = ToJson(rt.anchoredPosition3D),
                ["sizeDelta"] = ToJson(rt.sizeDelta),
                ["offsetMin"] = ToJson(rt.offsetMin),
                ["offsetMax"] = ToJson(rt.offsetMax),
                ["rect"] = new JsonObject
                {
                    ["x"] = SafeFiniteFloat(r.x),
                    ["y"] = SafeFiniteFloat(r.y),
                    ["width"] = SafeFiniteFloat(r.width),
                    ["height"] = SafeFiniteFloat(r.height),
                },
                ["localPosition"] = ToJson(rt.localPosition),
                ["localRotation"] = ToJson(rt.localRotation),
                ["localEulerAngles"] = ToJson(rt.localEulerAngles),
                ["localScale"] = ToJson(rt.localScale),
            };
        }

        static RectTransform RequireRectTransform(string handle, string paramName = "id")
        {
            var go = RequireGameObject(handle, paramName);
            var rt = go.GetComponent<RectTransform>();
            if (rt == null)
                throw new McpError("not_found", $"GameObject '{go.name}' ({handle}) does not have a RectTransform component.");
            return rt;
        }

        static JsonNode HandleRectTransformGet(JsonElement args)
        {
            var rt = RequireRectTransform(RequireString(args, "id"));
            return SerializeRectTransform(rt);
        }

        static JsonNode HandleRectTransformSet(JsonElement args)
        {
            var rt = RequireRectTransform(RequireString(args, "id"));
            var parsed = ParseOptionalRectTransform(args);

            int undoGroup = BeginToolUndo(args, "RectTransform Set");
            Undo.RecordObject(rt, EffectiveUndoName(args, "RectTransform Set"));
            ApplyParsedRectTransform(rt, in parsed);
            EndToolUndo(undoGroup);
            MarkObjectSceneDirty(rt);
            return SerializeRectTransform(rt);
        }

        static Type TryResolveOptionalType(string fullName)
        {
            var direct = GameDomain.ResolveType(fullName);
            if (direct != null) return direct;
            foreach (var asm in GameDomain.Assemblies())
            {
                var t = asm?.GetType(fullName, throwOnError: false);
                if (t != null) return t;
            }
            var core = typeof(GameObject).Assembly.GetType(fullName, throwOnError: false);
            return core;
        }

        static Type RequireUguiType(string fullName)
        {
            var t = TryResolveOptionalType(fullName);
            if (t == null)
            {
                throw new McpError(
                    "missing_package",
                    $"uGUI type '{fullName}' is not loaded in this project. Add '\"com.unity.ugui\": \"2.0.0\"' to Packages/manifest.json and restart the session.");
            }
            return t;
        }

        static bool ShouldUseTextMeshPro(bool? explicitUseTmp, out Type tmpType)
        {
            tmpType = TryResolveOptionalType("TMPro.TextMeshProUGUI");
            if (explicitUseTmp == false) return false;
            if (explicitUseTmp == true)
            {
                if (tmpType == null)
                {
                    throw new McpError(
                        "missing_package",
                        "TextMeshProUGUI is not available in this project. Add '\"com.unity.ugui\": \"2.0.0\"' (which includes TextMeshPro) or pass useTmp: false.");
                }
                return true;
            }
            // Auto mode: use TMP only if both TextMeshProUGUI and a valid TMP default font asset exist,
            // otherwise fall back to UnityEngine.UI.Text with LegacyRuntime.ttf so text always renders visibly.
            if (tmpType == null) return false;
            var settingsType = TryResolveOptionalType("TMPro.TMP_Settings");
            if (settingsType == null) return false;
            try
            {
                var prop = settingsType.GetProperty("defaultFontAsset", BindingFlags.Public | BindingFlags.Static);
                var fontAsset = prop?.GetValue(null) as Object;
                return fontAsset != null && !fontAsset.m_Destroyed;
            }
            catch
            {
                return false;
            }
        }

        static Font GetDefaultUiFont()
        {
            try { return Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf"); }
            catch { return null; }
        }

        static Sprite TryGetBuiltinUiSprite(string path)
        {
            try { return AssetDatabase.GetBuiltinExtraResource<Sprite>(path); }
            catch { return null; }
        }

        static void SetLayerRecursive(GameObject go, int layer)
        {
            if (go == null) return;
            go.layer = layer;
            var t = go.transform;
            for (int i = 0; i < t.childCount; i++)
                SetLayerRecursive(t.GetChild(i).gameObject, layer);
        }

        static void SetPropertyValue(object target, string propertyName, object value)
        {
            if (target == null) return;
            var prop = target.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
            if (prop != null && prop.CanWrite)
                prop.SetValue(target, value);
        }

        static object GetPropertyValue(object target, string propertyName)
        {
            if (target == null) return null;
            var prop = target.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
            return prop != null && prop.CanRead ? prop.GetValue(target) : null;
        }

        static void SetEnumProperty(object target, string propertyName, string enumName)
        {
            if (target == null || string.IsNullOrEmpty(enumName)) return;
            var prop = target.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);
            if (prop == null || !prop.CanWrite || !prop.PropertyType.IsEnum) return;
            if (!Enum.TryParse(prop.PropertyType, enumName, ignoreCase: true, out var val))
            {
                throw new McpError(
                    "invalid_argument",
                    $"Invalid value '{enumName}' for '{propertyName}'. Expected one of: {string.Join(", ", Enum.GetNames(prop.PropertyType))}.");
            }
            prop.SetValue(target, val);
        }

        static object BuildDefaultControlsResources(Type defaultControlsType)
        {
            var resType = defaultControlsType.GetNestedType("Resources", BindingFlags.Public);
            if (resType == null) return null;
            object resources = Activator.CreateInstance(resType);
            void SetField(string name, Sprite sprite)
            {
                if (sprite == null) return;
                resType.GetField(name, BindingFlags.Public | BindingFlags.Instance)?.SetValue(resources, sprite);
            }
            SetField("standard", TryGetBuiltinUiSprite("UI/Skin/UISprite.psd"));
            SetField("background", TryGetBuiltinUiSprite("UI/Skin/Background.psd"));
            SetField("inputField", TryGetBuiltinUiSprite("UI/Skin/InputFieldBackground.psd"));
            SetField("knob", TryGetBuiltinUiSprite("UI/Skin/Knob.psd"));
            SetField("checkmark", TryGetBuiltinUiSprite("UI/Skin/Checkmark.psd"));
            SetField("dropdown", TryGetBuiltinUiSprite("UI/Skin/DropdownArrow.psd"));
            SetField("mask", TryGetBuiltinUiSprite("UI/Skin/UIMask.psd"));
            return resources;
        }

        static GameObject InvokeDefaultControl(string methodName)
        {
            var dcType = RequireUguiType("UnityEngine.UI.DefaultControls");
            var method = dcType.GetMethod(methodName, BindingFlags.Public | BindingFlags.Static);
            if (method == null)
                throw new McpError("invalid_operation", $"UnityEngine.UI.DefaultControls.{methodName} was not found.");
            var resources = BuildDefaultControlsResources(dcType);
            return method.Invoke(null, new[] { resources }) as GameObject
                ?? throw new McpError("invalid_operation", $"DefaultControls.{methodName} returned null.");
        }

        static GameObject FindExistingCanvasInScene(SceneData scene)
        {
            if (scene == null) return null;
            foreach (var root in scene.Roots)
            {
                if (root == null || root.m_Destroyed) continue;
                var canvas = root.GetComponentInChildren<Canvas>(includeInactive: true);
                if (canvas != null && !canvas.m_Destroyed)
                    return canvas.gameObject;
            }
            return null;
        }

        static GameObject FindExistingEventSystemInScene(SceneData scene, Type eventSystemType)
        {
            if (scene == null || eventSystemType == null) return null;
            foreach (var root in scene.Roots)
            {
                if (root == null || root.m_Destroyed) continue;
                var es = root.GetComponentInChildren(eventSystemType, includeInactive: true);
                if (es != null && !es.m_Destroyed)
                    return es.gameObject;
            }
            return null;
        }

        static GameObject EnsureEventSystem(SceneData targetScene, out bool created)
        {
            created = false;
            var esType = TryResolveOptionalType("UnityEngine.EventSystems.EventSystem");
            if (esType == null) return null;

            var existing = FindExistingEventSystemInScene(targetScene, esType);
            if (existing != null) return existing;

            var esGo = new GameObject("EventSystem");
            if (targetScene != null && esGo.m_Scene != targetScene.Handle)
                SceneRegistry.MoveToScene(esGo, targetScene);
            esGo.AddComponent(esType);

            // Pick InputSystemUIInputModule when Input System is active and installed, otherwise StandaloneInputModule.
            var inputSysModuleType = TryResolveOptionalType("UnityEngine.InputSystem.UI.InputSystemUIInputModule");
            var standaloneModuleType = TryResolveOptionalType("UnityEngine.EventSystems.StandaloneInputModule");
            bool preferInputSystem = inputSysModuleType != null && PlayerSettings.s_ActiveInputHandler != 0;
            if (preferInputSystem)
                esGo.AddComponent(inputSysModuleType);
            else if (standaloneModuleType != null)
                esGo.AddComponent(standaloneModuleType);
            else if (inputSysModuleType != null)
                esGo.AddComponent(inputSysModuleType);

            created = true;
            return esGo;
        }

        static void AssignDefaultFontToLegacyTexts(GameObject root, Type legacyTextType)
        {
            if (root == null || legacyTextType == null) return;
            var font = GetDefaultUiFont();
            if (font == null) return;
            var texts = root.GetComponentsInChildren(legacyTextType, includeInactive: true);
            foreach (var txt in texts)
            {
                if (GetPropertyValue(txt, "font") == null)
                    SetPropertyValue(txt, "font", font);
            }
        }

        static Component ReplaceLegacyTextWithTmp(GameObject textGo, Type legacyTextType, Type tmpType)
        {
            string existingText = "";
            Color existingColor = Color.black;
            float existingSize = 14f;
            var old = textGo.GetComponent(legacyTextType);
            if (old != null)
            {
                if (GetPropertyValue(old, "text") is string t) existingText = t;
                if (GetPropertyValue(old, "color") is Color c) existingColor = c;
                if (GetPropertyValue(old, "fontSize") is int fs && fs > 0) existingSize = fs;
                Object.DestroyImmediate(old);
            }
            var tmp = textGo.AddComponent(tmpType);
            SetPropertyValue(tmp, "text", existingText);
            SetPropertyValue(tmp, "color", existingColor);
            SetPropertyValue(tmp, "fontSize", existingSize);
            return tmp;
        }

        static RectOffset ParsePaddingArg(JsonElement el)
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int all))
                return new RectOffset(all, all, all, all);
            if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() == 4)
                return new RectOffset(ReadInt(el[0], "padding"), ReadInt(el[1], "padding"), ReadInt(el[2], "padding"), ReadInt(el[3], "padding"));
            if (el.ValueKind == JsonValueKind.Object)
                return new RectOffset(GetInt(el, "left") ?? 0, GetInt(el, "right") ?? 0, GetInt(el, "top") ?? 0, GetInt(el, "bottom") ?? 0);
            throw new McpError("type_mismatch", "Parameter 'padding' must be an integer, [left, right, top, bottom], or {left, right, top, bottom}.");
        }

        static JsonNode HandleUiCreate(JsonElement args)
        {
            string kind = RequireString(args, "kind").Trim().ToLowerInvariant();
            string name = GetString(args, "name");
            string parentId = GetString(args, "parentId");
            string sceneArg = GetString(args, "scene");

            // Validate arguments up front before creating any GameObject.
            var parsedRect = ParseOptionalRectTransform(args);
            string textVal = GetString(args, "text");
            string placeholderVal = GetString(args, "placeholder");
            float? fontSize = GetFloat(args, "fontSize");
            if (fontSize.HasValue && fontSize.Value < 1f)
                throw new McpError("invalid_argument", "Parameter 'fontSize' must be >= 1.");
            Color? colorVal = GetColor(args, "color");
            Color? textColorVal = GetColor(args, "textColor");
            string spritePath = GetString(args, "spritePath");
            bool? useTmpArg = GetBool(args, "useTmp");
            bool? raycastTarget = GetBool(args, "raycastTarget");

            // Canvas-specific params
            string renderModeStr = GetString(args, "renderMode");
            RenderMode? renderMode = null;
            if (!string.IsNullOrEmpty(renderModeStr))
            {
                if (!Enum.TryParse<RenderMode>(renderModeStr, ignoreCase: true, out var rm))
                    throw new McpError("invalid_argument", $"Invalid renderMode '{renderModeStr}'. Expected ScreenSpaceOverlay, ScreenSpaceCamera, or WorldSpace.");
                renderMode = rm;
            }
            Camera worldCamera = null;
            if (GetString(args, "worldCameraId") is string camId && !string.IsNullOrEmpty(camId))
            {
                var camObj = RequireObject(camId, "worldCameraId");
                worldCamera = camObj as Camera ?? (camObj as GameObject)?.GetComponent<Camera>()
                    ?? throw new McpError("type_mismatch", $"Handle '{camId}' does not have a Camera component.");
            }
            int? sortingOrder = GetInt(args, "sortingOrder");
            string scaleModeStr = GetString(args, "scaleMode");
            Vector2? refResolution = GetVector2(args, "referenceResolution");
            float? matchWidthOrHeight = GetFloat(args, "matchWidthOrHeight");
            if (matchWidthOrHeight.HasValue && (matchWidthOrHeight.Value < 0f || matchWidthOrHeight.Value > 1f))
                throw new McpError("invalid_argument", "Parameter 'matchWidthOrHeight' must be in [0, 1].");
            bool ensureEventSystem = GetBool(args, "ensureEventSystem") ?? true;

            // Slider / Toggle params
            float? minValue = GetFloat(args, "minValue");
            float? maxValue = GetFloat(args, "maxValue");
            float? sliderValue = GetFloat(args, "value");
            bool? wholeNumbers = GetBool(args, "wholeNumbers");
            bool? isOn = GetBool(args, "isOn");

            // Layout group params
            float? spacingScalar = null;
            Vector2? spacingVec2 = null;
            if (TryProp(args, "spacing", out var spEl) && spEl.ValueKind != JsonValueKind.Null)
            {
                if (spEl.ValueKind == JsonValueKind.Number)
                {
                    spacingScalar = ReadFloat(spEl, "spacing");
                    spacingVec2 = new Vector2(spacingScalar.Value, spacingScalar.Value);
                }
                else
                {
                    spacingVec2 = ParseVector2(spEl, "spacing");
                    spacingScalar = spacingVec2.Value.x;
                }
            }
            RectOffset padding = TryProp(args, "padding", out var padEl) && padEl.ValueKind != JsonValueKind.Null
                ? ParsePaddingArg(padEl)
                : null;
            string childAlignmentStr = GetString(args, "childAlignment");
            TextAnchor? childAlignment = null;
            if (!string.IsNullOrEmpty(childAlignmentStr))
            {
                if (!Enum.TryParse<TextAnchor>(childAlignmentStr, ignoreCase: true, out var ta))
                    throw new McpError("invalid_argument", $"Invalid childAlignment '{childAlignmentStr}'.");
                childAlignment = ta;
            }
            bool? childControlWidth = GetBool(args, "childControlWidth");
            bool? childControlHeight = GetBool(args, "childControlHeight");
            bool? childForceExpandWidth = GetBool(args, "childForceExpandWidth");
            bool? childForceExpandHeight = GetBool(args, "childForceExpandHeight");
            Vector2? cellSize = GetVector2(args, "cellSize");
            string constraintStr = GetString(args, "constraint");
            int? constraintCount = GetInt(args, "constraintCount");
            if (constraintCount.HasValue && constraintCount.Value < 1)
                throw new McpError("invalid_argument", "Parameter 'constraintCount' must be >= 1.");

            GameObject parentGo = !string.IsNullOrEmpty(parentId) ? RequireGameObject(parentId, "parentId") : null;
            SceneData targetScene = parentGo != null
                ? SceneRegistry.Get(parentGo.m_Scene)
                : ResolveScene(sceneArg, requireLoaded: true);

            Sprite spriteAsset = !string.IsNullOrEmpty(spritePath) ? ResolveSpriteAsset(spritePath, "spritePath") : null;

            bool useTmp = false;
            Type tmpType = null;
            if (kind is "text" or "button" or "toggle" or "input_field")
                useTmp = ShouldUseTextMeshPro(useTmpArg, out tmpType);

            var legacyTextType = TryResolveOptionalType("UnityEngine.UI.Text");
            var imageType = TryResolveOptionalType("UnityEngine.UI.Image");
            var graphicType = TryResolveOptionalType("UnityEngine.UI.Graphic");

            // Validate kind up front before creating any objects.
            switch (kind)
            {
                case "canvas":
                case "panel":
                case "image":
                case "button":
                case "text":
                case "slider":
                case "toggle":
                case "input_field":
                case "scroll_view":
                case "horizontal_layout":
                case "vertical_layout":
                case "grid_layout":
                    break;
                default:
                    throw new McpError(
                        "invalid_argument",
                        $"Unknown UI kind '{kind}'. Expected canvas, panel, image, button, text, slider, toggle, input_field, scroll_view, horizontal_layout, vertical_layout, or grid_layout.");
            }

            if (kind != "canvas")
                RequireUguiType("UnityEngine.UI.Image");

            // Validate enum parameters and required uGUI types BEFORE creating any GameObject so failures leave zero orphans.
            if (!string.IsNullOrEmpty(scaleModeStr))
            {
                var scalerTypeCheck = TryResolveOptionalType("UnityEngine.UI.CanvasScaler");
                if (scalerTypeCheck != null)
                {
                    var smProp = scalerTypeCheck.GetProperty("uiScaleMode", BindingFlags.Public | BindingFlags.Instance);
                    if (smProp != null && smProp.PropertyType.IsEnum && !Enum.TryParse(smProp.PropertyType, scaleModeStr, ignoreCase: true, out _))
                    {
                        throw new McpError(
                            "invalid_argument",
                            $"Invalid value '{scaleModeStr}' for 'scaleMode'. Expected one of: {string.Join(", ", Enum.GetNames(smProp.PropertyType))}.");
                    }
                }
                else if (!string.Equals(scaleModeStr, "ConstantPixelSize", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(scaleModeStr, "ScaleWithScreenSize", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(scaleModeStr, "ConstantPhysicalSize", StringComparison.OrdinalIgnoreCase))
                {
                    throw new McpError(
                        "invalid_argument",
                        $"Invalid value '{scaleModeStr}' for 'scaleMode'. Expected one of: ConstantPixelSize, ScaleWithScreenSize, ConstantPhysicalSize.");
                }
            }
            if (kind is "horizontal_layout" or "vertical_layout" or "grid_layout")
            {
                string reqLayoutName = kind == "horizontal_layout"
                    ? "UnityEngine.UI.HorizontalLayoutGroup"
                    : kind == "vertical_layout"
                        ? "UnityEngine.UI.VerticalLayoutGroup"
                        : "UnityEngine.UI.GridLayoutGroup";
                var reqLayoutType = RequireUguiType(reqLayoutName);
                if (kind == "grid_layout" && !string.IsNullOrEmpty(constraintStr))
                {
                    var cProp = reqLayoutType.GetProperty("constraint", BindingFlags.Public | BindingFlags.Instance);
                    if (cProp != null && cProp.PropertyType.IsEnum && !Enum.TryParse(cProp.PropertyType, constraintStr, ignoreCase: true, out _))
                    {
                        throw new McpError(
                            "invalid_argument",
                            $"Invalid value '{constraintStr}' for 'constraint'. Expected one of: {string.Join(", ", Enum.GetNames(cProp.PropertyType))}.");
                    }
                }
            }

            int undoGroup = BeginToolUndo(args, $"Create UI {kind}");
            var createdRoots = new List<GameObject>();
            bool canvasAutoCreated = false;
            GameObject canvasGo = null;
            GameObject eventSystemGo = null;
            GameObject createdGo = null;
            GameObject labelGo = null;
            GameObject contentGo = null;
            GameObject viewportGo = null;

            GameObject CreateCanvasObject(string canvasName, GameObject canvasParent)
            {
                var cGo = new GameObject(canvasName, typeof(RectTransform), typeof(Canvas));
                if (targetScene != null && cGo.m_Scene != targetScene.Handle)
                    SceneRegistry.MoveToScene(cGo, targetScene);
                if (canvasParent != null)
                    cGo.transform.SetParent(canvasParent.transform, worldPositionStays: false);
                cGo.layer = UiLayerIndex;

                var canvas = cGo.GetComponent<Canvas>();
                canvas.renderMode = renderMode ?? RenderMode.ScreenSpaceOverlay;
                if (worldCamera != null) canvas.worldCamera = worldCamera;
                if (sortingOrder.HasValue) canvas.sortingOrder = sortingOrder.Value;

                var scalerType = TryResolveOptionalType("UnityEngine.UI.CanvasScaler");
                if (scalerType != null)
                {
                    var scaler = cGo.AddComponent(scalerType);
                    if (!string.IsNullOrEmpty(scaleModeStr))
                        SetEnumProperty(scaler, "uiScaleMode", scaleModeStr);
                    if (refResolution.HasValue)
                    {
                        if (string.IsNullOrEmpty(scaleModeStr))
                            SetEnumProperty(scaler, "uiScaleMode", "ScaleWithScreenSize");
                        SetPropertyValue(scaler, "referenceResolution", refResolution.Value);
                    }
                    if (matchWidthOrHeight.HasValue)
                        SetPropertyValue(scaler, "matchWidthOrHeight", matchWidthOrHeight.Value);
                }

                var raycasterType = TryResolveOptionalType("UnityEngine.UI.GraphicRaycaster");
                if (raycasterType != null)
                    cGo.AddComponent(raycasterType);

                createdRoots.Add(cGo);

                if (ensureEventSystem)
                {
                    eventSystemGo = EnsureEventSystem(targetScene, out bool esCreated);
                    if (esCreated && eventSystemGo != null)
                        createdRoots.Add(eventSystemGo);
                }
                return cGo;
            }

            if (kind == "canvas")
            {
                createdGo = CreateCanvasObject(string.IsNullOrEmpty(name) ? "Canvas" : name, parentGo);
                canvasGo = createdGo;
                if (parsedRect.HasAny)
                    ApplyParsedRectTransform(createdGo.GetComponent<RectTransform>(), in parsedRect);
            }
            else
            {
                // Auto-resolve or create parent Canvas when parentId is not specified.
                if (parentGo == null)
                {
                    canvasGo = FindExistingCanvasInScene(targetScene);
                    if (canvasGo == null)
                    {
                        canvasGo = CreateCanvasObject("Canvas", null);
                        canvasAutoCreated = true;
                    }
                    else if (ensureEventSystem)
                    {
                        eventSystemGo = EnsureEventSystem(targetScene, out bool esCreated);
                        if (esCreated && eventSystemGo != null)
                            createdRoots.Add(eventSystemGo);
                    }
                    parentGo = canvasGo;
                }
                else
                {
                    var ancestorCanvas = parentGo.GetComponentInParent<Canvas>();
                    if (ancestorCanvas != null) canvasGo = ancestorCanvas.gameObject;
                }

                switch (kind)
                {
                    case "panel":
                        createdGo = InvokeDefaultControl("CreatePanel");
                        createdGo.name = string.IsNullOrEmpty(name) ? "Panel" : name;
                        break;
                    case "image":
                        createdGo = InvokeDefaultControl("CreateImage");
                        createdGo.name = string.IsNullOrEmpty(name) ? "Image" : name;
                        break;
                    case "button":
                        createdGo = InvokeDefaultControl("CreateButton");
                        createdGo.name = string.IsNullOrEmpty(name) ? "Button" : name;
                        labelGo = createdGo.transform.childCount > 0 ? createdGo.transform.GetChild(0).gameObject : null;
                        break;
                    case "text":
                        createdGo = InvokeDefaultControl("CreateText");
                        createdGo.name = string.IsNullOrEmpty(name) ? "Text" : name;
                        labelGo = createdGo;
                        break;
                    case "slider":
                        createdGo = InvokeDefaultControl("CreateSlider");
                        createdGo.name = string.IsNullOrEmpty(name) ? "Slider" : name;
                        break;
                    case "toggle":
                        createdGo = InvokeDefaultControl("CreateToggle");
                        createdGo.name = string.IsNullOrEmpty(name) ? "Toggle" : name;
                        labelGo = createdGo.transform.Find("Label")?.gameObject;
                        break;
                    case "input_field":
                        createdGo = InvokeDefaultControl("CreateInputField");
                        createdGo.name = string.IsNullOrEmpty(name) ? "InputField" : name;
                        labelGo = createdGo.transform.Find("Text")?.gameObject;
                        break;
                    case "scroll_view":
                        createdGo = InvokeDefaultControl("CreateScrollView");
                        createdGo.name = string.IsNullOrEmpty(name) ? "Scroll View" : name;
                        viewportGo = createdGo.transform.Find("Viewport")?.gameObject;
                        contentGo = viewportGo?.transform.Find("Content")?.gameObject;
                        break;
                    case "horizontal_layout":
                    case "vertical_layout":
                    case "grid_layout":
                    {
                        string defaultName = kind == "horizontal_layout" ? "HorizontalLayout" : kind == "vertical_layout" ? "VerticalLayout" : "GridLayout";
                        string layoutTypeName = kind == "horizontal_layout"
                            ? "UnityEngine.UI.HorizontalLayoutGroup"
                            : kind == "vertical_layout"
                                ? "UnityEngine.UI.VerticalLayoutGroup"
                                : "UnityEngine.UI.GridLayoutGroup";
                        var layoutType = RequireUguiType(layoutTypeName);
                        createdGo = new GameObject(string.IsNullOrEmpty(name) ? defaultName : name, typeof(RectTransform));
                        var rt = createdGo.GetComponent<RectTransform>();
                        rt.sizeDelta = new Vector2(300f, 100f);
                        var layout = createdGo.AddComponent(layoutType);
                        if (padding != null) SetPropertyValue(layout, "padding", padding);
                        if (childAlignment.HasValue) SetPropertyValue(layout, "childAlignment", childAlignment.Value);
                        if (kind == "grid_layout")
                        {
                            if (spacingVec2.HasValue) SetPropertyValue(layout, "spacing", spacingVec2.Value);
                            if (cellSize.HasValue) SetPropertyValue(layout, "cellSize", cellSize.Value);
                            if (!string.IsNullOrEmpty(constraintStr)) SetEnumProperty(layout, "constraint", constraintStr);
                            if (constraintCount.HasValue) SetPropertyValue(layout, "constraintCount", constraintCount.Value);
                        }
                        else
                        {
                            if (spacingScalar.HasValue) SetPropertyValue(layout, "spacing", spacingScalar.Value);
                            if (childControlWidth.HasValue) SetPropertyValue(layout, "childControlWidth", childControlWidth.Value);
                            if (childControlHeight.HasValue) SetPropertyValue(layout, "childControlHeight", childControlHeight.Value);
                            if (childForceExpandWidth.HasValue) SetPropertyValue(layout, "childForceExpandWidth", childForceExpandWidth.Value);
                            if (childForceExpandHeight.HasValue) SetPropertyValue(layout, "childForceExpandHeight", childForceExpandHeight.Value);
                        }
                        break;
                    }
                }

                if (targetScene != null && createdGo.m_Scene != targetScene.Handle)
                    SceneRegistry.MoveToScene(createdGo, targetScene);
                createdGo.transform.SetParent(parentGo.transform, worldPositionStays: false);
                SetLayerRecursive(createdGo, UiLayerIndex);
                AssignDefaultFontToLegacyTexts(createdGo, legacyTextType);

                // Swap label to TextMeshProUGUI if TMP is selected (for text / button / toggle; keep InputField on UnityEngine.UI.Text since UnityEngine.UI.InputField requires Text).
                Component labelComp = null;
                if (labelGo != null)
                {
                    if (useTmp && tmpType != null && kind != "input_field")
                        labelComp = ReplaceLegacyTextWithTmp(labelGo, legacyTextType, tmpType);
                    else if (legacyTextType != null)
                        labelComp = labelGo.GetComponent(legacyTextType);
                }

                if (labelComp != null)
                {
                    if (textVal != null) SetPropertyValue(labelComp, "text", textVal);
                    if (fontSize.HasValue)
                    {
                        var fsProp = labelComp.GetType().GetProperty("fontSize", BindingFlags.Public | BindingFlags.Instance);
                        if (fsProp != null && fsProp.CanWrite)
                        {
                            object fsVal = fsProp.PropertyType == typeof(int)
                                ? (object)Mathf.RoundToInt(fontSize.Value)
                                : (object)fontSize.Value;
                            fsProp.SetValue(labelComp, fsVal);
                        }
                    }
                    if (textColorVal.HasValue) SetPropertyValue(labelComp, "color", textColorVal.Value);
                    else if (kind == "text" && colorVal.HasValue) SetPropertyValue(labelComp, "color", colorVal.Value);
                }

                // InputField text & placeholder
                if (kind == "input_field")
                {
                    var inputFieldType = TryResolveOptionalType("UnityEngine.UI.InputField");
                    var inputComp = inputFieldType != null ? createdGo.GetComponent(inputFieldType) : null;
                    if (inputComp != null && textVal != null)
                        SetPropertyValue(inputComp, "text", textVal);
                    if (placeholderVal != null && legacyTextType != null)
                    {
                        var phGo = createdGo.transform.Find("Placeholder")?.gameObject;
                        var phText = phGo?.GetComponent(legacyTextType);
                        if (phText != null) SetPropertyValue(phText, "text", placeholderVal);
                    }
                }

                // Slider properties
                if (kind == "slider")
                {
                    var sliderType = TryResolveOptionalType("UnityEngine.UI.Slider");
                    var sliderComp = sliderType != null ? createdGo.GetComponent(sliderType) : null;
                    if (sliderComp != null)
                    {
                        if (minValue.HasValue) SetPropertyValue(sliderComp, "minValue", minValue.Value);
                        if (maxValue.HasValue) SetPropertyValue(sliderComp, "maxValue", maxValue.Value);
                        if (wholeNumbers.HasValue) SetPropertyValue(sliderComp, "wholeNumbers", wholeNumbers.Value);
                        if (sliderValue.HasValue) SetPropertyValue(sliderComp, "value", sliderValue.Value);
                    }
                }

                // Toggle properties
                if (kind == "toggle" && isOn.HasValue)
                {
                    var toggleType = TryResolveOptionalType("UnityEngine.UI.Toggle");
                    var toggleComp = toggleType != null ? createdGo.GetComponent(toggleType) : null;
                    if (toggleComp != null) SetPropertyValue(toggleComp, "isOn", isOn.Value);
                }

                // Primary Image styling (sprite, color, raycastTarget)
                var primaryImg = imageType != null ? createdGo.GetComponent(imageType) : null;
                if (primaryImg != null)
                {
                    if (spriteAsset != null) SetPropertyValue(primaryImg, "sprite", spriteAsset);
                    if (colorVal.HasValue && kind != "text") SetPropertyValue(primaryImg, "color", colorVal.Value);
                    if (raycastTarget.HasValue) SetPropertyValue(primaryImg, "raycastTarget", raycastTarget.Value);
                }
                else if (raycastTarget.HasValue && graphicType != null)
                {
                    var g = createdGo.GetComponent(graphicType);
                    if (g != null) SetPropertyValue(g, "raycastTarget", raycastTarget.Value);
                }

                if (parsedRect.HasAny && createdGo.GetComponent<RectTransform>() is RectTransform createdRt)
                    ApplyParsedRectTransform(createdRt, in parsedRect);

                // Register createdGo unless it is a child of an auto-created Canvas already in createdRoots.
                if (!canvasAutoCreated)
                    createdRoots.Add(createdGo);
            }

            string undoLabel = EffectiveUndoName(args, $"Create UI {kind}");
            foreach (var rootObj in createdRoots)
                Undo.RegisterCreatedObjectUndo(rootObj, undoLabel);
            EndToolUndo(undoGroup);
            MarkObjectSceneDirty(createdGo);

            var result = SerializeGameObjectSummary(createdGo);
            result["kind"] = kind;
            if (createdGo.GetComponent<RectTransform>() is RectTransform finalRt)
                result["rectTransform"] = SerializeRectTransform(finalRt);
            if (canvasGo != null) result["canvasId"] = MakeHandle(canvasGo);
            if (eventSystemGo != null) result["eventSystemId"] = MakeHandle(eventSystemGo);
            if (labelGo != null && !ReferenceEquals(labelGo, createdGo)) result["textId"] = MakeHandle(labelGo);
            if (viewportGo != null) result["viewportId"] = MakeHandle(viewportGo);
            if (contentGo != null) result["contentId"] = MakeHandle(contentGo);
            return result;
        }
    }
}
