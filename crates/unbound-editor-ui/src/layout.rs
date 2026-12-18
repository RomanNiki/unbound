//! Unity-style docking layout manager (`egui_dock`), native OS multi-window pop-out tabs,
//! built-in layout presets (`Default`, `2 by 3`, `4 Split`, `Tall`, `Wide`), `Shift+Space` tab
//! maximization, and multi-window JSON persistence in user config.

use egui_dock::{DockState, NodeIndex};
use serde::{Deserialize, Serialize};
use std::collections::HashSet;
use std::path::{Path, PathBuf};
use unbound_app::overlay::{MonitorWorkArea, SecondaryWindowGeometry};

/// Every standard Unity Editor window + arbitrary custom C# `EditorWindow` tabs.
#[derive(Clone, Debug, PartialEq, Eq, Hash, Serialize, Deserialize)]
pub enum EditorTab {
    // General
    Hierarchy,
    Scene,
    Game,
    Inspector,
    Project,
    Console,
    Search,
    // Rendering
    Lighting,
    LightExplorer,
    FrameDebugger,
    OcclusionCulling,
    // Animation
    Animation,
    Animator,
    AnimatorParameter,
    // Audio & AI
    AudioMixer,
    Navigation,
    // Analysis
    Profiler,
    PhysicsDebugger,
    // Project / Build / Packages / Validation / Preferences
    ProjectSettings,
    BuildSettings,
    Progress,
    PackageManager,
    SceneValidator,
    #[serde(alias = "ThemePreferences")]
    Preferences,
    ShortcutsManager,
    // Dynamic C# EditorWindow subclass tab (keyed by window_id)
    CustomWindow {
        window_id: String,
        title: String,
    },
}

impl EditorTab {
    pub fn title_str(&self) -> &str {
        match self {
            Self::Hierarchy => "Hierarchy",
            Self::Scene => "Scene",
            Self::Game => "Game",
            Self::Inspector => "Inspector",
            Self::Project => "Project",
            Self::Console => "Console",
            Self::Search => "Search",
            Self::Lighting => "Lighting",
            Self::LightExplorer => "Light Explorer",
            Self::FrameDebugger => "Frame Debugger",
            Self::OcclusionCulling => "Occlusion Culling",
            Self::Animation => "Animation",
            Self::Animator => "Animator",
            Self::AnimatorParameter => "Animator Parameter",
            Self::AudioMixer => "Audio Mixer",
            Self::Navigation => "Navigation",
            Self::Profiler => "Profiler",
            Self::PhysicsDebugger => "Physics Debugger",
            Self::ProjectSettings => "Project Settings",
            Self::BuildSettings => "Build Profiles",
            Self::Progress => "Progress",
            Self::PackageManager => "Package Manager",
            Self::SceneValidator => "Scene Validator",
            Self::Preferences => "Preferences",
            Self::ShortcutsManager => "Shortcuts",
            Self::CustomWindow { title, .. } => title.as_str(),
        }
    }

    pub fn title(&self) -> String {
        self.title_str().to_owned()
    }

    /// Returns `true` for closable utility and custom C# `EditorWindow` tabs that close cleanly
    /// when their popped-out OS window is closed, whereas core workspace tabs (`Hierarchy`,
    /// `Scene`, `Game`, `Inspector`, `Project`, `Console`) dock back into the main Editor window.
    pub fn is_utility_or_custom(&self) -> bool {
        !matches!(
            self,
            Self::Hierarchy
                | Self::Scene
                | Self::Game
                | Self::Inspector
                | Self::Project
                | Self::Console
        )
    }

    /// Parses a standard built-in tab name (used by environment/test layout hooks).
    pub fn from_env_name(raw: &str) -> Option<Self> {
        match raw.trim().to_ascii_lowercase().as_str() {
            "hierarchy" => Some(Self::Hierarchy),
            "scene" => Some(Self::Scene),
            "game" => Some(Self::Game),
            "inspector" => Some(Self::Inspector),
            "project" => Some(Self::Project),
            "console" => Some(Self::Console),
            "search" => Some(Self::Search),
            "lighting" => Some(Self::Lighting),
            "lightexplorer" | "light_explorer" => Some(Self::LightExplorer),
            "framedebugger" | "frame_debugger" => Some(Self::FrameDebugger),
            "occlusionculling" | "occlusion_culling" => Some(Self::OcclusionCulling),
            "animation" => Some(Self::Animation),
            "animator" => Some(Self::Animator),
            "animatorparameter" | "animator_parameter" => Some(Self::AnimatorParameter),
            "audiomixer" | "audio_mixer" => Some(Self::AudioMixer),
            "navigation" => Some(Self::Navigation),
            "profiler" => Some(Self::Profiler),
            "physicsdebugger" | "physics_debugger" => Some(Self::PhysicsDebugger),
            "projectsettings" | "project_settings" => Some(Self::ProjectSettings),
            "buildsettings" | "build_settings" | "buildprofiles" => Some(Self::BuildSettings),
            "progress" => Some(Self::Progress),
            "packagemanager" | "package_manager" => Some(Self::PackageManager),
            "scenevalidator" | "scene_validator" => Some(Self::SceneValidator),
            "preferences" | "themepreferences" | "theme_preferences" => Some(Self::Preferences),
            "shortcuts" | "shortcutsmanager" | "shortcuts_manager" => Some(Self::ShortcutsManager),
            _ => None,
        }
    }

    /// Matches two tabs for uniqueness (`CustomWindow` tabs match by `window_id` regardless of
    /// dynamic title updates).
    pub fn same_identity(&self, other: &Self) -> bool {
        match (self, other) {
            (Self::CustomWindow { window_id: a, .. }, Self::CustomWindow { window_id: b, .. }) => {
                a == b
            }
            _ => self == other,
        }
    }
}

pub const DEFAULT_SECONDARY_WINDOW_WIDTH: u32 = 1040;
pub const DEFAULT_SECONDARY_WINDOW_HEIGHT: u32 = 640;
pub const MIN_SECONDARY_WINDOW_WIDTH: u32 = 320;
pub const MIN_SECONDARY_WINDOW_HEIGHT: u32 = 240;
const MAX_SECONDARY_WINDOW_WIDTH: u32 = 7680;
const MAX_SECONDARY_WINDOW_HEIGHT: u32 = 4320;
const MIN_VISIBLE_TITLEBAR_W: i64 = 80;
const MIN_VISIBLE_TITLEBAR_H: i64 = 16;
const TITLEBAR_PROBE_HEIGHT: i64 = 48;

/// Persisted outer bounds and monitor affinity for a popped-out secondary native OS window.
#[derive(Clone, Debug, PartialEq, Eq, Serialize, Deserialize)]
pub struct SecondaryWindowBounds {
    pub x: Option<i32>,
    pub y: Option<i32>,
    pub width: u32,
    pub height: u32,
    #[serde(default)]
    pub maximized: bool,
    #[serde(default)]
    pub monitor_name: Option<String>,
}

impl Default for SecondaryWindowBounds {
    fn default() -> Self {
        Self {
            x: None,
            y: None,
            width: DEFAULT_SECONDARY_WINDOW_WIDTH,
            height: DEFAULT_SECONDARY_WINDOW_HEIGHT,
            maximized: false,
            monitor_name: None,
        }
    }
}

/// Clamps saved secondary OS window bounds against the currently connected monitors so a window
/// previously placed on a disconnected monitor opens safely centered and reachable on an active
/// monitor rather than off-screen.
pub fn clamp_bounds_to_monitors(
    bounds: &SecondaryWindowBounds,
    monitors: &[MonitorWorkArea],
) -> SecondaryWindowBounds {
    let mut width = bounds
        .width
        .clamp(MIN_SECONDARY_WINDOW_WIDTH, MAX_SECONDARY_WINDOW_WIDTH);
    let mut height = bounds
        .height
        .clamp(MIN_SECONDARY_WINDOW_HEIGHT, MAX_SECONDARY_WINDOW_HEIGHT);
    if monitors.is_empty() {
        return SecondaryWindowBounds {
            x: bounds.x,
            y: bounds.y,
            width,
            height,
            maximized: bounds.maximized,
            monitor_name: bounds.monitor_name.clone(),
        };
    }

    if let (Some(x), Some(y)) = (bounds.x, bounds.y) {
        let win_l = i64::from(x);
        let win_t = i64::from(y);
        let win_r = win_l + i64::from(width);
        let title_b = win_t + TITLEBAR_PROBE_HEIGHT;
        if let Some(hosting) = monitors.iter().find(|m| {
            let ml = i64::from(m.position_px.0);
            let mt = i64::from(m.position_px.1);
            let mr = ml + i64::from(m.size_px.0);
            let mb = mt + i64::from(m.size_px.1);
            let overlap_w = (win_r.min(mr) - win_l.max(ml)).max(0);
            let overlap_h = (title_b.min(mb) - win_t.max(mt)).max(0);
            overlap_w >= MIN_VISIBLE_TITLEBAR_W && overlap_h >= MIN_VISIBLE_TITLEBAR_H
        }) {
            width = width.min(hosting.size_px.0.max(MIN_SECONDARY_WINDOW_WIDTH));
            height = height.min(hosting.size_px.1.max(MIN_SECONDARY_WINDOW_HEIGHT));
            return SecondaryWindowBounds {
                x: Some(x),
                y: Some(y),
                width,
                height,
                maximized: bounds.maximized,
                monitor_name: hosting.name.clone().or_else(|| bounds.monitor_name.clone()),
            };
        }

        // Saved position is off-screen (e.g. second monitor disconnected): relocate safely onto
        // the named monitor if still present, otherwise the primary monitor (`monitors[0]`).
        let fallback = bounds
            .monitor_name
            .as_deref()
            .and_then(|name| monitors.iter().find(|m| m.name.as_deref() == Some(name)))
            .unwrap_or(&monitors[0]);
        width = width.min(fallback.size_px.0.max(MIN_SECONDARY_WINDOW_WIDTH));
        height = height.min(fallback.size_px.1.max(MIN_SECONDARY_WINDOW_HEIGHT));
        let cx = fallback.position_px.0 + (fallback.size_px.0.saturating_sub(width) / 2) as i32;
        let cy = fallback.position_px.1 + (fallback.size_px.1.saturating_sub(height) / 2) as i32;
        return SecondaryWindowBounds {
            x: Some(cx),
            y: Some(cy),
            width,
            height,
            maximized: bounds.maximized,
            monitor_name: fallback.name.clone(),
        };
    }

    let fallback = bounds
        .monitor_name
        .as_deref()
        .and_then(|name| monitors.iter().find(|m| m.name.as_deref() == Some(name)))
        .unwrap_or(&monitors[0]);
    width = width.min(fallback.size_px.0.max(MIN_SECONDARY_WINDOW_WIDTH));
    height = height.min(fallback.size_px.1.max(MIN_SECONDARY_WINDOW_HEIGHT));
    SecondaryWindowBounds {
        x: None,
        y: None,
        width,
        height,
        maximized: bounds.maximized,
        monitor_name: fallback.name.clone(),
    }
}

