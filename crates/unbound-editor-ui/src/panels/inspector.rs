//! Unity-style Inspector panel supporting single & multi-object GameObject headers,
//! Normal/Debug mode, `StaticEditorFlags` bitmask dropdown, icon preset picker, Prefab
//! instance bars & overrides, collapsible Component cards with Unity-ordered headers,
//! true `ComponentReset`, `Paste Component As New`, `Find References In Scene`,
//! C# `[CustomEditor]` IMGUI/UI Toolkit streams, Material sub-inspectors, real
//! `TypeCache`-backed fuzzy `Add Component` anchored popup, and Asset inspection.

use crate::{
    bridge::{EditorBridge, NativeGuiCommand, NativeGuiRequest, RefreshFlags},
    imgui_stream,
    layout::EditorTab,
    panels::{
        builtin_inspectors,
        property_drawers::{self, InspectorDragPayload, ObjectPingRequest, PropTarget},
    },
    state::{
        ComponentCatalogItem, ComponentSummary, EditorState, GameObjectNode,
        PendingChildrenConfirm, ProjectSettingsSection, SerializedProp,
    },
    theme::Theme,
    widgets::{self, IconKind},
};
use egui::{Color32, FontId, Margin, RichText, Sense, Stroke, Ui, pos2, vec2};
use serde_json::Value;
use std::{
    collections::{BTreeMap, HashMap, HashSet},
    time::Instant,
};

/// Unity `6000.0` `StaticEditorFlags` bitmask entries shown in the Inspector Static dropdown.
pub const STATIC_EDITOR_FLAGS: &[(&str, u32)] = &[
    ("Contribute GI", 1 << 0),
    ("Occluder Static", 1 << 1),
    ("Batching Static", 1 << 2),
    ("Occludee Static", 1 << 4),
    ("Reflection Probe Static", 1 << 6),
];

/// Mask covering all active Unity `6000.0` `StaticEditorFlags` bits.
pub const ALL_STATIC_EDITOR_FLAGS: u32 = (1 << 0) | (1 << 1) | (1 << 2) | (1 << 4) | (1 << 6);

/// Unity's 8 label / diamond icon palette colors (Gray, Blue, Teal, Green, Yellow, Orange, Red, Purple).
const OBJECT_ICON_COLORS: [(&str, Color32); 8] = [
    ("Gray", Color32::from_rgb(156, 163, 175)),
    ("Blue", Color32::from_rgb(59, 130, 246)),
    ("Teal", Color32::from_rgb(20, 184, 166)),
    ("Green", Color32::from_rgb(34, 197, 94)),
    ("Yellow", Color32::from_rgb(234, 179, 8)),
    ("Orange", Color32::from_rgb(249, 115, 22)),
    ("Red", Color32::from_rgb(239, 68, 68)),
    ("Purple", Color32::from_rgb(168, 85, 247)),
];

/// Fallback catalog used only before the first `ComponentCatalogGet` response arrives.
const FALLBACK_COMPONENT_CATALOG: &[(&str, &[&str])] = &[
    (
        "Physics",
        &[
            "Rigidbody",
            "BoxCollider",
            "SphereCollider",
            "CapsuleCollider",
            "MeshCollider",
            "CharacterController",
        ],
    ),
    (
        "Rendering",
        &[
            "MeshFilter",
            "MeshRenderer",
            "SkinnedMeshRenderer",
            "Camera",
            "Light",
            "SpriteRenderer",
            "LineRenderer",
            "TrailRenderer",
        ],
    ),
    ("Audio", &["AudioSource", "AudioListener"]),
    (
        "UI",
        &[
            "Canvas",
            "CanvasScaler",
            "GraphicRaycaster",
            "Image",
            "RawImage",
            "Text",
            "Button",
        ],
    ),
    ("Effects", &["ParticleSystem", "Animator", "Animation"]),
    ("Navigation", &["NavMeshAgent", "NavMeshObstacle"]),
];

/// Tri-state enabled value across a multi-object shared component group.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(crate) enum EnabledGroupState {
    NotToggleable,
    Uniform(bool),
    Mixed,
}

/// Shared component aligned across 1 or more selected GameObjects.
pub(crate) struct SharedComponentGroup<'a> {
    pub primary: &'a ComponentSummary,
    pub primary_index: usize,
    pub comp_ids: Vec<String>,
    pub enabled_state: EnabledGroupState,
}

/// Computes the intersection of components present on ALL selected GameObjects (matching by
/// component `type_name` and occurrence index, preserving the primary GameObject's order).
pub(crate) fn collect_shared_component_groups<'a>(
    nodes: &'a [GameObjectNode],
) -> Vec<SharedComponentGroup<'a>> {
    let Some(first) = nodes.first() else {
        return Vec::new();
    };
    if nodes.len() == 1 {
        return first
            .components
            .iter()
            .enumerate()
            .map(|(idx, c)| SharedComponentGroup {
                primary: c,
                primary_index: idx,
                comp_ids: vec![c.id.clone()],
                enabled_state: match c.enabled {
                    Some(b) => EnabledGroupState::Uniform(b),
                    None => EnabledGroupState::NotToggleable,
                },
            })
            .collect();
    }

    let mut out = Vec::new();
    let mut type_occurrence: HashMap<&str, usize> = HashMap::new();
    for (idx, c) in first.components.iter().enumerate() {
        let occ = {
            let entry = type_occurrence.entry(c.type_name.as_str()).or_insert(0);
            let cur = *entry;
            *entry += 1;
            cur
        };

        let mut matched_ids = Vec::with_capacity(nodes.len());
        matched_ids.push(c.id.clone());
        let mut enabled_state = match c.enabled {
            Some(b) => EnabledGroupState::Uniform(b),
            None => EnabledGroupState::NotToggleable,
        };
        let mut all_present = true;

        for other in &nodes[1..] {
            let found = other
                .components
                .iter()
                .filter(|oc| oc.type_name == c.type_name)
                .nth(occ);
            if let Some(oc) = found {
                matched_ids.push(oc.id.clone());
                enabled_state = match (enabled_state, oc.enabled) {
                    (EnabledGroupState::Uniform(a), Some(b)) if a == b => {
                        EnabledGroupState::Uniform(a)
                    }
                    (EnabledGroupState::Uniform(_), Some(_))
                    | (EnabledGroupState::Mixed, Some(_)) => EnabledGroupState::Mixed,
                    _ => EnabledGroupState::NotToggleable,
                };
            } else {
                all_present = false;
                break;
            }
        }

        if all_present {
            out.push(SharedComponentGroup {
                primary: c,
                primary_index: idx,
                comp_ids: matched_ids,
                enabled_state,
            });
        }
    }
    out
}

/// Computes `(set_mask, clear_mask)` when toggling a `StaticEditorFlags` bit across 1+ objects.
/// If the bit is currently set on ALL selected objects (`(and_mask & bit) != 0`), clears it;
/// otherwise (unset on all or mixed), sets it on all selected objects.
pub fn static_editor_flags_toggle_masks(and_mask: u32, _or_mask: u32, bit: u32) -> (u32, u32) {
    if (and_mask & bit) == bit {
        (0, bit)
    } else {
        (bit, 0)
    }
}

/// Fuzzy match score for the `Add Component` popup (higher = better match, `None` = no match).
/// Ranks exact match > prefix > camelCase initials > substring > ordered fuzzy subsequence.
pub fn fuzzy_score_component(query: &str, item: &ComponentCatalogItem) -> Option<i32> {
    let q = query.trim().to_ascii_lowercase();
    if q.is_empty() {
        return Some(0);
    }
    let name_l = item.display_name.to_ascii_lowercase();
    let type_l = item.type_name.to_ascii_lowercase();
    let path_l = item.menu_path.to_ascii_lowercase();

    if name_l == q || type_l == q {
        return Some(10_000 - item.display_name.len() as i32);
    }
    if name_l.starts_with(&q) || type_l.starts_with(&q) {
        return Some(8_000 - item.display_name.len() as i32);
    }

    // CamelCase / word-boundary initials match (e.g. "bc" -> "BoxCollider", "mr" -> "MeshRenderer")
    let mut prev_char: Option<char> = None;
    let initials: String = item
        .display_name
        .chars()
        .filter(|&ch| {
            let keep = prev_char.is_none()
                || ch.is_uppercase()
                || matches!(prev_char, Some(' ' | '_' | '/'));
            prev_char = Some(ch);
            keep
        })
        .map(|ch| ch.to_ascii_lowercase())
        .collect();
    if !initials.is_empty() && initials.starts_with(&q) {
        return Some(7_000 - item.display_name.len() as i32);
    }

    if let Some(pos) = name_l.find(&q) {
        return Some(5_000 - (pos as i32) * 10 - item.display_name.len() as i32);
    }
    if let Some(pos) = type_l.find(&q) {
        return Some(4_500 - (pos as i32) * 10 - item.type_name.len() as i32);
    }
    if let Some(pos) = path_l.find(&q) {
        return Some(3_000 - (pos as i32) * 5 - item.menu_path.len() as i32);
    }

    // Ordered fuzzy subsequence match on display_name
    let mut q_chars = q.chars().peekable();
    let mut consecutive = 0i32;
    let mut score = 1_000i32;
    for (idx, ch) in name_l.chars().enumerate() {
        if q_chars.peek() == Some(&ch) {
            q_chars.next();
            consecutive += 1;
            score += 20 + consecutive * 15 - (idx as i32);
        } else {
            consecutive = 0;
        }
    }
    if q_chars.peek().is_none() {
        return Some(score.max(1));
    }
    None
}

/// Applies keyboard `Up`/`Down`/`Enter`/`Escape` navigation to an item list of length `count`.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum PopupKeyAction {
    None,
    Select(usize),
    Close,
}

pub fn step_popup_keyboard_nav(
    selected_idx: &mut usize,
    count: usize,
    up: bool,
    down: bool,
    enter: bool,
    escape: bool,
) -> PopupKeyAction {
    if escape {
        return PopupKeyAction::Close;
    }
    if count == 0 {
        *selected_idx = 0;
        return PopupKeyAction::None;
    }
    if *selected_idx >= count {
        *selected_idx = count - 1;
    }
    if down {
        *selected_idx = (*selected_idx + 1) % count;
    }
    if up {
        *selected_idx = if *selected_idx == 0 {
            count - 1
        } else {
            *selected_idx - 1
        };
    }
    if enter {
        return PopupKeyAction::Select(*selected_idx);
    }
    PopupKeyAction::None
}

pub(crate) fn toggle_lock(state: &mut EditorState) {
    state.inspector_locked_id = if state.inspector_lock {
        None
    } else {
        state.effective_inspected_go_id().map(str::to_owned)
    };
    state.inspector_lock = state.inspector_locked_id.is_some();
    state.inspector_dirty = true;
}

pub(crate) fn header_controls(ui: &mut Ui, state: &mut EditorState) {
    let theme = state.theme.clone();
    if state.inspector_debug_mode {
        widgets::pill_badge(
            ui,
            theme.sem_warn.linear_multiply(0.22),
            theme.sem_warn,
            theme.sem_warn.linear_multiply(0.55),
            "Debug",
            true,
        );
    }
    if widgets::small_action(
        ui,
        &theme,
        if state.inspector_lock {
            IconKind::Lock
        } else {
            IconKind::Unlock
        },
        "Lock Inspector to selection",
        state.inspector_lock,
    )
    .clicked()
    {
        toggle_lock(state);
    }
    if widgets::small_action(ui, &theme, IconKind::Refresh, "Refresh Inspector", false).clicked() {
        state.inspector_dirty = true;
    }
    let menu_btn = widgets::small_action(
        ui,
        &theme,
        IconKind::DotsVertical,
        "Inspector Mode (Normal / Debug)",
        state.inspector_debug_mode,
    );
    egui::Popup::menu(&menu_btn).show(|ui| {
        if ui
            .selectable_label(!state.inspector_debug_mode, "Normal")
            .clicked()
        {
            if state.inspector_debug_mode {
                state.inspector_debug_mode = false;
                state.inspector_dirty = true;
            }
            ui.close();
        }
        if ui
            .selectable_label(state.inspector_debug_mode, "Debug")
            .clicked()
        {
            if !state.inspector_debug_mode {
                state.inspector_debug_mode = true;
                state.inspector_dirty = true;
            }
            ui.close();
        }
    });
}

pub fn show(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    // Expose active Hierarchy / Project drag payload to ObjectField drawers for this frame.
    let drag_payload = if let Some(ref drag_id) = state.hierarchy_drag_id {
        state
            .find_gameobject(drag_id)
            .map(|go| InspectorDragPayload::HierarchyObject {
                id: go.id.clone(),
                name: go.name.clone(),
                component_short_names: go.components.iter().map(|c| c.short_name.clone()).collect(),
                component_full_names: go.components.iter().map(|c| c.type_name.clone()).collect(),
            })
    } else if let Some(ref sub) = state.project_drag_sub_asset {
        Some(InspectorDragPayload::ProjectSubAsset {
            object_id: sub.object_id.clone(),
            path: sub.asset_path.clone(),
            name: sub.name.clone(),
            asset_type: sub.type_name.clone(),
            short_type: sub.short_type.clone(),
        })
    } else if let Some(ref drag_path) = state.project_drag_asset {
        let (asset_type, short_type) = state
            .find_asset_by_path(drag_path)
            .map(|a| (a.asset_type.clone(), a.short_type.clone()))
            .unwrap_or_else(|| ("Object".into(), "Object".into()));
        Some(InspectorDragPayload::ProjectAsset {
            path: drag_path.clone(),
            asset_type,
            short_type,
        })
    } else {
        None
    };
    property_drawers::set_frame_drag_payload(ui.ctx(), drag_payload);

    let inspected_gos: Vec<GameObjectNode> = state
        .effective_inspected_go_ids()
        .iter()
        .filter_map(|id| state.find_gameobject(id).cloned())
        .collect();

    let preview_asset_path = if inspected_gos.is_empty() {
        state
            .selected_asset_path
            .as_ref()
            .filter(|p| super::preview_pane::asset_has_preview_pane(state, p))
            .cloned()
    } else {
        None
    };

    let avail_total_h = ui.available_height().max(220.0);
    let scroll_max_h = if preview_asset_path.is_some() {
        let reserved = if state.asset_preview.expanded {
            let max_pv = (avail_total_h - 140.0).clamp(
                crate::state::AssetPreviewState::MIN_HEIGHT,
                crate::state::AssetPreviewState::MAX_HEIGHT,
            );
            state
                .asset_preview
                .height
                .clamp(crate::state::AssetPreviewState::MIN_HEIGHT, max_pv)
                + 8.0
        } else {
            32.0
        };
        (avail_total_h - reserved).max(110.0)
    } else {
        avail_total_h
    };

    let staged = inspected_gos.is_empty()
        && state
            .selected_asset_path
            .as_deref()
            .is_some_and(|path| super::asset_inspectors::has_staged_settings(state, path));
    let mut scroll = egui::ScrollArea::vertical()
        .id_salt("inspector_main_scroll")
        .auto_shrink([false, false]);
    if staged {
        scroll = scroll.max_height((scroll_max_h - 42.).max(60.));
    } else if preview_asset_path.is_some() {
        scroll = scroll.max_height(scroll_max_h);
    }

    scroll.show(ui, |ui| {
        let avail_w = ui.available_width().max(120.0);
        ui.set_max_width(avail_w);
        egui::Frame::NONE.inner_margin(Margin::ZERO).show(ui, |ui| {
            let inner_w = avail_w;
            ui.set_min_width(inner_w);
            ui.set_max_width(inner_w);
            ui.spacing_mut().item_spacing.y = 4.0;
            if !inspected_gos.is_empty() {
                show_gameobject_inspector(ui, state, bridge, &theme, &inspected_gos);
            } else if let Some(asset_path) = state.selected_asset_path.clone() {
                show_asset_inspector(ui, state, bridge, &theme, &asset_path);
            } else {
                ui.add_space(36.0);
                ui.vertical_centered(|ui| {
                    widgets::icon_widget(ui, 28.0, IconKind::Cube, theme.text_3);
                    ui.add_space(8.0);
                    ui.label(
                        RichText::new("Nothing Selected")
                            .size(12.5)
                            .strong()
                            .color(theme.text_2),
                    );
                    ui.add(
                        egui::Label::new(
                            RichText::new(
                                "Select a GameObject in Hierarchy or an Asset in Project.",
                            )
                            .size(11.0)
                            .color(theme.text_3),
                        )
                        .wrap(),
                    );
                });
            }

            // Inline Find References In Scene results card (if active)
            show_find_references_card(ui, state, bridge, &theme);
        });
    });

    if staged
        && let Some(path) = state.selected_asset_path.clone()
        && super::asset_inspectors::has_staged_settings(state, &path)
    {
        super::asset_inspectors::show_revert_apply_bar(ui, state, bridge, &theme, &path);
    }
    // Resizable Live GPU Bottom Preview Pane docked at the bottom of the Inspector.
    if let Some(asset_path) = preview_asset_path {
        super::preview_pane::show(ui, state, bridge, &theme, &asset_path, avail_total_h);
    }

    // Process ObjectField ping clicks and drop consumption.
    let (ping_req, drop_consumed) = property_drawers::take_frame_object_field_events(ui.ctx());
    if drop_consumed {
        state.project_drag_asset = None;
        state.project_drag_sub_asset = None;
        state.hierarchy_drag_id = None;
    }
    if let Some(ping) = ping_req {
        handle_object_ping(state, ping);
    }

    // Recursive children confirmation modal (Layer / StaticEditorFlags)
    show_children_confirm_modal(ui.ctx(), state, bridge, &theme);
}

