//! Unity-style Inspector panel supporting GameObject headers, Prefab instance bars & overrides,
//! collapsible Component cards, C# `[CustomEditor]` IMGUI/UI Toolkit streams, Add Component
//! catalog, and Asset inspection.

use crate::{
    bridge::{EditorBridge, NativeGuiCommand, NativeGuiRequest, RefreshFlags},
    imgui_stream,
    layout::EditorTab,
    panels::{
        builtin_inspectors,
        property_drawers::{self, PropTarget},
    },
    state::{ComponentSummary, EditorState, GameObjectNode, SerializedProp},
    theme::Theme,
    widgets::{self, IconKind},
};
use egui::{Color32, FontId, Margin, RichText, Sense, Stroke, Ui, vec2};
use serde_json::{Value, json};
use std::collections::HashSet;

const ADD_COMPONENT_CATALOG: &[(&str, &[&str])] = &[
    (
        "Physics",
        &[
            "Rigidbody",
            "BoxCollider",
            "SphereCollider",
            "CapsuleCollider",
            "MeshCollider",
            "CharacterController",
            "HingeJoint",
            "FixedJoint",
            "SpringJoint",
            "ConfigurableJoint",
            "Rigidbody2D",
            "BoxCollider2D",
            "CircleCollider2D",
            "CapsuleCollider2D",
            "PolygonCollider2D",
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
            "ReflectionProbe",
            "LODGroup",
            "Skybox",
        ],
    ),
    (
        "Audio",
        &["AudioSource", "AudioListener", "AudioReverbZone"],
    ),
    (
        "UI",
        &[
            "Canvas",
            "CanvasScaler",
            "GraphicRaycaster",
            "CanvasGroup",
            "Image",
            "RawImage",
            "Text",
            "Button",
            "Toggle",
            "Slider",
            "ScrollRect",
            "HorizontalLayoutGroup",
            "VerticalLayoutGroup",
            "GridLayoutGroup",
            "LayoutElement",
            "ContentSizeFitter",
        ],
    ),
    (
        "Effects",
        &["ParticleSystem", "Animator", "Animation", "LensFlare"],
    ),
    (
        "Navigation",
        &["NavMeshAgent", "NavMeshObstacle", "OffMeshLink"],
    ),
];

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
}

