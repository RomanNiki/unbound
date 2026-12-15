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
    state::{EditorState, ProfilerSample},
    theme::Theme,
    widgets::{self, IconKind},
};
use egui::{
    Align2, Color32, CornerRadius, FontId, Id, Margin, Pos2, Rect, RichText, Sense, Stroke, Ui,
    pos2, vec2,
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
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            if ui.small_button("Refresh").clicked() {
                bridge.request_native(NativeGuiRequest::RenderSettings);
                bridge.request_native(NativeGuiRequest::LightingState);
            }
        });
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

    ui.add_space(8.0);
    ui.separator();
    ui.horizontal(|ui| {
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
        egui::Grid::new("baked_lightmaps_grid")
            .num_columns(5)
            .striped(true)
            .spacing([12.0, 4.0])
            .show(ui, |ui| {
                for hdr in ["Index", "Resolution", "Color", "Directional", "ShadowMask"] {
                    ui.label(RichText::new(hdr).size(10.5).strong().color(theme.text_3));
                }
                ui.end_row();
                for lm in &state.lighting_state.lightmaps {
                    ui.label(
                        RichText::new(format!("#{}", lm.index))
                            .monospace()
                            .size(11.0),
                    );
                    ui.label(
                        RichText::new(format!("{}x{}", lm.width, lm.height))
                            .monospace()
                            .size(11.0),
                    );
                    ui.label(if lm.has_color { "Yes" } else { "-" });
                    ui.label(if lm.has_dir { "Yes" } else { "-" });
                    ui.label(if lm.has_shadow_mask { "Yes" } else { "-" });
                    ui.end_row();
                }
            });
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
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            if ui.small_button("Refresh").clicked() {
                bridge.request_native(NativeGuiRequest::LightExplorerState);
            }
        });
    });

    let needle = search.trim().to_ascii_lowercase();

    egui::ScrollArea::both()
        .id_salt("light_explorer_table")
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(8))
                .show(ui, |ui| match tab_idx {
                    0 => show_light_explorer_lights(ui, &theme, state, bridge, &needle),
                    1 => show_light_explorer_refl_probes(ui, &theme, state, bridge, &needle),
                    2 => show_light_explorer_light_probes(ui, &theme, state, bridge, &needle),
                    _ => show_light_explorer_emissives(ui, &theme, state, bridge, &needle),
                });
        });

    ui.ctx().data_mut(|d| {
        d.insert_temp(filter_id, tab_idx);
        d.insert_temp(search_id, search);
    });
}

