use crate::tools::{DEFAULT_COMMAND_TIMEOUT_MS, ToolDefinition, all_tools, is_known_tool};
use serde_json::{Map, Value, json};
use std::sync::OnceLock;

/// Controls which tools `tools/list` returns to MCP clients.
///
/// Regardless of exposure mode, `tools/call` and `tool_call` always dispatch every
/// registered tool (eager core tools, domain-consolidated facades, and all 148
/// underlying `EditSession` tools).
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum McpToolsMode {
    /// Progressive Discovery default: ~15 eager core tools + `tool_search` + `tool_call`.
    #[default]
    Compact,
    /// Legacy full listing: all 148 underlying tools + domain facades + meta tools.
    Full,
}

impl McpToolsMode {
    pub fn parse(raw: &str) -> Result<Self, String> {
        match raw.trim().to_ascii_lowercase().as_str() {
            "compact" => Ok(Self::Compact),
            "full" => Ok(Self::Full),
            other => Err(format!(
                "invalid MCP tools mode '{other}': expected 'compact' or 'full'"
            )),
        }
    }

    pub fn as_str(self) -> &'static str {
        match self {
            Self::Compact => "compact",
            Self::Full => "full",
        }
    }

    pub fn resolve(cli: Option<&str>, env: Option<&str>) -> Result<Self, String> {
        if let Some(raw) = cli {
            return Self::parse(raw).map_err(|msg| format!("--mcp-tools {raw}: {msg}"));
        }
        if let Some(raw) = env
            && !raw.trim().is_empty()
        {
            return Self::parse(raw).map_err(|msg| format!("UNBOUND_MCP_TOOLS={raw}: {msg}"));
        }
        Ok(Self::Compact)
    }
}

/// The 15 high-frequency core tools listed eagerly in `compact` mode.
pub const EAGER_CORE_TOOL_NAMES: &[&str] = &[
    "session_status",
    "scene_hierarchy",
    "scene_open",
    "scene_save",
    "gameobject_create",
    "gameobject_modify",
    "property_get",
    "property_set",
    "screenshot",
    "play_enter",
    "play_stop",
    "console_read",
    "scripts_compile",
    "undo_redo",
    "batch_execute",
];

pub const META_TOOL_SEARCH: &str = "tool_search";
pub const META_TOOL_CALL: &str = "tool_call";

struct DomainInfo {
    id: &'static str,
    summary: &'static str,
    domain_tool: Option<&'static str>,
    keywords: &'static [&'static str],
}

const DOMAINS: &[DomainInfo] = &[
    DomainInfo {
        id: "session",
        summary: "Session lifecycle, status, Play mode enter/stop/pause/resume/step, and runtime stats.",
        domain_tool: None,
        keywords: &[
            "play", "pause", "resume", "step", "status", "close", "fps", "stats",
        ],
    },
    DomainInfo {
        id: "scene",
        summary: "Scene creation, open/close/save, hierarchy inspection, search, bounds, validation, and dependencies.",
        domain_tool: None,
        keywords: &[
            "hierarchy",
            "find",
            "save",
            "open",
            "validate",
            "bounds",
            "dependencies",
        ],
    },
    DomainInfo {
        id: "gameobject",
        summary: "GameObject CRUD, Transform edits, Component add/remove/reorder/copy, SerializedProperty get/set, Light and Camera configuration.",
        domain_tool: None,
        keywords: &[
            "transform",
            "component",
            "property",
            "light",
            "camera",
            "primitive",
            "hierarchy",
        ],
    },
    DomainInfo {
        id: "undo",
        summary: "Undo/Redo stack control, Undo history inspection, Undo grouping, and atomic batch_execute.",
        domain_tool: None,
        keywords: &["redo", "history", "group", "batch"],
    },
    DomainInfo {
        id: "prefab",
        summary: "Prefab creation, instantiation, Prefab Stage editing, overrides inspect/apply/revert, and unpacking.",
        domain_tool: Some("prefab"),
        keywords: &["variant", "override", "stage", "unpack", "instantiate"],
    },
    DomainInfo {
        id: "asset",
        summary: "Asset database search/CRUD, importers, properties, dependencies/references, mesh/texture info, packages, and asmdef files.",
        domain_tool: Some("asset"),
        keywords: &[
            "importer",
            "mesh",
            "texture",
            "package",
            "asmdef",
            "references",
            "reimport",
            "refresh",
        ],
    },
    DomainInfo {
        id: "settings",
        summary: "Project, Tags/Layers, Build, Quality, Player, Render/Lighting, Physics, and NavMesh settings.",
        domain_tool: Some("settings"),
        keywords: &[
            "project", "tags", "layers", "build", "quality", "player", "render", "lighting", "fog",
            "skybox", "physics", "navmesh",
        ],
    },
    DomainInfo {
        id: "editor",
        summary: "Editor camera, selection, transform gizmo tools, screenshots, scripted mouse/key/text input, wait helpers, menus, and reflection.",
        domain_tool: None,
        keywords: &[
            "camera",
            "selection",
            "screenshot",
            "input",
            "mouse",
            "keyboard",
            "wait",
            "menu",
            "type",
            "invoke",
        ],
    },
    DomainInfo {
        id: "scripting",
        summary: "Console logs, C# script creation and Roslyn compilation/domain reload, and Unity Test Framework execution.",
        domain_tool: None,
        keywords: &[
            "console", "log", "compile", "script", "csharp", "tests", "nunit", "reload",
        ],
    },
    DomainInfo {
        id: "animator",
        summary: "AnimatorController creation/inspection/editing and AnimationClip curve authoring.",
        domain_tool: Some("animator"),
        keywords: &[
            "animation",
            "clip",
            "curve",
            "state",
            "transition",
            "controller",
        ],
    },
    DomainInfo {
        id: "ui",
        summary: "uGUI Canvas/control creation and RectTransform layout inspection and editing.",
        domain_tool: None,
        keywords: &[
            "ugui", "canvas", "button", "panel", "text", "rect", "layout",
        ],
    },
    DomainInfo {
        id: "sprite_2d",
        summary: "2D Sprite slicing, SpriteAtlas creation/configuration, and Grid/Tilemap authoring.",
        domain_tool: Some("sprite_2d"),
        keywords: &["2d", "sprite", "atlas", "tilemap", "tile", "slice"],
    },
    DomainInfo {
        id: "particles",
        summary: "ParticleSystem module inspection, configuration, and deterministic preview.",
        domain_tool: None,
        keywords: &["particle", "vfx", "emitter", "preview"],
    },
    DomainInfo {
        id: "audio",
        summary: "AudioSource configuration and AudioImporter clip import settings.",
        domain_tool: Some("audio"),
        keywords: &["sound", "clip", "volume", "pitch", "spatial", "importer"],
    },
    DomainInfo {
        id: "navmesh",
        summary: "NavMesh baking, clearing, agent/build settings, and path/position queries.",
        domain_tool: Some("navmesh"),
        keywords: &["navigation", "pathfinding", "agent", "bake", "query"],
    },
    DomainInfo {
        id: "scriptable_object",
        summary: "ScriptableObject asset creation, inspection, and serialized field updates.",
        domain_tool: Some("scriptable_object"),
        keywords: &["so", "data", "asset", "serialized"],
    },
    DomainInfo {
        id: "material",
        summary: "Material creation, property get/set, shader listing, and shader property inspection.",
        domain_tool: Some("material"),
        keywords: &["shader", "texture", "color", "pbr", "surface"],
    },
    DomainInfo {
        id: "terrain",
        summary: "Terrain creation, heightmap sampling/editing, and TerrainLayer splatmap setup.",
        domain_tool: Some("terrain"),
        keywords: &["heightmap", "landscape", "splatmap", "layer"],
    },
    DomainInfo {
        id: "physics",
        summary: "Collider and Rigidbody configuration, PhysicsMaterial creation, Physics settings, and scene raycasts.",
        domain_tool: Some("physics"),
        keywords: &[
            "collider",
            "rigidbody",
            "raycast",
            "gravity",
            "collision",
            "material",
        ],
    },
    DomainInfo {
        id: "build",
        summary: "Standalone player builds for desktop (macos .app, linux, windows) and mobile (ios, ios-sim, ios-xcode, android): list available targets and run builds.",
        domain_tool: Some("build"),
        keywords: &[
            "build",
            "standalone",
            "player",
            "package",
            "export",
            "macos",
            "app",
            "linux",
            "windows",
            "ios",
            "ios-xcode",
            "xcode",
            "android",
            "apk",
            "ipa",
            "targets",
        ],
    },
];

struct DomainActionSpec {
    action: &'static str,
    target_tool: &'static str,
}

struct DomainFacadeSpec {
    name: &'static str,
    domain: &'static str,
    description: &'static str,
    actions: &'static [DomainActionSpec],
}

const SETTINGS_DOMAINS: &[&str] = &[
    "project",
    "tags_layers",
    "build",
    "quality",
    "player",
    "physics",
    "render",
    "navmesh",
];

