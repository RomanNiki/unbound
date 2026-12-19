//! Top-level native Rust GPU Editor host (`EditorApp`) implementing `unbound_app::overlay::EditorOverlay`.

use crate::{
    bridge::{
        EditorBridge, EditorCameraPatch, NativeGuiCommand, NativeGuiRequest, NativeGuiResponse,
        RefreshFlags, parse_instance_id_from_handle,
    },
    imgui_stream::{self, GuiStreamSnapshot},
    layout::{DockAction, EditorDockLayout, EditorTab, clamp_bounds_to_monitors},
    panels,
    shortcuts::{self, ShortcutAction},
    state::{
        ActiveViewportKind, AssetEntry, CustomWindowEntry, DynamicMenuItem, EditorState,
        EditorTool, GamePlayFocusMode, PivotMode, PivotSpace, PrefabOverrideEntry,
        PrefabOverridesData, PrefabStageExitAction, ProfilerSample, SceneShadingMode,
        SerializedProp,
    },
    theme::ThemePreset,
};
use egui_dock::{DockArea, TabViewer};
use serde_json::Value;
use std::{
    collections::{HashMap, HashSet},
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
    },
    time::{Duration, Instant},
};
use unbound_app::overlay::{
    EditorOverlay, HeadlessOverlayRenderContext, MonitorWorkArea, OverlayRenderContext,
    OverlayViewportRouting, SecondaryWindowCommand, SecondaryWindowGeometry, SecondaryWindowId,
    SecondaryWindowSpec, ViewportBlitter,
};
use winit::{event::WindowEvent, window::Window};

const SAVE_PREFAB_QUIT_LABEL: &str = "Save Prefab Stage (Quit)";
const SAVE_SCENES_QUIT_LABEL: &str = "Save All Scenes (Quit)";

struct SecondaryOsWindowState {
    winit_state: egui_winit::State,
    title: String,
    last_ppp: f32,
    focused: bool,
}

struct ViewportGpuTarget {
    texture: wgpu::Texture,
    view: wgpu::TextureView,
    egui_id: egui::TextureId,
    size: (u32, u32),
    format: wgpu::TextureFormat,
}

/// Maximum age of a cached idle Play Mode egui tessellation before rebuilding toolbar telemetry
/// (20 Hz idle refresh while Game View blits every frame at full uncapped FPS).
const PLAY_UI_CACHE_MAX_AGE: Duration = Duration::from_millis(50);

#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) struct PlayUiCacheKey {
    pub(crate) target_size: (u32, u32),
    pub(crate) ppp_bits: u32,
    pub(crate) scene_tex_id: Option<egui::TextureId>,
    pub(crate) scene_tex_size: (u32, u32),
    pub(crate) game_tex_id: Option<egui::TextureId>,
    pub(crate) game_tex_size: (u32, u32),
    pub(crate) is_paused: bool,
    pub(crate) cursor_locked: bool,
    pub(crate) active_viewport_kind: ActiveViewportKind,
    pub(crate) mutation_rev: u64,
    pub(crate) inspector_rev: u64,
    pub(crate) asset_rev: u64,
    pub(crate) hierarchy_rev: u64,
    pub(crate) session_generation: u64,
    pub(crate) hierarchy_cache_version: u64,
    pub(crate) assets_cache_version: u64,
    pub(crate) console_last_seq: u64,
    pub(crate) console_counts: (usize, usize, usize, usize),
    pub(crate) has_toast: bool,
    pub(crate) show_stats: bool,
}

struct PlayUiRenderCache {
    key: PlayUiCacheKey,
    tris: Vec<egui::ClippedPrimitive>,
    screen_desc: egui_wgpu::ScreenDescriptor,
    built_at: Instant,
    egui_requested_repaint: bool,
}

/// Pure eligibility check for reusing the cached Play Mode `egui` tessellation on an idle frame
/// while still blitting the live Game View GPU frame every frame.
#[allow(clippy::too_many_arguments)]
pub(crate) fn can_reuse_play_ui_cache(
    is_playing: bool,
    raw_input_has_events: bool,
    dirty: bool,
    egui_requested_repaint: bool,
    has_active_modal_or_overlay: bool,
    has_active_drag: bool,
    profiler_visible: bool,
    key_matches: bool,
    age: Duration,
) -> bool {
    is_playing
        && !raw_input_has_events
        && !dirty
        && !egui_requested_repaint
        && !has_active_modal_or_overlay
        && !has_active_drag
        && !profiler_visible
        && key_matches
        && age < PLAY_UI_CACHE_MAX_AGE
}

/// Pure eligibility check for populating the Play Mode `egui` tessellation cache after a full
/// `ui_frame` + `paint_frame` pass. Rejects transitional frames (input events, state mutations
/// applied after `ctx.run`, active modals/drags/profiler, or frames that freed egui textures).
#[allow(clippy::too_many_arguments)]
pub(crate) fn can_populate_play_ui_cache(
    is_playing: bool,
    had_input_events: bool,
    has_active_modal_or_overlay: bool,
    has_active_drag: bool,
    profiler_visible: bool,
    key_unchanged: bool,
    had_freed_textures: bool,
) -> bool {
    is_playing
        && !had_input_events
        && !has_active_modal_or_overlay
        && !has_active_drag
        && !profiler_visible
        && key_unchanged
        && !had_freed_textures
}

/// Native GPU Editor GUI hosted on top of `unbound-app` and wired to `EditSession` via [`EditorBridge`].
pub struct EditorApp {
    ctx: egui::Context,
    winit_state: Option<egui_winit::State>,
    renderer: Option<egui_wgpu::Renderer>,
    scene_viewport_target: Option<ViewportGpuTarget>,
    game_viewport_target: Option<ViewportGpuTarget>,
    asset_preview_target: Option<ViewportGpuTarget>,
    custom_gui_textures: HashMap<imgui_stream::CustomGuiTextureKey, (ViewportGpuTarget, u64)>,
    state: EditorState,
    layout: EditorDockLayout,
    persist_layout: bool,
    lock_tabs: bool,
    dock_targets: Vec<(EditorTab, usize, bool)>,
    bridge: Arc<EditorBridge>,
    native_response_scratch: Vec<NativeGuiResponse>,
    shortcut_actions_scratch: Vec<ShortcutAction>,
    last_runtime_stats_poll: Instant,
    last_hierarchy_completed: Instant,
    last_hierarchy_duration: Duration,
    hierarchy_in_flight: bool,
    hierarchy_play_deferred: bool,
    hierarchy_force_immediate: bool,
    assets_in_flight: bool,
    inspector_in_flight: bool,
    custom_windows_in_flight: bool,
    runtime_stats_in_flight: bool,
    audio_mixer_in_flight: bool,
    physics_debug_in_flight: bool,
    last_audio_mixer_poll: Instant,
    last_physics_debug_poll: Instant,
    last_profiler_detailed_synced: bool,
    console_loaded_full: bool,
    pre_frame_dispatched: bool,
    last_scene_window_mode: ActiveViewportKind,
    last_render_both_viewports: bool,
    last_render_scene_in_play: bool,
    last_synced_game_viewport_size: (u32, u32),
    last_synced_scene_viewport_size: (u32, u32),
    native_shortcuts_synced: bool,
    maximized_for_play: bool,
    rmb_held: bool,
    was_viewport_dragging: bool,
    frame_counter: u64,
    reopen_launcher_flag: Arc<AtomicBool>,
    prewarm_modal: panels::prewarm_modal::PrewarmModalState,
    play_ui_cache: Option<PlayUiRenderCache>,
    play_ui_cache_dirty: bool,
    secondary_os_windows: HashMap<u64, SecondaryOsWindowState>,
    pending_secondary_opens: HashSet<u64>,
    monitors: Vec<MonitorWorkArea>,
    scene_viewport_window: Option<u64>,
    game_viewport_window: Option<u64>,
    scene_viewport_ppp: f32,
    game_viewport_ppp: f32,
    window_wants_kb: HashMap<Option<u64>, bool>,
    main_window_focused: bool,
    step_counter: u64,
    last_gpu_blit_step: u64,
    frame_timing_recorded_this_step: bool,
}

/// Adaptive Play Mode hierarchy refresh cooldown after the previous snapshot completes:
/// never faster than 250 ms and never spending more than ~10% of frame time (capped at 5 s).
pub(crate) fn play_hierarchy_cooldown(last_duration: Duration) -> Duration {
    last_duration
        .saturating_mul(10)
        .clamp(Duration::from_millis(250), Duration::from_millis(5000))
}

/// Converts a logical `egui::Rect` into:
/// 1. Unclamped physical window-relative pixel rect `[x, y, width, height]` for exact mouse
///    picking and 3D gizmo hit-testing at any Retina `scale_factor` / zoom level (even when
///    the physical viewport exceeds the 4096 px GPU texture clamp).
/// 2. Clamped GPU render target dimensions `(width, height)` in `[64, 4096]`.
pub(crate) fn compute_viewport_routing_rect(
    logical_rect: egui::Rect,
    pixels_per_point: f32,
) -> ([f32; 4], (u32, u32)) {
    let ppp = if pixels_per_point.is_finite() && pixels_per_point > 0.0 {
        pixels_per_point
    } else {
        1.0
    };
    let raw_w = (logical_rect.width() * ppp).max(1.0);
    let raw_h = (logical_rect.height() * ppp).max(1.0);
    let tex_w = raw_w.round().clamp(64.0, 4096.0) as u32;
    let tex_h = raw_h.round().clamp(64.0, 4096.0) as u32;
    (
        [
            logical_rect.min.x * ppp,
            logical_rect.min.y * ppp,
            raw_w,
            raw_h,
        ],
        (tex_w, tex_h),
    )
}

impl EditorApp {
    pub fn new(
        bridge: Arc<EditorBridge>,
        initial_theme: ThemePreset,
        reopen_launcher_flag: Arc<AtomicBool>,
    ) -> Self {
        Self::new_with_persistence(bridge, initial_theme, reopen_launcher_flag, true)
    }

    /// Creates a headless overlay instance using a fresh default layout that never loads or
    /// overwrites the user's persisted Editor dock layout on disk.
    pub fn new_headless(
        bridge: Arc<EditorBridge>,
        initial_theme: ThemePreset,
        reopen_launcher_flag: Arc<AtomicBool>,
    ) -> Self {
        Self::new_with_persistence(bridge, initial_theme, reopen_launcher_flag, false)
    }

    fn new_with_persistence(
        bridge: Arc<EditorBridge>,
        initial_theme: ThemePreset,
        reopen_launcher_flag: Arc<AtomicBool>,
        persist_layout: bool,
    ) -> Self {
        let ctx = egui::Context::default();
        // Multi-window Editor UI manages its own native OS secondary windows via `unbound-app`
        // while sharing this single `egui::Context` and `egui_wgpu::Renderer` (and all GPU textures).
        ctx.set_embed_viewports(false);
        let mut state = EditorState::new(initial_theme);
        state.preferences = panels::preferences::EditorPreferences::load_default();
        if let Some(saved_preset) = state.preferences.general.theme_preset {
            state.set_theme_preset(saved_preset);
        }
        state.preferences.clone().apply_to_state(&mut state);
        state.shortcuts_store = shortcuts::ShortcutProfileStore::load_default();
        state.recompile_shortcuts();
        state.theme.apply_to_egui(&ctx);
        if let Ok(section_env) = std::env::var("UNBOUND_EDIT_PREFS_SECTION") {
            let sec = match section_env.trim().to_ascii_lowercase().as_str() {
                "general" => Some(panels::preferences::PreferencesSection::General),
                "external" | "external_tools" | "externaltools" => {
                    Some(panels::preferences::PreferencesSection::ExternalTools)
                }
                "colors" => Some(panels::preferences::PreferencesSection::Colors),
                "scene" | "scene_view" | "sceneview" => {
                    Some(panels::preferences::PreferencesSection::SceneView)
                }
                "cache" | "gi_cache" | "gicache" => {
                    Some(panels::preferences::PreferencesSection::GiCacheAndAssetPipeline)
                }
                "diagnostics" => Some(panels::preferences::PreferencesSection::Diagnostics),
                _ => None,
            };
            if let Some(s) = sec {
                state.preferences_ui.active_section = s;
            }
        }
        if let Ok(initial_asset) = std::env::var("UNBOUND_EDIT_SELECT_ASSET")
            && !initial_asset.is_empty()
        {
            state.selected_asset_path = Some(initial_asset.clone());
            state.asset_preview.select_asset(&initial_asset);
            if let Ok(ch) = std::env::var("UNBOUND_EDIT_PREVIEW_CHANNEL")
                && let Ok(mask) = ch.parse::<u8>()
            {
                state.asset_preview.channel_mask = mask.min(5);
            }
            state.inspector_dirty = true;
        }
        let mut layout = if persist_layout {
            EditorDockLayout::new()
        } else {
            EditorDockLayout::from_preset(crate::layout::LayoutPreset::Default)
        };
        let has_layout_env_override = apply_layout_env_overrides(
            &mut layout,
            &mut state,
            std::env::var("UNBOUND_EDIT_LAYOUT").ok().as_deref(),
            std::env::var("UNBOUND_EDIT_OPEN_TABS").ok().as_deref(),
            std::env::var("UNBOUND_EDIT_POPOUT_TABS").ok().as_deref(),
        );
        let persist_layout = persist_layout && !has_layout_env_override;
        let now = Instant::now();
        Self {
            ctx,
            winit_state: None,
            renderer: None,
            scene_viewport_target: None,
            game_viewport_target: None,
            asset_preview_target: None,
            custom_gui_textures: HashMap::new(),
            state,
            layout,
            persist_layout,
            lock_tabs: false,
            dock_targets: Vec::new(),
            bridge,
            native_response_scratch: Vec::with_capacity(32),
            shortcut_actions_scratch: Vec::with_capacity(16),
            last_runtime_stats_poll: now - Duration::from_secs(5),
            last_hierarchy_completed: now - Duration::from_secs(5),
            last_hierarchy_duration: Duration::ZERO,
            hierarchy_in_flight: false,
            hierarchy_play_deferred: false,
            hierarchy_force_immediate: true,
            assets_in_flight: false,
            inspector_in_flight: false,
            custom_windows_in_flight: false,
            runtime_stats_in_flight: false,
            audio_mixer_in_flight: false,
            physics_debug_in_flight: false,
            last_audio_mixer_poll: now - Duration::from_secs(5),
            last_physics_debug_poll: now - Duration::from_secs(5),
            last_profiler_detailed_synced: false,
            console_loaded_full: false,
            pre_frame_dispatched: false,
            last_scene_window_mode: ActiveViewportKind::Scene,
            last_render_both_viewports: false,
            last_render_scene_in_play: false,
            last_synced_game_viewport_size: (0, 0),
            last_synced_scene_viewport_size: (0, 0),
            native_shortcuts_synced: false,
            maximized_for_play: false,
            rmb_held: false,
            was_viewport_dragging: false,
            frame_counter: 0,
            reopen_launcher_flag,
            prewarm_modal: panels::prewarm_modal::PrewarmModalState::default(),
            play_ui_cache: None,
            play_ui_cache_dirty: true,
            secondary_os_windows: HashMap::new(),
            pending_secondary_opens: HashSet::new(),
            monitors: Vec::new(),
            scene_viewport_window: None,
            game_viewport_window: None,
            scene_viewport_ppp: 1.0,
            game_viewport_ppp: 1.0,
            window_wants_kb: HashMap::new(),
            main_window_focused: true,
            step_counter: 0,
            last_gpu_blit_step: u64::MAX,
            frame_timing_recorded_this_step: false,
        }
    }

    /// Attaches a live [`unbound_runtime::prewarm::PrewarmProgressHandle`] so `EditorApp` renders
    /// the native Unity-style "Importing Assets" modal while upfront prewarming runs in the
    /// background (zero JSON, zero per-frame allocations).
    pub fn with_prewarm_progress(
        mut self,
        handle: Option<unbound_runtime::prewarm::PrewarmProgressHandle>,
    ) -> Self {
        self.prewarm_modal.set_handle(handle);
        self
    }

    /// Replaces the tracked upfront prewarm progress handle at runtime.
    pub fn set_prewarm_progress(
        &mut self,
        handle: Option<unbound_runtime::prewarm::PrewarmProgressHandle>,
    ) {
        self.prewarm_modal.set_handle(handle);
    }

    pub(crate) fn handle_secondary_window_state_event(
        &mut self,
        id: SecondaryWindowId,
        event: &WindowEvent,
    ) {
        if !matches!(event, WindowEvent::RedrawRequested) {
            self.play_ui_cache_dirty = true;
        }
        if let WindowEvent::Focused(focused) = event {
            if let Some(os_win) = self.secondary_os_windows.get_mut(&id.0) {
                os_win.focused = *focused;
            }
            if !*focused {
                self.rmb_held = false;
                if self.scene_viewport_window == Some(id.0) {
                    self.state.scene_viewport_hovered = false;
                }
                if self.game_viewport_window == Some(id.0) {
                    self.state.game_viewport_hovered = false;
                }
            }
        }
        if matches!(event, WindowEvent::CursorLeft { .. }) {
            if self.scene_viewport_window == Some(id.0) {
                self.state.scene_viewport_hovered = false;
            }
            if self.game_viewport_window == Some(id.0) {
                self.state.game_viewport_hovered = false;
            }
        }
        if let WindowEvent::Resized(size) = event
            && (size.width == 0 || size.height == 0)
        {
            if self.scene_viewport_window == Some(id.0) {
                self.state.scene_viewport_hovered = false;
                self.state.scene_viewport_rect = None;
            }
            if self.game_viewport_window == Some(id.0) {
                self.state.game_viewport_hovered = false;
                self.state.game_viewport_rect = None;
            }
        }
        if let WindowEvent::MouseInput {
            state,
            button: winit::event::MouseButton::Right,
            ..
        } = event
        {
            self.rmb_held = *state == winit::event::ElementState::Pressed;
        }
    }

    fn effective_pixels_per_point(&self, window: &Window) -> f32 {
        let ctx_ppp = self.ctx.pixels_per_point();
        if ctx_ppp.is_finite() && ctx_ppp > 0.0 {
            ctx_ppp
        } else {
            let win_scale = window.scale_factor() as f32;
            if win_scale.is_finite() && win_scale > 0.0 {
                win_scale
            } else {
                1.0
            }
        }
    }