/// Dock state and persisted window bounds for one popped-out secondary OS Editor window.
#[derive(Clone, Debug, Serialize, Deserialize)]
pub struct SecondaryWindowLayout {
    pub id: u64,
    pub dock_state: DockState<EditorTab>,
    #[serde(default)]
    pub bounds: SecondaryWindowBounds,
}

impl SecondaryWindowLayout {
    pub fn tab_count(&self) -> usize {
        self.dock_state.iter_all_tabs().count()
    }

    pub fn is_empty(&self) -> bool {
        self.dock_state.iter_all_tabs().next().is_none()
    }

    pub fn active_tab_title_str(&self) -> Option<&str> {
        self.dock_state
            .focused_leaf()
            .and_then(|path| {
                self.dock_state[path]
                    .get_leaf()
                    .and_then(|leaf| leaf.tabs.get(leaf.active.0).map(EditorTab::title_str))
            })
            .or_else(|| {
                self.dock_state
                    .iter_leaves()
                    .find_map(|(_, leaf)| leaf.tabs.get(leaf.active.0).map(EditorTab::title_str))
            })
            .or_else(|| {
                self.dock_state
                    .iter_all_tabs()
                    .next()
                    .map(|(_, tab)| tab.title_str())
            })
    }

    /// Allocation-free check whether `current_title` already matches this window's computed title.
    pub fn matches_title(&self, current_title: &str) -> bool {
        const SUFFIX: &str = " — Unbound Editor";
        match self.active_tab_title_str() {
            Some(name) => current_title
                .strip_suffix(SUFFIX)
                .is_some_and(|prefix| prefix == name),
            None => current_title == "Unbound Editor",
        }
    }

    pub fn title(&self) -> String {
        match self.active_tab_title_str() {
            Some(name) => format!("{name} — Unbound Editor"),
            None => "Unbound Editor".into(),
        }
    }

    pub fn is_tab_visible(&self, tab: &EditorTab) -> bool {
        self.dock_state
            .iter_leaves()
            .any(|(_, leaf)| leaf.tabs.get(leaf.active.0) == Some(tab))
    }

    pub fn is_custom_window_visible(&self, window_id: &str) -> bool {
        self.dock_state.iter_leaves().any(|(_, leaf)| {
            matches!(
                leaf.tabs.get(leaf.active.0),
                Some(EditorTab::CustomWindow { window_id: id, .. }) if id == window_id
            )
        })
    }

    pub fn find_tab_path(&self, tab: &EditorTab) -> Option<egui_dock::TabPath> {
        match tab {
            EditorTab::CustomWindow { window_id, .. } => {
                find_custom_window_in_dock(&self.dock_state, window_id)
            }
            _ => self.dock_state.find_tab(tab),
        }
    }
}

/// Standard Unity Editor layout presets.
#[derive(Clone, Copy, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
pub enum LayoutPreset {
    #[default]
    Default,
    TwoByThree,
    FourSplit,
    Tall,
    Wide,
}

impl LayoutPreset {
    pub const ALL: [Self; 5] = [
        Self::Default,
        Self::TwoByThree,
        Self::FourSplit,
        Self::Tall,
        Self::Wide,
    ];

    pub const fn display_name(self) -> &'static str {
        match self {
            Self::Default => "Default",
            Self::TwoByThree => "2 by 3",
            Self::FourSplit => "4 Split",
            Self::Tall => "Tall",
            Self::Wide => "Wide",
        }
    }
}

pub(crate) enum DockAction {
    Float(EditorTab, egui::Rect),
    Join(EditorTab, EditorTab),
    Split(EditorTab, egui_dock::Split),
    PopOut(EditorTab),
    DockBackTab(EditorTab),
    DockBackAll,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
struct PersistedLayoutV2 {
    version: u32,
    main_dock: DockState<EditorTab>,
    #[serde(default)]
    secondary_windows: Vec<SecondaryWindowLayout>,
}

/// Manages the live `egui_dock::DockState<EditorTab>`, popped-out secondary OS windows,
/// built-in & custom named layouts, maximize-on-hover state, and disk persistence under
/// Unbound's user config directory.
pub struct EditorDockLayout {
    pub dock_state: DockState<EditorTab>,
    pub secondary_windows: Vec<SecondaryWindowLayout>,
    next_secondary_window_id: u64,
    pub active_preset: LayoutPreset,
    pub active_custom_layout: Option<String>,
    pub custom_layouts: Vec<String>,
    pub maximized_tab: Option<EditorTab>,
    pub saved_before_maximize: Option<DockState<EditorTab>>,
    pub hovered_tab: Option<EditorTab>,
    /// Which OS window was most recently hovered (`None` = main window, `Some(id)` = secondary).
    pub hovered_window: Option<u64>,
    /// Secondary OS window that should be raised/focused by the host on the next command drain.
    pub pending_focus_secondary: Option<u64>,
}

impl Default for EditorDockLayout {
    /// Returns a fresh in-memory Default layout without reading persisted disk state.
    fn default() -> Self {
        Self::from_preset(LayoutPreset::Default)
    }
}

impl EditorDockLayout {
    /// Builds a fresh in-memory layout from one of the built-in presets without reading disk state.
    pub fn from_preset(preset: LayoutPreset) -> Self {
        Self {
            dock_state: build_preset(preset),
            secondary_windows: Vec::new(),
            next_secondary_window_id: 1,
            active_preset: preset,
            active_custom_layout: None,
            custom_layouts: Vec::new(),
            maximized_tab: None,
            saved_before_maximize: None,
            hovered_tab: None,
            hovered_window: None,
            pending_focus_secondary: None,
        }
    }

    pub fn new() -> Self {
        let custom_layouts = Self::list_custom_layouts();
        if let Some((main_dock, secondary_windows)) = Self::load_from_disk() {
            let next_id = secondary_windows
                .iter()
                .map(|w| w.id)
                .max()
                .unwrap_or(0)
                .saturating_add(1);
            return Self {
                dock_state: main_dock,
                secondary_windows,
                next_secondary_window_id: next_id.max(1),
                active_preset: LayoutPreset::Default,
                active_custom_layout: None,
                custom_layouts,
                maximized_tab: None,
                saved_before_maximize: None,
                hovered_tab: None,
                hovered_window: None,
                pending_focus_secondary: None,
            };
        }
        let mut layout = Self::from_preset(LayoutPreset::Default);
        layout.custom_layouts = custom_layouts;
        layout
    }

    fn alloc_secondary_window_id(&mut self) -> u64 {
        let id = self.next_secondary_window_id.max(1);
        self.next_secondary_window_id = id.saturating_add(1);
        id
    }

    pub fn has_secondary_windows(&self) -> bool {
        !self.secondary_windows.is_empty()
    }

    pub fn secondary_window(&self, id: u64) -> Option<&SecondaryWindowLayout> {
        self.secondary_windows.iter().find(|w| w.id == id)
    }

    pub fn secondary_window_mut(&mut self, id: u64) -> Option<&mut SecondaryWindowLayout> {
        self.secondary_windows.iter_mut().find(|w| w.id == id)
    }

    /// Returns which OS window currently hosts `tab` (`Some(None)` = main window,
    /// `Some(Some(id))` = secondary OS window `id`, `None` = not currently open anywhere).
    pub fn find_tab_window(&self, tab: &EditorTab) -> Option<Option<u64>> {
        let in_main = match tab {
            EditorTab::CustomWindow { window_id, .. } => {
                find_custom_window_in_dock(&self.dock_state, window_id).is_some()
            }
            _ => self.dock_state.find_tab(tab).is_some(),
        };
        if in_main {
            return Some(None);
        }
        for sec in &self.secondary_windows {
            if sec.find_tab_path(tab).is_some() {
                return Some(Some(sec.id));
            }
        }
        None
    }

