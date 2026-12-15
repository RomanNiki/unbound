//! Built-in Unity 6000.0 Core Debug & Rendering Windows:
//! - Physics Debugger (`EditorTab::PhysicsDebugger`)
//! - Occlusion Culling (`EditorTab::OcclusionCulling`)
//!
//! All reads, mutations, Undo/Redo, and Scene View overlays travel over strongly typed
//! `NativeGuiRequest` / `NativeGuiCommand` / `EditorCameraPatch` binary FFI (zero JSON strings).

use crate::{
    bridge::{EditorBridge, EditorCameraPatch, NativeGuiCommand, NativeGuiRequest, RefreshFlags},
    state::{
        EditorState, PHYSICS_DEBUG_2D, PHYSICS_DEBUG_DYNAMIC, PHYSICS_DEBUG_KINEMATIC,
        PHYSICS_DEBUG_SLEEPING, PHYSICS_DEBUG_STATIC, PHYSICS_DEBUG_TRIGGERS,
    },
    theme::Theme,
    widgets,
};
use egui::{Color32, CornerRadius, Id, Margin, RichText, Sense, Stroke, Ui, vec2};
use serde_json::{Value, json};

use super::unity_windows::{kv_row, panel_header, section_heading, stat_tile};

const STATIC_FLAG_OCCLUDER: u32 = 2;
const STATIC_FLAG_OCCLUDEE: u32 = 16;

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// 1. Physics Debugger Window
// ═════════════════════════════════════════════════════════════════════════════════════════════════

pub fn show_physics_debugger(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    // Auto-fetch PhysicsSettings once (needed for the Layer Collision Matrix)
    let fetched_id = Id::NULL.with("phys_dbg_settings_fetched");
    if state.physics_settings_raw.is_null() {
        let already = ui
            .ctx()
            .data_mut(|d| d.get_temp::<bool>(fetched_id).unwrap_or(false));
        if !already {
            ui.ctx().data_mut(|d| d.insert_temp(fetched_id, true));
            bridge.request_native(NativeGuiRequest::PhysicsSettings);
        }
    }

    panel_header(ui, &theme, "Physics Debugger", |ui| {
        for (idx, lbl) in [(0u8, "Info & Overlay"), (1u8, "Collision Matrix")] {
            if widgets::toolbar_text_btn(
                ui,
                &theme,
                state.physics_debug.active_tab == idx,
                lbl,
                lbl,
            )
            .clicked()
            {
                state.physics_debug.active_tab = idx;
            }
        }
        ui.separator();
        let any_overlay = state.physics_debug.overlay_flags != 0;
        if widgets::toolbar_text_btn(
            ui,
            &theme,
            any_overlay,
            if any_overlay {
                "Wireframes: ON"
            } else {
                "Wireframes: OFF"
            },
            "Toggle color-coded physics collider wireframes in the Scene View",
        )
        .clicked()
        {
            let next = if any_overlay {
                0
            } else {
                PHYSICS_DEBUG_STATIC
                    | PHYSICS_DEBUG_DYNAMIC
                    | PHYSICS_DEBUG_KINEMATIC
                    | PHYSICS_DEBUG_TRIGGERS
                    | PHYSICS_DEBUG_SLEEPING
                    | PHYSICS_DEBUG_2D
            };
            apply_physics_debug_flags(state, bridge, next);
        }
        if ui.small_button("Refresh").clicked() {
            bridge.request_native(NativeGuiRequest::PhysicsDebugStats);
            bridge.request_native(NativeGuiRequest::PhysicsSettings);
        }
    });

    match state.physics_debug.active_tab {
        0 => show_physics_debugger_info(ui, &theme, state, bridge),
        _ => show_physics_collision_matrix(ui, &theme, state, bridge),
    }
}

fn apply_physics_debug_flags(state: &mut EditorState, bridge: &EditorBridge, flags: u32) {
    state.physics_debug.overlay_flags = flags;
    bridge.send_command(
        NativeGuiCommand::EditorCameraSet {
            patch: Box::new(EditorCameraPatch {
                physics_debug_flags: Some(flags),
                ..Default::default()
            }),
        },
        "Set Physics Debug Overlay",
        RefreshFlags::NONE,
    );
}

