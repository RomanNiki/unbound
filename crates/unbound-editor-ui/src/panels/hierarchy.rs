//! Unity-style Scene Hierarchy panel with multi-scene headers, recursive GameObject tree,
//! Prefab badges/overrides, inline rename, context menus, drag-and-drop reparenting/reordering,
//! and `.prefab` drag-and-drop instantiation from the Project Browser.

use crate::{
    app::request_prefab_stage_exit,
    bridge::{EditorBridge, NativeGuiCommand, RefreshFlags},
    state::{EditorState, GameObjectNode, PrefabStageExitAction, SceneTree},
    theme::Theme,
    widgets::{self, IconKind},
};
use egui::{
    Align2, Color32, CornerRadius, FontId, Key, Margin, Pos2, Rect, Response, Sense, Stroke, Ui,
    pos2, vec2,
};
use std::collections::HashSet;

const ROW_HEIGHT: f32 = crate::theme::FIELD_HEIGHT;
const SCENE_HEADER_HEIGHT: f32 = ROW_HEIGHT;
const INDENT_STEP: f32 = 15.;

#[derive(Clone, Debug, Default, PartialEq, Eq)]
struct HierarchyCacheKey {
    scenes_version: u64,
    expanded_version: u64,
    scenes_len: usize,
    first_scene_roots: usize,
    expanded_len: usize,
    in_prefab_stage: bool,
    query: String,
}

#[derive(Clone, Debug)]
pub(crate) enum FlatHierarchyRow {
    SceneHeader {
        scene_idx: usize,
        scene_ref: String,
        collapsed_key: String,
        is_collapsed: bool,
    },
    GameObject {
        scene_idx: usize,
        path: Vec<usize>,
        id: String,
        parent_id: Option<String>,
        sibling_idx: usize,
        depth: usize,
        has_children: bool,
        is_expanded: bool,
    },
}

/// Cached flattened Hierarchy row table keyed by scene/expansion revision and search query so
/// steady frames perform zero tree traversal, filtering, or per-node string allocations.
#[derive(Default)]
pub(crate) struct HierarchyFlatCache {
    key: Option<HierarchyCacheKey>,
    pub(crate) rows: Vec<FlatHierarchyRow>,
    pub(crate) visible_ids: Vec<String>,
    pub(crate) rebuild_count: u64,
}

impl HierarchyFlatCache {
    pub(crate) fn ensure_fresh(
        &mut self,
        scenes: &[SceneTree],
        scenes_version: u64,
        expanded: &HashSet<String>,
        expanded_version: u64,
        in_prefab_stage: bool,
        query: &str,
    ) {
        let scenes_len = scenes.len();
        let first_scene_roots = scenes.first().map_or(0, |s| s.roots.len());
        let expanded_len = expanded.len();
        if let Some(prev) = &self.key
            && prev.scenes_version == scenes_version
            && prev.expanded_version == expanded_version
            && prev.scenes_len == scenes_len
            && prev.first_scene_roots == first_scene_roots
            && prev.expanded_len == expanded_len
            && prev.in_prefab_stage == in_prefab_stage
            && prev.query == query
        {
            return;
        }
        let key = HierarchyCacheKey {
            scenes_version,
            expanded_version,
            scenes_len,
            first_scene_roots,
            expanded_len,
            in_prefab_stage,
            query: query.to_string(),
        };
        self.rows.clear();
        self.visible_ids.clear();
        let mut path_stack = Vec::with_capacity(8);
        for (scene_idx, scene) in scenes.iter().enumerate() {
            let sref = scene_ref(scene);
            let collapsed_key = scene_collapsed_key(scene);
            let is_collapsed =
                !in_prefab_stage && query.is_empty() && expanded.contains(&collapsed_key);
            if !in_prefab_stage {
                self.rows.push(FlatHierarchyRow::SceneHeader {
                    scene_idx,
                    scene_ref: sref,
                    collapsed_key,
                    is_collapsed,
                });
            }
            if !is_collapsed {
                path_stack.clear();
                append_matching_nodes(
                    scene_idx,
                    &scene.roots,
                    None,
                    0,
                    query,
                    expanded,
                    &mut path_stack,
                    &mut self.rows,
                    &mut self.visible_ids,
                );
            }
        }
        self.key = Some(key);
        self.rebuild_count = self.rebuild_count.wrapping_add(1);
    }
}

fn resolve_node<'a>(
    scenes: &'a [SceneTree],
    scene_idx: usize,
    path: &[usize],
) -> Option<&'a GameObjectNode> {
    let mut nodes = scenes.get(scene_idx)?.roots.as_slice();
    let mut current = None;
    for &idx in path {
        let n = nodes.get(idx)?;
        current = Some(n);
        nodes = n.children.as_slice();
    }
    current
}

