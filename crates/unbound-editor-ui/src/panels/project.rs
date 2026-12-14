//! Unity-style Project Browser supporting both `Two Column Layout` (Favorites + collapsible
//! `Assets/` & `Packages/` folder tree on the left, tight dense icon tile grid or compact list
//! view on the right with smooth icon size slider) and `One Column Layout` (full inline
//! folder+file tree explorer), plus Unity 6000.0 leaf-name + `t:<type>` token search and
//! inline search scope chips (`In All`, `In Assets`, `In Packages`, `In Current Folder`).

use crate::{
    bridge::{EditorBridge, NativeGuiCommand, NativeGuiRequest, RefreshFlags},
    layout::EditorTab,
    state::{AssetEntry, EditorState, ProjectBrowserLayout, ProjectSearchScope, SubAssetEntry},
    theme::Theme,
    thumbnails::{ThumbnailCache, ThumbnailEntry},
    widgets,
};
use egui::{
    Align2, Color32, CornerRadius, FontId, Key, Margin, Pos2, Rect, Response, Sense, Stroke, Ui,
    pos2, vec2,
};
use std::{
    collections::{BTreeMap, HashSet},
    path::{Path, PathBuf},
    sync::Arc,
};

const LIST_VIEW_THRESHOLD: f32 = 22.0;
const TILE_PAD: f32 = 4.0;
const TILE_LABEL_H: f32 = 15.0;
const LIST_ROW_H: f32 = 21.0;
const ONE_COL_ROW_H: f32 = 20.0;
const ONE_COL_INDENT: f32 = 14.0;

const FAV_MATERIALS: &str = "__fav::Material";
const FAV_MODELS: &str = "__fav::Model";
const FAV_PREFABS: &str = "__fav::Prefab";
const FAV_SCRIPTS: &str = "__fav::Script";
const FAV_SCENES: &str = "__fav::Scene";

const TYPE_FILTERS: &[&str] = &[
    "All",
    "Prefab",
    "Scene",
    "Script",
    "Material",
    "Texture",
    "Audio",
    "Shader",
    "Mesh",
    "Animation",
    "Font",
    "ScriptableObject",
    "Folder",
];

#[derive(Clone, PartialEq, Eq)]
struct VisibleAssetsCacheKey {
    assets_cache_version: u64,
    current_folder: String,
    search: String,
    type_filter: String,
    label_filter: String,
    search_scope: ProjectSearchScope,
    layout: ProjectBrowserLayout,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
struct ParsedSearchQuery {
    type_tokens: Vec<String>,
    label_tokens: Vec<String>,
    name_tokens: Vec<String>,
}

impl ParsedSearchQuery {
    fn parse(raw: &str) -> Self {
        let mut type_tokens = Vec::new();
        let mut label_tokens = Vec::new();
        let mut name_tokens = Vec::new();
        for token in raw.split_whitespace() {
            if let Some(value) = token
                .strip_prefix("t:")
                .or_else(|| token.strip_prefix("T:"))
            {
                let ty = value.trim().to_ascii_lowercase();
                if !ty.is_empty() {
                    type_tokens.push(ty);
                }
            } else if let Some(value) = token
                .strip_prefix("l:")
                .or_else(|| token.strip_prefix("L:"))
            {
                let lbl = value.trim().to_ascii_lowercase();
                if !lbl.is_empty() {
                    label_tokens.push(lbl);
                }
            } else {
                let lower = token.to_ascii_lowercase();
                if !lower.is_empty() {
                    name_tokens.push(lower);
                }
            }
        }
        Self {
            type_tokens,
            label_tokens,
            name_tokens,
        }
    }

    fn is_empty(&self) -> bool {
        self.type_tokens.is_empty() && self.label_tokens.is_empty() && self.name_tokens.is_empty()
    }
}

/// Cached pre-sorted folder/file adjacency for zero-scan O(visible) `OneColumn` tree drawing.
pub(crate) struct OneColumnTreeIndex {
    subfolders: BTreeMap<String, Vec<String>>,
    files: BTreeMap<String, Vec<AssetEntry>>,
}

#[derive(Clone, Debug, Default, PartialEq, Eq)]
struct OneColFlatKey {
    assets_cache_version: u64,
    expanded_version: u64,
    assets_len: usize,
    expanded_len: usize,
}

#[derive(Clone, Debug)]
pub(crate) enum OneColFlatRow {
    Folder {
        path: String,
        depth: usize,
        has_children: bool,
        is_expanded: bool,
    },
    File {
        entry: AssetEntry,
        depth: usize,
    },
}

/// Cached flattened row table for the One-Column Project tree, enabling O(visible) `show_rows`
/// rendering with zero per-frame tree traversal when unchanged.
#[derive(Default)]
pub(crate) struct OneColumnFlatCache {
    key: Option<OneColFlatKey>,
    pub(crate) rows: Vec<OneColFlatRow>,
    pub(crate) rebuild_count: u64,
}

impl OneColumnFlatCache {
    pub(crate) fn ensure_fresh(
        &mut self,
        index: &OneColumnTreeIndex,
        folder_children: &BTreeMap<String, Vec<String>>,
        assets: &[AssetEntry],
        assets_cache_version: u64,
        expanded: &HashSet<String>,
        expanded_version: u64,
    ) {
        let key = OneColFlatKey {
            assets_cache_version,
            expanded_version,
            assets_len: assets.len(),
            expanded_len: expanded.len(),
        };
        if self.key.as_ref() == Some(&key) {
            return;
        }
        self.rows.clear();
        let roots = project_roots(folder_children, assets);
        for root in roots {
            append_one_col_flat_rows(root, 0, index, expanded, &mut self.rows);
        }
        self.key = Some(key);
        self.rebuild_count = self.rebuild_count.wrapping_add(1);
    }
}

fn append_one_col_flat_rows(
    folder_path: &str,
    depth: usize,
    index: &OneColumnTreeIndex,
    expanded: &HashSet<String>,
    out: &mut Vec<OneColFlatRow>,
) {
    let child_folders = index
        .subfolders
        .get(folder_path)
        .map(Vec::as_slice)
        .unwrap_or(&[]);
    let child_files = index
        .files
        .get(folder_path)
        .map(Vec::as_slice)
        .unwrap_or(&[]);
    let has_children = !child_folders.is_empty() || !child_files.is_empty();
    let is_expanded = expanded.contains(folder_path);
    out.push(OneColFlatRow::Folder {
        path: folder_path.to_string(),
        depth,
        has_children,
        is_expanded,
    });
    if has_children && is_expanded {
        for sub in child_folders {
            append_one_col_flat_rows(sub, depth + 1, index, expanded, out);
        }
        for file in child_files {
            out.push(OneColFlatRow::File {
                entry: file.clone(),
                depth: depth + 1,
            });
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum ProjectIconKind {
    Favorites,
    Folder,
    FolderOpen,
    FolderFavorite,
    Scene,
    Prefab,
    Script,
    Material,
    Texture,
    Audio,
    Shader,
    Mesh,
    Animation,
    Animator,
    Font,
    ScriptableObject,
    Asset,
}

#[derive(Clone, Debug)]
struct InlineRenameState {
    source_path: String,
    draft_name: String,
    focus_requested: bool,
}

enum ProjectAction {
    NavigateFolder(String),
    ToggleFolderExpand(String),
    ExpandAllFolders,
    CollapseAllFolders,
    ToggleFavoriteFolder(String),
    SelectAsset {
        path: String,
        sync_folder: Option<String>,
    },
    SelectSubAsset(SubAssetEntry),
    ToggleSubAssets(String),
    OpenAsset {
        asset: AssetEntry,
        from_search: bool,
    },
    FindReferencesInScene {
        path: String,
        name: String,
    },
    StartCreate {
        kind: &'static str,
        folder: String,
    },
    BeginRename {
        path: String,
        current_name: String,
    },
    CommitRename {
        source_path: String,
        new_name: String,
    },
    CancelRename,
    MoveAsset {
        source_path: String,
        target_folder: String,
    },
    CopyPath(String),
    RevealInFileManager(String),
    RefreshAssets,
    ShowInInspector(String),
    Reimport(String),
    Duplicate(String),
    Delete(String),
}

pub(crate) fn panel_menu(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let mut actions = Vec::new();
    ui.checkbox(&mut state.project_show_path, "Show path bar");
    if state.project_layout == ProjectBrowserLayout::TwoColumn {
        ui.add(egui::Slider::new(&mut state.project_icon_size, 16.0..=96.0).text("Icon size"));
    }
    ui.set_min_width(156.0);
    if ui
        .radio_value(
            &mut state.project_layout,
            ProjectBrowserLayout::OneColumn,
            "One Column Layout",
        )
        .clicked()
    {
        ui.close();
    }
    if ui
        .radio_value(
            &mut state.project_layout,
            ProjectBrowserLayout::TwoColumn,
            "Two Column Layout",
        )
        .clicked()
    {
        ui.close();
    }
    ui.separator();
    if ui.button("Expand All Folders").clicked() {
        actions.push(ProjectAction::ExpandAllFolders);
        ui.close();
    }
    if ui.button("Collapse All Folders").clicked() {
        actions.push(ProjectAction::CollapseAllFolders);
        ui.close();
    }
    ui.separator();
    if ui.button("Refresh").clicked() {
        actions.push(ProjectAction::RefreshAssets);
        ui.close();
    }

    for action in actions {
        apply_project_action(action, ui.ctx(), state, bridge, &mut None);
    }
}

pub fn show(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();
    let mut actions: Vec<ProjectAction> = Vec::new();

    let rename_state_id = ui.scope_id().with("project_inline_rename");
    let mut rename_state: Option<InlineRenameState> =
        ui.data_mut(|d| d.get_temp::<InlineRenameState>(rename_state_id));

    let hovered_state_id = ui.scope_id().with("project_hovered_asset");
    let prev_hovered_asset: Option<String> =
        ui.data_mut(|d| d.get_temp::<String>(hovered_state_id));
    let mut hovered_this_frame: Option<String> = None;

    let pointer_down = ui.input(|i| i.pointer.primary_down());
    let pointer_released = ui.input(|i| i.pointer.primary_released());
    if ui.input(|i| i.key_pressed(Key::Escape)) {
        state.project_drag_asset = None;
        state.project_drag_sub_asset = None;
        state.project_create_modal = None;
        rename_state = None;
    }

    // F2 starts inline rename for the currently selected non-root asset.
    if rename_state.is_none()
        && state.project_create_modal.is_none()
        && !ui.ctx().egui_wants_keyboard_input()
        && ui.input(|i| i.key_pressed(Key::F2))
        && let Some(sel) = state.selected_asset_path.as_deref()
        && !is_root_folder(sel)
    {
        let leaf = sel.rsplit('/').next().unwrap_or(sel).to_string();
        rename_state = Some(InlineRenameState {
            source_path: sel.to_string(),
            draft_name: leaf,
            focus_requested: false,
        });
    }

    let create_target_folder = effective_writable_folder(&state.project_current_folder);
    let active_drag = state.project_drag_asset.clone();
    let mut new_drag_asset: Option<String> = None;
    let mut new_drag_sub_asset: Option<SubAssetEntry> = None;
    let mut consumed_asset_drop = false;

    // 1. Top subbar: `+` create menu, Refresh, breadcrumbs, Type filter, Search, Layout toggle, `...`.
    egui::Panel::top(ui.scope_id().with("project_subbar"))
        .show_separator_line(false)
        .exact_size(crate::theme::BAR_HEIGHT)
        .frame(
            egui::Frame::NONE
                .fill(theme.panel_alt)
                .inner_margin(Margin::symmetric(8, 3)),
        )
        .show(ui, |ui| {
            ui.horizontal_centered(|ui| {
                ui.spacing_mut().item_spacing.x = 5.0;

                // Create `+` menu
                widgets::icon_menu(ui, &theme, widgets::IconKind::Plus, "Create", true, |ui| {
                    show_create_asset_menu(ui, &create_target_folder, &mut actions);
                })
                .response
                .on_hover_text("Create Asset");

                let (rule, _) =
                    ui.allocate_exact_size(vec2(crate::theme::DIVIDER, 16.), Sense::hover());
                ui.painter().rect_filled(rule, 0., theme.border_strong);
                if widgets::small_action(
                    ui,
                    &theme,
                    widgets::IconKind::Refresh,
                    "Refresh AssetDatabase",
                    false,
                )
                .clicked()
                {
                    actions.push(ProjectAction::RefreshAssets);
                }

                // Right-aligned controls: `...` menu, 1-Col/2-Col toggle, Search box, Type filter
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    ui.spacing_mut().item_spacing.x = 4.0;

                    // Compact vector layout toggle button (1-Col / 2-Col)
                    if paint_layout_toggle_button(ui, &theme, state.project_layout).clicked() {
                        state.project_layout = match state.project_layout {
                            ProjectBrowserLayout::TwoColumn => ProjectBrowserLayout::OneColumn,
                            ProjectBrowserLayout::OneColumn => ProjectBrowserLayout::TwoColumn,
                        };
                    }

                    ui.allocate_ui_with_layout(
                        vec2(
                            (ui.available_width() * 0.28).clamp(120., 240.),
                            crate::theme::FIELD_HEIGHT,
                        ),
                        egui::Layout::left_to_right(egui::Align::Center),
                        |ui| {
                            widgets::search_field(
                                ui,
                                &theme,
                                &mut state.project_search,
                                "Search Project",
                            );
                        },
                    )
                    .response
                    .on_hover_text("Filter by name, type (t:Material), or label (l:Label)");

                    // Search by Label (`l:`) dropdown
                    let current_label_text = if state.project_label_filter.is_empty() {
                        "l:".to_owned()
                    } else {
                        format!("l:{}", state.project_label_filter)
                    };
                    widgets::toolbar_menu(ui, &theme, None, &current_label_text, false, |ui| {
                        let mut known_labels: Vec<String> = state
                            .assets
                            .iter()
                            .flat_map(|a| a.labels.iter().cloned())
                            .collect();
                        known_labels.sort();
                        known_labels.dedup();
                        if ui
                            .selectable_label(state.project_label_filter.is_empty(), "All Labels")
                            .clicked()
                        {
                            state.project_label_filter.clear();
                            ui.close();
                        }
                        if known_labels.is_empty() {
                            ui.label(
                                egui::RichText::new("No asset labels")
                                    .size(10.5)
                                    .color(theme.text_3),
                            );
                        } else {
                            ui.separator();
                            for lbl in &known_labels {
                                let selected = state.project_label_filter == *lbl;
                                if ui.selectable_label(selected, lbl).clicked() {
                                    state.project_label_filter = lbl.clone();
                                    ui.close();
                                }
                            }
                        }
                    });

                    let current_type_label = if state.project_type_filter.is_empty() {
                        "All"
                    } else {
                        state.project_type_filter.as_str()
                    };
                    let current_type_label = current_type_label.to_owned();
                    widgets::toolbar_menu(ui, &theme, None, &current_type_label, false, |ui| {
                        for &tf in TYPE_FILTERS {
                            let stored = if tf == "All" { "" } else { tf };
                            let selected = state.project_type_filter == stored;
                            if ui.selectable_label(selected, tf).clicked() {
                                state.project_type_filter = stored.to_string();
                            }
                        }
                    });

                    // Remaining width on the left: clickable breadcrumbs
                    ui.with_layout(egui::Layout::left_to_right(egui::Align::Center), |ui| {
                        ui.spacing_mut().item_spacing.x = 5.0;
                        let crumb_folder = if state.project_layout
                            == ProjectBrowserLayout::OneColumn
                            && state.project_current_folder.starts_with("__fav::")
                        {
                            "Assets"
                        } else {
                            state.project_current_folder.as_str()
                        };
                        show_breadcrumbs(ui, &theme, crumb_folder, &mut actions);
                    });
                });
            });
        });

    let search_active = !state.project_search.trim().is_empty()
        || !state.project_type_filter.is_empty()
        || !state.project_label_filter.is_empty();

    // Cache visible/filtered assets, invalidating whenever assets, folder, query, type, label, scope, or layout changes.
    let cache_id = ui.scope_id().with("project_visible_cache_v3");
    let visible_entries: Arc<Vec<AssetEntry>> =
        if state.project_layout == ProjectBrowserLayout::OneColumn && !search_active {
            Arc::new(Vec::new())
        } else {
            let cache_key = VisibleAssetsCacheKey {
                assets_cache_version: state.assets_cache_version,
                current_folder: state.project_current_folder.clone(),
                search: state.project_search.clone(),
                type_filter: state.project_type_filter.clone(),
                label_filter: state.project_label_filter.clone(),
                search_scope: state.project_search_scope,
                layout: state.project_layout,
            };
            ui.data_mut(|d| {
                if let Some((prev_key, cached)) =
                    d.get_temp::<(VisibleAssetsCacheKey, Arc<Vec<AssetEntry>>)>(cache_id)
                    && prev_key == cache_key
                {
                    return cached;
                }
                let fresh = Arc::new(collect_visible_assets(
                    state,
                    &state.project_folder_children,
                ));
                d.insert_temp(cache_id, (cache_key, fresh.clone()));
                fresh
            })
        };

    // 1b. Inline Unity-style Search Scope bar (shown whenever search or type filter is active).
    if search_active {
        egui::Panel::top(ui.scope_id().with("project_search_scope_bar"))
            .show_separator_line(false)
            .exact_size(24.0)
            .frame(
                egui::Frame::NONE
                    .fill(theme.panel_alt)
                    .stroke(Stroke::new(1.0, theme.border))
                    .inner_margin(Margin::symmetric(8, 2)),
            )
            .show(ui, |ui| {
                ui.horizontal_centered(|ui| {
                    ui.spacing_mut().item_spacing.x = 4.0;
                    ui.label(
                        egui::RichText::new("Search:")
                            .size(10.5)
                            .color(theme.text_3),
                    );
                    let cur_scope_folder = effective_search_folder(&state.project_current_folder);
                    for scope in ProjectSearchScope::ALL {
                        let active = state.project_search_scope == scope;
                        let mut resp = paint_scope_chip(ui, &theme, scope.display_name(), active);
                        if scope == ProjectSearchScope::CurrentFolder {
                            resp = resp.on_hover_text(format!("Search inside {cur_scope_folder}/"));
                        }
                        if resp.clicked() {
                            state.project_search_scope = scope;
                        }
                    }

                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        ui.spacing_mut().item_spacing.x = 6.0;
                        if ui
                            .add(
                                egui::Button::new(
                                    egui::RichText::new("Clear").size(10.0).color(theme.text_2),
                                )
                                .fill(theme.elevated)
                                .stroke(Stroke::new(1.0, theme.border))
                                .corner_radius(theme.small_radius()),
                            )
                            .clicked()
                        {
                            state.project_search.clear();
                            state.project_type_filter.clear();
                            state.project_label_filter.clear();
                        }
                        let n = visible_entries.len();
                        let count_label = if n == 1 {
                            "1 item".to_string()
                        } else {
                            format!("{n} items")
                        };
                        ui.label(
                            egui::RichText::new(count_label)
                                .size(10.0)
                                .color(theme.text_3),
                        );
                    });
                });
            });
    }