fn show_physics_debugger_info(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
    let stats = state.physics_debug.clone();

    egui::ScrollArea::vertical()
        .id_salt("phys_dbg_info_scroll")
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(10))
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 8.0;

                    // Top summary tiles
                    ui.horizontal_wrapped(|ui| {
                        ui.spacing_mut().item_spacing = vec2(8.0, 6.0);
                        stat_tile(
                            ui,
                            theme,
                            "Rigidbodies 3D",
                            &stats.rigidbodies_3d.to_string(),
                            theme.sem_y,
                        );
                        stat_tile(
                            ui,
                            theme,
                            "Colliders 3D",
                            &(stats.static_colliders_3d
                                + stats.dynamic_colliders_3d
                                + stats.triggers_3d)
                                .to_string(),
                            theme.sem_z,
                        );
                        stat_tile(
                            ui,
                            theme,
                            "Triggers 3D",
                            &stats.triggers_3d.to_string(),
                            theme.sem_warn,
                        );
                        stat_tile(
                            ui,
                            theme,
                            "Rigidbodies 2D",
                            &stats.rigidbodies_2d.to_string(),
                            theme.sem_prefab,
                        );
                        stat_tile(
                            ui,
                            theme,
                            "Colliders 2D",
                            &(stats.static_colliders_2d
                                + stats.dynamic_colliders_2d
                                + stats.triggers_2d)
                                .to_string(),
                            theme.text,
                        );
                    });

                    // 3D vs 2D detailed cards
                    ui.columns(2, |cols| {
                        egui::Frame::NONE
                            .fill(theme.panel_alt)
                            .stroke(Stroke::new(1.0, theme.border))
                            .corner_radius(theme.small_radius())
                            .inner_margin(Margin::same(10))
                            .show(&mut cols[0], |ui| {
                                section_heading(ui, theme, "3D Physics World");
                                kv_row(ui, theme, "Rigidbodies", &stats.rigidbodies_3d.to_string());
                                kv_row(ui, theme, "Awake Bodies", &stats.awake_3d.to_string());
                                kv_row(
                                    ui,
                                    theme,
                                    "Sleeping Bodies",
                                    &stats.sleeping_3d.to_string(),
                                );
                                kv_row(ui, theme, "Kinematic", &stats.kinematic_3d.to_string());
                                kv_row(
                                    ui,
                                    theme,
                                    "Static Colliders",
                                    &stats.static_colliders_3d.to_string(),
                                );
                                kv_row(
                                    ui,
                                    theme,
                                    "Dynamic Colliders",
                                    &stats.dynamic_colliders_3d.to_string(),
                                );
                                kv_row(ui, theme, "Triggers", &stats.triggers_3d.to_string());
                                kv_row(
                                    ui,
                                    theme,
                                    "Active Contacts",
                                    &stats.contacts_3d.to_string(),
                                );
                            });

                        egui::Frame::NONE
                            .fill(theme.panel_alt)
                            .stroke(Stroke::new(1.0, theme.border))
                            .corner_radius(theme.small_radius())
                            .inner_margin(Margin::same(10))
                            .show(&mut cols[1], |ui| {
                                section_heading(ui, theme, "2D Physics World");
                                kv_row(
                                    ui,
                                    theme,
                                    "Rigidbody2Ds",
                                    &stats.rigidbodies_2d.to_string(),
                                );
                                kv_row(ui, theme, "Awake Bodies", &stats.awake_2d.to_string());
                                kv_row(
                                    ui,
                                    theme,
                                    "Sleeping Bodies",
                                    &stats.sleeping_2d.to_string(),
                                );
                                kv_row(ui, theme, "Kinematic", &stats.kinematic_2d.to_string());
                                kv_row(
                                    ui,
                                    theme,
                                    "Static Colliders",
                                    &stats.static_colliders_2d.to_string(),
                                );
                                kv_row(
                                    ui,
                                    theme,
                                    "Dynamic Colliders",
                                    &stats.dynamic_colliders_2d.to_string(),
                                );
                                kv_row(ui, theme, "Triggers", &stats.triggers_2d.to_string());
                            });
                    });

                    // Scene View Color-Coded Collider Visualization
                    section_heading(ui, theme, "Scene View Collision Geometry Visualization");
                    let mut flags = state.physics_debug.overlay_flags;
                    let mut changed = false;

                    let entries = [
                        (
                            PHYSICS_DEBUG_STATIC,
                            "Static Colliders",
                            Color32::from_rgb(77, 166, 255),
                        ),
                        (
                            PHYSICS_DEBUG_DYNAMIC,
                            "Dynamic Awake Bodies",
                            Color32::from_rgb(77, 230, 102),
                        ),
                        (
                            PHYSICS_DEBUG_KINEMATIC,
                            "Kinematic Bodies",
                            Color32::from_rgb(51, 217, 230),
                        ),
                        (
                            PHYSICS_DEBUG_TRIGGERS,
                            "Trigger Volumes",
                            Color32::from_rgb(255, 153, 38),
                        ),
                        (
                            PHYSICS_DEBUG_SLEEPING,
                            "Sleeping Bodies",
                            Color32::from_rgb(140, 153, 166),
                        ),
                        (
                            PHYSICS_DEBUG_2D,
                            "Include 2D Colliders",
                            Color32::from_rgb(186, 148, 255),
                        ),
                    ];

                    egui::Grid::new("phys_dbg_overlay_grid")
                        .num_columns(2)
                        .spacing([18.0, 6.0])
                        .show(ui, |ui| {
                            for (i, (bit, label, swatch)) in entries.iter().enumerate() {
                                ui.horizontal(|ui| {
                                    let (r, _) =
                                        ui.allocate_exact_size(vec2(10.0, 10.0), Sense::hover());
                                    ui.painter().rect_filled(r, CornerRadius::same(2), *swatch);
                                    let mut on = (flags & *bit) != 0;
                                    if ui.checkbox(&mut on, *label).changed() {
                                        if on {
                                            flags |= *bit;
                                        } else {
                                            flags &= !*bit;
                                        }
                                        changed = true;
                                    }
                                });
                                if i % 2 == 1 {
                                    ui.end_row();
                                }
                            }
                        });

                    ui.horizontal(|ui| {
                        if ui.small_button("Show All").clicked() {
                            flags = PHYSICS_DEBUG_STATIC
                                | PHYSICS_DEBUG_DYNAMIC
                                | PHYSICS_DEBUG_KINEMATIC
                                | PHYSICS_DEBUG_TRIGGERS
                                | PHYSICS_DEBUG_SLEEPING
                                | PHYSICS_DEBUG_2D;
                            changed = true;
                        }
                        if ui.small_button("Hide All").clicked() {
                            flags = 0;
                            changed = true;
                        }
                    });

                    if changed {
                        apply_physics_debug_flags(state, bridge, flags);
                    }
                });
        });
}

