//! Unity-style docking layout manager (`egui_dock`), built-in layout presets
//! (`Default`, `2 by 3`, `4 Split`, `Tall`, `Wide`), `Shift+Space` tab maximization,
//! and JSON persistence in user config.

use egui_dock::{DockState, NodeIndex};
use serde::{Deserialize, Serialize};
use std::collections::HashSet;
use std::path::{Path, PathBuf};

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
    // Animation
    Animation,
    Animator,
    AnimatorParameter,
    // Audio & AI
    AudioMixer,
    Navigation,
    // Analysis
    Profiler,
    // Project / Build / Packages / Validation / Preferences
    ProjectSettings,
    BuildSettings,
    Progress,
    PackageManager,
    SceneValidator,
    ThemePreferences,
    // Dynamic C# EditorWindow subclass tab (keyed by window_id)
    CustomWindow { window_id: String, title: String },
}

impl EditorTab {
    pub fn title(&self) -> String {
        match self {
            Self::Hierarchy => "Hierarchy".into(),
            Self::Scene => "Scene".into(),
            Self::Game => "Game".into(),
            Self::Inspector => "Inspector".into(),
            Self::Project => "Project".into(),
            Self::Console => "Console".into(),
            Self::Search => "Search".into(),
            Self::Lighting => "Lighting".into(),
            Self::LightExplorer => "Light Explorer".into(),
            Self::FrameDebugger => "Frame Debugger".into(),
            Self::Animation => "Animation".into(),
            Self::Animator => "Animator".into(),
            Self::AnimatorParameter => "Animator Parameter".into(),
            Self::AudioMixer => "Audio Mixer".into(),
            Self::Navigation => "Navigation".into(),
            Self::Profiler => "Profiler".into(),
            Self::ProjectSettings => "Project Settings".into(),
            Self::BuildSettings => "Build Profiles".into(),
            Self::Progress => "Progress".into(),
            Self::PackageManager => "Package Manager".into(),
            Self::SceneValidator => "Scene Validator".into(),
            Self::ThemePreferences => "Theme Preferences".into(),
            Self::CustomWindow { title, .. } => title.clone(),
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
}

/// Manages the live `egui_dock::DockState<EditorTab>`, built-in & custom named layouts,
/// maximize-on-hover state, and disk persistence under Unbound's user config directory.
pub struct EditorDockLayout {
    pub dock_state: DockState<EditorTab>,
    pub active_preset: LayoutPreset,
    pub active_custom_layout: Option<String>,
    pub custom_layouts: Vec<String>,
    pub maximized_tab: Option<EditorTab>,
    pub saved_before_maximize: Option<DockState<EditorTab>>,
    pub hovered_tab: Option<EditorTab>,
}

impl Default for EditorDockLayout {
    fn default() -> Self {
        Self::new()
    }
}

impl EditorDockLayout {
    pub fn new() -> Self {
        let custom_layouts = Self::list_custom_layouts();
        if let Some(loaded) = Self::load_from_disk() {
            return Self {
                dock_state: loaded,
                active_preset: LayoutPreset::Default,
                active_custom_layout: None,
                custom_layouts,
                maximized_tab: None,
                saved_before_maximize: None,
                hovered_tab: None,
            };
        }
        Self {
            dock_state: build_preset(LayoutPreset::Default),
            active_preset: LayoutPreset::Default,
            active_custom_layout: None,
            custom_layouts,
            maximized_tab: None,
            saved_before_maximize: None,
            hovered_tab: None,
        }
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
    }

    /// Returns `true` when `tab` is currently the active (visible) tab of any dock leaf.
    pub fn is_tab_visible(&self, tab: &EditorTab) -> bool {
        self.dock_state
            .iter_leaves()
            .any(|(_, leaf)| leaf.tabs.get(leaf.active.0) == Some(tab))
    }

    /// Returns `true` when a custom `EditorWindow` tab with `window_id` is currently active/visible.
    pub fn is_custom_window_visible(&self, window_id: &str) -> bool {
        self.dock_state.iter_leaves().any(|(_, leaf)| {
            matches!(
                leaf.tabs.get(leaf.active.0),
                Some(EditorTab::CustomWindow { window_id: id, .. }) if id == window_id
            )
        })
    }

    /// Finds the first dock path of a `CustomWindow` tab matching `window_id` (ignoring title).
    fn find_custom_window_tab(&self, window_id: &str) -> Option<egui_dock::TabPath> {
        for (surface_idx, surface) in self.dock_state.iter_surfaces().enumerate() {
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

    /// Focuses `tab` if it is already open, or opens it into the appropriate dock leaf.
    pub fn focus_or_open(&mut self, tab: EditorTab) {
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
            return;
        }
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
                | EditorTab::ThemePreferences
                | EditorTab::Search
                | EditorTab::FrameDebugger
                | EditorTab::AudioMixer
                | EditorTab::LightExplorer
                | EditorTab::Lighting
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

    pub fn cycle_window(&mut self, previous: bool) {
        let maximized = self.maximized_tab.clone();
        self.restore_from_maximize();
        let focused = maximized.clone().or_else(|| {
            self.dock_state
                .find_active_focused()
                .map(|(_, tab)| tab.clone())
        });
        let tabs: Vec<_> = self
            .dock_state
            .iter_all_tabs()
            .map(|(_, tab)| tab)
            .collect();
        if tabs.is_empty() {
            return;
        }
        let i = tabs.iter().position(|t| Some(*t) == focused.as_ref());
        let next = if previous {
            (i.unwrap_or(0) + tabs.len() - 1) % tabs.len()
        } else {
            i.map_or(0, |i| (i + 1) % tabs.len())
        };
        let tab = tabs[next].clone();
        self.focus_or_open(tab.clone());
        if maximized.is_some() {
            self.toggle_maximize_tab(tab);
        }
    }

    /// Closes all `CustomWindow` tabs matching `window_id`.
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
    }

    /// Removes every `CustomWindow` tab whose `window_id` is not in `live_ids`, and removes any
    /// duplicate tabs sharing the same `window_id`.
    pub fn prune_custom_windows(&mut self, live_ids: &HashSet<String>) {
        if let Some(EditorTab::CustomWindow { window_id, .. }) = &self.maximized_tab
            && !live_ids.contains(window_id)
        {
            self.restore_from_maximize();
        }
        prune_dock_custom_windows(&mut self.dock_state, live_ids);
        if let Some(saved) = &mut self.saved_before_maximize {
            prune_dock_custom_windows(saved, live_ids);
        }
    }

    /// Closes a specific tab from the dock tree.
    pub fn close_tab(&mut self, tab: &EditorTab) {
        if self.maximized_tab.as_ref() == Some(tab) {
            self.restore_from_maximize();
        }
        if let Some(loc) = self.dock_state.find_tab(tab) {
            self.dock_state.remove_tab(loc);
        }
    }

    /// Resolve paths after the dock pass. A drag or a close can invalidate node indices.
    pub(crate) fn rearrange(&mut self, action: DockAction) {
        use egui_dock::{TabDestination, TabInsert};
        if self.maximized_tab.is_some() {
            return;
        }
        let dock = &mut self.dock_state;
        let tab = match &action {
            DockAction::Float(t, _) | DockAction::Join(t, _) | DockAction::Split(t, _) => t,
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
        };
        dock.move_tab(from, dst);
        if let Some(path) = dock.find_tab(tab) {
            let _ = dock.set_active_tab(path);
            dock.set_focused_node_and_surface(path.node_path());
        }
    }

    /// Maximizes a specific tab (or restores if already maximized).
    pub fn toggle_maximize_tab(&mut self, tab: EditorTab) {
        if self.maximized_tab.is_some() {
            self.restore_from_maximize();
            return;
        }
        let prev = std::mem::replace(&mut self.dock_state, DockState::new(vec![tab.clone()]));
        self.saved_before_maximize = Some(prev);
        self.maximized_tab = Some(tab);
    }

    /// Toggles `Shift+Space` maximization for the currently hovered (or focused) tab.
    pub fn toggle_maximize_hovered(&mut self) {
        if self.maximized_tab.is_some() {
            self.restore_from_maximize();
            return;
        }
        let target = self
            .hovered_tab
            .clone()
            .or_else(|| {
                self.dock_state
                    .find_active_focused()
                    .map(|(_, t)| t.clone())
            })
            .unwrap_or(EditorTab::Scene);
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
        let dock = Self::read_dock_from_path(&path)
            .ok_or_else(|| anyhow::anyhow!("Could not load custom layout '{clean}'"))?;
        self.maximized_tab = None;
        self.saved_before_maximize = None;
        self.dock_state = dock;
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
        let mut state_to_save = self
            .saved_before_maximize
            .as_ref()
            .unwrap_or(&self.dock_state)
            .clone();
        // Ephemeral session-scoped CustomWindow tabs must not be persisted across restarts.
        strip_custom_windows(&mut state_to_save);
        let mut json_val = serde_json::to_value(&state_to_save)?;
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

    fn read_dock_from_path(path: &Path) -> Option<DockState<EditorTab>> {
        let raw = std::fs::read_to_string(path).ok()?;
        let mut dock: DockState<EditorTab> = serde_json::from_str(&raw).ok()?;
        strip_custom_windows(&mut dock);
        dock.iter_all_tabs().next()?;
        Some(dock)
    }

    pub fn save_to_disk(&self) -> anyhow::Result<()> {
        self.write_dock_to_path(&Self::layout_file_path())
    }

    pub fn load_from_disk() -> Option<DockState<EditorTab>> {
        Self::read_dock_from_path(&Self::layout_file_path())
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
    prune_dock_custom_windows(dock, &HashSet::new());
}

/// Removes `EditorTab::CustomWindow` tabs not present in `live_ids` (and any duplicate tabs for
/// the same `window_id`).
fn prune_dock_custom_windows(dock: &mut DockState<EditorTab>, live_ids: &HashSet<String>) {
    loop {
        let mut to_remove = None;
        {
            let mut seen: HashSet<&str> = HashSet::new();
            'outer: for (surface_idx, surface) in dock.iter_surfaces().enumerate() {
                if let Some(tree) = surface.node_tree() {
                    for (node_idx, node) in tree.iter().enumerate() {
                        if let egui_dock::Node::Leaf(leaf) = node {
                            for (tab_idx, t) in leaf.tabs().iter().enumerate() {
                                if let EditorTab::CustomWindow { window_id, .. } = t
                                    && (!live_ids.contains(window_id)
                                        || !seen.insert(window_id.as_str()))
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
        }
        let Some(loc) = to_remove else {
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

    #[test]
    fn next_previous_window_preserve_maximized_dock() {
        let mut layout = EditorDockLayout::new();
        layout.apply_preset(LayoutPreset::Default);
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
        let mut layout = EditorDockLayout {
            dock_state: build_preset(LayoutPreset::Default),
            active_preset: LayoutPreset::Default,
            active_custom_layout: None,
            custom_layouts: Vec::new(),
            maximized_tab: None,
            saved_before_maximize: None,
            hovered_tab: Some(EditorTab::Inspector),
        };
        layout.toggle_maximize_hovered();
        assert_eq!(layout.maximized_tab, Some(EditorTab::Inspector));
        layout.toggle_maximize_hovered();
        assert!(layout.maximized_tab.is_none());
    }

    #[test]
    fn dock_moves_preserve_tabs_and_use_live_paths_after_each_change() {
        use EditorTab::*;
        let mut layout = EditorDockLayout {
            dock_state: build_preset(LayoutPreset::Default),
            active_preset: LayoutPreset::Default,
            active_custom_layout: None,
            custom_layouts: Vec::new(),
            maximized_tab: None,
            saved_before_maximize: None,
            hovered_tab: None,
        };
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
        let mut layout = EditorDockLayout {
            dock_state: build_preset(LayoutPreset::Default),
            active_preset: LayoutPreset::Default,
            active_custom_layout: None,
            custom_layouts: Vec::new(),
            maximized_tab: None,
            saved_before_maximize: None,
            hovered_tab: None,
        };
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

        let mut layout = EditorDockLayout {
            dock_state: build_preset(LayoutPreset::TwoByThree),
            active_preset: LayoutPreset::TwoByThree,
            active_custom_layout: None,
            custom_layouts: Vec::new(),
            maximized_tab: None,
            saved_before_maximize: None,
            hovered_tab: None,
        };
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
}
