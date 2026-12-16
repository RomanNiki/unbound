//! Global scene list and per-platform player and build options.
use super::project_settings::{platform_defines, settings_card};
use crate::{
    bridge::{EditorBridge, NativeGuiCommand, RefreshFlags},
    build_job::{self, Job},
    layout::EditorTab,
    state::{EditorState, ProjectSettingsSection},
    theme::{LABEL_FONT, Theme},
    widgets::{self, IconKind as Icon},
};
use egui::{Margin, RichText, Ui, vec2};
use serde_json::json;

pub const PLATFORMS: [(&str, Icon); 7] = [
    ("Windows", Icon::Desktop),
    ("macOS", Icon::Desktop),
    ("Linux", Icon::Desktop),
    ("Android", Icon::Phone),
    ("iOS", Icon::Tablet),
    ("Web", Icon::Global),
    ("Dedicated Server", Icon::Server),
];

pub fn group(platform: &str) -> Option<&'static str> {
    Some(match platform {
        "Windows" | "macOS" | "Linux" => "Standalone",
        "Android" => "Android",
        "iOS" => "iOS",
        "Web" => "WebGL",
        "Dedicated Server" => "Server",
        _ => return None,
    })
}

pub fn nav_item(ui: &mut Ui, t: &Theme, icon: Icon, name: &str, active: bool) -> bool {
    let (rect, r) = ui.allocate_exact_size(
        vec2(ui.available_width().max(1.), 28.),
        egui::Sense::click(),
    );
    if active || r.hovered() {
        ui.painter()
            .rect_filled(rect, 2, if active { t.selected } else { t.hover });
    }
    if active {
        ui.painter()
            .rect_filled(rect.with_max_x(rect.left() + 3.), 0, t.sem_prefab);
    }
    let painter = ui.painter().with_clip_rect(rect.intersect(ui.clip_rect()));
    widgets::paint_icon(
        &painter,
        egui::Rect::from_center_size(rect.left_center() + vec2(16., 0.), vec2(16., 16.)),
        icon,
        if active { t.sem_prefab } else { t.text_2 },
    );
    painter.text(
        rect.left_center() + vec2(32., 0.),
        egui::Align2::LEFT_CENTER,
        name,
        egui::FontId::proportional(LABEL_FONT),
        if active { t.text } else { t.text_2 },
    );
    r.clicked()
}

pub fn show(ui: &mut Ui, s: &mut EditorState, b: &EditorBridge) {
    let t = s.theme.clone();
    let wide = ui.available_width() >= crate::theme::SETTINGS_BREAKPOINT;
    if wide {
        egui::Panel::left("platforms")
            .exact_size(crate::theme::SETTINGS_RAIL)
            .resizable(false)
            .frame(
                egui::Frame::NONE
                    .fill(t.panel_alt)
                    .inner_margin(Margin::same(8)),
            )
            .show(ui, |ui| {
                ui.spacing_mut().item_spacing.y = 2.;
                ui.add_space(5.);
                ui.label(RichText::new("Platforms").size(13.).strong().color(t.text));
                ui.add_space(7.);
                egui::ScrollArea::vertical()
                    .id_salt("platform_nav")
                    .show(ui, |ui| {
                        for (name, icon) in PLATFORMS {
                            if nav_item(ui, &t, icon, name, s.build_selected_platform == name) {
                                s.build_selected_platform = name.into();
                            }
                        }
                        ui.add_space(9.);
                        ui.separator();
                        ui.add_space(9.);
                        if nav_item(ui, &t, Icon::Settings, "Player Settings", false) {
                            open_player(s);
                        }
                        if nav_item(ui, &t, Icon::Progress, "Progress", false) {
                            s.open_tab(EditorTab::Progress);
                        }
                    });
            });
    }
    egui::CentralPanel::default()
        .frame(
            egui::Frame::NONE
                .fill(t.panel)
                .inner_margin(Margin::same(12)),
        )
        .show(ui, |ui| {
            let editable = matches!(s.status.phase, unbound_mcp::SessionPhase::Edit);
            if matches!(s.build_selected_platform.as_str(), "Android" | "iOS") {
                widgets::action_footer(ui, &t, "build_actions", |ui| {
                    ui.add_enabled_ui(editable, |ui| build_actions(ui, &t, s, b));
                });
            }
            egui::ScrollArea::vertical()
                .auto_shrink([false, false])
                .id_salt("platform_settings")
                .show(ui, |ui| {
                    ui.set_max_width(ui.available_width().min(1380.));
                    ui.spacing_mut().item_spacing.y = 9.;
                    if !wide {
                        platform_select(ui, &t, &mut s.build_selected_platform);
                    }
                    ui.horizontal_wrapped(|ui| {
                        let (name, icon) = PLATFORMS
                            .iter()
                            .find(|(n, _)| *n == s.build_selected_platform)
                            .unwrap();
                        widgets::icon_widget(ui, 20., *icon, t.sem_prefab);
                        ui.label(crate::theme::heading(name).size(19.).color(t.text));
                        if !wide
                            && ui
                                .add(widgets::action_button(&t, "Player Settings"))
                                .clicked()
                        {
                            open_player(s);
                        }
                        if widgets::small_action(
                            ui,
                            &t,
                            Icon::Refresh,
                            "Reload project settings",
                            false,
                        )
                        .clicked()
                        {
                            s.settings_dirty = true;
                        }
                    });

                    if !editable {
                        ui.colored_label(t.text_2, "Return to Edit mode to change build settings.");
                    }
                    ui.add_enabled_ui(editable, |ui| {
                        let scene_settings = |ui: &mut Ui, s: &mut EditorState| {
                            settings_card(ui, &t, "Scene List", |ui| scene_list(ui, &t, s, b));
                            settings_card(ui, &t, "Player Settings", |ui| {
                                platform_defines(ui, &t, s, b)
                            });
                        };
                        if ui.available_width() >= 960. {
                            ui.columns(2, |cols| {
                                scene_settings(&mut cols[0], s);
                                settings_card(&mut cols[1], &t, "Build Settings", |ui| {
                                    build_options(ui, &t, s)
                                });
                            });
                        } else {
                            scene_settings(ui, s);
                            settings_card(ui, &t, "Build Settings", |ui| build_options(ui, &t, s));
                        }
                    });
                    if s.build_job.is_some()
                        && ui
                            .add(widgets::action_button(&t, "Show build progress"))
                            .clicked()
                    {
                        s.open_tab(EditorTab::Progress);
                    }
                });
        });
}