    pub fn active_display_name(&self) -> &str {
        self.active_custom_layout
            .as_deref()
            .unwrap_or_else(|| self.active_preset.display_name())
    }

    pub fn apply_preset(&mut self, preset: LayoutPreset) {
        self.maximized_tab = None;
        self.saved_before_maximize = None;
        self.active_preset = preset;
        self.active_custom_layout = None;
        self.dock_state = build_preset(preset);
        self.secondary_windows.clear();
        self.hovered_window = None;
    }

    /// Returns `true` when `tab` is currently the active (visible) tab of any dock leaf in either
    /// the main Editor window or any popped-out secondary OS window.
    pub fn is_tab_visible(&self, tab: &EditorTab) -> bool {
        self.dock_state
            .iter_leaves()
            .any(|(_, leaf)| leaf.tabs.get(leaf.active.0) == Some(tab))
            || self.secondary_windows.iter().any(|w| w.is_tab_visible(tab))
    }

    /// Returns `true` when a custom `EditorWindow` tab with `window_id` is currently
    /// active/visible in either the main Editor window or any secondary OS window.
    pub fn is_custom_window_visible(&self, window_id: &str) -> bool {
        self.dock_state.iter_leaves().any(|(_, leaf)| {
            matches!(
                leaf.tabs.get(leaf.active.0),
                Some(EditorTab::CustomWindow { window_id: id, .. }) if id == window_id
            )
        }) || self
            .secondary_windows
            .iter()
            .any(|w| w.is_custom_window_visible(window_id))
    }

    /// Finds the first dock path of a `CustomWindow` tab matching `window_id` (ignoring title).
    fn find_custom_window_tab(&self, window_id: &str) -> Option<egui_dock::TabPath> {
        find_custom_window_in_dock(&self.dock_state, window_id)
    }

    /// Focuses `tab` if it is already open (in the main window OR a secondary OS window), or opens
    /// it into the appropriate main dock leaf without duplicating tabs across OS windows.
    /// Returns `Some(secondary_window_id)` when the focused tab resides in a secondary OS window
    /// so the host can raise/focus that OS window.
    pub fn focus_or_open(&mut self, tab: EditorTab) -> Option<u64> {
        // First check if the tab is already hosted in a popped-out secondary OS window so we
        // raise it instead of duplicating it into the main window.
        for sec in &mut self.secondary_windows {
            if let Some(path) = sec.find_tab_path(&tab) {
                if let EditorTab::CustomWindow { title, .. } = &tab
                    && !title.is_empty()
                    && let egui_dock::Node::Leaf(leaf) = &mut sec.dock_state[path.node_path()]
                    && let Some(EditorTab::CustomWindow {
                        title: cur_title, ..
                    }) = leaf.tabs_mut().get_mut(path.tab.0)
                {
                    *cur_title = title.clone();
                }
                let _ = sec.dock_state.set_active_tab(path);
                sec.dock_state
                    .set_focused_node_and_surface(path.node_path());
                let id = sec.id;
                self.pending_focus_secondary = Some(id);
                return Some(id);
            }
        }

        if self.maximized_tab.is_some() {
            self.restore_from_maximize();
        }
        let existing = match &tab {
            EditorTab::CustomWindow { window_id, .. } => self.find_custom_window_tab(window_id),
            _ => self.dock_state.find_tab(&tab),
        };
        if let Some(path) = existing {
            if let EditorTab::CustomWindow { title, .. } = &tab
                && !title.is_empty()
                && let egui_dock::Node::Leaf(leaf) = &mut self.dock_state[path.node_path()]
                && let Some(EditorTab::CustomWindow {
                    title: cur_title, ..
                }) = leaf.tabs_mut().get_mut(path.tab.0)
            {
                *cur_title = title.clone();
            }
            let _ = self.dock_state.set_active_tab(path);
            self.dock_state
                .set_focused_node_and_surface(path.node_path());
            return None;
        }
        self.insert_tab_into_main_dock(tab);
        None
    }

    /// Inserts a tab that is not yet in the main dock into its preferred anchor leaf and focuses it.
    fn insert_tab_into_main_dock(&mut self, tab: EditorTab) {
        // Wide editors need a canvas. Keep existing and restored dock choices intact.
        if matches!(
            tab,
            EditorTab::ProjectSettings
                | EditorTab::BuildSettings
                | EditorTab::Progress
                | EditorTab::Animator
                | EditorTab::Animation
                | EditorTab::Profiler
                | EditorTab::PackageManager
                | EditorTab::Preferences
                | EditorTab::ShortcutsManager
                | EditorTab::Search
                | EditorTab::FrameDebugger
                | EditorTab::OcclusionCulling
                | EditorTab::PhysicsDebugger
                | EditorTab::AudioMixer
                | EditorTab::LightExplorer
                | EditorTab::Lighting
                | EditorTab::Scene
                | EditorTab::Game
        ) && let Some(anchor) = self
            .dock_state
            .find_tab(&EditorTab::Scene)
            .or_else(|| self.dock_state.find_tab(&EditorTab::Game))
        {
            self.dock_state
                .set_focused_node_and_surface(anchor.node_path());
        }
        self.dock_state.push_to_focused_leaf(tab);
    }

    /// Opens `tab` inside secondary window `sec_id`, or focuses it wherever it already lives
    /// (preventing duplicate tabs across main + secondary windows).
    pub fn open_tab_in_secondary(&mut self, sec_id: u64, tab: EditorTab) -> Option<u64> {
        if self.find_tab_window(&tab).is_some() {
            return self.focus_or_open(tab);
        }
        if let Some(sec) = self.secondary_window_mut(sec_id) {
            sec.dock_state.push_to_focused_leaf(tab);
            return Some(sec_id);
        }
        self.focus_or_open(tab)
    }

    /// Returns `true` if `tab` can be popped out from the main window into a new native OS window.
    pub fn can_pop_out_from_main(&self, tab: &EditorTab) -> bool {
        self.maximized_tab.is_none()
            && self.dock_state.iter_all_tabs().count() > 1
            && match tab {
                EditorTab::CustomWindow { window_id, .. } => {
                    self.find_custom_window_tab(window_id).is_some()
                }
                _ => self.dock_state.find_tab(tab).is_some(),
            }
    }

    /// Pops `tab` out of the main dock (or out of a multi-tab secondary OS window) into its own
    /// native OS window. Returns the newly allocated secondary window id on success.
    pub fn pop_out_tab(
        &mut self,
        tab: &EditorTab,
        bounds: Option<SecondaryWindowBounds>,
    ) -> Option<u64> {
        if self.maximized_tab.is_some() {
            self.restore_from_maximize();
        }
        let cascade = (self.secondary_windows.len() as i32) * 32;
        let default_bounds = SecondaryWindowBounds {
            x: if cascade > 0 {
                Some(120 + cascade)
            } else {
                None
            },
            y: if cascade > 0 {
                Some(120 + cascade)
            } else {
                None
            },
            ..SecondaryWindowBounds::default()
        };

        // 1. Try popping out from the main window (never leave the main window completely empty).
        let main_loc = match tab {
            EditorTab::CustomWindow { window_id, .. } => self.find_custom_window_tab(window_id),
            _ => self.dock_state.find_tab(tab),
        };
        if let Some(loc) = main_loc {
            if self.dock_state.iter_all_tabs().count() <= 1 {
                return None;
            }
            let removed = self.dock_state.remove_tab(loc)?;
            let id = self.alloc_secondary_window_id();
            self.secondary_windows.push(SecondaryWindowLayout {
                id,
                dock_state: DockState::new(vec![removed]),
                bounds: bounds.unwrap_or(default_bounds),
            });
            return Some(id);
        }

        // 2. Try popping out from a secondary OS window that currently hosts more than 1 tab.
        let src_idx = self
            .secondary_windows
            .iter()
            .position(|sec| sec.find_tab_path(tab).is_some())?;
        if self.secondary_windows[src_idx].tab_count() <= 1 {
            return None;
        }
        let loc = self.secondary_windows[src_idx].find_tab_path(tab)?;
        let removed = self.secondary_windows[src_idx].dock_state.remove_tab(loc)?;
        let id = self.alloc_secondary_window_id();
        self.secondary_windows.push(SecondaryWindowLayout {
            id,
            dock_state: DockState::new(vec![removed]),
            bounds: bounds.unwrap_or(default_bounds),
        });
        Some(id)
    }

    /// Docks a single `tab` from secondary OS window `sec_id` back into the main Editor window.
    /// Removes the secondary window if it becomes empty. Returns `true` if the tab was moved.
    pub fn dock_back_tab(&mut self, sec_id: u64, tab: &EditorTab) -> bool {
        let Some(idx) = self.secondary_windows.iter().position(|w| w.id == sec_id) else {
            return false;
        };
        let Some(loc) = self.secondary_windows[idx].find_tab_path(tab) else {
            return false;
        };
        let Some(removed) = self.secondary_windows[idx].dock_state.remove_tab(loc) else {
            return false;
        };
        if self.secondary_windows[idx].is_empty() {
            self.secondary_windows.remove(idx);
            if self.hovered_window == Some(sec_id) {
                self.hovered_window = None;
            }
        }
        let _ = self.focus_or_open(removed);
        true
    }