pub fn show(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    let inspected_go = state
        .effective_inspected_go_id()
        .and_then(|id| state.find_gameobject(id))
        .cloned();

    egui::ScrollArea::vertical()
        .id_salt("inspector_main_scroll")
        .auto_shrink([false, false])
        .show(ui, |ui| {
            let avail_w = ui.available_width().max(120.0);
            ui.set_max_width(avail_w);
            egui::Frame::NONE.inner_margin(Margin::ZERO).show(ui, |ui| {
                let inner_w = avail_w;
                ui.set_min_width(inner_w);
                ui.set_max_width(inner_w);
                ui.spacing_mut().item_spacing.y = 4.0;
                if let Some(node) = inspected_go {
                    show_gameobject_inspector(ui, state, bridge, &theme, &node);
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
            });
        });
}

fn show_gameobject_inspector(
    ui: &mut Ui,
    state: &mut EditorState,
    bridge: &EditorBridge,
    theme: &Theme,
    node: &GameObjectNode,
) {
    let go_id = node.id.clone();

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

            // Row 1: Icon | Active checkbox | Name field | Static checkbox
            ui.horizontal(|ui| {
                ui.set_max_width(inner_w);
                ui.spacing_mut().item_spacing.x = 6.0;
                let (ico, ico_col) = if node.is_prefab_instance {
                    (IconKind::Prefab, theme.sem_prefab)
                } else {
                    (IconKind::Cube, theme.text_2)
                };
                widgets::icon_widget(ui, 21.0, ico, ico_col);

                let mut active = node.active_self;
                if ui
                    .checkbox(&mut active, "")
                    .on_hover_text("Active Self")
                    .changed()
                {
                    bridge.send_command(
                        NativeGuiCommand::GameObjectModify {
                            id: go_id.clone(),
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

                let needs_sync = state
                    .inspector_name_edit
                    .as_ref()
                    .is_none_or(|(id, _)| id != &go_id);
                if needs_sync {
                    state.inspector_name_edit = Some((go_id.clone(), node.name.clone()));
                }
                if let Some((_, ref mut name_buf)) = state.inspector_name_edit {
                    let name_w = (ui.available_width() - 62.0).max(40.0);
                    let resp = ui.add(
                        egui::TextEdit::singleline(name_buf)
                            .desired_width(name_w)
                            .clip_text(true)
                            .font(FontId::proportional(12.0)),
                    );
                    let enter = resp.has_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter));
                    if (resp.lost_focus() || enter) && name_buf.trim() != node.name {
                        let trimmed = name_buf.trim().to_string();
                        if !trimmed.is_empty() {
                            bridge.send_command(
                                NativeGuiCommand::GameObjectModify {
                                    id: go_id.clone(),
                                    name: Some(trimmed),
                                    active: None,
                                    tag: None,
                                    layer: None,
                                    is_static: None,
                                    parent_id: None,
                                    world_position_stays: None,
                                    sibling_index: None,
                                    undo_group_name: None,
                                },
                                "Rename GameObject",
                                RefreshFlags::new(true, true, false),
                            );
                        }
                    }
                }

                let mut is_static = node.is_static;
                if ui
                    .checkbox(
                        &mut is_static,
                        RichText::new("Static").size(12.0).color(theme.text_2),
                    )
                    .changed()
                {
                    let flags: i64 = if is_static { i32::MAX as i64 } else { 0 };
                    bridge.send_command(
                        NativeGuiCommand::PropertySet {
                            target_id: go_id.clone(),
                            property_path: "m_StaticEditorFlags".into(),
                            value: json!(flags),
                            undo_group_name: None,
                        },
                        "Toggle Static",
                        RefreshFlags::new(true, true, false),
                    );
                }
            });

            // Row 2: Tag dropdown | Layer dropdown
            let tags = collect_all_tags(state);
            let layers = state.available_layers();
            let cur_layer_name = state.layer_name(node.layer);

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
                    .selected_text(crate::theme::field_text(&node.tag, theme))
                    .width(combo_w)
                    .truncate()
                    .show_ui(ui, |ui| {
                        for tag in &tags {
                            if ui.selectable_label(&node.tag == tag, tag).clicked()
                                && &node.tag != tag
                            {
                                bridge.send_command(
                                    NativeGuiCommand::GameObjectModify {
                                        id: go_id.clone(),
                                        name: None,
                                        active: None,
                                        tag: Some(tag.clone()),
                                        layer: None,
                                        is_static: None,
                                        parent_id: None,
                                        world_position_stays: None,
                                        sibling_index: None,
                                        undo_group_name: None,
                                    },
                                    "Change Tag",
                                    RefreshFlags::new(true, true, false),
                                );
                            }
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
                                .selectable_label(node.layer == idx, format!("{idx}: {lname}"))
                                .clicked()
                                && node.layer != idx
                            {
                                bridge.send_command(
                                    NativeGuiCommand::GameObjectModify {
                                        id: go_id.clone(),
                                        name: None,
                                        active: None,
                                        tag: None,
                                        layer: Some(idx),
                                        is_static: None,
                                        parent_id: None,
                                        world_position_stays: None,
                                        sibling_index: None,
                                        undo_group_name: None,
                                    },
                                    "Change Layer",
                                    RefreshFlags::new(true, true, false),
                                );
                            }
                        }
                    });
            });
        });

    // 2. Prefab Stage Read-Only Model Asset Banner OR Prefab Instance Bar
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
    } else if node.is_prefab_instance {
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
        // 3. Transform / RectTransform Card (Unity replaces Transform with RectTransform on UI objects)
        ui.add_enabled_ui(!is_in_context_root, |ui| {
            let rect_transform_comp_id = node
                .components
                .iter()
                .find(|c| c.short_name == "RectTransform")
                .map(|c| c.id.as_str());
            if let Some(rect_id) = rect_transform_comp_id {
                builtin_inspectors::draw_rect_transform_card(
                    ui,
                    state,
                    bridge,
                    &go_id,
                    rect_id,
                    node.is_prefab_instance,
                );
            } else {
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
                    transform_comp_id,
                    node.is_prefab_instance,
                );
            }
        });

        // 4. Component Cards (excluding Transform/RectTransform, which have their dedicated card above)
        let overridden_paths: Option<HashSet<String>> = if node.is_prefab_instance {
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

        for (comp_idx, comp) in node.components.iter().enumerate() {
            if comp.short_name == "Transform" || comp.short_name == "RectTransform" {
                continue;
            }
            show_component_card(
                ui,
                state,
                bridge,
                theme,
                &go_id,
                node.is_prefab_instance,
                comp,
                comp_idx,
                total_comps,
                overridden_paths.as_ref(),
                &available_layers,
            );
        }

        // 5. Add Component Button & Searchable Categorized Popup
        ui.add_space(14.);
        let add_btn_w = (ui.available_width() - 16.0).clamp(100.0, 206.0);
        ui.vertical_centered(|ui| {
            if ui
                .add_sized(
                    vec2(add_btn_w, 30.0),
                    widgets::action_button(theme, "Add Component"),
                )
                .clicked()
            {
                state.add_component_open = !state.add_component_open;
                if state.add_component_open {
                    state.add_component_search.clear();
                }
            }
        });
    });

    if state.add_component_open {
        show_add_component_popup(ui, state, bridge, theme, &go_id);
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
    is_prefab_instance: bool,
    comp: &ComponentSummary,
    comp_idx: usize,
    total_comps: usize,
    overridden_paths: Option<&HashSet<String>>,
    available_layers: &[(i32, String)],
) {
    let comp_id = comp.id.clone();
    let collapsed = state.inspector_collapsed_comps.contains(&comp_id);
    let custom_gui = state
        .inspected_custom_gui
        .get(&comp_id)
        .filter(|g| g.has_custom_editor && g.error.is_none() && !g.commands.is_empty())
        .cloned();
    let has_custom = custom_gui.is_some();

    let can_move_up = comp_idx > 1;
    let can_move_down = comp_idx + 1 < total_comps;
    let can_paste = state
        .inspector_clipboard
        .as_ref()
        .is_some_and(|(t, _)| t == &comp.type_name);

    let mut toggle_collapse = false;
    let mut action_remove = false;
    let mut action_move_up = false;
    let mut action_move_down = false;
    let mut action_copy = false;
    let mut action_paste = false;
    let mut action_reset = false;

    let card_avail_w = ui.available_width().max(120.0);
    egui::Frame::NONE.fill(theme.panel).show(ui, |ui| {
        let card_inner_w = card_avail_w;
        ui.set_min_width(card_inner_w);
        ui.set_max_width(card_inner_w);
        ui.spacing_mut().item_spacing.y = 0.;
        // Collapsed groups have no body padding to separate their title bars.
        if collapsed {
            ui.add_space(2.);
        }
        // Component Card Header
        egui::Frame::NONE
            .fill(theme.elevated)
            .inner_margin(Margin::symmetric(10, 4))
            .show(ui, |ui| {
                let hdr_w = (card_inner_w - 20.0).max(100.0);
                ui.set_min_width(hdr_w);
                ui.set_max_width(hdr_w);
                ui.horizontal(|ui| {
                    ui.spacing_mut().item_spacing.x = 7.;
                    let chev = if collapsed {
                        IconKind::ChevronRight
                    } else {
                        IconKind::ChevronDown
                    };
                    let chev_resp =
                        widgets::icon_widget(ui, 12.0, chev, theme.text_3).interact(Sense::click());
                    let (c_ico, c_col) = component_icon(&comp.short_name, theme);
                    widgets::icon_widget(ui, 16.0, c_ico, c_col);

                    let title_max_w =
                        (ui.available_width() - if has_custom { 98. } else { 52. }).max(40.);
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
                        if let Some(mut enabled) = comp.enabled
                            && ui
                                .checkbox(&mut enabled, "")
                                .on_hover_text("Component enabled")
                                .changed()
                        {
                            bridge.send_command(
                                NativeGuiCommand::ComponentSetEnabled {
                                    id: comp_id.clone(),
                                    enabled,
                                },
                                format!("Toggle {}", comp.short_name),
                                RefreshFlags::new(true, true, false),
                            );
                        }

                        egui::Popup::menu(&button).show(|ui| {
                            if ui.button("Reset").clicked() {
                                action_reset = true;
                                ui.close();
                            }
                            ui.separator();
                            if ui.button("Remove Component").clicked() {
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
                                .add_enabled(can_paste, egui::Button::new("Paste Component Values"))
                                .clicked()
                            {
                                action_paste = true;
                                ui.close();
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
                    ui.set_min_width(body_w);
                    ui.set_max_width(body_w);
                    ui.spacing_mut().item_spacing.y =
                        crate::theme::PROPERTY_PITCH - crate::theme::FIELD_HEIGHT;
                    if let Some(stream) = custom_gui {
                        if let Some(err) = &stream.error {
                            ui.colored_label(theme.sem_err, err);
                        }
                        let mut events = imgui_stream::render_gui_stream(
                            ui,
                            theme,
                            &comp_id,
                            &stream.commands,
                            &mut state.inspector_custom_foldouts,
                        );
                        property_drawers::handle_picker_event(
                            &mut events,
                            &mut state.object_picker,
                            bridge,
                            || crate::state::PickerTarget::Inspector {
                                go_id: go_id.to_string(),
                                comp_id: comp_id.clone(),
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
                                comp_type: &comp.type_name,
                                is_prefab_instance,
                            };
                            if !builtin_inspectors::try_draw_builtin_component_body(
                                ui,
                                theme,
                                &comp.type_name,
                                props,
                                target,
                                overridden_paths,
                                available_layers,
                                &mut state.object_picker,
                                &mut state.active_live_drag,
                                bridge,
                            ) {
                                for prop in props.iter_mut() {
                                    if matches!(
                                        prop.name.as_str(),
                                        "m_Enabled" | "m_GameObject" | "m_Script"
                                    ) {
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
        bridge.send_command(
            NativeGuiCommand::ComponentRemove { id: comp_id },
            format!("Remove {}", comp.short_name),
            RefreshFlags::new(true, true, false),
        );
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
            state.toast(format!("Copied {} values", comp.short_name));
        }
    } else if action_paste {
        if let Some((clip_type, clip_props)) = state.inspector_clipboard.clone()
            && clip_type == comp.type_name
        {
            for prop in clip_props {
                if prop.name == "m_Script"
                    || prop.name == "m_Enabled"
                    || prop.name == "m_GameObject"
                {
                    continue;
                }
                bridge.send_command(
                    NativeGuiCommand::PropertySet {
                        target_id: comp_id.clone(),
                        property_path: prop.property_path,
                        value: prop.value,
                        undo_group_name: None,
                    },
                    format!("Paste {}", comp.short_name),
                    RefreshFlags::new(false, true, false),
                );
            }
            state.toast(format!("Pasted {} values", comp.short_name));
        }
    } else if action_reset {
        if let Some(props) = state.inspected_component_props.get(&comp_id).cloned() {
            let mut reset_count = 0usize;
            for prop in &props {
                if let Some(default_val) = default_reset_value_for_prop(prop) {
                    bridge.send_command(
                        NativeGuiCommand::PropertySet {
                            target_id: comp_id.clone(),
                            property_path: prop.property_path.clone(),
                            value: default_val,
                            undo_group_name: None,
                        },
                        format!("Reset {}", comp.short_name),
                        RefreshFlags::new(false, true, false),
                    );
                    reset_count += 1;
                }
            }
            if reset_count > 0 {
                state.toast(format!("Reset {}", comp.short_name));
            }
        }
    }
}

fn show_add_component_popup(
    ui: &mut Ui,
    state: &mut EditorState,
    bridge: &EditorBridge,
    theme: &Theme,
    go_id: &str,
) {
    let mut chosen_type: Option<String> = None;
    let mut open = state.add_component_open;

    egui::Window::new("Add Component")
        .id(egui::Id::NULL.with("unbound_add_component_popup"))
        .open(&mut open)
        .collapsible(false)
        .resizable(true)
        .default_size(vec2(300.0, 360.0))
        .anchor(egui::Align2::CENTER_CENTER, vec2(0.0, 0.0))
        .show(ui.ctx(), |ui| {
            widgets::search_field(
                ui,
                theme,
                &mut state.add_component_search,
                "Search components or scripts...",
            );
            ui.add_space(6.0);

            let query = state.add_component_search.trim().to_ascii_lowercase();

            // Discover user C# scripts from cached assets.
            let script_names: Vec<String> = state
                .assets
                .iter()
                .filter(|a| !a.is_folder && a.path.to_ascii_lowercase().ends_with(".cs"))
                .filter_map(|a| {
                    a.name
                        .strip_suffix(".cs")
                        .or_else(|| a.name.strip_suffix(".CS"))
                })
                .filter(|name| query.is_empty() || name.to_ascii_lowercase().contains(&query))
                .map(str::to_string)
                .take(80)
                .collect();

            egui::ScrollArea::vertical()
                .id_salt("add_component_scroll")
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 3.0;
                    let mut any_match = false;

                    for &(category, items) in ADD_COMPONENT_CATALOG {
                        let matched: Vec<&str> = items
                            .iter()
                            .copied()
                            .filter(|name| {
                                query.is_empty()
                                    || name.to_ascii_lowercase().contains(&query)
                                    || category.to_ascii_lowercase().contains(&query)
                            })
                            .collect();
                        if matched.is_empty() {
                            continue;
                        }
                        any_match = true;
                        let default_open =
                            !query.is_empty() || category == "Physics" || category == "Rendering";
                        egui::CollapsingHeader::new(
                            RichText::new(category)
                                .size(11.5)
                                .strong()
                                .color(theme.text),
                        )
                        .id_salt(("add_comp_cat", category))
                        .default_open(default_open)
                        .show(ui, |ui| {
                            for comp_name in matched {
                                let (ico, col) = component_icon(comp_name, theme);
                                ui.horizontal(|ui| {
                                    widgets::icon_widget(ui, 12.0, ico, col);
                                    if ui
                                        .add(
                                            egui::Button::new(
                                                RichText::new(comp_name)
                                                    .size(11.5)
                                                    .color(theme.text),
                                            )
                                            .frame(false),
                                        )
                                        .clicked()
                                    {
                                        chosen_type = Some(comp_name.to_string());
                                    }
                                });
                            }
                        });
                    }

                    if !script_names.is_empty() {
                        any_match = true;
                        egui::CollapsingHeader::new(
                            RichText::new(format!("Scripts ({})", script_names.len()))
                                .size(11.5)
                                .strong()
                                .color(theme.text),
                        )
                        .id_salt("add_comp_cat_scripts")
                        .default_open(!query.is_empty())
                        .show(ui, |ui| {
                            for script in &script_names {
                                ui.horizontal(|ui| {
                                    widgets::icon_widget(ui, 12.0, IconKind::Script, theme.sem_ok);
                                    if ui
                                        .add(
                                            egui::Button::new(
                                                RichText::new(script).size(11.5).color(theme.text),
                                            )
                                            .frame(false),
                                        )
                                        .clicked()
                                    {
                                        chosen_type = Some(script.clone());
                                    }
                                });
                            }
                        });
                    }

                    if !query.is_empty() {
                        ui.add_space(6.0);
                        ui.separator();
                        let raw = state.add_component_search.trim().to_string();
                        if ui.button(format!("Add \"{raw}\" by type name")).clicked() {
                            chosen_type = Some(raw);
                        }
                    } else if !any_match {
                        ui.label(
                            RichText::new("No matching components.")
                                .size(11.0)
                                .color(theme.text_3),
                        );
                    }
                });
        });

    state.add_component_open = open;

    if let Some(comp_type) = chosen_type {
        bridge.send_command(
            NativeGuiCommand::ComponentAdd {
                game_object_id: go_id.into(),
                type_name: comp_type.clone(),
            },
            format!("Add {comp_type}"),
            RefreshFlags::new(true, true, false),
        );
        state.add_component_open = false;
        state.add_component_search.clear();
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

    // Editable Asset Serialized Properties
    let available_layers = state.available_layers();
    if !state.inspected_asset_props.is_empty() {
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

fn default_reset_value_for_prop(prop: &SerializedProp) -> Option<Value> {
    if prop.is_array
        || prop.name == "m_Script"
        || prop.name == "m_Enabled"
        || prop.name == "m_GameObject"
    {
        return None;
    }
    match prop.property_type.as_str() {
        "Integer" => Some(json!(0)),
        "Float" => Some(json!(0.0)),
        "Boolean" => Some(Value::Bool(false)),
        "String" => Some(Value::String(String::new())),
        "Vector2" => Some(json!({ "x": 0.0, "y": 0.0 })),
        "Vector3" => Some(json!({ "x": 0.0, "y": 0.0, "z": 0.0 })),
        "Vector4" => Some(json!({ "x": 0.0, "y": 0.0, "z": 0.0, "w": 0.0 })),
        "Color" => Some(json!({ "r": 1.0, "g": 1.0, "b": 1.0, "a": 1.0 })),
        _ => None,
    }
}