fn open_player(s: &mut EditorState) {
    s.settings_active_section = ProjectSettingsSection::Player;
    s.settings_search.clear();
    s.open_tab(EditorTab::ProjectSettings);
}

pub fn platform_select(ui: &mut Ui, t: &Theme, platform: &mut String) {
    widgets::property_row(ui, t, "Platform", false, |ui| {
        widgets::field_combo(ui, t, "platform", platform.as_str()).show_ui(ui, |ui| {
            for (name, _) in PLATFORMS {
                if ui.selectable_label(platform == name, name).clicked() {
                    *platform = name.into();
                }
            }
        });
    });
}

fn scene_list(ui: &mut Ui, t: &Theme, s: &mut EditorState, b: &EditorBridge) {
    let Some(scenes) = s.build_settings_raw["scenes"].as_array() else {
        ui.label("Scene list unavailable. Refresh to retry.");
        return;
    };
    let mut action = None;
    let mut add = false;
    ui.horizontal_wrapped(|ui| {
        if ui
            .add(widgets::action_button(t, "Add Open Scenes"))
            .clicked()
        {
            add = true;
        }
        let count = scenes.iter().filter(|e| e["enabled"] == true).count();
        ui.colored_label(
            t.text_3,
            format!("{count} of {} enabled  ·  Global scene list", scenes.len()),
        );
    });
    if scenes.is_empty() {
        ui.label("Save a scene, then add it to the build.");
    }
    if scenes.len() > 5 {
        widgets::search_field(ui, t, &mut s.build_scene_search, "Filter scenes");
    } else {
        s.build_scene_search.clear();
    }
    let query = s.build_scene_search.to_lowercase();
    let mut matched = false;
    for (i, entry) in scenes.iter().enumerate() {
        let Some(path) = entry["path"].as_str() else {
            continue;
        };
        if !query.is_empty() && !path.to_lowercase().contains(&query) {
            continue;
        }
        matched = true;
        ui.push_id(i, |ui| {
            ui.horizontal(|ui| {
                ui.spacing_mut().item_spacing.x = 3.;
                let mut enabled = entry["enabled"] == true;
                if ui.checkbox(&mut enabled, "").changed() {
                    action = Some(json!({"setEnabled":[{"path":path,"enabled":enabled}]}));
                }
                let exists = entry["exists"] != false;
                widgets::icon_widget(
                    ui,
                    16.,
                    if exists { Icon::Scene } else { Icon::Warning },
                    if exists { t.text_2 } else { t.sem_warn },
                );
                let name = path.strip_prefix("Assets/").unwrap_or(path);
                let width = (ui.available_width() - 104.).max(40.);
                let name = if width < 156. {
                    name.rsplit('/').next().unwrap_or(name)
                } else {
                    name
                };
                ui.allocate_ui_with_layout(
                    vec2(width, 22.),
                    egui::Layout::left_to_right(egui::Align::Center),
                    |ui| {
                        ui.set_width(width);
                        ui.add(
                            egui::Label::new(RichText::new(name).color(if exists {
                                t.text
                            } else {
                                t.sem_warn
                            }))
                            .truncate(),
                        )
                        .on_hover_text(path);
                    },
                );
                ui.add_sized(
                    [22., 22.],
                    egui::Label::new(
                        entry["buildIndex"]
                            .as_i64()
                            .map(|n| n.to_string())
                            .unwrap_or_default(),
                    ),
                );
                for (dest, icon, tip) in [
                    (i.checked_sub(1), Icon::ArrowUp, "Move up"),
                    (
                        (i + 1 < scenes.len()).then_some(i + 1),
                        Icon::ArrowDown,
                        "Move down",
                    ),
                ] {
                    if ui
                        .add_enabled_ui(dest.is_some() && query.is_empty(), |ui| {
                            widgets::small_action(ui, t, icon, tip, false)
                        })
                        .inner
                        .clicked()
                        && let Some(dest) = dest
                    {
                        let mut paths: Vec<_> = scenes.iter().map(|e| &e["path"]).collect();
                        paths.swap(i, dest);
                        action = Some(json!({"reorder":paths}));
                    }
                }
                if widgets::small_action(ui, t, Icon::Close, "Remove from build", false).clicked() {
                    action = Some(json!({"remove":[path]}));
                }
            })
        });
    }
    if !matched && !query.is_empty() {
        ui.label("No matching scenes");
    }
    if add {
        let paths: Vec<_> = s
            .scenes
            .iter()
            .map(|scene| scene.path.as_str())
            .filter(|p| {
                p.ends_with(".unity")
                    && !scenes.iter().any(|v| {
                        v["path"]
                            .as_str()
                            .is_some_and(|q| q.eq_ignore_ascii_case(p))
                    })
            })
            .collect();
        if paths.is_empty() {
            s.toast("No new saved scenes to add");
        } else {
            action = Some(json!({"add":paths}));
        }
    }
    if let Some(args) = action {
        b.send_command(
            NativeGuiCommand::BuildSettingsSet { patch: args },
            "Update Build Settings",
            RefreshFlags::NONE,
        );
    }
}

