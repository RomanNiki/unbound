//! Unity 6000.0 built-in `Preferences` window and interactive `Shortcuts Manager` window
//! with visual ANSI keyboard map, live key capture, conflict resolution, and atomic user-config
//! persistence (`~/.config/unbound/preferences.json` & `shortcuts.json`).

use crate::{
    bridge::{EditorBridge, EditorCameraPatch, NativeGuiCommand, RefreshFlags},
    panels::{build_profiles, console, project_settings},
    shortcuts::{
        self, DEFAULT_PROFILE_NAME, KeyVisualStatus, ShortcutCategory, ShortcutChord,
        ShortcutConflict, ShortcutKey, ShortcutScope,
    },
    state::EditorState,
    theme::{Theme, ThemePreset, unbound_config_dir, write_file_atomic},
    widgets::{self, IconKind},
};
use egui::{
    Align2, Color32, CornerRadius, FontId, Margin, Rect, RichText, Sense, Stroke, Ui, pos2, vec2,
};
use serde::{Deserialize, Serialize};
use std::{
    collections::HashMap,
    path::{Path, PathBuf},
    sync::Arc,
};

// ── Preferences Data Model & Atomic Persistence ──────────────────────────────────────────────────

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum PreferencesSection {
    #[default]
    General,
    ExternalTools,
    Colors,
    SceneView,
    GiCacheAndAssetPipeline,
    Diagnostics,
}

