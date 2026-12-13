//! Unity-style Project Settings window (Tags & Layers, Physics / Physics 2D with interactive
//! triangular Layer Collision Matrix, Quality, Player, Graphics & Lighting, Time, Audio,
//! Script Execution Order, Editor) and Theme Preferences (`Noir`, `Slate`, `Classic`, `Light`).

use crate::{
    bridge::{EditorBridge, NativeGuiCommand, RefreshFlags},
    state::{EditorState, ProjectSettingsSection},
    theme::{Theme, ThemePreset, ThemeSpec},
    widgets::{self, IconKind},
};
use egui::{Color32, CornerRadius, FontId, Margin, RichText, Sense, Stroke, Ui, vec2};
use serde_json::{Value, json};
use std::path::PathBuf;

fn category_icon(section: ProjectSettingsSection) -> IconKind {
    use ProjectSettingsSection::*;
    match section {
        Audio => IconKind::Audio,
        Physics | Physics2D => IconKind::Cube,
        Editor => IconKind::Layout,
        Player => IconKind::Game,
        ScriptExecutionOrder => IconKind::Script,
        Graphics => IconKind::Light,
        Quality => IconKind::Star,
        Time => IconKind::Progress,
        TagsAndLayers => IconKind::Layers,
        Input => IconKind::MoveTool,
        Memory => IconKind::Profiler,
        Vfx => IconKind::Effects,
        VersionControl => IconKind::Asset,
        Navigation => IconKind::Navigation,
        Theme => IconKind::Settings,
    }
}

fn matches_section(section: ProjectSettingsSection, query: &str) -> bool {
    use ProjectSettingsSection::*;
    if query.is_empty() || section.display_name().to_ascii_lowercase().contains(query) {
        return true;
    }
    match section {
        Player=>"android ios macos linux webgl server windows scripting defines version company resolution color space fullscreen",
        Editor => "enter play mode reload domain scene ram cache shader async compilation",
        Audio=>"volume voices sound speaker doppler",
        Time=>"fixed timestep scale particle",
        Graphics=>"ambient fog lighting",
        Input=>"axes button keys sensitivity",
        Physics|Physics2D=>"gravity collision layer",
        TagsAndLayers=>"sorting layers",
        _=>""
    }.contains(query)
}

pub fn show(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge) {
    let theme = state.theme.clone();
    let wide = ui.available_width() >= 520.;
    if wide {
        egui::Panel::left("project_settings_sidebar")
            .exact_size(204.)
            .resizable(false)
            .frame(
                egui::Frame::NONE
                    .fill(theme.panel_alt)
                    .inner_margin(Margin::same(8)),
            )
            .show(ui, |ui| {
                widgets::search_field(ui, &theme, &mut state.settings_search, "Find settings");
                ui.add_space(4.);
                let q = state.settings_search.trim().to_ascii_lowercase();
                egui::ScrollArea::vertical()
                    .id_salt("project_settings_nav_scroll")
                    .show(ui, |ui| {
                        ui.spacing_mut().item_spacing.y = 2.;
                        let mut found = false;
                        for section in ProjectSettingsSection::ALL {
                            if !matches_section(section, &q) {
                                continue;
                            }
                            if !found && !matches_section(state.settings_active_section, &q) {
                                state.settings_active_section = section;
                            }
                            found = true;
                            if super::build_profiles::nav_item(
                                ui,
                                &theme,
                                category_icon(section),
                                section.display_name(),
                                state.settings_active_section == section,
                            ) {
                                state.settings_active_section = section;
                            }
                        }
                        if !found {
                            ui.label("No matching settings");
                        }
                    });
            });
    }
    egui::CentralPanel::default()
        .frame(
            egui::Frame::NONE
                .fill(theme.panel)
                .inner_margin(Margin::same(14)),
        )
        .show(ui, |ui| {
            egui::ScrollArea::vertical()
                .id_salt(("project_settings_body", state.settings_active_section as u8))
                .auto_shrink([false, false])
                .show(ui, |ui| {
                    ui.spacing_mut().item_spacing.y = 8.0;
                    ui.set_max_width(ui.available_width().min(780.));
                    ui.horizontal(|ui| {
                        let section = state.settings_active_section;
                        widgets::icon_widget(ui, 18., category_icon(section), theme.sem_prefab);
                        if wide {
                            ui.label(
                                RichText::new(section.display_name())
                                    .size(16.)
                                    .strong()
                                    .color(theme.text),
                            );
                        } else {
                            egui::ComboBox::from_id_salt("section")
                                .width((ui.available_width() - 36.).clamp(65., 220.))
                                .icon(widgets::combo_arrow)
                                .truncate()
                                .selected_text(section.display_name())
                                .show_ui(ui, |ui| {
                                    for section in ProjectSettingsSection::ALL {
                                        ui.selectable_value(
                                            &mut state.settings_active_section,
                                            section,
                                            section.display_name(),
                                        );
                                    }
                                });
                        }
                        if widgets::small_action(
                            ui,
                            &theme,
                            IconKind::Refresh,
                            "Reload project settings",
                            false,
                        )
                        .clicked()
                        {
                            state.settings_dirty = true;
                        }
                    });
                    if state.status.is_playing
                        && state.settings_active_section != ProjectSettingsSection::Theme
                    {
                        ui.label("Return to Edit mode to change project settings.");
                        ui.disable();
                    }
                    match state.settings_active_section {
                        ProjectSettingsSection::TagsAndLayers => {
                            show_tags_and_layers(ui, state, bridge, &theme);
                        }
                        ProjectSettingsSection::Physics => {
                            show_physics_3d(ui, state, bridge, &theme);
                        }
                        ProjectSettingsSection::Physics2D => {
                            show_physics_2d(ui, state, bridge, &theme);
                        }
                        ProjectSettingsSection::Quality => {
                            show_quality(ui, state, bridge, &theme);
                        }
                        ProjectSettingsSection::Player => {
                            show_player(ui, state, bridge, &theme);
                        }
                        ProjectSettingsSection::Graphics => {
                            show_graphics(ui, state, bridge, &theme);
                        }
                        ProjectSettingsSection::Editor => {
                            super::settings_assets::show(ui, state, bridge, &theme);
                            show_editor_shader_compilation(ui, bridge, &theme);
                        }
                        ProjectSettingsSection::ScriptExecutionOrder
                        | ProjectSettingsSection::Time
                        | ProjectSettingsSection::Audio
                        | ProjectSettingsSection::Memory
                        | ProjectSettingsSection::Input
                        | ProjectSettingsSection::VersionControl
                        | ProjectSettingsSection::Vfx
                        | ProjectSettingsSection::Navigation => {
                            super::settings_assets::show(ui, state, bridge, &theme)
                        }
                        ProjectSettingsSection::Theme => {
                            show_theme_preferences(ui, state);
                        }
                    }
                });
        });
}

// ── Theme Preferences ────────────────────────────────────────────────────────────────────────────

