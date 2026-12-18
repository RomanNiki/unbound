//! Lock-free/low-overhead main-thread bridge between `EditorApp` (GUI) and `EditSession` (CoreCLR).
//!
//! ALL Editor GUI panel reads, live polls, custom IMGUI/UITK event dispatches, mutations,
//! Undo/Redo actions, and interactive tools travel over strongly typed `NativeGuiRequest` /
//! `NativeGuiCommand` / `NativeGuiResponse` channels backed by direct binary FFI
//! (`Unbound.Host.EditorGuiNativeBridge`) with zero JSON serialization and zero `McpCommand`
//! routing.

use crate::{
    imgui_stream::{GuiEvent, GuiStreamSnapshot},
    state::{
        AssetEntry, AudioMixerStateData, ComponentCatalogItem, ComponentPropMeta, DynamicMenuItem,
        LightExplorerData, LightingStateData, NavMeshStateData, OcclusionStateData,
        PhysicsDebugStatsData, PrefabOverridesData, RuntimeStatsData, SceneReferenceMatch,
        SceneTree, SerializedProp, SubAssetEntry, TransformData,
    },
};
use serde_json::Value;
use std::{
    collections::VecDeque,
    sync::{
        Arc, Mutex,
        atomic::{AtomicBool, AtomicU64, Ordering},
    },
    time::Duration,
};
use unbound_mcp::SharedState;
pub use unbound_runtime::editor_gui_ffi::{EditorCameraPatch, NativeThumbnailResult};
use unbound_runtime::editor_gui_ubi1::{
    ImporterApplyAction, NativeAssetPreviewInfo, NativeAudioPlaybackState, NativeAudioWaveform,
    NativeImporterData, NativeShaderInfo,
};

/// Parses the Unity `instanceID` suffix out of a session object/window handle
/// (`"go:{gen}:{id}"`, `"comp:{gen}:{id}"`, `"obj:{gen}:{id}"`, or `"win:{gen}:{id}"`).
pub fn parse_instance_id_from_handle(handle: &str) -> Option<i32> {
    handle.rsplit(':').next()?.parse::<i32>().ok()
}

/// Metadata for an open custom C# `EditorWindow` returned over direct binary FFI.
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct CustomWindowMeta {
    pub window_id: String,
    pub instance_id: i32,
    pub type_name: String,
    pub title: String,
}

/// Panel refresh hints attached to a queued typed GUI command.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct RefreshFlags {
    pub hierarchy: bool,
    pub inspector: bool,
    pub assets: bool,
}

impl RefreshFlags {
    pub const NONE: Self = Self {
        hierarchy: false,
        inspector: false,
        assets: false,
    };

    pub const INSPECTOR: Self = Self {
        hierarchy: false,
        inspector: true,
        assets: false,
    };

    pub const ASSETS: Self = Self {
        hierarchy: false,
        inspector: false,
        assets: true,
    };

    pub const HIERARCHY_AND_INSPECTOR: Self = Self {
        hierarchy: true,
        inspector: true,
        assets: false,
    };

    pub const fn new(hierarchy: bool, inspector: bool, assets: bool) -> Self {
        Self {
            hierarchy,
            inspector,
            assets,
        }
    }

    pub fn merge(&mut self, other: Self) {
        self.hierarchy |= other.hierarchy;
        self.inspector |= other.inspector;
        self.assets |= other.assets;
    }
}

/// Typed native-FFI panel read or custom-GUI event request dispatched directly by `EditSession`
/// over binary FFI without JSON or `McpCommand` routing.
#[derive(Clone, Debug, PartialEq)]
pub enum NativeGuiRequest {
    Hierarchy,
    AssetList {
        limit: usize,
    },
    InspectorTransform {
        go_id: String,
        instance_id: i32,
        extra_instance_ids: Vec<i32>,
    },
    InspectorProps {
        go_id: String,
        comp_id: String,
        instance_id: i32,
        extra_instance_ids: Vec<i32>,
        debug_mode: bool,
    },
    ComponentCatalog,
    FindReferencesInScene {
        target_id: String,
        label: String,
    },
    MaterialProperties {
        path: String,
    },
    InspectorCustomGui {
        go_id: String,
        comp_id: String,
        instance_id: i32,
        extra_instance_ids: Vec<i32>,
        view_width: f32,
    },
    InspectorCustomGuiEvents {
        go_id: String,
        comp_id: String,
        instance_id: i32,
        extra_instance_ids: Vec<i32>,
        view_width: f32,
        events: Vec<GuiEvent>,
    },
    CustomWindowsList,
    CustomWindowRender {
        window_id: String,
        instance_id: i32,
        width: f32,
        height: f32,
    },
    CustomWindowEvents {
        window_id: String,
        instance_id: i32,
        width: f32,
        height: f32,
        events: Vec<GuiEvent>,
    },
    RuntimeStats,
    TagsLayers,
    RenderSettings,
    PhysicsSettings,
    BuildSettings,
    QualitySettings,
    PlayerSettings,
    ProjectSettings {
        key: &'static str,
        section: String,
        asset_name: Option<String>,
    },
    PackagesList,
    MenuList {
        include_disabled: bool,
    },
    PrefabOverrides {
        go_id: String,
    },
    AssetInfo {
        path: String,
    },
    AssetProperties {
        path: String,
    },
    ImporterGet {
        path: String,
    },
    AssetCustomGui {
        path: String,
        instance_id: i32,
        view_width: f32,
    },
    AssetCustomGuiEvents {
        path: String,
        instance_id: i32,
        view_width: f32,
        events: Vec<GuiEvent>,
    },
    ShaderListGet,
    AssetPreviewUpdate {
        path: String,
        width: u32,
        height: u32,
        yaw: f32,
        pitch: f32,
        zoom: f32,
        primitive_shape: i32,
        light_enabled: bool,
        wireframe: bool,
    },
    AudioPreviewWaveform {
        path: String,
        bins: u32,
    },
    AudioPreviewPlayStop {
        /// `0 = Query`, `1 = Play`, `2 = Stop`, `3 = SetLoop`, `4 = PauseResume`.
        action: u8,
        path: Option<String>,
        looping: bool,
    },
    AssetFind {
        query_id: u64,
        query: Option<String>,
        asset_type: Option<String>,
        limit: usize,
    },
    AssetSubAssetsGet {
        path: String,
    },
    AssetThumbnailRender {
        path: String,
        sub_asset_id: i32,
        size: u32,
        epoch: u64,
    },
    AnimationClipGet {
        path: String,
    },
    AnimatorControllerInspect {
        path: String,
    },
    SceneValidate,
    NavMeshState,
    LightingState,
    LightExplorerState,
    AudioMixerState,
    PhysicsDebugStats,
    OcclusionState,
}