fn handle_object_ping(state: &mut EditorState, ping: ObjectPingRequest) {
    match ping {
        ObjectPingRequest::AssetPath { path, name } => {
            if let Some((parent, _)) = path.rsplit_once('/') {
                state.project_current_folder = parent.to_string();
                let mut cur = String::new();
                for seg in parent.split('/') {
                    if !cur.is_empty() {
                        cur.push('/');
                    }
                    cur.push_str(seg);
                    if state.project_expanded_folders.insert(cur.clone()) {
                        state.project_expanded_version =
                            state.project_expanded_version.wrapping_add(1);
                    }
                }
            }
            state.project_ping_path = Some((path.clone(), Instant::now()));
            state.open_tab(EditorTab::Project);
            state.toast(format!("Pinged {name}"));
        }
        ObjectPingRequest::SceneInstance { instance_id, name } => {
            let target_go_id = state
                .all_gameobjects_flat()
                .into_iter()
                .find(|go| {
                    go.instance_id == instance_id
                        || go.components.iter().any(|c| {
                            crate::bridge::parse_instance_id_from_handle(&c.id)
                                == Some(instance_id as i32)
                        })
                })
                .map(|go| go.id.clone());
            if let Some(go_id) = target_go_id {
                state.reveal_in_hierarchy(&go_id);
                state.hierarchy_ping_id = Some((go_id, Instant::now()));
                state.open_tab(EditorTab::Hierarchy);
                state.toast(format!("Pinged {name}"));
            }
        }
    }
}

fn show_find_references_card(
    ui: &mut Ui,
    state: &mut EditorState,
    bridge: &EditorBridge,
    theme: &Theme,
) {
    let Some((label, matches)) = state.inspector_find_refs_results.clone() else {
        return;
    };
    let mut close = false;
    let mut select_id: Option<String> = None;

    ui.add_space(6.0);
    egui::Frame::NONE
        .fill(theme.elevated)
        .stroke(Stroke::new(1.0, theme.sem_prefab.linear_multiply(0.5)))
        .corner_radius(theme.small_radius())
        .inner_margin(Margin::same(8))
        .show(ui, |ui| {
            ui.horizontal(|ui| {
                ui.label(
                    RichText::new(format!("References to {label} ({})", matches.len()))
                        .size(11.0)
                        .strong()
                        .color(theme.sem_prefab),
                );
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    if ui.small_button("×").clicked() {
                        close = true;
                    }
                });
            });
            ui.separator();
            for m in &matches {
                if ui
                    .add(
                        egui::Button::new(
                            RichText::new(format!(
                                "{}  ({}.{})",
                                m.path, m.component_name, m.property_path
                            ))
                            .size(10.5)
                            .color(theme.text),
                        )
                        .frame(false),
                    )
                    .clicked()
                {
                    select_id = Some(m.id.clone());
                }
            }
        });

    if close {
        state.inspector_find_refs_results = None;
    }
    if let Some(id) = select_id {
        state.reveal_in_hierarchy(&id);
        state.selected_ids = vec![id.clone()];
        state.active_selection_id = Some(id.clone());
        bridge.send_command(
            NativeGuiCommand::EditorSelectionSet {
                clear: false,
                ids: vec![id],
                active_id: None,
            },
            "Select Referencing Object",
            RefreshFlags::new(false, true, false),
        );
    }
}

fn show_children_confirm_modal(
    ctx: &egui::Context,
    state: &mut EditorState,
    bridge: &EditorBridge,
    theme: &Theme,
) {
    let Some(pending) = state.pending_children_confirm.clone() else {
        return;
    };
    let (title, body) = match &pending {
        PendingChildrenConfirm::Layer { layer_name, .. } => (
            "Change Layer",
            format!("Do you want to set layer to {layer_name} for all child objects as well?"),
        ),
        PendingChildrenConfirm::StaticFlags { label, .. } => (
            "Change Static Flags",
            format!("Do you want to update {label} for all child objects as well?"),
        ),
    };

    let mut decision: Option<Option<bool>> = None;
    egui::Window::new(title)
        .id(egui::Id::NULL.with("unbound_children_confirm_modal"))
        .collapsible(false)
        .resizable(false)
        .anchor(egui::Align2::CENTER_CENTER, vec2(0.0, 0.0))
        .show(ctx, |ui| {
            ui.set_max_width(340.0);
            ui.label(RichText::new(&body).size(11.5).color(theme.text));
            ui.add_space(10.0);
            ui.horizontal(|ui| {
                if ui.button("Yes, change children").clicked() {
                    decision = Some(Some(true));
                }
                if ui.button("No, this object only").clicked() {
                    decision = Some(Some(false));
                }
                if ui.button("Cancel").clicked() {
                    decision = Some(None);
                }
            });
        });

    if let Some(choice) = decision {
        state.pending_children_confirm = None;
        if let Some(apply_to_children) = choice {
            match pending {
                PendingChildrenConfirm::Layer { go_ids, layer, .. } => {
                    bridge.send_command(
                        NativeGuiCommand::MultiGameObjectModify {
                            ids: go_ids,
                            name: None,
                            active: None,
                            tag: None,
                            layer: Some(layer),
                            static_flags_set_mask: 0,
                            static_flags_clear_mask: 0,
                            apply_to_children,
                            undo_group_name: Some("Change Layer".into()),
                        },
                        "Change Layer",
                        RefreshFlags::new(true, true, false),
                    );
                }
                PendingChildrenConfirm::StaticFlags {
                    go_ids,
                    set_mask,
                    clear_mask,
                    label,
                } => {
                    bridge.send_command(
                        NativeGuiCommand::MultiGameObjectModify {
                            ids: go_ids,
                            name: None,
                            active: None,
                            tag: None,
                            layer: None,
                            static_flags_set_mask: set_mask,
                            static_flags_clear_mask: clear_mask,
                            apply_to_children,
                            undo_group_name: Some(format!("Change {label}")),
                        },
                        format!("Change {label}"),
                        RefreshFlags::new(true, true, false),
                    );
                }
            }
        }
    }
}

