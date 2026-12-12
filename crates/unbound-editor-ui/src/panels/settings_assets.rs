//! Read serialized settings once per section. Only send the changed leaf back to the
//! authoring layer, including for array elements and rational time values.
use super::project_settings::{commit_text_row, settings_card};
use crate::{
    bridge::{EditorBridge, NativeGuiCommand, NativeGuiRequest, RefreshFlags},
    state::{EditorState, ProjectSettingsSection as Section},
    theme::Theme,
    widgets,
};
use egui::Ui;
use serde_json::{Value, json};

pub struct Page {
    pub key: &'static str,
    pub data: Option<Result<Value, String>>,
}

pub fn show(ui: &mut Ui, s: &mut EditorState, b: &EditorBridge, t: &Theme) {
    let section = s.settings_active_section;
    let key = match section {
        Section::Editor => "editor",
        Section::ScriptExecutionOrder => "scriptOrder",
        Section::Time => "TimeManager",
        Section::Audio => "AudioManager",
        Section::Player => "PlayerSettings",
        Section::Input => "InputManager",
        Section::Memory => "MemorySettings",
        Section::Vfx => "VFXManager",
        Section::VersionControl => "VersionControlSettings",
        Section::Navigation => "NavMeshProjectSettings",
        _ => return,
    };
    if !s.settings_page.as_ref().is_some_and(|p| p.key == key) {
        let (section, asset_name) = if matches!(key, "editor" | "scriptOrder") {
            (key.to_string(), None)
        } else {
            ("asset".to_string(), Some(key.to_string()))
        };
        b.request_native(NativeGuiRequest::ProjectSettings {
            key,
            section,
            asset_name,
        });
        s.settings_page = Some(Page { key, data: None });
    }
    let data = match s.settings_page.as_ref().and_then(|p| p.data.as_ref()) {
        None => {
            ui.spinner();
            return;
        }
        Some(Err(e)) => {
            ui.colored_label(t.sem_warn, e);
            return;
        }
        Some(Ok(v)) => v,
    };
    let page = Fields { key, t, b, data };
    ui.push_id(key, |ui| match section {
        Section::Editor => page.editor(ui),
        Section::ScriptExecutionOrder => page.script_order(ui, &mut s.script_search),
        Section::Player => page.player(ui, &s.build_selected_platform),
        Section::Time => page.time(ui),
        Section::Audio => page.card(
            ui,
            "Audio Manager",
            &[
                ("m_Volume", "Global Volume"),
                ("Rolloff Scale", "Rolloff Scale"),
                ("Doppler Factor", "Doppler Factor"),
                ("m_SampleRate", "System Sample Rate"),
                ("m_RealVoiceCount", "Max Real Voices"),
                ("m_VirtualVoiceCount", "Max Virtual Voices"),
                ("m_EnableOutputSuspension", "Suspend Output"),
                ("m_DisableAudio", "Disable Audio"),
                ("m_VirtualizeEffects", "Virtualize Effects"),
            ],
        ),
        Section::Input => {
            page.card(ui, "Input", &[("m_UsePhysicalKeys", "Use Physical Keys")]);
            page.array(
                ui,
                "m_Axes",
                "Axes",
                "m_Name",
                &[
                    ("m_Name", "Name"),
                    ("descriptiveName", "Descriptive Name"),
                    ("negativeButton", "Negative Button"),
                    ("positiveButton", "Positive Button"),
                    ("altNegativeButton", "Alt Negative Button"),
                    ("altPositiveButton", "Alt Positive Button"),
                    ("gravity", "Gravity"),
                    ("dead", "Dead"),
                    ("sensitivity", "Sensitivity"),
                    ("snap", "Snap"),
                    ("invert", "Invert"),
                ],
            );
        }
        Section::Navigation => page.array(
            ui,
            "areas",
            "Areas",
            "name",
            &[("name", "Name"), ("cost", "Cost")],
        ),
        Section::Memory => settings_card(ui, t, "Editor Allocators", |ui| {
            if let Some(fields) = data["m_EditorMemorySettings"].as_object() {
                for (k, v) in fields {
                    let label = super::property_drawers::pretty_prop_label(k);
                    page.row(ui, &format!("m_EditorMemorySettings.{k}"), &label, v);
                }
            }
        }),
        Section::VersionControl => page.card(
            ui,
            "Version Control",
            &[
                ("m_Mode", "Mode"),
                ("m_TrackPackagesOutsideProject", "Track External Packages"),
            ],
        ),
        Section::Vfx => page.card(
            ui,
            "Visual Effects",
            &[
                ("m_FixedTimeStep", "Fixed Time Step"),
                ("m_MaxDeltaTime", "Maximum Delta Time"),
                ("m_MaxScrubTime", "Maximum Scrub Time"),
                ("m_MaxCapacity", "Maximum Capacity"),
            ],
        ),
        _ => {}
    });
}