    fn ensure_named_viewport_target<'a>(
        renderer: &mut egui_wgpu::Renderer,
        slot: &'a mut Option<ViewportGpuTarget>,
        label: &'static str,
        device: &wgpu::Device,
        desired_size: (u32, u32),
    ) -> Option<(
        &'a wgpu::TextureView,
        (u32, u32),
        wgpu::TextureFormat,
        egui::TextureId,
    )> {
        let w = desired_size.0.clamp(64, 4096);
        let h = desired_size.1.clamp(64, 4096);
        // Non-sRGB Rgba8Unorm: Presenter's blit shader outputs exact sRGB-encoded pixels when
        // target_format.is_srgb() == false, and egui samples them 1:1 into the Unorm surface.
        let format = wgpu::TextureFormat::Rgba8Unorm;

        let needs_recreate = slot
            .as_ref()
            .is_none_or(|t| t.size != (w, h) || t.format != format);

        if needs_recreate {
            let texture = device.create_texture(&wgpu::TextureDescriptor {
                label: Some(label),
                size: wgpu::Extent3d {
                    width: w,
                    height: h,
                    depth_or_array_layers: 1,
                },
                mip_level_count: 1,
                sample_count: 1,
                dimension: wgpu::TextureDimension::D2,
                format,
                usage: wgpu::TextureUsages::RENDER_ATTACHMENT
                    | wgpu::TextureUsages::TEXTURE_BINDING,
                view_formats: &[],
            });
            let view = texture.create_view(&wgpu::TextureViewDescriptor::default());
            if let Some(existing) = slot.as_mut() {
                renderer.update_egui_texture_from_wgpu_texture(
                    device,
                    &view,
                    wgpu::FilterMode::Linear,
                    existing.egui_id,
                );
                existing.texture = texture;
                existing.view = view;
                existing.size = (w, h);
                existing.format = format;
            } else {
                let egui_id =
                    renderer.register_native_texture(device, &view, wgpu::FilterMode::Linear);
                *slot = Some(ViewportGpuTarget {
                    texture,
                    view,
                    egui_id,
                    size: (w, h),
                    format,
                });
            }
        }

        let target = slot.as_ref()?;
        Some((&target.view, target.size, target.format, target.egui_id))
    }

    /// Records one engine-step wall-clock frame interval into the Game View Statistics
    /// `fps_smoothed` / `frame_ms_smoothed` EMA. Called once per engine step (even when a
    /// non-blocking `AutoNoVsync` swapchain present is skipped) so Stats FPS always reflects the
    /// real engine frame rate rather than a throttled swapchain blit cadence.
    pub(crate) fn record_engine_frame_timing(&mut self, now: Instant) {
        self.frame_counter = self.frame_counter.wrapping_add(1);
        let dt_ms = now
            .saturating_duration_since(self.state.last_frame_instant)
            .as_secs_f32()
            * 1000.0;
        self.state.last_frame_instant = now;
        if dt_ms > 0.05 && dt_ms < 500.0 {
            self.state.frame_ms_smoothed = self.state.frame_ms_smoothed * 0.9 + dt_ms * 0.1;
            self.state.fps_smoothed = (1000.0 / self.state.frame_ms_smoothed.max(0.1)).min(999.0);
        }
    }

    fn sync_from_shared_and_bridge(&mut self, record_frame_timing: bool) {
        self.sync_shared_and_responses_inner(record_frame_timing, true);
        self.dispatch_bridge_requests();
        self.pre_frame_dispatched = true;
    }

    /// Syncs SharedState status, console tail/panel, and drains completed responses without
    /// re-dispatching periodic polling requests (used post-frame in `render()` so a single frame
    /// never dispatches duplicate bridge reads).
    fn sync_shared_and_responses(&mut self, record_frame_timing: bool) {
        self.sync_shared_and_responses_inner(record_frame_timing, !record_frame_timing);
    }

    fn sync_shared_and_responses_inner(
        &mut self,
        record_frame_timing: bool,
        scan_idle_console: bool,
    ) {
        if let Some(job) = &mut self.state.build_job
            && job.update()
        {
            let msg = if matches!(job.result, Some(Ok(()))) {
                "Build completed"
            } else {
                "Build failed — see Progress"
            };
            self.state.toast(msg);
        }
        let now = Instant::now();
        if record_frame_timing {
            self.record_engine_frame_timing(now);
        }

        // 1. Read live engine StatusSnapshot from SharedState (cheap RwLock clone).
        //    Check selection ack BEFORE reading the snapshot (acquire-release ordering with
        //    EditSession::exec_native_gui_command) so a stale snapshot never clobbers an
        //    in-flight optimistic Hierarchy selection.
        let selection_sync_pending = self.bridge.has_pending_selection_command();
        let was_playing = self.state.status.is_playing;
        let snap = self.bridge.shared().snapshot();
        let now_playing = snap.is_playing;
        let gen_changed = snap.session_generation != self.state.last_seen_generation;
        if gen_changed {
            self.state.last_seen_generation = snap.session_generation;
            self.state.settings_dirty = true;
            self.state.hierarchy_dirty = true;
            self.hierarchy_force_immediate = true;
            self.state.inspector_dirty = true;
            self.state.dynamic_menus_dirty = true;
            self.state.project_thumbnails.invalidate_all();
            self.state.project_sub_assets.clear();
            self.state.project_sub_assets_in_flight.clear();
            if self.state.console_clear_on_recompile {
                let _ = self.bridge.shared().console_clear();
                self.state.console_entries.clear();
                self.state.console_selected_seq = None;
                self.state.console_counts = self.bridge.shared().console_counts();
            }
        }

        // Handle Play Mode entry / exit focus & layout transitions cleanly.
        if !was_playing && now_playing {
            if self.state.profiler_view.clear_on_play {
                self.state.profiler_history.clear();
                self.state.profiler_selected_idx = None;
            }
            match self.state.game_play_mode {
                GamePlayFocusMode::PlayFocused => {
                    self.layout.focus_or_open(EditorTab::Game);
                    self.state.active_viewport_kind = ActiveViewportKind::Game;
                    self.state.game_viewport_focused = true;
                    self.state.scene_viewport_focused = false;
                }
                GamePlayFocusMode::PlayMaximized => {
                    let in_secondary = self
                        .layout
                        .find_tab_window(&EditorTab::Game)
                        .flatten()
                        .is_some();
                    self.layout.focus_or_open(EditorTab::Game);
                    if !in_secondary {
                        self.layout.toggle_maximize_tab(EditorTab::Game);
                        self.maximized_for_play = true;
                    }
                    self.state.active_viewport_kind = ActiveViewportKind::Game;
                    self.state.game_viewport_focused = true;
                    self.state.scene_viewport_focused = false;
                }
                GamePlayFocusMode::PlayUnfocused => {}
            }
            if !self.layout.is_tab_visible(&EditorTab::Scene) {
                self.state.scene_viewport_rect = None;
            }
            self.state.hierarchy_dirty = true;
            self.hierarchy_force_immediate = true;
            self.state.last_play_inspector_refresh = now;
        } else if was_playing && !now_playing {
            if self.maximized_for_play {
                self.layout.restore_from_maximize();
                self.maximized_for_play = false;
            }
            self.layout.focus_or_open(EditorTab::Scene);
            self.state.active_viewport_kind = ActiveViewportKind::Scene;
            self.state.scene_viewport_focused = true;
            self.state.game_viewport_focused = false;
            self.state.hierarchy_dirty = true;
            self.hierarchy_force_immediate = true;
            self.state.inspector_dirty = true;
            // Force immediate Scene View sync back to Edit mode.
            self.last_scene_window_mode = ActiveViewportKind::Game;
        }

        // Sync editor camera telemetry, tool, pivot space, pivot mode, and selection from status snapshot.
        self.state.active_tool = EditorTool::from_mcp_str(&snap.editor_tool);
        self.state.pivot_space = PivotSpace::from_mcp_str(&snap.pivot_space);
        if let Some(cam) = snap.editor_camera.as_object() {
            if let Some(pos) = cam.get("position") {
                self.state.scene_cam_pos = parse_vec3(pos, self.state.scene_cam_pos);
            }
            if let Some(euler) = cam.get("eulerAngles") {
                self.state.scene_cam_euler = parse_vec3(euler, self.state.scene_cam_euler);
            }
            if let Some(pivot) = cam.get("pivot") {
                self.state.scene_cam_pivot = parse_vec3(pivot, self.state.scene_cam_pivot);
            }
            if let Some(fov) = cam.get("fov").and_then(|v| v.as_f64()) {
                self.state.scene_fov = fov as f32;
            }
            if let Some(ortho) = cam.get("orthographic").and_then(|v| v.as_bool()) {
                self.state.scene_orthographic = ortho;
            }
            if let Some(is_2d) = cam.get("is2D").and_then(|v| v.as_bool()) {
                self.state.scene_2d_mode = is_2d;
            }
            if let Some(grid) = cam.get("showGrid").and_then(|v| v.as_bool()) {
                self.state.scene_show_grid = grid;
            }
            if let Some(gp) = cam.get("gridPlane").and_then(|v| v.as_i64()) {
                self.state.scene_grid_plane = (gp.clamp(0, 2)) as u8;
            }
            if let Some(go) = cam.get("gridOffset") {
                self.state.scene_grid_offset = parse_vec3(go, self.state.scene_grid_offset);
            }
            if let Some(ms) = cam.get("moveSnap").and_then(|v| v.as_f64()) {
                self.state.scene_snap_step = (ms as f32).clamp(0.05, 64.0);
            }
            if let Some(se) = cam.get("snapEnabled").and_then(|v| v.as_bool()) {
                self.state.scene_snap_enabled = se;
            }
            if let Some(ep) = cam.get("consoleErrorPause").and_then(|v| v.as_bool()) {
                self.state.console_error_pause = ep;
            }
            if let Some(on) = cam.get("showSelectionOutline").and_then(|v| v.as_bool()) {
                self.state.scene_show_selection_outline = on;
            }
            if let Some(on) = cam.get("showSelectionWire").and_then(|v| v.as_bool()) {
                self.state.scene_show_selection_wire = on;
            }
            if let Some(on) = cam.get("showColliders").and_then(|v| v.as_bool()) {
                self.state.scene_show_colliders = on;
            }
            if let Some(on) = cam.get("showMarkers").and_then(|v| v.as_bool()) {
                self.state.scene_show_markers = on;
            }
            if let Some(gizmos) = cam.get("showGizmos").and_then(|v| v.as_bool()) {
                self.state.scene_show_gizmos = gizmos;
            }
            if let Some(on) = cam.get("effectsEnabled").and_then(|v| v.as_bool()) {
                self.state.scene_effects_enabled = on;
            }
            if let Some(on) = cam.get("showSkybox").and_then(|v| v.as_bool()) {
                self.state.scene_effect_skybox = on;
            }
            if let Some(on) = cam.get("showFog").and_then(|v| v.as_bool()) {
                self.state.scene_effect_fog = on;
            }
            if let Some(on) = cam.get("showFlares").and_then(|v| v.as_bool()) {
                self.state.scene_effect_flares = on;
            }
            if let Some(on) = cam.get("showParticles").and_then(|v| v.as_bool()) {
                self.state.scene_effect_particles = on;
            }
            if let Some(on) = cam.get("showAnimatedMaterials").and_then(|v| v.as_bool()) {
                self.state.scene_effect_animated_materials = on;
            }
            if let Some(on) = cam.get("showPostProcessing").and_then(|v| v.as_bool()) {
                self.state.scene_effect_post_processing = on;
            }
            if let Some(on) = cam.get("sceneLighting").and_then(|v| v.as_bool()) {
                self.state.scene_lighting = on;
            }
            if let Some(on) = cam.get("sceneAudio").and_then(|v| v.as_bool()) {
                self.state.scene_audio = on;
            }
            if let Some(sh) = cam.get("shadingMode").and_then(|v| v.as_i64()) {
                self.state.scene_shading = match sh {
                    1 => SceneShadingMode::Wireframe,
                    2 => SceneShadingMode::ShadedWireframe,
                    _ => SceneShadingMode::Shaded,
                };
            }
            if let Some(speed) = cam.get("flySpeed").and_then(|v| v.as_f64()) {
                self.state.scene_fly_speed = speed as f32;
            }
            if let Some(locked) = cam.get("lockToSelected").and_then(|v| v.as_bool()) {
                self.state.scene_lock_to_selected = locked;
            }
            let marquee_active = cam
                .get("marqueeActive")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            self.state.scene_marquee_rect = if marquee_active {
                cam.get("marqueeRect")
                    .and_then(|v| v.as_array())
                    .filter(|arr| arr.len() >= 4)
                    .map(|arr| {
                        [
                            arr[0].as_f64().unwrap_or(0.0) as f32,
                            arr[1].as_f64().unwrap_or(0.0) as f32,
                            arr[2].as_f64().unwrap_or(0.0) as f32,
                            arr[3].as_f64().unwrap_or(0.0) as f32,
                        ]
                    })
            } else {
                None
            };
            if let Some(pm) = cam.get("pivotMode").and_then(|v| v.as_str()) {
                self.state.pivot_mode = PivotMode::from_mcp_str(pm);
            }
        }
        if !selection_sync_pending
            && (snap.selected_ids != self.state.selected_ids
                || snap.active_selection_id != self.state.active_selection_id)
        {
            let prev_active = self.state.active_selection_id.clone();
            self.state.selected_ids = snap.selected_ids.clone();
            self.state.active_selection_id = snap.active_selection_id.clone();
            if let Some(new_active) = self.state.active_selection_id.clone() {
                self.state.selected_asset_path = None;
                if prev_active.as_deref() != Some(new_active.as_str())
                    && self.state.last_clicked_hierarchy_id.as_deref() != Some(new_active.as_str())
                {
                    // Selection changed from Scene View click/pick: auto-expand ancestors & scroll!
                    self.state.reveal_in_hierarchy(&new_active);
                }
            }
            self.state.inspector_dirty = true;
        }
        if snap.prefab_stage_asset_path != self.state.status.prefab_stage_asset_path {
            self.state.hierarchy_dirty = true;
            self.hierarchy_force_immediate = true;
            self.state.inspector_dirty = true;
            if snap.prefab_stage_asset_path.is_some() {
                self.state.selected_asset_path = None;
            }
        }
        self.state.status = snap;

        // 2. Sync Console directly from SharedState (zero JSON, exact monotonic seq checks for
        //    Error Pause, and avoid cloning 2000 entries when the Console tab is hidden).
        let latest_seq = self.bridge.shared().latest_console_seq();
        let prev_seq = self.state.console_last_seq;
        // Refresh console counts when sequence advances, or once pre-frame if non-empty (to
        // observe an external `console_clear` without scanning twice per frame when idle).
        if latest_seq != prev_seq || (scan_idle_console && self.state.console_counts.total > 0) {
            self.state.console_counts = self.bridge.shared().console_counts();
        }
        if latest_seq != prev_seq
            && self.state.console_error_pause
            && self.state.status.is_playing
            && !self.state.status.is_paused
            && matches!(
                self.bridge.shared().matches_console_since(
                    prev_seq,
                    Some(&[
                        unbound_mcp::ConsoleLevel::Error,
                        unbound_mcp::ConsoleLevel::Assert,
                        unbound_mcp::ConsoleLevel::Exception,
                    ]),
                    None,
                    false,
                ),
                Ok(Some(_))
            )
        {
            self.bridge.send_command(
                NativeGuiCommand::PlayPause,
                "Error Pause",
                RefreshFlags::NONE,
            );
        }

        let console_visible = self.layout.is_tab_visible(&EditorTab::Console);
        let cleared =
            self.state.console_counts.total == 0 && !self.state.console_entries.is_empty();
        if cleared {
            self.state.console_last_seq = latest_seq;
            self.state.console_entries.clear();
            self.console_loaded_full = console_visible;
        } else if console_visible && (latest_seq != prev_seq || !self.console_loaded_full) {
            self.state.console_last_seq = latest_seq;
            self.console_loaded_full = true;
            if let Ok(res) = self
                .bridge
                .shared()
                .console_read(None, None, false, 0, 2000)
            {
                self.state.console_entries = res.entries;
            }
        } else if !console_visible && latest_seq != prev_seq {
            self.state.console_last_seq = latest_seq;
            self.console_loaded_full = false;
            // Fetch only the latest single entry for the bottom status bar preview.
            let tail_offset = self.state.console_counts.total.saturating_sub(1);
            if let Ok(res) = self
                .bridge
                .shared()
                .console_read(None, None, false, tail_offset, 1)
            {
                self.state.console_entries = res.entries;
            }
        }

        // 3. Drain completed typed native responses.
        let mut native_responses = std::mem::take(&mut self.native_response_scratch);
        native_responses.clear();
        self.bridge.drain_native_responses(&mut native_responses);
        if !native_responses.is_empty() {
            self.play_ui_cache_dirty = true;
        }
        for resp in native_responses.drain(..) {
            self.apply_native_response(resp);
        }
        self.native_response_scratch = native_responses;

        // 4. Refresh live bottom Status Bar background-task snapshot (zero per-frame allocs).
        self.refresh_status_background_progress();
    }

    fn refresh_status_background_progress(&mut self) {
        use std::fmt::Write as _;
        use unbound_mcp::SessionPhase;
        use unbound_runtime::prewarm::PrewarmPhase;

        let bg = &mut self.state.status_bg_progress;
        bg.active = false;
        bg.determinate = false;
        bg.fraction = 0.0;
        bg.prewarm_active = false;
        bg.prewarm_completed = 0;
        bg.prewarm_total = 0;
        bg.build_active = false;
        bg.phase_busy = self.state.status.phase.is_busy();
        bg.pending_shaders = unbound_app::render::async_shader_config::pending_count() as usize;
        bg.task_label.clear();
        bg.detail_label.clear();

        if let Some(handle) = self.prewarm_modal.handle() {
            let phase = handle.phase();
            if !matches!(
                phase,
                PrewarmPhase::Idle | PrewarmPhase::Done | PrewarmPhase::Cancelled
            ) && !handle.is_paused()
            {
                let completed = handle.completed.load(Ordering::Acquire);
                let total = handle.total.load(Ordering::Acquire);
                if phase == PrewarmPhase::Indexing || (total > 0 && completed < total) {
                    bg.prewarm_active = true;
                    bg.prewarm_completed = completed;
                    bg.prewarm_total = total;
                    bg.active = true;
                    if total > 0 {
                        bg.determinate = true;
                        bg.fraction =
                            ((completed.min(total)) as f32 / (total as f32)).clamp(0.0, 1.0);
                        let _ = write!(
                            &mut bg.task_label,
                            "Importing {}/{}",
                            completed.min(total),
                            total
                        );
                    } else {
                        bg.task_label.push_str(phase.label());
                    }
                    if let Ok(asset) = handle.current_asset.try_lock()
                        && !asset.is_empty()
                    {
                        bg.detail_label.push_str(&asset);
                    }
                }
            }
        }

        if let Some(job) = &self.state.build_job
            && job.result.is_none()
        {
            bg.build_active = true;
            if !bg.active {
                bg.active = true;
                let _ = write!(&mut bg.task_label, "Building {}...", job.platform);
                let _ = write!(
                    &mut bg.detail_label,
                    "Player build ({}) — {:.1}s elapsed",
                    job.platform,
                    job.elapsed.as_secs_f32()
                );
            }
        }

        if bg.phase_busy && !bg.active {
            bg.active = true;
            let text = match self.state.status.phase {
                SessionPhase::Compiling => "Compiling Scripts...",
                SessionPhase::ReloadingDomain => "Reloading Domain...",
                SessionPhase::EnteringPlay => "Entering Play Mode...",
                SessionPhase::ExitingPlay => "Exiting Play Mode...",
                SessionPhase::Starting => "Starting Editor...",
                _ => "Working...",
            };
            bg.task_label.push_str(text);
        }

        if bg.pending_shaders > 0 && !bg.active {
            bg.active = true;
            let _ = write!(&mut bg.task_label, "Shaders ({})", bg.pending_shaders);
            let _ = write!(
                &mut bg.detail_label,
                "Compiling {} async shader variant{}...",
                bg.pending_shaders,
                if bg.pending_shaders == 1 { "" } else { "s" }
            );
        }
    }

    fn dispatch_bridge_requests(&mut self) {
        let now = Instant::now();

        // 4. Trigger dirty refreshes (strictly revision-driven + visibility-gated, routed over
        //    direct binary/native FFI with zero JSON-RPC polling).
        let live_dragging = self.state.active_live_drag.is_some();
        let mut_rev = self.bridge.mutation_revision();
        if mut_rev != self.state.last_seen_mutation_rev {
            self.state.last_seen_mutation_rev = mut_rev;
            self.state.hierarchy_dirty = true;
            self.hierarchy_force_immediate = true;
            if !live_dragging {
                self.state.inspector_dirty = true;
            }
            if self.layout.is_tab_visible(&EditorTab::Navigation) {
                self.bridge.request_native(NativeGuiRequest::NavMeshState);
            }
            if self.layout.is_tab_visible(&EditorTab::Lighting) {
                self.bridge.request_native(NativeGuiRequest::LightingState);
            }
            if self.layout.is_tab_visible(&EditorTab::LightExplorer) {
                self.bridge
                    .request_native(NativeGuiRequest::LightExplorerState);
            }
            if self.layout.is_tab_visible(&EditorTab::OcclusionCulling) {
                self.bridge.request_native(NativeGuiRequest::OcclusionState);
            }
        }
        let insp_rev = self.bridge.inspector_revision();
        if insp_rev != self.state.last_seen_inspector_rev {
            self.state.last_seen_inspector_rev = insp_rev;
            if !live_dragging {
                self.state.inspector_dirty = true;
            }
        }
        if self.was_viewport_dragging && !self.state.viewport_pointer_dragging {
            // Refresh Inspector transform immediately after a Scene View 3D gizmo drag release.
            self.state.inspector_dirty = true;
        }
        self.was_viewport_dragging = self.state.viewport_pointer_dragging;
        let asset_rev = self.bridge.asset_revision();
        if asset_rev != self.state.last_seen_asset_rev {
            self.state.last_seen_asset_rev = asset_rev;
            self.state.assets_dirty = true;
            if self
                .state
                .settings_page
                .as_ref()
                .is_some_and(|p| p.key == "scriptOrder")
            {
                self.state.settings_page = None;
            }
        }
        let hier_rev = self.bridge.hierarchy_revision();
        if hier_rev != self.state.last_seen_hierarchy_rev {
            self.state.last_seen_hierarchy_rev = hier_rev;
            self.hierarchy_play_deferred = true;
            if !self.state.status.is_playing {
                self.state.hierarchy_dirty = true;
            }
        }

        // Hierarchy refresh: zero unconditional Play Mode timer; strictly revision-driven,
        // visibility-gated, in-flight guarded, and adaptively budgeted in Play Mode.
        let hier_visible = self.layout.is_tab_visible(&EditorTab::Hierarchy);
        let inspector_visible = self.layout.is_tab_visible(&EditorTab::Inspector);
        let needs_initial_hierarchy = self.state.scenes.is_empty();
        if self.state.hierarchy_dirty {
            self.hierarchy_force_immediate = true;
        }
        if !self.hierarchy_in_flight {
            let should_fetch_hierarchy =
                if self.state.status.is_playing && !self.state.status.is_paused {
                    if !hier_visible && !needs_initial_hierarchy {
                        false
                    } else if self.hierarchy_force_immediate {
                        true
                    } else if self.hierarchy_play_deferred {
                        self.last_hierarchy_completed.elapsed()
                            >= play_hierarchy_cooldown(self.last_hierarchy_duration)
                    } else {
                        false
                    }
                } else {
                    (self.state.hierarchy_dirty
                        || self.hierarchy_play_deferred
                        || needs_initial_hierarchy)
                        && (hier_visible || inspector_visible || needs_initial_hierarchy)
                };
            if should_fetch_hierarchy {
                self.state.hierarchy_dirty = false;
                self.hierarchy_play_deferred = false;
                self.hierarchy_force_immediate = false;
                self.hierarchy_in_flight = true;
                self.state.last_play_refresh = now;
                self.bridge.request_native(NativeGuiRequest::Hierarchy);
            }
        }

        if self.state.assets_dirty && !self.assets_in_flight {
            self.state.assets_dirty = false;
            self.assets_in_flight = true;
            self.bridge
                .request_native(NativeGuiRequest::AssetList { limit: 5000 });
        }

        self.refresh_changed_editors();
        if self.state.settings_dirty {
            self.state.settings_dirty = false;
            self.state.settings_page = None;
            self.bridge.request_native(NativeGuiRequest::TagsLayers);
            self.bridge.request_native(NativeGuiRequest::RenderSettings);
            self.bridge
                .request_native(NativeGuiRequest::PhysicsSettings);
            self.bridge.request_native(NativeGuiRequest::BuildSettings);
            self.bridge
                .request_native(NativeGuiRequest::QualitySettings);
            self.bridge.request_native(NativeGuiRequest::PlayerSettings);
            self.bridge.request_native(NativeGuiRequest::PackagesList);
        }

        if self.state.dynamic_menus_dirty {
            self.state.dynamic_menus_dirty = false;
            self.bridge.request_native(NativeGuiRequest::MenuList {
                include_disabled: true,
            });
        }

        // In Play Mode, refresh only the single currently selected GameObject in the Inspector
        // at a sensible throttled cadence when the Inspector panel is visible (never cascading
        // full-scene hierarchy dumps).
        if self.state.status.is_playing
            && !self.state.status.is_paused
            && inspector_visible
            && !live_dragging
            && !self.inspector_in_flight
            && self.state.effective_inspected_go_id().is_some()
            && self.state.last_play_inspector_refresh.elapsed() >= Duration::from_millis(250)
        {
            self.state.last_play_inspector_refresh = now;
            self.state.inspector_dirty = true;
        }

        if (!self.state.inspected_custom_gui.is_empty()
            || self.state.inspected_asset_custom_gui.is_some())
            && inspector_visible
            && self.state.inspector_body_width >= 120.0
            && (self.state.inspector_body_width - self.state.last_inspector_custom_gui_width).abs()
                >= 2.0
        {
            self.request_custom_inspector_gui_refresh(false);
        }

        // Tick active UI Toolkit custom inspectors (for scheduled PeriodicRun / conditional
        // visibility / validation updaters) at a light cadence ONLY while visible and idle,
        // without triggering a full component/asset/preview refresh.
        let has_uitk_inspector = self.state.inspected_custom_gui.values().any(|s| {
            s.has_custom_editor
                && s.commands
                    .first()
                    .is_some_and(|c| c.id == "__uitk_inspector__")
        }) || self.state.inspected_asset_custom_gui.as_ref().is_some_and(
            |(_, s)| {
                s.has_custom_editor
                    && s.commands
                        .first()
                        .is_some_and(|c| c.id == "__uitk_inspector__")
            },
        );
        if has_uitk_inspector
            && inspector_visible
            && !live_dragging
            && !self.inspector_in_flight
            && !self.ctx.egui_wants_keyboard_input()
            && self.state.last_uitk_inspector_poll.elapsed() >= Duration::from_millis(150)
        {
            self.state.last_uitk_inspector_poll = now;
            self.request_custom_inspector_gui_refresh(true);
        }

        if self.state.inspector_dirty && inspector_visible && !self.inspector_in_flight {
            self.state.inspector_dirty = false;
            self.request_inspector_refresh();
        }

        // Poll custom EditorWindows over direct binary FFI ONLY when at least one custom
        // EditorWindow is open (zero FFI calls when none exist).
        if (self.bridge.has_custom_windows() || !self.state.custom_windows.is_empty())
            && !self.custom_windows_in_flight
            && self.state.last_custom_window_poll.elapsed() >= Duration::from_millis(250)
        {
            self.state.last_custom_window_poll = now;
            self.custom_windows_in_flight = true;
            self.bridge
                .request_native(NativeGuiRequest::CustomWindowsList);
        }

        // Poll runtime stats over fixed-struct binary FFI at 4 Hz ONLY when a consuming panel
        // is actually visible and active (in main OR any popped-out secondary OS window).
        let profiler_visible = self.layout.is_tab_visible(&EditorTab::Profiler);
        let frame_debugger_visible = self.layout.is_tab_visible(&EditorTab::FrameDebugger);
        let audio_mixer_visible = self.layout.is_tab_visible(&EditorTab::AudioMixer);
        let physics_debugger_visible = self.layout.is_tab_visible(&EditorTab::PhysicsDebugger);
        let animation_visible = self.layout.is_tab_visible(&EditorTab::Animation);

        let want_profiler_detailed =
            profiler_visible && self.state.profiler_recording && self.state.profiler_deep_profile;
        if want_profiler_detailed != self.last_profiler_detailed_synced {
            self.last_profiler_detailed_synced = want_profiler_detailed;
            self.bridge.send_command(
                NativeGuiCommand::EditorCameraSet {
                    patch: Box::new(EditorCameraPatch {
                        profiler_detailed_timing: Some(want_profiler_detailed),
                        ..Default::default()
                    }),
                },
                "Sync Profiler Timing",
                RefreshFlags::NONE,
            );
        }

        // Frame Debugger zero-overhead gate: enable native renderer capture ONLY while visible & enabled.
        let fd_active = frame_debugger_visible && self.state.frame_debugger_enabled;
        unbound_runtime::frame_debugger::set_enabled(fd_active);
        if fd_active {
            unbound_runtime::frame_debugger::set_target_mode(self.state.frame_debugger_target_mode);
            unbound_runtime::frame_debugger::set_step_limit(self.state.frame_debugger_step_limit);
            let prefer_scene = match self.state.frame_debugger_target_mode {
                1 => Some(true),
                2 => Some(false),
                _ => None,
            };
            if let Some(snap) = unbound_runtime::frame_debugger::latest_snapshot(prefer_scene) {
                if self.state.frame_debugger_step_limit > snap.total_draws && snap.total_draws > 0 {
                    self.state.frame_debugger_step_limit = snap.total_draws;
                    unbound_runtime::frame_debugger::set_step_limit(snap.total_draws);
                }
                self.state.frame_debugger_snapshot = Some(snap);
            }
        } else {
            unbound_runtime::frame_debugger::set_step_limit(0);
        }

        // Audio Mixer zero-overhead gate: enable native VU peak metering & poll at 10 Hz only while visible.
        unbound_runtime::state::set_audio_meter_enabled(audio_mixer_visible);
        if audio_mixer_visible
            && !self.audio_mixer_in_flight
            && self.last_audio_mixer_poll.elapsed() >= Duration::from_millis(100)
        {
            self.last_audio_mixer_poll = now;
            self.audio_mixer_in_flight = true;
            self.bridge
                .request_native(NativeGuiRequest::AudioMixerState);
        }

        // Physics Debugger zero-overhead gate: poll 3D/2D live stats at 4 Hz only while visible.
        if physics_debugger_visible
            && !self.physics_debug_in_flight
            && self.last_physics_debug_poll.elapsed() >= Duration::from_millis(250)
        {
            self.last_physics_debug_poll = now;
            self.physics_debug_in_flight = true;
            self.bridge
                .request_native(NativeGuiRequest::PhysicsDebugStats);
        }

        // Cleanly exit live Animation pose preview if the Animation tab closes or Play Mode starts.
        if (!animation_visible || self.state.status.is_playing)
            && self.state.animation_preview_active
        {
            self.state.animation_preview_active = false;
            self.state.animation_playing = false;
            self.bridge.send_command(
                NativeGuiCommand::AnimationPreviewSample {
                    go_id: String::new(),
                    clip_path: String::new(),
                    time: 0.0,
                    active: false,
                },
                "Stop Animation Preview",
                RefreshFlags::NONE,
            );
        }

        let want_runtime_stats = (self.state.profiler_recording && profiler_visible)
            || (self.state.game_show_stats && self.layout.is_tab_visible(&EditorTab::Game))
            || fd_active;
        if want_runtime_stats
            && !self.runtime_stats_in_flight
            && self.last_runtime_stats_poll.elapsed() >= Duration::from_millis(250)
        {
            self.last_runtime_stats_poll = now;
            self.runtime_stats_in_flight = true;
            self.bridge.request_native(NativeGuiRequest::RuntimeStats);
        }

        // Sync native overlay shortcut ownership once on startup, plus Scene/Game dual-viewport
        // flags and pixel dimensions whenever dock visibility or panel sizes change.
        let scene_tab_visible = self.layout.is_tab_visible(&EditorTab::Scene);
        let game_tab_visible = self.layout.is_tab_visible(&EditorTab::Game);
        let both_visible = !self.state.status.is_playing && scene_tab_visible && game_tab_visible;
        let want_scene_in_play = self.state.status.is_playing && scene_tab_visible;
        let viewport_mode_changed = !self.state.status.is_playing
            && self.state.active_viewport_kind != self.last_scene_window_mode;
        let ctx_ppp = self.ctx.pixels_per_point();
        let ppp = if ctx_ppp.is_finite() && ctx_ppp > 0.0 {
            ctx_ppp
        } else {
            1.0
        };
        let game_vp_px = self
            .state
            .game_viewport_rect
            .map(|r| self.game_viewport_size_px(r, ppp))
            .unwrap_or((0, 0));
        let scene_vp_px = self
            .state
            .scene_viewport_rect
            .map(|r| compute_viewport_routing_rect(r, ppp).1)
            .unwrap_or((0, 0));
        let viewport_size_changed = game_vp_px != self.last_synced_game_viewport_size
            || scene_vp_px != self.last_synced_scene_viewport_size;
        if !self.native_shortcuts_synced
            || both_visible != self.last_render_both_viewports
            || want_scene_in_play != self.last_render_scene_in_play
            || viewport_mode_changed
            || viewport_size_changed
        {
            self.native_shortcuts_synced = true;
            self.last_render_both_viewports = both_visible;
            self.last_render_scene_in_play = want_scene_in_play;
            self.last_scene_window_mode = self.state.active_viewport_kind;
            self.last_synced_game_viewport_size = game_vp_px;
            self.last_synced_scene_viewport_size = scene_vp_px;
            let mode = match self.state.active_viewport_kind {
                ActiveViewportKind::Scene => 0u8,
                ActiveViewportKind::Game => 1u8,
            };
            self.bridge.send_command(
                NativeGuiCommand::EditorCameraSet {
                    patch: Box::new(EditorCameraPatch {
                        native_overlay_owns_shortcuts: Some(true),
                        viewport_mode: Some(mode),
                        render_both_viewports: Some(both_visible),
                        render_scene_in_play_mode: Some(want_scene_in_play),
                        game_viewport_width: Some(game_vp_px.0 as i32),
                        game_viewport_height: Some(game_vp_px.1 as i32),
                        scene_viewport_width: Some(scene_vp_px.0 as i32),
                        scene_viewport_height: Some(scene_vp_px.1 as i32),
                        ..Default::default()
                    }),
                },
                "Sync Viewport",
                RefreshFlags::NONE,
            );
        }

        // Pump on-demand GPU Asset Preview & live Audio Preview playhead only while the
        // previewed asset is still the active selection in an open Inspector.
        let preview_active = self.layout.is_tab_visible(&EditorTab::Inspector)
            && self.state.asset_preview.expanded
            && !self.state.asset_preview.asset_path.is_empty()
            && self.state.selected_asset_path.as_deref()
                == Some(self.state.asset_preview.asset_path.as_str());
        if preview_active {
            if self.state.asset_preview.dirty {
                self.state.asset_preview.dirty = false;
                let pv = &self.state.asset_preview;
                let (w, h) = pv.last_requested_size;
                self.bridge
                    .request_native(NativeGuiRequest::AssetPreviewUpdate {
                        path: pv.asset_path.clone(),
                        width: w.clamp(128, 768),
                        height: h.clamp(128, 768),
                        yaw: pv.orbit_yaw,
                        pitch: pv.orbit_pitch,
                        zoom: pv.zoom,
                        primitive_shape: pv.primitive_shape,
                        light_enabled: pv.light_enabled,
                        wireframe: pv.wireframe,
                    });
            }
            if self.state.asset_preview.audio_playback.is_playing
                && Instant::now().duration_since(self.state.asset_preview.last_audio_poll)
                    >= Duration::from_millis(50)
            {
                self.state.asset_preview.last_audio_poll = Instant::now();
                self.bridge
                    .request_native(NativeGuiRequest::AudioPreviewPlayStop {
                        action: 0,
                        path: None,
                        looping: self.state.asset_preview.audio_playback.looping,
                    });
            }
        } else if self.state.asset_preview.audio_playback.is_playing {
            self.state.asset_preview.audio_playback.is_playing = false;
            self.state.asset_preview.audio_playback.is_paused = false;
            self.bridge
                .request_native(NativeGuiRequest::AudioPreviewPlayStop {
                    action: 2,
                    path: None,
                    looping: false,
                });
        }

        // Budgeted Project Browser GPU thumbnail requests (at most per_frame_budget/frame,
        // only while the Project tab is visible so idle/hidden tabs do zero work).
        if self.layout.is_tab_visible(&EditorTab::Project) {
            let thumb_size = self.state.project_thumbnails.thumbnail_size();
            for req in self.state.project_thumbnails.take_requests() {
                self.bridge
                    .request_native(NativeGuiRequest::AssetThumbnailRender {
                        path: req.path,
                        sub_asset_id: req.sub_asset_id,
                        size: thumb_size,
                        epoch: req.epoch,
                    });
            }
        }
    }

    fn refresh_changed_editors(&mut self) {
        let (settings, animator) = self.bridge.take_editor_changes();
        self.state.settings_dirty |= settings;
        let path = &self.state.animator_controller_path;
        if animator && !path.is_empty() && !self.state.animator_controller_raw.is_null() {
            self.bridge
                .request_native(NativeGuiRequest::AnimatorControllerInspect { path: path.clone() });
        }
    }

    fn request_custom_inspector_gui_refresh(&mut self, only_uitk: bool) {
        let view_width = self.state.inspector_body_width.max(120.0);
        self.state.last_inspector_custom_gui_width = view_width;
        if self.state.inspector_debug_mode {
            return;
        }

        let inspected_ids = self.state.effective_inspected_go_ids();
        if let Some(go_id) = inspected_ids.first().cloned() {
            let nodes: Vec<_> = inspected_ids
                .iter()
                .filter_map(|id| self.state.find_gameobject(id).cloned())
                .collect();
            if !nodes.is_empty() {
                let shared_comps =
                    crate::panels::inspector::collect_shared_component_groups(&nodes);
                for group in shared_comps {
                    let comp = group.primary;
                    let Some(stream) = self.state.inspected_custom_gui.get(&comp.id) else {
                        continue;
                    };
                    if !stream.has_custom_editor {
                        continue;
                    }
                    if only_uitk
                        && !stream
                            .commands
                            .first()
                            .is_some_and(|c| c.id == "__uitk_inspector__")
                    {
                        continue;
                    }
                    let mut comp_inst_ids = Vec::with_capacity(group.comp_ids.len());
                    for cid in &group.comp_ids {
                        if let Some(iid) = parse_instance_id_from_handle(cid) {
                            comp_inst_ids.push(iid);
                        }
                    }
                    if let Some(&first_cid) = comp_inst_ids.first() {
                        self.bridge
                            .request_native(NativeGuiRequest::InspectorCustomGui {
                                go_id: go_id.clone(),
                                comp_id: comp.id.clone(),
                                instance_id: first_cid,
                                extra_instance_ids: comp_inst_ids[1..].to_vec(),
                                view_width,
                            });
                    }
                }
            }
        } else if let Some((path, stream)) = self.state.inspected_asset_custom_gui.as_ref()
            && stream.has_custom_editor
            && (!only_uitk
                || stream
                    .commands
                    .first()
                    .is_some_and(|c| c.id == "__uitk_inspector__"))
            && let Some(inst_id) = self
                .state
                .inspected_importer_draft
                .as_ref()
                .map(|d| d.main_asset_instance_id)
                .filter(|&id| id != 0)
        {
            self.bridge
                .request_native(NativeGuiRequest::AssetCustomGui {
                    path: path.clone(),
                    instance_id: inst_id,
                    view_width,
                });
        }
    }

    fn request_inspector_refresh(&mut self) {
        let inspected_ids = self.state.effective_inspected_go_ids();
        if let Some(go_id) = inspected_ids.first().cloned() {
            let mut go_inst_ids = Vec::with_capacity(inspected_ids.len());
            for id in &inspected_ids {
                if let Some(iid) = parse_instance_id_from_handle(id) {
                    go_inst_ids.push(iid);
                }
            }
            if let Some(&first_iid) = go_inst_ids.first() {
                self.inspector_in_flight = true;
                self.bridge
                    .request_native(NativeGuiRequest::InspectorTransform {
                        go_id: go_id.clone(),
                        instance_id: first_iid,
                        extra_instance_ids: go_inst_ids[1..].to_vec(),
                    });
            }

            let nodes: Vec<_> = inspected_ids
                .iter()
                .filter_map(|id| self.state.find_gameobject(id).cloned())
                .collect();
            let debug_mode = self.state.inspector_debug_mode;

            // Exit Edit Collider mode if the edited collider is no longer on any selected GO.
            if let Some(edit_cid) = self.state.editing_collider_comp_id.clone() {
                let still_selected = nodes
                    .iter()
                    .any(|n| n.components.iter().any(|c| c.id == edit_cid));
                if !still_selected {
                    self.state.editing_collider_comp_id = None;
                    self.bridge.send_command(
                        NativeGuiCommand::ColliderEditSet { comp_id: None },
                        "Exit Edit Collider",
                        RefreshFlags::NONE,
                    );
                }
            }

            if let Some(primary) = nodes.first() {
                if nodes.len() == 1 && primary.is_prefab_instance && !self.state.status.is_playing {
                    self.bridge
                        .request_native(NativeGuiRequest::PrefabOverrides {
                            go_id: go_id.clone(),
                        });
                } else {
                    self.state.inspected_prefab_overrides = None;
                }

                // Match shared components across all selected GameObjects (by type & occurrence).
                let shared_comps =
                    crate::panels::inspector::collect_shared_component_groups(&nodes);
                for group in shared_comps {
                    let comp = group.primary;
                    if comp.short_name == "Transform" && !debug_mode {
                        continue;
                    }
                    let mut comp_inst_ids = Vec::with_capacity(group.comp_ids.len());
                    for cid in &group.comp_ids {
                        if let Some(iid) = parse_instance_id_from_handle(cid) {
                            comp_inst_ids.push(iid);
                        }
                    }
                    if let Some(&first_cid) = comp_inst_ids.first() {
                        self.bridge
                            .request_native(NativeGuiRequest::InspectorProps {
                                go_id: go_id.clone(),
                                comp_id: comp.id.clone(),
                                instance_id: first_cid,
                                extra_instance_ids: comp_inst_ids[1..].to_vec(),
                                debug_mode,
                            });
                        if !debug_mode {
                            let view_width = self.state.inspector_body_width.max(120.0);
                            self.state.last_inspector_custom_gui_width = view_width;
                            self.bridge
                                .request_native(NativeGuiRequest::InspectorCustomGui {
                                    go_id: go_id.clone(),
                                    comp_id: comp.id.clone(),
                                    instance_id: first_cid,
                                    extra_instance_ids: comp_inst_ids[1..].to_vec(),
                                    view_width,
                                });
                        } else {
                            self.state.inspected_custom_gui.remove(&comp.id);
                        }
                    }
                }
            }
            for mat_path in &self.state.inspector_expanded_materials {
                self.bridge
                    .request_native(NativeGuiRequest::MaterialProperties {
                        path: mat_path.clone(),
                    });
            }
        } else if let Some(asset_path) = self.state.selected_asset_path.clone() {
            let switched = self.state.inspected_asset_path.as_deref() != Some(asset_path.as_str());
            if switched {
                if self.state.asset_preview.audio_playback.is_playing {
                    self.state.asset_preview.audio_playback.is_playing = false;
                    self.state.asset_preview.audio_playback.is_paused = false;
                    self.bridge
                        .request_native(NativeGuiRequest::AudioPreviewPlayStop {
                            action: 2,
                            path: None,
                            looping: false,
                        });
                }
                self.state.inspected_asset_path = Some(asset_path.clone());
                self.state.inspected_asset_info = None;
                self.state.inspected_asset_props.clear();
                self.state.inspected_importer_clean = None;
                self.state.inspected_importer_draft = None;
                self.state.inspected_importer_error = None;
                self.state.inspected_asset_custom_gui = None;
                self.state.inspected_material_use_shader_gui = false;
                self.state.shader_picker_open = false;
                self.state.asset_preview.select_asset(&asset_path);
            } else {
                self.state.asset_preview.dirty = true;
            }
            self.bridge.request_native(NativeGuiRequest::AssetInfo {
                path: asset_path.clone(),
            });
            if !crate::panels::asset_inspectors::is_importer_dirty(&self.state, &asset_path) {
                self.bridge.request_native(NativeGuiRequest::ImporterGet {
                    path: asset_path.clone(),
                });
            }
            self.bridge
                .request_native(NativeGuiRequest::AssetProperties {
                    path: asset_path.clone(),
                });
            let lower = asset_path.to_ascii_lowercase();
            if lower.ends_with(".mat") && self.state.shader_catalog.is_empty() {
                self.bridge.request_native(NativeGuiRequest::ShaderListGet);
            }
            if lower.ends_with(".wav")
                || lower.ends_with(".ogg")
                || lower.ends_with(".mp3")
                || lower.ends_with(".aif")
                || lower.ends_with(".aiff")
                || lower.ends_with(".flac")
            {
                self.bridge
                    .request_native(NativeGuiRequest::AudioPreviewWaveform {
                        path: asset_path,
                        bins: 256,
                    });
            }
        }
    }

    fn apply_native_response(&mut self, resp: NativeGuiResponse) {
        match resp {
            NativeGuiResponse::Hierarchy { scenes, elapsed } => {
                self.hierarchy_in_flight = false;
                self.last_hierarchy_completed = Instant::now();
                self.last_hierarchy_duration = elapsed;
                let was_empty = self.state.scenes.is_empty();
                self.state.search_cache = None;
                if let Some(first_scene) = scenes.first() {
                    self.state.hierarchy_stage_isolated = first_scene.is_stage_isolated;
                    self.state.hierarchy_visibility_enabled = first_scene.visibility_enabled;
                    self.state.hierarchy_picking_enabled = first_scene.picking_enabled;
                }
                self.state.scenes = scenes;
                self.state.hierarchy_cache_version =
                    self.state.hierarchy_cache_version.wrapping_add(1);
                if was_empty {
                    if let Some(selected) = self.state.active_selection_id.clone() {
                        self.state.reveal_in_hierarchy(&selected);
                    }
                    if self.state.active_selection_id.is_none()
                        && self.state.selected_asset_path.is_none()
                        && let Some(first) = self.state.scenes.first().and_then(|s| s.roots.first())
                    {
                        self.state.active_selection_id = Some(first.id.clone());
                        self.state.selected_ids = vec![first.id.clone()];
                        self.bridge.send_command(
                            NativeGuiCommand::EditorSelectionSet {
                                clear: false,
                                ids: vec![first.id.clone()],
                                active_id: None,
                            },
                            "Select Initial Object",
                            RefreshFlags::new(false, true, false),
                        );
                    }
                }
                if self.state.active_live_drag.is_none()
                    && self.layout.is_tab_visible(&EditorTab::Inspector)
                    && (!self.state.status.is_playing || was_empty)
                {
                    self.state.inspector_dirty = true;
                }
            }
            NativeGuiResponse::AssetList { assets } => {
                self.assets_in_flight = false;
                self.state.search_cache = None;
                self.state.assets = assets;
                self.state.rebuild_asset_index();
                self.state.project_folder_children =
                    build_project_folder_children(&self.state.assets);
                self.state.assets_cache_version = self.state.assets_cache_version.wrapping_add(1);
                if self.state.animation_clip_path.is_empty()
                    && let Some(clip) = self.state.assets.iter().find(|a| a.path.ends_with(".anim"))
                {
                    self.state.animation_clip_path = clip.path.clone();
                }
                if self.state.animator_controller_path.is_empty()
                    && let Some(ctrl) = self
                        .state
                        .assets
                        .iter()
                        .find(|a| a.path.ends_with(".controller"))
                {
                    self.state.animator_controller_path = ctrl.path.clone();
                }
            }
            NativeGuiResponse::InspectorTransform { transform, .. } => {
                self.inspector_in_flight = false;
                if let Some(tf) = transform {
                    self.state.inspected_transform = Some(tf);
                }
            }
            NativeGuiResponse::InspectorProps {
                comp_id,
                props,
                meta,
                ..
            } => {
                self.state
                    .inspected_component_props
                    .insert(comp_id.clone(), props);
                self.state.inspected_component_meta.insert(comp_id, meta);
            }
            NativeGuiResponse::ComponentCatalog { generation, items } => {
                self.state.component_catalog = items;
                self.state.component_catalog_generation = generation;
            }
            NativeGuiResponse::FindReferencesInScene { label, matches } => {
                let count = matches.len();
                if count == 0 {
                    self.state
                        .toast(format!("No references to {label} found in scene"));
                    self.state.inspector_find_refs_results = None;
                } else {
                    self.state.toast(format!(
                        "Found {count} reference{} to {label} in scene",
                        if count == 1 { "" } else { "s" }
                    ));
                    if let Some(first) = matches.first() {
                        self.state.reveal_in_hierarchy(&first.id);
                    }
                    self.state.inspector_find_refs_results = Some((label, matches));
                }
            }
            NativeGuiResponse::MaterialProperties { path, props } => {
                self.state.inspector_material_props.insert(path, props);
            }
            NativeGuiResponse::InspectorCustomGui {
                comp_id, stream, ..
            } => {
                if stream.has_custom_editor {
                    self.state.inspected_custom_gui.insert(comp_id, stream);
                } else {
                    self.state.inspected_custom_gui.remove(&comp_id);
                }
            }
            NativeGuiResponse::CustomWindowsList { windows } => {
                self.custom_windows_in_flight = false;
                let mut live_ids = HashSet::with_capacity(windows.len());
                for item in windows {
                    live_ids.insert(item.window_id.clone());
                    let is_new = !self
                        .state
                        .custom_windows
                        .iter()
                        .any(|w| w.window_id == item.window_id);
                    if is_new {
                        self.state.custom_windows.push(CustomWindowEntry {
                            window_id: item.window_id.clone(),
                            type_name: item.type_name,
                            title: item.title.clone(),
                            stream: GuiStreamSnapshot::default(),
                            last_size: (0.0, 0.0),
                        });
                        self.layout.focus_or_open(EditorTab::CustomWindow {
                            window_id: item.window_id.clone(),
                            title: item.title,
                        });
                    }
                    if is_new || self.layout.is_custom_window_visible(&item.window_id) {
                        let (w, h) = self
                            .state
                            .custom_windows
                            .iter()
                            .find(|w| w.window_id == item.window_id)
                            .map(|w| w.last_size)
                            .filter(|(w, h)| *w >= 64.0 && *h >= 64.0)
                            .unwrap_or((840.0, 560.0));
                        self.bridge
                            .request_native(NativeGuiRequest::CustomWindowRender {
                                window_id: item.window_id,
                                instance_id: item.instance_id,
                                width: w,
                                height: h,
                            });
                    }
                }
                self.layout.prune_custom_windows(&live_ids);
                self.state
                    .custom_windows
                    .retain(|w| live_ids.contains(&w.window_id));
            }
            NativeGuiResponse::CustomWindowRender { window_id, stream } => {
                if let Some(entry) = self
                    .state
                    .custom_windows
                    .iter_mut()
                    .find(|w| w.window_id == window_id)
                {
                    if !stream.title.is_empty() {
                        entry.title = stream.title.clone();
                    }
                    entry.stream = stream;
                }
            }
            NativeGuiResponse::RuntimeStats { stats } => {
                self.runtime_stats_in_flight = false;
                let native = if self.state.native_game_stats.draw_calls > 0
                    || self.state.native_game_stats.render_passes > 0
                {
                    self.state.native_game_stats
                } else {
                    self.state.native_render_stats
                };
                let draw_calls = if native.draw_calls > 0 {
                    native.draw_calls
                } else {
                    stats.draw_calls
                };
                let set_pass_calls = if native.set_pass_calls > 0 {
                    native.set_pass_calls
                } else {
                    stats.set_pass_calls
                };
                let triangles = if native.triangles > 0 {
                    native.triangles
                } else {
                    stats.triangles
                };
                let batches = if native.batches > 0 {
                    native.batches
                } else if stats.batches > 0 {
                    stats.batches
                } else {
                    draw_calls
                };
                let vertices = if native.vertices > 0 {
                    native.vertices
                } else {
                    stats.vertices
                };
                if self.state.profiler_recording {
                    if self.state.profiler_history.len() >= panels::profiler::CAPACITY {
                        self.state.profiler_selected_idx = self
                            .state
                            .profiler_selected_idx
                            .map(|i| i.saturating_sub(1));
                        self.state.profiler_history.pop_front();
                    }
                    self.state.profiler_view.revision =
                        self.state.profiler_view.revision.wrapping_add(1);
                    self.state.profiler_history.push_back(ProfilerSample {
                        detailed: self.last_profiler_detailed_synced,
                        render_passes: native.render_passes,
                        shadow_passes: native.shadow_passes,
                        bodies: stats.rigidbody_count,
                        bodies_2d: stats.rigidbody2d_count,
                        active_sources: stats.active_audio_source_count,
                        playing_sources: stats.playing_audio_source_count,
                        collections: [stats.gc_gen0, stats.gc_gen1, stats.gc_gen2],
                        objects: stats.game_object_count,
                        cameras: stats.active_camera_count,
                        frame_count: stats.frame_count,
                        fps: self.state.fps_smoothed,
                        frame_ms: self.state.frame_ms_smoothed,
                        ui_ms: self.state.ui_ms_smoothed,
                        scripts_ms: stats.cpu_scripts_ms,
                        physics_ms: stats.cpu_physics_ms,
                        rendering_ms: stats.cpu_rendering_ms,
                        animation_ms: stats.cpu_animation_ms,
                        audio_ms: stats.cpu_audio_ms,
                        canvas_ui_ms: stats.cpu_ui_ms,
                        wait_ms: stats.cpu_wait_ms,
                        render_thread_ms: native.render_thread_ms,
                        draw_calls,
                        batches,
                        set_pass_calls,
                        triangles,
                        vertices,
                        memory_mb: stats.managed_heap_mb as f32,
                        native_memory_mb: stats.native_memory_mb as f32,
                        gc_reserved_mb: stats.gc_reserved_mb as f32,
                        gc_alloc_bytes: stats.gc_alloc_bytes_frame,
                    });
                }
                self.state.runtime_stats = stats;
            }
            NativeGuiResponse::TagsLayers { data } => self.state.tags_layers_raw = data,
            NativeGuiResponse::RenderSettings { data } => self.state.render_settings_raw = data,
            NativeGuiResponse::PhysicsSettings { data } => self.state.physics_settings_raw = data,
            NativeGuiResponse::BuildSettings { data } => self.state.build_settings_raw = data,
            NativeGuiResponse::QualitySettings { data } => self.state.quality_settings_raw = data,
            NativeGuiResponse::PlayerSettings { data } => self.state.player_settings_raw = data,
            NativeGuiResponse::ProjectSettingsPage { key, result } => {
                if let Some(page) = self.state.settings_page.as_mut()
                    && page.key == key
                {
                    page.data = Some(match result {
                        Err(e) => Err(e),
                        Ok(val) => {
                            if key == "editor" {
                                val.get("editor")
                                    .cloned()
                                    .ok_or_else(|| "Editor settings unavailable".to_string())
                            } else if key == "scriptOrder" {
                                let mut data = val;
                                if let Some(rows) = data.get_mut(key).and_then(Value::as_array_mut)
                                {
                                    rows.sort_by_key(|row| row["order"].as_i64());
                                    self.state.script_search.matches = None;
                                    Ok(data[key].take())
                                } else {
                                    Err("Script order unavailable".into())
                                }
                            } else if let Some(props) =
                                val.get("properties").and_then(Value::as_array)
                            {
                                let mut map = serde_json::Map::new();
                                for p in props {
                                    if let Some(path) = p["propertyPath"].as_str() {
                                        let value = if p["propertyType"] == "Float"
                                            && let Some(v) = p["value"].as_f64()
                                        {
                                            serde_json::Number::from_f64(v)
                                                .map(Value::Number)
                                                .unwrap_or(Value::Null)
                                        } else {
                                            p["value"].clone()
                                        };
                                        map.insert(path.to_string(), value);
                                    }
                                }
                                Ok(Value::Object(map))
                            } else {
                                Err(format!("No settings found for {key}"))
                            }
                        }
                    });
                }
            }
            NativeGuiResponse::ProjectSettingsWritten { key, data } => {
                if let Some(page) = self.state.settings_page.as_mut()
                    && page.key == key
                {
                    if key == "editor"
                        && let Some(editor) = data.get("editor").filter(|v| v.is_object())
                    {
                        page.data = Some(Ok(editor.clone()));
                    } else {
                        self.state.settings_page = None;
                    }
                }
            }
            NativeGuiResponse::PackagesList { data } => self.state.package_browser.update(&data),
            NativeGuiResponse::DynamicMenus { items } => {
                self.state.search_cache = None;
                self.state.dynamic_menus = items;
                self.state.dynamic_menus_by_root =
                    Arc::new(group_dynamic_menus_by_root(&self.state.dynamic_menus));
                self.state.recompile_shortcuts();
            }
            NativeGuiResponse::PrefabOverrides { overrides, .. } => {
                self.state.inspected_prefab_overrides = Some(overrides);
            }
            NativeGuiResponse::AssetInfo { path, info } => {
                if self.state.selected_asset_path.as_deref() == Some(path.as_str()) {
                    self.state.inspected_asset_info = Some(info);
                }
            }
            NativeGuiResponse::AssetProperties { path, props } => {
                if self.state.selected_asset_path.as_deref() == Some(path.as_str()) {
                    self.state.inspected_asset_props = props;
                }
            }
            NativeGuiResponse::ImporterData { path, result } => {
                if self.state.selected_asset_path.as_deref() == Some(path.as_str()) {
                    match result {
                        Ok(data) => {
                            let inst_id = data.main_asset_instance_id;
                            let request_custom_gui = inst_id != 0
                                && matches!(
                                    data.payload,
                                    unbound_runtime::editor_gui_ubi1::NativeImporterPayload::Material(_)
                                        | unbound_runtime::editor_gui_ubi1::NativeImporterPayload::Generic
                                );
                            self.state.inspected_importer_error = None;
                            self.state.inspected_importer_clean = Some(data.clone());
                            self.state.inspected_importer_draft = Some(data);
                            self.state.asset_preview.dirty = true;
                            if request_custom_gui {
                                let view_width = self.state.inspector_body_width.max(120.0);
                                self.state.last_inspector_custom_gui_width = view_width;
                                self.bridge
                                    .request_native(NativeGuiRequest::AssetCustomGui {
                                        path,
                                        instance_id: inst_id,
                                        view_width,
                                    });
                            }
                        }
                        Err(err) => {
                            self.state.inspected_importer_error = Some(err);
                        }
                    }
                }
            }
            NativeGuiResponse::AssetCustomGui { path, stream } => {
                if self.state.selected_asset_path.as_deref() == Some(path.as_str()) {
                    if stream.has_custom_editor {
                        self.state.inspected_asset_custom_gui = Some((path, stream));
                    } else {
                        self.state.inspected_asset_custom_gui = None;
                    }
                }
            }
            NativeGuiResponse::ShaderList { shaders } => {
                self.state.shader_catalog = shaders;
            }
            NativeGuiResponse::AssetPreviewUpdated { path, info } => {
                if self.state.asset_preview.asset_path == path {
                    let max_mip = info.mip_count.saturating_sub(1);
                    if self.state.asset_preview.mip_level > max_mip {
                        self.state.asset_preview.mip_level = max_mip;
                    }
                    self.state.asset_preview.info = info;
                }
            }
            NativeGuiResponse::AudioWaveform { waveform } => {
                if self.state.asset_preview.asset_path == waveform.path {
                    self.state.asset_preview.audio_waveform = Some(waveform);
                }
            }
            NativeGuiResponse::AudioPlayback { playback } => {
                self.state.asset_preview.audio_playback = playback;
            }
            NativeGuiResponse::AssetFind { query_id, results } => {
                if let Some(picker) = self.state.object_picker.as_mut()
                    && picker.query_id == query_id
                {
                    picker.results = results;
                }
            }
            NativeGuiResponse::AssetSubAssets { path, sub_assets } => {
                self.state.project_sub_assets_in_flight.remove(&path);
                self.state.project_sub_assets.insert(path, sub_assets);
            }
            NativeGuiResponse::AssetThumbnailRendered { result, epoch } => {
                let frame = self.frame_counter;
                self.state
                    .project_thumbnails
                    .on_render_response(result, epoch, frame);
            }
            NativeGuiResponse::AnimationClip { path, data } => {
                if path == self.state.animation_clip_path {
                    self.state.animation_selected_key = None;
                    self.state.animation_clip.refresh(path, &data);
                }
            }
            NativeGuiResponse::AnimatorController { path, data } => {
                if path == self.state.animator_controller_path {
                    self.state.animator_controller_raw = data;
                }
            }
            NativeGuiResponse::SceneValidate { report } => {
                self.state.validation_issues = report["issues"]
                    .as_array()
                    .into_iter()
                    .flatten()
                    .map(crate::panels::build_packages_validator::parse_validation_issue)
                    .collect();
                self.state.validation_report_raw = report;
            }
            NativeGuiResponse::NavMeshState { data } => {
                let active_tab = self.state.nav_state.active_tab;
                let static_only = self.state.nav_state.static_only;
                let collect_geometry = self.state.nav_state.collect_geometry;
                self.state.nav_agent_radius = data.agent_radius;
                self.state.nav_agent_height = data.agent_height;
                self.state.nav_max_slope = data.agent_slope;
                self.state.nav_step_height = data.agent_climb;
                self.state.nav_state = data;
                self.state.nav_state.active_tab = active_tab;
                self.state.nav_state.static_only = static_only;
                self.state.nav_state.collect_geometry = collect_geometry;
            }
            NativeGuiResponse::LightingState { data } => {
                let active_tab = self.state.lighting_state.active_tab;
                if data.last_bake_ms > 0.0 {
                    self.state.status_bg_progress.active = false;
                    self.state.toast(format!(
                        "Baked Lighting · {} lightmap(s), {} probes ({:.0} ms)",
                        data.lightmap_count, data.light_probe_count, data.last_bake_ms
                    ));
                }
                self.state.lighting_state = data;
                self.state.lighting_state.active_tab = active_tab;
            }
            NativeGuiResponse::LightExplorerState { data } => {
                self.state.light_explorer = data;
            }
            NativeGuiResponse::AudioMixerState { data } => {
                self.audio_mixer_in_flight = false;
                let sel_idx = self.state.audio_mixer_state.selected_mixer_idx;
                self.state.audio_mixer_state = data;
                if !self.state.audio_mixer_state.mixers.is_empty() {
                    self.state.audio_mixer_state.selected_mixer_idx =
                        sel_idx.min(self.state.audio_mixer_state.mixers.len() - 1);
                }
            }
            NativeGuiResponse::PhysicsDebugStats { data } => {
                self.physics_debug_in_flight = false;
                let active_tab = self.state.physics_debug.active_tab;
                let matrix_is_2d = self.state.physics_debug.matrix_is_2d;
                self.state.physics_debug = data;
                self.state.physics_debug.active_tab = active_tab;
                self.state.physics_debug.matrix_is_2d = matrix_is_2d;
            }
            NativeGuiResponse::OcclusionState { data } => {
                let active_tab = self.state.occlusion_state.active_tab;
                let show_cam = self.state.occlusion_state.show_camera_volumes;
                let show_vis = self.state.occlusion_state.show_visibility_lines;
                let show_port = self.state.occlusion_state.show_portals;
                let filter = self.state.occlusion_state.object_filter;
                self.state.occlusion_state = data;
                self.state.occlusion_state.active_tab = active_tab;
                self.state.occlusion_state.show_camera_volumes = show_cam;
                self.state.occlusion_state.show_visibility_lines = show_vis;
                self.state.occlusion_state.show_portals = show_port;
                self.state.occlusion_state.object_filter = filter;
            }
            NativeGuiResponse::CommandApplied {
                label,
                refresh,
                error,
            } => {
                let is_quit_save =
                    label == SAVE_PREFAB_QUIT_LABEL || label == SAVE_SCENES_QUIT_LABEL;
                if let Some(msg) = error {
                    self.state.toast(format!("{label}: {msg}"));
                    if is_quit_save && self.state.pending_quit_save_remaining > 0 {
                        self.state.pending_quit_save_failed = true;
                        self.state.pending_quit_save_remaining =
                            self.state.pending_quit_save_remaining.saturating_sub(1);
                        if self.state.pending_quit_save_remaining == 0 {
                            self.state.pending_quit_save_failed = false;
                        }
                    }
                } else {
                    if refresh.hierarchy {
                        self.state.hierarchy_dirty = true;
                    }
                    if refresh.inspector {
                        self.state.inspector_dirty = true;
                    }
                    if refresh.assets {
                        self.state.assets_dirty = true;
                        if let Some(sel) = self.state.selected_asset_path.clone() {
                            self.state.project_thumbnails.invalidate_path(&sel);
                            self.state.project_sub_assets.remove(&sel);
                            self.state.project_sub_assets_in_flight.remove(&sel);
                        }
                        if let Some(prefab_path) = self.state.status.prefab_stage_asset_path.clone()
                        {
                            self.state.project_thumbnails.invalidate_path(&prefab_path);
                            self.state.project_sub_assets.remove(&prefab_path);
                            self.state.project_sub_assets_in_flight.remove(&prefab_path);
                        }
                    } else if matches!(
                        label.as_str(),
                        "Set Material Shader"
                            | "Edit Material"
                            | "Set Material Property"
                            | "Apply Import Settings"
                            | "Save Prefab"
                    ) && let Some(sel) = self.state.selected_asset_path.clone()
                    {
                        self.state.project_thumbnails.invalidate_path(&sel);
                        self.state.project_sub_assets.remove(&sel);
                        self.state.project_sub_assets_in_flight.remove(&sel);
                    }
                    if is_quit_save && self.state.pending_quit_save_remaining > 0 {
                        self.state.pending_quit_save_remaining =
                            self.state.pending_quit_save_remaining.saturating_sub(1);
                        if self.state.pending_quit_save_remaining == 0 {
                            if !self.state.pending_quit_save_failed {
                                self.state.quit_requested = true;
                            }
                            self.state.pending_quit_save_failed = false;
                        }
                    }
                }
            }
        }
    }

    fn execute_shortcuts(&mut self, actions: &[ShortcutAction], had_modal_or_drag: bool) {
        for &action in actions {
            match action {
                ShortcutAction::SetTool(tool) => {
                    self.state.active_tool = tool;
                    self.bridge.send_command(
                        NativeGuiCommand::EditorToolSet {
                            tool: Some(tool.as_mcp_str().into()),
                            pivot_space: None,
                        },
                        "Set Tool",
                        RefreshFlags::NONE,
                    );
                }
                ShortcutAction::TogglePivotMode => {
                    self.state.pivot_mode = self.state.pivot_mode.toggle();
                    self.bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: Box::new(EditorCameraPatch {
                                pivot_mode: Some(self.state.pivot_mode.as_mcp_str().into()),
                                ..Default::default()
                            }),
                        },
                        "Toggle Pivot Mode",
                        RefreshFlags::NONE,
                    );
                }
                ShortcutAction::TogglePivotSpace => {
                    self.state.pivot_space = self.state.pivot_space.toggle();
                    self.bridge.send_command(
                        NativeGuiCommand::EditorToolSet {
                            tool: None,
                            pivot_space: Some(self.state.pivot_space.as_mcp_str().into()),
                        },
                        "Toggle Pivot Space",
                        RefreshFlags::NONE,
                    );
                }
                ShortcutAction::Toggle2DMode => {
                    self.state.scene_2d_mode = !self.state.scene_2d_mode;
                    self.state.scene_orthographic = self.state.scene_2d_mode;
                    self.bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: Box::new(EditorCameraPatch {
                                is_2d: Some(self.state.scene_2d_mode),
                                ..Default::default()
                            }),
                        },
                        if self.state.scene_2d_mode {
                            "Enable 2D View"
                        } else {
                            "Disable 2D View"
                        },
                        RefreshFlags::NONE,
                    );
                }
                ShortcutAction::FrameSelected => {
                    if let Some(id) = self.state.active_selection_id.clone() {
                        self.bridge.send_command(
                            NativeGuiCommand::EditorCameraFocus {
                                target_id: Some(id),
                            },
                            "Frame Selected",
                            RefreshFlags::NONE,
                        );
                    }
                }
                ShortcutAction::ToggleLockToSelected => {
                    self.state.scene_lock_to_selected = !self.state.scene_lock_to_selected;
                    self.bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: Box::new(EditorCameraPatch {
                                lock_to_selected: Some(self.state.scene_lock_to_selected),
                                ..Default::default()
                            }),
                        },
                        if self.state.scene_lock_to_selected {
                            "Lock to Selected"
                        } else {
                            "Unlock from Selected"
                        },
                        RefreshFlags::NONE,
                    );
                }
                ShortcutAction::AlignWithView => {
                    trigger_align_with_view(&mut self.state, &self.bridge);
                }
                ShortcutAction::MoveToView => {
                    trigger_move_to_view(&mut self.state, &self.bridge);
                }
                ShortcutAction::ToggleGridSnapping => {
                    self.state.scene_snap_enabled = !self.state.scene_snap_enabled;
                    self.bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: Box::new(EditorCameraPatch {
                                snap_enabled: Some(self.state.scene_snap_enabled),
                                ..Default::default()
                            }),
                        },
                        if self.state.scene_snap_enabled {
                            "Grid Snapping On"
                        } else {
                            "Grid Snapping Off"
                        },
                        RefreshFlags::NONE,
                    );
                }
                ShortcutAction::DecreaseGridSize => {
                    self.state.scene_snap_step =
                        (self.state.scene_snap_step * 0.5).clamp(0.0625, 64.0);
                    self.bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: Box::new(EditorCameraPatch {
                                move_snap: Some(self.state.scene_snap_step),
                                ..Default::default()
                            }),
                        },
                        "Decrease Grid Size",
                        RefreshFlags::NONE,
                    );
                    self.state
                        .toast(format!("Grid size: {:.4}", self.state.scene_snap_step));
                }
                ShortcutAction::IncreaseGridSize => {
                    self.state.scene_snap_step =
                        (self.state.scene_snap_step * 2.0).clamp(0.0625, 64.0);
                    self.bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: Box::new(EditorCameraPatch {
                                move_snap: Some(self.state.scene_snap_step),
                                ..Default::default()
                            }),
                        },
                        "Increase Grid Size",
                        RefreshFlags::NONE,
                    );
                    self.state
                        .toast(format!("Grid size: {:.4}", self.state.scene_snap_step));
                }
                ShortcutAction::PushGridToSelected => {
                    if self.state.active_selection_id.is_some() {
                        self.bridge.send_command(
                            NativeGuiCommand::EditorCameraSet {
                                patch: Box::new(EditorCameraPatch {
                                    push_grid_to_selected: Some(true),
                                    ..Default::default()
                                }),
                            },
                            "Push Grid to Selected",
                            RefreshFlags::NONE,
                        );
                        self.state.toast("Grid pushed to selected object");
                    }
                }
                ShortcutAction::ResetGrid => {
                    self.state.scene_grid_offset = [0.0, 0.0, 0.0];
                    self.state.scene_snap_step = 0.25;
                    self.bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: Box::new(EditorCameraPatch {
                                grid_offset: Some([0.0, 0.0, 0.0]),
                                move_snap: Some(0.25),
                                ..Default::default()
                            }),
                        },
                        "Reset Grid",
                        RefreshFlags::NONE,
                    );
                    self.state.toast("Grid reset");
                }
                ShortcutAction::Undo => {
                    self.bridge.send_command(
                        NativeGuiCommand::Undo { steps: 1 },
                        "Undo",
                        RefreshFlags::new(true, true, false),
                    );
                }
                ShortcutAction::Redo => {
                    self.bridge.send_command(
                        NativeGuiCommand::Redo { steps: 1 },
                        "Redo",
                        RefreshFlags::new(true, true, false),
                    );
                }
                ShortcutAction::SaveScene => {
                    trigger_save_active_stage(&mut self.state, &self.bridge);
                }
                ShortcutAction::SaveSceneAs => {
                    self.state.save_scene_as_modal = Some(default_save_scene_path(&self.state));
                }
                ShortcutAction::NewScene => {
                    self.bridge.send_command(
                        NativeGuiCommand::SceneNew {
                            setup: "DefaultGameObjects".into(),
                            mode: "Single".into(),
                        },
                        "New Scene",
                        RefreshFlags::new(true, true, false),
                    );
                }
                ShortcutAction::OpenScene => {
                    self.state.open_scene_modal_open = true;
                    self.state.open_scene_modal_search.clear();
                }
                ShortcutAction::RefreshAssets => {
                    self.bridge.send_command(
                        NativeGuiCommand::AssetRefresh,
                        "Refresh Assets",
                        RefreshFlags::new(true, true, true),
                    );
                    self.state.toast("Refreshing assets...");
                }
                ShortcutAction::OpenPrefabInContext => {
                    if let Some(active_id) = self.state.active_selection_id.clone()
                        && let Some(node) = self.state.find_gameobject(&active_id).cloned()
                        && let Some(asset_path) = node.prefab_asset_path
                        && asset_path.to_ascii_lowercase().ends_with(".prefab")
                    {
                        request_prefab_stage_exit(
                            &mut self.state,
                            &self.bridge,
                            PrefabStageExitAction::OpenPrefab {
                                asset_path,
                                opened_from_instance_id: Some(node.id),
                                mode: 2,
                            },
                        );
                    }
                }
                ShortcutAction::ExitPrefabStage => {
                    let any_modal_or_drag = had_modal_or_drag
                        || self.state.quick_search_open
                        || self.state.add_component_open
                        || self.state.object_picker.is_some()
                        || self.state.pending_children_confirm.is_some()
                        || self.state.pending_prefab_stage_exit.is_some()
                        || self.state.save_scene_as_modal.is_some()
                        || self.state.open_scene_modal_open
                        || self.state.save_layout_modal.is_some()
                        || self.state.status_progress_popup_open
                        || self.state.project_create_modal.is_some()
                        || self.state.hierarchy_rename.is_some()
                        || self.state.hierarchy_drag_id.is_some()
                        || self.state.project_drag_asset.is_some();
                    if !any_modal_or_drag && self.state.status.prefab_stage_asset_path.is_some() {
                        request_prefab_stage_exit(
                            &mut self.state,
                            &self.bridge,
                            PrefabStageExitAction::CloseBack,
                        );
                    }
                }
                ShortcutAction::SelectAll => {
                    trigger_select_all_hierarchy(&mut self.state, &self.bridge);
                }
                ShortcutAction::DeselectAll => {
                    trigger_deselect_all(&mut self.state, &self.bridge);
                }
                ShortcutAction::ToggleActiveSelf => {
                    let ids: Vec<String> = if self.state.selected_ids.is_empty() {
                        self.state.active_selection_id.clone().into_iter().collect()
                    } else {
                        self.state.selected_ids.clone()
                    };
                    if let Some(first_id) = self
                        .state
                        .active_selection_id
                        .as_deref()
                        .or_else(|| ids.first().map(String::as_str))
                        && let Some(node) = self.state.find_gameobject(first_id)
                    {
                        let next_active = !node.active_self;
                        self.bridge.send_command(
                            NativeGuiCommand::MultiGameObjectModify {
                                ids,
                                name: None,
                                active: Some(next_active),
                                tag: None,
                                layer: None,
                                static_flags_set_mask: 0,
                                static_flags_clear_mask: 0,
                                apply_to_children: false,
                                undo_group_name: Some("Toggle Active".into()),
                            },
                            "Toggle Active",
                            RefreshFlags::new(true, true, false),
                        );
                    }
                }
                ShortcutAction::CopySelected => {
                    let ids: Vec<String> = if self.state.selected_ids.is_empty() {
                        self.state.active_selection_id.clone().into_iter().collect()
                    } else {
                        self.state.selected_ids.clone()
                    };
                    if !ids.is_empty() {
                        self.state.hierarchy_clipboard_count = ids.len();
                        self.bridge.send_command(
                            NativeGuiCommand::GameObjectCopyPaste {
                                action: 0,
                                ids,
                                target_parent_id: None,
                                target_scene: None,
                            },
                            "Copy",
                            RefreshFlags::NONE,
                        );
                    }
                }
                ShortcutAction::CutSelected => {
                    let ids: Vec<String> = if self.state.selected_ids.is_empty() {
                        self.state.active_selection_id.clone().into_iter().collect()
                    } else {
                        self.state.selected_ids.clone()
                    };
                    if !ids.is_empty() {
                        self.state.hierarchy_clipboard_count = ids.len();
                        self.bridge.send_command(
                            NativeGuiCommand::GameObjectCopyPaste {
                                action: 1,
                                ids,
                                target_parent_id: None,
                                target_scene: None,
                            },
                            "Cut",
                            RefreshFlags::new(true, true, false),
                        );
                    }
                }
                ShortcutAction::PasteSelected => {
                    if self.state.hierarchy_clipboard_count > 0 {
                        self.bridge.send_command(
                            NativeGuiCommand::GameObjectCopyPaste {
                                action: 2,
                                ids: Vec::new(),
                                target_parent_id: self.state.active_selection_id.clone(),
                                target_scene: None,
                            },
                            "Paste",
                            RefreshFlags::new(true, true, false),
                        );
                    }
                }
                ShortcutAction::DuplicateSelected => {
                    let ids: Vec<String> = if self.state.selected_ids.is_empty() {
                        self.state.active_selection_id.clone().into_iter().collect()
                    } else {
                        self.state.selected_ids.clone()
                    };
                    if !ids.is_empty() {
                        self.bridge.send_command(
                            NativeGuiCommand::GameObjectCopyPaste {
                                action: 4,
                                ids,
                                target_parent_id: None,
                                target_scene: None,
                            },
                            "Duplicate",
                            RefreshFlags::new(true, true, false),
                        );
                    }
                }
                ShortcutAction::ToggleVisibilitySelected => {
                    let ids: Vec<String> = if self.state.selected_ids.is_empty() {
                        self.state.active_selection_id.clone().into_iter().collect()
                    } else {
                        self.state.selected_ids.clone()
                    };
                    if !ids.is_empty() {
                        self.bridge.send_command(
                            NativeGuiCommand::SceneVisibilitySet {
                                action: 2, // Toggle
                                include_descendants: true,
                                ids,
                            },
                            "Toggle Visibility",
                            RefreshFlags::new(true, false, false),
                        );
                    }
                }
                ShortcutAction::ToggleIsolateSelected => {
                    let ids: Vec<String> = if self.state.selected_ids.is_empty() {
                        self.state.active_selection_id.clone().into_iter().collect()
                    } else {
                        self.state.selected_ids.clone()
                    };
                    if !ids.is_empty() {
                        self.bridge.send_command(
                            NativeGuiCommand::SceneVisibilitySet {
                                action: 3, // Isolate / toggle off when identical
                                include_descendants: true,
                                ids,
                            },
                            "Isolate Visibility",
                            RefreshFlags::new(true, false, false),
                        );
                    } else if self.state.hierarchy_stage_isolated {
                        self.bridge.send_command(
                            NativeGuiCommand::SceneVisibilitySet {
                                action: 4, // ExitIsolation
                                include_descendants: true,
                                ids: Vec::new(),
                            },
                            "Exit Isolation",
                            RefreshFlags::new(true, false, false),
                        );
                    }
                }
                ShortcutAction::TogglePickingSelected => {
                    let ids: Vec<String> = if self.state.selected_ids.is_empty() {
                        self.state.active_selection_id.clone().into_iter().collect()
                    } else {
                        self.state.selected_ids.clone()
                    };
                    if !ids.is_empty() {
                        self.bridge.send_command(
                            NativeGuiCommand::ScenePickingSet {
                                action: 2, // Toggle
                                include_descendants: true,
                                ids,
                            },
                            "Toggle Picking",
                            RefreshFlags::new(true, false, false),
                        );
                    }
                }
                ShortcutAction::DeleteSelected => {
                    for id in self.state.selected_ids.clone() {
                        self.bridge.send_command(
                            NativeGuiCommand::GameObjectDelete { id },
                            "Delete",
                            RefreshFlags::new(true, true, false),
                        );
                    }
                }
                ShortcutAction::RenameSelected => {
                    if let Some(id) = self.state.active_selection_id.clone()
                        && let Some(node) = self.state.find_gameobject(&id)
                    {
                        self.state.hierarchy_rename = Some((id, node.name.clone()));
                    }
                }
                ShortcutAction::CreateEmpty => {
                    self.bridge.send_command(
                        NativeGuiCommand::GameObjectCreate {
                            name: "GameObject".into(),
                            primitive: None,
                            parent_id: None,
                            scene: None,
                            position: None,
                            local_euler: None,
                            components: Vec::new(),
                            light_type: None,
                            select: true,
                            undo_group_name: None,
                        },
                        "Create Empty",
                        RefreshFlags::new(true, true, false),
                    );
                }
                ShortcutAction::CreateEmptyChild => {
                    let parent_id = self.state.active_selection_id.clone();
                    if let Some(pid) = parent_id.as_ref()
                        && self.state.hierarchy_expanded.insert(pid.clone())
                    {
                        self.state.hierarchy_expanded_version =
                            self.state.hierarchy_expanded_version.wrapping_add(1);
                    }
                    self.bridge.send_command(
                        NativeGuiCommand::GameObjectCreate {
                            name: "GameObject".into(),
                            primitive: None,
                            parent_id,
                            scene: None,
                            position: None,
                            local_euler: None,
                            components: Vec::new(),
                            light_type: None,
                            select: true,
                            undo_group_name: Some("Create Empty Child".into()),
                        },
                        "Create Empty Child",
                        RefreshFlags::new(true, true, false),
                    );
                }
                ShortcutAction::TogglePlay => {
                    if self.state.status.is_playing {
                        self.bridge.send_command(
                            NativeGuiCommand::PlayStop,
                            "Stop Play",
                            RefreshFlags::new(true, true, false),
                        );
                    } else {
                        request_prefab_stage_exit(
                            &mut self.state,
                            &self.bridge,
                            PrefabStageExitAction::PlayEnter,
                        );
                    }
                }
                ShortcutAction::TogglePause => {
                    if self.state.status.is_playing {
                        let cmd = if self.state.status.is_paused {
                            NativeGuiCommand::PlayResume
                        } else {
                            NativeGuiCommand::PlayPause
                        };
                        self.bridge
                            .send_command(cmd, "Toggle Pause", RefreshFlags::NONE);
                    }
                }
                ShortcutAction::StepFrame => {
                    if self.state.status.is_playing {
                        self.bridge.send_command(
                            NativeGuiCommand::PlayStep { frames: 1 },
                            "Step",
                            RefreshFlags::new(true, true, false),
                        );
                    }
                }
                ShortcutAction::MaximizeHoveredTab => {
                    self.layout.toggle_maximize_hovered();
                }
                ShortcutAction::OpenQuickSearch => {
                    self.state.quick_search_open = !self.state.quick_search_open;
                    self.state.quick_search_selected_idx = 0;
                }
                ShortcutAction::OpenPreferences => {
                    self.layout.focus_or_open(EditorTab::Preferences);
                }
                ShortcutAction::OpenShortcutsManager => {
                    self.layout.focus_or_open(EditorTab::ShortcutsManager);
                }
                ShortcutAction::ToggleSceneOverlays => {
                    self.state.scene_overlays.visible = !self.state.scene_overlays.visible;
                }
                ShortcutAction::FocusScene => {
                    self.layout.focus_or_open(EditorTab::Scene);
                    self.state.active_viewport_kind = ActiveViewportKind::Scene;
                    self.state.scene_viewport_focused = true;
                    self.state.game_viewport_focused = false;
                }
                ShortcutAction::FocusGame => {
                    self.layout.focus_or_open(EditorTab::Game);
                    self.state.active_viewport_kind = ActiveViewportKind::Game;
                    self.state.game_viewport_focused = true;
                    self.state.scene_viewport_focused = false;
                }
                ShortcutAction::FocusInspector => {
                    self.layout.focus_or_open(EditorTab::Inspector);
                }
                ShortcutAction::FocusHierarchy => {
                    self.layout.focus_or_open(EditorTab::Hierarchy);
                }
                ShortcutAction::FocusProject => {
                    self.layout.focus_or_open(EditorTab::Project);
                }
                ShortcutAction::FocusConsole => {
                    self.layout.focus_or_open(EditorTab::Console);
                }
                ShortcutAction::NextWindow => {
                    self.layout.cycle_window(false);
                }
                ShortcutAction::PreviousWindow => {
                    self.layout.cycle_window(true);
                }
                ShortcutAction::ExecuteDynamicMenu(idx) => {
                    if let Some(item) = self.state.dynamic_menus.get(idx)
                        && item.enabled
                    {
                        let path = item.path.clone();
                        self.bridge.send_command(
                            NativeGuiCommand::MenuExecute { path: path.clone() },
                            path,
                            RefreshFlags::new(true, true, true),
                        );
                    }
                }
            }
        }
    }

    fn apply_pending_layout_actions(&mut self) {
        let tabs = std::mem::take(&mut self.state.pending_open_tabs);
        for tab in tabs {
            self.layout.focus_or_open(tab);
        }
        if let Some(preset) = self.state.pending_layout_preset.take() {
            self.layout.apply_preset(preset);
        }
        if let Some(name) = self.state.pending_load_custom_layout.take() {
            match self.layout.load_custom_layout(&name) {
                Ok(()) => self.state.toast(format!("Loaded layout '{name}'")),
                Err(err) => self.state.toast(format!("Load layout failed: {err}")),
            }
        }
        if let Some(name) = self.state.pending_save_custom_layout.take() {
            match self.layout.save_custom_layout(&name) {
                Ok(saved) => self.state.toast(format!("Saved layout '{saved}'")),
                Err(err) => self.state.toast(format!("Save layout failed: {err}")),
            }
        }
        if let Some(name) = self.state.pending_delete_custom_layout.take() {
            match self.layout.delete_custom_layout(&name) {
                Ok(()) => self.state.toast(format!("Deleted layout '{name}'")),
                Err(err) => self.state.toast(format!("Delete layout failed: {err}")),
            }
        }
        if self.state.pending_save_layout {
            self.state.pending_save_layout = false;
            match self.layout.save_to_disk() {
                Ok(()) => self.state.toast("Layout saved"),
                Err(err) => self.state.toast(format!("Layout save failed: {err}")),
            }
        }
        if self.state.pending_reset_layout {
            self.state.pending_reset_layout = false;
            self.layout
                .apply_preset(crate::layout::LayoutPreset::Default);
            self.state.toast("Layout reset to Default");
        }
        if self.state.pending_dock_all_windows {
            self.state.pending_dock_all_windows = false;
            self.layout.dock_all_secondary_windows();
            self.state.toast("Docked all pop-out windows");
        }
    }
}