    /// Docks every tab from secondary OS window `sec_id` back into the main Editor window and
    /// removes the secondary window.
    pub fn dock_back_window(&mut self, sec_id: u64) -> Vec<EditorTab> {
        let Some(idx) = self.secondary_windows.iter().position(|w| w.id == sec_id) else {
            return Vec::new();
        };
        let sec = self.secondary_windows.remove(idx);
        if self.hovered_window == Some(sec_id) {
            self.hovered_window = None;
        }
        let tabs: Vec<EditorTab> = sec
            .dock_state
            .iter_all_tabs()
            .map(|(_, t)| t.clone())
            .collect();
        for tab in &tabs {
            let _ = self.focus_or_open(tab.clone());
        }
        tabs
    }

    /// Docks all open secondary OS windows back into the main Editor window.
    pub fn dock_all_secondary_windows(&mut self) {
        let ids: Vec<u64> = self.secondary_windows.iter().map(|w| w.id).collect();
        for id in ids {
            let _ = self.dock_back_window(id);
        }
    }

    /// Handles the user closing a secondary OS window via its native OS close button:
    /// core workspace tabs (`Hierarchy`, `Scene`, `Game`, `Inspector`, `Project`, `Console`)
    /// dock cleanly back into the main Editor window, while utility and custom `EditorWindow`
    /// tabs close cleanly (returning closed custom `window_id`s so managed C# `EditorWindow`
    /// instances are closed too). Never exits the main Editor.
    pub fn handle_secondary_window_closed(&mut self, sec_id: u64) -> Vec<String> {
        let Some(idx) = self.secondary_windows.iter().position(|w| w.id == sec_id) else {
            return Vec::new();
        };
        let sec = self.secondary_windows.remove(idx);
        if self.hovered_window == Some(sec_id) {
            self.hovered_window = None;
        }
        let mut closed_custom_windows = Vec::new();
        let tabs: Vec<EditorTab> = sec
            .dock_state
            .iter_all_tabs()
            .map(|(_, t)| t.clone())
            .collect();
        for tab in tabs {
            match tab {
                EditorTab::CustomWindow { window_id, .. } => {
                    closed_custom_windows.push(window_id);
                }
                other if other.is_utility_or_custom() => {}
                core_tab => {
                    let _ = self.focus_or_open(core_tab);
                }
            }
        }
        closed_custom_windows
    }

    /// Updates persisted OS bounds for secondary window `geom.id` from live window events.
    pub fn update_secondary_geometry(&mut self, geom: &SecondaryWindowGeometry) {
        if let Some(sec) = self.secondary_window_mut(geom.id.0) {
            sec.bounds.maximized = geom.maximized;
            if let Some(mon) = &geom.monitor_name {
                sec.bounds.monitor_name = Some(mon.clone());
            }
            if !geom.maximized {
                if geom.inner_size_px.0 >= MIN_SECONDARY_WINDOW_WIDTH
                    && geom.inner_size_px.1 >= MIN_SECONDARY_WINDOW_HEIGHT
                {
                    sec.bounds.width = geom.inner_size_px.0;
                    sec.bounds.height = geom.inner_size_px.1;
                }
                if let Some((x, y)) = geom.outer_position_px {
                    sec.bounds.x = Some(x);
                    sec.bounds.y = Some(y);
                }
            }
        }
    }

    pub fn cycle_window(&mut self, previous: bool) -> Option<u64> {
        let maximized = self.maximized_tab.clone();
        self.restore_from_maximize();
        let focused = maximized.clone().or_else(|| {
            if let Some(sec_id) = self.hovered_window
                && let Some(sec) = self.secondary_window_mut(sec_id)
                && let Some((_, tab)) = sec.dock_state.find_active_focused()
            {
                return Some(tab.clone());
            }
            self.dock_state
                .find_active_focused()
                .map(|(_, tab)| tab.clone())
        });
        let mut tabs: Vec<EditorTab> = self
            .dock_state
            .iter_all_tabs()
            .map(|(_, tab)| tab.clone())
            .collect();
        for sec in &self.secondary_windows {
            tabs.extend(sec.dock_state.iter_all_tabs().map(|(_, tab)| tab.clone()));
        }
        if tabs.is_empty() {
            return None;
        }
        let i = tabs.iter().position(|t| Some(t) == focused.as_ref());
        let next = if previous {
            (i.unwrap_or(0) + tabs.len() - 1) % tabs.len()
        } else {
            i.map_or(0, |i| (i + 1) % tabs.len())
        };
        let tab = tabs[next].clone();
        let focused_sec = self.focus_or_open(tab.clone());
        if maximized.is_some() && focused_sec.is_none() {
            self.toggle_maximize_tab(tab);
        }
        focused_sec
    }

    /// Closes all `CustomWindow` tabs matching `window_id` across main and secondary OS windows.
    pub fn close_custom_window(&mut self, window_id: &str) {
        if let Some(EditorTab::CustomWindow { window_id: id, .. }) = &self.maximized_tab
            && id == window_id
        {
            self.restore_from_maximize();
        }
        remove_custom_window_from_dock(&mut self.dock_state, window_id);
        if let Some(saved) = &mut self.saved_before_maximize {
            remove_custom_window_from_dock(saved, window_id);
        }
        for sec in &mut self.secondary_windows {
            remove_custom_window_from_dock(&mut sec.dock_state, window_id);
        }
        self.secondary_windows.retain(|sec| !sec.is_empty());
    }

    /// Removes every `CustomWindow` tab whose `window_id` is not in `live_ids`, and removes any
    /// duplicate tabs sharing the same `window_id` across main and secondary OS windows.
    pub fn prune_custom_windows(&mut self, live_ids: &HashSet<String>) {
        if let Some(EditorTab::CustomWindow { window_id, .. }) = &self.maximized_tab
            && !live_ids.contains(window_id)
        {
            self.restore_from_maximize();
        }
        let mut seen: HashSet<String> = HashSet::new();
        prune_dock_custom_windows_with_seen(&mut self.dock_state, live_ids, &mut seen);
        if let Some(saved) = &mut self.saved_before_maximize {
            let mut saved_seen: HashSet<String> = HashSet::new();
            prune_dock_custom_windows_with_seen(saved, live_ids, &mut saved_seen);
        }
        for sec in &mut self.secondary_windows {
            prune_dock_custom_windows_with_seen(&mut sec.dock_state, live_ids, &mut seen);
        }
        self.secondary_windows.retain(|sec| !sec.is_empty());
    }

    /// Closes a specific tab from the main dock or any secondary OS window (removing a secondary
    /// OS window automatically if its last tab is closed).
    pub fn close_tab(&mut self, tab: &EditorTab) {
        if self.maximized_tab.as_ref() == Some(tab) {
            self.restore_from_maximize();
        }
        let main_loc = match tab {
            EditorTab::CustomWindow { window_id, .. } => self.find_custom_window_tab(window_id),
            _ => self.dock_state.find_tab(tab),
        };
        if let Some(loc) = main_loc {
            self.dock_state.remove_tab(loc);
            return;
        }
        for sec in &mut self.secondary_windows {
            if let Some(loc) = sec.find_tab_path(tab) {
                sec.dock_state.remove_tab(loc);
                break;
            }
        }
        self.secondary_windows.retain(|sec| !sec.is_empty());
    }

    /// Resolve paths after the main dock pass. A drag or a close can invalidate node indices.
    pub(crate) fn rearrange(&mut self, action: DockAction) {
        match action {
            DockAction::PopOut(tab) => {
                let _ = self.pop_out_tab(&tab, None);
            }
            DockAction::DockBackTab(_) | DockAction::DockBackAll => {}
            other => {
                if self.maximized_tab.is_some() {
                    return;
                }
                rearrange_dock_state(&mut self.dock_state, other);
            }
        }
    }

    /// Resolve dock actions originating inside secondary OS window `sec_id`.
    pub(crate) fn rearrange_secondary(&mut self, sec_id: u64, action: DockAction) {
        match action {
            DockAction::PopOut(tab) => {
                let _ = self.pop_out_tab(&tab, None);
            }
            DockAction::DockBackTab(tab) => {
                self.dock_back_tab(sec_id, &tab);
            }
            DockAction::DockBackAll => {
                let _ = self.dock_back_window(sec_id);
            }
            other => {
                if let Some(sec) = self.secondary_window_mut(sec_id) {
                    rearrange_dock_state(&mut sec.dock_state, other);
                }
            }
        }
    }

    /// Maximizes a specific tab in the main window (or restores if already maximized).
    /// Tabs living in a popped-out secondary OS window are ignored to preserve single-instance
    /// tab uniqueness.
    pub fn toggle_maximize_tab(&mut self, tab: EditorTab) {
        if self.maximized_tab.is_some() {
            self.restore_from_maximize();
            return;
        }
        if matches!(self.find_tab_window(&tab), Some(Some(_))) {
            return;
        }
        let prev = std::mem::replace(&mut self.dock_state, DockState::new(vec![tab.clone()]));
        self.saved_before_maximize = Some(prev);
        self.maximized_tab = Some(tab);
    }