const PLAY_MODE_RAM_CACHE_LABEL: &str = "Play Mode RAM Cache (Optional)";
const PLAY_MODE_RAM_CACHE_DESCRIPTION: &str = "Keeps parsed scene documents in a bounded in-RAM LRU cache across Edit/Play cycles for faster full reloads. Disabled by default to minimize RAM usage; toggling OFF immediately clears cached RAM.";

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub(crate) struct EditorPlayModeSettings {
    pub enter_play_mode_options_enabled: bool,
    pub enter_play_mode_options_value: i64,
    pub play_mode_ram_cache: bool,
}

impl EditorPlayModeSettings {
    pub(crate) fn from_editor_json(data: &Value) -> Option<Self> {
        Some(Self {
            enter_play_mode_options_enabled: data.get("enterPlayModeOptionsEnabled")?.as_bool()?,
            enter_play_mode_options_value: data.get("enterPlayModeOptionsValue")?.as_i64()?,
            play_mode_ram_cache: data
                .get("playModeRamCache")
                .and_then(Value::as_bool)
                .unwrap_or(false),
        })
    }
}

pub(crate) fn build_editor_settings_patch(
    enter_options_changed: bool,
    ram_cache_changed: bool,
    settings: EditorPlayModeSettings,
) -> Option<Value> {
    let mut values = serde_json::Map::new();
    if enter_options_changed {
        values.insert(
            "enterPlayModeOptionsEnabled".into(),
            json!(settings.enter_play_mode_options_enabled),
        );
        values.insert(
            "enterPlayModeOptions".into(),
            json!(settings.enter_play_mode_options_value),
        );
    }
    if ram_cache_changed {
        values.insert(
            "playModeRamCache".into(),
            json!(settings.play_mode_ram_cache),
        );
    }
    (!values.is_empty()).then(|| json!({ "section": "editor", "values": values }))
}

struct Fields<'a> {
    key: &'static str,
    data: &'a Value,
    b: &'a EditorBridge,
    t: &'a Theme,
}