pub fn show_theme_preferences(ui: &mut Ui, state: &mut EditorState) {
    let theme = state.theme.clone();
    section_heading(
        ui,
        &theme,
        "Theme Preferences",
        "Switch between built-in themes, adjust corner radius, or import/export a custom JSON theme.",
    );

    // Preset cards: Noir, Slate, Classic, Light
    settings_card(ui, &theme, "Built-in Themes", |ui| {
        ui.horizontal_wrapped(|ui| {
            ui.spacing_mut().item_spacing = vec2(10.0, 10.0);
            for preset in ThemePreset::ALL {
                let preview = Theme::from_preset(preset);
                let active = state.theme.preset == Some(preset);
                let stroke = if active {
                    Stroke::new(2.0, theme.sem_prefab)
                } else {
                    Stroke::new(1.0, theme.border_strong)
                };
                let resp = egui::Frame::NONE
                    .fill(preview.panel)
                    .stroke(stroke)
                    .corner_radius(theme.corner_radius())
                    .inner_margin(Margin::same(10))
                    .show(ui, |ui| {
                        ui.set_min_width(136.0);
                        ui.vertical(|ui| {
                            ui.spacing_mut().item_spacing.y = 6.0;
                            ui.horizontal(|ui| {
                                ui.label(
                                    RichText::new(preset.display_name())
                                        .size(12.5)
                                        .strong()
                                        .color(preview.text),
                                );
                                if active {
                                    ui.with_layout(
                                        egui::Layout::right_to_left(egui::Align::Center),
                                        |ui| {
                                            ui.label(
                                                RichText::new("Active")
                                                    .size(9.5)
                                                    .strong()
                                                    .color(preview.sem_prefab),
                                            );
                                        },
                                    );
                                }
                            });
                            // Mini swatch strip
                            ui.horizontal(|ui| {
                                ui.spacing_mut().item_spacing.x = 4.0;
                                for swatch in [
                                    preview.bg,
                                    preview.chrome,
                                    preview.elevated,
                                    preview.sem_prefab,
                                    preview.sem_x,
                                    preview.sem_y,
                                    preview.sem_z,
                                ] {
                                    let (r, _) =
                                        ui.allocate_exact_size(vec2(14.0, 14.0), Sense::hover());
                                    ui.painter().rect(
                                        r,
                                        CornerRadius::same(3),
                                        swatch,
                                        Stroke::new(0.8, preview.border_strong),
                                        egui::StrokeKind::Inside,
                                    );
                                }
                            });
                        });
                    })
                    .response
                    .interact(Sense::click());
                if resp.clicked() {
                    state.set_theme_preset(preset);
                    state.toast(format!("Switched theme to {}", preset.display_name()));
                }
            }
        });
    });

    // Corner radius slider (2..=10)
    settings_card(ui, &theme, "Geometry & Controls", |ui| {
        let mut radius = state.theme.radius;
        widgets::property_row(ui, &theme, "Corner Radius", false, |ui| {
            if ui
                .add(
                    egui::Slider::new(&mut radius, 2.0..=10.0)
                        .suffix(" px")
                        .max_decimals(1),
                )
                .changed()
            {
                let mut spec = (*state.theme.spec).clone();
                spec.radius = radius;
                state.theme = Theme::from_spec(spec);
                state.theme_dirty = true;
            }
        });
    });

    // Load / Export custom JSON theme
    settings_card(ui, &theme, "Custom JSON Theme", |ui| {
        ui.spacing_mut().item_spacing.y = 6.0;
        widgets::property_row(ui, &theme, "Theme File Path", false, |ui| {
            ui.add(
                egui::TextEdit::singleline(&mut state.theme_custom_path)
                    .desired_width(f32::INFINITY)
                    .font(FontId::monospace(11.0)),
            );
        });
        ui.horizontal(|ui| {
            if ui
                .add(
                    egui::Button::new(RichText::new("Load JSON").size(11.5).color(theme.text))
                        .fill(theme.elevated)
                        .stroke(Stroke::new(1.0, theme.border_strong))
                        .corner_radius(theme.small_radius()),
                )
                .clicked()
            {
                let path = PathBuf::from(state.theme_custom_path.trim());
                match ThemeSpec::load_from_file(&path) {
                    Ok(spec) => {
                        let name = spec.name.clone();
                        state.theme = Theme::from_spec(spec);
                        state.theme_dirty = true;
                        state.toast(format!("Loaded theme \"{name}\""));
                    }
                    Err(err) => {
                        state.toast(format!("Failed to load theme: {err}"));
                    }
                }
            }
            if ui
                .add(
                    egui::Button::new(RichText::new("Export JSON").size(11.5).color(theme.text))
                        .fill(theme.elevated)
                        .stroke(Stroke::new(1.0, theme.border_strong))
                        .corner_radius(theme.small_radius()),
                )
                .clicked()
            {
                let path = PathBuf::from(state.theme_custom_path.trim());
                match state.theme.spec.save_to_file(&path) {
                    Ok(()) => {
                        state.toast(format!("Exported theme to {}", path.display()));
                    }
                    Err(err) => {
                        state.toast(format!("Failed to export theme: {err}"));
                    }
                }
            }
        });
    });
}

// ── Tags and Layers ──────────────────────────────────────────────────────────────────────────────