fn show_physics_collision_matrix(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
    let raw = state.physics_settings_raw.clone();
    let is_2d = state.physics_debug.matrix_is_2d;
    let section_key = if is_2d { "physics2d" } else { "physics3d" };

    // Collect named layers from PhysicsSettings (fallback to built-in layers 0..5)
    let mut layers: Vec<(i32, String)> = raw
        .get("layers")
        .and_then(|v| v.as_array())
        .map(|arr| {
            arr.iter()
                .filter_map(|l| {
                    let idx = l.get("index").and_then(|x| x.as_i64())? as i32;
                    let name = l.get("name").and_then(|x| x.as_str())?.to_string();
                    (!name.is_empty()).then_some((idx, name))
                })
                .collect()
        })
        .unwrap_or_default();
    if layers.is_empty() {
        layers = vec![
            (0, "Default".into()),
            (1, "TransparentFX".into()),
            (2, "Ignore Raycast".into()),
            (4, "Water".into()),
            (5, "UI".into()),
        ];
    }

    // Build bitmask array from layerCollisionMasks
    let mut masks = [u32::MAX; 32];
    if let Some(arr) = raw
        .get(section_key)
        .and_then(|s| s.get("layerCollisionMasks"))
        .and_then(|v| v.as_array())
    {
        for entry in arr {
            if let (Some(idx), Some(mask)) = (
                entry.get("layer").and_then(|x| x.as_u64()),
                entry.get("mask").and_then(|x| x.as_u64()),
            ) && (idx as usize) < 32
            {
                masks[idx as usize] = mask as u32;
            }
        }
    }

    egui::Frame::NONE
        .inner_margin(Margin::same(10))
        .show(ui, |ui| {
            ui.horizontal(|ui| {
                if widgets::toolbar_text_btn(
                    ui,
                    theme,
                    !state.physics_debug.matrix_is_2d,
                    "3D (DynamicsManager)",
                    "Edit 3D Physics Layer Collision Matrix",
                )
                .clicked()
                {
                    state.physics_debug.matrix_is_2d = false;
                }
                if widgets::toolbar_text_btn(
                    ui,
                    theme,
                    state.physics_debug.matrix_is_2d,
                    "2D (Physics2DSettings)",
                    "Edit 2D Physics Layer Collision Matrix",
                )
                .clicked()
                {
                    state.physics_debug.matrix_is_2d = true;
                }
                ui.separator();
                if ui.small_button("Enable All").clicked() {
                    let mut pairs = Vec::new();
                    for i in 0..layers.len() {
                        for j in i..layers.len() {
                            pairs.push(json!({
                                "layerA": layers[i].0,
                                "layerB": layers[j].0,
                                "collide": true
                            }));
                        }
                    }
                    send_collision_matrix_patch(state, bridge, section_key, pairs);
                }
                if ui.small_button("Disable All").clicked() {
                    let mut pairs = Vec::new();
                    for i in 0..layers.len() {
                        for j in i..layers.len() {
                            pairs.push(json!({
                                "layerA": layers[i].0,
                                "layerB": layers[j].0,
                                "collide": false
                            }));
                        }
                    }
                    send_collision_matrix_patch(state, bridge, section_key, pairs);
                }
            });

            ui.add_space(8.0);
            egui::ScrollArea::both()
                .id_salt("phys_dbg_matrix_scroll")
                .show(ui, |ui| {
                    let n = layers.len();
                    egui::Grid::new("phys_dbg_matrix_grid")
                        .spacing([4.0, 3.0])
                        .show(ui, |ui| {
                            // Header row (reversed column order matching Unity's triangular matrix)
                            ui.label(
                                RichText::new("Layer")
                                    .size(10.0)
                                    .strong()
                                    .color(theme.text_3),
                            );
                            for col_idx in (0..n).rev() {
                                let (l_idx, ref l_name) = layers[col_idx];
                                let short: String = l_name.chars().take(5).collect();
                                ui.label(
                                    RichText::new(short)
                                        .size(9.5)
                                        .monospace()
                                        .color(theme.text_3),
                                )
                                .on_hover_text(format!("{l_idx}: {l_name}"));
                            }
                            ui.end_row();

                            for (row_idx, (layer_a, name_a)) in layers.iter().enumerate() {
                                ui.label(
                                    RichText::new(format!("{layer_a}: {name_a}"))
                                        .size(10.5)
                                        .color(theme.text_2),
                                );
                                for col_idx in (0..n).rev() {
                                    if col_idx < row_idx {
                                        ui.label("");
                                        continue;
                                    }
                                    let (layer_b, ref name_b) = layers[col_idx];
                                    let a = (*layer_a).clamp(0, 31) as usize;
                                    let b = layer_b.clamp(0, 31) as usize;
                                    let mut collides = (masks[a] & (1u32 << b)) != 0;
                                    let resp = ui
                                        .checkbox(&mut collides, "")
                                        .on_hover_text(format!("{name_a} / {name_b}"));
                                    if resp.changed() {
                                        send_collision_matrix_patch(
                                            state,
                                            bridge,
                                            section_key,
                                            vec![json!({
                                                "layerA": layer_a,
                                                "layerB": layer_b,
                                                "collide": collides,
                                            })],
                                        );
                                    }
                                }
                                ui.end_row();
                            }
                        });
                });
        });
}