    // The optional path strip and icon sizing are controlled by the panel menu.
    if state.project_show_path {
        // 2. Bottom bar: selected/hovered asset full relative path on left + icon size slider on right.
        egui::Panel::bottom(ui.scope_id().with("project_bottombar"))
            .show_separator_line(false)
            .exact_size(24.0)
            .frame(
                egui::Frame::NONE
                    .fill(theme.chrome)
                    .stroke(Stroke::new(1.0, theme.border))
                    .inner_margin(Margin::symmetric(8, 2)),
            )
            .show(ui, |ui| {
                ui.horizontal_centered(|ui| {
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        ui.spacing_mut().item_spacing.x = 6.0;
                        if state.project_layout == ProjectBrowserLayout::TwoColumn {
                            ui.spacing_mut().slider_width = 92.0;
                            ui.add(
                                egui::Slider::new(&mut state.project_icon_size, 16.0..=96.0)
                                    .show_value(false),
                            )
                            .on_hover_text("Icon size (<= 22 switches to compact list view)");

                            let mode_label = if state.project_icon_size <= LIST_VIEW_THRESHOLD {
                                "List"
                            } else {
                                "Grid"
                            };
                            ui.label(
                                egui::RichText::new(mode_label)
                                    .size(10.0)
                                    .color(theme.text_3),
                            );
                        } else {
                            let mode_label = if search_active { "Search" } else { "Tree" };
                            ui.label(
                                egui::RichText::new(mode_label)
                                    .size(10.0)
                                    .color(theme.text_3),
                            );
                        }

                        // Left side: hovered or selected asset's full relative path (with tooltip)
                        ui.with_layout(egui::Layout::left_to_right(egui::Align::Center), |ui| {
                            let active_path = prev_hovered_asset
                                .as_deref()
                                .or(state.selected_asset_path.as_deref());
                            let display_path = active_path.unwrap_or_else(|| {
                                favorite_display_name(&state.project_current_folder)
                            });
                            let icon_kind = if let Some(p) = active_path {
                                if let Some(entry) = state.find_asset_by_path(p) {
                                    classify_asset_icon(
                                        &entry.asset_type,
                                        &entry.path,
                                        entry.is_folder,
                                    )
                                } else if state.project_folder_children.contains_key(p)
                                    || is_root_folder(p)
                                {
                                    ProjectIconKind::Folder
                                } else {
                                    classify_asset_icon("", p, false)
                                }
                            } else {
                                ProjectIconKind::Folder
                            };
                            let (ic_rect, _) =
                                ui.allocate_exact_size(vec2(14.0, 14.0), Sense::hover());
                            if ui.is_rect_visible(ic_rect) {
                                paint_asset_icon(ui.painter(), ic_rect, icon_kind, &theme);
                            }
                            let text_col = if prev_hovered_asset.is_some() {
                                theme.text
                            } else {
                                theme.text_2
                            };
                            ui.add(
                                egui::Label::new(
                                    egui::RichText::new(display_path).size(11.0).color(text_col),
                                )
                                .truncate(),
                            )
                            .on_hover_text(display_path);
                        });
                    });
                });
            });
    }
    // 3. Layout body: Two Column vs One Column.
    match state.project_layout {
        ProjectBrowserLayout::TwoColumn => {
            show_two_column_body(
                ui,
                &theme,
                state,
                bridge,
                &visible_entries,
                search_active,
                &create_target_folder,
                active_drag.as_deref(),
                pointer_released,
                &mut rename_state,
                &mut hovered_this_frame,
                &mut actions,
                &mut new_drag_asset,
                &mut new_drag_sub_asset,
                &mut consumed_asset_drop,
            );
        }
        ProjectBrowserLayout::OneColumn => {
            let tree_cache_id = ui.scope_id().with("project_one_col_index");
            let one_col_index: Arc<OneColumnTreeIndex> = ui.data_mut(|d| {
                if let Some((ver, cached)) =
                    d.get_temp::<(u64, Arc<OneColumnTreeIndex>)>(tree_cache_id)
                    && ver == state.assets_cache_version
                {
                    return cached;
                }
                let built = Arc::new(build_one_column_index(
                    &state.assets,
                    &state.project_folder_children,
                ));
                d.insert_temp(tree_cache_id, (state.assets_cache_version, built.clone()));
                built
            });

            show_one_column_body(
                ui,
                &theme,
                state,
                bridge,
                &one_col_index,
                &visible_entries,
                search_active,
                &create_target_folder,
                active_drag.as_deref(),
                pointer_released,
                &mut rename_state,
                &mut hovered_this_frame,
                &mut actions,
                &mut new_drag_asset,
                &mut new_drag_sub_asset,
                &mut consumed_asset_drop,
            );
        }
    }

    // Persist hovered asset path for the bottom bar (repaints immediately on change).
    if hovered_this_frame != prev_hovered_asset {
        ui.data_mut(|d| match &hovered_this_frame {
            Some(p) => {
                d.insert_temp(hovered_state_id, p.clone());
            }
            None => {
                d.remove::<String>(hovered_state_id);
            }
        });
        ui.ctx().request_repaint();
    }

    // Manage asset & sub-asset drag state (order-independent with Hierarchy/Inspector drop handling).
    if let Some(sub) = new_drag_sub_asset {
        state.project_drag_sub_asset = Some(sub);
        state.project_drag_asset = None;
    } else if let Some(path) = new_drag_asset {
        state.project_drag_asset = Some(path);
        state.project_drag_sub_asset = None;
    } else if consumed_asset_drop || (!pointer_down && !pointer_released) {
        state.project_drag_asset = None;
        state.project_drag_sub_asset = None;
    }

    if let Some(drag_sub) = state.project_drag_sub_asset.as_ref()
        && let Some(pos) = ui.ctx().pointer_latest_pos()
    {
        let drag_icon = classify_asset_icon(&drag_sub.type_name, &drag_sub.asset_path, false);
        let label = format!("{} ({})", drag_sub.name, drag_sub.short_type);
        paint_asset_drag_ghost(ui.ctx(), &theme, pos, &label, drag_icon);
    } else if let Some(drag_path) = state.project_drag_asset.as_deref()
        && let Some(pos) = ui.ctx().pointer_latest_pos()
    {
        let label = drag_path.rsplit('/').next().unwrap_or(drag_path);
        let drag_icon = state
            .find_asset_by_path(drag_path)
            .map(|a| classify_asset_icon(&a.asset_type, &a.path, a.is_folder))
            .unwrap_or_else(|| {
                if state.project_folder_children.contains_key(drag_path) {
                    ProjectIconKind::Folder
                } else {
                    classify_asset_icon("", drag_path, false)
                }
            });
        paint_asset_drag_ghost(ui.ctx(), &theme, pos, label, drag_icon);
    }

    // Apply collected actions.
    for action in actions {
        apply_project_action(action, ui.ctx(), state, bridge, &mut rename_state);
    }

    // Persist inline rename state in egui temp memory.
    ui.data_mut(|d| match rename_state {
        Some(rs) => {
            d.insert_temp(rename_state_id, rs);
        }
        None => {
            d.remove::<InlineRenameState>(rename_state_id);
        }
    });
}

#[derive(Clone, Copy, Debug)]
pub(crate) enum ProjectDisplayItem<'a> {
    Main(&'a AssetEntry),
    SubAsset(&'a SubAssetEntry),
}

/// Zero-allocation fast path when no sub-assets are expanded; only materializes an inline
/// `Vec<ProjectDisplayItem>` when one or more assets have expanded sub-assets.
enum ProjectDisplayList<'a> {
    Direct(&'a [AssetEntry]),
    Expanded(Vec<ProjectDisplayItem<'a>>),
}

impl<'a> ProjectDisplayList<'a> {
    fn from_entries(
        entries: &'a [AssetEntry],
        expanded_sub_assets: &HashSet<String>,
        sub_assets_map: &'a std::collections::HashMap<String, Vec<SubAssetEntry>>,
    ) -> Self {
        if expanded_sub_assets.is_empty() {
            Self::Direct(entries)
        } else {
            Self::Expanded(build_project_display_items(
                entries,
                expanded_sub_assets,
                sub_assets_map,
            ))
        }
    }

    #[inline]
    fn len(&self) -> usize {
        match self {
            Self::Direct(s) => s.len(),
            Self::Expanded(v) => v.len(),
        }
    }

    #[inline]
    fn get(&self, idx: usize) -> ProjectDisplayItem<'a> {
        match self {
            Self::Direct(s) => ProjectDisplayItem::Main(&s[idx]),
            Self::Expanded(v) => v[idx],
        }
    }
}

pub(crate) fn build_project_display_items<'a>(
    entries: &'a [AssetEntry],
    expanded_sub_assets: &HashSet<String>,
    sub_assets_map: &'a std::collections::HashMap<String, Vec<SubAssetEntry>>,
) -> Vec<ProjectDisplayItem<'a>> {
    let mut out = Vec::with_capacity(entries.len());
    for entry in entries {
        out.push(ProjectDisplayItem::Main(entry));
        if entry.has_sub_assets
            && expanded_sub_assets.contains(&entry.path)
            && let Some(subs) = sub_assets_map.get(&entry.path)
        {
            for sub in subs {
                out.push(ProjectDisplayItem::SubAsset(sub));
            }
        }
    }
    out
}

#[allow(clippy::too_many_arguments)]
fn show_two_column_body(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
    visible_entries: &[AssetEntry],
    search_active: bool,
    create_target_folder: &str,
    active_drag: Option<&str>,
    pointer_released: bool,
    rename_state: &mut Option<InlineRenameState>,
    hovered_this_frame: &mut Option<String>,
    actions: &mut Vec<ProjectAction>,
    new_drag_asset: &mut Option<String>,
    new_drag_sub_asset: &mut Option<SubAssetEntry>,
    consumed_asset_drop: &mut bool,
) {
    // Left sidebar: Favorites + collapsible `Assets/` and `Packages/` folder tree.
    let sidebar = egui::Panel::left(ui.scope_id().with("project_sidebar"))
        .show_separator_line(false)
        .resizable(true)
        .default_size((ui.available_width() * 0.248).clamp(150., 300.))
        .min_size(120.0)
        .max_size(320.0)
        .frame(
            egui::Frame::NONE
                .fill(theme.panel)
                .inner_margin(Margin::symmetric(0, 5)),
        )
        .show(ui, |ui| {
            egui::ScrollArea::vertical()
                .id_salt("project_sidebar_scroll")
                .auto_shrink([false, false])
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 0.0;

                    let id = ui.make_persistent_id("project_favorites");
                    let mut open = ui.data(|d| d.get_temp::<bool>(id).unwrap_or_default());
                    if paint_sidebar_row(
                        ui,
                        theme,
                        0,
                        true,
                        open,
                        false,
                        false,
                        ProjectIconKind::Favorites,
                        "Favorites",
                    )
                    .clicked()
                    {
                        open = !open;
                        ui.data_mut(|d| d.insert_temp(id, open));
                    }
                    if open {
                        for (key, label, icon) in [
                            (FAV_MATERIALS, "All Materials", ProjectIconKind::Material),
                            (FAV_MODELS, "All Models", ProjectIconKind::Mesh),
                            (FAV_PREFABS, "All Prefabs", ProjectIconKind::Prefab),
                            (FAV_SCRIPTS, "All Scripts", ProjectIconKind::Script),
                            (FAV_SCENES, "All Scenes", ProjectIconKind::Scene),
                        ] {
                            let selected = state.project_current_folder == key;
                            let resp = paint_sidebar_row(
                                ui, theme, 0, false, false, selected, false, icon, label,
                            );
                            if resp.clicked() {
                                actions.push(ProjectAction::NavigateFolder(key.to_string()));
                            }
                        }

                        for fav_folder in &state.project_favorites {
                            let selected = state.project_current_folder == *fav_folder;
                            let label = fav_folder.rsplit('/').next().unwrap_or(fav_folder);
                            let resp = paint_sidebar_row(
                                ui,
                                theme,
                                0,
                                false,
                                false,
                                selected,
                                false,
                                ProjectIconKind::FolderFavorite,
                                label,
                            )
                            .on_hover_text(fav_folder);
                            if resp.hovered() {
                                *hovered_this_frame = Some(fav_folder.clone());
                            }
                            if resp.clicked() {
                                actions.push(ProjectAction::NavigateFolder(fav_folder.clone()));
                            }
                            resp.context_menu(|ui| {
                                if ui.button("Unpin from Favorites").clicked() {
                                    actions.push(ProjectAction::ToggleFavoriteFolder(
                                        fav_folder.clone(),
                                    ));
                                    ui.close();
                                }
                            });
                        }
                    }

                    let fav_set: HashSet<&str> =
                        state.project_favorites.iter().map(String::as_str).collect();
                    let folder_children = &state.project_folder_children;
                    let roots = project_roots(folder_children, &state.assets);
                    for root in roots {
                        draw_sidebar_folder_tree_node(
                            ui,
                            theme,
                            root,
                            0,
                            folder_children,
                            &state.project_expanded_folders,
                            &state.project_current_folder,
                            &fav_set,
                            active_drag,
                            pointer_released,
                            hovered_this_frame,
                            actions,
                            consumed_asset_drop,
                        );
                    }
                });
        });

    let edge = sidebar.response.rect;
    ui.painter().vline(
        edge.right(),
        edge.y_range(),
        Stroke::new(crate::theme::DIVIDER, theme.bg),
    );

    // Arrow-key navigation inside the Two-Column sidebar folder tree when hovered.
    let sidebar_hovered = ui
        .input(|i| i.pointer.hover_pos())
        .is_some_and(|p| edge.contains(p));
    let nav_allowed = project_arrow_nav_allowed(state, rename_state.is_some());
    if sidebar_hovered && nav_allowed && !ui.ctx().egui_wants_keyboard_input() {
        let (down, up, right, left, blocked_mod) = ui.input(|i| {
            (
                i.key_pressed(Key::ArrowDown),
                i.key_pressed(Key::ArrowUp),
                i.key_pressed(Key::ArrowRight),
                i.key_pressed(Key::ArrowLeft),
                i.modifiers.command || i.modifiers.ctrl || i.modifiers.alt,
            )
        });
        if !blocked_mod
            && (down || up || right || left)
            && let Some(act) = navigate_project_sidebar_arrow(
                &state.project_folder_children,
                &state.assets,
                &state.project_expanded_folders,
                &state.project_current_folder,
                down,
                up,
                right,
                left,
            )
        {
            actions.push(act);
        }
    }

    // Right content area: inline create/rename bars + grid/list view of visible assets.
    let is_list_mode = state.project_icon_size <= LIST_VIEW_THRESHOLD;
    egui::CentralPanel::default()
        .frame(
            egui::Frame::NONE
                .fill(theme.panel)
                .inner_margin(Margin::symmetric(10, 8)),
        )
        .show(ui, |ui| {
            if state.project_create_modal.is_some() {
                show_create_inline_bar(ui, theme, state, bridge, create_target_folder);
                ui.add_space(4.0);
            }
            if !is_list_mode && rename_state.is_some() {
                show_rename_inline_bar(ui, theme, rename_state, actions);
                ui.add_space(4.0);
            }

            let panel_rect = ui.available_rect_before_wrap();
            let scroll = egui::ScrollArea::vertical()
                .id_salt("project_content_scroll")
                .auto_shrink([false, false]);

            if visible_entries.is_empty() {
                scroll.show(ui, |ui| {
                    ui.add_space(24.0);
                    ui.vertical_centered(|ui| {
                        let msg = if search_active {
                            "No matching assets"
                        } else {
                            "This folder is empty"
                        };
                        ui.label(egui::RichText::new(msg).size(11.5).color(theme.text_3));
                    });
                    let rem_h = (panel_rect.bottom() - ui.cursor().top()).max(36.0);
                    let (_, bg_resp) = ui.allocate_exact_size(
                        vec2(ui.available_width().max(1.0), rem_h),
                        Sense::click(),
                    );
                    bg_resp.context_menu(|ui| {
                        ui.menu_button("Create", |ui| {
                            show_create_asset_menu(ui, create_target_folder, actions);
                        });
                        ui.separator();
                        if ui.button("Refresh").clicked() {
                            actions.push(ProjectAction::RefreshAssets);
                            ui.close();
                        }
                    });
                });
            } else if is_list_mode {
                let display_items = ProjectDisplayList::from_entries(
                    visible_entries,
                    &state.project_expanded_sub_assets,
                    &state.project_sub_assets,
                );
                let total_rows = display_items.len();
                let sel_path = state.selected_asset_path.as_deref();
                let sel_sub_id = state.selected_sub_asset.as_ref().map(|s| s.instance_id);
                let frame_no = state.project_frame_counter;
                if let Some(act) = try_navigate_project_content_arrows(
                    ui,
                    panel_rect,
                    state,
                    rename_state.is_some(),
                    &display_items,
                    1,
                    sel_path,
                    sel_sub_id,
                    search_active,
                ) {
                    actions.push(act);
                }
                ui.spacing_mut().item_spacing.y = 0.0;
                let scroll_out = scroll.show_rows(ui, LIST_ROW_H, total_rows, |ui, row_range| {
                    ui.spacing_mut().item_spacing.y = 0.0;
                    for idx in row_range {
                        match display_items.get(idx) {
                            ProjectDisplayItem::Main(asset) => {
                                let is_selected =
                                    sel_path == Some(asset.path.as_str()) && sel_sub_id.is_none();
                                let is_drop_target = asset.is_folder
                                    && active_drag
                                        .is_some_and(|src| can_move_asset_into(src, &asset.path));
                                let sub_expanded =
                                    state.project_expanded_sub_assets.contains(&asset.path);
                                let (resp, expand_clicked) = paint_list_row(
                                    ui,
                                    theme,
                                    asset,
                                    idx,
                                    is_selected,
                                    search_active,
                                    is_drop_target,
                                    sub_expanded,
                                    rename_state,
                                    actions,
                                );
                                if expand_clicked {
                                    actions
                                        .push(ProjectAction::ToggleSubAssets(asset.path.clone()));
                                    continue;
                                }
                                if resp.hovered() {
                                    *hovered_this_frame = Some(asset.path.clone());
                                }
                                if is_drop_target && resp.hovered() && pointer_released {
                                    if let Some(src) = active_drag {
                                        actions.push(ProjectAction::MoveAsset {
                                            source_path: src.to_string(),
                                            target_folder: asset.path.clone(),
                                        });
                                        *consumed_asset_drop = true;
                                    }
                                }
                                let is_renaming = rename_state
                                    .as_ref()
                                    .is_some_and(|r| r.source_path == asset.path);
                                if !is_renaming {
                                    handle_asset_interactions(
                                        &resp,
                                        asset,
                                        create_target_folder,
                                        &state.project_favorites,
                                        search_active,
                                        false,
                                        actions,
                                        new_drag_asset,
                                    );
                                }
                            }
                            ProjectDisplayItem::SubAsset(sub) => {
                                let is_selected = sel_sub_id == Some(sub.instance_id)
                                    && sel_path == Some(sub.asset_path.as_str());
                                let thumb = if ThumbnailCache::is_sub_asset_thumbnail_eligible(
                                    &sub.short_type,
                                ) {
                                    state.project_thumbnails.lookup_or_enqueue(
                                        &sub.asset_path,
                                        sub.instance_id,
                                        frame_no,
                                    )
                                } else {
                                    None
                                };
                                let resp = paint_sub_asset_list_row(
                                    ui,
                                    theme,
                                    sub,
                                    idx,
                                    is_selected,
                                    thumb,
                                );
                                if resp.hovered() {
                                    *hovered_this_frame =
                                        Some(format!("{} / {}", sub.asset_path, sub.name));
                                }
                                if resp.clicked() {
                                    actions.push(ProjectAction::SelectSubAsset(sub.clone()));
                                }
                                if resp.drag_started() {
                                    *new_drag_sub_asset = Some(sub.clone());
                                }
                            }
                        }
                    }
                });
                if state.project_thumbnails.has_pending_work() {
                    ui.ctx().request_repaint();
                }
                paint_project_empty_context_menu(
                    ui,
                    panel_rect,
                    (total_rows as f32) * LIST_ROW_H - scroll_out.state.clamped_offset().y,
                    "project_list_bg_ctx",
                    create_target_folder,
                    false,
                    actions,
                );
            } else {
                // Virtualized tight, dense icon tile grid with live GPU thumbnails and inline
                // expandable sub-assets (`>` button on sprite sheets, models/FBX, etc.).
                let display_items = ProjectDisplayList::from_entries(
                    visible_entries,
                    &state.project_expanded_sub_assets,
                    &state.project_sub_assets,
                );
                let s = state.project_icon_size;
                let gap = 5.0;
                let avail_w = (panel_rect.width() - 12.0).max(48.0);
                let base_tile_w = (s + 33.).clamp(48.0, avail_w);
                let cols = (((avail_w + gap) / (base_tile_w + gap)).floor() as usize).max(1);
                let max_col_w = (avail_w - gap * (cols.saturating_sub(1) as f32)) / cols as f32;
                let tile_w = base_tile_w.min(max_col_w).max(40.0);
                let tile_h = (s - 8.).max(24.) + TILE_LABEL_H + TILE_PAD * 2.0 + 13.;
                let num_rows = display_items.len().div_ceil(cols);
                let sel_path = state.selected_asset_path.as_deref();
                let sel_sub_id = state.selected_sub_asset.as_ref().map(|s| s.instance_id);
                let frame_no = state.project_frame_counter;

                if let Some(act) = try_navigate_project_content_arrows(
                    ui,
                    panel_rect,
                    state,
                    rename_state.is_some(),
                    &display_items,
                    cols,
                    sel_path,
                    sel_sub_id,
                    search_active,
                ) {
                    actions.push(act);
                }

                ui.spacing_mut().item_spacing = vec2(gap, gap);
                let scroll_out = scroll.show_rows(ui, tile_h, num_rows, |ui, row_range| {
                    ui.spacing_mut().item_spacing = vec2(gap, gap);
                    for row_idx in row_range {
                        let start = row_idx * cols;
                        let end = (start + cols).min(display_items.len());
                        ui.horizontal(|ui| {
                            ui.spacing_mut().item_spacing.x = gap;
                            for idx in start..end {
                                match display_items.get(idx) {
                                    ProjectDisplayItem::Main(asset) => {
                                        let is_selected = sel_path == Some(asset.path.as_str())
                                            && sel_sub_id.is_none();
                                        let is_drop_target = asset.is_folder
                                            && active_drag.is_some_and(|src| {
                                                can_move_asset_into(src, &asset.path)
                                            });
                                        let sub_expanded =
                                            state.project_expanded_sub_assets.contains(&asset.path);
                                        let thumb = if ThumbnailCache::is_thumbnail_eligible(
                                            &asset.asset_type,
                                            &asset.path,
                                            asset.is_folder,
                                        ) {
                                            state.project_thumbnails.lookup_or_enqueue(
                                                &asset.path,
                                                0,
                                                frame_no,
                                            )
                                        } else {
                                            None
                                        };
                                        let (resp, expand_clicked) = paint_dense_tile(
                                            ui,
                                            theme,
                                            asset,
                                            vec2(tile_w, tile_h),
                                            is_selected,
                                            is_drop_target,
                                            sub_expanded,
                                            thumb,
                                        );
                                        if expand_clicked {
                                            actions.push(ProjectAction::ToggleSubAssets(
                                                asset.path.clone(),
                                            ));
                                            continue;
                                        }
                                        if resp.hovered() {
                                            *hovered_this_frame = Some(asset.path.clone());
                                        }
                                        if is_drop_target && resp.hovered() && pointer_released {
                                            if let Some(src) = active_drag {
                                                actions.push(ProjectAction::MoveAsset {
                                                    source_path: src.to_string(),
                                                    target_folder: asset.path.clone(),
                                                });
                                                *consumed_asset_drop = true;
                                            }
                                        }
                                        handle_asset_interactions(
                                            &resp,
                                            asset,
                                            create_target_folder,
                                            &state.project_favorites,
                                            search_active,
                                            false,
                                            actions,
                                            new_drag_asset,
                                        );
                                    }
                                    ProjectDisplayItem::SubAsset(sub) => {
                                        let is_selected = sel_sub_id == Some(sub.instance_id)
                                            && sel_path == Some(sub.asset_path.as_str());
                                        let thumb =
                                            if ThumbnailCache::is_sub_asset_thumbnail_eligible(
                                                &sub.short_type,
                                            ) {
                                                state.project_thumbnails.lookup_or_enqueue(
                                                    &sub.asset_path,
                                                    sub.instance_id,
                                                    frame_no,
                                                )
                                            } else {
                                                None
                                            };
                                        let resp = paint_sub_asset_tile(
                                            ui,
                                            theme,
                                            sub,
                                            vec2(tile_w, tile_h),
                                            is_selected,
                                            thumb,
                                        );
                                        if resp.hovered() {
                                            *hovered_this_frame =
                                                Some(format!("{} / {}", sub.asset_path, sub.name));
                                        }
                                        if resp.clicked() {
                                            actions
                                                .push(ProjectAction::SelectSubAsset(sub.clone()));
                                        }
                                        if resp.drag_started() {
                                            *new_drag_sub_asset = Some(sub.clone());
                                        }
                                    }
                                }
                            }
                        });
                    }
                });
                if state.project_thumbnails.has_pending_work() {
                    ui.ctx().request_repaint();
                }
                let total_h = (num_rows as f32) * (tile_h + gap);
                paint_project_empty_context_menu(
                    ui,
                    panel_rect,
                    total_h - scroll_out.state.clamped_offset().y,
                    "project_grid_bg_ctx",
                    create_target_folder,
                    false,
                    actions,
                );
            }
        });
}