/// Strongly typed Editor GUI authoring command dispatched directly by `EditSession` over binary FFI
/// (preserving the single shared Undo/Redo stack, dirty tracking, and round-trip YAML saves).
#[derive(Clone, Debug, PartialEq)]
pub enum NativeGuiCommand {
    // Play Mode
    PlayEnter {
        save_prefab_before_play: bool,
    },
    PlayStop,
    PlayPause,
    PlayResume,
    PlayStep {
        frames: u32,
    },

    // Undo / Redo
    Undo {
        steps: i32,
    },
    Redo {
        steps: i32,
    },
    UndoBeginGroup {
        name: String,
    },
    UndoEndGroup {
        collapse: bool,
    },

    // Editor Selection / Tool / Camera
    EditorSelectionSet {
        clear: bool,
        ids: Vec<String>,
        active_id: Option<String>,
    },
    EditorToolSet {
        tool: Option<String>,
        pivot_space: Option<String>,
    },
    EditorCameraSet {
        patch: Box<EditorCameraPatch>,
    },
    EditorCameraFocus {
        target_id: Option<String>,
    },
    SceneDragPreview {
        asset_path: String,
        viewport_u: f32,
        viewport_v: f32,
        cancel: bool,
    },
    SceneDragCommit {
        asset_path: String,
        viewport_u: f32,
        viewport_v: f32,
    },
    SceneMarqueeSelect {
        u_min: f32,
        v_min: f32,
        u_max: f32,
        v_max: f32,
        /// `0 = replace`, `1 = add (Shift)`, `2 = toggle (Ctrl/Cmd)`.
        mode: u8,
    },

    // Scenes
    SceneNew {
        setup: String,
        mode: String,
    },
    SceneOpen {
        path: String,
        mode: String,
    },
    SceneClose {
        scene: Option<String>,
        remove: bool,
    },
    SceneSetActive {
        scene: String,
    },
    SceneSave {
        scene: Option<String>,
        path: Option<String>,
    },
    SceneSaveAll,

    // GameObjects / Transform / Components / Properties / UI
    GameObjectCreate {
        name: String,
        primitive: Option<String>,
        parent_id: Option<String>,
        scene: Option<String>,
        position: Option<[f32; 3]>,
        local_euler: Option<[f32; 3]>,
        components: Vec<String>,
        light_type: Option<i32>,
        select: bool,
        undo_group_name: Option<String>,
    },
    GameObjectDuplicate {
        id: String,
    },
    GameObjectDelete {
        id: String,
    },
    /// Scene Visibility mutation (`0=Hide, 1=Show, 2=Toggle, 3=Isolate, 4=ExitIsolation,
    /// 5=ShowAll, 6=HideAll, 7=SetEnabled, 8=ToggleScene`).
    SceneVisibilitySet {
        action: u8,
        include_descendants: bool,
        ids: Vec<String>,
    },
    /// Scene Picking mutation (`0=Disable, 1=Enable, 2=Toggle, 3=EnableAll, 4=DisableAll,
    /// 5=SetEnabled, 6=ToggleScene`).
    ScenePickingSet {
        action: u8,
        include_descendants: bool,
        ids: Vec<String>,
    },
    /// Multi-selection Copy/Cut/Paste/PasteAsChild/Duplicate (`0=Copy, 1=Cut, 2=Paste,
    /// 3=PasteAsChild, 4=Duplicate`) with a single Undo group.
    GameObjectCopyPaste {
        action: u8,
        target_parent_id: Option<String>,
        target_scene: Option<String>,
        ids: Vec<String>,
    },
    GameObjectModify {
        id: String,
        name: Option<String>,
        active: Option<bool>,
        tag: Option<String>,
        layer: Option<i32>,
        is_static: Option<bool>,
        parent_id: Option<Option<String>>,
        world_position_stays: Option<bool>,
        sibling_index: Option<i32>,
        undo_group_name: Option<String>,
    },
    TransformSet {
        id: String,
        space: String,
        position: Option<[f32; 3]>,
        local_position: Option<[f32; 3]>,
        euler_angles: Option<[f32; 3]>,
        local_euler_angles: Option<[f32; 3]>,
        local_scale: Option<[f32; 3]>,
        undo_group_name: Option<String>,
    },
    ComponentAdd {
        game_object_id: String,
        type_name: String,
    },
    ComponentRemove {
        id: String,
    },
    ComponentSetEnabled {
        id: String,
        enabled: bool,
    },
    ComponentReorder {
        id: String,
        direction: String,
    },
    PropertySet {
        target_id: String,
        property_path: String,
        value: Value,
        undo_group_name: Option<String>,
    },
    MultiGameObjectModify {
        ids: Vec<String>,
        name: Option<String>,
        active: Option<bool>,
        tag: Option<String>,
        layer: Option<i32>,
        static_flags_set_mask: u32,
        static_flags_clear_mask: u32,
        apply_to_children: bool,
        undo_group_name: Option<String>,
    },
    MultiTransformSet {
        ids: Vec<String>,
        space: String,
        local_position: Option<[f32; 3]>,
        local_euler_angles: Option<[f32; 3]>,
        local_scale: Option<[f32; 3]>,
        pos_mask: u8,
        rot_mask: u8,
        scale_mask: u8,
        undo_group_name: Option<String>,
    },
    MultiComponentAdd {
        game_object_ids: Vec<String>,
        type_name: String,
    },
    ComponentReset {
        comp_ids: Vec<String>,
    },
    ComponentPasteAsNew {
        game_object_ids: Vec<String>,
        type_name: String,
        source_comp_id: Option<String>,
        fallback_props: Vec<(String, Value)>,
    },
    MultiPropertySet {
        target_ids: Vec<String>,
        property_path: String,
        value: Value,
        undo_group_name: Option<String>,
    },
    ObjectIconSet {
        target_ids: Vec<String>,
        preset_id: i32,
        asset_path: Option<String>,
    },
    ColliderEditSet {
        comp_id: Option<String>,
    },
    UiCreate {
        kind: String,
        parent_id: Option<String>,
        scene: Option<String>,
    },

