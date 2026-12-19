//! Interactive Scene and Game viewports with compact subbars, prefab drag-drop,
//! aspect-ratio letterboxing, live Game stats overlay, and 3D orientation gizmo.

use crate::{
    app::request_prefab_stage_exit,
    bridge::{EditorBridge, EditorCameraPatch, NativeGuiCommand, RefreshFlags},
    panels::gizmo_overlay,
    state::{EditorState, GameAspect, GamePlayFocusMode, PrefabStageExitAction, SceneShadingMode},
    widgets::{self, IconKind},
};
use egui::{
    Align2, Color32, CornerRadius, FontId, Margin, Rect, RichText, Sense, Stroke, Ui, pos2, vec2,
};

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
                            patch: Box::new(EditorCameraPatch {
                                shading_mode: Some(state.scene_shading.as_int()),
                                ..Default::default()
                            }),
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
                            patch: Box::new(EditorCameraPatch {
                                is_2d: Some(state.scene_2d_mode),
                                ..Default::default()
                            }),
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
                    "Toggle Scene View lighting (OFF uses camera headlight)",
                )
                .clicked()
                {
                    state.scene_lighting = !state.scene_lighting;
                    bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: Box::new(EditorCameraPatch {
                                scene_lighting: Some(state.scene_lighting),
                                ..Default::default()
                            }),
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
                    bridge.send_command(
                        NativeGuiCommand::EditorCameraSet {
                            patch: Box::new(EditorCameraPatch {
                                scene_audio: Some(state.scene_audio),
                                ..Default::default()
                            }),
                        },
                        "Toggle Scene Audio",
                        RefreshFlags::NONE,
                    );
                }

                // Effects (FX) dropdown
                widgets::icon_menu(ui, &theme, IconKind::Effects, "Effects", true, |ui| {
                    ui.set_min_width(182.0);
                    let mut fx_changed = false;
                    fx_changed |= ui
                        .checkbox(&mut state.scene_effects_enabled, "Effects Enabled")
                        .changed();
                    ui.separator();
                    fx_changed |= ui
                        .checkbox(&mut state.scene_effect_skybox, "Skybox")
                        .changed();
                    fx_changed |= ui.checkbox(&mut state.scene_effect_fog, "Fog").changed();
                    fx_changed |= ui
                        .checkbox(&mut state.scene_effect_flares, "Flares")
                        .changed();
                    fx_changed |= ui
                        .checkbox(&mut state.scene_effect_particles, "Particle Systems")
                        .changed();
                    fx_changed |= ui
                        .checkbox(
                            &mut state.scene_effect_animated_materials,
                            "Animated Materials",
                        )
                        .changed();
                    fx_changed |= ui
                        .checkbox(&mut state.scene_effect_post_processing, "Post-Processing")
                        .changed();
                    if fx_changed {
                        bridge.send_command(
                            NativeGuiCommand::EditorCameraSet {
                                patch: Box::new(EditorCameraPatch {
                                    effects_enabled: Some(state.scene_effects_enabled),
                                    show_skybox: Some(state.scene_effect_skybox),
                                    show_fog: Some(state.scene_effect_fog),
                                    show_flares: Some(state.scene_effect_flares),
                                    show_particles: Some(state.scene_effect_particles),
                                    show_animated_materials: Some(
                                        state.scene_effect_animated_materials,
                                    ),
                                    show_post_processing: Some(state.scene_effect_post_processing),
                                    ..Default::default()
                                }),
                            },
                            "Update Scene Effects",
                            RefreshFlags::NONE,
                        );
                    }
                })
                .response
                .on_hover_text("Toggle Skybox, Fog, Flares, Particles, Animated Materials, and Post-Processing");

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
                            patch: Box::new(EditorCameraPatch {
                                show_grid: Some(state.scene_show_grid),
                                ..Default::default()
                            }),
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
                        ui.set_min_width(205.0);
                        let mut changed = false;
                        let snap_label =
                            format!("Grid Snapping ({})", crate::shortcuts::cmd_label());
                        changed |= ui
                            .checkbox(&mut state.scene_snap_enabled, snap_label)
                            .changed();
                        ui.horizontal(|ui| {
                            ui.label(RichText::new("Grid Plane").size(11.0).color(theme.text_2));
                            for (plane, name) in [(0u8, "Y"), (1u8, "X"), (2u8, "Z")] {
                                if ui
                                    .selectable_label(state.scene_grid_plane == plane, name)
                                    .clicked()
                                    && state.scene_grid_plane != plane
                                {
                                    state.scene_grid_plane = plane;
                                    changed = true;
                                }
                            }
                        });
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
                        ui.separator();
                        ui.label(
                            RichText::new("Hold V: Vertex Snap · Ctrl+Shift: Surface Snap")
                                .size(10.0)
                                .color(theme.text_3),
                        );
                        if changed {
                            bridge.coalesce_command(
                                "grid_snap",
                                NativeGuiCommand::EditorCameraSet {
                                    patch: Box::new(EditorCameraPatch {
                                        snap_enabled: Some(state.scene_snap_enabled),
                                        move_snap: Some(state.scene_snap_step),
                                        rotate_snap: Some(state.scene_rotate_snap_step),
                                        scale_snap: Some(state.scene_scale_snap_step),
                                        grid_plane: Some(state.scene_grid_plane),
                                        ..Default::default()
                                    }),
                                },
                                "Update Grid Snap",
                                RefreshFlags::NONE,
                            );
                        }
                    },
                )
                .response
                .on_hover_text("Incremental Grid, Plane, Vertex (V) & Surface (Ctrl+Shift) Snap");

                // Overlays menu (Unity 6000.0 Backquote ` overlay toggle)
                widgets::toolbar_menu(ui, &theme, None, "Overlays", false, |ui| {
                    ui.set_min_width(170.0);
                    ui.checkbox(&mut state.scene_overlays.visible, "Show Overlays (`)");
                    ui.separator();
                    ui.add_enabled_ui(state.scene_overlays.visible, |ui| {
                        ui.checkbox(&mut state.scene_overlays.tools_open, "Tools");
                        ui.checkbox(&mut state.scene_overlays.grid_open, "Grid and Snap");
                        ui.checkbox(&mut state.scene_overlays.orientation_open, "Orientation");
                    });
                });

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
                            ui.set_min_width(205.);
                            ui.label("Scene guides");
                            ui.separator();
                            let mut changed = false;
                            changed |= ui
                                .checkbox(
                                    &mut state.scene_show_selection_outline,
                                    "Selection Outline",
                                )
                                .changed();
                            changed |= ui
                                .checkbox(
                                    &mut state.scene_show_selection_wire,
                                    "Selection Wire & Bounds",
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
                                        patch: Box::new(EditorCameraPatch {
                                            show_gizmos: Some(true),
                                            show_selection_outline: Some(
                                                state.scene_show_selection_outline,
                                            ),
                                            show_selection_wire: Some(
                                                state.scene_show_selection_wire,
                                            ),
                                            show_colliders: Some(state.scene_show_colliders),
                                            show_markers: Some(state.scene_show_markers),
                                            ..Default::default()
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
                                patch: Box::new(EditorCameraPatch {
                                    show_gizmos: Some(state.scene_show_gizmos),
                                    ..Default::default()
                                }),
                            },
                            "Toggle Gizmos",
                            RefreshFlags::NONE,
                        );
                    }

                    // Scene Camera settings popover
                    widgets::icon_menu(ui, &theme, IconKind::Camera, "Scene Camera", true, |ui| {
                        ui.set_min_width(220.0);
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
                                        patch: Box::new(EditorCameraPatch {
                                            fov: Some(state.scene_fov),
                                            ..Default::default()
                                        }),
                                    },
                                    "Set Camera FOV",
                                    RefreshFlags::NONE,
                                );
                            }
                        });

                        ui.horizontal(|ui| {
                            ui.label(RichText::new("Fly Speed").size(11.0).color(theme.text_2));
                            if ui
                                .add(
                                    egui::Slider::new(&mut state.scene_fly_speed, 0.25..=100.0)
                                        .logarithmic(true)
                                        .max_decimals(1),
                                )
                                .on_hover_text("Adjust live with RMB + Scroll Wheel")
                                .changed()
                            {
                                bridge.coalesce_command(
                                    "scene_fly_speed",
                                    NativeGuiCommand::EditorCameraSet {
                                        patch: Box::new(EditorCameraPatch {
                                            fly_speed: Some(state.scene_fly_speed),
                                            ..Default::default()
                                        }),
                                    },
                                    "Set Fly Speed",
                                    RefreshFlags::NONE,
                                );
                            }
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
                                    patch: Box::new(EditorCameraPatch {
                                        orthographic: Some(state.scene_orthographic),
                                        is_2d: Some(state.scene_2d_mode),
                                        ..Default::default()
                                    }),
                                },
                                "Toggle Orthographic",
                                RefreshFlags::NONE,
                            );
                        }

                        if ui
                            .checkbox(
                                &mut state.scene_lock_to_selected,
                                "Lock to Selected (Shift+F)",
                            )
                            .changed()
                        {
                            bridge.send_command(
                                NativeGuiCommand::EditorCameraSet {
                                    patch: Box::new(EditorCameraPatch {
                                        lock_to_selected: Some(state.scene_lock_to_selected),
                                        ..Default::default()
                                    }),
                                },
                                "Toggle Lock to Selected",
                                RefreshFlags::NONE,
                            );
                        }

                        ui.separator();
                        if ui.button("Reset Camera").clicked() {
                            state.scene_cam_pos = [0.0, 5.0, -10.0];
                            state.scene_cam_euler = [20.0, 0.0, 0.0];
                            state.scene_fov = 60.0;
                            state.scene_fly_speed = 6.0;
                            state.scene_orthographic = false;
                            state.scene_2d_mode = false;
                            state.scene_lock_to_selected = false;
                            bridge.send_command(
                                NativeGuiCommand::EditorCameraSet {
                                    patch: Box::new(EditorCameraPatch {
                                        is_2d: Some(false),
                                        position: Some(state.scene_cam_pos),
                                        euler_angles: Some(state.scene_cam_euler),
                                        fov: Some(state.scene_fov),
                                        fly_speed: Some(state.scene_fly_speed),
                                        orthographic: Some(false),
                                        lock_to_selected: Some(false),
                                        ..Default::default()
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

    // Record viewport geometry & input routing state (excluding all active Scene Overlays)
    let overlay_rects = gizmo_overlay::overlay_hit_rects(vp_rect, state);
    let on_overlay = |p| overlay_rects.iter().flatten().any(|r| r.contains(p));
    // Pointer capture belongs to the control where the press started.
    let overlay_drag = ui.input(|i| i.pointer.press_origin().is_some_and(on_overlay));
    let pointer_in_vp = ui.rect_contains_pointer(vp_rect)
        && !overlay_drag
        && !ui.input(|i| i.pointer.hover_pos().is_some_and(on_overlay));
    let any_mouse_down = ui.input(|i| i.pointer.any_down());
    state.scene_viewport_rect = Some(vp_rect);
    state.scene_viewport_hovered = pointer_in_vp;
    if pointer_in_vp
        && (resp.clicked() || resp.drag_started() || ui.input(|i| i.pointer.any_pressed()))
    {
        state.scene_viewport_focused = true;
        state.game_viewport_focused = false;
    }
    if !overlay_drag && (resp.dragged() || (pointer_in_vp && any_mouse_down)) {
        state.viewport_pointer_dragging = true;
    } else if !any_mouse_down {
        state.viewport_pointer_dragging = false;
    }

    // 3. Raycasted Scene View Drag-and-Drop (Prefabs, Models & Materials) with live preview
    let dragging_scene_asset = state
        .project_drag_asset
        .as_deref()
        .filter(|p| is_scene_drop_asset(p))
        .map(str::to_string);
    if let Some(asset_path) = dragging_scene_asset
        && pointer_in_vp
    {
        let is_mat = asset_path.to_ascii_lowercase().ends_with(".mat");
        let accent = if is_mat {
            theme.selected_strong
        } else {
            theme.sem_prefab
        };
        let pointer_pos = ui
            .input(|i| i.pointer.hover_pos().or(i.pointer.latest_pos()))
            .unwrap_or_else(|| vp_rect.center());
        let uv_u = ((pointer_pos.x - vp_rect.left()) / vp_rect.width().max(1.0)).clamp(0.0, 1.0);
        let uv_v =
            (1.0 - (pointer_pos.y - vp_rect.top()) / vp_rect.height().max(1.0)).clamp(0.0, 1.0);

        let uv_moved = state.scene_drag_last_uv.as_ref().is_none_or(|(p, uv)| {
            p != &asset_path || (uv[0] - uv_u).abs() > 0.002 || (uv[1] - uv_v).abs() > 0.002
        });
        if uv_moved || !state.scene_drag_preview_active {
            state.scene_drag_preview_active = true;
            state.scene_drag_last_uv = Some((asset_path.clone(), [uv_u, uv_v]));
            bridge.coalesce_command(
                "scene_drag_preview",
                NativeGuiCommand::SceneDragPreview {
                    asset_path: asset_path.clone(),
                    viewport_u: uv_u,
                    viewport_v: uv_v,
                    cancel: false,
                },
                "Preview Scene Drop",
                RefreshFlags::NONE,
            );
        }

        ui.painter().rect_stroke(
            vp_rect.shrink(2.0),
            CornerRadius::same(4),
            Stroke::new(2.0, accent),
            egui::StrokeKind::Inside,
        );

        let name = asset_path.rsplit('/').next().unwrap_or(&asset_path);
        let label = if is_mat {
            format!("Drop to assign {name}")
        } else {
            format!("Drop to place {name}")
        };
        let galley =
            ui.painter()
                .layout_no_wrap(label.clone(), FontId::proportional(11.5), Color32::WHITE);
        let badge = Rect::from_center_size(
            pos2(vp_rect.center().x, vp_rect.bottom() - 24.0),
            galley.size() + vec2(22.0, 10.0),
        );
        ui.painter().rect(
            badge,
            CornerRadius::same(6),
            Color32::from_rgba_unmultiplied(12, 14, 20, 224),
            Stroke::new(1.0, accent),
            egui::StrokeKind::Inside,
        );
        ui.painter().text(
            badge.center(),
            Align2::CENTER_CENTER,
            label,
            FontId::proportional(11.5),
            Color32::WHITE,
        );

        if ui.input(|i| i.pointer.any_released()) {
            state.project_drag_asset = None;
            state.scene_drag_preview_active = false;
            state.scene_drag_last_uv = None;
            bridge.send_command(
                NativeGuiCommand::SceneDragCommit {
                    asset_path: asset_path.clone(),
                    viewport_u: uv_u,
                    viewport_v: uv_v,
                },
                if is_mat {
                    format!("Assign {name}")
                } else {
                    format!("Place {name}")
                },
                RefreshFlags::new(true, true, false),
            );
            state.toast(if is_mat {
                format!("Assigned {name}")
            } else {
                format!("Placed {name}")
            });
        }
    } else if state.scene_drag_preview_active {
        state.scene_drag_preview_active = false;
        state.scene_drag_last_uv = None;
        bridge.send_command(
            NativeGuiCommand::SceneDragPreview {
                asset_path: String::new(),
                viewport_u: 0.0,
                viewport_v: 0.0,
                cancel: true,
            },
            "Cancel Scene Drop Preview",
            RefreshFlags::NONE,
        );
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
                            if let Some(prefab_path) =
                                state.status.prefab_stage_asset_path.as_deref()
                            {
                                state.project_thumbnails.invalidate_path(prefab_path);
                            }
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
                            patch: Box::new(EditorCameraPatch {
                                game_view_display: Some(i32::from(state.game_display)),
                                ..Default::default()
                            }),
                        },
                        "Set Game Display",
                        RefreshFlags::NONE,
                    );
                }

                // Aspect / Resolution dropdown with built-in + custom presets (+ Add)
                let aspect_label = state.active_game_aspect_label();
                egui::ComboBox::from_id_salt("game_aspect_combo")
                    .icon(widgets::combo_arrow)
                    .selected_text(RichText::new(aspect_label).size(11.0).color(theme.text))
                    .width(104.0)
                    .show_ui(ui, |ui| {
                        for aspect in GameAspect::ALL {
                            let is_sel = state.game_selected_custom_preset.is_none()
                                && state.game_aspect == aspect;
                            if ui.selectable_label(is_sel, aspect.display_name()).clicked() {
                                state.game_aspect = aspect;
                                state.game_selected_custom_preset = None;
                            }
                        }
                        if !state.game_custom_presets.is_empty() {
                            ui.separator();
                            let mut remove_idx = None;
                            for idx in 0..state.game_custom_presets.len() {
                                let label = state.game_custom_presets[idx].display_name();
                                let is_sel = state.game_selected_custom_preset == Some(idx);
                                ui.horizontal(|ui| {
                                    if ui.selectable_label(is_sel, &label).clicked() {
                                        state.game_selected_custom_preset = Some(idx);
                                    }
                                    if ui
                                        .small_button("×")
                                        .on_hover_text("Delete custom preset")
                                        .clicked()
                                    {
                                        remove_idx = Some(idx);
                                    }
                                });
                            }
                            if let Some(rm) = remove_idx {
                                state.game_custom_presets.remove(rm);
                                if state.game_selected_custom_preset == Some(rm) {
                                    state.game_selected_custom_preset = None;
                                } else if let Some(sel) = state.game_selected_custom_preset
                                    && sel > rm
                                {
                                    state.game_selected_custom_preset = Some(sel - 1);
                                }
                            }
                        }
                        ui.separator();
                        if ui.button("+ Add Custom...").clicked() {
                            state.game_add_preset_open = true;
                            ui.close();
                        }
                    });

                ui.separator();

                // Scale slider (0.25x..4.0x with quick 1x reset)
                ui.label(RichText::new("Scale").size(11.0).color(theme.text_2));
                ui.add(
                    egui::Slider::new(&mut state.game_scale, 0.25..=4.0)
                        .suffix("x")
                        .max_decimals(2),
                );
                if (state.game_scale - 1.0).abs() > 0.01
                    && ui
                        .small_button("1x")
                        .on_hover_text("Reset Game View scale to 1x")
                        .clicked()
                {
                    state.game_scale = 1.0;
                }

                // Right-aligned Maximize on Play, Play Mode, Mute Audio, Stats, Gizmos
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
                                patch: Box::new(EditorCameraPatch {
                                    game_view_gizmos: Some(state.game_show_gizmos),
                                    ..Default::default()
                                }),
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
                        "Synchronize Game View to display refresh rate (Game View only; overrides Application.targetFrameRate while ON; when OFF, Application.targetFrameRate applies; does not change QualitySettings.vSyncCount)",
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
                                patch: Box::new(EditorCameraPatch {
                                    mute_audio: Some(state.game_mute_audio),
                                    ..Default::default()
                                }),
                            },
                            "Toggle Mute Audio",
                            RefreshFlags::NONE,
                        );
                    }

                    let max_on_play = state.game_play_mode == GamePlayFocusMode::PlayMaximized;
                    if widgets::toolbar_text_btn(
                        ui,
                        &theme,
                        max_on_play,
                        "Maximize on Play",
                        "Automatically maximize Game View when entering Play Mode",
                    )
                    .clicked()
                    {
                        state.game_play_mode = if max_on_play {
                            GamePlayFocusMode::PlayFocused
                        } else {
                            GamePlayFocusMode::PlayMaximized
                        };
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

    // Optional inline modal for adding a custom Game View aspect / resolution preset
    if state.game_add_preset_open {
        let mut open = true;
        egui::Window::new("Add Custom Game View Preset")
            .collapsible(false)
            .resizable(false)
            .open(&mut open)
            .show(ui.ctx(), |ui| {
                ui.horizontal(|ui| {
                    ui.label("Label");
                    ui.text_edit_singleline(&mut state.game_add_preset_label);
                });
                ui.horizontal(|ui| {
                    ui.label("Type");
                    ui.selectable_value(&mut state.game_add_preset_fixed, true, "Fixed Resolution");
                    ui.selectable_value(&mut state.game_add_preset_fixed, false, "Aspect Ratio");
                });
                ui.horizontal(|ui| {
                    ui.label("Width");
                    let min_dim = if state.game_add_preset_fixed { 64 } else { 1 };
                    ui.add(
                        egui::DragValue::new(&mut state.game_add_preset_w).range(min_dim..=7680),
                    );
                    ui.label("Height");
                    ui.add(
                        egui::DragValue::new(&mut state.game_add_preset_h).range(min_dim..=4320),
                    );
                });
                ui.separator();
                ui.horizontal(|ui| {
                    if ui.button("Add").clicked() {
                        let label = std::mem::take(&mut state.game_add_preset_label);
                        state.add_custom_game_preset(
                            label,
                            state.game_add_preset_fixed,
                            state.game_add_preset_w,
                            state.game_add_preset_h,
                        );
                        state.game_add_preset_open = false;
                    }
                    if ui.button("Cancel").clicked() {
                        state.game_add_preset_open = false;
                    }
                });
            });
        if !open {
            state.game_add_preset_open = false;
        }
    }

    ui.add_space(crate::theme::DIVIDER - ui.spacing().item_spacing.y);
    // 2. Game Canvas with clean #08080A letterboxing
    let avail_rect = ui.available_rect_before_wrap();
    let resp = ui.allocate_rect(avail_rect, Sense::click_and_drag());

    ui.painter()
        .rect_filled(avail_rect, CornerRadius::ZERO, Color32::from_rgb(8, 8, 10));

    let active_ratio = state.active_game_aspect_ratio();
    let target_rect = compute_game_rect(avail_rect, active_ratio, state.game_scale);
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

    // Subtle hairline border around letterboxed frame when fixed aspect or scaled != 1.0
    if active_ratio.is_some() || (state.game_scale - 1.0).abs() > 0.01 {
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

fn is_scene_drop_asset(path: &str) -> bool {
    let lower = path.to_ascii_lowercase();
    lower.ends_with(".prefab")
        || lower.ends_with(".mat")
        || lower.ends_with(".fbx")
        || lower.ends_with(".obj")
        || lower.ends_with(".glb")
        || lower.ends_with(".gltf")
}

fn compute_game_rect(avail: Rect, ratio: Option<f32>, scale: f32) -> Rect {
    let clamped_scale = scale.clamp(0.25, 4.0);
    let base_size = if let Some(ratio) = ratio {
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
    let card_w = (avail_rect.width() - 20.).clamp(236., 252.);
    let card_h = (avail_rect.height() - 20.).clamp(186., 256.);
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

    widgets::paint_icon(
        &painter,
        Rect::from_center_size(card.left_top() + vec2(18., 17.), vec2(16., 16.)),
        IconKind::Profiler,
        theme.sem_prefab,
    );
    painter.text(
        pos2(card.left() + 32.0, card.top() + 17.0),
        Align2::LEFT_CENTER,
        "Statistics",
        FontId::new(13., crate::theme::heading_family()),
        Color32::from_rgb(240, 242, 248),
    );
    painter.line_segment(
        [
            pos2(card.left() + 8.0, card.top() + 34.0),
            pos2(card.right() - 8.0, card.top() + 34.0),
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

    let mut y = card.top() + 48.0;
    for (k, v) in rows {
        painter.text(
            pos2(card.left() + 10.0, y),
            Align2::LEFT_CENTER,
            k,
            FontId::proportional(13.),
            Color32::from_rgb(165, 170, 184),
        );
        painter.text(
            pos2(card.right() - 10.0, y),
            Align2::RIGHT_CENTER,
            v,
            FontId::monospace(12.),
            Color32::from_rgb(238, 240, 246),
        );
        y += (card_h - 62.) / 8.;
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