struct EditorTabViewer<'a> {
    state: &'a mut EditorState,
    bridge: &'a EditorBridge,
    hovered_tab: &'a mut Option<EditorTab>,
    closed_custom_windows: &'a mut Vec<String>,
    tabs_to_close: &'a mut Vec<EditorTab>,
    tab_to_maximize: &'a mut Option<EditorTab>,
    dock_targets: &'a [(EditorTab, usize, bool)],
    lock_tabs: &'a mut bool,
    maximized: bool,
    dock_action: &'a mut Option<DockAction>,
    secondary_window_id: Option<u64>,
    can_pop_out: bool,
    secondary_tab_count: usize,
    pending_secondary_open_tabs: &'a mut Vec<EditorTab>,
}

impl EditorTabViewer<'_> {
    fn window_menu(&mut self, ui: &mut egui::Ui, tab: &EditorTab) {
        use crate::layout::EditorTab::*;
        ui.set_min_width(182.);
        match tab {
            Inspector => {
                let mut lock = self.state.inspector_lock;
                if ui.checkbox(&mut lock, "Lock Inspector").changed() {
                    panels::inspector::toggle_lock(self.state);
                }
                if ui.button("Refresh Inspector").clicked() {
                    self.state.inspector_dirty = true;
                    ui.close();
                }
            }
            Project => panels::project::panel_menu(ui, self.state, self.bridge),
            Hierarchy => {
                if ui.button("Collapse All").clicked() {
                    if !self.state.hierarchy_expanded.is_empty() {
                        self.state.hierarchy_expanded.clear();
                        self.state.hierarchy_expanded_version =
                            self.state.hierarchy_expanded_version.wrapping_add(1);
                    }
                    ui.close();
                }
                if ui.button("Refresh Hierarchy").clicked() {
                    self.state.hierarchy_dirty = true;
                    ui.close();
                }
            }
            Scene => {
                if ui
                    .checkbox(&mut self.state.scene_show_grid, "Show grid")
                    .changed()
                {
                    self.bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: Box::new(EditorCameraPatch {
                                show_grid: Some(self.state.scene_show_grid),
                                ..Default::default()
                            }),
                        },
                        "Toggle grid",
                        RefreshFlags::NONE,
                    );
                }
                if ui
                    .checkbox(&mut self.state.scene_show_gizmos, "Show gizmos")
                    .changed()
                {
                    self.bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: Box::new(EditorCameraPatch {
                                show_gizmos: Some(self.state.scene_show_gizmos),
                                ..Default::default()
                            }),
                        },
                        "Toggle gizmos",
                        RefreshFlags::NONE,
                    );
                }
            }
            Game => {
                ui.checkbox(&mut self.state.game_show_stats, "Statistics");
            }
            Console => {
                ui.checkbox(&mut self.state.console_collapse, "Collapse");
                ui.checkbox(&mut self.state.console_clear_on_play, "Clear on Play");
            }
            _ => {}
        }
        ui.separator();
        if self.secondary_window_id.is_none() {
            if ui
                .button(if self.maximized {
                    "Restore"
                } else {
                    "Maximize"
                })
                .clicked()
            {
                *self.tab_to_maximize = Some(tab.clone());
                ui.close();
            }
        }
        ui.checkbox(self.lock_tabs, "Lock tabs")
            .on_hover_text("Prevent moving and closing tabs in this workspace");
        ui.add_enabled_ui(!*self.lock_tabs && !self.maximized, |ui| {
            if self.secondary_window_id.is_some() {
                if ui.button("Dock Back to Main Window").clicked() {
                    *self.dock_action = Some(DockAction::DockBackTab(tab.clone()));
                    ui.close();
                }
                if self.secondary_tab_count > 1 {
                    if ui.button("Dock All Back to Main Window").clicked() {
                        *self.dock_action = Some(DockAction::DockBackAll);
                        ui.close();
                    }
                    if ui.button("Pop Out to OS Window").clicked() {
                        *self.dock_action = Some(DockAction::PopOut(tab.clone()));
                        ui.close();
                    }
                }
                ui.separator();
            } else {
                let pop_btn = ui
                    .add_enabled(self.can_pop_out, egui::Button::new("Pop Out to OS Window"))
                    .on_disabled_hover_text("Keep at least one tab docked in the main window");
                if pop_btn.clicked() {
                    *self.dock_action = Some(DockAction::PopOut(tab.clone()));
                    ui.close();
                }
            }
            ui.menu_button("Dock with", |ui| {
                for (target, _, _) in self.dock_targets {
                    if target != tab && ui.button(target.title()).clicked() {
                        *self.dock_action = Some(DockAction::Join(tab.clone(), target.clone()));
                        ui.close();
                    }
                }
            });
            if self.dock_targets.iter().any(|(t, n, _)| t == tab && *n > 1) {
                ui.menu_button("Split", |ui| {
                    use egui_dock::Split::*;
                    for (title, side) in [
                        ("Left", Left),
                        ("Right", Right),
                        ("Above", Above),
                        ("Below", Below),
                    ] {
                        if ui.button(title).clicked() {
                            *self.dock_action = Some(DockAction::Split(tab.clone(), side));
                            ui.close();
                        }
                    }
                });
            }
            if self.secondary_window_id.is_none()
                && !self
                    .dock_targets
                    .iter()
                    .any(|(t, n, main)| t == tab && *n == 1 && !main)
                && ui.button("Float Inside Window").clicked()
            {
                let screen = ui.ctx().content_rect();
                let rect = egui::Rect::from_center_size(screen.center(), screen.size() * 0.62);
                *self.dock_action = Some(DockAction::Float(tab.clone(), rect));
                ui.close();
            }
            ui.menu_button("Add Tab", |ui| {
                for t in [
                    Hierarchy,
                    Scene,
                    Game,
                    Inspector,
                    Project,
                    Console,
                    Search,
                    Lighting,
                    Animator,
                    Profiler,
                    AudioMixer,
                    PackageManager,
                ] {
                    if ui.button(t.title()).clicked() {
                        if self.secondary_window_id.is_some() {
                            self.pending_secondary_open_tabs.push(t);
                        } else {
                            self.state.open_tab(t);
                        }
                        ui.close();
                    }
                }
            });
            if ui.button("Close Tab").clicked() {
                self.tabs_to_close.push(tab.clone());
                ui.close();
            }
        });
        ui.separator();
        if ui.button("Save Layout").clicked() {
            self.state.pending_save_layout = true;
            ui.close();
        }
        if ui.button("Preferences…").clicked() {
            self.state.open_tab(Preferences);
            ui.close();
        }
    }
}
impl TabViewer for EditorTabViewer<'_> {
    type Tab = EditorTab;

    fn id(&mut self, tab: &mut Self::Tab) -> egui::Id {
        egui::Id::NULL.with(tab.clone())
    }

    fn title(&mut self, tab: &mut Self::Tab) -> egui::WidgetText {
        let mut job = egui::text::LayoutJob::default();
        job.append(
            &tab.title(),
            28.,
            egui::TextFormat {
                font_id: egui::FontId::proportional(13.),
                color: egui::Color32::PLACEHOLDER,
                ..Default::default()
            },
        );
        job.into()
    }

    fn on_tab_button(&mut self, tab: &mut EditorTab, response: &egui::Response) {
        use crate::widgets::{IconKind as I, paint_icon};
        let icon = match tab {
            EditorTab::Hierarchy => I::Hierarchy,
            EditorTab::Scene => I::Scene,
            EditorTab::Game => I::Game,
            EditorTab::Inspector => I::Inspector,
            EditorTab::Project => I::Folder,
            EditorTab::Console => I::Console,
            EditorTab::Search => I::Search,
            EditorTab::Lighting => I::Light,
            EditorTab::LightExplorer => I::Bulb,
            EditorTab::Animation => I::Animation,
            EditorTab::Animator | EditorTab::AnimatorParameter => I::Animator,
            EditorTab::Profiler => I::Profiler,
            EditorTab::PhysicsDebugger => I::Gizmo,
            EditorTab::FrameDebugger => I::Layers,
            EditorTab::OcclusionCulling => I::Layers,
            EditorTab::Navigation => I::Navigation,
            EditorTab::AudioMixer => I::Mixer,
            EditorTab::ProjectSettings | EditorTab::Preferences | EditorTab::ShortcutsManager => {
                I::Settings
            }
            EditorTab::SceneValidator => I::Check,
            EditorTab::BuildSettings => I::Build,
            EditorTab::Progress => I::Progress,
            EditorTab::PackageManager => I::Package,
            EditorTab::CustomWindow { .. } => I::Layout,
        };
        // The dock supplies the tab button before laying out its active body.
        response.ctx.data_mut(|d| {
            d.insert_temp(
                self.id(tab).with("button"),
                (response.rect, response.interact_rect),
            )
        });
        let painter = response
            .ctx
            .layer_painter(response.layer_id)
            .with_clip_rect(response.interact_rect);
        let icon_rect = egui::Rect::from_center_size(
            response.rect.left_center() + egui::vec2(20., 0.),
            egui::vec2(16., 16.),
        );
        paint_icon(
            &painter,
            icon_rect,
            icon,
            if response.hovered() || self.dock_targets.iter().any(|(active, _, _)| active == tab) {
                self.state.theme.sem_prefab
            } else {
                self.state.theme.text_2
            },
        );
    }

    fn ui(&mut self, ui: &mut egui::Ui, tab: &mut Self::Tab) {
        let button = self.id(tab).with("button");
        if let Some((rect, clip)) = ui
            .ctx()
            .data(|d| d.get_temp::<(egui::Rect, egui::Rect)>(button))
        {
            let painter = ui.ctx().layer_painter(ui.layer_id()).with_clip_rect(clip);
            let accent = self.state.theme.sem_prefab;
            painter.rect_filled(
                egui::Rect::from_min_size(rect.min, egui::vec2(rect.width(), 2.)),
                0.,
                accent,
            );
        }
        // The right tab-bar gutter is reserved for this active window, even when tabs scroll.
        let bounds = ui.max_rect();
        let top = bounds.top() - 30.;
        let mut bar = egui::Rect::from_min_max(
            egui::pos2(bounds.right() - 27., top),
            egui::pos2(bounds.right() - 3., bounds.top()),
        );
        let inspector = matches!(tab, EditorTab::Inspector);
        let inline = inspector
            && self
                .dock_targets
                .iter()
                .any(|(t, n, _)| t == tab && *n == 1)
            && bounds.width() > 202.;
        if inline {
            bar.min.x -= 46.;
        }
        if self.secondary_window_id.is_some() {
            bar.min.x -= 24.;
        }
        let mut controls = ui.new_child(
            egui::UiBuilder::new()
                .id_salt(button)
                .max_rect(bar)
                .layout(egui::Layout::right_to_left(egui::Align::Center)),
        );
        controls.set_clip_rect(bar);
        controls.spacing_mut().item_spacing.x = 1.;
        let theme = self.state.theme.clone();
        crate::widgets::icon_menu(
            &mut controls,
            &theme,
            crate::widgets::IconKind::DotsVertical,
            "Window options",
            false,
            |ui| self.window_menu(ui, tab),
        );
        if self.secondary_window_id.is_some()
            && !*self.lock_tabs
            && crate::widgets::small_action(
                &mut controls,
                &theme,
                crate::widgets::IconKind::Layout,
                "Dock Back to Main Window",
                false,
            )
            .clicked()
        {
            *self.dock_action = Some(DockAction::DockBackTab(tab.clone()));
        }
        if inline {
            panels::inspector::header_controls(&mut controls, self.state);
        }
        if ui.rect_contains_pointer(ui.max_rect()) {
            *self.hovered_tab = Some(tab.clone());
        }
        match tab {
            EditorTab::Hierarchy => panels::hierarchy::show(ui, self.state, self.bridge),
            EditorTab::Scene => {
                panels::viewport::show_scene(ui, self.state, self.bridge);
                if (!self.state.viewport_pointer_dragging && self.state.scene_viewport_hovered)
                    || self.state.scene_viewport_focused
                {
                    self.state.active_viewport_kind = ActiveViewportKind::Scene;
                }
            }
            EditorTab::Game => {
                panels::viewport::show_game(ui, self.state, self.bridge);
                if (!self.state.viewport_pointer_dragging && self.state.game_viewport_hovered)
                    || self.state.game_viewport_focused
                {
                    self.state.active_viewport_kind = ActiveViewportKind::Game;
                }
            }
            EditorTab::Inspector => panels::inspector::show(ui, self.state, self.bridge),
            EditorTab::Project => panels::project::show(ui, self.state, self.bridge),
            EditorTab::Console => panels::console::show(ui, self.state, self.bridge),
            EditorTab::Search => panels::search::show_panel(ui, self.state, self.bridge),
            EditorTab::Lighting => {
                panels::unity_windows::show_lighting(ui, self.state, self.bridge)
            }
            EditorTab::LightExplorer => {
                panels::unity_windows::show_light_explorer(ui, self.state, self.bridge)
            }
            EditorTab::FrameDebugger => {
                panels::unity_windows::show_frame_debugger(ui, self.state, self.bridge)
            }
            EditorTab::OcclusionCulling => {
                panels::unity_windows::show_occlusion_culling(ui, self.state, self.bridge)
            }
            EditorTab::Animation => {
                panels::unity_windows::show_animation(ui, self.state, self.bridge)
            }
            EditorTab::AnimatorParameter => {
                panels::unity_windows::show_parameters(ui, self.state, self.bridge)
            }
            EditorTab::Animator => {
                panels::unity_windows::show_animator(ui, self.state, self.bridge)
            }
            EditorTab::AudioMixer => {
                panels::unity_windows::show_audio_mixer(ui, self.state, self.bridge)
            }
            EditorTab::Navigation => {
                panels::unity_windows::show_navigation(ui, self.state, self.bridge)
            }
            EditorTab::Profiler => {
                panels::unity_windows::show_profiler(ui, self.state, self.bridge)
            }
            EditorTab::PhysicsDebugger => {
                panels::unity_windows::show_physics_debugger(ui, self.state, self.bridge)
            }
            EditorTab::ProjectSettings => {
                panels::project_settings::show(ui, self.state, self.bridge)
            }
            EditorTab::Progress => panels::build_profiles::progress(ui, self.state),
            EditorTab::BuildSettings => panels::build_profiles::show(ui, self.state, self.bridge),
            EditorTab::PackageManager => {
                panels::build_packages_validator::show_package_manager(ui, self.state, self.bridge)
            }
            EditorTab::SceneValidator => {
                panels::build_packages_validator::show_scene_validator(ui, self.state, self.bridge)
            }
            EditorTab::Preferences => {
                panels::preferences::show_preferences(ui, self.state, self.bridge)
            }
            EditorTab::ShortcutsManager => {
                panels::preferences::show_shortcuts_manager(ui, self.state)
            }
            EditorTab::CustomWindow { window_id, .. } => {
                let id_owned = window_id.clone();
                let avail = ui.available_size();
                let cur_w = avail.x.clamp(200.0, 4096.0);
                let cur_h = avail.y.clamp(120.0, 4096.0);
                let mut resized_to = None;
                if let Some(entry_mut) = self
                    .state
                    .custom_windows
                    .iter_mut()
                    .find(|w| w.window_id == id_owned)
                {
                    if (entry_mut.last_size.0 - cur_w).abs() >= 2.0
                        || (entry_mut.last_size.1 - cur_h).abs() >= 2.0
                    {
                        entry_mut.last_size = (cur_w, cur_h);
                        resized_to = Some((cur_w, cur_h));
                    }
                }
                if let Some((rw, rh)) = resized_to
                    && let Some(inst_id) = parse_instance_id_from_handle(&id_owned)
                {
                    self.bridge
                        .request_native(NativeGuiRequest::CustomWindowRender {
                            window_id: id_owned.clone(),
                            instance_id: inst_id,
                            width: rw,
                            height: rh,
                        });
                }
                if let Some(entry) = self
                    .state
                    .custom_windows
                    .iter()
                    .find(|w| w.window_id == id_owned)
                    .cloned()
                {
                    let is_uitk_root = entry
                        .stream
                        .commands
                        .first()
                        .is_some_and(|c| c.kind == "canvas_begin" && c.id == "__uitk_root__");
                    let mut events = if is_uitk_root {
                        if let Some(err) = &entry.stream.error {
                            ui.colored_label(self.state.theme.sem_err, err);
                        }
                        imgui_stream::render_gui_stream_with_textures(
                            ui,
                            &self.state.theme,
                            &id_owned,
                            &entry.stream.commands,
                            &mut self.state.custom_window_foldouts,
                            &self.state.custom_gui_texture_ids,
                        )
                    } else {
                        let mut out_events = Vec::new();
                        egui::ScrollArea::vertical()
                            .id_salt(("custom_win_scroll", &id_owned))
                            .show(ui, |ui| {
                                egui::Frame::NONE.inner_margin(egui::Margin::same(6)).show(
                                    ui,
                                    |ui| {
                                        if let Some(err) = &entry.stream.error {
                                            ui.colored_label(self.state.theme.sem_err, err);
                                        }
                                        out_events = imgui_stream::render_gui_stream_with_textures(
                                            ui,
                                            &self.state.theme,
                                            &id_owned,
                                            &entry.stream.commands,
                                            &mut self.state.custom_window_foldouts,
                                            &self.state.custom_gui_texture_ids,
                                        );
                                    },
                                );
                            });
                        out_events
                    };
                    panels::property_drawers::handle_picker_event(
                        &mut events,
                        &mut self.state.object_picker,
                        self.bridge,
                        || crate::state::PickerTarget::Window(id_owned.clone()),
                    );
                    if !events.is_empty() {
                        self.bridge
                            .request_native(NativeGuiRequest::CustomWindowEvents {
                                instance_id: parse_instance_id_from_handle(&id_owned).unwrap_or(0),
                                window_id: id_owned.clone(),
                                width: cur_w,
                                height: cur_h,
                                events,
                            });
                    }
                } else {
                    ui.centered_and_justified(|ui| {
                        ui.label("Loading EditorWindow...");
                    });
                }
            }
        }
    }

    fn on_close(&mut self, tab: &mut Self::Tab) -> egui_dock::tab_viewer::OnCloseResponse {
        if let EditorTab::CustomWindow { window_id, .. } = tab {
            self.closed_custom_windows.push(window_id.clone());
        }
        egui_dock::tab_viewer::OnCloseResponse::Close
    }

    fn scroll_bars(&self, _tab: &Self::Tab) -> [bool; 2] {
        [false, false]
    }

    fn is_closeable(&self, _tab: &Self::Tab) -> bool {
        !*self.lock_tabs
    }
    fn context_menu(&mut self, ui: &mut egui::Ui, tab: &mut Self::Tab, _path: egui_dock::NodePath) {
        self.window_menu(ui, tab);
    }

    fn clear_background(&self, tab: &Self::Tab) -> bool {
        !matches!(tab, EditorTab::Scene | EditorTab::Game)
    }
}