    /// Toggles `Shift+Space` maximization for the currently hovered (or focused) main-window tab.
    /// Does nothing when hovering a popped-out secondary OS window so tabs are never duplicated
    /// into the main window.
    pub fn toggle_maximize_hovered(&mut self) {
        if self.maximized_tab.is_some() {
            self.restore_from_maximize();
            return;
        }
        if self.hovered_window.is_some() {
            return;
        }
        let target = self
            .hovered_tab
            .as_ref()
            .filter(|t| self.find_tab_window(t) == Some(None))
            .cloned()
            .or_else(|| {
                self.dock_state
                    .find_active_focused()
                    .map(|(_, t)| t.clone())
            })
            .or_else(|| {
                (self.find_tab_window(&EditorTab::Scene) == Some(None)).then_some(EditorTab::Scene)
            })
            .or_else(|| {
                self.dock_state
                    .iter_all_tabs()
                    .next()
                    .map(|(_, t)| t.clone())
            });
        let Some(target) = target else {
            return;
        };
        let prev = std::mem::replace(&mut self.dock_state, DockState::new(vec![target.clone()]));
        self.saved_before_maximize = Some(prev);
        self.maximized_tab = Some(target);
    }

    pub fn restore_from_maximize(&mut self) {
        if let Some(prev) = self.saved_before_maximize.take() {
            self.dock_state = prev;
        }
        self.maximized_tab = None;
    }

    pub fn layout_file_path() -> PathBuf {
        crate::theme::ThemeSpec::default_config_dir().join("layout.json")
    }

    pub fn layouts_dir() -> PathBuf {
        crate::theme::ThemeSpec::default_config_dir().join("layouts")
    }

    /// Validates and sanitizes a user-supplied custom layout name so it can never escape the
    /// Unbound user config `layouts/` directory.
    pub fn sanitize_layout_name(raw: &str) -> Option<String> {
        let trimmed = raw.trim();
        if trimmed.is_empty() || trimmed == "." || trimmed == ".." {
            return None;
        }
        if trimmed.chars().any(|c| {
            matches!(
                c,
                '/' | '\\' | '\0' | ':' | '*' | '?' | '"' | '<' | '>' | '|'
            ) || c.is_control()
        }) {
            return None;
        }
        let capped: String = trimmed.chars().take(64).collect();
        if LayoutPreset::ALL
            .iter()
            .any(|p| p.display_name().eq_ignore_ascii_case(&capped))
        {
            return None;
        }
        Some(capped)
    }

    pub fn list_custom_layouts() -> Vec<String> {
        Self::list_custom_layouts_in(&Self::layouts_dir())
    }

    pub fn list_custom_layouts_in(dir: &Path) -> Vec<String> {
        let Ok(entries) = std::fs::read_dir(dir) else {
            return Vec::new();
        };
        let mut names = Vec::new();
        for entry in entries.flatten() {
            let path = entry.path();
            if path.extension().and_then(|e| e.to_str()) == Some("json")
                && let Some(stem) = path.file_stem().and_then(|s| s.to_str())
                && Self::sanitize_layout_name(stem).is_some()
            {
                names.push(stem.to_string());
            }
        }
        names.sort_by(|a, b| a.to_ascii_lowercase().cmp(&b.to_ascii_lowercase()));
        names
    }

    pub fn refresh_custom_layouts(&mut self) {
        self.custom_layouts = Self::list_custom_layouts();
    }

    pub fn save_custom_layout(&mut self, name: &str) -> anyhow::Result<String> {
        let dir = Self::layouts_dir();
        let saved = self.save_custom_layout_in(&dir, name)?;
        self.custom_layouts = Self::list_custom_layouts_in(&dir);
        Ok(saved)
    }

    pub fn save_custom_layout_in(&mut self, dir: &Path, name: &str) -> anyhow::Result<String> {
        let clean = Self::sanitize_layout_name(name).ok_or_else(|| {
            anyhow::anyhow!(
                "Invalid layout name (must be non-empty, avoid path characters, and not overwrite built-in presets)"
            )
        })?;
        std::fs::create_dir_all(dir)?;
        let path = dir.join(format!("{clean}.json"));
        self.write_dock_to_path(&path)?;
        self.active_custom_layout = Some(clean.clone());
        Ok(clean)
    }

    pub fn load_custom_layout(&mut self, name: &str) -> anyhow::Result<()> {
        let dir = Self::layouts_dir();
        self.load_custom_layout_in(&dir, name)
    }

    pub fn load_custom_layout_in(&mut self, dir: &Path, name: &str) -> anyhow::Result<()> {
        let clean = Self::sanitize_layout_name(name)
            .ok_or_else(|| anyhow::anyhow!("Invalid custom layout name"))?;
        let path = dir.join(format!("{clean}.json"));
        let (dock, mut secondary) = Self::read_dock_from_path(&path)
            .ok_or_else(|| anyhow::anyhow!("Could not load custom layout '{clean}'"))?;
        self.maximized_tab = None;
        self.saved_before_maximize = None;
        self.dock_state = dock;
        // Assign fresh runtime secondary window IDs so restoring a layout cleanly opens new
        // OS windows without colliding with any previously open window IDs.
        for sec in &mut secondary {
            sec.id = self.alloc_secondary_window_id();
        }
        self.secondary_windows = secondary;
        self.hovered_window = None;
        self.active_custom_layout = Some(clean);
        Ok(())
    }

    pub fn delete_custom_layout(&mut self, name: &str) -> anyhow::Result<()> {
        let dir = Self::layouts_dir();
        self.delete_custom_layout_in(&dir, name)?;
        self.custom_layouts = Self::list_custom_layouts_in(&dir);
        Ok(())
    }

    pub fn delete_custom_layout_in(&mut self, dir: &Path, name: &str) -> anyhow::Result<()> {
        let clean = Self::sanitize_layout_name(name)
            .ok_or_else(|| anyhow::anyhow!("Invalid custom layout name"))?;
        let path = dir.join(format!("{clean}.json"));
        if path.exists() {
            std::fs::remove_file(path)?;
        }
        if self.active_custom_layout.as_deref() == Some(clean.as_str()) {
            self.active_custom_layout = None;
        }
        Ok(())
    }

    fn write_dock_to_path(&self, path: &Path) -> anyhow::Result<()> {
        let mut main_dock = self
            .saved_before_maximize
            .as_ref()
            .unwrap_or(&self.dock_state)
            .clone();
        // Ephemeral session-scoped CustomWindow tabs must not be persisted across restarts.
        strip_custom_windows(&mut main_dock);
        let mut secondary_windows = Vec::with_capacity(self.secondary_windows.len());
        for sec in &self.secondary_windows {
            let mut dock = sec.dock_state.clone();
            strip_custom_windows(&mut dock);
            if dock.iter_all_tabs().next().is_some() {
                secondary_windows.push(SecondaryWindowLayout {
                    id: sec.id,
                    dock_state: dock,
                    bounds: sec.bounds.clone(),
                });
            }
        }
        let persisted = PersistedLayoutV2 {
            version: 2,
            main_dock,
            secondary_windows,
        };
        let mut json_val = serde_json::to_value(&persisted)?;
        // egui_dock leaves unrendered leaf rects as Rect::NOTHING (+/-inf), which JSON encodes as null.
        // Replace any null rect coordinates with 0.0 so layout files always deserialize cleanly.
        sanitize_dock_json(&mut json_val);
        if let Some(parent) = path.parent() {
            std::fs::create_dir_all(parent)?;
        }
        let text = serde_json::to_string_pretty(&json_val)?;
        std::fs::write(path, text)?;
        Ok(())
    }

    fn read_dock_from_path(
        path: &Path,
    ) -> Option<(DockState<EditorTab>, Vec<SecondaryWindowLayout>)> {
        let raw = std::fs::read_to_string(path).ok()?;
        let (mut main_dock, mut secondary_windows) = if let Ok(v2) =
            serde_json::from_str::<PersistedLayoutV2>(&raw)
            && v2.version >= 2
        {
            (v2.main_dock, v2.secondary_windows)
        } else {
            let dock: DockState<EditorTab> = serde_json::from_str(&raw).ok()?;
            (dock, Vec::new())
        };
        strip_custom_windows(&mut main_dock);
        let mut seen_tabs: HashSet<EditorTab> = HashSet::new();
        deduplicate_dock_tabs(&mut main_dock, &mut seen_tabs);
        for sec in &mut secondary_windows {
            strip_custom_windows(&mut sec.dock_state);
            deduplicate_dock_tabs(&mut sec.dock_state, &mut seen_tabs);
        }
        secondary_windows.retain(|sec| !sec.is_empty());
        // Ensure the main window always has at least one tab.
        if main_dock.iter_all_tabs().next().is_none() {
            let moved = secondary_windows
                .first()
                .and_then(|first_sec| first_sec.dock_state.iter_all_tabs().next())
                .map(|(_, tab)| tab.clone());
            if let Some(moved) = moved {
                main_dock = DockState::new(vec![moved.clone()]);
                if let Some(loc) = secondary_windows[0].find_tab_path(&moved) {
                    secondary_windows[0].dock_state.remove_tab(loc);
                }
                secondary_windows.retain(|sec| !sec.is_empty());
            } else {
                return None;
            }
        }
        Some((main_dock, secondary_windows))
    }

    pub fn save_to_disk(&self) -> anyhow::Result<()> {
        self.write_dock_to_path(&Self::layout_file_path())
    }