fn paint_project_empty_context_menu(
    ui: &mut Ui,
    panel_rect: Rect,
    content_height_visible: f32,
    id_salt: &str,
    create_target_folder: &str,
    include_expand_collapse: bool,
    actions: &mut Vec<ProjectAction>,
) {
    let bottom_of_content = panel_rect.top() + content_height_visible.max(0.0);
    if bottom_of_content < panel_rect.bottom() - 2.0 {
        let empty_rect = Rect::from_min_max(
            pos2(panel_rect.left(), bottom_of_content.max(panel_rect.top())),
            panel_rect.max,
        );
        let bg_resp = ui.interact(empty_rect, ui.scope_id().with(id_salt), Sense::click());
        bg_resp.context_menu(|ui| {
            ui.menu_button("Create", |ui| {
                show_create_asset_menu(ui, create_target_folder, actions);
            });
            if include_expand_collapse {
                ui.separator();
                if ui.button("Expand All Folders").clicked() {
                    actions.push(ProjectAction::ExpandAllFolders);
                    ui.close();
                }
                if ui.button("Collapse All Folders").clicked() {
                    actions.push(ProjectAction::CollapseAllFolders);
                    ui.close();
                }
            }
            ui.separator();
            if ui.button("Refresh").clicked() {
                actions.push(ProjectAction::RefreshAssets);
                ui.close();
            }
        });
    }
}

#[allow(clippy::too_many_arguments)]
fn show_one_column_body(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
    index: &OneColumnTreeIndex,
    visible_entries: &[AssetEntry],
    search_active: bool,
    create_target_folder: &str,
    active_drag: Option<&str>,
    pointer_released: bool,
    rename_state: &mut Option<InlineRenameState>,
    hovered_this_frame: &mut Option<String>,
    actions: &mut Vec<ProjectAction>,
    new_drag_asset: &mut Option<String>,
    _new_drag_sub_asset: &mut Option<SubAssetEntry>,
    consumed_asset_drop: &mut bool,
) {
    egui::CentralPanel::default()
        .frame(
            egui::Frame::NONE
                .fill(theme.panel)
                .inner_margin(Margin::symmetric(0, 2)),
        )
        .show(ui, |ui| {
            if state.project_create_modal.is_some() {
                egui::Frame::NONE
                    .inner_margin(Margin::symmetric(4, 2))
                    .show(ui, |ui| {
                        show_create_inline_bar(ui, theme, state, bridge, create_target_folder);
                    });
                ui.add_space(2.0);
            }

            let panel_rect = ui.available_rect_before_wrap();
            let scroll = egui::ScrollArea::vertical()
                .id_salt("project_one_col_scroll")
                .auto_shrink([false, false]);

            if search_active {
                if visible_entries.is_empty() {
                    scroll.show(ui, |ui| {
                        ui.add_space(24.0);
                        ui.vertical_centered(|ui| {
                            ui.label(
                                egui::RichText::new("No matching assets")
                                    .size(11.5)
                                    .color(theme.text_3),
                            );
                        });
                        let rem_h = (panel_rect.bottom() - ui.cursor().top()).max(36.0);
                        let (_, bg_resp) = ui.allocate_exact_size(
                            vec2(ui.available_width().max(1.0), rem_h),
                            Sense::click(),
                        );
                        bg_resp.context_menu(|ui| {
                            ui.menu_button("Create", |ui| {
                                show_create_asset_menu(ui, create_target_folder, actions);
                            });
                            ui.separator();
                            if ui.button("Refresh").clicked() {
                                actions.push(ProjectAction::RefreshAssets);
                                ui.close();
                            }
                        });
                    });
                } else {
                    let total_rows = visible_entries.len();
                    let sel_path = state.selected_asset_path.as_deref();
                    ui.spacing_mut().item_spacing.y = 0.0;
                    let scroll_out =
                        scroll.show_rows(ui, ONE_COL_ROW_H, total_rows, |ui, row_range| {
                            ui.spacing_mut().item_spacing.y = 0.0;
                            for idx in row_range {
                                let asset = &visible_entries[idx];
                                let is_selected = sel_path == Some(asset.path.as_str());
                                let is_drop_target = asset.is_folder
                                    && active_drag
                                        .is_some_and(|src| can_move_asset_into(src, &asset.path));
                                let resp = paint_one_col_search_row(
                                    ui,
                                    theme,
                                    asset,
                                    idx,
                                    is_selected,
                                    is_drop_target,
                                    rename_state,
                                    actions,
                                );
                                if resp.hovered() {
                                    *hovered_this_frame = Some(asset.path.clone());
                                }
                                if is_drop_target && resp.hovered() && pointer_released {
                                    if let Some(src) = active_drag {
                                        actions.push(ProjectAction::MoveAsset {
                                            source_path: src.to_string(),
                                            target_folder: asset.path.clone(),
                                        });
                                        *consumed_asset_drop = true;
                                    }
                                }
                                let is_renaming = rename_state
                                    .as_ref()
                                    .is_some_and(|r| r.source_path == asset.path);
                                if !is_renaming {
                                    handle_asset_interactions(
                                        &resp,
                                        asset,
                                        create_target_folder,
                                        &state.project_favorites,
                                        true,
                                        true,
                                        actions,
                                        new_drag_asset,
                                    );
                                }
                            }
                        });
                    paint_project_empty_context_menu(
                        ui,
                        panel_rect,
                        (total_rows as f32) * ONE_COL_ROW_H - scroll_out.state.clamped_offset().y,
                        "project_one_col_search_bg_ctx",
                        create_target_folder,
                        true,
                        actions,
                    );
                }
            } else {
                state.project_one_col_cache.ensure_fresh(
                    index,
                    &state.project_folder_children,
                    &state.assets,
                    state.assets_cache_version,
                    &state.project_expanded_folders,
                    state.project_expanded_version,
                );
                let flat_rows = &state.project_one_col_cache.rows;
                let total_rows = flat_rows.len();
                let panel_hovered = ui
                    .input(|i| i.pointer.hover_pos())
                    .is_some_and(|p| panel_rect.contains(p));
                if panel_hovered
                    && project_arrow_nav_allowed(state, rename_state.is_some())
                    && !ui.ctx().egui_wants_keyboard_input()
                {
                    let (down, up, right, left, enter, blocked_mod) = ui.input(|i| {
                        (
                            i.key_pressed(Key::ArrowDown),
                            i.key_pressed(Key::ArrowUp),
                            i.key_pressed(Key::ArrowRight),
                            i.key_pressed(Key::ArrowLeft),
                            i.key_pressed(Key::Enter),
                            i.modifiers.command || i.modifiers.ctrl || i.modifiers.alt,
                        )
                    });
                    if !blocked_mod
                        && (down || up || right || left || enter)
                        && let Some(act) = navigate_project_one_col_arrow(
                            flat_rows,
                            state.selected_asset_path.as_deref(),
                            down,
                            up,
                            right,
                            left,
                            enter,
                        )
                    {
                        actions.push(act);
                    }
                }
                let mut ctx = OneColTreeCtx {
                    theme,
                    selected_path: state.selected_asset_path.as_deref(),
                    favorites: &state.project_favorites,
                    active_drag,
                    pointer_released,
                    rename_state,
                    hovered_this_frame,
                    actions,
                    new_drag_asset,
                    consumed_asset_drop,
                };
                ui.spacing_mut().item_spacing.y = 0.0;
                let scroll_out =
                    scroll.show_rows(ui, ONE_COL_ROW_H, total_rows, |ui, row_range| {
                        ui.spacing_mut().item_spacing.y = 0.0;
                        for row_idx in row_range {
                            match &flat_rows[row_idx] {
                                OneColFlatRow::Folder {
                                    path,
                                    depth,
                                    has_children,
                                    is_expanded,
                                } => {
                                    draw_one_col_folder_row(
                                        ui,
                                        path,
                                        *depth,
                                        *has_children,
                                        *is_expanded,
                                        &mut ctx,
                                    );
                                }
                                OneColFlatRow::File { entry, depth } => {
                                    draw_one_col_file_row(ui, entry, *depth, &mut ctx);
                                }
                            }
                        }
                    });
                paint_project_empty_context_menu(
                    ui,
                    panel_rect,
                    (total_rows as f32) * ONE_COL_ROW_H - scroll_out.state.clamped_offset().y,
                    "project_one_col_tree_bg_ctx",
                    create_target_folder,
                    true,
                    ctx.actions,
                );
            }
        });
}

struct OneColTreeCtx<'a> {
    theme: &'a Theme,
    selected_path: Option<&'a str>,
    favorites: &'a [String],
    active_drag: Option<&'a str>,
    pointer_released: bool,
    rename_state: &'a mut Option<InlineRenameState>,
    hovered_this_frame: &'a mut Option<String>,
    actions: &'a mut Vec<ProjectAction>,
    new_drag_asset: &'a mut Option<String>,
    consumed_asset_drop: &'a mut bool,
}

fn draw_one_col_folder_row(
    ui: &mut Ui,
    folder_path: &str,
    depth: usize,
    has_children: bool,
    is_expanded: bool,
    ctx: &mut OneColTreeCtx<'_>,
) {
    let is_selected = ctx.selected_path == Some(folder_path);
    let is_drop_target = ctx
        .active_drag
        .is_some_and(|src| can_move_asset_into(src, folder_path));
    let label = folder_path.rsplit('/').next().unwrap_or(folder_path);
    let icon = if is_expanded {
        ProjectIconKind::FolderOpen
    } else {
        ProjectIconKind::Folder
    };

    let avail_w = ui.available_width().max(1.0);
    let sense = if is_root_folder(folder_path) {
        Sense::click()
    } else {
        Sense::click_and_drag()
    };
    let (row_rect, resp) = ui.allocate_exact_size(vec2(avail_w, ONE_COL_ROW_H), sense);
    let indent = 6.0 + (depth as f32) * ONE_COL_INDENT;
    let tri_rect = Rect::from_min_size(
        pos2(row_rect.left() + indent, row_rect.top()),
        vec2(14.0, row_rect.height()),
    );
    let is_renaming = ctx
        .rename_state
        .as_ref()
        .is_some_and(|r| r.source_path == folder_path);

    if ui.is_rect_visible(row_rect) {
        let text_rect = {
            let painter = ui.painter();
            if is_selected {
                painter.rect_filled(row_rect, CornerRadius::ZERO, ctx.theme.selected_strong);
            } else if resp.hovered() {
                painter.rect_filled(row_rect, CornerRadius::ZERO, ctx.theme.hover);
            }
            if is_drop_target && resp.hovered() {
                painter.rect_stroke(
                    row_rect.shrink(1.0),
                    CornerRadius::same(2),
                    Stroke::new(1.5, ctx.theme.sem_prefab),
                    egui::StrokeKind::Inside,
                );
            }

            if has_children {
                let tri_col = if resp.hovered() || is_selected {
                    ctx.theme.text_2
                } else {
                    ctx.theme.text_3
                };
                paint_disclosure_triangle(painter, tri_rect.center(), is_expanded, tri_col);
            }

            let icon_rect = Rect::from_center_size(
                pos2(tri_rect.right() + 9.0, row_rect.center().y),
                vec2(16.0, 16.0),
            );
            paint_asset_icon(painter, icon_rect, icon, ctx.theme);

            let text_left = icon_rect.right() + 5.0;
            Rect::from_min_max(
                pos2(text_left, row_rect.top()),
                pos2(
                    (row_rect.right() - 6.0).max(text_left + 16.0),
                    row_rect.bottom(),
                ),
            )
        };

        if is_renaming {
            paint_inline_rename_editor(ui, text_rect, ctx.rename_state, ctx.actions);
        } else {
            let painter = ui.painter();
            let text_col = if is_selected {
                ctx.theme.text
            } else {
                ctx.theme.text_2
            };
            let galley =
                painter.layout_no_wrap(label.to_string(), FontId::proportional(11.5), text_col);
            painter.with_clip_rect(text_rect).galley(
                pos2(
                    text_rect.left(),
                    row_rect.center().y - galley.size().y * 0.5,
                ),
                galley,
                text_col,
            );
        }
    }

    let resp = resp.on_hover_text(folder_path);
    if resp.hovered() {
        *ctx.hovered_this_frame = Some(folder_path.to_string());
    }

    if is_drop_target && resp.hovered() && ctx.pointer_released {
        if let Some(src) = ctx.active_drag {
            ctx.actions.push(ProjectAction::MoveAsset {
                source_path: src.to_string(),
                target_folder: folder_path.to_string(),
            });
            *ctx.consumed_asset_drop = true;
        }
    }

    if !is_renaming {
        let tri_clicked = has_children
            && resp.clicked()
            && ui
                .input(|i| i.pointer.interact_pos())
                .is_some_and(|p| tri_rect.expand(2.0).contains(p));

        if tri_clicked {
            ctx.actions
                .push(ProjectAction::ToggleFolderExpand(folder_path.to_string()));
        } else if resp.double_clicked() {
            if has_children {
                ctx.actions
                    .push(ProjectAction::ToggleFolderExpand(folder_path.to_string()));
            }
            ctx.actions.push(ProjectAction::SelectAsset {
                path: folder_path.to_string(),
                sync_folder: Some(folder_path.to_string()),
            });
        } else if resp.clicked() {
            ctx.actions.push(ProjectAction::SelectAsset {
                path: folder_path.to_string(),
                sync_folder: Some(folder_path.to_string()),
            });
        }

        if !is_root_folder(folder_path) && resp.drag_started() {
            *ctx.new_drag_asset = Some(folder_path.to_string());
        }
    }

    let folder_entry = synthetic_folder_entry(folder_path);
    show_asset_context_menu(
        &resp,
        &folder_entry,
        folder_path,
        ctx.favorites,
        ctx.actions,
    );
}

fn draw_one_col_file_row(
    ui: &mut Ui,
    asset: &AssetEntry,
    depth: usize,
    ctx: &mut OneColTreeCtx<'_>,
) {
    let is_selected = ctx.selected_path == Some(asset.path.as_str());
    let avail_w = ui.available_width().max(1.0);
    let (row_rect, resp) =
        ui.allocate_exact_size(vec2(avail_w, ONE_COL_ROW_H), Sense::click_and_drag());
    let indent = 6.0 + (depth as f32) * ONE_COL_INDENT;
    let is_renaming = ctx
        .rename_state
        .as_ref()
        .is_some_and(|r| r.source_path == asset.path);

    if ui.is_rect_visible(row_rect) {
        let text_rect = {
            let painter = ui.painter();
            if is_selected {
                painter.rect_filled(row_rect, CornerRadius::ZERO, ctx.theme.selected_strong);
            } else if resp.hovered() {
                painter.rect_filled(row_rect, CornerRadius::ZERO, ctx.theme.hover);
            }

            // Align file icons neatly with sibling folder icons (leaving the 14px triangle column).
            let icon_rect = Rect::from_center_size(
                pos2(row_rect.left() + indent + 23.0, row_rect.center().y),
                vec2(16.0, 16.0),
            );
            let icon_kind = classify_asset_icon(&asset.asset_type, &asset.path, false);
            paint_asset_icon(painter, icon_rect, icon_kind, ctx.theme);

            let text_left = icon_rect.right() + 5.0;
            Rect::from_min_max(
                pos2(text_left, row_rect.top()),
                pos2(
                    (row_rect.right() - 6.0).max(text_left + 16.0),
                    row_rect.bottom(),
                ),
            )
        };

        if is_renaming {
            paint_inline_rename_editor(ui, text_rect, ctx.rename_state, ctx.actions);
        } else {
            let painter = ui.painter();
            let text_col = if is_selected {
                ctx.theme.text
            } else {
                ctx.theme.text_2
            };
            let galley =
                painter.layout_no_wrap(asset.name.clone(), FontId::proportional(11.5), text_col);
            painter.with_clip_rect(text_rect).galley(
                pos2(
                    text_rect.left(),
                    row_rect.center().y - galley.size().y * 0.5,
                ),
                galley,
                text_col,
            );
        }
    }

    let resp = resp.on_hover_text(&asset.path);
    if resp.hovered() {
        *ctx.hovered_this_frame = Some(asset.path.clone());
    }

    if !is_renaming {
        let parent_for_create = if asset.parent_folder.is_empty() {
            "Assets"
        } else {
            asset.parent_folder.as_str()
        };
        handle_asset_interactions(
            &resp,
            asset,
            parent_for_create,
            ctx.favorites,
            false,
            true,
            ctx.actions,
            ctx.new_drag_asset,
        );
    }
}

#[allow(clippy::too_many_arguments)]
fn paint_one_col_search_row(
    ui: &mut Ui,
    theme: &Theme,
    asset: &AssetEntry,
    idx: usize,
    is_selected: bool,
    is_drop_target: bool,
    rename_state: &mut Option<InlineRenameState>,
    actions: &mut Vec<ProjectAction>,
) -> Response {
    let avail_w = ui.available_width().max(1.0);
    let (rect, resp) =
        ui.allocate_exact_size(vec2(avail_w, ONE_COL_ROW_H), Sense::click_and_drag());
    let is_renaming = rename_state
        .as_ref()
        .is_some_and(|r| r.source_path == asset.path);

    if ui.is_rect_visible(rect) {
        let (text_left, right_edge) = {
            let painter = ui.painter();
            if is_selected {
                painter.rect_filled(rect, CornerRadius::ZERO, theme.selected_strong);
            } else if resp.hovered() {
                painter.rect_filled(rect, CornerRadius::ZERO, theme.hover);
            } else if idx % 2 == 1 {
                painter.rect_filled(rect, CornerRadius::ZERO, theme.panel_alt);
            }
            if is_drop_target && resp.hovered() {
                painter.rect_stroke(
                    rect.shrink(1.0),
                    CornerRadius::same(2),
                    Stroke::new(1.5, theme.sem_prefab),
                    egui::StrokeKind::Inside,
                );
            }

            let icon_rect =
                Rect::from_center_size(pos2(rect.left() + 14.0, rect.center().y), vec2(16.0, 16.0));
            let icon_kind = classify_asset_icon(&asset.asset_type, &asset.path, asset.is_folder);
            paint_asset_icon(painter, icon_rect, icon_kind, theme);

            let text_left = icon_rect.right() + 6.0;
            let right_edge = (rect.right() - 8.0).max(text_left + 16.0);
            (text_left, right_edge)
        };

        if is_renaming {
            let edit_rect =
                Rect::from_min_max(pos2(text_left, rect.top()), pos2(right_edge, rect.bottom()));
            paint_inline_rename_editor(ui, edit_rect, rename_state, actions);
        } else {
            let painter = ui.painter();
            let text_col = if is_selected {
                theme.text
            } else {
                theme.text_2
            };
            let name_galley =
                painter.layout_no_wrap(asset.name.clone(), FontId::proportional(11.5), text_col);
            let name_w = name_galley.size().x;

            let avail_text_w = (right_edge - text_left).max(16.0);
            let parent_str = asset.parent_folder.as_str();
            let mut name_clip_right = right_edge;

            if !parent_str.is_empty() && avail_text_w > 110.0 {
                let path_max_w = (avail_text_w - name_w.min(avail_text_w * 0.55) - 12.0).max(0.0);
                if path_max_w >= 44.0 {
                    let path_galley = painter.layout_no_wrap(
                        parent_str.to_string(),
                        FontId::proportional(10.0),
                        theme.text_3,
                    );
                    let draw_w = path_galley.size().x.min(path_max_w);
                    let path_left = right_edge - draw_w;
                    let path_rect = Rect::from_min_max(
                        pos2(path_left, rect.top()),
                        pos2(right_edge, rect.bottom()),
                    );
                    let draw_x = if path_galley.size().x <= path_max_w {
                        path_left
                    } else {
                        // Right-align truncated parent path so the immediate parent folder stays visible.
                        right_edge - path_galley.size().x
                    };
                    painter.with_clip_rect(path_rect).galley(
                        pos2(draw_x, rect.center().y - path_galley.size().y * 0.5),
                        path_galley,
                        theme.text_3,
                    );
                    name_clip_right = (path_left - 8.0).max(text_left + 16.0);
                }
            }

            let name_rect = Rect::from_min_max(
                pos2(text_left, rect.top()),
                pos2(name_clip_right, rect.bottom()),
            );
            painter.with_clip_rect(name_rect).galley(
                pos2(text_left, rect.center().y - name_galley.size().y * 0.5),
                name_galley,
                text_col,
            );
        }
    }
    resp.on_hover_text(&asset.path)
}