    // Prefabs
    PrefabInstantiate {
        asset_path: String,
        parent_id: Option<String>,
        scene: Option<String>,
        position: Option<[f32; 3]>,
    },
    PrefabCreate {
        game_object_id: String,
        asset_path: String,
        connect: bool,
    },
    PrefabUnpack {
        id: String,
        mode: String,
    },
    PrefabOverrideApply {
        id: String,
        target_id: Option<String>,
        property_path: Option<String>,
    },
    PrefabOverrideRevert {
        id: String,
        target_id: Option<String>,
        property_path: Option<String>,
    },
    PrefabEditOpen {
        asset_path: String,
        opened_from_instance_id: Option<String>,
        /// `0 = Auto`, `1 = InIsolation`, `2 = InContext`.
        mode: u8,
        save_current_before_open: bool,
    },
    PrefabEditSave,
    PrefabEditClose {
        save_before_exit: bool,
    },
    StageNavigateTo {
        index: u32,
        save_before_exit: bool,
    },
    PrefabStageSetOptions {
        context_mode: Option<u8>,
        auto_save: Option<bool>,
    },

    // Assets
    AssetPropertySet {
        path: String,
        property_path: String,
        value: Value,
        save: bool,
    },
    AssetCreate {
        kind: String,
        path: String,
        shader: Option<String>,
        contents: Option<String>,
        type_name: Option<String>,
    },
    AssetCopy {
        source_path: String,
        dest_path: String,
    },
    AssetMove {
        source_path: String,
        dest_path: String,
    },
    AssetDelete {
        path: String,
    },
    AssetRefresh,
    AssetReimport {
        path: String,
    },

    // Menus, Custom Windows & Scripts
    MenuExecute {
        path: String,
    },
    CustomWindowClose {
        window_id: String,
        instance_id: i32,
    },
    OpenSpriteEditor {
        asset_path: String,
    },
    ScriptsCompile {
        reload: bool,
        force: bool,
    },

    // Project Settings & Animation
    TagsLayersSet {
        patch: Value,
    },
    RenderSettingsSet {
        patch: Value,
    },
    PhysicsSettingsSet {
        patch: Value,
    },
    BuildSettingsSet {
        patch: Value,
    },
    QualitySettingsSet {
        patch: Value,
    },
    PlayerSettingsSet {
        patch: Value,
    },
    ProjectSettingsSet {
        key: &'static str,
        section: String,
        asset_name: Option<String>,
        property_path: Option<String>,
        values: Value,
    },
    /// Persists `EditorSettings.asyncShaderCompilation` (`m_AsyncShaderCompilation`) over binary
    /// FFI while the live atomic renderer toggle updates immediately.
    SetAsyncShaderCompilation {
        enabled: bool,
    },
    AnimationClipSetCurve {
        path: String,
        patch: Value,
    },
    AnimatorControllerEdit {
        path: String,
        patch: Value,
    },
    ImporterApply {
        data: NativeImporterData,
        action: ImporterApplyAction,
    },
    MaterialSetShader {
        path: String,
        shader_name: String,
    },
    // Built-in Core Windows (E017)
    NavMeshBake {
        agent_radius: f32,
        agent_height: f32,
        agent_slope: f32,
        agent_climb: f32,
        static_only: bool,
        collect_geometry: u8,
    },
    NavMeshClear,
    NavMeshSetArea {
        index: i32,
        name: String,
        cost: f32,
    },
    LightingSettingsSet {
        baked_gi: Option<bool>,
        realtime_gi: Option<bool>,
        lightmaps_mode: Option<String>,
        lightmap_max_size: Option<i32>,
        lightmap_resolution: Option<f32>,
        max_bounces: Option<i32>,
        ambient_occlusion: Option<bool>,
    },
    LightingBake,
    LightingClear,
    AnimationPreviewSample {
        go_id: String,
        clip_path: String,
        time: f32,
        active: bool,
    },
    AudioMixerMasterSet {
        volume_db: Option<f32>,
        paused: Option<bool>,
    },
    AudioMixerGroupSet {
        mixer_path: String,
        mixer_name: String,
        group_path: String,
        group_name: String,
        volume_db: Option<f32>,
        pitch: Option<f32>,
        muted: Option<bool>,
        solo: Option<bool>,
        bypass_effects: Option<bool>,
    },
    AudioMixerSnapshotSet {
        mixer_path: String,
        mixer_name: String,
        snapshot: String,
        time: f32,
    },
    OcclusionBake {
        smallest_occluder: f32,
        smallest_hole: f32,
        backface_threshold: f32,
    },
    OcclusionClear,
}