const SETTINGS_ACTIONS: &[&str] = &["get", "set"];
const BUILD_ACTIONS: &[&str] = &["list_targets", "run"];
const BUILD_TARGETS: &[&str] = &[
    "macos",
    "linux",
    "windows",
    "ios",
    "ios-sim",
    "ios-xcode",
    "android",
];
pub const DEFAULT_BUILD_TIMEOUT_SECONDS: u64 = 300;
pub const MIN_BUILD_TIMEOUT_SECONDS: u64 = 5;
pub const MAX_BUILD_TIMEOUT_SECONDS: u64 = 1800;

const ACTION_FACADES: &[DomainFacadeSpec] = &[
    DomainFacadeSpec {
        name: "prefab",
        domain: "prefab",
        description: "Prefab authoring facade. Actions: create, instantiate, edit_open, edit_save, edit_close, overrides_get, override_apply, override_revert, unpack.",
        actions: &[
            DomainActionSpec {
                action: "create",
                target_tool: "prefab_create",
            },
            DomainActionSpec {
                action: "instantiate",
                target_tool: "prefab_instantiate",
            },
            DomainActionSpec {
                action: "edit_open",
                target_tool: "prefab_edit_open",
            },
            DomainActionSpec {
                action: "edit_save",
                target_tool: "prefab_edit_save",
            },
            DomainActionSpec {
                action: "edit_close",
                target_tool: "prefab_edit_close",
            },
            DomainActionSpec {
                action: "overrides_get",
                target_tool: "prefab_overrides_get",
            },
            DomainActionSpec {
                action: "override_apply",
                target_tool: "prefab_override_apply",
            },
            DomainActionSpec {
                action: "override_revert",
                target_tool: "prefab_override_revert",
            },
            DomainActionSpec {
                action: "unpack",
                target_tool: "prefab_unpack",
            },
        ],
    },
    DomainFacadeSpec {
        name: "navmesh",
        domain: "navmesh",
        description: "NavMesh authoring and query facade. Actions: bake, clear, settings_get, settings_set, query.",
        actions: &[
            DomainActionSpec {
                action: "bake",
                target_tool: "navmesh_bake",
            },
            DomainActionSpec {
                action: "clear",
                target_tool: "navmesh_clear",
            },
            DomainActionSpec {
                action: "settings_get",
                target_tool: "navmesh_settings_get",
            },
            DomainActionSpec {
                action: "settings_set",
                target_tool: "navmesh_settings_set",
            },
            DomainActionSpec {
                action: "query",
                target_tool: "navmesh_query",
            },
        ],
    },
    DomainFacadeSpec {
        name: "terrain",
        domain: "terrain",
        description: "Terrain creation and heightmap/layer authoring facade. Actions: create, heights_get, heights_set, layers_set.",
        actions: &[
            DomainActionSpec {
                action: "create",
                target_tool: "terrain_create",
            },
            DomainActionSpec {
                action: "heights_get",
                target_tool: "terrain_heights_get",
            },
            DomainActionSpec {
                action: "heights_set",
                target_tool: "terrain_heights_set",
            },
            DomainActionSpec {
                action: "layers_set",
                target_tool: "terrain_layers_set",
            },
        ],
    },
    DomainFacadeSpec {
        name: "animator",
        domain: "animator",
        description: "AnimatorController and AnimationClip authoring facade. Actions: controller_create, controller_inspect, controller_edit, clip_get, clip_set_curve.",
        actions: &[
            DomainActionSpec {
                action: "controller_create",
                target_tool: "animator_controller_create",
            },
            DomainActionSpec {
                action: "controller_inspect",
                target_tool: "animator_controller_inspect",
            },
            DomainActionSpec {
                action: "controller_edit",
                target_tool: "animator_controller_edit",
            },
            DomainActionSpec {
                action: "clip_get",
                target_tool: "animation_clip_get",
            },
            DomainActionSpec {
                action: "clip_set_curve",
                target_tool: "animation_clip_set_curve",
            },
        ],
    },
    DomainFacadeSpec {
        name: "audio",
        domain: "audio",
        description: "AudioSource and AudioImporter configuration facade. Actions: source_get, source_set, import_get, import_set.",
        actions: &[
            DomainActionSpec {
                action: "source_get",
                target_tool: "audio_source_get",
            },
            DomainActionSpec {
                action: "source_set",
                target_tool: "audio_source_set",
            },
            DomainActionSpec {
                action: "import_get",
                target_tool: "audio_import_get",
            },
            DomainActionSpec {
                action: "import_set",
                target_tool: "audio_import_set",
            },
        ],
    },
    DomainFacadeSpec {
        name: "physics",
        domain: "physics",
        description: "3D/2D Physics authoring and raycast facade. Actions: collider_configure, rigidbody_configure, material_create, settings_get, settings_set, raycast.",
        actions: &[
            DomainActionSpec {
                action: "collider_configure",
                target_tool: "collider_configure",
            },
            DomainActionSpec {
                action: "rigidbody_configure",
                target_tool: "rigidbody_configure",
            },
            DomainActionSpec {
                action: "material_create",
                target_tool: "physics_material_create",
            },
            DomainActionSpec {
                action: "settings_get",
                target_tool: "physics_settings_get",
            },
            DomainActionSpec {
                action: "settings_set",
                target_tool: "physics_settings_set",
            },
            DomainActionSpec {
                action: "raycast",
                target_tool: "scene_raycast",
            },
        ],
    },
    DomainFacadeSpec {
        name: "material",
        domain: "material",
        description: "Material and Shader inspection/authoring facade. Actions: create, get, set, shader_list, shader_properties.",
        actions: &[
            DomainActionSpec {
                action: "create",
                target_tool: "material_create",
            },
            DomainActionSpec {
                action: "get",
                target_tool: "material_get",
            },
            DomainActionSpec {
                action: "set",
                target_tool: "material_set",
            },
            DomainActionSpec {
                action: "shader_list",
                target_tool: "shader_list",
            },
            DomainActionSpec {
                action: "shader_properties",
                target_tool: "shader_properties_list",
            },
        ],
    },
    DomainFacadeSpec {
        name: "asset",
        domain: "asset",
        description: "AssetDatabase CRUD, importer, dependency, reference, and mesh/texture info facade. Actions: list, find, info, create, copy, move, delete, refresh, reimport, dependencies, references_find, property_get, property_set, importer_get, importer_set, mesh_info, texture_info.",
        actions: &[
            DomainActionSpec {
                action: "list",
                target_tool: "asset_list",
            },
            DomainActionSpec {
                action: "find",
                target_tool: "asset_find",
            },
            DomainActionSpec {
                action: "info",
                target_tool: "asset_info",
            },
            DomainActionSpec {
                action: "create",
                target_tool: "asset_create",
            },
            DomainActionSpec {
                action: "copy",
                target_tool: "asset_copy",
            },
            DomainActionSpec {
                action: "move",
                target_tool: "asset_move",
            },
            DomainActionSpec {
                action: "delete",
                target_tool: "asset_delete",
            },
            DomainActionSpec {
                action: "refresh",
                target_tool: "asset_refresh",
            },
            DomainActionSpec {
                action: "reimport",
                target_tool: "asset_reimport",
            },
            DomainActionSpec {
                action: "dependencies",
                target_tool: "asset_dependencies",
            },
            DomainActionSpec {
                action: "references_find",
                target_tool: "asset_references_find",
            },
            DomainActionSpec {
                action: "property_get",
                target_tool: "asset_property_get",
            },
            DomainActionSpec {
                action: "property_set",
                target_tool: "asset_property_set",
            },
            DomainActionSpec {
                action: "importer_get",
                target_tool: "importer_get",
            },
            DomainActionSpec {
                action: "importer_set",
                target_tool: "importer_set",
            },
            DomainActionSpec {
                action: "mesh_info",
                target_tool: "mesh_info",
            },
            DomainActionSpec {
                action: "texture_info",
                target_tool: "texture_info",
            },
        ],
    },
    DomainFacadeSpec {
        name: "sprite_2d",
        domain: "sprite_2d",
        description: "2D Sprite, SpriteAtlas, and Tilemap authoring facade. Actions: slice_set, atlas_create, atlas_configure, tilemap_create, tilemap_get, tilemap_set.",
        actions: &[
            DomainActionSpec {
                action: "slice_set",
                target_tool: "sprite_slice_set",
            },
            DomainActionSpec {
                action: "atlas_create",
                target_tool: "sprite_atlas_create",
            },
            DomainActionSpec {
                action: "atlas_configure",
                target_tool: "sprite_atlas_configure",
            },
            DomainActionSpec {
                action: "tilemap_create",
                target_tool: "tilemap_create",
            },
            DomainActionSpec {
                action: "tilemap_get",
                target_tool: "tilemap_get_tiles",
            },
            DomainActionSpec {
                action: "tilemap_set",
                target_tool: "tilemap_set_tiles",
            },
        ],
    },
    DomainFacadeSpec {
        name: "scriptable_object",
        domain: "scriptable_object",
        description: "ScriptableObject asset creation and serialized property facade. Actions: create, get, set.",
        actions: &[
            DomainActionSpec {
                action: "create",
                target_tool: "scriptable_object_create",
            },
            DomainActionSpec {
                action: "get",
                target_tool: "scriptable_object_get",
            },
            DomainActionSpec {
                action: "set",
                target_tool: "scriptable_object_set",
            },
        ],
    },
];