fn show_create_asset_menu(ui: &mut Ui, target_folder: &str, actions: &mut Vec<ProjectAction>) {
    if ui.button("Folder").clicked() {
        actions.push(ProjectAction::StartCreate {
            kind: "folder",
            folder: target_folder.to_string(),
        });
        ui.close();
    }
    ui.separator();
    if ui.button("C# Script").clicked() {
        actions.push(ProjectAction::StartCreate {
            kind: "script",
            folder: target_folder.to_string(),
        });
        ui.close();
    }
    ui.menu_button("Shader", |ui| {
        if ui.button("Standard Surface Shader").clicked() {
            actions.push(ProjectAction::StartCreate {
                kind: "shader",
                folder: target_folder.to_string(),
            });
            ui.close();
        }
        if ui.button("Unlit Shader").clicked() {
            actions.push(ProjectAction::StartCreate {
                kind: "unlitshader",
                folder: target_folder.to_string(),
            });
            ui.close();
        }
    });
    ui.separator();
    for (label, kind) in [
        ("Material", "material"),
        ("Prefab", "prefab"),
        ("Scene", "scene"),
        ("Animation Clip", "animationclip"),
    ] {
        if ui.button(label).clicked() {
            actions.push(ProjectAction::StartCreate {
                kind,
                folder: target_folder.to_string(),
            });
            ui.close();
        }
    }
}

fn show_create_inline_bar(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
    target_folder: &str,
) {
    let mut commit = false;
    let mut cancel = false;
    let Some((kind, name)) = state.project_create_modal.as_mut() else {
        return;
    };
    let kind_label = match kind.as_str() {
        "folder" => "Folder",
        "script" => "C# Script",
        "shader" => "Standard Surface Shader",
        "unlitshader" => "Unlit Shader",
        "material" => "Material",
        "prefab" => "Prefab",
        "scene" => "Scene",
        "animationclip" => "Animation Clip",
        _ => "Asset",
    };

    egui::Frame::NONE
        .fill(theme.elevated)
        .stroke(Stroke::new(1.0, theme.sem_prefab))
        .corner_radius(theme.small_radius())
        .inner_margin(Margin::symmetric(8, 5))
        .show(ui, |ui| {
            ui.horizontal(|ui| {
                ui.label(
                    egui::RichText::new(format!("New {kind_label} in {target_folder}/"))
                        .size(11.0)
                        .color(theme.text_2),
                );
                let te = ui.add(
                    egui::TextEdit::singleline(name)
                        .frame(egui::Frame::NONE)
                        .font(FontId::proportional(11.5))
                        .desired_width(170.0),
                );
                if !te.has_focus() {
                    te.request_focus();
                }
                if ui.input(|i| i.key_pressed(Key::Enter)) {
                    commit = true;
                }
                if ui.input(|i| i.key_pressed(Key::Escape)) {
                    cancel = true;
                }
                if ui.button("Create").clicked() {
                    commit = true;
                }
                if ui.button("Cancel").clicked() {
                    cancel = true;
                }
            });
        });

    if cancel {
        state.project_create_modal = None;
    } else if commit {
        if let Some((kind, raw_name)) = state.project_create_modal.take() {
            let trimmed = raw_name.trim();
            if !trimmed.is_empty() {
                submit_asset_create(&kind, target_folder, trimmed, state, bridge);
            }
        }
    }
}

fn show_rename_inline_bar(
    ui: &mut Ui,
    theme: &Theme,
    rename_state: &mut Option<InlineRenameState>,
    actions: &mut Vec<ProjectAction>,
) {
    let Some(rs) = rename_state.as_mut() else {
        return;
    };
    let mut commit = false;
    let mut cancel = false;
    let old_leaf = rs
        .source_path
        .rsplit('/')
        .next()
        .unwrap_or(&rs.source_path)
        .to_string();

    egui::Frame::NONE
        .fill(theme.elevated)
        .stroke(Stroke::new(1.0, theme.sem_prefab))
        .corner_radius(theme.small_radius())
        .inner_margin(Margin::symmetric(8, 5))
        .show(ui, |ui| {
            ui.horizontal(|ui| {
                ui.label(
                    egui::RichText::new(format!("Rename {old_leaf}:"))
                        .size(11.0)
                        .color(theme.text_2),
                );
                let te = ui.add(
                    egui::TextEdit::singleline(&mut rs.draft_name)
                        .frame(egui::Frame::NONE)
                        .font(FontId::proportional(11.5))
                        .desired_width(180.0),
                );
                if !rs.focus_requested {
                    te.request_focus();
                    rs.focus_requested = true;
                }
                if ui.input(|i| i.key_pressed(Key::Enter)) {
                    commit = true;
                }
                if ui.input(|i| i.key_pressed(Key::Escape)) {
                    cancel = true;
                }
                if ui.button("Rename").clicked() {
                    commit = true;
                }
                if ui.button("Cancel").clicked() {
                    cancel = true;
                }
            });
        });

    if cancel {
        actions.push(ProjectAction::CancelRename);
    } else if commit {
        actions.push(ProjectAction::CommitRename {
            source_path: rs.source_path.clone(),
            new_name: rs.draft_name.clone(),
        });
    }
}

fn paint_inline_rename_editor(
    ui: &mut Ui,
    rect: Rect,
    rename_state: &mut Option<InlineRenameState>,
    actions: &mut Vec<ProjectAction>,
) {
    let Some(rs) = rename_state.as_mut() else {
        return;
    };
    let edit_id = ui.scope_id().with(("project_row_rename", &rs.source_path));
    let mut child_ui = ui.new_child(
        egui::UiBuilder::new()
            .max_rect(rect.shrink2(vec2(0.0, 1.0)))
            .layout(egui::Layout::left_to_right(egui::Align::Center)),
    );
    let te = child_ui.add(
        egui::TextEdit::singleline(&mut rs.draft_name)
            .id(edit_id)
            .frame(egui::Frame::NONE)
            .font(FontId::proportional(11.5))
            .desired_width(rect.width().max(24.0)),
    );
    if !rs.focus_requested {
        te.request_focus();
        rs.focus_requested = true;
    }
    if ui.input(|i| i.key_pressed(Key::Escape)) {
        actions.push(ProjectAction::CancelRename);
    } else if ui.input(|i| i.key_pressed(Key::Enter)) || te.lost_focus() {
        actions.push(ProjectAction::CommitRename {
            source_path: rs.source_path.clone(),
            new_name: rs.draft_name.clone(),
        });
    }
}

fn submit_asset_create(
    kind: &str,
    folder: &str,
    name: &str,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
    match kind {
        "folder" => {
            let path = format!("{folder}/{name}");
            bridge.send_command(
                NativeGuiCommand::AssetCreate {
                    kind: "folder".into(),
                    path,
                    shader: None,
                    contents: None,
                    type_name: None,
                },
                "Create Folder",
                RefreshFlags::new(false, false, true),
            );
            if state.project_expanded_folders.insert(folder.to_string()) {
                state.project_expanded_version = state.project_expanded_version.wrapping_add(1);
            }
        }
        "script" => {
            let file_name = if name.ends_with(".cs") {
                name.to_string()
            } else {
                format!("{name}.cs")
            };
            let path = format!("{folder}/{file_name}");
            bridge.send_command(
                NativeGuiCommand::AssetCreate {
                    kind: "script".into(),
                    path,
                    shader: None,
                    contents: None,
                    type_name: None,
                },
                "Create C# Script",
                RefreshFlags::new(false, false, true),
            );
        }
        "material" => {
            let file_name = if name.ends_with(".mat") {
                name.to_string()
            } else {
                format!("{name}.mat")
            };
            let path = format!("{folder}/{file_name}");
            bridge.send_command(
                NativeGuiCommand::AssetCreate {
                    kind: "material".into(),
                    path,
                    shader: Some("Standard".into()),
                    contents: None,
                    type_name: None,
                },
                "Create Material",
                RefreshFlags::new(false, false, true),
            );
        }
        "shader" | "unlitshader" => {
            let file_name = if name.ends_with(".shader") {
                name.to_string()
            } else {
                format!("{name}.shader")
            };
            let path = format!("{folder}/{file_name}");
            bridge.send_command(
                NativeGuiCommand::AssetCreate {
                    kind: kind.to_string(),
                    path,
                    shader: None,
                    contents: None,
                    type_name: None,
                },
                "Create Shader",
                RefreshFlags::new(false, false, true),
            );
        }
        "prefab" => {
            let file_name = if name.ends_with(".prefab") {
                name.to_string()
            } else {
                format!("{name}.prefab")
            };
            let path = format!("{folder}/{file_name}");
            bridge.send_command(
                NativeGuiCommand::AssetCreate {
                    kind: "prefab".into(),
                    path,
                    shader: None,
                    contents: None,
                    type_name: None,
                },
                "Create Prefab",
                RefreshFlags::new(false, false, true),
            );
        }
        "animationclip" => {
            let file_name = if name.ends_with(".anim") {
                name.to_string()
            } else {
                format!("{name}.anim")
            };
            let path = format!("{folder}/{file_name}");
            bridge.send_command(
                NativeGuiCommand::AssetCreate {
                    kind: "animationclip".into(),
                    path,
                    shader: None,
                    contents: None,
                    type_name: None,
                },
                "Create Animation Clip",
                RefreshFlags::new(false, false, true),
            );
        }
        "scene" => {
            let file_name = if name.ends_with(".unity") {
                name.to_string()
            } else {
                format!("{name}.unity")
            };
            let path = format!("{folder}/{file_name}");
            let scene_yaml = "%YAML 1.1\n%TAG !u! tag:unity3d.com,2011:\n--- !u!29 &1\nOcclusionCullingSettings:\n  m_ObjectHideFlags: 0\n";
            bridge.send_command(
                NativeGuiCommand::AssetCreate {
                    kind: "text".into(),
                    path,
                    shader: None,
                    contents: Some(scene_yaml.into()),
                    type_name: None,
                },
                "Create Scene",
                RefreshFlags::new(false, false, true),
            );
        }
        _ => {}
    }
    state.toast(format!("Creating {name}..."));
}

fn breadcrumb_parents(parents: &str) -> impl Iterator<Item = (&str, &str)> + Clone {
    parents
        .match_indices('/')
        .map(|(end, _)| end)
        .chain(std::iter::once(parents.len()))
        .filter_map(|end| {
            let path = &parents[..end];
            let name = path.rsplit('/').next()?;
            (!name.is_empty()).then_some((name, path))
        })
}

fn show_breadcrumbs(
    ui: &mut Ui,
    theme: &Theme,
    current_folder: &str,
    actions: &mut Vec<ProjectAction>,
) {
    let favorite = current_folder.starts_with("__fav::");
    let (parents, current) = if favorite {
        ("Favorites", favorite_display_name(current_folder))
    } else {
        current_folder
            .rsplit_once('/')
            .unwrap_or(("", current_folder))
    };
    let font = FontId::new(crate::theme::LABEL_FONT, crate::theme::heading_family());
    let width = ui.available_width();
    if width < 1. {
        return;
    }
    // Keep the leaf visible, even when the path must collapse into a menu.
    let leaf = ui
        .painter()
        .layout_no_wrap(current.into(), font, theme.text);
    let regular = FontId::proportional(crate::theme::LABEL_FONT);
    let gap = ui.spacing().item_spacing.x;
    let arrow = 12. + 2. * gap;
    let ancestors = breadcrumb_parents(parents);
    let needed = ancestors.clone().fold(leaf.size().x, |w, (part, _)| {
        w + arrow
            + ui.painter()
                .layout_no_wrap(part.into(), regular.clone(), theme.text)
                .size()
                .x
    });
    let separator = |ui: &mut Ui| {
        widgets::icon_widget(ui, 12., widgets::IconKind::ChevronRight, theme.text_2);
    };
    if needed <= width {
        for (part, path) in ancestors {
            let response = ui.add(
                egui::Label::new(
                    egui::RichText::new(part)
                        .font(regular.clone())
                        .color(theme.text),
                )
                .sense(if favorite {
                    Sense::hover()
                } else {
                    Sense::click()
                }),
            );
            if !favorite && response.clicked() {
                actions.push(ProjectAction::NavigateFolder(path.to_owned()));
            }
            separator(ui);
        }
    } else if !favorite && !parents.is_empty() && width >= 64. {
        widgets::icon_menu(
            ui,
            theme,
            widgets::IconKind::DotsVertical,
            "Parent folders",
            false,
            |ui| {
                for (part, path) in ancestors {
                    if ui.button(part).clicked() {
                        actions.push(ProjectAction::NavigateFolder(path.to_owned()));
                        ui.close();
                    }
                }
            },
        );
        separator(ui);
    }
    ui.add(egui::Label::new(crate::theme::heading(current).color(theme.text)).truncate())
        .on_hover_text(current_folder);
}

fn sidebar_indent(depth: usize) -> f32 {
    // Assets and Packages are section roots. Indent below their immediate children.
    9. + depth.saturating_sub(1) as f32 * 12.
}

#[allow(clippy::too_many_arguments)]
fn draw_sidebar_folder_tree_node(
    ui: &mut Ui,
    theme: &Theme,
    folder_path: &str,
    depth: usize,
    tree: &BTreeMap<String, Vec<String>>,
    expanded: &HashSet<String>,
    current_folder: &str,
    favorites: &HashSet<&str>,
    active_drag: Option<&str>,
    pointer_released: bool,
    hovered_this_frame: &mut Option<String>,
    actions: &mut Vec<ProjectAction>,
    consumed_asset_drop: &mut bool,
) {
    let children = tree.get(folder_path);
    let has_children = children.is_some_and(|c| !c.is_empty());
    let is_expanded = expanded.contains(folder_path);
    let is_selected = current_folder == folder_path;
    let is_drop_target = active_drag.is_some_and(|src| can_move_asset_into(src, folder_path));
    let label = folder_path.rsplit('/').next().unwrap_or(folder_path);
    let icon = ProjectIconKind::Folder;

    let (row_rect, resp) = paint_sidebar_row_with_rect(
        ui,
        theme,
        depth,
        has_children,
        is_expanded,
        is_selected,
        is_drop_target,
        icon,
        label,
    );
    let resp = resp.on_hover_text(folder_path);
    if resp.hovered() {
        *hovered_this_frame = Some(folder_path.to_string());
    }

    if is_drop_target && resp.hovered() && pointer_released {
        if let Some(src) = active_drag {
            actions.push(ProjectAction::MoveAsset {
                source_path: src.to_string(),
                target_folder: folder_path.to_string(),
            });
            *consumed_asset_drop = true;
        }
    }

    let indent = sidebar_indent(depth);
    let chev_rect = Rect::from_min_size(
        pos2(row_rect.left() + indent, row_rect.top()),
        vec2(14.0, row_rect.height()),
    );
    let chev_clicked = has_children
        && resp.clicked()
        && ui
            .input(|i| i.pointer.interact_pos())
            .is_some_and(|p| chev_rect.contains(p));

    if chev_clicked {
        actions.push(ProjectAction::ToggleFolderExpand(folder_path.to_string()));
    } else if resp.double_clicked() && has_children {
        actions.push(ProjectAction::ToggleFolderExpand(folder_path.to_string()));
        actions.push(ProjectAction::NavigateFolder(folder_path.to_string()));
    } else if resp.clicked() {
        actions.push(ProjectAction::NavigateFolder(folder_path.to_string()));
    }

    let is_fav = favorites.contains(folder_path);
    resp.context_menu(|ui| {
        ui.menu_button("Create", |ui| {
            show_create_asset_menu(ui, folder_path, actions);
        });
        ui.separator();
        if ui.button(reveal_menu_label()).clicked() {
            actions.push(ProjectAction::RevealInFileManager(folder_path.to_string()));
            ui.close();
        }
        if ui.button("Copy Path").clicked() {
            actions.push(ProjectAction::CopyPath(folder_path.to_string()));
            ui.close();
        }
        let fav_lbl = if is_fav {
            "Unpin from Favorites"
        } else {
            "Pin to Favorites"
        };
        if ui.button(fav_lbl).clicked() {
            actions.push(ProjectAction::ToggleFavoriteFolder(folder_path.to_string()));
            ui.close();
        }
    });

    if has_children
        && is_expanded
        && let Some(kids) = children
    {
        for child in kids {
            draw_sidebar_folder_tree_node(
                ui,
                theme,
                child,
                depth + 1,
                tree,
                expanded,
                current_folder,
                favorites,
                active_drag,
                pointer_released,
                hovered_this_frame,
                actions,
                consumed_asset_drop,
            );
        }
    }
}

#[allow(clippy::too_many_arguments)]
fn paint_sidebar_row(
    ui: &mut Ui,
    theme: &Theme,
    depth: usize,
    has_children: bool,
    is_expanded: bool,
    is_selected: bool,
    is_drop_target: bool,
    icon: ProjectIconKind,
    label: &str,
) -> Response {
    paint_sidebar_row_with_rect(
        ui,
        theme,
        depth,
        has_children,
        is_expanded,
        is_selected,
        is_drop_target,
        icon,
        label,
    )
    .1
}

#[allow(clippy::too_many_arguments)]
fn paint_sidebar_row_with_rect(
    ui: &mut Ui,
    theme: &Theme,
    depth: usize,
    has_children: bool,
    is_expanded: bool,
    is_selected: bool,
    is_drop_target: bool,
    icon: ProjectIconKind,
    label: &str,
) -> (Rect, Response) {
    let avail_w = ui.available_width().max(1.0);
    let (rect, resp) =
        ui.allocate_exact_size(vec2(avail_w, crate::theme::FIELD_HEIGHT), Sense::click());
    if ui.is_rect_visible(rect) {
        let painter = ui.painter();
        if is_selected {
            painter.rect_filled(rect, CornerRadius::ZERO, theme.selected_strong);
        } else if resp.hovered() {
            painter.rect_filled(rect, CornerRadius::ZERO, theme.hover);
        }
        if is_drop_target && resp.hovered() {
            painter.rect_stroke(
                rect.shrink(1.0),
                CornerRadius::same(2),
                Stroke::new(1.5, theme.sem_prefab),
                egui::StrokeKind::Inside,
            );
        }

        let indent = sidebar_indent(depth);
        let chev_center = pos2(rect.left() + indent + 6.0, rect.center().y);
        if has_children {
            let tri_col = if resp.hovered() || is_selected {
                theme.text_2
            } else {
                theme.text_3
            };
            paint_disclosure_triangle(painter, chev_center, is_expanded, tri_col);
        }
        let icon_x = rect.left() + indent + 26.0;
        paint_asset_icon(
            painter,
            Rect::from_center_size(pos2(icon_x, rect.center().y), vec2(15.0, 15.0)),
            icon,
            theme,
        );

        let text_left = icon_x + 14.0;
        let text_rect = Rect::from_min_max(
            pos2(text_left, rect.top()),
            pos2((rect.right() - 6.0).max(text_left + 12.0), rect.bottom()),
        );
        let text_col = if is_selected {
            theme.selected_text()
        } else {
            theme.text
        };
        let galley = painter.layout_no_wrap(
            label.to_string(),
            FontId::proportional(crate::theme::LABEL_FONT),
            text_col,
        );
        painter.with_clip_rect(text_rect).galley(
            pos2(text_rect.left(), rect.center().y - galley.size().y * 0.5),
            galley,
            text_col,
        );
    }
    (rect, resp)
}

/// Paints a compact inline scope chip button (`In All`, `In Assets`, `In Packages`, `In Current Folder`).
fn paint_scope_chip(ui: &mut Ui, theme: &Theme, label: &str, active: bool) -> Response {
    let fg = if active { theme.text } else { theme.text_2 };
    let galley = ui
        .painter()
        .layout_no_wrap(label.to_string(), FontId::proportional(10.5), fg);
    let (rect, resp) = ui.allocate_exact_size(vec2(galley.size().x + 12.0, 18.0), Sense::click());
    if ui.is_rect_visible(rect) {
        let fill = if active {
            theme.selected_strong
        } else if resp.hovered() {
            theme.hover
        } else {
            Color32::TRANSPARENT
        };
        let stroke = if active {
            Stroke::new(1.0, theme.sem_prefab)
        } else if resp.hovered() {
            Stroke::new(1.0, theme.border_strong)
        } else {
            Stroke::new(1.0, theme.border)
        };
        ui.painter().rect(
            rect,
            CornerRadius::same(4),
            fill,
            stroke,
            egui::StrokeKind::Inside,
        );
        ui.painter().text(
            rect.center(),
            Align2::CENTER_CENTER,
            label,
            FontId::proportional(10.5),
            if active || resp.hovered() {
                theme.text
            } else {
                theme.text_2
            },
        );
    }
    resp
}