#[allow(clippy::too_many_arguments)]
fn append_matching_nodes(
    scene_idx: usize,
    nodes: &[GameObjectNode],
    parent_id: Option<&str>,
    depth: usize,
    query: &str,
    expanded: &HashSet<String>,
    path_stack: &mut Vec<usize>,
    rows: &mut Vec<FlatHierarchyRow>,
    visible_ids: &mut Vec<String>,
) -> bool {
    let mut any_in_slice = false;
    for (sibling_idx, node) in nodes.iter().enumerate() {
        let has_children = !node.children.is_empty();
        path_stack.push(sibling_idx);
        if query.is_empty() {
            let is_expanded = expanded.contains(&node.id);
            rows.push(FlatHierarchyRow::GameObject {
                scene_idx,
                path: path_stack.clone(),
                id: node.id.clone(),
                parent_id: parent_id.map(str::to_string),
                sibling_idx,
                depth,
                has_children,
                is_expanded,
            });
            visible_ids.push(node.id.clone());
            if has_children && is_expanded {
                append_matching_nodes(
                    scene_idx,
                    &node.children,
                    Some(&node.id),
                    depth + 1,
                    query,
                    expanded,
                    path_stack,
                    rows,
                    visible_ids,
                );
            }
            any_in_slice = true;
        } else {
            let matches_self = node_matches_query(node, query);
            let row_pos = rows.len();
            let vis_pos = visible_ids.len();
            rows.push(FlatHierarchyRow::GameObject {
                scene_idx,
                path: path_stack.clone(),
                id: node.id.clone(),
                parent_id: parent_id.map(str::to_string),
                sibling_idx,
                depth,
                has_children,
                is_expanded: false,
            });
            visible_ids.push(node.id.clone());
            let has_matching_desc = if has_children {
                append_matching_nodes(
                    scene_idx,
                    &node.children,
                    Some(&node.id),
                    depth + 1,
                    query,
                    expanded,
                    path_stack,
                    rows,
                    visible_ids,
                )
            } else {
                false
            };
            if matches_self || has_matching_desc {
                if let FlatHierarchyRow::GameObject { is_expanded, .. } = &mut rows[row_pos] {
                    *is_expanded = has_matching_desc || expanded.contains(&node.id);
                }
                any_in_slice = true;
            } else {
                rows.truncate(row_pos);
                visible_ids.truncate(vis_pos);
            }
        }
        path_stack.pop();
    }
    any_in_slice
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum DropPlacement {
    Before,
    Inside,
    After,
}

enum HierarchyAction {
    SelectSingle(String),
    ToggleMultiSelect(String),
    RangeSelect(String),
    ClearSelection,
    FocusObject(String),
    ToggleExpand(String),
    ToggleSceneCollapsed(String),
    BeginRename(String, String),
    CommitRename(String, String),
    CancelRename,
    CreateEmpty {
        parent_id: Option<String>,
        scene: Option<String>,
    },
    CreatePrimitive {
        primitive: &'static str,
        parent_id: Option<String>,
        scene: Option<String>,
    },
    CreateLight {
        name: &'static str,
        light_type: i32,
        euler: Option<[f32; 3]>,
        parent_id: Option<String>,
        scene: Option<String>,
    },
    CreateWithComponent {
        name: &'static str,
        component: &'static str,
        parent_id: Option<String>,
        scene: Option<String>,
    },
    CreateUi {
        kind: &'static str,
        parent_id: Option<String>,
        scene: Option<String>,
    },
    Duplicate(String),
    Delete(String),
    ToggleActive(String, bool),
    CreatePrefab {
        id: String,
        name: String,
    },
    UnpackPrefab {
        id: String,
        completely: bool,
    },
    OpenPrefab {
        asset_path: String,
        opened_from_instance_id: Option<String>,
        mode: u8,
    },
    Reparent {
        drag_id: String,
        new_parent_id: Option<String>,
        sibling_index: Option<usize>,
        expand_parent: bool,
    },
    InstantiatePrefab {
        asset_path: String,
        parent_id: Option<String>,
        scene: Option<String>,
    },
    SaveScene {
        scene_ref: String,
        has_path: bool,
    },
    SetActiveScene(String),
    CloseScene {
        scene_ref: String,
        remove: bool,
    },
}

pub fn show(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();
    let mut actions: Vec<HierarchyAction> = Vec::new();

    let prefab_stage_path = state.status.prefab_stage_asset_path.clone();
    let in_prefab_stage = prefab_stage_path.is_some();
    let prefab_stage_read_only = in_prefab_stage && state.status.prefab_stage_read_only;
    let prefab_stage_dirty = in_prefab_stage && state.status.prefab_stage_dirty;

    // Top subbar: `+` create dropdown + search field.
    egui::Panel::top(ui.scope_id().with("hierarchy_subbar"))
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
                let default_parent = state.active_selection_id.clone();
                ui.add_enabled_ui(!prefab_stage_read_only, |ui| {
                    widgets::icon_menu(
                        ui,
                        &theme,
                        widgets::IconKind::Plus,
                        "Create",
                        false,
                        |ui| {
                            show_create_menu(ui, default_parent.as_deref(), None, &mut actions);
                        },
                    )
                    .response
                    .on_hover_text(if prefab_stage_read_only {
                        "Model Asset preview is read-only"
                    } else {
                        "Create GameObject"
                    });
                });

                widgets::search_field(ui, &theme, &mut state.hierarchy_search, "Search Hierarchy");
            });
        });

    // Unity-style Prefab Stage header bar (< Back | PrefabName[*] | Save / Read-Only Importer).
    if let Some(stage_path) = prefab_stage_path.as_deref() {
        let short_name = stage_path.rsplit('/').next().unwrap_or(stage_path);
        let display_name = if prefab_stage_dirty && !prefab_stage_read_only {
            format!("{short_name}*")
        } else {
            short_name.to_string()
        };
        let bar_h = if prefab_stage_read_only { 48.0 } else { 28.0 };
        egui::Panel::top(ui.scope_id().with("hierarchy_prefab_stage_bar"))
            .show_separator_line(false)
            .exact_size(bar_h)
            .frame(
                egui::Frame::NONE
                    .fill(theme.sem_prefab_bg)
                    .stroke(Stroke::new(1.0, theme.sem_prefab.linear_multiply(0.45)))
                    .inner_margin(Margin::symmetric(6, 3)),
            )
            .show(ui, |ui| {
                ui.vertical(|ui| {
                    ui.spacing_mut().item_spacing.y = 2.0;
                    ui.horizontal(|ui| {
                        ui.spacing_mut().item_spacing.x = 5.0;
                        let back_btn = ui
                            .add(
                                egui::Button::new(
                                    egui::RichText::new("<")
                                        .size(12.0)
                                        .strong()
                                        .color(theme.text),
                                )
                                .fill(theme.panel)
                                .stroke(Stroke::new(1.0, theme.border))
                                .corner_radius(theme.small_radius())
                                .min_size(vec2(20.0, 20.0)),
                            )
                            .on_hover_text("Exit Prefab Mode and return to Scene");
                        if back_btn.clicked() {
                            request_prefab_stage_exit(
                                state,
                                bridge,
                                PrefabStageExitAction::CloseBack,
                            );
                        }

                        widgets::icon_widget(ui, 14.0, IconKind::Prefab, theme.sem_prefab);

                        let right_reserve = if prefab_stage_read_only { 118.0 } else { 54.0 };
                        let title_w = (ui.available_width() - right_reserve).max(40.0);
                        ui.allocate_ui_with_layout(
                            vec2(title_w, 20.0),
                            egui::Layout::left_to_right(egui::Align::Center),
                            |ui| {
                                ui.set_max_width(title_w);
                                ui.add(
                                    egui::Label::new(
                                        egui::RichText::new(&display_name)
                                            .size(11.5)
                                            .strong()
                                            .color(theme.text),
                                    )
                                    .truncate(),
                                )
                                .on_hover_text(stage_path);
                            },
                        );

                        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                            if prefab_stage_read_only {
                                if ui
                                    .add(
                                        egui::Button::new(
                                            egui::RichText::new("Importer")
                                                .size(10.0)
                                                .color(theme.text),
                                        )
                                        .fill(theme.panel)
                                        .stroke(Stroke::new(1.0, theme.border))
                                        .corner_radius(theme.small_radius()),
                                    )
                                    .on_hover_text("Inspect Model Importer settings")
                                    .clicked()
                                {
                                    state.selected_ids.clear();
                                    state.active_selection_id = None;
                                    state.selected_asset_path = Some(stage_path.to_string());
                                    state.inspector_dirty = true;
                                    state.open_tab(crate::layout::EditorTab::Inspector);
                                    bridge.send_command(
                                        NativeGuiCommand::EditorSelectionSet {
                                            clear: true,
                                            ids: Vec::new(),
                                            active_id: None,
                                        },
                                        "Select Model Importer",
                                        RefreshFlags::new(false, true, false),
                                    );
                                }
                                ui.label(
                                    egui::RichText::new("Read-Only")
                                        .size(10.0)
                                        .color(theme.text_3),
                                );
                            } else {
                                let save_enabled =
                                    prefab_stage_dirty && !state.status.prefab_stage_auto_save;
                                let save_col = if save_enabled {
                                    theme.sem_prefab
                                } else {
                                    theme.text_2
                                };
                                let save_stroke = if save_enabled {
                                    theme.sem_prefab
                                } else {
                                    theme.border
                                };
                                if ui
                                    .add_enabled(
                                        save_enabled,
                                        egui::Button::new(
                                            egui::RichText::new("Save").size(10.5).color(save_col),
                                        )
                                        .fill(theme.panel)
                                        .stroke(Stroke::new(1.0, save_stroke))
                                        .corner_radius(theme.small_radius()),
                                    )
                                    .on_hover_text("Save Prefab asset changes to disk (Ctrl+S)")
                                    .clicked()
                                {
                                    bridge.send_command(
                                        NativeGuiCommand::PrefabEditSave,
                                        "Save Prefab",
                                        RefreshFlags::new(true, true, true),
                                    );
                                }
                            }
                        });
                    });
                    if prefab_stage_read_only {
                        ui.add(
                            egui::Label::new(
                                egui::RichText::new(
                                    "Read-Only Model Asset — inspect hierarchy or open Importer",
                                )
                                .size(9.5)
                                .color(theme.text_2),
                            )
                            .truncate(),
                        );
                    }
                });
            });
    }

    let query = state.hierarchy_search.trim().to_ascii_lowercase();
    let pointer_down = ui.input(|i| i.pointer.primary_down());
    let pointer_released = ui.input(|i| i.pointer.primary_released());
    let escape_pressed = ui.input(|i| i.key_pressed(Key::Escape));

    if escape_pressed {
        state.hierarchy_drag_id = None;
    }

    let active_go_drag = state.hierarchy_drag_id.clone();
    let active_prefab_drag = state
        .project_drag_asset
        .as_deref()
        .filter(|p| p.to_ascii_lowercase().ends_with(".prefab"))
        .map(str::to_string);

    // Refresh cached flattened row table only when scenes, expansion state, or query changes.
    state.hierarchy_flat_cache.ensure_fresh(
        &state.scenes,
        state.hierarchy_cache_version,
        &state.hierarchy_expanded,
        state.hierarchy_expanded_version,
        in_prefab_stage,
        &query,
    );

    let selected_set: HashSet<&str> = state.selected_ids.iter().map(String::as_str).collect();
    let drag_descendants: HashSet<String> = active_go_drag
        .as_deref()
        .and_then(|id| state.find_gameobject(id))
        .map(collect_subtree_ids)
        .unwrap_or_default();

    let mut rename_buf = state.hierarchy_rename.clone();
    let mut new_drag_id: Option<String> = None;
    let mut consumed_prefab_drop = false;
    let mut consumed_go_drop = false;
    let multi_scene = state.scenes.len() > 1;
    let total_rows = state.hierarchy_flat_cache.rows.len();
    let scroll_to_row = state.hierarchy_scroll_to_id.take().and_then(|target_id| {
        state.hierarchy_flat_cache.rows.iter().position(
            |row| matches!(row, FlatHierarchyRow::GameObject { id, .. } if id == &target_id),
        )
    });

    egui::CentralPanel::default()
        .frame(egui::Frame::NONE.fill(theme.panel).inner_margin(Margin {
            top: crate::theme::DIVIDER as i8,
            ..Margin::ZERO
        }))
        .show(ui, |ui| {
            let panel_rect = ui.available_rect_before_wrap();
            let mut scroll = egui::ScrollArea::vertical()
                .id_salt("hierarchy_tree_scroll")
                .auto_shrink([false, false]);
            if let Some(row_idx) = scroll_to_row {
                let target_y = ((row_idx as f32) * ROW_HEIGHT - panel_rect.height() * 0.4).max(0.0);
                scroll = scroll.vertical_scroll_offset(target_y);
            }

            if state.scenes.is_empty() {
                scroll.show(ui, |ui| {
                    ui.add_space(24.0);
                    ui.vertical_centered(|ui| {
                        ui.label(
                            egui::RichText::new("No loaded scenes")
                                .size(11.5)
                                .color(theme.text_3),
                        );
                    });
                    let remaining_h = (panel_rect.bottom() - ui.cursor().top()).max(48.0);
                    let (_, empty_resp) = ui.allocate_exact_size(
                        vec2(ui.available_width().max(1.0), remaining_h),
                        Sense::click(),
                    );
                    if empty_resp.clicked() {
                        actions.push(HierarchyAction::ClearSelection);
                    }
                    empty_resp.context_menu(|ui| {
                        show_create_menu(ui, None, None, &mut actions);
                    });
                });
            } else {
                let rows = &state.hierarchy_flat_cache.rows;
                let mut ctx_tree = TreeDrawCtx {
                    theme: &theme,
                    selected: &selected_set,
                    active_selection_id: state.active_selection_id.as_deref(),
                    rename: &mut rename_buf,
                    active_go_drag: active_go_drag.as_deref(),
                    active_prefab_drag: active_prefab_drag.as_deref(),
                    drag_descendants: &drag_descendants,
                    pointer_released,
                    new_drag_id: &mut new_drag_id,
                    consumed_go_drop: &mut consumed_go_drop,
                    consumed_prefab_drop: &mut consumed_prefab_drop,
                    actions: &mut actions,
                };
                // Set item_spacing.y = 0 BEFORE show_rows so ScrollArea's row stride
                // matches ROW_HEIGHT exactly (scroll_to_row, bottom fill, and rows_bottom).
                ui.spacing_mut().item_spacing.y = 0.0;
                let scroll_out = scroll.show_rows(ui, ROW_HEIGHT, total_rows, |ui, row_range| {
                    ui.spacing_mut().item_spacing.y = 0.0;
                    for row_idx in row_range {
                        match &rows[row_idx] {
                            FlatHierarchyRow::SceneHeader {
                                scene_idx,
                                scene_ref: sref,
                                collapsed_key,
                                is_collapsed,
                            } => {
                                let Some(scene) = state.scenes.get(*scene_idx) else {
                                    continue;
                                };
                                let header_resp = paint_scene_header(
                                    ui,
                                    &theme,
                                    scene,
                                    *is_collapsed,
                                    active_go_drag.is_some() || active_prefab_drag.is_some(),
                                );
                                if header_resp.clicked() {
                                    ctx_tree.actions.push(HierarchyAction::ToggleSceneCollapsed(
                                        collapsed_key.clone(),
                                    ));
                                }
                                if header_resp.hovered() && pointer_released {
                                    if let Some(drag_id) = active_go_drag.as_ref() {
                                        ctx_tree.actions.push(HierarchyAction::Reparent {
                                            drag_id: drag_id.clone(),
                                            new_parent_id: None,
                                            sibling_index: None,
                                            expand_parent: false,
                                        });
                                        *ctx_tree.consumed_go_drop = true;
                                    } else if let Some(asset_path) = active_prefab_drag.as_ref() {
                                        ctx_tree.actions.push(HierarchyAction::InstantiatePrefab {
                                            asset_path: asset_path.clone(),
                                            parent_id: None,
                                            scene: Some(sref.clone()),
                                        });
                                        *ctx_tree.consumed_prefab_drop = true;
                                    }
                                }
                                header_resp.context_menu(|ui| {
                                    if ui.button("Save Scene").clicked() {
                                        ctx_tree.actions.push(HierarchyAction::SaveScene {
                                            scene_ref: sref.clone(),
                                            has_path: !scene.path.is_empty(),
                                        });
                                        ui.close();
                                    }
                                    if ui
                                        .add_enabled(
                                            !scene.is_active,
                                            egui::Button::new("Set Active Scene"),
                                        )
                                        .clicked()
                                    {
                                        ctx_tree
                                            .actions
                                            .push(HierarchyAction::SetActiveScene(sref.clone()));
                                        ui.close();
                                    }
                                    if ui
                                        .add_enabled(multi_scene, egui::Button::new("Unload Scene"))
                                        .clicked()
                                    {
                                        ctx_tree.actions.push(HierarchyAction::CloseScene {
                                            scene_ref: sref.clone(),
                                            remove: false,
                                        });
                                        ui.close();
                                    }
                                    if ui
                                        .add_enabled(multi_scene, egui::Button::new("Remove Scene"))
                                        .clicked()
                                    {
                                        ctx_tree.actions.push(HierarchyAction::CloseScene {
                                            scene_ref: sref.clone(),
                                            remove: true,
                                        });
                                        ui.close();
                                    }
                                    ui.separator();
                                    show_create_menu(ui, None, Some(sref), ctx_tree.actions);
                                });
                            }
                            FlatHierarchyRow::GameObject {
                                scene_idx,
                                path,
                                parent_id,
                                sibling_idx,
                                depth,
                                has_children,
                                is_expanded,
                                ..
                            } => {
                                let Some(node) = resolve_node(&state.scenes, *scene_idx, path)
                                else {
                                    continue;
                                };
                                draw_node_row(
                                    ui,
                                    node,
                                    parent_id.as_deref(),
                                    *sibling_idx,
                                    *depth,
                                    *has_children,
                                    *is_expanded,
                                    &mut ctx_tree,
                                );
                            }
                        }
                    }
                });

                // Empty drop/click region beneath the rows when content is shorter than panel.
                let rows_bottom = panel_rect.top() + (total_rows as f32) * ROW_HEIGHT
                    - scroll_out.state.clamped_offset().y;
                if rows_bottom < panel_rect.bottom() - 2.0 {
                    let empty_rect = Rect::from_min_max(
                        pos2(panel_rect.left(), rows_bottom.max(panel_rect.top())),
                        panel_rect.max,
                    );
                    let empty_resp = ui.interact(
                        empty_rect,
                        ui.scope_id().with("hierarchy_empty_drop_zone"),
                        Sense::click(),
                    );
                    if empty_resp.hovered()
                        && (active_go_drag.is_some() || active_prefab_drag.is_some())
                    {
                        ui.painter().rect_stroke(
                            empty_rect.shrink(3.0),
                            CornerRadius::same(4),
                            Stroke::new(1.5, theme.sem_prefab),
                            egui::StrokeKind::Inside,
                        );
                        if pointer_released {
                            if let Some(drag_id) = active_go_drag.as_ref() {
                                actions.push(HierarchyAction::Reparent {
                                    drag_id: drag_id.clone(),
                                    new_parent_id: None,
                                    sibling_index: None,
                                    expand_parent: false,
                                });
                                consumed_go_drop = true;
                            } else if let Some(asset_path) = active_prefab_drag.as_ref() {
                                actions.push(HierarchyAction::InstantiatePrefab {
                                    asset_path: asset_path.clone(),
                                    parent_id: None,
                                    scene: None,
                                });
                                consumed_prefab_drop = true;
                            }
                        }
                    } else if empty_resp.clicked() {
                        actions.push(HierarchyAction::ClearSelection);
                    }
                    empty_resp.context_menu(|ui| {
                        show_create_menu(ui, None, None, &mut actions);
                    });
                }
            }
        });

    // Paint floating drag badge while dragging a GameObject.
    if let Some(drag_id) = active_go_drag.as_deref()
        && let Some(pos) = ui.ctx().pointer_latest_pos()
    {
        let label = state
            .find_gameobject(drag_id)
            .map(|n| n.name.as_str())
            .unwrap_or("GameObject");
        paint_drag_ghost(ui.ctx(), &theme, pos, label, IconKind::Cube);
    }

    // Apply inline rename edits back to state.
    state.hierarchy_rename = rename_buf;

    if let Some(id) = new_drag_id {
        state.hierarchy_drag_id = Some(id);
    } else if consumed_go_drop || (!pointer_down && !pointer_released) {
        state.hierarchy_drag_id = None;
    }

    if consumed_prefab_drop {
        state.project_drag_asset = None;
    }

    // Execute collected actions cleanly outside tree borrows.
    if !actions.is_empty() {
        let visible_ids = std::mem::take(&mut state.hierarchy_flat_cache.visible_ids);
        for action in actions {
            apply_action(action, state, bridge, &visible_ids);
        }
        state.hierarchy_flat_cache.visible_ids = visible_ids;
    }
}

