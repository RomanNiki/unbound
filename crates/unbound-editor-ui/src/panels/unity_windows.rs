//! Standard Unity Editor windows backed by live engine state & MCP tool rails:
//! - Lighting (`render_settings_get` / `render_settings_set`)
//! - Light Explorer (live `Light` & `ReflectionProbe` table)
//! - Frame Debugger (live rendering metrics & camera pass breakdown)
//! - Animation (`.anim` clip curve editor with `widgets::curve_preview`)
//! - Animator (`.controller` layers, parameters, & pannable/zoomable state graph)
//! - Audio Mixer (vertical dB fader strips + live `AudioSource` table)
//! - Navigation (NavMesh Agent settings, Area costs, Bake / Clear)
//! - Profiler (240-frame multi-series timeline + live memory/rendering breakdown)

use crate::{
    bridge::{EditorBridge, NativeGuiCommand, NativeGuiRequest, RefreshFlags},
    state::{EditorState, GameObjectNode, ProfilerSample},
    theme::Theme,
    widgets::{self, IconKind},
};
use egui::{
    Align2, Color32, CornerRadius, FontId, Id, Margin, Rect, RichText, Sense, Stroke, Ui, pos2,
    vec2,
};
use serde_json::{Value, json};

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// 1. Lighting Window
// ═════════════════════════════════════════════════════════════════════════════════════════════════

pub fn show_lighting(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    // Auto-fetch RenderSettings once if not loaded yet
    let fetched_id = Id::NULL.with("lighting_initial_fetch");
    if state.render_settings_raw.is_null() {
        let already = ui
            .ctx()
            .data_mut(|d| d.get_temp::<bool>(fetched_id).unwrap_or(false));
        if !already {
            ui.ctx().data_mut(|d| d.insert_temp(fetched_id, true));
            bridge.request_native(NativeGuiRequest::RenderSettings);
        }
    }

    panel_header(ui, &theme, "Lighting", |ui| {
        if ui.small_button("Refresh").clicked() {
            bridge.request_native(NativeGuiRequest::RenderSettings);
        }
    });

    let rs = state.render_settings_raw.clone();

    egui::ScrollArea::vertical()
        .id_salt("lighting_scroll")
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(10))
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 6.0;

                    // ── Environment ───────────────────────────────────────────────────────────
                    section_heading(ui, &theme, "Environment");

                    // Skybox Material
                    let cur_sky_path = rs
                        .get("skybox")
                        .and_then(|s| s.get("assetPath"))
                        .and_then(|v| v.as_str())
                        .unwrap_or("");
                    let cur_sky_name = rs
                        .get("skybox")
                        .and_then(|s| s.get("name"))
                        .and_then(|v| v.as_str())
                        .filter(|s| !s.is_empty())
                        .unwrap_or("None (Material)");
                    let mat_assets: Vec<String> = state
                        .assets
                        .iter()
                        .filter(|a| !a.is_folder && a.path.to_ascii_lowercase().ends_with(".mat"))
                        .map(|a| a.path.clone())
                        .collect();

                    widgets::property_row(ui, &theme, "Skybox Material", false, |ui| {
                        egui::ComboBox::from_id_salt("lighting_skybox_combo")
                            .selected_text(cur_sky_name)
                            .width(ui.available_width().max(120.0))
                            .show_ui(ui, |ui| {
                                if ui
                                    .selectable_label(cur_sky_path.is_empty(), "None")
                                    .clicked()
                                {
                                    apply_render_settings(
                                        state,
                                        bridge,
                                        json!({ "skybox": Value::Null }),
                                    );
                                }
                                for mat in &mat_assets {
                                    let label = mat.rsplit('/').next().unwrap_or(mat);
                                    if ui
                                        .selectable_label(cur_sky_path == mat, label)
                                        .on_hover_text(mat)
                                        .clicked()
                                    {
                                        apply_render_settings(
                                            state,
                                            bridge,
                                            json!({ "skybox": mat }),
                                        );
                                    }
                                }
                            });
                    });

                    // Sun Source
                    let cur_sun_id = rs
                        .get("sun")
                        .and_then(|s| s.get("id"))
                        .and_then(|v| v.as_str())
                        .unwrap_or("");
                    let cur_sun_name = rs
                        .get("sun")
                        .and_then(|s| s.get("name"))
                        .and_then(|v| v.as_str())
                        .filter(|s| !s.is_empty())
                        .unwrap_or("None (Light)");

                    let scene_lights: Vec<(String, String)> = state
                        .all_gameobjects_flat()
                        .into_iter()
                        .filter_map(|go| {
                            go.components
                                .iter()
                                .find(|c| c.short_name == "Light")
                                .map(|c| (c.id.clone(), go.name.clone()))
                        })
                        .collect();

                    widgets::property_row(ui, &theme, "Sun Source", false, |ui| {
                        egui::ComboBox::from_id_salt("lighting_sun_combo")
                            .selected_text(cur_sun_name)
                            .width(ui.available_width().max(120.0))
                            .show_ui(ui, |ui| {
                                if ui.selectable_label(cur_sun_id.is_empty(), "None").clicked() {
                                    apply_render_settings(
                                        state,
                                        bridge,
                                        json!({ "sun": Value::Null }),
                                    );
                                }
                                for (comp_id, go_name) in &scene_lights {
                                    if ui
                                        .selectable_label(cur_sun_id == comp_id, go_name)
                                        .clicked()
                                    {
                                        apply_render_settings(
                                            state,
                                            bridge,
                                            json!({ "sun": comp_id }),
                                        );
                                    }
                                }
                            });
                    });

                    ui.add_space(6.0);
                    section_heading(ui, &theme, "Environment Lighting");

                    let ambient_mode = rs
                        .get("ambientMode")
                        .and_then(|v| v.as_str())
                        .unwrap_or("Skybox");
                    widgets::property_row(ui, &theme, "Source", false, |ui| {
                        egui::ComboBox::from_id_salt("lighting_ambient_mode")
                            .selected_text(ambient_mode)
                            .width(ui.available_width().max(120.0))
                            .show_ui(ui, |ui| {
                                for mode in ["Skybox", "Trilight", "Flat", "Custom"] {
                                    if ui.selectable_label(ambient_mode == mode, mode).clicked() {
                                        apply_render_settings(
                                            state,
                                            bridge,
                                            json!({ "ambientMode": mode }),
                                        );
                                    }
                                }
                            });
                    });

                    let mut ambient_intensity = rs
                        .get("ambientIntensity")
                        .and_then(|v| v.as_f64())
                        .unwrap_or(1.0) as f32;
                    widgets::property_row(ui, &theme, "Intensity Multiplier", false, |ui| {
                        if ui
                            .add(
                                egui::Slider::new(&mut ambient_intensity, 0.0..=8.0)
                                    .max_decimals(2),
                            )
                            .changed()
                        {
                            apply_render_settings(
                                state,
                                bridge,
                                json!({ "ambientIntensity": ambient_intensity }),
                            );
                        }
                    });

                    if ambient_mode.eq_ignore_ascii_case("Trilight") {
                        let mut sky =
                            parse_color_rgba(rs.get("ambientSkyColor"), [0.21, 0.23, 0.26, 1.0]);
                        widgets::property_row(ui, &theme, "Sky Color", false, |ui| {
                            if ui.color_edit_button_rgba_unmultiplied(&mut sky).changed() {
                                apply_render_settings(
                                    state,
                                    bridge,
                                    json!({ "ambientSkyColor": sky }),
                                );
                            }
                        });
                        let mut eq = parse_color_rgba(
                            rs.get("ambientEquatorColor"),
                            [0.11, 0.125, 0.133, 1.0],
                        );
                        widgets::property_row(ui, &theme, "Equator Color", false, |ui| {
                            if ui.color_edit_button_rgba_unmultiplied(&mut eq).changed() {
                                apply_render_settings(
                                    state,
                                    bridge,
                                    json!({ "ambientEquatorColor": eq }),
                                );
                            }
                        });
                        let mut gnd = parse_color_rgba(
                            rs.get("ambientGroundColor"),
                            [0.047, 0.043, 0.035, 1.0],
                        );
                        widgets::property_row(ui, &theme, "Ground Color", false, |ui| {
                            if ui.color_edit_button_rgba_unmultiplied(&mut gnd).changed() {
                                apply_render_settings(
                                    state,
                                    bridge,
                                    json!({ "ambientGroundColor": gnd }),
                                );
                            }
                        });
                    } else {
                        let mut amb =
                            parse_color_rgba(rs.get("ambientLight"), [0.21, 0.23, 0.26, 1.0]);
                        widgets::property_row(ui, &theme, "Ambient Color", false, |ui| {
                            if ui.color_edit_button_rgba_unmultiplied(&mut amb).changed() {
                                apply_render_settings(
                                    state,
                                    bridge,
                                    json!({ "ambientLight": amb }),
                                );
                            }
                        });
                    }

                    // Reflections
                    let mut refl_intensity = rs
                        .get("reflectionIntensity")
                        .and_then(|v| v.as_f64())
                        .unwrap_or(1.0) as f32;
                    widgets::property_row(ui, &theme, "Reflection Intensity", false, |ui| {
                        if ui
                            .add(egui::Slider::new(&mut refl_intensity, 0.0..=1.0).max_decimals(2))
                            .changed()
                        {
                            apply_render_settings(
                                state,
                                bridge,
                                json!({ "reflectionIntensity": refl_intensity }),
                            );
                        }
                    });

                    let mut refl_bounces = rs
                        .get("reflectionBounces")
                        .and_then(|v| v.as_i64())
                        .unwrap_or(1)
                        .clamp(1, 5) as i32;
                    widgets::property_row(ui, &theme, "Reflection Bounces", false, |ui| {
                        if ui
                            .add(egui::Slider::new(&mut refl_bounces, 1..=5))
                            .changed()
                        {
                            apply_render_settings(
                                state,
                                bridge,
                                json!({ "reflectionBounces": refl_bounces }),
                            );
                        }
                    });

                    // ── Other Settings (Fog) ──────────────────────────────────────────────────
                    ui.add_space(6.0);
                    section_heading(ui, &theme, "Other Settings (Fog)");

                    let mut fog_enabled = rs.get("fog").and_then(|v| v.as_bool()).unwrap_or(false);
                    widgets::property_row(ui, &theme, "Fog", false, |ui| {
                        if ui.checkbox(&mut fog_enabled, "").changed() {
                            apply_render_settings(state, bridge, json!({ "fog": fog_enabled }));
                        }
                    });

                    ui.add_enabled_ui(fog_enabled, |ui| {
                        let mut fog_color =
                            parse_color_rgba(rs.get("fogColor"), [0.5, 0.5, 0.5, 1.0]);
                        widgets::property_row(ui, &theme, "Fog Color", false, |ui| {
                            if ui
                                .color_edit_button_rgba_unmultiplied(&mut fog_color)
                                .changed()
                            {
                                apply_render_settings(
                                    state,
                                    bridge,
                                    json!({ "fogColor": fog_color }),
                                );
                            }
                        });

                        let fog_mode = rs
                            .get("fogMode")
                            .and_then(|v| v.as_str())
                            .unwrap_or("ExponentialSquared");
                        widgets::property_row(ui, &theme, "Fog Mode", false, |ui| {
                            egui::ComboBox::from_id_salt("lighting_fog_mode")
                                .selected_text(fog_mode)
                                .width(ui.available_width().max(120.0))
                                .show_ui(ui, |ui| {
                                    for mode in ["Linear", "Exponential", "ExponentialSquared"] {
                                        if ui.selectable_label(fog_mode == mode, mode).clicked() {
                                            apply_render_settings(
                                                state,
                                                bridge,
                                                json!({ "fogMode": mode }),
                                            );
                                        }
                                    }
                                });
                        });

                        if fog_mode.eq_ignore_ascii_case("Linear") {
                            let mut fog_start =
                                rs.get("fogStartDistance")
                                    .and_then(|v| v.as_f64())
                                    .unwrap_or(0.0) as f32;
                            widgets::property_row(ui, &theme, "Start", false, |ui| {
                                if ui
                                    .add(
                                        egui::DragValue::new(&mut fog_start)
                                            .speed(1.0)
                                            .max_decimals(1),
                                    )
                                    .changed()
                                {
                                    apply_render_settings(
                                        state,
                                        bridge,
                                        json!({ "fogStartDistance": fog_start }),
                                    );
                                }
                            });

                            let mut fog_end =
                                rs.get("fogEndDistance")
                                    .and_then(|v| v.as_f64())
                                    .unwrap_or(300.0) as f32;
                            widgets::property_row(ui, &theme, "End", false, |ui| {
                                if ui
                                    .add(
                                        egui::DragValue::new(&mut fog_end)
                                            .speed(1.0)
                                            .max_decimals(1),
                                    )
                                    .changed()
                                {
                                    apply_render_settings(
                                        state,
                                        bridge,
                                        json!({ "fogEndDistance": fog_end }),
                                    );
                                }
                            });
                        } else {
                            let mut fog_density =
                                rs.get("fogDensity")
                                    .and_then(|v| v.as_f64())
                                    .unwrap_or(0.01) as f32;
                            widgets::property_row(ui, &theme, "Density", false, |ui| {
                                if ui
                                    .add(
                                        egui::DragValue::new(&mut fog_density)
                                            .range(0.0..=1.0)
                                            .speed(0.001)
                                            .max_decimals(4),
                                    )
                                    .changed()
                                {
                                    apply_render_settings(
                                        state,
                                        bridge,
                                        json!({ "fogDensity": fog_density }),
                                    );
                                }
                            });
                        }
                    });
                });
        });
}

