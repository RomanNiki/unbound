//! Persistent Rust-side Editor state that survives `Edit <-> Play` transitions and
//! CoreCLR domain reloads without losing dock layout, theme, selection, or UI caches.

use crate::{
    imgui_stream::GuiStreamSnapshot,
    theme::{Theme, ThemePreset},
};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use std::{
    collections::{BTreeMap, HashMap, HashSet, VecDeque},
    sync::Arc,
    time::Instant,
};
use unbound_mcp::{ConsoleCounts, ConsoleEntry, StatusSnapshot};
use unbound_runtime::editor_gui_ubi1::{
    NativeAssetPreviewInfo, NativeAudioPlaybackState, NativeAudioWaveform, NativeImporterData,
    NativeShaderInfo,
};

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum EditorTool {
    View,
    #[default]
    Move,
    Rotate,
    Scale,
    Rect,
    Transform,
}

impl EditorTool {
    pub const fn as_mcp_str(self) -> &'static str {
        match self {
            Self::View => "view",
            Self::Move => "move",
            Self::Rotate => "rotate",
            Self::Scale => "scale",
            Self::Rect => "rect",
            Self::Transform => "transform",
        }
    }

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::View => "View (Q)",
            Self::Move => "Move (W)",
            Self::Rotate => "Rotate (E)",
            Self::Scale => "Scale (R)",
            Self::Rect => "Rect (T)",
            Self::Transform => "Transform (Y)",
        }
    }

    pub fn from_mcp_str(s: &str) -> Self {
        match s.trim().to_ascii_lowercase().as_str() {
            "view" | "hand" => Self::View,
            "move" | "translate" => Self::Move,
            "rotate" => Self::Rotate,
            "scale" => Self::Scale,
            "rect" => Self::Rect,
            "transform" => Self::Transform,
            _ => Self::Move,
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum PivotMode {
    #[default]
    Pivot,
    Center,
}

impl PivotMode {
    pub const fn as_mcp_str(self) -> &'static str {
        match self {
            Self::Pivot => "pivot",
            Self::Center => "center",
        }
    }

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::Pivot => "Pivot",
            Self::Center => "Center",
        }
    }

    pub const fn toggle(self) -> Self {
        match self {
            Self::Pivot => Self::Center,
            Self::Center => Self::Pivot,
        }
    }

    pub fn from_mcp_str(s: &str) -> Self {
        match s.trim().to_ascii_lowercase().as_str() {
            "center" => Self::Center,
            _ => Self::Pivot,
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum PivotSpace {
    #[default]
    Local,
    Global,
}

impl PivotSpace {
    pub const fn as_mcp_str(self) -> &'static str {
        match self {
            Self::Local => "local",
            Self::Global => "global",
        }
    }

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::Local => "Local",
            Self::Global => "Global",
        }
    }

    pub const fn toggle(self) -> Self {
        match self {
            Self::Local => Self::Global,
            Self::Global => Self::Local,
        }
    }

    pub fn from_mcp_str(s: &str) -> Self {
        match s.trim().to_ascii_lowercase().as_str() {
            "global" | "world" => Self::Global,
            _ => Self::Local,
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum SceneShadingMode {
    #[default]
    Shaded,
    Wireframe,
    ShadedWireframe,
}

impl SceneShadingMode {
    pub const fn as_int(self) -> i32 {
        match self {
            Self::Shaded => 0,
            Self::Wireframe => 1,
            Self::ShadedWireframe => 2,
        }
    }

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::Shaded => "Shaded",
            Self::Wireframe => "Wireframe",
            Self::ShadedWireframe => "Shaded Wireframe",
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum GameAspect {
    #[default]
    Free,
    Aspect16x9,
    Aspect16x10,
    Portrait9x16,
    FullHd1920x1080,
    Hd1280x720,
}

impl GameAspect {
    pub const ALL: [GameAspect; 6] = [
        Self::Free,
        Self::Aspect16x9,
        Self::Aspect16x10,
        Self::Portrait9x16,
        Self::FullHd1920x1080,
        Self::Hd1280x720,
    ];

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::Free => "Free Aspect",
            Self::Aspect16x9 => "16:9",
            Self::Aspect16x10 => "16:10",
            Self::Portrait9x16 => "9:16",
            Self::FullHd1920x1080 => "1920x1080",
            Self::Hd1280x720 => "1280x720",
        }
    }

    pub const fn ratio(self) -> Option<f32> {
        match self {
            Self::Free => None,
            Self::Aspect16x9 | Self::FullHd1920x1080 | Self::Hd1280x720 => Some(16.0 / 9.0),
            Self::Aspect16x10 => Some(16.0 / 10.0),
            Self::Portrait9x16 => Some(9.0 / 16.0),
        }
    }

    /// Fixed render target resolution when the Game View preset names an explicit pixel size
    /// (independent of OS HiDPI scale factor); `None` for free or aspect-only presets.
    pub const fn fixed_resolution(self) -> Option<(u32, u32)> {
        match self {
            Self::FullHd1920x1080 => Some((1920, 1080)),
            Self::Hd1280x720 => Some((1280, 720)),
            _ => None,
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum OverlayDockEdge {
    #[default]
    Left,
    Top,
    Right,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct SceneOverlaysState {
    pub visible: bool,
    pub tools_open: bool,
    pub tools_collapsed: bool,
    pub tools_dock: OverlayDockEdge,
    pub grid_open: bool,
    pub grid_collapsed: bool,
    pub orientation_open: bool,
}

impl Default for SceneOverlaysState {
    fn default() -> Self {
        Self {
            visible: true,
            tools_open: true,
            tools_collapsed: false,
            tools_dock: OverlayDockEdge::Left,
            grid_open: true,
            grid_collapsed: true,
            orientation_open: true,
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct CustomGameAspectPreset {
    pub label: String,
    pub is_fixed_resolution: bool,
    pub width: u32,
    pub height: u32,
}

impl CustomGameAspectPreset {
    pub fn display_name(&self) -> String {
        if self.label.trim().is_empty() {
            if self.is_fixed_resolution {
                format!("{}x{}", self.width, self.height)
            } else {
                format!("{}:{}", self.width, self.height)
            }
        } else {
            self.label.clone()
        }
    }

    pub fn ratio(&self) -> Option<f32> {
        if self.width == 0 || self.height == 0 {
            None
        } else {
            Some(self.width as f32 / self.height as f32)
        }
    }

    pub fn fixed_resolution(&self) -> Option<(u32, u32)> {
        if self.is_fixed_resolution && self.width >= 64 && self.height >= 64 {
            Some((self.width.min(7680), self.height.min(4320)))
        } else {
            None
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum GamePlayFocusMode {
    #[default]
    PlayFocused,
    PlayMaximized,
    PlayUnfocused,
}

impl GamePlayFocusMode {
    pub const ALL: [GamePlayFocusMode; 3] =
        [Self::PlayFocused, Self::PlayMaximized, Self::PlayUnfocused];

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::PlayFocused => "Play Focused",
            Self::PlayMaximized => "Play Maximized",
            Self::PlayUnfocused => "Play Unfocused",
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum ProjectBrowserLayout {
    #[default]
    TwoColumn,
    OneColumn,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum ProjectSearchScope {
    #[default]
    All,
    Assets,
    Packages,
    CurrentFolder,
}

impl ProjectSearchScope {
    pub const ALL: [ProjectSearchScope; 4] =
        [Self::All, Self::Assets, Self::Packages, Self::CurrentFolder];

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::All => "In All",
            Self::Assets => "In Assets",
            Self::Packages => "In Packages",
            Self::CurrentFolder => "In Current Folder",
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum ActiveViewportKind {
    #[default]
    Scene,
    Game,
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum ProjectSettingsSection {
    #[default]
    TagsAndLayers,
    Physics,
    Physics2D,
    Quality,
    Player,
    Graphics,
    Time,
    Audio,
    Memory,
    Navigation,
    Input,
    VersionControl,
    Vfx,
    ScriptExecutionOrder,
    Editor,
    Theme,
}

impl ProjectSettingsSection {
    pub const ALL: [Self; 16] = [
        Self::Audio,
        Self::Editor,
        Self::Graphics,
        Self::Input,
        Self::Memory,
        Self::Navigation,
        Self::Physics,
        Self::Physics2D,
        Self::Player,
        Self::Quality,
        Self::ScriptExecutionOrder,
        Self::TagsAndLayers,
        Self::Time,
        Self::VersionControl,
        Self::Vfx,
        Self::Theme,
    ];

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::Memory => "Memory",
            Self::Input => "Input Manager",
            Self::VersionControl => "Version Control",
            Self::Vfx => "VFX",
            Self::Navigation => "Navigation",
            Self::TagsAndLayers => "Tags and Layers",
            Self::Physics => "Physics",
            Self::Physics2D => "Physics 2D",
            Self::Quality => "Quality",
            Self::Player => "Player",
            Self::Graphics => "Graphics",
            Self::Time => "Time",
            Self::Audio => "Audio",
            Self::ScriptExecutionOrder => "Script Execution Order",
            Self::Editor => "Editor",
            Self::Theme => "Theme Preferences",
        }
    }
}

#[derive(Clone, Debug, Default)]
pub struct ComponentSummary {
    pub id: String,
    pub type_name: String,
    pub short_name: String,
    pub enabled: Option<bool>,
}

#[derive(Clone, Debug, Default)]
pub struct GameObjectNode {
    pub id: String,
    pub instance_id: i64,
    pub name: String,
    pub path: String,
    pub active_self: bool,
    pub active_in_hierarchy: bool,
    pub tag: String,
    pub layer: i32,
    pub is_static: bool,
    pub is_prefab_instance: bool,
    pub is_prefab_root: bool,
    pub is_prefab_variant: bool,
    pub is_added_gameobject_override: bool,
    pub is_prefab_asset_missing: bool,
    pub prefab_asset_path: Option<String>,
    pub has_prefab_overrides: bool,
    pub is_hidden_in_scene: bool,
    pub is_hidden_by_parent: bool,
    pub has_hidden_descendants: bool,
    pub is_picking_disabled: bool,
    pub is_picking_disabled_by_parent: bool,
    pub has_picking_disabled_descendants: bool,
    pub components: Vec<ComponentSummary>,
    pub children: Vec<GameObjectNode>,
}

#[derive(Clone, Debug, Default)]
pub struct SceneTree {
    pub name: String,
    pub path: String,
    pub is_loaded: bool,
    pub is_dirty: bool,
    pub is_active: bool,
    pub is_stage_isolated: bool,
    pub visibility_enabled: bool,
    pub picking_enabled: bool,
    pub roots: Vec<GameObjectNode>,
}

#[derive(Clone, Debug, Default)]
pub struct TransformData {
    pub go_id: String,
    pub local_position: [f32; 3],
    pub local_euler_angles: [f32; 3],
    pub local_scale: [f32; 3],
    pub world_position: [f32; 3],
    pub world_euler_angles: [f32; 3],
    pub pos_mixed: u8,
    pub rot_mixed: u8,
    pub scale_mixed: u8,
    pub static_flags_and: u32,
    pub static_flags_or: u32,
    pub primary_local_file_id: i64,
    pub primary_instance_id: i32,
    pub icon_preset_id: i32,
}

#[derive(Clone, Debug, Default)]
pub struct ComponentPropMeta {
    pub target_count: u32,
    pub primary_instance_id: i32,
    pub primary_local_file_id: i64,
    pub is_debug_mode: bool,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct ComponentCatalogItem {
    pub menu_path: String,
    pub category: String,
    pub display_name: String,
    pub type_name: String,
    pub full_name: String,
    pub is_script: bool,
    pub order: i32,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct SceneReferenceMatch {
    pub id: String,
    pub name: String,
    pub path: String,
    pub component_name: String,
    pub property_path: String,
}

#[derive(Clone, Debug)]
pub enum PendingChildrenConfirm {
    Layer {
        go_ids: Vec<String>,
        layer: i32,
        layer_name: String,
    },
    StaticFlags {
        go_ids: Vec<String>,
        set_mask: u32,
        clear_mask: u32,
        label: String,
    },
}

#[derive(Clone, Debug, Default)]
pub struct SerializedProp {
    pub property_path: String,
    pub name: String,
    pub property_type: String,
    pub type_name: String,
    pub is_array: bool,
    pub has_multiple_different_values: bool,
    pub is_hidden_in_inspector: bool,
    pub is_flags_enum: bool,
    pub is_serialize_reference: bool,
    pub is_read_only: bool,
    pub is_delayed: bool,
    pub headers: Vec<String>,
    pub space_height: Option<f32>,
    pub tooltip: Option<String>,
    pub range: Option<(f32, f32)>,
    pub min_value: Option<f32>,
    pub text_area: Option<(i32, i32)>,
    pub color_usage: Option<(bool, bool)>,
    pub formerly_serialized_as: Option<String>,
    pub managed_ref_base_type: Option<String>,
    pub managed_ref_current_type: Option<String>,
    pub inspector_name: Option<String>,
    pub value: Value,
}

#[derive(Clone, Debug, Default)]
pub struct PrefabOverrideEntry {
    pub target_id: String,
    pub target_name: String,
    pub property_path: String,
    pub value: String,
    pub asset_value: String,
    pub kind: String,
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub enum PrefabStageExitAction {
    CloseBack,
    NavigateTo(u32),
    OpenPrefab {
        asset_path: String,
        opened_from_instance_id: Option<String>,
        mode: u8,
    },
    PlayEnter,
}

#[derive(Clone, Debug, Default)]
pub struct PrefabOverridesData {
    pub go_id: String,
    pub prefab_asset_path: String,
    pub total_count: usize,
    pub entries: Vec<PrefabOverrideEntry>,
    pub overridden_paths: HashSet<String>,
}

#[derive(Clone, Debug, Default)]
pub struct AssetEntry {
    pub path: String,
    pub name: String,
    pub guid: String,
    pub asset_type: String,
    pub short_type: String,
    pub is_folder: bool,
    pub has_sub_assets: bool,
    pub parent_folder: String,
    pub labels: Vec<String>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct SubAssetEntry {
    pub name: String,
    pub type_name: String,
    pub short_type: String,
    pub instance_id: i32,
    pub local_file_id: i64,
    pub object_id: String,
    pub asset_path: String,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct DynamicMenuItem {
    pub path: String,
    pub display_label: String,
    pub priority: i32,
    pub enabled: bool,
    pub checked: bool,
    pub is_builtin: bool,
    pub shortcut_modifiers: u8,
    pub shortcut_key: u16,
    pub shortcut_display: String,
}

/// Reusable zero-allocation status bar snapshot for active background tasks
/// (asset prewarm/import, script compilation, async shaders, player build).
#[derive(Clone, Debug, Default)]
pub struct StatusBackgroundProgress {
    pub active: bool,
    pub determinate: bool,
    pub fraction: f32,
    pub pending_shaders: usize,
    pub prewarm_active: bool,
    pub prewarm_completed: usize,
    pub prewarm_total: usize,
    pub build_active: bool,
    pub phase_busy: bool,
    pub task_label: String,
    pub detail_label: String,
}

#[derive(Clone, Debug, Default)]
pub struct CustomWindowEntry {
    pub window_id: String,
    pub type_name: String,
    pub title: String,
    pub stream: GuiStreamSnapshot,
    pub last_size: (f32, f32),
}

#[derive(Clone, Debug)]
pub enum PickerTarget {
    Component(String),
    MultiComponent(Vec<String>),
    Asset(String),
    Inspector {
        go_id: String,
        comp_id: String,
        extra_instance_ids: Vec<i32>,
    },
    Window(String),
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum ObjectPickerTab {
    #[default]
    Assets,
    Scene,
}

#[derive(Clone, Debug)]
pub struct ObjectPickerState {
    pub target: PickerTarget,
    pub property_path: String,
    pub expected_type: String,
    pub search: String,
    pub active_tab: ObjectPickerTab,
    pub query_id: u64,
    pub results: Vec<AssetEntry>,
}

#[derive(Clone, Copy, Debug, Default)]
pub struct RuntimeStatsData {
    pub draw_calls: u32,
    pub batches: u32,
    pub set_pass_calls: u32,
    pub triangles: u64,
    pub vertices: u64,
    pub managed_heap_mb: f64,
    pub fps: f32,
    pub frame_time_ms: f32,
    pub delta_time_ms: f32,
    pub frame_count: u32,
    pub gc_gen0: u32,
    pub gc_gen1: u32,
    pub gc_gen2: u32,
    pub game_object_count: u32,
    pub active_camera_count: u32,
    pub active_audio_source_count: u32,
    pub playing_audio_source_count: u32,
    pub rigidbody_count: u32,
    pub rigidbody2d_count: u32,
    pub screen_width: u32,
    pub screen_height: u32,
    pub cpu_scripts_ms: f32,
    pub cpu_physics_ms: f32,
    pub cpu_rendering_ms: f32,
    pub cpu_animation_ms: f32,
    pub cpu_audio_ms: f32,
    pub cpu_ui_ms: f32,
    pub cpu_wait_ms: f32,
    pub gc_alloc_bytes_frame: u64,
    pub native_memory_mb: f64,
    pub gc_reserved_mb: f64,
}

#[derive(Clone, Debug, Default)]
pub struct ProfilerSample {
    pub detailed: bool,
    pub render_passes: u32,
    pub shadow_passes: u32,
    pub bodies: u32,
    pub bodies_2d: u32,
    pub active_sources: u32,
    pub playing_sources: u32,
    pub collections: [u32; 3],
    pub objects: u32,
    pub cameras: u32,
    pub frame_count: u32,
    pub fps: f32,
    pub frame_ms: f32,
    pub ui_ms: f32,
    pub scripts_ms: f32,
    pub physics_ms: f32,
    pub rendering_ms: f32,
    pub animation_ms: f32,
    pub audio_ms: f32,
    pub canvas_ui_ms: f32,
    pub wait_ms: f32,
    pub render_thread_ms: f32,
    pub draw_calls: u32,
    pub batches: u32,
    pub set_pass_calls: u32,
    pub triangles: u64,
    pub vertices: u64,
    pub memory_mb: f32,
    pub native_memory_mb: f32,
    pub gc_reserved_mb: f32,
    pub gc_alloc_bytes: u64,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NavMeshAreaEntry {
    pub index: i32,
    pub name: String,
    pub cost: f32,
    pub builtin: bool,
}

#[derive(Clone, Debug, PartialEq)]
pub struct NavMeshStateData {
    pub loaded: bool,
    pub has_data: bool,
    pub tile_count: u32,
    pub polygon_count: u32,
    pub vertex_count: u32,
    pub triangle_count: u32,
    pub source_count: u32,
    pub agent_radius: f32,
    pub agent_height: f32,
    pub agent_slope: f32,
    pub agent_climb: f32,
    pub show_overlay: bool,
    pub static_only: bool,
    /// `0 = RenderMeshes`, `1 = PhysicsColliders`.
    pub collect_geometry: u8,
    /// `0 = Bake`, `1 = Object`, `2 = Areas`.
    pub active_tab: u8,
    pub areas: Vec<NavMeshAreaEntry>,
}

impl Default for NavMeshStateData {
    fn default() -> Self {
        Self {
            loaded: false,
            has_data: false,
            tile_count: 0,
            polygon_count: 0,
            vertex_count: 0,
            triangle_count: 0,
            source_count: 0,
            agent_radius: 0.5,
            agent_height: 2.0,
            agent_slope: 45.0,
            agent_climb: 0.4,
            show_overlay: false,
            static_only: false,
            collect_geometry: 0,
            active_tab: 0,
            areas: vec![
                NavMeshAreaEntry {
                    index: 0,
                    name: "Walkable".into(),
                    cost: 1.0,
                    builtin: true,
                },
                NavMeshAreaEntry {
                    index: 1,
                    name: "Not Walkable".into(),
                    cost: 1.0,
                    builtin: true,
                },
                NavMeshAreaEntry {
                    index: 2,
                    name: "Jump".into(),
                    cost: 2.0,
                    builtin: true,
                },
            ],
        }
    }
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct BakedLightmapEntry {
    pub index: u32,
    pub width: u32,
    pub height: u32,
    pub has_color: bool,
    pub has_dir: bool,
    pub has_shadow_mask: bool,
}

#[derive(Clone, Debug, PartialEq)]
pub struct LightingStateData {
    pub loaded: bool,
    /// `0 = Scene`, `1 = Environment`, `2 = Baked Lightmaps`.
    pub active_tab: u8,
    pub has_settings_asset: bool,
    pub baked_gi: bool,
    pub realtime_gi: bool,
    pub lightmaps_mode: String,
    pub lightmap_max_size: i32,
    pub lightmap_resolution: f32,
    pub max_bounces: i32,
    pub ambient_occlusion: bool,
    pub is_baking: bool,
    pub lightmap_count: u32,
    pub light_probe_count: u32,
    pub last_bake_ms: f64,
    pub lightmaps: Vec<BakedLightmapEntry>,
}

impl Default for LightingStateData {
    fn default() -> Self {
        Self {
            loaded: false,
            active_tab: 1,
            has_settings_asset: false,
            baked_gi: true,
            realtime_gi: false,
            lightmaps_mode: "CombinedDirectional".into(),
            lightmap_max_size: 1024,
            lightmap_resolution: 40.0,
            max_bounces: 2,
            ambient_occlusion: false,
            is_baking: false,
            lightmap_count: 0,
            light_probe_count: 0,
            last_bake_ms: 0.0,
            lightmaps: Vec::new(),
        }
    }
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct LightExplorerLightRow {
    pub go_id: String,
    pub comp_id: String,
    pub go_name: String,
    pub go_path: String,
    pub active: bool,
    pub enabled: bool,
    pub layer: i32,
    pub is_static: bool,
    pub light_type: String,
    pub light_mode: String,
    pub color: [f32; 4],
    pub intensity: f32,
    pub range: f32,
    pub shadows: String,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct LightExplorerProbeRow {
    pub go_id: String,
    pub comp_id: String,
    pub go_name: String,
    pub go_path: String,
    pub active: bool,
    pub enabled: bool,
    pub mode: String,
    pub resolution: i32,
    pub intensity: f32,
    pub box_projection: bool,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct LightExplorerLightProbeRow {
    pub go_id: String,
    pub comp_id: String,
    pub go_name: String,
    pub go_path: String,
    pub active: bool,
    pub enabled: bool,
    pub probe_count: u32,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct LightExplorerEmissiveRow {
    pub go_id: String,
    pub comp_id: String,
    pub go_name: String,
    pub go_path: String,
    pub material_name: String,
    pub emission_color: [f32; 4],
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct LightExplorerData {
    pub loaded: bool,
    pub lights: Vec<LightExplorerLightRow>,
    pub reflection_probes: Vec<LightExplorerProbeRow>,
    pub light_probes: Vec<LightExplorerLightProbeRow>,
    pub emissives: Vec<LightExplorerEmissiveRow>,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct LiveAudioMixerGroup {
    pub name: String,
    pub path: String,
    pub group_id: String,
    pub handle: u64,
    pub volume_db: f32,
    pub pitch: f32,
    pub muted: bool,
    pub solo: bool,
    pub bypass_effects: bool,
    pub peak_left: f32,
    pub peak_right: f32,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct LiveAudioMixerSnapshot {
    pub name: String,
    pub active: bool,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct LiveAudioMixerAsset {
    pub name: String,
    pub path: String,
    pub groups: Vec<LiveAudioMixerGroup>,
    pub snapshots: Vec<LiveAudioMixerSnapshot>,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct LiveAudioSourceRow {
    pub go_id: String,
    pub comp_id: String,
    pub go_name: String,
    pub go_path: String,
    pub clip_name: String,
    pub enabled: bool,
    pub volume: f32,
    pub pitch: f32,
    pub mute: bool,
    pub looping: bool,
    pub is_playing: bool,
    pub mixer_group: String,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct AudioMixerStateData {
    pub loaded: bool,
    pub master_volume_db: f32,
    pub master_paused: bool,
    pub master_peak_left: f32,
    pub master_peak_right: f32,
    pub selected_mixer_idx: usize,
    pub mixers: Vec<LiveAudioMixerAsset>,
    pub sources: Vec<LiveAudioSourceRow>,
}

/// Bitflags for Scene View Physics Debugger wireframe overlay (matches `EditModeView.PhysicsDebugFlags`).
pub const PHYSICS_DEBUG_STATIC: u32 = 1 << 0;
pub const PHYSICS_DEBUG_DYNAMIC: u32 = 1 << 1;
pub const PHYSICS_DEBUG_KINEMATIC: u32 = 1 << 2;
pub const PHYSICS_DEBUG_TRIGGERS: u32 = 1 << 3;
pub const PHYSICS_DEBUG_SLEEPING: u32 = 1 << 4;
pub const PHYSICS_DEBUG_2D: u32 = 1 << 5;

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct PhysicsDebugStatsData {
    pub loaded: bool,
    pub rigidbodies_3d: u32,
    pub awake_3d: u32,
    pub sleeping_3d: u32,
    pub kinematic_3d: u32,
    pub static_colliders_3d: u32,
    pub dynamic_colliders_3d: u32,
    pub triggers_3d: u32,
    pub contacts_3d: u32,
    pub rigidbodies_2d: u32,
    pub awake_2d: u32,
    pub sleeping_2d: u32,
    pub kinematic_2d: u32,
    pub static_colliders_2d: u32,
    pub dynamic_colliders_2d: u32,
    pub triggers_2d: u32,
    pub overlay_flags: u32,
    /// `0 = Info & Visualization`, `1 = Layer Collision Matrix`.
    pub active_tab: u8,
    pub matrix_is_2d: bool,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct OcclusionVolumeRow {
    pub go_id: String,
    pub name: String,
    pub kind: String,
    pub open: bool,
    pub size: [f32; 3],
}

#[derive(Clone, Debug, PartialEq)]
pub struct OcclusionStateData {
    pub loaded: bool,
    /// `0 = Object`, `1 = Bake`, `2 = Visualization`.
    pub active_tab: u8,
    pub smallest_occluder: f32,
    pub smallest_hole: f32,
    pub backface_threshold: f32,
    pub occluder_static_count: u32,
    pub occludee_static_count: u32,
    pub occlusion_area_count: u32,
    pub occlusion_portal_count: u32,
    pub baked_cell_count: u32,
    pub has_baked_data: bool,
    pub data_size_kb: u32,
    pub show_visualization: bool,
    pub show_camera_volumes: bool,
    pub show_visibility_lines: bool,
    pub show_portals: bool,
    pub object_filter: u8,
    pub volumes: Vec<OcclusionVolumeRow>,
}

impl Default for OcclusionStateData {
    fn default() -> Self {
        Self {
            loaded: false,
            active_tab: 1,
            smallest_occluder: 5.0,
            smallest_hole: 0.25,
            backface_threshold: 100.0,
            occluder_static_count: 0,
            occludee_static_count: 0,
            occlusion_area_count: 0,
            occlusion_portal_count: 0,
            baked_cell_count: 0,
            has_baked_data: false,
            data_size_kb: 0,
            show_visualization: false,
            show_camera_volumes: true,
            show_visibility_lines: false,
            show_portals: true,
            object_filter: 0,
            volumes: Vec::new(),
        }
    }
}

#[derive(Clone, Debug)]
pub struct AudioMixerGroup {
    pub name: String,
    pub volume_db: f32,
    pub muted: bool,
    pub solo: bool,
    pub pitch: f32,
}

#[derive(Clone, Debug)]
pub struct LiveDragUndoState {
    pub key: String,
    pub label: String,
    pub undo_group_open: bool,
    pub last_preview_sent: Instant,
    /// Latest un-flushed (or unsaved asset) typed command to commit if the drag ends via
    /// pointer-up outside the widget rather than `DragChange::stopped`.
    pub pending_abandon_cmd: Option<crate::bridge::NativeGuiCommand>,
    /// Optional paired command (e.g. stretched `RectTransform` `m_SizeDelta` alongside
    /// `m_AnchoredPosition`) flushed inside the same Undo group on drag end/abandon.
    pub pending_abandon_pair: Option<(String, crate::bridge::NativeGuiCommand)>,
    pub refresh: crate::bridge::RefreshFlags,
}

/// Live GPU Bottom Preview Pane state for the Inspector (Textures, Materials, Models/Prefabs, Audio).
#[derive(Clone, Debug)]
pub struct AssetPreviewState {
    pub expanded: bool,
    pub height: f32,
    pub asset_path: String,
    pub info: NativeAssetPreviewInfo,
    pub egui_texture_id: Option<egui::TextureId>,
    /// `0 = RGBA (checkerboard)`, `1 = RGB`, `2 = R`, `3 = G`, `4 = B`, `5 = A`.
    pub channel_mask: u8,
    pub mip_level: u32,
    pub orbit_yaw: f32,
    pub orbit_pitch: f32,
    pub zoom: f32,
    /// `0 = Sphere`, `1 = Cube`, `2 = Cylinder`, `3 = Torus`.
    pub primitive_shape: i32,
    pub light_enabled: bool,
    pub wireframe: bool,
    pub dirty: bool,
    pub last_requested_size: (u32, u32),
    pub audio_waveform: Option<NativeAudioWaveform>,
    pub audio_playback: NativeAudioPlaybackState,
    pub last_audio_poll: Instant,
}

impl Default for AssetPreviewState {
    fn default() -> Self {
        Self {
            expanded: true,
            height: 220.0,
            asset_path: String::new(),
            info: NativeAssetPreviewInfo::default(),
            egui_texture_id: None,
            channel_mask: 0,
            mip_level: 0,
            orbit_yaw: -35.0,
            orbit_pitch: 20.0,
            zoom: 1.0,
            primitive_shape: 0,
            light_enabled: true,
            wireframe: false,
            dirty: false,
            last_requested_size: (256, 256),
            audio_waveform: None,
            audio_playback: NativeAudioPlaybackState::default(),
            last_audio_poll: Instant::now(),
        }
    }
}

impl AssetPreviewState {
    pub const MIN_HEIGHT: f32 = 96.0;
    pub const MAX_HEIGHT: f32 = 520.0;

    pub fn set_height_clamped(&mut self, height: f32) {
        self.height = height.clamp(Self::MIN_HEIGHT, Self::MAX_HEIGHT);
    }

    pub fn reset_view(&mut self) {
        self.orbit_yaw = -35.0;
        self.orbit_pitch = 20.0;
        self.zoom = 1.0;
        self.dirty = true;
    }

    pub fn select_asset(&mut self, path: &str) {
        if self.asset_path != path {
            self.asset_path = path.to_string();
            self.mip_level = 0;
            self.channel_mask = 0;
            self.orbit_yaw = -35.0;
            self.orbit_pitch = 20.0;
            self.zoom = 1.0;
            self.wireframe = false;
            self.info = NativeAssetPreviewInfo::default();
            self.egui_texture_id = None;
            self.audio_waveform = None;
            self.dirty = !path.is_empty();
        }
    }
}

/// Complete persistent state of the native Unbound Editor GUI.
pub struct EditorState {
    // Theme & Visuals
    pub theme: Theme,
    pub theme_dirty: bool,
    pub theme_custom_path: String,

    // Live Engine Snapshot
    pub status: StatusSnapshot,
    pub last_seen_mutation_rev: u64,
    pub last_seen_inspector_rev: u64,
    pub last_seen_asset_rev: u64,
    pub last_seen_hierarchy_rev: u64,
    pub last_seen_generation: u64,
    pub last_play_refresh: Instant,
    pub last_play_inspector_refresh: Instant,

    // Tools & Viewport Controls
    pub active_tool: EditorTool,
    pub pivot_mode: PivotMode,
    pub pivot_space: PivotSpace,
    pub scene_shading: SceneShadingMode,
    pub scene_2d_mode: bool,
    pub scene_lighting: bool,
    pub scene_audio: bool,
    pub scene_effects_enabled: bool,
    pub scene_effect_skybox: bool,
    pub scene_effect_fog: bool,
    pub scene_effect_flares: bool,
    pub scene_effect_particles: bool,
    pub scene_effect_animated_materials: bool,
    pub scene_effect_post_processing: bool,
    pub scene_show_grid: bool,
    pub scene_grid_plane: u8,
    pub scene_grid_offset: [f32; 3],
    pub scene_show_gizmos: bool,
    pub scene_show_markers: bool,
    pub scene_show_colliders: bool,
    pub scene_show_selection_outline: bool,
    pub scene_show_selection_wire: bool,
    pub scene_marquee_rect: Option<[f32; 4]>,
    pub scene_drag_preview_active: bool,
    pub scene_drag_last_uv: Option<(String, [f32; 2])>,
    pub scene_overlays: SceneOverlaysState,
    pub scene_fov: f32,
    pub scene_ortho_size: f32,
    pub scene_fly_speed: f32,
    pub scene_lock_to_selected: bool,
    pub scene_orthographic: bool,
    pub scene_snap_enabled: bool,
    pub scene_snap_step: f32,
    pub scene_rotate_snap_step: f32,
    pub scene_scale_snap_step: f32,
    pub scene_cam_pos: [f32; 3],
    pub scene_cam_euler: [f32; 3],
    pub scene_cam_pivot: [f32; 3],
    pub scene_saved_3d_cam: Option<([f32; 3], [f32; 3], [f32; 3], bool)>,
    pub game_display: u8,
    pub game_aspect: GameAspect,
    pub game_custom_presets: Vec<CustomGameAspectPreset>,
    pub game_selected_custom_preset: Option<usize>,
    pub game_add_preset_open: bool,
    pub game_add_preset_label: String,
    pub game_add_preset_fixed: bool,
    pub game_add_preset_w: u32,
    pub game_add_preset_h: u32,
    pub game_scale: f32,
    pub game_play_mode: GamePlayFocusMode,
    pub game_mute_audio: bool,
    pub game_vsync: bool,
    pub game_show_stats: bool,
    pub game_show_gizmos: bool,

    // Viewport Texture & Routing
    pub viewport_texture_id: Option<egui::TextureId>,
    pub viewport_texture_size: (u32, u32),
    pub scene_viewport_texture_id: Option<egui::TextureId>,
    pub scene_viewport_texture_size: (u32, u32),
    pub game_viewport_texture_id: Option<egui::TextureId>,
    pub game_viewport_texture_size: (u32, u32),
    pub active_viewport_kind: ActiveViewportKind,
    pub scene_viewport_rect: Option<egui::Rect>,
    pub game_viewport_rect: Option<egui::Rect>,
    pub scene_viewport_hovered: bool,
    pub game_viewport_hovered: bool,
    pub scene_viewport_focused: bool,
    pub game_viewport_focused: bool,
    pub viewport_pointer_dragging: bool,

    // Hierarchy
    pub scenes: Vec<SceneTree>,
    pub selected_ids: Vec<String>,
    pub active_selection_id: Option<String>,
    pub last_clicked_hierarchy_id: Option<String>,
    pub hierarchy_expanded: HashSet<String>,
    pub hierarchy_scroll_to_id: Option<String>,
    pub hierarchy_search: String,
    pub hierarchy_rename: Option<(String, String)>,
    pub hierarchy_drag_id: Option<String>,
    pub hierarchy_dirty: bool,
    pub hierarchy_cache_version: u64,
    pub hierarchy_expanded_version: u64,
    pub hierarchy_stage_isolated: bool,
    pub hierarchy_visibility_enabled: bool,
    pub hierarchy_picking_enabled: bool,
    pub hierarchy_clipboard_count: usize,
    pub(crate) hierarchy_flat_cache: crate::panels::hierarchy::HierarchyFlatCache,

    // Inspector
    pub inspector_lock: bool,
    pub inspector_locked_id: Option<String>,
    pub inspector_debug_mode: bool,
    pub inspected_transform: Option<TransformData>,
    pub active_live_drag: Option<LiveDragUndoState>,
    pub inspected_component_props: HashMap<String, Vec<SerializedProp>>,
    pub inspected_component_meta: HashMap<String, ComponentPropMeta>,
    pub inspected_custom_gui: HashMap<String, GuiStreamSnapshot>,
    pub inspected_prefab_overrides: Option<PrefabOverridesData>,
    pub inspected_asset_path: Option<String>,
    pub inspected_asset_info: Option<Value>,
    pub inspected_asset_props: Vec<SerializedProp>,
    pub inspected_importer_clean: Option<NativeImporterData>,
    pub inspected_importer_draft: Option<NativeImporterData>,
    pub inspected_importer_error: Option<String>,
    pub inspected_importer_platform_tab: usize,
    pub inspected_model_tab: usize,
    pub inspected_asset_custom_gui: Option<(String, GuiStreamSnapshot)>,
    pub inspected_material_use_shader_gui: bool,
    pub shader_catalog: Vec<NativeShaderInfo>,
    pub shader_picker_open: bool,
    pub shader_picker_search: String,
    pub asset_preview: AssetPreviewState,
    pub inspector_material_props: HashMap<String, Vec<SerializedProp>>,
    pub inspector_expanded_materials: HashSet<String>,
    pub inspector_collapsed_comps: HashSet<String>,
    pub inspector_custom_foldouts: HashMap<String, bool>,
    pub inspector_body_width: f32,
    pub last_inspector_custom_gui_width: f32,
    pub inspector_name_edit: Option<(String, String)>,
    pub inspector_clipboard: Option<(String, Vec<SerializedProp>)>,
    pub inspector_clipboard_source_id: Option<String>,
    pub component_catalog: Vec<ComponentCatalogItem>,
    pub component_catalog_generation: u64,
    pub add_component_open: bool,
    pub add_component_search: String,
    pub add_component_category_stack: Vec<String>,
    pub add_component_selected_idx: usize,
    pub add_component_anchor: Option<egui::Pos2>,
    pub add_component_btn_rect: Option<egui::Rect>,
    pub editing_collider_comp_id: Option<String>,
    pub pending_children_confirm: Option<PendingChildrenConfirm>,
    pub inspector_find_refs_results: Option<(String, Vec<SceneReferenceMatch>)>,
    pub hierarchy_ping_id: Option<(String, Instant)>,
    pub project_ping_path: Option<(String, Instant)>,
    pub object_picker: Option<ObjectPickerState>,
    pub prefab_overrides_popup_open: bool,
    pub pending_prefab_stage_exit: Option<PrefabStageExitAction>,
    pub inspector_dirty: bool,

    // Project Browser
    pub assets: Vec<AssetEntry>,
    pub project_layout: ProjectBrowserLayout,
    pub project_show_path: bool,
    pub project_search_scope: ProjectSearchScope,
    pub project_current_folder: String,
    pub project_expanded_folders: HashSet<String>,
    pub project_expanded_version: u64,
    pub(crate) project_one_col_cache: crate::panels::project::OneColumnFlatCache,
    pub project_search: String,
    pub project_type_filter: String,
    pub project_label_filter: String,
    pub project_icon_size: f32,
    pub project_favorites: Vec<String>,
    pub selected_asset_path: Option<String>,
    pub selected_sub_asset: Option<SubAssetEntry>,
    pub project_drag_asset: Option<String>,
    pub project_drag_sub_asset: Option<SubAssetEntry>,
    pub project_sub_assets: HashMap<String, Vec<SubAssetEntry>>,
    pub project_expanded_sub_assets: HashSet<String>,
    pub project_sub_assets_in_flight: HashSet<String>,
    pub project_thumbnails: crate::thumbnails::ThumbnailCache,
    pub project_frame_counter: u64,
    pub project_create_modal: Option<(String, String)>,
    pub assets_dirty: bool,

    // Console
    pub console_entries: Vec<ConsoleEntry>,
    pub console_last_seq: u64,
    pub console_counts: ConsoleCounts,
    pub console_collapse: bool,
    pub console_clear_on_play: bool,
    pub console_clear_on_recompile: bool,
    pub console_clear_on_build: bool,
    pub console_error_pause: bool,
    pub console_show_info: bool,
    pub console_show_warn: bool,
    pub console_show_err: bool,
    pub console_search: String,
    pub console_selected_seq: Option<u64>,
    pub(crate) console_display_cache: crate::panels::console::ConsoleDisplayCache,
    pub external_script_editor: Option<String>,
    pub external_script_editor_args: Option<String>,

    // Editor Preferences & Customizable Shortcuts Manager
    pub preferences: crate::panels::preferences::EditorPreferences,
    pub preferences_ui: crate::panels::preferences::PreferencesUiState,
    pub shortcuts_store: crate::shortcuts::ShortcutProfileStore,
    pub shortcuts_compiled: Arc<crate::shortcuts::CompiledShortcutMap>,
    pub shortcuts_ui: crate::panels::preferences::ShortcutsManagerUiState,

    // Quick Search (Cmd/Ctrl+K)
    pub(crate) search_cache: Option<crate::panels::search::SearchCache>,
    pub quick_search_open: bool,
    pub quick_search_query: String,
    pub quick_search_selected_idx: usize,
    pub quick_search_filter: String,

    // Settings, Build, Packages, Validator
    pub settings_active_section: ProjectSettingsSection,
    pub tags_layers_raw: Value,
    pub physics_settings_raw: Value,
    pub build_settings_raw: Value,
    pub quality_settings_raw: Value,
    pub player_settings_raw: Value,
    pub render_settings_raw: Value,
    pub(crate) package_browser: crate::panels::build_packages_validator::PackageBrowser,
    pub validation_report_raw: Value,
    pub settings_dirty: bool,
    pub new_tag_input: String,
    pub(crate) validation_issues: Vec<crate::panels::build_packages_validator::ValidationIssue>,
    pub validator_severity_filter: String,
    pub build_selected_platform: String,
    pub build_options: crate::build_job::Options,
    pub build_job: Option<crate::build_job::Job>,
    pub build_scene_search: String,
    pub settings_search: String,
    pub(crate) script_search: crate::panels::settings_assets::ScriptSearch,
    pub(crate) settings_page: Option<crate::panels::settings_assets::Page>,

    // Standard Unity Windows (Animation, Animator, Audio Mixer, Navigation, Profiler, Frame Debugger, Physics Debugger, Occlusion Culling)
    pub animation_clip_path: String,
    pub(crate) animation_clip: crate::panels::unity_windows::ClipView,
    pub animation_selected_curve: usize,
    pub animation_mode_curves: bool,
    pub animation_preview_active: bool,
    pub animation_playing: bool,
    pub animation_playhead: f32,
    pub animation_selected_key: Option<(usize, usize)>,
    pub animation_last_tick: Instant,
    pub animator_controller_path: String,
    pub animator_controller_raw: Value,
    pub animator_pan: egui::Vec2,
    pub animator_zoom: f32,
    pub animator_selected_state: Option<String>,
    pub runtime_stats: RuntimeStatsData,
    pub(crate) profiler_view: crate::panels::profiler::View,
    pub profiler_history: VecDeque<ProfilerSample>,
    pub profiler_recording: bool,
    pub profiler_deep_profile: bool,
    pub profiler_selected_idx: Option<usize>,
    pub audio_mixer_groups: Vec<AudioMixerGroup>,
    pub audio_mixer_state: AudioMixerStateData,
    pub nav_agent_radius: f32,
    pub nav_agent_height: f32,
    pub nav_max_slope: f32,
    pub nav_step_height: f32,
    pub nav_selected_area: usize,
    pub nav_state: NavMeshStateData,
    pub lighting_state: LightingStateData,
    pub light_explorer: LightExplorerData,
    pub frame_debugger_enabled: bool,
    pub frame_debugger_step_limit: u32,
    /// `0 = Auto`, `1 = Scene`, `2 = Game`.
    pub frame_debugger_target_mode: u8,
    pub frame_debugger_selected_pass: usize,
    pub frame_debugger_selected_event: Option<u32>,
    pub frame_debugger_snapshot: Option<unbound_runtime::frame_debugger::FrameDebuggerSnapshot>,
    pub physics_debug: PhysicsDebugStatsData,
    pub occlusion_state: OcclusionStateData,

    // Dynamic [MenuItem] & Custom EditorWindows
    pub dynamic_menus: Vec<DynamicMenuItem>,
    pub dynamic_menus_by_root: Arc<BTreeMap<String, Vec<DynamicMenuItem>>>,
    pub dynamic_menus_dirty: bool,
    pub project_folder_children: BTreeMap<String, Vec<String>>,
    pub assets_by_path: HashMap<String, usize>,
    pub assets_cache_version: u64,
    pub custom_windows: Vec<CustomWindowEntry>,
    pub custom_gui_texture_ids: HashMap<crate::imgui_stream::CustomGuiTextureKey, egui::TextureId>,
    pub custom_window_foldouts: HashMap<String, bool>,
    pub last_custom_window_poll: Instant,
    pub last_uitk_inspector_poll: Instant,

    // Frame Telemetry & Session Flags
    pub fps_smoothed: f32,
    pub frame_ms_smoothed: f32,
    pub ui_ms_smoothed: f32,
    pub native_render_stats: unbound_app::overlay::RenderStats,
    pub native_game_stats: unbound_app::overlay::RenderStats,
    pub cursor_locked: bool,
    pub last_frame_instant: Instant,
    pub status_toast: Option<(String, Instant)>,
    pub status_bg_progress: StatusBackgroundProgress,
    pub status_progress_popup_open: bool,
    pub save_scene_as_modal: Option<String>,
    pub open_scene_modal_open: bool,
    pub open_scene_modal_search: String,
    pub save_layout_modal: Option<String>,
    pub pending_open_tabs: Vec<crate::layout::EditorTab>,
    pub pending_layout_preset: Option<crate::layout::LayoutPreset>,
    pub pending_load_custom_layout: Option<String>,
    pub pending_save_custom_layout: Option<String>,
    pub pending_delete_custom_layout: Option<String>,
    pub pending_save_layout: bool,
    pub pending_reset_layout: bool,
    pub pending_dock_all_windows: bool,
    pub pending_quit_confirm: bool,
    pub pending_quit_save_remaining: u32,
    pub pending_quit_save_failed: bool,
    pub reopen_launcher_requested: bool,
    pub quit_requested: bool,
}

impl EditorState {
    pub fn new(initial_theme: ThemePreset) -> Self {
        let mut expanded_folders = HashSet::new();
        expanded_folders.insert("Assets".into());
        let now = Instant::now();
        Self {
            theme: Theme::from_preset(initial_theme),
            theme_dirty: true,
            theme_custom_path: crate::theme::ThemeSpec::default_config_dir()
                .join("custom-theme.json")
                .display()
                .to_string(),
            status: StatusSnapshot::default(),
            last_seen_mutation_rev: 0,
            last_seen_inspector_rev: 0,
            last_seen_asset_rev: 0,
            last_seen_hierarchy_rev: 0,
            last_seen_generation: 0,
            last_play_refresh: now,
            last_play_inspector_refresh: now,
            active_tool: EditorTool::Move,
            pivot_mode: PivotMode::Pivot,
            pivot_space: PivotSpace::Local,
            scene_shading: SceneShadingMode::Shaded,
            scene_2d_mode: false,
            scene_lighting: true,
            scene_audio: false,
            scene_effects_enabled: true,
            scene_effect_skybox: true,
            scene_effect_fog: true,
            scene_effect_flares: true,
            scene_effect_particles: true,
            scene_effect_animated_materials: true,
            scene_effect_post_processing: true,
            scene_show_grid: true,
            scene_grid_plane: 0,
            scene_grid_offset: [0.0, 0.0, 0.0],
            scene_show_gizmos: true,
            scene_show_markers: false,
            scene_show_colliders: false,
            scene_show_selection_outline: true,
            scene_show_selection_wire: false,
            scene_marquee_rect: None,
            scene_drag_preview_active: false,
            scene_drag_last_uv: None,
            scene_overlays: SceneOverlaysState::default(),
            scene_fov: 60.0,
            scene_ortho_size: 5.0,
            scene_fly_speed: 6.0,
            scene_lock_to_selected: false,
            scene_orthographic: false,
            scene_snap_enabled: false,
            scene_snap_step: 0.25,
            scene_rotate_snap_step: 15.0,
            scene_scale_snap_step: 0.1,
            scene_cam_pos: [0.0, 5.0, -10.0],
            scene_cam_euler: [20.0, 0.0, 0.0],
            scene_cam_pivot: [0.0, 0.0, 0.0],
            scene_saved_3d_cam: None,
            game_display: 0,
            game_aspect: GameAspect::Free,
            game_custom_presets: Vec::new(),
            game_selected_custom_preset: None,
            game_add_preset_open: false,
            game_add_preset_label: String::new(),
            game_add_preset_fixed: true,
            game_add_preset_w: 1920,
            game_add_preset_h: 1080,
            game_scale: 1.0,
            game_play_mode: GamePlayFocusMode::PlayFocused,
            game_mute_audio: false,
            game_vsync: false,
            game_show_stats: false,
            game_show_gizmos: false,
            viewport_texture_id: None,
            viewport_texture_size: (0, 0),
            scene_viewport_texture_id: None,
            scene_viewport_texture_size: (0, 0),
            game_viewport_texture_id: None,
            game_viewport_texture_size: (0, 0),
            active_viewport_kind: ActiveViewportKind::Scene,
            scene_viewport_rect: None,
            game_viewport_rect: None,
            scene_viewport_hovered: false,
            game_viewport_hovered: false,
            scene_viewport_focused: false,
            game_viewport_focused: false,
            viewport_pointer_dragging: false,
            scenes: Vec::new(),
            selected_ids: Vec::new(),
            active_selection_id: None,
            last_clicked_hierarchy_id: None,
            hierarchy_expanded: HashSet::new(),
            hierarchy_scroll_to_id: None,
            hierarchy_search: String::new(),
            hierarchy_rename: None,
            hierarchy_drag_id: None,
            hierarchy_dirty: true,
            hierarchy_cache_version: 0,
            hierarchy_expanded_version: 0,
            hierarchy_stage_isolated: false,
            hierarchy_visibility_enabled: true,
            hierarchy_picking_enabled: true,
            hierarchy_clipboard_count: 0,
            hierarchy_flat_cache: crate::panels::hierarchy::HierarchyFlatCache::default(),
            inspector_lock: false,
            inspector_locked_id: None,
            inspector_debug_mode: false,
            inspected_transform: None,
            active_live_drag: None,
            inspected_component_props: HashMap::new(),
            inspected_component_meta: HashMap::new(),
            inspected_custom_gui: HashMap::new(),
            inspected_prefab_overrides: None,
            inspected_asset_path: None,
            inspected_asset_info: None,
            inspected_asset_props: Vec::new(),
            inspected_importer_clean: None,
            inspected_importer_draft: None,
            inspected_importer_error: None,
            inspected_importer_platform_tab: 0,
            inspected_model_tab: 0,
            inspected_asset_custom_gui: None,
            inspected_material_use_shader_gui: false,
            shader_catalog: Vec::new(),
            shader_picker_open: false,
            shader_picker_search: String::new(),
            asset_preview: AssetPreviewState::default(),
            inspector_material_props: HashMap::new(),
            inspector_expanded_materials: HashSet::new(),
            inspector_collapsed_comps: HashSet::new(),
            inspector_custom_foldouts: HashMap::new(),
            inspector_body_width: 360.0,
            last_inspector_custom_gui_width: 0.0,
            inspector_name_edit: None,
            inspector_clipboard: None,
            inspector_clipboard_source_id: None,
            component_catalog: Vec::new(),
            component_catalog_generation: u64::MAX,
            add_component_open: false,
            add_component_search: String::new(),
            add_component_category_stack: Vec::new(),
            add_component_selected_idx: 0,
            add_component_anchor: None,
            add_component_btn_rect: None,
            editing_collider_comp_id: None,
            pending_children_confirm: None,
            inspector_find_refs_results: None,
            hierarchy_ping_id: None,
            project_ping_path: None,
            object_picker: None,
            prefab_overrides_popup_open: false,
            pending_prefab_stage_exit: None,
            inspector_dirty: true,
            assets: Vec::new(),
            project_layout: ProjectBrowserLayout::TwoColumn,
            project_show_path: false,
            project_search_scope: ProjectSearchScope::All,
            project_current_folder: "Assets".into(),
            project_expanded_folders: expanded_folders,
            project_expanded_version: 0,
            project_one_col_cache: crate::panels::project::OneColumnFlatCache::default(),
            project_search: String::new(),
            project_type_filter: String::new(),
            project_label_filter: String::new(),
            project_icon_size: 52.0,
            project_favorites: vec!["Assets".into()],
            selected_asset_path: None,
            selected_sub_asset: None,
            project_drag_asset: None,
            project_drag_sub_asset: None,
            project_sub_assets: HashMap::new(),
            project_expanded_sub_assets: HashSet::new(),
            project_sub_assets_in_flight: HashSet::new(),
            project_thumbnails: crate::thumbnails::ThumbnailCache::default(),
            project_frame_counter: 0,
            project_create_modal: None,
            assets_dirty: true,
            console_entries: Vec::new(),
            console_last_seq: 0,
            console_counts: ConsoleCounts::default(),
            console_collapse: false,
            console_clear_on_play: true,
            console_clear_on_recompile: false,
            console_clear_on_build: false,
            console_error_pause: false,
            console_show_info: true,
            console_show_warn: true,
            console_show_err: true,
            console_search: String::new(),
            console_selected_seq: None,
            console_display_cache: crate::panels::console::ConsoleDisplayCache::default(),
            external_script_editor: None,
            external_script_editor_args: None,
            preferences: crate::panels::preferences::EditorPreferences::default(),
            preferences_ui: crate::panels::preferences::PreferencesUiState::default(),
            shortcuts_store: crate::shortcuts::ShortcutProfileStore::default(),
            shortcuts_compiled: Arc::new(crate::shortcuts::CompiledShortcutMap::default()),
            shortcuts_ui: crate::panels::preferences::ShortcutsManagerUiState::default(),
            search_cache: None,
            quick_search_open: false,
            quick_search_query: String::new(),
            quick_search_selected_idx: 0,
            quick_search_filter: "All".into(),
            settings_active_section: ProjectSettingsSection::TagsAndLayers,
            tags_layers_raw: Value::Null,
            physics_settings_raw: Value::Null,
            build_settings_raw: Value::Null,
            quality_settings_raw: Value::Null,
            player_settings_raw: Value::Null,
            render_settings_raw: Value::Null,
            package_browser: Default::default(),
            validation_report_raw: Value::Null,
            settings_dirty: true,
            new_tag_input: String::new(),
            validation_issues: Vec::new(),
            validator_severity_filter: "All".into(),
            build_options: Default::default(),
            build_job: None,
            build_scene_search: String::new(),
            settings_search: String::new(),
            build_selected_platform: if cfg!(target_os = "macos") {
                "macOS".into()
            } else {
                "Linux".into()
            },
            script_search: Default::default(),
            settings_page: None,
            animation_clip_path: String::new(),
            animation_clip: Default::default(),
            animation_selected_curve: 0,
            animation_mode_curves: false,
            animation_preview_active: false,
            animation_playing: false,
            animation_playhead: 0.0,
            animation_selected_key: None,
            animation_last_tick: now,
            animator_controller_path: String::new(),
            animator_controller_raw: Value::Null,
            animator_pan: egui::Vec2::ZERO,
            animator_zoom: 1.0,
            animator_selected_state: None,
            runtime_stats: RuntimeStatsData::default(),
            profiler_view: Default::default(),
            profiler_history: VecDeque::with_capacity(crate::panels::profiler::CAPACITY),
            profiler_recording: true,
            profiler_deep_profile: true,
            profiler_selected_idx: None,
            audio_mixer_groups: vec![
                AudioMixerGroup {
                    name: "Master".into(),
                    volume_db: 0.0,
                    muted: false,
                    solo: false,
                    pitch: 1.0,
                },
                AudioMixerGroup {
                    name: "Music".into(),
                    volume_db: -3.0,
                    muted: false,
                    solo: false,
                    pitch: 1.0,
                },
                AudioMixerGroup {
                    name: "SFX".into(),
                    volume_db: 0.0,
                    muted: false,
                    solo: false,
                    pitch: 1.0,
                },
                AudioMixerGroup {
                    name: "UI".into(),
                    volume_db: 0.0,
                    muted: false,
                    solo: false,
                    pitch: 1.0,
                },
            ],
            audio_mixer_state: AudioMixerStateData::default(),
            nav_agent_radius: 0.5,
            nav_agent_height: 2.0,
            nav_max_slope: 45.0,
            nav_step_height: 0.4,
            nav_selected_area: 0,
            nav_state: NavMeshStateData::default(),
            lighting_state: LightingStateData::default(),
            light_explorer: LightExplorerData::default(),
            frame_debugger_enabled: false,
            frame_debugger_step_limit: 0,
            frame_debugger_target_mode: 0,
            frame_debugger_selected_pass: 0,
            frame_debugger_selected_event: None,
            frame_debugger_snapshot: None,
            physics_debug: PhysicsDebugStatsData::default(),
            occlusion_state: OcclusionStateData::default(),
            dynamic_menus: Vec::new(),
            dynamic_menus_by_root: Arc::new(BTreeMap::new()),
            dynamic_menus_dirty: true,
            project_folder_children: BTreeMap::new(),
            assets_by_path: HashMap::new(),
            assets_cache_version: 0,
            custom_windows: Vec::new(),
            custom_gui_texture_ids: HashMap::new(),
            custom_window_foldouts: HashMap::new(),
            last_custom_window_poll: now,
            last_uitk_inspector_poll: now,
            fps_smoothed: 60.0,
            frame_ms_smoothed: 16.6,
            ui_ms_smoothed: 0.4,
            native_render_stats: unbound_app::overlay::RenderStats::default(),
            native_game_stats: unbound_app::overlay::RenderStats::default(),
            cursor_locked: false,
            last_frame_instant: now,
            status_toast: None,
            status_bg_progress: StatusBackgroundProgress::default(),
            status_progress_popup_open: false,
            save_scene_as_modal: None,
            open_scene_modal_open: false,
            open_scene_modal_search: String::new(),
            save_layout_modal: None,
            pending_open_tabs: Vec::new(),
            pending_layout_preset: None,
            pending_load_custom_layout: None,
            pending_save_custom_layout: None,
            pending_delete_custom_layout: None,
            pending_save_layout: false,
            pending_reset_layout: false,
            pending_dock_all_windows: false,
            pending_quit_confirm: false,
            pending_quit_save_remaining: 0,
            pending_quit_save_failed: false,
            reopen_launcher_requested: false,
            quit_requested: false,
        }
    }

    pub fn set_theme_preset(&mut self, preset: ThemePreset) {
        self.search_cache = None;
        self.theme = Theme::from_preset(preset);
        self.theme.sem_play = self.preferences.colors.playmode_color();
        if self.preferences.colors.custom_prefab_tint {
            self.theme.sem_prefab = self.preferences.colors.prefab_color();
        }
        self.theme_dirty = true;
    }

    pub fn recompile_shortcuts(&mut self) {
        Arc::make_mut(&mut self.shortcuts_compiled)
            .rebuild(&self.shortcuts_store, &self.dynamic_menus);
    }

    pub fn is_capturing_shortcut(&self) -> bool {
        self.shortcuts_ui.is_capturing()
    }

    pub fn toast(&mut self, msg: impl Into<String>) {
        self.status_toast = Some((msg.into(), Instant::now()));
    }

    pub fn open_tab(&mut self, tab: crate::layout::EditorTab) {
        self.pending_open_tabs.push(tab);
    }

    /// Expands every ancestor foldout of `target_id` in the Hierarchy tree and queues a
    /// scroll-into-view request so clicking an object in Scene View immediately reveals it.
    pub fn reveal_in_hierarchy(&mut self, target_id: &str) -> bool {
        fn find_path(nodes: &[GameObjectNode], target_id: &str, path: &mut Vec<String>) -> bool {
            for n in nodes {
                if n.id == target_id {
                    return true;
                }
                path.push(n.id.clone());
                if find_path(&n.children, target_id, path) {
                    return true;
                }
                path.pop();
            }
            false
        }
        let mut ancestors = Vec::new();
        for scene in &self.scenes {
            if find_path(&scene.roots, target_id, &mut ancestors) {
                let mut changed = false;
                for anc in ancestors {
                    changed |= self.hierarchy_expanded.insert(anc);
                }
                if changed {
                    self.hierarchy_expanded_version =
                        self.hierarchy_expanded_version.wrapping_add(1);
                }
                self.hierarchy_scroll_to_id = Some(target_id.to_string());
                return true;
            }
        }
        false
    }

    /// O(1) asset lookup by Unity asset path using the cached index built on `AssetList` refresh.
    pub fn find_asset_by_path(&self, path: &str) -> Option<&AssetEntry> {
        if let Some(&idx) = self.assets_by_path.get(path)
            && let Some(entry) = self.assets.get(idx)
            && entry.path == path
        {
            return Some(entry);
        }
        self.assets.iter().find(|a| a.path == path)
    }

    /// Rebuilds `assets_by_path` from `self.assets` (call once after replacing `self.assets`).
    pub fn rebuild_asset_index(&mut self) {
        self.assets_by_path.clear();
        self.assets_by_path.reserve(self.assets.len());
        for (idx, asset) in self.assets.iter().enumerate() {
            self.assets_by_path.insert(asset.path.clone(), idx);
        }
    }

    /// Finds a GameObject node by its MCP handle ID anywhere in the cached scene hierarchy.
    pub fn find_gameobject(&self, id: &str) -> Option<&GameObjectNode> {
        fn visit<'a>(nodes: &'a [GameObjectNode], id: &str) -> Option<&'a GameObjectNode> {
            for n in nodes {
                if n.id == id {
                    return Some(n);
                }
                if let Some(found) = visit(&n.children, id) {
                    return Some(found);
                }
            }
            None
        }
        for s in &self.scenes {
            if let Some(found) = visit(&s.roots, id) {
                return Some(found);
            }
        }
        None
    }

    /// Returns the active GameObject ID currently targeted by the Inspector (respecting lock).
    pub fn effective_inspected_go_id(&self) -> Option<&str> {
        if self.inspector_lock {
            self.inspector_locked_id.as_deref()
        } else {
            self.active_selection_id
                .as_deref()
                .or_else(|| self.selected_ids.first().map(String::as_str))
        }
    }

    /// Returns all GameObject IDs targeted by the Inspector (respecting lock), with the primary
    /// active GameObject first.
    pub fn effective_inspected_go_ids(&self) -> Vec<String> {
        if self.inspector_lock {
            return self
                .inspector_locked_id
                .iter()
                .filter(|id| self.find_gameobject(id).is_some())
                .cloned()
                .collect();
        }
        let mut out = Vec::with_capacity(self.selected_ids.len().max(1));
        if let Some(active) = self.active_selection_id.as_deref()
            && self.find_gameobject(active).is_some()
        {
            out.push(active.to_string());
        }
        for id in &self.selected_ids {
            if !out.iter().any(|x| x == id) && self.find_gameobject(id).is_some() {
                out.push(id.clone());
            }
        }
        out
    }

    /// Flattens all visible GameObjects in order (for Shift-range selection and Light Explorer).
    pub fn all_gameobjects_flat(&self) -> Vec<&GameObjectNode> {
        fn visit<'a>(nodes: &'a [GameObjectNode], out: &mut Vec<&'a GameObjectNode>) {
            for n in nodes {
                out.push(n);
                visit(&n.children, out);
            }
        }
        let mut out = Vec::new();
        for s in &self.scenes {
            visit(&s.roots, &mut out);
        }
        out
    }

    /// Returns the active scene display name (with `*` suffix when dirty).
    pub fn active_scene_label(&self) -> String {
        if let Some(scene) = self
            .scenes
            .iter()
            .find(|s| s.is_active)
            .or_else(|| self.scenes.first())
        {
            if scene.is_dirty {
                format!("{}*", scene.name)
            } else {
                scene.name.clone()
            }
        } else if let Some(arr) = self.status.open_scenes.as_array()
            && let Some(scene) = arr
                .iter()
                .find(|s| s.get("isActive").and_then(|v| v.as_bool()) == Some(true))
                .or_else(|| arr.first())
            && let Some(name) = scene.get("name").and_then(|v| v.as_str())
            && !name.is_empty()
        {
            if scene.get("isDirty").and_then(|v| v.as_bool()) == Some(true) {
                format!("{name}*")
            } else {
                name.to_string()
            }
        } else {
            "Untitled".into()
        }
    }

    /// Returns available tag names from cached `tags_layers_get` or Unity defaults.
    pub fn available_tags(&self) -> Vec<String> {
        if let Some(arr) = self.tags_layers_raw.get("tags").and_then(|v| v.as_array()) {
            let tags: Vec<String> = arr
                .iter()
                .filter_map(|v| v.as_str().map(str::to_string))
                .collect();
            if !tags.is_empty() {
                return tags;
            }
        }
        vec![
            "Untagged".into(),
            "Respawn".into(),
            "Finish".into(),
            "EditorOnly".into(),
            "MainCamera".into(),
            "Player".into(),
            "GameController".into(),
        ]
    }

    /// Returns available layer slots `(index, name)` from cached `tags_layers_get` or Unity defaults.
    pub fn available_layers(&self) -> Vec<(i32, String)> {
        if let Some(arr) = self
            .tags_layers_raw
            .get("layers")
            .and_then(|v| v.as_array())
        {
            let mut out = Vec::new();
            for item in arr {
                if let (Some(idx), Some(name)) = (
                    item.get("index").and_then(|v| v.as_i64()),
                    item.get("name").and_then(|v| v.as_str()),
                ) {
                    if !name.is_empty() {
                        out.push((idx as i32, name.to_string()));
                    }
                }
            }
            if !out.is_empty() {
                return out;
            }
        }
        vec![
            (0, "Default".into()),
            (1, "TransparentFX".into()),
            (2, "Ignore Raycast".into()),
            (4, "Water".into()),
            (5, "UI".into()),
        ]
    }

    pub fn layer_name(&self, layer: i32) -> String {
        self.available_layers()
            .into_iter()
            .find(|(idx, _)| *idx == layer)
            .map(|(_, name)| name)
            .unwrap_or_else(|| format!("Layer {layer}"))
    }

    pub fn active_game_aspect_label(&self) -> String {
        if let Some(idx) = self.game_selected_custom_preset
            && let Some(p) = self.game_custom_presets.get(idx)
        {
            return p.display_name();
        }
        self.game_aspect.display_name().to_string()
    }

    pub fn active_game_aspect_ratio(&self) -> Option<f32> {
        if let Some(idx) = self.game_selected_custom_preset
            && let Some(p) = self.game_custom_presets.get(idx)
        {
            return p.ratio();
        }
        self.game_aspect.ratio()
    }

    pub fn active_game_fixed_resolution(&self) -> Option<(u32, u32)> {
        if let Some(idx) = self.game_selected_custom_preset
            && let Some(p) = self.game_custom_presets.get(idx)
        {
            return p.fixed_resolution();
        }
        self.game_aspect.fixed_resolution()
    }

    pub fn add_custom_game_preset(
        &mut self,
        label: String,
        is_fixed_resolution: bool,
        width: u32,
        height: u32,
    ) -> usize {
        let min_dim = if is_fixed_resolution { 64 } else { 1 };
        let w = width.clamp(min_dim, 7680);
        let h = height.clamp(min_dim, 4320);
        self.game_custom_presets.push(CustomGameAspectPreset {
            label: label.trim().to_string(),
            is_fixed_resolution,
            width: w,
            height: h,
        });
        let idx = self.game_custom_presets.len() - 1;
        self.game_selected_custom_preset = Some(idx);
        idx
    }
}