fn show_tags_and_layers(
    ui: &mut Ui,
    state: &mut EditorState,
    bridge: &EditorBridge,
    theme: &Theme,
) {
    section_heading(
        ui,
        theme,
        "Tags and Layers",
        "Manage custom GameObject Tags, User Layers, and Sorting Layers in TagManager.asset.",
    );

    let builtin_tags: Vec<String> = state
        .tags_layers_raw
        .get("tags")
        .and_then(|t| t.get("builtin"))
        .and_then(|v| v.as_array())
        .map(|arr| {
            arr.iter()
                .filter_map(|x| x.as_str().map(str::to_string))
                .collect()
        })
        .unwrap_or_else(|| {
            vec![
                "Untagged".into(),
                "Respawn".into(),
                "Finish".into(),
                "EditorOnly".into(),
                "MainCamera".into(),
                "Player".into(),
                "GameController".into(),
            ]
        });

    let custom_tags: Vec<String> = state
        .tags_layers_raw
        .get("tags")
        .and_then(|t| t.get("custom"))
        .and_then(|v| v.as_array())
        .map(|arr| {
            arr.iter()
                .filter_map(|x| x.as_str().map(str::to_string))
                .collect()
        })
        .unwrap_or_default();

    // Tags section
    settings_card(ui, theme, "Tags", |ui| {
        ui.horizontal_wrapped(|ui| {
            ui.label(RichText::new("Built-in:").size(10.5).color(theme.text_3));
            for tag in &builtin_tags {
                widgets::pill_badge(ui, theme.panel_alt, theme.text_2, theme.border, tag, true);
            }
        });
        ui.add_space(6.0);
        if custom_tags.is_empty() {
            ui.label(
                RichText::new("No custom tags defined.")
                    .size(11.0)
                    .italics()
                    .color(theme.text_3),
            );
        } else {
            for tag in &custom_tags {
                ui.horizontal(|ui| {
                    ui.label(RichText::new(tag).size(11.5).color(theme.text));
                    ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                        if ui.small_button("Remove").clicked() {
                            bridge.send_command(
                                NativeGuiCommand::TagsLayersSet {
                                    patch: json!({ "tags": { "remove": [tag] } }),
                                },
                                "Remove Tag",
                                RefreshFlags::NONE,
                            );
                        }
                    });
                });
            }
        }
        ui.add_space(6.0);
        ui.horizontal(|ui| {
            let resp = ui.add(
                egui::TextEdit::singleline(&mut state.new_tag_input)
                    .hint_text("New tag name...")
                    .desired_width(190.0),
            );
            let submit = (resp.lost_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter)))
                || ui.button("+ Add Tag").clicked();
            if submit {
                let trimmed = state.new_tag_input.trim().to_string();
                if !trimmed.is_empty() {
                    bridge.send_command(
                        NativeGuiCommand::TagsLayersSet {
                            patch: json!({ "tags": { "add": [trimmed] } }),
                        },
                        "Add Tag",
                        RefreshFlags::NONE,
                    );
                    state.new_tag_input.clear();
                }
            }
        });
    });

    // Layers 0..31 (0..7 Built-in / reserved; 8..31 editable User Layers)
    let mut layer_names = vec![String::new(); 32];
    if let Some(arr) = state
        .tags_layers_raw
        .get("layers")
        .and_then(|v| v.as_array())
    {
        for item in arr {
            if let (Some(idx), Some(name)) = (
                item.get("index").and_then(|v| v.as_i64()),
                item.get("name").and_then(|v| v.as_str()),
            ) && (0..32).contains(&idx)
            {
                layer_names[idx as usize] = name.to_string();
            }
        }
    } else {
        for (idx, name) in state.available_layers() {
            if (0..32).contains(&idx) {
                layer_names[idx as usize] = name;
            }
        }
    }

    settings_card(ui, theme, "Layers (0–31)", |ui| {
        ui.spacing_mut().item_spacing.y = 4.0;
        for (idx, server_name) in layer_names.iter().enumerate() {
            let label = if idx < 6 {
                format!("Built-in Layer {idx}")
            } else {
                format!("User Layer {idx}")
            };
            let editable = idx >= 8;
            widgets::property_row(ui, theme, &label, false, |ui| {
                if !editable {
                    let display = if server_name.is_empty() {
                        "(Reserved)".to_string()
                    } else {
                        server_name.clone()
                    };
                    ui.label(RichText::new(display).size(11.0).color(theme.text_3));
                } else {
                    let edit_id = egui::Id::NULL.with(("ps_layer_edit", idx));
                    let mut buf: String = ui
                        .data_mut(|d| d.get_temp::<String>(edit_id))
                        .unwrap_or_else(|| server_name.clone());
                    let resp = ui.add(
                        egui::TextEdit::singleline(&mut buf)
                            .desired_width(f32::INFINITY)
                            .hint_text("Unnamed"),
                    );
                    let enter = resp.has_focus() && ui.input(|i| i.key_pressed(egui::Key::Enter));
                    if (resp.lost_focus() || enter) && buf != *server_name {
                        bridge.send_command(
                            NativeGuiCommand::TagsLayersSet {
                                patch: json!({ "layers": { "set": [{ "index": idx, "name": buf.trim() }] } }),
                            },
                            "Set Layer Name",
                            RefreshFlags::NONE,
                        );
                        ui.data_mut(|d| d.remove::<String>(edit_id));
                    } else if resp.has_focus() {
                        ui.data_mut(|d| d.insert_temp(edit_id, buf));
                    } else {
                        ui.data_mut(|d| d.remove::<String>(edit_id));
                    }
                }
            });
        }
    });

    // Sorting Layers
    let sorting_layers: Vec<(String, bool, bool)> = state
        .tags_layers_raw
        .get("sortingLayers")
        .and_then(|v| v.as_array())
        .map(|arr| {
            arr.iter()
                .map(|sl| {
                    (
                        sl.get("name")
                            .and_then(|v| v.as_str())
                            .unwrap_or("Default")
                            .to_string(),
                        sl.get("builtin").and_then(|v| v.as_bool()).unwrap_or(false),
                        sl.get("locked").and_then(|v| v.as_bool()).unwrap_or(false),
                    )
                })
                .collect()
        })
        .unwrap_or_else(|| vec![("Default".into(), true, false)]);

    settings_card(ui, theme, "Sorting Layers", |ui| {
        let len = sorting_layers.len();
        for (i, (name, is_builtin, locked)) in sorting_layers.iter().enumerate() {
            ui.horizontal(|ui| {
                ui.label(
                    RichText::new(format!("{i}: {name}"))
                        .size(11.5)
                        .color(if *is_builtin {
                            theme.text_2
                        } else {
                            theme.text
                        }),
                );
                if *locked {
                    ui.label(RichText::new("(Locked)").size(10.0).color(theme.text_3));
                }
                ui.with_layout(egui::Layout::right_to_left(egui::Align::Center), |ui| {
                    if !*is_builtin && ui.small_button("×").clicked() {
                        bridge.send_command(
                            NativeGuiCommand::TagsLayersSet {
                                patch: json!({ "sortingLayers": { "remove": [name] } }),
                            },
                            "Remove Sorting Layer",
                            RefreshFlags::NONE,
                        );
                    }
                    if ui
                        .add_enabled(i + 1 < len, egui::Button::new("Dn").small())
                        .clicked()
                    {
                        let mut order: Vec<String> =
                            sorting_layers.iter().map(|s| s.0.clone()).collect();
                        order.swap(i, i + 1);
                        bridge.send_command(
                            NativeGuiCommand::TagsLayersSet {
                                patch: json!({ "sortingLayers": { "reorder": order } }),
                            },
                            "Reorder Sorting Layers",
                            RefreshFlags::NONE,
                        );
                    }
                    if ui
                        .add_enabled(i > 0, egui::Button::new("Up").small())
                        .clicked()
                    {
                        let mut order: Vec<String> =
                            sorting_layers.iter().map(|s| s.0.clone()).collect();
                        order.swap(i, i - 1);
                        bridge.send_command(
                            NativeGuiCommand::TagsLayersSet {
                                patch: json!({ "sortingLayers": { "reorder": order } }),
                            },
                            "Reorder Sorting Layers",
                            RefreshFlags::NONE,
                        );
                    }
                });
            });
        }
        ui.add_space(4.0);
        let add_sl_id = egui::Id::NULL.with("ps_new_sorting_layer");
        let mut sl_buf = ui.data_mut(|d| d.get_temp::<String>(add_sl_id).unwrap_or_default());
        ui.horizontal(|ui| {
            ui.add(
                egui::TextEdit::singleline(&mut sl_buf)
                    .hint_text("New sorting layer...")
                    .desired_width(180.0),
            );
            if ui.button("+ Add").clicked() && !sl_buf.trim().is_empty() {
                bridge.send_command(
                    NativeGuiCommand::TagsLayersSet {
                        patch: json!({ "sortingLayers": { "add": [sl_buf.trim()] } }),
                    },
                    "Add Sorting Layer",
                    RefreshFlags::NONE,
                );
                sl_buf.clear();
            }
        });
        ui.data_mut(|d| d.insert_temp(add_sl_id, sl_buf));
    });
}

// ── Physics 3D ───────────────────────────────────────────────────────────────────────────────────