impl NativeGuiCommand {
    /// Coarse discriminant tag used to ensure coalesced commands only replace matching kinds.
    pub fn kind_key(&self) -> &'static str {
        match self {
            Self::PlayEnter { .. } => "play_enter",
            Self::PlayStop => "play_stop",
            Self::PlayPause => "play_pause",
            Self::PlayResume => "play_resume",
            Self::PlayStep { .. } => "play_step",
            Self::Undo { .. } => "undo",
            Self::Redo { .. } => "redo",
            Self::UndoBeginGroup { .. } => "undo_begin_group",
            Self::UndoEndGroup { .. } => "undo_end_group",
            Self::EditorSelectionSet { .. } => "editor_selection_set",
            Self::EditorToolSet { .. } => "editor_tool_set",
            Self::EditorCameraSet { .. } => "editor_camera_set",
            Self::EditorCameraFocus { .. } => "editor_camera_focus",
            Self::SceneDragPreview { .. } => "scene_drag_preview",
            Self::SceneDragCommit { .. } => "scene_drag_commit",
            Self::SceneMarqueeSelect { .. } => "scene_marquee_select",
            Self::SceneNew { .. } => "scene_new",
            Self::SceneOpen { .. } => "scene_open",
            Self::SceneClose { .. } => "scene_close",
            Self::SceneSetActive { .. } => "scene_set_active",
            Self::SceneSave { .. } => "scene_save",
            Self::SceneSaveAll => "scene_save_all",
            Self::GameObjectCreate { .. } => "gameobject_create",
            Self::GameObjectDuplicate { .. } => "gameobject_duplicate",
            Self::GameObjectDelete { .. } => "gameobject_delete",
            Self::GameObjectModify { .. } => "gameobject_modify",
            Self::TransformSet { .. } => "transform_set",
            Self::ComponentAdd { .. } => "component_add",
            Self::ComponentRemove { .. } => "component_remove",
            Self::ComponentSetEnabled { .. } => "component_set_enabled",
            Self::ComponentReorder { .. } => "component_reorder",
            Self::PropertySet { .. } => "property_set",
            Self::MultiGameObjectModify { .. } => "multi_gameobject_modify",
            Self::MultiTransformSet { .. } => "multi_transform_set",
            Self::MultiComponentAdd { .. } => "multi_component_add",
            Self::ComponentReset { .. } => "component_reset",
            Self::ComponentPasteAsNew { .. } => "component_paste_as_new",
            Self::MultiPropertySet { .. } => "multi_property_set",
            Self::ObjectIconSet { .. } => "object_icon_set",
            Self::ColliderEditSet { .. } => "collider_edit_set",
            Self::UiCreate { .. } => "ui_create",
            Self::PrefabInstantiate { .. } => "prefab_instantiate",
            Self::PrefabCreate { .. } => "prefab_create",
            Self::PrefabUnpack { .. } => "prefab_unpack",
            Self::PrefabOverrideApply { .. } => "prefab_override_apply",
            Self::PrefabOverrideRevert { .. } => "prefab_override_revert",
            Self::PrefabEditOpen { .. } => "prefab_edit_open",
            Self::PrefabEditSave => "prefab_edit_save",
            Self::PrefabEditClose { .. } => "prefab_edit_close",
            Self::StageNavigateTo { .. } => "stage_navigate_to",
            Self::PrefabStageSetOptions { .. } => "prefab_stage_set_options",
            Self::AssetPropertySet { .. } => "asset_property_set",
            Self::AssetCreate { .. } => "asset_create",
            Self::AssetCopy { .. } => "asset_copy",
            Self::AssetMove { .. } => "asset_move",
            Self::AssetDelete { .. } => "asset_delete",
            Self::AssetRefresh => "asset_refresh",
            Self::AssetReimport { .. } => "asset_reimport",
            Self::MenuExecute { .. } => "menu_execute",
            Self::CustomWindowClose { .. } => "custom_window_close",
            Self::OpenSpriteEditor { .. } => "open_sprite_editor",
            Self::ScriptsCompile { .. } => "scripts_compile",
            Self::TagsLayersSet { .. } => "tags_layers_set",
            Self::RenderSettingsSet { .. } => "render_settings_set",
            Self::PhysicsSettingsSet { .. } => "physics_settings_set",
            Self::BuildSettingsSet { .. } => "build_settings_set",
            Self::QualitySettingsSet { .. } => "quality_settings_set",
            Self::PlayerSettingsSet { .. } => "player_settings_set",
            Self::ProjectSettingsSet { .. } => "project_settings_set",
            Self::SetAsyncShaderCompilation { .. } => "set_async_shader_compilation",
            Self::AnimationClipSetCurve { .. } => "animation_clip_set_curve",
            Self::AnimatorControllerEdit { .. } => "animator_controller_edit",
            Self::ImporterApply { .. } => "importer_apply",
            Self::MaterialSetShader { .. } => "material_set_shader",
            Self::SceneVisibilitySet { .. } => "scene_visibility_set",
            Self::ScenePickingSet { .. } => "scene_picking_set",
            Self::GameObjectCopyPaste { .. } => "gameobject_copy_paste",
            Self::NavMeshBake { .. } => "navmesh_bake",
            Self::NavMeshClear => "navmesh_clear",
            Self::NavMeshSetArea { .. } => "navmesh_set_area",
            Self::LightingSettingsSet { .. } => "lighting_settings_set",
            Self::LightingBake => "lighting_bake",
            Self::LightingClear => "lighting_clear",
            Self::AnimationPreviewSample { .. } => "animation_preview_sample",
            Self::AudioMixerMasterSet { .. } => "audio_mixer_master_set",
            Self::AudioMixerGroupSet { .. } => "audio_mixer_group_set",
            Self::AudioMixerSnapshotSet { .. } => "audio_mixer_snapshot_set",
            Self::OcclusionBake { .. } => "occlusion_bake",
            Self::OcclusionClear => "occlusion_clear",
        }
    }
}