fn show_gameobject_inspector(
    ui: &mut Ui,
    state: &mut EditorState,
    bridge: &EditorBridge,
    theme: &Theme,
    nodes: &[GameObjectNode],
) {
    let node = &nodes[0];
    let go_id = node.id.clone();
    let all_go_ids: Vec<String> = nodes.iter().map(|n| n.id.clone()).collect();
    let extra_go_ids: &[String] = if all_go_ids.len() > 1 {
        &all_go_ids[1..]
    } else {
        &[]
    };
    let is_multi = nodes.len() > 1;
    let any_has_children = nodes.iter().any(|n| !n.children.is_empty());

    let active_mixed = is_multi && nodes[1..].iter().any(|n| n.active_self != node.active_self);
    let name_mixed = is_multi && nodes[1..].iter().any(|n| n.name != node.name);
    let tag_mixed = is_multi && nodes[1..].iter().any(|n| n.tag != node.tag);
    let layer_mixed = is_multi && nodes[1..].iter().any(|n| n.layer != node.layer);

    let tf_snap = state
        .inspected_transform
        .as_ref()
        .filter(|t| t.go_id == go_id)
        .cloned();
    let (static_and, static_or, icon_preset_id) = if let Some(ref tf) = tf_snap {
        (tf.static_flags_and, tf.static_flags_or, tf.icon_preset_id)
    } else {
        let all_st = nodes.iter().all(|n| n.is_static);
        let any_st = nodes.iter().any(|n| n.is_static);
        (
            if all_st { ALL_STATIC_EDITOR_FLAGS } else { 0 },
            if any_st { ALL_STATIC_EDITOR_FLAGS } else { 0 },
            -1,
        )
    };
    let static_all_on = (static_and & ALL_STATIC_EDITOR_FLAGS) == ALL_STATIC_EDITOR_FLAGS;
    let static_any_on = (static_or & ALL_STATIC_EDITOR_FLAGS) != 0;
    let static_mixed = static_any_on && !static_all_on;

    // 1. GameObject Header
    let card_avail_w = ui.available_width().max(120.0);
    ui.painter().rect_filled(
        egui::Rect::from_min_size(
            ui.cursor().min,
            vec2(card_avail_w, crate::theme::BAR_HEIGHT),
        ),
        0.,
        theme.panel_alt,
    );
    egui::Frame::NONE
        .inner_margin(Margin {
            bottom: 4,
            ..Margin::symmetric(10, 6)
        })
        .show(ui, |ui| {
            let inner_w = (card_avail_w - 20.0).max(100.0);
            ui.set_min_width(inner_w);
            ui.set_max_width(inner_w);
            ui.spacing_mut().item_spacing.y = 6.0;
            ui.spacing_mut().button_padding.y = 2.;

            // Row 1: Icon selector | Active checkbox | Name field | Static checkbox + StaticEditorFlags dropdown
            ui.horizontal(|ui| {
                ui.set_max_width(inner_w);
                ui.spacing_mut().item_spacing.x = 5.0;

                // Clickable Object Icon selector
                let (ico, ico_col) = if icon_preset_id >= 0 && icon_preset_id < 16 {
                    let col = OBJECT_ICON_COLORS[(icon_preset_id as usize) % 8].1;
                    (IconKind::Cube, col)
                } else if node.is_prefab_instance {
                    (IconKind::Prefab, theme.sem_prefab)
                } else {
                    (IconKind::Cube, theme.text_2)
                };
                let icon_btn = widgets::icon_widget(ui, 21.0, ico, ico_col)
                    .interact(Sense::click())
                    .on_hover_text("Select GameObject Icon");
                if icon_preset_id >= 0 && icon_preset_id < 16 {
                    let badge_r = egui::Rect::from_min_size(
                        icon_btn.rect.right_bottom() - vec2(7.0, 7.0),
                        vec2(6.0, 6.0),
                    );
                    ui.painter().circle_filled(
                        badge_r.center(),
                        3.0,
                        OBJECT_ICON_COLORS[(icon_preset_id as usize) % 8].1,
                    );
                }
                egui::Popup::menu(&icon_btn).show(|ui| {
                    ui.set_min_width(180.0);
                    ui.label(
                        RichText::new("Select Icon")
                            .size(10.5)
                            .strong()
                            .color(theme.text_2),
                    );
                    ui.add_space(4.0);
                    if ui
                        .selectable_label(icon_preset_id == -1, "None (Default)")
                        .clicked()
                    {
                        bridge.send_command(
                            NativeGuiCommand::ObjectIconSet {
                                target_ids: all_go_ids.clone(),
                                preset_id: -1,
                                asset_path: None,
                            },
                            "Clear Object Icon",
                            RefreshFlags::new(false, true, false),
                        );
                        ui.close();
                    }
                    ui.separator();
                    ui.label(RichText::new("Label Icons").size(9.5).color(theme.text_3));
                    ui.horizontal_wrapped(|ui| {
                        for (idx, (cname, col)) in OBJECT_ICON_COLORS.iter().enumerate() {
                            let (r, resp) =
                                ui.allocate_exact_size(vec2(18.0, 14.0), Sense::click());
                            ui.painter().rect_filled(r, 3.0, *col);
                            if icon_preset_id == idx as i32 {
                                ui.painter().rect_stroke(
                                    r,
                                    3.0,
                                    Stroke::new(1.5, Color32::WHITE),
                                    egui::StrokeKind::Inside,
                                );
                            }
                            if resp.on_hover_text(format!("{cname} Label")).clicked() {
                                bridge.send_command(
                                    NativeGuiCommand::ObjectIconSet {
                                        target_ids: all_go_ids.clone(),
                                        preset_id: idx as i32,
                                        asset_path: None,
                                    },
                                    "Set Object Icon",
                                    RefreshFlags::new(false, true, false),
                                );
                                ui.close();
                            }
                        }
                    });
                    ui.add_space(4.0);
                    ui.label(RichText::new("Diamond Icons").size(9.5).color(theme.text_3));
                    ui.horizontal_wrapped(|ui| {
                        for (idx, (cname, col)) in OBJECT_ICON_COLORS.iter().enumerate() {
                            let preset = (idx + 8) as i32;
                            let (r, resp) =
                                ui.allocate_exact_size(vec2(16.0, 16.0), Sense::click());
                            let c = r.center();
                            let pts = vec![
                                pos2(c.x, r.top() + 1.0),
                                pos2(r.right() - 1.0, c.y),
                                pos2(c.x, r.bottom() - 1.0),
                                pos2(r.left() + 1.0, c.y),
                            ];
                            ui.painter().add(egui::Shape::convex_polygon(
                                pts,
                                *col,
                                if icon_preset_id == preset {
                                    Stroke::new(1.2, Color32::WHITE)
                                } else {
                                    Stroke::NONE
                                },
                            ));
                            if resp.on_hover_text(format!("{cname} Diamond")).clicked() {
                                bridge.send_command(
                                    NativeGuiCommand::ObjectIconSet {
                                        target_ids: all_go_ids.clone(),
                                        preset_id: preset,
                                        asset_path: None,
                                    },
                                    "Set Object Icon",
                                    RefreshFlags::new(false, true, false),
                                );
                                ui.close();
                            }
                        }
                    });
                });

                // Active checkbox (mixed-value capable)
                let mut active = node.active_self;
                if widgets::checkbox_mixed(ui, theme, &mut active, active_mixed, "")
                    .on_hover_text("Active Self")
                    .changed()
                {
                    bridge.send_command(
                        NativeGuiCommand::MultiGameObjectModify {
                            ids: all_go_ids.clone(),
                            name: None,
                            active: Some(active),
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

                // Name field (multi-object shows "N GameObjects" hint when names differ)
                let edit_key = if is_multi {
                    format!(
                        "multi:{}:{}:{}:{}",
                        nodes.len(),
                        go_id,
                        name_mixed as u8,
                        if name_mixed { "" } else { node.name.as_str() }
                    )
                } else {
                    format!("{}:{}", go_id, node.name)
                };
                let name_edit_id = ui.make_persistent_id(("inspector_go_name", &go_id));
                let is_name_focused = ui.memory(|m| m.has_focus(name_edit_id));
                let needs_sync = !is_name_focused
                    && state
                        .inspector_name_edit
                        .as_ref()
                        .is_none_or(|(id, _)| id != &edit_key);
                if needs_sync {
                    state.inspector_name_edit = Some((
                        edit_key,
                        if name_mixed {
                            String::new()
                        } else {
                            node.name.clone()
                        },
                    ));
                }
                if let Some((_, ref mut name_buf)) = state.inspector_name_edit {
                    let name_w = (ui.available_width() - 80.0).max(40.0);
                    let mut edit = egui::TextEdit::singleline(name_buf)
                        .id(name_edit_id)
                        .desired_width(name_w)
                        .clip_text(true)
                        .font(FontId::proportional(12.0));
                    if name_mixed {
                        edit = edit.hint_text(format!("— ({} GameObjects)", nodes.len()));
                    }
                    let resp = ui.add(edit);
                    let enter = resp.has_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter));
                    if (resp.lost_focus() || enter)
                        && !name_buf.trim().is_empty()
                        && (name_mixed || name_buf.trim() != node.name)
                    {
                        let trimmed = name_buf.trim().to_string();
                        bridge.send_command(
                            NativeGuiCommand::MultiGameObjectModify {
                                ids: all_go_ids.clone(),
                                name: Some(trimmed),
                                active: None,
                                tag: None,
                                layer: None,
                                static_flags_set_mask: 0,
                                static_flags_clear_mask: 0,
                                apply_to_children: false,
                                undo_group_name: Some("Rename GameObject".into()),
                            },
                            "Rename GameObject",
                            RefreshFlags::new(true, true, false),
                        );
                    }
                }

                // Static checkbox + StaticEditorFlags split dropdown
                let mut is_static = static_all_on;
                if widgets::checkbox_mixed(ui, theme, &mut is_static, static_mixed, "Static")
                    .on_hover_text("Toggle all StaticEditorFlags")
                    .changed()
                {
                    let (set_mask, clear_mask) = if is_static {
                        (i32::MAX as u32, 0)
                    } else {
                        (0, u32::MAX)
                    };
                    if any_has_children {
                        state.pending_children_confirm =
                            Some(PendingChildrenConfirm::StaticFlags {
                                go_ids: all_go_ids.clone(),
                                set_mask,
                                clear_mask,
                                label: "Static Flags".into(),
                            });
                    } else {
                        bridge.send_command(
                            NativeGuiCommand::MultiGameObjectModify {
                                ids: all_go_ids.clone(),
                                name: None,
                                active: None,
                                tag: None,
                                layer: None,
                                static_flags_set_mask: set_mask,
                                static_flags_clear_mask: clear_mask,
                                apply_to_children: false,
                                undo_group_name: Some("Toggle Static".into()),
                            },
                            "Toggle Static",
                            RefreshFlags::new(true, true, false),
                        );
                    }
                }

                let flags_btn = widgets::icon_widget(ui, 13.0, IconKind::ChevronDown, theme.text_2)
                    .interact(Sense::click())
                    .on_hover_text("StaticEditorFlags");
                egui::Popup::menu(&flags_btn).show(|ui| {
                    ui.set_min_width(170.0);
                    let mut chosen: Option<(u32, u32, String)> = None;
                    if ui.selectable_label(!static_any_on, "Nothing").clicked() {
                        chosen = Some((0, u32::MAX, "Static Flags".into()));
                        ui.close();
                    }
                    if ui.selectable_label(static_all_on, "Everything").clicked() {
                        chosen = Some((i32::MAX as u32, 0, "Static Flags".into()));
                        ui.close();
                    }
                    ui.separator();
                    for &(flag_name, bit) in STATIC_EDITOR_FLAGS {
                        let all_set = (static_and & bit) == bit;
                        let any_set = (static_or & bit) != 0;
                        let mut val = all_set;
                        if widgets::checkbox_mixed(
                            ui,
                            theme,
                            &mut val,
                            any_set && !all_set,
                            flag_name,
                        )
                        .changed()
                        {
                            let (sm, cm) =
                                static_editor_flags_toggle_masks(static_and, static_or, bit);
                            chosen = Some((sm, cm, flag_name.into()));
                        }
                    }
                    if let Some((set_mask, clear_mask, lbl)) = chosen {
                        if any_has_children {
                            state.pending_children_confirm =
                                Some(PendingChildrenConfirm::StaticFlags {
                                    go_ids: all_go_ids.clone(),
                                    set_mask,
                                    clear_mask,
                                    label: lbl,
                                });
                        } else {
                            bridge.send_command(
                                NativeGuiCommand::MultiGameObjectModify {
                                    ids: all_go_ids.clone(),
                                    name: None,
                                    active: None,
                                    tag: None,
                                    layer: None,
                                    static_flags_set_mask: set_mask,
                                    static_flags_clear_mask: clear_mask,
                                    apply_to_children: false,
                                    undo_group_name: Some(format!("Change {lbl}")),
                                },
                                format!("Change {lbl}"),
                                RefreshFlags::new(true, true, false),
                            );
                        }
                    }
                });
            });

            // Row 2: Tag dropdown (+ Add Tag...) | Layer dropdown (+ Add Layer...)
            let tags = collect_all_tags(state);
            let layers = state.available_layers();
            let cur_layer_name = if layer_mixed {
                "—".to_string()
            } else {
                state.layer_name(node.layer)
            };
            let cur_tag_label = if tag_mixed { "—" } else { node.tag.as_str() };

            ui.horizontal(|ui| {
                ui.set_max_width(inner_w);
                ui.spacing_mut().item_spacing.x = 7.;
                let layer_w = ui
                    .painter()
                    .layout_no_wrap(
                        "Layer".into(),
                        FontId::proportional(crate::theme::LABEL_FONT),
                        theme.text_2,
                    )
                    .size()
                    .x;
                ui.label(
                    RichText::new("Tag")
                        .size(crate::theme::LABEL_FONT)
                        .color(theme.text),
                );
                let combo_w = ((ui.available_width() - layer_w - 2. * ui.spacing().item_spacing.x)
                    * 0.5)
                    .floor()
                    .max(48.);
                egui::ComboBox::from_id_salt(("insp_tag", &go_id))
                    .icon(widgets::combo_arrow)
                    .selected_text(crate::theme::field_text(cur_tag_label, theme))
                    .width(combo_w)
                    .truncate()
                    .show_ui(ui, |ui| {
                        for tag in &tags {
                            if ui
                                .selectable_label(!tag_mixed && &node.tag == tag, tag)
                                .clicked()
                                && (tag_mixed || &node.tag != tag)
                            {
                                bridge.send_command(
                                    NativeGuiCommand::MultiGameObjectModify {
                                        ids: all_go_ids.clone(),
                                        name: None,
                                        active: None,
                                        tag: Some(tag.clone()),
                                        layer: None,
                                        static_flags_set_mask: 0,
                                        static_flags_clear_mask: 0,
                                        apply_to_children: false,
                                        undo_group_name: Some("Change Tag".into()),
                                    },
                                    "Change Tag",
                                    RefreshFlags::new(true, true, false),
                                );
                            }
                        }
                        ui.separator();
                        if ui.selectable_label(false, "Add Tag...").clicked() {
                            state.settings_active_section = ProjectSettingsSection::TagsAndLayers;
                            state.open_tab(EditorTab::ProjectSettings);
                        }
                    });

                ui.label(
                    RichText::new("Layer")
                        .size(crate::theme::LABEL_FONT)
                        .color(theme.text),
                );
                egui::ComboBox::from_id_salt(("insp_layer", &go_id))
                    .icon(widgets::combo_arrow)
                    .selected_text(crate::theme::field_text(&cur_layer_name, theme))
                    .width(ui.available_width())
                    .truncate()
                    .show_ui(ui, |ui| {
                        for &(idx, ref lname) in &layers {
                            if ui
                                .selectable_label(
                                    !layer_mixed && node.layer == idx,
                                    format!("{idx}: {lname}"),
                                )
                                .clicked()
                                && (layer_mixed || node.layer != idx)
                            {
                                if any_has_children {
                                    state.pending_children_confirm =
                                        Some(PendingChildrenConfirm::Layer {
                                            go_ids: all_go_ids.clone(),
                                            layer: idx,
                                            layer_name: lname.clone(),
                                        });
                                } else {
                                    bridge.send_command(
                                        NativeGuiCommand::MultiGameObjectModify {
                                            ids: all_go_ids.clone(),
                                            name: None,
                                            active: None,
                                            tag: None,
                                            layer: Some(idx),
                                            static_flags_set_mask: 0,
                                            static_flags_clear_mask: 0,
                                            apply_to_children: false,
                                            undo_group_name: Some("Change Layer".into()),
                                        },
                                        "Change Layer",
                                        RefreshFlags::new(true, true, false),
                                    );
                                }
                            }
                        }
                        ui.separator();
                        if ui.selectable_label(false, "Add Layer...").clicked() {
                            state.settings_active_section = ProjectSettingsSection::TagsAndLayers;
                            state.open_tab(EditorTab::ProjectSettings);
                        }
                    });
            });

            if is_multi {
                ui.label(
                    RichText::new(format!(
                        "Multi-object editing {} GameObjects — differing fields show \"—\"",
                        nodes.len()
                    ))
                    .size(10.0)
                    .color(theme.text_3),
                );
            }

            if state.inspector_debug_mode {
                let (inst_id, file_id) = tf_snap
                    .as_ref()
                    .map(|t| (t.primary_instance_id, t.primary_local_file_id))
                    .unwrap_or((node.instance_id as i32, 0));
                ui.horizontal(|ui| {
                    ui.label(
                        RichText::new(format!("Instance ID: {inst_id}"))
                            .size(10.0)
                            .monospace()
                            .color(theme.text_3),
                    );
                    ui.separator();
                    ui.label(
                        RichText::new(format!("Local FileID: {file_id}"))
                            .size(10.0)
                            .monospace()
                            .color(theme.text_3),
                    );
                });
            }
        });

    // 2. Prefab Stage Read-Only Model Asset Banner OR Prefab Instance Bar (single-object)
    if let Some(stage_path) = state.status.prefab_stage_asset_path.clone()
        && state.status.prefab_stage_read_only
    {
        egui::Frame::NONE
            .fill(theme.sem_prefab_bg)
            .stroke(Stroke::new(1.0, theme.sem_prefab.linear_multiply(0.45)))
            .corner_radius(theme.small_radius())
            .inner_margin(Margin::symmetric(8, 5))
            .show(ui, |ui| {
                ui.set_max_width(ui.available_width().max(80.0));
                ui.horizontal_wrapped(|ui| {
                    ui.spacing_mut().item_spacing.x = 6.0;
                    widgets::icon_widget(ui, 13.0, IconKind::Lock, theme.sem_prefab);
                    ui.label(
                        RichText::new("Read-Only Model Asset")
                            .size(11.0)
                            .strong()
                            .color(theme.text),
                    );
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        if ui
                            .add(
                                egui::Button::new(
                                    RichText::new("Open Model Importer")
                                        .size(10.5)
                                        .color(theme.text),
                                )
                                .fill(theme.panel)
                                .stroke(Stroke::new(1.0, theme.border))
                                .corner_radius(theme.small_radius()),
                            )
                            .clicked()
                        {
                            state.selected_ids.clear();
                            state.active_selection_id = None;
                            state.selected_asset_path = Some(stage_path.clone());
                            state.inspector_dirty = true;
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
                    });
                });
            });
    } else if !is_multi && node.is_prefab_instance {
        show_prefab_bar(ui, state, bridge, theme, node);
    }

    let is_read_only_stage =
        state.status.prefab_stage_asset_path.is_some() && state.status.prefab_stage_read_only;
    let is_in_context_root = state.status.prefab_stage_asset_path.is_some()
        && state.status.prefab_stage_in_context
        && state
            .scenes
            .first()
            .and_then(|s| s.roots.first())
            .is_some_and(|r| r.id == go_id);

    ui.add_enabled_ui(!is_read_only_stage, |ui| {
        if is_in_context_root {
            egui::Frame::NONE
                .fill(theme.sem_prefab_bg)
                .stroke(Stroke::new(1.0, theme.sem_prefab.linear_multiply(0.35)))
                .corner_radius(theme.small_radius())
                .inner_margin(Margin::symmetric(8, 4))
                .show(ui, |ui| {
                    ui.label(
                        RichText::new(
                            "In-Context Mode: root Transform is positioned at the scene instance.",
                        )
                        .size(10.5)
                        .color(theme.text_2),
                    );
                });
        }

        // 3. Transform / RectTransform Card
        let shared_groups = collect_shared_component_groups(nodes);
        ui.add_enabled_ui(!is_in_context_root, |ui| {
            let rect_transform_comp_id = if !is_multi {
                node.components
                    .iter()
                    .find(|c| c.short_name == "RectTransform")
                    .map(|c| c.id.as_str())
            } else {
                None
            };
            if let Some(rect_id) = rect_transform_comp_id
                && !state.inspector_debug_mode
            {
                builtin_inspectors::draw_rect_transform_card(
                    ui,
                    state,
                    bridge,
                    &go_id,
                    rect_id,
                    node.is_prefab_instance,
                );
            } else if !state.inspector_debug_mode {
                let transform_comp_id = node
                    .components
                    .iter()
                    .find(|c| c.short_name == "Transform")
                    .map(|c| c.id.as_str());
                property_drawers::draw_transform_card(
                    ui,
                    state,
                    bridge,
                    &go_id,
                    extra_go_ids,
                    transform_comp_id,
                    node.is_prefab_instance && !is_multi,
                );
            }
        });

        // 4. Component Cards (shared components across all selected GameObjects)
        let overridden_paths: Option<HashSet<String>> = if !is_multi && node.is_prefab_instance {
            state
                .inspected_prefab_overrides
                .as_ref()
                .filter(|o| o.go_id == go_id)
                .map(|o| o.overridden_paths.clone())
        } else {
            None
        };
        let available_layers = state.available_layers();
        let total_comps = node.components.len();
        let mut renderer_material_paths: Vec<String> = Vec::new();

        for group in &shared_groups {
            let comp = group.primary;
            if !state.inspector_debug_mode
                && (comp.short_name == "Transform" || comp.short_name == "RectTransform")
            {
                continue;
            }
            // Collect assigned .mat paths from MeshRenderer / SkinnedMeshRenderer for sub-inspectors.
            if matches!(
                comp.short_name.as_str(),
                "MeshRenderer" | "SkinnedMeshRenderer"
            ) && let Some(props) = state.inspected_component_props.get(&comp.id)
            {
                collect_material_asset_paths(props, &mut renderer_material_paths);
            }
            show_component_card(
                ui,
                state,
                bridge,
                theme,
                &go_id,
                &all_go_ids,
                node.is_prefab_instance && !is_multi,
                group,
                total_comps,
                overridden_paths.as_ref(),
                &available_layers,
            );
        }

        // 5. Add Component Button & Anchored TypeCache Fuzzy Popup
        ui.add_space(14.);
        let add_btn_w = (ui.available_width() - 16.0).clamp(100.0, 206.0);
        ui.vertical_centered(|ui| {
            let btn_resp = ui.add_sized(
                vec2(add_btn_w, 30.0),
                widgets::action_button(theme, "Add Component"),
            );
            state.add_component_btn_rect = Some(btn_resp.rect);
            if btn_resp.clicked() {
                state.add_component_open = !state.add_component_open;
                if state.add_component_open {
                    state.add_component_search.clear();
                    state.add_component_category_stack.clear();
                    state.add_component_selected_idx = 0;
                    state.add_component_anchor =
                        Some(pos2(btn_resp.rect.left(), btn_resp.rect.bottom() + 4.0));
                    // Always request the catalog on open; C# caches it by GameDomain.Generation,
                    // ensuring post-domain-reload scripts are never stale.
                    bridge.request_native(NativeGuiRequest::ComponentCatalog);
                }
            }
        });

        // 6. Expandable Material Sub-Inspectors (Unity places Material cards at bottom of Renderer)
        if !renderer_material_paths.is_empty() && !state.inspector_debug_mode {
            ui.add_space(10.0);
            for mat_path in &renderer_material_paths {
                show_material_sub_inspector(ui, state, bridge, theme, mat_path, &available_layers);
            }
        }
    });

    if state.add_component_open {
        show_add_component_popup(ui, state, bridge, theme, &all_go_ids);
    }
}