    pub fn load_from_disk() -> Option<(DockState<EditorTab>, Vec<SecondaryWindowLayout>)> {
        Self::read_dock_from_path(&Self::layout_file_path())
    }
}

fn rearrange_dock_state(dock: &mut DockState<EditorTab>, action: DockAction) {
    use egui_dock::{TabDestination, TabInsert};
    let tab = match &action {
        DockAction::Float(t, _) | DockAction::Join(t, _) | DockAction::Split(t, _) => t,
        DockAction::PopOut(_) | DockAction::DockBackTab(_) | DockAction::DockBackAll => return,
    };
    let Some(from) = dock.find_tab(tab) else {
        return;
    };
    let dst = match &action {
        DockAction::Float(_, rect) => {
            if !from.surface.is_main() && dock[from.node_path()].tabs_count() == 1 {
                return;
            }
            TabDestination::Window(*rect)
        }
        DockAction::Join(_, other) => {
            let Some(to) = dock.find_tab(other) else {
                return;
            };
            if from.node_path() == to.node_path() {
                return;
            }
            TabDestination::Node(to.node_path(), TabInsert::Append)
        }
        DockAction::Split(_, side) => {
            if dock[from.node_path()].tabs_count() < 2 {
                return;
            }
            TabDestination::Node(from.node_path(), TabInsert::Split(*side))
        }
        DockAction::PopOut(_) | DockAction::DockBackTab(_) | DockAction::DockBackAll => return,
    };
    dock.move_tab(from, dst);
    if let Some(path) = dock.find_tab(tab) {
        let _ = dock.set_active_tab(path);
        dock.set_focused_node_and_surface(path.node_path());
    }
}

fn find_custom_window_in_dock(
    dock: &DockState<EditorTab>,
    window_id: &str,
) -> Option<egui_dock::TabPath> {
    for (surface_idx, surface) in dock.iter_surfaces().enumerate() {
        if let Some(tree) = surface.node_tree() {
            for (node_idx, node) in tree.iter().enumerate() {
                if let egui_dock::Node::Leaf(leaf) = node {
                    for (tab_idx, t) in leaf.tabs().iter().enumerate() {
                        if let EditorTab::CustomWindow { window_id: id, .. } = t
                            && id == window_id
                        {
                            return Some(egui_dock::TabPath {
                                surface: egui_dock::SurfaceIndex(surface_idx),
                                node: NodeIndex(node_idx),
                                tab: egui_dock::TabIndex(tab_idx),
                            });
                        }
                    }
                }
            }
        }
    }
    None
}

fn deduplicate_dock_tabs(dock: &mut DockState<EditorTab>, seen: &mut HashSet<EditorTab>) {
    loop {
        let mut to_remove = None;
        let mut pass_seen = seen.clone();
        'outer: for (surface_idx, surface) in dock.iter_surfaces().enumerate() {
            if let Some(tree) = surface.node_tree() {
                for (node_idx, node) in tree.iter().enumerate() {
                    if let egui_dock::Node::Leaf(leaf) = node {
                        for (tab_idx, t) in leaf.tabs().iter().enumerate() {
                            if !pass_seen.insert(t.clone()) {
                                to_remove = Some(egui_dock::TabPath {
                                    surface: egui_dock::SurfaceIndex(surface_idx),
                                    node: NodeIndex(node_idx),
                                    tab: egui_dock::TabIndex(tab_idx),
                                });
                                break 'outer;
                            }
                        }
                    }
                }
            }
        }
        let Some(loc) = to_remove else {
            *seen = pass_seen;
            break;
        };
        dock.remove_tab(loc);
    }
}

fn remove_custom_window_from_dock(dock: &mut DockState<EditorTab>, window_id: &str) {
    loop {
        let mut to_remove = None;
        'outer: for (surface_idx, surface) in dock.iter_surfaces().enumerate() {
            if let Some(tree) = surface.node_tree() {
                for (node_idx, node) in tree.iter().enumerate() {
                    if let egui_dock::Node::Leaf(leaf) = node {
                        for (tab_idx, t) in leaf.tabs().iter().enumerate() {
                            if let EditorTab::CustomWindow { window_id: id, .. } = t
                                && id == window_id
                            {
                                to_remove = Some(egui_dock::TabPath {
                                    surface: egui_dock::SurfaceIndex(surface_idx),
                                    node: NodeIndex(node_idx),
                                    tab: egui_dock::TabIndex(tab_idx),
                                });
                                break 'outer;
                            }
                        }
                    }
                }
            }
        }
        let Some(loc) = to_remove else {
            break;
        };
        dock.remove_tab(loc);
    }
}

/// Removes all ephemeral `EditorTab::CustomWindow` tabs from a dock tree.
fn strip_custom_windows(dock: &mut DockState<EditorTab>) {
    let mut seen = HashSet::new();
    prune_dock_custom_windows_with_seen(dock, &HashSet::new(), &mut seen);
}

/// Removes `EditorTab::CustomWindow` tabs not present in `live_ids` (and any duplicate tabs for
/// the same `window_id` across multiple dock trees sharing `seen`).
fn prune_dock_custom_windows_with_seen(
    dock: &mut DockState<EditorTab>,
    live_ids: &HashSet<String>,
    seen: &mut HashSet<String>,
) {
    loop {
        let mut to_remove = None;
        let mut pass_seen = seen.clone();
        'outer: for (surface_idx, surface) in dock.iter_surfaces().enumerate() {
            if let Some(tree) = surface.node_tree() {
                for (node_idx, node) in tree.iter().enumerate() {
                    if let egui_dock::Node::Leaf(leaf) = node {
                        for (tab_idx, t) in leaf.tabs().iter().enumerate() {
                            if let EditorTab::CustomWindow { window_id, .. } = t
                                && (!live_ids.contains(window_id)
                                    || !pass_seen.insert(window_id.clone()))
                            {
                                to_remove = Some(egui_dock::TabPath {
                                    surface: egui_dock::SurfaceIndex(surface_idx),
                                    node: NodeIndex(node_idx),
                                    tab: egui_dock::TabIndex(tab_idx),
                                });
                                break 'outer;
                            }
                        }
                    }
                }
            }
        }
        let Some(loc) = to_remove else {
            *seen = pass_seen;
            break;
        };
        dock.remove_tab(loc);
    }
}

fn sanitize_dock_json(val: &mut serde_json::Value) {
    match val {
        serde_json::Value::Object(map) => {
            for (k, v) in map.iter_mut() {
                if (k == "x" || k == "y") && v.is_null() {
                    *v = serde_json::json!(0.0);
                } else {
                    sanitize_dock_json(v);
                }
            }
        }
        serde_json::Value::Array(arr) => {
            for item in arr {
                sanitize_dock_json(item);
            }
        }
        _ => {}
    }
}