struct TreeDrawCtx<'a> {
    theme: &'a Theme,
    selected: &'a HashSet<&'a str>,
    active_selection_id: Option<&'a str>,
    rename: &'a mut Option<(String, String)>,
    active_go_drag: Option<&'a str>,
    active_prefab_drag: Option<&'a str>,
    drag_descendants: &'a HashSet<String>,
    pointer_released: bool,
    new_drag_id: &'a mut Option<String>,
    consumed_go_drop: &'a mut bool,
    consumed_prefab_drop: &'a mut bool,
    actions: &'a mut Vec<HierarchyAction>,
}

#[allow(clippy::too_many_arguments)]
fn draw_node_row(
    ui: &mut Ui,
    node: &GameObjectNode,
    parent_id: Option<&str>,
    sibling_idx: usize,
    depth: usize,
    has_children: bool,
    is_expanded: bool,
    ctx: &mut TreeDrawCtx<'_>,
) {
    let is_selected = ctx.selected.contains(node.id.as_str());
    let is_active_sel = ctx.active_selection_id == Some(node.id.as_str());
    let is_renaming = ctx.rename.as_ref().is_some_and(|(rid, _)| rid == &node.id);

    let avail_w = ui.available_width().max(1.0);
    let (row_rect, row_resp) =
        ui.allocate_exact_size(vec2(avail_w, ROW_HEIGHT), Sense::click_and_drag());

    let indent = 22.0 + (depth as f32) * INDENT_STEP;
    let chevron_rect = Rect::from_min_size(
        pos2(row_rect.left() + indent, row_rect.top() + 3.0),
        vec2(14.0, 16.0),
    );

    let chevron_clicked = has_children
        && row_resp.clicked()
        && ui
            .input(|i| i.pointer.interact_pos())
            .is_some_and(|p| chevron_rect.expand(2.0).contains(p));

    // Right-edge ">" button on Prefab instance root rows to enter Prefab Stage In-Context.
    let open_prefab_path = (node.is_prefab_root && !node.is_prefab_asset_missing)
        .then(|| node.prefab_asset_path.as_deref())
        .flatten()
        .filter(|p| p.to_ascii_lowercase().ends_with(".prefab"));
    let open_arrow_rect = open_prefab_path.map(|_| {
        Rect::from_center_size(
            pos2(row_rect.right() - 12.0, row_rect.center().y),
            vec2(16.0, 16.0),
        )
    });
    let open_arrow_clicked = open_arrow_rect.is_some_and(|r| {
        row_resp.clicked()
            && ui
                .input(|i| i.pointer.interact_pos())
                .is_some_and(|p| r.expand(2.0).contains(p))
    });

    if ui.is_rect_visible(row_rect) {
        let painter = ui.painter();

        // Row background
        if is_selected {
            let bg = if is_active_sel {
                ctx.theme.selected_strong
            } else {
                ctx.theme.selected
            };
            painter.rect_filled(row_rect, CornerRadius::ZERO, bg);
        } else if row_resp.hovered() {
            painter.rect_filled(row_rect, CornerRadius::ZERO, ctx.theme.hover);
        }

        // Prefab override left stripe
        if node.has_prefab_overrides {
            let stripe = Rect::from_min_max(
                pos2(row_rect.left(), row_rect.top() + 1.0),
                pos2(row_rect.left() + 3.0, row_rect.bottom() - 1.0),
            );
            painter.rect_filled(stripe, CornerRadius::ZERO, ctx.theme.sem_override);
        }

        // Expand/collapse chevron
        if has_children {
            let chev_icon = if is_expanded {
                IconKind::ChevronDown
            } else {
                IconKind::ChevronRight
            };
            let chev_color = if row_resp.hovered() {
                ctx.theme.text
            } else {
                ctx.theme.text_3
            };
            widgets::paint_icon(
                painter,
                Rect::from_center_size(chevron_rect.center(), vec2(12.0, 12.0)),
                chev_icon,
                chev_color,
            );
        }

        // Vector icon
        let (icon_kind, base_icon_col) = node_icon_and_color(node, ctx.theme);
        let icon_col = if node.active_in_hierarchy {
            base_icon_col
        } else {
            dim_color(base_icon_col)
        };
        let icon_rect = Rect::from_center_size(
            pos2(chevron_rect.right() + 12.0, row_rect.center().y),
            vec2(16.0, 16.0),
        );
        widgets::paint_icon(painter, icon_rect, icon_kind, icon_col);
        if node.is_added_gameobject_override {
            let plus_pos = pos2(icon_rect.right() - 2.0, icon_rect.bottom() - 2.0);
            painter.circle_filled(plus_pos, 4.5, ctx.theme.sem_prefab);
            painter.text(
                plus_pos,
                Align2::CENTER_CENTER,
                "+",
                FontId::proportional(8.0),
                ctx.theme.selected_text(),
            );
        }

        // Right-edge ">" button for opening Prefab Instance In-Context, then Static micro-badge.
        let mut right_edge = row_rect.right() - 6.0;
        if let Some(arrow_rect) = open_arrow_rect {
            let arrow_hovered = ui
                .input(|i| i.pointer.hover_pos())
                .is_some_and(|p| arrow_rect.expand(2.0).contains(p));
            if arrow_hovered {
                painter.rect_filled(arrow_rect, CornerRadius::same(3), ctx.theme.elevated);
            }
            let arrow_col = if arrow_hovered {
                ctx.theme.sem_prefab
            } else {
                ctx.theme.text_3
            };
            widgets::paint_icon(
                painter,
                Rect::from_center_size(arrow_rect.center(), vec2(11.0, 11.0)),
                IconKind::ChevronRight,
                arrow_col,
            );
            right_edge = arrow_rect.left() - 4.0;
        }
        if node.is_static {
            let badge_w = 34.0;
            let badge_rect = Rect::from_center_size(
                pos2(right_edge - badge_w * 0.5, row_rect.center().y),
                vec2(badge_w, 14.0),
            );
            painter.rect(
                badge_rect,
                CornerRadius::same(3),
                ctx.theme.elevated,
                Stroke::new(1.0, ctx.theme.border),
                egui::StrokeKind::Inside,
            );
            painter.text(
                badge_rect.center(),
                Align2::CENTER_CENTER,
                "Static",
                FontId::proportional(9.0),
                ctx.theme.text_3,
            );
            right_edge = badge_rect.left() - 4.0;
        }

        // Label or inline rename editor
        let text_left = icon_rect.right() + 6.;
        let text_rect = Rect::from_min_max(
            pos2(text_left, row_rect.top() + 1.0),
            pos2(right_edge.max(text_left + 20.0), row_rect.bottom() - 1.0),
        );

        if is_renaming {
            if let Some((_, edit_text)) = ctx.rename {
                let edit_id = ui.scope_id().with(("hier_rename", &node.id));
                let mut child_ui = ui.new_child(
                    egui::UiBuilder::new()
                        .max_rect(text_rect)
                        .layout(egui::Layout::left_to_right(egui::Align::Center)),
                );
                let te_resp = child_ui.add(
                    egui::TextEdit::singleline(edit_text)
                        .id(edit_id)
                        .frame(egui::Frame::NONE)
                        .font(FontId::proportional(11.5))
                        .desired_width(text_rect.width()),
                );
                if !te_resp.has_focus() {
                    te_resp.request_focus();
                }
                if ui.input(|i| i.key_pressed(Key::Escape)) {
                    ctx.actions.push(HierarchyAction::CancelRename);
                } else if ui.input(|i| i.key_pressed(Key::Enter)) || te_resp.lost_focus() {
                    let trimmed = edit_text.trim().to_string();
                    if !trimmed.is_empty() && trimmed != node.name {
                        ctx.actions
                            .push(HierarchyAction::CommitRename(node.id.clone(), trimmed));
                    } else {
                        ctx.actions.push(HierarchyAction::CancelRename);
                    }
                }
            }
        } else {
            let mut label_col = if is_active_sel {
                ctx.theme.selected_text()
            } else if node.is_prefab_asset_missing {
                ctx.theme.sem_err
            } else if node.is_prefab_variant {
                Color32::from_rgb(138, 198, 255)
            } else if node.is_prefab_instance {
                ctx.theme.sem_prefab
            } else {
                ctx.theme.text
            };
            if !node.active_in_hierarchy {
                label_col = dim_color(label_col);
            }
            let font = if node.has_prefab_overrides {
                FontId::new(crate::theme::LABEL_FONT, crate::theme::heading_family())
            } else {
                FontId::proportional(crate::theme::LABEL_FONT)
            };
            let mut job =
                egui::text::LayoutJob::simple_singleline(node.name.clone(), font, label_col);
            job.wrap = egui::text::TextWrapping::truncate_at_width(text_rect.width().max(1.));
            let galley = painter.layout_job(job);
            let text_pos = text_rect.left_center() - vec2(0., galley.size().y * 0.5);
            painter
                .with_clip_rect(text_rect)
                .galley(text_pos, galley, label_col);
        }
    }

    // Handle clicks, double-clicks, and drag-start (only when not renaming).
    if !is_renaming {
        if open_arrow_clicked {
            if let Some(prefab_path) = open_prefab_path {
                let alt = ui.input(|i| i.modifiers.alt);
                ctx.actions.push(HierarchyAction::OpenPrefab {
                    asset_path: prefab_path.to_string(),
                    opened_from_instance_id: (!alt).then(|| node.id.clone()),
                    mode: if alt { 1 } else { 2 },
                });
            }
        } else if chevron_clicked {
            ctx.actions
                .push(HierarchyAction::ToggleExpand(node.id.clone()));
        } else if row_resp.double_clicked() {
            ctx.actions
                .push(HierarchyAction::SelectSingle(node.id.clone()));
            ctx.actions
                .push(HierarchyAction::FocusObject(node.id.clone()));
        } else if row_resp.clicked() {
            let (cmd, shift) = ui.input(|i| (i.modifiers.command, i.modifiers.shift));
            if shift {
                ctx.actions
                    .push(HierarchyAction::RangeSelect(node.id.clone()));
            } else if cmd {
                ctx.actions
                    .push(HierarchyAction::ToggleMultiSelect(node.id.clone()));
            } else {
                ctx.actions
                    .push(HierarchyAction::SelectSingle(node.id.clone()));
            }
        }

        if row_resp.drag_started() {
            *ctx.new_drag_id = Some(node.id.clone());
        }
    }

    // Drag-and-drop visual feedback & drop execution onto this row.
    if row_resp.hovered() {
        if let Some(drag_id) = ctx.active_go_drag
            && drag_id != node.id
            && !ctx.drag_descendants.contains(&node.id)
        {
            let placement = ui
                .input(|i| i.pointer.hover_pos())
                .map(|p| {
                    let rel = ((p.y - row_rect.top()) / row_rect.height()).clamp(0.0, 1.0);
                    if rel < 0.25 {
                        DropPlacement::Before
                    } else if rel > 0.75 {
                        DropPlacement::After
                    } else {
                        DropPlacement::Inside
                    }
                })
                .unwrap_or(DropPlacement::Inside);

            paint_drop_indicator(ui.painter(), row_rect, placement, ctx.theme.sem_prefab);

            if ctx.pointer_released {
                match placement {
                    DropPlacement::Inside => {
                        ctx.actions.push(HierarchyAction::Reparent {
                            drag_id: drag_id.to_string(),
                            new_parent_id: Some(node.id.clone()),
                            sibling_index: None,
                            expand_parent: true,
                        });
                    }
                    DropPlacement::Before => {
                        ctx.actions.push(HierarchyAction::Reparent {
                            drag_id: drag_id.to_string(),
                            new_parent_id: parent_id.map(str::to_string),
                            sibling_index: Some(sibling_idx),
                            expand_parent: false,
                        });
                    }
                    DropPlacement::After => {
                        ctx.actions.push(HierarchyAction::Reparent {
                            drag_id: drag_id.to_string(),
                            new_parent_id: parent_id.map(str::to_string),
                            sibling_index: Some(sibling_idx + 1),
                            expand_parent: false,
                        });
                    }
                }
                *ctx.consumed_go_drop = true;
            }
        } else if let Some(asset_path) = ctx.active_prefab_drag {
            paint_drop_indicator(
                ui.painter(),
                row_rect,
                DropPlacement::Inside,
                ctx.theme.sem_prefab,
            );
            if ctx.pointer_released {
                ctx.actions.push(HierarchyAction::InstantiatePrefab {
                    asset_path: asset_path.to_string(),
                    parent_id: Some(node.id.clone()),
                    scene: None,
                });
                *ctx.consumed_prefab_drop = true;
            }
        }
    }

    // Right-click context menu on GameObject row.
    row_resp.context_menu(|ui| {
        if ui.button("Create Empty Child").clicked() {
            ctx.actions.push(HierarchyAction::CreateEmpty {
                parent_id: Some(node.id.clone()),
                scene: None,
            });
            ui.close();
        }
        ui.menu_button("3D Object", |ui| {
            for prim in ["Cube", "Sphere", "Capsule", "Cylinder", "Plane", "Quad"] {
                if ui.button(prim).clicked() {
                    ctx.actions.push(HierarchyAction::CreatePrimitive {
                        primitive: prim,
                        parent_id: Some(node.id.clone()),
                        scene: None,
                    });
                    ui.close();
                }
            }
        });
        ui.separator();
        if ui.button("Duplicate").clicked() {
            ctx.actions
                .push(HierarchyAction::Duplicate(node.id.clone()));
            ui.close();
        }
        if ui.button("Rename").clicked() {
            ctx.actions.push(HierarchyAction::BeginRename(
                node.id.clone(),
                node.name.clone(),
            ));
            ui.close();
        }
        if ui.button("Delete").clicked() {
            ctx.actions.push(HierarchyAction::Delete(node.id.clone()));
            ui.close();
        }
        let toggle_label = if node.active_self {
            "Set Inactive"
        } else {
            "Set Active"
        };
        if ui.button(toggle_label).clicked() {
            ctx.actions.push(HierarchyAction::ToggleActive(
                node.id.clone(),
                !node.active_self,
            ));
            ui.close();
        }
        if ui.button("Frame Selected").clicked() {
            ctx.actions
                .push(HierarchyAction::FocusObject(node.id.clone()));
            ui.close();
        }
        ui.separator();
        if ui.button("Create Prefab").clicked() {
            ctx.actions.push(HierarchyAction::CreatePrefab {
                id: node.id.clone(),
                name: node.name.clone(),
            });
            ui.close();
        }
        if node.is_prefab_instance {
            if let Some(prefab_path) = node
                .prefab_asset_path
                .as_deref()
                .filter(|p| p.to_ascii_lowercase().ends_with(".prefab"))
            {
                if ui.button("Open Prefab in Context").clicked() {
                    ctx.actions.push(HierarchyAction::OpenPrefab {
                        asset_path: prefab_path.to_string(),
                        opened_from_instance_id: Some(node.id.clone()),
                        mode: 2,
                    });
                    ui.close();
                }
                if ui.button("Open Prefab in Isolation").clicked() {
                    ctx.actions.push(HierarchyAction::OpenPrefab {
                        asset_path: prefab_path.to_string(),
                        opened_from_instance_id: None,
                        mode: 1,
                    });
                    ui.close();
                }
                ui.separator();
            }
            if ui.button("Unpack Prefab").clicked() {
                ctx.actions.push(HierarchyAction::UnpackPrefab {
                    id: node.id.clone(),
                    completely: false,
                });
                ui.close();
            }
            if ui.button("Unpack Prefab Completely").clicked() {
                ctx.actions.push(HierarchyAction::UnpackPrefab {
                    id: node.id.clone(),
                    completely: true,
                });
                ui.close();
            }
        }
    });
}