fn show_physics_3d(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge, theme: &Theme) {
    section_heading(
        ui,
        theme,
        "Physics (3D)",
        "Configure PhysX gravity, solver iterations, bounce threshold, and the 3D Layer Collision Matrix.",
    );

    let p3d = state
        .physics_settings_raw
        .get("physics3d")
        .cloned()
        .unwrap_or(Value::Null);

    let mut gravity = parse_vec3(p3d.get("gravity"), [0.0, -9.81, 0.0]);
    let mut solver_iters = p3d
        .get("defaultSolverIterations")
        .and_then(|v| v.as_i64())
        .unwrap_or(6) as i32;
    let mut vel_iters = p3d
        .get("defaultSolverVelocityIterations")
        .and_then(|v| v.as_i64())
        .unwrap_or(1) as i32;
    let mut bounce_thresh = p3d
        .get("bounceThreshold")
        .and_then(|v| v.as_f64())
        .unwrap_or(2.0) as f32;
    let mut contact_offset = p3d
        .get("defaultContactOffset")
        .and_then(|v| v.as_f64())
        .unwrap_or(0.01) as f32;
    let mut sleep_thresh = p3d
        .get("sleepThreshold")
        .and_then(|v| v.as_f64())
        .unwrap_or(0.005) as f32;
    let mut hit_triggers = p3d
        .get("queriesHitTriggers")
        .and_then(|v| v.as_bool())
        .unwrap_or(true);
    let mut hit_backfaces = p3d
        .get("queriesHitBackfaces")
        .and_then(|v| v.as_bool())
        .unwrap_or(false);
    let mut auto_sync = p3d
        .get("autoSyncTransforms")
        .and_then(|v| v.as_bool())
        .unwrap_or(false);

    let mut patch = serde_json::Map::new();

    settings_card(ui, theme, "Simulation Parameters", |ui| {
        widgets::property_row(ui, theme, "Gravity", false, |ui| {
            if widgets::vec3_editor(ui, theme, &mut gravity, 0.05) {
                patch.insert("gravity".into(), json!(gravity));
            }
        });
        widgets::property_row(ui, theme, "Default Solver Iterations", false, |ui| {
            if ui
                .add(egui::DragValue::new(&mut solver_iters).range(1..=255))
                .changed()
            {
                patch.insert("defaultSolverIterations".into(), json!(solver_iters));
            }
        });
        widgets::property_row(ui, theme, "Velocity Iterations", false, |ui| {
            if ui
                .add(egui::DragValue::new(&mut vel_iters).range(1..=255))
                .changed()
            {
                patch.insert("defaultSolverVelocityIterations".into(), json!(vel_iters));
            }
        });
        widgets::property_row(ui, theme, "Bounce Threshold", false, |ui| {
            if ui
                .add(
                    egui::DragValue::new(&mut bounce_thresh)
                        .speed(0.05)
                        .range(0.0..=100.0),
                )
                .changed()
            {
                patch.insert("bounceThreshold".into(), json!(bounce_thresh));
            }
        });
        widgets::property_row(ui, theme, "Default Contact Offset", false, |ui| {
            if ui
                .add(
                    egui::DragValue::new(&mut contact_offset)
                        .speed(0.001)
                        .range(0.0001..=10.0),
                )
                .changed()
            {
                patch.insert("defaultContactOffset".into(), json!(contact_offset));
            }
        });
        widgets::property_row(ui, theme, "Sleep Threshold", false, |ui| {
            if ui
                .add(
                    egui::DragValue::new(&mut sleep_thresh)
                        .speed(0.001)
                        .range(0.0..=10.0),
                )
                .changed()
            {
                patch.insert("sleepThreshold".into(), json!(sleep_thresh));
            }
        });
        widgets::property_row(ui, theme, "Queries Hit Triggers", false, |ui| {
            if ui.checkbox(&mut hit_triggers, "").changed() {
                patch.insert("queriesHitTriggers".into(), json!(hit_triggers));
            }
        });
        widgets::property_row(ui, theme, "Queries Hit Backfaces", false, |ui| {
            if ui.checkbox(&mut hit_backfaces, "").changed() {
                patch.insert("queriesHitBackfaces".into(), json!(hit_backfaces));
            }
        });
        widgets::property_row(ui, theme, "Auto Sync Transforms", false, |ui| {
            if ui.checkbox(&mut auto_sync, "").changed() {
                patch.insert("autoSyncTransforms".into(), json!(auto_sync));
            }
        });
    });

    if !patch.is_empty() {
        apply_physics_patch(state, bridge, "physics3d", Value::Object(patch));
    }

    // Triangular Layer Collision Matrix (3D)
    let layers = state.available_layers();
    if let Some((a, b, collide)) =
        draw_layer_collision_matrix(ui, theme, "physics3d_matrix", &layers, &p3d)
    {
        apply_physics_patch(
            state,
            bridge,
            "physics3d",
            json!({
                "layerCollisions": [{ "layerA": a, "layerB": b, "collide": collide }]
            }),
        );
    }
}

// ── Physics 2D ───────────────────────────────────────────────────────────────────────────────────

fn show_physics_2d(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge, theme: &Theme) {
    section_heading(
        ui,
        theme,
        "Physics 2D",
        "Configure 2D gravity, velocity/position iterations, bounce threshold, and the 2D Layer Collision Matrix.",
    );

    let p2d = state
        .physics_settings_raw
        .get("physics2d")
        .cloned()
        .unwrap_or(Value::Null);

    let mut gravity = parse_vec2(p2d.get("gravity"), [0.0, -9.81]);
    let mut vel_iters = p2d
        .get("velocityIterations")
        .and_then(|v| v.as_i64())
        .unwrap_or(8) as i32;
    let mut pos_iters = p2d
        .get("positionIterations")
        .and_then(|v| v.as_i64())
        .unwrap_or(3) as i32;
    let mut bounce_thresh = p2d
        .get("bounceThreshold")
        .and_then(|v| v.as_f64())
        .unwrap_or(1.0) as f32;
    let mut contact_offset = p2d
        .get("defaultContactOffset")
        .and_then(|v| v.as_f64())
        .unwrap_or(0.01) as f32;
    let mut hit_triggers = p2d
        .get("queriesHitTriggers")
        .and_then(|v| v.as_bool())
        .unwrap_or(true);
    let mut start_in_colliders = p2d
        .get("queriesStartInColliders")
        .and_then(|v| v.as_bool())
        .unwrap_or(true);
    let mut auto_sync = p2d
        .get("autoSyncTransforms")
        .and_then(|v| v.as_bool())
        .unwrap_or(false);

    let mut patch = serde_json::Map::new();

    settings_card(ui, theme, "2D Simulation Parameters", |ui| {
        widgets::property_row(ui, theme, "Gravity", false, |ui| {
            if widgets::vec2_editor(ui, theme, &mut gravity, 0.05) {
                patch.insert("gravity".into(), json!(gravity));
            }
        });
        widgets::property_row(ui, theme, "Velocity Iterations", false, |ui| {
            if ui
                .add(egui::DragValue::new(&mut vel_iters).range(1..=128))
                .changed()
            {
                patch.insert("velocityIterations".into(), json!(vel_iters));
            }
        });
        widgets::property_row(ui, theme, "Position Iterations", false, |ui| {
            if ui
                .add(egui::DragValue::new(&mut pos_iters).range(1..=128))
                .changed()
            {
                patch.insert("positionIterations".into(), json!(pos_iters));
            }
        });
        widgets::property_row(ui, theme, "Bounce Threshold", false, |ui| {
            if ui
                .add(
                    egui::DragValue::new(&mut bounce_thresh)
                        .speed(0.05)
                        .range(0.0..=100.0),
                )
                .changed()
            {
                patch.insert("bounceThreshold".into(), json!(bounce_thresh));
            }
        });
        widgets::property_row(ui, theme, "Default Contact Offset", false, |ui| {
            if ui
                .add(
                    egui::DragValue::new(&mut contact_offset)
                        .speed(0.001)
                        .range(0.0001..=10.0),
                )
                .changed()
            {
                patch.insert("defaultContactOffset".into(), json!(contact_offset));
            }
        });
        widgets::property_row(ui, theme, "Queries Hit Triggers", false, |ui| {
            if ui.checkbox(&mut hit_triggers, "").changed() {
                patch.insert("queriesHitTriggers".into(), json!(hit_triggers));
            }
        });
        widgets::property_row(ui, theme, "Queries Start In Colliders", false, |ui| {
            if ui.checkbox(&mut start_in_colliders, "").changed() {
                patch.insert("queriesStartInColliders".into(), json!(start_in_colliders));
            }
        });
        widgets::property_row(ui, theme, "Auto Sync Transforms", false, |ui| {
            if ui.checkbox(&mut auto_sync, "").changed() {
                patch.insert("autoSyncTransforms".into(), json!(auto_sync));
            }
        });
    });

    if !patch.is_empty() {
        apply_physics_patch(state, bridge, "physics2d", Value::Object(patch));
    }

    let layers = state.available_layers();
    if let Some((a, b, collide)) =
        draw_layer_collision_matrix(ui, theme, "physics2d_matrix", &layers, &p2d)
    {
        apply_physics_patch(
            state,
            bridge,
            "physics2d",
            json!({
                "layerCollisions": [{ "layerA": a, "layerB": b, "collide": collide }]
            }),
        );
    }
}

fn apply_physics_patch(state: &mut EditorState, bridge: &EditorBridge, key: &str, patch: Value) {
    // Optimistically reflect simple fields locally so drag controls feel responsive.
    if let Some(target_obj) = state
        .physics_settings_raw
        .get_mut(key)
        .and_then(|v| v.as_object_mut())
        && let Some(patch_map) = patch.as_object()
    {
        for (k, v) in patch_map {
            if k != "layerCollisions" {
                target_obj.insert(k.clone(), v.clone());
            }
        }
    }
    bridge.send_command(
        NativeGuiCommand::PhysicsSettingsSet {
            patch: json!({ key: patch }),
        },
        "Update Physics Settings",
        RefreshFlags::NONE,
    );
}