fn send_collision_matrix_patch(
    state: &mut EditorState,
    bridge: &EditorBridge,
    section_key: &str,
    pairs: Vec<Value>,
) {
    let patch = if section_key == "physics2d" {
        json!({ "physics2d": { "layerCollisions": pairs } })
    } else {
        json!({ "physics3d": { "layerCollisions": pairs } })
    };
    bridge.send_command(
        NativeGuiCommand::PhysicsSettingsSet { patch },
        "Update Layer Collision Matrix",
        RefreshFlags::NONE,
    );
    state.toast("Updated Layer Collision Matrix");
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// 2. Occlusion Culling Window
// ═════════════════════════════════════════════════════════════════════════════════════════════════

pub fn show_occlusion_culling(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    if !state.occlusion_state.loaded {
        let req_id = Id::NULL.with("occ_initial_fetch");
        let already = ui
            .ctx()
            .data_mut(|d| d.get_temp::<bool>(req_id).unwrap_or(false));
        if !already {
            ui.ctx().data_mut(|d| d.insert_temp(req_id, true));
            bridge.request_native(NativeGuiRequest::OcclusionState);
        }
    }

    panel_header(ui, &theme, "Occlusion Culling", |ui| {
        for (idx, lbl) in [(0u8, "Object"), (1u8, "Bake"), (2u8, "Visualization")] {
            if widgets::toolbar_text_btn(
                ui,
                &theme,
                state.occlusion_state.active_tab == idx,
                lbl,
                lbl,
            )
            .clicked()
            {
                state.occlusion_state.active_tab = idx;
                if idx == 2 && !state.occlusion_state.show_visualization {
                    set_occlusion_visualization(state, bridge, true);
                }
            }
        }
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            if ui.small_button("Refresh").clicked() {
                bridge.request_native(NativeGuiRequest::OcclusionState);
            }
            let badge = if state.occlusion_state.has_baked_data {
                format!(
                    "{} cells ({} KB)",
                    state.occlusion_state.baked_cell_count, state.occlusion_state.data_size_kb
                )
            } else {
                "Not baked".to_string()
            };
            ui.label(RichText::new(badge).size(10.5).color(theme.text_3));
        });
    });

    egui::ScrollArea::vertical()
        .id_salt("occlusion_culling_scroll")
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(10))
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 8.0;
                    match state.occlusion_state.active_tab {
                        0 => show_occlusion_object_tab(ui, &theme, state, bridge),
                        1 => show_occlusion_bake_tab(ui, &theme, state, bridge),
                        _ => show_occlusion_visualization_tab(ui, &theme, state, bridge),
                    }
                });
        });
}

