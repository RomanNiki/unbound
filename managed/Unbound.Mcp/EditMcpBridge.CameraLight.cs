using System;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnityEditor;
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
        // ── Section 24: Camera & Light Inspection/Configuration ───────────────────────────────

        sealed class LightUndoSnapshot
        {
            internal bool Enabled;
            internal LightType Type;
            internal Color Color;
            internal float Intensity;
            internal float Range;
            internal float SpotAngle;
            internal LightShadows Shadows;
            internal float ShadowStrength;
            internal float ShadowBias;
            internal int CullingMask;
            internal LightmapBakeType LightmapBakeType;
        }

        sealed class CameraUndoSnapshot
        {
            internal bool Enabled;
            internal CameraClearFlags ClearFlags;
            internal Color BackgroundColor;
            internal float FieldOfView;
            internal bool Orthographic;
            internal float OrthographicSize;
            internal float NearClipPlane;
            internal float FarClipPlane;
            internal float Depth;
            internal int CullingMask;
            internal Rect Rect;
            internal bool AllowHDR;
            internal bool AllowMSAA;
        }

        static Light RequireLight(string handle)
        {
            var obj = RequireObject(handle, "id");
            if (obj is Light l) return l;
            if (obj is GameObject go)
            {
                var found = go.GetComponent<Light>();
                if (found != null) return found;
                throw new McpError("not_found", $"GameObject '{go.name}' does not have a Light component.");
            }
            throw new McpError("type_mismatch", $"Handle '{handle}' is a {obj.GetType().Name}, expected GameObject or Light.");
        }

        static Camera RequireCamera(string handle)
        {
            var obj = RequireObject(handle, "id");
            if (obj is Camera c) return c;
            if (obj is GameObject go)
            {
                var found = go.GetComponent<Camera>();
                if (found != null) return found;
                throw new McpError("not_found", $"GameObject '{go.name}' does not have a Camera component.");
            }
            throw new McpError("type_mismatch", $"Handle '{handle}' is a {obj.GetType().Name}, expected GameObject or Camera.");
        }

        static JsonNode HandleLightConfigure(JsonElement args)
        {
            var light = RequireLight(RequireString(args, "id"));

            // Parse and validate every parameter upfront so invalid input causes zero mutations.
            LightType? type = ParseOptionalEnumArg<LightType>(args, "type");
            Color? color = GetColor(args, "color");
            float? intensity = GetFloat(args, "intensity");
            if (intensity.HasValue && intensity.Value < 0f)
                throw new McpError("invalid_argument", $"intensity must be >= 0, got {intensity.Value}.");
            float? range = GetFloat(args, "range");
            if (range.HasValue && range.Value < 0f)
                throw new McpError("invalid_argument", $"range must be >= 0, got {range.Value}.");
            float? spotAngle = GetFloat(args, "spotAngle");
            if (spotAngle.HasValue && (spotAngle.Value < 1f || spotAngle.Value > 179f))
                throw new McpError("invalid_argument", $"spotAngle must be in [1, 179], got {spotAngle.Value}.");
            LightShadows? shadows = ParseOptionalEnumArg<LightShadows>(args, "shadows");
            float? shadowStrength = GetFloat(args, "shadowStrength");
            if (shadowStrength.HasValue && (shadowStrength.Value < 0f || shadowStrength.Value > 1f))
                throw new McpError("invalid_argument", $"shadowStrength must be in [0, 1], got {shadowStrength.Value}.");
            float? shadowBias = GetFloat(args, "shadowBias");
            if (shadowBias.HasValue && (shadowBias.Value < 0f || shadowBias.Value > 2f))
                throw new McpError("invalid_argument", $"shadowBias must be in [0, 2], got {shadowBias.Value}.");
            int? cullingMask = ParseOptionalLayerMaskArg(args, "cullingMask");
            LightmapBakeType? bakeType = ParseOptionalEnumArg<LightmapBakeType>(args, "lightmapBakeType");
            bool? enabled = GetBool(args, "enabled");

            bool hasWrites = type.HasValue || color.HasValue || intensity.HasValue || range.HasValue
                || spotAngle.HasValue || shadows.HasValue || shadowStrength.HasValue
                || shadowBias.HasValue || cullingMask.HasValue || bakeType.HasValue || enabled.HasValue;

            if (hasWrites)
            {
                var before = CaptureLightSnapshot(light);
                int undoGroup = 0;
                if (!EditorSession.IsPlaying)
                    undoGroup = BeginToolUndo(args, $"Configure Light {light.gameObject?.name}");

                if (enabled.HasValue) light.enabled = enabled.Value;
                if (type.HasValue) light.type = type.Value;
                if (color.HasValue) light.color = color.Value;
                if (intensity.HasValue) light.intensity = intensity.Value;
                if (range.HasValue) light.range = range.Value;
                if (spotAngle.HasValue) light.spotAngle = spotAngle.Value;
                if (shadows.HasValue) light.shadows = shadows.Value;
                if (shadowStrength.HasValue) light.shadowStrength = shadowStrength.Value;
                if (shadowBias.HasValue) light.shadowBias = shadowBias.Value;
                if (cullingMask.HasValue) light.cullingMask = cullingMask.Value;
                if (bakeType.HasValue) light.lightmapBakeType = bakeType.Value;

                if (!EditorSession.IsPlaying)
                {
                    var after = CaptureLightSnapshot(light);
                    string opName = EffectiveUndoName(args, $"Configure Light {light.gameObject?.name}");
                    Undo.RegisterOperation(
                        opName,
                        () => RestoreLightSnapshot(light, before),
                        () => RestoreLightSnapshot(light, after));
                    EndToolUndo(undoGroup);
                    PrefabUtility.RecordPrefabInstancePropertyModifications(light);
                    MarkObjectSceneDirty(light);
                }
            }

            var result = SerializeLight(light);
            result["modified"] = hasWrites;
            return result;
        }

        static JsonNode HandleCameraConfigure(JsonElement args)
        {
            var cam = RequireCamera(RequireString(args, "id"));

            // Parse and validate every parameter upfront so invalid input causes zero mutations.
            CameraClearFlags? clearFlags = ParseOptionalEnumArg<CameraClearFlags>(args, "clearFlags");
            Color? backgroundColor = GetColor(args, "backgroundColor");
            float? fov = GetFloat(args, "fieldOfView");
            if (fov.HasValue && (fov.Value <= 0f || fov.Value >= 180f))
                throw new McpError("invalid_argument", $"fieldOfView must be in (0, 180), got {fov.Value}.");
            bool? orthographic = GetBool(args, "orthographic");
            float? orthographicSize = GetFloat(args, "orthographicSize");
            if (orthographicSize.HasValue && orthographicSize.Value <= 0f)
                throw new McpError("invalid_argument", $"orthographicSize must be > 0, got {orthographicSize.Value}.");
            float? nearClip = GetFloat(args, "nearClipPlane");
            if (nearClip.HasValue && nearClip.Value <= 0f)
                throw new McpError("invalid_argument", $"nearClipPlane must be > 0, got {nearClip.Value}.");
            float? farClip = GetFloat(args, "farClipPlane");
            if (farClip.HasValue && farClip.Value <= 0f)
                throw new McpError("invalid_argument", $"farClipPlane must be > 0, got {farClip.Value}.");

            float effectiveNear = nearClip ?? cam.nearClipPlane;
            float effectiveFar = farClip ?? cam.farClipPlane;
            if ((nearClip.HasValue || farClip.HasValue) && effectiveNear >= effectiveFar)
                throw new McpError("invalid_argument", $"nearClipPlane ({effectiveNear}) must be less than farClipPlane ({effectiveFar}).");

            float? depth = GetFloat(args, "depth");
            int? cullingMask = ParseOptionalLayerMaskArg(args, "cullingMask");
            Rect? rect = ParseOptionalRectArg(args, "rect");
            if (rect.HasValue && (rect.Value.width <= 0f || rect.Value.height <= 0f))
                throw new McpError("invalid_argument", $"Camera rect width ({rect.Value.width}) and height ({rect.Value.height}) must be > 0.");
            bool? allowHDR = GetBool(args, "allowHDR");
            bool? allowMSAA = GetBool(args, "allowMSAA");
            bool? enabled = GetBool(args, "enabled");

            bool hasWrites = clearFlags.HasValue || backgroundColor.HasValue || fov.HasValue
                || orthographic.HasValue || orthographicSize.HasValue || nearClip.HasValue
                || farClip.HasValue || depth.HasValue || cullingMask.HasValue || rect.HasValue
                || allowHDR.HasValue || allowMSAA.HasValue || enabled.HasValue;

            if (hasWrites)
            {
                var before = CaptureCameraSnapshot(cam);
                int undoGroup = 0;
                if (!EditorSession.IsPlaying)
                    undoGroup = BeginToolUndo(args, $"Configure Camera {cam.gameObject?.name}");

                if (enabled.HasValue) cam.enabled = enabled.Value;
                if (clearFlags.HasValue) cam.clearFlags = clearFlags.Value;
                if (backgroundColor.HasValue) cam.backgroundColor = backgroundColor.Value;
                if (fov.HasValue) cam.fieldOfView = fov.Value;
                if (orthographic.HasValue) cam.orthographic = orthographic.Value;
                if (orthographicSize.HasValue) cam.orthographicSize = orthographicSize.Value;
                if (nearClip.HasValue) cam.nearClipPlane = nearClip.Value;
                if (farClip.HasValue) cam.farClipPlane = farClip.Value;
                if (depth.HasValue) cam.depth = depth.Value;
                if (cullingMask.HasValue) cam.cullingMask = cullingMask.Value;
                if (rect.HasValue) cam.rect = rect.Value;
                if (allowHDR.HasValue) cam.allowHDR = allowHDR.Value;
                if (allowMSAA.HasValue) cam.allowMSAA = allowMSAA.Value;

                if (!EditorSession.IsPlaying)
                {
                    var after = CaptureCameraSnapshot(cam);
                    string opName = EffectiveUndoName(args, $"Configure Camera {cam.gameObject?.name}");
                    Undo.RegisterOperation(
                        opName,
                        () => RestoreCameraSnapshot(cam, before),
                        () => RestoreCameraSnapshot(cam, after));
                    EndToolUndo(undoGroup);
                    PrefabUtility.RecordPrefabInstancePropertyModifications(cam);
                    MarkObjectSceneDirty(cam);
                }
            }

            var result = SerializeCamera(cam);
            result["modified"] = hasWrites;
            return result;
        }

        // ── Helpers ───────────────────────────────────────────────────────────────────────────

        static int? ParseOptionalLayerMaskArg(JsonElement args, string name)
        {
            if (!TryProp(args, name, out var el) || el.ValueKind == JsonValueKind.Null) return null;
            if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out int mask))
                return mask;
            if (el.ValueKind == JsonValueKind.Array)
            {
                int combined = 0;
                foreach (var item in el.EnumerateArray())
                    combined |= 1 << ParseLayer(item);
                return combined;
            }
            throw new McpError("type_mismatch", $"'{name}' must be an integer bitmask or an array of layer names/indices.");
        }

        static Rect? ParseOptionalRectArg(JsonElement args, string name)
        {
            if (!TryProp(args, name, out var el) || el.ValueKind == JsonValueKind.Null) return null;
            if (el.ValueKind == JsonValueKind.Object)
                return new Rect(GetFloat(el, "x") ?? 0f, GetFloat(el, "y") ?? 0f, GetFloat(el, "width") ?? 1f, GetFloat(el, "height") ?? 1f);
            if (el.ValueKind == JsonValueKind.Array && el.GetArrayLength() == 4)
                return new Rect(ReadFloat(el[0], name), ReadFloat(el[1], name), ReadFloat(el[2], name), ReadFloat(el[3], name));
            throw new McpError("type_mismatch", $"'{name}' must be {{x, y, width, height}} or [x, y, width, height].");
        }

        static LightUndoSnapshot CaptureLightSnapshot(Light l) => new LightUndoSnapshot
        {
            Enabled = l.enabled,
            Type = l.type,
            Color = l.color,
            Intensity = l.intensity,
            Range = l.range,
            SpotAngle = l.spotAngle,
            Shadows = l.shadows,
            ShadowStrength = l.shadowStrength,
            ShadowBias = l.shadowBias,
            CullingMask = l.cullingMask,
            LightmapBakeType = l.lightmapBakeType,
        };

        static void RestoreLightSnapshot(Light l, LightUndoSnapshot s)
        {
            if (l == null || l.m_Destroyed) return;
            l.enabled = s.Enabled;
            l.type = s.Type;
            l.color = s.Color;
            l.intensity = s.Intensity;
            l.range = s.Range;
            l.spotAngle = s.SpotAngle;
            l.shadows = s.Shadows;
            l.shadowStrength = s.ShadowStrength;
            l.shadowBias = s.ShadowBias;
            l.cullingMask = s.CullingMask;
            l.lightmapBakeType = s.LightmapBakeType;
            PrefabUtility.RecordPrefabInstancePropertyModifications(l);
            MarkObjectSceneDirty(l);
        }

        static CameraUndoSnapshot CaptureCameraSnapshot(Camera c) => new CameraUndoSnapshot
        {
            Enabled = c.enabled,
            ClearFlags = c.clearFlags,
            BackgroundColor = c.backgroundColor,
            FieldOfView = c.fieldOfView,
            Orthographic = c.orthographic,
            OrthographicSize = c.orthographicSize,
            NearClipPlane = c.nearClipPlane,
            FarClipPlane = c.farClipPlane,
            Depth = c.depth,
            CullingMask = c.cullingMask,
            Rect = c.rect,
            AllowHDR = c.allowHDR,
            AllowMSAA = c.allowMSAA,
        };

        static void RestoreCameraSnapshot(Camera c, CameraUndoSnapshot s)
        {
            if (c == null || c.m_Destroyed) return;
            c.enabled = s.Enabled;
            c.clearFlags = s.ClearFlags;
            c.backgroundColor = s.BackgroundColor;
            c.fieldOfView = s.FieldOfView;
            c.orthographic = s.Orthographic;
            c.orthographicSize = s.OrthographicSize;
            c.nearClipPlane = s.NearClipPlane;
            c.farClipPlane = s.FarClipPlane;
            c.depth = s.Depth;
            c.cullingMask = s.CullingMask;
            c.rect = s.Rect;
            c.allowHDR = s.AllowHDR;
            c.allowMSAA = s.AllowMSAA;
            PrefabUtility.RecordPrefabInstancePropertyModifications(c);
            MarkObjectSceneDirty(c);
        }

        static JsonObject SerializeLight(Light l) => new JsonObject
        {
            ["id"] = MakeHandle(l),
            ["gameObjectId"] = MakeHandle(l.gameObject),
            ["name"] = l.gameObject?.name ?? "",
            ["enabled"] = l.enabled,
            ["type"] = l.type.ToString(),
            ["color"] = ToJson(l.color),
            ["intensity"] = SafeFiniteFloat(l.intensity),
            ["range"] = SafeFiniteFloat(l.range),
            ["spotAngle"] = SafeFiniteFloat(l.spotAngle),
            ["shadows"] = l.shadows.ToString(),
            ["shadowStrength"] = SafeFiniteFloat(l.shadowStrength),
            ["shadowBias"] = SafeFiniteFloat(l.shadowBias),
            ["cullingMask"] = l.cullingMask,
            ["lightmapBakeType"] = l.lightmapBakeType.ToString(),
        };

        static JsonObject SerializeCamera(Camera c) => new JsonObject
        {
            ["id"] = MakeHandle(c),
            ["gameObjectId"] = MakeHandle(c.gameObject),
            ["name"] = c.gameObject?.name ?? "",
            ["enabled"] = c.enabled,
            ["clearFlags"] = c.clearFlags == CameraClearFlags.SolidColor ? "SolidColor" : c.clearFlags.ToString(),
            ["backgroundColor"] = ToJson(c.backgroundColor),
            ["fieldOfView"] = SafeFiniteFloat(c.fieldOfView),
            ["orthographic"] = c.orthographic,
            ["orthographicSize"] = SafeFiniteFloat(c.orthographicSize),
            ["nearClipPlane"] = SafeFiniteFloat(c.nearClipPlane),
            ["farClipPlane"] = SafeFiniteFloat(c.farClipPlane),
            ["depth"] = SafeFiniteFloat(c.depth),
            ["cullingMask"] = c.cullingMask,
            ["rect"] = ToJson(c.rect),
            ["allowHDR"] = c.allowHDR,
            ["allowMSAA"] = c.allowMSAA,
        };
    }
}
