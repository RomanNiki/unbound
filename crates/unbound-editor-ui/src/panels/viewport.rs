//! Interactive Scene and Game viewports with compact subbars, prefab drag-drop,
//! aspect-ratio letterboxing, live Game stats overlay, and 3D orientation gizmo.

use crate::{
    app::request_prefab_stage_exit,
    bridge::{EditorBridge, NativeGuiCommand, RefreshFlags},
    panels::gizmo_overlay,
    state::{EditorState, GameAspect, GamePlayFocusMode, PrefabStageExitAction, SceneShadingMode},
    widgets::{self, IconKind},
};
use egui::{
    Align2, Color32, CornerRadius, FontId, Margin, Rect, RichText, Sense, Stroke, Ui, pos2, vec2,
};
use serde_json::json;

/// Renders the Scene viewport tab with its compact subbar, live GPU image, prefab drop zone,
/// and 3D orientation gizmo overlay.
pub fn show_scene(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    // 1. Official Unity 6000.0 Scene View Control Bar
    egui::Frame::NONE
        .fill(theme.panel_alt)
        .inner_margin(Margin::symmetric(10, 4))
        .show(ui, |ui| {
            ui.set_min_height(22.0);
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = 5.0;
                ui.spacing_mut().item_spacing.y = 0.;

                // Draw Mode dropdown
                let prev_shading = state.scene_shading;
                widgets::toolbar_menu(
                    ui,
                    &theme,
                    Some(IconKind::Material),
                    state.scene_shading.display_name(),
                    false,
                    |ui| {
                        for mode in [
                            SceneShadingMode::Shaded,
                            SceneShadingMode::Wireframe,
                            SceneShadingMode::ShadedWireframe,
                        ] {
                            ui.selectable_value(
                                &mut state.scene_shading,
                                mode,
                                mode.display_name(),
                            );
                        }
                    },
                );
                if state.scene_shading != prev_shading {
                    bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: json!({ "shadingMode": state.scene_shading.as_int() }),
                        },
                        "Set Shading Mode",
                        RefreshFlags::NONE,
                    );
                }

                ui.add(egui::Separator::default().spacing(12.));

                // 2D mode toggle
                if widgets::toolbar_text_btn(
                    ui,
                    &theme,
                    state.scene_2d_mode,
                    "2D",
                    "Toggle 2D orthographic XY view",
                )
                .clicked()
                {
                    state.scene_2d_mode = !state.scene_2d_mode;
                    state.scene_orthographic = state.scene_2d_mode;
                    bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: json!({ "is2D": state.scene_2d_mode }),
                        },
                        if state.scene_2d_mode {
                            "Enable 2D View"
                        } else {
                            "Disable 2D View"
                        },
                        RefreshFlags::NONE,
                    );
                }

                // Scene Lighting toggle
                if widgets::toolbar_icon_btn(
                    ui,
                    &theme,
                    state.scene_lighting,
                    false,
                    IconKind::Light,
                    "Toggle Scene View lighting",
                )
                .clicked()
                {
                    state.scene_lighting = !state.scene_lighting;
                    bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: json!({ "sceneLighting": state.scene_lighting }),
                        },
                        "Toggle Scene Lighting",
                        RefreshFlags::NONE,
                    );
                }

                // Scene Audio toggle
                if widgets::toolbar_icon_btn(
                    ui,
                    &theme,
                    state.scene_audio,
                    false,
                    IconKind::Speaker,
                    "Toggle Scene View audio preview",
                )
                .clicked()
                {
                    state.scene_audio = !state.scene_audio;
                }

                // Effects (FX) dropdown
                widgets::icon_menu(ui, &theme, IconKind::Effects, "Effects", true, |ui| {
                    ui.set_min_width(170.0);
                    ui.checkbox(&mut state.scene_effects_enabled, "Effects Enabled");
                    ui.separator();
                    if ui
                        .checkbox(&mut state.scene_effect_skybox, "Skybox")
                        .changed()
                    {
                        bridge.send_command(
                            NativeGuiCommand::EditorCameraSet {
                                patch: json!({ "showSkybox": state.scene_effect_skybox }),
                            },
                            "Toggle Skybox",
                            RefreshFlags::NONE,
                        );
                    }
                    ui.checkbox(&mut state.scene_effect_fog, "Fog");
                    ui.checkbox(&mut state.scene_effect_flares, "Flares");
                    ui.checkbox(&mut state.scene_effect_particles, "Particle Systems");
                    ui.checkbox(
                        &mut state.scene_effect_animated_materials,
                        "Animated Materials",
                    );
                })
                .response
                .on_hover_text("Toggle Skybox, Fog, Flares, and Always Refresh");

                ui.add(egui::Separator::default().spacing(14.));

                // Grid visibility toggle + Grid/Snap settings popover
                if widgets::toolbar_icon_btn(
                    ui,
                    &theme,
                    state.scene_show_grid,
                    false,
                    IconKind::Grid,
                    "Toggle Scene grid",
                )
                .clicked()
                {
                    state.scene_show_grid = !state.scene_show_grid;
                    bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: json!({ "showGrid": state.scene_show_grid }),
                        },
                        "Toggle Grid",
                        RefreshFlags::NONE,
                    );
                }

                widgets::icon_menu(
                    ui,
                    &theme,
                    IconKind::Snap,
                    "Grid and snap settings",
                    true,
                    |ui| {
                        ui.set_min_width(195.0);
                        let mut changed = false;
                        let snap_label =
                            format!("Grid Snapping ({})", crate::shortcuts::cmd_label());
                        changed |= ui
                            .checkbox(&mut state.scene_snap_enabled, snap_label)
                            .changed();
                        ui.separator();
                        ui.horizontal(|ui| {
                            ui.label(RichText::new("Move").size(11.0).color(theme.text_2));
                            changed |= ui
                                .add(
                                    egui::DragValue::new(&mut state.scene_snap_step)
                                        .range(0.05..=25.0)
                                        .speed(0.05)
                                        .max_decimals(2),
                                )
                                .changed();
                        });
                        ui.horizontal(|ui| {
                            ui.label(RichText::new("Rotate").size(11.0).color(theme.text_2));
                            changed |= ui
                                .add(
                                    egui::DragValue::new(&mut state.scene_rotate_snap_step)
                                        .range(1.0..=90.0)
                                        .speed(1.0)
                                        .suffix("°")
                                        .max_decimals(0),
                                )
                                .changed();
                        });
                        ui.horizontal(|ui| {
                            ui.label(RichText::new("Scale").size(11.0).color(theme.text_2));
                            changed |= ui
                                .add(
                                    egui::DragValue::new(&mut state.scene_scale_snap_step)
                                        .range(0.05..=5.0)
                                        .speed(0.05)
                                        .max_decimals(2),
                                )
                                .changed();
                        });
                        if changed {
                            bridge.coalesce_command(
                                "grid_snap",
                                NativeGuiCommand::EditorCameraSet {
                                    patch: json!({
                                        "snapEnabled": state.scene_snap_enabled,
                                        "moveSnap": state.scene_snap_step,
                                        "rotateSnap": state.scene_rotate_snap_step,
                                        "scaleSnap": state.scene_scale_snap_step,
                                    }),
                                },
                                "Update Grid Snap",
                                RefreshFlags::NONE,
                            );
                        }
                    },
                )
                .response
                .on_hover_text("Incremental Grid & Snap Settings");

                let wide = ui.available_width() > 174.;
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    ui.spacing_mut().item_spacing.x = 2.;
                    widgets::icon_menu(
                        ui,
                        &theme,
                        IconKind::ChevronDown,
                        "Gizmo visibility",
                        false,
                        |ui| {
                            ui.set_min_width(195.);
                            ui.label("Scene guides");
                            ui.separator();
                            let mut changed = false;
                            changed |= ui
                                .checkbox(
                                    &mut state.scene_show_selection_wire,
                                    "Selection bounds and mesh",
                                )
                                .changed();
                            changed |= ui
                                .checkbox(&mut state.scene_show_colliders, "Colliders")
                                .changed();
                            changed |= ui
                                .checkbox(&mut state.scene_show_markers, "Cameras and lights")
                                .changed();
                            if changed {
                                state.scene_show_gizmos = true;
                                bridge.send_command(
                                    NativeGuiCommand::EditorCameraSet {
                                        patch: json!({
                                            "showGizmos": true,
                                            "showSelectionWire": state.scene_show_selection_wire,
                                            "showColliders": state.scene_show_colliders,
                                            "showMarkers": state.scene_show_markers,
                                        }),
                                    },
                                    "Scene guides",
                                    RefreshFlags::NONE,
                                );
                            }
                        },
                    );
                    // Gizmos toggle
                    if widgets::toolbar_label(
                        ui,
                        &theme,
                        state.scene_show_gizmos,
                        Some(IconKind::Gizmo),
                        if wide { "Gizmos" } else { "" },
                        "Toggle Scene gizmos",
                    )
                    .clicked()
                    {
                        state.scene_show_gizmos = !state.scene_show_gizmos;
                        bridge.send_command(
                            NativeGuiCommand::EditorCameraSet {
                                patch: json!({ "showGizmos": state.scene_show_gizmos }),
                            },
                            "Toggle Gizmos",
                            RefreshFlags::NONE,
                        );
                    }

                    // Scene Camera settings popover
                    widgets::icon_menu(ui, &theme, IconKind::Camera, "Scene Camera", true, |ui| {
                        ui.set_min_width(210.0);
                        ui.label(
                            RichText::new("Scene Camera")
                                .size(11.5)
                                .strong()
                                .color(theme.text),
                        );
                        ui.separator();

                        ui.horizontal(|ui| {
                            ui.label(
                                RichText::new("Field of View")
                                    .size(11.0)
                                    .color(theme.text_2),
                            );
                            if ui
                                .add(
                                    egui::Slider::new(&mut state.scene_fov, 15.0..=120.0)
                                        .suffix("°")
                                        .max_decimals(0),
                                )
                                .changed()
                            {
                                bridge.coalesce_command(
                                    "scene_fov",
                                    NativeGuiCommand::EditorCameraSet {
                                        patch: json!({ "fov": state.scene_fov }),
                                    },
                                    "Set Camera FOV",
                                    RefreshFlags::NONE,
                                );
                            }
                        });

                        ui.horizontal(|ui| {
                            ui.label(RichText::new("Fly Speed").size(11.0).color(theme.text_2));
                            ui.add(
                                egui::Slider::new(&mut state.scene_fly_speed, 0.5..=40.0)
                                    .max_decimals(1),
                            );
                        });

                        if ui
                            .checkbox(&mut state.scene_orthographic, "Orthographic")
                            .changed()
                        {
                            if !state.scene_orthographic {
                                state.scene_2d_mode = false;
                            }
                            bridge.send_command(
                                NativeGuiCommand::EditorCameraSet {
                                    patch: json!({
                                        "orthographic": state.scene_orthographic,
                                        "is2D": state.scene_2d_mode,
                                    }),
                                },
                                "Toggle Orthographic",
                                RefreshFlags::NONE,
                            );
                        }

                        ui.checkbox(
                            &mut state.scene_lock_to_selected,
                            "Lock to Selected (Shift+F)",
                        );

                        ui.separator();
                        if ui.button("Reset Camera").clicked() {
                            state.scene_cam_pos = [0.0, 5.0, -10.0];
                            state.scene_cam_euler = [20.0, 0.0, 0.0];
                            state.scene_fov = 60.0;
                            state.scene_orthographic = false;
                            state.scene_2d_mode = false;
                            bridge.send_command(
                                NativeGuiCommand::EditorCameraSet {
                                    patch: json!({
                                        "is2D": false,
                                        "position": state.scene_cam_pos,
                                        "eulerAngles": state.scene_cam_euler,
                                        "fov": state.scene_fov,
                                        "orthographic": false,
                                    }),
                                },
                                "Reset Camera",
                                RefreshFlags::NONE,
                            );
                            ui.close();
                        }
                    });
                });
            });
        });

    ui.add_space(crate::theme::DIVIDER - ui.spacing().item_spacing.y);

    // 1b. Unity 6000.0 Scene View Top Prefab Stage Breadcrumb Bar
    let in_prefab_stage = state.status.prefab_stage_asset_path.is_some();
    if in_prefab_stage {
        show_scene_prefab_stage_bar(ui, state, bridge, &theme);
        ui.add_space(crate::theme::DIVIDER - ui.spacing().item_spacing.y);
    }

    // 2. Live Scene Viewport Canvas
    let vp_rect = ui.available_rect_before_wrap();
    let resp = ui.allocate_rect(vp_rect, Sense::click_and_drag());

    ui.painter()
        .rect_filled(vp_rect, CornerRadius::ZERO, Color32::from_rgb(8, 8, 10));

    if let Some(tex_id) = state.scene_viewport_texture_id {
        egui::Image::new((tex_id, vp_rect.size())).paint_at(ui, vp_rect);
    } else {
        paint_empty_viewport(
            ui,
            vp_rect,
            &theme,
            "Scene View",
            "Waiting for Scene Camera frame...",
        );
    }

    if in_prefab_stage {
        ui.painter().rect_stroke(
            vp_rect.shrink(1.0),
            CornerRadius::ZERO,
            Stroke::new(2.0, theme.sem_prefab.linear_multiply(0.75)),
            egui::StrokeKind::Inside,
        );
    }

    // Record viewport geometry & input routing state
    let compass = gizmo_overlay::orientation_bounds(vp_rect, state.scene_2d_mode);
    let on_compass = |p| compass.is_some_and(|r| r.contains(p));
    // Pointer capture belongs to the control where the press started.
    let compass_drag = ui.input(|i| i.pointer.press_origin().is_some_and(on_compass));
    let pointer_in_vp = ui.rect_contains_pointer(vp_rect)
        && !compass_drag
        && !ui.input(|i| i.pointer.hover_pos().is_some_and(on_compass));
    let any_mouse_down = ui.input(|i| i.pointer.any_down());
    state.scene_viewport_rect = Some(vp_rect);
    state.scene_viewport_hovered = pointer_in_vp;
    if pointer_in_vp
        && (resp.clicked() || resp.drag_started() || ui.input(|i| i.pointer.any_pressed()))
    {
        state.scene_viewport_focused = true;
        state.game_viewport_focused = false;
    }
    if !compass_drag && (resp.dragged() || (pointer_in_vp && any_mouse_down)) {
        state.viewport_pointer_dragging = true;
    } else if !any_mouse_down {
        state.viewport_pointer_dragging = false;
    }

    // 3. Prefab drag-and-drop from Project Browser directly into the Scene
    let dragging_prefab = state
        .project_drag_asset
        .as_deref()
        .filter(|p| p.to_ascii_lowercase().ends_with(".prefab"))
        .map(str::to_string);
    if let Some(prefab_path) = dragging_prefab
        && pointer_in_vp
    {
        let drop_fill = Color32::from_rgba_unmultiplied(
            theme.sem_prefab.r(),
            theme.sem_prefab.g(),
            theme.sem_prefab.b(),
            28,
        );
        ui.painter().rect(
            vp_rect.shrink(2.0),
            CornerRadius::same(4),
            drop_fill,
            Stroke::new(2.0, theme.sem_prefab),
            egui::StrokeKind::Inside,
        );

        let name = prefab_path.rsplit('/').next().unwrap_or(&prefab_path);
        let label = format!("Drop to instantiate {name}");
        let galley =
            ui.painter()
                .layout_no_wrap(label.clone(), FontId::proportional(12.0), Color32::WHITE);
        let badge = Rect::from_center_size(vp_rect.center(), galley.size() + vec2(24.0, 12.0));
        ui.painter().rect(
            badge,
            CornerRadius::same(6),
            Color32::from_rgba_unmultiplied(12, 14, 20, 220),
            Stroke::new(1.0, theme.sem_prefab),
            egui::StrokeKind::Inside,
        );
        ui.painter().text(
            badge.center(),
            Align2::CENTER_CENTER,
            label,
            FontId::proportional(12.0),
            Color32::WHITE,
        );

        if ui.input(|i| i.pointer.any_released()) {
            state.project_drag_asset = None;
            bridge.send_command(
                NativeGuiCommand::PrefabInstantiate {
                    asset_path: prefab_path.clone(),
                    parent_id: None,
                    scene: None,
                    position: Some(state.scene_cam_pivot),
                },
                format!("Instantiate {name}"),
                RefreshFlags::new(true, true, false),
            );
            state.toast(format!("Instantiated {name}"));
        }
    }

    // 4. Orientation Gizmo & HUD Overlays (also clears scene_viewport_hovered if pointer is on gizmo)
    gizmo_overlay::paint_scene_overlays(ui, vp_rect, state, bridge);
}