/// Renders an interactive Unity-style upper-left triangular Layer Collision Matrix.
/// Returns `Some((layerA, layerB, new_collide))` when the user toggles a cell.
fn draw_layer_collision_matrix(
    ui: &mut Ui,
    theme: &Theme,
    salt: &str,
    layers: &[(i32, String)],
    physics_json: &Value,
) -> Option<(i32, i32, bool)> {
    let mut toggled = None;

    // Build 32-element collision mask array (default all-1s = everything collides).
    let mut masks = [-1i32; 32];
    if let Some(arr) = physics_json
        .get("layerCollisionMasks")
        .and_then(|v| v.as_array())
    {
        for entry in arr {
            if let (Some(idx), Some(mask)) = (
                entry.get("layer").and_then(|v| v.as_i64()),
                entry.get("mask").and_then(|v| v.as_i64()),
            ) && (0..32).contains(&idx)
            {
                masks[idx as usize] = mask as i32;
            }
        }
    }

    settings_card(ui, theme, "Layer Collision Matrix", |ui| {
        if layers.is_empty() {
            ui.label(
                RichText::new("No named layers available.")
                    .size(11.0)
                    .color(theme.text_3),
            );
            return;
        }
        let n = layers.len();
        let label_col_w = 112.0;
        let cell_sz = 20.0;

        egui::ScrollArea::horizontal().id_salt(salt).show(ui, |ui| {
            ui.spacing_mut().item_spacing = vec2(2.0, 2.0);

            // Top column header row (reversed order: layer[n-1] .. layer[0], classic Unity triangle)
            ui.horizontal(|ui| {
                ui.add_space(label_col_w + 4.0);
                for col in 0..n {
                    let (l_idx, ref l_name) = layers[n - 1 - col];
                    let (r, resp) = ui.allocate_exact_size(vec2(cell_sz, 22.0), Sense::hover());
                    ui.painter().text(
                        r.center(),
                        egui::Align2::CENTER_CENTER,
                        format!("{l_idx}"),
                        FontId::monospace(9.5),
                        theme.text_2,
                    );
                    resp.on_hover_text(format!("Layer {l_idx}: {l_name}"));
                }
            });

            // Triangular rows: row r shows columns 0..(n - r), corresponding to layers (n-1)..=r
            for row in 0..n {
                let (layer_a, ref name_a) = layers[row];
                ui.horizontal(|ui| {
                    ui.add_sized(
                        vec2(label_col_w, cell_sz),
                        egui::Label::new(
                            RichText::new(format!("{layer_a}: {name_a}"))
                                .size(10.5)
                                .color(theme.text_2),
                        )
                        .truncate(),
                    );
                    ui.add_space(4.0);

                    for col in 0..(n - row) {
                        let (layer_b, ref name_b) = layers[n - 1 - col];
                        let collides = if (0..32).contains(&layer_a) && (0..32).contains(&layer_b) {
                            (masks[layer_a as usize] & (1i32 << layer_b)) != 0
                        } else {
                            true
                        };
                        let mut val = collides;
                        let (rect, resp) =
                            ui.allocate_exact_size(vec2(cell_sz, cell_sz), Sense::click());
                        if ui.is_rect_visible(rect) {
                            let box_r = rect.shrink(2.5);
                            let bg = if val { theme.sem_prefab } else { theme.input };
                            let border = if resp.hovered() {
                                theme.text
                            } else {
                                theme.border_strong
                            };
                            ui.painter().rect(
                                box_r,
                                CornerRadius::same(3),
                                bg,
                                Stroke::new(1.0, border),
                                egui::StrokeKind::Inside,
                            );
                            if val {
                                ui.painter().text(
                                    box_r.center(),
                                    egui::Align2::CENTER_CENTER,
                                    "x",
                                    FontId::proportional(10.5),
                                    Color32::WHITE,
                                );
                            }
                        }
                        if resp
                            .on_hover_text(format!(
                                "{name_a} <-> {name_b}: {}",
                                if val { "Collides" } else { "Ignored" }
                            ))
                            .clicked()
                        {
                            val = !val;
                            toggled = Some((layer_a, layer_b, val));
                        }
                    }
                });
            }
        });
    });

    toggled
}

// ── Quality ──────────────────────────────────────────────────────────────────────────────────────