impl PreferencesSection {
    pub const ALL: [Self; 6] = [
        Self::General,
        Self::ExternalTools,
        Self::Colors,
        Self::SceneView,
        Self::GiCacheAndAssetPipeline,
        Self::Diagnostics,
    ];

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::General => "General",
            Self::ExternalTools => "External Tools",
            Self::Colors => "Colors",
            Self::SceneView => "Scene View",
            Self::GiCacheAndAssetPipeline => "GI Cache & Asset Pipeline",
            Self::Diagnostics => "Diagnostics",
        }
    }

    pub const fn icon(self) -> IconKind {
        match self {
            Self::General => IconKind::Settings,
            Self::ExternalTools => IconKind::Script,
            Self::Colors => IconKind::Material,
            Self::SceneView => IconKind::Scene,
            Self::GiCacheAndAssetPipeline => IconKind::Package,
            Self::Diagnostics => IconKind::Profiler,
        }
    }

    fn matches_query(self, query: &str) -> bool {
        if query.is_empty() || self.display_name().to_ascii_lowercase().contains(query) {
            return true;
        }
        let keywords = match self {
            Self::General => {
                "auto refresh script changes play recompile default scene playmode tint busy progress delay interaction mode verify saving assets theme noir slate classic light radius"
            }
            Self::ExternalTools => {
                "external script editor vscode rider cursor zed neovim visual studio custom executable args image application csproj embedded local registry git built-in player"
            }
            Self::Colors => {
                "playmode tint scene view grid selected outline wireframe gizmo prefab color swatch"
            }
            Self::SceneView => {
                "camera speed easing acceleration gizmo size 2d 3d grid opacity snap move rotate scale selection outline thickness"
            }
            Self::GiCacheAndAssetPipeline => {
                "gi cache asset pipeline disk size clean cache shader preview location max size"
            }
            Self::Diagnostics => {
                "log verbosity frame timing gpu validation debug inspector internal diagnostics"
            }
        };
        keywords.contains(query)
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum AutoRefreshMode {
    Disabled,
    #[default]
    Enabled,
    EnabledOutsidePlaymode,
}

impl AutoRefreshMode {
    pub const ALL: [Self; 3] = [Self::Disabled, Self::Enabled, Self::EnabledOutsidePlaymode];

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::Disabled => "Disabled",
            Self::Enabled => "Enabled",
            Self::EnabledOutsidePlaymode => "Enabled Outside Playmode",
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum ScriptChangesWhilePlaying {
    #[default]
    RecompileAndContinuePlaying,
    RecompileAfterFinishedPlaying,
    StopPlayingAndRecompile,
}

impl ScriptChangesWhilePlaying {
    pub const ALL: [Self; 3] = [
        Self::RecompileAndContinuePlaying,
        Self::RecompileAfterFinishedPlaying,
        Self::StopPlayingAndRecompile,
    ];

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::RecompileAndContinuePlaying => "Recompile And Continue Playing",
            Self::RecompileAfterFinishedPlaying => "Recompile After Finished Playing",
            Self::StopPlayingAndRecompile => "Stop Playing And Recompile",
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum InteractionMode {
    #[default]
    Default,
    NoThrottling,
    MonitorRefreshRate,
    Custom,
}

impl InteractionMode {
    pub const ALL: [Self; 4] = [
        Self::Default,
        Self::NoThrottling,
        Self::MonitorRefreshRate,
        Self::Custom,
    ];

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::Default => "Default",
            Self::NoThrottling => "No Throttling",
            Self::MonitorRefreshRate => "Monitor Refresh Rate",
            Self::Custom => "Custom",
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum ExternalScriptEditorChoice {
    #[default]
    AutoDetect,
    VsCode,
    Cursor,
    Rider,
    Zed,
    Neovim,
    VisualStudio,
    Custom,
}

impl ExternalScriptEditorChoice {
    pub const ALL: [Self; 8] = [
        Self::AutoDetect,
        Self::VsCode,
        Self::Cursor,
        Self::Rider,
        Self::Zed,
        Self::Neovim,
        Self::VisualStudio,
        Self::Custom,
    ];

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::AutoDetect => "Auto-Detect (PATH / EditorPrefs)",
            Self::VsCode => "Visual Studio Code",
            Self::Cursor => "Cursor",
            Self::Rider => "JetBrains Rider",
            Self::Zed => "Zed",
            Self::Neovim => "Neovim",
            Self::VisualStudio => "Visual Studio",
            Self::Custom => "Custom...",
        }
    }

    pub const fn default_binary(self) -> Option<&'static str> {
        match self {
            Self::AutoDetect | Self::Custom => None,
            Self::VsCode => Some("code"),
            Self::Cursor => Some("cursor"),
            Self::Rider => Some("rider"),
            Self::Zed => Some("zed"),
            Self::Neovim => Some("nvim"),
            Self::VisualStudio => Some("devenv"),
        }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum LogVerbosity {
    Error,
    Warn,
    #[default]
    Info,
    Debug,
    Trace,
}

impl LogVerbosity {
    pub const ALL: [Self; 5] = [
        Self::Error,
        Self::Warn,
        Self::Info,
        Self::Debug,
        Self::Trace,
    ];

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::Error => "Error",
            Self::Warn => "Warning",
            Self::Info => "Info",
            Self::Debug => "Debug",
            Self::Trace => "Trace",
        }
    }
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct GeneralPreferences {
    pub auto_refresh: AutoRefreshMode,
    pub script_changes_while_playing: ScriptChangesWhilePlaying,
    pub default_scene: String,
    pub apply_playmode_tint: bool,
    pub busy_progress_delay: f32,
    pub interaction_mode: InteractionMode,
    pub custom_frame_throttling_ms: u32,
    pub verify_saving_assets: bool,
    pub theme_preset: Option<ThemePreset>,
}

impl Default for GeneralPreferences {
    fn default() -> Self {
        Self {
            auto_refresh: AutoRefreshMode::Enabled,
            script_changes_while_playing: ScriptChangesWhilePlaying::RecompileAndContinuePlaying,
            default_scene: String::new(),
            apply_playmode_tint: true,
            busy_progress_delay: 1.5,
            interaction_mode: InteractionMode::Default,
            custom_frame_throttling_ms: 4,
            verify_saving_assets: false,
            theme_preset: None,
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct ExternalToolsPreferences {
    pub script_editor: ExternalScriptEditorChoice,
    pub custom_script_editor_path: String,
    pub custom_script_editor_args: String,
    pub image_application: String,
    pub csproj_embedded_packages: bool,
    pub csproj_local_packages: bool,
    pub csproj_registry_packages: bool,
    pub csproj_git_packages: bool,
    pub csproj_builtin_packages: bool,
    pub csproj_player_projects: bool,
}

impl Default for ExternalToolsPreferences {
    fn default() -> Self {
        Self {
            script_editor: ExternalScriptEditorChoice::AutoDetect,
            custom_script_editor_path: String::new(),
            custom_script_editor_args: "--goto $(File):$(Line)".to_string(),
            image_application: "Open by file extension".to_string(),
            csproj_embedded_packages: true,
            csproj_local_packages: true,
            csproj_registry_packages: false,
            csproj_git_packages: false,
            csproj_builtin_packages: false,
            csproj_player_projects: false,
        }
    }
}

impl ExternalToolsPreferences {
    /// Resolves the effective executable override and optional custom argument template for
    /// `console::open_in_external_ide_with_args`.
    pub fn resolve_script_editor(&self) -> (Option<String>, Option<String>) {
        match self.script_editor {
            ExternalScriptEditorChoice::AutoDetect => (None, None),
            ExternalScriptEditorChoice::Custom => {
                let path = self.custom_script_editor_path.trim();
                let args = self.custom_script_editor_args.trim();
                if path.is_empty() {
                    (None, None)
                } else {
                    (
                        Some(path.to_string()),
                        (!args.is_empty()).then(|| args.to_string()),
                    )
                }
            }
            preset => (preset.default_binary().map(str::to_string), None),
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct ColorPreferences {
    pub playmode_tint: [u8; 4],
    pub scene_view_grid: [u8; 4],
    pub selected_outline: [u8; 4],
    pub selected_wireframe: [u8; 4],
    pub gizmo_wireframe: [u8; 4],
    pub prefab_tint: [u8; 4],
    pub custom_prefab_tint: bool,
}

impl Default for ColorPreferences {
    fn default() -> Self {
        Self {
            playmode_tint: [59, 130, 246, 255],
            scene_view_grid: [140, 145, 158, 128],
            selected_outline: [255, 102, 0, 255],
            selected_wireframe: [94, 119, 155, 128],
            gizmo_wireframe: [255, 255, 255, 192],
            prefab_tint: [128, 184, 255, 255],
            custom_prefab_tint: false,
        }
    }
}

impl ColorPreferences {
    pub fn playmode_color(&self) -> Color32 {
        rgba_to_color32(self.playmode_tint)
    }

    pub fn prefab_color(&self) -> Color32 {
        rgba_to_color32(self.prefab_tint)
    }
}

#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct SceneViewPreferences {
    pub camera_speed: f32,
    pub camera_easing: bool,
    pub camera_acceleration: bool,
    pub gizmo_size: f32,
    pub grid_opacity_2d: f32,
    pub grid_opacity_3d: f32,
    pub snap_move: f32,
    pub snap_rotate: f32,
    pub snap_scale: f32,
    pub selection_outline_thickness: f32,
}

impl Default for SceneViewPreferences {
    fn default() -> Self {
        Self {
            camera_speed: 6.0,
            camera_easing: true,
            camera_acceleration: true,
            gizmo_size: 1.0,
            grid_opacity_2d: 0.5,
            grid_opacity_3d: 0.5,
            snap_move: 0.25,
            snap_rotate: 15.0,
            snap_scale: 0.1,
            selection_outline_thickness: 2.0,
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct CachePreferences {
    pub max_cache_size_gb: u32,
    pub custom_cache_location: String,
}

impl Default for CachePreferences {
    fn default() -> Self {
        Self {
            max_cache_size_gb: 10,
            custom_cache_location: String::new(),
        }
    }
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default)]
pub struct DiagnosticsPreferences {
    pub log_verbosity: LogVerbosity,
    pub frame_timing_overlay: bool,
    pub gpu_validation: bool,
    pub show_debug_inspector: bool,
}

impl Default for DiagnosticsPreferences {
    fn default() -> Self {
        Self {
            log_verbosity: LogVerbosity::Info,
            frame_timing_overlay: false,
            gpu_validation: false,
            show_debug_inspector: false,
        }
    }
}

/// Complete persisted Editor Preferences (`~/.config/unbound/preferences.json`).
#[derive(Clone, Debug, PartialEq, Serialize, Deserialize)]
#[serde(default)]
pub struct EditorPreferences {
    pub version: u32,
    pub general: GeneralPreferences,
    pub external_tools: ExternalToolsPreferences,
    pub colors: ColorPreferences,
    pub scene_view: SceneViewPreferences,
    pub cache: CachePreferences,
    pub diagnostics: DiagnosticsPreferences,
}

impl Default for EditorPreferences {
    fn default() -> Self {
        Self {
            version: 1,
            general: GeneralPreferences::default(),
            external_tools: ExternalToolsPreferences::default(),
            colors: ColorPreferences::default(),
            scene_view: SceneViewPreferences::default(),
            cache: CachePreferences::default(),
            diagnostics: DiagnosticsPreferences::default(),
        }
    }
}

impl EditorPreferences {
    pub fn default_path() -> PathBuf {
        unbound_config_dir().join("preferences.json")
    }

    /// Loads preferences from `path`, falling back cleanly to defaults if missing or corrupt.
    pub fn load_from(path: &Path) -> Self {
        let Ok(raw) = std::fs::read_to_string(path) else {
            return Self::default();
        };
        serde_json::from_str::<Self>(&raw)
            .map(Self::sanitized)
            .unwrap_or_default()
    }

    pub fn load_default() -> Self {
        Self::load_from(&Self::default_path())
    }

    pub fn save_to(&self, path: &Path) -> anyhow::Result<()> {
        let text = serde_json::to_string_pretty(self)?;
        write_file_atomic(path, text.as_bytes())?;
        Ok(())
    }

    pub fn save_default(&self) -> anyhow::Result<()> {
        self.save_to(&Self::default_path())
    }

    fn sanitized(mut self) -> Self {
        self.general.busy_progress_delay = self.general.busy_progress_delay.clamp(0.0, 10.0);
        self.general.custom_frame_throttling_ms =
            self.general.custom_frame_throttling_ms.clamp(1, 100);
        self.scene_view.camera_speed = self.scene_view.camera_speed.clamp(0.1, 100.0);
        self.scene_view.gizmo_size = self.scene_view.gizmo_size.clamp(0.1, 3.0);
        self.scene_view.grid_opacity_2d = self.scene_view.grid_opacity_2d.clamp(0.0, 1.0);
        self.scene_view.grid_opacity_3d = self.scene_view.grid_opacity_3d.clamp(0.0, 1.0);
        self.scene_view.snap_move = self.scene_view.snap_move.clamp(0.01, 100.0);
        self.scene_view.snap_rotate = self.scene_view.snap_rotate.clamp(1.0, 90.0);
        self.scene_view.snap_scale = self.scene_view.snap_scale.clamp(0.01, 10.0);
        self.scene_view.selection_outline_thickness =
            self.scene_view.selection_outline_thickness.clamp(1.0, 6.0);
        self.cache.max_cache_size_gb = self.cache.max_cache_size_gb.clamp(1, 200);
        self
    }

    /// Propagates live preference values into `EditorState` (`ExternalScriptEditor`, `Theme`
    /// playmode/prefab tints, Scene View camera/snap increments, and Debug Inspector toggle).
    pub fn apply_to_state(&self, state: &mut EditorState) {
        let (editor_bin, editor_args) = self.external_tools.resolve_script_editor();
        state.external_script_editor = editor_bin;
        state.external_script_editor_args = editor_args;

        state.scene_fly_speed = self.scene_view.camera_speed;
        state.scene_snap_step = self.scene_view.snap_move;
        state.scene_rotate_snap_step = self.scene_view.snap_rotate;
        state.scene_scale_snap_step = self.scene_view.snap_scale;

        if state.inspector_debug_mode != self.diagnostics.show_debug_inspector {
            state.inspector_debug_mode = self.diagnostics.show_debug_inspector;
            state.inspector_dirty = true;
        }
        state.game_show_stats = self.diagnostics.frame_timing_overlay;

        // Apply Playmode tint and optional custom Prefab tint into live Theme tokens.
        let play_col = self.colors.playmode_color();
        if state.theme.sem_play != play_col {
            state.theme.sem_play = play_col;
            state.theme_dirty = true;
        }
        if self.colors.custom_prefab_tint {
            let prefab_col = self.colors.prefab_color();
            if state.theme.sem_prefab != prefab_col {
                state.theme.sem_prefab = prefab_col;
                state.theme_dirty = true;
            }
        }
    }
}

/// Detected external code editor entry cached once (never re-scanned per frame).
#[derive(Clone, Debug, PartialEq, Eq)]
pub struct DetectedExternalEditor {
    pub choice: ExternalScriptEditorChoice,
    pub binary: &'static str,
    pub installed: bool,
}

/// Cached disk size telemetry for the GI Cache & Asset Pipeline section.
#[derive(Clone, Debug, Default)]
pub struct CacheDiskTelemetry {
    pub measured: bool,
    pub global_cache_dir: PathBuf,
    pub global_cache_bytes: u64,
    pub global_cache_files: usize,
    pub project_cache_dir: Option<PathBuf>,
    pub project_cache_bytes: u64,
    pub project_cache_files: usize,
    pub last_clean_message: Option<String>,
}

/// Ephemeral UI state for the `Preferences` window (stored on `EditorState`).
#[derive(Clone, Debug, Default)]
pub struct PreferencesUiState {
    pub active_section: PreferencesSection,
    pub search_query: String,
    pub detected_editors: Option<Vec<DetectedExternalEditor>>,
    pub cache_telemetry: CacheDiskTelemetry,
}

impl PreferencesUiState {
    fn ensure_detected_editors(&mut self) -> &[DetectedExternalEditor] {
        self.detected_editors
            .get_or_insert_with(detect_installed_editors)
    }

    pub fn refresh_detected_editors(&mut self) {
        self.detected_editors = Some(detect_installed_editors());
    }

    pub fn refresh_cache_telemetry(&mut self, custom_location: &str, project_path: &str) {
        let global_dir = resolve_global_cache_dir(custom_location);
        let (g_bytes, g_files) = measure_dir_bounded(&global_dir, 20_000);
        let project_dir = (!project_path.trim().is_empty())
            .then(|| unbound_project::unbound_dir(Path::new(project_path)));
        let (p_bytes, p_files) = project_dir
            .as_deref()
            .map(|d| measure_dir_bounded(d, 20_000))
            .unwrap_or((0, 0));
        self.cache_telemetry.measured = true;
        self.cache_telemetry.global_cache_dir = global_dir;
        self.cache_telemetry.global_cache_bytes = g_bytes;
        self.cache_telemetry.global_cache_files = g_files;
        self.cache_telemetry.project_cache_dir = project_dir;
        self.cache_telemetry.project_cache_bytes = p_bytes;
        self.cache_telemetry.project_cache_files = p_files;
    }
}

pub fn detect_installed_editors() -> Vec<DetectedExternalEditor> {
    let candidates = [
        (ExternalScriptEditorChoice::VsCode, "code"),
        (ExternalScriptEditorChoice::Cursor, "cursor"),
        (ExternalScriptEditorChoice::Rider, "rider"),
        (ExternalScriptEditorChoice::Zed, "zed"),
        (ExternalScriptEditorChoice::Neovim, "nvim"),
        (ExternalScriptEditorChoice::VisualStudio, "devenv"),
    ];
    candidates
        .into_iter()
        .map(|(choice, binary)| {
            let installed = console::is_executable_on_path(binary)
                || (choice == ExternalScriptEditorChoice::Rider
                    && console::is_executable_on_path("rider.sh"));
            DetectedExternalEditor {
                choice,
                binary,
                installed,
            }
        })
        .collect()
}

pub fn resolve_global_cache_dir(custom_location: &str) -> PathBuf {
    let trimmed = custom_location.trim();
    if !trimmed.is_empty() {
        return PathBuf::from(trimmed);
    }
    if let Ok(xdg) = std::env::var("XDG_CACHE_HOME")
        && !xdg.is_empty()
    {
        return PathBuf::from(xdg).join("unbound");
    }
    if let Ok(home) = std::env::var("HOME")
        && !home.is_empty()
    {
        return PathBuf::from(home).join(".cache").join("unbound");
    }
    std::env::temp_dir().join("unbound-cache")
}

/// Bounded recursive directory size check (caps visited entries so huge folders never stall UI).
pub fn measure_dir_bounded(root: &Path, max_entries: usize) -> (u64, usize) {
    if !root.exists() {
        return (0, 0);
    }
    let mut total_bytes = 0u64;
    let mut file_count = 0usize;
    let mut visited = 0usize;
    let mut stack = vec![root.to_path_buf()];
    while let Some(dir) = stack.pop() {
        let Ok(entries) = std::fs::read_dir(&dir) else {
            continue;
        };
        for entry in entries.flatten() {
            visited += 1;
            if visited > max_entries {
                return (total_bytes, file_count);
            }
            let Ok(ft) = entry.file_type() else {
                continue;
            };
            if ft.is_symlink() {
                continue;
            }
            if ft.is_dir() {
                stack.push(entry.path());
            } else if ft.is_file() {
                file_count += 1;
                if let Ok(meta) = entry.metadata() {
                    total_bytes = total_bytes.saturating_add(meta.len());
                }
            }
        }
    }
    (total_bytes, file_count)
}

/// Safe, bounded cleanup of disposable shader/preview/thumbnail/GI cache subdirectories only.
/// Uses `symlink_metadata` on both each root and child target so symlinks are never traversed.
pub fn clean_safe_cache_subdirs(roots: &[&Path]) -> (u64, usize) {
    const SAFE_SUBDIRS: [&str; 6] = [
        "shaders",
        "shader-cache",
        "thumbnails",
        "previews",
        "gi-cache",
        "GI",
    ];
    let is_real_dir = |p: &Path| std::fs::symlink_metadata(p).is_ok_and(|m| m.file_type().is_dir());
    let mut freed_bytes = 0u64;
    let mut removed_files = 0usize;
    for root in roots {
        if !is_real_dir(root) {
            continue;
        }
        for sub in SAFE_SUBDIRS {
            let target = root.join(sub);
            if is_real_dir(&target) {
                let (bytes, files) = measure_dir_bounded(&target, 20_000);
                if std::fs::remove_dir_all(&target).is_ok() {
                    freed_bytes = freed_bytes.saturating_add(bytes);
                    removed_files = removed_files.saturating_add(files);
                }
            }
        }
    }
    (freed_bytes, removed_files)
}

pub fn format_bytes(bytes: u64) -> String {
    const KB: f64 = 1024.0;
    const MB: f64 = KB * 1024.0;
    const GB: f64 = MB * 1024.0;
    let b = bytes as f64;
    if b >= GB {
        format!("{:.2} GB", b / GB)
    } else if b >= MB {
        format!("{:.1} MB", b / MB)
    } else if b >= KB {
        format!("{:.1} KB", b / KB)
    } else {
        format!("{bytes} B")
    }
}

// ── Preferences Window Rendering ─────────────────────────────────────────────────────────────────

pub fn show_preferences(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    preferences_panel(ui, state, bridge, EditorPreferences::save_default);
}

pub(crate) fn preferences_panel(
    ui: &mut Ui,
    state: &mut EditorState,
    bridge: &EditorBridge,
    save: impl FnOnce(&EditorPreferences) -> anyhow::Result<()>,
) {
    let theme = state.theme.clone();
    let wide = ui.available_width() >= crate::theme::SETTINGS_BREAKPOINT;

    if wide {
        egui::Panel::left("preferences_sidebar")
            .exact_size(crate::theme::SETTINGS_RAIL)
            .resizable(false)
            .frame(
                egui::Frame::NONE
                    .fill(theme.panel_alt)
                    .inner_margin(Margin::same(8)),
            )
            .show(ui, |ui| {
                widgets::search_field(
                    ui,
                    &theme,
                    &mut state.preferences_ui.search_query,
                    "Search preferences",
                );
                ui.add_space(6.0);
                let q = state
                    .preferences_ui
                    .search_query
                    .trim()
                    .to_ascii_lowercase();
                egui::ScrollArea::vertical()
                    .id_salt("preferences_nav_scroll")
                    .show(ui, |ui| {
                        ui.spacing_mut().item_spacing.y = 2.0;
                        let mut found = false;
                        for section in PreferencesSection::ALL {
                            if !section.matches_query(&q) {
                                continue;
                            }
                            if !found && !state.preferences_ui.active_section.matches_query(&q) {
                                state.preferences_ui.active_section = section;
                            }
                            found = true;
                            if build_profiles::nav_item(
                                ui,
                                &theme,
                                section.icon(),
                                section.display_name(),
                                state.preferences_ui.active_section == section,
                            ) {
                                state.preferences_ui.active_section = section;
                            }
                        }
                        if !found {
                            ui.label(
                                RichText::new("No matching preferences")
                                    .size(11.5)
                                    .color(theme.text_3),
                            );
                        }
                    });
            });
    }

    let mut changed = false;
    let mut scene_patch: Option<EditorCameraPatch> = None;

    egui::CentralPanel::default()
        .frame(
            egui::Frame::NONE
                .fill(theme.panel)
                .inner_margin(Margin::same(14)),
        )
        .show(ui, |ui| {
            egui::ScrollArea::vertical()
                .id_salt((
                    "preferences_body",
                    state.preferences_ui.active_section as u8,
                ))
                .auto_shrink([false, false])
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 10.0;
                    ui.set_max_width(ui.available_width().min(960.0));

                    // Header bar
                    ui.horizontal(|ui| {
                        let section = state.preferences_ui.active_section;
                        widgets::icon_widget(ui, 18.0, section.icon(), theme.sem_prefab);
                        if wide {
                            ui.label(
                                crate::theme::heading(section.display_name())
                                    .size(19.)
                                    .color(theme.text),
                            );
                        } else {
                            egui::ComboBox::from_id_salt("preferences_section_combo")
                                .width((ui.available_width() - 40.0).clamp(110.0, 240.0))
                                .icon(widgets::combo_arrow)
                                .selected_text(section.display_name())
                                .show_ui(ui, |ui| {
                                    for sec in PreferencesSection::ALL {
                                        ui.selectable_value(
                                            &mut state.preferences_ui.active_section,
                                            sec,
                                            sec.display_name(),
                                        );
                                    }
                                });
                        }
                        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                            if ui
                                .add(
                                    egui::Button::new(
                                        RichText::new("Shortcuts...").size(11.5).color(theme.text),
                                    )
                                    .fill(theme.elevated)
                                    .stroke(Stroke::new(1.0, theme.border_strong))
                                    .corner_radius(theme.small_radius()),
                                )
                                .clicked()
                            {
                                state.open_tab(crate::layout::EditorTab::ShortcutsManager);
                            }
                        });
                    });

                    match state.preferences_ui.active_section {
                        PreferencesSection::General => {
                            changed |= show_general_section(ui, state, &theme);
                        }
                        PreferencesSection::ExternalTools => {
                            changed |= show_external_tools_section(ui, state, &theme);
                        }
                        PreferencesSection::Colors => {
                            changed |= show_colors_section(ui, state, &theme);
                        }
                        PreferencesSection::SceneView => {
                            let (sv_changed, patch) = show_scene_view_section(ui, state, &theme);
                            changed |= sv_changed;
                            scene_patch = patch;
                        }
                        PreferencesSection::GiCacheAndAssetPipeline => {
                            changed |= show_cache_section(ui, state, &theme);
                        }
                        PreferencesSection::Diagnostics => {
                            changed |= show_diagnostics_section(ui, state, &theme);
                        }
                    }
                });
        });

    if changed {
        state.preferences = state.preferences.clone().sanitized();
        let prefs = state.preferences.clone();
        prefs.apply_to_state(state);
        if let Err(err) = save(&state.preferences) {
            state.toast(format!("Failed to save preferences: {err}"));
        }
    }

    if let Some(patch) = scene_patch {
        bridge.send_command(
            NativeGuiCommand::EditorCameraSet {
                patch: Box::new(patch),
            },
            "Update Scene View Preferences",
            RefreshFlags::NONE,
        );
    }
}

fn show_general_section(ui: &mut Ui, state: &mut EditorState, theme: &Theme) -> bool {
    let mut changed = false;

    project_settings::settings_card(ui, theme, "Asset Pipeline & Play Mode", |ui| {
        widgets::property_row(ui, theme, "Auto Refresh", false, |ui| {
            let prev = state.preferences.general.auto_refresh;
            egui::ComboBox::from_id_salt("pref_auto_refresh")
                .width(ui.available_width().max(60.))
                .icon(widgets::combo_arrow)
                .selected_text(prev.display_name())
                .show_ui(ui, |ui| {
                    for mode in AutoRefreshMode::ALL {
                        ui.selectable_value(
                            &mut state.preferences.general.auto_refresh,
                            mode,
                            mode.display_name(),
                        );
                    }
                });
            changed |= state.preferences.general.auto_refresh != prev;
        });

        widgets::property_row(ui, theme, "Script Changes While Playing", false, |ui| {
            let prev = state.preferences.general.script_changes_while_playing;
            egui::ComboBox::from_id_salt("pref_script_changes_play")
                .width(ui.available_width().max(60.))
                .icon(widgets::combo_arrow)
                .selected_text(prev.display_name())
                .show_ui(ui, |ui| {
                    for mode in ScriptChangesWhilePlaying::ALL {
                        ui.selectable_value(
                            &mut state.preferences.general.script_changes_while_playing,
                            mode,
                            mode.display_name(),
                        );
                    }
                });
            changed |= state.preferences.general.script_changes_while_playing != prev;
        });

        widgets::property_row(ui, theme, "Default Scene", false, |ui| {
            let resp = ui.add(
                egui::TextEdit::singleline(&mut state.preferences.general.default_scene)
                    .hint_text("Assets/Scenes/SampleScene.unity (optional)")
                    .desired_width(f32::INFINITY),
            );
            changed |= resp.changed();
        });

        widgets::property_row(ui, theme, "Apply Playmode Tint", false, |ui| {
            changed |= ui
                .checkbox(
                    &mut state.preferences.general.apply_playmode_tint,
                    "Tint Menu Bar and Toolbar while in Play Mode",
                )
                .changed();
        });

        widgets::property_row(ui, theme, "Busy Progress Delay", false, |ui| {
            changed |= ui
                .add(
                    egui::Slider::new(
                        &mut state.preferences.general.busy_progress_delay,
                        0.0..=10.0,
                    )
                    .suffix(" s")
                    .max_decimals(1),
                )
                .changed();
        });

        widgets::property_row(ui, theme, "Interaction Mode", false, |ui| {
            let prev = state.preferences.general.interaction_mode;
            egui::ComboBox::from_id_salt("pref_interaction_mode")
                .width(ui.available_width().max(60.))
                .icon(widgets::combo_arrow)
                .selected_text(prev.display_name())
                .show_ui(ui, |ui| {
                    for mode in InteractionMode::ALL {
                        ui.selectable_value(
                            &mut state.preferences.general.interaction_mode,
                            mode,
                            mode.display_name(),
                        );
                    }
                });
            changed |= state.preferences.general.interaction_mode != prev;
        });

        if state.preferences.general.interaction_mode == InteractionMode::Custom {
            widgets::property_row(ui, theme, "Frame Throttling", false, |ui| {
                changed |= ui
                    .add(
                        egui::DragValue::new(
                            &mut state.preferences.general.custom_frame_throttling_ms,
                        )
                        .range(1..=100)
                        .suffix(" ms"),
                    )
                    .changed();
            });
        }

        widgets::property_row(ui, theme, "Verify Saving Assets", false, |ui| {
            changed |= ui
                .checkbox(
                    &mut state.preferences.general.verify_saving_assets,
                    "Confirm before saving modified project assets on exit",
                )
                .changed();
        });
    });

    // Editor Theme controls (reuses Theme preset cards, radius slider, and custom JSON Load/Export)
    let prev_preset = state.theme.preset;
    let prev_radius = state.theme.radius;
    project_settings::show_theme_preferences(ui, state);
    if state.theme.preset != prev_preset || (state.theme.radius - prev_radius).abs() > f32::EPSILON
    {
        state.preferences.general.theme_preset = state.theme.preset;
        changed = true;
    }

    ui.horizontal(|ui| {
        if reset_button(ui, theme, "Use Defaults").clicked() {
            state.preferences.general = GeneralPreferences::default();
            state.set_theme_preset(ThemePreset::Noir);
            changed = true;
            state.toast("Reset General preferences to defaults");
        }
    });

    changed
}

fn show_external_tools_section(ui: &mut Ui, state: &mut EditorState, theme: &Theme) -> bool {
    let mut changed = false;
    let detected = state.preferences_ui.ensure_detected_editors().to_vec();

    project_settings::settings_card(ui, theme, "External Script Editor", |ui| {
        widgets::property_row(ui, theme, "External Script Editor", false, |ui| {
            ui.horizontal(|ui| {
                let prev = state.preferences.external_tools.script_editor;
                egui::ComboBox::from_id_salt("pref_external_script_editor")
                    .width(240.0)
                    .icon(widgets::combo_arrow)
                    .selected_text(prev.display_name())
                    .show_ui(ui, |ui| {
                        for choice in ExternalScriptEditorChoice::ALL {
                            let badge = detected
                                .iter()
                                .find(|d| d.choice == choice)
                                .map(|d| if d.installed { " [Installed]" } else { "" })
                                .unwrap_or("");
                            let label = format!("{}{badge}", choice.display_name());
                            ui.selectable_value(
                                &mut state.preferences.external_tools.script_editor,
                                choice,
                                label,
                            );
                        }
                    });
                changed |= state.preferences.external_tools.script_editor != prev;
                if widgets::small_action(
                    ui,
                    theme,
                    IconKind::Refresh,
                    "Re-scan installed external code editors on PATH",
                    false,
                )
                .clicked()
                {
                    state.preferences_ui.refresh_detected_editors();
                    state.toast("Refreshed detected external code editors");
                }
            });
        });

        // Quick pills showing detected editors on this machine
        ui.horizontal_wrapped(|ui| {
            ui.label(
                RichText::new("Detected on PATH:")
                    .size(11.0)
                    .color(theme.text_3),
            );
            let mut any = false;
            for det in &detected {
                if det.installed {
                    any = true;
                    let selected = state.preferences.external_tools.script_editor == det.choice;
                    let fill = if selected {
                        theme.selected_strong
                    } else {
                        theme.elevated
                    };
                    let stroke = if selected {
                        Stroke::new(1.0, theme.sem_prefab)
                    } else {
                        Stroke::new(1.0, theme.border)
                    };
                    if ui
                        .add(
                            egui::Button::new(
                                RichText::new(det.choice.display_name())
                                    .size(11.0)
                                    .color(theme.text),
                            )
                            .fill(fill)
                            .stroke(stroke)
                            .corner_radius(theme.small_radius()),
                        )
                        .clicked()
                    {
                        state.preferences.external_tools.script_editor = det.choice;
                        changed = true;
                    }
                }
            }
            if !any {
                ui.label(
                    RichText::new("None found on PATH (using OS default or Custom)")
                        .size(11.0)
                        .color(theme.text_3),
                );
            }
        });

        if state.preferences.external_tools.script_editor == ExternalScriptEditorChoice::Custom {
            widgets::property_row(ui, theme, "Executable Path", false, |ui| {
                changed |= ui
                    .add(
                        egui::TextEdit::singleline(
                            &mut state.preferences.external_tools.custom_script_editor_path,
                        )
                        .hint_text("/usr/bin/code or /Applications/Zed.app")
                        .font(FontId::monospace(11.5))
                        .desired_width(f32::INFINITY),
                    )
                    .changed();
            });
            widgets::property_row(ui, theme, "External Script Editor Args", false, |ui| {
                changed |= ui
                    .add(
                        egui::TextEdit::singleline(
                            &mut state.preferences.external_tools.custom_script_editor_args,
                        )
                        .hint_text("--goto $(File):$(Line)")
                        .font(FontId::monospace(11.5))
                        .desired_width(f32::INFINITY),
                    )
                    .changed();
            });
            ui.label(
                RichText::new("Placeholders: $(File), $(Line), $(Column), $(ProjectPath) — passed directly as argv with no shell invocation.")
                    .size(10.5)
                    .color(theme.text_3),
            );
        }

        widgets::property_row(ui, theme, "Image Application", false, |ui| {
            changed |= ui
                .add(
                    egui::TextEdit::singleline(
                        &mut state.preferences.external_tools.image_application,
                    )
                    .hint_text("Open by file extension")
                    .desired_width(f32::INFINITY),
                )
                .changed();
        });
    });

    project_settings::settings_card(ui, theme, "Generate .csproj files for:", |ui| {
        let et = &mut state.preferences.external_tools;
        changed |= ui
            .checkbox(&mut et.csproj_embedded_packages, "Embedded packages")
            .changed();
        changed |= ui
            .checkbox(&mut et.csproj_local_packages, "Local packages")
            .changed();
        changed |= ui
            .checkbox(&mut et.csproj_registry_packages, "Registry packages")
            .changed();
        changed |= ui
            .checkbox(&mut et.csproj_git_packages, "Git packages")
            .changed();
        changed |= ui
            .checkbox(&mut et.csproj_builtin_packages, "Built-in packages")
            .changed();
        changed |= ui
            .checkbox(&mut et.csproj_player_projects, "Player projects")
            .changed();
        ui.add_space(4.0);
        if ui
            .add(
                egui::Button::new(
                    RichText::new("Regenerate project files")
                        .size(11.5)
                        .color(theme.text),
                )
                .fill(theme.elevated)
                .stroke(Stroke::new(1.0, theme.border_strong))
                .corner_radius(theme.small_radius()),
            )
            .clicked()
        {
            state.toast("Queued .csproj project file regeneration");
        }
    });

    ui.horizontal(|ui| {
        if reset_button(ui, theme, "Use Defaults").clicked() {
            state.preferences.external_tools = ExternalToolsPreferences::default();
            changed = true;
            state.toast("Reset External Tools preferences to defaults");
        }
    });

    changed
}

fn show_colors_section(ui: &mut Ui, state: &mut EditorState, theme: &Theme) -> bool {
    let mut changed = false;

    project_settings::settings_card(ui, theme, "General & Scene Colors", |ui| {
        changed |= color_pref_row(
            ui,
            theme,
            "Playmode tint",
            &mut state.preferences.colors.playmode_tint,
        );
        changed |= color_pref_row(
            ui,
            theme,
            "Scene View Grid",
            &mut state.preferences.colors.scene_view_grid,
        );
        changed |= color_pref_row(
            ui,
            theme,
            "Selected Outline",
            &mut state.preferences.colors.selected_outline,
        );
        changed |= color_pref_row(
            ui,
            theme,
            "Selected Wireframe",
            &mut state.preferences.colors.selected_wireframe,
        );
        changed |= color_pref_row(
            ui,
            theme,
            "Gizmo Wireframe",
            &mut state.preferences.colors.gizmo_wireframe,
        );
        if color_pref_row(
            ui,
            theme,
            "Prefab Tint",
            &mut state.preferences.colors.prefab_tint,
        ) {
            state.preferences.colors.custom_prefab_tint = true;
            changed = true;
        }
    });

    // Live Preview strip
    project_settings::settings_card(ui, theme, "Live Preview", |ui| {
        let play_col = state.preferences.colors.playmode_color();
        let tinted_bar = blend_color(theme.chrome, play_col, 0.22);
        egui::Frame::NONE
            .fill(tinted_bar)
            .stroke(Stroke::new(1.0, play_col))
            .corner_radius(theme.small_radius())
            .inner_margin(Margin::symmetric(10, 6))
            .show(ui, |ui| {
                ui.horizontal(|ui| {
                    widgets::icon_widget(ui, 14.0, IconKind::Play, play_col);
                    ui.label(
                        RichText::new("Play Mode Toolbar Tint Preview")
                            .size(12.0)
                            .strong()
                            .color(theme.text),
                    );
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        let prefab_col = state.preferences.colors.prefab_color();
                        widgets::pill_badge(
                            ui,
                            theme.panel,
                            prefab_col,
                            prefab_col,
                            "Prefab Accent",
                            false,
                        );
                        let outline_col =
                            rgba_to_color32(state.preferences.colors.selected_outline);
                        widgets::pill_badge(
                            ui,
                            theme.panel,
                            outline_col,
                            outline_col,
                            "Selection Outline",
                            false,
                        );
                    });
                });
            });
    });

    ui.horizontal(|ui| {
        if reset_button(ui, theme, "Use Defaults").clicked() {
            state.preferences.colors = ColorPreferences::default();
            if let Some(preset) = state.theme.preset {
                let fresh = Theme::from_preset(preset);
                state.theme.sem_prefab = fresh.sem_prefab;
                state.theme.sem_play = fresh.sem_play;
                state.theme_dirty = true;
            }
            changed = true;
            state.toast("Reset Colors preferences to defaults");
        }
    });

    changed
}

fn show_scene_view_section(
    ui: &mut Ui,
    state: &mut EditorState,
    theme: &Theme,
) -> (bool, Option<EditorCameraPatch>) {
    let mut changed = false;
    let mut send_cam_patch = false;

    project_settings::settings_card(ui, theme, "Scene Camera Navigation", |ui| {
        widgets::property_row(ui, theme, "Camera Speed", false, |ui| {
            if ui
                .add(
                    egui::Slider::new(&mut state.preferences.scene_view.camera_speed, 0.5..=50.0)
                        .max_decimals(2),
                )
                .changed()
            {
                changed = true;
                send_cam_patch = true;
            }
        });
        widgets::property_row(ui, theme, "Camera Easing", false, |ui| {
            changed |= ui
                .checkbox(
                    &mut state.preferences.scene_view.camera_easing,
                    "Smoothly ease camera movement and framing",
                )
                .changed();
        });
        widgets::property_row(ui, theme, "Camera Acceleration", false, |ui| {
            changed |= ui
                .checkbox(
                    &mut state.preferences.scene_view.camera_acceleration,
                    "Accelerate flythrough speed while holding movement keys",
                )
                .changed();
        });
    });

    project_settings::settings_card(ui, theme, "Grid, Gizmos & Selection", |ui| {
        widgets::property_row(ui, theme, "Gizmo Size", false, |ui| {
            changed |= ui
                .add(
                    egui::Slider::new(&mut state.preferences.scene_view.gizmo_size, 0.1..=3.0)
                        .max_decimals(2),
                )
                .changed();
        });
        widgets::property_row(ui, theme, "2D Grid Opacity", false, |ui| {
            changed |= ui
                .add(
                    egui::Slider::new(&mut state.preferences.scene_view.grid_opacity_2d, 0.0..=1.0)
                        .max_decimals(2),
                )
                .changed();
        });
        widgets::property_row(ui, theme, "3D Grid Opacity", false, |ui| {
            changed |= ui
                .add(
                    egui::Slider::new(&mut state.preferences.scene_view.grid_opacity_3d, 0.0..=1.0)
                        .max_decimals(2),
                )
                .changed();
        });
        widgets::property_row(ui, theme, "Selection Outline Thickness", false, |ui| {
            changed |= ui
                .add(
                    egui::Slider::new(
                        &mut state.preferences.scene_view.selection_outline_thickness,
                        1.0..=6.0,
                    )
                    .suffix(" px")
                    .max_decimals(1),
                )
                .changed();
        });
    });

    project_settings::settings_card(ui, theme, "Increment Snapping", |ui| {
        widgets::property_row(ui, theme, "Move Snap", false, |ui| {
            if ui
                .add(
                    egui::DragValue::new(&mut state.preferences.scene_view.snap_move)
                        .speed(0.05)
                        .range(0.01..=100.0)
                        .suffix(" m"),
                )
                .changed()
            {
                changed = true;
                send_cam_patch = true;
            }
        });
        widgets::property_row(ui, theme, "Rotate Snap", false, |ui| {
            if ui
                .add(
                    egui::DragValue::new(&mut state.preferences.scene_view.snap_rotate)
                        .speed(1.0)
                        .range(1.0..=90.0)
                        .suffix(" deg"),
                )
                .changed()
            {
                changed = true;
                send_cam_patch = true;
            }
        });
        widgets::property_row(ui, theme, "Scale Snap", false, |ui| {
            if ui
                .add(
                    egui::DragValue::new(&mut state.preferences.scene_view.snap_scale)
                        .speed(0.05)
                        .range(0.01..=10.0),
                )
                .changed()
            {
                changed = true;
                send_cam_patch = true;
            }
        });
    });

    ui.horizontal(|ui| {
        if reset_button(ui, theme, "Use Defaults").clicked() {
            state.preferences.scene_view = SceneViewPreferences::default();
            changed = true;
            send_cam_patch = true;
            state.toast("Reset Scene View preferences to defaults");
        }
    });

    let patch = send_cam_patch.then(|| EditorCameraPatch {
        fly_speed: Some(state.preferences.scene_view.camera_speed),
        move_snap: Some(state.preferences.scene_view.snap_move),
        rotate_snap: Some(state.preferences.scene_view.snap_rotate),
        scale_snap: Some(state.preferences.scene_view.snap_scale),
        ..Default::default()
    });
    (changed, patch)
}

fn show_cache_section(ui: &mut Ui, state: &mut EditorState, theme: &Theme) -> bool {
    let mut changed = false;

    if !state.preferences_ui.cache_telemetry.measured {
        let custom = state.preferences.cache.custom_cache_location.clone();
        let proj = state.status.project_path.clone();
        state.preferences_ui.refresh_cache_telemetry(&custom, &proj);
    }

    project_settings::settings_card(ui, theme, "GI Cache & Asset Pipeline Locations", |ui| {
        let global_path_str = state
            .preferences_ui
            .cache_telemetry
            .global_cache_dir
            .display()
            .to_string();
        let global_size = format_bytes(state.preferences_ui.cache_telemetry.global_cache_bytes);
        let global_files = state.preferences_ui.cache_telemetry.global_cache_files;

        widgets::property_row(ui, theme, "Global Cache Folder", false, |ui| {
            ui.label(
                RichText::new(&global_path_str)
                    .size(11.5)
                    .monospace()
                    .color(theme.text),
            );
        });
        widgets::property_row(ui, theme, "Global Cache Size", false, |ui| {
            ui.label(
                RichText::new(format!("{global_size} ({global_files} files)"))
                    .size(12.0)
                    .color(theme.text_2),
            );
        });

        if let Some(proj_dir) = &state.preferences_ui.cache_telemetry.project_cache_dir {
            let proj_path_str = proj_dir.display().to_string();
            let proj_size = format_bytes(state.preferences_ui.cache_telemetry.project_cache_bytes);
            let proj_files = state.preferences_ui.cache_telemetry.project_cache_files;
            widgets::property_row(ui, theme, "Project Cache Folder", false, |ui| {
                ui.label(
                    RichText::new(&proj_path_str)
                        .size(11.5)
                        .monospace()
                        .color(theme.text),
                );
            });
            widgets::property_row(ui, theme, "Project Cache Size", false, |ui| {
                ui.label(
                    RichText::new(format!("{proj_size} ({proj_files} files)"))
                        .size(12.0)
                        .color(theme.text_2),
                );
            });
        }

        widgets::property_row(ui, theme, "Maximum Cache Size (GB)", false, |ui| {
            changed |= ui
                .add(
                    egui::Slider::new(&mut state.preferences.cache.max_cache_size_gb, 1..=200)
                        .suffix(" GB"),
                )
                .changed();
        });

        widgets::property_row(ui, theme, "Custom Cache Override", false, |ui| {
            let resp = ui.add(
                egui::TextEdit::singleline(&mut state.preferences.cache.custom_cache_location)
                    .hint_text("Leave empty to use default global cache")
                    .font(FontId::monospace(11.5))
                    .desired_width(f32::INFINITY),
            );
            if resp.changed() {
                changed = true;
            }
            if resp.lost_focus() {
                let custom = state.preferences.cache.custom_cache_location.clone();
                let proj = state.status.project_path.clone();
                state.preferences_ui.refresh_cache_telemetry(&custom, &proj);
            }
        });

        ui.add_space(4.0);
        ui.horizontal(|ui| {
            if ui
                .add(
                    egui::Button::new(
                        RichText::new("Refresh Size").size(11.5).color(theme.text),
                    )
                    .fill(theme.elevated)
                    .stroke(Stroke::new(1.0, theme.border_strong))
                    .corner_radius(theme.small_radius()),
                )
                .clicked()
            {
                let custom = state.preferences.cache.custom_cache_location.clone();
                let proj = state.status.project_path.clone();
                state
                    .preferences_ui
                    .refresh_cache_telemetry(&custom, &proj);
            }

            if ui
                .add(
                    egui::Button::new(
                        RichText::new("Clean Cache")
                            .size(11.5)
                            .strong()
                            .color(theme.sem_warn),
                    )
                    .fill(theme.sem_warn_bg)
                    .stroke(Stroke::new(1.0, theme.sem_warn))
                    .corner_radius(theme.small_radius()),
                )
                .on_hover_text(
                    "Safely clears disposable shader, thumbnail, preview, and GI cache subdirectories",
                )
                .clicked()
            {
                let g = resolve_global_cache_dir(&state.preferences.cache.custom_cache_location);
                let p = (!state.status.project_path.trim().is_empty())
                    .then(|| unbound_project::unbound_dir(Path::new(&state.status.project_path)));
                let mut roots: Vec<&Path> = vec![g.as_path()];
                if let Some(pd) = p.as_deref() {
                    roots.push(pd);
                }
                let (freed, files) = clean_safe_cache_subdirs(&roots);
                let msg = if files > 0 {
                    format!("Cleaned {} ({files} cached files)", format_bytes(freed))
                } else {
                    "Shader/preview cache directories are already clean".to_string()
                };
                state.preferences_ui.cache_telemetry.last_clean_message = Some(msg.clone());
                let custom = state.preferences.cache.custom_cache_location.clone();
                let proj = state.status.project_path.clone();
                state
                    .preferences_ui
                    .refresh_cache_telemetry(&custom, &proj);
                state.toast(msg);
            }
        });

        if let Some(msg) = &state.preferences_ui.cache_telemetry.last_clean_message {
            ui.label(RichText::new(msg).size(11.0).color(theme.sem_ok));
        }
    });

    changed
}

fn show_diagnostics_section(ui: &mut Ui, state: &mut EditorState, theme: &Theme) -> bool {
    let mut changed = false;

    project_settings::settings_card(ui, theme, "Logging & Validation", |ui| {
        widgets::property_row(ui, theme, "Log Verbosity", false, |ui| {
            let prev = state.preferences.diagnostics.log_verbosity;
            egui::ComboBox::from_id_salt("pref_log_verbosity")
                .width(180.0)
                .icon(widgets::combo_arrow)
                .selected_text(prev.display_name())
                .show_ui(ui, |ui| {
                    for level in LogVerbosity::ALL {
                        ui.selectable_value(
                            &mut state.preferences.diagnostics.log_verbosity,
                            level,
                            level.display_name(),
                        );
                    }
                });
            changed |= state.preferences.diagnostics.log_verbosity != prev;
        });

        widgets::property_row(ui, theme, "Frame Timing Overlay", false, |ui| {
            changed |= ui
                .checkbox(
                    &mut state.preferences.diagnostics.frame_timing_overlay,
                    "Show frame timing & GPU render stats in Game View",
                )
                .changed();
        });

        widgets::property_row(ui, theme, "GPU Validation", false, |ui| {
            changed |= ui
                .checkbox(
                    &mut state.preferences.diagnostics.gpu_validation,
                    "Enable graphics API validation layers (takes effect on restart)",
                )
                .changed();
        });

        widgets::property_row(ui, theme, "Internal / Debug Inspector", false, |ui| {
            changed |= ui
                .checkbox(
                    &mut state.preferences.diagnostics.show_debug_inspector,
                    "Show serialized raw fields and internal properties in Inspector",
                )
                .changed();
        });
    });

    ui.horizontal(|ui| {
        if reset_button(ui, theme, "Use Defaults").clicked() {
            state.preferences.diagnostics = DiagnosticsPreferences::default();
            changed = true;
            state.toast("Reset Diagnostics preferences to defaults");
        }
    });

    changed
}

fn color_pref_row(ui: &mut Ui, theme: &Theme, label: &str, rgba: &mut [u8; 4]) -> bool {
    let mut changed = false;
    widgets::property_row(ui, theme, label, false, |ui| {
        ui.horizontal(|ui| {
            let mut c = rgba_to_color32(*rgba);
            if egui::color_picker::color_edit_button_srgba(
                ui,
                &mut c,
                egui::color_picker::Alpha::OnlyBlend,
            )
            .changed()
            {
                *rgba = [c.r(), c.g(), c.b(), c.a()];
                changed = true;
            }
            ui.label(
                RichText::new(format!(
                    "#{:02X}{:02X}{:02X}{:02X}",
                    rgba[0], rgba[1], rgba[2], rgba[3]
                ))
                .size(11.0)
                .monospace()
                .color(theme.text_3),
            );
        });
    });
    changed
}

fn reset_button(ui: &mut Ui, theme: &Theme, label: &str) -> egui::Response {
    ui.add(
        egui::Button::new(RichText::new(label).size(11.5).color(theme.text))
            .fill(theme.elevated)
            .stroke(Stroke::new(1.0, theme.border_strong))
            .corner_radius(theme.small_radius()),
    )
}

fn rgba_to_color32(rgba: [u8; 4]) -> Color32 {
    Color32::from_rgba_unmultiplied(rgba[0], rgba[1], rgba[2], rgba[3])
}

fn blend_color(bg: Color32, tint: Color32, strength: f32) -> Color32 {
    let s = strength.clamp(0.0, 1.0);
    let inv = 1.0 - s;
    Color32::from_rgb(
        (f32::from(bg.r()) * inv + f32::from(tint.r()) * s).round() as u8,
        (f32::from(bg.g()) * inv + f32::from(tint.g()) * s).round() as u8,
        (f32::from(bg.b()) * inv + f32::from(tint.b()) * s).round() as u8,
    )
}

// ── Shortcuts Manager UI State & Interactive ANSI Keyboard Map ───────────────────────────────────

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub enum ShortcutCategoryFilter {
    #[default]
    All,
    Conflicts,
    Category(ShortcutCategory),
}

#[derive(Clone, Debug)]
pub struct PendingRebindCapture {
    pub command_id: String,
    pub display_name: String,
    pub default_chord: Option<ShortcutChord>,
}

#[derive(Clone, Debug)]
pub struct PendingConflictResolution {
    pub command_id: String,
    pub display_name: String,
    pub default_chord: Option<ShortcutChord>,
    pub proposed_chord: ShortcutChord,
    pub conflicts: Vec<ShortcutConflict>,
}

#[derive(Clone, Debug)]
pub enum ProfileModalAction {
    Create,
    Duplicate { source: String },
    Rename { old_name: String },
}

#[derive(Clone, Debug, Default)]
pub struct ShortcutsManagerUiState {
    pub category_filter: ShortcutCategoryFilter,
    pub search_query: String,
    pub selected_command_id: Option<String>,
    pub selected_key_filter: Option<ShortcutKey>,
    pub mod_cmd: bool,
    pub mod_shift: bool,
    pub mod_alt: bool,
    pub mod_ctrl: bool,
    pub capturing: Option<PendingRebindCapture>,
    pub pending_conflict: Option<PendingConflictResolution>,
    pub profile_modal: Option<(ProfileModalAction, String)>,
    /// Cached key-status map keyed by `(compiled.revision, cmd, shift, alt, ctrl)` so painting
    /// all ~70 keycaps performs zero linear scans per frame.
    key_status_cache_key: (u64, bool, bool, bool, bool),
    key_status_cache: HashMap<ShortcutKey, KeyVisualStatus>,
}

impl ShortcutsManagerUiState {
    pub fn is_capturing(&self) -> bool {
        self.capturing.is_some()
    }
}

/// Visual keyboard cap color tokens matching Unity 6000.0 Shortcuts Manager semantics:
/// Blue = Global, Green = Contextual, Orange = Conflict.
const KEY_COLOR_GLOBAL: Color32 = Color32::from_rgb(0x2F, 0x6F, 0xD6);
const KEY_COLOR_CONTEXTUAL: Color32 = Color32::from_rgb(0x2B, 0x93, 0x5E);
const KEY_COLOR_CONFLICT: Color32 = Color32::from_rgb(0xE0, 0x7A, 0x1F);

/// Renders the full Unity 6000.0 interactive `Shortcuts Manager` window:
/// profile selector, visual ANSI keyboard map with modifier toggle pills & color coding,
/// category tree, search, live key-capture rebinding, and conflict resolution dialog.
pub fn show_shortcuts_manager(ui: &mut Ui, state: &mut EditorState) {
    shortcuts_panel(ui, state, |store| store.save_default());
}

pub(crate) fn shortcuts_panel(
    ui: &mut Ui,
    state: &mut EditorState,
    save: impl FnOnce(&shortcuts::ShortcutProfileStore) -> anyhow::Result<()>,
) {
    let theme = state.theme.clone();
    let mut store_changed = false;

    // Handle live keyboard capture when actively rebinding a command.
    if let Some(capture) = state.shortcuts_ui.capturing.clone() {
        let mut captured_chord: Option<ShortcutChord> = None;
        let mut cancelled = false;
        ui.ctx().input(|i| {
            for ev in &i.events {
                if let egui::Event::Key {
                    key,
                    pressed: true,
                    repeat: false,
                    modifiers,
                    ..
                } = ev
                {
                    if *key == egui::Key::Escape
                        && !modifiers.command
                        && !modifiers.ctrl
                        && !modifiers.alt
                        && !modifiers.shift
                    {
                        cancelled = true;
                        break;
                    }
                    if let Some(chord) = ShortcutChord::from_egui_event(*key, *modifiers) {
                        captured_chord = Some(chord);
                        break;
                    }
                }
            }
        });
        if cancelled {
            state.shortcuts_ui.capturing = None;
        } else if let Some(chord) = captured_chord {
            state.shortcuts_ui.capturing = None;
            let conflicts = state
                .shortcuts_compiled
                .detect_conflicts(&capture.command_id, chord);
            if conflicts.is_empty() {
                let prev_profile = state.shortcuts_store.active_profile.clone();
                state.shortcuts_store.set_binding(
                    &capture.command_id,
                    Some(chord),
                    capture.default_chord,
                );
                store_changed = true;
                let note = if state.shortcuts_store.active_profile != prev_profile {
                    format!(
                        "Created profile '{}' and bound {} -> {}",
                        state.shortcuts_store.active_profile,
                        capture.display_name,
                        chord.format_display()
                    )
                } else {
                    format!(
                        "Bound {} -> {}",
                        capture.display_name,
                        chord.format_display()
                    )
                };
                state.toast(note);
            } else {
                state.shortcuts_ui.pending_conflict = Some(PendingConflictResolution {
                    command_id: capture.command_id,
                    display_name: capture.display_name,
                    default_chord: capture.default_chord,
                    proposed_chord: chord,
                    conflicts,
                });
            }
        }
    }

    // ── Top Header: Profile Selector + Modifier Pills + Legend ───────────────────────────────────
    egui::Panel::top("shortcuts_manager_header")
        .show_separator_line(true)
        .frame(
            egui::Frame::NONE
                .fill(theme.panel_alt)
                .inner_margin(Margin::symmetric(12, 8)),
        )
        .show(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.spacing_mut().item_spacing = vec2(8.0, 4.0);
                ui.label(
                    RichText::new("Profile:")
                        .size(12.0)
                        .strong()
                        .color(theme.text),
                );
                let active_label = if state.shortcuts_store.is_default_active() {
                    "Default (Read-Only)"
                } else {
                    state.shortcuts_store.active_profile.as_str()
                };
                let mut switch_to_profile: Option<String> = None;
                egui::ComboBox::from_id_salt("shortcuts_profile_combo")
                    .width(180.0)
                    .icon(widgets::combo_arrow)
                    .selected_text(active_label)
                    .show_ui(ui, |ui| {
                        let def_selected = state.shortcuts_store.is_default_active();
                        if ui
                            .selectable_label(def_selected, "Default (Read-Only)")
                            .clicked()
                            && !def_selected
                        {
                            switch_to_profile = Some(DEFAULT_PROFILE_NAME.to_string());
                        }
                        for profile in &state.shortcuts_store.profiles {
                            let selected = state.shortcuts_store.active_profile == profile.name;
                            if ui.selectable_label(selected, &profile.name).clicked() && !selected {
                                switch_to_profile = Some(profile.name.clone());
                            }
                        }
                    });
                if let Some(target) = switch_to_profile
                    && state.shortcuts_store.set_active_profile(&target)
                {
                    store_changed = true;
                }

                widgets::toolbar_menu(ui, &theme, None, "Profile Actions", false, |ui| {
                    if ui.button("Create new profile...").clicked() {
                        state.shortcuts_ui.profile_modal =
                            Some((ProfileModalAction::Create, "My Profile".into()));
                        ui.close();
                    }
                    if ui.button("Duplicate active profile...").clicked() {
                        let src = state.shortcuts_store.active_profile.clone();
                        state.shortcuts_ui.profile_modal = Some((
                            ProfileModalAction::Duplicate {
                                source: src.clone(),
                            },
                            format!("{src} Copy"),
                        ));
                        ui.close();
                    }
                    let is_default = state.shortcuts_store.is_default_active();
                    if ui
                        .add_enabled(!is_default, egui::Button::new("Rename active profile..."))
                        .clicked()
                    {
                        let old_name = state.shortcuts_store.active_profile.clone();
                        state.shortcuts_ui.profile_modal = Some((
                            ProfileModalAction::Rename {
                                old_name: old_name.clone(),
                            },
                            old_name,
                        ));
                        ui.close();
                    }
                    if ui
                        .add_enabled(!is_default, egui::Button::new("Delete active profile"))
                        .clicked()
                    {
                        let name = state.shortcuts_store.active_profile.clone();
                        if state.shortcuts_store.delete_profile(&name).is_ok() {
                            store_changed = true;
                            state.toast(format!("Deleted shortcut profile '{name}'"));
                        }
                        ui.close();
                    }
                    ui.separator();
                    if ui
                        .add_enabled(!is_default, egui::Button::new("Reset profile to defaults"))
                        .clicked()
                    {
                        state.shortcuts_store.reset_active_profile();
                        store_changed = true;
                        state.toast("Reset active shortcut profile to defaults");
                        ui.close();
                    }
                });

                ui.separator();

                // Modifier toggle pills driving the visual keyboard map
                modifier_pill(
                    ui,
                    &theme,
                    shortcuts::cmd_label(),
                    &mut state.shortcuts_ui.mod_cmd,
                );
                modifier_pill(ui, &theme, "Shift", &mut state.shortcuts_ui.mod_shift);
                modifier_pill(
                    ui,
                    &theme,
                    shortcuts::alt_label(),
                    &mut state.shortcuts_ui.mod_alt,
                );
                if cfg!(target_os = "macos") {
                    modifier_pill(ui, &theme, "Ctrl", &mut state.shortcuts_ui.mod_ctrl);
                }

                ui.allocate_ui_with_layout(
                    vec2(234., 22.),
                    egui::Layout::right_to_left(egui::Align::Center),
                    |ui| {
                        ui.spacing_mut().item_spacing.x = 10.0;
                        legend_dot_rtl(ui, &theme, KEY_COLOR_CONFLICT, "Conflict");
                        legend_dot_rtl(ui, &theme, KEY_COLOR_CONTEXTUAL, "Contextual");
                        legend_dot_rtl(ui, &theme, KEY_COLOR_GLOBAL, "Global");
                    },
                );
            });
        });

    // ── Visual Interactive ANSI Keyboard Map (Top Pane) ──────────────────────────────────────────
    egui::Panel::top("shortcuts_keyboard_map_panel")
        .show_separator_line(true)
        .frame(
            egui::Frame::NONE
                .fill(theme.panel)
                .inner_margin(Margin::symmetric(12, 8)),
        )
        .show(ui, |ui| {
            egui::ScrollArea::horizontal()
                .id_salt("keyboard")
                .show(ui, |ui| {
                    paint_interactive_keyboard(ui, state, &theme);
                });
        });

    // ── Bottom Pane: Category Tree (Left) + Search & Binding Table (Right) ───────────────────────
    let conflict_count = state.shortcuts_compiled.conflict_count();
    let wide = ui.available_width() >= 540.0;
    if wide {
        egui::Panel::left("shortcuts_categories_sidebar")
            .exact_size(175.0)
            .resizable(false)
            .frame(
                egui::Frame::NONE
                    .fill(theme.panel_alt)
                    .inner_margin(Margin::same(8)),
            )
            .show(ui, |ui| {
                egui::ScrollArea::vertical()
                    .id_salt("shortcuts_cat_scroll")
                    .show(ui, |ui| {
                        ui.spacing_mut().item_spacing.y = 2.0;
                        if build_profiles::nav_item(
                            ui,
                            &theme,
                            IconKind::Layers,
                            "All Commands",
                            state.shortcuts_ui.category_filter == ShortcutCategoryFilter::All,
                        ) {
                            state.shortcuts_ui.category_filter = ShortcutCategoryFilter::All;
                        }
                        let conflicts_label = if conflict_count > 0 {
                            format!("Conflicts ({conflict_count})")
                        } else {
                            "Conflicts".to_string()
                        };
                        if build_profiles::nav_item(
                            ui,
                            &theme,
                            IconKind::Warning,
                            &conflicts_label,
                            state.shortcuts_ui.category_filter == ShortcutCategoryFilter::Conflicts,
                        ) {
                            state.shortcuts_ui.category_filter = ShortcutCategoryFilter::Conflicts;
                        }
                        ui.add_space(4.0);
                        ui.separator();
                        ui.add_space(4.0);
                        for cat in ShortcutCategory::ALL {
                            let icon = match cat {
                                ShortcutCategory::File => IconKind::Folder,
                                ShortcutCategory::Edit => IconKind::Settings,
                                ShortcutCategory::Tools => IconKind::MoveTool,
                                ShortcutCategory::SceneView => IconKind::Scene,
                                ShortcutCategory::PlayMode => IconKind::Play,
                                ShortcutCategory::Window => IconKind::Layout,
                                ShortcutCategory::MenuItem => IconKind::Script,
                            };
                            if build_profiles::nav_item(
                                ui,
                                &theme,
                                icon,
                                cat.display_name(),
                                state.shortcuts_ui.category_filter
                                    == ShortcutCategoryFilter::Category(cat),
                            ) {
                                state.shortcuts_ui.category_filter =
                                    ShortcutCategoryFilter::Category(cat);
                            }
                        }
                    });
            });
    }

    egui::CentralPanel::default()
        .frame(
            egui::Frame::NONE
                .fill(theme.panel)
                .inner_margin(Margin::same(10)),
        )
        .show(ui, |ui| {
            // Search + active key filter bar
            ui.horizontal_wrapped(|ui| {
                widgets::search_field(
                    ui,
                    &theme,
                    &mut state.shortcuts_ui.search_query,
                    "Search commands or shortcuts...",
                );
                if let Some(key) = state.shortcuts_ui.selected_key_filter {
                    ui.add_space(6.0);
                    widgets::pill_badge(
                        ui,
                        theme.selected,
                        theme.text,
                        theme.sem_prefab,
                        &format!("Key: {}", key.display_name()),
                        false,
                    );
                    if ui
                        .add(
                            egui::Button::new(RichText::new("Clear").size(11.0).color(theme.text))
                                .fill(theme.elevated)
                                .stroke(Stroke::new(1.0, theme.border))
                                .corner_radius(theme.small_radius()),
                        )
                        .clicked()
                    {
                        state.shortcuts_ui.selected_key_filter = None;
                    }
                }
            });

            if let Some(cap) = &state.shortcuts_ui.capturing {
                let mut cancel_capture = false;
                ui.add_space(6.0);
                egui::Frame::NONE
                    .fill(theme.selected)
                    .stroke(Stroke::new(1.0, theme.sem_prefab))
                    .corner_radius(theme.small_radius())
                    .inner_margin(Margin::symmetric(10, 5))
                    .show(ui, |ui| {
                        ui.horizontal(|ui| {
                            ui.label(
                                RichText::new(format!(
                                    "Listening for new shortcut for '{}' — press any key chord (Esc to cancel)...",
                                    cap.display_name
                                ))
                                .size(11.5)
                                .strong()
                                .color(theme.text),
                            );
                            if ui.button("Cancel").clicked() {
                                cancel_capture = true;
                            }
                        });
                    });
                if cancel_capture {
                    state.shortcuts_ui.capturing = None;
                }
            }

            ui.add_space(6.0);

            egui::ScrollArea::horizontal().id_salt("shortcut_columns").show(ui,|ui|{
            ui.set_width(ui.available_width().max(620.));
            let avail_w = ui.available_width() - 16.;
            let col_action_w = 94.;
            let col_shortcut_w = 158.;
            let col_cat_w = 96.0f32.min(avail_w * 0.16);
            let col_cmd_w = (avail_w - col_action_w - col_shortcut_w - col_cat_w - 24.0).max(120.0);

            egui::Frame::NONE
                .fill(theme.panel_alt)
                .inner_margin(Margin::symmetric(8, 4))
                .show(ui, |ui| {
                    ui.set_width(ui.available_width());
                    ui.horizontal(|ui| {
                        ui.spacing_mut().item_spacing.x = 6.0;
                        table_cell(ui, col_cmd_w, 16.0, |ui| {
                            ui.label(
                                RichText::new("Command")
                                    .size(11.0)
                                    .strong()
                                    .color(theme.text_2),
                            );
                        });
                        table_cell(ui, col_cat_w, 16.0, |ui| {
                            ui.label(
                                RichText::new("Category")
                                    .size(11.0)
                                    .strong()
                                    .color(theme.text_2),
                            );
                        });
                        table_cell(ui, col_shortcut_w, 16.0, |ui| {
                            ui.label(
                                RichText::new("Shortcut")
                                    .size(11.0)
                                    .strong()
                                    .color(theme.text_2),
                            );
                        });
                        table_cell(ui, col_action_w, 16.0, |ui| {
                            ui.label(
                                RichText::new("Actions")
                                    .size(11.0)
                                    .strong()
                                    .color(theme.text_2),
                            );
                        });
                    });
                });

            let q = state
                .shortcuts_ui
                .search_query
                .trim()
                .to_ascii_lowercase();
            let cat_filter = state.shortcuts_ui.category_filter;
            let key_filter = state.shortcuts_ui.selected_key_filter;
            let compiled = Arc::clone(&state.shortcuts_compiled);

            let mut begin_capture: Option<PendingRebindCapture> = None;
            let mut remove_cmd: Option<(String, Option<ShortcutChord>)> = None;
            let mut reset_cmd: Option<String> = None;

            egui::ScrollArea::vertical()
                .id_salt("shortcuts_binding_table_scroll")
                .auto_shrink([false, false])
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 2.0;
                    let mut shown = 0usize;
                    for entry in compiled.entries() {
                        match cat_filter {
                            ShortcutCategoryFilter::All => {}
                            ShortcutCategoryFilter::Conflicts => {
                                if !entry.is_conflicting {
                                    continue;
                                }
                            }
                            ShortcutCategoryFilter::Category(c) => {
                                if entry.category != c {
                                    continue;
                                }
                            }
                        }
                        if let Some(kf) = key_filter
                            && entry.active_chord.map(|c| c.key) != Some(kf)
                        {
                            continue;
                        }
                        if !q.is_empty() && !entry.search_haystack.contains(&q) {
                            continue;
                        }

                        shown += 1;
                        let is_selected = state
                            .shortcuts_ui
                            .selected_command_id
                            .as_deref()
                            == Some(entry.command_id.as_str());
                        let is_capturing = state
                            .shortcuts_ui
                            .capturing
                            .as_ref()
                            .is_some_and(|c| c.command_id == entry.command_id);

                        let row_bg = if is_capturing {
                            theme.selected_strong
                        } else if is_selected {
                            theme.selected
                        } else if shown % 2 == 0 {
                            theme.panel_alt
                        } else {
                            theme.panel
                        };

                        let row_resp = egui::Frame::NONE
                            .fill(row_bg)
                            .corner_radius(CornerRadius::same(3))
                            .inner_margin(Margin::symmetric(8, 3))
                            .show(ui, |ui| {
                                ui.set_width(ui.available_width());
                                ui.horizontal(|ui| {
                                    ui.spacing_mut().item_spacing.x = 6.0;
                                    table_cell(ui, col_cmd_w, 20.0, |ui| {
                                        ui.spacing_mut().item_spacing.x = 5.0;
                                        let dot_color = if entry.is_conflicting {
                                            Some(KEY_COLOR_CONFLICT)
                                        } else if entry.is_modified {
                                            Some(theme.sem_prefab)
                                        } else {
                                            None
                                        };
                                        if let Some(dc) = dot_color {
                                            let (r, _) = ui.allocate_exact_size(
                                                vec2(6.0, 6.0),
                                                Sense::hover(),
                                            );
                                            ui.painter().circle_filled(r.center(), 3.0, dc);
                                        }
                                        ui.add(
                                            egui::Label::new(
                                                RichText::new(&entry.display_name)
                                                    .size(12.0)
                                                    .color(theme.text),
                                            )
                                            .truncate(),
                                        );
                                    });

                                    table_cell(ui, col_cat_w, 20.0, |ui| {
                                        ui.label(
                                            RichText::new(entry.category.display_name())
                                                .size(11.0)
                                                .color(theme.text_3),
                                        );
                                    });

                                    table_cell(ui, col_shortcut_w, 20.0, |ui| {
                                        if is_capturing {
                                            ui.label(
                                                RichText::new("Press keys...")
                                                    .size(11.5)
                                                    .strong()
                                                    .color(theme.sem_prefab),
                                            );
                                        } else if entry.active_display.is_empty() {
                                            ui.label(
                                                RichText::new("Unbound")
                                                    .size(11.0)
                                                    .italics()
                                                    .color(theme.text_3),
                                            );
                                        } else {
                                            let (pill_bg, pill_fg, pill_border) =
                                                if entry.is_conflicting {
                                                    (
                                                        KEY_COLOR_CONFLICT.linear_multiply(0.22),
                                                        KEY_COLOR_CONFLICT,
                                                        KEY_COLOR_CONFLICT,
                                                    )
                                                } else if entry.scope == ShortcutScope::Global {
                                                    (
                                                        KEY_COLOR_GLOBAL.linear_multiply(0.22),
                                                        theme.text,
                                                        KEY_COLOR_GLOBAL,
                                                    )
                                                } else {
                                                    (
                                                        KEY_COLOR_CONTEXTUAL.linear_multiply(0.22),
                                                        theme.text,
                                                        KEY_COLOR_CONTEXTUAL,
                                                    )
                                                };
                                            widgets::pill_badge(
                                                ui,
                                                pill_bg,
                                                pill_fg,
                                                pill_border,
                                                &entry.active_display,
                                                false,
                                            );
                                        }
                                    });

                                    table_cell(ui, col_action_w, 20.0, |ui| {
                                        ui.spacing_mut().item_spacing.x = 4.0;
                                        if ui
                                            .small_button("Rebind")
                                            .on_hover_text(
                                                "Press a new key combination (or double-click row)",
                                            )
                                            .clicked()
                                        {
                                            begin_capture = Some(PendingRebindCapture {
                                                command_id: entry.command_id.clone(),
                                                display_name: entry.display_name.clone(),
                                                default_chord: entry.default_chord,
                                            });
                                        }
                                        ui.menu_button("...",|ui| {
                                        if entry.active_chord.is_some()
                                            && ui
                                                .button("Remove")
                                                .on_hover_text("Unbind shortcut")
                                                .clicked()
                                        {
                                            ui.close();remove_cmd = Some((
                                                entry.command_id.clone(),
                                                entry.default_chord,
                                            ));
                                        }
                                        if entry.is_modified
                                            && ui
                                                .button("Reset")
                                                .on_hover_text("Reset to default binding")
                                                .clicked()
                                        {
                                            ui.close();reset_cmd = Some(entry.command_id.clone());
                                        }
                                        });
                                    });
                                });
                            })
                            .response
                            .interact(Sense::click());

                        if row_resp.clicked() {
                            state.shortcuts_ui.selected_command_id = Some(entry.command_id.clone());
                        }
                        if row_resp.double_clicked() {
                            begin_capture = Some(PendingRebindCapture {
                                command_id: entry.command_id.clone(),
                                display_name: entry.display_name.clone(),
                                default_chord: entry.default_chord,
                            });
                        }
                    }

                    if shown == 0 {
                        ui.add_space(16.0);
                        ui.label(
                            RichText::new("No matching commands for the current filter.")
                                .size(12.0)
                                .color(theme.text_3),
                        );
                    }
                });

            if let Some(cap) = begin_capture {
                state.shortcuts_ui.selected_command_id = Some(cap.command_id.clone());
                state.shortcuts_ui.capturing = Some(cap);
            }
            if let Some((cmd_id, def_chord)) = remove_cmd {
                state.shortcuts_store.set_binding(&cmd_id, None, def_chord);
                store_changed = true;
            }
            if let Some(cmd_id) = reset_cmd {
                state.shortcuts_store.reset_binding(&cmd_id);
                store_changed = true;
            }
            });
        });

    // ── Conflict Resolution Dialog ───────────────────────────────────────────────────────────────
    if let Some(pending) = state.shortcuts_ui.pending_conflict.clone() {
        let mut resolution: Option<u8> = None; // 1 = Create Conflict, 2 = Reassign, 3 = Cancel
        egui::Window::new("Binding Conflict")
            .id(egui::Id::NULL.with("shortcuts_conflict_modal"))
            .collapsible(false)
            .resizable(false)
            .anchor(Align2::CENTER_CENTER, vec2(0.0, 0.0))
            .show(ui.ctx(), |ui| {
                ui.set_width((ui.ctx().content_rect().width() - 56.).clamp(200., 420.));
                ui.spacing_mut().item_spacing.y = 8.0;
                ui.label(
                    RichText::new(format!(
                        "The shortcut '{}' is already assigned to:",
                        pending.proposed_chord.format_display()
                    ))
                    .size(12.5)
                    .color(theme.text),
                );
                egui::Frame::NONE
                    .fill(theme.panel_alt)
                    .stroke(Stroke::new(1.0, KEY_COLOR_CONFLICT))
                    .corner_radius(theme.small_radius())
                    .inner_margin(Margin::same(8))
                    .show(ui, |ui| {
                        for c in &pending.conflicts {
                            ui.label(
                                RichText::new(format!(
                                    "• {} ({} — {})",
                                    c.display_name,
                                    c.category.display_name(),
                                    c.scope.display_name()
                                ))
                                .size(11.5)
                                .color(theme.text),
                            );
                        }
                    });
                ui.label(
                    RichText::new(format!(
                        "Assign '{}' to '{}'?",
                        pending.proposed_chord.format_display(),
                        pending.display_name
                    ))
                    .size(12.0)
                    .color(theme.text_2),
                );
                ui.horizontal_wrapped(|ui| {
                    if ui
                        .add(
                            egui::Button::new(
                                RichText::new("Reassign")
                                    .size(12.0)
                                    .strong()
                                    .color(theme.text),
                            )
                            .fill(theme.selected_strong)
                            .stroke(Stroke::new(1.0, theme.sem_prefab)),
                        )
                        .on_hover_text("Assign shortcut here and unbind the conflicting command(s)")
                        .clicked()
                    {
                        resolution = Some(2);
                    }
                    if ui
                        .add(
                            egui::Button::new(
                                RichText::new("Create Conflict")
                                    .size(12.0)
                                    .color(KEY_COLOR_CONFLICT),
                            )
                            .fill(KEY_COLOR_CONFLICT.linear_multiply(0.18))
                            .stroke(Stroke::new(1.0, KEY_COLOR_CONFLICT)),
                        )
                        .on_hover_text("Keep both bindings active (highlighted orange)")
                        .clicked()
                    {
                        resolution = Some(1);
                    }
                    if ui.button("Cancel").clicked() {
                        resolution = Some(3);
                    }
                });
            });

        match resolution {
            Some(1) => {
                // Create Conflict
                state.shortcuts_store.set_binding(
                    &pending.command_id,
                    Some(pending.proposed_chord),
                    pending.default_chord,
                );
                state.shortcuts_ui.pending_conflict = None;
                store_changed = true;
                state.toast(format!(
                    "Assigned {} -> {} (conflict kept)",
                    pending.display_name,
                    pending.proposed_chord.format_display()
                ));
            }
            Some(2) => {
                // Reassign: unbind conflicting commands then bind target
                for c in &pending.conflicts {
                    state
                        .shortcuts_store
                        .set_binding(&c.command_id, None, c.default_chord);
                }
                state.shortcuts_store.set_binding(
                    &pending.command_id,
                    Some(pending.proposed_chord),
                    pending.default_chord,
                );
                state.shortcuts_ui.pending_conflict = None;
                store_changed = true;
                state.toast(format!(
                    "Reassigned {} -> {}",
                    pending.proposed_chord.format_display(),
                    pending.display_name
                ));
            }
            Some(3) => {
                state.shortcuts_ui.pending_conflict = None;
            }
            _ => {}
        }
    }

    // ── Profile Create / Duplicate / Rename Modal ────────────────────────────────────────────────
    if let Some((action, mut name_buf)) = state.shortcuts_ui.profile_modal.clone() {
        let title = match &action {
            ProfileModalAction::Create => "Create Shortcut Profile",
            ProfileModalAction::Duplicate { .. } => "Duplicate Shortcut Profile",
            ProfileModalAction::Rename { .. } => "Rename Shortcut Profile",
        };
        let mut commit = false;
        let mut cancel = false;
        egui::Window::new(title)
            .id(egui::Id::NULL.with("shortcuts_profile_modal"))
            .collapsible(false)
            .resizable(false)
            .anchor(Align2::CENTER_CENTER, vec2(0.0, 0.0))
            .show(ui.ctx(), |ui| {
                ui.set_width((ui.ctx().content_rect().width() - 56.).clamp(200., 340.));
                ui.label(RichText::new("Profile name:").size(12.0).color(theme.text));
                let edit =
                    ui.add(egui::TextEdit::singleline(&mut name_buf).desired_width(f32::INFINITY));
                if edit.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter)) {
                    commit = true;
                }
                ui.add_space(6.0);
                ui.horizontal(|ui| {
                    if ui.button("Confirm").clicked() {
                        commit = true;
                    }
                    if ui.button("Cancel").clicked() {
                        cancel = true;
                    }
                });
            });

        if cancel {
            state.shortcuts_ui.profile_modal = None;
        } else if commit {
            let res = match &action {
                ProfileModalAction::Create => state.shortcuts_store.create_profile(&name_buf),
                ProfileModalAction::Duplicate { source } => {
                    state.shortcuts_store.duplicate_profile(source, &name_buf)
                }
                ProfileModalAction::Rename { old_name } => {
                    state.shortcuts_store.rename_profile(old_name, &name_buf)
                }
            };
            match res {
                Ok(clean) => {
                    state.shortcuts_ui.profile_modal = None;
                    store_changed = true;
                    state.toast(format!("Shortcut profile '{clean}' active"));
                }
                Err(err) => {
                    state.shortcuts_ui.profile_modal = Some((action, name_buf));
                    state.toast(err);
                }
            }
        } else {
            state.shortcuts_ui.profile_modal = Some((action, name_buf));
        }
    }

    if store_changed {
        state.recompile_shortcuts();
        if let Err(err) = save(&state.shortcuts_store) {
            state.toast(format!("Failed to save shortcuts: {err}"));
        }
    }
}