/// Renders Unity 6000.0's Scene View top Prefab Stage breadcrumb bar
/// (`< Back | Scene > PrefabName* | Context | Auto Save | Save`).
fn show_scene_prefab_stage_bar(
    ui: &mut Ui,
    state: &mut EditorState,
    bridge: &EditorBridge,
    theme: &crate::theme::Theme,
) {
    let stage_path = state
        .status
        .prefab_stage_asset_path
        .clone()
        .unwrap_or_default();
    let read_only = state.status.prefab_stage_read_only;
    let dirty = state.status.prefab_stage_dirty;
    let in_context = state.status.prefab_stage_in_context;
    let context_mode = state.status.prefab_stage_context_mode;
    let mut auto_save = state.status.prefab_stage_auto_save;
    let breadcrumbs = state.status.stage_breadcrumbs.clone();

    egui::Frame::NONE
        .fill(theme.sem_prefab_bg)
        .stroke(Stroke::new(1.0, theme.sem_prefab.linear_multiply(0.45)))
        .inner_margin(Margin::symmetric(8, 3))
        .show(ui, |ui| {
            ui.set_min_height(22.0);
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = 6.0;

                if ui
                    .add(
                        egui::Button::new(RichText::new("<").size(11.5).strong().color(theme.text))
                            .fill(theme.panel)
                            .stroke(Stroke::new(1.0, theme.border))
                            .corner_radius(theme.small_radius())
                            .min_size(vec2(20.0, 19.0)),
                    )
                    .on_hover_text("Navigate back to previous stage")
                    .clicked()
                {
                    request_prefab_stage_exit(state, bridge, PrefabStageExitAction::CloseBack);
                }

                if !breadcrumbs.is_empty() {
                    let last_idx = breadcrumbs.len() - 1;
                    for (idx, crumb) in breadcrumbs.iter().enumerate() {
                        if idx > 0 {
                            ui.label(RichText::new(">").size(10.5).color(theme.text_3));
                        }
                        if crumb.is_prefab {
                            widgets::icon_widget(ui, 12.0, IconKind::Prefab, theme.sem_prefab);
                        } else {
                            widgets::icon_widget(ui, 12.0, IconKind::Scene, theme.text_2);
                        }
                        let label_text = if crumb.is_dirty && !crumb.is_read_only {
                            format!("{}*", crumb.name)
                        } else {
                            crumb.name.clone()
                        };
                        let is_current = idx == last_idx;
                        let col = if is_current { theme.text } else { theme.text_2 };
                        let rich = if is_current {
                            RichText::new(label_text).size(11.5).strong().color(col)
                        } else {
                            RichText::new(label_text).size(11.5).color(col)
                        };
                        let resp = ui.add(egui::Button::new(rich).frame(false)).on_hover_text(
                            if crumb.asset_path.is_empty() {
                                crumb.name.as_str()
                            } else {
                                crumb.asset_path.as_str()
                            },
                        );
                        if !is_current && resp.clicked() {
                            request_prefab_stage_exit(
                                state,
                                bridge,
                                PrefabStageExitAction::NavigateTo(idx as u32),
                            );
                        }
                    }
                } else {
                    widgets::icon_widget(ui, 12.0, IconKind::Prefab, theme.sem_prefab);
                    let short = stage_path.rsplit('/').next().unwrap_or(&stage_path);
                    let label = if dirty && !read_only {
                        format!("{short}*")
                    } else {
                        short.to_string()
                    };
                    ui.label(RichText::new(label).size(11.5).strong().color(theme.text))
                        .on_hover_text(&stage_path);
                }

                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    ui.spacing_mut().item_spacing.x = 8.0;

                    if read_only {
                        widgets::pill_badge(
                            ui,
                            theme.panel,
                            theme.text_2,
                            theme.border,
                            "Read-Only Model",
                            false,
                        );
                    } else {
                        let save_enabled = dirty && !auto_save;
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
                                    RichText::new("Save").size(10.5).strong().color(save_col),
                                )
                                .fill(theme.panel)
                                .stroke(Stroke::new(1.0, save_stroke))
                                .corner_radius(theme.small_radius()),
                            )
                            .on_hover_text("Save Prefab changes (Ctrl+S)")
                            .clicked()
                        {
                            bridge.send_command(
                                NativeGuiCommand::PrefabEditSave,
                                "Save Prefab",
                                RefreshFlags::new(true, true, true),
                            );
                            state.toast("Prefab saved");
                        }

                        if ui
                            .checkbox(
                                &mut auto_save,
                                RichText::new("Auto Save").size(10.5).color(theme.text),
                            )
                            .on_hover_text("Automatically save edits to the Prefab asset")
                            .changed()
                        {
                            state.status.prefab_stage_auto_save = auto_save;
                            bridge.send_command(
                                NativeGuiCommand::PrefabStageSetOptions {
                                    context_mode: None,
                                    auto_save: Some(auto_save),
                                },
                                "Toggle Prefab Auto Save",
                                RefreshFlags::new(true, false, true),
                            );
                        }
                    }

                    if in_context {
                        let mode_name = match context_mode {
                            0 => "Normal",
                            2 => "Hidden",
                            _ => "Gray",
                        };
                        let mut next_mode = context_mode;
                        egui::ComboBox::from_id_salt("prefab_stage_context_mode")
                            .selected_text(
                                RichText::new(format!("Context: {mode_name}"))
                                    .size(10.5)
                                    .color(theme.text),
                            )
                            .width(108.0)
                            .show_ui(ui, |ui| {
                                ui.selectable_value(&mut next_mode, 0, "Normal");
                                ui.selectable_value(&mut next_mode, 1, "Gray");
                                ui.selectable_value(&mut next_mode, 2, "Hidden");
                            });
                        if next_mode != context_mode {
                            state.status.prefab_stage_context_mode = next_mode;
                            bridge.send_command(
                                NativeGuiCommand::PrefabStageSetOptions {
                                    context_mode: Some(next_mode),
                                    auto_save: None,
                                },
                                "Set Prefab Context Mode",
                                RefreshFlags::NONE,
                            );
                        }
                    }
                });
            });
        });
}