fn show_create_menu(
    ui: &mut Ui,
    parent_id: Option<&str>,
    scene: Option<&str>,
    actions: &mut Vec<HierarchyAction>,
) {
    let p_owned = parent_id.map(str::to_string);
    let s_owned = scene.map(str::to_string);

    if ui.button("Create Empty").clicked() {
        actions.push(HierarchyAction::CreateEmpty {
            parent_id: None,
            scene: s_owned.clone(),
        });
        ui.close();
    }
    if p_owned.is_some() && ui.button("Create Empty Child").clicked() {
        actions.push(HierarchyAction::CreateEmpty {
            parent_id: p_owned.clone(),
            scene: None,
        });
        ui.close();
    }
    ui.separator();

    ui.menu_button("3D Object", |ui| {
        for prim in ["Cube", "Sphere", "Capsule", "Cylinder", "Plane", "Quad"] {
            if ui.button(prim).clicked() {
                actions.push(HierarchyAction::CreatePrimitive {
                    primitive: prim,
                    parent_id: p_owned.clone(),
                    scene: s_owned.clone(),
                });
                ui.close();
            }
        }
    });

    ui.menu_button("Light", |ui| {
        if ui.button("Directional Light").clicked() {
            actions.push(HierarchyAction::CreateLight {
                name: "Directional Light",
                light_type: 1, // LightType.Directional
                euler: Some([50.0, -30.0, 0.0]),
                parent_id: p_owned.clone(),
                scene: s_owned.clone(),
            });
            ui.close();
        }
        if ui.button("Point Light").clicked() {
            actions.push(HierarchyAction::CreateLight {
                name: "Point Light",
                light_type: 2, // LightType.Point
                euler: None,
                parent_id: p_owned.clone(),
                scene: s_owned.clone(),
            });
            ui.close();
        }
        if ui.button("Spot Light").clicked() {
            actions.push(HierarchyAction::CreateLight {
                name: "Spot Light",
                light_type: 0, // LightType.Spot
                euler: Some([90.0, 0.0, 0.0]),
                parent_id: p_owned.clone(),
                scene: s_owned.clone(),
            });
            ui.close();
        }
    });

    ui.menu_button("Audio", |ui| {
        if ui.button("Audio Source").clicked() {
            actions.push(HierarchyAction::CreateWithComponent {
                name: "Audio Source",
                component: "AudioSource",
                parent_id: p_owned.clone(),
                scene: s_owned.clone(),
            });
            ui.close();
        }
    });

    ui.menu_button("Effects", |ui| {
        if ui.button("Particle System").clicked() {
            actions.push(HierarchyAction::CreateWithComponent {
                name: "Particle System",
                component: "ParticleSystem",
                parent_id: p_owned.clone(),
                scene: s_owned.clone(),
            });
            ui.close();
        }
    });

    if ui.button("Camera").clicked() {
        actions.push(HierarchyAction::CreateWithComponent {
            name: "Camera",
            component: "Camera",
            parent_id: p_owned.clone(),
            scene: s_owned.clone(),
        });
        ui.close();
    }

    ui.menu_button("UI", |ui| {
        for (label, kind) in [
            ("Canvas", "canvas"),
            ("Text", "text"),
            ("Image", "image"),
            ("Button", "button"),
        ] {
            if ui.button(label).clicked() {
                actions.push(HierarchyAction::CreateUi {
                    kind,
                    parent_id: p_owned.clone(),
                    scene: s_owned.clone(),
                });
                ui.close();
            }
        }
    });
}