/// One queued typed GUI command executed on the main thread by `EditSession` over binary FFI.
#[derive(Clone, Debug, PartialEq)]
pub struct QueuedGuiCommand {
    pub command: NativeGuiCommand,
    pub label: String,
    pub refresh: RefreshFlags,
    pub coalesce_key: Option<String>,
    /// Monotonic sequence assigned when queuing `EditorSelectionSet` so `EditorApp` never
    /// overwrites an optimistic local selection with a stale `ReadStatus` snapshot in flight.
    pub selection_seq: Option<u64>,
}

/// Strongly typed native-FFI response returned directly to `EditorApp` (zero JSON / zero `ToolOutput`).
#[derive(Clone, Debug)]
pub enum NativeGuiResponse {
    Hierarchy {
        scenes: Vec<SceneTree>,
        elapsed: Duration,
    },
    AssetList {
        assets: Vec<AssetEntry>,
    },
    InspectorTransform {
        go_id: String,
        transform: Option<TransformData>,
    },
    InspectorProps {
        go_id: String,
        comp_id: String,
        props: Vec<SerializedProp>,
        meta: ComponentPropMeta,
    },
    ComponentCatalog {
        generation: u64,
        items: Vec<ComponentCatalogItem>,
    },
    FindReferencesInScene {
        label: String,
        matches: Vec<SceneReferenceMatch>,
    },
    MaterialProperties {
        path: String,
        props: Vec<SerializedProp>,
    },
    InspectorCustomGui {
        go_id: String,
        comp_id: String,
        stream: GuiStreamSnapshot,
    },
    CustomWindowsList {
        windows: Vec<CustomWindowMeta>,
    },
    CustomWindowRender {
        window_id: String,
        stream: GuiStreamSnapshot,
    },
    RuntimeStats {
        stats: RuntimeStatsData,
    },
    TagsLayers {
        data: Value,
    },
    RenderSettings {
        data: Value,
    },
    PhysicsSettings {
        data: Value,
    },
    BuildSettings {
        data: Value,
    },
    QualitySettings {
        data: Value,
    },
    PlayerSettings {
        data: Value,
    },
    ProjectSettingsPage {
        key: &'static str,
        result: Result<Value, String>,
    },
    ProjectSettingsWritten {
        key: &'static str,
        data: Value,
    },
    PackagesList {
        data: Value,
    },
    DynamicMenus {
        items: Vec<DynamicMenuItem>,
    },
    PrefabOverrides {
        go_id: String,
        overrides: PrefabOverridesData,
    },
    AssetInfo {
        path: String,
        info: Value,
    },
    AssetProperties {
        path: String,
        props: Vec<SerializedProp>,
    },
    ImporterData {
        path: String,
        result: Result<NativeImporterData, String>,
    },
    AssetCustomGui {
        path: String,
        stream: GuiStreamSnapshot,
    },
    ShaderList {
        shaders: Vec<NativeShaderInfo>,
    },
    AssetPreviewUpdated {
        path: String,
        info: NativeAssetPreviewInfo,
    },
    AudioWaveform {
        waveform: NativeAudioWaveform,
    },
    AudioPlayback {
        playback: NativeAudioPlaybackState,
    },
    AssetFind {
        query_id: u64,
        results: Vec<AssetEntry>,
    },
    AssetSubAssets {
        path: String,
        sub_assets: Vec<SubAssetEntry>,
    },
    AssetThumbnailRendered {
        result: NativeThumbnailResult,
        epoch: u64,
    },
    AnimationClip {
        path: String,
        data: Value,
    },
    AnimatorController {
        path: String,
        data: Value,
    },
    SceneValidate {
        report: Value,
    },
    NavMeshState {
        data: NavMeshStateData,
    },
    LightingState {
        data: LightingStateData,
    },
    LightExplorerState {
        data: LightExplorerData,
    },
    AudioMixerState {
        data: AudioMixerStateData,
    },
    PhysicsDebugStats {
        data: PhysicsDebugStatsData,
    },
    OcclusionState {
        data: OcclusionStateData,
    },
    CommandApplied {
        label: String,
        refresh: RefreshFlags,
        error: Option<String>,
    },
}