fn collect_material_asset_paths(props: &[SerializedProp], out: &mut Vec<String>) {
    for p in props {
        if p.name != "m_Materials" && p.property_path != "m_Materials" {
            continue;
        }
        if let Some(arr) = p.value.as_array() {
            for elem in arr {
                if let Some(path) = elem
                    .get("assetPath")
                    .and_then(|v| v.as_str())
                    .filter(|s| !s.is_empty() && s.to_ascii_lowercase().ends_with(".mat"))
                {
                    if !out.iter().any(|x| x == path) {
                        out.push(path.to_string());
                    }
                }
            }
        }
    }
}

fn show_material_sub_inspector(
    ui: &mut Ui,
    state: &mut EditorState,
    bridge: &EditorBridge,
    theme: &Theme,
    mat_path: &str,
    available_layers: &[(i32, String)],
) {
    let expanded = state.inspector_expanded_materials.contains(mat_path);
    let mat_name = mat_path
        .rsplit('/')
        .next()
        .unwrap_or(mat_path)
        .trim_end_matches(".mat");
    let mut toggle = false;
    let mut select_mat = false;

    let card_avail_w = ui.available_width().max(120.0);
    egui::Frame::NONE
        .fill(theme.panel)
        .stroke(Stroke::new(1.0, theme.border))
        .corner_radius(theme.small_radius())
        .show(ui, |ui| {
            ui.set_min_width(card_avail_w);
            ui.set_max_width(card_avail_w);
            ui.spacing_mut().item_spacing.y = 0.0;

            egui::Frame::NONE
                .fill(theme.elevated)
                .inner_margin(Margin::symmetric(10, 4))
                .show(ui, |ui| {
                    ui.horizontal(|ui| {
                        ui.spacing_mut().item_spacing.x = 6.0;
                        let chev = if expanded {
                            IconKind::ChevronDown
                        } else {
                            IconKind::ChevronRight
                        };
                        let cr = widgets::icon_widget(ui, 12.0, chev, theme.text_3)
                            .interact(Sense::click());
                        widgets::icon_widget(ui, 15.0, IconKind::Material, theme.sem_prefab);
                        let tr = ui.add(
                            egui::Label::new(
                                crate::theme::heading(&format!("{mat_name} (Material)"))
                                    .color(theme.text),
                            )
                            .truncate()
                            .sense(Sense::click()),
                        );
                        if cr.clicked() || tr.clicked() {
                            toggle = true;
                        }
                        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                            if ui.small_button("Select").on_hover_text(mat_path).clicked() {
                                select_mat = true;
                            }
                        });
                    });
                });

            if expanded {
                egui::Frame::NONE
                    .inner_margin(Margin::symmetric(10, 6))
                    .show(ui, |ui| {
                        ui.spacing_mut().item_spacing.y =
                            crate::theme::PROPERTY_PITCH - crate::theme::FIELD_HEIGHT;
                        if let Some(props) = state.inspector_material_props.get_mut(mat_path) {
                            if props.is_empty() {
                                ui.label(
                                    RichText::new("No editable material properties.")
                                        .size(10.5)
                                        .italics()
                                        .color(theme.text_3),
                                );
                            } else {
                                let target = PropTarget::Asset {
                                    asset_path: mat_path,
                                };
                                for prop in props.iter_mut() {
                                    if matches!(prop.name.as_str(), "m_Name" | "m_ObjectHideFlags")
                                    {
                                        continue;
                                    }
                                    property_drawers::draw_serialized_prop(
                                        ui,
                                        theme,
                                        prop,
                                        target,
                                        None,
                                        available_layers,
                                        &mut state.object_picker,
                                        &mut state.active_live_drag,
                                        bridge,
                                    );
                                }
                            }
                        } else {
                            ui.label(
                                RichText::new("Loading material properties...")
                                    .size(10.5)
                                    .color(theme.text_3),
                            );
                        }
                    });
            }
        });

    if toggle {
        if expanded {
            state.inspector_expanded_materials.remove(mat_path);
        } else {
            state
                .inspector_expanded_materials
                .insert(mat_path.to_string());
            bridge.request_native(NativeGuiRequest::MaterialProperties {
                path: mat_path.to_string(),
            });
        }
    }
    if select_mat {
        handle_object_ping(
            state,
            ObjectPingRequest::AssetPath {
                path: mat_path.to_string(),
                name: mat_name.to_string(),
            },
        );
    }
}

fn show_prefab_bar(
    ui: &mut Ui,
    state: &mut EditorState,
    bridge: &EditorBridge,
    theme: &Theme,
    node: &GameObjectNode,
) {
    let go_id = &node.id;
    let overrides_data = state
        .inspected_prefab_overrides
        .as_ref()
        .filter(|o| o.go_id == *go_id)
        .cloned();
    let prefab_path = node
        .prefab_asset_path
        .as_deref()
        .or_else(|| {
            overrides_data
                .as_ref()
                .map(|o| o.prefab_asset_path.as_str())
                .filter(|s| !s.is_empty())
        })
        .unwrap_or("")
        .to_string();
    let override_count = overrides_data
        .as_ref()
        .map(|o| o.total_count)
        .unwrap_or(usize::from(node.has_prefab_overrides));

    egui::Frame::NONE
        .fill(theme.sem_prefab_bg)
        .stroke(Stroke::new(1.0, theme.sem_prefab.linear_multiply(0.55)))
        .corner_radius(theme.small_radius())
        .inner_margin(Margin::symmetric(8, 6))
        .show(ui, |ui| {
            ui.set_max_width(ui.available_width().max(80.0));
            ui.horizontal_wrapped(|ui| {
                ui.spacing_mut().item_spacing.x = 6.0;
                let (bar_title, bar_col) = if node.is_prefab_asset_missing {
                    ("Missing Prefab", theme.sem_err)
                } else if node.is_prefab_variant {
                    ("Prefab Variant", Color32::from_rgb(138, 198, 255))
                } else {
                    ("Prefab", theme.sem_prefab)
                };
                widgets::icon_widget(ui, 13.0, IconKind::Prefab, bar_col);
                ui.label(RichText::new(bar_title).size(11.0).strong().color(bar_col));
                if !prefab_path.is_empty() {
                    let short = prefab_path.rsplit('/').next().unwrap_or(&prefab_path);
                    ui.label(RichText::new(short).size(10.5).color(theme.text_2))
                        .on_hover_text(&prefab_path);
                }
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    let ov_label = format!("Overrides ({override_count})");
                    if ui
                        .add(
                            egui::Button::new(RichText::new(ov_label).size(10.5).color(
                                if override_count > 0 {
                                    theme.sem_prefab
                                } else {
                                    theme.text_2
                                },
                            ))
                            .fill(theme.panel)
                            .stroke(Stroke::new(1.0, theme.sem_prefab.linear_multiply(0.45)))
                            .corner_radius(theme.small_radius()),
                        )
                        .clicked()
                    {
                        state.prefab_overrides_popup_open = !state.prefab_overrides_popup_open;
                        if state.prefab_overrides_popup_open {
                            bridge.request_native(NativeGuiRequest::PrefabOverrides {
                                go_id: go_id.clone(),
                            });
                        }
                    }

                    if !prefab_path.is_empty() {
                        if ui
                            .add(
                                egui::Button::new(
                                    RichText::new("Select").size(10.5).color(theme.text),
                                )
                                .fill(theme.panel)
                                .stroke(Stroke::new(1.0, theme.border))
                                .corner_radius(theme.small_radius()),
                            )
                            .on_hover_text("Highlight source prefab asset in Project")
                            .clicked()
                        {
                            if let Some((parent, _)) = prefab_path.rsplit_once('/') {
                                state.project_current_folder = parent.to_string();
                                let mut cur = String::new();
                                for seg in parent.split('/') {
                                    if !cur.is_empty() {
                                        cur.push('/');
                                    }
                                    cur.push_str(seg);
                                    if state.project_expanded_folders.insert(cur.clone()) {
                                        state.project_expanded_version =
                                            state.project_expanded_version.wrapping_add(1);
                                    }
                                }
                            }
                            state.selected_asset_path = Some(prefab_path.clone());
                            state.open_tab(EditorTab::Project);
                            state.toast(format!("Selected {prefab_path}"));
                        }

                        if ui
                            .add(
                                egui::Button::new(
                                    RichText::new("Open").size(10.5).color(theme.text),
                                )
                                .fill(theme.panel)
                                .stroke(Stroke::new(1.0, theme.border))
                                .corner_radius(theme.small_radius()),
                            )
                            .on_hover_text("Open Prefab in Context (Alt+Click for Isolation)")
                            .clicked()
                        {
                            let alt = ui.input(|i| i.modifiers.alt);
                            crate::app::request_prefab_stage_exit(
                                state,
                                bridge,
                                crate::state::PrefabStageExitAction::OpenPrefab {
                                    asset_path: prefab_path.clone(),
                                    opened_from_instance_id: (!alt).then(|| go_id.clone()),
                                    mode: if alt { 1 } else { 2 },
                                },
                            );
                        }
                    }
                });
            });
        });

    if state.prefab_overrides_popup_open {
        egui::Frame::NONE
            .fill(theme.elevated)
            .stroke(Stroke::new(1.0, theme.sem_prefab.linear_multiply(0.55)))
            .corner_radius(theme.small_radius())
            .inner_margin(Margin::same(8))
            .show(ui, |ui| {
                ui.horizontal(|ui| {
                    ui.label(
                        RichText::new("Prefab Overrides")
                            .size(11.5)
                            .strong()
                            .color(theme.sem_prefab),
                    );
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        if ui.small_button("×").clicked() {
                            state.prefab_overrides_popup_open = false;
                        }
                    });
                });
                ui.separator();

                let entries = overrides_data
                    .as_ref()
                    .map(|o| o.entries.as_slice())
                    .unwrap_or(&[]);
                if entries.is_empty() {
                    ui.label(
                        RichText::new("No overrides on this Prefab instance.")
                            .size(11.0)
                            .color(theme.text_3),
                    );
                } else {
                    egui::ScrollArea::vertical()
                        .id_salt(("prefab_overrides_scroll", go_id))
                        .max_height(240.0)
                        .show(ui, |ui| {
                            ui.spacing_mut().item_spacing.y = 4.0;
                            let groups = [
                                ("Added GameObjects", "Added GameObject"),
                                ("Added Components", "Added Component"),
                                ("Removed Components", "Removed Component"),
                                ("Modified Properties", "Property"),
                            ];
                            for (heading, kind_key) in groups {
                                let matching: Vec<_> =
                                    entries.iter().filter(|e| e.kind == kind_key).collect();
                                if matching.is_empty() {
                                    continue;
                                }
                                ui.label(
                                    RichText::new(format!("{heading} ({})", matching.len()))
                                        .size(10.0)
                                        .strong()
                                        .color(theme.text_2),
                                );
                                for entry in matching {
                                    let resolved_target_id = if !entry.target_id.is_empty() {
                                        Some(entry.target_id.clone())
                                    } else {
                                        node.components
                                            .iter()
                                            .find(|c| {
                                                c.short_name == entry.target_name
                                                    || c.type_name == entry.target_name
                                            })
                                            .map(|c| c.id.clone())
                                            .or_else(|| Some(go_id.clone()))
                                    };
                                    egui::Frame::NONE
                                        .fill(theme.panel)
                                        .stroke(Stroke::new(1.0, theme.border))
                                        .corner_radius(theme.small_radius())
                                        .inner_margin(Margin::symmetric(6, 4))
                                        .show(ui, |ui| {
                                            ui.horizontal(|ui| {
                                                ui.vertical(|ui| {
                                                    ui.spacing_mut().item_spacing.y = 1.0;
                                                    let title = if entry.property_path.is_empty()
                                                        || entry
                                                            .property_path
                                                            .starts_with("__removed_component:")
                                                    {
                                                        format!(
                                                            "{}: {}",
                                                            entry.kind, entry.target_name
                                                        )
                                                    } else {
                                                        format!(
                                                            "{} · {}",
                                                            entry.target_name, entry.property_path
                                                        )
                                                    };
                                                    ui.add(
                                                        egui::Label::new(
                                                            RichText::new(title)
                                                                .size(10.5)
                                                                .strong()
                                                                .color(theme.text),
                                                        )
                                                        .truncate(),
                                                    );
                                                    if entry.kind == "Property"
                                                        && (!entry.asset_value.is_empty()
                                                            || !entry.value.is_empty())
                                                    {
                                                        let asset_disp = if entry.asset_value.is_empty() {
                                                            "\"\""
                                                        } else {
                                                            entry.asset_value.as_str()
                                                        };
                                                        let inst_disp = if entry.value.is_empty() {
                                                            "\"\""
                                                        } else {
                                                            entry.value.as_str()
                                                        };
                                                        ui.add(
                                                            egui::Label::new(
                                                                RichText::new(format!(
                                                                    "Asset: {asset_disp}  →  Instance: {inst_disp}",
                                                                ))
                                                                .size(10.0)
                                                                .color(theme.sem_prefab),
                                                            )
                                                            .truncate(),
                                                        );
                                                    } else if !entry.value.is_empty() {
                                                        ui.add(
                                                            egui::Label::new(
                                                                RichText::new(&entry.value)
                                                                    .size(10.0)
                                                                    .color(theme.text_3),
                                                            )
                                                            .truncate(),
                                                        );
                                                    }
                                                });
                                                ui.with_layout(
                                                    egui::Layout::right_to_left(
                                                        egui::Align::Center,
                                                    ),
                                                    |ui| {
                                                        if ui.small_button("Apply").clicked() {
                                                            let prop_path = (!entry
                                                                .property_path
                                                                .is_empty()
                                                                && resolved_target_id.is_some())
                                                            .then(|| entry.property_path.clone());
                                                            bridge.send_command(
                                                                NativeGuiCommand::PrefabOverrideApply {
                                                                    id: go_id.clone(),
                                                                    target_id: resolved_target_id
                                                                        .clone(),
                                                                    property_path: prop_path,
                                                                },
                                                                "Apply Prefab Override",
                                                                RefreshFlags::new(true, true, true),
                                                            );
                                                        }
                                                        if ui.small_button("Revert").clicked() {
                                                            let prop_path = (!entry
                                                                .property_path
                                                                .is_empty()
                                                                && resolved_target_id.is_some())
                                                            .then(|| entry.property_path.clone());
                                                            bridge.send_command(
                                                                NativeGuiCommand::PrefabOverrideRevert {
                                                                    id: go_id.clone(),
                                                                    target_id: resolved_target_id
                                                                        .clone(),
                                                                    property_path: prop_path,
                                                                },
                                                                "Revert Prefab Override",
                                                                RefreshFlags::new(
                                                                    true, true, false,
                                                                ),
                                                            );
                                                        }
                                                    },
                                                );
                                            });
                                        });
                                }
                            }
                        });
                }

                ui.add_space(6.0);
                ui.horizontal(|ui| {
                    if ui
                        .add_enabled(
                            override_count > 0,
                            egui::Button::new(
                                RichText::new("Revert All").size(11.0).color(theme.text),
                            ),
                        )
                        .clicked()
                    {
                        bridge.send_command(
                            NativeGuiCommand::PrefabOverrideRevert {
                                id: go_id.clone(),
                                target_id: None,
                                property_path: None,
                            },
                            "Revert All Overrides",
                            RefreshFlags::new(true, true, false),
                        );
                        state.prefab_overrides_popup_open = false;
                    }
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        if ui
                            .add_enabled(
                                override_count > 0,
                                egui::Button::new(
                                    RichText::new("Apply All")
                                        .size(11.0)
                                        .strong()
                                        .color(theme.sem_prefab),
                                ),
                            )
                            .clicked()
                        {
                            bridge.send_command(
                                NativeGuiCommand::PrefabOverrideApply {
                                    id: go_id.clone(),
                                    target_id: None,
                                    property_path: None,
                                },
                                "Apply All Overrides",
                                RefreshFlags::new(true, true, true),
                            );
                            state.prefab_overrides_popup_open = false;
                        }
                    });
                });
            });
    }
}

