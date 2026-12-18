//! Direct binary/native FFI bridge for `Unbound.Host.EditorGuiNativeBridge`.
//!
//! Reads Scene Hierarchy, Project Asset List, Inspector Transform, Component SerializedProperties,
//! Custom Editor / PropertyDrawer IMGUI/UITK streams, Custom EditorWindows, and Runtime/Render
//! Stats directly from CoreCLR via `[UnmanagedCallersOnly]` binary buffers and `#[repr(C)]`
//! structs — zero JSON serialization and zero `EditMcpBridge` / `McpCommand` dispatch.

use anyhow::{Result, bail};
use serde_json::{Map, Number, Value};
use unbound_host::ManagedRuntime;

pub use crate::editor_gui_ubi1::{
    AsmdefData, AudioImporterData, AudioPlatformOverride, IMPORTER_KIND_ASMDEF,
    IMPORTER_KIND_AUDIO, IMPORTER_KIND_GENERIC, IMPORTER_KIND_MATERIAL, IMPORTER_KIND_MODEL,
    IMPORTER_KIND_PREFAB_ASSET, IMPORTER_KIND_SCENE_ASSET, IMPORTER_KIND_SCRIPT_TEXT,
    IMPORTER_KIND_TEXTURE, ImporterApplyAction, MAGIC_IMPORTER, MaterialAssetData,
    MaterialShaderProp, MaterialShaderPropValue, ModelClipSummary, ModelImporterData,
    NativeAssetPreviewInfo, NativeAudioPlaybackState, NativeAudioWaveform, NativeImporterData,
    NativeImporterPayload, NativeShaderInfo, PrefabAssetData, SceneAssetData, ScriptTextData,
    TextureImporterData, TexturePlatformOverride, decode_ubi1, encode_ubi1,
};

const BRIDGE_TYPE: &str = "Unbound.Host.EditorGuiNativeBridge, Unbound.Host";

const MAGIC_HIERARCHY: u32 = 0x3148_4255; // "UBH1"
const MAGIC_HIERARCHY_V2: u32 = 0x3248_4255; // "UBH2"
const MAGIC_ASSETS: u32 = 0x3141_4255; // "UBA1"
const MAGIC_ASSETS_V2: u32 = 0x3241_4255; // "UBA2"
const MAGIC_PROPS_V1: u32 = 0x3150_4255; // "UBP1"
const MAGIC_PROPS: u32 = 0x3250_4255; // "UBP2"
const MAGIC_GUI_STREAM: u32 = 0x3147_4255; // "UBG1"
const MAGIC_GUI_STREAM_V2: u32 = 0x3247_4255; // "UBG2"
const MAGIC_WINDOWS: u32 = 0x3157_4255; // "UBW1"
const MAGIC_EVENTS: u32 = 0x5645_4255; // "UBEV"
const MAGIC_STATUS: u32 = 0x3153_4255; // "UBS1"
const MAGIC_OP_REQ: u32 = 0x3151_4255; // "UBQ1"
const MAGIC_OP_RESP: u32 = 0x3152_4255; // "UBR1"
pub const MAGIC_CAMERA_PATCH: u32 = 0x3143_4255; // "UBC1"
pub const MAGIC_MENU_LIST: u32 = 0x314D_4255; // "UBM1"

/// Binary modifier flags for parsed Unity `[MenuItem]` shortcuts (shared with `Menu.cs`).
pub const MENU_MOD_COMMAND: u8 = 0x01; // % (Ctrl on Win/Linux, Cmd on macOS)
pub const MENU_MOD_SHIFT: u8 = 0x02; // #
pub const MENU_MOD_ALT: u8 = 0x04; // &
pub const MENU_MOD_CTRL: u8 = 0x08; // ^

/// Typed `[MenuItem]` descriptor decoded directly from binary `"UBM1"` (zero JSON).
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct NativeMenuItem {
    pub path: String,
    pub display_label: String,
    pub priority: i32,
    pub enabled: bool,
    pub checked: bool,
    pub is_builtin: bool,
    pub shortcut_modifiers: u8,
    pub shortcut_key: u16,
}

const MAX_HIERARCHY_DEPTH: usize = 256;
const MAX_VALUE_DEPTH: usize = 64;

const VAL_NULL: u8 = 0;
const VAL_BOOL: u8 = 1;
const VAL_I64: u8 = 2;
const VAL_F64: u8 = 3;
const VAL_STRING: u8 = 4;
const VAL_ARRAY: u8 = 5;
const VAL_OBJECT: u8 = 6;

/// Strongly typed opcode for `EditorGuiNativeBridge.ExecuteGuiOp`.
/// Numeric discriminants must match `EditorGuiNativeBridge.GuiOp` in C#.
#[repr(i32)]
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum GuiOpCode {
    // Play Mode (10..19)
    PlayEnter = 10,
    PlayStop = 11,
    PlayPause = 12,
    PlayResume = 13,
    PlayStep = 14,

    // Undo / Redo (20..29)
    Undo = 20,
    Redo = 21,
    UndoBeginGroup = 22,
    UndoEndGroup = 23,

    // Editor Selection / Camera / Tool (30..39)
    EditorSelectionSet = 30,
    EditorToolSet = 31,
    EditorCameraSet = 32,
    EditorCameraFocus = 33,
    SceneDragPreview = 34,
    SceneDragCommit = 35,
    SceneMarqueeSelect = 36,

    // Scenes (40..49)
    SceneNew = 40,
    SceneOpen = 41,
    SceneClose = 42,
    SceneSetActive = 43,
    SceneSave = 44,
    SceneSaveAll = 45,

    // GameObjects / Transform / Components / Properties / UI (50..69)
    GameObjectCreate = 50,
    GameObjectDuplicate = 51,
    GameObjectDelete = 52,
    GameObjectModify = 53,
    TransformSet = 54,
    ComponentAdd = 55,
    ComponentRemove = 56,
    ComponentSetEnabled = 57,
    ComponentReorder = 58,
    PropertySet = 59,
    UiCreate = 60,
    ComponentReset = 61,
    ComponentPasteAsNew = 62,
    ComponentCatalogGet = 63,
    MultiPropertySet = 64,
    ObjectIconSet = 65,
    FindReferencesInScene = 66,
    ColliderEditSet = 67,
    SceneVisibilitySet = 68,
    ScenePickingSet = 69,

    // Prefabs (70..79)
    PrefabInstantiate = 70,
    PrefabCreate = 71,
    PrefabUnpack = 72,
    PrefabOverridesGet = 73,
    PrefabOverrideApply = 74,
    PrefabOverrideRevert = 75,
    PrefabEditOpen = 76,
    PrefabEditSave = 77,
    PrefabEditClose = 78,
    StageNavigateTo = 79,

    // Assets (80..99)
    AssetFind = 80,
    AssetInfo = 81,
    AssetPropertyGet = 82,
    AssetPropertySet = 83,
    AssetCreate = 84,
    AssetCopy = 85,
    AssetMove = 86,
    AssetDelete = 87,
    AssetRefresh = 88,
    AssetReimport = 89,
    PrefabStageSetOptions = 90,
    ImporterGet = 91,
    ImporterApply = 92,
    ShaderListGet = 93,
    MaterialSetShader = 94,
    AssetPreviewUpdate = 95,
    AudioPreviewWaveform = 96,
    AudioPreviewPlayStop = 97,
    AssetSubAssetsGet = 98,
    AssetThumbnailRender = 99,

    // Menus & Custom Windows (100..109)
    MenuList = 100,
    MenuExecute = 101,
    CustomWindowClose = 102,
    OpenSpriteEditor = 103,

    // Settings, Packages & Validation (110..129)
    TagsLayersGet = 110,
    TagsLayersSet = 111,
    RenderSettingsGet = 112,
    RenderSettingsSet = 113,
    PhysicsSettingsGet = 114,
    PhysicsSettingsSet = 115,
    BuildSettingsGet = 116,
    BuildSettingsSet = 117,
    QualitySettingsGet = 118,
    QualitySettingsSet = 119,
    PlayerSettingsGet = 120,
    PlayerSettingsSet = 121,
    ProjectSettingsGet = 122,
    ProjectSettingsSet = 123,
    PackagesList = 124,
    SceneValidate = 125,
    AsyncShaderCompilationSet = 126,

    // Animation & Animator (130..139)
    AnimationClipGet = 130,
    AnimationClipSetCurve = 131,
    AnimatorControllerInspect = 132,
    AnimatorControllerEdit = 133,
    GameObjectCopyPaste = 135,

    // Built-in Core Windows (140..159)
    NavMeshGet = 140,
    NavMeshBake = 141,
    NavMeshClear = 142,
    NavMeshSetArea = 143,
    LightingStateGet = 144,
    LightingSettingsSet = 145,
    LightingBake = 146,
    LightingClear = 147,
    LightExplorerGet = 148,
    AnimationPreviewSample = 149,
    AudioMixerStateGet = 150,
    AudioMixerSet = 151,
    PhysicsDebugStatsGet = 152,
    OcclusionStateGet = 153,
    OcclusionBake = 154,
    OcclusionClear = 155,
}

/// Strictly typed binary patch for `GuiOpCode::EditorCameraSet` (`"UBC1"`, zero JSON).
/// Only `Some(...)` fields are serialized and applied on the managed side.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct EditorCameraPatch {
    pub position: Option<[f32; 3]>,
    pub euler_angles: Option<[f32; 3]>,
    pub fov: Option<f32>,
    pub orthographic: Option<bool>,
    pub orthographic_size: Option<f32>,
    pub show_grid: Option<bool>,
    pub show_selection_outline: Option<bool>,
    pub show_selection_wire: Option<bool>,
    pub show_colliders: Option<bool>,
    pub show_markers: Option<bool>,
    pub show_gizmos: Option<bool>,
    pub show_skybox: Option<bool>,
    pub show_fog: Option<bool>,
    pub show_flares: Option<bool>,
    pub show_particles: Option<bool>,
    pub show_animated_materials: Option<bool>,
    pub show_post_processing: Option<bool>,
    pub effects_enabled: Option<bool>,
    pub scene_lighting: Option<bool>,
    pub scene_audio: Option<bool>,
    pub is_2d: Option<bool>,
    pub shading_mode: Option<i32>,
    pub snap_enabled: Option<bool>,
    pub move_snap: Option<f32>,
    pub rotate_snap: Option<f32>,
    pub scale_snap: Option<f32>,
    pub fly_speed: Option<f32>,
    pub lock_to_selected: Option<bool>,
    pub render_both_viewports: Option<bool>,
    pub render_scene_in_play_mode: Option<bool>,
    pub native_overlay_owns_shortcuts: Option<bool>,
    pub mute_audio: Option<bool>,
    pub game_view_gizmos: Option<bool>,
    pub game_view_display: Option<i32>,
    pub game_viewport_width: Option<i32>,
    pub game_viewport_height: Option<i32>,
    pub scene_viewport_width: Option<i32>,
    pub scene_viewport_height: Option<i32>,
    pub tool: Option<String>,
    pub pivot_space: Option<String>,
    pub pivot_mode: Option<String>,
    /// `0 = scene`, `1 = game`.
    pub viewport_mode: Option<u8>,
    /// `0 = Y (XZ ground)`, `1 = X (YZ)`, `2 = Z (XY)`.
    pub grid_plane: Option<u8>,
    /// Scene View grid world offset (set by `Shift+[` Push Grid to Selected, reset by `Shift+]`).
    pub grid_offset: Option<[f32; 3]>,
    /// When `Some(true)`, snaps the Scene View grid offset to `Selection.activeGameObject`.
    pub push_grid_to_selected: Option<bool>,
    /// Syncs Console `Error Pause` into managed Play Mode log handling.
    pub console_error_pause: Option<bool>,
    /// Scene View baked NavMesh wireframe overlay toggle.
    pub show_navmesh: Option<bool>,
    /// Bitflags for Scene View Physics Debugger color-coded collider wireframes.
    pub physics_debug_flags: Option<u32>,
    /// Scene View Occlusion Culling visualization overlay toggle.
    pub show_occlusion: Option<bool>,
    /// Enables per-phase CPU timing in `ProfilerCore` (active only while Profiler is open).
    pub profiler_detailed_timing: Option<bool>,
}

impl EditorCameraPatch {
    pub fn presence_mask(&self) -> u64 {
        let mut mask = 0u64;
        let mut bit = |idx: u32, present: bool| {
            if present {
                mask |= 1u64 << idx;
            }
        };
        bit(0, self.position.is_some());
        bit(1, self.euler_angles.is_some());
        bit(2, self.fov.is_some());
        bit(3, self.orthographic.is_some());
        bit(4, self.orthographic_size.is_some());
        bit(5, self.show_grid.is_some());
        bit(6, self.show_selection_outline.is_some());
        bit(7, self.show_selection_wire.is_some());
        bit(8, self.show_colliders.is_some());
        bit(9, self.show_markers.is_some());
        bit(10, self.show_gizmos.is_some());
        bit(11, self.show_skybox.is_some());
        bit(12, self.show_fog.is_some());
        bit(13, self.show_flares.is_some());
        bit(14, self.show_particles.is_some());
        bit(15, self.show_animated_materials.is_some());
        bit(16, self.show_post_processing.is_some());
        bit(17, self.effects_enabled.is_some());
        bit(18, self.scene_lighting.is_some());
        bit(19, self.scene_audio.is_some());
        bit(20, self.is_2d.is_some());
        bit(21, self.shading_mode.is_some());
        bit(22, self.snap_enabled.is_some());
        bit(23, self.move_snap.is_some());
        bit(24, self.rotate_snap.is_some());
        bit(25, self.scale_snap.is_some());
        bit(26, self.fly_speed.is_some());
        bit(27, self.lock_to_selected.is_some());
        bit(28, self.render_both_viewports.is_some());
        bit(29, self.render_scene_in_play_mode.is_some());
        bit(30, self.native_overlay_owns_shortcuts.is_some());
        bit(31, self.mute_audio.is_some());
        bit(32, self.game_view_gizmos.is_some());
        bit(33, self.game_view_display.is_some());
        bit(34, self.game_viewport_width.is_some());
        bit(35, self.game_viewport_height.is_some());
        bit(36, self.scene_viewport_width.is_some());
        bit(37, self.scene_viewport_height.is_some());
        bit(38, self.tool.is_some());
        bit(39, self.pivot_space.is_some());
        bit(40, self.pivot_mode.is_some());
        bit(41, self.viewport_mode.is_some());
        bit(42, self.grid_plane.is_some());
        bit(43, self.grid_offset.is_some());
        bit(44, self.push_grid_to_selected.is_some());
        bit(45, self.console_error_pause.is_some());
        bit(46, self.show_navmesh.is_some());
        bit(47, self.physics_debug_flags.is_some());
        bit(48, self.show_occlusion.is_some());
        bit(49, self.profiler_detailed_timing.is_some());
        mask
    }
}

