//! Built-in Unity 6000.0 Core Editor Windows backed by live engine state & direct binary FFI
//! (100% zero JSON strings, zero `McpCommand` / `EditMcpBridge` routing):
//! - Lighting (`RenderSettings`, `LightingSettings`, live GI Bake/Clear & Baked Lightmaps)
//! - Light Explorer (live `Light`, `ReflectionProbe`, `LightProbeGroup` & Static Emissive tables)
//! - Frame Debugger (live native Rust renderer pass/draw capture + interactive `1..N` draw stepper)
//! - Animation (Dopesheet + Curves `.anim` editor with live Scene View `SampleAnimation` preview)
//! - Animator (`.controller` layers, parameters, & pannable/zoomable state graph)
//! - Audio Mixer (live `.mixer` groups, dB faders, Mute/Solo/Bypass, Snapshots & native VU meters)
//! - Navigation (`Bake` / `Object` / `Areas` + live `NavMeshBuilder` bake/clear + Scene View overlay)
//! - Profiler (240-frame stacked CPU timeline + GPU/Render + Memory/GC + Scene breakdown)
//! - Physics Debugger & Occlusion Culling (re-exported from `physics_occlusion_windows`)

use crate::{
    bridge::{EditorBridge, EditorCameraPatch, NativeGuiCommand, NativeGuiRequest, RefreshFlags},
    state::EditorState,
    theme::Theme,
    widgets::{self, IconKind},
};
use egui::{
    Align2, Color32, CornerRadius, FontId, Id, Margin, Rect, RichText, Sense, Stroke, Ui, pos2,
    vec2,
};
use serde_json::{Value, json};
use std::time::Instant;
use unbound_runtime::frame_debugger;

pub use super::physics_occlusion_windows::{show_occlusion_culling, show_physics_debugger};

const STATIC_FLAG_NAVIGATION: u32 = 8;
const STATIC_FLAG_OFF_MESH_LINK: u32 = 32;

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// 1. Lighting Window
// ═════════════════════════════════════════════════════════════════════════════════════════════════

pub fn show_lighting(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    // Auto-fetch RenderSettings and LightingState once if not loaded yet
    let fetched_id = Id::NULL.with("lighting_initial_fetch");
    if state.render_settings_raw.is_null() || !state.lighting_state.loaded {
        let already = ui
            .ctx()
            .data_mut(|d| d.get_temp::<bool>(fetched_id).unwrap_or(false));
        if !already {
            ui.ctx().data_mut(|d| d.insert_temp(fetched_id, true));
            bridge.request_native(NativeGuiRequest::RenderSettings);
            bridge.request_native(NativeGuiRequest::LightingState);
        }
    }

    panel_header(ui, &theme, "Lighting", |ui| {
        for (idx, lbl) in [
            (0u8, "Scene"),
            (1u8, "Environment"),
            (2u8, "Baked Lightmaps"),
        ] {
            if widgets::toolbar_text_btn(
                ui,
                &theme,
                state.lighting_state.active_tab == idx,
                lbl,
                lbl,
            )
            .clicked()
            {
                state.lighting_state.active_tab = idx;
            }
        }
        if widgets::small_action(ui, &theme, widgets::IconKind::Refresh, "Refresh", false).clicked()
        {
            bridge.request_native(NativeGuiRequest::RenderSettings);
            bridge.request_native(NativeGuiRequest::LightingState);
        }
    });

    widgets::action_footer(ui, &theme, "lighting_actions", |ui| {
        if ui.button("Clear Baked Data").clicked() {
            bridge.send_command(
                NativeGuiCommand::LightingClear,
                "Clear Baked Lighting",
                RefreshFlags::NONE,
            );
            state.toast("Baked lighting cleared");
        }
        if ui
            .add(
                egui::Button::new(
                    RichText::new("Generate Lighting")
                        .strong()
                        .color(Color32::WHITE),
                )
                .fill(theme.sem_play)
                .corner_radius(theme.small_radius()),
            )
            .clicked()
        {
            state.status_bg_progress.active = true;
            state.status_bg_progress.determinate = false;
            state.status_bg_progress.fraction = 0.5;
            state.status_bg_progress.task_label = "Baking Lighting (GI)".into();
            state.status_bg_progress.detail_label = "Running Lightmapping.Bake()...".into();
            bridge.send_command(
                NativeGuiCommand::LightingBake,
                "Generate Lighting",
                RefreshFlags::NONE,
            );
        }
    });
    egui::ScrollArea::vertical()
        .id_salt("lighting_scroll")
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(10))
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 6.0;
                    match state.lighting_state.active_tab {
                        0 => show_lighting_scene_tab(ui, &theme, state, bridge),
                        1 => show_lighting_environment_tab(ui, &theme, state, bridge),
                        _ => show_lighting_baked_maps_tab(ui, &theme, state),
                    }
                });
        });
}

fn show_lighting_scene_tab(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
    ui.set_max_width(ui.available_width().min(720.));
    section_heading(ui, theme, "Global Illumination");

    let mut baked_gi = state.lighting_state.baked_gi;
    widgets::property_row(ui, theme, "Baked Global Illumination", false, |ui| {
        if ui.checkbox(&mut baked_gi, "").changed() {
            state.lighting_state.baked_gi = baked_gi;
            bridge.send_command(
                NativeGuiCommand::LightingSettingsSet {
                    baked_gi: Some(baked_gi),
                    realtime_gi: None,
                    lightmaps_mode: None,
                    lightmap_max_size: None,
                    lightmap_resolution: None,
                    max_bounces: None,
                    ambient_occlusion: None,
                },
                "Toggle Baked GI",
                RefreshFlags::NONE,
            );
        }
    });

    let mut realtime_gi = state.lighting_state.realtime_gi;
    widgets::property_row(ui, theme, "Realtime Global Illumination", false, |ui| {
        if ui.checkbox(&mut realtime_gi, "").changed() {
            state.lighting_state.realtime_gi = realtime_gi;
            bridge.send_command(
                NativeGuiCommand::LightingSettingsSet {
                    baked_gi: None,
                    realtime_gi: Some(realtime_gi),
                    lightmaps_mode: None,
                    lightmap_max_size: None,
                    lightmap_resolution: None,
                    max_bounces: None,
                    ambient_occlusion: None,
                },
                "Toggle Realtime GI",
                RefreshFlags::NONE,
            );
        }
    });

    ui.add_space(4.0);
    section_heading(ui, theme, "Lightmapping Settings");

    let cur_mode = state.lighting_state.lightmaps_mode.clone();
    widgets::property_row(ui, theme, "Directional Mode", false, |ui| {
        egui::ComboBox::from_id_salt("lighting_dir_mode")
            .selected_text(&cur_mode)
            .width(ui.available_width().max(130.0))
            .show_ui(ui, |ui| {
                for mode in ["NonDirectional", "CombinedDirectional"] {
                    if ui.selectable_label(cur_mode == mode, mode).clicked() {
                        state.lighting_state.lightmaps_mode = mode.into();
                        bridge.send_command(
                            NativeGuiCommand::LightingSettingsSet {
                                baked_gi: None,
                                realtime_gi: None,
                                lightmaps_mode: Some(mode.into()),
                                lightmap_max_size: None,
                                lightmap_resolution: None,
                                max_bounces: None,
                                ambient_occlusion: None,
                            },
                            "Set Directional Mode",
                            RefreshFlags::NONE,
                        );
                    }
                }
            });
    });

    let mut lm_res = state.lighting_state.lightmap_resolution;
    widgets::property_row(ui, theme, "Lightmap Resolution", false, |ui| {
        if ui
            .add(
                egui::DragValue::new(&mut lm_res)
                    .range(0.5..=200.0)
                    .speed(0.5)
                    .suffix(" texels/u")
                    .max_decimals(1),
            )
            .changed()
        {
            state.lighting_state.lightmap_resolution = lm_res;
            bridge.send_command(
                NativeGuiCommand::LightingSettingsSet {
                    baked_gi: None,
                    realtime_gi: None,
                    lightmaps_mode: None,
                    lightmap_max_size: None,
                    lightmap_resolution: Some(lm_res),
                    max_bounces: None,
                    ambient_occlusion: None,
                },
                "Set Lightmap Resolution",
                RefreshFlags::NONE,
            );
        }
    });

    let cur_max = state.lighting_state.lightmap_max_size;
    widgets::property_row(ui, theme, "Max Lightmap Size", false, |ui| {
        egui::ComboBox::from_id_salt("lighting_max_size")
            .selected_text(format!("{cur_max}"))
            .width(ui.available_width().max(110.0))
            .show_ui(ui, |ui| {
                for sz in [128, 256, 512, 1024, 2048, 4096] {
                    if ui
                        .selectable_label(cur_max == sz, format!("{sz}"))
                        .clicked()
                    {
                        state.lighting_state.lightmap_max_size = sz;
                        bridge.send_command(
                            NativeGuiCommand::LightingSettingsSet {
                                baked_gi: None,
                                realtime_gi: None,
                                lightmaps_mode: None,
                                lightmap_max_size: Some(sz),
                                lightmap_resolution: None,
                                max_bounces: None,
                                ambient_occlusion: None,
                            },
                            "Set Max Lightmap Size",
                            RefreshFlags::NONE,
                        );
                    }
                }
            });
    });

    let mut bounces = state.lighting_state.max_bounces.clamp(1, 8);
    widgets::property_row(ui, theme, "Max Bounces", false, |ui| {
        if ui.add(egui::Slider::new(&mut bounces, 1..=8)).changed() {
            state.lighting_state.max_bounces = bounces;
            bridge.send_command(
                NativeGuiCommand::LightingSettingsSet {
                    baked_gi: None,
                    realtime_gi: None,
                    lightmaps_mode: None,
                    lightmap_max_size: None,
                    lightmap_resolution: None,
                    max_bounces: Some(bounces),
                    ambient_occlusion: None,
                },
                "Set Max Bounces",
                RefreshFlags::NONE,
            );
        }
    });

    let mut ao = state.lighting_state.ambient_occlusion;
    widgets::property_row(ui, theme, "Ambient Occlusion", false, |ui| {
        if ui.checkbox(&mut ao, "").changed() {
            state.lighting_state.ambient_occlusion = ao;
            bridge.send_command(
                NativeGuiCommand::LightingSettingsSet {
                    baked_gi: None,
                    realtime_gi: None,
                    lightmaps_mode: None,
                    lightmap_max_size: None,
                    lightmap_resolution: None,
                    max_bounces: None,
                    ambient_occlusion: Some(ao),
                },
                "Toggle Ambient Occlusion",
                RefreshFlags::NONE,
            );
        }
    });

    ui.add_space(4.0);
    kv_row(
        ui,
        theme,
        "Active Lightmaps",
        &state.lighting_state.lightmap_count.to_string(),
    );
    kv_row(
        ui,
        theme,
        "Light Probes",
        &state.lighting_state.light_probe_count.to_string(),
    );
}