fn set_occlusion_visualization(state: &mut EditorState, bridge: &EditorBridge, enabled: bool) {
    state.occlusion_state.show_visualization = enabled;
    bridge.send_command(
        NativeGuiCommand::EditorCameraSet {
            patch: Box::new(EditorCameraPatch {
                show_occlusion: Some(enabled),
                ..Default::default()
            }),
        },
        "Toggle Occlusion Visualization",
        RefreshFlags::NONE,
    );
}

fn show_occlusion_object_tab(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
    ui.horizontal(|ui| {
        ui.label(
            RichText::new("Scene Filter:")
                .size(10.5)
                .color(theme.text_3),
        );
        for (i, lbl) in [(0u8, "All"), (1u8, "Renderers"), (2u8, "Occlusion Areas")] {
            if widgets::toolbar_text_btn(
                ui,
                theme,
                state.occlusion_state.object_filter == i,
                lbl,
                lbl,
            )
            .clicked()
            {
                state.occlusion_state.object_filter = i;
            }
        }
    });

    ui.separator();
    section_heading(ui, theme, "Selected GameObject Static Flags");

    let selected_ids = state.selected_ids.clone();
    if selected_ids.is_empty() {
        ui.label(
            RichText::new(
                "Select a GameObject in the Hierarchy to configure Occluder Static / Occludee Static flags.",
            )
            .size(11.0)
            .color(theme.text_3),
        );
    } else {
        let sel_label = if selected_ids.len() == 1 {
            state
                .active_selection_id
                .as_deref()
                .and_then(|id| state.find_gameobject(id))
                .map(|g| g.name.clone())
                .unwrap_or_else(|| "1 GameObject".into())
        } else {
            format!("{} GameObjects selected", selected_ids.len())
        };
        ui.label(
            RichText::new(format!("Selection: {sel_label}"))
                .size(11.5)
                .strong()
                .color(theme.text),
        );

        let cur_static_mask = state
            .inspected_transform
            .as_ref()
            .map(|t| t.static_flags_and)
            .unwrap_or(0);
        let mut is_occluder = (cur_static_mask & STATIC_FLAG_OCCLUDER) != 0;
        let mut is_occludee = (cur_static_mask & STATIC_FLAG_OCCLUDEE) != 0;

        widgets::property_row(ui, theme, "Occluder Static", false, |ui| {
            if ui.checkbox(&mut is_occluder, "").changed() {
                let (set_m, clr_m) = if is_occluder {
                    (STATIC_FLAG_OCCLUDER, 0)
                } else {
                    (0, STATIC_FLAG_OCCLUDER)
                };
                bridge.send_command(
                    NativeGuiCommand::MultiGameObjectModify {
                        ids: selected_ids.clone(),
                        name: None,
                        active: None,
                        tag: None,
                        layer: None,
                        static_flags_set_mask: set_m,
                        static_flags_clear_mask: clr_m,
                        apply_to_children: false,
                        undo_group_name: Some("Set Occluder Static".into()),
                    },
                    "Set Occluder Static",
                    RefreshFlags::HIERARCHY_AND_INSPECTOR,
                );
                bridge.request_native(NativeGuiRequest::OcclusionState);
            }
        });

        widgets::property_row(ui, theme, "Occludee Static", false, |ui| {
            if ui.checkbox(&mut is_occludee, "").changed() {
                let (set_m, clr_m) = if is_occludee {
                    (STATIC_FLAG_OCCLUDEE, 0)
                } else {
                    (0, STATIC_FLAG_OCCLUDEE)
                };
                bridge.send_command(
                    NativeGuiCommand::MultiGameObjectModify {
                        ids: selected_ids.clone(),
                        name: None,
                        active: None,
                        tag: None,
                        layer: None,
                        static_flags_set_mask: set_m,
                        static_flags_clear_mask: clr_m,
                        apply_to_children: false,
                        undo_group_name: Some("Set Occludee Static".into()),
                    },
                    "Set Occludee Static",
                    RefreshFlags::HIERARCHY_AND_INSPECTOR,
                );
                bridge.request_native(NativeGuiRequest::OcclusionState);
            }
        });
    }

    ui.add_space(6.0);
    section_heading(ui, theme, "Scene Occlusion Summary");
    kv_row(
        ui,
        theme,
        "Occluder Static Renderers",
        &state.occlusion_state.occluder_static_count.to_string(),
    );
    kv_row(
        ui,
        theme,
        "Occludee Static Renderers",
        &state.occlusion_state.occludee_static_count.to_string(),
    );
    kv_row(
        ui,
        theme,
        "Occlusion Areas",
        &state.occlusion_state.occlusion_area_count.to_string(),
    );
    kv_row(
        ui,
        theme,
        "Occlusion Portals",
        &state.occlusion_state.occlusion_portal_count.to_string(),
    );

    if ui.small_button("+ Create Occlusion Area").clicked() {
        bridge.send_command(
            NativeGuiCommand::GameObjectCreate {
                name: "Occlusion Area".into(),
                primitive: None,
                parent_id: None,
                scene: None,
                position: Some([0.0, 0.0, 0.0]),
                local_euler: None,
                components: vec!["OcclusionArea".into()],
                light_type: None,
                select: true,
                undo_group_name: Some("Create Occlusion Area".into()),
            },
            "Create Occlusion Area",
            RefreshFlags::HIERARCHY_AND_INSPECTOR,
        );
        bridge.request_native(NativeGuiRequest::OcclusionState);
    }

    if !state.occlusion_state.volumes.is_empty() {
        ui.add_space(4.0);
        let volumes = state.occlusion_state.volumes.clone();
        for vol in volumes {
            ui.horizontal(|ui| {
                if ui.selectable_label(false, &vol.name).clicked() {
                    state.active_selection_id = Some(vol.go_id.clone());
                    state.selected_ids = vec![vol.go_id.clone()];
                    bridge.send_command(
                        NativeGuiCommand::EditorSelectionSet {
                            clear: false,
                            ids: vec![vol.go_id.clone()],
                            active_id: Some(vol.go_id.clone()),
                        },
                        format!("Select {}", vol.name),
                        RefreshFlags::INSPECTOR,
                    );
                }
                ui.label(RichText::new(&vol.kind).size(10.0).color(theme.text_3));
            });
        }
    }
}