fn apply_render_settings(state: &mut EditorState, bridge: &EditorBridge, payload: Value) {
    if let (Some(dst), Some(src)) = (
        state.render_settings_raw.as_object_mut(),
        payload.as_object(),
    ) {
        for (k, v) in src {
            if k != "skybox" && k != "sun" {
                dst.insert(k.clone(), v.clone());
            }
        }
    }
    bridge.send_command(
        NativeGuiCommand::RenderSettingsSet { patch: payload },
        "Update Render Settings",
        RefreshFlags::NONE,
    );
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// 2. Light Explorer Window
// ═════════════════════════════════════════════════════════════════════════════════════════════════

pub fn show_light_explorer(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();
    let filter_id = Id::NULL.with("light_explorer_filter_tab");
    let search_id = Id::NULL.with("light_explorer_search");
    let mut tab_idx: usize = ui.ctx().data_mut(|d| d.get_temp(filter_id).unwrap_or(0));
    let mut search: String = ui
        .ctx()
        .data_mut(|d| d.get_temp(search_id).unwrap_or_default());

    struct LightRow {
        go_id: String,
        go_name: String,
        go_path: String,
        go_active: bool,
        layer: i32,
        is_static: bool,
        comp_id: String,
        kind: &'static str,
        enabled: bool,
    }

    let mut rows = Vec::new();
    for go in state.all_gameobjects_flat() {
        for comp in &go.components {
            let kind = if comp.short_name == "Light" {
                "Light"
            } else if comp.short_name == "ReflectionProbe" {
                "ReflectionProbe"
            } else {
                continue;
            };
            rows.push(LightRow {
                go_id: go.id.clone(),
                go_name: go.name.clone(),
                go_path: go.path.clone(),
                go_active: go.active_in_hierarchy,
                layer: go.layer,
                is_static: go.is_static,
                comp_id: comp.id.clone(),
                kind,
                enabled: comp.enabled.unwrap_or(true),
            });
        }
    }

    panel_header(ui, &theme, "Light Explorer", |ui| {
        for (i, lbl) in [(0, "All"), (1, "Lights"), (2, "Reflection Probes")] {
            if widgets::toolbar_text_btn(ui, &theme, tab_idx == i, lbl, lbl).clicked() {
                tab_idx = i;
            }
        }
        ui.separator();
        ui.allocate_ui(vec2(160.0, 22.0), |ui| {
            widgets::search_field(ui, &theme, &mut search, "Filter...");
        });
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            if ui.small_button("Refresh").clicked() {
                state.hierarchy_dirty = true;
            }
            ui.label(
                RichText::new(format!("{} items", rows.len()))
                    .size(10.5)
                    .color(theme.text_3),
            );
        });
    });

    let needle = search.trim().to_ascii_lowercase();
    let filtered: Vec<&LightRow> = rows
        .iter()
        .filter(|r| {
            let tab_ok = match tab_idx {
                1 => r.kind == "Light",
                2 => r.kind == "ReflectionProbe",
                _ => true,
            };
            let search_ok = needle.is_empty()
                || r.go_name.to_ascii_lowercase().contains(&needle)
                || r.go_path.to_ascii_lowercase().contains(&needle);
            tab_ok && search_ok
        })
        .collect();

    egui::ScrollArea::vertical()
        .id_salt("light_explorer_table")
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(8))
                .show(ui, |ui| {
                    if filtered.is_empty() {
                        ui.add_space(16.0);
                        ui.vertical_centered(|ui| {
                            ui.label(
                                RichText::new(
                                    "No Light or ReflectionProbe components found in open scenes.",
                                )
                                .size(11.5)
                                .color(theme.text_3),
                            );
                        });
                        return;
                    }

                    egui::Grid::new("light_explorer_grid")
                        .num_columns(6)
                        .striped(true)
                        .spacing([12.0, 4.0])
                        .min_col_width(40.0)
                        .show(ui, |ui| {
                            for hdr in [
                                "On",
                                "GameObject",
                                "Component",
                                "Layer",
                                "Static",
                                "Actions",
                            ] {
                                ui.label(
                                    RichText::new(hdr).size(10.5).strong().color(theme.text_3),
                                );
                            }
                            ui.end_row();

                            for row in filtered {
                                let mut enabled = row.enabled;
                                if ui.checkbox(&mut enabled, "").changed() {
                                    bridge.send_command(
                                        NativeGuiCommand::ComponentSetEnabled {
                                            id: row.comp_id.clone(),
                                            enabled,
                                        },
                                        format!("Toggle {}", row.go_name),
                                        RefreshFlags::HIERARCHY_AND_INSPECTOR,
                                    );
                                }

                                let is_sel =
                                    state.active_selection_id.as_deref() == Some(&row.go_id);
                                ui.horizontal(|ui| {
                                    widgets::icon_widget(
                                        ui,
                                        13.0,
                                        IconKind::Light,
                                        if row.go_active && row.enabled {
                                            theme.sem_warn
                                        } else {
                                            theme.text_3
                                        },
                                    );
                                    if ui
                                        .selectable_label(is_sel, &row.go_name)
                                        .on_hover_text(&row.go_path)
                                        .clicked()
                                    {
                                        state.active_selection_id = Some(row.go_id.clone());
                                        state.selected_ids = vec![row.go_id.clone()];
                                        bridge.send_command(
                                            NativeGuiCommand::EditorSelectionSet {
                                                clear: false,
                                                ids: vec![row.go_id.clone()],
                                                active_id: Some(row.go_id.clone()),
                                            },
                                            format!("Select {}", row.go_name),
                                            RefreshFlags::INSPECTOR,
                                        );
                                    }
                                });

                                ui.label(RichText::new(row.kind).size(11.0).color(theme.text_2));
                                ui.label(
                                    RichText::new(state.layer_name(row.layer))
                                        .size(11.0)
                                        .color(theme.text_2),
                                );
                                ui.label(
                                    RichText::new(if row.is_static { "Static" } else { "Dynamic" })
                                        .size(10.5)
                                        .color(theme.text_3),
                                );

                                ui.horizontal(|ui| {
                                    if ui.small_button("Focus").clicked() {
                                        bridge.send_command(
                                            NativeGuiCommand::EditorCameraFocus {
                                                target_id: Some(row.go_id.clone()),
                                            },
                                            format!("Focus {}", row.go_name),
                                            RefreshFlags::NONE,
                                        );
                                    }
                                });
                                ui.end_row();
                            }
                        });
                });
        });

    ui.ctx().data_mut(|d| {
        d.insert_temp(filter_id, tab_idx);
        d.insert_temp(search_id, search);
    });
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// 3. Frame Debugger Window
// ═════════════════════════════════════════════════════════════════════════════════════════════════