/// Paints a compact vector 1-Column / 2-Column layout toggle button in the Project subbar.
fn paint_layout_toggle_button(
    ui: &mut Ui,
    theme: &Theme,
    layout: ProjectBrowserLayout,
) -> Response {
    let (rect, resp) = ui.allocate_exact_size(vec2(21., 22.), Sense::click());
    if resp.hovered() {
        ui.painter()
            .rect_filled(rect, theme.small_radius(), theme.hover);
    }
    let icon = match layout {
        ProjectBrowserLayout::TwoColumn => widgets::IconKind::Layout,
        ProjectBrowserLayout::OneColumn => widgets::IconKind::Hierarchy,
    };
    widgets::paint_icon(
        ui.painter(),
        Rect::from_center_size(rect.center(), vec2(16., 16.)),
        icon,
        theme.text,
    );
    let tip = match layout {
        ProjectBrowserLayout::TwoColumn => "Two Column Layout (click for One Column)",
        ProjectBrowserLayout::OneColumn => "One Column Layout (click for Two Column)",
    };
    resp.on_hover_text(tip)
}

/// Paints a crisp filled vector disclosure triangle (no Unicode font glyphs).
fn paint_disclosure_triangle(
    painter: &egui::Painter,
    center: Pos2,
    expanded: bool,
    color: Color32,
) {
    widgets::paint_icon(
        painter,
        Rect::from_center_size(center, vec2(12., 12.)),
        if expanded {
            widgets::IconKind::ChevronDown
        } else {
            widgets::IconKind::ChevronRight
        },
        color,
    );
}

/// Fits a thumbnail with `aspect = width / height` inside `bounds`, centered with zero distortion.
fn fit_thumbnail_rect(bounds: Rect, aspect: f32) -> Rect {
    let bw = bounds.width().max(1.0);
    let bh = bounds.height().max(1.0);
    let a = aspect.clamp(0.15, 6.0);
    let (w, h) = if bw / bh > a {
        (bh * a, bh)
    } else {
        (bw, bw / a)
    };
    Rect::from_center_size(bounds.center(), vec2(w.max(4.0), h.max(4.0)))
}

/// Paints a tight, dense Unity-style asset tile with live GPU thumbnail (or crisp vector icon
/// fallback), optional circular `>` sub-asset expand button, and single-line label.
#[allow(clippy::too_many_arguments)]
fn paint_dense_tile(
    ui: &mut Ui,
    theme: &Theme,
    asset: &AssetEntry,
    size: egui::Vec2,
    is_selected: bool,
    is_drop_target: bool,
    sub_expanded: bool,
    thumbnail: Option<ThumbnailEntry>,
) -> (Response, bool) {
    let (rect, resp) = ui.allocate_exact_size(size, Sense::click_and_drag());
    let expand_btn_rect = asset.has_sub_assets.then(|| {
        Rect::from_center_size(
            pos2(rect.right() - 8.5, rect.center().y - TILE_LABEL_H * 0.35),
            vec2(14.0, 14.0),
        )
    });
    let expand_clicked = expand_btn_rect.is_some_and(|r| {
        resp.clicked()
            && ui
                .input(|i| i.pointer.interact_pos())
                .is_some_and(|p| r.expand(2.5).contains(p))
    });

    if ui.is_rect_visible(rect) {
        let painter = ui.painter();
        let radius = theme.small_radius();

        if is_selected {
            painter.rect(
                rect,
                radius,
                theme.selected_strong,
                Stroke::new(1.0, theme.sem_prefab),
                egui::StrokeKind::Inside,
            );
        } else if resp.hovered() {
            painter.rect_filled(rect, radius, theme.hover);
        }
        if is_drop_target && resp.hovered() {
            painter.rect_stroke(
                rect,
                radius,
                Stroke::new(1.5, theme.sem_prefab),
                egui::StrokeKind::Inside,
            );
        }

        let icon_kind = classify_asset_icon(&asset.asset_type, &asset.path, asset.is_folder);

        // Tight icon / GPU thumbnail box (~74% of tile height) with compact padding.
        let icon_area_h = (rect.height() - TILE_LABEL_H - TILE_PAD * 2.0).max(16.0);
        let icon_side = (icon_area_h - 6.0)
            .max(16.0)
            .min(rect.width() - TILE_PAD * 2.0 - if asset.has_sub_assets { 6.0 } else { 0.0 });
        let icon_center = pos2(
            rect.center().x - if asset.has_sub_assets { 2.0 } else { 0.0 },
            rect.top() + TILE_PAD + 3.0 + icon_side * 0.5,
        );
        let icon_rect = Rect::from_center_size(icon_center, vec2(icon_side, icon_side));

        if let Some(thumb) = thumbnail {
            let draw_rect = fit_thumbnail_rect(icon_rect, thumb.aspect());
            painter.rect_filled(icon_rect, CornerRadius::same(3), theme.bg);
            painter.image(
                thumb.egui_id,
                draw_rect,
                Rect::from_min_max(pos2(0.0, 0.0), pos2(1.0, 1.0)),
                Color32::WHITE,
            );
            painter.rect_stroke(
                icon_rect,
                CornerRadius::same(3),
                Stroke::new(1.0, theme.border),
                egui::StrokeKind::Inside,
            );
        } else {
            paint_asset_icon(painter, icon_rect, icon_kind, theme);
        }

        // Unity-style circular `>` / `<` expand button on multi-asset files (sprite sheets, FBX).
        if let Some(btn_r) = expand_btn_rect {
            let btn_hovered = ui
                .input(|i| i.pointer.hover_pos())
                .is_some_and(|p| btn_r.expand(2.5).contains(p));
            let fill = if sub_expanded {
                theme.sem_prefab
            } else if btn_hovered {
                theme.elevated
            } else {
                theme.panel_alt
            };
            let stroke_col = if sub_expanded || btn_hovered {
                theme.sem_prefab
            } else {
                theme.border_strong
            };
            painter.circle(btn_r.center(), 6.5, fill, Stroke::new(1.0, stroke_col));
            let arrow_col = if sub_expanded {
                theme.selected_text()
            } else if btn_hovered {
                theme.text
            } else {
                theme.text_2
            };
            let c = btn_r.center();
            let dir = if sub_expanded { -1.0 } else { 1.0 };
            painter.add(egui::Shape::convex_polygon(
                vec![
                    pos2(c.x - 1.8 * dir, c.y - 3.0),
                    pos2(c.x + 2.4 * dir, c.y),
                    pos2(c.x - 1.8 * dir, c.y + 3.0),
                ],
                arrow_col,
                Stroke::NONE,
            ));
        }

        // Crisp single-line truncated filename directly below icon.
        let label_rect = Rect::from_min_max(
            pos2(rect.left() + TILE_PAD, rect.bottom() - TILE_LABEL_H - 2.0),
            pos2(rect.right() - TILE_PAD, rect.bottom() - 2.0),
        );
        let label_text = display_asset_name(asset);
        let text_col = theme.text;
        let truncated = truncate_single_line(
            painter,
            label_text,
            FontId::proportional(12.),
            label_rect.width().max(12.0),
        );
        let galley = painter.layout_no_wrap(truncated, FontId::proportional(12.), text_col);
        let tx = (label_rect.center().x - galley.size().x * 0.5).max(label_rect.left());
        let ty = label_rect.center().y - galley.size().y * 0.5;
        painter
            .with_clip_rect(label_rect)
            .galley(pos2(tx, ty), galley, text_col);
    }
    (resp.on_hover_text(&asset.path), expand_clicked)
}

/// Paints an inline expanded sub-asset tile (Sprite from sprite sheet, Mesh/Material/Clip from FBX).
fn paint_sub_asset_tile(
    ui: &mut Ui,
    theme: &Theme,
    sub: &SubAssetEntry,
    size: egui::Vec2,
    is_selected: bool,
    thumbnail: Option<ThumbnailEntry>,
) -> Response {
    let (rect, resp) = ui.allocate_exact_size(size, Sense::click_and_drag());
    if ui.is_rect_visible(rect) {
        let painter = ui.painter();
        let radius = theme.small_radius();
        let bg = if is_selected {
            theme.selected_strong
        } else if resp.hovered() {
            theme.hover
        } else {
            theme.panel_alt
        };
        let border_col = if is_selected {
            theme.sem_prefab
        } else {
            theme.border
        };
        painter.rect(
            rect,
            radius,
            bg,
            Stroke::new(1.0, border_col),
            egui::StrokeKind::Inside,
        );
        // Subtle left accent stripe indicating inline sub-asset membership.
        painter.rect_filled(
            Rect::from_min_max(
                pos2(rect.left() + 1.0, rect.top() + 3.0),
                pos2(rect.left() + 3.0, rect.bottom() - 3.0),
            ),
            CornerRadius::same(1),
            theme.sem_prefab.linear_multiply(0.75),
        );

        let icon_area_h = (rect.height() - TILE_LABEL_H - TILE_PAD * 2.0).max(16.0);
        let icon_side = (icon_area_h - 8.0)
            .max(16.0)
            .min(rect.width() - TILE_PAD * 2.0 - 4.0);
        let icon_center = pos2(
            rect.center().x + 1.0,
            rect.top() + TILE_PAD + 3.0 + icon_side * 0.5,
        );
        let icon_rect = Rect::from_center_size(icon_center, vec2(icon_side, icon_side));

        if let Some(thumb) = thumbnail {
            let draw_rect = fit_thumbnail_rect(icon_rect, thumb.aspect());
            painter.rect_filled(icon_rect, CornerRadius::same(3), theme.bg);
            painter.image(
                thumb.egui_id,
                draw_rect,
                Rect::from_min_max(pos2(0.0, 0.0), pos2(1.0, 1.0)),
                Color32::WHITE,
            );
            painter.rect_stroke(
                icon_rect,
                CornerRadius::same(3),
                Stroke::new(1.0, theme.border),
                egui::StrokeKind::Inside,
            );
        } else {
            let icon_kind = classify_asset_icon(&sub.type_name, &sub.asset_path, false);
            paint_asset_icon(painter, icon_rect, icon_kind, theme);
        }

        let label_rect = Rect::from_min_max(
            pos2(
                rect.left() + TILE_PAD + 2.0,
                rect.bottom() - TILE_LABEL_H - 2.0,
            ),
            pos2(rect.right() - TILE_PAD, rect.bottom() - 2.0),
        );
        let truncated = truncate_single_line(
            painter,
            &sub.name,
            FontId::proportional(11.0),
            label_rect.width().max(12.0),
        );
        let galley = painter.layout_no_wrap(truncated, FontId::proportional(11.0), theme.text_2);
        let tx = (label_rect.center().x - galley.size().x * 0.5).max(label_rect.left());
        let ty = label_rect.center().y - galley.size().y * 0.5;
        painter
            .with_clip_rect(label_rect)
            .galley(pos2(tx, ty), galley, theme.text_2);
    }
    resp.on_hover_text(format!(
        "{} ({})\nSub-asset of {}",
        sub.name, sub.short_type, sub.asset_path
    ))
}

/// Paints an indented child row for an expanded sub-asset in Two Column List view.
fn paint_sub_asset_list_row(
    ui: &mut Ui,
    theme: &Theme,
    sub: &SubAssetEntry,
    idx: usize,
    is_selected: bool,
    thumbnail: Option<ThumbnailEntry>,
) -> Response {
    let avail_w = ui.available_width().max(1.0);
    let (rect, resp) = ui.allocate_exact_size(vec2(avail_w, LIST_ROW_H), Sense::click_and_drag());
    if ui.is_rect_visible(rect) {
        let painter = ui.painter();
        if is_selected {
            painter.rect_filled(rect, CornerRadius::ZERO, theme.selected_strong);
        } else if resp.hovered() {
            painter.rect_filled(rect, CornerRadius::ZERO, theme.hover);
        } else if idx % 2 == 1 {
            painter.rect_filled(rect, CornerRadius::ZERO, theme.panel_alt);
        }

        let icon_rect =
            Rect::from_center_size(pos2(rect.left() + 30.0, rect.center().y), vec2(15.0, 15.0));
        if let Some(thumb) = thumbnail {
            let draw_rect = fit_thumbnail_rect(icon_rect, thumb.aspect());
            painter.image(
                thumb.egui_id,
                draw_rect,
                Rect::from_min_max(pos2(0.0, 0.0), pos2(1.0, 1.0)),
                Color32::WHITE,
            );
        } else {
            let icon_kind = classify_asset_icon(&sub.type_name, &sub.asset_path, false);
            paint_asset_icon(painter, icon_rect, icon_kind, theme);
        }

        let type_galley = painter.layout_no_wrap(
            sub.short_type.clone(),
            FontId::proportional(10.0),
            theme.text_3,
        );
        let type_x = (rect.right() - type_galley.size().x - 8.0).max(rect.left() + 80.0);
        painter.galley(
            pos2(type_x, rect.center().y - type_galley.size().y * 0.5),
            type_galley,
            theme.text_3,
        );

        let text_left = icon_rect.right() + 7.0;
        let text_right = (type_x - 8.0).max(text_left + 16.0);
        let text_col = if is_selected {
            theme.text
        } else {
            theme.text_2
        };
        let name_galley =
            painter.layout_no_wrap(sub.name.clone(), FontId::proportional(11.0), text_col);
        let text_rect =
            Rect::from_min_max(pos2(text_left, rect.top()), pos2(text_right, rect.bottom()));
        painter.with_clip_rect(text_rect).galley(
            pos2(
                text_rect.left(),
                rect.center().y - name_galley.size().y * 0.5,
            ),
            name_galley,
            text_col,
        );
    }
    resp.on_hover_text(format!("{} ({})", sub.name, sub.short_type))
}

/// Paints a compact 1-row list item when `project_icon_size <= 22.0` in Two Column layout.
#[allow(clippy::too_many_arguments)]
fn paint_list_row(
    ui: &mut Ui,
    theme: &Theme,
    asset: &AssetEntry,
    idx: usize,
    is_selected: bool,
    show_parent_path: bool,
    is_drop_target: bool,
    sub_expanded: bool,
    rename_state: &mut Option<InlineRenameState>,
    actions: &mut Vec<ProjectAction>,
) -> (Response, bool) {
    let avail_w = ui.available_width().max(1.0);
    let (rect, resp) = ui.allocate_exact_size(vec2(avail_w, LIST_ROW_H), Sense::click_and_drag());
    let chev_rect = asset.has_sub_assets.then(|| {
        Rect::from_center_size(pos2(rect.left() + 9.0, rect.center().y), vec2(12.0, 12.0))
    });
    let expand_clicked = chev_rect.is_some_and(|r| {
        resp.clicked()
            && ui
                .input(|i| i.pointer.interact_pos())
                .is_some_and(|p| r.expand(2.5).contains(p))
    });
    let is_renaming = rename_state
        .as_ref()
        .is_some_and(|r| r.source_path == asset.path);

    if ui.is_rect_visible(rect) {
        let (text_left, text_right) = {
            let painter = ui.painter();
            if is_selected {
                painter.rect_filled(rect, CornerRadius::ZERO, theme.selected_strong);
            } else if resp.hovered() {
                painter.rect_filled(rect, CornerRadius::ZERO, theme.hover);
            } else if idx % 2 == 1 {
                painter.rect_filled(rect, CornerRadius::ZERO, theme.panel_alt);
            }
            if is_drop_target && resp.hovered() {
                painter.rect_stroke(
                    rect.shrink(1.0),
                    CornerRadius::same(2),
                    Stroke::new(1.5, theme.sem_prefab),
                    egui::StrokeKind::Inside,
                );
            }

            if let Some(cr) = chev_rect {
                paint_disclosure_triangle(
                    painter,
                    cr.center(),
                    sub_expanded,
                    if resp.hovered() {
                        theme.text
                    } else {
                        theme.text_3
                    },
                );
            }

            let icon_kind = classify_asset_icon(&asset.asset_type, &asset.path, asset.is_folder);
            let icon_rect =
                Rect::from_center_size(pos2(rect.left() + 24.0, rect.center().y), vec2(15.0, 15.0));
            paint_asset_icon(painter, icon_rect, icon_kind, theme);

            let type_badge = if asset.is_folder {
                "Folder"
            } else {
                asset.short_type.as_str()
            };
            let type_galley = painter.layout_no_wrap(
                type_badge.to_string(),
                FontId::proportional(10.0),
                theme.text_3,
            );
            let type_x = (rect.right() - type_galley.size().x - 8.0).max(rect.left() + 80.0);
            painter.galley(
                pos2(type_x, rect.center().y - type_galley.size().y * 0.5),
                type_galley,
                theme.text_3,
            );

            let text_left = icon_rect.right() + 7.0;
            let text_right = (type_x - 8.0).max(text_left + 16.0);
            (text_left, text_right)
        };

        if is_renaming {
            let edit_rect =
                Rect::from_min_max(pos2(text_left, rect.top()), pos2(text_right, rect.bottom()));
            paint_inline_rename_editor(ui, edit_rect, rename_state, actions);
        } else {
            let painter = ui.painter();
            let text_col = if is_selected {
                theme.text
            } else {
                theme.text_2
            };
            let name_galley =
                painter.layout_no_wrap(asset.name.clone(), FontId::proportional(11.5), text_col);
            let mut name_clip_right = text_right;

            if show_parent_path && !asset.parent_folder.is_empty() {
                let avail_mid = text_right - text_left;
                let path_max_w =
                    (avail_mid - name_galley.size().x.min(avail_mid * 0.55) - 10.0).max(0.0);
                if path_max_w >= 48.0 {
                    let path_galley = painter.layout_no_wrap(
                        asset.parent_folder.clone(),
                        FontId::proportional(10.0),
                        theme.text_3,
                    );
                    let draw_w = path_galley.size().x.min(path_max_w);
                    let path_left = text_right - draw_w;
                    let path_rect = Rect::from_min_max(
                        pos2(path_left, rect.top()),
                        pos2(text_right, rect.bottom()),
                    );
                    let draw_x = if path_galley.size().x <= path_max_w {
                        path_left
                    } else {
                        text_right - path_galley.size().x
                    };
                    painter.with_clip_rect(path_rect).galley(
                        pos2(draw_x, rect.center().y - path_galley.size().y * 0.5),
                        path_galley,
                        theme.text_3,
                    );
                    name_clip_right = (path_left - 8.0).max(text_left + 16.0);
                }
            }

            let text_rect = Rect::from_min_max(
                pos2(text_left, rect.top()),
                pos2(name_clip_right, rect.bottom()),
            );
            painter.with_clip_rect(text_rect).galley(
                pos2(
                    text_rect.left(),
                    rect.center().y - name_galley.size().y * 0.5,
                ),
                name_galley,
                text_col,
            );
        }
    }
    (resp.on_hover_text(&asset.path), expand_clicked)
}

#[allow(clippy::too_many_arguments)]
fn handle_asset_interactions(
    resp: &Response,
    asset: &AssetEntry,
    create_folder: &str,
    favorites: &[String],
    from_search: bool,
    sync_parent_folder: bool,
    actions: &mut Vec<ProjectAction>,
    new_drag_asset: &mut Option<String>,
) {
    if resp.double_clicked() {
        actions.push(ProjectAction::OpenAsset {
            asset: asset.clone(),
            from_search,
        });
    } else if resp.clicked() {
        let sync_folder = if sync_parent_folder {
            if asset.is_folder {
                Some(asset.path.clone())
            } else if !asset.parent_folder.is_empty() {
                Some(asset.parent_folder.clone())
            } else {
                None
            }
        } else {
            None
        };
        actions.push(ProjectAction::SelectAsset {
            path: asset.path.clone(),
            sync_folder,
        });
    }

    if resp.drag_started() && !is_root_folder(&asset.path) {
        *new_drag_asset = Some(asset.path.clone());
    }

    show_asset_context_menu(resp, asset, create_folder, favorites, actions);
}