/// Shared typed channel connecting `EditorApp` and `EditSession` on the main thread.
pub struct EditorBridge {
    shared: Arc<SharedState>,
    pending_commands: Mutex<VecDeque<QueuedGuiCommand>>,
    pending_native_reads: Mutex<VecDeque<NativeGuiRequest>>,
    pending_native_responses: Mutex<VecDeque<NativeGuiResponse>>,
    mutation_revision: AtomicU64,
    inspector_revision: AtomicU64,
    asset_revision: AtomicU64,
    hierarchy_revision: AtomicU64,
    selection_sent_seq: AtomicU64,
    selection_applied_seq: AtomicU64,
    has_custom_windows: AtomicBool,
    settings_changed: AtomicBool,
    animator_changed: AtomicBool,
}

impl EditorBridge {
    pub fn new(shared: Arc<SharedState>) -> Arc<Self> {
        Arc::new(Self {
            shared,
            pending_commands: Mutex::new(VecDeque::new()),
            pending_native_reads: Mutex::new(VecDeque::new()),
            pending_native_responses: Mutex::new(VecDeque::new()),
            mutation_revision: AtomicU64::new(1),
            inspector_revision: AtomicU64::new(1),
            asset_revision: AtomicU64::new(1),
            hierarchy_revision: AtomicU64::new(1),
            selection_sent_seq: AtomicU64::new(0),
            selection_applied_seq: AtomicU64::new(0),
            has_custom_windows: AtomicBool::new(false),
            settings_changed: AtomicBool::new(false),
            animator_changed: AtomicBool::new(false),
        })
    }

    pub fn shared(&self) -> &Arc<SharedState> {
        &self.shared
    }

    /// Monotonic counter incremented whenever either the GUI OR an external MCP client mutates
    /// structural scene state (hierarchy, scenes, undo/redo, batch, settings).
    pub fn mutation_revision(&self) -> u64 {
        self.mutation_revision.load(Ordering::Acquire)
    }

    pub fn bump_mutation_revision(&self) {
        self.mutation_revision.fetch_add(1, Ordering::AcqRel);
        self.inspector_revision.fetch_add(1, Ordering::AcqRel);
    }

    /// Monotonic counter incremented for Inspector-only mutations (transforms, properties,
    /// material/light/camera/physics tweaks) so they refresh Inspector without forcing a
    /// full hierarchy rebuild.
    pub fn inspector_revision(&self) -> u64 {
        self.inspector_revision.load(Ordering::Acquire)
    }

    pub fn bump_inspector_revision(&self) {
        self.inspector_revision.fetch_add(1, Ordering::AcqRel);
    }

    /// Monotonic counter incremented when assets change (watcher, asset CRUD, refresh).
    pub fn asset_revision(&self) -> u64 {
        self.asset_revision.load(Ordering::Acquire)
    }

    pub fn bump_asset_revision(&self) {
        self.asset_revision.fetch_add(1, Ordering::AcqRel);
    }

    /// Monotonic counter incremented when the runtime scene hierarchy structurally changes.
    pub fn hierarchy_revision(&self) -> u64 {
        self.hierarchy_revision.load(Ordering::Acquire)
    }

    pub fn set_hierarchy_revision(&self, rev: u64) {
        self.hierarchy_revision.store(rev, Ordering::Release);
    }

    pub fn bump_hierarchy_revision(&self) {
        self.hierarchy_revision.fetch_add(1, Ordering::AcqRel);
    }

    /// True when at least one custom C# `EditorWindow` is open (zero-alloc bit from `Game.Frame`).
    pub fn has_custom_windows(&self) -> bool {
        self.has_custom_windows.load(Ordering::Acquire)
    }

    pub fn set_has_custom_windows(&self, open: bool) {
        self.has_custom_windows.store(open, Ordering::Release);
    }

    /// True while at least one local `EditorSelectionSet` command has been queued by the GUI
    /// and has not yet been applied and reflected in `SharedState`.
    pub fn has_pending_selection_command(&self) -> bool {
        self.selection_applied_seq.load(Ordering::Acquire)
            < self.selection_sent_seq.load(Ordering::Acquire)
    }

    /// Marks local selection commands up through `seq` as applied and synced into `SharedState`.
    pub fn ack_selection_seq(&self, seq: u64) {
        self.selection_applied_seq.fetch_max(seq, Ordering::AcqRel);
    }

    fn next_selection_seq(&self, command: &NativeGuiCommand) -> Option<u64> {
        matches!(command, NativeGuiCommand::EditorSelectionSet { .. })
            .then(|| self.selection_sent_seq.fetch_add(1, Ordering::AcqRel) + 1)
    }

    /// Enqueues a direct typed/binary native panel read or custom-GUI event dispatch, deduplicating
    /// identical pending read-only polls while preserving every user interaction event.
    pub fn request_native(&self, req: NativeGuiRequest) {
        let mut q = self
            .pending_native_reads
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        let is_event = matches!(
            req,
            NativeGuiRequest::InspectorCustomGuiEvents { .. }
                | NativeGuiRequest::CustomWindowEvents { .. }
        );
        if !is_event && q.iter().any(|existing| existing == &req) {
            return;
        }
        q.push_back(req);
    }

    /// Pops the next queued native GUI read (called by `EditSession` on the main thread).
    pub fn pop_native_read(&self) -> Option<NativeGuiRequest> {
        self.pending_native_reads
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .pop_front()
    }