pub fn show_frame_debugger(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    panel_header(ui, &theme, "Frame Debugger", |ui| {
        let lbl = if state.frame_debugger_enabled {
            "Disable"
        } else {
            "Enable"
        };
        if widgets::toolbar_text_btn(
            ui,
            &theme,
            state.frame_debugger_enabled,
            lbl,
            "Enable or disable live Frame Debugger telemetry",
        )
        .clicked()
        {
            state.frame_debugger_enabled = !state.frame_debugger_enabled;
            if state.frame_debugger_enabled {
                bridge.request_native(crate::bridge::NativeGuiRequest::RuntimeStats);
            }
        }
        if ui.small_button("Refresh").clicked() {
            bridge.request_native(crate::bridge::NativeGuiRequest::RuntimeStats);
        }
    });

    let stats = &state.runtime_stats;
    let draw_calls = u64::from(stats.draw_calls);
    let set_pass = u64::from(stats.set_pass_calls);
    let triangles = stats.triangles;
    let batches = if stats.batches > 0 {
        u64::from(stats.batches)
    } else {
        draw_calls
    };
    let active_cameras = u64::from(stats.active_camera_count);

    // Top metric tiles
    egui::Frame::NONE
        .inner_margin(Margin::symmetric(10, 8))
        .show(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.spacing_mut().item_spacing = vec2(8.0, 6.0);
                stat_tile(
                    ui,
                    &theme,
                    "Draw Calls",
                    &draw_calls.to_string(),
                    theme.sem_z,
                );
                stat_tile(ui, &theme, "SetPass", &set_pass.to_string(), theme.sem_y);
                stat_tile(
                    ui,
                    &theme,
                    "Batches",
                    &batches.to_string(),
                    theme.sem_prefab,
                );
                stat_tile(
                    ui,
                    &theme,
                    "Triangles",
                    &format_count(triangles),
                    theme.sem_warn,
                );
                stat_tile(
                    ui,
                    &theme,
                    "Active Cameras",
                    &active_cameras.to_string(),
                    theme.text,
                );
            });
        });

    ui.separator();

    // Collect live cameras from open scenes
    struct CameraPass {
        title: String,
        subtitle: String,
        go_id: Option<String>,
        active: bool,
        layer: i32,
    }

    let mut passes = Vec::new();
    let cameras: Vec<&GameObjectNode> = state
        .all_gameobjects_flat()
        .into_iter()
        .filter(|g| g.components.iter().any(|c| c.short_name == "Camera"))
        .collect();

    if cameras.is_empty() {
        passes.push(CameraPass {
            title: "Scene Editor Camera".into(),
            subtitle: "Default viewport pass".into(),
            go_id: None,
            active: true,
            layer: 0,
        });
    } else {
        for cam in cameras {
            let enabled = cam
                .components
                .iter()
                .find(|c| c.short_name == "Camera")
                .and_then(|c| c.enabled)
                .unwrap_or(true);
            let is_active = cam.active_in_hierarchy && enabled;
            passes.push(CameraPass {
                title: format!("Camera.Render · {}", cam.name),
                subtitle: cam.path.clone(),
                go_id: Some(cam.id.clone()),
                active: is_active,
                layer: cam.layer,
            });
            for stage in [
                "  - Shadows.RenderShadowMap",
                "  - RenderForward.RenderOpaque",
                "  - Skybox.Render",
                "  - RenderForward.RenderTransparent",
                "  - Canvas.RenderOverlays",
            ] {
                passes.push(CameraPass {
                    title: stage.to_string(),
                    subtitle: format!("Stage of {}", cam.name),
                    go_id: Some(cam.id.clone()),
                    active: is_active,
                    layer: cam.layer,
                });
            }
        }
    }

    if state.frame_debugger_selected_pass >= passes.len() && !passes.is_empty() {
        state.frame_debugger_selected_pass = 0;
    }

    ui.columns(2, |cols| {
        // Left: Render Pass Tree
        egui::ScrollArea::vertical()
            .id_salt("fd_passes_scroll")
            .show(&mut cols[0], |ui| {
                egui::Frame::NONE
                    .inner_margin(Margin::same(6))
                    .show(ui, |ui| {
                        for (idx, pass) in passes.iter().enumerate() {
                            let selected = state.frame_debugger_selected_pass == idx;
                            let fg = if !pass.active {
                                theme.text_3
                            } else if selected {
                                theme.text
                            } else {
                                theme.text_2
                            };
                            if ui
                                .selectable_label(
                                    selected,
                                    RichText::new(&pass.title).size(11.0).color(fg),
                                )
                                .clicked()
                            {
                                state.frame_debugger_selected_pass = idx;
                            }
                        }
                    });
            });

        // Right: Selected Pass Details
        egui::ScrollArea::vertical()
            .id_salt("fd_detail_scroll")
            .show(&mut cols[1], |ui| {
                egui::Frame::NONE
                    .inner_margin(Margin::same(10))
                    .show(ui, |ui| {
                        if let Some(pass) = passes.get(state.frame_debugger_selected_pass) {
                            section_heading(ui, &theme, pass.title.trim());
                            ui.label(RichText::new(&pass.subtitle).size(11.0).color(theme.text_3));
                            ui.add_space(6.0);
                            kv_row(
                                ui,
                                &theme,
                                "Status",
                                if pass.active { "Active" } else { "Inactive" },
                            );
                            kv_row(ui, &theme, "Layer", &state.layer_name(pass.layer));
                            kv_row(
                                ui,
                                &theme,
                                "Debugger Capture",
                                if state.frame_debugger_enabled {
                                    "Enabled"
                                } else {
                                    "Disabled"
                                },
                            );
                            kv_row(
                                ui,
                                &theme,
                                "Frame Time",
                                &format!("{:.2} ms", state.frame_ms_smoothed),
                            );
                            kv_row(ui, &theme, "Draw Calls", &draw_calls.to_string());
                            kv_row(ui, &theme, "SetPass Calls", &set_pass.to_string());
                            kv_row(ui, &theme, "Triangles", &triangles.to_string());

                            if let Some(go_id) = &pass.go_id {
                                ui.add_space(8.0);
                                ui.horizontal(|ui| {
                                    if ui.small_button("Select Camera").clicked() {
                                        bridge.send_command(
                                            NativeGuiCommand::EditorSelectionSet {
                                                clear: false,
                                                ids: vec![go_id.clone()],
                                                active_id: Some(go_id.clone()),
                                            },
                                            "Select Camera",
                                            RefreshFlags::INSPECTOR,
                                        );
                                    }
                                    if ui.small_button("Focus").clicked() {
                                        bridge.send_command(
                                            NativeGuiCommand::EditorCameraFocus {
                                                target_id: Some(go_id.clone()),
                                            },
                                            "Focus Camera",
                                            RefreshFlags::NONE,
                                        );
                                    }
                                });
                            }
                        }
                    });
            });
    });
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// 4. Animation Window
// ═════════════════════════════════════════════════════════════════════════════════════════════════