fn modifier_pill(ui: &mut Ui, theme: &Theme, label: &str, active: &mut bool) {
    let fill = if *active {
        KEY_COLOR_GLOBAL
    } else {
        theme.elevated
    };
    let fg = if *active {
        Color32::WHITE
    } else {
        theme.text_2
    };
    let stroke = if *active {
        Stroke::new(1.0, KEY_COLOR_GLOBAL)
    } else {
        Stroke::new(1.0, theme.border_strong)
    };
    if ui
        .add(
            egui::Button::new(RichText::new(label).size(11.5).strong().color(fg))
                .fill(fill)
                .stroke(stroke)
                .corner_radius(CornerRadius::same(12))
                .min_size(vec2(46.0, 22.0)),
        )
        .clicked()
    {
        *active = !*active;
    }
}

fn table_cell(ui: &mut Ui, width: f32, height: f32, body: impl FnOnce(&mut Ui)) {
    ui.allocate_ui_with_layout(
        vec2(width, height),
        egui::Layout::left_to_right(egui::Align::Center),
        |ui| {
            ui.set_min_width(width);
            ui.set_max_width(width);
            body(ui);
        },
    );
}

fn legend_dot_rtl(ui: &mut Ui, theme: &Theme, color: Color32, label: &str) {
    // Inside a `right_to_left` layout, emitting label first then swatch places `[swatch] label`
    // visually left-to-right with zero nested layout overlap.
    ui.label(RichText::new(label).size(11.0).color(theme.text_2));
    ui.add_space(-5.0);
    let (r, _) = ui.allocate_exact_size(vec2(10.0, 10.0), Sense::hover());
    ui.painter().rect_filled(r, CornerRadius::same(2), color);
}