/// Builds one of Unity's 5 canonical Editor layouts.
pub fn build_preset(preset: LayoutPreset) -> DockState<EditorTab> {
    match preset {
        LayoutPreset::Default => {
            // Keep the full-height Inspector visible when switching between files and logs.
            let mut dock = DockState::new(vec![EditorTab::Scene, EditorTab::Game]);
            let surface = dock.main_surface_mut();
            let [work, _] =
                surface.split_right(NodeIndex::root(), 0.746, vec![EditorTab::Inspector]);
            let [top, _] =
                surface.split_below(work, 0.711, vec![EditorTab::Project, EditorTab::Console]);
            surface.split_left(top, 0.249, vec![EditorTab::Hierarchy]);
            dock
        }
        LayoutPreset::TwoByThree => {
            // Left: Scene (top) + Game (bottom); Mid: Hierarchy (top) + Project (bottom); Right: Inspector + Console
            let mut dock = DockState::new(vec![EditorTab::Scene]);
            let surface = dock.main_surface_mut();
            let [left, right] =
                surface.split_right(NodeIndex::root(), 0.52, vec![EditorTab::Hierarchy]);
            let [_scene, _game] = surface.split_below(left, 0.50, vec![EditorTab::Game]);
            let [mid, far_right] = surface.split_right(right, 0.44, vec![EditorTab::Inspector]);
            let [_hier, _proj] = surface.split_below(mid, 0.50, vec![EditorTab::Project]);
            let [_insp, _con] = surface.split_below(far_right, 0.72, vec![EditorTab::Console]);
            dock
        }
        LayoutPreset::FourSplit => {
            let mut dock = DockState::new(vec![EditorTab::Scene]);
            let surface = dock.main_surface_mut();
            let [left, insp] =
                surface.split_right(NodeIndex::root(), 0.75, vec![EditorTab::Inspector]);
            let [top, bot] = surface.split_below(left, 0.55, vec![EditorTab::Project]);
            let [_scene, _game] = surface.split_right(top, 0.50, vec![EditorTab::Game]);
            let [_proj, _hier] =
                surface.split_right(bot, 0.50, vec![EditorTab::Hierarchy, EditorTab::Console]);
            let _ = insp;
            dock
        }
        LayoutPreset::Tall => {
            let mut dock = DockState::new(vec![EditorTab::Scene, EditorTab::Game]);
            let surface = dock.main_surface_mut();
            let [_vp, right] =
                surface.split_right(NodeIndex::root(), 0.62, vec![EditorTab::Hierarchy]);
            let [mid, _insp] = surface.split_right(right, 0.44, vec![EditorTab::Inspector]);
            let [_hier, _proj] =
                surface.split_below(mid, 0.50, vec![EditorTab::Project, EditorTab::Console]);
            dock
        }
        LayoutPreset::Wide => {
            let mut dock = DockState::new(vec![EditorTab::Scene, EditorTab::Game]);
            let surface = dock.main_surface_mut();
            let [top, bottom] = surface.split_below(
                NodeIndex::root(),
                0.66,
                vec![EditorTab::Project, EditorTab::Console],
            );
            let [_vp, _insp] = surface.split_right(top, 0.75, vec![EditorTab::Inspector]);
            let [_proj, _hier] = surface.split_left(bottom, 0.28, vec![EditorTab::Hierarchy]);
            dock
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn test_layout(preset: LayoutPreset) -> EditorDockLayout {
        EditorDockLayout {
            dock_state: build_preset(preset),
            secondary_windows: Vec::new(),
            next_secondary_window_id: 1,
            active_preset: preset,
            active_custom_layout: None,
            custom_layouts: Vec::new(),
            maximized_tab: None,
            saved_before_maximize: None,
            hovered_tab: None,
            hovered_window: None,
            pending_focus_secondary: None,
        }
    }

    #[test]
    fn next_previous_window_preserve_maximized_dock() {
        let mut layout = test_layout(LayoutPreset::Default);
        let n = layout.dock_state.iter_all_tabs().count();
        layout.toggle_maximize_tab(EditorTab::Game);
        layout.cycle_window(false);
        assert_ne!(layout.maximized_tab, Some(EditorTab::Game));
        layout.cycle_window(true);
        assert_eq!(layout.maximized_tab, Some(EditorTab::Game));
        layout.restore_from_maximize();
        assert_eq!(layout.dock_state.iter_all_tabs().count(), n);
    }

    #[test]
    fn all_layout_presets_serialize_and_maximize_restores() {
        for preset in LayoutPreset::ALL {
            let dock = build_preset(preset);
            let mut val = serde_json::to_value(&dock).unwrap();
            sanitize_dock_json(&mut val);
            let _: DockState<EditorTab> = serde_json::from_value(val).unwrap();
        }
        let mut layout = test_layout(LayoutPreset::Default);
        layout.hovered_tab = Some(EditorTab::Inspector);
        layout.toggle_maximize_hovered();
        assert_eq!(layout.maximized_tab, Some(EditorTab::Inspector));
        layout.toggle_maximize_hovered();
        assert!(layout.maximized_tab.is_none());
    }

    #[test]
    fn dock_moves_preserve_tabs_and_use_live_paths_after_each_change() {
        use EditorTab::*;
        let mut layout = test_layout(LayoutPreset::Default);
        let node =
            |layout: &EditorDockLayout, tab| layout.dock_state.find_tab(&tab).unwrap().node_path();
        let count = layout.dock_state.iter_all_tabs().count();
        layout.rearrange(DockAction::Split(Scene, egui_dock::Split::Right));
        assert_ne!(node(&layout, Scene), node(&layout, Game));
        layout.rearrange(DockAction::Join(Game, Scene));
        assert_eq!(node(&layout, Scene), node(&layout, Game));
        layout.rearrange(DockAction::Float(
            Inspector,
            egui::Rect::from_min_size(egui::pos2(40., 60.), egui::vec2(400., 400.)),
        ));
        assert!(!node(&layout, Inspector).surface.is_main());
        layout.rearrange(DockAction::Join(Inspector, Hierarchy));
        assert_eq!(node(&layout, Inspector), node(&layout, Hierarchy));
        layout.rearrange(DockAction::Join(Project, Lighting));
        assert_eq!(node(&layout, Project), node(&layout, Console));
        assert_eq!(layout.dock_state.iter_all_tabs().count(), count);
        layout.toggle_maximize_tab(Game);
        layout.rearrange(DockAction::Join(Game, Project));
        layout.restore_from_maximize();
        assert_eq!(node(&layout, Scene), node(&layout, Game));
    }

    #[test]
    fn custom_window_tabs_are_stripped_pruned_and_deduplicated_by_window_id() {
        let mut layout = test_layout(LayoutPreset::Default);
        let base_tabs = layout.dock_state.iter_all_tabs().count();

        // Opening the same window_id with a changed title must update and focus without duplicating.
        layout.focus_or_open(EditorTab::CustomWindow {
            window_id: "win:1:100".into(),
            title: "TMP_PackageResourceImporterWindow".into(),
        });
        layout.focus_or_open(EditorTab::CustomWindow {
            window_id: "win:1:100".into(),
            title: "TMP Importer".into(),
        });
        assert_eq!(layout.dock_state.iter_all_tabs().count(), base_tabs + 1);

        // A stale tab (e.g. restored from a previous session) is pruned even if not tracked in state.
        layout
            .dock_state
            .push_to_focused_leaf(EditorTab::CustomWindow {
                window_id: "win:0:50".into(),
                title: "TMP Importer".into(),
            });
        assert_eq!(layout.dock_state.iter_all_tabs().count(), base_tabs + 2);
        let live: HashSet<String> = ["win:1:100".to_string()].into_iter().collect();
        layout.prune_custom_windows(&live);
        assert_eq!(layout.dock_state.iter_all_tabs().count(), base_tabs + 1);

        // strip_custom_windows removes all ephemeral CustomWindow tabs while keeping standard tabs.
        strip_custom_windows(&mut layout.dock_state);
        assert_eq!(layout.dock_state.iter_all_tabs().count(), base_tabs);
    }

    #[test]
    fn custom_named_layouts_save_list_load_delete_and_sanitize() {
        assert_eq!(
            EditorDockLayout::sanitize_layout_name("  My Coding  ").as_deref(),
            Some("My Coding")
        );
        assert_eq!(EditorDockLayout::sanitize_layout_name(""), None);
        assert_eq!(EditorDockLayout::sanitize_layout_name("../escape"), None);
        assert_eq!(EditorDockLayout::sanitize_layout_name("Default"), None);
        assert_eq!(EditorDockLayout::sanitize_layout_name("2 by 3"), None);

        let dir = std::env::temp_dir().join(format!("unbound-layouts-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);

        let mut layout = test_layout(LayoutPreset::TwoByThree);
        layout.focus_or_open(EditorTab::Profiler);
        let saved = layout
            .save_custom_layout_in(&dir, "Profiling Setup")
            .unwrap();
        assert_eq!(saved, "Profiling Setup");
        assert_eq!(layout.active_display_name(), "Profiling Setup");
        assert_eq!(
            EditorDockLayout::list_custom_layouts_in(&dir),
            vec!["Profiling Setup".to_string()]
        );

        // Switch away to Tall, then load custom layout back and verify Profiler is restored.
        layout.apply_preset(LayoutPreset::Tall);
        assert_eq!(layout.active_display_name(), "Tall");
        assert!(layout.dock_state.find_tab(&EditorTab::Profiler).is_none());

        layout
            .load_custom_layout_in(&dir, "Profiling Setup")
            .unwrap();
        assert_eq!(layout.active_display_name(), "Profiling Setup");
        assert!(layout.dock_state.find_tab(&EditorTab::Profiler).is_some());

        // Delete custom layout and verify it disappears.
        layout
            .delete_custom_layout_in(&dir, "Profiling Setup")
            .unwrap();
        assert!(EditorDockLayout::list_custom_layouts_in(&dir).is_empty());
        assert_eq!(layout.active_custom_layout, None);
        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn pop_out_dock_back_focus_and_duplicate_prevention_across_os_windows() {
        let mut layout = test_layout(LayoutPreset::Default);
        let total_tabs = layout.dock_state.iter_all_tabs().count();

        // Pop out Game and Inspector into two simultaneous secondary OS windows.
        let game_win = layout
            .pop_out_tab(&EditorTab::Game, None)
            .expect("pop out Game");
        let insp_win = layout
            .pop_out_tab(&EditorTab::Inspector, None)
            .expect("pop out Inspector");
        assert_ne!(game_win, insp_win);
        assert_eq!(layout.secondary_windows.len(), 2);
        assert_eq!(
            layout.find_tab_window(&EditorTab::Game),
            Some(Some(game_win))
        );
        assert_eq!(
            layout.find_tab_window(&EditorTab::Inspector),
            Some(Some(insp_win))
        );
        assert!(layout.is_tab_visible(&EditorTab::Game));
        assert!(layout.is_tab_visible(&EditorTab::Inspector));
        assert!(layout.dock_state.find_tab(&EditorTab::Game).is_none());
        assert!(layout.dock_state.find_tab(&EditorTab::Inspector).is_none());

        // Attempting to open Game again focuses its secondary window without duplicating it.
        assert_eq!(layout.focus_or_open(EditorTab::Game), Some(game_win));
        assert!(layout.dock_state.find_tab(&EditorTab::Game).is_none());
        assert_eq!(
            layout.open_tab_in_secondary(insp_win, EditorTab::Game),
            Some(game_win)
        );

        // Add Console into Inspector's secondary window (not duplicated), then split/pop out again.
        assert_eq!(
            layout.open_tab_in_secondary(insp_win, EditorTab::Profiler),
            Some(insp_win)
        );
        assert_eq!(layout.secondary_window(insp_win).unwrap().tab_count(), 2);

        // Popping out the sole tab of a secondary window is a no-op.
        assert_eq!(layout.pop_out_tab(&EditorTab::Game, None), None);

        // Dock back Game into main window -> removes empty game_win.
        assert!(layout.dock_back_tab(game_win, &EditorTab::Game));
        assert_eq!(layout.secondary_windows.len(), 1);
        assert_eq!(layout.find_tab_window(&EditorTab::Game), Some(None));

        // Closing Inspector+Profiler secondary window via OS close docks Inspector back and closes Profiler.
        let closed_custom = layout.handle_secondary_window_closed(insp_win);
        assert!(closed_custom.is_empty());
        assert!(layout.secondary_windows.is_empty());
        assert_eq!(layout.find_tab_window(&EditorTab::Inspector), Some(None));
        assert_eq!(layout.find_tab_window(&EditorTab::Profiler), None);
        assert_eq!(layout.dock_state.iter_all_tabs().count(), total_tabs);
    }

    #[test]
    fn closing_secondary_custom_window_returns_window_id_and_cannot_empty_main_window() {
        let mut layout = test_layout(LayoutPreset::Default);
        let custom = EditorTab::CustomWindow {
            window_id: "win:7:42".into(),
            title: "Shader Tool".into(),
        };
        layout.focus_or_open(custom.clone());
        let sec_id = layout.pop_out_tab(&custom, None).expect("pop out custom");
        assert!(layout.is_custom_window_visible("win:7:42"));
        // Updating title via focus_or_open focuses the secondary window without duplicating.
        assert_eq!(
            layout.focus_or_open(EditorTab::CustomWindow {
                window_id: "win:7:42".into(),
                title: "Shader Tool v2".into(),
            }),
            Some(sec_id)
        );
        assert_eq!(
            layout.secondary_window(sec_id).unwrap().title(),
            "Shader Tool v2 — Unbound Editor"
        );
        let closed = layout.handle_secondary_window_closed(sec_id);
        assert_eq!(closed, vec!["win:7:42".to_string()]);
        assert!(layout.secondary_windows.is_empty());
        assert!(!layout.is_custom_window_visible("win:7:42"));

        // Popping out tabs until only 1 remains in main must refuse to empty the main window.
        let main_tabs: Vec<EditorTab> = layout
            .dock_state
            .iter_all_tabs()
            .map(|(_, t)| t.clone())
            .collect();
        for tab in &main_tabs[..main_tabs.len() - 1] {
            assert!(layout.pop_out_tab(tab, None).is_some());
        }
        let last = main_tabs.last().unwrap();
        assert!(!layout.can_pop_out_from_main(last));
        assert!(layout.pop_out_tab(last, None).is_none());
    }

    #[test]
    fn multi_window_layout_persists_bounds_restores_and_supports_legacy_v1() {
        let dir = std::env::temp_dir().join(format!(
            "unbound-multiwin-layout-test-{}",
            std::process::id()
        ));
        let _ = std::fs::remove_dir_all(&dir);

        let mut layout = test_layout(LayoutPreset::Default);
        let bounds = SecondaryWindowBounds {
            x: Some(1980),
            y: Some(120),
            width: 1280,
            height: 720,
            maximized: true,
            monitor_name: Some("DP-2".into()),
        };
        let sec_id = layout
            .pop_out_tab(&EditorTab::Game, Some(bounds.clone()))
            .expect("pop out Game");
        // Also pop out a CustomWindow to confirm ephemeral custom windows are stripped on save.
        let custom = EditorTab::CustomWindow {
            window_id: "win:9:1".into(),
            title: "Temp".into(),
        };
        layout.focus_or_open(custom.clone());
        let _custom_win = layout.pop_out_tab(&custom, None).expect("pop out custom");
        assert_eq!(layout.secondary_windows.len(), 2);

        layout
            .save_custom_layout_in(&dir, "Dual Monitor Play")
            .unwrap();

        // Switching to a built-in preset clears all secondary windows.
        layout.apply_preset(LayoutPreset::Wide);
        assert!(layout.secondary_windows.is_empty());
        assert_eq!(layout.find_tab_window(&EditorTab::Game), Some(None));

        // Restoring the saved multi-window layout restores Game's secondary window + bounds
        // and strips the ephemeral CustomWindow.
        layout
            .load_custom_layout_in(&dir, "Dual Monitor Play")
            .unwrap();
        assert_eq!(layout.secondary_windows.len(), 1);
        let restored = &layout.secondary_windows[0];
        assert_ne!(restored.id, sec_id); // fresh runtime ID allocated on load
        assert_eq!(restored.bounds, bounds);
        assert_eq!(
            layout.find_tab_window(&EditorTab::Game),
            Some(Some(restored.id))
        );
        assert!(layout.dock_state.find_tab(&EditorTab::Game).is_none());

        // Legacy v1 layout (plain DockState JSON) still loads cleanly with zero secondary windows.
        let legacy_path = dir.join("LegacyV1.json");
        let mut val = serde_json::to_value(build_preset(LayoutPreset::Tall)).unwrap();
        sanitize_dock_json(&mut val);
        std::fs::write(&legacy_path, serde_json::to_string_pretty(&val).unwrap()).unwrap();
        layout.load_custom_layout_in(&dir, "LegacyV1").unwrap();
        assert!(layout.secondary_windows.is_empty());
        assert!(layout.dock_state.find_tab(&EditorTab::Scene).is_some());

        let _ = std::fs::remove_dir_all(&dir);
    }

    #[test]
    fn disconnected_monitor_bounds_clamp_safely_onto_connected_display() {
        let primary = MonitorWorkArea {
            name: Some("DP-1".into()),
            position_px: (0, 0),
            size_px: (1920, 1080),
            scale_factor_millis: 1000,
        };
        let secondary = MonitorWorkArea {
            name: Some("DP-2".into()),
            position_px: (1920, 0),
            size_px: (2560, 1440),
            scale_factor_millis: 1000,
        };
        let left_secondary = MonitorWorkArea {
            name: Some("HDMI-1".into()),
            position_px: (-1920, 0),
            size_px: (1920, 1080),
            scale_factor_millis: 1000,
        };

        // Window on Monitor 2 while Monitor 2 is connected: position & size preserved.
        let saved_right = SecondaryWindowBounds {
            x: Some(2100),
            y: Some(150),
            width: 1200,
            height: 800,
            maximized: false,
            monitor_name: Some("DP-2".into()),
        };
        let kept = clamp_bounds_to_monitors(&saved_right, &[primary.clone(), secondary]);
        assert_eq!(kept.x, Some(2100));
        assert_eq!(kept.y, Some(150));
        assert_eq!(kept.width, 1200);
        assert_eq!(kept.height, 800);

        // Monitor 2 disconnected: relocated & centered onto primary monitor.
        let clamped = clamp_bounds_to_monitors(&saved_right, std::slice::from_ref(&primary));
        assert_eq!(clamped.monitor_name.as_deref(), Some("DP-1"));
        assert_eq!(clamped.width, 1200);
        assert_eq!(clamped.height, 800);
        assert_eq!(clamped.x, Some(360));
        assert_eq!(clamped.y, Some(140));

        // Left-of-primary negative coordinates preserved when connected, clamped when disconnected.
        let saved_left = SecondaryWindowBounds {
            x: Some(-1600),
            y: Some(80),
            width: 1000,
            height: 700,
            maximized: false,
            monitor_name: Some("HDMI-1".into()),
        };
        let kept_left = clamp_bounds_to_monitors(&saved_left, &[primary.clone(), left_secondary]);
        assert_eq!(kept_left.x, Some(-1600));
        assert_eq!(kept_left.y, Some(80));
        let clamped_left = clamp_bounds_to_monitors(&saved_left, std::slice::from_ref(&primary));
        assert!(clamped_left.x.unwrap() >= 0 && clamped_left.x.unwrap() < 1920);
        assert!(clamped_left.y.unwrap() >= 0 && clamped_left.y.unwrap() < 1080);

        // Oversized saved window from a 4K display shrinks to fit a 1080p primary display.
        let oversized = SecondaryWindowBounds {
            x: Some(4000),
            y: Some(200),
            width: 3000,
            height: 1800,
            maximized: false,
            monitor_name: Some("4K-EXT".into()),
        };
        let shrunk = clamp_bounds_to_monitors(&oversized, std::slice::from_ref(&primary));
        assert_eq!(shrunk.width, 1920);
        assert_eq!(shrunk.height, 1080);
        assert_eq!(shrunk.x, Some(0));
        assert_eq!(shrunk.y, Some(0));
    }

    #[test]
    fn default_layout_starts_with_scene_active_and_ignores_disk_layout() {
        let layout = EditorDockLayout::default();
        assert!(layout.is_tab_visible(&EditorTab::Scene));
        assert!(!layout.is_tab_visible(&EditorTab::Game));
        assert!(!layout.is_tab_visible(&EditorTab::AudioMixer));
        assert!(layout.dock_state.find_tab(&EditorTab::AudioMixer).is_none());
        assert!(layout.secondary_windows.is_empty());

        let preset = EditorDockLayout::from_preset(LayoutPreset::Default);
        assert!(preset.is_tab_visible(&EditorTab::Scene));
        assert!(!preset.is_tab_visible(&EditorTab::AudioMixer));
    }
}