impl EditorOverlay for EditorApp {
    fn init(
        &mut self,
        window: &Window,
        device: &wgpu::Device,
        _queue: &wgpu::Queue,
        surface_format: wgpu::TextureFormat,
    ) {
        let viewport_id = self.ctx.viewport_id();
        let winit_state = egui_winit::State::new(
            self.ctx.clone(),
            viewport_id,
            window,
            Some(window.scale_factor() as f32),
            None,
            None,
        );
        let renderer = Self::renderer(device, surface_format);
        self.winit_state = Some(winit_state);
        self.renderer = Some(renderer);
        self.state.theme.apply_to_egui(&self.ctx);
        self.state.theme_dirty = false;
    }

    fn on_window_event(&mut self, window: &Window, event: &WindowEvent) -> bool {
        if !matches!(event, WindowEvent::RedrawRequested) {
            self.play_ui_cache_dirty = true;
        }
        if let WindowEvent::Focused(focused) = event {
            self.main_window_focused = *focused;
            if !*focused {
                self.rmb_held = false;
            }
        }
        if let WindowEvent::MouseInput {
            state,
            button: winit::event::MouseButton::Right,
            ..
        } = event
        {
            self.rmb_held = *state == winit::event::ElementState::Pressed;
        }
        if let Some(ws) = self.winit_state.as_mut() {
            let resp = ws.on_window_event(window, event);
            resp.consumed
        } else {
            false
        }
    }