    /// Enqueues a strongly typed GUI authoring command (executed over direct binary FFI).
    pub fn send_command(
        &self,
        command: NativeGuiCommand,
        label: impl Into<String>,
        refresh: RefreshFlags,
    ) {
        let mut q = self
            .pending_commands
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        let selection_seq = self.next_selection_seq(&command);
        q.push_back(QueuedGuiCommand {
            command,
            label: label.into(),
            refresh,
            coalesce_key: None,
            selection_seq,
        });
    }

    /// Enqueues a coalesced typed GUI command, replacing any un-popped command with the same
    /// `(kind, coalesce_key)` up to the nearest non-coalesced barrier (such as Undo group
    /// boundaries) so 60 FPS interactive drags never accumulate stale writes.
    pub fn coalesce_command(
        &self,
        coalesce_key: impl Into<String>,
        command: NativeGuiCommand,
        label: impl Into<String>,
        refresh: RefreshFlags,
    ) {
        let key = coalesce_key.into();
        let kind = command.kind_key();
        let mut q = self
            .pending_commands
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        let selection_seq = self.next_selection_seq(&command);
        for existing in q.iter_mut().rev() {
            if existing.coalesce_key.is_none() {
                break;
            }
            if existing.command.kind_key() == kind
                && existing.coalesce_key.as_deref() == Some(key.as_str())
            {
                existing.command = command;
                existing.refresh.merge(refresh);
                if let Some(seq) = selection_seq {
                    existing.selection_seq =
                        Some(existing.selection_seq.map_or(seq, |p| p.max(seq)));
                }
                return;
            }
        }
        q.push_back(QueuedGuiCommand {
            command,
            label: label.into(),
            refresh,
            coalesce_key: Some(key),
            selection_seq,
        });
    }

    /// Pops the next queued typed GUI command (called by `EditSession` on the main thread).
    pub fn pop_native_command(&self) -> Option<QueuedGuiCommand> {
        self.pending_commands
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .pop_front()
    }

    /// Pushes a completed typed native GUI response back to `EditorApp`.
    pub fn push_native_response(&self, resp: NativeGuiResponse) {
        self.pending_native_responses
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .push_back(resp);
    }

    /// Drains all completed typed native GUI responses (called by `EditorApp`).
    pub fn drain_native_responses(&self, out: &mut Vec<NativeGuiResponse>) {
        let mut q = self
            .pending_native_responses
            .lock()
            .unwrap_or_else(|e| e.into_inner());
        while let Some(resp) = q.pop_front() {
            out.push(resp);
        }
    }

    /// External edits do not have a GUI response tag. Coalesce invalidations until
    /// the next editor tick, including changes made by Undo and Redo.
    pub fn invalidate_editors(&self, tool: &str) {
        let batch = matches!(tool, "undo" | "redo" | "undo_redo" | "batch_execute");
        if batch
            || matches!(
                tool,
                "project_settings_set"
                    | "player_settings_set"
                    | "build_settings_set"
                    | "quality_settings_set"
                    | "tags_layers_set"
                    | "physics_settings_set"
                    | "render_settings_set"
            )
        {
            self.settings_changed.store(true, Ordering::Release);
        }
        if batch
            || matches!(
                tool,
                "animator_controller_edit" | "animator_controller_create"
            )
        {
            self.animator_changed.store(true, Ordering::Release);
        }
    }