fn show_asset_context_menu(
    resp: &Response,
    asset: &AssetEntry,
    create_folder: &str,
    favorites: &[String],
    actions: &mut Vec<ProjectAction>,
) {
    let is_fav = asset.is_folder && favorites.iter().any(|f| f == &asset.path);
    let is_root = is_root_folder(&asset.path);
    resp.context_menu(|ui| {
        ui.menu_button("Create", |ui| {
            let folder = if asset.is_folder {
                asset.path.as_str()
            } else {
                create_folder
            };
            show_create_asset_menu(ui, folder, actions);
        });
        ui.separator();
        if !asset.is_folder && ui.button("Open").clicked() {
            actions.push(ProjectAction::OpenAsset {
                asset: asset.clone(),
                from_search: false,
            });
            ui.close();
        }
        if ui.button("Show in Inspector").clicked() {
            actions.push(ProjectAction::ShowInInspector(asset.path.clone()));
            ui.close();
        }
        if ui.button(reveal_menu_label()).clicked() {
            actions.push(ProjectAction::RevealInFileManager(asset.path.clone()));
            ui.close();
        }
        if ui.button("Copy Path").clicked() {
            actions.push(ProjectAction::CopyPath(asset.path.clone()));
            ui.close();
        }
        if !asset.is_folder && ui.button("Find References In Scene").clicked() {
            actions.push(ProjectAction::FindReferencesInScene {
                path: asset.path.clone(),
                name: asset.name.clone(),
            });
            ui.close();
        }
        ui.separator();
        if !is_root && ui.button("Rename").clicked() {
            actions.push(ProjectAction::BeginRename {
                path: asset.path.clone(),
                current_name: asset.name.clone(),
            });
            ui.close();
        }
        if asset.is_folder {
            let lbl = if is_fav {
                "Unpin from Favorites"
            } else {
                "Pin to Favorites"
            };
            if ui.button(lbl).clicked() {
                actions.push(ProjectAction::ToggleFavoriteFolder(asset.path.clone()));
                ui.close();
            }
        }
        if ui.button("Reimport").clicked() {
            actions.push(ProjectAction::Reimport(asset.path.clone()));
            ui.close();
        }
        if ui.button("Reimport All").clicked() {
            actions.push(ProjectAction::RefreshAssets);
            ui.close();
        }
        if !asset.is_folder && ui.button("Duplicate").clicked() {
            actions.push(ProjectAction::Duplicate(asset.path.clone()));
            ui.close();
        }
        if !is_root {
            ui.separator();
            if ui.button("Delete").clicked() {
                actions.push(ProjectAction::Delete(asset.path.clone()));
                ui.close();
            }
        }
    });
}

fn apply_project_action(
    action: ProjectAction,
    ctx: &egui::Context,
    state: &mut EditorState,
    bridge: &EditorBridge,
    rename_state: &mut Option<InlineRenameState>,
) {
    match action {
        ProjectAction::NavigateFolder(folder) => {
            expand_ancestors(&folder, &mut state.project_expanded_folders);
            state.project_expanded_version = state.project_expanded_version.wrapping_add(1);
            state.project_current_folder = folder;
        }
        ProjectAction::ToggleFolderExpand(folder) => {
            if !state.project_expanded_folders.remove(&folder) {
                state.project_expanded_folders.insert(folder);
            }
            state.project_expanded_version = state.project_expanded_version.wrapping_add(1);
        }
        ProjectAction::ExpandAllFolders => {
            for folder in state.project_folder_children.keys() {
                state.project_expanded_folders.insert(folder.clone());
            }
            state.project_expanded_version = state.project_expanded_version.wrapping_add(1);
        }
        ProjectAction::CollapseAllFolders => {
            state.project_expanded_folders.clear();
            state.project_expanded_folders.insert("Assets".to_string());
            state.project_expanded_version = state.project_expanded_version.wrapping_add(1);
        }
        ProjectAction::ToggleFavoriteFolder(folder) => {
            if let Some(pos) = state.project_favorites.iter().position(|f| f == &folder) {
                state.project_favorites.remove(pos);
            } else {
                state.project_favorites.push(folder);
            }
        }
        ProjectAction::SelectAsset { path, sync_folder } => {
            if let Some(folder) = sync_folder {
                state.project_current_folder = folder;
            }
            state.selected_sub_asset = None;
            select_asset_for_inspector(&path, state, bridge);
        }
        ProjectAction::SelectSubAsset(sub) => {
            let parent_path = sub.asset_path.clone();
            state.selected_sub_asset = Some(sub);
            select_asset_for_inspector(&parent_path, state, bridge);
        }
        ProjectAction::ToggleSubAssets(path) => {
            if !state.project_expanded_sub_assets.remove(&path) {
                state.project_expanded_sub_assets.insert(path.clone());
                if !state.project_sub_assets.contains_key(&path)
                    && state.project_sub_assets_in_flight.insert(path.clone())
                {
                    bridge.request_native(NativeGuiRequest::AssetSubAssetsGet { path });
                }
            }
        }
        ProjectAction::FindReferencesInScene { path, name } => {
            bridge.request_native(NativeGuiRequest::FindReferencesInScene {
                target_id: path,
                label: name,
            });
            state.open_tab(EditorTab::Inspector);
        }
        ProjectAction::OpenAsset { asset, from_search } => {
            if asset.is_folder {
                if from_search {
                    state.project_search.clear();
                    state.project_type_filter.clear();
                    state.project_label_filter.clear();
                }
                expand_ancestors(&asset.path, &mut state.project_expanded_folders);
                state.project_expanded_folders.insert(asset.path.clone());
                state.project_expanded_version = state.project_expanded_version.wrapping_add(1);
                state.project_current_folder = asset.path.clone();
                if state.project_layout == ProjectBrowserLayout::OneColumn {
                    select_asset_for_inspector(&asset.path, state, bridge);
                }
            } else {
                select_asset_for_inspector(&asset.path, state, bridge);
                let lower = asset.path.to_ascii_lowercase();
                if lower.ends_with(".unity") {
                    bridge.send_command(
                        NativeGuiCommand::SceneOpen {
                            path: asset.path,
                            mode: "Single".into(),
                        },
                        "Open Scene",
                        RefreshFlags::new(true, true, false),
                    );
                } else if lower.ends_with(".prefab") {
                    crate::app::request_prefab_stage_exit(
                        state,
                        bridge,
                        crate::state::PrefabStageExitAction::OpenPrefab {
                            asset_path: asset.path,
                            opened_from_instance_id: None,
                            mode: 1,
                        },
                    );
                } else if lower.ends_with(".anim") {
                    state.animation_clip_path = asset.path.clone();
                    bridge.request_native(NativeGuiRequest::AnimationClipGet { path: asset.path });
                    state.open_tab(EditorTab::Animation);
                } else if lower.ends_with(".controller") {
                    state.animator_controller_path = asset.path.clone();
                    bridge.request_native(NativeGuiRequest::AnimatorControllerInspect {
                        path: asset.path,
                    });
                    state.open_tab(EditorTab::Animator);
                } else if lower.ends_with(".cs")
                    || lower.ends_with(".shader")
                    || lower.ends_with(".hlsl")
                    || lower.ends_with(".compute")
                {
                    if let Some(full_path) = resolve_project_fs_path(state, &asset.path)
                        && full_path.exists()
                    {
                        open_external_asset_file(&full_path);
                        state.toast(format!("Opening {}...", asset.name));
                    } else {
                        state.open_tab(EditorTab::Inspector);
                    }
                }
            }
        }
        ProjectAction::StartCreate { kind, folder } => {
            if !folder.starts_with("__fav::") {
                state.project_current_folder = folder;
            }
            let default_name = match kind {
                "folder" => "NewFolder",
                "script" => "NewBehaviourScript",
                "shader" => "NewSurfaceShader",
                "unlitshader" => "NewUnlitShader",
                "material" => "NewMaterial",
                "prefab" => "NewPrefab",
                "scene" => "NewScene",
                "animationclip" => "NewAnimation",
                _ => "NewAsset",
            };
            state.project_create_modal = Some((kind.to_string(), default_name.to_string()));
        }
        ProjectAction::BeginRename { path, current_name } => {
            if !is_root_folder(&path) {
                *rename_state = Some(InlineRenameState {
                    source_path: path,
                    draft_name: current_name,
                    focus_requested: false,
                });
            }
        }
        ProjectAction::CommitRename {
            source_path,
            new_name,
        } => {
            *rename_state = None;
            let trimmed = new_name.trim();
            if trimmed.is_empty()
                || trimmed == "."
                || trimmed == ".."
                || trimmed.contains('/')
                || trimmed.contains('\\')
                || is_root_folder(&source_path)
            {
                return;
            }
            let dest_path = match source_path.rsplit_once('/') {
                Some((parent, _)) => format!("{parent}/{trimmed}"),
                None => trimmed.to_string(),
            };
            if dest_path == source_path {
                return;
            }
            if state.selected_asset_path.as_deref() == Some(source_path.as_str()) {
                state.selected_asset_path = Some(dest_path.clone());
            }
            if state.project_current_folder == source_path {
                state.project_current_folder = dest_path.clone();
            }
            state.project_thumbnails.invalidate_path(&source_path);
            state.project_sub_assets.remove(&source_path);
            bridge.send_command(
                NativeGuiCommand::AssetMove {
                    source_path,
                    dest_path,
                },
                "Rename Asset",
                RefreshFlags::new(false, true, true),
            );
            state.toast(format!("Renaming to {trimmed}..."));
        }
        ProjectAction::CancelRename => {
            *rename_state = None;
        }
        ProjectAction::MoveAsset {
            source_path,
            target_folder,
        } => {
            if !can_move_asset_into(&source_path, &target_folder) {
                return;
            }
            let leaf = source_path
                .rsplit('/')
                .next()
                .unwrap_or(&source_path)
                .to_string();
            let dest_path = format!("{target_folder}/{leaf}");
            if state.selected_asset_path.as_deref() == Some(source_path.as_str()) {
                state.selected_asset_path = Some(dest_path.clone());
            }
            if state.project_expanded_folders.insert(target_folder) {
                state.project_expanded_version = state.project_expanded_version.wrapping_add(1);
            }
            state.project_thumbnails.invalidate_path(&source_path);
            state.project_sub_assets.remove(&source_path);
            state.project_sub_assets_in_flight.remove(&source_path);
            bridge.send_command(
                NativeGuiCommand::AssetMove {
                    source_path,
                    dest_path,
                },
                "Move Asset",
                RefreshFlags::new(false, true, true),
            );
            state.toast(format!("Moving {leaf}..."));
        }
        ProjectAction::CopyPath(path) => {
            ctx.copy_text(path.clone());
            state.toast(format!("Copied path: {path}"));
        }
        ProjectAction::RevealInFileManager(path) => {
            if let Some(full_path) = resolve_project_fs_path(state, &path)
                && full_path.exists()
            {
                reveal_asset_in_file_manager(&full_path);
            } else {
                state.toast(format!("Path not found on disk: {path}"));
            }
        }
        ProjectAction::RefreshAssets => {
            state.project_thumbnails.invalidate_all();
            state.project_sub_assets.clear();
            state.project_sub_assets_in_flight.clear();
            bridge.send_command(
                NativeGuiCommand::AssetRefresh,
                "Refresh Assets",
                RefreshFlags::new(false, false, true),
            );
            state.toast("Refreshing AssetDatabase...");
        }
        ProjectAction::ShowInInspector(path) => {
            select_asset_for_inspector(&path, state, bridge);
            state.open_tab(EditorTab::Inspector);
        }
        ProjectAction::Reimport(path) => {
            state.project_thumbnails.invalidate_path(&path);
            state.project_sub_assets.remove(&path);
            state.project_sub_assets_in_flight.remove(&path);
            bridge.send_command(
                NativeGuiCommand::AssetReimport { path },
                "Reimport Asset",
                RefreshFlags::new(false, true, true),
            );
            state.toast("Reimporting asset...");
        }
        ProjectAction::Duplicate(path) => {
            let dest = make_copy_path(&path, &state.assets);
            bridge.send_command(
                NativeGuiCommand::AssetCopy {
                    source_path: path,
                    dest_path: dest,
                },
                "Duplicate Asset",
                RefreshFlags::new(false, false, true),
            );
        }
        ProjectAction::Delete(path) => {
            if is_root_folder(&path) {
                return;
            }
            if state.selected_asset_path.as_deref() == Some(path.as_str()) {
                state.selected_asset_path = None;
                state.selected_sub_asset = None;
            }
            state.project_thumbnails.invalidate_path(&path);
            state.project_sub_assets.remove(&path);
            state.project_expanded_sub_assets.remove(&path);
            bridge.send_command(
                NativeGuiCommand::AssetDelete { path },
                "Delete Asset",
                RefreshFlags::new(false, true, true),
            );
        }
    }
}

fn select_asset_for_inspector(path: &str, state: &mut EditorState, bridge: &EditorBridge) {
    state.selected_asset_path = Some(path.to_string());
    let had_go_selection = !state.selected_ids.is_empty() || state.active_selection_id.is_some();
    state.selected_ids.clear();
    state.active_selection_id = None;
    state.inspector_dirty = true;
    if had_go_selection {
        bridge.send_command(
            NativeGuiCommand::EditorSelectionSet {
                clear: true,
                ids: Vec::new(),
                active_id: None,
            },
            "Select Asset",
            RefreshFlags::new(false, true, false),
        );
    }
}

fn build_one_column_index(
    assets: &[AssetEntry],
    folder_children: &BTreeMap<String, Vec<String>>,
) -> OneColumnTreeIndex {
    let mut subfolders: BTreeMap<String, Vec<String>> = BTreeMap::new();
    for (parent, kids) in folder_children {
        let mut sorted = kids.clone();
        sorted.sort_by(|a, b| {
            let la = a.rsplit('/').next().unwrap_or(a).to_ascii_lowercase();
            let lb = b.rsplit('/').next().unwrap_or(b).to_ascii_lowercase();
            la.cmp(&lb).then_with(|| a.cmp(b))
        });
        subfolders.insert(parent.clone(), sorted);
    }

    let mut files: BTreeMap<String, Vec<AssetEntry>> = BTreeMap::new();
    for asset in assets {
        if asset.is_folder || asset.parent_folder.is_empty() {
            continue;
        }
        files
            .entry(asset.parent_folder.clone())
            .or_default()
            .push(asset.clone());
    }
    for list in files.values_mut() {
        list.sort_by(|a, b| {
            a.name
                .to_ascii_lowercase()
                .cmp(&b.name.to_ascii_lowercase())
                .then_with(|| a.name.cmp(&b.name))
        });
    }

    OneColumnTreeIndex { subfolders, files }
}

fn collect_visible_assets(
    state: &EditorState,
    folder_tree: &BTreeMap<String, Vec<String>>,
) -> Vec<AssetEntry> {
    let mut parsed_query = ParsedSearchQuery::parse(&state.project_search);
    if !state.project_label_filter.is_empty() {
        parsed_query
            .label_tokens
            .push(state.project_label_filter.to_ascii_lowercase());
    }
    let fav_filter = if state.project_layout == ProjectBrowserLayout::TwoColumn {
        match state.project_current_folder.as_str() {
            FAV_MATERIALS => Some("Material"),
            FAV_MODELS => Some("Model"),
            FAV_PREFABS => Some("Prefab"),
            FAV_SCRIPTS => Some("Script"),
            FAV_SCENES => Some("Scene"),
            _ => None,
        }
    } else {
        None
    };
    let dropdown_type = if state.project_type_filter.is_empty() {
        None
    } else {
        Some(state.project_type_filter.as_str())
    };

    let search_bar_active = !parsed_query.is_empty() || dropdown_type.is_some();
    let global_mode = search_bar_active || fav_filter.is_some();

    let mut out: Vec<AssetEntry> = Vec::new();
    let mut seen_paths: HashSet<String> = HashSet::new();

    if global_mode {
        // When browsing a Favorites smart filter with no search bar active, search across all assets;
        // otherwise honor `state.project_search_scope`.
        let effective_scope = if search_bar_active {
            state.project_search_scope
        } else {
            ProjectSearchScope::All
        };
        let cur_scope_prefix = if effective_scope == ProjectSearchScope::CurrentFolder {
            let folder = effective_search_folder(&state.project_current_folder);
            format!("{folder}/")
        } else {
            String::new()
        };

        for asset in &state.assets {
            if is_root_folder(&asset.path) {
                continue;
            }
            if !path_matches_scope(&asset.path, effective_scope, &cur_scope_prefix) {
                continue;
            }
            if !asset_matches_search(asset, &parsed_query, fav_filter, dropdown_type) {
                continue;
            }
            if seen_paths.insert(asset.path.clone()) {
                out.push(asset.clone());
            }
        }

        // Also check inferred subfolders from `folder_tree` so folders not explicitly listed
        // in `state.assets` are still searchable by leaf folder name or `t:Folder`.
        for subfolders in folder_tree.values() {
            for sf in subfolders {
                if seen_paths.contains(sf) || is_root_folder(sf) {
                    continue;
                }
                if !path_matches_scope(sf, effective_scope, &cur_scope_prefix) {
                    continue;
                }
                let entry = synthetic_folder_entry(sf);
                if !asset_matches_search(&entry, &parsed_query, fav_filter, dropdown_type) {
                    continue;
                }
                if seen_paths.insert(entry.path.clone()) {
                    out.push(entry);
                }
            }
        }
    } else {
        let cur = state.project_current_folder.as_str();
        // Include inferred subfolders first so empty or implicit directories are always browsable.
        if let Some(subfolders) = folder_tree.get(cur) {
            for sf in subfolders {
                if seen_paths.insert(sf.clone()) {
                    out.push(synthetic_folder_entry(sf));
                }
            }
        }
        for asset in &state.assets {
            if asset.parent_folder == cur && seen_paths.insert(asset.path.clone()) {
                out.push(asset.clone());
            }
        }
    }

    out.sort_by(|a, b| {
        b.is_folder.cmp(&a.is_folder).then_with(|| {
            a.name
                .to_ascii_lowercase()
                .cmp(&b.name.to_ascii_lowercase())
                .then_with(|| a.path.cmp(&b.path))
        })
    });
    out
}

fn path_matches_scope(path: &str, scope: ProjectSearchScope, current_folder_prefix: &str) -> bool {
    match scope {
        ProjectSearchScope::All => true,
        ProjectSearchScope::Assets => path == "Assets" || path.starts_with("Assets/"),
        ProjectSearchScope::Packages => path == "Packages" || path.starts_with("Packages/"),
        ProjectSearchScope::CurrentFolder => path.starts_with(current_folder_prefix),
    }
}

/// Evaluates Unity 6000.0 Project Browser search rules:
/// - `t:<type>` tokens OR across multiple `t:` tokens (AND with any dropdown/favorite type filter)
/// - Name tokens ALL match ONLY against the leaf `asset.name` (never ancestor folder names in `asset.path`).
fn asset_matches_search(
    asset: &AssetEntry,
    query: &ParsedSearchQuery,
    fav_filter: Option<&str>,
    dropdown_type: Option<&str>,
) -> bool {
    if let Some(fav) = fav_filter
        && !asset_matches_type_token(asset, &fav.to_ascii_lowercase())
    {
        return false;
    }
    if let Some(dt) = dropdown_type
        && !asset_matches_type_token(asset, &dt.to_ascii_lowercase())
    {
        return false;
    }
    if !query.type_tokens.is_empty()
        && !query
            .type_tokens
            .iter()
            .any(|t| asset_matches_type_token(asset, t))
    {
        return false;
    }
    if !query.label_tokens.is_empty()
        && !query.label_tokens.iter().all(|lbl| {
            asset
                .labels
                .iter()
                .any(|al| al.to_ascii_lowercase().contains(lbl.as_str()))
        })
    {
        return false;
    }
    if !query.name_tokens.is_empty() {
        let lower_leaf = asset.name.to_ascii_lowercase();
        for tok in &query.name_tokens {
            if !lower_leaf.contains(tok.as_str()) {
                return false;
            }
        }
    }
    true
}

fn asset_extension_lower(path: &str) -> String {
    let leaf = path.rsplit('/').next().unwrap_or(path);
    match leaf.rsplit_once('.') {
        Some((_, ext)) if !ext.is_empty() => ext.to_ascii_lowercase(),
        _ => String::new(),
    }
}

fn asset_matches_type_token(asset: &AssetEntry, token_lower: &str) -> bool {
    if token_lower == "folder" || token_lower == "defaultasset" {
        return asset.is_folder;
    }
    if asset.is_folder {
        return false;
    }

    let ext = asset_extension_lower(&asset.path);
    let lower_type = asset.asset_type.to_ascii_lowercase();
    let lower_short = asset.short_type.to_ascii_lowercase();

    match token_lower {
        "scene" | "sceneasset" => {
            ext == "unity"
                || lower_type.contains("sceneasset")
                || lower_short == "sceneasset"
                || lower_short == "scene"
        }
        "prefab" => ext == "prefab" || lower_type.contains("prefab") || lower_short == "prefab",
        "material" | "mat" => {
            ext == "mat" || lower_type.contains("material") || lower_short == "material"
        }
        "script" | "monoscript" => {
            ext == "cs"
                || lower_type.contains("monoscript")
                || lower_short == "monoscript"
                || lower_short == "script"
        }
        "texture" | "texture2d" | "sprite" => {
            matches!(
                ext.as_str(),
                "png"
                    | "jpg"
                    | "jpeg"
                    | "tga"
                    | "psd"
                    | "exr"
                    | "bmp"
                    | "tif"
                    | "tiff"
                    | "hdr"
                    | "gif"
                    | "webp"
                    | "dds"
                    | "ktx"
            ) || lower_type.contains("texture")
                || lower_type.contains("sprite")
                || lower_short.contains("texture")
                || lower_short.contains("sprite")
        }
        "audio" | "audioclip" => {
            matches!(
                ext.as_str(),
                "wav" | "ogg" | "mp3" | "aif" | "aiff" | "flac" | "xm" | "mod" | "it" | "s3m"
            ) || lower_type.contains("audioclip")
                || lower_short.contains("audioclip")
                || lower_short == "audio"
        }
        "shader" => {
            matches!(
                ext.as_str(),
                "shader" | "hlsl" | "cginc" | "compute" | "shadergraph" | "shadersubgraph"
            ) || lower_type.contains("shader")
                || lower_short.contains("shader")
        }
        "mesh" | "model" => {
            matches!(
                ext.as_str(),
                "fbx" | "obj" | "glb" | "gltf" | "dae" | "3ds" | "blend" | "mesh"
            ) || lower_type.contains("mesh")
                || lower_type.contains("model")
                || lower_short == "mesh"
                || lower_short == "model"
        }
        "animationclip" => {
            ext == "anim" || lower_type.contains("animationclip") || lower_short == "animationclip"
        }
        "animatorcontroller" | "animator" => {
            ext == "controller"
                || ext == "overridecontroller"
                || lower_type.contains("animatorcontroller")
                || lower_short.contains("animatorcontroller")
        }
        "animation" => {
            ext == "anim"
                || ext == "controller"
                || ext == "overridecontroller"
                || lower_type.contains("animation")
                || lower_type.contains("animator")
        }
        "font" => {
            matches!(ext.as_str(), "ttf" | "otf" | "fnt" | "fontsettings")
                || lower_type.contains("font")
                || lower_short.contains("font")
        }
        "scriptableobject" => {
            ext == "asset"
                || lower_type.contains("scriptableobject")
                || lower_short.contains("scriptableobject")
        }
        other => lower_short == other || lower_short.contains(other) || lower_type.contains(other),
    }
}