fn toggle(ui: &mut Ui, t: &Theme, label: &str, v: &mut bool) {
    widgets::property_row(ui, t, label, false, |ui| {
        ui.checkbox(v, "");
    });
}
fn text(ui: &mut Ui, t: &Theme, label: &str, v: &mut String) {
    widgets::property_row(ui, t, label, false, |ui| {
        ui.add(widgets::field_edit(v).hint_text("Project default"));
    });
}
fn choice(ui: &mut Ui, t: &Theme, label: &str, value: &mut usize, options: &[&str]) {
    widgets::property_row(ui, t, label, false, |ui| {
        widgets::field_combo(ui, t, label, options[*value]).show_ui(ui, |ui| {
            for (i, opt) in options.iter().enumerate() {
                ui.selectable_value(value, i, *opt);
            }
        });
    });
}

fn scene_error(raw: &serde_json::Value) -> Option<&'static str> {
    let mut enabled = false;
    if let Some(scenes) = raw["scenes"].as_array() {
        for entry in scenes.iter().filter(|e| e["enabled"] == true) {
            if entry["exists"] != true {
                return Some("Remove or disable missing scenes before building.");
            }
            enabled = true;
        }
    }
    (!enabled).then_some("Enable at least one saved scene.")
}

#[test]
fn all_enabled_scenes_must_exist() {
    let mut list =
        json!({"scenes":[{"enabled":true,"exists":true},{"enabled":true,"exists":false}]});
    assert!(scene_error(&list).is_some());
    list["scenes"][1]["enabled"] = json!(false);
    assert!(scene_error(&list).is_none());
    list["scenes"][0]["enabled"] = json!(false);
    assert!(scene_error(&list).is_some());
}

fn build_options(ui: &mut Ui, t: &Theme, s: &mut EditorState) {
    let o = &mut s.build_options;
    let platform = s.build_selected_platform.as_str();
    match platform {
        "Android" => {
            let a = &mut o.android;
            choice(ui, t, "Architecture", &mut a.abi, &build_job::ABI);
            choice(
                ui,
                t,
                "Texture Compression",
                &mut a.compression,
                &build_job::COMPRESSION,
            );
            text(ui, t, "Package Name", &mut a.package);
            text(ui, t, "Minimum API Level", &mut a.min_sdk);
            text(ui, t, "Target API Level", &mut a.target_sdk);
            toggle(ui, t, "Build App Bundle", &mut a.bundle);
            if !a.bundle {
                toggle(ui, t, "Force Gradle", &mut a.gradle);
            }
        }
        "iOS" => {
            let i = &mut o.ios;
            toggle(ui, t, "Simulator", &mut i.simulator);
            toggle(ui, t, "Export Xcode Only", &mut i.export_only);
            if !i.simulator && !i.export_only {
                toggle(ui, t, "Archive IPA", &mut i.archive);
            }
            text(ui, t, "Bundle Identifier", &mut i.bundle_id);
            text(ui, t, "Deployment Target", &mut i.deployment);
            text(ui, t, "Team ID", &mut i.team);
        }
        _ => {
            ui.colored_label(t.text_2,"This target supports scene and player configuration only. Player builds are available for Android and iOS.");
            return;
        }
    }
    toggle(ui, t, "Debug Build", &mut o.debug);
}