impl Fields<'_> {
    fn set(&self, path: &str, value: Value) {
        self.b.send_command(
            NativeGuiCommand::ProjectSettingsSet {
                key: self.key,
                section: "asset".into(),
                asset_name: Some(self.key.into()),
                property_path: Some(path.into()),
                values: value,
            },
            format!("Set {}", self.key),
            RefreshFlags::NONE,
        );
    }
    fn row(&self, ui: &mut Ui, path: &str, label: &str, value: &Value) {
        if path == "m_Mode"
            && let Some(mode) = value.as_str()
        {
            widgets::property_row(ui, self.t, label, false, |ui| {
                ui.label(mode);
            });
            return;
        }
        match value {
            Value::Bool(v) => {
                let mut v = *v;
                widgets::property_row(ui, self.t, label, false, |ui| {
                    if ui.checkbox(&mut v, "").changed() {
                        self.set(path, json!(v));
                    }
                });
            }
            Value::Number(_) | Value::String(_) => {
                let id = ui.scope_id().with(("invalid", path));
                let text = value
                    .as_str()
                    .map(str::to_owned)
                    .unwrap_or_else(|| value.to_string());
                if let Some(raw) = commit_text_row(ui, self.t, path, label, &text) {
                    let next = if value.is_string() {
                        Some(json!(raw))
                    } else if path.starts_with("m_EditorMemorySettings.") {
                        raw.trim().parse::<i64>().ok().map(|n| json!(n))
                    } else if value.is_i64() && !path.contains(".Array.data[") {
                        raw.trim().parse::<i32>().ok().map(|n| json!(n))
                    } else {
                        raw.trim()
                            .parse::<f32>()
                            .ok()
                            .filter(|n| n.is_finite())
                            .map(|n| json!(n))
                    };
                    if let Some(v) = next.filter(|v| valid(path, v)) {
                        ui.data_mut(|d| d.remove::<bool>(id));
                        self.set(path, v);
                    } else {
                        ui.data_mut(|d| d.insert_temp(id, true));
                    }
                }
                if ui.ctx().data(|d| d.get_temp::<bool>(id).unwrap_or(false)) {
                    ui.horizontal(|ui| {
                        ui.colored_label(self.t.sem_warn, "Invalid value. Previous value kept.");
                        if ui.small_button("Dismiss").clicked() {
                            ui.data_mut(|d| d.remove::<bool>(id));
                        }
                    });
                }
            }
            _ => {}
        }
    }
    fn card(&self, ui: &mut Ui, title: &str, fields: &[(&str, &str)]) {
        settings_card(ui, self.t, title, |ui| {
            for &(key, label) in fields {
                self.row(ui, key, label, &self.data[key]);
            }
        });
    }
    fn array(&self, ui: &mut Ui, key: &str, title: &str, name: &str, fields: &[(&str, &str)]) {
        settings_card(ui, self.t, title, |ui| {
            let Some(entries) = self.data[key].as_array() else {
                ui.label("No entries");
                return;
            };
            for (i, entry) in entries.iter().enumerate() {
                let text = entry[name].as_str().unwrap_or_default();
                egui::CollapsingHeader::new(format!("{i:02}   {text}"))
                    .id_salt((key, i))
                    .show(ui, |ui| {
                        for &(field, label) in fields {
                            if key == "areas" && field == "name" && i < 3 {
                                continue;
                            }
                            self.row(
                                ui,
                                &format!("{key}.Array.data[{i}].{field}"),
                                label,
                                &entry[field],
                            );
                        }
                    });
            }
        });
    }
    fn time(&self, ui: &mut Ui) {
        settings_card(ui, self.t, "Simulation", |ui| {
            let fixed = &self.data["Fixed Timestep"];
            if let (Some(count), Some(num), Some(den)) = (
                fixed["m_Count"].as_f64(),
                fixed["m_Rate"]["m_Numerator"].as_f64(),
                fixed["m_Rate"]["m_Denominator"].as_f64(),
            ) && num > 0.
                && den > 0.
            {
                let rate = num / den;
                let text = format!("{:.9}", count / rate);
                if let Some(v) = commit_text_row(
                    ui,
                    self.t,
                    "fixed",
                    "Fixed Timestep",
                    text.trim_end_matches('0').trim_end_matches('.'),
                ) && let Ok(seconds) = v.parse::<f64>()
                {
                    let ticks = (seconds * rate).round();
                    if ticks >= 1. && ticks < i64::MAX as f64 {
                        self.set("Fixed Timestep.m_Count", json!(ticks as i64));
                    }
                }
            } else {
                self.row(ui, "Fixed Timestep", "Fixed Timestep", fixed);
            }
            for (k, label) in [
                ("Maximum Allowed Timestep", "Maximum Timestep"),
                ("m_TimeScale", "Time Scale"),
                ("Maximum Particle Timestep", "Particle Timestep"),
            ] {
                self.row(ui, k, label, &self.data[k]);
            }
        });
    }
    fn editor(&self, ui: &mut Ui) {
        let Some(mut settings) = EditorPlayModeSettings::from_editor_json(self.data) else {
            return;
        };
        settings_card(ui, self.t, "Enter Play Mode Settings", |ui| {
            let mut enter_options_changed = false;
            let mut ram_cache_changed = false;
            widgets::property_row(ui, self.t, "Override Reloads", false, |ui| {
                enter_options_changed |= ui
                    .checkbox(&mut settings.enter_play_mode_options_enabled, "")
                    .changed();
            });
            ui.add_enabled_ui(settings.enter_play_mode_options_enabled, |ui| {
                for (bit, name) in [(1, "Reload Domain"), (2, "Reload Scene")] {
                    let mut on = settings.enter_play_mode_options_value & bit == 0;
                    widgets::property_row(ui, self.t, name, false, |ui| {
                        if ui.checkbox(&mut on, "").changed() {
                            settings.enter_play_mode_options_value ^= bit;
                            enter_options_changed = true;
                        }
                    });
                }
            });
            ui.add_space(4.0);
            ui.separator();
            ui.add_space(2.0);
            if ui
                .checkbox(
                    &mut settings.play_mode_ram_cache,
                    egui::RichText::new(PLAY_MODE_RAM_CACHE_LABEL)
                        .size(12.0)
                        .color(self.t.text),
                )
                .on_hover_text(PLAY_MODE_RAM_CACHE_DESCRIPTION)
                .changed()
            {
                ram_cache_changed = true;
            }
            ui.label(
                egui::RichText::new(PLAY_MODE_RAM_CACHE_DESCRIPTION)
                    .size(10.5)
                    .color(self.t.text_3),
            );
            if let Some(payload) =
                build_editor_settings_patch(enter_options_changed, ram_cache_changed, settings)
            {
                self.b.send_command(
                    NativeGuiCommand::ProjectSettingsSet {
                        key: self.key,
                        section: "editor".into(),
                        asset_name: None,
                        property_path: None,
                        values: payload.get("values").cloned().unwrap_or(Value::Null),
                    },
                    "Update Editor Settings",
                    RefreshFlags::NONE,
                );
            }
        });
    }
    fn player(&self, ui: &mut Ui, platform: &str) {
        let fields: &[(&str, &str)] = match platform {
            "Android" => &[
                ("AndroidBundleVersionCode", "Version Code"),
                ("androidStartInFullscreen", "Start in Fullscreen"),
                ("androidRenderOutsideSafeArea", "Outside Safe Area"),
                ("androidResizeableActivity", "Resizable Activity"),
                ("androidUseSwappy", "Frame Pacing"),
                (
                    "AndroidFilterTouchesWhenObscured",
                    "Filter Obscured Touches",
                ),
                ("AndroidMinifyRelease", "Minify Release"),
                ("AndroidMinifyDebug", "Minify Debug"),
            ],
            "iOS" => &[
                ("iOSTargetOSVersionString", "Minimum iOS Version"),
                ("appleDeveloperTeamID", "Developer Team ID"),
                ("iOSRequireARKit", "Require ARKit"),
                ("appleEnableProMotion", "Enable ProMotion"),
                ("iOSRenderExtraFrameOnPause", "Extra Frame on Pause"),
            ],
            "Web" => &[
                ("defaultScreenWidthWeb", "Canvas Width"),
                ("defaultScreenHeightWeb", "Canvas Height"),
                ("webGLTemplate", "Web Template"),
                ("webGLDataCaching", "Data Caching"),
                ("webGLShowDiagnostics", "Show Diagnostics"),
                ("webGLInitialMemorySize", "Initial Memory"),
                ("webGLMaximumMemorySize", "Maximum Memory"),
            ],
            "Dedicated Server" => &[
                ("dedicatedServerOptimizations", "Server Optimizations"),
                ("usePlayerLog", "Player Log"),
            ],
            "macOS" => &[
                ("macRetinaSupport", "Retina Support"),
                ("macOSTargetOSVersion", "Minimum macOS"),
                ("resizableWindow", "Resizable Window"),
                ("allowFullscreenSwitch", "Fullscreen Switch"),
            ],
            "Windows" => &[
                ("useFlipModelSwapchain", "Flip Model Swapchain"),
                ("resizableWindow", "Resizable Window"),
                ("allowFullscreenSwitch", "Fullscreen Switch"),
                ("visibleInBackground", "Visible in Background"),
            ],
            _ => &[
                ("resizableWindow", "Resizable Window"),
                ("allowFullscreenSwitch", "Fullscreen Switch"),
                ("usePlayerLog", "Player Log"),
            ],
        };
        self.card(ui, platform, fields);
    }
}