#[allow(clippy::too_many_arguments)]
fn show_component_card(
    ui: &mut Ui,
    state: &mut EditorState,
    bridge: &EditorBridge,
    theme: &Theme,
    go_id: &str,
    all_go_ids: &[String],
    is_prefab_instance: bool,
    group: &SharedComponentGroup<'_>,
    total_comps: usize,
    overridden_paths: Option<&HashSet<String>>,
    available_layers: &[(i32, String)],
) {
    let comp = group.primary;
    let comp_id = comp.id.clone();
    let extra_comp_ids: &[String] = if group.comp_ids.len() > 1 {
        &group.comp_ids[1..]
    } else {
        &[]
    };
    let is_multi = !extra_comp_ids.is_empty();
    let is_debug = state.inspector_debug_mode;
    let collapsed = state.inspector_collapsed_comps.contains(&comp_id);
    let custom_gui = if !is_debug {
        state
            .inspected_custom_gui
            .get(&comp_id)
            .filter(|g| g.has_custom_editor && g.error.is_none() && !g.commands.is_empty())
            .cloned()
    } else {
        None
    };
    let has_custom = custom_gui.is_some();

    let can_move_up = !is_multi && group.primary_index > 1;
    let can_move_down = !is_multi && group.primary_index + 1 < total_comps;
    let can_paste_values = state
        .inspector_clipboard
        .as_ref()
        .is_some_and(|(t, _)| t == &comp.type_name);
    let can_paste_as_new = state.inspector_clipboard.is_some();
    let script_asset_path = state
        .assets
        .iter()
        .find(|a| {
            !a.is_folder
                && a.name
                    .strip_suffix(".cs")
                    .or_else(|| a.name.strip_suffix(".CS"))
                    .is_some_and(|stem| stem.eq_ignore_ascii_case(&comp.short_name))
        })
        .map(|a| a.path.clone());

    let mut toggle_collapse = false;
    let mut action_remove = false;
    let mut action_move_up = false;
    let mut action_move_down = false;
    let mut action_copy = false;
    let mut action_paste_values = false;
    let mut action_paste_as_new = false;
    let mut action_reset = false;
    let mut action_find_refs = false;
    let mut action_edit_script = false;

    let card_avail_w = ui.available_width().max(120.0);
    egui::Frame::NONE.fill(theme.panel).show(ui, |ui| {
        let card_inner_w = card_avail_w;
        ui.set_min_width(card_inner_w);
        ui.set_max_width(card_inner_w);
        ui.spacing_mut().item_spacing.y = 0.;
        if collapsed {
            ui.add_space(2.);
        }
        // Component Card Header (Unity layout: Chevron | Icon | Enabled checkbox LEFT of title | Title | Custom badge | ⋮)
        egui::Frame::NONE
            .fill(theme.elevated)
            .inner_margin(Margin::symmetric(10, 4))
            .show(ui, |ui| {
                let hdr_w = (card_inner_w - 20.0).max(100.0);
                ui.set_min_width(hdr_w);
                ui.set_max_width(hdr_w);
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 6.;
                    let chev = if collapsed {
                        IconKind::ChevronRight
                    } else {
                        IconKind::ChevronDown
                    };
                    let chev_resp =
                        widgets::icon_widget(ui, 12.0, chev, theme.text_3).interact(Sense::click());
                    let (c_ico, c_col) = component_icon(&comp.short_name, theme);
                    widgets::icon_widget(ui, 16.0, c_ico, c_col);

                    // Unity places the Enabled checkbox to the LEFT of the component title.
                    match group.enabled_state {
                        EnabledGroupState::Uniform(mut enabled) => {
                            if ui
                                .checkbox(&mut enabled, "")
                                .on_hover_text("Component enabled")
                                .changed()
                            {
                                send_component_enabled_all(
                                    bridge,
                                    &group.comp_ids,
                                    enabled,
                                    &comp.short_name,
                                );
                            }
                        }
                        EnabledGroupState::Mixed => {
                            let mut enabled = false;
                            if widgets::checkbox_mixed(ui, theme, &mut enabled, true, "")
                                .on_hover_text("Component enabled (mixed)")
                                .changed()
                            {
                                send_component_enabled_all(
                                    bridge,
                                    &group.comp_ids,
                                    enabled,
                                    &comp.short_name,
                                );
                            }
                        }
                        EnabledGroupState::NotToggleable => {}
                    }

                    let title_max_w =
                        (ui.available_width() - if has_custom { 76. } else { 28. }).max(40.);
                    let title_resp = ui
                        .allocate_ui_with_layout(
                            vec2(title_max_w, 18.0),
                            egui::Layout::left_to_right(egui::Align::Center),
                            |ui| {
                                ui.set_max_width(title_max_w);
                                ui.add(
                                    egui::Label::new(
                                        crate::theme::heading(
                                            &property_drawers::pretty_prop_label(&comp.short_name),
                                        )
                                        .color(theme.text),
                                    )
                                    .truncate()
                                    .sense(Sense::click()),
                                )
                            },
                        )
                        .inner;
                    if chev_resp.clicked() || title_resp.clicked() {
                        toggle_collapse = true;
                    }

                    if has_custom {
                        ui.label(RichText::new("Custom").size(9.5).color(theme.sem_prefab));
                    }

                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        let button =
                            widgets::icon_widget(ui, 16., IconKind::DotsVertical, theme.text_2)
                                .interact(Sense::click());

                        egui::Popup::menu(&button).show(|ui| {
                            if ui.button("Reset").clicked() {
                                action_reset = true;
                                ui.close();
                            }
                            ui.separator();
                            if ui
                                .add_enabled(
                                    comp.short_name != "Transform"
                                        && comp.short_name != "RectTransform",
                                    egui::Button::new("Remove Component"),
                                )
                                .clicked()
                            {
                                action_remove = true;
                                ui.close();
                            }
                            ui.separator();
                            if ui
                                .add_enabled(can_move_up, egui::Button::new("Move Up"))
                                .clicked()
                            {
                                action_move_up = true;
                                ui.close();
                            }
                            if ui
                                .add_enabled(can_move_down, egui::Button::new("Move Down"))
                                .clicked()
                            {
                                action_move_down = true;
                                ui.close();
                            }
                            ui.separator();
                            if ui.button("Copy Component").clicked() {
                                action_copy = true;
                                ui.close();
                            }
                            if ui
                                .add_enabled(
                                    can_paste_as_new,
                                    egui::Button::new("Paste Component As New"),
                                )
                                .clicked()
                            {
                                action_paste_as_new = true;
                                ui.close();
                            }
                            if ui
                                .add_enabled(
                                    can_paste_values,
                                    egui::Button::new("Paste Component Values"),
                                )
                                .clicked()
                            {
                                action_paste_values = true;
                                ui.close();
                            }
                            ui.separator();
                            if script_asset_path.is_some() && ui.button("Edit Script").clicked() {
                                action_edit_script = true;
                                ui.close();
                            }
                            if ui.button("Find References In Scene").clicked() {
                                action_find_refs = true;
                                ui.close();
                            }
                            if is_prefab_instance {
                                ui.separator();
                                if ui.button("Apply Component to Prefab").clicked() {
                                    bridge.send_command(
                                        NativeGuiCommand::PrefabOverrideApply {
                                            id: go_id.into(),
                                            target_id: Some(comp_id.clone()),
                                            property_path: None,
                                        },
                                        "Apply Component Override",
                                        RefreshFlags::new(true, true, true),
                                    );
                                    ui.close();
                                }
                                if ui.button("Revert Component Overrides").clicked() {
                                    bridge.send_command(
                                        NativeGuiCommand::PrefabOverrideRevert {
                                            id: go_id.into(),
                                            target_id: Some(comp_id.clone()),
                                            property_path: None,
                                        },
                                        "Revert Component Override",
                                        RefreshFlags::new(true, true, false),
                                    );
                                    ui.close();
                                }
                            }
                        });
                    });
                });
            });

        // Component Card Body
        if !collapsed {
            egui::Frame::NONE
                .inner_margin(Margin::symmetric(10, 6))
                .show(ui, |ui| {
                    let body_w = (card_inner_w - 20.0).max(100.0);
                    state.inspector_body_width = body_w;
                    ui.set_min_width(body_w);
                    ui.set_max_width(body_w);
                    ui.spacing_mut().item_spacing.y =
                        crate::theme::PROPERTY_PITCH - crate::theme::FIELD_HEIGHT;

                    if is_debug && let Some(meta) = state.inspected_component_meta.get(&comp_id) {
                        ui.horizontal(|ui| {
                            ui.label(
                                RichText::new(format!("Instance ID: {}", meta.primary_instance_id))
                                    .size(10.0)
                                    .monospace()
                                    .color(theme.text_3),
                            );
                            ui.separator();
                            ui.label(
                                RichText::new(format!(
                                    "Local FileID: {}",
                                    meta.primary_local_file_id
                                ))
                                .size(10.0)
                                .monospace()
                                .color(theme.text_3),
                            );
                        });
                    }

                    if let Some(stream) = custom_gui {
                        if let Some(err) = &stream.error {
                            ui.colored_label(theme.sem_err, err);
                        }
                        let mut events = imgui_stream::render_gui_stream_with_textures(
                            ui,
                            theme,
                            &comp_id,
                            &stream.commands,
                            &mut state.inspector_custom_foldouts,
                            &state.custom_gui_texture_ids,
                        );
                        let extra_instance_ids: Vec<i32> = extra_comp_ids
                            .iter()
                            .filter_map(|cid| crate::bridge::parse_instance_id_from_handle(cid))
                            .collect();
                        property_drawers::handle_picker_event(
                            &mut events,
                            &mut state.object_picker,
                            bridge,
                            || crate::state::PickerTarget::Inspector {
                                go_id: go_id.to_string(),
                                comp_id: comp_id.clone(),
                                extra_instance_ids: extra_instance_ids.clone(),
                            },
                        );
                        if !events.is_empty() {
                            bridge.request_native(
                                crate::bridge::NativeGuiRequest::InspectorCustomGuiEvents {
                                    go_id: go_id.to_string(),
                                    instance_id: crate::bridge::parse_instance_id_from_handle(
                                        &comp_id,
                                    )
                                    .unwrap_or(0),
                                    extra_instance_ids,
                                    view_width: body_w,
                                    comp_id: comp_id.clone(),
                                    events,
                                },
                            );
                        }
                    } else if let Some(props) = state.inspected_component_props.get_mut(&comp_id) {
                        if props.is_empty() {
                            ui.label(
                                RichText::new("No serialized properties.")
                                    .size(10.5)
                                    .italics()
                                    .color(theme.text_3),
                            );
                        } else {
                            let target = PropTarget::Component {
                                go_id,
                                comp_id: &comp_id,
                                extra_comp_ids,
                                comp_type: &comp.type_name,
                                is_prefab_instance,
                            };
                            let used_builtin = !is_debug
                                && builtin_inspectors::try_draw_builtin_component_body(
                                    ui,
                                    theme,
                                    &comp.type_name,
                                    props,
                                    target,
                                    overridden_paths,
                                    available_layers,
                                    &mut state.object_picker,
                                    &mut state.active_live_drag,
                                    &mut state.editing_collider_comp_id,
                                    bridge,
                                );
                            if !used_builtin {
                                for prop in props.iter_mut() {
                                    if !is_debug
                                        && (prop.is_hidden_in_inspector
                                            || matches!(
                                                prop.name.as_str(),
                                                "m_Enabled" | "m_GameObject" | "m_Script"
                                            ))
                                    {
                                        continue;
                                    }
                                    property_drawers::draw_serialized_prop(
                                        ui,
                                        theme,
                                        prop,
                                        target,
                                        overridden_paths,
                                        available_layers,
                                        &mut state.object_picker,
                                        &mut state.active_live_drag,
                                        bridge,
                                    );
                                }
                            }
                        }
                    } else {
                        ui.label(
                            RichText::new("Loading properties...")
                                .size(10.5)
                                .color(theme.text_3),
                        );
                    }
                });
        }
    });

    if toggle_collapse {
        if collapsed {
            state.inspector_collapsed_comps.remove(&comp_id);
        } else {
            state.inspector_collapsed_comps.insert(comp_id.clone());
        }
    }

    if action_remove {
        if group.comp_ids.len() > 1 {
            bridge.send_command(
                NativeGuiCommand::UndoBeginGroup {
                    name: format!("Remove {}", comp.short_name),
                },
                "Begin Remove",
                RefreshFlags::NONE,
            );
            for cid in &group.comp_ids {
                bridge.send_command(
                    NativeGuiCommand::ComponentRemove { id: cid.clone() },
                    format!("Remove {}", comp.short_name),
                    RefreshFlags::NONE,
                );
            }
            bridge.send_command(
                NativeGuiCommand::UndoEndGroup { collapse: true },
                "End Remove",
                RefreshFlags::new(true, true, false),
            );
        } else {
            bridge.send_command(
                NativeGuiCommand::ComponentRemove { id: comp_id },
                format!("Remove {}", comp.short_name),
                RefreshFlags::new(true, true, false),
            );
        }
    } else if action_move_up {
        bridge.send_command(
            NativeGuiCommand::ComponentReorder {
                id: comp_id,
                direction: "up".into(),
            },
            format!("Move {} Up", comp.short_name),
            RefreshFlags::new(true, true, false),
        );
    } else if action_move_down {
        bridge.send_command(
            NativeGuiCommand::ComponentReorder {
                id: comp_id,
                direction: "down".into(),
            },
            format!("Move {} Down", comp.short_name),
            RefreshFlags::new(true, true, false),
        );
    } else if action_copy {
        if let Some(props) = state.inspected_component_props.get(&comp_id).cloned() {
            state.inspector_clipboard = Some((comp.type_name.clone(), props));
            state.inspector_clipboard_source_id = Some(comp_id);
            state.toast(format!("Copied {} values", comp.short_name));
        }
    } else if action_paste_as_new {
        if let Some((clip_type, clip_props)) = state.inspector_clipboard.clone() {
            let fallback_props: Vec<(String, Value)> = clip_props
                .into_iter()
                .filter(|p| {
                    !matches!(
                        p.name.as_str(),
                        "m_Script" | "m_GameObject" | "m_ObjectHideFlags"
                    )
                })
                .map(|p| (p.property_path, p.value))
                .collect();
            bridge.send_command(
                NativeGuiCommand::ComponentPasteAsNew {
                    game_object_ids: all_go_ids.to_vec(),
                    type_name: clip_type.clone(),
                    source_comp_id: state.inspector_clipboard_source_id.clone(),
                    fallback_props,
                },
                format!(
                    "Paste {} As New",
                    clip_type.rsplit('.').next().unwrap_or(&clip_type)
                ),
                RefreshFlags::new(true, true, false),
            );
            state.toast(format!(
                "Pasted {} as new component",
                clip_type.rsplit('.').next().unwrap_or(&clip_type)
            ));
        }
    } else if action_paste_values {
        if let Some((clip_type, clip_props)) = state.inspector_clipboard.clone()
            && clip_type == comp.type_name
        {
            bridge.send_command(
                NativeGuiCommand::UndoBeginGroup {
                    name: format!("Paste {} Values", comp.short_name),
                },
                "Begin Paste Values",
                RefreshFlags::NONE,
            );
            for prop in clip_props {
                if matches!(
                    prop.name.as_str(),
                    "m_Script" | "m_Enabled" | "m_GameObject" | "m_ObjectHideFlags"
                ) {
                    continue;
                }
                if group.comp_ids.len() > 1 {
                    bridge.send_command(
                        NativeGuiCommand::MultiPropertySet {
                            target_ids: group.comp_ids.clone(),
                            property_path: prop.property_path,
                            value: prop.value,
                            undo_group_name: None,
                        },
                        format!("Paste {}", comp.short_name),
                        RefreshFlags::NONE,
                    );
                } else {
                    bridge.send_command(
                        NativeGuiCommand::PropertySet {
                            target_id: comp_id.clone(),
                            property_path: prop.property_path,
                            value: prop.value,
                            undo_group_name: None,
                        },
                        format!("Paste {}", comp.short_name),
                        RefreshFlags::NONE,
                    );
                }
            }
            bridge.send_command(
                NativeGuiCommand::UndoEndGroup { collapse: true },
                "End Paste Values",
                RefreshFlags::new(false, true, false),
            );
            state.toast(format!("Pasted {} values", comp.short_name));
        }
    } else if action_reset {
        bridge.send_command(
            NativeGuiCommand::ComponentReset {
                comp_ids: group.comp_ids.clone(),
            },
            format!("Reset {}", comp.short_name),
            RefreshFlags::new(false, true, false),
        );
        state.toast(format!("Reset {}", comp.short_name));
    } else if action_find_refs {
        bridge.request_native(NativeGuiRequest::FindReferencesInScene {
            target_id: comp_id,
            label: comp.short_name.clone(),
        });
    } else if action_edit_script && let Some(script_path) = script_asset_path {
        handle_object_ping(
            state,
            ObjectPingRequest::AssetPath {
                path: script_path,
                name: format!("{}.cs", comp.short_name),
            },
        );
    }
}