    pub(crate) fn take_editor_changes(&self) -> (bool, bool) {
        (
            self.settings_changed.swap(false, Ordering::AcqRel),
            self.animator_changed.swap(false, Ordering::AcqRel),
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn coalesce_command_replaces_pending_writes_and_preserves_refresh_flags() {
        let bridge = EditorBridge::new(Arc::new(SharedState::new()));
        for i in 0..60 {
            bridge.coalesce_command(
                "tf::pos::go1",
                NativeGuiCommand::TransformSet {
                    id: "go1".into(),
                    space: "local".into(),
                    position: None,
                    local_position: Some([i as f32, 0.0, 0.0]),
                    euler_angles: None,
                    local_euler_angles: None,
                    local_scale: None,
                    undo_group_name: None,
                },
                "Move Transform",
                RefreshFlags::new(false, i == 10, false),
            );
        }
        bridge.coalesce_command(
            "tf::rot::go1",
            NativeGuiCommand::TransformSet {
                id: "go1".into(),
                space: "local".into(),
                position: None,
                local_position: None,
                euler_angles: None,
                local_euler_angles: Some([0.0, 45.0, 0.0]),
                local_scale: None,
                undo_group_name: None,
            },
            "Rotate Transform",
            RefreshFlags::NONE,
        );

        let first = bridge.pop_native_command().expect("coalesced pos command");
        assert!(matches!(
            first.command,
            NativeGuiCommand::TransformSet {
                local_position: Some([x, 0.0, 0.0]),
                ..
            } if (x - 59.0).abs() < 1e-4
        ));
        assert_eq!(first.refresh, RefreshFlags::new(false, true, false));

        let second = bridge
            .pop_native_command()
            .expect("separate key rot command");
        assert!(matches!(
            second.command,
            NativeGuiCommand::TransformSet {
                local_euler_angles: Some([0.0, y, 0.0]),
                ..
            } if (y - 45.0).abs() < 1e-4
        ));
        assert!(bridge.pop_native_command().is_none());
    }

    #[test]
    fn inspector_revision_does_not_bump_structural_mutation_revision() {
        let bridge = EditorBridge::new(Arc::new(SharedState::new()));
        let m0 = bridge.mutation_revision();
        let i0 = bridge.inspector_revision();
        bridge.bump_inspector_revision();
        assert_eq!(bridge.mutation_revision(), m0);
        assert_eq!(bridge.inspector_revision(), i0 + 1);

        bridge.bump_mutation_revision();
        assert_eq!(bridge.mutation_revision(), m0 + 1);
        assert_eq!(bridge.inspector_revision(), i0 + 2);
    }

    #[test]
    fn coalesce_command_does_not_cross_undo_or_non_coalesced_barriers() {
        let bridge = EditorBridge::new(Arc::new(SharedState::new()));
        let make_tf = |x: f32| NativeGuiCommand::TransformSet {
            id: "go1".into(),
            space: "local".into(),
            position: None,
            local_position: Some([x, 0.0, 0.0]),
            euler_angles: None,
            local_euler_angles: None,
            local_scale: None,
            undo_group_name: None,
        };
        bridge.send_command(
            NativeGuiCommand::UndoBeginGroup {
                name: "Move 1".into(),
            },
            "Begin 1",
            RefreshFlags::NONE,
        );
        bridge.coalesce_command(
            "tf::pos::go1",
            make_tf(1.0),
            "Move 1",
            RefreshFlags::new(false, true, false),
        );
        bridge.send_command(
            NativeGuiCommand::UndoEndGroup { collapse: true },
            "End 1",
            RefreshFlags::NONE,
        );
        bridge.send_command(
            NativeGuiCommand::UndoBeginGroup {
                name: "Move 2".into(),
            },
            "Begin 2",
            RefreshFlags::NONE,
        );
        bridge.coalesce_command("tf::pos::go1", make_tf(2.0), "Move 2", RefreshFlags::NONE);
        bridge.coalesce_command(
            "tf::pos::go1",
            make_tf(3.0),
            "Move 2",
            RefreshFlags::new(false, true, false),
        );
        bridge.send_command(
            NativeGuiCommand::UndoEndGroup { collapse: true },
            "End 2",
            RefreshFlags::NONE,
        );

        let mut drained = Vec::new();
        while let Some(cmd) = bridge.pop_native_command() {
            drained.push(cmd);
        }
        let kinds: Vec<&str> = drained.iter().map(|c| c.command.kind_key()).collect();
        assert_eq!(
            kinds,
            vec![
                "undo_begin_group",
                "transform_set",
                "undo_end_group",
                "undo_begin_group",
                "transform_set",
                "undo_end_group",
            ]
        );
        assert!(matches!(
            drained[1].command,
            NativeGuiCommand::TransformSet {
                local_position: Some([x, 0.0, 0.0]),
                ..
            } if (x - 1.0).abs() < 1e-4
        ));
        assert!(matches!(
            drained[4].command,
            NativeGuiCommand::TransformSet {
                local_position: Some([x, 0.0, 0.0]),
                ..
            } if (x - 3.0).abs() < 1e-4
        ));
    }

    #[test]
    fn static_guard_editor_ui_has_zero_legacy_json_bridge_or_mcp_command_calls() {
        let manifest_dir = std::path::Path::new(env!("CARGO_MANIFEST_DIR"));
        let src_dir = manifest_dir.join("src");
        let mut stack = vec![src_dir];
        let mut violations = Vec::new();
        while let Some(dir) = stack.pop() {
            for entry in std::fs::read_dir(&dir).expect("read src dir").flatten() {
                let path = entry.path();
                if path.is_dir() {
                    stack.push(path);
                } else if path.extension().and_then(|e| e.to_str()) == Some("rs") {
                    let content = std::fs::read_to_string(&path).expect("read rs");
                    let rel = path
                        .strip_prefix(manifest_dir)
                        .unwrap_or(&path)
                        .display()
                        .to_string()
                        .replace('\\', "/");
                    let mut in_static_guard = false;
                    let mut guard_brace_depth = 0usize;
                    for (idx, line) in content.lines().enumerate() {
                        let trimmed = line.trim();
                        if rel == "src/bridge.rs"
                            && trimmed.starts_with(
                                "fn static_guard_editor_ui_has_zero_legacy_json_bridge_or_mcp_command_calls",
                            )
                        {
                            in_static_guard = true;
                            guard_brace_depth = 0;
                        }
                        if in_static_guard {
                            for ch in line.chars() {
                                if ch == '{' {
                                    guard_brace_depth += 1;
                                } else if ch == '}' {
                                    guard_brace_depth = guard_brace_depth.saturating_sub(1);
                                    if guard_brace_depth == 0 {
                                        in_static_guard = false;
                                    }
                                }
                            }
                            continue;
                        }
                        if trimmed.starts_with("//") {
                            continue;
                        }
                        for forbidden in [
                            "McpCommand",
                            "EditMcpBridge",
                            "GuiToolRequest",
                            "GuiToolResponse",
                            "RequestTag",
                            "ToolOutput",
                            "in_flight_gui",
                            "mcp-exec",
                            "mcp-status",
                            ".mutate(",
                            ".mutate_tagged(",
                            ".coalesce_mutate(",
                            "bridge.request(",
                            "b.request(",
                        ] {
                            if line.contains(forbidden) {
                                violations
                                    .push(format!("{rel}:{}: contains `{forbidden}`", idx + 1));
                            }
                        }
                    }
                }
            }
        }
        assert!(
            violations.is_empty(),
            "Found legacy JSON / McpCommand bridge calls in unbound-editor-ui:\n{}",
            violations.join("\n")
        );
    }
}