fn paint_scene_header(
    ui: &mut Ui,
    theme: &Theme,
    scene: &SceneTree,
    is_collapsed: bool,
    drag_active: bool,
) -> Response {
    let avail_w = ui.available_width().max(1.0);
    let (rect, resp) = ui.allocate_exact_size(vec2(avail_w, SCENE_HEADER_HEIGHT), Sense::click());
    if ui.is_rect_visible(rect) {
        let painter = ui.painter();
        let bg = if resp.hovered() && drag_active {
            theme.sem_prefab_bg
        } else if resp.hovered() {
            theme.hover
        } else {
            theme.panel
        };
        painter.rect_filled(rect, CornerRadius::ZERO, bg);
        if resp.hovered() && drag_active {
            painter.rect_stroke(
                rect.shrink(1.0),
                CornerRadius::same(2),
                Stroke::new(1.5, theme.sem_prefab),
                egui::StrokeKind::Inside,
            );
        }

        let chev_rect =
            Rect::from_center_size(pos2(rect.left() + 16.0, rect.center().y), vec2(12.0, 12.0));
        widgets::paint_icon(
            painter,
            chev_rect,
            if is_collapsed {
                IconKind::ChevronRight
            } else {
                IconKind::ChevronDown
            },
            theme.text_2,
        );

        let icon_rect = Rect::from_center_size(
            pos2(chev_rect.right() + 14.0, rect.center().y),
            vec2(16.0, 16.0),
        );
        widgets::paint_icon(
            painter,
            icon_rect,
            IconKind::Scene,
            if scene.is_active {
                theme.text
            } else {
                theme.text_2
            },
        );

        let base_name = if scene.name.is_empty() {
            "Untitled"
        } else {
            scene.name.as_str()
        };
        let title = if scene.is_dirty {
            format!("{base_name}*")
        } else {
            base_name.to_string()
        };
        let label_color = if !scene.is_loaded {
            theme.text_3
        } else if scene.is_active {
            theme.text
        } else {
            theme.text_2
        };
        let label_pos = pos2(icon_rect.right() + 6.0, rect.center().y);
        painter.text(
            label_pos,
            Align2::LEFT_CENTER,
            &title,
            if scene.is_active {
                FontId::new(crate::theme::LABEL_FONT, crate::theme::heading_family())
            } else {
                FontId::proportional(crate::theme::LABEL_FONT)
            },
            label_color,
        );

        if scene.is_dirty {
            painter.circle_filled(
                pos2(rect.right() - 10.0, rect.center().y),
                3.0,
                theme.sem_prefab,
            );
        }
    }
    resp
}