fn show_quality(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge, theme: &Theme) {
    section_heading(
        ui,
        theme,
        "Quality",
        "Select active quality tier and configure shadows, VSync, anti-aliasing, and pixel lights.",
    );

    let q = state.quality_settings_raw.clone();
    let current_idx = q
        .get("currentLevelIndex")
        .and_then(|v| v.as_i64())
        .unwrap_or(0) as usize;
    let level_names: Vec<String> = q
        .get("levelNames")
        .and_then(|v| v.as_array())
        .map(|arr| {
            arr.iter()
                .filter_map(|x| x.as_str().map(str::to_string))
                .collect()
        })
        .unwrap_or_else(|| {
            vec![
                "Very Low".into(),
                "Low".into(),
                "Medium".into(),
                "High".into(),
                "Very High".into(),
                "Ultra".into(),
            ]
        });

    settings_card(ui, theme, "Quality Levels", |ui| {
        ui.horizontal_wrapped(|ui| {
            for (i, name) in level_names.iter().enumerate() {
                let active = i == current_idx;
                if widgets::pill_badge(
                    ui,
                    theme.selected_strong,
                    if active { theme.text } else { theme.text_2 },
                    if active {
                        theme.sem_prefab
                    } else {
                        theme.border
                    },
                    name,
                    active,
                )
                .clicked()
                    && !active
                {
                    bridge.send_command(
                        NativeGuiCommand::QualitySettingsSet {
                            patch: json!({ "currentLevel": i }),
                        },
                        "Set Quality Level",
                        RefreshFlags::NONE,
                    );
                }
            }
        });
    });

    let settings = q.get("settings").cloned().unwrap_or(Value::Null);
    let shadows_str = settings
        .get("shadows")
        .and_then(|v| v.as_str())
        .unwrap_or("All")
        .to_string();
    let shadow_res_str = settings
        .get("shadowResolution")
        .and_then(|v| v.as_str())
        .unwrap_or("High")
        .to_string();
    let mut shadow_dist = settings
        .get("shadowDistance")
        .and_then(|v| v.as_f64())
        .unwrap_or(50.0) as f32;
    let shadow_cascades = settings
        .get("shadowCascades")
        .and_then(|v| v.as_i64())
        .unwrap_or(4) as i32;
    let vsync = settings
        .get("vSyncCount")
        .and_then(|v| v.as_i64())
        .unwrap_or(1) as i32;
    let aa = settings
        .get("antiAliasing")
        .and_then(|v| v.as_i64())
        .unwrap_or(0) as i32;
    let mut pixel_lights = settings
        .get("pixelLightCount")
        .and_then(|v| v.as_i64())
        .unwrap_or(4) as i32;
    let aniso_str = settings
        .get("anisotropicFiltering")
        .and_then(|v| v.as_str())
        .unwrap_or("Enable")
        .to_string();
    let mut lod_bias = settings
        .get("lodBias")
        .and_then(|v| v.as_f64())
        .unwrap_or(1.0) as f32;
    let mut soft_particles = settings
        .get("softParticles")
        .and_then(|v| v.as_bool())
        .unwrap_or(false);
    let mut realtime_probes = settings
        .get("realtimeReflectionProbes")
        .and_then(|v| v.as_bool())
        .unwrap_or(false);

    settings_card(ui, theme, "Rendering & Shadows", |ui| {
        widgets::property_row(ui, theme, "Pixel Light Count", false, |ui| {
            if ui
                .add(egui::DragValue::new(&mut pixel_lights).range(0..=32))
                .changed()
            {
                bridge.send_command(
                    NativeGuiCommand::QualitySettingsSet {
                        patch: json!({ "pixelLightCount": pixel_lights }),
                    },
                    "Set Pixel Light Count",
                    RefreshFlags::NONE,
                );
            }
        });

        widgets::property_row(ui, theme, "Shadows", false, |ui| {
            egui::ComboBox::from_id_salt("ps_q_shadows")
                .selected_text(&shadows_str)
                .width(160.0)
                .show_ui(ui, |ui| {
                    for opt in ["Disable", "HardOnly", "All"] {
                        if ui.selectable_label(shadows_str == opt, opt).clicked() {
                            bridge.send_command(
                                NativeGuiCommand::QualitySettingsSet {
                                    patch: json!({ "shadows": opt }),
                                },
                                "Set Shadows",
                                RefreshFlags::NONE,
                            );
                        }
                    }
                });
        });

        widgets::property_row(ui, theme, "Shadow Resolution", false, |ui| {
            egui::ComboBox::from_id_salt("ps_q_shadow_res")
                .selected_text(&shadow_res_str)
                .width(160.0)
                .show_ui(ui, |ui| {
                    for opt in ["Low", "Medium", "High", "VeryHigh"] {
                        if ui.selectable_label(shadow_res_str == opt, opt).clicked() {
                            bridge.send_command(
                                NativeGuiCommand::QualitySettingsSet {
                                    patch: json!({ "shadowResolution": opt }),
                                },
                                "Set Shadow Resolution",
                                RefreshFlags::NONE,
                            );
                        }
                    }
                });
        });

        widgets::property_row(ui, theme, "Shadow Distance", false, |ui| {
            if ui
                .add(
                    egui::DragValue::new(&mut shadow_dist)
                        .speed(1.0)
                        .range(0.0..=5000.0),
                )
                .changed()
            {
                bridge.send_command(
                    NativeGuiCommand::QualitySettingsSet {
                        patch: json!({ "shadowDistance": shadow_dist }),
                    },
                    "Set Shadow Distance",
                    RefreshFlags::NONE,
                );
            }
        });

        widgets::property_row(ui, theme, "Shadow Cascades", false, |ui| {
            egui::ComboBox::from_id_salt("ps_q_cascades")
                .selected_text(format!("{shadow_cascades}"))
                .width(160.0)
                .show_ui(ui, |ui| {
                    for opt in [1, 2, 4] {
                        if ui
                            .selectable_label(shadow_cascades == opt, format!("{opt} Cascade(s)"))
                            .clicked()
                        {
                            bridge.send_command(
                                NativeGuiCommand::QualitySettingsSet {
                                    patch: json!({ "shadowCascades": opt }),
                                },
                                "Set Shadow Cascades",
                                RefreshFlags::NONE,
                            );
                        }
                    }
                });
        });

        widgets::property_row(ui, theme, "VSync Count", false, |ui| {
            let label = match vsync {
                0 => "Don't Sync",
                1 => "Every V Blank",
                2 => "Every Second V Blank",
                _ => "Custom",
            };
            egui::ComboBox::from_id_salt("ps_q_vsync")
                .selected_text(label)
                .width(160.0)
                .show_ui(ui, |ui| {
                    for (val, text) in [
                        (0, "Don't Sync"),
                        (1, "Every V Blank"),
                        (2, "Every Second V Blank"),
                    ] {
                        if ui.selectable_label(vsync == val, text).clicked() {
                            bridge.send_command(
                                NativeGuiCommand::QualitySettingsSet {
                                    patch: json!({ "vSyncCount": val }),
                                },
                                "Set VSync Count",
                                RefreshFlags::NONE,
                            );
                        }
                    }
                });
        });

        widgets::property_row(ui, theme, "Anti Aliasing", false, |ui| {
            let label = match aa {
                0 => "Disabled",
                2 => "2x Multi Sampling",
                4 => "4x Multi Sampling",
                8 => "8x Multi Sampling",
                _ => "Disabled",
            };
            egui::ComboBox::from_id_salt("ps_q_aa")
                .selected_text(label)
                .width(160.0)
                .show_ui(ui, |ui| {
                    for (val, text) in [
                        (0, "Disabled"),
                        (2, "2x Multi Sampling"),
                        (4, "4x Multi Sampling"),
                        (8, "8x Multi Sampling"),
                    ] {
                        if ui.selectable_label(aa == val, text).clicked() {
                            bridge.send_command(
                                NativeGuiCommand::QualitySettingsSet {
                                    patch: json!({ "antiAliasing": val }),
                                },
                                "Set Anti Aliasing",
                                RefreshFlags::NONE,
                            );
                        }
                    }
                });
        });

        widgets::property_row(ui, theme, "Anisotropic Textures", false, |ui| {
            egui::ComboBox::from_id_salt("ps_q_aniso")
                .selected_text(&aniso_str)
                .width(160.0)
                .show_ui(ui, |ui| {
                    for opt in ["Disable", "Enable", "ForceEnable"] {
                        if ui.selectable_label(aniso_str == opt, opt).clicked() {
                            bridge.send_command(
                                NativeGuiCommand::QualitySettingsSet {
                                    patch: json!({ "anisotropicFiltering": opt }),
                                },
                                "Set Anisotropic Filtering",
                                RefreshFlags::NONE,
                            );
                        }
                    }
                });
        });

        widgets::property_row(ui, theme, "LOD Bias", false, |ui| {
            if ui
                .add(
                    egui::DragValue::new(&mut lod_bias)
                        .speed(0.05)
                        .range(0.05..=10.0),
                )
                .changed()
            {
                bridge.send_command(
                    NativeGuiCommand::QualitySettingsSet {
                        patch: json!({ "lodBias": lod_bias }),
                    },
                    "Set LOD Bias",
                    RefreshFlags::NONE,
                );
            }
        });

        widgets::property_row(ui, theme, "Soft Particles", false, |ui| {
            if ui.checkbox(&mut soft_particles, "").changed() {
                bridge.send_command(
                    NativeGuiCommand::QualitySettingsSet {
                        patch: json!({ "softParticles": soft_particles }),
                    },
                    "Set Soft Particles",
                    RefreshFlags::NONE,
                );
            }
        });

        widgets::property_row(ui, theme, "Realtime Reflection Probes", false, |ui| {
            if ui.checkbox(&mut realtime_probes, "").changed() {
                bridge.send_command(
                    NativeGuiCommand::QualitySettingsSet {
                        patch: json!({ "realtimeReflectionProbes": realtime_probes }),
                    },
                    "Set Realtime Reflection Probes",
                    RefreshFlags::NONE,
                );
            }
        });
    });
}

// ── Player ───────────────────────────────────────────────────────────────────────────────────────

pub(super) fn platform_defines(ui: &mut Ui, t: &Theme, s: &EditorState, b: &EditorBridge) {
    let Some(group) = super::build_profiles::group(&s.build_selected_platform) else {
        return;
    };
    let Some(defines) = s.player_settings_raw["scriptingDefineSymbols"][group].as_str() else {
        ui.label("Player settings unavailable. Refresh to retry.");
        return;
    };
    ui.push_id(group, |ui| {
        widgets::property_row(ui, t, "Target Group", false, |ui| {
            ui.label(group);
        });
        if let Some(val) = commit_text_row(ui, t, "defines", "Scripting Defines", defines) {
            b.send_command(
                NativeGuiCommand::PlayerSettingsSet {
                    patch: json!({"scriptingDefineSymbols":val,"buildTarget":group}),
                },
                "Update Scripting Defines",
                RefreshFlags::NONE,
            );
        }
    });
}