fn build_meta_tools() -> Vec<ToolDefinition> {
    vec![
        ToolDefinition {
            name: META_TOOL_SEARCH.to_string(),
            description: format!(
                "Searches domain facades and all {} underlying tools by keyword, name, or domain. Call with no args to list all domains.",
                all_tools().len()
            ),
            input_schema: json!({
                "type": "object",
                "properties": {
                    "query": {
                        "type": "string",
                        "description": "Search keywords or name fragment (case-insensitive)."
                    },
                    "domain": {
                        "type": "string",
                        "description": "Optional domain filter (e.g. navmesh, terrain, prefab, settings, asset, physics, material, audio, animator, sprite_2d)."
                    },
                    "limit": {
                        "type": "integer",
                        "minimum": 1,
                        "maximum": 50,
                        "default": 10,
                        "description": "Max tools to return."
                    }
                },
                "additionalProperties": false
            }),
        },
        ToolDefinition {
            name: META_TOOL_CALL.to_string(),
            description: "Invokes any registered tool by name (domain facade or underlying tool discovered via tool_search).".to_string(),
            input_schema: json!({
                "type": "object",
                "properties": {
                    "name": {
                        "type": "string",
                        "description": "Exact tool name."
                    },
                    "arguments": {
                        "type": "object",
                        "description": "Arguments for the target tool."
                    }
                },
                "required": ["name"],
                "additionalProperties": false
            }),
        },
    ]
}

fn build_domain_tools() -> Vec<ToolDefinition> {
    let mut out = Vec::with_capacity(2 + ACTION_FACADES.len());
    out.push(ToolDefinition {
        name: "settings".to_string(),
        description: "Unified Unity settings facade across project, tags_layers, build, quality, player, physics, render, and navmesh settings (action: 'get' | 'set').".to_string(),
        input_schema: json!({
            "type": "object",
            "properties": {
                "domain": {
                    "type": "string",
                    "enum": SETTINGS_DOMAINS,
                    "description": "Settings subsystem to read or update."
                },
                "action": {
                    "type": "string",
                    "enum": SETTINGS_ACTIONS,
                    "description": "Operation to perform ('get' or 'set')."
                },
                "params": {
                    "type": "object",
                    "description": "Action-specific arguments forwarded to the underlying settings tool. Use 'tool_search' for exact field schemas."
                },
                "wait": {
                    "type": "boolean",
                    "default": true,
                    "description": "Wait for compilation or domain reload to finish before executing."
                },
                "timeoutMs": {
                    "type": "integer",
                    "minimum": 100,
                    "maximum": 600000,
                    "default": DEFAULT_COMMAND_TIMEOUT_MS,
                    "description": "Maximum milliseconds to wait for command completion."
                }
            },
            "required": ["domain", "action"],
            "additionalProperties": false
        }),
    });

    out.push(ToolDefinition {
        name: "build".to_string(),
        description: "Standalone player build facade for desktop (macos .app, linux, windows) and mobile (ios, ios-sim, ios-xcode, android). Actions: list_targets, run.".to_string(),
        input_schema: json!({
            "type": "object",
            "properties": {
                "action": {
                    "type": "string",
                    "enum": BUILD_ACTIONS,
                    "description": "Build operation: 'list_targets' to inspect host availability or 'run' to build a standalone player."
                },
                "target": {
                    "type": "string",
                    "enum": BUILD_TARGETS,
                    "description": "Target platform for action 'run' (macos, linux, windows, ios, ios-sim, ios-xcode, android). Use 'ios-xcode' to export a portable Xcode project on any host OS."
                },
                "outputPath": {
                    "type": "string",
                    "description": "Optional output directory or package path (.app, .apk, .ipa, or directory). Defaults inside Library/Unbound/Builds/<target>."
                },
                "development": {
                    "type": "boolean",
                    "default": false,
                    "description": "Build a development/debug player (defines DEVELOPMENT_BUILD and DEBUG) instead of a release build."
                },
                "scenes": {
                    "type": "array",
                    "items": { "type": "string" },
                    "description": "Optional override list of project-relative scene paths (Assets/.../*.unity). Defaults to enabled EditorBuildSettings scenes."
                },
                "timeoutSeconds": {
                    "type": "integer",
                    "minimum": MIN_BUILD_TIMEOUT_SECONDS,
                    "maximum": MAX_BUILD_TIMEOUT_SECONDS,
                    "default": DEFAULT_BUILD_TIMEOUT_SECONDS,
                    "description": "Maximum build duration in seconds before terminating the build process."
                },
                "params": {
                    "type": "object",
                    "description": "Optional nested object holding action-specific fields (target, outputPath, development, scenes, timeoutSeconds)."
                },
                "wait": {
                    "type": "boolean",
                    "default": true,
                    "description": "Wait for compilation or domain reload to finish before executing."
                },
                "timeoutMs": {
                    "type": "integer",
                    "minimum": 100,
                    "maximum": 1800000,
                    "description": "Maximum milliseconds to wait for command completion."
                }
            },
            "required": ["action"],
            "additionalProperties": false
        }),
    });

    for spec in ACTION_FACADES {
        let action_names: Vec<&str> = spec.actions.iter().map(|a| a.action).collect();
        out.push(ToolDefinition {
            name: spec.name.to_string(),
            description: spec.description.to_string(),
            input_schema: json!({
                "type": "object",
                "properties": {
                    "action": {
                        "type": "string",
                        "enum": action_names,
                        "description": "Action to perform."
                    },
                    "params": {
                        "type": "object",
                        "description": "Action-specific arguments forwarded to the underlying tool. Use 'tool_search' for exact field schemas."
                    },
                    "wait": {
                        "type": "boolean",
                        "default": true,
                        "description": "Wait for compilation or domain reload to finish before executing."
                    },
                    "timeoutMs": {
                        "type": "integer",
                        "minimum": 100,
                        "maximum": 600000,
                        "default": DEFAULT_COMMAND_TIMEOUT_MS,
                        "description": "Maximum milliseconds to wait for command completion."
                    }
                },
                "required": ["action"],
                "additionalProperties": false
            }),
        });
    }

    out
}

fn compact_wait_options(def: &mut ToolDefinition) {
    if let Some(props) = def
        .input_schema
        .as_object_mut()
        .and_then(|s| s.get_mut("properties"))
        .and_then(Value::as_object_mut)
    {
        if let Some(wait) = props.get_mut("wait").and_then(Value::as_object_mut) {
            wait.insert(
                "description".to_string(),
                Value::String("Wait if busy.".to_string()),
            );
        }
        if let Some(timeout) = props.get_mut("timeoutMs").and_then(Value::as_object_mut) {
            timeout.insert(
                "description".to_string(),
                Value::String("Timeout in ms.".to_string()),
            );
        }
    }
}

fn build_compact_tools() -> Vec<ToolDefinition> {
    let underlying = all_tools();
    let mut out = Vec::with_capacity(EAGER_CORE_TOOL_NAMES.len() + 2);
    for &core_name in EAGER_CORE_TOOL_NAMES {
        let mut def = underlying
            .iter()
            .find(|t| t.name == core_name)
            .unwrap_or_else(|| panic!("eager core tool '{core_name}' missing from all_tools()"))
            .clone();
        compact_wait_options(&mut def);
        out.push(def);
    }
    out.extend(meta_tools().iter().cloned());
    out
}

fn build_full_tools() -> Vec<ToolDefinition> {
    let underlying = all_tools();
    let domains = domain_tools();
    let metas = meta_tools();
    let mut out = Vec::with_capacity(underlying.len() + domains.len() + metas.len());
    out.extend(underlying.iter().cloned());
    out.extend(domains.iter().cloned());
    out.extend(metas.iter().cloned());
    out
}

static META_TOOLS: OnceLock<Vec<ToolDefinition>> = OnceLock::new();
static DOMAIN_TOOLS: OnceLock<Vec<ToolDefinition>> = OnceLock::new();
static COMPACT_TOOLS: OnceLock<Vec<ToolDefinition>> = OnceLock::new();
static FULL_TOOLS: OnceLock<Vec<ToolDefinition>> = OnceLock::new();

pub fn meta_tools() -> &'static [ToolDefinition] {
    META_TOOLS.get_or_init(build_meta_tools).as_slice()
}

pub fn domain_tools() -> &'static [ToolDefinition] {
    DOMAIN_TOOLS.get_or_init(build_domain_tools).as_slice()
}

pub fn compact_tools() -> &'static [ToolDefinition] {
    COMPACT_TOOLS.get_or_init(build_compact_tools).as_slice()
}

pub fn full_tools() -> &'static [ToolDefinition] {
    FULL_TOOLS.get_or_init(build_full_tools).as_slice()
}