    fn on_main_close_requested(&mut self) -> bool {
        if self.state.pending_quit_save_remaining > 0 {
            false
        } else if self.has_unsaved_changes() {
            self.state.pending_quit_confirm = true;
            self.play_ui_cache_dirty = true;
            false
        } else {
            true
        }
    }

    fn update_monitors(&mut self, monitors: &[MonitorWorkArea]) {
        self.monitors.clear();
        self.monitors.extend_from_slice(monitors);
    }

    fn drain_window_commands(&mut self, out: &mut Vec<SecondaryWindowCommand>) {
        // 1. Close OS windows that are no longer present in `layout.secondary_windows`
        //    (allocation-free in the common steady-state path when nothing is stale).
        let has_stale = self
            .secondary_os_windows
            .keys()
            .any(|id| self.layout.secondary_window(*id).is_none())
            || self
                .pending_secondary_opens
                .iter()
                .any(|id| self.layout.secondary_window(*id).is_none());
        if has_stale {
            let mut stale_ids: Vec<u64> = self
                .secondary_os_windows
                .keys()
                .copied()
                .filter(|id| self.layout.secondary_window(*id).is_none())
                .collect();
            for &id in &self.pending_secondary_opens {
                if self.layout.secondary_window(id).is_none() && !stale_ids.contains(&id) {
                    stale_ids.push(id);
                }
            }
            stale_ids.sort_unstable();
            for id in stale_ids {
                self.pending_secondary_opens.remove(&id);
                out.push(SecondaryWindowCommand::Close(SecondaryWindowId(id)));
            }
        }

        // 2. Open newly added secondary windows (clamping saved bounds against connected monitors)
        //    and sync dynamic window titles only when the active tab title actually changes.
        for sec in &mut self.layout.secondary_windows {
            if let Some(os_win) = self.secondary_os_windows.get_mut(&sec.id) {
                if !sec.matches_title(&os_win.title) {
                    let title = sec.title();
                    os_win.title = title.clone();
                    out.push(SecondaryWindowCommand::SetTitle {
                        id: SecondaryWindowId(sec.id),
                        title,
                    });
                }
            } else if self.pending_secondary_opens.insert(sec.id) {
                let title = sec.title();
                let clamped = clamp_bounds_to_monitors(&sec.bounds, &self.monitors);
                sec.bounds = clamped.clone();
                let outer_position_px = match (clamped.x, clamped.y) {
                    (Some(x), Some(y)) => Some((x, y)),
                    _ => None,
                };
                out.push(SecondaryWindowCommand::Open(SecondaryWindowSpec {
                    id: SecondaryWindowId(sec.id),
                    title,
                    outer_position_px,
                    inner_size_px: (clamped.width, clamped.height),
                    maximized: clamped.maximized,
                }));
            }
        }

        // 3. Raise/focus a secondary OS window when requested (e.g. Window menu / shortcut / Play).
        if let Some(focus_id) = self.layout.pending_focus_secondary.take()
            && self.secondary_os_windows.contains_key(&focus_id)
        {
            out.push(SecondaryWindowCommand::Focus(SecondaryWindowId(focus_id)));
        }
    }

    fn on_secondary_window_opened(
        &mut self,
        id: SecondaryWindowId,
        window: &Window,
        _device: &wgpu::Device,
        _queue: &wgpu::Queue,
        _surface_format: wgpu::TextureFormat,
    ) {
        self.pending_secondary_opens.remove(&id.0);
        let viewport_id = Self::secondary_viewport_id(id.0);
        let scale = window.scale_factor() as f32;
        let ppp = if scale.is_finite() && scale > 0.0 {
            scale
        } else {
            1.0
        };
        let winit_state =
            egui_winit::State::new(self.ctx.clone(), viewport_id, window, Some(ppp), None, None);
        let title = self
            .layout
            .secondary_window(id.0)
            .map_or_else(|| "Unbound Editor".into(), |w| w.title());
        self.secondary_os_windows.insert(
            id.0,
            SecondaryOsWindowState {
                winit_state,
                title,
                last_ppp: ppp,
                focused: false,
            },
        );
        self.play_ui_cache = None;
        self.play_ui_cache_dirty = true;
    }

    fn on_secondary_window_event(
        &mut self,
        id: SecondaryWindowId,
        window: &Window,
        event: &WindowEvent,
    ) -> bool {
        self.handle_secondary_window_state_event(id, event);
        if let Some(os_win) = self.secondary_os_windows.get_mut(&id.0) {
            let scale = window.scale_factor() as f32;
            if scale.is_finite() && scale > 0.0 {
                os_win.last_ppp = scale;
            }
            os_win.winit_state.on_window_event(window, event).consumed
        } else {
            false
        }
    }

    fn on_secondary_window_geometry(&mut self, geometry: SecondaryWindowGeometry) {
        self.layout.update_secondary_geometry(&geometry);
    }

    fn on_secondary_window_close_requested(&mut self, id: SecondaryWindowId) -> bool {
        let closed_custom = self.layout.handle_secondary_window_closed(id.0);
        for wid in closed_custom {
            if let Some(inst_id) = parse_instance_id_from_handle(&wid) {
                self.bridge.send_command(
                    NativeGuiCommand::CustomWindowClose {
                        window_id: wid.clone(),
                        instance_id: inst_id,
                    },
                    "Close EditorWindow",
                    RefreshFlags::NONE,
                );
            }
            self.state.custom_windows.retain(|w| w.window_id != wid);
        }
        if self.scene_viewport_window == Some(id.0) {
            self.scene_viewport_window = None;
            self.state.scene_viewport_rect = None;
            self.state.scene_viewport_hovered = false;
        }
        if self.game_viewport_window == Some(id.0) {
            self.game_viewport_window = None;
            self.state.game_viewport_rect = None;
            self.state.game_viewport_hovered = false;
        }
        self.play_ui_cache = None;
        self.play_ui_cache_dirty = true;
        true
    }

    fn on_secondary_window_closed(&mut self, id: SecondaryWindowId) {
        self.secondary_os_windows.remove(&id.0);
        self.pending_secondary_opens.remove(&id.0);
        self.window_wants_kb.remove(&Some(id.0));
        if self.scene_viewport_window == Some(id.0) {
            self.scene_viewport_window = None;
            self.state.scene_viewport_rect = None;
            self.state.scene_viewport_hovered = false;
        }
        if self.game_viewport_window == Some(id.0) {
            self.game_viewport_window = None;
            self.state.game_viewport_rect = None;
            self.state.game_viewport_hovered = false;
        }
        self.play_ui_cache = None;
        self.play_ui_cache_dirty = true;
    }

    fn on_secondary_window_open_failed(&mut self, id: SecondaryWindowId, reason: &str) {
        let _ = self.layout.dock_back_window(id.0);
        self.on_secondary_window_closed(id);
        self.state.toast(format!(
            "Could not open pop-out window ({reason}); docked back to main window"
        ));
    }

    fn viewport_contains_point(
        &self,
        window: Option<SecondaryWindowId>,
        pos_px: Option<(f32, f32)>,
    ) -> bool {
        let Some((px, py)) = pos_px else {
            return false;
        };
        let target_win = window.map(|id| id.0);
        let fallback_ppp = {
            let p = self.ctx.pixels_per_point();
            if p.is_finite() && p > 0.0 { p } else { 1.0 }
        };
        let rect_contains = |rect: egui::Rect, ppp: f32| {
            let [vx, vy, vw, vh] = compute_viewport_routing_rect(rect, ppp).0;
            px >= vx && px <= vx + vw && py >= vy && py <= vy + vh
        };
        if self.scene_viewport_window == target_win
            && let Some(rect) = self.state.scene_viewport_rect
        {
            let ppp = if target_win.is_some()
                && self.scene_viewport_ppp.is_finite()
                && self.scene_viewport_ppp > 0.0
            {
                self.scene_viewport_ppp
            } else {
                fallback_ppp
            };
            if rect_contains(rect, ppp) {
                return true;
            }
        }
        if self.game_viewport_window == target_win
            && let Some(rect) = self.state.game_viewport_rect
        {
            let ppp = if target_win.is_some()
                && self.game_viewport_ppp.is_finite()
                && self.game_viewport_ppp > 0.0
            {
                self.game_viewport_ppp
            } else {
                fallback_ppp
            };
            if rect_contains(rect, ppp) {
                return true;
            }
        }
        false
    }

    fn render_secondary(
        &mut self,
        id: SecondaryWindowId,
        ctx: &OverlayRenderContext<'_>,
        blitter: &mut dyn ViewportBlitter,
    ) {
        if self.layout.secondary_window(id.0).is_none() {
            return;
        }
        self.state.native_render_stats = ctx.render_stats;
        self.state.native_game_stats = ctx.game_render_stats;
        self.state.cursor_locked = ctx.cursor_locked;
        if self.state.theme_dirty {
            self.state.theme.apply_to_egui(&self.ctx);
            self.state.theme_dirty = false;
            self.play_ui_cache_dirty = true;
        }

        let mut encoder = ctx
            .device
            .create_command_encoder(&wgpu::CommandEncoderDescriptor {
                label: Some("unbound editor secondary ui frame"),
            });
        // If the main window is minimized or skipped this step, ensure live GPU viewport,
        // preview, and thumbnail textures are still blitted once for this step.
        if self.last_gpu_blit_step != self.step_counter {
            self.update_shared_gpu_targets(ctx, blitter, &mut encoder);
            self.last_gpu_blit_step = self.step_counter;
        }

        let Some(raw_input) = self
            .secondary_os_windows
            .get_mut(&id.0)
            .map(|os_win| os_win.winit_state.take_egui_input(ctx.window))
        else {
            return;
        };
        let Some(mut full_output) = self.secondary_ui_frame(id.0, raw_input) else {
            return;
        };
        if let Some(os_win) = self.secondary_os_windows.get_mut(&id.0) {
            os_win.last_ppp = full_output.pixels_per_point;
            os_win.winit_state.handle_platform_output(
                ctx.window,
                std::mem::take(&mut full_output.platform_output),
            );
        }
        self.paint_frame(
            ctx.device,
            ctx.queue,
            encoder,
            ctx.target_view,
            ctx.target_size,
            full_output,
            None,
        );
    }

    fn initial_vsync_override(&self) -> Option<bool> {
        Some(self.effective_editor_vsync())
    }

    fn viewport_routing(&mut self, window: &Window) -> OverlayViewportRouting {
        // Advance the per-step counter unconditionally so secondary OS windows keep blitting live
        // GPU viewport targets even when the main Editor window is minimized or occluded.
        self.step_counter = self.step_counter.wrapping_add(1);
        // Record true engine-step frame timing once per step so Stats FPS is unaffected if
        // `present_with_overlay` skips a redundant AutoNoVsync swapchain blit on macOS Metal.
        self.record_engine_frame_timing(Instant::now());
        self.frame_timing_recorded_this_step = true;
        // Pump shared status & bridge requests BEFORE EditSession::frame() runs so Frame 1 and
        // occluded macOS Metal spaces populate Hierarchy/Project/Inspector without waiting for a
        // visible swapchain present.
        self.sync_from_shared_and_bridge(false);

        let ppp = self.effective_pixels_per_point(window);
        let sz = window.inner_size();
        self.compute_viewport_routing(ppp, (sz.width, sz.height))
    }