/// Renders the Game viewport tab with aspect-ratio fitting/letterboxing, scale slider,
/// audio mute toggle, and optional Unity-style translucent Stats card.
pub fn show_game(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    // 1. Official Unity 6000.0 Game View Control Bar
    egui::Frame::NONE
        .fill(theme.panel_alt)
        .inner_margin(Margin::symmetric(10, 4))
        .show(ui, |ui| {
            ui.set_min_height(22.0);
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = 6.0;

                // Display 1..8 dropdown
                let prev_display = state.game_display;
                egui::ComboBox::from_id_salt("game_display_combo")
                    .icon(widgets::combo_arrow)
                    .selected_text(
                        RichText::new(format!("Display {}", state.game_display + 1))
                            .size(11.0)
                            .color(theme.text),
                    )
                    .width(74.0)
                    .show_ui(ui, |ui| {
                        for d in 0..8u8 {
                            ui.selectable_value(
                                &mut state.game_display,
                                d,
                                format!("Display {}", d + 1),
                            );
                        }
                    });
                if state.game_display != prev_display {
                    bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: json!({ "gameViewDisplay": state.game_display }),
                        },
                        "Set Game Display",
                        RefreshFlags::NONE,
                    );
                }

                // Aspect / Resolution dropdown
                egui::ComboBox::from_id_salt("game_aspect_combo")
                    .icon(widgets::combo_arrow)
                    .selected_text(
                        RichText::new(state.game_aspect.display_name())
                            .size(11.0)
                            .color(theme.text),
                    )
                    .width(92.0)
                    .show_ui(ui, |ui| {
                        for aspect in GameAspect::ALL {
                            ui.selectable_value(
                                &mut state.game_aspect,
                                aspect,
                                aspect.display_name(),
                            );
                        }
                    });

                ui.separator();

                // Scale slider
                ui.label(RichText::new("Scale").size(11.0).color(theme.text_2));
                ui.add(
                    egui::Slider::new(&mut state.game_scale, 0.5..=2.0)
                        .suffix("x")
                        .max_decimals(2),
                );

                // Right-aligned Play Mode, Mute Audio, Stats, Gizmos
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    if widgets::toolbar_text_btn(
                        ui,
                        &theme,
                        state.game_show_gizmos,
                        "Gizmos",
                        "Toggle Gizmos in Game View",
                    )
                    .clicked()
                    {
                        state.game_show_gizmos = !state.game_show_gizmos;
                        bridge.send_command(
                            NativeGuiCommand::EditorCameraSet {
                                patch: json!({ "gameViewGizmos": state.game_show_gizmos }),
                            },
                            "Toggle Game Gizmos",
                            RefreshFlags::NONE,
                        );
                    }

                    if widgets::toolbar_text_btn(
                        ui,
                        &theme,
                        state.game_show_stats,
                        "Stats",
                        "Toggle live Game view statistics overlay",
                    )
                    .clicked()
                    {
                        state.game_show_stats = !state.game_show_stats;
                    }

                    if widgets::toolbar_text_btn(
                        ui,
                        &theme,
                        state.game_vsync,
                        "VSync",
                        "Synchronize Game View frame rate with display refresh rate (Game View only; does not change QualitySettings.vSyncCount)",
                    )
                    .clicked()
                    {
                        state.game_vsync = !state.game_vsync;
                    }

                    if widgets::toolbar_text_btn(
                        ui,
                        &theme,
                        state.game_mute_audio,
                        "Mute Audio",
                        "Mute Game view audio output",
                    )
                    .clicked()
                    {
                        state.game_mute_audio = !state.game_mute_audio;
                        bridge.send_command(
                            NativeGuiCommand::EditorCameraSet {
                                patch: json!({ "muteAudio": state.game_mute_audio }),
                            },
                            "Toggle Mute Audio",
                            RefreshFlags::NONE,
                        );
                    }

                    egui::ComboBox::from_id_salt("game_play_focus_combo")
                        .icon(widgets::combo_arrow)
                        .selected_text(
                            RichText::new(state.game_play_mode.display_name())
                                .size(11.0)
                                .color(theme.text),
                        )
                        .width(96.0)
                        .show_ui(ui, |ui| {
                            for mode in GamePlayFocusMode::ALL {
                                ui.selectable_value(
                                    &mut state.game_play_mode,
                                    mode,
                                    mode.display_name(),
                                );
                            }
                        });
                });
            });
        });

    ui.add_space(crate::theme::DIVIDER - ui.spacing().item_spacing.y);
    // 2. Game Canvas with clean #08080A letterboxing
    let avail_rect = ui.available_rect_before_wrap();
    let resp = ui.allocate_rect(avail_rect, Sense::click_and_drag());

    ui.painter()
        .rect_filled(avail_rect, CornerRadius::ZERO, Color32::from_rgb(8, 8, 10));

    let target_rect = compute_game_rect(avail_rect, state.game_aspect, state.game_scale);
    let clipped_painter = ui.painter().with_clip_rect(avail_rect);

    if let Some(tex_id) = state.game_viewport_texture_id {
        clipped_painter.image(
            tex_id,
            target_rect,
            Rect::from_min_max(pos2(0.0, 0.0), pos2(1.0, 1.0)),
            Color32::WHITE,
        );
    } else {
        let subtitle = if state.status.is_playing {
            "Waiting for camera output..."
        } else {
            "Press Play or focus Game tab to render active camera"
        };
        paint_empty_viewport(
            ui,
            target_rect.intersect(avail_rect),
            &theme,
            "Game View",
            subtitle,
        );
    }

    // Subtle hairline border around letterboxed frame when fixed aspect or scaled < 1.0
    if state.game_aspect != GameAspect::Free || (state.game_scale - 1.0).abs() > 0.01 {
        clipped_painter.rect_stroke(
            target_rect,
            CornerRadius::ZERO,
            Stroke::new(1.0, theme.border),
            egui::StrokeKind::Outside,
        );
    }

    // Play Mode subtle accent border
    if state.status.is_playing {
        let play_border = Color32::from_rgba_unmultiplied(
            theme.sem_play.r(),
            theme.sem_play.g(),
            theme.sem_play.b(),
            175,
        );
        clipped_painter.rect_stroke(
            avail_rect.shrink(1.0),
            CornerRadius::ZERO,
            Stroke::new(2.0, play_border),
            egui::StrokeKind::Inside,
        );
    }

    // Record routing state
    let pointer_in_vp = ui.rect_contains_pointer(avail_rect);
    let any_mouse_down = ui.input(|i| i.pointer.any_down());
    state.game_viewport_rect = Some(target_rect.intersect(avail_rect));
    state.game_viewport_hovered = pointer_in_vp;
    if resp.clicked()
        || resp.drag_started()
        || (pointer_in_vp && ui.input(|i| i.pointer.any_pressed()))
    {
        state.game_viewport_focused = true;
        state.scene_viewport_focused = false;
    }
    if resp.dragged() || (pointer_in_vp && any_mouse_down) {
        state.viewport_pointer_dragging = true;
    } else if !any_mouse_down {
        state.viewport_pointer_dragging = false;
    }

    // 3. Optional Unity-style Translucent Stats Overlay
    if state.game_show_stats {
        paint_game_stats_overlay(ui, avail_rect, target_rect, state);
    }
}