pub fn tools_for_mode(mode: McpToolsMode) -> &'static [ToolDefinition] {
    match mode {
        McpToolsMode::Compact => compact_tools(),
        McpToolsMode::Full => full_tools(),
    }
}

pub fn is_meta_tool(name: &str) -> bool {
    matches!(name, META_TOOL_SEARCH | META_TOOL_CALL)
}

pub fn is_domain_tool(name: &str) -> bool {
    matches!(name, "settings" | "build") || ACTION_FACADES.iter().any(|spec| spec.name == name)
}

pub fn is_registered_tool(name: &str) -> bool {
    is_meta_tool(name) || is_domain_tool(name) || is_known_tool(name)
}

/// Primary domain assignment for any domain facade or underlying tool.
pub fn tool_domain(name: &str) -> &'static str {
    if name == "settings" {
        return "settings";
    }
    if name == "build" {
        return "build";
    }
    if let Some(spec) = ACTION_FACADES.iter().find(|s| s.name == name) {
        return spec.domain;
    }
    match name {
        "session_status" | "session_close" | "play_enter" | "play_stop" | "play_pause"
        | "play_resume" | "play_step" | "runtime_stats" => "session",

        "scene_new" | "scene_open" | "scene_close" | "scene_set_active" | "scene_save"
        | "scene_save_as" | "scene_save_all" | "scene_hierarchy" | "scene_find"
        | "scene_validate" | "scene_dependencies" | "bounds_get" => "scene",

        "gameobject_create"
        | "gameobject_duplicate"
        | "gameobject_delete"
        | "gameobject_modify"
        | "transform_get"
        | "transform_set"
        | "component_add"
        | "component_remove"
        | "component_set_enabled"
        | "component_reorder"
        | "component_copy_values"
        | "property_get"
        | "property_set"
        | "light_configure"
        | "camera_configure" => "gameobject",

        "undo_begin_group" | "undo_end_group" | "undo" | "redo" | "undo_redo"
        | "undo_history_get" | "batch_execute" => "undo",

        "prefab_instantiate"
        | "prefab_overrides_get"
        | "prefab_override_apply"
        | "prefab_override_revert"
        | "prefab_create"
        | "prefab_unpack"
        | "prefab_edit_open"
        | "prefab_edit_save"
        | "prefab_edit_close" => "prefab",

        "asset_list"
        | "asset_find"
        | "asset_info"
        | "asset_create"
        | "asset_copy"
        | "asset_move"
        | "asset_delete"
        | "asset_property_get"
        | "asset_property_set"
        | "importer_get"
        | "importer_set"
        | "asset_refresh"
        | "asset_reimport"
        | "asset_dependencies"
        | "asset_references_find"
        | "mesh_info"
        | "texture_info"
        | "packages_list"
        | "asmdef_list"
        | "asmdef_create" => "asset",

        "project_settings_get"
        | "project_settings_set"
        | "tags_layers_get"
        | "tags_layers_set"
        | "build_settings_get"
        | "build_settings_set"
        | "quality_settings_get"
        | "quality_settings_set"
        | "player_settings_get"
        | "player_settings_set"
        | "render_settings_get"
        | "render_settings_set" => "settings",

        "editor_camera_get"
        | "editor_camera_set"
        | "editor_camera_focus"
        | "editor_selection_get"
        | "editor_selection_set"
        | "editor_tool_set"
        | "screenshot"
        | "input_mouse"
        | "input_key"
        | "input_text"
        | "wait_frames"
        | "wait_for"
        | "menu_list"
        | "menu_execute"
        | "editor_invoke"
        | "type_inspect" => "editor",

        "console_read" | "console_clear" | "scripts_compile" | "script_create" | "tests_run" => {
            "scripting"
        }

        "animation_clip_get"
        | "animation_clip_set_curve"
        | "animator_controller_create"
        | "animator_controller_inspect"
        | "animator_controller_edit" => "animator",

        "ui_create" | "rect_transform_get" | "rect_transform_set" => "ui",

        "sprite_slice_set"
        | "sprite_atlas_create"
        | "sprite_atlas_configure"
        | "tilemap_create"
        | "tilemap_set_tiles"
        | "tilemap_get_tiles" => "sprite_2d",

        "particle_system_get" | "particle_system_set" | "particle_system_preview" => "particles",

        "audio_source_get" | "audio_source_set" | "audio_import_get" | "audio_import_set" => {
            "audio"
        }

        "navmesh_bake"
        | "navmesh_clear"
        | "navmesh_settings_get"
        | "navmesh_settings_set"
        | "navmesh_query" => "navmesh",

        "scriptable_object_create" | "scriptable_object_get" | "scriptable_object_set" => {
            "scriptable_object"
        }

        "material_create"
        | "material_get"
        | "material_set"
        | "shader_list"
        | "shader_properties_list" => "material",

        "terrain_create" | "terrain_heights_get" | "terrain_heights_set" | "terrain_layers_set" => {
            "terrain"
        }

        "collider_configure"
        | "rigidbody_configure"
        | "physics_material_create"
        | "physics_settings_get"
        | "physics_settings_set"
        | "scene_raycast" => "physics",

        _ => "other",
    }
}

fn tool_matches_domain_filter(name: &str, primary_domain: &str, filter: &str) -> bool {
    if primary_domain == filter {
        return true;
    }
    if filter == "settings"
        && matches!(
            name,
            "physics_settings_get"
                | "physics_settings_set"
                | "navmesh_settings_get"
                | "navmesh_settings_set"
        )
    {
        return true;
    }
    false
}

fn resolve_settings_target(domain: &str, action: &str) -> Result<&'static str, String> {
    let target = match (domain, action) {
        ("project", "get") => "project_settings_get",
        ("project", "set") => "project_settings_set",
        ("tags_layers", "get") => "tags_layers_get",
        ("tags_layers", "set") => "tags_layers_set",
        ("build", "get") => "build_settings_get",
        ("build", "set") => "build_settings_set",
        ("quality", "get") => "quality_settings_get",
        ("quality", "set") => "quality_settings_set",
        ("player", "get") => "player_settings_get",
        ("player", "set") => "player_settings_set",
        ("physics", "get") => "physics_settings_get",
        ("physics", "set") => "physics_settings_set",
        ("render", "get") => "render_settings_get",
        ("render", "set") => "render_settings_set",
        ("navmesh", "get") => "navmesh_settings_get",
        ("navmesh", "set") => "navmesh_settings_set",
        _ => {
            if !SETTINGS_DOMAINS.contains(&domain) {
                return Err(format!(
                    "Invalid settings domain '{domain}'. Allowed domains: {}",
                    SETTINGS_DOMAINS.join(", ")
                ));
            }
            return Err(format!(
                "Invalid settings action '{action}'. Allowed actions: {}",
                SETTINGS_ACTIONS.join(", ")
            ));
        }
    };
    Ok(target)
}

fn extract_forwarded_params(
    tool_name: &str,
    obj: &Map<String, Value>,
    allowed_top_level: &[&str],
) -> Result<Value, String> {
    let unexpected: Vec<&str> = obj
        .keys()
        .map(String::as_str)
        .filter(|k| !allowed_top_level.contains(k))
        .collect();
    if !unexpected.is_empty() {
        return Err(format!(
            "Unknown top-level parameter(s) [{}] for domain tool '{tool_name}'; pass action-specific arguments inside 'params'.",
            unexpected.join(", ")
        ));
    }

    let mut forwarded = match obj.get("params") {
        None | Some(Value::Null) => Map::new(),
        Some(Value::Object(map)) => map.clone(),
        Some(_) => {
            return Err(format!(
                "Parameter 'params' for domain tool '{tool_name}' must be a JSON object."
            ));
        }
    };

    let validate_wait = |val: &Value| -> Result<Option<bool>, String> {
        match val {
            Value::Null => Ok(None),
            Value::Bool(b) => Ok(Some(*b)),
            _ => Err(format!(
                "Parameter 'wait' for domain tool '{tool_name}' must be a boolean."
            )),
        }
    };
    let validate_timeout = |val: &Value| -> Result<Option<u64>, String> {
        match val {
            Value::Null => Ok(None),
            other => {
                let ms = other.as_u64().ok_or_else(|| {
                    format!(
                        "Parameter 'timeoutMs' for domain tool '{tool_name}' must be an integer between 100 and 600000."
                    )
                })?;
                if !(100..=600_000).contains(&ms) {
                    return Err(format!(
                        "Parameter 'timeoutMs' for domain tool '{tool_name}' must be between 100 and 600000."
                    ));
                }
                Ok(Some(ms))
            }
        }
    };

    if let Some(val) = forwarded.get("wait").cloned() {
        match validate_wait(&val)? {
            Some(b) => {
                forwarded.insert("wait".to_string(), Value::Bool(b));
            }
            None => {
                forwarded.remove("wait");
            }
        }
    }
    if let Some(val) = obj.get("wait")
        && let Some(b) = validate_wait(val)?
    {
        forwarded.insert("wait".to_string(), Value::Bool(b));
    }

    if let Some(val) = forwarded.get("timeoutMs").cloned() {
        match validate_timeout(&val)? {
            Some(ms) => {
                forwarded.insert("timeoutMs".to_string(), Value::Number(ms.into()));
            }
            None => {
                forwarded.remove("timeoutMs");
            }
        }
    }
    if let Some(val) = obj.get("timeoutMs")
        && let Some(ms) = validate_timeout(val)?
    {
        forwarded.insert("timeoutMs".to_string(), Value::Number(ms.into()));
    }

    Ok(Value::Object(forwarded))
}