fn paint_drop_indicator(
    painter: &egui::Painter,
    rect: Rect,
    placement: DropPlacement,
    color: Color32,
) {
    match placement {
        DropPlacement::Before => {
            let y = rect.top() + 1.0;
            painter.line_segment(
                [pos2(rect.left() + 6.0, y), pos2(rect.right() - 4.0, y)],
                Stroke::new(2.0, color),
            );
            painter.circle_filled(pos2(rect.left() + 6.0, y), 3.0, color);
        }
        DropPlacement::After => {
            let y = rect.bottom() - 1.0;
            painter.line_segment(
                [pos2(rect.left() + 6.0, y), pos2(rect.right() - 4.0, y)],
                Stroke::new(2.0, color),
            );
            painter.circle_filled(pos2(rect.left() + 6.0, y), 3.0, color);
        }
        DropPlacement::Inside => {
            painter.rect_stroke(
                rect.shrink(1.0),
                CornerRadius::same(3),
                Stroke::new(1.5, color),
                egui::StrokeKind::Inside,
            );
        }
    }
}

fn paint_drag_ghost(ctx: &egui::Context, theme: &Theme, pos: Pos2, label: &str, icon: IconKind) {
    let painter = ctx.layer_painter(egui::LayerId::new(
        egui::Order::Tooltip,
        egui::Id::NULL.with("hierarchy_drag_ghost"),
    ));
    let galley = painter.layout_no_wrap(label.to_string(), FontId::proportional(11.0), theme.text);
    let size = vec2(galley.size().x + 28.0, 22.0);
    let rect = Rect::from_min_size(pos + vec2(12.0, 10.0), size);
    painter.rect(
        rect,
        CornerRadius::same(4),
        theme.elevated,
        Stroke::new(1.0, theme.sem_prefab),
        egui::StrokeKind::Inside,
    );
    widgets::paint_icon(
        &painter,
        Rect::from_center_size(pos2(rect.left() + 11.0, rect.center().y), vec2(12.0, 12.0)),
        icon,
        theme.sem_prefab,
    );
    painter.galley(
        pos2(rect.left() + 21.0, rect.center().y - galley.size().y * 0.5),
        galley,
        theme.text,
    );
}