    fn render(&mut self, ctx: &OverlayRenderContext<'_>, blitter: &mut dyn ViewportBlitter) {
        let ui_start = Instant::now();
        self.state.native_render_stats = ctx.render_stats;
        self.state.native_game_stats = ctx.game_render_stats;
        self.state.cursor_locked = ctx.cursor_locked;
        // Post-frame sync: record frame timing only if `viewport_routing` did not already record
        // this step, and drain responses from the frame that just ran without re-dispatching
        // periodic bridge requests if `viewport_routing` already ran.
        let record_timing = !std::mem::take(&mut self.frame_timing_recorded_this_step);
        self.sync_shared_and_responses_inner(record_timing, false);
        if !self.pre_frame_dispatched {
            self.dispatch_bridge_requests();
        }
        self.pre_frame_dispatched = false;

        if self.state.theme_dirty {
            self.state.theme.apply_to_egui(&self.ctx);
            self.state.theme_dirty = false;
            self.play_ui_cache_dirty = true;
        }

        // 1. Blit separate Scene View, Game View, Asset Preview, and Project Browser Thumbnail
        //    GPU textures into persistent shared egui_wgpu targets (shared across main + secondary
        //    OS windows with zero texture duplication).
        let ppp = self.effective_pixels_per_point(ctx.window);
        let mut encoder = ctx
            .device
            .create_command_encoder(&wgpu::CommandEncoderDescriptor {
                label: Some("unbound editor ui frame"),
            });
        self.update_shared_gpu_targets(ctx, blitter, &mut encoder);
        self.last_gpu_blit_step = self.step_counter;

        // 2. Run immediate-mode egui pass, or reuse the cached Play Mode tessellation when idle
        //    so uncapped Play Mode avoids ~0.8 ms/frame of redundant egui layout + buffer uploads
        //    while still blitting and presenting the live Game View texture every frame.
        //    When secondary OS windows are open, the shared `egui_wgpu::Renderer` vertex/index
        //    buffers are updated per window, so skip the single-window tessellation cache.
        let Some(ws) = self.winit_state.as_mut() else {
            return;
        };
        let raw_input = ws.take_egui_input(ctx.window);
        let cache_key = self.build_play_ui_cache_key(ctx.target_size, ppp);
        let has_secondary_windows =
            self.layout.has_secondary_windows() || !self.secondary_os_windows.is_empty();
        let has_active_modal_or_overlay = has_secondary_windows
            || self.prewarm_modal.should_display()
            || !self.state.custom_windows.is_empty()
            || self.state.build_job.is_some()
            || self.state.status_bg_progress.active
            || self.state.status_progress_popup_open
            || !self.state.pending_open_tabs.is_empty()
            || self.state.pending_layout_preset.is_some()
            || self.state.pending_load_custom_layout.is_some()
            || self.state.pending_save_custom_layout.is_some()
            || self.state.pending_delete_custom_layout.is_some()
            || self.state.pending_save_layout
            || self.state.pending_reset_layout
            || self.state.pending_dock_all_windows
            || self.state.pending_quit_confirm
            || self.state.pending_quit_save_remaining > 0
            || self.state.quick_search_open
            || self.state.add_component_open
            || self.state.object_picker.is_some()
            || self.state.pending_children_confirm.is_some()
            || self.state.pending_prefab_stage_exit.is_some()
            || self.state.save_scene_as_modal.is_some()
            || self.state.open_scene_modal_open
            || self.state.save_layout_modal.is_some()
            || self.state.project_create_modal.is_some();
        let has_active_drag = self.state.viewport_pointer_dragging
            || self.state.active_live_drag.is_some()
            || self.rmb_held;
        let profiler_visible = self.layout.is_tab_visible(&EditorTab::Profiler);
        let reuse_cached = self.play_ui_cache.as_ref().is_some_and(|cache| {
            can_reuse_play_ui_cache(
                self.state.status.is_playing,
                !raw_input.events.is_empty(),
                self.play_ui_cache_dirty,
                cache.egui_requested_repaint,
                has_active_modal_or_overlay,
                has_active_drag,
                profiler_visible,
                cache.key == cache_key,
                ui_start.saturating_duration_since(cache.built_at),
            )
        });
        if reuse_cached {
            self.paint_cached_frame(ctx.queue, encoder, ctx.target_view);
        } else {
            let had_input_events = !raw_input.events.is_empty();
            let mut full_output = self.ui_frame(raw_input);
            if let Some(ws) = self.winit_state.as_mut() {
                ws.handle_platform_output(
                    ctx.window,
                    std::mem::take(&mut full_output.platform_output),
                );
            }
            let egui_requested_repaint = full_output
                .viewport_output
                .values()
                .any(|v| v.repaint_delay < PLAY_UI_CACHE_MAX_AGE);
            let post_key = self.build_play_ui_cache_key(ctx.target_size, ppp);
            let can_cache = can_populate_play_ui_cache(
                self.state.status.is_playing,
                had_input_events,
                has_active_modal_or_overlay,
                has_active_drag,
                profiler_visible,
                post_key == cache_key,
                !full_output.textures_delta.free.is_empty(),
            );
            let cache_out = if can_cache {
                Some((post_key, ui_start, egui_requested_repaint))
            } else {
                self.play_ui_cache = None;
                None
            };
            self.paint_frame(
                ctx.device,
                ctx.queue,
                encoder,
                ctx.target_view,
                ctx.target_size,
                full_output,
                cache_out,
            );
            self.play_ui_cache_dirty = false;
        }

        let ui_ms = ui_start.elapsed().as_secs_f32() * 1000.0;
        self.state.ui_ms_smoothed = self.state.ui_ms_smoothed * 0.9 + ui_ms * 0.1;
    }

    fn render_headless_frame(
        &mut self,
        ctx: &HeadlessOverlayRenderContext<'_>,
        blitter: &mut dyn ViewportBlitter,
    ) {
        if self.renderer.is_none() {
            self.renderer = Some(Self::renderer(ctx.device, ctx.target_format));
        }
        if self.state.theme_dirty {
            self.state.theme.apply_to_egui(&self.ctx);
            self.state.theme_dirty = false;
        }
        // In headless frame-stepped mode, frames run in milliseconds so expire the wall-clock
        // custom-window poll throttle whenever custom windows exist.
        if (self.bridge.has_custom_windows() || !self.state.custom_windows.is_empty())
            && !self.custom_windows_in_flight
        {
            self.state.last_custom_window_poll = Instant::now() - Duration::from_secs(1);
        }
        self.sync_shared_and_responses(true);
        self.dispatch_bridge_requests();

        let mut encoder = ctx
            .device
            .create_command_encoder(&wgpu::CommandEncoderDescriptor {
                label: Some("unbound editor headless ui frame"),
            });
        self.update_shared_gpu_targets_inner(
            ctx.device,
            1.0,
            ctx.target_size,
            ctx.has_scene_frame,
            ctx.scene_frame_size,
            ctx.has_game_frame,
            ctx.game_frame_size,
            blitter,
            &mut encoder,
        );
        self.last_gpu_blit_step = self.step_counter;

        let raw_input = egui::RawInput {
            screen_rect: Some(egui::Rect::from_min_size(
                egui::Pos2::ZERO,
                egui::vec2(ctx.target_size.0 as f32, ctx.target_size.1 as f32),
            )),
            ..Default::default()
        };
        let full_output = self.ui_frame(raw_input);
        self.paint_frame(
            ctx.device,
            ctx.queue,
            encoder,
            ctx.target_view,
            ctx.target_size,
            full_output,
            None,
        );
    }

    fn on_resize(&mut self, _width: u32, _height: u32) {
        self.play_ui_cache_dirty = true;
    }

    fn shutdown(&mut self) {
        self.play_ui_cache = None;
        self.secondary_os_windows.clear();
        self.pending_secondary_opens.clear();
        self.window_wants_kb.clear();
        self.prewarm_modal.cancel_if_active();
        if self.state.reopen_launcher_requested {
            self.reopen_launcher_flag.store(true, Ordering::SeqCst);
        }
        if self.persist_layout {
            let _ = self.layout.save_to_disk();
        }
        if let Some(renderer) = self.renderer.as_mut() {
            for (_, (target, _)) in self.custom_gui_textures.drain() {
                renderer.free_texture(&target.egui_id);
            }
        } else {
            self.custom_gui_textures.clear();
        }
        self.scene_viewport_target = None;
        self.game_viewport_target = None;
        self.asset_preview_target = None;
        self.state.custom_gui_texture_ids.clear();
        self.state.project_thumbnails.release_gpu();
        self.renderer = None;
        self.winit_state = None;
    }
}

impl EditorApp {
    pub(crate) fn secondary_viewport_id(sec_id: u64) -> egui::ViewportId {
        egui::ViewportId::from_hash_of(("unbound_secondary_window", sec_id))
    }

    fn has_unsaved_changes(&self) -> bool {
        self.state.scenes.iter().any(|s| s.is_dirty)
            || (self.state.status.prefab_stage_dirty && !self.state.status.prefab_stage_read_only)
    }

    fn update_shared_gpu_targets(
        &mut self,
        ctx: &OverlayRenderContext<'_>,
        blitter: &mut dyn ViewportBlitter,
        encoder: &mut wgpu::CommandEncoder,
    ) {
        let fallback_ppp = self.effective_pixels_per_point(ctx.window);
        self.update_shared_gpu_targets_inner(
            ctx.device,
            fallback_ppp,
            ctx.target_size,
            ctx.has_scene_frame,
            ctx.scene_frame_size,
            ctx.has_game_frame,
            ctx.game_frame_size,
            blitter,
            encoder,
        );
    }

    #[allow(clippy::too_many_arguments)]
    fn update_shared_gpu_targets_inner(
        &mut self,
        device: &wgpu::Device,
        fallback_ppp: f32,
        target_size: (u32, u32),
        has_scene_frame: bool,
        scene_frame_size: (u32, u32),
        has_game_frame: bool,
        game_frame_size: (u32, u32),
        blitter: &mut dyn ViewportBlitter,
        encoder: &mut wgpu::CommandEncoder,
    ) {
        let scene_ppp = if self.scene_viewport_ppp.is_finite() && self.scene_viewport_ppp > 0.0 {
            self.scene_viewport_ppp
        } else {
            fallback_ppp
        };
        let game_ppp = if self.game_viewport_ppp.is_finite() && self.game_viewport_ppp > 0.0 {
            self.game_viewport_ppp
        } else {
            fallback_ppp
        };
        let scene_visible = self.layout.is_tab_visible(&EditorTab::Scene);
        let game_visible = self.layout.is_tab_visible(&EditorTab::Game);
        let scene_desired = self
            .state
            .scene_viewport_rect
            .map(|r| compute_viewport_routing_rect(r, scene_ppp).1)
            .unwrap_or_else(|| {
                if scene_frame_size.0 >= 64 && scene_frame_size.1 >= 64 {
                    scene_frame_size
                } else {
                    (target_size.0.max(64), target_size.1.max(64))
                }
            });
        let game_desired = self
            .state
            .game_viewport_rect
            .map(|r| self.game_viewport_size_px(r, game_ppp))
            .unwrap_or_else(|| {
                if game_frame_size.0 >= 64 && game_frame_size.1 >= 64 {
                    game_frame_size
                } else {
                    (target_size.0.max(64), target_size.1.max(64))
                }
            });

        if let Some(renderer) = self.renderer.as_mut() {
            if has_scene_frame
                && (scene_visible || self.scene_viewport_target.is_none())
                && let Some((vp_view, vp_size, vp_fmt, egui_id)) =
                    Self::ensure_named_viewport_target(
                        renderer,
                        &mut self.scene_viewport_target,
                        "unbound editor scene viewport target",
                        device,
                        scene_desired,
                    )
                && blitter.blit_scene_frame(encoder, vp_view, vp_size, vp_fmt)
            {
                self.state.scene_viewport_texture_id = Some(egui_id);
                self.state.scene_viewport_texture_size = vp_size;
                self.state.viewport_texture_id = Some(egui_id);
                self.state.viewport_texture_size = vp_size;
            }
            if has_game_frame
                && (game_visible || self.game_viewport_target.is_none())
                && let Some((vp_view, vp_size, vp_fmt, egui_id)) =
                    Self::ensure_named_viewport_target(
                        renderer,
                        &mut self.game_viewport_target,
                        "unbound editor game viewport target",
                        device,
                        game_desired,
                    )
                && blitter.blit_game_frame(encoder, vp_view, vp_size, vp_fmt)
            {
                self.state.game_viewport_texture_id = Some(egui_id);
                self.state.game_viewport_texture_size = vp_size;
            }

            // Blit live native GPU Asset Preview directly into persistent egui_wgpu texture
            // (zero CPU readback, zero JSON), only while that asset is actively selected.
            let inspector_visible = self.layout.is_tab_visible(&EditorTab::Inspector);
            let pv_handle = self.state.asset_preview.info.texture_handle;
            let preview_asset_selected = !self.state.asset_preview.asset_path.is_empty()
                && self.state.selected_asset_path.as_deref()
                    == Some(self.state.asset_preview.asset_path.as_str());
            if inspector_visible
                && self.state.asset_preview.expanded
                && preview_asset_selected
                && pv_handle != 0
            {
                let pv_desired = (
                    self.state
                        .asset_preview
                        .last_requested_size
                        .0
                        .clamp(64, 1024),
                    self.state
                        .asset_preview
                        .last_requested_size
                        .1
                        .clamp(64, 1024),
                );
                if let Some((pv_view, pv_size, pv_fmt, egui_id)) =
                    Self::ensure_named_viewport_target(
                        renderer,
                        &mut self.asset_preview_target,
                        "unbound editor asset preview target",
                        device,
                        pv_desired,
                    )
                    && blitter
                        .blit_preview_texture(
                            encoder,
                            pv_view,
                            pv_size,
                            pv_fmt,
                            pv_handle,
                            self.state.asset_preview.channel_mask,
                            self.state.asset_preview.mip_level,
                        )
                        .is_some()
                {
                    self.state.asset_preview.egui_texture_id = Some(egui_id);
                }
            }

            // Blit any newly rendered Project Browser GPU thumbnails into cached egui_wgpu slots.
            self.state.project_frame_counter = self.frame_counter;
            self.state.project_thumbnails.process_pending_blits(
                device,
                renderer,
                encoder,
                blitter,
                self.frame_counter,
            );

            // Blit native GPU textures referenced by visible CustomWindow and CustomInspector
            // streams (zero CPU pixel readback, zero JSON).
            let mut active_tex_reqs: Vec<(imgui_stream::CustomGuiTextureKey, (u32, u32))> =
                Vec::new();
            let mut collect_stream_textures = |commands: &[crate::imgui_stream::GuiCmd]| {
                for cmd in commands {
                    if let Some(tex) = cmd.texture.as_ref()
                        && tex.handle != 0
                    {
                        let key = tex.key();
                        if !active_tex_reqs.iter().any(|(k, _)| *k == key) {
                            let desired = (tex.width.clamp(16, 1024), tex.height.clamp(16, 1024));
                            active_tex_reqs.push((key, desired));
                            if active_tex_reqs.len() >= 128 {
                                break;
                            }
                        }
                    }
                }
            };
            for win in &self.state.custom_windows {
                if !self.layout.is_custom_window_visible(&win.window_id) {
                    continue;
                }
                collect_stream_textures(&win.stream.commands);
            }
            for stream in self.state.inspected_custom_gui.values() {
                if stream.has_custom_editor {
                    collect_stream_textures(&stream.commands);
                }
            }
            if let Some((_, stream)) = self.state.inspected_asset_custom_gui.as_ref()
                && stream.has_custom_editor
            {
                collect_stream_textures(&stream.commands);
            }
            for (key, desired) in &active_tex_reqs {
                let (handle, channel_mask, mip_level) = *key;
                let Some(tex_gen) = blitter.published_texture_generation(handle) else {
                    continue;
                };
                if let Some((target, cached_gen)) = self.custom_gui_textures.get(key)
                    && *cached_gen == tex_gen
                    && target.size == *desired
                {
                    self.state
                        .custom_gui_texture_ids
                        .insert(*key, target.egui_id);
                    continue;
                }
                let mut slot = self.custom_gui_textures.remove(key).map(|(t, _)| t);
                if let Some((view, sz, fmt, egui_id)) = Self::ensure_named_viewport_target(
                    renderer,
                    &mut slot,
                    "unbound editor custom gui texture",
                    device,
                    *desired,
                ) && blitter
                    .blit_published_texture(
                        encoder,
                        view,
                        sz,
                        fmt,
                        handle,
                        channel_mask,
                        u32::from(mip_level),
                    )
                    .is_some()
                {
                    self.state.custom_gui_texture_ids.insert(*key, egui_id);
                    if let Some(slot) = slot {
                        self.custom_gui_textures.insert(*key, (slot, tex_gen));
                    }
                } else if let Some(slot) = slot {
                    renderer.free_texture(&slot.egui_id);
                }
            }
            if self.custom_gui_textures.len() > 192
                || (active_tex_reqs.is_empty() && !self.custom_gui_textures.is_empty())
            {
                let stale_keys: Vec<imgui_stream::CustomGuiTextureKey> = self
                    .custom_gui_textures
                    .keys()
                    .copied()
                    .filter(|k| !active_tex_reqs.iter().any(|(ak, _)| ak == k))
                    .collect();
                for stale in stale_keys {
                    if let Some((target, _)) = self.custom_gui_textures.remove(&stale) {
                        renderer.free_texture(&target.egui_id);
                    }
                    self.state.custom_gui_texture_ids.remove(&stale);
                }
            }
        }
    }

    fn focused_window_wants_kb(&self) -> bool {
        if let Some((&sec_id, _)) = self
            .secondary_os_windows
            .iter()
            .find(|(_, win)| win.focused)
        {
            return self
                .window_wants_kb
                .get(&Some(sec_id))
                .copied()
                .unwrap_or(false);
        }
        if self.main_window_focused {
            return self
                .window_wants_kb
                .get(&None)
                .copied()
                .unwrap_or_else(|| self.ctx.egui_wants_keyboard_input());
        }
        self.window_wants_kb.values().any(|&v| v) || self.ctx.egui_wants_keyboard_input()
    }

    fn game_viewport_size_px(&self, rect: egui::Rect, ppp: f32) -> (u32, u32) {
        self.state
            .active_game_fixed_resolution()
            .unwrap_or_else(|| compute_viewport_routing_rect(rect, ppp).1)
    }

    /// Effective swapchain VSync for the Editor window:
    /// - During active (unpaused) Play Mode, honors the Game View `VSync` toggle (default OFF,
    ///   matching Unity 6000.0 Editor so Game View shows uncapped profiling FPS independent of
    ///   `QualitySettings.vSyncCount`).
    /// - During Edit Mode or paused Play Mode, keeps VSync ON so the idle Editor GUI does not
    ///   spin the GPU at uncapped frame rates.
    pub(crate) fn effective_editor_vsync(&self) -> bool {
        if self.state.status.is_playing && !self.state.status.is_paused {
            self.state.game_vsync
        } else {
            true
        }
    }

    pub(crate) fn compute_viewport_routing(
        &self,
        ppp: f32,
        window_size: (u32, u32),
    ) -> OverlayViewportRouting {
        let modal_blocking = self.state.quick_search_open
            || self.state.add_component_open
            || self.state.object_picker.is_some()
            || self.state.save_scene_as_modal.is_some()
            || self.state.open_scene_modal_open
            || self.state.save_layout_modal.is_some()
            || self.state.pending_quit_confirm
            || self.prewarm_modal.should_display();

        let scene_dragging = self.state.active_viewport_kind == ActiveViewportKind::Scene
            && self.state.viewport_pointer_dragging;
        let game_dragging = self.state.active_viewport_kind == ActiveViewportKind::Game
            && self.state.viewport_pointer_dragging;
        let scene_pointer_active =
            scene_dragging || (!game_dragging && self.state.scene_viewport_hovered);
        let game_pointer_active =
            game_dragging || (!scene_dragging && self.state.game_viewport_hovered);

        // During Play Mode (and Paused Play Mode), hovering/dragging or focusing the Scene View
        // (while Game View is neither cursor-locked nor actively interacted with) routes input to
        // Scene View navigation/picking/gizmos without leaking into the running Game.
        let scene_owns_play_input = self.state.status.is_playing
            && !self.state.cursor_locked
            && !modal_blocking
            && self.state.scene_viewport_rect.is_some()
            && (scene_pointer_active
                || (self.state.scene_viewport_focused && !game_pointer_active));

        let scene_ppp = if self.scene_viewport_window.is_some()
            && self.scene_viewport_ppp.is_finite()
            && self.scene_viewport_ppp > 0.0
        {
            self.scene_viewport_ppp
        } else {
            ppp
        };
        let game_ppp = if self.game_viewport_window.is_some()
            && self.game_viewport_ppp.is_finite()
            && self.game_viewport_ppp > 0.0
        {
            self.game_viewport_ppp
        } else {
            ppp
        };

        let (pointer_rect, pointer_ppp, pointer_window) = if self.state.status.is_playing {
            if scene_owns_play_input {
                (
                    self.state.scene_viewport_rect,
                    scene_ppp,
                    self.scene_viewport_window,
                )
            } else if self.state.game_viewport_rect.is_some() {
                (
                    self.state.game_viewport_rect,
                    game_ppp,
                    self.game_viewport_window,
                )
            } else {
                (
                    self.state.scene_viewport_rect,
                    scene_ppp,
                    self.scene_viewport_window,
                )
            }
        } else {
            match self.state.active_viewport_kind {
                ActiveViewportKind::Scene => (
                    self.state.scene_viewport_rect,
                    scene_ppp,
                    self.scene_viewport_window,
                ),
                ActiveViewportKind::Game => (
                    self.state.game_viewport_rect,
                    game_ppp,
                    self.game_viewport_window,
                ),
            }
        };
        // Keep the running Game's screen resolution anchored to the Game viewport when visible so
        // hovering a side-by-side Scene View never resizes the playing game.
        let (size_rect, size_ppp) = if self.state.status.is_playing {
            if self.state.game_viewport_rect.is_some() {
                (self.state.game_viewport_rect, game_ppp)
            } else {
                (self.state.scene_viewport_rect, scene_ppp)
            }
        } else {
            (pointer_rect, pointer_ppp)
        };

        let vp_rect_px = pointer_rect.map(|r| compute_viewport_routing_rect(r, pointer_ppp).0);
        let game_size_is_primary = self.state.status.is_playing
            || self.state.active_viewport_kind == ActiveViewportKind::Game;
        let vp_size_px = if game_size_is_primary && self.state.game_viewport_rect.is_some() {
            let r = self.state.game_viewport_rect.expect("checked above");
            self.game_viewport_size_px(r, game_ppp)
        } else if let Some(r) = size_rect {
            compute_viewport_routing_rect(r, size_ppp).1
        } else {
            (window_size.0.max(64), window_size.1.max(64))
        };

        let pointer_in_vp = if self.state.status.is_playing {
            if scene_owns_play_input {
                scene_pointer_active
            } else {
                self.state.cursor_locked || game_pointer_active
            }
        } else {
            match self.state.active_viewport_kind {
                ActiveViewportKind::Scene => {
                    self.state.scene_viewport_hovered || self.state.viewport_pointer_dragging
                }
                ActiveViewportKind::Game => {
                    self.state.game_viewport_hovered || self.state.viewport_pointer_dragging
                }
            }
        };

        let wants_kb = self.focused_window_wants_kb();
        let pass_kb = !wants_kb
            && !modal_blocking
            && (self.state.status.is_playing
                || self.rmb_held
                || self.state.scene_viewport_hovered
                || self.state.scene_viewport_focused
                || self.state.game_viewport_focused);

        OverlayViewportRouting {
            viewport_rect_px: vp_rect_px,
            viewport_size_px: vp_size_px,
            viewport_window: pointer_window.map(SecondaryWindowId),
            pass_pointer_to_engine: pointer_in_vp && !modal_blocking,
            pass_keyboard_to_engine: pass_kb,
            pass_scroll_to_engine: pointer_in_vp && !modal_blocking,
            scene_view_input: scene_owns_play_input,
            quit_requested: self.state.quit_requested,
            vsync_override: Some(self.effective_editor_vsync()),
        }
    }

    fn renderer(device: &wgpu::Device, surface_format: wgpu::TextureFormat) -> egui_wgpu::Renderer {
        egui_wgpu::Renderer::new(
            device,
            surface_format,
            egui_wgpu::RendererOptions {
                msaa_samples: 1,
                depth_stencil_format: None,
                dithering: false,
                predictable_texture_filtering: false,
            },
        )
    }

    fn ui_frame(&mut self, raw_input: egui::RawInput) -> egui::FullOutput {
        // Snapshot the previous frame's live viewport geometry and hover state before clearing
        // main-owned viewport fields for this UI pass, so shortcut routing knows which viewport
        // the pointer is over without clobbering a Scene or Game viewport hosted in a secondary OS window.
        let prev_scene_rect_visible = self.state.scene_viewport_rect.is_some();
        let prev_scene_hovered = self.state.scene_viewport_hovered;
        let prev_game_hovered = self.state.game_viewport_hovered;

        let scene_in_main = self.layout.find_tab_window(&EditorTab::Scene) == Some(None);
        let game_in_main = self.layout.find_tab_window(&EditorTab::Game) == Some(None);
        if self.scene_viewport_window.is_none() || !self.layout.is_tab_visible(&EditorTab::Scene) {
            self.state.scene_viewport_rect = None;
            self.state.scene_viewport_hovered = false;
            if !self.layout.is_tab_visible(&EditorTab::Scene) {
                self.scene_viewport_window = None;
            }
        }
        if self.game_viewport_window.is_none() || !self.layout.is_tab_visible(&EditorTab::Game) {
            self.state.game_viewport_rect = None;
            self.state.game_viewport_hovered = false;
            if !self.layout.is_tab_visible(&EditorTab::Game) {
                self.game_viewport_window = None;
            }
        }

        let help_modal_open = self.ctx.data(|d| {
            d.get_temp::<bool>(egui::Id::NULL.with("unbound_help_shortcuts_modal"))
                .unwrap_or(false)
                || d.get_temp::<bool>(egui::Id::NULL.with("unbound_help_about_modal"))
                    .unwrap_or(false)
        });
        let had_modal_or_drag_before_ui = help_modal_open
            || self.prewarm_modal.should_display()
            || self.state.quick_search_open
            || self.state.add_component_open
            || self.state.object_picker.is_some()
            || self.state.pending_children_confirm.is_some()
            || self.state.pending_prefab_stage_exit.is_some()
            || self.state.pending_quit_confirm
            || self.state.save_scene_as_modal.is_some()
            || self.state.open_scene_modal_open
            || self.state.save_layout_modal.is_some()
            || self.state.status_progress_popup_open
            || self.state.project_create_modal.is_some()
            || self.state.hierarchy_rename.is_some()
            || self.state.hierarchy_drag_id.is_some()
            || self.state.project_drag_asset.is_some();

        let mut shortcut_actions = std::mem::take(&mut self.shortcut_actions_scratch);
        shortcut_actions.clear();
        let mut closed_custom_windows = Vec::new();
        let mut tabs_to_close = Vec::new();
        let mut tab_to_maximize = None;
        let mut dock_action = None;
        let mut unused_secondary_open = Vec::new();
        let mut main_wants_kb = false;
        let full_output = self.ctx.run_ui(raw_input, |ui| {
            let egui_ctx = ui.ctx().clone();
            // Keep all active secondary OS viewports alive in the shared `egui::Context` so their
            // widget state, scroll offsets, and hover/focus memory persist across main passes.
            for sec in &self.layout.secondary_windows {
                let vp_id = Self::secondary_viewport_id(sec.id);
                egui_ctx.show_viewport_deferred(vp_id, egui::ViewportBuilder::default(), |_, _| {});
            }
            let hier_focused = matches!(self.layout.hovered_tab, Some(EditorTab::Hierarchy));
            let scene_dragging = self.state.active_viewport_kind == ActiveViewportKind::Scene
                && self.state.viewport_pointer_dragging;
            let game_dragging = self.state.active_viewport_kind == ActiveViewportKind::Game
                && self.state.viewport_pointer_dragging;
            let scene_pointer_active = scene_dragging || (!game_dragging && prev_scene_hovered);
            let game_pointer_active = game_dragging || (!scene_dragging && prev_game_hovered);
            let scene_owns_play_shortcuts = self.state.status.is_playing
                && !self.state.cursor_locked
                && prev_scene_rect_visible
                && (scene_pointer_active
                    || (self.state.scene_viewport_focused && !game_pointer_active));
            let game_owns_input = self.state.status.is_playing
                && !scene_owns_play_shortcuts
                && (self.state.game_viewport_focused
                    || game_pointer_active
                    || self.state.active_viewport_kind == ActiveViewportKind::Game);
            if self.state.is_capturing_shortcut()
                && !self.layout.is_tab_visible(&EditorTab::ShortcutsManager)
            {
                self.state.shortcuts_ui.capturing = None;
            }
            if !self.prewarm_modal.should_display() && !self.state.is_capturing_shortcut() {
                self.state.shortcuts_compiled.collect_into(
                    &egui_ctx,
                    self.rmb_held,
                    hier_focused,
                    game_owns_input,
                    &mut shortcut_actions,
                );
            }

            panels::chrome::show_menu_bar(ui, &mut self.state, &mut self.layout, &self.bridge);
            panels::chrome::show_toolbar(ui, &mut self.state, &mut self.layout, &self.bridge);
            panels::chrome::show_status_bar(ui, &mut self.state, &mut self.layout);

            let dock_style = self.state.theme.dock_style(ui.style());
            let main_can_pop_out = self.layout.maximized_tab.is_none()
                && self.layout.dock_state.iter_all_tabs().count() > 1;
            egui::CentralPanel::default()
                .frame(egui::Frame::NONE.fill(self.state.theme.bg))
                .show(ui, |ui| {
                    let mut hovered_tab = None;
                    {
                        self.dock_targets.clear();
                        self.dock_targets
                            .extend(self.layout.dock_state.iter_leaves().filter_map(
                                |(path, leaf)| {
                                    leaf.tabs.get(leaf.active.0).map(|t| {
                                        (t.clone(), leaf.tabs.len(), path.surface.is_main())
                                    })
                                },
                            ));
                        let draggable = !self.lock_tabs;
                        let mut viewer = EditorTabViewer {
                            dock_action: &mut dock_action,
                            dock_targets: &self.dock_targets,
                            lock_tabs: &mut self.lock_tabs,
                            maximized: self.layout.maximized_tab.is_some(),
                            state: &mut self.state,
                            bridge: &self.bridge,
                            hovered_tab: &mut hovered_tab,
                            closed_custom_windows: &mut closed_custom_windows,
                            tabs_to_close: &mut tabs_to_close,
                            tab_to_maximize: &mut tab_to_maximize,
                            secondary_window_id: None,
                            can_pop_out: main_can_pop_out,
                            secondary_tab_count: 0,
                            pending_secondary_open_tabs: &mut unused_secondary_open,
                        };
                        DockArea::new(&mut self.layout.dock_state)
                            .style(dock_style)
                            .draggable_tabs(draggable)
                            .show_close_buttons(false)
                            .show_leaf_close_all_buttons(false)
                            .show_leaf_collapse_buttons(false)
                            .show_inside(ui, &mut viewer);
                    }
                    if hovered_tab.is_some() {
                        self.layout.hovered_tab = hovered_tab;
                        self.layout.hovered_window = None;
                    }
                });

            panels::property_drawers::show_object_picker_modal(
                &egui_ctx,
                &mut self.state,
                &self.bridge,
            );
            panels::search::show_modal(&egui_ctx, &mut self.state, &self.bridge);
            show_prefab_unsaved_exit_modal(&egui_ctx, &mut self.state, &self.bridge);
            show_quit_unsaved_confirm_modal(&egui_ctx, &mut self.state, &self.bridge);
            show_save_scene_as_modal(&egui_ctx, &mut self.state, &self.bridge);
            show_open_scene_modal(&egui_ctx, &mut self.state, &self.bridge);
            show_save_layout_modal(&egui_ctx, &mut self.state);
            show_background_tasks_popup(&egui_ctx, &mut self.state);
            self.prewarm_modal.show_modal(&egui_ctx, &self.state.theme);
            let pointer_down = egui_ctx.input(|i| i.pointer.any_down());
            panels::property_drawers::finish_live_drag_if_pointer_up(
                &mut self.state.active_live_drag,
                pointer_down,
                &self.bridge,
            );
            main_wants_kb = egui_ctx.egui_wants_keyboard_input();
        });

        self.window_wants_kb.insert(None, main_wants_kb);
        if scene_in_main && self.state.scene_viewport_rect.is_some() {
            self.scene_viewport_window = None;
            self.scene_viewport_ppp = full_output.pixels_per_point;
        }
        if game_in_main && self.state.game_viewport_rect.is_some() {
            self.game_viewport_window = None;
            self.game_viewport_ppp = full_output.pixels_per_point;
        }

        if let Some(action) = dock_action {
            self.layout.rearrange(action);
        }
        for tab in tabs_to_close {
            if let EditorTab::CustomWindow { window_id, .. } = &tab {
                closed_custom_windows.push(window_id.clone());
            }
            self.layout.close_tab(&tab);
        }
        if let Some(tab) = tab_to_maximize {
            self.layout.toggle_maximize_tab(tab);
        }

        // If only one viewport tab is currently visible across all windows, route to it automatically.
        match (
            self.state.scene_viewport_rect.is_some(),
            self.state.game_viewport_rect.is_some(),
        ) {
            (true, false) => self.state.active_viewport_kind = ActiveViewportKind::Scene,
            (false, true) => self.state.active_viewport_kind = ActiveViewportKind::Game,
            _ => {}
        }

        for wid in closed_custom_windows {
            if let Some(inst_id) = parse_instance_id_from_handle(&wid) {
                self.bridge.send_command(
                    NativeGuiCommand::CustomWindowClose {
                        window_id: wid.clone(),
                        instance_id: inst_id,
                    },
                    "Close EditorWindow",
                    RefreshFlags::NONE,
                );
            }
            self.state.custom_windows.retain(|w| w.window_id != wid);
        }

        self.execute_shortcuts(&shortcut_actions, had_modal_or_drag_before_ui);
        shortcut_actions.clear();
        self.shortcut_actions_scratch = shortcut_actions;
        self.apply_pending_layout_actions();

        full_output
    }