fn show_lighting_environment_tab(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
    let rs = state.render_settings_raw.clone();

    ui.set_max_width(ui.available_width().min(720.));
    section_heading(ui, theme, "Environment");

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

    widgets::property_row(ui, theme, "Skybox Material", false, |ui| {
        egui::ComboBox::from_id_salt("lighting_skybox_combo")
            .selected_text(cur_sky_name)
            .width(ui.available_width().max(120.0))
            .show_ui(ui, |ui| {
                if ui
                    .selectable_label(cur_sky_path.is_empty(), "None")
                    .clicked()
                {
                    apply_render_settings(state, bridge, json!({ "skybox": Value::Null }));
                }
                for mat in &mat_assets {
                    let label = mat.rsplit('/').next().unwrap_or(mat);
                    if ui
                        .selectable_label(cur_sky_path == mat, label)
                        .on_hover_text(mat)
                        .clicked()
                    {
                        apply_render_settings(state, bridge, json!({ "skybox": mat }));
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

    widgets::property_row(ui, theme, "Sun Source", false, |ui| {
        egui::ComboBox::from_id_salt("lighting_sun_combo")
            .selected_text(cur_sun_name)
            .width(ui.available_width().max(120.0))
            .show_ui(ui, |ui| {
                if ui.selectable_label(cur_sun_id.is_empty(), "None").clicked() {
                    apply_render_settings(state, bridge, json!({ "sun": Value::Null }));
                }
                for (comp_id, go_name) in &scene_lights {
                    if ui
                        .selectable_label(cur_sun_id == comp_id, go_name)
                        .clicked()
                    {
                        apply_render_settings(state, bridge, json!({ "sun": comp_id }));
                    }
                }
            });
    });

    let mut sub_shadow =
        parse_color_rgba(rs.get("subtractiveShadowColor"), [0.42, 0.48, 0.63, 1.0]);
    widgets::property_row(ui, theme, "Realtime Shadow Color", false, |ui| {
        if ui
            .color_edit_button_rgba_unmultiplied(&mut sub_shadow)
            .changed()
        {
            apply_render_settings(
                state,
                bridge,
                json!({ "subtractiveShadowColor": sub_shadow }),
            );
        }
    });

    ui.add_space(6.0);
    section_heading(ui, theme, "Environment Lighting");

    let ambient_mode = rs
        .get("ambientMode")
        .and_then(|v| v.as_str())
        .unwrap_or("Skybox");
    widgets::property_row(ui, theme, "Source", false, |ui| {
        egui::ComboBox::from_id_salt("lighting_ambient_mode")
            .selected_text(ambient_mode)
            .width(ui.available_width().max(120.0))
            .show_ui(ui, |ui| {
                for mode in ["Skybox", "Trilight", "Flat", "Custom"] {
                    if ui.selectable_label(ambient_mode == mode, mode).clicked() {
                        apply_render_settings(state, bridge, json!({ "ambientMode": mode }));
                    }
                }
            });
    });

    let mut ambient_intensity = rs
        .get("ambientIntensity")
        .and_then(|v| v.as_f64())
        .unwrap_or(1.0) as f32;
    widgets::property_row(ui, theme, "Intensity Multiplier", false, |ui| {
        if ui
            .add(egui::Slider::new(&mut ambient_intensity, 0.0..=8.0).max_decimals(2))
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
        let mut sky = parse_color_rgba(rs.get("ambientSkyColor"), [0.21, 0.23, 0.26, 1.0]);
        widgets::property_row(ui, theme, "Sky Color", false, |ui| {
            if ui.color_edit_button_rgba_unmultiplied(&mut sky).changed() {
                apply_render_settings(state, bridge, json!({ "ambientSkyColor": sky }));
            }
        });
        let mut eq = parse_color_rgba(rs.get("ambientEquatorColor"), [0.11, 0.125, 0.133, 1.0]);
        widgets::property_row(ui, theme, "Equator Color", false, |ui| {
            if ui.color_edit_button_rgba_unmultiplied(&mut eq).changed() {
                apply_render_settings(state, bridge, json!({ "ambientEquatorColor": eq }));
            }
        });
        let mut gnd = parse_color_rgba(rs.get("ambientGroundColor"), [0.047, 0.043, 0.035, 1.0]);
        widgets::property_row(ui, theme, "Ground Color", false, |ui| {
            if ui.color_edit_button_rgba_unmultiplied(&mut gnd).changed() {
                apply_render_settings(state, bridge, json!({ "ambientGroundColor": gnd }));
            }
        });
    } else {
        let mut amb = parse_color_rgba(rs.get("ambientLight"), [0.21, 0.23, 0.26, 1.0]);
        widgets::property_row(ui, theme, "Ambient Color", false, |ui| {
            if ui.color_edit_button_rgba_unmultiplied(&mut amb).changed() {
                apply_render_settings(state, bridge, json!({ "ambientLight": amb }));
            }
        });
    }

    ui.add_space(4.0);
    section_heading(ui, theme, "Environment Reflections");

    let mut refl_intensity = rs
        .get("reflectionIntensity")
        .and_then(|v| v.as_f64())
        .unwrap_or(1.0) as f32;
    widgets::property_row(ui, theme, "Intensity Multiplier", false, |ui| {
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
    widgets::property_row(ui, theme, "Bounces", false, |ui| {
        if ui
            .add(egui::Slider::new(&mut refl_bounces, 1..=5))
            .changed()
        {
            apply_render_settings(state, bridge, json!({ "reflectionBounces": refl_bounces }));
        }
    });

    // ── Other Settings (Fog) ──────────────────────────────────────────────────
    ui.add_space(6.0);
    section_heading(ui, theme, "Other Settings (Fog)");

    let mut fog_enabled = rs.get("fog").and_then(|v| v.as_bool()).unwrap_or(false);
    widgets::property_row(ui, theme, "Fog", false, |ui| {
        if ui.checkbox(&mut fog_enabled, "").changed() {
            apply_render_settings(state, bridge, json!({ "fog": fog_enabled }));
        }
    });

    ui.add_enabled_ui(fog_enabled, |ui| {
        let mut fog_color = parse_color_rgba(rs.get("fogColor"), [0.5, 0.5, 0.5, 1.0]);
        widgets::property_row(ui, theme, "Fog Color", false, |ui| {
            if ui
                .color_edit_button_rgba_unmultiplied(&mut fog_color)
                .changed()
            {
                apply_render_settings(state, bridge, json!({ "fogColor": fog_color }));
            }
        });

        let fog_mode = rs
            .get("fogMode")
            .and_then(|v| v.as_str())
            .unwrap_or("ExponentialSquared");
        widgets::property_row(ui, theme, "Fog Mode", false, |ui| {
            egui::ComboBox::from_id_salt("lighting_fog_mode")
                .selected_text(fog_mode)
                .width(ui.available_width().max(120.0))
                .show_ui(ui, |ui| {
                    for mode in ["Linear", "Exponential", "ExponentialSquared"] {
                        if ui.selectable_label(fog_mode == mode, mode).clicked() {
                            apply_render_settings(state, bridge, json!({ "fogMode": mode }));
                        }
                    }
                });
        });

        if fog_mode.eq_ignore_ascii_case("Linear") {
            let mut fog_start = rs
                .get("fogStartDistance")
                .and_then(|v| v.as_f64())
                .unwrap_or(0.0) as f32;
            widgets::property_row(ui, theme, "Start", false, |ui| {
                if ui
                    .add(
                        egui::DragValue::new(&mut fog_start)
                            .speed(1.0)
                            .max_decimals(1),
                    )
                    .changed()
                {
                    apply_render_settings(state, bridge, json!({ "fogStartDistance": fog_start }));
                }
            });

            let mut fog_end = rs
                .get("fogEndDistance")
                .and_then(|v| v.as_f64())
                .unwrap_or(300.0) as f32;
            widgets::property_row(ui, theme, "End", false, |ui| {
                if ui
                    .add(
                        egui::DragValue::new(&mut fog_end)
                            .speed(1.0)
                            .max_decimals(1),
                    )
                    .changed()
                {
                    apply_render_settings(state, bridge, json!({ "fogEndDistance": fog_end }));
                }
            });
        } else {
            let mut fog_density = rs
                .get("fogDensity")
                .and_then(|v| v.as_f64())
                .unwrap_or(0.01) as f32;
            widgets::property_row(ui, theme, "Density", false, |ui| {
                if ui
                    .add(
                        egui::DragValue::new(&mut fog_density)
                            .range(0.0..=1.0)
                            .speed(0.001)
                            .max_decimals(4),
                    )
                    .changed()
                {
                    apply_render_settings(state, bridge, json!({ "fogDensity": fog_density }));
                }
            });
        }
    });
}

fn show_lighting_baked_maps_tab(ui: &mut Ui, theme: &Theme, state: &EditorState) {
    section_heading(ui, theme, "Baked Lightmaps & Probes");
    kv_row(
        ui,
        theme,
        "Lightmap Count",
        &state.lighting_state.lightmap_count.to_string(),
    );
    kv_row(
        ui,
        theme,
        "Light Probes",
        &state.lighting_state.light_probe_count.to_string(),
    );
    ui.add_space(6.0);

    if state.lighting_state.lightmaps.is_empty() {
        ui.label(
            RichText::new(
                "No baked lightmaps in active scenes. Click Generate Lighting in the Scene tab.",
            )
            .size(11.0)
            .color(theme.text_3),
        );
    } else {
        for lm in &state.lighting_state.lightmaps {
            egui::Frame::NONE
                .fill(theme.panel_alt)
                .stroke(Stroke::new(1., theme.border))
                .inner_margin(Margin::same(10))
                .corner_radius(3)
                .show(ui, |ui| {
                    ui.set_width(ui.available_width());
                    ui.horizontal_wrapped(|ui| {
                        widgets::icon_widget(ui, 20., IconKind::Texture, theme.sem_prefab);
                        ui.label(crate::theme::heading(&format!("Lightmap {}", lm.index)));
                        ui.monospace(format!("{} × {}", lm.width, lm.height));
                    });
                    ui.horizontal_wrapped(|ui| {
                        for (title, available) in [
                            ("Color", lm.has_color),
                            ("Directional", lm.has_dir),
                            ("Shadow mask", lm.has_shadow_mask),
                        ] {
                            let ink = if available {
                                theme.sem_ok
                            } else {
                                theme.text_3
                            };
                            ui.horizontal(|ui| {
                                widgets::icon_widget(
                                    ui,
                                    13.,
                                    if available {
                                        IconKind::Check
                                    } else {
                                        IconKind::Close
                                    },
                                    ink,
                                );
                                ui.label(RichText::new(title).size(12.).color(ink));
                            });
                        }
                    });
                });
        }
    }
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
    let fetch_id = Id::NULL.with("light_explorer_fetched");

    if !state.light_explorer.loaded {
        let already = ui
            .ctx()
            .data_mut(|d| d.get_temp::<bool>(fetch_id).unwrap_or(false));
        if !already {
            ui.ctx().data_mut(|d| d.insert_temp(fetch_id, true));
            bridge.request_native(NativeGuiRequest::LightExplorerState);
        }
    }

    let mut tab_idx: usize = ui.ctx().data_mut(|d| d.get_temp(filter_id).unwrap_or(0));
    let mut search: String = ui
        .ctx()
        .data_mut(|d| d.get_temp(search_id).unwrap_or_default());

    let light_count = state.light_explorer.lights.len();
    let rp_count = state.light_explorer.reflection_probes.len();
    let lp_count = state.light_explorer.light_probes.len();
    let em_count = state.light_explorer.emissives.len();

    panel_header(ui, &theme, "Light Explorer", |ui| {
        for (i, lbl) in [
            (0, format!("Lights ({light_count})")),
            (1, format!("Reflection Probes ({rp_count})")),
            (2, format!("Light Probes ({lp_count})")),
            (3, format!("Static Emissives ({em_count})")),
        ] {
            if widgets::toolbar_text_btn(ui, &theme, tab_idx == i, &lbl, &lbl).clicked() {
                tab_idx = i;
            }
        }
        ui.separator();
        ui.allocate_ui(vec2(140.0, 22.0), |ui| {
            widgets::search_field(ui, &theme, &mut search, "Filter...");
        });
        ui.horizontal_wrapped(|ui| {
            if widgets::small_action(ui, &theme, widgets::IconKind::Refresh, "Refresh", false)
                .clicked()
            {
                bridge.request_native(NativeGuiRequest::LightExplorerState);
            }
        });
    });

    let needle = search.trim();

    if tab_idx == 0
        && ui.available_width() >= 1220.
        && let Some(light) = state.light_explorer.lights.iter().find(|l| {
            Some(l.go_id.as_str()) == state.active_selection_id.as_deref()
                && (contains_name(&l.go_name, needle) || contains_name(&l.go_path, needle))
        })
    {
        egui::Panel::right(ui.scope_id().with("active_light"))
            .exact_size(328.)
            .resizable(false)
            .frame(
                egui::Frame::NONE
                    .fill(theme.panel_alt)
                    .inner_margin(Margin::same(10)),
            )
            .show(ui, |ui| {
                egui::ScrollArea::vertical()
                    .id_salt("light_summary")
                    .show(ui, |ui| {
                        section_heading(ui, &theme, &light.go_name);
                        ui.label(&light.go_path);
                        ui.add_space(8.);
                        viewport_preview(
                            ui,
                            &theme,
                            state.scene_viewport_texture_id,
                            state.scene_viewport_texture_size,
                            "Scene viewport preview",
                        );
                        section_heading(ui, &theme, "Light");
                        kv_row(ui, &theme, "Type", &light.light_type);
                        kv_row(ui, &theme, "Mode", &light.light_mode);
                        kv_row(ui, &theme, "Intensity", &light.intensity.to_string());
                        if light.light_type != "Directional" {
                            kv_row(ui, &theme, "Range", &light.range.to_string());
                        }
                        kv_row(ui, &theme, "Shadows", &light.shadows);
                        kv_row(ui, &theme, "Layer", &light.layer.to_string());
                        kv_row(
                            ui,
                            &theme,
                            "Static",
                            if light.is_static { "Yes" } else { "No" },
                        );
                    });
            });
    }
    egui::ScrollArea::both()
        .id_salt("light_explorer_table")
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(8))
                .show(ui, |ui| match tab_idx {
                    0 => show_light_explorer_lights(ui, &theme, state, bridge, needle),
                    1 => show_light_explorer_refl_probes(ui, &theme, state, bridge, needle),
                    2 => show_light_explorer_light_probes(ui, &theme, state, bridge, needle),
                    _ => show_light_explorer_emissives(ui, &theme, state, bridge, needle),
                });
        });

    ui.ctx().data_mut(|d| {
        d.insert_temp(filter_id, tab_idx);
        d.insert_temp(search_id, search);
    });
}

fn contains_name(text: &str, needle: &str) -> bool {
    needle.is_empty()
        || text
            .as_bytes()
            .windows(needle.len())
            .any(|w| w.eq_ignore_ascii_case(needle.as_bytes()))
}

fn show_light_explorer_lights(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
    needle: &str,
) {
    let mut matching = state
        .light_explorer
        .lights
        .iter_mut()
        .filter(|r| contains_name(&r.go_name, needle) || contains_name(&r.go_path, needle))
        .peekable();
    if matching.peek().is_none() {
        ui.label(
            RichText::new("No Light components found in open scenes.")
                .size(11.5)
                .color(theme.text_3),
        );
        return;
    }

    let spacing = ((ui.available_width() - 760.) / 9.).clamp(12., 48.);
    egui::Grid::new("light_explorer_lights_grid")
        .num_columns(9)
        .striped(true)
        .spacing([spacing, 8.0])
        .min_col_width(34.0)
        .show(ui, |ui| {
            for hdr in [
                "On",
                "Name",
                "Type",
                "Mode",
                "Color",
                "Intensity",
                "Range",
                "Shadows",
                "Actions",
            ] {
                ui.label(crate::theme::heading(hdr).size(12.).color(theme.text_3));
            }
            ui.end_row();

            for row in matching {
                if ui.checkbox(&mut row.enabled, "").changed() {
                    bridge.send_command(
                        NativeGuiCommand::ComponentSetEnabled {
                            id: row.comp_id.clone(),
                            enabled: row.enabled,
                        },
                        format!("Toggle {}", row.go_name),
                        RefreshFlags::HIERARCHY_AND_INSPECTOR,
                    );
                }

                let is_sel = state.active_selection_id.as_deref() == Some(&row.go_id);
                ui.horizontal(|ui| {
                    widgets::icon_widget(
                        ui,
                        13.0,
                        IconKind::Light,
                        if row.active && row.enabled {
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

                egui::ComboBox::from_id_salt(("le_type", &row.comp_id))
                    .selected_text(&row.light_type)
                    .width(86.0)
                    .show_ui(ui, |ui| {
                        for (val, name) in [(1, "Directional"), (2, "Point"), (0, "Spot")] {
                            if ui.selectable_label(row.light_type == name, name).clicked() {
                                row.light_type = name.into();
                                bridge.send_command(
                                    NativeGuiCommand::PropertySet {
                                        target_id: row.comp_id.clone(),
                                        property_path: "m_Type".into(),
                                        value: json!(val),
                                        undo_group_name: Some("Change Light Type".into()),
                                    },
                                    "Change Light Type",
                                    RefreshFlags::INSPECTOR,
                                );
                            }
                        }
                    });

                egui::ComboBox::from_id_salt(("le_mode", &row.comp_id))
                    .selected_text(&row.light_mode)
                    .width(74.0)
                    .show_ui(ui, |ui| {
                        for (val, name) in [(4, "Realtime"), (1, "Mixed"), (2, "Baked")] {
                            if ui.selectable_label(row.light_mode == name, name).clicked() {
                                row.light_mode = name.into();
                                bridge.send_command(
                                    NativeGuiCommand::PropertySet {
                                        target_id: row.comp_id.clone(),
                                        property_path: "m_Lightmapping".into(),
                                        value: json!(val),
                                        undo_group_name: Some("Change Light Mode".into()),
                                    },
                                    "Change Light Mode",
                                    RefreshFlags::INSPECTOR,
                                );
                            }
                        }
                    });

                let col_resp = ui.color_edit_button_rgba_unmultiplied(&mut row.color);
                if col_resp.changed() {
                    bridge.coalesce_command(
                        format!("le_col::{}", row.comp_id),
                        NativeGuiCommand::PropertySet {
                            target_id: row.comp_id.clone(),
                            property_path: "m_Color".into(),
                            value: json!({
                                "r": row.color[0],
                                "g": row.color[1],
                                "b": row.color[2],
                                "a": row.color[3],
                            }),
                            undo_group_name: None,
                        },
                        "Edit Light Color",
                        RefreshFlags::INSPECTOR,
                    );
                }

                let int_resp = ui.add(
                    egui::DragValue::new(&mut row.intensity)
                        .range(0.0..=100.0)
                        .speed(0.05)
                        .max_decimals(2),
                );
                if int_resp.drag_started() {
                    bridge.send_command(
                        NativeGuiCommand::UndoBeginGroup {
                            name: "Edit Light Intensity".into(),
                        },
                        "Begin Light Intensity",
                        RefreshFlags::NONE,
                    );
                }
                if int_resp.changed() {
                    let single_edit = !int_resp.dragged();
                    bridge.coalesce_command(
                        format!("le_int::{}", row.comp_id),
                        NativeGuiCommand::PropertySet {
                            target_id: row.comp_id.clone(),
                            property_path: "m_Intensity".into(),
                            value: json!(row.intensity),
                            undo_group_name: single_edit
                                .then(|| "Edit Light Intensity".to_string()),
                        },
                        "Edit Light Intensity",
                        RefreshFlags::INSPECTOR,
                    );
                }
                if int_resp.drag_stopped() {
                    bridge.send_command(
                        NativeGuiCommand::UndoEndGroup { collapse: true },
                        "End Light Intensity",
                        RefreshFlags::INSPECTOR,
                    );
                }

                if row.light_type == "Directional" {
                    ui.label(RichText::new("-").color(theme.text_3));
                } else {
                    let rng_resp = ui.add(
                        egui::DragValue::new(&mut row.range)
                            .range(0.01..=5000.0)
                            .speed(0.1)
                            .max_decimals(1),
                    );
                    if rng_resp.drag_started() {
                        bridge.send_command(
                            NativeGuiCommand::UndoBeginGroup {
                                name: "Edit Light Range".into(),
                            },
                            "Begin Light Range",
                            RefreshFlags::NONE,
                        );
                    }
                    if rng_resp.changed() {
                        let single_edit = !rng_resp.dragged();
                        bridge.coalesce_command(
                            format!("le_rng::{}", row.comp_id),
                            NativeGuiCommand::PropertySet {
                                target_id: row.comp_id.clone(),
                                property_path: "m_Range".into(),
                                value: json!(row.range),
                                undo_group_name: single_edit
                                    .then(|| "Edit Light Range".to_string()),
                            },
                            "Edit Light Range",
                            RefreshFlags::INSPECTOR,
                        );
                    }
                    if rng_resp.drag_stopped() {
                        bridge.send_command(
                            NativeGuiCommand::UndoEndGroup { collapse: true },
                            "End Light Range",
                            RefreshFlags::INSPECTOR,
                        );
                    }
                }

                egui::ComboBox::from_id_salt(("le_shd", &row.comp_id))
                    .selected_text(&row.shadows)
                    .width(66.0)
                    .show_ui(ui, |ui| {
                        for (val, name) in [(0, "None"), (1, "Hard"), (2, "Soft")] {
                            if ui.selectable_label(row.shadows == name, name).clicked() {
                                row.shadows = name.into();
                                bridge.send_command(
                                    NativeGuiCommand::PropertySet {
                                        target_id: row.comp_id.clone(),
                                        property_path: "m_Shadows.m_Type".into(),
                                        value: json!(val),
                                        undo_group_name: Some("Change Light Shadows".into()),
                                    },
                                    "Change Light Shadows",
                                    RefreshFlags::INSPECTOR,
                                );
                            }
                        }
                    });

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

fn show_light_explorer_refl_probes(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
    needle: &str,
) {
    let probes = &mut state.light_explorer.reflection_probes;
    if !probes.iter().any(|r| contains_name(&r.go_name, needle)) {
        ui.label(
            RichText::new("No ReflectionProbe components found in open scenes.")
                .size(11.5)
                .color(theme.text_3),
        );
        return;
    }
    egui::Grid::new("le_rp_grid")
        .num_columns(6)
        .striped(true)
        .spacing([12.0, 4.0])
        .show(ui, |ui| {
            for hdr in ["On", "Name", "Mode", "Resolution", "Intensity", "Actions"] {
                ui.label(crate::theme::heading(hdr).size(12.).color(theme.text_3));
            }
            ui.end_row();
            for row in probes.iter_mut() {
                if !contains_name(&row.go_name, needle) {
                    continue;
                }
                if ui.checkbox(&mut row.enabled, "").changed() {
                    bridge.send_command(
                        NativeGuiCommand::ComponentSetEnabled {
                            id: row.comp_id.clone(),
                            enabled: row.enabled,
                        },
                        format!("Toggle {}", row.go_name),
                        RefreshFlags::HIERARCHY_AND_INSPECTOR,
                    );
                    bridge.request_native(NativeGuiRequest::LightExplorerState);
                }
                let is_sel = state.active_selection_id.as_deref() == Some(&row.go_id);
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
                ui.label(&row.mode);
                ui.label(format!("{}", row.resolution));
                ui.label(format!("{:.2}", row.intensity));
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

fn show_light_explorer_light_probes(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
    needle: &str,
) {
    let groups = &mut state.light_explorer.light_probes;
    if !groups.iter().any(|r| contains_name(&r.go_name, needle)) {
        ui.label(
            RichText::new("No LightProbeGroup components found in open scenes.")
                .size(11.5)
                .color(theme.text_3),
        );
        return;
    }
    egui::Grid::new("le_lp_grid")
        .num_columns(4)
        .striped(true)
        .spacing([12.0, 4.0])
        .show(ui, |ui| {
            for hdr in ["On", "Name", "Probes", "Actions"] {
                ui.label(crate::theme::heading(hdr).size(12.).color(theme.text_3));
            }
            ui.end_row();
            for row in groups.iter_mut() {
                if !contains_name(&row.go_name, needle) {
                    continue;
                }
                if ui.checkbox(&mut row.enabled, "").changed() {
                    bridge.send_command(
                        NativeGuiCommand::ComponentSetEnabled {
                            id: row.comp_id.clone(),
                            enabled: row.enabled,
                        },
                        format!("Toggle {}", row.go_name),
                        RefreshFlags::HIERARCHY_AND_INSPECTOR,
                    );
                    bridge.request_native(NativeGuiRequest::LightExplorerState);
                }
                if ui
                    .selectable_label(
                        state.active_selection_id.as_deref() == Some(&row.go_id),
                        &row.go_name,
                    )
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
                ui.label(row.probe_count.to_string());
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

fn show_light_explorer_emissives(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
    needle: &str,
) {
    let mut filtered = state
        .light_explorer
        .emissives
        .iter()
        .filter(|r| contains_name(&r.go_name, needle))
        .peekable();
    if filtered.peek().is_none() {
        ui.label(
            RichText::new("No Static Emissive MeshRenderers found in open scenes.")
                .size(11.5)
                .color(theme.text_3),
        );
        return;
    }
    egui::Grid::new("le_em_grid")
        .num_columns(4)
        .striped(true)
        .spacing([12.0, 4.0])
        .show(ui, |ui| {
            for hdr in ["GameObject", "Material", "Emission", "Actions"] {
                ui.label(crate::theme::heading(hdr).size(12.).color(theme.text_3));
            }
            ui.end_row();
            for row in filtered {
                if ui
                    .selectable_label(
                        state.active_selection_id.as_deref() == Some(&row.go_id),
                        &row.go_name,
                    )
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
                ui.label(&row.material_name);
                let col = Color32::from_rgb(
                    (row.emission_color[0].clamp(0.0, 1.0) * 255.0) as u8,
                    (row.emission_color[1].clamp(0.0, 1.0) * 255.0) as u8,
                    (row.emission_color[2].clamp(0.0, 1.0) * 255.0) as u8,
                );
                let (r, _) = ui.allocate_exact_size(vec2(26.0, 12.0), Sense::hover());
                ui.painter().rect_filled(r, CornerRadius::same(2), col);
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

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// 3. Frame Debugger Window
// ═════════════════════════════════════════════════════════════════════════════════════════════════

fn viewport_preview(
    ui: &mut Ui,
    theme: &Theme,
    texture: Option<egui::TextureId>,
    (width, height): (u32, u32),
    caption: &str,
) {
    let Some(texture) = texture else { return };
    if width == 0 || height == 0 {
        return;
    }
    let aspect = width as f32 / height as f32;
    let w = ui.available_width().min(320. * aspect);
    section_heading(ui, theme, caption);
    ui.image((texture, vec2(w, w / aspect)));
    ui.add_space(6.);
}

pub fn show_frame_debugger(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();
    let total_draws = state
        .frame_debugger_snapshot
        .as_ref()
        .map(|s| s.total_draws)
        .unwrap_or(0);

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
            "Enable or disable live native renderer Frame Debugger capture",
        )
        .clicked()
        {
            state.frame_debugger_enabled = !state.frame_debugger_enabled;
            frame_debugger::set_enabled(state.frame_debugger_enabled);
            if !state.frame_debugger_enabled {
                state.frame_debugger_step_limit = 0;
                frame_debugger::set_step_limit(0);
            } else {
                bridge.request_native(NativeGuiRequest::RuntimeStats);
            }
        }

        ui.separator();
        for (mode, label) in [(0u8, "Auto"), (1u8, "Scene"), (2u8, "Game")] {
            if widgets::toolbar_text_btn(
                ui,
                &theme,
                state.frame_debugger_target_mode == mode,
                label,
                "Target viewport for Frame Debugger draw-step slicing",
            )
            .clicked()
            {
                state.frame_debugger_target_mode = mode;
                frame_debugger::set_target_mode(mode);
            }
        }

        if state.frame_debugger_enabled && total_draws > 0 {
            ui.separator();
            let cur_step = if state.frame_debugger_step_limit == 0 {
                total_draws
            } else {
                state.frame_debugger_step_limit.clamp(1, total_draws)
            };
            if ui
                .small_button("<")
                .on_hover_text("Previous draw call")
                .clicked()
            {
                let next = cur_step.saturating_sub(1).max(1);
                state.frame_debugger_step_limit = next;
                state.frame_debugger_selected_event = Some(next);
                frame_debugger::set_step_limit(next);
            }
            let mut slider_val = cur_step;
            if ui
                .add(
                    egui::Slider::new(&mut slider_val, 1..=total_draws)
                        .show_value(false)
                        .clamping(egui::SliderClamping::Always),
                )
                .changed()
            {
                state.frame_debugger_step_limit = if slider_val >= total_draws {
                    0
                } else {
                    slider_val
                };
                state.frame_debugger_selected_event = Some(slider_val);
                frame_debugger::set_step_limit(state.frame_debugger_step_limit);
            }
            if ui
                .small_button(">")
                .on_hover_text("Next draw call")
                .clicked()
            {
                let next = (cur_step + 1).min(total_draws);
                state.frame_debugger_step_limit = if next >= total_draws { 0 } else { next };
                state.frame_debugger_selected_event = Some(next);
                frame_debugger::set_step_limit(state.frame_debugger_step_limit);
            }
            ui.label(
                RichText::new(format!("{cur_step}/{total_draws}"))
                    .size(10.5)
                    .monospace()
                    .color(theme.text),
            );
            if state.frame_debugger_step_limit != 0 && ui.small_button("All").clicked() {
                state.frame_debugger_step_limit = 0;
                frame_debugger::set_step_limit(0);
            }
        }
    });

    let snap = state.frame_debugger_snapshot.as_ref();
    let (draw_calls, executed_draws, set_pass, pass_count, triangles, vertices) =
        if let Some(ref s) = snap {
            (
                u64::from(s.total_draws),
                u64::from(s.executed_draws),
                u64::from(s.set_pass_calls),
                s.passes.len() as u64,
                s.total_triangles,
                s.total_vertices,
            )
        } else {
            let stats = &state.runtime_stats;
            (
                u64::from(stats.draw_calls),
                u64::from(stats.draw_calls),
                u64::from(stats.set_pass_calls),
                u64::from(state.native_render_stats.render_passes),
                stats.triangles,
                stats.vertices,
            )
        };

    // Top metric tiles
    egui::Frame::NONE
        .inner_margin(Margin::symmetric(10, 8))
        .show(ui, |ui| {
            ui.horizontal_wrapped(|ui| {
                ui.spacing_mut().item_spacing = vec2(8.0, 6.0);
                stat_tile(
                    ui,
                    &theme,
                    "Total Draws",
                    &draw_calls.to_string(),
                    theme.sem_z,
                );
                stat_tile(
                    ui,
                    &theme,
                    "Rendered",
                    &executed_draws.to_string(),
                    theme.sem_ok,
                );
                stat_tile(ui, &theme, "SetPass", &set_pass.to_string(), theme.sem_y);
                stat_tile(
                    ui,
                    &theme,
                    "Passes",
                    &pass_count.to_string(),
                    theme.sem_prefab,
                );
                stat_tile(
                    ui,
                    &theme,
                    "Triangles",
                    &format_count(triangles),
                    theme.sem_warn,
                );
                stat_tile(ui, &theme, "Vertices", &format_count(vertices), theme.text);
            });
        });

    ui.separator();

    let Some(snap) = snap else {
        ui.centered_and_justified(|ui| {
            ui.label(
                RichText::new(if state.frame_debugger_enabled {
                    "Waiting for next rendered frame from GPU..."
                } else {
                    "Click Enable to capture live draw calls and step through rendering 1..N."
                })
                .size(12.0)
                .color(theme.text_3),
            );
        });
        return;
    };

    if state.frame_debugger_selected_event.is_none() && !snap.events.is_empty() {
        state.frame_debugger_selected_event = Some(snap.events.last().unwrap().event_index);
    }

    ui.columns(2, |cols| {
        // Left: Hierarchical RenderPass -> Shader -> Draw Event tree
        egui::ScrollArea::vertical()
            .id_salt("fd_passes_scroll")
            .show(&mut cols[0], |ui| {
                egui::Frame::NONE
                    .inner_margin(Margin::same(6))
                    .show(ui, |ui| {
                        for pass in &snap.passes {
                            let pass_hdr = format!(
                                "{}  ({} draws · {}x{} MSAA {}x)",
                                pass.label, pass.draw_count, pass.width, pass.height, pass.samples
                            );
                            egui::CollapsingHeader::new(
                                RichText::new(pass_hdr).size(11.0).strong().color(
                                    if pass.is_shadow_pass {
                                        theme.sem_warn
                                    } else {
                                        theme.text
                                    },
                                ),
                            )
                            .id_salt(("fd_pass", pass.pass_index))
                            .default_open(true)
                            .show(ui, |ui| {
                                // Capture events are ordered by pass. Use its contiguous range
                                // even when the step limit skipped rendering some draws.
                                let start = pass.first_event.saturating_sub(1) as usize;
                                let end = start
                                    .saturating_add(pass.draw_count as usize)
                                    .min(snap.events.len());
                                let pass_events = snap.events.get(start..end).unwrap_or_default();
                                if pass_events.is_empty() {
                                    ui.label(
                                        RichText::new("(Clear / no draw calls)")
                                            .size(10.0)
                                            .color(theme.text_3),
                                    );
                                    return;
                                }
                                for ev in pass_events {
                                    let is_sel =
                                        state.frame_debugger_selected_event == Some(ev.event_index);
                                    let culled_by_step = state.frame_debugger_step_limit > 0
                                        && ev.event_index > state.frame_debugger_step_limit;
                                    let short_shader = ev
                                        .shader_name
                                        .rsplit('/')
                                        .next()
                                        .unwrap_or(&ev.shader_name);
                                    let label = format!(
                                        "#{:<3} {} · {} ({} tris)",
                                        ev.event_index,
                                        short_shader,
                                        ev.pass_name,
                                        format_count(ev.triangle_count)
                                    );
                                    let col = if culled_by_step {
                                        theme.text_3
                                    } else if is_sel {
                                        theme.text
                                    } else {
                                        theme.text_2
                                    };
                                    let row = ui
                                        .add(
                                            egui::Button::selectable(
                                                is_sel,
                                                RichText::new(label)
                                                    .size(11.5)
                                                    .monospace()
                                                    .color(col),
                                            )
                                            .truncate(),
                                        )
                                        .on_hover_text(&ev.shader_name);
                                    if is_sel {
                                        let id = ui.scope_id().with("visible_draw");
                                        if ui.data_mut(|d| d.get_temp::<u32>(id))
                                            != Some(ev.event_index)
                                        {
                                            row.scroll_to_me(None);
                                            ui.data_mut(|d| d.insert_temp(id, ev.event_index));
                                        }
                                    }
                                    if row.clicked() {
                                        state.frame_debugger_selected_event = Some(ev.event_index);
                                        state.frame_debugger_step_limit =
                                            if ev.event_index >= snap.total_draws {
                                                0
                                            } else {
                                                ev.event_index
                                            };
                                        frame_debugger::set_step_limit(
                                            state.frame_debugger_step_limit,
                                        );
                                    }
                                }
                            });
                        }
                    });
            });

        // Right: Selected Draw Event Details
        egui::ScrollArea::vertical()
            .id_salt("fd_detail_scroll")
            .show(&mut cols[1], |ui| {
                egui::Frame::NONE
                    .inner_margin(Margin::same(10))
                    .show(ui, |ui| {
                        if snap.is_scene_view {
                            viewport_preview(
                                ui,
                                &theme,
                                state.scene_viewport_texture_id,
                                state.scene_viewport_texture_size,
                                "Scene viewport preview",
                            );
                        } else {
                            viewport_preview(
                                ui,
                                &theme,
                                state.game_viewport_texture_id,
                                state.game_viewport_texture_size,
                                "Game viewport preview",
                            );
                        }
                        let selected = state
                            .frame_debugger_selected_event
                            .and_then(|idx| snap.events.iter().find(|e| e.event_index == idx))
                            .or_else(|| snap.events.last());
                        let Some(ev) = selected else {
                            ui.label(
                                RichText::new("No draw calls in captured frame.")
                                    .size(11.5)
                                    .color(theme.text_3),
                            );
                            return;
                        };
                        section_heading(
                            ui,
                            &theme,
                            &format!("Draw Call #{} of {}", ev.event_index, snap.total_draws),
                        );
                        kv_row(ui, &theme, "Shader", &ev.shader_name);
                        kv_row(ui, &theme, "Pass", &ev.pass_name);
                        if !ev.light_mode.is_empty() {
                            kv_row(ui, &theme, "LightMode", &ev.light_mode);
                        }
                        kv_row(
                            ui,
                            &theme,
                            "Mesh Handle",
                            &format!("0x{:x} (submesh {})", ev.mesh_handle, ev.submesh),
                        );
                        kv_row(
                            ui,
                            &theme,
                            "Material Handle",
                            &format!("0x{:x}", ev.material_handle),
                        );
                        kv_row(
                            ui,
                            &theme,
                            "Geometry",
                            &format!(
                                "{} verts · {} indices · {} tris",
                                ev.vertex_count, ev.index_count, ev.triangle_count
                            ),
                        );
                        kv_row(
                            ui,
                            &theme,
                            "Instances / Topology",
                            &format!(
                                "{}x · {}",
                                ev.instances,
                                frame_debugger::topology_name(ev.topology)
                            ),
                        );
                        kv_row(
                            ui,
                            &theme,
                            "Viewport",
                            &format!(
                                "{:.0},{:.0}  {:.0}x{:.0}",
                                ev.viewport[0], ev.viewport[1], ev.viewport[2], ev.viewport[3]
                            ),
                        );

                        ui.add_space(6.0);
                        section_heading(ui, &theme, "Render State");
                        kv_row(ui, &theme, "Cull", frame_debugger::cull_name(ev.cull));
                        kv_row(
                            ui,
                            &theme,
                            "ZWrite / ZTest",
                            &format!(
                                "{} / {}",
                                if ev.zwrite { "On" } else { "Off" },
                                frame_debugger::ztest_name(ev.ztest)
                            ),
                        );
                        let blend_str = match ev.blend {
                            Some([src, dst, sa, da]) => format!(
                                "{} {} (A: {} {}) · Op {}",
                                frame_debugger::blend_factor_name(src),
                                frame_debugger::blend_factor_name(dst),
                                frame_debugger::blend_factor_name(sa),
                                frame_debugger::blend_factor_name(da),
                                frame_debugger::blend_op_name(ev.blend_op[0])
                            ),
                            None => "Off".to_string(),
                        };
                        kv_row(ui, &theme, "Blend", &blend_str);
                        kv_row(
                            ui,
                            &theme,
                            "ColorMask",
                            &frame_debugger::format_color_mask(ev.color_mask),
                        );
                        kv_row(
                            ui,
                            &theme,
                            "Stencil",
                            &if ev.stencil_enabled {
                                format!("Enabled (ref {})", ev.stencil_ref)
                            } else {
                                "Off".to_string()
                            },
                        );
                        if let Some(pass) = snap.passes.get(ev.pass_index as usize) {
                            ui.add_space(6.0);
                            section_heading(ui, &theme, "Render Target");
                            kv_row(ui, &theme, "Pass", &pass.label);
                            kv_row(
                                ui,
                                &theme,
                                "Color / Depth",
                                &format!("{} / {}", pass.color_format, pass.depth_format),
                            );
                        }
                    });
            });
    });
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// 4. Animation Window (Dopesheet + Curves + Live Scene View Preview)
// ═════════════════════════════════════════════════════════════════════════════════════════════════

enum KeyEdit {
    Add(f32, f32),
    Remove(usize),
    Update(usize, f32, f32),
}

struct CurveItem {
    original_keys: Vec<Value>,
    relative_path: String,
    component_type: String,
    short_type: String,
    property_name: String,
    keys: Vec<(f32, f32)>,
}

#[derive(Default)]
pub(crate) struct ClipView {
    path: String,
    revision: u64,
    curves: Vec<CurveItem>,
    length: f32,
    sample_rate: f32,
    loop_time: bool,
}

impl ClipView {
    pub(crate) fn refresh(&mut self, path: String, clip_raw: &Value) {
        self.revision = self.revision.wrapping_add(1);
        self.path = if clip_raw.is_object() {
            path
        } else {
            String::new()
        };
        self.length = clip_raw["length"].as_f64().unwrap_or(1.) as f32;
        self.sample_rate = clip_raw["sampleRate"].as_f64().unwrap_or(60.) as f32;
        self.loop_time = clip_raw["loopTime"].as_bool().unwrap_or(true);
        self.curves = clip_raw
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
                            .unwrap_or_else(|| {
                                comp.rsplit('.').next().unwrap_or(&comp).to_string()
                            });
                        CurveItem {
                            original_keys: c["keys"].as_array().cloned().unwrap_or_default(),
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
    }
}

fn edit_key_number(ui: &mut Ui, value: &mut f32, time: bool) -> bool {
    let id = ui.next_auto_id().with("draft");
    let start = *value;
    let pending = ui.data(|d| d.get_temp::<f32>(id));
    let mut draft = pending.unwrap_or(start);
    let mut drag = egui::DragValue::new(&mut draft)
        .speed(if time { 0.02 } else { 0.05 })
        .max_decimals(3)
        .update_while_editing(false);
    if time {
        drag = drag.range(0.0..=3600.);
    }
    let response = ui.add(drag);
    if response.dragged() {
        ui.data_mut(|d| d.insert_temp(id, draft));
        return false;
    }
    if pending.is_some() {
        ui.data_mut(|d| d.remove::<f32>(id));
    }
    if (response.changed() || response.drag_stopped()) && draft != start {
        *value = draft;
        return true;
    }
    false
}

fn binding_color(theme: &Theme, property: &str) -> Color32 {
    match property.rsplit_once('.').map(|(_, axis)| axis) {
        Some("x") => theme.sem_err,
        Some("y") => theme.sem_ok,
        Some("z") => theme.sem_prefab,
        _ => theme.text,
    }
}

// Related vector components share time and value axes. Leave unrelated
// tracks out, even if they have the same property on a different transform.
fn paint_binding_curves(
    painter: &egui::Painter,
    inner: Rect,
    theme: &Theme,
    length: f32,
    curves: &[CurveItem],
    selected: &CurveItem,
) {
    let vector = |name: &str| {
        name.rsplit_once('.')
            .is_some_and(|(_, axis)| matches!(axis, "x" | "y" | "z" | "w"))
    };
    let channels = curves.iter().filter(|c| {
        std::ptr::eq(*c, selected)
            || (c.relative_path == selected.relative_path
                && c.component_type == selected.component_type
                && vector(&selected.property_name)
                && vector(&c.property_name)
                && c.property_name.rsplit_once('.').map(|v| v.0)
                    == selected.property_name.rsplit_once('.').map(|v| v.0))
    });
    let peak = channels
        .clone()
        .flat_map(|c| &c.keys)
        .filter_map(|&(_, v)| v.is_finite().then_some(v.abs()))
        .fold(0.001f32, f32::max);
    for track in channels {
        let active = std::ptr::eq(track, selected);
        let ink = binding_color(theme, &track.property_name);
        let mut previous = None;
        for &(time, value) in &track.keys {
            if !time.is_finite() || !value.is_finite() {
                previous = None;
                continue;
            }
            let point = pos2(
                inner.left() + inner.width() * (time / length).clamp(0., 1.),
                inner.center().y - inner.height() * 0.5 * (value / peak),
            );
            if let Some(start) = previous {
                painter.line_segment(
                    [start, point],
                    Stroke::new(if active { 1.75 } else { 1. }, ink),
                );
            }
            painter.circle_filled(point, if active { 3.5 } else { 2.5 }, ink);
            previous = Some(point);
        }
    }
}

pub fn show_animation(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    let clips = state
        .assets
        .iter()
        .filter(|a| {
            !a.is_folder
                && a.path
                    .rsplit_once('.')
                    .is_some_and(|(_, ext)| ext.eq_ignore_ascii_case("anim"))
        })
        .map(|a| &a.path);
    if state.animation_clip_path.is_empty()
        && let Some(first) = clips.clone().next()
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

    let clip_length = state.animation_clip.length.max(0.05);
    let sample_rate = state.animation_clip.sample_rate.max(1.);
    let loop_time_val = state.animation_clip.loop_time;

    let target_go_id = state.active_selection_id.clone().unwrap_or_default();
    let target_go_name = state
        .active_selection_id
        .as_deref()
        .and_then(|id| state.find_gameobject(id))
        .map(|g| g.name.clone())
        .unwrap_or_else(|| "No GameObject Selected".into());

    // Advance playhead when Playing in Animation preview
    let now = Instant::now();
    let dt = now
        .saturating_duration_since(state.animation_last_tick)
        .as_secs_f32()
        .min(0.1);
    state.animation_last_tick = now;
    let mut need_sample_preview = false;
    if state.animation_playing && !state.animation_clip_path.is_empty() {
        state.animation_preview_active = true;
        state.animation_playhead += dt;
        if state.animation_playhead > clip_length {
            if loop_time_val {
                state.animation_playhead %= clip_length;
            } else {
                state.animation_playhead = clip_length;
                state.animation_playing = false;
            }
        }
        need_sample_preview = true;
        ui.ctx().request_repaint();
    }

    panel_header(ui, &theme, "Animation", |ui| {
        // Preview toggle
        if widgets::pill_badge(
            ui,
            theme.sem_err_bg,
            theme.sem_err,
            theme.sem_err,
            if state.animation_preview_active {
                "Preview ON"
            } else {
                "Preview"
            },
            state.animation_preview_active,
        )
        .on_hover_text("Sample clip live on the selected GameObject in the Scene View")
        .clicked()
        {
            state.animation_preview_active = !state.animation_preview_active;
            if !state.animation_preview_active {
                state.animation_playing = false;
                bridge.send_command(
                    NativeGuiCommand::AnimationPreviewSample {
                        go_id: String::new(),
                        clip_path: String::new(),
                        time: 0.0,
                        active: false,
                    },
                    "Stop Animation Preview",
                    RefreshFlags::NONE,
                );
            } else {
                need_sample_preview = true;
            }
        }

        // Transport controls
        if ui.small_button("|<").on_hover_text("First frame").clicked() {
            state.animation_playhead = 0.0;
            if state.animation_preview_active {
                need_sample_preview = true;
            }
        }
        if widgets::toolbar_text_btn(
            ui,
            &theme,
            state.animation_playing,
            if state.animation_playing {
                "Pause"
            } else {
                "Play"
            },
            "Play/Pause live pose preview",
        )
        .clicked()
        {
            state.animation_playing = !state.animation_playing;
            if state.animation_playing {
                state.animation_preview_active = true;
                need_sample_preview = true;
            }
        }
        if ui.small_button(">|").on_hover_text("Last frame").clicked() {
            state.animation_playhead = clip_length;
            if state.animation_preview_active {
                need_sample_preview = true;
            }
        }

        let mut frame_num = (state.animation_playhead * sample_rate).round() as i32;
        if ui
            .add(
                egui::DragValue::new(&mut frame_num)
                    .range(0..=((clip_length * sample_rate).ceil() as i32).max(1))
                    .prefix("f:"),
            )
            .changed()
        {
            state.animation_playhead = (frame_num as f32 / sample_rate).clamp(0.0, clip_length);
            if state.animation_preview_active {
                need_sample_preview = true;
            }
        }

        ui.separator();
        let selected_label = if state.animation_clip_path.is_empty() {
            "Select .anim...".to_string()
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
            .width(150.0)
            .show_ui(ui, |ui| {
                for p in clips {
                    let lbl = p.rsplit('/').next().unwrap_or(p);
                    if ui
                        .selectable_label(state.animation_clip_path == *p, lbl)
                        .on_hover_text(p)
                        .clicked()
                    {
                        state.animation_clip_path = p.clone();
                        state.animation_selected_curve = 0;
                        state.animation_playhead = 0.0;
                        ui.ctx().data_mut(|d| d.insert_temp(last_req_id, p.clone()));
                        bridge
                            .request_native(NativeGuiRequest::AnimationClipGet { path: p.clone() });
                    }
                }
            });

        if state.animation_clip.path == state.animation_clip_path
            && !state.animation_clip_path.is_empty()
        {
            let mut loop_time = loop_time_val;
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
        }

        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            if widgets::toolbar_text_btn(
                ui,
                &theme,
                state.animation_mode_curves,
                "Curves",
                "Curves view",
            )
            .clicked()
            {
                state.animation_mode_curves = true;
            }
            if widgets::toolbar_text_btn(
                ui,
                &theme,
                !state.animation_mode_curves,
                "Dopesheet",
                "Dopesheet view",
            )
            .clicked()
            {
                state.animation_mode_curves = false;
            }
            ui.label(
                RichText::new(format!("Target: {target_go_name}"))
                    .size(10.0)
                    .color(theme.text_3),
            );
        });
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

    if state.animation_clip.path != state.animation_clip_path {
        ui.weak("No data for the selected clip.");
        return;
    }
    let curves = &state.animation_clip.curves;
    let revision = state.animation_clip.revision;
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

    let mut commit_curve: Option<(usize, KeyEdit, &'static str)> = None;

    egui::ScrollArea::both()
        .id_salt("animation_tracks")
        .auto_shrink([false, false])
        .show(ui, |ui| {
            let width = ui.available_width().max(540.);
            let rail = (width * 0.31).clamp(226., 348.);
            let row_h = 26.;
            ui.horizontal_top(|ui| {
                ui.spacing_mut().item_spacing.x = 1.;
                ui.allocate_ui_with_layout(
                    vec2(rail, 0.),
                    egui::Layout::top_down(egui::Align::Min),
                    |ui| {
                        ui.set_width(rail);
                        egui::Frame::NONE
                            .inner_margin(Margin::same(8))
                            .show(ui, |ui| {
                                ui.add_sized(
                                    [ui.available_width(), 24.],
                                    egui::Label::new(
                                        RichText::new(format!(
                                            "Properties ({}) · {:.2}s @ {:.0} fps",
                                            curves.len(),
                                            clip_length,
                                            sample_rate
                                        ))
                                        .strong(),
                                    )
                                    .truncate(),
                                );
                                ui.add_space(6.);
                                ui.spacing_mut().item_spacing.y = 0.;
                                for (i, c) in curves.iter().enumerate() {
                                    let sel = state.animation_selected_curve == i;
                                    let title = if c.relative_path.is_empty() {
                                        format!("{}.{}", c.short_type, c.property_name)
                                    } else {
                                        format!(
                                            "{}: {}.{}",
                                            c.relative_path, c.short_type, c.property_name
                                        )
                                    };
                                    if ui
                                        .add_sized(
                                            [ui.available_width(), row_h],
                                            egui::Button::selectable(sel, &title).truncate(),
                                        )
                                        .on_hover_text(format!("{} · {} keys", title, c.keys.len()))
                                        .clicked()
                                    {
                                        state.animation_selected_curve = i;
                                        state.animation_selected_key = None;
                                    }
                                }

                                ui.add_space(10.0);
                                ui.separator();
                                ui.label(
                                    RichText::new("Add Property Curve")
                                        .size(10.5)
                                        .color(theme.text_3),
                                );
                                ui.horizontal(|ui| {
                                    ui.add(
                                        egui::TextEdit::singleline(&mut new_prop)
                                            .desired_width(130.0)
                                            .hint_text("m_LocalPosition.x"),
                                    );
                                    if ui.small_button("+ Add").clicked()
                                        && !new_prop.trim().is_empty()
                                    {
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
                    },
                );

                // Right: Dopesheet OR Curves Editor
                ui.allocate_ui_with_layout(
                    vec2(width - rail - 1., 0.),
                    egui::Layout::top_down(egui::Align::Min),
                    |ui| {
                        ui.set_width(width - rail - 1.);
                        egui::Frame::NONE
                            .inner_margin(Margin::same(8))
                            .show(ui, |ui| {
                                // Interactive Time Ruler + Playhead Scrubber
                                let ruler_w = ui.available_width().max(180.0);
                                let (ruler_rect, ruler_resp) = ui.allocate_exact_size(
                                    vec2(ruler_w, 24.0),
                                    Sense::click_and_drag(),
                                );
                                let ruler_rect = ruler_rect.shrink2(vec2(6., 0.));
                                if (ruler_resp.clicked() || ruler_resp.dragged())
                                    && let Some(pos) = ruler_resp.interact_pointer_pos()
                                {
                                    let frac = ((pos.x - ruler_rect.left()) / ruler_rect.width())
                                        .clamp(0.0, 1.0);
                                    state.animation_playhead = frac * clip_length;
                                    state.animation_preview_active = true;
                                    need_sample_preview = true;
                                }
                                let ticks = ((ruler_rect.width() / 76.) as i32).clamp(2, 12) * 2;
                                let ph_x = ruler_rect.left()
                                    + (state.animation_playhead / clip_length).clamp(0., 1.)
                                        * ruler_rect.width();
                                if ui.is_rect_visible(ruler_rect) {
                                    let painter = ui.painter().with_clip_rect(ruler_rect);
                                    painter.rect_filled(
                                        ruler_rect,
                                        CornerRadius::same(3),
                                        theme.chrome,
                                    );

                                    for i in 0..=ticks {
                                        let frac = i as f32 / ticks as f32;
                                        let x = ruler_rect.left() + frac * ruler_rect.width();
                                        painter.line_segment(
                                            [
                                                pos2(x, ruler_rect.bottom() - 8.0),
                                                pos2(x, ruler_rect.bottom()),
                                            ],
                                            Stroke::new(1.0, theme.border_strong),
                                        );
                                        if i % 2 == 0 {
                                            painter.text(
                                                pos2(x, ruler_rect.top() + 8.0),
                                                if i == 0 {
                                                    Align2::LEFT_CENTER
                                                } else if i == ticks {
                                                    Align2::RIGHT_CENTER
                                                } else {
                                                    Align2::CENTER_CENTER
                                                },
                                                format!("{:.2}s", frac * clip_length),
                                                FontId::monospace(11.),
                                                theme.text_3,
                                            );
                                        }
                                    }

                                    painter.line_segment(
                                        [
                                            pos2(ph_x, ruler_rect.top()),
                                            pos2(ph_x, ruler_rect.bottom()),
                                        ],
                                        Stroke::new(1.5, theme.sem_prefab),
                                    );
                                    painter.circle_filled(
                                        pos2(ph_x, ruler_rect.bottom() - 5.),
                                        4.,
                                        theme.sem_prefab,
                                    );
                                }

                                ui.add_space(6.0);

                                if !state.animation_mode_curves {
                                    // ── Dopesheet View ───────────────────────────────────────

                                    let sheet_h =
                                        (curves.len().max(1) as f32 * row_h + 12.0).max(96.0);
                                    let (sheet_rect, sheet_resp) = ui.allocate_exact_size(
                                        vec2(ruler_w, sheet_h),
                                        Sense::click_and_drag(),
                                    );
                                    let painter = ui.painter().with_clip_rect(sheet_rect);
                                    let sheet_rect = sheet_rect.shrink2(vec2(6., 0.));
                                    painter.rect(
                                        sheet_rect,
                                        CornerRadius::same(4),
                                        theme.input,
                                        Stroke::new(1.0, theme.border),
                                        egui::StrokeKind::Inside,
                                    );

                                    for tick in 1..ticks {
                                        painter.vline(
                                            sheet_rect.left()
                                                + sheet_rect.width() * tick as f32 / ticks as f32,
                                            sheet_rect.y_range(),
                                            Stroke::new(1., theme.border_subtle),
                                        );
                                    }
                                    for (ci, curve) in curves.iter().enumerate() {
                                        let y0 = sheet_rect.top() + ci as f32 * row_h;
                                        let cy = y0 + row_h * 0.5;
                                        if ci == state.animation_selected_curve {
                                            painter.rect_filled(
                                                Rect::from_min_size(
                                                    pos2(sheet_rect.left() + 1.0, y0),
                                                    vec2(sheet_rect.width() - 2.0, row_h),
                                                ),
                                                CornerRadius::ZERO,
                                                Color32::from_rgba_unmultiplied(
                                                    theme.sem_prefab.r(),
                                                    theme.sem_prefab.g(),
                                                    theme.sem_prefab.b(),
                                                    28,
                                                ),
                                            );
                                        }
                                        painter.line_segment(
                                            [
                                                pos2(sheet_rect.left(), y0 + row_h),
                                                pos2(sheet_rect.right(), y0 + row_h),
                                            ],
                                            Stroke::new(0.5, theme.border_subtle),
                                        );
                                        for (ki, (t, _)) in curve.keys.iter().enumerate() {
                                            let kx = sheet_rect.left()
                                                + (*t / clip_length).clamp(0.0, 1.0)
                                                    * sheet_rect.width();
                                            let is_sel =
                                                state.animation_selected_key == Some((ci, ki));
                                            let r = 4.5_f32;
                                            let diamond = vec![
                                                pos2(kx, cy - r),
                                                pos2(kx + r, cy),
                                                pos2(kx, cy + r),
                                                pos2(kx - r, cy),
                                            ];
                                            painter.add(egui::Shape::convex_polygon(
                                                diamond,
                                                if is_sel {
                                                    theme.sem_warn
                                                } else {
                                                    binding_color(&theme, &curve.property_name)
                                                },
                                                Stroke::new(1.0, theme.input),
                                            ));
                                        }
                                    }

                                    // Playhead vertical bar over dopesheet

                                    painter.line_segment(
                                        [
                                            pos2(ph_x, sheet_rect.top()),
                                            pos2(ph_x, sheet_rect.bottom()),
                                        ],
                                        Stroke::new(1.5, theme.sem_prefab),
                                    );

                                    // Use the pressed diamond throughout a gesture, even after crossing other keys.
                                    let hit = |p: egui::Pos2| {
                                        let row =
                                            ((p.y - sheet_rect.top()) / row_h).floor() as usize;
                                        let cy = sheet_rect.top() + (row as f32 + 0.5) * row_h;
                                        if (p.y - cy).abs() > 8. {
                                            return None;
                                        }
                                        curves
                                            .get(row)?
                                            .keys
                                            .iter()
                                            .position(|(t, _)| {
                                                let x = sheet_rect.left()
                                                    + (*t / clip_length).clamp(0., 1.)
                                                        * sheet_rect.width();
                                                (p.x - x).abs() <= 7.
                                            })
                                            .map(|index| (row, index))
                                    };
                                    let at = |p: egui::Pos2| {
                                        ((p.x - sheet_rect.left()) / sheet_rect.width())
                                            .clamp(0., 1.)
                                            * clip_length
                                    };
                                    let drag_id = sheet_resp.id.with(revision);
                                    if sheet_resp.drag_started() {
                                        let pressed =
                                            ui.input(|i| i.pointer.press_origin()).and_then(hit);
                                        state.animation_selected_key = pressed;
                                        ui.data_mut(|d| d.insert_temp(drag_id, pressed));
                                    }
                                    if sheet_resp.drag_stopped() {
                                        let pressed = ui
                                            .data_mut(|d| {
                                                d.remove_temp::<Option<(usize, usize)>>(drag_id)
                                            })
                                            .flatten();
                                        if let Some((ci, ki)) = pressed
                                            && let Some(pp) = sheet_resp.interact_pointer_pos()
                                        {
                                            let keys =
                                                KeyEdit::Update(ki, at(pp), curves[ci].keys[ki].1);
                                            commit_curve =
                                                Some((ci, keys, "Move Animation Keyframe"));
                                        }
                                    } else if sheet_resp.clicked()
                                        && let Some(pp) = sheet_resp.interact_pointer_pos()
                                    {
                                        let pressed = hit(pp);
                                        state.animation_selected_key = pressed;
                                        if let Some((ci, _)) = pressed {
                                            state.animation_selected_curve = ci;
                                        } else if sheet_resp.double_clicked() {
                                            let ci = ((pp.y - sheet_rect.top()) / row_h).floor()
                                                as usize;
                                            if ci < curves.len() {
                                                state.animation_selected_curve = ci;
                                                let keys = KeyEdit::Add(at(pp), new_key_v);
                                                commit_curve =
                                                    Some((ci, keys, "Insert Animation Keyframe"));
                                            }
                                        }
                                    }

                                    ui.add_space(6.0);
                                    ui.horizontal(|ui| {
                                        if ui.small_button("+ Add Key at Playhead").clicked()
                                            && state.animation_selected_curve < curves.len()
                                        {
                                            let keys =
                                                KeyEdit::Add(state.animation_playhead, new_key_v);
                                            commit_curve = Some((
                                                state.animation_selected_curve,
                                                keys,
                                                "Add Animation Keyframe",
                                            ));
                                        }
                                        if let Some((ci, ki)) = state.animation_selected_key
                                            && let Some(curve) = curves.get(ci)
                                            && curve.keys.len() > 1
                                            && ki < curve.keys.len()
                                            && ui.small_button("Delete Selected Key").clicked()
                                        {
                                            let keys = KeyEdit::Remove(ki);
                                            state.animation_selected_key = None;
                                            commit_curve =
                                                Some((ci, keys, "Delete Animation Keyframe"));
                                        }
                                    });
                                } else {
                                    // ── Curves View ──────────────────────────────────────────
                                    let Some(curve) = curves.get(state.animation_selected_curve)
                                    else {
                                        ui.label(
                                            RichText::new(
                                                "Select or add a curve to edit keyframes.",
                                            )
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

                                    let (chart, _) =
                                        ui.allocate_exact_size(vec2(ruler_w, 300.), Sense::hover());
                                    if ui.is_rect_visible(chart) {
                                        let painter = ui.painter().with_clip_rect(chart);
                                        painter.rect_filled(chart, 3, theme.bg);
                                        for tick in 0..=ticks {
                                            let x = ruler_rect.left()
                                                + ruler_rect.width() * tick as f32 / ticks as f32;
                                            painter.vline(
                                                x,
                                                chart.y_range(),
                                                Stroke::new(1., theme.border_subtle),
                                            );
                                        }
                                        let inner = chart.shrink2(vec2(6., 12.));
                                        for tick in 0..=8 {
                                            painter.hline(
                                                inner.x_range(),
                                                inner.top() + inner.height() * tick as f32 / 8.,
                                                Stroke::new(
                                                    1.,
                                                    if tick == 4 {
                                                        theme.border_strong
                                                    } else {
                                                        theme.border_subtle
                                                    },
                                                ),
                                            );
                                        }
                                        paint_binding_curves(
                                            &painter,
                                            inner,
                                            &theme,
                                            clip_length,
                                            curves,
                                            curve,
                                        );
                                        painter.vline(
                                            ph_x,
                                            chart.y_range(),
                                            Stroke::new(1.5, theme.sem_prefab),
                                        );
                                    }
                                    ui.add_space(8.0);

                                    let mut edit = None;
                                    let mut remove_idx: Option<usize> = None;

                                    egui::Grid::new((
                                        "anim_keys_grid",
                                        revision,
                                        state.animation_selected_curve,
                                    ))
                                    .num_columns(4)
                                    .striped(true)
                                    .spacing([12.0, 6.0])
                                    .show(ui, |ui| {
                                        ui.label(RichText::new("#").size(10.5).color(theme.text_3));
                                        ui.label(
                                            RichText::new("Time (s)")
                                                .size(10.5)
                                                .color(theme.text_3),
                                        );
                                        ui.label(
                                            RichText::new("Value").size(10.5).color(theme.text_3),
                                        );
                                        ui.label("");
                                        ui.end_row();

                                        for (k_idx, &(mut t, mut v)) in
                                            curve.keys.iter().enumerate()
                                        {
                                            ui.label(
                                                RichText::new(format!("{k_idx}"))
                                                    .size(10.5)
                                                    .monospace()
                                                    .color(theme.text_3),
                                            );
                                            let time_changed = edit_key_number(ui, &mut t, true);
                                            let value_changed = edit_key_number(ui, &mut v, false);
                                            if time_changed || value_changed {
                                                edit = Some(KeyEdit::Update(k_idx, t, v));
                                            }
                                            if ui.small_button("x").clicked() {
                                                remove_idx = Some(k_idx);
                                            }
                                            ui.end_row();
                                        }
                                    });

                                    if let Some(ri) = remove_idx
                                        && curve.keys.len() > 1
                                    {
                                        edit = Some(KeyEdit::Remove(ri));
                                    }

                                    ui.add_space(6.0);
                                    ui.horizontal(|ui| {
                                        ui.label(
                                            RichText::new("t:").size(10.5).color(theme.text_3),
                                        );
                                        ui.add(
                                            egui::DragValue::new(&mut new_key_t)
                                                .range(0.0..=3600.0)
                                                .speed(0.05)
                                                .max_decimals(2),
                                        );
                                        ui.label(
                                            RichText::new("v:").size(10.5).color(theme.text_3),
                                        );
                                        ui.add(
                                            egui::DragValue::new(&mut new_key_v)
                                                .speed(0.1)
                                                .max_decimals(2),
                                        );
                                        if ui.small_button("+ Add Key").clicked() {
                                            edit = Some(KeyEdit::Add(new_key_t, new_key_v));
                                        }
                                    });

                                    if let Some(edit) = edit {
                                        commit_curve = Some((
                                            state.animation_selected_curve,
                                            edit,
                                            "Edit Animation Keyframes",
                                        ));
                                    }
                                }
                            });
                    },
                );
            });
        });
    if let Some((ci, edit, label)) = commit_curve
        && let Some(curve) = curves.get(ci)
    {
        state.animation_selected_key = None;
        let mut keys_json = curve.original_keys.clone();
        // Presence of a weight enables that handle on write, even when its value is zero.
        for key in &mut keys_json {
            if let Some(fields) = key.as_object_mut() {
                let mode = fields.remove("weightedMode");
                if !matches!(mode.as_ref().and_then(Value::as_str), Some("In" | "Both")) {
                    fields.remove("inWeight");
                }
                if !matches!(mode.as_ref().and_then(Value::as_str), Some("Out" | "Both")) {
                    fields.remove("outWeight");
                }
            }
        }
        match edit {
            KeyEdit::Add(t, v) => keys_json.push(json!({"time":t,"value":v})),
            KeyEdit::Update(i, t, v) => {
                keys_json[i]["time"] = json!(t);
                keys_json[i]["value"] = json!(v);
            }
            KeyEdit::Remove(i) => {
                keys_json.remove(i);
            }
        }
        keys_json.sort_by(|a, b| {
            a["time"]
                .as_f64()
                .unwrap_or_default()
                .total_cmp(&b["time"].as_f64().unwrap_or_default())
        });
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
            label,
            RefreshFlags::NONE,
        );
        if state.animation_preview_active {
            need_sample_preview = true;
        }
    }

    if need_sample_preview && !target_go_id.is_empty() && !state.animation_clip_path.is_empty() {
        bridge.coalesce_command(
            "anim_preview_sample",
            NativeGuiCommand::AnimationPreviewSample {
                go_id: target_go_id,
                clip_path: state.animation_clip_path.clone(),
                time: state.animation_playhead,
                active: true,
            },
            "Sample Animation Preview",
            RefreshFlags::NONE,
        );
    }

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
// 6. Audio Mixer Window (Live Mixers, Groups, Snapshots & Native Stereo VU Meters)
// ═════════════════════════════════════════════════════════════════════════════════════════════════

pub fn show_audio_mixer(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    if !state.audio_mixer_state.loaded {
        let req_id = Id::NULL.with("audio_mixer_initial_fetch");
        let already = ui
            .ctx()
            .data_mut(|d| d.get_temp::<bool>(req_id).unwrap_or(false));
        if !already {
            ui.ctx().data_mut(|d| d.insert_temp(req_id, true));
            bridge.request_native(NativeGuiRequest::AudioMixerState);
        }
    }

    let mixers = &state.audio_mixer_state.mixers;
    let sel_idx = state
        .audio_mixer_state
        .selected_mixer_idx
        .min(mixers.len().saturating_sub(1));

    panel_header(ui, &theme, "Audio Mixer", |ui| {
        if !mixers.is_empty() {
            egui::ComboBox::from_id_salt("audio_mixer_select")
                .selected_text(&mixers[sel_idx].name)
                .width(140.0)
                .show_ui(ui, |ui| {
                    for (i, nm) in mixers.iter().enumerate() {
                        if ui.selectable_label(sel_idx == i, &nm.name).clicked() {
                            state.audio_mixer_state.selected_mixer_idx = i;
                        }
                    }
                });
        }
        if ui.small_button("Reset Master").clicked() {
            state.audio_mixer_state.master_volume_db = 0.0;
            state.audio_mixer_state.master_paused = false;
            bridge.send_command(
                NativeGuiCommand::AudioMixerMasterSet {
                    volume_db: Some(0.0),
                    paused: Some(false),
                },
                "Reset Master Audio",
                RefreshFlags::NONE,
            );
        }
        if ui.small_button("Refresh").clicked() {
            bridge.request_native(NativeGuiRequest::AudioMixerState);
        }
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            ui.label(
                RichText::new(format!(
                    "{} mixer(s) · {} AudioSources",
                    state.audio_mixer_state.mixers.len(),
                    state.audio_mixer_state.sources.len()
                ))
                .size(10.5)
                .color(theme.text_3),
            );
        });
    });

    let wide = ui.available_width() >= 930.;
    let selected_id = ui.scope_id().with(("mixer_group", sel_idx));
    let mut selected = ui
        .data(|d| d.get_temp::<usize>(selected_id))
        .filter(|&index| {
            state
                .audio_mixer_state
                .mixers
                .get(sel_idx)
                .is_some_and(|m| index < m.groups.len())
        })
        .unwrap_or(0);
    if wide {
        egui::Panel::left(ui.scope_id().with("mixers"))
            .exact_size(198.)
            .resizable(false)
            .frame(
                egui::Frame::NONE
                    .fill(theme.panel_alt)
                    .inner_margin(Margin::same(8)),
            )
            .show(ui, |ui| {
                egui::ScrollArea::vertical()
                    .id_salt("mixer_tree")
                    .show(ui, |ui| {
                        section_heading(ui, &theme, "Mixers");
                        for (i, m) in state.audio_mixer_state.mixers.iter().enumerate() {
                            if super::build_profiles::nav_item(
                                ui,
                                &theme,
                                IconKind::Mixer,
                                &m.name,
                                i == sel_idx,
                            ) {
                                state.audio_mixer_state.selected_mixer_idx = i;
                            }
                        }
                        if let Some(m) = state.audio_mixer_state.mixers.get(sel_idx) {
                            section_heading(ui, &theme, "Groups");
                            for (i, g) in m.groups.iter().enumerate() {
                                if super::build_profiles::nav_item(
                                    ui,
                                    &theme,
                                    IconKind::Audio,
                                    &g.name,
                                    i == selected,
                                ) {
                                    selected = i;
                                    ui.data_mut(|d| d.insert_temp(selected_id, i));
                                }
                            }
                        }
                        mixer_snapshots(ui, &theme, state, bridge, sel_idx);
                    });
            });
        if let Some(g) = state
            .audio_mixer_state
            .mixers
            .get(sel_idx)
            .and_then(|m| m.groups.get(selected))
        {
            egui::Panel::right(ui.scope_id().with("mixer_inspector"))
                .exact_size(252.)
                .resizable(false)
                .frame(
                    egui::Frame::NONE
                        .fill(theme.panel_alt)
                        .inner_margin(Margin::same(10)),
                )
                .show(ui, |ui| {
                    egui::ScrollArea::vertical()
                        .id_salt("group_info")
                        .show(ui, |ui| {
                            section_heading(ui, &theme, &g.name);
                            ui.label(&g.path);
                            kv_row(ui, &theme, "Volume", &format!("{:+.1} dB", g.volume_db));
                            kv_row(ui, &theme, "Pitch", &format!("{:.2}", g.pitch));
                            kv_row(ui, &theme, "Mute", if g.muted { "On" } else { "Off" });
                            kv_row(ui, &theme, "Solo", if g.solo { "On" } else { "Off" });
                            section_heading(ui, &theme, "Effects");
                            kv_row(
                                ui,
                                &theme,
                                "Bypass",
                                if g.bypass_effects { "On" } else { "Off" },
                            );
                        });
                });
        }
    }
    egui::ScrollArea::vertical()
        .id_salt("audio_mixer_scroll")
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(10))
                .show(ui, |ui| {
                    section_heading(ui, &theme, "Groups");
                    if state.audio_mixer_state.mixers.is_empty() {
                        ui.weak("No mixer assets loaded. Master output is available.");
                    }

                    egui::ScrollArea::horizontal()
                        .id_salt("audio_mixer_strips")
                        .show(ui, |ui| {
                            ui.horizontal(|ui| {
                                ui.spacing_mut().item_spacing.x = 10.0;

                                // Live Master Output Bus (AudioListener + native master peak meter)
                                let mut master_db = state.audio_mixer_state.master_volume_db;
                                let mut master_paused = state.audio_mixer_state.master_paused;
                                let m_pl = state.audio_mixer_state.master_peak_left;
                                let m_pr = state.audio_mixer_state.master_peak_right;
                                let mut master_changed = false;
                                egui::Frame::NONE
                                    .fill(theme.panel_alt)
                                    .stroke(Stroke::new(1.0, theme.border_strong))
                                    .corner_radius(theme.small_radius())
                                    .inner_margin(Margin::same(8))
                                    .show(ui, |ui| {
                                        ui.set_width(110.);
                                        ui.vertical_centered(|ui| {
                                            ui.label(
                                                RichText::new("Master Out")
                                                    .size(11.5)
                                                    .strong()
                                                    .color(theme.sem_prefab),
                                            );
                                            ui.add_space(4.0);
                                            ui.horizontal(|ui| {
                                                if vertical_db_fader(
                                                    ui,
                                                    &theme,
                                                    &mut master_db,
                                                    !master_paused,
                                                ) {
                                                    master_changed = true;
                                                }
                                                stereo_vu_meter(ui, &theme, m_pl, m_pr);
                                            });
                                            ui.add_space(4.0);
                                            ui.label(
                                                RichText::new(format!("{master_db:+.1} dB"))
                                                    .size(10.5)
                                                    .monospace()
                                                    .color(theme.text_2),
                                            );
                                            ui.add_space(4.0);
                                            if widgets::toolbar_text_btn(
                                                ui,
                                                &theme,
                                                master_paused,
                                                if master_paused { "Muted" } else { "Mute" },
                                                "Mute or unmute Master audio output",
                                            )
                                            .clicked()
                                            {
                                                master_paused = !master_paused;
                                                master_changed = true;
                                            }
                                        });
                                    });
                                if master_changed {
                                    state.audio_mixer_state.master_volume_db = master_db;
                                    state.audio_mixer_state.master_paused = master_paused;
                                    bridge.coalesce_command(
                                        "audio_master",
                                        NativeGuiCommand::AudioMixerMasterSet {
                                            volume_db: Some(master_db),
                                            paused: Some(master_paused),
                                        },
                                        "Update Master Audio",
                                        RefreshFlags::NONE,
                                    );
                                }

                                // Real AudioMixerAsset Groups
                                if let Some(mixer) = state.audio_mixer_state.mixers.get_mut(sel_idx)
                                {
                                    let mixer_path = &mixer.path;
                                    let mixer_name = &mixer.name;
                                    let any_solo = mixer.groups.iter().any(|g| g.solo);
                                    for (index, group) in mixer.groups.iter_mut().enumerate() {
                                        let effective_audible =
                                            !group.muted && (!any_solo || group.solo);
                                        let mut grp_changed = false;
                                        egui::Frame::NONE
                                            .fill(if wide && index == selected {
                                                theme.selected
                                            } else {
                                                theme.panel_alt
                                            })
                                            .stroke(Stroke::new(1.0, theme.border))
                                            .corner_radius(theme.small_radius())
                                            .inner_margin(Margin::same(8))
                                            .show(ui, |ui| {
                                                ui.set_width(110.);
                                                ui.vertical_centered(|ui| {
                                                    if ui
                                                        .add(
                                                            egui::Label::new(
                                                                crate::theme::heading(&group.name)
                                                                    .color(theme.text),
                                                            )
                                                            .truncate()
                                                            .sense(if wide {
                                                                Sense::click()
                                                            } else {
                                                                Sense::hover()
                                                            }),
                                                        )
                                                        .on_hover_text(&group.path)
                                                        .clicked()
                                                    {
                                                        selected = index;
                                                        ui.data_mut(|d| {
                                                            d.insert_temp(selected_id, index)
                                                        });
                                                    }
                                                    ui.add_space(4.0);
                                                    ui.horizontal(|ui| {
                                                        if vertical_db_fader(
                                                            ui,
                                                            &theme,
                                                            &mut group.volume_db,
                                                            effective_audible,
                                                        ) {
                                                            grp_changed = true;
                                                        }
                                                        stereo_vu_meter(
                                                            ui,
                                                            &theme,
                                                            group.peak_left,
                                                            group.peak_right,
                                                        );
                                                    });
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
                                                        ui.spacing_mut().item_spacing.x = 3.0;
                                                        if widgets::toolbar_text_btn(
                                                            ui,
                                                            &theme,
                                                            group.muted,
                                                            "M",
                                                            "Mute group",
                                                        )
                                                        .clicked()
                                                        {
                                                            group.muted = !group.muted;
                                                            grp_changed = true;
                                                        }
                                                        if widgets::toolbar_text_btn(
                                                            ui,
                                                            &theme,
                                                            group.solo,
                                                            "S",
                                                            "Solo group",
                                                        )
                                                        .clicked()
                                                        {
                                                            group.solo = !group.solo;
                                                            grp_changed = true;
                                                        }
                                                        if widgets::toolbar_text_btn(
                                                            ui,
                                                            &theme,
                                                            group.bypass_effects,
                                                            "B",
                                                            "Bypass audio effects",
                                                        )
                                                        .clicked()
                                                        {
                                                            group.bypass_effects =
                                                                !group.bypass_effects;
                                                            grp_changed = true;
                                                        }
                                                    });
                                                    ui.add_space(4.0);
                                                    ui.horizontal(|ui| {
                                                        ui.label(
                                                            RichText::new("Pitch")
                                                                .size(9.5)
                                                                .color(theme.text_3),
                                                        );
                                                        if ui
                                                            .add(
                                                                egui::DragValue::new(
                                                                    &mut group.pitch,
                                                                )
                                                                .range(0.1..=3.0)
                                                                .speed(0.02)
                                                                .max_decimals(2),
                                                            )
                                                            .changed()
                                                        {
                                                            grp_changed = true;
                                                        }
                                                    });
                                                });
                                            });
                                        if grp_changed {
                                            bridge.coalesce_command(
                                                format!(
                                                    "audio_grp::{}::{}",
                                                    mixer_name, group.path
                                                ),
                                                NativeGuiCommand::AudioMixerGroupSet {
                                                    mixer_path: mixer_path.clone(),
                                                    mixer_name: mixer_name.clone(),
                                                    group_path: group.path.clone(),
                                                    group_name: group.name.clone(),
                                                    volume_db: Some(group.volume_db),
                                                    pitch: Some(group.pitch),
                                                    muted: Some(group.muted),
                                                    solo: Some(group.solo),
                                                    bypass_effects: Some(group.bypass_effects),
                                                },
                                                format!("Edit Mixer Group {}", group.name),
                                                RefreshFlags::NONE,
                                            );
                                        }
                                    }
                                }
                            });
                        });

                    if !wide {
                        mixer_snapshots(ui, &theme, state, bridge, sel_idx);
                    }

                    // Live Scene AudioSources table
                    ui.add_space(12.0);
                    section_heading(ui, &theme, "Scene AudioSources");
                    let sources = &state.audio_mixer_state.sources;
                    if sources.is_empty() {
                        ui.label(
                            RichText::new("No AudioSource components found in open scenes.")
                                .size(11.0)
                                .color(theme.text_3),
                        );
                    } else {
                        egui::ScrollArea::horizontal()
                            .id_salt("audio_sources_scroll")
                            .show(ui, |ui| {
                                egui::Grid::new("audio_sources_grid")
                                    .num_columns(7)
                                    .striped(true)
                                    .spacing([12.0, 6.0])
                                    .show(ui, |ui| {
                                        for hdr in [
                                            "On",
                                            "GameObject",
                                            "Clip",
                                            "Group",
                                            "Vol",
                                            "Status",
                                            "Actions",
                                        ] {
                                            ui.label(
                                                crate::theme::heading(hdr)
                                                    .size(12.)
                                                    .color(theme.text_3),
                                            );
                                        }
                                        ui.end_row();
                                        for row in sources {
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
                                            let is_sel = state.active_selection_id.as_deref()
                                                == Some(&row.go_id);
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
                                                RichText::new(&row.clip_name)
                                                    .size(10.5)
                                                    .color(theme.text_2),
                                            );
                                            ui.label(
                                                RichText::new(&row.mixer_group)
                                                    .size(10.5)
                                                    .color(theme.text_3),
                                            );
                                            ui.label(
                                                RichText::new(format!("{:.2}", row.volume))
                                                    .size(10.5)
                                                    .monospace(),
                                            );
                                            ui.label(
                                                RichText::new(if row.is_playing {
                                                    "Playing"
                                                } else if row.mute {
                                                    "Muted"
                                                } else {
                                                    "Idle"
                                                })
                                                .size(10.0)
                                                .color(if row.is_playing {
                                                    theme.sem_ok
                                                } else {
                                                    theme.text_3
                                                }),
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
                            });
                    }
                });
        });
}

fn mixer_snapshots(
    ui: &mut Ui,
    theme: &Theme,
    state: &EditorState,
    bridge: &EditorBridge,
    sel_idx: usize,
) {
    // Snapshots row (when a mixer asset has snapshots)
    if let Some(mixer) = state.audio_mixer_state.mixers.get(sel_idx)
        && !mixer.snapshots.is_empty()
    {
        ui.add_space(10.0);
        section_heading(ui, &theme, "Snapshots");
        ui.horizontal_wrapped(|ui| {
            for snap in &mixer.snapshots {
                if widgets::toolbar_text_btn(
                    ui,
                    &theme,
                    snap.active,
                    &snap.name,
                    "Transition immediately to this snapshot",
                )
                .clicked()
                {
                    bridge.send_command(
                        NativeGuiCommand::AudioMixerSnapshotSet {
                            mixer_path: mixer.path.clone(),
                            mixer_name: mixer.name.clone(),
                            snapshot: snap.name.clone(),
                            time: 0.2,
                        },
                        format!("Transition Snapshot {}", snap.name),
                        RefreshFlags::NONE,
                    );
                }
            }
        });
    }
}

const METER_HEIGHT: f32 = 184.;
fn db_fraction(db: f32) -> f32 {
    ((db + 80.) / 86.).clamp(0., 1.)
}

fn vertical_db_fader(ui: &mut Ui, theme: &Theme, db: &mut f32, audible: bool) -> bool {
    let min_db = -80.0_f32;
    let max_db = 6.0_f32;
    let prev = *db;
    let size = vec2(28., METER_HEIGHT);
    let (rect, resp) = ui.allocate_exact_size(size, Sense::click_and_drag());

    if resp.double_clicked() {
        *db = 0.0;
    } else if (resp.dragged() || resp.clicked())
        && let Some(pos) = resp.interact_pointer_pos()
    {
        let frac = ((rect.bottom() - 4. - pos.y) / (rect.height() - 8.)).clamp(0., 1.);
        *db = (min_db + frac * (max_db - min_db)).clamp(min_db, max_db);
    }

    if ui.is_rect_visible(rect) {
        let painter = ui.painter();
        let track = Rect::from_center_size(rect.center(), vec2(8.0, rect.height() - 8.0));
        painter.rect(
            track,
            CornerRadius::same(3),
            theme.input,
            Stroke::new(1.0, theme.border),
            egui::StrokeKind::Inside,
        );

        let frac = db_fraction(*db);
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

        let zero_frac = db_fraction(0.);
        let zero_y = track.bottom() - track.height() * zero_frac;
        painter.line_segment(
            [
                pos2(rect.left() + 2.0, zero_y),
                pos2(rect.right() - 2.0, zero_y),
            ],
            Stroke::new(1.0, theme.border_strong),
        );

        let thumb_y = track.bottom() - fill_h;
        let thumb = Rect::from_center_size(pos2(rect.center().x, thumb_y), vec2(22.0, 10.0));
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
        painter.hline(
            thumb.left() + 3.0..=thumb.right() - 3.,
            thumb.center().y,
            Stroke::new(1., theme.text_3),
        );
    }
    resp.on_hover_text("Drag to adjust volume (-80..+6 dB). Double-click to reset to 0 dB.");
    (*db - prev).abs() > 1e-4
}

fn stereo_vu_meter(ui: &mut Ui, theme: &Theme, peak_l: f32, peak_r: f32) {
    let (rect, _) = ui.allocate_exact_size(vec2(54., METER_HEIGHT), Sense::hover());
    if !ui.is_rect_visible(rect) {
        return;
    }
    let painter = ui.painter();
    let well = rect.with_max_x(rect.left() + 18.);
    painter.rect_filled(well, CornerRadius::same(2), theme.input);
    let inner = well.shrink2(vec2(2., 4.));
    for db in [0, -10, -20, -30, -40, -50, -60, -70] {
        let y = inner.bottom() - db_fraction(db as f32) * inner.height();
        painter.hline(
            well.right()..=well.right() + 4.,
            y,
            Stroke::new(1., theme.text_3),
        );
        painter.text(
            pos2(rect.right(), y),
            Align2::RIGHT_CENTER,
            db,
            FontId::monospace(11.),
            theme.text_3,
        );
    }
    let bar_w = (inner.width() - 2.0) * 0.5;
    for (ci, peak) in [peak_l, peak_r].iter().enumerate() {
        let db = if *peak > 1e-4 {
            20.0 * peak.log10()
        } else {
            -80.0
        };
        let frac = db_fraction(db);
        let h = inner.height() * frac;
        let x0 = inner.left() + ci as f32 * (bar_w + 2.0);
        if h > 1.0 {
            let col = if db > -1.0 {
                theme.sem_err
            } else if db > -9.0 {
                theme.sem_warn
            } else {
                theme.sem_ok
            };
            let mut y = inner.bottom();
            while y > inner.bottom() - h {
                painter.rect_filled(
                    Rect::from_min_max(
                        pos2(x0, (y - 4.).max(inner.bottom() - h)),
                        pos2(x0 + bar_w, y),
                    ),
                    0,
                    col,
                );
                y -= 5.;
            }
        }
    }
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════
// 7. Navigation Window (Live NavMesh Bake / Clear / Object Flags / Areas / Scene Overlay)
// ═════════════════════════════════════════════════════════════════════════════════════════════════

pub fn show_navigation(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();

    if !state.nav_state.loaded {
        let req_id = Id::NULL.with("nav_initial_fetch");
        let already = ui
            .ctx()
            .data_mut(|d| d.get_temp::<bool>(req_id).unwrap_or(false));
        if !already {
            ui.ctx().data_mut(|d| d.insert_temp(req_id, true));
            bridge.request_native(NativeGuiRequest::NavMeshState);
        }
    }

    panel_header(ui, &theme, "Navigation", |ui| {
        for (idx, lbl) in [(0u8, "Bake"), (1u8, "Object"), (2u8, "Areas")] {
            if widgets::toolbar_text_btn(ui, &theme, state.nav_state.active_tab == idx, lbl, lbl)
                .clicked()
            {
                state.nav_state.active_tab = idx;
            }
        }
        ui.separator();
        let mut show_ov = state.nav_state.show_overlay;
        if ui
            .checkbox(&mut show_ov, "Show NavMesh")
            .on_hover_text("Render baked NavMesh wireframe overlay in Scene View")
            .changed()
        {
            state.nav_state.show_overlay = show_ov;
            bridge.send_command(
                NativeGuiCommand::EditorCameraSet {
                    patch: Box::new(EditorCameraPatch {
                        show_navmesh: Some(show_ov),
                        ..Default::default()
                    }),
                },
                "Toggle NavMesh Overlay",
                RefreshFlags::NONE,
            );
        }
        if widgets::small_action(ui, &theme, IconKind::Refresh, "Refresh", false).clicked() {
            bridge.request_native(NativeGuiRequest::NavMeshState);
        }
    });

    if state.nav_state.active_tab == 0 {
        widgets::action_footer(ui, &theme, "navigation_actions", |ui| {
            if ui.button("Clear").clicked() {
                bridge.send_command(
                    NativeGuiCommand::NavMeshClear,
                    "Clear NavMesh",
                    RefreshFlags::NONE,
                );
                state.toast("NavMesh cleared");
            }
            if ui
                .add(
                    egui::Button::new(RichText::new("Bake").strong().color(Color32::WHITE))
                        .fill(theme.sem_play)
                        .corner_radius(theme.small_radius()),
                )
                .clicked()
            {
                state.nav_state.show_overlay = true;
                bridge.send_command(
                    NativeGuiCommand::EditorCameraSet {
                        patch: Box::new(EditorCameraPatch {
                            show_navmesh: Some(true),
                            ..Default::default()
                        }),
                    },
                    "Show NavMesh Overlay",
                    RefreshFlags::NONE,
                );
                bridge.send_command(
                    NativeGuiCommand::NavMeshBake {
                        agent_radius: state.nav_agent_radius,
                        agent_height: state.nav_agent_height,
                        agent_slope: state.nav_max_slope,
                        agent_climb: state.nav_step_height,
                        static_only: state.nav_state.static_only,
                        collect_geometry: state.nav_state.collect_geometry,
                    },
                    "Bake NavMesh",
                    RefreshFlags::NONE,
                );
                state.toast("Baking NavMesh...");
            }
        });
    }
    egui::ScrollArea::vertical()
        .id_salt("navigation_scroll")
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(10))
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 6.0;
                    match state.nav_state.active_tab {
                        0 => show_navigation_bake_tab(ui, &theme, state),
                        1 => show_navigation_object_tab(ui, &theme, state, bridge),
                        _ => show_navigation_areas_tab(ui, &theme, state, bridge),
                    }
                });
        });
}

fn show_navigation_bake_tab(ui: &mut Ui, theme: &Theme, state: &mut EditorState) {
    ui.set_max_width(ui.available_width().min(680.));
    section_heading(ui, theme, "Baked Agent Size");

    paint_nav_agent_preview(
        ui,
        theme,
        state.nav_agent_radius,
        state.nav_agent_height,
        state.nav_max_slope,
        state.nav_step_height,
    );

    widgets::property_row(ui, theme, "Agent Radius", false, |ui| {
        ui.add(
            egui::DragValue::new(&mut state.nav_agent_radius)
                .range(0.05..=10.0)
                .speed(0.02)
                .max_decimals(2),
        );
    });
    widgets::property_row(ui, theme, "Agent Height", false, |ui| {
        ui.add(
            egui::DragValue::new(&mut state.nav_agent_height)
                .range(0.1..=20.0)
                .speed(0.05)
                .max_decimals(2),
        );
    });
    widgets::property_row(ui, theme, "Max Slope", false, |ui| {
        ui.add(
            egui::Slider::new(&mut state.nav_max_slope, 0.0..=60.0)
                .suffix("°")
                .max_decimals(1),
        );
    });
    widgets::property_row(ui, theme, "Step Height", false, |ui| {
        let max_step = (state.nav_agent_height * 0.95).max(0.1);
        state.nav_step_height = state.nav_step_height.clamp(0.0, max_step);
        ui.add(egui::Slider::new(&mut state.nav_step_height, 0.0..=max_step).max_decimals(2));
    });

    section_heading(ui, theme, "Geometry");
    widgets::property_row(ui, theme, "Use Geometry", false, |ui| {
        let cur_lbl = if state.nav_state.collect_geometry == 1 {
            "Physics Colliders"
        } else {
            "Render Meshes"
        };
        egui::ComboBox::from_id_salt("nav_geom_combo")
            .selected_text(cur_lbl)
            .width(ui.available_width().max(130.0))
            .show_ui(ui, |ui| {
                if ui
                    .selectable_label(state.nav_state.collect_geometry == 0, "Render Meshes")
                    .clicked()
                {
                    state.nav_state.collect_geometry = 0;
                }
                if ui
                    .selectable_label(state.nav_state.collect_geometry == 1, "Physics Colliders")
                    .clicked()
                {
                    state.nav_state.collect_geometry = 1;
                }
            });
    });

    widgets::property_row(ui, theme, "Navigation Static Only", false, |ui| {
        ui.checkbox(&mut state.nav_state.static_only, "");
    });

    ui.add_space(6.);
    section_heading(ui, theme, "Baked NavMesh");
    if state.nav_state.has_data {
        for (label, value) in [
            ("Tiles", state.nav_state.tile_count),
            ("Polygons", state.nav_state.polygon_count),
            ("Triangles", state.nav_state.triangle_count),
            ("Vertices", state.nav_state.vertex_count),
            ("Sources", state.nav_state.source_count),
        ] {
            kv_row(ui, theme, label, &value.to_string());
        }
    } else {
        ui.weak("No NavMesh");
    }
}

fn show_navigation_object_tab(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
    section_heading(ui, theme, "Selected GameObject Navigation Flags");
    let selected_ids = state.selected_ids.clone();
    if selected_ids.is_empty() {
        ui.label(
            RichText::new("Select one or more GameObjects to configure Navigation Static flags.")
                .size(11.0)
                .color(theme.text_3),
        );
        return;
    }

    let cur_mask = state
        .inspected_transform
        .as_ref()
        .map(|t| t.static_flags_and)
        .unwrap_or(0);
    let mut nav_static = (cur_mask & STATIC_FLAG_NAVIGATION) != 0;
    let mut off_mesh = (cur_mask & STATIC_FLAG_OFF_MESH_LINK) != 0;

    widgets::property_row(ui, theme, "Navigation Static", false, |ui| {
        if ui.checkbox(&mut nav_static, "").changed() {
            let (set_m, clr_m) = if nav_static {
                (STATIC_FLAG_NAVIGATION, 0)
            } else {
                (0, STATIC_FLAG_NAVIGATION)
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
                    undo_group_name: Some("Set Navigation Static".into()),
                },
                "Set Navigation Static",
                RefreshFlags::HIERARCHY_AND_INSPECTOR,
            );
        }
    });

    widgets::property_row(ui, theme, "Generate OffMeshLinks", false, |ui| {
        if ui.checkbox(&mut off_mesh, "").changed() {
            let (set_m, clr_m) = if off_mesh {
                (STATIC_FLAG_OFF_MESH_LINK, 0)
            } else {
                (0, STATIC_FLAG_OFF_MESH_LINK)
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
                    undo_group_name: Some("Set OffMeshLink Generation".into()),
                },
                "Set OffMeshLink Generation",
                RefreshFlags::HIERARCHY_AND_INSPECTOR,
            );
        }
    });

    let area_name = state
        .nav_state
        .areas
        .get(state.nav_selected_area)
        .map(|a| {
            if a.name.is_empty() {
                format!("Area {}", a.index)
            } else {
                a.name.clone()
            }
        })
        .unwrap_or_else(|| "Walkable".into());
    widgets::property_row(ui, theme, "Navigation Area", false, |ui| {
        egui::ComboBox::from_id_salt("nav_obj_area_combo")
            .selected_text(area_name)
            .width(ui.available_width().max(130.0))
            .show_ui(ui, |ui| {
                let areas = &state.nav_state.areas;
                for (i, a) in areas.iter().enumerate() {
                    if i >= 3 && a.name.is_empty() {
                        continue;
                    }
                    let lbl = if a.name.is_empty() {
                        format!("User {}", a.index)
                    } else {
                        a.name.clone()
                    };
                    if ui
                        .selectable_label(state.nav_selected_area == i, lbl)
                        .clicked()
                    {
                        state.nav_selected_area = i;
                    }
                }
            });
    });
}

fn show_navigation_areas_tab(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
    section_heading(ui, theme, "Navigation Areas (Cost Multiplier)");
    let areas = &mut state.nav_state.areas;

    egui::Grid::new("nav_areas_grid")
        .num_columns(3)
        .striped(true)
        .spacing([12.0, 4.0])
        .show(ui, |ui| {
            ui.label(RichText::new("Index").size(10.5).color(theme.text_3));
            ui.label(RichText::new("Name").size(10.5).color(theme.text_3));
            ui.label(RichText::new("Cost").size(10.5).color(theme.text_3));
            ui.end_row();

            for (idx, area) in areas.iter_mut().enumerate() {
                let label = if area.builtin {
                    format!("Built-in {}", area.index)
                } else {
                    format!("User {}", area.index)
                };
                if ui
                    .selectable_label(state.nav_selected_area == idx, label)
                    .clicked()
                {
                    state.nav_selected_area = idx;
                }
                let mut changed = false;
                if area.builtin {
                    ui.label(RichText::new(&area.name).size(11.0).color(theme.text));
                } else {
                    let name =
                        ui.add(egui::TextEdit::singleline(&mut area.name).desired_width(120.0));
                    let original = name.id.with("original");
                    if name.gained_focus() {
                        ui.data_mut(|d| d.insert_temp(original, area.name.clone()));
                    }
                    if name.lost_focus() {
                        changed = ui
                            .data_mut(|d| d.remove_temp::<String>(original))
                            .is_some_and(|s| s != area.name);
                    }
                }
                let cost = ui.add(
                    egui::DragValue::new(&mut area.cost)
                        .range(1.0..=1000.0)
                        .speed(0.1)
                        .update_while_editing(false)
                        .max_decimals(2),
                );
                changed |= cost.drag_stopped() || (cost.changed() && !cost.dragged());
                if changed {
                    bridge.send_command(
                        NativeGuiCommand::NavMeshSetArea {
                            index: area.index,
                            name: area.name.clone(),
                            cost: area.cost,
                        },
                        format!("Set Navigation Area {}", area.index),
                        RefreshFlags::NONE,
                    );
                }
                ui.end_row();
            }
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
    let (rect, _) = ui.allocate_exact_size(vec2(w, 152.), Sense::hover());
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

    let floor_y = rect.bottom() - 24.0;
    painter.line_segment(
        [
            pos2(rect.left() + 10.0, floor_y),
            pos2(rect.right() - 10.0, floor_y),
        ],
        Stroke::new(1.0, theme.border_strong),
    );

    let px_h = (height * 48.0).clamp(36.0, 102.0);
    let px_w = (2. * radius * px_h / height.max(0.1)).clamp(16., (w * 0.24).min(68.));
    let cap_rect = Rect::from_min_size(
        pos2(rect.left() + w * 0.16 - px_w * 0.5, floor_y - px_h),
        vec2(px_w, px_h),
    );
    painter.rect(
        cap_rect,
        CornerRadius::same((px_w * 0.5) as u8),
        theme.sem_prefab_bg,
        Stroke::new(1.5, theme.sem_prefab),
        egui::StrokeKind::Inside,
    );

    painter.text(
        pos2(cap_rect.center().x, cap_rect.top() - 10.),
        Align2::CENTER_CENTER,
        format!("r {radius:.2} m"),
        FontId::monospace(11.),
        theme.sem_prefab,
    );
    let step_px = (step_height / height.max(0.1) * px_h).clamp(3.0, px_h * 0.6);
    let step_x = rect.left() + w * 0.46;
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

    let slope_x = rect.left() + w * 0.74;
    let slope_rad = max_slope.to_radians();
    let slope_len = (w * 0.22).min(94.);
    let slope_end = pos2(
        slope_x + slope_rad.cos() * slope_len,
        floor_y - slope_rad.sin() * slope_len,
    );
    painter.line_segment(
        [pos2(slope_x, floor_y), slope_end],
        Stroke::new(2.0, theme.sem_warn),
    );
    for (x, caption) in [
        (cap_rect.center().x, format!("{height:.2} m")),
        (step_x + 13., format!("{step_height:.2} m")),
        (slope_x + 16., format!("{max_slope:.0}°")),
    ] {
        painter.text(
            pos2(x, floor_y + 11.),
            Align2::CENTER_CENTER,
            caption,
            FontId::monospace(11.),
            theme.text_2,
        );
    }
}

// ═════════════════════════════════════════════════════════════════════════════════════════════════
pub use super::profiler::show_profiler;

// Shared Window Helpers
// ═════════════════════════════════════════════════════════════════════════════════════════════════

pub(crate) fn panel_header(ui: &mut Ui, theme: &Theme, title: &str, content: impl FnOnce(&mut Ui)) {
    egui::Frame::NONE
        .fill(theme.chrome)
        .inner_margin(Margin::symmetric(10, 5))
        .show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.horizontal_wrapped(|ui| {
                ui.spacing_mut().item_spacing.x = 4.;
                let icon = match title {
                    "Lighting" => IconKind::Light,
                    "Light Explorer" => IconKind::Bulb,
                    "Frame Debugger" => IconKind::Camera,
                    "Animation" => IconKind::Animation,
                    "Audio Mixer" => IconKind::Mixer,
                    "Navigation" => IconKind::Navigation,
                    "Physics Debugger" => IconKind::Gizmo,
                    "Occlusion Culling" => IconKind::ViewTool,
                    _ => IconKind::Layout,
                };
                ui.horizontal(|ui| {
                    widgets::icon_widget(ui, 16., icon, theme.sem_prefab);
                    ui.label(crate::theme::heading(title).color(theme.text));
                });
                ui.separator();
                content(ui);
            });
        });
}

pub(crate) fn section_heading(ui: &mut Ui, theme: &Theme, text: &str) {
    egui::Frame::NONE
        .fill(theme.chrome)
        .inner_margin(Margin::symmetric(8, 5))
        .show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.label(crate::theme::heading(text).color(theme.text));
        });
}

pub(crate) fn kv_row(ui: &mut Ui, theme: &Theme, k: &str, v: &str) {
    ui.horizontal(|ui| {
        ui.label(RichText::new(k).size(12.).color(theme.text_2));
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            ui.label(RichText::new(v).size(12.).monospace().color(theme.text));
        });
    });
}

pub(crate) fn stat_tile(ui: &mut Ui, theme: &Theme, label: &str, value: &str, accent: Color32) {
    egui::Frame::NONE
        .fill(theme.panel_alt)
        .stroke(Stroke::new(1.0, theme.border))
        .corner_radius(theme.small_radius())
        .inner_margin(Margin::symmetric(10, 6))
        .show(ui, |ui| {
            ui.set_min_width(92.0);
            ui.vertical(|ui| {
                ui.label(RichText::new(label).size(11.).color(theme.text_3));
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