/// Encodes an [`EditorCameraPatch`] into `"UBC1"` binary payload bytes.
pub fn encode_editor_camera_patch(patch: &EditorCameraPatch, buf: &mut Vec<u8>) {
    buf.extend_from_slice(&MAGIC_CAMERA_PATCH.to_le_bytes());
    let mask = patch.presence_mask();
    buf.extend_from_slice(&mask.to_le_bytes());
    if let Some(v) = patch.position {
        for c in v {
            buf.extend_from_slice(&c.to_le_bytes());
        }
    }
    if let Some(v) = patch.euler_angles {
        for c in v {
            buf.extend_from_slice(&c.to_le_bytes());
        }
    }
    if let Some(v) = patch.fov {
        buf.extend_from_slice(&v.to_le_bytes());
    }
    if let Some(v) = patch.orthographic {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.orthographic_size {
        buf.extend_from_slice(&v.to_le_bytes());
    }
    if let Some(v) = patch.show_grid {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.show_selection_outline {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.show_selection_wire {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.show_colliders {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.show_markers {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.show_gizmos {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.show_skybox {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.show_fog {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.show_flares {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.show_particles {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.show_animated_materials {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.show_post_processing {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.effects_enabled {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.scene_lighting {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.scene_audio {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.is_2d {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.shading_mode {
        buf.extend_from_slice(&v.to_le_bytes());
    }
    if let Some(v) = patch.snap_enabled {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.move_snap {
        buf.extend_from_slice(&v.to_le_bytes());
    }
    if let Some(v) = patch.rotate_snap {
        buf.extend_from_slice(&v.to_le_bytes());
    }
    if let Some(v) = patch.scale_snap {
        buf.extend_from_slice(&v.to_le_bytes());
    }
    if let Some(v) = patch.fly_speed {
        buf.extend_from_slice(&v.to_le_bytes());
    }
    if let Some(v) = patch.lock_to_selected {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.render_both_viewports {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.render_scene_in_play_mode {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.native_overlay_owns_shortcuts {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.mute_audio {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.game_view_gizmos {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.game_view_display {
        buf.extend_from_slice(&v.to_le_bytes());
    }
    if let Some(v) = patch.game_viewport_width {
        buf.extend_from_slice(&v.to_le_bytes());
    }
    if let Some(v) = patch.game_viewport_height {
        buf.extend_from_slice(&v.to_le_bytes());
    }
    if let Some(v) = patch.scene_viewport_width {
        buf.extend_from_slice(&v.to_le_bytes());
    }
    if let Some(v) = patch.scene_viewport_height {
        buf.extend_from_slice(&v.to_le_bytes());
    }
    if let Some(ref s) = patch.tool {
        write_bin_str(buf, s);
    }
    if let Some(ref s) = patch.pivot_space {
        write_bin_str(buf, s);
    }
    if let Some(ref s) = patch.pivot_mode {
        write_bin_str(buf, s);
    }
    if let Some(v) = patch.viewport_mode {
        buf.push(v);
    }
    if let Some(v) = patch.grid_plane {
        buf.push(v);
    }
    if let Some(v) = patch.grid_offset {
        for c in v {
            buf.extend_from_slice(&c.to_le_bytes());
        }
    }
    if let Some(v) = patch.push_grid_to_selected {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.console_error_pause {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.show_navmesh {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.physics_debug_flags {
        buf.extend_from_slice(&v.to_le_bytes());
    }
    if let Some(v) = patch.show_occlusion {
        buf.push(u8::from(v));
    }
    if let Some(v) = patch.profiler_detailed_timing {
        buf.push(u8::from(v));
    }
}

/// Decodes a `"UBC1"` binary payload into an [`EditorCameraPatch`].
pub fn decode_editor_camera_patch(bytes: &[u8]) -> Result<EditorCameraPatch> {
    let mut r = BinReader::new(bytes);
    let magic = r.read_u32()?;
    if magic != MAGIC_CAMERA_PATCH {
        bail!("invalid camera patch magic: 0x{magic:08x}");
    }
    let mask = r.read_u64()?;
    let has = |idx: u32| (mask & (1u64 << idx)) != 0;
    let mut p = EditorCameraPatch::default();
    if has(0) {
        p.position = Some([r.read_f32()?, r.read_f32()?, r.read_f32()?]);
    }
    if has(1) {
        p.euler_angles = Some([r.read_f32()?, r.read_f32()?, r.read_f32()?]);
    }
    if has(2) {
        p.fov = Some(r.read_f32()?);
    }
    if has(3) {
        p.orthographic = Some(r.read_u8()? != 0);
    }
    if has(4) {
        p.orthographic_size = Some(r.read_f32()?);
    }
    if has(5) {
        p.show_grid = Some(r.read_u8()? != 0);
    }
    if has(6) {
        p.show_selection_outline = Some(r.read_u8()? != 0);
    }
    if has(7) {
        p.show_selection_wire = Some(r.read_u8()? != 0);
    }
    if has(8) {
        p.show_colliders = Some(r.read_u8()? != 0);
    }
    if has(9) {
        p.show_markers = Some(r.read_u8()? != 0);
    }
    if has(10) {
        p.show_gizmos = Some(r.read_u8()? != 0);
    }
    if has(11) {
        p.show_skybox = Some(r.read_u8()? != 0);
    }
    if has(12) {
        p.show_fog = Some(r.read_u8()? != 0);
    }
    if has(13) {
        p.show_flares = Some(r.read_u8()? != 0);
    }
    if has(14) {
        p.show_particles = Some(r.read_u8()? != 0);
    }
    if has(15) {
        p.show_animated_materials = Some(r.read_u8()? != 0);
    }
    if has(16) {
        p.show_post_processing = Some(r.read_u8()? != 0);
    }
    if has(17) {
        p.effects_enabled = Some(r.read_u8()? != 0);
    }
    if has(18) {
        p.scene_lighting = Some(r.read_u8()? != 0);
    }
    if has(19) {
        p.scene_audio = Some(r.read_u8()? != 0);
    }
    if has(20) {
        p.is_2d = Some(r.read_u8()? != 0);
    }
    if has(21) {
        p.shading_mode = Some(r.read_i32()?);
    }
    if has(22) {
        p.snap_enabled = Some(r.read_u8()? != 0);
    }
    if has(23) {
        p.move_snap = Some(r.read_f32()?);
    }
    if has(24) {
        p.rotate_snap = Some(r.read_f32()?);
    }
    if has(25) {
        p.scale_snap = Some(r.read_f32()?);
    }
    if has(26) {
        p.fly_speed = Some(r.read_f32()?);
    }
    if has(27) {
        p.lock_to_selected = Some(r.read_u8()? != 0);
    }
    if has(28) {
        p.render_both_viewports = Some(r.read_u8()? != 0);
    }
    if has(29) {
        p.render_scene_in_play_mode = Some(r.read_u8()? != 0);
    }
    if has(30) {
        p.native_overlay_owns_shortcuts = Some(r.read_u8()? != 0);
    }
    if has(31) {
        p.mute_audio = Some(r.read_u8()? != 0);
    }
    if has(32) {
        p.game_view_gizmos = Some(r.read_u8()? != 0);
    }
    if has(33) {
        p.game_view_display = Some(r.read_i32()?);
    }
    if has(34) {
        p.game_viewport_width = Some(r.read_i32()?);
    }
    if has(35) {
        p.game_viewport_height = Some(r.read_i32()?);
    }
    if has(36) {
        p.scene_viewport_width = Some(r.read_i32()?);
    }
    if has(37) {
        p.scene_viewport_height = Some(r.read_i32()?);
    }
    if has(38) {
        p.tool = Some(r.read_str()?);
    }
    if has(39) {
        p.pivot_space = Some(r.read_str()?);
    }
    if has(40) {
        p.pivot_mode = Some(r.read_str()?);
    }
    if has(41) {
        p.viewport_mode = Some(r.read_u8()?);
    }
    if has(42) {
        p.grid_plane = Some(r.read_u8()?);
    }
    if has(43) {
        p.grid_offset = Some([r.read_f32()?, r.read_f32()?, r.read_f32()?]);
    }
    if has(44) {
        p.push_grid_to_selected = Some(r.read_u8()? != 0);
    }
    if has(45) {
        p.console_error_pause = Some(r.read_u8()? != 0);
    }
    if has(46) {
        p.show_navmesh = Some(r.read_u8()? != 0);
    }
    if has(47) {
        p.physics_debug_flags = Some(r.read_u32()?);
    }
    if has(48) {
        p.show_occlusion = Some(r.read_u8()? != 0);
    }
    if has(49) {
        p.profiler_detailed_timing = Some(r.read_u8()? != 0);
    }
    if r.pos != r.bytes.len() {
        bail!("trailing bytes in EditorCameraPatch payload");
    }
    Ok(p)
}

/// Decoded result of `EditorGuiNativeBridge.ExecuteGuiOp` (`"UBR1"`).
#[derive(Clone, Debug, PartialEq)]
pub enum NativeOpResponse {
    Ok(Value),
    Err { code: String, message: String },
}

/// Single breadcrumb in the stage navigation trail (`MainStage > Prefab > Nested`).
#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct NativeStageBreadcrumb {
    pub name: String,
    pub asset_path: String,
    pub is_prefab: bool,
    pub is_read_only: bool,
    pub is_in_context: bool,
    pub is_dirty: bool,
}

/// Decoded binary editor status snapshot returned by `EditorGuiNativeBridge.ReadStatus` (`"UBS1"`).
#[derive(Clone, Debug, Default, PartialEq)]
pub struct NativeStatusSnapshot {
    pub phase: String,
    pub is_playing: bool,
    pub is_paused: bool,
    pub session_generation: u64,
    pub open_scenes: Value,
    pub undo: Value,
    pub editor_camera: Value,
    pub selected_ids: Vec<String>,
    pub active_selection_id: Option<String>,
    pub editor_tool: String,
    pub pivot_space: String,
    pub prefab_stage_asset_path: Option<String>,
    pub prefab_stage_read_only: bool,
    pub prefab_stage_dirty: bool,
    pub prefab_stage_in_context: bool,
    pub prefab_stage_context_mode: u8,
    pub prefab_stage_auto_save: bool,
    pub stage_breadcrumbs: Vec<NativeStageBreadcrumb>,
}

type FreeBufferFn = unsafe extern "system" fn(*mut u8);
type ReadBuf0Fn = unsafe extern "system" fn(*mut *mut u8, *mut i32) -> i32;
type ReadBuf1I32Fn = unsafe extern "system" fn(i32, *mut *mut u8, *mut i32) -> i32;
type ReadInspectorCustomGuiFn =
    unsafe extern "system" fn(*const i32, i32, f32, *mut *mut u8, *mut i32) -> i32;
type DispatchInspectorCustomGuiEventsFn =
    unsafe extern "system" fn(*const i32, i32, f32, *const u8, i32, *mut *mut u8, *mut i32) -> i32;
type ReadWindowRenderFn = unsafe extern "system" fn(i32, f32, f32, *mut *mut u8, *mut i32) -> i32;
type DispatchWindowEventsFn =
    unsafe extern "system" fn(i32, f32, f32, *const u8, i32, *mut *mut u8, *mut i32) -> i32;
type DispatchEventsFn =
    unsafe extern "system" fn(i32, *const u8, i32, *mut *mut u8, *mut i32) -> i32;
type ReadTransformFn = unsafe extern "system" fn(i32, *mut NativeTransformSnapshot) -> i32;
type ReadMultiTransformFn =
    unsafe extern "system" fn(*const i32, i32, *mut NativeMultiTransformSnapshot) -> i32;
type ReadPropsMultiFn =
    unsafe extern "system" fn(*const i32, i32, u8, *mut *mut u8, *mut i32) -> i32;
type ReadRuntimeStatsFn = unsafe extern "system" fn(*mut NativeRuntimeStats) -> i32;

/// Fixed-layout Transform snapshot matching `Unbound.Host.EditorGuiNativeBridge.NativeTransformSnapshot`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct NativeTransformSnapshot {
    pub valid: u8,
    pub _pad0: u8,
    pub _pad1: u8,
    pub _pad2: u8,
    pub local_position: [f32; 3],
    pub local_euler_angles: [f32; 3],
    pub local_scale: [f32; 3],
    pub world_position: [f32; 3],
    pub world_euler_angles: [f32; 3],
}

/// Fixed-layout multi-object Transform + GameObject header metadata snapshot matching
/// `Unbound.Host.EditorGuiNativeBridge.NativeMultiTransformSnapshot`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct NativeMultiTransformSnapshot {
    pub valid: u8,
    pub pos_mixed: u8,
    pub rot_mixed: u8,
    pub scale_mixed: u8,
    pub local_position: [f32; 3],
    pub local_euler_angles: [f32; 3],
    pub local_scale: [f32; 3],
    pub static_flags_and: u32,
    pub static_flags_or: u32,
    pub primary_local_file_id: i64,
    pub primary_instance_id: i32,
    pub icon_preset_id: i32,
}

/// Fixed-layout runtime & render stats matching `Unbound.Host.EditorGuiNativeBridge.NativeRuntimeStats`.
#[repr(C)]
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct NativeRuntimeStats {
    pub draw_calls: u32,
    pub batches: u32,
    pub set_pass_calls: u32,
    pub frame_count: u32,
    pub triangles: u64,
    pub vertices: u64,
    pub managed_heap_mb: f64,
    pub fps: f32,
    pub frame_time_ms: f32,
    pub delta_time_ms: f32,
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
    pub _pad_stats: u32,
    pub gc_alloc_bytes_frame: u64,
    pub native_memory_mb: f64,
    pub gc_reserved_mb: f64,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct NativeComponentSummary {
    pub id: String,
    pub instance_id: i32,
    pub type_name: String,
    pub short_name: String,
    pub enabled: Option<bool>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct NativeGameObjectNode {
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
    pub components: Vec<NativeComponentSummary>,
    pub children: Vec<NativeGameObjectNode>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct NativeSceneTree {
    pub name: String,
    pub path: String,
    pub is_loaded: bool,
    pub is_dirty: bool,
    pub is_active: bool,
    pub is_stage_isolated: bool,
    pub visibility_enabled: bool,
    pub picking_enabled: bool,
    pub roots: Vec<NativeGameObjectNode>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct NativeAssetEntry {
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
pub struct NativeSubAssetEntry {
    pub name: String,
    pub type_name: String,
    pub short_type: String,
    pub instance_id: i32,
    pub local_file_id: i64,
    pub object_id: String,
    pub asset_path: String,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct NativeThumbnailResult {
    pub path: String,
    pub sub_asset_id: i32,
    pub kind: String,
    pub texture_handle: u64,
    pub width: u32,
    pub height: u32,
    pub is_render_target: bool,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NativeSerializedProp {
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

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NativePropBlock {
    pub target_count: u32,
    pub primary_instance_id: i32,
    pub primary_local_file_id: i64,
    pub is_debug_mode: bool,
    pub props: Vec<NativeSerializedProp>,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NativeGuiTextureRef {
    pub handle: u64,
    pub width: u32,
    pub height: u32,
    pub uv: [f32; 4],
    pub tint: [f32; 4],
    pub channel_mask: u8,
    pub mip_level: u8,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NativeGuiMesh {
    pub positions: Vec<[f32; 2]>,
    pub colors: Vec<[u8; 4]>,
    pub indices: Vec<u32>,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NativeGuiCmd {
    pub id: String,
    pub kind: String,
    pub label: String,
    pub text: String,
    pub tooltip: String,
    pub value: Value,
    pub min: Option<f64>,
    pub max: Option<f64>,
    pub options: Vec<String>,
    pub message_type: Option<String>,
    pub enabled: bool,
    pub bold: bool,
    pub indent: i32,
    pub object_type: String,
    pub rect: Option<[f32; 4]>,
    pub texture: Option<NativeGuiTextureRef>,
    pub color: Option<[f32; 4]>,
    pub stroke_color: Option<[f32; 4]>,
    pub thickness: f32,
    pub points: Vec<[f32; 2]>,
    pub corner_radii: [f32; 4],
    pub font_size: f32,
    pub text_align: u8,
    pub italic: bool,
    pub wrap: bool,
    pub border_widths: Option<[f32; 4]>,
    pub border_colors: Option<[[f32; 4]; 4]>,
    pub mesh: Option<NativeGuiMesh>,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NativeGuiEvent {
    pub control_id: String,
    pub kind: String,
    pub value: Value,
}

#[derive(Clone, Debug, Default, PartialEq)]
pub struct NativeGuiStreamSnapshot {
    pub has_custom_editor: bool,
    pub editor_type: Option<String>,
    pub title: String,
    pub commands: Vec<NativeGuiCmd>,
    pub error: Option<String>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
pub struct NativeCustomWindowMeta {
    pub window_id: String,
    pub instance_id: i32,
    pub type_name: String,
    pub title: String,
}

/// Bound native function pointers into `Unbound.Host.EditorGuiNativeBridge`.
pub struct EditorGuiFfi {
    free_buffer: FreeBufferFn,
    read_hierarchy: ReadBuf0Fn,
    read_asset_list: ReadBuf1I32Fn,
    read_transform: ReadTransformFn,
    read_multi_transform: ReadMultiTransformFn,
    read_component_properties: ReadBuf1I32Fn,
    read_component_properties_multi: ReadPropsMultiFn,
    read_inspector_custom_gui: ReadInspectorCustomGuiFn,
    dispatch_inspector_custom_gui_events: DispatchInspectorCustomGuiEventsFn,
    read_custom_windows: ReadBuf0Fn,
    read_custom_window_render: ReadWindowRenderFn,
    dispatch_custom_window_events: DispatchWindowEventsFn,
    read_runtime_stats: ReadRuntimeStatsFn,
    read_status: ReadBuf0Fn,
    execute_gui_op: DispatchEventsFn,
}

impl EditorGuiFfi {
    pub fn bind(runtime: &ManagedRuntime) -> Result<Self> {
        unsafe {
            Ok(Self {
                free_buffer: runtime.function(BRIDGE_TYPE, "FreeBuffer")?,
                read_hierarchy: runtime.function(BRIDGE_TYPE, "ReadHierarchy")?,
                read_asset_list: runtime.function(BRIDGE_TYPE, "ReadAssetList")?,
                read_transform: runtime.function(BRIDGE_TYPE, "ReadTransform")?,
                read_multi_transform: runtime.function(BRIDGE_TYPE, "ReadMultiTransform")?,
                read_component_properties: runtime
                    .function(BRIDGE_TYPE, "ReadComponentProperties")?,
                read_component_properties_multi: runtime
                    .function(BRIDGE_TYPE, "ReadComponentPropertiesMulti")?,
                read_inspector_custom_gui: runtime
                    .function(BRIDGE_TYPE, "ReadInspectorCustomGui")?,
                dispatch_inspector_custom_gui_events: runtime
                    .function(BRIDGE_TYPE, "DispatchInspectorCustomGuiEvents")?,
                read_custom_windows: runtime.function(BRIDGE_TYPE, "ReadCustomWindows")?,
                read_custom_window_render: runtime
                    .function(BRIDGE_TYPE, "ReadCustomWindowRender")?,
                dispatch_custom_window_events: runtime
                    .function(BRIDGE_TYPE, "DispatchCustomWindowEvents")?,
                read_runtime_stats: runtime.function(BRIDGE_TYPE, "ReadRuntimeStats")?,
                read_status: runtime.function(BRIDGE_TYPE, "ReadStatus")?,
                execute_gui_op: runtime.function(BRIDGE_TYPE, "ExecuteGuiOp")?,
            })
        }
    }

    fn take_buffer<T>(
        &self,
        ptr: *mut u8,
        len: i32,
        decode: impl FnOnce(&[u8]) -> Result<T>,
    ) -> Result<T> {
        let slice = if ptr.is_null() || len <= 0 {
            &[][..]
        } else {
            unsafe { std::slice::from_raw_parts(ptr, len as usize) }
        };
        let res = decode(slice);
        if !ptr.is_null() {
            unsafe { (self.free_buffer)(ptr) };
        }
        res
    }

    pub fn read_hierarchy(&self) -> Result<Vec<NativeSceneTree>> {
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe { (self.read_hierarchy)(&mut ptr, &mut len) };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ReadHierarchy returned {rc}");
        }
        self.take_buffer(ptr, len, decode_hierarchy)
    }

    pub fn read_asset_list(&self, limit: i32) -> Result<Vec<NativeAssetEntry>> {
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe { (self.read_asset_list)(limit, &mut ptr, &mut len) };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ReadAssetList returned {rc}");
        }
        self.take_buffer(ptr, len, decode_asset_list)
    }

    pub fn read_transform(&self, instance_id: i32) -> Result<Option<NativeTransformSnapshot>> {
        let mut snap = NativeTransformSnapshot::default();
        let rc = unsafe { (self.read_transform)(instance_id, &mut snap) };
        if rc != 0 {
            bail!("EditorGuiNativeBridge.ReadTransform returned {rc}");
        }
        Ok((snap.valid != 0).then_some(snap))
    }

    pub fn read_multi_transform(
        &self,
        go_ids: &[i32],
    ) -> Result<Option<NativeMultiTransformSnapshot>> {
        if go_ids.is_empty() {
            return Ok(None);
        }
        let mut snap = NativeMultiTransformSnapshot::default();
        let rc = unsafe {
            (self.read_multi_transform)(
                go_ids.as_ptr(),
                go_ids.len().min(i32::MAX as usize) as i32,
                &mut snap,
            )
        };
        if rc != 0 {
            bail!("EditorGuiNativeBridge.ReadMultiTransform returned {rc}");
        }
        Ok((snap.valid != 0).then_some(snap))
    }

    pub fn read_component_properties(&self, instance_id: i32) -> Result<Vec<NativeSerializedProp>> {
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe { (self.read_component_properties)(instance_id, &mut ptr, &mut len) };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ReadComponentProperties returned {rc}");
        }
        self.take_buffer(ptr, len, decode_component_properties)
    }

    pub fn read_component_properties_multi(
        &self,
        instance_ids: &[i32],
        debug_mode: bool,
    ) -> Result<NativePropBlock> {
        if instance_ids.is_empty() {
            return Ok(NativePropBlock::default());
        }
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe {
            (self.read_component_properties_multi)(
                instance_ids.as_ptr(),
                instance_ids.len().min(i32::MAX as usize) as i32,
                u8::from(debug_mode),
                &mut ptr,
                &mut len,
            )
        };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ReadComponentPropertiesMulti returned {rc}");
        }
        self.take_buffer(ptr, len, decode_component_properties_block)
    }

    pub fn read_inspector_custom_gui(
        &self,
        instance_ids: &[i32],
        view_width: f32,
    ) -> Result<NativeGuiStreamSnapshot> {
        if instance_ids.is_empty() {
            return Ok(NativeGuiStreamSnapshot::default());
        }
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe {
            (self.read_inspector_custom_gui)(
                instance_ids.as_ptr(),
                instance_ids.len().min(i32::MAX as usize) as i32,
                view_width,
                &mut ptr,
                &mut len,
            )
        };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ReadInspectorCustomGui returned {rc}");
        }
        self.take_buffer(ptr, len, decode_gui_stream)
    }

    pub fn dispatch_inspector_custom_gui_events(
        &self,
        instance_ids: &[i32],
        view_width: f32,
        events: &[NativeGuiEvent],
    ) -> Result<NativeGuiStreamSnapshot> {
        if instance_ids.is_empty() {
            return Ok(NativeGuiStreamSnapshot::default());
        }
        let encoded = encode_gui_events(events);
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe {
            (self.dispatch_inspector_custom_gui_events)(
                instance_ids.as_ptr(),
                instance_ids.len().min(i32::MAX as usize) as i32,
                view_width,
                encoded.as_ptr(),
                encoded.len() as i32,
                &mut ptr,
                &mut len,
            )
        };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.DispatchInspectorCustomGuiEvents returned {rc}");
        }
        self.take_buffer(ptr, len, decode_gui_stream)
    }

    pub fn read_custom_windows(&self) -> Result<Vec<NativeCustomWindowMeta>> {
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe { (self.read_custom_windows)(&mut ptr, &mut len) };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ReadCustomWindows returned {rc}");
        }
        self.take_buffer(ptr, len, decode_custom_windows)
    }

    pub fn read_custom_window_render(
        &self,
        instance_id: i32,
        width: f32,
        height: f32,
    ) -> Result<NativeGuiStreamSnapshot> {
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe {
            (self.read_custom_window_render)(instance_id, width, height, &mut ptr, &mut len)
        };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ReadCustomWindowRender returned {rc}");
        }
        self.take_buffer(ptr, len, decode_gui_stream)
    }

    pub fn dispatch_custom_window_events(
        &self,
        instance_id: i32,
        width: f32,
        height: f32,
        events: &[NativeGuiEvent],
    ) -> Result<NativeGuiStreamSnapshot> {
        let encoded = encode_gui_events(events);
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe {
            (self.dispatch_custom_window_events)(
                instance_id,
                width,
                height,
                encoded.as_ptr(),
                encoded.len() as i32,
                &mut ptr,
                &mut len,
            )
        };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.DispatchCustomWindowEvents returned {rc}");
        }
        self.take_buffer(ptr, len, decode_gui_stream)
    }

    pub fn read_runtime_stats(&self) -> Result<NativeRuntimeStats> {
        let mut stats = NativeRuntimeStats::default();
        let rc = unsafe { (self.read_runtime_stats)(&mut stats) };
        if rc != 0 {
            bail!("EditorGuiNativeBridge.ReadRuntimeStats returned {rc}");
        }
        Ok(stats)
    }

    pub fn read_status(&self) -> Result<NativeStatusSnapshot> {
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe { (self.read_status)(&mut ptr, &mut len) };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ReadStatus returned {rc}");
        }
        self.take_buffer(ptr, len, decode_status)
    }

    pub fn execute_op(&self, op: GuiOpCode, req_bytes: &[u8]) -> Result<NativeOpResponse> {
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let req_ptr = if req_bytes.is_empty() {
            std::ptr::null()
        } else {
            req_bytes.as_ptr()
        };
        let rc = unsafe {
            (self.execute_gui_op)(
                op as i32,
                req_ptr,
                req_bytes.len().min(i32::MAX as usize) as i32,
                &mut ptr,
                &mut len,
            )
        };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ExecuteGuiOp({op:?}) returned {rc}");
        }
        self.take_buffer(ptr, len, decode_op_response)
    }

    /// Reads the Editor `[MenuItem]` catalog with parsed binary shortcut chords (`UBR1\0` + `UBM1`,
    /// zero JSON).
    pub fn read_menu_list(&self, include_disabled: bool) -> Result<Vec<NativeMenuItem>> {
        let mut w = BinOpWriter::new();
        w.write_bool(include_disabled);
        let req_bytes = w.finish();
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe {
            (self.execute_gui_op)(
                GuiOpCode::MenuList as i32,
                req_bytes.as_ptr(),
                req_bytes.len().min(i32::MAX as usize) as i32,
                &mut ptr,
                &mut len,
            )
        };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ExecuteGuiOp(MenuList) returned {rc}");
        }
        self.take_buffer(ptr, len, decode_menu_list)
    }

    /// Reads an asset's strongly typed importer / asset payload over binary `UBI1` (zero JSON).
    pub fn read_importer(&self, asset_path: &str) -> Result<NativeImporterData> {
        let mut w = BinOpWriter::new();
        w.write_str(asset_path);
        let req_bytes = w.finish();
        self.execute_ubi1_op(GuiOpCode::ImporterGet, &req_bytes)
    }

    /// Applies typed importer edits (or Extract Materials / Textures) over binary `UBI1` and
    /// returns the refreshed `NativeImporterData` after `SaveAndReimport` (zero JSON).
    pub fn apply_importer(
        &self,
        data: &NativeImporterData,
        action: ImporterApplyAction,
    ) -> Result<NativeImporterData> {
        let req_bytes = encode_ubi1(data, action);
        self.execute_ubi1_op(GuiOpCode::ImporterApply, &req_bytes)
    }

    fn execute_ubi1_op(&self, op: GuiOpCode, req_bytes: &[u8]) -> Result<NativeImporterData> {
        let mut ptr = std::ptr::null_mut();
        let mut len = 0i32;
        let rc = unsafe {
            (self.execute_gui_op)(
                op as i32,
                req_bytes.as_ptr(),
                req_bytes.len().min(i32::MAX as usize) as i32,
                &mut ptr,
                &mut len,
            )
        };
        if rc != 0 {
            if !ptr.is_null() {
                unsafe { (self.free_buffer)(ptr) };
            }
            bail!("EditorGuiNativeBridge.ExecuteGuiOp({op:?}) returned {rc}");
        }
        self.take_buffer(ptr, len, |slice| {
            if slice.len() >= 4 {
                let magic = u32::from_le_bytes([slice[0], slice[1], slice[2], slice[3]]);
                if magic == MAGIC_OP_RESP {
                    match decode_op_response(slice)? {
                        NativeOpResponse::Err { code, message } => {
                            bail!("{code}: {message}");
                        }
                        NativeOpResponse::Ok(_) => {
                            bail!("unexpected UBR1 Ok payload for {op:?}");
                        }
                    }
                }
            }
            decode_ubi1(slice)
        })
    }
}

// ── Binary Decoders ─────────────────────────────────────────────────────────────────────────────

struct BinReader<'a> {
    bytes: &'a [u8],
    pos: usize,
}

impl<'a> BinReader<'a> {
    fn new(bytes: &'a [u8]) -> Self {
        Self { bytes, pos: 0 }
    }

    fn read_bytes(&mut self, n: usize) -> Result<&'a [u8]> {
        let end = self
            .pos
            .checked_add(n)
            .ok_or_else(|| anyhow::anyhow!("binary stream overflow"))?;
        if end > self.bytes.len() {
            bail!(
                "unexpected EOF in EditorGuiNativeBridge binary stream (need {n} at {}, len {})",
                self.pos,
                self.bytes.len()
            );
        }
        let slice = &self.bytes[self.pos..end];
        self.pos = end;
        Ok(slice)
    }

    fn read_u8(&mut self) -> Result<u8> {
        Ok(self.read_bytes(1)?[0])
    }

    fn read_u16(&mut self) -> Result<u16> {
        let b = self.read_bytes(2)?;
        Ok(u16::from_le_bytes([b[0], b[1]]))
    }

    fn read_f32(&mut self) -> Result<f32> {
        let b = self.read_bytes(4)?;
        Ok(f32::from_le_bytes([b[0], b[1], b[2], b[3]]))
    }

    fn read_i32(&mut self) -> Result<i32> {
        let b = self.read_bytes(4)?;
        Ok(i32::from_le_bytes([b[0], b[1], b[2], b[3]]))
    }

    fn read_u32(&mut self) -> Result<u32> {
        let b = self.read_bytes(4)?;
        Ok(u32::from_le_bytes([b[0], b[1], b[2], b[3]]))
    }

    fn read_i64(&mut self) -> Result<i64> {
        let b = self.read_bytes(8)?;
        Ok(i64::from_le_bytes([
            b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7],
        ]))
    }

    fn read_u64(&mut self) -> Result<u64> {
        let b = self.read_bytes(8)?;
        Ok(u64::from_le_bytes([
            b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7],
        ]))
    }

    fn read_f64(&mut self) -> Result<f64> {
        let b = self.read_bytes(8)?;
        Ok(f64::from_le_bytes([
            b[0], b[1], b[2], b[3], b[4], b[5], b[6], b[7],
        ]))
    }

    fn read_str(&mut self) -> Result<String> {
        let len = self.read_u32()? as usize;
        if len == 0 {
            return Ok(String::new());
        }
        let b = self.read_bytes(len)?;
        Ok(String::from_utf8_lossy(b).into_owned())
    }

    fn read_string_table(&mut self) -> Result<Vec<String>> {
        let count = self.read_u32()? as usize;
        let mut out = Vec::with_capacity(count.min(4096));
        for _ in 0..count {
            out.push(self.read_str()?);
        }
        Ok(out)
    }

    fn read_value(&mut self, depth: usize) -> Result<Value> {
        if depth > MAX_VALUE_DEPTH {
            bail!("binary value nesting depth exceeded");
        }
        match self.read_u8()? {
            VAL_NULL => Ok(Value::Null),
            VAL_BOOL => Ok(Value::Bool(self.read_u8()? != 0)),
            VAL_I64 => Ok(Value::Number(Number::from(self.read_i64()?))),
            VAL_F64 => {
                let v = self.read_f64()?;
                Ok(Number::from_f64(v)
                    .map(Value::Number)
                    .unwrap_or(Value::Null))
            }
            VAL_STRING => Ok(Value::String(self.read_str()?)),
            VAL_ARRAY => {
                let count = self.read_u32()? as usize;
                let mut arr = Vec::with_capacity(count.min(1024));
                for _ in 0..count {
                    arr.push(self.read_value(depth + 1)?);
                }
                Ok(Value::Array(arr))
            }
            VAL_OBJECT => {
                let count = self.read_u32()? as usize;
                let mut map = Map::with_capacity(count.min(64));
                for _ in 0..count {
                    let k = self.read_str()?;
                    let v = self.read_value(depth + 1)?;
                    map.insert(k, v);
                }
                Ok(Value::Object(map))
            }
            other => bail!("unknown binary value tag {other}"),
        }
    }
}

pub fn decode_hierarchy(bytes: &[u8]) -> Result<Vec<NativeSceneTree>> {
    if bytes.is_empty() {
        return Ok(Vec::new());
    }
    let mut r = BinReader::new(bytes);
    let magic = r.read_u32()?;
    let is_v2 = match magic {
        MAGIC_HIERARCHY => false,
        MAGIC_HIERARCHY_V2 => true,
        _ => bail!("invalid hierarchy binary magic: 0x{magic:08x}"),
    };
    let session_gen = r.read_u64()?;
    let (is_stage_isolated, visibility_enabled, picking_enabled) = if is_v2 {
        let hf = r.read_u8()?;
        ((hf & 1) != 0, (hf & 2) != 0, (hf & 4) != 0)
    } else {
        (false, true, true)
    };
    let strings = r.read_string_table()?;
    let scene_count = r.read_u32()? as usize;
    let mut scenes = Vec::with_capacity(scene_count.min(64));
    for _ in 0..scene_count {
        let name = r.read_str()?;
        let path = r.read_str()?;
        let s_flags = r.read_u8()?;
        let root_count = r.read_u32()? as usize;
        let mut roots = Vec::with_capacity(root_count.min(4096));
        for _ in 0..root_count {
            roots.push(decode_go_node(&mut r, session_gen, &strings, "", 0, is_v2)?);
        }
        scenes.push(NativeSceneTree {
            name,
            path,
            is_loaded: (s_flags & 1) != 0,
            is_dirty: (s_flags & 2) != 0,
            is_active: (s_flags & 4) != 0,
            is_stage_isolated,
            visibility_enabled,
            picking_enabled,
            roots,
        });
    }
    Ok(scenes)
}

fn decode_go_node(
    r: &mut BinReader<'_>,
    session_gen: u64,
    strings: &[String],
    parent_path: &str,
    depth: usize,
    is_v2: bool,
) -> Result<NativeGameObjectNode> {
    if depth > MAX_HIERARCHY_DEPTH {
        bail!("hierarchy binary nesting depth exceeded ({MAX_HIERARCHY_DEPTH})");
    }
    let instance_id = r.read_i32()?;
    let name = r.read_str()?;
    let tag_idx = r.read_u32()? as usize;
    let tag = strings
        .get(tag_idx)
        .cloned()
        .unwrap_or_else(|| "Untagged".into());
    let layer = r.read_i32()?;
    let flags = r.read_u8()?;
    let vis_flags = if is_v2 { r.read_u8()? } else { 0 };
    let prefab_idx = r.read_u32()?;
    let prefab_asset_path = if prefab_idx == u32::MAX {
        None
    } else {
        strings.get(prefab_idx as usize).cloned()
    };

    let path = if parent_path.is_empty() {
        name.clone()
    } else {
        let mut p = String::with_capacity(parent_path.len() + 1 + name.len());
        p.push_str(parent_path);
        p.push('/');
        p.push_str(&name);
        p
    };

    let comp_count = r.read_u32()? as usize;
    let mut components = Vec::with_capacity(comp_count.min(64));
    for _ in 0..comp_count {
        let cid = r.read_i32()?;
        let type_idx = r.read_u32()? as usize;
        let type_name = strings
            .get(type_idx)
            .cloned()
            .unwrap_or_else(|| "Component".into());
        let short_name = type_name
            .rsplit('.')
            .next()
            .unwrap_or(&type_name)
            .to_string();
        let enabled = match r.read_u8()? {
            1 => Some(false),
            2 => Some(true),
            _ => None,
        };
        components.push(NativeComponentSummary {
            id: format!("comp:{session_gen}:{cid}"),
            instance_id: cid,
            type_name,
            short_name,
            enabled,
        });
    }

    let child_count = r.read_u32()? as usize;
    let mut children = Vec::with_capacity(child_count.min(256));
    for _ in 0..child_count {
        children.push(decode_go_node(
            r,
            session_gen,
            strings,
            &path,
            depth + 1,
            is_v2,
        )?);
    }

    Ok(NativeGameObjectNode {
        id: format!("go:{session_gen}:{instance_id}"),
        instance_id: i64::from(instance_id),
        name,
        path,
        active_self: (flags & 1) != 0,
        active_in_hierarchy: (flags & 2) != 0,
        tag,
        layer,
        is_static: (flags & 4) != 0,
        is_prefab_instance: (flags & 8) != 0 || prefab_asset_path.is_some(),
        is_prefab_root: (flags & 16) != 0,
        is_prefab_variant: (flags & 32) != 0,
        is_added_gameobject_override: (flags & 64) != 0,
        is_prefab_asset_missing: (flags & 128) != 0,
        prefab_asset_path,
        has_prefab_overrides: false,
        is_hidden_in_scene: (vis_flags & 1) != 0,
        is_hidden_by_parent: (vis_flags & 2) != 0,
        has_hidden_descendants: (vis_flags & 4) != 0,
        is_picking_disabled: (vis_flags & 8) != 0,
        is_picking_disabled_by_parent: (vis_flags & 16) != 0,
        has_picking_disabled_descendants: (vis_flags & 32) != 0,
        components,
        children,
    })
}

pub fn decode_asset_list(bytes: &[u8]) -> Result<Vec<NativeAssetEntry>> {
    if bytes.is_empty() {
        return Ok(Vec::new());
    }
    let mut r = BinReader::new(bytes);
    let magic = r.read_u32()?;
    let is_v2 = match magic {
        MAGIC_ASSETS => false,
        MAGIC_ASSETS_V2 => true,
        _ => bail!("invalid asset list binary magic: 0x{magic:08x}"),
    };
    let strings = r.read_string_table()?;
    let count = r.read_u32()? as usize;
    let mut assets = Vec::with_capacity(count.min(8192));
    for _ in 0..count {
        let path = r.read_str()?;
        let guid = r.read_str()?;
        let type_idx = r.read_u32()? as usize;
        let flags = r.read_u8()?;
        let is_folder = (flags & 1) != 0;
        let has_sub_assets = is_v2 && (flags & 2) != 0;
        let labels = if is_v2 {
            let label_count = r.read_u8()? as usize;
            let mut out = Vec::with_capacity(label_count);
            for _ in 0..label_count {
                let lbl_idx = r.read_u32()? as usize;
                if let Some(lbl) = strings.get(lbl_idx)
                    && !lbl.is_empty()
                {
                    out.push(lbl.clone());
                }
            }
            out
        } else {
            Vec::new()
        };
        let asset_type = strings
            .get(type_idx)
            .cloned()
            .unwrap_or_else(|| "Object".into());
        let short_type = asset_type
            .rsplit('.')
            .next()
            .unwrap_or(&asset_type)
            .to_string();
        let name = path.rsplit('/').next().unwrap_or(&path).to_string();
        let parent_folder = path
            .rsplit_once('/')
            .map(|(p, _)| p.to_string())
            .unwrap_or_default();
        assets.push(NativeAssetEntry {
            path,
            name,
            guid,
            asset_type,
            short_type,
            is_folder,
            has_sub_assets,
            parent_folder,
            labels,
        });
    }
    Ok(assets)
}

pub fn decode_component_properties(bytes: &[u8]) -> Result<Vec<NativeSerializedProp>> {
    Ok(decode_component_properties_block(bytes)?.props)
}

pub fn decode_component_properties_block(bytes: &[u8]) -> Result<NativePropBlock> {
    if bytes.is_empty() {
        return Ok(NativePropBlock::default());
    }
    let mut r = BinReader::new(bytes);
    let magic = r.read_u32()?;
    if magic == MAGIC_PROPS_V1 {
        let count = r.read_u32()? as usize;
        let mut props = Vec::with_capacity(count.min(512));
        for _ in 0..count {
            let property_path = r.read_str()?;
            let name = r.read_str()?;
            let property_type = r.read_str()?;
            let type_name = r.read_str()?;
            let is_array = r.read_u8()? != 0;
            let value = r.read_value(0)?;
            props.push(NativeSerializedProp {
                property_path,
                name,
                property_type,
                type_name,
                is_array,
                value,
                ..Default::default()
            });
        }
        return Ok(NativePropBlock {
            target_count: 1,
            props,
            ..Default::default()
        });
    }
    if magic != MAGIC_PROPS {
        bail!("invalid component properties binary magic: 0x{magic:08x}");
    }

    let target_count = r.read_u32()?;
    let primary_instance_id = r.read_i32()?;
    let primary_local_file_id = r.read_i64()?;
    let block_flags = r.read_u8()?;
    let is_debug_mode = (block_flags & 1) != 0;
    let count = r.read_u32()? as usize;
    let mut props = Vec::with_capacity(count.min(512));
    for _ in 0..count {
        let property_path = r.read_str()?;
        let name = r.read_str()?;
        let property_type = r.read_str()?;
        let type_name = r.read_str()?;
        let prop_flags = r.read_u8()?;
        let attr_mask = r.read_u16()?;

        let mut headers = Vec::new();
        if (attr_mask & (1 << 0)) != 0 {
            let h_count = r.read_u16()? as usize;
            headers.reserve(h_count.min(16));
            for _ in 0..h_count {
                headers.push(r.read_str()?);
            }
        }
        let space_height = if (attr_mask & (1 << 1)) != 0 {
            Some(r.read_f32()?)
        } else {
            None
        };
        let tooltip = if (attr_mask & (1 << 2)) != 0 {
            Some(r.read_str()?)
        } else {
            None
        };
        let range = if (attr_mask & (1 << 3)) != 0 {
            let min = r.read_f32()?;
            let max = r.read_f32()?;
            Some((min, max))
        } else {
            None
        };
        let min_value = if (attr_mask & (1 << 4)) != 0 {
            Some(r.read_f32()?)
        } else {
            None
        };
        let text_area = if (attr_mask & (1 << 5)) != 0 {
            let min_lines = r.read_i32()?;
            let max_lines = r.read_i32()?;
            Some((min_lines, max_lines))
        } else {
            None
        };
        let color_usage = if (attr_mask & (1 << 6)) != 0 {
            let cu_flags = r.read_u8()?;
            Some(((cu_flags & 1) != 0, (cu_flags & 2) != 0))
        } else {
            None
        };
        let formerly_serialized_as = if (attr_mask & (1 << 7)) != 0 {
            Some(r.read_str()?)
        } else {
            None
        };
        let (managed_ref_base_type, managed_ref_current_type) = if (attr_mask & (1 << 8)) != 0 {
            let base = r.read_str()?;
            let cur = r.read_str()?;
            (
                (!base.is_empty()).then_some(base),
                (!cur.is_empty()).then_some(cur),
            )
        } else {
            (None, None)
        };
        let inspector_name = if (attr_mask & (1 << 9)) != 0 {
            Some(r.read_str()?)
        } else {
            None
        };

        let value = r.read_value(0)?;
        props.push(NativeSerializedProp {
            property_path,
            name,
            property_type,
            type_name,
            is_array: (prop_flags & (1 << 0)) != 0,
            has_multiple_different_values: (prop_flags & (1 << 1)) != 0,
            is_hidden_in_inspector: (prop_flags & (1 << 2)) != 0,
            is_flags_enum: (prop_flags & (1 << 3)) != 0,
            is_serialize_reference: (prop_flags & (1 << 4)) != 0,
            is_read_only: (prop_flags & (1 << 5)) != 0,
            is_delayed: (prop_flags & (1 << 6)) != 0,
            headers,
            space_height,
            tooltip,
            range,
            min_value,
            text_area,
            color_usage,
            formerly_serialized_as,
            managed_ref_base_type,
            managed_ref_current_type,
            inspector_name,
            value,
        });
    }
    Ok(NativePropBlock {
        target_count,
        primary_instance_id,
        primary_local_file_id,
        is_debug_mode,
        props,
    })
}

pub fn decode_gui_stream(bytes: &[u8]) -> Result<NativeGuiStreamSnapshot> {
    if bytes.is_empty() {
        return Ok(NativeGuiStreamSnapshot::default());
    }
    let mut r = BinReader::new(bytes);
    let magic = r.read_u32()?;
    let is_v2 = match magic {
        MAGIC_GUI_STREAM => false,
        MAGIC_GUI_STREAM_V2 => true,
        _ => bail!("invalid GUI stream binary magic: 0x{magic:08x}"),
    };
    let has_custom_editor = r.read_u8()? != 0;
    let editor_type = r.read_str()?;
    let title = r.read_str()?;
    let error = r.read_str()?;
    let count = r.read_u32()? as usize;
    let mut commands = Vec::with_capacity(count.min(512));
    for _ in 0..count {
        let id = r.read_str()?;
        let kind = r.read_str()?;
        let label = r.read_str()?;
        let text = r.read_str()?;
        let tooltip = r.read_str()?;
        let value = r.read_value(0)?;
        let opt_flags = r.read_u8()?;
        let ext_flags = if is_v2 { r.read_u8()? } else { 0 };
        let min = if (opt_flags & 1) != 0 {
            Some(r.read_f64()?)
        } else {
            None
        };
        let max = if (opt_flags & 2) != 0 {
            Some(r.read_f64()?)
        } else {
            None
        };
        let enabled = (opt_flags & 4) != 0;
        let bold = (opt_flags & 8) != 0;
        let indent = r.read_i32()?;
        let message_type = r.read_str()?;
        let object_type = r.read_str()?;
        let opt_count = r.read_u32()? as usize;
        let mut options = Vec::with_capacity(opt_count.min(128));
        for _ in 0..opt_count {
            options.push(r.read_str()?);
        }
        let rect = if (opt_flags & 16) != 0 {
            Some([r.read_f32()?, r.read_f32()?, r.read_f32()?, r.read_f32()?])
        } else {
            None
        };
        let texture = if (opt_flags & 32) != 0 {
            let handle = r.read_u64()?;
            let width = r.read_u32()?;
            let height = r.read_u32()?;
            let uv = [r.read_f32()?, r.read_f32()?, r.read_f32()?, r.read_f32()?];
            let tint = [r.read_f32()?, r.read_f32()?, r.read_f32()?, r.read_f32()?];
            let channel_mask = r.read_u8()?;
            let mip_level = r.read_u8()?;
            Some(NativeGuiTextureRef {
                handle,
                width,
                height,
                uv,
                tint,
                channel_mask,
                mip_level,
            })
        } else {
            None
        };
        let (color, stroke_color, thickness) = if (opt_flags & 64) != 0 {
            let col = [r.read_f32()?, r.read_f32()?, r.read_f32()?, r.read_f32()?];
            let stroke = [r.read_f32()?, r.read_f32()?, r.read_f32()?, r.read_f32()?];
            let thick = r.read_f32()?;
            (Some(col), Some(stroke), thick)
        } else {
            (None, None, 1.0)
        };
        let points = if (opt_flags & 128) != 0 {
            let pt_count = (r.read_u32()? as usize).min(16384);
            let mut pts = Vec::with_capacity(pt_count.min(256));
            for _ in 0..pt_count {
                pts.push([r.read_f32()?, r.read_f32()?]);
            }
            pts
        } else {
            Vec::new()
        };
        let corner_radii = if (ext_flags & 1) != 0 {
            [r.read_f32()?, r.read_f32()?, r.read_f32()?, r.read_f32()?]
        } else {
            [0.0; 4]
        };
        let (font_size, text_align, italic, wrap) = if (ext_flags & 2) != 0 {
            let fs = r.read_f32()?;
            let align = r.read_u8()?;
            let tflags = r.read_u8()?;
            (fs, align, (tflags & 1) != 0, (tflags & 2) != 0)
        } else {
            (0.0, 3, false, false)
        };
        let mesh = if (ext_flags & 4) != 0 {
            let vert_count = r.read_u32()? as usize;
            if vert_count > 65536 {
                bail!("GUI stream mesh vertex count {vert_count} exceeds limit 65536");
            }
            let mut positions = Vec::with_capacity(vert_count.min(1024));
            let mut colors = Vec::with_capacity(vert_count.min(1024));
            for _ in 0..vert_count {
                positions.push([r.read_f32()?, r.read_f32()?]);
                colors.push([r.read_u8()?, r.read_u8()?, r.read_u8()?, r.read_u8()?]);
            }
            let idx_count = r.read_u32()? as usize;
            if idx_count > 196608 {
                bail!("GUI stream mesh index count {idx_count} exceeds limit 196608");
            }
            let mut indices = Vec::with_capacity(idx_count.min(2048));
            for _ in 0..idx_count {
                indices.push(r.read_u32()?);
            }
            Some(NativeGuiMesh {
                positions,
                colors,
                indices,
            })
        } else {
            None
        };
        let (border_widths, border_colors) = if (ext_flags & 8) != 0 {
            let bw = [r.read_f32()?, r.read_f32()?, r.read_f32()?, r.read_f32()?];
            let mut bc = [[0.0f32; 4]; 4];
            for side in &mut bc {
                *side = [r.read_f32()?, r.read_f32()?, r.read_f32()?, r.read_f32()?];
            }
            (Some(bw), Some(bc))
        } else {
            (None, None)
        };
        commands.push(NativeGuiCmd {
            id,
            kind,
            label,
            text,
            tooltip,
            value,
            min,
            max,
            options,
            message_type: (!message_type.is_empty()).then_some(message_type),
            enabled,
            bold,
            indent,
            object_type,
            rect,
            texture,
            color,
            stroke_color,
            thickness,
            points,
            corner_radii,
            font_size,
            text_align,
            italic,
            wrap,
            border_widths,
            border_colors,
            mesh,
        });
    }
    Ok(NativeGuiStreamSnapshot {
        has_custom_editor,
        editor_type: (!editor_type.is_empty()).then_some(editor_type),
        title,
        commands,
        error: (!error.is_empty()).then_some(error),
    })
}

pub fn decode_custom_windows(bytes: &[u8]) -> Result<Vec<NativeCustomWindowMeta>> {
    if bytes.is_empty() {
        return Ok(Vec::new());
    }
    let mut r = BinReader::new(bytes);
    let magic = r.read_u32()?;
    if magic != MAGIC_WINDOWS {
        bail!("invalid custom windows binary magic: 0x{magic:08x}");
    }
    let session_gen = r.read_u64()?;
    let count = r.read_u32()? as usize;
    let mut windows = Vec::with_capacity(count.min(64));
    for _ in 0..count {
        let instance_id = r.read_i32()?;
        let type_name = r.read_str()?;
        let title = r.read_str()?;
        windows.push(NativeCustomWindowMeta {
            window_id: format!("win:{session_gen}:{instance_id}"),
            instance_id,
            type_name,
            title,
        });
    }
    Ok(windows)
}

pub fn encode_gui_events(events: &[NativeGuiEvent]) -> Vec<u8> {
    let mut buf = Vec::with_capacity(16 + events.len() * 32);
    buf.extend_from_slice(&MAGIC_EVENTS.to_le_bytes());
    buf.extend_from_slice(&(events.len() as u32).to_le_bytes());
    for ev in events {
        write_bin_str(&mut buf, &ev.control_id);
        write_bin_str(&mut buf, &ev.kind);
        write_bin_value(&mut buf, &ev.value, 0);
    }
    buf
}

/// Binary request builder for `EditorGuiNativeBridge.ExecuteGuiOp` (`"UBQ1"`).
#[derive(Clone, Debug)]
pub struct BinOpWriter {
    buf: Vec<u8>,
}

impl BinOpWriter {
    pub fn new() -> Self {
        let mut buf = Vec::with_capacity(64);
        buf.extend_from_slice(&MAGIC_OP_REQ.to_le_bytes());
        Self { buf }
    }

    pub fn write_u8(&mut self, v: u8) -> &mut Self {
        self.buf.push(v);
        self
    }

    pub fn write_bool(&mut self, v: bool) -> &mut Self {
        self.buf.push(u8::from(v));
        self
    }

    pub fn write_i32(&mut self, v: i32) -> &mut Self {
        self.buf.extend_from_slice(&v.to_le_bytes());
        self
    }

    pub fn write_u32(&mut self, v: u32) -> &mut Self {
        self.buf.extend_from_slice(&v.to_le_bytes());
        self
    }

    pub fn write_f32(&mut self, v: f32) -> &mut Self {
        self.buf.extend_from_slice(&v.to_le_bytes());
        self
    }

    pub fn write_editor_camera_patch(&mut self, patch: &EditorCameraPatch) -> &mut Self {
        encode_editor_camera_patch(patch, &mut self.buf);
        self
    }

    pub fn write_str(&mut self, s: &str) -> &mut Self {
        write_bin_str(&mut self.buf, s);
        self
    }

    pub fn write_opt_str(&mut self, s: Option<&str>) -> &mut Self {
        match s {
            Some(v) => {
                self.buf.push(1);
                write_bin_str(&mut self.buf, v);
            }
            None => self.buf.push(0),
        }
        self
    }

    pub fn write_opt_bool(&mut self, v: Option<bool>) -> &mut Self {
        match v {
            Some(b) => {
                self.buf.push(1);
                self.buf.push(u8::from(b));
            }
            None => self.buf.push(0),
        }
        self
    }

    pub fn write_opt_i32(&mut self, v: Option<i32>) -> &mut Self {
        match v {
            Some(i) => {
                self.buf.push(1);
                self.buf.extend_from_slice(&i.to_le_bytes());
            }
            None => self.buf.push(0),
        }
        self
    }

    pub fn write_opt_f32(&mut self, v: Option<f32>) -> &mut Self {
        match v {
            Some(f) => {
                self.buf.push(1);
                self.buf.extend_from_slice(&f.to_le_bytes());
            }
            None => self.buf.push(0),
        }
        self
    }

    pub fn write_opt_vec3(&mut self, v: Option<[f32; 3]>) -> &mut Self {
        match v {
            Some(arr) => {
                self.buf.push(1);
                for c in arr {
                    self.buf.extend_from_slice(&c.to_le_bytes());
                }
            }
            None => self.buf.push(0),
        }
        self
    }

    pub fn write_str_slice(&mut self, items: &[String]) -> &mut Self {
        self.buf
            .extend_from_slice(&(items.len() as u32).to_le_bytes());
        for item in items {
            write_bin_str(&mut self.buf, item);
        }
        self
    }

    pub fn write_value(&mut self, v: &Value) -> &mut Self {
        write_bin_value(&mut self.buf, v, 0);
        self
    }

    pub fn finish(self) -> Vec<u8> {
        self.buf
    }
}

impl Default for BinOpWriter {
    fn default() -> Self {
        Self::new()
    }
}

pub fn decode_status(bytes: &[u8]) -> Result<NativeStatusSnapshot> {
    if bytes.is_empty() {
        return Ok(NativeStatusSnapshot::default());
    }
    let mut r = BinReader::new(bytes);
    let magic = r.read_u32()?;
    if magic != MAGIC_STATUS {
        bail!("invalid status binary magic: 0x{magic:08x}");
    }
    let phase = r.read_str()?;
    let flags = r.read_u8()?;
    let session_generation = r.read_u64()?;
    let open_scenes = r.read_value(0)?;
    let undo = r.read_value(0)?;
    let editor_camera = r.read_value(0)?;
    let sel_count = r.read_u32()? as usize;
    let mut selected_ids = Vec::with_capacity(sel_count.min(1024));
    for _ in 0..sel_count {
        selected_ids.push(r.read_str()?);
    }
    let active_str = r.read_str()?;
    let editor_tool = r.read_str()?;
    let pivot_space = r.read_str()?;
    let (
        prefab_stage_asset_path,
        prefab_stage_read_only,
        prefab_stage_dirty,
        prefab_stage_in_context,
        prefab_stage_auto_save,
    ) = if r.pos < r.bytes.len() {
        let path = r.read_str()?;
        let ps_flags = r.read_u8()?;
        (
            (!path.is_empty()).then_some(path),
            (ps_flags & 1) != 0,
            (ps_flags & 2) != 0,
            (ps_flags & 4) != 0,
            (ps_flags & 8) != 0,
        )
    } else {
        (None, false, false, false, true)
    };
    let prefab_stage_context_mode = if r.pos < r.bytes.len() {
        r.read_u8()?
    } else {
        1
    };
    let mut stage_breadcrumbs = Vec::new();
    if r.pos < r.bytes.len() {
        let count = r.read_u32()? as usize;
        stage_breadcrumbs.reserve(count.min(32));
        for _ in 0..count {
            let name = r.read_str()?;
            let asset_path = r.read_str()?;
            let st_flags = r.read_u8()?;
            stage_breadcrumbs.push(NativeStageBreadcrumb {
                name,
                asset_path,
                is_prefab: (st_flags & 1) != 0,
                is_read_only: (st_flags & 2) != 0,
                is_in_context: (st_flags & 4) != 0,
                is_dirty: (st_flags & 8) != 0,
            });
        }
    }
    Ok(NativeStatusSnapshot {
        phase,
        is_playing: (flags & 1) != 0,
        is_paused: (flags & 2) != 0,
        session_generation,
        open_scenes,
        undo,
        editor_camera,
        selected_ids,
        active_selection_id: (!active_str.is_empty()).then_some(active_str),
        editor_tool,
        pivot_space,
        prefab_stage_asset_path,
        prefab_stage_read_only,
        prefab_stage_dirty,
        prefab_stage_in_context,
        prefab_stage_context_mode,
        prefab_stage_auto_save,
        stage_breadcrumbs,
    })
}

pub fn decode_op_response(bytes: &[u8]) -> Result<NativeOpResponse> {
    if bytes.is_empty() {
        return Ok(NativeOpResponse::Ok(Value::Null));
    }
    let mut r = BinReader::new(bytes);
    let magic = r.read_u32()?;
    if magic != MAGIC_OP_RESP {
        bail!("invalid op response binary magic: 0x{magic:08x}");
    }
    let status = r.read_u8()?;
    if status == 0 {
        let has_val = r.read_u8()?;
        let val = if has_val != 0 {
            r.read_value(0)?
        } else {
            Value::Null
        };
        Ok(NativeOpResponse::Ok(val))
    } else {
        let code = r.read_str()?;
        let message = r.read_str()?;
        Ok(NativeOpResponse::Err { code, message })
    }
}

/// Decodes a binary `OpMenuList` response (`UBR1\0` + `UBM1`, zero JSON).
pub fn decode_menu_list(bytes: &[u8]) -> Result<Vec<NativeMenuItem>> {
    if bytes.is_empty() {
        return Ok(Vec::new());
    }
    let mut r = BinReader::new(bytes);
    let magic = r.read_u32()?;
    if magic != MAGIC_OP_RESP {
        bail!("invalid menu list op response magic: 0x{magic:08x}");
    }
    let status = r.read_u8()?;
    if status != 0 {
        let code = r.read_str()?;
        let message = r.read_str()?;
        bail!("{code}: {message}");
    }
    let payload_magic = r.read_u32()?;
    if payload_magic != MAGIC_MENU_LIST {
        bail!("invalid menu list payload magic: 0x{payload_magic:08x}");
    }
    let count = r.read_i32()?.max(0) as usize;
    let mut items = Vec::with_capacity(count.min(4096));
    for _ in 0..count {
        let path = r.read_str()?;
        let display_label = r.read_str()?;
        let priority = r.read_i32()?;
        let flags = r.read_u8()?;
        let shortcut_modifiers = r.read_u8()?;
        let shortcut_key = r.read_u16()?;
        items.push(NativeMenuItem {
            path,
            display_label,
            priority,
            enabled: (flags & 0x01) != 0,
            checked: (flags & 0x02) != 0,
            is_builtin: (flags & 0x04) != 0,
            shortcut_modifiers,
            shortcut_key,
        });
    }
    Ok(items)
}

fn write_bin_str(buf: &mut Vec<u8>, s: &str) {
    buf.extend_from_slice(&(s.len() as u32).to_le_bytes());
    buf.extend_from_slice(s.as_bytes());
}

fn write_bin_value(buf: &mut Vec<u8>, v: &Value, depth: usize) {
    if depth >= MAX_VALUE_DEPTH {
        buf.push(VAL_NULL);
        return;
    }
    match v {
        Value::Null => buf.push(VAL_NULL),
        Value::Bool(b) => {
            buf.push(VAL_BOOL);
            buf.push(u8::from(*b));
        }
        Value::Number(n) => {
            if let Some(i) = n.as_i64() {
                buf.push(VAL_I64);
                buf.extend_from_slice(&i.to_le_bytes());
            } else {
                buf.push(VAL_F64);
                buf.extend_from_slice(&n.as_f64().unwrap_or(0.0).to_le_bytes());
            }
        }
        Value::String(s) => {
            buf.push(VAL_STRING);
            write_bin_str(buf, s);
        }
        Value::Array(arr) => {
            buf.push(VAL_ARRAY);
            buf.extend_from_slice(&(arr.len() as u32).to_le_bytes());
            for item in arr {
                write_bin_value(buf, item, depth + 1);
            }
        }
        Value::Object(map) => {
            buf.push(VAL_OBJECT);
            buf.extend_from_slice(&(map.len() as u32).to_le_bytes());
            for (k, val) in map {
                write_bin_str(buf, k);
                write_bin_value(buf, val, depth + 1);
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn push_str(buf: &mut Vec<u8>, s: &str) {
        buf.extend_from_slice(&(s.len() as u32).to_le_bytes());
        buf.extend_from_slice(s.as_bytes());
    }

    #[test]
    fn decode_hierarchy_reconstructs_nested_paths_components_and_prefabs() {
        let mut buf = Vec::new();
        buf.extend_from_slice(&MAGIC_HIERARCHY.to_le_bytes());
        buf.extend_from_slice(&7u64.to_le_bytes());
        // String table: 0="Player", 1="UnityEngine.Transform", 2="UnityEngine.Light", 3="Assets/Hero.prefab"
        buf.extend_from_slice(&4u32.to_le_bytes());
        for s in [
            "Player",
            "UnityEngine.Transform",
            "UnityEngine.Light",
            "Assets/Hero.prefab",
        ] {
            push_str(&mut buf, s);
        }
        // 1 scene
        buf.extend_from_slice(&1u32.to_le_bytes());
        push_str(&mut buf, "Main");
        push_str(&mut buf, "Assets/Main.unity");
        buf.push(1 | 4); // loaded | active
        // 1 root
        buf.extend_from_slice(&1u32.to_le_bytes());
        // Root GO: Hero
        buf.extend_from_slice(&(-100i32).to_le_bytes());
        push_str(&mut buf, "Hero");
        buf.extend_from_slice(&0u32.to_le_bytes()); // tag="Player"
        buf.extend_from_slice(&3i32.to_le_bytes()); // layer=3
        buf.push(1 | 2 | 8); // activeSelf | activeInHierarchy | isPrefabInstance
        buf.extend_from_slice(&3u32.to_le_bytes()); // prefab path
        // 1 component: Transform
        buf.extend_from_slice(&1u32.to_le_bytes());
        buf.extend_from_slice(&(-102i32).to_le_bytes());
        buf.extend_from_slice(&1u32.to_le_bytes());
        buf.push(0); // enabled=None
        // 1 child: Lamp
        buf.extend_from_slice(&1u32.to_le_bytes());
        buf.extend_from_slice(&(-104i32).to_le_bytes());
        push_str(&mut buf, "Lamp");
        buf.extend_from_slice(&0u32.to_le_bytes());
        buf.extend_from_slice(&0i32.to_le_bytes());
        buf.push(1 | 2);
        buf.extend_from_slice(&u32::MAX.to_le_bytes());
        // 1 component: Light (enabled=false)
        buf.extend_from_slice(&1u32.to_le_bytes());
        buf.extend_from_slice(&(-106i32).to_le_bytes());
        buf.extend_from_slice(&2u32.to_le_bytes());
        buf.push(1); // enabled=Some(false)
        buf.extend_from_slice(&0u32.to_le_bytes()); // 0 children

        let scenes = decode_hierarchy(&buf).expect("decode hierarchy");
        assert_eq!(scenes.len(), 1);
        assert_eq!(scenes[0].name, "Main");
        assert!(scenes[0].is_active && scenes[0].is_loaded && !scenes[0].is_dirty);
        let hero = &scenes[0].roots[0];
        assert_eq!(hero.id, "go:7:-100");
        assert_eq!(hero.path, "Hero");
        assert!(hero.is_prefab_instance);
        assert_eq!(
            hero.prefab_asset_path.as_deref(),
            Some("Assets/Hero.prefab")
        );
        assert_eq!(hero.components[0].id, "comp:7:-102");
        assert_eq!(hero.components[0].short_name, "Transform");
        assert_eq!(hero.components[0].enabled, None);
        let lamp = &hero.children[0];
        assert_eq!(lamp.id, "go:7:-104");
        assert_eq!(lamp.path, "Hero/Lamp");
        assert_eq!(lamp.components[0].id, "comp:7:-106");
        assert_eq!(lamp.components[0].short_name, "Light");
        assert_eq!(lamp.components[0].enabled, Some(false));
    }

    #[test]
    fn decode_asset_list_and_properties_and_gui_stream_round_trip() {
        let mut abuf = Vec::new();
        abuf.extend_from_slice(&MAGIC_ASSETS.to_le_bytes());
        abuf.extend_from_slice(&1u32.to_le_bytes());
        push_str(&mut abuf, "UnityEngine.Material");
        abuf.extend_from_slice(&1u32.to_le_bytes());
        push_str(&mut abuf, "Assets/Mats/Wood.mat");
        push_str(&mut abuf, "abcd1234");
        abuf.extend_from_slice(&0u32.to_le_bytes());
        abuf.push(0);
        let assets = decode_asset_list(&abuf).expect("decode assets");
        assert_eq!(assets.len(), 1);
        assert_eq!(assets[0].name, "Wood.mat");
        assert_eq!(assets[0].parent_folder, "Assets/Mats");
        assert_eq!(assets[0].short_type, "Material");
        assert!(assets[0].labels.is_empty());

        // UBA2 with has_sub_assets flag and interned asset labels round-trip
        let mut abuf2 = Vec::new();
        abuf2.extend_from_slice(&MAGIC_ASSETS_V2.to_le_bytes());
        abuf2.extend_from_slice(&3u32.to_le_bytes());
        push_str(&mut abuf2, "UnityEngine.Texture2D");
        push_str(&mut abuf2, "HeroProp");
        push_str(&mut abuf2, "UI");
        abuf2.extend_from_slice(&1u32.to_le_bytes());
        push_str(&mut abuf2, "Assets/Sprites/Sheet.png");
        push_str(&mut abuf2, "feedbeef");
        abuf2.extend_from_slice(&0u32.to_le_bytes());
        abuf2.push(2); // has_sub_assets
        abuf2.push(2); // 2 labels
        abuf2.extend_from_slice(&1u32.to_le_bytes());
        abuf2.extend_from_slice(&2u32.to_le_bytes());
        let assets2 = decode_asset_list(&abuf2).expect("decode uba2 assets");
        assert_eq!(assets2.len(), 1);
        assert!(assets2[0].has_sub_assets);
        assert_eq!(assets2[0].labels, vec!["HeroProp", "UI"]);

        let mut pbuf = Vec::new();
        pbuf.extend_from_slice(&MAGIC_PROPS_V1.to_le_bytes());
        pbuf.extend_from_slice(&1u32.to_le_bytes());
        push_str(&mut pbuf, "m_Speed");
        push_str(&mut pbuf, "m_Speed");
        push_str(&mut pbuf, "Float");
        push_str(&mut pbuf, "float");
        pbuf.push(0);
        pbuf.push(VAL_F64);
        pbuf.extend_from_slice(&4.5f64.to_le_bytes());
        let props = decode_component_properties(&pbuf).expect("decode props v1");
        assert_eq!(props.len(), 1);
        assert_eq!(props[0].value.as_f64(), Some(4.5));

        // UBP2 full attribute metadata + mixed value + debug header round-trip
        let mut p2 = Vec::new();
        p2.extend_from_slice(&MAGIC_PROPS.to_le_bytes());
        p2.extend_from_slice(&2u32.to_le_bytes()); // target_count
        p2.extend_from_slice(&42i32.to_le_bytes()); // primary_instance_id
        p2.extend_from_slice(&11400000i64.to_le_bytes()); // primary_local_file_id
        p2.push(1); // debug_mode = true
        p2.extend_from_slice(&1u32.to_le_bytes()); // 1 prop
        push_str(&mut p2, "health");
        push_str(&mut p2, "health");
        push_str(&mut p2, "Float");
        push_str(&mut p2, "float");
        p2.push((1 << 1) | (1 << 2)); // mixed | hidden
        let attr_mask: u16 = (1 << 0) | (1 << 1) | (1 << 2) | (1 << 3) | (1 << 4);
        p2.extend_from_slice(&attr_mask.to_le_bytes());
        p2.extend_from_slice(&1u16.to_le_bytes()); // 1 header
        push_str(&mut p2, "Combat");
        p2.extend_from_slice(&12.0f32.to_le_bytes()); // space
        push_str(&mut p2, "Current HP");
        p2.extend_from_slice(&0.0f32.to_le_bytes()); // range min
        p2.extend_from_slice(&100.0f32.to_le_bytes()); // range max
        p2.extend_from_slice(&0.0f32.to_le_bytes()); // min
        p2.push(VAL_F64);
        p2.extend_from_slice(&75.0f64.to_le_bytes());
        let block = decode_component_properties_block(&p2).expect("decode props v2");
        assert_eq!(block.target_count, 2);
        assert_eq!(block.primary_instance_id, 42);
        assert_eq!(block.primary_local_file_id, 11400000);
        assert!(block.is_debug_mode);
        assert_eq!(block.props.len(), 1);
        let p = &block.props[0];
        assert!(p.has_multiple_different_values);
        assert!(p.is_hidden_in_inspector);
        assert_eq!(p.headers, vec!["Combat"]);
        assert_eq!(p.space_height, Some(12.0));
        assert_eq!(p.tooltip.as_deref(), Some("Current HP"));
        assert_eq!(p.range, Some((0.0, 100.0)));
        assert_eq!(p.min_value, Some(0.0));
        assert_eq!(p.value.as_f64(), Some(75.0));

        let mut wbuf = Vec::new();
        wbuf.extend_from_slice(&MAGIC_WINDOWS.to_le_bytes());
        wbuf.extend_from_slice(&3u64.to_le_bytes());
        wbuf.extend_from_slice(&1u32.to_le_bytes());
        wbuf.extend_from_slice(&(-50i32).to_le_bytes());
        push_str(&mut wbuf, "MyToolWindow");
        push_str(&mut wbuf, "My Tool");
        let wins = decode_custom_windows(&wbuf).expect("decode windows");
        assert_eq!(wins.len(), 1);
        assert_eq!(wins[0].window_id, "win:3:-50");
        assert_eq!(wins[0].title, "My Tool");

        // Corrupt magic rejected loudly
        assert!(decode_hierarchy(&[0, 1, 2, 3]).is_err());
        assert!(decode_asset_list(&[0, 1, 2, 3]).is_err());
        assert!(decode_component_properties(&[0, 1, 2, 3]).is_err());
        assert!(decode_gui_stream(&[0, 1, 2, 3]).is_err());
        assert!(decode_custom_windows(&[0, 1, 2, 3]).is_err());
    }

    #[test]
    fn encode_gui_events_and_hierarchy_depth_cap() {
        let encoded = encode_gui_events(&[NativeGuiEvent {
            control_id: "btn_1".into(),
            kind: "change".into(),
            value: serde_json::json!({"assetPath": "Assets/Mat.mat", "flag": true, "n": 42}),
        }]);
        let mut r = BinReader::new(&encoded);
        assert_eq!(r.read_u32().unwrap(), MAGIC_EVENTS);
        assert_eq!(r.read_u32().unwrap(), 1);
        assert_eq!(r.read_str().unwrap(), "btn_1");
        assert_eq!(r.read_str().unwrap(), "change");
        let val = r.read_value(0).unwrap();
        assert_eq!(val["assetPath"], "Assets/Mat.mat");
        assert_eq!(val["flag"], true);
        assert_eq!(val["n"], 42);

        // Excessively nested hierarchy (> MAX_HIERARCHY_DEPTH) returns an error instead of stack overflow.
        let mut deep = Vec::new();
        deep.extend_from_slice(&MAGIC_HIERARCHY.to_le_bytes());
        deep.extend_from_slice(&1u64.to_le_bytes());
        deep.extend_from_slice(&0u32.to_le_bytes()); // empty string table
        deep.extend_from_slice(&1u32.to_le_bytes()); // 1 scene
        push_str(&mut deep, "Deep");
        push_str(&mut deep, "");
        deep.push(1);
        deep.extend_from_slice(&1u32.to_le_bytes()); // 1 root
        for depth in 0..=(MAX_HIERARCHY_DEPTH + 1) {
            deep.extend_from_slice(&(depth as i32).to_le_bytes());
            push_str(&mut deep, "N");
            deep.extend_from_slice(&0u32.to_le_bytes());
            deep.extend_from_slice(&0i32.to_le_bytes());
            deep.push(3);
            deep.extend_from_slice(&u32::MAX.to_le_bytes());
            deep.extend_from_slice(&0u32.to_le_bytes()); // 0 comps
            let children = if depth <= MAX_HIERARCHY_DEPTH {
                1u32
            } else {
                0u32
            };
            deep.extend_from_slice(&children.to_le_bytes());
        }
        assert!(decode_hierarchy(&deep).is_err());
    }

    #[test]
    fn bin_op_writer_and_status_and_op_response_round_trip() {
        // 1. BinOpWriter round-trip with UTF-8, optional fields, vec3, str_slice, nested Value
        let mut w = BinOpWriter::new();
        w.write_bool(true)
            .write_i32(-42)
            .write_u8(2)
            .write_str("Hero_🚀")
            .write_opt_str(Some("Assets/Prefabs/Hero.prefab"))
            .write_opt_str(None)
            .write_opt_bool(Some(false))
            .write_opt_bool(None)
            .write_opt_i32(Some(7))
            .write_opt_i32(None)
            .write_opt_vec3(Some([1.5, -2.25, 3.0]))
            .write_opt_vec3(None)
            .write_str_slice(&["Light".into(), "BoxCollider".into()])
            .write_value(&serde_json::json!({
                "nested": [1, true, "ok", null, 3.25],
                "empty": {}
            }));
        let bytes = w.finish();
        let mut r = BinReader::new(&bytes);
        assert_eq!(r.read_u32().unwrap(), MAGIC_OP_REQ);
        assert_eq!(r.read_u8().unwrap(), 1);
        assert_eq!(r.read_i32().unwrap(), -42);
        assert_eq!(r.read_u8().unwrap(), 2);
        assert_eq!(r.read_str().unwrap(), "Hero_🚀");
        assert_eq!(r.read_u8().unwrap(), 1);
        assert_eq!(r.read_str().unwrap(), "Assets/Prefabs/Hero.prefab");
        assert_eq!(r.read_u8().unwrap(), 0);
        assert_eq!(r.read_u8().unwrap(), 1);
        assert_eq!(r.read_u8().unwrap(), 0);
        assert_eq!(r.read_u8().unwrap(), 0);
        assert_eq!(r.read_u8().unwrap(), 1);
        assert_eq!(r.read_i32().unwrap(), 7);
        assert_eq!(r.read_u8().unwrap(), 0);
        assert_eq!(r.read_u8().unwrap(), 1);
        let vx = f32::from_le_bytes(r.read_bytes(4).unwrap().try_into().unwrap());
        let vy = f32::from_le_bytes(r.read_bytes(4).unwrap().try_into().unwrap());
        let vz = f32::from_le_bytes(r.read_bytes(4).unwrap().try_into().unwrap());
        assert_eq!([vx, vy, vz], [1.5, -2.25, 3.0]);
        assert_eq!(r.read_u8().unwrap(), 0);
        assert_eq!(r.read_u32().unwrap(), 2);
        assert_eq!(r.read_str().unwrap(), "Light");
        assert_eq!(r.read_str().unwrap(), "BoxCollider");
        let val = r.read_value(0).unwrap();
        assert_eq!(val["nested"][0], 1);
        assert_eq!(val["nested"][1], true);
        assert_eq!(val["nested"][2], "ok");
        assert!(val["nested"][3].is_null());
        assert_eq!(val["nested"][4], 3.25);

        // 2. decode_status round-trip
        let mut sbuf = Vec::new();
        sbuf.extend_from_slice(&MAGIC_STATUS.to_le_bytes());
        push_str(&mut sbuf, "Play");
        sbuf.push(3); // is_playing | is_paused
        sbuf.extend_from_slice(&9u64.to_le_bytes());
        write_bin_value(
            &mut sbuf,
            &serde_json::json!([{"name": "Main", "isDirty": true}]),
            0,
        );
        write_bin_value(&mut sbuf, &serde_json::json!({"canUndo": true}), 0);
        write_bin_value(&mut sbuf, &serde_json::json!({"fov": 60.0}), 0);
        sbuf.extend_from_slice(&2u32.to_le_bytes());
        push_str(&mut sbuf, "go:9:10");
        push_str(&mut sbuf, "go:9:20");
        push_str(&mut sbuf, "go:9:10");
        push_str(&mut sbuf, "rotate");
        push_str(&mut sbuf, "global");
        push_str(&mut sbuf, "Assets/Prefabs/Hero.prefab");
        sbuf.push(2); // dirty, writable
        let status = decode_status(&sbuf).expect("decode status");
        assert_eq!(status.phase, "Play");
        assert!(status.is_playing);
        assert!(status.is_paused);
        assert_eq!(status.session_generation, 9);
        assert_eq!(status.open_scenes[0]["name"], "Main");
        assert_eq!(status.undo["canUndo"], true);
        assert_eq!(status.editor_camera["fov"], 60.0);
        assert_eq!(status.selected_ids, vec!["go:9:10", "go:9:20"]);
        assert_eq!(status.active_selection_id.as_deref(), Some("go:9:10"));
        assert_eq!(status.editor_tool, "rotate");
        assert_eq!(status.pivot_space, "global");
        assert_eq!(
            status.prefab_stage_asset_path.as_deref(),
            Some("Assets/Prefabs/Hero.prefab")
        );
        assert!(!status.prefab_stage_read_only);
        assert!(status.prefab_stage_dirty);

        // 3. decode_op_response Ok (with value + empty) + Err + malformed payloads
        let mut ok_buf = Vec::new();
        ok_buf.extend_from_slice(&MAGIC_OP_RESP.to_le_bytes());
        ok_buf.push(0); // status = Ok
        ok_buf.push(1); // has_value = true
        write_bin_value(&mut ok_buf, &serde_json::json!({"count": 3}), 0);
        assert_eq!(
            decode_op_response(&ok_buf).unwrap(),
            NativeOpResponse::Ok(serde_json::json!({"count": 3}))
        );

        let mut ok_empty = Vec::new();
        ok_empty.extend_from_slice(&MAGIC_OP_RESP.to_le_bytes());
        ok_empty.push(0); // status = Ok
        ok_empty.push(0); // has_value = false
        assert_eq!(
            decode_op_response(&ok_empty).unwrap(),
            NativeOpResponse::Ok(Value::Null)
        );

        let mut err_buf = Vec::new();
        err_buf.extend_from_slice(&MAGIC_OP_RESP.to_le_bytes());
        err_buf.push(1);
        push_str(&mut err_buf, "not_found");
        push_str(&mut err_buf, "Missing target");
        assert_eq!(
            decode_op_response(&err_buf).unwrap(),
            NativeOpResponse::Err {
                code: "not_found".into(),
                message: "Missing target".into(),
            }
        );

        assert!(decode_status(&[0, 1, 2, 3]).is_err());
        assert!(decode_op_response(&[0, 1, 2, 3]).is_err());
        assert!(decode_op_response(&MAGIC_OP_RESP.to_le_bytes()).is_err());
    }

    #[test]
    fn editor_camera_patch_binary_round_trip() {
        let empty = EditorCameraPatch::default();
        let mut empty_buf = Vec::new();
        encode_editor_camera_patch(&empty, &mut empty_buf);
        assert_eq!(empty_buf.len(), 12); // magic (4) + mask (8)
        assert_eq!(decode_editor_camera_patch(&empty_buf).unwrap(), empty);

        let full = EditorCameraPatch {
            position: Some([1.25, 2.5, -3.75]),
            euler_angles: Some([15.0, 90.0, 0.0]),
            fov: Some(68.5),
            orthographic: Some(true),
            orthographic_size: Some(12.0),
            show_grid: Some(true),
            show_selection_outline: Some(true),
            show_selection_wire: Some(false),
            show_colliders: Some(true),
            show_markers: Some(false),
            show_gizmos: Some(true),
            show_skybox: Some(false),
            show_fog: Some(false),
            show_flares: Some(true),
            show_particles: Some(false),
            show_animated_materials: Some(false),
            show_post_processing: Some(true),
            effects_enabled: Some(true),
            scene_lighting: Some(false),
            scene_audio: Some(true),
            is_2d: Some(false),
            shading_mode: Some(2),
            snap_enabled: Some(true),
            move_snap: Some(0.5),
            rotate_snap: Some(30.0),
            scale_snap: Some(0.25),
            fly_speed: Some(18.0),
            lock_to_selected: Some(true),
            render_both_viewports: Some(true),
            render_scene_in_play_mode: Some(false),
            native_overlay_owns_shortcuts: Some(true),
            mute_audio: Some(true),
            game_view_gizmos: Some(true),
            game_view_display: Some(3),
            game_viewport_width: Some(1920),
            game_viewport_height: Some(1080),
            scene_viewport_width: Some(1280),
            scene_viewport_height: Some(720),
            tool: Some("move".into()),
            pivot_space: Some("global".into()),
            pivot_mode: Some("center".into()),
            viewport_mode: Some(1),
            grid_plane: Some(2),
            grid_offset: Some([1.5, 2.5, -3.5]),
            push_grid_to_selected: Some(true),
            console_error_pause: Some(true),
            show_navmesh: Some(true),
            physics_debug_flags: Some(0x1F),
            show_occlusion: Some(true),
            profiler_detailed_timing: Some(true),
        };
        let mut full_buf = Vec::new();
        encode_editor_camera_patch(&full, &mut full_buf);
        assert_eq!(decode_editor_camera_patch(&full_buf).unwrap(), full);

        // Reject bad magic and truncated payloads.
        assert!(decode_editor_camera_patch(&[0, 0, 0, 0]).is_err());
        assert!(decode_editor_camera_patch(&full_buf[..full_buf.len() - 1]).is_err());
    }

    #[test]
    fn native_runtime_stats_abi_layout() {
        assert_eq!(std::mem::size_of::<NativeRuntimeStats>(), 152);
        assert_eq!(std::mem::align_of::<NativeRuntimeStats>(), 8);
        assert_eq!(std::mem::offset_of!(NativeRuntimeStats, cpu_scripts_ms), 96);
        assert_eq!(
            std::mem::offset_of!(NativeRuntimeStats, gc_alloc_bytes_frame),
            128
        );
        assert_eq!(
            std::mem::offset_of!(NativeRuntimeStats, gc_reserved_mb),
            144
        );
    }

    #[test]
    fn decode_menu_list_binary_round_trip() {
        let mut buf = Vec::new();
        buf.extend_from_slice(&MAGIC_OP_RESP.to_le_bytes());
        buf.push(0); // status = Ok
        buf.extend_from_slice(&MAGIC_MENU_LIST.to_le_bytes());
        buf.extend_from_slice(&2i32.to_le_bytes());

        // Item 1: custom menu item with %#k
        push_str(&mut buf, "Tools/Build Custom");
        push_str(&mut buf, "Build Custom");
        buf.extend_from_slice(&10i32.to_le_bytes());
        buf.push(0x01); // enabled, unchecked, custom
        buf.push(MENU_MOD_COMMAND | MENU_MOD_SHIFT);
        buf.extend_from_slice(&11u16.to_le_bytes()); // K

        // Item 2: built-in checked disabled menu item with no shortcut
        push_str(&mut buf, "Edit/Play");
        push_str(&mut buf, "Play");
        buf.extend_from_slice(&1000i32.to_le_bytes());
        buf.push(0x02 | 0x04); // disabled, checked, builtin
        buf.push(0);
        buf.extend_from_slice(&0u16.to_le_bytes());

        let items = decode_menu_list(&buf).unwrap();
        assert_eq!(items.len(), 2);
        assert_eq!(items[0].path, "Tools/Build Custom");
        assert_eq!(items[0].display_label, "Build Custom");
        assert_eq!(items[0].priority, 10);
        assert!(items[0].enabled && !items[0].checked && !items[0].is_builtin);
        assert_eq!(
            items[0].shortcut_modifiers,
            MENU_MOD_COMMAND | MENU_MOD_SHIFT
        );
        assert_eq!(items[0].shortcut_key, 11);

        assert_eq!(items[1].path, "Edit/Play");
        assert_eq!(items[1].display_label, "Play");
        assert!(!items[1].enabled && items[1].checked && items[1].is_builtin);
        assert_eq!(items[1].shortcut_modifiers, 0);
        assert_eq!(items[1].shortcut_key, 0);

        // Reject bad magic
        assert!(decode_menu_list(&[0, 1, 2, 3, 4]).is_err());
    }

    #[test]
    fn decode_gui_stream_rich_primitives_round_trip() {
        let mut buf = Vec::new();
        buf.extend_from_slice(&MAGIC_GUI_STREAM.to_le_bytes());
        buf.push(1); // has_custom_editor
        push_str(&mut buf, "SampleWindow");
        push_str(&mut buf, "Sample");
        push_str(&mut buf, ""); // error
        buf.extend_from_slice(&1u32.to_le_bytes()); // 1 command

        push_str(&mut buf, "ctrl_0");
        push_str(&mut buf, "texture");
        push_str(&mut buf, "");
        push_str(&mut buf, "");
        push_str(&mut buf, "Tip");
        buf.push(0); // ValNull
        let opt_flags: u8 = 4 | 16 | 32 | 64 | 128; // enabled + rect + texture + color + points
        buf.push(opt_flags);
        buf.extend_from_slice(&0i32.to_le_bytes()); // indent
        push_str(&mut buf, ""); // message_type
        push_str(&mut buf, ""); // object_type
        buf.extend_from_slice(&0u32.to_le_bytes()); // options count
        // rect
        for f in [10.0f32, 20.0, 128.0, 64.0] {
            buf.extend_from_slice(&f.to_le_bytes());
        }
        // texture
        buf.extend_from_slice(&42u64.to_le_bytes());
        buf.extend_from_slice(&256u32.to_le_bytes());
        buf.extend_from_slice(&128u32.to_le_bytes());
        for f in [0.0f32, 0.0, 1.0, 1.0, 1.0, 0.5, 0.25, 1.0] {
            buf.extend_from_slice(&f.to_le_bytes());
        }
        buf.push(6u8); // channel_mask
        buf.push(1u8); // mip_level
        // color + stroke + thickness
        for f in [0.1f32, 0.2, 0.3, 0.4, 0.5, 0.6, 0.7, 0.8, 2.5] {
            buf.extend_from_slice(&f.to_le_bytes());
        }
        // points
        buf.extend_from_slice(&2u32.to_le_bytes());
        for f in [1.0f32, 2.0, 3.0, 4.0] {
            buf.extend_from_slice(&f.to_le_bytes());
        }

        let snap = decode_gui_stream(&buf).unwrap();
        assert!(snap.has_custom_editor);
        assert_eq!(snap.commands.len(), 1);
        let c = &snap.commands[0];
        assert_eq!(c.rect, Some([10.0, 20.0, 128.0, 64.0]));
        let tex = c.texture.as_ref().unwrap();
        assert_eq!(tex.handle, 42);
        assert_eq!((tex.width, tex.height), (256, 128));
        assert_eq!((tex.channel_mask, tex.mip_level), (6, 1));
        assert_eq!(c.color, Some([0.1, 0.2, 0.3, 0.4]));
        assert_eq!(c.stroke_color, Some([0.5, 0.6, 0.7, 0.8]));
        assert_eq!(c.thickness, 2.5);
        assert_eq!(c.points, vec![[1.0, 2.0], [3.0, 4.0]]);
    }

    #[test]
    fn decode_gui_stream_v2_uitk_mesh_radii_typography_and_borders_round_trip() {
        let mut buf = Vec::new();
        buf.extend_from_slice(&MAGIC_GUI_STREAM_V2.to_le_bytes());
        buf.push(1); // has_custom_editor
        push_str(&mut buf, "NodeGraphWindow");
        push_str(&mut buf, "Node Graph");
        push_str(&mut buf, ""); // error
        buf.extend_from_slice(&1u32.to_le_bytes()); // 1 command

        push_str(&mut buf, "m0");
        push_str(&mut buf, "mesh");
        push_str(&mut buf, "Title");
        push_str(&mut buf, "Graph Label");
        push_str(&mut buf, "Tip");
        buf.push(0); // ValNull
        let opt_flags: u8 = 4 | 8 | 16; // enabled + bold + rect
        let ext_flags: u8 = 1 | 2 | 4 | 8; // radii + typo + mesh + borders
        buf.push(opt_flags);
        buf.push(ext_flags);
        buf.extend_from_slice(&0i32.to_le_bytes());
        push_str(&mut buf, "");
        push_str(&mut buf, "");
        buf.extend_from_slice(&0u32.to_le_bytes()); // options
        for f in [4.0f32, 8.0, 200.0, 100.0] {
            buf.extend_from_slice(&f.to_le_bytes());
        }
        // corner_radii
        for f in [6.0f32, 6.0, 4.0, 4.0] {
            buf.extend_from_slice(&f.to_le_bytes());
        }
        // typography: font_size, text_align=4 (MiddleCenter), tflags=3 (italic|wrap)
        buf.extend_from_slice(&13.5f32.to_le_bytes());
        buf.push(4u8);
        buf.push(3u8);
        // mesh: 3 vertices, 3 indices
        buf.extend_from_slice(&3u32.to_le_bytes());
        for (p, c) in [
            ([0.0f32, 0.0], [255u8, 0, 0, 255]),
            ([50.0f32, 0.0], [0u8, 255, 0, 255]),
            ([25.0f32, 40.0], [0u8, 0, 255, 255]),
        ] {
            buf.extend_from_slice(&p[0].to_le_bytes());
            buf.extend_from_slice(&p[1].to_le_bytes());
            buf.extend_from_slice(&c);
        }
        buf.extend_from_slice(&3u32.to_le_bytes());
        for idx in [0u32, 1, 2] {
            buf.extend_from_slice(&idx.to_le_bytes());
        }
        // per-side borders: widths + 4 RGBA colors
        for w in [1.0f32, 0.0, 2.0, 0.0] {
            buf.extend_from_slice(&w.to_le_bytes());
        }
        for col in [
            [1.0f32, 0.0, 0.0, 1.0],
            [0.0f32, 0.0, 0.0, 0.0],
            [0.2f32, 0.6, 0.9, 1.0],
            [0.0f32, 0.0, 0.0, 0.0],
        ] {
            for f in col {
                buf.extend_from_slice(&f.to_le_bytes());
            }
        }

        let snap = decode_gui_stream(&buf).expect("decode UBG2");
        assert_eq!(snap.title, "Node Graph");
        assert_eq!(snap.commands.len(), 1);
        let c = &snap.commands[0];
        assert_eq!(c.corner_radii, [6.0, 6.0, 4.0, 4.0]);
        assert_eq!(c.font_size, 13.5);
        assert_eq!(c.text_align, 4);
        assert!(c.italic && c.wrap && c.bold);
        let m = c.mesh.as_ref().expect("mesh present");
        assert_eq!(m.positions, vec![[0.0, 0.0], [50.0, 0.0], [25.0, 40.0]]);
        assert_eq!(m.colors[1], [0, 255, 0, 255]);
        assert_eq!(m.indices, vec![0, 1, 2]);
        assert_eq!(c.border_widths, Some([1.0, 0.0, 2.0, 0.0]));
        assert_eq!(c.border_colors.unwrap()[2], [0.2, 0.6, 0.9, 1.0]);
    }

    #[test]
    fn decode_gui_stream_v2_rejects_excessive_mesh_counts() {
        let mut buf = Vec::new();
        buf.extend_from_slice(&MAGIC_GUI_STREAM_V2.to_le_bytes());
        buf.push(1);
        push_str(&mut buf, "W");
        push_str(&mut buf, "T");
        push_str(&mut buf, "");
        buf.extend_from_slice(&1u32.to_le_bytes());

        push_str(&mut buf, "m0");
        push_str(&mut buf, "mesh");
        push_str(&mut buf, "");
        push_str(&mut buf, "");
        push_str(&mut buf, "");
        buf.push(0); // ValNull
        buf.push(4); // enabled
        buf.push(4); // ext_flags: mesh
        buf.extend_from_slice(&0i32.to_le_bytes());
        push_str(&mut buf, "");
        push_str(&mut buf, "");
        buf.extend_from_slice(&0u32.to_le_bytes()); // options
        buf.extend_from_slice(&70_000u32.to_le_bytes()); // exceeds 65536 cap

        let err = decode_gui_stream(&buf).expect_err("excessive vert_count must be rejected");
        assert!(
            err.to_string().contains("vertex count"),
            "unexpected error: {err}"
        );
    }
}