fn send_component_enabled_all(
    bridge: &EditorBridge,
    comp_ids: &[String],
    enabled: bool,
    short_name: &str,
) {
    if comp_ids.len() == 1 {
        bridge.send_command(
            NativeGuiCommand::ComponentSetEnabled {
                id: comp_ids[0].clone(),
                enabled,
            },
            format!("Toggle {short_name}"),
            RefreshFlags::new(true, true, false),
        );
    } else {
        bridge.send_command(
            NativeGuiCommand::UndoBeginGroup {
                name: format!("Toggle {short_name}"),
            },
            "Begin Toggle",
            RefreshFlags::NONE,
        );
        for cid in comp_ids {
            bridge.send_command(
                NativeGuiCommand::ComponentSetEnabled {
                    id: cid.clone(),
                    enabled,
                },
                format!("Toggle {short_name}"),
                RefreshFlags::NONE,
            );
        }
        bridge.send_command(
            NativeGuiCommand::UndoEndGroup { collapse: true },
            "End Toggle",
            RefreshFlags::new(true, true, false),
        );
    }
}

fn build_effective_catalog(state: &EditorState) -> Vec<ComponentCatalogItem> {
    if !state.component_catalog.is_empty() {
        return state.component_catalog.clone();
    }
    let mut out = Vec::new();
    for &(cat, items) in FALLBACK_COMPONENT_CATALOG {
        for &name in items {
            out.push(ComponentCatalogItem {
                menu_path: format!("{cat}/{name}"),
                category: cat.to_string(),
                display_name: name.to_string(),
                type_name: name.to_string(),
                full_name: format!("UnityEngine.{name}"),
                is_script: false,
                order: 0,
            });
        }
    }
    for a in &state.assets {
        if !a.is_folder
            && let Some(stem) = a
                .name
                .strip_suffix(".cs")
                .or_else(|| a.name.strip_suffix(".CS"))
        {
            out.push(ComponentCatalogItem {
                menu_path: format!("Scripts/{stem}"),
                category: "Scripts".into(),
                display_name: stem.to_string(),
                type_name: stem.to_string(),
                full_name: stem.to_string(),
                is_script: true,
                order: 0,
            });
        }
    }
    out
}

/// Anchored Unity-style `Add Component` popover backed by `TypeCache` (`ComponentCatalogGet`)
/// with categorized tree drill-down, fuzzy search ranking, and arrow/Enter/Esc keyboard nav.
fn show_add_component_popup(
    ui: &mut Ui,
    state: &mut EditorState,
    bridge: &EditorBridge,
    theme: &Theme,
    all_go_ids: &[String],
) {
    let catalog = build_effective_catalog(state);
    let popup_w = 270.0;
    let popup_h = 340.0;
    let screen = ui.ctx().content_rect();
    let anchor = state.add_component_anchor.unwrap_or_else(|| {
        pos2(
            screen.center().x - popup_w * 0.5,
            screen.center().y - popup_h * 0.5,
        )
    });
    let pos = pos2(
        anchor.x.clamp(
            screen.left() + 8.0,
            (screen.right() - popup_w - 8.0).max(8.0),
        ),
        anchor.y.clamp(
            screen.top() + 8.0,
            (screen.bottom() - popup_h - 8.0).max(8.0),
        ),
    );

    let mut chosen_type: Option<String> = None;
    let mut close_popup = false;

    let area_resp = egui::Area::new(egui::Id::NULL.with("unbound_add_component_anchored"))
        .order(egui::Order::Foreground)
        .fixed_pos(pos)
        .show(ui.ctx(), |ui| {
            egui::Frame::NONE
                .fill(theme.elevated)
                .stroke(Stroke::new(1.0, theme.border_strong))
                .corner_radius(theme.small_radius())
                .shadow(egui::Shadow {
                    offset: [0, 4],
                    blur: 14,
                    spread: 0,
                    color: Color32::from_black_alpha(120),
                })
                .inner_margin(Margin::same(8))
                .show(ui, |ui| {
                    ui.set_min_width(popup_w - 16.0);
                    ui.set_max_width(popup_w - 16.0);
                    ui.set_max_height(popup_h);

                    let search_id = egui::Id::NULL.with("add_comp_search_input");
                    let search_resp = widgets::search_input(
                        ui,
                        theme,
                        &mut state.add_component_search,
                        "Search components...",
                        search_id,
                    );
                    if search_resp.changed() {
                        state.add_component_selected_idx = 0;
                    }
                    if !search_resp.has_focus() && state.add_component_search.is_empty() {
                        search_resp.request_focus();
                    }

                    ui.add_space(5.0);

                    let (key_up, key_down, key_enter, key_esc) = ui.input(|i| {
                        (
                            i.key_pressed(egui::Key::ArrowUp),
                            i.key_pressed(egui::Key::ArrowDown),
                            i.key_pressed(egui::Key::Enter),
                            i.key_pressed(egui::Key::Escape),
                        )
                    });

                    let query = state.add_component_search.trim().to_string();

                    if !query.is_empty() {
                        // Fuzzy ranked flat list across entire TypeCache catalog
                        let mut scored: Vec<(i32, &ComponentCatalogItem)> = catalog
                            .iter()
                            .filter_map(|item| {
                                fuzzy_score_component(&query, item).map(|s| (s, item))
                            })
                            .collect();
                        scored.sort_by(|a, b| {
                            b.0.cmp(&a.0)
                                .then_with(|| a.1.display_name.cmp(&b.1.display_name))
                        });
                        scored.truncate(80);

                        match step_popup_keyboard_nav(
                            &mut state.add_component_selected_idx,
                            scored.len(),
                            key_up,
                            key_down,
                            key_enter,
                            key_esc,
                        ) {
                            PopupKeyAction::Close => close_popup = true,
                            PopupKeyAction::Select(idx) => {
                                if let Some((_, item)) = scored.get(idx) {
                                    chosen_type = Some(item.full_name.clone());
                                }
                            }
                            PopupKeyAction::None => {}
                        }

                        egui::ScrollArea::vertical()
                            .id_salt("add_comp_fuzzy_scroll")
                            .max_height(popup_h - 72.0)
                            .show(ui, |ui| {
                                ui.spacing_mut().item_spacing.y = 2.0;
                                for (idx, (_, item)) in scored.iter().enumerate() {
                                    let is_sel = idx == state.add_component_selected_idx;
                                    let (ico, col) = if item.is_script {
                                        (IconKind::Script, theme.sem_ok)
                                    } else {
                                        component_icon(&item.type_name, theme)
                                    };
                                    let row = egui::Frame::NONE
                                        .fill(if is_sel {
                                            theme.selected_strong
                                        } else {
                                            Color32::TRANSPARENT
                                        })
                                        .corner_radius(theme.small_radius())
                                        .inner_margin(Margin::symmetric(6, 4))
                                        .show(ui, |ui| {
                                            ui.set_width(ui.available_width());
                                            ui.horizontal(|ui| {
                                                widgets::icon_widget(ui, 13.0, ico, col);
                                                ui.label(
                                                    RichText::new(&item.display_name)
                                                        .size(11.5)
                                                        .color(theme.text),
                                                );
                                                ui.with_layout(
                                                    egui::Layout::right_to_left(
                                                        egui::Align::Center,
                                                    ),
                                                    |ui| {
                                                        ui.label(
                                                            RichText::new(&item.category)
                                                                .size(9.5)
                                                                .color(theme.text_3),
                                                        );
                                                    },
                                                );
                                            });
                                        })
                                        .response
                                        .interact(Sense::click());
                                    if row.hovered() {
                                        state.add_component_selected_idx = idx;
                                    }
                                    if row.clicked() {
                                        chosen_type = Some(item.full_name.clone());
                                    }
                                }
                                if scored.is_empty() {
                                    ui.add_space(4.0);
                                    if ui.button(format!("Add \"{query}\" by type name")).clicked()
                                    {
                                        chosen_type = Some(query.clone());
                                    }
                                }
                            });
                    } else {
                        // Categorized drill-down tree (Unity Component menu style)
                        let current_prefix = state.add_component_category_stack.join("/");
                        ui.horizontal(|ui| {
                            if !state.add_component_category_stack.is_empty() {
                                if ui.small_button("<").clicked() {
                                    state.add_component_category_stack.pop();
                                    state.add_component_selected_idx = 0;
                                }
                                ui.label(
                                    RichText::new(
                                        state
                                            .add_component_category_stack
                                            .last()
                                            .map(String::as_str)
                                            .unwrap_or("Component"),
                                    )
                                    .size(11.5)
                                    .strong()
                                    .color(theme.text),
                                );
                            } else {
                                ui.label(
                                    RichText::new("Component")
                                        .size(11.5)
                                        .strong()
                                        .color(theme.text),
                                );
                            }
                        });
                        ui.separator();

                        enum TreeEntry<'a> {
                            Category(String, usize),
                            Leaf(&'a ComponentCatalogItem),
                        }

                        let mut subcats: BTreeMap<String, usize> = BTreeMap::new();
                        let mut leaves: Vec<&ComponentCatalogItem> = Vec::new();
                        for item in &catalog {
                            let rest = if current_prefix.is_empty() {
                                Some(item.menu_path.as_str())
                            } else {
                                item.menu_path
                                    .strip_prefix(&current_prefix)
                                    .and_then(|r| r.strip_prefix('/'))
                            };
                            let Some(rest) = rest else {
                                continue;
                            };
                            if let Some((head, _)) = rest.split_once('/') {
                                *subcats.entry(head.to_string()).or_insert(0) += 1;
                            } else {
                                leaves.push(item);
                            }
                        }

                        let mut entries: Vec<TreeEntry<'_>> =
                            Vec::with_capacity(subcats.len() + leaves.len());
                        for (cat, count) in subcats {
                            entries.push(TreeEntry::Category(cat, count));
                        }
                        for leaf in leaves {
                            entries.push(TreeEntry::Leaf(leaf));
                        }

                        let mut push_cat: Option<String> = None;
                        match step_popup_keyboard_nav(
                            &mut state.add_component_selected_idx,
                            entries.len(),
                            key_up,
                            key_down,
                            key_enter,
                            key_esc,
                        ) {
                            PopupKeyAction::Close => {
                                if !state.add_component_category_stack.is_empty() {
                                    state.add_component_category_stack.pop();
                                    state.add_component_selected_idx = 0;
                                } else {
                                    close_popup = true;
                                }
                            }
                            PopupKeyAction::Select(idx) => {
                                if let Some(entry) = entries.get(idx) {
                                    match entry {
                                        TreeEntry::Category(cat, _) => {
                                            push_cat = Some(cat.clone());
                                        }
                                        TreeEntry::Leaf(item) => {
                                            chosen_type = Some(item.full_name.clone());
                                        }
                                    }
                                }
                            }
                            PopupKeyAction::None => {}
                        }

                        egui::ScrollArea::vertical()
                            .id_salt(("add_comp_tree_scroll", &current_prefix))
                            .max_height(popup_h - 92.0)
                            .show(ui, |ui| {
                                ui.spacing_mut().item_spacing.y = 2.0;
                                for (idx, entry) in entries.iter().enumerate() {
                                    let is_sel = idx == state.add_component_selected_idx;
                                    let row = egui::Frame::NONE
                                        .fill(if is_sel {
                                            theme.selected_strong
                                        } else {
                                            Color32::TRANSPARENT
                                        })
                                        .corner_radius(theme.small_radius())
                                        .inner_margin(Margin::symmetric(6, 4))
                                        .show(ui, |ui| {
                                            ui.set_width(ui.available_width());
                                            ui.horizontal(|ui| match entry {
                                                TreeEntry::Category(cat, count) => {
                                                    widgets::icon_widget(
                                                        ui,
                                                        12.0,
                                                        IconKind::Folder,
                                                        theme.text_2,
                                                    );
                                                    ui.label(
                                                        RichText::new(cat)
                                                            .size(11.5)
                                                            .color(theme.text),
                                                    );
                                                    ui.with_layout(
                                                        egui::Layout::right_to_left(
                                                            egui::Align::Center,
                                                        ),
                                                        |ui| {
                                                            widgets::icon_widget(
                                                                ui,
                                                                11.0,
                                                                IconKind::ChevronRight,
                                                                theme.text_3,
                                                            );
                                                            ui.label(
                                                                RichText::new(format!("{count}"))
                                                                    .size(9.5)
                                                                    .color(theme.text_3),
                                                            );
                                                        },
                                                    );
                                                }
                                                TreeEntry::Leaf(item) => {
                                                    let (ico, col) = if item.is_script {
                                                        (IconKind::Script, theme.sem_ok)
                                                    } else {
                                                        component_icon(&item.type_name, theme)
                                                    };
                                                    widgets::icon_widget(ui, 13.0, ico, col);
                                                    ui.label(
                                                        RichText::new(&item.display_name)
                                                            .size(11.5)
                                                            .color(theme.text),
                                                    );
                                                }
                                            });
                                        })
                                        .response
                                        .interact(Sense::click());
                                    if row.hovered() {
                                        state.add_component_selected_idx = idx;
                                    }
                                    if row.clicked() {
                                        match entry {
                                            TreeEntry::Category(cat, _) => {
                                                push_cat = Some(cat.clone());
                                            }
                                            TreeEntry::Leaf(item) => {
                                                chosen_type = Some(item.full_name.clone());
                                            }
                                        }
                                    }
                                }
                            });

                        if let Some(cat) = push_cat {
                            state.add_component_category_stack.push(cat);
                            state.add_component_selected_idx = 0;
                        }
                    }
                });
        });

    // Close when clicking outside the anchored popover (and outside the toggle button itself
    // so clicking "Add Component" cleanly toggles the popup closed on click release).
    if ui.input(|i| i.pointer.any_pressed())
        && let Some(ptr) = ui.input(|i| i.pointer.interact_pos())
        && !area_resp.response.rect.contains(ptr)
        && !state
            .add_component_btn_rect
            .is_some_and(|r| r.contains(ptr))
    {
        close_popup = true;
    }

    if let Some(comp_type) = chosen_type {
        let short_label = comp_type
            .rsplit('.')
            .next()
            .unwrap_or(&comp_type)
            .to_string();
        if all_go_ids.len() > 1 {
            bridge.send_command(
                NativeGuiCommand::MultiComponentAdd {
                    game_object_ids: all_go_ids.to_vec(),
                    type_name: comp_type,
                },
                format!("Add {short_label}"),
                RefreshFlags::new(true, true, false),
            );
        } else if let Some(first_go) = all_go_ids.first() {
            bridge.send_command(
                NativeGuiCommand::ComponentAdd {
                    game_object_id: first_go.clone(),
                    type_name: comp_type,
                },
                format!("Add {short_label}"),
                RefreshFlags::new(true, true, false),
            );
        }
        close_popup = true;
    }

    if close_popup {
        state.add_component_open = false;
        state.add_component_search.clear();
        state.add_component_category_stack.clear();
        state.add_component_selected_idx = 0;
    }
}