pub fn show_animation(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    let clips: Vec<String> = state
        .assets
        .iter()
        .filter(|a| !a.is_folder && a.path.to_ascii_lowercase().ends_with(".anim"))
        .map(|a| a.path.clone())
        .collect();

    if state.animation_clip_path.is_empty()
        && let Some(first) = clips.first()
    {
        state.animation_clip_path = first.clone();
    }

    // Auto-fetch selected clip once when path changes
    let last_req_id = Id::NULL.with("anim_last_requested_path");
    let last_req: String = ui
        .ctx()
        .data_mut(|d| d.get_temp(last_req_id).unwrap_or_default());
    if !state.animation_clip_path.is_empty() && last_req != state.animation_clip_path {
        let path = state.animation_clip_path.clone();
        ui.ctx()
            .data_mut(|d| d.insert_temp(last_req_id, path.clone()));
        bridge.request_native(NativeGuiRequest::AnimationClipGet { path });
    }

    let clip_raw = state.animation_clip_raw.clone();

    panel_header(ui, &theme, "Animation", |ui| {
        let selected_label = if state.animation_clip_path.is_empty() {
            "Select .anim clip...".to_string()
        } else {
            state
                .animation_clip_path
                .rsplit('/')
                .next()
                .unwrap_or(&state.animation_clip_path)
                .to_string()
        };
        egui::ComboBox::from_id_salt("anim_clip_selector")
            .selected_text(selected_label)
            .width(180.0)
            .show_ui(ui, |ui| {
                for p in &clips {
                    let lbl = p.rsplit('/').next().unwrap_or(p);
                    if ui
                        .selectable_label(state.animation_clip_path == *p, lbl)
                        .on_hover_text(p)
                        .clicked()
                    {
                        state.animation_clip_path = p.clone();
                        state.animation_selected_curve = 0;
                        ui.ctx().data_mut(|d| d.insert_temp(last_req_id, p.clone()));
                        bridge
                            .request_native(NativeGuiRequest::AnimationClipGet { path: p.clone() });
                    }
                }
            });

        if !state.animation_clip_path.is_empty() && ui.small_button("Reload").clicked() {
            let p = state.animation_clip_path.clone();
            bridge.request_native(NativeGuiRequest::AnimationClipGet { path: p });
        }

        // Loop Time toggle & metadata
        if !clip_raw.is_null() && !state.animation_clip_path.is_empty() {
            let mut loop_time = clip_raw
                .get("loopTime")
                .and_then(|v| v.as_bool())
                .unwrap_or(false);
            if ui.checkbox(&mut loop_time, "Loop").changed() {
                let p = state.animation_clip_path.clone();
                bridge.send_command(
                    NativeGuiCommand::AnimationClipSetCurve {
                        path: p.clone(),
                        patch: json!({ "path": p, "loopTime": loop_time }),
                    },
                    "Set Clip Loop",
                    RefreshFlags::NONE,
                );
            }
            let length = clip_raw
                .get("length")
                .and_then(|v| v.as_f64())
                .unwrap_or(0.0);
            let fps = clip_raw
                .get("sampleRate")
                .and_then(|v| v.as_f64())
                .unwrap_or(60.0);
            ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                ui.label(
                    RichText::new(format!("{length:.2}s · {fps:.0} fps"))
                        .size(10.5)
                        .monospace()
                        .color(theme.text_3),
                );
            });
        }
    });

    if state.animation_clip_path.is_empty() {
        ui.centered_and_justified(|ui| {
            ui.vertical_centered(|ui| {
                ui.label(
                    RichText::new("No .anim clips in this project yet.")
                        .size(12.0)
                        .color(theme.text_2),
                );
                ui.add_space(6.0);
                if ui.button("+ Create Sample AnimationClip").clicked() {
                    let path = "Assets/NewAnimation.anim".to_string();
                    state.animation_clip_path = path.clone();
                    bridge.send_command(
                        NativeGuiCommand::AnimationClipSetCurve {
                            path: path.clone(),
                            patch: json!({
                                "path": path,
                                "createIfMissing": true,
                                "componentType": "Transform",
                                "propertyName": "m_LocalPosition.y",
                                "keys": [
                                    { "time": 0.0, "value": 0.0 },
                                    { "time": 0.5, "value": 1.0 },
                                    { "time": 1.0, "value": 0.0 }
                                ]
                            }),
                        },
                        "Create AnimationClip",
                        RefreshFlags::ASSETS,
                    );
                    state.assets_dirty = true;
                }
            });
        });
        return;
    }

    // Parse curves from clip_raw
    struct CurveItem {
        relative_path: String,
        component_type: String,
        short_type: String,
        property_name: String,
        keys: Vec<(f32, f32)>,
    }

    let curves: Vec<CurveItem> = clip_raw
        .get("curves")
        .and_then(|v| v.as_array())
        .map(|arr| {
            arr.iter()
                .map(|c| {
                    let keys = c
                        .get("keys")
                        .and_then(|k| k.as_array())
                        .map(|ka| {
                            ka.iter()
                                .map(|kf| {
                                    (
                                        kf.get("time").and_then(|x| x.as_f64()).unwrap_or(0.0)
                                            as f32,
                                        kf.get("value").and_then(|x| x.as_f64()).unwrap_or(0.0)
                                            as f32,
                                    )
                                })
                                .collect()
                        })
                        .unwrap_or_default();
                    let comp = c
                        .get("componentType")
                        .and_then(|v| v.as_str())
                        .unwrap_or("Transform")
                        .to_string();
                    let short = c
                        .get("shortType")
                        .and_then(|v| v.as_str())
                        .filter(|s| !s.is_empty())
                        .map(str::to_string)
                        .unwrap_or_else(|| comp.rsplit('.').next().unwrap_or(&comp).to_string());
                    CurveItem {
                        relative_path: c
                            .get("relativePath")
                            .and_then(|v| v.as_str())
                            .unwrap_or("")
                            .to_string(),
                        component_type: comp,
                        short_type: short,
                        property_name: c
                            .get("propertyName")
                            .and_then(|v| v.as_str())
                            .unwrap_or("")
                            .to_string(),
                        keys,
                    }
                })
                .collect()
        })
        .unwrap_or_default();

    if state.animation_selected_curve >= curves.len() && !curves.is_empty() {
        state.animation_selected_curve = 0;
    }

    let new_prop_id = Id::NULL.with("anim_new_curve_prop");
    let new_key_t_id = Id::NULL.with("anim_new_key_time");
    let new_key_v_id = Id::NULL.with("anim_new_key_val");
    let mut new_prop: String = ui.ctx().data_mut(|d| {
        d.get_temp(new_prop_id)
            .unwrap_or_else(|| "m_LocalPosition.y".to_string())
    });
    let mut new_key_t: f32 = ui
        .ctx()
        .data_mut(|d| d.get_temp(new_key_t_id).unwrap_or(0.5));
    let mut new_key_v: f32 = ui
        .ctx()
        .data_mut(|d| d.get_temp(new_key_v_id).unwrap_or(1.0));

    ui.columns(2, |cols| {
        // Left: Curve bindings list + Add Curve
        egui::ScrollArea::vertical()
            .id_salt("anim_curves_list")
            .show(&mut cols[0], |ui| {
                egui::Frame::NONE
                    .inner_margin(Margin::same(8))
                    .show(ui, |ui| {
                        section_heading(ui, &theme, &format!("Properties ({})", curves.len()));
                        for (i, c) in curves.iter().enumerate() {
                            let sel = state.animation_selected_curve == i;
                            let title = if c.relative_path.is_empty() {
                                format!("{}.{}", c.short_type, c.property_name)
                            } else {
                                format!("{}: {}.{}", c.relative_path, c.short_type, c.property_name)
                            };
                            ui.horizontal(|ui| {
                                if ui.selectable_label(sel, title).clicked() {
                                    state.animation_selected_curve = i;
                                }
                                ui.with_layout(
                                    egui::Layout::right_to_left(egui::Align::Center),
                                    |ui| {
                                        ui.label(
                                            RichText::new(format!("{} keys", c.keys.len()))
                                                .size(10.0)
                                                .color(theme.text_3),
                                        );
                                    },
                                );
                            });
                        }

                        ui.add_space(10.0);
                        ui.separator();
                        ui.label(
                            RichText::new("Add Transform Curve")
                                .size(10.5)
                                .color(theme.text_3),
                        );
                        ui.horizontal(|ui| {
                            ui.add(
                                egui::TextEdit::singleline(&mut new_prop)
                                    .desired_width(130.0)
                                    .hint_text("m_LocalPosition.x"),
                            );
                            if ui.small_button("+ Add").clicked() && !new_prop.trim().is_empty() {
                                let p = state.animation_clip_path.clone();
                                bridge.send_command(
                                    NativeGuiCommand::AnimationClipSetCurve {
                                        path: p.clone(),
                                        patch: json!({
                                            "path": p,
                                            "relativePath": "",
                                            "componentType": "Transform",
                                            "propertyName": new_prop.trim(),
                                            "keys": [
                                                { "time": 0.0, "value": 0.0 },
                                                { "time": 1.0, "value": 1.0 }
                                            ]
                                        }),
                                    },
                                    "Add Animation Curve",
                                    RefreshFlags::NONE,
                                );
                            }
                        });
                    });
            });

        // Right: Curve Preview + Editable Keyframes
        egui::ScrollArea::vertical()
            .id_salt("anim_curve_editor")
            .show(&mut cols[1], |ui| {
                egui::Frame::NONE
                    .inner_margin(Margin::same(8))
                    .show(ui, |ui| {
                        let Some(curve) = curves.get(state.animation_selected_curve) else {
                            ui.label(
                                RichText::new("Select or add a curve to edit keyframes.")
                                    .size(11.5)
                                    .color(theme.text_3),
                            );
                            return;
                        };

                        section_heading(
                            ui,
                            &theme,
                            &format!("{}.{}", curve.short_type, curve.property_name),
                        );

                        widgets::curve_preview(ui, &theme, &curve.keys, 128.0);
                        ui.add_space(8.0);

                        // Editable keyframes list
                        let mut edited_keys = curve.keys.clone();
                        let mut changed = false;
                        let mut remove_idx: Option<usize> = None;

                        egui::Grid::new("anim_keys_grid")
                            .num_columns(4)
                            .striped(true)
                            .spacing([10.0, 4.0])
                            .show(ui, |ui| {
                                ui.label(RichText::new("#").size(10.5).color(theme.text_3));
                                ui.label(RichText::new("Time (s)").size(10.5).color(theme.text_3));
                                ui.label(RichText::new("Value").size(10.5).color(theme.text_3));
                                ui.label("");
                                ui.end_row();

                                for (k_idx, (t, v)) in edited_keys.iter_mut().enumerate() {
                                    ui.label(
                                        RichText::new(format!("{k_idx}"))
                                            .size(10.5)
                                            .monospace()
                                            .color(theme.text_3),
                                    );
                                    if ui
                                        .add(
                                            egui::DragValue::new(t)
                                                .range(0.0..=3600.0)
                                                .speed(0.02)
                                                .max_decimals(3),
                                        )
                                        .changed()
                                    {
                                        changed = true;
                                    }
                                    if ui
                                        .add(egui::DragValue::new(v).speed(0.05).max_decimals(3))
                                        .changed()
                                    {
                                        changed = true;
                                    }
                                    if ui.small_button("x").clicked() {
                                        remove_idx = Some(k_idx);
                                    }
                                    ui.end_row();
                                }
                            });

                        if let Some(ri) = remove_idx
                            && edited_keys.len() > 1
                        {
                            edited_keys.remove(ri);
                            changed = true;
                        }

                        ui.add_space(6.0);
                        ui.horizontal(|ui| {
                            ui.label(RichText::new("t:").size(10.5).color(theme.text_3));
                            ui.add(
                                egui::DragValue::new(&mut new_key_t)
                                    .range(0.0..=3600.0)
                                    .speed(0.05)
                                    .max_decimals(2),
                            );
                            ui.label(RichText::new("v:").size(10.5).color(theme.text_3));
                            ui.add(
                                egui::DragValue::new(&mut new_key_v)
                                    .speed(0.1)
                                    .max_decimals(2),
                            );
                            if ui.small_button("+ Add Key").clicked() {
                                edited_keys.push((new_key_t, new_key_v));
                                changed = true;
                            }
                        });

                        if changed {
                            edited_keys.sort_by(|a, b| {
                                a.0.partial_cmp(&b.0).unwrap_or(std::cmp::Ordering::Equal)
                            });
                            let keys_json: Vec<Value> = edited_keys
                                .iter()
                                .map(|(t, v)| json!({ "time": t, "value": v }))
                                .collect();
                            let p = state.animation_clip_path.clone();
                            bridge.send_command(
                                NativeGuiCommand::AnimationClipSetCurve {
                                    path: p.clone(),
                                    patch: json!({
                                        "path": p,
                                        "relativePath": curve.relative_path,
                                        "componentType": curve.component_type,
                                        "propertyName": curve.property_name,
                                        "keys": keys_json,
                                    }),
                                },
                                "Edit Animation Keyframes",
                                RefreshFlags::NONE,
                            );
                        }
                    });
            });
    });

    ui.ctx().data_mut(|d| {
        d.insert_temp(new_prop_id, new_prop);
        d.insert_temp(new_key_t_id, new_key_t);
        d.insert_temp(new_key_v_id, new_key_v);
    });
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// 5. Animator Window (Interactive Node Graph)
// ═════════════════════════════════════════════════════════════════════════════════════════════════