fn classify_asset_icon(asset_type: &str, path: &str, is_folder: bool) -> ProjectIconKind {
    if is_folder {
        return ProjectIconKind::Folder;
    }
    let ext = asset_extension_lower(path);
    let lower_type = asset_type.to_ascii_lowercase();

    if ext == "unity" || lower_type.contains("sceneasset") {
        ProjectIconKind::Scene
    } else if ext == "prefab" || lower_type.contains("prefab") {
        ProjectIconKind::Prefab
    } else if ext == "cs" || lower_type.contains("monoscript") {
        ProjectIconKind::Script
    } else if ext == "mat" || lower_type.contains("material") {
        ProjectIconKind::Material
    } else if matches!(
        ext.as_str(),
        "png" | "jpg" | "jpeg" | "tga" | "psd" | "exr" | "bmp" | "tif" | "tiff" | "hdr" | "webp"
    ) || lower_type.contains("texture")
        || lower_type.contains("sprite")
    {
        ProjectIconKind::Texture
    } else if matches!(
        ext.as_str(),
        "wav" | "ogg" | "mp3" | "aif" | "aiff" | "flac"
    ) || lower_type.contains("audioclip")
    {
        ProjectIconKind::Audio
    } else if matches!(
        ext.as_str(),
        "shader" | "hlsl" | "cginc" | "compute" | "shadergraph" | "shadersubgraph"
    ) || lower_type.contains("shader")
    {
        ProjectIconKind::Shader
    } else if matches!(
        ext.as_str(),
        "fbx" | "obj" | "glb" | "gltf" | "dae" | "3ds" | "blend" | "mesh"
    ) || lower_type.contains("mesh")
    {
        ProjectIconKind::Mesh
    } else if ext == "anim" || lower_type.contains("animationclip") {
        ProjectIconKind::Animation
    } else if ext == "controller"
        || ext == "overridecontroller"
        || lower_type.contains("animatorcontroller")
    {
        ProjectIconKind::Animator
    } else if matches!(ext.as_str(), "ttf" | "otf" | "fnt" | "fontsettings")
        || lower_type.contains("font")
    {
        ProjectIconKind::Font
    } else if ext == "asset" || lower_type.contains("scriptableobject") {
        ProjectIconKind::ScriptableObject
    } else {
        ProjectIconKind::Asset
    }
}

/// Paints crisp filled/tinted asset icons directly with `egui::Painter`, cleanly proportioned
/// from 14px list/tree rows up to 96px grid tiles.
fn paint_asset_icon(painter: &egui::Painter, rect: Rect, kind: ProjectIconKind, theme: &Theme) {
    use ProjectIconKind as P;
    use widgets::IconKind as I;
    let (icon, tint) = match kind {
        P::Folder => (
            I::Folder,
            if theme.dark_mode && rect.width() <= 16. {
                Color32::from_rgb(0xab, 0xba, 0xcf)
            } else if theme.dark_mode {
                Color32::from_rgb(0x96, 0xa9, 0xc0)
            } else {
                theme.text_2
            },
        ),
        P::FolderOpen => (
            I::FolderOpen,
            if theme.dark_mode {
                Color32::from_rgb(0x96, 0xa9, 0xc0)
            } else {
                theme.text_2
            },
        ),
        P::Favorites => (I::Star, theme.text_2),
        P::FolderFavorite => (I::Folder, theme.sem_warn),
        P::Prefab => (I::Prefab, theme.sem_prefab),
        P::Scene => (I::Scene, theme.sem_prefab),
        P::Audio => (I::Audio, theme.sem_warn),
        P::Material => (
            I::Material,
            if theme.dark_mode {
                Color32::from_rgb(0xd3, 0xb4, 0x95)
            } else {
                theme.text
            },
        ),
        P::Script => (
            I::Script,
            if theme.dark_mode {
                Color32::from_rgb(0x76, 0xd9, 0xad)
            } else {
                theme.sem_ok
            },
        ),
        P::Mesh => (I::Mesh, theme.sem_y),
        P::Animator => (I::Animator, theme.sem_warn),
        P::Animation => (
            I::Animation,
            if theme.dark_mode {
                Color32::from_rgb(0x9e, 0xb7, 0xfc)
            } else {
                theme.sem_prefab
            },
        ),
        P::Texture => (
            I::Texture,
            if theme.dark_mode {
                Color32::from_rgb(0x83, 0xcc, 0xdd)
            } else {
                theme.sem_ok
            },
        ),
        P::Shader => (I::Shader, theme.text_2),
        P::ScriptableObject => (I::ScriptableObject, theme.sem_ok),
        P::Font => (I::Font, theme.text),
        P::Asset => (I::Asset, theme.text_2),
    };
    widgets::paint_icon(painter, rect, icon, tint);
}

fn display_asset_name(asset: &AssetEntry) -> &str {
    if asset.is_folder {
        return asset.name.as_str();
    }
    asset
        .name
        .rsplit_once('.')
        .map(|(stem, _)| {
            if stem.is_empty() {
                asset.name.as_str()
            } else {
                stem
            }
        })
        .unwrap_or(asset.name.as_str())
}

fn truncate_single_line(
    painter: &egui::Painter,
    text: &str,
    font: FontId,
    max_width: f32,
) -> String {
    if max_width <= 8.0 {
        return String::new();
    }
    let full = painter.layout_no_wrap(text.to_string(), font.clone(), Color32::WHITE);
    if full.size().x <= max_width {
        return text.to_string();
    }
    let ellipsis = "...";
    let mut lo = 0usize;
    let chars: Vec<char> = text.chars().collect();
    let mut hi = chars.len();
    while lo < hi {
        let mid = (lo + hi).div_ceil(2);
        let mut candidate: String = chars[..mid].iter().collect();
        candidate.push_str(ellipsis);
        let g = painter.layout_no_wrap(candidate, font.clone(), Color32::WHITE);
        if g.size().x <= max_width {
            lo = mid;
        } else {
            hi = mid - 1;
        }
    }
    let mut out: String = chars[..lo].iter().collect();
    out.push_str(ellipsis);
    out
}

fn paint_asset_drag_ghost(
    ctx: &egui::Context,
    theme: &Theme,
    pos: Pos2,
    label: &str,
    icon: ProjectIconKind,
) {
    let painter = ctx.layer_painter(egui::LayerId::new(
        egui::Order::Tooltip,
        egui::Id::NULL.with("project_asset_drag_ghost"),
    ));
    let galley = painter.layout_no_wrap(label.to_string(), FontId::proportional(11.0), theme.text);
    let size = vec2(galley.size().x + 30.0, 22.0);
    let rect = Rect::from_min_size(pos + vec2(12.0, 10.0), size);
    painter.rect(
        rect,
        CornerRadius::same(4),
        theme.elevated,
        Stroke::new(1.0, theme.sem_prefab),
        egui::StrokeKind::Inside,
    );
    paint_asset_icon(
        &painter,
        Rect::from_center_size(pos2(rect.left() + 12.0, rect.center().y), vec2(14.0, 14.0)),
        icon,
        theme,
    );
    painter.galley(
        pos2(rect.left() + 23.0, rect.center().y - galley.size().y * 0.5),
        galley,
        theme.text,
    );
}

fn project_roots(
    folder_children: &BTreeMap<String, Vec<String>>,
    assets: &[AssetEntry],
) -> Vec<&'static str> {
    if folder_children.contains_key("Packages")
        || assets.iter().any(|a| a.path.starts_with("Packages/"))
    {
        vec!["Assets", "Packages"]
    } else {
        vec!["Assets"]
    }
}

fn synthetic_folder_entry(path: &str) -> AssetEntry {
    let name = path.rsplit('/').next().unwrap_or(path).to_string();
    let parent_folder = path
        .rsplit_once('/')
        .map(|(p, _)| p.to_string())
        .unwrap_or_default();
    AssetEntry {
        path: path.to_string(),
        name,
        guid: String::new(),
        asset_type: "UnityEditor.DefaultAsset".into(),
        short_type: "Folder".into(),
        is_folder: true,
        has_sub_assets: false,
        parent_folder,
        labels: Vec::new(),
    }
}

fn is_root_folder(path: &str) -> bool {
    path == "Assets" || path == "Packages"
}

fn can_move_asset_into(source_path: &str, target_folder: &str) -> bool {
    if is_root_folder(source_path) || target_folder.is_empty() || source_path == target_folder {
        return false;
    }
    let current_parent = source_path.rsplit_once('/').map(|(p, _)| p).unwrap_or("");
    if current_parent == target_folder {
        return false;
    }
    if target_folder.len() > source_path.len()
        && target_folder.starts_with(source_path)
        && target_folder.as_bytes()[source_path.len()] == b'/'
    {
        return false;
    }
    true
}

fn effective_writable_folder(current: &str) -> String {
    if current.starts_with("Assets") {
        current.to_string()
    } else {
        "Assets".to_string()
    }
}

fn effective_search_folder(current: &str) -> &str {
    if current.starts_with("__fav::") || current.is_empty() {
        "Assets"
    } else {
        current
    }
}

fn favorite_display_name(folder: &str) -> &str {
    match folder {
        FAV_MATERIALS => "All Materials",
        FAV_MODELS => "All Models",
        FAV_PREFABS => "All Prefabs",
        FAV_SCRIPTS => "All Scripts",
        FAV_SCENES => "All Scenes",
        other => other,
    }
}

fn expand_ancestors(path: &str, expanded: &mut HashSet<String>) {
    if path.starts_with("__fav::") {
        return;
    }
    let mut cur = path;
    while let Some((parent, _)) = cur.rsplit_once('/') {
        expanded.insert(parent.to_string());
        cur = parent;
    }
}

fn resolve_project_fs_path(state: &EditorState, asset_path: &str) -> Option<PathBuf> {
    if state.status.project_path.is_empty() || asset_path.starts_with("__fav::") {
        return None;
    }
    Some(PathBuf::from(&state.status.project_path).join(asset_path))
}

fn reveal_menu_label() -> &'static str {
    #[cfg(target_os = "macos")]
    {
        "Reveal in Finder"
    }
    #[cfg(target_os = "windows")]
    {
        "Show in Explorer"
    }
    #[cfg(not(any(target_os = "macos", target_os = "windows")))]
    {
        "Reveal in File Manager"
    }
}

fn reveal_asset_in_file_manager(full_path: &Path) {
    #[cfg(target_os = "macos")]
    {
        let _ = std::process::Command::new("open")
            .arg("-R")
            .arg(full_path)
            .spawn();
    }
    #[cfg(target_os = "linux")]
    {
        let target = if full_path.is_dir() {
            full_path
        } else {
            full_path.parent().unwrap_or(full_path)
        };
        let _ = std::process::Command::new("xdg-open").arg(target).spawn();
    }
    #[cfg(target_os = "windows")]
    {
        let _ = std::process::Command::new("explorer")
            .arg(format!("/select,{}", full_path.display()))
            .spawn();
    }
}

fn open_external_asset_file(full_path: &Path) {
    #[cfg(target_os = "macos")]
    {
        let _ = std::process::Command::new("open").arg(full_path).spawn();
    }
    #[cfg(target_os = "linux")]
    {
        let _ = std::process::Command::new("xdg-open")
            .arg(full_path)
            .spawn();
    }
    #[cfg(target_os = "windows")]
    {
        let _ = std::process::Command::new("cmd")
            .args(["/C", "start", ""])
            .arg(full_path)
            .spawn();
    }
}

fn make_copy_path(source: &str, existing: &[AssetEntry]) -> String {
    let existing_set: HashSet<&str> = existing.iter().map(|a| a.path.as_str()).collect();
    let (dir, filename) = source
        .rsplit_once('/')
        .map(|(d, f)| (d, f))
        .unwrap_or(("Assets", source));
    let (stem, ext) = filename
        .rsplit_once('.')
        .map(|(s, e)| (s, Some(e)))
        .unwrap_or((filename, None));

    for idx in 1..1000 {
        let candidate = match ext {
            Some(e) => format!("{dir}/{stem} {idx}.{e}"),
            None => format!("{dir}/{stem} {idx}"),
        };
        if !existing_set.contains(candidate.as_str()) {
            return candidate;
        }
    }
    format!("{source}.copy")
}

/// Returns whether Project Browser arrow-key / Enter navigation is permitted on this frame
/// (suppressed during inline rename, active modals, or Play Mode when Game View owns input).
fn project_arrow_nav_allowed(state: &EditorState, renaming: bool) -> bool {
    let modal_open = state.project_create_modal.is_some()
        || state.quick_search_open
        || state.add_component_open
        || state.object_picker.is_some()
        || state.pending_children_confirm.is_some()
        || state.pending_prefab_stage_exit.is_some()
        || state.save_scene_as_modal.is_some()
        || state.open_scene_modal_open
        || state.save_layout_modal.is_some();
    let game_owns_input = state.status.is_playing && state.game_viewport_focused;
    !renaming && !modal_open && !game_owns_input
}

#[allow(clippy::too_many_arguments)]
fn try_navigate_project_content_arrows(
    ui: &Ui,
    panel_rect: Rect,
    state: &EditorState,
    renaming: bool,
    display_items: &ProjectDisplayList<'_>,
    cols: usize,
    sel_path: Option<&str>,
    sel_sub_id: Option<i32>,
    search_active: bool,
) -> Option<ProjectAction> {
    let content_hovered = ui
        .input(|i| i.pointer.hover_pos())
        .is_some_and(|p| panel_rect.contains(p));
    if !content_hovered
        || !project_arrow_nav_allowed(state, renaming)
        || ui.ctx().egui_wants_keyboard_input()
    {
        return None;
    }
    let (down, up, right, left, enter, blocked_mod) = ui.input(|i| {
        (
            i.key_pressed(Key::ArrowDown),
            i.key_pressed(Key::ArrowUp),
            i.key_pressed(Key::ArrowRight),
            i.key_pressed(Key::ArrowLeft),
            i.key_pressed(Key::Enter),
            i.modifiers.command || i.modifiers.ctrl || i.modifiers.alt,
        )
    });
    if blocked_mod || !(down || up || right || left || enter) {
        return None;
    }
    navigate_project_items_arrow(
        display_items,
        cols,
        sel_path,
        sel_sub_id,
        &state.project_expanded_sub_assets,
        search_active,
        down,
        up,
        right,
        left,
        enter,
    )
}

/// Flattens visible sidebar folders in tree order for arrow-key navigation.
fn collect_visible_sidebar_folders(
    folder: &str,
    folder_children: &BTreeMap<String, Vec<String>>,
    expanded: &HashSet<String>,
    out: &mut Vec<(String, bool, bool)>,
) {
    let children = folder_children
        .get(folder)
        .map(Vec::as_slice)
        .unwrap_or(&[]);
    let has_children = !children.is_empty();
    let is_expanded = expanded.contains(folder);
    out.push((folder.to_string(), has_children, is_expanded));
    if has_children && is_expanded {
        for child in children {
            collect_visible_sidebar_folders(child, folder_children, expanded, out);
        }
    }
}

/// Unity 6000.0 Project Browser Two-Column sidebar folder arrow-key navigation:
/// `Up`/`Down` moves between visible folders; `Right` expands collapsed folders or enters first
/// child; `Left` collapses expanded folders or jumps to parent folder.
#[allow(clippy::too_many_arguments)]
fn navigate_project_sidebar_arrow(
    folder_children: &BTreeMap<String, Vec<String>>,
    assets: &[AssetEntry],
    expanded: &HashSet<String>,
    current_folder: &str,
    down: bool,
    up: bool,
    right: bool,
    left: bool,
) -> Option<ProjectAction> {
    let roots = project_roots(folder_children, assets);
    let mut flat = Vec::with_capacity(folder_children.len().max(4));
    for root in roots {
        collect_visible_sidebar_folders(root, folder_children, expanded, &mut flat);
    }
    if flat.is_empty() {
        return None;
    }
    let Some(cur_idx) = flat.iter().position(|(p, _, _)| p == current_folder) else {
        return Some(ProjectAction::NavigateFolder(flat[0].0.clone()));
    };
    if down {
        let next = (cur_idx + 1).min(flat.len() - 1);
        return Some(ProjectAction::NavigateFolder(flat[next].0.clone()));
    }
    if up {
        let prev = cur_idx.saturating_sub(1);
        return Some(ProjectAction::NavigateFolder(flat[prev].0.clone()));
    }
    let (cur_path, has_children, is_expanded) = &flat[cur_idx];
    if right {
        if *has_children && !*is_expanded {
            return Some(ProjectAction::ToggleFolderExpand(cur_path.clone()));
        }
        if *has_children && *is_expanded && cur_idx + 1 < flat.len() {
            return Some(ProjectAction::NavigateFolder(flat[cur_idx + 1].0.clone()));
        }
    } else if left {
        if *has_children && *is_expanded {
            return Some(ProjectAction::ToggleFolderExpand(cur_path.clone()));
        }
        if let Some((parent, _)) = cur_path.rsplit_once('/') {
            return Some(ProjectAction::NavigateFolder(parent.to_string()));
        }
    }
    None
}

/// Unity 6000.0 Project Browser One-Column tree arrow-key navigation (`Up`/`Down`/`Left`/`Right`/`Enter`).
fn navigate_project_one_col_arrow(
    rows: &[OneColFlatRow],
    selected_path: Option<&str>,
    down: bool,
    up: bool,
    right: bool,
    left: bool,
    enter: bool,
) -> Option<ProjectAction> {
    if rows.is_empty() {
        return None;
    }
    fn row_path(r: &OneColFlatRow) -> &str {
        match r {
            OneColFlatRow::Folder { path, .. } => path.as_str(),
            OneColFlatRow::File { entry, .. } => entry.path.as_str(),
        }
    }
    let select_row = |r: &OneColFlatRow| -> ProjectAction {
        match r {
            OneColFlatRow::Folder { path, .. } => ProjectAction::SelectAsset {
                path: path.clone(),
                sync_folder: Some(path.clone()),
            },
            OneColFlatRow::File { entry, .. } => ProjectAction::SelectAsset {
                path: entry.path.clone(),
                sync_folder: Some(entry.parent_folder.clone()),
            },
        }
    };

    let Some(cur_path) = selected_path else {
        return Some(select_row(&rows[0]));
    };
    let Some(cur_idx) = rows.iter().position(|r| row_path(r) == cur_path) else {
        return Some(select_row(&rows[0]));
    };

    if down {
        let next = (cur_idx + 1).min(rows.len() - 1);
        return Some(select_row(&rows[next]));
    }
    if up {
        let prev = cur_idx.saturating_sub(1);
        return Some(select_row(&rows[prev]));
    }

    match &rows[cur_idx] {
        OneColFlatRow::Folder {
            path,
            has_children,
            is_expanded,
            ..
        } => {
            if right {
                if *has_children && !*is_expanded {
                    return Some(ProjectAction::ToggleFolderExpand(path.clone()));
                }
                if *has_children && *is_expanded && cur_idx + 1 < rows.len() {
                    return Some(select_row(&rows[cur_idx + 1]));
                }
            } else if left {
                if *has_children && *is_expanded {
                    return Some(ProjectAction::ToggleFolderExpand(path.clone()));
                }
                if let Some((parent, _)) = path.rsplit_once('/') {
                    return Some(ProjectAction::SelectAsset {
                        path: parent.to_string(),
                        sync_folder: Some(parent.to_string()),
                    });
                }
            } else if enter && *has_children {
                return Some(ProjectAction::ToggleFolderExpand(path.clone()));
            }
        }
        OneColFlatRow::File { entry, .. } => {
            if left && !entry.parent_folder.is_empty() {
                return Some(ProjectAction::SelectAsset {
                    path: entry.parent_folder.clone(),
                    sync_folder: Some(entry.parent_folder.clone()),
                });
            }
            if enter {
                return Some(ProjectAction::OpenAsset {
                    asset: entry.clone(),
                    from_search: false,
                });
            }
        }
    }
    None
}