fn show_player(ui: &mut Ui, s: &mut EditorState, b: &EditorBridge, t: &Theme) {
    let pl = &s.player_settings_raw;
    if !pl.is_object() {
        ui.label("Player settings unavailable. Refresh to retry.");
        return;
    }
    let set = |key: &str, val: Value| {
        b.send_command(
            NativeGuiCommand::PlayerSettingsSet {
                patch: json!({(key):val}),
            },
            "Update Player Settings",
            RefreshFlags::NONE,
        )
    };
    settings_card(ui, t, "Product Information", |ui| {
        for (label, key) in [
            ("Company Name", "companyName"),
            ("Product Name", "productName"),
            ("Version", "bundleVersion"),
        ] {
            if let Some(v) = pl[key].as_str()
                && let Some(val) = commit_text_row(ui, t, key, label, v)
            {
                set(key, json!(val));
            }
        }
    });
    settings_card(ui, t, "Platform", |ui| {
        super::build_profiles::platform_select(ui, t, &mut s.build_selected_platform);
        platform_defines(ui, t, s, b);
        if ui
            .add(widgets::action_button(t, "Build Profiles"))
            .clicked()
        {
            s.open_tab(crate::layout::EditorTab::BuildSettings);
        }
    });
    super::settings_assets::show(ui, s, b, t);
    let pl = &s.player_settings_raw;
    settings_card(ui, t, "Shared Player Settings", |ui| {
        for (label, key, options) in [
            ("Color Space", "colorSpace", &["Gamma", "Linear"][..]),
            (
                "Fullscreen Mode",
                "fullScreenMode",
                &[
                    "ExclusiveFullScreen",
                    "FullScreenWindow",
                    "MaximizedWindow",
                    "Windowed",
                ][..],
            ),
        ] {
            if let Some(v) = pl[key].as_str() {
                widgets::property_row(ui, t, label, false, |ui| {
                    widgets::field_combo(ui, t, key, v).show_ui(ui, |ui| {
                        for opt in options {
                            if ui.selectable_label(*opt == v, *opt).clicked() && *opt != v {
                                set(key, json!(opt));
                            }
                        }
                    });
                });
            }
        }
        for (label, key) in [
            ("Screen Width", "defaultScreenWidth"),
            ("Screen Height", "defaultScreenHeight"),
        ] {
            if let Some(value) = pl[key].as_i64()
                && let Some(v) = commit_text_row(ui, t, key, label, &value.to_string())
            {
                if let Ok(n) = v.parse::<i32>()
                    && n > 0
                {
                    set(key, json!(n));
                } else {
                    ui.colored_label(t.sem_warn, "Enter a positive screen size.");
                }
            }
        }
        if let Some(mut bg) = pl["runInBackground"].as_bool() {
            widgets::property_row(ui, t, "Run In Background", false, |ui| {
                if ui.checkbox(&mut bg, "").changed() {
                    set("runInBackground", json!(bg));
                }
            });
        }
    });
}

// ── Graphics & Lighting ──────────────────────────────────────────────────────────────────────────

fn show_graphics(ui: &mut Ui, state: &mut EditorState, bridge: &EditorBridge, theme: &Theme) {
    section_heading(
        ui,
        theme,
        "Graphics & Lighting",
        "Inspect and edit active scene RenderSettings (ambient lighting, fog, and skybox).",
    );

    let rs = state.render_settings_raw.clone();
    let ambient_mode = rs
        .get("ambientMode")
        .and_then(|v| v.as_str())
        .unwrap_or("Skybox")
        .to_string();
    let mut ambient_color = parse_rgba(
        rs.get("ambientSkyColor").or_else(|| rs.get("ambientLight")),
        [0.21, 0.23, 0.26, 1.0],
    );
    let mut ambient_intensity = rs
        .get("ambientIntensity")
        .and_then(|v| v.as_f64())
        .unwrap_or(1.0) as f32;

    let mut fog = rs.get("fog").and_then(|v| v.as_bool()).unwrap_or(false);
    let fog_mode = rs
        .get("fogMode")
        .and_then(|v| v.as_str())
        .unwrap_or("ExponentialSquared")
        .to_string();
    let mut fog_color = parse_rgba(rs.get("fogColor"), [0.5, 0.5, 0.5, 1.0]);
    let mut fog_density = rs
        .get("fogDensity")
        .and_then(|v| v.as_f64())
        .unwrap_or(0.01) as f32;
    let mut fog_start = rs
        .get("fogStartDistance")
        .and_then(|v| v.as_f64())
        .unwrap_or(0.0) as f32;
    let mut fog_end = rs
        .get("fogEndDistance")
        .and_then(|v| v.as_f64())
        .unwrap_or(300.0) as f32;

    let skybox_name = rs
        .get("skybox")
        .and_then(|s| s.get("name"))
        .and_then(|v| v.as_str())
        .unwrap_or("None (Material)")
        .to_string();
    let skybox_path = rs
        .get("skybox")
        .and_then(|s| s.get("assetPath"))
        .and_then(|v| v.as_str())
        .unwrap_or("")
        .to_string();
    let sun_name = rs
        .get("sun")
        .and_then(|s| s.get("name"))
        .and_then(|v| v.as_str())
        .unwrap_or("Auto (Brightest Directional Light)")
        .to_string();

    settings_card(ui, theme, "Environment & Skybox", |ui| {
        widgets::property_row(ui, theme, "Skybox Material", false, |ui| {
            ui.horizontal(|ui| {
                ui.label(RichText::new(&skybox_name).size(11.0).color(theme.text))
                    .on_hover_text(&skybox_path);
                if !skybox_path.is_empty() && ui.small_button("Clear").clicked() {
                    bridge.send_command(
                        NativeGuiCommand::RenderSettingsSet {
                            patch: json!({ "skybox": Value::Null }),
                        },
                        "Clear Skybox",
                        RefreshFlags::NONE,
                    );
                }
            });
        });
        widgets::property_row(ui, theme, "Sun Source", false, |ui| {
            ui.label(RichText::new(&sun_name).size(11.0).color(theme.text_2));
        });
        widgets::property_row(ui, theme, "Ambient Mode", false, |ui| {
            egui::ComboBox::from_id_salt("ps_ambient_mode")
                .selected_text(&ambient_mode)
                .width(150.0)
                .show_ui(ui, |ui| {
                    for opt in ["Skybox", "Trilight", "Flat"] {
                        if ui.selectable_label(ambient_mode == opt, opt).clicked() {
                            bridge.send_command(
                                NativeGuiCommand::RenderSettingsSet {
                                    patch: json!({ "ambientMode": opt }),
                                },
                                "Set Ambient Mode",
                                RefreshFlags::NONE,
                            );
                        }
                    }
                });
        });
        widgets::property_row(ui, theme, "Ambient Color", false, |ui| {
            if ui
                .color_edit_button_rgba_unmultiplied(&mut ambient_color)
                .changed()
            {
                bridge.send_command(
                    NativeGuiCommand::RenderSettingsSet {
                        patch: json!({ "ambientSkyColor": ambient_color }),
                    },
                    "Set Ambient Color",
                    RefreshFlags::NONE,
                );
            }
        });
        widgets::property_row(ui, theme, "Ambient Intensity", false, |ui| {
            if ui
                .add(egui::Slider::new(&mut ambient_intensity, 0.0..=8.0))
                .changed()
            {
                bridge.send_command(
                    NativeGuiCommand::RenderSettingsSet {
                        patch: json!({ "ambientIntensity": ambient_intensity }),
                    },
                    "Set Ambient Intensity",
                    RefreshFlags::NONE,
                );
            }
        });
    });

    settings_card(ui, theme, "Fog", |ui| {
        widgets::property_row(ui, theme, "Fog Enabled", false, |ui| {
            if ui.checkbox(&mut fog, "").changed() {
                bridge.send_command(
                    NativeGuiCommand::RenderSettingsSet {
                        patch: json!({ "fog": fog }),
                    },
                    "Toggle Fog",
                    RefreshFlags::NONE,
                );
            }
        });
        if fog {
            widgets::property_row(ui, theme, "Fog Mode", false, |ui| {
                egui::ComboBox::from_id_salt("ps_fog_mode")
                    .selected_text(&fog_mode)
                    .width(160.0)
                    .show_ui(ui, |ui| {
                        for opt in ["Linear", "Exponential", "ExponentialSquared"] {
                            if ui.selectable_label(fog_mode == opt, opt).clicked() {
                                bridge.send_command(
                                    NativeGuiCommand::RenderSettingsSet {
                                        patch: json!({ "fogMode": opt }),
                                    },
                                    "Set Fog Mode",
                                    RefreshFlags::NONE,
                                );
                            }
                        }
                    });
            });
            widgets::property_row(ui, theme, "Fog Color", false, |ui| {
                if ui
                    .color_edit_button_rgba_unmultiplied(&mut fog_color)
                    .changed()
                {
                    bridge.send_command(
                        NativeGuiCommand::RenderSettingsSet {
                            patch: json!({ "fogColor": fog_color }),
                        },
                        "Set Fog Color",
                        RefreshFlags::NONE,
                    );
                }
            });
            if fog_mode == "Linear" {
                widgets::property_row(ui, theme, "Start Distance", false, |ui| {
                    if ui
                        .add(egui::DragValue::new(&mut fog_start).speed(1.0))
                        .changed()
                    {
                        bridge.send_command(
                            NativeGuiCommand::RenderSettingsSet {
                                patch: json!({ "fogStartDistance": fog_start }),
                            },
                            "Set Fog Start",
                            RefreshFlags::NONE,
                        );
                    }
                });
                widgets::property_row(ui, theme, "End Distance", false, |ui| {
                    if ui
                        .add(egui::DragValue::new(&mut fog_end).speed(1.0))
                        .changed()
                    {
                        bridge.send_command(
                            NativeGuiCommand::RenderSettingsSet {
                                patch: json!({ "fogEndDistance": fog_end }),
                            },
                            "Set Fog End",
                            RefreshFlags::NONE,
                        );
                    }
                });
            } else {
                widgets::property_row(ui, theme, "Fog Density", false, |ui| {
                    if ui
                        .add(
                            egui::DragValue::new(&mut fog_density)
                                .speed(0.001)
                                .range(0.0..=1.0)
                                .max_decimals(4),
                        )
                        .changed()
                    {
                        bridge.send_command(
                            NativeGuiCommand::RenderSettingsSet {
                                patch: json!({ "fogDensity": fog_density }),
                            },
                            "Set Fog Density",
                            RefreshFlags::NONE,
                        );
                    }
                });
            }
        }
    });
}