fn compute_game_rect(avail: Rect, aspect: GameAspect, scale: f32) -> Rect {
    let clamped_scale = scale.clamp(0.5, 2.0);
    let base_size = if let Some(ratio) = aspect.ratio() {
        let avail_w = avail.width().max(1.0);
        let avail_h = avail.height().max(1.0);
        if avail_w / avail_h > ratio {
            vec2(avail_h * ratio, avail_h)
        } else {
            vec2(avail_w, avail_w / ratio)
        }
    } else {
        avail.size()
    };
    Rect::from_center_size(avail.center(), base_size * clamped_scale)
}

fn paint_empty_viewport(
    ui: &Ui,
    rect: Rect,
    theme: &crate::theme::Theme,
    title: &str,
    subtitle: &str,
) {
    if rect.width() < 60.0 || rect.height() < 40.0 {
        return;
    }
    let c = rect.center();
    let icon_rect = Rect::from_center_size(pos2(c.x, c.y - 18.0), vec2(26.0, 26.0));
    widgets::paint_icon(ui.painter(), icon_rect, IconKind::Cube, theme.text_3);
    ui.painter().text(
        pos2(c.x, c.y + 8.0),
        Align2::CENTER_CENTER,
        title,
        FontId::proportional(13.0),
        theme.text_2,
    );
    ui.painter().text(
        pos2(c.x, c.y + 26.0),
        Align2::CENTER_CENTER,
        subtitle,
        FontId::proportional(11.0),
        theme.text_3,
    );
}