/// Unity 6000.0 Project Browser Two-Column content pane arrow-key navigation (both list mode
/// `cols == 1` and dense icon grid `cols > 1`, including sub-asset expand/collapse on `Right`/`Left`).
#[allow(clippy::too_many_arguments)]
fn navigate_project_items_arrow(
    items: &ProjectDisplayList<'_>,
    cols: usize,
    selected_path: Option<&str>,
    selected_sub_id: Option<i32>,
    expanded_sub_assets: &HashSet<String>,
    search_active: bool,
    down: bool,
    up: bool,
    right: bool,
    left: bool,
    enter: bool,
) -> Option<ProjectAction> {
    let len = items.len();
    if len == 0 {
        return None;
    }
    let cols = cols.max(1);
    let select_item = |item: ProjectDisplayItem<'_>| -> ProjectAction {
        match item {
            ProjectDisplayItem::Main(asset) => ProjectAction::SelectAsset {
                path: asset.path.clone(),
                sync_folder: None,
            },
            ProjectDisplayItem::SubAsset(sub) => ProjectAction::SelectSubAsset(sub.clone()),
        }
    };

    let cur_idx = (0..len).position(|i| match items.get(i) {
        ProjectDisplayItem::Main(asset) => {
            selected_sub_id.is_none() && selected_path == Some(asset.path.as_str())
        }
        ProjectDisplayItem::SubAsset(sub) => {
            selected_sub_id == Some(sub.instance_id)
                && selected_path == Some(sub.asset_path.as_str())
        }
    });

    let Some(idx) = cur_idx else {
        return Some(select_item(items.get(0)));
    };

    if enter {
        if let ProjectDisplayItem::Main(asset) = items.get(idx) {
            return Some(ProjectAction::OpenAsset {
                asset: asset.clone(),
                from_search: search_active,
            });
        }
        return None;
    }

    if cols == 1 {
        if down {
            return Some(select_item(items.get((idx + 1).min(len - 1))));
        }
        if up {
            return Some(select_item(items.get(idx.saturating_sub(1))));
        }
        if right {
            if let ProjectDisplayItem::Main(asset) = items.get(idx)
                && asset.has_sub_assets
                && !expanded_sub_assets.contains(&asset.path)
            {
                return Some(ProjectAction::ToggleSubAssets(asset.path.clone()));
            }
            if idx + 1 < len {
                return Some(select_item(items.get(idx + 1)));
            }
        } else if left {
            match items.get(idx) {
                ProjectDisplayItem::Main(asset)
                    if asset.has_sub_assets && expanded_sub_assets.contains(&asset.path) =>
                {
                    return Some(ProjectAction::ToggleSubAssets(asset.path.clone()));
                }
                ProjectDisplayItem::SubAsset(sub) => {
                    return Some(ProjectAction::SelectAsset {
                        path: sub.asset_path.clone(),
                        sync_folder: None,
                    });
                }
                _ => {}
            }
        }
    } else {
        let next = if right {
            (idx + 1).min(len - 1)
        } else if left {
            idx.saturating_sub(1)
        } else if down {
            (idx + cols).min(len - 1)
        } else if up {
            idx.saturating_sub(cols)
        } else {
            return None;
        };
        return Some(select_item(items.get(next)));
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::theme::ThemePreset;

    fn make_entry(path: &str, asset_type: &str, is_folder: bool) -> AssetEntry {
        let name = path.rsplit('/').next().unwrap_or(path).to_string();
        let parent_folder = path
            .rsplit_once('/')
            .map(|(p, _)| p.to_string())
            .unwrap_or_default();
        let short_type = if is_folder {
            "Folder".into()
        } else {
            asset_type.rsplit('.').next().unwrap_or(asset_type).into()
        };
        AssetEntry {
            path: path.to_string(),
            name,
            guid: String::new(),
            asset_type: asset_type.to_string(),
            short_type,
            is_folder,
            has_sub_assets: false,
            parent_folder,
            labels: Vec::new(),
        }
    }

    fn build_folder_tree(assets: &[AssetEntry]) -> BTreeMap<String, Vec<String>> {
        let mut children: BTreeMap<String, std::collections::BTreeSet<String>> = BTreeMap::new();
        children.entry("Assets".into()).or_default();
        for a in assets {
            let folder = if a.is_folder {
                a.path.as_str()
            } else {
                a.parent_folder.as_str()
            };
            if folder.is_empty() {
                continue;
            }
            let mut cur = folder;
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

    #[test]
    fn project_navigation_preserves_paths_and_aligns_root_children() {
        assert_eq!(
            breadcrumb_parents("Assets/Art/Тест/Art").collect::<Vec<_>>(),
            [
                ("Assets", "Assets"),
                ("Art", "Assets/Art"),
                ("Тест", "Assets/Art/Тест"),
                ("Art", "Assets/Art/Тест/Art")
            ]
        );
        assert_eq!(breadcrumb_parents("").count(), 0);
        assert_eq!(sidebar_indent(0), sidebar_indent(1));
        assert_eq!(sidebar_indent(2) - sidebar_indent(1), 12.);
    }

    #[test]
    fn search_does_not_slice_through_unicode_names() {
        let query = ParsedSearchQuery::parse("雪 xя 🎥 T:Camera L:Props");
        assert_eq!(query.name_tokens, ["雪", "xя", "🎥"]);
        assert_eq!(query.type_tokens, ["camera"]);
        assert_eq!(query.label_tokens, ["props"]);
    }

    #[test]
    fn search_matches_only_leaf_name_not_ancestor_folders() {
        let mut state = EditorState::new(ThemePreset::Noir);
        state.assets = vec![
            make_entry(
                "Assets/ExampleGame/Animation",
                "UnityEditor.DefaultAsset",
                true,
            ),
            make_entry("Assets/ExampleGame/Art", "UnityEditor.DefaultAsset", true),
            make_entry(
                "Assets/ExampleGame/Audio/Footstep.wav",
                "UnityEngine.AudioClip",
                false,
            ),
            make_entry(
                "Assets/ExampleGame/Scripts/GameEnding.cs",
                "UnityEditor.MonoScript",
                false,
            ),
            make_entry(
                "Assets/ExampleGame/Scenes/DemoScene.unity",
                "UnityEditor.SceneAsset",
                false,
            ),
        ];
        let tree = build_folder_tree(&state.assets);
        state.project_search = "Game".into();

        let results = collect_visible_assets(&state, &tree);
        let paths: Vec<&str> = results.iter().map(|a| a.path.as_str()).collect();
        assert_eq!(
            paths,
            vec![
                "Assets/ExampleGame",
                "Assets/ExampleGame/Scripts/GameEnding.cs"
            ]
        );
    }

    #[test]
    fn search_supports_type_tokens_and_combined_filters() {
        let mut state = EditorState::new(ThemePreset::Noir);
        state.assets = vec![
            make_entry(
                "Assets/Demo/DemoScene.unity",
                "UnityEditor.SceneAsset",
                false,
            ),
            make_entry(
                "Assets/Demo/MainScene.unity",
                "UnityEditor.SceneAsset",
                false,
            ),
            make_entry(
                "Assets/Demo/DemoHero.prefab",
                "UnityEngine.GameObject",
                false,
            ),
            make_entry("Assets/Demo/DemoMat.mat", "UnityEngine.Material", false),
            make_entry("Assets/Demo/DemoScript.cs", "UnityEditor.MonoScript", false),
            make_entry("Assets/Demo/DemoTex.png", "UnityEngine.Texture2D", false),
            make_entry("Assets/Demo/DemoShader.shader", "UnityEngine.Shader", false),
            make_entry("Assets/Demo/DemoClip.wav", "UnityEngine.AudioClip", false),
            make_entry("Assets/Demo/DemoModel.fbx", "UnityEngine.Mesh", false),
            make_entry(
                "Assets/Demo/DemoAnim.anim",
                "UnityEngine.AnimationClip",
                false,
            ),
            make_entry(
                "Assets/Demo/DemoCtrl.controller",
                "UnityEditor.Animations.AnimatorController",
                false,
            ),
            make_entry("Assets/Demo/DemoFont.ttf", "UnityEngine.Font", false),
            make_entry(
                "Assets/Demo/DemoData.asset",
                "UnityEngine.ScriptableObject",
                false,
            ),
        ];
        let tree = build_folder_tree(&state.assets);

        // Combined type + name token
        state.project_search = "t:Scene Demo".into();
        let res = collect_visible_assets(&state, &tree);
        assert_eq!(res.len(), 1);
        assert_eq!(res[0].path, "Assets/Demo/DemoScene.unity");

        // Multiple t: tokens OR together, AND with leaf name token
        state.project_search = "t:Scene t:Prefab Demo".into();
        let res = collect_visible_assets(&state, &tree);
        let paths: Vec<&str> = res.iter().map(|a| a.path.as_str()).collect();
        assert_eq!(
            paths,
            vec!["Assets/Demo/DemoHero.prefab", "Assets/Demo/DemoScene.unity"]
        );

        // t:Folder finds folders only
        state.project_search = "t:Folder".into();
        let res = collect_visible_assets(&state, &tree);
        assert_eq!(res.len(), 1);
        assert_eq!(res[0].path, "Assets/Demo");

        // All documented aliases match accurately
        for (query, expected) in [
            ("t:MonoScript", "Assets/Demo/DemoScript.cs"),
            ("t:Texture2D", "Assets/Demo/DemoTex.png"),
            ("t:Sprite", "Assets/Demo/DemoTex.png"),
            ("t:AudioClip", "Assets/Demo/DemoClip.wav"),
            ("t:Shader", "Assets/Demo/DemoShader.shader"),
            ("t:Model", "Assets/Demo/DemoModel.fbx"),
            ("t:AnimationClip", "Assets/Demo/DemoAnim.anim"),
            ("t:AnimatorController", "Assets/Demo/DemoCtrl.controller"),
            ("t:Font", "Assets/Demo/DemoFont.ttf"),
            ("t:ScriptableObject", "Assets/Demo/DemoData.asset"),
        ] {
            state.project_search = query.into();
            let res = collect_visible_assets(&state, &tree);
            assert_eq!(res.len(), 1, "query {query}");
            assert_eq!(res[0].path, expected, "query {query}");
        }
    }

    #[test]
    fn search_respects_all_four_scopes() {
        let mut state = EditorState::new(ThemePreset::Noir);
        state.assets = vec![
            make_entry("Assets/SubA/Hero.prefab", "UnityEngine.GameObject", false),
            make_entry(
                "Assets/SubB/HeroAlt.prefab",
                "UnityEngine.GameObject",
                false,
            ),
            make_entry(
                "Packages/com.foo/HeroPkg.prefab",
                "UnityEngine.GameObject",
                false,
            ),
        ];
        let tree = build_folder_tree(&state.assets);
        state.project_current_folder = "Assets/SubA".into();
        state.project_search = "Hero".into();

        state.project_search_scope = ProjectSearchScope::All;
        assert_eq!(collect_visible_assets(&state, &tree).len(), 3);

        state.project_search_scope = ProjectSearchScope::Assets;
        assert_eq!(collect_visible_assets(&state, &tree).len(), 2);

        state.project_search_scope = ProjectSearchScope::Packages;
        let pkg = collect_visible_assets(&state, &tree);
        assert_eq!(pkg.len(), 1);
        assert_eq!(pkg[0].path, "Packages/com.foo/HeroPkg.prefab");

        state.project_search_scope = ProjectSearchScope::CurrentFolder;
        let cur = collect_visible_assets(&state, &tree);
        assert_eq!(cur.len(), 1);
        assert_eq!(cur[0].path, "Assets/SubA/Hero.prefab");
    }

    #[test]
    fn large_project_one_column_cache_avoids_rebuilds_and_lookup_is_indexed() {
        let mut state = EditorState::new(crate::theme::ThemePreset::Noir);
        let mut assets = Vec::with_capacity(2500);
        for d in 0..25 {
            let folder = format!("Assets/Zone_{d:02}");
            assets.push(make_entry(&folder, "DefaultAsset", true));
            for f in 0..99 {
                assets.push(make_entry(
                    &format!("{folder}/Asset_{f:03}.prefab"),
                    "UnityEngine.GameObject",
                    false,
                ));
            }
        }
        state.assets = assets;
        state.rebuild_asset_index();
        state.project_folder_children = build_folder_tree(&state.assets);
        state.assets_cache_version = 1;
        state.project_expanded_folders.insert("Assets".into());
        for d in 0..25 {
            state
                .project_expanded_folders
                .insert(format!("Assets/Zone_{d:02}"));
        }
        state.project_expanded_version = 1;

        let index = build_one_column_index(&state.assets, &state.project_folder_children);
        for _ in 0..5 {
            state.project_one_col_cache.ensure_fresh(
                &index,
                &state.project_folder_children,
                &state.assets,
                state.assets_cache_version,
                &state.project_expanded_folders,
                state.project_expanded_version,
            );
        }
        // Assets root + 25 zone folders + 25*99 files = 2501 rows, rebuilt once.
        assert_eq!(state.project_one_col_cache.rebuild_count, 1);
        assert_eq!(state.project_one_col_cache.rows.len(), 2501);

        // Collapsing one folder bumps expanded_version and shrinks visible row count cleanly.
        state.project_expanded_folders.remove("Assets/Zone_00");
        state.project_expanded_version += 1;
        state.project_one_col_cache.ensure_fresh(
            &index,
            &state.project_folder_children,
            &state.assets,
            state.assets_cache_version,
            &state.project_expanded_folders,
            state.project_expanded_version,
        );
        assert_eq!(state.project_one_col_cache.rebuild_count, 2);
        assert_eq!(state.project_one_col_cache.rows.len(), 2501 - 99);

        // O(1) indexed asset lookup matches exact asset entry.
        let found = state
            .find_asset_by_path("Assets/Zone_24/Asset_098.prefab")
            .expect("indexed lookup");
        assert_eq!(found.name, "Asset_098.prefab");
        assert!(
            state
                .find_asset_by_path("Assets/DoesNotExist.mat")
                .is_none()
        );
    }

    #[test]
    fn sub_asset_expansion_inlines_children_and_drag_drop_payload_matches_object_fields() {
        let mut sheet = make_entry(
            "Assets/Sprites/HeroSheet.png",
            "UnityEngine.Texture2D",
            false,
        );
        sheet.has_sub_assets = true;
        let mat = make_entry("Assets/Materials/Body.mat", "UnityEngine.Material", false);
        let entries = vec![sheet, mat];

        let mut expanded = HashSet::new();
        let mut sub_map = std::collections::HashMap::new();
        let sprite_a = SubAssetEntry {
            name: "Hero_Idle_0".into(),
            type_name: "UnityEngine.Sprite".into(),
            short_type: "Sprite".into(),
            instance_id: 101,
            local_file_id: 21300000,
            object_id: "obj:1:101".into(),
            asset_path: "Assets/Sprites/HeroSheet.png".into(),
        };
        let sprite_b = SubAssetEntry {
            name: "Hero_Idle_1".into(),
            type_name: "UnityEngine.Sprite".into(),
            short_type: "Sprite".into(),
            instance_id: 102,
            local_file_id: 21300002,
            object_id: "obj:1:102".into(),
            asset_path: "Assets/Sprites/HeroSheet.png".into(),
        };
        sub_map.insert(
            "Assets/Sprites/HeroSheet.png".to_string(),
            vec![sprite_a.clone(), sprite_b],
        );

        // Collapsed: only the 2 main assets appear.
        let collapsed = build_project_display_items(&entries, &expanded, &sub_map);
        assert_eq!(collapsed.len(), 2);

        // Expanded: HeroSheet.png is followed immediately by its 2 Sprite sub-assets, then Body.mat.
        expanded.insert("Assets/Sprites/HeroSheet.png".to_string());
        let expanded_items = build_project_display_items(&entries, &expanded, &sub_map);
        assert_eq!(expanded_items.len(), 4);
        assert!(
            matches!(expanded_items[0], ProjectDisplayItem::Main(e) if e.name == "HeroSheet.png")
        );
        assert!(
            matches!(expanded_items[1], ProjectDisplayItem::SubAsset(s) if s.name == "Hero_Idle_0")
        );
        assert!(
            matches!(expanded_items[2], ProjectDisplayItem::SubAsset(s) if s.name == "Hero_Idle_1")
        );
        assert!(matches!(expanded_items[3], ProjectDisplayItem::Main(e) if e.name == "Body.mat"));

        // Sub-asset drag payload matches Sprite ObjectFields and rejects mismatched types.
        let payload = crate::panels::property_drawers::InspectorDragPayload::ProjectSubAsset {
            object_id: sprite_a.object_id.clone(),
            path: sprite_a.asset_path.clone(),
            name: sprite_a.name.clone(),
            asset_type: sprite_a.type_name.clone(),
            short_type: sprite_a.short_type.clone(),
        };
        assert!(
            crate::panels::property_drawers::is_drag_compatible_with_object_field(
                &payload, "Sprite"
            )
        );
        assert!(
            crate::panels::property_drawers::is_drag_compatible_with_object_field(
                &payload, "Object"
            )
        );
        assert!(
            !crate::panels::property_drawers::is_drag_compatible_with_object_field(
                &payload, "Material"
            )
        );
    }

    #[test]
    fn project_browser_arrow_navigation_supports_one_col_sidebar_and_grid() {
        // 1. One-Column tree: Up/Down/Right expand/Left collapse/parent jump
        let rows = vec![
            OneColFlatRow::Folder {
                path: "Assets".into(),
                depth: 0,
                has_children: true,
                is_expanded: true,
            },
            OneColFlatRow::Folder {
                path: "Assets/Scripts".into(),
                depth: 1,
                has_children: true,
                is_expanded: false,
            },
            OneColFlatRow::File {
                entry: make_entry("Assets/Main.unity", "UnityEditor.SceneAsset", false),
                depth: 1,
            },
        ];
        // Down from Assets -> selects Assets/Scripts
        assert!(matches!(
            navigate_project_one_col_arrow(&rows, Some("Assets"), true, false, false, false, false),
            Some(ProjectAction::SelectAsset { ref path, .. }) if path == "Assets/Scripts"
        ));
        // Right on collapsed Assets/Scripts -> expands it
        assert!(matches!(
            navigate_project_one_col_arrow(
                &rows,
                Some("Assets/Scripts"),
                false,
                false,
                true,
                false,
                false
            ),
            Some(ProjectAction::ToggleFolderExpand(ref p)) if p == "Assets/Scripts"
        ));
        // Left on Assets/Main.unity -> selects parent Assets
        assert!(matches!(
            navigate_project_one_col_arrow(
                &rows,
                Some("Assets/Main.unity"),
                false,
                false,
                false,
                true,
                false
            ),
            Some(ProjectAction::SelectAsset { ref path, .. }) if path == "Assets"
        ));
        // Left on expanded Assets -> collapses it
        assert!(matches!(
            navigate_project_one_col_arrow(&rows, Some("Assets"), false, false, false, true, false),
            Some(ProjectAction::ToggleFolderExpand(ref p)) if p == "Assets"
        ));

        // 2. Two-Column grid navigation (3 columns, 5 items)
        let entries = vec![
            make_entry("Assets/A.mat", "UnityEngine.Material", false),
            make_entry("Assets/B.mat", "UnityEngine.Material", false),
            make_entry("Assets/C.mat", "UnityEngine.Material", false),
            make_entry("Assets/D.mat", "UnityEngine.Material", false),
            make_entry("Assets/E.mat", "UnityEngine.Material", false),
        ];
        let expanded = HashSet::new();
        let subs = std::collections::HashMap::new();
        let list = ProjectDisplayList::from_entries(&entries, &expanded, &subs);
        // Right from A -> B
        assert!(matches!(
            navigate_project_items_arrow(
                &list,
                3,
                Some("Assets/A.mat"),
                None,
                &expanded,
                false,
                false,
                false,
                true,
                false,
                false
            ),
            Some(ProjectAction::SelectAsset { ref path, .. }) if path == "Assets/B.mat"
        ));
        // Down from B (idx 1) with 3 cols -> E (idx 4)
        assert!(matches!(
            navigate_project_items_arrow(
                &list,
                3,
                Some("Assets/B.mat"),
                None,
                &expanded,
                false,
                true,
                false,
                false,
                false,
                false
            ),
            Some(ProjectAction::SelectAsset { ref path, .. }) if path == "Assets/E.mat"
        ));
        // Up from E (idx 4) with 3 cols -> B (idx 1)
        assert!(matches!(
            navigate_project_items_arrow(
                &list,
                3,
                Some("Assets/E.mat"),
                None,
                &expanded,
                false,
                false,
                true,
                false,
                false,
                false
            ),
            Some(ProjectAction::SelectAsset { ref path, .. }) if path == "Assets/B.mat"
        ));

        // 3. Two-Column sidebar folder navigation
        let mut fc: BTreeMap<String, Vec<String>> = BTreeMap::new();
        fc.insert(
            "Assets".into(),
            vec!["Assets/Art".into(), "Assets/Code".into()],
        );
        fc.insert("Assets/Art".into(), vec!["Assets/Art/Textures".into()]);
        fc.insert("Assets/Code".into(), Vec::new());
        let mut exp_folders = HashSet::new();
        exp_folders.insert("Assets".into());
        assert!(matches!(
            navigate_project_sidebar_arrow(&fc, &entries, &exp_folders, "Assets", true, false, false, false),
            Some(ProjectAction::NavigateFolder(ref p)) if p == "Assets/Art"
        ));
        assert!(matches!(
            navigate_project_sidebar_arrow(&fc, &entries, &exp_folders, "Assets/Art", false, false, true, false),
            Some(ProjectAction::ToggleFolderExpand(ref p)) if p == "Assets/Art"
        ));
        assert!(matches!(
            navigate_project_sidebar_arrow(&fc, &entries, &exp_folders, "Assets/Code", false, false, false, true),
            Some(ProjectAction::NavigateFolder(ref p)) if p == "Assets"
        ));
    }
}