fn show_light_explorer_lights(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
    needle: &str,
) {
    let mut lights = state.light_explorer.lights.clone();
    let mut dirty = false;

    let matching_indices: Vec<usize> = lights
        .iter()
        .enumerate()
        .filter(|(_, r)| {
            needle.is_empty()
                || r.go_name.to_ascii_lowercase().contains(needle)
                || r.go_path.to_ascii_lowercase().contains(needle)
        })
        .map(|(i, _)| i)
        .collect();

    if matching_indices.is_empty() {
        ui.label(
            RichText::new("No Light components found in open scenes.")
                .size(11.5)
                .color(theme.text_3),
        );
        return;
    }

    egui::Grid::new("light_explorer_lights_grid")
        .num_columns(9)
        .striped(true)
        .spacing([10.0, 4.0])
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
                ui.label(RichText::new(hdr).size(10.5).strong().color(theme.text_3));
            }
            ui.end_row();

            for idx in matching_indices {
                let row = &mut lights[idx];
                if ui.checkbox(&mut row.enabled, "").changed() {
                    dirty = true;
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
                                dirty = true;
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
                                dirty = true;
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
                    dirty = true;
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
                    dirty = true;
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
                        dirty = true;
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
                                dirty = true;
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

    if dirty {
        state.light_explorer.lights = lights;
    }
}

fn show_light_explorer_refl_probes(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
    needle: &str,
) {
    let mut probes = state.light_explorer.reflection_probes.clone();
    let mut dirty = false;
    if !probes
        .iter()
        .any(|r| needle.is_empty() || r.go_name.to_ascii_lowercase().contains(needle))
    {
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
                ui.label(RichText::new(hdr).size(10.5).strong().color(theme.text_3));
            }
            ui.end_row();
            for row in probes.iter_mut() {
                if !needle.is_empty() && !row.go_name.to_ascii_lowercase().contains(needle) {
                    continue;
                }
                if ui.checkbox(&mut row.enabled, "").changed() {
                    dirty = true;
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
    if dirty {
        state.light_explorer.reflection_probes = probes;
    }
}

fn show_light_explorer_light_probes(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
    needle: &str,
) {
    let mut groups = state.light_explorer.light_probes.clone();
    let mut dirty = false;
    if !groups
        .iter()
        .any(|r| needle.is_empty() || r.go_name.to_ascii_lowercase().contains(needle))
    {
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
                ui.label(RichText::new(hdr).size(10.5).strong().color(theme.text_3));
            }
            ui.end_row();
            for row in groups.iter_mut() {
                if !needle.is_empty() && !row.go_name.to_ascii_lowercase().contains(needle) {
                    continue;
                }
                if ui.checkbox(&mut row.enabled, "").changed() {
                    dirty = true;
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
    if dirty {
        state.light_explorer.light_probes = groups;
    }
}

fn show_light_explorer_emissives(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
    needle: &str,
) {
    let rows = state.light_explorer.emissives.clone();
    let filtered: Vec<_> = rows
        .iter()
        .filter(|r| needle.is_empty() || r.go_name.to_ascii_lowercase().contains(needle))
        .collect();
    if filtered.is_empty() {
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
                ui.label(RichText::new(hdr).size(10.5).strong().color(theme.text_3));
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

    let snap = state.frame_debugger_snapshot.clone();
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
                                let pass_events: Vec<&frame_debugger::FrameDebugDrawEvent> = snap
                                    .events
                                    .iter()
                                    .filter(|e| e.pass_index == pass.pass_index)
                                    .collect();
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
                                    if ui
                                        .selectable_label(
                                            is_sel,
                                            RichText::new(label).size(10.5).monospace().color(col),
                                        )
                                        .clicked()
                                    {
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
    let clip_length = (clip_raw
        .get("length")
        .and_then(|v| v.as_f64())
        .unwrap_or(1.0) as f32)
        .max(0.05);
    let sample_rate = (clip_raw
        .get("sampleRate")
        .and_then(|v| v.as_f64())
        .unwrap_or(60.0) as f32)
        .max(1.0);
    let loop_time_val = clip_raw
        .get("loopTime")
        .and_then(|v| v.as_bool())
        .unwrap_or(true);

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
                for p in &clips {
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

        if !clip_raw.is_null() && !state.animation_clip_path.is_empty() {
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

    let mut commit_curve: Option<(usize, Vec<(f32, f32)>, &'static str)> = None;

    ui.columns(2, |cols| {
        // Left: Property Tracks List + Add Curve
        egui::ScrollArea::vertical()
            .id_salt("anim_curves_list")
            .show(&mut cols[0], |ui| {
                egui::Frame::NONE
                    .inner_margin(Margin::same(8))
                    .show(ui, |ui| {
                        section_heading(
                            ui,
                            &theme,
                            &format!(
                                "Properties ({}) · {:.2}s @ {:.0} fps",
                                curves.len(),
                                clip_length,
                                sample_rate
                            ),
                        );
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

        // Right: Dopesheet OR Curves Editor
        egui::ScrollArea::vertical()
            .id_salt("anim_curve_editor")
            .show(&mut cols[1], |ui| {
                egui::Frame::NONE
                    .inner_margin(Margin::same(8))
                    .show(ui, |ui| {
                        // Interactive Time Ruler + Playhead Scrubber
                        let ruler_w = ui.available_width().max(180.0);
                        let (ruler_rect, ruler_resp) =
                            ui.allocate_exact_size(vec2(ruler_w, 24.0), Sense::click_and_drag());
                        if (ruler_resp.clicked() || ruler_resp.dragged())
                            && let Some(pos) = ruler_resp.interact_pointer_pos()
                        {
                            let frac =
                                ((pos.x - ruler_rect.left()) / ruler_rect.width()).clamp(0.0, 1.0);
                            state.animation_playhead = frac * clip_length;
                            state.animation_preview_active = true;
                            need_sample_preview = true;
                        }
                        if ui.is_rect_visible(ruler_rect) {
                            let painter = ui.painter().with_clip_rect(ruler_rect);
                            painter.rect_filled(ruler_rect, CornerRadius::same(3), theme.chrome);
                            let ticks = 10;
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
                                        pos2(x + 2.0, ruler_rect.top() + 8.0),
                                        Align2::LEFT_CENTER,
                                        format!("{:.2}s", frac * clip_length),
                                        FontId::monospace(8.5),
                                        theme.text_3,
                                    );
                                }
                            }
                            let ph_x = ruler_rect.left()
                                + (state.animation_playhead / clip_length).clamp(0.0, 1.0)
                                    * ruler_rect.width();
                            painter.line_segment(
                                [
                                    pos2(ph_x, ruler_rect.top()),
                                    pos2(ph_x, ruler_rect.bottom()),
                                ],
                                Stroke::new(2.0, theme.sem_err),
                            );
                        }

                        ui.add_space(6.0);

                        if !state.animation_mode_curves {
                            // ── Dopesheet View ───────────────────────────────────────
                            let row_h = 22.0;
                            let sheet_h = (curves.len().max(1) as f32 * row_h + 12.0).max(96.0);
                            let (sheet_rect, sheet_resp) = ui.allocate_exact_size(
                                vec2(ruler_w, sheet_h),
                                Sense::click_and_drag(),
                            );
                            let painter = ui.painter().with_clip_rect(sheet_rect);
                            painter.rect(
                                sheet_rect,
                                CornerRadius::same(4),
                                theme.input,
                                Stroke::new(1.0, theme.border),
                                egui::StrokeKind::Inside,
                            );

                            for (ci, curve) in curves.iter().enumerate() {
                                let y0 = sheet_rect.top() + 4.0 + ci as f32 * row_h;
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
                                        + (*t / clip_length).clamp(0.0, 1.0) * sheet_rect.width();
                                    let is_sel = state.animation_selected_key == Some((ci, ki));
                                    let r = 4.5_f32;
                                    let diamond = vec![
                                        pos2(kx, cy - r),
                                        pos2(kx + r, cy),
                                        pos2(kx, cy + r),
                                        pos2(kx - r, cy),
                                    ];
                                    painter.add(egui::Shape::convex_polygon(
                                        diamond,
                                        if is_sel { theme.sem_warn } else { theme.sem_z },
                                        Stroke::new(1.0, theme.text),
                                    ));
                                }
                            }

                            // Playhead vertical bar over dopesheet
                            let ph_x = sheet_rect.left()
                                + (state.animation_playhead / clip_length).clamp(0.0, 1.0)
                                    * sheet_rect.width();
                            painter.line_segment(
                                [
                                    pos2(ph_x, sheet_rect.top()),
                                    pos2(ph_x, sheet_rect.bottom()),
                                ],
                                Stroke::new(1.5, theme.sem_err),
                            );

                            // Click / Drag diamond to select or move keyframe
                            if sheet_resp.clicked()
                                && let Some(pp) = sheet_resp.interact_pointer_pos()
                            {
                                let mut hit = None;
                                for (ci, curve) in curves.iter().enumerate() {
                                    let cy =
                                        sheet_rect.top() + 4.0 + ci as f32 * row_h + row_h * 0.5;
                                    for (ki, (t, _)) in curve.keys.iter().enumerate() {
                                        let kx = sheet_rect.left()
                                            + (*t / clip_length).clamp(0.0, 1.0)
                                                * sheet_rect.width();
                                        if (pp.x - kx).abs() <= 7.0 && (pp.y - cy).abs() <= 8.0 {
                                            hit = Some((ci, ki));
                                            break;
                                        }
                                    }
                                    if hit.is_some() {
                                        break;
                                    }
                                }
                                state.animation_selected_key = hit;
                                if let Some((ci, _)) = hit {
                                    state.animation_selected_curve = ci;
                                }
                            } else if sheet_resp.drag_stopped()
                                && let Some((ci, ki)) = state.animation_selected_key
                                && let Some(pp) = sheet_resp.interact_pointer_pos()
                                && let Some(curve) = curves.get(ci)
                                && ki < curve.keys.len()
                            {
                                let new_t = (((pp.x - sheet_rect.left()) / sheet_rect.width())
                                    .clamp(0.0, 1.0))
                                    * clip_length;
                                let mut keys = curve.keys.clone();
                                keys[ki].0 = new_t;
                                commit_curve = Some((ci, keys, "Move Animation Keyframe"));
                            } else if sheet_resp.double_clicked()
                                && let Some(curve) = curves.get(state.animation_selected_curve)
                            {
                                let mut keys = curve.keys.clone();
                                let val = keys.last().map(|(_, v)| *v).unwrap_or(0.0);
                                keys.push((state.animation_playhead, val));
                                commit_curve = Some((
                                    state.animation_selected_curve,
                                    keys,
                                    "Insert Animation Keyframe",
                                ));
                            }

                            ui.add_space(6.0);
                            ui.horizontal(|ui| {
                                if ui.small_button("+ Add Key at Playhead").clicked()
                                    && let Some(curve) = curves.get(state.animation_selected_curve)
                                {
                                    let mut keys = curve.keys.clone();
                                    keys.push((state.animation_playhead, new_key_v));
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
                                    let mut keys = curve.keys.clone();
                                    keys.remove(ki);
                                    state.animation_selected_key = None;
                                    commit_curve = Some((ci, keys, "Delete Animation Keyframe"));
                                }
                            });
                        } else {
                            // ── Curves View ──────────────────────────────────────────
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

                            let mut edited_keys = curve.keys.clone();
                            let mut changed = false;
                            let mut remove_idx: Option<usize> = None;

                            egui::Grid::new("anim_keys_grid")
                                .num_columns(4)
                                .striped(true)
                                .spacing([10.0, 4.0])
                                .show(ui, |ui| {
                                    ui.label(RichText::new("#").size(10.5).color(theme.text_3));
                                    ui.label(
                                        RichText::new("Time (s)").size(10.5).color(theme.text_3),
                                    );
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
                                            .add(
                                                egui::DragValue::new(v).speed(0.05).max_decimals(3),
                                            )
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
                                commit_curve = Some((
                                    state.animation_selected_curve,
                                    edited_keys,
                                    "Edit Animation Keyframes",
                                ));
                            }
                        }
                    });
            });
    });

    if let Some((ci, mut edited_keys, label)) = commit_curve
        && let Some(curve) = curves.get(ci)
    {
        edited_keys.sort_by(|a, b| a.0.partial_cmp(&b.0).unwrap_or(std::cmp::Ordering::Equal));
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

    let mixer_names: Vec<String> = state
        .audio_mixer_state
        .mixers
        .iter()
        .map(|m| m.name.clone())
        .collect();
    let sel_idx = state
        .audio_mixer_state
        .selected_mixer_idx
        .min(mixer_names.len().saturating_sub(1));

    panel_header(ui, &theme, "Audio Mixer", |ui| {
        if !mixer_names.is_empty() {
            egui::ComboBox::from_id_salt("audio_mixer_select")
                .selected_text(&mixer_names[sel_idx])
                .width(140.0)
                .show_ui(ui, |ui| {
                    for (i, nm) in mixer_names.iter().enumerate() {
                        if ui.selectable_label(sel_idx == i, nm).clicked() {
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

    egui::ScrollArea::vertical()
        .id_salt("audio_mixer_scroll")
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(10))
                .show(ui, |ui| {
                    section_heading(ui, &theme, "Mixer Strips & Live VU Meters");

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
                                        ui.set_width(98.0);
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
                                    let mixer_path = mixer.path.clone();
                                    let mixer_name = mixer.name.clone();
                                    let any_solo = mixer.groups.iter().any(|g| g.solo);
                                    for group in &mut mixer.groups {
                                        let effective_audible =
                                            !group.muted && (!any_solo || group.solo);
                                        let mut grp_changed = false;
                                        egui::Frame::NONE
                                            .fill(theme.panel_alt)
                                            .stroke(Stroke::new(1.0, theme.border))
                                            .corner_radius(theme.small_radius())
                                            .inner_margin(Margin::same(8))
                                            .show(ui, |ui| {
                                                ui.set_width(98.0);
                                                ui.vertical_centered(|ui| {
                                                    ui.label(
                                                        RichText::new(&group.name)
                                                            .size(11.5)
                                                            .strong()
                                                            .color(theme.text),
                                                    );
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

                    // Snapshots row (when a mixer asset has snapshots)
                    if let Some(mixer) = state.audio_mixer_state.mixers.get(sel_idx).cloned()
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

                    // Live Scene AudioSources table
                    ui.add_space(12.0);
                    section_heading(ui, &theme, "Scene AudioSources");
                    let sources = state.audio_mixer_state.sources.clone();
                    if sources.is_empty() {
                        ui.label(
                            RichText::new("No AudioSource components found in open scenes.")
                                .size(11.0)
                                .color(theme.text_3),
                        );
                    } else {
                        egui::Grid::new("audio_sources_grid")
                            .num_columns(7)
                            .striped(true)
                            .spacing([10.0, 4.0])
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
                                        RichText::new(hdr).size(10.5).strong().color(theme.text_3),
                                    );
                                }
                                ui.end_row();
                                for row in &sources {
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
                                        .color(
                                            if row.is_playing {
                                                theme.sem_ok
                                            } else {
                                                theme.text_3
                                            },
                                        ),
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

fn vertical_db_fader(ui: &mut Ui, theme: &Theme, db: &mut f32, audible: bool) -> bool {
    let min_db = -80.0_f32;
    let max_db = 6.0_f32;
    let prev = *db;
    let size = vec2(28.0, 124.0);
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
        let track = Rect::from_center_size(rect.center(), vec2(8.0, rect.height() - 8.0));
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

        let zero_frac = (0.0 - min_db) / (max_db - min_db);
        let zero_y = track.bottom() - track.height() * zero_frac;
        painter.line_segment(
            [
                pos2(rect.left() + 2.0, zero_y),
                pos2(rect.right() - 2.0, zero_y),
            ],
            Stroke::new(1.0, theme.border_strong),
        );

        let thumb_y = track.bottom() - fill_h;
        let thumb = Rect::from_center_size(pos2(rect.center().x, thumb_y), vec2(22.0, 8.0));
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
    resp.on_hover_text("Drag to adjust volume (-80..+6 dB). Double-click to reset to 0 dB.");
    (*db - prev).abs() > 1e-4
}

fn stereo_vu_meter(ui: &mut Ui, theme: &Theme, peak_l: f32, peak_r: f32) {
    let (rect, _) = ui.allocate_exact_size(vec2(14.0, 124.0), Sense::hover());
    if !ui.is_rect_visible(rect) {
        return;
    }
    let painter = ui.painter();
    painter.rect_filled(rect, CornerRadius::same(2), theme.input);
    let inner = rect.shrink(1.5);
    let bar_w = (inner.width() - 2.0) * 0.5;
    for (ci, peak) in [peak_l, peak_r].iter().enumerate() {
        let db = if *peak > 1e-4 {
            20.0 * peak.log10()
        } else {
            -80.0
        };
        let frac = ((db + 80.0) / 86.0).clamp(0.0, 1.0);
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
            painter.rect_filled(
                Rect::from_min_max(
                    pos2(x0, inner.bottom() - h),
                    pos2(x0 + bar_w, inner.bottom()),
                ),
                CornerRadius::same(1),
                col,
            );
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
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            if ui.small_button("Refresh").clicked() {
                bridge.request_native(NativeGuiRequest::NavMeshState);
            }
            let badge = if state.nav_state.has_data {
                format!(
                    "{} tiles · {} tris",
                    state.nav_state.tile_count, state.nav_state.triangle_count
                )
            } else {
                "No NavMesh".into()
            };
            ui.label(RichText::new(badge).size(10.5).color(theme.text_3));
        });
    });

    egui::ScrollArea::vertical()
        .id_salt("navigation_scroll")
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(10))
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 6.0;
                    match state.nav_state.active_tab {
                        0 => show_navigation_bake_tab(ui, &theme, state, bridge),
                        1 => show_navigation_object_tab(ui, &theme, state, bridge),
                        _ => show_navigation_areas_tab(ui, &theme, state, bridge),
                    }
                });
        });
}

fn show_navigation_bake_tab(
    ui: &mut Ui,
    theme: &Theme,
    state: &mut EditorState,
    bridge: &EditorBridge,
) {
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

    ui.add_space(8.0);
    ui.separator();
    ui.horizontal(|ui| {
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

    if state.nav_state.has_data {
        ui.add_space(6.0);
        ui.label(
            RichText::new(format!(
                "Baked NavMesh · {} tile(s), {} polys, {} triangles, {} vertices ({} sources)",
                state.nav_state.tile_count,
                state.nav_state.polygon_count,
                state.nav_state.triangle_count,
                state.nav_state.vertex_count,
                state.nav_state.source_count,
            ))
            .size(10.5)
            .color(theme.sem_ok),
        );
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
                let areas = state.nav_state.areas.clone();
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
    let mut areas = state.nav_state.areas.clone();
    let show_count = areas.len().min(12);

    egui::Grid::new("nav_areas_grid")
        .num_columns(3)
        .striped(true)
        .spacing([12.0, 4.0])
        .show(ui, |ui| {
            ui.label(RichText::new("Index").size(10.5).color(theme.text_3));
            ui.label(RichText::new("Name").size(10.5).color(theme.text_3));
            ui.label(RichText::new("Cost").size(10.5).color(theme.text_3));
            ui.end_row();

            for (idx, area) in areas.iter_mut().take(show_count).enumerate() {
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
                } else if ui
                    .add(egui::TextEdit::singleline(&mut area.name).desired_width(120.0))
                    .lost_focus()
                {
                    changed = true;
                }
                if ui
                    .add(
                        egui::DragValue::new(&mut area.cost)
                            .range(1.0..=1000.0)
                            .speed(0.1)
                            .max_decimals(2),
                    )
                    .changed()
                {
                    changed = true;
                }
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
    state.nav_state.areas = areas;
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
// 8. Profiler Window (Live Stacked CPU Breakdown + GPU/Render + Memory/GC + Scrubber)
// ═════════════════════════════════════════════════════════════════════════════════════════════════

const COL_PROF_RENDER: Color32 = Color32::from_rgb(86, 174, 118);
const COL_PROF_SCRIPTS: Color32 = Color32::from_rgb(80, 146, 224);
const COL_PROF_PHYSICS: Color32 = Color32::from_rgb(232, 152, 62);
const COL_PROF_ANIM: Color32 = Color32::from_rgb(184, 116, 224);
const COL_PROF_AUDIO: Color32 = Color32::from_rgb(230, 198, 72);
const COL_PROF_UI: Color32 = Color32::from_rgb(72, 198, 214);
const COL_PROF_EDITOR_UI: Color32 = Color32::from_rgb(220, 96, 120);
const COL_PROF_WAIT: Color32 = Color32::from_rgb(108, 116, 128);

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
        if widgets::toolbar_text_btn(
            ui,
            &theme,
            state.profiler_deep_profile,
            "Deep Profile",
            "Collect per-subsystem CPU phase timings (zero overhead when closed/off)",
        )
        .clicked()
        {
            state.profiler_deep_profile = !state.profiler_deep_profile;
        }
        if ui.small_button("Clear").clicked() {
            state.profiler_history.clear();
            state.profiler_selected_idx = None;
        }
        if !state.profiler_history.is_empty() {
            let max_i = state.profiler_history.len() - 1;
            let cur = state.profiler_selected_idx.unwrap_or(max_i);
            if ui.small_button("<").clicked() {
                state.profiler_selected_idx = Some(cur.saturating_sub(1));
            }
            if ui.small_button(">").clicked() {
                state.profiler_selected_idx = Some((cur + 1).min(max_i));
            }
            if state.profiler_selected_idx.is_some() && ui.small_button("Live").clicked() {
                state.profiler_selected_idx = None;
            }
        }
        if ui.small_button("Sample").clicked() {
            bridge.request_native(NativeGuiRequest::RuntimeStats);
        }
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            ui.label(
                RichText::new(format!(
                    "{:.1} FPS · {:.2} ms · {}/240",
                    state.fps_smoothed,
                    state.frame_ms_smoothed,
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
                    // Stacked series legend
                    ui.horizontal_wrapped(|ui| {
                        ui.spacing_mut().item_spacing.x = 10.0;
                        legend_dot(ui, COL_PROF_RENDER, "Rendering");
                        legend_dot(ui, COL_PROF_SCRIPTS, "Scripts");
                        legend_dot(ui, COL_PROF_PHYSICS, "Physics");
                        legend_dot(ui, COL_PROF_ANIM, "Animation");
                        legend_dot(ui, COL_PROF_AUDIO, "Audio");
                        legend_dot(ui, COL_PROF_UI, "UI");
                        legend_dot(ui, COL_PROF_EDITOR_UI, "Editor UI");
                        legend_dot(ui, COL_PROF_WAIT, "Wait/Other");
                    });
                    ui.add_space(4.0);

                    // Rolling 240-frame stacked CPU timeline
                    paint_profiler_timeline(ui, &theme, state);

                    ui.add_space(10.0);

                    let sample: ProfilerSample = state
                        .profiler_selected_idx
                        .and_then(|i| state.profiler_history.get(i))
                        .or_else(|| state.profiler_history.back())
                        .cloned()
                        .unwrap_or_else(|| ProfilerSample {
                            fps: state.fps_smoothed,
                            frame_ms: state.frame_ms_smoothed,
                            ui_ms: state.ui_ms_smoothed,
                            scripts_ms: state.runtime_stats.cpu_scripts_ms,
                            physics_ms: state.runtime_stats.cpu_physics_ms,
                            rendering_ms: state.runtime_stats.cpu_rendering_ms,
                            animation_ms: state.runtime_stats.cpu_animation_ms,
                            audio_ms: state.runtime_stats.cpu_audio_ms,
                            canvas_ui_ms: state.runtime_stats.cpu_ui_ms,
                            wait_ms: state.runtime_stats.cpu_wait_ms,
                            render_thread_ms: state.native_render_stats.render_thread_ms,
                            draw_calls: state.runtime_stats.draw_calls,
                            batches: state.runtime_stats.batches,
                            set_pass_calls: state.runtime_stats.set_pass_calls,
                            triangles: state.runtime_stats.triangles,
                            vertices: state.runtime_stats.vertices,
                            memory_mb: state.runtime_stats.managed_heap_mb as f32,
                            native_memory_mb: state.runtime_stats.native_memory_mb as f32,
                            gc_reserved_mb: state.runtime_stats.gc_reserved_mb as f32,
                            gc_alloc_bytes: state.runtime_stats.gc_alloc_bytes_frame,
                        });

                    let stats = &state.runtime_stats;
                    let total_ms = sample.frame_ms.max(0.01);
                    let accounted = sample.rendering_ms
                        + sample.scripts_ms
                        + sample.physics_ms
                        + sample.animation_ms
                        + sample.audio_ms
                        + sample.canvas_ui_ms
                        + sample.ui_ms;
                    let wait_ms = (sample.frame_ms - accounted).max(sample.wait_ms).max(0.0);

                    ui.columns(2, |cols| {
                        // Left column: CPU Breakdown + GPU & Rendering
                        egui::Frame::NONE
                            .fill(theme.panel_alt)
                            .stroke(Stroke::new(1.0, theme.border))
                            .corner_radius(theme.small_radius())
                            .inner_margin(Margin::same(10))
                            .show(&mut cols[0], |ui| {
                                section_heading(ui, &theme, "CPU Frame Breakdown");
                                for (lbl, ms, col) in [
                                    ("Rendering", sample.rendering_ms, COL_PROF_RENDER),
                                    ("Scripts", sample.scripts_ms, COL_PROF_SCRIPTS),
                                    ("Physics", sample.physics_ms, COL_PROF_PHYSICS),
                                    ("Animation", sample.animation_ms, COL_PROF_ANIM),
                                    ("Audio", sample.audio_ms, COL_PROF_AUDIO),
                                    ("Canvas / UI", sample.canvas_ui_ms, COL_PROF_UI),
                                    ("Editor UI", sample.ui_ms, COL_PROF_EDITOR_UI),
                                    ("Wait / Other", wait_ms, COL_PROF_WAIT),
                                ] {
                                    profiler_bar_row(ui, &theme, lbl, ms, total_ms, col);
                                }
                                ui.add_space(4.0);
                                kv_row(
                                    ui,
                                    &theme,
                                    "Render Thread",
                                    &format!("{:.2} ms", sample.render_thread_ms),
                                );
                            });

                        cols[0].add_space(8.0);
                        egui::Frame::NONE
                            .fill(theme.panel_alt)
                            .stroke(Stroke::new(1.0, theme.border))
                            .corner_radius(theme.small_radius())
                            .inner_margin(Margin::same(10))
                            .show(&mut cols[0], |ui| {
                                section_heading(ui, &theme, "GPU & Rendering");
                                kv_row(ui, &theme, "Draw Calls", &sample.draw_calls.to_string());
                                kv_row(ui, &theme, "Batches", &sample.batches.to_string());
                                kv_row(
                                    ui,
                                    &theme,
                                    "SetPass Calls",
                                    &sample.set_pass_calls.to_string(),
                                );
                                kv_row(ui, &theme, "Triangles", &format_count(sample.triangles));
                                kv_row(ui, &theme, "Vertices", &format_count(sample.vertices));
                                kv_row(
                                    ui,
                                    &theme,
                                    "Render / Shadow Passes",
                                    &format!(
                                        "{} / {}",
                                        state.native_render_stats.render_passes,
                                        state.native_render_stats.shadow_passes
                                    ),
                                );
                            });

                        // Right column: Memory & GC + Scene & Audio
                        egui::Frame::NONE
                            .fill(theme.panel_alt)
                            .stroke(Stroke::new(1.0, theme.border))
                            .corner_radius(theme.small_radius())
                            .inner_margin(Margin::same(10))
                            .show(&mut cols[1], |ui| {
                                section_heading(ui, &theme, "Memory & GC");
                                kv_row(
                                    ui,
                                    &theme,
                                    "Managed Heap Used",
                                    &format!("{:.2} MB", sample.memory_mb),
                                );
                                kv_row(
                                    ui,
                                    &theme,
                                    "GC Reserved",
                                    &format!("{:.2} MB", sample.gc_reserved_mb),
                                );
                                kv_row(
                                    ui,
                                    &theme,
                                    "Native Working Set",
                                    &format!("{:.1} MB", sample.native_memory_mb),
                                );
                                kv_row(
                                    ui,
                                    &theme,
                                    "GC Alloc / Frame",
                                    &format!("{:.1} KB", sample.gc_alloc_bytes as f64 / 1024.0),
                                );
                                kv_row(
                                    ui,
                                    &theme,
                                    "GC Collections",
                                    &format!(
                                        "G0:{}  G1:{}  G2:{}",
                                        stats.gc_gen0, stats.gc_gen1, stats.gc_gen2
                                    ),
                                );
                            });

                        cols[1].add_space(8.0);
                        egui::Frame::NONE
                            .fill(theme.panel_alt)
                            .stroke(Stroke::new(1.0, theme.border))
                            .corner_radius(theme.small_radius())
                            .inner_margin(Margin::same(10))
                            .show(&mut cols[1], |ui| {
                                section_heading(ui, &theme, "Scene & Audio");
                                kv_row(
                                    ui,
                                    &theme,
                                    "GameObjects",
                                    &stats.game_object_count.to_string(),
                                );
                                kv_row(
                                    ui,
                                    &theme,
                                    "Active Cameras",
                                    &stats.active_camera_count.to_string(),
                                );
                                kv_row(
                                    ui,
                                    &theme,
                                    "Rigidbodies (3D / 2D)",
                                    &format!(
                                        "{} / {}",
                                        stats.rigidbody_count, stats.rigidbody2d_count
                                    ),
                                );
                                kv_row(
                                    ui,
                                    &theme,
                                    "AudioSources (Active / Playing)",
                                    &format!(
                                        "{} / {}",
                                        stats.active_audio_source_count,
                                        stats.playing_audio_source_count
                                    ),
                                );
                                kv_row(ui, &theme, "Frame Count", &stats.frame_count.to_string());
                            });
                    });
                });
        });
}

fn profiler_bar_row(
    ui: &mut Ui,
    theme: &Theme,
    label: &str,
    ms: f32,
    total_ms: f32,
    color: Color32,
) {
    let pct = (ms / total_ms.max(0.01) * 100.0).clamp(0.0, 100.0);
    ui.horizontal(|ui| {
        let (dot_r, _) = ui.allocate_exact_size(vec2(8.0, 8.0), Sense::hover());
        ui.painter().circle_filled(dot_r.center(), 3.5, color);
        ui.label(RichText::new(label).size(10.5).color(theme.text_2));
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            ui.label(
                RichText::new(format!("{ms:.2} ms ({pct:4.1}%)"))
                    .size(10.0)
                    .monospace()
                    .color(theme.text),
            );
            let (bar_r, _) = ui.allocate_exact_size(vec2(64.0, 7.0), Sense::hover());
            let painter = ui.painter();
            painter.rect_filled(bar_r, CornerRadius::same(2), theme.input);
            let fw = bar_r.width() * (pct / 100.0);
            if fw > 0.5 {
                painter.rect_filled(
                    Rect::from_min_size(bar_r.min, vec2(fw, bar_r.height())),
                    CornerRadius::same(2),
                    color,
                );
            }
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

    let max_ms = state
        .profiler_history
        .iter()
        .map(|s| s.frame_ms.max(s.ui_ms))
        .fold(40.0_f32, f32::max);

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
    let bar_w = step_x.max(1.5);

    let mut total_pts: Vec<Pos2> = Vec::with_capacity(n);
    for (i, s) in state.profiler_history.iter().enumerate() {
        let x = offset_x + (i as f32) * step_x;
        let mut base_y = plot.bottom();
        let accounted = s.rendering_ms
            + s.scripts_ms
            + s.physics_ms
            + s.animation_ms
            + s.audio_ms
            + s.canvas_ui_ms
            + s.ui_ms;
        let wait_ms = (s.frame_ms - accounted).max(s.wait_ms).max(0.0);
        for (val, col) in [
            (s.rendering_ms, COL_PROF_RENDER),
            (s.scripts_ms, COL_PROF_SCRIPTS),
            (s.physics_ms, COL_PROF_PHYSICS),
            (s.animation_ms, COL_PROF_ANIM),
            (s.audio_ms, COL_PROF_AUDIO),
            (s.canvas_ui_ms, COL_PROF_UI),
            (s.ui_ms, COL_PROF_EDITOR_UI),
            (wait_ms, COL_PROF_WAIT),
        ] {
            let dh = (val / max_ms).clamp(0.0, 1.0) * plot.height();
            if dh > 0.3 {
                let top_y = (base_y - dh).max(plot.top());
                painter.line_segment([pos2(x, base_y), pos2(x, top_y)], Stroke::new(bar_w, col));
                base_y = top_y;
            }
        }
        let fy = plot.bottom() - (s.frame_ms / max_ms).clamp(0.0, 1.0) * plot.height();
        total_pts.push(pos2(x, fy));
    }

    painter.add(egui::Shape::line(total_pts, Stroke::new(1.4, theme.text)));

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
            Stroke::new(1.4, theme.sem_warn),
        );
        if let Some(s) = state.profiler_history.get(sel) {
            let label = format!(
                "Frame #{} · {:.1} FPS · {:.2}ms (Render {:.2}ms · Scripts {:.2}ms · UI {:.2}ms)",
                sel + 1,
                s.fps,
                s.frame_ms,
                s.rendering_ms,
                s.scripts_ms,
                s.ui_ms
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

pub(crate) fn panel_header(ui: &mut Ui, theme: &Theme, title: &str, content: impl FnOnce(&mut Ui)) {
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

pub(crate) fn section_heading(ui: &mut Ui, theme: &Theme, text: &str) {
    ui.label(RichText::new(text).size(11.5).strong().color(theme.text));
    ui.separator();
}

pub(crate) fn kv_row(ui: &mut Ui, theme: &Theme, k: &str, v: &str) {
    ui.horizontal(|ui| {
        ui.label(RichText::new(k).size(11.0).color(theme.text_2));
        ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
            ui.label(RichText::new(v).size(11.0).monospace().color(theme.text));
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
        ui.label(RichText::new(label).size(10.0));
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