// ── Editor Shader Compilation (Typed Atomic + Binary FFI, Zero JSON) ────────────────────────────

fn show_editor_shader_compilation(ui: &mut Ui, bridge: &EditorBridge, theme: &Theme) {
    use unbound_app::render::async_shader_config as cfg;

    let env_forced = cfg::env_override();
    let mut enabled = cfg::user_enabled();
    let pending = cfg::pending_count();

    settings_card(ui, theme, "Shader Compilation", |ui| {
        ui.add_enabled_ui(env_forced.is_none(), |ui| {
            let resp = ui.checkbox(
                &mut enabled,
                RichText::new("Asynchronous Shader Compilation")
                    .size(12.0)
                    .color(theme.text),
            );
            if resp
                .on_hover_text(
                    "Compile shaders and graphics pipelines in the background while displaying a \
                     cyan (#00FFFF) placeholder to avoid frame hitches in the Editor.",
                )
                .changed()
            {
                cfg::set_user_enabled(enabled);
                bridge.send_command(
                    NativeGuiCommand::SetAsyncShaderCompilation { enabled },
                    "Toggle Asynchronous Shader Compilation",
                    RefreshFlags::NONE,
                );
            }
        });
        ui.label(
            RichText::new(
                "Compiles graphics shaders on background worker threads while rendering a cyan \
                 placeholder, then swaps in the real shader on the next frame.",
            )
            .size(10.5)
            .color(theme.text_3),
        );
        if let Some(forced) = env_forced {
            let label = if forced {
                "Overridden ON by UNBOUND_ASYNC_SHADERS environment variable."
            } else {
                "Overridden OFF by UNBOUND_ASYNC_SHADERS environment variable."
            };
            ui.label(RichText::new(label).size(10.5).color(theme.sem_warn));
        }
        if pending > 0 {
            ui.horizontal(|ui| {
                ui.add(egui::Spinner::new().size(11.0));
                ui.label(
                    RichText::new(format!("Compiling {pending} shader(s) in background..."))
                        .size(11.0)
                        .color(Color32::from_rgb(0, 215, 225)),
                );
            });
        }
    });
}

// ── Shared UI Helpers ────────────────────────────────────────────────────────────────────────────

fn section_heading(ui: &mut Ui, theme: &Theme, title: &str, subtitle: &str) {
    ui.label(RichText::new(title).size(15.0).strong().color(theme.text));
    ui.label(RichText::new(subtitle).size(11.0).color(theme.text_3));
    ui.add_space(4.0);
}

pub(super) fn settings_card(ui: &mut Ui, theme: &Theme, title: &str, body: impl FnOnce(&mut Ui)) {
    egui::Frame::NONE
        .fill(theme.panel_alt)
        .stroke(Stroke::new(1.0, theme.border))
        .corner_radius(theme.small_radius())
        .inner_margin(Margin::same(10))
        .show(ui, |ui| {
            ui.set_width(ui.available_width());
            ui.label(RichText::new(title).size(13.0).strong().color(theme.text));
            ui.separator();
            ui.spacing_mut().item_spacing.y = 5.0;
            body(ui);
        });
}

pub(super) fn commit_text_row(
    ui: &mut Ui,
    theme: &Theme,
    salt: &str,
    label: &str,
    server_val: &str,
) -> Option<String> {
    let id = ui.make_persistent_id(salt);
    let mut buf = ui
        .data_mut(|d| d.get_temp::<String>(id))
        .unwrap_or_else(|| server_val.to_string());
    let mut committed = None;
    let mut focused = false;
    widgets::property_row(ui, theme, label, false, |ui| {
        let resp = ui.add(widgets::field_edit(&mut buf).id(id));
        focused = resp.has_focus();
        let enter = focused && ui.input(|i| i.key_pressed(egui::Key::Enter));
        if ui.is_enabled()
            && !ui.input(|i| i.key_pressed(egui::Key::Escape))
            && (resp.lost_focus() || enter)
            && buf != server_val
        {
            committed = Some(buf.clone());
        }
    });
    if committed.is_some() {
        ui.data_mut(|d| d.remove::<String>(id));
    } else if focused {
        ui.data_mut(|d| d.insert_temp(id, buf));
    } else {
        ui.data_mut(|d| d.remove::<String>(id));
    }
    committed
}

fn parse_vec2(val: Option<&Value>, fb: [f32; 2]) -> [f32; 2] {
    let Some(v) = val else {
        return fb;
    };
    [
        v.get("x").and_then(|n| n.as_f64()).unwrap_or(fb[0] as f64) as f32,
        v.get("y").and_then(|n| n.as_f64()).unwrap_or(fb[1] as f64) as f32,
    ]
}

fn parse_vec3(val: Option<&Value>, fb: [f32; 3]) -> [f32; 3] {
    let Some(v) = val else {
        return fb;
    };
    [
        v.get("x").and_then(|n| n.as_f64()).unwrap_or(fb[0] as f64) as f32,
        v.get("y").and_then(|n| n.as_f64()).unwrap_or(fb[1] as f64) as f32,
        v.get("z").and_then(|n| n.as_f64()).unwrap_or(fb[2] as f64) as f32,
    ]
}

fn parse_rgba(val: Option<&Value>, fb: [f32; 4]) -> [f32; 4] {
    let Some(v) = val else {
        return fb;
    };
    [
        v.get("r").and_then(|n| n.as_f64()).unwrap_or(fb[0] as f64) as f32,
        v.get("g").and_then(|n| n.as_f64()).unwrap_or(fb[1] as f64) as f32,
        v.get("b").and_then(|n| n.as_f64()).unwrap_or(fb[2] as f64) as f32,
        v.get("a").and_then(|n| n.as_f64()).unwrap_or(fb[3] as f64) as f32,
    ]
}