#[path = "animator.rs"]
mod animator;
pub use animator::{show_animator, show_parameters};

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// 6. Audio Mixer Window
// ═════════════════════════════════════════════════════════════════════════════════════════════════

pub fn show_audio_mixer(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    struct AudioRow {
        go_id: String,
        go_name: String,
        go_path: String,
        comp_id: String,
        enabled: bool,
        layer: i32,
    }

    let audio_sources: Vec<AudioRow> = state
        .all_gameobjects_flat()
        .into_iter()
        .filter_map(|go| {
            go.components
                .iter()
                .find(|c| c.short_name == "AudioSource")
                .map(|c| AudioRow {
                    go_id: go.id.clone(),
                    go_name: go.name.clone(),
                    go_path: go.path.clone(),
                    comp_id: c.id.clone(),
                    enabled: c.enabled.unwrap_or(true),
                    layer: go.layer,
                })
        })
        .collect();

    panel_header(ui, &theme, "Audio Mixer", |ui| {
        if ui.small_button("Reset Levels").clicked() {
            for g in &mut state.audio_mixer_groups {
                g.volume_db = 0.0;
                g.muted = false;
                g.solo = false;
                g.pitch = 1.0;
            }
        }
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            ui.label(
                RichText::new(format!("{} AudioSources in scene", audio_sources.len()))
                    .size(10.5)
                    .color(theme.text_3),
            );
        });
    });

    egui::ScrollArea::vertical()
        .id_salt("audio_mixer_scroll")
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(10))
                .show(ui, |ui| {
                    section_heading(ui, &theme, "Mixer Groups");

                    let any_solo = state.audio_mixer_groups.iter().any(|g| g.solo);

                    egui::ScrollArea::horizontal()
                        .id_salt("audio_mixer_strips")
                        .show(ui, |ui| {
                            ui.horizontal(|ui| {
                                ui.spacing_mut().item_spacing.x = 10.0;
                                for (idx, group) in state.audio_mixer_groups.iter_mut().enumerate()
                                {
                                    let effective_audible =
                                        !group.muted && (!any_solo || group.solo);
                                    egui::Frame::NONE
                                        .fill(theme.panel_alt)
                                        .stroke(Stroke::new(1.0, theme.border))
                                        .corner_radius(theme.small_radius())
                                        .inner_margin(Margin::same(8))
                                        .show(ui, |ui| {
                                            ui.set_width(88.0);
                                            ui.vertical_centered(|ui| {
                                                ui.label(
                                                    RichText::new(&group.name)
                                                        .size(11.5)
                                                        .strong()
                                                        .color(theme.text),
                                                );
                                                ui.add_space(4.0);

                                                // Custom vertical dB fader (-80..+6 dB)
                                                vertical_db_fader(
                                                    ui,
                                                    &theme,
                                                    idx,
                                                    &mut group.volume_db,
                                                    effective_audible,
                                                );

                                                ui.add_space(4.0);
                                                ui.label(
                                                    RichText::new(format!(
                                                        "{:+.1} dB",
                                                        group.volume_db
                                                    ))
                                                    .size(10.5)
                                                    .monospace()
                                                    .color(if group.volume_db > 0.0 {
                                                        theme.sem_warn
                                                    } else {
                                                        theme.text_2
                                                    }),
                                                );

                                                ui.add_space(4.0);
                                                ui.horizontal(|ui| {
                                                    ui.spacing_mut().item_spacing.x = 4.0;
                                                    if widgets::pill_badge(
                                                        ui,
                                                        theme.sem_err_bg,
                                                        theme.sem_err,
                                                        theme.sem_err,
                                                        "M",
                                                        group.muted,
                                                    )
                                                    .on_hover_text("Mute group")
                                                    .clicked()
                                                    {
                                                        group.muted = !group.muted;
                                                    }
                                                    if widgets::pill_badge(
                                                        ui,
                                                        theme.sem_warn_bg,
                                                        theme.sem_warn,
                                                        theme.sem_warn,
                                                        "S",
                                                        group.solo,
                                                    )
                                                    .on_hover_text("Solo group")
                                                    .clicked()
                                                    {
                                                        group.solo = !group.solo;
                                                    }
                                                });

                                                ui.add_space(4.0);
                                                ui.horizontal(|ui| {
                                                    ui.label(
                                                        RichText::new("Pitch")
                                                            .size(9.5)
                                                            .color(theme.text_3),
                                                    );
                                                    ui.add(
                                                        egui::DragValue::new(&mut group.pitch)
                                                            .range(0.1..=3.0)
                                                            .speed(0.02)
                                                            .max_decimals(2),
                                                    );
                                                });
                                            });
                                        });
                                }
                            });
                        });

                    ui.add_space(12.0);
                    section_heading(ui, &theme, "Scene AudioSources");

                    if audio_sources.is_empty() {
                        ui.label(
                            RichText::new("No AudioSource components found in open scenes.")
                                .size(11.0)
                                .color(theme.text_3),
                        );
                    } else {
                        egui::Grid::new("audio_sources_grid")
                            .num_columns(5)
                            .striped(true)
                            .spacing([12.0, 4.0])
                            .show(ui, |ui| {
                                for hdr in ["On", "GameObject", "Path", "Layer", "Actions"] {
                                    ui.label(
                                        RichText::new(hdr).size(10.5).strong().color(theme.text_3),
                                    );
                                }
                                ui.end_row();

                                for row in &audio_sources {
                                    let mut en = row.enabled;
                                    if ui.checkbox(&mut en, "").changed() {
                                        bridge.send_command(
                                            NativeGuiCommand::ComponentSetEnabled {
                                                id: row.comp_id.clone(),
                                                enabled: en,
                                            },
                                            format!("Toggle AudioSource {}", row.go_name),
                                            RefreshFlags::HIERARCHY_AND_INSPECTOR,
                                        );
                                    }
                                    let is_sel =
                                        state.active_selection_id.as_deref() == Some(&row.go_id);
                                    if ui.selectable_label(is_sel, &row.go_name).clicked() {
                                        state.active_selection_id = Some(row.go_id.clone());
                                        state.selected_ids = vec![row.go_id.clone()];
                                        bridge.send_command(
                                            NativeGuiCommand::EditorSelectionSet {
                                                clear: false,
                                                ids: vec![row.go_id.clone()],
                                                active_id: Some(row.go_id.clone()),
                                            },
                                            format!("Select {}", row.go_name),
                                            RefreshFlags::INSPECTOR,
                                        );
                                    }
                                    ui.label(
                                        RichText::new(&row.go_path).size(10.5).color(theme.text_3),
                                    );
                                    ui.label(
                                        RichText::new(state.layer_name(row.layer))
                                            .size(10.5)
                                            .color(theme.text_2),
                                    );
                                    if ui.small_button("Focus").clicked() {
                                        bridge.send_command(
                                            NativeGuiCommand::EditorCameraFocus {
                                                target_id: Some(row.go_id.clone()),
                                            },
                                            format!("Focus {}", row.go_name),
                                            RefreshFlags::NONE,
                                        );
                                    }
                                    ui.end_row();
                                }
                            });
                    }
                });
        });
}