    /// Runs the immediate-mode `egui` pass for a popped-out secondary native OS window (`sec_id`),
    /// sharing `self.ctx`, `self.state`, `self.bridge`, and all GPU textures with the main window.
    pub(crate) fn secondary_ui_frame(
        &mut self,
        sec_id: u64,
        raw_input: egui::RawInput,
    ) -> Option<egui::FullOutput> {
        let sec_exists = self.layout.secondary_window(sec_id).is_some();
        if !sec_exists {
            return None;
        }
        let prev_scene_rect_visible = self.state.scene_viewport_rect.is_some();
        let prev_scene_hovered = self.state.scene_viewport_hovered;
        let prev_game_hovered = self.state.game_viewport_hovered;

        let scene_in_this = self.layout.find_tab_window(&EditorTab::Scene) == Some(Some(sec_id));
        let game_in_this = self.layout.find_tab_window(&EditorTab::Game) == Some(Some(sec_id));
        if self.scene_viewport_window == Some(sec_id) {
            self.state.scene_viewport_rect = None;
            self.state.scene_viewport_hovered = false;
        }
        if self.game_viewport_window == Some(sec_id) {
            self.state.game_viewport_rect = None;
            self.state.game_viewport_hovered = false;
        }

        let had_modal_or_drag_before_ui = self.prewarm_modal.should_display()
            || self.state.quick_search_open
            || self.state.add_component_open
            || self.state.object_picker.is_some()
            || self.state.pending_children_confirm.is_some()
            || self.state.pending_prefab_stage_exit.is_some()
            || self.state.pending_quit_confirm
            || self.state.save_scene_as_modal.is_some()
            || self.state.open_scene_modal_open
            || self.state.save_layout_modal.is_some()
            || self.state.project_create_modal.is_some()
            || self.state.hierarchy_rename.is_some()
            || self.state.hierarchy_drag_id.is_some()
            || self.state.project_drag_asset.is_some();

        let mut shortcut_actions = std::mem::take(&mut self.shortcut_actions_scratch);
        shortcut_actions.clear();
        let mut closed_custom_windows = Vec::new();
        let mut tabs_to_close = Vec::new();
        let mut tab_to_maximize = None;
        let mut dock_action = None;
        let mut pending_secondary_open_tabs = Vec::new();
        let mut sec_wants_kb = false;

        let full_output = self.ctx.run_ui(raw_input, |ui| {
            let egui_ctx = ui.ctx().clone();
            let hier_focused = matches!(self.layout.hovered_tab, Some(EditorTab::Hierarchy));
            let scene_dragging = self.state.active_viewport_kind == ActiveViewportKind::Scene
                && self.state.viewport_pointer_dragging;
            let game_dragging = self.state.active_viewport_kind == ActiveViewportKind::Game
                && self.state.viewport_pointer_dragging;
            let scene_pointer_active = scene_dragging || (!game_dragging && prev_scene_hovered);
            let game_pointer_active = game_dragging || (!scene_dragging && prev_game_hovered);
            let scene_owns_play_shortcuts = self.state.status.is_playing
                && !self.state.cursor_locked
                && prev_scene_rect_visible
                && (scene_pointer_active
                    || (self.state.scene_viewport_focused && !game_pointer_active));
            let game_owns_input = self.state.status.is_playing
                && !scene_owns_play_shortcuts
                && (self.state.game_viewport_focused
                    || game_pointer_active
                    || self.state.active_viewport_kind == ActiveViewportKind::Game);
            if self.state.is_capturing_shortcut()
                && !self.layout.is_tab_visible(&EditorTab::ShortcutsManager)
            {
                self.state.shortcuts_ui.capturing = None;
            }
            if !self.prewarm_modal.should_display() && !self.state.is_capturing_shortcut() {
                self.state.shortcuts_compiled.collect_into(
                    &egui_ctx,
                    self.rmb_held,
                    hier_focused,
                    game_owns_input,
                    &mut shortcut_actions,
                );
            }

            let dock_style = self.state.theme.dock_style(ui.style());
            egui::CentralPanel::default()
                .frame(egui::Frame::NONE.fill(self.state.theme.bg))
                .show(ui, |ui| {
                    let mut hovered_tab = None;
                    if let Some(sec) = self
                        .layout
                        .secondary_windows
                        .iter_mut()
                        .find(|w| w.id == sec_id)
                    {
                        let sec_tab_count = sec.tab_count();
                        self.dock_targets.clear();
                        self.dock_targets
                            .extend(sec.dock_state.iter_leaves().filter_map(|(path, leaf)| {
                                leaf.tabs
                                    .get(leaf.active.0)
                                    .map(|t| (t.clone(), leaf.tabs.len(), path.surface.is_main()))
                            }));
                        let draggable = !self.lock_tabs;
                        let mut viewer = EditorTabViewer {
                            dock_action: &mut dock_action,
                            dock_targets: &self.dock_targets,
                            lock_tabs: &mut self.lock_tabs,
                            maximized: false,
                            state: &mut self.state,
                            bridge: &self.bridge,
                            hovered_tab: &mut hovered_tab,
                            closed_custom_windows: &mut closed_custom_windows,
                            tabs_to_close: &mut tabs_to_close,
                            tab_to_maximize: &mut tab_to_maximize,
                            secondary_window_id: Some(sec_id),
                            can_pop_out: sec_tab_count > 1,
                            secondary_tab_count: sec_tab_count,
                            pending_secondary_open_tabs: &mut pending_secondary_open_tabs,
                        };
                        DockArea::new(&mut sec.dock_state)
                            .id(egui::Id::NULL.with(("unbound_secondary_dock", sec_id)))
                            .style(dock_style)
                            .draggable_tabs(draggable)
                            .show_close_buttons(false)
                            .show_leaf_close_all_buttons(false)
                            .show_leaf_collapse_buttons(false)
                            .show_inside(ui, &mut viewer);
                    }
                    if hovered_tab.is_some() {
                        self.layout.hovered_tab = hovered_tab;
                        self.layout.hovered_window = Some(sec_id);
                    }
                });

            let pointer_down = egui_ctx.input(|i| i.pointer.any_down());
            panels::property_drawers::finish_live_drag_if_pointer_up(
                &mut self.state.active_live_drag,
                pointer_down,
                &self.bridge,
            );
            sec_wants_kb = egui_ctx.egui_wants_keyboard_input();
        });

        self.window_wants_kb.insert(Some(sec_id), sec_wants_kb);
        if scene_in_this && self.state.scene_viewport_rect.is_some() {
            self.scene_viewport_window = Some(sec_id);
            self.scene_viewport_ppp = full_output.pixels_per_point;
        }
        if game_in_this && self.state.game_viewport_rect.is_some() {
            self.game_viewport_window = Some(sec_id);
            self.game_viewport_ppp = full_output.pixels_per_point;
        }

        for tab in pending_secondary_open_tabs {
            let _ = self.layout.open_tab_in_secondary(sec_id, tab);
        }
        if let Some(action) = dock_action {
            self.layout.rearrange_secondary(sec_id, action);
        }
        for tab in tabs_to_close {
            if let EditorTab::CustomWindow { window_id, .. } = &tab {
                closed_custom_windows.push(window_id.clone());
            }
            self.layout.close_tab(&tab);
        }
        let _ = tab_to_maximize;

        match (
            self.state.scene_viewport_rect.is_some(),
            self.state.game_viewport_rect.is_some(),
        ) {
            (true, false) => self.state.active_viewport_kind = ActiveViewportKind::Scene,
            (false, true) => self.state.active_viewport_kind = ActiveViewportKind::Game,
            _ => {}
        }

        for wid in closed_custom_windows {
            if let Some(inst_id) = parse_instance_id_from_handle(&wid) {
                self.bridge.send_command(
                    NativeGuiCommand::CustomWindowClose {
                        window_id: wid.clone(),
                        instance_id: inst_id,
                    },
                    "Close EditorWindow",
                    RefreshFlags::NONE,
                );
            }
            self.state.custom_windows.retain(|w| w.window_id != wid);
        }

        self.execute_shortcuts(&shortcut_actions, had_modal_or_drag_before_ui);
        shortcut_actions.clear();
        self.shortcut_actions_scratch = shortcut_actions;
        self.apply_pending_layout_actions();

        Some(full_output)
    }

    fn build_play_ui_cache_key(&self, target_size: (u32, u32), ppp: f32) -> PlayUiCacheKey {
        PlayUiCacheKey {
            target_size,
            ppp_bits: ppp.to_bits(),
            scene_tex_id: self.state.scene_viewport_texture_id,
            scene_tex_size: self.state.scene_viewport_texture_size,
            game_tex_id: self.state.game_viewport_texture_id,
            game_tex_size: self.state.game_viewport_texture_size,
            is_paused: self.state.status.is_paused,
            cursor_locked: self.state.cursor_locked,
            active_viewport_kind: self.state.active_viewport_kind,
            mutation_rev: self.state.last_seen_mutation_rev,
            inspector_rev: self.state.last_seen_inspector_rev,
            asset_rev: self.state.last_seen_asset_rev,
            hierarchy_rev: self.state.last_seen_hierarchy_rev,
            session_generation: self.state.last_seen_generation,
            hierarchy_cache_version: self.state.hierarchy_cache_version,
            assets_cache_version: self.state.assets_cache_version,
            console_last_seq: self.state.console_last_seq,
            console_counts: (
                self.state.console_counts.logs,
                self.state.console_counts.warnings,
                self.state.console_counts.errors,
                self.state.console_counts.exceptions,
            ),
            has_toast: self.state.status_toast.is_some(),
            show_stats: self.state.game_show_stats,
        }
    }

    fn paint_cached_frame(
        &mut self,
        queue: &wgpu::Queue,
        mut encoder: wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
    ) {
        let (Some(renderer), Some(cache)) = (self.renderer.as_mut(), self.play_ui_cache.as_ref())
        else {
            return;
        };
        {
            let clear = self.state.theme.bg;
            let pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("unbound editor egui pass (cached)"),
                color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                    view: target_view,
                    depth_slice: None,
                    resolve_target: None,
                    ops: wgpu::Operations {
                        load: wgpu::LoadOp::Clear(wgpu::Color {
                            r: f64::from(clear.r()) / 255.0,
                            g: f64::from(clear.g()) / 255.0,
                            b: f64::from(clear.b()) / 255.0,
                            a: 1.0,
                        }),
                        store: wgpu::StoreOp::Store,
                    },
                })],
                depth_stencil_attachment: None,
                timestamp_writes: None,
                occlusion_query_set: None,
                multiview_mask: None,
            });
            renderer.render(&mut pass.forget_lifetime(), &cache.tris, &cache.screen_desc);
        }
        queue.submit([encoder.finish()]);
    }

    #[allow(clippy::too_many_arguments)]
    fn paint_frame(
        &mut self,
        device: &wgpu::Device,
        queue: &wgpu::Queue,
        mut encoder: wgpu::CommandEncoder,
        target_view: &wgpu::TextureView,
        target_size: (u32, u32),
        mut full_output: egui::FullOutput,
        cache_out: Option<(PlayUiCacheKey, Instant, bool)>,
    ) {
        let pixels_per_point = full_output.pixels_per_point;
        let tris = self.ctx.tessellate(full_output.shapes, pixels_per_point);

        let screen_desc = egui_wgpu::ScreenDescriptor {
            size_in_pixels: [target_size.0.max(1), target_size.1.max(1)],
            pixels_per_point,
        };

        let Some(renderer) = self.renderer.as_mut() else {
            return;
        };
        for (id, deltas) in &full_output.textures_delta.set {
            for delta in deltas {
                renderer.update_texture(device, queue, *id, delta);
            }
        }
        let extra_cmds = renderer.update_buffers(device, queue, &mut encoder, &tris, &screen_desc);

        {
            let clear = self.state.theme.bg;
            let pass = encoder.begin_render_pass(&wgpu::RenderPassDescriptor {
                label: Some("unbound editor egui pass"),
                color_attachments: &[Some(wgpu::RenderPassColorAttachment {
                    view: target_view,
                    depth_slice: None,
                    resolve_target: None,
                    ops: wgpu::Operations {
                        load: wgpu::LoadOp::Clear(wgpu::Color {
                            r: f64::from(clear.r()) / 255.0,
                            g: f64::from(clear.g()) / 255.0,
                            b: f64::from(clear.b()) / 255.0,
                            a: 1.0,
                        }),
                        store: wgpu::StoreOp::Store,
                    },
                })],
                depth_stencil_attachment: None,
                timestamp_writes: None,
                occlusion_query_set: None,
                multiview_mask: None,
            });
            renderer.render(&mut pass.forget_lifetime(), &tris, &screen_desc);
        }

        let mut submits = extra_cmds;
        submits.push(encoder.finish());
        queue.submit(submits);

        let had_freed_textures = !full_output.textures_delta.free.is_empty();
        for id in &full_output.textures_delta.free {
            renderer.free_texture(id);
        }
        full_output.textures_delta.clear();

        if !had_freed_textures && let Some((key, built_at, egui_requested_repaint)) = cache_out {
            self.play_ui_cache = Some(PlayUiRenderCache {
                key,
                tris,
                screen_desc,
                built_at,
                egui_requested_repaint,
            });
        } else if had_freed_textures {
            self.play_ui_cache = None;
        }
    }
}

#[cfg(test)]
#[path = "visual_test.rs"]
mod visual_test;

#[cfg(test)]
mod game_vsync_tests {
    use super::*;
    use crate::{bridge::EditorBridge, theme::ThemePreset};
    use std::sync::{Arc, atomic::AtomicBool};

    fn make_test_app() -> EditorApp {
        let bridge = EditorBridge::new(Arc::default());
        EditorApp::new(bridge, ThemePreset::Noir, Arc::new(AtomicBool::new(false)))
    }

    #[test]
    fn game_vsync_defaults_off_and_toggles_cleanly_in_play_mode() {
        let mut app = make_test_app();
        // Unity 6000.0 parity: Game View VSync toggle defaults to OFF.
        assert!(!app.state.game_vsync);

        // In Edit Mode (not playing), Editor GUI stays VSync-paced to avoid spinning idle GPU.
        assert!(!app.state.status.is_playing);
        assert!(app.effective_editor_vsync());
        assert_eq!(app.initial_vsync_override(), Some(true));
        let edit_routing = app.compute_viewport_routing(1.0, (1280, 720));
        assert_eq!(edit_routing.vsync_override, Some(true));

        // Entering Play Mode honors Game View VSync (default OFF -> uncapped).
        app.state.status.is_playing = true;
        app.state.status.is_paused = false;
        assert!(!app.effective_editor_vsync());
        let play_routing = app.compute_viewport_routing(1.0, (1280, 720));
        assert_eq!(play_routing.vsync_override, Some(false));

        // Toggling Game View VSync ON switches active Play Mode to VSync ON.
        app.state.game_vsync = true;
        assert!(app.effective_editor_vsync());
        let play_vsync_on = app.compute_viewport_routing(1.0, (1280, 720));
        assert_eq!(play_vsync_on.vsync_override, Some(true));

        // Toggling Game View VSync back OFF restores uncapped Play Mode.
        app.state.game_vsync = false;
        assert_eq!(
            app.compute_viewport_routing(1.0, (1280, 720))
                .vsync_override,
            Some(false)
        );

        // Pausing Play Mode re-enables VSync pacing without altering the user's game_vsync toggle.
        app.state.status.is_paused = true;
        assert_eq!(
            app.compute_viewport_routing(1.0, (1280, 720))
                .vsync_override,
            Some(true)
        );
        assert!(!app.state.game_vsync);
    }

    #[test]
    fn engine_frame_timing_tracks_true_60fps_even_when_metal_skips_overlay_presents() {
        let mut app = make_test_app();
        let t0 = Instant::now();
        app.state.last_frame_instant = t0;
        let step_dt = Duration::from_secs_f64(1.0 / 60.0); // 16.667 ms (60 FPS)

        // Simulate 60 engine steps where `viewport_routing` records every engine step while
        // `present_with_overlay` skips `render()` on 1 out of every 3 steps (as macOS Metal
        // `metal_drawable_busy` can do under AutoNoVsync).
        for i in 1..=60u32 {
            let step_time = t0 + step_dt.mul_f64(f64::from(i));
            app.record_engine_frame_timing(step_time);
            app.frame_timing_recorded_this_step = true;
            if i % 3 != 0 {
                let record_timing = !std::mem::take(&mut app.frame_timing_recorded_this_step);
                assert!(
                    !record_timing,
                    "render() must not double-record frame timing already recorded by viewport_routing()"
                );
            }
        }

        // Stats FPS must report the true ~60.0 FPS (16.67 ms) engine cadence, NOT ~40-41.6 FPS
        // from skipped swapchain presents.
        assert_eq!(app.frame_counter, 60);
        assert!(
            (app.state.frame_ms_smoothed - 16.667).abs() < 0.25,
            "expected ~16.67 ms frame time, got {:.2} ms",
            app.state.frame_ms_smoothed
        );
        assert!(
            (app.state.fps_smoothed - 60.0).abs() < 1.0,
            "expected ~60.0 FPS, got {:.2} FPS",
            app.state.fps_smoothed
        );

        // Control: uncapped 250 FPS engine loop (4.0 ms/step) converges to ~250 FPS even when
        // overlay presents are skipped.
        let t1 = t0 + Duration::from_secs(2);
        app.state.last_frame_instant = t1;
        let fast_dt = Duration::from_millis(4);
        for i in 1..=80u32 {
            app.record_engine_frame_timing(t1 + fast_dt * i);
        }
        assert!(
            app.state.fps_smoothed > 240.0,
            "expected uncapped FPS > 240, got {:.2}",
            app.state.fps_smoothed
        );
    }

    #[test]
    fn headless_editor_defaults_center_tab_to_scene_without_disk_layout() {
        let bridge = EditorBridge::new(Arc::default());
        let app =
            EditorApp::new_headless(bridge, ThemePreset::Noir, Arc::new(AtomicBool::new(false)));
        assert!(!app.persist_layout);
        assert!(app.layout.is_tab_visible(&EditorTab::Scene));
        assert!(!app.layout.is_tab_visible(&EditorTab::Game));
        assert!(!app.layout.is_tab_visible(&EditorTab::AudioMixer));
        assert!(
            app.layout
                .dock_state
                .find_tab(&EditorTab::AudioMixer)
                .is_none()
        );
    }

    #[test]
    fn layout_env_overrides_report_modified_and_disable_persistence() {
        let mut layout = EditorDockLayout::from_preset(crate::layout::LayoutPreset::Default);
        let mut state = EditorState::new(ThemePreset::Noir);
        assert!(!apply_layout_env_overrides(
            &mut layout,
            &mut state,
            None,
            None,
            None
        ));
        assert!(layout.is_tab_visible(&EditorTab::Scene));

        assert!(apply_layout_env_overrides(
            &mut layout,
            &mut state,
            None,
            Some("audio_mixer"),
            None,
        ));
        assert!(layout.is_tab_visible(&EditorTab::AudioMixer));
    }
}

fn apply_layout_env_overrides(
    layout: &mut EditorDockLayout,
    state: &mut EditorState,
    preset_env: Option<&str>,
    open_env: Option<&str>,
    popout_env: Option<&str>,
) -> bool {
    let mut overridden = false;
    if let Some(preset_env) = preset_env {
        let preset = match preset_env.trim().to_ascii_lowercase().as_str() {
            "default" => Some(crate::layout::LayoutPreset::Default),
            "2by3" | "2 by 3" | "two_by_three" => Some(crate::layout::LayoutPreset::TwoByThree),
            "4split" | "4 split" | "four_split" => Some(crate::layout::LayoutPreset::FourSplit),
            "tall" => Some(crate::layout::LayoutPreset::Tall),
            "wide" => Some(crate::layout::LayoutPreset::Wide),
            _ => None,
        };
        if let Some(p) = preset {
            layout.apply_preset(p);
            overridden = true;
        }
    }
    if let Some(open_env) = open_env {
        for raw_name in open_env.split(',') {
            if let Some(tab) = EditorTab::from_env_name(raw_name) {
                if matches!(tab, EditorTab::FrameDebugger) {
                    state.frame_debugger_enabled = true;
                }
                let _ = layout.focus_or_open(tab);
                overridden = true;
            }
        }
    }
    if let Some(popout_env) = popout_env {
        for raw_name in popout_env.split(',') {
            if let Some(tab) = EditorTab::from_env_name(raw_name) {
                let _ = layout.pop_out_tab(&tab, None);
                overridden = true;
            }
        }
    }
    overridden
}

// ── JSON response parsers ────────────────────────────────────────────────────────────────────────

fn parse_vec3(v: &Value, fallback: [f32; 3]) -> [f32; 3] {
    if let Some(obj) = v.as_object() {
        [
            obj.get("x")
                .and_then(|n| n.as_f64())
                .unwrap_or(fallback[0] as f64) as f32,
            obj.get("y")
                .and_then(|n| n.as_f64())
                .unwrap_or(fallback[1] as f64) as f32,
            obj.get("z")
                .and_then(|n| n.as_f64())
                .unwrap_or(fallback[2] as f64) as f32,
        ]
    } else if let Some(arr) = v.as_array()
        && arr.len() >= 3
    {
        [
            arr[0].as_f64().unwrap_or(fallback[0] as f64) as f32,
            arr[1].as_f64().unwrap_or(fallback[1] as f64) as f32,
            arr[2].as_f64().unwrap_or(fallback[2] as f64) as f32,
        ]
    } else {
        fallback
    }
}

pub fn parse_serialized_props(v: &Value) -> Vec<SerializedProp> {
    let Some(arr) = v.get("properties").and_then(|p| p.as_array()) else {
        return Vec::new();
    };
    arr.iter()
        .map(|p| SerializedProp {
            property_path: p
                .get("propertyPath")
                .and_then(|x| x.as_str())
                .unwrap_or("")
                .into(),
            name: p.get("name").and_then(|x| x.as_str()).unwrap_or("").into(),
            property_type: p
                .get("propertyType")
                .and_then(|x| x.as_str())
                .unwrap_or("Generic")
                .into(),
            type_name: p
                .get("typeName")
                .and_then(|x| x.as_str())
                .unwrap_or("")
                .into(),
            is_array: p.get("isArray").and_then(|x| x.as_bool()).unwrap_or(false),
            value: p.get("value").cloned().unwrap_or(Value::Null),
            ..Default::default()
        })
        .collect()
}