#[derive(Clone, Copy)]
enum KeycapKind {
    Key(ShortcutKey),
    ModCmd,
    ModShift,
    ModAlt,
    ModCtrl,
    Decorative(&'static str),
    Gap,
}

#[derive(Clone, Copy)]
struct KeycapSpec {
    kind: KeycapKind,
    units: f32,
}

const fn k(key: ShortcutKey, units: f32) -> KeycapSpec {
    KeycapSpec {
        kind: KeycapKind::Key(key),
        units,
    }
}

const fn gap(units: f32) -> KeycapSpec {
    KeycapSpec {
        kind: KeycapKind::Gap,
        units,
    }
}

/// Paints the full interactive ANSI keyboard layout (6 rows + nav/arrow cluster) natively in `egui`.
fn paint_interactive_keyboard(ui: &mut Ui, state: &mut EditorState, theme: &Theme) {
    use ShortcutKey as SK;

    // Total width units: 15.0u main block + 0.5u gap + 3.0u nav/arrow cluster = 18.5u
    let total_units = 18.5f32;
    let gap_px = 3.0f32;
    let avail_w = ui.available_width().clamp(666.0, 1440.0);
    let unit_w = (avail_w + gap_px) / total_units - gap_px;
    let key_h = (unit_w * 0.72).clamp(22.0, 39.0);
    let row_gap = 5.0f32;
    let total_h = 6.0 * key_h + 5.0 * row_gap + 4.0;
    let board_w = total_units * (unit_w + gap_px) - gap_px;

    let (board_rect, _) = ui.allocate_exact_size(vec2(board_w, total_h), Sense::hover());
    let origin = board_rect.min;

    let main_rows: [&[KeycapSpec]; 6] = [
        // Row 0: Esc + F1..F12
        &[
            k(SK::Escape, 1.0),
            gap(0.5),
            k(SK::F1, 1.0),
            k(SK::F2, 1.0),
            k(SK::F3, 1.0),
            k(SK::F4, 1.0),
            gap(0.5),
            k(SK::F5, 1.0),
            k(SK::F6, 1.0),
            k(SK::F7, 1.0),
            k(SK::F8, 1.0),
            gap(0.5),
            k(SK::F9, 1.0),
            k(SK::F10, 1.0),
            k(SK::F11, 1.0),
            k(SK::F12, 1.0),
        ],
        // Row 1: Number row
        &[
            k(SK::Backtick, 1.0),
            k(SK::Num1, 1.0),
            k(SK::Num2, 1.0),
            k(SK::Num3, 1.0),
            k(SK::Num4, 1.0),
            k(SK::Num5, 1.0),
            k(SK::Num6, 1.0),
            k(SK::Num7, 1.0),
            k(SK::Num8, 1.0),
            k(SK::Num9, 1.0),
            k(SK::Num0, 1.0),
            k(SK::Minus, 1.0),
            k(SK::Equals, 1.0),
            k(SK::Backspace, 2.0),
        ],
        // Row 2: QWERTY
        &[
            k(SK::Tab, 1.5),
            k(SK::Q, 1.0),
            k(SK::W, 1.0),
            k(SK::E, 1.0),
            k(SK::R, 1.0),
            k(SK::T, 1.0),
            k(SK::Y, 1.0),
            k(SK::U, 1.0),
            k(SK::I, 1.0),
            k(SK::O, 1.0),
            k(SK::P, 1.0),
            k(SK::OpenBracket, 1.0),
            k(SK::CloseBracket, 1.0),
            k(SK::Backslash, 1.5),
        ],
        // Row 3: ASDF
        &[
            KeycapSpec {
                kind: KeycapKind::Decorative("Caps"),
                units: 1.75,
            },
            k(SK::A, 1.0),
            k(SK::S, 1.0),
            k(SK::D, 1.0),
            k(SK::F, 1.0),
            k(SK::G, 1.0),
            k(SK::H, 1.0),
            k(SK::J, 1.0),
            k(SK::K, 1.0),
            k(SK::L, 1.0),
            k(SK::Semicolon, 1.0),
            k(SK::Quote, 1.0),
            k(SK::Enter, 2.25),
        ],
        // Row 4: ZXCV
        &[
            KeycapSpec {
                kind: KeycapKind::ModShift,
                units: 2.25,
            },
            k(SK::Z, 1.0),
            k(SK::X, 1.0),
            k(SK::C, 1.0),
            k(SK::V, 1.0),
            k(SK::B, 1.0),
            k(SK::N, 1.0),
            k(SK::M, 1.0),
            k(SK::Comma, 1.0),
            k(SK::Period, 1.0),
            k(SK::Slash, 1.0),
            KeycapSpec {
                kind: KeycapKind::ModShift,
                units: 2.75,
            },
        ],
        // Row 5: Bottom modifiers + Space
        &[
            KeycapSpec {
                kind: if cfg!(target_os = "macos") {
                    KeycapKind::ModCtrl
                } else {
                    KeycapKind::ModCmd
                },
                units: 1.5,
            },
            KeycapSpec {
                kind: KeycapKind::ModAlt,
                units: 1.25,
            },
            KeycapSpec {
                kind: if cfg!(target_os = "macos") {
                    KeycapKind::ModCmd
                } else {
                    KeycapKind::Decorative("Win")
                },
                units: 1.25,
            },
            k(SK::Space, 6.25),
            KeycapSpec {
                kind: KeycapKind::ModAlt,
                units: 1.25,
            },
            KeycapSpec {
                kind: KeycapKind::ModCmd,
                units: 1.5,
            },
            KeycapSpec {
                kind: KeycapKind::Decorative("Fn"),
                units: 2.0,
            },
        ],
    ];

    let nav_rows: [(usize, &[KeycapSpec]); 4] = [
        (
            1,
            &[k(SK::Insert, 1.0), k(SK::Home, 1.0), k(SK::PageUp, 1.0)],
        ),
        (
            2,
            &[k(SK::Delete, 1.0), k(SK::End, 1.0), k(SK::PageDown, 1.0)],
        ),
        (4, &[gap(1.0), k(SK::ArrowUp, 1.0), gap(1.0)]),
        (
            5,
            &[
                k(SK::ArrowLeft, 1.0),
                k(SK::ArrowDown, 1.0),
                k(SK::ArrowRight, 1.0),
            ],
        ),
    ];

    let mod_cmd = state.shortcuts_ui.mod_cmd;
    let mod_shift = state.shortcuts_ui.mod_shift;
    let mod_alt = state.shortcuts_ui.mod_alt;
    let mod_ctrl = state.shortcuts_ui.mod_ctrl;
    let selected_key = state.shortcuts_ui.selected_key_filter;
    let cache_key = (
        state.shortcuts_compiled.revision,
        mod_cmd,
        mod_shift,
        mod_alt,
        mod_ctrl,
    );
    if state.shortcuts_ui.key_status_cache_key != cache_key {
        state.shortcuts_ui.key_status_cache = state
            .shortcuts_compiled
            .compute_key_statuses(mod_cmd, mod_shift, mod_alt, mod_ctrl);
        state.shortcuts_ui.key_status_cache_key = cache_key;
    }

    let mut clicked_key: Option<ShortcutKey> = None;
    let mut toggle_cmd = false;
    let mut toggle_shift = false;
    let mut toggle_alt = false;
    let mut toggle_ctrl = false;

    let mut draw_keycap = |row: usize, col_idx: usize, x: f32, y: f32, w: f32, spec: KeycapSpec| {
        if matches!(spec.kind, KeycapKind::Gap) {
            return;
        }
        let rect = Rect::from_min_size(pos2(x, y), vec2(w, key_h));
        let id = ui.scope_id().with(("kbd_key", row, col_idx));
        let resp = ui.interact(rect, id, Sense::click());

        let (label, fill, fg, border, is_selected) = match spec.kind {
            KeycapKind::Key(sk) => {
                let status = state
                    .shortcuts_ui
                    .key_status_cache
                    .get(&sk)
                    .copied()
                    .unwrap_or(KeyVisualStatus::Unbound);
                let sel = selected_key == Some(sk);
                let (bg, text_c, stroke_c) = match status {
                    KeyVisualStatus::Unbound => (theme.chrome, theme.text_2, theme.border_strong),
                    KeyVisualStatus::Global => (
                        blend_color(theme.panel, KEY_COLOR_GLOBAL, 0.27),
                        theme.sem_prefab,
                        blend_color(theme.border, theme.sem_prefab, 0.38),
                    ),
                    KeyVisualStatus::Contextual => (
                        blend_color(theme.panel, KEY_COLOR_CONTEXTUAL, 0.27),
                        theme.sem_ok,
                        blend_color(theme.border, theme.sem_ok, 0.38),
                    ),
                    KeyVisualStatus::Conflict => (
                        blend_color(theme.panel, KEY_COLOR_CONFLICT, 0.27),
                        theme.sem_warn,
                        blend_color(theme.border, theme.sem_warn, 0.38),
                    ),
                };
                let bg = if resp.hovered() {
                    blend_color(bg, Color32::WHITE, 0.12)
                } else {
                    bg
                };
                if resp.clicked() {
                    clicked_key = Some(sk);
                }
                (sk.keycap_label(), bg, text_c, stroke_c, sel)
            }
            KeycapKind::ModCmd => {
                if resp.clicked() {
                    toggle_cmd = true;
                }
                let bg = if mod_cmd {
                    KEY_COLOR_GLOBAL
                } else {
                    theme.panel_alt
                };
                let fg = if mod_cmd {
                    Color32::WHITE
                } else {
                    theme.text_2
                };
                (shortcuts::cmd_label(), bg, fg, theme.border_strong, mod_cmd)
            }
            KeycapKind::ModShift => {
                if resp.clicked() {
                    toggle_shift = true;
                }
                let bg = if mod_shift {
                    KEY_COLOR_GLOBAL
                } else {
                    theme.panel_alt
                };
                let fg = if mod_shift {
                    Color32::WHITE
                } else {
                    theme.text_2
                };
                ("Shift", bg, fg, theme.border_strong, mod_shift)
            }
            KeycapKind::ModAlt => {
                if resp.clicked() {
                    toggle_alt = true;
                }
                let bg = if mod_alt {
                    KEY_COLOR_GLOBAL
                } else {
                    theme.panel_alt
                };
                let fg = if mod_alt {
                    Color32::WHITE
                } else {
                    theme.text_2
                };
                (shortcuts::alt_label(), bg, fg, theme.border_strong, mod_alt)
            }
            KeycapKind::ModCtrl => {
                if resp.clicked() {
                    toggle_ctrl = true;
                }
                let bg = if mod_ctrl {
                    KEY_COLOR_GLOBAL
                } else {
                    theme.panel_alt
                };
                let fg = if mod_ctrl {
                    Color32::WHITE
                } else {
                    theme.text_2
                };
                ("Ctrl", bg, fg, theme.border_strong, mod_ctrl)
            }
            KeycapKind::Decorative(lbl) => {
                (lbl, theme.panel_alt, theme.text_3, theme.border, false)
            }
            KeycapKind::Gap => return,
        };

        let stroke = if is_selected {
            Stroke::new(2.0, Color32::WHITE)
        } else {
            Stroke::new(1.0, border)
        };
        ui.painter().rect(
            rect,
            CornerRadius::same(4),
            fill,
            stroke,
            egui::StrokeKind::Inside,
        );
        if !is_selected {
            ui.painter().hline(
                rect.left() + 3.0..=rect.right() - 3.,
                rect.bottom() - 2.,
                Stroke::new(2., border),
            );
        }
        let font_size = if label.len() > 3 && w < 44. { 10. } else { 13. };
        ui.painter().text(
            rect.center(),
            Align2::CENTER_CENTER,
            label,
            FontId::proportional(font_size),
            fg,
        );

        if let KeycapKind::Key(sk) = spec.kind {
            resp.on_hover_ui(|ui| {
                let cmds = state
                    .shortcuts_compiled
                    .commands_for_key(sk, mod_cmd, mod_shift, mod_alt, mod_ctrl);
                if cmds.is_empty() {
                    ui.label(
                        RichText::new(format!("{}: Unbound (click to filter)", sk.display_name()))
                            .size(11.0)
                            .color(theme.text_3),
                    );
                } else {
                    ui.label(
                        RichText::new(format!("{} bindings (click to filter):", sk.display_name()))
                            .size(11.0)
                            .strong()
                            .color(theme.text),
                    );
                    for c in cmds {
                        ui.label(
                            RichText::new(format!(
                                "• {} [{} — {}]",
                                c.display_name,
                                c.category.display_name(),
                                c.scope.display_name()
                            ))
                            .size(11.0)
                            .color(theme.text_2),
                        );
                    }
                }
            });
        }
    };

    // Paint main 6 rows
    for (row_idx, row_specs) in main_rows.iter().enumerate() {
        let y = origin.y + row_idx as f32 * (key_h + row_gap);
        let mut x = origin.x;
        for (col_idx, &spec) in row_specs.iter().enumerate() {
            let w = spec.units * (unit_w + gap_px) - gap_px;
            draw_keycap(row_idx, col_idx, x, y, w, spec);
            x += w + gap_px;
        }
    }

    // Paint nav + arrow cluster to the right of the main block
    let nav_origin_x = origin.x + 15.5 * (unit_w + gap_px);
    for &(row_idx, row_specs) in &nav_rows {
        let y = origin.y + row_idx as f32 * (key_h + row_gap);
        let mut x = nav_origin_x;
        for (col_idx, &spec) in row_specs.iter().enumerate() {
            let w = spec.units * (unit_w + gap_px) - gap_px;
            draw_keycap(row_idx, 100 + col_idx, x, y, w, spec);
            x += w + gap_px;
        }
    }

    if let Some(sk) = clicked_key {
        if state.shortcuts_ui.selected_key_filter == Some(sk) {
            state.shortcuts_ui.selected_key_filter = None;
        } else {
            state.shortcuts_ui.selected_key_filter = Some(sk);
        }
    }
    if toggle_cmd {
        state.shortcuts_ui.mod_cmd = !state.shortcuts_ui.mod_cmd;
    }
    if toggle_shift {
        state.shortcuts_ui.mod_shift = !state.shortcuts_ui.mod_shift;
    }
    if toggle_alt {
        state.shortcuts_ui.mod_alt = !state.shortcuts_ui.mod_alt;
    }
    if toggle_ctrl {
        state.shortcuts_ui.mod_ctrl = !state.shortcuts_ui.mod_ctrl;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn preferences_persistence_roundtrip_and_corrupt_recovery() {
        let dir = std::env::temp_dir().join(format!("unbound_prefs_test_{}", std::process::id()));
        let _ = std::fs::create_dir_all(&dir);
        let path = dir.join("preferences.json");

        let mut prefs = EditorPreferences::default();
        prefs.general.auto_refresh = AutoRefreshMode::EnabledOutsidePlaymode;
        prefs.general.script_changes_while_playing =
            ScriptChangesWhilePlaying::StopPlayingAndRecompile;
        prefs.general.apply_playmode_tint = false;
        prefs.general.busy_progress_delay = 2.5;
        prefs.external_tools.script_editor = ExternalScriptEditorChoice::Custom;
        prefs.external_tools.custom_script_editor_path = "/usr/bin/zed".into();
        prefs.external_tools.custom_script_editor_args = "$(File):$(Line)".into();
        prefs.colors.playmode_tint = [240, 80, 60, 255];
        prefs.colors.prefab_tint = [100, 220, 180, 255];
        prefs.colors.custom_prefab_tint = true;
        prefs.scene_view.camera_speed = 12.5;
        prefs.scene_view.snap_move = 0.5;
        prefs.diagnostics.show_debug_inspector = true;

        prefs.save_to(&path).unwrap();
        let loaded = EditorPreferences::load_from(&path);
        assert_eq!(loaded, prefs);

        // Corrupt JSON gracefully recovers to defaults without panic
        std::fs::write(&path, "{{corrupted_json").unwrap();
        let recovered = EditorPreferences::load_from(&path);
        assert_eq!(recovered, EditorPreferences::default());

        // Missing file also gracefully falls back to defaults
        let _ = std::fs::remove_file(&path);
        assert_eq!(
            EditorPreferences::load_from(&path),
            EditorPreferences::default()
        );

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn preferences_propagate_playmode_tint_and_external_script_editor_live() {
        let mut state = EditorState::new(ThemePreset::Noir);
        let mut prefs = EditorPreferences::default();
        prefs.external_tools.script_editor = ExternalScriptEditorChoice::Custom;
        prefs.external_tools.custom_script_editor_path = "/opt/bin/zed".into();
        prefs.external_tools.custom_script_editor_args = "$(File):$(Line)".into();
        prefs.colors.playmode_tint = [220, 64, 48, 255];
        prefs.colors.prefab_tint = [90, 210, 150, 255];
        prefs.colors.custom_prefab_tint = true;
        prefs.scene_view.camera_speed = 14.0;
        prefs.scene_view.snap_move = 1.0;
        prefs.scene_view.snap_rotate = 30.0;
        prefs.scene_view.snap_scale = 0.25;
        prefs.diagnostics.show_debug_inspector = true;

        prefs.apply_to_state(&mut state);

        assert_eq!(
            state.external_script_editor.as_deref(),
            Some("/opt/bin/zed")
        );
        assert_eq!(
            state.external_script_editor_args.as_deref(),
            Some("$(File):$(Line)")
        );
        assert_eq!(state.theme.sem_play, Color32::from_rgb(220, 64, 48));
        assert_eq!(state.theme.sem_prefab, Color32::from_rgb(90, 210, 150));
        assert_eq!(state.scene_fly_speed, 14.0);
        assert_eq!(state.scene_snap_step, 1.0);
        assert_eq!(state.scene_rotate_snap_step, 30.0);
        assert_eq!(state.scene_scale_snap_step, 0.25);
        assert!(state.inspector_debug_mode);

        // Verify custom template wires cleanly into console IDE launch spec builder
        // including Unity-style quoted placeholders like `"$(File)"`.
        let spec = console::build_ide_launch_spec_with_args(
            Path::new("/proj/Assets/Scripts/Hero.cs"),
            Some(Path::new("/proj")),
            Some(88),
            state.external_script_editor.as_deref(),
            Some("\"$(File)\" +$(Line)"),
            None,
            None,
            |_| false,
        );
        assert_eq!(spec.program, "/opt/bin/zed");
        assert_eq!(spec.args, vec!["/proj/Assets/Scripts/Hero.cs", "+88"]);

        // Two-way sync for Frame Timing Overlay toggle
        prefs.diagnostics.frame_timing_overlay = true;
        prefs.apply_to_state(&mut state);
        assert!(state.game_show_stats);
        prefs.diagnostics.frame_timing_overlay = false;
        prefs.apply_to_state(&mut state);
        assert!(!state.game_show_stats);
    }

    #[test]
    fn clean_safe_cache_subdirs_only_removes_cache_children_and_never_follows_symlinks() {
        let dir =
            std::env::temp_dir().join(format!("unbound_cache_clean_test_{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("shaders")).unwrap();
        std::fs::create_dir_all(dir.join("previews")).unwrap();
        std::fs::create_dir_all(dir.join("user_keep")).unwrap();
        std::fs::write(dir.join("shaders").join("a.bin"), vec![1u8; 256]).unwrap();
        std::fs::write(dir.join("previews").join("b.png"), vec![2u8; 128]).unwrap();
        std::fs::write(dir.join("user_keep").join("important.txt"), b"keep").unwrap();

        #[cfg(unix)]
        let symlink_guard = {
            let ext_target = dir.join("external_target");
            let ext_shaders = ext_target.join("shaders");
            std::fs::create_dir_all(&ext_shaders).unwrap();
            std::fs::write(ext_shaders.join("keep.bin"), b"do-not-delete").unwrap();

            let link_root = dir.join("symlinked_root");
            std::os::unix::fs::symlink(&ext_target, &link_root).unwrap();

            let child_link_target = dir.join("child_link_target");
            std::fs::create_dir_all(&child_link_target).unwrap();
            std::fs::write(child_link_target.join("keep2.bin"), b"do-not-delete").unwrap();
            std::os::unix::fs::symlink(&child_link_target, dir.join("gi-cache")).unwrap();
            (ext_shaders, child_link_target, link_root)
        };

        #[cfg(unix)]
        let (freed, files) = clean_safe_cache_subdirs(&[dir.as_path(), symlink_guard.2.as_path()]);
        #[cfg(not(unix))]
        let (freed, files) = clean_safe_cache_subdirs(&[dir.as_path()]);

        assert_eq!(freed, 384);
        assert_eq!(files, 2);
        assert!(!dir.join("shaders").exists());
        assert!(!dir.join("previews").exists());
        assert!(dir.join("user_keep").join("important.txt").exists());
        #[cfg(unix)]
        {
            assert!(symlink_guard.0.join("keep.bin").exists());
            assert!(symlink_guard.1.join("keep2.bin").exists());
        }

        let _ = std::fs::remove_dir_all(&dir);
    }
}