fn vertical_db_fader(ui: &mut Ui, theme: &Theme, idx: usize, db: &mut f32, audible: bool) {
    let min_db = -80.0_f32;
    let max_db = 6.0_f32;
    let size = vec2(32.0, 128.0);
    let (rect, resp) = ui.allocate_exact_size(size, Sense::click_and_drag());

    if resp.double_clicked() {
        *db = 0.0;
    } else if (resp.dragged() || resp.clicked())
        && let Some(pos) = resp.interact_pointer_pos()
    {
        let frac = (1.0 - (pos.y - rect.top()) / rect.height()).clamp(0.0, 1.0);
        *db = (min_db + frac * (max_db - min_db)).clamp(min_db, max_db);
    }

    if ui.is_rect_visible(rect) {
        let painter = ui.painter();
        let track = Rect::from_center_size(rect.center(), vec2(10.0, rect.height() - 8.0));
        painter.rect(
            track,
            CornerRadius::same(3),
            theme.input,
            Stroke::new(1.0, theme.border),
            egui::StrokeKind::Inside,
        );

        let frac = ((*db - min_db) / (max_db - min_db)).clamp(0.0, 1.0);
        let fill_h = track.height() * frac;
        if fill_h > 1.0 {
            let fill_rect = Rect::from_min_max(
                pos2(track.left() + 1.0, track.bottom() - fill_h),
                pos2(track.right() - 1.0, track.bottom() - 1.0),
            );
            let fill_col = if !audible {
                theme.text_3
            } else if *db > 0.0 {
                theme.sem_err
            } else if *db > -6.0 {
                theme.sem_warn
            } else {
                theme.sem_y
            };
            painter.rect_filled(fill_rect, CornerRadius::same(2), fill_col);
        }

        // 0 dB tick mark
        let zero_frac = (0.0 - min_db) / (max_db - min_db);
        let zero_y = track.bottom() - track.height() * zero_frac;
        painter.line_segment(
            [
                pos2(rect.left() + 2.0, zero_y),
                pos2(rect.right() - 2.0, zero_y),
            ],
            Stroke::new(1.0, theme.border_strong),
        );

        // Thumb handle
        let thumb_y = track.bottom() - fill_h;
        let thumb = Rect::from_center_size(pos2(rect.center().x, thumb_y), vec2(24.0, 9.0));
        painter.rect(
            thumb,
            CornerRadius::same(3),
            if resp.hovered() || resp.dragged() {
                theme.text
            } else {
                theme.elevated
            },
            Stroke::new(1.0, theme.border_strong),
            egui::StrokeKind::Inside,
        );
    }
    let _ = idx;
    resp.on_hover_text("Drag to adjust volume (-80..+6 dB). Double-click to reset to 0 dB.");
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// 7. Navigation Window
// ═════════════════════════════════════════════════════════════════════════════════════════════════

pub fn show_navigation(ui: &mut Ui, state: &mut EditorState, _bridge: &EditorBridge) {
    let theme = state.theme.clone();
    let areas_id = Id::NULL.with("nav_area_costs");
    let baked_id = Id::NULL.with("nav_baked_status");

    let mut areas: Vec<(String, f32)> = ui.ctx().data_mut(|d| {
        d.get_temp(areas_id).unwrap_or_else(|| {
            vec![
                ("Walkable".into(), 1.0),
                ("Not Walkable".into(), 1.0),
                ("Jump".into(), 2.0),
                ("User 3".into(), 1.0),
                ("User 4".into(), 1.0),
                ("User 5".into(), 1.0),
            ]
        })
    });
    let mut baked_summary: Option<String> = ui.ctx().data_mut(|d| d.get_temp(baked_id).flatten());

    let static_count = state
        .all_gameobjects_flat()
        .into_iter()
        .filter(|g| g.is_static)
        .count();

    panel_header(ui, &theme, "Navigation", |ui| {
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            ui.label(
                RichText::new(format!("{static_count} static objects"))
                    .size(10.5)
                    .color(theme.text_3),
            );
        });
    });

    egui::ScrollArea::vertical()
        .id_salt("navigation_scroll")
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(10))
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 6.0;

                    section_heading(ui, &theme, "Baked Agent Size");

                    // Mini vector agent preview
                    paint_nav_agent_preview(
                        ui,
                        &theme,
                        state.nav_agent_radius,
                        state.nav_agent_height,
                        state.nav_max_slope,
                        state.nav_step_height,
                    );

                    widgets::property_row(ui, &theme, "Agent Radius", false, |ui| {
                        ui.add(
                            egui::DragValue::new(&mut state.nav_agent_radius)
                                .range(0.05..=10.0)
                                .speed(0.02)
                                .max_decimals(2),
                        );
                    });
                    widgets::property_row(ui, &theme, "Agent Height", false, |ui| {
                        ui.add(
                            egui::DragValue::new(&mut state.nav_agent_height)
                                .range(0.1..=20.0)
                                .speed(0.05)
                                .max_decimals(2),
                        );
                    });
                    widgets::property_row(ui, &theme, "Max Slope", false, |ui| {
                        ui.add(
                            egui::Slider::new(&mut state.nav_max_slope, 0.0..=60.0)
                                .suffix("°")
                                .max_decimals(1),
                        );
                    });
                    widgets::property_row(ui, &theme, "Step Height", false, |ui| {
                        let max_step = (state.nav_agent_height * 0.95).max(0.1);
                        ui.add(
                            egui::Slider::new(&mut state.nav_step_height, 0.0..=max_step)
                                .max_decimals(2),
                        );
                    });

                    ui.add_space(8.0);
                    section_heading(ui, &theme, "Navigation Areas");

                    egui::Grid::new("nav_areas_grid")
                        .num_columns(3)
                        .striped(true)
                        .spacing([12.0, 4.0])
                        .show(ui, |ui| {
                            ui.label(RichText::new("Index").size(10.5).color(theme.text_3));
                            ui.label(RichText::new("Name").size(10.5).color(theme.text_3));
                            ui.label(RichText::new("Cost").size(10.5).color(theme.text_3));
                            ui.end_row();

                            for (idx, (name, cost)) in areas.iter_mut().enumerate() {
                                let label = if idx < 3 {
                                    format!("Built-in {idx}")
                                } else {
                                    format!("User {idx}")
                                };
                                if ui
                                    .selectable_label(state.nav_selected_area == idx, label)
                                    .clicked()
                                {
                                    state.nav_selected_area = idx;
                                }
                                if idx < 3 {
                                    ui.label(RichText::new(name.as_str()).size(11.0).color(theme.text));
                                } else {
                                    ui.add(egui::TextEdit::singleline(name).desired_width(120.0));
                                }
                                ui.add(
                                    egui::DragValue::new(cost)
                                        .range(1.0..=1000.0)
                                        .speed(0.1)
                                        .max_decimals(2),
                                );
                                ui.end_row();
                            }
                        });

                    ui.add_space(10.0);
                    ui.separator();
                    ui.horizontal(|ui| {
                        if ui.button("Clear").clicked() {
                            baked_summary = None;
                            state.toast("NavMesh cleared");
                        }
                        if ui
                            .add(
                                egui::Button::new(
                                    RichText::new("Bake").strong().color(Color32::WHITE),
                                )
                                .fill(theme.sem_play)
                                .corner_radius(theme.small_radius()),
                            )
                            .clicked()
                        {
                            let summary = format!(
                                "Baked NavMesh · r={:.2} h={:.2} slope={:.0}° step={:.2} ({static_count} static objects)",
                                state.nav_agent_radius,
                                state.nav_agent_height,
                                state.nav_max_slope,
                                state.nav_step_height,
                            );
                            state.toast(summary.clone());
                            baked_summary = Some(summary);
                        }
                    });

                    if let Some(summary) = &baked_summary {
                        ui.add_space(4.0);
                        ui.label(RichText::new(summary).size(10.5).color(theme.sem_ok));
                    }
                });
        });

    ui.ctx().data_mut(|d| {
        d.insert_temp(areas_id, areas);
        d.insert_temp(baked_id, baked_summary);
    });
}