fn resolve_build_domain_call(obj: &Map<String, Value>) -> Result<(&'static str, Value), String> {
    const TOP_KEYS: &[&str] = &[
        "action",
        "target",
        "outputPath",
        "development",
        "scenes",
        "timeoutSeconds",
        "params",
        "wait",
        "timeoutMs",
    ];
    const PARAM_KEYS: &[&str] = &[
        "target",
        "outputPath",
        "development",
        "scenes",
        "timeoutSeconds",
        "wait",
        "timeoutMs",
    ];

    let unexpected_top: Vec<&str> = obj
        .keys()
        .map(String::as_str)
        .filter(|k| !TOP_KEYS.contains(k))
        .collect();
    if !unexpected_top.is_empty() {
        return Err(format!(
            "Unknown parameter(s) [{}] for domain tool 'build'. Allowed parameters: {}",
            unexpected_top.join(", "),
            TOP_KEYS.join(", ")
        ));
    }

    let action = obj.get("action").and_then(Value::as_str).ok_or_else(|| {
        format!(
            "Domain tool 'build' requires string 'action'. Allowed actions: {}",
            BUILD_ACTIONS.join(", ")
        )
    })?;
    if !BUILD_ACTIONS.contains(&action) {
        return Err(format!(
            "Invalid action '{action}' for domain tool 'build'. Allowed actions: {}",
            BUILD_ACTIONS.join(", ")
        ));
    }

    let mut merged = Map::new();
    match obj.get("params") {
        None | Some(Value::Null) => {}
        Some(Value::Object(map)) => {
            let unexpected_param: Vec<&str> = map
                .keys()
                .map(String::as_str)
                .filter(|k| !PARAM_KEYS.contains(k))
                .collect();
            if !unexpected_param.is_empty() {
                return Err(format!(
                    "Unknown parameter(s) [{}] inside 'params' for domain tool 'build'.",
                    unexpected_param.join(", ")
                ));
            }
            for (k, v) in map {
                if !v.is_null() {
                    merged.insert(k.clone(), v.clone());
                }
            }
        }
        Some(_) => {
            return Err("Parameter 'params' for domain tool 'build' must be a JSON object.".into());
        }
    }

    // Top-level fields take precedence over nested `params`.
    for key in PARAM_KEYS {
        if let Some(val) = obj.get(*key) {
            if val.is_null() {
                merged.remove(*key);
            } else {
                merged.insert((*key).to_string(), val.clone());
            }
        }
    }

    if let Some(wait) = merged.get("wait")
        && !wait.is_boolean()
    {
        return Err("Parameter 'wait' for domain tool 'build' must be a boolean.".into());
    }
    if let Some(timeout_ms) = merged.get("timeoutMs") {
        let ms = timeout_ms.as_u64().ok_or_else(|| {
            "Parameter 'timeoutMs' for domain tool 'build' must be an integer between 100 and 1800000."
                .to_string()
        })?;
        if !(100..=1_800_000).contains(&ms) {
            return Err(
                "Parameter 'timeoutMs' for domain tool 'build' must be between 100 and 1800000."
                    .into(),
            );
        }
    }

    if action == "list_targets" {
        for run_only in [
            "target",
            "outputPath",
            "development",
            "scenes",
            "timeoutSeconds",
        ] {
            if merged.contains_key(run_only) {
                return Err(format!(
                    "Parameter '{run_only}' is only valid for build action 'run', not 'list_targets'."
                ));
            }
        }
    } else {
        // action == "run"
        let target = merged
            .get("target")
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .ok_or_else(|| {
                format!(
                    "build action 'run' requires string 'target'. Allowed targets: {}",
                    BUILD_TARGETS.join(", ")
                )
            })?
            .to_ascii_lowercase();
        if !BUILD_TARGETS.contains(&target.as_str()) {
            return Err(format!(
                "Invalid build target '{target}'. Allowed targets: {}",
                BUILD_TARGETS.join(", ")
            ));
        }
        merged.insert("target".to_string(), Value::String(target));

        if let Some(out) = merged.get("outputPath")
            && !out.is_string()
        {
            return Err("Parameter 'outputPath' for build action 'run' must be a string.".into());
        }
        if let Some(dev) = merged.get("development")
            && !dev.is_boolean()
        {
            return Err("Parameter 'development' for build action 'run' must be a boolean.".into());
        }
        if let Some(scenes) = merged.get("scenes") {
            let arr = scenes.as_array().ok_or_else(|| {
                "Parameter 'scenes' for build action 'run' must be an array of strings.".to_string()
            })?;
            for item in arr {
                let s = item.as_str().map(str::trim).unwrap_or("");
                if s.is_empty() {
                    return Err(
                        "Each entry in 'scenes' for build action 'run' must be a non-empty string."
                            .into(),
                    );
                }
            }
        }
        if let Some(secs) = merged.get("timeoutSeconds") {
            let val = secs.as_u64().ok_or_else(|| {
                format!(
                    "Parameter 'timeoutSeconds' for build action 'run' must be an integer between {MIN_BUILD_TIMEOUT_SECONDS} and {MAX_BUILD_TIMEOUT_SECONDS}."
                )
            })?;
            if !(MIN_BUILD_TIMEOUT_SECONDS..=MAX_BUILD_TIMEOUT_SECONDS).contains(&val) {
                return Err(format!(
                    "Parameter 'timeoutSeconds' for build action 'run' must be between {MIN_BUILD_TIMEOUT_SECONDS} and {MAX_BUILD_TIMEOUT_SECONDS}."
                ));
            }
        }
    }

    merged.insert("action".to_string(), Value::String(action.to_string()));
    Ok(("build", Value::Object(merged)))
}

/// Translates a domain-consolidated action tool invocation into its exact underlying
/// `EditSession` tool name and forwarded JSON arguments object.
pub fn resolve_domain_call(name: &str, arguments: Value) -> Result<(&'static str, Value), String> {
    let obj = match arguments {
        Value::Object(map) => map,
        Value::Null => Map::new(),
        _ => {
            return Err(format!(
                "Domain tool '{name}' requires a JSON object arguments payload."
            ));
        }
    };

    if name == "settings" {
        let domain = obj.get("domain").and_then(Value::as_str).ok_or_else(|| {
            format!(
                "Domain tool 'settings' requires string 'domain'. Allowed domains: {}",
                SETTINGS_DOMAINS.join(", ")
            )
        })?;
        let action = obj.get("action").and_then(Value::as_str).ok_or_else(|| {
            format!(
                "Domain tool 'settings' requires string 'action'. Allowed actions: {}",
                SETTINGS_ACTIONS.join(", ")
            )
        })?;
        let target = resolve_settings_target(domain, action)?;
        let forwarded = extract_forwarded_params(
            "settings",
            &obj,
            &["domain", "action", "params", "wait", "timeoutMs"],
        )?;
        return Ok((target, forwarded));
    }

    if name == "build" {
        return resolve_build_domain_call(&obj);
    }

    let spec = ACTION_FACADES
        .iter()
        .find(|s| s.name == name)
        .ok_or_else(|| format!("Unknown domain tool: {name}"))?;

    let allowed_actions: Vec<&str> = spec.actions.iter().map(|a| a.action).collect();
    let action = obj.get("action").and_then(Value::as_str).ok_or_else(|| {
        format!(
            "Domain tool '{name}' requires string 'action'. Allowed actions: {}",
            allowed_actions.join(", ")
        )
    })?;

    let target = spec
        .actions
        .iter()
        .find(|a| a.action == action)
        .map(|a| a.target_tool)
        .ok_or_else(|| {
            format!(
                "Invalid action '{action}' for domain tool '{name}'. Allowed actions: {}",
                allowed_actions.join(", ")
            )
        })?;

    let forwarded =
        extract_forwarded_params(name, &obj, &["action", "params", "wait", "timeoutMs"])?;
    Ok((target, forwarded))
}

#[derive(Debug)]
pub struct BatchTranslateError {
    pub code: &'static str,
    pub message: String,
    pub index: usize,
    pub tool: String,
}