fn build_actions(ui: &mut Ui, t: &Theme, s: &mut EditorState, b: &EditorBridge) {
    let o = &mut s.build_options;
    let platform = s.build_selected_platform.as_str();
    let running = s.build_job.as_ref().is_some_and(|j| j.result.is_none());
    let blocked = if running {
        Some("A build is already running.")
    } else if platform == "iOS" && !cfg!(target_os = "macos") {
        Some("iOS builds require macOS and Xcode.")
    } else if let Some(reason) = scene_error(&s.build_settings_raw) {
        Some(reason)
    } else if s.scenes.iter().any(|scene| scene.is_dirty) {
        Some("Save your open scenes before building.")
    } else {
        None
    };
    let build = ui
        .horizontal_wrapped(|ui| {
            let title = match platform {
                "Android" if o.android.bundle => "Build AAB",
                "Android" => "Build APK",
                _ if o.ios.export_only => "Export Xcode",
                _ => "Build iOS",
            };
            let build = ui
                .add_enabled(
                    blocked.is_none(),
                    widgets::action_button(t, title)
                        .fill(t.selected_strong)
                        .min_size(vec2(106., 28.)),
                )
                .clicked();
            ui.colored_label(
                t.text_3,
                blocked.unwrap_or("Options apply to this build. Uses saved project files."),
            );
            build
        })
        .inner;
    if build {
        if s.console_clear_on_build {
            let _ = b.shared().console_clear();
            s.console_entries.clear();
            s.console_selected_seq = None;
            s.console_counts = b.shared().console_counts();
        }
        match Job::launch(s.status.project_path.as_ref(), platform, o) {
            Ok(job) => {
                s.build_job = Some(job);
                s.open_tab(EditorTab::Progress);
            }
            Err(e) => s.toast(format!("{e:#}")),
        }
    }
}

pub fn progress(ui: &mut Ui, s: &mut EditorState) {
    let t = s.theme.clone();
    egui::ScrollArea::vertical()
        .auto_shrink([false, false])
        .show(ui, |ui| {
            egui::Frame::NONE
                .inner_margin(Margin::same(12))
                .show(ui, |ui| {
                    ui.set_width(ui.available_width());
                    ui.spacing_mut().item_spacing.y = 8.;
                    let c = &s.status.compile;
                    settings_card(ui, &t, "Script Compilation", |ui| {
                        ui.label(format!(
                            "{}   ·   {} ms   ·   {} errors   ·   {} warnings",
                            c.status, c.last_duration_ms, c.error_count, c.warning_count
                        ));
                        for d in c.diagnostics.iter().take(30) {
                            ui.label(format!(
                                "{} ({},{})   {}",
                                d.file, d.line, d.column, d.message
                            ));
                        }
                    });
                    settings_card(ui, &t, "Player Build", |ui| {
                        let Some(j) = &s.build_job else {
                            ui.label("No builds in this session.");
                            return;
                        };
                        ui.horizontal_wrapped(|ui| {
                            ui.strong(&j.platform);
                            match &j.result {
                                None => {
                                    ui.spinner();
                                    ui.label("Building");
                                }
                                Some(Ok(())) => {
                                    ui.colored_label(t.sem_ok, "Completed");
                                }
                                Some(Err(e)) => {
                                    ui.colored_label(t.sem_err, e);
                                }
                            }
                            ui.label(format!("{:.1} s", j.elapsed.as_secs_f32()));
                        });
                        for (label, path) in [("Output", &j.output), ("Build log", &j.log)] {
                            ui.horizontal_wrapped(|ui| {
                                if ui
                                    .add(widgets::action_button(&t, &format!("Copy {label}")))
                                    .clicked()
                                {
                                    ui.ctx().copy_text(path.display().to_string());
                                }
                                ui.label(path.to_string_lossy().as_ref());
                            });
                        }
                        if !j.tail.is_empty() {
                            ui.separator();
                            ui.add(
                                egui::Label::new(RichText::new(&j.tail).monospace().size(11.5))
                                    .wrap(),
                            );
                        }
                    });
                    if ui
                        .add(widgets::action_button(&t, "Build Profiles"))
                        .clicked()
                    {
                        s.open_tab(EditorTab::BuildSettings);
                    }
                });
        });
}