fn show_asset_inspector(
    ui: &mut Ui,
    state: &mut EditorState,
    bridge: &EditorBridge,
    theme: &Theme,
    asset_path: &str,
) {
    let info = state.inspected_asset_info.clone();
    let short_type = info
        .as_ref()
        .and_then(|v| v.get("shortType").and_then(|s| s.as_str()))
        .or_else(|| {
            state
                .assets
                .iter()
                .find(|a| a.path == asset_path)
                .map(|a| a.short_type.as_str())
        })
        .unwrap_or("Asset")
        .to_string();
    let full_type = info
        .as_ref()
        .and_then(|v| v.get("type").and_then(|s| s.as_str()))
        .unwrap_or(&short_type)
        .to_string();
    let guid = info
        .as_ref()
        .and_then(|v| v.get("guid").and_then(|s| s.as_str()))
        .or_else(|| {
            state
                .assets
                .iter()
                .find(|a| a.path == asset_path)
                .map(|a| a.guid.as_str())
        })
        .unwrap_or("")
        .to_string();
    let importer_type = info
        .as_ref()
        .and_then(|v| v.get("importerType").and_then(|s| s.as_str()))
        .unwrap_or("DefaultImporter")
        .to_string();
    let is_folder = info
        .as_ref()
        .and_then(|v| v.get("isFolder").and_then(|b| b.as_bool()))
        .unwrap_or(false);
    let file_name = asset_path.rsplit('/').next().unwrap_or(asset_path);
    let (ico, col) = widgets::asset_icon_and_color(&full_type, asset_path, is_folder, theme);

    // Header Card
    let card_avail_w = ui.available_width().max(120.0);
    egui::Frame::NONE
        .fill(theme.panel_alt)
        .stroke(Stroke::new(1.0, theme.border))
        .corner_radius(theme.small_radius())
        .inner_margin(Margin::same(10))
        .show(ui, |ui| {
            let inner_w = (card_avail_w - 22.0).max(100.0);
            ui.set_min_width(inner_w);
            ui.set_max_width(inner_w);
            ui.horizontal(|ui| {
                widgets::icon_widget(ui, 20.0, ico, col);
                let title_w = (inner_w - 102.0).max(60.0);
                ui.vertical(|ui| {
                    ui.set_max_width(title_w);
                    ui.spacing_mut().item_spacing.y = 2.0;
                    ui.add(
                        egui::Label::new(
                            RichText::new(file_name)
                                .size(13.0)
                                .strong()
                                .color(theme.text),
                        )
                        .truncate(),
                    )
                    .on_hover_text(file_name);
                    widgets::pill_badge(
                        ui,
                        theme.elevated,
                        col,
                        theme.border_strong,
                        &short_type,
                        true,
                    );
                });
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    if ui
                        .add(
                            egui::Button::new(
                                RichText::new("Reimport").size(11.0).color(theme.text),
                            )
                            .fill(theme.elevated)
                            .stroke(Stroke::new(1.0, theme.border_strong))
                            .corner_radius(theme.small_radius()),
                        )
                        .clicked()
                    {
                        bridge.send_command(
                            NativeGuiCommand::AssetReimport {
                                path: asset_path.to_string(),
                            },
                            "Reimport Asset",
                            RefreshFlags::new(false, true, true),
                        );
                        state.toast(format!("Reimporting {file_name}"));
                    }
                    if asset_path.to_ascii_lowercase().ends_with(".prefab")
                        && ui
                            .add(
                                egui::Button::new(
                                    RichText::new("Open Prefab")
                                        .size(11.0)
                                        .strong()
                                        .color(theme.sem_prefab),
                                )
                                .fill(theme.sem_prefab_bg)
                                .stroke(Stroke::new(1.0, theme.sem_prefab.linear_multiply(0.6)))
                                .corner_radius(theme.small_radius()),
                            )
                            .on_hover_text("Open Prefab asset in isolated Prefab Stage")
                            .clicked()
                    {
                        crate::app::request_prefab_stage_exit(
                            state,
                            bridge,
                            crate::state::PrefabStageExitAction::OpenPrefab {
                                asset_path: asset_path.to_string(),
                                opened_from_instance_id: None,
                                mode: 1,
                            },
                        );
                    }
                });
            });

            ui.add_space(6.0);
            ui.separator();
            ui.add_space(4.0);

            widgets::property_row(ui, theme, "Path", false, |ui| {
                ui.add(
                    egui::Label::new(
                        RichText::new(asset_path)
                            .size(10.5)
                            .monospace()
                            .color(theme.text_2),
                    )
                    .truncate(),
                )
                .on_hover_text(asset_path);
            });
            widgets::property_row(ui, theme, "GUID", false, |ui| {
                ui.add(
                    egui::Label::new(
                        RichText::new(if guid.is_empty() { "—" } else { &guid })
                            .size(10.5)
                            .monospace()
                            .color(theme.text_3),
                    )
                    .truncate(),
                );
            });
            widgets::property_row(ui, theme, "Importer", false, |ui| {
                let short_imp = importer_type.rsplit('.').next().unwrap_or(&importer_type);
                ui.add(
                    egui::Label::new(RichText::new(short_imp).size(11.0).color(theme.text_2))
                        .truncate(),
                )
                .on_hover_text(&importer_type);
            });
        });

    // Specialized Unity 6000.0 Asset Importer / Material / .asmdef / Script / Prefab / Scene Inspector
    let specialized_handled = super::asset_inspectors::show_specialized_asset_inspector(
        ui, state, bridge, theme, asset_path,
    );

    // Editable Asset Serialized Properties (fallback for ScriptableObject & generic assets)
    let available_layers = state.available_layers();
    if !specialized_handled && !state.inspected_asset_props.is_empty() {
        let props_card_w = ui.available_width().max(120.0);
        egui::Frame::NONE
            .fill(theme.panel)
            .stroke(Stroke::new(1.0, theme.border))
            .corner_radius(theme.small_radius())
            .inner_margin(Margin::same(10))
            .show(ui, |ui| {
                let inner_w = (props_card_w - 22.0).max(100.0);
                ui.set_min_width(inner_w);
                ui.set_max_width(inner_w);
                ui.label(
                    RichText::new("Asset Properties")
                        .size(11.5)
                        .strong()
                        .color(theme.text),
                );
                ui.add_space(4.0);
                let target = PropTarget::Asset { asset_path };
                for prop in state.inspected_asset_props.iter_mut() {
                    property_drawers::draw_serialized_prop(
                        ui,
                        theme,
                        prop,
                        target,
                        None,
                        &available_layers,
                        &mut state.object_picker,
                        &mut state.active_live_drag,
                        bridge,
                    );
                }
            });
    }

    // Dependencies List
    let deps: Vec<String> = info
        .as_ref()
        .and_then(|v| v.get("dependencies").and_then(|d| d.as_array()))
        .map(|arr| {
            arr.iter()
                .filter_map(|x| x.as_str().map(str::to_string))
                .collect()
        })
        .unwrap_or_default();

    let mut select_dep: Option<String> = None;
    egui::Frame::NONE
        .fill(theme.panel)
        .stroke(Stroke::new(1.0, theme.border))
        .corner_radius(theme.small_radius())
        .inner_margin(Margin::same(10))
        .show(ui, |ui| {
            ui.set_max_width(ui.available_width().max(80.0));
            egui::CollapsingHeader::new(
                RichText::new(format!("Dependencies ({})", deps.len()))
                    .size(11.5)
                    .strong()
                    .color(theme.text),
            )
            .id_salt(("asset_deps", asset_path))
            .default_open(!deps.is_empty() && deps.len() <= 12)
            .show(ui, |ui| {
                if deps.is_empty() {
                    ui.label(
                        RichText::new("No external asset dependencies.")
                            .size(10.5)
                            .color(theme.text_3),
                    );
                } else {
                    for dep in &deps {
                        let (d_ico, d_col) = widgets::asset_icon_and_color("", dep, false, theme);
                        ui.horizontal(|ui| {
                            widgets::icon_widget(ui, 12.0, d_ico, d_col);
                            if ui
                                .add(
                                    egui::Label::new(
                                        RichText::new(dep).size(10.5).color(theme.text_2),
                                    )
                                    .truncate()
                                    .sense(Sense::click()),
                                )
                                .on_hover_text("Click to inspect asset")
                                .clicked()
                            {
                                select_dep = Some(dep.clone());
                            }
                        });
                    }
                }
            });
        });

    if let Some(dep_path) = select_dep {
        state.selected_asset_path = Some(dep_path);
        state.inspector_dirty = true;
    }
}

// ── Helpers ──────────────────────────────────────────────────────────────────────────────────────