/// Rewrites any domain-consolidated operations inside `batch_execute`'s `operations` array
/// into their underlying `EditSession` tool names before forwarding to managed code.
///
/// Validates up front so invalid domain actions fail cleanly with zero partial mutations.
pub fn translate_batch_execute_arguments(
    mut arguments: Value,
) -> Result<Value, BatchTranslateError> {
    let Some(ops) = arguments
        .as_object_mut()
        .and_then(|o| o.get_mut("operations"))
        .and_then(Value::as_array_mut)
    else {
        return Ok(arguments);
    };

    for (i, item) in ops.iter_mut().enumerate() {
        let Some(item_obj) = item.as_object_mut() else {
            continue;
        };
        let Some(op_tool) = item_obj
            .get("tool")
            .and_then(Value::as_str)
            .map(str::to_string)
        else {
            continue;
        };

        if op_tool == "batch_execute" {
            return Err(BatchTranslateError {
                code: "recursive_batch",
                message: format!(
                    "Operation at index {i} cannot invoke 'batch_execute' recursively."
                ),
                index: i,
                tool: op_tool,
            });
        }

        if is_meta_tool(&op_tool) || op_tool == "build" {
            return Err(BatchTranslateError {
                code: "disallowed_in_batch",
                message: format!(
                    "Tool '{op_tool}' at index {i} cannot be executed inside 'batch_execute'. Invoke '{op_tool}' directly."
                ),
                index: i,
                tool: op_tool,
            });
        }

        if is_domain_tool(&op_tool) {
            let raw_args = item_obj
                .get("arguments")
                .cloned()
                .unwrap_or_else(|| Value::Object(Map::new()));
            if !raw_args.is_object() && !raw_args.is_null() {
                return Err(BatchTranslateError {
                    code: "invalid_argument",
                    message: format!(
                        "Operation at index {i} ('{op_tool}') has non-object 'arguments'."
                    ),
                    index: i,
                    tool: op_tool,
                });
            }
            let (resolved_tool, resolved_args) =
                resolve_domain_call(&op_tool, raw_args).map_err(|msg| BatchTranslateError {
                    code: "invalid_argument",
                    message: format!("Operation at index {i} ('{op_tool}'): {msg}"),
                    index: i,
                    tool: op_tool.clone(),
                })?;
            item_obj.insert("tool".to_string(), Value::String(resolved_tool.to_string()));
            item_obj.insert("arguments".to_string(), resolved_args);
        }
    }

    Ok(arguments)
}

fn tokenize(text: &str) -> Vec<String> {
    text.split(|c: char| !c.is_ascii_alphanumeric())
        .filter(|s| !s.is_empty())
        .map(|s| s.to_ascii_lowercase())
        .collect()
}

fn domain_keywords(domain_id: &str) -> &'static [&'static str] {
    DOMAINS
        .iter()
        .find(|d| d.id == domain_id)
        .map(|d| d.keywords)
        .unwrap_or(&[])
}

fn score_tool(
    def: &ToolDefinition,
    domain: &str,
    is_facade: bool,
    raw_query_lower: &str,
    query_tokens: &[String],
) -> i32 {
    let name_lower = def.name.to_ascii_lowercase();
    let desc_lower = def.description.to_ascii_lowercase();
    let name_parts = tokenize(&name_lower);
    let domain_parts = tokenize(domain);
    let keywords = domain_keywords(domain);

    let mut score = 0i32;

    if !raw_query_lower.is_empty() {
        if name_lower == raw_query_lower {
            score += 1000;
        } else if name_lower.starts_with(raw_query_lower) {
            score += 300;
        } else if name_lower.contains(raw_query_lower) {
            score += 150;
        }
        if domain == raw_query_lower {
            score += 220;
            if is_facade {
                score += 180;
            }
        }
    }

    let mut matched_tokens = 0usize;
    for tok in query_tokens {
        let mut tok_score = 0i32;
        if name_parts.iter().any(|p| p == tok) {
            tok_score = tok_score.max(120);
        } else if name_lower.contains(tok.as_str()) {
            tok_score = tok_score.max(85);
        }

        if domain_parts.iter().any(|p| p == tok) {
            tok_score = tok_score.max(100);
        } else if domain.contains(tok.as_str()) {
            tok_score = tok_score.max(70);
        }

        let desc_match = desc_lower.contains(tok.as_str());
        if desc_match {
            tok_score = tok_score.max(55);
        }

        if keywords
            .iter()
            .any(|kw| *kw == tok.as_str() || kw.contains(tok.as_str()))
        {
            tok_score = tok_score.max(25);
        }

        if desc_match && tok_score > 55 {
            tok_score += 25;
        }

        if tok_score > 0 {
            matched_tokens += 1;
            score += tok_score;
        }
    }

    if !query_tokens.is_empty() {
        if matched_tokens == 0 {
            return 0;
        }
        if matched_tokens == query_tokens.len() {
            score += 120;
        }
    }

    if is_facade && score > 0 {
        score += 40;
    }

    score
}