fn paint_game_stats_overlay(ui: &Ui, avail_rect: Rect, target_rect: Rect, state: &EditorState) {
    let card_w = 236.0;
    let card_h = 186.0;
    if avail_rect.width() < card_w + 20.0 || avail_rect.height() < card_h + 20.0 {
        return;
    }

    let theme = &state.theme;
    let card = Rect::from_min_size(
        pos2(avail_rect.right() - card_w - 10.0, avail_rect.top() + 10.0),
        vec2(card_w, card_h),
    );
    let painter = ui.painter().with_clip_rect(avail_rect);

    let bg = Color32::from_rgba_unmultiplied(12, 13, 18, 218);
    let border = Color32::from_rgba_unmultiplied(
        theme.border_strong.r(),
        theme.border_strong.g(),
        theme.border_strong.b(),
        200,
    );
    painter.rect(
        card,
        CornerRadius::same(6),
        bg,
        Stroke::new(1.0, border),
        egui::StrokeKind::Inside,
    );

    // Header
    painter.text(
        pos2(card.left() + 10.0, card.top() + 13.0),
        Align2::LEFT_CENTER,
        "Statistics",
        FontId::proportional(11.5),
        Color32::from_rgb(240, 242, 248),
    );
    painter.line_segment(
        [
            pos2(card.left() + 8.0, card.top() + 24.0),
            pos2(card.right() - 8.0, card.top() + 24.0),
        ],
        Stroke::new(1.0, Color32::from_white_alpha(28)),
    );

    let native =
        if state.native_game_stats.draw_calls > 0 || state.native_game_stats.render_passes > 0 {
            state.native_game_stats
        } else {
            state.native_render_stats
        };
    let screen_w = state
        .game_viewport_texture_size
        .0
        .max(target_rect.width().round() as u32);
    let screen_h = state
        .game_viewport_texture_size
        .1
        .max(target_rect.height().round() as u32);

    let rows = [
        (
            "FPS",
            format!(
                "{:.1} ({:.1} ms)",
                state.fps_smoothed, state.frame_ms_smoothed
            ),
        ),
        ("CPU main", format!("{:.2} ms", native.main_thread_ms)),
        ("CPU render", format!("{:.2} ms", native.render_thread_ms)),
        ("Batches", native.batches.to_string()),
        ("SetPass calls", native.set_pass_calls.to_string()),
        ("Tris", format_compact_count(native.triangles)),
        ("Verts", format_compact_count(native.vertices)),
        (
            "Shadow casters",
            format!(
                "{} ({} passes)",
                native.shadow_caster_draws, native.shadow_passes
            ),
        ),
        ("Screen", format!("{screen_w}x{screen_h}")),
    ];

    let mut y = card.top() + 36.0;
    for (k, v) in rows {
        painter.text(
            pos2(card.left() + 10.0, y),
            Align2::LEFT_CENTER,
            k,
            FontId::proportional(10.5),
            Color32::from_rgb(165, 170, 184),
        );
        painter.text(
            pos2(card.right() - 10.0, y),
            Align2::RIGHT_CENTER,
            v,
            FontId::monospace(10.5),
            Color32::from_rgb(238, 240, 246),
        );
        y += 16.0;
    }
}

fn format_compact_count(n: u64) -> String {
    if n >= 1_000_000 {
        format!("{:.2}M", n as f64 / 1_000_000.0)
    } else if n >= 1_000 {
        format!("{:.1}k", n as f64 / 1_000.0)
    } else {
        n.to_string()
    }
}