fn apply_action(
    action: HierarchyAction,
    state: &mut EditorState,
    bridge: &EditorBridge,
    visible_ids: &[String],
) {
    match action {
        HierarchyAction::SelectSingle(id) => {
            state.selected_ids = vec![id.clone()];
            state.active_selection_id = Some(id.clone());
            state.last_clicked_hierarchy_id = Some(id.clone());
            state.selected_asset_path = None;
            state.inspector_dirty = true;
            bridge.send_command(
                NativeGuiCommand::EditorSelectionSet {
                    clear: false,
                    ids: vec![id],
                    active_id: None,
                },
                "Select GameObject",
                RefreshFlags::new(false, true, false),
            );
        }
        HierarchyAction::ToggleMultiSelect(id) => {
            if let Some(idx) = state.selected_ids.iter().position(|x| x == &id) {
                state.selected_ids.remove(idx);
                if state.active_selection_id.as_deref() == Some(id.as_str()) {
                    state.active_selection_id = state.selected_ids.last().cloned();
                }
            } else {
                state.selected_ids.push(id.clone());
                state.active_selection_id = Some(id.clone());
            }
            state.last_clicked_hierarchy_id = Some(id);
            state.selected_asset_path = None;
            state.inspector_dirty = true;
            if state.selected_ids.is_empty() {
                bridge.send_command(
                    NativeGuiCommand::EditorSelectionSet {
                        clear: true,
                        ids: Vec::new(),
                        active_id: None,
                    },
                    "Clear Selection",
                    RefreshFlags::new(false, true, false),
                );
            } else {
                bridge.send_command(
                    NativeGuiCommand::EditorSelectionSet {
                        clear: false,
                        ids: state.selected_ids.clone(),
                        active_id: state.active_selection_id.clone(),
                    },
                    "Toggle Selection",
                    RefreshFlags::new(false, true, false),
                );
            }
        }
        HierarchyAction::RangeSelect(target_id) => {
            let anchor = state
                .last_clicked_hierarchy_id
                .as_deref()
                .or(state.active_selection_id.as_deref());
            let ids = if let Some(anchor_id) = anchor
                && let (Some(a), Some(b)) = (
                    visible_ids.iter().position(|x| x == anchor_id),
                    visible_ids.iter().position(|x| x == &target_id),
                ) {
                let (lo, hi) = if a <= b { (a, b) } else { (b, a) };
                visible_ids[lo..=hi].to_vec()
            } else {
                vec![target_id.clone()]
            };
            state.selected_ids = ids.clone();
            state.active_selection_id = Some(target_id.clone());
            state.selected_asset_path = None;
            state.inspector_dirty = true;
            bridge.send_command(
                NativeGuiCommand::EditorSelectionSet {
                    clear: false,
                    ids,
                    active_id: Some(target_id),
                },
                "Range Select",
                RefreshFlags::new(false, true, false),
            );
        }
        HierarchyAction::ClearSelection => {
            state.selected_ids.clear();
            state.active_selection_id = None;
            state.inspector_dirty = true;
            bridge.send_command(
                NativeGuiCommand::EditorSelectionSet {
                    clear: true,
                    ids: Vec::new(),
                    active_id: None,
                },
                "Clear Selection",
                RefreshFlags::new(false, true, false),
            );
        }
        HierarchyAction::FocusObject(id) => {
            bridge.send_command(
                NativeGuiCommand::EditorCameraFocus {
                    target_id: Some(id),
                },
                "Frame Selected",
                RefreshFlags::NONE,
            );
        }
        HierarchyAction::ToggleExpand(id) => {
            if !state.hierarchy_expanded.remove(&id) {
                state.hierarchy_expanded.insert(id);
            }
            state.hierarchy_expanded_version = state.hierarchy_expanded_version.wrapping_add(1);
        }
        HierarchyAction::ToggleSceneCollapsed(key) => {
            if !state.hierarchy_expanded.remove(&key) {
                state.hierarchy_expanded.insert(key);
            }
            state.hierarchy_expanded_version = state.hierarchy_expanded_version.wrapping_add(1);
        }
        HierarchyAction::BeginRename(id, current_name) => {
            state.hierarchy_rename = Some((id, current_name));
        }
        HierarchyAction::CommitRename(id, new_name) => {
            state.hierarchy_rename = None;
            bridge.send_command(
                NativeGuiCommand::GameObjectModify {
                    id,
                    name: Some(new_name),
                    active: None,
                    tag: None,
                    layer: None,
                    is_static: None,
                    parent_id: None,
                    world_position_stays: None,
                    sibling_index: None,
                    undo_group_name: Some("Rename GameObject".into()),
                },
                "Rename GameObject",
                RefreshFlags::new(true, true, false),
            );
        }
        HierarchyAction::CancelRename => {
            state.hierarchy_rename = None;
        }
        HierarchyAction::CreateEmpty { parent_id, scene } => {
            if let Some(pid) = parent_id.as_ref()
                && state.hierarchy_expanded.insert(pid.clone())
            {
                state.hierarchy_expanded_version = state.hierarchy_expanded_version.wrapping_add(1);
            }
            bridge.send_command(
                NativeGuiCommand::GameObjectCreate {
                    name: "GameObject".into(),
                    primitive: None,
                    parent_id,
                    scene,
                    position: None,
                    local_euler: None,
                    components: Vec::new(),
                    light_type: None,
                    select: false,
                    undo_group_name: None,
                },
                "Create Empty",
                RefreshFlags::new(true, true, false),
            );
        }
        HierarchyAction::CreatePrimitive {
            primitive,
            parent_id,
            scene,
        } => {
            if let Some(pid) = parent_id.as_ref()
                && state.hierarchy_expanded.insert(pid.clone())
            {
                state.hierarchy_expanded_version = state.hierarchy_expanded_version.wrapping_add(1);
            }
            bridge.send_command(
                NativeGuiCommand::GameObjectCreate {
                    name: primitive.into(),
                    primitive: Some(primitive.into()),
                    parent_id,
                    scene,
                    position: None,
                    local_euler: None,
                    components: Vec::new(),
                    light_type: None,
                    select: false,
                    undo_group_name: None,
                },
                format!("Create {primitive}"),
                RefreshFlags::new(true, true, false),
            );
        }
        HierarchyAction::CreateLight {
            name,
            light_type,
            euler,
            parent_id,
            scene,
        } => {
            if let Some(pid) = parent_id.as_ref()
                && state.hierarchy_expanded.insert(pid.clone())
            {
                state.hierarchy_expanded_version = state.hierarchy_expanded_version.wrapping_add(1);
            }
            bridge.send_command(
                NativeGuiCommand::GameObjectCreate {
                    name: name.into(),
                    primitive: None,
                    parent_id,
                    scene,
                    position: None,
                    local_euler: euler,
                    components: vec!["Light".into()],
                    light_type: Some(light_type),
                    select: true,
                    undo_group_name: Some(format!("Create {name}")),
                },
                format!("Create {name}"),
                RefreshFlags::new(true, true, false),
            );
        }
        HierarchyAction::CreateWithComponent {
            name,
            component,
            parent_id,
            scene,
        } => {
            if let Some(pid) = parent_id.as_ref()
                && state.hierarchy_expanded.insert(pid.clone())
            {
                state.hierarchy_expanded_version = state.hierarchy_expanded_version.wrapping_add(1);
            }
            bridge.send_command(
                NativeGuiCommand::GameObjectCreate {
                    name: name.into(),
                    primitive: None,
                    parent_id,
                    scene,
                    position: None,
                    local_euler: None,
                    components: vec![component.into()],
                    light_type: None,
                    select: true,
                    undo_group_name: Some(format!("Create {name}")),
                },
                format!("Create {name}"),
                RefreshFlags::new(true, true, false),
            );
        }
        HierarchyAction::CreateUi {
            kind,
            parent_id,
            scene,
        } => {
            if let Some(pid) = parent_id.as_ref()
                && state.hierarchy_expanded.insert(pid.clone())
            {
                state.hierarchy_expanded_version = state.hierarchy_expanded_version.wrapping_add(1);
            }
            bridge.send_command(
                NativeGuiCommand::UiCreate {
                    kind: kind.into(),
                    parent_id,
                    scene,
                },
                format!("Create UI {kind}"),
                RefreshFlags::new(true, true, false),
            );
        }
        HierarchyAction::Duplicate(id) => {
            bridge.send_command(
                NativeGuiCommand::GameObjectDuplicate { id },
                "Duplicate",
                RefreshFlags::new(true, true, false),
            );
        }
        HierarchyAction::Delete(id) => {
            bridge.send_command(
                NativeGuiCommand::GameObjectDelete { id },
                "Delete",
                RefreshFlags::new(true, true, false),
            );
        }
        HierarchyAction::ToggleActive(id, active) => {
            bridge.send_command(
                NativeGuiCommand::GameObjectModify {
                    id,
                    name: None,
                    active: Some(active),
                    tag: None,
                    layer: None,
                    is_static: None,
                    parent_id: None,
                    world_position_stays: None,
                    sibling_index: None,
                    undo_group_name: None,
                },
                "Toggle Active",
                RefreshFlags::new(true, true, false),
            );
        }
        HierarchyAction::CreatePrefab { id, name } => {
            let safe = sanitize_filename(&name);
            let folder = if state.project_current_folder.starts_with("Assets") {
                state.project_current_folder.as_str()
            } else {
                "Assets"
            };
            let asset_path = format!("{folder}/{safe}.prefab");
            bridge.send_command(
                NativeGuiCommand::PrefabCreate {
                    game_object_id: id,
                    asset_path: asset_path.clone(),
                    connect: true,
                },
                "Create Prefab",
                RefreshFlags::new(true, true, true),
            );
            state.toast(format!("Created prefab {asset_path}"));
        }
        HierarchyAction::OpenPrefab {
            asset_path,
            opened_from_instance_id,
            mode,
        } => {
            request_prefab_stage_exit(
                state,
                bridge,
                PrefabStageExitAction::OpenPrefab {
                    asset_path,
                    opened_from_instance_id,
                    mode,
                },
            );
        }
        HierarchyAction::UnpackPrefab { id, completely } => {
            let mode = if completely {
                "Completely"
            } else {
                "OutermostRoot"
            };
            bridge.send_command(
                NativeGuiCommand::PrefabUnpack {
                    id,
                    mode: mode.into(),
                },
                "Unpack Prefab",
                RefreshFlags::new(true, true, false),
            );
        }
        HierarchyAction::Reparent {
            drag_id,
            new_parent_id,
            sibling_index,
            expand_parent,
        } => {
            if expand_parent
                && let Some(pid) = new_parent_id.as_ref()
                && state.hierarchy_expanded.insert(pid.clone())
            {
                state.hierarchy_expanded_version = state.hierarchy_expanded_version.wrapping_add(1);
            }
            bridge.send_command(
                NativeGuiCommand::GameObjectModify {
                    id: drag_id,
                    name: None,
                    active: None,
                    tag: None,
                    layer: None,
                    is_static: None,
                    parent_id: Some(new_parent_id),
                    world_position_stays: Some(true),
                    sibling_index: sibling_index.map(|i| i as i32),
                    undo_group_name: None,
                },
                "Reorder / Reparent",
                RefreshFlags::new(true, true, false),
            );
        }
        HierarchyAction::InstantiatePrefab {
            asset_path,
            parent_id,
            scene,
        } => {
            if let Some(pid) = parent_id.as_ref()
                && state.hierarchy_expanded.insert(pid.clone())
            {
                state.hierarchy_expanded_version = state.hierarchy_expanded_version.wrapping_add(1);
            }
            bridge.send_command(
                NativeGuiCommand::PrefabInstantiate {
                    asset_path,
                    parent_id,
                    scene,
                    position: None,
                },
                "Instantiate Prefab",
                RefreshFlags::new(true, true, false),
            );
        }
        HierarchyAction::SaveScene {
            scene_ref,
            has_path,
        } => {
            if has_path {
                bridge.send_command(
                    NativeGuiCommand::SceneSave {
                        scene: Some(scene_ref),
                        path: None,
                    },
                    "Save Scene",
                    RefreshFlags::new(true, false, false),
                );
                state.toast("Scene saved");
            } else {
                let fallback = format!("Assets/{}.unity", sanitize_filename(&scene_ref));
                bridge.send_command(
                    NativeGuiCommand::SceneSave {
                        scene: Some(scene_ref),
                        path: Some(fallback.clone()),
                    },
                    "Save Scene",
                    RefreshFlags::new(true, false, true),
                );
                state.toast(format!("Saved scene to {fallback}"));
            }
        }
        HierarchyAction::SetActiveScene(scene_ref) => {
            bridge.send_command(
                NativeGuiCommand::SceneSetActive { scene: scene_ref },
                "Set Active Scene",
                RefreshFlags::new(true, false, false),
            );
        }
        HierarchyAction::CloseScene { scene_ref, remove } => {
            bridge.send_command(
                NativeGuiCommand::SceneClose {
                    scene: Some(scene_ref),
                    remove,
                },
                if remove {
                    "Remove Scene"
                } else {
                    "Unload Scene"
                },
                RefreshFlags::new(true, true, false),
            );
        }
    }
}