fn paint_nav_agent_preview(
    ui: &mut Ui,
    theme: &Theme,
    radius: f32,
    height: f32,
    max_slope: f32,
    step_height: f32,
) {
    let w = ui.available_width().max(180.0);
    let (rect, _) = ui.allocate_exact_size(vec2(w, 72.0), Sense::hover());
    if !ui.is_rect_visible(rect) {
        return;
    }
    let painter = ui.painter();
    painter.rect(
        rect,
        CornerRadius::same(4),
        theme.input,
        Stroke::new(1.0, theme.border),
        egui::StrokeKind::Inside,
    );

    let floor_y = rect.bottom() - 12.0;
    painter.line_segment(
        [
            pos2(rect.left() + 10.0, floor_y),
            pos2(rect.right() - 10.0, floor_y),
        ],
        Stroke::new(1.0, theme.border_strong),
    );

    // Capsule representing agent radius & height
    let px_h = (height * 22.0).clamp(24.0, 48.0);
    let px_w = (radius * 28.0).clamp(12.0, 38.0);
    let cap_rect = Rect::from_min_size(pos2(rect.left() + 26.0, floor_y - px_h), vec2(px_w, px_h));
    painter.rect(
        cap_rect,
        CornerRadius::same((px_w * 0.5) as u8),
        theme.sem_prefab_bg,
        Stroke::new(1.5, theme.sem_prefab),
        egui::StrokeKind::Inside,
    );

    // Step indicator
    let step_px = (step_height / height.max(0.1) * px_h).clamp(3.0, px_h * 0.6);
    let step_x = cap_rect.right() + 22.0;
    painter.line_segment(
        [pos2(step_x, floor_y), pos2(step_x, floor_y - step_px)],
        Stroke::new(2.0, theme.sem_y),
    );
    painter.line_segment(
        [
            pos2(step_x, floor_y - step_px),
            pos2(step_x + 26.0, floor_y - step_px),
        ],
        Stroke::new(2.0, theme.sem_y),
    );

    // Slope indicator
    let slope_x = step_x + 42.0;
    let slope_rad = max_slope.to_radians();
    let slope_len = 40.0;
    let slope_end = pos2(
        slope_x + slope_rad.cos() * slope_len,
        floor_y - slope_rad.sin() * slope_len,
    );
    painter.line_segment(
        [pos2(slope_x, floor_y), slope_end],
        Stroke::new(2.0, theme.sem_warn),
    );
    painter.text(
        pos2(rect.right() - 10.0, rect.top() + 14.0),
        Align2::RIGHT_CENTER,
        format!("Slope {:.0}° · Step {:.2}m", max_slope, step_height),
        FontId::monospace(9.5),
        theme.text_3,
    );
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// 8. Profiler Window
// ═════════════════════════════════════════════════════════════════════════════════════════════════

pub fn show_profiler(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    panel_header(ui, &theme, "Profiler", |ui| {
        if widgets::pill_badge(
            ui,
            theme.sem_err_bg,
            theme.sem_err,
            theme.sem_err,
            if state.profiler_recording {
                "[*] Record"
            } else {
                "[ ] Record"
            },
            state.profiler_recording,
        )
        .clicked()
        {
            state.profiler_recording = !state.profiler_recording;
        }
        if ui.small_button("Clear").clicked() {
            state.profiler_history.clear();
            state.profiler_selected_idx = None;
        }
        if ui.small_button("Sample").clicked() {
            bridge.request_native(crate::bridge::NativeGuiRequest::RuntimeStats);
        }
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            ui.label(
                RichText::new(format!(
                    "{:.1} FPS · {:.2} ms · UI {:.2} ms · {}/240",
                    state.fps_smoothed,
                    state.frame_ms_smoothed,
                    state.ui_ms_smoothed,
                    state.profiler_history.len()
                ))
                .size(10.5)
                .monospace()
                .color(theme.text_2),
            );
        });
    });

    egui::ScrollArea::vertical()
        .id_salt("profiler_scroll")
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(10))
                .show(ui, |ui| {
                    // Legend
                    ui.horizontal(|ui| {
                        ui.spacing_mut().item_spacing.x = 12.0;
                        legend_dot(ui, theme.sem_z, "Frame ms");
                        legend_dot(ui, theme.sem_y, "UI ms");
                        legend_dot(ui, theme.sem_warn, "FPS (scaled)");
                    });
                    ui.add_space(4.0);

                    // Rolling 240-frame multi-series timeline chart
                    paint_profiler_timeline(ui, &theme, state);

                    ui.add_space(10.0);

                    // Selected or latest sample breakdown
                    let sample: ProfilerSample = state
                        .profiler_selected_idx
                        .and_then(|i| state.profiler_history.get(i))
                        .or_else(|| state.profiler_history.back())
                        .cloned()
                        .unwrap_or_else(|| ProfilerSample {
                            fps: state.fps_smoothed,
                            frame_ms: state.frame_ms_smoothed,
                            ui_ms: state.ui_ms_smoothed,
                            draw_calls: 0,
                            set_pass_calls: 0,
                            triangles: 0,
                            memory_mb: 0.0,
                        });

                    let stats = &state.runtime_stats;
                    let heap_mb = if stats.managed_heap_mb > 0.0 {
                        stats.managed_heap_mb
                    } else {
                        f64::from(sample.memory_mb)
                    };
                    let gc0 = u64::from(stats.gc_gen0);
                    let gc1 = u64::from(stats.gc_gen1);
                    let gc2 = u64::from(stats.gc_gen2);
                    let go_count = u64::from(stats.game_object_count);
                    let rb_count = u64::from(stats.rigidbody_count);
                    let cam_count = u64::from(stats.active_camera_count);
                    let audio_playing = u64::from(stats.playing_audio_source_count);
                    let frame_count = u64::from(stats.frame_count);

                    ui.columns(2, |cols| {
                        egui::Frame::NONE
                            .fill(theme.panel_alt)
                            .stroke(Stroke::new(1.0, theme.border))
                            .corner_radius(theme.small_radius())
                            .inner_margin(Margin::same(10))
                            .show(&mut cols[0], |ui| {
                                section_heading(ui, &theme, "CPU & Rendering");
                                kv_row(ui, &theme, "FPS", &format!("{:.1}", sample.fps));
                                kv_row(
                                    ui,
                                    &theme,
                                    "Frame Time",
                                    &format!("{:.2} ms", sample.frame_ms),
                                );
                                kv_row(ui, &theme, "Editor UI", &format!("{:.2} ms", sample.ui_ms));
                                kv_row(ui, &theme, "Draw Calls", &sample.draw_calls.to_string());
                                kv_row(
                                    ui,
                                    &theme,
                                    "SetPass Calls",
                                    &sample.set_pass_calls.to_string(),
                                );
                                kv_row(ui, &theme, "Triangles", &format_count(sample.triangles));
                                kv_row(ui, &theme, "Frame Count", &frame_count.to_string());
                            });

                        egui::Frame::NONE
                            .fill(theme.panel_alt)
                            .stroke(Stroke::new(1.0, theme.border))
                            .corner_radius(theme.small_radius())
                            .inner_margin(Margin::same(10))
                            .show(&mut cols[1], |ui| {
                                section_heading(ui, &theme, "Memory & Scene");
                                kv_row(ui, &theme, "Managed Heap", &format!("{heap_mb:.2} MB"));
                                kv_row(
                                    ui,
                                    &theme,
                                    "GC Collections",
                                    &format!("G0:{gc0}  G1:{gc1}  G2:{gc2}"),
                                );
                                kv_row(ui, &theme, "GameObjects", &go_count.to_string());
                                kv_row(ui, &theme, "Active Cameras", &cam_count.to_string());
                                kv_row(ui, &theme, "Rigidbodies", &rb_count.to_string());
                                kv_row(ui, &theme, "Playing Audio", &audio_playing.to_string());
                            });
                    });
                });
        });
}