pub fn parse_prefab_overrides(go_id: String, v: &Value) -> PrefabOverridesData {
    let mut entries = Vec::new();
    let mut overridden_paths = HashSet::new();
    let prefab_asset_path = v
        .get("prefabAssetPath")
        .and_then(|x| x.as_str())
        .unwrap_or("")
        .to_string();

    if let Some(mods) = v.get("propertyModifications").and_then(|m| m.as_array()) {
        for m in mods {
            let prop_path = m
                .get("propertyPath")
                .and_then(|x| x.as_str())
                .unwrap_or("")
                .to_string();
            overridden_paths.insert(prop_path.clone());
            entries.push(PrefabOverrideEntry {
                target_id: m
                    .get("targetId")
                    .or_else(|| m.get("instanceObjectId"))
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                target_name: m
                    .get("targetName")
                    .or_else(|| m.get("targetType"))
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                property_path: prop_path,
                value: m
                    .get("value")
                    .and_then(|val| {
                        val.as_str()
                            .map(str::to_string)
                            .or_else(|| Some(val.to_string()))
                    })
                    .unwrap_or_default(),
                asset_value: m
                    .get("assetValue")
                    .and_then(|val| val.as_str())
                    .unwrap_or("")
                    .to_string(),
                kind: "Property".into(),
            });
        }
    }
    if let Some(added) = v.get("addedComponents").and_then(|m| m.as_array()) {
        for c in added {
            entries.push(PrefabOverrideEntry {
                target_id: c
                    .get("id")
                    .or_else(|| c.get("componentId"))
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                target_name: c
                    .get("type")
                    .and_then(|x| x.as_str())
                    .unwrap_or("Component")
                    .into(),
                property_path: String::new(),
                value: String::new(),
                asset_value: String::new(),
                kind: "Added Component".into(),
            });
        }
    }
    if let Some(removed) = v.get("removedComponents").and_then(|m| m.as_array()) {
        for c in removed {
            let full_type = c
                .get("assetComponentType")
                .and_then(|x| x.as_str())
                .unwrap_or("Component");
            let short_type = full_type.rsplit('.').next().unwrap_or(full_type);
            entries.push(PrefabOverrideEntry {
                target_id: c
                    .get("containingGameObjectId")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                target_name: short_type.to_string(),
                property_path: format!("__removed_component:{full_type}"),
                value: c
                    .get("containingGameObjectPath")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                asset_value: String::new(),
                kind: "Removed Component".into(),
            });
        }
    }
    if let Some(added_gos) = v.get("addedGameObjects").and_then(|m| m.as_array()) {
        for g in added_gos {
            entries.push(PrefabOverrideEntry {
                target_id: g
                    .get("gameObjectId")
                    .and_then(|x| x.as_str())
                    .unwrap_or("")
                    .into(),
                target_name: g
                    .get("name")
                    .and_then(|x| x.as_str())
                    .unwrap_or("GameObject")
                    .into(),
                property_path: String::new(),
                value: g.get("path").and_then(|x| x.as_str()).unwrap_or("").into(),
                asset_value: String::new(),
                kind: "Added GameObject".into(),
            });
        }
    }
    let total_count = v
        .get("overrideCount")
        .and_then(|x| x.as_u64())
        .map(|n| n as usize)
        .unwrap_or(entries.len());

    PrefabOverridesData {
        go_id,
        prefab_asset_path,
        total_count,
        entries,
        overridden_paths,
    }
}

pub fn parse_assets(v: &Value) -> Vec<AssetEntry> {
    let Some(arr) = v.get("assets").and_then(|a| a.as_array()) else {
        return Vec::new();
    };
    arr.iter()
        .filter_map(|a| {
            let path = a.get("path").and_then(|x| x.as_str())?.to_string();
            let name = path.rsplit('/').next().unwrap_or(&path).to_string();
            let parent_folder = path
                .rsplit_once('/')
                .map(|(p, _)| p.to_string())
                .unwrap_or_default();
            let asset_type = a
                .get("type")
                .and_then(|x| x.as_str())
                .unwrap_or("Object")
                .to_string();
            let short_type = a
                .get("shortType")
                .and_then(|x| x.as_str())
                .map(str::to_string)
                .unwrap_or_else(|| asset_type.rsplit('.').next().unwrap_or(&asset_type).into());
            let labels = a
                .get("labels")
                .and_then(|x| x.as_array())
                .map(|arr| {
                    arr.iter()
                        .filter_map(|v| v.as_str().map(str::to_string))
                        .collect()
                })
                .unwrap_or_default();
            Some(AssetEntry {
                path,
                name,
                guid: a.get("guid").and_then(|x| x.as_str()).unwrap_or("").into(),
                asset_type,
                short_type,
                is_folder: a.get("isFolder").and_then(|x| x.as_bool()).unwrap_or(false),
                has_sub_assets: a
                    .get("hasSubAssets")
                    .and_then(|x| x.as_bool())
                    .unwrap_or(false),
                parent_folder,
                labels,
            })
        })
        .collect()
}

fn group_dynamic_menus_by_root(
    items: &[DynamicMenuItem],
) -> std::collections::BTreeMap<String, Vec<DynamicMenuItem>> {
    let mut by_root: std::collections::BTreeMap<String, Vec<DynamicMenuItem>> =
        std::collections::BTreeMap::new();
    for item in items {
        if item.is_builtin {
            continue;
        }
        let trimmed = item.path.trim_start_matches('/');
        let Some((root, rest)) = trimmed.split_once('/') else {
            continue;
        };
        if root.eq_ignore_ascii_case("CONTEXT")
            || root.starts_with("internal:")
            || root.eq_ignore_ascii_case("internal")
            || rest.is_empty()
        {
            continue;
        }
        by_root
            .entry(root.to_string())
            .or_default()
            .push(item.clone());
    }
    by_root
}

fn build_project_folder_children(
    assets: &[AssetEntry],
) -> std::collections::BTreeMap<String, Vec<String>> {
    let mut children: std::collections::BTreeMap<String, std::collections::BTreeSet<String>> =
        std::collections::BTreeMap::new();
    children.entry("Assets".into()).or_default();
    for asset in assets {
        let folder_path = if asset.is_folder {
            asset.path.as_str()
        } else {
            asset.parent_folder.as_str()
        };
        if folder_path.is_empty() {
            continue;
        }
        let mut cur = folder_path;
        loop {
            children.entry(cur.to_string()).or_default();
            if let Some((parent, _)) = cur.rsplit_once('/') {
                children
                    .entry(parent.to_string())
                    .or_default()
                    .insert(cur.to_string());
                cur = parent;
            } else {
                break;
            }
        }
    }
    children
        .into_iter()
        .map(|(k, v)| (k, v.into_iter().collect()))
        .collect()
}

/// Saves the active Prefab Stage when inside one (matching Unity's `File > Save` and `Ctrl+S`),
/// or saves open Scenes when in Main Stage.
pub(crate) fn trigger_save_active_stage(state: &mut EditorState, bridge: &EditorBridge) {
    if let Some(prefab_path) = state.status.prefab_stage_asset_path.clone() {
        if state.status.prefab_stage_read_only {
            state.toast("Model asset is read-only and cannot be saved");
        } else {
            state.project_thumbnails.invalidate_path(&prefab_path);
            bridge.send_command(
                NativeGuiCommand::PrefabEditSave,
                "Save Prefab",
                RefreshFlags::new(true, true, true),
            );
            state.toast("Prefab saved");
        }
    } else {
        bridge.send_command(
            NativeGuiCommand::SceneSaveAll,
            "Save Scene",
            RefreshFlags::new(true, false, false),
        );
        state.toast("Scene saved");
    }
}

pub(crate) fn default_save_scene_path(state: &EditorState) -> String {
    if let Some(active) = state
        .scenes
        .iter()
        .find(|s| s.is_active && !s.path.is_empty())
    {
        active.path.clone()
    } else if let Some(first) = state.scenes.first() {
        if !first.path.is_empty() {
            first.path.clone()
        } else {
            let name = if first.name.is_empty() {
                "NewScene"
            } else {
                first.name.as_str()
            };
            format!("Assets/Scenes/{name}.unity")
        }
    } else {
        "Assets/Scenes/NewScene.unity".into()
    }
}

pub(crate) fn trigger_align_with_view(state: &mut EditorState, bridge: &EditorBridge) {
    if let Some(id) = state.active_selection_id.clone() {
        bridge.send_command(
            NativeGuiCommand::TransformSet {
                id,
                space: "world".into(),
                position: Some(state.scene_cam_pos),
                local_position: None,
                euler_angles: Some(state.scene_cam_euler),
                local_euler_angles: None,
                local_scale: None,
                undo_group_name: Some("Align With View".into()),
            },
            "Align With View",
            RefreshFlags::new(false, true, false),
        );
    }
}

pub(crate) fn trigger_move_to_view(state: &mut EditorState, bridge: &EditorBridge) {
    if let Some(id) = state.active_selection_id.clone() {
        bridge.send_command(
            NativeGuiCommand::TransformSet {
                id,
                space: "world".into(),
                position: Some(state.scene_cam_pivot),
                local_position: None,
                euler_angles: None,
                local_euler_angles: None,
                local_scale: None,
                undo_group_name: Some("Move To View".into()),
            },
            "Move To View",
            RefreshFlags::new(false, true, false),
        );
    }
}

pub(crate) fn trigger_select_all_hierarchy(state: &mut EditorState, bridge: &EditorBridge) {
    let mut ids = state.hierarchy_flat_cache.visible_ids.clone();
    if ids.is_empty() {
        fn collect_all(nodes: &[crate::state::GameObjectNode], out: &mut Vec<String>) {
            for n in nodes {
                out.push(n.id.clone());
                collect_all(&n.children, out);
            }
        }
        for scene in &state.scenes {
            collect_all(&scene.roots, &mut ids);
        }
    }
    if !ids.is_empty() {
        let active = ids.first().cloned();
        state.selected_ids = ids.clone();
        state.active_selection_id = active.clone();
        state.selected_asset_path = None;
        state.inspector_dirty = true;
        bridge.send_command(
            NativeGuiCommand::EditorSelectionSet {
                clear: false,
                ids,
                active_id: active,
            },
            "Select All",
            RefreshFlags::new(false, true, false),
        );
    }
}

pub(crate) fn trigger_deselect_all(state: &mut EditorState, bridge: &EditorBridge) {
    state.selected_ids.clear();
    state.active_selection_id = None;
    state.selected_asset_path = None;
    state.selected_sub_asset = None;
    state.inspector_dirty = true;
    bridge.send_command(
        NativeGuiCommand::EditorSelectionSet {
            clear: true,
            ids: Vec::new(),
            active_id: None,
        },
        "Deselect All",
        RefreshFlags::new(false, true, false),
    );
}

/// Returns the dirty editable prefab stage names that `action` will pop or replace.
fn dirty_prefab_stages_closed_by(
    state: &EditorState,
    action: &PrefabStageExitAction,
) -> Vec<String> {
    if state.status.prefab_stage_asset_path.is_none() {
        return Vec::new();
    }
    let pushes_nested_in_context = matches!(
        action,
        PrefabStageExitAction::OpenPrefab {
            opened_from_instance_id: Some(_),
            mode: 2,
            ..
        }
    );
    if pushes_nested_in_context {
        return Vec::new();
    }
    let crumbs = &state.status.stage_breadcrumbs;
    if crumbs.len() > 1 {
        let start_idx = match action {
            PrefabStageExitAction::CloseBack => crumbs.len() - 1,
            PrefabStageExitAction::NavigateTo(index) => (*index as usize).saturating_add(1),
            PrefabStageExitAction::OpenPrefab { .. } | PrefabStageExitAction::PlayEnter => 1,
        };
        if start_idx < crumbs.len() {
            return crumbs[start_idx..]
                .iter()
                .filter(|b| b.is_prefab && !b.is_read_only && b.is_dirty)
                .map(|b| b.name.clone())
                .collect();
        }
        return Vec::new();
    }
    if !state.status.prefab_stage_read_only && state.status.prefab_stage_dirty {
        let name = state
            .status
            .prefab_stage_asset_path
            .as_deref()
            .and_then(|p| p.rsplit('/').next())
            .unwrap_or("Prefab")
            .to_string();
        return vec![name];
    }
    Vec::new()
}

/// Requests exiting, replacing, or navigating out of the active Prefab Stage.
/// Opening a nested prefab `InContext` pushes onto the stage stack without discarding the parent
/// stage, so it dispatches immediately; any stage-closing/replacing action that would discard one
/// or more dirty editable Prefab Stages while `Auto Save` is disabled opens the confirmation modal.
pub(crate) fn request_prefab_stage_exit(
    state: &mut EditorState,
    bridge: &EditorBridge,
    action: PrefabStageExitAction,
) {
    let needs_confirm = !state.status.prefab_stage_auto_save
        && !dirty_prefab_stages_closed_by(state, &action).is_empty();
    if needs_confirm {
        state.pending_prefab_stage_exit = Some(action);
        return;
    }
    dispatch_prefab_stage_exit(action, false, state, bridge);
}

fn dispatch_prefab_stage_exit(
    action: PrefabStageExitAction,
    save_before_exit: bool,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
    match action {
        PrefabStageExitAction::CloseBack => {
            bridge.send_command(
                NativeGuiCommand::PrefabEditClose { save_before_exit },
                if save_before_exit {
                    "Save and Close Prefab Stage"
                } else {
                    "Close Prefab Stage"
                },
                RefreshFlags::new(true, true, save_before_exit),
            );
        }
        PrefabStageExitAction::NavigateTo(index) => {
            bridge.send_command(
                NativeGuiCommand::StageNavigateTo {
                    index,
                    save_before_exit,
                },
                if save_before_exit {
                    "Save and Navigate Stage"
                } else {
                    "Navigate Stage"
                },
                RefreshFlags::new(true, true, save_before_exit),
            );
        }
        PrefabStageExitAction::OpenPrefab {
            asset_path,
            opened_from_instance_id,
            mode,
        } => {
            let toast_msg = if mode == 2 && opened_from_instance_id.is_some() {
                format!("Opened {asset_path} in context")
            } else {
                format!("Opened {asset_path}")
            };
            bridge.send_command(
                NativeGuiCommand::PrefabEditOpen {
                    asset_path,
                    opened_from_instance_id,
                    mode,
                    save_current_before_open: save_before_exit,
                },
                if mode == 2 {
                    "Open Prefab In Context"
                } else {
                    "Open Prefab"
                },
                RefreshFlags::new(true, true, save_before_exit),
            );
            state.toast(toast_msg);
        }
        PrefabStageExitAction::PlayEnter => {
            if state.console_clear_on_play {
                let _ = bridge.shared().console_clear();
            }
            bridge.send_command(
                NativeGuiCommand::PlayEnter {
                    save_prefab_before_play: save_before_exit,
                },
                "Enter Play",
                RefreshFlags::new(true, true, save_before_exit),
            );
        }
    }
}

fn show_quit_unsaved_confirm_modal(
    ctx: &egui::Context,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
    if !state.pending_quit_confirm {
        return;
    }
    let theme = state.theme.clone();
    let mut close_modal = false;
    egui::Window::new("Unsaved Changes")
        .collapsible(false)
        .resizable(false)
        .anchor(egui::Align2::CENTER_CENTER, egui::vec2(0.0, 0.0))
        .default_width(360.0)
        .show(ctx, |ui| {
            ui.spacing_mut().item_spacing.y = 8.0;
            ui.label(
                egui::RichText::new("Save changes before closing the Editor?")
                    .size(12.5)
                    .strong()
                    .color(theme.text),
            );
            ui.label(
                egui::RichText::new(
                    "Your unsaved scene or prefab edits will be lost if you quit without saving.",
                )
                .size(11.0)
                .color(theme.text_2),
            );
            ui.separator();
            ui.horizontal(|ui| {
                if ui
                    .add(
                        egui::Button::new(
                            egui::RichText::new("Don't Save")
                                .size(11.5)
                                .color(theme.text),
                        )
                        .fill(theme.panel)
                        .stroke(egui::Stroke::new(1.0, theme.border)),
                    )
                    .clicked()
                {
                    state.quit_requested = true;
                    close_modal = true;
                }
                if ui
                    .add(
                        egui::Button::new(
                            egui::RichText::new("Cancel").size(11.5).color(theme.text),
                        )
                        .fill(theme.panel)
                        .stroke(egui::Stroke::new(1.0, theme.border)),
                    )
                    .clicked()
                {
                    close_modal = true;
                }
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    if ui
                        .add(
                            egui::Button::new(
                                egui::RichText::new("Save & Quit")
                                    .size(11.5)
                                    .strong()
                                    .color(theme.selected_text()),
                            )
                            .fill(theme.sem_prefab),
                        )
                        .clicked()
                    {
                        let mut save_cmds = 0u32;
                        if state.status.prefab_stage_dirty && !state.status.prefab_stage_read_only {
                            bridge.send_command(
                                NativeGuiCommand::PrefabEditSave,
                                SAVE_PREFAB_QUIT_LABEL,
                                RefreshFlags::NONE,
                            );
                            save_cmds += 1;
                        }
                        if state.scenes.iter().any(|s| s.is_dirty) {
                            bridge.send_command(
                                NativeGuiCommand::SceneSaveAll,
                                SAVE_SCENES_QUIT_LABEL,
                                RefreshFlags::NONE,
                            );
                            save_cmds += 1;
                        }
                        if save_cmds == 0 {
                            state.quit_requested = true;
                        } else {
                            state.pending_quit_save_remaining = save_cmds;
                            state.pending_quit_save_failed = false;
                        }
                        close_modal = true;
                    }
                });
            });
        });
    if close_modal {
        state.pending_quit_confirm = false;
    }
}

fn show_prefab_unsaved_exit_modal(
    ctx: &egui::Context,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
    let Some(action) = state.pending_prefab_stage_exit.clone() else {
        return;
    };
    let dirty_names = dirty_prefab_stages_closed_by(state, &action);
    if dirty_names.is_empty() {
        state.pending_prefab_stage_exit = None;
        return;
    }
    let theme = state.theme.clone();
    let stage_name = dirty_names.join(", ");

    let mut close_modal = false;
    egui::Window::new("Unsaved Prefab Changes")
        .collapsible(false)
        .resizable(false)
        .anchor(egui::Align2::CENTER_CENTER, egui::vec2(0.0, 0.0))
        .default_width(360.0)
        .show(ctx, |ui| {
            ui.spacing_mut().item_spacing.y = 8.0;
            ui.label(
                egui::RichText::new(format!("Save changes to '{stage_name}' before leaving?"))
                    .size(12.5)
                    .strong()
                    .color(theme.text),
            );
            ui.label(
                egui::RichText::new(
                    "Auto Save is off. Your changes will be lost if you don't save them.",
                )
                .size(11.0)
                .color(theme.text_2),
            );
            ui.separator();
            ui.horizontal(|ui| {
                if ui
                    .add(
                        egui::Button::new(
                            egui::RichText::new("Don't Save")
                                .size(11.5)
                                .color(theme.text),
                        )
                        .fill(theme.panel)
                        .stroke(egui::Stroke::new(1.0, theme.border)),
                    )
                    .clicked()
                {
                    dispatch_prefab_stage_exit(action.clone(), false, state, bridge);
                    close_modal = true;
                }
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    if ui
                        .add(
                            egui::Button::new(
                                egui::RichText::new("Save")
                                    .size(11.5)
                                    .strong()
                                    .color(theme.selected_text()),
                            )
                            .fill(theme.sem_prefab),
                        )
                        .clicked()
                    {
                        dispatch_prefab_stage_exit(action.clone(), true, state, bridge);
                        state.toast(format!("Saved {stage_name}"));
                        close_modal = true;
                    }
                    if ui.button("Cancel").clicked() {
                        close_modal = true;
                    }
                });
            });
        });

    if close_modal {
        state.pending_prefab_stage_exit = None;
    }
}

fn show_save_scene_as_modal(ctx: &egui::Context, state: &mut EditorState, bridge: &EditorBridge) {
    let Some(mut path_buf) = state.save_scene_as_modal.clone() else {
        return;
    };
    let mut close = false;
    let mut commit = false;
    if ctx.input(|i| i.key_pressed(egui::Key::Escape)) {
        close = true;
    }
    egui::Window::new("Save Scene As")
        .collapsible(false)
        .resizable(false)
        .anchor(egui::Align2::CENTER_CENTER, egui::vec2(0.0, 0.0))
        .show(ctx, |ui| {
            ui.set_min_width(360.0);
            ui.label("Scene asset path (must end with .unity):");
            ui.add_space(4.0);
            let resp = ui.add(
                egui::TextEdit::singleline(&mut path_buf)
                    .desired_width(340.0)
                    .hint_text("Assets/Scenes/NewScene.unity"),
            );
            let valid = !path_buf.trim().is_empty();
            if resp.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter)) && valid {
                commit = true;
            }
            ui.add_space(8.0);
            ui.horizontal(|ui| {
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    if ui.add_enabled(valid, egui::Button::new("Save")).clicked() {
                        commit = true;
                    }
                    if ui.button("Cancel").clicked() {
                        close = true;
                    }
                });
            });
        });

    if commit {
        let mut clean = path_buf.trim().replace('\\', "/");
        if !clean.starts_with("Assets/") {
            clean = format!("Assets/{}", clean.trim_start_matches('/'));
        }
        if !clean.to_ascii_lowercase().ends_with(".unity") {
            clean.push_str(".unity");
        }
        bridge.send_command(
            NativeGuiCommand::SceneSave {
                scene: None,
                path: Some(clean.clone()),
            },
            "Save Scene As",
            RefreshFlags::new(true, false, true),
        );
        state.toast(format!("Saved scene to {clean}"));
        state.save_scene_as_modal = None;
    } else if close {
        state.save_scene_as_modal = None;
    } else {
        state.save_scene_as_modal = Some(path_buf);
    }
}

fn show_open_scene_modal(ctx: &egui::Context, state: &mut EditorState, bridge: &EditorBridge) {
    if !state.open_scene_modal_open {
        return;
    }
    let mut open = state.open_scene_modal_open;
    let mut chosen: Option<String> = None;
    if ctx.input(|i| i.key_pressed(egui::Key::Escape)) {
        open = false;
    }
    egui::Window::new("Open Scene")
        .collapsible(false)
        .resizable(true)
        .default_width(380.0)
        .anchor(egui::Align2::CENTER_CENTER, egui::vec2(0.0, 0.0))
        .open(&mut open)
        .show(ctx, |ui| {
            ui.add(
                egui::TextEdit::singleline(&mut state.open_scene_modal_search)
                    .desired_width(f32::INFINITY)
                    .hint_text("Filter scenes..."),
            );
            ui.add_space(6.0);
            let q = state.open_scene_modal_search.trim().to_ascii_lowercase();
            let mut found = 0usize;
            egui::ScrollArea::vertical()
                .max_height(260.0)
                .show(ui, |ui| {
                    for asset in &state.assets {
                        if asset.is_folder || !asset.path.to_ascii_lowercase().ends_with(".unity") {
                            continue;
                        }
                        if !q.is_empty() && !asset.path.to_ascii_lowercase().contains(&q) {
                            continue;
                        }
                        found += 1;
                        if ui.selectable_label(false, &asset.path).clicked() {
                            chosen = Some(asset.path.clone());
                        }
                    }
                    if found == 0 {
                        ui.label(
                            egui::RichText::new("No .unity scenes match").color(state.theme.text_3),
                        );
                    }
                });
        });

    if let Some(path) = chosen {
        bridge.send_command(
            NativeGuiCommand::SceneOpen {
                path: path.clone(),
                mode: "Single".into(),
            },
            format!("Open {path}"),
            RefreshFlags::new(true, true, false),
        );
        state.open_scene_modal_open = false;
    } else {
        state.open_scene_modal_open = open;
    }
}

fn show_save_layout_modal(ctx: &egui::Context, state: &mut EditorState) {
    let Some(mut name_buf) = state.save_layout_modal.clone() else {
        return;
    };
    let mut close = false;
    let mut commit = false;
    if ctx.input(|i| i.key_pressed(egui::Key::Escape)) {
        close = true;
    }
    let valid = crate::layout::EditorDockLayout::sanitize_layout_name(&name_buf).is_some();
    egui::Window::new("Save Layout")
        .collapsible(false)
        .resizable(false)
        .anchor(egui::Align2::CENTER_CENTER, egui::vec2(0.0, 0.0))
        .show(ctx, |ui| {
            ui.set_min_width(300.0);
            ui.label("Custom layout name:");
            ui.add_space(4.0);
            let resp = ui.add(
                egui::TextEdit::singleline(&mut name_buf)
                    .desired_width(280.0)
                    .hint_text("My Layout"),
            );
            if resp.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter)) && valid {
                commit = true;
            }
            if !name_buf.trim().is_empty() && !valid {
                ui.colored_label(
                    state.theme.sem_warn,
                    "Avoid path characters or built-in preset names.",
                );
            }
            ui.add_space(8.0);
            ui.horizontal(|ui| {
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    if ui.add_enabled(valid, egui::Button::new("Save")).clicked() {
                        commit = true;
                    }
                    if ui.button("Cancel").clicked() {
                        close = true;
                    }
                });
            });
        });

    if commit {
        state.pending_save_custom_layout = Some(name_buf);
        state.save_layout_modal = None;
    } else if close {
        state.save_layout_modal = None;
    } else {
        state.save_layout_modal = Some(name_buf);
    }
}

fn show_background_tasks_popup(ctx: &egui::Context, state: &mut EditorState) {
    if !state.status_progress_popup_open {
        return;
    }
    let mut open = state.status_progress_popup_open;
    let mut open_progress_tab = false;
    if ctx.input(|i| i.key_pressed(egui::Key::Escape)) {
        open = false;
    }
    egui::Window::new("Background Tasks")
        .collapsible(false)
        .resizable(false)
        .anchor(egui::Align2::RIGHT_BOTTOM, egui::vec2(-12.0, -30.0))
        .open(&mut open)
        .show(ctx, |ui| {
            ui.set_min_width(280.0);
            let bg = &state.status_bg_progress;
            if !bg.active {
                ui.label(
                    egui::RichText::new("No background tasks running.").color(state.theme.text_3),
                );
            } else {
                ui.label(egui::RichText::new(&bg.task_label).strong());
                if bg.determinate {
                    ui.add(egui::ProgressBar::new(bg.fraction).show_percentage());
                } else {
                    ui.horizontal(|ui| {
                        ui.spinner();
                        ui.label("In progress...");
                    });
                }
                if !bg.detail_label.is_empty() {
                    ui.label(
                        egui::RichText::new(&bg.detail_label)
                            .size(11.0)
                            .color(state.theme.text_2),
                    );
                }
            }
            ui.separator();
            if ui.button("Open Progress Window").clicked() {
                open_progress_tab = true;
            }
        });
    if open_progress_tab {
        state.open_tab(EditorTab::Progress);
        open = false;
    }
    state.status_progress_popup_open = open;
}

#[cfg(test)]
mod play_ui_cache_tests {
    use super::*;

    #[test]
    fn play_ui_cache_eligibility_and_invalidation() {
        let fresh = Duration::from_millis(10);
        assert!(can_reuse_play_ui_cache(
            true, false, false, false, false, false, false, true, fresh
        ));
        // Edit mode never reuses the Play Mode idle cache.
        assert!(!can_reuse_play_ui_cache(
            false, false, false, false, false, false, false, true, fresh
        ));
        // Any input event, dirty flag, egui repaint request, modal/overlay, drag, profiler, or key mismatch invalidates.
        assert!(!can_reuse_play_ui_cache(
            true, true, false, false, false, false, false, true, fresh
        ));
        assert!(!can_reuse_play_ui_cache(
            true, false, true, false, false, false, false, true, fresh
        ));
        assert!(!can_reuse_play_ui_cache(
            true, false, false, true, false, false, false, true, fresh
        ));
        assert!(!can_reuse_play_ui_cache(
            true, false, false, false, true, false, false, true, fresh
        ));
        assert!(!can_reuse_play_ui_cache(
            true, false, false, false, false, true, false, true, fresh
        ));
        assert!(!can_reuse_play_ui_cache(
            true, false, false, false, false, false, true, true, fresh
        ));
        assert!(!can_reuse_play_ui_cache(
            true, false, false, false, false, false, false, false, fresh
        ));
        // Stale cache (>= PLAY_UI_CACHE_MAX_AGE) triggers a periodic telemetry rebuild.
        assert!(!can_reuse_play_ui_cache(
            true,
            false,
            false,
            false,
            false,
            false,
            false,
            true,
            PLAY_UI_CACHE_MAX_AGE
        ));

        // Cache population rejects transitional frames (freed textures, input events, key change).
        assert!(can_populate_play_ui_cache(
            true, false, false, false, false, true, false
        ));
        assert!(!can_populate_play_ui_cache(
            false, false, false, false, false, true, false
        ));
        assert!(!can_populate_play_ui_cache(
            true, true, false, false, false, true, false
        ));
        assert!(!can_populate_play_ui_cache(
            true, false, true, false, false, true, false
        ));
        assert!(!can_populate_play_ui_cache(
            true, false, false, true, false, true, false
        ));
        assert!(!can_populate_play_ui_cache(
            true, false, false, false, true, true, false
        ));
        assert!(!can_populate_play_ui_cache(
            true, false, false, false, false, false, false
        ));
        assert!(!can_populate_play_ui_cache(
            true, false, false, false, false, true, true
        ));
    }
}