fn show_occlusion_bake_tab(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
    section_heading(ui, theme, "Bake Settings");

    widgets::property_row(ui, theme, "Smallest Occluder", false, |ui| {
        ui.add(
            egui::DragValue::new(&mut state.occlusion_state.smallest_occluder)
                .range(0.1..=500.0)
                .speed(0.1)
                .max_decimals(2),
        );
    });
    widgets::property_row(ui, theme, "Smallest Hole", false, |ui| {
        ui.add(
            egui::DragValue::new(&mut state.occlusion_state.smallest_hole)
                .range(0.05..=100.0)
                .speed(0.02)
                .max_decimals(2),
        );
    });
    widgets::property_row(ui, theme, "Backface Threshold", false, |ui| {
        ui.add(
            egui::Slider::new(&mut state.occlusion_state.backface_threshold, 5.0..=100.0)
                .max_decimals(1),
        );
    });

    ui.add_space(4.0);
    if ui.small_button("Set Default Parameters").clicked() {
        state.occlusion_state.smallest_occluder = 5.0;
        state.occlusion_state.smallest_hole = 0.25;
        state.occlusion_state.backface_threshold = 100.0;
    }

    ui.add_space(8.0);
    ui.separator();
    ui.horizontal(|ui| {
        if ui.button("Clear").clicked() {
            bridge.send_command(
                NativeGuiCommand::OcclusionClear,
                "Clear Occlusion Culling",
                RefreshFlags::NONE,
            );
            state.toast("Occlusion Culling data cleared");
        }
        if ui
            .add(
                egui::Button::new(RichText::new("Bake").strong().color(Color32::WHITE))
                    .fill(theme.sem_play)
                    .corner_radius(theme.small_radius()),
            )
            .clicked()
        {
            bridge.send_command(
                NativeGuiCommand::OcclusionBake {
                    smallest_occluder: state.occlusion_state.smallest_occluder,
                    smallest_hole: state.occlusion_state.smallest_hole,
                    backface_threshold: state.occlusion_state.backface_threshold,
                },
                "Bake Occlusion Culling",
                RefreshFlags::NONE,
            );
            state.toast("Baking Occlusion Culling...");
        }
    });

    if state.occlusion_state.has_baked_data {
        ui.add_space(6.0);
        ui.label(
            RichText::new(format!(
                "Baked {} occlusion cell(s) · {} KB ({} occluders, {} occludees)",
                state.occlusion_state.baked_cell_count,
                state.occlusion_state.data_size_kb,
                state.occlusion_state.occluder_static_count,
                state.occlusion_state.occludee_static_count,
            ))
            .size(10.5)
            .color(theme.sem_ok),
        );
    }
}

fn show_occlusion_visualization_tab(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
    section_heading(ui, theme, "Scene View Visualization");

    let mut vis = state.occlusion_state.show_visualization;
    widgets::property_row(ui, theme, "Visualize Occlusion", false, |ui| {
        if ui.checkbox(&mut vis, "Show in Scene View").changed() {
            set_occlusion_visualization(state, bridge, vis);
        }
    });
    widgets::property_row(ui, theme, "Camera Volumes", false, |ui| {
        ui.checkbox(&mut state.occlusion_state.show_camera_volumes, "");
    });
    widgets::property_row(ui, theme, "Visibility Lines", false, |ui| {
        ui.checkbox(&mut state.occlusion_state.show_visibility_lines, "");
    });
    widgets::property_row(ui, theme, "Portals", false, |ui| {
        ui.checkbox(&mut state.occlusion_state.show_portals, "");
    });

    ui.add_space(6.0);
    kv_row(
        ui,
        theme,
        "Baked Cells",
        &state.occlusion_state.baked_cell_count.to_string(),
    );
    kv_row(
        ui,
        theme,
        "Occlusion Data Size",
        &format!("{} KB", state.occlusion_state.data_size_kb),
    );
}