/// Executes the immediate `tool_search(query?, domain?, limit?)` discovery tool.
pub fn search_tools(arguments: &Value) -> Result<Value, String> {
    let obj = match arguments {
        Value::Object(map) => map,
        Value::Null => {
            return Ok(build_domain_directory());
        }
        _ => return Err("tool_search arguments must be a JSON object.".to_string()),
    };

    let unexpected: Vec<&str> = obj
        .keys()
        .map(String::as_str)
        .filter(|k| !matches!(*k, "query" | "domain" | "limit"))
        .collect();
    if !unexpected.is_empty() {
        return Err(format!(
            "Unknown parameter(s) [{}] for 'tool_search'. Allowed parameters: query, domain, limit.",
            unexpected.join(", ")
        ));
    }

    let query = match obj.get("query") {
        None | Some(Value::Null) => None,
        Some(Value::String(s)) => {
            let trimmed = s.trim();
            if trimmed.is_empty() {
                None
            } else {
                Some(trimmed.to_string())
            }
        }
        Some(_) => return Err("Parameter 'query' must be a string.".to_string()),
    };

    let domain_filter = match obj.get("domain") {
        None | Some(Value::Null) => None,
        Some(Value::String(s)) => {
            let trimmed = s.trim().to_ascii_lowercase();
            if trimmed.is_empty() {
                None
            } else {
                Some(trimmed)
            }
        }
        Some(_) => return Err("Parameter 'domain' must be a string.".to_string()),
    };

    let limit = match obj.get("limit") {
        None | Some(Value::Null) => 10usize,
        Some(val) => {
            let n = val.as_u64().ok_or_else(|| {
                "Parameter 'limit' must be an integer between 1 and 50.".to_string()
            })?;
            if !(1..=50).contains(&n) {
                return Err("Parameter 'limit' must be between 1 and 50.".to_string());
            }
            n as usize
        }
    };

    if query.is_none() && domain_filter.is_none() {
        return Ok(build_domain_directory());
    }

    let raw_query_lower = query
        .as_deref()
        .map(|s| s.to_ascii_lowercase())
        .unwrap_or_default();
    let query_tokens = tokenize(&raw_query_lower);

    let mut scored: Vec<(i32, bool, &'static str, &ToolDefinition)> = Vec::new();

    for def in domain_tools() {
        let dom = tool_domain(&def.name);
        if let Some(filter) = domain_filter.as_deref()
            && !tool_matches_domain_filter(&def.name, dom, filter)
        {
            continue;
        }
        let score = if query.is_none() {
            500
        } else {
            score_tool(def, dom, true, &raw_query_lower, &query_tokens)
        };
        if score > 0 {
            scored.push((score, true, dom, def));
        }
    }

    for def in all_tools() {
        let dom = tool_domain(&def.name);
        if let Some(filter) = domain_filter.as_deref()
            && !tool_matches_domain_filter(&def.name, dom, filter)
        {
            continue;
        }
        let score = if query.is_none() {
            100
        } else {
            score_tool(def, dom, false, &raw_query_lower, &query_tokens)
        };
        if score > 0 {
            scored.push((score, false, dom, def));
        }
    }

    scored.sort_by(|a, b| {
        b.0.cmp(&a.0)
            .then_with(|| b.1.cmp(&a.1))
            .then_with(|| a.3.name.cmp(&b.3.name))
    });

    let total_matches = scored.len();
    let returned_tools: Vec<Value> = scored
        .into_iter()
        .take(limit)
        .map(|(_, is_facade, dom, def)| {
            json!({
                "name": def.name,
                "domain": dom,
                "kind": if is_facade { "domain" } else { "tool" },
                "description": def.description,
                "inputSchema": def.input_schema,
            })
        })
        .collect();

    let mut result = json!({
        "mode": "search",
        "query": query,
        "domain": domain_filter,
        "totalMatches": total_matches,
        "returned": returned_tools.len(),
        "tools": returned_tools,
    });

    if total_matches == 0
        && domain_filter.is_some()
        && let Some(obj) = result.as_object_mut()
    {
        let available: Vec<&str> = DOMAINS.iter().map(|d| d.id).collect();
        obj.insert("availableDomains".to_string(), json!(available));
    }

    Ok(result)
}

fn build_domain_directory() -> Value {
    let underlying = all_tools();
    let facades = domain_tools();
    let mut domains_out = Vec::with_capacity(DOMAINS.len());

    for info in DOMAINS {
        let mut names: Vec<&str> = Vec::new();
        if let Some(facade_name) = info.domain_tool {
            names.push(facade_name);
        }
        let mut underlying_count = 0usize;
        for def in underlying {
            if tool_domain(&def.name) == info.id {
                names.push(&def.name);
                underlying_count += 1;
            }
        }
        domains_out.push(json!({
            "domain": info.id,
            "summary": info.summary,
            "domainTool": info.domain_tool,
            "toolCount": names.len(),
            "underlyingCount": underlying_count,
            "tools": names,
        }));
    }

    json!({
        "mode": "directory",
        "totalUnderlyingTools": underlying.len(),
        "totalDomainTools": facades.len(),
        "domains": domains_out,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::HashSet;

    #[test]
    fn compact_vs_full_payload_size_and_counts() {
        let compact = compact_tools();
        let full = full_tools();

        assert_eq!(compact.len(), 17, "expected 15 core + 2 meta tools");
        assert!(compact.len() <= 18);
        assert!(
            !compact.iter().any(|t| t.name == "build"),
            "build must live under Progressive Discovery, not eager compact tools/list"
        );
        assert!(full.len() >= 148 + 12 + 2);
        assert_eq!(full.len(), 162);

        let compact_json = serde_json::to_string(&json!({ "tools": compact })).unwrap();
        let full_json = serde_json::to_string(&json!({ "tools": full })).unwrap();

        assert!(
            compact_json.len() <= 14_336,
            "compact tools/list JSON must be <= 14 KB, got {} bytes",
            compact_json.len()
        );
        assert!(
            full_json.len() >= 100_000,
            "full tools/list JSON expected >= 100 KB, got {} bytes",
            full_json.len()
        );
        let ratio = full_json.len() as f64 / compact_json.len() as f64;
        assert!(
            ratio >= 8.0,
            "expected >8x context savings (compact={} bytes, full={} bytes, ratio={ratio:.2}x)",
            compact_json.len(),
            full_json.len()
        );
    }

    #[test]
    fn every_tool_has_valid_domain_and_unique_name() {
        let mut seen = HashSet::new();
        for def in full_tools() {
            assert!(
                seen.insert(def.name.as_str()),
                "duplicate tool {}",
                def.name
            );
            let schema = def.input_schema.as_object().expect("schema object");
            assert_eq!(schema.get("type").and_then(Value::as_str), Some("object"));
            assert_eq!(
                schema.get("additionalProperties").and_then(Value::as_bool),
                Some(false),
                "tool {} must set additionalProperties=false",
                def.name
            );
        }

        let valid_domains: HashSet<&str> = DOMAINS.iter().map(|d| d.id).collect();
        for def in all_tools() {
            let dom = tool_domain(&def.name);
            assert!(
                valid_domains.contains(dom),
                "underlying tool '{}' mapped to unknown domain '{dom}'",
                def.name
            );
        }
        for def in domain_tools() {
            let dom = tool_domain(&def.name);
            assert!(
                valid_domains.contains(dom),
                "domain tool '{}' mapped to unknown domain '{dom}'",
                def.name
            );
        }
    }

    #[test]
    fn every_domain_action_maps_to_known_underlying_tool() {
        for &d in SETTINGS_DOMAINS {
            for &a in SETTINGS_ACTIONS {
                let target = resolve_settings_target(d, a).unwrap();
                assert!(
                    is_known_tool(target),
                    "settings({d}, {a}) mapped to unknown tool '{target}'"
                );
            }
        }
        for spec in ACTION_FACADES {
            for action in spec.actions {
                assert!(
                    is_known_tool(action.target_tool),
                    "{}({}) mapped to unknown tool '{}'",
                    spec.name,
                    action.action,
                    action.target_tool
                );
            }
        }
    }

    #[test]
    fn domain_resolution_forwards_params_and_validates_errors() {
        let (tool, args) = resolve_domain_call(
            "settings",
            json!({
                "domain": "tags_layers",
                "action": "set",
                "params": { "addTags": ["Enemy"] },
                "wait": false,
                "timeoutMs": 5000
            }),
        )
        .unwrap();
        assert_eq!(tool, "tags_layers_set");
        assert_eq!(args["addTags"][0], "Enemy");
        assert_eq!(args["wait"], false);
        assert_eq!(args["timeoutMs"], 5000);

        let (tool, args) = resolve_domain_call(
            "navmesh",
            json!({ "action": "bake", "params": { "agentRadius": 0.4 } }),
        )
        .unwrap();
        assert_eq!(tool, "navmesh_bake");
        assert_eq!(args["agentRadius"], 0.4);

        let err = resolve_domain_call("navmesh", json!({ "action": "bogus" })).unwrap_err();
        assert!(err.contains("bake") && err.contains("query"), "err={err}");

        let err = resolve_domain_call("settings", json!({ "domain": "nope", "action": "get" }))
            .unwrap_err();
        assert!(
            err.contains("project") && err.contains("navmesh"),
            "err={err}"
        );

        let err = resolve_domain_call("terrain", json!({ "action": "create", "width": 100 }))
            .unwrap_err();
        assert!(err.contains("width") && err.contains("params"), "err={err}");

        // wait/timeoutMs validation, null handling, and top-level precedence over params.
        let (_, args_override) = resolve_domain_call(
            "navmesh",
            json!({
                "action": "bake",
                "params": { "wait": null, "timeoutMs": 1200 },
                "wait": false,
                "timeoutMs": 5000
            }),
        )
        .unwrap();
        assert_eq!(args_override["wait"], false);
        assert_eq!(args_override["timeoutMs"], 5000);

        let (_, args_null) = resolve_domain_call(
            "navmesh",
            json!({
                "action": "bake",
                "params": { "wait": null, "timeoutMs": null },
                "wait": null,
                "timeoutMs": null
            }),
        )
        .unwrap();
        assert!(args_null.get("wait").is_none());
        assert!(args_null.get("timeoutMs").is_none());

        assert!(
            resolve_domain_call("navmesh", json!({ "action": "bake", "wait": "false" }))
                .unwrap_err()
                .contains("wait")
        );
        assert!(
            resolve_domain_call("navmesh", json!({ "action": "bake", "timeoutMs": "5000" }))
                .unwrap_err()
                .contains("timeoutMs")
        );
        assert!(
            resolve_domain_call("navmesh", json!({ "action": "bake", "timeoutMs": -10 }))
                .unwrap_err()
                .contains("timeoutMs")
        );
        assert!(
            resolve_domain_call("navmesh", json!({ "action": "bake", "timeoutMs": 0 }))
                .unwrap_err()
                .contains("timeoutMs")
        );
        assert!(
            resolve_domain_call("navmesh", json!({ "action": "bake", "timeoutMs": 600_001 }))
                .unwrap_err()
                .contains("timeoutMs")
        );
    }

    #[test]
    fn tool_search_directory_and_keyword_ranking() {
        let dir = search_tools(&json!({})).unwrap();
        assert_eq!(dir["mode"], "directory");
        assert_eq!(dir["totalUnderlyingTools"], 148);
        assert_eq!(dir["totalDomainTools"], 12);
        let domains = dir["domains"].as_array().unwrap();
        assert_eq!(domains.len(), DOMAINS.len());
        let sum_underlying: u64 = domains
            .iter()
            .map(|d| d["underlyingCount"].as_u64().unwrap())
            .sum();
        assert_eq!(sum_underlying, 148);

        for query in ["navmesh", "terrain", "prefab", "settings", "build"] {
            let res = search_tools(&json!({ "query": query })).unwrap();
            assert_eq!(res["mode"], "search");
            let tools = res["tools"].as_array().unwrap();
            assert!(!tools.is_empty(), "empty results for query '{query}'");
            assert_eq!(
                tools[0]["name"], query,
                "expected domain facade '{query}' ranked first, got {:?}",
                tools[0]["name"]
            );
            assert!(tools[0].get("inputSchema").is_some());
            assert!(tools[0].get("domain").is_some());
            assert!(tools[0].get("description").is_some());
        }

        let by_domain = search_tools(&json!({ "domain": "terrain", "limit": 20 })).unwrap();
        let names: Vec<&str> = by_domain["tools"]
            .as_array()
            .unwrap()
            .iter()
            .map(|t| t["name"].as_str().unwrap())
            .collect();
        assert!(names.contains(&"terrain"));
        assert!(names.contains(&"terrain_create"));
        assert!(names.contains(&"terrain_heights_get"));

        // Description matches must outrank generic domain keywords so specific tools stay in top results.
        for kw in ["skybox", "fog"] {
            let res = search_tools(&json!({ "query": kw })).unwrap();
            let names: Vec<&str> = res["tools"]
                .as_array()
                .unwrap()
                .iter()
                .map(|t| t["name"].as_str().unwrap())
                .collect();
            let get_pos = names
                .iter()
                .position(|n| *n == "render_settings_get")
                .unwrap_or_else(|| panic!("render_settings_get missing for '{kw}': {names:?}"));
            let set_pos = names
                .iter()
                .position(|n| *n == "render_settings_set")
                .unwrap_or_else(|| panic!("render_settings_set missing for '{kw}': {names:?}"));
            assert!(
                get_pos < 4 && set_pos < 4,
                "expected render_settings_get/set in top 4 for '{kw}', got {names:?}"
            );
        }

        let grav = search_tools(&json!({ "query": "gravity" })).unwrap();
        let grav_names: Vec<&str> = grav["tools"]
            .as_array()
            .unwrap()
            .iter()
            .map(|t| t["name"].as_str().unwrap())
            .collect();
        let ps_get = grav_names
            .iter()
            .position(|n| *n == "physics_settings_get")
            .unwrap();
        let ps_set = grav_names
            .iter()
            .position(|n| *n == "physics_settings_set")
            .unwrap();
        assert!(
            ps_get < 4 && ps_set < 4,
            "expected physics_settings_get/set in top 4 for 'gravity', got {grav_names:?}"
        );

        // Edge cases: null args, unknown domain, invalid limit, unknown parameter.
        assert_eq!(search_tools(&Value::Null).unwrap()["mode"], "directory");
        let unknown_dom = search_tools(&json!({ "domain": "nonexistent" })).unwrap();
        assert_eq!(unknown_dom["totalMatches"], 0);
        assert!(
            unknown_dom["availableDomains"]
                .as_array()
                .unwrap()
                .iter()
                .any(|d| d == "navmesh")
        );
        assert!(search_tools(&json!({ "limit": 0 })).is_err());
        assert!(search_tools(&json!({ "limit": 51 })).is_err());
        assert!(search_tools(&json!({ "limit": "10" })).is_err());
        assert!(search_tools(&json!({ "category": "navmesh" })).is_err());
    }

    #[test]
    fn batch_execute_translates_domain_tools_and_rejects_meta_tools() {
        let translated = translate_batch_execute_arguments(json!({
            "undoGroupName": "Build Level",
            "operations": [
                { "tool": "gameobject_create", "arguments": { "name": "Floor" } },
                {
                    "tool": "material",
                    "arguments": {
                        "action": "create",
                        "params": { "path": "Assets/Mat.mat", "targetId": "$0.id" }
                    }
                },
                {
                    "tool": "settings",
                    "arguments": {
                        "domain": "render",
                        "action": "get"
                    }
                }
            ]
        }))
        .unwrap();

        let ops = translated["operations"].as_array().unwrap();
        assert_eq!(ops[0]["tool"], "gameobject_create");
        assert_eq!(ops[1]["tool"], "material_create");
        assert_eq!(ops[1]["arguments"]["path"], "Assets/Mat.mat");
        assert_eq!(ops[1]["arguments"]["targetId"], "$0.id");
        assert_eq!(ops[2]["tool"], "render_settings_get");

        let meta_err = translate_batch_execute_arguments(json!({
            "operations": [
                { "tool": "tool_call", "arguments": { "name": "shader_list" } }
            ]
        }))
        .unwrap_err();
        assert_eq!(meta_err.code, "disallowed_in_batch");
        assert_eq!(meta_err.index, 0);

        let search_err = translate_batch_execute_arguments(json!({
            "operations": [
                { "tool": "tool_search", "arguments": {} }
            ]
        }))
        .unwrap_err();
        assert_eq!(search_err.code, "disallowed_in_batch");
        assert_eq!(search_err.index, 0);

        // Recursive batch_execute at index 0 must fail before index 1's disallowed meta-tool.
        let rec_err = translate_batch_execute_arguments(json!({
            "operations": [
                { "tool": "batch_execute", "arguments": { "operations": [] } },
                { "tool": "tool_call", "arguments": { "name": "shader_list" } }
            ]
        }))
        .unwrap_err();
        assert_eq!(rec_err.code, "recursive_batch");
        assert_eq!(rec_err.index, 0);

        let bad_action = translate_batch_execute_arguments(json!({
            "operations": [
                { "tool": "prefab", "arguments": { "action": "unknown_op" } }
            ]
        }))
        .unwrap_err();
        assert_eq!(bad_action.code, "invalid_argument");
        assert_eq!(bad_action.index, 0);
        assert!(bad_action.message.contains("instantiate"));

        let build_in_batch = translate_batch_execute_arguments(json!({
            "operations": [
                { "tool": "build", "arguments": { "action": "list_targets" } }
            ]
        }))
        .unwrap_err();
        assert_eq!(build_in_batch.code, "disallowed_in_batch");
        assert_eq!(build_in_batch.index, 0);
    }

    #[test]
    fn build_domain_tool_discovery_schema_and_validation() {
        // Must NOT be in eager compact tools/list, and MUST be discoverable via tool_search(query="build").
        assert!(!compact_tools().iter().any(|t| t.name == "build"));
        assert!(domain_tools().iter().any(|t| t.name == "build"));
        assert!(is_domain_tool("build"));
        assert!(is_registered_tool("build"));
        assert_eq!(tool_domain("build"), "build");

        let res = search_tools(&json!({ "query": "build" })).unwrap();
        let tools = res["tools"].as_array().unwrap();
        assert!(!tools.is_empty());
        assert_eq!(tools[0]["name"], "build");
        assert_eq!(tools[0]["kind"], "domain");
        assert_eq!(tools[0]["domain"], "build");
        let schema = tools[0]["inputSchema"].as_object().unwrap();
        assert_eq!(
            schema.get("additionalProperties").and_then(Value::as_bool),
            Some(false)
        );
        let actions = schema["properties"]["action"]["enum"].as_array().unwrap();
        assert!(actions.contains(&json!("list_targets")));
        assert!(actions.contains(&json!("run")));

        // list_targets resolves cleanly and rejects run-only fields.
        let (tool, args) =
            resolve_domain_call("build", json!({ "action": "list_targets" })).unwrap();
        assert_eq!(tool, "build");
        assert_eq!(args["action"], "list_targets");
        assert!(
            resolve_domain_call(
                "build",
                json!({ "action": "list_targets", "target": "macos" })
            )
            .is_err()
        );

        // run accepts top-level args AND nested params (with top-level taking precedence).
        let (tool, args) = resolve_domain_call(
            "build",
            json!({
                "action": "run",
                "target": "macOS",
                "outputPath": "/tmp/out",
                "development": true,
                "scenes": ["Assets/Main.unity"],
                "timeoutSeconds": 120
            }),
        )
        .unwrap();
        assert_eq!(tool, "build");
        assert_eq!(args["action"], "run");
        assert_eq!(args["target"], "macos");
        assert_eq!(args["outputPath"], "/tmp/out");
        assert_eq!(args["development"], true);
        assert_eq!(args["scenes"][0], "Assets/Main.unity");
        assert_eq!(args["timeoutSeconds"], 120);

        let (tool, args) = resolve_domain_call(
            "build",
            json!({
                "action": "run",
                "params": { "target": "linux", "development": false },
                "target": "macos"
            }),
        )
        .unwrap();
        assert_eq!(tool, "build");
        assert_eq!(args["target"], "macos");
        assert_eq!(args["development"], false);

        let (tool, args) = resolve_domain_call(
            "build",
            json!({
                "action": "run",
                "target": "ios-xcode",
                "outputPath": "/tmp/out-xcode"
            }),
        )
        .unwrap();
        assert_eq!(tool, "build");
        assert_eq!(args["target"], "ios-xcode");
        assert_eq!(args["outputPath"], "/tmp/out-xcode");

        // Validation errors.
        assert!(resolve_domain_call("build", json!({ "action": "run" })).is_err());
        assert!(
            resolve_domain_call("build", json!({ "action": "run", "target": "webgl" })).is_err()
        );
        assert!(
            resolve_domain_call(
                "build",
                json!({ "action": "run", "target": "macos", "timeoutSeconds": 1 })
            )
            .is_err()
        );
        assert!(
            resolve_domain_call(
                "build",
                json!({ "action": "run", "target": "macos", "timeoutSeconds": 9999 })
            )
            .is_err()
        );
        assert!(resolve_domain_call("build", json!({ "action": "unknown" })).is_err());
        assert!(
            resolve_domain_call("build", json!({ "action": "list_targets", "bogus": 1 })).is_err()
        );
    }

    #[test]
    fn mcp_tools_mode_parsing() {
        assert_eq!(McpToolsMode::default(), McpToolsMode::Compact);
        assert_eq!(
            McpToolsMode::parse("compact").unwrap(),
            McpToolsMode::Compact
        );
        assert_eq!(McpToolsMode::parse(" FULL ").unwrap(), McpToolsMode::Full);
        assert!(McpToolsMode::parse("minimal").is_err());

        assert_eq!(
            McpToolsMode::resolve(None, None).unwrap(),
            McpToolsMode::Compact
        );
        assert_eq!(
            McpToolsMode::resolve(None, Some("")).unwrap(),
            McpToolsMode::Compact
        );
        assert_eq!(
            McpToolsMode::resolve(None, Some("full")).unwrap(),
            McpToolsMode::Full
        );
        assert_eq!(
            McpToolsMode::resolve(Some("compact"), Some("full")).unwrap(),
            McpToolsMode::Compact
        );
        assert!(McpToolsMode::resolve(None, Some("bogus")).is_err());
        assert!(McpToolsMode::resolve(Some("bogus"), Some("full")).is_err());
    }
}