fn node_icon_and_color(node: &GameObjectNode, theme: &Theme) -> (IconKind, Color32) {
    if node.is_prefab_asset_missing {
        return (IconKind::Prefab, theme.sem_err);
    }
    if node.is_prefab_variant {
        return (IconKind::Prefab, Color32::from_rgb(138, 198, 255));
    }
    if node.is_prefab_instance {
        return (IconKind::Prefab, theme.sem_prefab);
    }
    let mut audio = false;
    let mut other = false;
    for comp in &node.components {
        match comp.short_name.as_str() {
            "Camera" => return (IconKind::Camera, theme.text_2),
            "Light" => return (IconKind::Light, theme.sem_warn),
            "AudioSource" => audio = true,
            "Transform" => {}
            _ => other = true,
        }
    }
    if audio && !other {
        (IconKind::Audio, theme.text_2)
    } else {
        (IconKind::Cube, theme.text_2)
    }
}

fn dim_color(c: Color32) -> Color32 {
    Color32::from_rgba_unmultiplied(c.r(), c.g(), c.b(), ((c.a() as f32) * 0.45) as u8)
}

fn scene_ref(scene: &SceneTree) -> String {
    if !scene.path.is_empty() {
        scene.path.clone()
    } else {
        scene.name.clone()
    }
}

fn scene_collapsed_key(scene: &SceneTree) -> String {
    format!("__scene_collapsed::{}", scene_ref(scene))
}

fn node_matches_query(node: &GameObjectNode, query: &str) -> bool {
    if node.name.to_ascii_lowercase().contains(query) {
        return true;
    }
    if !node.tag.is_empty()
        && node.tag != "Untagged"
        && node.tag.to_ascii_lowercase().contains(query)
    {
        return true;
    }
    node.components
        .iter()
        .any(|c| c.short_name.to_ascii_lowercase().contains(query))
}

fn collect_subtree_ids(node: &GameObjectNode) -> HashSet<String> {
    fn visit(n: &GameObjectNode, out: &mut HashSet<String>) {
        out.insert(n.id.clone());
        for c in &n.children {
            visit(c, out);
        }
    }
    let mut out = HashSet::new();
    visit(node, &mut out);
    out
}

fn sanitize_filename(name: &str) -> String {
    let cleaned: String = name
        .chars()
        .map(|c| {
            if c.is_ascii_alphanumeric() || c == '_' || c == '-' || c == ' ' {
                c
            } else {
                '_'
            }
        })
        .collect();
    let trimmed = cleaned.trim();
    if trimmed.is_empty() {
        "NewObject".into()
    } else {
        trimmed.to_string()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn make_go(id: &str, name: &str, children: Vec<GameObjectNode>) -> GameObjectNode {
        GameObjectNode {
            id: id.into(),
            name: name.into(),
            active_self: true,
            active_in_hierarchy: true,
            children,
            ..Default::default()
        }
    }

    #[test]
    fn large_hierarchy_cache_avoids_per_frame_rebuilds_and_filters_linearly() {
        let mut roots = Vec::with_capacity(50);
        for g in 0..50 {
            let children: Vec<GameObjectNode> = (0..49)
                .map(|c| {
                    let name = if g == 42 && c == 37 {
                        "SpecialBeaconTarget".to_string()
                    } else {
                        format!("Prop_{g}_{c}")
                    };
                    make_go(&format!("go:{g}:{c}"), &name, Vec::new())
                })
                .collect();
            roots.push(make_go(
                &format!("grp:{g}"),
                &format!("Group_{g}"),
                children,
            ));
        }
        let scenes = vec![SceneTree {
            name: "HugeScene".into(),
            path: "Assets/HugeScene.unity".into(),
            is_loaded: true,
            is_active: true,
            roots,
            ..Default::default()
        }];
        let mut expanded = HashSet::new();
        for g in 0..50 {
            expanded.insert(format!("grp:{g}"));
        }

        let mut cache = HierarchyFlatCache::default();
        for _ in 0..5 {
            cache.ensure_fresh(&scenes, 1, &expanded, 1, false, "");
        }
        // 1 scene header + 50 groups + 50*49 children = 2501 rows, built exactly once.
        assert_eq!(cache.rebuild_count, 1);
        assert_eq!(cache.rows.len(), 2501);
        assert_eq!(cache.visible_ids.len(), 2500);

        // Search query invalidates once and returns scene header + ancestor group + matching leaf.
        for _ in 0..5 {
            cache.ensure_fresh(&scenes, 1, &expanded, 1, false, "specialbeacon");
        }
        assert_eq!(cache.rebuild_count, 2);
        assert_eq!(cache.rows.len(), 3);
        assert_eq!(cache.visible_ids, vec!["grp:42", "go:42:37"]);

        // Clearing search and collapsing one group invalidates via expanded_version.
        expanded.remove("grp:0");
        cache.ensure_fresh(&scenes, 1, &expanded, 2, false, "");
        assert_eq!(cache.rebuild_count, 3);
        assert_eq!(cache.rows.len(), 2501 - 49);
    }
}