fn collect_all_tags(state: &EditorState) -> Vec<String> {
    if let Some(arr) = state
        .tags_layers_raw
        .get("tags")
        .and_then(|t| t.get("all"))
        .and_then(|v| v.as_array())
    {
        let tags: Vec<String> = arr
            .iter()
            .filter_map(|v| v.as_str().map(str::to_string))
            .collect();
        if !tags.is_empty() {
            return tags;
        }
    }
    state.available_tags()
}

fn component_icon(short_name: &str, theme: &Theme) -> (IconKind, Color32) {
    let lower = short_name.to_ascii_lowercase();
    if lower == "transform" {
        (IconKind::TransformTool, theme.sem_prefab)
    } else if lower.contains("camera") {
        (IconKind::Camera, theme.sem_prefab)
    } else if lower.contains("light") {
        (IconKind::Light, theme.sem_warn)
    } else if lower.contains("audio") {
        (IconKind::Audio, theme.sem_prefab)
    } else if lower.contains("animator") {
        (IconKind::Animator, theme.sem_prefab)
    } else if lower.contains("animation") {
        (IconKind::Animation, theme.sem_prefab)
    } else if lower.contains("mesh") || lower.contains("renderer") {
        (IconKind::Mesh, theme.sem_y)
    } else if lower.contains("collider") {
        (IconKind::Gizmo, theme.sem_prefab)
    } else if lower.contains("rigidbody") || lower.contains("joint") {
        (IconKind::Cube, theme.sem_prefab)
    } else if lower.contains("canvas")
        || lower.contains("image")
        || lower.contains("button")
        || lower.contains("text")
        || lower.contains("rect")
    {
        (IconKind::RectTool, theme.sem_prefab)
    } else {
        (IconKind::Script, theme.sem_ok)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::{
        bridge::EditorBridge,
        panels::property_drawers::{
            commit_coalesced_edit, flags_enum_summary, is_drag_compatible_with_object_field,
        },
        state::{EditorState, SceneTree, TransformData},
        theme::ThemePreset,
        widgets::{DragChange, drag_scrub_speed_multiplier},
    };
    use serde_json::json;
    use std::sync::Arc;
    use unbound_mcp::SharedState;

    fn make_item(menu_path: &str, type_name: &str, is_script: bool) -> ComponentCatalogItem {
        let (cat, disp) = menu_path
            .rsplit_once('/')
            .map(|(c, d)| (c.to_string(), d.to_string()))
            .unwrap_or_else(|| ("Miscellaneous".into(), menu_path.into()));
        ComponentCatalogItem {
            menu_path: menu_path.into(),
            category: cat,
            display_name: disp,
            type_name: type_name.into(),
            full_name: if is_script {
                type_name.into()
            } else {
                format!("UnityEngine.{type_name}")
            },
            is_script,
            order: 0,
        }
    }

    #[test]
    fn add_component_fuzzy_ranking_and_keyboard_nav() {
        let box_col = make_item("Physics/BoxCollider", "BoxCollider", false);
        let mesh_col = make_item("Physics/MeshCollider", "MeshCollider", false);
        let mesh_ren = make_item("Rendering/MeshRenderer", "MeshRenderer", false);
        let hero_script = make_item("Gameplay/HeroController", "HeroController", true);

        let exact = fuzzy_score_component("BoxCollider", &box_col).unwrap();
        let prefix = fuzzy_score_component("Box", &box_col).unwrap();
        let camel = fuzzy_score_component("bc", &box_col).unwrap();
        let sub = fuzzy_score_component("Collider", &box_col).unwrap();
        let fuzzy = fuzzy_score_component("bldr", &box_col).unwrap();

        assert!(exact > prefix);
        assert!(prefix > camel);
        assert!(camel > sub);
        assert!(sub > fuzzy);
        assert!(fuzzy_score_component("zzz", &box_col).is_none());
        assert!(fuzzy_score_component("mr", &mesh_ren).is_some());
        assert!(fuzzy_score_component("hc", &hero_script).is_some());
        assert!(
            fuzzy_score_component("Mesh", &mesh_col).unwrap()
                > fuzzy_score_component("Mesh", &box_col).unwrap_or(0)
        );

        let mut idx = 0usize;
        assert_eq!(
            step_popup_keyboard_nav(&mut idx, 3, false, true, false, false),
            PopupKeyAction::None
        );
        assert_eq!(idx, 1);
        assert_eq!(
            step_popup_keyboard_nav(&mut idx, 3, true, false, false, false),
            PopupKeyAction::None
        );
        assert_eq!(idx, 0);
        // Up from 0 wraps to last item
        assert_eq!(
            step_popup_keyboard_nav(&mut idx, 3, true, false, false, false),
            PopupKeyAction::None
        );
        assert_eq!(idx, 2);
        assert_eq!(
            step_popup_keyboard_nav(&mut idx, 3, false, false, true, false),
            PopupKeyAction::Select(2)
        );
        assert_eq!(
            step_popup_keyboard_nav(&mut idx, 3, false, false, false, true),
            PopupKeyAction::Close
        );
    }

    #[test]
    fn drag_scrub_modifiers_and_single_undo_coalescing() {
        assert_eq!(drag_scrub_speed_multiplier(egui::Modifiers::NONE), 1.0);
        assert_eq!(drag_scrub_speed_multiplier(egui::Modifiers::SHIFT), 5.0);
        assert_eq!(drag_scrub_speed_multiplier(egui::Modifiers::ALT), 0.1);
        assert_eq!(drag_scrub_speed_multiplier(egui::Modifiers::CTRL), 0.1);

        let shared = Arc::new(SharedState::new());
        let bridge = EditorBridge::new(shared);
        let mut live_drag = None;

        // 3 drag updates -> 1 UndoBeginGroup + 1 coalesced MultiPropertySet
        for v in [1.0f32, 2.0, 3.0] {
            commit_coalesced_edit(
                &mut live_drag,
                &bridge,
                "prop::c1::m_Intensity",
                "Edit Intensity",
                NativeGuiCommand::MultiPropertySet {
                    target_ids: vec!["comp:1:10".into(), "comp:1:20".into()],
                    property_path: "m_Intensity".into(),
                    value: json!(v),
                    undo_group_name: None,
                },
                DragChange {
                    changed: true,
                    dragging: true,
                    stopped: false,
                },
                RefreshFlags::INSPECTOR,
            );
        }
        // Release -> final coalesced write + 1 UndoEndGroup { collapse: true }
        commit_coalesced_edit(
            &mut live_drag,
            &bridge,
            "prop::c1::m_Intensity",
            "Edit Intensity",
            NativeGuiCommand::MultiPropertySet {
                target_ids: vec!["comp:1:10".into(), "comp:1:20".into()],
                property_path: "m_Intensity".into(),
                value: json!(3.5f32),
                undo_group_name: None,
            },
            DragChange {
                changed: false,
                dragging: false,
                stopped: true,
            },
            RefreshFlags::INSPECTOR,
        );
        assert!(live_drag.is_none());

        let mut cmds = Vec::new();
        while let Some(c) = bridge.pop_native_command() {
            cmds.push(c.command);
        }
        assert_eq!(cmds.len(), 3);
        assert!(matches!(cmds[0], NativeGuiCommand::UndoBeginGroup { .. }));
        assert!(matches!(
            &cmds[1],
            NativeGuiCommand::MultiPropertySet { value, .. } if value.as_f64() == Some(3.5)
        ));
        assert!(matches!(
            cmds[2],
            NativeGuiCommand::UndoEndGroup { collapse: true }
        ));
    }

    #[test]
    fn object_field_drag_compatibility_and_flags_and_static_bitmask() {
        let mat_drag = InspectorDragPayload::ProjectAsset {
            path: "Assets/Mats/Metal.mat".into(),
            asset_type: "UnityEngine.Material".into(),
            short_type: "Material".into(),
        };
        assert!(is_drag_compatible_with_object_field(&mat_drag, "Material"));
        assert!(is_drag_compatible_with_object_field(&mat_drag, "Object"));
        assert!(!is_drag_compatible_with_object_field(
            &mat_drag,
            "AudioClip"
        ));

        let go_drag = InspectorDragPayload::HierarchyObject {
            id: "go:1:100".into(),
            name: "Player".into(),
            component_short_names: vec!["Transform".into(), "BoxCollider".into(), "Light".into()],
            component_full_names: vec![
                "UnityEngine.Transform".into(),
                "UnityEngine.BoxCollider".into(),
                "UnityEngine.Light".into(),
            ],
        };
        assert!(is_drag_compatible_with_object_field(&go_drag, "GameObject"));
        assert!(is_drag_compatible_with_object_field(&go_drag, "Transform"));
        assert!(is_drag_compatible_with_object_field(&go_drag, "Collider"));
        assert!(is_drag_compatible_with_object_field(&go_drag, "Light"));
        assert!(!is_drag_compatible_with_object_field(&go_drag, "Camera"));

        // StaticEditorFlags toggle masks (off -> set, mixed -> set, all on -> clear)
        assert_eq!(static_editor_flags_toggle_masks(0, 0, 1), (1, 0));
        assert_eq!(static_editor_flags_toggle_masks(0, 1, 1), (1, 0));
        assert_eq!(static_editor_flags_toggle_masks(1 | 4, 1 | 4, 1), (0, 1));

        // [Flags] enum summary
        let names: Vec<String> = ["Jump", "Dash", "Glide"]
            .iter()
            .map(|s| (*s).into())
            .collect();
        let vals = [1i64, 2, 4];
        assert_eq!(flags_enum_summary(0, &names, &vals), "Nothing");
        assert_eq!(flags_enum_summary(2, &names, &vals), "Dash");
        assert_eq!(flags_enum_summary(1 | 4, &names, &vals), "Mixed...");
        assert_eq!(flags_enum_summary(1 | 2 | 4, &names, &vals), "Everything");
        assert_eq!(flags_enum_summary(-1, &names, &vals), "Everything");
    }

    #[test]
    fn multi_object_shared_components_and_mixed_value_rendering() {
        let mut go_a = GameObjectNode {
            id: "go:1:1".into(),
            instance_id: 1,
            name: "CubeA".into(),
            active_self: true,
            active_in_hierarchy: true,
            tag: "Player".into(),
            layer: 0,
            components: vec![
                ComponentSummary {
                    id: "comp:1:10".into(),
                    type_name: "UnityEngine.Transform".into(),
                    short_name: "Transform".into(),
                    enabled: None,
                },
                ComponentSummary {
                    id: "comp:1:11".into(),
                    type_name: "UnityEngine.Light".into(),
                    short_name: "Light".into(),
                    enabled: Some(true),
                },
                ComponentSummary {
                    id: "comp:1:12".into(),
                    type_name: "UnityEngine.BoxCollider".into(),
                    short_name: "BoxCollider".into(),
                    enabled: Some(true),
                },
            ],
            ..Default::default()
        };
        let go_b = GameObjectNode {
            id: "go:1:2".into(),
            instance_id: 2,
            name: "CubeB".into(),
            active_self: false,
            active_in_hierarchy: false,
            tag: "Untagged".into(),
            layer: 5,
            components: vec![
                ComponentSummary {
                    id: "comp:1:20".into(),
                    type_name: "UnityEngine.Transform".into(),
                    short_name: "Transform".into(),
                    enabled: None,
                },
                ComponentSummary {
                    id: "comp:1:21".into(),
                    type_name: "UnityEngine.Light".into(),
                    short_name: "Light".into(),
                    enabled: Some(false),
                },
            ],
            ..Default::default()
        };

        let pair = [go_a.clone(), go_b.clone()];
        let shared = collect_shared_component_groups(&pair);
        assert_eq!(shared.len(), 2); // Transform + Light (BoxCollider not on go_b)
        assert_eq!(shared[1].primary.short_name, "Light");
        assert_eq!(shared[1].comp_ids, vec!["comp:1:11", "comp:1:21"]);
        assert_eq!(shared[1].enabled_state, EnabledGroupState::Mixed);

        // Render full Inspector with multi-object mixed values + UBP2 rich attributes in headless egui
        let shared_state = Arc::new(SharedState::new());
        let bridge = EditorBridge::new(shared_state);
        let mut state = EditorState::new(ThemePreset::Noir);
        go_a.components[1].short_name = "Light".into();
        state.scenes = vec![SceneTree {
            name: "Test".into(),
            is_loaded: true,
            is_active: true,
            roots: vec![go_a, go_b],
            ..Default::default()
        }];
        state.selected_ids = vec!["go:1:1".into(), "go:1:2".into()];
        state.active_selection_id = Some("go:1:1".into());
        state.inspected_transform = Some(TransformData {
            go_id: "go:1:1".into(),
            local_position: [1.0, 2.0, 3.0],
            local_scale: [1.0, 1.0, 1.0],
            pos_mixed: 0b010, // Y differs
            static_flags_and: 1,
            static_flags_or: 5, // BatchingStatic mixed
            ..Default::default()
        });
        state.inspected_component_props.insert(
            "comp:1:11".into(),
            vec![
                SerializedProp {
                    property_path: "m_Intensity".into(),
                    name: "m_Intensity".into(),
                    property_type: "Float".into(),
                    type_name: "float".into(),
                    has_multiple_different_values: true,
                    headers: vec!["Lighting".into()],
                    space_height: Some(8.0),
                    tooltip: Some("Brightness".into()),
                    range: Some((0.0, 10.0)),
                    value: json!(2.0),
                    ..Default::default()
                },
                SerializedProp {
                    property_path: "m_Flags".into(),
                    name: "m_Flags".into(),
                    property_type: "Enum".into(),
                    type_name: "FlagsEnum".into(),
                    is_flags_enum: true,
                    value: json!({
                        "index": 0,
                        "value": 5,
                        "name": "A",
                        "enumNames": ["A", "B", "C"],
                        "enumValues": [1, 2, 4]
                    }),
                    ..Default::default()
                },
                SerializedProp {
                    property_path: "m_Notes".into(),
                    name: "m_Notes".into(),
                    property_type: "String".into(),
                    type_name: "string".into(),
                    text_area: Some((2, 4)),
                    value: json!("Line 1\nLine 2"),
                    ..Default::default()
                },
            ],
        );

        let ctx = egui::Context::default();
        let raw = egui::RawInput {
            screen_rect: Some(egui::Rect::from_min_size(
                pos2(0.0, 0.0),
                vec2(360.0, 720.0),
            )),
            ..Default::default()
        };
        let mut out = ctx.run_ui(raw, |ui| {
            show(ui, &mut state, &bridge);
        });
        out.textures_delta.clear();
        assert!(!out.shapes.is_empty());

        // Also render in Debug mode to verify Debug metadata & raw fields render cleanly
        state.inspector_debug_mode = true;
        let mut out_debug = ctx.run_ui(
            egui::RawInput {
                screen_rect: Some(egui::Rect::from_min_size(
                    pos2(0.0, 0.0),
                    vec2(360.0, 720.0),
                )),
                ..Default::default()
            },
            |ui| {
                show(ui, &mut state, &bridge);
            },
        );
        out_debug.textures_delta.clear();
        assert!(!out_debug.shapes.is_empty());
    }
}
