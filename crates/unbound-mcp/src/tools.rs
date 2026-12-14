use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};
use std::sync::OnceLock;

pub const DEFAULT_COMMAND_TIMEOUT_MS: u64 = 30_000;
pub const DEFAULT_LIFECYCLE_COMMAND_TIMEOUT_MS: u64 = 180_000;

/// Returns the default execution timeout (in milliseconds) for a main-thread MCP tool.
/// Heavy lifecycle operations (entering/exiting Play mode, domain reloads, script compilation,
/// large scene open/save, asset refresh/reimport, test runs, and navmesh bakes) default to
/// [`DEFAULT_LIFECYCLE_COMMAND_TIMEOUT_MS`] so large projects under host load do not time out
/// spuriously while the operation is still progressing.
pub fn default_timeout_ms_for_tool(name: &str) -> u64 {
    match name {
        "play_enter" | "play_stop" | "tests_run" | "scripts_compile" | "scene_open"
        | "scene_save" | "scene_save_as" | "scene_save_all" | "asset_refresh"
        | "asset_reimport" | "navmesh_bake" => DEFAULT_LIFECYCLE_COMMAND_TIMEOUT_MS,
        _ => DEFAULT_COMMAND_TIMEOUT_MS,
    }
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ToolDefinition {
    pub name: String,
    pub description: String,
    pub input_schema: Value,
}

fn vec2_schema() -> Value {
    json!({
        "description": "[x, y] array or {x, y} object.",
        "oneOf": [
            { "type": "array", "items": { "type": "number" }, "minItems": 2, "maxItems": 2 },
            {
                "type": "object",
                "properties": {
                    "x": { "type": "number" },
                    "y": { "type": "number" }
                }
            }
        ]
    })
}

fn vec3_schema() -> Value {
    json!({
        "description": "[x, y, z] array or {x, y, z} object.",
        "oneOf": [
            { "type": "array", "items": { "type": "number" }, "minItems": 3, "maxItems": 3 },
            {
                "type": "object",
                "properties": {
                    "x": { "type": "number" },
                    "y": { "type": "number" },
                    "z": { "type": "number" }
                }
            }
        ]
    })
}

fn quat_schema() -> Value {
    json!({
        "description": "Quaternion as [x, y, z, w] array or {x, y, z, w} object.",
        "oneOf": [
            { "type": "array", "items": { "type": "number" }, "minItems": 4, "maxItems": 4 },
            {
                "type": "object",
                "properties": {
                    "x": { "type": "number" },
                    "y": { "type": "number" },
                    "z": { "type": "number" },
                    "w": { "type": "number" }
                }
            }
        ]
    })
}

fn color_schema() -> Value {
    json!({
        "description": "Color as [r, g, b, a?], {r, g, b, a?}, or '#RRGGBB[AA]'.",
        "oneOf": [
            { "type": "array", "items": { "type": "number" }, "minItems": 3, "maxItems": 4 },
            {
                "type": "object",
                "properties": {
                    "r": { "type": "number" },
                    "g": { "type": "number" },
                    "b": { "type": "number" },
                    "a": { "type": "number" }
                }
            },
            { "type": "string" }
        ]
    })
}

fn strict_vec2_schema() -> Value {
    json!({
        "description": "[x, y] array or {x, y} object.",
        "oneOf": [
            { "type": "array", "items": { "type": "number" }, "minItems": 2, "maxItems": 2 },
            {
                "type": "object",
                "properties": {
                    "x": { "type": "number" },
                    "y": { "type": "number" }
                },
                "additionalProperties": false
            }
        ]
    })
}

fn strict_vec2_or_3_schema() -> Value {
    json!({
        "description": "[x, y], [x, y, z], or {x, y, z?} object.",
        "oneOf": [
            { "type": "array", "items": { "type": "number" }, "minItems": 2, "maxItems": 2 },
            { "type": "array", "items": { "type": "number" }, "minItems": 3, "maxItems": 3 },
            {
                "type": "object",
                "properties": {
                    "x": { "type": "number" },
                    "y": { "type": "number" },
                    "z": { "type": "number" }
                },
                "additionalProperties": false
            }
        ]
    })
}

fn strict_vec3_schema() -> Value {
    json!({
        "description": "[x, y, z] array or {x, y, z} object.",
        "oneOf": [
            { "type": "array", "items": { "type": "number" }, "minItems": 3, "maxItems": 3 },
            {
                "type": "object",
                "properties": {
                    "x": { "type": "number" },
                    "y": { "type": "number" },
                    "z": { "type": "number" }
                },
                "additionalProperties": false
            }
        ]
    })
}

fn strict_color_schema() -> Value {
    json!({
        "description": "Color as [r, g, b, a?], {r, g, b, a?}, or '#RRGGBB[AA]'.",
        "oneOf": [
            { "type": "array", "items": { "type": "number" }, "minItems": 3, "maxItems": 4 },
            {
                "type": "object",
                "properties": {
                    "r": { "type": "number" },
                    "g": { "type": "number" },
                    "b": { "type": "number" },
                    "a": { "type": "number" }
                },
                "additionalProperties": false
            },
            { "type": "string" }
        ]
    })
}

fn strict_rect_schema() -> Value {
    json!({
        "description": "Normalized viewport rect as {x, y, width, height} or [x, y, width, height].",
        "oneOf": [
            {
                "type": "object",
                "properties": {
                    "x": { "type": "number" },
                    "y": { "type": "number" },
                    "width": { "type": "number", "exclusiveMinimum": 0 },
                    "height": { "type": "number", "exclusiveMinimum": 0 }
                },
                "additionalProperties": false
            },
            { "type": "array", "items": { "type": "number" }, "minItems": 4, "maxItems": 4 }
        ]
    })
}

fn strict_culling_mask_schema() -> Value {
    json!({
        "description": "Layer bitmask integer (-1 = Everything, 0 = Nothing) or array of layer names/indices.",
        "oneOf": [
            { "type": "integer" },
            { "type": "array", "items": layer_schema() }
        ]
    })
}

fn layer_schema() -> Value {
    json!({
        "description": "Layer index (0..31) or layer name string.",
        "oneOf": [
            { "type": "integer", "minimum": 0, "maximum": 31 },
            { "type": "string" }
        ]
    })
}

fn animation_curve_key_schema() -> Value {
    json!({
        "type": "object",
        "properties": {
            "time": { "type": "number" },
            "value": { "type": "number" },
            "inTangent": { "type": "number" },
            "outTangent": { "type": "number" }
        },
        "required": ["time", "value"],
        "additionalProperties": false
    })
}

fn min_max_curve_def_schema() -> Value {
    json!({
        "description": "ParticleSystem.MinMaxCurve: constant number, [min, max] pair, keyframe array, or object with mode ('Constant' | 'TwoConstants' | 'Curve' | 'TwoCurves').",
        "anyOf": [
            { "type": "number" },
            { "type": "array", "items": { "type": "number" }, "minItems": 2, "maxItems": 2 },
            { "type": "array", "items": { "$ref": "#/$defs/AnimCurveKey" }, "minItems": 1 },
            {
                "type": "object",
                "properties": {
                    "mode": { "type": "string", "enum": ["Constant", "Curve", "TwoCurves", "TwoConstants"] },
                    "constant": { "type": "number" },
                    "constantMin": { "type": "number" },
                    "constantMax": { "type": "number" },
                    "min": { "type": "number" },
                    "max": { "type": "number" },
                    "value": { "type": "number" },
                    "curveMultiplier": { "type": "number" },
                    "multiplier": { "type": "number" },
                    "curve": { "$ref": "#/$defs/AnimCurve" },
                    "curveMin": { "$ref": "#/$defs/AnimCurve" },
                    "curveMax": { "$ref": "#/$defs/AnimCurve" },
                    "keys": { "type": "array", "items": { "$ref": "#/$defs/AnimCurveKey" }, "minItems": 1 }
                },
                "additionalProperties": false
            }
        ]
    })
}

fn gradient_def_schema() -> Value {
    json!({
        "type": "object",
        "description": "Unity Gradient with up to 8 colorKeys and 8 alphaKeys.",
        "properties": {
            "mode": { "type": "string", "enum": ["Blend", "Fixed", "PerceptualBlend"] },
            "colorKeys": {
                "type": "array",
                "minItems": 1,
                "maxItems": 8,
                "items": {
                    "type": "object",
                    "properties": {
                        "color": { "$ref": "#/$defs/Color" },
                        "time": { "type": "number", "minimum": 0, "maximum": 1 }
                    },
                    "required": ["color"],
                    "additionalProperties": false
                }
            },
            "alphaKeys": {
                "type": "array",
                "minItems": 1,
                "maxItems": 8,
                "items": {
                    "type": "object",
                    "properties": {
                        "alpha": { "type": "number", "minimum": 0, "maximum": 1 },
                        "time": { "type": "number", "minimum": 0, "maximum": 1 }
                    },
                    "required": ["alpha"],
                    "additionalProperties": false
                }
            }
        },
        "additionalProperties": false
    })
}

fn min_max_gradient_def_schema() -> Value {
    json!({
        "description": "ParticleSystem.MinMaxGradient: Color, Gradient ({colorKeys, alphaKeys?}), or object with mode ('Color' | 'Gradient' | 'TwoColors' | 'TwoGradients' | 'RandomColor').",
        "anyOf": [
            { "$ref": "#/$defs/Color" },
            { "$ref": "#/$defs/Gradient" },
            {
                "type": "object",
                "properties": {
                    "mode": { "type": "string", "enum": ["Color", "Gradient", "TwoColors", "TwoGradients", "RandomColor"] },
                    "color": { "$ref": "#/$defs/Color" },
                    "colorMin": { "$ref": "#/$defs/Color" },
                    "colorMax": { "$ref": "#/$defs/Color" },
                    "gradient": { "$ref": "#/$defs/Gradient" },
                    "gradientMin": { "$ref": "#/$defs/Gradient" },
                    "gradientMax": { "$ref": "#/$defs/Gradient" }
                },
                "additionalProperties": false
            }
        ]
    })
}

fn particle_system_defs() -> Value {
    json!({
        "Vec3": vec3_schema(),
        "Color": color_schema(),
        "AnimCurveKey": animation_curve_key_schema(),
        "AnimCurve": {
            "description": "AnimationCurve as keyframe array [{time, value, inTangent?, outTangent?}] or {keys: [...], preWrapMode?, postWrapMode?}.",
            "anyOf": [
                { "type": "array", "items": { "$ref": "#/$defs/AnimCurveKey" }, "minItems": 1 },
                {
                    "type": "object",
                    "properties": {
                        "keys": { "type": "array", "items": { "$ref": "#/$defs/AnimCurveKey" }, "minItems": 1 },
                        "preWrapMode": { "type": "string" },
                        "postWrapMode": { "type": "string" }
                    },
                    "required": ["keys"],
                    "additionalProperties": false
                }
            ]
        },
        "MinMaxCurve": min_max_curve_def_schema(),
        "Gradient": gradient_def_schema(),
        "MinMaxGradient": min_max_gradient_def_schema()
    })
}

fn layer_collision_entry_schema() -> Value {
    json!({
        "type": "object",
        "properties": {
            "layerA": layer_schema(),
            "layerB": layer_schema(),
            "collide": { "type": "boolean", "description": "true to allow collisions between layerA and layerB; false to ignore collisions." }
        },
        "required": ["layerA", "layerB", "collide"],
        "additionalProperties": false
    })
}

fn vec4_schema() -> Value {
    json!({
        "description": "[x, y, z, w] array or {x, y, z, w} object.",
        "oneOf": [
            { "type": "array", "items": { "type": "number" }, "minItems": 4, "maxItems": 4 },
            {
                "type": "object",
                "properties": {
                    "x": { "type": "number" },
                    "y": { "type": "number" },
                    "z": { "type": "number" },
                    "w": { "type": "number" }
                }
            }
        ]
    })
}

fn cell_pos_schema() -> Value {
    json!({
        "description": "Tilemap cell coordinates as [x, y], [x, y, z], or {x, y, z?} (integers; z defaults to 0).",
        "anyOf": [
            { "type": "array", "items": { "type": "integer" }, "minItems": 2, "maxItems": 3 },
            {
                "type": "object",
                "properties": {
                    "x": { "type": "integer" },
                    "y": { "type": "integer" },
                    "z": { "type": "integer" }
                },
                "required": ["x", "y"]
            }
        ]
    })
}

fn rect_schema() -> Value {
    json!({
        "description": "Rectangle as [x, y, width, height] or {x, y, width, height} (pixels from bottom-left).",
        "oneOf": [
            { "type": "array", "items": { "type": "number" }, "minItems": 4, "maxItems": 4 },
            {
                "type": "object",
                "properties": {
                    "x": { "type": "number" },
                    "y": { "type": "number" },
                    "width": { "type": "number" },
                    "height": { "type": "number" }
                },
                "required": ["x", "y", "width", "height"]
            }
        ]
    })
}

fn rect_transform_preset_schema() -> Value {
    json!({
        "type": "string",
        "enum": [
            "stretch",
            "stretch_all",
            "center",
            "top_left",
            "top_center",
            "top_right",
            "middle_left",
            "middle_center",
            "middle_right",
            "bottom_left",
            "bottom_center",
            "bottom_right",
            "top_stretch",
            "middle_stretch",
            "bottom_stretch",
            "stretch_left",
            "stretch_center",
            "stretch_right"
        ],
        "description": "Optional anchor preset applied before any explicit anchor/offset/sizeDelta overrides."
    })
}

fn ui_create_properties() -> Value {
    let mut props = match json!({
        "kind": {
            "type": "string",
            "enum": [
                "canvas",
                "panel",
                "image",
                "button",
                "text",
                "slider",
                "toggle",
                "input_field",
                "scroll_view",
                "horizontal_layout",
                "vertical_layout",
                "grid_layout"
            ],
            "description": "UI element kind to create."
        },
        "name": { "type": "string", "description": "Optional GameObject name." },
        "parentId": { "type": "string", "description": "Optional parent GameObject handle. If omitted for non-canvas elements, attaches to an existing Canvas in the scene or creates one automatically." },
        "scene": { "type": "string", "description": "Optional target scene name, path, index, or handle." },
        "text": { "type": "string", "description": "Text content for text, button label, toggle label, or input_field." },
        "placeholder": { "type": "string", "description": "Placeholder text for input_field." },
        "fontSize": { "type": "number", "minimum": 1, "description": "Font size for text or child label." },
        "color": color_schema(),
        "textColor": color_schema(),
        "spritePath": { "type": "string", "description": "Optional Sprite asset path ('Assets/...png' or 'Assets/...png:subSpriteName') for Image components." },
        "useTmp": { "type": "boolean", "description": "Force TextMeshProUGUI (true) or UnityEngine.UI.Text (false). Defaults to TMP only when TMP default font is available, else UnityEngine.UI.Text with LegacyRuntime.ttf." },
        "raycastTarget": { "type": "boolean", "description": "Override Graphic.raycastTarget on the primary graphic." },
        "preset": rect_transform_preset_schema(),
        "anchorMin": vec2_schema(),
        "anchorMax": vec2_schema(),
        "pivot": vec2_schema(),
        "anchoredPosition": vec2_schema(),
        "sizeDelta": vec2_schema(),
        "offsetMin": vec2_schema(),
        "offsetMax": vec2_schema()
    }) {
        Value::Object(map) => map,
        _ => Map::new(),
    };

    if let Value::Object(extra) = json!({
        "renderMode": { "type": "string", "enum": ["ScreenSpaceOverlay", "ScreenSpaceCamera", "WorldSpace"], "description": "Canvas renderMode (canvas only)." },
        "worldCameraId": { "type": "string", "description": "Optional Camera handle for ScreenSpaceCamera/WorldSpace canvas." },
        "sortingOrder": { "type": "integer", "description": "Canvas sortingOrder (canvas only)." },
        "scaleMode": { "type": "string", "enum": ["ConstantPixelSize", "ScaleWithScreenSize", "ConstantPhysicalSize"], "description": "CanvasScaler uiScaleMode (canvas only)." },
        "referenceResolution": vec2_schema(),
        "matchWidthOrHeight": { "type": "number", "minimum": 0, "maximum": 1, "description": "CanvasScaler matchWidthOrHeight when using ScaleWithScreenSize." },
        "ensureEventSystem": { "type": "boolean", "default": true, "description": "Ensure an EventSystem with appropriate input module exists when creating a canvas." },
        "minValue": { "type": "number", "description": "Slider minimum value (slider only)." },
        "maxValue": { "type": "number", "description": "Slider maximum value (slider only)." },
        "value": { "type": "number", "description": "Initial Slider value (slider only)." },
        "wholeNumbers": { "type": "boolean", "description": "Slider wholeNumbers toggle (slider only)." },
        "isOn": { "type": "boolean", "description": "Initial Toggle isOn state (toggle only)." },
        "spacing": {
            "description": "Layout group spacing (number for horizontal/vertical layout, [x, y] or number for grid_layout).",
            "oneOf": [
                { "type": "number" },
                vec2_schema()
            ]
        },
        "padding": {
            "description": "Layout group padding as integer, [left, right, top, bottom], or {left, right, top, bottom}.",
            "oneOf": [
                { "type": "integer" },
                { "type": "array", "items": { "type": "integer" }, "minItems": 4, "maxItems": 4 },
                {
                    "type": "object",
                    "properties": {
                        "left": { "type": "integer" },
                        "right": { "type": "integer" },
                        "top": { "type": "integer" },
                        "bottom": { "type": "integer" }
                    }
                }
            ]
        },
        "childAlignment": {
            "type": "string",
            "enum": [
                "UpperLeft",
                "UpperCenter",
                "UpperRight",
                "MiddleLeft",
                "MiddleCenter",
                "MiddleRight",
                "LowerLeft",
                "LowerCenter",
                "LowerRight"
            ],
            "description": "Layout group childAlignment."
        },
        "childControlWidth": { "type": "boolean" },
        "childControlHeight": { "type": "boolean" },
        "childForceExpandWidth": { "type": "boolean" },
        "childForceExpandHeight": { "type": "boolean" },
        "cellSize": vec2_schema(),
        "constraint": { "type": "string", "enum": ["Flexible", "FixedColumnCount", "FixedRowCount"], "description": "GridLayoutGroup constraint." },
        "constraintCount": { "type": "integer", "minimum": 1, "description": "GridLayoutGroup constraintCount." },
        "undoGroupName": { "type": "string" }
    }) {
        props.extend(extra);
    }

    Value::Object(props)
}

fn position_2d_or_3d_schema() -> Value {
    json!({
        "description": "2D or 3D position as [x, y], [x, y, z], or {x, y, z?}.",
        "anyOf": [
            { "type": "array", "items": { "type": "number" }, "minItems": 2, "maxItems": 3 },
            {
                "type": "object",
                "properties": {
                    "x": { "type": "number" },
                    "y": { "type": "number" },
                    "z": { "type": "number" }
                }
            }
        ]
    })
}

fn animator_condition_schema() -> Value {
    json!({
        "type": "array",
        "items": {
            "type": "object",
            "properties": {
                "parameter": { "type": "string" },
                "mode": { "type": "string", "enum": ["If", "IfNot", "Greater", "Less", "Equals", "NotEqual"] },
                "threshold": { "type": "number" }
            },
            "required": ["parameter", "mode"]
        }
    })
}

fn animator_edit_operation_schema() -> Value {
    json!({
        "type": "object",
        "properties": {
            "op": {
                "type": "string",
                "enum": [
                    "add_parameter",
                    "remove_parameter",
                    "add_layer",
                    "remove_layer",
                    "add_state",
                    "edit_state",
                    "remove_state",
                    "set_default_state",
                    "add_transition",
                    "remove_transition"
                ]
            },
            "layer": { "oneOf": [{ "type": "integer", "minimum": 0 }, { "type": "string" }] },
            "name": { "type": "string" },
            "newName": { "type": "string" },
            "type": { "type": "string", "enum": ["Float", "Int", "Bool", "Trigger"] },
            "defaultFloat": { "type": "number" },
            "defaultInt": { "type": "integer" },
            "defaultBool": { "type": "boolean" },
            "defaultWeight": { "type": "number", "minimum": 0, "maximum": 1 },
            "blendingMode": { "type": "string", "enum": ["Override", "Additive"] },
            "ikPass": { "type": "boolean" },
            "motionPath": { "oneOf": [{ "type": "string" }, { "type": "null" }] },
            "speed": { "type": "number" },
            "cycleOffset": { "type": "number" },
            "writeDefaultValues": { "type": "boolean" },
            "mirror": { "type": "boolean" },
            "tag": { "type": "string" },
            "position": position_2d_or_3d_schema(),
            "setDefault": { "type": "boolean" },
            "from": { "type": "string" },
            "to": { "type": "string" },
            "index": { "type": "integer", "minimum": 0 },
            "hasExitTime": { "type": "boolean" },
            "exitTime": { "type": "number" },
            "duration": { "type": "number" },
            "hasFixedDuration": { "type": "boolean" },
            "offset": { "type": "number" },
            "canTransitionToSelf": { "type": "boolean" },
            "solo": { "type": "boolean" },
            "mute": { "type": "boolean" },
            "conditions": animator_condition_schema()
        },
        "required": ["op"]
    })
}

fn build_schema_with_timeout(
    properties: Value,
    required: &[&str],
    include_wait_options: bool,
    default_timeout_ms: u64,
) -> Value {
    let mut props_map = match properties {
        Value::Object(map) => map,
        _ => Map::new(),
    };
    if include_wait_options {
        props_map
            .entry("wait".to_string())
            .or_insert_with(|| {
                json!({
                    "type": "boolean",
                    "default": true,
                    "description": "Wait for transitional engine phases (EnteringPlay, ExitingPlay, Compiling, ReloadingDomain) to finish instead of failing with 'busy'."
                })
            });
        props_map.entry("timeoutMs".to_string()).or_insert_with(|| {
            json!({
                "type": "integer",
                "minimum": 1,
                "default": default_timeout_ms,
                "description": "Maximum milliseconds to wait for readiness and execution."
            })
        });
    }

    let mut schema = Map::new();
    schema.insert("type".to_string(), Value::String("object".to_string()));
    schema.insert("properties".to_string(), Value::Object(props_map));
    if !required.is_empty() {
        schema.insert(
            "required".to_string(),
            Value::Array(
                required
                    .iter()
                    .map(|name| Value::String((*name).to_string()))
                    .collect(),
            ),
        );
    }
    schema.insert("additionalProperties".to_string(), Value::Bool(false));
    Value::Object(schema)
}

fn main_tool(
    name: &str,
    description: &str,
    properties: Value,
    required: &[&str],
) -> ToolDefinition {
    ToolDefinition {
        name: name.to_string(),
        description: description.to_string(),
        input_schema: build_schema_with_timeout(
            properties,
            required,
            true,
            default_timeout_ms_for_tool(name),
        ),
    }
}

fn main_tool_with_defs(
    name: &str,
    description: &str,
    properties: Value,
    required: &[&str],
    defs: Value,
) -> ToolDefinition {
    let mut schema = build_schema_with_timeout(
        properties,
        required,
        true,
        default_timeout_ms_for_tool(name),
    );
    if let Some(obj) = schema.as_object_mut() {
        obj.insert("$defs".to_string(), defs);
    }
    ToolDefinition {
        name: name.to_string(),
        description: description.to_string(),
        input_schema: schema,
    }
}

fn immediate_tool(
    name: &str,
    description: &str,
    properties: Value,
    required: &[&str],
) -> ToolDefinition {
    ToolDefinition {
        name: name.to_string(),
        description: description.to_string(),
        input_schema: build_schema_with_timeout(
            properties,
            required,
            false,
            DEFAULT_COMMAND_TIMEOUT_MS,
        ),
    }
}

fn build_all_tools() -> Vec<ToolDefinition> {
    vec![
        // ── Section 2: Session Lifecycle & Play Mode (7) ──────────────────────────────────
        immediate_tool(
            "session_status",
            "Returns current session phase/mode, compile diagnostics summary, console counts, open scenes, undo/redo availability, and editor camera state immediately from Rust.",
            json!({}),
            &[],
        ),
        main_tool(
            "session_close",
            "Closes the Edit session cleanly. Refuses if dirty scenes exist unless save: true or discard: true is passed.",
            json!({
                "save": { "type": "boolean", "default": false, "description": "Save dirty scenes and assets before closing." },
                "discard": { "type": "boolean", "default": false, "description": "Discard unsaved changes before closing." }
            }),
            &[],
        ),
        main_tool(
            "play_enter",
            "Snapshots all open scenes (including unsaved edits and isDirty flags) into private storage and enters Play mode.",
            json!({
                "disableDomainReload": { "type": "boolean", "description": "Override Enter Play Mode Options to skip domain reload." },
                "disableSceneReload": { "type": "boolean", "description": "Override Enter Play Mode Options to skip scene reload." }
            }),
            &[],
        ),
        main_tool(
            "play_stop",
            "Exits Play mode, destroys runtime objects, and restores all pre-Play open scenes including unsaved edits and isDirty flags.",
            json!({}),
            &[],
        ),
        main_tool("play_pause", "Pauses Play mode simulation.", json!({}), &[]),
        main_tool(
            "play_resume",
            "Resumes paused Play mode simulation.",
            json!({}),
            &[],
        ),
        main_tool(
            "play_step",
            "Advances Play mode by one or more frames while paused.",
            json!({
                "frames": { "type": "integer", "minimum": 1, "default": 1, "description": "Number of Play frames to step." }
            }),
            &[],
        ),
        // ── Section 3: Scenes (9) ─────────────────────────────────────────────────────────
        main_tool(
            "scene_new",
            "Creates a new scene in Edit mode.",
            json!({
                "setup": {
                    "type": "string",
                    "enum": ["DefaultGameObjects", "EmptyScene"],
                    "default": "DefaultGameObjects",
                    "description": "Initial scene setup."
                },
                "mode": {
                    "type": "string",
                    "enum": ["Single", "Additive"],
                    "default": "Single",
                    "description": "Replace open scenes or open additively."
                }
            }),
            &[],
        ),
        main_tool(
            "scene_open",
            "Opens an existing scene asset by project path.",
            json!({
                "path": { "type": "string", "description": "Project-relative path (e.g. 'Assets/Scenes/Main.unity')." },
                "mode": {
                    "type": "string",
                    "enum": ["Single", "Additive", "AdditiveWithoutLoading"],
                    "default": "Single",
                    "description": "Scene open mode."
                }
            }),
            &["path"],
        ),
        main_tool(
            "scene_close",
            "Closes or unloads an open scene.",
            json!({
                "scene": { "type": "string", "description": "Scene path, name, index, or 'handle:<id>'. Defaults to active scene." },
                "remove": { "type": "boolean", "default": true, "description": "Remove the scene from the hierarchy when true; unload only when false." }
            }),
            &[],
        ),
        main_tool(
            "scene_set_active",
            "Sets the active scene among loaded open scenes.",
            json!({
                "scene": { "type": "string", "description": "Scene path, name, index, or 'handle:<id>'." }
            }),
            &["scene"],
        ),
        main_tool(
            "scene_save",
            "Saves an open scene (supply path for untitled scenes).",
            json!({
                "scene": { "type": "string", "description": "Scene path, name, index, or 'handle:<id>'. Defaults to active scene." },
                "path": { "type": "string", "description": "Optional destination path (required for untitled scenes)." }
            }),
            &[],
        ),
        main_tool(
            "scene_save_as",
            "Saves an open scene to a new asset path.",
            json!({
                "scene": { "type": "string", "description": "Scene path, name, index, or 'handle:<id>'. Defaults to active scene." },
                "path": { "type": "string", "description": "Destination project-relative '.unity' path." },
                "saveAsCopy": { "type": "boolean", "default": false, "description": "Save a copy without changing the open scene's path." }
            }),
            &["path"],
        ),
        main_tool(
            "scene_save_all",
            "Saves all open scenes that have asset paths.",
            json!({}),
            &[],
        ),
        main_tool(
            "scene_hierarchy",
            "Returns the hierarchy of open scenes (or a subtree rooted at rootId) with generation-checked handles, components, and prefab info.",
            json!({
                "scene": { "type": "string", "description": "Optional scene path, name, index, or 'handle:<id>' filter." },
                "rootId": { "type": "string", "description": "Optional root GameObject handle to return a subtree." },
                "maxDepth": { "type": "integer", "minimum": 0, "description": "Maximum child depth." },
                "includeComponents": { "type": "boolean", "default": true, "description": "Include component summaries on each GameObject." }
            }),
            &[],
        ),
        main_tool(
            "scene_find",
            "Searches open scenes for GameObjects matching name, path, tag, layer, componentType, or prefabAssetPath.",
            json!({
                "name": { "type": "string", "description": "Name filter text or regex." },
                "matchMode": { "type": "string", "enum": ["substring", "exact", "regex"], "default": "substring" },
                "path": { "type": "string", "description": "Exact or suffix hierarchy path." },
                "tag": { "type": "string", "description": "Exact Unity tag." },
                "layer": layer_schema(),
                "componentType": { "type": "string", "description": "Component type short or full name." },
                "prefabAssetPath": { "type": "string", "description": "Source prefab asset path." },
                "scene": { "type": "string", "description": "Optional scene filter." },
                "maxDepth": { "type": "integer", "minimum": 0 },
                "offset": { "type": "integer", "minimum": 0, "default": 0 },
                "limit": { "type": "integer", "minimum": 1, "maximum": 5000, "default": 200 }
            }),
            &[],
        ),
        // ── Section 4: GameObjects, Transforms, Components, Properties & Undo (16) ─────────
        main_tool_with_defs(
            "gameobject_create",
            "Creates an empty or primitive GameObject with optional parent, scene, transform, active state, tag, and layer.",
            json!({
                "name": { "type": "string", "description": "GameObject name." },
                "primitive": {
                    "type": "string",
                    "enum": ["Cube", "Sphere", "Capsule", "Cylinder", "Plane", "Quad"],
                    "description": "Optional built-in primitive shape."
                },
                "parentId": { "type": "string", "description": "Optional parent GameObject handle." },
                "scene": { "type": "string", "description": "Optional destination scene when parentId is omitted." },
                "position": { "$ref": "#/$defs/vec3" },
                "localPosition": { "$ref": "#/$defs/vec3" },
                "rotation": { "$ref": "#/$defs/quat" },
                "localRotation": { "$ref": "#/$defs/quat" },
                "eulerAngles": { "$ref": "#/$defs/vec3" },
                "localEulerAngles": { "$ref": "#/$defs/vec3" },
                "localScale": { "$ref": "#/$defs/vec3" },
                "active": { "type": "boolean" },
                "tag": { "type": "string" },
                "layer": layer_schema(),
                "undoGroupName": { "type": "string" }
            }),
            &[],
            json!({
                "vec3": vec3_schema(),
                "quat": quat_schema()
            }),
        ),
        main_tool(
            "gameobject_duplicate",
            "Duplicates a GameObject (and its hierarchy/components) with Undo registration.",
            json!({
                "id": { "type": "string", "description": "Source GameObject handle." },
                "name": { "type": "string", "description": "Optional name for the duplicate." },
                "parentId": { "type": "string", "description": "Optional parent GameObject handle." },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        main_tool(
            "gameobject_delete",
            "Deletes a GameObject from the scene.",
            json!({
                "id": { "type": "string", "description": "GameObject handle to delete." },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        main_tool(
            "gameobject_modify",
            "Modifies a GameObject's name, active state, parent, sibling index, tag, layer, or selection.",
            json!({
                "id": { "type": "string", "description": "GameObject handle." },
                "name": { "type": "string" },
                "active": { "type": "boolean" },
                "parentId": { "type": ["string", "null"], "description": "New parent GameObject handle, or null to unparent to scene root." },
                "worldPositionStays": { "type": "boolean", "default": true },
                "siblingIndex": { "type": "integer", "minimum": 0 },
                "tag": { "type": "string" },
                "layer": layer_schema(),
                "select": { "type": "boolean", "description": "Set as Selection.activeGameObject when true." },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        main_tool(
            "transform_get",
            "Reads local and world position, rotation, Euler angles, localScale, lossyScale, and basis vectors of a GameObject.",
            json!({
                "id": { "type": "string", "description": "GameObject handle." }
            }),
            &["id"],
        ),
        main_tool(
            "transform_set",
            "Sets local or world position, rotation (quaternion) or eulerAngles, and localScale of a GameObject with Undo.",
            json!({
                "id": { "type": "string", "description": "GameObject handle." },
                "space": { "type": "string", "enum": ["local", "world"], "default": "local" },
                "position": vec3_schema(),
                "localPosition": vec3_schema(),
                "rotation": quat_schema(),
                "localRotation": quat_schema(),
                "eulerAngles": vec3_schema(),
                "localEulerAngles": vec3_schema(),
                "localScale": vec3_schema(),
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        main_tool(
            "component_add",
            "Adds a Component to a GameObject by short or full type name.",
            json!({
                "gameObjectId": { "type": "string", "description": "Target GameObject handle." },
                "type": { "type": "string", "description": "Component type name (short or namespace-qualified)." },
                "undoGroupName": { "type": "string" }
            }),
            &["gameObjectId", "type"],
        ),
        main_tool(
            "component_remove",
            "Removes a Component from its GameObject.",
            json!({
                "id": { "type": "string", "description": "Component handle to remove." },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        main_tool(
            "component_set_enabled",
            "Sets the enabled state of a Behaviour, Renderer, or Collider component.",
            json!({
                "id": { "type": "string", "description": "Component handle." },
                "enabled": { "type": "boolean" },
                "undoGroupName": { "type": "string" }
            }),
            &["id", "enabled"],
        ),
        main_tool(
            "component_reorder",
            "Reorders a Component up, down, or to a specific targetIndex (>= 1) with Undo.",
            json!({
                "id": { "type": "string", "description": "Component handle." },
                "direction": { "type": "string", "enum": ["up", "down"] },
                "targetIndex": { "type": "integer", "minimum": 1 },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        main_tool(
            "property_get",
            "Reads a SerializedProperty (or lists all visible properties when propertyPath is omitted) on a GameObject or Component.",
            json!({
                "targetId": { "type": "string", "description": "GameObject, Component, or Object handle." },
                "propertyPath": { "type": "string", "description": "SerializedProperty path; omit to list all visible properties." }
            }),
            &["targetId"],
        ),
        main_tool(
            "property_set",
            "Validates and sets a SerializedProperty value on a GameObject or Component with Undo (never leaves partial mutations).",
            json!({
                "targetId": { "type": "string", "description": "GameObject, Component, or Object handle." },
                "propertyPath": { "type": "string", "description": "SerializedProperty path." },
                "value": { "description": "JSON value matching the property's serialized type." },
                "undoGroupName": { "type": "string" }
            }),
            &["targetId", "propertyPath", "value"],
        ),
        main_tool(
            "undo_begin_group",
            "Starts an explicit Undo group to collapse multiple mutations into one undoable step.",
            json!({
                "name": { "type": "string", "default": "MCP Undo Group" }
            }),
            &[],
        ),
        main_tool(
            "undo_end_group",
            "Ends and optionally collapses an explicit Undo group.",
            json!({
                "groupId": { "type": "integer", "description": "Group ID returned by undo_begin_group." },
                "collapse": { "type": "boolean", "default": true }
            }),
            &[],
        ),
        main_tool(
            "undo",
            "Performs one or more Undo steps.",
            json!({
                "steps": { "type": "integer", "minimum": 1, "maximum": 100, "default": 1 }
            }),
            &[],
        ),
        main_tool(
            "redo",
            "Performs one or more Redo steps.",
            json!({
                "steps": { "type": "integer", "minimum": 1, "maximum": 100, "default": 1 }
            }),
            &[],
        ),
        // ── Section 5: Prefabs (9) ────────────────────────────────────────────────────────
        main_tool(
            "prefab_instantiate",
            "Instantiates a prefab asset into a scene while preserving prefab linkage.",
            json!({
                "assetPath": { "type": "string", "description": "Prefab asset path (e.g. 'Assets/Prefabs/Hero.prefab')." },
                "name": { "type": "string", "description": "Optional name override for the instantiated prefab root." },
                "parentId": { "type": "string", "description": "Optional parent GameObject handle." },
                "scene": { "type": "string", "description": "Optional target scene when parentId is omitted." },
                "position": vec3_schema(),
                "localPosition": vec3_schema(),
                "rotation": quat_schema(),
                "localRotation": quat_schema(),
                "eulerAngles": vec3_schema(),
                "localEulerAngles": vec3_schema(),
                "localScale": vec3_schema(),
                "undoGroupName": { "type": "string" }
            }),
            &["assetPath"],
        ),
        main_tool(
            "prefab_overrides_get",
            "Lists source prefab asset path/GUID, property modifications (with instanceValue vs prefabValue), object overrides, added/removed components, and added GameObjects on a prefab instance.",
            json!({
                "id": { "type": "string", "description": "Prefab instance GameObject handle." }
            }),
            &["id"],
        ),
        main_tool(
            "prefab_override_apply",
            "Applies overrides from a prefab instance (whole instance, one object, or one property) back to its source prefab asset with Undo/Redo and dirty-asset save.",
            json!({
                "id": { "type": "string", "description": "Prefab instance GameObject handle." },
                "targetId": { "type": "string", "description": "Optional specific object/component handle inside the instance." },
                "propertyPath": { "type": "string", "description": "Optional specific SerializedProperty path (requires targetId)." },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        main_tool(
            "prefab_override_revert",
            "Reverts overrides on a prefab instance (whole instance, one object, or one property) with Undo/Redo.",
            json!({
                "id": { "type": "string", "description": "Prefab instance GameObject handle." },
                "targetId": { "type": "string", "description": "Optional specific object/component handle inside the instance." },
                "propertyPath": { "type": "string", "description": "Optional specific SerializedProperty path (requires targetId)." },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        main_tool(
            "prefab_create",
            "Saves a scene GameObject as a new prefab asset (or prefab variant if it is already a prefab instance).",
            json!({
                "gameObjectId": { "type": "string", "description": "Scene GameObject handle." },
                "assetPath": { "type": "string", "description": "Destination '.prefab' asset path." },
                "connect": { "type": "boolean", "default": true, "description": "Connect the scene GameObject as an instance of the saved prefab." }
            }),
            &["gameObjectId", "assetPath"],
        ),
        main_tool(
            "prefab_unpack",
            "Unpacks a prefab instance into plain scene GameObjects with Undo/Redo (outermost root or completely nested).",
            json!({
                "id": { "type": "string", "description": "Prefab instance GameObject handle." },
                "mode": {
                    "type": "string",
                    "enum": ["OutermostRoot", "Completely"],
                    "description": "Unpack mode ('OutermostRoot' or 'Completely')."
                },
                "completely": {
                    "type": "boolean",
                    "description": "Shorthand for mode: false => OutermostRoot, true => Completely."
                },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        main_tool(
            "prefab_edit_open",
            "Loads a prefab asset into an isolated preview edit stage (LoadPrefabContents) so standard object/component/property tools can edit it directly.",
            json!({
                "assetPath": { "type": "string", "description": "Prefab asset path to open." }
            }),
            &["assetPath"],
        ),
        main_tool(
            "prefab_edit_save",
            "Saves an open prefab edit stage back to its prefab asset.",
            json!({
                "sessionId": { "type": "string", "description": "Optional prefab stage sessionId (defaults to most recently opened)." },
                "assetPath": { "type": "string", "description": "Optional alternate save path." }
            }),
            &[],
        ),
        main_tool(
            "prefab_edit_close",
            "Closes and unloads an open prefab edit stage.",
            json!({
                "sessionId": { "type": "string", "description": "Optional prefab stage sessionId (defaults to most recently opened)." },
                "save": { "type": "boolean", "default": false, "description": "Save changes before closing." }
            }),
            &[],
        ),
        // ── Section 6: Assets, Importers & Project Settings (15) ──────────────────────────
        main_tool(
            "asset_list",
            "Lists assets under a project folder with optional glob pattern and type filter.",
            json!({
                "folder": { "type": "string", "default": "Assets" },
                "pattern": { "type": "string", "description": "Optional filename/path glob (e.g. '*.mat')." },
                "type": { "type": "string", "description": "Optional main asset type name." },
                "offset": { "type": "integer", "minimum": 0, "default": 0 },
                "limit": { "type": "integer", "minimum": 1, "maximum": 5000, "default": 200 }
            }),
            &[],
        ),
        main_tool(
            "asset_find",
            "Searches project assets via AssetDatabase.FindAssets by query, type, labels, folders, or GUID.",
            json!({
                "query": { "type": "string" },
                "type": { "type": "string" },
                "labels": { "type": "array", "items": { "type": "string" } },
                "folder": { "type": "string" },
                "folders": { "type": "array", "items": { "type": "string" } },
                "guid": { "type": "string" },
                "offset": { "type": "integer", "minimum": 0, "default": 0 },
                "limit": { "type": "integer", "minimum": 1, "maximum": 5000, "default": 200 }
            }),
            &[],
        ),
        main_tool(
            "asset_info",
            "Returns GUID, path, type, labels, importer type, and optional dependencies for an asset.",
            json!({
                "path": { "type": "string" },
                "guid": { "type": "string" },
                "includeDependencies": { "type": "boolean", "default": true },
                "recursiveDependencies": { "type": "boolean", "default": true }
            }),
            &[],
        ),
        main_tool(
            "asset_create",
            "Creates a folder, Material, ScriptableObject, C# script, AnimationClip, Prefab, or text asset.",
            json!({
                "kind": {
                    "type": "string",
                    "enum": ["folder", "material", "scriptableObject", "script", "animationClip", "prefab", "text"]
                },
                "path": { "type": "string", "description": "Project-relative path under Assets/ or Packages/." },
                "shader": { "type": "string", "default": "Standard", "description": "Shader name for kind='material'." },
                "typeName": { "type": "string", "description": "ScriptableObject type name for kind='scriptableObject'." },
                "contents": { "type": "string", "description": "File text for kind='script' or 'text'." },
                "overwrite": { "type": "boolean", "default": false }
            }),
            &["kind", "path"],
        ),
        main_tool(
            "asset_copy",
            "Copies an asset to a new project path.",
            json!({
                "sourcePath": { "type": "string" },
                "destPath": { "type": "string" }
            }),
            &["sourcePath", "destPath"],
        ),
        main_tool(
            "asset_move",
            "Moves or renames an asset while preserving its GUID and .meta references.",
            json!({
                "sourcePath": { "type": "string" },
                "destPath": { "type": "string" }
            }),
            &["sourcePath", "destPath"],
        ),
        main_tool(
            "asset_delete",
            "Deletes an asset and its .meta file.",
            json!({
                "path": { "type": "string" }
            }),
            &["path"],
        ),
        main_tool(
            "asset_property_get",
            "Reads a SerializedProperty (or lists all properties) on an asset such as a Material or ScriptableObject.",
            json!({
                "path": { "type": "string" },
                "propertyPath": { "type": "string" }
            }),
            &["path"],
        ),
        main_tool(
            "asset_property_set",
            "Sets a SerializedProperty on an asset and optionally saves it to disk.",
            json!({
                "path": { "type": "string" },
                "propertyPath": { "type": "string" },
                "value": { "description": "JSON value matching the property's serialized type." },
                "save": { "type": "boolean", "default": true }
            }),
            &["path", "propertyPath", "value"],
        ),
        main_tool(
            "importer_get",
            "Reads AssetImporter properties (TextureImporter, ModelImporter, AudioImporter, MonoImporter, etc.) for an asset.",
            json!({
                "path": { "type": "string" },
                "propertyPath": { "type": "string" }
            }),
            &["path"],
        ),
        main_tool(
            "importer_set",
            "Updates AssetImporter properties and optionally saves & reimports the asset.",
            json!({
                "path": { "type": "string" },
                "properties": { "type": "object", "description": "Map of SerializedProperty path -> JSON value." },
                "propertyPath": { "type": "string", "description": "Single property path when not passing 'properties'." },
                "value": { "description": "Single property value paired with 'propertyPath'." },
                "reimport": { "type": "boolean", "default": true }
            }),
            &["path"],
        ),
        main_tool(
            "asset_refresh",
            "Refreshes the AssetDatabase to pick up external filesystem changes.",
            json!({}),
            &[],
        ),
        main_tool(
            "asset_reimport",
            "Forces reimport of a specific asset.",
            json!({
                "path": { "type": "string" }
            }),
            &["path"],
        ),
        main_tool(
            "project_settings_get",
            "Reads ProjectSettings sections (buildScenes, tags, layers, player, editor, scriptOrder, all) or an arbitrary ProjectSettings asset.",
            json!({
                "section": {
                    "type": "string",
                    "enum": ["all", "buildScenes", "tags", "layers", "player", "editor", "scriptOrder", "asset"],
                    "default": "all"
                },
                "assetName": { "type": "string", "description": "Settings asset name when section='asset' (e.g. 'TimeManager')." },
                "propertyPath": { "type": "string", "description": "Optional SerializedProperty path when section='asset'." }
            }),
            &[],
        ),
        main_tool(
            "project_settings_set",
            "Updates ProjectSettings sections (buildScenes, tags, layers, player, editor, scriptOrder, asset) and persists them in Unity YAML format.",
            json!({
                "section": {
                    "type": "string",
                    "enum": ["buildScenes", "tags", "layers", "player", "editor", "scriptOrder", "asset"]
                },
                "values": { "description": "Section payload (array/object for buildScenes, {add,remove} for tags, {index: name} for layers, settings object for player/editor, {path, order} for scriptOrder)." },
                "assetName": { "type": "string", "description": "Settings asset name when section='asset'." },
                "propertyPath": { "type": "string", "description": "Property path when section='asset'." },
                "value": { "description": "Property value when section='asset'." }
            }),
            &["section"],
        ),
        // ── Section 7: Editor Camera, Screenshots, Input & Wait (9) ───────────────────────
        main_tool(
            "editor_camera_get",
            "Returns the Edit-mode viewport camera transform, projection, backgroundColor, showGrid, and showGizmos state.",
            json!({}),
            &[],
        ),
        main_tool(
            "editor_camera_set",
            "Configures the Edit-mode viewport camera transform, FOV/orthographic settings, clip planes, background color, grid, and gizmos.",
            json!({
                "position": vec3_schema(),
                "rotation": quat_schema(),
                "eulerAngles": vec3_schema(),
                "fov": { "type": "number", "minimum": 1, "maximum": 179 },
                "orthographic": { "type": "boolean" },
                "orthographicSize": { "type": "number", "exclusiveMinimum": 0 },
                "nearClip": { "type": "number", "exclusiveMinimum": 0 },
                "farClip": { "type": "number", "exclusiveMinimum": 0 },
                "backgroundColor": color_schema(),
                "showGrid": { "type": "boolean" },
                "showSelectionWire": { "type": "boolean" },
                "showColliders": { "type": "boolean" },
                "showMarkers": { "type": "boolean" },
                "showGizmos": { "type": "boolean" },
                "tool": { "type": "string", "enum": ["view", "move", "rotate", "scale"] },
                "pivotSpace": { "type": "string", "enum": ["local", "global"] }
            }),
            &[],
        ),
        main_tool(
            "editor_camera_focus",
            "Frames the Edit-mode viewport camera onto a target GameObject's bounds or a world point.",
            json!({
                "targetId": { "type": "string", "description": "Optional GameObject handle to frame." },
                "point": vec3_schema(),
                "distance": { "type": "number", "exclusiveMinimum": 0 },
                "eulerAngles": vec3_schema()
            }),
            &[],
        ),
        main_tool(
            "editor_selection_get",
            "Returns the currently selected GameObject handles and active selection in the Edit viewport.",
            json!({}),
            &[],
        ),
        main_tool(
            "editor_selection_set",
            "Sets or clears the active Edit-viewport GameObject selection (shared live with the interactive viewport).",
            json!({
                "id": { "type": "string", "description": "Single GameObject handle to select." },
                "ids": {
                    "type": "array",
                    "items": { "type": "string" },
                    "description": "List of GameObject handles to select."
                },
                "activeId": { "type": "string", "description": "Optional GameObject handle to mark as activeGameObject." },
                "clear": { "type": "boolean", "default": false, "description": "Clears the selection when true." }
            }),
            &[],
        ),
        main_tool(
            "editor_tool_set",
            "Sets the active Edit-viewport transform tool ('view', 'move', 'rotate', 'scale'), pivot orientation ('local', 'global'), and grid/gizmo visibility.",
            json!({
                "tool": { "type": "string", "enum": ["view", "move", "rotate", "scale"] },
                "pivotSpace": { "type": "string", "enum": ["local", "global"] },
                "showGrid": { "type": "boolean" },
                "showGizmos": { "type": "boolean" }
            }),
            &[],
        ),
        main_tool(
            "screenshot",
            "Captures a PNG screenshot from editor_camera, game_view, or a specific scene camera and returns MCP image content + metadata.",
            json!({
                "source": {
                    "type": "string",
                    "enum": ["editor_camera", "game_view", "camera"],
                    "description": "Defaults to 'editor_camera' in Edit mode and 'game_view' in Play mode."
                },
                "cameraId": { "type": "string", "description": "Camera component or GameObject handle (implies source='camera')." },
                "cameraPath": { "type": "string", "description": "Hierarchy path or name of a Camera GameObject (implies source='camera')." },
                "width": { "type": "integer", "minimum": 16, "maximum": 4096 },
                "height": { "type": "integer", "minimum": 16, "maximum": 4096 },
                "savePath": { "type": "string", "description": "Optional file path to also write the PNG bytes to disk." }
            }),
            &[],
        ),
        main_tool(
            "input_mouse",
            "Injects mouse move, button down/up, click, drag, or scroll wheel events into the running engine.",
            json!({
                "action": { "type": "string", "enum": ["move", "down", "up", "click", "drag", "scroll"] },
                "x": { "type": "number", "description": "Viewport X in pixels from top-left." },
                "y": { "type": "number", "description": "Viewport Y in pixels from top-left." },
                "toX": { "type": "number", "description": "Drag destination X in pixels." },
                "toY": { "type": "number", "description": "Drag destination Y in pixels." },
                "deltaX": { "type": "number", "description": "Horizontal scroll delta in notches." },
                "deltaY": { "type": "number", "description": "Vertical scroll delta in notches." },
                "button": { "type": "integer", "minimum": 0, "maximum": 6, "default": 0 },
                "steps": { "type": "integer", "minimum": 1, "maximum": 120, "default": 5, "description": "Interpolation frames for drag." }
            }),
            &["action"],
        ),
        main_tool(
            "input_key",
            "Injects keyboard down, up, or press events using Unity KeyCode names.",
            json!({
                "action": { "type": "string", "enum": ["down", "up", "press"] },
                "key": { "type": "string", "description": "Unity KeyCode name (e.g. 'Space', 'W', 'Return', 'LeftArrow')." },
                "holdFrames": { "type": "integer", "minimum": 1, "maximum": 120, "default": 1, "description": "Frames to hold before release for action='press'." }
            }),
            &["action", "key"],
        ),
        main_tool(
            "input_text",
            "Injects typed text characters into the engine input stream.",
            json!({
                "text": { "type": "string" }
            }),
            &["text"],
        ),
        main_tool(
            "wait_frames",
            "Advances the engine loop by N frames before returning.",
            json!({
                "frames": { "type": "integer", "minimum": 1, "maximum": 10000, "default": 1 }
            }),
            &["frames"],
        ),
        main_tool(
            "wait_for",
            "Polls frame-by-frame up to timeoutMs/maxFrames until a scene object, SerializedProperty value, or console log matches.",
            json!({
                "kind": {
                    "type": "string",
                    "enum": ["object_exists", "object_missing", "property", "console_log"]
                },
                "name": { "type": "string", "description": "Exact GameObject name for object_exists/object_missing." },
                "path": { "type": "string", "description": "Hierarchy path for object_exists/object_missing." },
                "targetId": { "type": "string", "description": "Target handle for kind='property'." },
                "propertyPath": { "type": "string", "description": "Property path for kind='property'." },
                "expected": { "description": "Expected JSON value for kind='property'." },
                "pattern": { "type": "string", "description": "Substring or regex pattern for kind='console_log'." },
                "regex": { "type": "boolean", "default": false, "description": "Interpret 'pattern' as a regex for kind='console_log'." },
                "levels": {
                    "type": "array",
                    "items": { "type": "string", "enum": ["log", "warning", "error", "assert", "exception"] }
                },
                "includeExisting": { "type": "boolean", "default": true, "description": "Check logs already buffered before wait_for started." },
                "maxFrames": { "type": "integer", "minimum": 1, "maximum": 60000, "default": 600 }
            }),
            &["kind"],
        ),
        // ── Section 8: Console, Compilation, Tests & Editor Commands (7) ──────────────────
        immediate_tool(
            "console_read",
            "Reads buffered Unity console logs immediately from Rust (persists across Play mode and domain reloads).",
            json!({
                "levels": {
                    "type": "array",
                    "items": { "type": "string", "enum": ["log", "warning", "error", "assert", "exception"] }
                },
                "search": { "type": "string", "description": "Substring or regex search query." },
                "regex": { "type": "boolean", "default": false },
                "offset": { "type": "integer", "minimum": 0, "default": 0 },
                "limit": { "type": "integer", "minimum": 1, "maximum": 4096, "default": 200 }
            }),
            &[],
        ),
        immediate_tool(
            "console_clear",
            "Clears the Rust-owned console log buffer immediately.",
            json!({}),
            &[],
        ),
        main_tool(
            "scripts_compile",
            "Compiles project scripts via Roslyn, returns structured diagnostics, and optionally performs an in-process collectible domain reload preserving open scenes.",
            json!({
                "reload": { "type": "boolean", "default": true },
                "force": { "type": "boolean", "default": false }
            }),
            &[],
        ),
        main_tool(
            "tests_run",
            "Runs Unity Test Framework tests (EditMode or PlayMode) and returns structured per-test pass/fail/skip results and captured output.",
            json!({
                "mode": { "type": "string", "enum": ["EditMode", "PlayMode"], "default": "EditMode" },
                "filter": { "type": "string", "description": "Semicolon-separated test full names or regexes." },
                "category": { "type": "string", "description": "Semicolon-separated NUnit categories." },
                "assemblyNames": { "type": "string", "description": "Semicolon-separated test assembly names." }
            }),
            &[],
        ),
        main_tool(
            "menu_list",
            "Lists registered [MenuItem] commands with priority, enabled, and checked states.",
            json!({
                "prefix": { "type": "string", "default": "" },
                "includeDisabled": { "type": "boolean", "default": true }
            }),
            &[],
        ),
        main_tool(
            "menu_execute",
            "Executes a Unity [MenuItem] command by exact menu path.",
            json!({
                "path": { "type": "string", "description": "Menu item path (e.g. 'Tools/McpTest/Ping')." }
            }),
            &["path"],
        ),
        main_tool(
            "editor_invoke",
            "Invokes a public static method on an editor or runtime type with JSON arguments.",
            json!({
                "typeName": { "type": "string", "description": "Short or namespace-qualified type name." },
                "methodName": { "type": "string", "description": "Public static method name." },
                "args": { "type": "array", "description": "Positional JSON arguments." }
            }),
            &["typeName", "methodName"],
        ),
        // ── Section 9: Introspection, Spatial Reasoning & Runtime Telemetry (5) ───────────
        main_tool(
            "type_inspect",
            "Inspects a Component, MonoBehaviour, ScriptableObject, or live object/asset and returns every serialized property path, property type, enum names/values, Range/Min/Tooltip/Header attributes, and default (and current) value.",
            json!({
                "typeName": { "type": "string", "description": "Short or full C# type name (e.g. 'Light', 'Rigidbody', 'MyPlayerController')." },
                "targetId": { "type": "string", "description": "Optional live scene object or component handle to inspect." },
                "assetPath": { "type": "string", "description": "Optional project-relative asset path (e.g. ScriptableObject '.asset')." },
                "includeHidden": { "type": "boolean", "default": false, "description": "Include [HideInInspector] and internal serialized properties." }
            }),
            &[],
        ),
        main_tool(
            "shader_properties_list",
            "Lists every declared property of a Shader or Material (name, description, type, range limits, default value, texture dimension, hidden flag, and current material value if given).",
            json!({
                "shader": { "type": "string", "description": "Shader name (e.g. 'Standard', 'Unlit/Color') or '.shader' asset path." },
                "materialPath": { "type": "string", "description": "Project-relative '.mat' asset path." },
                "materialId": { "type": "string", "description": "Handle to a Material, Renderer, or GameObject with a Renderer." },
                "includeHidden": { "type": "boolean", "default": true, "description": "Include HideInInspector shader properties." }
            }),
            &[],
        ),
        main_tool(
            "bounds_get",
            "Returns the combined world-space AABB (center, size, extents, min, max) for a GameObject from its renderers and colliders.",
            json!({
                "id": { "type": "string", "description": "Target GameObject handle." },
                "includeChildren": { "type": "boolean", "default": true, "description": "Include child GameObjects when computing combined bounds." },
                "includeRenderers": { "type": "boolean", "default": true, "description": "Include Renderer bounds." },
                "includeColliders": { "type": "boolean", "default": true, "description": "Include Collider / Collider2D bounds." },
                "includeInactive": { "type": "boolean", "default": false, "description": "Include inactive children and disabled components." }
            }),
            &["id"],
        ),
        main_tool(
            "scene_raycast",
            "Casts a ray from origin+direction or from editor_camera/camera screenUv against scene meshes and colliders, returning hits sorted by distance with world point and surface normal.",
            json!({
                "origin": vec3_schema(),
                "direction": vec3_schema(),
                "screenUv": {
                    "description": "Normalized viewport UV [u, v] or {u, v} where (0,0) is bottom-left and (1,1) is top-right.",
                    "oneOf": [
                        { "type": "array", "items": { "type": "number" }, "minItems": 2, "maxItems": 2 },
                        {
                            "type": "object",
                            "properties": {
                                "u": { "type": "number" },
                                "v": { "type": "number" },
                                "x": { "type": "number" },
                                "y": { "type": "number" }
                            }
                        }
                    ]
                },
                "cameraId": { "type": "string", "description": "Optional Camera handle for screenUv (defaults to editor_camera)." },
                "cameraPath": { "type": "string", "description": "Optional Camera hierarchy path for screenUv." },
                "maxDistance": { "type": "number", "exclusiveMinimum": 0, "default": 10000 },
                "layerMask": {
                    "description": "Integer layer bitmask, single layer name, or array of layer names/indices.",
                    "oneOf": [
                        { "type": "integer" },
                        { "type": "string" },
                        { "type": "array", "items": layer_schema() }
                    ]
                },
                "includeRenderers": { "type": "boolean", "default": true },
                "includeColliders": { "type": "boolean", "default": true },
                "includeInactive": { "type": "boolean", "default": false },
                "ignoreIds": {
                    "type": "array",
                    "items": { "type": "string" },
                    "description": "GameObject handles (and their descendants) to exclude from raycast hits."
                },
                "maxHits": { "type": "integer", "minimum": 1, "maximum": 256, "default": 32 }
            }),
            &[],
        ),
        main_tool(
            "runtime_stats",
            "Returns live frame and engine telemetry (fps, frameTimeMs, timeScale, frameCount, realtimeSinceStartup, activeCameraCount, activeAudioSourceCount, rigidbodyCount, managedHeapMb, phase).",
            json!({}),
            &[],
        ),
        // ── Section 10: AnimationClip & AnimatorController Authoring (5) ──────────────────
        main_tool(
            "animation_clip_get",
            "Reads an AnimationClip asset's curves, keyframes, loop settings, sampleRate, and events.",
            json!({
                "path": { "type": "string", "description": "Project-relative '.anim' asset path." }
            }),
            &["path"],
        ),
        main_tool(
            "animation_clip_set_curve",
            "Creates or edits keyframes, curves, loop settings, and sampleRate on an AnimationClip asset persisted in standard Unity '.anim' YAML.",
            json!({
                "path": { "type": "string", "description": "Project-relative '.anim' asset path." },
                "createIfMissing": { "type": "boolean", "default": true, "description": "Create the '.anim' asset if it does not exist yet." },
                "clearExisting": { "type": "boolean", "default": false, "description": "Clear existing curves before applying new ones." },
                "relativePath": { "type": "string", "default": "", "description": "Hierarchy path relative to the animated root ('' for root)." },
                "componentType": { "type": "string", "description": "Animated component type (e.g. 'Transform', 'MeshRenderer', 'Light', 'GameObject', or MonoBehaviour)." },
                "propertyName": { "type": "string", "description": "Serialized property path (e.g. 'm_LocalPosition.y', 'localEulerAnglesRaw.y', 'm_LocalScale.x', 'material._Color.r')." },
                "keys": {
                    "description": "Array of keyframes [{time, value, inTangent?, outTangent?, inWeight?, outWeight?, tangentMode?}] or null to remove the curve.",
                    "oneOf": [
                        { "type": "null" },
                        {
                            "type": "array",
                            "items": {
                                "type": "object",
                                "properties": {
                                    "time": { "type": "number" },
                                    "value": { "type": "number" },
                                    "inTangent": { "type": "number" },
                                    "outTangent": { "type": "number" },
                                    "inWeight": { "type": "number" },
                                    "outWeight": { "type": "number" },
                                    "tangentMode": { "type": "string", "enum": ["clampedAuto", "auto", "linear", "constant", "free"] }
                                },
                                "required": ["time", "value"]
                            }
                        }
                    ]
                },
                "tangentMode": { "type": "string", "enum": ["clampedAuto", "auto", "linear", "constant", "free"], "description": "Default tangent mode for keyframes without explicit tangents." },
                "remove": { "type": "boolean", "default": false, "description": "Remove the specified curve." },
                "curves": {
                    "type": "array",
                    "description": "Optional batch list of curve edits [{relativePath?, componentType, propertyName, keys, tangentMode?, remove?}].",
                    "items": {
                        "type": "object",
                        "properties": {
                            "relativePath": { "type": "string", "default": "" },
                            "componentType": { "type": "string" },
                            "propertyName": { "type": "string" },
                            "keys": {
                                "oneOf": [
                                    { "type": "null" },
                                    {
                                        "type": "array",
                                        "items": {
                                            "type": "object",
                                            "properties": {
                                                "time": { "type": "number" },
                                                "value": { "type": "number" },
                                                "inTangent": { "type": "number" },
                                                "outTangent": { "type": "number" },
                                                "inWeight": { "type": "number" },
                                                "outWeight": { "type": "number" },
                                                "tangentMode": { "type": "string", "enum": ["clampedAuto", "auto", "linear", "constant", "free"] }
                                            },
                                            "required": ["time", "value"]
                                        }
                                    }
                                ]
                            },
                            "tangentMode": { "type": "string", "enum": ["clampedAuto", "auto", "linear", "constant", "free"] },
                            "remove": { "type": "boolean", "default": false }
                        },
                        "required": ["componentType", "propertyName"]
                    }
                },
                "sampleRate": { "type": "number", "exclusiveMinimum": 0, "description": "Clip sample rate / frameRate (e.g. 60)." },
                "frameRate": { "type": "number", "exclusiveMinimum": 0, "description": "Alias for sampleRate." },
                "loopTime": { "type": "boolean", "description": "Enable or disable AnimationClipSettings.loopTime." },
                "loopBlend": { "type": "boolean", "description": "Enable or disable AnimationClipSettings.loopBlend." },
                "wrapMode": { "type": "string", "enum": ["Default", "Once", "Loop", "PingPong", "ClampForever"] },
                "legacy": { "type": "boolean" },
                "save": { "type": "boolean", "default": true }
            }),
            &["path"],
        ),
        main_tool(
            "animator_controller_create",
            "Creates a standard Unity '.controller' AnimatorController asset with optional initial parameters, layers, states, motion clips, and transitions.",
            json!({
                "path": { "type": "string", "description": "Project-relative '.controller' asset path." },
                "overwrite": { "type": "boolean", "default": false },
                "parameters": {
                    "type": "array",
                    "description": "Initial parameters [{name, type: 'Float'|'Int'|'Bool'|'Trigger', defaultFloat?, defaultInt?, defaultBool?}].",
                    "items": {
                        "type": "object",
                        "properties": {
                            "name": { "type": "string" },
                            "type": { "type": "string", "enum": ["Float", "Int", "Bool", "Trigger"] },
                            "defaultFloat": { "type": "number" },
                            "defaultInt": { "type": "integer" },
                            "defaultBool": { "type": "boolean" }
                        },
                        "required": ["name", "type"]
                    }
                },
                "layers": {
                    "type": "array",
                    "description": "Optional layer definitions [{name, defaultWeight?, blendingMode?, ikPass?, states?, defaultState?, transitions?}].",
                    "items": {
                        "type": "object",
                        "properties": {
                            "name": { "type": "string" },
                            "defaultWeight": { "type": "number", "minimum": 0, "maximum": 1 },
                            "blendingMode": { "type": "string", "enum": ["Override", "Additive"] },
                            "ikPass": { "type": "boolean" },
                            "states": { "type": "array", "items": { "type": "object" } },
                            "defaultState": { "type": "string" },
                            "transitions": { "type": "array", "items": { "type": "object" } }
                        }
                    }
                },
                "states": {
                    "type": "array",
                    "description": "Shorthand Base Layer states [{name, motionPath?, speed?, cycleOffset?, writeDefaultValues?, mirror?, tag?, position?, setDefault?}].",
                    "items": {
                        "type": "object",
                        "properties": {
                            "name": { "type": "string" },
                            "motionPath": { "oneOf": [{ "type": "string" }, { "type": "null" }] },
                            "speed": { "type": "number" },
                            "cycleOffset": { "type": "number" },
                            "writeDefaultValues": { "type": "boolean" },
                            "mirror": { "type": "boolean" },
                            "tag": { "type": "string" },
                            "position": position_2d_or_3d_schema(),
                            "setDefault": { "type": "boolean" }
                        },
                        "required": ["name"]
                    }
                },
                "defaultState": { "type": "string", "description": "Default state name for Base Layer." },
                "transitions": {
                    "type": "array",
                    "description": "Shorthand Base Layer transitions [{from, to, hasExitTime?, exitTime?, duration?, hasFixedDuration?, offset?, canTransitionToSelf?, conditions?}].",
                    "items": {
                        "type": "object",
                        "properties": {
                            "from": { "type": "string", "description": "Source state name, 'AnyState', or 'Entry'." },
                            "to": { "type": "string", "description": "Destination state name or 'Exit'." },
                            "hasExitTime": { "type": "boolean" },
                            "exitTime": { "type": "number" },
                            "duration": { "type": "number" },
                            "hasFixedDuration": { "type": "boolean" },
                            "offset": { "type": "number" },
                            "canTransitionToSelf": { "type": "boolean" },
                            "solo": { "type": "boolean" },
                            "mute": { "type": "boolean" },
                            "conditions": animator_condition_schema()
                        },
                        "required": ["from", "to"]
                    }
                }
            }),
            &["path"],
        ),
        main_tool(
            "animator_controller_inspect",
            "Inspects an AnimatorController asset's parameters, layers, states, assigned motions, and transitions.",
            json!({
                "path": { "type": "string", "description": "Project-relative '.controller' asset path." }
            }),
            &["path"],
        ),
        main_tool(
            "animator_controller_edit",
            "Edits an existing AnimatorController asset (layers, parameters, states, motion assignments, transitions) and saves standard Unity '.controller' YAML.",
            json!({
                "path": { "type": "string", "description": "Project-relative '.controller' asset path." },
                "save": { "type": "boolean", "default": true },
                "operations": {
                    "type": "array",
                    "description": "Ordered list of edit operations, each with an 'op' field and operation-specific fields (parameter/layer/state/transition).",
                    "items": animator_edit_operation_schema()
                },
                "op": {
                    "type": "string",
                    "enum": [
                        "add_parameter",
                        "remove_parameter",
                        "add_layer",
                        "remove_layer",
                        "add_state",
                        "edit_state",
                        "remove_state",
                        "set_default_state",
                        "add_transition",
                        "remove_transition"
                    ],
                    "description": "Single-operation shorthand (alternative to 'operations')."
                },
                "layer": {
                    "description": "Target layer index or name (defaults to layer 0).",
                    "oneOf": [{ "type": "integer", "minimum": 0 }, { "type": "string" }]
                },
                "name": { "type": "string" },
                "newName": { "type": "string" },
                "type": { "type": "string", "enum": ["Float", "Int", "Bool", "Trigger"] },
                "defaultFloat": { "type": "number" },
                "defaultInt": { "type": "integer" },
                "defaultBool": { "type": "boolean" },
                "defaultWeight": { "type": "number", "minimum": 0, "maximum": 1 },
                "blendingMode": { "type": "string", "enum": ["Override", "Additive"] },
                "ikPass": { "type": "boolean" },
                "motionPath": { "oneOf": [{ "type": "string" }, { "type": "null" }] },
                "speed": { "type": "number" },
                "cycleOffset": { "type": "number" },
                "writeDefaultValues": { "type": "boolean" },
                "mirror": { "type": "boolean" },
                "tag": { "type": "string" },
                "position": position_2d_or_3d_schema(),
                "setDefault": { "type": "boolean" },
                "from": { "type": "string" },
                "to": { "type": "string" },
                "index": { "type": "integer", "minimum": 0 },
                "hasExitTime": { "type": "boolean" },
                "exitTime": { "type": "number" },
                "duration": { "type": "number" },
                "hasFixedDuration": { "type": "boolean" },
                "offset": { "type": "number" },
                "canTransitionToSelf": { "type": "boolean" },
                "solo": { "type": "boolean" },
                "mute": { "type": "boolean" },
                "conditions": animator_condition_schema()
            }),
            &["path"],
        ),
        // ── Section 11: Batch Execution (1) ───────────────────────────────────────────────
        main_tool(
            "batch_execute",
            "Executes an ordered array of main-thread MCP tool calls in a single round-trip with optional grouped Undo and '$<index>.<path>' / '$prev.<path>' result interpolation. Rejects recursive batch_execute and session/async lifecycle transitions up front.",
            json!({
                "operations": {
                    "type": "array",
                    "minItems": 1,
                    "description": "Ordered list of tool invocations to execute sequentially.",
                    "items": {
                        "type": "object",
                        "properties": {
                            "tool": { "type": "string", "description": "Name of the MCP tool to invoke." },
                            "arguments": { "type": "object", "description": "Tool arguments object. String values matching '$<index>.<field.path>' or '$prev.<field.path>' resolve from earlier step results." }
                        },
                        "required": ["tool"],
                        "additionalProperties": false
                    }
                },
                "undoGroupName": { "type": "string", "description": "Optional Undo group name collapsing all mutations in the batch into a single Undo step." },
                "stopOnError": { "type": "boolean", "default": true, "description": "Stop executing remaining operations on the first error (default true)." }
            }),
            &["operations"],
        ),
        // ── Section 12: uGUI / Canvas & RectTransform Authoring (3) ───────────────────────
        main_tool(
            "ui_create",
            "Creates standard Unity uGUI elements (canvas, panel, image, button, text, slider, toggle, input_field, scroll_view, horizontal_layout, vertical_layout, grid_layout) with grouped Undo, auto-Canvas/EventSystem setup, and standard Unity scene YAML persistence.",
            ui_create_properties(),
            &["kind"],
        ),
        main_tool(
            "rect_transform_get",
            "Reads a GameObject's RectTransform layout properties (anchorMin, anchorMax, pivot, anchoredPosition, sizeDelta, offsetMin, offsetMax, rect, and local transform).",
            json!({
                "id": { "type": "string", "description": "GameObject or RectTransform handle." }
            }),
            &["id"],
        ),
        main_tool(
            "rect_transform_set",
            "Sets RectTransform anchor presets, anchors, pivot, anchoredPosition, sizeDelta, offsetMin, offsetMax, scale, or rotation with Undo.",
            json!({
                "id": { "type": "string", "description": "GameObject or RectTransform handle." },
                "preset": rect_transform_preset_schema(),
                "anchorMin": vec2_schema(),
                "anchorMax": vec2_schema(),
                "pivot": vec2_schema(),
                "anchoredPosition": vec2_schema(),
                "anchoredPosition3D": vec3_schema(),
                "sizeDelta": vec2_schema(),
                "offsetMin": vec2_schema(),
                "offsetMax": vec2_schema(),
                "localScale": vec3_schema(),
                "localEulerAngles": vec3_schema(),
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        // ── Section 13: Scene Lighting & RenderSettings (2) ───────────────────────────────
        main_tool(
            "render_settings_get",
            "Reads the active scene's RenderSettings (ambient lighting, fog, skybox material, sun light, and reflection settings).",
            json!({}),
            &[],
        ),
        main_tool(
            "render_settings_set",
            "Updates the active scene's RenderSettings (ambient mode/colors/intensity, fog, skybox material, sun light, reflections) and marks the active scene dirty so scene_save persists them in standard Unity RenderSettings YAML.",
            json!({
                "ambientMode": {
                    "description": "Ambient lighting mode: 'Skybox', 'Trilight', 'Flat', or 'Custom'.",
                    "oneOf": [
                        { "type": "string", "enum": ["Skybox", "Trilight", "Flat", "Custom"] },
                        { "type": "integer" }
                    ]
                },
                "ambientLight": color_schema(),
                "ambientSkyColor": color_schema(),
                "ambientEquatorColor": color_schema(),
                "ambientGroundColor": color_schema(),
                "ambientIntensity": { "type": "number", "minimum": 0 },
                "fog": { "type": "boolean" },
                "fogMode": {
                    "description": "Fog mode: 'Linear', 'Exponential', or 'ExponentialSquared'.",
                    "oneOf": [
                        { "type": "string", "enum": ["Linear", "Exponential", "ExponentialSquared"] },
                        { "type": "integer" }
                    ]
                },
                "fogColor": color_schema(),
                "fogDensity": { "type": "number", "minimum": 0 },
                "fogStartDistance": { "type": "number" },
                "fogEndDistance": { "type": "number" },
                "skybox": { "oneOf": [{ "type": "string" }, { "type": "null" }], "description": "Material asset path ('Assets/...mat') or null to clear skybox." },
                "sun": { "oneOf": [{ "type": "string" }, { "type": "null" }], "description": "Light component handle or GameObject handle containing a Light, or null to clear explicit sun." },
                "subtractiveShadowColor": color_schema(),
                "reflectionIntensity": { "type": "number", "minimum": 0 },
                "reflectionBounces": { "type": "integer", "minimum": 1, "maximum": 5 },
                "undoGroupName": { "type": "string" }
            }),
            &[],
        ),
        // ── Section 14: 2D Sprite Slicing & Tilemap Authoring (4) ─────────────────────────
        main_tool(
            "sprite_slice_set",
            "Configures a TextureImporter as Sprite (Single or Multiple with grid cell slicing or explicit named rects/pivots), runs SaveAndReimport, and returns the resulting sprite sub-asset names and rects.",
            json!({
                "path": { "type": "string", "description": "Project-relative texture asset path ('Assets/...png')." },
                "mode": { "type": "string", "enum": ["Single", "Multiple"], "description": "Sprite import mode (defaults to 'Multiple' if 'grid' or 'sprites' is passed, else 'Single')." },
                "pixelsPerUnit": { "type": "number", "exclusiveMinimum": 0, "description": "Pixels per Unity unit (spritePixelsPerUnit)." },
                "filterMode": { "type": "string", "enum": ["Point", "Bilinear", "Trilinear"], "description": "Texture filter mode (use 'Point' for crisp pixel art)." },
                "pivot": vec2_schema(),
                "border": vec4_schema(),
                "grid": {
                    "type": "object",
                    "description": "Automatic grid slicer (Multiple mode). Slices top-to-bottom, left-to-right.",
                    "properties": {
                        "cellWidth": { "type": "integer", "minimum": 1 },
                        "cellHeight": { "type": "integer", "minimum": 1 },
                        "offsetX": { "type": "integer", "minimum": 0, "default": 0 },
                        "offsetY": { "type": "integer", "minimum": 0, "default": 0 },
                        "paddingX": { "type": "integer", "minimum": 0, "default": 0 },
                        "paddingY": { "type": "integer", "minimum": 0, "default": 0 },
                        "namePrefix": { "type": "string", "description": "Slice name prefix (default: texture filename). Slices are named '<prefix>_0', '<prefix>_1', ... (without doubling a trailing underscore)." },
                        "pivot": vec2_schema(),
                        "skipEmpty": { "type": "boolean", "default": false }
                    },
                    "required": ["cellWidth", "cellHeight"],
                    "additionalProperties": false
                },
                "sprites": {
                    "type": "array",
                    "description": "Explicit named sprite slices (Multiple mode).",
                    "items": {
                        "type": "object",
                        "properties": {
                            "name": { "type": "string" },
                            "rect": rect_schema(),
                            "pivot": vec2_schema(),
                            "border": vec4_schema(),
                            "alignment": { "type": "integer", "minimum": 0, "maximum": 9 }
                        },
                        "required": ["name", "rect"],
                        "additionalProperties": false
                    }
                }
            }),
            &["path"],
        ),
        main_tool(
            "tilemap_create",
            "Creates a Grid (or attaches to an existing Grid) with a child Tilemap + TilemapRenderer (and optional TilemapCollider2D) with grouped Undo and standard Unity scene YAML persistence. Returns both 'id' and 'tilemapId' for the created Tilemap GameObject.",
            json!({
                "name": { "type": "string", "default": "Tilemap", "description": "Tilemap GameObject name." },
                "gridName": { "type": "string", "default": "Grid", "description": "Grid GameObject name when creating a new Grid." },
                "gridId": { "type": "string", "description": "Existing Grid GameObject/Component handle to attach this Tilemap under." },
                "parentId": { "type": "string", "description": "Optional parent handle for a newly created Grid." },
                "scene": { "type": "string", "description": "Target scene name, path, index, or handle." },
                "cellSize": position_2d_or_3d_schema(),
                "cellGap": position_2d_or_3d_schema(),
                "cellLayout": { "type": "string", "enum": ["Rectangle", "Hexagon", "Isometric", "IsometricZAsY"] },
                "cellSwizzle": { "type": "string", "enum": ["XYZ", "XZY", "YXZ", "YZX", "ZXY", "ZYX"] },
                "tileAnchor": position_2d_or_3d_schema(),
                "sortingOrder": { "type": "integer" },
                "sortingLayerName": { "type": "string" },
                "color": color_schema(),
                "addCollider": { "type": "boolean", "default": false, "description": "Attach a TilemapCollider2D to the Tilemap." },
                "undoGroupName": { "type": "string" }
            }),
            &[],
        ),
        main_tool(
            "tilemap_set_tiles",
            "Paints or clears tiles at [x, y, z] coordinates on a Tilemap using TileBase asset paths or Sprite paths (automatically creating/reusing persistent Tile .asset files), persisted in standard Unity scene YAML.",
            json!({
                "id": { "type": "string", "description": "Tilemap GameObject or Tilemap component handle." },
                "tiles": {
                    "type": "array",
                    "description": "Tile placements or clears.",
                    "items": {
                        "type": "object",
                        "properties": {
                            "position": cell_pos_schema(),
                            "tilePath": { "oneOf": [{ "type": "string" }, { "type": "null" }], "description": "TileBase/Tile .asset path, or null to clear the cell." },
                            "spritePath": { "type": "string", "description": "Sprite path ('Assets/...png' or 'Assets/...png:subSprite') to auto-create/reuse a persistent Tile asset." },
                            "tileAssetPath": { "type": "string", "description": "Optional explicit '.asset' destination path when creating a Tile from spritePath." },
                            "colliderType": { "type": "string", "enum": ["None", "Sprite", "Grid"], "description": "ColliderType when creating a Tile from spritePath (default 'Sprite')." },
                            "color": color_schema(),
                            "rotationZ": { "type": "number", "description": "Optional Z-axis tile rotation in degrees." },
                            "flipX": { "type": "boolean" },
                            "flipY": { "type": "boolean" },
                            "clear": { "type": "boolean", "description": "Explicitly clear the cell." }
                        },
                        "required": ["position"],
                        "additionalProperties": false
                    }
                },
                "clearAll": { "type": "boolean", "default": false, "description": "Clear all existing tiles before painting." },
                "compressBounds": { "type": "boolean", "default": true, "description": "Compress tilemap bounds after painting." },
                "undoGroupName": { "type": "string" }
            }),
            &["id", "tiles"],
        ),
        main_tool(
            "tilemap_get_tiles",
            "Reads painted tiles, bounds, and referenced Tile/Sprite asset paths from a Tilemap.",
            json!({
                "id": { "type": "string", "description": "Tilemap GameObject or Tilemap component handle." },
                "bounds": {
                    "type": "object",
                    "description": "Optional region filter ({min, max} inclusive or {x, y, width, height, z?}).",
                    "properties": {
                        "min": cell_pos_schema(),
                        "max": cell_pos_schema(),
                        "x": { "type": "integer" },
                        "y": { "type": "integer" },
                        "z": { "type": "integer" },
                        "width": { "type": "integer", "minimum": 1 },
                        "height": { "type": "integer", "minimum": 1 },
                        "depth": { "type": "integer", "minimum": 1 }
                    },
                    "additionalProperties": false
                },
                "offset": { "type": "integer", "minimum": 0, "default": 0 },
                "limit": { "type": "integer", "minimum": 1, "maximum": 10000, "default": 2000 }
            }),
            &["id"],
        ),
        // ── Section 15: ParticleSystem Authoring & Edit-Mode Preview ──────────────────────────
        main_tool(
            "particle_system_get",
            "Inspects a ParticleSystem's state, main, emission (rate & bursts), shape, colorOverLifetime, sizeOverLifetime, and ParticleSystemRenderer settings.",
            json!({
                "id": { "type": "string", "description": "GameObject, ParticleSystem, or ParticleSystemRenderer handle." }
            }),
            &["id"],
        ),
        main_tool_with_defs(
            "particle_system_set",
            "Configures ParticleSystem modules (main, emission, shape, colorOverLifetime, sizeOverLifetime, renderer) with Undo support and standard Unity scene YAML persistence.",
            json!({
                "id": { "type": "string", "description": "GameObject, ParticleSystem, or ParticleSystemRenderer handle." },
                "main": {
                    "type": "object",
                    "description": "Main module settings.",
                    "properties": {
                        "duration": { "type": "number", "exclusiveMinimum": 0 },
                        "loop": { "type": "boolean" },
                        "prewarm": { "type": "boolean" },
                        "startDelay": { "$ref": "#/$defs/MinMaxCurve" },
                        "startLifetime": { "$ref": "#/$defs/MinMaxCurve" },
                        "startSpeed": { "$ref": "#/$defs/MinMaxCurve" },
                        "startSize3D": { "type": "boolean" },
                        "startSize": { "$ref": "#/$defs/MinMaxCurve" },
                        "startSizeX": { "$ref": "#/$defs/MinMaxCurve" },
                        "startSizeY": { "$ref": "#/$defs/MinMaxCurve" },
                        "startSizeZ": { "$ref": "#/$defs/MinMaxCurve" },
                        "startColor": { "$ref": "#/$defs/MinMaxGradient" },
                        "gravityModifier": { "$ref": "#/$defs/MinMaxCurve" },
                        "maxParticles": { "type": "integer", "minimum": 0 },
                        "simulationSpace": { "type": "string", "enum": ["Local", "World", "Custom"] },
                        "simulationSpeed": { "type": "number", "minimum": 0 },
                        "scalingMode": { "type": "string", "enum": ["Hierarchy", "Local", "Shape"] },
                        "playOnAwake": { "type": "boolean" },
                        "stopAction": { "type": "string", "enum": ["None", "Disable", "Destroy", "Callback"] }
                    },
                    "additionalProperties": false
                },
                "emission": {
                    "type": "object",
                    "description": "Emission module settings.",
                    "properties": {
                        "enabled": { "type": "boolean" },
                        "rateOverTime": { "$ref": "#/$defs/MinMaxCurve" },
                        "rateOverDistance": { "$ref": "#/$defs/MinMaxCurve" },
                        "bursts": {
                            "type": "array",
                            "items": {
                                "type": "object",
                                "properties": {
                                    "time": { "type": "number", "minimum": 0, "default": 0 },
                                    "count": { "$ref": "#/$defs/MinMaxCurve" },
                                    "minCount": { "type": "integer", "minimum": 0 },
                                    "maxCount": { "type": "integer", "minimum": 0 },
                                    "cycleCount": { "type": "integer", "minimum": 0, "default": 1, "description": "0 = infinite cycles." },
                                    "repeatInterval": { "type": "number", "minimum": 0, "default": 0.01 },
                                    "probability": { "type": "number", "minimum": 0, "maximum": 1, "default": 1 }
                                },
                                "additionalProperties": false
                            }
                        }
                    },
                    "additionalProperties": false
                },
                "shape": {
                    "type": "object",
                    "description": "Shape module settings.",
                    "properties": {
                        "enabled": { "type": "boolean" },
                        "shapeType": { "type": "string", "description": "ParticleSystemShapeType enum name (e.g. Sphere, Hemisphere, Cone, ConeVolume, Box, BoxShell, BoxEdge, Circle, Donut, Rectangle, SingleSidedEdge, Mesh)." },
                        "radius": { "type": "number", "minimum": 0 },
                        "radiusThickness": { "type": "number", "minimum": 0, "maximum": 1 },
                        "angle": { "type": "number", "minimum": 0, "maximum": 90 },
                        "length": { "type": "number", "minimum": 0 },
                        "arc": { "type": "number" },
                        "donutRadius": { "type": "number" },
                        "boxThickness": { "$ref": "#/$defs/Vec3" },
                        "position": { "$ref": "#/$defs/Vec3" },
                        "rotation": { "$ref": "#/$defs/Vec3" },
                        "scale": { "$ref": "#/$defs/Vec3" },
                        "alignToDirection": { "type": "boolean" },
                        "randomDirectionAmount": { "type": "number" },
                        "sphericalDirectionAmount": { "type": "number" },
                        "randomPositionAmount": { "type": "number" }
                    },
                    "additionalProperties": false
                },
                "colorOverLifetime": {
                    "type": "object",
                    "description": "Color over Lifetime module settings.",
                    "properties": {
                        "enabled": { "type": "boolean" },
                        "gradient": { "$ref": "#/$defs/MinMaxGradient" },
                        "color": { "$ref": "#/$defs/MinMaxGradient" }
                    },
                    "additionalProperties": false
                },
                "sizeOverLifetime": {
                    "type": "object",
                    "description": "Size over Lifetime module settings.",
                    "properties": {
                        "enabled": { "type": "boolean" },
                        "separateAxes": { "type": "boolean" },
                        "curve": { "$ref": "#/$defs/MinMaxCurve" },
                        "size": { "$ref": "#/$defs/MinMaxCurve" },
                        "x": { "$ref": "#/$defs/MinMaxCurve" },
                        "y": { "$ref": "#/$defs/MinMaxCurve" },
                        "z": { "$ref": "#/$defs/MinMaxCurve" }
                    },
                    "additionalProperties": false
                },
                "renderer": {
                    "type": "object",
                    "description": "ParticleSystemRenderer settings.",
                    "properties": {
                        "enabled": { "type": "boolean" },
                        "renderMode": { "type": "string", "enum": ["Billboard", "Stretch", "HorizontalBillboard", "VerticalBillboard", "Mesh", "None"] },
                        "material": { "oneOf": [{ "type": "string" }, { "type": "null" }], "description": "Material asset path ('Assets/...mat'), built-in name ('Default-ParticleSystem.mat', 'Default-Particle.mat'), or null." },
                        "trailMaterial": { "oneOf": [{ "type": "string" }, { "type": "null" }] },
                        "sortingOrder": { "type": "integer" },
                        "sortingLayerName": { "type": "string" },
                        "sortMode": { "type": "string", "enum": ["None", "Distance", "OldestInFront", "YoungestInFront", "Depth"] },
                        "alignment": { "type": "string", "enum": ["View", "World", "Local", "Facing", "Velocity"] },
                        "minParticleSize": { "type": "number", "minimum": 0 },
                        "maxParticleSize": { "type": "number", "minimum": 0 },
                        "lengthScale": { "type": "number" },
                        "velocityScale": { "type": "number" },
                        "mesh": { "oneOf": [{ "type": "string" }, { "type": "null" }], "description": "Mesh asset path, primitive name ('Cube', 'Sphere', 'Quad', ...), or null." }
                    },
                    "additionalProperties": false
                },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
            particle_system_defs(),
        ),
        main_tool(
            "particle_system_preview",
            "Steps/simulates a ParticleSystem in Edit mode (Simulate(time, withChildren, restart)) so VFX appearance can be inspected via screenshot without entering Play mode, or clears preview particles when clear=true.",
            json!({
                "id": { "type": "string", "description": "GameObject, ParticleSystem, or ParticleSystemRenderer handle." },
                "time": { "type": "number", "minimum": 0, "default": 0.5, "description": "Simulation time in seconds." },
                "withChildren": { "type": "boolean", "default": true, "description": "Also simulate child ParticleSystems." },
                "restart": { "type": "boolean", "default": true, "description": "Restart from t=0 before stepping to 'time'." },
                "fixedTimeStep": { "type": "boolean", "default": true },
                "clear": { "type": "boolean", "default": false, "description": "If true, stop and clear preview particles instead of simulating." }
            }),
            &["id"],
        ),
        // ── Section 16: Physics & Physics2D Settings + Layer Collision Matrices ───────────────
        main_tool(
            "physics_settings_get",
            "Reads 3D Physics (DynamicsManager) and 2D Physics2D (Physics2DSettings) settings including gravity, solver iterations, defaultContactOffset, and Layer Collision Matrices.",
            json!({
                "mode": { "type": "string", "enum": ["both", "3d", "2d"], "default": "both" },
                "includeMatrix": { "type": "boolean", "default": true },
                "includeUnnamedLayers": { "type": "boolean", "default": false }
            }),
            &[],
        ),
        main_tool(
            "physics_settings_set",
            "Updates 3D Physics and/or 2D Physics2D settings (gravity, solver iterations, defaultContactOffset, queries, and 3D/2D Layer Collision Matrices by layer name or index), persisted in ProjectSettings/DynamicsManager.asset and ProjectSettings/Physics2DSettings.asset.",
            json!({
                "physics3d": {
                    "type": "object",
                    "description": "3D Physics (DynamicsManager) settings to update.",
                    "properties": {
                        "gravity": vec3_schema(),
                        "defaultSolverIterations": { "type": "integer", "minimum": 1, "maximum": 255 },
                        "solverIterations": { "type": "integer", "minimum": 1, "maximum": 255 },
                        "defaultSolverVelocityIterations": { "type": "integer", "minimum": 1, "maximum": 255 },
                        "solverVelocityIterations": { "type": "integer", "minimum": 1, "maximum": 255 },
                        "defaultContactOffset": { "type": "number", "exclusiveMinimum": 0 },
                        "bounceThreshold": { "type": "number", "minimum": 0 },
                        "sleepThreshold": { "type": "number", "minimum": 0 },
                        "defaultMaxAngularSpeed": { "type": "number", "minimum": 0 },
                        "defaultMaxDepenetrationVelocity": { "type": "number", "exclusiveMinimum": 0 },
                        "queriesHitTriggers": { "type": "boolean" },
                        "queriesHitBackfaces": { "type": "boolean" },
                        "autoSyncTransforms": { "type": "boolean" },
                        "reuseCollisionCallbacks": { "type": "boolean" },
                        "invokeCollisionCallbacks": { "type": "boolean" },
                        "simulationMode": { "type": "string", "enum": ["FixedUpdate", "Update", "Script"] },
                        "layerCollisions": { "type": "array", "items": layer_collision_entry_schema() }
                    },
                    "additionalProperties": false
                },
                "physics2d": {
                    "type": "object",
                    "description": "2D Physics (Physics2DSettings) settings to update.",
                    "properties": {
                        "gravity": vec2_schema(),
                        "velocityIterations": { "type": "integer", "minimum": 1 },
                        "positionIterations": { "type": "integer", "minimum": 1 },
                        "defaultContactOffset": { "type": "number", "exclusiveMinimum": 0 },
                        "bounceThreshold": { "type": "number", "minimum": 0 },
                        "queriesHitTriggers": { "type": "boolean" },
                        "queriesStartInColliders": { "type": "boolean" },
                        "autoSyncTransforms": { "type": "boolean" },
                        "reuseCollisionCallbacks": { "type": "boolean" },
                        "callbacksOnDisable": { "type": "boolean" },
                        "simulationMode": { "type": "string", "enum": ["FixedUpdate", "Update", "Script"] },
                        "layerCollisions": { "type": "array", "items": layer_collision_entry_schema() }
                    },
                    "additionalProperties": false
                }
            }),
            &[],
        ),
        // ── Section 17: Package & Assembly Definition Inspection / Authoring ──────────────────
        main_tool(
            "packages_list",
            "Reads Packages/manifest.json (and resolved versions, sources, depths, and dependencies from Packages/packages-lock.json and embedded packages if present).",
            json!({
                "includeBuiltInModules": { "type": "boolean", "default": true },
                "includeIndirect": { "type": "boolean", "default": true },
                "search": { "type": "string", "description": "Optional case-insensitive substring filter on package name." }
            }),
            &[],
        ),
        main_tool(
            "asmdef_list",
            "Lists Unity Assembly Definition (.asmdef) files in Assets/ (and optionally Packages/), including GUID, references, platforms, rootNamespace, autoReferenced, and owned C# script counts.",
            json!({
                "includePackages": { "type": "boolean", "default": false },
                "search": { "type": "string", "description": "Optional case-insensitive substring filter on assembly name or path." }
            }),
            &[],
        ),
        main_tool(
            "asmdef_create",
            "Creates a standard Unity Assembly Definition (.asmdef) file and its AssemblyDefinitionImporter .meta under Assets/.",
            json!({
                "path": { "type": "string", "description": "Destination asset path under Assets/ ending in '.asmdef' (e.g. 'Assets/Scripts/Gameplay/Gameplay.asmdef')." },
                "name": { "type": "string", "description": "Assembly name (defaults to filename without '.asmdef')." },
                "rootNamespace": { "type": "string", "default": "" },
                "references": { "type": "array", "items": { "type": "string" } },
                "includePlatforms": { "type": "array", "items": { "type": "string" }, "description": "Platform names (e.g. ['Editor']). Mutually exclusive with excludePlatforms." },
                "excludePlatforms": { "type": "array", "items": { "type": "string" } },
                "allowUnsafeCode": { "type": "boolean", "default": false },
                "overrideReferences": { "type": "boolean", "default": false },
                "precompiledReferences": { "type": "array", "items": { "type": "string" } },
                "autoReferenced": { "type": "boolean", "default": true },
                "defineConstraints": { "type": "array", "items": { "type": "string" } },
                "versionDefines": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "properties": {
                            "name": { "type": "string" },
                            "expression": { "type": "string" },
                            "define": { "type": "string" }
                        },
                        "required": ["name", "define"],
                        "additionalProperties": false
                    }
                },
                "noEngineReferences": { "type": "boolean", "default": false },
                "overwrite": { "type": "boolean", "default": false }
            }),
            &["path"],
        ),
        // ── Section 18: Dedicated Project Settings (Tags/Layers, Build, Quality, Player) ───────
        main_tool(
            "tags_layers_get",
            "Reads built-in and custom Tags, Layers (0..31), Sorting Layers, and Rendering Layers from ProjectSettings/TagManager.asset.",
            json!({
                "includeUnnamed": { "type": "boolean", "default": false, "description": "Include empty layer slots (0..31)." }
            }),
            &[],
        ),
        main_tool(
            "tags_layers_set",
            "Adds, renames, or removes custom Tags, Sorting Layers, and User Layers (indices 8..31; never modifies built-in layers 0..7 or Default sorting layer), persisted in ProjectSettings/TagManager.asset.",
            json!({
                "tags": {
                    "type": "object",
                    "properties": {
                        "add": { "type": "array", "items": { "type": "string" } },
                        "rename": {
                            "type": "array",
                            "items": {
                                "type": "object",
                                "properties": {
                                    "from": { "type": "string" },
                                    "to": { "type": "string" }
                                },
                                "required": ["from", "to"],
                                "additionalProperties": false
                            }
                        },
                        "remove": { "type": "array", "items": { "type": "string" } }
                    },
                    "additionalProperties": false
                },
                "layers": {
                    "type": "object",
                    "properties": {
                        "add": { "type": "array", "items": { "type": "string" }, "description": "Assign each layer name to the first free user layer slot (8..31)." },
                        "set": {
                            "type": "array",
                            "items": {
                                "type": "object",
                                "properties": {
                                    "index": { "type": "integer", "minimum": 8, "maximum": 31 },
                                    "name": { "oneOf": [{ "type": "string" }, { "type": "null" }] }
                                },
                                "required": ["index", "name"],
                                "additionalProperties": false
                            }
                        },
                        "rename": {
                            "type": "array",
                            "items": {
                                "type": "object",
                                "properties": {
                                    "from": { "oneOf": [{ "type": "integer", "minimum": 8, "maximum": 31 }, { "type": "string" }] },
                                    "to": { "type": "string" }
                                },
                                "required": ["from", "to"],
                                "additionalProperties": false
                            }
                        },
                        "remove": {
                            "type": "array",
                            "items": { "oneOf": [{ "type": "integer", "minimum": 8, "maximum": 31 }, { "type": "string" }] }
                        }
                    },
                    "additionalProperties": false
                },
                "sortingLayers": {
                    "type": "object",
                    "properties": {
                        "add": {
                            "type": "array",
                            "items": {
                                "oneOf": [
                                    { "type": "string" },
                                    {
                                        "type": "object",
                                        "properties": {
                                            "name": { "type": "string" },
                                            "locked": { "type": "boolean" }
                                        },
                                        "required": ["name"],
                                        "additionalProperties": false
                                    }
                                ]
                            }
                        },
                        "rename": {
                            "type": "array",
                            "items": {
                                "type": "object",
                                "properties": {
                                    "from": { "type": "string" },
                                    "to": { "type": "string" }
                                },
                                "required": ["from", "to"],
                                "additionalProperties": false
                            }
                        },
                        "setLocked": {
                            "type": "array",
                            "items": {
                                "type": "object",
                                "properties": {
                                    "name": { "type": "string" },
                                    "locked": { "type": "boolean" }
                                },
                                "required": ["name", "locked"],
                                "additionalProperties": false
                            }
                        },
                        "remove": { "type": "array", "items": { "type": "string" } },
                        "reorder": { "type": "array", "items": { "type": "string" } }
                    },
                    "additionalProperties": false
                }
            }),
            &[],
        ),
        main_tool(
            "build_settings_get",
            "Reads ProjectSettings/EditorBuildSettings.asset scene list (path, guid, enabled, buildIndex, exists) alongside currently open scenes.",
            json!({}),
            &[],
        ),
        main_tool(
            "build_settings_set",
            "Updates ProjectSettings/EditorBuildSettings.asset scene list (full replacement via 'scenes' or incremental add/remove/setEnabled/reorder) and refreshes open scene build indices.",
            json!({
                "scenes": {
                    "type": "array",
                    "description": "Full replacement scene list. Mutually exclusive with add/remove/setEnabled/reorder.",
                    "items": {
                        "oneOf": [
                            { "type": "string" },
                            {
                                "type": "object",
                                "properties": {
                                    "path": { "type": "string" },
                                    "enabled": { "type": "boolean", "default": true },
                                    "guid": { "type": "string" }
                                },
                                "required": ["path"],
                                "additionalProperties": false
                            }
                        ]
                    }
                },
                "add": {
                    "type": "array",
                    "items": {
                        "oneOf": [
                            { "type": "string" },
                            {
                                "type": "object",
                                "properties": {
                                    "path": { "type": "string" },
                                    "enabled": { "type": "boolean", "default": true },
                                    "guid": { "type": "string" },
                                    "index": { "type": "integer", "minimum": 0 }
                                },
                                "required": ["path"],
                                "additionalProperties": false
                            }
                        ]
                    }
                },
                "remove": { "type": "array", "items": { "type": "string" } },
                "setEnabled": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "properties": {
                            "path": { "type": "string" },
                            "enabled": { "type": "boolean" }
                        },
                        "required": ["path", "enabled"],
                        "additionalProperties": false
                    }
                },
                "reorder": { "type": "array", "items": { "type": "string" } },
                "requireExisting": { "type": "boolean", "default": true, "description": "Verify each scene file exists before adding." }
            }),
            &[],
        ),
        main_tool(
            "quality_settings_get",
            "Reads ProjectSettings/QualitySettings.asset active quality level and settings (vSyncCount, shadows, shadowResolution, shadowDistance, shadowCascades, antiAliasing, pixelLightCount, anisotropicFiltering).",
            json!({
                "level": { "oneOf": [{ "type": "integer", "minimum": 0 }, { "type": "string" }], "description": "Optional quality level index or name to inspect (defaults to active level)." }
            }),
            &[],
        ),
        main_tool(
            "quality_settings_set",
            "Updates active quality level and/or patches quality settings persisted in ProjectSettings/QualitySettings.asset.",
            json!({
                "currentLevel": { "oneOf": [{ "type": "integer", "minimum": 0 }, { "type": "string" }], "description": "Switch active quality level by index or name." },
                "level": { "oneOf": [{ "type": "integer", "minimum": 0 }, { "type": "string" }], "description": "Target quality level to patch (defaults to currentLevel / active level)." },
                "vSyncCount": { "type": "integer", "minimum": 0, "maximum": 4 },
                "shadows": { "oneOf": [{ "type": "string", "enum": ["Disable", "HardOnly", "All"] }, { "type": "integer", "minimum": 0, "maximum": 2 }] },
                "shadowResolution": { "oneOf": [{ "type": "string", "enum": ["Low", "Medium", "High", "VeryHigh"] }, { "type": "integer", "minimum": 0, "maximum": 3 }] },
                "shadowProjection": { "oneOf": [{ "type": "string", "enum": ["CloseFit", "StableFit"] }, { "type": "integer", "minimum": 0, "maximum": 1 }] },
                "shadowDistance": { "type": "number", "minimum": 0 },
                "shadowCascades": { "type": "integer", "enum": [1, 2, 4] },
                "antiAliasing": { "type": "integer", "enum": [0, 2, 4, 8] },
                "pixelLightCount": { "type": "integer", "minimum": 0 },
                "anisotropicFiltering": { "oneOf": [{ "type": "string", "enum": ["Disable", "Enable", "ForceEnable"] }, { "type": "integer", "minimum": 0, "maximum": 2 }] },
                "lodBias": { "type": "number", "exclusiveMinimum": 0 },
                "maximumLODLevel": { "type": "integer", "minimum": 0 },
                "softParticles": { "type": "boolean" },
                "softVegetation": { "type": "boolean" },
                "realtimeReflectionProbes": { "type": "boolean" },
                "globalTextureMipmapLimit": { "type": "integer", "minimum": 0 }
            }),
            &[],
        ),
        main_tool(
            "player_settings_get",
            "Reads Player Settings (productName, companyName, bundleVersion, defaultScreenWidth/Height, fullScreenMode, runInBackground, colorSpace, scriptingDefineSymbols).",
            json!({}),
            &[],
        ),
        main_tool(
            "player_settings_set",
            "Updates Player Settings persisted in ProjectSettings/ProjectSettings.asset.",
            json!({
                "productName": { "type": "string" },
                "companyName": { "type": "string" },
                "bundleVersion": { "type": "string" },
                "defaultScreenWidth": { "type": "integer", "minimum": 1 },
                "defaultScreenHeight": { "type": "integer", "minimum": 1 },
                "runInBackground": { "type": "boolean" },
                "fullScreenMode": { "type": "string", "enum": ["ExclusiveFullScreen", "FullScreenWindow", "MaximizedWindow", "Windowed"] },
                "colorSpace": { "type": "string", "enum": ["Gamma", "Linear"] },
                "buildTarget": { "type": "string", "enum": ["Standalone", "Android", "iOS", "WebGL", "Server"], "default": "Standalone" },
                "scriptingDefineSymbols": { "oneOf": [{ "type": "string" }, { "type": "array", "items": { "type": "string" } }] }
            }),
            &[],
        ),
        // ── Section 19: Audio Authoring & Inspection ──────────────────────────────────────────
        main_tool(
            "audio_source_get",
            "Inspects an AudioSource component (clip with length/frequency/channels metadata, volume, pitch, loop, playOnAwake, mute, spatialBlend, minDistance, maxDistance, rolloffMode, dopplerLevel, priority).",
            json!({
                "id": { "type": "string", "description": "GameObject or AudioSource component handle." }
            }),
            &["id"],
        ),
        main_tool(
            "audio_source_set",
            "Atomically configures an AudioSource component with Undo/Redo and standard Unity scene YAML persistence.",
            json!({
                "id": { "type": "string", "description": "GameObject or AudioSource component handle." },
                "clip": { "oneOf": [{ "type": "string" }, { "type": "null" }], "description": "AudioClip asset path, 32-char GUID, or null to clear." },
                "volume": { "type": "number", "minimum": 0, "maximum": 1 },
                "pitch": { "type": "number", "minimum": -3, "maximum": 3 },
                "loop": { "type": "boolean" },
                "playOnAwake": { "type": "boolean" },
                "mute": { "type": "boolean" },
                "spatialBlend": { "type": "number", "minimum": 0, "maximum": 1 },
                "minDistance": { "type": "number", "minimum": 0 },
                "maxDistance": { "type": "number", "exclusiveMinimum": 0 },
                "rolloffMode": { "oneOf": [{ "type": "string", "enum": ["Logarithmic", "Linear", "Custom"] }, { "type": "integer", "minimum": 0, "maximum": 2 }] },
                "dopplerLevel": { "type": "number", "minimum": 0, "maximum": 5 },
                "priority": { "type": "integer", "minimum": 0, "maximum": 256 },
                "panStereo": { "type": "number", "minimum": -1, "maximum": 1 },
                "bypassEffects": { "type": "boolean" },
                "bypassListenerEffects": { "type": "boolean" },
                "bypassReverbZones": { "type": "boolean" },
                "enabled": { "type": "boolean" },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        main_tool(
            "audio_import_get",
            "Reads AudioImporter settings (forceToMono, loadInBackground, ambisonic, defaultSampleSettings) from an audio asset's .meta.",
            json!({
                "path": { "type": "string", "description": "Project-relative audio asset path under Assets/." }
            }),
            &["path"],
        ),
        main_tool(
            "audio_import_set",
            "Updates AudioImporter .meta settings (forceToMono, loadInBackground, ambisonic, loadType, compressionFormat, quality, sampleRateSetting, sampleRateOverride, preloadAudioData) in Unity 6000.0.71f1 .meta YAML format.",
            json!({
                "path": { "type": "string", "description": "Project-relative audio asset path under Assets/." },
                "forceToMono": { "type": "boolean" },
                "loadInBackground": { "type": "boolean" },
                "ambisonic": { "type": "boolean" },
                "loadType": { "type": "string", "enum": ["DecompressOnLoad", "CompressedInMemory", "Streaming"] },
                "compressionFormat": { "type": "string", "enum": ["PCM", "Vorbis", "ADPCM", "MP3", "VAG", "HEVAG", "XMA", "AAC", "GCADPCM", "ATRAC9"] },
                "quality": { "type": "number", "minimum": 0, "maximum": 1 },
                "sampleRateSetting": { "type": "string", "enum": ["PreserveSampleRate", "OptimizeSampleRate", "OverrideSampleRate"] },
                "sampleRateOverride": { "type": "integer", "minimum": 1 },
                "preloadAudioData": { "type": "boolean" },
                "conversionMode": { "type": "integer", "minimum": 0 },
                "defaultSampleSettings": {
                    "type": "object",
                    "properties": {
                        "loadType": { "type": "string", "enum": ["DecompressOnLoad", "CompressedInMemory", "Streaming"] },
                        "compressionFormat": { "type": "string", "enum": ["PCM", "Vorbis", "ADPCM", "MP3", "VAG", "HEVAG", "XMA", "AAC", "GCADPCM", "ATRAC9"] },
                        "quality": { "type": "number", "minimum": 0, "maximum": 1 },
                        "sampleRateSetting": { "type": "string", "enum": ["PreserveSampleRate", "OptimizeSampleRate", "OverrideSampleRate"] },
                        "sampleRateOverride": { "type": "integer", "minimum": 1 },
                        "preloadAudioData": { "type": "boolean" },
                        "conversionMode": { "type": "integer", "minimum": 0 }
                    },
                    "additionalProperties": false
                },
                "reimport": { "type": "boolean", "default": true }
            }),
            &["path"],
        ),
        // ── Section 20: Scene Validation & Asset Dependencies ─────────────────────────────────
        main_tool(
            "scene_validate",
            "Scans open scene(s) or a specific .unity/.prefab asset for missing scripts, missing asset references, duplicate active EventSystem/AudioListener, active scene missing from EditorBuildSettings, and invalid collider scales or missing MeshCollider.sharedMesh.",
            json!({
                "scene": { "type": "string", "description": "Optional open scene selector (path, name, index, or 'handle:<id>'). Mutually exclusive with assetPath." },
                "assetPath": { "type": "string", "description": "Optional .unity or .prefab asset path under Assets/ to validate directly." },
                "checkBuildSettings": { "type": "boolean", "description": "Check whether the active/target scene is enabled in EditorBuildSettings (defaults to true for open scenes, false for assetPath)." },
                "maxIssues": { "type": "integer", "minimum": 1, "maximum": 5000, "default": 500 }
            }),
            &[],
        ),
        main_tool(
            "asset_dependencies",
            "Returns direct and optional recursive dependencies (GUID, path, type, exists) for an asset under Assets/, plus optional bounded reverse referencers.",
            json!({
                "path": { "type": "string", "description": "Project-relative asset path under Assets/ or Packages/." },
                "recursive": { "type": "boolean", "default": true },
                "includeReferencers": { "type": "boolean", "default": false, "description": "Scan Assets/ for assets/scenes referencing this asset's GUID." },
                "maxResults": { "type": "integer", "minimum": 1, "maximum": 5000, "default": 500 },
                "maxScanAssets": { "type": "integer", "minimum": 1, "maximum": 50000, "default": 5000 }
            }),
            &["path"],
        ),
        // ── Section 21: NavMesh & Navigation ──────────────────────────────────────────────────
        main_tool(
            "navmesh_bake",
            "Bakes scene NavMesh using Unbound's Recast/NavMesh builder with optional agent radius/height/slope/stepHeight overrides, optionally persists NavMesh.asset, and returns tile/polygon/vertex/bounds stats.",
            json!({
                "scene": { "type": "string", "description": "Optional open scene selector (path, name, index, or 'handle:<id>'). Defaults to active scene." },
                "rootId": { "type": "string", "description": "Optional GameObject handle to restrict source collection to a subtree." },
                "collectGeometry": { "type": "string", "enum": ["RenderMeshes", "PhysicsColliders"], "default": "RenderMeshes" },
                "staticOnly": { "type": "boolean", "default": false, "description": "If true, only include GameObjects marked NavigationStatic." },
                "layerMask": { "type": "integer", "default": -1 },
                "defaultArea": { "oneOf": [{ "type": "integer", "minimum": 0, "maximum": 31 }, { "type": "string" }], "default": 0 },
                "agentTypeID": { "type": "integer", "description": "Agent type ID from ProjectSettings/NavMeshAreas.asset (default 0)." },
                "agentTypeName": { "type": "string", "description": "Agent type name from ProjectSettings/NavMeshAreas.asset." },
                "agentRadius": { "type": "number", "exclusiveMinimum": 0 },
                "agentHeight": { "type": "number", "exclusiveMinimum": 0 },
                "agentSlope": { "type": "number", "minimum": 0, "maximum": 60 },
                "agentClimb": { "type": "number", "minimum": 0 },
                "stepHeight": { "type": "number", "minimum": 0, "description": "Alias for agentClimb." },
                "minRegionArea": { "type": "number", "minimum": 0 },
                "voxelSize": { "type": "number", "exclusiveMinimum": 0 },
                "tileSize": { "type": "integer", "minimum": 16 },
                "buildHeightMesh": { "type": "boolean" },
                "bounds": {
                    "type": "object",
                    "properties": {
                        "center": strict_vec3_schema(),
                        "size": strict_vec3_schema()
                    },
                    "required": ["size"],
                    "additionalProperties": false
                },
                "markups": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "properties": {
                            "rootId": { "type": "string" },
                            "area": { "oneOf": [{ "type": "integer", "minimum": 0, "maximum": 31 }, { "type": "string" }] },
                            "ignoreFromBuild": { "type": "boolean" },
                            "applyToChildren": { "type": "boolean", "default": true }
                        },
                        "required": ["rootId"],
                        "additionalProperties": false
                    }
                },
                "clearExisting": { "type": "boolean", "default": true },
                "saveAsset": { "type": "boolean", "description": "Persist NavMeshData to <SceneDir>/<SceneName>/NavMesh.asset or 'assetPath' in Edit mode." },
                "assetPath": { "type": "string", "description": "Optional explicit Assets/.../*.asset output path." }
            }),
            &[],
        ),
        main_tool(
            "navmesh_clear",
            "Clears baked NavMesh data from the live NavMesh world (and optionally deletes the persisted NavMesh.asset file).",
            json!({
                "scene": { "type": "string", "description": "Optional open scene selector." },
                "all": { "type": "boolean", "description": "Clear all live NavMeshData instances across scenes (defaults to true when 'scene' is omitted, false when 'scene' is specified)." },
                "deleteAsset": { "type": "boolean", "default": false, "description": "Also delete the scene's NavMesh.asset (or explicit assetPath)." },
                "assetPath": { "type": "string", "description": "Optional explicit Assets/.../*.asset path to delete when deleteAsset is true." }
            }),
            &[],
        ),
        main_tool(
            "navmesh_settings_get",
            "Reads ProjectSettings/NavMeshAreas.asset (NavMesh area names/costs and agent type bake settings).",
            json!({
                "includeUnnamedAreas": { "type": "boolean", "default": false }
            }),
            &[],
        ),
        main_tool(
            "navmesh_settings_set",
            "Updates ProjectSettings/NavMeshAreas.asset (area names/costs, agent type bake settings, and agent additions/removals) in Unity YAML format.",
            json!({
                "areas": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "properties": {
                            "index": { "type": "integer", "minimum": 0, "maximum": 31 },
                            "name": { "type": "string" },
                            "cost": { "type": "number", "exclusiveMinimum": 0 }
                        },
                        "required": ["index"],
                        "additionalProperties": false
                    }
                },
                "agents": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "properties": {
                            "agentTypeID": { "type": "integer" },
                            "name": { "type": "string" },
                            "create": { "type": "boolean", "default": false },
                            "agentRadius": { "type": "number", "exclusiveMinimum": 0 },
                            "agentHeight": { "type": "number", "exclusiveMinimum": 0 },
                            "agentSlope": { "type": "number", "minimum": 0, "maximum": 60 },
                            "agentClimb": { "type": "number", "minimum": 0 },
                            "stepHeight": { "type": "number", "minimum": 0 },
                            "ledgeDropHeight": { "type": "number", "minimum": 0 },
                            "maxJumpAcrossDistance": { "type": "number", "minimum": 0 },
                            "minRegionArea": { "type": "number", "minimum": 0 },
                            "overrideVoxelSize": { "type": "boolean" },
                            "voxelSize": { "type": "number", "exclusiveMinimum": 0 },
                            "overrideTileSize": { "type": "boolean" },
                            "tileSize": { "type": "integer", "minimum": 16 },
                            "buildHeightMesh": { "type": "boolean" },
                            "maxJobWorkers": { "type": "integer", "minimum": 0 },
                            "preserveTilesOutsideBounds": { "type": "boolean" }
                        },
                        "additionalProperties": false
                    }
                },
                "removeAgentTypeIDs": { "type": "array", "items": { "type": "integer" } },
                "includeUnnamedAreas": { "type": "boolean", "default": false }
            }),
            &[],
        ),
        main_tool(
            "navmesh_query",
            "Queries the live NavMesh in Edit or Play Mode: 'sample_position' (NavMesh.SamplePosition), 'calculate_path' (NavMesh.CalculatePath returning status + corners), 'raycast', or 'find_closest_edge'.",
            json!({
                "operation": { "type": "string", "enum": ["sample_position", "calculate_path", "raycast", "find_closest_edge"] },
                "position": strict_vec3_schema(),
                "sourcePosition": strict_vec3_schema(),
                "targetPosition": strict_vec3_schema(),
                "maxDistance": { "type": "number", "exclusiveMinimum": 0, "default": 2.0 },
                "areaMask": { "type": "integer", "default": -1 },
                "agentTypeID": { "type": "integer" }
            }),
            &["operation"],
        ),
        // ── Section 22: ScriptableObject Asset CRUD ───────────────────────────────────────────
        main_tool(
            "scriptable_object_create",
            "Instantiates any concrete ScriptableObject subclass (built-in or user-compiled script), optionally initializes serialized fields, saves Assets/.../*.asset in Unity YAML with .meta, and returns path + GUID.",
            json!({
                "typeName": { "type": "string", "description": "Full or short ScriptableObject C# type name." },
                "path": { "type": "string", "description": "Destination asset path under Assets/ ending in '.asset'." },
                "fields": { "type": "object", "description": "Optional map of serialized field names/paths to initial values." },
                "overwrite": { "type": "boolean", "default": false }
            }),
            &["typeName", "path"],
        ),
        main_tool(
            "scriptable_object_get",
            "Inspects serialized fields (primitives, enums, vectors, colors, arrays/lists, nested [Serializable] structs/classes, object references) of a ScriptableObject .asset.",
            json!({
                "path": { "type": "string", "description": "Project-relative asset path under Assets/." },
                "guid": { "type": "string", "description": "32-char asset GUID (alternative to path)." },
                "field": { "type": "string", "description": "Optional specific serialized field/propertyPath to inspect." },
                "includeHidden": { "type": "boolean", "default": false }
            }),
            &[],
        ),
        main_tool(
            "scriptable_object_set",
            "Atomically patches serialized fields on a ScriptableObject .asset with Undo, EditorUtility.SetDirty, and AssetDatabase.SaveAssets.",
            json!({
                "path": { "type": "string", "description": "Project-relative asset path under Assets/." },
                "guid": { "type": "string", "description": "32-char asset GUID (alternative to path)." },
                "fields": { "type": "object", "description": "Map of serialized field names/propertyPaths to new values." },
                "save": { "type": "boolean", "default": true },
                "undoGroupName": { "type": "string" }
            }),
            &["fields"],
        ),
        // ── Section 23: Material & Shader Authoring ───────────────────────────────────────────
        main_tool(
            "material_create",
            "Creates a new .mat asset under Assets/ using a named or project shader with optional initial properties, keywords, renderQueue, and instancing flags in Unity YAML + .meta.",
            json!({
                "path": { "type": "string", "description": "Destination path under Assets/ ending in '.mat'." },
                "shader": { "type": "string", "default": "Standard", "description": "Shader name (e.g. 'Standard', 'Universal Render Pipeline/Lit', 'Sprites/Default', 'Unlit/Color') or Assets/.../*.shader path." },
                "properties": { "type": "object", "description": "Optional map of shader property names to values (colors, floats, ints, vectors, or texture paths/GUIDs/{texture, scale?, offset?})." },
                "keywords": { "type": "array", "items": { "type": "string" } },
                "renderQueue": { "type": "integer", "minimum": -1, "maximum": 5000 },
                "enableInstancing": { "type": "boolean" },
                "doubleSidedGI": { "type": "boolean" },
                "overwrite": { "type": "boolean", "default": false }
            }),
            &["path"],
        ),
        main_tool(
            "material_get",
            "Inspects a Material's shader, renderQueue, enableInstancing, doubleSidedGI, enabledKeywords, and all active shader properties (colors, floats/ranges, ints, vectors, textures + scale/offset).",
            json!({
                "path": { "type": "string", "description": "Material asset path under Assets/ or Packages/." },
                "guid": { "type": "string", "description": "32-char Material asset GUID." },
                "id": { "type": "string", "description": "Material, Renderer, or GameObject handle." },
                "includeHidden": { "type": "boolean", "default": false }
            }),
            &[],
        ),
        main_tool(
            "material_set",
            "Atomically updates a Material's shader, shader properties (textures by path/GUID + scale/offset, colors, floats, ints, vectors), keywords, renderQueue, enableInstancing, and doubleSidedGI with Undo + YAML save.",
            json!({
                "path": { "type": "string", "description": "Material asset path under Assets/." },
                "guid": { "type": "string", "description": "32-char Material asset GUID." },
                "id": { "type": "string", "description": "Material, Renderer, or GameObject handle." },
                "shader": { "type": "string", "description": "New shader name or Assets/.../*.shader path." },
                "properties": { "type": "object", "description": "Map of shader property names to values." },
                "keywords": { "type": "array", "items": { "type": "string" }, "description": "Full replacement keyword list (mutually exclusive with enableKeywords/disableKeywords)." },
                "enableKeywords": { "type": "array", "items": { "type": "string" } },
                "disableKeywords": { "type": "array", "items": { "type": "string" } },
                "renderQueue": { "type": "integer", "minimum": -1, "maximum": 5000 },
                "enableInstancing": { "type": "boolean" },
                "doubleSidedGI": { "type": "boolean" },
                "save": { "type": "boolean", "default": true },
                "undoGroupName": { "type": "string" }
            }),
            &[],
        ),
        main_tool(
            "shader_list",
            "Lists available built-in and project shaders with optional substring filter.",
            json!({
                "filter": { "type": "string", "description": "Case-insensitive substring filter on shader name or asset path." },
                "includeHidden": { "type": "boolean", "default": false },
                "includeBuiltIn": { "type": "boolean", "default": true },
                "includeProject": { "type": "boolean", "default": true },
                "limit": { "type": "integer", "minimum": 1, "maximum": 5000, "default": 500 }
            }),
            &[],
        ),
        // ── Section 24: Camera & Light Inspection/Config + Undo/Redo Control ──────────────────
        main_tool(
            "light_configure",
            "One-call read/write configuration for a Light component (type, color, intensity, range, spotAngle, shadows, shadowStrength, shadowBias, cullingMask, lightmapBakeType) with Undo.",
            json!({
                "id": { "type": "string", "description": "GameObject or Light component handle." },
                "type": { "oneOf": [{ "type": "string", "enum": ["Spot", "Directional", "Point", "Area", "Rectangle", "Disc", "Pyramid", "Box", "Tube"] }, { "type": "integer", "minimum": 0 }] },
                "color": strict_color_schema(),
                "intensity": { "type": "number", "minimum": 0 },
                "range": { "type": "number", "minimum": 0 },
                "spotAngle": { "type": "number", "minimum": 1, "maximum": 179 },
                "shadows": { "oneOf": [{ "type": "string", "enum": ["None", "Hard", "Soft"] }, { "type": "integer", "minimum": 0, "maximum": 2 }] },
                "shadowStrength": { "type": "number", "minimum": 0, "maximum": 1 },
                "shadowBias": { "type": "number", "minimum": 0, "maximum": 2 },
                "cullingMask": strict_culling_mask_schema(),
                "lightmapBakeType": { "oneOf": [{ "type": "string", "enum": ["Realtime", "Baked", "Mixed"] }, { "type": "integer", "enum": [1, 2, 4] }] },
                "enabled": { "type": "boolean" },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        main_tool(
            "camera_configure",
            "One-call read/write configuration for a Camera component (clearFlags, backgroundColor, fieldOfView, orthographic, orthographicSize, nearClipPlane, farClipPlane, depth, cullingMask, rect, allowHDR, allowMSAA) with Undo.",
            json!({
                "id": { "type": "string", "description": "GameObject or Camera component handle." },
                "clearFlags": { "oneOf": [{ "type": "string", "enum": ["Skybox", "Color", "SolidColor", "Depth", "Nothing"] }, { "type": "integer", "minimum": 1, "maximum": 4 }] },
                "backgroundColor": strict_color_schema(),
                "fieldOfView": { "type": "number", "exclusiveMinimum": 0, "exclusiveMaximum": 180 },
                "orthographic": { "type": "boolean" },
                "orthographicSize": { "type": "number", "exclusiveMinimum": 0 },
                "nearClipPlane": { "type": "number", "exclusiveMinimum": 0 },
                "farClipPlane": { "type": "number", "exclusiveMinimum": 0 },
                "depth": { "type": "number" },
                "cullingMask": strict_culling_mask_schema(),
                "rect": strict_rect_schema(),
                "allowHDR": { "type": "boolean" },
                "allowMSAA": { "type": "boolean" },
                "enabled": { "type": "boolean" },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        main_tool(
            "undo_redo",
            "Performs 'undo' or 'redo' for 1 or N steps and returns the updated Undo/Redo stack summary.",
            json!({
                "action": { "type": "string", "enum": ["undo", "redo"] },
                "steps": { "type": "integer", "minimum": 1, "maximum": 100, "default": 1 }
            }),
            &["action"],
        ),
        main_tool(
            "undo_history_get",
            "Inspects current Undo and Redo group names, stack depths, and active explicit Undo group state.",
            json!({
                "limit": { "type": "integer", "minimum": 1, "maximum": 500, "default": 50 }
            }),
            &[],
        ),
        // ── Section 25: Terrain Authoring ─────────────────────────────────────────────────────
        main_tool(
            "terrain_create",
            "Creates a TerrainData .asset + .meta and a Terrain (+ optional TerrainCollider) GameObject with configurable dimensions and resolutions.",
            json!({
                "name": { "type": "string", "default": "Terrain" },
                "assetPath": { "type": "string", "description": "Destination .asset path under Assets/ (defaults to Assets/<name>Data.asset)." },
                "parentId": { "type": "string", "description": "Optional parent GameObject handle." },
                "position": strict_vec3_schema(),
                "width": { "type": "number", "exclusiveMinimum": 0, "default": 100 },
                "length": { "type": "number", "exclusiveMinimum": 0, "default": 100 },
                "height": { "type": "number", "exclusiveMinimum": 0, "default": 50 },
                "heightmapResolution": { "type": "integer", "minimum": 33, "maximum": 4097, "default": 129 },
                "alphamapResolution": { "type": "integer", "minimum": 16, "maximum": 4096, "default": 128 },
                "baseMapResolution": { "type": "integer", "minimum": 16, "maximum": 2048, "default": 256 },
                "addCollider": { "type": "boolean", "default": true },
                "overwrite": { "type": "boolean", "default": false },
                "undoGroupName": { "type": "string" }
            }),
            &[],
        ),
        main_tool(
            "terrain_heights_get",
            "Samples a Terrain heightmap region and returns min/max/avg statistics plus an optional (downsampled) 2D height grid.",
            json!({
                "id": { "type": "string", "description": "GameObject or Terrain component handle." },
                "x": { "type": "integer", "minimum": 0, "default": 0 },
                "y": { "type": "integer", "minimum": 0, "default": 0 },
                "width": { "type": "integer", "minimum": 1 },
                "height": { "type": "integer", "minimum": 1 },
                "maxGridSize": { "type": "integer", "minimum": 1, "maximum": 128, "default": 33 },
                "includeGrid": { "type": "boolean", "default": true },
                "worldSpace": { "type": "boolean", "default": false }
            }),
            &["id"],
        ),
        main_tool(
            "terrain_heights_set",
            "Writes Terrain heightmap heights via flat fill, radial brush (raise/lower/smooth/set), or explicit 2D grid patch with Undo and TerrainData save.",
            json!({
                "id": { "type": "string", "description": "GameObject or Terrain component handle." },
                "mode": { "type": "string", "enum": ["flat", "brush", "patch"], "description": "Sculpt mode (inferred from parameters when omitted)." },
                "value": { "type": "number", "description": "Target height for mode='flat' or mode='brush' with brushOp='set'." },
                "brushOp": { "type": "string", "enum": ["raise", "lower", "smooth", "set"], "default": "raise" },
                "coordSpace": { "type": "string", "enum": ["normalized", "samples", "world"], "default": "normalized" },
                "center": strict_vec2_schema(),
                "radius": { "type": "number", "exclusiveMinimum": 0 },
                "strength": { "type": "number", "minimum": 0, "description": "Delta height (raise/lower), blend factor (smooth), or opacity [0..1] when value is set (brushOp='set')." },
                "falloff": { "type": "string", "enum": ["smooth", "linear", "hard"], "default": "smooth" },
                "x": { "type": "integer", "minimum": 0, "default": 0 },
                "y": { "type": "integer", "minimum": 0, "default": 0 },
                "width": { "type": "integer", "minimum": 1 },
                "height": { "type": "integer", "minimum": 1 },
                "heights": { "type": "array", "items": { "type": "array", "items": { "type": "number" } }, "description": "2D [row][col] height grid for mode='patch'." },
                "worldSpace": { "type": "boolean", "default": false },
                "save": { "type": "boolean", "default": true },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        main_tool(
            "terrain_layers_set",
            "Configures TerrainLayer assets (diffuse/normal/mask textures, tileSize) on a Terrain and paints alphamap splat weights on regions with Undo.",
            json!({
                "id": { "type": "string", "description": "GameObject or Terrain component handle." },
                "layers": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "properties": {
                            "assetPath": { "type": "string", "description": "Existing or new Assets/.../*.terrainlayer path." },
                            "name": { "type": "string" },
                            "diffuseTexture": { "type": ["string", "null"] },
                            "normalMapTexture": { "type": ["string", "null"] },
                            "maskMapTexture": { "type": ["string", "null"] },
                            "tileSize": strict_vec2_schema(),
                            "tileOffset": strict_vec2_schema(),
                            "metallic": { "type": "number", "minimum": 0, "maximum": 1 },
                            "smoothness": { "type": "number", "minimum": 0, "maximum": 1 },
                            "normalScale": { "type": "number" }
                        },
                        "additionalProperties": false
                    }
                },
                "paint": {
                    "description": "Single alphamap paint op object or array of paint ops.",
                    "oneOf": [
                        {
                            "type": "object",
                            "properties": {
                                "layerIndex": { "type": "integer", "minimum": 0 },
                                "weight": { "type": "number", "minimum": 0, "maximum": 1 },
                                "weights": { "type": "array", "items": { "type": "number", "minimum": 0 } },
                                "x": { "type": "integer", "minimum": 0 },
                                "y": { "type": "integer", "minimum": 0 },
                                "width": { "type": "integer", "minimum": 1 },
                                "height": { "type": "integer", "minimum": 1 },
                                "center": strict_vec2_schema(),
                                "radius": { "type": "number", "exclusiveMinimum": 0 },
                                "falloff": { "type": "string", "enum": ["smooth", "linear", "hard"] }
                            },
                            "additionalProperties": false
                        },
                        {
                            "type": "array",
                            "items": {
                                "type": "object",
                                "properties": {
                                    "layerIndex": { "type": "integer", "minimum": 0 },
                                    "weight": { "type": "number", "minimum": 0, "maximum": 1 },
                                    "weights": { "type": "array", "items": { "type": "number", "minimum": 0 } },
                                    "x": { "type": "integer", "minimum": 0 },
                                    "y": { "type": "integer", "minimum": 0 },
                                    "width": { "type": "integer", "minimum": 1 },
                                    "height": { "type": "integer", "minimum": 1 },
                                    "center": strict_vec2_schema(),
                                    "radius": { "type": "number", "exclusiveMinimum": 0 },
                                    "falloff": { "type": "string", "enum": ["smooth", "linear", "hard"] }
                                },
                                "additionalProperties": false
                            }
                        }
                    ]
                },
                "save": { "type": "boolean", "default": true },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        // ── Section 26: Physics & Colliders Authoring ─────────────────────────────────────────
        main_tool(
            "collider_configure",
            "One-call read/write configuration for 3D (Box/Sphere/Capsule/Mesh) and 2D (Box/Circle/Capsule/Polygon) colliders with Undo.",
            json!({
                "id": { "type": "string", "description": "GameObject or Collider/Collider2D component handle." },
                "colliderType": { "type": "string", "enum": ["BoxCollider", "SphereCollider", "CapsuleCollider", "MeshCollider", "BoxCollider2D", "CircleCollider2D", "CapsuleCollider2D", "PolygonCollider2D"] },
                "index": { "type": "integer", "minimum": 0, "description": "Collider index when multiple matching colliders exist on a GameObject." },
                "enabled": { "type": "boolean" },
                "isTrigger": { "type": "boolean" },
                "center": strict_vec2_or_3_schema(),
                "offset": strict_vec2_schema(),
                "size": strict_vec2_or_3_schema(),
                "radius": { "type": "number", "exclusiveMinimum": 0 },
                "height": { "type": "number", "minimum": 0 },
                "direction": { "oneOf": [{ "type": "string", "enum": ["X", "Y", "Z", "Vertical", "Horizontal"] }, { "type": "integer", "minimum": 0, "maximum": 2 }] },
                "convex": { "type": "boolean" },
                "sharedMesh": { "type": ["string", "null"], "description": "Mesh asset path, GUID, built-in primitive name, or null/empty to clear." },
                "points": { "type": "array", "minItems": 3, "items": strict_vec2_schema(), "description": "PolygonCollider2D path 0 vertices." },
                "paths": { "type": "array", "minItems": 1, "items": { "type": "array", "minItems": 3, "items": strict_vec2_schema() }, "description": "PolygonCollider2D multi-path vertices." },
                "sharedMaterial": { "type": ["string", "null"], "description": "PhysicsMaterial / PhysicsMaterial2D asset path, GUID, or null/empty to clear." },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        main_tool(
            "rigidbody_configure",
            "One-call read/write configuration for Rigidbody (3D) and Rigidbody2D (2D) components with Undo.",
            json!({
                "id": { "type": "string", "description": "GameObject, Rigidbody, or Rigidbody2D handle." },
                "mode": { "type": "string", "enum": ["3d", "2d"] },
                "mass": { "type": "number", "exclusiveMinimum": 0 },
                "linearDamping": { "type": "number", "minimum": 0 },
                "drag": { "type": "number", "minimum": 0 },
                "angularDamping": { "type": "number", "minimum": 0 },
                "angularDrag": { "type": "number", "minimum": 0 },
                "useGravity": { "type": "boolean" },
                "gravityScale": { "type": "number" },
                "isKinematic": { "type": "boolean" },
                "bodyType": { "oneOf": [{ "type": "string", "enum": ["Dynamic", "Kinematic", "Static"] }, { "type": "integer", "minimum": 0, "maximum": 2 }] },
                "simulated": { "type": "boolean" },
                "interpolation": { "oneOf": [{ "type": "string", "enum": ["None", "Interpolate", "Extrapolate"] }, { "type": "integer", "minimum": 0, "maximum": 2 }] },
                "collisionDetectionMode": { "oneOf": [{ "type": "string", "enum": ["Discrete", "Continuous", "ContinuousDynamic", "ContinuousSpeculative"] }, { "type": "integer", "minimum": 0, "maximum": 3 }] },
                "constraints": {
                    "oneOf": [
                        { "type": "integer" },
                        { "type": "string" },
                        { "type": "array", "items": { "oneOf": [{ "type": "string" }, { "type": "integer" }] } }
                    ]
                },
                "undoGroupName": { "type": "string" }
            }),
            &["id"],
        ),
        main_tool(
            "physics_material_create",
            "Creates a 3D PhysicsMaterial (.physicMaterial/.physicsMaterial) or 2D PhysicsMaterial2D (.physicsMaterial2D) asset in Unity YAML + .meta.",
            json!({
                "path": { "type": "string", "description": "Destination path under Assets/ ending in '.physicMaterial', '.physicsMaterial', or '.physicsMaterial2D'." },
                "dimension": { "type": "string", "enum": ["3d", "2d"] },
                "friction": { "type": "number", "minimum": 0 },
                "dynamicFriction": { "type": "number", "minimum": 0 },
                "staticFriction": { "type": "number", "minimum": 0 },
                "bounciness": { "type": "number", "minimum": 0 },
                "frictionCombine": { "oneOf": [{ "type": "string", "enum": ["Average", "Mean", "Minimum", "Multiply", "Maximum"] }, { "type": "integer", "minimum": 0, "maximum": 4 }] },
                "bounceCombine": { "oneOf": [{ "type": "string", "enum": ["Average", "Mean", "Minimum", "Multiply", "Maximum"] }, { "type": "integer", "minimum": 0, "maximum": 4 }] },
                "overwrite": { "type": "boolean", "default": false }
            }),
            &["path"],
        ),
        // ── Section 27: Asset, Scene, Mesh & Texture Diagnostics ──────────────────────────────
        main_tool(
            "scene_dependencies",
            "Inspects a scene's direct and transitive asset dependencies, missing scripts, and broken object/prefab GUID references.",
            json!({
                "scene": { "type": "string", "description": "Loaded scene path/name or .unity asset path (defaults to active scene)." },
                "recursive": { "type": "boolean", "default": true },
                "maxResults": { "type": "integer", "minimum": 1, "maximum": 5000, "default": 500 }
            }),
            &[],
        ),
        main_tool(
            "asset_references_find",
            "Reverse reference lookup: given an asset path or GUID, finds every .unity, .prefab, .mat, .asset, .controller (and other YAML assets) under Assets/ referencing it.",
            json!({
                "path": { "type": "string", "description": "Target asset path under Assets/ or Packages/." },
                "guid": { "type": "string", "description": "Target 32-char asset GUID." },
                "folder": { "type": "string", "default": "Assets", "description": "Root folder under Assets/ to scan." },
                "extensions": { "type": "array", "items": { "type": "string" }, "description": "Optional extension filter (e.g. ['.unity', '.prefab', '.mat'])." },
                "includeMeta": { "type": "boolean", "default": true },
                "maxResults": { "type": "integer", "minimum": 1, "maximum": 5000, "default": 500 },
                "maxScanFiles": { "type": "integer", "minimum": 1, "maximum": 100000, "default": 50000 }
            }),
            &[],
        ),
        main_tool(
            "mesh_info",
            "Inspects a Mesh asset, imported model (.fbx/.obj), or scene mesh handle (submeshes, vertex/triangle counts, bounds, attribute channels, blendshapes).",
            json!({
                "path": { "type": "string", "description": "Mesh or model asset path under Assets/ or Packages/." },
                "guid": { "type": "string", "description": "32-char asset GUID." },
                "id": { "type": "string", "description": "Mesh, MeshFilter, SkinnedMeshRenderer, MeshCollider, or GameObject handle." },
                "meshName": { "type": "string", "description": "Optional sub-mesh name filter for multi-mesh model assets." },
                "includeSubMeshes": { "type": "boolean", "default": true },
                "includeBlendShapes": { "type": "boolean", "default": true }
            }),
            &[],
        ),
        main_tool(
            "texture_info",
            "Inspects a Texture asset or handle (dimensions, format, mipmaps, sRGB, filter/wrap modes, sprite settings, and TextureImporter platform overrides).",
            json!({
                "path": { "type": "string", "description": "Texture asset path under Assets/ or Packages/." },
                "guid": { "type": "string", "description": "32-char texture asset GUID." },
                "id": { "type": "string", "description": "Texture or Sprite handle." },
                "includePlatformOverrides": { "type": "boolean", "default": true }
            }),
            &[],
        ),
        // ── Section 28: C# Script, Component & SpriteAtlas Authoring ──────────────────────────
        main_tool(
            "script_create",
            "Generates a Unity C# script (MonoBehaviour, ScriptableObject, Editor, EditorWindow, or PlainClass) at Assets/.../*.cs with .meta and optional immediate scripts_compile.",
            json!({
                "path": { "type": "string", "description": "Destination path under Assets/ ending in '.cs'." },
                "template": { "type": "string", "enum": ["MonoBehaviour", "ScriptableObject", "Editor", "EditorWindow", "PlainClass"], "default": "MonoBehaviour" },
                "className": { "type": "string", "description": "C# class name (defaults to file stem)." },
                "namespace": { "type": "string" },
                "targetType": { "type": "string", "description": "Target type for [CustomEditor(typeof(...))] when template='Editor'." },
                "menuName": { "type": "string", "description": "Menu path for [CreateAssetMenu] or [MenuItem]." },
                "body": { "type": "string", "description": "Optional member code inserted inside the generated class body." },
                "contents": { "type": "string", "description": "Optional full explicit C# source (mutually exclusive with body)." },
                "compile": { "type": "boolean", "default": false, "description": "If true, immediately runs scripts_compile and returns diagnostics." },
                "reload": { "type": "boolean", "default": true, "description": "Whether to domain-reload when compile=true." },
                "overwrite": { "type": "boolean", "default": false }
            }),
            &["path"],
        ),
        main_tool(
            "component_copy_values",
            "Copies serialized field values from one component instance to another component of the same type with Undo.",
            json!({
                "sourceId": { "type": "string", "description": "Source Component handle (or GameObject handle when componentType is specified)." },
                "targetId": { "type": "string", "description": "Target Component handle (or GameObject handle when componentType is specified)." },
                "componentType": { "type": "string", "description": "Component type name (required when sourceId/targetId are GameObject handles)." },
                "excludeFields": { "type": "array", "items": { "type": "string" }, "description": "Optional serialized property names/paths to exclude." },
                "undoGroupName": { "type": "string" }
            }),
            &["sourceId", "targetId"],
        ),
        main_tool(
            "sprite_atlas_create",
            "Creates a .spriteatlasv2 or .spriteatlas Unity YAML asset + .meta with optional initial packables, packing settings, and texture settings.",
            json!({
                "path": { "type": "string", "description": "Destination path under Assets/ ending in '.spriteatlasv2' or '.spriteatlas'." },
                "packables": { "type": "array", "items": { "type": "string" }, "description": "Initial sprite, texture, or folder asset paths/GUIDs." },
                "includeInBuild": { "type": "boolean", "default": true },
                "padding": { "type": "integer", "minimum": 0, "maximum": 64 },
                "blockOffset": { "type": "integer", "minimum": 0 },
                "allowRotation": { "type": "boolean" },
                "enableRotation": { "type": "boolean" },
                "tightPacking": { "type": "boolean" },
                "enableTightPacking": { "type": "boolean" },
                "enableAlphaDilation": { "type": "boolean" },
                "sRGB": { "type": "boolean" },
                "filterMode": { "oneOf": [{ "type": "string", "enum": ["Point", "Bilinear", "Trilinear"] }, { "type": "integer", "minimum": 0, "maximum": 2 }] },
                "generateMipMaps": { "type": "boolean" },
                "readable": { "type": "boolean" },
                "anisoLevel": { "type": "integer", "minimum": 0, "maximum": 16 },
                "packingSettings": {
                    "type": "object",
                    "properties": {
                        "padding": { "type": "integer", "minimum": 0, "maximum": 64 },
                        "blockOffset": { "type": "integer", "minimum": 0 },
                        "allowRotation": { "type": "boolean" },
                        "enableRotation": { "type": "boolean" },
                        "tightPacking": { "type": "boolean" },
                        "enableTightPacking": { "type": "boolean" },
                        "enableAlphaDilation": { "type": "boolean" }
                    },
                    "additionalProperties": false
                },
                "textureSettings": {
                    "type": "object",
                    "properties": {
                        "sRGB": { "type": "boolean" },
                        "filterMode": { "oneOf": [{ "type": "string", "enum": ["Point", "Bilinear", "Trilinear"] }, { "type": "integer", "minimum": 0, "maximum": 2 }] },
                        "generateMipMaps": { "type": "boolean" },
                        "readable": { "type": "boolean" },
                        "anisoLevel": { "type": "integer", "minimum": 0, "maximum": 16 }
                    },
                    "additionalProperties": false
                },
                "overwrite": { "type": "boolean", "default": false }
            }),
            &["path"],
        ),
        main_tool(
            "sprite_atlas_configure",
            "Reads or updates an existing .spriteatlasv2/.spriteatlas asset's packables (add/remove/replace), packing settings, and texture settings with Undo.",
            json!({
                "path": { "type": "string", "description": "SpriteAtlas asset path under Assets/." },
                "guid": { "type": "string", "description": "32-char SpriteAtlas asset GUID." },
                "packables": { "type": "array", "items": { "type": "string" }, "description": "Full replacement packable list (mutually exclusive with addPackables/removePackables)." },
                "addPackables": { "type": "array", "items": { "type": "string" } },
                "removePackables": { "type": "array", "items": { "type": "string" } },
                "includeInBuild": { "type": "boolean" },
                "padding": { "type": "integer", "minimum": 0, "maximum": 64 },
                "blockOffset": { "type": "integer", "minimum": 0 },
                "allowRotation": { "type": "boolean" },
                "enableRotation": { "type": "boolean" },
                "tightPacking": { "type": "boolean" },
                "enableTightPacking": { "type": "boolean" },
                "enableAlphaDilation": { "type": "boolean" },
                "sRGB": { "type": "boolean" },
                "filterMode": { "oneOf": [{ "type": "string", "enum": ["Point", "Bilinear", "Trilinear"] }, { "type": "integer", "minimum": 0, "maximum": 2 }] },
                "generateMipMaps": { "type": "boolean" },
                "readable": { "type": "boolean" },
                "anisoLevel": { "type": "integer", "minimum": 0, "maximum": 16 },
                "packingSettings": {
                    "type": "object",
                    "properties": {
                        "padding": { "type": "integer", "minimum": 0, "maximum": 64 },
                        "blockOffset": { "type": "integer", "minimum": 0 },
                        "allowRotation": { "type": "boolean" },
                        "enableRotation": { "type": "boolean" },
                        "tightPacking": { "type": "boolean" },
                        "enableTightPacking": { "type": "boolean" },
                        "enableAlphaDilation": { "type": "boolean" }
                    },
                    "additionalProperties": false
                },
                "textureSettings": {
                    "type": "object",
                    "properties": {
                        "sRGB": { "type": "boolean" },
                        "filterMode": { "oneOf": [{ "type": "string", "enum": ["Point", "Bilinear", "Trilinear"] }, { "type": "integer", "minimum": 0, "maximum": 2 }] },
                        "generateMipMaps": { "type": "boolean" },
                        "readable": { "type": "boolean" },
                        "anisoLevel": { "type": "integer", "minimum": 0, "maximum": 16 }
                    },
                    "additionalProperties": false
                },
                "undoGroupName": { "type": "string" }
            }),
            &[],
        ),
    ]
}

static TOOLS: OnceLock<Vec<ToolDefinition>> = OnceLock::new();

pub fn all_tools() -> &'static [ToolDefinition] {
    TOOLS.get_or_init(build_all_tools).as_slice()
}

pub fn is_known_tool(name: &str) -> bool {
    all_tools().iter().any(|t| t.name == name)
}

pub fn is_immediate_tool(name: &str) -> bool {
    matches!(name, "session_status" | "console_read" | "console_clear")
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashSet;

    #[test]
    fn tool_catalog_has_148_unique_valid_schemas() {
        let tools = all_tools();
        assert_eq!(tools.len(), 148, "expected 148 MCP tools");

        let mut seen = HashSet::new();
        for tool in tools {
            assert!(!tool.name.is_empty());
            assert!(!tool.description.is_empty());
            assert!(
                seen.insert(tool.name.as_str()),
                "duplicate tool {}",
                tool.name
            );

            let schema = tool
                .input_schema
                .as_object()
                .expect("schema must be object");
            assert_eq!(schema.get("type").and_then(Value::as_str), Some("object"));
            let props = schema
                .get("properties")
                .and_then(Value::as_object)
                .expect("properties must be object");
            if let Some(req) = schema.get("required").and_then(Value::as_array) {
                for key in req {
                    let key_str = key.as_str().expect("required key must be string");
                    assert!(
                        props.contains_key(key_str),
                        "tool {} marks '{}' required but it is missing from properties",
                        tool.name,
                        key_str
                    );
                }
            }

            if is_immediate_tool(&tool.name) {
                assert!(!props.contains_key("wait"));
            } else {
                assert!(
                    props.contains_key("wait"),
                    "main tool {} missing wait",
                    tool.name
                );
                let timeout_prop = props
                    .get("timeoutMs")
                    .and_then(Value::as_object)
                    .unwrap_or_else(|| panic!("main tool {} missing timeoutMs", tool.name));
                if let Some(default_val) = timeout_prop.get("default").and_then(Value::as_u64) {
                    assert_eq!(
                        default_val,
                        default_timeout_ms_for_tool(&tool.name),
                        "main tool {} timeoutMs schema default mismatch",
                        tool.name
                    );
                }
            }
        }
    }

    #[test]
    fn ui_lighting_2d_batch_tools_have_strict_schemas() {
        let expected = [
            "batch_execute",
            "ui_create",
            "rect_transform_get",
            "rect_transform_set",
            "render_settings_get",
            "render_settings_set",
            "sprite_slice_set",
            "tilemap_create",
            "tilemap_set_tiles",
            "tilemap_get_tiles",
        ];
        for name in expected {
            let def = all_tools()
                .iter()
                .find(|t| t.name == name)
                .unwrap_or_else(|| panic!("missing tool definition '{name}'"));
            let schema = def.input_schema.as_object().expect("schema object");
            assert_eq!(
                schema.get("additionalProperties").and_then(Value::as_bool),
                Some(false),
                "tool '{name}' must set additionalProperties=false"
            );
        }
    }

    #[test]
    fn particles_physics_packages_tools_have_strict_schemas() {
        let expected = [
            "particle_system_get",
            "particle_system_set",
            "particle_system_preview",
            "physics_settings_get",
            "physics_settings_set",
            "packages_list",
            "asmdef_list",
            "asmdef_create",
        ];
        for name in expected {
            let def = all_tools()
                .iter()
                .find(|t| t.name == name)
                .unwrap_or_else(|| panic!("missing tool definition '{name}'"));
            let schema = def.input_schema.as_object().expect("schema object");
            assert_eq!(
                schema.get("additionalProperties").and_then(Value::as_bool),
                Some(false),
                "tool '{name}' must set additionalProperties=false"
            );
        }

        // Regression: particle_system_set must use $defs so its schema stays compact (< 12 KB).
        let ps_set = all_tools()
            .iter()
            .find(|t| t.name == "particle_system_set")
            .unwrap();
        let serialized = serde_json::to_string(&ps_set.input_schema).unwrap();
        assert!(
            serialized.len() < 12_000,
            "particle_system_set schema too large: {} bytes",
            serialized.len()
        );
        assert!(ps_set.input_schema.get("$defs").is_some());
    }

    fn assert_strict_object_schemas(tool_name: &str, node: &Value) {
        if let Some(obj) = node.as_object() {
            if obj.get("type").and_then(Value::as_str) == Some("object")
                && obj.contains_key("properties")
            {
                assert_eq!(
                    obj.get("additionalProperties").and_then(Value::as_bool),
                    Some(false),
                    "tool '{tool_name}' has an object schema without additionalProperties=false: {node}"
                );
            }
            for (k, v) in obj {
                if k == "properties" {
                    if let Some(props) = v.as_object() {
                        for prop_schema in props.values() {
                            assert_strict_object_schemas(tool_name, prop_schema);
                        }
                    }
                } else {
                    assert_strict_object_schemas(tool_name, v);
                }
            }
        } else if let Some(arr) = node.as_array() {
            for item in arr {
                assert_strict_object_schemas(tool_name, item);
            }
        }
    }

    #[test]
    fn settings_audio_prefabs_validate_tools_have_strict_compact_schemas() {
        let expected = [
            "tags_layers_get",
            "tags_layers_set",
            "build_settings_get",
            "build_settings_set",
            "quality_settings_get",
            "quality_settings_set",
            "player_settings_get",
            "player_settings_set",
            "audio_source_get",
            "audio_source_set",
            "audio_import_get",
            "audio_import_set",
            "prefab_overrides_get",
            "prefab_override_apply",
            "prefab_override_revert",
            "prefab_unpack",
            "scene_validate",
            "asset_dependencies",
        ];
        for name in expected {
            let def = all_tools()
                .iter()
                .find(|t| t.name == name)
                .unwrap_or_else(|| panic!("missing tool definition '{name}'"));
            assert_strict_object_schemas(name, &def.input_schema);
            let serialized = serde_json::to_string(&def.input_schema).unwrap();
            assert!(
                serialized.len() < 8_000,
                "tool '{name}' schema too large: {} bytes",
                serialized.len()
            );
        }
    }

    #[test]
    fn navmesh_so_materials_camera_light_undo_tools_have_strict_compact_schemas() {
        let expected = [
            "navmesh_bake",
            "navmesh_clear",
            "navmesh_settings_get",
            "navmesh_settings_set",
            "navmesh_query",
            "scriptable_object_create",
            "scriptable_object_get",
            "scriptable_object_set",
            "material_create",
            "material_get",
            "material_set",
            "shader_list",
            "light_configure",
            "camera_configure",
            "undo_redo",
            "undo_history_get",
        ];
        for name in expected {
            let def = all_tools()
                .iter()
                .find(|t| t.name == name)
                .unwrap_or_else(|| panic!("missing tool definition '{name}'"));
            assert_strict_object_schemas(name, &def.input_schema);
            let serialized = serde_json::to_string(&def.input_schema).unwrap();
            assert!(
                serialized.len() < 8_000,
                "tool '{name}' schema too large: {} bytes",
                serialized.len()
            );
        }
    }

    #[test]
    fn wave6_terrain_physics_diag_scripts_tools_have_strict_compact_schemas() {
        let expected = [
            "terrain_create",
            "terrain_heights_get",
            "terrain_heights_set",
            "terrain_layers_set",
            "collider_configure",
            "rigidbody_configure",
            "physics_material_create",
            "scene_dependencies",
            "asset_references_find",
            "mesh_info",
            "texture_info",
            "script_create",
            "component_copy_values",
            "sprite_atlas_create",
            "sprite_atlas_configure",
        ];
        for name in expected {
            let def = all_tools()
                .iter()
                .find(|t| t.name == name)
                .unwrap_or_else(|| panic!("missing tool definition '{name}'"));
            assert_strict_object_schemas(name, &def.input_schema);
            let serialized = serde_json::to_string(&def.input_schema).unwrap();
            assert!(
                serialized.len() < 8_000,
                "tool '{name}' schema too large: {} bytes",
                serialized.len()
            );
        }
    }
}