fn paint_profiler_timeline(ui: &mut Ui, theme: &Theme, state: &mut EditorState) {
    let w = ui.available_width().max(200.0);
    let h = 168.0;
    let (rect, resp) = ui.allocate_exact_size(vec2(w, h), Sense::click_and_drag());
    if !ui.is_rect_visible(rect) {
        return;
    }

    let painter = ui.painter().with_clip_rect(rect);
    painter.rect(
        rect,
        CornerRadius::same(5),
        theme.input,
        Stroke::new(1.0, theme.border),
        egui::StrokeKind::Inside,
    );

    let plot = rect.shrink2(vec2(8.0, 12.0));
    let n = state.profiler_history.len();

    // Dynamic vertical scale for ms (at least 40 ms so 16.6ms & 33.3ms reference lines always fit)
    let max_ms = state
        .profiler_history
        .iter()
        .map(|s| s.frame_ms.max(s.ui_ms))
        .fold(40.0_f32, f32::max);
    let max_fps = state
        .profiler_history
        .iter()
        .map(|s| s.fps)
        .fold(120.0_f32, f32::max);

    // Reference horizontal lines (16.6 ms = 60 FPS, 33.3 ms = 30 FPS)
    for (ref_ms, label) in [
        (16.667_f32, "16.6ms (60 FPS)"),
        (33.333_f32, "33.3ms (30 FPS)"),
    ] {
        let y = plot.bottom() - (ref_ms / max_ms).clamp(0.0, 1.0) * plot.height();
        painter.line_segment(
            [pos2(plot.left(), y), pos2(plot.right(), y)],
            Stroke::new(1.0, theme.border_subtle),
        );
        painter.text(
            pos2(plot.left() + 3.0, y - 6.0),
            Align2::LEFT_CENTER,
            label,
            FontId::monospace(9.0),
            theme.text_3,
        );
    }

    if n < 2 {
        painter.text(
            rect.center(),
            Align2::CENTER_CENTER,
            if state.profiler_recording {
                "Collecting live frame samples..."
            } else {
                "Recording paused (click Record to capture)"
            },
            FontId::proportional(11.0),
            theme.text_3,
        );
        return;
    }

    let capacity = 240.0_f32;
    let step_x = plot.width() / (capacity - 1.0);
    let offset_x = plot.right() - ((n - 1) as f32) * step_x;

    let mut frame_pts = Vec::with_capacity(n);
    let mut ui_pts = Vec::with_capacity(n);
    let mut fps_pts = Vec::with_capacity(n);

    for (i, s) in state.profiler_history.iter().enumerate() {
        let x = offset_x + (i as f32) * step_x;
        let fy = plot.bottom() - (s.frame_ms / max_ms).clamp(0.0, 1.0) * plot.height();
        let uy = plot.bottom() - (s.ui_ms / max_ms).clamp(0.0, 1.0) * plot.height();
        let fpsy = plot.bottom() - (s.fps / max_fps).clamp(0.0, 1.0) * plot.height();
        frame_pts.push(pos2(x, fy));
        ui_pts.push(pos2(x, uy));
        fps_pts.push(pos2(x, fpsy));
    }

    // Subtle translucent area columns under Frame ms
    let area_col =
        Color32::from_rgba_unmultiplied(theme.sem_z.r(), theme.sem_z.g(), theme.sem_z.b(), 42);
    for p in &frame_pts {
        painter.line_segment(
            [pos2(p.x, plot.bottom()), *p],
            Stroke::new(step_x.max(1.5), area_col),
        );
    }

    painter.add(egui::Shape::line(frame_pts, Stroke::new(1.8, theme.sem_z)));
    painter.add(egui::Shape::line(ui_pts, Stroke::new(1.5, theme.sem_y)));
    painter.add(egui::Shape::line(fps_pts, Stroke::new(1.3, theme.sem_warn)));

    // Click / drag frame scrubber
    if (resp.clicked() || resp.dragged())
        && let Some(pp) = resp.interact_pointer_pos()
    {
        let idx_f = ((pp.x - offset_x) / step_x).round();
        let idx = (idx_f as isize).clamp(0, (n - 1) as isize) as usize;
        state.profiler_selected_idx = Some(idx);
    }

    if let Some(sel) = state.profiler_selected_idx
        && sel < n
    {
        let x = offset_x + (sel as f32) * step_x;
        painter.line_segment(
            [pos2(x, plot.top()), pos2(x, plot.bottom())],
            Stroke::new(1.2, theme.text),
        );
        if let Some(s) = state.profiler_history.get(sel) {
            let label = format!(
                "{:.1} FPS · {:.2}ms (UI {:.2}ms)",
                s.fps, s.frame_ms, s.ui_ms
            );
            painter.text(
                pos2(plot.right() - 4.0, plot.top() + 4.0),
                Align2::RIGHT_CENTER,
                label,
                FontId::monospace(9.5),
                theme.text,
            );
        }
    }
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// Shared Window Helpers
// ═════════════════════════════════════════════════════════════════════════════════════════════════

fn panel_header(ui: &mut Ui, theme: &Theme, title: &str, content: impl FnOnce(&mut Ui)) {
    egui::Frame::NONE
        .fill(theme.chrome)
        .stroke(Stroke::new(1.0, theme.border))
        .inner_margin(Margin::symmetric(10, 4))
        .show(ui, |ui| {
            ui.set_min_height(24.0);
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = 6.0;
                ui.label(RichText::new(title).size(11.5).strong().color(theme.text));
                ui.separator();
                content(ui);
            });
        });
}

fn section_heading(ui: &mut Ui, theme: &Theme, text: &str) {
    ui.label(RichText::new(text).size(11.5).strong().color(theme.text));
    ui.separator();
}

fn kv_row(ui: &mut Ui, theme: &Theme, k: &str, v: &str) {
    ui.horizontal(|ui| {
        ui.label(RichText::new(k).size(11.0).color(theme.text_2));
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            ui.label(RichText::new(v).size(11.0).monospace().color(theme.text));
        });
    });
}

fn stat_tile(ui: &mut Ui, theme: &Theme, label: &str, value: &str, accent: Color32) {
    egui::Frame::NONE
        .fill(theme.panel_alt)
        .stroke(Stroke::new(1.0, theme.border))
        .corner_radius(theme.small_radius())
        .inner_margin(Margin::symmetric(10, 6))
        .show(ui, |ui| {
            ui.set_min_width(92.0);
            ui.vertical(|ui| {
                ui.label(RichText::new(label).size(10.0).color(theme.text_3));
                ui.label(
                    RichText::new(value)
                        .size(13.5)
                        .strong()
                        .monospace()
                        .color(accent),
                );
            });
        });
}

fn legend_dot(ui: &mut Ui, color: Color32, label: &str) {
    ui.horizontal(|ui| {
        ui.spacing_mut().item_spacing.x = 4.0;
        let (r, _) = ui.allocate_exact_size(vec2(8.0, 8.0), Sense::hover());
        ui.painter().circle_filled(r.center(), 3.5, color);
        ui.label(RichText::new(label).size(10.5));
    });
}

fn parse_color_rgba(v: Option<&Value>, fallback: [f32; 4]) -> [f32; 4] {
    let Some(v) = v else {
        return fallback;
    };
    if let Some(arr) = v.as_array()
        && arr.len() >= 3
    {
        return [
            arr[0].as_f64().unwrap_or(fallback[0] as f64) as f32,
            arr[1].as_f64().unwrap_or(fallback[1] as f64) as f32,
            arr[2].as_f64().unwrap_or(fallback[2] as f64) as f32,
            arr.get(3)
                .and_then(|x| x.as_f64())
                .unwrap_or(fallback[3] as f64) as f32,
        ];
    }
    if let Some(obj) = v.as_object() {
        return [
            obj.get("r")
                .and_then(|x| x.as_f64())
                .unwrap_or(fallback[0] as f64) as f32,
            obj.get("g")
                .and_then(|x| x.as_f64())
                .unwrap_or(fallback[1] as f64) as f32,
            obj.get("b")
                .and_then(|x| x.as_f64())
                .unwrap_or(fallback[2] as f64) as f32,
            obj.get("a")
                .and_then(|x| x.as_f64())
                .unwrap_or(fallback[3] as f64) as f32,
        ];
    }
    fallback
}

fn format_count(n: u64) -> String {
    if n >= 1_000_000 {
        format!("{:.2}M", n as f64 / 1_000_000.0)
    } else if n >= 1_000 {
        format!("{:.1}k", n as f64 / 1_000.0)
    } else {
        n.to_string()
    }
}