fn valid(path: &str, v: &Value) -> bool {
    let Some(n) = v.as_f64() else { return true };
    match path {
        "m_Volume" => (0.0..=1.0).contains(&n),
        "m_SampleRate" | "m_TimeScale" | "Rolloff Scale" | "Doppler Factor" => n >= 0.,
        k if k.starts_with("m_EditorMemorySettings.") => n >= -1.,
        k if k.ends_with(".cost") => n >= 1.,
        k if k.contains(".Array.data[") => true,
        _ => n > 0.,
    }
}

#[derive(Default)]
pub(crate) struct ScriptSearch {
    query: String,
    pub matches: Option<Vec<usize>>,
    invalid_order: bool,
}

impl Fields<'_> {
    fn script_order(&self, ui: &mut Ui, search: &mut ScriptSearch) {
        let Some(rows) = self.data.as_array() else {
            return;
        };
        settings_card(ui, self.t, "Runtime MonoBehaviours", |ui| {
            if widgets::search_field(ui, self.t, &mut search.query, "Find script by name or path") {
                search.matches = None;
                search.invalid_order = false;
            }
            let matches = search.matches.get_or_insert_with(|| {
                let filter = search.query.trim().to_ascii_lowercase();
                rows.iter()
                    .enumerate()
                    .filter_map(|(i, row)| {
                        let path = row["path"].as_str()?;
                        (filter.is_empty() || path.to_ascii_lowercase().contains(&filter))
                            .then_some(i)
                    })
                    .collect()
            });
            if matches.is_empty() {
                ui.label(if rows.is_empty() {
                    "No runtime behaviours in Assets."
                } else {
                    "No matching scripts."
                });
                return;
            }
            if search.invalid_order {
                ui.colored_label(self.t.sem_warn, "Enter an integer from -32768 to 32767.");
            } else {
                ui.label("Lower values run first. Enter 0 to restore the default.");
            }
            let max_height = (ui.clip_rect().height() - 160.).max(120.);
            egui::ScrollArea::vertical()
                .id_salt(("script_rows", &search.query))
                .max_height(max_height)
                .show_rows(
                    ui,
                    crate::theme::FIELD_HEIGHT,
                    matches.len(),
                    |ui, range| {
                        for &index in &matches[range] {
                            let row = &rows[index];
                            let (Some(path), Some(order)) =
                                (row["path"].as_str(), row["order"].as_i64())
                            else {
                                continue;
                            };
                            let name = path.strip_prefix("Assets/").unwrap_or(path);
                            let Some(text) =
                                commit_text_row(ui, self.t, path, name, &order.to_string())
                            else {
                                continue;
                            };
                            let value = text.trim().parse::<i16>();
                            search.invalid_order = value.is_err();
                            if let Ok(order) = value {
                                self.b.send_command(
                                    NativeGuiCommand::ProjectSettingsSet {
                                        key: self.key,
                                        section: self.key.into(),
                                        asset_name: None,
                                        property_path: None,
                                        values: json!({"path": path, "order": order}),
                                    },
                                    "Set Script Execution Order",
                                    RefreshFlags::NONE,
                                );
                            }
                        }
                    },
                );
        });
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn play_mode_ram_cache_defaults_strictly_off() {
        let default_settings = EditorPlayModeSettings::default();
        assert!(!default_settings.play_mode_ram_cache);
        assert!(!default_settings.enter_play_mode_options_enabled);
        assert_eq!(default_settings.enter_play_mode_options_value, 0);

        let omitted = json!({
            "enterPlayModeOptionsEnabled": false,
            "enterPlayModeOptionsValue": 0
        });
        assert_eq!(
            EditorPlayModeSettings::from_editor_json(&omitted),
            Some(EditorPlayModeSettings {
                enter_play_mode_options_enabled: false,
                enter_play_mode_options_value: 0,
                play_mode_ram_cache: false,
            })
        );

        let null_field = json!({
            "enterPlayModeOptionsEnabled": true,
            "enterPlayModeOptionsValue": 3,
            "playModeRamCache": null
        });
        assert_eq!(
            EditorPlayModeSettings::from_editor_json(&null_field),
            Some(EditorPlayModeSettings {
                enter_play_mode_options_enabled: true,
                enter_play_mode_options_value: 3,
                play_mode_ram_cache: false,
            })
        );
    }

    #[test]
    fn play_mode_ram_cache_deserializes_from_project_settings_get() {
        let enabled = json!({
            "enterPlayModeOptionsEnabled": false,
            "enterPlayModeOptions": "None",
            "enterPlayModeOptionsValue": 0,
            "playModeRamCache": true
        });
        assert_eq!(
            EditorPlayModeSettings::from_editor_json(&enabled),
            Some(EditorPlayModeSettings {
                enter_play_mode_options_enabled: false,
                enter_play_mode_options_value: 0,
                play_mode_ram_cache: true,
            })
        );

        let disabled = json!({
            "enterPlayModeOptionsEnabled": true,
            "enterPlayModeOptions": "DisableDomainReload",
            "enterPlayModeOptionsValue": 1,
            "playModeRamCache": false
        });
        assert_eq!(
            EditorPlayModeSettings::from_editor_json(&disabled),
            Some(EditorPlayModeSettings {
                enter_play_mode_options_enabled: true,
                enter_play_mode_options_value: 1,
                play_mode_ram_cache: false,
            })
        );
    }

    #[test]
    fn editor_settings_patch_builds_exact_ram_cache_toggle_payloads() {
        let base = EditorPlayModeSettings {
            enter_play_mode_options_enabled: false,
            enter_play_mode_options_value: 0,
            play_mode_ram_cache: false,
        };
        assert_eq!(build_editor_settings_patch(false, false, base), None);

        let toggled_on = EditorPlayModeSettings {
            play_mode_ram_cache: true,
            ..base
        };
        assert_eq!(
            build_editor_settings_patch(false, true, toggled_on),
            Some(json!({
                "section": "editor",
                "values": {
                    "playModeRamCache": true
                }
            }))
        );

        let toggled_off = EditorPlayModeSettings {
            play_mode_ram_cache: false,
            ..toggled_on
        };
        assert_eq!(
            build_editor_settings_patch(false, true, toggled_off),
            Some(json!({
                "section": "editor",
                "values": {
                    "playModeRamCache": false
                }
            }))
        );

        let reload_only = EditorPlayModeSettings {
            enter_play_mode_options_enabled: true,
            enter_play_mode_options_value: 2,
            play_mode_ram_cache: true,
        };
        assert_eq!(
            build_editor_settings_patch(true, false, reload_only),
            Some(json!({
                "section": "editor",
                "values": {
                    "enterPlayModeOptionsEnabled": true,
                    "enterPlayModeOptions": 2
                }
            }))
        );
    }
}
